using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PikaNoteAPI.Domain.Contract;

public interface ICoreNoteReader
{
    Task<Dictionary<Guid, bool>> Access(string token, Dictionary<Guid, Guid> buckets,
        bool profile, CancellationToken cancellationToken);
    Task Authorize(string token, Guid bucketId, CancellationToken cancellationToken);
    Task<bool?> Encryption(string token, Guid bucketId, CancellationToken cancellationToken);
    Task<string> Content(string token, Guid bucketId, string locator, CancellationToken cancellationToken);
}
