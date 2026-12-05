using System.Text.Json;
using System.Text.Json.Serialization;

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace XtremeIdiots.Portal.Server.Agent.App.Agents;

internal enum CredentialRotationPhase
{
    Prepared, Provisioning, StagePrepared, Staged, Installing, WaitingReceipt, RetirePrepared, Complete
}

internal sealed record PluginCredentialState
{
    public int SchemaVersion { get; init; } = 1;
    public Guid ServerId { get; init; }
    public string? OperationId { get; init; }
    public Guid RotationId { get; init; }
    public string? TargetVersion { get; init; }
    public CredentialRotationPhase Phase { get; init; }
    public PluginCredentialSlot? ActiveSlot { get; init; }
    public string? ActiveKeySha256 { get; init; }
    public PluginCredentialSlot PendingSlot { get; init; }
    public string? CandidateKeySha256 { get; init; }
    public string? BaselinePrimarySha256 { get; init; }
    public string? BaselineSecondarySha256 { get; init; }
    public string? ApiManagementETag { get; init; }
    public string? LastError { get; init; }
    public string? Conflict { get; init; }
}

internal sealed record PluginCredentialSnapshot(PluginCredentialState State, ETag ETag);

internal interface IPluginCredentialJournalLease : IAsyncDisposable
{
    CancellationToken Token { get; }
    Task<PluginCredentialSnapshot> ReadAsync();
    Task WriteAsync(PluginCredentialState state, ETag expectedETag);
}

internal interface IPluginCredentialJournal
{
    Task<bool> ExistsAsync(Guid serverId, CancellationToken ct);
    Task<IPluginCredentialJournalLease?> TryAcquireAsync(Guid serverId, CancellationToken ct);
}

internal class PluginCredentialJournal(BlobServiceClient storage, ILogger<PluginCredentialJournal> logger) : IPluginCredentialJournal
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private readonly BlobContainerClient _container = storage.GetBlobContainerClient("server-locks");

    internal virtual BlobLeaseClient GetLeaseClient(BlobClient blob, string? leaseId = null) => blob.GetBlobLeaseClient(leaseId);

    public async Task<bool> ExistsAsync(Guid serverId, CancellationToken ct) =>
        (await GetBlob(serverId).ExistsAsync(ct).ConfigureAwait(false)).Value;

    public async Task<IPluginCredentialJournalLease?> TryAcquireAsync(Guid serverId, CancellationToken ct)
    {
        var blob = GetBlob(serverId);
        if (!(await blob.ExistsAsync(ct).ConfigureAwait(false)).Value)
        {
            try
            {
                await blob.UploadAsync(
                    BinaryData.FromObjectAsJson(new PluginCredentialState { ServerId = serverId }, JsonOptions),
                    new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } }, ct).ConfigureAwait(false);
            }
            catch (RequestFailedException ex) when (ex.Status is 409 or 412)
            {
                // Another agent initialized the same partition.
            }
        }

        var client = GetLeaseClient(blob);
        try
        {
            var lease = await client.AcquireAsync(TimeSpan.FromSeconds(30), cancellationToken: ct).ConfigureAwait(false);
            return new Lease(blob, GetLeaseClient(blob, lease.Value.LeaseId), lease.Value.LeaseId, serverId, logger, ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            logger.LogDebug("Credential journal for server {ServerId} is owned by another operation", serverId);
            return null;
        }
    }

    private BlobClient GetBlob(Guid serverId)
    {
        if (serverId == Guid.Empty)
        {
            throw new ArgumentException("A nonempty server ID is required.", nameof(serverId));
        }
        return _container.GetBlobClient($"credentials/{serverId:D}.json");
    }

    private sealed class Lease : IPluginCredentialJournalLease
    {
        private readonly BlobClient _blob;
        private readonly BlobLeaseClient _lease;
        private readonly string _leaseId;
        private readonly Guid _serverId;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _cancellation;
        private readonly Task _renewal;

        public Lease(BlobClient blob, BlobLeaseClient lease, string leaseId, Guid serverId, ILogger logger, CancellationToken ct)
        {
            _blob = blob;
            _lease = lease;
            _leaseId = leaseId;
            _serverId = serverId;
            _logger = logger;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _renewal = RenewAsync();
        }

        public CancellationToken Token => _cancellation.Token;

        public async Task<PluginCredentialSnapshot> ReadAsync()
        {
            var response = await _blob.DownloadContentAsync(new BlobDownloadOptions
            {
                Conditions = new BlobRequestConditions { LeaseId = _leaseId }
            }, Token).ConfigureAwait(false);
            if (response.Value.Content.ToMemory().Length > 16384)
            {
                throw new InvalidOperationException("Credential journal exceeded its size limit.");
            }

            PluginCredentialState? state;
            try
            {
                state = response.Value.Content.ToObjectFromJson<PluginCredentialState>(JsonOptions);
            }
            catch (JsonException)
            {
                throw new InvalidOperationException("Credential journal is malformed; explicit recovery is required.");
            }

            if (state is null || state.SchemaVersion != 1 || state.ServerId != _serverId ||
                !Enum.IsDefined(state.Phase) || !Enum.IsDefined(state.PendingSlot) ||
                (state.ActiveSlot is { } slot && !Enum.IsDefined(slot)) || !IsValidState(state))
            {
                throw new InvalidOperationException("Credential journal identity or schema is invalid.");
            }
            return new PluginCredentialSnapshot(state, response.Value.Details.ETag);
        }

        private static bool IsValidState(PluginCredentialState state)
        {
            if (!Enum.IsDefined(state.Phase) || !Enum.IsDefined(state.PendingSlot) ||
                (state.ActiveSlot is { } active && !Enum.IsDefined(active)) ||
                (state.ActiveSlot is not null && state.Phase != CredentialRotationPhase.Complete && state.ActiveSlot == state.PendingSlot))
            {
                return false;
            }
            if (state.OperationId is null)
            {
                return state.Phase == CredentialRotationPhase.Prepared && state.ActiveSlot is null &&
                    state.RotationId == Guid.Empty && state.TargetVersion is null;
            }
            if (string.IsNullOrWhiteSpace(state.OperationId) || state.OperationId.Length > 256 ||
                state.RotationId == Guid.Empty || string.IsNullOrWhiteSpace(state.TargetVersion) ||
                state.TargetVersion.Length > 64 || state.LastError?.Length > 512 || state.Conflict?.Length > 512 ||
                (state.ActiveSlot is not null && !IsFingerprint(state.ActiveKeySha256)))
            {
                return false;
            }
            if (state.Phase >= CredentialRotationPhase.StagePrepared &&
                (!IsFingerprint(state.BaselinePrimarySha256) || !IsFingerprint(state.BaselineSecondarySha256)))
            {
                return false;
            }
            if (state.Phase >= CredentialRotationPhase.Staged && !IsFingerprint(state.CandidateKeySha256))
            {
                return false;
            }
            if (state.Phase is CredentialRotationPhase.StagePrepared or CredentialRotationPhase.RetirePrepared &&
                (!System.Net.Http.Headers.EntityTagHeaderValue.TryParse(state.ApiManagementETag, out var tag) || tag.IsWeak || tag.Tag == "*"))
            {
                return false;
            }
            return state.Phase switch
            {
                CredentialRotationPhase.RetirePrepared => state.ActiveSlot is not null,
                CredentialRotationPhase.Complete => state.ActiveSlot == state.PendingSlot && state.ActiveKeySha256 == state.CandidateKeySha256,
                _ => true
            };
        }

        private static bool IsFingerprint(string? value) =>
            value is { Length: 64 } && value.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

        public async Task WriteAsync(PluginCredentialState state, ETag expectedETag)
        {
            if (state.ServerId != _serverId || expectedETag == ETag.All || !IsValidState(state))
            {
                throw new ArgumentException("Credential journal writes require the bound server identity and concrete ETag.");
            }
            Token.ThrowIfCancellationRequested();
            await _blob.UploadAsync(BinaryData.FromObjectAsJson(state, JsonOptions), new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { LeaseId = _leaseId, IfMatch = expectedETag }
            }, Token).ConfigureAwait(false);
        }

        private async Task RenewAsync()
        {
            try
            {
                while (!Token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), Token).ConfigureAwait(false);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    await _lease.RenewAsync(cancellationToken: deadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Credential journal lease lost for server {ServerId}; cancelling operation", _serverId);
                await _cancellation.CancelAsync().ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
            await _renewal.ConfigureAwait(false);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _lease.ReleaseAsync(cancellationToken: deadline.Token).ConfigureAwait(false);
            }
            catch (RequestFailedException ex) when (ex.Status is 409 or 412)
            {
                _logger.LogWarning("Credential journal lease was already lost for server {ServerId}", _serverId);
            }
            finally
            {
                _cancellation.Dispose();
            }
        }
    }
}
