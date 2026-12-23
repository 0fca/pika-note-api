using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using PikaNoteAPI.Domain.ConfirmedActions;
using Xunit;

namespace PikaNoteAPI.Tests;

public sealed class ConfirmedNoteCreateTests
{
    private static ConfirmedNoteCommand Command() =>
        new("issuer", "subject", Guid.NewGuid(), Guid.NewGuid(), "Title", "Content");

    [Fact]
    public async Task ConcurrentDuplicateNeverDispatchesTwice()
    {
        var ledger = new Ledger();
        var target = new Target();
        var service = new ConfirmedNoteCreate(ledger, target);
        var command = Command();
        var first = service.Execute(command, default);
        await target.Entered.Task;
        var duplicate = await service.Execute(command, default);
        Assert.Equal(ConfirmedNoteOutcome.OutcomeUnknown, duplicate.Outcome);
        target.Release.TrySetResult(true);
        var created = await first;
        var replay = await service.Execute(command, default);
        Assert.Equal(ConfirmedNoteOutcome.Succeeded, created.Outcome);
        Assert.Equal(ConfirmedNoteOutcome.Replayed, replay.Outcome);
        Assert.Equal(created.NoteId, replay.NoteId);
        Assert.Equal(1, target.Creates);
    }

    [Fact]
    public async Task SameKeyDifferentPayloadOrDestinationConflicts()
    {
        var ledger = new Ledger();
        var target = new Target();
        target.Release.TrySetResult(true);
        var service = new ConfirmedNoteCreate(ledger, target);
        var command = Command();
        await service.Execute(command, default);
        Assert.Equal(ConfirmedNoteOutcome.Conflict,
            (await service.Execute(command with { PlainText = "different" }, default)).Outcome);
        Assert.Equal(ConfirmedNoteOutcome.Conflict,
            (await service.Execute(command with { BucketId = Guid.NewGuid() }, default)).Outcome);
        Assert.Equal(1, target.Creates);
    }

    [Fact]
    public async Task AmbiguousWriteCanOnlyBeReconciled()
    {
        var ledger = new Ledger();
        var target = new Target();
        target.Release.TrySetException(new TimeoutException());
        var service = new ConfirmedNoteCreate(ledger, target);
        var command = Command();
        await Assert.ThrowsAsync<TimeoutException>(() => service.Execute(command, default));
        var restarted = new ConfirmedNoteCreate(ledger, target);
        Assert.Equal(ConfirmedNoteOutcome.OutcomeUnknown, (await restarted.Execute(command, default)).Outcome);
        target.Reconciled = true;
        var recovered = await restarted.Execute(command, default);
        Assert.Equal(ConfirmedNoteOutcome.Replayed, recovered.Outcome);
        Assert.Equal(recovered, await restarted.Execute(command, default));
        Assert.Equal(1, target.Creates);
    }

    [Fact]
    public async Task RevocationPreventsReplayDisclosure()
    {
        var ledger = new Ledger();
        var target = new Target();
        target.Release.TrySetResult(true);
        var service = new ConfirmedNoteCreate(ledger, target);
        var command = Command();
        await service.Execute(command, default);
        target.Allowed = false;
        var replay = await service.Execute(command, default);
        Assert.Equal(ConfirmedNoteOutcome.Forbidden, replay.Outcome);
        Assert.Null(replay.NoteId);
        Assert.Equal(1, target.Creates);
    }

    [Fact]
    public async Task CompletedReceiptForDeletedNoteIsGoneAndCannotBeRecreated()
    {
        var ledger = new Ledger();
        var target = new Target();
        target.Release.TrySetResult(true);
        var command = Command();
        var created = await new ConfirmedNoteCreate(ledger, target).Execute(command, default);
        Assert.Equal(ConfirmedNoteOutcome.Succeeded, created.Outcome);

        target.Presence = ConfirmedNotePresence.Missing;
        var restarted = new ConfirmedNoteCreate(ledger, target);
        for (var i = 0; i < 2; i++)
        {
            var replay = await restarted.Execute(command, default);
            Assert.Equal(ConfirmedNoteOutcome.Gone, replay.Outcome);
            Assert.Null(replay.NoteId);
        }
        Assert.Equal(1, target.Creates);
        Assert.Equal(0, target.Reconciliations);
    }

    [Theory]
    [InlineData(ConfirmedNotePresence.Unavailable, ConfirmedNoteOutcome.OutcomeUnknown)]
    [InlineData(ConfirmedNotePresence.Forbidden, ConfirmedNoteOutcome.Forbidden)]
    public async Task CompletedReceiptDoesNotDiscloseUnavailableOrMovedNote(
        ConfirmedNotePresence presence, ConfirmedNoteOutcome outcome)
    {
        var ledger = new Ledger();
        var target = new Target();
        target.Release.TrySetResult(true);
        var command = Command();
        var service = new ConfirmedNoteCreate(ledger, target);
        await service.Execute(command, default);
        target.Presence = presence;
        var replay = await service.Execute(command, default);
        Assert.Equal(outcome, replay.Outcome);
        Assert.Null(replay.NoteId);
        Assert.Equal(1, target.Creates);
    }

    [Fact]
    public async Task IssuerAndSubjectScopeTheKey()
    {
        var ledger = new Ledger();
        var target = new Target();
        target.Release.TrySetResult(true);
        var service = new ConfirmedNoteCreate(ledger, target);
        var command = Command();
        var first = await service.Execute(command, default);
        var second = await service.Execute(command with { Subject = "other" }, default);
        var third = await service.Execute(command with { Issuer = "other" }, default);
        Assert.NotEqual(first.NoteId, second.NoteId);
        Assert.NotEqual(first.NoteId, third.NoteId);
        Assert.Equal(3, target.Creates);
    }

    private sealed class Ledger : IConfirmedNoteLedger
    {
        private readonly ConcurrentDictionary<string, NoteCreateReservation> rows = new();
        public Task<NoteCreateClaim> Reserve(NoteCreateReservation candidate, CancellationToken ct)
        {
            var won = rows.TryAdd(candidate.Id, candidate);
            return Task.FromResult(new NoteCreateClaim(rows[candidate.Id], won));
        }
        public Task Complete(NoteCreateReservation reservation, CancellationToken ct)
        {
            rows[reservation.Id] = reservation with { Succeeded = true };
            return Task.CompletedTask;
        }
    }

    private sealed class Target : IConfirmedNoteTarget
    {
        public readonly TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Creates;
        public bool Allowed = true;
        public bool Reconciled;
        public int Reconciliations;
        public ConfirmedNotePresence Presence = ConfirmedNotePresence.Ready;
        public Task<bool> Authorize(ConfirmedNoteCommand command, CancellationToken ct) => Task.FromResult(Allowed);
        public async Task<bool> CreateOnce(ConfirmedNoteCommand command, NoteCreateReservation reservation, CancellationToken ct)
        {
            Interlocked.Increment(ref Creates);
            Entered.TrySetResult(true);
            return await Release.Task;
        }
        public Task<bool> Reconcile(ConfirmedNoteCommand command, NoteCreateReservation reservation, CancellationToken ct)
        {
            Interlocked.Increment(ref Reconciliations);
            return Task.FromResult(Reconciled);
        }
        public Task<ConfirmedNotePresence> InspectCompleted(NoteCreateReservation reservation, CancellationToken ct)
            => Task.FromResult(Presence);
    }
}
