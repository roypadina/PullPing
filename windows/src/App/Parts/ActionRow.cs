using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using PadinaDesign;
using static PadinaDesign.PD;

namespace PullPing.App.Parts;

internal enum NoticeActionDisplay { TitleAndIcon, Title, Icon }

internal sealed record NoticeAction(
    string Title, string Tip, Action? Run = null, string? Glyph = null,
    NoticeActionDisplay Display = NoticeActionDisplay.TitleAndIcon, bool Prominent = false,
    string? Short = null, bool InMenu = false, bool Disabled = false,
    ImmutableList<PDMenuEntry?>? Menu = null);

internal sealed class ActionRow : Panel
{
    private const double Gap = 6;
    private readonly (NoticeAction Action, FrameworkElement Face, NoticeButton? Button, bool Main)[] _actions;
    private readonly FrameworkElement? _badge;
    private readonly NoticeButton? _more;
    private readonly double _indent;
    private UIElement[] _shown = [];
    private double _leading;
    private bool _wrap;

    // The row keeps the text of its main step through every fit.
    public ActionRow(IEnumerable<NoticeAction> actions, NoticeMark? badge = null, bool plain = false, double indent = 0, bool keepFirst = false)
    {
        _indent = indent;
        var filled = false;
        _actions = actions.Select((action, index) =>
        {
            var useFill = action.Prominent && !filled;
            filled |= useFill;
            action = action with { Prominent = useFill };
            var (face, button) = Make(action, plain);
            Children.Add(face);
            return (action, face, button, useFill || keepFirst && index == 0);
        }).ToArray();

        var extras = _actions.Where(a => a.Action.InMenu && !a.Main && a.Button is not null).Select(a => a.Action).ToArray();
        if (extras.Length > 0)
        {
            // Items the caller has already put in another action's menu only need one entry.
            var menus = _actions.Where(a => !a.Action.Disabled && !extras.Contains(a.Action)).SelectMany(a => a.Action.Menu ?? []).OfType<PDMenuEntry>().ToArray();
            var items = ImmutableList.CreateBuilder<PDMenuEntry?>();
            foreach (var action in extras)
            {
                if (action.Run is not null && !menus.Any(m => m.Enabled && m.Title == action.Title && m.Run == action.Run))
                    items.Add(new(action.Title, action.Run, Glyph: action.Glyph, Enabled: !action.Disabled));
                if (action.Menu is not { } entries) continue;
                var title = action.Run is null ? action.Title : SiblingMenuTitle(action.Title);
                if (!menus.Any(m => m.Enabled && m.Title == title && ReferenceEquals(m.Items, entries)))
                    items.Add(new(title, Enabled: !action.Disabled, Items: entries));
            }
            if (items.Count > 0)
            {
                _more = new NoticeButton(new("More Actions", "Show more actions", Glyph: PDGlyph.Down, Display: NoticeActionDisplay.Icon, Menu: items.ToImmutable()), plain, showMenuArrow: false);
                Children.Add(_more);
            }
        }

        if (badge is null) return;
        _badge = H(3, Icon(badge.Glyph, 11, PDColor.SecondaryInk), Said(badge.Text, PDFont.Small, PDColor.SecondaryInk));
        _badge.MinHeight = 26;
        _badge.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(_badge);
    }

    internal static FrameworkElement Control(NoticeAction action, bool plain = false, bool shortTitle = false, double height = 26, bool tinted = false) =>
        Make(action, plain, shortTitle, height, tinted).Face;

    internal static NoticeButton IconButton(string glyph, string title, string tip, Action? run, bool disabled = false) =>
        new(new(title, tip, run, glyph, NoticeActionDisplay.Icon, Disabled: disabled), plain: true, height: 22)
        {
            MinWidth = 22, Padding = new Thickness(4, 2, 4, 2)
        };

    private static (FrameworkElement Face, NoticeButton? Button) Make(NoticeAction action, bool plain, bool shortTitle = false, double height = 26, bool tinted = false)
    {
        if (action.Run is null && action.Menu is null)
        {
            var label = Said(action.Title, PDFont.SmallStrong, PDColor.SecondaryInk).Tip(action.Tip).Named(action.Title, action.Tip);
            label.MinHeight = height;
            if (action.Disabled) label.Opacity = 0.5;
            return (label, null);
        }
        var button = new NoticeButton(action, plain, shortTitle, height, showMenuArrow: action.Run is null, tinted: tinted);
        if (action.Run is null || action.Menu is null) return (button, button);
        var menu = new NoticeButton(action with
        {
            Title = SiblingMenuTitle(action.Title), Run = null, Glyph = PDGlyph.Down, Display = NoticeActionDisplay.Icon, Prominent = false
        }, plain, height: height, showMenuArrow: false);
        return (H(2, button, menu), button);
    }

    private static string SiblingMenuTitle(string title) => $"More options for {title}";

    protected override Size MeasureOverride(Size room)
    {
        var shown = _actions.Select(a => a.Face).Cast<UIElement>().ToList();
        if (_badge is not null) shown.Add(_badge);
        var width = room.Width;
        _leading = 0;
        _wrap = false;

        foreach (var (action, _, button, _) in _actions) button?.UseIcon(action.Display == NoticeActionDisplay.Icon);

        var full = NaturalWidth(shown);
        if (!Fit(full, width))
        {
            // Icons give way from the trailing end. Keep testing the indented fit first.
            for (var i = _actions.Length - 1; i >= 0; i--)
            {
                var (action, _, button, main) = _actions[i];
                if (main || action.Display == NoticeActionDisplay.Icon || string.IsNullOrEmpty(action.Glyph) || button is null) continue;
                button.UseIcon(true);
                full = NaturalWidth(shown);
                if (Fit(full, width)) break;
            }
        }

        if (full > width)
        {
            shown = _actions.Where(a => !a.Action.InMenu || a.Main || a.Button is null).Select(a => a.Face).Cast<UIElement>().ToList();
            if (_more is not null) shown.Add(_more);
            if (_badge is not null) shown.Add(_badge);
            _wrap = !Fit(NaturalWidth(shown), width);
        }

        _shown = [.. shown];
        foreach (UIElement child in InternalChildren)
        {
            var visible = shown.Contains(child);
            if (!visible && child.IsKeyboardFocusWithin && _more is not null && shown.Contains(_more)) _more.Focus();
            child.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
        }
        foreach (var child in shown)
            child.Measure(new Size(Math.Max(0, width - _leading), double.PositiveInfinity));
        var needed = Lay(Math.Max(0, width - _leading), arrange: false);
        return new Size(needed.Width + _leading, needed.Height);
    }

    private bool Fit(double used, double room)
    {
        _leading = used > 0 && used + _indent <= room ? _indent : 0;
        return used <= room;
    }

    private static double NaturalWidth(List<UIElement> children)
    {
        foreach (var child in children) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return children.Sum(c => c.DesiredSize.Width) + Math.Max(0, children.Count - 1) * Gap;
    }

    protected override Size ArrangeOverride(Size size)
    {
        Lay(Math.Max(0, size.Width - _leading), arrange: true);
        return size;
    }

    private Size Lay(double width, bool arrange)
    {
        double x = 0, y = 0, line = 0, widest = 0;
        foreach (var child in _shown)
        {
            var d = child.DesiredSize;
            if (x > 0 && x + d.Width > width + 0.5)
            {
                (x, y, line) = (0, y + line + Gap, 0);
            }
            if (arrange)
            {
                var at = !_wrap && child == _badge ? Math.Max(x, width - d.Width) : x;
                child.Arrange(new Rect(_leading + at, y, Math.Min(width, d.Width), d.Height));
            }
            widest = Math.Max(widest, x + d.Width);
            x += d.Width + Gap;
            line = Math.Max(line, d.Height);
        }
        return new Size(Math.Min(widest, width), y + line);
    }

    // In a non-activating host a mouse press must not ask WPF to focus the control.
    internal static void FollowHostFocus(FrameworkElement control) =>
        control.SetBinding(FocusableProperty, new Binding(nameof(Window.ShowActivated))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Window), 1),
            FallbackValue = true
        });

    internal sealed class NoticeButton : Button
    {
        internal static readonly RoutedEvent MenuStateChangedEvent = EventManager.RegisterRoutedEvent(
            "MenuStateChanged", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(NoticeButton));

        internal bool MenuIsOpen => _menu is not null;
        private NoticeAction _action;
        private readonly bool _shortTitle;
        private readonly bool _showMenuArrow;
        private readonly TextBlock _label, _glyph;
        private ContextMenu? _menu;

        public NoticeButton(NoticeAction action, bool plain, bool shortTitle = false, double height = 26, bool showMenuArrow = true, bool tinted = false)
        {
            (_action, _shortTitle, _showMenuArrow) = (action, shortTitle, showMenuArrow);
            SetResourceReference(StyleProperty, action.Prominent ? "PD.Filled" : plain ? "PD.Plain" : tinted ? "PD.Tinted" : "PD.Quiet");
            (FontFamily, FontSize, FontWeight) = (PDFont.SmallStrong.Family, PDFont.SmallStrong.Size, PDFont.SmallStrong.Weight);
            Height = double.NaN;
            MinHeight = height;
            HorizontalContentAlignment = HorizontalAlignment.Center;
            _label = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            _glyph = ButtonGlyph("", 12);
            var down = showMenuArrow && action.Run is null && action.Menu is not null ? ButtonGlyph(PDGlyph.Down, 9).Margin(4) : null;
            Content = Fill(_label, left: _glyph, right: down);
            FollowHostFocus(this);
            ToolTipService.SetShowOnDisabled(this, true);
            Set(action);
            if (HasMenu)
            {
                Unloaded += CloseOnUnload;
                IsVisibleChanged += CloseWhenUnavailable;
                IsEnabledChanged += CloseWhenUnavailable;
            }
        }

        public void Set(NoticeAction action)
        {
            _action = action;
            this.Named(action.Title);
            AutomationProperties.SetHelpText(this, action.Tip);
            this.Tip(action.Tip.Length == 0 ? action.Title : action.Tip);
            _label.Text = _shortTitle ? action.Short ?? action.Title : action.Title;
            _label.FlowDirection = Direction(_label.Text);
            _glyph.Text = action.Glyph ?? "";
            IsEnabled = !action.Disabled;
            UseIcon(action.Display == NoticeActionDisplay.Icon);
        }

        public void UseIcon(bool icon)
        {
            var hasGlyph = !string.IsNullOrEmpty(_action.Glyph);
            icon &= hasGlyph;
            var label = icon ? Visibility.Collapsed : Visibility.Visible;
            var glyph = hasGlyph && (icon || _action.Display == NoticeActionDisplay.TitleAndIcon) ? Visibility.Visible : Visibility.Collapsed;
            if (_label.Visibility != label) _label.Visibility = label;
            if (_glyph.Visibility != glyph) _glyph.Visibility = glyph;
            _glyph.Margin = new Thickness(0, 0, label == Visibility.Visible && glyph == Visibility.Visible ? 5 : 0, 0);
            var padding = icon ? _action.Glyph == PDGlyph.Down && !_showMenuArrow ? 5 : 7 : 10;
            if (MinWidth == 22) padding = 4;
            Padding = new Thickness(padding, 3, padding, 3);
        }

        private static TextBlock ButtonGlyph(string glyph, double size)
        {
            var icon = Icon(glyph, size);
            icon.ClearValue(TextBlock.ForegroundProperty);
            return icon;
        }

        protected override void OnClick()
        {
            base.OnClick();
            if (_action.Run is { } run) run();
            else if (_menu?.IsOpen == true) _menu.IsOpen = false;
            else OpenMenu();
        }

        private bool HasMenu => _action.Run is null && _action.Menu is not null;

        private void OpenMenu()
        {
            if (!IsEnabled || !IsVisible || !HasMenu || _menu is not null) return;
            var menu = PDMenu.Make(_action.Menu!);
            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.Bottom;
            menu.FlowDirection = FlowDirection;
            menu.Closed += MenuClosed;
            _menu = menu;
            RaiseEvent(new RoutedEventArgs(MenuStateChangedEvent, this));
            menu.IsOpen = true;
            NotifyExpansion(false, true);
        }

        private void CloseOnUnload(object sender, RoutedEventArgs e)
        {
            if (_menu is not null) _menu.IsOpen = false;
        }

        private void CloseWhenUnavailable(object sender, DependencyPropertyChangedEventArgs e)
        {
            if ((!IsVisible || !IsEnabled) && _menu is not null) _menu.IsOpen = false;
        }

        private void MenuClosed(object sender, RoutedEventArgs e)
        {
            var menu = (ContextMenu)sender;
            menu.Closed -= MenuClosed;
            menu.PlacementTarget = null;
            _menu = null;
            RaiseEvent(new RoutedEventArgs(MenuStateChangedEvent, this));
            NotifyExpansion(true, false);
        }

        private void NotifyExpansion(bool wasOpen, bool open) =>
            UIElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                wasOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed, open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);

        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

        private sealed class Peer(NoticeButton button) : ButtonAutomationPeer(button), IExpandCollapseProvider
        {
            public override object? GetPattern(PatternInterface pattern) =>
                pattern == PatternInterface.ExpandCollapse && button.HasMenu ? this : base.GetPattern(pattern);

            public ExpandCollapseState ExpandCollapseState => button._menu?.IsOpen == true ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
            public void Expand() => Change(true);
            public void Collapse() => Change(false);

            private void Change(bool open)
            {
                if (!IsEnabled()) throw new ElementNotEnabledException();
                if (open) button.OpenMenu();
                else if (button._menu is { } menu) menu.IsOpen = false;
            }
        }
    }
}
