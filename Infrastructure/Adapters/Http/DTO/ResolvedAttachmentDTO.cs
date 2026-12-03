using System;
using System.Text.Json.Serialization;

namespace PikaNoteAPI.Infrastructure.Adapters.Http.DTO;

public sealed class ResolvedAttachmentDTO
{
    [JsonPropertyName("objectId")]
    public string ObjectId { get; set; } = string.Empty;
    [JsonPropertyName("identityVersion")]
    public string IdentityVersion { get; set; } = string.Empty;
    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }
    [JsonPropertyName("size")]
    public long? Size { get; set; }
    [JsonPropertyName("lastModified")]
    public DateTimeOffset? LastModified { get; set; }
    [JsonPropertyName("status")]
    public string? Status { get; set; }
    [JsonPropertyName("statusUrl")]
    public string? StatusUrl { get; set; }
    [JsonPropertyName("downloadUrl")]
    public string? DownloadUrl { get; set; }
}
