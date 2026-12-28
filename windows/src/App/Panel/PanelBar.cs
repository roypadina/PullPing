using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using PullPing.App.Parts;
using static PadinaDesign.PD;

namespace PullPing.App;

internal static class PanelBar
{
    internal static UIElement Accounts(Store store) => new Live<AccountSnapshot>(store, () =>
        new(store.Accounts.Count, AccountSegment.Lone(store), new Rows<AccountSegment>(store.MultiAccount ? AccountSegment.All(store) : [])),
        snapshot =>
        {
            if (snapshot.Count == 0) return Said(PDLook.AppName, PDFont.BodyStrong, PDColor.Accent);
            if (snapshot.Count == 1) return Said(snapshot.Lone, PDFont.BodyStrong, PDColor.Accent).Tip(snapshot.Lone);

            var segments = new Grid
            {
                Children = { new PDCapsule { Opacity = 0.65 }.Color(Border.BackgroundProperty, PDColor.Window), H(2, [.. snapshot.Segments.Select(Segment)]).Margin(2, 2, 2, 2) }
            };
            var current = snapshot.Segments.FirstOrDefault(segment => segment.Chosen);
            const string tip = "Choose whose items to show";
            PDButton menu = null!;
            menu = new PDButton("", () => PanelMenu.Below(menu, Menus.Accounts(store)), tip, PDButtonKind.Plain,
                small: true, glyph: PDGlyph.Down).Named("Account", tip);
            menu.Padding = new Thickness(0);
            menu.Content = Fill(Said(current?.Name ?? "", PDFont.BodyStrong, PDColor.Accent).Tip(current?.Tip ?? tip),
                right: Icon(PDGlyph.Down, 10, PDColor.SecondaryInk).Margin(6));
            return new AccountPicker(segments, menu).Margin(0, 0, 0, 2);
        });

    private static UIElement Segment(AccountSegment segment)
    {
        var chosen = segment.Chosen;
        var ink = chosen ? PDColor.OnAccent : PDColor.Ink;
        var words = Said(segment.Title, PDFont.SmallStrong, ink);
        UIElement? signal = segment.Problem.Length > 0 ? Icon(PDGlyph.Warning, 11, chosen ? ink : PDColor.RoleInk(PDRole.Fix))
            : segment.IsNew && !chosen ? PartLook.Dot() : null;
        return new PDButton("", segment.Choose.Run, segment.Tip, chosen ? PDButtonKind.Filled : PDButtonKind.Plain, small: true)
        {
            Content = H(4, words, signal),
            Padding = new Thickness(9, 0, 9, 0),
            Height = 22,
        }.Named(segment.Spoken + (chosen ? ", chosen" : ""), segment.Tip);
    }

    internal static UIElement Banners(Store store, Action close) => new Live<BannerSnapshot>(store,
        () => new(new Rows<AccountBanner>(AccountBanner.All(store))), snapshot => snapshot.Items.Count == 0 ? Hidden() :
            V(7, [.. snapshot.Items.Select(banner => Banner(banner, () =>
            {
                close();
                store.Windows.ShowSettings(SettingsPages.Accounts);
            }))]).Margin(0, 0, 0, 7));

    private static PDBanner Banner(AccountBanner banner, Action fix)
    {
        var bar = new PDBanner(banner.Text, action: new PDButton(AccountBanner.Button, fix, AccountBanner.Tip, small: true));
        foreach (var words in LiveFocus.Descendants(bar).OfType<TextBlock>().Where(words => words.Text == banner.Text))
        {
            words.FlowDirection = Direction(banner.Text);
            words.TextWrapping = TextWrapping.Wrap;
            words.Tip(banner.Text);
        }
        return bar;
    }

    internal static UIElement Filters(Store store, Action<Filter> choose) =>
        new Live<FilterSnapshot>(store, () => new(store.Accounts.Count > 0, new Rows<FilterChip>(FilterChip.All(store))),
            snapshot => snapshot.Show ? new PanelFilters(store, snapshot.Chips, choose) : Hidden());

    internal static UIElement Repository(Store store) => new Live<RepositorySnapshot>(store,
        () => new(store.ActiveRepo(store.PanelRepoChoice, store.PanelScope)), snapshot =>
        {
            if (snapshot.Repository is not { } repository) return Hidden();
            var words = Said($"Only {repository}", PDFont.SmallStrong, PDColor.SecondaryInk).Tip(repository);
            return Fill(words, left: Icon(PDGlyph.Folder, 12, PDColor.SecondaryInk).Margin(0, 0, 6),
                right: new PDButton("Show All", () => store.PanelRepoChoice = "", PanelList.ShowAllTip, PDButtonKind.Plain, small: true)).Margin(0, 5, 0, 0);
        });

    private static Border Hidden() => new() { Visibility = Visibility.Collapsed };

    private sealed record AccountSnapshot(int Count, string Lone, Rows<AccountSegment> Segments);
    private sealed record BannerSnapshot(Rows<AccountBanner> Items);
    private sealed record FilterSnapshot(bool Show, Rows<FilterChip> Chips);
    private sealed record RepositorySnapshot(string? Repository);

    /// <summary>Show the account segments when their full names fit, or the current account and a menu.</summary>
    private sealed class AccountPicker : System.Windows.Controls.Panel
    {
        private readonly FrameworkElement segments;
        private readonly FrameworkElement menu;
        private FrameworkElement shown;

        internal AccountPicker(FrameworkElement segments, FrameworkElement menu)
        {
            (this.segments, this.menu, shown) = (segments, menu, segments);
            Children.Add(segments);
            Children.Add(menu);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            segments.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            menu.Measure(availableSize);
            var next = segments.DesiredSize.Width <= availableSize.Width ? segments : menu;
            var hidden = next == segments ? menu : segments;
            var recover = hidden.IsKeyboardFocusWithin;
            next.Visibility = Visibility.Visible;
            hidden.Visibility = Visibility.Hidden;
            shown = next;
            if (recover)
                _ = Dispatcher.BeginInvoke(() => shown.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.First)));
            return shown.DesiredSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            shown.Arrange(new Rect(0, 0, Math.Min(shown.DesiredSize.Width, finalSize.Width), finalSize.Height));
            return finalSize;
        }
    }
}
