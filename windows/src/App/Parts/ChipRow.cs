using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using PadinaDesign;

namespace PullPing.App.Parts;

internal sealed class ChipRow : Panel
{
    internal sealed record Option(string Id, string Title, int? Count = null, bool IsNew = false, string Tip = "", bool Enabled = true);

    private const double Gap = 6;
    private const double FocusInset = 3;
    private readonly Action<string?> _changed;
    private readonly Func<IEnumerable<PDMenuEntry?>>? _extra;
    private readonly PartMenu _menu;
    private readonly Slot _more;
    private Slot[] _options = [];
    private Slot[] _hidden = [];
    private string? _selected;
    private bool _moreNew;
    private DispatcherOperation? _focus;

    public ChipRow(string name, Action<string?> changed, Func<IEnumerable<PDMenuEntry?>>? extra = null)
    {
        (_changed, _extra) = (changed, extra);
        _more = new Slot(this, null);
        _menu = new PartMenu(open => _more.MenuChanged(open));
        this.Named(name);
        ClipToBounds = true;
        _more.Fill(chosen: false, isNew: false);
        Children.Add(_more);
        Unloaded += (_, _) =>
        {
            _focus?.Abort();
            _menu.Close();
        };
    }

    public string? Selected
    {
        get => _selected;
        set
        {
            var next = Find(value);
            if (next?.Option!.Id == _selected) return;
            var previous = Find(_selected);
            _selected = next?.Option!.Id;
            previous?.Fill(chosen: false);
            next?.Fill(chosen: true);
            previous?.SelectionChanged(false);
            next?.SelectionChanged(true);
            InvalidateMeasure();
        }
    }

    public void Set(IReadOnlyList<Option> options)
    {
        var selected = _selected;
        var focused = _options.FirstOrDefault(slot => slot.IsKeyboardFocusWithin);
        var old = _options.ToDictionary(slot => slot.Option!.Id, StringComparer.Ordinal);
        var slots = options.Select(option => old.TryGetValue(option.Id, out var slot) && slot.Option == option
            ? slot : new Slot(this, option)).ToArray();
        if (slots.SequenceEqual(_options)) return;
        _menu.Close();
        var kept = slots.ToHashSet();
        foreach (var slot in _options)
            if (!kept.Contains(slot)) Children.Remove(slot);
        for (var i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            if (Children[i] == slot) continue;
            var index = Children.IndexOf(slot);
            if (index >= 0) Children.RemoveAt(index);
            else slot.Fill(slot.Option!.Id == selected);
            Children.Insert(i, slot);
        }
        _options = slots;
        _selected = Find(selected)?.Option!.Id;
        if (focused is not null && !focused.IsKeyboardFocusWithin) QueueFocus(Find(focused.Option!.Id));
        InvalidateMeasure();
    }

    private Slot? Find(string? id) => id is null ? null : _options.FirstOrDefault(slot => slot.Option!.Id == id);

    private void Choose(string? id)
    {
        if (Selected == id) return;
        Selected = id;
        _changed(Selected);
    }

    private void OpenMore()
    {
        var entries = _hidden.Select(slot =>
        {
            var option = slot.Option!;
            var text = option.Count is { } count ? $"{count} {option.Title}" : option.Title;
            if (option.IsNew) text += " · New";
            return new PDMenuEntry(text, () => Choose(option.Id), On: Selected == option.Id, Enabled: option.Enabled);
        }).Cast<PDMenuEntry?>().ToList();
        if (_extra is not null)
        {
            if (entries.Count > 0) entries.Add(null);
            entries.AddRange(_extra());
        }
        _menu.Show(_more, entries, PlacementMode.Bottom);
    }

    private Slot[] Fit(double room, out double width)
    {
        double FullWidth(IEnumerable<Slot> slots) => slots.Sum(slot => slot.DesiredSize.Width + Gap) - Gap;
        width = _options.Length == 0 ? 0 : FullWidth(_options);
        if (_extra is null && width <= room) return _options;
        var selected = Find(Selected);
        var slots = new List<Slot>();
        width = _more.DesiredSize.Width + (selected is null ? 0 : selected.DesiredSize.Width + Gap);
        foreach (var slot in _options)
        {
            if (slot == selected)
            {
                slots.Add(slot);
                continue;
            }
            var next = width + slot.DesiredSize.Width + Gap;
            if (next > room) break;
            width = next;
            slots.Add(slot);
        }
        if (selected is not null && !slots.Contains(selected)) slots.Add(selected);
        slots.Add(_more);
        return [.. slots];
    }

    protected override Size MeasureOverride(Size room)
    {
        foreach (Slot slot in Children) slot.Measure(new Size(double.PositiveInfinity, room.Height));
        var slots = Fit(Math.Max(0, room.Width - 2 * FocusInset), out var width);
        var height = slots.Length == 0 ? 0 : slots.Max(slot => slot.DesiredSize.Height) + 2 * FocusInset;
        return new Size(Math.Min(width + (slots.Length == 0 ? 0 : 2 * FocusInset), room.Width), height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var inside = Math.Max(0, size.Width - 2 * FocusInset);
        var slots = Fit(inside, out var width);
        var visible = slots.ToHashSet();
        var hidden = _options.Where(slot => !visible.Contains(slot)).ToArray();
        if (_menu.IsOpen && !_hidden.SequenceEqual(hidden)) _menu.Close();
        _hidden = hidden;
        var newInMenu = _hidden.Any(slot => slot.Option!.IsNew);
        if (_moreNew != newInMenu)
        {
            _moreNew = newInMenu;
            _more.Fill(chosen: false, isNew: newInMenu);
        }
        foreach (Slot slot in Children)
        {
            var hidingFocus = !visible.Contains(slot) && slot.IsKeyboardFocusWithin;
            slot.Visibility = visible.Contains(slot) ? Visibility.Visible : Visibility.Hidden;
            if (hidingFocus) QueueFocus(null);
        }
        if (!visible.Contains(_more)) _menu.Close();
        var constrained = width > inside;
        var gap = slots.Length == 2 && constrained ? Math.Min(Gap, inside / 8) : Gap;
        double x = FocusInset;
        foreach (var slot in slots)
        {
            // At very narrow widths leave room for both the selected chip and the overflow button.
            var allocated = constrained && slots.Length == 2
                ? Math.Max(0, inside - gap) * slot.DesiredSize.Width / Math.Max(1, width - Gap)
                : Math.Min(slot.DesiredSize.Width, inside);
            slot.ClipToBounds = constrained;
            slot.Arrange(new Rect(x, FocusInset, allocated, Math.Max(0, size.Height - 2 * FocusInset)));
            x += allocated + gap;
        }
        return size;
    }

    private void QueueFocus(Slot? slot)
    {
        _focus?.Abort();
        var focusAfterChange = Keyboard.FocusedElement;
        _focus = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            _focus = null;
            if (!IsLoaded || (!IsKeyboardFocusWithin && Keyboard.FocusedElement != focusAfterChange)) return;
            foreach (var target in new[] { slot, Find(Selected), _more }.Concat(_options))
                if (target is { IsVisible: true, IsEnabled: true } && target.Button.Focus()) break;
        });
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.Key is not (Key.Left or Key.Right or Key.Home or Key.End or Key.Down)) return;
        if (e.Key == Key.Down)
        {
            if (!_more.IsKeyboardFocusWithin) return;
            OpenMore();
            e.Handled = true;
            return;
        }
        var slots = Children.OfType<Slot>().Where(slot => slot.IsVisible && slot.IsEnabled).ToList();
        var index = slots.FindIndex(slot => slot.IsKeyboardFocusWithin);
        if (index < 0) return;
        var next = e.Key switch
        {
            Key.Home => 0,
            Key.End => slots.Count - 1,
            _ => index + (PartLook.TowardEnd(e.Key, FlowDirection) ? 1 : -1)
        };
        if (next >= 0 && next < slots.Count) slots[next].Button.Focus();
        e.Handled = true;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new RowPeer(this);

    private sealed class Slot : Decorator
    {
        public ChipRow Row { get; }
        public Option? Option { get; }
        public PDChip Button => (PDChip)Child;

        public Slot(ChipRow row, Option? option)
        {
            (Row, Option) = (row, option);
            IsEnabled = option?.Enabled ?? true;
        }

        public void Fill(bool chosen, bool isNew = false)
        {
            var focused = IsKeyboardFocusWithin;
            var title = Option?.Title ?? "More";
            var tip = Option?.Tip is { Length: > 0 } words ? words : title;
            var chip = new PDChip(title, Option is null ? Row.OpenMore : () => Row.Choose(Option.Id), tip,
                Option?.Count, chosen, chevron: Option is null, isNew: Option?.IsNew ?? isNew);
            this.Named(AutomationProperties.GetName(chip), tip);
            Child = chip;
            if (UIElementAutomationPeer.FromElement(this) is SlotPeer peer) peer.ConnectFocus();
            if (focused) Row.QueueFocus(this);
        }

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == IsEnabledProperty) Opacity = IsEnabled ? 1 : 0.5;
        }

        public void SelectionChanged(bool selected)
        {
            if (UIElementAutomationPeer.FromElement(this) is SlotPeer peer)
                peer.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, !selected, selected);
        }

        public void MenuChanged(bool open)
        {
            if (UIElementAutomationPeer.FromElement(this) is SlotPeer peer)
                peer.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                    open ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded,
                    open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
        }

        protected override AutomationPeer OnCreateAutomationPeer()
        {
            var peer = new SlotPeer(this);
            peer.ConnectFocus();
            return peer;
        }
    }

    private sealed class RowPeer(ChipRow row) : FrameworkElementAutomationPeer(row), ISelectionProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;
        protected override List<AutomationPeer> GetChildrenCore() =>
            row.Children.OfType<Slot>().Where(slot => slot.IsVisible).Select(CreatePeerForElement).ToList();
        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Selection ? this : base.GetPattern(patternInterface);

        bool ISelectionProvider.CanSelectMultiple => false;
        bool ISelectionProvider.IsSelectionRequired => false;
        IRawElementProviderSimple[] ISelectionProvider.GetSelection() =>
            row.Find(row.Selected) is { } slot ? [ProviderFromPeer(CreatePeerForElement(slot))] : [];
    }

    private sealed class SlotPeer(Slot slot) : FrameworkElementAutomationPeer(slot), ISelectionItemProvider, IExpandCollapseProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() =>
            slot.Option is null ? AutomationControlType.Button : AutomationControlType.ListItem;
        protected override List<AutomationPeer>? GetChildrenCore() => null;
        protected override bool IsKeyboardFocusableCore() => slot.Button.Focusable && slot.Button.IsEnabled;
        protected override bool HasKeyboardFocusCore() => slot.Button.IsKeyboardFocused;
        protected override void SetFocusCore() => slot.Button.Focus();

        public void ConnectFocus() => CreatePeerForElement(slot.Button).EventsSource = this;

        public override object? GetPattern(PatternInterface patternInterface) => patternInterface switch
        {
            PatternInterface.SelectionItem when slot.Option is not null => this,
            PatternInterface.ExpandCollapse when slot.Option is null => this,
            _ => base.GetPattern(patternInterface)
        };

        bool ISelectionItemProvider.IsSelected => slot.Option?.Id == slot.Row.Selected;
        IRawElementProviderSimple ISelectionItemProvider.SelectionContainer => ProviderFromPeer(CreatePeerForElement(slot.Row));
        void ISelectionItemProvider.Select() => Select();
        void ISelectionItemProvider.AddToSelection() => Select();
        void ISelectionItemProvider.RemoveFromSelection()
        {
            CheckEnabled();
            if (slot.Option?.Id == slot.Row.Selected) slot.Row.Choose(null);
        }

        ExpandCollapseState IExpandCollapseProvider.ExpandCollapseState =>
            slot.Row._menu.IsOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
        void IExpandCollapseProvider.Expand()
        {
            CheckEnabled();
            if (!slot.Row._menu.IsOpen) slot.Row.OpenMore();
        }
        void IExpandCollapseProvider.Collapse()
        {
            CheckEnabled();
            slot.Row._menu.Close();
        }

        private void Select()
        {
            CheckEnabled();
            slot.Row.Choose(slot.Option!.Id);
        }

        private void CheckEnabled()
        {
            if (!slot.IsEnabled) throw new ElementNotEnabledException();
        }
    }
}
