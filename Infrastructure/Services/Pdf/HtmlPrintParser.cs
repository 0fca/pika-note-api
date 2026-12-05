using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html;
using AngleSharp.Html.Parser;
using AngleSharp.Text;
using PdfSharp.Drawing;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

internal sealed record PrintRun(string Text, XFontStyleEx Style = XFontStyleEx.Regular);
internal sealed record PrintBlock(IReadOnlyList<PrintRun> Runs, double Size = 11, int Indent = 0);
internal sealed record HtmlPrintContent(IReadOnlyList<PrintBlock> Blocks, bool Masked);

internal static class HtmlPrintParser
{
    private static readonly HashSet<string> Dropped = new(StringComparer.Ordinal)
    {
        "script", "style", "img", "iframe", "object", "embed", "svg", "math", "template",
        "link", "meta", "head", "button", "audio", "video", "canvas", "source"
    };
    private static readonly HashSet<string> Blocks = new(StringComparer.Ordinal)
    {
        "p", "div", "section", "article", "blockquote", "pre", "table", "tr", "h1", "h2", "h3", "h4", "h5", "h6"
    };

    internal static HtmlPrintContent Parse(string content)
    {
        var html = Unwrap(content);
        // Check the tokenizer stream before DOM construction, because an HTML parser can
        // otherwise expend unbounded effort repairing adversarial deeply nested markup.
        using var source = new TextSource(html);
        var tokens = new HtmlTokenizer(source, HtmlEntityProvider.Resolver);
        var openTags = new List<string>();
        var count = 0;
        while (true)
        {
            var token = tokens.Get();
            if (++count > 100_000) throw new ArgumentException("HTML has too many tokens.");
            if (token.Type == HtmlTokenType.EndOfFile) break;
            if (token.Type == HtmlTokenType.StartTag)
            {
                var name = token.Name;
                if (name is not ("area" or "base" or "br" or "col" or "embed" or "hr" or "img" or "input" or "link" or "meta" or "param" or "source" or "track" or "wbr"))
                {
                    openTags.Add(name);
                    if (openTags.Count > 64) throw new ArgumentException("HTML nesting exceeds the limit.");
                }
            }
            else if (token.Type == HtmlTokenType.EndTag)
            {
                var matching = openTags.LastIndexOf(token.Name);
                if (matching >= 0) openTags.RemoveRange(matching, openTags.Count - matching);
            }
        }
        var parser = new HtmlParser(new HtmlParserOptions { IsScripting = false });
        using var document = parser.ParseDocument(html);
        var blocks = new List<PrintBlock>();
        var runs = new List<PrintRun>();
        var masked = false;
        var nodes = 0;
        double size = 11;
        var indent = 0;

        void Flush()
        {
            if (runs.Count == 0) return;
            if (blocks.Count >= 20_000) throw new ArgumentException("HTML has too many printable blocks.");
            blocks.Add(new PrintBlock(runs.ToArray(), size, indent));
            runs.Clear();
        }

        void Add(string text, XFontStyleEx style)
        {
            if (text.Length != 0) runs.Add(new PrintRun(text, style));
        }

        void Walk(INode node, XFontStyleEx style, int level, int listDepth = 0, bool ordered = false, int ordinal = 1)
        {
            if (level > 64 || ++nodes > 100_000) throw new ArgumentException("HTML structure exceeds the limit.");
            if (node is IText text)
            {
                Add(text.Data.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' '), style);
                return;
            }
            if (node is not IElement element) return;
            var tag = element.LocalName;
            if (Dropped.Contains(tag) || element.HasAttribute("data-pika-runtime")) return;
            if (element.HasAttribute("data-pika-mask")) masked = true;
            if (tag == "input")
            {
                var type = element.GetAttribute("type")?.ToLowerInvariant();
                if (type == "password") masked = true;
                if (type == "checkbox") Add(element.HasAttribute("checked") ? "[x] " : "[ ] ", style);
                else if (type is "password" or "text" || element.Closest("[data-pika-mask]") is not null)
                    Add(element.GetAttribute("value") ?? "", style);
                return;
            }
            if (tag is "br" or "hr") { Add("\n", style); return; }
            if (tag is "ul" or "ol")
            {
                Flush();
                var index = 1;
                if (tag == "ol" && int.TryParse(element.GetAttribute("start"), out var start)) index = Math.Clamp(start, -99999, 99999);
                foreach (var child in element.ChildNodes)
                    Walk(child, style, level + 1, listDepth + 1, tag == "ol", child is IElement { LocalName: "li" } ? index++ : index);
                Flush();
                return;
            }
            var block = Blocks.Contains(tag) || tag == "li";
            var oldSize = size;
            var oldIndent = indent;
            if (block) Flush();
            if (tag.Length == 2 && tag[0] == 'h' && tag[1] is >= '1' and <= '6')
            {
                size = new double[] { 22, 19, 16, 14, 12, 11 }[tag[1] - '1'];
                style |= XFontStyleEx.Bold;
            }
            if (tag == "li")
            {
                indent = Math.Min(12, Math.Max(0, listDepth - 1));
                if (!element.HasAttribute("data-pika-item"))
                    Add(ordered ? $"{ordinal}. " : "• ", style);
            }
            if (tag is "b" or "strong") style |= XFontStyleEx.Bold;
            if (tag is "i" or "em") style |= XFontStyleEx.Italic;
            if (tag == "u") style |= XFontStyleEx.Underline;
            if (tag is "s" or "strike" or "del") style |= XFontStyleEx.Strikeout;
            style = InlineStyle(element.GetAttribute("style"), style);
            foreach (var child in element.ChildNodes) Walk(child, style, level + 1, listDepth, ordered, ordinal);
            if (tag is "td" or "th") Add("  ", style);
            if (block)
            {
                Flush();
                size = oldSize;
                indent = oldIndent;
            }
        }

        foreach (var child in document.Body!.ChildNodes) Walk(child, XFontStyleEx.Regular, 0);
        Flush();
        return new HtmlPrintContent(blocks, masked);
    }

    private static XFontStyleEx InlineStyle(string? declarations, XFontStyleEx style)
    {
        // Literal formatting declarations only. Never invoke a CSS parser, evaluate
        // selectors, follow URLs, or honor positioning, visibility, sizes, or colors.
        foreach (var declaration in (declarations ?? "").Split(';'))
        {
            var pair = declaration.Split(':', 2);
            if (pair.Length != 2) continue;
            var property = pair[0].Trim().ToLowerInvariant();
            var value = pair[1].Trim().ToLowerInvariant();
            if (property == "font-weight" && (value == "bold" || value is "600" or "700" or "800" or "900")) style |= XFontStyleEx.Bold;
            if (property == "font-style" && value is "italic" or "oblique") style |= XFontStyleEx.Italic;
            if (property is "text-decoration" or "text-decoration-line")
                foreach (var decoration in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (decoration == "underline") style |= XFontStyleEx.Underline;
                    if (decoration == "line-through") style |= XFontStyleEx.Strikeout;
                }
        }
        return style;
    }

    private static string Unwrap(string content)
    {
        var trimmed = content.TrimStart();
        if (!trimmed.StartsWith('{')) return content;
        try
        {
            using var wrapper = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 16 });
            if (wrapper.RootElement.ValueKind == JsonValueKind.Object &&
                wrapper.RootElement.TryGetProperty("content", out var inner) && inner.ValueKind == JsonValueKind.String)
                return inner.GetString()!;
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("Malformed wrapped note content.", nameof(content), exception);
        }
        return content;
    }
}
