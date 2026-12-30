namespace TswMp.Protocol;

/// <summary>Matches Python bytes.fromhex(guid32) / raw.hex().upper() byte-for-byte.</summary>
public static class GuidWire
{
    public static Guid Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 16) throw new FormatException("Short GUID.");
        return new Guid(bytes[..16], bigEndian: true);
    }

    public static void Write(Guid value, Span<byte> destination)
    {
        if (!value.TryWriteBytes(destination, bigEndian: true, out _))
            throw new FormatException("Destination too small for GUID.");
    }

    public static byte[] ToBigEndianBytes(Guid value)
    {
        var bytes = new byte[16];
        Write(value, bytes);
        return bytes;
    }

    public static string ToHexUpper(Guid value) => value.ToString("N").ToUpperInvariant();

    public static bool TryParseHex32(string? hex, out Guid guid)
    {
        if (hex is { Length: 32 } && hex.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'F')))
            return Guid.TryParseExact(hex, "N", out guid);
        guid = Guid.Empty;
        return false;
    }

    public static Guid ParseHex32(string hex) =>
        TryParseHex32(hex, out var guid) ? guid : throw new FormatException("Invalid 32-char uppercase hex GUID.");

    public static int CompareCanonical(Guid a, Guid b)
    {
        Span<byte> ba = stackalloc byte[16];
        Span<byte> bb = stackalloc byte[16];
        Write(a, ba);
        Write(b, bb);
        return ba.SequenceCompareTo(bb);
    }
}
