using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

internal static class BoundedJson
{
    internal static async Task<JsonDocument> Read(Stream stream, int maximum, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var bytes = new byte[Math.Min(8192, maximum + 1)];
        while (true)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(0, Math.Min(bytes.Length, maximum + 1 - (int)buffer.Length)),
                cancellationToken);
            if (read == 0) break;
            buffer.Write(bytes, 0, read);
            if (buffer.Length > maximum)
                throw new NoteAskException(413, "NOTE_ASK_TOO_LARGE", "The content exceeds the supported limit.");
        }
        try { return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), new() { MaxDepth = 16 }); }
        catch (JsonException)
        {
            throw new NoteAskException(502, "NOTE_ASK_INVALID_UPSTREAM", "The upstream response is invalid.");
        }
    }

    internal static bool HasExactProperties(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var found = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (Array.IndexOf(names, property.Name) < 0 || !found.Add(property.Name)) return false;
        return found.Count == names.Length;
    }
}
