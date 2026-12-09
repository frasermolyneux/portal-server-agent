using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using MX.Api.Abstractions;

using XtremeIdiots.Portal.Integrations.Servers.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Integrations.Servers.Abstractions.Models.V1.Rcon;
using XtremeIdiots.Portal.Repository.Abstractions.Constants.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Configurations;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Cod4xCommands;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Shared;

namespace XtremeIdiots.Portal.Server.Agent.App.Agents;

public sealed class CoD4xCommandPowerReconciliationService(
    IRepositoryApiClient repositoryApiClient,
    ICoD4xRconApi coD4xRconApi,
    ILogger<CoD4xCommandPowerReconciliationService> logger,
    IServerConfigProvider? configProvider = null) : ICoD4xCommandPowerReconciliationService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex ColorCodeRegex = new(@"\^[0-9]", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex CommandPowerLineRegex = new(
        @"^(?<command>\S+)\s+(?<power>\d{1,3})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex CommandCountRegex = new(
        @"^(?<count>\d+) commands with specified power settings are shown$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex HiddenCountRegex = new(
        @"^\d+ commands are hidden because the required power level for those commands is set to 100 or 0$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex RegisteredCountRegex = new(
        @"^(?<count>\d+) commands$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex ChangeAcknowledgementRegex = new(
        @"^(?:loading nvconfig_v3\.dat\r?\nLoaded nvconfig_v3\.dat 0 errors\r?\n)?changed required power of cmd: (?<command>\S+) to new power: (?<power>\d{1,3})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, RegexTimeout);

    public async Task ReconcileAsync(Guid serverId, string? gameType, CancellationToken ct = default)
    {
        if (!IsCoD4x(gameType))
        {
            return;
        }

        try
        {
            var desiredBuild = await BuildDesiredCommandPowersAsync(serverId, ct).ConfigureAwait(false);
            if (!desiredBuild.Success)
            {
                return;
            }

            if (!desiredBuild.EnforcementEnabled)
            {
                logger.LogDebug(
                    "CoD4x command-power reconciliation skipped for {ServerId}: enforcement disabled",
                    serverId);
                return;
            }

            var commandListResult = await coD4xRconApi.AdminListCommands(serverId, ct).ConfigureAwait(false);
            if (!commandListResult.IsSuccess || commandListResult.Result?.Data is null)
            {
                logger.LogWarning(
                    "CoD4x AdminListCommands failed for {ServerId}: status {StatusCode}",
                    serverId,
                    commandListResult.StatusCode);
                return;
            }

            if (!TryParseCurrentCommandPowers(commandListResult.Result.Data, out var currentPowers))
            {
                logger.LogWarning("CoD4x AdminListCommands returned an incomplete or invalid listing for {ServerId}", serverId);
                return;
            }

            var changedCount = 0;
            var ambiguousCommands = new List<string>();
            var failedCount = 0;
            HashSet<string>? registeredCommands = null;
            if (desiredBuild.DesiredPowersByCommand.Any(desired =>
                    desired.Value < Cod4xCommandSettingsConstants.MaxPower && !currentPowers.ContainsKey(desired.Key)))
            {
                try
                {
                    var registeredResult = await coD4xRconApi.CmdList(serverId, ct).ConfigureAwait(false);
                    if (registeredResult.IsSuccess && registeredResult.Result?.Data is not null &&
                        TryParseRegisteredCommands(registeredResult.Result.Data, out var parsedCommands))
                    {
                        registeredCommands = parsedCommands;
                    }
                    else
                    {
                        logger.LogWarning("CoD4x cmdlist failed or returned an incomplete or invalid listing for {ServerId}", serverId);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "CoD4x cmdlist failed for {ServerId}; unlisted commands remain unconfirmed", serverId);
                }
            }

            foreach (var desired in desiredBuild.DesiredPowersByCommand.OrderBy(static x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!currentPowers.TryGetValue(desired.Key, out var currentPower))
                {
                    if (desired.Value < Cod4xCommandSettingsConstants.MaxPower &&
                        registeredCommands?.Contains(desired.Key) == true)
                    {
                        if (await TrySetCommandPowerAsync(serverId, desired.Key, desired.Value, ct).ConfigureAwait(false))
                        {
                            changedCount++;
                        }
                        else
                        {
                            failedCount++;
                        }
                        continue;
                    }

                    // Power 0 and 100 are indistinguishable in AdminListCommands.
                    ambiguousCommands.Add(desired.Key);
                    continue;
                }

                if (currentPower == desired.Value)
                {
                    continue;
                }

                if (await TrySetCommandPowerAsync(serverId, desired.Key, desired.Value, ct).ConfigureAwait(false))
                {
                    changedCount++;
                }
                else
                {
                    failedCount++;
                }
            }

            logger.LogInformation(
                "CoD4x command-power reconciliation for {ServerId}: desired={DesiredCount}, listed={ListedCount}, changed={ChangedCount}, ignoredUnmanaged={IgnoredUnknownCount}, ambiguousUnlisted={AmbiguousCommands}, failed={FailedCount}",
                serverId,
                desiredBuild.DesiredPowersByCommand.Count,
                currentPowers.Count,
                changedCount,
                desiredBuild.IgnoredUnknownCommandCount,
                string.Join(", ", ambiguousCommands),
                failedCount);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CoD4x command-power reconciliation failed for server {ServerId}", serverId);
        }
    }

    private static bool IsCoD4x(string? gameType)
        => string.Equals(gameType, nameof(GameType.CallOfDuty4x), StringComparison.OrdinalIgnoreCase);

    private async Task<DesiredCommandPowerBuildResult> BuildDesiredCommandPowersAsync(Guid serverId, CancellationToken ct)
    {
        SettingsFetchResult globalFetch;
        SettingsFetchResult serverFetch;
        if (configProvider is not null && configProvider.TryGetCommandSettings(serverId, out var snapshot))
        {
            globalFetch = ParseSnapshot(snapshot.Global, serverId, "global");
            serverFetch = ParseSnapshot(snapshot.Server, serverId, "server");
        }
        else
        {
            globalFetch = await TryFetchCommandSettingsDocumentAsync(
                () => repositoryApiClient.GlobalConfigurations.V1.GetConfiguration(Cod4xCommandSettingsConstants.Namespace, ct),
                serverId,
                "global",
                ct).ConfigureAwait(false);

            serverFetch = await TryFetchCommandSettingsDocumentAsync(
                () => repositoryApiClient.GameServerConfigurations.V1.GetConfiguration(serverId, Cod4xCommandSettingsConstants.Namespace, ct),
                serverId,
                "server",
                ct).ConfigureAwait(false);
        }

        if (!globalFetch.Success || !serverFetch.Success)
        {
            return DesiredCommandPowerBuildResult.Failed();
        }

        var globalEnabled = globalFetch.Success && globalFetch.Document?.Enabled == true;
        var serverEnabled = serverFetch.Success && serverFetch.Document?.Enabled == true;

        // Required behavior: enforce when global is enabled OR server override is enabled.
        var enforcementEnabled = globalEnabled || serverEnabled;

        if (!enforcementEnabled)
        {
            return DesiredCommandPowerBuildResult.Skipped();
        }

        var commandDefaults = new Dictionary<string, int>(
            Cod4xCommandSettingsConstants.BuiltInCommandMinPowerDefaults,
            StringComparer.OrdinalIgnoreCase);

        var rulesByCommand = commandDefaults
            .ToDictionary(
                static x => ResolveCanonicalCommand(x.Key),
                static x => new CommandPowerRule(true, Math.Clamp(x.Value, Cod4xCommandSettingsConstants.MinPower, Cod4xCommandSettingsConstants.MaxPower)),
                StringComparer.OrdinalIgnoreCase);

        var ignoredUnknownCommandCount = 0;

        if (globalEnabled)
        {
            ApplyOverrides(
                globalFetch.Document,
                rulesByCommand,
                ref ignoredUnknownCommandCount);
        }

        if (serverEnabled)
        {
            ApplyOverrides(
                serverFetch.Document,
                rulesByCommand,
                ref ignoredUnknownCommandCount);
        }

        var desiredPowersByCommand = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (command, rule) in rulesByCommand)
        {
            var power = rule.Enabled ? rule.MinPower : Cod4xCommandSettingsConstants.MaxPower;
            var definition = Cod4xCommandCatalogueV1.Find(command)!;
            if (power > definition.MaximumConfigurableMinPower)
            {
                logger.LogWarning(
                    "CoD4x command-power setting for {ServerId} command {Command} exceeds its supported maximum {MaximumPower}; leaving it unchanged",
                    serverId,
                    command,
                    definition.MaximumConfigurableMinPower);
                continue;
            }

            desiredPowersByCommand.Add(command, power);
        }

        return DesiredCommandPowerBuildResult.Enabled(desiredPowersByCommand, ignoredUnknownCommandCount);
    }

    private SettingsFetchResult ParseSnapshot(ConfigurationSnapshotValue value, Guid serverId, string scope)
    {
        if (!value.Exists)
        {
            return SettingsFetchResult.NotConfigured();
        }

        var document = ParseSettingsDocument(value.Configuration);
        if (document is not null)
        {
            return SettingsFetchResult.Configured(document);
        }

        logger.LogWarning(
            "Ignoring {Scope} cod4xCommands settings for {ServerId}: invalid or unsupported payload",
            scope,
            serverId);
        return SettingsFetchResult.Failed();
    }

    private async Task<SettingsFetchResult> TryFetchCommandSettingsDocumentAsync(
        Func<Task<ApiResult<ConfigurationDto>>> fetch,
        Guid serverId,
        string scope,
        CancellationToken ct)
    {
        ApiResult<ConfigurationDto> result;
        try
        {
            result = await fetch().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to fetch {Scope} cod4xCommands settings for {ServerId}",
                scope,
                serverId);
            return SettingsFetchResult.Failed();
        }

        if (result.IsNotFound)
        {
            return SettingsFetchResult.NotConfigured();
        }

        if (!result.IsSuccess || result.Result?.Data is null)
        {
            logger.LogWarning(
                "Failed to fetch {Scope} cod4xCommands settings for {ServerId}: status {StatusCode}",
                scope,
                serverId,
                result.StatusCode);
            return SettingsFetchResult.Failed();
        }

        var document = ParseSettingsDocument(result.Result.Data.Configuration);
        if (document is null)
        {
            logger.LogWarning(
                "Ignoring {Scope} cod4xCommands settings for {ServerId}: invalid or unsupported payload",
                scope,
                serverId);
            return SettingsFetchResult.Failed();
        }

        return SettingsFetchResult.Configured(document);
    }

    private static Cod4xCommandSettingsDocument? ParseSettingsDocument(string? configuration)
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

    private static void ApplyOverrides(
        Cod4xCommandSettingsDocument? document,
        Dictionary<string, CommandPowerRule> rulesByCommand,
        ref int ignoredUnknownCommandCount)
    {
        if (document?.Commands is null)
        {
            return;
        }

        foreach (var commandOverride in document.Commands)
        {
            var definition = Cod4xCommandCatalogueV1.Find(commandOverride.Key.Trim());
            if (definition is null || definition.Provider == Cod4xCommandProvider.ExternalUnverified)
            {
                ignoredUnknownCommandCount++;
                continue;
            }

            var canonicalCommand = definition.Name;
            if (!rulesByCommand.TryGetValue(canonicalCommand, out var currentRule))
            {
                var extendedEntry = commandOverride.Value;
                if (extendedEntry?.Enabled != false && extendedEntry?.MinPower is not int)
                {
                    continue;
                }

                currentRule = new CommandPowerRule(
                    extendedEntry?.Enabled ?? true,
                    extendedEntry?.MinPower is int extendedMinPower
                        ? Math.Clamp(extendedMinPower, Cod4xCommandSettingsConstants.MinPower, Cod4xCommandSettingsConstants.MaxPower)
                        : Cod4xCommandSettingsConstants.MaxPower);
            }

            var overrideEntry = commandOverride.Value;
            if (overrideEntry?.Enabled is bool enabled)
            {
                currentRule = currentRule with { Enabled = enabled };
            }

            if (overrideEntry?.MinPower is int minPower)
            {
                currentRule = currentRule with
                {
                    MinPower = Math.Clamp(minPower, Cod4xCommandSettingsConstants.MinPower, Cod4xCommandSettingsConstants.MaxPower)
                };
            }

            rulesByCommand[canonicalCommand] = currentRule;
        }
    }

    private static string ResolveCanonicalCommand(string command)
    {
        var trimmed = command.Trim();
        return Cod4xCommandCatalogueV1.Find(trimmed)?.Name ?? trimmed;
    }

    private static bool TryParseCurrentCommandPowers(string rawCommandList, out Dictionary<string, int> powersByCommand)
    {
        powersByCommand = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lines = rawCommandList.Split(
            ['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        int? expectedCount = null;
        var hiddenCountSeen = false;
        var footerSeen = false;
        foreach (var rawLine in lines)
        {
            var line = ColorCodeRegex.Replace(rawLine, string.Empty).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var countMatch = CommandCountRegex.Match(line);
            if (countMatch.Success && expectedCount is null && int.TryParse(countMatch.Groups["count"].Value, out var count))
            {
                expectedCount = count;
                continue;
            }

            if (expectedCount is not null && !hiddenCountSeen && HiddenCountRegex.IsMatch(line))
            {
                hiddenCountSeen = true;
                continue;
            }

            if (hiddenCountSeen && !footerSeen && line == "Type cmdlist to get a complete list of all commands")
            {
                footerSeen = true;
                continue;
            }

            var match = CommandPowerLineRegex.Match(line);
            if (expectedCount is not null || !match.Success ||
                !int.TryParse(match.Groups["power"].Value, out var power) ||
                power is < 1 or > 99 ||
                !powersByCommand.TryAdd(ResolveCanonicalCommand(match.Groups["command"].Value), power))
            {
                return false;
            }
        }

        return footerSeen && expectedCount == powersByCommand.Count;
    }

    private static bool TryParseRegisteredCommands(string rawCommandList, out HashSet<string> commands)
    {
        commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? expectedCount = null;
        foreach (var rawLine in rawCommandList.Split(
                     ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = ColorCodeRegex.Replace(rawLine, string.Empty).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var countMatch = RegisteredCountRegex.Match(line);
            if (countMatch.Success && expectedCount is null && int.TryParse(countMatch.Groups["count"].Value, out var count))
            {
                expectedCount = count;
                continue;
            }

            if (expectedCount is not null || line.Any(char.IsWhiteSpace) || !commands.Add(line))
            {
                return false;
            }
        }

        return expectedCount == commands.Count;
    }

    private async Task<bool> TrySetCommandPowerAsync(
        Guid serverId,
        string command,
        int minPower,
        CancellationToken ct)
    {
        var response = await coD4xRconApi.AdminChangeCommandPower(
            serverId,
            new CoD4xAdminChangeCommandPowerRequestDto
            {
                Command = command,
                MinPower = minPower
            },
            ct).ConfigureAwait(false);

        if (!response.IsSuccess)
        {
            logger.LogWarning(
                "AdminChangeCommandPower failed for {ServerId} command {Command}: status {StatusCode}",
                serverId,
                command,
                response.StatusCode);
            return false;
        }

        var commandOutput = ColorCodeRegex.Replace(response.Result?.Data ?? string.Empty, string.Empty).Trim();
        var acknowledgement = ChangeAcknowledgementRegex.Match(commandOutput);
        if (!acknowledgement.Success ||
            !string.Equals(ResolveCanonicalCommand(acknowledgement.Groups["command"].Value), command, StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(acknowledgement.Groups["power"].Value, out var acknowledgedPower) ||
            acknowledgedPower != minPower)
        {
            logger.LogWarning(
                "AdminChangeCommandPower returned an invalid or unsuccessful acknowledgement for {ServerId} command {Command}: {Output}",
                serverId,
                command,
                commandOutput);
            return false;
        }

        return true;
    }

    private sealed record CommandPowerRule(bool Enabled, int MinPower);

    private sealed record SettingsFetchResult(bool Success, Cod4xCommandSettingsDocument? Document)
    {
        public static SettingsFetchResult Configured(Cod4xCommandSettingsDocument document) => new(true, document);

        public static SettingsFetchResult NotConfigured() => new(true, null);

        public static SettingsFetchResult Failed() => new(false, null);
    }

    private sealed record DesiredCommandPowerBuildResult(
        bool Success,
        bool EnforcementEnabled,
        Dictionary<string, int> DesiredPowersByCommand,
        int IgnoredUnknownCommandCount)
    {
        public static DesiredCommandPowerBuildResult Enabled(Dictionary<string, int> desiredPowersByCommand, int ignoredUnknownCommandCount)
            => new(true, true, desiredPowersByCommand, ignoredUnknownCommandCount);

        public static DesiredCommandPowerBuildResult Skipped()
            => new(true, false, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), 0);

        public static DesiredCommandPowerBuildResult Failed()
            => new(false, false, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), 0);
    }
}
