using System;
using System.Threading;
using System.Threading.Tasks;

namespace PikaNoteAPI.Domain.Contract;

// Separate operational capability; search verification never trusts IsCurrent.
public interface INoteAskSweepIndex
{
    Task<IAsyncDisposable?> TryAcquireSweep(Guid bucketId, CancellationToken ct);
    Task<bool> IsCurrent(Guid bucketId, Guid noteId, string revision, string etag, string title, CancellationToken ct);
}
