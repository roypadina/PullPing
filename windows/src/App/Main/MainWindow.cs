using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

internal sealed class MainWindow : PDWindow
{
    internal const int StartWidth = 1100, StartHeight = 680, LeastWidth = 900, LeastHeight = 520;
    private readonly Store store;
    private readonly MainView view;
    private readonly MainPlacement placement;
    private bool shuttingDown;
    private PDWindow? reminder;

    internal MainWindow(Store store) : this(store, new MainView(store, loadAvatars: true)) { }

    private MainWindow(Store store, MainView view) : base("Pull Requests", view, StartWidth, StartHeight)
    {
        (this.store, this.view) = (store, view);
        (MinWidth, MinHeight) = (LeastWidth, LeastHeight);
        ShowInTaskbar = false;
        placement = new MainPlacement(this, store.Prefs);
        view.KeyAction += WindowCommand;
        view.TitleChanged += title => Title = title;
        Title = store.ListSelection.Activity ? "Activity" : "Pull Requests";
        Closing += KeepWindow;
        Deactivated += (_, _) => view.MarkActivitySeen();
    }

    internal void ShowMain(string? select = null)
    {
        if (select is not null) store.Reveal(select);
        view.RevealSelection();
        ShowInTaskbar = true;
        Bring();
        placement.EnsureVisible();
        view.BecameVisible();
    }

    internal void AskReminder(ValueSet<string> ids)
    {
        if (ids.Count == 0) return;
        ShowMain();
        if (reminder is { } open)
        {
            open.Activate();
            return;
        }
        reminder = RemindSheet.Window(this, store, ids);
        try { reminder.ShowDialog(); }
        finally { reminder = null; }
    }

    internal Task<bool> Confirm(string title, string text, string button) =>
        Task.FromResult(PDWindow.Ask(IsActive ? this : null, title, text, button));

    internal void CloseForShutdown()
    {
        shuttingDown = true;
        Close();
    }

    private void KeepWindow(object? sender, CancelEventArgs args)
    {
        placement.Save();
        if (shuttingDown) return;
        args.Cancel = true;
        view.MarkActivitySeen();
        view.BecameHidden();
        Hide();
        ShowInTaskbar = false;
    }

    private void WindowCommand(Command command)
    {
        switch (command)
        {
            case Command.Close: Close(); break;
            case Command.MainWindow: ShowMain(); break;
        }
    }
}

internal sealed class MainView : Grid
{
    private const string ColumnWidthsKey = "mainWindowColumns";
    private readonly Store store;
    private readonly MainUpdates changes = new();
    private readonly MainLists lists;
    private readonly SideBar sidebar;
    private readonly MainAvatars avatars;
    private readonly bool loadAvatars;
    private readonly Dictionary<string, SidebarItem> sidebarItems = new(StringComparer.Ordinal);
    private readonly DispatcherTimer markRead = new();
    private FrameworkElement? tallHeader, compactHeader;
    private bool compact;
    private int avatarVersion;
    private string? readID;
    private bool windowVisible;

    private sealed record SidebarSnapshot(Rows<SidebarGroup> Groups, int AvatarVersion);
    private sealed record SidebarChoice(string ID);
    private sealed record HeaderSnapshot(string Title, string Freshness, bool Offline);
    private sealed record ReadSelection(string? ID);

    internal MainView(Store store, bool loadAvatars = false, string query = "", ActivityFilter filter = ActivityFilter.All)
    {
        (this.store, this.loadAvatars) = (store, loadAvatars);
        SetResourceReference(BackgroundProperty, PDColor.Window);
        avatars = new MainAvatars(store.Http, () => { avatarVersion++; changes.Invalidate(); });
        sidebar = new SideBar("Accounts and Lists", id =>
        {
            if (id is not null && sidebarItems.TryGetValue(id, out var item)) store.Selection = item;
        });

        lists = new MainLists(store, changes, changes.Invalidate, query, filter);
        var detail = new MainDetail(store, lists, changes);
        var columns = new Columns([
            new(sidebar, 180, 210, 280), new(lists, 300, 380, 560), new(detail, 360, 510, double.PositiveInfinity)
        ], SaveColumns);
        if (store.Prefs?.Get(ColumnWidthsKey) is System.Text.Json.Nodes.JsonArray { Count: 2 } widths &&
            Json.AsDouble(widths[0]) is { } side && Json.AsDouble(widths[1]) is { } list &&
            double.IsFinite(side) && double.IsFinite(list))
            columns.SetWidths([side, list]);

        var hero = new Live<HeaderSnapshot>(changes, () => new(store.ListSelection.Activity ? "Activity" : "Pull Requests",
            store.Freshness, store.Offline), Header);
        Children.Add(PD.Fill(columns, top: hero));
        Children.Add(MainLook.Watch(changes, () => new SidebarSnapshot(new(SidebarGroup.All(store)), avatarVersion), SetSidebar));
        Children.Add(MainLook.Watch(changes, () => new SidebarChoice(store.ListSelection.Id), choice => sidebar.Selected = choice.ID));
        Children.Add(MainLook.Watch(changes, () => new ReadSelection(store.SelectedID), choice => SelectForRead(choice.ID)));

        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(ScrollChanged));
        PreviewKeyDown += Keys;
        Loaded += (_, _) =>
        {
            store.Changed += changes.Invalidate;
            PDLook.Changed += ThemeChanged;
            changes.Invalidate();
        };
        Unloaded += (_, _) =>
        {
            store.Changed -= changes.Invalidate;
            PDLook.Changed -= ThemeChanged;
            markRead.Stop();
        };
        markRead.Tick += (_, _) => ReadNow();
    }

    internal event Action<Command>? KeyAction;
    internal event Action<string>? TitleChanged;
    internal void MarkActivitySeen() => lists.MarkActivitySeen();
    internal void RevealSelection() => lists.RevealSelection();
    internal void SelectActivityEntry(ActivityEntry entry) => lists.SelectActivityEntry(entry);

    internal void BecameVisible()
    {
        if (windowVisible) return;
        windowVisible = true;
        if (loadAvatars) { avatars.Retry(); avatarVersion++; changes.Invalidate(); }
        readID = null;
        SelectForRead(store.SelectedID);
        if (store.ListSelection.Activity) store.CompactActivity();
    }

    internal void BecameHidden()
    {
        windowVisible = false;
        markRead.Stop();
    }

    private void SaveColumns(IReadOnlyList<double> widths)
    {
        store.Prefs?.Set(ColumnWidthsKey, new System.Text.Json.Nodes.JsonArray(widths[0], widths[1]));
    }

    private void SetSidebar(SidebarSnapshot snapshot)
    {
        sidebarItems.Clear();
        SideBar.Group Group(SidebarGroup group)
        {
            foreach (var row in group.Rows) sidebarItems.Add(row.Item.Id, row.Item);
            var title = group.IsOff && group.Problem.Length == 0 ? $"{group.Title} · Off" : group.Title;
            var login = group.Scope.Account is { } id ? store.AccountOf(id)?.Login : null;
            return new(group.Scope.Key, title, [.. group.Rows.Select(row => new SideBar.Item(row.Item.Id, row.Title,
                MainLook.Glyph(row.Glyph), row.Needs, row.IsNew))],
                group.Scope.IsAll ? null : avatars.Get(group.Title, login, group.Picture, loadAvatars && windowVisible),
                group.Problem, group.IsNew, !group.Scope.IsAll, group.StartsOpen);
        }
        sidebar.Set(snapshot.Groups.Select(Group).ToArray());
        sidebar.Selected = store.ListSelection.Id;
    }

    private void ThemeChanged()
    {
        avatars.ThemeChanged();
        avatarVersion++;
        changes.Invalidate();
    }

    private UIElement Header(HeaderSnapshot state)
    {
        TitleChanged?.Invoke(state.Title);
        tallHeader = new PDHeader(state.Title, status: state.Freshness, problem: state.Offline, more: () => MainLook.Menu(AppMenu()));
        compactHeader = PDWindowBar.Plain(state.Title,
            PD.Text(state.Freshness, PDFont.Meta, state.Offline ? PDColor.RoleInk(PDRole.Fix) : PDColor.SecondaryInk),
            MainLook.MenuButton("", "More", "More", AppMenu, PDGlyph.More));
        compactHeader.Height = 48;
        compactHeader.SetResourceReference(Border.BackgroundProperty, PDColor.Hero);
        SetHeaderSize(compact);
        return new Grid { Children = { tallHeader, compactHeader } };
    }

    private IEnumerable<MenuEntry> AppMenu()
    {
        var scope = store.ListSelection.Scope;
        return
        [
            .. Menus.Main(store),
            MenuEntry.Line,
            new("Repository") { Items = Menus.Repositories(store.ReposIn(scope), store.ActiveRepo(store.RepoChoice, scope), repo => store.RepoChoice = repo) },
            new("Open Window", new("main", store.Windows.ShowMain)) { Key = Shortcuts.Keys(PullPing.Command.MainWindow) },
            new("Activity", new("activity", store.ShowActivity)),
            new("About PullPing", new("about", store.Windows.ShowAbout)),
        ];
    }

    private void ScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (!ReferenceEquals(args.OriginalSource, lists.Scroller)) return;
        // Expanding the viewport can consume up to 70 units of scroll range.
        var next = compact ? args.VerticalOffset > 0 :
            args.VerticalOffset >= 70 && args.ExtentHeight - args.ViewportHeight > 70;
        if (compact != next) SetHeaderSize(next);
    }

    private void SetHeaderSize(bool next)
    {
        compact = next;
        if (tallHeader is null || compactHeader is null) return;
        var hidden = compact ? tallHeader : compactHeader;
        var shown = compact ? compactHeader : tallHeader;
        var focused = hidden.IsKeyboardFocusWithin;
        shown.Visibility = Visibility.Visible;
        hidden.Visibility = Visibility.Collapsed;
        if (focused) shown.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void SelectForRead(string? id)
    {
        if (!windowVisible || readID == id) return;
        markRead.Stop();
        readID = id;
        var delay = store.Settings.MarkReadSeconds;
        if (delay < 0 || id is null || !store.AnyUnread([id])) return;
        if (delay == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (readID == id) ReadNow(); });
            return;
        }
        markRead.Interval = TimeSpan.FromSeconds(delay);
        markRead.Start();
    }

    private void ReadNow()
    {
        markRead.Stop();
        if (windowVisible && readID is { } id && id == store.SelectedID && store.AnyUnread([id])) store.MarkRead([id]);
    }

    private static readonly Dictionary<(Key Key, ModifierKeys Modifiers), Command> gestures =
        Shortcuts.All.SelectMany(shortcut => shortcut.Keys.Split(", ").Select(chord => (Gesture: GestureOf(chord), shortcut.Command)))
            .ToDictionary(pair => pair.Gesture, pair => pair.Command);

    internal static (Key, ModifierKeys) GestureOf(string chord)
    {
        var pieces = chord.Split('+');
        var modifiers = ModifierKeys.None;
        foreach (var piece in pieces.SkipLast(1))
            modifiers |= piece switch { "Ctrl" => ModifierKeys.Control, "Alt" => ModifierKeys.Alt, "Shift" => ModifierKeys.Shift, _ => ModifierKeys.None };
        var key = pieces[^1] switch
        {
            "," => Key.OemComma,
            "1" => Key.D1,
            _ => Enum.Parse<Key>(pieces[^1]),
        };
        return (key, modifiers);
    }

    private void Keys(object sender, KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        var modifiers = Keyboard.Modifiers;
        var editing = args.OriginalSource is TextBoxBase or PasswordBox;
        if (editing && modifiers.HasFlag(ModifierKeys.Control | ModifierKeys.Alt)) return;  // AltGr types a letter
        Command? command = null;
        if (gestures.TryGetValue((key, modifiers), out var named))
            command = named;
        else if (!editing && lists.ListFocused && !lists.ActivityVisible && modifiers is ModifierKeys.None or ModifierKeys.Shift &&
            key is >= Key.A and <= Key.Z)
            command = Shortcuts.OfLetter((char)('A' + (key - Key.A)), store.Settings);

        if (command is null || editing && command is PullPing.Command.StopTracking or PullPing.Command.Undo or PullPing.Command.Redo or PullPing.Command.SelectAll ||
            command is PullPing.Command.SelectAll or PullPing.Command.ShowInWindow) return;
        args.Handled = true;
        if (args.IsRepeat) return;
        switch (command)
        {
            case PullPing.Command.Refresh: store.Refresh(); break;
            case PullPing.Command.Settings: store.Windows.ShowSettings(); break;
            case PullPing.Command.Undo: store.Undo.Undo(); break;
            case PullPing.Command.Redo: store.Undo.Redo(); break;
            case PullPing.Command.Close:
            case PullPing.Command.MainWindow: KeyAction?.Invoke(command.Value); break;
            default: Shortcuts.Run(command.Value, store, store.SelectedIDs); break;
        }
    }

    private sealed class MainUpdates : IChanges
    {
        public event Action? Changed;
        internal void Invalidate() => Changed?.Invoke();
    }
}
