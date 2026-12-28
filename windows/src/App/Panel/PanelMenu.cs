using System.Windows;
using System.Windows.Controls;
using PadinaDesign;

namespace PullPing.App;

internal static class PanelMenu
{
    internal static ValueList<MenuEntry> Tray(Store store) => Menus.Tray(store)
        .Where(entry => entry.Run?.Key != "help")
        .Select(entry => entry.Run?.Key == "quit" ? entry with { Key = "Ctrl+Q" } : entry).ToValueList();

    internal static IReadOnlyList<PDMenuEntry?> Entries(IEnumerable<MenuEntry> entries) =>
        entries.Select(Entry).ToArray();

    private static PDMenuEntry? Entry(MenuEntry entry) => entry.IsLine ? null : new(
        entry.Count > 0 ? $"{entry.Title}  {entry.Count}" : entry.Title,
        entry.Run is { } run ? run.Run : null, entry.Key, entry.Glyph.Length == 0 ? null : AppIcons.Of(entry.Glyph), entry.Checked, entry.Enabled && !entry.IsHeader,
        entry.Items is { } items ? Entries(items) : null);

    internal static ContextMenu Make(IEnumerable<MenuEntry> entries)
    {
        var all = entries.ToArray();
        var lines = all.Where(e => !e.IsLine);
        var menu = PDMenu.Make(Entries(all));
        Decorate(menu, lines);
        return menu;
    }

    private static void Decorate(ItemsControl menu, IEnumerable<MenuEntry> lines)
    {
        foreach (var (item, line) in menu.Items.OfType<MenuItem>().Zip(lines))
        {
            var original = ((TextBlock)item.Header).Text;
            var title = PD.Said(line.Title, line.IsHeader ? PDFont.SmallStrong : PDFont.Body);
            title.MaxWidth = 300;
            title.Tip(line.Tip.Length == 0 ? original : line.Tip);
            var count = line.Count == 0 ? null : PD.Text(line.Count.ToString(), PDFont.Meta, PDColor.Accent);
            var dot = line.IsNew ? Parts.PartLook.Dot() : null;
            item.Header = dot is null && count is null ? title : PD.Fill(title, right: PD.H(6, dot, count).Margin(6));
            item.Named(line.IsNew ? original + ", something new" : original, line.Tip);
            if (line.Tip.Length > 0) item.Tip(line.Tip);
            ToolTipService.SetShowOnDisabled(item, true);
            if (line.Items is { } items) Decorate(item, items.Where(e => !e.IsLine));
        }
    }

    internal static void Below(FrameworkElement target, IEnumerable<MenuEntry> items)
    {
        var menu = Make(items);
        menu.PlacementTarget = target;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        void Close(object sender, RoutedEventArgs e) => menu.IsOpen = false;
        target.Unloaded += Close;
        menu.Closed += (_, _) =>
        {
            target.Unloaded -= Close;
            menu.PlacementTarget = null;
        };
        menu.IsOpen = true;
    }
}
