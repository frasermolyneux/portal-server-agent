using System.Text.Json;

using Azure.Messaging.ServiceBus;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using XtremeIdiots.Portal.Server.Agent.App.Parsing;
using XtremeIdiots.Portal.Server.Agent.App.Publishing;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Publishing;

public class ServiceBusEventPublisherTests : IAsyncLifetime, IAsyncDisposable
{
    private static readonly Guid ServerId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private const string GameType = "CallOfDuty4";
    private const long SequenceId = 42;

    private readonly Mock<ServiceBusClient> _clientMock;
    private readonly Mock<ServiceBusSender> _senderMock;
    private readonly ServiceBusEventPublisher _publisher;
    private Task? _disposeTask;

    public ServiceBusEventPublisherTests()
    {
        _clientMock = new Mock<ServiceBusClient>();
        _senderMock = new Mock<ServiceBusSender>();

        _clientMock
            .Setup(c => c.CreateSender(It.IsAny<string>()))
            .Returns(_senderMock.Object);

        _publisher = new ServiceBusEventPublisher(
            _clientMock.Object,
            NullLogger<ServiceBusEventPublisher>.Instance);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => ((IAsyncDisposable)this).DisposeAsync().AsTask();

    ValueTask IAsyncDisposable.DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return new(_disposeTask ??= _publisher.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task PublishAsync_PlayerConnected_SendsToCorrectQueue()
    {
        var gameEvent = new PlayerConnectedEvent
        {
            Timestamp = DateTime.UtcNow,
            PlayerGuid = "abc123",
            Username = "TestPlayer",
            SlotId = 1
        };

        await _publisher.PublishAsync(gameEvent, ServerId, GameType, SequenceId);

        _clientMock.Verify(c => c.CreateSender("player-connected"), Times.Once);
        _senderMock.Verify(s => s.SendMessageAsync(
            It.IsAny<ServiceBusMessage>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublishAsync_PlayerDisconnected_SendsToCorrectQueue()
    {
        var gameEvent = new PlayerDisconnectedEvent
        {
            Timestamp = DateTime.UtcNow,
            PlayerGuid = "abc123",
            Username = "TestPlayer",
            SlotId = 1
        };

        await _publisher.PublishAsync(gameEvent, ServerId, GameType, SequenceId);

        _clientMock.Verify(c => c.CreateSender("player-disconnected"), Times.Once);
        _senderMock.Verify(s => s.SendMessageAsync(
            It.IsAny<ServiceBusMessage>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PublishAsync_ConnectionEvents_SerializeCorrelation()
    {
        var messages = new List<ServiceBusMessage>();
        _senderMock.Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((message, _) => messages.Add(message))
            .Returns(Task.CompletedTask);
        var connectionId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        GameEvent[] events =
        [
            new PlayerConnectedEvent { Timestamp = DateTime.UtcNow, PlayerGuid = "one", Username = "Alice", SlotId = 2, ConnectionId = connectionId },
            new PlayerIpResolvedEvent { Timestamp = DateTime.UtcNow, PlayerGuid = "one", IpAddress = "1.2.3.4", SlotId = 2, ConnectionId = connectionId },
            new PlayerDisconnectedEvent { Timestamp = DateTime.UtcNow, PlayerGuid = "one", Username = "Alice", SlotId = 2, ConnectionId = connectionId, ProducerInstanceId = instanceId, ProducerStartedAtUtc = started }
        ];

        foreach (var item in events)
        {
            await _publisher.PublishAsync(item, ServerId, GameType, SequenceId);
        }

        Assert.Equal(3, messages.Count);
        foreach (var message in messages)
        {
            using var json = JsonDocument.Parse(message.Body.ToString());
            Assert.Equal(connectionId, json.RootElement.GetProperty("connectionId").GetGuid());
            Assert.Equal(2, json.RootElement.GetProperty("slotId").GetInt32());
        }
        using var disconnected = JsonDocument.Parse(messages[2].Body.ToString());
        var root = disconnected.RootElement;
        Assert.Equal(JsonValueKind.Null, root.GetProperty("connectionGeneration").ValueKind);
        Assert.NotEqual(Guid.Empty, root.GetProperty("snapshotId").GetGuid());
        Assert.Equal((ulong)SequenceId, root.GetProperty("sequence").GetUInt64());
        Assert.Equal(instanceId, root.GetProperty("runtime").GetProperty("instanceId").GetGuid());
        Assert.Equal(started, root.GetProperty("runtime").GetProperty("startedAtUtc").GetDateTimeOffset());
    }

    [Fact]
    public async Task PublishAsync_RuleTriggers_KeepObservationAndReportActualRuntime()
    {
        var messages = new List<ServiceBusMessage>();
        _senderMock.Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((message, _) => messages.Add(message))
            .Returns(Task.CompletedTask);
        var connect = new PlayerConnectedEvent { Timestamp = DateTime.UtcNow, PlayerGuid = "one", Username = "Alice", SlotId = 2 };
        var ip = new PlayerIpResolvedEvent { Timestamp = DateTime.UtcNow, PlayerGuid = "one", IpAddress = "1.2.3.4", SlotId = 2 };

        await _publisher.PublishAsync(connect, ServerId, GameType, 1);
        await _publisher.PublishAsync(connect with { ConnectionId = Guid.NewGuid() }, ServerId, GameType, 2);
        await _publisher.PublishAsync(ip, ServerId, GameType, 3);

        Assert.NotEqual(connect.ObservationId, ip.ObservationId);
        Assert.Equal(3, messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            using var json = JsonDocument.Parse(messages[i].Body.ToString());
            var root = json.RootElement;
            Assert.Equal(i < 2 ? connect.ObservationId : ip.ObservationId, root.GetProperty("observationId").GetGuid());
            Assert.False(root.GetProperty("rulesEvaluatedByPlugin").GetBoolean());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("connectionGeneration").ValueKind);
            var runtime = root.GetProperty("runtime");
            Assert.Equal("server-agent", runtime.GetProperty("id").GetString());
            Assert.False(string.IsNullOrWhiteSpace(runtime.GetProperty("version").GetString()));
            Assert.Equal(1, runtime.GetProperty("protocolVersion").GetInt32());
            Assert.Empty(runtime.GetProperty("capabilities").EnumerateArray());
        }
    }

    [Fact]
    public async Task PublishAsync_ChatMessage_SerializesCorrectJson()
    {
        ServiceBusMessage? captured = null;
        _senderMock
            .Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((msg, _) => captured = msg)
            .Returns(Task.CompletedTask);

        var gameEvent = new ChatMessageEvent
        {
            Timestamp = new DateTime(2025, 1, 15, 12, 0, 0, DateTimeKind.Utc),
            PlayerGuid = "guid456",
            Username = "Chatter",
            SlotId = 7,
            Message = "Hello world",
            IsTeamChat = true
        };

        await _publisher.PublishAsync(gameEvent, ServerId, GameType, SequenceId);

        Assert.NotNull(captured);
        var json = captured!.Body.ToString();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("guid456", root.GetProperty("playerGuid").GetString());
        Assert.Equal("Chatter", root.GetProperty("username").GetString());
        Assert.Equal(7, root.GetProperty("slotId").GetInt32());
        Assert.Equal("Hello world", root.GetProperty("message").GetString());
        Assert.Equal("Team", root.GetProperty("type").GetString());
        Assert.Equal(ServerId, root.GetProperty("serverId").GetGuid());
        Assert.Equal(GameType, root.GetProperty("gameType").GetString());
        Assert.Equal(SequenceId, root.GetProperty("sequenceId").GetInt64());
        Assert.Equal(gameEvent.OccurrenceId, root.GetProperty("occurrenceId").GetGuid());
        Assert.Equal($"{ServerId}-{gameEvent.OccurrenceId}", captured.MessageId);
    }

    [Fact]
    public async Task PublishAsync_ChatMessage_AllChat_TypeIsAll()
    {
        ServiceBusMessage? captured = null;
        _senderMock
            .Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((msg, _) => captured = msg)
            .Returns(Task.CompletedTask);

        var gameEvent = new ChatMessageEvent
        {
            Timestamp = DateTime.UtcNow,
            PlayerGuid = "guid456",
            Username = "Chatter",
            SlotId = 4,
            Message = "Hi",
            IsTeamChat = false
        };

        await _publisher.PublishAsync(gameEvent, ServerId, GameType, SequenceId);

        Assert.NotNull(captured);
        var json = captured!.Body.ToString();
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("All", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(4, doc.RootElement.GetProperty("slotId").GetInt32());
    }

    [Fact]
    public async Task PublishAsync_ChatRetryPreservesCaptureIdWhileRecaptureUsesDifferentId()
    {
        var messages = new List<ServiceBusMessage>();
        _senderMock.Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((message, _) => messages.Add(message))
            .Returns(() => messages.Count == 1
                ? Task.FromException(new TimeoutException("Send outcome unknown"))
                : Task.CompletedTask);
        var first = new ChatMessageEvent
        {
            Timestamp = DateTime.UtcNow,
            PlayerGuid = "one",
            Username = "Alice",
            SlotId = 2,
            Message = "hello",
            IsTeamChat = false
        };
        var recaptured = new ChatMessageEvent
        {
            Timestamp = first.Timestamp,
            PlayerGuid = first.PlayerGuid,
            Username = first.Username,
            SlotId = first.SlotId,
            Message = first.Message,
            IsTeamChat = first.IsTeamChat
        };

        await Assert.ThrowsAsync<TimeoutException>(() => _publisher.PublishAsync(first, ServerId, GameType, 1));
        await _publisher.PublishAsync(first with { ProducerInstanceId = Guid.NewGuid() }, ServerId, GameType, 2);
        await _publisher.PublishAsync(recaptured, ServerId, GameType, 3);

        Assert.Equal($"{ServerId}-{first.OccurrenceId}", messages[0].MessageId);
        Assert.Equal(messages[0].MessageId, messages[1].MessageId);
        Assert.NotEqual(messages[1].MessageId, messages[2].MessageId);
        using var originalBody = JsonDocument.Parse(messages[0].Body.ToString());
        using var retryBody = JsonDocument.Parse(messages[1].Body.ToString());
        using var recapturedBody = JsonDocument.Parse(messages[2].Body.ToString());
        Assert.Equal(first.OccurrenceId, originalBody.RootElement.GetProperty("occurrenceId").GetGuid());
        Assert.Equal(first.OccurrenceId, retryBody.RootElement.GetProperty("occurrenceId").GetGuid());
        Assert.Equal(recaptured.OccurrenceId, recapturedBody.RootElement.GetProperty("occurrenceId").GetGuid());
    }

    [Fact]
    public async Task PublishAsync_ChatMessageRejectsEmptyCaptureId()
    {
        var gameEvent = new ChatMessageEvent
        {
            Timestamp = DateTime.UtcNow,
            PlayerGuid = "one",
            Username = "Alice",
            SlotId = 2,
            Message = "hello",
            IsTeamChat = false,
            OccurrenceId = Guid.Empty
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => _publisher.PublishAsync(gameEvent, ServerId, GameType, SequenceId));
        _senderMock.Verify(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PublishAsync_MapChange_SerializesGameName()
    {
        ServiceBusMessage? captured = null;
        _senderMock
            .Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((msg, _) => captured = msg)
            .Returns(Task.CompletedTask);

        var gameEvent = new MapChangeEvent
        {
            Timestamp = DateTime.UtcNow,
            MapName = "mp_crossfire",
            GameType = "tdm"
        };

        await _publisher.PublishAsync(gameEvent, ServerId, GameType, SequenceId);

        _clientMock.Verify(c => c.CreateSender("map-change"), Times.Once);

        Assert.NotNull(captured);
        var json = captured!.Body.ToString();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("mp_crossfire", root.GetProperty("mapName").GetString());
        Assert.Equal("tdm", root.GetProperty("gameName").GetString());
    }

    [Fact]
    public async Task PublishAsync_UsesStableObservationIdForRetries()
    {
        ServiceBusMessage? captured = null;
        _senderMock
            .Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((msg, _) => captured = msg)
            .Returns(Task.CompletedTask);

        var gameEvent = new PlayerConnectedEvent
        {
            Timestamp = DateTime.UtcNow,
            PlayerGuid = "abc",
            Username = "Player",
            SlotId = 0
        };

        await _publisher.PublishAsync(gameEvent, ServerId, GameType, SequenceId);

        Assert.NotNull(captured);
        Assert.Equal($"{ServerId}-{gameEvent.ObservationId}", captured!.MessageId);
    }

    [Fact]
    public async Task PublishAsync_ObservationIdsSeparateRestartsAndPreserveRetries()
    {
        var messages = new List<ServiceBusMessage>();
        _senderMock.Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((message, _) => messages.Add(message))
            .Returns(Task.CompletedTask);
        var instance1 = Guid.NewGuid();
        var instance2 = Guid.NewGuid();
        var time = DateTime.UtcNow;
        var first = new PlayerIpResolvedEvent
        {
            Timestamp = time,
            PlayerGuid = "one",
            IpAddress = "1.2.3.4",
            SlotId = 1,
            ProducerInstanceId = instance1
        };
        var second = new PlayerIpResolvedEvent
        {
            Timestamp = time.AddSeconds(1),
            PlayerGuid = "two",
            IpAddress = "5.6.7.8",
            SlotId = 1,
            ProducerInstanceId = instance2
        };

        await _publisher.PublishAsync(first, ServerId, GameType, 2);
        await _publisher.PublishAsync(first, ServerId, GameType, 3);
        await _publisher.PublishAsync(second, ServerId, GameType, 2);

        Assert.Equal(messages[0].MessageId, messages[1].MessageId);
        Assert.NotEqual(messages[0].MessageId, messages[2].MessageId);
        using var firstBody = JsonDocument.Parse(messages[0].Body.ToString());
        using var retryBody = JsonDocument.Parse(messages[1].Body.ToString());
        Assert.Equal(firstBody.RootElement.GetProperty("observationId").GetGuid(), retryBody.RootElement.GetProperty("observationId").GetGuid());
        Assert.Equal(firstBody.RootElement.GetProperty("eventGeneratedUtc").GetDateTime(), retryBody.RootElement.GetProperty("eventGeneratedUtc").GetDateTime());
        Assert.Equal(firstBody.RootElement.GetProperty("playerGuid").GetString(), retryBody.RootElement.GetProperty("playerGuid").GetString());
        Assert.Equal(firstBody.RootElement.GetProperty("ipAddress").GetString(), retryBody.RootElement.GetProperty("ipAddress").GetString());
    }

    [Fact]
    public async Task PublishAsync_ConnectAndIpObservationsUseDistinctMessageIds()
    {
        var messages = new List<ServiceBusMessage>();
        _senderMock.Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((message, _) => messages.Add(message))
            .Returns(Task.CompletedTask);
        var connected = new PlayerConnectedEvent { Timestamp = DateTime.UtcNow, PlayerGuid = "one", Username = "one", SlotId = 1 };
        var resolved = new PlayerIpResolvedEvent { Timestamp = connected.Timestamp, PlayerGuid = "one", IpAddress = "1.2.3.4" };

        await _publisher.PublishAsync(connected, ServerId, GameType, 1);
        await _publisher.PublishAsync(resolved, ServerId, GameType, 1);

        Assert.NotEqual(messages[0].MessageId, messages[1].MessageId);
    }

    [Fact]
    public async Task PublishServerConnectedAsync_DistinctSendsDoNotReuseSequenceBasedIds()
    {
        var messages = new List<ServiceBusMessage>();
        _senderMock.Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((message, _) => messages.Add(message))
            .Returns(Task.CompletedTask);

        await _publisher.PublishServerConnectedAsync(ServerId, GameType, 1);
        await _publisher.PublishServerConnectedAsync(ServerId, GameType, 1);

        Assert.NotEqual(messages[0].MessageId, messages[1].MessageId);
    }

    [Fact]
    public async Task PublishAsync_RejectsEmptyObservationId()
    {
        var gameEvent = new PlayerIpResolvedEvent
        {
            Timestamp = DateTime.UtcNow,
            PlayerGuid = "one",
            IpAddress = "1.2.3.4",
            ObservationId = Guid.Empty
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => _publisher.PublishAsync(gameEvent, ServerId, GameType, SequenceId));
        _senderMock.Verify(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PublishAsync_SetsContentType()
    {
        ServiceBusMessage? captured = null;
        _senderMock
            .Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((msg, _) => captured = msg)
            .Returns(Task.CompletedTask);

        var gameEvent = new PlayerConnectedEvent
        {
            Timestamp = DateTime.UtcNow,
            PlayerGuid = "abc",
            Username = "Player",
            SlotId = 0
        };

        await _publisher.PublishAsync(gameEvent, ServerId, GameType, SequenceId);

        Assert.NotNull(captured);
        Assert.Equal("application/json", captured!.ContentType);
    }

    [Fact]
    public async Task PublishAsync_CachesSenders()
    {
        var event1 = new PlayerConnectedEvent
        {
            Timestamp = DateTime.UtcNow,
            PlayerGuid = "a",
            Username = "P1",
            SlotId = 0
        };
        var event2 = new PlayerConnectedEvent
        {
            Timestamp = DateTime.UtcNow,
            PlayerGuid = "b",
            Username = "P2",
            SlotId = 1
        };

        await _publisher.PublishAsync(event1, ServerId, GameType, 1);
        await _publisher.PublishAsync(event2, ServerId, GameType, 2);

        // CreateSender should be called only once for the same queue
        _clientMock.Verify(c => c.CreateSender("player-connected"), Times.Once);
        _senderMock.Verify(s => s.SendMessageAsync(
            It.IsAny<ServiceBusMessage>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task PublishServerStatusAsync_IncludesPlayerList()
    {
        ServiceBusMessage? captured = null;
        _senderMock
            .Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((msg, _) => captured = msg)
            .Returns(Task.CompletedTask);

        var players = new Dictionary<int, PlayerInfo>
        {
            [0] = new PlayerInfo
            {
                Guid = "p1guid",
                Name = "Player1",
                SlotId = 0,
                ConnectedAt = DateTime.UtcNow.AddMinutes(-10)
            },
            [1] = new PlayerInfo
            {
                Guid = "p2guid",
                Name = "Player2",
                SlotId = 1,
                ConnectedAt = DateTime.UtcNow.AddMinutes(-5)
            }
        };

        await _publisher.PublishServerStatusAsync(
            ServerId, GameType, SequenceId, "mp_crash", "tdm", players,
            "My Test Server", "mods/mymod", 24);

        _clientMock.Verify(c => c.CreateSender("server-status"), Times.Once);

        Assert.NotNull(captured);
        var json = captured!.Body.ToString();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("mp_crash", root.GetProperty("mapName").GetString());
        Assert.Equal("tdm", root.GetProperty("gameName").GetString());
        Assert.Equal(2, root.GetProperty("playerCount").GetInt32());

        var playersArray = root.GetProperty("players");
        Assert.Equal(2, playersArray.GetArrayLength());

        var first = playersArray[0];
        Assert.Equal("p1guid", first.GetProperty("playerGuid").GetString());
        Assert.Equal("Player1", first.GetProperty("username").GetString());
        Assert.Equal(0, first.GetProperty("slotId").GetInt32());
    }

    [Fact]
    public async Task PublishServerStatusAsync_ReportsOnlyProvenConnectionIds()
    {
        ServiceBusMessage? captured = null;
        _senderMock.Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((message, _) => captured = message)
            .Returns(Task.CompletedTask);
        var players = new Dictionary<int, PlayerInfo>
        {
            [1] = new() { Guid = "one", Name = "One", SlotId = 1, ConnectedAt = DateTime.UtcNow },
            [2] = new() { Guid = "two", Name = "Two", SlotId = 2, ConnectedAt = DateTime.UtcNow }
        };
        var instanceId = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        var connectionId = Guid.NewGuid();
        var snapshot = new AgentConnectionSnapshot(instanceId, started, new Dictionary<int, Guid> { [1] = connectionId });

        await _publisher.PublishServerStatusAsync(ServerId, GameType, SequenceId, "map", "game", players, null, null, null, snapshot);

        Assert.NotNull(captured);
        using var doc = JsonDocument.Parse(captured.Body.ToString());
        var root = doc.RootElement;
        Assert.NotEqual(Guid.Empty, root.GetProperty("snapshotId").GetGuid());
        Assert.Equal((ulong)SequenceId, root.GetProperty("sequence").GetUInt64());
        Assert.Equal(instanceId, root.GetProperty("runtime").GetProperty("instanceId").GetGuid());
        Assert.Equal(started, root.GetProperty("runtime").GetProperty("startedAtUtc").GetDateTimeOffset());
        var entries = root.GetProperty("players");
        Assert.Equal("Connected", entries[0].GetProperty("state").GetString());
        Assert.Equal(connectionId, entries[0].GetProperty("connectionId").GetGuid());
        Assert.Equal(JsonValueKind.Null, entries[0].GetProperty("connectionGeneration").ValueKind);
        Assert.Equal("Unknown", entries[1].GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, entries[1].GetProperty("connectionId").ValueKind);
        Assert.Equal(JsonValueKind.Null, entries[1].GetProperty("connectionGeneration").ValueKind);
    }

    [Fact]
    public async Task PublishServerConnectedAsync_SendsToCorrectQueue()
    {
        ServiceBusMessage? captured = null;
        _senderMock
            .Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((msg, _) => captured = msg)
            .Returns(Task.CompletedTask);

        await _publisher.PublishServerConnectedAsync(ServerId, GameType, SequenceId);

        _clientMock.Verify(c => c.CreateSender("server-connected"), Times.Once);

        Assert.NotNull(captured);
        var json = captured!.Body.ToString();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(ServerId, root.GetProperty("serverId").GetGuid());
        Assert.Equal(GameType, root.GetProperty("gameType").GetString());
        Assert.Equal(SequenceId, root.GetProperty("sequenceId").GetInt64());
    }

    [Fact]
    public async Task PublishBanAppliedAsync_SendsToCorrectQueueAndPayload()
    {
        ServiceBusMessage? captured = null;
        _senderMock
            .Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((msg, _) => captured = msg)
            .Returns(Task.CompletedTask);

        var expiresUtc = new DateTime(2026, 7, 3, 12, 0, 0, DateTimeKind.Utc);

        await _publisher.PublishBanAppliedAsync(
            ServerId,
            GameType,
            SequenceId,
            "guid-ban-1",
            "Player One",
            true,
            expiresUtc,
            "Portal",
            "Manual moderation",
            "corr-1");

        _clientMock.Verify(c => c.CreateSender("ban-applied"), Times.Once);

        Assert.NotNull(captured);
        var json = captured!.Body.ToString();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("guid-ban-1", root.GetProperty("playerGuid").GetString());
        Assert.Equal("Player One", root.GetProperty("playerName").GetString());
        Assert.True(root.GetProperty("isTemporary").GetBoolean());
        Assert.Equal(expiresUtc, root.GetProperty("expiresUtc").GetDateTime());
        Assert.Equal("Portal", root.GetProperty("source").GetString());
        Assert.Equal("Manual moderation", root.GetProperty("reason").GetString());
        Assert.Equal("corr-1", root.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task PublishBanLiftAppliedAsync_SendsToCorrectQueueAndPayload()
    {
        ServiceBusMessage? captured = null;
        _senderMock
            .Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((msg, _) => captured = msg)
            .Returns(Task.CompletedTask);

        await _publisher.PublishBanLiftAppliedAsync(
            ServerId,
            GameType,
            SequenceId,
            "guid-ban-2",
            "Player Two",
            "Portal",
            "Lifted by moderator",
            "corr-2");

        _clientMock.Verify(c => c.CreateSender("ban-lift-applied"), Times.Once);

        Assert.NotNull(captured);
        var json = captured!.Body.ToString();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("guid-ban-2", root.GetProperty("playerGuid").GetString());
        Assert.Equal("Player Two", root.GetProperty("playerName").GetString());
        Assert.Equal("Portal", root.GetProperty("source").GetString());
        Assert.Equal("Lifted by moderator", root.GetProperty("liftReason").GetString());
        Assert.Equal("corr-2", root.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task PublishBanSyncFailedAsync_SendsToCorrectQueueAndPayload()
    {
        ServiceBusMessage? captured = null;
        _senderMock
            .Setup(s => s.SendMessageAsync(It.IsAny<ServiceBusMessage>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceBusMessage, CancellationToken>((msg, _) => captured = msg)
            .Returns(Task.CompletedTask);

        await _publisher.PublishBanSyncFailedAsync(
            ServerId,
            GameType,
            SequenceId,
            "ApplyPortalBan",
            "RCON timeout",
            "Agent",
            "guid-ban-3",
            "Player Three",
            "corr-3");

        _clientMock.Verify(c => c.CreateSender("ban-sync-failed"), Times.Once);

        Assert.NotNull(captured);
        var json = captured!.Body.ToString();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("ApplyPortalBan", root.GetProperty("operation").GetString());
        Assert.Equal("RCON timeout", root.GetProperty("failureReason").GetString());
        Assert.Equal("Agent", root.GetProperty("source").GetString());
        Assert.Equal("guid-ban-3", root.GetProperty("playerGuid").GetString());
        Assert.Equal("Player Three", root.GetProperty("playerName").GetString());
        Assert.Equal("corr-3", root.GetProperty("correlationId").GetString());
    }

    [Fact]
    public async Task PublishAsync_UnknownEventType_DoesNotSend()
    {
        var unknownEvent = new UnknownTestEvent { Timestamp = DateTime.UtcNow };

        await _publisher.PublishAsync(unknownEvent, ServerId, GameType, SequenceId);

        _senderMock.Verify(s => s.SendMessageAsync(
            It.IsAny<ServiceBusMessage>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DisposeAsync_DisposesAllSenders()
    {
        var sender1 = new Mock<ServiceBusSender>();
        var sender2 = new Mock<ServiceBusSender>();
        var callCount = 0;

        _clientMock
            .Setup(c => c.CreateSender(It.IsAny<string>()))
            .Returns(() => ++callCount == 1 ? sender1.Object : sender2.Object);

        // Trigger creation of two different senders
        await _publisher.PublishAsync(
            new PlayerConnectedEvent { Timestamp = DateTime.UtcNow, PlayerGuid = "a", Username = "P", SlotId = 0 },
            ServerId, GameType, 1);
        await _publisher.PublishAsync(
            new ChatMessageEvent { Timestamp = DateTime.UtcNow, PlayerGuid = "b", Username = "Q", SlotId = 1, Message = "hi", IsTeamChat = false },
            ServerId, GameType, 2);

        await DisposeAsync();

        sender1.Verify(s => s.DisposeAsync(), Times.Once);
        sender2.Verify(s => s.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task DisposeAsync_AwaitsCleanupAndDisposesOnlyOnce()
    {
        var tests = new ServiceBusEventPublisherTests();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tests._senderMock.Setup(s => s.DisposeAsync()).Returns(() => new ValueTask(completion.Task));
        await tests._publisher.PublishAsync(
            new PlayerConnectedEvent { Timestamp = DateTime.UtcNow, PlayerGuid = "a", Username = "P", SlotId = 0 },
            ServerId, GameType, 1);

        var teardown = ((IAsyncLifetime)tests).DisposeAsync();
        var disposal = ((IAsyncDisposable)tests).DisposeAsync().AsTask();

        Assert.False(teardown.IsCompleted);
        Assert.False(disposal.IsCompleted);
        tests._senderMock.Verify(s => s.DisposeAsync(), Times.Once);

        completion.SetResult();
        await Task.WhenAll(teardown, disposal);
        await tests.DisposeAsync();
        tests._senderMock.Verify(s => s.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task DisposeAsync_PropagatesCleanupFailureWithoutRetrying()
    {
        var tests = new ServiceBusEventPublisherTests();
        var failure = new InvalidOperationException("Cleanup failed");
        tests._senderMock.Setup(s => s.DisposeAsync()).Returns(() => ValueTask.FromException(failure));
        await tests._publisher.PublishAsync(
            new PlayerConnectedEvent { Timestamp = DateTime.UtcNow, PlayerGuid = "a", Username = "P", SlotId = 0 },
            ServerId, GameType, 1);

        var teardownFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ((IAsyncLifetime)tests).DisposeAsync());
        var disposalFailure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ((IAsyncDisposable)tests).DisposeAsync().AsTask());

        Assert.Same(failure, teardownFailure);
        Assert.Same(failure, disposalFailure);
        tests._senderMock.Verify(s => s.DisposeAsync(), Times.Once);
    }

    /// <summary>
    /// A game event subtype unknown to the publisher, used to verify graceful skip behaviour.
    /// </summary>
    private sealed record UnknownTestEvent : GameEvent;
}
