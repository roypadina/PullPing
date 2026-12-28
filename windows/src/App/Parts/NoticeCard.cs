using System.Collections.Immutable;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using PadinaDesign;
using static PadinaDesign.PD;

namespace PullPing.App.Parts;

internal enum NoticeStyle { Island, Hairline, Capsule }
internal enum NoticeBehavior { Collapsible, AlwaysOpen, NeverOpens }
internal enum NoticePhase { Waiting, Starting, Running, Failed }

internal sealed record NoticeKind(string Word, string Glyph, PDMark? Mark = null);
internal sealed record NoticeMark(string Text, string Glyph);
internal sealed record NoticeProgress(NoticePhase Phase, string Text, string Glyph = PDGlyph.Gear);

internal sealed record NoticeContent(string AppName, string State, PDRole Role, string Glyph)
{
    public ImageSource? AppPicture { get; init; }
    public string? StateDetail { get; init; }
    public string? Who { get; init; }
    public NoticeKind? Kind { get; init; }
    public string? Headline { get; init; }
    public string? Title { get; init; }
    public string? Place { get; init; }
    public NoticeMark? Code { get; init; }
    public string CodeLabel { get; init; } = "Code";
    public string? Subtitle { get; init; }
    public string? Context { get; init; }
    public string? Quote { get; init; }
    public int QuoteLines { get; init; } = 3;
    public string? Highlight { get; init; }
    public string? Next { get; init; }
    public ImmutableList<string> Others { get; init; } = [];
    public ImmutableList<NoticeMark> Pills { get; init; } = [];
    public NoticeMark? Badge { get; init; }
    public NoticeProgress? Progress { get; init; }
    public ImmutableList<NoticeAction> ProgressActions { get; init; } = [];
    public NoticeAction? Primary { get; init; }
    public ImmutableList<NoticeAction> Actions { get; init; } = [];
    public string? Note { get; init; }
    public NoticeAction? Close { get; init; }
    public NoticeBehavior Behavior { get; init; }
    public Action<string>? Copy { get; init; }

    public string Spoken => string.Join(", ", new[]
    {
        State, StateDetail, Headline == State ? null : Headline, Who, Title, Place, Code?.Text ?? Subtitle,
        Next is null ? null : "Next: " + Next, Progress?.Text, Note
    }.OfType<string>());
}

internal sealed class NoticeCard : Border
{
    private readonly NoticeStyle _style;
    private readonly bool _compact;
    private readonly Action _dismiss;
    private readonly Action? _tap;
    private readonly Action<bool>? _hover;
    private readonly HashSet<ActionRow.NoticeButton> _menus = [];
    private bool _mouseInside, _hovering;
    private readonly NoticeFrame _frame;
    private readonly Border _source = new();
    private readonly Border _body = new();
    private readonly Border _work = new();
    private readonly Border _who = new();
    private readonly Border _summary = new();
    private readonly Border _sign = new();
    private readonly Border _main = new();
    private readonly ActionRow.NoticeButton _close;
    private readonly PinButton? _pin;
    private NoticeContent _content;
    private bool _open, _pinned;

    public NoticeCard(NoticeContent content, NoticeStyle style, Action onDismiss, bool open = false, bool pinned = false,
        Action<bool>? onPin = null, Action<bool>? onHover = null, Action? onTap = null, bool compact = false)
    {
        (_style, _compact, _open, _pinned, _tap, _hover, _content) = (style, compact, open, pinned, onTap, onHover, content);
        _dismiss = onDismiss;
        _close = ActionRow.IconButton(PDGlyph.Close, "Close", "Close", onDismiss);
        if (style == NoticeStyle.Capsule && onPin is not null) _pin = new PinButton(onPin);
        var capsule = style == NoticeStyle.Capsule;
        var top = Fill(_source, right: H(4, capsule ? null : _who, _pin, _close));
        FrameworkElement drawing;
        if (capsule)
        {
            var first = Fill(V(compact ? 1 : 2, top, Fill(_summary, right: _main.Margin(10))),
                left: _sign.Margin(0, 0, compact ? 10 : 12));
            first.MinHeight = (compact ? 56 : 82) - 4;
            foreach (FrameworkElement element in first.Children) element.VerticalAlignment = VerticalAlignment.Center;
            _body.Margin = new Thickness(compact ? 42 : 56, 0, 0, 0);
            _work.Margin = new Thickness(compact ? 42 : 56, compact ? 7 : 10, 0, compact ? 10 : 14);
            drawing = V(0, first, _body, _work).Margin(compact ? 13 : 16, 0, 14);
        }
        else
        {
            drawing = V(0, top, Fill(_body, left: _sign.Margin(0, 0, compact ? 10 : 12)).Margin(0, compact ? 5 : 9),
                _work.Margin(0, compact ? 7 : 11)).Margin(14, compact ? 8 : 10, 12, compact ? 9 : 13);
        }
        _frame = new NoticeFrame(drawing, style == NoticeStyle.Island, style switch
        {
            NoticeStyle.Island => NoticeFrame.IslandRadius,
            NoticeStyle.Capsule => compact ? 26 : 28,
            _ => 16
        });
        Child = _frame;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Top;
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);
        if (_tap is not null)
        {
            ActionRow.FollowHostFocus(this);
            SetResourceReference(FocusVisualStyleProperty, "PD.Focus");
        }
        if (_hover is not null)
        {
            AddHandler(ActionRow.NoticeButton.MenuStateChangedEvent, new RoutedEventHandler(MenuStateChanged));
            Unloaded += StopHover;
        }
        Render(null);
    }

    public string Announcement => _content.Spoken;
    public bool IsOpen => _style != NoticeStyle.Capsule || _content.Behavior switch
    {
        NoticeBehavior.AlwaysOpen => true,
        NoticeBehavior.NeverOpens => false,
        _ => _open || _pinned
    };

    public void Set(NoticeContent content)
    {
        if (_content == content) return;
        var previous = _content;
        _content = content;
        Render(previous);
    }

    // Hover policy and pin state stay with the caller. The Capsule top remains in the same place.
    public void SetOpen(bool open, bool pinned = false)
    {
        if (_open == open && _pinned == pinned) return;
        (_open, _pinned) = (open, pinned);
        ShowDetails();
    }

    public void Announce() => UIElementAutomationPeer.CreatePeerForElement(this)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    private void Render(NoticeContent? previous)
    {
        var c = _content;
        var capsule = _style == NoticeStyle.Capsule;
        this.Named(Announcement);
        _close.Set(new(c.Close?.Title ?? "Close", c.Close?.Tip ?? "Close", _dismiss, PDGlyph.Close,
            NoticeActionDisplay.Icon, Disabled: c.Close?.Disabled ?? false));
        if (previous is null || (previous.AppName, previous.AppPicture, previous.State, previous.StateDetail, previous.Headline, previous.Role, previous.Glyph)
            != (c.AppName, c.AppPicture, c.State, c.StateDetail, c.Headline, c.Role, c.Glyph))
        {
            var showState = !NoticeDrawing.TextEquals(c.Headline, c.State);
            _source.Child = Fill(showState ? NoticeDrawing.Pill(c, detail: !capsule) : new Border(),
                left: H(6, NoticeDrawing.Source(c), showState ? Text("·", PDFont.SmallStrong, PDColor.SecondaryInk) : null).Margin(0, 0, 6));
        }
        if (!capsule && (previous is null || previous.Who != c.Who))
        {
            _who.Child = c.Who is null ? null : Said(c.Who, PDFont.Small, PDColor.SecondaryInk).Tip(c.Who).Margin(6, 0, 2);
            _who.MaxWidth = 116;
        }
        if (previous is null || (previous.Kind, previous.Role, previous.Glyph) != (c.Kind, c.Role, c.Glyph))
            _sign.Child = NoticeDrawing.Sign(c, _compact ? capsule ? 32 : 28 : 44);

        if (capsule && (previous is null || previous.Primary != c.Primary))
        {
            if (_main.Child is ActionRow.NoticeButton button && previous?.Primary is { Menu: null } old
                && c.Primary is { Menu: null, Run: not null } primary && primary.Prominent == old.Prominent)
                button.Set(primary);
            else
                _main.Child = c.Primary is null ? null : ActionRow.Control(c.Primary, shortTitle: true, height: _compact ? 22 : 26);
        }
        _main.Visibility = _main.Child is null ? Visibility.Collapsed : Visibility.Visible;

        if (previous is null || (previous.Title, previous.Headline, previous.State, previous.Place, previous.Kind, previous.Code,
            previous.CodeLabel, previous.Subtitle, previous.Quote, previous.QuoteLines, previous.Highlight, previous.Next, previous.Others, previous.Pills, previous.Copy)
            != (c.Title, c.Headline, c.State, c.Place, c.Kind, c.Code, c.CodeLabel, c.Subtitle, c.Quote, c.QuoteLines, c.Highlight, c.Next, c.Others, c.Pills, c.Copy))
        {
            var title = capsule
                ? _compact && c.Title is not null ? Said(c.Title, PDFont.Meta, PDColor.SecondaryInk).Tip(c.Title) : null
                : Said(c.Headline ?? c.State, _compact ? PDFont.Title : PDFont.Headline, lines: 2).Tip(c.Headline ?? c.State).Heading(2);
            var items = NoticeDrawing.Items(c, capsule ? 0 : 2);
            var quote = NoticeDrawing.Quote(c, capsule ? Math.Min(2, c.QuoteLines) : c.QuoteLines, context: false);
            _body.Child = V(_compact ? 1 : 2, title, items, quote?.Margin(0, _compact ? 4 : 6));
        }
        if (previous is null || (previous.Progress, previous.ProgressActions, previous.Primary, previous.Actions, previous.Badge, previous.Note, previous.Copy)
            != (c.Progress, c.ProgressActions, c.Primary, c.Actions, c.Badge, c.Note, c.Copy))
        {
            _work.Child = V(6, NoticeDrawing.Work(c, NoticeDrawing.Actions(c, !capsule), capsule ? 0 : _compact ? 38 : 56,
                _style == NoticeStyle.Hairline, keepFirst: !capsule && c.Primary is not null), NoticeDrawing.Note(c));
        }
        ShowDetails();
    }

    private void ShowDetails()
    {
        if (_style != NoticeStyle.Capsule)
        {
            _work.Visibility = _work.Child is Panel { Children.Count: 0 } ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        var c = _content;
        var summary = !_compact ? c.Title ?? c.Quote : null;
        _summary.Child = V(1, Said(c.Headline ?? c.State, PDFont.Title).Tip(c.Headline ?? c.State).Heading(2),
            summary is null ? null : (IsOpen ? Said(summary, PDFont.Meta, PDColor.SecondaryInk) : NoticeDrawing.KindLine(c, summary)).Tip(summary));
        _pin?.Set(_pinned, c.Behavior == NoticeBehavior.Collapsible);
        _body.Visibility = IsOpen ? Visibility.Visible : Visibility.Collapsed;
        _work.Visibility = IsOpen && _work.Child is not Panel { Children.Count: 0 } ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        _mouseInside = true;
        UpdateHover();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _mouseInside = false;
        UpdateHover();
    }

    private void MenuStateChanged(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not ActionRow.NoticeButton button) return;
        if (button.MenuIsOpen) _menus.Add(button);
        else _menus.Remove(button);
        UpdateHover();
    }

    private void StopHover(object sender, RoutedEventArgs e)
    {
        _mouseInside = false;
        _menus.Clear();
        UpdateHover();
    }

    private void UpdateHover()
    {
        _menus.RemoveWhere(button => !button.MenuIsOpen);
        var hovering = _mouseInside || _menus.Count > 0;
        if (_hovering == hovering) return;
        _hovering = hovering;
        _hover?.Invoke(hovering);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !IsKeyboardFocused || !IsEnabled || _tap is null || e.Key is not (Key.Enter or Key.Space)) return;
        e.Handled = true;
        if (!e.IsRepeat) _tap();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (e.Handled || _tap is null || !IsEnabled || NoticeDrawing.InControl(e.OriginalSource, this)) return;
        e.Handled = true;
        _tap();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(NoticeCard card) : FrameworkElementAutomationPeer(card), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(NoticeCard);
        public override object? GetPattern(PatternInterface pattern) =>
            pattern == PatternInterface.Invoke && card._tap is not null ? this : base.GetPattern(pattern);

        public void Invoke()
        {
            if (!IsEnabled()) throw new ElementNotEnabledException();
            _ = card.Dispatcher.BeginInvoke(() => { if (card.IsEnabled) card._tap?.Invoke(); });
        }
    }

    private sealed class PinButton : ToggleButton
    {
        // Segoe Fluent pin and unpin. This style uses the button's own text colour.
        private const string Pin = "\uE718", Unpin = "\uE77A";
        private readonly Action<bool> _change;
        private readonly TextBlock _glyph = Icon(Pin, 12, PDColor.SecondaryInk);

        public PinButton(Action<bool> change)
        {
            _change = change;
            Content = _glyph;
            (Width, MinHeight, Padding, HorizontalContentAlignment) = (22, 22, new Thickness(0), HorizontalAlignment.Center);
            SetResourceReference(StyleProperty, "PD.Plain");
            ActionRow.FollowHostFocus(this);
        }

        public void Set(bool pinned, bool show)
        {
            Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            IsChecked = pinned;
            _glyph.Text = pinned ? Unpin : Pin;
            var name = pinned ? "Collapse" : "Keep Open";
            var tip = pinned ? "Let it collapse when the pointer leaves" : "Keep it open";
            this.Named(name, tip).Tip(tip);
        }

        protected override void OnToggle()
        {
            if (IsEnabled && Visibility == Visibility.Visible) _change(IsChecked != true);
        }
    }
}

internal sealed class NoticeFrame : Grid
{
    public const double CardWidth = 420, Inset = 24, IslandRadius = 20;
    private readonly Border _surface, _shadow;

    public NoticeFrame(FrameworkElement drawing, bool gradient, double radius)
    {
        Width = CardWidth + 2 * Inset;
        UseLayoutRounding = true;
        _shadow = new Border { Background = Brushes.Black, CornerRadius = new CornerRadius(radius) }.Margin(Inset, Inset, Inset, Inset);  // black in dark mode too: ink is light there
        _shadow.IsHitTestVisible = false;
        _shadow.Effect = new BlurEffect { Radius = 12 };
        _shadow.RenderTransform = new TranslateTransform(0, 6);
        _shadow.Opacity = 0.24;
        Children.Add(_shadow);
        _surface = Box(drawing, gradient ? PDColor.Hero : PDColor.Surface, radius, stroke: PDColor.Stroke).Margin(Inset, Inset, Inset, Inset);
        Children.Add(_surface);
        Paint();
        Loaded += Listen;
        Unloaded += Unlisten;
    }

    private void Listen(object sender, RoutedEventArgs e)
    {
        PDLook.Changed += Paint;
        Paint();
    }

    private void Unlisten(object sender, RoutedEventArgs e) => PDLook.Changed -= Paint;

    private void Paint()
    {
        var edge = PDLook.HighContrast ? 2 : 1;
        _surface.BorderThickness = new Thickness(edge);
        _surface.Padding = new Thickness(2 - edge);
        _shadow.Visibility = PDLook.HighContrast ? Visibility.Collapsed : Visibility.Visible;
    }
}

internal static class NoticeDrawing
{
    public static bool TextEquals(string? a, string? b) => a is null || b is null
        ? a == b : CultureInfo.InvariantCulture.CompareInfo.Compare(a, b, CompareOptions.None) == 0;

    public static FrameworkElement Source(NoticeContent c)
    {
        var tag = H(5, c.AppPicture is null ? null : new Image { Source = c.AppPicture, Width = 15, Height = 15 },
            Said(c.AppName, PDFont.SmallStrong, PDColor.SecondaryInk).Tip(c.AppName));
        tag.MaxWidth = 116;
        return tag;
    }

    public static PDPill Pill(NoticeContent c, bool detail = true) =>
        new(detail && c.StateDetail is not null ? $"{c.State} · {c.StateDetail}" : c.State, c.Glyph, c.Role, filled: true);

    public static PDSign Sign(NoticeContent c, double size) => c.Kind?.Mark is { } mark
        ? AppIcons.Sign(mark, c.Kind.Glyph, size)
        : AppIcons.Sign(c.Role, c.Kind?.Glyph ?? c.Glyph, size);

    public static TextBlock KindLine(NoticeContent c, string text)
    {
        if (c.Kind?.Mark is not { } mark) return Said(text, PDFont.Meta, PDColor.SecondaryInk);
        var line = Runs(PDFont.Meta, (c.Kind.Word, PDColor.MarkInk(mark), true), (" · " + text, PDColor.SecondaryInk, false));
        line.FlowDirection = Direction(text);
        return line;
    }

    public static FrameworkElement? Items(NoticeContent c, int titleLines, bool code = true, bool place = true)
    {
        var title = titleLines > 0 && c.Title is { } name ? Said(name, PDFont.BodyStrong, lines: titleLines).Tip(name) : null;
        var location = place && c.Place is not null ? KindLine(c, c.Place).Tip(c.Place) : null;
        FrameworkElement? line = null;
        if (code && c.Code is { } value)
        {
            var word = new MiddleText(value.Text, $"{c.CodeLabel} {value.Text}");
            line = Fill(word, left: AppIcons.Icon(value.Glyph, 12, PDColor.SecondaryInk).Margin(0, 0, 5));
            line = Copyable(line, $"{c.CodeLabel} {value.Text}", value.Text, c.Copy, value.Text);
        }
        else if (code && c.Subtitle is { } shortLine) line = Said(shortLine, PDFont.Meta, PDColor.SecondaryInk).Tip(shortLine);
        return title is null && location is null && line is null ? null : V(1, title, location, line);
    }

    public static FrameworkElement? Quote(NoticeContent c, int lines, bool context)
    {
        FrameworkElement? quote = null;
        if (c.Quote is { Length: > 0 } detail && lines > 0 && (context || !NoticeDrawing.TextEquals(c.Headline, detail)))
        {
            var words = Highlighted(detail, c.Highlight, lines);
            quote = Copyable(Box(words, PDColor.Soft, PDRadius.Quote, 9, 6), detail, detail, c.Copy, "Copy this text");
        }
        var before = context && c.Context is not null ? Said(c.Context + ":", PDFont.Meta) : null;
        var next = c.Next is null ? null : Runs(PDFont.Meta, ("Next: ", PDColor.Ink, true), (c.Next, PDColor.Ink, false)).Tip(c.Next);
        var others = c.Others.Count == 0 ? null : Said($"+{c.Others.Count} more: {string.Join(" · ", c.Others)}", PDFont.Small, PDColor.SecondaryInk);
        var pills = c.Pills.Count == 0 ? null : new PDFlow(5, [.. c.Pills.Select(p => new PDPill(p.Text, p.Glyph, PDRole.Quiet))]);
        var result = V(3, before, quote, next?.Margin(0, 1), others?.Margin(0, 2), pills?.Margin(0, 3));
        return result.Children.Count == 0 ? null : result;
    }

    private static TextBlock Highlighted(string text, string? highlight, int lines)
    {
        if (string.IsNullOrEmpty(highlight)) return Said(text, PDFont.Meta, lines: lines);
        var runs = new List<(string Text, string Color, bool Strong)>();
        var from = 0;
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        while (from < text.Length)
        {
            var at = compare.IndexOf(text.AsSpan(from), highlight.AsSpan(), CompareOptions.IgnoreCase, out var length);
            if (at < 0 || length == 0) break;
            runs.Add((text.Substring(from, at), PDColor.Ink, false));
            from += at;
            runs.Add((text.Substring(from, length), PDColor.RoleInk(PDRole.Turn), true));
            from += length;
        }
        runs.Add((text[from..], PDColor.Ink, false));
        var words = Runs(PDFont.Meta, [.. runs]);
        words.FlowDirection = Direction(text);
        if (lines <= 1) return words;
        words.TextWrapping = TextWrapping.Wrap;
        words.LineHeight = Math.Ceiling(PDFont.Meta.Size * 1.36);
        words.MaxHeight = lines * words.LineHeight;
        return words;
    }

    private static FrameworkElement Copyable(FrameworkElement element, string name, string text, Action<string>? copy, string tip)
    {
        if (copy is null) return element.Tip(tip == "Copy this text" ? text : tip);
        var button = new Button { Content = element, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        button.SetResourceReference(Control.StyleProperty, "PD.Plain");
        button.Click += (_, _) => copy(text);
        ActionRow.FollowHostFocus(button);
        return button.Named(name, tip).Tip(tip == text ? $"{text}, click to copy" : tip);
    }

    public static IEnumerable<NoticeAction> Actions(NoticeContent c, bool primary) =>
        primary && c.Primary is { } first ? c.Actions.Prepend(first) : c.Actions;

    public static FrameworkElement? Work(NoticeContent c, IEnumerable<NoticeAction> actions, double indent = 0,
        bool plain = false, bool group = false, bool keepFirst = false)
    {
        var badge = group ? null : c.Badge;
        var all = actions.ToArray();
        var buttons = all.Length == 0 && badge is null ? null : new ActionRow(all, badge, plain, indent, keepFirst);
        if (c.Progress is not { } progress) return buttons;
        var phase = progress.Phase;
        var (glyph, role) = phase switch
        {
            NoticePhase.Waiting => (PDGlyph.Clock, PDRole.Waiting),
            NoticePhase.Running => (progress.Glyph, PDRole.Ready),
            NoticePhase.Failed => (PDGlyph.Warning, PDRole.Fix),
            _ => (PDGlyph.Refresh, PDRole.Waiting)
        };
        var words = Said(progress.Text, phase == NoticePhase.Waiting ? PDFont.Meta : PDFont.BodyStrong,
            phase is NoticePhase.Failed or NoticePhase.Waiting ? PDColor.Ink : PDColor.SecondaryInk,
            lines: group ? phase == NoticePhase.Failed ? 2 : 1 : phase == NoticePhase.Waiting ? 2 : 3);
        FrameworkElement sign = phase == NoticePhase.Starting
            ? new ProgressBar { IsIndeterminate = true, Width = 22, MinWidth = 0, Height = 5, VerticalAlignment = VerticalAlignment.Center }
                .Color(Control.ForegroundProperty, PDColor.RoleInk(role)).Color(Control.BackgroundProperty, PDColor.Track).Named(progress.Text)
            : Icon(glyph, 14, PDColor.RoleInk(role));
        var line = Fill(words, left: sign.Margin(0, 0, 7)).Tip(progress.Text);
        line.MinHeight = 26;
        if (phase != NoticePhase.Waiting) return line.Margin(indent);
        var controls = c.ProgressActions.Count == 0 ? null
            : new ActionRow(c.ProgressActions.Select(a => a with { Prominent = false })) { MaxWidth = 182 };
        return V(6, Fill(line, right: controls?.Margin(6)).Margin(indent), buttons);
    }

    public static FrameworkElement? Note(NoticeContent c) => string.IsNullOrEmpty(c.Note) ? null
        : Box(new SelectableNote(c.Note, c.Copy), PDColor.Soft, PDRadius.Quote, 9, 6);

    public static bool InControl(object from, DependencyObject until)
    {
        for (var node = from as DependencyObject; node is not null && node != until;
             node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is ButtonBase or TextBoxBase) return true;
        }
        return false;
    }

    private sealed class MiddleText : Decorator
    {
        private readonly string _text;
        private readonly TextBlock _line;

        public MiddleText(string text, string name)
        {
            _text = text;
            _line = Said(text, PDFont.Code, PDColor.SecondaryInk).Named(name);
            _line.FlowDirection = FlowDirection.LeftToRight;
            Child = _line;
        }

        protected override Size MeasureOverride(Size room)
        {
            var type = new Typeface(_line.FontFamily, _line.FontStyle, _line.FontWeight, _line.FontStretch);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            double WidthOf(string words) => new FormattedText(words, CultureInfo.CurrentCulture, _line.FlowDirection, type,
                _line.FontSize, _line.Foreground, dpi).WidthIncludingTrailingWhitespace;
            var shown = _text;
            if (_text.Length > 0 && WidthOf(_text) > room.Width)
            {
                var starts = StringInfo.ParseCombiningCharacters(_text);
                var low = 0;
                var high = starts.Length - 1;
                string Cut(int count) => (count == 0 ? "" : _text[..starts[(count + 1) / 2]]) + "…"
                    + (count < 2 ? "" : _text[starts[starts.Length - count / 2]..]);
                while (low < high)
                {
                    var mid = (low + high + 1) / 2;
                    if (WidthOf(Cut(mid)) <= room.Width) low = mid;
                    else high = mid - 1;
                }
                shown = Cut(low);
            }
            if (_line.Text != shown) _line.Text = shown;
            return base.MeasureOverride(room);
        }
    }

    private sealed class SelectableNote : TextBox
    {
        private int _anchor = -1;

        public SelectableNote(string words, Action<string>? copy)
        {
            SetResourceReference(StyleProperty, "PD.Selectable");
            SetResourceReference(FocusVisualStyleProperty, "PD.Focus");
            (Text, FontFamily, FontSize, FontWeight, FlowDirection) =
                (words, PDFont.Meta.Family, PDFont.Meta.Size, PDFont.Meta.Weight, Direction(words));
            IsInactiveSelectionHighlightEnabled = true;
            this.Named("Note");
            ActionRow.FollowHostFocus(this);
            ContextMenu = PDMenu.Make([new("Copy", () =>
            {
                var selected = SelectionLength > 0 ? SelectedText : Text;
                if (copy is not null) copy(selected);
                else if (selected.Length > 0) Clipboard.SetText(selected);
            }, Glyph: PDGlyph.Copy)]);
            Unloaded += CloseMenu;
        }

        private void CloseMenu(object sender, RoutedEventArgs e)
        {
            if (ContextMenu is { IsOpen: true } menu) menu.IsOpen = false;
        }

        // The read-only text can also be selected while its window leaves focus where it was.
        protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (Focusable || !IsEnabled) { base.OnPreviewMouseLeftButtonDown(e); return; }
            _anchor = Index(e);
            Select(_anchor, 0);
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnPreviewMouseMove(MouseEventArgs e)
        {
            if (_anchor < 0 || !IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) { base.OnPreviewMouseMove(e); return; }
            var at = Index(e);
            Select(Math.Min(at, _anchor), Math.Abs(at - _anchor));
            e.Handled = true;
        }

        protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_anchor < 0) { base.OnPreviewMouseLeftButtonUp(e); return; }
            _anchor = -1;
            ReleaseMouseCapture();
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            _anchor = -1;
            base.OnLostMouseCapture(e);
        }

        private int Index(MouseEventArgs e)
        {
            var point = e.GetPosition(this);
            var at = GetCharacterIndexFromPoint(point, snapToText: true);
            if (at < 0) return 0;
            var last = GetRectFromCharacterIndex(at);
            return at == Text.Length - 1 && (FlowDirection == FlowDirection.LeftToRight ? point.X > last.Right : point.X < last.Left) ? at + 1 : at;
        }
    }
}
