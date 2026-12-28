using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using PadinaDesign;

namespace PullPing.App;

internal sealed class AboutWindow : PDWindow
{
    internal AboutWindow() : base(AboutText.WindowTitle, Make(), 380) { }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        e.Cancel = true;
        Hide();
    }

    internal static FrameworkElement Make()
    {
        FrameworkElement Center(string text, PDFont font, string ink = PDColor.Ink)
        {
            var words = PD.Text(text, font, ink, wrap: true);
            words.TextAlignment = TextAlignment.Center;
            return words;
        }

        PDButton Link(string label, Url url, string tip, PDButtonKind kind = PDButtonKind.Quiet) =>
            new(label, () =>
            {
                try { using var opened = Process.Start(new ProcessStartInfo(url.Text) { UseShellExecute = true }); }
                catch (Win32Exception) { }
            }, tip, kind, small: true);

        return PD.V(12,
            new Image { Source = AppIcon.Picture(), Width = 96, Height = 96, HorizontalAlignment = HorizontalAlignment.Center },
            PD.V(2, Center(AboutText.Name, PDFont.Sentence).Heading(1), Center($"Version {AboutText.Version}", PDFont.Meta, PDColor.SecondaryInk)),
            PD.V(6, Center(AboutText.MadeBy, PDFont.Title), Center(AboutText.Story, PDFont.Body)),
            Centered(new PDFlow(8, Link("GitHub", AboutText.GitHub, "Open the source code in the browser"),
                Link("Report an issue", AboutText.Issues, "Open the issues on GitHub")).Margin(0, 2)),
            PD.Hairline(),
            PD.V(6, Center(AboutText.HelpTitle, PDFont.Title), Center(AboutText.HelpText, PDFont.Meta, PDColor.SecondaryInk)),
            Centered(new PDFlow(8, Link("Request a feature", AboutText.RequestFeature, "Open a form on GitHub"),
                Link("Contribute", AboutText.Contribute, "How to help, on GitHub"))),
            Centered(Link(AboutText.Copyright, AboutText.License, "Read the MIT licence", PDButtonKind.Plain))).Margin(24, 24, 24, 24);
    }

    private static T Centered<T>(T control) where T : FrameworkElement
    {
        control.HorizontalAlignment = HorizontalAlignment.Center;
        return control;
    }
}
