using System.Net;
using System.Text.Json;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;
using MX.Api.Abstractions;

using XtremeIdiots.Portal.Repository.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Configurations;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Voice;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Server.Agent.App.Agents;
using XtremeIdiots.Portal.Server.Agent.App.Voice;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Voice;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Voice;

public class VoiceCollectorTests
{
    private readonly Guid _serverId = Guid.NewGuid();
    private readonly Mock<IRepositoryApiClient> _repository = new();
    private readonly Mock<IVersionedGameServerConfigurationsApi> _versionedConfigurations = new();
    private readonly Mock<IGameServerConfigurationsApi> _configurations = new();
    private readonly Mock<IVersionedVoiceApi> _versionedVoice = new();
    private readonly Mock<IVoiceApi> _voice = new();
    private readonly Mock<ITeamSpeakQueryFactory> _queries = new();
    private readonly Mock<IServerLock> _lease = new();
    private readonly Mock<ITeamSpeakQuery> _query = new();

    public VoiceCollectorTests()
    {
        _repository.Setup(r => r.GameServerConfigurations).Returns(_versionedConfigurations.Object);
        _versionedConfigurations.Setup(r => r.V1).Returns(_configurations.Object);
        _repository.Setup(r => r.Voice).Returns(_versionedVoice.Object);
        _versionedVoice.Setup(r => r.V1).Returns(_voice.Object);
        Configure("collector");
        _queries.Setup(q => q.ConnectAsync(It.IsAny<TeamSpeakQuerySettingsDocument>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_query.Object);
        _query.Setup(q => q.ExecuteAsync(It.IsAny<VoiceQueryCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());
        _lease.Setup(l => l.TryAcquireAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _lease.Setup(l => l.RenewAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _voice.Setup(v => v.Observe(_serverId, It.IsAny<VoiceObservationDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<VoiceSnapshotDto>(HttpStatusCode.OK, new ApiResponse<VoiceSnapshotDto>(new VoiceSnapshotDto())));
    }

    private void Configure(string username)
    {
        var settings = new TeamSpeakQuerySettingsDocument
        {
            Hostname = "example.invalid",
            PublicHostname = "example.invalid",
            VirtualServerId = 3,
            Username = username,
            Password = "test-password",
            HostKeyFingerprint = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('=')
        };
        var configuration = new ConfigurationDto();
        typeof(ConfigurationDto).GetProperty(nameof(ConfigurationDto.Namespace))!.SetValue(configuration, "teamspeak-query");
        typeof(ConfigurationDto).GetProperty(nameof(ConfigurationDto.Configuration))!.SetValue(configuration, JsonSerializer.Serialize(settings));
        _configurations.Setup(c => c.GetConfigurations(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<CollectionModel<ConfigurationDto>>(HttpStatusCode.OK,
                new ApiResponse<CollectionModel<ConfigurationDto>>(new CollectionModel<ConfigurationDto>([configuration]))));
    }

    private VoiceCollector Collector() => new(_repository.Object, _queries.Object,
        new VoiceObservationBuilder(new Mock<IVoiceCountryLookup>().Object, new()),
        _lease.Object, new(), NullLogger<VoiceCollector>.Instance);

    [Fact]
    public void DisabledRegistration_DoesNotRequireGeoOrRegisterHostedCollector()
    {
        var services = new ServiceCollection();
        VoiceCollector.Register(services, new ConfigurationBuilder().Build());
        Assert.DoesNotContain(services, s => s.ServiceType == typeof(IHostedService));
    }

    [Fact]
    public void EnabledRegistration_RequiresCountryRoute()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["VoiceCollector:Enabled"] = "true" }).Build();
        Assert.Throws<InvalidOperationException>(() => VoiceCollector.Register(new ServiceCollection(), configuration));
    }

    [Fact]
    public async Task ServerAdmin_IsRejectedBeforeConnectionOrLease()
    {
        Configure("serveradmin");
        await Assert.ThrowsAsync<InvalidDataException>(() => Collector().CollectServerAsync(_serverId, default));
        _lease.Verify(l => l.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _queries.Verify(q => q.ConnectAsync(It.IsAny<TeamSpeakQuerySettingsDocument>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ContendedLease_DoesNotConnectOrPublish()
    {
        _lease.Setup(l => l.TryAcquireAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        await Collector().CollectServerAsync(_serverId, default);
        _queries.Verify(q => q.ConnectAsync(It.IsAny<TeamSpeakQuerySettingsDocument>(), It.IsAny<CancellationToken>()), Times.Never);
        _voice.Verify(v => v.Observe(It.IsAny<Guid>(), It.IsAny<VoiceObservationDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task QueryFailure_PublishesGapAndDisposesConnectionAndReleasesLease()
    {
        await Collector().CollectServerAsync(_serverId, default);
        _voice.Verify(v => v.Observe(_serverId, It.Is<VoiceObservationDto>(o =>
            o.Status == VoiceObservationStatus.Unreachable && o.Members.Count == 0), It.IsAny<CancellationToken>()), Times.Once);
        _query.Verify(q => q.Dispose(), Times.Once);
        _lease.Verify(l => l.ReleaseAsync(_serverId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SuccessfulRead_PublishesPartialUntilConnectionIdentityIsVerified()
    {
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.SelectServer, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.ServerInfo, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TeamSpeakProtocol.Parse(["virtualserver_clientsonline=1 virtualserver_channelsonline=1", "error id=0"]));
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Channels, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TeamSpeakProtocol.Parse(["cid=1 pid=0 channel_order=0 channel_name=Lobby", "error id=0"]));
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Clients, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TeamSpeakProtocol.Parse(["clid=1 cid=1 client_type=1", "error id=0"]));
        await Collector().CollectServerAsync(_serverId, default);
        _voice.Verify(v => v.Observe(_serverId, It.Is<VoiceObservationDto>(o =>
            o.Status == VoiceObservationStatus.Partial && o.Channels.Count == 1), It.IsAny<CancellationToken>()), Times.Once);
        _lease.Verify(l => l.RenewAsync(_serverId, It.IsAny<CancellationToken>()), Times.Once);
        _query.Verify(q => q.Dispose(), Times.Once);
    }

    [Fact]
    public async Task LostLease_DoesNotPublishAndReleasesResources()
    {
        _lease.Setup(l => l.RenewAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Collector().CollectServerAsync(_serverId, default));
        _voice.Verify(v => v.Observe(It.IsAny<Guid>(), It.IsAny<VoiceObservationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _lease.Verify(l => l.ReleaseAsync(_serverId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CancelledQuery_DoesNotPublishAndReleasesWithIndependentToken()
    {
        using var cancellation = new CancellationTokenSource();
        _query.Setup(q => q.ExecuteAsync(It.IsAny<VoiceQueryCommand>(), It.IsAny<CancellationToken>()))
            .Returns((VoiceQueryCommand _, CancellationToken ct) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<IReadOnlyList<Dictionary<string, string>>>(ct);
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Collector().CollectServerAsync(_serverId, cancellation.Token));
        _voice.Verify(v => v.Observe(It.IsAny<Guid>(), It.IsAny<VoiceObservationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _lease.Verify(l => l.ReleaseAsync(_serverId, It.Is<CancellationToken>(ct => !ct.IsCancellationRequested)), Times.Once);
    }

    [Fact]
    public async Task PublishFailure_IsNotReportedAsSuccessAndStillReleasesLease()
    {
        _voice.Setup(v => v.Observe(_serverId, It.IsAny<VoiceObservationDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<VoiceSnapshotDto>(HttpStatusCode.ServiceUnavailable, null));
        await Assert.ThrowsAsync<HttpRequestException>(() => Collector().CollectServerAsync(_serverId, default));
        _lease.Verify(l => l.ReleaseAsync(_serverId, It.IsAny<CancellationToken>()), Times.Once);
    }
}
