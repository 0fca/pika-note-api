using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using PikaNoteAPI.Infrastructure.Services.Pdf;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

// Reuse PDF parser's column order; redact by stable persisted row-ID + field.
internal static class NoteAskSheetSanitizer
{
    private static void RequireUniqueKeys(JsonElement value, int depth)
    {
        if (depth > 32) throw new ArgumentException("Sheet JSON nesting is too deep.");
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) RequireUniqueKeys(item, depth + 1);
            return;
        }
        if (value.ValueKind != JsonValueKind.Object) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (!seen.Add(property.Name)) throw new ArgumentException("Ambiguous sheet JSON property.");
            RequireUniqueKeys(property.Value, depth + 1);
        }
    }

    private static void RejectUnmappedMaskMetadata(JsonElement value, int depth)
    {
        if (depth > 32) throw new ArgumentException("Mask metadata nesting is too deep.");
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) RejectUnmappedMaskMetadata(item, depth + 1);
            return;
        }
        if (value.ValueKind == JsonValueKind.String) return;
        if (value.ValueKind != JsonValueKind.Object) return;
        foreach (var property in value.EnumerateObject())
        {
            if (property.NameEquals("presentation"))
            {
                if (depth != 0) throw new ArgumentException("Nested masking policy.");
                continue; // Validated and applied from the owning sheet envelope.
            }
            if (property.NameEquals("maskedCells") || property.NameEquals("data-pika-mask") ||
                property.NameEquals("password"))
                throw new ArgumentException("Unexpected masking metadata.");
            if (property.NameEquals("content") && depth == 0) continue; // Checked by the unwrap loop.
            RejectUnmappedMaskMetadata(property.Value, depth + 1);
        }
    }

    internal static SheetPrintContent Sanitize(string content)
    {
        var parsed = SheetPrintParser.Parse(content);
        var rows = parsed.Rows.Select(row => row.ToArray()).ToArray();
        JsonElement? envelope = null;
        var current = content;
        for (var depth = 0; depth < 10; depth++)
        {
            var trimmed = current.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (trimmed.Length == 0 || trimmed[0] is not ('{' or '[' or '"')) break;
            using var json = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 32 });
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                current = root.GetString()!;
                continue;
            }
            if (root.ValueKind == JsonValueKind.Array)
            {
                RequireUniqueKeys(root, 0);
                RejectUnmappedMaskMetadata(root, 0);
                break;
            }
            if (root.ValueKind != JsonValueKind.Object) break;
            RequireUniqueKeys(root, 0);
            RejectUnmappedMaskMetadata(root, 0);
            if (root.TryGetProperty("presentation", out _))
            {
                if (envelope != null) throw new ArgumentException("Multiple masking envelopes.");
                envelope = root.Clone();
            }
            if (root.TryGetProperty("content", out var inner) && inner.ValueKind == JsonValueKind.String &&
                (inner.GetString() ?? "").TrimStart().StartsWith('{'))
            {
                current = inner.GetString()!;
                continue;
            }
            break;
        }
        if (envelope is not JsonElement doc)
        {
            if (parsed.Masked) throw new ArgumentException("Mask policy could not be resolved.");
            return parsed with { Rows = rows, Masked = false };
        }
        // Never allow a second, nested content source to bypass the mask mapping.
        if (doc.TryGetProperty("content", out var embedded) &&
            embedded.ValueKind == JsonValueKind.String &&
            embedded.GetString()!.TrimStart().StartsWith('{'))
            throw new ArgumentException("Nested sheet envelope with ambiguous mask mapping.");
        if (!doc.TryGetProperty("presentation", out var policy) || policy.ValueKind != JsonValueKind.Object ||
            !policy.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var policyVersion) || policyVersion != 1 ||
            !policy.TryGetProperty("rowIds", out var rowIds) || rowIds.ValueKind != JsonValueKind.Array ||
            !policy.TryGetProperty("maskedCells", out var masked) || masked.ValueKind != JsonValueKind.Object ||
            !doc.TryGetProperty("rows", out var rawRows) || rawRows.ValueKind != JsonValueKind.Array ||
            !doc.TryGetProperty("columns", out var columns) || columns.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Invalid sheet masking metadata.");
        var ids = rowIds.EnumerateArray().Select(v =>
            v.ValueKind == JsonValueKind.String ? v.GetString() : null).ToArray();
        if (ids.Length != rawRows.GetArrayLength() || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
            ids.Any(id => id == null || !Regex.IsMatch(id, "^row-[a-z0-9-]+$", RegexOptions.CultureInvariant)))
            throw new ArgumentException("Invalid sheet row identities.");
        var fields = columns.EnumerateArray().Select(column =>
            column.ValueKind == JsonValueKind.Object && column.TryGetProperty("field", out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString() : null).ToArray();
        if (fields.Length > 200 || fields.Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            fields.Any(field => field == null || !Regex.IsMatch(field, "^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)))
            throw new ArgumentException("Ambiguous sheet columns.");
        // The print parser supports legacy label-based fallback. In a masked
        // envelope that fallback could copy a masked field into another column.
        // Require explicit canonical field keys for every column in every row.
        foreach (var rawRow in rawRows.EnumerateArray())
        {
            if (rawRow.ValueKind != JsonValueKind.Object ||
                fields.Any(field => !rawRow.TryGetProperty(field!, out _)))
                throw new ArgumentException("Masked sheet requires canonical field mapping.");
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mask in masked.EnumerateObject())
        {
            var row = Array.IndexOf(ids, mask.Name);
            if (row < 0 || !seen.Add(mask.Name) || mask.Value.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("Invalid sheet mask mapping.");
            var fieldNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in mask.Value.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not string field ||
                    !fieldNames.Add(field))
                    throw new ArgumentException("Invalid masked field.");
                var col = Array.IndexOf(fields, field);
                if (col < 0 || row >= rows.Length || col >= rows[row].Length)
                    throw new ArgumentException("Masked field cannot be mapped.");
                rows[row][col] = string.Empty;
            }
        }
        return parsed with { Rows = rows, Masked = false };
    }
}
