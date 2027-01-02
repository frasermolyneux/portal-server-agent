using System.Collections.Concurrent;

using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.Voice;
using XtremeIdiots.Portal.Repository.Api.Client.V1;

namespace XtremeIdiots.Portal.Server.Agent.App.Voice;

/// <summary>Copies the channel icons Repository does not hold yet, without ever affecting the observation.</summary>
internal sealed class VoiceIconSync(ILogger logger, TimeProvider time)
{
    internal const int MaxBytes = 64 * 1024;
    private const int MaxPerCycle = 5;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<(Guid ServerId, long IconId), DateTimeOffset> _retryAfter = new();

    public async Task SyncAsync(Guid serverId, ITeamSpeakQuery query, IRepositoryApiClient repository,
        IEnumerable<long> missingIconIds, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        // Purge so that icons which are replaced, or belong to removed servers, do not accumulate.
        foreach (var expired in _retryAfter.Where(entry => entry.Value <= now))
        {
            _retryAfter.TryRemove(expired);
        }

        var pending = missingIconIds
            .Where(id => id is > 0 and <= uint.MaxValue && !_retryAfter.ContainsKey((serverId, id)))
            .Distinct().Take(MaxPerCycle).ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(Budget, time);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var stored = 0;
        foreach (var iconId in pending)
        {
            try
            {
                var content = await query.DownloadIconAsync((uint)iconId, budget.Token);
                var result = await repository.Voice.V1.PutIcon(serverId, iconId,
                    new VoiceIconDto { ContentType = Validate(iconId, content), Content = content }, budget.Token);
                if (!result.IsSuccess)
                {
                    throw new InvalidDataException("Repository rejected the icon.");
                }

                _retryAfter.TryRemove((serverId, iconId), out _);
                stored++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _retryAfter[(serverId, iconId)] = time.GetUtcNow() + RetryDelay;
                logger.LogWarning("TeamSpeak icon {IconId} capture failed for {ServerId} ({FailureType}: {Reason}).",
                    iconId, serverId, ex.GetType().Name, ex is InvalidDataException ? ex.Message : "not logged");
                // Anything other than a rejected icon may have broken the session; resume next cycle.
                if (ex is not InvalidDataException)
                {
                    break;
                }
            }
        }

        if (stored > 0)
        {
            logger.LogInformation("Stored {Icons} TeamSpeak channel icons for {ServerId}.", stored, serverId);
        }
    }

    // A custom icon's id is the CRC32 of its bytes.
    private static string Validate(long iconId, byte[] content)
    {
        var contentType = content switch
        {
            [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, ..] => "image/png",
            [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'7' or (byte)'9', (byte)'a', ..] => "image/gif",
            [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
            _ => throw new InvalidDataException("Icon is not a PNG, GIF or JPEG.")
        };
        return content.Length <= MaxBytes && Crc32(content) == iconId
            ? contentType
            : throw new InvalidDataException("Icon does not match its identifier or size limit.");
    }

    internal static uint Crc32(ReadOnlySpan<byte> content)
    {
        var crc = uint.MaxValue;
        foreach (var value in content)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ (0xEDB88320 & (0u - (crc & 1)));
            }
        }
        return ~crc;
    }
}
