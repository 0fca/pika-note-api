using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PikaNoteAPI.Infrastructure.Services.Pdf;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Xunit;

namespace PikaNoteAPI.Tests;

public sealed class PdfNoteRendererTests
{
    private readonly PdfNoteRenderer renderer = new();

    [Fact]
    public async Task LinuxPdfContainsSelectableUnicodeFourFontFacesAndRealDecorations()
    {
        var source = new PdfRenderDocument("Zażółć Привіт", """
            <h1>Heading</h1>
            <p>Regular <b>Bold</b> <i>Italic</i> <b><i>Both</i></b> <u>underlined</u> <s>struck</s>
            Zażółć gęślą jaźń Україна ї є ґ</p>
            <ol start="3"><li>Outer<ul><li>Nested</li></ul></li><li>Next</li></ol>
            <ul data-pika-checklist="1"><li data-pika-item="1"><span data-pika-control="1">
            <input type="checkbox" checked></span><span data-pika-label="1">Done</span></li></ul>
            <p><span data-pika-mask="1"><input type="password" value="plaintext-secret"></span></p>
            """, "note");
        Assert.True(renderer.ContainsMaskedContent(source));
        using var buffer = new MemoryStream();
        await renderer.RenderAsync(source, buffer);
        Assert.True(buffer.CanWrite);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(buffer.ToArray()));
        using var pdf = Open(buffer);
        Assert.Single(pdf.Pages);
        var text = Text(pdf.Pages[0]);
        Assert.Contains("Zażółć Привіт", text);
        Assert.Contains("Zażółć gęślą jaźń Україна ї є ґ", text);
        Assert.Contains("3. Outer", text);
        Assert.Contains("• Nested", text);
        Assert.Contains("4. Next", text);
        Assert.Contains("[x]", text);
        Assert.Contains("Done", text);
        Assert.Contains("plaintext-secret", text);
        Assert.Null(pdf.Internals.Catalog.Elements["/AcroForm"]);
        Assert.True(pdf.Pages[0].Height.Point > pdf.Pages[0].Width.Point);
        var fonts = Fonts(pdf.Pages[0]).Values.Select(font => font.Elements.GetName("/BaseFont")).ToArray();
        Assert.Contains(fonts, font => font.EndsWith("Liberation Sans", StringComparison.Ordinal));
        Assert.Contains(fonts, font => font.EndsWith(",Bold", StringComparison.Ordinal));
        Assert.Contains(fonts, font => font.EndsWith(",Italic", StringComparison.Ordinal));
        Assert.Contains(fonts, font => font.EndsWith(",BoldItalic", StringComparison.Ordinal));
        var operations = Operations(pdf.Pages[0]);
        Assert.Contains("22 Tf", operations);
        // PDFsharp implements both decorations as filled, thin rectangles, not
        // combining glyphs. This would fail if strikeout were silently discarded.
        Assert.Equal(2, Regex.Matches(operations, @"[\d.]+ [\d.]+ [\d.]+ [\d.]+ re\s+f").Count);
        Assert.DoesNotContain("System.Drawing.Common", string.Join(";", typeof(PdfNoteRenderer).Assembly.GetReferencedAssemblies().Select(a => a.Name)));
    }

    [Fact]
    public async Task StrikethroughIsDrawnAboveBaselineAndUnderlineBelowIt()
    {
        using var buffer = new MemoryStream();
        await renderer.RenderAsync(new PdfRenderDocument("", "<p><s>strike</s> <u>underline</u></p>", "note"), buffer);
        using var pdf = Open(buffer);
        var rectangles = Regex.Matches(Operations(pdf.Pages[0]), @"([\d.]+) ([\d.]+) ([\d.]+) ([\d.]+) re\s+f");
        Assert.Equal(2, rectangles.Count);
        var strikeY = double.Parse(rectangles[0].Groups[2].Value, CultureInfo.InvariantCulture);
        var underlineY = double.Parse(rectangles[1].Groups[2].Value, CultureInfo.InvariantCulture);
        Assert.True(strikeY > underlineY);
        Assert.Contains("strike underline", Text(pdf.Pages[0]));
    }

    [Fact]
    public async Task LiteralInlineFormattingIsAllowlistedWithoutEvaluatingOtherCss()
    {
        using var buffer = new MemoryStream();
        await renderer.RenderAsync(new PdfRenderDocument("", """
            <p><span style="font-weight:700;font-style:italic;text-decoration:underline line-through;font-size:99999px;color:red;background:url(file:///etc/passwd)">Formatted</span></p>
            """, "note"), buffer);
        using var pdf = Open(buffer);
        Assert.Contains("Formatted", Text(pdf.Pages[0]));
        Assert.Contains(Fonts(pdf.Pages[0]).Values, font => font.Elements.GetName("/BaseFont").EndsWith(",BoldItalic", StringComparison.Ordinal));
        Assert.Equal(2, Regex.Matches(Operations(pdf.Pages[0]), @"[\d.]+ [\d.]+ [\d.]+ [\d.]+ re\s+f").Count);
        Assert.DoesNotContain("99999", Operations(pdf.Pages[0]));
        Assert.Single(pdf.Pages);
    }

    [Fact]
    public async Task TrailingPaddingIsRemovedButInternalBlankRowsAndNamedEmptyColumnsRemain()
    {
        var columns = Enumerable.Range(1, 20).Select(i => new { field = $"c{i}", label = i == 2 ? "Meaningful header" : $"Column {i}" });
        var content = JsonSerializer.Serialize(new
        {
            columns,
            rows = new[] { new { c1 = "First" }, new { c1 = "" }, new { c1 = "Last" }, new { c1 = "" }, new { c1 = "" } }
        });
        using var buffer = new MemoryStream();
        await renderer.RenderAsync(new PdfRenderDocument("", content, "sheet"), buffer);
        using var pdf = Open(buffer);
        Assert.Single(pdf.Pages);
        var text = Text(pdf.Pages[0]);
        Assert.Contains("Meaningful header", text);
        Assert.DoesNotContain("Column 3", text);
        Assert.Contains("First", text);
        Assert.Contains("Last", text);
        Assert.Equal(8, Regex.Matches(Operations(pdf.Pages[0]), @"\bre\b").Count); // Two columns, header + three rows.
    }

    [Fact]
    public async Task SheetsUseBandsRepeatHeadersAndSplitTallCellsWithoutLosingTheirEnd()
    {
        var columns = Enumerable.Range(1, 20).Select(i => new { field = $"column_{i}", label = $"Column {i}" }).ToArray();
        var first = Enumerable.Range(1, 20).ToDictionary(i => $"column_{i}", _ => "");
        first["column_1"] = "BEGIN " + string.Concat(Enumerable.Repeat("readable ", 1300)) + "END";
        first["column_8"] = "LAST-BAND";
        var empty = Enumerable.Range(1, 20).ToDictionary(i => $"column_{i}", _ => "");
        var final = new Dictionary<string, string>(empty) { ["column_1"] = "FINAL-ROW", ["column_8"] = "FINAL-CELL" };
        var source = new PdfRenderDocument("Sheet title", JsonSerializer.Serialize(new
        {
            columns,
            rows = new[] { first, empty, final, empty, empty },
            presentation = new { version = 1, rowIds = new[] { "row-a", "row-b", "row-c" }, maskedCells = new Dictionary<string, string[]> { ["row-a"] = ["column_8"] } }
        }), "sheet");
        Assert.True(renderer.ContainsMaskedContent(source));
        using var buffer = new MemoryStream();
        await renderer.RenderAsync(source, buffer);
        using var pdf = Open(buffer);
        Assert.True(pdf.PageCount >= 4);
        var pages = pdf.Pages.Cast<PdfPage>().Select(Text).ToArray();
        var all = string.Concat(pages);
        Assert.Contains("Sheet title", all);
        Assert.Contains("Columns 1–6 / 8", all);
        Assert.Contains("Columns 7–8 / 8", all);
        Assert.DoesNotContain("Column 9", all);
        Assert.Contains("BEGIN", all);
        Assert.Contains("END", all);
        Assert.Contains("LAST-BAND", all);
        Assert.Contains("FINAL-ROW", all);
        Assert.Contains("FINAL-CELL", all);
        Assert.Equal(1300, Regex.Matches(all, "readable").Count);
        Assert.True(pages.Count(page => page.Contains("Column 1", StringComparison.Ordinal)) > 1);
        Assert.All(pdf.Pages.Cast<PdfPage>(), page => Assert.True(page.Width.Point > page.Height.Point));
    }

    [Theory]
    [InlineData("""[{"Name":"Alice","$id":"do-not-print"},{"Name":"Bob","Other":"Second"}]""", "Alice", "Second")]
    [InlineData("""[["Name","Name"],["Alice","Second"]]""", "Name 2", "Second")]
    [InlineData("""{"rows":[{"Name":"Alice","Other":"Second"}]}""", "Alice", "Second")]
    [InlineData("""{"columns":[{"field":"bad-field","label":"Name"},{"field":"other","label":"Other"}],"rows":[{"bad-field":"Alice","Other":"Second"}]}""", "Alice", "Second")]
    [InlineData("Name;Other\n\"Alice; quoted\";Second", "Alice; quoted", "Second")]
    [InlineData("Name\tOther\nAlice\t\"Second\nline\"", "Alice", "Second")]
    [InlineData("""{"csv":"Name,Other\nAlice,Second"}""", "Alice", "Second")]
    [InlineData("""{"content":"{\"content\":\"[[\\\"Name\\\",\\\"Other\\\"],[\\\"Alice\\\",\\\"Second\\\"]]\"}"}""", "Alice", "Second")]
    public async Task LegacySheetsKeepValuesAndHeaders(string content, string expected, string second)
    {
        using var buffer = new MemoryStream();
        await renderer.RenderAsync(new PdfRenderDocument("Legacy", content, "sheet"), buffer);
        using var pdf = Open(buffer);
        var text = string.Concat(pdf.Pages.Cast<PdfPage>().Select(Text));
        Assert.Contains(expected, text);
        Assert.Contains(second, text);
        Assert.DoesNotContain("do-not-print", text);
    }

    [Fact]
    public async Task LargeHeadersAreNotClippedWhenContinuationHeadersAreCompacted()
    {
        var header = "HEADERBEGIN " + string.Concat(Enumerable.Repeat("heading ", 900)) + "HEADEREND";
        var content = JsonSerializer.Serialize(new { columns = new[] { new { field = "a", label = header } }, rows = new[] { new { a = "VALUE" } } });
        using var buffer = new MemoryStream();
        await renderer.RenderAsync(new PdfRenderDocument("Long header", content, "sheet"), buffer);
        using var pdf = Open(buffer);
        var text = string.Concat(pdf.Pages.Cast<PdfPage>().Select(Text));
        Assert.Contains("HEADERBEGIN", text);
        Assert.Contains("HEADEREND", text);
        Assert.Contains("VALUE", text);
    }

    [Fact]
    public async Task WrappedHtmlDropsExecutableResourcesAndIgnoresStylesWithoutHidingSavedValues()
    {
        var content = JsonSerializer.Serialize(new { content = """
            <style>STYLE-PAYLOAD</style><script>SCRIPT-PAYLOAD</script>
            <img src="https://invalid.example/never-request"><iframe src="file:///etc/passwd">FRAME-PAYLOAD</iframe>
            <svg><text>SVG-PAYLOAD</text></svg><p style="display:none;background:url(https://invalid.example);font-size:999999px">
            Visible saved text <span data-pika-mask="1"><input TYPE="PASSWORD" value="secret &amp; plaintext"></span></p>
            """ });
        var document = new PdfRenderDocument("Safe", content, "note");
        Assert.True(renderer.ContainsMaskedContent(document));
        using var buffer = new MemoryStream();
        await renderer.RenderAsync(document, buffer);
        using var pdf = Open(buffer);
        var text = Text(pdf.Pages[0]);
        Assert.Contains("Visible saved text", text);
        Assert.Contains("secret & plaintext", text);
        Assert.DoesNotContain("PAYLOAD", text);
        Assert.DoesNotContain("https:", text);
        Assert.Single(pdf.Pages);
        Assert.Null(pdf.Pages[0].Resources.Elements["/XObject"]);
    }

    [Theory]
    [InlineData("<span data-pika-mask=\"1\">hidden</span>", "note", true)]
    [InlineData("<input type=\"password\" value=\"secret\">", "note", true)]
    [InlineData("<p>data-pika-mask password</p><script>password</script>", "note", false)]
    [InlineData("""{"columns":[{"field":"a","label":"A"}],"rows":[{"a":"value"}],"presentation":{"version":1,"rowIds":["row-a"],"maskedCells":{"row-a":["a"]}}}""", "sheet", true)]
    [InlineData("""{"content":"{\"columns\":[{\"field\":\"a\",\"label\":\"A\"}],\"rows\":[{\"a\":\"value\"}],\"presentation\":{\"maskedCells\":{\"row-a\":[\"a\"]}}}"}""", "sheet", true)]
    [InlineData("""{"rows":[{"maskedCells":"ordinary text"}]}""", "sheet", false)]
    public void MaskDetectionUsesParsedContent(string content, string type, bool expected) =>
        Assert.Equal(expected, renderer.ContainsMaskedContent(new PdfRenderDocument("", content, type)));

    [Fact]
    public async Task InputLimitsRejectUtf8OversizeDeepMarkupMalformedAndOversizedSheetsBeforeWriting()
    {
        var oversizedColumns = JsonSerializer.Serialize(new { columns = Enumerable.Range(1, 201).Select(i => new { field = $"c{i}" }), rows = Array.Empty<object>() });
        var oversizedRows = JsonSerializer.Serialize(new { columns = new[] { new { field = "a" } }, rows = Enumerable.Repeat(new { a = "" }, 2001) });
        var cases = new[]
        {
            new PdfRenderDocument("", new string('ї', 1_048_577), "note"),
            new PdfRenderDocument("", string.Concat(Enumerable.Repeat("<div>", 80)) + "deep" + string.Concat(Enumerable.Repeat("</div>", 80)), "note"),
            new PdfRenderDocument("", string.Concat(Enumerable.Repeat("<div></unmatched>", 80)), "note"),
            new PdfRenderDocument("", oversizedColumns, "sheet"),
            new PdfRenderDocument("", oversizedRows, "sheet"),
            new PdfRenderDocument("", "{\"rows\":", "sheet"),
            new PdfRenderDocument("", "A,B\n\"unclosed,value", "sheet"),
            new PdfRenderDocument("", "", "unknown")
        };
        foreach (var document in cases)
        {
            using var output = new MemoryStream();
            await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(document, output));
            Assert.Empty(output.ToArray());
        }
    }

    [Fact]
    public async Task CanceledRenderDoesNotWriteAndLongUnbrokenValuesWrapWithoutClipping()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            renderer.RenderAsync(new PdfRenderDocument("Title", "<p>text</p>", "note"), output, canceled.Token));
        Assert.Equal(0, output.Length);
        var token = new string('W', 10_000) + "FINALMARKER";
        await renderer.RenderAsync(new PdfRenderDocument("", $"<p>{token}</p>", "note"), output);
        using var pdf = Open(output);
        Assert.True(pdf.PageCount > 1);
        Assert.Equal(token, string.Concat(pdf.Pages.Cast<PdfPage>().Select(Text)));
    }

    private static PdfDocument Open(MemoryStream buffer)
    {
        buffer.Position = 0;
        return PdfReader.Open(buffer, PdfDocumentOpenMode.Import);
    }

    private static string Operations(PdfPage page) =>
        Encoding.ASCII.GetString(page.Contents.CreateSingleContent().Stream.UnfilteredValue);

    private static Dictionary<string, PdfDictionary> Fonts(PdfPage page) =>
        page.Resources.Elements.GetDictionary("/Font")!.Elements.ToDictionary(pair => pair.Key,
            pair => (PdfDictionary)((PdfReference)pair.Value!).Value!);

    // Decode the embedded ToUnicode maps, rather than asserting against metadata or
    // parser internals: this proves the PDF itself contains selectable Unicode text.
    private static string Text(PdfPage page)
    {
        var maps = Fonts(page).ToDictionary(pair => pair.Key, pair =>
        {
            var cmap = Encoding.ASCII.GetString(pair.Value.Elements.GetDictionary("/ToUnicode")!.Stream.UnfilteredValue);
            var result = new Dictionary<int, string>();
            foreach (Match match in Regex.Matches(cmap, @"<([0-9A-Fa-f]{4})><([0-9A-Fa-f]{4})><([0-9A-Fa-f]{4})>"))
            {
                var start = Convert.ToInt32(match.Groups[1].Value, 16);
                var end = Convert.ToInt32(match.Groups[2].Value, 16);
                var unicode = Convert.ToInt32(match.Groups[3].Value, 16);
                for (var code = start; code <= end; code++) result[code] = char.ConvertFromUtf32(unicode + code - start);
            }
            return result;
        });
        var text = new StringBuilder();
        Dictionary<int, string>? active = null;
        foreach (Match match in Regex.Matches(Operations(page), @"(?<font>/F\d+)\s+[\d.]+\s+Tf|<(?<hex>[0-9A-Fa-f\s]+)>\s*Tj"))
        {
            if (match.Groups["font"].Success) active = maps[match.Groups["font"].Value];
            else
            {
                var hex = Regex.Replace(match.Groups["hex"].Value, @"\s+", "");
                for (var offset = 0; offset < hex.Length; offset += 4)
                    text.Append(active![Convert.ToInt32(hex.Substring(offset, 4), 16)]);
            }
        }
        return text.ToString();
    }
}
