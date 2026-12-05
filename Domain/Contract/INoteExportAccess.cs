using System.Threading.Tasks;

namespace PikaNoteAPI.Domain.Contract;

public sealed record AuthorizedExportNote(string Id, string BucketId, string Title, string Content, string Type);

public interface INoteExportAccess
{
    Task<AuthorizedExportNote?> ReadForExport(string token, string noteId);
}
