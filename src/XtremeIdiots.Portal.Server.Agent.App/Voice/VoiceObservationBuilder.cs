using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Voice;

namespace XtremeIdiots.Portal.Server.Agent.App.Voice;

internal interface IVoiceCountryLookup
{
    Task<(string? Code, string? Name)> LookupAsync(string ipAddress, CancellationToken ct);
}

internal sealed class VoiceObservationBuilder(IVoiceCountryLookup countries, VoiceCollectorOptions options)
{
    public async Task<VoiceObservationDto> CollectAsync(ITeamSpeakQuery query, CancellationToken ct,
        Action<string>? onStep = null, Action<string>? onIncomplete = null)
    {
        Task<IReadOnlyList<Dictionary<string, string>>> ExecuteAsync(VoiceQueryCommand command)
        {
            onStep?.Invoke(command.ToString());
            return query.ExecuteAsync(command, ct);
        }

        await ExecuteAsync(VoiceQueryCommand.SelectServer);
        var before = await ExecuteAsync(VoiceQueryCommand.ServerInfo);
        var channels = await ExecuteAsync(VoiceQueryCommand.Channels);
        var clients = await ExecuteAsync(VoiceQueryCommand.Clients);
        var confirmedClients = await ExecuteAsync(VoiceQueryCommand.Clients);
        var after = await ExecuteAsync(VoiceQueryCommand.ServerInfo);
        var observedUtc = DateTime.UtcNow;
        // Only fixed names are collected, so they are safe to log.
        var incomplete = new SortedSet<string>(StringComparer.Ordinal);
        static void Require(SortedSet<string> unmet, bool met, string reason)
        {
            if (!met)
            {
                unmet.Add(reason);
            }
        }

        // Query clients are never published, and TeamSpeak's total lags while they connect and disconnect.
        var voiceClients = VoiceClients(clients);
        var confirmedVoiceClients = VoiceClients(confirmedClients);
        Require(incomplete, options.ConnectionIdentityVerified, "IdentityUnverified");
        Require(incomplete, Reconciles(before, channels.Count, voiceClients.Count), "CountMismatchBefore");
        Require(incomplete, Reconciles(after, channels.Count, confirmedVoiceClients.Count), "CountMismatchAfter");
        Require(incomplete, SameClients(voiceClients, confirmedVoiceClients), "ClientsChanged");

        onStep?.Invoke("BuildChannels");
        var channelDtos = BuildChannels(channels);
        var channelIds = channelDtos.Select(c => c.ChannelId).ToHashSet();
        onStep?.Invoke("BuildMembers");
        var members = new List<VoiceObservedMemberDto>();
        // One identity may hold several connections, but Repository accepts one member per identity.
        // Keeping the oldest connection avoids session churn between polls.
        var primaryClientIds = clients.Where(row => Number(row, "client_type") == 0)
            .GroupBy(row => Required(row, "client_unique_identifier"), StringComparer.Ordinal)
            .Select(group => Number(group.OrderBy(row =>
                    OptionalNumber(row, "client_lastconnected") is long time && time > 0 ? time : long.MaxValue)
                .ThenBy(row => Number(row, "clid")).First(), "clid"))
            .ToHashSet();
        var clientIds = new HashSet<long>();
        foreach (var row in clients)
        {
            var id = Number(row, "clid");
            var type = Number(row, "client_type");
            if (id <= 0 || !clientIds.Add(id) || type is not (0 or 1))
            {
                throw new InvalidDataException("Invalid TeamSpeak client identity or type.");
            }

            if (type == 1)
            {
                continue;
            }

            var uid = Required(row, "client_unique_identifier");
            var channel = Number(row, "cid");
            var connected = OptionalNumber(row, "client_lastconnected");
            if (!channelIds.Contains(channel))
            {
                throw new InvalidDataException("TeamSpeak client is in an unknown channel.");
            }

            // Any connection without a timestamp leaves the oldest one unknown, even if it is not published.
            Require(incomplete, connected is > 0, "MissingConnectionTime");
            if (!primaryClientIds.Contains(id))
            {
                continue;
            }

            var ip = row.GetValueOrDefault("connection_client_ip");
            var validIp = IPAddress.TryParse(ip, out _);
            Require(incomplete, validIp, "MissingClientAddress");
            var country = validIp ? await countries.LookupAsync(ip!, ct) : default;
            // This contains no IP and is deterministic across collector restarts/lease handovers.
            var key = connected is > 0
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{uid}\n{id}\n{connected}")))
                : string.Empty;
            if (key.Length == 0)
            {
                continue;
            }

            members.Add(new VoiceObservedMemberDto
            {
                UniqueIdentifier = uid,
                ConnectionKey = key,
                ChannelId = channel,
                Order = members.Count,
                Nickname = Required(row, "client_nickname"),
                CountryCode = country.Code,
                CountryName = country.Name,
                ServerGroupIds = Required(row, "client_servergroups").Split(',').Select(ParseNumber).ToArray(),
                ChannelGroupId = OptionalNumber(row, "client_channel_group_id")
            });
        }
        if (incomplete.Count > 0)
        {
            onIncomplete?.Invoke(string.Join(", ", incomplete));
        }
        return new VoiceObservationDto
        {
            ObservedUtc = observedUtc,
            Status = incomplete.Count == 0 ? VoiceObservationStatus.Complete : VoiceObservationStatus.Partial,
            Channels = channelDtos,
            Members = members
        };
    }

    private static List<Dictionary<string, string>> VoiceClients(IReadOnlyList<Dictionary<string, string>> clients) =>
        clients.Where(row => row.GetValueOrDefault("client_type") != "1").ToList();

    private static bool Reconciles(IReadOnlyList<Dictionary<string, string>> info, int channels, int voiceClients) =>
        info.Count == 1 &&
        OptionalNumber(info[0], "virtualserver_clientsonline") -
        OptionalNumber(info[0], "virtualserver_queryclientsonline") == voiceClients &&
        OptionalNumber(info[0], "virtualserver_channelsonline") == channels;

    private static bool SameClients(IReadOnlyList<Dictionary<string, string>> first, IReadOnlyList<Dictionary<string, string>> second)
    {
        static string Signature(Dictionary<string, string> row) => string.Join('\n',
            new[] { "clid", "cid", "client_type", "client_unique_identifier", "client_lastconnected", "client_nickname",
                "client_servergroups", "client_channel_group_id", "connection_client_ip" }.Select(key => row.GetValueOrDefault(key)));
        return first.Count == second.Count && first.Select(Signature).Order(StringComparer.Ordinal)
            .SequenceEqual(second.Select(Signature).Order(StringComparer.Ordinal));
    }

    internal static IReadOnlyList<VoiceChannelDto> BuildChannels(IReadOnlyList<Dictionary<string, string>> rows)
    {
        var byId = new Dictionary<long, Dictionary<string, string>>();
        foreach (var row in rows)
        {
            var id = Number(row, "cid");
            if (id <= 0 || !byId.TryAdd(id, row))
            {
                throw new InvalidDataException("Invalid or duplicate channel.");
            }
        }
        foreach (var id in byId.Keys)
        {
            var seen = new HashSet<long>();
            var current = id;
            while (current != 0)
            {
                if (!seen.Add(current) || !byId.TryGetValue(current, out var row))
                {
                    throw new InvalidDataException("Unresolved or cyclic channel hierarchy.");
                }

                current = Number(row, "pid");
            }
        }
        var result = new List<VoiceChannelDto>();
        foreach (var siblings in rows.GroupBy(r => Number(r, "pid")))
        {
            var following = new Dictionary<long, Dictionary<string, string>>();
            foreach (var row in siblings)
            {
                if (!following.TryAdd(Number(row, "channel_order"), row))
                {
                    throw new InvalidDataException("Ambiguous channel sibling order.");
                }
            }

            var predecessor = 0L;
            var ordinal = 0;
            while (following.Remove(predecessor, out var row))
            {
                var id = Number(row, "cid");
                var name = Required(row, "channel_name");
                result.Add(new VoiceChannelDto
                {
                    ChannelId = id,
                    ParentChannelId = siblings.Key == 0 ? null : siblings.Key,
                    Order = ordinal++,
                    Name = name,
                    IsSpacer = name.Contains("spacer", StringComparison.OrdinalIgnoreCase) && name.StartsWith('['),
                    PasswordProtected = OptionalNumber(row, "channel_flag_password") == 1,
                    IsDefault = OptionalNumber(row, "channel_flag_default") == 1,
                    Topic = row.GetValueOrDefault("channel_topic"),
                    Kind = OptionalNumber(row, "channel_flag_permanent") == 1 ? "Permanent" :
                        OptionalNumber(row, "channel_flag_semi_permanent") == 1 ? "SemiPermanent" : "Temporary",
                    MaxClients = OptionalInt(row, "channel_maxclients"),
                    NeededSubscribePower = OptionalInt(row, "channel_needed_subscribe_power"),
                    Codec = OptionalInt(row, "channel_codec"),
                    IconId = CustomIconId(row)
                });
                predecessor = id;
            }
            if (following.Count != 0)
            {
                throw new InvalidDataException("Unresolved channel sibling order.");
            }
        }
        return result;
    }

    // The id is an unsigned CRC32 that some servers report signed; 0 and 100-600 are client built-ins with no file.
    private static long? CustomIconId(Dictionary<string, string> row) =>
        OptionalNumber(row, "channel_icon_id") is long value && unchecked((uint)value) is > 600 and var id ? id : null;

    private static int? OptionalInt(Dictionary<string, string> row, string field) =>
        OptionalNumber(row, field) is long value ? checked((int)value) : null;

    private static long? OptionalNumber(Dictionary<string, string> row, string field) =>
        row.TryGetValue(field, out var text) && !string.IsNullOrEmpty(text) ? ParseNumber(text) : null;

    private static long Number(Dictionary<string, string> row, string field) => ParseNumber(Required(row, field));
    private static long ParseNumber(string text) => long.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    private static string Required(Dictionary<string, string> row, string field) =>
        row.TryGetValue(field, out var text) && !string.IsNullOrEmpty(text) ? text :
            throw new InvalidDataException($"Required TeamSpeak field '{field}' is missing.");
}
