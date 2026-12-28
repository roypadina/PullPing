using System.Globalization;

namespace PullPing;

internal enum TrayShape { Glyph, GlyphWithDot, Count, Error }

/// <summary>
/// What the tray icon shows and says (Swift: `StatusItem.render`, `Store.menuBarLabel`). A tray icon has no text beside it, so
/// while something needs the user the number is the icon.
/// </summary>
/// <param name="Number">1 to 99 with <see cref="TrayShape.Count"/>, else 0.</param>
internal sealed record TrayLook(TrayShape Shape, int Number = 0, bool Dimmed = false)
{
    internal const int MaxNumber = 99, MaxTip = 127;  // Windows' own limit for the words under the pointer

    /// <param name="needs">`Store.badgeCount`; null or 0: no count.</param>
    /// <param name="isNew">The dot is switched on and something is new.</param>
    internal static TrayLook Of(int? needs, bool isNew, bool error, bool offline) =>
        error ? new(TrayShape.Error, 0, offline)
        : needs > 0 ? new(TrayShape.Count, Math.Min(needs.Value, MaxNumber), offline)
        : new(isNew ? TrayShape.GlyphWithDot : TrayShape.Glyph, 0, offline);

    /// <summary>What the icon means, and Pause: the tooltip, and what a screen reader says.</summary>
    /// <param name="needs">As in <see cref="Of"/>.</param>
    /// <param name="breakdown">Counting what needs me: "2 to review · 1 to merge", empty when nothing does. null: counting all unread, or no count.</param>
    /// <param name="newCount">0 while the dot is switched off.</param>
    /// <param name="pausedUntil">null: not paused.</param>
    internal static string Tip(int? needs, string? breakdown, int newCount, bool error, bool offline, DateTimeOffset? pausedUntil)
    {
        if (error) return "PullPing, account error";
        if (offline) return "PullPing, offline";
        List<string> parts = ["PullPing"];
        if (breakdown is not null)
        {
            if (breakdown.Length > 0) parts.Add(breakdown);
        }
        else if (needs > 0) parts.Add($"{(needs > MaxNumber ? $"{MaxNumber}+" : needs.Value.ToString(CultureInfo.InvariantCulture))} need attention");
        if (newCount > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"{newCount} new"));
        if (pausedUntil is { } until) parts.Add($"notifications paused until {until.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)}");
        var tip = string.Join(", ", parts);
        if (tip.Length <= MaxTip) return tip;
        var end = MaxTip - 1;
        if (char.IsHighSurrogate(tip[end - 1])) end--;
        return tip[..end] + "…";
    }
}
