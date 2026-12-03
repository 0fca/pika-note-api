using System;
using System.Text.Json.Serialization;

namespace PikaNoteAPI.Infrastructure.Adapters.Http.DTO;

public sealed class StorageObjectInfoDTO
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long? Size { get; set; }

    [JsonPropertyName("contentType")]
    public string? ContentType { get; set; }

    [JsonPropertyName("lastModified")]
    public DateTimeOffset? LastModified { get; set; }

    [JsonPropertyName("bucketId")]
    public string BucketId { get; set; } = string.Empty;

    [JsonPropertyName("categoryId")]
    public string CategoryId { get; set; } = string.Empty;

    [JsonPropertyName("encodedName")]
    public string EncodedName { get; set; } = string.Empty;
}
