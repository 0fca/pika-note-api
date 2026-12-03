using System;
using Newtonsoft.Json;
using System.Text.Json.Serialization;

namespace Pika.Domain.Notes.Data;

public sealed class NoteAttachment
{
    [JsonProperty(PropertyName = "id")]
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "bucketId")]
    [JsonPropertyName("bucketId")]
    public string BucketId { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "categoryId")]
    [JsonPropertyName("categoryId")]
    public string CategoryId { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "objectPath")]
    [JsonPropertyName("objectPath")]
    public string ObjectPath { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "objectId", NullValueHandling = NullValueHandling.Ignore)]
    [JsonPropertyName("objectId")]
    public string? ObjectId { get; set; }

    [JsonProperty(PropertyName = "identityVersion", NullValueHandling = NullValueHandling.Ignore)]
    [JsonPropertyName("identityVersion")]
    public string? IdentityVersion { get; set; }

    [JsonProperty(PropertyName = "displayName")]
    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonProperty(PropertyName = "contentType")]
    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }

    [JsonProperty(PropertyName = "size")]
    [JsonPropertyName("size")]
    public long? Size { get; set; }

    [JsonProperty(PropertyName = "lastModified")]
    [JsonPropertyName("lastModified")]
    public DateTimeOffset? LastModified { get; set; }

    [JsonProperty(PropertyName = "addedAt")]
    [JsonPropertyName("addedAt")]
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
}
