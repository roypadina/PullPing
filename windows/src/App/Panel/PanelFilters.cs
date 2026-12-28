using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace PullPing.App;

/// <summary>Fits the start of the filter list and keeps the chosen filter on the line. More opens the complete filter and repository menu.</summary>
internal sealed class PanelFilters : System.Windows.Controls.Panel
{
    private const double Gap = 6, Inset = 3;
    private readonly IReadOnlyList<FilterChip> filters;
    private readonly PDChip[] chips;
    private readonly PDChip more;
    private readonly PDChip moreWithNews;
    private readonly int chosen;

    internal PanelFilters(Store store, IReadOnlyList<FilterChip> filters, Action<Filter> choose)
    {
        this.filters = filters;
        this.Named("Filters");
        chosen = -1;
        chips = new PDChip[filters.Count];
        for (var i = 0; i < filters.Count; i++)
        {
            var filter = filters[i];
            if (filter.Chosen) chosen = i;
            var chip = new PDChip(filter.Words, () => choose(filter.Filter), filter.Tip, filter.Count, filter.Chosen, isNew: filter.IsNew)
                .Named(filter.Spoken, filter.Tip);
            AutomationProperties.SetAutomationId(chip, filter.Filter.Raw());
            chips[i] = chip;
            Children.Add(chip);
        }
        more = MoreChip(false);
        moreWithNews = MoreChip(true);
        Children.Add(more);
        Children.Add(moreWithNews);

        PDChip MoreChip(bool fresh)
        {
            PDChip button = null!;
            button = new PDChip("More", () =>
            {
                var scope = store.PanelScope;
                var repo = store.ActiveRepo(store.PanelRepoChoice, scope);
                PanelMenu.Below(button, Menus.Filters(FilterChip.Shown(store), store.SignalsIn(scope), store.PanelFilter,
                    store.ReposIn(scope), repo, choose, value => store.PanelRepoChoice = value));
            }, PanelList.MoreTip, chevron: true, isNew: fresh);
            AutomationProperties.SetAutomationId(button, "MoreFilters");
            return button;
        }
    }

    protected override Size MeasureOverride(Size room)
    {
        foreach (UIElement child in Children) child.Measure(new Size(double.PositiveInfinity, room.Height));
        var width = chips.Sum(chip => chip.DesiredSize.Width + Gap) + more.DesiredSize.Width + 2 * Inset;
        return new Size(Math.Min(room.Width, width), more.DesiredSize.Height + 2 * Inset);
    }

    private List<int> Fit(double room)
    {
        var shown = new List<int>(FilterChip.Most + 1);
        var width = Math.Max(more.DesiredSize.Width, moreWithNews.DesiredSize.Width);
        if (chosen >= 0) width += Gap + chips[chosen].DesiredSize.Width;
        for (var i = 0; i < Math.Min(chips.Length, FilterChip.Most); i++)
        {
            var next = i == chosen ? width : width + Gap + chips[i].DesiredSize.Width;
            if (next > room) break;
            shown.Add(i);
            width = next;
        }
        if (chosen >= 0 && !shown.Contains(chosen)) shown.Add(chosen);
        return shown;
    }

    protected override Size ArrangeOverride(Size size)
    {
        var room = Math.Max(0, size.Width - 2 * Inset);
        var shown = Fit(room);
        var hidden = filters.Where((_, i) => !shown.Contains(i)).ToArray();
        var button = hidden.Any(chip => chip.IsNew) ? moreWithNews : more;
        var oldFocus = Keyboard.FocusedElement as PDChip;
        var tip = FilterChip.MoreTip(hidden);
        var news = string.Join(", ", hidden.Where(chip => chip.IsNew).Select(chip => chip.Filter.Title));
        button.Tip(tip).Named("More filters", news.Length == 0 ? tip : $"New activity in {news}. {tip}");
        var visible = shown.Select(i => chips[i]).Append(button).ToArray();
        foreach (PDChip child in Children) child.Visibility = visible.Contains(child) ? Visibility.Visible : Visibility.Hidden;

        var x = Inset;
        foreach (var chip in visible)
        {
            var available = chip == button ? size.Width - Inset - x : size.Width - Inset - x - Gap - button.DesiredSize.Width;
            var width = Math.Max(0, Math.Min(chip.DesiredSize.Width, available));
            chip.Arrange(new Rect(x, Inset, width, Math.Max(0, size.Height - 2 * Inset)));
            x += width + Gap;
        }
        if (oldFocus is not null && Children.Contains(oldFocus) && oldFocus.Visibility == Visibility.Hidden)
            _ = Dispatcher.BeginInvoke(() => button.Focus());
        return size;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var shown = Children.OfType<PDChip>().Where(chip => chip.IsVisible).ToList();
        var index = shown.FindIndex(chip => chip.IsKeyboardFocused);
        if (index < 0) return;
        var next = e.Key switch
        {
            Key.Left or Key.Right => Math.Clamp(index + (Parts.PartLook.TowardEnd(e.Key, FlowDirection) ? 1 : -1), 0, shown.Count - 1),
            Key.Home => 0,
            Key.End => shown.Count - 1,
            _ => -1
        };
        if (next < 0) return;
        shown[next].Focus();
        e.Handled = true;
    }
}
