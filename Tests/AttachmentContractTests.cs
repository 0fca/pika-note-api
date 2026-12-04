extern alias noteapi;

using System.Reflection;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using PikaCore.Infrastructure.Security;
using PikaNoteAPI.Application.Controllers;
using PikaNoteAPI.Application.Middlewares;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Services.Security;
using Xunit;
using NoteDocument = noteapi::Pika.Domain.Notes.Data.Note;

namespace PikaNoteAPI.Tests;

public class AttachmentContractTests
{
    [Fact]
    public void ServiceCookieReachesBothStorageEndpointsWithoutSharingContainers()
    {
        var baseAddress = new Uri("https://core.test/Api/v1");
        var first = NoteStorageHttpClient.CreateServiceCookies(baseAddress, "first");
        var second = NoteStorageHttpClient.CreateServiceCookies(baseAddress, "second");
        Assert.Equal("first", first.GetCookies(new Uri("https://core.test/Api/v1/AttachmentStorage/ResolveReference"))[".AspNet.Identity"]?.Value);
        Assert.Equal("first", first.GetCookies(new Uri("https://core.test/Api/v1/NoteStorage/Content"))[".AspNet.Identity"]?.Value);
        Assert.Equal("second", second.GetCookies(new Uri("https://core.test/Api/v1/AttachmentStorage/ResolveReference"))[".AspNet.Identity"]?.Value);
        Assert.Null(first.GetCookies(new Uri("https://other.test/Api/v1/AttachmentStorage/ResolveReference"))[".AspNet.Identity"]);
    }

    [Theory]
    [InlineData("NoteStorage")]
    [InlineData("NoteStorage/Content")]
    [InlineData("NoteStorage/Buckets")]
    public void StorageRoutesPreserveTheValidatedTokenAsOneQueryValue(string path)
    {
        const string token = "opaque+token/with=reserved&characters";
        var uri = NoteStorageHttpClient.CreateUserStorageUri(
            new Uri("https://core.test/Api/v1"), path, token, "bucket", "name&other");
        var query = QueryHelpers.ParseQuery(uri.Query);
        Assert.Equal(token, query["token"].ToString());
        Assert.Equal("name&other", query["objectName"].ToString());
        Assert.False(query.ContainsKey("characters"));
    }

    [Fact]
    public void ObjectIdentityIsStableAndScopedToBucketPathAndKey()
    {
        var bucket = Guid.NewGuid();
        var key = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        var first = AttachmentObjectIdentity.Create(bucket, "folder/file.txt", key);
        Assert.Equal(first, AttachmentObjectIdentity.Create(bucket, "folder/file.txt", key));
        Assert.NotEqual(first, AttachmentObjectIdentity.Create(Guid.NewGuid(), "folder/file.txt", key));
        Assert.NotEqual(first, AttachmentObjectIdentity.Create(bucket, "folder/other.txt", key));
        Assert.NotEqual(first, AttachmentObjectIdentity.Create(bucket, "folder/file.txt", new byte[32]));
    }

    [Fact]
    public void DifferentlyProtectedReferencesResolveToTheSameIdentity()
    {
        var protector = new IdDataProtection(new EphemeralDataProtectionProvider(), new UniqueCode());
        var first = protector.Encode("folder/file.txt");
        var second = protector.Encode("folder/file.txt");
        var bucket = Guid.NewGuid();
        var key = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        Assert.NotEqual(first, second);
        Assert.Equal(
            AttachmentObjectIdentity.Create(bucket, protector.Decode(first), key),
            AttachmentObjectIdentity.Create(bucket, protector.Decode(second), key));
    }

    [Fact]
    public void LegacyNoteWithoutAttachmentsDeserializes()
    {
        var type = typeof(AttachmentController).Assembly.GetType("Pika.Domain.Notes.Data.Note")!;
        var note = JsonConvert.DeserializeObject("{\"id\":\"n\",\"bucketId\":\"b\",\"humanName\":\"old\"}", type)!;
        Assert.Null(type.GetProperty("Attachments")!.GetValue(note));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task ControllerPreservesFailureClassificationForAllActions(int status)
    {
        var notes = new FailingNotes(status);
        var controller = new AttachmentController(notes, NullLogger<AttachmentController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        ValidatedUserCredential.Set(controller.HttpContext, "test");
        Assert.Equal(status, Assert.IsType<ObjectResult>(await controller.List("note", true)).StatusCode);
        Assert.Equal(status, Assert.IsType<ObjectResult>(await controller.Add("note", new AddAttachmentDto(), true)).StatusCode);
        Assert.Equal(status, Assert.IsType<ObjectResult>(await controller.Actions("note", "attachment")).StatusCode);
    }

    [Theory]
    [InlineData("{\"exp\":1796345476,\"iat\":1796345356,\"aud\":\"pika-core\",\"realm_access\":{\"roles\":[\"Administrator\"]},\"typ\":\"Bearer\"}")]
    [InlineData("{\"aud\":\"pika-core\",\"realm_access\":{\"roles\":[\"Administrator\"]},\"typ\":\"Bearer\",\"iat\":1796345356,\"exp\":1796345476}")]
    public void RawKeycloakPayloadPreservesDatesRegardlessOfClaimOrder(string json)
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var token = "eyJhbGciOiJub25lIn0." + encoded + ".";
        using var document = JwtPayloadReader.Read(token);
        Assert.True(JwtPayloadReader.TryGetNumericDate(document.RootElement, "iat", out var iat));
        Assert.Equal(1796345356L, iat);
        Assert.True(JwtPayloadReader.TryGetNumericDate(document.RootElement, "exp", out var exp));
        Assert.Equal(1796345476L, exp);
    }

    [Fact]
    public void DuplicateClaimNamesAreRejected()
    {
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            "{\"aud\":\"first\",\"aud\":\"second\"}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Throws<FormatException>(() => JwtPayloadReader.Read("eyJhbGciOiJub25lIn0." + payload + "."));
    }

}

public class CapturingLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => true;
    public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
}

public class FailingNotes(int status) : INotes
{
    private AttachmentRequestException Error() => new(status, "test", "failure");
    public Task<IReadOnlyList<AttachmentDTO>?> GetAttachments(string token, string noteId, bool metadataOnly = false) =>
        Task.FromException<IReadOnlyList<AttachmentDTO>?>(Error());
    public Task<AttachmentDTO?> AddAttachment(string token, string noteId, AddAttachmentDto input, bool metadataOnly = false) =>
        Task.FromException<AttachmentDTO?>(Error());
    public Task<AttachmentDTO?> GetAttachment(string token, string noteId, string attachmentId, bool initializeDownload = true) =>
        Task.FromException<AttachmentDTO?>(Error());
    public Task<string> Add(string token, NoteAddUpdateDto? note) => throw new NotSupportedException();
    public Task<bool> Remove(string id) => throw new NotSupportedException();
    public Task<bool> UpdateNoteAsUser(NoteAddUpdateDto note, string id, string token) => throw new NotSupportedException();
    public Task<IList<NoteDocument>> FindByDate(DateTime date, IList<NoteDocument> notes = null!) => throw new NotSupportedException();
    public virtual Task<NoteDTO?> GetNoteByIdAsUser(string token, string id) => throw new NotSupportedException();
    public Task<IList<NoteDocument>> GetNotesAsUser(string token, string bucketId, int offset, int pageSize, int order) => throw new NotSupportedException();
    public Task<IList<NoteDocument>> SearchNotes(string token, string bucketId, string query, int maxResults = 20, int page = 1) => throw new NotSupportedException();
    public virtual bool HasSecurityConfigured() => throw new NotSupportedException();
    public virtual void ConfigureSecurityService(ISecurityService securityService) => throw new NotSupportedException();
    public void ConfigureNoteStorageHttpClient(NoteStorageHttpClient client) => throw new NotSupportedException();
}

public class NotesProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        Handler(targetMethod!, args);
}
