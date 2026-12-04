using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

internal sealed class PdfPrintLayout : IDisposable
{
    private const double Margin = 36;
    private const double SheetFontSize = 9;
    private const double SheetLineHeight = 12;
    private const int ColumnsPerBand = 6;
    private static readonly object FontLock = new();
    private static bool fontsReady;
    private readonly PdfDocument document;
    private readonly bool landscape;
    private readonly CancellationToken cancellation;
    private readonly Dictionary<(double, XFontStyleEx), XFont> fonts = new();
    private XGraphics graphics = null!;
    private double y;
    private double width;
    private double bottom;
    private int lineCount;
    private IReadOnlyList<PrintLine>[]? repeatedHeader;
    private double cellWidth;
    private sealed record PrintLine(IReadOnlyList<PrintRun> Runs, double Width);

    internal PdfPrintLayout(PdfDocument document, bool landscape, CancellationToken cancellation)
    {
        this.document = document;
        this.landscape = landscape;
        this.cancellation = cancellation;
        EnsureFonts();
        NewPage();
    }

    private static void EnsureFonts()
    {
        lock (FontLock)
        {
            if (fontsReady) return;
            // A dedicated fallback keeps this renderer compatible with another host font
            // resolver while never falling back to platform-installed fonts.
            GlobalFontSettings.FallbackFontResolver = new BundledFontResolver();
            fontsReady = true;
        }
    }

    private XFont Font(double size, XFontStyleEx style)
    {
        var key = (size, style);
        if (!fonts.TryGetValue(key, out var font))
            fonts[key] = font = new XFont(BundledFontResolver.Family, size, style, new XPdfFontOptions(PdfFontEncoding.Unicode));
        return font;
    }

    private void NewPage()
    {
        cancellation.ThrowIfCancellationRequested();
        if (document.PageCount >= PdfNoteRenderer.MaximumPages) throw new ArgumentException("PDF exceeds the 500 page limit.");
        graphics?.Dispose();
        var page = document.AddPage();
        page.Size = PageSize.A4;
        page.Orientation = landscape ? PageOrientation.Landscape : PageOrientation.Portrait;
        graphics = XGraphics.FromPdfPage(page);
        width = page.Width.Point - Margin * 2;
        bottom = page.Height.Point - Margin;
        y = Margin;
        if (repeatedHeader is not null) DrawRowSlice(repeatedHeader, 0, repeatedHeader.Max(cell => cell.Count), true);
    }

    internal void WriteTitle(string title) =>
        WriteBlocks(new[] { new PrintBlock(new[] { new PrintRun(title, XFontStyleEx.Bold) }, 20) });

    internal void WriteBlocks(IReadOnlyList<PrintBlock> blocks)
    {
        foreach (var block in blocks)
        {
            cancellation.ThrowIfCancellationRequested();
            var indent = block.Indent * 15;
            var height = block.Size * 1.4;
            foreach (var line in Wrap(block.Runs, block.Size, width - indent))
            {
                if (y + height > bottom) NewPage();
                DrawLine(line, Margin + indent, y + block.Size, block.Size);
                y += height;
            }
            y += 5;
        }
    }

    internal void WriteSheet(SheetPrintContent sheet)
    {
        var bands = (sheet.Headers.Length + ColumnsPerBand - 1) / ColumnsPerBand;
        for (var band = 0; band < bands; band++)
        {
            repeatedHeader = null;
            if (band != 0) NewPage();
            var start = band * ColumnsPerBand;
            var count = Math.Min(ColumnsPerBand, sheet.Headers.Length - start);
            if (bands > 1)
                WriteBlocks(new[] { new PrintBlock(new[] { new PrintRun($"Columns {start + 1}–{start + count} / {sheet.Headers.Length}", XFontStyleEx.Bold) }) });
            cellWidth = width / count;
            var header = sheet.Headers.Skip(start).Take(count).Select(text =>
                (IReadOnlyList<PrintLine>)Wrap(new[] { new PrintRun(text, XFontStyleEx.Bold) }, SheetFontSize, cellWidth - 8)).ToArray();
            // Full headers are emitted without truncation once per band. On continuation
            // pages a compact repeated header leaves room even for extremely tall cells.
            WriteRow(header, true);
            repeatedHeader = header.Select(cell => (IReadOnlyList<PrintLine>)cell.Take(3).ToArray()).ToArray();
            foreach (var row in sheet.Rows)
            {
                cancellation.ThrowIfCancellationRequested();
                var cells = row.Skip(start).Take(count).Select(text =>
                    (IReadOnlyList<PrintLine>)Wrap(new[] { new PrintRun(text) }, SheetFontSize, cellWidth - 8)).ToArray();
                WriteRow(cells, false);
            }
        }
    }

    private void WriteRow(IReadOnlyList<PrintLine>[] cells, bool header)
    {
        var total = cells.Max(cell => cell.Count);
        var offset = 0;
        while (offset < total)
        {
            var available = (int)Math.Floor((bottom - y - 8) / SheetLineHeight);
            if (available < 1) { NewPage(); continue; }
            var lines = Math.Min(available, total - offset);
            // Keep normal rows together, but split large rows into line-aligned slices.
            var repeatedHeight = repeatedHeader is null ? 0 : repeatedHeader.Max(cell => cell.Count) * SheetLineHeight + 8;
            if (offset == 0 && total > available && total * SheetLineHeight + 8 <= bottom - Margin - repeatedHeight)
            {
                NewPage();
                continue;
            }
            DrawRowSlice(cells, offset, lines, header);
            offset += lines;
            if (offset < total) NewPage();
        }
    }

    private void DrawRowSlice(IReadOnlyList<PrintLine>[] cells, int offset, int lines, bool header)
    {
        var height = lines * SheetLineHeight + 8;
        for (var column = 0; column < cells.Length; column++)
        {
            var x = Margin + column * cellWidth;
            graphics.DrawRectangle(new XPen(XColors.LightGray, 0.4), header ? XBrushes.WhiteSmoke : XBrushes.White,
                x, y, cellWidth, height);
            for (var line = 0; line < lines && offset + line < cells[column].Count; line++)
                DrawLine(cells[column][offset + line], x + 4, y + 4 + SheetFontSize + line * SheetLineHeight, SheetFontSize);
        }
        y += height;
    }

    private void DrawLine(PrintLine line, double x, double baseline, double size)
    {
        foreach (var run in line.Runs)
        {
            graphics.DrawString(run.Text, Font(size, run.Style), XBrushes.Black, x, baseline);
            x += graphics.MeasureString(run.Text, Font(size, run.Style)).Width;
        }
    }

    private List<PrintLine> Wrap(IReadOnlyList<PrintRun> runs, double size, double maximumWidth)
    {
        var result = new List<PrintLine>();
        var line = new List<PrintRun>();
        var lineWidth = 0.0;
        void Flush()
        {
            if (++lineCount > 250_000) throw new ArgumentException("PDF layout exceeds the line limit.");
            result.Add(new PrintLine(line.ToArray(), lineWidth));
            line.Clear();
            lineWidth = 0;
            cancellation.ThrowIfCancellationRequested();
        }
        void Append(string text, XFontStyleEx style, double measured)
        {
            if (line.Count > 0 && line[^1].Style == style)
                line[^1] = line[^1] with { Text = line[^1].Text + text };
            else line.Add(new PrintRun(text, style));
            lineWidth += measured;
        }
        foreach (var run in runs)
        {
            var text = Clean(run.Text);
            var index = 0;
            while (index < text.Length)
            {
                if (text[index] == '\n') { Flush(); index++; continue; }
                var start = index;
                var whitespace = char.IsWhiteSpace(text[index]);
                while (index < text.Length && text[index] != '\n' && char.IsWhiteSpace(text[index]) == whitespace) index++;
                var token = text[start..index];
                var measured = graphics.MeasureString(token, Font(size, run.Style)).Width;
                if (measured <= maximumWidth)
                {
                    if (lineWidth + measured > maximumWidth && line.Count > 0) Flush();
                    if (line.Count == 0 && whitespace) continue;
                    Append(token, run.Style, measured);
                    continue;
                }
                // Long unbroken identifiers/URLs and cells wrap without clipping or
                // splitting UTF-16 surrogate pairs or combining-character sequences.
                var elements = StringInfo.GetTextElementEnumerator(token);
                while (elements.MoveNext())
                {
                    var element = elements.GetTextElement();
                    var elementWidth = graphics.MeasureString(element, Font(size, run.Style)).Width;
                    if (lineWidth + elementWidth > maximumWidth && line.Count > 0) Flush();
                    Append(element, run.Style, elementWidth);
                }
            }
        }
        if (line.Count > 0 || result.Count == 0) Flush();
        return result;
    }

    private static string Clean(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.Replace("\r\n", "\n").Replace('\r', '\n').EnumerateRunes())
        {
            if (rune.Value == '\t') builder.Append("    ");
            else if (rune.Value == '\n' || !Rune.IsControl(rune)) builder.Append(rune);
        }
        return builder.ToString();
    }

    public void Dispose() => graphics.Dispose();

    private sealed class BundledFontResolver : IFontResolver
    {
        internal const string Family = "PikaNoteBundledLiberationSans";
        public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic) =>
            familyName == Family ? new FontResolverInfo($"LiberationSans-{(bold ? italic ? "BoldItalic" : "Bold" : italic ? "Italic" : "Regular")}") : null;

        public byte[] GetFont(string faceName)
        {
            if (faceName is not ("LiberationSans-Regular" or "LiberationSans-Bold" or "LiberationSans-Italic" or "LiberationSans-BoldItalic"))
                throw new ArgumentException("Unknown bundled PDF font.");
            using var stream = typeof(PdfNoteRenderer).Assembly.GetManifestResourceStream(
                $"PikaNoteAPI.Infrastructure.Services.Pdf.Fonts.{faceName}.ttf") ??
                throw new InvalidOperationException("The bundled PDF font resource is missing.");
            using var data = new MemoryStream();
            stream.CopyTo(data);
            return data.ToArray();
        }
    }
}
