using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PadinaDesign;
using static PadinaDesign.PD;

namespace PullPing.App.Parts;

internal sealed record NoticeGroupItem(string Id, NoticeContent Content, bool Urgent = false);

internal sealed class NoticeGroup : Border
{
    private const int MaxRows = 5;
    private readonly bool _compact, _alwaysOpen;
    private readonly Action _dismiss;
    private readonly Border _header = new(), _footerButton = new();
    private readonly TextBlock _more = Text("", PDFont.Meta, PDColor.SecondaryInk);
    private readonly GroupLayout _layout;
    private readonly Dictionary<RowKey, NoticeRow> _visible = [];
    private readonly HashSet<RowKey> _closed = [];
    private RowKey? _expanded;
    private ImmutableList<NoticeGroupItem> _rows = [];
    private NoticeContent _content;

    public NoticeGroup(NoticeContent content, ImmutableList<NoticeGroupItem> rows, Action onDismiss,
        double room = double.PositiveInfinity, bool compact = false, bool alwaysOpen = false)
    {
        (_content, _dismiss, _compact, _alwaysOpen) = (content, onDismiss, compact, alwaysOpen);
        _layout = new GroupLayout(_header, Fill(_more, right: _footerButton).Margin(7, 0, 4), ShowMore)
        {
            Margin = new Thickness(7, 0, 3, 0)
        };
        Child = new NoticeFrame(_layout, gradient: true, NoticeFrame.IslandRadius);
        VerticalAlignment = VerticalAlignment.Bottom;
        HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);
        SetRoom(room);
        Set(content, rows);
    }

    public string Announcement => string.Join(", ", new[] { _content.Spoken }.Concat(_rows.Select(row => row.Content.Spoken)));

    // Room is the card height within the host's shadow inset.
    public void SetRoom(double room)
    {
        _layout.Room = room;
        _layout.InvalidateMeasure();
    }

    public void Set(NoticeContent content, ImmutableList<NoticeGroupItem> rows)
    {
        _content = content;
        _rows = rows;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = rows.Select((row, index) => row.Id.Length > 0 && seen.Add(row.Id) ? new RowKey(row.Id, -1) : new RowKey("", index)).ToArray();
        _closed.IntersectWith(keys);
        if (_expanded is { } expanded && !keys.Contains(expanded)) _expanded = null;
        var wanted = keys.Take(MaxRows).ToHashSet();
        foreach (var key in _visible.Keys.Where(k => !wanted.Contains(k)).ToArray()) _visible.Remove(key);
        var visible = new List<NoticeRow>();
        for (var i = 0; i < wanted.Count; i++)
        {
            var key = keys[i];
            var row = rows[i];
            if (!_visible.TryGetValue(key, out var view))
            {
                view = new NoticeRow(_compact, _alwaysOpen ? null : open => SetRowOpen(key, open));
                _visible.Add(key, view);
            }
            view.Set(row, IsOpen(key, row));
            visible.Add(view);
        }

        var close = new NoticeAction(content.Close?.Title ?? "Close All", content.Close?.Tip ?? "Close every notification; nothing else changes",
            CloseAll, Disabled: content.Close?.Disabled ?? false);
        // The block's title: a second line fits the header.
        var state = NoticeDrawing.Wrapped(content.StateDetail is null ? Said(content.State, PDFont.BodyStrong)
            : Runs(PDFont.Meta, (content.State, PDColor.Ink, true), (" · " + content.StateDetail, PDColor.SecondaryInk, false)), NoticeDrawing.ClosedLines);
        var heading = Fill(state.Heading(2), left: H(7, NoticeDrawing.Source(content),
            Text("·", PDFont.Meta, PDColor.SecondaryInk), Icon(content.Glyph, 13, PDColor.RoleInk(content.Role))).Margin(0, 0, 7),
            right: ActionRow.Control(close).Margin(4));
        heading.MinHeight = 36;
        _header.Child = heading.Margin(7, 0, 4);

        var primary = content.Primary;
        if (primary is not null && rows.Any(r => r.Content.Primary?.Short is not null)) primary = primary with { Prominent = false };
        _footerButton.Child = primary is null ? null : ActionRow.Control(primary);
        _layout.SetRows(visible, rows.Count);
        this.Named(Announcement);
    }

    public void Announce() => UIElementAutomationPeer.CreatePeerForElement(this)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    private void CloseAll()
    {
        foreach (var row in _rows)
            if (row.Content.Close is { Disabled: false, Run: { } close }) close();
        _dismiss();
    }

    // A row with nothing more to show is never open.
    private bool IsOpen(RowKey key, NoticeGroupItem row) => NoticeRow.HasMore(row.Content, _compact)
        && (_alwaysOpen || _expanded == key || row.Urgent && !_closed.Contains(key));

    private void SetRowOpen(RowKey key, bool open)
    {
        if (!IsEnabled || !_visible.TryGetValue(key, out var row) || row.Open == open) return;
        if (open)
        {
            _expanded = key;
            _closed.Remove(key);
        }
        else
        {
            if (_expanded == key) _expanded = null;
            if (row.Item.Urgent) _closed.Add(key);
        }
        foreach (var (id, view) in _visible) view.SetOpen(IsOpen(id, view.Item));
    }

    private void ShowMore(int more, FrameworkElement footer)
    {
        var text = more > 0 ? $"+{more} more" : "";
        if (_more.Text != text) _more.Text = text;
        var show = more > 0 || !_compact;
        _footerButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        footer.MinHeight = !_compact ? 44 : show ? 38 : 7;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(NoticeGroup group) : FrameworkElementAutomationPeer(group)
    {
        protected override string GetClassNameCore() => nameof(NoticeGroup);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
    }

    private readonly record struct RowKey(string Id, int Index);

    private sealed class GroupLayout : Panel
    {
        private readonly FrameworkElement _header, _footer;
        private readonly Action<int, FrameworkElement> _showMore;
        private IReadOnlyList<NoticeRow> _rows = [];
        private int _count, _shown;

        public GroupLayout(FrameworkElement header, FrameworkElement footer, Action<int, FrameworkElement> showMore)
        {
            (_header, _footer, _showMore) = (header, footer, showMore);
            Children.Add(header);
            Children.Add(footer);
        }

        public double Room { get; set; }

        public void SetRows(IReadOnlyList<NoticeRow> rows, int count)
        {
            if (!_rows.SequenceEqual(rows))
            {
                foreach (var row in _rows.Where(r => !rows.Contains(r))) Children.Remove(row);
                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    if (Children[i + 1] == row) continue;
                    Children.Remove(row);
                    Children.Insert(i + 1, row);
                }
            }
            (_rows, _count) = (rows, count);
            InvalidateMeasure();
        }

        protected override Size MeasureOverride(Size available)
        {
            var room = new Size(available.Width, double.PositiveInfinity);
            var heightLimit = Math.Min(available.Height, Room - 4);
            _header.Measure(room);
            var height = _header.DesiredSize.Height;
            foreach (var row in _rows)
            {
                row.Measure(room);
                height += row.DesiredSize.Height;
            }
            _shown = _rows.Count;
            while (true)
            {
                _showMore(_count - _shown, _footer);
                _footer.Measure(room);
                if (_shown <= 1 || height + _footer.DesiredSize.Height <= heightLimit) break;
                height -= _rows[--_shown].DesiredSize.Height;
            }
            for (var i = 0; i < _rows.Count; i++) _rows[i].Visibility = i < _shown ? Visibility.Visible : Visibility.Hidden;
            var width = _rows.Take(_shown).Prepend(_header).Append(_footer).Max(e => e.DesiredSize.Width);
            return new Size(width, height + _footer.DesiredSize.Height);
        }

        protected override Size ArrangeOverride(Size size)
        {
            var y = 0d;
            foreach (var element in _rows.Take(_shown).Prepend(_header).Append(_footer))
            {
                var h = element.DesiredSize.Height;
                element.Arrange(new Rect(0, y, size.Width, h));
                y += h;
            }
            return size;
        }
    }

    private sealed class NoticeRow : Border
    {
        private readonly bool _compact;
        private readonly Action<bool>? _change;
        private readonly Border _head = new(), _details = new(), _close = new();
        private readonly Border _sign = new(), _state = new(), _items = new(), _step = new();
        private readonly ActionRow.NoticeButton? _chevron;
        private NoticeGroupItem? _item;

        public NoticeRow(bool compact, Action<bool>? change)
        {
            (_compact, _change) = (compact, change);
            Margin = new Thickness(0, 2, 0, 2);
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(13);
            SetResourceReference(BackgroundProperty, PDColor.Surface);
            SetResourceReference(BorderBrushProperty, PDColor.Stroke);
            if (change is not null)
                _chevron = ActionRow.IconButton(PDGlyph.Down, "Show Details", "Show the details and buttons", Toggle);

            var tools = H(10, _chevron, _close);
            tools.VerticalAlignment = VerticalAlignment.Top;
            if (compact)
            {
                _head.Child = Fill(V(1, Fill(_state, right: tools), Fill(_items, right: _step.Margin(8))),
                    left: _sign.Margin(0, 1, 10));
            }
            else
            {
                _head.Child = Fill(Fill(V(1, _state, _items), right: _step.Margin(4)), left: _sign.Margin(0, 0, 10), right: tools.Margin(4));
                _step.VerticalAlignment = VerticalAlignment.Bottom;
            }
            _head.Padding = new Thickness(6, compact ? 6 : 8, 6, compact ? 6 : 8);
            _head.Background = Brushes.Transparent;
            if (change is not null) _head.MouseLeftButtonUp += HeaderClicked;
            _details.Margin = new Thickness(44, 0, 6, 9);
            Child = V(0, _head, _details);
        }

        public NoticeGroupItem Item => _item!;
        public bool Open { get; private set; }

        /// <summary>Opening the row shows something the closed one doesn't: more parts, or text the closed one cuts. False: no arrow.</summary>
        public static bool HasMore(NoticeContent c, bool compact)
        {
            var message = c.Title is null && c.Place is null;
            if (c.Quote is { Length: > 0 } && c.QuoteLines > 0 || c.Context is not null || c.Next is not null || c.Code is not null || c.Subtitle is not null) return true;
            if (c.Progress is not null || c.Others.Count > 0 || c.Pills.Count > 0 || !string.IsNullOrEmpty(c.Note) || compact && !message && c.Place is not null) return true;
            var buttons = NoticeDrawing.Actions(c, primary: true).Count();
            var step = c.Primary is { Short: not null, Run: not null };
            if (buttons > 0 && !(buttons == 1 && step)) return true;
            // About what the text has beside the sign: the card less its edges (28) and the sign with its gap (38), then the arrow
            // and ✕ (58, compact rows have them above), and the step button. A little narrow, so an arrow too many is possible, a missing one is not.
            var width = NoticeFrame.CardWidth - 28 - 38 - 4 - (compact ? step ? 90 : 0 : 58 + (step ? 90 : 0));
            return c.Title is { } title && NoticeDrawing.Cut(Said(title, PDFont.BodyStrong), width)
                || c.Place is { } place && NoticeDrawing.Cut(NoticeDrawing.KindLine(c, place), width);
        }

        public void Set(NoticeGroupItem row, bool open)
        {
            var c = row.Content;
            if (_item != row)
            {
                var previous = _item?.Content;
                _item = row;
                if (previous is null || (previous.Role, previous.Glyph, previous.Kind) != (c.Role, c.Glyph, c.Kind))
                    _sign.Child = NoticeDrawing.Sign(c, 28);
                if (previous is null || (previous.State, previous.StateDetail, previous.Who, previous.Glyph, previous.Role)
                    != (c.State, c.StateDetail, c.Who, c.Glyph, c.Role))
                    _state.Child = H(6, NoticeDrawing.Pill(c), c.Who is null ? null : Said(c.Who, PDFont.Small, PDColor.SecondaryInk));
                if (previous is null || (previous.Close, previous.Title, previous.State) != (c.Close, c.Title, c.State))
                    _close.Child = c.Close is { Run: { } run } close
                        ? ActionRow.IconButton(close.Glyph ?? PDGlyph.Close, $"{close.Title} {c.Title ?? c.State}", close.Tip, run, close.Disabled)
                        : null;
                _close.Visibility = _close.Child is null ? Visibility.Collapsed : Visibility.Visible;
                var progress = c.Progress;
                _step.Child = progress is null && c.Primary is { Short: not null, Run: not null } primary
                    ? ActionRow.Control(primary with { Prominent = false }, shortTitle: true, height: 22, tinted: true) : null;
                var buttons = NoticeDrawing.Actions(c, primary: true).ToArray();
                var main = Array.FindIndex(buttons, a => a.Prominent);
                if (main < 0 && c.Primary is not null) main = 0;
                var ordered = buttons.Select((a, i) => (a, i)).OrderByDescending(pair => pair.i == main)
                    .Select(pair => pair.a with
                    {
                        Prominent = pair.i == main && pair.a.Short is not null,
                        Display = pair.i != main && pair.a.Glyph is not null ? NoticeActionDisplay.Icon : pair.a.Display
                    });
                _details.Child = V(8, NoticeDrawing.Quote(c, NoticeDrawing.WholeQuote(c), context: true), NoticeDrawing.Work(c, ordered, group: true, keepFirst: main >= 0), NoticeDrawing.Note(c));
                Paint(open);
            }
            else SetOpen(open);
        }

        public void SetOpen(bool open)
        {
            if (Open == open) return;
            var before = Open;
            Paint(open);
            UIElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                before ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed, Open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
        }

        private void Paint(bool open)
        {
            Open = open;
            var c = Item.Content;
            var message = c.Title is null && c.Place is null;
            _head.MinHeight = (message ? 40 : _compact ? 58 : 72) - 6;
            if (message && _sign.Child is FrameworkElement sign)
            {
                _head.Padding = new Thickness(6, 3, 6, 3);
                sign.VerticalAlignment = VerticalAlignment.Center;
            }
            else _head.Padding = new Thickness(6, _compact ? 6 : 8, 6, _compact ? 6 : 8);
            _items.Child = NoticeDrawing.Items(c, open ? NoticeDrawing.Whole : NoticeDrawing.ClosedLines, code: open, place: open || !_compact);
            // Kept in its place when there is nothing more, so the ✕ never moves.
            if (_chevron is not null) _chevron.Visibility = HasMore(c, _compact) ? Visibility.Visible : Visibility.Hidden;
            _step.Visibility = !open && _step.Child is not null ? Visibility.Visible : Visibility.Collapsed;
            var label = open ? "Hide Details" : "Show Details";
            var tip = open ? "Hide the details and buttons" : "Show the details and buttons";
            _chevron?.Set(new(label, tip, Toggle, open ? PDGlyph.Up : PDGlyph.Down, NoticeActionDisplay.Icon));
            _details.Visibility = open && _details.Child is Panel { Children.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            this.Named(c.Spoken + (_change is null || !HasMore(c, _compact) ? "" : open ? ", open" : ", closed"));
        }

        private void HeaderClicked(object sender, MouseButtonEventArgs e)
        {
            if (e.Handled || !IsEnabled || NoticeDrawing.InControl(e.OriginalSource, _head)) return;
            e.Handled = true;
            Toggle();
        }

        private void Toggle()
        {
            if (HasMore(Item.Content, _compact)) _change?.Invoke(!Open);
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (IsEnabled && e.Key == Key.Enter && !e.IsRepeat && _chevron?.IsKeyboardFocused == true)
            {
                e.Handled = true;
                Toggle();
            }
            base.OnPreviewKeyDown(e);
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

        private sealed class Peer(NoticeRow row) : FrameworkElementAutomationPeer(row), IExpandCollapseProvider
        {
            protected override string GetClassNameCore() => nameof(NoticeRow);
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
            public override object? GetPattern(PatternInterface pattern) =>
                pattern == PatternInterface.ExpandCollapse && row._change is not null ? this : base.GetPattern(pattern);
            public ExpandCollapseState ExpandCollapseState => row._change is null || !HasMore(row.Item.Content, row._compact) ? ExpandCollapseState.LeafNode
                : row.Open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
            public void Expand() => Change(true);
            public void Collapse() => Change(false);

            private void Change(bool open)
            {
                if (!IsEnabled()) throw new ElementNotEnabledException();
                row._change?.Invoke(open);
            }
        }
    }
}
