using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PadinaDesign;

namespace PullPing.App;

internal static class MainLook
{
    internal static string Glyph(string name) => name.Length > 0 ? AppIcons.Of(name) : "";

    internal static TextBlock Said(string words, PDFont font, string ink = PDColor.Ink, int lines = 1) =>
        PD.Said(words, font, ink, lines: lines).Tip(words);

    /// Puts another element at this place. WPF refuses to assign over a child that is still there.
    internal static void Swap(this Panel panel, int index, UIElement element)
    {
        panel.Children.RemoveAt(index);
        panel.Children.Insert(index, element);
    }

    internal static PDPill Pill(Chip chip)
    {
        var role = (PDRole)chip.Role;
        var pill = new PDPill(chip.Text, Glyph(chip.Glyph), role, chip.Filled).Tip(chip.Text);
        var ink = chip.Filled ? PDColor.CircleInk : PDColor.RoleInk(role);
        if (pill.Child is PDStack line && line.Children[^1] is TextBlock)
            line.Swap(line.Children.Count - 1, Said(chip.Text, PDFont.SmallStrong, ink));
        return pill;
    }

    internal static FrameworkElement Empty(EmptyState state, PDButtonKind kind = PDButtonKind.Tinted)
    {
        var button = state.Run is { } action ? new PDButton(state.Button, action.Run, state.ButtonTip, kind) : null;
        var role = (PDRole)state.Role;
        if (!state.Loading)
        {
            var empty = new PDEmpty(state.Title, state.Text, Glyph(state.Glyph), role, button) { VerticalAlignment = VerticalAlignment.Center };
            if (empty.Content is PDStack content)
            {
                var sign = AppIcons.Sign(role, Glyph(state.Glyph), 56).Margin(0, 0, 0, 6);
                sign.HorizontalAlignment = HorizontalAlignment.Center;
                content.Swap(0, sign);
                content.Swap(1, Centered(state.Title, PDFont.Headline, PDColor.Ink).Heading(1));
                if (state.Text.Length > 0) content.Swap(2, Centered(state.Text, PDFont.Body, PDColor.SecondaryInk));
            }
            return empty;
        }

        var progress = new ProgressBar { IsIndeterminate = true, Width = 96, Height = 4 }.Named(state.Title);
        progress.SetResourceReference(Control.ForegroundProperty, PDColor.Accent);
        progress.SetResourceReference(Control.BackgroundProperty, PDColor.Soft);
        var stack = PD.V(8, Centered(state.Title, PDFont.Headline, PDColor.Ink).Heading(1), progress);
        stack.VerticalAlignment = VerticalAlignment.Center;
        return stack.Margin(16, 8, 16, 8);
    }

    private static TextBlock Centered(string words, PDFont font, string ink)
    {
        var text = Said(words, font, ink, 2);
        text.TextAlignment = TextAlignment.Center;
        return text;
    }

    internal static PDBanner Banner(string text, string glyph, PDRole role, UIElement? action = null)
    {
        var banner = new PDBanner(text, glyph, role, action);
        if (banner.Child is DockPanel line && line.Children[^1] is TextBlock words)
        {
            words.FlowDirection = PD.Direction(text);
            words.TextWrapping = TextWrapping.NoWrap;
            words.Tip(text);
        }
        return banner;
    }

    internal static bool IsWeb(Url? address) => address is not null &&
        Uri.TryCreate(address.Text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0;

    internal static PDButton? Link(Store store, Url? address, string words, string tip)
    {
        if (!IsWeb(address)) return null;
        var link = new PDButton(words, () => store.Windows.Open(address!), tip, PDButtonKind.Plain, small: true);
        link.Content = Said(words, PDFont.Body, PDColor.Accent);
        link.HorizontalAlignment = HorizontalAlignment.Left;
        return link;
    }

    internal static IEnumerable<PDMenuEntry?> Menu(IEnumerable<MenuEntry> entries) => entries.Select(entry =>
        entry.IsLine ? null : new PDMenuEntry(entry.Title, entry.Run is { } action ? action.Run : null, entry.Key,
            entry.Glyph.Length > 0 ? Glyph(entry.Glyph) : null, entry.Checked, entry.Enabled && !entry.IsHeader,
            entry.Items is { } items ? Menu(items).ToArray() : null));

    internal static PDButton MenuButton(string label, string name, string tip, Func<IEnumerable<MenuEntry>> entries,
        string? glyph = null, PDButtonKind kind = PDButtonKind.Quiet)
    {
        PDButton? button = null;
        void Open()
        {
            var items = entries().ToArray();
            var menu = PDMenu.Make(Menu(items));
            Describe(menu, items);
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }
        button = label.Length > 0 ? new PDButton(label, Open, tip, kind, small: true, glyph: glyph, menu: true)
            : PDButton.OnlyIcon(glyph ?? PDGlyph.More, tip, Open);
        return button.Named(name, tip);
    }

    private static void Describe(ItemsControl menu, IEnumerable<MenuEntry> entries)
    {
        foreach (var (item, entry) in menu.Items.OfType<MenuItem>().Zip(entries.Where(entry => !entry.IsLine)))
        {
            item.Header = Said(entry.Title, PDFont.Body);
            item.Tip(entry.Tip);
            ToolTipService.SetShowOnDisabled(item, true);
            if (entry.Items is { } children) Describe(item, children);
        }
    }

    // These snapshots update controls that already own focus, selection, or a scroll viewport.
    internal static FrameworkElement Watch<T>(IChanges changes, Func<T> snapshot, Action<T> update) where T : notnull =>
        new Live<T>(changes, snapshot, value =>
        {
            update(value);
            return new Border();
        }) { Visibility = Visibility.Collapsed };

}
