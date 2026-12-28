namespace PullPing;

/// <summary>
/// Texts that name the machine. The rest of a text is the Mac's, character for character; a built-in prompt, note or frame never goes
/// through here, because a stored prompt that equals an old default is replaced on load.
/// </summary>
internal static class Words
{
    internal const string ThisComputer = "this PC";
    internal const string Tray = "system tray";
    internal const string SecretStore = "Windows";

    private static readonly (string Mac, string Pc)[] Pairs =
    [
        ("this Mac", ThisComputer), ("This Mac", "This PC"), ("the Mac", "the PC"), ("The Mac", "The PC"), ("a Mac", "a PC"), ("your Mac", "your PC"),
        ("menu-bar", "system-tray"), ("menu bar", Tray), ("Menu bar", "System tray"), ("Menu Bar", "System Tray"),
        ("the keychain", SecretStore), ("The keychain", SecretStore), ("Keychain", SecretStore), ("keychain", SecretStore),
        ("macOS log", "log file"), ("macOS", "Windows"),
    ];

    /// <summary>A text of the Mac app as this app says it.</summary>
    internal static string Pc(string macText) => Pairs.Aggregate(macText, (text, pair) => text.Replace(pair.Mac, pair.Pc, StringComparison.Ordinal));
}
