using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Pika.Domain.Notes.Data;

namespace PikaNoteAPI.Domain.Contract;

public sealed record NoteAskSnapshot(Note Note, string ETag);
public sealed record NoteAskPage(IReadOnlyList<NoteAskSnapshot> Notes, string? Cursor);

public interface INoteAskMetadata
{
    Task<NoteAskSnapshot?> Read(string id, CancellationToken cancellationToken);
    Task<NoteAskPage> Page(Guid bucketId, string? cursor, int size, CancellationToken cancellationToken);
    Task<NoteAskSnapshot?> Begin(NoteAskSnapshot snapshot, string operation, bool deleting, CancellationToken cancellationToken);
    Task<bool> Complete(string id, string bucketId, string operation, string locator, string title, string type, bool indexingEnabled,
        CancellationToken cancellationToken);
    Task<bool> AdoptLegacy(NoteAskSnapshot snapshot, string revision, CancellationToken cancellationToken);
    Task<bool> Delete(NoteAskSnapshot snapshot, string operation, CancellationToken cancellationToken);
}
