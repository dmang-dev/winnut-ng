using System.Text;

namespace WinNutNg.Nut;

/// <summary>
/// Reads <c>\n</c>-terminated lines like <see cref="TextReader.ReadLineAsync(CancellationToken)"/>, but gives up on a
/// line longer than a limit instead of buffering it whole. Not thread-safe; <see cref="NutClient"/> calls it under its
/// command lock.
/// </summary>
internal sealed class LineReader(TextReader reader)
{
    private readonly char[] _buffer = new char[4096];
    private readonly StringBuilder _line = new();
    private int _position;
    private int _length;

    internal abstract record Result
    {
        internal sealed record Line(string Text) : Result;

        internal sealed record TooLong : Result;

        internal sealed record EndOfStream : Result;
    }

    public async ValueTask<Result> ReadLineAsync(int maxLength, CancellationToken cancellationToken)
    {
        _line.Clear();
        while (true)
        {
            if (_position == _length)
            {
                _length = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                _position = 0;
                if (_length == 0)
                {
                    // Like StreamReader: a last line without a line break still counts.
                    return _line.Length > 0 ? new Result.Line(TrimCarriageReturn()) : new Result.EndOfStream();
                }
            }

            var available = _buffer.AsSpan(_position, _length - _position);
            var newline = available.IndexOf('\n');
            var take = newline < 0 ? available.Length : newline;

            // +1 leaves room for a "\r" before the "\n".
            if (_line.Length + take > maxLength + 1)
            {
                return new Result.TooLong();
            }

            _line.Append(available[..take]);
            _position += newline < 0 ? take : take + 1;
            if (newline >= 0)
            {
                return new Result.Line(TrimCarriageReturn());
            }
        }
    }

    private string TrimCarriageReturn()
    {
        if (_line.Length > 0 && _line[^1] == '\r')
        {
            _line.Length--;
        }

        return _line.ToString();
    }
}
