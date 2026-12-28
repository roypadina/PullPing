using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using PadinaDesign;

namespace PullPing.App.Parts;

internal sealed class CardSelection
{
    private HashSet<string> _ids = new(StringComparer.Ordinal);
    public string? Cursor { get; private set; }
    public string? Anchor { get; private set; }

    public bool Contains(string id) => _ids.Contains(id);
    public string[] Ordered(IReadOnlyList<string> visible) => visible.Where(_ids.Contains).ToArray();

    public void Keep(IReadOnlyList<string> visible)
    {
        _ids.IntersectWith(visible);
        if (Cursor is not null && !visible.Contains(Cursor)) Cursor = null;
        if (Anchor is not null && !visible.Contains(Anchor)) Anchor = null;
    }

    public void Set(IEnumerable<string> ids, IReadOnlyList<string> visible)
    {
        _ids = ids.ToHashSet(StringComparer.Ordinal);
        Keep(visible);
        Anchor = Cursor = visible.FirstOrDefault(_ids.Contains);
    }

    public void Click(string id, bool control, bool shift, IReadOnlyList<string> visible)
    {
        if (shift)
        {
            Anchor ??= Cursor ?? id;
            if (!control) _ids.Clear();
            _ids.UnionWith(Range(Anchor, id, visible));
        }
        else
        {
            if (control)
            {
                if (!_ids.Add(id)) _ids.Remove(id);
            }
            else _ids = new HashSet<string>([id], StringComparer.Ordinal);
            Anchor = id;
        }
        Cursor = id;
    }

    public void Move(string id, bool control, bool shift, IReadOnlyList<string> visible)
    {
        if (control && !shift) Cursor = id;
        else Click(id, control, shift, visible);
    }

    public void All(IReadOnlyList<string> visible) => _ids.UnionWith(visible);

    public void Select(string id, bool add)
    {
        if (!add) _ids.Clear();
        _ids.Add(id);
        Anchor = Cursor = id;
    }

    public void Remove(string id) => _ids.Remove(id);

    private static IEnumerable<string> Range(string from, string to, IReadOnlyList<string> visible)
    {
        var first = Index(visible, from);
        var last = Index(visible, to);
        if (last < 0) yield break;
        if (first < 0) first = last;
        for (var i = Math.Min(first, last); i <= Math.Max(first, last); i++) yield return visible[i];
    }

    public static int Index(IReadOnlyList<string> visible, string? id)
    {
        for (var i = 0; i < visible.Count; i++)
            if (visible[i] == id) return i;
        return -1;
    }
}

internal sealed class CardList<T> : ListBox, IScrollHeaderBody
{
    internal sealed record Section(string Id, string Heading, IReadOnlyList<T> Items, bool CanFold = false, bool InitiallyOpen = true);

    private readonly Func<T, string> _id;
    private readonly Func<T, string> _name;
    private readonly Func<T, bool, bool, UIElement> _build;
    private readonly Action<IReadOnlyList<string>> _activate;
    private readonly Action<IReadOnlyList<string>>? _selected;
    private readonly Action<string, bool>? _opened;
    private readonly Action<string, bool>? _folded;
    private readonly Func<IReadOnlyList<string>, IEnumerable<PDMenuEntry?>>? _menu;
    private readonly IEqualityComparer<T> _equality;
    private readonly Dictionary<string, Entry> _cards = new(StringComparer.Ordinal);
    private Dictionary<string, SectionState> _sections = new(StringComparer.Ordinal);
    private readonly ObservableCollection<Entry> _rows = [];
    private readonly CardSelection _selection = new();
    private readonly PartMenu _popup = new();
    private readonly Entry _inset = new(new Border { Height = 0 });
    private string[] _visible = [];
    private bool _setting;
    private Entry? _plainClick;
    private View? _restore;
    private DispatcherOperation? _restoring;

    public CardList(string name, Func<T, string> id, Func<T, string> itemName, Func<T, bool, bool, UIElement> build,
        Action<IReadOnlyList<string>> activate, Action<IReadOnlyList<string>>? selected = null,
        Action<string, bool>? opened = null, Action<string, bool>? folded = null,
        Func<IReadOnlyList<string>, IEnumerable<PDMenuEntry?>>? menu = null, IEqualityComparer<T>? equality = null)
    {
        (_id, _name, _build, _activate, _selected, _opened, _folded, _menu, _equality) =
            (id, itemName, build, activate, selected, opened, folded, menu, equality ?? EqualityComparer<T>.Default);
        this.Named(name);
        SetResourceReference(StyleProperty, "PD.List");
        SetResourceReference(FocusVisualStyleProperty, "PD.Focus");
        Template = ListTemplate();
        SelectionMode = SelectionMode.Extended;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Once);
        ScrollViewer.SetCanContentScroll(this, true);
        VirtualizingPanel.SetIsVirtualizing(this, true);
        VirtualizingPanel.SetVirtualizationMode(this, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
        VirtualizingPanel.SetCacheLength(this, new VirtualizationCacheLength(1));
        ScrollViewer.SetVerticalScrollBarVisibility(this, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(this, ScrollBarVisibility.Disabled);
        ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        _rows.Add(_inset);
        ItemsSource = _rows;
        Unloaded += (_, _) =>
        {
            _popup.Close();
            _restoring?.Abort();
            _restoring = null;
            _restore = null;
            _plainClick = null;
        };
    }

    private static ControlTemplate ListTemplate()
    {
        // The shared list template uses physical scrolling. The presenter here must hand scrolling to its virtualizing panel.
        var scroll = new FrameworkElementFactory(typeof(ScrollViewer), "Scroller");
        scroll.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroll.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        scroll.SetValue(FocusableProperty, false);
        scroll.SetValue(PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        return new ControlTemplate(typeof(ListBox)) { VisualTree = scroll };
    }

    public ScrollViewer? Scroller
    {
        get
        {
            ApplyTemplate();
            return GetTemplateChild("Scroller") as ScrollViewer;
        }
    }

    double IScrollHeaderBody.HeaderInset
    {
        set
        {
            var spacer = (Border)_inset.Spacer!;
            if (spacer.Height != value) spacer.Height = value;
        }
    }

    ScrollViewer? IScrollHeaderBody.HeaderScroller => Scroller;

    public IReadOnlyList<string> Selection => Array.AsReadOnly(_selection.Ordered(_visible));

    public void SetSelection(IEnumerable<string> ids)
    {
        var before = _selection.Ordered(_visible);
        _selection.Set(ids, _visible);
        ApplySelection(before, user: false);
        // Chosen elsewhere (the tray panel, a notification): the keys go on from there, not from the card before.
        if (_selection.Ordered(_visible) is [var one] && !before.SequenceEqual([one]) && IsKeyboardFocusWithin && Hit(Keyboard.FocusedElement).Row is { Entry: { } old } && old.Id != one)
            FocusEntry(_cards[one]);
    }

    public bool IsOpen(string id) => _cards.TryGetValue(id, out var entry) && entry.Open;

    public void SetOpen(string id, bool open)
    {
        if (_cards.TryGetValue(id, out var entry)) Open(entry, open, user: false);
    }

    public void SetSectionOpen(string id, bool open)
    {
        if (_sections.TryGetValue(id, out var section)) Fold(section, open, user: false);
    }

    public void Set(IReadOnlyList<Section> sections)
    {
        var incoming = sections.Select(section => (Section: section, Items: section.Items.Select(item => (Id: _id(item), Value: item)).ToArray())).ToArray();
        var ids = incoming.SelectMany(s => s.Items).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != incoming.Sum(section => section.Items.Length))
            throw new ArgumentException("Item IDs must be unique.", nameof(sections));
        if (sections.Select(section => section.Id).Distinct(StringComparer.Ordinal).Count() != sections.Count)
            throw new ArgumentException("Section IDs must be unique.", nameof(sections));

        var view = Capture();
        var next = new Dictionary<string, SectionState>(StringComparer.Ordinal);
        var changed = new List<Entry>();
        foreach (var (section, items) in incoming)
        {
            if (!_sections.TryGetValue(section.Id, out var state)) state = new SectionState(section);
            if (state.Heading != section.Heading || state.CanFold != section.CanFold)
            {
                if (state.CanFold != section.CanFold) state.Open = !section.CanFold || section.InitiallyOpen;
                (state.Heading, state.CanFold) = (section.Heading, section.CanFold);
                changed.Add(state.Header);
            }
            next.Add(section.Id, state);
            var cards = new List<Entry>(items.Length);
            foreach (var (id, value) in items)
            {
                if (!_cards.TryGetValue(id, out var entry)) _cards.Add(id, entry = new Entry(id, value));
                else if (!_equality.Equals(entry.Value, value))
                {
                    entry.Value = value;
                    changed.Add(entry);
                }
                cards.Add(entry);
            }
            state.Items = cards;
        }
        _sections = next;
        foreach (var id in _cards.Keys.Where(id => !ids.Contains(id)).ToArray()) _cards.Remove(id);
        ReplaceRows(view, user: false, changed);
    }

    private void ReplaceRows(View? view, bool user, IReadOnlyList<Entry> changed)
    {
        var before = _selection.Ordered(_visible);
        var next = new List<Entry> { _inset };
        foreach (var section in _sections.Values)
        {
            if (section.Heading.Length > 0) next.Add(section.Header);
            if (section.Heading.Length == 0 || section.Open) next.AddRange(section.Items);
        }
        var structure = !_rows.SequenceEqual(next);
        if (structure)
        {
            _popup.Close();
            var keep = next.ToHashSet();
            _setting = true;
            try
            {
                for (var i = _rows.Count - 1; i >= 0; i--)
                    if (!keep.Contains(_rows[i])) _rows.RemoveAt(i);
                for (var i = 0; i < next.Count; i++)
                {
                    if (i < _rows.Count && _rows[i] == next[i]) continue;
                    var at = _rows.IndexOf(next[i]);
                    if (at >= 0) _rows.Move(at, i);
                    else _rows.Insert(i, next[i]);
                }
            }
            finally { _setting = false; }
            _visible = next.Where(entry => entry.Id is not null).Select(entry => entry.Id!).ToArray();
            _selection.Keep(_visible);
        }
        foreach (var entry in changed) Invalidate(entry);
        if (structure || changed.Count > 0) Restore(view);
        if (structure) ApplySelection(before, user);
    }

    private void Fold(SectionState section, bool open, bool user)
    {
        if (!section.CanFold || section.Open == open) return;
        var view = Capture();
        if (view?.Focused?.Id is not null && !open && section.Items.Contains(view.Focused))
            view = view with { Focused = section.Header };
        section.Open = open;
        ReplaceRows(view, user, [section.Header]);
        RaiseExpand(section.Header, open);
        if (user) _folded?.Invoke(section.Id, open);
    }

    private void Open(Entry entry, bool open, bool user)
    {
        if (entry.Open == open) return;
        var view = Capture();
        entry.Open = open;
        Invalidate(entry);
        Restore(view);
        RaiseExpand(entry, open);
        if (user) _opened?.Invoke(entry.Id!, open);
    }

    private void RaiseExpand(Entry entry, bool open)
    {
        if (UIElementAutomationPeer.FromElement(this) is ListPeer peer) peer.Expanded(entry, open);
    }

    private void ApplySelection(string[] before, bool user)
    {
        var after = _selection.Ordered(_visible);
        _setting = true;
        try { SetSelectedItems(after.Select(id => _cards[id])); }
        finally { _setting = false; }
        var old = before.ToHashSet(StringComparer.Ordinal);
        old.SymmetricExceptWith(after);
        if (old.Count > 0) _popup.Close();
        foreach (var id in old)
            if (_cards.TryGetValue(id, out var entry)) Invalidate(entry);
        if (user && old.Count > 0) _selected?.Invoke(Array.AsReadOnly(after));
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        base.OnSelectionChanged(e);
        if (_setting || !ReferenceEquals(e.Source, this)) return;
        // Direct properties on the WPF selector are also silent programmatic changes.
        var before = _selection.Ordered(_visible);
        _selection.Set(SelectedItems.OfType<Entry>().Where(entry => entry.Id is not null).Select(entry => entry.Id!), _visible);
        var after = _selection.Ordered(_visible);
        var changed = before.ToHashSet(StringComparer.Ordinal);
        changed.SymmetricExceptWith(after);
        foreach (var id in changed)
            if (_cards.TryGetValue(id, out var entry)) Invalidate(entry);
    }

    private UIElement BuildVisual(Entry entry)
    {
        if (entry.Spacer is { } spacer) return spacer;
        if (entry.Content is not null) return entry.Content;
        if (entry.Section is not { } section)
            return entry.Content = _build(entry.Value, _selection.Contains(entry.Id!), entry.Open);
        if (!section.CanFold) return entry.Content = new PDHeading(section.Heading);
        var chevron = PartLook.Chevron();
        chevron.Text = section.Open ? PDGlyph.Down : PDGlyph.Right;
        return entry.Content = PD.Fill(PD.Said(section.Heading, PDFont.BodyStrong).Heading(2),
            left: chevron.Margin(0, 0, 6)).Margin(8, 5, 8, 5);
    }

    private void Invalidate(Entry entry)
    {
        var row = ItemContainerGenerator.ContainerFromItem(entry) as Row;
        var recoverFocus = row?.IsKeyboardFocusWithin == true && !row.IsKeyboardFocused;
        entry.Content = null;
        if (row is null) return;
        row.Content = BuildVisual(entry);
        Describe(row, entry);
        if (recoverFocus && !row.IsKeyboardFocusWithin) FocusRow(row);
    }

    private void Describe(Row row, Entry entry)
    {
        row.Named(NameOf(entry));
        AutomationProperties.SetHelpText(row, entry.Section is { CanFold: true } section
            ? (section.Open ? $"Hide {section.Heading}" : $"Show {section.Heading}") : "");
        if (entry.Section is { CanFold: true } header)
            row.Tip(header.Open ? $"Hide {header.Heading}" : $"Show {header.Heading}");
        else row.ClearValue(ToolTipProperty);
        row.Focusable = entry.Id is not null || entry.Section?.CanFold == true;
        row.IsTabStop = row.Focusable;
    }

    protected override DependencyObject GetContainerForItemOverride() => new Row();
    protected override bool IsItemItsOwnContainerOverride(object item) => false;

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        var row = (Row)element;
        var entry = (Entry)item;
        row.Entry = entry;
        row.Content = BuildVisual(entry);
        Describe(row, entry);
        if (entry.Spacer is not null)
        {
            row.Style = null;
            row.Template = Row.PlainTemplate;
            row.Margin = new Thickness(0);
            return;
        }
        if (entry.Section is null)
        {
            // The card draws its own frame, also the selected one: a second frame around it would only take room.
            row.Style = null;
            row.Template = Row.PlainTemplate;
            row.Margin = new Thickness(0, 0, 0, 8);
        }
        else
        {
            row.ClearValue(TemplateProperty);
            row.ClearValue(MarginProperty);
            row.SetResourceReference(StyleProperty, "PD.SidebarItem");
        }
        if (entry.Section is null) row.FocusVisualStyle = CardFocus;
        else row.SetResourceReference(FocusVisualStyleProperty, "PD.Focus");
    }

    /// <summary>On the card's edge: a ring around it, as `PD.Focus` draws one, is cut off at both sides of the list.</summary>
    private static readonly Style CardFocus = FocusRing();
    private static Style FocusRing()
    {
        var ring = new FrameworkElementFactory(typeof(System.Windows.Shapes.Rectangle));
        ring.SetValue(System.Windows.Shapes.Rectangle.RadiusXProperty, PDRadius.Card);
        ring.SetValue(System.Windows.Shapes.Rectangle.RadiusYProperty, PDRadius.Card);
        ring.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, 3.0);
        ring.SetValue(UIElement.SnapsToDevicePixelsProperty, true);
        ring.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, PDColor.Accent);
        var style = new Style();
        style.Setters.Add(new Setter(TemplateProperty, new ControlTemplate { VisualTree = ring }));
        return style;
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        var row = (Row)element;
        row.Content = null;
        row.Entry = null;
        base.ClearContainerForItemOverride(element, item);
    }

    private string NameOf(Entry entry) => entry.Id is not null ? _name(entry.Value) : entry.Section?.Heading ?? "";

    private (Row? Row, bool Interactive) Hit(object? source)
    {
        var interactive = false;
        for (var node = source as DependencyObject; node is not null && node != this; node = ParentOf(node))
        {
            if (node is Row row && ItemsControlFromItemContainer(row) == this) return (row, interactive);
            if (node is ButtonBase or TextBoxBase or PasswordBox or Selector or Thumb or Hyperlink or MenuItem)
                interactive = true;
        }
        return (null, interactive);
    }

    private static DependencyObject? ParentOf(DependencyObject node) => node switch
    {
        FrameworkContentElement content => content.Parent ?? ContentOperations.GetParent(content),
        Visual or Visual3D => VisualTreeHelper.GetParent(node),
        _ => null
    };

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        _plainClick = null;
        var (row, interactive) = Hit(e.OriginalSource);
        if (e.Handled || interactive || row?.Entry is not { } entry) return;
        if (entry.Section is { CanFold: true } section)
        {
            FocusRow(row);
            if (e.ClickCount == 1) Fold(section, !section.Open, user: true);
        }
        else if (entry.Id is { } id)
        {
            var before = _selection.Ordered(_visible);
            var (control, shift) = Modifiers();
            FocusRow(row);
            if (e.ClickCount == 1)
            {
                // Explorer defers reducing a multi-selection until the plain click is released.
                if (!control && !shift && before.Length > 1 && _selection.Contains(id))
                {
                    _plainClick = entry;
                    _selection.Move(id, control: true, shift: false, _visible);
                }
                else _selection.Click(id, control, shift, _visible);
                ApplySelection(before, user: true);
            }
            else if (e.ClickCount == 2) Activate();
        }
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        var pending = _plainClick;
        _plainClick = null;
        if (e.Handled || pending is null || Hit(e.OriginalSource).Row?.Entry != pending) return;
        var before = _selection.Ordered(_visible);
        _selection.Click(pending.Id!, control: false, shift: false, _visible);
        ApplySelection(before, user: true);
        e.Handled = true;
    }

    protected override void OnPreviewMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseRightButtonUp(e);
        if (e.Handled || _menu is null) return;
        var (row, interactive) = Hit(e.OriginalSource);
        if (interactive || row?.Entry?.Id is not { } id) return;
        var before = _selection.Ordered(_visible);
        FocusRow(row);
        if (!_selection.Contains(id)) _selection.Select(id, add: false);
        else _selection.Move(id, control: true, shift: false, _visible);
        ApplySelection(before, user: true);
        var target = _cards.TryGetValue(id, out var card) ? ItemContainerGenerator.ContainerFromItem(card) as Row : null;
        e.Handled = ShowMenu((FrameworkElement?)target ?? this, keyboard: false);
    }

    private bool ShowMenu(FrameworkElement target, bool keyboard)
    {
        var selection = Selection;
        return _menu is not null && selection.Count > 0 &&
            _popup.Show(target, _menu(selection), keyboard ? PlacementMode.Bottom : PlacementMode.MousePoint);
    }

    private void Activate()
    {
        var selection = Selection;
        if (selection.Count > 0) _activate(selection);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var (row, interactive) = Hit(e.OriginalSource);
        if (e.Handled || interactive) return;
        var before = _selection.Ordered(_visible);
        var (control, shift) = Modifiers();
        var entry = row?.Entry;
        switch (e.Key)
        {
            case Key.Up:
            case Key.Down:
            case Key.Home:
            case Key.End:
                Navigate(entry, e.Key, control, shift, before);
                break;
            case Key.A when control:
                _selection.All(_visible);
                ApplySelection(before, user: true);
                break;
            case Key.Apps:
            case Key.System when shift && e.SystemKey == Key.F10:
                e.Handled = ShowMenu((FrameworkElement?)row ?? this, keyboard: true);
                return;
            case Key.Enter when entry?.Section?.CanFold != true:
                if (!e.IsRepeat) Activate();
                break;
            case Key.Enter:
            case Key.Space:
            case Key.Left:
            case Key.Right:
                if (!e.IsRepeat) ExpandKey(entry, e.Key, control, before);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Navigate(Entry? from, Key key, bool control, bool shift, string[] before)
    {
        // Plain arrows can reach headings. A range and Home/End use only the visible cards.
        var includeHeadings = !shift && key is Key.Up or Key.Down;
        var targets = _rows.Where(row => row.Id is not null || (includeHeadings && row.Section?.CanFold == true)).ToList();
        if (targets.Count == 0) return;
        var current = from;
        if (current is null && _selection.Cursor is { } id) _cards.TryGetValue(id, out current);
        var index = current is null ? -1 : targets.IndexOf(current);
        var position = current is null ? -1 : _rows.IndexOf(current);
        if (index < 0 && position >= 0)
        {
            var next = targets.FindIndex(row => _rows.IndexOf(row) > position);
            index = key == Key.Up ? (next < 0 ? targets.Count : next) : (next < 0 ? targets.Count - 1 : next - 1);
        }
        var nextIndex = key switch
        {
            Key.Home => 0,
            Key.End => targets.Count - 1,
            Key.Up => index < 0 ? targets.Count - 1 : Math.Max(0, index - 1),
            _ => Math.Min(targets.Count - 1, index + 1)
        };
        var target = targets[nextIndex];
        FocusEntry(target);
        if (target.Id is not { } item) return;
        _selection.Move(item, control, shift, _visible);
        ApplySelection(before, user: true);
    }

    private void ExpandKey(Entry? entry, Key key, bool control, string[] before)
    {
        var toggle = key is Key.Space or Key.Enter;
        var open = PartLook.TowardEnd(key, FlowDirection);
        if (entry?.Section is { CanFold: true } section)
            Fold(section, toggle ? !section.Open : open, user: true);
        else
        {
            if (entry is null && _selection.Cursor is { } cursor) _cards.TryGetValue(cursor, out entry);
            if (entry?.Id is not { } id) return;
            if (control && key == Key.Space)
            {
                _selection.Click(id, control: true, shift: false, _visible);
                ApplySelection(before, user: true);
            }
            else Open(entry, toggle ? !entry.Open : open, user: true);
        }
    }

    private static (bool Control, bool Shift) Modifiers()
    {
        var keys = Keyboard.Modifiers;
        return ((keys & ModifierKeys.Control) != 0, (keys & ModifierKeys.Shift) != 0);
    }

    private void FocusEntry(Entry entry, IInputElement? previous = null)
    {
        var row = ItemContainerGenerator.ContainerFromItem(entry) as Row;
        if (row is null)
        {
            ScrollIntoView(entry);
            UpdateLayout();
            row = ItemContainerGenerator.ContainerFromItem(entry) as Row;
        }
        if (row is null) return;
        if (previous is UIElement { IsVisible: true, IsEnabled: true, Focusable: true } child && row.IsAncestorOf(child))
            child.Focus();
        else FocusRow(row);
        row.BringIntoView();
    }

    private void FocusRow(Row row)
    {
        var setting = _setting;
        _setting = true;
        try
        {
            row.Focus();
            // WPF may select a container as it takes keyboard focus. The list owns the selection.
            SetSelectedItems(_selection.Ordered(_visible).Select(id => _cards[id]));
        }
        finally { _setting = setting; }
    }

    private View? Capture()
    {
        if (_restore is not null) return _restore;
        if (!IsLoaded || Scroller is not { } scroll) return null;
        var input = IsKeyboardFocusWithin ? Keyboard.FocusedElement : null;
        var focused = Hit(input).Row?.Entry;
        if (scroll.VerticalOffset <= 0) return new View(0, null, 0, focused, input);
        var presenter = scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) as ScrollContentPresenter;
        if (presenter is null) return new View(scroll.VerticalOffset, null, 0, focused, input);
        foreach (var entry in _rows)
        {
            if (ItemContainerGenerator.ContainerFromItem(entry) is not Row row || !presenter.IsAncestorOf(row)) continue;
            var y = row.TranslatePoint(new Point(0, 0), presenter).Y;
            if (y + row.ActualHeight > 0 && y < presenter.ActualHeight)
                return new View(scroll.VerticalOffset, entry, y, focused, input);
        }
        return new View(scroll.VerticalOffset, null, 0, focused, input);
    }

    private void Restore(View? view)
    {
        if (view is null) return;
        _restore = view with { FocusAfterChange = Keyboard.FocusedElement };
        if (_restoring is not null) return;
        _restoring = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var state = _restore;
            _restore = null;
            _restoring = null;
            if (state is null || Scroller is not { } scroll || !IsLoaded) return;
            var focus = state.Focused;
            // Taking the focus would close the list's own menu.
            if (focus is not null && !_popup.IsOpen && (IsKeyboardFocusWithin || Keyboard.FocusedElement == state.FocusAfterChange) &&
                (Hit(Keyboard.FocusedElement).Row?.Entry != focus ||
                    (state.Input is UIElement { IsVisible: true } && Keyboard.FocusedElement != state.Input)))
            {
                if (!_rows.Contains(focus)) focus = _rows.FirstOrDefault(row => row.Id is not null && _selection.Contains(row.Id))
                    ?? _rows.FirstOrDefault(row => row.Id is not null || row.Section?.CanFold == true);
                if (focus is not null) FocusEntry(focus, state.Input);
                else Focus();
            }
            var offset = state.Offset;
            if (state.Anchor is { } anchor && _rows.Contains(anchor) &&
                scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) is ScrollContentPresenter presenter)
            {
                if (ItemContainerGenerator.ContainerFromItem(anchor) is not Row)
                {
                    ScrollIntoView(anchor);
                    UpdateLayout();
                }
                if (ItemContainerGenerator.ContainerFromItem(anchor) is Row row && presenter.IsAncestorOf(row))
                    offset = scroll.VerticalOffset + row.TranslatePoint(new Point(0, 0), presenter).Y - state.Top;
            }
            if (Math.Abs(offset - scroll.VerticalOffset) > 0.1) scroll.ScrollToVerticalOffset(Math.Max(0, offset));
        });
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ListPeer(this);

    private sealed class Row : ListBoxItem
    {
        public static readonly ControlTemplate PlainTemplate =
            new(typeof(ListBoxItem)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        public Entry? Entry { get; set; }

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == IsEnabledProperty) Opacity = IsEnabled ? 1 : 0.6;
        }
    }

    private sealed class Entry
    {
        public string? Id { get; }
        public T Value { get; set; } = default!;
        public SectionState? Section { get; }
        public UIElement? Spacer { get; }
        public bool Open { get; set; }
        public UIElement? Content { get; set; }

        public Entry(string id, T value) => (Id, Value) = (id, value);
        public Entry(SectionState section) => Section = section;
        public Entry(UIElement spacer) => Spacer = spacer;
    }

    private sealed class SectionState
    {
        public string Id { get; }
        public string Heading { get; set; }
        public bool CanFold { get; set; }
        public bool Open { get; set; }
        public Entry Header { get; }
        public List<Entry> Items { get; set; } = [];

        public SectionState(Section section)
        {
            (Id, Heading, CanFold, Open) = (section.Id, section.Heading, section.CanFold, !section.CanFold || section.InitiallyOpen);
            Header = new Entry(this);
        }
    }

    private sealed record View(double Offset, Entry? Anchor, double Top, Entry? Focused, IInputElement? Input,
        IInputElement? FocusAfterChange = null);

    private sealed class ListPeer(CardList<T> list) : ListBoxAutomationPeer(list)
    {
        private readonly ConditionalWeakTable<Entry, EntryPeer> _peers = new();

        protected override ItemAutomationPeer CreateItemAutomationPeer(object item)
        {
            var entry = (Entry)item;
            var peer = new EntryPeer(list, entry, this);
            _peers.AddOrUpdate(entry, peer);
            return peer;
        }

        public void Expanded(Entry entry, bool open)
        {
            if (_peers.TryGetValue(entry, out var peer))
                peer.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                    open ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded,
                    open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
        }
    }

    private sealed class EntryPeer(CardList<T> list, Entry entry, ListPeer parent)
        : ListBoxItemAutomationPeer(entry, parent), ISelectionItemProvider, IExpandCollapseProvider, IInvokeProvider
    {
        protected override string GetNameCore() => list.NameOf(entry);
        protected override AutomationControlType GetAutomationControlTypeCore() =>
            entry.Section is { CanFold: true } ? AutomationControlType.Button :
            entry.Section is not null ? AutomationControlType.Header : base.GetAutomationControlTypeCore();
        protected override bool IsControlElementCore() => entry.Spacer is null;
        protected override bool IsContentElementCore() => entry.Spacer is null;

        public override object? GetPattern(PatternInterface patternInterface) => patternInterface switch
        {
            PatternInterface.SelectionItem => entry.Id is null ? null : this,
            PatternInterface.ExpandCollapse => entry.Id is not null || entry.Section?.CanFold == true ? this : null,
            PatternInterface.Invoke => entry.Id is not null ? this : null,
            _ => base.GetPattern(patternInterface)
        };

        bool ISelectionItemProvider.IsSelected => list._selection.Contains(entry.Id!);
        IRawElementProviderSimple ISelectionItemProvider.SelectionContainer => ProviderFromPeer(parent);
        void ISelectionItemProvider.Select() => Select(add: false);
        void ISelectionItemProvider.AddToSelection() => Select(add: true);
        void ISelectionItemProvider.RemoveFromSelection()
        {
            CheckEnabled();
            var before = list._selection.Ordered(list._visible);
            list._selection.Remove(entry.Id!);
            list.ApplySelection(before, user: true);
        }

        ExpandCollapseState IExpandCollapseProvider.ExpandCollapseState =>
            (entry.Section?.Open ?? entry.Open) ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
        void IExpandCollapseProvider.Expand() => Expand(true);
        void IExpandCollapseProvider.Collapse() => Expand(false);
        void IInvokeProvider.Invoke()
        {
            CheckEnabled();
            if (list._selection.Contains(entry.Id!)) list.Activate();
            else list._activate(Array.AsReadOnly(new[] { entry.Id! }));
        }

        private void Select(bool add)
        {
            CheckEnabled();
            var before = list._selection.Ordered(list._visible);
            list._selection.Select(entry.Id!, add);
            list.ApplySelection(before, user: true);
        }

        private void Expand(bool open)
        {
            CheckEnabled();
            if (entry.Section is { } section) list.Fold(section, open, user: true);
            else list.Open(entry, open, user: true);
        }

        private void CheckEnabled()
        {
            if (!list.IsEnabled) throw new ElementNotEnabledException();
            if (!list._rows.Contains(entry)) throw new ElementNotAvailableException();
        }
    }
}
