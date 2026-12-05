using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PikaNoteAPI.Domain.Contract;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public sealed class DisabledNoteAskIndex : INoteAskIndex
{
    private static NoteAskException Disabled() => new(503, "NOTE_ASK_DISABLED", "NoteAsk indexing is disabled.");
    public Task CheckSchema(CancellationToken ct) => throw Disabled();
    public Task Activate(NoteAskDocument document, CancellationToken ct) => throw Disabled();
    public Task Invalidate(Guid bucketId, Guid noteId, CancellationToken ct) => Task.CompletedTask;
    public Task Purge(Guid bucketId, CancellationToken ct) => throw Disabled();
    public Task<IReadOnlyList<NoteAskCandidate>> Search(Guid bucketId, string query, IReadOnlyList<string> terms, int limit, CancellationToken ct) => throw Disabled();
    public Task<NoteAskProgress?> GetProgress(Guid bucketId, CancellationToken ct) => throw Disabled();
    public Task SaveProgress(Guid bucketId, NoteAskProgress progress, CancellationToken ct) => throw Disabled();
}
