extern alias noteapi;

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using PikaNoteAPI.Domain.ConfirmedActions;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;
using Xunit;
using Note = noteapi::Pika.Domain.Notes.Data.Note;

namespace PikaNoteAPI.Tests;

public sealed class ConfirmedNoteTargetTests
{
    [Fact]
    public async Task MissingMetadataDoesNotDispatchOrRecreate()
    {
        var f = new Fixture();
        f.Metadata.Setup(x => x.Read(f.Id, It.IsAny<CancellationToken>())).ReturnsAsync((NoteAskSnapshot?)null);
        Assert.False(await f.Target.Reconcile(f.Command, f.Reservation, default));
        Assert.Empty(f.Storage.Invocations);
        Assert.Empty(f.Repository.Invocations);
    }

    [Fact]
    public async Task PendingMetadataReconciliationUsesReadOnlyStorageMode()
    {
        var f = new Fixture();
        var note = f.Note();
        f.Metadata.Setup(x => x.Read(f.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteAskSnapshot(note, "etag"));
        f.Storage.Setup(x => x.ConfirmedCreateNoteObject("user", f.Reservation.NoteId, f.Command.BucketId,
            f.Command.Title, "<pre>&lt;test&gt;</pre>", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AddNoteResultDTO { BucketId = f.Bucket, MachineName = "protected" });
        f.Metadata.Setup(x => x.Complete(f.Id, f.Bucket, f.Operation, "protected", f.Command.Title,
                note.Type, true, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        Assert.True(await f.Target.Reconcile(f.Command, f.Reservation, default));
        f.Storage.Verify(x => x.ConfirmedCreateNoteObject(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(),
            It.IsAny<string>(), It.IsAny<string>(), false, It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(f.Repository.Invocations);
    }

    [Fact]
    public async Task AlreadyReadyMetadataForSameOperationDoesNotCallCoreAgain()
    {
        var f = new Fixture();
        var note = f.Note();
        Assert.True(note.CompleteContentMutation(f.Operation, "protected", f.Command.Title, note.Type));
        f.Metadata.Setup(x => x.Read(f.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteAskSnapshot(note, "etag"));
        Assert.True(await f.Target.Reconcile(f.Command, f.Reservation, default));
        Assert.Empty(f.Storage.Invocations);
        Assert.Empty(f.Repository.Invocations);
    }

    [Fact]
    public async Task CompletedReceiptMissingMetadataIsGoneWithoutTouchingStorage()
    {
        var f = new Fixture();
        f.Metadata.Setup(x => x.Read(f.Id, It.IsAny<CancellationToken>())).ReturnsAsync((NoteAskSnapshot?)null);
        Assert.Equal(ConfirmedNotePresence.Missing, await f.Target.InspectCompleted(f.Reservation, default));
        Assert.Empty(f.Storage.Invocations);
        Assert.Empty(f.Repository.Invocations);
    }

    [Fact]
    public async Task CompletedReceiptAllowsEditedCurrentNoteButNotPendingMutation()
    {
        var f = new Fixture();
        var note = f.Note();
        var edit = Guid.NewGuid().ToString("D");
        note.BeginCreation(edit);
        f.Metadata.Setup(x => x.Read(f.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteAskSnapshot(note, "etag"));
        Assert.Equal(ConfirmedNotePresence.Unavailable, await f.Target.InspectCompleted(f.Reservation, default));
        Assert.True(note.CompleteContentMutation(edit, "updated-protected", "Edited", note.Type));
        Assert.Equal(ConfirmedNotePresence.Ready, await f.Target.InspectCompleted(f.Reservation, default));
        Assert.Empty(f.Storage.Invocations);
    }

    private sealed class Fixture
    {
        public readonly Mock<INoteRepository> Repository = new();
        public readonly Mock<INoteAskMetadata> Metadata = new();
        public readonly Mock<ICoreNoteReader> Reader = new();
        public readonly Mock<INoteStorageHttpClient> Storage = new();
        public readonly ConfirmedNoteCommand Command = new("issuer", "subject", Guid.NewGuid(), Guid.NewGuid(), "Title", "<test>");
        public readonly NoteCreateReservation Reservation;
        public string Id => Reservation.NoteId.ToString("D");
        public string Bucket => Reservation.BucketId.ToString("D");
        public string Operation => Reservation.OperationId.ToString("D");
        public ConfirmedNoteTarget Target => new("user", Repository.Object, Metadata.Object, Reader.Object, Storage.Object);

        public Fixture()
        {
            Reservation = new("key", "digest", Command.BucketId, Guid.NewGuid(), Guid.NewGuid(), false);
        }

        public Note Note()
        {
            var dto = new NoteAddUpdateDto { Name = Command.Title, Content = Command.PlainText };
            dto.UpdateBucketId(Bucket);
            var note = dto.NewNote();
            note.AssignId(Id);
            note.BeginCreation(Operation);
            return note;
        }
    }
}
