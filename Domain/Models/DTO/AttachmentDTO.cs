using System;
using Newtonsoft.Json;

namespace PikaNoteAPI.Domain.Models.DTO;

public sealed class AttachmentDTO
{
    [JsonProperty(PropertyName = "id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "bucketId")]
    public string BucketId { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "categoryId")]
    public string CategoryId { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "contentType")]
    public string? ContentType { get; set; }

    [JsonProperty(PropertyName = "size")]
    public long? Size { get; set; }

    [JsonProperty(PropertyName = "lastModified")]
    public DateTimeOffset? LastModified { get; set; }

    [JsonProperty(PropertyName = "addedAt")]
    public DateTimeOffset AddedAt { get; set; }

    [JsonProperty(PropertyName = "downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "goToUrl")]
    public string GoToUrl { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "status")]
    public string? Status { get; set; }

    [JsonProperty(PropertyName = "statusUrl")]
    public string? StatusUrl { get; set; }
}
