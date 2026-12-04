using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PikaNoteAPI.Application.Controllers;
using PikaNoteAPI.Application.Services;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;
using PikaNoteAPI.Infrastructure.Services.Pdf;
using PikaNoteAPI.Infrastructure.Services.Security;
using Xunit;

namespace PikaNoteAPI.Tests;

public sealed class PdfExportLifecycleTests
{
    [Fact]
    public async Task DownloadConsumesPrivateFileExactlyOnce()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        Assert.True(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
        var bytes = new MemoryStream();
        await fixture.Service.Download("token", "owner", fixture.Note.Id, export.ExportId,
            async (stream, fileName, cancellation) =>
            {
                Assert.Equal("Title.pdf", fileName);
                await stream.CopyToAsync(bytes, cancellation);
            }, default);
        Assert.StartsWith("%PDF", Encoding.UTF8.GetString(bytes.ToArray()));
        Assert.False(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
        var error = await Assert.ThrowsAsync<PdfExportException>(() => fixture.Service.Download(
            "token", "owner", fixture.Note.Id, export.ExportId, (_, _, _) => Task.CompletedTask, default));
        Assert.Equal(409, error.StatusCode);
    }

    [Fact]
    public async Task FailedTransferRetainsFileForExplicitRetry()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        await Assert.ThrowsAsync<IOException>(() => fixture.Service.Download("token", "owner", fixture.Note.Id,
            export.ExportId, (_, _, _) => throw new IOException("connection ended"), default));
        Assert.True(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
        await fixture.Service.Download("token", "owner", fixture.Note.Id, export.ExportId,
            (_, _, _) => Task.CompletedTask, default);
        Assert.False(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
    }

    [Fact]
    public async Task OwnerAndCurrentAccessAreCheckedBeforeConsumption()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        var ownerError = await Assert.ThrowsAsync<PdfExportException>(() => fixture.Service.Download(
            "token", "someone-else", fixture.Note.Id, export.ExportId, (_, _, _) => Task.CompletedTask, default));
        Assert.Equal(404, ownerError.StatusCode);
        fixture.Access.Denied = true;
        var denied = await Assert.ThrowsAsync<AttachmentRequestException>(() => fixture.Service.Store(
            "token", "owner", fixture.Note.Id, export.ExportId, false, default));
        Assert.Equal(403, denied.StatusCode);
        Assert.True(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
        Assert.Equal(0, fixture.Core.Uploads);
    }

    [Fact]
    public async Task ExportCannotBeSubstitutedIntoAnotherNoteOrMovedBucket()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        fixture.Access.Note = fixture.Note with { BucketId = Guid.NewGuid().ToString() };
        var error = await Assert.ThrowsAsync<PdfExportException>(() => fixture.Service.Store(
            "token", "owner", fixture.Note.Id, export.ExportId, false, default));
        Assert.Equal(404, error.StatusCode);
        fixture.Access.Note = fixture.Note with { Id = Guid.NewGuid().ToString() };
        error = await Assert.ThrowsAsync<PdfExportException>(() => fixture.Service.Store(
            "token", "owner", fixture.Access.Note.Id, export.ExportId, false, default));
        Assert.Equal(404, error.StatusCode);
        Assert.Equal(0, fixture.Core.Uploads);
    }

    [Fact]
    public async Task MaskConsentIsBoundToOwnerAndSavedContent()
    {
        using var fixture = new Fixture();
        fixture.Access.Note = fixture.Note with { Content = "<span data-pika-mask>private</span>" };
        var challenge = await Assert.ThrowsAsync<PdfConsentRequiredException>(() => fixture.Create());
        Assert.Equal(0, fixture.Renderer.Renders);
        await Assert.ThrowsAsync<PdfConsentRequiredException>(() => fixture.Service.Create("token", "other",
            fixture.Note.Id, challenge.ConfirmationToken, default));
        fixture.Access.Note = fixture.Access.Note with { Content = "<span data-pika-mask>changed</span>" };
        await Assert.ThrowsAsync<PdfConsentRequiredException>(() => fixture.Create(challenge.ConfirmationToken));
        var fresh = await Assert.ThrowsAsync<PdfConsentRequiredException>(() => fixture.Create());
        var export = await fixture.Create(fresh.ConfirmationToken);
        Assert.True(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
        Assert.Equal(1, fixture.Renderer.Renders);
    }

    [Fact]
    public async Task StoreDeletesPdfBeforeAttachmentAndDoesNotAttachByDefault()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        var result = await fixture.Service.Store("token", "owner", fixture.Note.Id, export.ExportId, false, default);
        Assert.True(result.Stored);
        Assert.False(result.Attached);
        Assert.False(result.AttachmentPending);
        Assert.False(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
        fixture.Attachments.Verify(writer => writer.Attach(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<PdfCoreReceipt>()), Times.Never);
        await fixture.Service.Store("token", "owner", fixture.Note.Id, export.ExportId, false, default);
        Assert.Equal(1, fixture.Core.Uploads);
    }

    [Fact]
    public async Task AttachmentFailureKeepsReceiptNotPdfAndCanBeRetried()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        fixture.Core.Receipt.CategoryId = "category";
        fixture.Attachments.Setup(writer => writer.Attach("token", fixture.Note.Id,
            It.IsAny<PdfCoreReceipt>())).Callback(() =>
                Assert.False(File.Exists(fixture.Artifacts.PdfPath(export.ExportId))))
            .ThrowsAsync(new AttachmentRequestException(503, "unavailable", "Unavailable"));
        var first = await fixture.Service.Store("token", "owner", fixture.Note.Id, export.ExportId, true, default);
        Assert.True(first.Stored);
        Assert.True(first.AttachmentPending);
        Assert.False(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
        fixture.Attachments.Setup(writer => writer.Attach("token", fixture.Note.Id,
            It.IsAny<PdfCoreReceipt>())).ReturnsAsync(true);
        var second = await fixture.Service.Store("token", "owner", fixture.Note.Id, export.ExportId, true, default);
        Assert.True(second.Attached);
        Assert.False(second.AttachmentPending);
        Assert.Equal(1, fixture.Core.Uploads);
    }

    [Fact]
    public async Task LostCoreReceiptReconcilesWithoutAnotherUpload()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        fixture.Core.LoseReceipt = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Service.Store(
            "token", "owner", fixture.Note.Id, export.ExportId, false, default));
        Assert.True(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
        var result = await fixture.Service.Store("token", "owner", fixture.Note.Id, export.ExportId, false, default);
        Assert.True(result.Stored);
        Assert.Equal(1, fixture.Core.Uploads);
        Assert.Equal(1, fixture.Core.Reconciliations);
        Assert.False(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
    }

    [Fact]
    public async Task ExpiryAndStartupSweepRemoveAbandonedPdfAndPartialFiles()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        var orphan = Guid.NewGuid();
        await File.WriteAllTextAsync(fixture.Artifacts.PartialPath(orphan), "partial");
        fixture.Clock.Now += TimeSpan.FromMinutes(16);
        await fixture.Artifacts.Sweep(startup: true);
        Assert.False(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
        Assert.False(File.Exists(fixture.Artifacts.PartialPath(orphan)));
        Assert.Empty(Directory.GetFiles(fixture.ArtifactRoot, "*.json"));
    }

    [Fact]
    public async Task ConcurrentConsumersCannotDownloadAndStoreTheSamePdf()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = fixture.Service.Download("token", "owner", fixture.Note.Id, export.ExportId,
            async (_, _, _) => { started.SetResult(); await release.Task; }, default);
        await started.Task;
        var store = fixture.Service.Store("token", "owner", fixture.Note.Id, export.ExportId, false, default);
        release.SetResult();
        await download;
        var error = await Assert.ThrowsAsync<PdfExportException>(() => store);
        Assert.Equal(409, error.StatusCode);
        Assert.Equal(0, fixture.Core.Uploads);
    }

    [Fact]
    public async Task OversizedPdfIsRejectedAndPartialFileRemoved()
    {
        using var fixture = new Fixture();
        fixture.Renderer.OutputBytes = 2048;
        var error = await Assert.ThrowsAsync<PdfExportException>(() => fixture.Create());
        Assert.Equal(413, error.StatusCode);
        Assert.Empty(Directory.GetFiles(fixture.ArtifactRoot, "*.pdf"));
        Assert.Empty(Directory.GetFiles(fixture.ArtifactRoot, "*.partial"));
    }

    [Fact]
    public async Task RealRendererRunsThroughSavedNoteGenerationAndOneShotDownloadOnLinux()
    {
        using var fixture = new Fixture(20 * 1024 * 1024, new PdfNoteRenderer());
        fixture.Access.Note = fixture.Note with
        {
            Content = "<h1>Zażółć Україна</h1><p><strong>Bold</strong> <s>strike</s></p><ul><li>Item</li></ul>"
        };
        var export = await fixture.Create();
        long length = 0;
        await fixture.Service.Download("token", "owner", fixture.Note.Id, export.ExportId,
            async (stream, _, cancellationToken) =>
            {
                length = stream.Length;
                var header = new byte[5];
                await stream.ReadExactlyAsync(header, cancellationToken);
                Assert.Equal("%PDF-", Encoding.ASCII.GetString(header));
            }, default);
        Assert.True(length > 1000);
        Assert.False(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
    }

    [Fact]
    public async Task DeletionFailureDoesNotClaimSuccessOrAttemptAttachment()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        var path = fixture.Artifacts.PdfPath(export.ExportId);
        fixture.Core.OnStored = () =>
        {
            File.Delete(path);
            Directory.CreateDirectory(path);
        };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.Store(
            "token", "owner", fixture.Note.Id, export.ExportId, true, default));
        fixture.Attachments.Verify(writer => writer.Attach(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<PdfCoreReceipt>()), Times.Never);
        Directory.Delete(path);
        await fixture.Artifacts.Sweep();
        var retried = await fixture.Service.Store("token", "owner", fixture.Note.Id, export.ExportId, false, default);
        Assert.True(retried.Stored);
        Assert.Equal(1, fixture.Core.Uploads);
    }

    [Fact]
    public async Task CookieMutationsRequireAnAllowedOriginButBearerClientsDoNot()
    {
        using var fixture = new Fixture();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "subject") }, "validated"))
        };
        ValidatedUserCredential.Set(context, "token");
        var policy = new CorsPolicyBuilder().WithOrigins("https://note.test").Build();
        var cors = new Mock<ICorsPolicyProvider>();
        cors.Setup(provider => provider.GetPolicyAsync(context, "Base")).ReturnsAsync(policy);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authority"] = "https://identity.test/realm", ["ClientId"] = "test",
            ["ClientSecret"] = "test", ["Authentication:Audience"] = "test"
        }).Build();
        var controller = new PdfExportController(new PdfExportOperations(fixture.Service,
            new PdfExportRequestAuthorization(cors.Object, configuration), NullLogger<PdfExportOperations>.Instance))
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        context.Request.Headers.Cookie = ".AspNet.Identity=token";
        context.Request.Headers.Origin = "https://attacker.test";
        var rejected = Assert.IsType<ObjectResult>(await controller.Create(fixture.Note.Id, new()));
        Assert.Equal(403, rejected.StatusCode);
        Assert.Equal(0, fixture.Renderer.Renders);
        context.Request.Headers.Origin = "https://note.test";
        Assert.IsType<CreatedResult>(await controller.Create(fixture.Note.Id, new()));
        context.Request.Headers.Remove("Cookie");
        context.Request.Headers.Remove("Origin");
        Assert.IsType<CreatedResult>(await controller.Create(fixture.Note.Id, new()));
    }

    [Fact]
    public async Task SweepDiscardsCorruptRecordsWithoutRetainingTheirPdf()
    {
        using var fixture = new Fixture();
        var export = await fixture.Create();
        await File.WriteAllTextAsync(Path.Combine(fixture.ArtifactRoot, $"{export.ExportId:N}.json"), "{");
        await fixture.Artifacts.Sweep(startup: true);
        Assert.False(File.Exists(fixture.Artifacts.PdfPath(export.ExportId)));
    }

    [Fact]
    public void ExportsRequireWriteRoleAndStorageCannotBeSharedUnsafely()
    {
        var policy = Assert.Single(typeof(PdfExportController).GetCustomAttributes(typeof(AuthorizeAttribute), true));
        Assert.Equal("AdministratorOrModerator", ((AuthorizeAttribute)policy).Policy);
        using var fixture = new Fixture();
        Assert.Throws<IOException>(() => fixture.CreateArtifacts());
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("pika-pdf-tests-").FullName;
        public string ArtifactRoot => Path.Combine(Root, "exports");
        public AuthorizedExportNote Note { get; } = new(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(),
            "Title", "<p>Body</p>", "note");
        public FakeAccess Access { get; }
        public FakeRenderer Renderer { get; } = new();
        public FakeCore Core { get; } = new();
        public FakeClock Clock { get; } = new();
        public Mock<IPdfNoteAttachmentWriter> Attachments { get; } = new();
        public PdfArtifactStore Artifacts { get; }
        public PdfExportService Service { get; }

        private readonly int _maximum;
        public Fixture(int maximum = 1024, IPdfNoteRenderer? renderer = null)
        {
            _maximum = maximum;
            Access = new FakeAccess(Note);
            Artifacts = CreateArtifacts();
            Service = new PdfExportService(Access, renderer ?? Renderer, Artifacts, Core, Attachments.Object,
                new EphemeralDataProtectionProvider(), Clock, NullLogger<PdfExportService>.Instance);
        }

        public PdfArtifactStore CreateArtifacts()
        {
            var environment = new Mock<IWebHostEnvironment>();
            environment.SetupGet(env => env.ContentRootPath).Returns(Root);
            environment.SetupGet(env => env.WebRootPath).Returns(Path.Combine(Root, "wwwroot"));
            return new PdfArtifactStore(Options.Create(new PdfExportOptions { Directory = ArtifactRoot, MaxPdfBytes = _maximum }),
                environment.Object, Clock, NullLogger<PdfArtifactStore>.Instance);
        }
        public Task<PdfExportResult> Create(string? consent = null) =>
            Service.Create("token", "owner", Note.Id, consent, default);
        public void Dispose()
        {
            Service.Dispose();
            Artifacts.Dispose();
            Directory.Delete(Root, true);
        }
    }

    private sealed class FakeAccess(AuthorizedExportNote note) : INoteExportAccess
    {
        public AuthorizedExportNote Note { get; set; } = note;
        public bool Denied { get; set; }
        public Task<AuthorizedExportNote?> ReadForExport(string token, string noteId) => Denied
            ? throw new AttachmentRequestException(403, "denied", "Denied")
            : Task.FromResult<AuthorizedExportNote?>(Note.Id == noteId ? Note : null);
    }

    private sealed class FakeRenderer : IPdfNoteRenderer
    {
        public int Renders { get; private set; }
        public int OutputBytes { get; set; }
        public bool ContainsMaskedContent(PdfRenderDocument document) => document.Content.Contains("data-pika-mask");
        public async Task RenderAsync(PdfRenderDocument document, Stream output, CancellationToken cancellationToken = default)
        {
            Renders++;
            await output.WriteAsync(OutputBytes == 0 ? Encoding.UTF8.GetBytes("%PDF-1.7\nbody") : new byte[OutputBytes], cancellationToken);
        }
    }

    private sealed class FakeCore : IPdfCoreStorage
    {
        public int Uploads { get; private set; }
        public int Reconciliations { get; private set; }
        public bool LoseReceipt { get; set; }
        public Action? OnStored { get; set; }
        public PdfCoreReceipt Receipt { get; } = new()
        {
            Stored = true, ObjectPath = "protected", ContentType = "application/pdf",
            DisplayName = "Title.pdf", Size = 100
        };
        public Task<PdfCoreReceipt> Store(string token, PdfCoreUpload upload, CancellationToken cancellationToken)
        {
            if (upload.Content != null)
            {
                Uploads++;
                OnStored?.Invoke();
            }
            else Reconciliations++;
            if (LoseReceipt)
            {
                LoseReceipt = false;
                throw new IOException("Response lost after durable storage");
            }
            return Task.FromResult(Receipt);
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
