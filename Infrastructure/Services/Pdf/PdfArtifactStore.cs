using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

internal sealed class PdfArtifact
{
    public Guid Id { get; set; }
    public string Owner { get; set; } = string.Empty;
    public string NoteId { get; set; } = string.Empty;
    public string BucketId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string ContentSha256 { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public string State { get; set; } = "ready";
    public PdfCoreReceipt? Receipt { get; set; }
    public bool Attached { get; set; }
}

public sealed class PdfArtifactStore : IDisposable
{
    private readonly string _directory;
    private readonly FileStream _instanceLock;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly TimeProvider _clock;
    private readonly ILogger<PdfArtifactStore> _logger;
    public PdfExportOptions Options { get; }

    public PdfArtifactStore(IOptions<PdfExportOptions> options, IWebHostEnvironment environment,
        TimeProvider clock, ILogger<PdfArtifactStore> logger)
    {
        Options = options.Value;
        if (string.IsNullOrWhiteSpace(Options.Directory) || Options.Lifetime <= TimeSpan.Zero
            || Options.SweepInterval <= TimeSpan.Zero || Options.MaxConcurrentGeneration is < 1 or > 16
            || Options.MaxPdfBytes is < 1024 or > 20 * 1024 * 1024
            || Options.MaxContentBytes is < 1 or > 2 * 1024 * 1024
            || Options.GenerationTimeout <= TimeSpan.Zero)
            throw new InvalidOperationException("Invalid PdfExport configuration.");
        _clock = clock;
        _logger = logger;
        _directory = Path.GetFullPath(Options.Directory, environment.ContentRootPath);
        var webRoot = Path.GetFullPath(environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot"));
        if (_directory == Path.GetPathRoot(_directory) || _directory == environment.ContentRootPath
            || _directory == webRoot
            || _directory.StartsWith(webRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("PDF exports require a private application-data directory.");
        Directory.CreateDirectory(_directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // Local artifacts require a single API instance; fail rather than share unsafe in-process leases.
        _instanceLock = new FileStream(Path.Combine(_directory, ".instance.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal async Task<IDisposable> Lock(Guid id, CancellationToken cancellationToken)
    {
        var gate = _locks[(uint)id.GetHashCode() % _locks.Length];
        await gate.WaitAsync(cancellationToken);
        return new GateLease(gate);
    }

    private sealed class GateLease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    internal string PdfPath(Guid id) => Path.Combine(_directory, $"{id:N}.pdf");
    internal string PartialPath(Guid id) => Path.Combine(_directory, $"{id:N}.partial");
    private string ManifestPath(Guid id) => Path.Combine(_directory, $"{id:N}.json");

    internal FileStream CreatePartial(Guid id) =>
        new(PartialPath(id), new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.Asynchronous,
            UnixCreateMode = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite
        });

    internal void FinalizePdf(Guid id) => File.Move(PartialPath(id), PdfPath(id));

    internal async Task Save(PdfArtifact artifact)
    {
        var path = ManifestPath(artifact.Id);
        var temporary = path + ".tmp";
        await using (var stream = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite
        }))
        {
            await JsonSerializer.SerializeAsync(stream, artifact);
            stream.Flush(true);
        }
        File.Move(temporary, path, true);
    }

    internal async Task<PdfArtifact> Get(Guid id, string owner, string noteId)
    {
        var artifact = await Read(id);
        if (artifact == null || artifact.Owner != owner
            || !string.Equals(artifact.NoteId, noteId, StringComparison.OrdinalIgnoreCase))
            throw new PdfExportException(404, "export_not_found", "The PDF export was not found.");
        if (artifact.ExpiresAt <= _clock.GetUtcNow())
        {
            DeletePdf(id);
            File.Delete(ManifestPath(id));
            throw new PdfExportException(410, "export_expired", "The PDF export has expired.");
        }
        return artifact;
    }

    private async Task<PdfArtifact?> Read(Guid id)
    {
        var path = ManifestPath(id);
        if (!File.Exists(path))
            return null;
        if (new FileInfo(path).Length > 65536)
            throw new InvalidDataException("Invalid PDF artifact record.");
        try
        {
            await using var stream = File.OpenRead(path);
            var value = await JsonSerializer.DeserializeAsync<PdfArtifact>(stream);
            return value?.Id == id ? value : null;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Invalid PDF artifact record.");
        }
    }

    internal void DeletePdf(Guid id)
    {
        try
        {
            File.Delete(PdfPath(id));
            File.Delete(PartialPath(id));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError("PDF artifact deletion failed: ExportId={ExportId}, FailureType={FailureType}",
                id, exception.GetType().Name);
            throw;
        }
    }

    public async Task Sweep(bool startup = false, CancellationToken cancellationToken = default)
    {
        foreach (var path in Directory.EnumerateFiles(_directory))
        {
            var name = Path.GetFileName(path);
            var stem = name.Split('.')[0];
            if (!Guid.TryParseExact(stem, "N", out var id))
                continue;
            using var lease = await Lock(id, cancellationToken);
            try
            {
                var artifact = await Read(id);
                var expired = artifact == null || artifact.ExpiresAt <= _clock.GetUtcNow();
                if (expired)
                {
                    DeletePdf(id);
                    File.Delete(ManifestPath(id));
                    File.Delete(ManifestPath(id) + ".tmp");
                }
                else if (artifact!.State is "stored" or "downloaded")
                {
                    DeletePdf(id);
                }
                else if (startup && artifact.State == "downloading")
                {
                    artifact.State = "ready";
                    await Save(artifact);
                }
            }
            catch (InvalidDataException)
            {
                try
                {
                    DeletePdf(id);
                    File.Delete(ManifestPath(id));
                    File.Delete(ManifestPath(id) + ".tmp");
                    _logger.LogWarning("Discarded an invalid PDF artifact record: ExportId={ExportId}", id);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError("Invalid PDF artifact cleanup failed: ExportId={ExportId}, FailureType={FailureType}",
                        id, exception.GetType().Name);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogError("PDF artifact cleanup failed: ExportId={ExportId}, FailureType={FailureType}",
                    id, exception.GetType().Name);
            }
        }
    }

    public void Dispose() => _instanceLock.Dispose();
}
