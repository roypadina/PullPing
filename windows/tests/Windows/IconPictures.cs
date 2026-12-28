using System.Windows;
using PadinaDesign;
using PullPing.App;
using static PadinaDesign.PD;

namespace PullPing.Tests;

public sealed class IconPictures
{
    private static readonly string[] Names = [.. typeof(Glyphs).GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).Where(x => x.IsLiteral).Select(x => x.GetRawConstantValue()).OfType<string>().Distinct()];

    [Fact]
    public Task Icons() => WpfHost.Run(() =>
    {
        // Every name of AppModel has an icon of its own.
        Assert.All(Names.Where(x => x != "Info"), x => Assert.NotEqual(PDGlyph.Info, AppIcons.Of(x)));
        WpfHost.Save("icons", () => new PDFlow(14,
            [.. Names.Select(x => (UIElement)V(4, AppIcons.Icon(AppIcons.Of(x), 18, PDColor.Ink), Text(x, PDFont.Small))),
                .. new[] { 28d, 32, 44 }.SelectMany(size => new UIElement[] { AppIcons.Sign(PDMark.Circle, AppIcons.Pull, size, true), AppIcons.Sign(PDRole.Fix, AppIcons.Branch, size), AppIcons.Sign(PDMark.Bubble, PDGlyph.Chat, size) })])
            .Margin(20), 620, 420);
    });
}
