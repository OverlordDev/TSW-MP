using System.Buffers.Binary;
using System.Numerics;

namespace TswMp.Protocol;

/// <summary>RFC 7693 unkeyed BLAKE2s, matching Python hashlib.blake2s(..., digest_size=16).</summary>
public static class Blake2s
{
    private static ReadOnlySpan<uint> Iv =>
    [
        0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
        0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u,
    ];

    private static readonly byte[,] Sigma =
    {
        { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
        { 14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3 },
        { 11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4 },
        { 7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8 },
        { 9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13 },
        { 2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9 },
        { 12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11 },
        { 13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10 },
        { 6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5 },
        { 10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0 },
    };

    public static byte[] Hash16(ReadOnlySpan<byte> data)
    {
        var output = new byte[16];
        Hash(data, output);
        return output;
    }

    public static void Hash(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (destination.Length is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(destination), "Digest size must be 1..32.");

        Span<uint> h = stackalloc uint[8];
        Iv.CopyTo(h);
        h[0] ^= 0x01010000u ^ (uint)destination.Length;

        Span<byte> block = stackalloc byte[64];
        Span<uint> m = stackalloc uint[16];
        Span<uint> v = stackalloc uint[16];

        int offset = 0;
        ulong t = 0;
        while (data.Length - offset > 64)
        {
            t += 64;
            Compress(h, data.Slice(offset, 64), t, last: false, m, v);
            offset += 64;
        }

        int rem = data.Length - offset;
        t += (ulong)rem;
        block.Clear();
        data.Slice(offset, rem).CopyTo(block);
        Compress(h, block, t, last: true, m, v);

        Span<byte> full = stackalloc byte[32];
        for (int i = 0; i < 8; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(full.Slice(i * 4, 4), h[i]);
        full[..destination.Length].CopyTo(destination);
    }

    private static void Compress(Span<uint> h, ReadOnlySpan<byte> block, ulong t, bool last,
        Span<uint> m, Span<uint> v)
    {
        for (int i = 0; i < 16; i++)
            m[i] = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(i * 4, 4));

        h.CopyTo(v);
        Iv.CopyTo(v[8..]);
        v[12] ^= (uint)(t & 0xFFFFFFFFu);
        v[13] ^= (uint)(t >> 32);
        if (last) v[14] = ~v[14];

        for (int r = 0; r < 10; r++)
        {
            G(v, 0, 4, 8, 12, m[Sigma[r, 0]], m[Sigma[r, 1]]);
            G(v, 1, 5, 9, 13, m[Sigma[r, 2]], m[Sigma[r, 3]]);
            G(v, 2, 6, 10, 14, m[Sigma[r, 4]], m[Sigma[r, 5]]);
            G(v, 3, 7, 11, 15, m[Sigma[r, 6]], m[Sigma[r, 7]]);
            G(v, 0, 5, 10, 15, m[Sigma[r, 8]], m[Sigma[r, 9]]);
            G(v, 1, 6, 11, 12, m[Sigma[r, 10]], m[Sigma[r, 11]]);
            G(v, 2, 7, 8, 13, m[Sigma[r, 12]], m[Sigma[r, 13]]);
            G(v, 3, 4, 9, 14, m[Sigma[r, 14]], m[Sigma[r, 15]]);
        }

        for (int i = 0; i < 8; i++)
            h[i] ^= v[i] ^ v[i + 8];
    }

    private static void G(Span<uint> v, int a, int b, int c, int d, uint x, uint y)
    {
        v[a] = v[a] + v[b] + x;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] = v[c] + v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 12);
        v[a] = v[a] + v[b] + y;
        v[d] = BitOperations.RotateRight(v[d] ^ v[a], 8);
        v[c] = v[c] + v[d];
        v[b] = BitOperations.RotateRight(v[b] ^ v[c], 7);
    }
}
