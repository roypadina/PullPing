namespace PullPing;

/// <summary>What a key does. The window that has the focus handles the keys; `Shortcuts.Run` does the ones that are about items.</summary>
internal enum Command
{
    Refresh, MainWindow, OpenInBrowser, ToggleRead, AllRead, Dismiss, Mute, Remind, StopTracking, Settings, Close, Undo, Redo, SelectAll,
    /// <summary>In the panel: the one selected row in the main window.</summary>
    ShowInWindow,
}

/// <param name="Title">As the Settings page lists it.</param>
/// <param name="Keys">"Ctrl+Shift+O": the words for people. Two of them: "Ctrl+R, F5".</param>
/// <param name="Letter">The single key on a focused list ("O"); "" = none.</param>
/// <param name="AboutItems">It acts on the selected items.</param>
internal sealed record Shortcut(Command Command, string Title, string Keys, string Letter = "", bool AboutItems = false);

/// <summary>Every shortcut, once: menus, tooltips, the windows' key handling and Settings, Shortcuts read this table.</summary>
internal static class Shortcuts
{
    internal static readonly ValueList<Shortcut> All =
    [
        new(Command.OpenInBrowser, "Open in Browser", "Ctrl+Shift+O", "O", true),
        new(Command.ToggleRead, "Mark as Read / Unread", "Ctrl+Shift+U", "U", true),
        new(Command.Dismiss, "Dismiss / Bring Back", "Ctrl+Shift+D", "D", true),
        new(Command.AllRead, "Mark All as Read", "Ctrl+Alt+Shift+U"),
        new(Command.Mute, "Mute / Unmute", "Ctrl+Shift+M", "M", true),
        new(Command.Remind, "Remind Me ▸ Custom…", "Ctrl+Shift+R", "R", true),
        new(Command.StopTracking, "Stop Tracking", "Ctrl+Delete", "", true),
        new(Command.Refresh, "Refresh Now", "Ctrl+R, F5"),
        new(Command.MainWindow, "Open Window", "Ctrl+1"),
        new(Command.Settings, "Settings", "Ctrl+,"),
        new(Command.SelectAll, "Select All", "Ctrl+A"),
        new(Command.Undo, "Undo", "Ctrl+Z"),
        new(Command.Redo, "Redo", "Ctrl+Y, Ctrl+Shift+Z"),
        new(Command.Close, "Close Window", "Ctrl+W"),
        new(Command.ShowInWindow, "Open in Main Window (panel)", "Ctrl+Enter"),
    ];

    /// <summary>The Settings page's two groups.</summary>
    internal static ValueList<Shortcut> PullRequest => All.RemoveAll(x => !x.AboutItems && x.Command != Command.AllRead);
    internal static ValueList<Shortcut> App => All.RemoveAll(x => x.AboutItems || x.Command == Command.AllRead);

    internal static Shortcut Of(Command command) => All.First(x => x.Command == command);
    /// <summary>"Ctrl+R": the first one, for a menu.</summary>
    internal static string Keys(Command command) => Of(command).Keys.Split(", ")[0];
    /// <summary>"Open in browser (Ctrl+Shift+O)".</summary>
    internal static string Tip(string words, Command command) => $"{words} ({Keys(command)})";
    /// <summary>What the key column of the Settings page says: Enter opens too.</summary>
    internal static string LetterWords(Shortcut shortcut) => shortcut.Command == Command.OpenInBrowser ? "O or Enter" : shortcut.Letter;

    /// <summary>A single letter on a focused list, by the key and not the letter typed, so it works on every keyboard layout. null = none, or they are off.</summary>
    internal static Command? OfLetter(char key, AppSettings settings) =>
        settings.SingleKeyShortcuts ? All.FirstOrDefault(x => x.Letter.Length == 1 && x.Letter[0] == char.ToUpperInvariant(key))?.Command : null;

    /// <summary>Does it for these items. true = it was one about items, or Mark All as Read. A screen reader hears what changed: the focus does not move.</summary>
    internal static bool Run(Command command, Store store, ValueSet<string> ids)
    {
        if (command == Command.AllRead) { store.MarkAllRead(); return true; }
        if (!Of(command).AboutItems || ids.Count == 0) return false;
        switch (command)
        {
            case Command.OpenInBrowser: _ = store.Open(ids); break;
            case Command.ToggleRead:
                var read = store.AnyUnread(ids);
                store.ToggleRead(ids);
                store.Windows.Announce(read ? "Marked as read" : "Marked as unread");
                break;
            case Command.Dismiss: store.ToggleDismissed(ids); break;  // says it itself
            case Command.Mute:
                var muted = store.All(ids, x => x.Muted);
                store.SetMuted(ids, !muted);
                store.Windows.Announce(muted ? "Unmuted" : "Muted");
                break;
            case Command.Remind: store.AskReminder(ids); break;
            default: store.StopTracking(ids); break;
        }
        return true;
    }
}
