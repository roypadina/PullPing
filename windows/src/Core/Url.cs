using System.Text;

namespace PullPing;

/// <summary>
/// Swift's `URL`: the text as it came (<see cref="Text"/> is `absoluteString`), never .NET's cleaned-up form. Two are equal when their texts are.
/// </summary>
internal sealed record Url
{
    internal string Text { get; }

    /// <summary>For an address written in the code; throws for one that is none.</summary>
    internal Url(string text) => Text = Encoded(text) ?? throw new ArgumentException("not an address", nameof(text));

    /// <summary>`URL(string:)`: null for an empty text; a space or a letter outside ASCII is encoded.</summary>
    internal static Url? Parse(string? text) => text is not null && Encoded(text) is { } good ? new(good) : null;

    private Uri? Parts => Uri.TryCreate(Text, UriKind.Absolute, out var uri) ? uri : null;
    /// <summary>In small letters; null without one.</summary>
    internal string? Scheme => Text.IndexOf(':') is > 0 and var i && !Text[..i].Contains('/') ? Text[..i].ToLowerInvariant() : null;
    internal string? Host => Parts is { Host.Length: > 0 } uri ? uri.Host.ToLowerInvariant() : null;
    /// <summary>Decoded, as `URL.path`; "" without one, no slash at its end.</summary>
    internal string Path
    {
        get
        {
            var path = Text;
            var start = path.IndexOf("://", StringComparison.Ordinal);
            if (start >= 0) path = path.IndexOf('/', start + 3) is >= 0 and var slash ? path[slash..] : "";
            path = path[..(path.IndexOfAny(['?', '#']) is >= 0 and var end ? end : path.Length)];
            if (path.Length > 1 && path.EndsWith('/')) path = path[..^1];
            return Uri.UnescapeDataString(path);
        }
    }

    public override string ToString() => Text;

    private static string? Encoded(string text)
    {
        if (text.Length == 0 || (text.Contains("://[", StringComparison.Ordinal) && !text.Contains(']'))) return null;
        if (text.All(IsPlain) && !HasLonePercent(text)) return text;
        var result = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && !IsEscape(text, i)) result.Append("%25");
            else if (text[i] == '%' || IsPlain(text[i])) result.Append(text[i]);
            else
            {
                var length = char.IsSurrogatePair(text, i) ? 2 : 1;
                foreach (var b in Encoding.UTF8.GetBytes(text, i, length)) result.Append('%').Append(b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
                i += length - 1;
            }
        }
        return result.ToString();
    }

    private static bool IsPlain(char c) => c is > ' ' and < '\u007f' and not ('"' or '<' or '>' or '\\' or '^' or '`' or '{' or '|' or '}');
    private static bool IsEscape(string s, int i) => i + 2 < s.Length && char.IsAsciiHexDigit(s[i + 1]) && char.IsAsciiHexDigit(s[i + 2]);
    private static bool HasLonePercent(string s)
    {
        for (var i = s.IndexOf('%'); i >= 0; i = s.IndexOf('%', i + 1)) if (!IsEscape(s, i)) return true;
        return false;
    }
}
