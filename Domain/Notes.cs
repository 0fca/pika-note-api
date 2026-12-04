using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Pika.Domain.Notes.Data;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Exceptions;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http.Repositories;
using PikaNoteAPI.Infrastructure.Services.Security;

namespace PikaNoteAPI.Domain
{
    public class Notes : INotes, INoteExportAccess
    {
        private readonly INoteRepository _noteRepository;
        private readonly INoteFileRepository _noteFileRepository;
        private readonly IDataProtector _legacyAttachmentPathProtector;
        private readonly IConfiguration _configuration;
        private ISecurityService? _securityService;
        public Notes(INoteRepository noteRepository,
                    INoteFileRepository noteFileRepository,
                    IDataProtectionProvider dataProtectionProvider,
                    IConfiguration configuration
            )
        {
            this._noteRepository = noteRepository;
            this._noteFileRepository = noteFileRepository;
            this._legacyAttachmentPathProtector =
                dataProtectionProvider.CreateProtector("PikaNote.Attachments.ObjectPath.v1");
            _configuration = configuration;
        }

        public async Task<string?> Add(
            string token, 
            NoteAddUpdateDto? n
            )
        {
            var noteObject = n.NewNote();
            var result = await _noteFileRepository.CreateNoteObject(token, noteObject.Id, noteObject.BucketId, noteObject.HumanName, n.Content);
            if (result == null)
            {
                return null;
            }

            noteObject.UpdateMachineName(result.MachineName);
            var note = await _noteRepository.AddAsync(noteObject);
                
            return note.Id;
        }

        public async Task<bool> Remove(string id)
        {
            return (await this._noteRepository.DeleteAsync(id));
        }

        public async Task<bool> UpdateNoteAsUser(NoteAddUpdateDto n, string id, string token)
        {
            try
            {
                var currentNote = await GetNoteByIdAsUser(token, id);
                if (currentNote == null)
                {
                    return false;
                }

                var note = n.ToNote(id, currentNote.Type);
                var result = await this._noteFileRepository.UpdateNoteObject(
                    token,
                    currentNote.MachineName,
                    currentNote.BucketId,
                    n.Name,
                    n.Content
                );
                if (result == null) { return false; }
                if (!string.Equals(result.BucketId, currentNote.BucketId, StringComparison.OrdinalIgnoreCase))
                    return false;
                await _noteRepository.UpdateNoteFieldsAsync(
                    id, currentNote.BucketId, result.MachineName, n.Name, note.Type);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Note update failed ({ex.GetType().Name})");
                return false;
            }
        }

        public async Task<IList<Note>> FindByDate(DateTime d, IList<Note> notes)
        {
            return (await this._noteRepository.GetByDateAsync(d)).ToList();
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

        public async Task<IList<Note>> SearchNotes(string token, string bucketId, string query, int maxResults = 20, int page = 1)
        {
            if (string.IsNullOrEmpty(bucketId) || string.IsNullOrEmpty(query))
            {
                return [];
            }
            var offset = (page - 1) * maxResults;
            var notes = (await this._noteRepository.SearchByNameAsync(bucketId, query, maxResults, offset)).ToList();
            return notes;
        }

        public async Task<IList<Note>> GetNotesAsUser(string token, string? bucketId = null, int offset = 0, int pageSize = 10, int order = 0)
        {
            if (string.IsNullOrEmpty(bucketId))
            {
                return [];
            }
            var notes = this._noteRepository.GetRange(bucketId, offset, pageSize, order).AsQueryable();
            var ids = notes.Select(n => n.Id).ToList();
            if (_securityService == null) throw new IllegalNoteFileAccess();
            var notesWithBids = new Dictionary<Guid, Guid>();
            ids.ForEach(id =>
            {
                notesWithBids.Add(Guid.Parse(id), Guid.Parse(bucketId));
            });
            var notesIds = await _securityService.HasNotesAccess(token, notesWithBids);
            if (notesIds != null)
            {
                var notesAsList = notes.ToList();
                notesAsList.RemoveAll(n =>
                    notesIds.ContainsKey(Guid.Parse(n.Id)) && notesIds[Guid.Parse(n.Id)] == false
                );
                return notesAsList;
            }

            throw new ApplicationException("It appears that something failed while downloading notes");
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