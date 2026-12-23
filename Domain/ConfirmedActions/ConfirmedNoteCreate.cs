using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PikaNoteAPI.Domain.ConfirmedActions;

// Internal contract. Only an independently authenticated and authorized endpoint
// may construct this command; never bind it directly from a public request.
public sealed record ConfirmedNoteCommand(string Issuer, string Subject, Guid Key,
    Guid BucketId, string Title, string PlainText);

public sealed record NoteCreateReservation(string Id, string Digest, Guid BucketId,
    Guid NoteId, Guid OperationId, bool Succeeded);

public sealed record NoteCreateClaim(NoteCreateReservation Reservation, bool Won);

public enum ConfirmedNoteOutcome { Succeeded, OutcomeUnknown, Conflict, Forbidden, Replayed, Gone }
public enum ConfirmedNotePresence { Ready, Missing, Unavailable, Forbidden }

public sealed record ConfirmedNoteResult(ConfirmedNoteOutcome Outcome, Guid? NoteId = null);

public interface IConfirmedNoteLedger
{
    Task<NoteCreateClaim> Reserve(NoteCreateReservation candidate, CancellationToken ct);
    Task Complete(NoteCreateReservation reservation, CancellationToken ct);
}

public interface IConfirmedNoteTarget
{
    // Must validate the original caller's live bucket access; no service-role fallback.
    Task<bool> Authorize(ConfirmedNoteCommand command, CancellationToken ct);

    // Called only by the durable reservation owner. True means both the exact
    // storage object and authoritative metadata were committed and verified.
    Task<bool> CreateOnce(ConfirmedNoteCommand command, NoteCreateReservation reservation, CancellationToken ct);

    // Read-only storage inspection; may finalize matching pending metadata.
    // MUST NOT create, overwrite or recreate an object, even if it is absent.
    Task<bool> Reconcile(ConfirmedNoteCommand command, NoteCreateReservation reservation, CancellationToken ct);

    // Historical success is not current existence. Inspect authoritative metadata
    // without mutating storage or requiring the original content to remain unchanged.
    Task<ConfirmedNotePresence> InspectCompleted(NoteCreateReservation reservation, CancellationToken ct);
}

public sealed class ConfirmedNoteCreate(IConfirmedNoteLedger ledger, IConfirmedNoteTarget target)
{
    public const string Action = "note.create.v1";

    public async Task<ConfirmedNoteResult> Execute(ConfirmedNoteCommand command, CancellationToken ct)
    {
        if (command.Key == Guid.Empty || command.BucketId == Guid.Empty ||
            string.IsNullOrWhiteSpace(command.Issuer) || string.IsNullOrWhiteSpace(command.Subject) ||
            string.IsNullOrWhiteSpace(command.Title) || command.PlainText is null)
            throw new ArgumentException("Invalid confirmed action.");

        // Authorize before reading the ledger so a replay cannot disclose a
        // formerly authorized outcome after access was revoked.
        if (!await target.Authorize(command, ct))
            return new(ConfirmedNoteOutcome.Forbidden);

        var candidate = new NoteCreateReservation(
            Hash(Action, command.Issuer, command.Subject, command.Key.ToString("D")),
            Hash(Action, command.BucketId.ToString("D"), "text/plain", command.Title, command.PlainText),
            command.BucketId, Guid.NewGuid(), Guid.NewGuid(), false);

        var claim = await ledger.Reserve(candidate, ct);
        var reservation = claim.Reservation;
        if (reservation.Id != candidate.Id || reservation.Digest != candidate.Digest ||
            reservation.BucketId != candidate.BucketId)
            return new(ConfirmedNoteOutcome.Conflict);

        if (!await target.Authorize(command, ct))
            return new(ConfirmedNoteOutcome.Forbidden);

        if (reservation.Succeeded)
            return await CompletedResult(command, reservation, created: false, ct);

        // A dropped reservation response, process crash or failed target call
        // does not transfer the write lease to a replay. Reconciliation only.
        // Exceptions deliberately propagate: the endpoint must report ambiguous
        // failures, not convert them to permission to retry the mutation.
        var verified = claim.Won
            ? await target.CreateOnce(command, reservation, ct)
            : await target.Reconcile(command, reservation, ct);
        if (!verified)
            return new(ConfirmedNoteOutcome.OutcomeUnknown);

        await ledger.Complete(reservation, ct);
        return await CompletedResult(command, reservation, created: claim.Won, ct);
    }

    private async Task<ConfirmedNoteResult> CompletedResult(ConfirmedNoteCommand command,
        NoteCreateReservation reservation, bool created, CancellationToken ct)
    {
        var presence = await target.InspectCompleted(reservation, ct);

        // A missing Note does not remove its completed receipt or grant a
        // new write lease. Reauthorize even before disclosing deletion.
        if (!await target.Authorize(command, ct))
            return new(ConfirmedNoteOutcome.Forbidden);

        return presence switch
        {
            ConfirmedNotePresence.Ready => new(
                created ? ConfirmedNoteOutcome.Succeeded : ConfirmedNoteOutcome.Replayed, reservation.NoteId),
            ConfirmedNotePresence.Missing => new(ConfirmedNoteOutcome.Gone),
            ConfirmedNotePresence.Forbidden => new(ConfirmedNoteOutcome.Forbidden),
            _ => new(ConfirmedNoteOutcome.OutcomeUnknown)
        };
    }

    // Versioned field framing, independent of JSON input property ordering.
    // JSON string-array serialization preserves boundaries including embedded
    // separators. Strict UTF-16 validation prevents replacement-character aliases.
    private static string Hash(params string[] values)
    {
        var utf8 = new UTF8Encoding(false, true);
        foreach (var value in values)
            _ = utf8.GetByteCount(value);
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
    }
}
