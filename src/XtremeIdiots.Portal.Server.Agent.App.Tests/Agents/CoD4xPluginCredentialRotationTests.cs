using System.Text.Json;

using Azure;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using XtremeIdiots.Portal.Server.Agent.App.Agents;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Agents;

public class CoD4xPluginCredentialRotationTests
{
    [Fact]
    public async Task UnloadCheck_DoesNotCreateJournalForLegacyServer()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId);
        var journal = new Journal(serverId);

        Assert.True(await Create(journal, api).CanFinalizeWithoutRotationAsync(serverId, "unload", CancellationToken.None));

        Assert.Equal(0, journal.Acquires);
        Assert.Null(journal.State.OperationId);
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public async Task UnloadCheck_AllowsCompletedRotationId()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId);
        var journal = CreateActiveJournal(serverId, api);
        var before = journal.State;

        Assert.True(await Create(journal, api).CanFinalizeWithoutRotationAsync(serverId, "previous", CancellationToken.None));

        Assert.Equal(before, journal.State);
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public async Task UnloadCheck_WaitsWhenTheJournalIsLeased()
    {
        var serverId = Guid.NewGuid();
        var journal = new Mock<IPluginCredentialJournal>(MockBehavior.Strict);
        journal.Setup(x => x.ExistsAsync(serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        journal.Setup(x => x.TryAcquireAsync(serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IPluginCredentialJournalLease?)null);
        var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
        var rotation = new CoD4xPluginCredentialRotation(new CoD4xPluginCredentialOptions(),
            journal.Object, subscriptions.Object, NullLogger<CoD4xPluginCredentialRotation>.Instance);

        Assert.False(await rotation.CanFinalizeWithoutRotationAsync(serverId, "unload", CancellationToken.None));
        subscriptions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UnloadCheck_PropagatesLeaseLossAfterReading()
    {
        var serverId = Guid.NewGuid();
        using var leaseCancellation = new CancellationTokenSource();
        var lease = new Mock<IPluginCredentialJournalLease>();
        lease.SetupGet(x => x.Token).Returns(leaseCancellation.Token);
        lease.Setup(x => x.ReadAsync()).Returns(() =>
        {
            leaseCancellation.Cancel();
            return Task.FromResult(new PluginCredentialSnapshot(new PluginCredentialState
            {
                ServerId = serverId,
                OperationId = "other"
            }, new ETag("current")));
        });
        lease.Setup(x => x.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var journal = new Mock<IPluginCredentialJournal>();
        journal.Setup(x => x.ExistsAsync(serverId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        journal.Setup(x => x.TryAcquireAsync(serverId, It.IsAny<CancellationToken>())).ReturnsAsync(lease.Object);
        var subscriptions = new Mock<IApiManagementPluginSubscriptions>(MockBehavior.Strict);
        var rotation = new CoD4xPluginCredentialRotation(new CoD4xPluginCredentialOptions(),
            journal.Object, subscriptions.Object, NullLogger<CoD4xPluginCredentialRotation>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            rotation.CanFinalizeWithoutRotationAsync(serverId, "unload", CancellationToken.None));
        subscriptions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rotation_InvalidNewRequestDoesNotStartOrChangeExistingCredentials(bool previouslyManaged)
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = previouslyManaged };
        var journal = previouslyManaged ? CreateActiveJournal(serverId, api) : new Journal(serverId);
        var initialState = journal.State;
        var service = Create(journal, api);

        var result = await service.ExecuteAsync(serverId, "new", "v0.5.1",
            (_, _) => throw new InvalidOperationException("Must not install."),
            (_, _) => throw new InvalidOperationException("Must not verify."),
            CancellationToken.None, "Operation request is missing artifactPath.");

        Assert.Equal(PluginCredentialRotationResult.InvalidRequest, result);
        Assert.Equal(initialState, journal.State);
        Assert.Equal(previouslyManaged ? 1 : 0, journal.Acquires);
        Assert.Equal(0, api.Creates);
        Assert.Equal(0, api.Writes);
        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
        Assert.Equal("original-secondary", api.Keys.Get(PluginCredentialSlot.Secondary));
    }

    [Fact]
    public async Task Rotation_ExistingOperationCanRecoverAfterArtifactValidationFails()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        string? artifactError = null;
        var proof = false;
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            (_, _) => Task.FromResult(artifactError),
            (_, _) => Task.FromResult(proof ? null : "No proof."),
            CancellationToken.None, artifactError);
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.Installing);
        var candidate = api.Keys.Get(PluginCredentialSlot.Secondary);
        artifactError = "Operation request is missing artifactPath.";

        Assert.Equal(PluginCredentialRotationResult.Pending, await Tick());
        Assert.Equal(CredentialRotationPhase.Installing, journal.State.Phase);
        Assert.Contains("old credential remains valid", journal.State.LastError);
        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));

        artifactError = null;
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.WaitingReceipt);
        artifactError = "Operation request is missing artifactPath.";
        proof = true;
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.Complete);

        Assert.Equal(candidate, api.Keys.Get(PluginCredentialSlot.Secondary));
        Assert.Equal(2, api.Writes);
    }

    [Theory]
    [InlineData("Provisioning")]
    [InlineData("StagePrepared")]
    [InlineData("Installing")]
    [InlineData("WaitingReceipt")]
    public async Task Rotation_PausesAndResumesExistingOperationWhenPreflightChanges(string phaseName)
    {
        var phase = Enum.Parse<CredentialRotationPhase>(phaseName);
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        var installs = 0;
        var verifies = 0;
        Task<string?> Install(PluginCredentialCandidate _, CancellationToken __)
        {
            installs++;
            return Task.FromResult<string?>(null);
        }
        Task<string?> Verify(PluginCredentialCandidate _, CancellationToken __)
        {
            verifies++;
            return Task.FromResult<string?>(null);
        }
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            Install, Verify, CancellationToken.None);
        await UntilAsync(Tick, () => journal.State.Phase == phase);
        var before = journal.State;
        var writes = api.Writes;
        var previousInstalls = installs;
        var previousVerifies = verifies;

        var result = await service.ExecuteAsync(serverId, "next", string.Empty, Install, Verify,
            CancellationToken.None, "Operation validation failed.", pauseExistingOnValidationError: true);

        Assert.Equal(PluginCredentialRotationResult.Pending, result);
        Assert.Equal(before, journal.State);
        Assert.Equal(writes, api.Writes);
        Assert.Equal(previousInstalls, installs);
        Assert.Equal(previousVerifies, verifies);
        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.Complete);
    }

    [Fact]
    public async Task Rotation_ChangedTargetCanBeRestoredWithoutLosingTheStagedOperation()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        Task<PluginCredentialRotationResult> Tick(string target) => service.ExecuteAsync(serverId, "next", target,
            (_, _) => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>(null), CancellationToken.None);
        await UntilAsync(() => Tick("v0.5.1"), () => journal.State.Phase == CredentialRotationPhase.Installing);
        var before = journal.State;
        var writes = api.Writes;

        Assert.Equal(PluginCredentialRotationResult.Pending, await Tick("v0.5.2"));

        Assert.Equal(before, journal.State);
        Assert.Equal(writes, api.Writes);
        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
        await UntilAsync(() => Tick("v0.5.1"), () => journal.State.Phase == CredentialRotationPhase.Complete);
    }

    [Fact]
    public async Task Rotation_KeepsOldKeyUntilProofAndSameVersionNewOperationRotatesAgain()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId);
        var journal = new Journal(serverId);
        var service = Create(journal, api);
        var proof = false;
        var installations = 0;
        Task<string?> Install(PluginCredentialCandidate candidate, CancellationToken _)
        {
            installations++;
            Assert.Equal(api.Keys.Get(journal.State.PendingSlot), candidate.Key);
            return Task.FromResult<string?>(null);
        }
        Task<string?> Verify(PluginCredentialCandidate candidate, CancellationToken _) =>
            Task.FromResult(proof ? null : "Waiting for accepted request.");
        Task<PluginCredentialRotationResult> Tick(string operation) =>
            service.ExecuteAsync(serverId, operation, "v0.5.1", Install, Verify, CancellationToken.None);

        await UntilAsync(() => Tick("first"), () => journal.State.Phase == CredentialRotationPhase.WaitingReceipt);
        Assert.Equal(1, api.Creates);
        Assert.Equal(1, installations);
        Assert.Equal(1, api.Writes);
        Assert.Equal(PluginCredentialRotationResult.Pending, await Tick("first"));
        proof = true;
        Assert.Equal(PluginCredentialRotationResult.Complete, await Tick("first"));
        var activeKey = api.Keys.Get(PluginCredentialSlot.Primary);
        Assert.Equal(PluginCredentialRotationResult.Complete, await Tick("first"));
        Assert.Equal(1, installations);

        proof = false;
        await UntilAsync(() => Tick("second"), () => journal.State.Phase == CredentialRotationPhase.WaitingReceipt);
        Assert.Equal(2, installations);
        Assert.Equal(activeKey, api.Keys.Get(PluginCredentialSlot.Primary));
        await Tick("second");
        Assert.Equal(activeKey, api.Keys.Get(PluginCredentialSlot.Primary));
        proof = true;
        await UntilAsync(() => Tick("second"), () => journal.State.Phase == CredentialRotationPhase.Complete);
        Assert.NotEqual(activeKey, api.Keys.Get(PluginCredentialSlot.Primary));
        Assert.Equal(3, api.Writes);

        var persisted = JsonSerializer.Serialize(journal.State);
        Assert.DoesNotContain(activeKey, persisted);
        Assert.DoesNotContain(api.Keys.Get(PluginCredentialSlot.Primary), persisted);
        Assert.DoesNotContain(api.Keys.Get(PluginCredentialSlot.Secondary), persisted);
    }

    [Fact]
    public async Task Rotation_LostStageResponseRecoversWithoutRegeneratingCandidate()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { FailAfterNextWrite = true };
        var journal = new Journal(serverId);
        var service = Create(journal, api);
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "install", "v0.5.1",
            (_, _) => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>("No proof."), CancellationToken.None);

        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.WaitingReceipt);

        Assert.Equal(1, api.Writes);
        Assert.Equal(api.Keys.Fingerprint(journal.State.PendingSlot), journal.State.CandidateKeySha256);
        Assert.Equal("original-secondary", api.Keys.Get(PluginCredentialSlot.Secondary));
    }

    [Fact]
    public async Task Rotation_PersistsCandidateFingerprintBeforePatching()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        var checkedFingerprint = false;
        api.BeforeWrite = (slot, key) =>
        {
            Assert.Equal(PluginCredentialSlot.Secondary, slot);
            Assert.Equal(PluginSubscriptionKeys.Fingerprint(key), journal.State.CandidateKeySha256);
            Assert.DoesNotContain(key, JsonSerializer.Serialize(journal.State));
            checkedFingerprint = true;
        };
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            (_, _) => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>("No proof."), CancellationToken.None);

        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.Installing);

        Assert.True(checkedFingerprint);
        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
    }

    [Fact]
    public async Task Rotation_ExternallyReplacedStagedKeyIsNotAdopted()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            (_, _) => throw new InvalidOperationException("The substituted key must not be installed."),
            (_, _) => throw new InvalidOperationException("The substituted key must not be verified."), CancellationToken.None);
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.StagePrepared && api.Writes == 1);
        api.ReplaceKeyExternally(PluginCredentialSlot.Secondary, "external-candidate");

        await Assert.ThrowsAsync<PluginCredentialConflictException>(Tick);

        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
        Assert.Equal(1, api.Writes);
        Assert.NotNull(journal.State.Conflict);
    }

    [Fact]
    public async Task Rotation_InterruptedBeforeStagePatchRegeneratesSafely()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true, FailBeforeNextWrite = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            (_, _) => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>("No proof."), CancellationToken.None);
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.StagePrepared &&
            journal.State.CandidateKeySha256 is not null && api.Writes == 0);
        var attemptedFingerprint = journal.State.CandidateKeySha256;
        var rotationId = journal.State.RotationId;

        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.WaitingReceipt);

        Assert.Equal(rotationId, journal.State.RotationId);
        Assert.NotEqual(attemptedFingerprint, journal.State.CandidateKeySha256);
        Assert.Equal(api.Keys.Fingerprint(PluginCredentialSlot.Secondary), journal.State.CandidateKeySha256);
        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
        Assert.Equal(1, api.Writes);
    }

    [Fact]
    public async Task Rotation_LatePreviousStagePatchFailsClosedWithoutRetiringOldKey()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true, FailBeforeNextWrite = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        string? firstCandidate = null;
        api.BeforeWrite = (slot, key) =>
        {
            if (firstCandidate is null)
            {
                firstCandidate = key;
            }
            else
            {
                api.ReplaceKeyExternally(slot, firstCandidate,
                    ApiManagementPluginSubscriptions.OperationMarker(serverId, journal.State.RotationId, false));
            }
        };
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            (_, _) => throw new InvalidOperationException("The delayed candidate must not be installed."),
            (_, _) => throw new InvalidOperationException("The delayed candidate must not be verified."), CancellationToken.None);
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.StagePrepared &&
            journal.State.CandidateKeySha256 is not null && api.Writes == 0);
        Assert.NotNull(firstCandidate);
        var firstFingerprint = journal.State.CandidateKeySha256;

        await Tick();
        Assert.NotEqual(firstFingerprint, journal.State.CandidateKeySha256);
        await Assert.ThrowsAsync<PluginCredentialConflictException>(Tick);

        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
        Assert.Equal(firstCandidate, api.Keys.Get(PluginCredentialSlot.Secondary));
        Assert.Equal(0, api.Writes);
        Assert.NotNull(journal.State.Conflict);
    }

    [Fact]
    public async Task Rotation_StaleStagingETagRetriesWithoutChangingActiveKey()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true, ConflictNextWrite = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            (_, _) => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>("No proof."), CancellationToken.None);
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.StagePrepared &&
            journal.State.CandidateKeySha256 is not null);
        var firstFingerprint = journal.State.CandidateKeySha256;

        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.WaitingReceipt);

        Assert.NotEqual(firstFingerprint, journal.State.CandidateKeySha256);
        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
        Assert.Equal(api.Keys.Fingerprint(PluginCredentialSlot.Secondary), journal.State.CandidateKeySha256);
        Assert.Equal(1, api.Writes);
    }

    [Fact]
    public async Task Rotation_LeaseLossAfterJournalingCandidatePreventsStagePatch()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        using var leaseLost = new CancellationTokenSource();
        journal.Token = leaseLost.Token;
        journal.AfterWrite = state =>
        {
            if (state.Phase == CredentialRotationPhase.StagePrepared && state.CandidateKeySha256 is not null)
            {
                leaseLost.Cancel();
            }
        };
        var attemptedPatch = false;
        api.BeforeWrite = (_, _) => attemptedPatch = true;
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            (_, _) => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>("No proof."), CancellationToken.None);
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.StagePrepared);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(Tick);

        Assert.NotNull(journal.State.CandidateKeySha256);
        Assert.False(attemptedPatch);
        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
        Assert.Equal("original-secondary", api.Keys.Get(PluginCredentialSlot.Secondary));
    }

    [Fact]
    public async Task Rotation_LostRetirementResponseRecoversWithoutRevokingCandidate()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            (_, _) => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>(null), CancellationToken.None);
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.WaitingReceipt);
        var candidate = api.Keys.Get(PluginCredentialSlot.Secondary);
        api.FailAfterNextWrite = true;

        Assert.Equal(PluginCredentialRotationResult.Pending, await Tick());
        Assert.Equal(PluginCredentialRotationResult.Complete, await Tick());

        Assert.Equal(2, api.Writes);
        Assert.Equal(candidate, api.Keys.Get(PluginCredentialSlot.Secondary));
        Assert.Equal(PluginCredentialSlot.Secondary, journal.State.ActiveSlot);
    }

    [Fact]
    public async Task Rotation_StaleRetirementETagKeepsBothKeysAndRetriesOnlyAfterFreshProof()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        var proof = true;
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            (_, _) => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult(proof ? null : "Proof is unavailable."), CancellationToken.None);
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.WaitingReceipt);
        var candidate = api.Keys.Get(PluginCredentialSlot.Secondary);
        api.ConflictNextWrite = true;

        Assert.Equal(PluginCredentialRotationResult.Pending, await Tick());
        Assert.Equal(1, api.Writes);
        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
        proof = false;
        await Tick();
        Assert.Equal(1, api.Writes);
        proof = true;
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.Complete);

        Assert.Equal(2, api.Writes);
        Assert.Equal(candidate, api.Keys.Get(PluginCredentialSlot.Secondary));
        Assert.NotEqual("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
    }

    [Fact]
    public async Task Rotation_UnmarkedOldKeyChangeCannotMasqueradeAsRecoveredRetirement()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true };
        var journal = CreateActiveJournal(serverId, api);
        var service = Create(journal, api);
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "next", "v0.5.1",
            (_, _) => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>(null), CancellationToken.None);
        await UntilAsync(Tick, () => journal.State.Phase == CredentialRotationPhase.WaitingReceipt);
        var candidate = api.Keys.Get(PluginCredentialSlot.Secondary);
        api.Keys = new PluginSubscriptionKeys("external-update", candidate);

        await Assert.ThrowsAsync<PluginCredentialConflictException>(Tick);

        Assert.Equal(1, api.Writes);
        Assert.Equal(candidate, api.Keys.Get(PluginCredentialSlot.Secondary));
        Assert.NotEqual(CredentialRotationPhase.Complete, journal.State.Phase);
    }

    [Fact]
    public async Task Rotation_ChangedCandidateOrOverlappingOperationFailsWithoutRetiringOldKey()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId);
        var journal = new Journal(serverId);
        var service = Create(journal, api);
        Task<PluginCredentialRotationResult> Tick(string operation) => service.ExecuteAsync(serverId, operation, "v0.5.1",
            (_, _) => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>(null), CancellationToken.None);
        await UntilAsync(() => Tick("one"), () => journal.State.Phase == CredentialRotationPhase.WaitingReceipt);
        var writes = api.Writes;

        await Assert.ThrowsAsync<PluginCredentialConflictException>(() => Tick("two"));
        api.Keys = new PluginSubscriptionKeys("externally-replaced", "original-secondary");
        await Assert.ThrowsAsync<PluginCredentialConflictException>(() => Tick("one"));

        Assert.Equal(writes, api.Writes);
        Assert.NotNull(journal.State.Conflict);
    }

    [Fact]
    public async Task Rotation_ExistingSubscriptionWithoutJournalCannotOverwriteAnUnknownActiveKey()
    {
        var serverId = Guid.NewGuid();
        var api = new Subscriptions(serverId) { Exists = true };
        var journal = new Journal(serverId);
        var service = Create(journal, api);
        Task<PluginCredentialRotationResult> Tick() => service.ExecuteAsync(serverId, "install", "v0.5.1",
            (_, _) => throw new InvalidOperationException("Must not install."),
            (_, _) => throw new InvalidOperationException("Must not probe."), CancellationToken.None);
        await Tick();

        await Assert.ThrowsAsync<PluginCredentialConflictException>(Tick);

        Assert.Equal(0, api.Creates);
        Assert.Equal(0, api.Writes);
        Assert.Equal("original-primary", api.Keys.Get(PluginCredentialSlot.Primary));
        Assert.Equal("original-secondary", api.Keys.Get(PluginCredentialSlot.Secondary));
    }

    private static CoD4xPluginCredentialRotation Create(Journal journal, Subscriptions api) =>
        new(new CoD4xPluginCredentialOptions { Enabled = true }, journal, api, NullLogger<CoD4xPluginCredentialRotation>.Instance);

    private static Journal CreateActiveJournal(Guid serverId, Subscriptions api) =>
        new(serverId)
        {
            State = new PluginCredentialState
            {
                ServerId = serverId,
                OperationId = "previous",
                RotationId = Guid.NewGuid(),
                TargetVersion = "v0.5.1",
                Phase = CredentialRotationPhase.Complete,
                ActiveSlot = PluginCredentialSlot.Primary,
                PendingSlot = PluginCredentialSlot.Primary,
                ActiveKeySha256 = api.Keys.Fingerprint(PluginCredentialSlot.Primary),
                CandidateKeySha256 = api.Keys.Fingerprint(PluginCredentialSlot.Primary),
                BaselinePrimarySha256 = api.Keys.Fingerprint(PluginCredentialSlot.Primary),
                BaselineSecondarySha256 = api.Keys.Fingerprint(PluginCredentialSlot.Secondary)
            }
        };

    private static async Task UntilAsync(Func<Task<PluginCredentialRotationResult>> tick, Func<bool> done)
    {
        for (var i = 0; i < 16 && !done(); i++)
        {
            await tick();
        }
        Assert.True(done(), "The expected durable phase was not reached.");
    }

    private sealed class Journal(Guid serverId) : IPluginCredentialJournal, IPluginCredentialJournalLease
    {
        private int _version;
        public PluginCredentialState State { get; set; } = new() { ServerId = serverId };
        public CancellationToken Token { get; set; }
        public Action<PluginCredentialState>? AfterWrite { get; set; }
        public int Acquires { get; private set; }
        public Task<bool> ExistsAsync(Guid _, CancellationToken ct) => Task.FromResult(State.OperationId is not null);
        public Task<IPluginCredentialJournalLease?> TryAcquireAsync(Guid _, CancellationToken ct)
        {
            Acquires++;
            return Task.FromResult<IPluginCredentialJournalLease?>(this);
        }
        public Task<PluginCredentialSnapshot> ReadAsync()
        {
            Token.ThrowIfCancellationRequested();
            return Task.FromResult(new PluginCredentialSnapshot(State, new ETag(_version.ToString())));
        }
        public Task WriteAsync(PluginCredentialState state, ETag expectedETag)
        {
            Token.ThrowIfCancellationRequested();
            Assert.Equal(new ETag(_version.ToString()), expectedETag);
            State = state;
            _version++;
            AfterWrite?.Invoke(state);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Subscriptions(Guid serverId) : IApiManagementPluginSubscriptions
    {
        private int _etag;
        private string _name = ApiManagementPluginSubscriptions.OwnerPrefix(serverId);
        public bool Exists { get; set; }
        public int Creates { get; private set; }
        public int Writes { get; private set; }
        public bool FailAfterNextWrite { get; set; }
        public bool FailBeforeNextWrite { get; set; }
        public bool ConflictNextWrite { get; set; }
        public Action<PluginCredentialSlot, string>? BeforeWrite { get; set; }
        public PluginSubscriptionKeys Keys { get; set; } = new("original-primary", "original-secondary");
        public Task<PluginSubscription?> GetAsync(Guid _, CancellationToken ct) =>
            Task.FromResult(Exists ? new PluginSubscription($"\"{_etag}\"", _name) : null);
        public Task<PluginSubscriptionKeys> GetKeysAsync(Guid _, CancellationToken ct) => Task.FromResult(Keys);
        public Task CreateAsync(Guid _, Guid rotationId, CancellationToken ct)
        {
            Assert.False(Exists);
            Exists = true;
            _name = ApiManagementPluginSubscriptions.BootstrapMarker(serverId, rotationId);
            Creates++;
            return Task.CompletedTask;
        }
        public Task<bool> SetKeyAsync(Guid _, PluginCredentialSlot slot, string key, string marker, string etag, CancellationToken ct)
        {
            BeforeWrite?.Invoke(slot, key);
            if (FailBeforeNextWrite)
            {
                FailBeforeNextWrite = false;
                throw new HttpRequestException("Stage request was interrupted before reaching APIM.");
            }
            if (ConflictNextWrite)
            {
                ConflictNextWrite = false;
                _etag++;
                return Task.FromResult(false);
            }
            if (etag != $"\"{_etag}\"")
            {
                return Task.FromResult(false);
            }
            Keys = slot == PluginCredentialSlot.Primary
                ? new PluginSubscriptionKeys(key, Keys.Get(PluginCredentialSlot.Secondary))
                : new PluginSubscriptionKeys(Keys.Get(PluginCredentialSlot.Primary), key);
            _name = marker;
            _etag++;
            Writes++;
            if (FailAfterNextWrite)
            {
                FailAfterNextWrite = false;
                throw new HttpRequestException("Lost APIM response.");
            }
            return Task.FromResult(true);
        }

        public void ReplaceKeyExternally(PluginCredentialSlot slot, string key, string? marker = null)
        {
            Keys = slot == PluginCredentialSlot.Primary
                ? new PluginSubscriptionKeys(key, Keys.Get(PluginCredentialSlot.Secondary))
                : new PluginSubscriptionKeys(Keys.Get(PluginCredentialSlot.Primary), key);
            _name = marker ?? _name;
            _etag++;
        }
    }
}
