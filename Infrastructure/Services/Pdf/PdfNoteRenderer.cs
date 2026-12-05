using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PdfSharp.Pdf;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

public sealed record PdfRenderDocument(string Title, string Content, string Type);

public interface IPdfNoteRenderer
{
    bool ContainsMaskedContent(PdfRenderDocument document);
    Task RenderAsync(PdfRenderDocument document, Stream output, CancellationToken cancellationToken = default);
}

public sealed class PdfNoteRenderer : IPdfNoteRenderer
{
    // These are hard safety ceilings; callers may impose smaller deployment limits.
    public const int MaximumInputBytes = 2 * 1024 * 1024;
    internal const int MaximumPages = 500;
    internal const int MaximumOutputBytes = 32 * 1024 * 1024;
    private static readonly SemaphoreSlim GenerationSlots = new(2, 2);

    public bool ContainsMaskedContent(PdfRenderDocument document)
    {
        Validate(document);
        return document.Type == "sheet"
            ? SheetPrintParser.Parse(document.Content).Masked
            : HtmlPrintParser.Parse(document.Content).Masked;
    }

    public async Task RenderAsync(PdfRenderDocument document, Stream output, CancellationToken cancellationToken = default)
    {
        Validate(document);
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite) throw new ArgumentException("The PDF output must be writable.", nameof(output));
        cancellationToken.ThrowIfCancellationRequested();
        await GenerationSlots.WaitAsync(cancellationToken);
        try
        {
            // Only detached data and allowlisted styles reach PDFsharp. No HTML/CSS engine,
            // external resource resolver, interactive control, or document-supplied path is used.
            var sheet = document.Type == "sheet" ? SheetPrintParser.Parse(document.Content) : null;
            var richText = sheet is null ? HtmlPrintParser.Parse(document.Content) : null;
            using var pdf = new PdfDocument();
            pdf.Info.Title = document.Title;
            pdf.Info.Creator = "PikaNote";
            using (var layout = new PdfPrintLayout(pdf, sheet is not null, cancellationToken))
            {
                layout.WriteTitle(document.Title);
                if (sheet is not null) layout.WriteSheet(sheet);
                else layout.WriteBlocks(richText!.Blocks);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Bound serialized output before copying it to the caller's artifact stream.
            using var buffer = new LimitedPdfBuffer(MaximumOutputBytes);
            pdf.Save(buffer, false);
            buffer.Position = 0;
            await buffer.CopyToAsync(output, cancellationToken);
        }
        finally
        {
            GenerationSlots.Release();
        }
    }

    private static void Validate(PdfRenderDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Title is null || document.Content is null || document.Type is not ("note" or "sheet"))
            throw new ArgumentException("A title, content, and supported note type are required.", nameof(document));
        if ((long)Encoding.UTF8.GetByteCount(document.Title) + Encoding.UTF8.GetByteCount(document.Content) > MaximumInputBytes)
            throw new ArgumentException("PDF input exceeds the 2 MiB limit.", nameof(document));
    }

    private sealed class LimitedPdfBuffer(int limit) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Check(1);
            base.WriteByte(value);
        }

        private void Check(int count)
        {
            if (Position + count > limit) throw new ArgumentException("PDF output exceeds the 32 MiB limit.");
        }
    }
}
