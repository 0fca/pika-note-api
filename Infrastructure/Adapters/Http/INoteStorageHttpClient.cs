using System;
using System.Threading;
using System.Threading.Tasks;
using PikaNoteAPI.Infrastructure.Adapters.Http.DTO;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

public interface INoteStorageHttpClient
{
    public Task<AddNoteResultDTO?> CreateNoteObject(string token, string objectName, string bucketId, string humanName, string content);
    public Task<AddNoteResultDTO?> ConfirmedCreateNoteObject(string token, Guid objectId, Guid bucketId,
        string name, string canonicalHtml, bool reconcile, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    public Task<string?> GetNoteRawContentByIdAsUser(string token, string bucketId, string objectName);
    public Task<StorageObjectInfoDTO?> GetObjectInfo(string token, string bucketId, string categoryId, string objectName);
    public Task<AttachmentStorageDownloadDTO?> InitializeAttachmentDownload(
        string token,
        string bucketId,
        string categoryId,
        string objectPath);

}