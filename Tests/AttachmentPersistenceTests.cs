extern alias noteapi;

using System.Security.Claims;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using PikaNoteAPI.Adapters.Database.Note.Repositories;
using PikaNoteAPI.Domain;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http.Repositories;
using PikaNoteAPI.Infrastructure.Services.Security;
using Xunit;
using NoteDocument = noteapi::Pika.Domain.Notes.Data.Note;
using NoteAttachment = noteapi::Pika.Domain.Notes.Data.NoteAttachment;

namespace PikaNoteAPI.Tests;

public class AttachmentPersistenceTests
{
    [Fact]
    public async Task SameObjectIsNotAddedAgainFromAnotherCategory()
    {
        var fixture = new Fixture();
        var first = await fixture.Service.AddAttachment("user", fixture.Note.Id, Input("one", "reference-a"), true);
        var second = await fixture.Service.AddAttachment("user", fixture.Note.Id, Input("two", "reference-b"), true);
        Assert.Equal(first!.Id, second!.Id);
        Assert.Single(fixture.Note.Attachments!);
        Assert.Equal(1, fixture.Repository.Writes);
    }

    [Fact]
    public async Task LegacyWrappedReferenceIsUnwrappedBeforeIdentityComparison()
    {
        var fixture = new Fixture();
        var wrapped = fixture.Protection.CreateProtector("PikaNote.Attachments.ObjectPath.v1").Protect("core-reference");
        fixture.Note.AddAttachment(new NoteAttachment
        {
            Id = "legacy",
            BucketId = fixture.Note.BucketId,
            CategoryId = "old",
            ObjectPath = wrapped,
            DisplayName = "old"
        });
        var result = await fixture.Service.AddAttachment("user", fixture.Note.Id, Input("new", "new-reference"), true);
        Assert.Equal("legacy", result!.Id);
        Assert.Contains("core-reference", fixture.Files.Paths);
        Assert.DoesNotContain(wrapped, fixture.Files.Paths);
        Assert.Single(fixture.Note.Attachments!);
    }

    [Fact]
    public async Task MissingLegacyProtectionKeysDoNotPermitAnotherAttachment()
    {
        var fixture = new Fixture();
        var oldProvider = new EphemeralDataProtectionProvider();
        var wrapped = oldProvider.CreateProtector("PikaNote.Attachments.ObjectPath.v1").Protect("core-reference");
        fixture.Note.AddAttachment(new NoteAttachment
        {
            Id = "legacy",
            BucketId = fixture.Note.BucketId,
            CategoryId = "old",
            ObjectPath = wrapped,
            DisplayName = "old"
        });
        fixture.Files.InvalidReference = wrapped;
        var error = await Assert.ThrowsAsync<AttachmentRequestException>(
            () => fixture.Service.AddAttachment("user", fixture.Note.Id, Input("new", "new-reference"), true));
        Assert.Equal(409, error.StatusCode);
        Assert.Equal("saved_reference_unavailable", error.Code);
        Assert.Equal(0, fixture.Repository.Writes);
    }

    [Fact]
    public async Task IdentityVersionChangeReResolvesExistingReferences()
    {
        var fixture = new Fixture();
        fixture.Note.AddAttachment(new NoteAttachment
        {
            Id = "old",
            BucketId = fixture.Note.BucketId,
            CategoryId = "category",
            ObjectPath = "old-reference",
            ObjectId = "old-id",
            IdentityVersion = "1"
        });
        var result = await fixture.Service.AddAttachment("user", fixture.Note.Id, Input("other", "new-reference"), true);
        Assert.Equal("old", result!.Id);
        Assert.Contains("old-reference", fixture.Files.Paths);
        Assert.Single(fixture.Note.Attachments!);
    }

    [Fact]
    public async Task MissingLegacyObjectPreventsUnsafeDeduplication()
    {
        var fixture = new Fixture();
        fixture.Note.AddAttachment(new NoteAttachment
        {
            Id = "missing",
            BucketId = fixture.Note.BucketId,
            CategoryId = "old",
            ObjectPath = "missing-reference"
        });
        fixture.Files.MissingReference = "missing-reference";
        var error = await Assert.ThrowsAsync<AttachmentRequestException>(
            () => fixture.Service.AddAttachment("user", fixture.Note.Id, Input("new", "new-reference"), true));
        Assert.Equal(409, error.StatusCode);
        Assert.Equal("saved_object_unavailable", error.Code);
        Assert.Equal(0, fixture.Repository.Writes);
    }

    [Fact]
    public async Task ConcurrentDuplicateAddIsRecheckedAfterConflict()
    {
        var fixture = new Fixture();
        fixture.Repository.OnConflict = () => fixture.Note.AddAttachment(new NoteAttachment
        {
            Id = "concurrent",
            BucketId = fixture.Note.BucketId,
            CategoryId = "other",
            ObjectPath = "concurrent-reference",
            ObjectId = "same-object",
            IdentityVersion = "2"
        });
        var result = await fixture.Service.AddAttachment("user", fixture.Note.Id, Input("category", "reference"), true);
        Assert.Equal("concurrent", result!.Id);
        Assert.Single(fixture.Note.Attachments!);
        Assert.Equal(1, fixture.Repository.Attempts);
    }

    [Fact]
    public async Task CrossBucketLegacyRecordPreventsAttachmentAccess()
    {
        var fixture = new Fixture();
        fixture.Note.AddAttachment(new NoteAttachment
        {
            Id = "old",
            BucketId = Guid.NewGuid().ToString(),
            CategoryId = "category",
            ObjectPath = "old-reference"
        });
        var error = await Assert.ThrowsAsync<AttachmentRequestException>(
            () => fixture.Service.GetAttachment("user", fixture.Note.Id, "old"));
        Assert.Equal(403, error.StatusCode);
        Assert.Empty(fixture.Files.Paths);
    }

    [Fact]
    public async Task DeniedUserCannotResolveOrPersistAnAttachment()
    {
        var fixture = new Fixture();
        fixture.Service.ConfigureSecurityService(new AllowSecurity(false));
        var error = await Assert.ThrowsAsync<AttachmentRequestException>(
            () => fixture.Service.AddAttachment("user", fixture.Note.Id, Input("category", "reference"), true));
        Assert.Equal(403, error.StatusCode);
        Assert.Empty(fixture.Files.Paths);
        Assert.Equal(0, fixture.Repository.Writes);
    }

    [Fact]
    public async Task ExportAuthorizationRunsBeforeFetchingSavedContent()
    {
        var fixture = new Fixture();
        fixture.Service.ConfigureSecurityService(new AllowSecurity(false));
        var error = await Assert.ThrowsAsync<AttachmentRequestException>(
            () => fixture.Service.ReadForExport("user", fixture.Note.Id));
        Assert.Equal(403, error.StatusCode);
        Assert.Equal(0, fixture.Files.ContentReads);
    }

    [Fact]
    public async Task ExportReadsAuthoritativeSavedNoteAndBucket()
    {
        var fixture = new Fixture();
        var result = await fixture.Service.ReadForExport("user", fixture.Note.Id);
        Assert.Equal(fixture.Note.Id, result!.Id);
        Assert.Equal(fixture.Note.BucketId, result.BucketId);
        Assert.Equal(1, fixture.Files.ContentReads);
    }

    [Fact]
    public async Task MetadataListDoesNotInitializeDownloadsAndActionsAreFresh()
    {
        var fixture = new Fixture();
        var attachment = await fixture.Service.AddAttachment("user", fixture.Note.Id, Input("category", "reference"), true);
        fixture.Files.Paths.Clear();
        var list = await fixture.Service.GetAttachments("user", fixture.Note.Id, true);
        Assert.Single(list!);
        Assert.Empty(fixture.Files.Paths);
        var navigation = await fixture.Service.GetAttachment("user", fixture.Note.Id, attachment!.Id, false);
        Assert.Contains("bucketId=", navigation!.GoToUrl);
        Assert.False(fixture.Files.LastInitialize);
        var download = await fixture.Service.GetAttachment("user", fixture.Note.Id, attachment.Id);
        Assert.True(fixture.Files.LastInitialize);
        Assert.Equal("https://api.test/status", download!.StatusUrl);
    }

    [Fact]
    public async Task NoteEditPreservesExistingAttachments()
    {
        var fixture = new Fixture();
        fixture.Note.AddAttachment(new NoteAttachment { Id = "existing" });
        var result = await fixture.Service.UpdateNoteAsUser(
            new NoteAddUpdateDto { Name = "Updated", Content = "content" }, fixture.Note.Id, "user");
        Assert.True(result);
        Assert.Equal("Updated", fixture.Note.HumanName);
        Assert.Equal("existing", Assert.Single(fixture.Note.Attachments!).Id);
    }

    private static AddAttachmentDto Input(string category, string path) =>
        new() { CategoryId = category, ObjectPath = path, DisplayName = "file" };

    private sealed class Fixture
    {
        public NoteDocument Note { get; } = new();
        public IDataProtectionProvider Protection { get; } = new EphemeralDataProtectionProvider();
        public FakeFiles Files { get; } = new();
        public FakeRepository Repository { get; }
        public Notes Service { get; }

        public Fixture()
        {
            Note.GenerateId();
            Note.UpdateBucketId(Guid.NewGuid().ToString());
            Note.UpdateMachineName("note-path");
            Repository = new FakeRepository(Note);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AttachmentStorage:BrowserBaseUrl"] = "https://browser.test"
            }).Build();
            Service = new Notes(Repository, Files, Protection, configuration);
            Service.ConfigureSecurityService(new AllowSecurity());
        }
    }

    private sealed class AllowSecurity(bool allowed = true) : ISecurityService
    {
        public Task ConfigureAccessToken(string token, IEnumerable<Claim> claims) => Task.CompletedTask;
        public Task<Dictionary<Guid, bool>?> HasNotesAccess(string token, Dictionary<Guid, Guid> guids) =>
            Task.FromResult<Dictionary<Guid, bool>?>(guids.Keys.ToDictionary(id => id, _ => allowed));
        public Task<TokenValidationResult> RefreshTokenAsync(string? token, string? refresh) => Task.FromResult(TokenValidationResult.Success());
    }

    private sealed class FakeFiles : INoteFileRepository
    {
        public List<string> Paths { get; } = [];
        public string? InvalidReference { get; set; }
        public string? MissingReference { get; set; }
        public bool LastInitialize { get; private set; }
        public int ContentReads { get; private set; }
        public Task<string> GetNoteContentByIdAsUser(string token, string objectName, string bucketId)
        {
            ContentReads++;
            return Task.FromResult("content");
        }
        public Task<AddNoteResultDTO?> CreateNoteObject(string token, string objectName, string bucketId, string humanName, string content) =>
            throw new NotSupportedException();
        public Task<UpdateNoteResultDTO?> UpdateNoteObject(string token, string objectName, string bucketId, string humanName, string content) =>
            Task.FromResult<UpdateNoteResultDTO?>(new() { BucketId = bucketId, MachineName = objectName });
        public Task<ResolvedAttachmentDTO> ResolveAttachment(string token, string bucketId, string categoryId, string objectPath, bool initializeDownload = false)
        {
            Paths.Add(objectPath);
            LastInitialize = initializeDownload;
            if (objectPath == InvalidReference)
                throw new AttachmentRequestException(400, "invalid_reference", "invalid");
            if (objectPath == MissingReference)
                throw new AttachmentRequestException(404, "object_not_found", "missing");
            return Task.FromResult(new ResolvedAttachmentDTO
            {
                ObjectId = "same-object",
                IdentityVersion = "2",
                Status = "pending",
                StatusUrl = "https://api.test/status",
                DownloadUrl = "https://api.test/file"
            });
        }
        public void ConfigureNoteStorageHttpClient(NoteStorageHttpClient client) => throw new NotSupportedException();
    }

    private sealed class FakeRepository(NoteDocument note) : INoteRepository, PikaNoteAPI.Domain.Contract.INoteAskMetadata
    {
        public int Attempts { get; private set; }
        public int Writes { get; private set; }
        public Action? OnConflict { get; set; }
        public Task<NoteDocument> AddAsync(NoteDocument item) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string id) => throw new NotSupportedException();
        public Task<IEnumerable<NoteDocument>> GetByDateAsync(DateTime timestamp, IList<NoteDocument> notes = null!) => throw new NotSupportedException();
        public Task<NoteDocument?> FindByIdAsync(string id) => Task.FromResult<NoteDocument?>(id == note.Id ? note : null);
        public Task<(NoteDocument Note, string ETag)?> FindVersionedAsync(string id) =>
            Task.FromResult<(NoteDocument, string)?>(id == note.Id ? (note, "etag") : null);
        public Task<bool> TryAddAttachmentAsync(string id, string etag, NoteAttachment attachment, bool hasArray)
        {
            Attempts++;
            if (OnConflict != null)
            {
                var conflict = OnConflict;
                OnConflict = null;
                conflict();
                return Task.FromResult(false);
            }
            note.AddAttachment(attachment);
            Writes++;
            return Task.FromResult(true);
        }
        public Task UpdateNoteFieldsAsync(string id, string bucketId, string machineName, string humanName, string type)
        {
            note.UpdateHumanName(humanName);
            note.UpdateMachineName(machineName);
            return Task.CompletedTask;
        }
        public IEnumerable<NoteDocument> GetRange(string bucketId, int offset = 0, int pageSize = 10, int order = 0) => throw new NotSupportedException();
        public Task<IEnumerable<NoteDocument>> SearchByNameAsync(string bucketId, string query, int maxResults = 20, int offset = 0) => throw new NotSupportedException();
        public Task<PikaNoteAPI.Domain.Contract.NoteAskSnapshot?> Read(string id, CancellationToken cancellationToken) =>
            Task.FromResult<PikaNoteAPI.Domain.Contract.NoteAskSnapshot?>(id == note.Id ? new(note, "etag") : null);
        public Task<PikaNoteAPI.Domain.Contract.NoteAskPage> Page(Guid bucketId, string? cursor, int size, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PikaNoteAPI.Domain.Contract.NoteAskSnapshot?> Begin(PikaNoteAPI.Domain.Contract.NoteAskSnapshot snapshot,
            string operation, bool deleting, CancellationToken cancellationToken)
        {
            note.BeginCreation(operation);
            return Task.FromResult<PikaNoteAPI.Domain.Contract.NoteAskSnapshot?>(new(note, "pending-etag"));
        }
        public Task<bool> Complete(string id, string bucketId, string operation, string locator, string title, string type,
            bool indexingEnabled, CancellationToken cancellationToken) =>
            // This attachment-only fake does not model the persisted indexing flag.
            Task.FromResult(note.CompleteContentMutation(operation, locator, title, type));
        public Task<bool> AdoptLegacy(PikaNoteAPI.Domain.Contract.NoteAskSnapshot snapshot, string revision, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> Delete(PikaNoteAPI.Domain.Contract.NoteAskSnapshot snapshot, string operation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
