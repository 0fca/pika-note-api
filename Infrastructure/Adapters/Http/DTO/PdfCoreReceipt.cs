using System;
using System.Text.Json.Serialization;

namespace PikaNoteAPI.Infrastructure.Adapters.Http.DTO;

public sealed class PdfCoreReceipt
{
    [JsonPropertyName("stored")]
    public bool Stored { get; set; }
    [JsonPropertyName("objectPath")]
    public string ObjectPath { get; set; } = string.Empty;
    [JsonPropertyName("categoryId")]
    public string? CategoryId { get; set; }
    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;
    [JsonPropertyName("contentType")]
    public string ContentType { get; set; } = string.Empty;
    [JsonPropertyName("size")]
    public long Size { get; set; }
    [JsonPropertyName("lastModified")]
    public DateTimeOffset? LastModified { get; set; }
}
