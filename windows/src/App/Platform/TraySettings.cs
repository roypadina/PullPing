using System.ComponentModel;
using System.Diagnostics;

namespace PullPing.App;

/// <summary>Windows 11 hides new tray icons. Only the user can take one out, on this page of Windows' Settings.</summary>
internal static class TraySettings
{
    internal const string Page = "ms-settings:taskbar";

    /// <summary>False: Windows did not open it (a company can block Settings).</summary>
    internal static bool Open()
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(Page) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception) { return false; }
    }
}
