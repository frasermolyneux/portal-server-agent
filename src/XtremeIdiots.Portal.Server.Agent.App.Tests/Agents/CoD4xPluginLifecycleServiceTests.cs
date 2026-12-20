using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using Azure;
using Azure.Storage.Blobs;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using MX.Api.Abstractions;

using XtremeIdiots.Portal.Integrations.Servers.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Integrations.Servers.Abstractions.Models.V1.Rcon;
using XtremeIdiots.Portal.Integrations.Servers.Api.Client.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Constants.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Configurations;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.GameServers;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Server.Agent.App.Agents;
using XtremeIdiots.Portal.Server.Agent.App.BanFiles;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Cod4xCommands;
using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Cod4xPlugin;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Agents;

[Collection("CoD4xPluginLifecycleServiceTestsCollection")]
public class CoD4xPluginLifecycleServiceTests : IDisposable
{
    private const string PluginArtifactRootEnvironmentVariable = "PORTAL_COD4X_PLUGIN_ARTIFACT_ROOT";
    private static readonly string TrustedArtifactRoot = Path.Combine(Path.GetTempPath(), "portal-cod4x-plugin-artifacts-test");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Mock<IRepositoryApiClient> _mockRepositoryApiClient = new();
    private readonly Mock<IVersionedGameServersApi> _mockVersionedGameServersApi = new();
    private readonly Mock<IGameServersApi> _mockGameServersApi = new();
    private readonly Mock<IVersionedGlobalConfigurationsApi> _mockVersionedGlobalConfigurationsApi = new();
    private readonly Mock<IGlobalConfigurationsApi> _mockGlobalConfigurationsApi = new();
    private readonly Mock<IVersionedGameServerConfigurationsApi> _mockVersionedGameServerConfigurationsApi = new();
    private readonly Mock<IGameServerConfigurationsApi> _mockGameServerConfigurationsApi = new();
    private readonly Mock<IServersApiClient> _mockServersApiClient = new();
    private readonly Mock<IVersionedCoD4xRconApi> _mockVersionedCoD4xRconApi = new();
    private readonly Mock<ICoD4xRconApi> _mockCoD4xRconApi = new();
    private readonly Mock<IRemoteOpsSessionCoordinator> _mockRemoteOpsSessionCoordinator = new();
    private readonly Mock<IRemoteFileClient> _mockRemoteFileClient = new();
    private readonly TestLogger<CoD4xPluginLifecycleService> _logger = new();
    private readonly Guid _serverId = Guid.NewGuid();
    private readonly string? _previousArtifactRoot;
    private readonly Dictionary<string, byte[]> _blobArtifacts = new(StringComparer.Ordinal);
    private Func<BlobClient, CancellationToken, Task<Stream>>? _openArtifactOverride;

    public CoD4xPluginLifecycleServiceTests()
    {
        _previousArtifactRoot = Environment.GetEnvironmentVariable(PluginArtifactRootEnvironmentVariable);
        Environment.SetEnvironmentVariable(PluginArtifactRootEnvironmentVariable, TrustedArtifactRoot);

        _mockRepositoryApiClient.Setup(x => x.GlobalConfigurations)
            .Returns(_mockVersionedGlobalConfigurationsApi.Object);
        _mockVersionedGlobalConfigurationsApi.Setup(x => x.V1)
            .Returns(_mockGlobalConfigurationsApi.Object);
        _mockRepositoryApiClient.Setup(x => x.GameServers).Returns(_mockVersionedGameServersApi.Object);
        _mockVersionedGameServersApi.Setup(x => x.V1).Returns(_mockGameServersApi.Object);
        SetupServerPlatform(GameServerPlatform.Linux);

        _mockRepositoryApiClient.Setup(x => x.GameServerConfigurations)
            .Returns(_mockVersionedGameServerConfigurationsApi.Object);
        _mockVersionedGameServerConfigurationsApi.Setup(x => x.V1)
            .Returns(_mockGameServerConfigurationsApi.Object);

        _mockGlobalConfigurationsApi.Setup(x => x.GetConfiguration(
                Cod4xCommandSettingsConstants.Namespace,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateNotFoundConfigurationResult());

        _mockGameServerConfigurationsApi.Setup(x => x.GetConfiguration(
                _serverId,
                Cod4xCommandSettingsConstants.Namespace,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateNotFoundConfigurationResult());

        _mockServersApiClient.Setup(x => x.CoD4xRcon)
            .Returns(_mockVersionedCoD4xRconApi.Object);
        _mockVersionedCoD4xRconApi.Setup(x => x.V1)
            .Returns(_mockCoD4xRconApi.Object);

        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        _mockCoD4xRconApi.Setup(x => x.UnloadPlugin(
                It.IsAny<Guid>(),
                It.IsAny<CoD4xPluginRequestDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult("unloaded"));

        _mockCoD4xRconApi.Setup(x => x.LoadPlugin(
                It.IsAny<Guid>(),
                It.IsAny<CoD4xPluginRequestDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult("loaded"));

        _mockCoD4xRconApi.Setup(x => x.PluginInfo(
                It.IsAny<Guid>(),
                It.IsAny<CoD4xPluginRequestDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult("portal-cod4x-plugin version 1.2.3"));

        _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult(GuardedRulesHealth("1.2.3")));

        _mockRemoteFileClient.Setup(x => x.UploadAsync(
            It.IsAny<Stream>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockRemoteOpsSessionCoordinator.Setup(x => x.ExecuteAsync(
            It.IsAny<ServerContext>(),
            It.IsAny<Func<IRemoteFileClient, CancellationToken, Task>>(),
            It.IsAny<CancellationToken>()))
            .Returns<ServerContext, Func<IRemoteFileClient, CancellationToken, Task>, CancellationToken>((context, operation, cancellationToken) =>
            operation(_mockRemoteFileClient.Object, cancellationToken));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(PluginArtifactRootEnvironmentVariable, _previousArtifactRoot);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void IsValidAgentName_EnforcesNativeSafetyAndUtf8ByteLimit()
    {
        Assert.True(CoD4xPluginLifecycleService.IsValidAgentName(new string('x', 139)));
        Assert.False(CoD4xPluginLifecycleService.IsValidAgentName(new string('x', 140)));
        Assert.False(CoD4xPluginLifecycleService.IsValidAgentName(new string('\u00e9', 70)));
        Assert.False(CoD4xPluginLifecycleService.IsValidAgentName("bad\"name"));
        Assert.False(CoD4xPluginLifecycleService.IsValidAgentName("bad\nname"));
        Assert.False(CoD4xPluginLifecycleService.IsValidAgentName("bad\ud800name"));
    }

    [Fact]
    public async Task ExecuteAsync_HealthyPlugin_PublishesNameChangesWithoutTouchingMainConfig()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "1.2.3" }
        };
        SetupConfiguration(settings);
        var uploads = new List<(string Path, string Payload)>();
        _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<Stream, string, CancellationToken>((content, path, _) =>
            {
                using var reader = new StreamReader(content, Encoding.UTF8, leaveOpen: true);
                uploads.Add((path, reader.ReadToEnd()));
            })
            .Returns(Task.CompletedTask);
        var service = CreateService();
        var context = CreateContext() with { Hostname = "game.example.com" };

        await service.ExecuteAsync(context, CancellationToken.None);
        await service.ExecuteAsync(context, CancellationToken.None);
        Assert.Single(uploads);

        context = context with { AgentNamePrefix = "  ^2[Changed BOT]^7  " };
        await service.ExecuteAsync(context, CancellationToken.None);
        settings.PluginRootDirectory = "/fs_homepath/plugins";
        SetupConfiguration(settings);
        await service.ExecuteAsync(context, CancellationToken.None);
        await CreateService().ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(4, uploads.Count);
        Assert.Equal("/fs_homepath/portal-cod4x-plugin.agent-name.json", uploads[^1].Path);
        Assert.All(uploads, upload => Assert.EndsWith("portal-cod4x-plugin.agent-name.json", upload.Path));
        using var sidecar = JsonDocument.Parse(uploads[^1].Payload);
        Assert.Equal(2, sidecar.RootElement.EnumerateObject().Count());
        Assert.Equal(_serverId.ToString("D"), sidecar.RootElement.GetProperty("gameServerId").GetString());
        Assert.Equal("^2[Changed BOT]^7", sidecar.RootElement.GetProperty("agentName").GetString());
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NameUploadFailure_RetriesEvenWhenNameReverts()
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "1.2.3" }
        });
        var attempts = 0;
        _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => ++attempts == 2
                ? Task.FromException(new IOException("Interrupted sidecar upload"))
                : Task.CompletedTask);
        var service = CreateService();
        var context = CreateContext();

        await service.ExecuteAsync(context, CancellationToken.None);
        await service.ExecuteAsync(context with { AgentNamePrefix = "^2[Changed]^7" }, CancellationToken.None);
        await service.ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(3, attempts);
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("will be retried", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("username")]
    public async Task ExecuteAsync_TransportDestinationChanges_RepublishesName(string changedField)
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "1.2.3" }
        });
        var service = CreateService();
        var context = CreateContext();
        var changed = changedField switch
        {
            "transport" => context with { FileTransportType = "sftp", FileTransportPort = 21 },
            "host" => context with { FileTransportHostname = "new.example.com" },
            "port" => context with { FileTransportPort = 2121 },
            "username" => context with { FileTransportUsername = "other-user" },
            _ => throw new ArgumentOutOfRangeException(nameof(changedField))
        };

        await service.ExecuteAsync(context, CancellationToken.None);
        await service.ExecuteAsync(changed, CancellationToken.None);
        await service.ExecuteAsync(changed, CancellationToken.None);

        _mockRemoteFileClient.Verify(
            x => x.UploadAsync(It.IsAny<Stream>(), "/portal-cod4x-plugin.agent-name.json", It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Theory]
    [InlineData(Cod4xPluginOperationAction.Install)]
    [InlineData(Cod4xPluginOperationAction.Rollback)]
    [InlineData(Cod4xPluginOperationAction.Unload)]
    public async Task ExecuteAsync_InvalidAgentName_RejectsManagedLoadButAllowsUnload(Cod4xPluginOperationAction action)
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "1.2.3", PreviousKnownGoodVersion = "1.0.0" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "invalid-name",
                Action = action,
                TargetVersion = "1.4.0",
                RequestedBy = "tester"
            }
        });
        UpsertConfigurationDto? finalPayload = null;
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, payload, _) => finalPayload = payload)
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        await CreateService().ExecuteAsync(CreateContext() with { AgentNamePrefix = new string('x', 140) }, CancellationToken.None);

        Assert.NotNull(finalPayload);
        var runtime = DeserializeSettings(finalPayload.Configuration).RuntimeState!;
        if (action == Cod4xPluginOperationAction.Unload)
        {
            Assert.Equal(Cod4xPluginOperationStatus.Succeeded, runtime.LastOperationStatus);
            Assert.Null(runtime.CurrentVersion);
        }
        else
        {
            Assert.Equal(action == Cod4xPluginOperationAction.Rollback
                ? Cod4xPluginOperationStatus.RollbackFailed
                : Cod4xPluginOperationStatus.Failed, runtime.LastOperationStatus);
            Assert.Equal("1.2.3", runtime.CurrentVersion);
            Assert.Contains("agent name is invalid", runtime.LastError, StringComparison.OrdinalIgnoreCase);
        }

        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()),
            action == Cod4xPluginOperationAction.Unload ? Times.Once : Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NameUploadCancellation_DoesNotRecordSuccess()
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "1.2.3" }
        });
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;
        _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                if (++attempts == 1)
                {
                    cancellation.Cancel();
                }
            })
            .Returns(Task.CompletedTask);
        var service = CreateService();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExecuteAsync(CreateContext(), cancellation.Token));
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ExecuteAsync_DriftReload_RequiresFreshNameUploadAndRetriesFailure()
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "1.2.3" }
        });
        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);
        _mockCoD4xRconApi.SetupSequence(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult("Total of 0 loaded plugins."))
            .ReturnsAsync(SuccessResult("Total of 0 loaded plugins."))
            .ReturnsAsync(SuccessResult("portal-cod4x-plugin version 1.2.3"));
        _mockRemoteFileClient.SetupSequence(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Interrupted sidecar upload"))
            .Returns(Task.CompletedTask);

        await service.ExecuteAsync(CreateContext(), CancellationToken.None);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), "/portal-cod4x-plugin.agent-name.json", It.IsAny<CancellationToken>()), Times.Exactly(3));
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(Cod4xPluginOperationAction.Install, false)]
    [InlineData(Cod4xPluginOperationAction.Install, true)]
    [InlineData(Cod4xPluginOperationAction.Rollback, false)]
    [InlineData(Cod4xPluginOperationAction.Rollback, true)]
    public async Task ExecuteAsync_ManagedLoad_RefreshesSidecarOrFailsExplicitly(
        Cod4xPluginOperationAction action, bool uploadFails)
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        try
        {
            SetupConfiguration(new Cod4xPluginSettingsDocument
            {
                Enabled = true,
                RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "1.2.3" }
            });
            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);
            var targetVersion = action == Cod4xPluginOperationAction.Install ? "1.2.3" : "1.0.0";
            SetupConfiguration(new Cod4xPluginSettingsDocument
            {
                Enabled = true,
                RuntimeState = new Cod4xPluginRuntimeState
                {
                    CurrentVersion = action == Cod4xPluginOperationAction.Install ? "1.0.0" : "1.2.3",
                    PreviousKnownGoodVersion = "1.0.0"
                },
                OperationRequest = new Cod4xPluginOperationRequest
                {
                    OperationId = "refresh-name",
                    Action = action,
                    TargetVersion = targetVersion,
                    RequestedBy = "tester",
                    ExtensionData = CreateExtensionData("artifactPath", artifactPath)
                }
            });
            var steps = new List<string>();
            _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<Stream, string, CancellationToken>((content, path, _) =>
                {
                    steps.Add(path);
                    return uploadFails && path.EndsWith("agent-name.json", StringComparison.Ordinal)
                        ? Task.FromException(new IOException("Interrupted sidecar upload"))
                        : Task.CompletedTask;
                });
            _mockCoD4xRconApi.Setup(x => x.LoadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
                .Callback(() => steps.Add("load"))
                .ReturnsAsync(SuccessResult("loaded"));
            _mockCoD4xRconApi.Setup(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult($"portal-cod4x-plugin version {targetVersion}"));
            _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(_serverId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult(GuardedRulesHealth(targetVersion)));
            UpsertConfigurationDto? finalPayload = null;
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, payload, _) => finalPayload = payload)
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.Equal("/portal-cod4x-plugin.config.json", steps[0]);
            Assert.Equal("/portal-cod4x-plugin.agent-name.json", steps[2]);
            _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), "/portal-cod4x-plugin.agent-name.json", It.IsAny<CancellationToken>()), Times.Exactly(2));
            Assert.NotNull(finalPayload);
            if (uploadFails)
            {
                Assert.DoesNotContain("load", steps);
                Assert.Contains("agent name publication failed", DeserializeSettings(finalPayload.Configuration).RuntimeState!.LastError, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.Equal("load", steps[3]);
            }
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_NonCod4xGameType_DoesNothing()
    {
        var service = CreateService();
        var context = CreateContext("CallOfDuty4");

        await service.ExecuteAsync(context, CancellationToken.None);

        _mockGameServerConfigurationsApi.Verify(x => x.GetConfigurations(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NoOperationRequest_WhenNoCurrentVersion_DoesNothing()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState()
        };

        SetupConfiguration(settings);
        var service = CreateService();

        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.PluginInfo(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NoOperationRequest_WhenPluginHealthy_VerifiesWithoutReloadOrPersist()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                // Matches the default PluginInfo mock output "portal-cod4x-plugin version 1.2.3".
                CurrentVersion = "1.2.3"
            }
        };

        SetupConfiguration(settings);
        var service = CreateService();

        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        _mockCoD4xRconApi.Verify(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NoOperationRequest_WhenDisabled_DoesNothing()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = false,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.2.3"
            }
        };

        SetupConfiguration(settings);
        var service = CreateService();

        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        _mockCoD4xRconApi.Verify(x => x.PluginInfo(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NoOperationRequest_WhenPluginNotLoaded_ReloadsAndRecovers()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.2.3",
                LastOperationStatus = Cod4xPluginOperationStatus.Succeeded,
                LastError = "stale error from a previous cycle"
            }
        };

        SetupConfiguration(settings);

        // Drift: first health check reports the plugin is not loaded; after loadplugin it recovers.
        _mockCoD4xRconApi.SetupSequence(x => x.PluginInfo(
                _serverId,
                It.IsAny<CoD4xPluginRequestDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult("Total of 0 loaded plugins."))
            .ReturnsAsync(SuccessResult("portal-cod4x-plugin version 1.2.3"));

        UpsertConfigurationDto? upsertPayload = null;
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => upsertPayload = dto)
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockCoD4xRconApi.Verify(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

        Assert.NotNull(upsertPayload);
        var persisted = DeserializeSettings(upsertPayload!.Configuration);
        Assert.NotNull(persisted.RuntimeState);
        Assert.Equal("1.2.3", persisted.RuntimeState!.CurrentVersion);
        Assert.Null(persisted.RuntimeState.LastError);
        Assert.True(persisted.RuntimeState.ExtensionData is null
            || !persisted.RuntimeState.ExtensionData.ContainsKey("reconcileConsecutiveFailures"));
    }

    [Fact]
    public async Task ExecuteAsync_NoOperationRequest_WhenReloadDoesNotRecover_PersistsBackoffState()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.2.3"
            }
        };

        SetupConfiguration(settings);

        // Plugin never reports the expected version, even after loadplugin.
        _mockCoD4xRconApi.Setup(x => x.PluginInfo(
                _serverId,
                It.IsAny<CoD4xPluginRequestDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult("Total of 0 loaded plugins."));

        UpsertConfigurationDto? upsertPayload = null;
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => upsertPayload = dto)
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);

        Assert.NotNull(upsertPayload);
        var persisted = DeserializeSettings(upsertPayload!.Configuration);
        Assert.NotNull(persisted.RuntimeState);
        Assert.NotNull(persisted.RuntimeState!.LastError);
        Assert.NotNull(persisted.RuntimeState.ExtensionData);
        Assert.True(persisted.RuntimeState.ExtensionData!.TryGetValue("reconcileConsecutiveFailures", out var failures));
        Assert.Equal(1, failures.GetInt32());
        Assert.True(persisted.RuntimeState.ExtensionData.ContainsKey("reconcileNextAttemptUtc"));
    }

    [Fact]
    public async Task ExecuteAsync_NoOperationRequest_WhenBackoffActive_SkipsHealthCheck()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.2.3",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["reconcileConsecutiveFailures"] = ToJsonElement(2),
                    ["reconcileNextAttemptUtc"] = ToJsonElement(DateTimeOffset.UtcNow.AddMinutes(10))
                }
            }
        };

        SetupConfiguration(settings);
        var service = CreateService();

        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        _mockCoD4xRconApi.Verify(x => x.PluginInfo(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NoOperationRequest_WhenRconUnreachable_DoesNotReloadOrPersist()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.2.3"
            }
        };

        SetupConfiguration(settings);

        // Server/RCON unreachable - PluginInfo returns a failed ApiResult (not an exception).
        _mockCoD4xRconApi.Setup(x => x.PluginInfo(
                _serverId,
                It.IsAny<CoD4xPluginRequestDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(FailureResult(HttpStatusCode.BadGateway, "RCON_UNAVAILABLE", "server unreachable"));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        // Unreachable must not be treated as drift: no reload attempt and no backoff persist.
        _mockCoD4xRconApi.Verify(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NoOperationRequest_WhenOperationQueuedConcurrently_SkipsDriftPersist()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.2.3"
            }
        };

        // A newer snapshot that includes an operation request queued (e.g. by portal-web) mid-tick.
        var settingsWithQueuedRequest = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.2.3"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-queued-concurrently",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.3.0"
            }
        };

        // First read (ExecuteAsync) has no request so reconcile runs; the re-read before persist sees the queued request.
        _mockGameServerConfigurationsApi.SetupSequence(x => x.GetConfigurations(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildConfigurationsResult(settings))
            .ReturnsAsync(BuildConfigurationsResult(settingsWithQueuedRequest));

        // Drift so reconcile attempts a reload and would otherwise persist backoff state.
        _mockCoD4xRconApi.Setup(x => x.PluginInfo(
                _serverId,
                It.IsAny<CoD4xPluginRequestDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult("Total of 0 loaded plugins."));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_InvalidOperationRequest_PersistsFailureAndClearsRequest()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "   ",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester"
            }
        };

        SetupConfiguration(settings);

        UpsertConfigurationDto? upsertPayload = null;
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => upsertPayload = dto)
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.NotNull(upsertPayload);
        var persisted = DeserializeSettings(upsertPayload.Configuration);

        Assert.NotNull(persisted.RuntimeState);
        Assert.Equal(Cod4xPluginOperationStatus.Failed, persisted.RuntimeState!.LastOperationStatus);
        Assert.Null(persisted.OperationRequest);
        Assert.Contains("missing operationId", persisted.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_OverLengthOperationId_PersistsSanitizedFailureAndClearsRequest()
    {
        var overLengthOperationId = new string('x', Cod4xPluginSettingsConstants.MaxOperationIdLength + 16);
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = overLengthOperationId,
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester"
            }
        };

        SetupConfiguration(settings);

        UpsertConfigurationDto? upsertPayload = null;
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => upsertPayload = dto)
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.NotNull(upsertPayload);
        var persisted = DeserializeSettings(upsertPayload.Configuration);

        Assert.NotNull(persisted.RuntimeState);
        Assert.Equal(Cod4xPluginOperationStatus.Failed, persisted.RuntimeState!.LastOperationStatus);
        Assert.Equal(Cod4xPluginSettingsConstants.MaxOperationIdLength, persisted.RuntimeState.LastOperationId?.Length);
        Assert.Null(persisted.OperationRequest);
        Assert.Contains("operationId exceeds", persisted.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_SetsSucceededStateAndUpdatesVersions()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var uploadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-1",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["artifactPath"] = ToJsonElement(artifactPath),
                    ["healthReportChannel"] = ToJsonElement("cod4x-lifecycle-health"),
                    ["rollout"] = ToJsonElement(new
                    {
                        rolloutStage = "canary",
                        rolloutApproved = true,
                        canaryHealthy = true
                    })
                }
            }
        };

        try
        {
            SetupConfiguration(settings);

            _mockRemoteFileClient.Setup(x => x.UploadAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, remotePath, _) =>
                {
                    using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    uploadedFiles[remotePath] = reader.ReadToEnd();
                })
                .Returns(Task.CompletedTask);

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService();
            await service.ExecuteAsync(CreateContext() with { AgentNamePrefix = "  ^2[Custom BOT]^7  " }, CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);

            var final = DeserializeSettings(persistedPayloads[^1].Configuration);
            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.Succeeded, final.RuntimeState!.LastOperationStatus);
            Assert.Equal("1.2.3", final.RuntimeState.CurrentVersion);
            Assert.Equal("1.0.0", final.RuntimeState.PreviousKnownGoodVersion);
            Assert.Null(final.OperationRequest);
            Assert.Null(final.RuntimeState.LastError);
            Assert.NotNull(final.RuntimeState.ExtensionData);
            Assert.True(final.RuntimeState.ExtensionData!.TryGetValue("healthReport", out var runtimeReport));
            Assert.Equal("healthy", runtimeReport.GetProperty("HealthStatus").GetString());
            Assert.Equal("canary", runtimeReport.GetProperty("RolloutStage").GetString());

            Assert.NotNull(final.ExtensionData);
            Assert.True(final.ExtensionData!.TryGetValue("healthReportChannel", out var reportChannel));
            Assert.Equal("cod4x-lifecycle-health", reportChannel.GetString());
            Assert.True(final.ExtensionData.TryGetValue("healthReport", out var documentReport));
            Assert.Equal("Succeeded", documentReport.GetProperty("Status").GetString());
            Assert.True(final.ExtensionData.TryGetValue("rollout", out var rollout));
            Assert.Equal("canary", rollout.GetProperty("rolloutStage").GetString());
            Assert.True(rollout.GetProperty("rolloutApproved").GetBoolean());
            Assert.True(rollout.GetProperty("canaryHealthy").GetBoolean());
            Assert.True(final.ExtensionData.TryGetValue("rolloutEvaluation", out var rolloutEvaluation));
            Assert.True(rolloutEvaluation.GetProperty("rolloutGatePassed").GetBoolean());

            _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
            _mockCoD4xRconApi.Verify(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
            _mockCoD4xRconApi.Verify(x => x.PortalPluginHealth(_serverId, It.IsAny<CancellationToken>()), Times.Once);
            _mockRemoteFileClient.Verify(x => x.UploadAsync(
                It.IsAny<Stream>(),
                "/fs_homepath/plugins/portal-cod4x-plugin.so",
                It.IsAny<CancellationToken>()), Times.Once);
            _mockRemoteFileClient.Verify(x => x.UploadAsync(
                It.IsAny<Stream>(),
                "/fs_homepath/portal-cod4x-plugin.config.json",
                It.IsAny<CancellationToken>()), Times.Once);

            Assert.True(uploadedFiles.TryGetValue("/fs_homepath/portal-cod4x-plugin.config.json", out var uploadedRuntimeConfig));
            using var runtimeConfigDocument = JsonDocument.Parse(uploadedRuntimeConfig);
            Assert.Equal("https://portal-api.example.com/ingest", runtimeConfigDocument.RootElement.GetProperty("ingestBaseUrl").GetString());
            Assert.Equal("unit-test-cod4x-plugin-subscription-key", runtimeConfigDocument.RootElement.GetProperty("ingestSubscriptionKey").GetString());
            Assert.Equal("CallOfDuty4x", runtimeConfigDocument.RootElement.GetProperty("gameType").GetString());
            Assert.Equal(_serverId.ToString("D"), runtimeConfigDocument.RootElement.GetProperty("gameServerId").GetString());
            Assert.Equal("^2[Custom BOT]^7", runtimeConfigDocument.RootElement.GetProperty("agentName").GetString());
            Assert.Equal(120, runtimeConfigDocument.RootElement.GetProperty("refreshIntervalSeconds").GetInt32());
            Assert.True(runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthEnabled").GetBoolean());
            Assert.Equal(98, runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthMinPower").GetInt32());
            Assert.Equal(28960, runtimeConfigDocument.RootElement.GetProperty("expectedListenPort").GetInt32());
            Assert.Equal("192.0.2.1", runtimeConfigDocument.RootElement.GetProperty("expectedBindIp").GetString());
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Theory]
    [InlineData(" 74.91.116.93 ", 1, "74.91.116.93", "0.4.0")]
    [InlineData("192.0.2.1", 65535, "192.0.2.1", "1.2.3")]
    [InlineData("74.91.116.93", 28960, "74.91.116.93", "v0.4.1")]
    public async Task ExecuteAsync_InstallRequest_ProjectsExpectedPairFromPortalEndpoint(
        string hostname, int expectedPort, string expectedIp, string version)
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            ExtensionData = new Dictionary<string, JsonElement>
            {
                ["runtimeConfig"] = ToJsonElement(new { expectedBindIp = "198.51.100.1", expectedListenPort = 1234 })
            },
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "0.3.5" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "endpoint-install",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = version,
                ExtensionData = new Dictionary<string, JsonElement> { ["artifactPath"] = ToJsonElement(artifactPath) }
            }
        };
        try
        {
            SetupConfiguration(settings);
            _mockCoD4xRconApi.Setup(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult($"portal-cod4x-plugin version {version}"));
            _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(_serverId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult(GuardedRulesHealth(version, bindIp: expectedIp, port: expectedPort)));
            string? uploadedConfig = null;
            _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, path, _) =>
                {
                    if (path == "/fs_homepath/portal-cod4x-plugin.config.json")
                    {
                        using var reader = new StreamReader(content, Encoding.UTF8, leaveOpen: true);
                        uploadedConfig = reader.ReadToEnd();
                    }
                }).Returns(Task.CompletedTask);
            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            await CreateService().ExecuteAsync(CreateContext() with { Hostname = hostname, QueryPort = expectedPort }, CancellationToken.None);

            Assert.NotNull(uploadedConfig);
            using var document = JsonDocument.Parse(uploadedConfig);
            Assert.Equal(expectedPort, document.RootElement.GetProperty("expectedListenPort").GetInt32());
            Assert.Equal(expectedIp, document.RootElement.GetProperty("expectedBindIp").GetString());
            var persisted = DeserializeSettings(persistedPayloads[^1].Configuration);
            Assert.Equal(Cod4xPluginOperationStatus.Succeeded, persisted.RuntimeState!.LastOperationStatus);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Theory]
    [InlineData("192.0.2.1", 0, Cod4xPluginOperationAction.Install)]
    [InlineData("192.0.2.1", 65536, Cod4xPluginOperationAction.Rollback)]
    [InlineData("game.example.com", 28960, Cod4xPluginOperationAction.Install)]
    [InlineData("0.0.0.0", 28960, Cod4xPluginOperationAction.Rollback)]
    [InlineData("::1", 28960, Cod4xPluginOperationAction.Install)]
    [InlineData("127.0.0.1", 28960, Cod4xPluginOperationAction.Install)]
    [InlineData("224.0.0.1", 28960, Cod4xPluginOperationAction.Install)]
    [InlineData("192.0.2", 28960, Cod4xPluginOperationAction.Install)]
    [InlineData("", 28960, Cod4xPluginOperationAction.Install)]
    public async Task ExecuteAsync_InvalidExpectedEndpoint_FailsBeforeTargetModification(
        string hostname, int queryPort, Cod4xPluginOperationAction action)
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "1.0.0", PreviousKnownGoodVersion = "0.4.0" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "invalid-endpoint",
                Action = action,
                TargetVersion = "1.2.3"
            }
        };
        SetupConfiguration(settings);
        var persistedPayloads = new List<UpsertConfigurationDto>();
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        await CreateService().ExecuteAsync(CreateContext() with { Hostname = hostname, QueryPort = queryPort }, CancellationToken.None);

        var persisted = DeserializeSettings(persistedPayloads[^1].Configuration);
        Assert.Equal(action == Cod4xPluginOperationAction.Rollback
            ? Cod4xPluginOperationStatus.RollbackFailed
            : Cod4xPluginOperationStatus.Failed, persisted.RuntimeState!.LastOperationStatus);
        Assert.Contains("expected", persisted.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(Cod4xPluginOperationAction.Install)]
    [InlineData(Cod4xPluginOperationAction.Rollback)]
    public async Task ExecuteAsync_LegacyVersion_AllowsDnsEndpointAndReportsUnguarded(Cod4xPluginOperationAction action)
    {
        const string version = "0.3.5";
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "1.2.3", PreviousKnownGoodVersion = version },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "legacy-endpoint",
                Action = action,
                TargetVersion = version,
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };
        try
        {
            SetupConfiguration(settings);
            _mockCoD4xRconApi.Setup(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult($"portal-cod4x-plugin version {version}"));
            _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(_serverId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult(RulesHealth(version)));
            string? uploadedConfig = null;
            _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, path, _) =>
                {
                    if (path == "/fs_homepath/portal-cod4x-plugin.config.json")
                    {
                        using var reader = new StreamReader(content, Encoding.UTF8, leaveOpen: true);
                        uploadedConfig = reader.ReadToEnd();
                    }
                }).Returns(Task.CompletedTask);
            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            await CreateService().ExecuteAsync(CreateContext() with { Hostname = "game.example.com" }, CancellationToken.None);

            var persisted = DeserializeSettings(persistedPayloads[^1].Configuration);
            Assert.Equal(action == Cod4xPluginOperationAction.Rollback
                ? Cod4xPluginOperationStatus.RollbackSucceeded
                : Cod4xPluginOperationStatus.Succeeded, persisted.RuntimeState!.LastOperationStatus);
            Assert.NotNull(uploadedConfig);
            using var document = JsonDocument.Parse(uploadedConfig);
            Assert.False(document.RootElement.TryGetProperty("expectedListenPort", out _));
            Assert.False(document.RootElement.TryGetProperty("expectedBindIp", out _));
            Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Warning &&
                entry.Message.Contains("unguarded", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Theory]
    [InlineData("0.4.0")]
    [InlineData("v0.4.0-preview")]
    [InlineData("unknown")]
    public async Task ExecuteAsync_GuardedOrUnknownVersion_RejectsDnsBeforeUnload(string version)
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "0.3.5" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "guarded-endpoint",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = version
            }
        };
        SetupConfiguration(settings);
        var persistedPayloads = new List<UpsertConfigurationDto>();
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        await CreateService().ExecuteAsync(CreateContext() with { Hostname = "game.example.com" }, CancellationToken.None);

        var persisted = DeserializeSettings(persistedPayloads[^1].Configuration);
        Assert.Equal(Cod4xPluginOperationStatus.Failed, persisted.RuntimeState!.LastOperationStatus);
        Assert.Contains("expectedBindIp", persisted.RuntimeState.LastError);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_AlreadyOnTargetAndHealthy_DoesNotRedeploy()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.2.3"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-noop-1",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester"
            }
        };

        SetupConfiguration(settings);

        var persistedPayloads = new List<UpsertConfigurationDto>();
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.True(persistedPayloads.Count >= 2);

        var final = DeserializeSettings(persistedPayloads[^1].Configuration);
        Assert.NotNull(final.RuntimeState);
        Assert.Equal(Cod4xPluginOperationStatus.Succeeded, final.RuntimeState!.LastOperationStatus);
        Assert.Equal("1.2.3", final.RuntimeState.CurrentVersion);
        Assert.Null(final.RuntimeState.LastError);
        Assert.Null(final.OperationRequest);

        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), "/portal-cod4x-plugin.agent-name.json", It.IsAny<CancellationToken>()), Times.Once);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockCoD4xRconApi.Verify(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_RolloutGateDenied_SetsFailedStateWithoutDeploy()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-rollout-denied",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["artifactPath"] = ToJsonElement(artifactPath),
                    ["rolloutApproved"] = ToJsonElement(false),
                    ["rolloutStage"] = ToJsonElement("ring-1")
                }
            }
        };

        try
        {
            SetupConfiguration(settings);

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);
            var final = DeserializeSettings(persistedPayloads[^1].Configuration);

            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Contains("not approved", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);
            Assert.Null(final.OperationRequest);

            _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_MalformedRolloutApproval_FailsClosedWithoutDeploy()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-rollout-malformed-approval",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["artifactPath"] = ToJsonElement(artifactPath),
                    ["rolloutApproved"] = ToJsonElement("not-a-bool"),
                    ["rolloutStage"] = ToJsonElement("ring-2")
                }
            }
        };

        try
        {
            SetupConfiguration(settings);

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);
            var final = DeserializeSettings(persistedPayloads[^1].Configuration);

            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Contains("approval gate value is invalid", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);
            Assert.Null(final.OperationRequest);

            _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_MalformedRolloutSoakUntil_FailsClosedWithoutDeploy()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-rollout-malformed-soak",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["artifactPath"] = ToJsonElement(artifactPath),
                    ["rollout"] = ToJsonElement(new
                    {
                        rolloutStage = "ring-3",
                        rolloutApproved = true,
                        canaryHealthy = true,
                        rolloutSoakUntilUtc = "tomorrow"
                    })
                }
            }
        };

        try
        {
            SetupConfiguration(settings);

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);
            var final = DeserializeSettings(persistedPayloads[^1].Configuration);

            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Contains("soak-until value is invalid", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);
            Assert.Null(final.OperationRequest);

            _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_MissingArtifactPath_SetsFailedState()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-missing-artifact",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester"
            }
        };

        SetupConfiguration(settings);

        var persistedPayloads = new List<UpsertConfigurationDto>();
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.True(persistedPayloads.Count >= 2);
        var final = DeserializeSettings(persistedPayloads[^1].Configuration);

        Assert.NotNull(final.RuntimeState);
        Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
        Assert.Contains("missing artifactPath", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_MissingRuntimeConfigSecret_SetsFailedState()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var previousRuntimeSecret = Environment.GetEnvironmentVariable("COD4X_PLUGIN_INGEST_SUBSCRIPTION_KEY");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-missing-runtime-secret",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            Environment.SetEnvironmentVariable("COD4X_PLUGIN_INGEST_SUBSCRIPTION_KEY", null);
            SetupConfiguration(settings);

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["CoD4xPlugin:IngestSubscriptionKey"] = null
            });

            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);
            var final = DeserializeSettings(persistedPayloads[^1].Configuration);

            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Null(final.OperationRequest);
            Assert.Contains("missing ingestSubscriptionKey", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

            _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COD4X_PLUGIN_INGEST_SUBSCRIPTION_KEY", previousRuntimeSecret);
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_RuntimeConfigRequestOverridesConfiguration_SanitizesSecret()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var uploadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-runtime-config-override",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["artifactPath"] = ToJsonElement(artifactPath),
                    ["runtimeConfig"] = ToJsonElement(new
                    {
                        ingestBaseUrl = "https://override.example.com/ingest/",
                        ingestSubscriptionKey = "request-extension-secret-should-be-ignored",
                        refreshIntervalSeconds = 45,
                        portalPluginHealthEnabled = false,
                        portalPluginHealthMinPower = 72
                    })
                }
            }
        };

        try
        {
            SetupConfiguration(settings);

            _mockRemoteFileClient.Setup(x => x.UploadAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, remotePath, _) =>
                {
                    using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    uploadedFiles[remotePath] = reader.ReadToEnd();
                })
                .Returns(Task.CompletedTask);

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(uploadedFiles.TryGetValue("/fs_homepath/portal-cod4x-plugin.config.json", out var uploadedRuntimeConfig));
            using var runtimeConfigDocument = JsonDocument.Parse(uploadedRuntimeConfig);
            Assert.Equal("https://override.example.com/ingest", runtimeConfigDocument.RootElement.GetProperty("ingestBaseUrl").GetString());
            Assert.Equal("unit-test-cod4x-plugin-subscription-key", runtimeConfigDocument.RootElement.GetProperty("ingestSubscriptionKey").GetString());
            Assert.Equal("CallOfDuty4x", runtimeConfigDocument.RootElement.GetProperty("gameType").GetString());
            Assert.Equal(45, runtimeConfigDocument.RootElement.GetProperty("refreshIntervalSeconds").GetInt32());
            Assert.False(runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthEnabled").GetBoolean());
            Assert.Equal(72, runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthMinPower").GetInt32());

            Assert.True(persistedPayloads.Count >= 1);
            Assert.DoesNotContain("request-extension-secret-should-be-ignored", persistedPayloads[0].Configuration, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_RuntimeConfigFallsBackToEnvironmentVariables()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var uploadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var previousIngestBaseUrl = Environment.GetEnvironmentVariable("COD4X_PLUGIN_INGEST_BASE_URL");
        var previousIngestSubscriptionKey = Environment.GetEnvironmentVariable("COD4X_PLUGIN_INGEST_SUBSCRIPTION_KEY");
        var previousRefreshInterval = Environment.GetEnvironmentVariable("COD4X_PLUGIN_REFRESH_INTERVAL_SECONDS");

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-runtime-config-env-fallback",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            Environment.SetEnvironmentVariable("COD4X_PLUGIN_INGEST_BASE_URL", "https://env.example.com/ingest/");
            Environment.SetEnvironmentVariable("COD4X_PLUGIN_INGEST_SUBSCRIPTION_KEY", "env-fallback-cod4x-plugin-subscription-key");
            Environment.SetEnvironmentVariable("COD4X_PLUGIN_REFRESH_INTERVAL_SECONDS", "300");

            SetupConfiguration(settings);

            _mockRemoteFileClient.Setup(x => x.UploadAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, remotePath, _) =>
                {
                    using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    uploadedFiles[remotePath] = reader.ReadToEnd();
                })
                .Returns(Task.CompletedTask);

            var service = CreateService(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["CoD4xPlugin:IngestBaseUrl"] = null,
                ["CoD4xPlugin:IngestSubscriptionKey"] = null,
                ["CoD4xPlugin:RefreshIntervalSeconds"] = null
            });

            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(uploadedFiles.TryGetValue("/fs_homepath/portal-cod4x-plugin.config.json", out var uploadedRuntimeConfig));
            using var runtimeConfigDocument = JsonDocument.Parse(uploadedRuntimeConfig);
            Assert.Equal("https://env.example.com/ingest", runtimeConfigDocument.RootElement.GetProperty("ingestBaseUrl").GetString());
            Assert.Equal("env-fallback-cod4x-plugin-subscription-key", runtimeConfigDocument.RootElement.GetProperty("ingestSubscriptionKey").GetString());
            Assert.Equal("CallOfDuty4x", runtimeConfigDocument.RootElement.GetProperty("gameType").GetString());
            Assert.Equal(300, runtimeConfigDocument.RootElement.GetProperty("refreshIntervalSeconds").GetInt32());
            Assert.True(runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthEnabled").GetBoolean());
            Assert.Equal(98, runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthMinPower").GetInt32());
        }
        finally
        {
            Environment.SetEnvironmentVariable("COD4X_PLUGIN_INGEST_BASE_URL", previousIngestBaseUrl);
            Environment.SetEnvironmentVariable("COD4X_PLUGIN_INGEST_SUBSCRIPTION_KEY", previousIngestSubscriptionKey);
            Environment.SetEnvironmentVariable("COD4X_PLUGIN_REFRESH_INTERVAL_SECONDS", previousRefreshInterval);
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_RuntimeConfigProjectsPortalPluginHealthControlsFromCod4xCommands()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var uploadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-runtime-config-projected-command-controls",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);
            SetupGlobalCod4xCommandSettings(new
            {
                schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
                enabled = true,
                commands = new
                {
                    portalpluginhealth = new
                    {
                        enabled = false,
                        minPower = 91
                    }
                }
            });

            SetupServerCod4xCommandSettings(new
            {
                schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
                enabled = true,
                commands = new
                {
                    portalpluginhealth = new
                    {
                        enabled = true,
                        minPower = 74
                    }
                }
            });

            _mockRemoteFileClient.Setup(x => x.UploadAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, remotePath, _) =>
                {
                    using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    uploadedFiles[remotePath] = reader.ReadToEnd();
                })
                .Returns(Task.CompletedTask);

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(uploadedFiles.TryGetValue("/fs_homepath/portal-cod4x-plugin.config.json", out var uploadedRuntimeConfig));
            using var runtimeConfigDocument = JsonDocument.Parse(uploadedRuntimeConfig);
            Assert.True(runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthEnabled").GetBoolean());
            Assert.Equal(74, runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthMinPower").GetInt32());
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_Cod4xCommandsFetchFailure_UsesPersistedPortalPluginHealthControls()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var uploadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-runtime-config-cod4xcommands-fetch-failure-persisted-fallback",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["artifactPath"] = ToJsonElement(artifactPath),
                    ["portalPluginHealthEnabled"] = ToJsonElement(false),
                    ["portalPluginHealthMinPower"] = ToJsonElement(63)
                }
            }
        };

        try
        {
            SetupConfiguration(settings);

            _mockGlobalConfigurationsApi.Setup(x => x.GetConfiguration(
                    Cod4xCommandSettingsConstants.Namespace,
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("global cod4xCommands unavailable"));

            _mockGameServerConfigurationsApi.Setup(x => x.GetConfiguration(
                    _serverId,
                    Cod4xCommandSettingsConstants.Namespace,
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("server cod4xCommands unavailable"));

            _mockRemoteFileClient.Setup(x => x.UploadAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, remotePath, _) =>
                {
                    using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    uploadedFiles[remotePath] = reader.ReadToEnd();
                })
                .Returns(Task.CompletedTask);

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(uploadedFiles.TryGetValue("/fs_homepath/portal-cod4x-plugin.config.json", out var uploadedRuntimeConfig));
            using var runtimeConfigDocument = JsonDocument.Parse(uploadedRuntimeConfig);
            Assert.False(runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthEnabled").GetBoolean());
            Assert.Equal(63, runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthMinPower").GetInt32());
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_Cod4xCommandsFetchFailure_WithoutPersistedControls_FailsClosed()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var uploadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-runtime-config-cod4xcommands-fetch-failure-default-fail-closed",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            _mockGlobalConfigurationsApi.Setup(x => x.GetConfiguration(
                    Cod4xCommandSettingsConstants.Namespace,
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("global cod4xCommands unavailable"));

            _mockGameServerConfigurationsApi.Setup(x => x.GetConfiguration(
                    _serverId,
                    Cod4xCommandSettingsConstants.Namespace,
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("server cod4xCommands unavailable"));

            _mockRemoteFileClient.Setup(x => x.UploadAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, remotePath, _) =>
                {
                    using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    uploadedFiles[remotePath] = reader.ReadToEnd();
                })
                .Returns(Task.CompletedTask);

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(uploadedFiles.TryGetValue("/fs_homepath/portal-cod4x-plugin.config.json", out var uploadedRuntimeConfig));
            using var runtimeConfigDocument = JsonDocument.Parse(uploadedRuntimeConfig);
            Assert.False(runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthEnabled").GetBoolean());
            Assert.Equal(98, runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthMinPower").GetInt32());
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_GlobalCod4xCommandsFetchFailure_WithServerNotConfigured_FailsClosed()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var uploadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-runtime-config-global-cod4xcommands-fetch-failure-server-not-configured",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            _mockGlobalConfigurationsApi.Setup(x => x.GetConfiguration(
                    Cod4xCommandSettingsConstants.Namespace,
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("global cod4xCommands unavailable"));

            _mockRemoteFileClient.Setup(x => x.UploadAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, remotePath, _) =>
                {
                    using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    uploadedFiles[remotePath] = reader.ReadToEnd();
                })
                .Returns(Task.CompletedTask);

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(uploadedFiles.TryGetValue("/fs_homepath/portal-cod4x-plugin.config.json", out var uploadedRuntimeConfig));
            using var runtimeConfigDocument = JsonDocument.Parse(uploadedRuntimeConfig);
            Assert.False(runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthEnabled").GetBoolean());
            Assert.Equal(98, runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthMinPower").GetInt32());
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_GlobalCod4xCommandsConfigured_ServerFetchFailure_FailsClosed()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var uploadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-runtime-config-global-cod4xcommands-configured-server-fetch-failure",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            SetupGlobalCod4xCommandSettings(new
            {
                schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
                enabled = true,
                commands = new
                {
                    portalpluginhealth = new
                    {
                        enabled = true,
                        minPower = 91
                    }
                }
            });

            _mockGameServerConfigurationsApi.Setup(x => x.GetConfiguration(
                    _serverId,
                    Cod4xCommandSettingsConstants.Namespace,
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("server cod4xCommands unavailable"));

            _mockRemoteFileClient.Setup(x => x.UploadAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, remotePath, _) =>
                {
                    using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    uploadedFiles[remotePath] = reader.ReadToEnd();
                })
                .Returns(Task.CompletedTask);

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(uploadedFiles.TryGetValue("/fs_homepath/portal-cod4x-plugin.config.json", out var uploadedRuntimeConfig));
            using var runtimeConfigDocument = JsonDocument.Parse(uploadedRuntimeConfig);
            Assert.False(runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthEnabled").GetBoolean());
            Assert.Equal(98, runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthMinPower").GetInt32());
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_ServerCod4xCommandsConfigured_GlobalFetchFailure_FailsClosed()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var uploadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-runtime-config-server-cod4xcommands-configured-global-fetch-failure",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            _mockGlobalConfigurationsApi.Setup(x => x.GetConfiguration(
                    Cod4xCommandSettingsConstants.Namespace,
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("global cod4xCommands unavailable"));

            SetupServerCod4xCommandSettings(new
            {
                schemaVersion = Cod4xCommandSettingsConstants.SchemaVersion,
                enabled = true,
                commands = new
                {
                    portalpluginhealth = new
                    {
                        enabled = true,
                        minPower = 74
                    }
                }
            });

            _mockRemoteFileClient.Setup(x => x.UploadAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, remotePath, _) =>
                {
                    using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    uploadedFiles[remotePath] = reader.ReadToEnd();
                })
                .Returns(Task.CompletedTask);

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(uploadedFiles.TryGetValue("/fs_homepath/portal-cod4x-plugin.config.json", out var uploadedRuntimeConfig));
            using var runtimeConfigDocument = JsonDocument.Parse(uploadedRuntimeConfig);
            Assert.False(runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthEnabled").GetBoolean());
            Assert.Equal(98, runtimeConfigDocument.RootElement.GetProperty("portalPluginHealthMinPower").GetInt32());
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_EmptyContextGameType_UsesFallbackGameType()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var uploadedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-empty-context-game-type",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            _mockRemoteFileClient.Setup(x => x.UploadAsync(
                    It.IsAny<Stream>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, remotePath, _) =>
                {
                    using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    uploadedFiles[remotePath] = reader.ReadToEnd();
                })
                .Returns(Task.CompletedTask);

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(string.Empty), CancellationToken.None);

            Assert.True(uploadedFiles.TryGetValue("/fs_homepath/portal-cod4x-plugin.config.json", out var uploadedRuntimeConfig));
            using var runtimeConfigDocument = JsonDocument.Parse(uploadedRuntimeConfig);
            Assert.Equal("CallOfDuty4x", runtimeConfigDocument.RootElement.GetProperty("gameType").GetString());
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_EmptyContextGameTypeWithInvalidConfiguredGameType_SetsFailedState()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-empty-context-invalid-game-type",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["CoD4xPlugin:GameType"] = "CallOfDuty4"
            });

            await service.ExecuteAsync(CreateContext(string.Empty), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);
            var final = DeserializeSettings(persistedPayloads[^1].Configuration);

            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Contains("gameType is invalid", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

            _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_RuntimeConfigNonObject_IsRemovedBeforePersistence()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-runtime-config-non-object",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["artifactPath"] = ToJsonElement(artifactPath),
                    ["ingestSubscriptionKey"] = ToJsonElement("top-level-secret-should-be-removed"),
                    ["runtimeConfig"] = ToJsonElement("runtime-config-string-should-be-removed")
                }
            }
        };

        try
        {
            SetupConfiguration(settings);

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 1);
            var initial = DeserializeSettings(persistedPayloads[0].Configuration);
            Assert.NotNull(initial.OperationRequest);
            Assert.NotNull(initial.OperationRequest!.ExtensionData);
            Assert.DoesNotContain(initial.OperationRequest.ExtensionData!.Keys, static key =>
                string.Equals(key, "ingestSubscriptionKey", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(initial.OperationRequest.ExtensionData.Keys, static key =>
                string.Equals(key, "runtimeConfig", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_InvalidIngestBaseUrl_SetsFailedState()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-invalid-ingest-base-url",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["CoD4xPlugin:IngestBaseUrl"] = "http://insecure.example.com/ingest"
            });

            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);
            var final = DeserializeSettings(persistedPayloads[^1].Configuration);

            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Contains("ingestBaseUrl is invalid", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

            _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_ArtifactPathFileDoesNotExist_SetsFailedState()
    {
        Directory.CreateDirectory(TrustedArtifactRoot);
        var missingArtifactPath = Path.Combine(TrustedArtifactRoot, $"portal-cod4x-plugin-missing-{Guid.NewGuid():N}.so");

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-missing-artifact-file",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", missingArtifactPath)
            }
        };

        SetupConfiguration(settings);

        var persistedPayloads = new List<UpsertConfigurationDto>();
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.True(persistedPayloads.Count >= 2);
        var final = DeserializeSettings(persistedPayloads[^1].Configuration);

        Assert.NotNull(final.RuntimeState);
        Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
        Assert.Contains("artifactStorageAccountName", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ExistingLocalArtifactWithoutBlobMetadataIsRejected()
    {
        var path = CreateTemporaryArtifact(".so");
        try
        {
            SetupConfiguration(CreateArtifactRequest(path), addArtifactMetadata: false);

            await CreateService().ExecuteAsync(CreateContext());

            var persisted = GetPersistedSettings();
            Assert.Equal(Cod4xPluginOperationStatus.Failed, persisted.RuntimeState?.LastOperationStatus);
            Assert.Contains("artifactStorageAccountName", persisted.RuntimeState?.LastError);
            _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            TryDeleteFile(path);
        }
    }

    [Fact]
    public async Task ExecuteAsync_UsesBlobBytesWhenLocalArtifactIsReplaced()
    {
        var root = Path.Combine(TrustedArtifactRoot, $"case-{Guid.NewGuid():N}");
        var path = GetManagedArtifactPath("1.2.3", root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "untrusted-local");
        Environment.SetEnvironmentVariable(PluginArtifactRootEnvironmentVariable, root);
        try
        {
            var settings = CreateArtifactRequest(path);
            settings.OperationRequest!.ExtensionData!["artifactStorageAccountName"] = ToJsonElement("testartifacts");
            settings.OperationRequest.ExtensionData["artifactContainerName"] = ToJsonElement("plugin-artifacts");
            SetupConfiguration(settings, addArtifactMetadata: false);
            var blobPath = Path.GetRelativePath(root, path).Replace('\\', '/');
            _blobArtifacts[blobPath] = Encoding.UTF8.GetBytes("trusted-blob");
            string? uploaded = null;
            _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (Stream stream, string remotePath, CancellationToken token) =>
                {
                    if (remotePath.EndsWith(".so", StringComparison.Ordinal))
                    {
                        File.WriteAllText(path, "replacement");
                        using var reader = new StreamReader(stream, leaveOpen: true);
                        uploaded = await reader.ReadToEndAsync(token);
                    }
                });

            await CreateService().ExecuteAsync(CreateContext());

            Assert.Equal("trusted-blob", uploaded);
            Assert.Equal(Cod4xPluginOperationStatus.Succeeded, GetPersistedSettings().RuntimeState?.LastOperationStatus);
        }
        finally
        {
            Environment.SetEnvironmentVariable(PluginArtifactRootEnvironmentVariable, TrustedArtifactRoot);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_DoesNotFollowArtifactSymlinks(bool directoryLink)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(TrustedArtifactRoot, $"case-{Guid.NewGuid():N}");
        var artifactPath = GetManagedArtifactPath("1.2.3", root);
        var artifactDirectory = Path.GetDirectoryName(artifactPath)!;
        var link = directoryLink ? artifactDirectory : artifactPath;
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Environment.SetEnvironmentVariable(PluginArtifactRootEnvironmentVariable, root);
        var outsideDirectory = Path.Combine(Path.GetTempPath(), $"portal-artifact-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDirectory);
        var outsideFile = Path.Combine(outsideDirectory, "portal-cod4x-plugin.so");
        File.WriteAllText(outsideFile, "outside");
        try
        {
            if (directoryLink)
            {
                Directory.CreateSymbolicLink(link, outsideDirectory);
            }
            else
            {
                File.CreateSymbolicLink(link, outsideFile);
            }

            var settings = CreateArtifactRequest(artifactPath);
            settings.OperationRequest!.ExtensionData!["artifactStorageAccountName"] = ToJsonElement("testartifacts");
            settings.OperationRequest.ExtensionData["artifactContainerName"] = ToJsonElement("plugin-artifacts");
            var blobPath = Path.GetRelativePath(root, artifactPath).Replace('\\', '/');
            _blobArtifacts[blobPath] = Encoding.UTF8.GetBytes("trusted-blob");
            SetupConfiguration(settings, addArtifactMetadata: false);
            string? uploaded = null;
            _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (Stream stream, string remotePath, CancellationToken token) =>
                {
                    if (remotePath.EndsWith(".so", StringComparison.Ordinal))
                    {
                        using var reader = new StreamReader(stream, leaveOpen: true);
                        uploaded = await reader.ReadToEndAsync(token);
                    }
                });

            await CreateService().ExecuteAsync(CreateContext());

            Assert.Equal("trusted-blob", uploaded);
            Assert.Equal("outside", File.ReadAllText(outsideFile));
        }
        finally
        {
            if (directoryLink)
            {
                Directory.Delete(link);
            }
            else
            {
                File.Delete(link);
            }
            File.Delete(outsideFile);
            Directory.Delete(outsideDirectory);
            Environment.SetEnvironmentVariable(PluginArtifactRootEnvironmentVariable, TrustedArtifactRoot);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_FailedDownloadDisposesPartialArtifactBeforeRetry(bool httpFailure)
    {
        var path = GetManagedArtifactPath("1.2.3");
        var settings = CreateArtifactRequest(path);
        settings.OperationRequest!.ExtensionData!["artifactStorageAccountName"] = ToJsonElement("testartifacts");
        settings.OperationRequest.ExtensionData["artifactContainerName"] = ToJsonElement("plugin-artifacts");
        SetupConfiguration(settings, addArtifactMetadata: false);
        var partialStream = new InterruptingArtifactStream(httpFailure: httpFailure);
        _openArtifactOverride = (_, _) => Task.FromResult<Stream>(partialStream);

        await CreateService().ExecuteAsync(CreateContext());

        Assert.False(partialStream.CanRead);
        Assert.False(File.Exists(path));
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        _openArtifactOverride = null;
        _blobArtifacts[Path.GetRelativePath(TrustedArtifactRoot, path).Replace('\\', '/')] = Encoding.UTF8.GetBytes("complete");
        string? uploaded = null;
        _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (Stream stream, string remotePath, CancellationToken token) =>
            {
                if (remotePath.EndsWith(".so", StringComparison.Ordinal))
                {
                    using var reader = new StreamReader(stream, leaveOpen: true);
                    uploaded = await reader.ReadToEndAsync(token);
                }
            });

        await CreateService().ExecuteAsync(CreateContext());

        Assert.Equal("complete", uploaded);
        Assert.Equal(Cod4xPluginOperationStatus.Succeeded, GetPersistedSettings().RuntimeState?.LastOperationStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_EnforcesArtifactSizeLimit(bool oversized)
    {
        var path = GetManagedArtifactPath("1.2.3");
        var settings = CreateArtifactRequest(path);
        settings.OperationRequest!.ExtensionData!["artifactStorageAccountName"] = ToJsonElement("testartifacts");
        settings.OperationRequest.ExtensionData["artifactContainerName"] = ToJsonElement("plugin-artifacts");
        SetupConfiguration(settings, addArtifactMetadata: false);
        var source = new TrackingArtifactStream(new byte[CoD4xPluginLifecycleService.MaxPluginArtifactBytes + (oversized ? 1024 : 0)]);
        _openArtifactOverride = (_, _) => Task.FromResult<Stream>(source);
        _mockCoD4xRconApi.Setup(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
            .Callback(() => Assert.False(source.CanRead))
            .ReturnsAsync(SuccessResult("unloaded"));
        long? uploadedLength = null;
        _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Stream stream, string remotePath, CancellationToken _) =>
            {
                if (remotePath.EndsWith(".so", StringComparison.Ordinal))
                {
                    uploadedLength = stream.Length;
                    Assert.True(Assert.IsType<MemoryStream>(stream).Capacity <= CoD4xPluginLifecycleService.MaxPluginArtifactBytes);
                }
                return Task.CompletedTask;
            });

        await CreateService().ExecuteAsync(CreateContext());

        Assert.False(source.CanRead);
        Assert.Equal(CoD4xPluginLifecycleService.MaxPluginArtifactBytes + (oversized ? 1 : 0), source.BytesRead);
        if (oversized)
        {
            Assert.Null(uploadedLength);
            Assert.Contains("exceeds", GetPersistedSettings().RuntimeState?.LastError);
            _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        else
        {
            Assert.Equal(CoD4xPluginLifecycleService.MaxPluginArtifactBytes, uploadedLength);
            Assert.Equal(Cod4xPluginOperationStatus.Succeeded, GetPersistedSettings().RuntimeState?.LastOperationStatus);
        }
    }

    [Fact]
    public async Task ExecuteAsync_CancelledDownloadDisposesSourceWithoutUnloading()
    {
        var path = GetManagedArtifactPath("1.2.3");
        var settings = CreateArtifactRequest(path);
        settings.OperationRequest!.ExtensionData!["artifactStorageAccountName"] = ToJsonElement("testartifacts");
        settings.OperationRequest.ExtensionData["artifactContainerName"] = ToJsonElement("plugin-artifacts");
        SetupConfiguration(settings, addArtifactMetadata: false);
        using var cancellation = new CancellationTokenSource();
        var source = new InterruptingArtifactStream(cancellation);
        _openArtifactOverride = (_, _) => Task.FromResult<Stream>(source);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService().ExecuteAsync(CreateContext(), cancellation.Token));

        Assert.False(source.CanRead);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(Cod4xPluginOperationAction.Install, "version")]
    [InlineData(Cod4xPluginOperationAction.Rollback, "version")]
    [InlineData(Cod4xPluginOperationAction.Rollback, "platform")]
    [InlineData(Cod4xPluginOperationAction.Rollback, "unknown")]
    [InlineData(Cod4xPluginOperationAction.Rollback, "unavailable")]
    public async Task ExecuteAsync_RejectsArtifactThatDoesNotMatchCurrentTarget(Cod4xPluginOperationAction action, string problem)
    {
        var path = GetManagedArtifactPath(problem == "version" ? "9.9.9" : "1.2.3");
        var settings = CreateArtifactRequest(path);
        settings.OperationRequest!.Action = action;
        settings.RuntimeState = new Cod4xPluginRuntimeState { PreviousKnownGoodVersion = "1.2.3" };
        settings.OperationRequest.ExtensionData!["artifactStorageAccountName"] = ToJsonElement("testartifacts");
        settings.OperationRequest.ExtensionData["artifactContainerName"] = ToJsonElement("plugin-artifacts");
        SetupConfiguration(settings, addArtifactMetadata: false);
        if (problem == "platform")
        {
            SetupServerPlatform(GameServerPlatform.Windows);
        }
        else if (problem == "unknown")
        {
            SetupServerPlatform(GameServerPlatform.Unknown);
        }
        else if (problem == "unavailable")
        {
            _mockGameServersApi.Setup(x => x.GetGameServer(_serverId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ApiResult<GameServerDto>(HttpStatusCode.ServiceUnavailable));
        }

        await CreateService().ExecuteAsync(CreateContext());

        var persisted = GetPersistedSettings();
        Assert.Equal(action == Cod4xPluginOperationAction.Rollback ? Cod4xPluginOperationStatus.RollbackFailed : Cod4xPluginOperationStatus.Failed,
            persisted.RuntimeState?.LastOperationStatus);
        Assert.Contains(problem == "version" ? "target version" : "platform", persisted.RuntimeState?.LastError, StringComparison.OrdinalIgnoreCase);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_DeploysMatchingWindowsArtifact()
    {
        var blobPath = "releases/1.2.3/windows/x86/portal-cod4x-plugin.dll";
        var path = Path.Combine(TrustedArtifactRoot, blobPath.Replace('/', Path.DirectorySeparatorChar));
        var settings = CreateArtifactRequest(path);
        settings.OperationRequest!.ExtensionData!["artifactStorageAccountName"] = ToJsonElement("testartifacts");
        settings.OperationRequest.ExtensionData["artifactContainerName"] = ToJsonElement("plugin-artifacts");
        SetupConfiguration(settings, addArtifactMetadata: false);
        SetupServerPlatform(GameServerPlatform.Windows);
        _blobArtifacts[blobPath] = Encoding.UTF8.GetBytes("windows-blob");

        await CreateService().ExecuteAsync(CreateContext());

        Assert.Equal(Cod4xPluginOperationStatus.Succeeded, GetPersistedSettings().RuntimeState?.LastOperationStatus);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.Is<string>(path => path.EndsWith(".dll", StringComparison.Ordinal)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_InvalidArtifactStorageAccountMetadata_SetsFailedState()
    {
        Directory.CreateDirectory(TrustedArtifactRoot);
        var missingArtifactPath = Path.Combine(TrustedArtifactRoot, $"portal-cod4x-plugin-missing-{Guid.NewGuid():N}.so");

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-invalid-artifact-storage-account",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["artifactPath"] = ToJsonElement(missingArtifactPath),
                    ["artifactStorageAccountName"] = ToJsonElement("Invalid-Name"),
                    ["artifactContainerName"] = ToJsonElement("plugin-artifacts"),
                    ["artifactBlobPath"] = ToJsonElement("releases/1.2.3/linux/x86_64/portal-cod4x-plugin.so")
                }
            }
        };

        SetupConfiguration(settings);

        var persistedPayloads = new List<UpsertConfigurationDto>();
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.True(persistedPayloads.Count >= 2);
        var final = DeserializeSettings(persistedPayloads[^1].Configuration);

        Assert.NotNull(final.RuntimeState);
        Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
        Assert.Contains("artifactStorageAccountName is invalid", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_InvalidArtifactBlobPathMetadata_SetsFailedState()
    {
        Directory.CreateDirectory(TrustedArtifactRoot);
        var missingArtifactPath = Path.Combine(TrustedArtifactRoot, $"portal-cod4x-plugin-missing-{Guid.NewGuid():N}.so");

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-invalid-artifact-blob-path",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["artifactPath"] = ToJsonElement(missingArtifactPath),
                    ["artifactStorageAccountName"] = ToJsonElement("storcod4xartifacts"),
                    ["artifactContainerName"] = ToJsonElement("plugin-artifacts"),
                    ["artifactBlobPath"] = ToJsonElement("../portal-cod4x-plugin.so")
                }
            }
        };

        SetupConfiguration(settings);

        var persistedPayloads = new List<UpsertConfigurationDto>();
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.True(persistedPayloads.Count >= 2);
        var final = DeserializeSettings(persistedPayloads[^1].Configuration);

        Assert.NotNull(final.RuntimeState);
        Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
        Assert.Contains("Artifact blob path is invalid", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_ArtifactBlobPathMismatchWithArtifactPath_SetsFailedState()
    {
        Directory.CreateDirectory(TrustedArtifactRoot);
        var missingArtifactPath = Path.Combine(TrustedArtifactRoot, $"portal-cod4x-plugin-missing-{Guid.NewGuid():N}.so");

        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-artifact-blob-mismatch",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["artifactPath"] = ToJsonElement(missingArtifactPath),
                    ["artifactStorageAccountName"] = ToJsonElement("storcod4xartifacts"),
                    ["artifactContainerName"] = ToJsonElement("plugin-artifacts"),
                    ["artifactBlobPath"] = ToJsonElement("releases/9.9.9/linux/x86_64/portal-cod4x-plugin.so")
                }
            }
        };

        SetupConfiguration(settings);

        var persistedPayloads = new List<UpsertConfigurationDto>();
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.True(persistedPayloads.Count >= 2);
        var final = DeserializeSettings(persistedPayloads[^1].Configuration);

        Assert.NotNull(final.RuntimeState);
        Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
        Assert.Contains("does not match artifactPath", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_ArtifactOutsideTrustedRoot_SetsFailedState()
    {
        var outsideArtifactPath = CreateArtifactOutsideTrustedRoot(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-outside-root",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", outsideArtifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);
            var final = DeserializeSettings(persistedPayloads[^1].Configuration);

            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Contains("outside trusted plugin artifact root", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(TrustedArtifactRoot, final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(outsideArtifactPath, final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);

            _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            TryDeleteFile(outsideArtifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallRequest_UnexpectedActionException_PersistsFailureAndClearsRequest()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-unexpected-exception",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            _mockRemoteOpsSessionCoordinator.Setup(x => x.ExecuteAsync(
                    It.IsAny<ServerContext>(),
                    It.IsAny<Func<IRemoteFileClient, CancellationToken, Task>>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("synthetic failure"));

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);
            var final = DeserializeSettings(persistedPayloads[^1].Configuration);

            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Null(final.OperationRequest);
            Assert.Contains("plugin asset upload failed", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public async Task ExecuteAsync_RollbackWithoutKnownGoodVersion_SetsRollbackFailed()
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.2.3",
                PreviousKnownGoodVersion = null
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-rollback-1",
                Action = Cod4xPluginOperationAction.Rollback,
                RequestedBy = "tester"
            }
        };

        SetupConfiguration(settings);

        var persistedPayloads = new List<UpsertConfigurationDto>();
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId,
                Cod4xPluginSettingsConstants.Namespace,
                It.IsAny<UpsertConfigurationDto>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        var service = CreateService();
        await service.ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.True(persistedPayloads.Count >= 2);
        var final = DeserializeSettings(persistedPayloads[^1].Configuration);

        Assert.NotNull(final.RuntimeState);
        Assert.Equal(Cod4xPluginOperationStatus.RollbackFailed, final.RuntimeState!.LastOperationStatus);
        Assert.Null(final.OperationRequest);

        _mockCoD4xRconApi.Verify(x => x.LoadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_RollbackWithKnownGoodVersion_DeploysAndSetsRollbackSucceeded()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            PluginRootDirectory = "/fs_homepath/plugins",
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.2.3",
                PreviousKnownGoodVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-rollback-success",
                Action = Cod4xPluginOperationAction.Rollback,
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            _mockCoD4xRconApi.Setup(x => x.PluginInfo(
                    _serverId,
                    It.IsAny<CoD4xPluginRequestDto>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult("portal-cod4x-plugin version 1.0.0"));
            _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(_serverId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult(GuardedRulesHealth("1.0.0")));

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);
            var final = DeserializeSettings(persistedPayloads[^1].Configuration);

            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.RollbackSucceeded, final.RuntimeState!.LastOperationStatus);
            Assert.Equal("1.0.0", final.RuntimeState.CurrentVersion);
            Assert.Null(final.OperationRequest);

            _mockRemoteFileClient.Verify(x => x.UploadAsync(
                It.IsAny<Stream>(),
                "/fs_homepath/plugins/portal-cod4x-plugin.so",
                It.IsAny<CancellationToken>()), Times.Once);
            _mockRemoteFileClient.Verify(x => x.UploadAsync(
                It.IsAny<Stream>(),
                "/fs_homepath/portal-cod4x-plugin.config.json",
                It.IsAny<CancellationToken>()), Times.Once);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
            _mockCoD4xRconApi.Verify(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Theory]
    [InlineData(Cod4xPluginOperationAction.Install, "0.2.35", "Portal CoD4x plugin skeleton (v0.2.5)")]
    [InlineData(Cod4xPluginOperationAction.Install, "0.2.3", "Portal CoD4x plugin skeleton (v0.2.35)")]
    [InlineData(Cod4xPluginOperationAction.Install, "0.2.35", "Portal CoD4x plugin skeleton (v0.2.35-rc1)")]
    [InlineData(Cod4xPluginOperationAction.Rollback, "0.2.35", "Portal CoD4x plugin skeleton (v0.2.5)")]
    public async Task ExecuteAsync_WithDifferentReportedVersion_FailsWithoutClaimingTargetWasReported(
        Cod4xPluginOperationAction action,
        string targetVersion,
        string pluginInfo)
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "1.0.0", PreviousKnownGoodVersion = targetVersion },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-version-mismatch",
                Action = action,
                TargetVersion = targetVersion,
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);
            _mockCoD4xRconApi.Setup(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult(pluginInfo));
            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            await CreateService().ExecuteAsync(CreateContext(), CancellationToken.None);

            var final = DeserializeSettings(persistedPayloads[^1].Configuration);
            Assert.Equal(action == Cod4xPluginOperationAction.Rollback
                ? Cod4xPluginOperationStatus.RollbackFailed
                : Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Equal("1.0.0", final.RuntimeState.CurrentVersion);
            Assert.Contains("did not report expected version", final.RuntimeState.LastError);
            var report = final.RuntimeState.ExtensionData!["healthReport"];
            Assert.Equal(JsonValueKind.Null, report.GetProperty("ReportedVersion").ValueKind);
            Assert.Contains(pluginInfo, report.GetProperty("Details").GetString());
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Theory]
    [InlineData("Portal CoD4x plugin skeleton (v0.2.35)")]
    [InlineData("portal-cod4x-plugin version 0.2.35")]
    public async Task ExecuteAsync_AlreadyOnTarget_WithExactReportedVersion_DoesNotRedeploy(string pluginInfo)
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "0.2.35" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-exact-version",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "0.2.35",
                RequestedBy = "tester"
            }
        };
        SetupConfiguration(settings);
        _mockCoD4xRconApi.Setup(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult(pluginInfo));

        await CreateService().ExecuteAsync(CreateContext(), CancellationToken.None);

        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), "/portal-cod4x-plugin.agent-name.json", It.IsAny<CancellationToken>()), Times.Once);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.PortalPluginHealth(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("Portal CoD4x plugin skeleton (v0.4.1)")]
    [InlineData("Portal CoD4x plugin skeleton (0.4.1)")]
    public async Task ExecuteAsync_AlreadyOnGuardedTarget_AcceptsReportedVersionWithOrWithoutPrefix(string pluginInfo)
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "v0.4.1" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-guarded-exact-version",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.4.1"
            }
        };
        SetupConfiguration(settings);
        _mockCoD4xRconApi.Setup(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult(pluginInfo));
        _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult(GuardedRulesHealth("0.4.1")));
        var persistedPayloads = new List<UpsertConfigurationDto>();
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

        await CreateService().ExecuteAsync(CreateContext(), CancellationToken.None);

        Assert.Equal(Cod4xPluginOperationStatus.Succeeded, DeserializeSettings(persistedPayloads[^1].Configuration).RuntimeState!.LastOperationStatus);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_InstallOnUnguardedCurrentVersion_RegeneratesGuardedConfig()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "v0.4.1" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-guarded-current",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.4.1",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };
        try
        {
            SetupConfiguration(settings);
            _mockCoD4xRconApi.Setup(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult("Portal CoD4x plugin skeleton (v0.4.1)"));
            _mockCoD4xRconApi.SetupSequence(x => x.PortalPluginHealth(_serverId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult(GuardedRulesHealth("0.4.1", "Unguarded", "false")))
                .ReturnsAsync(SuccessResult(GuardedRulesHealth("0.4.1")));
            string? uploadedConfig = null;
            _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<Stream, string, CancellationToken>((content, path, _) =>
                {
                    if (path == "/portal-cod4x-plugin.config.json")
                    {
                        using var reader = new StreamReader(content, Encoding.UTF8, leaveOpen: true);
                        uploadedConfig = reader.ReadToEnd();
                    }
                }).Returns(Task.CompletedTask);
            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            await CreateService().ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.Equal(Cod4xPluginOperationStatus.Succeeded, DeserializeSettings(persistedPayloads[^1].Configuration).RuntimeState!.LastOperationStatus);
            Assert.NotNull(uploadedConfig);
            using var config = JsonDocument.Parse(uploadedConfig);
            Assert.Equal("192.0.2.1", config.RootElement.GetProperty("expectedBindIp").GetString());
            Assert.Equal(28960, config.RootElement.GetProperty("expectedListenPort").GetInt32());
            _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Fact]
    public void RulesHealth_ActualLegacyOutputDoesNotProveRulesSupport()
    {
        var output = $"""
            [portal-cod4x-plugin] portalpluginhealth report
             pluginVersion=0.2.35 loadedConfig=true gameServerId={_serverId} logLevel=info(2) gameType=CallOfDuty4x
             banSyncStage=Idle nextBanSyncUtc=2026-11-24T15:11:17Z activeBanCacheCount=35 pendingBanCacheCount=0 banSyncInFlight=false
             banEnforcementStatusChecks=141 statusHits=0 statusMisses=141 statusZeroPlayerIds=0 authenticatedChecks=141 authenticatedHits=0 authenticatedMisses=141 authenticatedZeroPlayerIds=0 proactiveDropAttempts=0
             ingestStage=Idle bufferedEventCount=0 ingestFailureCount=0 nextIngestAttemptUtc=2026-11-24T15:08:54Z ingestInFlight=false
             connectedPlayerCount=14 serverContextLastRefreshUtc=2026-11-24T05:58:25Z
             lastTickUtc=2026-11-24T15:09:50Z secondsSinceLastTick=0
             portalpluginhealthEnabled=true portalpluginhealthMinPower=98
            """;

        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(output, "0.2.35", CreateContext()));
    }

    [Fact]
    public void RulesHealth_RequiresExactRuntimeAndCapabilities()
    {
        var good = RulesHealth("0.3.0");
        var context = CreateContext();
        Assert.Null(CoD4xPluginLifecycleService.ValidateRulesHealth(good, "0.3.0", context));
        Assert.Null(CoD4xPluginLifecycleService.ValidateRulesHealth(good, "v0.3.0", context));
        Assert.Null(CoD4xPluginLifecycleService.ValidateRulesHealth(good + " other=1 other=2", "0.3.0", context));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(null, "0.3.0", context));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth("pluginVersion=0.3.0", "0.3.0", context));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(good, "0.3.1", context));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(good, "0.3.0", context with { ServerId = Guid.NewGuid() }));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(good.Replace("loadedConfig=true", "loadedConfig=false"), "0.3.0", context));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(good.Replace("rulesProtocolVersion=1", "rulesProtocolVersion=2"), "0.3.0", context));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(good.Replace(",cod4x.chat.private", ""), "0.3.0", context));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(good + " rulesProtocolVersion=1", "0.3.0", context));
    }

    [Fact]
    public void RulesHealth_GuardedVersionRequiresCompleteUnambiguousEndpointStatus()
    {
        var context = CreateContext();
        var good = GuardedRulesHealth("0.4.1");

        Assert.Null(CoD4xPluginLifecycleService.ValidateRulesHealth(good, "v0.4.1", context));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(RulesHealth("0.4.1"), "v0.4.1", context));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(good + " endpointGuard=Matched", "v0.4.1", context));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateRulesHealth(good.Replace("expectedListenPort=28960", "expectedListenPort=invalid"), "v0.4.1", context));
    }

    [Fact]
    public void CredentialReceipt_RequiresCurrentCandidateAndMatchedGuard()
    {
        var serverId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var rotationId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        const string key = "fresh-primary-key";
        var receipt = $"credentialReceiptVersion=2 credentialReceiptPresent=true credentialReceiptServerId={serverId:D} " +
            $"credentialReceiptSubscriptionId=cod4x-server-{serverId:D} credentialReceiptRotationId={rotationId:D} " +
            "credentialReceiptNonce=33333333-3333-3333-3333-333333333333 " +
            "credentialReceiptMac=587db95429678643b0c5deb200bca3b7fe0edd97a9d01bcbb2267de970385bc0";
        var output = $"{GuardedRulesHealth("0.5.1").Replace(_serverId.ToString("D"), serverId.ToString("D"))} {receipt}";
        var context = CreateContext() with { ServerId = serverId };

        Assert.Null(CoD4xPluginLifecycleService.ValidateCredentialReceipt(output, "v0.5.1", context, rotationId, key));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateCredentialReceipt(output, "v0.5.1", context, Guid.NewGuid(), key));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateCredentialReceipt(output, "v0.5.1", context, rotationId, "old-primary-key"));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateCredentialReceipt(output.Replace("endpointGuard=Matched", "endpointGuard=Mismatch"),
            "v0.5.1", context, rotationId, key));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateCredentialReceipt(output.Replace("outboundBlocked=false", "outboundBlocked=true"),
            "v0.5.1", context, rotationId, key));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateCredentialReceipt(output + " credentialReceiptPresent=true",
            "v0.5.1", context, rotationId, key));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateCredentialReceipt(output.Replace("credentialReceiptVersion=2", "credentialReceiptVersion=1"),
            "v0.5.1", context, rotationId, key));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateCredentialReceipt($"{GuardedRulesHealth("0.4.1")} {receipt}",
            "v0.4.1", context, rotationId, key));
        Assert.NotNull(CoD4xPluginLifecycleService.ValidateCredentialReceipt(GuardedRulesHealth("0.5.1"),
            "v0.5.1", context, rotationId, key));
    }

    [Theory]
    [InlineData("credentialReceiptVersion", "1")]
    [InlineData("credentialReceiptPresent", "false")]
    [InlineData("credentialReceiptPresent", "TRUE")]
    [InlineData("credentialReceiptServerId", "00000000-0000-0000-0000-000000000000")]
    [InlineData("credentialReceiptSubscriptionId", "shared")]
    [InlineData("credentialReceiptRotationId", "invalid")]
    [InlineData("credentialReceiptNonce", "00000000-0000-0000-0000-000000000000")]
    [InlineData("credentialReceiptMac", "a")]
    public void CredentialReceipt_RejectsMalformedOrMismatchedProof(string field, string value)
    {
        var rotationId = Guid.NewGuid();
        var fields = new Dictionary<string, string>
        {
            ["credentialReceiptVersion"] = "2",
            ["credentialReceiptPresent"] = "true",
            ["credentialReceiptServerId"] = _serverId.ToString("D"),
            ["credentialReceiptSubscriptionId"] = $"cod4x-server-{_serverId:D}",
            ["credentialReceiptRotationId"] = rotationId.ToString("D"),
            ["credentialReceiptNonce"] = Guid.NewGuid().ToString("D"),
            ["credentialReceiptMac"] = new string('a', 64)
        };
        var message = $"portal-cod4x-credential-receipt:v2\n{_serverId:D}\ncod4x-server-{_serverId:D}\n{rotationId:D}\n{fields["credentialReceiptNonce"]}";
        fields["credentialReceiptMac"] = Convert.ToHexStringLower(
            System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes("fresh-key"), Encoding.UTF8.GetBytes(message)));
        fields[field] = value;
        var output = $"{GuardedRulesHealth("0.5.1")} {string.Join(' ', fields.Select(static item => $"{item.Key}={item.Value}"))}";

        Assert.NotNull(CoD4xPluginLifecycleService.ValidateCredentialReceipt(output, "v0.5.1", CreateContext(), rotationId, "fresh-key"));
    }

    [Fact]
    public async Task ExecuteAsync_RotationSameVersionReloadsWithCandidateWithoutReportingPrematureSuccess()
    {
        var artifact = CreateTemporaryArtifact(".so");
        var rotationId = Guid.NewGuid();
        const string key = "fresh-per-server-key";
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            PluginRootDirectory = "/plugins",
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "v0.5.1" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "same-version-rotation",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.5.1",
                ExtensionData = new Dictionary<string, JsonElement> { ["artifactPath"] = ToJsonElement(artifact) }
            }
        };
        SetupConfiguration(settings);
        _mockCoD4xRconApi.Setup(x => x.PluginInfo(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult("portal-cod4x-plugin version 0.5.1"));
        _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult(GuardedRulesHealth("0.5.1")));
        string? generated = null;
        _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (Stream stream, string path, CancellationToken token) =>
            {
                if (path.EndsWith("portal-cod4x-plugin.config.json", StringComparison.Ordinal))
                {
                    using var reader = new StreamReader(stream, leaveOpen: true);
                    generated = await reader.ReadToEndAsync(token);
                }
            });
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();
        rotation.SetupGet(x => x.Enabled).Returns(true);
        rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns(async (Guid _, string _, string _, Func<PluginCredentialCandidate, CancellationToken, Task<string?>> install,
                Func<PluginCredentialCandidate, CancellationToken, Task<string?>> _, CancellationToken token, string? _, bool _) =>
            {
                Assert.Null(await install(new PluginCredentialCandidate(key, rotationId), token));
                return PluginCredentialRotationResult.Pending;
            });
        try
        {
            await CreateService(rotation: rotation.Object).ExecuteAsync(CreateContext());

            using var config = JsonDocument.Parse(Assert.IsType<string>(generated));
            Assert.Equal(key, config.RootElement.GetProperty("ingestSubscriptionKey").GetString());
            Assert.Equal(rotationId.ToString("D"), config.RootElement.GetProperty("credentialRotationId").GetString());
            var persisted = GetPersistedSettings();
            Assert.Equal(Cod4xPluginOperationStatus.Running, persisted.RuntimeState?.LastOperationStatus);
            Assert.NotNull(persisted.OperationRequest);
            Assert.DoesNotContain(key, JsonSerializer.Serialize(persisted));
            _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            TryDeleteFile(artifact);
        }
    }

    [Theory]
    [InlineData(Cod4xPluginOperationAction.Install, "missing", "missing artifactPath")]
    [InlineData(Cod4xPluginOperationAction.Rollback, "missing", "missing artifactPath")]
    [InlineData(Cod4xPluginOperationAction.Install, "empty", "artifactPath is empty")]
    [InlineData(Cod4xPluginOperationAction.Install, "outside", "outside trusted")]
    [InlineData(Cod4xPluginOperationAction.Install, "extension", "extension")]
    [InlineData(Cod4xPluginOperationAction.Install, "blob", "artifactStorageAccountName is invalid")]
    [InlineData(Cod4xPluginOperationAction.Install, "root", "pluginRootDirectory")]
    public async Task ExecuteAsync_InvalidManagedArtifactDoesNotStartRotationOrUnload(
        Cod4xPluginOperationAction action, string problem, string expectedError)
    {
        var path = problem switch
        {
            "empty" => string.Empty,
            "outside" => Path.Combine(Path.GetTempPath(), $"outside-{Guid.NewGuid():N}.so"),
            "extension" => Path.Combine(TrustedArtifactRoot, "invalid.txt"),
            _ => Path.Combine(TrustedArtifactRoot, $"missing-{Guid.NewGuid():N}.so")
        };
        var extensionData = problem == "missing" ? null : CreateExtensionData("artifactPath", path);
        if (problem == "blob")
        {
            extensionData!["artifactStorageAccountName"] = ToJsonElement("Invalid-Name");
            extensionData["artifactContainerName"] = ToJsonElement("plugin-artifacts");
        }
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            PluginRootDirectory = problem == "root" ? "/plugins/../invalid" : "/plugins",
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "v0.5.1", PreviousKnownGoodVersion = "v0.5.1" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "invalid-artifact",
                Action = action,
                TargetVersion = action == Cod4xPluginOperationAction.Install ? "v0.5.1" : null,
                ExtensionData = extensionData
            }
        });
        var journal = new Mock<IPluginCredentialJournal>(MockBehavior.Strict);
        journal.Setup(x => x.ExistsAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
        var rotation = new CoD4xPluginCredentialRotation(new CoD4xPluginCredentialOptions { Enabled = true },
            journal.Object, subscriptions.Object, NullLogger<CoD4xPluginCredentialRotation>.Instance);

        await CreateService(rotation: rotation).ExecuteAsync(CreateContext());

        var persisted = GetPersistedSettings();
        Assert.Equal(action == Cod4xPluginOperationAction.Rollback
            ? Cod4xPluginOperationStatus.RollbackFailed : Cod4xPluginOperationStatus.Failed,
            persisted.RuntimeState?.LastOperationStatus);
        Assert.Contains(expectedError, persisted.RuntimeState?.LastError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Null(persisted.OperationRequest);
        journal.Verify(x => x.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        subscriptions.VerifyNoOtherCalls();
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_StagedRotationWithMissingArtifactRemainsPendingWithoutUnload()
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "staged",
                LastOperationStatus = Cod4xPluginOperationStatus.Running
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "staged",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.5.1"
            }
        });
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();
        rotation.SetupGet(x => x.Enabled).Returns(true);
        string? observedStartError = null;
        string? observedInstallError = null;
        rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns(async (Guid _, string _, string _, Func<PluginCredentialCandidate, CancellationToken, Task<string?>> install,
                Func<PluginCredentialCandidate, CancellationToken, Task<string?>> _, CancellationToken token, string? startError, bool _) =>
            {
                observedStartError = startError;
                observedInstallError = await install(new PluginCredentialCandidate("staged-key", Guid.NewGuid()), token);
                return PluginCredentialRotationResult.Pending;
            });

        await CreateService(rotation: rotation.Object).ExecuteAsync(CreateContext());

        Assert.Contains("missing artifactPath", observedStartError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("missing artifactPath", observedInstallError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Warning &&
            entry.Message.Contains("Invalid plugin artifact request", StringComparison.Ordinal));
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_TransientArtifactStagingFailureRemainsPendingWithoutUnload()
    {
        Directory.CreateDirectory(TrustedArtifactRoot);
        var blockedDirectory = Path.Combine(TrustedArtifactRoot, $"blocked-{Guid.NewGuid():N}");
        File.WriteAllText(blockedDirectory, "occupied");
        try
        {
            SetupConfiguration(new Cod4xPluginSettingsDocument
            {
                Enabled = true,
                OperationRequest = new Cod4xPluginOperationRequest
                {
                    OperationId = "retry-download",
                    Action = Cod4xPluginOperationAction.Install,
                    TargetVersion = "v0.5.1",
                    ExtensionData = new Dictionary<string, JsonElement>
                    {
                        ["artifactPath"] = ToJsonElement(GetManagedArtifactPath("v0.5.1")),
                        ["artifactStorageAccountName"] = ToJsonElement("storcod4xartifacts"),
                        ["artifactContainerName"] = ToJsonElement("plugin-artifacts")
                    }
                }
            });
            var rotation = new Mock<ICoD4xPluginCredentialRotation>();
            rotation.SetupGet(x => x.Enabled).Returns(true);
            string? observedStartError = "not called";
            string? observedInstallError = null;
            rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
                It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
                .Returns(async (Guid _, string _, string _, Func<PluginCredentialCandidate, CancellationToken, Task<string?>> install,
                    Func<PluginCredentialCandidate, CancellationToken, Task<string?>> _, CancellationToken token, string? startError, bool _) =>
                {
                    observedStartError = startError;
                    observedInstallError = await install(new PluginCredentialCandidate("staged-key", Guid.NewGuid()), token);
                    return PluginCredentialRotationResult.Pending;
                });

            await CreateService(rotation: rotation.Object).ExecuteAsync(CreateContext());

            Assert.Null(observedStartError);
            Assert.Contains("Artifact staging failed", observedInstallError, StringComparison.OrdinalIgnoreCase);
            var persisted = GetPersistedSettings();
            Assert.Equal(Cod4xPluginOperationStatus.Running, persisted.RuntimeState?.LastOperationStatus);
            Assert.NotNull(persisted.OperationRequest);
            _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            TryDeleteFile(blockedDirectory);
        }
    }

    [Theory]
    [InlineData("rollout")]
    [InlineData("canary")]
    [InlineData("endpoint")]
    [InlineData("agent")]
    [InlineData("version")]
    public async Task ExecuteAsync_ChangedPreflightPausesAnExistingRotation(string problem)
    {
        var request = new Cod4xPluginOperationRequest
        {
            OperationId = "paused",
            Action = Cod4xPluginOperationAction.Install,
            TargetVersion = problem == "version" ? null : "v0.5.1"
        };
        if (problem is "rollout" or "canary")
        {
            request.ExtensionData = new Dictionary<string, JsonElement>
            {
                ["rolloutApproved"] = ToJsonElement(problem != "rollout"),
                ["canaryHealthy"] = ToJsonElement(problem != "canary"),
                ["rolloutStage"] = ToJsonElement("canary")
            };
        }
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "paused",
                LastOperationStatus = Cod4xPluginOperationStatus.Running
            },
            OperationRequest = request
        });
        var state = new PluginCredentialState
        {
            ServerId = _serverId,
            OperationId = "paused",
            RotationId = Guid.NewGuid(),
            TargetVersion = "v0.5.1",
            Phase = CredentialRotationPhase.WaitingReceipt
        };
        var lease = new Mock<IPluginCredentialJournalLease>();
        lease.Setup(x => x.ReadAsync()).ReturnsAsync(new PluginCredentialSnapshot(state, new ETag("current")));
        lease.Setup(x => x.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var journal = new Mock<IPluginCredentialJournal>();
        journal.Setup(x => x.ExistsAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        journal.Setup(x => x.TryAcquireAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(lease.Object);
        var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
        var rotation = new CoD4xPluginCredentialRotation(new CoD4xPluginCredentialOptions { Enabled = true },
            journal.Object, subscriptions.Object, NullLogger<CoD4xPluginCredentialRotation>.Instance);
        var context = problem switch
        {
            "endpoint" => CreateContext() with { QueryPort = 0 },
            "agent" => CreateContext() with { AgentNamePrefix = string.Empty },
            _ => CreateContext()
        };

        await CreateService(rotation: rotation).ExecuteAsync(context);

        lease.Verify(x => x.WriteAsync(It.IsAny<PluginCredentialState>(), It.IsAny<ETag>()), Times.Never);
        subscriptions.VerifyNoOtherCalls();
        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("Credential rotation is paused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_NewManagedRolloutDenialRecordsBlockedTelemetry()
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                ExtensionData = new Dictionary<string, JsonElement> { ["rolloutGatePassed"] = ToJsonElement(true) }
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "rollout-denied",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.5.1",
                ExtensionData = new Dictionary<string, JsonElement>
                {
                    ["rolloutApproved"] = ToJsonElement(false),
                    ["rolloutStage"] = ToJsonElement("canary")
                }
            }
        });
        var journal = new Mock<IPluginCredentialJournal>(MockBehavior.Strict);
        journal.Setup(x => x.ExistsAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
        var rotation = new CoD4xPluginCredentialRotation(new CoD4xPluginCredentialOptions { Enabled = true },
            journal.Object, subscriptions.Object, NullLogger<CoD4xPluginCredentialRotation>.Instance);

        await CreateService(rotation: rotation).ExecuteAsync(CreateContext());

        var persisted = GetPersistedSettings();
        Assert.Equal(Cod4xPluginOperationStatus.Failed, persisted.RuntimeState?.LastOperationStatus);
        Assert.False(persisted.RuntimeState!.ExtensionData!["rolloutGatePassed"].GetBoolean());
        var report = persisted.RuntimeState.ExtensionData["healthReport"];
        Assert.Equal("rollout-blocked", report.GetProperty("HealthStatus").GetString());
        Assert.Equal("canary", report.GetProperty("RolloutStage").GetString());
        Assert.False(report.GetProperty("RolloutGatePassed").GetBoolean());
        Assert.False(persisted.ExtensionData!["rolloutEvaluation"].GetProperty("rolloutGatePassed").GetBoolean());
        journal.Verify(x => x.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        subscriptions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("action")]
    [InlineData("numeric-action")]
    [InlineData("requestedBy")]
    public async Task ExecuteAsync_InvalidInProgressRequestRemainsQueued(string problem)
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "in-progress",
                LastOperationStatus = Cod4xPluginOperationStatus.Running
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "in-progress",
                Action = problem switch
                {
                    "action" => Cod4xPluginOperationAction.Unknown,
                    "numeric-action" => (Cod4xPluginOperationAction)99,
                    _ => Cod4xPluginOperationAction.Install
                },
                TargetVersion = "v0.5.1",
                RequestedBy = problem == "requestedBy" ? new string('a', Cod4xPluginSettingsConstants.MaxRequestedByLength + 1) : null
            }
        });
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();

        await CreateService(rotation: rotation.Object).ExecuteAsync(CreateContext());

        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("Retaining an invalid plugin operation", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("numeric-action")]
    [InlineData("missing-id")]
    [InlineData("long-id")]
    public async Task ExecuteAsync_InvalidRequestCannotConsumePendingJournalAfterAnotherOperation(string problem)
    {
        var rotationId = problem == "long-id"
            ? new string('a', Cod4xPluginSettingsConstants.MaxOperationIdLength)
            : "rotation";
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "independent-unload",
                LastOperationStatus = Cod4xPluginOperationStatus.Succeeded
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = problem switch
                {
                    "missing-id" => null,
                    "long-id" => rotationId + "x",
                    _ => rotationId
                },
                Action = problem == "numeric-action"
                    ? (Cod4xPluginOperationAction)99
                    : Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.5.1"
            }
        });
        var state = new PluginCredentialState
        {
            ServerId = _serverId,
            OperationId = rotationId,
            RotationId = Guid.NewGuid(),
            TargetVersion = "v0.5.1",
            Phase = CredentialRotationPhase.WaitingReceipt
        };
        var lease = new Mock<IPluginCredentialJournalLease>();
        lease.Setup(x => x.ReadAsync()).ReturnsAsync(new PluginCredentialSnapshot(state, new ETag("current")));
        lease.Setup(x => x.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var journal = new Mock<IPluginCredentialJournal>();
        journal.Setup(x => x.ExistsAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        journal.Setup(x => x.TryAcquireAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(lease.Object);
        var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
        var rotation = new CoD4xPluginCredentialRotation(new CoD4xPluginCredentialOptions { Enabled = true },
            journal.Object, subscriptions.Object, NullLogger<CoD4xPluginCredentialRotation>.Instance);

        await CreateService(rotation: rotation).ExecuteAsync(CreateContext());

        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        lease.Verify(x => x.WriteAsync(It.IsAny<PluginCredentialState>(), It.IsAny<ETag>()), Times.Never);
        subscriptions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExecuteAsync_InvalidRequestWaitsIfJournalLookupFails()
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "independent-unload",
                LastOperationStatus = Cod4xPluginOperationStatus.Succeeded
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "rotation",
                Action = (Cod4xPluginOperationAction)99
            }
        });
        var journal = new Mock<IPluginCredentialJournal>(MockBehavior.Strict);
        journal.Setup(x => x.ExistsAsync(_serverId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Temporary storage failure."));
        var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
        var rotation = new CoD4xPluginCredentialRotation(new CoD4xPluginCredentialOptions { Enabled = true },
            journal.Object, subscriptions.Object, NullLogger<CoD4xPluginCredentialRotation>.Instance);

        await CreateService(rotation: rotation).ExecuteAsync(CreateContext());

        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        subscriptions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(Cod4xPluginOperationAction.Unknown)]
    [InlineData((Cod4xPluginOperationAction)99)]
    [InlineData((Cod4xPluginOperationAction)(-1))]
    public async Task ExecuteAsync_InvalidNewActionDoesNotStartCredentialRotation(Cod4xPluginOperationAction action)
    {
        var artifact = CreateTemporaryArtifact(".so");
        try
        {
            SetupConfiguration(new Cod4xPluginSettingsDocument
            {
                Enabled = true,
                OperationRequest = new Cod4xPluginOperationRequest
                {
                    OperationId = "invalid-action",
                    Action = action,
                    TargetVersion = "v0.5.1",
                    ExtensionData = CreateExtensionData("artifactPath", artifact)
                }
            });
            var journal = new Mock<IPluginCredentialJournal>(MockBehavior.Strict);
            journal.Setup(x => x.ExistsAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(false);
            var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
            var rotation = new CoD4xPluginCredentialRotation(new CoD4xPluginCredentialOptions { Enabled = true },
                journal.Object, subscriptions.Object, NullLogger<CoD4xPluginCredentialRotation>.Instance);

            await CreateService(rotation: rotation).ExecuteAsync(CreateContext());

            var persisted = GetPersistedSettings();
            Assert.Null(persisted.OperationRequest);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, persisted.RuntimeState?.LastOperationStatus);
            Assert.Contains("action is invalid", persisted.RuntimeState?.LastError, StringComparison.Ordinal);
            journal.Verify(x => x.TryAcquireAsync(_serverId, It.IsAny<CancellationToken>()), Times.Never);
            subscriptions.VerifyNoOtherCalls();
            _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            TryDeleteFile(artifact);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_UnloadWithPendingRotationIdLeavesItRecoverable(bool managementEnabled)
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "rotation",
                LastOperationStatus = Cod4xPluginOperationStatus.Running
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "rotation",
                Action = Cod4xPluginOperationAction.Unload
            }
        };
        SetupConfiguration(settings);
        var keys = new PluginSubscriptionKeys("old-primary", "staged-secondary");
        var state = new PluginCredentialState
        {
            ServerId = _serverId,
            OperationId = "rotation",
            RotationId = Guid.NewGuid(),
            TargetVersion = "v0.5.1",
            Phase = CredentialRotationPhase.WaitingReceipt,
            ActiveSlot = PluginCredentialSlot.Primary,
            PendingSlot = PluginCredentialSlot.Secondary,
            ActiveKeySha256 = keys.Fingerprint(PluginCredentialSlot.Primary),
            CandidateKeySha256 = keys.Fingerprint(PluginCredentialSlot.Secondary)
        };
        var lease = new Mock<IPluginCredentialJournalLease>();
        lease.Setup(x => x.ReadAsync()).ReturnsAsync(new PluginCredentialSnapshot(state, new ETag("current")));
        lease.Setup(x => x.WriteAsync(It.IsAny<PluginCredentialState>(), It.IsAny<ETag>())).Returns(Task.CompletedTask);
        lease.Setup(x => x.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var journal = new Mock<IPluginCredentialJournal>();
        journal.Setup(x => x.ExistsAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        journal.Setup(x => x.TryAcquireAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(lease.Object);
        var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
        var options = new CoD4xPluginCredentialOptions { Enabled = managementEnabled };
        var rotation = new CoD4xPluginCredentialRotation(options, journal.Object, subscriptions.Object,
            NullLogger<CoD4xPluginCredentialRotation>.Instance);
        var service = CreateService(rotation: rotation);

        await service.ExecuteAsync(CreateContext());

        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        lease.Verify(x => x.WriteAsync(It.IsAny<PluginCredentialState>(), It.IsAny<ETag>()), Times.Never);
        subscriptions.VerifyNoOtherCalls();

        options.Enabled = true;
        settings.OperationRequest!.Action = Cod4xPluginOperationAction.Install;
        settings.OperationRequest.TargetVersion = "v0.5.1";
        SetupConfiguration(settings);
        subscriptions.Setup(x => x.GetAsync(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginSubscription("\"stable\"", "owned"));
        subscriptions.Setup(x => x.GetKeysAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(keys);
        _mockCoD4xRconApi.Setup(x => x.PluginInfo(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult("portal-cod4x-plugin version 0.5.1"));
        _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult(GuardedRulesHealth("0.5.1")));

        await service.ExecuteAsync(CreateContext());

        subscriptions.Verify(x => x.GetKeysAsync(_serverId, It.IsAny<CancellationToken>()), Times.Once);
        lease.Verify(x => x.WriteAsync(It.Is<PluginCredentialState>(s =>
            s.Phase == CredentialRotationPhase.WaitingReceipt &&
            s.LastError != null && s.LastError.Contains("did not prove acceptance", StringComparison.Ordinal)),
            It.IsAny<ETag>()), Times.Once);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SeparateUnloadIdIsAllowedDuringPendingRotation(bool managementEnabled)
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "rotation",
                LastOperationStatus = Cod4xPluginOperationStatus.Running
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "independent-unload",
                Action = Cod4xPluginOperationAction.Unload
            }
        });
        var state = new PluginCredentialState
        {
            ServerId = _serverId,
            OperationId = "rotation",
            RotationId = Guid.NewGuid(),
            TargetVersion = "v0.5.1",
            Phase = CredentialRotationPhase.WaitingReceipt
        };
        var lease = new Mock<IPluginCredentialJournalLease>();
        lease.Setup(x => x.ReadAsync()).ReturnsAsync(new PluginCredentialSnapshot(state, new ETag("current")));
        lease.Setup(x => x.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var journal = new Mock<IPluginCredentialJournal>();
        journal.Setup(x => x.ExistsAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        journal.Setup(x => x.TryAcquireAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(lease.Object);
        var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
        var rotation = new CoD4xPluginCredentialRotation(new CoD4xPluginCredentialOptions { Enabled = managementEnabled },
            journal.Object, subscriptions.Object, NullLogger<CoD4xPluginCredentialRotation>.Instance);

        await CreateService(rotation: rotation).ExecuteAsync(CreateContext());

        Assert.Equal(Cod4xPluginOperationStatus.Succeeded, GetPersistedSettings().RuntimeState?.LastOperationStatus);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
        lease.Verify(x => x.WriteAsync(It.IsAny<PluginCredentialState>(), It.IsAny<ETag>()), Times.Never);
        subscriptions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true, "lookup")]
    [InlineData(false, "lookup")]
    [InlineData(true, "busy")]
    [InlineData(false, "busy")]
    public async Task ExecuteAsync_UnloadWaitsWhenJournalOwnershipCannotBeChecked(bool managementEnabled, string problem)
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "rotation",
                LastOperationStatus = Cod4xPluginOperationStatus.Running
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "rotation",
                Action = Cod4xPluginOperationAction.Unload
            }
        });
        var journal = new Mock<IPluginCredentialJournal>(MockBehavior.Strict);
        if (problem == "lookup")
        {
            journal.Setup(x => x.ExistsAsync(_serverId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("Temporary storage failure."));
        }
        else
        {
            journal.Setup(x => x.ExistsAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            journal.Setup(x => x.TryAcquireAsync(_serverId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((IPluginCredentialJournalLease?)null);
        }
        var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
        var rotation = new CoD4xPluginCredentialRotation(new CoD4xPluginCredentialOptions { Enabled = managementEnabled },
            journal.Object, subscriptions.Object, NullLogger<CoD4xPluginCredentialRotation>.Instance);

        await CreateService(rotation: rotation).ExecuteAsync(CreateContext());

        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        subscriptions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ExecuteAsync_UnloadWaitsWhenConfiguredCredentialManagementIsUnavailable()
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "rotation",
                LastOperationStatus = Cod4xPluginOperationStatus.Running
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "rotation",
                Action = Cod4xPluginOperationAction.Unload
            }
        });
        var overrides = new Dictionary<string, string?>
        {
            [$"{CoD4xPluginCredentialOptions.SectionName}:Enabled"] = "true"
        };

        await CreateService(configurationOverrides: overrides).ExecuteAsync(CreateContext());

        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(Cod4xPluginOperationAction.Install)]
    [InlineData(Cod4xPluginOperationAction.Rollback)]
    public async Task ExecuteAsync_RotationRejectsLegacyTargetsBeforeMutation(Cod4xPluginOperationAction action)
    {
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "v0.5.1", PreviousKnownGoodVersion = "v0.4.1" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "legacy-rotation",
                Action = action,
                TargetVersion = action == Cod4xPluginOperationAction.Install ? "v0.4.1" : null,
                ExtensionData = new Dictionary<string, JsonElement> { ["artifactPath"] = ToJsonElement(Path.Combine(TrustedArtifactRoot, "legacy.so")) }
            }
        };
        SetupConfiguration(settings);
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();
        rotation.SetupGet(x => x.Enabled).Returns(true);
        rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), true))
            .ReturnsAsync(PluginCredentialRotationResult.InvalidRequest);

        await CreateService(rotation: rotation.Object).ExecuteAsync(CreateContext());

        Assert.Contains("0.5", GetPersistedSettings().RuntimeState?.LastError ?? string.Empty);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        rotation.Verify(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), true), Times.Once);
    }

    [Theory]
    [InlineData("unloaded", true)]
    [InlineData("outage", false)]
    [InlineData("missing-receipt", false)]
    public async Task ExecuteAsync_PendingRotationRecoversOnlyConfirmedPluginDrift(string state, bool expectReload)
    {
        var artifact = CreateTemporaryArtifact(".so");
        var rotationId = Guid.NewGuid();
        const string key = "same-staged-key";
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            PluginRootDirectory = "/plugins",
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "v0.5.1" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "pending-rotation",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.5.1",
                ExtensionData = new Dictionary<string, JsonElement> { ["artifactPath"] = ToJsonElement(artifact) }
            }
        });
        _mockCoD4xRconApi.SetupSequence(x => x.PluginInfo(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(state switch
            {
                "outage" => new ApiResult<string>(HttpStatusCode.ServiceUnavailable),
                "unloaded" => SuccessResult("Total of 0 loaded plugins."),
                _ => SuccessResult("portal-cod4x-plugin version 0.5.1")
            })
            .ReturnsAsync(SuccessResult("portal-cod4x-plugin version 0.5.1"));
        _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SuccessResult(GuardedRulesHealth("0.5.1")));
        string? generated = null;
        _mockRemoteFileClient.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (Stream stream, string path, CancellationToken token) =>
            {
                if (path.EndsWith("portal-cod4x-plugin.config.json", StringComparison.Ordinal))
                {
                    using var reader = new StreamReader(stream, leaveOpen: true);
                    generated = await reader.ReadToEndAsync(token);
                }
            });
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();
        rotation.SetupGet(x => x.Enabled).Returns(true);
        rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns(async (Guid _, string _, string _, Func<PluginCredentialCandidate, CancellationToken, Task<string?>> _,
                Func<PluginCredentialCandidate, CancellationToken, Task<string?>> verify, CancellationToken token, string? _, bool _) =>
            {
                Assert.NotNull(await verify(new PluginCredentialCandidate(key, rotationId), token));
                return PluginCredentialRotationResult.Pending;
            });
        try
        {
            await CreateService(rotation: rotation.Object).ExecuteAsync(CreateContext());

            Assert.NotNull(GetPersistedSettings().OperationRequest);
            _mockCoD4xRconApi.Verify(x => x.LoadPlugin(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()),
                expectReload ? Times.Once() : Times.Never());
            if (expectReload)
            {
                using var config = JsonDocument.Parse(Assert.IsType<string>(generated));
                Assert.Equal(key, config.RootElement.GetProperty("ingestSubscriptionKey").GetString());
                Assert.Equal(rotationId.ToString("D"), config.RootElement.GetProperty("credentialRotationId").GetString());
            }
            else
            {
                Assert.Null(generated);
            }
        }
        finally
        {
            TryDeleteFile(artifact);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DisabledManagementCannotFallBackToSharedKeyOnMigratedServer()
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "migrated-install",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.5.1"
            }
        });
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();
        rotation.Setup(x => x.HasJournalAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await CreateService(rotation: rotation.Object).ExecuteAsync(CreateContext());

        Assert.NotNull(GetPersistedSettings().OperationRequest);
        Assert.Equal(Cod4xPluginOperationStatus.Running, GetPersistedSettings().RuntimeState?.LastOperationStatus);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_DisabledJournalLookupFailureRetainsAndResumesOperation()
    {
        var current = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "lookup-retry",
                LastOperationStatus = Cod4xPluginOperationStatus.Running
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "lookup-retry",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.5.1"
            }
        };
        _mockGameServerConfigurationsApi.Setup(x => x.GetConfigurations(_serverId, It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(BuildConfigurationsResult(current)));
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => current = DeserializeSettings(dto.Configuration))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();
        rotation.Setup(x => x.HasJournalAsync(_serverId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Temporary storage failure."));
        rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .ReturnsAsync(PluginCredentialRotationResult.Complete);
        var service = CreateService(rotation: rotation.Object);

        await service.ExecuteAsync(CreateContext());

        Assert.Equal("lookup-retry", current.OperationRequest?.OperationId);
        Assert.Equal(Cod4xPluginOperationStatus.Running, current.RuntimeState!.LastOperationStatus);
        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCoD4xRconApi.Verify(x => x.UnloadPlugin(It.IsAny<Guid>(), It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(_logger.Entries, entry => entry.Message.Contains("Unable to check the credential journal", StringComparison.Ordinal));

        rotation.SetupGet(x => x.Enabled).Returns(true);
        await service.ExecuteAsync(CreateContext());

        Assert.Null(current.OperationRequest);
        Assert.Equal(Cod4xPluginOperationStatus.Succeeded, current.RuntimeState.LastOperationStatus);
    }

    [Fact]
    public async Task ExecuteAsync_DisabledManagementRetainsAndResumesTheSamePendingOperation()
    {
        var current = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                LastOperationId = "interrupted",
                LastOperationStatus = Cod4xPluginOperationStatus.Running
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "interrupted",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.5.1"
            }
        };
        _mockGameServerConfigurationsApi.Setup(x => x.GetConfigurations(_serverId, It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(BuildConfigurationsResult(current)));
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => current = DeserializeSettings(dto.Configuration))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();
        rotation.Setup(x => x.HasJournalAsync(_serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .ReturnsAsync(PluginCredentialRotationResult.Complete);
        var service = CreateService(rotation: rotation.Object);

        await service.ExecuteAsync(CreateContext());
        await service.ExecuteAsync(CreateContext());

        Assert.Equal("interrupted", current.OperationRequest?.OperationId);
        Assert.Equal(Cod4xPluginOperationStatus.Running, current.RuntimeState!.LastOperationStatus);
        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
        rotation.SetupGet(x => x.Enabled).Returns(true);
        await service.ExecuteAsync(CreateContext());

        Assert.Null(current.OperationRequest);
        Assert.Equal(Cod4xPluginOperationStatus.Succeeded, current.RuntimeState.LastOperationStatus);
        rotation.Verify(x => x.ExecuteAsync(_serverId, "interrupted", "v0.5.1",
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Once);
    }

    [Theory]
    [InlineData("v0.5.1+build")]
    [InlineData("v0.5.1-bad suffix")]
    [InlineData("overlong")]
    public async Task ExecuteAsync_InvalidRotationTargetCannotStageCredentials(string target)
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "invalid-version",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = target == "overlong" ? "v0.5.1-" + new string('a', Cod4xPluginSettingsConstants.MaxVersionLength) : target
            }
        });
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();
        rotation.SetupGet(x => x.Enabled).Returns(true);
        rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), true))
            .ReturnsAsync(PluginCredentialRotationResult.InvalidRequest);

        await CreateService(rotation: rotation.Object).ExecuteAsync(CreateContext());

        Assert.Equal(Cod4xPluginOperationStatus.Failed, GetPersistedSettings().RuntimeState?.LastOperationStatus);
        rotation.Verify(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), true), Times.Once);
        _mockRemoteFileClient.Verify(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_CompletedRotationPreservesANewlyQueuedOperation()
    {
        SetupConfiguration(new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "finishing-install",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.5.1",
                ExtensionData = new Dictionary<string, JsonElement>
                {
                    ["healthReportChannel"] = ToJsonElement("rotation-health"),
                    ["rollout"] = ToJsonElement(new { rolloutStage = "canary", rolloutApproved = true, canaryHealthy = true })
                }
            }
        });
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();
        rotation.SetupGet(x => x.Enabled).Returns(true);
        rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns(() =>
            {
                SetupConfiguration(new Cod4xPluginSettingsDocument
                {
                    Enabled = true,
                    OperationRequest = new Cod4xPluginOperationRequest
                    {
                        OperationId = "new-install",
                        Action = Cod4xPluginOperationAction.Install,
                        TargetVersion = "v0.5.2"
                    }
                });
                return Task.FromResult(PluginCredentialRotationResult.Complete);
            });

        await CreateService(rotation: rotation.Object).ExecuteAsync(CreateContext());

        var persisted = GetPersistedSettings();
        Assert.Equal("new-install", persisted.OperationRequest?.OperationId);
        Assert.Equal("v0.5.1", persisted.RuntimeState?.CurrentVersion);
        Assert.Equal(Cod4xPluginOperationStatus.Succeeded, persisted.RuntimeState?.LastOperationStatus);
        Assert.Equal("canary", persisted.ExtensionData!["rollout"].GetProperty("rolloutStage").GetString());
        Assert.True(persisted.ExtensionData["rolloutEvaluation"].GetProperty("rolloutGatePassed").GetBoolean());
        Assert.Equal("rotation-health", persisted.ExtensionData["healthReportChannel"].GetString());
        Assert.Equal("canary", persisted.RuntimeState!.ExtensionData!["healthReport"].GetProperty("RolloutStage").GetString());
        Assert.True(persisted.RuntimeState.ExtensionData["healthReport"].GetProperty("RolloutGatePassed").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RepeatedPendingTicksWriteRunningOnceAndMergeTerminalState(bool fail)
    {
        var current = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            PluginRootDirectory = "/initial",
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "v0.4.1" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "pending-install",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.5.1"
            }
        };
        _mockGameServerConfigurationsApi.Setup(x => x.GetConfigurations(_serverId, It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(BuildConfigurationsResult(current)));
        _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => current = DeserializeSettings(dto.Configuration))
            .ReturnsAsync(new ApiResult(HttpStatusCode.OK));
        var rotation = new Mock<ICoD4xPluginCredentialRotation>();
        rotation.SetupGet(x => x.Enabled).Returns(true);
        rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .ReturnsAsync(PluginCredentialRotationResult.Pending);
        var service = CreateService(rotation: rotation.Object);

        await service.ExecuteAsync(CreateContext());
        var startedAt = current.RuntimeState!.LastOperationUtc;
        current.PluginRootDirectory = "/operator-edit";
        current.ExtensionData = new Dictionary<string, JsonElement> { ["operatorSetting"] = ToJsonElement("keep") };
        await service.ExecuteAsync(CreateContext());
        await service.ExecuteAsync(CreateContext());

        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(startedAt, current.RuntimeState.LastOperationUtc);
        Assert.Equal(Cod4xPluginOperationStatus.Running, current.RuntimeState.LastOperationStatus);

        rotation.Setup(x => x.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(),
            It.IsAny<Func<PluginCredentialCandidate, CancellationToken, Task<string?>>>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns(() =>
            {
                current.OperationRequest = new Cod4xPluginOperationRequest
                {
                    OperationId = "new-request",
                    Action = Cod4xPluginOperationAction.Install,
                    TargetVersion = "v0.5.2"
                };
                return fail
                    ? Task.FromException<PluginCredentialRotationResult>(new PluginCredentialConflictException("Observed credential conflict."))
                    : Task.FromResult(PluginCredentialRotationResult.Complete);
            });
        await service.ExecuteAsync(CreateContext());

        _mockGameServerConfigurationsApi.Verify(x => x.UpsertConfiguration(_serverId, Cod4xPluginSettingsConstants.Namespace,
            It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Equal("/operator-edit", current.PluginRootDirectory);
        Assert.Equal("keep", current.ExtensionData!["operatorSetting"].GetString());
        Assert.Equal("new-request", current.OperationRequest?.OperationId);
        Assert.Equal(fail ? Cod4xPluginOperationStatus.Failed : Cod4xPluginOperationStatus.Succeeded, current.RuntimeState!.LastOperationStatus);
        if (fail)
        {
            Assert.Equal("Observed credential conflict.", current.RuntimeState.LastError);
        }
    }

    [Fact]
    public async Task ExecuteAsync_InstallWithUnverifiedRulesHealth_DoesNotReportSuccess()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "0.2.35" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-rules-health",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "0.3.0",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };
        try
        {
            SetupConfiguration(settings);
            _mockCoD4xRconApi.Setup(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult("portal-cod4x-plugin version 0.3.0"));
            _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(_serverId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult("pluginVersion=0.3.0"));
            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            await CreateService().ExecuteAsync(CreateContext(), CancellationToken.None);

            var final = DeserializeSettings(persistedPayloads[^1].Configuration);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Contains("portalpluginhealth", final.RuntimeState.LastError);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    [Theory]
    [InlineData("Mismatch", "true", "true", "192.0.2.1", 28960)]
    [InlineData("Unverifiable", "true", "true", "192.0.2.1", 28960)]
    [InlineData("Unguarded", "false", "false", "192.0.2.1", 28960)]
    [InlineData("Matched", "true", "true", "192.0.2.1", 28960)]
    [InlineData("Matched", "true", "false", "192.0.2.2", 28960)]
    [InlineData("Matched", "true", "false", "192.0.2.1", 28961)]
    public async Task ExecuteAsync_InstallWithUnverifiedEndpointGuard_DoesNotReportSuccess(
        string guard, string configured, string blocked, string bindIp, int port)
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState { CurrentVersion = "0.3.5" },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-endpoint-health",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "v0.4.1",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };
        try
        {
            SetupConfiguration(settings);
            _mockCoD4xRconApi.Setup(x => x.PluginInfo(_serverId, It.IsAny<CoD4xPluginRequestDto>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult("Portal CoD4x plugin skeleton (v0.4.1)"));
            _mockCoD4xRconApi.Setup(x => x.PortalPluginHealth(_serverId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult(GuardedRulesHealth("0.4.1", guard, configured, blocked, bindIp, port)));
            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId, Cod4xPluginSettingsConstants.Namespace, It.IsAny<UpsertConfigurationDto>(), It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            await CreateService().ExecuteAsync(CreateContext(), CancellationToken.None);

            var final = DeserializeSettings(persistedPayloads[^1].Configuration);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Contains("endpoint guard", final.RuntimeState.LastError);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    private string RulesHealth(string version) =>
        $"pluginVersion={version.TrimStart('v', 'V')} loadedConfig=true gameServerId={_serverId:D} rulesProtocolVersion=1 nativeCapabilities=cod4x.player.drop,cod4x.chat.public,cod4x.chat.private";

    private string GuardedRulesHealth(
        string version,
        string guard = "Matched",
        string configured = "true",
        string blocked = "false",
        string bindIp = "192.0.2.1",
        int port = 28960) =>
        $"{RulesHealth(version)} endpointGuard={guard} endpointGuardConfigured={configured} outboundBlocked={blocked} expectedBindIp=\"{bindIp}\" expectedListenPort={port}";

    [Fact]
    public async Task ExecuteAsync_InstallWithEmptyPluginInfo_SetsFailedState()
    {
        var artifactPath = CreateTemporaryArtifact(".so");
        var settings = new Cod4xPluginSettingsDocument
        {
            SchemaVersion = Cod4xPluginSettingsConstants.SchemaVersion,
            Enabled = true,
            RuntimeState = new Cod4xPluginRuntimeState
            {
                CurrentVersion = "1.0.0"
            },
            OperationRequest = new Cod4xPluginOperationRequest
            {
                OperationId = "op-install-empty-plugin-info",
                Action = Cod4xPluginOperationAction.Install,
                TargetVersion = "1.2.3",
                RequestedBy = "tester",
                ExtensionData = CreateExtensionData("artifactPath", artifactPath)
            }
        };

        try
        {
            SetupConfiguration(settings);

            _mockCoD4xRconApi.Setup(x => x.PluginInfo(
                    _serverId,
                    It.IsAny<CoD4xPluginRequestDto>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(SuccessResult(string.Empty));

            var persistedPayloads = new List<UpsertConfigurationDto>();
            _mockGameServerConfigurationsApi.Setup(x => x.UpsertConfiguration(
                    _serverId,
                    Cod4xPluginSettingsConstants.Namespace,
                    It.IsAny<UpsertConfigurationDto>(),
                    It.IsAny<CancellationToken>()))
                .Callback<Guid, string, UpsertConfigurationDto, CancellationToken>((_, _, dto, _) => persistedPayloads.Add(dto))
                .ReturnsAsync(new ApiResult(HttpStatusCode.OK));

            var service = CreateService();
            await service.ExecuteAsync(CreateContext(), CancellationToken.None);

            Assert.True(persistedPayloads.Count >= 2);
            var final = DeserializeSettings(persistedPayloads[^1].Configuration);

            Assert.NotNull(final.RuntimeState);
            Assert.Equal(Cod4xPluginOperationStatus.Failed, final.RuntimeState!.LastOperationStatus);
            Assert.Equal("1.0.0", final.RuntimeState.CurrentVersion);
            Assert.Null(final.OperationRequest);
            Assert.Contains("did not return plugin info output", final.RuntimeState.LastError, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteFile(artifactPath);
        }
    }

    private Cod4xPluginSettingsDocument GetPersistedSettings()
    {
        var invocation = _mockGameServerConfigurationsApi.Invocations.Last(x => x.Method.Name == "UpsertConfiguration");
        var payload = Assert.IsType<UpsertConfigurationDto>(invocation.Arguments[2]);
        return Assert.IsType<Cod4xPluginSettingsDocument>(
            JsonSerializer.Deserialize<Cod4xPluginSettingsDocument>(payload.Configuration, JsonOptions));
    }

    private CoD4xPluginLifecycleService CreateService(
        Dictionary<string, string?>? configurationOverrides = null, ICoD4xPluginCredentialRotation? rotation = null)
    {
        var configurationValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["CoD4xPlugin:IngestBaseUrl"] = "https://portal-api.example.com/ingest",
            ["CoD4xPlugin:IngestSubscriptionKey"] = "unit-test-cod4x-plugin-subscription-key",
            ["CoD4xPlugin:RefreshIntervalSeconds"] = "120"
        };

        if (configurationOverrides is not null)
        {
            foreach (var (key, value) in configurationOverrides)
            {
                if (value is null)
                {
                    configurationValues.Remove(key);
                    continue;
                }

                configurationValues[key] = value;
            }
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configurationValues)
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(_mockRepositoryApiClient.Object);
        services.AddSingleton(_mockServersApiClient.Object);
        services.AddSingleton(_mockRemoteOpsSessionCoordinator.Object);
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<ILogger<CoD4xPluginLifecycleService>>(_logger);
        if (rotation is not null)
        {
            services.AddSingleton(rotation);
        }

        var serviceProvider = services.BuildServiceProvider();
        var scopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();
        return new CoD4xPluginLifecycleService(scopeFactory, _mockRemoteOpsSessionCoordinator.Object, configuration, _logger,
            DownloadTestArtifactAsync);
    }

    private Task<Stream> DownloadTestArtifactAsync(BlobClient blob, CancellationToken ct)
    {
        if (_openArtifactOverride is not null)
        {
            return _openArtifactOverride(blob, ct);
        }

        if (!_blobArtifacts.TryGetValue(blob.Name, out var bytes))
        {
            throw new RequestFailedException(404, "Test artifact not found.");
        }

        return Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
    }

    private static Cod4xPluginSettingsDocument CreateArtifactRequest(string path) => new()
    {
        Enabled = true,
        OperationRequest = new Cod4xPluginOperationRequest
        {
            OperationId = "test-artifact",
            Action = Cod4xPluginOperationAction.Install,
            TargetVersion = "1.2.3",
            ExtensionData = CreateExtensionData("artifactPath", path)
        }
    };

    private static string GetManagedArtifactPath(string version, string? root = null) =>
        Path.Combine(root ?? TrustedArtifactRoot, "releases", version, "linux", "x86", "portal-cod4x-plugin.so");

    private void SetupConfiguration(Cod4xPluginSettingsDocument settings, bool addArtifactMetadata = true)
    {
        var extensionData = settings.OperationRequest?.ExtensionData;
        if (addArtifactMetadata && extensionData is not null
            && extensionData.TryGetValue("artifactPath", out var pathElement)
            && pathElement.ValueKind == JsonValueKind.String
            && pathElement.GetString() is { } path && File.Exists(path))
        {
            var relativePath = Path.GetRelativePath(TrustedArtifactRoot, path);
            if (!relativePath.StartsWith("..", StringComparison.Ordinal))
            {
                var version = settings.OperationRequest!.Action == Cod4xPluginOperationAction.Rollback
                    ? settings.RuntimeState?.PreviousKnownGoodVersion
                    : settings.OperationRequest.TargetVersion;
                if (!string.IsNullOrWhiteSpace(version) && Path.GetExtension(path) == ".so")
                {
                    var blobPath = $"releases/{version}/linux/x86/portal-cod4x-plugin.so";
                    _blobArtifacts[blobPath] = File.ReadAllBytes(path);
                    extensionData["artifactPath"] = ToJsonElement(Path.Combine(TrustedArtifactRoot, blobPath.Replace('/', Path.DirectorySeparatorChar)));
                }
            }
            extensionData.TryAdd("artifactStorageAccountName", ToJsonElement("testartifacts"));
            extensionData.TryAdd("artifactContainerName", ToJsonElement("plugin-artifacts"));
        }

        _mockGameServerConfigurationsApi.Setup(x => x.GetConfigurations(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildConfigurationsResult(settings));
    }

    private void SetupServerPlatform(GameServerPlatform platform)
    {
        var server = new GameServerDto();
        typeof(GameServerDto).GetProperty(nameof(GameServerDto.GameServerId))!.SetValue(server, _serverId);
        typeof(GameServerDto).GetProperty(nameof(GameServerDto.Platform))!.SetValue(server, platform);
        _mockGameServersApi.Setup(x => x.GetGameServer(_serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<GameServerDto>(HttpStatusCode.OK, new ApiResponse<GameServerDto>(server)));
    }

    private static ApiResult<CollectionModel<ConfigurationDto>> BuildConfigurationsResult(Cod4xPluginSettingsDocument settings)
    {
        var configuration = JsonSerializer.Serialize(settings, JsonOptions);
        var dto = new ConfigurationDto();
        typeof(ConfigurationDto).GetProperty(nameof(ConfigurationDto.Namespace))!.SetValue(dto, Cod4xPluginSettingsConstants.Namespace);
        typeof(ConfigurationDto).GetProperty(nameof(ConfigurationDto.Configuration))!.SetValue(dto, configuration);

        return new ApiResult<CollectionModel<ConfigurationDto>>(
            HttpStatusCode.OK,
            new ApiResponse<CollectionModel<ConfigurationDto>>(new CollectionModel<ConfigurationDto>(new[] { dto })));
    }

    private void SetupGlobalCod4xCommandSettings(object settings)
    {
        var configuration = JsonSerializer.Serialize(settings);
        var dto = new ConfigurationDto();
        typeof(ConfigurationDto).GetProperty(nameof(ConfigurationDto.Namespace))!.SetValue(dto, Cod4xCommandSettingsConstants.Namespace);
        typeof(ConfigurationDto).GetProperty(nameof(ConfigurationDto.Configuration))!.SetValue(dto, configuration);

        _mockGlobalConfigurationsApi.Setup(x => x.GetConfiguration(
                Cod4xCommandSettingsConstants.Namespace,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<ConfigurationDto>(
                HttpStatusCode.OK,
                new ApiResponse<ConfigurationDto>(dto)));
    }

    private void SetupServerCod4xCommandSettings(object settings)
    {
        var configuration = JsonSerializer.Serialize(settings);
        var dto = new ConfigurationDto();
        typeof(ConfigurationDto).GetProperty(nameof(ConfigurationDto.Namespace))!.SetValue(dto, Cod4xCommandSettingsConstants.Namespace);
        typeof(ConfigurationDto).GetProperty(nameof(ConfigurationDto.Configuration))!.SetValue(dto, configuration);

        _mockGameServerConfigurationsApi.Setup(x => x.GetConfiguration(
                _serverId,
                Cod4xCommandSettingsConstants.Namespace,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<ConfigurationDto>(
                HttpStatusCode.OK,
                new ApiResponse<ConfigurationDto>(dto)));
    }

    private ServerContext CreateContext(string gameType = "CallOfDuty4x")
    {
        return new ServerContext
        {
            ServerId = _serverId,
            GameType = gameType,
            Title = "Test Server",
            FtpHostname = "ftp.example.com",
            FtpPort = 21,
            FtpUsername = "user",
            FtpPassword = "pass",
            LogFilePath = "/logs/games_mp.log",
            Hostname = "192.0.2.1",
            QueryPort = 28960,
            RconPassword = "secret",
            FtpEnabled = true,
            RconEnabled = true,
            BanFileSyncEnabled = false,
            BanFileRootPath = "/",
            ConfigHash = "test-hash"
        };
    }

    private static ApiResult<string> SuccessResult(string value)
    {
        return new ApiResult<string>(
            HttpStatusCode.OK,
            new ApiResponse<string>(value));
    }

    private static ApiResult<string> FailureResult(HttpStatusCode statusCode, string code, string message)
    {
        return new ApiResult<string>(
            statusCode,
            new ApiResponse<string>(new ApiError(code, message)));
    }

    private static ApiResult<ConfigurationDto> CreateNotFoundConfigurationResult()
    {
        return new ApiResult<ConfigurationDto>(
            HttpStatusCode.NotFound,
            new ApiResponse<ConfigurationDto>(new ApiError("NOT_FOUND", "Not found")));
    }

    private static Cod4xPluginSettingsDocument DeserializeSettings(string payload)
    {
        var result = JsonSerializer.Deserialize<Cod4xPluginSettingsDocument>(payload, JsonOptions);
        Assert.NotNull(result);
        return result;
    }

    private static Dictionary<string, JsonElement> CreateExtensionData(string key, string value)
    {
        return new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
        {
            [key] = ToJsonElement(value)
        };
    }

    private static JsonElement ToJsonElement<T>(T value)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return document.RootElement.Clone();
    }

    private static string CreateTemporaryArtifact(string extension)
    {
        Directory.CreateDirectory(TrustedArtifactRoot);
        var path = Path.Combine(TrustedArtifactRoot, $"portal-cod4x-plugin-test-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, "binary-content");
        return path;
    }

    private static string CreateArtifactOutsideTrustedRoot(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"portal-cod4x-plugin-outside-root-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, "binary-content");
        return path;
    }

    private static void TryDeleteFile(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private sealed class TrackingArtifactStream(byte[] content) : MemoryStream(content, writable: false)
    {
        public int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += count;
            return count;
        }
    }

    private sealed class InterruptingArtifactStream(CancellationTokenSource? cancellation = null, bool httpFailure = false)
        : MemoryStream(Encoding.UTF8.GetBytes("partial"), writable: false)
    {
        private bool _read;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_read)
            {
                _read = true;
                return base.ReadAsync(buffer, cancellationToken);
            }

            cancellation?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            if (httpFailure)
            {
                throw new HttpRequestException("Download interrupted");
            }
            throw new IOException("Download interrupted");
        }
    }

    private sealed class TestLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}

[CollectionDefinition("CoD4xPluginLifecycleServiceTestsCollection", DisableParallelization = true)]
public sealed class CoD4xPluginLifecycleServiceTestsCollectionDefinition;
