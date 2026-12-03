using System;
using Newtonsoft.Json;

namespace PikaNoteAPI.Domain.Models.DTO;

public sealed class AddAttachmentDto
{
    [JsonProperty(PropertyName = "bucketId")]
    public string BucketId { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "categoryId")]
    public string CategoryId { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "objectPath")]
    public string ObjectPath { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "contentType")]
    public string? ContentType { get; set; }

    [JsonProperty(PropertyName = "size")]
    public long? Size { get; set; }

    [JsonProperty(PropertyName = "lastModified")]
    public DateTimeOffset? LastModified { get; set; }
}
