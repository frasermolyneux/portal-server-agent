using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using MX.Api.Abstractions;

using XtremeIdiots.Portal.Integrations.Servers.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Integrations.Servers.Abstractions.Models.V1.Rcon;
using XtremeIdiots.Portal.Integrations.Servers.Api.Client.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Constants.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Configurations;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Server.Agent.App.BanFiles;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Cod4xCommands;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Cod4xPlugin;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Shared;

namespace XtremeIdiots.Portal.Server.Agent.App.Agents;

public sealed class CoD4xPluginLifecycleService : ICoD4xPluginLifecycleService
{
    private const string CoD4xGameType = "CallOfDuty4x";
    private const string PluginName = "portal-cod4x-plugin";
    private const string PluginConfigFileName = "portal-cod4x-plugin.config.json";
    private const string AgentNameFileName = "portal-cod4x-plugin.agent-name.json";
    private const string PluginArtifactRootEnvironmentVariable = "PORTAL_COD4X_PLUGIN_ARTIFACT_ROOT";
    internal const int MaxPluginArtifactBytes = 8 * 1024 * 1024;
    private static readonly string DefaultPluginArtifactRoot = Path.Combine(Path.GetTempPath(), "portal-cod4x-plugin-artifacts");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IRemoteOpsSessionCoordinator _remoteOpsSessionCoordinator;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CoD4xPluginLifecycleService> _logger;
    private readonly Func<BlobClient, CancellationToken, Task<Stream>> _openArtifactAsync;
    private readonly ConcurrentDictionary<Guid, string> _inFlightOperations = new();
    private readonly ConcurrentDictionary<Guid, (string Path, string AgentName, string Transport, string Host, int Port, string Username)> _publishedAgentNames = new();

    private const string ExtensionKeyHealthReport = "healthReport";
    private const string ExtensionKeyRollout = "rollout";
    private const string ExtensionKeyHealthReportChannel = "healthReportChannel";
    private const string ExtensionKeyRolloutStage = "rolloutStage";
    private const string ExtensionKeyRolloutApproved = "rolloutApproved";
    private const string ExtensionKeyRolloutCanaryHealthy = "canaryHealthy";
    private const string ExtensionKeyRolloutSoakUntilUtc = "rolloutSoakUntilUtc";
    private const string ExtensionKeyRolloutGatePassed = "rolloutGatePassed";
    private const string ExtensionKeyRolloutEvaluation = "rolloutEvaluation";
    private const string ExtensionKeyArtifactStorageAccountName = "artifactStorageAccountName";
    private const string ExtensionKeyArtifactContainerName = "artifactContainerName";
    private const string ExtensionKeyArtifactBlobPath = "artifactBlobPath";
    private const string ExtensionKeyRuntimeConfig = "runtimeConfig";
    private const string RuntimeConfigSectionName = "CoD4xPlugin";
    private const string RuntimeConfigIngestBaseUrlKey = "ingestBaseUrl";
    private const string RuntimeConfigIngestSubscriptionKeyKey = "ingestSubscriptionKey";
    private const string RuntimeConfigGameTypeKey = "gameType";
    private const string RuntimeConfigRefreshIntervalSecondsKey = "refreshIntervalSeconds";
    private const string RuntimeConfigPortalPluginHealthEnabledKey = "portalPluginHealthEnabled";
    private const string RuntimeConfigPortalPluginHealthMinPowerKey = "portalPluginHealthMinPower";
    private const string RuntimeConfigIngestBaseUrlEnvironmentVariable = "COD4X_PLUGIN_INGEST_BASE_URL";
    private const string RuntimeConfigIngestSubscriptionKeyEnvironmentVariable = "COD4X_PLUGIN_INGEST_SUBSCRIPTION_KEY";
    private const string RuntimeConfigRefreshIntervalSecondsEnvironmentVariable = "COD4X_PLUGIN_REFRESH_INTERVAL_SECONDS";
    private const string RuntimeConfigPortalPluginHealthEnabledEnvironmentVariable = "COD4X_PLUGIN_HEALTH_ENABLED";
    private const string RuntimeConfigPortalPluginHealthMinPowerEnvironmentVariable = "COD4X_PLUGIN_HEALTH_MIN_POWER";
    private const int PortalPluginHealthDefaultMinPower = 98;
    // Reserve the PM marker and body separator inside CoD4x's 149-byte chat payload.
    private const int MaxAgentNameBytes = 139;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public CoD4xPluginLifecycleService(
        IServiceScopeFactory scopeFactory,
        IRemoteOpsSessionCoordinator remoteOpsSessionCoordinator,
        IConfiguration configuration,
        ILogger<CoD4xPluginLifecycleService> logger)
        : this(scopeFactory, remoteOpsSessionCoordinator, configuration, logger,
            static async (blob, ct) => (await blob.DownloadStreamingAsync(cancellationToken: ct).ConfigureAwait(false)).Value.Content)
    {
    }

    internal CoD4xPluginLifecycleService(
        IServiceScopeFactory scopeFactory,
        IRemoteOpsSessionCoordinator remoteOpsSessionCoordinator,
        IConfiguration configuration,
        ILogger<CoD4xPluginLifecycleService> logger,
        Func<BlobClient, CancellationToken, Task<Stream>> openArtifactAsync)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _remoteOpsSessionCoordinator = remoteOpsSessionCoordinator ?? throw new ArgumentNullException(nameof(remoteOpsSessionCoordinator));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _openArtifactAsync = openArtifactAsync ?? throw new ArgumentNullException(nameof(openArtifactAsync));
    }

    public async Task ExecuteAsync(ServerContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!string.IsNullOrWhiteSpace(context.GameType)
            && !string.Equals(context.GameType, CoD4xGameType, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var repositoryApiClient = scope.ServiceProvider.GetRequiredService<IRepositoryApiClient>();
        var serversApiClient = scope.ServiceProvider.GetRequiredService<IServersApiClient>();

        var configurationsResult = await repositoryApiClient.GameServerConfigurations.V1
            .GetConfigurations(context.ServerId, ct)
            .ConfigureAwait(false);

        if (!configurationsResult.IsSuccess || configurationsResult.Result?.Data?.Items is null)
        {
            _logger.LogWarning(
                "[{Title}] Skipping CoD4x plugin lifecycle check - failed to load game server configuration",
                context.Title);
            return;
        }

        var cod4xPluginConfiguration = configurationsResult.Result.Data.Items.FirstOrDefault(static config =>
            string.Equals(config.Namespace, Cod4xPluginSettingsConstants.Namespace, StringComparison.OrdinalIgnoreCase));

        if (cod4xPluginConfiguration is null || string.IsNullOrWhiteSpace(cod4xPluginConfiguration.Configuration))
        {
            return;
        }

        if (!TryDeserializeSettings(cod4xPluginConfiguration.Configuration, out var settings) || settings is null)
        {
            _logger.LogWarning(
                "[{Title}] Skipping CoD4x plugin lifecycle check - malformed cod4xPlugin configuration payload",
                context.Title);
            return;
        }

        settings.SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion;
        SanitizeSensitiveRuntimeConfigData(settings);

        if (!TryNormalizeAndValidateRequest(settings.OperationRequest, out var request, out var validationError))
        {
            // No pending operation request. The CoD4x loadplugin command is not persistent, so a
            // game-server restart unloads the plugin. Reconcile drift by verifying the plugin is
            // still loaded and re-issuing loadplugin if it is not.
            await TryReconcilePluginDriftAsync(
                    repositoryApiClient,
                    context,
                    serversApiClient.CoD4xRcon.V1,
                    settings,
                    ct)
                .ConfigureAwait(false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(validationError))
        {
            if (request is null)
            {
                return;
            }

            if (!await CanFinalizeWithoutRotationAsync(
                    scope.ServiceProvider.GetService<ICoD4xPluginCredentialRotation>(),
                    context,
                    Truncate(request.OperationId, Cod4xPluginSettingsConstants.MaxOperationIdLength),
                    ct).ConfigureAwait(false))
            {
                _logger.LogWarning("[{Title}] Retaining an invalid plugin operation until its request and journal ownership can be resolved", context.Title);
                return;
            }

            settings.RuntimeState ??= new Cod4xPluginRuntimeState();
            settings.RuntimeState.LastOperationId = Truncate(request.OperationId, Cod4xPluginSettingsConstants.MaxOperationIdLength);
            settings.RuntimeState.LastOperationStatus = request.Action == Cod4xPluginOperationAction.Rollback
                ? Cod4xPluginOperationStatus.RollbackFailed
                : Cod4xPluginOperationStatus.Failed;
            settings.RuntimeState.LastOperationUtc = DateTimeOffset.UtcNow;
            settings.RuntimeState.LastError = Truncate(validationError, Cod4xPluginSettingsConstants.MaxLastErrorLength);
            settings.OperationRequest = null;

            _ = await TryPersistSettingsAsync(repositoryApiClient, context.ServerId, settings, ct).ConfigureAwait(false);
            return;
        }

        if (request is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(request.OperationId))
        {
            return;
        }

        if (IsTerminalDuplicateRequest(settings.RuntimeState, request))
        {
            settings.OperationRequest = null;
            _ = await TryPersistSettingsAsync(repositoryApiClient, context.ServerId, settings, ct).ConfigureAwait(false);
            return;
        }

        if (!TryBeginOperation(context.ServerId, request.OperationId))
        {
            return;
        }

        try
        {
            var rotation = scope.ServiceProvider.GetService<ICoD4xPluginCredentialRotation>();
            var operationAlreadyRunning = settings.RuntimeState is { } existingRuntime &&
                existingRuntime.LastOperationId == request.OperationId &&
                existingRuntime.LastOperationStatus is Cod4xPluginOperationStatus.Running or Cod4xPluginOperationStatus.RollbackStarted;
            settings.OperationRequest = request;
            settings.RuntimeState ??= new Cod4xPluginRuntimeState();
            if (!operationAlreadyRunning)
            {
                settings.RuntimeState.LastOperationId = request.OperationId;
                settings.RuntimeState.LastOperationStatus = request.Action == Cod4xPluginOperationAction.Rollback
                    ? Cod4xPluginOperationStatus.RollbackStarted
                    : Cod4xPluginOperationStatus.Running;
                settings.RuntimeState.LastOperationUtc = DateTimeOffset.UtcNow;
                settings.RuntimeState.LastError = null;

                if (!await TryPersistSettingsAsync(repositoryApiClient, context.ServerId, settings, ct).ConfigureAwait(false))
                {
                    return;
                }
            }

            ActionResult actionResult;
            try
            {
                actionResult = await ExecuteActionWithCredentialsAsync(
                        repositoryApiClient,
                        context,
                        serversApiClient.CoD4xRcon.V1,
                        settings,
                        settings.RuntimeState,
                        request,
                        rotation,
                        ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "[{Title}] CoD4x plugin lifecycle action {Action} failed with an unexpected exception",
                    context.Title,
                    request.Action);

                actionResult = rotation?.Enabled == true && request.Action != Cod4xPluginOperationAction.Unload
                    ? ActionResult.Pending("Unexpected CoD4x plugin lifecycle exception; the operation will be retried.")
                    : ActionResult.Failure("Unexpected CoD4x plugin lifecycle exception.");
            }

            if (actionResult.IsPending)
            {
                return;
            }

            if (!actionResult.IsSuccess)
            {
                settings.RuntimeState.LastOperationStatus = request.Action == Cod4xPluginOperationAction.Rollback
                    ? Cod4xPluginOperationStatus.RollbackFailed
                    : Cod4xPluginOperationStatus.Failed;
                settings.RuntimeState.LastOperationUtc = DateTimeOffset.UtcNow;
                settings.RuntimeState.LastError = Truncate(actionResult.ErrorMessage, Cod4xPluginSettingsConstants.MaxLastErrorLength);
                ApplyOperationTelemetry(settings, request, settings.RuntimeState, actionResult, settings.RuntimeState.LastOperationStatus);
                settings.OperationRequest = null;

                if (rotation?.Enabled == true)
                {
                    await PersistCredentialPresentationAsync(repositoryApiClient, context.ServerId, settings, request.OperationId, ct).ConfigureAwait(false);
                }
                else
                {
                    _ = await TryPersistSettingsAsync(repositoryApiClient, context.ServerId, settings, ct).ConfigureAwait(false);
                }
                return;
            }

            ApplySuccessfulStateMutation(settings.RuntimeState, request, actionResult.EffectiveVersion);
            ApplyOperationTelemetry(settings, request, settings.RuntimeState, actionResult, settings.RuntimeState.LastOperationStatus);
            settings.OperationRequest = null;

            if (rotation?.Enabled == true)
            {
                await PersistCredentialPresentationAsync(repositoryApiClient, context.ServerId, settings, request.OperationId, ct).ConfigureAwait(false);
            }
            else
            {
                _ = await TryPersistSettingsAsync(repositoryApiClient, context.ServerId, settings, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            CompleteOperation(context.ServerId, request.OperationId);
        }
    }

    private const string ReconcileOperationIdPrefix = "reconcile:";
    private const string ReconcileNextAttemptExtensionKey = "reconcileNextAttemptUtc";
    private const string ReconcileFailureCountExtensionKey = "reconcileConsecutiveFailures";
    private static readonly TimeSpan ReconcileBaseBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReconcileMaxBackoff = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Reconciles CoD4x plugin drift when no operation request is queued. The CoD4x
    /// <c>loadplugin</c> command is not persistent, so a game-server restart unloads the plugin.
    /// When the agent believes a version should be loaded (<c>RuntimeState.CurrentVersion</c>),
    /// this verifies the plugin is actually loaded and re-issues <c>loadplugin</c> if it is not.
    /// The plugin binary is left on disk by a restart, so no re-upload is required. Backoff/attempt
    /// state is tracked in <c>RuntimeState.ExtensionData</c> (agent-owned; no settings contract change).
    /// </summary>
    private async Task TryReconcilePluginDriftAsync(
        IRepositoryApiClient repositoryApiClient,
        ServerContext context,
        ICoD4xRconApi coD4xRconApi,
        Cod4xPluginSettingsDocument settings,
        CancellationToken ct)
    {
        // Explicit server-level disable stops reconciliation. A null Enabled inherits the global
        // default, but a server that has an installed RuntimeState.CurrentVersion was only reached
        // there via an operator-approved install operation, so it is treated as implicitly enabled
        // for self-heal purposes (an operator disables by queuing an Unload, which clears CurrentVersion).
        if (settings.Enabled == false)
        {
            return;
        }

        var runtimeState = settings.RuntimeState;
        var currentVersion = runtimeState?.CurrentVersion?.Trim();

        // No version is believed loaded (never installed, or last operation was an unload).
        if (runtimeState is null || string.IsNullOrWhiteSpace(currentVersion))
        {
            return;
        }

        if (currentVersion.Length > Cod4xPluginSettingsConstants.MaxVersionLength || !IsValidVersionToken(currentVersion))
        {
            return;
        }

        var reconcileOperationId = string.Concat(ReconcileOperationIdPrefix, currentVersion);
        if (!TryBeginOperation(context.ServerId, reconcileOperationId))
        {
            return;
        }

        try
        {
            if (TryGetReconcileNextAttemptUtc(runtimeState, out var nextAttemptUtc)
                && DateTimeOffset.UtcNow < nextAttemptUtc)
            {
                return;
            }

            var (probeState, _) = await ProbePluginStateAsync(context, coD4xRconApi, currentVersion, ct).ConfigureAwait(false);

            // Transient RCON/server outage - do not treat as drift, do not inflate backoff. A genuinely
            // unloaded plugin will be detected on a later tick once the server is reachable again.
            if (probeState == PluginProbeState.Unreachable)
            {
                _logger.LogDebug(
                    "[{Title}] CoD4x plugin drift check skipped - server RCON is currently unreachable",
                    context.Title);
                return;
            }

            if (!await TryPublishAgentNameAsync(context, settings, force: probeState != PluginProbeState.Healthy, ct).ConfigureAwait(false))
            {
                return;
            }

            if (probeState == PluginProbeState.Healthy)
            {
                // Plugin is loaded and reports the expected version - clear any prior backoff/error state.
                var cleared = ClearReconcileState(runtimeState);
                if (!string.IsNullOrEmpty(runtimeState.LastError))
                {
                    runtimeState.LastError = null;
                    cleared = true;
                }

                if (cleared)
                {
                    await PersistReconcileStateAsync(repositoryApiClient, context, settings, ct).ConfigureAwait(false);
                }

                return;
            }

            _logger.LogWarning(
                "[{Title}] CoD4x plugin drift detected - expected version {Version} is not loaded; attempting reload",
                context.Title,
                currentVersion);

            var loadResult = await coD4xRconApi.LoadPlugin(
                    context.ServerId,
                    new CoD4xPluginRequestDto { PluginName = PluginName },
                    ct)
                .ConfigureAwait(false);

            PluginProbeState postLoadState = PluginProbeState.Unreachable;
            PluginHealthResult? postLoadHealth = null;
            if (loadResult.IsSuccess)
            {
                (postLoadState, postLoadHealth) = await ProbePluginStateAsync(context, coD4xRconApi, currentVersion, ct).ConfigureAwait(false);
            }

            if (postLoadState == PluginProbeState.Healthy)
            {
                ClearReconcileState(runtimeState);
                runtimeState.LastError = null;
                _logger.LogInformation(
                    "[{Title}] CoD4x plugin recovered via drift reconciliation to version {Version}",
                    context.Title,
                    currentVersion);
            }
            else
            {
                var failureCount = IncrementReconcileFailureState(runtimeState);
                var error = loadResult.IsSuccess
                    ? postLoadHealth?.ErrorMessage ?? "Plugin health check failed after drift reload."
                    : BuildApiFailureMessage("loadplugin (drift reconcile)", loadResult);
                runtimeState.LastError = Truncate(error, Cod4xPluginSettingsConstants.MaxLastErrorLength);
                _logger.LogWarning(
                    "[{Title}] CoD4x plugin drift reload attempt #{Attempt} failed: {Error}",
                    context.Title,
                    failureCount,
                    error);
            }

            await PersistReconcileStateAsync(repositoryApiClient, context, settings, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "[{Title}] CoD4x plugin drift reconciliation failed with an unexpected exception",
                context.Title);
        }
        finally
        {
            CompleteOperation(context.ServerId, reconcileOperationId);
        }
    }

    /// <summary>
    /// Persists agent-owned reconcile state, guarding against clobbering an <c>OperationRequest</c>
    /// that an operator (e.g. portal-web) may have queued since this tick loaded the configuration.
    /// The persist writes the whole namespace document with a null <c>OperationRequest</c>, so if a
    /// request has since appeared it is left for the next tick to execute rather than silently dropped.
    /// </summary>
    private async Task PersistReconcileStateAsync(
        IRepositoryApiClient repositoryApiClient,
        ServerContext context,
        Cod4xPluginSettingsDocument settings,
        CancellationToken ct)
    {
        if (await HasPendingOperationRequestAsync(repositoryApiClient, context.ServerId, ct).ConfigureAwait(false))
        {
            _logger.LogDebug(
                "[{Title}] Skipping CoD4x plugin drift-reconcile persist - an operation request was queued concurrently",
                context.Title);
            return;
        }

        _ = await TryPersistSettingsAsync(repositoryApiClient, context.ServerId, settings, ct).ConfigureAwait(false);
    }

    private async Task<bool> HasPendingOperationRequestAsync(
        IRepositoryApiClient repositoryApiClient,
        Guid serverId,
        CancellationToken ct)
    {
        try
        {
            var configurationsResult = await repositoryApiClient.GameServerConfigurations.V1
                .GetConfigurations(serverId, ct)
                .ConfigureAwait(false);

            var latestConfiguration = configurationsResult.Result?.Data?.Items?.FirstOrDefault(static config =>
                string.Equals(config.Namespace, Cod4xPluginSettingsConstants.Namespace, StringComparison.OrdinalIgnoreCase));

            if (latestConfiguration is null || string.IsNullOrWhiteSpace(latestConfiguration.Configuration))
            {
                return false;
            }

            return TryDeserializeSettings(latestConfiguration.Configuration, out var latestSettings)
                && latestSettings?.OperationRequest is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail closed: if we cannot confirm the current state, skip the persist rather than risk a clobber.
            _logger.LogDebug(
                ex,
                "Failed to re-check pending CoD4x plugin operation request for server {ServerId}; skipping drift-reconcile persist",
                serverId);
            return true;
        }
    }

    private static bool TryGetReconcileNextAttemptUtc(Cod4xPluginRuntimeState runtimeState, out DateTimeOffset nextAttemptUtc)
    {
        nextAttemptUtc = default;

        if (runtimeState.ExtensionData is null
            || !runtimeState.ExtensionData.TryGetValue(ReconcileNextAttemptExtensionKey, out var element))
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.String && element.TryGetDateTimeOffset(out var parsed))
        {
            nextAttemptUtc = parsed;
            return true;
        }

        return false;
    }

    private static int GetReconcileFailureCount(Cod4xPluginRuntimeState runtimeState)
    {
        if (runtimeState.ExtensionData is not null
            && runtimeState.ExtensionData.TryGetValue(ReconcileFailureCountExtensionKey, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out var value)
            && value > 0)
        {
            return value;
        }

        return 0;
    }

    private static int IncrementReconcileFailureState(Cod4xPluginRuntimeState runtimeState)
    {
        var failureCount = GetReconcileFailureCount(runtimeState) + 1;

        var backoffMinutes = Math.Min(
            ReconcileMaxBackoff.TotalMinutes,
            ReconcileBaseBackoff.TotalMinutes * Math.Pow(2, Math.Min(failureCount - 1, 20)));
        var nextAttemptUtc = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(backoffMinutes);

        runtimeState.ExtensionData ??= new Dictionary<string, JsonElement>();
        runtimeState.ExtensionData[ReconcileFailureCountExtensionKey] = JsonSerializer.SerializeToElement(failureCount, JsonOptions);
        runtimeState.ExtensionData[ReconcileNextAttemptExtensionKey] = JsonSerializer.SerializeToElement(nextAttemptUtc, JsonOptions);

        return failureCount;
    }

    private static bool ClearReconcileState(Cod4xPluginRuntimeState runtimeState)
    {
        if (runtimeState.ExtensionData is null)
        {
            return false;
        }

        var removed = runtimeState.ExtensionData.Remove(ReconcileFailureCountExtensionKey);
        removed |= runtimeState.ExtensionData.Remove(ReconcileNextAttemptExtensionKey);
        return removed;
    }

    private async Task<bool> CanFinalizeWithoutRotationAsync(
        ICoD4xPluginCredentialRotation? rotation,
        ServerContext context,
        string? operationId,
        CancellationToken ct)
    {
        if (rotation is null)
        {
            return !_configuration.GetValue<bool>($"{CoD4xPluginCredentialOptions.SectionName}:Enabled");
        }

        try
        {
            return await rotation.CanFinalizeWithoutRotationAsync(context.ServerId, operationId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("[{Title}] Unable to check credential journal ownership ({ErrorType}); retaining the operation",
                context.Title, ex.GetType().Name);
            return false;
        }
    }

    private async Task<ActionResult> ExecuteActionWithCredentialsAsync(
        IRepositoryApiClient repositoryApiClient,
        ServerContext context,
        ICoD4xRconApi coD4xRconApi,
        Cod4xPluginSettingsDocument settings,
        Cod4xPluginRuntimeState runtimeState,
        Cod4xPluginOperationRequest request,
        ICoD4xPluginCredentialRotation? rotation,
        CancellationToken ct)
    {
        if (request.Action == Cod4xPluginOperationAction.Unload)
        {
            if (!await CanFinalizeWithoutRotationAsync(rotation, context, request.OperationId, ct).ConfigureAwait(false))
            {
                _logger.LogWarning("[{Title}] Retaining unload while its operation ID belongs to a pending credential rotation or the journal is unavailable", context.Title);
                return ActionResult.Pending("The credential journal is unavailable or this operation ID belongs to a pending rotation; retry or use a separate ID.");
            }
            return await ExecuteActionAsync(repositoryApiClient, context, coD4xRconApi, settings, runtimeState, request, null, ct).ConfigureAwait(false);
        }
        if (rotation is null && _configuration.GetValue<bool>($"{CoD4xPluginCredentialOptions.SectionName}:Enabled"))
        {
            return ActionResult.Failure("Per-server credential management is unavailable; shared-key fallback is disabled.");
        }
        if (rotation?.Enabled != true)
        {
            if (rotation is not null)
            {
                try
                {
                    if (await rotation.HasJournalAsync(context.ServerId, ct).ConfigureAwait(false))
                    {
                        _logger.LogWarning("[{Title}] Credential management is disabled; retaining the queued operation without shared-key fallback", context.Title);
                        return ActionResult.Pending("This server has a credential journal; enable credential management to resume. Shared-key fallback is disabled.");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("[{Title}] Unable to check the credential journal ({ErrorType}); retaining the operation without shared-key fallback",
                        context.Title, ex.GetType().Name);
                    return ActionResult.Pending("Credential journal lookup failed; the operation will be retried without shared-key fallback.");
                }
            }
            return await ExecuteActionAsync(repositoryApiClient, context, coD4xRconApi, settings, runtimeState, request, null, ct).ConfigureAwait(false);
        }

        var targetVersion = (request.Action == Cod4xPluginOperationAction.Rollback
            ? runtimeState.PreviousKnownGoodVersion?.Trim()
            : request.TargetVersion?.Trim()) ?? string.Empty;
        var rolloutDecision = RolloutDecision.Default;
        ActionResult? validationFailure = null;
        string? pauseReason = null;
        if (string.IsNullOrEmpty(targetVersion) || targetVersion.Length > Cod4xPluginSettingsConstants.MaxVersionLength || !IsValidVersionToken(targetVersion))
        {
            validationFailure = ActionResult.Failure("Credential rotation target version is invalid.");
            pauseReason = "target version";
        }
        else if (!SupportsCredentialReceipts(targetVersion))
        {
            validationFailure = ActionResult.Failure("Per-server credential rotation requires plugin 0.5 or later, including rollback targets.");
            pauseReason = "target version";
        }
        else if (GetValidAgentName(context) is null ||
            !TryResolveExpectedEndpoint(context, out _, out _, out _))
        {
            validationFailure = ActionResult.Failure("Credential rotation requires a valid agent name and registered IPv4/query-port endpoint.");
            pauseReason = "agent name or endpoint";
        }
        else if (!TryEvaluateRolloutDecision(request, out rolloutDecision, out var rolloutError))
        {
            validationFailure = ActionResult.Failure(rolloutError, healthStatus: "rollout-blocked",
                rolloutStage: rolloutDecision.Stage, rolloutGatePassed: false);
            pauseReason = "rollout gate";
        }
        else if (!TryResolvePluginArtifact(settings, request, targetVersion, out _, out _, out _, out var artifactError))
        {
            validationFailure = ActionResult.Failure(artifactError);
        }

        ActionResult? installed = null;
        string? pendingError = null;
        try
        {
            var result = await rotation.ExecuteAsync(context.ServerId, request.OperationId!, targetVersion,
                async (candidate, token) =>
                {
                    installed = await ExecuteActionAsync(repositoryApiClient, context, coD4xRconApi, settings, runtimeState, request, candidate, token).ConfigureAwait(false);
                    pendingError = installed.ErrorMessage;
                    return installed.IsSuccess ? null : installed.ErrorMessage ?? "Plugin installation failed.";
                },
                async (candidate, token) =>
                {
                    var (probe, health) = await ProbePluginStateAsync(context, coD4xRconApi, targetVersion, token).ConfigureAwait(false);
                    if (probe == PluginProbeState.Drifted)
                    {
                        _logger.LogWarning("[{Title}] Plugin drift during credential rotation; restoring the staged installation", context.Title);
                        installed = await ExecuteActionAsync(repositoryApiClient, context, coD4xRconApi, settings, runtimeState, request, candidate, token).ConfigureAwait(false);
                        return pendingError = installed.IsSuccess
                            ? "Plugin recovered with the staged credential; waiting for a new accepted-request receipt."
                            : installed.ErrorMessage ?? "Plugin recovery failed.";
                    }
                    if (probe != PluginProbeState.Healthy)
                    {
                        return pendingError = health.ErrorMessage ?? "The expected plugin is not loaded.";
                    }
                    var response = await coD4xRconApi.PortalPluginHealth(context.ServerId, token).ConfigureAwait(false);
                    if (!response.IsSuccess)
                    {
                        return pendingError = BuildApiFailureMessage("portalpluginhealth", response);
                    }
                    return pendingError = ValidateCredentialReceipt(response.Result?.Data, targetVersion, context, candidate.RotationId, candidate.Key);
                }, ct, validationFailure?.ErrorMessage, pauseReason is not null).ConfigureAwait(false);

            if (result == PluginCredentialRotationResult.InvalidRequest)
            {
                return validationFailure ?? ActionResult.Failure("Invalid plugin operation request.");
            }
            if (result == PluginCredentialRotationResult.Pending && pauseReason is not null)
            {
                _logger.LogWarning("[{Title}] Credential rotation is paused until its {Reason} is valid; the existing credential remains valid",
                    context.Title, pauseReason);
                return ActionResult.Pending(validationFailure?.ErrorMessage);
            }
            return result == PluginCredentialRotationResult.Complete
                ? ActionResult.Success(targetVersion, healthStatus: "healthy", reportedVersion: targetVersion,
                    rolloutStage: rolloutDecision.Stage, rolloutGatePassed: rolloutDecision.GatePassed)
                : ActionResult.Pending(pendingError ?? "Credential rotation is in progress; the current credential remains valid.");
        }
        catch (PluginCredentialConflictException ex)
        {
            return ActionResult.Failure(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[{Title}] Credential operation interrupted; retaining it for recovery", context.Title);
            return ActionResult.Pending("Credential rotation was interrupted; the current credential remains valid and the operation will be retried.");
        }
    }

    private async Task<ActionResult> ExecuteActionAsync(
        IRepositoryApiClient repositoryApiClient,
        ServerContext context,
        ICoD4xRconApi coD4xRconApi,
        Cod4xPluginSettingsDocument settings,
        Cod4xPluginRuntimeState runtimeState,
        Cod4xPluginOperationRequest request,
        PluginCredentialCandidate? credential,
        CancellationToken ct)
    {
        if (request.Action is Cod4xPluginOperationAction.Install or Cod4xPluginOperationAction.Rollback
            && GetValidAgentName(context) is null)
        {
            return ActionResult.Failure("Plugin agent name is invalid.");
        }

        var targetVersion = request.Action switch
        {
            Cod4xPluginOperationAction.Install => request.TargetVersion?.Trim(),
            Cod4xPluginOperationAction.Rollback => runtimeState.PreviousKnownGoodVersion?.Trim(),
            _ => null
        };
        if (!string.IsNullOrWhiteSpace(targetVersion) && RequiresEndpointGuard(targetVersion)
            && !TryResolveExpectedEndpoint(context, out _, out _, out var endpointError))
        {
            return ActionResult.Failure(endpointError);
        }

        return request.Action switch
        {
            Cod4xPluginOperationAction.Install => await ExecuteInstallAsync(repositoryApiClient, context, coD4xRconApi, settings, runtimeState, request, credential, ct).ConfigureAwait(false),
            Cod4xPluginOperationAction.Rollback => await ExecuteRollbackAsync(repositoryApiClient, context, coD4xRconApi, settings, runtimeState, request, credential, ct).ConfigureAwait(false),
            Cod4xPluginOperationAction.Unload => await ExecuteUnloadAsync(context, coD4xRconApi, ct).ConfigureAwait(false),
            _ => ActionResult.Failure($"Unsupported CoD4x plugin lifecycle action '{request.Action}'.")
        };
    }

    private async Task<ActionResult> ExecuteInstallAsync(
        IRepositoryApiClient repositoryApiClient,
        ServerContext context,
        ICoD4xRconApi coD4xRconApi,
        Cod4xPluginSettingsDocument settings,
        Cod4xPluginRuntimeState runtimeState,
        Cod4xPluginOperationRequest request,
        PluginCredentialCandidate? credential,
        CancellationToken ct)
    {
        var targetVersion = request.TargetVersion?.Trim();
        if (string.IsNullOrWhiteSpace(targetVersion))
        {
            return ActionResult.Failure("Install operation requires targetVersion.");
        }

        if (targetVersion.Length > Cod4xPluginSettingsConstants.MaxVersionLength || !IsValidVersionToken(targetVersion))
        {
            return ActionResult.Failure(
                "Install operation targetVersion is invalid.",
                healthStatus: "unhealthy");
        }

        if (!TryEvaluateRolloutDecision(request, out var rolloutDecision, out var rolloutError))
        {
            return ActionResult.Failure(
                rolloutError,
                healthStatus: "rollout-blocked",
                rolloutStage: rolloutDecision.Stage,
                rolloutGatePassed: false);
        }

        if (credential is null && string.Equals(runtimeState.CurrentVersion?.Trim(), targetVersion, StringComparison.OrdinalIgnoreCase))
        {
            var alreadyLoadedResult = await VerifyPluginHealthAsync(context, coD4xRconApi, targetVersion, ct).ConfigureAwait(false);
            if (alreadyLoadedResult.IsSuccess)
            {
                if (!await TryPublishAgentNameAsync(context, settings, force: true, ct).ConfigureAwait(false))
                {
                    return ActionResult.Failure("Plugin agent name publication failed.");
                }

                return ActionResult.Success(
                    targetVersion,
                    healthStatus: "healthy",
                    healthDetails: alreadyLoadedResult.Details,
                    reportedVersion: targetVersion,
                    rolloutStage: rolloutDecision.Stage,
                    rolloutGatePassed: rolloutDecision.GatePassed);
            }

            _logger.LogInformation(
                "[{Title}] CoD4x plugin target version {TargetVersion} is already marked current but failed health check; attempting redeploy",
                context.Title,
                targetVersion);
        }

        var uploadResult = await UploadPluginAssetsAsync(repositoryApiClient, context, coD4xRconApi, settings, request, targetVersion, credential, ct).ConfigureAwait(false);
        if (!uploadResult.IsSuccess)
        {
            uploadResult.RolloutStage = rolloutDecision.Stage;
            uploadResult.RolloutGatePassed = rolloutDecision.GatePassed;
            return uploadResult;
        }

        if (!await TryPublishAgentNameAsync(context, settings, force: true, ct).ConfigureAwait(false))
        {
            return ActionResult.Failure("Plugin agent name publication failed.");
        }

        var loadResult = await coD4xRconApi.LoadPlugin(
            context.ServerId,
            new CoD4xPluginRequestDto { PluginName = PluginName },
            ct).ConfigureAwait(false);

        if (!loadResult.IsSuccess)
        {
            return ActionResult.Failure(
                BuildApiFailureMessage("loadplugin", loadResult),
                healthStatus: "unhealthy",
                rolloutStage: rolloutDecision.Stage,
                rolloutGatePassed: rolloutDecision.GatePassed);
        }

        var healthResult = await VerifyPluginHealthAsync(context, coD4xRconApi, targetVersion, ct).ConfigureAwait(false);
        return healthResult.IsSuccess
            ? ActionResult.Success(
                targetVersion,
                healthStatus: "healthy",
                healthDetails: healthResult.Details,
                reportedVersion: targetVersion,
                rolloutStage: rolloutDecision.Stage,
                rolloutGatePassed: rolloutDecision.GatePassed)
            : ActionResult.Failure(
                healthResult.ErrorMessage,
                healthStatus: "unhealthy",
                healthDetails: healthResult.Details,
                rolloutStage: rolloutDecision.Stage,
                rolloutGatePassed: rolloutDecision.GatePassed);
    }

    private async Task<ActionResult> ExecuteRollbackAsync(
        IRepositoryApiClient repositoryApiClient,
        ServerContext context,
        ICoD4xRconApi coD4xRconApi,
        Cod4xPluginSettingsDocument settings,
        Cod4xPluginRuntimeState runtimeState,
        Cod4xPluginOperationRequest request,
        PluginCredentialCandidate? credential,
        CancellationToken ct)
    {
        var rollbackVersion = runtimeState.PreviousKnownGoodVersion?.Trim();
        if (string.IsNullOrWhiteSpace(rollbackVersion))
        {
            return ActionResult.Failure(
                "Rollback requested but no previous known-good version is available.",
                healthStatus: "unhealthy");
        }

        if (rollbackVersion.Length > Cod4xPluginSettingsConstants.MaxVersionLength || !IsValidVersionToken(rollbackVersion))
        {
            return ActionResult.Failure(
                "Rollback requested with an invalid previous known-good version.",
                healthStatus: "unhealthy");
        }

        if (!TryEvaluateRolloutDecision(request, out var rolloutDecision, out var rolloutError))
        {
            return ActionResult.Failure(
                rolloutError,
                healthStatus: "rollout-blocked",
                rolloutStage: rolloutDecision.Stage,
                rolloutGatePassed: false);
        }

        var uploadResult = await UploadPluginAssetsAsync(repositoryApiClient, context, coD4xRconApi, settings, request, rollbackVersion, credential, ct).ConfigureAwait(false);
        if (!uploadResult.IsSuccess)
        {
            uploadResult.RolloutStage = rolloutDecision.Stage;
            uploadResult.RolloutGatePassed = rolloutDecision.GatePassed;
            return uploadResult;
        }

        if (!await TryPublishAgentNameAsync(context, settings, force: true, ct).ConfigureAwait(false))
        {
            return ActionResult.Failure("Plugin agent name publication failed.");
        }

        var loadResult = await coD4xRconApi.LoadPlugin(
            context.ServerId,
            new CoD4xPluginRequestDto { PluginName = PluginName },
            ct).ConfigureAwait(false);

        if (!loadResult.IsSuccess)
        {
            return ActionResult.Failure(
                BuildApiFailureMessage("loadplugin (rollback)", loadResult),
                healthStatus: "unhealthy",
                rolloutStage: rolloutDecision.Stage,
                rolloutGatePassed: rolloutDecision.GatePassed);
        }

        var healthResult = await VerifyPluginHealthAsync(context, coD4xRconApi, rollbackVersion, ct).ConfigureAwait(false);
        return healthResult.IsSuccess
            ? ActionResult.Success(
                rollbackVersion,
                healthStatus: "healthy",
                healthDetails: healthResult.Details,
                reportedVersion: rollbackVersion,
                rolloutStage: rolloutDecision.Stage,
                rolloutGatePassed: rolloutDecision.GatePassed)
            : ActionResult.Failure(
                healthResult.ErrorMessage,
                healthStatus: "unhealthy",
                healthDetails: healthResult.Details,
                rolloutStage: rolloutDecision.Stage,
                rolloutGatePassed: rolloutDecision.GatePassed);
    }

    private async Task<ActionResult> ExecuteUnloadAsync(
        ServerContext context,
        ICoD4xRconApi coD4xRconApi,
        CancellationToken ct)
    {
        var unloadResult = await coD4xRconApi.UnloadPlugin(
            context.ServerId,
            new CoD4xPluginRequestDto { PluginName = PluginName },
            ct).ConfigureAwait(false);

        return unloadResult.IsSuccess
            ? ActionResult.Success(null, healthStatus: "unloaded")
            : ActionResult.Failure(BuildApiFailureMessage("unloadplugin", unloadResult), healthStatus: "unhealthy");
    }

    private async Task<PluginHealthResult> VerifyPluginHealthAsync(
        ServerContext context,
        ICoD4xRconApi coD4xRconApi,
        string expectedVersion,
        CancellationToken ct)
    {
        var (_, health) = await ProbePluginStateAsync(context, coD4xRconApi, expectedVersion, ct).ConfigureAwait(false);
        if (!health.IsSuccess || (!RequiresRulesHealth(expectedVersion) && !RequiresEndpointGuard(expectedVersion)))
        {
            return health;
        }

        var result = await coD4xRconApi.PortalPluginHealth(context.ServerId, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return PluginHealthResult.Failure(BuildApiFailureMessage("portalpluginhealth", result));
        }

        var output = result.Result?.Data;
        var error = ValidateRulesHealth(output, expectedVersion, context);
        return error is null
            ? PluginHealthResult.Success(details: Truncate(output, Cod4xPluginSettingsConstants.MaxLastErrorLength))
            : PluginHealthResult.Failure(error, details: Truncate(output, Cod4xPluginSettingsConstants.MaxLastErrorLength));
    }

    private static bool RequiresRulesHealth(string version)
    {
        var match = Regex.Match(version, @"^v?(\d+)\.(\d+)(?:\.(\d+))?(?:[-+].*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return match.Success &&
            int.TryParse(match.Groups[1].Value, out var major) &&
            int.TryParse(match.Groups[2].Value, out var minor) &&
            (major > 0 || minor >= 3);
    }

    internal static string? ValidateRulesHealth(string? output, string expectedVersion, ServerContext context)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return "portalpluginhealth returned no output.";
        }

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = token.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var name = token[..separator];
            if (!name.Equals("pluginVersion", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("loadedConfig", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("gameServerId", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("rulesProtocolVersion", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("nativeCapabilities", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("endpointGuard", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("endpointGuardConfigured", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("outboundBlocked", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("expectedBindIp", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("expectedListenPort", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!fields.TryAdd(name, token[(separator + 1)..]))
            {
                return "portalpluginhealth returned duplicate fields.";
            }
        }

        var bareExpectedVersion = StripVersionPrefix(expectedVersion);
        if (!fields.TryGetValue("pluginVersion", out var version) ||
            !string.Equals(version, bareExpectedVersion, StringComparison.OrdinalIgnoreCase) ||
            !fields.TryGetValue("loadedConfig", out var loadedConfig) ||
            !string.Equals(loadedConfig, "true", StringComparison.OrdinalIgnoreCase) ||
            !fields.TryGetValue("gameServerId", out var reportedServerId) ||
            !Guid.TryParse(reportedServerId, out var parsedServerId) || parsedServerId != context.ServerId ||
            !fields.TryGetValue("rulesProtocolVersion", out var protocol) || protocol != "1" ||
            !fields.TryGetValue("nativeCapabilities", out var capabilities))
        {
            return "portalpluginhealth did not confirm the expected version, server, configuration and rules protocol.";
        }

        var reportedCapabilities = capabilities.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
        if (!reportedCapabilities.IsSupersetOf(["cod4x.player.drop", "cod4x.chat.public", "cod4x.chat.private"]))
        {
            return "portalpluginhealth did not report the required native capabilities.";
        }

        if (!RequiresEndpointGuard(expectedVersion))
        {
            return null;
        }

        if (!TryResolveExpectedEndpoint(context, out var expectedPort, out var expectedBindIp, out var endpointError))
        {
            return endpointError;
        }

        if (!fields.TryGetValue("endpointGuard", out var guard) ||
            !string.Equals(guard, "Matched", StringComparison.OrdinalIgnoreCase) ||
            !fields.TryGetValue("endpointGuardConfigured", out var configured) ||
            !string.Equals(configured, "true", StringComparison.OrdinalIgnoreCase) ||
            !fields.TryGetValue("outboundBlocked", out var blocked) ||
            !string.Equals(blocked, "false", StringComparison.OrdinalIgnoreCase) ||
            !fields.TryGetValue("expectedBindIp", out var bindIp) ||
            !string.Equals(bindIp, $"\"{expectedBindIp}\"", StringComparison.Ordinal) ||
            !fields.TryGetValue("expectedListenPort", out var port) ||
            !int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort) ||
            parsedPort != expectedPort)
        {
            return "portalpluginhealth did not confirm a matched endpoint guard for the Portal IP and query port with Portal I/O allowed.";
        }

        return null;
    }

    private static string StripVersionPrefix(string version) =>
        version.Length > 1 && (version[0] is 'v' or 'V') && char.IsAsciiDigit(version[1])
            ? version[1..]
            : version;

    internal static bool SupportsCredentialReceipts(string version)
    {
        var match = Regex.Match(version, @"^v?(\d+)\.(\d+)(?:\.(\d+))?(?:[-+].*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return match.Success &&
            int.TryParse(match.Groups[1].Value, out var major) &&
            int.TryParse(match.Groups[2].Value, out var minor) &&
            (major > 0 || minor >= 5);
    }

    internal static string? ValidateCredentialReceipt(
        string? output,
        string expectedVersion,
        ServerContext context,
        Guid rotationId,
        string candidateKey)
    {
        if (output?.Length > 16384)
        {
            return "portalpluginhealth exceeded the credential receipt response limit.";
        }

        if (rotationId == Guid.Empty || context.ServerId == Guid.Empty ||
            candidateKey.Length is < 1 or > 256)
        {
            return "Credential rotation identity or candidate key is invalid.";
        }

        if (!SupportsCredentialReceipts(expectedVersion))
        {
            return "Credential rotation requires a receipt-capable plugin version (0.5 or later).";
        }

        var healthError = ValidateRulesHealth(output, expectedVersion, context);
        if (healthError is not null)
        {
            return healthError;
        }

        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in output!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = token.IndexOf('=');
            if (separator <= 0 || !token[..separator].StartsWith("credentialReceipt", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!fields.TryAdd(token[..separator], token[(separator + 1)..]))
            {
                return "portalpluginhealth returned duplicate credential receipt fields.";
            }
        }

        if (!fields.TryGetValue("credentialReceiptVersion", out var receiptVersion) || receiptVersion != "2" ||
            !fields.TryGetValue("credentialReceiptPresent", out var present) || present != "true" ||
            !fields.TryGetValue("credentialReceiptServerId", out var serverId) || serverId != context.ServerId.ToString("D") ||
            !fields.TryGetValue("credentialReceiptSubscriptionId", out var subscriptionId) ||
            subscriptionId != $"cod4x-server-{context.ServerId:D}" ||
            !fields.TryGetValue("credentialReceiptRotationId", out var reportedRotationId) || reportedRotationId != rotationId.ToString("D") ||
            !fields.TryGetValue("credentialReceiptNonce", out var nonce) ||
            !Guid.TryParseExact(nonce, "D", out var parsedNonce) || parsedNonce == Guid.Empty || nonce != parsedNonce.ToString("D") ||
            !fields.TryGetValue("credentialReceiptMac", out var mac) || mac.Length != 64 ||
            !mac.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            return "portalpluginhealth did not prove acceptance using the current server subscription and candidate credential.";
        }

        var message = $"portal-cod4x-credential-receipt:v2\n{serverId}\n{subscriptionId}\n{reportedRotationId}\n{nonce}";
        var expectedMac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(candidateKey), Encoding.UTF8.GetBytes(message));
        if (!CryptographicOperations.FixedTimeEquals(expectedMac, Convert.FromHexString(mac)))
        {
            return "portalpluginhealth credential receipt MAC did not match the staged key.";
        }

        return null;
    }

    /// <summary>
    /// Probes the loaded-plugin state via the <c>pluginInfo</c> RCON command, distinguishing a
    /// transient RCON/server outage (<see cref="PluginProbeState.Unreachable"/>) from genuine drift
    /// where the server responded but the expected plugin/version is not loaded
    /// (<see cref="PluginProbeState.Drifted"/>). Drift reconciliation uses this distinction to avoid
    /// counting outages toward backoff, while install/rollback only care about the health result.
    /// </summary>
    private async Task<(PluginProbeState State, PluginHealthResult Health)> ProbePluginStateAsync(
        ServerContext context,
        ICoD4xRconApi coD4xRconApi,
        string expectedVersion,
        CancellationToken ct)
    {
        var pluginInfoResult = await coD4xRconApi.PluginInfo(
            context.ServerId,
            new CoD4xPluginRequestDto { PluginName = PluginName },
            ct).ConfigureAwait(false);

        if (!pluginInfoResult.IsSuccess)
        {
            return (PluginProbeState.Unreachable, PluginHealthResult.Failure(BuildApiFailureMessage("plugin info", pluginInfoResult)));
        }

        var pluginInfo = pluginInfoResult.Result?.Data;
        if (string.IsNullOrWhiteSpace(pluginInfo))
        {
            return (PluginProbeState.Drifted, PluginHealthResult.Failure("Plugin health check did not return plugin info output."));
        }

        var versionPattern = $@"(?<![\p{{L}}\p{{N}}._-])v?{Regex.Escape(StripVersionPrefix(expectedVersion))}(?![\p{{L}}\p{{N}}._-])";
        if (!Regex.IsMatch(pluginInfo, versionPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
        {
            return (
                PluginProbeState.Drifted,
                PluginHealthResult.Failure(
                    $"Plugin health check did not report expected version '{expectedVersion}'.",
                    details: Truncate(pluginInfo, Cod4xPluginSettingsConstants.MaxLastErrorLength)));
        }

        return (
            PluginProbeState.Healthy,
            PluginHealthResult.Success(details: Truncate(pluginInfo, Cod4xPluginSettingsConstants.MaxLastErrorLength)));
    }

    private async Task TryBestEffortUnloadAsync(
        ServerContext context,
        ICoD4xRconApi coD4xRconApi,
        CancellationToken ct)
    {
        var unloadResult = await coD4xRconApi.UnloadPlugin(
            context.ServerId,
            new CoD4xPluginRequestDto { PluginName = PluginName },
            ct).ConfigureAwait(false);

        if (!unloadResult.IsSuccess)
        {
            _logger.LogDebug(
                "[{Title}] Best-effort unload before install/rollback returned status {StatusCode}",
                context.Title,
                unloadResult.StatusCode);
        }
    }

    private async Task<ActionResult> UploadPluginAssetsAsync(
        IRepositoryApiClient repositoryApiClient,
        ServerContext context,
        ICoD4xRconApi coD4xRconApi,
        Cod4xPluginSettingsDocument settings,
        Cod4xPluginOperationRequest request,
        string version,
        PluginCredentialCandidate? credential,
        CancellationToken ct)
    {
        if (!TryResolvePluginArtifact(settings, request, version, out var artifactPath, out var rootDirectory, out var extension, out var artifactError))
        {
            _logger.LogWarning("[{Title}] Invalid plugin artifact request; check the path, extension, plugin root and blob metadata", context.Title);
            return ActionResult.Failure(artifactError);
        }

        var serverResult = await repositoryApiClient.GameServers.V1.GetGameServer(context.ServerId, ct).ConfigureAwait(false);
        if (!serverResult.IsSuccess || serverResult.Result?.Data is not { } server
            || server.GameServerId != context.ServerId)
        {
            return ActionResult.Failure("Unable to verify the game server platform for the plugin artifact.");
        }

        if (!TryValidateArtifactTarget(request, artifactPath, version, server.Platform, out artifactError))
        {
            return ActionResult.Failure(artifactError);
        }

        var stageResult = await TryStageArtifactFromBlobAsync(request, artifactPath, ct).ConfigureAwait(false);
        if (stageResult.Stream is null)
        {
            _logger.LogWarning("[{Title}] Plugin artifact staging did not complete; the operation can be retried", context.Title);
            return ActionResult.Failure(stageResult.ErrorMessage);
        }

        await using var artifactStream = stageResult.Stream;

        var portalPluginHealthRuntimeConfig = await ResolvePortalPluginHealthCommandRuntimeConfigAsync(
                repositoryApiClient,
                context.ServerId,
                settings.ExtensionData,
                ct)
            .ConfigureAwait(false);

        if (!TryBuildPluginRuntimeConfig(
                context,
                settings,
                request,
                version,
                credential,
                portalPluginHealthRuntimeConfig,
                out var runtimeConfig,
                out var runtimeConfigError))
        {
            return ActionResult.Failure(runtimeConfigError);
        }

        if (!RequiresEndpointGuard(version))
        {
            _logger.LogWarning(
                "[{Title}] CoD4x plugin version {Version} predates endpoint guard support; this deployment is unguarded",
                context.Title,
                version);
        }

        var remotePluginPath = BuildRemotePluginPath(rootDirectory, extension);
        var remoteConfigPath = BuildRemotePluginConfigPath(rootDirectory);
        var runtimeConfigPayload = JsonSerializer.Serialize(runtimeConfig, JsonOptions);

        await TryBestEffortUnloadAsync(context, coD4xRconApi, ct).ConfigureAwait(false);

        try
        {
            await _remoteOpsSessionCoordinator.ExecuteAsync(
                context,
                async (remoteFileClient, token) =>
                {
                    await using var configStream = new MemoryStream(Encoding.UTF8.GetBytes(runtimeConfigPayload));
                    await remoteFileClient.UploadAsync(configStream, remoteConfigPath, token).ConfigureAwait(false);

                    await remoteFileClient.UploadAsync(artifactStream, remotePluginPath, token).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);

            _logger.LogInformation(
                "[{Title}] Uploaded CoD4x plugin version {Version} from {ArtifactPath} to {RemotePluginPath} and generated runtime config at {RemoteConfigPath}",
                context.Title,
                version,
                artifactPath,
                remotePluginPath,
                remoteConfigPath);

            return ActionResult.Success(version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "[{Title}] Failed to upload CoD4x plugin assets for version {Version} from {ArtifactPath} to {RemotePluginPath}",
                context.Title,
                version,
                artifactPath,
                remotePluginPath);

            return ActionResult.Failure($"Plugin asset upload failed for version '{version}'.");
        }
    }

    private async Task<bool> TryPublishAgentNameAsync(
        ServerContext context,
        Cod4xPluginSettingsDocument settings,
        bool force,
        CancellationToken ct)
    {
        var agentName = GetValidAgentName(context);
        if (agentName is null)
        {
            return false;
        }

        if (!TryNormalizePluginRootDirectory(settings.PluginRootDirectory, out var rootDirectory, out var error))
        {
            _logger.LogWarning("[{Title}] Cannot publish plugin agent name: {Error}", context.Title, error);
            return false;
        }

        var configPath = BuildRemotePluginConfigPath(rootDirectory);
        var path = configPath[..^PluginConfigFileName.Length] + AgentNameFileName;
        var publication = (
            Path: path,
            AgentName: agentName,
            Transport: context.EffectiveFileTransportType,
            Host: context.EffectiveFileTransportHostname,
            Port: context.EffectiveFileTransportPort,
            Username: context.EffectiveFileTransportUsername);
        if (!force && _publishedAgentNames.TryGetValue(context.ServerId, out var published) && published == publication)
        {
            return true;
        }

        // Invalidate before overwriting so an interrupted write is retried even if the
        // requested name later returns to the previously published value.
        _publishedAgentNames.TryRemove(context.ServerId, out _);
        var payload = JsonSerializer.Serialize(new AgentNameDocument
        {
            GameServerId = context.ServerId.ToString("D", CultureInfo.InvariantCulture),
            AgentName = agentName
        }, JsonOptions);

        try
        {
            await _remoteOpsSessionCoordinator.ExecuteAsync(
                context,
                async (remoteFileClient, token) =>
                {
                    await using var content = new MemoryStream(StrictUtf8.GetBytes(payload));
                    await remoteFileClient.UploadAsync(content, path, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                },
                ct).ConfigureAwait(false);
            _publishedAgentNames[context.ServerId] = publication;
            _logger.LogInformation("[{Title}] Published plugin agent name configuration", context.Title);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[{Title}] Plugin agent name publication failed; it will be retried on the next publication attempt", context.Title);
            return false;
        }
    }

    private bool TryBuildPluginRuntimeConfig(
        ServerContext context,
        Cod4xPluginSettingsDocument settings,
        Cod4xPluginOperationRequest request,
        string version,
        PluginCredentialCandidate? credential,
        PortalPluginHealthCommandRuntimeConfig portalPluginHealthRuntimeConfig,
        out PluginRuntimeConfigDocument runtimeConfig,
        out string error)
    {
        runtimeConfig = new PluginRuntimeConfigDocument
        {
            GameServerId = context.ServerId.ToString("D", CultureInfo.InvariantCulture),
            AgentName = GetValidAgentName(context)
        };

        error = string.Empty;

        if (RequiresEndpointGuard(version))
        {
            if (!TryResolveExpectedEndpoint(
                    context,
                    out var expectedListenPort,
                    out var expectedBindIp,
                    out error))
            {
                return false;
            }

            runtimeConfig.ExpectedListenPort = expectedListenPort;
            runtimeConfig.ExpectedBindIp = expectedBindIp;
        }

        runtimeConfig.IngestBaseUrl = ResolveRuntimeConfigStringValue(
            request.ExtensionData,
            settings.ExtensionData,
            RuntimeConfigIngestBaseUrlKey,
            _configuration[$"{RuntimeConfigSectionName}:IngestBaseUrl"],
            Environment.GetEnvironmentVariable(RuntimeConfigIngestBaseUrlEnvironmentVariable));

        if (string.IsNullOrWhiteSpace(runtimeConfig.IngestBaseUrl))
        {
            error = "Generated plugin runtime config is missing ingestBaseUrl.";
            return false;
        }

        runtimeConfig.IngestBaseUrl = runtimeConfig.IngestBaseUrl.TrimEnd('/');

        if (!Uri.TryCreate(runtimeConfig.IngestBaseUrl, UriKind.Absolute, out var ingestBaseUri)
            || !string.Equals(ingestBaseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Generated plugin runtime config ingestBaseUrl is invalid. Expected an absolute HTTPS URI.";
            return false;
        }

        runtimeConfig.CredentialRotationId = credential?.RotationId.ToString("D");
        runtimeConfig.IngestSubscriptionKey = credential?.Key ?? ResolveRuntimeConfigStringValue(
            null,
            null,
            RuntimeConfigIngestSubscriptionKeyKey,
            _configuration[$"{RuntimeConfigSectionName}:IngestSubscriptionKey"],
            Environment.GetEnvironmentVariable(RuntimeConfigIngestSubscriptionKeyEnvironmentVariable));

        if (string.IsNullOrWhiteSpace(runtimeConfig.IngestSubscriptionKey))
        {
            error = "Generated plugin runtime config is missing ingestSubscriptionKey.";
            return false;
        }

        runtimeConfig.GameType = !string.IsNullOrWhiteSpace(context.GameType)
            ? context.GameType.Trim()
            : ResolveRuntimeConfigStringValue(
                request.ExtensionData,
                settings.ExtensionData,
                RuntimeConfigGameTypeKey,
                _configuration[$"{RuntimeConfigSectionName}:GameType"],
                CoD4xGameType);

        if (string.IsNullOrWhiteSpace(runtimeConfig.GameType))
        {
            error = "Generated plugin runtime config is missing gameType.";
            return false;
        }

        if (!string.Equals(runtimeConfig.GameType, CoD4xGameType, StringComparison.OrdinalIgnoreCase))
        {
            error = "Generated plugin runtime config gameType is invalid. Expected CallOfDuty4x.";
            return false;
        }

        var refreshIntervalSeconds = ResolveRuntimeConfigIntValue(
            request.ExtensionData,
            settings.ExtensionData,
            RuntimeConfigRefreshIntervalSecondsKey,
            _configuration[$"{RuntimeConfigSectionName}:RefreshIntervalSeconds"],
            Environment.GetEnvironmentVariable(RuntimeConfigRefreshIntervalSecondsEnvironmentVariable));

        runtimeConfig.RefreshIntervalSeconds = Math.Clamp(refreshIntervalSeconds ?? 120, 15, 900);

        var portalPluginHealthEnabled = ResolveRuntimeConfigBoolValue(
            request.ExtensionData,
            settings.ExtensionData,
            RuntimeConfigPortalPluginHealthEnabledKey,
            _configuration[$"{RuntimeConfigSectionName}:PortalPluginHealthEnabled"],
            Environment.GetEnvironmentVariable(RuntimeConfigPortalPluginHealthEnabledEnvironmentVariable));

        runtimeConfig.PortalPluginHealthEnabled = portalPluginHealthEnabled ?? portalPluginHealthRuntimeConfig.Enabled;

        var portalPluginHealthMinPower = ResolveRuntimeConfigIntValue(
            request.ExtensionData,
            settings.ExtensionData,
            RuntimeConfigPortalPluginHealthMinPowerKey,
            _configuration[$"{RuntimeConfigSectionName}:PortalPluginHealthMinPower"],
            Environment.GetEnvironmentVariable(RuntimeConfigPortalPluginHealthMinPowerEnvironmentVariable));

        runtimeConfig.PortalPluginHealthMinPower = Math.Clamp(
            portalPluginHealthMinPower ?? portalPluginHealthRuntimeConfig.MinPower,
            Cod4xCommandSettingsConstants.MinPower,
            Cod4xCommandSettingsConstants.MaxPower);

        return true;
    }

    private static bool TryResolveExpectedEndpoint(
        ServerContext context,
        out int port,
        out string bindIp,
        out string error)
    {
        port = context.QueryPort;
        bindIp = string.Empty;
        error = string.Empty;

        if (port is < 1 or > 65535)
        {
            error = "Plugin expectedListenPort requires a query port between 1 and 65535.";
            return false;
        }

        var hostname = context.Hostname?.Trim();
        if (!IPAddress.TryParse(hostname, out var address)
            || address.AddressFamily != AddressFamily.InterNetwork
            || !string.Equals(hostname, address.ToString(), StringComparison.Ordinal)
            || address.GetAddressBytes()[0] is 0 or >= 224
            || IPAddress.IsLoopback(address))
        {
            error = "Plugin expectedBindIp requires the Portal server Hostname to be a concrete dotted-decimal IPv4 address matching net_ip. DNS names, wildcard, loopback and non-unicast addresses are unsupported; update the Portal endpoint before installing or rolling back.";
            return false;
        }

        bindIp = address.ToString();
        return true;
    }

    private static bool RequiresEndpointGuard(string version)
    {
        var match = Regex.Match(version, @"^v?(\d+)\.(\d+)(?:\.\d+)?(?:[-_][A-Za-z0-9._-]+)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return !match.Success
            || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || major != 0
            || minor >= 4;
    }

    private string? GetValidAgentName(ServerContext context)
    {
        var agentName = context.AgentNamePrefix?.Trim();
        if (string.IsNullOrEmpty(agentName))
        {
            _logger.LogWarning("[{Title}] Cannot publish plugin agent name: the prefix is empty", context.Title);
            return null;
        }

        if (IsValidAgentName(agentName))
        {
            return agentName;
        }

        _logger.LogWarning(
            "[{Title}] Cannot publish plugin agent name: the prefix is not safe for native chat or exceeds {MaxBytes} UTF-8 bytes",
            context.Title,
            MaxAgentNameBytes);
        return null;
    }

    internal static bool IsValidAgentName(string agentName)
    {
        try
        {
            return StrictUtf8.GetByteCount(agentName) <= MaxAgentNameBytes
                && !agentName.Any(static ch => ch == '"' || ch < ' ' || ch == '\u007f');
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static string ResolveRuntimeConfigStringValue(
        IReadOnlyDictionary<string, JsonElement>? requestExtensionData,
        IReadOnlyDictionary<string, JsonElement>? settingsExtensionData,
        string key,
        params string?[] additionalCandidates)
    {
        var candidateValues = new List<string?>
        {
            TryGetRuntimeConfigStringValue(requestExtensionData, key),
            TryGetRuntimeConfigStringValue(settingsExtensionData, key)
        };

        if (additionalCandidates.Length > 0)
        {
            candidateValues.AddRange(additionalCandidates);
        }

        foreach (var candidateValue in candidateValues)
        {
            if (!string.IsNullOrWhiteSpace(candidateValue))
            {
                return candidateValue.Trim();
            }
        }

        return string.Empty;
    }

    private static int? ResolveRuntimeConfigIntValue(
        IReadOnlyDictionary<string, JsonElement>? requestExtensionData,
        IReadOnlyDictionary<string, JsonElement>? settingsExtensionData,
        string key,
        params string?[] additionalCandidates)
    {
        if (TryGetRuntimeConfigIntValue(requestExtensionData, key, out var requestValue))
        {
            return requestValue;
        }

        if (TryGetRuntimeConfigIntValue(settingsExtensionData, key, out var settingsValue))
        {
            return settingsValue;
        }

        foreach (var candidate in additionalCandidates)
        {
            if (int.TryParse(candidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCandidate))
            {
                return parsedCandidate;
            }
        }

        return null;
    }

    private static bool? ResolveRuntimeConfigBoolValue(
        IReadOnlyDictionary<string, JsonElement>? requestExtensionData,
        IReadOnlyDictionary<string, JsonElement>? settingsExtensionData,
        string key,
        params string?[] additionalCandidates)
    {
        if (TryGetRuntimeConfigBoolValue(requestExtensionData, key, out var requestValue))
        {
            return requestValue;
        }

        if (TryGetRuntimeConfigBoolValue(settingsExtensionData, key, out var settingsValue))
        {
            return settingsValue;
        }

        foreach (var candidate in additionalCandidates)
        {
            if (TryParseBoolean(candidate, out var parsedCandidate))
            {
                return parsedCandidate;
            }
        }

        return null;
    }

    private static string? TryGetRuntimeConfigStringValue(IReadOnlyDictionary<string, JsonElement>? extensionData, string key)
    {
        if (!TryGetRuntimeConfigElement(extensionData, key, out var element))
        {
            return null;
        }

        return TryGetElementAsString(element);
    }

    private static bool TryGetRuntimeConfigIntValue(IReadOnlyDictionary<string, JsonElement>? extensionData, string key, out int value)
    {
        value = default;

        if (!TryGetRuntimeConfigElement(extensionData, key, out var element))
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetInt32(out value);
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString();
            return !string.IsNullOrWhiteSpace(raw)
                && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        return false;
    }

    private static bool TryGetRuntimeConfigBoolValue(IReadOnlyDictionary<string, JsonElement>? extensionData, string key, out bool value)
    {
        value = default;

        if (!TryGetRuntimeConfigElement(extensionData, key, out var element))
        {
            return false;
        }

        if (element.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        if (element.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            if (!element.TryGetInt32(out var numericValue))
            {
                return false;
            }

            if (numericValue == 0)
            {
                value = false;
                return true;
            }

            if (numericValue == 1)
            {
                value = true;
                return true;
            }

            return false;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return TryParseBoolean(element.GetString(), out value);
        }

        return false;
    }

    private static bool TryParseBoolean(string? candidate, out bool value)
    {
        value = default;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (bool.TryParse(candidate, out value))
        {
            return true;
        }

        if (!int.TryParse(candidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericValue))
        {
            return false;
        }

        if (numericValue == 0)
        {
            value = false;
            return true;
        }

        if (numericValue == 1)
        {
            value = true;
            return true;
        }

        return false;
    }

    private static bool TryGetRuntimeConfigElement(
        IReadOnlyDictionary<string, JsonElement>? extensionData,
        string key,
        out JsonElement value)
    {
        if (extensionData is null)
        {
            value = default;
            return false;
        }

        if (TryGetElementFromDictionary(extensionData, key, out value))
        {
            return true;
        }

        if (!TryGetElementFromDictionary(extensionData, ExtensionKeyRuntimeConfig, out var runtimeConfigElement)
            || runtimeConfigElement.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }

        return TryGetPropertyCaseInsensitive(runtimeConfigElement, key, out value);
    }

    private async Task<PortalPluginHealthCommandRuntimeConfig> ResolvePortalPluginHealthCommandRuntimeConfigAsync(
        IRepositoryApiClient repositoryApiClient,
        Guid serverId,
        IReadOnlyDictionary<string, JsonElement>? settingsExtensionData,
        CancellationToken ct)
    {
        var persistedEnabled = ResolveRuntimeConfigBoolValue(
            null,
            settingsExtensionData,
            RuntimeConfigPortalPluginHealthEnabledKey);

        var persistedMinPower = ResolveRuntimeConfigIntValue(
            null,
            settingsExtensionData,
            RuntimeConfigPortalPluginHealthMinPowerKey);

        var effectiveEnabled = true;
        var effectiveMinPower = PortalPluginHealthDefaultMinPower;

        var globalFetch = await TryFetchCod4xCommandSettingsAsync(
            () => repositoryApiClient.GlobalConfigurations.V1.GetConfiguration(Cod4xCommandSettingsConstants.Namespace, ct),
            serverId,
            "global").ConfigureAwait(false);

        var serverFetch = await TryFetchCod4xCommandSettingsAsync(
            () => repositoryApiClient.GameServerConfigurations.V1.GetConfiguration(serverId, Cod4xCommandSettingsConstants.Namespace, ct),
            serverId,
            "server").ConfigureAwait(false);

        var globalEnabled = globalFetch.Success && globalFetch.Document?.Enabled == true;
        var serverEnabled = serverFetch.Success && serverFetch.Document?.Enabled == true;

        if (!globalFetch.Success || !serverFetch.Success)
        {
            return new PortalPluginHealthCommandRuntimeConfig(
                persistedEnabled ?? false,
                Math.Clamp(
                    persistedMinPower ?? PortalPluginHealthDefaultMinPower,
                    Cod4xCommandSettingsConstants.MinPower,
                    Cod4xCommandSettingsConstants.MaxPower));
        }

        if (globalEnabled)
        {
            ApplyPortalPluginHealthCommandOverrides(globalFetch.Document, ref effectiveEnabled, ref effectiveMinPower);
        }

        if (serverEnabled)
        {
            ApplyPortalPluginHealthCommandOverrides(serverFetch.Document, ref effectiveEnabled, ref effectiveMinPower);
        }

        return new PortalPluginHealthCommandRuntimeConfig(effectiveEnabled, effectiveMinPower);
    }

    private async Task<Cod4xCommandSettingsFetchResult> TryFetchCod4xCommandSettingsAsync(
        Func<Task<ApiResult<ConfigurationDto>>> fetch,
        Guid serverId,
        string scope)
    {
        ApiResult<ConfigurationDto> result;
        try
        {
            result = await fetch().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "Failed to fetch {Scope} cod4xCommands settings for runtime config projection on {ServerId}",
                scope,
                serverId);
            return Cod4xCommandSettingsFetchResult.Failed();
        }

        if (result.IsNotFound)
        {
            return Cod4xCommandSettingsFetchResult.NotConfigured();
        }

        if (!result.IsSuccess || result.Result?.Data is null)
        {
            _logger.LogDebug(
                "Failed to fetch {Scope} cod4xCommands settings for runtime config projection on {ServerId}: status {StatusCode}",
                scope,
                serverId,
                result.StatusCode);
            return Cod4xCommandSettingsFetchResult.Failed();
        }

        var document = ParseCod4xCommandSettingsDocument(result.Result.Data.Configuration);
        if (document is null)
        {
            _logger.LogDebug(
                "Ignoring {Scope} cod4xCommands settings for runtime config projection on {ServerId}: invalid or unsupported payload",
                scope,
                serverId);
            return Cod4xCommandSettingsFetchResult.Failed();
        }

        return Cod4xCommandSettingsFetchResult.Configured(document);
    }

    private static Cod4xCommandSettingsDocument? ParseCod4xCommandSettingsDocument(string? configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration))
        {
            return null;
        }

        try
        {
            var document = JsonSerializer.Deserialize<Cod4xCommandSettingsDocument>(configuration, JsonOptions);
            if (document is null)
            {
                return null;
            }

            if (!SchemaVersionSupport.IsSupported(document.SchemaVersion))
            {
                return null;
            }

            var validation = new Cod4xCommandSettingsValidator().Validate(document);
            return validation.IsValid ? document : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void ApplyPortalPluginHealthCommandOverrides(
        Cod4xCommandSettingsDocument? document,
        ref bool enabled,
        ref int minPower)
    {
        if (document?.Commands is null)
        {
            return;
        }

        foreach (var commandOverride in document.Commands)
        {
            if (!string.Equals(commandOverride.Key, "portalpluginhealth", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (commandOverride.Value?.Enabled is bool commandEnabled)
            {
                enabled = commandEnabled;
            }

            if (commandOverride.Value?.MinPower is int commandMinPower)
            {
                minPower = Math.Clamp(
                    commandMinPower,
                    Cod4xCommandSettingsConstants.MinPower,
                    Cod4xCommandSettingsConstants.MaxPower);
            }

            return;
        }
    }

    private static void SanitizeSensitiveRuntimeConfigData(Cod4xPluginSettingsDocument settings)
    {
        if (settings.ExtensionData is not null)
        {
            SanitizeSensitiveRuntimeConfigData(settings.ExtensionData);
        }

        if (settings.OperationRequest?.ExtensionData is not null)
        {
            SanitizeSensitiveRuntimeConfigData(settings.OperationRequest.ExtensionData);
        }
    }

    private static void SanitizeSensitiveRuntimeConfigData(IDictionary<string, JsonElement> extensionData)
    {
        RemoveCaseInsensitiveKeys(extensionData, RuntimeConfigIngestSubscriptionKeyKey);

        var runtimeConfigKey = GetCaseInsensitiveKey(extensionData, ExtensionKeyRuntimeConfig);
        if (runtimeConfigKey is null)
        {
            return;
        }

        if (!TryGetElementFromDictionary(extensionData, ExtensionKeyRuntimeConfig, out var runtimeConfigElement)
            || runtimeConfigElement.ValueKind != JsonValueKind.Object)
        {
            extensionData.Remove(runtimeConfigKey);
            return;
        }

        var sanitizedRuntimeConfig = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in runtimeConfigElement.EnumerateObject())
        {
            if (string.Equals(property.Name, RuntimeConfigIngestSubscriptionKeyKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!IsPersistableRuntimeConfigKey(property.Name))
            {
                continue;
            }

            sanitizedRuntimeConfig[property.Name] = property.Value.Clone();
        }

        if (sanitizedRuntimeConfig.Count == 0)
        {
            extensionData.Remove(runtimeConfigKey);
            return;
        }

        extensionData[runtimeConfigKey] = JsonSerializer.SerializeToElement(sanitizedRuntimeConfig, JsonOptions);
    }

    private static bool IsPersistableRuntimeConfigKey(string key)
    {
        return string.Equals(key, RuntimeConfigIngestBaseUrlKey, StringComparison.OrdinalIgnoreCase)
               || string.Equals(key, RuntimeConfigGameTypeKey, StringComparison.OrdinalIgnoreCase)
             || string.Equals(key, RuntimeConfigRefreshIntervalSecondsKey, StringComparison.OrdinalIgnoreCase)
             || string.Equals(key, RuntimeConfigPortalPluginHealthEnabledKey, StringComparison.OrdinalIgnoreCase)
             || string.Equals(key, RuntimeConfigPortalPluginHealthMinPowerKey, StringComparison.OrdinalIgnoreCase);
    }

    private static void RemoveCaseInsensitiveKeys(IDictionary<string, JsonElement> extensionData, string key)
    {
        var matchingKeys = extensionData.Keys
            .Where(candidate => string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        foreach (var matchingKey in matchingKeys)
        {
            extensionData.Remove(matchingKey);
        }
    }

    private static string? GetCaseInsensitiveKey(IDictionary<string, JsonElement> extensionData, string key)
    {
        return extensionData.Keys.FirstOrDefault(candidate =>
            string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryGetElementFromDictionary(
        IDictionary<string, JsonElement>? extensionData,
        string key,
        out JsonElement value)
    {
        if (extensionData is null)
        {
            value = default;
            return false;
        }

        var matchingKey = extensionData.Keys.FirstOrDefault(candidate =>
            string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase));

        if (matchingKey is null)
        {
            value = default;
            return false;
        }

        value = extensionData[matchingKey];
        return true;
    }

    private static void ApplySuccessfulStateMutation(
        Cod4xPluginRuntimeState runtimeState,
        Cod4xPluginOperationRequest request,
        string? effectiveVersion)
    {
        runtimeState.LastOperationId = request.OperationId;
        runtimeState.LastOperationStatus = request.Action == Cod4xPluginOperationAction.Rollback
            ? Cod4xPluginOperationStatus.RollbackSucceeded
            : Cod4xPluginOperationStatus.Succeeded;
        runtimeState.LastOperationUtc = DateTimeOffset.UtcNow;
        runtimeState.LastError = null;

        if (request.Action == Cod4xPluginOperationAction.Unload)
        {
            runtimeState.CurrentVersion = null;
            return;
        }

        var previousCurrentVersion = runtimeState.CurrentVersion?.Trim();
        if (request.Action == Cod4xPluginOperationAction.Install
            && !string.IsNullOrWhiteSpace(previousCurrentVersion)
            && !string.Equals(previousCurrentVersion, effectiveVersion, StringComparison.OrdinalIgnoreCase))
        {
            runtimeState.PreviousKnownGoodVersion = previousCurrentVersion;
        }

        runtimeState.CurrentVersion = effectiveVersion;
    }

    private async Task PersistCredentialPresentationAsync(
        IRepositoryApiClient repositoryApiClient, Guid serverId, Cod4xPluginSettingsDocument settings,
        string operationId, CancellationToken ct)
    {
        var result = await repositoryApiClient.GameServerConfigurations.V1.GetConfigurations(serverId, ct).ConfigureAwait(false);
        var document = result.Result?.Data?.Items?.FirstOrDefault(static item =>
            string.Equals(item.Namespace, Cod4xPluginSettingsConstants.Namespace, StringComparison.OrdinalIgnoreCase));
        if (!result.IsSuccess || document is null ||
            !TryDeserializeSettings(document.Configuration, out var latest) || latest is null)
        {
            _logger.LogWarning("Unable to refresh credential operation presentation for server {ServerId}; journal state remains authoritative", serverId);
            return;
        }
        latest.RuntimeState = settings.RuntimeState;
        if (settings.OperationRequest is null && latest.OperationRequest?.OperationId == operationId)
        {
            latest.OperationRequest = null;
        }
        IDictionary<string, JsonElement>? source = settings.ExtensionData;
        foreach (var key in new[] { ExtensionKeyHealthReport, ExtensionKeyRolloutEvaluation, ExtensionKeyRollout, ExtensionKeyHealthReportChannel })
        {
            if (TryGetElementFromDictionary(source, key, out var value))
            {
                latest.ExtensionData ??= new Dictionary<string, JsonElement>();
                latest.ExtensionData[key] = value;
            }
        }
        SanitizeSensitiveRuntimeConfigData(latest);
        _ = await TryPersistSettingsAsync(repositoryApiClient, serverId, latest, ct).ConfigureAwait(false);
    }

    private async Task<bool> TryPersistSettingsAsync(
        IRepositoryApiClient repositoryApiClient,
        Guid serverId,
        Cod4xPluginSettingsDocument settings,
        CancellationToken ct)
    {
        try
        {
            settings.SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion;

            var payload = JsonSerializer.Serialize(settings, JsonOptions);
            var upsertResult = await repositoryApiClient.GameServerConfigurations.V1.UpsertConfiguration(
                    serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    new UpsertConfigurationDto { Configuration = payload },
                    ct)
                .ConfigureAwait(false);

            if (!upsertResult.IsSuccess)
            {
                _logger.LogWarning(
                    "Failed to persist CoD4x plugin lifecycle state for server {ServerId}: status {StatusCode}",
                    serverId,
                    upsertResult.StatusCode);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Exception persisting CoD4x plugin lifecycle state for server {ServerId}", serverId);
            return false;
        }
    }

    private bool TryBeginOperation(Guid serverId, string operationId)
    {
        if (_inFlightOperations.TryGetValue(serverId, out var existingOperationId))
        {
            if (string.Equals(existingOperationId, operationId, StringComparison.Ordinal))
            {
                return false;
            }

            _logger.LogDebug(
                "Skipping CoD4x lifecycle operation {OperationId} for server {ServerId} because operation {ExistingOperationId} is still in-flight",
                operationId,
                serverId,
                existingOperationId);
            return false;
        }

        return _inFlightOperations.TryAdd(serverId, operationId);
    }

    private void CompleteOperation(Guid serverId, string operationId)
    {
        if (_inFlightOperations.TryGetValue(serverId, out var existingOperationId)
            && string.Equals(existingOperationId, operationId, StringComparison.Ordinal))
        {
            _inFlightOperations.TryRemove(serverId, out _);
        }
    }

    private static bool IsTerminalDuplicateRequest(
        Cod4xPluginRuntimeState? runtimeState,
        Cod4xPluginOperationRequest request)
    {
        if (runtimeState is null || string.IsNullOrWhiteSpace(runtimeState.LastOperationId))
        {
            return false;
        }

        if (!string.Equals(runtimeState.LastOperationId, request.OperationId, StringComparison.Ordinal))
        {
            return false;
        }

        return runtimeState.LastOperationStatus is Cod4xPluginOperationStatus.Succeeded
            or Cod4xPluginOperationStatus.Failed
            or Cod4xPluginOperationStatus.RollbackSucceeded
            or Cod4xPluginOperationStatus.RollbackFailed;
    }

    private static bool TryNormalizeAndValidateRequest(
        Cod4xPluginOperationRequest? request,
        out Cod4xPluginOperationRequest? normalized,
        out string? error)
    {
        normalized = null;
        error = null;

        if (request is null)
        {
            return false;
        }

        var operationId = request.OperationId?.Trim();
        var targetVersion = request.TargetVersion?.Trim();
        var requestedBy = request.RequestedBy?.Trim();

        request.OperationId = operationId;
        request.TargetVersion = targetVersion;
        request.RequestedBy = requestedBy;
        normalized = request;

        if (string.IsNullOrWhiteSpace(operationId))
        {
            error = "Operation request is missing operationId.";
            return true;
        }

        if (operationId.Length > Cod4xPluginSettingsConstants.MaxOperationIdLength)
        {
            error = "Operation request operationId exceeds the maximum length.";
            return true;
        }

        if (request.Action is not (Cod4xPluginOperationAction.Install or
            Cod4xPluginOperationAction.Rollback or Cod4xPluginOperationAction.Unload))
        {
            error = "Operation request action is invalid.";
            return true;
        }

        if (!string.IsNullOrWhiteSpace(requestedBy)
            && requestedBy.Length > Cod4xPluginSettingsConstants.MaxRequestedByLength)
        {
            error = "Operation request requestedBy exceeds the maximum length.";
            return true;
        }

        return true;
    }

    private static bool TryResolvePluginArtifact(
        Cod4xPluginSettingsDocument settings,
        Cod4xPluginOperationRequest request,
        string version,
        out string artifactPath,
        out string rootDirectory,
        out string extension,
        out string error)
    {
        rootDirectory = string.Empty;
        extension = string.Empty;
        if (!TryResolveArtifactPath(request, out artifactPath, out error) ||
            !TryNormalizePluginRootDirectory(settings.PluginRootDirectory, out rootDirectory, out error) ||
            !TryResolvePluginBinaryExtension(artifactPath, out extension, out error))
        {
            return false;
        }
        return TryValidateArtifactTarget(request, artifactPath, version, null, out error);
    }

    private static bool TryValidateArtifactTarget(
        Cod4xPluginOperationRequest request,
        string artifactPath,
        string version,
        GameServerPlatform? serverPlatform,
        out string error)
    {
        if (!TryResolveArtifactBlobReference(request, artifactPath, out var blob, out error))
        {
            return false;
        }

        var segments = blob.BlobPath.Split('/');
        if (segments.Length != 5
            || segments[0] != "releases"
            || !string.Equals(segments[1], version, StringComparison.Ordinal)
            || segments[3] != "x86")
        {
            error = "Plugin artifact blob path does not match the effective target version and release layout.";
            return false;
        }

        var artifactPlatform = (segments[2], segments[4]) switch
        {
            ("linux", "portal-cod4x-plugin.so") => GameServerPlatform.Linux,
            ("windows", "portal-cod4x-plugin.dll") => GameServerPlatform.Windows,
            _ => GameServerPlatform.Unknown
        };
        if (artifactPlatform == GameServerPlatform.Unknown
            || (serverPlatform.HasValue && serverPlatform.Value != artifactPlatform))
        {
            error = "Plugin artifact blob path does not match the game server platform.";
            return false;
        }

        return true;
    }

    private static bool TryResolveArtifactPath(
        Cod4xPluginOperationRequest request,
        out string artifactPath,
        out string error)
    {
        artifactPath = string.Empty;
        error = string.Empty;

        if (!TryGetExtensionDataString(request.ExtensionData, "artifactPath", out var rawArtifactPath))
        {
            error = "Operation request is missing artifactPath in extension data.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawArtifactPath))
        {
            error = "Operation request artifactPath is empty.";
            return false;
        }

        if (!TryGetCanonicalPath(rawArtifactPath.Trim(), out artifactPath, out error))
        {
            return false;
        }

        if (!TryResolveTrustedArtifactRoot(out var trustedRootPath, out error))
        {
            return false;
        }

        if (!IsPathUnderRoot(artifactPath, trustedRootPath))
        {
            error = "Operation request artifactPath is outside trusted plugin artifact root.";
            return false;
        }

        return true;
    }

    private static bool TryGetExtensionDataString(
        IReadOnlyDictionary<string, JsonElement>? extensionData,
        string key,
        out string? value)
    {
        value = null;

        if (extensionData is null || extensionData.Count == 0)
        {
            return false;
        }

        var match = extensionData.FirstOrDefault(pair =>
            string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(match.Key))
        {
            return false;
        }

        if (match.Value.ValueKind == JsonValueKind.String)
        {
            value = match.Value.GetString();
            return true;
        }

        if (match.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
        {
            value = match.Value.ToString();
            return true;
        }

        return false;
    }

    private async Task<ArtifactStageResult> TryStageArtifactFromBlobAsync(
        Cod4xPluginOperationRequest request,
        string artifactPath,
        CancellationToken ct)
    {
        if (!TryResolveArtifactBlobReference(request, artifactPath, out var blobReference, out var resolveError))
        {
            return ArtifactStageResult.Failure(resolveError);
        }

        try
        {
            var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
            {
                ManagedIdentityClientId = Environment.GetEnvironmentVariable("AZURE_CLIENT_ID")
            });

            var storageAccountEndpoint = new Uri($"https://{blobReference.StorageAccountName}.blob.core.windows.net");
            var blobServiceClient = new BlobServiceClient(storageAccountEndpoint, credential);
            var blobClient = blobServiceClient
                .GetBlobContainerClient(blobReference.ContainerName)
                .GetBlobClient(blobReference.BlobPath);

            var stream = new MemoryStream();
            try
            {
                await using var source = await _openArtifactAsync(blobClient, ct).ConfigureAwait(false);
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var remaining = MaxPluginArtifactBytes - (int)stream.Length;
                    var count = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), ct).ConfigureAwait(false);
                    if (count == 0)
                    {
                        break;
                    }

                    if (count > remaining)
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                        return ArtifactStageResult.Failure($"Artifact staging failed: blob exceeds the {MaxPluginArtifactBytes}-byte limit.");
                    }

                    var requiredCapacity = (int)stream.Length + count;
                    if (requiredCapacity > stream.Capacity)
                    {
                        stream.Capacity = Math.Min(MaxPluginArtifactBytes, Math.Max(requiredCapacity, Math.Max(stream.Capacity * 2, 256)));
                    }

                    await stream.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                }

                stream.Position = 0;
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            _logger.LogInformation(
                "Staged CoD4x artifact blob {BlobPath} from storage account {StorageAccountName} container {ContainerName} for {ArtifactPath}",
                blobReference.BlobPath,
                blobReference.StorageAccountName,
                blobReference.ContainerName,
                artifactPath);

            return ArtifactStageResult.Success(stream);
        }
        catch (Exception ex) when (ex is RequestFailedException or CredentialUnavailableException or AuthenticationFailedException or IOException or HttpRequestException or UnauthorizedAccessException or UriFormatException)
        {
            _logger.LogWarning(
                ex,
                "Failed to stage CoD4x artifact from storage account {StorageAccountName} container {ContainerName} blob {BlobPath} to {ArtifactPath}",
                blobReference.StorageAccountName,
                blobReference.ContainerName,
                blobReference.BlobPath,
                artifactPath);

            return ArtifactStageResult.Failure($"Artifact staging failed: {ex.Message}");
        }
    }

    private static bool TryResolveArtifactBlobReference(
        Cod4xPluginOperationRequest request,
        string artifactPath,
        out ArtifactBlobReference blobReference,
        out string error)
    {
        blobReference = default;
        error = string.Empty;

        if (!TryGetExtensionDataString(request.ExtensionData, ExtensionKeyArtifactStorageAccountName, out var storageAccountName)
            || string.IsNullOrWhiteSpace(storageAccountName))
        {
            error = $"Operation request extension data is missing {ExtensionKeyArtifactStorageAccountName}.";
            return false;
        }

        storageAccountName = storageAccountName.Trim();
        if (!IsValidStorageAccountName(storageAccountName))
        {
            error = $"Operation request extension data {ExtensionKeyArtifactStorageAccountName} is invalid.";
            return false;
        }

        if (!TryGetExtensionDataString(request.ExtensionData, ExtensionKeyArtifactContainerName, out var containerName)
            || string.IsNullOrWhiteSpace(containerName))
        {
            error = $"Operation request extension data is missing {ExtensionKeyArtifactContainerName}.";
            return false;
        }

        containerName = containerName.Trim();
        if (!IsValidContainerName(containerName))
        {
            error = $"Operation request extension data {ExtensionKeyArtifactContainerName} is invalid.";
            return false;
        }

        if (!TryDeriveBlobPathFromArtifactPath(artifactPath, out var derivedBlobPath, out error))
        {
            return false;
        }

        string blobPath = derivedBlobPath;
        if (TryGetExtensionDataString(request.ExtensionData, ExtensionKeyArtifactBlobPath, out var blobPathFromRequest)
            && !string.IsNullOrWhiteSpace(blobPathFromRequest))
        {
            var requestedBlobPath = NormalizeBlobPath(blobPathFromRequest);
            if (!IsValidBlobPath(requestedBlobPath))
            {
                error = "Artifact blob path is invalid.";
                return false;
            }

            if (!string.Equals(requestedBlobPath, derivedBlobPath, StringComparison.Ordinal))
            {
                error = "Artifact blob path does not match artifactPath under trusted root.";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(blobPath))
        {
            error = "Artifact blob path is empty.";
            return false;
        }

        if (!IsValidBlobPath(blobPath))
        {
            error = "Artifact blob path is invalid.";
            return false;
        }

        blobReference = new ArtifactBlobReference(
            storageAccountName,
            containerName,
            blobPath);
        return true;
    }

    private static bool TryDeriveBlobPathFromArtifactPath(string artifactPath, out string blobPath, out string error)
    {
        blobPath = string.Empty;
        error = string.Empty;

        if (!TryResolveTrustedArtifactRoot(out var trustedRootPath, out error))
        {
            return false;
        }

        var relativePath = Path.GetRelativePath(trustedRootPath, artifactPath);
        if (string.IsNullOrWhiteSpace(relativePath)
            || relativePath.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(relativePath))
        {
            error = "Artifact blob path could not be derived from artifactPath under trusted root.";
            return false;
        }

        blobPath = NormalizeBlobPath(relativePath);
        if (string.IsNullOrWhiteSpace(blobPath))
        {
            error = "Artifact blob path is empty.";
            return false;
        }

        if (!IsValidBlobPath(blobPath))
        {
            error = "Artifact blob path is invalid.";
            return false;
        }

        return true;
    }

    private static string NormalizeBlobPath(string value)
    {
        return value.Trim().Replace('\\', '/').TrimStart('/');
    }

    private static bool IsValidStorageAccountName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length is < 3 or > 24)
        {
            return false;
        }

        return value.All(static ch => (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'));
    }

    private static bool IsValidContainerName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length is < 3 or > 63)
        {
            return false;
        }

        if (value.StartsWith('-') || value.EndsWith('-'))
        {
            return false;
        }

        if (value.Contains("--", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in value)
        {
            var isLowercaseLetter = ch >= 'a' && ch <= 'z';
            var isDigit = ch >= '0' && ch <= '9';
            if (!isLowercaseLetter && !isDigit && ch != '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidBlobPath(string value)
    {
        var normalized = value.Replace('\\', '/').Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        if (normalized.Contains("//", StringComparison.Ordinal)
            || normalized.Contains('?', StringComparison.Ordinal)
            || normalized.Contains('#', StringComparison.Ordinal)
            || normalized.Contains('%', StringComparison.Ordinal))
        {
            return false;
        }

        if (normalized.StartsWith('/') || normalized.EndsWith('/'))
        {
            return false;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                return false;
            }

            if (segment.Contains('\\') || segment.Contains(':'))
            {
                return false;
            }

            foreach (var ch in segment)
            {
                if (char.IsControl(ch))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryNormalizePluginRootDirectory(string? pluginRootDirectory, out string normalizedRootDirectory, out string error)
    {
        normalizedRootDirectory = string.Empty;
        error = string.Empty;

        var normalized = string.IsNullOrWhiteSpace(pluginRootDirectory)
            ? "/plugins"
            : pluginRootDirectory.Trim();

        normalized = normalized.Replace('\\', '/');
        if (!normalized.StartsWith('/'))
        {
            normalized = $"/{normalized}";
        }

        if (normalized.Length > 1)
        {
            normalized = normalized.TrimEnd('/');
        }

        var segments = normalized
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(static segment => segment.Trim())
            .ToArray();

        if (segments.Any(static segment => segment is "." or ".."))
        {
            error = "cod4xPlugin.pluginRootDirectory contains invalid traversal segments.";
            return false;
        }

        if (segments.Any(static segment => segment.Contains(':')))
        {
            error = "cod4xPlugin.pluginRootDirectory contains invalid path characters.";
            return false;
        }

        normalizedRootDirectory = segments.Length == 0
            ? "/"
            : $"/{string.Join('/', segments)}";

        return true;
    }

    private static bool TryResolvePluginBinaryExtension(string artifactPath, out string extension, out string error)
    {
        extension = string.Empty;
        error = string.Empty;

        var rawExtension = Path.GetExtension(artifactPath)?.Trim();
        if (string.IsNullOrWhiteSpace(rawExtension))
        {
            error = "Plugin artifact path is missing a file extension. Expected .so or .dll.";
            return false;
        }

        if (!string.Equals(rawExtension, ".so", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(rawExtension, ".dll", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Plugin artifact extension '{rawExtension}' is not supported. Expected .so or .dll.";
            return false;
        }

        extension = rawExtension.ToLowerInvariant();
        return true;
    }

    private static bool TryResolveTrustedArtifactRoot(out string trustedRootPath, out string error)
    {
        trustedRootPath = string.Empty;
        error = string.Empty;

        var configuredRoot = Environment.GetEnvironmentVariable(PluginArtifactRootEnvironmentVariable);
        var candidateRoot = string.IsNullOrWhiteSpace(configuredRoot)
            ? DefaultPluginArtifactRoot
            : configuredRoot;

        if (!TryGetCanonicalPath(candidateRoot, out trustedRootPath, out error))
        {
            error = $"Configured trusted plugin artifact root is invalid: {error}";
            return false;
        }

        return true;
    }

    private static bool TryGetCanonicalPath(string rawPath, out string canonicalPath, out string error)
    {
        canonicalPath = string.Empty;
        error = string.Empty;

        try
        {
            canonicalPath = Path.GetFullPath(rawPath);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool IsPathUnderRoot(string fullPath, string rootPath)
    {
        var relativePath = Path.GetRelativePath(rootPath, fullPath);
        if (Path.IsPathRooted(relativePath))
        {
            return false;
        }

        if (string.Equals(relativePath, "..", StringComparison.Ordinal))
        {
            return false;
        }

        var parentPrefix = $"..{Path.DirectorySeparatorChar}";
        var altParentPrefix = $"..{Path.AltDirectorySeparatorChar}";
        return !relativePath.StartsWith(parentPrefix, StringComparison.Ordinal)
               && !relativePath.StartsWith(altParentPrefix, StringComparison.Ordinal);
    }

    private static string BuildRemotePluginPath(string rootDirectory, string extension)
    {
        var normalizedExtension = string.IsNullOrWhiteSpace(extension)
            ? ".so"
            : extension;

        return rootDirectory == "/"
            ? $"/{PluginName}{normalizedExtension}"
            : $"{rootDirectory}/{PluginName}{normalizedExtension}";
    }

    private static string BuildRemotePluginConfigPath(string rootDirectory)
    {
        const string pluginDirectorySegment = "/plugins";
        if (rootDirectory.Equals("/", StringComparison.Ordinal))
        {
            return $"/{PluginConfigFileName}";
        }

        if (rootDirectory.EndsWith(pluginDirectorySegment, StringComparison.OrdinalIgnoreCase))
        {
            var parentDirectory = rootDirectory[..^pluginDirectorySegment.Length].TrimEnd('/');
            if (string.IsNullOrWhiteSpace(parentDirectory))
            {
                return $"/{PluginConfigFileName}";
            }

            return $"{parentDirectory}/{PluginConfigFileName}";
        }

        return $"{rootDirectory}/{PluginConfigFileName}";
    }

    private static string BuildApiFailureMessage<T>(string operation, ApiResult<T> result)
    {
        var error = result.Result?.Errors?.FirstOrDefault();
        var errorCode = error?.Code;
        var errorMessage = error?.Message;
        return string.IsNullOrWhiteSpace(errorCode) && string.IsNullOrWhiteSpace(errorMessage)
            ? $"{operation} returned status {result.StatusCode}."
            : $"{operation} returned status {result.StatusCode} ({errorCode}: {errorMessage}).";
    }

    private void ApplyOperationTelemetry(
        Cod4xPluginSettingsDocument settings,
        Cod4xPluginOperationRequest request,
        Cod4xPluginRuntimeState runtimeState,
        ActionResult actionResult,
        Cod4xPluginOperationStatus operationStatus)
    {
        var report = new HealthReportPayload
        {
            OperationId = request.OperationId,
            Action = request.Action.ToString(),
            Status = operationStatus.ToString(),
            HealthStatus = actionResult.HealthStatus,
            ReportedVersion = actionResult.ReportedVersion,
            RolloutStage = actionResult.RolloutStage,
            RolloutGatePassed = actionResult.RolloutGatePassed,
            LastUpdatedUtc = runtimeState.LastOperationUtc,
            LastError = runtimeState.LastError,
            Details = actionResult.HealthDetails
        };

        var reportElement = JsonSerializer.SerializeToElement(report, JsonOptions);

        runtimeState.ExtensionData ??= new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        runtimeState.ExtensionData[ExtensionKeyHealthReport] = reportElement;
        if (actionResult.RolloutGatePassed.HasValue)
        {
            runtimeState.ExtensionData[ExtensionKeyRolloutGatePassed] = JsonSerializer.SerializeToElement(actionResult.RolloutGatePassed.Value, JsonOptions);
        }

        settings.ExtensionData ??= new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        settings.ExtensionData[ExtensionKeyHealthReport] = reportElement;

        var rolloutPayload = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (request.ExtensionData is not null)
        {
            if (TryGetRolloutObject(request.ExtensionData) is JsonElement existingRollout)
            {
                foreach (var property in existingRollout.EnumerateObject())
                {
                    rolloutPayload[property.Name] = property.Value.Clone();
                }
            }

            CopyRolloutDirective(request.ExtensionData, rolloutPayload, ExtensionKeyRolloutStage);
            CopyRolloutDirective(request.ExtensionData, rolloutPayload, ExtensionKeyRolloutApproved);
            CopyRolloutDirective(request.ExtensionData, rolloutPayload, ExtensionKeyRolloutCanaryHealthy);
            CopyRolloutDirective(request.ExtensionData, rolloutPayload, ExtensionKeyRolloutSoakUntilUtc);
        }

        if (!rolloutPayload.ContainsKey(ExtensionKeyRolloutStage) && !string.IsNullOrWhiteSpace(actionResult.RolloutStage))
        {
            rolloutPayload[ExtensionKeyRolloutStage] = JsonSerializer.SerializeToElement(actionResult.RolloutStage, JsonOptions);
        }

        if (rolloutPayload.Count > 0)
        {
            settings.ExtensionData[ExtensionKeyRollout] = JsonSerializer.SerializeToElement(rolloutPayload, JsonOptions);
        }

        var rolloutEvaluation = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            [ExtensionKeyRolloutGatePassed] = actionResult.RolloutGatePassed,
            ["evaluatedAtUtc"] = runtimeState.LastOperationUtc,
            ["healthStatus"] = actionResult.HealthStatus
        };

        settings.ExtensionData[ExtensionKeyRolloutEvaluation] = JsonSerializer.SerializeToElement(rolloutEvaluation, JsonOptions);

        if (TryGetHealthReportChannel(request, out var channel))
        {
            settings.ExtensionData[ExtensionKeyHealthReportChannel] = JsonSerializer.SerializeToElement(channel, JsonOptions);
        }
    }

    private static bool TryEvaluateRolloutDecision(
        Cod4xPluginOperationRequest request,
        out RolloutDecision decision,
        out string error)
    {
        decision = RolloutDecision.Default;
        error = string.Empty;

        var extensionData = request.ExtensionData;
        if (extensionData is null || extensionData.Count == 0)
        {
            return true;
        }

        var rolloutObject = TryGetRolloutObject(extensionData);

        var stage = TryGetString(extensionData, rolloutObject, ExtensionKeyRolloutStage);
        if (!string.IsNullOrWhiteSpace(stage))
        {
            decision.Stage = Truncate(stage, Cod4xPluginSettingsConstants.MaxVersionLength) ?? decision.Stage;
        }

        if (TryGetRolloutElement(extensionData, rolloutObject, ExtensionKeyRolloutApproved, out var approvedElement))
        {
            if (!TryParseRolloutBoolean(approvedElement, out var approved))
            {
                decision.GatePassed = false;
                error = "Rollout approval gate value is invalid. Expected a boolean.";
                return false;
            }

            if (!approved)
            {
                decision.GatePassed = false;
                error = "Rollout promotion is not approved for this operation request.";
                return false;
            }
        }

        if (TryGetRolloutElement(extensionData, rolloutObject, ExtensionKeyRolloutCanaryHealthy, out var canaryHealthyElement))
        {
            if (!TryParseRolloutBoolean(canaryHealthyElement, out var canaryHealthy))
            {
                decision.GatePassed = false;
                error = "Rollout canary health gate value is invalid. Expected a boolean.";
                return false;
            }

            if (!canaryHealthy)
            {
                decision.GatePassed = false;
                error = "Rollout canary health gate failed for this operation request.";
                return false;
            }
        }

        if (TryGetRolloutElement(extensionData, rolloutObject, ExtensionKeyRolloutSoakUntilUtc, out var soakUntilElement))
        {
            if (!TryParseUtcDateTimeOffset(soakUntilElement, out var soakUntilUtc))
            {
                decision.GatePassed = false;
                error = "Rollout soak-until value is invalid. Expected a UTC timestamp string.";
                return false;
            }

            if (DateTimeOffset.UtcNow < soakUntilUtc)
            {
                decision.GatePassed = false;
                error = $"Rollout soak period has not elapsed. Earliest promotion time is {soakUntilUtc:O}.";
                return false;
            }
        }

        decision.GatePassed = true;
        return true;
    }

    private static bool TryGetHealthReportChannel(Cod4xPluginOperationRequest request, out string channel)
    {
        channel = string.Empty;
        var extensionData = request.ExtensionData;
        if (extensionData is null)
        {
            return false;
        }

        var rolloutObject = TryGetRolloutObject(extensionData);
        var value = TryGetString(extensionData, rolloutObject, ExtensionKeyHealthReportChannel);
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        channel = value.Trim();
        return channel.Length > 0;
    }

    private static JsonElement? TryGetRolloutObject(IReadOnlyDictionary<string, JsonElement> extensionData)
    {
        var rolloutPair = extensionData.FirstOrDefault(static pair =>
            string.Equals(pair.Key, ExtensionKeyRollout, StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(rolloutPair.Key))
        {
            return null;
        }

        return rolloutPair.Value.ValueKind == JsonValueKind.Object
            ? rolloutPair.Value
            : null;
    }

    private static bool TryGetRolloutElement(
        IReadOnlyDictionary<string, JsonElement> extensionData,
        JsonElement? rolloutObject,
        string key,
        out JsonElement value)
    {
        if (TryGetElementFromDictionary(extensionData, key, out value))
        {
            return true;
        }

        return rolloutObject is not null
               && TryGetPropertyCaseInsensitive(rolloutObject.Value, key, out value);
    }

    private static bool TryGetElementFromDictionary(
        IReadOnlyDictionary<string, JsonElement> source,
        string key,
        out JsonElement value)
    {
        var match = source.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(match.Key))
        {
            value = default;
            return false;
        }

        value = match.Value;
        return true;
    }

    private static void CopyRolloutDirective(
        IReadOnlyDictionary<string, JsonElement> extensionData,
        IDictionary<string, JsonElement> destination,
        string key)
    {
        if (TryGetElementFromDictionary(extensionData, key, out var element))
        {
            destination[key] = element.Clone();
        }
    }

    private static string? TryGetString(IReadOnlyDictionary<string, JsonElement> extensionData, JsonElement? nestedObject, string key)
    {
        var direct = TryGetStringFromDictionary(extensionData, key);
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        return nestedObject is null
            ? null
            : TryGetStringFromObject(nestedObject.Value, key);
    }

    private static string? TryGetStringFromDictionary(IReadOnlyDictionary<string, JsonElement> extensionData, string key)
    {
        var match = extensionData.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(match.Key))
        {
            return null;
        }

        return TryGetElementAsString(match.Value);
    }

    private static string? TryGetStringFromObject(JsonElement element, string key)
    {
        if (!TryGetPropertyCaseInsensitive(element, key, out var value))
        {
            return null;
        }

        return TryGetElementAsString(value);
    }

    private static string? TryGetElementAsString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            _ => null
        };
    }

    private static bool TryParseRolloutBoolean(JsonElement element, out bool value)
    {
        value = false;

        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = element.GetBoolean();
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString();
            return !string.IsNullOrWhiteSpace(raw) && bool.TryParse(raw, out value);
        }

        return false;
    }

    private static bool TryParseUtcDateTimeOffset(JsonElement element, out DateTimeOffset value)
    {
        value = default;

        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var raw = element.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var hasUtcDesignator = raw.EndsWith("Z", StringComparison.OrdinalIgnoreCase)
            || raw.EndsWith("+00:00", StringComparison.Ordinal)
            || raw.EndsWith("-00:00", StringComparison.Ordinal);

        if (!hasUtcDesignator)
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return false;
        }

        if (parsed.Offset != TimeSpan.Zero)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement element, string key, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Length <= maxLength
            ? value
            : value[..maxLength];
    }

    private static bool TryDeserializeSettings(string configuration, out Cod4xPluginSettingsDocument? settings)
    {
        settings = null;

        try
        {
            settings = JsonSerializer.Deserialize<Cod4xPluginSettingsDocument>(configuration, JsonOptions);
            return settings is not null;
        }
        catch (JsonException)
        {
            try
            {
                var normalized = NormalizeBooleanStrings(configuration);
                settings = JsonSerializer.Deserialize<Cod4xPluginSettingsDocument>(normalized, JsonOptions);
                return settings is not null;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    private static string NormalizeBooleanStrings(string json)
    {
        var node = JsonNode.Parse(json);
        if (node is null)
        {
            return json;
        }

        NormalizeBooleanNodes(node);
        return node.ToJsonString();
    }

    private static void NormalizeBooleanNodes(JsonNode node)
    {
        if (node is JsonObject jsonObject)
        {
            var keys = jsonObject.Select(static x => x.Key).ToArray();
            foreach (var key in keys)
            {
                var child = jsonObject[key];
                if (child is null)
                {
                    continue;
                }

                if (child is JsonValue jsonValue
                    && jsonValue.TryGetValue<string>(out var stringValue)
                    && bool.TryParse(stringValue, out var parsedBool))
                {
                    jsonObject[key] = parsedBool;
                    continue;
                }

                NormalizeBooleanNodes(child);
            }

            return;
        }

        if (node is not JsonArray jsonArray)
        {
            return;
        }

        for (var i = 0; i < jsonArray.Count; i++)
        {
            var child = jsonArray[i];
            if (child is null)
            {
                continue;
            }

            if (child is JsonValue jsonValue
                && jsonValue.TryGetValue<string>(out var stringValue)
                && bool.TryParse(stringValue, out var parsedBool))
            {
                jsonArray[i] = parsedBool;
                continue;
            }

            NormalizeBooleanNodes(child);
        }
    }

    private static bool IsValidVersionToken(string version)
    {
        if (string.IsNullOrWhiteSpace(version) || !char.IsLetterOrDigit(version[0]))
        {
            return false;
        }

        for (var i = 1; i < version.Length; i++)
        {
            var current = version[i];
            if (!char.IsLetterOrDigit(current) && current is not '.' and not '_' and not '-')
            {
                return false;
            }
        }

        return true;
    }

    private sealed class ActionResult
    {
        public static ActionResult Success(
            string? effectiveVersion,
            string? healthStatus = null,
            string? healthDetails = null,
            string? reportedVersion = null,
            string? rolloutStage = null,
            bool? rolloutGatePassed = null)
            => new(
                isSuccess: true,
                effectiveVersion: effectiveVersion,
                errorMessage: null,
                healthStatus: healthStatus,
                healthDetails: healthDetails,
                reportedVersion: reportedVersion,
                rolloutStage: rolloutStage,
                rolloutGatePassed: rolloutGatePassed);

        public static ActionResult Pending(string? error)
        {
            var result = Failure(error);
            result.IsPending = true;
            return result;
        }

        public static ActionResult Failure(
            string? errorMessage,
            string? healthStatus = null,
            string? healthDetails = null,
            string? reportedVersion = null,
            string? rolloutStage = null,
            bool? rolloutGatePassed = null)
            => new(
                isSuccess: false,
                effectiveVersion: null,
                errorMessage: errorMessage,
                healthStatus: healthStatus,
                healthDetails: healthDetails,
                reportedVersion: reportedVersion,
                rolloutStage: rolloutStage,
                rolloutGatePassed: rolloutGatePassed);

        private ActionResult(
            bool isSuccess,
            string? effectiveVersion,
            string? errorMessage,
            string? healthStatus,
            string? healthDetails,
            string? reportedVersion,
            string? rolloutStage,
            bool? rolloutGatePassed)
        {
            IsSuccess = isSuccess;
            EffectiveVersion = effectiveVersion;
            ErrorMessage = errorMessage;
            HealthStatus = healthStatus;
            HealthDetails = healthDetails;
            ReportedVersion = reportedVersion;
            RolloutStage = rolloutStage;
            RolloutGatePassed = rolloutGatePassed;
        }

        public bool IsSuccess { get; }
        public bool IsPending { get; private set; }

        public string? EffectiveVersion { get; }

        public string? ErrorMessage { get; }

        public string? HealthStatus { get; }

        public string? HealthDetails { get; }

        public string? ReportedVersion { get; }

        public string? RolloutStage { get; set; }

        public bool? RolloutGatePassed { get; set; }
    }

    private enum PluginProbeState
    {
        Unreachable = 0,
        Drifted = 1,
        Healthy = 2
    }

    private sealed class PluginHealthResult
    {
        public static PluginHealthResult Success(string? details = null) => new(true, null, details);

        public static PluginHealthResult Failure(string? errorMessage, string? details = null) => new(false, errorMessage, details);

        private PluginHealthResult(bool isSuccess, string? errorMessage, string? details)
        {
            IsSuccess = isSuccess;
            ErrorMessage = errorMessage;
            Details = details;
        }

        public bool IsSuccess { get; }

        public string? ErrorMessage { get; }

        public string? Details { get; }
    }

    private sealed class RolloutDecision
    {
        public static RolloutDecision Default => new()
        {
            Stage = "direct",
            GatePassed = true
        };

        public string Stage { get; set; } = "direct";

        public bool GatePassed { get; set; }
    }

    private sealed class HealthReportPayload
    {
        public string? OperationId { get; set; }

        public string? Action { get; set; }

        public string? Status { get; set; }

        public string? HealthStatus { get; set; }

        public string? ReportedVersion { get; set; }

        public string? RolloutStage { get; set; }

        public bool? RolloutGatePassed { get; set; }

        public DateTimeOffset? LastUpdatedUtc { get; set; }

        public string? LastError { get; set; }

        public string? Details { get; set; }
    }

    private sealed class AgentNameDocument
    {
        [JsonPropertyName("gameServerId")]
        public string GameServerId { get; set; } = string.Empty;

        [JsonPropertyName("agentName")]
        public string AgentName { get; set; } = string.Empty;
    }

    private sealed class PluginRuntimeConfigDocument
    {
        [JsonPropertyName("agentName")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? AgentName { get; set; }

        [JsonPropertyName("ingestBaseUrl")]
        public string IngestBaseUrl { get; set; } = string.Empty;

        [JsonPropertyName("ingestSubscriptionKey")]
        public string IngestSubscriptionKey { get; set; } = string.Empty;

        [JsonPropertyName("credentialRotationId")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CredentialRotationId { get; set; }

        [JsonPropertyName("gameType")]
        public string GameType { get; set; } = string.Empty;

        [JsonPropertyName("gameServerId")]
        public string GameServerId { get; set; } = string.Empty;

        [JsonPropertyName("refreshIntervalSeconds")]
        public int RefreshIntervalSeconds { get; set; } = 120;

        [JsonPropertyName("portalPluginHealthEnabled")]
        public bool PortalPluginHealthEnabled { get; set; } = true;

        [JsonPropertyName("portalPluginHealthMinPower")]
        public int PortalPluginHealthMinPower { get; set; } = PortalPluginHealthDefaultMinPower;

        [JsonPropertyName("expectedListenPort")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? ExpectedListenPort { get; set; }

        [JsonPropertyName("expectedBindIp")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ExpectedBindIp { get; set; }
    }

    private readonly record struct PortalPluginHealthCommandRuntimeConfig(bool Enabled, int MinPower);

    private readonly record struct Cod4xCommandSettingsFetchResult(bool Success, Cod4xCommandSettingsDocument? Document)
    {
        public static Cod4xCommandSettingsFetchResult Configured(Cod4xCommandSettingsDocument document)
            => new(true, document);

        public static Cod4xCommandSettingsFetchResult NotConfigured()
            => new(true, null);

        public static Cod4xCommandSettingsFetchResult Failed()
            => new(false, null);
    }

    private readonly record struct ArtifactBlobReference(
        string StorageAccountName,
        string ContainerName,
        string BlobPath);

    private readonly record struct ArtifactStageResult(Stream? Stream, string ErrorMessage)
    {
        public static ArtifactStageResult Success(Stream stream) => new(stream, string.Empty);
        public static ArtifactStageResult Failure(string errorMessage) => new(null, errorMessage);
    }
}
