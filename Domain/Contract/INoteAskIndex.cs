using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PikaNoteAPI.Domain.Contract;

public sealed record NoteAskDocument(Guid BucketId, Guid NoteId, string Revision, string ETag,
    string Hash, string Title, IReadOnlyList<string> Chunks);
public sealed record NoteAskCandidate(Guid BucketId, Guid NoteId, string Revision, string ETag,
    string Hash, string Title, string Text, int ChunkIndex, double Rank);
public sealed record NoteAskProgress(string? Cursor, int Inspected, int Excluded, int Failed);

public interface INoteAskIndex
{
    Task CheckSchema(CancellationToken cancellationToken);
    Task Activate(NoteAskDocument document, CancellationToken cancellationToken);
    Task Invalidate(Guid bucketId, Guid noteId, CancellationToken cancellationToken);
    Task Purge(Guid bucketId, CancellationToken cancellationToken);
    Task<IReadOnlyList<NoteAskCandidate>> Search(Guid bucketId, string query,
        IReadOnlyList<string> terms, int limit, CancellationToken cancellationToken);
    Task<NoteAskProgress?> GetProgress(Guid bucketId, CancellationToken cancellationToken);
    Task SaveProgress(Guid bucketId, NoteAskProgress progress, CancellationToken cancellationToken);
}
