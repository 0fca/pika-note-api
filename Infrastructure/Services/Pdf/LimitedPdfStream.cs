using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PikaNoteAPI.Infrastructure.Services.Pdf;

internal sealed class LimitedPdfStream(Stream inner, long maximum) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set { Check(value); inner.Position = value; } }
    private void Check(long position)
    {
        if (position < 0 || position > maximum)
            throw new PdfExportException(413, "pdf_too_large", "The PDF exceeds the configured size limit.");
    }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin)
    {
        var position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => inner.Position + offset,
            SeekOrigin.End => inner.Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        Check(position);
        return inner.Seek(offset, origin);
    }
    public override void SetLength(long value) { Check(value); inner.SetLength(value); }
    public override void Write(byte[] buffer, int offset, int count)
    {
        Check(Position + count);
        inner.Write(buffer, offset, count);
    }
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Check(Position + buffer.Length);
        inner.Write(buffer);
    }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Check(Position + buffer.Length);
        return inner.WriteAsync(buffer, cancellationToken);
    }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Check(Position + count);
        return inner.WriteAsync(buffer, offset, count, cancellationToken);
    }
}
