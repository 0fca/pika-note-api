using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Threading;
using Pika.Domain.Notes.Data;
using NoteDocument = Pika.Domain.Notes.Data.Note;

namespace PikaNoteAPI.Adapters.Database.Note.Repositories;

public interface INoteRepository
{
    Task<NoteDocument> AddAsync(NoteDocument note);
    Task<NoteDocument> AddAsync(NoteDocument note, CancellationToken cancellationToken) =>
        AddAsync(note).WaitAsync(cancellationToken);
    Task<bool> DeleteAsync(string id);
    Task<IEnumerable<NoteDocument>> GetByDateAsync(DateTime timestamp, IList<NoteDocument> notes = null);
    Task<NoteDocument?> FindByIdAsync(string id);
    Task<(NoteDocument Note, string ETag)?> FindVersionedAsync(string id);
    Task<bool> TryAddAttachmentAsync(string id, string etag, NoteAttachment attachment, bool hasArray);
    Task UpdateNoteFieldsAsync(string id, string bucketId, string machineName, string humanName, string type);
    IEnumerable<NoteDocument> GetRange(string bucketId, int offset = 0, int pageSize = 10, int order = 0);
    Task<IEnumerable<NoteDocument>> SearchByNameAsync(string bucketId, string query, int maxResults = 20, int offset = 0);
    Task<IEnumerable<NoteDocument>> SearchByNameAsync(string bucketId, string query, int maxResults, int offset,
        CancellationToken cancellationToken) => SearchByNameAsync(bucketId, query, maxResults, offset).WaitAsync(cancellationToken);
    Task<IEnumerable<NoteDocument>> GetRangeAsync(string bucketId, int offset, int pageSize, int order,
        CancellationToken cancellationToken) => Task.FromResult(GetRange(bucketId, offset, pageSize, order));
}
