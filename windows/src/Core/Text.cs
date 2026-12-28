using System.Globalization;
using System.Text;

namespace PullPing;

/// <summary>Swift's view of text: what a person sees as one character counts as one.</summary>
public static class Text
{
    public static int Count(string s)
    {
        var count = 0;
        for (var i = 0; i < s.Length; count++)
            i += NextLength(s.AsSpan(i));
        return count;
    }

    public static int Scalars(string s)
    {
        var count = 0;
        foreach (var _ in s.EnumerateRunes())
            count++;
        return count;
    }

    public static string Prefix(string s, int n)
    {
        var end = 0;
        for (var count = 0; count < n && end < s.Length; count++)
            end += NextLength(s.AsSpan(end));
        return s[..end];
    }

    /// <summary>
    /// .NET splits Indic conjuncts (a consonant, a linking sign, a consonant) that Swift sees as one character (Unicode rule GB9c).
    /// Without this a title near its limit could be fine on one side and refused on the other.
    /// </summary>
    private static int NextLength(ReadOnlySpan<char> s)
    {
        var length = StringInfo.GetNextTextElementLength(s);
        while (length < s.Length && Links(s[..length], s[length]))
            length += StringInfo.GetNextTextElementLength(s[length..]);
        return length;
    }

    private static bool Links(ReadOnlySpan<char> element, char next)
    {
        element = element.TrimEnd('\u200D');
        return element.Length > 1 && element[^1] is '\u094D' or '\u09CD' or '\u0ACD' or '\u0B4D' or '\u0C4D' or '\u0D4D' &&
            next >> 7 == element[^1] >> 7 && char.IsLetter(next);
    }

    public static string Trim(string s)
    {
        // Foundation includes zero-width space in CharacterSet.whitespacesAndNewlines.
        var start = 0;
        var end = s.Length;
        while (start < end && IsTrimSpace(s[start]))
            start++;
        while (end > start && IsTrimSpace(s[end - 1]))
            end--;
        return s[start..end];
    }

    /// <summary>Swift's `.whitespaces`: spaces, tabs and U+200B at both ends, not line ends.</summary>
    public static string TrimSpaces(string s)
    {
        var start = 0;
        var end = s.Length;
        while (start < end && IsSpace(s[start]))
            start++;
        while (end > start && IsSpace(s[end - 1]))
            end--;
        return s[start..end];
    }

    private static bool IsSpace(char c) => c is '\t' or '\u200B' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;

    /// <summary>Nothing but white space (Swift: trimmed, it is empty).</summary>
    public static bool IsBlank(string s) => Trim(s).Length == 0;

    /// <summary>
    /// Shows nothing but is read by a model or a parser: format characters (text direction, zero-width, soft hyphen, Unicode tags) and the
    /// rest of the default-ignorable ones (variation selectors, fillers). Text can hide in them.
    /// </summary>
    public static bool IsInvisible(Rune c) => Rune.GetUnicodeCategory(c) == UnicodeCategory.Format || IsDefaultIgnorable(c.Value);

    /// <summary>Unicode's Default_Ignorable_Code_Point (DerivedCoreProperties, Unicode 17); .NET has no property for it.</summary>
    private static bool IsDefaultIgnorable(int c) => c is 0xAD or 0x34F or 0x61C or (>= 0x115F and <= 0x1160) or (>= 0x17B4 and <= 0x17B5) or (>= 0x180B and <= 0x180F)
        or (>= 0x200B and <= 0x200F) or (>= 0x202A and <= 0x202E) or (>= 0x2060 and <= 0x206F) or 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFEFF or 0xFFA0
        or (>= 0xFFF0 and <= 0xFFF8) or (>= 0x1BCA0 and <= 0x1BCA3) or (>= 0x1D173 and <= 0x1D17A) or (>= 0xE0000 and <= 0xE0FFF);

    /// <summary>Swift's `Int("…")`: a sign and ASCII digits, nothing else.</summary>
    public static int? Int(string s) =>
        s.Length > 0 && s.AsSpan(s[0] is '+' or '-' ? 1 : 0) is { Length: > 0 } digits && !digits.ContainsAnyExceptInRange('0', '9') &&
        int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>Lines as Swift's `split(whereSeparator: \.isNewline)`: also at U+0085, U+2028, U+2029, vertical tab and form feed; no empty ones.</summary>
    public static string[] Lines(string s) => s.Split(['\n', '\r', '\v', '\f', '\u0085', '\u2028', '\u2029'], StringSplitOptions.RemoveEmptyEntries);

    private static bool IsTrimSpace(char c) => char.IsWhiteSpace(c) || c == '\u200B';

    public static bool Same(string? a, string? b) =>
        string.Equals(a, b, StringComparison.Ordinal) ||
        (a is not null && b is not null && string.Equals(Canonical(a), Canonical(b), StringComparison.Ordinal));

    /// <summary>One spelling for texts that look the same. Broken text (half a surrogate pair) stays as it is: normalizing it throws.</summary>
    public static string Canonical(string s)
    {
        try { return s.Normalize(); }
        catch (ArgumentException) { return s; }
    }
}
