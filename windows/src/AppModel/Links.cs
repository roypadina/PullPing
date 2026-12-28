namespace PullPing;

internal enum LinkKind { Open, Refresh, Settings }

/// <param name="Pr">Only with <see cref="LinkKind.Open"/>: the id of the item to select. It may name an item PullPing does not have.</param>
internal sealed record Link(LinkKind Kind, string? Pr = null);

/// <summary>
/// `pullping://open`, `pullping://open?pr=&lt;id&gt;`, `pullping://refresh`, `pullping://settings` (Swift: `AppDelegate.application(_:open:)`).
/// Any web page can open such a link, so exactly these four forms are taken and nothing else in it is read. The Mac ignores
/// what it does not know; here it makes the whole link invalid.
/// </summary>
internal static class Links
{
    internal const string Scheme = "pullping";
    internal const int MaxLength = 512;
    private const int MaxId = 200;

    /// <summary>What the program was started with. A quote inside a link splits it into more arguments: then it is no link.</summary>
    internal static Link? Of(IReadOnlyList<string> arguments) => arguments is [var one] ? Parse(one) : null;

    internal static Link? Parse(string text)
    {
        const string start = Scheme + "://", pr = "pr=";
        if (text.Length > MaxLength || !text.StartsWith(start, StringComparison.Ordinal)) return null;
        var rest = text[start.Length..];
        var mark = rest.IndexOf('?');
        // Some browsers write "open/" for "open".
        var action = mark < 0 ? rest : rest[..mark];
        if (action.EndsWith('/')) action = action[..^1];
        if (mark >= 0)
        {
            var query = rest[(mark + 1)..];
            if (action != "open" || !query.StartsWith(pr, StringComparison.Ordinal)) return null;
            var id = query[pr.Length..].Replace("%3D", "=", StringComparison.OrdinalIgnoreCase);  // old ids end in "=="
            return IsId(id) ? new Link(LinkKind.Open, id) : null;
        }
        return action switch
        {
            "open" => new Link(LinkKind.Open),
            "refresh" => new Link(LinkKind.Refresh),
            "settings" => new Link(LinkKind.Settings),
            _ => null,
        };
    }

    /// <summary>The letters of GitHub's node ids: base64, also the kind for addresses.</summary>
    private static bool IsId(string id) => id.Length is > 0 and <= MaxId && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '=' or '+' or '/');
}
