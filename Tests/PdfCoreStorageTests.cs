using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Net;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenIddict.Abstractions;
using OpenIddict.Validation;
using Pika.Domain.Storage.Entity;
using Pika.Domain.Storage.Entity.View;
using PikaCore.Areas.Api.v1.Controllers;
using PikaCore.Areas.Api.v1.Models.DTO;
using PikaCore.Areas.Api.v1.Services;
using PikaCore.Areas.Core.Models.File;
using PikaCore.Areas.Core.Queries;
using PikaCore.Infrastructure.Adapters;
using PikaCore.Infrastructure.Security;
using PikaCore.Infrastructure.Services.ObjectStorage;
using Xunit;
using static OpenIddict.Validation.OpenIddictValidationEvents;

namespace PikaNoteAPI.Tests;

public sealed class PdfCoreStorageTests
{
    [Fact]
    public async Task ServiceAndInteractiveRoleBoundariesAreBothRequired()
    {
        using var fixture = new Fixture();
        fixture.Controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
        Assert.Equal(401, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.Controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([], "service"));
        Assert.Equal(403, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.Restart();
        fixture.SetRoles("Reader");
        Assert.Equal(403, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(0, fixture.Uploads);
        var attributes = typeof(NotePdfStorageController).GetMethod(nameof(NotePdfStorageController.Store))!
            .GetCustomAttributes<AuthorizeAttribute>().ToList();
        Assert.Contains(attributes, attribute => attribute.Roles == "ServiceRole");
        Assert.Contains(attributes, attribute => attribute.Roles == null);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("audience")]
    [InlineData("issuer")]
    [InlineData("expired")]
    [InlineData("missing-expiry")]
    [InlineData("missing-subject")]
    [InlineData("malformed-roles")]
    public async Task InvalidInteractiveIdentityFailsClosed(string problem)
    {
        using var fixture = new Fixture();
        switch (problem)
        {
            case "invalid": fixture.Request.UserToken = "invalid"; break;
            case "audience": fixture.Principal.SetAudiences("other"); break;
            case "issuer": fixture.Principal.SetClaim("iss", "https://other.test"); break;
            case "expired": fixture.Principal.SetExpirationDate(DateTimeOffset.UtcNow.AddMinutes(-1)); break;
            case "missing-expiry": fixture.Principal.SetExpirationDate(null); break;
            case "missing-subject": fixture.Principal.SetClaim("sub", (string?)null); break;
            case "malformed-roles": fixture.Principal.SetClaim("realm_access", "{"); break;
        }
        Assert.Equal(401, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(0, fixture.Uploads);
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("audience")]
    [InlineData("issuer")]
    public async Task MissingOrUnavailableIdentityDoesNotUpload(string problem)
    {
        using var fixture = new Fixture();
        if (problem == "provider")
            fixture.Request.UserToken = "unavailable";
        else
            fixture.Configuration[problem == "audience" ? "AttachmentStorage:UserTokenAudience" : "Keycloak:Authority"] = null;
        var result = Assert.IsAssignableFrom<ObjectResult>(await fixture.Controller.Store(fixture.Request));
        Assert.Equal(503, result.StatusCode);
        Assert.Equal("identity_unavailable", Property<string>(result.Value!, "code"));
        Assert.Equal(0, fixture.Uploads);
    }

    [Fact]
    public async Task ValidatedClaimIssuerAuthorizesPdfWithoutProtocolIssuerClaim()
    {
        using var fixture = new Fixture();
        fixture.Principal.SetClaim("iss", (string?)null);
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(1, fixture.Uploads);
        Assert.All(Directory.GetFiles(fixture.DirectoryPath, "*.json"), file =>
            Assert.Contains("https://identity.test/realm", File.ReadAllText(file)));
    }

    [Theory]
    [InlineData("https://other.test/realm")]
    [InlineData(ClaimsIdentity.DefaultIssuer)]
    public async Task UntrustedSubjectIssuerCannotAuthorizeOrUpload(string issuer)
    {
        using var fixture = new Fixture();
        fixture.Principal.SetClaim("sub", "user", issuer);
        Assert.Equal(401, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(0, fixture.Uploads);
    }

    [Fact]
    public async Task BucketAccessIsRequiredEvenForCompletedReceipts()
    {
        using var fixture = new Fixture();
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.BucketAllowed = false;
        fixture.Request.Content = null;
        Assert.Equal(403, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.BucketAllowed = true;
        fixture.SetRoles("Reader");
        Assert.Equal(403, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(1, fixture.Uploads);
    }

    [Theory]
    [InlineData("[\"Administrator\"]")]
    [InlineData("\"Moderator\"")]
    [InlineData("Moderator")]
    public async Task ValidatedRealmRoleFormatsUseTheInteractiveRoleMapping(string roles)
    {
        using var fixture = new Fixture();
        fixture.Principal.SetClaim("realm_access", (string?)null);
        fixture.Principal.SetClaim("realm_roles", roles);
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
    }

    [Fact]
    public async Task PublicReceiptDirectoryIsRejected()
    {
        using var fixture = new Fixture();
        fixture.Configuration["PdfStorage:ReceiptDirectory"] = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "receipts");
        Assert.Equal(503, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(0, fixture.Uploads);
    }

    [Theory]
    [InlineData("signature", 400)]
    [InlineData("hash", 400)]
    [InlineData("size", 413)]
    [InlineData("path", 400)]
    [InlineData("mime", 415)]
    [InlineData("missing", 404)]
    public async Task InvalidPdfOrDisplayNameCannotWrite(string problem, int expected)
    {
        using var fixture = new Fixture();
        switch (problem)
        {
            case "signature":
                fixture.Request.Content = Encoding.ASCII.GetBytes("not a PDF");
                fixture.Request.ContentSha256 = Convert.ToHexString(SHA256.HashData(fixture.Request.Content));
                break;
            case "hash": fixture.Request.ContentSha256 = new string('0', 64); break;
            case "size": fixture.Request.Content = new byte[PdfUploadValidation.MaximumPdfBytes + 1]; break;
            case "path": fixture.Request.FileName = "../export.pdf"; break;
            case "mime": fixture.PdfAllowed = false; break;
            case "missing": fixture.Request.Content = null; break;
        }
        Assert.Equal(expected, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(0, fixture.Uploads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamUploadIsDurableIdempotentAndIndexingCanBePending(bool encrypted)
    {
        using var fixture = new Fixture(encrypted);
        var first = Assert.IsType<OkObjectResult>(await fixture.Controller.Store(fixture.Request)).Value!;
        Assert.True(Property<bool>(first, "stored"));
        Assert.Null(Property<string?>(first, "categoryId"));
        Assert.Equal("application/pdf", Property<string>(first, "contentType"));
        Assert.Equal(fixture.Request.Content!.LongLength, Property<long>(first, "size"));
        Assert.Equal("Report.pdf", Property<string>(first, "displayName"));
        var path = fixture.Protection.Decode(Property<string>(first, "objectPath"));
        Assert.Equal($"notes/exports/{fixture.Request.NoteId}/{fixture.Request.ExportId}.pdf", path);
        Assert.Equal(path, fixture.UploadedPath);
        fixture.Request.Content = null;
        fixture.Indexed = true;
        fixture.Restart();
        var second = Assert.IsType<OkObjectResult>(await fixture.Controller.Store(fixture.Request)).Value!;
        Assert.Equal(fixture.CategoryId.ToString("D"), Property<string>(second, "categoryId"));
        Assert.Equal(path, fixture.Protection.Decode(Property<string>(second, "objectPath")));
        Assert.Equal(1, fixture.Uploads);
        fixture.Storage.Verify(storage => storage.CreateObject(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>()),
            Times.Never);
        Assert.All(Directory.GetFiles(fixture.DirectoryPath, "*.json"), file =>
            Assert.DoesNotContain(fixture.Request.UserToken, File.ReadAllText(file)));
    }

    [Theory]
    [InlineData("user")]
    [InlineData("bucket")]
    [InlineData("note")]
    [InlineData("content")]
    public async Task ExportIdsAreBoundToOwnerBucketNoteAndContent(string changed)
    {
        using var fixture = new Fixture();
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.Request.Content = null;
        switch (changed)
        {
            case "user": fixture.Principal.SetClaim("sub", "other-user", "https://identity.test/realm"); break;
            case "bucket": fixture.Request.BucketId = Guid.NewGuid().ToString("D"); break;
            case "note": fixture.Request.NoteId = Guid.NewGuid().ToString("D"); break;
            case "content": fixture.Request.ContentSha256 = new string('0', 64); break;
        }
        Assert.Equal(changed == "user" ? 404 : 409, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(1, fixture.Uploads);
    }

    [Fact]
    public async Task AmbiguousPutIsReconciledAfterRestartWithoutContentOrAnotherWrite()
    {
        using var fixture = new Fixture();
        fixture.ThrowAfterUpload = true;
        fixture.ObjectVisible = false;
        Assert.Equal(503, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.Request.Content = null;
        fixture.ObjectVisible = true;
        fixture.Restart();
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(1, fixture.Uploads);
    }

    [Fact]
    public async Task StorageExceptionOrUnrelatedExistingObjectNeverBecomesFalseSuccess()
    {
        using var fixture = new Fixture();
        fixture.ThrowBeforeUpload = true;
        Assert.Equal(503, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.Request.Content = null;
        fixture.Restart();
        Assert.Equal(404, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(1, fixture.Uploads);

        using var collision = new Fixture();
        collision.StoredContent = Encoding.ASCII.GetBytes("%PDF-1.7\nunrelated");
        Assert.Equal(409, Status(await collision.Controller.Store(collision.Request)));
        Assert.Equal(0, collision.Uploads);
    }

    [Fact]
    public async Task ConfirmedMissingUploadCanBeRetransmittedWithoutLosingOwnerBinding()
    {
        using var fixture = new Fixture();
        var content = fixture.Request.Content;
        fixture.ThrowBeforeUpload = true;
        Assert.Equal(503, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.Request.Content = null;
        fixture.Restart();
        Assert.Equal(404, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.ThrowBeforeUpload = false;
        fixture.Request.Content = content;
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(2, fixture.Uploads);
        fixture.Request.Content = null;
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(2, fixture.Uploads);
    }

    [Fact]
    public async Task StorageOutageIsNeverReportedAsSafeRetransmissionAbsence()
    {
        using var fixture = new Fixture();
        fixture.ObjectVisible = false;
        Assert.Equal(202, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.Request.Content = null;
        fixture.StrictHeadUnavailable = true;
        Assert.Equal(503, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(1, fixture.Uploads);
    }

<<<<<<< HEAD
    [Fact]
    public async Task LostUploadResponseStillSucceedsWhenRemoteContentIsVerified()
    {
        using var fixture = new Fixture();
        fixture.ThrowAfterUpload = true;
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.Request.Content = null;
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(1, fixture.Uploads);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(6 * 1024 * 1024)]
    public async Task PdfUploadsUseExistingStorageFacadeAtEveryPdfSize(int size)
    {
        using var fixture = new Fixture();
        fixture.Request.Content = new byte[size];
        "%PDF-"u8.CopyTo(fixture.Request.Content);
        fixture.Request.ContentSha256 = Convert.ToHexString(SHA256.HashData(fixture.Request.Content));
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(fixture.Request.Content, fixture.StoredContent);
        fixture.Storage.Verify(storage => storage.CreateObjectFromStream(
            "bucket", It.IsAny<string>(), It.IsAny<Stream>()), Times.Once);
        fixture.Request.Content = null;
        Assert.Equal(200, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(1, fixture.Uploads);
    }

    [Theory]
    [InlineData(false, 32)]
    [InlineData(true, 32)]
    [InlineData(false, 6 * 1024 * 1024)]
    [InlineData(true, 6 * 1024 * 1024)]
    public async Task SharedS3StorageUsesExistingServiceWithBucketEncryptionAndPdfMime(bool encrypted, int size)
    {
        const string objectPath = "notes/exports/note/export.pdf";
        var mediator = new Mock<IMediator>();
        mediator.Setup(value => value.Send(It.IsAny<GetBucketByNameQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BucketsView { Name = "bucket", Instance = "instance", Encrypted = encrypted });
        var service = new Mock<IS3Service>(MockBehavior.Strict);
        service.Setup(value => value.EnsureInstanceForBucket("instance")).Returns(Task.CompletedTask);
        byte[]? uploaded = null;
        service.Setup(value => value.PutObject(objectPath, It.IsAny<Stream>(), "bucket", "application/pdf",
                It.IsAny<Minio.DataModel.Encryption.IServerSideEncryption?>()))
            .Returns<string, Stream, string, string, Minio.DataModel.Encryption.IServerSideEncryption?>(
                async (_, stream, _, _, sse) =>
                {
                    Assert.Equal(encrypted, sse != null);
                    using var output = new MemoryStream();
                    await stream.CopyToAsync(output);
                    uploaded = output.ToArray();
                });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["S3:Provider"] = "Garage"
        }).Build();
        var mime = new Mock<IMimeConfigurationService>();
        mime.Setup(value => value.ResolveMimeType(objectPath, "application/octet-stream")).Returns("application/pdf");
        var protection = new EphemeralDataProtectionProvider();
        var storage = new S3Storage(mediator.Object, Mock.Of<AutoMapper.IMapper>(),
            Mock.Of<Microsoft.Extensions.Caching.Distributed.IDistributedCache>(),
            service.Object, configuration, protection, mime.Object);
        var content = new byte[size];
        "%PDF-"u8.CopyTo(content);
        using var input = new MemoryStream(content);
        var receipt = await storage.CreateObjectFromStream("bucket", objectPath, input);
        Assert.Equal("application/pdf", receipt.MimeType);
        Assert.Equal((ulong)uploaded!.Length, receipt.Size);
        if (encrypted)
        {
            Assert.Equal("PCE2", Encoding.ASCII.GetString(uploaded, 0, 4));
            using var ciphertext = new MemoryStream(uploaded);
            await using var plaintext = await new GarageEncryptionStrategy(protection).DecryptAsync(ciphertext);
            using var output = new MemoryStream();
            await plaintext.CopyToAsync(output);
            Assert.Equal(content, output.ToArray());
        }
        else
            Assert.Equal(content, uploaded);
        service.VerifyAll();
=======
    [Theory]
    [InlineData(32)]
    [InlineData(6 * 1024 * 1024)]
    public async Task ConditionalUploadUsesOneSignedPutAtEveryPdfSize(int size)
    {
        var minio = new Mock<Minio.IMinioClient>();
        minio.Setup(client => client.PresignedPutObjectAsync(It.IsAny<Minio.DataModel.Args.PresignedPutObjectArgs>()))
            .ReturnsAsync("https://storage.test/signed?private-signature");
        var calls = 0;
        using var http = new HttpClient(new RequestHandler(async request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("*", Assert.Single(request.Headers.GetValues("If-None-Match")));
            Assert.Equal("application/pdf", request.Content!.Headers.ContentType!.MediaType);
            Assert.Equal(size, request.Content.Headers.ContentLength);
            Assert.Equal(size, (await request.Content.ReadAsByteArrayAsync()).Length);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        using var content = new MemoryStream(new byte[size]);
        await PdfConditionalUpload.Put(minio.Object, http, "bucket", "export.pdf", content, "application/pdf");
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task ConditionalPutCollisionsAreReconciledRatherThanOverwritten(HttpStatusCode status)
    {
        var minio = new Mock<Minio.IMinioClient>();
        minio.Setup(client => client.PresignedPutObjectAsync(It.IsAny<Minio.DataModel.Args.PresignedPutObjectArgs>()))
            .ReturnsAsync("https://storage.test/signed");
        var calls = 0;
        using var http = new HttpClient(new RequestHandler(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(status));
        }));
        using var content = new MemoryStream(new byte[8]);
        await PdfConditionalUpload.Put(minio.Object, http, "bucket", "export.pdf", content, "application/pdf");
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ReconciliationChecksRemotePlaintextDigestBeforeIssuingReceipt()
    {
        using var fixture = new Fixture(encrypted: true);
        fixture.ObjectVisible = false;
        Assert.Equal(202, Status(await fixture.Controller.Store(fixture.Request)));
        fixture.Request.Content = null;
        fixture.StoredContent![10] ^= 1;
        fixture.ObjectVisible = true;
        fixture.Restart();
        Assert.Equal(409, Status(await fixture.Controller.Store(fixture.Request)));
        Assert.Equal(1, fixture.Uploads);
    }

    [Theory]
    [InlineData("<Error><Code>SignatureDoesNotMatch</Code><Message>private-signature</Message></Error>", "SignatureDoesNotMatch")]
    [InlineData("<Error><Code>private-secret</Code></Error>", "unknown")]
    [InlineData("<html>private-secret</html>", "unknown")]
    [InlineData("<!DOCTYPE Error [<!ENTITY x 'private-secret'>]><Error><Code>&x;</Code></Error>", "unknown")]
    public async Task RejectedPutExposesOnlySafeStatusAndAllowlistedStorageCode(string body, string expected)
    {
        var minio = new Mock<Minio.IMinioClient>();
        minio.Setup(client => client.PresignedPutObjectAsync(It.IsAny<Minio.DataModel.Args.PresignedPutObjectArgs>()))
            .ReturnsAsync("https://storage.test/signed?private-signature");
        using var http = new HttpClient(new RequestHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent(body)
        })));
        using var content = new MemoryStream(new byte[8]);
        var error = await Assert.ThrowsAsync<PdfUploadRejectedException>(() =>
            PdfConditionalUpload.Put(minio.Object, http, "bucket", "export.pdf", content, "application/pdf"));
        Assert.Equal(HttpStatusCode.Forbidden, error.Status);
        Assert.Equal(expected, error.StorageCode);
        Assert.DoesNotContain("private", error.ToString());
    }

    [Theory]
    [InlineData(false, 503)]
    [InlineData(true, 200)]
    public async Task RejectedPutIsNotPendingButAnAlreadyCommittedObjectStillReconciles(bool committed, int expected)
    {
        using var fixture = new Fixture();
        fixture.Storage.As<IPdfObjectStorage>()
            .Setup(storage => storage.CreatePdfObjectIfAbsent("bucket", It.IsAny<string>(), It.IsAny<Stream>()))
            .Returns<string, string, Stream>(async (bucket, path, stream) =>
            {
                if (committed)
                    await fixture.Storage.Object.CreateObjectFromStream(bucket, path, stream);
                throw new PdfUploadRejectedException(HttpStatusCode.Forbidden, "AccessDenied");
            });
        Assert.Equal(expected, Status(await fixture.Controller.Store(fixture.Request)));
    }

    [Fact]
    public async Task ConcurrentOperationsShareTheReceiptDirectoryLock()
    {
        using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeUpload = async () => { entered.SetResult(); await release.Task; };
        var first = fixture.Controller.Store(fixture.Request);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = fixture.CreateController().Store(fixture.Request);
        try
        {
            Assert.Equal(202, Status(await second));
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Equal(200, Status(await first));
        Assert.Equal(1, fixture.Uploads);
    }

    private static int Status(IActionResult result) => Assert.IsAssignableFrom<ObjectResult>(result).StatusCode!.Value;
    private static T Property<T>(object value, string name) =>
        (T)value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)!.GetValue(value)!;

    internal sealed class Fixture : IDisposable
    {
        private readonly Mock<IMediator> _mediator = new();
        private readonly Mock<IMimeConfigurationService> _mime = new();
        private readonly Mock<IWebHostEnvironment> _environment = new();
        private readonly ServiceProvider _services;
        private readonly OpenIddictValidationService _validation;
        public readonly Mock<IStorage> Storage = new(MockBehavior.Strict);
        public readonly IdDataProtection Protection = new(new EphemeralDataProtectionProvider(), new UniqueCode());
        public readonly string DirectoryPath = Path.Combine(Directory.GetCurrentDirectory(), ".pdf-core-tests", Guid.NewGuid().ToString("N"));
        public readonly Guid CategoryId = Guid.NewGuid();
        public readonly ClaimsPrincipal Principal = new(new ClaimsIdentity([], "validated"));
        public readonly IConfiguration Configuration;
        public readonly StoreNotePdfRequest Request;
        public NotePdfStorageController Controller { get; private set; }
        public bool BucketAllowed = true;
        public bool PdfAllowed = true;
        public bool Indexed;
        public bool ObjectVisible = true;
        public bool ThrowAfterUpload;
        public bool ThrowBeforeUpload;
        public bool StrictHeadUnavailable;
        public byte[]? StoredContent;
        public int Uploads;
        public string? UploadedPath;
        public Func<Task>? BeforeUpload;

        public Fixture(bool encrypted = false, OpenIddictValidationService? validation = null,
            string issuer = "https://identity.test/realm")
        {
            var content = Encoding.ASCII.GetBytes("%PDF-1.7\n1 0 obj\n<<>>\nendobj\n%%EOF\n");
            Request = new()
            {
                BucketId = Guid.NewGuid().ToString("D"), NoteId = Guid.NewGuid().ToString("D"),
                ExportId = Guid.NewGuid().ToString("D"), UserToken = "valid-private-user-token",
                FileName = "Report.pdf", Content = content,
                ContentSha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant()
            };
            SetRoles("Moderator", "bucket_role");
            Principal.SetClaim("sub", "user", "https://identity.test/realm");
            Principal.SetClaim("iss", "https://identity.test/realm");
            Principal.SetAudiences("user-audience");
            Principal.SetExpirationDate(DateTimeOffset.UtcNow.AddHours(1));
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AttachmentStorage:UserTokenAudience"] = "user-audience",
                ["Keycloak:Authority"] = issuer,
                ["PdfStorage:ReceiptDirectory"] = DirectoryPath
            }).Build();
            _services = new ServiceCollection()
                .AddSingleton<IOpenIddictValidationFactory, ValidationFactory>()
                .AddSingleton<IOpenIddictValidationDispatcher>(new ValidationDispatcher(Principal))
                .BuildServiceProvider();
            _validation = validation ?? new OpenIddictValidationService(_services);
            _environment.SetupGet(environment => environment.ContentRootPath).Returns(Directory.GetCurrentDirectory());
            _mediator.Setup(mediator => mediator.Send(It.IsAny<GetBucketByIdQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Bucket("bucket", ["bucket_role"], "instance", encrypted));
            _mediator.Setup(mediator => mediator.Send(It.IsAny<GetAllObjectsByCategoryQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Indexed && UploadedPath != null ? [new ObjectInfo { Name = UploadedPath }] : []);
            _mime.Setup(mime => mime.IsUploadAllowed("export.pdf", "application/pdf")).Returns(() => PdfAllowed);
            _mime.Setup(mime => mime.ResolveMimeType("export.pdf", "application/octet-stream")).Returns("application/pdf");
            Storage.Setup(storage => storage.UserHasBucketAccess(It.IsAny<Guid>(), It.IsAny<ClaimsPrincipal>()))
                .ReturnsAsync(() => BucketAllowed);
            Storage.Setup(storage => storage.StatObject("bucket", It.IsAny<string>()))
                .ReturnsAsync(() => StoredContent != null && ObjectVisible);
            Storage.Setup(storage => storage.CreateObjectFromStream("bucket", It.IsAny<string>(), It.IsAny<Stream>()))
                .Returns<string, string, Stream>(async (_, path, stream) =>
                {
                    Uploads++;
                    if (BeforeUpload != null)
                        await BeforeUpload();
                    if (ThrowBeforeUpload)
                        throw new IOException("private storage failure");
                    using var output = new MemoryStream();
                    await stream.CopyToAsync(output);
                    StoredContent = output.ToArray();
                    UploadedPath = path;
                    if (ThrowAfterUpload)
                        throw new IOException("ambiguous response");
                    return new ObjectInfo { Name = path, MimeType = "application/pdf", LastModified = DateTime.UtcNow };
                });
            Storage.As<IPdfObjectStorage>().Setup(storage => storage.CreatePdfObjectIfAbsent("bucket", It.IsAny<string>(), It.IsAny<Stream>()))
                .Returns<string, string, Stream>(async (bucket, path, stream) =>
                {
                    if (StoredContent == null)
                        await Storage.Object.CreateObjectFromStream(bucket, path, stream);
                });
            Storage.As<IPdfObjectStorage>().Setup(storage => storage.FindPdfObject("bucket", It.IsAny<string>()))
                .Returns<string, string>((bucket, path) => StrictHeadUnavailable
                    ? Task.FromException<ObjectInfo?>(new IOException("unavailable"))
                    : Storage.Object.ObjectInformation(bucket, path));
            Storage.Setup(storage => storage.ObjectInformation("bucket", It.IsAny<string>()))
                .ReturnsAsync(() => StoredContent == null || !ObjectVisible ? null : new ObjectInfo
                {
                    Name = UploadedPath!, MimeType = "application/pdf", LastModified = DateTime.UtcNow,
                    Size = (ulong)StoredContent.Length + (encrypted ? 100UL : 0UL)
                });
            Storage.Setup(storage => storage.GetObjectAsStream("bucket", It.IsAny<string>(), true, 0))
                .ReturnsAsync(() => Tuple.Create<Stream, string, string>(
                    new MemoryStream(StoredContent!), "export.pdf", "application/pdf"));
            Storage.Setup(storage => storage.GetCategoriesForBucket(It.IsAny<Guid>()))
                .ReturnsAsync(() => Indexed ? [new CategoriesView { Id = CategoryId }] : []);
            Controller = CreateController();
        }

        public void SetRoles(params string[] roles) =>
            Principal.SetClaim("realm_access", System.Text.Json.JsonSerializer.Serialize(new { roles }));
        public void Restart() => Controller = CreateController();
        public NotePdfStorageController CreateController() => new(new NotePdfStorageService(_mediator.Object, Storage.Object,
            new PdfStorageAuthorizationService(_validation, Configuration), _mime.Object,
            new PdfStorageOperations(Storage.Object, _mediator.Object, Configuration, _environment.Object,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PdfStorageOperations>.Instance), Protection))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "ServiceRole")], "service"))
                }
            }
        };
        public void Dispose()
        {
            _services.Dispose();
            if (Directory.Exists(DirectoryPath))
                Directory.Delete(DirectoryPath, recursive: true);
            var parent = Path.GetDirectoryName(DirectoryPath)!;
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
    }

    private sealed class ValidationFactory : IOpenIddictValidationFactory
    {
        public ValueTask<OpenIddictValidationTransaction> CreateTransactionAsync() =>
            new(new OpenIddictValidationTransaction { Logger = NullLogger.Instance, Options = new OpenIddictValidationOptions() });
    }

    private sealed class RequestHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }

    private sealed class ValidationDispatcher(ClaimsPrincipal principal) : IOpenIddictValidationDispatcher
    {
        public ValueTask DispatchAsync<TContext>(TContext context) where TContext : BaseContext
        {
            var authentication = Assert.IsType<ProcessAuthenticationContext>(context);
            if (authentication.AccessToken == "invalid")
                authentication.Reject(error: "invalid_token");
            else if (authentication.AccessToken == "unavailable")
                authentication.Reject(error: "server_error");
            else
                authentication.AccessTokenPrincipal = principal.Clone();
            return ValueTask.CompletedTask;
        }
    }
}
