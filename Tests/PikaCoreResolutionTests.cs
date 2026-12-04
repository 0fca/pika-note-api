using System.Reflection;
using System.Security.Claims;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIddict.Abstractions;
using OpenIddict.Validation;
using Pika.Domain.Storage.Entity;
using PikaCore.Areas.Api.v1.Controllers;
using PikaCore.Areas.Core.Models.File;
using PikaCore.Infrastructure.Adapters;
using PikaCore.Infrastructure.Security;
using PikaCore.Infrastructure.Services.ObjectStorage;
using Xunit;
using static OpenIddict.Validation.OpenIddictValidationEvents;

namespace PikaNoteAPI.Tests;

public class PikaCoreResolutionTests
{
    [Fact]
    public async Task ResolvedProtectedReferencesHaveStableIdentityAndPublicUrls()
    {
        var fixture = new Fixture();
        var first = await fixture.Controller.ResolveReference(fixture.Request("folder/file.txt", true));
        var second = await fixture.Controller.ResolveReference(fixture.Request("folder/file.txt", true));
        var firstPayload = Assert.IsType<OkObjectResult>(first).Value!;
        var secondPayload = Assert.IsType<OkObjectResult>(second).Value!;
        Assert.Equal(Property(firstPayload, "objectId"), Property(secondPayload, "objectId"));
        Assert.StartsWith("https://public.test/prefix/Api/v1/Storage/Status/", Property(firstPayload, "statusUrl"));
        Assert.StartsWith("https://public.test/prefix/Api/v1/Storage/Buffered/", Property(firstPayload, "downloadUrl"));
        Assert.Equal(2, fixture.Initializations);
    }

    [Fact]
    public async Task InvalidUserTokenAndBucketDenialAreDistinct()
    {
        var fixture = new Fixture();
        var request = fixture.Request("folder/file.txt");
        request.UserToken = "invalid";
        Assert.Equal(401, Assert.IsType<UnauthorizedObjectResult>(await fixture.Controller.ResolveReference(request)).StatusCode);
        Assert.Contains(fixture.Logs, message => message.Contains("validation rejected the token"));
        request.UserToken = "valid";
        fixture.BucketAllowed = false;
        Assert.Equal(403, Assert.IsType<ObjectResult>(await fixture.Controller.ResolveReference(request)).StatusCode);
    }

    [Fact]
    public async Task MissingIdentityKeyFailsClosed()
    {
        var fixture = new Fixture(includeKey: false);
        var result = Assert.IsType<ObjectResult>(await fixture.Controller.ResolveReference(fixture.Request("folder/file.txt")));
        Assert.Equal(503, result.StatusCode);
    }

    [Fact]
    public async Task TokenWithWrongAudienceIsRejected()
    {
        var fixture = new Fixture();
        fixture.Configuration["AttachmentStorage:UserTokenAudience"] = "another-audience";
        Assert.Equal(401, Assert.IsType<UnauthorizedObjectResult>(
            await fixture.Controller.ResolveReference(fixture.Request("folder/file.txt"))).StatusCode);
        Assert.Contains(fixture.Logs, message => message.Contains("does not match the configured audience"));
    }

    [Fact]
    public async Task MissingAudienceOnValidatedPrincipalIsDistinguishedFromMismatch()
    {
        var fixture = new Fixture();
        fixture.Principal.SetAudiences([]);
        Assert.Equal(401, Assert.IsType<UnauthorizedObjectResult>(
            await fixture.Controller.ResolveReference(fixture.Request("folder/file.txt"))).StatusCode);
        Assert.Contains(fixture.Logs, message => message.Contains("no audience in the validated principal"));
    }

    [Fact]
    public async Task MissingAudienceIsLoggedAndFailsClosed()
    {
        var fixture = new Fixture();
        fixture.Configuration["AttachmentStorage:UserTokenAudience"] = null;
        var request = fixture.Request("folder/file.txt");
        request.UserToken = "private-user-token";
        var result = Assert.IsType<ObjectResult>(await fixture.Controller.ResolveReference(request));
        Assert.Equal(503, result.StatusCode);
        Assert.Equal("identity_unavailable", Property(result.Value!, "code"));
        Assert.Contains(fixture.Logs, message => message.Contains("Reason=user_token_audience_missing")
            && message.Contains("TraceId="));
        Assert.DoesNotContain(fixture.Logs, message => message.Contains(request.UserToken));
    }

    [Fact]
    public async Task IdentityProviderErrorIsLoggedWithoutTokenOrProviderDescription()
    {
        var fixture = new Fixture();
        var request = fixture.Request("folder/file.txt");
        request.UserToken = "unique-provider-failure-token";
        var result = Assert.IsType<ObjectResult>(await fixture.Controller.ResolveReference(request));
        Assert.Equal(503, result.StatusCode);
        Assert.Equal("identity_unavailable", Property(result.Value!, "code"));
        Assert.Contains(fixture.Logs, message => message.Contains("Stage=user_introspection")
            && message.Contains("Reason=server_error") && message.Contains("TraceId="));
        Assert.DoesNotContain(fixture.Logs, message => message.Contains("private-provider-description"));
        Assert.DoesNotContain(fixture.Logs, message => message.Contains(request.UserToken));
    }

    [Fact]
    public void ResolutionRequiresAuthenticatedServiceRole()
    {
        var attributes = typeof(AttachmentStorageController).GetMethod(nameof(AttachmentStorageController.ResolveReference))!
            .GetCustomAttributes<AuthorizeAttribute>().ToList();
        Assert.Contains(attributes, attribute => attribute.Roles == "ServiceRole");
        Assert.Contains(attributes, attribute => attribute.Roles == null && attribute.Policy == null);
    }

    private static string Property(object value, string name) =>
        (string)value.GetType().GetProperty(name)!.GetValue(value)!;

    private sealed class Fixture
    {
        private readonly Guid _bucketId = Guid.NewGuid();
        private readonly IdDataProtection _protection = new(new EphemeralDataProtectionProvider(), new UniqueCode());
        public AttachmentStorageController Controller { get; }
        public IConfiguration Configuration { get; }
        public ClaimsPrincipal Principal { get; }
        public List<string> Logs { get; } = [];
        public bool BucketAllowed { get; set; } = true;
        public int Initializations { get; private set; }

        public Fixture(bool includeKey = true)
        {
            Principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("realm_access", "{\"roles\":[\"bucket_role\"]}")], "test"));
            Principal.SetAudiences("user-audience");
            var services = new ServiceCollection()
                .AddSingleton<IOpenIddictValidationFactory, FakeValidationFactory>()
                .AddSingleton<IOpenIddictValidationDispatcher>(new FakeValidationDispatcher(Principal))
                .BuildServiceProvider();
            var validation = new OpenIddictValidationService(services);

            var mediator = DispatchProxy.Create<IMediator, NotesProxy>();
            ((NotesProxy)(object)mediator).Handler = (_, _) =>
                Task.FromResult(new Bucket("bucket", ["bucket_role"], "instance"));
            var storage = DispatchProxy.Create<IStorage, NotesProxy>();
            ((NotesProxy)(object)storage).Handler = (method, args) => method.Name switch
            {
                nameof(IStorage.UserHasBucketAccess) => Task.FromResult(BucketAllowed && ((ClaimsPrincipal)args![1]!).IsInRole("bucket_role")),
                nameof(IStorage.StatObject) => Task.FromResult(true),
                nameof(IStorage.ObjectInformation) => Task.FromResult<ObjectInfo?>(new ObjectInfo
                {
                    Name = "file.txt", MimeType = "text/plain", Size = 10, LastModified = DateTime.UtcNow
                }),
                _ => throw new NotSupportedException()
            };
            var buffer = DispatchProxy.Create<IDownloadBufferService, NotesProxy>();
            ((NotesProxy)(object)buffer).Handler = (method, _) => method.Name switch
            {
                nameof(IDownloadBufferService.CreateBucketObjectCacheKey) => "cache",
                nameof(IDownloadBufferService.QueueDownload) => Queue(),
                _ => throw new NotSupportedException()
            };
            var settings = new Dictionary<string, string?>
            {
                ["AttachmentStorage:IdentityKey"] = includeKey ? Convert.ToBase64String(new byte[32]) : null,
                ["AttachmentStorage:IdentityKeyVersion"] = "1",
                ["AttachmentStorage:UserTokenAudience"] = "user-audience",
                ["AttachmentStorage:PublicApiBaseUrl"] = "https://public.test/prefix"
            };
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            Controller = new AttachmentStorageController(mediator, _protection, storage, new MimeTypeMapper(),
                buffer, validation, Configuration, new CapturingLogger(Logs))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
        }

        public AttachmentStorageController.ResolveReferenceRequest Request(string path, bool download = false) => new()
        {
            BucketId = _bucketId.ToString(), CategoryId = "category",
            ObjectPath = _protection.Encode(path), UserToken = "valid", InitializeDownload = download
        };

        private Task<BufferedDownloadState> Queue()
        {
            Initializations++;
            return Task.FromResult(new BufferedDownloadState { Status = BufferedDownloadState.Pending });
        }
    }

    private sealed class FakeValidationFactory : IOpenIddictValidationFactory
    {
        public ValueTask<OpenIddictValidationTransaction> CreateTransactionAsync() =>
            new(new OpenIddictValidationTransaction
            {
                Logger = NullLogger.Instance,
                Options = new OpenIddictValidationOptions()
            });
    }

    private sealed class FakeValidationDispatcher(ClaimsPrincipal principal) : IOpenIddictValidationDispatcher
    {
        public ValueTask DispatchAsync<TContext>(TContext context) where TContext : BaseContext
        {
            var authentication = Assert.IsType<ProcessAuthenticationContext>(context);
            if (authentication.AccessToken == "invalid")
                authentication.Reject(error: "invalid_token");
            else if (authentication.AccessToken == "unique-provider-failure-token")
                authentication.Reject(error: "server_error", description: "private-provider-description");
            else
                authentication.AccessTokenPrincipal = principal.Clone();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapturingLogger(List<string> messages) : ILogger<AttachmentStorageController>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => messages.Add(formatter(state, exception));
    }
}
