using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html;
using AngleSharp.Html.Parser;
using AngleSharp.Html.Parser.Tokens;
using AngleSharp.Text;
using Microsoft.Extensions.Options;
using PikaNoteAPI.Domain.Contract;
using PikaNoteAPI.Infrastructure.Services.Pdf;

namespace PikaNoteAPI.Infrastructure.Services.NoteAsk;

public sealed class NoteAskExtractor : INoteAskExtractor
{
    private const int ByteLimit = 1024 * 1024;
    private const int MaximumNodes = 100_000;
    private const int MaximumCells = 20_000;
    private readonly int maximumBytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly HashSet<string> VoidTags = new(StringComparer.Ordinal)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
    };
    private static readonly HashSet<string> DroppedTags = new(StringComparer.Ordinal)
    {
        "script", "style", "img", "iframe", "object", "embed", "svg", "math", "template",
        "link", "meta", "head", "button", "audio", "video", "canvas", "source", "noscript",
        "input", "select", "textarea"
    };
    private static readonly HashSet<string> BlockTags = new(StringComparer.Ordinal)
    {
        "p", "div", "section", "article", "blockquote", "pre", "table", "tr", "li", "ul", "ol",
        "h1", "h2", "h3", "h4", "h5", "h6", "header", "footer", "main", "dl", "dt", "dd"
    };

    public NoteAskExtractor(IOptions<NoteAskOptions> options) : this(options.Value.MaximumContentBytes) { }

    public NoteAskExtractor() : this(ByteLimit) { }

    public NoteAskExtractor(int maximumContentBytes)
    {
        if (maximumContentBytes is < 1 or > ByteLimit)
            throw new ArgumentOutOfRangeException(nameof(maximumContentBytes));
        maximumBytes = maximumContentBytes;
    }

    public NoteAskExtraction Extract(string content, string type)
    {
        if (type is not ("note" or "sheet")) return Excluded("unsupported");
        if (content is null) return Excluded("invalid_content");
        try
        {
            if (content.Length > maximumBytes || StrictUtf8.GetByteCount(content) > maximumBytes)
                return Excluded("content_limit");
            var budget = new ScanBudget();
            string text;
            if (type == "sheet")
            {
                // Reuse the editor-compatible data interpretation, never its PDF mask policy.
                var sheet = NoteAskSheetSanitizer.Sanitize(content);
                if ((long)(sheet.Rows.Length + 1) * sheet.Headers.Length > MaximumCells)
                    return Excluded("structure_limit");
                // CSV quoting can hide a password attribute from the outer tokenizer.
                // Inspect decoded fields as well, before emitting any part of the sheet.
                foreach (var cell in sheet.Headers.Concat(sheet.Rows.SelectMany(row => row)))
                {
                    if (cell.Contains("data-pika-mask", StringComparison.OrdinalIgnoreCase) ||
                        Regex.IsMatch(cell, @"<input\b[^>]*\btype\s*=\s*(?:""password""|'password'|password\b)",
                            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)))
                        throw new MaskedContentException();
                    ScanContent(cell, 0, budget);
                }
                text = string.Join("\n", new[] { string.Join("\t", sheet.Headers) }
                    .Concat(sheet.Rows.Select(row => string.Join("\t", row))));
            }
            else
            {
                var html = UnwrapHtml(content);
                CheckHtml(html, budget);
                text = HtmlText(html);
            }
            return new NoteAskExtraction(true, null, Chunk(text.Trim()));
        }
        catch (MaskedContentException) { return Excluded("masked"); }
        catch (StructureLimitException) { return Excluded("structure_limit"); }
        catch (EncoderFallbackException) { return Excluded("invalid_content"); }
        catch (ArgumentException) { return Excluded("invalid_content"); }
        catch (JsonException) { return Excluded("invalid_content"); }
        catch (InvalidOperationException) { return Excluded("invalid_content"); }
    }

    private static NoteAskExtraction Excluded(string reason) => new(false, reason, Array.Empty<string>());

    private sealed class ScanBudget
    {
        public int Nodes;
        public long Characters;
    }

    private sealed class MaskedContentException : Exception { }
    private sealed class StructureLimitException : Exception { }

    private static void ScanContent(string content, int depth, ScanBudget budget)
    {
        if (depth > 16 || (budget.Characters += content.Length) > 4L * ByteLimit)
            throw new StructureLimitException();
        var trimmed = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (trimmed.Length > 0 && trimmed[0] is '{' or '[' or '"')
        {
            JsonDocument? json = null;
            try { json = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 32 }); }
            catch (JsonException)
            {
                // A cell can contain literal JSON-like text; the actual payload parser
                // still rejects malformed envelopes.
            }
            if (json is not null)
            {
                using (json) ScanJson(json.RootElement, depth + 1, budget);
                return;
            }
        }
        if (content.Contains('<')) CheckHtml(content, budget);
    }

    private static void ScanJson(JsonElement element, int depth, ScanBudget budget)
    {
        if (depth > 48 || ++budget.Nodes > MaximumNodes) throw new StructureLimitException();
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Name.Equals("data-pika-mask", StringComparison.OrdinalIgnoreCase)
                        || (property.Name.Equals("maskedCells", StringComparison.OrdinalIgnoreCase) && HasMask(property.Value))
                        || (property.Name.Equals("password", StringComparison.OrdinalIgnoreCase) && HasMask(property.Value))
                        || (property.Name.Equals("type", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind == JsonValueKind.String
                            && property.Value.GetString()!.Equals("password", StringComparison.OrdinalIgnoreCase)))
                        throw new MaskedContentException();
                    ScanJson(property.Value, depth + 1, budget);
                }
                break;
            case JsonValueKind.Array:
                foreach (var child in element.EnumerateArray()) ScanJson(child, depth + 1, budget);
                break;
            case JsonValueKind.String:
                ScanContent(element.GetString()!, depth > 16 ? 17 : depth, budget);
                break;
        }
    }

    private static bool HasMask(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.String => !string.IsNullOrEmpty(value.GetString()),
        JsonValueKind.Array => value.GetArrayLength() != 0,
        JsonValueKind.Object => value.EnumerateObject().Any(property => HasMask(property.Value)),
        _ => true
    };

    private static void CheckHtml(string html, ScanBudget budget)
    {
        using var source = new TextSource(html);
        var tokenizer = new HtmlTokenizer(source, HtmlEntityProvider.Resolver);
        var open = new List<string>();
        while (true)
        {
            var token = tokenizer.Get();
            if (++budget.Nodes > MaximumNodes) throw new StructureLimitException();
            if (token.Type == HtmlTokenType.EndOfFile) break;
            if (token.Type == HtmlTokenType.StartTag)
            {
                if (!VoidTags.Contains(token.Name))
                {
                    open.Add(token.Name);
                    if (open.Count > 64) throw new StructureLimitException();
                }
            }
            else if (token.Type == HtmlTokenType.EndTag)
            {
                var index = open.LastIndexOf(token.Name);
                if (index >= 0) open.RemoveRange(index, open.Count - index);
            }
        }
    }

    private static string UnwrapHtml(string content)
    {
        for (var depth = 0; depth < 16; depth++)
        {
            var trimmed = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (trimmed.Length == 0 || trimmed[0] is not ('{' or '[' or '"')) return content;
            using var json = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 32 });
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.String) content = root.GetString()!;
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("content", out var inner)
                     && inner.ValueKind == JsonValueKind.String) content = inner.GetString()!;
            else throw new ArgumentException("Unsupported note envelope.");
        }
        throw new StructureLimitException();
    }

    private static string HtmlText(string html)
    {
        using var document = new HtmlParser(new HtmlParserOptions { IsScripting = false }).ParseDocument(html);
        if (html.Contains("data-pika-mask", StringComparison.OrdinalIgnoreCase) &&
            !document.All.Any(element => element.HasAttribute("data-pika-mask")))
            throw new ArgumentException("Unparseable masked HTML.");
        var text = new StringBuilder();
        var nodes = 0;
        void Break()
        {
            if (text.Length > 0 && text[^1] != '\n') text.Append('\n');
        }
        void Walk(INode node, int depth, bool code)
        {
            if (++nodes > MaximumNodes || depth > 64) throw new StructureLimitException();
            if (node is IText value)
            {
                if (code) text.Append(value.Data);
                else
                    foreach (var ch in value.Data)
                    {
                        if (!char.IsWhiteSpace(ch)) text.Append(ch);
                        else if (text.Length > 0 && !char.IsWhiteSpace(text[^1])) text.Append(' ');
                    }
                return;
            }
            if (node is not IElement element) return;
            var tag = element.LocalName;
            if (element.HasAttribute("data-pika-mask") || DroppedTags.Contains(tag) || element.HasAttribute("data-pika-runtime")
                || element.HasAttribute("hidden") || element.GetAttribute("aria-hidden") == "true") return;
            if (tag is "br" or "hr") { Break(); return; }
            var block = BlockTags.Contains(tag);
            if (block) Break();
            if (tag == "li") text.Append("• ");
            foreach (var child in element.ChildNodes) Walk(child, depth + 1, code || tag is "pre" or "code");
            if (tag is "td" or "th") text.Append('\t');
            if (block) Break();
        }
        foreach (var child in document.Body!.ChildNodes) Walk(child, 0, false);
        return text.ToString();
    }

    private static IReadOnlyList<string> Chunk(string text)
    {
        if (text.Length == 0) return Array.Empty<string>();
        var boundaries = StringInfo.ParseCombiningCharacters(text).Append(text.Length).ToArray();
        int Floor(int offset)
        {
            var index = Array.BinarySearch(boundaries, offset);
            return boundaries[index >= 0 ? index : ~index - 1];
        }
        for (var i = 1; i < boundaries.Length; i++)
            if (boundaries[i] - boundaries[i - 1] > 1200) throw new StructureLimitException();
        var chunks = new List<string>();
        var start = 0;
        while (start < text.Length)
        {
            var end = Floor(Math.Min(text.Length, start + 1000));
            if (end == start) end = boundaries[Array.BinarySearch(boundaries, start) + 1];
            if (end < text.Length)
                for (var i = end - 1; i >= Math.Max(start + 600, end - 200); i--)
                    if (char.IsWhiteSpace(text[i])) { end = Floor(i + 1); break; }
            chunks.Add(text[start..end]);
            if (end == text.Length) break;
            var next = Floor(end - 175);
            if (next > start && next > 0 && !char.IsWhiteSpace(text[next - 1]))
                for (var i = next - 1; i >= Math.Max(start + 1, next - 40); i--)
                    if (char.IsWhiteSpace(text[i])) { next = Floor(i + 1); break; }
            start = next > start ? next : end;
            if (chunks.Count > 2048) throw new StructureLimitException();
        }
        return chunks;
    }
}
