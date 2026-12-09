using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Polly;

using XtremeIdiots.Portal.Server.Agent.App.Agents;
using XtremeIdiots.Portal.Server.Agent.App.BanFiles;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.BanFiles;

public sealed class RemoteOpsSessionCoordinatorTests
{
    [Fact]
    public async Task ExecuteAsync_ReusesClientUntilServerSessionClosesThenReconnects()
    {
        var context = CreateContext();
        var firstClient = CreateClient();
        var secondClient = CreateClient();
        var clients = new Queue<IRemoteFileClient>([firstClient.Object, secondClient.Object]);
        var factory = new Mock<IRemoteFileClientFactory>();
        factory.Setup(f => f.Create(context)).Returns(() => clients.Dequeue());
        var options = new RemoteOpsSessionOptions();

        await using (var coordinator = CreateCoordinator(factory, options))
        {
            Assert.True(await coordinator.ExecuteAsync(context,
                (client, _) => Task.FromResult(ReferenceEquals(client, firstClient.Object))));
            Assert.True(await coordinator.ExecuteAsync(context,
                (client, _) => Task.FromResult(ReferenceEquals(client, firstClient.Object))));

            await coordinator.CloseServerSessionAsync(context.ServerId);

            Assert.True(await coordinator.ExecuteAsync(context,
                (client, _) => Task.FromResult(ReferenceEquals(client, secondClient.Object))));
        }

        firstClient.Verify(c => c.ConnectAsync(It.IsAny<CancellationToken>()), Times.Once);
        firstClient.Verify(c => c.DisconnectAsync(It.IsAny<CancellationToken>()), Times.Once);
        firstClient.Verify(c => c.DisposeAsync(), Times.Once);
        secondClient.Verify(c => c.ConnectAsync(It.IsAny<CancellationToken>()), Times.Once);
        secondClient.Verify(c => c.DisconnectAsync(It.IsAny<CancellationToken>()), Times.Once);
        secondClient.Verify(c => c.DisposeAsync(), Times.Once);
        factory.Verify(f => f.Create(context), Times.Exactly(2));
    }

    [Fact]
    public async Task ExecuteAsync_WhenOperationFailsDisposesSessionBeforeNextOperation()
    {
        var context = CreateContext();
        var failedClient = CreateClient();
        var retryClient = CreateClient();
        var clients = new Queue<IRemoteFileClient>([failedClient.Object, retryClient.Object]);
        var factory = new Mock<IRemoteFileClientFactory>();
        factory.Setup(f => f.Create(context)).Returns(() => clients.Dequeue());

        await using (var coordinator = CreateCoordinator(factory, new RemoteOpsSessionOptions()))
        {
            await Assert.ThrowsAsync<IOException>(() => coordinator.ExecuteAsync(
                context, (_, _) => Task.FromException(new IOException("operation failed"))));

            Assert.Equal("recovered", await coordinator.ExecuteAsync(context,
                (_, _) => Task.FromResult("recovered")));
        }

        failedClient.Verify(c => c.ConnectAsync(It.IsAny<CancellationToken>()), Times.Once);
        failedClient.Verify(c => c.DisconnectAsync(It.IsAny<CancellationToken>()), Times.Once);
        failedClient.Verify(c => c.DisposeAsync(), Times.Once);
        retryClient.Verify(c => c.ConnectAsync(It.IsAny<CancellationToken>()), Times.Once);
        retryClient.Verify(c => c.DisconnectAsync(It.IsAny<CancellationToken>()), Times.Once);
        retryClient.Verify(c => c.DisposeAsync(), Times.Once);
        factory.Verify(f => f.Create(context), Times.Exactly(2));
    }

    private static Mock<IRemoteFileClient> CreateClient()
    {
        var client = new Mock<IRemoteFileClient>();
        client.Setup(c => c.ConnectAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        client.Setup(c => c.DisconnectAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return client;
    }

    private static RemoteOpsSessionCoordinator CreateCoordinator(
        Mock<IRemoteFileClientFactory> factory,
        RemoteOpsSessionOptions options)
    {
        var policies = new Mock<IRemoteOpsSessionPolicies>();
        policies.SetupGet(p => p.ConnectPipeline).Returns(ResiliencePipeline.Empty);
        return new RemoteOpsSessionCoordinator(factory.Object, policies.Object, options,
            NullLogger<RemoteOpsSessionCoordinator>.Instance);
    }

    private static ServerContext CreateContext()
        => new()
        {
            ServerId = Guid.NewGuid(),
            GameType = "CallOfDuty4",
            Title = "Remote operations session test",
            FtpHostname = "ftp.example.com",
            FtpPort = 21,
            FtpUsername = "user",
            FtpPassword = "password",
            LogFilePath = "/logs/games_mp.log",
            Hostname = "game.example.com",
            QueryPort = 28960,
            RconPassword = "password",
            FtpEnabled = true,
            RconEnabled = true,
            BanFileSyncEnabled = true,
            BanFileRootPath = "/",
            ConfigHash = "remote-ops-session-test"
        };
}
