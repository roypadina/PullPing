namespace PullPing;

/// <summary>
/// What a click does. Two are equal when their keys are: a function never equals another one, and a screen must see that a row did not
/// change. So the key names everything the function captured that can change ("run|RULE|PR_1|event").
/// </summary>
internal sealed class Act(string key, Action run) : IEquatable<Act>
{
    internal string Key { get; } = key;
    internal void Run() => run();

    public bool Equals(Act? other) => other is not null && Key == other.Key;
    public override bool Equals(object? obj) => Equals(obj as Act);
    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);
    public override string ToString() => Key;
}

/// <summary>A menu that is made when it opens, so it is never old. Equal by its key, as <see cref="Act"/>.</summary>
internal sealed class MenuSource(string key, Func<ValueList<MenuEntry>> make) : IEquatable<MenuSource>
{
    internal string Key { get; } = key;
    internal ValueList<MenuEntry> Make() => make();

    public bool Equals(MenuSource? other) => other is not null && Key == other.Key;
    public override bool Equals(object? obj) => Equals(obj as MenuSource);
    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);
    public override string ToString() => Key;
}

/// <summary>One line of a menu. A line without `Run` and `Items` only says something (a section's title, "Paused until 14:30").</summary>
internal sealed record MenuEntry(string Title, Act? Run = null)
{
    /// <summary>The line between two groups.</summary>
    internal static readonly MenuEntry Line = new("") { IsLine = true };
    internal bool IsLine { get; private init; }
    /// <summary>A section's title: small, never chosen.</summary>
    internal bool IsHeader { get; init; }
    /// <summary>"Ctrl+Shift+O" beside the title (`Shortcuts`); the key itself is the window's to handle.</summary>
    internal string Key { get; init; } = "";
    internal bool Enabled { get; init; } = true;
    internal bool Checked { get; init; }
    /// <summary>A name of `Glyphs`; "" = none.</summary>
    internal string Glyph { get; init; } = "";
    /// <summary>The number at the right: how many need me. 0 = none.</summary>
    internal int Count { get; init; }
    /// <summary>A dot: something new in it.</summary>
    internal bool IsNew { get; init; }
    internal string Tip { get; init; } = "";
    internal ValueList<MenuEntry>? Items { get; init; }

    internal static MenuEntry Header(string title) => new(title) { IsHeader = true };
    internal static MenuEntry Sub(string title, params ValueList<MenuEntry> items) => new(title) { Items = items };
}
