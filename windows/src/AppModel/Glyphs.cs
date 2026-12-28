namespace PullPing;

/// <summary>
/// Names of the icons, as text, so that this project needs no WPF. The app looks them up in `AppIcons`.
/// </summary>
internal static class Glyphs
{
    internal const string Gear = "Gear", Bell = "Bell", BellOff = "BellOff", Globe = "Globe", Info = "Info", Check = "Check", Close = "Close", Warning = "Warning", Copy = "Copy",
        Send = "Send", Search = "Search", More = "More", Refresh = "Refresh", Down = "Down", Up = "Up", Right = "Right", Add = "Add", Remove = "Remove", Folder = "Folder", Picture = "Picture",
        File = "File", Link = "Link", Open = "Open", Download = "Download", Clock = "Clock", Filter = "Filter", People = "People", Person = "Person", Chat = "Chat",
        Keyboard = "Keyboard", Shield = "Shield", Undo = "Undo", Power = "Power", Pause = "Pause", Edit = "Edit", Delete = "Delete", Offline = "Offline", Inbox = "Inbox", Text = "Text", Important = "Important", Play = "Play", Eye = "Eye", Hide = "Hide", Moon = "Moon", Terminal = "Terminal", Bolt = "Bolt", Phone = "Phone", History = "History", At = "At", Passed = "Passed", Failed = "Failed", Chats = "Chats", Box = "Box";
    /// <summary>Drawn by the app: Swift's `PullGlyph` and its branch symbol.</summary>
    internal const string Pull = "Pull", Branch = "Branch", Issue = "Issue";
    internal const string Run = Play;

    /// <summary>For the SF Symbol names that Core's `Attention.Lead` has.</summary>
    internal static string Of(string symbol) => symbol switch
    {
        "eye" => Eye,
        "arrow.triangle.2.circlepath" or "circle.dotted" => Refresh,
        "person.3" => People,
        "checkmark.circle" => Passed,
        "arrow.triangle.merge" => Check,
        "exclamationmark.bubble" => Important,
        "hand.raised.slash" or "slash.circle" => Remove,
        "text.bubble" => Chat,
        "xmark.circle" => Failed,
        "exclamationmark.triangle" => Warning,
        "arrow.down.circle" => Download,
        "clock" => Clock,
        "circle.dashed" => Edit,
        "plus.circle" => Add,
        _ => Info,
    };
}
