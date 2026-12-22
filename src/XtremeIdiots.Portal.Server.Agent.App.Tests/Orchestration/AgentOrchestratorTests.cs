using Moq;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using XtremeIdiots.Portal.Integrations.Servers.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Server.Agent.App.Agents;
using XtremeIdiots.Portal.Server.Agent.App.BanFiles;
using XtremeIdiots.Portal.Server.Agent.App.LogTailing;
using XtremeIdiots.Portal.Server.Agent.App.Orchestration;
using XtremeIdiots.Portal.Server.Agent.App.Parsing;
using XtremeIdiots.Portal.Server.Agent.App.Publishing;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Orchestration;

public class AgentOrchestratorTests
{
    private readonly Mock<IServerConfigProvider> _mockConfigProvider = new();
    private readonly Mock<ILogTailerFactory> _mockTailerFactory = new();
    private readonly Mock<ILogParserFactory> _mockParserFactory = new();
    private readonly Mock<IEventPublisher> _mockPublisher = new();
    private readonly Mock<IOffsetStore> _mockOffsetStore = new();
    private readonly Mock<IServerLock> _mockServerLock = new();
    private readonly Mock<IServerSyncService> _mockSyncService = new();
    private readonly Mock<IRconBroadcastService> _mockBroadcastService = new();
    private readonly Mock<ICod4xCvarProbe> _mockCvarProbe = new();
    private readonly Mock<ICoD4xPluginLifecycleService> _mockCoD4xPluginLifecycleService = new();
    private readonly Mock<IBanFileWatcher> _mockBanFileWatcher = new();
    private readonly Mock<IRemoteOpsSessionCoordinator> _mockOpsSessionCoordinator = new();
    private readonly ILoggerFactory _loggerFactory = NullLoggerFactory.Instance;
    private readonly ILogger<AgentOrchestrator> _logger = NullLogger<AgentOrchestrator>.Instance;

    public AgentOrchestratorTests()
    {
        _mockServerLock.Setup(l => l.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _mockServerLock.Setup(l => l.RenewAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    private AgentOrchestrator CreateOrchestrator(Microsoft.ApplicationInsights.TelemetryClient? telemetry = null) =>
        new(_mockConfigProvider.Object, _mockTailerFactory.Object, _mockParserFactory.Object,
            _mockPublisher.Object, _mockOffsetStore.Object, _mockServerLock.Object,
            _mockSyncService.Object, _mockBroadcastService.Object, _mockCvarProbe.Object, _mockCoD4xPluginLifecycleService.Object, _mockBanFileWatcher.Object, _mockOpsSessionCoordinator.Object, _loggerFactory, _logger,
            telemetry ?? new Microsoft.ApplicationInsights.TelemetryClient(new Microsoft.ApplicationInsights.Extensibility.TelemetryConfiguration { DisableTelemetry = true }));

    [Fact]
    public async Task FailedInventoryRefreshStillPublishesUnknownProcessFeeds()
    {
        _mockConfigProvider.Setup(provider => provider.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Inventory unavailable."));
        var channel = new Mock<Microsoft.ApplicationInsights.Channel.ITelemetryChannel>();
        var states = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.Setup(target => target.Send(It.IsAny<Microsoft.ApplicationInsights.Channel.ITelemetry>()))
            .Callback<Microsoft.ApplicationInsights.Channel.ITelemetry>(item =>
            {
                if (item is Microsoft.ApplicationInsights.DataContracts.EventTelemetry { Name: "ProcessHealthSnapshot" } snapshot)
                {
                    states.Enqueue(snapshot.Properties["status"]);
                    if (states.Count == 2)
                    {
                        published.TrySetResult();
                    }
                }
            });
        using var configuration = new Microsoft.ApplicationInsights.Extensibility.TelemetryConfiguration
        {
            ConnectionString = "InstrumentationKey=11111111-1111-1111-1111-111111111111",
            TelemetryChannel = channel.Object
        };
        using var orchestrator = CreateOrchestrator(new(configuration));
        try
        {
            await orchestrator.StartAsync(default);
            await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, states.Count);
            Assert.All(states, state => Assert.Equal("unknown", state));
        }
        finally
        {
            await orchestrator.StopAsync(default);
        }
    }

    [Fact]
    public async Task RefreshAgents_WithNoServers_StartsNoAgents()
    {
        // Arrange
        _mockConfigProvider.Setup(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ServerContext>());

        var orchestrator = CreateOrchestrator();

        // Act
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        // Assert
        Assert.Equal(0, orchestrator.ActiveAgentCount);
    }

    [Fact]
    public async Task RefreshAgents_WithServers_StartsAgents()
    {
        // Arrange
        var servers = new[]
        {
            CreateTestServerContext("Server 1"),
            CreateTestServerContext("Server 2")
        };

        _mockConfigProvider.Setup(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(servers);

        SetupFactoryMocks();

        var orchestrator = CreateOrchestrator();

        // Act
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        // Assert
        Assert.Equal(2, orchestrator.ActiveAgentCount);
    }

    [Fact]
    public async Task RefreshAgents_SkipsServersWithoutFileTransportConfig()
    {
        // Arrange
        var serverWithTransport = CreateTestServerContext("With File Transport");
        var serverWithoutTransport = new ServerContext
        {
            ServerId = Guid.NewGuid(),
            GameType = "CallOfDuty4",
            Title = "No File Transport",
            FtpHostname = "",
            FtpPort = 21,
            FtpUsername = "",
            FtpPassword = "",
            LogFilePath = "/logs/test.log",
            Hostname = "game.example.com",
            QueryPort = 28960,
            RconPassword = null,
            FileTransportEnabled = true,
            FileTransportType = FileTransportTypes.Ftp,
            FileTransportHostname = "",
            FileTransportPort = 21,
            FileTransportUsername = "",
            FileTransportPassword = "",
            FtpEnabled = true,
            RconEnabled = true,
            BanFileSyncEnabled = true,
            BanFileRootPath = "/",
            ConfigHash = "hash-no-ftp"
        };

        _mockConfigProvider.Setup(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { serverWithTransport, serverWithoutTransport });

        SetupFactoryMocks();

        var orchestrator = CreateOrchestrator();

        // Act
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        // Assert — only the server with file transport settings should have an agent
        Assert.Equal(1, orchestrator.ActiveAgentCount);
    }

    [Fact]
    public async Task RefreshAgents_SkipsServersWithoutLogFilePath()
    {
        // Arrange
        var server = new ServerContext
        {
            ServerId = Guid.NewGuid(),
            GameType = "CallOfDuty4",
            Title = "No Log File",
            FtpHostname = "ftp.example.com",
            FtpPort = 21,
            FtpUsername = "user",
            FtpPassword = "pass",
            LogFilePath = null,
            Hostname = "game.example.com",
            QueryPort = 28960,
            RconPassword = null,
            FileTransportEnabled = true,
            FileTransportType = FileTransportTypes.Ftp,
            FileTransportHostname = "ftp.example.com",
            FileTransportPort = 21,
            FileTransportUsername = "user",
            FileTransportPassword = "pass",
            FtpEnabled = true,
            RconEnabled = true,
            BanFileSyncEnabled = true,
            BanFileRootPath = "/",
            ConfigHash = "hash-no-log"
        };

        _mockConfigProvider.Setup(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { server });

        var orchestrator = CreateOrchestrator();

        // Act
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        // Assert
        Assert.Equal(0, orchestrator.ActiveAgentCount);
    }

    [Fact]
    public async Task RefreshAgents_AgentEnabledButFileTransportDisabled_SkipsServer()
    {
        // Arrange
        var server = new ServerContext
        {
            ServerId = Guid.NewGuid(),
            GameType = "CallOfDuty4",
            Title = "File Transport Disabled",
            FtpHostname = "ftp.example.com",
            FtpPort = 21,
            FtpUsername = "user",
            FtpPassword = "pass",
            LogFilePath = "/logs/games_mp.log",
            Hostname = "game.example.com",
            QueryPort = 28960,
            RconPassword = "secret",
            FileTransportEnabled = false,
            FileTransportType = FileTransportTypes.Ftp,
            FileTransportHostname = "ftp.example.com",
            FileTransportPort = 21,
            FileTransportUsername = "user",
            FileTransportPassword = "pass",
            FtpEnabled = false,
            RconEnabled = true,
            BanFileSyncEnabled = true,
            BanFileRootPath = "/",
            ConfigHash = "hash-ftp-disabled"
        };

        _mockConfigProvider.Setup(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { server });

        var orchestrator = CreateOrchestrator();

        // Act
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        // Assert
        Assert.Equal(0, orchestrator.ActiveAgentCount);
    }

    [Fact]
    public async Task RefreshAgents_SftpWithoutHostKeyFingerprint_SkipsServer()
    {
        var server = CreateTestServerContext("SFTP Missing Fingerprint") with
        {
            FileTransportEnabled = true,
            FileTransportType = "sftp",
            FileTransportHostname = "sftp.example.com",
            FileTransportPort = 22,
            FileTransportUsername = "sftp-user",
            FileTransportPassword = "sftp-pass",
            FileTransportHostKeyFingerprint = null
        };

        _mockConfigProvider.Setup(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([server]);

        var orchestrator = CreateOrchestrator();

        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        Assert.Equal(0, orchestrator.ActiveAgentCount);
    }

    [Fact]
    public async Task RefreshAgents_DoesNotDuplicateExistingAgents()
    {
        // Arrange
        var server = CreateTestServerContext("Server 1");

        _mockConfigProvider.Setup(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { server });

        SetupFactoryMocks();

        var orchestrator = CreateOrchestrator();

        // Act — refresh twice with the same server
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        // Assert — still only one agent
        Assert.Equal(1, orchestrator.ActiveAgentCount);
    }

    [Fact]
    public async Task RefreshAgents_StopsAgentWhenServerRemoved()
    {
        // Arrange
        var server = CreateTestServerContext("Server 1");

        _mockConfigProvider.SetupSequence(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { server })
            .ReturnsAsync(Array.Empty<ServerContext>());

        SetupFactoryMocks();

        var orchestrator = CreateOrchestrator();

        // Act — first refresh starts the agent
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);
        Assert.Equal(1, orchestrator.ActiveAgentCount);

        // Allow the agent task to start
        await Task.Delay(50);

        // Second refresh removes it
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        // Assert
        Assert.Equal(0, orchestrator.ActiveAgentCount);
    }

    [Fact]
    public async Task RefreshAgents_RemovedAgentWaitsForCancellationCallbacksBeforeClosingSession()
    {
        var removedServer = CreateTestServerContext("Removed Server");
        var unchangedServer = CreateTestServerContext("Unchanged Server");
        _ = _mockConfigProvider.SetupSequence(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([removedServer, unchangedServer])
            .ReturnsAsync([unchangedServer])
            .ReturnsAsync([unchangedServer]);

        SetupFactoryMocks();
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCompleted = false;
        _ = _mockOpsSessionCoordinator
            .Setup(c => c.CloseServerSessionAsync(removedServer.ServerId, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Assert.True(callbackCompleted);
                return Task.CompletedTask;
            });

        var orchestrator = CreateOrchestrator();
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);
        var removedAgentCts = GetAgentCancellationSource(orchestrator, removedServer.ServerId);
        _ = removedAgentCts.Token.Register(() =>
        {
            _ = callbackEntered.TrySetResult();
            try
            {
                releaseCallback.Task.GetAwaiter().GetResult();
            }
            finally
            {
                callbackCompleted = true;
            }
        });

        var removalRefresh = Task.Run(() => orchestrator.RefreshAgentsAsync(CancellationToken.None));
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(removedAgentCts.IsCancellationRequested);
            Assert.InRange(orchestrator.ActiveAgentCount, 1, 2);
            Assert.Same(removedAgentCts, GetAgentCancellationSource(orchestrator, removedServer.ServerId));
            _mockOpsSessionCoordinator.Verify(
                c => c.CloseServerSessionAsync(removedServer.ServerId, It.IsAny<CancellationToken>()),
                Times.Never);
        }
        finally
        {
            _ = releaseCallback.TrySetResult();
        }

        await removalRefresh;

        Assert.Equal(1, orchestrator.ActiveAgentCount);
        _mockOpsSessionCoordinator.Verify(
            c => c.CloseServerSessionAsync(removedServer.ServerId, It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.False(GetAgentCancellationSource(orchestrator, unchangedServer.ServerId).IsCancellationRequested);

        await orchestrator.RefreshAgentsAsync(CancellationToken.None);
        _mockOpsSessionCoordinator.Verify(
            c => c.CloseServerSessionAsync(removedServer.ServerId, It.IsAny<CancellationToken>()),
            Times.Once);

        await orchestrator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RefreshAgents_RestartsAgentWhenConfigHashChanges()
    {
        // Arrange
        var serverId = Guid.NewGuid();
        var serverV1 = CreateTestServerContext("Server 1", serverId) with { ConfigHash = "hash-v1" };
        var serverV2 = CreateTestServerContext("Server 1", serverId) with { ConfigHash = "hash-v2" };

        _mockConfigProvider.SetupSequence(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { serverV1 })
            .ReturnsAsync(new[] { serverV2 });

        SetupFactoryMocks();

        var orchestrator = CreateOrchestrator();

        // Act — first refresh starts the agent
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);
        Assert.Equal(1, orchestrator.ActiveAgentCount);

        // Allow the agent task to start
        await Task.Delay(50);

        // Second refresh detects config change and restarts
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        // Assert — still one agent running (old stopped, new started)
        Assert.Equal(1, orchestrator.ActiveAgentCount);
    }

    [Fact]
    public async Task RefreshAgents_DoesNotRestartAgentWhenConfigHashUnchanged()
    {
        // Arrange
        var serverId = Guid.NewGuid();
        var server = CreateTestServerContext("Server 1", serverId);

        _mockConfigProvider.Setup(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { server });

        SetupFactoryMocks();

        var orchestrator = CreateOrchestrator();

        // Act — refresh twice with same config hash
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        // Assert — tailer factory should only be called once (no restart)
        _mockTailerFactory.Verify(f => f.Create(It.IsAny<ServerContext>()), Times.Once);
    }

    [Fact]
    public async Task StopAsync_CancelsAllAgents()
    {
        // Arrange
        var server = CreateTestServerContext("Server 1");

        _mockConfigProvider.Setup(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { server });

        SetupFactoryMocks();

        var orchestrator = CreateOrchestrator();
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);

        // Act
        await orchestrator.StopAsync(CancellationToken.None);

        // Assert
        Assert.Equal(0, orchestrator.ActiveAgentCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentCancellation_AsynchronouslyWaitsForCallbacksBeforeCleanup(bool restart)
    {
        var server = CreateTestServerContext("Server");
        _mockConfigProvider.SetupSequence(c => c.GetAgentEnabledServersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([server])
            .ReturnsAsync([server with { ConfigHash = "changed" }]);
        SetupFactoryMocks();
        using var orchestrator = CreateOrchestrator();
        await orchestrator.RefreshAgentsAsync(CancellationToken.None);
        var source = GetAgentCancellationSource(orchestrator, server.ServerId);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = source.Token.Register(() =>
        {
            entered.SetResult();
            release.Task.GetAwaiter().GetResult();
        });
        var cancellation = Task.Run(async () =>
        {
            var operation = restart
                ? orchestrator.RefreshAgentsAsync(CancellationToken.None)
                : orchestrator.StopAsync(CancellationToken.None);
            returned.SetResult();
            await operation;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await returned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(cancellation.IsCompleted);
            Assert.Same(source, GetAgentCancellationSource(orchestrator, server.ServerId));
            _mockOpsSessionCoordinator.Verify(
                c => c.CloseServerSessionAsync(server.ServerId, It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            release.TrySetResult();
            await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
            await orchestrator.StopAsync(CancellationToken.None);
        }
        Assert.Equal(0, orchestrator.ActiveAgentCount);
        _mockTailerFactory.Verify(f => f.Create(It.IsAny<ServerContext>()), Times.Exactly(restart ? 2 : 1));
        _mockOpsSessionCoordinator.Verify(
            c => c.CloseServerSessionAsync(server.ServerId, It.IsAny<CancellationToken>()), Times.Exactly(restart ? 1 : 0));
    }

    private static ServerContext CreateTestServerContext(string title) => CreateTestServerContext(title, Guid.NewGuid());

    private static ServerContext CreateTestServerContext(string title, Guid serverId) => new()
    {
        ServerId = serverId,
        GameType = "CallOfDuty4",
        Title = title,
        FtpHostname = "ftp.example.com",
        FtpPort = 21,
        FtpUsername = "user",
        FtpPassword = "pass",
        LogFilePath = "/logs/games_mp.log",
        Hostname = "game.example.com",
        QueryPort = 28960,
        RconPassword = "secret",
        FileTransportEnabled = true,
        FileTransportType = FileTransportTypes.Ftp,
        FileTransportHostname = "ftp.example.com",
        FileTransportPort = 21,
        FileTransportUsername = "user",
        FileTransportPassword = "pass",
        FtpEnabled = true,
        RconEnabled = true,
        BanFileSyncEnabled = true,
        BanFileRootPath = "/",
        ConfigHash = $"hash-{title}"
    };

    private static CancellationTokenSource GetAgentCancellationSource(AgentOrchestrator orchestrator, Guid serverId)
    {
        var agents = typeof(AgentOrchestrator)
            .GetField("_agents", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(orchestrator)!;
        var arguments = new object?[] { serverId, null };
        Assert.True((bool)agents.GetType().GetMethod("TryGetValue")!.Invoke(agents, arguments)!);
        return (CancellationTokenSource)arguments[1]!.GetType().GetProperty("Cts")!.GetValue(arguments[1])!;
    }

    private void SetupFactoryMocks()
    {
        var mockTailer = new Mock<ILogTailer>();
        mockTailer.Setup(t => t.ConnectAsync(It.IsAny<FileTransportTailerConfig>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        mockTailer.Setup(t => t.PollAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken ct) =>
            {
                // Simulate polling delay so agent doesn't spin
                await Task.Delay(100, ct);
                return (IReadOnlyList<string>)Array.Empty<string>();
            });

        _mockTailerFactory.Setup(f => f.Create(It.IsAny<ServerContext>())).Returns(mockTailer.Object);
        _mockParserFactory.Setup(f => f.Create(It.IsAny<string>())).Returns(new Mock<ILogParser>().Object);
        _mockOffsetStore.Setup(o => o.GetOffsetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SavedOffset?)null);
    }
}
