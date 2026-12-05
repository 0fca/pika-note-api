using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Threading;
using Pika.Domain.Notes.Data;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Services.Security;

namespace PikaNoteAPI.Domain.Contract
{
    public interface INotes
    {
        Task<string> Add(string token, NoteAddUpdateDto? n);
        Task<string> Add(string token, NoteAddUpdateDto? n, CancellationToken cancellationToken) =>
            Add(token, n).WaitAsync(cancellationToken);
        Task<bool> Remove(string id);
        Task<bool> RemoveAsUser(string token, string id, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Authorized deletion is not implemented.");
        Task<bool> UpdateNoteAsUser(NoteAddUpdateDto n, string id, string token);
        Task<bool> UpdateNoteAsUser(NoteAddUpdateDto n, string id, string token, CancellationToken cancellationToken) =>
            UpdateNoteAsUser(n, id, token).WaitAsync(cancellationToken);
        Task<IList<Note>> FindByDate(DateTime d, IList<Note> notes = null);
        Task<NoteDTO?> GetNoteByIdAsUser(string token, string id);
        Task<IList<Note>> GetNotesAsUser(string token, string bucketId, int offset, int pageSize, int order);
        Task<IList<Note>> SearchNotes(string token, string bucketId, string query, int maxResults = 20, int page = 1);
        Task<IList<Note>> SearchNotes(string token, string bucketId, string query, int maxResults, int page,
            CancellationToken cancellationToken) => SearchNotes(token, bucketId, query, maxResults, page).WaitAsync(cancellationToken);
        Task<IList<Note>> GetNotesAsUser(string token, string bucketId, int offset, int pageSize, int order,
            CancellationToken cancellationToken) => GetNotesAsUser(token, bucketId, offset, pageSize, order).WaitAsync(cancellationToken);
        Task<IReadOnlyList<AttachmentDTO>?> GetAttachments(string token, string noteId, bool metadataOnly = false);
        Task<AttachmentDTO?> AddAttachment(string token, string noteId, AddAttachmentDto input, bool metadataOnly = false);
        Task<AttachmentDTO?> GetAttachment(string token, string noteId, string attachmentId, bool initializeDownload = true);
        bool HasSecurityConfigured();
        internal void ConfigureSecurityService(ISecurityService securityService);
        internal void ConfigureNoteStorageHttpClient(NoteStorageHttpClient noteStorageHttpClient);
    }
}