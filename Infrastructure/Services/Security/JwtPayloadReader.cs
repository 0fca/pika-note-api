using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace PikaNoteAPI.Infrastructure.Services.Security;

// Decoding only; never use these values to authenticate or authorize users.
internal static class JwtPayloadReader
{
    internal static JsonDocument Read(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 256 * 1024)
            throw new FormatException("Invalid JWT size.");

        var parts = token.Split('.');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0)
            throw new FormatException("Invalid compact JWT.");

        var payload = parts[1];
        foreach (var c in payload)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
                throw new FormatException("Invalid JWT payload encoding.");

        var base64 = payload.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
        var document = JsonDocument.Parse(Convert.FromBase64String(base64));
        try
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException("Invalid JWT payload.");

            RejectDuplicateProperties(document.RootElement);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new FormatException("Duplicate JWT claim.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                RejectDuplicateProperties(item);
    }

    internal static bool TryGetNumericDate(JsonElement payload, string name, out long value)
    {
        value = 0;
        return payload.TryGetProperty(name, out var claim) &&
            (claim.ValueKind == JsonValueKind.Number && claim.TryGetInt64(out value)
             || claim.ValueKind == JsonValueKind.String &&
                long.TryParse(claim.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value));
    }

}
