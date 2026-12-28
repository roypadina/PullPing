using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using PadinaDesign;

namespace PullPing.App.Parts;

internal sealed class SideBar : ScrollViewer
{
    internal sealed record Item(string Id, string Title, string Glyph, int Count = 0, bool IsNew = false, bool Enabled = true);
    internal sealed record Group(string Id, string Title, IReadOnlyList<Item> Items, ImageSource? Picture = null,
        string Warning = "", bool IsNew = false, bool CanFold = true, bool InitiallyOpen = true);

    private readonly StackPanel _stack = new();
    private readonly Dictionary<string, Row> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Row> _groups = new(StringComparer.Ordinal);
    private readonly Action<string?> _changed;
    private readonly Action<string, bool>? _folded;
    private readonly Func<string, IEnumerable<PDMenuEntry?>>? _menu;
    private readonly PartMenu _popup = new();
    private string? _selected;

    public SideBar(string name, Action<string?> changed, Action<string, bool>? folded = null,
        Func<string, IEnumerable<PDMenuEntry?>>? menu = null)
    {
        (_changed, _folded, _menu) = (changed, folded, menu);
        Focusable = false;
        Padding = new Thickness(9, 8, 9, 8);
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        this.Named(name).Color(BackgroundProperty, PDColor.Hero);
        Content = _stack;
        Unloaded += (_, _) => _popup.Close();
    }

    public string? Selected
    {
        get => _selected;
        set
        {
            var next = value is not null && _items.ContainsKey(value) ? value : null;
            if (next == _selected) return;
            var old = _selected;
            _selected = next;
            if (old is not null && _items.TryGetValue(old, out var previous)) previous.ShowSelection(false);
            if (next is not null) _items[next].ShowSelection(true);
        }
    }

    public void Set(IReadOnlyList<Group> groups)
    {
        var focus = Rows().FirstOrDefault(row => row.IsKeyboardFocusWithin);
        var offset = VerticalOffset;
        var folds = _groups.Where(pair => pair.Value.CanFold).ToDictionary(pair => pair.Key, pair => pair.Value.Open, StringComparer.Ordinal);
        _popup.Close();
        _stack.Children.Clear();
        _items.Clear();
        _groups.Clear();
        foreach (var group in groups)
        {
            var body = new StackPanel();
            var heading = new Row(this, group.Id, group.Title, group.CanFold)
            {
                Body = body, Open = !group.CanFold || folds.GetValueOrDefault(group.Id, group.InitiallyOpen),
                Focusable = group.CanFold, IsTabStop = group.CanFold
            };
            _groups.Add(group.Id, heading);
            UIElement? picture = group.Picture is null ? null : new Image { Source = group.Picture, Width = 16, Height = 16, Stretch = Stretch.UniformToFill, Margin = new Thickness(0, 0, 6, 0) };
            var words = PD.Said(group.Title, PDFont.BodyStrong);
            var status = group.Warning.Length > 0 ? ", " + group.Warning : "";
            heading.FoldName = group.Title + status;
            if (group.IsNew) heading.NewDot = PartLook.Dot();
            heading.Heading(2);
            heading.Content = PD.Fill(words, left: PD.H(6, heading.Chevron, picture),
                right: PD.H(6, heading.NewDot,
                    group.Warning.Length > 0 ? PD.Icon(PDGlyph.Warning, 14, PDColor.RoleInk(PDRole.Fix)).Tip(group.Warning) : null));
            heading.ShowFold();
            if (group.CanFold) _stack.Children.Add(heading);
            else
            {
                var label = (UIElement)heading.Content;
                heading.Content = null;
                _stack.Children.Add(new Border { Child = label, Padding = new Thickness(6, 4, 6, 4) });
            }
            foreach (var item in group.Items)
            {
                var row = new Row(this, item.Id, item.Title, false) { Group = heading, IsEnabled = item.Enabled };
                var count = item.Count > 0 ? PD.Text($"{item.Count}", PDFont.SmallStrong, PDColor.Accent).Margin(4, 0, 0) : null;
                row.Content = PD.Fill(PD.Said(item.Title, PDFont.BodyStrong),
                    left: AppIcons.Icon(item.Glyph, 14, PDColor.SecondaryInk).Margin(0, 0, 8),
                    right: PD.H(6, item.IsNew ? PartLook.Dot() : null, count));
                row.Named(item.Title + (item.Count > 0 ? $", {item.Count}" : "") + (item.IsNew ? ", new" : "")).Tip(item.Title);
                _items.Add(item.Id, row);
                body.Children.Add(row);
            }
            _stack.Children.Add(body);
        }
        var selected = _selected;
        _selected = null;
        Selected = selected;
        if (focus is not null)
        {
            var next = focus.Group is null ? _groups.GetValueOrDefault(focus.Id) : _items.GetValueOrDefault(focus.Id);
            if (next?.Group is { Open: false } group) next = group;
            if (!FocusRow(next)) FocusRow(Rows().FirstOrDefault(row => row.Focusable && row.IsEnabled && row.IsVisible));
        }
        if (offset > 0) ScrollToVerticalOffset(offset);
    }

    public void SetOpen(string id, bool open)
    {
        if (_groups.TryGetValue(id, out var row)) Fold(row, open, user: false);
    }

    private IEnumerable<Row> Rows()
    {
        foreach (var group in _stack.Children.OfType<FrameworkElement>())
        {
            if (group is Row heading) yield return heading;
            if (group is StackPanel body && body.Visibility == Visibility.Visible)
                foreach (Row row in body.Children) yield return row;
        }
    }

    private void Choose(Row row)
    {
        if (row.Id == Selected) return;
        Selected = row.Id;
        _changed(row.Id);
    }

    private void Fold(Row row, bool open, bool user)
    {
        if (!row.CanFold || row.Open == open) return;
        var focused = row.Body!.IsKeyboardFocusWithin;
        row.Open = open;
        row.ShowFold();
        if (!open && focused) FocusRow(row);
        if (user) _folded?.Invoke(row.Id, open);
    }

    private bool ShowMenu(Row row, bool keyboard)
    {
        if (_menu is null || row.Group is null) return false;
        Choose(row);
        if (!_items.TryGetValue(row.Id, out var target)) return false;
        return _popup.Show(target, _menu(row.Id), keyboard ? PlacementMode.Bottom : PlacementMode.MousePoint);
    }

    private static bool FocusRow(Row? row)
    {
        if (row?.Focus() != true) return false;
        row.BringIntoView();
        return true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.OriginalSource is not Row row || !ReferenceEquals(row.Owner, this)) return;
        switch (e.Key)
        {
            case Key.Up:
            case Key.Down:
            case Key.Home:
            case Key.End:
                var rows = Rows().Where(r => r.Focusable && r.IsEnabled).ToList();
                var index = rows.IndexOf(row);
                var target = e.Key switch
                {
                    Key.Home => 0,
                    Key.End => rows.Count - 1,
                    Key.Up => index - 1,
                    _ => index + 1
                };
                if (target >= 0 && target < rows.Count && FocusRow(rows[target]) && rows[target].Group is not null)
                    Choose(rows[target]);
                e.Handled = true;
                break;
            case Key.Left:
            case Key.Right:
                var open = PartLook.TowardEnd(e.Key, FlowDirection);
                if (row.CanFold)
                {
                    if (open && row.Open && row.Body!.Children.OfType<Row>().FirstOrDefault(item => item.IsEnabled) is { } first)
                    {
                        if (FocusRow(first)) Choose(first);
                    }
                    else Fold(row, open, user: true);
                }
                else if (!open && row.Group is { CanFold: true } group)
                {
                    Fold(group, false, user: true);
                }
                else return;
                e.Handled = true;
                break;
            case Key.Apps:
            case Key.F10 when Keyboard.Modifiers == ModifierKeys.Shift:
                e.Handled = ShowMenu(row, keyboard: true);
                break;
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SideBarPeer(this);

    private sealed class Row : Button
    {
        public SideBar Owner { get; }
        public string Id { get; }
        public Row? Group { get; init; }
        public StackPanel? Body { get; init; }
        public bool CanFold { get; }
        public bool Open { get; set; }
        public string FoldName { get; set; } = "";
        public Ellipse? NewDot { get; set; }
        public TextBlock? Chevron { get; }

        public Row(SideBar owner, string id, string title, bool canFold)
        {
            (Owner, Id, CanFold) = (owner, id, canFold);
            MinHeight = 32;
            Padding = new Thickness(8, 4, 8, 4);
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            SetResourceReference(StyleProperty, "PD.Plain");
            if (canFold) Chevron = PartLook.Chevron();
            this.Tip(title);
        }

        public void ShowSelection(bool selected)
        {
            if (selected) SetResourceReference(BackgroundProperty, PDColor.Track);
            else ClearValue(BackgroundProperty);
            if (UIElementAutomationPeer.FromElement(this) is RowPeer peer)
                peer.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, !selected, selected);
        }

        public void ShowFold()
        {
            Body!.Visibility = Open ? Visibility.Visible : Visibility.Collapsed;
            var newInGroup = NewDot is not null && (!CanFold || !Open);
            if (NewDot is not null) NewDot.Visibility = newInGroup ? Visibility.Visible : Visibility.Collapsed;
            this.Named(FoldName + (newInGroup ? ", new" : ""));
            if (Chevron is null) return;
            Chevron.Text = Open ? PDGlyph.Down : PDGlyph.Right;
            this.Tip(Open ? $"Hide {FoldName}" : $"Show {FoldName}");
            if (UIElementAutomationPeer.FromElement(this) is RowPeer peer)
                peer.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                    Open ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded,
                    Open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
        }

        protected override void OnClick()
        {
            if (CanFold) Owner.Fold(this, !Open, user: true);
            else Owner.Choose(this);
            base.OnClick();
        }

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonUp(e);
            if (Owner._menu is null || Group is null) return;
            Focus();
            e.Handled = Owner.ShowMenu(this, keyboard: false);
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new RowPeer(this);
    }

    private sealed class SideBarPeer(SideBar owner) : ScrollViewerAutomationPeer(owner), ISelectionProvider
    {
        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Selection ? this : base.GetPattern(patternInterface);

        bool ISelectionProvider.CanSelectMultiple => false;
        bool ISelectionProvider.IsSelectionRequired => false;
        IRawElementProviderSimple[] ISelectionProvider.GetSelection() =>
            owner.Selected is { } id && CreatePeerForElement(owner._items[id]) is { } peer ? [ProviderFromPeer(peer)] : [];
    }

    private sealed class RowPeer(Row row) : ButtonAutomationPeer(row), ISelectionItemProvider, IExpandCollapseProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() =>
            row.Group is null ? AutomationControlType.Button : AutomationControlType.ListItem;

        public override object? GetPattern(PatternInterface patternInterface) => patternInterface switch
        {
            PatternInterface.SelectionItem when row.Group is not null => this,
            PatternInterface.ExpandCollapse when row.CanFold => this,
            _ => base.GetPattern(patternInterface)
        };

        bool ISelectionItemProvider.IsSelected => row.Owner.Selected == row.Id;
        IRawElementProviderSimple ISelectionItemProvider.SelectionContainer => ProviderFromPeer(CreatePeerForElement(row.Owner));
        void ISelectionItemProvider.Select() => Select();
        void ISelectionItemProvider.AddToSelection() => Select();
        void ISelectionItemProvider.RemoveFromSelection()
        {
            CheckEnabled();
            if (row.Owner.Selected != row.Id) return;
            row.Owner.Selected = null;
            row.Owner._changed(null);
        }

        ExpandCollapseState IExpandCollapseProvider.ExpandCollapseState =>
            row.Open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
        void IExpandCollapseProvider.Expand() => Fold(true);
        void IExpandCollapseProvider.Collapse() => Fold(false);

        private void CheckEnabled()
        {
            if (!row.IsEnabled) throw new ElementNotEnabledException();
        }

        private void Select()
        {
            CheckEnabled();
            row.Owner.Choose(row);
        }

        private void Fold(bool open)
        {
            CheckEnabled();
            row.Owner.Fold(row, open, user: true);
        }
    }
}

internal static class PartLook
{
    public static bool TowardEnd(Key key, FlowDirection direction) =>
        key == (direction == FlowDirection.RightToLeft ? Key.Left : Key.Right);

    public static Ellipse Dot() => new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center }
        .Color(Shape.FillProperty, PDColor.Accent);

    public static TextBlock Chevron()
    {
        var chevron = PD.Icon(PDGlyph.Right, 10, PDColor.SecondaryInk);
        chevron.RenderTransformOrigin = new Point(0.5, 0.5);
        var style = new Style(typeof(TextBlock));
        style.Triggers.Add(new MultiTrigger
        {
            Conditions = { new System.Windows.Condition(FrameworkElement.FlowDirectionProperty, FlowDirection.RightToLeft), new System.Windows.Condition(TextBlock.TextProperty, PDGlyph.Right) },
            Setters = { new Setter(UIElement.RenderTransformProperty, new ScaleTransform(-1, 1)) }
        });
        chevron.Style = style;
        return chevron;
    }
}

internal sealed class PartMenu(Action<bool>? changed = null)
{
    private ContextMenu? _menu;
    public bool IsOpen => _menu?.IsOpen == true;

    public bool Show(FrameworkElement from, IEnumerable<PDMenuEntry?> entries, PlacementMode placement)
    {
        Close();
        var menu = PDMenu.Make(entries);
        if (menu.Items.Count == 0) return false;
        menu.FlowDirection = from.FlowDirection;
        menu.PlacementTarget = from;
        menu.Placement = placement;
        menu.Closed += Closed;
        _menu = menu;
        menu.IsOpen = true;
        changed?.Invoke(true);
        return true;
    }

    public void Close()
    {
        if (_menu is not { } menu) return;
        menu.Closed -= Closed;
        _menu = null;
        menu.IsOpen = false;
        menu.PlacementTarget = null;
        changed?.Invoke(false);
    }

    private void Closed(object sender, RoutedEventArgs e)
    {
        Release((ContextMenu)sender);
        changed?.Invoke(false);
    }

    private void Release(ContextMenu menu)
    {
        menu.Closed -= Closed;
        menu.PlacementTarget = null;
        if (_menu == menu) _menu = null;
    }
}
