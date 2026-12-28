using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PullPing;

/// <summary>
/// Files that several programs read and write at once (the app, the command line, hooks, listeners).
/// Two things that hold on a Mac do not hold on Windows (tested with six programs and a virus scanner):
/// a move without overwrite is not "the first one wins", and a move that fails does not mean that another program was faster.
/// So: claim with <see cref="Claim"/> or under a <see cref="Lock"/>, and decide by which files exist, never by the error of a move.
/// </summary>
internal static class Files
{
    /// <summary>How long a file that another program holds is tried again. A scanner lets go within milliseconds.</summary>
    internal static TimeSpan Patience = TimeSpan.FromSeconds(2);

    /// <summary>The whole file, or null when there is none. Never stands in the way of a writer.</summary>
    internal static byte[]? Read(string path)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var stream = Open(path);
                using var data = new MemoryStream();
                stream.CopyTo(data);
                return data.ToArray();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception e) when (IsBusy(e) && clock.Elapsed < Patience) { Thread.Sleep(2); }
        }
    }

    internal static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>Whole files only: a temporary file beside it, then a replace that works while others read. Throws when it cannot.</summary>
    internal static void Write(string path, ReadOnlySpan<byte> data)
    {
        AppHome.Guard(path);
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        MakeFolder(folder);
        var temp = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = Private(temp, FileMode.CreateNew))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            Replace(temp, path);
        }
        catch
        {
            Delete(temp);
            throw;
        }
    }

    /// <summary>Moves <paramref name="from"/> over <paramref name="to"/>, also while others have <paramref name="to"/> open.</summary>
    internal static void Replace(string from, string to)
    {
        AppHome.Guard(to);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (OperatingSystem.IsWindows()) ReplaceOnWindows(from, to);
                else File.Move(from, to, overwrite: true);
                return;
            }
            catch (Exception e) when (IsBusy(e) && File.Exists(from) && clock.Elapsed < Patience) { Thread.Sleep(2); }
        }
    }

    /// <summary>
    /// A file that cannot be read goes to `&lt;name&gt;.broken.json` beside it. The first one there is the one worth keeping, so later ones get the time in their name.
    /// Returns the new name.
    /// </summary>
    internal static string SetAside(string path, string name)
    {
        var start = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, name + ".broken");
        var to = start + ".json";
        while (File.Exists(to))
        {
            to = $"{start}-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture)}.json";
            if (File.Exists(to)) Thread.Sleep(1);
        }
        Replace(path, to);
        return Path.GetFileName(to);
    }

    /// <summary>Creates the file. True for exactly one caller, in any program.</summary>
    internal static bool Claim(string path, ReadOnlySpan<byte> data = default)
    {
        AppHome.Guard(path);
        MakeFolder(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            using var stream = Private(path, FileMode.CreateNew);
            stream.Write(data);
            return true;
        }
        catch (IOException) when (File.Exists(path)) { return false; }
    }

    /// <summary>False: it is still there after <see cref="Patience"/>. A file that is not there counts as deleted.</summary>
    internal static bool Delete(string path)
    {
        AppHome.Guard(path);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception e) when (IsBusy(e))
            {
                if (clock.Elapsed >= Patience) return false;
                Thread.Sleep(2);
            }
        }
    }

    /// <summary>
    /// Holds a lock file, for one read-change-write that several programs do. Released by Windows when the program dies.
    /// Throws <see cref="TimeoutException"/> after <paramref name="wait"/>: going on without the lock is never right.
    /// </summary>
    internal static IDisposable Lock(string path, TimeSpan wait) =>
        TryLock(path, wait) ?? throw new TimeoutException($"{Path.GetFileName(path)} is held by another program");

    /// <summary>Null when another program holds it for longer than <paramref name="wait"/>.</summary>
    internal static FileStream? TryLock(string path, TimeSpan wait)
    {
        AppHome.Guard(path);
        MakeFolder(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try { return Private(path, FileMode.OpenOrCreate); }
            catch (Exception e) when (IsBusy(e))
            {
                if (clock.Elapsed >= wait) return null;
                Thread.Sleep(5);
            }
        }
    }

    /// <summary>A folder only this user can open. `%LOCALAPPDATA%` is one already, and what is inside takes its rights from it.</summary>
    internal static void MakeFolder(string path)
    {
        AppHome.Guard(path);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Another program has it open, or it is being deleted: worth another try. Not: no such file, no right to it for good, disk full.</summary>
    internal static bool IsBusy(Exception e) => e switch
    {
        FileNotFoundException or DirectoryNotFoundException or PathTooLongException => false,
        UnauthorizedAccessException => OperatingSystem.IsWindows(),  // also what Windows says of a file that is about to go
        IOException io => !OperatingSystem.IsWindows() ? io.HResult is 35 or 11 : (io.HResult & 0xFFFF) is 5 or 32 or 33 or 303,
        _ => false,
    };

    private static FileStream Private(string path, FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    [SupportedOSPlatform("windows")]
    private static unsafe void ReplaceOnWindows(string from, string to)
    {
        const uint delete = 0x10000;
        using var file = CreateFile(Path.GetFullPath(from), delete, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, 0, 0);
        if (file.IsInvalid) throw Error(from);
        var name = Path.GetFullPath(to);
        var size = 20 + (name.Length + 1) * sizeof(char);  // FILE_RENAME_INFO: flags, root folder, length, name
        var info = (byte*)NativeMemory.AllocZeroed((nuint)size);
        try
        {
            *(uint*)info = 0x3;  // replace if there, POSIX semantics: readers keep the old file
            *(int*)(info + 16) = name.Length * sizeof(char);
            name.CopyTo(new Span<char>(info + 20, name.Length));
            if (SetFileInformationByHandle(file, 22, info, size)) return;  // FileRenameInfoEx
            var code = Marshal.GetLastPInvokeError();
            if (code is not (1 or 50 or 87)) throw Error(to, code);
        }
        finally { NativeMemory.Free(info); }
        file.Dispose();
        File.Move(from, to, overwrite: true);  // a disk that does not know it (FAT, some network drives)
    }

    private static IOException Error(string path, int? code = null)
    {
        var error = code ?? Marshal.GetLastPInvokeError();
        return new IOException($"{Path.GetFileName(path)}: {Marshal.GetPInvokeErrorMessage(error)}", unchecked((int)0x80070000) | error);
    }

    [DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool SetFileInformationByHandle(SafeFileHandle file, int kind, void* info, int size);
}
