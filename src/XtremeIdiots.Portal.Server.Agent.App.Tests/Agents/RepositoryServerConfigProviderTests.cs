using System.Net;
using System.Text.Json;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using MX.Api.Abstractions;

using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Configurations;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.GameServers;
using XtremeIdiots.Portal.Repository.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Server.Agent.App.Agents;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Cod4xPlugin;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.FileTransport;
using RepositoryGameType = XtremeIdiots.Portal.Repository.Abstractions.Constants.V1.GameType;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Agents;

public class RepositoryServerConfigProviderTests
{
    private readonly Mock<IRepositoryApiClient> _mockClient = new();
    private readonly Mock<IVersionedGameServersApi> _mockVersioned = new();
    private readonly Mock<IGameServersApi> _mockGameServersApi = new();
    private readonly Mock<IVersionedGameServerConfigurationsApi> _mockVersionedConfigs = new();
    private readonly Mock<IGameServerConfigurationsApi> _mockConfigApi = new();
    private readonly Mock<IVersionedGlobalConfigurationsApi> _mockVersionedGlobalConfigs = new();
    private readonly Mock<IGlobalConfigurationsApi> _mockGlobalConfigApi = new();
    private readonly ILogger<RepositoryServerConfigProvider> _logger = NullLogger<RepositoryServerConfigProvider>.Instance;

    public RepositoryServerConfigProviderTests()
    {
        _mockClient.Setup(c => c.GameServers).Returns(_mockVersioned.Object);
        _mockVersioned.Setup(v => v.V1).Returns(_mockGameServersApi.Object);
        _mockClient.Setup(c => c.GameServerConfigurations).Returns(_mockVersionedConfigs.Object);
        _mockVersionedConfigs.Setup(v => v.V1).Returns(_mockConfigApi.Object);
        _mockClient.Setup(c => c.GlobalConfigurations).Returns(_mockVersionedGlobalConfigs.Object);
        _mockVersionedGlobalConfigs.Setup(v => v.V1).Returns(_mockGlobalConfigApi.Object);

        // Default: config API returns empty for any server (server will be skipped)
        _mockConfigApi
            .Setup(a => a.GetConfigurations(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<CollectionModel<ConfigurationDto>>(
                HttpStatusCode.OK,
                new ApiResponse<CollectionModel<ConfigurationDto>>(
                    new CollectionModel<ConfigurationDto>(Array.Empty<ConfigurationDto>()))));

        _mockGlobalConfigApi
            .Setup(a => a.GetConfigurations(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<CollectionModel<ConfigurationDto>>(
                HttpStatusCode.OK,
                new ApiResponse<CollectionModel<ConfigurationDto>>(
                    new CollectionModel<ConfigurationDto>(Array.Empty<ConfigurationDto>()))));
    }

    private RepositoryServerConfigProvider CreateProvider() =>
        new(_mockClient.Object, _logger);

    [Fact]
    public async Task TeamSpeak_IsNeverStartedAsGameAgentEvenWhenAgentEnabled()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Voice", RepositoryGameType.TeamSpeak3)]);
        var provider = CreateProvider();
        var servers = await provider.GetAgentEnabledServersAsync(default);
        Assert.Empty(servers);
        _mockConfigApi.Verify(api => api.GetConfigurations(serverId, It.IsAny<CancellationToken>()), Times.Never);
        var intent = Assert.Single(provider.Inventory!.Servers);
        Assert.False(intent.AgentEnabled);
        Assert.False(intent.BanFileSyncEnabled);
    }

    [Fact]
    public async Task Refresh_ReusesGlobalAndServerCommandSettingsOnlyUntilNextRefresh()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Server", RepositoryGameType.CallOfDuty4x)]);
        SetupGlobalConfigApi([CreateConfigDto("cod4xCommands", new { schemaVersion = 1, enabled = true })]);
        SetupConfigApi(serverId, [CreateConfigDto("cod4xCommands", new { schemaVersion = 1, enabled = false })]);
        var provider = CreateProvider();

        await provider.GetAgentEnabledServersAsync(default);

        _mockGlobalConfigApi.Verify(api => api.GetConfigurations(It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(provider.TryGetCommandSettings(serverId, out var first));
        Assert.True(first.Global.Exists);
        Assert.True(first.Server.Exists);
        Assert.Contains("\"enabled\":true", first.Global.Configuration);
        Assert.Contains("\"enabled\":false", first.Server.Configuration);

        SetupGlobalConfigApi([]);
        SetupConfigApi(serverId, []);
        await provider.GetAgentEnabledServersAsync(default);
        Assert.True(provider.TryGetCommandSettings(serverId, out var next));
        Assert.False(next.Global.Exists);
        Assert.False(next.Server.Exists);
        _mockGlobalConfigApi.Verify(api => api.GetConfigurations(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task RefreshFailure_DoesNotReusePreviousCommandSnapshot()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Server", RepositoryGameType.CallOfDuty4x)]);
        var provider = CreateProvider();
        await provider.GetAgentEnabledServersAsync(default);
        Assert.True(provider.TryGetCommandSettings(serverId, out _));

        _mockConfigApi.Setup(api => api.GetConfigurations(serverId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("unavailable"));
        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetAgentEnabledServersAsync(default));
        Assert.False(provider.TryGetCommandSettings(serverId, out _));
    }

    [Fact]
    public async Task FailedGlobalFetch_DoesNotPublishCommandSnapshot()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Server", RepositoryGameType.CallOfDuty4x)]);
        _mockGlobalConfigApi.Setup(api => api.GetConfigurations(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("unavailable"));
        var provider = CreateProvider();

        await provider.GetAgentEnabledServersAsync(default);

        Assert.False(provider.TryGetCommandSettings(serverId, out _));
        _mockGlobalConfigApi.Verify(api => api.GetConfigurations(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CommandSnapshot_ExpiresOneMinuteAfterRefreshStarted()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Server", RepositoryGameType.CallOfDuty4x)]);
        var clock = new TestTimeProvider();
        var provider = new RepositoryServerConfigProvider(_mockClient.Object, _logger, clock);

        await provider.GetAgentEnabledServersAsync(default);
        clock.Now += TimeSpan.FromSeconds(59);
        Assert.True(provider.TryGetCommandSettings(serverId, out _));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.False(provider.TryGetCommandSettings(serverId, out _));
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task InventoryIncludesLaterPagesDisabledIntentAndUnstartableConfigurations()
    {
        var first = Enumerable.Range(0, 50).Select(index => CreateGameServerDto(Guid.NewGuid(),
            $"Server {index}", RepositoryGameType.CallOfDuty4)).ToArray();
        var disabled = CreateGameServerDto(Guid.NewGuid(), "Disabled agent", RepositoryGameType.CallOfDuty4);
        SetProperty(typeof(GameServerDto), disabled, nameof(GameServerDto.AgentEnabled), false);
        SetupApiSuccess(first);
        _mockGameServersApi.Setup(api => api.GetGameServers(null, null, null, 50, 50, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<CollectionModel<GameServerDto>>(HttpStatusCode.OK,
                new ApiResponse<CollectionModel<GameServerDto>>(new CollectionModel<GameServerDto>([disabled]))));
        var provider = CreateProvider();
        Assert.Empty(await provider.GetAgentEnabledServersAsync(default));
        Assert.Equal(51, provider.Inventory!.Servers.Count);
        Assert.Contains(provider.Inventory.Servers, server => server.ServerId == disabled.GameServerId
            && !server.AgentEnabled && server.BanFileSyncEnabled);
        _mockConfigApi.Verify(api => api.GetConfigurations(disabled.GameServerId, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RepeatedPaginationFailsBeforeReplacingTheLastCompleteInventory()
    {
        SetupApiSuccess([]);
        var provider = CreateProvider();
        Assert.Empty(await provider.GetAgentEnabledServersAsync(default));
        var previous = provider.Inventory;
        var repeated = Enumerable.Range(0, 50).Select(index => CreateGameServerDto(Guid.NewGuid(),
            $"Server {index}", RepositoryGameType.CallOfDuty4)).ToArray();
        var page = new ApiResult<CollectionModel<GameServerDto>>(HttpStatusCode.OK,
            new ApiResponse<CollectionModel<GameServerDto>>(new CollectionModel<GameServerDto>(repeated)));
        _mockGameServersApi.Setup(api => api.GetGameServers(null, null, null, It.IsAny<int>(), 50, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(page);
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.GetAgentEnabledServersAsync(default));
        Assert.Same(previous, provider.Inventory);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_ReturnsMappedServers()
    {
        // Arrange
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Test Server", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" })
        });

        var provider = CreateProvider();

        // Act
        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        // Assert
        Assert.Single(result);
        var server = result[0];
        Assert.Equal(serverId, server.ServerId);
        Assert.Equal("CallOfDuty4", server.GameType);
        Assert.Equal("Test Server", server.Title);
        Assert.Equal("ftp.example.com", server.FtpHostname);
        Assert.Equal(21, server.FtpPort);
        Assert.Equal("user", server.FtpUsername);
        Assert.Equal("pass", server.FtpPassword);
        Assert.Equal("/logs/games_mp.log", server.LogFilePath);
        Assert.Equal("game.example.com", server.Hostname);
        Assert.Equal(28960, server.QueryPort);
        Assert.Equal("secret", server.RconPassword);
        Assert.True(server.BanFileSyncEnabled);
        Assert.Equal(ServerContext.DefaultAgentNamePrefix, server.AgentNamePrefix);
        Assert.False(server.Broadcasts.Enabled);
        Assert.Equal(ServerContext.DefaultBroadcastIntervalSeconds, server.Broadcasts.IntervalSeconds);
        Assert.Empty(server.Broadcasts.Messages);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_UsesSftpNamespaceWhenTransportTypeIsSftp()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(
            serverId,
            "SFTP Server",
            RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com",
            queryPort: 28960,
            fileTransportType: "sftp",
            fileTransportEnabled: true);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("sftp", new { hostname = "sftp.example.com", port = 2222, username = "sftp-user", password = "sftp-pass", hostKeyFingerprint = "aa:bb:cc" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        var server = Assert.Single(result);
        Assert.Equal("sftp", server.EffectiveFileTransportType);
        Assert.True(server.EffectiveFileTransportEnabled);
        Assert.Equal("sftp.example.com", server.EffectiveFileTransportHostname);
        Assert.Equal(2222, server.EffectiveFileTransportPort);
        Assert.Equal("sftp-user", server.EffectiveFileTransportUsername);
        Assert.Equal("sftp-pass", server.EffectiveFileTransportPassword);
        Assert.Equal("aa:bb:cc", server.FileTransportHostKeyFingerprint);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_MapsSftpPrivateKeyAuthentication()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(
            serverId,
            "SFTP Private Key Server",
            RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com",
            queryPort: 28960,
            fileTransportType: "sftp",
            fileTransportEnabled: true);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("sftp", new
            {
                hostname = "sftp.example.com",
                port = 22,
                username = "sftp-user",
                authenticationType = "PrivateKey",
                privateKey = "k",
                privateKeyPassphrase = "p",
                hostKeyFingerprint = "aa:bb:cc"
            }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" })
        });

        var result = await CreateProvider().GetAgentEnabledServersAsync(CancellationToken.None);

        var server = Assert.Single(result);
        Assert.Equal(SftpAuthenticationType.PrivateKey, server.FileTransportAuthenticationType);
        Assert.Equal("k", server.FileTransportPrivateKey);
        Assert.Equal("p", server.FileTransportPrivateKeyPassphrase);
        Assert.Equal(string.Empty, server.EffectiveFileTransportPassword);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_PrivateKeyChanges_ChangeConfigHash()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(
            serverId,
            "SFTP Private Key Hash",
            RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com",
            queryPort: 28960,
            fileTransportType: "sftp",
            fileTransportEnabled: true);
        SetupApiSuccess([dto]);

        SetupPrivateKeyConfig("k1");
        var provider = CreateProvider();
        var first = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        SetupPrivateKeyConfig("k2");
        var second = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.NotEqual(first.Single().ConfigHash, second.Single().ConfigHash);

        void SetupPrivateKeyConfig(string privateKey)
        {
            SetupConfigApi(serverId, new[]
            {
                CreateConfigDto("sftp", new
                {
                    hostname = "sftp.example.com",
                    port = 22,
                    username = "sftp-user",
                    authenticationType = "PrivateKey",
                    privateKey,
                    hostKeyFingerprint = "aa:bb:cc"
                }),
                CreateConfigDto("rcon", new { password = "secret" }),
                CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" })
            });
        }
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_SkipsServerWhenSelectedTransportNamespaceMissing()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(
            serverId,
            "SFTP Namespace Missing",
            RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com",
            queryPort: 28960,
            fileTransportType: "sftp",
            fileTransportEnabled: true);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_SkipsServerWhenTransportMetadataInvalid()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(
            serverId,
            "Invalid transport metadata",
            RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com",
            queryPort: 28960,
            fileTransportType: "smtp",
            fileTransportEnabled: true);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_UsesGlobalAgentNamePrefix_WhenServerOverrideMissing()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Global Prefix Server", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupGlobalConfigApi(new[]
        {
            CreateConfigDto("agent", new { agentName = "^2[Global Prefix]^7" })
        });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.Equal("^2[Global Prefix]^7", Assert.Single(result).AgentNamePrefix);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_UsesServerAgentNamePrefixOverride_WhenPresent()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Server Prefix Server", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupGlobalConfigApi(new[]
        {
            CreateConfigDto("agent", new { agentName = "^2[Global Prefix]^7" })
        });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log", agentName = "^1[Server Override]^7" })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.Equal("^1[Server Override]^7", Assert.Single(result).AgentNamePrefix);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_UsesDefaultAgentNamePrefix_WhenGlobalPrefixWhitespace()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Whitespace Prefix Server", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupGlobalConfigApi(new[]
        {
            CreateConfigDto("agent", new { agentName = "   " })
        });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.Equal(ServerContext.DefaultAgentNamePrefix, Assert.Single(result).AgentNamePrefix);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_ParsesBroadcastSettings()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Broadcast Server", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" }),
            CreateConfigDto("broadcasts", new
            {
                enabled = true,
                intervalSeconds = 120,
                messages = new object[]
                {
                    new { message = "Message A", enabled = true },
                    new { message = "Message B", enabled = false }
                }
            })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        var server = Assert.Single(result);
        Assert.True(server.Broadcasts.Enabled);
        Assert.Equal(120, server.Broadcasts.IntervalSeconds);
        Assert.Equal(2, server.Broadcasts.Messages.Count);
        Assert.Equal("Message A", server.Broadcasts.Messages[0].Message);
        Assert.True(server.Broadcasts.Messages[0].Enabled);
        Assert.Equal("Message B", server.Broadcasts.Messages[1].Message);
        Assert.False(server.Broadcasts.Messages[1].Enabled);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_InheritsGlobalBroadcastFieldsAndPreservesLegacyEmptyPlaylist()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Broadcast Server", RepositoryGameType.CallOfDuty4)]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true,
            intervalSeconds = 120,
            messages = new[] { new { message = "Global", enabled = true } }
        })]);
        var required = new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        };
        SetupConfigApi(serverId, required);
        var provider = CreateProvider();

        var inherited = Assert.Single(await provider.GetAgentEnabledServersAsync(default));
        Assert.True(inherited.Broadcasts.Enabled);
        Assert.Equal(120, inherited.Broadcasts.IntervalSeconds);
        Assert.Equal("Global", Assert.Single(inherited.Broadcasts.Messages).Message);

        SetupConfigApi(serverId, [.. required, CreateConfigDto("broadcasts", new
        {
            enabled = false,
            messages = Array.Empty<object>()
        })]);
        var overridden = Assert.Single(await provider.GetAgentEnabledServersAsync(default));
        Assert.False(overridden.Broadcasts.Enabled);
        Assert.Equal(120, overridden.Broadcasts.IntervalSeconds);
        Assert.Empty(overridden.Broadcasts.Messages);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_GlobalBroadcastChangeRestartsOnlyInheritingAgents()
    {
        var inheritingId = Guid.NewGuid();
        var overriddenId = Guid.NewGuid();
        SetupApiSuccess([
            CreateGameServerDto(inheritingId, "Inheriting", RepositoryGameType.CallOfDuty4),
            CreateGameServerDto(overriddenId, "Overridden", RepositoryGameType.CallOfDuty4)
        ]);
        var required = new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        };
        SetupConfigApi(inheritingId, required);
        SetupConfigApi(overriddenId, [.. required, CreateConfigDto("broadcasts", new
        {
            enabled = false,
            intervalSeconds = 60,
            messages = Array.Empty<object>()
        })]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true, intervalSeconds = 120, messages = new[] { new { message = "First" } }
        })]);
        var provider = CreateProvider();
        var before = (await provider.GetAgentEnabledServersAsync(default)).ToDictionary(x => x.ServerId);

        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true, intervalSeconds = 180, messages = new[] { new { message = "Second" } }
        })]);
        var after = (await provider.GetAgentEnabledServersAsync(default)).ToDictionary(x => x.ServerId);

        Assert.NotEqual(before[inheritingId].ConfigHash, after[inheritingId].ConfigHash);
        Assert.Equal(before[overriddenId].ConfigHash, after[overriddenId].ConfigHash);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_BroadcastMessagesCannotCollideWithHashFieldDelimiters()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Hash collision", RepositoryGameType.CallOfDuty4)]);
        SetupConfigApi(serverId, [
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        ]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true, messages = new[] { new { message = "A|broadcasts.messages[1].enabled=True|broadcasts.messages[1].message=B" } }
        })]);
        var provider = CreateProvider();
        var before = Assert.Single(await provider.GetAgentEnabledServersAsync(default));

        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true, messages = new[] { new { message = "A" }, new { message = "B" } }
        })]);
        var after = Assert.Single(await provider.GetAgentEnabledServersAsync(default));

        Assert.NotEqual(before.ConfigHash, after.ConfigHash);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_LegacyBroadcastDocumentInheritsNullScalarsButNotPlaylist()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Legacy", RepositoryGameType.CallOfDuty4)]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true, intervalSeconds = 120, messages = new[] { new { message = "Global" } }
        })]);
        SetupConfigApi(serverId, [
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            CreateConfigDto("broadcasts", new { enabled = (bool?)null, intervalSeconds = (int?)null })
        ]);

        var server = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default));

        Assert.True(server.Broadcasts.Enabled);
        Assert.Equal(120, server.Broadcasts.IntervalSeconds);
        Assert.Empty(server.Broadcasts.Messages);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_LegacyBroadcastNormalizesInvalidValuesBeforeInheritance()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Legacy", RepositoryGameType.CallOfDuty4)]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true, intervalSeconds = 120, messages = new[] { new { message = "Global" } }
        })]);
        SetupConfigApi(serverId, [
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            CreateConfigDto("broadcasts", new
            {
                enabled = "invalid",
                intervalSeconds = -1,
                messages = new object[]
                {
                    new { message = "First", enabled = "false" },
                    new { message = "", enabled = true },
                    new { message = "Ignored", enabled = "invalid" },
                    new { message = "Last" }
                }
            })
        ]);

        var broadcasts = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default)).Broadcasts;

        Assert.False(broadcasts.Enabled);
        Assert.Equal(ServerContext.DefaultBroadcastIntervalSeconds, broadcasts.IntervalSeconds);
        Assert.Equal(["First", "Last"], broadcasts.Messages.Select(message => message.Message));
        Assert.False(broadcasts.Messages[0].Enabled);
        Assert.True(broadcasts.Messages[1].Enabled);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_ExplicitMessageModesSelectGlobalOrServerPlaylist()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Explicit mode", RepositoryGameType.CallOfDuty4)]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true,
            intervalSeconds = 120,
            messages = new[] { new { message = "Global" } }
        })]);
        var required = new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        };
        var broadcast = CreateConfigDto("broadcasts", new
        {
            enabled = true,
            messagesMode = "Inherit",
            messages = new[] { new { message = "Server" } }
        });
        SetupConfigApi(serverId, [.. required, broadcast]);

        var inheritedMessages = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default));
        Assert.Equal("Global", Assert.Single(inheritedMessages.Broadcasts.Messages).Message);

        SetConfigProperty(broadcast, nameof(ConfigurationDto.Configuration),
            JsonSerializer.Serialize(new { enabled = true, messagesMode = "Replace", messages = Array.Empty<object>() }));
        SetupConfigApi(serverId, [.. required, broadcast]);
        var replacedMessages = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default));
        Assert.Empty(replacedMessages.Broadcasts.Messages);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("1")]
    [InlineData("\"unknown\"")]
    public async Task GetAgentEnabledServersAsync_InvalidExplicitMessageModeDoesNotInherit(string mode)
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Invalid mode", RepositoryGameType.CallOfDuty4)]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true,
            intervalSeconds = 120,
            messages = new[] { new { message = "Global" } }
        })]);
        var malformed = CreateConfigDto("broadcasts", new { });
        using var modeDocument = JsonDocument.Parse(mode);
        SetConfigProperty(malformed, nameof(ConfigurationDto.Configuration),
            JsonSerializer.Serialize(new { enabled = true, messagesMode = modeDocument.RootElement }));
        SetupConfigApi(serverId, [
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            malformed
        ]);

        var server = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default));

        Assert.False(server.Broadcasts.Enabled);
        Assert.Empty(server.Broadcasts.Messages);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("1")]
    public async Task GetAgentEnabledServersAsync_InvalidExplicitMessageArrayDoesNotInherit(string messages)
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Invalid messages", RepositoryGameType.CallOfDuty4)]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true,
            intervalSeconds = 120,
            messages = new[] { new { message = "Global" } }
        })]);
        using var messagesDocument = JsonDocument.Parse(messages);
        var malformed = CreateConfigDto("broadcasts", new { });
        SetConfigProperty(malformed, nameof(ConfigurationDto.Configuration),
            JsonSerializer.Serialize(new { enabled = true, messagesMode = "Replace", messages = messagesDocument.RootElement }));
        SetupConfigApi(serverId, [
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            malformed
        ]);

        var server = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default));

        Assert.False(server.Broadcasts.Enabled);
        Assert.Equal(ServerContext.DefaultBroadcastIntervalSeconds, server.Broadcasts.IntervalSeconds);
        Assert.Empty(server.Broadcasts.Messages);
    }

    [Theory]
    [InlineData(/*lang=json,strict*/ "[null]")]
    [InlineData(/*lang=json,strict*/ "[{}]")]
    [InlineData(/*lang=json,strict*/ "[{\"message\":\" \"}]")]
    public async Task GetAgentEnabledServersAsync_InvalidExplicitInheritMessageEntriesDisableBroadcasts(string messages)
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Invalid entries", RepositoryGameType.CallOfDuty4)]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true, intervalSeconds = 120, messages = new[] { new { message = "Global" } }
        })]);
        using var messagesDocument = JsonDocument.Parse(messages);
        var config = CreateConfigDto("broadcasts", new { });
        SetConfigProperty(config, nameof(ConfigurationDto.Configuration),
            JsonSerializer.Serialize(new { messagesMode = "Inherit", messages = messagesDocument.RootElement }));
        SetupConfigApi(serverId, [
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            config
        ]);

        var broadcasts = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default)).Broadcasts;

        Assert.False(broadcasts.Enabled);
        Assert.Equal(ServerContext.DefaultBroadcastIntervalSeconds, broadcasts.IntervalSeconds);
        Assert.Empty(broadcasts.Messages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetAgentEnabledServersAsync_CaseCollidingBroadcastKeysDefaultSafely(bool global)
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Colliding keys", RepositoryGameType.CallOfDuty4)]);
        var malformed = CreateConfigDto("broadcasts", new { });
        SetConfigProperty(malformed, nameof(ConfigurationDto.Configuration),
            /*lang=json,strict*/ "{\"enabled\":true,\"Enabled\":false}");
        if (global)
        {
            SetupGlobalConfigApi([malformed]);
        }
        else
        {
            SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
            {
                enabled = true, intervalSeconds = 120, messages = new[] { new { message = "Global" } }
            })]);
        }
        var required = new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        };
        SetupConfigApi(serverId, global ? required : [.. required, malformed]);

        var broadcasts = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default)).Broadcasts;

        Assert.False(broadcasts.Enabled);
        Assert.Equal(ServerContext.DefaultBroadcastIntervalSeconds, broadcasts.IntervalSeconds);
        Assert.Empty(broadcasts.Messages);
    }

    [Theory]
    [InlineData(/*lang=json,strict*/ "[{\"id\":\"same\",\"message\":\"A\"},{\"id\":\"same\",\"message\":\"B\"}]")]
    [InlineData(/*lang=json,strict*/ "[{\"id\":null,\"message\":\"A\"}]")]
    [InlineData(/*lang=json,strict*/ "[{\"id\":\" \",\"message\":\"A\"}]")]
    public async Task GetAgentEnabledServersAsync_InvalidExplicitMessageIdsDisableBroadcasts(string messages)
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Invalid message IDs", RepositoryGameType.CallOfDuty4)]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true, intervalSeconds = 120, messages = new[] { new { message = "Global" } }
        })]);
        using var messagesDocument = JsonDocument.Parse(messages);
        var config = CreateConfigDto("broadcasts", new { });
        SetConfigProperty(config, nameof(ConfigurationDto.Configuration),
            JsonSerializer.Serialize(new { enabled = true, messagesMode = "Replace", messages = messagesDocument.RootElement }));
        SetupConfigApi(serverId, [
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            config
        ]);

        var broadcasts = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default)).Broadcasts;

        Assert.False(broadcasts.Enabled);
        Assert.Equal(ServerContext.DefaultBroadcastIntervalSeconds, broadcasts.IntervalSeconds);
        Assert.Empty(broadcasts.Messages);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_GlobalFetchFailureDoesNotReplaceInheritedSettingsWithDefaults()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Inheriting", RepositoryGameType.CallOfDuty4)]);
        SetupConfigApi(serverId, [
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        ]);
        _mockGlobalConfigApi.Setup(api => api.GetConfigurations(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("unavailable"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateProvider().GetAgentEnabledServersAsync(default));
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_GlobalFetchFailureAllowsCompleteServerBroadcastOverride()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Custom", RepositoryGameType.CallOfDuty4)]);
        SetupConfigApi(serverId, [
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            CreateConfigDto("broadcasts", new { enabled = true, intervalSeconds = 120, messages = new[] { new { message = "Custom" } } })
        ]);
        _mockGlobalConfigApi.Setup(api => api.GetConfigurations(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("unavailable"));

        var server = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default));

        Assert.True(server.Broadcasts.Enabled);
        Assert.Equal("Custom", Assert.Single(server.Broadcasts.Messages).Message);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_MalformedServerBroadcastDocumentDoesNotInheritGlobal()
    {
        var serverId = Guid.NewGuid();
        SetupApiSuccess([CreateGameServerDto(serverId, "Invalid", RepositoryGameType.CallOfDuty4)]);
        SetupGlobalConfigApi([CreateConfigDto("broadcasts", new
        {
            enabled = true, intervalSeconds = 120, messages = new[] { new { message = "Global" } }
        })]);
        var malformed = CreateConfigDto("broadcasts", new { });
        SetConfigProperty(malformed, nameof(ConfigurationDto.Configuration), "{");
        SetupConfigApi(serverId, [
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            malformed
        ]);

        var server = Assert.Single(await CreateProvider().GetAgentEnabledServersAsync(default));

        Assert.False(server.Broadcasts.Enabled);
        Assert.Empty(server.Broadcasts.Messages);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_ServerCod4xPluginOverride_ControlsPluginSourceFlag()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Cod4x Plugin Server Override", RepositoryGameType.CallOfDuty4x,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess([dto]);
        SetupGlobalConfigApi([
            CreateConfigDto(Cod4xPluginSettingsConstants.Namespace, new { schemaVersion = 1, enabled = false })
        ]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" }),
            CreateConfigDto(Cod4xPluginSettingsConstants.Namespace, new { schemaVersion = 1, enabled = true })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.True(Assert.Single(result).IsCod4xPluginSourceEnabled);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_GlobalCod4xPluginFlag_AppliesWhenServerConfigMissing()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Cod4x Plugin Global", RepositoryGameType.CallOfDuty4x,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess([dto]);
        SetupGlobalConfigApi([
            CreateConfigDto(Cod4xPluginSettingsConstants.Namespace, new { schemaVersion = 1, enabled = true })
        ]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.True(Assert.Single(result).IsCod4xPluginSourceEnabled);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_NonCod4x_IgnoresCod4xPluginSourceFlag()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Non-CoD4x Server", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess([dto]);
        SetupGlobalConfigApi([
            CreateConfigDto(Cod4xPluginSettingsConstants.Namespace, new { schemaVersion = 1, enabled = true })
        ]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" }),
            CreateConfigDto(Cod4xPluginSettingsConstants.Namespace, new { schemaVersion = 1, enabled = true })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.False(Assert.Single(result).IsCod4xPluginSourceEnabled);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_BroadcastMessageEnabledDefaultsToTrue_WhenMissing()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Broadcast Missing Enabled", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" }),
            CreateConfigDto("broadcasts", new
            {
                enabled = true,
                intervalSeconds = 120,
                messages = new object[]
                {
                    new { message = "Message A" }
                }
            })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        var server = Assert.Single(result);
        Assert.True(Assert.Single(server.Broadcasts.Messages).Enabled);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_InvalidBroadcastSettings_DefaultsSafely()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Broadcast Defaults", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" }),
            CreateConfigDto("broadcasts", new
            {
                enabled = "invalid",
                intervalSeconds = "bad",
                messages = new object[]
                {
                    new { message = "Message A", enabled = "bad" },
                    new { message = "", enabled = true },
                    new { enabled = true }
                }
            })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        var server = Assert.Single(result);
        Assert.False(server.Broadcasts.Enabled);
        Assert.Equal(ServerContext.DefaultBroadcastIntervalSeconds, server.Broadcasts.IntervalSeconds);
        Assert.Empty(server.Broadcasts.Messages);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_BroadcastChanges_ChangeConfigHash()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Broadcast Hash", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });

        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" }),
            CreateConfigDto("broadcasts", new
            {
                enabled = true,
                intervalSeconds = 60,
                messages = new object[] { new { message = "Message A", enabled = true } }
            })
        });

        var provider = CreateProvider();
        var first = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/games_mp.log" }),
            CreateConfigDto("broadcasts", new
            {
                enabled = true,
                intervalSeconds = 60,
                messages = new object[] { new { message = "Message B", enabled = true } }
            })
        });

        var second = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.NotEqual(first.Single().ConfigHash, second.Single().ConfigHash);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_WhenApiFails_DoesNotReplaceInventoryWithAnEmptyFleet()
    {
        // Arrange
        var apiResult = new ApiResult<CollectionModel<GameServerDto>>(HttpStatusCode.InternalServerError);

        _mockGameServersApi
            .Setup(a => a.GetGameServers(null, null, null, 0, 50, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(apiResult);

        var provider = CreateProvider();

        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetAgentEnabledServersAsync(CancellationToken.None));
        Assert.Null(provider.Inventory);
    }

    [Theory]
    [InlineData("runtimeState")]
    [InlineData("RuntimeState")]
    [InlineData("healthReport")]
    [InlineData("rolloutEvaluation")]
    [InlineData("rollout")]
    [InlineData("healthReportChannel")]
    public void ConfigHash_PluginPresentationChangesDoNotRestartAgents(string field)
    {
        var configs = new Dictionary<string, Dictionary<string, JsonElement>>
        {
            [Cod4xPluginSettingsConstants.Namespace] = new()
            {
                ["enabled"] = JsonSerializer.SerializeToElement(true),
                [field] = JsonSerializer.SerializeToElement(new { lastOperationUtc = DateTime.UnixEpoch, lastError = "Waiting." })
            }
        };
        var before = RepositoryServerConfigProvider.ComputeConfigHash(configs);
        configs[Cod4xPluginSettingsConstants.Namespace][field] = JsonSerializer.SerializeToElement(new
        {
            lastOperationUtc = DateTime.UnixEpoch.AddMinutes(1),
            lastError = "Still waiting."
        });

        Assert.Equal(before, RepositoryServerConfigProvider.ComputeConfigHash(configs));
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("operationRequest")]
    [InlineData("pluginRootDirectory")]
    [InlineData("runtimeConfig")]
    public void ConfigHash_PluginOperatorIntentChangesStillRestartAgents(string field)
    {
        var configs = new Dictionary<string, Dictionary<string, JsonElement>>
        {
            [Cod4xPluginSettingsConstants.Namespace] = new() { [field] = JsonSerializer.SerializeToElement("before") }
        };
        var before = RepositoryServerConfigProvider.ComputeConfigHash(configs);
        configs[Cod4xPluginSettingsConstants.Namespace][field] = JsonSerializer.SerializeToElement("after");

        Assert.NotEqual(before, RepositoryServerConfigProvider.ComputeConfigHash(configs));
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_SkipsServersWithMissingFileTransportConfig()
    {
        // Arrange — config has rcon + agent but no file transport namespace
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "No File Transport Config", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        });

        var provider = CreateProvider();

        // Act
        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        // Assert — server should be skipped
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_SkipsServersWithMissingRconConfig()
    {
        // Arrange — config has file transport + agent but no rcon namespace
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "No RCON Config", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        });

        var provider = CreateProvider();

        // Act
        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        // Assert — server should be skipped
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_SkipsServersWithMissingAgentConfig()
    {
        // Arrange — config has file transport + rcon but no agent namespace
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "No Agent Config", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" })
        });

        var provider = CreateProvider();

        // Act
        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        // Assert — server should be skipped
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_WhenExceptionThrown_DoesNotReturnASuccessfulEmptyFleet()
    {
        // Arrange
        _mockGameServersApi
            .Setup(a => a.GetGameServers(null, null, null, 0, 50, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Network error"));

        var provider = CreateProvider();

        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetAgentEnabledServersAsync(CancellationToken.None));
        Assert.Null(provider.Inventory);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_WhenConfigApiReturnsEmpty_SkipsServer()
    {
        // Arrange — config API returns empty (default mock behavior), server should be skipped
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Empty Config Server", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });

        var provider = CreateProvider();

        // Act
        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        // Assert — no configs means required namespaces are missing, server is skipped
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_WhenConfigApiFails_PreservesThePreviousInventory()
    {
        // Arrange — config API throws for this server
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Error Server", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });

        _mockConfigApi
            .Setup(a => a.GetConfigurations(serverId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Config API unreachable"));

        var provider = CreateProvider();

        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetAgentEnabledServersAsync(CancellationToken.None));
        Assert.Null(provider.Inventory);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_MalformedFileTransportJsonSkipsServer()
    {
        // Arrange — file transport config has malformed JSON, so the namespace is missing
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Bad JSON Server", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });

        var malformedConfig = new ConfigurationDto();
        SetConfigProperty(malformedConfig, nameof(ConfigurationDto.Namespace), "ftp");
        SetConfigProperty(malformedConfig, nameof(ConfigurationDto.Configuration), "not valid json {{{");

        SetupConfigApi(serverId, new[]
        {
            malformedConfig,
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        });

        var provider = CreateProvider();

        // Act
        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        // Assert — malformed file transport config means server is skipped
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_SetsBanFileSyncEnabled()
    {
        // Arrange
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "BanSync Server", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960,
            banFileSyncEnabled: false);

        SetupApiSuccess(new[] { dto });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        });

        var provider = CreateProvider();

        // Act
        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        // Assert
        Assert.Single(result);
        Assert.False(result[0].BanFileSyncEnabled);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_FtpPortFromConfigAsString()
    {
        // Arrange — config has port as a string value
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "String Port", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = "2222", username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        });

        var provider = CreateProvider();

        // Act
        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        // Assert — string port should be parsed
        Assert.Single(result);
        Assert.Equal(2222, result[0].FtpPort);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_SkipsServersWithIncompleteFileTransportConfig()
    {
        // Arrange — file transport namespace exists but is missing required keys
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Incomplete File Transport", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess(new[] { dto });
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" })
        });

        var provider = CreateProvider();

        // Act
        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        // Assert — incomplete file transport config means server is skipped
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_UsesFixture_AgentBroadcastBanfileInputs()
    {
        var fixture = LoadFixture("agent-broadcast-banfile-happy-path.json");
        var dto = CreateGameServerDto(
            fixture.Server.Id,
            fixture.Server.Title,
            Enum.Parse<RepositoryGameType>(fixture.Server.GameType, ignoreCase: true),
            hostname: fixture.Server.Hostname,
            queryPort: fixture.Server.QueryPort,
            banFileSyncEnabled: fixture.Server.BanFileSyncEnabled,
            ftpEnabled: fixture.Server.FtpEnabled,
            rconEnabled: fixture.Server.RconEnabled,
            fileTransportType: fixture.Server.FileTransportType,
            fileTransportEnabled: fixture.Server.FileTransportEnabled,
            banFileRootPath: fixture.Server.BanFileRootPath);

        SetupApiSuccess([dto]);
        SetupGlobalConfigApi(fixture.GlobalConfigurations.Select(ToConfigurationDto).ToArray());
        SetupConfigApi(fixture.Server.Id, fixture.Configurations.Select(ToConfigurationDto).ToArray());

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        var server = Assert.Single(result);
        Assert.Equal(fixture.Server.BanFileRootPath, server.BanFileRootPath);
        Assert.True(server.BanFileSyncEnabled);
        Assert.Equal("^6[Fixture Global]^7", server.AgentNamePrefix);
        Assert.Equal("/var/log/game_mp.log", server.LogFilePath);
        Assert.True(server.Broadcasts.Enabled);
        Assert.Equal(180, server.Broadcasts.IntervalSeconds);
        Assert.Equal(2, server.Broadcasts.Messages.Count);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_FixtureLock_BroadcastMessageStringEnabledParsesMessage()
    {
        var fixture = LoadFixture("agent-broadcast-message-enabled-string-gap.json");
        var dto = CreateGameServerDto(
            fixture.Server.Id,
            fixture.Server.Title,
            Enum.Parse<RepositoryGameType>(fixture.Server.GameType, ignoreCase: true),
            hostname: fixture.Server.Hostname,
            queryPort: fixture.Server.QueryPort,
            banFileSyncEnabled: fixture.Server.BanFileSyncEnabled,
            ftpEnabled: fixture.Server.FtpEnabled,
            rconEnabled: fixture.Server.RconEnabled,
            fileTransportType: fixture.Server.FileTransportType,
            fileTransportEnabled: fixture.Server.FileTransportEnabled,
            banFileRootPath: fixture.Server.BanFileRootPath);

        SetupApiSuccess([dto]);
        SetupConfigApi(fixture.Server.Id, fixture.Configurations.Select(ToConfigurationDto).ToArray());

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        var server = Assert.Single(result);
        Assert.True(server.Broadcasts.Enabled);
        Assert.Equal(120, server.Broadcasts.IntervalSeconds);
        var message = Assert.Single(server.Broadcasts.Messages);
        Assert.Equal("This message uses a string bool", message.Message);
        Assert.True(message.Enabled);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_FixtureLock_EmptyBanFileRootPathFallsBackToSlash()
    {
        var fixture = LoadFixture("agent-empty-banfile-rootpath.json");
        var dto = CreateGameServerDto(
            fixture.Server.Id,
            fixture.Server.Title,
            Enum.Parse<RepositoryGameType>(fixture.Server.GameType, ignoreCase: true),
            hostname: fixture.Server.Hostname,
            queryPort: fixture.Server.QueryPort,
            banFileSyncEnabled: fixture.Server.BanFileSyncEnabled,
            ftpEnabled: fixture.Server.FtpEnabled,
            rconEnabled: fixture.Server.RconEnabled,
            fileTransportType: fixture.Server.FileTransportType,
            fileTransportEnabled: fixture.Server.FileTransportEnabled,
            banFileRootPath: fixture.Server.BanFileRootPath);

        SetupApiSuccess([dto]);
        SetupConfigApi(fixture.Server.Id, fixture.Configurations.Select(ToConfigurationDto).ToArray());

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.Equal("/", Assert.Single(result).BanFileRootPath);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_FixtureLock_MissingAgentLogFilePathSkipsServer()
    {
        var fixture = LoadFixture("agent-missing-logfilepath-gap.json");
        var dto = CreateGameServerDto(
            fixture.Server.Id,
            fixture.Server.Title,
            Enum.Parse<RepositoryGameType>(fixture.Server.GameType, ignoreCase: true),
            hostname: fixture.Server.Hostname,
            queryPort: fixture.Server.QueryPort,
            banFileSyncEnabled: fixture.Server.BanFileSyncEnabled,
            ftpEnabled: fixture.Server.FtpEnabled,
            rconEnabled: fixture.Server.RconEnabled,
            fileTransportType: fixture.Server.FileTransportType,
            fileTransportEnabled: fixture.Server.FileTransportEnabled,
            banFileRootPath: fixture.Server.BanFileRootPath);

        SetupApiSuccess([dto]);
        SetupConfigApi(fixture.Server.Id, fixture.Configurations.Select(ToConfigurationDto).ToArray());

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        // Baseline lock for current behavior gap: no fallback when agent.logFilePath is absent.
        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_SkipsServer_WhenAgentSchemaVersionUnsupported()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Unsupported Agent Schema", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { schemaVersion = 99, logFilePath = "/logs/game.log", agentName = "^2[Unsupported]^7" })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_UsesBroadcastDefaults_WhenBroadcastSchemaVersionUnsupported()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Unsupported Broadcast Schema", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            CreateConfigDto("broadcasts", new
            {
                schemaVersion = 99,
                enabled = true,
                intervalSeconds = 15,
                messages = new object[] { new { message = "Should be ignored", enabled = true } }
            })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        var server = Assert.Single(result);
        Assert.False(server.Broadcasts.Enabled);
        Assert.Equal(ServerContext.DefaultBroadcastIntervalSeconds, server.Broadcasts.IntervalSeconds);
        Assert.Empty(server.Broadcasts.Messages);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_UsesBroadcastDefaults_WhenBroadcastSchemaVersionIsInvalidShape()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Invalid Broadcast Schema Shape", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            CreateConfigDto("broadcasts", new
            {
                schemaVersion = new { value = 1 },
                enabled = true,
                intervalSeconds = 15,
                messages = new object[] { new { message = "Should be ignored", enabled = true } }
            })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        var server = Assert.Single(result);
        Assert.False(server.Broadcasts.Enabled);
        Assert.Equal(ServerContext.DefaultBroadcastIntervalSeconds, server.Broadcasts.IntervalSeconds);
        Assert.Empty(server.Broadcasts.Messages);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_UsesTypedBanFileInterval_WhenProvided()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Typed Banfile Interval", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            CreateConfigDto("banfiles", new { checkIntervalSeconds = 15 })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.Equal(ServerContext.MinBanFileCheckIntervalSeconds, Assert.Single(result).BanFileCheckIntervalSeconds);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_UsesTypedBanFileInterval_WhenNumericFieldsAreStrings()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Typed Banfile Interval String Numbers", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            CreateConfigDto("banfiles", new { schemaVersion = "1", checkIntervalSeconds = "15" })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.Equal(ServerContext.MinBanFileCheckIntervalSeconds, Assert.Single(result).BanFileCheckIntervalSeconds);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_DoesNotSkipServer_WhenOptionalAgentFieldTypeIsInvalid()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Agent Optional Type Mismatch", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log", agentName = 123 })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        var server = Assert.Single(result);
        Assert.Equal("/logs/game.log", server.LogFilePath);
        Assert.Equal(ServerContext.DefaultAgentNamePrefix, server.AgentNamePrefix);
    }

    [Fact]
    public async Task GetAgentEnabledServersAsync_UsesDefaultBanFileInterval_WhenBanFileSchemaVersionUnsupported()
    {
        var serverId = Guid.NewGuid();
        var dto = CreateGameServerDto(serverId, "Unsupported Banfile Schema", RepositoryGameType.CallOfDuty4,
            hostname: "game.example.com", queryPort: 28960);

        SetupApiSuccess([dto]);
        SetupConfigApi(serverId, new[]
        {
            CreateConfigDto("ftp", new { hostname = "ftp.example.com", port = 21, username = "user", password = "pass" }),
            CreateConfigDto("rcon", new { password = "secret" }),
            CreateConfigDto("agent", new { logFilePath = "/logs/game.log" }),
            CreateConfigDto("banfiles", new { schemaVersion = 99, checkIntervalSeconds = 15 })
        });

        var provider = CreateProvider();

        var result = await provider.GetAgentEnabledServersAsync(CancellationToken.None);

        Assert.Equal(ServerContext.DefaultBanFileCheckIntervalSeconds, Assert.Single(result).BanFileCheckIntervalSeconds);
    }

    private static ServerConfigFixture LoadFixture(string fixtureFileName)
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Agents", "Fixtures", fixtureFileName);
        var json = File.ReadAllText(fixturePath);
        var fixture = JsonSerializer.Deserialize<ServerConfigFixture>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        return fixture ?? throw new InvalidOperationException($"Failed to deserialize fixture '{fixtureFileName}'.");
    }

    private static ConfigurationDto ToConfigurationDto(FixtureConfiguration configuration) =>
        CreateConfigDto(configuration.Namespace, configuration.Configuration);

    private void SetupApiSuccess(GameServerDto[] dtos)
    {
        var collection = new CollectionModel<GameServerDto>(dtos);
        var apiResponse = new ApiResponse<CollectionModel<GameServerDto>>(collection);
        var apiResult = new ApiResult<CollectionModel<GameServerDto>>(HttpStatusCode.OK, apiResponse);

        _mockGameServersApi
            .Setup(a => a.GetGameServers(null, null, null, 0, 50, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(apiResult);
    }

    private void SetupConfigApi(Guid serverId, ConfigurationDto[] configs)
    {
        var collection = new CollectionModel<ConfigurationDto>(configs);
        var apiResponse = new ApiResponse<CollectionModel<ConfigurationDto>>(collection);
        var apiResult = new ApiResult<CollectionModel<ConfigurationDto>>(HttpStatusCode.OK, apiResponse);

        _mockConfigApi
            .Setup(a => a.GetConfigurations(serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(apiResult);
    }

    private void SetupGlobalConfigApi(ConfigurationDto[] configs)
    {
        var collection = new CollectionModel<ConfigurationDto>(configs);
        var apiResponse = new ApiResponse<CollectionModel<ConfigurationDto>>(collection);
        var apiResult = new ApiResult<CollectionModel<ConfigurationDto>>(HttpStatusCode.OK, apiResponse);

        _mockGlobalConfigApi
            .Setup(a => a.GetConfigurations(It.IsAny<CancellationToken>()))
            .ReturnsAsync(apiResult);
    }

    private static ConfigurationDto CreateConfigDto(string ns, object configObj)
    {
        var dto = new ConfigurationDto();
        SetConfigProperty(dto, nameof(ConfigurationDto.Namespace), ns);
        SetConfigProperty(dto, nameof(ConfigurationDto.Configuration), JsonSerializer.Serialize(configObj));
        return dto;
    }

    private static ConfigurationDto CreateConfigDto(string ns, JsonElement configJson)
    {
        var dto = new ConfigurationDto();
        SetConfigProperty(dto, nameof(ConfigurationDto.Namespace), ns);
        SetConfigProperty(dto, nameof(ConfigurationDto.Configuration), configJson.GetRawText());
        return dto;
    }

    private static void SetConfigProperty(ConfigurationDto dto, string propertyName, object? value) =>
        typeof(ConfigurationDto).GetProperty(propertyName)!.SetValue(dto, value);

    private static GameServerDto CreateGameServerDto(
        Guid serverId, string title, RepositoryGameType gameType,
        string hostname = "localhost", int queryPort = 28960,
        bool banFileSyncEnabled = true,
        bool ftpEnabled = true,
        bool rconEnabled = true,
        string? fileTransportType = null,
        bool? fileTransportEnabled = null,
        string? banFileRootPath = null)
    {
        var dto = new GameServerDto();
        var type = typeof(GameServerDto);

        SetProperty(type, dto, nameof(GameServerDto.GameServerId), serverId);
        SetProperty(type, dto, nameof(GameServerDto.Title), title);
        SetProperty(type, dto, nameof(GameServerDto.GameType), gameType);
        SetProperty(type, dto, nameof(GameServerDto.Hostname), hostname);
        SetProperty(type, dto, nameof(GameServerDto.QueryPort), queryPort);
        SetProperty(type, dto, nameof(GameServerDto.AgentEnabled), true);
        SetProperty(type, dto, nameof(GameServerDto.BanFileSyncEnabled), banFileSyncEnabled);
        SetProperty(type, dto, nameof(GameServerDto.FtpEnabled), ftpEnabled);
        SetProperty(type, dto, nameof(GameServerDto.RconEnabled), rconEnabled);
        SetOptionalProperty(type, dto, "FileTransportType", fileTransportType);
        SetOptionalProperty(type, dto, "FileTransportEnabled", fileTransportEnabled);
        SetOptionalProperty(type, dto, "BanFileRootPath", banFileRootPath);

        return dto;
    }

    private static void SetProperty(Type type, object obj, string propertyName, object? value) =>
        type.GetProperty(propertyName)!.SetValue(obj, value);

    private static void SetOptionalProperty(Type type, object obj, string propertyName, object? value)
    {
        var property = type.GetProperty(propertyName);
        if (property is not null)
        {
            if (value is string text && property.PropertyType.IsEnum)
            {
                if (Enum.TryParse(property.PropertyType, text, ignoreCase: true, out var parsed))
                {
                    property.SetValue(obj, parsed);
                    return;
                }

                var unsupported = Enum.ToObject(property.PropertyType, 999);
                property.SetValue(obj, unsupported);
                return;
            }

            property.SetValue(obj, value);
        }
    }

    private sealed class ServerConfigFixture
    {
        public required FixtureServer Server { get; set; }
        public required List<FixtureConfiguration> Configurations { get; set; }
        public List<FixtureConfiguration> GlobalConfigurations { get; set; } = [];
    }

    private sealed class FixtureServer
    {
        public required Guid Id { get; set; }
        public required string Title { get; set; }
        public required string GameType { get; set; }
        public required string Hostname { get; set; }
        public required int QueryPort { get; set; }
        public bool BanFileSyncEnabled { get; set; }
        public bool FtpEnabled { get; set; }
        public bool RconEnabled { get; set; }
        public string? FileTransportType { get; set; }
        public bool? FileTransportEnabled { get; set; }
        public string? BanFileRootPath { get; set; }
    }

    private sealed class FixtureConfiguration
    {
        public required string Namespace { get; set; }
        public required JsonElement Configuration { get; set; }
    }
}
