using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using WindowsKit;

namespace PullPing.App;

internal static class Program
{
    internal const string Quit = "--quit", Background = "--background", Name = "PullPing";

    /// <summary>
    /// `--quit` closes the running copy (the installer), `--background` is the start at sign-in, a `pullping://` link does what it says. Anything else, and
    /// nothing, shows the main window: the way in when the tray icon is hidden.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var message = args is [Quit] or [Background] || Links.Of(args) is not null ? args[0] : "";
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var host = new AppHost(app, message);
        SingleInstance? claim;
        try { claim = SingleInstance.Claim(InstanceName(), message, text => app.Dispatcher.BeginInvoke(() => host.Receive(text))); }
        catch (TimeoutException)
        {
            if (message != Quit) MessageBox.Show("PullPing is running but does not answer. End it in Task Manager, then start it again.", Name, MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
        if (claim is null) return 0;
        using (claim)
        {
            if (message == Quit) return 0;
            app.Startup += (_, _) => host.Start();
            return app.Run();
        }
    }

    /// <summary>A copy with a test folder, and the demo, run beside the user's own.</summary>
    private static string InstanceName()
    {
        if (AppHost.IsDemo) return Name + "-demo";
        if (!AppHome.IsTest) return Name;
        var folder = Path.TrimEndingDirectorySeparator(AppHome.Resolved(AppHome.Folder)).ToUpperInvariant();
        return $"{Name}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder)))[..12]}";
    }
}
