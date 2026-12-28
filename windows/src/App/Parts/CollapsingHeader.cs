using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace PullPing.App.Parts;

// A virtualized body supplies its own scroller so there is still only one scroll viewport.
internal interface IScrollHeaderBody
{
    double HeaderInset { set; }
    ScrollViewer? HeaderScroller { get; }
}

internal sealed class CollapsingHeader : Panel
{
    private const double Travel = 70;
    private readonly HeaderForms _header;
    private readonly UIElement _tall;
    private readonly UIElement _slim;
    private readonly UIElement _body;
    private readonly IScrollHeaderBody _scrollBody;
    private double _offset;
    private double _tallHeight;
    private double _slimHeight;

    public CollapsingHeader(string name, UIElement tall, UIElement slim, UIElement content)
    {
        (_tall, _slim) = (tall, slim);
        _scrollBody = content as IScrollHeaderBody ?? new PlainScroll(content);
        _body = (UIElement)_scrollBody;
        this.Named(name);
        ClipToBounds = true;
        _header = new HeaderForms(tall, slim);
        Children.Add(_body);
        Children.Add(_header);
        Loaded += Listen;
        Unloaded += StopListening;
        ShowHeader();
    }

    public ScrollViewer? Scroller => _scrollBody.HeaderScroller;

    private void Listen(object sender, RoutedEventArgs e)
    {
        _body.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(ScrollChanged));
        SetOffset(Scroller?.VerticalOffset ?? 0);
    }

    private void StopListening(object sender, RoutedEventArgs e) =>
        _body.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(ScrollChanged));

    private void ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Scroller)) SetOffset(e.VerticalOffset);
    }

    private void SetOffset(double offset)
    {
        var next = Math.Clamp(offset, 0, Travel);
        if (next == _offset) return;
        _offset = next;
        ShowHeader();
        InvalidateArrange();
    }

    private void ShowHeader()
    {
        var compact = _offset > Travel * 0.6;
        var shown = compact ? _slim : _tall;
        var hidden = compact ? _tall : _slim;
        var moveFocus = hidden.IsKeyboardFocusWithin;
        shown.Visibility = Visibility.Visible;
        hidden.Visibility = Visibility.Hidden;
        _tall.Opacity = compact || !PDLook.Motion ? 1 : 1 - _offset / Travel * 1.4;
        if (moveFocus && !shown.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)))
            _body.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    protected override Size MeasureOverride(Size room)
    {
        _header.Measure(new Size(room.Width, double.PositiveInfinity));
        _slimHeight = _slim.DesiredSize.Height;
        _tallHeight = Math.Max(_slimHeight, _tall.DesiredSize.Height);
        _scrollBody.HeaderInset = _tallHeight - _slimHeight;
        _body.Measure(new Size(room.Width, Math.Max(0, room.Height - _slimHeight)));
        return new Size(Math.Max(_header.DesiredSize.Width, _body.DesiredSize.Width),
            Math.Max(_tallHeight, _slimHeight + _body.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size size)
    {
        // Only the overlay changes size. The viewport and the space at the head of the content stay fixed.
        _body.Arrange(new Rect(0, _slimHeight, size.Width, Math.Max(0, size.Height - _slimHeight)));
        var height = _tallHeight - (_tallHeight - _slimHeight) * _offset / Travel;
        _header.Clip = new System.Windows.Media.RectangleGeometry(new Rect(0, 0, size.Width, height));
        _header.Arrange(new Rect(0, 0, size.Width, _tallHeight));
        return size;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsEnabledProperty && _header is not null) _header.Opacity = IsEnabled ? 1 : 0.6;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new HeaderPeer(this);

    private sealed class HeaderPeer(CollapsingHeader owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
    }

    private sealed class HeaderForms : Panel
    {
        public HeaderForms(UIElement tall, UIElement slim)
        {
            SetResourceReference(BackgroundProperty, PDColor.Hero);
            Children.Add(tall);
            Children.Add(slim);
        }

        protected override Size MeasureOverride(Size room)
        {
            foreach (UIElement child in Children) child.Measure(room);
            return new Size(Math.Max(Children[0].DesiredSize.Width, Children[1].DesiredSize.Width),
                Math.Max(Children[0].DesiredSize.Height, Children[1].DesiredSize.Height));
        }

        protected override Size ArrangeOverride(Size size)
        {
            foreach (UIElement child in Children) child.Arrange(new Rect(0, 0, size.Width, child.DesiredSize.Height));
            return size;
        }
    }

    private sealed class PlainScroll : ScrollViewer, IScrollHeaderBody
    {
        private readonly Border _inset = new();

        public PlainScroll(UIElement content)
        {
            Focusable = false;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Content = PD.Fill(content, top: _inset);
        }

        double IScrollHeaderBody.HeaderInset { set => _inset.Height = value; }
        ScrollViewer IScrollHeaderBody.HeaderScroller => this;
    }
}
