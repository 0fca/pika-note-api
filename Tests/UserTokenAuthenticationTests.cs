using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using OpenIddict.Validation.SystemNetHttp;
using OpenIddict.Validation;
using OpenIddict.Client;
using OpenIddict.Client.SystemNetHttp;
using OpenIddict.Abstractions;
using PikaNoteAPI.Application.Controllers;
using PikaNoteAPI.Application.Extensions;
using PikaNoteAPI.Application.Middlewares;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Services.Security;
using PikaNoteAPI.Infrastructure.Services.Pdf;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;
using Xunit;

namespace PikaNoteAPI.Tests;

public sealed class UserTokenAuthenticationTests(UserTokenAuthenticationTests.Fixture fixture)
    : IClassFixture<UserTokenAuthenticationTests.Fixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorePdfStorageAcceptsRealIntrospectionWithoutALiteralIssuerClaim(bool encrypted)
    {
        var validation = fixture.ApiServices.GetRequiredService<OpenIddictValidationService>();
        var principal = await validation.ValidateAccessTokenAsync("administrator");
        Assert.Null(principal.GetClaim(OpenIddictConstants.Claims.Issuer));
        using var core = new PdfCoreStorageTests.Fixture(encrypted, validation,
            fixture.ApiServices.GetRequiredService<IConfiguration>()["Authority"]!);
        core.Configuration["AttachmentStorage:UserTokenAudience"] = "test-api";
        core.Request.UserToken = "administrator";
        var stored = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await core.Controller.Store(core.Request));
        Assert.True(JsonSerializer.SerializeToElement(stored.Value).GetProperty("stored").GetBoolean());
        Assert.Equal(core.Request.Content, core.StoredContent);
        core.Request.Content = null;
        core.Indexed = true;
        var retry = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await core.Controller.Store(core.Request));
        Assert.Equal(core.CategoryId.ToString("D"),
            JsonSerializer.SerializeToElement(retry.Value).GetProperty("categoryId").GetString());
        Assert.Equal(1, core.Uploads);
    }

    [Theory]
    [InlineData("download")]
    [InlineData("store")]
    [InlineData("attach")]
    public async Task PdfHttpWorkflowEnforcesRoleConsentOwnershipAndConsumption(string destination)
    {
        var saved = new ExportAccess();
        var core = new Mock<IPdfCoreStorage>();
        core.Setup(storage => storage.Store("administrator", It.IsAny<PdfCoreUpload>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PdfCoreReceipt
            {
                Stored = true,
                ObjectPath = "protected-reference",
                CategoryId = Guid.NewGuid().ToString(),
                DisplayName = "Saved title.pdf",
                ContentType = "application/pdf",
                Size = 100
            });
        var attachments = new Mock<IPdfNoteAttachmentWriter>();
        attachments.Setup(writer => writer.Attach("administrator", saved.Note.Id, It.IsAny<PdfCoreReceipt>()))
            .ReturnsAsync(true);
        await using var api = await fixture.CreateApiAsync(configureServices: services =>
        {
            services.AddSingleton<INoteExportAccess>(saved);
            services.AddSingleton(core.Object);
            services.AddSingleton(attachments.Object);
        });
        using var client = Fixture.CreateClient(api);
        async Task<HttpResponseMessage> Post(string path, string token, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await client.SendAsync(request);
        }
        var path = $"/notes/{saved.Note.Id}/pdf-exports";
        using var denied = await Post(path, "active", new { });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(0, saved.Reads);
        using var warning = await Post(path, "administrator", new { });
        Assert.Equal(HttpStatusCode.Conflict, warning.StatusCode);
        using var challenge = JsonDocument.Parse(await warning.Content.ReadAsStringAsync());
        var confirmation = challenge.RootElement.GetProperty("payload").GetProperty("confirmationToken").GetString();
        using var otherConsent = await Post(path, "other-administrator", new { confirmationToken = confirmation });
        Assert.Equal(HttpStatusCode.Conflict, otherConsent.StatusCode);
        using var created = await Post(path, "administrator", new { confirmationToken = confirmation });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var creation = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = creation.RootElement.GetProperty("payload").GetProperty("exportId").GetGuid();
        var artifacts = api.Services.GetRequiredService<PdfArtifactStore>();
        Assert.True(File.Exists(artifacts.PdfPath(id)));
        var action = destination == "download" ? "download" : "store";
        using var idor = await Post($"{path}/{id}/{action}", "other-administrator", new { attachToNote = true });
        Assert.Equal(HttpStatusCode.NotFound, idor.StatusCode);
        Assert.True(File.Exists(artifacts.PdfPath(id)));
        if (destination != "download")
        {
            attachments.Setup(writer => writer.Attach("administrator", saved.Note.Id, It.IsAny<PdfCoreReceipt>()))
                .Callback(() => Assert.False(File.Exists(artifacts.PdfPath(id))))
                .ReturnsAsync(true);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var stored = await Post($"{path}/{id}/store", "administrator",
                    new { attachToNote = destination == "attach" });
                Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
                using var receipt = JsonDocument.Parse(await stored.Content.ReadAsStringAsync());
                var payload = receipt.RootElement.GetProperty("payload");
                Assert.True(payload.GetProperty("stored").GetBoolean());
                Assert.Equal(destination == "attach", payload.GetProperty("attached").GetBoolean());
                Assert.False(payload.GetProperty("attachmentPending").GetBoolean());
                Assert.False(File.Exists(artifacts.PdfPath(id)));
            }
            core.Verify(storage => storage.Store("administrator", It.IsAny<PdfCoreUpload>(),
                It.IsAny<CancellationToken>()), Times.Once);
            attachments.Verify(writer => writer.Attach("administrator", saved.Note.Id, It.IsAny<PdfCoreReceipt>()),
                destination == "attach" ? Times.Once() : Times.Never());
            return;
        }
        using var download = await Post($"{path}/{id}/download", "administrator", new { });
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("application/pdf", download.Content.Headers.ContentType!.MediaType);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString((await download.Content.ReadAsByteArrayAsync())[..5]));
        Assert.False(File.Exists(artifacts.PdfPath(id)));
        using var replay = await Post($"{path}/{id}/download", "administrator", new { });
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
    }

    private sealed class ExportAccess : INoteExportAccess
    {
        public AuthorizedExportNote Note { get; } = new(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(),
            "Saved title", "<p>Body</p><span data-pika-mask='1'><input type='password' value='Private PDF value'></span>", "note");
        public int Reads { get; private set; }
        public Task<AuthorizedExportNote?> ReadForExport(string token, string noteId)
        {
            Reads++;
            return Task.FromResult<AuthorizedExportNote?>(noteId == Note.Id ? Note : null);
        }
    }

    [Theory]
    [InlineData("active", HttpStatusCode.OK)]
    [InlineData("audience-array", HttpStatusCode.OK)]
    [InlineData("inactive", HttpStatusCode.Unauthorized)]
    [InlineData("expired", HttpStatusCode.Unauthorized)]
    [InlineData("missing-expiry", HttpStatusCode.Unauthorized)]
    [InlineData("wrong-issuer", HttpStatusCode.Unauthorized)]
    [InlineData("missing-issuer", HttpStatusCode.Unauthorized)]
    [InlineData("wrong-audience", HttpStatusCode.Unauthorized)]
    [InlineData("missing-audience", HttpStatusCode.Unauthorized)]
    [InlineData("type-refresh", HttpStatusCode.Unauthorized)]
    [InlineData("type-offline", HttpStatusCode.Unauthorized)]
    [InlineData("type-refresh-mixed-case", HttpStatusCode.Unauthorized)]
    [InlineData("type-bearer", HttpStatusCode.OK)]
    [InlineData("type-other", HttpStatusCode.OK)]
    public async Task ValidatesIntrospectionClaims(string token, HttpStatusCode expected)
    {
        using var response = await fixture.Send("/protected", token);
        Assert.Equal(expected, response.StatusCode);
        Assert.Contains(token, fixture.Tokens);
        if (expected == HttpStatusCode.OK)
            Assert.Equal(token, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/notes")]
    [InlineData("/notes/note-id")]
    [InlineData("/notes/search?bucketId=bucket&query=text")]
    [InlineData("/Notes/buckets")]
    [InlineData("/notes/note-id/attachments")]
    [InlineData("/notes/note-id/attachments/attachment-id/actions")]
    [InlineData("/ChatTool/Available")]
    [InlineData("/Security/Check")]
    public async Task UserDataControllersRejectInactiveTokensBeforeExecuting(string path)
    {
        using var response = await fixture.Send(path, "inactive");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task NoteReadUsesTheValidatedCookieInsteadOfTheBearerHeader()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/notes/note-id");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "inactive");
        request.Headers.Add("Cookie", ".AspNet.Identity=real-note-cookie");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("real-note-cookie", fixture.ForwardedTokens);
    }

    [Fact]
    public async Task ServiceClientCredentialsStillWorkAlongsideUserIntrospection()
    {
        using var userResponse = await fixture.Send("/protected", "active");
        Assert.Equal(HttpStatusCode.OK, userResponse.StatusCode);
        var client = fixture.ApiServices.GetRequiredService<OpenIddictClientService>();
        var token = await client.AuthenticateWithClientCredentialsAsync(
            new OpenIddictClientModels.ClientCredentialsAuthenticationRequest { RegistrationId = "base" });
        Assert.Equal(fixture.ServiceToken, token.AccessToken);
        Assert.Contains("/token", fixture.Requests);
    }

    [Fact]
    public async Task AuthenticationOnlyCredentialsSupportIntrospectionAndStorageService()
    {
        await using var api = await fixture.CreateApiAsync(additionalSettings: new Dictionary<string, string?>
        {
            ["ClientId"] = null,
            ["ClientSecret"] = null,
            ["Authentication:ClientId"] = "test-client",
            ["Authentication:ClientSecret"] = Fixture.ClientSecret
        });
        using var http = Fixture.CreateClient(api);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/protected");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "active");
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var client = api.Services.GetRequiredService<OpenIddictClientService>();
        var token = await client.AuthenticateWithClientCredentialsAsync(
            new OpenIddictClientModels.ClientCredentialsAuthenticationRequest { RegistrationId = "base" });
        Assert.Equal(fixture.ServiceToken, token.AccessToken);
    }

    [Fact]
    public async Task ExplicitServiceCredentialsRemainIndependentOfIntrospectionCredentials()
    {
        await using var api = await fixture.CreateApiAsync(additionalSettings: new Dictionary<string, string?>
        {
            ["Authentication:ClientId"] = "another-introspection-client",
            ["Authentication:ClientSecret"] = "another-introspection-secret"
        });
        var client = api.Services.GetRequiredService<OpenIddictClientService>();
        var token = await client.AuthenticateWithClientCredentialsAsync(
            new OpenIddictClientModels.ClientCredentialsAuthenticationRequest { RegistrationId = "base" });
        Assert.Equal(fixture.ServiceToken, token.AccessToken);
    }

    [Fact]
    public async Task PartialServiceCredentialsAreNotCombinedWithIntrospectionCredentials()
    {
        await using var api = await fixture.CreateApiAsync(additionalSettings: new Dictionary<string, string?>
        {
            ["ClientId"] = "test-client",
            ["ClientSecret"] = null,
            ["Authentication:ClientId"] = "test-client",
            ["Authentication:ClientSecret"] = Fixture.ClientSecret
        });
        var client = api.Services.GetRequiredService<OpenIddictClientService>();
        await Assert.ThrowsAsync<OpenIddictExceptions.ProtocolException>(async () =>
            await client.AuthenticateWithClientCredentialsAsync(
                new OpenIddictClientModels.ClientCredentialsAuthenticationRequest { RegistrationId = "base" }));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task StorageInitializationReportsServiceCredentialFailureWithoutLeakingSecrets(bool valid, bool authenticationOnly)
    {
        await using var api = await fixture.CreateApiAsync(
            valid ? null : "ClientSecret", valid ? null : "rejected-service-secret",
            additionalSettings: authenticationOnly ? new Dictionary<string, string?>
            {
                ["ClientId"] = null,
                ["ClientSecret"] = null,
                ["Authentication:ClientId"] = "test-client",
                ["Authentication:ClientSecret"] = Fixture.ClientSecret
            } : null);
        var client = api.Services.GetRequiredService<OpenIddictClientService>();
        var cache = api.Services.GetRequiredService<IDistributedCache>();
        var logger = new CapturingLogger<NoteFileStorageSecurity>();
        var security = DispatchProxy.Create<ISecurityService, NotesProxy>();
        var configuredToken = "";
        ((NotesProxy)(object)security).Handler = (method, args) =>
        {
            Assert.Equal(nameof(ISecurityService.ConfigureAccessToken), method.Name);
            configuredToken = (string)args![0]!;
            return Task.CompletedTask;
        };
        var notes = new StorageSecurityNotes();
        var invoked = false;
        var middleware = new NoteFileStorageSecurity(notes, security, client, cache, logger,
            api.Services.GetRequiredService<IConfiguration>(),
            _ => { invoked = true; return Task.CompletedTask; });
        var context = new DefaultHttpContext { TraceIdentifier = "storage-auth-test" };

        await middleware.InvokeAsync(context);

        if (valid)
        {
            Assert.True(invoked);
            Assert.True(notes.HasSecurityConfigured());
            Assert.Equal(fixture.ServiceToken, configuredToken);
        }
        else
        {
            Assert.False(invoked);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
            Assert.Equal(context.TraceIdentifier, context.Response.Headers["X-Pika-Auth-Diagnostic-Id"].ToString());
            Assert.Contains(logger.Messages, message =>
                message.Contains("TraceId=storage-auth-test") && message.Contains("Error=invalid_client"));
            Assert.DoesNotContain(logger.Messages, message =>
                message.Contains("rejected-service-secret") || message.Contains("private-token-endpoint-description"));
        }
    }

    private sealed class StorageSecurityNotes : FailingNotes
    {
        private bool _configured;
        public StorageSecurityNotes() : base(503) { }
        public override bool HasSecurityConfigured() => _configured;
        public override void ConfigureSecurityService(ISecurityService securityService) => _configured = true;
    }

    [Fact]
    public async Task OnlyValidatedRealmRolesGrantAccess()
    {
        using var administrator = await fixture.Send("/role", "administrator");
        using var moderator = await fixture.Send("/role", "moderator");
        using var realmRoles = await fixture.Send("/role", "realm-roles");
        using var wrongCase = await fixture.Send("/role", "lowercase-role");
        var spoofed = JwtWithAdministratorRole();
        using var untrustedJwt = await fixture.Send("/role", spoofed);
        Assert.Equal(HttpStatusCode.OK, administrator.StatusCode);
        Assert.Equal(HttpStatusCode.OK, moderator.StatusCode);
        Assert.Equal(HttpStatusCode.OK, realmRoles.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, wrongCase.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, untrustedJwt.StatusCode);
        Assert.Contains(spoofed, fixture.Tokens);
    }

    [Fact]
    public async Task AttachmentRoleDenialProvidesTraceableSafeDiagnostics()
    {
        using var response = await fixture.Send("/attachment", "lowercase-role");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var diagnosticId = Assert.Single(response.Headers.GetValues("X-Pika-Auth-Diagnostic-Id"));
        Assert.Contains(fixture.Logs, message =>
            message.Contains(diagnosticId) && message.Contains("Attachment role policy denied")
            && message.Contains("required role mapped ignoring case: True"));
        Assert.DoesNotContain(fixture.Logs, message => message.Contains("lowercase-role"));
    }

    [Fact]
    public async Task CookieOverridesBearerAndCredentialIsPreservedExactly()
    {
        using var cookieRequest = new HttpRequestMessage(HttpMethod.Get, "/protected");
        cookieRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "inactive");
        cookieRequest.Headers.Add("Cookie", ".AspNet.Identity=cookie-token");
        using var cookieResponse = await fixture.Client.SendAsync(cookieRequest);
        Assert.Equal(HttpStatusCode.OK, cookieResponse.StatusCode);
        Assert.Equal("cookie-token", await cookieResponse.Content.ReadAsStringAsync());
        Assert.Contains("cookie-token", fixture.Tokens);

        using var bearerResponse = await fixture.Send("/protected", "exact-bearer-token");
        Assert.Equal(HttpStatusCode.OK, bearerResponse.StatusCode);
        Assert.Equal("exact-bearer-token", await bearerResponse.Content.ReadAsStringAsync());
        Assert.DoesNotContain(fixture.Logs, message =>
            message.Contains("exact-bearer-token") || message.Contains("cookie-token")
            || message.Contains(Fixture.ClientSecret));

        using var duplicate = new HttpRequestMessage(HttpMethod.Get, "/protected");
        var beforeDuplicate = fixture.Requests.Count;
        duplicate.Headers.TryAddWithoutValidation("Cookie", ".AspNet.Identity=active; .AspNet.Identity=inactive");
        using var duplicateResponse = await fixture.Client.SendAsync(duplicate);
        Assert.Equal(HttpStatusCode.Unauthorized, duplicateResponse.StatusCode);
        Assert.Equal(beforeDuplicate, fixture.Requests.Count);
    }

    [Theory]
    [InlineData("inactive")]
    [InlineData("")]
    public async Task InvalidOrEmptyCookieNeverFallsBackToBearer(string cookie)
    {
        var before = fixture.Tokens.Count;
        using var request = new HttpRequestMessage(HttpMethod.Get, "/protected");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "fallback-valid");
        request.Headers.TryAddWithoutValidation("Cookie", $".AspNet.Identity={cookie}");
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var introspected = fixture.Tokens.Skip(before).ToArray();
        Assert.DoesNotContain("fallback-valid", introspected);
        if (cookie == "inactive")
            Assert.Equal(new[] { "inactive" }, introspected);
        else
            Assert.Empty(introspected);
    }

    [Theory]
    [InlineData("Authentication:Audience", null)]
    [InlineData("ClientSecret", "")]
    [InlineData("Authority", "http://127.0.0.1")]
    [InlineData("Authority", "not-an-absolute-uri")]
    [InlineData("Authority", null)]
    public async Task UnconfiguredIdentityRejectsSuppliedCredentialWithoutContactingProvider(string key, string? value)
    {
        var before = fixture.Requests.Count;
        await using var api = await fixture.CreateApiAsync(key, value);
        using var client = Fixture.CreateClient(api);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/protected");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "configured-credential");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(before, fixture.Requests.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic YWN0aXZl")]
    [InlineData("Bearer")]
    [InlineData("Bearer two tokens")]
    public async Task RequiresOneWellFormedBearerCredential(string? header)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/protected");
        if (header is not null)
            request.Headers.TryAddWithoutValidation("Authorization", header);
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RejectsMultipleAuthorizationHeadersWithoutIntrospection()
    {
        var before = fixture.Requests.Count;
        using var request = new HttpRequestMessage(HttpMethod.Get, "/protected");
        request.Headers.TryAddWithoutValidation("Authorization", new[] { "Bearer active", "Bearer inactive" });
        using var response = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(before, fixture.Requests.Count);
    }

    [Fact]
    public async Task EachRequestIntrospectsAgainAndObservesRevocation()
    {
        using var first = await fixture.Send("/protected", "revoke-after-first");
        using var second = await fixture.Send("/protected", "revoke-after-first");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);
        Assert.Equal(2, fixture.Tokens.Count(token => token == "revoke-after-first"));
    }

    [Theory]
    [InlineData("invalid-client")]
    [InlineData("server-error")]
    [InlineData("malformed-response")]
    public async Task ProviderFailuresAreUnavailableNotInvalidCredentials(string token)
    {
        using var response = await fixture.Send("/protected", token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(token, fixture.Tokens);
        var diagnosticId = Assert.Single(response.Headers.GetValues("X-Pika-Auth-Diagnostic-Id"));
        Assert.Contains(fixture.Logs, message => message.Contains(diagnosticId));
        Assert.DoesNotContain(fixture.Logs, message => message.Contains(token));
        Assert.DoesNotContain(fixture.Logs, message => message.Contains(Fixture.ClientSecret));
        Assert.DoesNotContain(fixture.Logs, message => message.Contains("private-provider-description"));
    }

    [Theory]
    [InlineData("transport-failure")]
    [InlineData("provider-timeout")]
    public async Task TransportFailureAndTimeoutAreUnavailable(string token)
    {
        using var response = await fixture.Send("/protected", token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(token, fixture.Tokens);
        Assert.DoesNotContain(fixture.Logs, message => message.Contains(token) || message.Contains(Fixture.ClientSecret));
    }

    [Fact]
    public async Task OpenIddictTraceLoggingDoesNotLeakIntrospectionData()
    {
        const string validToken = "trace-sensitive-access-token";
        const string failedToken = "trace-failed-access-token";
        const string providerDescription = "trace-private-provider-description";
        const string role = "trace-sensitive-role";
        await using var api = await fixture.CreateApiAsync(enableOpenIddictTrace: true);
        using var client = Fixture.CreateClient(api);
        var logger = api.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("OpenIddict.Validation.OpenIddictValidationDispatcher");
        Assert.True(logger.IsEnabled(LogLevel.Trace));
        var before = fixture.LogEntries.Count;

        using var validRequest = new HttpRequestMessage(HttpMethod.Get, "/protected");
        validRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", validToken);
        using var validResponse = await client.SendAsync(validRequest);
        Assert.Equal(HttpStatusCode.OK, validResponse.StatusCode);

        using var failedRequest = new HttpRequestMessage(HttpMethod.Get, "/protected");
        failedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", failedToken);
        using var failedResponse = await client.SendAsync(failedRequest);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedResponse.StatusCode);
        Assert.Contains(validToken, fixture.Tokens);
        Assert.Contains(failedToken, fixture.Tokens);

        var entries = fixture.LogEntries.Skip(before).ToArray();
        Assert.Contains(entries, entry => entry.Category.StartsWith("OpenIddict", StringComparison.Ordinal));
        var sensitiveValues = new[] { validToken, failedToken, providerDescription, role, Fixture.ClientSecret };
        Assert.False(entries.Any(entry => sensitiveValues.Any(value => entry.Message.Contains(value, StringComparison.Ordinal))),
            "Captured logs exposed sensitive introspection data.");
    }

    [Fact]
    public async Task AnonymousAndCorsPreflightDoNotContactIdentityProvider()
    {
        var before = fixture.Requests.Count;
        using var anonymous = await fixture.Send("/refresh", "inactive");
        Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Options, "/protected");
        request.Headers.Add("Origin", "http://note.cloud.localhost:8080");
        request.Headers.Add("Access-Control-Request-Method", "GET");
        request.Headers.Add("Access-Control-Request-Headers", "authorization");
        using var preflight = await fixture.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
        Assert.Equal("http://note.cloud.localhost:8080",
            Assert.Single(preflight.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal(before, fixture.Requests.Count);
    }

    [Fact]
    public async Task AllowAnonymousOverridesAuthorizationWithoutIntrospection()
    {
        var before = fixture.Requests.Count;
        using var response = await fixture.Send("/anonymous-override", "inactive");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var unexpectedRequests = fixture.Requests.Skip(before).ToArray();
        Assert.True(unexpectedRequests.Length == 0,
            $"Anonymous endpoint contacted identity provider: {string.Join(", ", unexpectedRequests)}");
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("not-a-jwt")]
    public async Task AnonymousRefreshIgnoresExpiredOrMalformedCookie(string cookie)
    {
        var before = fixture.Requests.Count;
        foreach (var path in new[] { "/refresh", "/anonymous-override" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Cookie", $".AspNet.Identity={cookie}");
            using var response = await fixture.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.Equal(before, fixture.Requests.Count);
    }

    private static string JwtWithAdministratorRole()
    {
        static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{Encode("{\"alg\":\"none\"}")}.{Encode("{\"realm_access\":{\"roles\":[\"Administrator\"]}}")}.signature";
    }

    public sealed class Fixture : IAsyncLifetime
    {
        public const string ClientSecret = "test-introspection-secret";
        public string ServiceToken { get; } = new JwtSecurityTokenHandler().WriteToken(
            new JwtSecurityToken(expires: DateTime.UtcNow.AddMinutes(5)));
        private readonly X509Certificate2 _certificate = CreateCertificate();
        private readonly string _pdfDirectory = Directory.CreateTempSubdirectory("pika-auth-pdf-").FullName;
        private WebApplication _identity = null!;
        private WebApplication _api = null!;
        private string _issuer = null!;
        private int _revocationRequests;
        public ConcurrentQueue<string> Tokens { get; } = new();
        public ConcurrentQueue<string> ForwardedTokens { get; } = new();
        public ConcurrentQueue<string> Requests { get; } = new();
        public ConcurrentQueue<string> Logs { get; } = new();
        public ConcurrentQueue<(string Category, LogLevel Level, string Message)> LogEntries { get; } = new();
        public HttpClient Client { get; private set; } = null!;
        public IServiceProvider ApiServices => _api.Services;

        public async Task InitializeAsync()
        {
            var identityBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Production
            });
            identityBuilder.Logging.ClearProviders();
            identityBuilder.WebHost.ConfigureKestrel(options =>
                options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(_certificate)));
            _identity = identityBuilder.Build();
            _identity.Use(async (context, next) =>
            {
                Requests.Enqueue(context.Request.Path);
                await next(context);
            });
            _identity.MapGet("/.well-known/openid-configuration", () => Results.Json(new
            {
                issuer = _issuer,
                introspection_endpoint = _issuer + "introspect",
                introspection_endpoint_auth_methods_supported = new[] { "client_secret_post" },
                token_endpoint = _issuer + "token",
                token_endpoint_auth_methods_supported = new[] { "client_secret_post" },
                grant_types_supported = new[] { "client_credentials" },
                jwks_uri = _issuer + "keys"
            }));
            _identity.MapGet("/keys", () =>
            {
                using var rsa = _certificate.GetRSAPublicKey()!;
                var parameters = rsa.ExportParameters(false);
                static string Encode(byte[] bytes) => Convert.ToBase64String(bytes)
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                return Results.Json(new
                {
                    keys = new[] { new
                {
                    kty = "RSA", use = "sig", alg = "RS256", kid = "test-key",
                    n = Encode(parameters.Modulus!), e = Encode(parameters.Exponent!)
                } }
                });
            });
            _identity.MapPost("/introspect", (Func<HttpContext, Task<IResult>>)Introspect);
            _identity.MapPost("/token", async (HttpContext context) =>
            {
                var form = await context.Request.ReadFormAsync();
                if (form["client_id"] != "test-client" || form["client_secret"] != ClientSecret
                    || form["grant_type"] != "client_credentials")
                    return Results.Json(new { error = "invalid_client", error_description = "private-token-endpoint-description" }, statusCode: 401);
                return Results.Json(new { access_token = ServiceToken, token_type = "Bearer", expires_in = 300 });
            });
            await _identity.StartAsync();
            _issuer = Address(_identity) + "/";

            _api = await CreateApiAsync();
            Client = CreateClient(_api);
        }

        public async Task<WebApplication> CreateApiAsync(
            string? overrideKey = null, string? overrideValue = null, bool enableOpenIddictTrace = false,
            Dictionary<string, string?>? additionalSettings = null,
            Action<IServiceCollection>? configureServices = null, bool development = false)
        {
            var apiBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = development ? Environments.Development : Environments.Production
            });
            apiBuilder.Logging.ClearProviders();
            apiBuilder.Logging.AddProvider(new CaptureLogs(Logs, LogEntries));
            apiBuilder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var settings = new Dictionary<string, string?>
            {
                ["Authority"] = _issuer,
                ["ClientId"] = "test-client",
                ["ClientSecret"] = ClientSecret,
                ["Authentication:Audience"] = "test-api",
                ["PdfExport:Directory"] = Path.Combine(_pdfDirectory, Guid.NewGuid().ToString("N"))
            };
            if (overrideKey is not null) settings[overrideKey] = overrideValue;
            if (additionalSettings is not null)
                foreach (var (key, value) in additionalSettings)
                    settings[key] = value;
            apiBuilder.Configuration.AddInMemoryCollection(settings);
            new Startup(apiBuilder.Configuration).ConfigureServices(apiBuilder.Services);
            apiBuilder.Services.AddControllers().AddApplicationPart(typeof(NotesController).Assembly);
            apiBuilder.Services.AddSingleton<INotes>(new CapturingNotes(ForwardedTokens));
            apiBuilder.Services.AddSingleton(DispatchProxy.Create<IBuckets, NotesProxy>());
            configureServices?.Invoke(apiBuilder.Services);
            if (enableOpenIddictTrace)
                apiBuilder.Logging.AddFilter("OpenIddict", LogLevel.Trace);
            apiBuilder.Services.Configure<OpenIddictValidationSystemNetHttpOptions>(options =>
                options.HttpClientHandlerActions.Add(handler =>
                    handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                        certificate is not null && certificate.RawData.AsSpan().SequenceEqual(_certificate.RawData)));
            apiBuilder.Services.Configure<OpenIddictClientSystemNetHttpOptions>(options =>
                options.HttpClientHandlerActions.Add((_, handler) =>
                    handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                        certificate is not null && certificate.RawData.AsSpan().SequenceEqual(_certificate.RawData)));
            var api = apiBuilder.Build();
            if (development) api.UseDeveloperExceptionPage();
            api.UseRouting();
            api.UseCors("Base");
            api.UseMiddleware<NoteAskErrors>();
            api.UseOiddictAuthenticationCookieSupport();
            api.UseAuthentication();
            api.UseMiddleware<ValidatedUserAuthenticationMiddleware>();
            api.UseAuthorization();
            api.MapGet("/protected", (HttpContext context) => ValidatedUserCredential.Get(context)!).RequireAuthorization();
            api.MapGet("/role", () => "ok").RequireAuthorization("AdministratorOrModerator");
            api.MapGet("/attachment", () => "ok")
                .WithMetadata(new ControllerActionDescriptor { ControllerTypeInfo = typeof(AttachmentController).GetTypeInfo() })
                .RequireAuthorization("AdministratorOrModerator");
            api.MapGet("/refresh", () => "ok").AllowAnonymous();
            api.MapGet("/anonymous-override", () => "ok").RequireAuthorization().AllowAnonymous();
            api.MapControllers();
            await api.StartAsync();
            return api;
        }

        public static HttpClient CreateClient(WebApplication api) =>
            new(new HttpClientHandler { UseCookies = false })
            {
                BaseAddress = new Uri(Address(api)),
                Timeout = TimeSpan.FromSeconds(20)
            };

        public Task<HttpResponseMessage> Send(string path, string token)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return SendAndDispose(request);
        }

        private async Task<HttpResponseMessage> SendAndDispose(HttpRequestMessage request)
        {
            using (request)
                return await Client.SendAsync(request);
        }

        private async Task<IResult> Introspect(HttpContext context)
        {
            var form = await context.Request.ReadFormAsync();
            if (form["client_id"] != "test-client" || form["client_secret"] != ClientSecret)
                return Results.Json(new { error = "invalid_client" }, statusCode: 401);
            var token = form["token"].ToString();
            Tokens.Enqueue(token);
            if (token == "transport-failure")
            {
                context.Abort();
                return Results.Empty;
            }
            if (token == "provider-timeout")
            {
                await Task.Delay(TimeSpan.FromSeconds(15), context.RequestAborted);
                return Results.Json(new { active = false });
            }
            if (token == "invalid-client")
                return Results.Json(new { error = "invalid_client", error_description = "private-provider-description" }, statusCode: 401);
            if (token == "trace-failed-access-token")
                return Results.Json(new { error = "invalid_client", error_description = "trace-private-provider-description" }, statusCode: 401);
            if (token == "server-error")
                return Results.Json(new { error = "server_error", error_description = "private-provider-description" }, statusCode: 500);
            if (token == "malformed-response")
                return Results.Text("{not-json", "application/json");
            if (token == "inactive" || token == "revoke-after-first" && Interlocked.Increment(ref _revocationRequests) > 1)
                return Results.Json(new { active = false });

            var response = new Dictionary<string, object>
            {
                ["active"] = true,
                ["sub"] = token == "other-administrator" ? "other-user" : "test-user",
                ["iss"] = token == "wrong-issuer" ? "https://wrong.example/" : _issuer,
                ["aud"] = token == "wrong-audience" ? "other-api" : "test-api",
                ["exp"] = DateTimeOffset.UtcNow.AddMinutes(token == "expired" ? -5 : 5).ToUnixTimeSeconds()
            };
            if (token == "missing-issuer") response.Remove("iss");
            if (token == "missing-audience") response.Remove("aud");
            if (token == "missing-expiry") response.Remove("exp");
            if (token == "audience-array") response["aud"] = new[] { "other-api", "test-api" };
            if (token.StartsWith("type-", StringComparison.Ordinal))
                response["typ"] = token switch
                {
                    "type-refresh" => "Refresh",
                    "type-offline" => "Offline",
                    "type-refresh-mixed-case" => "rEfReSh",
                    "type-bearer" => "Bearer",
                    _ => "other"
                };
            if (token is "administrator" or "other-administrator" or "moderator" or "lowercase-role")
                response["realm_access"] = new
                {
                    roles = new[] { token switch
                {
                    "administrator" or "other-administrator" => "Administrator",
                    "moderator" => "Moderator",
                    _ => "administrator"
                } }
                };
            if (token == "realm-roles") response["realm_roles"] = new[] { "Administrator" };
            if (token == "trace-sensitive-access-token")
                response["realm_access"] = new { roles = new[] { "trace-sensitive-role" } };
            return Results.Json(response);
        }

        private static string Address(WebApplication app) =>
            app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');

        private static X509Certificate2 CreateCertificate()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        }

        private sealed class CapturingNotes(ConcurrentQueue<string> forwardedTokens) : FailingNotes(503)
        {
            public override Task<NoteDTO?> GetNoteByIdAsUser(string token, string id)
            {
                forwardedTokens.Enqueue(token);
                return Task.FromResult<NoteDTO?>(null);
            }
        }

        public async Task DisposeAsync()
        {
            Client?.Dispose();
            if (_api is not null) await _api.DisposeAsync();
            if (_identity is not null) await _identity.DisposeAsync();
            _certificate.Dispose();
            Directory.Delete(_pdfDirectory, true);
        }

        private sealed class CaptureLogs(
            ConcurrentQueue<string> logs,
            ConcurrentQueue<(string Category, LogLevel Level, string Message)> entries) : ILoggerProvider
        {
            public ILogger CreateLogger(string categoryName) => new Logger(categoryName, logs, entries);
            public void Dispose() { }

            private sealed class Logger(
                string categoryName,
                ConcurrentQueue<string> logs,
                ConcurrentQueue<(string Category, LogLevel Level, string Message)> entries) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                    Func<TState, Exception?, string> formatter)
                {
                    var message = formatter(state, exception) + (exception is null ? "" : $" {exception}");
                    logs.Enqueue(message);
                    entries.Enqueue((categoryName, logLevel, message));
                }
            }
        }
    }
}
