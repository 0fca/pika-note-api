using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

public sealed record PdfExportResult(Guid ExportId, DateTimeOffset ExpiresAt);
public sealed record PdfStoreResult(Guid ExportId, bool Stored, bool Attached, bool AttachmentPending);
public sealed class PdfConsentRequiredException(string token) : Exception
{
    public string ConfirmationToken { get; } = token;
}

public sealed class PdfExportService(
    INoteExportAccess access, IPdfNoteRenderer renderer, PdfArtifactStore artifacts,
    IPdfCoreStorage core, IPdfNoteAttachmentWriter attachments, IDataProtectionProvider protection,
    TimeProvider clock, ILogger<PdfExportService> logger) : IDisposable
{
    private readonly SemaphoreSlim _generation = new(artifacts.Options.MaxConcurrentGeneration);
    private readonly ITimeLimitedDataProtector _consent =
        protection.CreateProtector("PikaNote.PdfExport.MaskedConsent.v1").ToTimeLimitedDataProtector();

    private sealed record Consent(string Owner, string NoteId, string Fingerprint);

    private async Task<AuthorizedExportNote> Read(string token, string noteId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await access.ReadForExport(token, noteId)
            ?? throw new PdfExportException(404, "note_not_found", "The note was not found.");
    }

    private static string Fingerprint(AuthorizedExportNote note) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { note.Id, note.BucketId, note.Title, note.Type, note.Content })));

    public async Task<PdfExportResult> Create(string token, string owner, string noteId,
        string? confirmationToken, CancellationToken cancellationToken)
    {
        var note = await Read(token, noteId, cancellationToken);
        if (Encoding.UTF8.GetByteCount(note.Content) > artifacts.Options.MaxContentBytes)
            throw new PdfExportException(413, "note_too_large", "The note exceeds the PDF export size limit.");
        var document = new PdfRenderDocument(note.Title, note.Content, note.Type);
        if (renderer.ContainsMaskedContent(document))
        {
            var expected = new Consent(owner, note.Id, Fingerprint(note));
            var confirmed = false;
            if (!string.IsNullOrEmpty(confirmationToken) && confirmationToken.Length <= 8192)
            {
                try
                {
                    var value = JsonSerializer.Deserialize<Consent>(_consent.Unprotect(confirmationToken));
                    confirmed = value == expected;
                }
                catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
                {
                    confirmed = false;
                }
            }
            if (!confirmed)
                throw new PdfConsentRequiredException(_consent.Protect(JsonSerializer.Serialize(expected),
                    clock.GetUtcNow().AddMinutes(5)));
        }

        if (!await _generation.WaitAsync(0, cancellationToken))
            throw new PdfExportException(429, "export_busy", "PDF generation is busy. Please retry shortly.");
        var id = Guid.NewGuid();
        try
        {
            using var lease = await artifacts.Lock(id, cancellationToken);
            try
            {
                await using (var file = artifacts.CreatePartial(id))
                {
                    var limited = new LimitedPdfStream(file, artifacts.Options.MaxPdfBytes);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(artifacts.Options.GenerationTimeout);
                    await renderer.RenderAsync(document, limited, timeout.Token);
                    await file.FlushAsync(cancellationToken);
                    file.Flush(true);
                }
                cancellationToken.ThrowIfCancellationRequested();
                await using var generated = File.OpenRead(artifacts.PartialPath(id));
                var header = new byte[5];
                await generated.ReadExactlyAsync(header, cancellationToken);
                if (!header.AsSpan().SequenceEqual("%PDF-"u8))
                    throw new PdfExportException(503, "invalid_pdf", "PDF generation did not produce a valid document.");
                generated.Position = 0;
                var digest = Convert.ToHexString(await SHA256.HashDataAsync(generated, cancellationToken));
                await generated.DisposeAsync();
                var artifact = new PdfArtifact
                {
                    Id = id, Owner = owner, NoteId = note.Id, BucketId = note.BucketId,
                    FileName = FileName(note.Title), ContentSha256 = digest,
                    ExpiresAt = clock.GetUtcNow() + artifacts.Options.Lifetime
                };
                artifacts.FinalizePdf(id);
                await artifacts.Save(artifact);
                return new PdfExportResult(id, artifact.ExpiresAt);
            }
            catch
            {
                artifacts.DeletePdf(id);
                throw;
            }
        }
        finally
        {
            _generation.Release();
        }
    }

    private static string FileName(string title)
    {
        var safe = new string(title.Where(character => !char.IsControl(character)
            && character is not '/' and not '\\' and not '"' and not ':' and not '*' and not '?' and not '<' and not '>' and not '|')
            .Take(100).ToArray()).Trim().Trim('.');
        return (string.IsNullOrWhiteSpace(safe) ? "note" : safe) + ".pdf";
    }

    private async Task<PdfArtifact> AuthorizedArtifact(string token, string owner, string noteId,
        Guid exportId, CancellationToken cancellationToken)
    {
        var note = await Read(token, noteId, cancellationToken);
        var artifact = await artifacts.Get(exportId, owner, note.Id);
        if (!string.Equals(artifact.BucketId, note.BucketId, StringComparison.OrdinalIgnoreCase))
            throw new PdfExportException(404, "export_not_found", "The PDF export was not found.");
        return artifact;
    }

    public async Task Download(string token, string owner, string noteId, Guid exportId,
        Func<Stream, string, CancellationToken, Task> transfer, CancellationToken cancellationToken)
    {
        using var lease = await artifacts.Lock(exportId, cancellationToken);
        var artifact = await AuthorizedArtifact(token, owner, noteId, exportId, cancellationToken);
        if (artifact.State != "ready")
            throw new PdfExportException(409, "export_consumed", "The PDF is already consumed or awaiting storage reconciliation.");
        if (!File.Exists(artifacts.PdfPath(exportId)))
            throw new PdfExportException(410, "export_expired", "The PDF is no longer available.");
        artifact.State = "downloading";
        await artifacts.Save(artifact);
        var completed = false;
        try
        {
            await using var file = new FileStream(artifacts.PdfPath(exportId), FileMode.Open,
                FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await transfer(file, artifact.FileName, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            completed = true;
        }
        finally
        {
            artifact.State = completed ? "downloaded" : "ready";
            try
            {
                await artifacts.Save(artifact);
            }
            finally
            {
                if (completed)
                    artifacts.DeletePdf(exportId);
            }
        }
    }

    public async Task<PdfStoreResult> Store(string token, string owner, string noteId, Guid exportId,
        bool attachToNote, CancellationToken cancellationToken)
    {
        using var lease = await artifacts.Lock(exportId, cancellationToken);
        var artifact = await AuthorizedArtifact(token, owner, noteId, exportId, cancellationToken);
        if (artifact.State is not ("ready" or "storing" or "stored"))
            throw new PdfExportException(409, "export_consumed", "The PDF export has already been consumed.");

        var upload = new PdfCoreUpload(artifact.BucketId, artifact.NoteId, artifact.Id.ToString(),
            artifact.FileName, artifact.ContentSha256, null);
        if (artifact.State != "stored")
        {
            var reconcile = artifact.State == "storing";
            artifact.State = "storing";
            await artifacts.Save(artifact);
            if (reconcile)
            {
                try
                {
                    artifact.Receipt = await core.Store(token, upload, cancellationToken);
                }
                catch (PdfExportException exception) when (exception.StatusCode == 404)
                {
                    artifact.Receipt = null;
                }
            }
            if (artifact.Receipt == null)
            {
                if (!File.Exists(artifacts.PdfPath(exportId)))
                    throw new PdfExportException(410, "export_expired", "The PDF is no longer available.");
                var content = await File.ReadAllBytesAsync(artifacts.PdfPath(exportId), cancellationToken);
                artifact.Receipt = await core.Store(token, upload with { Content = content }, cancellationToken);
            }
            if (!artifact.Receipt.Stored)
                throw new PdfExportException(502, "invalid_storage_receipt", "Pika Core did not confirm durable PDF storage.");
            artifact.State = "stored";
            try
            {
                await artifacts.Save(artifact);
            }
            finally
            {
                artifacts.DeletePdf(exportId);
            }
        }
        else
        {
            artifacts.DeletePdf(exportId);
        }

        if (attachToNote && !artifact.Attached)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(artifact.Receipt?.CategoryId))
                    artifact.Receipt = await core.Store(token, upload, cancellationToken);
                var receipt = artifact.Receipt!;
                if (!string.IsNullOrWhiteSpace(receipt.CategoryId))
                {
                    artifact.Attached = await attachments.Attach(token, artifact.NoteId, receipt);
                }
                await artifacts.Save(artifact);
            }
            catch (Exception exception)
            {
                logger.LogWarning("Stored PDF attachment is pending: ExportId={ExportId}, FailureType={FailureType}",
                    exportId, exception.GetType().Name);
            }
        }
        return new PdfStoreResult(exportId, true, artifact.Attached, attachToNote && !artifact.Attached);
    }

    public void Dispose() => _generation.Dispose();
}
