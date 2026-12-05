using System.Text.Json;
using System.Text.Json.Serialization;

using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using XtremeIdiots.Portal.Server.Agent.App.Agents;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Agents;

public class PluginCredentialJournalTests
{
    private readonly Guid _serverId = Guid.NewGuid();
    private readonly Mock<BlobServiceClient> _storage = new();
    private readonly Mock<BlobContainerClient> _container = new();
    private readonly Mock<BlobClient> _blob = new();
    private readonly Mock<BlobLeaseClient> _lease = new();
    private readonly ETag _etag = new("journal-version");

    public PluginCredentialJournalTests()
    {
        _storage.Setup(x => x.GetBlobContainerClient("server-locks")).Returns(_container.Object);
        _container.Setup(x => x.GetBlobClient($"credentials/{_serverId:D}.json")).Returns(_blob.Object);
        _blob.Setup(x => x.ExistsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(true, new Mock<Response>().Object));
        _lease.Setup(x => x.AcquireAsync(It.IsAny<TimeSpan>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(BlobsModelFactory.BlobLease(_etag, DateTimeOffset.UtcNow, "owned-lease"), new Mock<Response>().Object));
        _lease.Setup(x => x.ReleaseAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Mock<Response<ReleasedObjectInfo>>().Object);
        _blob.Setup(x => x.UploadAsync(It.IsAny<BinaryData>(), It.IsAny<BlobUploadOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Mock<Response<BlobContentInfo>>().Object);
        SetContent(JsonSerializer.Serialize(new PluginCredentialState { ServerId = _serverId }, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        }));
    }

    [Fact]
    public async Task WriteAsync_FencesTheSeparateJournalWithBothLeaseAndObservedETag()
    {
        var journal = new TestJournal(_storage.Object, _lease.Object);
        await using var owned = await journal.TryAcquireAsync(_serverId, CancellationToken.None);
        Assert.NotNull(owned);
        var snapshot = await owned.ReadAsync();

        await owned.WriteAsync(snapshot.State, snapshot.ETag);

        _blob.Verify(x => x.DownloadContentAsync(
            It.Is<BlobDownloadOptions>(o => o.Conditions.LeaseId == "owned-lease"), It.IsAny<CancellationToken>()), Times.Once);
        _blob.Verify(x => x.UploadAsync(It.IsAny<BinaryData>(),
            It.Is<BlobUploadOptions>(o => o.Conditions.LeaseId == "owned-lease" && o.Conditions.IfMatch == _etag),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("owned-lease", journal.BoundLeaseIds);
    }

    [Fact]
    public async Task WriteAsync_CancellationCannotUploadUsingExpiredOwnership()
    {
        using var cancellation = new CancellationTokenSource();
        await using var owned = await new TestJournal(_storage.Object, _lease.Object).TryAcquireAsync(_serverId, cancellation.Token);
        Assert.NotNull(owned);
        var snapshot = await owned.ReadAsync();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owned.WriteAsync(snapshot.State, snapshot.ETag));

        _blob.Verify(x => x.UploadAsync(It.IsAny<BinaryData>(), It.IsAny<BlobUploadOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WriteAsync_LostRenewalCancelsTheOperationBeforeAnyFurtherJournalWrite()
    {
        _lease.Setup(x => x.RenewAsync(null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(412, "Lease ownership changed."));
        await using var owned = await new TestJournal(_storage.Object, _lease.Object).TryAcquireAsync(_serverId, CancellationToken.None);
        Assert.NotNull(owned);
        var snapshot = await owned.ReadAsync();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = owned.Token.Register(() => lost.TrySetResult());

        await lost.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owned.WriteAsync(snapshot.State, snapshot.ETag));

        _blob.Verify(x => x.UploadAsync(It.IsAny<BinaryData>(), It.IsAny<BlobUploadOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReadAsync_RejectsAStagingJournalThatWouldOverwriteTheActiveSlot()
    {
        var fingerprint = new string('a', 64);
        SetContent(JsonSerializer.Serialize(new PluginCredentialState
        {
            ServerId = _serverId,
            OperationId = "install",
            RotationId = Guid.NewGuid(),
            TargetVersion = "v0.5.1",
            Phase = CredentialRotationPhase.StagePrepared,
            ActiveSlot = PluginCredentialSlot.Primary,
            PendingSlot = PluginCredentialSlot.Primary,
            ActiveKeySha256 = fingerprint,
            BaselinePrimarySha256 = fingerprint,
            BaselineSecondarySha256 = fingerprint,
            ApiManagementETag = "\"current\""
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } }));
        await using var owned = await new TestJournal(_storage.Object, _lease.Object).TryAcquireAsync(_serverId, CancellationToken.None);
        Assert.NotNull(owned);

        await Assert.ThrowsAsync<InvalidOperationException>(owned.ReadAsync);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task ReadAsync_RejectsInvalidCandidateFingerprintDuringStaging(string candidateFingerprint)
    {
        var fingerprint = new string('a', 64);
        SetContent(JsonSerializer.Serialize(new PluginCredentialState
        {
            ServerId = _serverId,
            OperationId = "install",
            RotationId = Guid.NewGuid(),
            TargetVersion = "v0.5.1",
            Phase = CredentialRotationPhase.StagePrepared,
            ActiveSlot = PluginCredentialSlot.Primary,
            PendingSlot = PluginCredentialSlot.Secondary,
            ActiveKeySha256 = fingerprint,
            BaselinePrimarySha256 = fingerprint,
            BaselineSecondarySha256 = fingerprint,
            CandidateKeySha256 = candidateFingerprint,
            ApiManagementETag = "\"current\""
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } }));
        await using var owned = await new TestJournal(_storage.Object, _lease.Object).TryAcquireAsync(_serverId, CancellationToken.None);
        Assert.NotNull(owned);

        await Assert.ThrowsAsync<InvalidOperationException>(owned.ReadAsync);
    }

    [Fact]
    public async Task ReadAsync_RejectsUnexpectedSecretFieldsWithoutEchoingTheirValues()
    {
        SetContent($"{{\"schemaVersion\":1,\"serverId\":\"{_serverId:D}\",\"ingestSubscriptionKey\":\"never-echo-this-key\"}}");
        await using var owned = await new TestJournal(_storage.Object, _lease.Object).TryAcquireAsync(_serverId, CancellationToken.None);
        Assert.NotNull(owned);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(owned.ReadAsync);

        Assert.DoesNotContain("never-echo-this-key", error.ToString());
    }

    private void SetContent(string content)
    {
        var details = BlobsModelFactory.BlobDownloadDetails(eTag: _etag);
        var result = BlobsModelFactory.BlobDownloadResult(BinaryData.FromString(content), details);
        _blob.Setup(x => x.DownloadContentAsync(It.IsAny<BlobDownloadOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(result, new Mock<Response>().Object));
    }

    private sealed class TestJournal(BlobServiceClient storage, BlobLeaseClient lease)
        : PluginCredentialJournal(storage, NullLogger<PluginCredentialJournal>.Instance)
    {
        public List<string?> BoundLeaseIds { get; } = [];
        internal override BlobLeaseClient GetLeaseClient(BlobClient blob, string? leaseId = null)
        {
            BoundLeaseIds.Add(leaseId);
            return lease;
        }
    }
}
