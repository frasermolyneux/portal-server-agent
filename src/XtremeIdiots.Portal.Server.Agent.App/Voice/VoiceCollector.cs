using System.Text.Json;
using System.Text.Json.Serialization;

using Azure.Storage.Blobs;
using MX.GeoLocation.Api.Client.V1;

using XtremeIdiots.Portal.Repository.Abstractions.Constants.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Voice;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Server.Agent.App.Agents;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Voice;

namespace XtremeIdiots.Portal.Server.Agent.App.Voice;

internal sealed class VoiceCollector(
    IRepositoryApiClient repository,
    ITeamSpeakQueryFactory queries,
    VoiceObservationBuilder observations,
    IServerLock serverLock,
    VoiceCollectorOptions options,
    ILogger<VoiceCollector> logger) : BackgroundService
{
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
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAsync(stoppingToken);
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
            await Task.Delay(TimeSpan.FromSeconds(options.PollIntervalSeconds), stoppingToken);
        }
    }

    internal async Task PollAsync(CancellationToken ct)
    {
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
        foreach (var serverId in servers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await CollectServerAsync(serverId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError("Voice collection failed for {ServerId} ({FailureType}).", serverId, ex.GetType().Name);
            }
        }
    }

    internal async Task CollectServerAsync(Guid serverId, CancellationToken ct)
    {
        var configuration = await repository.GameServerConfigurations.V1.GetConfigurations(serverId, ct);
        if (!configuration.IsSuccess || configuration.Result?.Data?.Items is null)
        {
            throw new HttpRequestException("Voice settings retrieval failed.");
        }

        var matches = configuration.Result.Data.Items
            .Where(c => c.Namespace == TeamSpeakQuerySettingsConstants.Namespace).ToArray();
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

        if (!await serverLock.TryAcquireAsync(serverId, ct))
        {
            return;
        }

        using var owned = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renewal = RenewAsync(serverId, owned);
        try
        {
            VoiceObservationDto observation;
            try
            {
                using var query = await queries.ConnectAsync(settings, owned.Token);
                observation = await observations.CollectAsync(query, owned.Token);
            }
            catch (Exception ex) when (!owned.IsCancellationRequested)
            {
                logger.LogWarning("TeamSpeak observation failed for {ServerId} ({FailureType}).", serverId, ex.GetType().Name);
                observation = new VoiceObservationDto
                {
                    ObservedUtc = DateTime.UtcNow,
                    Status = ex is TimeoutException or System.Net.Sockets.SocketException
                        ? VoiceObservationStatus.Unreachable : VoiceObservationStatus.QueryFailed
                };
            }
            owned.Token.ThrowIfCancellationRequested();
            if (!await serverLock.RenewAsync(serverId, owned.Token))
            {
                throw new InvalidOperationException("Voice lease lost before publication.");
            }

            var published = await repository.Voice.V1.Observe(serverId, observation, owned.Token);
            if (!published.IsSuccess)
            {
                throw new HttpRequestException("Voice observation publication failed.");
            }

            logger.LogInformation("Voice observation published for {ServerId}: {Status}, {Channels} channels, {Members} members.",
                serverId, observation.Status, observation.Channels.Count, observation.Members.Count);
        }
        finally
        {
            await owned.CancelAsync();
            try { await renewal; }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await serverLock.ReleaseAsync(serverId, release.Token);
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
        services.AddSingleton<IVoiceCountryLookup, VoiceCountryLookup>();
        services.AddSingleton<ITeamSpeakQueryFactory, TeamSpeakQueryFactory>();
        services.AddSingleton<VoiceObservationBuilder>();
        services.AddHostedService(sp => new VoiceCollector(
            sp.GetRequiredService<IRepositoryApiClient>(),
            sp.GetRequiredService<ITeamSpeakQueryFactory>(),
            sp.GetRequiredService<VoiceObservationBuilder>(),
            new BlobServerLock(sp.GetRequiredService<BlobServiceClient>(), sp.GetRequiredService<ILogger<BlobServerLock>>(), "voice/"),
            options, sp.GetRequiredService<ILogger<VoiceCollector>>()));
    }
}
