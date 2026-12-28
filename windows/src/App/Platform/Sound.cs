using System.Runtime.InteropServices;

namespace PullPing.App;

internal static class Sound
{
    /// <summary>Windows' own name of its notification sound. The user can change or silence it in Windows' sound settings.</summary>
    internal const string Name = "Notification.Default";

    /// <summary>The sound of a notification (Swift: "Pop"), once, at the volume of the system's sounds. Returns at once.</summary>
    internal static void Notification()
    {
        const uint async = 0x1, silentWhenMissing = 0x2, alias = 0x10000, systemSounds = 0x200000;
        PlaySound(Name, 0, async | silentWhenMissing | alias | systemSounds);
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string name, nint module, uint flags);
}
