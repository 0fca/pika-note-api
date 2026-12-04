using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;

namespace PikaNoteAPI.Infrastructure.Services.Security;

// Reads claims without IdentityModel's JWT payload materialization.
// This is decoding only, not signature validation. The existing remote
// PikaCore authorization filter remains mandatory on protected endpoints.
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

    internal static string TokenType(JsonElement payload) =>
        payload.TryGetProperty("typ", out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is "Bearer" or "Refresh" or "Offline" ? value.GetString()! : "other";

    internal static void AddClaims(List<Claim> claims, string name, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                AddClaims(claims, name, item);
            return;
        }
        claims.Add(new Claim(name, value.ValueKind == JsonValueKind.String
            ? value.GetString()! : value.GetRawText()));
    }

    internal static void AddRealmRoles(List<Claim> claims, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("roles", out var roles) || roles.ValueKind != JsonValueKind.Array)
            return;
        foreach (var role in roles.EnumerateArray())
            if (role.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(role.GetString()))
                claims.Add(new Claim(ClaimTypes.Role, role.GetString()!));
    }
}
