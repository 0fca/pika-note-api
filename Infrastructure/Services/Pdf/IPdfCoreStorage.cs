using System.Threading;
using System.Threading.Tasks;
using PikaNoteAPI.Infrastructure.Adapters.Http;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

public sealed record PdfCoreUpload(
    string BucketId, string NoteId, string ExportId, string FileName,
    string ContentSha256, byte[]? Content);

public interface IPdfCoreStorage
{
    Task<PdfCoreReceipt> Store(string token, PdfCoreUpload upload, CancellationToken cancellationToken);
}

public sealed class PdfCoreStorage(NoteStorageHttpClient client) : IPdfCoreStorage
{
    public Task<PdfCoreReceipt> Store(string token, PdfCoreUpload upload, CancellationToken cancellationToken) =>
        client.StorePdf(token, upload, cancellationToken);
}
