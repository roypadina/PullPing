using System.Globalization;
using System.Text;

namespace PullPing;

/// <summary>
/// What Swift hands to `os.Logger`: `pullping.log` in the data folder, at most twice <see cref="MaxBytes"/> with the older half beside it.
/// Never a token, a prompt, a topic or an answer of an agent; a message is one line, whatever is in it. Never throws: a log that cannot be
/// written is no reason to stop.
/// </summary>
internal static class EventLog
{
    internal const long MaxBytes = 1_000_000;
    private static readonly Lock Gate = new();

    internal static string? File
    {
        get
        {
            try { return Path.Combine(AppHome.Folder, "pullping.log"); }
            catch (InvalidOperationException) { return null; }  // no data folder: a test without PULLPING_HOME
        }
    }

    internal static void Info(string category, string message) => Write(File, "info", category, message);
    internal static void Error(string category, string message) => Write(File, "error", category, message);
    /// <summary>The kind and the text of the error, no stack.</summary>
    internal static void Error(string category, string message, Exception e) => Error(category, $"{message}: {e.GetType().Name}: {e.Message}");

    internal static void Write(string? path, string level, string category, string message)
    {
        if (path is null) return;
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.UtcNow:yyyy-MM-dd'T'HH:mm:ss.fff'Z'} {level} {category} [{Environment.ProcessId}] {PromptTemplate.Clean(message, 500)}\n");
        lock (Gate)
        {
            try
            {
                Files.MakeFolder(Path.GetDirectoryName(path)!);
                if (new FileInfo(path) is { Exists: true, Length: > MaxBytes }) Files.Replace(path, path + ".old");
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
                stream.Write(Encoding.UTF8.GetBytes(line));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }
    }
}
