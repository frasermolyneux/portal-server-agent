using System.Security.Cryptography;

namespace XtremeIdiots.Portal.Server.Agent.App.Agents;

internal enum PluginCredentialRotationResult { Pending, Complete, InvalidRequest }

internal sealed class PluginCredentialCandidate(string key, Guid rotationId)
{
    public string Key { get; } = key;
    public Guid RotationId { get; } = rotationId;
    public string KeySha256 => PluginSubscriptionKeys.Fingerprint(Key);
    public override string ToString() => "[redacted plugin installation credential]";
}

internal interface ICoD4xPluginCredentialRotation
{
    bool Enabled { get; }
    Task<bool> HasJournalAsync(Guid serverId, CancellationToken ct);
    Task<bool> CanFinalizeWithoutRotationAsync(Guid serverId, string? operationId, CancellationToken ct);
    Task<PluginCredentialRotationResult> ExecuteAsync(
        Guid serverId, string operationId, string targetVersion,
        Func<PluginCredentialCandidate, CancellationToken, Task<string?>> install,
        Func<PluginCredentialCandidate, CancellationToken, Task<string?>> verifyReceipt,
        CancellationToken ct, string? startValidationError = null, bool pauseExistingOnValidationError = false);
}

internal sealed class CoD4xPluginCredentialRotation(
    CoD4xPluginCredentialOptions options,
    IPluginCredentialJournal journal,
    IApiManagementPluginSubscriptions subscriptions,
    ILogger<CoD4xPluginCredentialRotation> logger) : ICoD4xPluginCredentialRotation
{
    public bool Enabled => options.Enabled;
    public Task<bool> HasJournalAsync(Guid serverId, CancellationToken ct) => journal.ExistsAsync(serverId, ct);

    public async Task<bool> CanFinalizeWithoutRotationAsync(Guid serverId, string? operationId, CancellationToken ct)
    {
        if (!await journal.ExistsAsync(serverId, ct).ConfigureAwait(false))
        {
            return true;
        }

        await using var lease = await journal.TryAcquireAsync(serverId, ct).ConfigureAwait(false);
        if (lease is null)
        {
            return false;
        }

        var state = (await lease.ReadAsync().ConfigureAwait(false)).State;
        lease.Token.ThrowIfCancellationRequested();
        return state.Phase == CredentialRotationPhase.Complete || state.OperationId is null ||
            (!string.IsNullOrWhiteSpace(operationId) &&
             !string.Equals(state.OperationId, operationId, StringComparison.Ordinal));
    }

    public async Task<PluginCredentialRotationResult> ExecuteAsync(
        Guid serverId, string operationId, string targetVersion,
        Func<PluginCredentialCandidate, CancellationToken, Task<string?>> install,
        Func<PluginCredentialCandidate, CancellationToken, Task<string?>> verifyReceipt,
        CancellationToken ct, string? startValidationError = null, bool pauseExistingOnValidationError = false)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(operationId) ||
            (string.IsNullOrWhiteSpace(targetVersion) && startValidationError is null))
        {
            throw new InvalidOperationException("Credential rotation requires enabled management and an explicit operation.");
        }

        if (startValidationError is not null && !await journal.ExistsAsync(serverId, ct).ConfigureAwait(false))
        {
            return PluginCredentialRotationResult.InvalidRequest;
        }

        await using var lease = await journal.TryAcquireAsync(serverId, ct).ConfigureAwait(false);
        if (lease is null)
        {
            return PluginCredentialRotationResult.Pending;
        }

        var snapshot = await lease.ReadAsync().ConfigureAwait(false);
        var state = snapshot.State;
        if (state.Conflict is not null)
        {
            throw new PluginCredentialConflictException(state.Conflict);
        }

        if (state.OperationId != operationId)
        {
            if (state.OperationId is not null && state.Phase != CredentialRotationPhase.Complete)
            {
                throw new PluginCredentialConflictException("A previous credential rotation remains incomplete; recover that operation first.");
            }
            if (startValidationError is not null)
            {
                return PluginCredentialRotationResult.InvalidRequest;
            }
            state = new PluginCredentialState
            {
                ServerId = serverId,
                OperationId = operationId,
                TargetVersion = targetVersion,
                RotationId = Guid.NewGuid(),
                ActiveSlot = state.ActiveSlot,
                ActiveKeySha256 = state.ActiveKeySha256,
                PendingSlot = state.ActiveSlot == PluginCredentialSlot.Primary ? PluginCredentialSlot.Secondary : PluginCredentialSlot.Primary
            };
            await lease.WriteAsync(state, snapshot.ETag).ConfigureAwait(false);
            return PluginCredentialRotationResult.Pending;
        }

        if (startValidationError is not null && pauseExistingOnValidationError)
        {
            return PluginCredentialRotationResult.Pending;
        }

        if (state.RotationId == Guid.Empty)
        {
            throw new PluginCredentialConflictException("The credential operation identity is invalid.");
        }
        if (state.TargetVersion != targetVersion)
        {
            logger.LogWarning("Credential rotation target changed for server {ServerId}; restore the original target to resume", serverId);
            return PluginCredentialRotationResult.Pending;
        }

        try
        {
            switch (state.Phase)
            {
                case CredentialRotationPhase.Provisioning:
                    var existing = await subscriptions.GetAsync(serverId, lease.Token).ConfigureAwait(false);
                    if (existing is null)
                    {
                        if (state.ActiveSlot is not null)
                        {
                            throw new PluginCredentialConflictException("An active server subscription disappeared; automatic recreation is unsafe.");
                        }
                        await subscriptions.CreateAsync(serverId, state.RotationId, lease.Token).ConfigureAwait(false);
                        return PluginCredentialRotationResult.Pending;
                    }
                    if (state.ActiveSlot is null &&
                        existing.DisplayName != ApiManagementPluginSubscriptions.BootstrapMarker(serverId, state.RotationId))
                    {
                        throw new PluginCredentialConflictException("An existing subscription has no matching credential journal; explicit recovery is required.");
                    }
                    var prepared = await ReadStableAsync(serverId, lease.Token).ConfigureAwait(false);
                    if (state.ActiveSlot is { } active && prepared.Keys.Fingerprint(active) != state.ActiveKeySha256)
                    {
                        throw new PluginCredentialConflictException("The active credential changed outside the current operation.");
                    }
                    await lease.WriteAsync(state with
                    {
                        Phase = CredentialRotationPhase.StagePrepared,
                        ApiManagementETag = prepared.Subscription.ETag,
                        BaselinePrimarySha256 = prepared.Keys.Fingerprint(PluginCredentialSlot.Primary),
                        BaselineSecondarySha256 = prepared.Keys.Fingerprint(PluginCredentialSlot.Secondary)
                    }, snapshot.ETag).ConfigureAwait(false);
                    return PluginCredentialRotationResult.Pending;

                case CredentialRotationPhase.StagePrepared:
                    var stage = await ReadStableAsync(serverId, lease.Token).ConfigureAwait(false);
                    var marker = ApiManagementPluginSubscriptions.OperationMarker(serverId, state.RotationId, false);
                    if (stage.Subscription.DisplayName == marker)
                    {
                        EnsureOtherSlotUnchanged(state, stage.Keys);
                        EnsureCandidateUnchanged(state, stage.Keys);
                        var previous = state.PendingSlot == PluginCredentialSlot.Primary
                            ? state.BaselinePrimarySha256 : state.BaselineSecondarySha256;
                        if (state.CandidateKeySha256 == previous)
                        {
                            throw new PluginCredentialConflictException("The staging marker did not identify a fresh candidate credential.");
                        }
                        await lease.WriteAsync(state with
                        {
                            Phase = CredentialRotationPhase.Installing,
                            LastError = null
                        }, snapshot.ETag).ConfigureAwait(false);
                    }
                    else
                    {
                        EnsureBaselineUnchanged(state, stage.Keys);
                        if (stage.Subscription.ETag != state.ApiManagementETag)
                        {
                            await lease.WriteAsync(state with { ApiManagementETag = stage.Subscription.ETag }, snapshot.ETag).ConfigureAwait(false);
                        }
                        else
                        {
                            var candidateKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                            state = state with
                            {
                                CandidateKeySha256 = PluginSubscriptionKeys.Fingerprint(candidateKey),
                                LastError = null
                            };
                            await lease.WriteAsync(state, snapshot.ETag).ConfigureAwait(false);
                            snapshot = await lease.ReadAsync().ConfigureAwait(false);
                            await subscriptions.SetKeyAsync(serverId, state.PendingSlot,
                                candidateKey, marker,
                                state.ApiManagementETag!, lease.Token).ConfigureAwait(false);
                        }
                    }
                    return PluginCredentialRotationResult.Pending;

                case CredentialRotationPhase.Installing:
                    var installation = await ReadStableAsync(serverId, lease.Token).ConfigureAwait(false);
                    EnsureCandidateUnchanged(state, installation.Keys);
                    var installError = await install(
                        new PluginCredentialCandidate(installation.Keys.Get(state.PendingSlot), state.RotationId),
                        lease.Token).ConfigureAwait(false);
                    await lease.WriteAsync(state with
                    {
                        Phase = installError is null ? CredentialRotationPhase.WaitingReceipt : CredentialRotationPhase.Installing,
                        LastError = installError is null ? null : "Plugin installation failed; the old credential remains valid."
                    }, snapshot.ETag).ConfigureAwait(false);
                    return PluginCredentialRotationResult.Pending;

                case CredentialRotationPhase.WaitingReceipt:
                    var accepted = await ReadStableAsync(serverId, lease.Token).ConfigureAwait(false);
                    EnsureCandidateUnchanged(state, accepted.Keys);
                    var receiptError = await verifyReceipt(
                        new PluginCredentialCandidate(accepted.Keys.Get(state.PendingSlot), state.RotationId), lease.Token).ConfigureAwait(false);
                    if (receiptError is not null)
                    {
                        await lease.WriteAsync(state with { LastError = receiptError[..Math.Min(receiptError.Length, 512)] }, snapshot.ETag).ConfigureAwait(false);
                        return PluginCredentialRotationResult.Pending;
                    }
                    if (state.ActiveSlot is null)
                    {
                        await CompleteAsync(lease, snapshot).ConfigureAwait(false);
                        return PluginCredentialRotationResult.Complete;
                    }
                    if (accepted.Keys.Fingerprint(state.ActiveSlot.Value) != state.ActiveKeySha256)
                    {
                        if (accepted.Subscription.DisplayName != ApiManagementPluginSubscriptions.OperationMarker(serverId, state.RotationId, true))
                        {
                            throw new PluginCredentialConflictException("The old credential changed without a matching retirement marker.");
                        }
                        await CompleteAsync(lease, snapshot).ConfigureAwait(false);
                        return PluginCredentialRotationResult.Complete;
                    }
                    await subscriptions.SetKeyAsync(serverId, state.ActiveSlot.Value,
                        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
                        ApiManagementPluginSubscriptions.OperationMarker(serverId, state.RotationId, true),
                        accepted.Subscription.ETag, lease.Token).ConfigureAwait(false);
                    return PluginCredentialRotationResult.Pending;

                case CredentialRotationPhase.Complete:
                    return PluginCredentialRotationResult.Complete;

                default:
                    throw new PluginCredentialConflictException("Unsupported credential journal phase.");
            }
        }
        catch (PluginCredentialConflictException ex)
        {
            await lease.WriteAsync(state with { Conflict = ex.Message }, snapshot.ETag).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Credential rotation step failed for server {ServerId}; retaining operation and current credentials", serverId);
            await lease.WriteAsync(state with { LastError = "Credential rotation step failed; retrying without invalidating the current credential." }, snapshot.ETag).ConfigureAwait(false);
            return PluginCredentialRotationResult.Pending;
        }
    }

    private async Task<(PluginSubscription Subscription, PluginSubscriptionKeys Keys)> ReadStableAsync(Guid serverId, CancellationToken ct)
    {
        var before = await subscriptions.GetAsync(serverId, ct).ConfigureAwait(false) ??
            throw new PluginCredentialConflictException("The server subscription disappeared.");
        var keys = await subscriptions.GetKeysAsync(serverId, ct).ConfigureAwait(false);
        var after = await subscriptions.GetAsync(serverId, ct).ConfigureAwait(false) ??
            throw new PluginCredentialConflictException("The server subscription disappeared.");
        if (before.ETag != after.ETag)
        {
            throw new InvalidOperationException("APIM subscription changed while reading its keys; retrying the snapshot.");
        }
        return (after, keys);
    }

    private static void EnsureCandidateUnchanged(PluginCredentialState state, PluginSubscriptionKeys keys)
    {
        if (state.CandidateKeySha256 is null || keys.Fingerprint(state.PendingSlot) != state.CandidateKeySha256)
        {
            throw new PluginCredentialConflictException("The staged credential changed; no old key will be revoked.");
        }
    }

    private static void EnsureOtherSlotUnchanged(PluginCredentialState state, PluginSubscriptionKeys keys)
    {
        var other = state.PendingSlot == PluginCredentialSlot.Primary ? PluginCredentialSlot.Secondary : PluginCredentialSlot.Primary;
        var expected = other == PluginCredentialSlot.Primary ? state.BaselinePrimarySha256 : state.BaselineSecondarySha256;
        if (keys.Fingerprint(other) != expected)
        {
            throw new PluginCredentialConflictException("The untouched subscription key changed during staging.");
        }
    }

    private static void EnsureBaselineUnchanged(PluginCredentialState state, PluginSubscriptionKeys keys)
    {
        if (keys.Fingerprint(PluginCredentialSlot.Primary) != state.BaselinePrimarySha256 ||
            keys.Fingerprint(PluginCredentialSlot.Secondary) != state.BaselineSecondarySha256)
        {
            throw new PluginCredentialConflictException("An ambiguous or external credential update requires explicit recovery.");
        }
    }

    private static Task CompleteAsync(IPluginCredentialJournalLease lease, PluginCredentialSnapshot snapshot) =>
        lease.WriteAsync(snapshot.State with
        {
            Phase = CredentialRotationPhase.Complete,
            ActiveSlot = snapshot.State.PendingSlot,
            ActiveKeySha256 = snapshot.State.CandidateKeySha256,
            LastError = null
        }, snapshot.ETag);
}
