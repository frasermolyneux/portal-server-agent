using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics;

using Azure.Storage.Blobs;
using MX.GeoLocation.Api.Client.V1;

using XtremeIdiots.Portal.Repository.Abstractions.Constants.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Voice;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Server.Agent.App.Agents;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Voice;

namespace XtremeIdiots.Portal.Server.Agent.App.Voice;

internal sealed class VoiceCollector(
    IServiceScopeFactory scopes,
    ITeamSpeakQueryFactory queries,
    VoiceObservationBuilder observations,
    IServerLock serverLock,
    VoiceCollectorOptions options,
    ILogger<VoiceCollector> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<Guid, (CancellationTokenSource Cancellation, Task Task)> _workers = [];
    private readonly VoiceIconSync _icons = new(logger, timeProvider ?? TimeProvider.System);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("TeamSpeak voice collection is disabled.");
            return;
        }
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var inventoryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), _time);
                    using var inventoryToken = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, inventoryTimeout.Token);
                    await PollAsync(inventoryToken.Token, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Do not log API bodies, transport exceptions, settings, IPs or nicknames.
                    logger.LogError("Voice inventory poll failed ({FailureType}).", ex.GetType().Name);
                }
                await Task.Delay(TimeSpan.FromSeconds(options.PollIntervalSeconds), _time, stoppingToken);
            }
        }
        finally
        {
            foreach (var worker in _workers.Values)
            {
                await worker.Cancellation.CancelAsync();
            }
            try { await Task.WhenAll(_workers.Values.Select(w => w.Task)); }
            finally
            {
                foreach (var worker in _workers.Values)
                {
                    worker.Cancellation.Dispose();
                }
                _workers.Clear();
            }
        }
    }

    internal async Task PollAsync(CancellationToken ct, CancellationToken lifetime)
    {
        await using var scope = scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepositoryApiClient>();
        var servers = new List<Guid>();
        var seen = new HashSet<Guid>();
        while (true)
        {
            var result = await repository.GameServers.V1.GetGameServers(
                gameTypes: [GameType.TeamSpeak3], gameServerIds: null, filter: null,
                skipEntries: servers.Count, takeEntries: 50, order: null, cancellationToken: ct);
            if (!result.IsSuccess || result.Result?.Data?.Items is null)
            {
                throw new HttpRequestException("Voice inventory retrieval failed.");
            }

            var page = result.Result.Data.Items.ToArray();
            if (page.Length > 50 || page.Any(s => s.GameType != GameType.TeamSpeak3 ||
                s.GameServerId == Guid.Empty || !seen.Add(s.GameServerId)))
            {
                throw new InvalidDataException("Invalid voice inventory.");
            }

            servers.AddRange(page.Select(s => s.GameServerId));
            if (page.Length < 50)
            {
                break;
            }
        }
        foreach (var serverId in _workers.Keys.Except(servers).ToArray())
        {
            var worker = _workers[serverId];
            await worker.Cancellation.CancelAsync();
            try { await worker.Task; }
            finally { worker.Cancellation.Dispose(); _workers.Remove(serverId); }
        }
        foreach (var serverId in servers)
        {
            if (!_workers.ContainsKey(serverId))
            {
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                _workers.Add(serverId, (cancellation, CollectLoopAsync(serverId, cancellation.Token)));
            }
        }
    }

    private async Task CollectLoopAsync(Guid serverId, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var started = _time.GetTimestamp();
                try { await CollectServerAsync(serverId, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    logger.LogError("Voice collection failed for {ServerId} ({FailureType}).", serverId, ex.GetType().Name);
                }
                var remaining = TimeSpan.FromSeconds(options.PollIntervalSeconds) - _time.GetElapsedTime(started);
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, _time, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task CollectServerAsync(Guid serverId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepositoryApiClient>();
        using var setupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10), _time);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct, setupTimeout.Token);
        var configuration = await repository.GameServerConfigurations.V1.GetConfigurations(serverId, setup.Token);
        if (!configuration.IsSuccess || configuration.Result?.Data?.Items is null)
        {
            throw new HttpRequestException("Voice settings retrieval failed.");
        }

        var matches = configuration.Result.Data.Items
            .Where(c => string.Equals(c.Namespace, TeamSpeakQuerySettingsConstants.Namespace, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].Configuration))
        {
            throw new InvalidDataException("A single TeamSpeak settings document is required.");
        }

        var settings = JsonSerializer.Deserialize<TeamSpeakQuerySettingsDocument>(matches[0].Configuration!, JsonOptions);
        if (!new TeamSpeakQuerySettingsValidator().Validate(settings).IsValid ||
            string.Equals(settings!.Username?.Trim(), "serveradmin", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Valid dedicated TeamSpeak query credentials are required.");
        }

        if (!await serverLock.TryAcquireAsync(serverId, setup.Token))
        {
            return;
        }

        using var owned = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renewal = RenewAsync(serverId, owned);
        ITeamSpeakQuery? query = null;
        try
        {
            VoiceObservationDto observation;
            var step = "Connect";
            try
            {
                using var collectionTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), _time);
                using var collection = CancellationTokenSource.CreateLinkedTokenSource(owned.Token, collectionTimeout.Token);
                query = await queries.ConnectAsync(settings, collection.Token);
                observation = await observations.CollectAsync(query, collection.Token, current => step = current,
                    reasons => logger.LogInformation("Voice observation incomplete for {ServerId}: {Reasons}.", serverId, reasons));
                collection.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (!owned.IsCancellationRequested)
            {
                // Only InvalidDataException messages are ours and data-free; other messages may echo server values.
                logger.LogWarning("TeamSpeak observation failed for {ServerId} at {Step} ({FailureType}: {Reason}).",
                    serverId, step, ex.GetType().Name, ex is InvalidDataException ? ex.Message : "not logged");
                observation = new VoiceObservationDto
                {
                    ObservedUtc = _time.GetUtcNow().UtcDateTime,
                    Status = ex is TimeoutException or System.Net.Sockets.SocketException
                        ? VoiceObservationStatus.Unreachable : VoiceObservationStatus.QueryFailed
                };
            }
            owned.Token.ThrowIfCancellationRequested();
            using var publishTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), _time);
            using var publication = CancellationTokenSource.CreateLinkedTokenSource(owned.Token, publishTimeout.Token);
            if (!await serverLock.RenewAsync(serverId, publication.Token))
            {
                throw new InvalidOperationException("Voice lease lost before publication.");
            }

            var published = await repository.Voice.V1.Observe(serverId, observation, publication.Token);
            if (!published.IsSuccess)
            {
                throw new HttpRequestException("Voice observation publication failed.");
            }

            logger.LogInformation("Voice observation published for {ServerId}: {Status}, {Channels} channels, {Members} members.",
                serverId, observation.Status, observation.Channels.Count, observation.Members.Count);
            // A failed collection may have left the session unusable. An older Repository does not ask for icons.
            if (observation.Status is VoiceObservationStatus.Complete or VoiceObservationStatus.Partial &&
                published.Result?.Data?.MissingIconIds is { } missing)
            {
                await _icons.SyncAsync(serverId, query!, repository, missing, owned.Token);
            }
        }
        finally
        {
            await owned.CancelAsync();
            try { await renewal; }
            finally
            {
                try
                {
                    using var release = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await serverLock.ReleaseAsync(serverId, release.Token);
                }
                finally
                {
                    query?.Dispose();
                }
            }
        }
    }

    private async Task RenewAsync(Guid serverId, CancellationTokenSource owned)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), owned.Token);
                if (!await serverLock.RenewAsync(serverId, owned.Token))
                {
                    logger.LogError("Voice lease lost for {ServerId}.", serverId);
                    await owned.CancelAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (owned.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError("Voice lease renewal failed for {ServerId} ({FailureType}).", serverId, ex.GetType().Name);
            await owned.CancelAsync();
        }
    }

    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(VoiceCollectorOptions.SectionName).Get<VoiceCollectorOptions>() ?? new();
        options.Validate();
        services.AddSingleton(options);
        if (!options.Enabled)
        {
            return;
        }

        var baseUrl = configuration["GeoLocationApi:BaseUrl"];
        var apiKey = configuration["GeoLocationApi:ApiKey"];
        var audience = configuration["GeoLocationApi:ApplicationAudience"];
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(audience))
        {
            throw new InvalidOperationException("Enabled voice collection requires the existing GeoLocationApi configuration.");
        }

        services.AddGeoLocationApiClient(options => options
            .WithBaseUrl(baseUrl)
            .WithApiKeyAuthentication(apiKey, "Ocp-Apim-Subscription-Key")
            .WithEntraIdAuthentication(audience)
            .WithCachePartition("portal-server-agent")
            .WithCaching(c => c.UseLibraryDefaults()));
        services.AddApplicationInsightsTelemetryProcessor<GeoLocationDependencyTelemetryProcessor>();
        services.AddSingleton<IVoiceCountryLookup, VoiceCountryLookup>();
        services.AddSingleton<ITeamSpeakQueryFactory, TeamSpeakQueryFactory>();
        services.AddSingleton<VoiceObservationBuilder>();
        services.AddHostedService(sp => new VoiceCollector(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ITeamSpeakQueryFactory>(),
            sp.GetRequiredService<VoiceObservationBuilder>(),
            new BlobServerLock(sp.GetRequiredService<BlobServiceClient>(), sp.GetRequiredService<ILogger<BlobServerLock>>(), "voice/"),
            options, sp.GetRequiredService<ILogger<VoiceCollector>>()));
    }
}
