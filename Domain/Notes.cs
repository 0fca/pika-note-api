using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pika.Domain.Notes.Data;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Exceptions;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http.Repositories;
using PikaNoteAPI.Infrastructure.Services.Security;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Domain
{
    public class Notes : INotes, INoteExportAccess
    {
        private readonly INoteRepository _noteRepository;
        private readonly INoteFileRepository _noteFileRepository;
        private readonly IDataProtector _legacyAttachmentPathProtector;
        private readonly IConfiguration _configuration;
        private readonly INoteAskIndex? _index;
        private readonly IServiceScopeFactory? _indexScopes;
        private ISecurityService? _securityService;
        public Notes(INoteRepository noteRepository,
                    INoteFileRepository noteFileRepository,
                    IDataProtectionProvider dataProtectionProvider,
                    IConfiguration configuration,
                    INoteAskIndex? index = null, IServiceScopeFactory? indexScopes = null
            )
        {
            this._noteRepository = noteRepository;
            this._noteFileRepository = noteFileRepository;
            this._legacyAttachmentPathProtector =
                dataProtectionProvider.CreateProtector("PikaNote.Attachments.ObjectPath.v1");
            _configuration = configuration;
            _index = index;
            _indexScopes = indexScopes;
        }

        public Task<string?> Add(
            string token,
            NoteAddUpdateDto? n
            ) => Add(token, n, CancellationToken.None);

        public async Task<string?> Add(string token, NoteAddUpdateDto? n, CancellationToken cancellationToken)
        {
            if (n == null || string.IsNullOrEmpty(n.Content))
                throw new NoteAskException(400, "NOTE_CONTENT_REQUIRED", "Note content is required.");
            var noteObject = n.NewNote();
            noteObject.UpdateBucketId(await AuthorizeBucket(token, noteObject.BucketId, cancellationToken));
            var operation = Guid.NewGuid().ToString("D");
            noteObject.BeginCreation(operation);
            await _noteRepository.AddAsync(noteObject, cancellationToken);
            var result = await _noteFileRepository.CreateNoteObject(token, noteObject.Id, noteObject.BucketId,
                noteObject.HumanName, n.Content, cancellationToken);
            if (result == null || !Guid.TryParse(result.BucketId, out var resultBucket)
                || resultBucket != Guid.Parse(noteObject.BucketId) || string.IsNullOrWhiteSpace(result.MachineName))
            {
                throw new NoteAskException(503, "NOTE_WRITE_UNCONFIRMED", "The note write could not be confirmed.");
            }
            if (!await Metadata.Complete(noteObject.Id, noteObject.BucketId, operation,
                result.MachineName, noteObject.HumanName, noteObject.Type, noteObject.IndexingEnabled != false, cancellationToken))
                throw new NoteAskException(409, "NOTE_WRITE_PENDING", "The note requires write reconciliation.");
            if (noteObject.IndexingEnabled != false && _configuration.GetValue<bool>("NoteAsk:IndexOnCreate", true))
                await IndexConfirmed(token, noteObject.Id, noteObject.BucketId, operation, n.Content, cancellationToken);
            return noteObject.Id;
        }

        public Task<bool> Remove(string id) =>
            throw new NoteAskException(403, "NOTE_USER_REQUIRED", "Authorized deletion requires a user credential.");

        public async Task<bool> RemoveAsUser(string token, string id, CancellationToken cancellationToken)
        {
            var snapshot = await Metadata.Read(id, cancellationToken);
            if (snapshot == null) return false;
            await AuthorizeBucket(token, snapshot.Note.BucketId, cancellationToken);
            if (snapshot.Note.ContentMutationState == "delete_pending" && snapshot.Note.ContentMutationId != null)
            {
                await Invalidate(snapshot.Note);
                if (!await Metadata.Delete(snapshot, snapshot.Note.ContentMutationId, cancellationToken)) throw Conflict();
                return true;
            }
            var operation = Guid.NewGuid().ToString("D");
            var fence = await Metadata.Begin(snapshot, operation, true, cancellationToken);
            if (fence == null) throw Conflict();
            await Invalidate(snapshot.Note);
            if (!await Metadata.Delete(fence, operation, cancellationToken)) throw Conflict();
            return true;
        }

        public Task<bool> UpdateNoteAsUser(NoteAddUpdateDto n, string id, string token) =>
            UpdateNoteAsUser(n, id, token, CancellationToken.None);

        public async Task<bool> UpdateNoteAsUser(NoteAddUpdateDto n, string id, string token, CancellationToken cancellationToken)
        {
            if (n == null || string.IsNullOrEmpty(n.Content))
                throw new NoteAskException(400, "NOTE_CONTENT_REQUIRED", "Note content is required.");
            var snapshot = await Metadata.Read(id, cancellationToken);
            if (snapshot == null) return false;
            await AuthorizeBucket(token, snapshot.Note.BucketId, cancellationToken);
            var operation = Guid.NewGuid().ToString("D");
            if (await Metadata.Begin(snapshot, operation, false, cancellationToken) == null) throw Conflict();
            await Invalidate(snapshot.Note);
            var note = n.ToNote(id, snapshot.Note.Type);
            var result = await _noteFileRepository.UpdateNoteObject(token,
                snapshot.Note.MachineName, snapshot.Note.BucketId, n.Name, n.Content, cancellationToken);
            if (result == null || !string.Equals(result.BucketId, snapshot.Note.BucketId, StringComparison.OrdinalIgnoreCase))
                throw new NoteAskException(503, "NOTE_WRITE_UNCONFIRMED", "The note write could not be confirmed.");
            if (!await Metadata.Complete(id, snapshot.Note.BucketId, operation, result.MachineName,
                n.Name, note.Type, n.IndexingEnabled ?? snapshot.Note.IndexingEnabled ?? true, cancellationToken)) throw Conflict();
            if ((n.IndexingEnabled ?? snapshot.Note.IndexingEnabled) != false && _configuration.GetValue<bool>("NoteAsk:IndexOnUpdate", true))
                await IndexConfirmed(token, id, snapshot.Note.BucketId, operation, n.Content, cancellationToken);
            return true;
        }

        // Derived index failure cannot change a confirmed authoritative write into a failure.
        // No detached job or retained user credential.
        private async Task IndexConfirmed(string token, string id, string bucket, string revision,
            string content, CancellationToken cancellationToken)
        {
            if (_indexScopes == null || !bool.TryParse(_configuration["NoteAsk:IndexEnabled"], out var enabled) || !enabled) return;
            try
            {
                using var scope = _indexScopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<NoteAskIndexCoordinator>()
                    .IndexConfirmedMutation(token, id, bucket, revision, content, cancellationToken);
            }
            catch (Exception) { /* Authoritative write already completed; lazy backfill remains available. */ }
        }

        private INoteAskMetadata Metadata => _noteRepository as INoteAskMetadata
            ?? throw new NoteAskException(503, "NOTE_METADATA_UNAVAILABLE", "Versioned note metadata is unavailable.");

        private static NoteAskException Conflict() => new(409, "NOTE_WRITE_PENDING", "The note changed or requires write reconciliation.");

        private async Task Invalidate(Note note)
        {
            if (_index == null || !bool.TryParse(_configuration["NoteAsk:IndexEnabled"], out var enabled) || !enabled) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            try { await _index.Invalidate(Guid.Parse(note.BucketId), Guid.Parse(note.Id), deadline.Token); }
            catch (Exception) { /* Cosmos fence remains authoritative when the derived index is unavailable. */ }
        }

        public async Task<IList<Note>> FindByDate(DateTime d, IList<Note> notes)
        {
            return notes.Where(note => note.Timestamp.Date == d.Date).ToList();
        }

        public async Task<NoteDTO?> GetNoteByIdAsUser(string token, string id)
        {
            var note = await this._noteRepository.FindByIdAsync(id);
            if (note == null)
            {
                return null;
            }

            try
            {
                var content = await this._noteFileRepository
                    .GetNoteContentByIdAsUser(token, note.MachineName, note.BucketId);
                return NoteDTO.CreateFromNote(note, content);
            }
            catch (Exception e)
            {
                throw new ApplicationException($"An exception ocurred while downloading note: {e.Message}");
            }
        }

        public async Task<AuthorizedExportNote?> ReadForExport(string token, string noteId)
        {
            var note = await _noteRepository.FindByIdAsync(noteId);
            if (note == null)
                return null;
            await AuthorizeAttachmentNote(token, note);
            var content = await _noteFileRepository.GetNoteContentByIdAsUser(
                token, note.MachineName, note.BucketId);
            return new AuthorizedExportNote(note.Id, note.BucketId, note.HumanName, content, note.Type);
        }

        public Task<IList<Note>> SearchNotes(string token, string bucketId, string query, int maxResults = 20, int page = 1) =>
            SearchNotes(token, bucketId, query, maxResults, page, CancellationToken.None);

        public async Task<IList<Note>> SearchNotes(string token, string bucketId, string query, int maxResults, int page,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(query) || query.Length > 500 || maxResults is < 1 or > 100 || page < 1
                || (long)(page - 1) * maxResults > int.MaxValue)
                throw new NoteAskException(400, "NOTE_SEARCH_INVALID", "Search input or paging is invalid.");
            bucketId = await AuthorizeBucket(token, bucketId, cancellationToken);
            var offset = checked((page - 1) * maxResults);
            var notes = (await _noteRepository.SearchByNameAsync(bucketId, query, maxResults, offset, cancellationToken)).ToList();
            await AuthorizeCandidates(token, bucketId, notes, cancellationToken);
            return notes;
        }

        public Task<IList<Note>> GetNotesAsUser(string token, string? bucketId = null, int offset = 0, int pageSize = 10, int order = 0) =>
            GetNotesAsUser(token, bucketId!, offset, pageSize, order, CancellationToken.None);

        public async Task<IList<Note>> GetNotesAsUser(string token, string bucketId, int offset, int pageSize, int order,
            CancellationToken cancellationToken)
        {
            if (offset < 0 || pageSize is < 1 or > 100 || order is < 0 or > 1 || (long)offset + pageSize > int.MaxValue)
                throw new NoteAskException(400, "NOTE_LIST_INVALID", "List paging is invalid.");
            bucketId = await AuthorizeBucket(token, bucketId, cancellationToken);
            var notes = (await _noteRepository.GetRangeAsync(bucketId, offset, pageSize, order, cancellationToken)).ToList();
            await AuthorizeCandidates(token, bucketId, notes, cancellationToken);
            return notes;
        }

        private async Task<string> AuthorizeBucket(string token, string bucketId, CancellationToken cancellationToken)
        {
            if (!Guid.TryParse(bucketId, out var id) || id == Guid.Empty)
                throw new NoteAskException(400, "NOTE_BUCKET_INVALID", "A valid selected bucket is required.");
            var access = await Access(token, new() { [id] = id }, cancellationToken);
            if (!access[id])
                throw new NoteAskException(403, "NOTE_BUCKET_DENIED", "The selected bucket is not accessible.");
            return id.ToString("D");
        }

        private async Task AuthorizeCandidates(string token, string bucketId, List<Note> notes, CancellationToken cancellationToken)
        {
            var map = new Dictionary<Guid, Guid>();
            foreach (var note in notes)
            {
                if (!Guid.TryParse(note.Id, out var id) || id == Guid.Empty
                    || !Guid.TryParse(note.BucketId, out var bucket) || bucket != Guid.Parse(bucketId) || !map.TryAdd(id, bucket))
                    throw new NoteAskException(502, "NOTE_METADATA_INVALID", "Note metadata is invalid.");
            }
            if (map.Count == 0) return;
            var access = await Access(token, map, cancellationToken);
            notes.RemoveAll(note => !access[Guid.Parse(note.Id)]);
        }

        private async Task<Dictionary<Guid, bool>> Access(string token, Dictionary<Guid, Guid> map, CancellationToken cancellationToken)
        {
            if (_securityService == null)
                throw new NoteAskException(503, "NOTE_AUTHORIZATION_UNAVAILABLE", "Note authorization is unavailable.");
            try
            {
                var result = await _securityService.HasNotesAccess(token, map, cancellationToken);
                if (result == null || map.Keys.Any(key => !result.ContainsKey(key)))
                    throw new NoteAskException(503, "NOTE_AUTHORIZATION_INCOMPLETE", "Note authorization is unavailable.");
                return result;
            }
            catch (NoteAskException) { throw; }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                throw new NoteAskException(503, "NOTE_AUTHORIZATION_UNAVAILABLE", "Note authorization is unavailable.");
            }
        }

        public void ConfigureSecurityService(ISecurityService securityService)
        {
            this._securityService = securityService;
        }

        public void ConfigureNoteStorageHttpClient(NoteStorageHttpClient noteStorageHttpClient)
        {
            this._noteFileRepository.ConfigureNoteStorageHttpClient(noteStorageHttpClient);
        }

        public bool HasSecurityConfigured()
        {
            return this._securityService != null;
        }

        public async Task<IReadOnlyList<AttachmentDTO>?> GetAttachments(string token, string noteId, bool metadataOnly = false)
        {
            var note = await _noteRepository.FindByIdAsync(noteId);
            if (note == null)
                return null;
            await AuthorizeAttachmentNote(token, note);

            var result = new List<AttachmentDTO>();
            foreach (var attachment in note.Attachments ?? [])
            {
                EnsureAttachmentBucket(note, attachment);
                result.Add(metadataOnly ? ToAttachmentMetadata(attachment) : await ToAttachmentDto(token, attachment));
            }

            return result;
        }

        public async Task<AttachmentDTO?> AddAttachment(string token, string noteId, AddAttachmentDto input, bool metadataOnly = false)
        {
            if (input == null || string.IsNullOrWhiteSpace(input.CategoryId)
                || string.IsNullOrWhiteSpace(input.ObjectPath)
                || string.IsNullOrWhiteSpace(input.DisplayName))
            {
                throw new ArgumentException("categoryId, objectPath, and displayName are required.");
            }

            for (var attempt = 0; attempt < 4; attempt++)
            {
                var snapshot = await _noteRepository.FindVersionedAsync(noteId);
                if (snapshot == null) return null;
                var (note, etag) = snapshot.Value;
                await AuthorizeAttachmentNote(token, note);
                ResolvedAttachmentDTO reference;
                try
                {
                    reference = await ResolveAttachment(token, note.BucketId, input.CategoryId, input.ObjectPath);
                }
                catch (AttachmentRequestException exception) when (exception.Code == "object_not_found")
                {
                    throw new AttachmentRequestException(400, exception.Code, "The referenced object was not found.");
                }

                var attachments = note.Attachments ?? [];
                foreach (var existing in attachments)
                {
                    EnsureAttachmentBucket(note, existing);
                    var existingId = existing.ObjectId;
                    if (existing.IdentityVersion != reference.IdentityVersion || string.IsNullOrEmpty(existing.ObjectId))
                    {
                        try
                        {
                            var resolved = await ResolveSavedAttachment(token, note.BucketId, existing.CategoryId, existing.ObjectPath);
                            existingId = resolved.ObjectId;
                        }
                        catch (AttachmentRequestException exception) when (exception.Code == "object_not_found")
                        {
                            throw new AttachmentRequestException(409, "saved_object_unavailable",
                                "An existing attachment no longer exists, so duplicates cannot be checked.");
                        }
                    }
                    if (existingId == reference.ObjectId)
                        return metadataOnly ? ToAttachmentMetadata(existing) : await ToAttachmentDto(token, existing);
                }

                var attachment = new NoteAttachment
                {
                    Id = Guid.NewGuid().ToString(),
                    BucketId = note.BucketId,
                    CategoryId = input.CategoryId,
                    ObjectPath = input.ObjectPath,
                    ObjectId = reference.ObjectId,
                    IdentityVersion = reference.IdentityVersion,
                    DisplayName = input.DisplayName,
                    ContentType = reference.ContentType ?? input.ContentType,
                    Size = reference.Size ?? input.Size,
                    LastModified = reference.LastModified ?? input.LastModified,
                    AddedAt = DateTimeOffset.UtcNow
                };
                if (await _noteRepository.TryAddAttachmentAsync(noteId, etag, attachment, note.Attachments != null))
                    return metadataOnly ? ToAttachmentMetadata(attachment) : await ToAttachmentDto(token, attachment);
            }
            throw new AttachmentRequestException(409, "write_conflict", "The note changed. Please retry adding the attachment.");
        }

        public async Task<AttachmentDTO?> GetAttachment(string token, string noteId, string attachmentId, bool initializeDownload = true)
        {
            var note = await _noteRepository.FindByIdAsync(noteId);
            if (note == null) return null;
            await AuthorizeAttachmentNote(token, note);
            var attachment = (note.Attachments ?? []).FirstOrDefault(item => item.Id == attachmentId);
            if (attachment == null) return null;
            EnsureAttachmentBucket(note, attachment);
            return await ToAttachmentDto(token, attachment, initializeDownload);
        }

        private async Task<AttachmentDTO> ToAttachmentDto(string token, NoteAttachment attachment, bool initializeDownload = true)
        {
            var reference = await ResolveSavedAttachment(token, attachment.BucketId, attachment.CategoryId, attachment.ObjectPath, initializeDownload);
            var browserBase = _configuration["AttachmentStorage:BrowserBaseUrl"]?.TrimEnd('/');
            if (!Uri.TryCreate(browserBase, UriKind.Absolute, out var browserUri)
                || (browserUri.Scheme != Uri.UriSchemeHttps && browserUri.Scheme != Uri.UriSchemeHttp)
                || !string.IsNullOrEmpty(browserUri.UserInfo)
                || !string.IsNullOrEmpty(browserUri.Query)
                || !string.IsNullOrEmpty(browserUri.Fragment))
                throw new AttachmentRequestException(503, "browser_url_unavailable", "PikaCore browser is not configured.");
            var result = ToAttachmentMetadata(attachment);
            result.DownloadUrl = reference.DownloadUrl ?? string.Empty;
            result.Status = reference.Status;
            result.StatusUrl = reference.StatusUrl;
            result.GoToUrl = $"{browserBase}/?bucketId={Uri.EscapeDataString(attachment.BucketId)}" +
                             $"&categoryId={Uri.EscapeDataString(attachment.CategoryId)}";
            return result;
        }

        private static AttachmentDTO ToAttachmentMetadata(NoteAttachment attachment) => new()
        {
            Id = attachment.Id,
            BucketId = attachment.BucketId,
            CategoryId = attachment.CategoryId,
            DisplayName = attachment.DisplayName,
            ContentType = attachment.ContentType,
            Size = attachment.Size,
            LastModified = attachment.LastModified,
            AddedAt = attachment.AddedAt
        };

        private Task<ResolvedAttachmentDTO> ResolveAttachment(
            string token, string bucketId, string categoryId, string objectPath, bool initializeDownload = false)
        {
            try
            {
                objectPath = _legacyAttachmentPathProtector.Unprotect(objectPath);
            }
            catch (Exception exception) when (exception is ArgumentException
                or FormatException
                or System.Security.Cryptography.CryptographicException)
            {
            }
            return _noteFileRepository.ResolveAttachment(token, bucketId, categoryId, objectPath, initializeDownload);
        }

        private async Task<ResolvedAttachmentDTO> ResolveSavedAttachment(
            string token, string bucketId, string categoryId, string objectPath, bool initializeDownload = false)
        {
            try
            {
                return await ResolveAttachment(token, bucketId, categoryId, objectPath, initializeDownload);
            }
            catch (AttachmentRequestException exception) when (exception.Code == "invalid_reference")
            {
                throw new AttachmentRequestException(409, "saved_reference_unavailable",
                    "The saved attachment reference cannot be read. Check the original data-protection keys.");
            }
        }

        private async Task AuthorizeAttachmentNote(string token, Note note)
        {
            if (!Guid.TryParse(note.Id, out var noteId) || !Guid.TryParse(note.BucketId, out var bucketId))
                throw new AttachmentRequestException(400, "invalid_note_bucket", "The note does not have a valid bucket.");
            if (_securityService == null)
                throw new AttachmentRequestException(503, "authorization_unavailable", "Note authorization is unavailable.");
            Dictionary<Guid, bool>? access;
            try
            {
                access = await _securityService.HasNotesAccess(token, new Dictionary<Guid, Guid> { [noteId] = bucketId });
            }
            catch (Exception)
            {
                throw new AttachmentRequestException(503, "authorization_unavailable", "Note authorization is unavailable.");
            }
            if (access == null || !access.TryGetValue(noteId, out var allowed))
                throw new AttachmentRequestException(503, "authorization_unavailable", "Note authorization is unavailable.");
            if (!allowed)
                throw new AttachmentRequestException(403, "user_bucket_denied", "You cannot access this note.");
        }

        private static void EnsureAttachmentBucket(Note note, NoteAttachment attachment)
        {
            if (!Guid.TryParse(note.BucketId, out var noteBucket)
                || !Guid.TryParse(attachment.BucketId, out var attachmentBucket)
                || noteBucket != attachmentBucket)
                throw new AttachmentRequestException(403, "attachment_bucket_mismatch", "The attachment is not in the note's bucket.");
        }
    }
}