using System.Text.Json;

using Moq;

using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Voice;
using XtremeIdiots.Portal.Server.Agent.App.Voice;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Voice;

public class VoiceObservationTests
{
    private static Dictionary<string, string> Row(string text) => TeamSpeakProtocol.Parse([text, "error id=0 msg=ok"]).Single();
    private static Dictionary<string, string> Client(int connected = 100) => Row(
        $"clid=2 cid=1 client_type=0 client_unique_identifier=unique client_lastconnected={connected} " +
        "client_nickname=Test\\sUser client_servergroups=6,8 client_channel_group_id=9 connection_client_ip=192.0.2.1");

    private static Mock<ITeamSpeakQuery> Query(Dictionary<string, string> client)
    {
        var query = new Mock<ITeamSpeakQuery>();
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.SelectServer, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.ServerInfo, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Row("virtualserver_clientsonline=2 virtualserver_queryclientsonline=1 virtualserver_channelsonline=1")]);
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Channels, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Row("cid=1 pid=0 channel_order=0 channel_name=Lobby channel_flag_password=1")]);
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Clients, It.IsAny<CancellationToken>()))
            .ReturnsAsync([client, Row("clid=3 cid=1 client_type=1")]);
        return query;
    }

    private static VoiceObservationBuilder Builder(bool verified = true, Mock<IVoiceCountryLookup>? lookup = null)
    {
        lookup ??= new Mock<IVoiceCountryLookup>();
        lookup.Setup(g => g.LookupAsync("192.0.2.1", It.IsAny<CancellationToken>())).ReturnsAsync(("GB", "United Kingdom"));
        return new(lookup.Object, new VoiceCollectorOptions { ConnectionIdentityVerified = verified });
    }

    [Fact]
    public async Task ReconciledObservation_ExcludesQueryClientsAndPublishesCountryNotIp()
    {
        var observation = await Builder().CollectAsync(Query(Client()).Object, default);
        Assert.Equal(VoiceObservationStatus.Complete, observation.Status);
        var member = Assert.Single(observation.Members);
        Assert.Equal("Test User", member.Nickname);
        Assert.Equal("GB", member.CountryCode);
        Assert.Equal([6L, 8L], member.ServerGroupIds);
        Assert.True(Assert.Single(observation.Channels).PasswordProtected);
        Assert.DoesNotContain("192.0.2.1", JsonSerializer.Serialize(observation));
    }

    [Fact]
    public async Task ConnectionKey_SurvivesCollectorRestartButChangesOnReconnect()
    {
        var first = await Builder().CollectAsync(Query(Client()).Object, default);
        var restart = await Builder().CollectAsync(Query(Client()).Object, default);
        var reconnect = await Builder().CollectAsync(Query(Client(101)).Object, default);
        Assert.Equal(first.Members[0].ConnectionKey, restart.Members[0].ConnectionKey);
        Assert.NotEqual(first.Members[0].ConnectionKey, reconnect.Members[0].ConnectionKey);
    }

    [Fact]
    public async Task UnverifiedConnectionIdentity_NeverClosesSessions()
    {
        var observation = await Builder(false).CollectAsync(Query(Client()).Object, default);
        Assert.Equal(VoiceObservationStatus.Partial, observation.Status);
    }

    [Fact]
    public async Task MismatchedServerCount_IsPartial()
    {
        var query = Query(Client());
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.ServerInfo, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Row("virtualserver_clientsonline=3 virtualserver_queryclientsonline=1 virtualserver_channelsonline=1")]);
        var reasons = new List<string>();
        var observation = await Builder().CollectAsync(query.Object, default, onIncomplete: reasons.Add);
        Assert.Equal(VoiceObservationStatus.Partial, observation.Status);
        Assert.Equal("CountMismatchAfter, CountMismatchBefore", Assert.Single(reasons));
    }

    [Fact]
    public async Task QueryClientChurnAndLaggingTotal_IsStillComplete()
    {
        var query = Query(Client());
        query.SetupSequence(q => q.ExecuteAsync(VoiceQueryCommand.Clients, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Client(), Row("clid=3 cid=1 client_type=1"), Row("clid=4 cid=1 client_type=1")])
            .ReturnsAsync([Client()]);
        Assert.Equal(VoiceObservationStatus.Complete, (await Builder().CollectAsync(query.Object, default)).Status);
    }

    [Fact]
    public async Task ChangedClientSetDuringRead_IsPartial()
    {
        var query = Query(Client());
        query.SetupSequence(q => q.ExecuteAsync(VoiceQueryCommand.Clients, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Client(), Row("clid=3 cid=1 client_type=1")])
            .ReturnsAsync([Client(101), Row("clid=3 cid=1 client_type=1")]);
        Assert.Equal(VoiceObservationStatus.Partial, (await Builder().CollectAsync(query.Object, default)).Status);
    }

    [Theory]
    [InlineData("client_lastconnected")]
    [InlineData("connection_client_ip")]
    public async Task MissingVoiceClientEvidence_IsPartial(string field)
    {
        var client = Client();
        client.Remove(field);
        Assert.Equal(VoiceObservationStatus.Partial, (await Builder().CollectAsync(Query(client).Object, default)).Status);
    }

    [Fact]
    public void Channels_ResolvePredecessorsRatherThanSortingIds()
    {
        var channels = VoiceObservationBuilder.BuildChannels([
            Row("cid=1 pid=0 channel_order=20 channel_name=Last"),
            Row("cid=20 pid=0 channel_order=0 channel_name=First"),
            Row("cid=30 pid=20 channel_order=0 channel_name=Child")]);
        Assert.Equal(0, channels.Single(c => c.ChannelId == 20).Order);
        Assert.Equal(1, channels.Single(c => c.ChannelId == 1).Order);
        Assert.Equal(20, channels.Single(c => c.ChannelId == 30).ParentChannelId);
    }

    [Theory]
    [InlineData("cid=1 pid=1 channel_order=0 channel_name=Cycle")]
    [InlineData("cid=1 pid=0 channel_order=9 channel_name=Missing")]
    public void InvalidChannelTopology_RejectsObservation(string channel)
    {
        Assert.Throws<InvalidDataException>(() => VoiceObservationBuilder.BuildChannels([Row(channel)]));
    }

    [Theory]
    [InlineData("0", null)]
    [InlineData("100", null)]
    [InlineData("600", null)]
    [InlineData("3499321903", 3499321903L)]
    [InlineData("-795645393", 3499321903L)]
    public void Channels_ReportOnlyCustomIconsAsUnsignedIds(string icon, long? expected) =>
        Assert.Equal(expected, Assert.Single(VoiceObservationBuilder.BuildChannels([
            Row($"cid=1 pid=0 channel_order=0 channel_name=Lobby channel_icon_id={icon}")])).IconId);

    [Fact]
    public void Protocol_UnescapesValuesAndRejectsCommandErrorsWithoutLeakingResponse()
    {
        Assert.Equal("A | B\\C", Row("name=A\\s\\p\\sB\\\\C")["name"]);
        var error = Assert.Throws<InvalidDataException>(() => TeamSpeakProtocol.Parse(["error id=256 msg=private\\sdata"]));
        Assert.DoesNotContain("private", error.Message);
        Assert.Throws<InvalidDataException>(() => TeamSpeakProtocol.Parse(["name=x"]));
        Assert.Throws<InvalidDataException>(() => Row("cid=1 cid=2"));
        Assert.Throws<InvalidDataException>(() => Row("=value"));
        Assert.Throws<InvalidDataException>(() => Row("name=truncated\\"));
    }

    [Fact]
    public async Task RealResponseShape_WithBareEmptyValuesAndBlankLines_IsComplete()
    {
        static IReadOnlyList<Dictionary<string, string>> Response(string data) =>
            TeamSpeakProtocol.Parse(["", data, "", "error id=0 msg=ok"]);
        var query = new Mock<ITeamSpeakQuery>();
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.SelectServer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TeamSpeakProtocol.Parse(["TS3", "", "Welcome to the TeamSpeak 3 ServerQuery interface.", "", "error id=0 msg=ok"]));
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.ServerInfo, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response("virtualserver_name=Example\\sServer virtualserver_hostmessage virtualserver_machine_id " +
                "virtualserver_clientsonline=2 virtualserver_queryclientsonline=1 virtualserver_channelsonline=2"));
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Channels, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response("cid=1 pid=0 channel_order=0 channel_name=Lobby channel_topic channel_flag_default=1" +
                "|cid=2 pid=0 channel_order=1 channel_name=[spacer0]--- channel_topic channel_flag_default=0"));
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Clients, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response("clid=2 cid=1 client_type=0 client_unique_identifier=unique client_lastconnected=100 " +
                "client_nickname=Test client_servergroups=6 connection_client_ip=192.0.2.1|clid=3 cid=1 client_type=1 connection_client_ip"));

        var observation = await Builder().CollectAsync(query.Object, default);

        Assert.Equal(VoiceObservationStatus.Complete, observation.Status);
        Assert.Equal(2, observation.Channels.Count);
        Assert.Single(observation.Members);
    }

    [Fact]
    public async Task SameIdentityConnectedTwice_PublishesOnlyTheOldestConnection()
    {
        var newer = Client(200);
        newer["clid"] = "1";
        var query = Query(Client());
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Clients, It.IsAny<CancellationToken>()))
            .ReturnsAsync([newer, Client(), Row("clid=3 cid=1 client_type=1")]);
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.ServerInfo, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Row("virtualserver_clientsonline=3 virtualserver_queryclientsonline=1 virtualserver_channelsonline=1")]);

        var observation = await Builder().CollectAsync(query.Object, default);

        Assert.Equal(VoiceObservationStatus.Complete, observation.Status);
        var oldest = await Builder().CollectAsync(Query(Client()).Object, default);
        Assert.Equal(oldest.Members[0].ConnectionKey, Assert.Single(observation.Members).ConnectionKey);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("")]
    public async Task SameIdentityWithUnknownConnectionTime_PublishesTheTimedConnectionAsPartial(string connected)
    {
        var untimed = Client();
        untimed["clid"] = "1";
        untimed["client_lastconnected"] = connected;
        var query = Query(Client());
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.Clients, It.IsAny<CancellationToken>()))
            .ReturnsAsync([untimed, Client(), Row("clid=3 cid=1 client_type=1")]);
        query.Setup(q => q.ExecuteAsync(VoiceQueryCommand.ServerInfo, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Row("virtualserver_clientsonline=3 virtualserver_queryclientsonline=1 virtualserver_channelsonline=1")]);

        var observation = await Builder().CollectAsync(query.Object, default);

        Assert.Equal(VoiceObservationStatus.Partial, observation.Status);
        var timed = await Builder().CollectAsync(Query(Client()).Object, default);
        Assert.Equal(timed.Members[0].ConnectionKey, Assert.Single(observation.Members).ConnectionKey);
    }

    [Fact]
    public void HostKeyMismatch_IsRejected()
    {
        var digest = new string('a', 43);
        Assert.True(TeamSpeakProtocol.MatchesFingerprint("SHA256:" + digest, digest));
        Assert.False(TeamSpeakProtocol.MatchesFingerprint("SHA256:" + digest, new string('b', 43)));
        Assert.False(TeamSpeakProtocol.MatchesFingerprint(digest, digest));
    }
}
