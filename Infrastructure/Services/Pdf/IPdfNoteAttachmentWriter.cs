using System.Threading.Tasks;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

public interface IPdfNoteAttachmentWriter
{
    Task<bool> Attach(string token, string noteId, PdfCoreReceipt receipt);
}

public sealed class PdfNoteAttachmentWriter(INotes notes) : IPdfNoteAttachmentWriter
{
    public async Task<bool> Attach(string token, string noteId, PdfCoreReceipt receipt)
    {
        var attachment = await notes.AddAttachment(token, noteId, new AddAttachmentDto
        {
            CategoryId = receipt.CategoryId!, ObjectPath = receipt.ObjectPath,
            DisplayName = receipt.DisplayName, ContentType = receipt.ContentType,
            Size = receipt.Size, LastModified = receipt.LastModified
        }, metadataOnly: true);
        return attachment != null;
    }
}
