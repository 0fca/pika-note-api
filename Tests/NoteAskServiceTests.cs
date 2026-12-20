extern alias noteapi;

using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using Xunit;
using Note = noteapi::Pika.Domain.Notes.Data.Note;

namespace PikaNoteAPI.Tests;

public sealed class NoteAskServiceTests
{
    [Theory]
    [InlineData("Is there any note about WireGuard?", "en")]
    [InlineData("Czy jest notatka o WireGuard?", "pl")]
    public async Task BodyEvidenceProducesDeterministicFoundWithoutInference(string question, string language)
    {
        using var fixture = new NoteAskFixture();
        fixture.Add("Infrastructure configuration", "<p>WireGuard peers are configured here.</p>");
        var result = await fixture.Ask(question, language);
        Assert.Equal("found", result.Status);
        Assert.True(result.RetrievalComplete);
        Assert.Equal("Infrastructure configuration", Assert.Single(result.Sources).Title);
        Assert.True(NoteAskAnswerRules.Valid(result.Answer));
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Theory]
    [InlineData("Database", "en")]
    [InlineData("Recovery", "en")]
    [InlineData("Database recovery", "en")]
    [InlineData("Find my notes about database", "en")]
    [InlineData("Czy mam notatkę o Database?", "pl")]
    public async Task VerifiedTitleDiscoveryDoesNotCallInference(string question, string language)
    {
        using var fixture = new NoteAskFixture();
        fixture.Add("Database recovery", "<p>Daily backups are retained for 14 days.</p>");
        var result = await fixture.Ask(question, language);
        Assert.Equal("found", result.Status);
        Assert.Equal("Database recovery", Assert.Single(result.Sources).Title);
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Fact]
    public async Task ExactTitleOutranksPartialTitleAndBodyMatches()
    {
        using var fixture = new NoteAskFixture();
        fixture.Add("Database recovery", "<p>Backups are retained for 14 days.</p>");
        fixture.Add("Database", "<p>Database overview.</p>");
        var result = await fixture.Ask("Database");
        Assert.Equal("Database", Assert.Single(result.Sources).Title);
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Theory]
    [InlineData("How are database backups retained?")]
    [InlineData("Summarize database recovery")]
    [InlineData("Backups")]
    public async Task AnalyticalAndAmbiguousBodyQueriesStillCallInference(string question)
    {
        using var fixture = new NoteAskFixture();
        fixture.Add("Database recovery", "<p>Database backups are retained for 14 days.</p>");
        fixture.Inference.Setup(value => value.Answer(question, It.IsAny<IReadOnlyList<NoteAskEvidence>>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new GroundedAnswer("found", "Backups are retained for 14 days.", ["S1"]));
        var result = await fixture.Ask(question);
        Assert.Equal("found", result.Status);
        fixture.Inference.Verify(value => value.Answer(question, It.IsAny<IReadOnlyList<NoteAskEvidence>>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TitleDiscoveryCannotBypassCanonicalVerification()
    {
        using var fixture = new NoteAskFixture();
        var note = fixture.Add("Database recovery", "<p>Daily backups.</p>");
        Assert.Equal("found", (await fixture.Ask("Database")).Status);
        fixture.Core.Setup(value => value.Content("user", fixture.Bucket, note.Note.MachineName, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoteAskException(404, "missing", "Missing."));
        var result = await fixture.Ask("Database");
        Assert.NotEqual("found", result.Status);
        Assert.Empty(result.Sources);
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Fact]
    public async Task WarmMatchUsesExistingEvidenceWithoutFullRefresh()
    {
        using var fixture = new NoteAskFixture();
        fixture.Add("Infrastructure", "<p>WireGuard peers.</p>");
        Assert.Equal("found", (await fixture.Ask("WireGuard")).Status);
        fixture.Metadata.Invocations.Clear();
        fixture.Index.Invocations.Clear();
        var result = await fixture.Ask("WireGuard");
        Assert.Equal("found", result.Status);
        Assert.False(result.RetrievalComplete);
        fixture.Metadata.Verify(value => value.Page(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never);
        fixture.Index.Verify(value => value.Activate(It.IsAny<NoteAskDocument>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmedMutationIndexesSubmittedContentWithoutDownloadingIt()
    {
        using var fixture = new NoteAskFixture();
        var snapshot = fixture.Add("Infrastructure", "<p>WireGuard peers.</p>");
        var options = Microsoft.Extensions.Options.Options.Create(fixture.Options);
        var coordinator = new NoteAskIndexCoordinator(fixture.Metadata.Object, fixture.Core.Object,
            fixture.Index.Object, new NoteAskExtractor(options), options);
        await coordinator.IndexConfirmedMutation("user", snapshot.Note.Id, fixture.Bucket.ToString(),
            snapshot.Note.ContentRevision!, fixture.Content[snapshot.Note.MachineName], default);
        fixture.Index.Verify(value => value.Activate(It.Is<NoteAskDocument>(d =>
            d.Revision == snapshot.Note.ContentRevision && d.ETag == snapshot.ETag),
            It.IsAny<CancellationToken>()), Times.Once);
        fixture.Core.Verify(value => value.Content(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmedMutationIndexesExplicitlyEncryptedBucket()
    {
        using var fixture = new NoteAskFixture();
        var snapshot = fixture.Add("Private", "<p>WireGuard peers.</p>");
        fixture.Core.Setup(value => value.Encryption("user", fixture.Bucket, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var options = Microsoft.Extensions.Options.Options.Create(fixture.Options);
        var coordinator = new NoteAskIndexCoordinator(fixture.Metadata.Object, fixture.Core.Object,
            fixture.Index.Object, new NoteAskExtractor(options), options);
        await coordinator.IndexConfirmedMutation("user", snapshot.Note.Id, fixture.Bucket.ToString(),
            snapshot.Note.ContentRevision!, fixture.Content[snapshot.Note.MachineName], default);
        fixture.Index.Verify(value => value.Activate(It.IsAny<NoteAskDocument>(), It.IsAny<CancellationToken>()), Times.Once);
        fixture.Index.Verify(value => value.Purge(fixture.Bucket, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task NoMatchRequiresCompleteCurrentCoverageAndNeverCallsInference()
    {
        using var fixture = new NoteAskFixture();
        fixture.Add("Gardening", "<p>Tomatoes need water.</p>");
        var result = await fixture.Ask("WireGuard");
        Assert.Equal("not_found", result.Status);
        Assert.True(result.RetrievalComplete);
        Assert.Empty(result.Sources);
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Fact]
    public async Task MaskedDocumentPreventsDefinitiveNoMatch()
    {
        using var fixture = new NoteAskFixture();
        fixture.Add("Private", """<p data-pika-mask="true">WireGuard secret</p>""");
        var result = await fixture.Ask("WireGuard");
        Assert.Equal("uncertain", result.Status);
        Assert.False(result.RetrievalComplete);
        Assert.Empty(result.Sources);
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Fact]
    public async Task StrongEvidenceCanBeFoundWithPendingDocumentsAndIncompleteScope()
    {
        using var fixture = new NoteAskFixture();
        fixture.Add("Configuration", "<p>WireGuard peer configuration.</p>");
        fixture.Add("Editing", "<p>old content</p>", state: "pending");
        var result = await fixture.Ask("WireGuard");
        Assert.Equal("found", result.Status);
        Assert.False(result.RetrievalComplete);
        Assert.Single(result.Sources);
    }

    [Fact]
    public async Task SharedEvidenceUsesExistingVerifiedIndexWithoutInference()
    {
        using var fixture = new NoteAskFixture();
        fixture.Options.SharedEvidenceEnabled = true;
        fixture.Add("Infrastructure", "<p>WireGuard peers.</p><p data-pika-mask='1'>DO_NOT_INDEX_SECRET</p>");
        var result = await fixture.Service.RetrieveEvidence("user", fixture.Bucket, "WireGuard", default);
        var passage = Assert.Single(result.Evidence);
        Assert.Equal("Infrastructure", passage.Title);
        Assert.Contains("WireGuard", passage.Text);
        Assert.DoesNotContain("DO_NOT_INDEX_SECRET", passage.Text);
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Fact]
    public async Task SharedEvidenceDenialDoesNotTouchIndex()
    {
        using var fixture = new NoteAskFixture();
        fixture.Options.SharedEvidenceEnabled = true;
        fixture.Core.Setup(value => value.Authorize("user", fixture.Bucket, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoteAskException(403, "denied", "denied"));
        var error = await Assert.ThrowsAsync<NoteAskException>(() =>
            fixture.Service.RetrieveEvidence("user", fixture.Bucket, "WireGuard", default));
        Assert.Equal(403, error.Status);
        Assert.Empty(fixture.Index.Invocations);
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Fact]
    public async Task DeniedBucketTouchesNoMetadataIndexOrInference()
    {
        using var fixture = new NoteAskFixture();
        fixture.Core.Setup(value => value.Authorize("user", fixture.Bucket, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoteAskException(403, "denied", "denied"));
        var error = await Assert.ThrowsAsync<NoteAskException>(() => fixture.Ask("WireGuard"));
        Assert.Equal(403, error.Status);
        Assert.Empty(fixture.Metadata.Invocations);
        Assert.Empty(fixture.Index.Invocations);
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Fact]
    public async Task EncryptedBucketCanProvideSanitizedEvidence()
    {
        using var fixture = new NoteAskFixture();
        fixture.Core.Setup(value => value.Encryption("user", fixture.Bucket, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        fixture.Add("Private deployment", "<p>WireGuard runs here.</p><p data-pika-mask='1'>DO_NOT_INDEX_SECRET</p>");
        var result = await fixture.Ask("WireGuard");
        Assert.Equal("found", result.Status);
        Assert.Single(result.Sources);
        fixture.Index.Verify(value => value.Activate(It.Is<NoteAskDocument>(d =>
            d.Chunks.All(text => !text.Contains("DO_NOT_INDEX_SECRET"))), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task OptedOutNoteNeverEntersIndex()
    {
        using var fixture = new NoteAskFixture();
        var note = fixture.Add("Private deployment", "<p>WireGuard secret.</p>");
        note.Note.SetIndexingEnabled(false);
        var result = await fixture.Ask("WireGuard");
        Assert.NotEqual("found", result.Status);
        Assert.Empty(result.Sources);
        fixture.Index.Verify(value => value.Activate(It.IsAny<NoteAskDocument>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.Index.Verify(value => value.Invalidate(fixture.Bucket, Guid.Parse(note.Note.Id),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task DirectCoreChangeWithUnchangedMetadataSuppressesOldEvidence()
    {
        using var fixture = new NoteAskFixture();
        var note = fixture.Add("Infrastructure", "<p>WireGuard configuration.</p>");
        var reads = 0;
        fixture.Core.Setup(value => value.Content("user", fixture.Bucket, note.Note.MachineName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++reads == 1 ? "<p>WireGuard configuration.</p>" : "<p>Gardening.</p>");
        var result = await fixture.Ask("WireGuard");
        Assert.Equal("uncertain", result.Status);
        Assert.False(result.RetrievalComplete);
        Assert.Empty(result.Sources);
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Fact]
    public async Task ChangedEvidenceDuringInferenceSuppressesModelAnswer()
    {
        using var fixture = new NoteAskFixture();
        var note = fixture.Add("Architecture", "<p>The network has two layers.</p>");
        fixture.Inference.Setup(value => value.Answer(It.IsAny<string>(), It.IsAny<IReadOnlyList<NoteAskEvidence>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                fixture.Content[note.Note.MachineName] = "<p>Gardening.</p>";
                return new GroundedAnswer("found", "Network layers are documented.", ["S1"]);
            });
        var result = await fixture.Ask("network");
        Assert.Equal("uncertain", result.Status);
        Assert.False(result.RetrievalComplete);
        Assert.Empty(result.Sources);
        fixture.Inference.Verify(value => value.Answer(It.IsAny<string>(), It.IsAny<IReadOnlyList<NoteAskEvidence>>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ResumableCursorNeverMakesPartialSweepComplete()
    {
        using var fixture = new NoteAskFixture(batch: 1);
        fixture.Add("First", "<p>Gardening.</p>");
        fixture.Add("Second", "<p>Cooking.</p>");
        var first = await fixture.Ask("WireGuard");
        var second = await fixture.Ask("WireGuard");
        Assert.Equal("uncertain", first.Status);
        Assert.Equal("uncertain", second.Status);
        Assert.False(first.RetrievalComplete);
        Assert.False(second.RetrievalComplete);
        Assert.Null(fixture.Progress!.Cursor);
    }

    [Fact]
    public async Task TotalContentOutageIsUnavailableNotSuccessfulUncertain()
    {
        using var fixture = new NoteAskFixture();
        fixture.Add("Infrastructure", "<p>WireGuard configuration.</p>");
        fixture.Core.Setup(value => value.Content("user", fixture.Bucket, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NoteAskException(503, "unavailable", "unavailable"));
        var error = await Assert.ThrowsAsync<NoteAskException>(() => fixture.Ask("WireGuard"));
        Assert.Equal(503, error.Status);
    }

    [Fact]
    public async Task AskCapacityRejectsImmediatelyWithoutAnyWork()
    {
        using var fixture = new NoteAskFixture();
        var held = new List<IDisposable>();
        for (var i = 0; i < 8; i++) held.Add(NoteAskCapacity.Enter(fixture.Capacity.Ask));
        try
        {
            var error = await Assert.ThrowsAsync<NoteAskException>(() => fixture.Ask("WireGuard"));
            Assert.Equal(429, error.Status);
            Assert.Empty(fixture.Core.Invocations);
        }
        finally { held.ForEach(lease => lease.Dispose()); }
    }

    [Fact]
    public async Task NoMatchIsDowngradedWhenAnUnmatchedCoreDocumentChangesBeforeReturn()
    {
        using var fixture = new NoteAskFixture();
        var note = fixture.Add("Unrelated", "<p>Gardening.</p>");
        var reads = 0;
        fixture.Core.Setup(value => value.Content("user", fixture.Bucket, note.Note.MachineName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++reads == 1 ? "<p>Gardening.</p>" : "<p>WireGuard configuration.</p>");
        var result = await fixture.Ask("WireGuard");
        Assert.Equal("uncertain", result.Status);
        Assert.False(result.RetrievalComplete);
        Assert.Empty(fixture.Inference.Invocations);
    }

    [Fact]
    public async Task UnrelatedChangesDuringInferenceDowngradeCoverageButPreserveVerifiedFound()
    {
        using var fixture = new NoteAskFixture();
        fixture.Add("Architecture", "<p>The network has two layers.</p>");
        var other = fixture.Add("Gardening", "<p>Tomatoes need water.</p>");
        fixture.Inference.Setup(value => value.Answer(It.IsAny<string>(), It.IsAny<IReadOnlyList<NoteAskEvidence>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                fixture.Content[other.Note.MachineName] = "<p>Other content.</p>";
                return new GroundedAnswer("found", "Network layers are documented.", ["S1"]);
            });
        var result = await fixture.Ask("network");
        Assert.Equal("found", result.Status);
        Assert.False(result.RetrievalComplete);
        Assert.Equal("Architecture", Assert.Single(result.Sources).Title);
    }

    [Fact]
    public async Task ContentEncryptionTransitionPurgesTheWholeBucketAndSuppressesEvidence()
    {
        using var fixture = new NoteAskFixture();
        var note = fixture.Add("Infrastructure", "<p>WireGuard configuration.</p>");
        fixture.Core.SetupSequence(value => value.Content("user", fixture.Bucket, note.Note.MachineName, It.IsAny<CancellationToken>()))
            .ReturnsAsync("<p>WireGuard configuration.</p>")
            .ThrowsAsync(new NoteAskException(403, "NOTE_ASK_ENCRYPTED", "Encrypted."));
        var result = await fixture.Ask("WireGuard");
        Assert.Equal("uncertain", result.Status);
        Assert.False(result.RetrievalComplete);
        Assert.Empty(result.Sources);
        fixture.Index.Verify(value => value.Purge(fixture.Bucket, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EvidenceMustMatchTheActualCurrentExtractedChunkNotOnlyDocumentHash()
    {
        using var fixture = new NoteAskFixture();
        var note = fixture.Add("Infrastructure", "<p>Gardening.</p>");
        var forged = new NoteAskCandidate(fixture.Bucket, Guid.Parse(note.Note.Id), note.Note.ContentRevision!,
            note.ETag, NoteAskIndexCoordinator.Hash("<p>Gardening.</p>"), note.Note.HumanName,
            "WireGuard configuration.", 0, 1);
        fixture.Index.Setup(value => value.Search(fixture.Bucket, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), 16,
            It.IsAny<CancellationToken>())).ReturnsAsync(new[] { forged });
        var result = await fixture.Ask("WireGuard");
        Assert.Equal("uncertain", result.Status);
        Assert.False(result.RetrievalComplete);
        Assert.Empty(result.Sources);
        Assert.Empty(fixture.Inference.Invocations);
    }
}

public sealed class WorkspaceHistoryAuthorizationTests
{
    [Fact]
    public async Task HistoryRequiresCurrentReadableNoteAndNeverQueriesIndex()
    {
        using var fixture = new NoteAskFixture();
        var note = fixture.Add("Private", "private content");
        var options = Microsoft.Extensions.Options.Options.Create(fixture.Options);
        var coordinator = new NoteAskIndexCoordinator(fixture.Metadata.Object, fixture.Core.Object,
            fixture.Index.Object, new NoteAskExtractor(options), options);
        var ids = new[] { Guid.Parse(note.Note.Id) };
        await coordinator.AuthorizeHistory(fixture.Token, fixture.Bucket, ids, default);
        fixture.Core.Verify(x => x.Content(fixture.Token, fixture.Bucket, note.Note.MachineName,
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(fixture.Index.Invocations);
        fixture.Notes.Clear();
        var error = await Assert.ThrowsAsync<NoteAskException>(() =>
            coordinator.AuthorizeHistory(fixture.Token, fixture.Bucket, ids, default));
        Assert.Equal(403, error.Status);
        fixture.Core.Verify(x => x.Content(fixture.Token, fixture.Bucket, note.Note.MachineName,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HistoryDeniesWhenBucketEncryptionCannotBeEstablished()
    {
        using var fixture = new NoteAskFixture();
        var note = fixture.Add("Private", "private content");
        fixture.Core.Setup(x => x.Encryption(fixture.Token, fixture.Bucket, It.IsAny<CancellationToken>()))
            .ReturnsAsync((bool?)null);
        var options = Microsoft.Extensions.Options.Options.Create(fixture.Options);
        var coordinator = new NoteAskIndexCoordinator(fixture.Metadata.Object, fixture.Core.Object,
            fixture.Index.Object, new NoteAskExtractor(options), options);
        var error = await Assert.ThrowsAsync<NoteAskException>(() =>
            coordinator.AuthorizeHistory(fixture.Token, fixture.Bucket, new[] { Guid.Parse(note.Note.Id) }, default));
        Assert.Equal(403, error.Status);
        fixture.Core.Verify(x => x.Content(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }
}

internal sealed class NoteAskFixture : IDisposable
{
    public Guid Bucket { get; } = Guid.NewGuid();
    public Mock<ICoreNoteReader> Core { get; } = new(MockBehavior.Strict);
    public Mock<INoteAskMetadata> Metadata { get; } = new(MockBehavior.Strict);
    public Mock<INoteAskIndex> Index { get; } = new(MockBehavior.Strict);
    public Mock<IGroundedAnswerClient> Inference { get; } = new(MockBehavior.Strict);
    public Dictionary<string, string> Content { get; } = new();
    public List<NoteAskSnapshot> Notes { get; } = [];
    public NoteAskProgress? Progress { get; private set; }
    private readonly Dictionary<Guid, NoteAskDocument> _documents = new();
    public NoteAskOptions Options { get; }
    public string Token { get; }
    public NoteAskCapacity Capacity { get; }
    public NoteAskService Service { get; }

    public NoteAskFixture(int batch = 16, string token = "user")
    {
        Token = token;
        Options = new() { Enabled = true, IndexEnabled = true, PostgresConnectionString = "synthetic", RefreshBatchSize = batch };
        var options = Microsoft.Extensions.Options.Options.Create(Options);
        Capacity = new(options);
        Core.Setup(value => value.Authorize(Token, Bucket, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Core.Setup(value => value.Encryption(Token, Bucket, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Core.Setup(value => value.Content(Token, Bucket, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Guid _, string locator, CancellationToken _) => Content[locator]);
        Metadata.Setup(value => value.Page(Bucket, It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string? cursor, int size, CancellationToken _) =>
            {
                var offset = cursor == null ? 0 : int.Parse(cursor);
                return new NoteAskPage(Notes.Skip(offset).Take(size).ToList(),
                    offset + size < Notes.Count ? (offset + size).ToString() : null);
            });
        Metadata.Setup(value => value.Read(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => Notes.SingleOrDefault(note => note.Note.Id == id));
        Index.Setup(value => value.CheckSchema(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        Index.Setup(value => value.GetProgress(Bucket, It.IsAny<CancellationToken>())).ReturnsAsync(() => Progress);
        Index.Setup(value => value.SaveProgress(Bucket, It.IsAny<NoteAskProgress>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, NoteAskProgress, CancellationToken>((_, progress, _) => Progress = progress).Returns(Task.CompletedTask);
        Index.Setup(value => value.Activate(It.IsAny<NoteAskDocument>(), It.IsAny<CancellationToken>()))
            .Callback<NoteAskDocument, CancellationToken>((document, _) => _documents[document.NoteId] = document).Returns(Task.CompletedTask);
        Index.Setup(value => value.Invalidate(Bucket, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid, CancellationToken>((_, id, _) => _documents.Remove(id)).Returns(Task.CompletedTask);
        Index.Setup(value => value.Purge(Bucket, It.IsAny<CancellationToken>()))
            .Callback(() => _documents.Clear()).Returns(Task.CompletedTask);
        Index.Setup(value => value.Search(Bucket, It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), 16, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => (IReadOnlyList<NoteAskCandidate>)_documents.Values.SelectMany(document =>
                document.Chunks.Select((text, i) => new NoteAskCandidate(Bucket, document.NoteId, document.Revision,
                    document.ETag, document.Hash, document.Title, text, i, 1))).ToList());
        var extractor = new NoteAskExtractor(options);
        var coordinator = new NoteAskIndexCoordinator(Metadata.Object, Core.Object, Index.Object, extractor, options);
        Service = new(Index.Object, Core.Object, coordinator, Inference.Object, options, Capacity);
    }

    public NoteAskSnapshot Add(string title, string content, string type = "note", string state = "ready")
    {
        var id = Guid.NewGuid();
        var note = JsonConvert.DeserializeObject<Note>(JsonConvert.SerializeObject(new
        {
            id = id.ToString("D"),
            bucketId = Bucket.ToString("D"),
            machineName = id.ToString("D"),
            humanName = title,
            type,
            contentRevision = Guid.NewGuid().ToString("D"),
            contentMutationState = state
        }))!;
        Content[note.MachineName] = content;
        var snapshot = new NoteAskSnapshot(note, "etag-" + id);
        Notes.Add(snapshot);
        return snapshot;
    }
    public Task<NoteAskResponse> Ask(string question, string? language = null) => Service.Ask(
        Token, Bucket, question, language, "trace", default);
    public void Dispose() => Capacity.Dispose();
}
