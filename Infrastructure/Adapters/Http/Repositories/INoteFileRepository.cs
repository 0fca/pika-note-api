using System.Threading.Tasks;
using System.Threading;
using PikaNoteAPI.Domain.Models.DTO;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;

namespace PikaNoteAPI.Infrastructure.Adapters.Http.Repositories;

public interface INoteFileRepository
{
    Task<string> GetNoteContentByIdAsUser(string token, string objectName, string bucketId);
    Task<AddNoteResultDTO?> CreateNoteObject(string token, string objectName, string bucketId, string humanName, string content);
    Task<UpdateNoteResultDTO?> UpdateNoteObject(string token, string objectName, string bucketId, string humanName, string content);
    Task<AddNoteResultDTO?> CreateNoteObject(string token, string objectName, string bucketId, string humanName,
        string content, CancellationToken cancellationToken) => CreateNoteObject(token, objectName, bucketId, humanName, content).WaitAsync(cancellationToken);
    Task<UpdateNoteResultDTO?> UpdateNoteObject(string token, string objectName, string bucketId, string humanName,
        string content, CancellationToken cancellationToken) => UpdateNoteObject(token, objectName, bucketId, humanName, content).WaitAsync(cancellationToken);
    Task<ResolvedAttachmentDTO> ResolveAttachment(string token, string bucketId, string categoryId, string objectPath, bool initializeDownload = false);
    void ConfigureNoteStorageHttpClient(NoteStorageHttpClient noteStorageHttpClient);
}
