using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PikaNoteAPI.Infrastructure.Services.NoteAsk;

namespace PikaNoteAPI.Infrastructure.Adapters.Http;

internal static class BoundedCoreContent
{
    internal static async Task<string> Read(Stream stream, int maximum, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), false, 4096, leaveOpen: true);
        var input = new Characters(reader, checked(maximum * 6 + 128), ct);
        try
        {
            if (await input.NonWhitespace() != '{' || await input.NonWhitespace() != '"') throw Invalid();
            var property = await String(input, 16);
            if (property != "content" || await input.NonWhitespace() != ':' || await input.NonWhitespace() != '"')
                throw Invalid();
            var content = await String(input, maximum);
            if (await input.NonWhitespace() != '}' || await input.NonWhitespace() != -1) throw Invalid();
            return content;
        }
        catch (DecoderFallbackException) { throw Invalid(); }
    }

    private static async Task<string> String(Characters input, int maximum)
    {
        var result = new StringBuilder();
        var bytes = 0;
        while (true)
        {
            var character = await Character(input);
            if (character == -1) break;
            if (char.IsHighSurrogate((char)character))
            {
                var low = await Character(input);
                if (low < 0 || !char.IsLowSurrogate((char)low)) throw Invalid();
                bytes += 4;
                if (bytes > maximum) throw TooLarge();
                result.Append((char)character).Append((char)low);
            }
            else
            {
                if (char.IsLowSurrogate((char)character)) throw Invalid();
                bytes += character < 0x80 ? 1 : character < 0x800 ? 2 : 3;
                if (bytes > maximum) throw TooLarge();
                result.Append((char)character);
            }
        }
        return result.ToString();
    }

    private static async ValueTask<int> Character(Characters input)
    {
        var value = await input.Next();
        if (value == '"') return -1;
        if (value < 0x20) throw Invalid();
        if (value != '\\') return value;
        value = await input.Next();
        switch (value)
        {
            case '"': case '\\': case '/': return value;
            case 'b': return '\b';
            case 'f': return '\f';
            case 'n': return '\n';
            case 'r': return '\r';
            case 't': return '\t';
            case 'u':
                var code = 0;
                for (var i = 0; i < 4; i++)
                {
                    var digit = await input.Next();
                    code = code * 16 + (digit switch
                    {
                        >= '0' and <= '9' => digit - '0',
                        >= 'a' and <= 'f' => digit - 'a' + 10,
                        >= 'A' and <= 'F' => digit - 'A' + 10,
                        _ => throw Invalid()
                    });
                }
                return code;
            default: throw Invalid();
        }
    }

    private sealed class Characters(StreamReader reader, int maximum, CancellationToken ct)
    {
        private readonly char[] _buffer = new char[4096];
        private int _position;
        private int _count;
        private int _total;
        public async ValueTask<int> Next()
        {
            if (_position == _count)
            {
                _count = await reader.ReadAsync(_buffer.AsMemory(), ct);
                _position = 0;
                if (_count == 0) return -1;
            }
            if (++_total > maximum) throw TooLarge();
            return _buffer[_position++];
        }
        public async ValueTask<int> NonWhitespace()
        {
            int value;
            do { value = await Next(); } while (value is ' ' or '\n' or '\r' or '\t');
            return value;
        }
    }

    private static NoteAskException Invalid() => new(502, "NOTE_ASK_INVALID_CORE", "Core returned invalid content.");
    private static NoteAskException TooLarge() => new(413, "NOTE_ASK_TOO_LARGE", "The content exceeds the supported limit.");
}
