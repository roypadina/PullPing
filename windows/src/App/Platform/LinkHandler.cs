using Microsoft.Win32;

namespace PullPing.App;

/// <summary>`pullping://` links for this Windows user. What such a link may do is in <see cref="Links"/>.</summary>
internal static class LinkHandler
{
    private const string Key = @"Software\Classes\" + Links.Scheme;
    private const string CommandKey = Key + @"\shell\open\command";

    /// <summary>Points the links to this exe. <paramref name="root"/> is another place than the user's registry in tests.</summary>
    internal static void Register(string exe, RegistryKey? root = null)
    {
        root ??= Registry.CurrentUser;
        using (var key = root.CreateSubKey(Key))
        {
            key.SetValue("", "URL:PullPing");
            key.SetValue("URL Protocol", "");
        }
        using var command = root.CreateSubKey(CommandKey);
        command.SetValue("", Command(exe));
    }

    /// <summary>For the uninstaller. Another copy, or another program, may have taken the links since: then they stay.</summary>
    internal static void Unregister(string exe, RegistryKey? root = null)
    {
        root ??= Registry.CurrentUser;
        using (var command = root.OpenSubKey(CommandKey))
            if (!string.Equals(command?.GetValue("") as string, Command(exe), StringComparison.OrdinalIgnoreCase)) return;
        root.DeleteSubKeyTree(Key, throwOnMissingSubKey: false);
    }

    private static string Command(string exe) => $"\"{exe}\" \"%1\"";
}
