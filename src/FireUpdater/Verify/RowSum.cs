using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FireUpdater.Verify;

/// <summary>Adds up SHA-256 hashes, so that the same rows give the same sum in any order.</summary>
internal struct RowSum
{
    private UInt128 _low, _high;

    public void Add(ReadOnlySpan<byte> row)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(row, hash);
        _low += BinaryPrimitives.ReadUInt128LittleEndian(hash);
        _high += BinaryPrimitives.ReadUInt128LittleEndian(hash[16..]);
    }

    /// <summary>The sum of two sums, as text.</summary>
    public static string Add(string a, string b)
    {
        static UInt128 Half(string sum, int start) => UInt128.Parse(sum.AsSpan(start, 32), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
        return new RowSum { _high = Half(a, 0) + Half(b, 0), _low = Half(a, 32) + Half(b, 32) }.ToString();
    }

    public override readonly string ToString() => $"{_high:x32}{_low:x32}";
}
