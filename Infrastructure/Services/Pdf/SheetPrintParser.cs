using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

internal sealed record SheetPrintContent(string[] Headers, string[][] Rows, bool Masked);

internal static class SheetPrintParser
{
    private sealed record Column(string Field, string Label, string SourceField, string SourceLabel);
    internal const int MaximumRows = 2000;
    internal const int MaximumColumns = 200;

    internal static SheetPrintContent Parse(string content)
    {
        var current = content;
        var masked = false;
        for (var depth = 0; depth < 10; depth++)
        {
            var trimmed = current.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (trimmed.Length == 0) return Finish(new[] { "Column 1" }, Array.Empty<string[]>(), masked);
            JsonDocument json;
            try { json = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 32 }); }
            catch (JsonException exception)
            {
                if (trimmed.StartsWith('{') || trimmed.StartsWith('[') || trimmed.StartsWith('"'))
                    throw new ArgumentException("Malformed sheet JSON.", nameof(content), exception);
                return FromMatrix(ParseCsv(trimmed), masked);
            }
            using (json)
            {
                var root = json.RootElement;
                if (root.ValueKind == JsonValueKind.String)
                {
                    current = root.GetString()!;
                    continue;
                }
                if (root.ValueKind == JsonValueKind.Array) return FromArray(root, masked);
                if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("Unsupported sheet payload.");
                if (root.TryGetProperty("presentation", out var presentation) &&
                    presentation.ValueKind == JsonValueKind.Object &&
                    presentation.TryGetProperty("maskedCells", out var masks) &&
                    masks.ValueKind == JsonValueKind.Object)
                    masked |= masks.EnumerateObject().Any(pair => pair.Value.ValueKind == JsonValueKind.Array && pair.Value.GetArrayLength() > 0);

                // Saved legacy envelopes contain a JSON string in content. Mirror the
                // editor's unwrap order, retaining mask warnings conservatively.
                var hasInner = root.TryGetProperty("content", out var inner) && inner.ValueKind == JsonValueKind.String;
                if (hasInner && IsJson(inner.GetString()!))
                {
                    current = inner.GetString()!;
                    continue;
                }
                if (root.TryGetProperty("columns", out var columns) && root.TryGetProperty("rows", out var rows))
                    return FromStructured(columns, rows, masked);
                if (root.TryGetProperty("rows", out rows)) return FromArray(rows, masked);
                if (root.TryGetProperty("csv", out var csv) && csv.ValueKind == JsonValueKind.String)
                    return FromMatrix(ParseCsv(csv.GetString()!), masked);
                if (hasInner)
                {
                    current = inner.GetString()!;
                    continue;
                }
                throw new ArgumentException("Unsupported sheet object.");
            }
        }
        throw new ArgumentException("Sheet wrappers exceed the nesting limit.");
    }

    private static SheetPrintContent FromStructured(JsonElement columns, JsonElement rows, bool masked)
    {
        RequireArray(columns, MaximumColumns, "columns");
        RequireArray(rows, MaximumRows, "rows");
        var usedFields = new HashSet<string>(StringComparer.Ordinal);
        var usedLabels = new HashSet<string>(StringComparer.Ordinal);
        var definitions = new List<Column>();
        var count = columns.GetArrayLength() == 0 ? 20 : columns.GetArrayLength();
        for (var index = 0; index < count; index++)
        {
            var sourceField = "";
            var sourceLabel = "";
            if (columns.GetArrayLength() != 0)
            {
                var column = columns[index];
                // Structured columns are objects in the editor; tolerate old string labels.
                if (column.ValueKind == JsonValueKind.String) sourceLabel = column.GetString()!;
                else if (column.ValueKind == JsonValueKind.Object)
                {
                    sourceField = PropertyText(column, "field") ?? "";
                    sourceLabel = PropertyText(column, "label") ?? PropertyText(column, "name") ?? sourceField;
                }
                else throw new ArgumentException("Invalid sheet column.");
            }
            var label = Unique(string.IsNullOrWhiteSpace(sourceLabel) ? $"Column {index + 1}" : sourceLabel.Trim(), usedLabels, " ");
            var field = Unique(Regex.IsMatch(sourceField, @"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)
                ? sourceField : $"column_{index + 1}", usedFields, "_");
            definitions.Add(new Column(field, label, sourceField.Trim(), sourceLabel.Trim()));
        }
        var data = new List<string[]>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) throw new ArgumentException("Invalid sheet row.");
            data.Add(definitions.Select(column => CellText(row, column)).ToArray());
        }
        return Finish(definitions.Select(column => column.Label).ToArray(), data.ToArray(), masked);
    }

    private static SheetPrintContent FromArray(JsonElement rows, bool masked)
    {
        // A matrix contains one header record in addition to the data rows.
        RequireArray(rows, MaximumRows + 1, "rows");
        if (rows.GetArrayLength() == 0) return Finish(new[] { "Column 1" }, Array.Empty<string[]>(), masked);
        if (rows.EnumerateArray().All(row => row.ValueKind == JsonValueKind.Array))
        {
            var matrix = new List<string[]>();
            foreach (var row in rows.EnumerateArray())
            {
                RequireArray(row, MaximumColumns, "columns");
                matrix.Add(row.EnumerateArray().Select(ValueText).ToArray());
            }
            return FromMatrix(matrix, masked);
        }
        if (!rows.EnumerateArray().All(row => row.ValueKind == JsonValueKind.Object))
            throw new ArgumentException("Sheet arrays must contain records or a matrix.");
        if (rows.GetArrayLength() > MaximumRows) throw new ArgumentException("Sheet exceeds 2000 rows.");
        var headers = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
            foreach (var property in row.EnumerateObject())
                if (!property.Name.StartsWith('$') && seen.Add(property.Name))
                {
                    headers.Add(property.Name);
                    if (headers.Count > MaximumColumns) throw new ArgumentException("Sheet exceeds 200 columns.");
                }
        if (headers.Count == 0) headers.Add("Column 1");
        return Finish(Labels(headers), rows.EnumerateArray()
            .Select(row => headers.Select(header => PropertyText(row, header) ?? "").ToArray()).ToArray(), masked);
    }

    private static SheetPrintContent FromMatrix(List<string[]> matrix, bool masked)
    {
        if (matrix.Count == 0) return Finish(new[] { "Column 1" }, Array.Empty<string[]>(), masked);
        var width = Math.Max(1, matrix.Max(row => row.Length));
        if (width > MaximumColumns || matrix.Count > MaximumRows + 1) throw new ArgumentException("Sheet dimensions exceed the limit.");
        var headers = Labels(Enumerable.Range(0, width).Select(i => i < matrix[0].Length ? matrix[0][i] : ""));
        return Finish(headers, matrix.Skip(1).Where(row => row.Any(cell => !string.IsNullOrWhiteSpace(cell)))
            .Select(row => Enumerable.Range(0, width).Select(i => i < row.Length ? row[i] : "").ToArray()).ToArray(), masked);
    }

    private static SheetPrintContent Finish(string[] headers, string[][] rows, bool masked)
    {
        var lastRow = rows.Length - 1;
        while (lastRow >= 0 && rows[lastRow].All(string.IsNullOrWhiteSpace)) lastRow--;
        var lastColumn = headers.Length - 1;
        while (lastColumn > 0 && headers[lastColumn] == $"Column {lastColumn + 1}" &&
               !rows.Take(lastRow + 1).Any(row => !string.IsNullOrWhiteSpace(row[lastColumn])))
            lastColumn--;
        return new SheetPrintContent(headers.Take(lastColumn + 1).ToArray(),
            rows.Take(lastRow + 1).Select(row => row.Take(lastColumn + 1).ToArray()).ToArray(), masked);
    }

    private static List<string[]> ParseCsv(string text)
    {
        text = text.TrimStart('\uFEFF');
        var sample = string.Join("\n", text.Split('\n').Take(5));
        var delimiter = new[] { ',', ';', '\t', ':' }.OrderByDescending(candidate => CountDelimiter(sample, candidate)).First();
        var records = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        void PushField()
        {
            row.Add(field.ToString());
            field.Clear();
            if (row.Count > MaximumColumns) throw new ArgumentException("Sheet exceeds 200 columns.");
        }
        void PushRow()
        {
            PushField();
            if (row.Any(cell => !string.IsNullOrWhiteSpace(cell))) records.Add(row.ToArray());
            row.Clear();
            if (records.Count > MaximumRows + 1) throw new ArgumentException("Sheet exceeds 2000 rows.");
        }
        for (var index = 0; index < text.Length; index++)
        {
            var ch = text[index];
            if (ch == '"')
            {
                if (quoted && index + 1 < text.Length && text[index + 1] == '"') { field.Append('"'); index++; }
                else quoted = !quoted;
            }
            else if (!quoted && ch == delimiter) PushField();
            else if (!quoted && ch is '\r' or '\n')
            {
                if (ch == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
                PushRow();
            }
            else field.Append(ch);
        }
        if (quoted) throw new ArgumentException("Unterminated quoted CSV value.");
        PushRow();
        return records;
    }

    private static int CountDelimiter(string text, char delimiter)
    {
        var quoted = false;
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                if (quoted && i + 1 < text.Length && text[i + 1] == '"') i++;
                else quoted = !quoted;
            }
            else if (!quoted && text[i] == delimiter) count++;
        }
        return count;
    }

    private static string[] Labels(IEnumerable<string> headers)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return headers.Select((value, i) => Unique(string.IsNullOrWhiteSpace(value) ? $"Column {i + 1}" : value.Trim(), seen, " ")).ToArray();
    }

    private static string Unique(string basis, HashSet<string> seen, string separator)
    {
        var result = basis;
        for (var index = 2; !seen.Add(result); index++) result = $"{basis}{separator}{index}";
        return result;
    }

    private static string? PropertyText(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            ? ValueText(value) : null;

    private static string CellText(JsonElement row, Column column)
    {
        foreach (var field in new[] { column.Field, column.SourceField, column.SourceLabel })
            if (row.TryGetProperty(field, out var value)) return ValueText(value);
        return "";
    }

    private static bool IsJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
            return document.RootElement.ValueKind != JsonValueKind.Null;
        }
        catch (JsonException) { return false; }
    }

    private static string ValueText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Null => "",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.Object => "[object Object]",
        JsonValueKind.Array => string.Join(",", value.EnumerateArray().Select(ValueText)),
        _ => ""
    };

    private static void RequireArray(JsonElement element, int maximum, string name)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() > maximum)
            throw new ArgumentException($"Sheet {name} are invalid or exceed the limit.");
    }
}
