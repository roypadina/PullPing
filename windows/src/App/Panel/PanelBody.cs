using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

/// <summary>Keeps the filter bar below either header height and gives the card list a finite, single viewport.</summary>
internal sealed class PanelBody : System.Windows.Controls.Panel, IScrollHeaderBody
{
    private readonly ScrollViewer bar;
    private readonly FrameworkElement list;
    private readonly IScrollHeaderBody scrollBody;
    private double inset;

    internal PanelBody(FrameworkElement bar, CardList<RowContent> list)
    {
        this.list = list;
        scrollBody = list;
        this.bar = new ScrollViewer
        {
            Content = bar,
            Focusable = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        }.Color(ScrollViewer.BackgroundProperty, PDColor.Window);

        Children.Add(this.bar);
        Children.Add(list);
        SetZIndex(this.bar, 1);
        list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (e.VerticalChange != 0 && e.OriginalSource == scrollBody.HeaderScroller) InvalidateArrange();
        }));
    }

    double IScrollHeaderBody.HeaderInset
    {
        set
        {
            inset = value;
            scrollBody.HeaderInset = value;
        }
    }

    ScrollViewer? IScrollHeaderBody.HeaderScroller => scrollBody.HeaderScroller;

    protected override Size MeasureOverride(Size room)
    {
        // Several account errors can fill the bar. Leave a viewport for the list on a short screen.
        var barRoom = Math.Max(0, room.Height - inset - 64);
        bar.Measure(new Size(room.Width, barRoom));
        list.Measure(new Size(room.Width, Math.Max(0, room.Height - bar.DesiredSize.Height)));
        return new Size(Math.Max(bar.DesiredSize.Width, list.DesiredSize.Width), bar.DesiredSize.Height + list.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var height = bar.DesiredSize.Height;
        var offset = scrollBody.HeaderScroller?.VerticalOffset ?? 0;
        bar.Arrange(new Rect(0, Math.Max(0, inset - offset), size.Width, height));
        list.Arrange(new Rect(0, height, size.Width, Math.Max(0, size.Height - height)));
        return size;
    }
}
