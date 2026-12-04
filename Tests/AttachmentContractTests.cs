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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using PikaCore.Infrastructure.Security;
using PikaNoteAPI.Application.Controllers;
using PikaNoteAPI.Application.Filters;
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
        controller.HttpContext.Request.Headers.Cookie = ".AspNet.Identity=test";
        Assert.Equal(status, Assert.IsType<ObjectResult>(await controller.List("note", true)).StatusCode);
        Assert.Equal(status, Assert.IsType<ObjectResult>(await controller.Add("note", new AddAttachmentDto(), true)).StatusCode);
        Assert.Equal(status, Assert.IsType<ObjectResult>(await controller.Actions("note", "attachment")).StatusCode);
    }

    [Theory]
    [InlineData(false, 401)]
    [InlineData(true, 503)]
    public async Task AuthorizationFilterDistinguishesUserRejectionFromOutage(bool unavailable, int status)
    {
        var security = DispatchProxy.Create<ISecurityService, NotesProxy>();
        ((NotesProxy)(object)security).Handler = (_, _) =>
            Task.FromResult(unavailable ? TokenValidationResult.Unavailable() : TokenValidationResult.Failure());
        var actionContext = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        var context = new AuthorizationFilterContext(actionContext, new List<IFilterMetadata>());
        await new PikaCoreAuthorizationFilter(security, NullLogger<PikaCoreAuthorizationFilter>.Instance)
            .OnAuthorizationAsync(context);
        Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeActionResult>(context.Result).StatusCode);
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"isAuthenticated\":true,\"username\":null}", true)]
    [InlineData("{\"isAuthenticated\":false,\"username\":null}", false)]
    public void MalformedIdentityStatusIsNotMistakenForRejectedCredentials(string body, bool unavailable)
    {
        var result = SecurityService.ParseStatusResponse(body);
        Assert.False(result.IsValid);
        Assert.Equal(unavailable, result.IsUnavailable);
    }

    [Fact]
    public async Task MalformedCookieIsRejectedWithoutInvokingAuthorizationPipeline()
    {
        var invoked = false;
        var middleware = new EnsureJwtBearerValidMiddleware(
            _ => { invoked = true; return Task.CompletedTask; },
            new ConfigurationBuilder().Build(), NullLogger<EnsureJwtBearerValidMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = ".AspNet.Identity=not-a-jwt";
        await middleware.InvokeAsync(context);
        Assert.False(invoked);
        Assert.Equal(401, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("Administrator", true)]
    [InlineData("Moderator", true)]
    [InlineData("User", false)]
    [InlineData("administrator", false)]
    public async Task AttachmentRolePolicyRecognizesRolesInKeycloakAccessToken(string role, bool allowed)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        new PikaNoteAPI.Startup(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Authority"] = "https://identity.test" }).Build())
            .ConfigureServices(services);
        var logger = new CapturingLogger<PikaNoteAPI.Startup>();
        services.AddSingleton<ILogger<PikaNoteAPI.Startup>>(logger);
        using var provider = services.BuildServiceProvider();
        var policy = await provider.GetRequiredService<IAuthorizationPolicyProvider>()
            .GetPolicyAsync("AdministratorOrModerator");
        var context = new DefaultHttpContext { RequestServices = provider };
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask,
            new EndpointMetadataCollection(new ControllerActionDescriptor
            {
                ControllerTypeInfo = typeof(AttachmentController).GetTypeInfo()
            }), "attachments"));
        var payload = new JwtPayload
        {
            ["realm_access"] = new Dictionary<string, object> { ["roles"] = new[] { role } },
            ["aud"] = "pika-core"
        };
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(), payload));
        context.Request.Headers.Cookie = ".AspNet.Identity=" + token;
        var middleware = new MapJwtClaimsToIdentityMiddleware(_ => Task.CompletedTask);
        await middleware.InvokeAsync(context);
        var result = await provider.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(context.User, context, policy!);
        Assert.Equal(allowed, result.Succeeded);
        if (allowed)
            Assert.Empty(logger.Messages);
        else
        {
            Assert.Contains(logger.Messages, message =>
                message.Contains("Attachment role policy denied") && !message.Contains(token));
            Assert.Equal(context.TraceIdentifier, context.Response.Headers["X-Pika-Auth-Diagnostic-Id"].ToString());
            Assert.Contains(logger.Messages, message => message.Contains($"Diagnostic ID: {context.TraceIdentifier}"));
            Assert.Contains(logger.Messages, message =>
                message.Contains("realm_access present: True") &&
                message.Contains("required role mapped: False") &&
                message.Contains($"required role mapped ignoring case: {role == "administrator"}"));
        }
    }

    [Theory]
    [InlineData("{\"exp\":1796345476,\"iat\":1796345356,\"aud\":\"pika-core\",\"realm_access\":{\"roles\":[\"Administrator\"]},\"typ\":\"Bearer\"}")]
    [InlineData("{\"aud\":\"pika-core\",\"realm_access\":{\"roles\":[\"Administrator\"]},\"typ\":\"Bearer\",\"iat\":1796345356,\"exp\":1796345476}")]
    public async Task RawKeycloakPayloadPreservesRolesAndDatesRegardlessOfClaimOrder(string json)
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var token = "eyJhbGciOiJub25lIn0." + encoded + ".";
        using var document = JwtPayloadReader.Read(token);
        Assert.True(JwtPayloadReader.TryGetNumericDate(document.RootElement, "iat", out var iat));
        Assert.Equal(1796345356L, iat);
        Assert.True(JwtPayloadReader.TryGetNumericDate(document.RootElement, "exp", out var exp));
        Assert.Equal(1796345476L, exp);
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = ".AspNet.Identity=" + token;
        await new MapJwtClaimsToIdentityMiddleware(_ => Task.CompletedTask).InvokeAsync(context);
        Assert.True(context.User.IsInRole("Administrator"));
        var diagnostics = Assert.IsType<RoleMappingDiagnostics>(context.Items[MapJwtClaimsToIdentityMiddleware.RoleDiagnosticsKey]);
        Assert.True(diagnostics.HasIat);
        Assert.True(diagnostics.RealmAccessInPayload);
        Assert.True(diagnostics.RequiredRoleMapped);
    }

    [Fact]
    public void DuplicateClaimNamesAreRejected()
    {
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            "{\"aud\":\"first\",\"aud\":\"second\"}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Throws<FormatException>(() => JwtPayloadReader.Read("eyJhbGciOiJub25lIn0." + payload + "."));
    }

    [Fact]
    public async Task RoleDiagnosticsDoNotClaimMissingRealmAccessWasMapped()
    {
        var context = new DefaultHttpContext();
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(),
            new JwtPayload { ["aud"] = "pika-core" }));
        context.Request.Headers.Cookie = ".AspNet.Identity=" + token;
        await new MapJwtClaimsToIdentityMiddleware(_ => Task.CompletedTask).InvokeAsync(context);
        var diagnostics = Assert.IsType<RoleMappingDiagnostics>(context.Items[MapJwtClaimsToIdentityMiddleware.RoleDiagnosticsKey]);
        Assert.False(diagnostics.RealmAccessInPayload);
        Assert.True(diagnostics.AudienceInPayload);
        Assert.False(diagnostics.RealmAccessPresent);
        Assert.False(diagnostics.RealmRolesPresent);
        Assert.False(diagnostics.RequiredRoleMapped);
        Assert.False(diagnostics.CaseInsensitiveRoleMapped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateIdentityCookiesAreCountedWithoutLoggingTheirValues(bool adminFirst)
    {
        var noRoles = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(),
            new JwtPayload { ["aud"] = "pika-core" }));
        var admin = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(),
            new JwtPayload { ["realm_access"] = new Dictionary<string, object> { ["roles"] = new[] { "Administrator" } } }));
        var context = new DefaultHttpContext();
        var first = adminFirst ? admin : noRoles;
        var second = adminFirst ? noRoles : admin;
        context.Request.Headers.Cookie = $".AspNet.Identity={first}; .AspNet.Identity={second}; .AspNet.Identity.Refresh=refresh";
        Assert.Equal(2, PikaNoteAPI.Startup.CountIdentityCookies(context.Request));
        await new MapJwtClaimsToIdentityMiddleware(_ => Task.CompletedTask).InvokeAsync(context);
        var diagnostics = Assert.IsType<RoleMappingDiagnostics>(context.Items[MapJwtClaimsToIdentityMiddleware.RoleDiagnosticsKey]);
        Assert.Equal(!adminFirst, diagnostics.RealmAccessInPayload);
        Assert.Equal(!adminFirst, diagnostics.RequiredRoleMapped);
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
    public Task<NoteDTO?> GetNoteByIdAsUser(string token, string id) => throw new NotSupportedException();
    public Task<IList<NoteDocument>> GetNotesAsUser(string token, string bucketId, int offset, int pageSize, int order) => throw new NotSupportedException();
    public Task<IList<NoteDocument>> SearchNotes(string token, string bucketId, string query, int maxResults = 20, int page = 1) => throw new NotSupportedException();
    public bool HasSecurityConfigured() => throw new NotSupportedException();
    public void ConfigureSecurityService(ISecurityService securityService) => throw new NotSupportedException();
    public void ConfigureNoteStorageHttpClient(NoteStorageHttpClient client) => throw new NotSupportedException();
}

public class NotesProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        Handler(targetMethod!, args);
}
