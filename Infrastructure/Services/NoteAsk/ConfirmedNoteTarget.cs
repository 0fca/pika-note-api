using System;
using System.Threading;
using System.Threading.Tasks;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using PikaNoteAPI.Domain.ConfirmedActions;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

// Request-scoped adapter; original bearer is never persisted.
public sealed class ConfirmedNoteTarget(string token, INoteRepository repository, INoteAskMetadata metadata,
    ICoreNoteReader core, INoteStorageHttpClient storage) : IConfirmedNoteTarget
{
    public async Task<bool> Authorize(ConfirmedNoteCommand command, CancellationToken ct)
    {
        try
        {
            await core.Authorize(token, command.BucketId, ct);
            return true;
        }
        catch (NoteAskException e) when (e.Status is 401 or 403) { return false; }
    }

    public async Task<bool> CreateOnce(ConfirmedNoteCommand command, NoteCreateReservation reservation, CancellationToken ct)
    {
        if (!ConfirmedNotePayload.TryRender(command.Title, command.PlainText, out var html))
            return false;
        // Reuse ordinary Note metadata and the existing mutation fence.
        var dto = new NoteAddUpdateDto { Name = command.Title, Content = html };
        dto.UpdateBucketId(command.BucketId.ToString("D"));
        var note = dto.NewNote();
        note.AssignId(reservation.NoteId.ToString("D"));
        note.BeginCreation(reservation.OperationId.ToString("D"));
        await repository.AddAsync(note, ct);
        if (!await Authorize(command, ct))
            return false;

        return await VerifyAndComplete(command, reservation, html, false, ct);
    }

    public async Task<bool> Reconcile(ConfirmedNoteCommand command, NoteCreateReservation reservation, CancellationToken ct)
    {
        if (!ConfirmedNotePayload.TryRender(command.Title, command.PlainText, out var html))
            return false;
        return await VerifyAndComplete(command, reservation, html, true, ct);
    }

    public async Task<ConfirmedNotePresence> InspectCompleted(NoteCreateReservation reservation, CancellationToken ct)
    {
        var id = reservation.NoteId.ToString("D");
        var snapshot = await metadata.Read(id, ct);
        if (snapshot == null)
            return ConfirmedNotePresence.Missing;
        // A receipt scoped to the original bucket must not disclose a Note
        // belonging to another bucket. Later legitimate edits are allowed.
        if (snapshot.Note.Id != id || !Guid.TryParse(snapshot.Note.BucketId, out var actualBucket) ||
            actualBucket != reservation.BucketId)
            return ConfirmedNotePresence.Forbidden;
        return snapshot.Note.ContentMutationState == "ready" &&
            !string.IsNullOrWhiteSpace(snapshot.Note.MachineName)
            ? ConfirmedNotePresence.Ready : ConfirmedNotePresence.Unavailable;
    }

    private async Task<bool> VerifyAndComplete(ConfirmedNoteCommand command, NoteCreateReservation reservation,
        string html, bool reconcile, CancellationToken ct)
    {
        var id = reservation.NoteId.ToString("D");
        var bucket = reservation.BucketId.ToString("D");
        var operation = reservation.OperationId.ToString("D");
        var snapshot = await metadata.Read(id, ct);
        if (!Matches(snapshot)) return false;
        if (Ready(snapshot)) return true;
        if (snapshot!.Note.ContentMutationState != "pending") return false;

        var receipt = await storage.ConfirmedCreateNoteObject(token, reservation.NoteId,
            reservation.BucketId, command.Title, html, reconcile, ct);
        if (receipt == null || !Guid.TryParse(receipt.BucketId, out var receiptBucket) ||
            receiptBucket != reservation.BucketId || string.IsNullOrWhiteSpace(receipt.MachineName))
            return false;
        if (await metadata.Complete(id, bucket, operation, receipt.MachineName, command.Title,
                snapshot.Note.Type, snapshot.Note.IndexingEnabled != false, ct))
            return true;

        // A concurrent reconciliation may already have finalized the exact
        // operation. A later edit or deletion is not proof of this outcome.
        var current = await metadata.Read(id, ct);
        return Matches(current) && Ready(current);

        bool Matches(NoteAskSnapshot? value) => value != null && value.Note.Id == id &&
            value.Note.BucketId == bucket && value.Note.HumanName == command.Title &&
            value.Note.ContentMutationId == operation && value.Note.ContentRevision == operation;
        bool Ready(NoteAskSnapshot? value) => value?.Note.ContentMutationState == "ready" &&
            !string.IsNullOrWhiteSpace(value.Note.MachineName);
    }
}
