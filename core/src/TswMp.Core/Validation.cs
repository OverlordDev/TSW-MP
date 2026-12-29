using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TswMp.Api;

namespace TswMp.Core;

internal static class Validation
{
    internal static bool Identifier(string value) => value is { Length: > 0 and <= 64 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal static bool Text(string value, int maxRunes = 180, int maxBytes = 720)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2 * maxRunes ||
            Encoding.UTF8.GetByteCount(value) > maxBytes) return false;
        int count = 0;
        for (int i = 0; i < value.Length; )
        {
            if (!Rune.TryGetRuneAt(value, i, out var rune) || ++count > maxRunes ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
            i += rune.Utf16SequenceLength;
        }
        return true;
    }

    internal static bool Formation(string name) => name is { Length: > 0 and <= 64 } and not ("gone" or "clear")
        && Regex.IsMatch(name, @"\A(?:[A-Za-z0-9_]{1,32}|/[A-Za-z0-9_/.\-]{1,63})\z", RegexOptions.CultureInvariant);

    internal static bool Rail(RailPosition rail) => rail.Ribbon != Guid.Empty
        && rail.Fraction is >= 0 and <= 1 && rail.Direction <= 1;

    internal static bool Newer(uint current, uint previous) =>
        unchecked(current - previous) is > 0 and < 0x80000000u;

    internal static bool KnownField(string formation, CabField field, bool shared) =>
        formation == Br146.Formation && Br146.Supports(field, shared);
}
