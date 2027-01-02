using System.Net;
using System.Text.Json;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;
using MX.Api.Abstractions;

using XtremeIdiots.Portal.Repository.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Configurations;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Voice;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.GameServers;
using XtremeIdiots.Portal.Repository.Abstractions.Constants.V1;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Server.Agent.App.Agents;
using XtremeIdiots.Portal.Server.Agent.App.Voice;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Voice;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Voice;

public class VoiceCollectorTests : IDisposable
{
    private readonly ServiceProvider _provider;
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
        _provider = new ServiceCollection().AddSingleton(_repository.Object).BuildServiceProvider();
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

    private void Configure(string username, string namespaceName = "teamspeak-query", Guid? serverId = null)
    {
        var settings = new TeamSpeakQuerySettingsDocument
        {
            Hostname = $"{serverId ?? _serverId}.invalid",
            PublicHostname = "example.invalid",
            VirtualServerId = 3,
            Username = username,
            Password = "test-password",
            HostKeyFingerprint = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('=')
        };
        var configuration = new ConfigurationDto();
        typeof(ConfigurationDto).GetProperty(nameof(ConfigurationDto.Namespace))!.SetValue(configuration, namespaceName);
        typeof(ConfigurationDto).GetProperty(nameof(ConfigurationDto.Configuration))!.SetValue(configuration, JsonSerializer.Serialize(settings));
        _configurations.Setup(c => c.GetConfigurations(serverId ?? _serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<CollectionModel<ConfigurationDto>>(HttpStatusCode.OK,
                new ApiResponse<CollectionModel<ConfigurationDto>>(new CollectionModel<ConfigurationDto>([configuration]))));
    }

    public void Dispose()
    {
        _provider.Dispose();
        GC.SuppressFinalize(this);
    }

    private VoiceCollector Collector() => new(_provider.GetRequiredService<IServiceScopeFactory>(), _queries.Object,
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
    public async Task NamespaceCasing_AcceptsRepositoryPreservedCase()
    {
        Configure("collector", "TeamSpeak-Query");
        await Collector().CollectServerAsync(_serverId, default);
        _queries.Verify(q => q.ConnectAsync(It.IsAny<TeamSpeakQuerySettingsDocument>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(300)]
    public void PollIntervalThatSplitsSessions_IsRejected(int seconds)
    {
        Assert.Throws<InvalidOperationException>(() => new VoiceCollectorOptions { PollIntervalSeconds = seconds }.Validate());
    }

    [Fact]
    public async Task SlowServer_DoesNotDelayAnotherServersObservation()
    {
        var other = Guid.NewGuid();
        Configure("collector", serverId: other);
        var versionedServers = new Mock<IVersionedGameServersApi>();
        var servers = new Mock<IGameServersApi>();
        _repository.Setup(r => r.GameServers).Returns(versionedServers.Object);
        versionedServers.Setup(s => s.V1).Returns(servers.Object);
        static GameServerDto Server(Guid id)
        {
            var dto = new GameServerDto();
            typeof(GameServerDto).GetProperty(nameof(GameServerDto.GameServerId))!.SetValue(dto, id);
            typeof(GameServerDto).GetProperty(nameof(GameServerDto.GameType))!.SetValue(dto, GameType.TeamSpeak3);
            return dto;
        }
        servers.Setup(s => s.GetGameServers((GameType[]?)It.IsAny<IEnumerable<GameType>?>(), null, null, 0, 50, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<CollectionModel<GameServerDto>>(HttpStatusCode.OK,
                new ApiResponse<CollectionModel<GameServerDto>>(new CollectionModel<GameServerDto>([Server(_serverId), Server(other)]))));
        _lease.Setup(l => l.TryAcquireAsync(other, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _lease.Setup(l => l.RenewAsync(other, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _queries.Setup(q => q.ConnectAsync(It.Is<TeamSpeakQuerySettingsDocument>(s => s.Hostname == $"{_serverId}.invalid"), It.IsAny<CancellationToken>()))
            .Returns(async (TeamSpeakQuerySettingsDocument _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException();
            });
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _voice.Setup(v => v.Observe(other, It.IsAny<VoiceObservationDto>(), It.IsAny<CancellationToken>()))
            .Callback(() => published.TrySetResult())
            .ReturnsAsync(new ApiResult<VoiceSnapshotDto>(HttpStatusCode.OK, new ApiResponse<VoiceSnapshotDto>(new VoiceSnapshotDto())));
        using var collector = new VoiceCollector(_provider.GetRequiredService<IServiceScopeFactory>(), _queries.Object,
            new VoiceObservationBuilder(new Mock<IVoiceCountryLookup>().Object, new()),
            _lease.Object, new VoiceCollectorOptions { Enabled = true }, NullLogger<VoiceCollector>.Instance);
        await collector.StartAsync(default);
        try { await published.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        finally { await collector.StopAsync(default); }
        _lease.Verify(l => l.ReleaseAsync(_serverId, It.IsAny<CancellationToken>()), Times.Once);
    }

    private void SetupSuccessfulRead()
    {
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.SelectServer, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.ServerInfo, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TeamSpeakProtocol.Parse(["virtualserver_clientsonline=1 virtualserver_queryclientsonline=1 virtualserver_channelsonline=1", "error id=0"]));
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Channels, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TeamSpeakProtocol.Parse(["cid=1 pid=0 channel_order=0 channel_name=Lobby", "error id=0"]));
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Clients, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TeamSpeakProtocol.Parse(["clid=1 cid=1 client_type=1", "error id=0"]));
    }

    [Fact]
    public async Task SuccessfulRead_PublishesPartialUntilConnectionIdentityIsVerified()
    {
        SetupSuccessfulRead();
        await Collector().CollectServerAsync(_serverId, default);
        _voice.Verify(v => v.Observe(_serverId, It.Is<VoiceObservationDto>(o =>
            o.Status == VoiceObservationStatus.Partial && o.Channels.Count == 1), It.IsAny<CancellationToken>()), Times.Once);
        _lease.Verify(l => l.RenewAsync(_serverId, It.IsAny<CancellationToken>()), Times.Once);
        _query.Verify(q => q.Dispose(), Times.Once);
    }

    [Fact]
    public async Task MissingIcons_AreDownloadedVerifiedAndStored_RejectedOnesAreNotRetried()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        long good = VoiceIconSync.Crc32(png);
        const long bad = 1000;
        SetupSuccessfulRead();
        _query.Setup(q => q.DownloadIconAsync(It.IsAny<uint>(), It.IsAny<CancellationToken>())).ReturnsAsync(png);
        _voice.Setup(v => v.Observe(_serverId, It.IsAny<VoiceObservationDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<VoiceSnapshotDto>(HttpStatusCode.OK,
                new ApiResponse<VoiceSnapshotDto>(new VoiceSnapshotDto { MissingIconIds = [bad, good] })));
        _voice.Setup(v => v.PutIcon(_serverId, good, It.IsAny<VoiceIconDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK, new ApiResponse()));
        var collector = Collector();

        await collector.CollectServerAsync(_serverId, default);
        await collector.CollectServerAsync(_serverId, default);

        _voice.Verify(v => v.PutIcon(_serverId, good,
            It.Is<VoiceIconDto>(i => i.ContentType == "image/png" && i.Content == png), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _voice.Verify(v => v.PutIcon(_serverId, bad, It.IsAny<VoiceIconDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _query.Verify(q => q.DownloadIconAsync((uint)bad, It.IsAny<CancellationToken>()), Times.Once);

        // A failed collection may have left the session unusable, so nothing is attempted or backed off.
        _query.Invocations.Clear();
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.ServerInfo, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());
        await collector.CollectServerAsync(_serverId, default);
        _query.Verify(q => q.DownloadIconAsync(It.IsAny<uint>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("ftkey=abc port=30033 size=65537")]
    [InlineData("clientftfid=1 status=2051 msg=file\\snot\\sfound size=0")]
    public void IconTransfer_RejectsRefusedOrOversizedReplies(string reply) =>
        Assert.Throws<InvalidDataException>(() => TeamSpeakProtocol.ParseTransfer(TeamSpeakProtocol.Parse([reply, "error id=0"])));

    [Fact]
    public async Task InvalidData_LogsTheFailingStepAndReason()
    {
        _query.Setup(q => q.ExecuteAsync(It.IsAny<VoiceQueryCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.ServerInfo, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidDataException("Invalid or duplicate TeamSpeak field."));
        var logger = new Mock<ILogger<VoiceCollector>>();
        var collector = new VoiceCollector(_provider.GetRequiredService<IServiceScopeFactory>(), _queries.Object,
            new VoiceObservationBuilder(new Mock<IVoiceCountryLookup>().Object, new()), _lease.Object, new(), logger.Object);

        await collector.CollectServerAsync(_serverId, default);

        var warning = Assert.Single(logger.Invocations, i => i.Arguments[0] is LogLevel.Warning);
        Assert.Contains("at ServerInfo (InvalidDataException: Invalid or duplicate TeamSpeak field.)", warning.Arguments[2]?.ToString());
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnrichmentDeadline_PublishesFreshFailureInsteadOfExpiredRoster(bool returnAfterExpiry)
    {
        var clock = new AdvancingTimeProvider();
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.SelectServer, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.ServerInfo, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TeamSpeakProtocol.Parse(["virtualserver_clientsonline=1 virtualserver_channelsonline=1", "error id=0"]));
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Channels, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TeamSpeakProtocol.Parse(["cid=1 pid=0 channel_order=0 channel_name=Lobby", "error id=0"]));
        _query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Clients, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TeamSpeakProtocol.Parse([
                "clid=1 cid=1 client_type=0 client_unique_identifier=uid client_nickname=User client_lastconnected=100 " +
                "client_servergroups=6 client_channel_group_id=9 connection_client_ip=192.0.2.1", "error id=0"]));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var countries = new Mock<IVoiceCountryLookup>();
        countries.Setup(c => c.LookupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken ct) =>
            {
                started.TrySetResult();
                if (returnAfterExpiry)
                {
                    clock.Advance(TimeSpan.FromSeconds(31));
                }
                else
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                return (null, null);
            });
        var collector = new VoiceCollector(_provider.GetRequiredService<IServiceScopeFactory>(), _queries.Object,
            new VoiceObservationBuilder(countries.Object, new()), _lease.Object, new(),
            NullLogger<VoiceCollector>.Instance, clock);
        var collection = collector.CollectServerAsync(_serverId, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (!returnAfterExpiry)
        {
            clock.Advance(TimeSpan.FromSeconds(31));
        }
        await collection.WaitAsync(TimeSpan.FromSeconds(2));
        _voice.Verify(v => v.Observe(_serverId, It.Is<VoiceObservationDto>(o =>
            o.Status == VoiceObservationStatus.QueryFailed && o.Members.Count == 0 &&
            o.ObservedUtc == clock.GetUtcNow().UtcDateTime), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class AdvancingTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        private readonly List<TestTimer> _timers = [];
        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TestTimer(callback, state, _now + dueTime);
            lock (_timers)
            {
                _timers.Add(timer);
            }
            return timer;
        }

        public void Advance(TimeSpan duration)
        {
            _now += duration;
            TestTimer[] timers;
            lock (_timers)
            {
                timers = _timers.ToArray();
            }
            foreach (var timer in timers.Where(t => t.Due <= _now && !t.Disposed))
            {
                timer.Fire();
            }
        }

        private sealed class TestTimer(TimerCallback callback, object? state, DateTimeOffset due) : ITimer
        {
            public DateTimeOffset Due { get; } = due;
            public bool Disposed { get; private set; }
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
