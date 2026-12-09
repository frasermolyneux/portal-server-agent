using System.Net;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;
using Newtonsoft.Json;

using MX.Api.Abstractions;

using XtremeIdiots.Portal.Integrations.Servers.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Integrations.Servers.Abstractions.Models.V1.Rcon;
using XtremeIdiots.Portal.Repository.Abstractions.Constants.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Configurations;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Server.Agent.App.Agents;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Cod4xCommands;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Agents;

public class CoD4xCommandPowerReconciliationServiceTests
{
    private readonly Mock<IRepositoryApiClient> _mockRepositoryApiClient = new();
    private readonly Mock<IVersionedGlobalConfigurationsApi> _mockVersionedGlobalConfigurationsApi = new();
    private readonly Mock<IGlobalConfigurationsApi> _mockGlobalConfigurationsApi = new();
    private readonly Mock<IVersionedGameServerConfigurationsApi> _mockVersionedGameServerConfigurationsApi = new();
    private readonly Mock<IGameServerConfigurationsApi> _mockGameServerConfigurationsApi = new();
    private readonly Mock<ICoD4xRconApi> _mockCoD4xRconApi = new();

    private readonly Guid _serverId = Guid.NewGuid();

    public CoD4xCommandPowerReconciliationServiceTests()
    {
        _mockCoD4xRconApi.Setup(x => x.CmdList(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(HttpStatusCode.OK, new ApiResponse<string>("0 commands\n")));
    }

    private CoD4xCommandPowerReconciliationService CreateService(
        IServerConfigProvider? configProvider = null,
        ILogger<CoD4xCommandPowerReconciliationService>? logger = null)
    {
        _mockRepositoryApiClient.Setup(x => x.GlobalConfigurations).Returns(_mockVersionedGlobalConfigurationsApi.Object);
        _mockVersionedGlobalConfigurationsApi.Setup(x => x.V1).Returns(_mockGlobalConfigurationsApi.Object);

        _mockRepositoryApiClient.Setup(x => x.GameServerConfigurations).Returns(_mockVersionedGameServerConfigurationsApi.Object);
        _mockVersionedGameServerConfigurationsApi.Setup(x => x.V1).Returns(_mockGameServerConfigurationsApi.Object);

        return new CoD4xCommandPowerReconciliationService(
            _mockRepositoryApiClient.Object,
            _mockCoD4xRconApi.Object,
            logger ?? NullLogger<CoD4xCommandPowerReconciliationService>.Instance,
            configProvider);
    }

    [Fact]
    public async Task ReconcileAsync_UsesCurrentRefreshSnapshotForMissingServerSettings()
    {
        var provider = new Mock<IServerConfigProvider>();
        var snapshot = new CommandSettingsSnapshot(
            new(true, JsonConvert.SerializeObject(new { schemaVersion = 1, enabled = true, commands = new { kick = new { minPower = 70 } } })),
            new(false, null));
        provider.Setup(x => x.TryGetCommandSettings(_serverId, out snapshot)).Returns(true);
        _mockCoD4xRconApi.Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(HttpStatusCode.OK, new ApiResponse<string>(CommandList("kick 35"))));
        _mockCoD4xRconApi.Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(HttpStatusCode.OK, new ApiResponse<string>("changed required power of cmd: kick to new power: 70")));

        await CreateService(provider.Object).ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        _mockGlobalConfigurationsApi.Verify(x => x.GetConfiguration(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockGameServerConfigurationsApi.Verify(x => x.GetConfiguration(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(_serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "kick" && r.MinPower == 70),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileAsync_FallsBackToFreshReadsWhenSnapshotUnavailable()
    {
        var provider = new Mock<IServerConfigProvider>();
        SetupGlobalSettings(new { schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion, enabled = false });
        SetupServerSettingsNotFound();

        await CreateService(provider.Object).ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        _mockGlobalConfigurationsApi.Verify(x => x.GetConfiguration(Cod4xCommandSettingsConstants.Namespace, It.IsAny<CancellationToken>()), Times.Once);
        _mockGameServerConfigurationsApi.Verify(x => x.GetConfiguration(_serverId, Cod4xCommandSettingsConstants.Namespace, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileAsync_UpdatesCommandPower_WhenGlobalEnforcementEnabled()
    {
        // Arrange
        SetupGlobalSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new
            {
                kick = new { minPower = 70 }
            }
        });

        SetupServerSettingsNotFound();

        _mockCoD4xRconApi
            .Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>(CommandList("kick                    35\nAdminListCommands       95"))));

        _mockCoD4xRconApi
            .Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>("changed required power of cmd: kick to new power: 70")));

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            _serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "kick" && r.MinPower == 70),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileAsync_EnforcesWhenServerOverrideEnabledEvenIfGlobalDisabled()
    {
        // Arrange
        SetupGlobalSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = false,
            commands = new { }
        });

        SetupServerSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new
            {
                AdminListCommands = new { minPower = 65 }
            }
        });

        _mockCoD4xRconApi
            .Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>(CommandList("AdminListCommands       95"))));

        _mockCoD4xRconApi
            .Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>("changed required power of cmd: AdminListCommands to new power: 65")));

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            _serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "AdminListCommands" && r.MinPower == 65),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileAsync_DoesNotApplyServerOverrides_WhenServerScopeDisabled()
    {
        // Arrange
        SetupGlobalSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new
            {
                kick = new { minPower = 70 }
            }
        });

        SetupServerSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = false,
            commands = new
            {
                kick = new { minPower = 50 }
            }
        });

        _mockCoD4xRconApi
            .Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>(CommandList("kick                    35"))));

        _mockCoD4xRconApi
            .Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>("changed required power of cmd: kick to new power: 70")));

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            _serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "kick" && r.MinPower == 70),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileAsync_SkipsWhenBothGlobalAndServerEnforcementDisabled()
    {
        // Arrange
        SetupGlobalSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = false,
            commands = new { }
        });

        SetupServerSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = false,
            commands = new { }
        });

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminListCommands(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            It.IsAny<Guid>(),
            It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileAsync_ResolvesAliasAndSetsCanonicalCommandPower()
    {
        // Arrange
        SetupGlobalSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new { }
        });

        SetupServerSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new
            {
                cmdpowerlist = new { minPower = 65 }
            }
        });

        _mockCoD4xRconApi
            .Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>(CommandList("AdminListCommands       95"))));

        _mockCoD4xRconApi
            .Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>("changed required power of cmd: AdminListCommands to new power: 65")));

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            _serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "AdminListCommands" && r.MinPower == 65),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileAsync_UpdatesPortalPluginHealthPower_WhenCommandIsListed()
    {
        // Arrange
        SetupGlobalSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new
            {
                portalpluginhealth = new { minPower = 70 }
            }
        });

        SetupServerSettingsNotFound();

        _mockCoD4xRconApi
            .Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>(CommandList("portalpluginhealth      98"))));

        _mockCoD4xRconApi
            .Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>("changed required power of cmd: portalpluginhealth to new power: 70")));

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            _serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "portalpluginhealth" && r.MinPower == 70),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileAsync_DoesNotSetPortalPluginHealth_WhenCommandIsUnlistedAndExplicitlyConfigured()
    {
        // Arrange
        SetupGlobalSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new
            {
                portalpluginhealth = new { minPower = 70 }
            }
        });

        SetupServerSettingsNotFound();

        _mockCoD4xRconApi
            .Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>(CommandList("kick                    35"))));

        _mockCoD4xRconApi
            .Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>("changed required power")));

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            _serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "portalpluginhealth" && r.MinPower == 70),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileAsync_DoesNotSetPortalPluginHealthPower_WhenCommandIsNotListedAndNotExplicitlyConfigured()
    {
        // Arrange
        SetupGlobalSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new { }
        });

        SetupServerSettingsNotFound();

        _mockCoD4xRconApi
            .Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>(CommandList("kick                    35"))));

        _mockCoD4xRconApi
            .Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>("changed required power")));

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            _serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "portalpluginhealth"),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileAsync_SetsPowerTo100_WhenCommandIsDisabledBySettings()
    {
        // Arrange
        SetupGlobalSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new
            {
                kick = new { enabled = false }
            }
        });

        SetupServerSettingsNotFound();

        _mockCoD4xRconApi
            .Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>(CommandList("kick                    35"))));

        _mockCoD4xRconApi
            .Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>("changed required power of cmd: kick to new power: 100")));

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            _serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "kick" && r.MinPower == 100),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileAsync_LeavesPortalPluginHealthHidden_WhenExplicitlyDisabledAndNotListed()
    {
        // Arrange
        SetupGlobalSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new
            {
                portalpluginhealth = new { enabled = false }
            }
        });

        SetupServerSettingsNotFound();

        _mockCoD4xRconApi
            .Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>(CommandList("kick                    35"))));

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            _serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "portalpluginhealth"),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileAsync_Skips_WhenGlobalFetchFailsAndServerEnabled()
    {
        // Arrange
        _mockGlobalConfigurationsApi
            .Setup(x => x.GetConfiguration(Cod4xCommandSettingsConstants.Namespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<ConfigurationDto>(
                HttpStatusCode.InternalServerError,
                new ApiResponse<ConfigurationDto>(new ApiError("SERVER_ERROR", "global failed"))));

        SetupServerSettings(new
        {
            schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
            enabled = true,
            commands = new
            {
                kick = new { minPower = 80 }
            }
        });

        _mockCoD4xRconApi
            .Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>(CommandList("kick                    35"))));

        _mockCoD4xRconApi
            .Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(
                HttpStatusCode.OK,
                new ApiResponse<string>("changed required power of cmd: kick to new power: 80")));

        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        // Assert
        _mockCoD4xRconApi.Verify(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(
            _serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "kick" && r.MinPower == 80),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileAsync_SkipsWhenServerSettingsFetchFails()
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { kick = new { minPower = 20 } } });
        _mockGameServerConfigurationsApi
            .Setup(x => x.GetConfiguration(_serverId, Cod4xCommandSettingsConstants.Namespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<ConfigurationDto>(
                HttpStatusCode.InternalServerError,
                new ApiResponse<ConfigurationDto>(new ApiError("SERVER_ERROR", "server settings failed"))));

        await CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        _mockCoD4xRconApi.Verify(x => x.AdminListCommands(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileAsync_SkipsWhenGameTypeIsNotCoD4x()
    {
        // Arrange
        var service = CreateService();

        // Act
        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4));

        // Assert
        _mockGlobalConfigurationsApi.Verify(x => x.GetConfiguration(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.AdminListCommands(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("dumpbanlist", 30)]
    [InlineData("dumpportalbanlist", 30)]
    [InlineData("portalpluginhealth", 70)]
    [InlineData("portalpluginloglevel", 98)]
    public async Task ReconcileAsync_OnlyManagesPluginCommandsWhenExplicitlyConfigured(string command, int target)
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new Dictionary<string, object> { [command] = new { minPower = target } } });
        SetupServerSettingsNotFound();
        SetupList(CommandList($"{command} 5"));
        SetupSuccessfulChanges();

        await CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        VerifyChange(command, target, Times.Once());
    }

    [Fact]
    public async Task ReconcileAsync_DoesNotApplyRecommendedPowersOrUnconfiguredPluginDefaults()
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { } });
        SetupServerSettingsNotFound();
        SetupList(CommandList("kick 35\nsysteminfo 1\ndumpbanlist 15\nportalpluginloglevel 5\nrotation 1\nnextmap 1"));
        SetupSuccessfulChanges();

        await CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(_serverId,
            It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileAsync_InheritsGlobalCommandPropertiesAndNormalizesAliases()
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { cmdpowerlist = new { enabled = false, minPower = 20 }, kickid = new { minPower = 50 } } });
        SetupServerSettings(new { schemaVersion = 1, enabled = true, commands = new { ADMINLISTCOMMANDS = new { enabled = true }, KICK = new { minPower = 20 } } });
        SetupList(CommandList("^1cmdpowerlist 95\nKICKID 35"));
        SetupSuccessfulChanges();

        await CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        VerifyChange("AdminListCommands", 20, Times.Once());
        VerifyChange("kick", 20, Times.Once());
    }

    [Fact]
    public async Task ReconcileAsync_IgnoresUnverifiedAndUnknownCommandsEvenWhenConfiguredAndListed()
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { rotation = new { minPower = 50 }, nextmap = new { enabled = false }, customcmd = new { minPower = 50 } } });
        SetupServerSettingsNotFound();
        SetupList(CommandList("rotation 1\nnextmap 1\ncustomcmd 1"));
        SetupSuccessfulChanges();

        await CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(_serverId,
            It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileAsync_ApprovedExplicitPowersAreNoOpsWhenAlreadyEffective()
    {
        var powers = new Dictionary<string, int>
        {
            ["cmdlist"] = 1,
            ["serverinfo"] = 1,
            ["ministatus"] = 1,
            ["kick"] = 20,
            ["AdminListCommands"] = 20,
            ["tempban"] = 50,
            ["permban"] = 50,
            ["map"] = 50,
            ["map_restart"] = 50,
            ["say"] = 50,
            ["screensay"] = 50,
            ["tell"] = 50,
            ["screentell"] = 50,
            ["getss"] = 50,
            ["dumpuser"] = 50,
            ["undercover"] = 50,
            ["record"] = 50,
            ["stoprecord"] = 50,
            ["AdminListAdmins"] = 70,
            ["systeminfo"] = 70,
            ["getmodules"] = 70,
            ["gametype"] = 70,
            ["portalpluginhealth"] = 70,
            ["unban"] = 98,
            ["ChangePassword"] = 98,
            ["AdminRemoveAdmin"] = 98,
            ["AdminAddAdmin"] = 98,
            ["AdminChangePassword"] = 98,
            ["AdminChangeCommandPower"] = 98,
            ["exec"] = 98,
            ["set"] = 98,
            ["cvarlist"] = 98,
            ["portalpluginloglevel"] = 98,
            ["dumpbanlist"] = 30,
            ["dumpportalbanlist"] = 30
        };
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = powers.ToDictionary(pair => pair.Key, pair => new { minPower = pair.Value }) });
        SetupServerSettingsNotFound();
        SetupList(CommandList(string.Join("\n", powers.Select(pair => $"{pair.Key} {pair.Value}"))));
        SetupSuccessfulChanges();

        await CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(_serverId,
            It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileAsync_ReportsUnlistedPower100AsAmbiguous()
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { kick = new { enabled = false } } });
        SetupServerSettingsNotFound();
        SetupList(CommandList("serverinfo 1"));
        var logger = new Mock<ILogger<CoD4xCommandPowerReconciliationService>>();

        await CreateService(logger: logger.Object).ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(_serverId,
            It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(logger.Invocations, invocation => invocation.Method.Name == nameof(ILogger.Log) &&
            invocation.Arguments[2]?.ToString()?.Contains("kick", StringComparison.Ordinal) == true &&
            invocation.Arguments[2]?.ToString()?.Contains("ambiguousUnlisted=", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData("kick")]
    [InlineData("portalpluginhealth")]
    public async Task ReconcileAsync_ReenablesRegisteredCommandAfterDisabling(string command)
    {
        SetupServerSettingsNotFound();
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new Dictionary<string, object> { [command] = new { enabled = false, minPower = 20 } } });
        SetupList(CommandList($"{command} 20"));
        SetupSuccessfulChanges();
        var service = CreateService();

        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        VerifyChange(command, 100, Times.Once());
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new Dictionary<string, object> { [command] = new { enabled = true, minPower = 20 } } });
        SetupList(CommandList("serverinfo 1"));
        _mockCoD4xRconApi.Setup(x => x.CmdList(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(HttpStatusCode.OK, new ApiResponse<string>($"{command}\nserverinfo\n2 commands\n")));

        await service.ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        VerifyChange(command, 20, Times.Once());
    }

    [Theory]
    [InlineData("kick\n")]
    [InlineData("kick\n2 commands\n")]
    [InlineData("kick\nerror: denied\n1 commands\n")]
    [InlineData("kickid\n1 commands\n")]
    public async Task ReconcileAsync_DoesNotReenableWhenRegistrationIsNotConfirmed(string registrationList)
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { kick = new { minPower = 20 } } });
        SetupServerSettingsNotFound();
        SetupList(CommandList("serverinfo 1"));
        _mockCoD4xRconApi.Setup(x => x.CmdList(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(HttpStatusCode.OK, new ApiResponse<string>(registrationList)));
        SetupSuccessfulChanges();

        await CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        VerifyChange("kick", 20, Times.Never());
    }

    [Fact]
    public async Task ReconcileAsync_ContinuesWithListedCommandsWhenRegistrationLookupThrows()
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { kick = new { minPower = 20 }, portalpluginhealth = new { minPower = 70 } } });
        SetupServerSettingsNotFound();
        SetupList(CommandList("kick 35"));
        _mockCoD4xRconApi.Setup(x => x.CmdList(_serverId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("RCON timeout"));
        SetupSuccessfulChanges();

        await CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        VerifyChange("kick", 20, Times.Once());
        VerifyChange("portalpluginhealth", 70, Times.Never());
    }

    [Fact]
    public async Task ReconcileAsync_PropagatesCancellationFromRegistrationLookup()
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { kick = new { minPower = 20 } } });
        SetupServerSettingsNotFound();
        SetupList(CommandList("serverinfo 1"));
        using var cts = new CancellationTokenSource();
        _mockCoD4xRconApi.Setup(x => x.CmdList(_serverId, It.IsAny<CancellationToken>()))
            .Callback(() => cts.Cancel())
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x), cts.Token));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    public async Task ReconcileAsync_DoesNotAttemptUnsupportedMinistatusPower(int power, bool enabled)
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { ministatus = new { minPower = power, enabled } } });
        SetupServerSettingsNotFound();
        SetupList(CommandList("ministatus 1"));
        SetupSuccessfulChanges();

        await CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(_serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == "ministatus"),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("kick 35")]
    [InlineData("kick 35\n2 commands with specified power settings are shown\n0 commands are hidden because the required power level for those commands is set to 100 or 0\nType cmdlist to get a complete list of all commands")]
    [InlineData("kick 999\n1 commands with specified power settings are shown\n0 commands are hidden because the required power level for those commands is set to 100 or 0\nType cmdlist to get a complete list of all commands")]
    [InlineData("error: permission denied")]
    public async Task ReconcileAsync_DoesNotActOnIncompleteOrMalformedListings(string listing)
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { kick = new { minPower = 20 } } });
        SetupServerSettingsNotFound();
        SetupList(listing);
        SetupSuccessfulChanges();

        await CreateService().ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(_serverId,
            It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("changed required power of cmd: kick to new power: 20")]
    [InlineData("loading nvconfig_v3.dat\nLoaded nvconfig_v3.dat 0 errors\nchanged required power of cmd: kick to new power: 20")]
    [InlineData("^2loading nvconfig_v3.dat\r\nLoaded nvconfig_v3.dat 0 errors\r\nchanged required power of cmd: kick to new power: 20\r\n")]
    public async Task ReconcileAsync_ReportsSuccessForMatchingChangeResponses(string output)
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { kick = new { minPower = 20 } } });
        SetupServerSettingsNotFound();
        SetupList(CommandList("kick 35"));
        _mockCoD4xRconApi.Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(HttpStatusCode.OK, new ApiResponse<string>(output)));
        var logger = new Mock<ILogger<CoD4xCommandPowerReconciliationService>>();

        await CreateService(logger: logger.Object).ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        Assert.Contains(logger.Invocations, invocation => invocation.Method.Name == nameof(ILogger.Log) &&
            invocation.Arguments[2]?.ToString()?.Contains("changed=1", StringComparison.Ordinal) == true &&
            invocation.Arguments[2]?.ToString()?.Contains("failed=0", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Failed to change power of cmd: kick Maybe this is not a valid command.")]
    [InlineData("changed required power")]
    [InlineData("changed required power of cmd: kick to new power: 50")]
    [InlineData("changed required power of cmd: map to new power: 20")]
    [InlineData("loading nvconfig_v3.dat\nLoaded nvconfig_v3.dat 1 errors\nchanged required power of cmd: kick to new power: 20")]
    [InlineData("loading nvconfig_v3.dat\nLoaded nvconfig_v3.dat 0 errors\nFailed to change power of cmd: kick Maybe this is not a valid command.")]
    [InlineData("loading nvconfig_v3.dat\nLoaded nvconfig_v3.dat 0 errors\nchanged required power of cmd: map to new power: 20")]
    [InlineData("loading nvconfig_v3.dat\nLoaded nvconfig_v3.dat 0 errors\nchanged required power of cmd: kick to new power: 50")]
    [InlineData("loading nvconfig_v3.dat\nchanged required power of cmd: kick to new power: 20")]
    [InlineData("loading nvconfig_v3.dat\nLoaded nvconfig_v3.dat 0 errors\nchanged required power of cmd: kick to new power: 20\nerror writing configuration")]
    [InlineData("changed required power of cmd: kick to new power: 20\nchanged required power of cmd: kick to new power: 20")]
    public async Task ReconcileAsync_DoesNotReportSuccessForInvalidChangeResponses(string output)
    {
        SetupGlobalSettings(new { schemaVersion = 1, enabled = true, commands = new { kick = new { minPower = 20 } } });
        SetupServerSettingsNotFound();
        SetupList(CommandList("kick 35"));
        _mockCoD4xRconApi.Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(HttpStatusCode.OK, new ApiResponse<string>(output)));
        var logger = new Mock<ILogger<CoD4xCommandPowerReconciliationService>>();

        await CreateService(logger: logger.Object).ReconcileAsync(_serverId, nameof(GameType.CallOfDuty4x));

        Assert.Contains(logger.Invocations, invocation => invocation.Method.Name == nameof(ILogger.Log) &&
            invocation.Arguments[2]?.ToString()?.Contains("changed=0", StringComparison.Ordinal) == true &&
            invocation.Arguments[2]?.ToString()?.Contains("failed=1", StringComparison.Ordinal) == true);
    }

    private void SetupList(string listing) =>
        _mockCoD4xRconApi.Setup(x => x.AdminListCommands(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<string>(HttpStatusCode.OK, new ApiResponse<string>(listing)));

    private void SetupSuccessfulChanges() =>
        _mockCoD4xRconApi.Setup(x => x.AdminChangeCommandPower(_serverId, It.IsAny<CoD4xAdminChangeCommandPowerRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, CoD4xAdminChangeCommandPowerRequestDto request, CancellationToken _) =>
                new ApiResult<string>(HttpStatusCode.OK, new ApiResponse<string>($"changed required power of cmd: {request.Command} to new power: {request.MinPower}")));

    private void VerifyChange(string command, int power, Times times) =>
        _mockCoD4xRconApi.Verify(x => x.AdminChangeCommandPower(_serverId,
            It.Is<CoD4xAdminChangeCommandPowerRequestDto>(r => r.Command == command && r.MinPower == power),
            It.IsAny<CancellationToken>()), times);

    private void SetupGlobalSettings(object settings)
    {
        var dto = CreateConfigurationDto(Cod4xCommandSettingsConstants.Namespace, JsonConvert.SerializeObject(settings));

        _mockGlobalConfigurationsApi
            .Setup(x => x.GetConfiguration(Cod4xCommandSettingsConstants.Namespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<ConfigurationDto>(
                HttpStatusCode.OK,
                new ApiResponse<ConfigurationDto>(dto)));
    }

    private static string CommandList(string entries)
    {
        var count = entries.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        return $"{entries}\n{count} commands with specified power settings are shown\n0 commands are hidden because the required power level for those commands is set to 100 or 0\nType cmdlist to get a complete list of all commands\n";
    }

    private void SetupServerSettings(object settings)
    {
        var dto = CreateConfigurationDto(Cod4xCommandSettingsConstants.Namespace, JsonConvert.SerializeObject(settings));

        _mockGameServerConfigurationsApi
            .Setup(x => x.GetConfiguration(_serverId, Cod4xCommandSettingsConstants.Namespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<ConfigurationDto>(
                HttpStatusCode.OK,
                new ApiResponse<ConfigurationDto>(dto)));
    }

    private void SetupServerSettingsNotFound()
    {
        _mockGameServerConfigurationsApi
            .Setup(x => x.GetConfiguration(_serverId, Cod4xCommandSettingsConstants.Namespace, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<ConfigurationDto>(
                HttpStatusCode.NotFound,
                new ApiResponse<ConfigurationDto>(new ApiError("NOT_FOUND", "Not found"))));
    }

    private static ConfigurationDto CreateConfigurationDto(string ns, string configuration)
    {
        var dto = new
        {
            Namespace = ns,
            Configuration = configuration,
            LastModifiedUtc = DateTime.UtcNow
        };

        return JsonConvert.DeserializeObject<ConfigurationDto>(JsonConvert.SerializeObject(dto))!;
    }
}
