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

    public override readonly string ToString() => $"{_high:x32}{_low:x32}";
}
