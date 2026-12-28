using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PadinaDesign;
using PullPing.App;

namespace PullPing.Tests;

/// <summary>The main window as a real window, far off the screen.</summary>
public sealed class MainWindowTests
{
    [Fact]
    public async Task ARightClickOnACardOpensItsMenu()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            var store = Fixtures.SampleStore();
            var window = new MainWindow(store) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000 };
            window.Show();
            await Task.Delay(300);
            var card = Of<PDRow>(window).First(x => x.IsVisible);
            card.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right) { RoutedEvent = UIElement.PreviewMouseUpEvent });
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(100);
                TestContext.Current.SendDiagnosticMessage($"{i}: selected {store.SelectedIDs.Count}, menus {Menus().Count()}");
            }
            Assert.Single(store.SelectedIDs);
            Assert.Contains(Menus(), x => x.IsOpen);
            window.CloseForShutdown();
        });
    }

    [Theory]
    [InlineData("Use smaller icons", 1, false)] [InlineData("Use smaller icons", 2, false)]
    [InlineData("Render the widgets of every page in batches, so that long lists open at once on slow computers too, and keep their place", 1, true)]
    [InlineData("Render the widgets of every page in batches, so that long lists open at once on slow computers too, and keep their place", 2, true)]
    public async Task ATitleIsKnownToBeCut(string title, int lines, bool cut)
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var row = new PDRow(null, title, when: "12m", titleLines: lines) { Width = 420 };
            row.Measure(new Size(420, double.PositiveInfinity));
            row.Arrange(new Rect(row.DesiredSize));
            row.UpdateLayout();
            Assert.Equal(cut, PanelCards.IsCut(Of<TextBlock>(row).First(x => x.Text == title)));
            return Task.CompletedTask;
        });
    }

    private static IEnumerable<ContextMenu> Menus() => PresentationSource.CurrentSources.OfType<PresentationSource>()
        .Select(x => x.RootVisual).OfType<Visual>().SelectMany(x => Of<ContextMenu>(x));

    private static IEnumerable<T> Of<T>(DependencyObject root) where T : DependencyObject =>
        LiveFocus.Descendants(root).OfType<T>();
}
