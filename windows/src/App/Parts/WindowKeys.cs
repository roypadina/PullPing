using System.Windows;
using System.Windows.Input;

namespace PullPing.App;

internal static class WindowKeys
{
    /// <summary>The Mac's menu bar has these for every window. The main window and the panel handle all their keys themselves.</summary>
    internal static void AddAppKeys(this Window window, Store store)
    {
        On(Command.Close, window.Close);
        On(Command.Refresh, store.Refresh);
        On(Command.MainWindow, store.Windows.ShowMain);
        On(Command.Settings, () => store.Windows.ShowSettings());

        void On(Command command, Action act)
        {
            var routed = new RoutedCommand();
            window.CommandBindings.Add(new CommandBinding(routed, (_, _) => act()));
            foreach (var chord in Shortcuts.Of(command).Keys.Split(", "))
            {
                var (key, modifiers) = MainView.GestureOf(chord);
                window.InputBindings.Add(new KeyBinding(routed, key, modifiers));
            }
        }
    }
}
