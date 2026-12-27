using System.Text.Unicode;

namespace FireUpdater.Firebird;

/// <summary>Whether text that comes in pieces is valid UTF-8, without keeping it: one text can be larger than the memory.</summary>
internal struct Utf8Check()
{
    /// <summary>The start of a letter that goes on in the next piece.</summary>
    private readonly byte[] _open = new byte[4];
    private int _count;
    private bool _isWrong;

    /// <summary>Of everything so far, as if it ended here.</summary>
    public readonly bool IsValid => !_isWrong && _count == 0;

    public void Add(ReadOnlySpan<byte> piece)
    {
        while (_count > 0 && piece.Length > 0 && !_isWrong)
        {
            _open[_count++] = piece[0];
            piece = piece[1..];
            if (_count < Length(_open[0])) continue;
            _isWrong = !Utf8.IsValid(_open.AsSpan(0, _count));
            _count = 0;
        }
        for (var back = 1; back <= Math.Min(3, piece.Length); back++)
        {
            var letter = piece[^back];
            if (letter is >= 0x80 and < 0xC0) continue; // not the first byte of one
            if (Length(letter) > back)
            {
                piece[^back..].CopyTo(_open);
                _count = back;
                piece = piece[..^back];
            }
            break;
        }
        _isWrong |= !Utf8.IsValid(piece);
    }

    private static int Length(byte first) => first switch { >= 0xF0 => 4, >= 0xE0 => 3, >= 0xC0 => 2, _ => 1 };
}
