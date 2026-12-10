extern alias noteapi;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Moq;
using Newtonsoft.Json;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using PikaNoteAPI.Domain;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http.Repositories;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using PikaNoteAPI.Infrastructure.Services.Security;
using Xunit;
using Note = noteapi::Pika.Domain.Notes.Data.Note;

namespace PikaNoteAPI.Tests;

public sealed class NoteAskMutationTests
{
    [Fact]
    public async Task DurableFencePrecedesStorageWriteAndPgOutageDoesNotBlockEdit()
    {
        var fixture = new Fixture();
        var events = new List<string>();
        fixture.Metadata.Setup(value => value.Begin(fixture.Snapshot, It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("fence")).ReturnsAsync(fixture.Snapshot);
        fixture.Index.Setup(value => value.Invalidate(fixture.Bucket, fixture.Id, It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("invalidate"))
            .ThrowsAsync(new NoteAskException(503, "unavailable", "unavailable"));
        fixture.Files.Setup(value => value.UpdateNoteObject("user", "protected", fixture.Bucket.ToString(), "Updated", "new",
                It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("write")).ReturnsAsync(new UpdateNoteResultDTO
            {
                BucketId = fixture.Bucket.ToString(),
                MachineName = "protected"
            });
        fixture.Metadata.Setup(value => value.Complete(fixture.Id.ToString(), fixture.Bucket.ToString(), It.IsAny<string>(),
                "protected", "Updated", "note", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("complete")).ReturnsAsync(true);
        Assert.True(await fixture.Service.UpdateNoteAsUser(new() { Name = "Updated", Content = "new" },
            fixture.Id.ToString(), "user"));
        Assert.Equal(new[] { "fence", "invalidate", "write", "complete" }, events);
    }

    [Fact]
    public async Task FailedOrConflictingCosmosFenceNeverWritesContent()
    {
        var fixture = new Fixture();
        fixture.Metadata.Setup(value => value.Begin(fixture.Snapshot, It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync((NoteAskSnapshot?)null);
        var error = await Assert.ThrowsAsync<NoteAskException>(() => fixture.Service.UpdateNoteAsUser(
            new() { Name = "Updated", Content = "new" }, fixture.Id.ToString(), "user"));
        Assert.Equal(409, error.Status);
        Assert.Empty(fixture.Files.Invocations);
        Assert.Empty(fixture.Index.Invocations);
    }

    [Fact]
    public async Task UnconfirmedMetadataFinalizationDoesNotReturnSuccessfulEdit()
    {
        var fixture = new Fixture();
        fixture.Metadata.Setup(value => value.Begin(fixture.Snapshot, It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(fixture.Snapshot);
        fixture.Index.Setup(value => value.Invalidate(fixture.Bucket, fixture.Id, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        fixture.Files.Setup(value => value.UpdateNoteObject("user", "protected", fixture.Bucket.ToString(), "Updated", "new",
                It.IsAny<CancellationToken>())).ReturnsAsync(new UpdateNoteResultDTO
                {
                    BucketId = fixture.Bucket.ToString(),
                    MachineName = "protected"
                });
        fixture.Metadata.Setup(value => value.Complete(fixture.Id.ToString(), fixture.Bucket.ToString(), It.IsAny<string>(),
            "protected", "Updated", "note", It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var error = await Assert.ThrowsAsync<NoteAskException>(() => fixture.Service.UpdateNoteAsUser(
            new() { Name = "Updated", Content = "new" }, fixture.Id.ToString(), "user"));
        Assert.Equal(409, error.Status);
    }

    [Fact]
    public async Task DeleteRequiresBucketAuthorizationBeforeFenceOrCleanup()
    {
        var fixture = new Fixture(allowed: false);
        var error = await Assert.ThrowsAsync<NoteAskException>(() => fixture.Service.RemoveAsUser(
            "user", fixture.Id.ToString(), default));
        Assert.Equal(403, error.Status);
        fixture.Metadata.Verify(value => value.Begin(It.IsAny<NoteAskSnapshot>(), It.IsAny<string>(), true,
            It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(fixture.Index.Invocations);
    }

    [Fact]
    public async Task AnOperationCannotFinalizeAnotherWritersFence()
    {
        var note = new Note();
        note.BeginCreation("writer-one");
        Assert.False(note.CompleteContentMutation("writer-two", "locator", "Title", "note"));
        Assert.Equal("pending", note.ContentMutationState);
        Assert.True(note.CompleteContentMutation("writer-one", "locator", "Title", "note"));
        Assert.Equal("ready", note.ContentMutationState);
    }

    [Fact]
    public async Task CreationPersistsPendingMetadataBeforeCoreAndDoesNotActivateIndex()
    {
        var fixture = new Fixture();
        var events = new List<string>();
        fixture.Repository.Setup(value => value.AddAsync(It.IsAny<Note>(), It.IsAny<CancellationToken>()))
            .Callback<Note, CancellationToken>((note, _) =>
            {
                Assert.Equal("pending", note.ContentMutationState);
                Assert.NotNull(note.ContentMutationId);
                events.Add("metadata");
            }).ReturnsAsync((Note note, CancellationToken _) => note);
        fixture.Files.Setup(value => value.CreateNoteObject("user", It.IsAny<string>(), fixture.Bucket.ToString(), "New", "content",
                It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("write")).ReturnsAsync(new AddNoteResultDTO
            {
                BucketId = fixture.Bucket.ToString(),
                MachineName = "protected"
            });
        fixture.Metadata.Setup(value => value.Complete(It.IsAny<string>(), fixture.Bucket.ToString(), It.IsAny<string>(),
                "protected", "New", "note", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("ready")).ReturnsAsync(true);
        var input = new NoteAddUpdateDto { Name = "New", Content = "content" };
        input.UpdateBucketId(fixture.Bucket.ToString().ToUpperInvariant());
        Assert.NotNull(await fixture.Service.Add("user", input));
        Assert.Equal(new[] { "metadata", "write", "ready" }, events);
        Assert.Empty(fixture.Index.Invocations);
    }

    [Fact]
    public async Task CrashedDeleteResumesItsExistingFenceAfterAuthorization()
    {
        var fixture = new Fixture();
        var operation = Guid.NewGuid().ToString();
        var pending = JsonConvert.DeserializeObject<Note>(JsonConvert.SerializeObject(new
        {
            id = fixture.Id.ToString(),
            bucketId = fixture.Bucket.ToString(),
            machineName = "protected",
            contentRevision = operation,
            contentMutationId = operation,
            contentMutationState = "delete_pending"
        }))!;
        var snapshot = new NoteAskSnapshot(pending, "pending-etag");
        fixture.Metadata.Setup(value => value.Read(fixture.Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(snapshot);
        fixture.Index.Setup(value => value.Invalidate(fixture.Bucket, fixture.Id, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        fixture.Metadata.Setup(value => value.Delete(snapshot, operation, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        Assert.True(await fixture.Service.RemoveAsUser("user", fixture.Id.ToString(), default));
        fixture.Metadata.Verify(value => value.Begin(It.IsAny<NoteAskSnapshot>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private sealed class Fixture
    {
        public Guid Bucket { get; } = Guid.NewGuid();
        public Guid Id { get; } = Guid.NewGuid();
        public Mock<INoteRepository> Repository { get; } = new(MockBehavior.Strict);
        public Mock<INoteAskMetadata> Metadata { get; }
        public Mock<INoteFileRepository> Files { get; } = new(MockBehavior.Strict);
        public Mock<INoteAskIndex> Index { get; } = new(MockBehavior.Strict);
        public Notes Service { get; }
        public NoteAskSnapshot Snapshot { get; }
        public Fixture(bool allowed = true)
        {
            var note = JsonConvert.DeserializeObject<Note>(JsonConvert.SerializeObject(new
            {
                id = Id.ToString(),
                bucketId = Bucket.ToString(),
                machineName = "protected",
                humanName = "Before",
                type = "note",
                contentRevision = "old",
                contentMutationState = "ready",
                attachments = new[] { new { id = "attachment" } }
            }))!;
            Snapshot = new(note, "etag");
            Metadata = Repository.As<INoteAskMetadata>();
            Metadata.Setup(value => value.Read(Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot);
            var security = new Mock<ISecurityService>();
            security.Setup(value => value.HasNotesAccess("user", It.IsAny<Dictionary<Guid, Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, Dictionary<Guid, Guid> values, CancellationToken _) =>
                    values.Keys.ToDictionary(id => id, _ => allowed));
            Service = new(Repository.Object, Files.Object, new EphemeralDataProtectionProvider(),
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["NoteAsk:IndexEnabled"] = "true" }).Build(),
                Index.Object);
            Service.ConfigureSecurityService(security.Object);
        }
    }
}
