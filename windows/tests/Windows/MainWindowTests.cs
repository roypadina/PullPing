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

    private static IEnumerable<ContextMenu> Menus() => PresentationSource.CurrentSources.OfType<PresentationSource>()
        .Select(x => x.RootVisual).OfType<Visual>().SelectMany(x => Of<ContextMenu>(x));

    private static IEnumerable<T> Of<T>(DependencyObject root) where T : DependencyObject =>
        LiveFocus.Descendants(root).OfType<T>();
}
