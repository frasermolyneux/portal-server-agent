using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Renci.SshNet;

using XtremeIdiots.Portal.Settings.Contracts.V1.Contracts.Voice;

namespace XtremeIdiots.Portal.Server.Agent.App.Voice;

internal enum VoiceQueryCommand { SelectServer, ServerInfo, Channels, Clients }

internal interface ITeamSpeakQuery : IDisposable
{
    Task<IReadOnlyList<Dictionary<string, string>>> ExecuteAsync(VoiceQueryCommand command, CancellationToken ct);
}

internal interface ITeamSpeakQueryFactory
{
    Task<ITeamSpeakQuery> ConnectAsync(TeamSpeakQuerySettingsDocument settings, CancellationToken ct);
}

internal sealed class TeamSpeakQueryFactory(VoiceCollectorOptions options) : ITeamSpeakQueryFactory
{
    public async Task<ITeamSpeakQuery> ConnectAsync(TeamSpeakQuerySettingsDocument settings, CancellationToken ct)
    {
        var client = new SshClient(new ConnectionInfo(settings.Hostname!, settings.Port, settings.Username!,
            new PasswordAuthenticationMethod(settings.Username!, settings.Password!))
        {
            Timeout = TimeSpan.FromSeconds(10)
        });
        client.HostKeyReceived += (_, e) => e.CanTrust = TeamSpeakProtocol.MatchesFingerprint(settings.HostKeyFingerprint!, e.FingerPrintSHA256);
        try
        {
            await client.ConnectAsync(ct);
            return new TeamSpeakQuery(client, client.CreateShellStreamNoTerminal(4096), settings.VirtualServerId, options);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

internal sealed class TeamSpeakQuery(SshClient client, ShellStream stream, int serverId, VoiceCollectorOptions options) : ITeamSpeakQuery
{
    private readonly Stopwatch _cadence = Stopwatch.StartNew();

    public async Task<IReadOnlyList<Dictionary<string, string>>> ExecuteAsync(VoiceQueryCommand command, CancellationToken ct)
    {
        var text = command switch
        {
            VoiceQueryCommand.SelectServer => $"use sid={serverId.ToString(CultureInfo.InvariantCulture)}",
            VoiceQueryCommand.ServerInfo => "serverinfo",
            VoiceQueryCommand.Channels => "channellist -topic -flags -voice -limits",
            VoiceQueryCommand.Clients => "clientlist -uid -groups -ip -times",
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
        var pause = TimeSpan.FromMilliseconds(options.CommandIntervalMilliseconds) - _cadence.Elapsed;
        if (pause > TimeSpan.Zero)
        {
            await Task.Delay(pause, ct);
        }

        ct.ThrowIfCancellationRequested();
        // SSH.NET's ShellStream line reader is synchronous; disposal interrupts it on cancellation.
        using var registration = ct.Register(stream.Dispose);
        return await Task.Run(() =>
        {
            stream.WriteLine(text);
            stream.Flush();
            _cadence.Restart();
            var lines = new List<string>();
            var deadline = Stopwatch.StartNew();
            var length = 0;
            while (deadline.Elapsed < TimeSpan.FromSeconds(15))
            {
                ct.ThrowIfCancellationRequested();
                var line = stream.ReadLine(TimeSpan.FromSeconds(15) - deadline.Elapsed);
                if (line is null)
                {
                    break;
                }

                length += line.Length;
                if (length > 2_000_000)
                {
                    throw new InvalidDataException("TeamSpeak response exceeds the size limit.");
                }

                lines.Add(line);
                if (line.StartsWith("error ", StringComparison.Ordinal))
                {
                    return TeamSpeakProtocol.Parse(lines);
                }
            }
            throw new TimeoutException("TeamSpeak query timed out.");
        }, ct);
    }

    public void Dispose()
    {
        try { stream.Dispose(); }
        finally { client.Dispose(); }
    }
}

internal static class TeamSpeakProtocol
{
    public static bool MatchesFingerprint(string expected, string actual) =>
        expected.StartsWith("SHA256:", StringComparison.Ordinal) && expected.Length == 50 &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected[7..]), Encoding.ASCII.GetBytes(actual));

    public static IReadOnlyList<Dictionary<string, string>> Parse(IEnumerable<string> lines)
    {
        var rows = new List<Dictionary<string, string>>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("TS3", StringComparison.Ordinal) ||
                line.StartsWith("Welcome ", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith("notify", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Unexpected TeamSpeak notification.");
            }

            if (line.StartsWith("error ", StringComparison.Ordinal))
            {
                var status = ParseRow(line[6..]);
                if (!status.TryGetValue("id", out var id) || id != "0")
                {
                    throw new InvalidDataException($"TeamSpeak command failed (code {SafeCode(status.GetValueOrDefault("id"))}).");
                }

                return rows;
            }
            rows.AddRange(line.Split('|').Select(ParseRow));
        }
        throw new InvalidDataException("TeamSpeak response lacks a status.");
    }

    private static string SafeCode(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code.ToString(CultureInfo.InvariantCulture) : "invalid";

    private static Dictionary<string, string> ParseRow(string text)
    {
        var row = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // ServerQuery sends an empty value as a bare key, without '='.
            var separator = token.IndexOf('=');
            var key = separator < 0 ? token : token[..separator];
            var value = separator < 0 ? string.Empty : Unescape(token[(separator + 1)..]);
            if (key.Length == 0 || !row.TryAdd(key, value))
            {
                throw new InvalidDataException("Invalid or duplicate TeamSpeak field.");
            }
        }
        return row;
    }

    internal static string Unescape(string text)
    {
        var result = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\')
            {
                result.Append(text[i]);
                continue;
            }
            if (++i == text.Length)
            {
                throw new InvalidDataException("Truncated TeamSpeak escape.");
            }

            result.Append(text[i] switch
            {
                '\\' => '\\',
                '/' => '/',
                's' => ' ',
                'p' => '|',
                'a' => '\a',
                'b' => '\b',
                'f' => '\f',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                'v' => '\v',
                _ => throw new InvalidDataException("Invalid TeamSpeak escape.")
            });
        }
        return result.ToString();
    }
}
