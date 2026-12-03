using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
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
    public class Notes : INotes
    {
        private readonly NoteRepository _noteRepository;
        private readonly NoteFileRepository _noteFileRepository;
        private readonly IDataProtector _legacyAttachmentPathProtector;
        private ISecurityService? _securityService;
        public Notes(NoteRepository noteRepository, 
                    NoteFileRepository noteFileRepository,
                    IDataProtectionProvider dataProtectionProvider
            )
        {
            this._noteRepository = noteRepository;
            this._noteFileRepository = noteFileRepository;
            this._legacyAttachmentPathProtector =
                dataProtectionProvider.CreateProtector("PikaNote.Attachments.ObjectPath.v1");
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
                note.UpdateBucketId(result.BucketId);
                note.UpdateMachineName(result.MachineName);
                note.UpdateHumanName(n.Name);
                await this._noteRepository.UpdateAsync(id, note);
                
                return result.BucketId == note.BucketId && result.MachineName == note.MachineName;
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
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

        public async Task<IReadOnlyList<AttachmentDTO>?> GetAttachments(string token, string noteId)
        {
            if (await GetNoteByIdAsUser(token, noteId) == null)
            {
                return null;
            }

            var note = await _noteRepository.FindByIdAsync(noteId);
            if (note == null)
            {
                return null;
            }

            var result = new List<AttachmentDTO>();
            foreach (var attachment in note.Attachments ?? [])
            {
                result.Add(await ToAttachmentDto(token, attachment));
            }

            return result;
        }

        public async Task<AttachmentDTO?> AddAttachment(string token, string noteId, AddAttachmentDto input)
        {
            if (input == null || string.IsNullOrWhiteSpace(input.CategoryId)
                || string.IsNullOrWhiteSpace(input.ObjectPath)
                || string.IsNullOrWhiteSpace(input.DisplayName))
            {
                throw new ArgumentException("categoryId, objectPath, and displayName are required.");
            }

            if (await GetNoteByIdAsUser(token, noteId) == null)
            {
                return null;
            }

            var note = await _noteRepository.FindByIdAsync(noteId);
            if (note == null)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(note.BucketId))
            {
                throw new InvalidOperationException("The note does not have a valid bucket.");
            }

            var download = await InitializeAttachmentDownload(
                token, note.BucketId, input.CategoryId, input.ObjectPath);
            if (download == null)
            {
                throw new ArgumentException("The referenced PikaCore object does not exist or is not accessible.");
            }

            var existing = (note.Attachments ?? [])
                .FirstOrDefault(attachment =>
                    attachment.BucketId == note.BucketId
                    && attachment.CategoryId == input.CategoryId
                    && (attachment.ObjectPath == input.ObjectPath
                        || attachment.ObjectPath == _legacyAttachmentPathProtector.Protect(input.ObjectPath)));
            if (existing != null)
            {
                return await ToAttachmentDto(token, existing);
            }

            var attachment = new NoteAttachment
            {
                Id = Guid.NewGuid().ToString(),
                BucketId = note.BucketId,
                CategoryId = input.CategoryId,
                ObjectPath = input.ObjectPath,
                DisplayName = input.DisplayName,
                ContentType = download.ContentType ?? input.ContentType,
                Size = download.Size ?? input.Size,
                LastModified = download.LastModified ?? input.LastModified,
                AddedAt = DateTimeOffset.UtcNow
            };
            note.AddAttachment(attachment);
            await _noteRepository.UpdateAsync(noteId, note);
            return await ToAttachmentDto(token, attachment);
        }

        public async Task<AttachmentDTO?> GetAttachment(string token, string noteId, string attachmentId)
        {
            var attachments = await GetAttachments(token, noteId);
            return attachments?.FirstOrDefault(attachment => attachment.Id == attachmentId);
        }

        private async Task<AttachmentDTO> ToAttachmentDto(string token, NoteAttachment attachment)
        {
            var download = await InitializeAttachmentDownload(
                token, attachment.BucketId, attachment.CategoryId, attachment.ObjectPath);
            if (download == null)
            {
                throw new InvalidOperationException("The referenced PikaCore object is no longer accessible.");
            }

            return new AttachmentDTO
            {
                Id = attachment.Id,
                BucketId = attachment.BucketId,
                CategoryId = attachment.CategoryId,
                DisplayName = attachment.DisplayName,
                ContentType = attachment.ContentType ?? download.ContentType,
                Size = attachment.Size ?? download.Size,
                LastModified = attachment.LastModified ?? download.LastModified,
                AddedAt = attachment.AddedAt,
                DownloadUrl = download.DownloadUrl,
                GoToUrl = download.DownloadUrl.Replace("inline=false", "inline=true",
                    StringComparison.Ordinal)
            };
        }

        private async Task<AttachmentStorageDownloadDTO?> InitializeAttachmentDownload(
            string token,
            string bucketId,
            string categoryId,
            string objectPath)
        {
            var download = await _noteFileRepository.InitializeAttachmentDownload(
                token, bucketId, categoryId, objectPath);
            if (download != null)
            {
                return download;
            }

            try
            {
                var legacyObjectPath = _legacyAttachmentPathProtector.Unprotect(objectPath);
                if (!string.Equals(legacyObjectPath, objectPath, StringComparison.Ordinal))
                {
                    return await _noteFileRepository.InitializeAttachmentDownload(
                        token, bucketId, categoryId, legacyObjectPath);
                }
            }
            catch (Exception exception) when (exception is ArgumentException
                or FormatException
                or System.Security.Cryptography.CryptographicException)
            {
                // The path is canonical PikaCore data, not a legacy Pika Note value.
            }

            return null;
        }
    }
}