using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using PadinaDesign;
using PullPing.App.Parts;
using static PadinaDesign.PD;

namespace PullPing.App;

/// <summary>One lifetime of the tray panel. Store owns the chosen scope and filter. The open cards and folds belong here.</summary>
internal sealed class StatusPanelView : Border
{
    internal const double PanelWidth = 430, PanelHeight = 680;

    private readonly Store store;
    private readonly Action close;
    private readonly PanelCards cards;
    private readonly CardList<RowContent> list;
    private readonly Dictionary<string, bool> folds = new(StringComparer.Ordinal);
    private readonly HashSet<string> expanded = new(StringComparer.Ordinal);
    private readonly Border firstStep = new();
    private ListSnapshot? current;
    private bool? startsOpen;
    private string? pressed;
    private RowContent? first;
    private (RowContent Item, bool Filled)? firstLook;
    private readonly double initialOffset;

    internal StatusPanelView(Store store, Action? close = null, IReadOnlyList<string>? initiallyOpen = null, double offset = 0)
    {
        this.store = store;
        this.close = close ?? (() => { });
        initialOffset = offset;
        cards = new(store, this.close);
        expanded.UnionWith(initiallyOpen ?? []);
        UseLayoutRounding = true;
        ClipToBounds = true;
        SetResourceReference(BackgroundProperty, PDColor.Window);

        list = new CardList<RowContent>("Pull requests", row => row.Id, PanelCards.Spoken, BuildCard,
            ids => _ = store.Open(ids.ToValueSet()), opened: Opened, folded: Folded,
            menu: ids => PanelMenu.Entries(Menus.Row(store, ids.ToValueSet())))
        {
            Padding = new Thickness(12, 0, 12, 8)
        };
        // An expanded card can have actions such as Run Now and Cancel, which need their own Tab stops.
        KeyboardNavigation.SetTabNavigation(list, KeyboardNavigationMode.Local);
        PreviewMouseLeftButtonDown += PressCard;
        PreviewMouseLeftButtonUp += ReleaseCard;
        PreviewKeyDown += Keys;

        var listUpdates = new Live<ListSnapshot>(store, ReadList, snapshot =>
        {
            UpdateList(snapshot);
            return new Border();
        }) { Visibility = Visibility.Collapsed };
        var controls = V(0, PanelBar.Banners(store, this.close), PanelBar.Filters(store, ChooseFilter),
            PanelBar.Repository(store), new Live<EmptySnapshot>(store, () => new(PanelList.Empty(store)), snapshot => Empty(snapshot.State)))
            .Margin(12, 7, 12, 0);
        var body = new PanelBody(controls, list);
        KeyboardNavigation.SetTabNavigation(body, KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(body, 1);
        var header = new CollapsingHeader("PullPing", Header(compact: false), Header(compact: true), body);
        var footer = new Live<FooterSnapshot>(store, () => new(store.JustDismissed), BuildFooter);
        var layout = new Grid
        {
            RowDefinitions = { new RowDefinition(), new RowDefinition { Height = GridLength.Auto } },
            Children = { header, footer, listUpdates }
        };
        Grid.SetRow(footer, 1);
        Child = layout;
        if (initiallyOpen is { Count: > 0 }) list.SetSelection(initiallyOpen.Take(1));
        Loaded += Start;
    }

    private void Start(object sender, RoutedEventArgs e)
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsLoaded) return;
            if (Window.GetWindow(this) is { IsActive: true }) list.Focus();
            if (initialOffset > 0) list.Scroller?.ScrollToVerticalOffset(initialOffset);
        });
    }

    private Live<LookSummary> Header(bool compact)
    {
        var live = new Live<LookSummary>(store, () => LookSummary.Of(store, store.PanelScope), summary =>
        {
            var counts = summary.Counts.Select(c => new PDCount((PDRole)c.Role, c.Count, c.Words)).ToArray();
            void Refresh() { if (!store.Syncing) store.Refresh(); }
            IReadOnlyList<PDMenuEntry?> Menu() => PanelMenu.Entries(PanelMenu.Tray(store));
            if (!compact)
            {
                var full = new PDHeader(summary.Headline, counts, summary.Status, summary.Problem, Refresh, LookSummary.RefreshTip, Menu, summary.Breakdown) { MinHeight = 118 };
                // The library writes the app's name over the headline; here the accounts stand there.
                if (LiveFocus.Descendants(full).OfType<TextBlock>().FirstOrDefault(words => words.Text == PDLook.AppName) is { Parent: PDStack over })
                    over.Swap(0, PanelBar.Accounts(store));
                return full;
            }
            var more = PDMenu.Button(Menu, PanelList.MoreTip, PDButtonKind.OnHero).Named("More", PanelList.MoreTip);
            var refresh = summary.Status.Length == 0 ? null :
                PDButton.OnlyIcon(summary.Problem ? PDGlyph.Warning : PDGlyph.Refresh, LookSummary.RefreshTip, Refresh, PDButtonKind.OnHero)
                    .Named(summary.Status, LookSummary.RefreshTip);
            var header = Fill(Text(summary.Headline, PDFont.Headline).Heading(1).Tip(summary.Breakdown).Margin(10, 0, 8),
                left: new PDRing(counts, 32) { VerticalAlignment = VerticalAlignment.Center }, right: H(0, refresh, more)).Margin(14, 0, 12);
            header.Height = 48;
            return header;
        });
        KeyboardNavigation.SetTabNavigation(live, KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(live, 0);
        return live;
    }

    private ListSnapshot ReadList() => new(new(store.PanelScope, store.PanelFilter, store.ActiveRepo(store.PanelRepoChoice, store.PanelScope)),
        new Rows<RowSection>(PanelList.Rows(store)));

    private void UpdateList(ListSnapshot snapshot)
    {
        var reset = current?.Choice != snapshot.Choice;
        var top = current is { } previous && previous.Choice.Filter != snapshot.Choice.Filter;
        if (reset) startsOpen = null;
        current = snapshot;
        var sections = snapshot.Sections;
        if (sections.Count > 0) startsOpen ??= PanelList.StartsOpen(sections);
        first = sections.SelectMany(s => s.Rows).FirstOrDefault(row => row.Step is not null);
        list.Set(sections.Select(section => new CardList<RowContent>.Section(section.Title,
            section.Folded ? section.FoldLine : section.Title.Length == 0 ? "" : $"{section.Title}  {section.Rows.Count}",
            section.Rows, section.Folded, startsOpen ?? true)).ToArray());
        foreach (var section in sections.Where(s => s.Folded))
            list.SetSectionOpen(section.Title, IsFoldOpen(section.Title));
        foreach (var row in sections.SelectMany(s => s.Rows).Where(row => expanded.Contains(row.Id))) list.SetOpen(row.Id, true);
        UpdateFirstStep();
        if (top)
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => list.Scroller?.ScrollToTop());
    }

    private bool IsFoldOpen(string title) => folds.TryGetValue(title, out var open) ? open : startsOpen ?? true;

    private void Folded(string title, bool open)
    {
        folds[title] = open;
        UpdateFirstStep();
    }

    private void Opened(string id, bool open)
    {
        if (open) expanded.Add(id);
        else expanded.Remove(id);
        UpdateFirstStep();
        if (!open) return;
        if (store.Tracked.Prs.Find(id) is { } pr && store.HandlerShownFor(pr)) store.FindSession(id);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (IsLoaded && list.IsOpen(id))
                LiveFocus.Descendants(list).OfType<PDRow>().FirstOrDefault(card => Equals(card.Key, id))?.BringIntoView();
        });
    }

    private PDRow BuildCard(RowContent row, bool selected, bool open)
    {
        if (row.Step is null || open) return cards.Card(row, selected, open, null);
        // One first-step box belongs to the first card. Its emphasis follows the open cards.
        if (firstStep.Parent is Panel parent) parent.Children.Remove(firstStep);
        return cards.Card(row, selected, false, firstStep);
    }

    private void UpdateFirstStep()
    {
        if (first is null) return;
        var filled = current is { } snapshot && !snapshot.Sections.Any(s =>
            (!s.Folded || IsFoldOpen(s.Title)) && s.Rows.Any(row => expanded.Contains(row.Id)));
        if (firstLook == (first, filled)) return;
        firstLook = (first, filled);
        firstStep.Child = cards.FirstStep(first, filled);
    }

    private void ChooseFilter(Filter filter)
    {
        store.PanelFilter = filter;
        list.Focus();
    }

    private void PressCard(object sender, MouseButtonEventArgs e)
    {
        pressed = e.ClickCount == 1 && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0
            ? HitCard(e.OriginalSource) : null;
    }

    private void ReleaseCard(object sender, MouseButtonEventArgs e)
    {
        var id = pressed;
        pressed = null;
        if (id is null || HitCard(e.OriginalSource) != id ||
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsLoaded || !list.Selection.Contains(id)) return;
            var open = !list.IsOpen(id);
            list.SetOpen(id, open);
            Opened(id, open);
        });
    }

    private string? HitCard(object source)
    {
        for (var node = source as DependencyObject; node is not null && node != list; node = ParentOf(node))
        {
            if (node is ButtonBase or TextBoxBase or Hyperlink or Thumb) return null;
            if (node is PDDetails && node != firstStep.Child) return null;
            if (node is PDRow { Key: string id }) return id;
        }
        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject node) => node is System.Windows.Media.Visual
        ? System.Windows.Media.VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);

    private void Keys(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        var chord = key switch
        {
            Key.F5 when mods == ModifierKeys.None => "F5",
            Key.OemComma when mods == ModifierKeys.Control => "Ctrl+,",
            Key.Enter when mods == ModifierKeys.Control => "Ctrl+Enter",
            Key.Delete when mods == ModifierKeys.Control => "Ctrl+Delete",
            Key.D1 when mods == ModifierKeys.Control => "Ctrl+1",
            _ when key is >= Key.A and <= Key.Z && mods.HasFlag(ModifierKeys.Control) =>
                "Ctrl+" + (mods.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") + (mods.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + key,
            _ => ""
        };
        if (chord.Length > 0 && Shortcuts.All.FirstOrDefault(shortcut => shortcut.Keys.Split(", ").Contains(chord)) is { } shortcut)
        {
            if (shortcut.Command == Command.SelectAll) return; // CardList uses the visible rows.
            if (!e.IsRepeat) e.Handled = Run(shortcut.Command);
            else e.Handled = true;
            return;
        }
        if (key == Key.Home && list.IsKeyboardFocusWithin && mods is ModifierKeys.None or ModifierKeys.Shift &&
            e.OriginalSource is not (ButtonBase or TextBoxBase))
            _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => list.Scroller?.ScrollToTop());
        if (key == Key.Q && mods == ModifierKeys.Control)
        {
            RunAndClose(store.Windows.Quit);
            e.Handled = true;
        }
        if (list.IsKeyboardFocusWithin && !e.IsRepeat && mods == ModifierKeys.None && key is >= Key.A and <= Key.Z &&
            Shortcuts.OfLetter((char)('A' + (key - Key.A)), store.Settings) is { } letter)
            e.Handled = Run(letter);
    }

    private bool Run(Command command)
    {
        var ids = list.Selection;
        switch (command)
        {
            case Command.Refresh: store.Refresh(); return true;
            case Command.MainWindow: RunAndClose(store.Windows.ShowMain); return true;
            case Command.Settings: RunAndClose(() => store.Windows.ShowSettings()); return true;
            case Command.Close: close(); return true;
            case Command.Undo:
                if (store.JustDismissed is { } notice) store.Undismiss(notice.Prs);
                else store.Undo.Undo();
                return true;
            case Command.Redo: store.Undo.Redo(); return true;
            case Command.ShowInWindow:
                if (ids.Count == 1) RunAndClose(() => store.ShowInWindow(ids[0]));
                return true;
            case Command.Remind when ids.Count > 0:
                RunAndClose(() => store.AskReminder(ids.ToValueSet()));
                return true;
            default: return Shortcuts.Run(command, store, ids.ToValueSet());
        }
    }

    private void RunAndClose(Action run) { close(); run(); }

    private UIElement BuildFooter(FooterSnapshot snapshot)
    {
        UIElement footer;
        if (snapshot.Notice is { } notice)
        {
            var undo = new PDUndo(notice.Text, JustDismissed.Tip, () => store.Undismiss(notice.Prs));
            if (undo.Children.OfType<TextBlock>().SingleOrDefault() is { } words) words.Tip(notice.Text);
            footer = undo;
        }
        else
        {
            var activity = new PDButton("Activity", () => RunAndClose(store.ShowActivity), PanelList.ActivityTip, small: true);
            footer = Fill(new Border(), left: new PDButton("Open Window", () => RunAndClose(store.Windows.ShowMain), PanelList.WindowTip, small: true),
                right: activity);
        }
        return V(0, Hairline(), new Border { Child = footer, Padding = new Thickness(14, 8, 14, 8) });
    }

    private UIElement Empty(EmptyState? state)
    {
        if (state is null) return new Border { Visibility = Visibility.Collapsed };
        if (state.Run is { Key: "accounts" } run) state = state with { Run = new(run.Key, () => RunAndClose(run.Run)) };
        return state.Loading ? MainLook.Empty(state).Margin(16, 32, 16, 32) : MainLook.Empty(state, PDButtonKind.Filled);
    }

    private sealed record Choice(Scope Scope, Filter Filter, string? Repository);
    private sealed record ListSnapshot(Choice Choice, Rows<RowSection> Sections);
    private sealed record EmptySnapshot(EmptyState? State);
    private sealed record FooterSnapshot(JustDismissed? Notice);
}
