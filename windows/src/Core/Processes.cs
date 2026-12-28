using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PullPing;

/// <summary>What the core asks about other programs. Tests give it a made-up world.</summary>
internal interface IProcesses
{
    /// <summary>Null when it is gone. The start time tells a reused number from the program that had it before.</summary>
    ProcessFacts? Read(int pid);
    /// <summary>What it was started with, without its environment; empty when Windows does not tell.</summary>
    IReadOnlyList<string> Arguments(int pid);
    IReadOnlyList<int> All();
    int Self { get; }
    /// <summary>Ends when that program ends, at once when it is gone already.</summary>
    Task WaitForExit(int pid, DateTimeOffset startedAt, CancellationToken stop);
}

/// <param name="Path">Its program, or its bare name when the path is not available.</param>
internal sealed record ProcessFacts(int Pid, int Parent, DateTimeOffset StartedAt, string Path);

internal sealed class Processes : IProcesses
{
    internal static IProcesses Current { get; } = new Processes();

    internal sealed record Facts(int Parent, DateTimeOffset StartedAt, string? Name, bool Alive = true);

    public int Self => Environment.ProcessId;

    public ProcessFacts? Read(int pid) =>
        Raw(pid) is { Alive: true } facts ? new ProcessFacts(pid, facts.Parent, facts.StartedAt, facts.Name ?? Arguments(pid).FirstOrDefault() ?? "") : null;

    public IReadOnlyList<int> All() =>
        [.. System.Diagnostics.Process.GetProcesses().Select(p => { using (p) return p.Id; }).Where(id => id > 4 && id != Self)];

    public IReadOnlyList<string> Arguments(int pid)
    {
        if (!OperatingSystem.IsWindows()) return OperatingSystem.IsMacOS() ? MacArguments(pid) : [];
        using var handle = OpenProcess(QueryLimitedInformation, false, pid);
        return handle.IsInvalid ? [] : CommandLine.Split(WindowsCommandLine(handle) ?? "");
    }

    public async Task WaitForExit(int pid, DateTimeOffset startedAt, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            await WaitWindows(pid, startedAt, stop);
            return;
        }
        while (Read(pid)?.StartedAt == startedAt) await Task.Delay(100, stop);
    }

    /// <summary>ProcessCommandLineInformation: a UNICODE_STRING with its text behind it.</summary>
    private static unsafe string? WindowsCommandLine(SafeWaitHandle handle)
    {
        const int information = 60;
        _ = NtQueryInformationProcessRaw(handle, information, null, 0, out var size);
        if (size <= 0) return null;
        var buffer = (byte*)NativeMemory.Alloc((nuint)size);
        try
        {
            return NtQueryInformationProcessRaw(handle, information, buffer, size, out _) != 0
                ? null : new string(*(char**)(buffer + sizeof(nint)), 0, *(ushort*)buffer / sizeof(char));
        }
        finally { NativeMemory.Free(buffer); }
    }

    [DllImport("ntdll.dll", EntryPoint = "NtQueryInformationProcess")]
    private static extern unsafe int NtQueryInformationProcessRaw(SafeWaitHandle process, int kind, void* data, int length, out int needed);

    internal static Facts? Raw(int pid)
    {
        if (pid <= 0)
            return null;
        if (OperatingSystem.IsWindows())
            return ReadWindows(pid);
        if (OperatingSystem.IsMacOS())
            return ReadMac(pid);
        return OperatingSystem.IsLinux() ? ReadLinux(pid) : null;
    }

    private static Facts? ReadWindows(int pid)
    {
        using var handle = OpenProcess(QueryLimitedInformation | Synchronize, false, pid);
        if (handle.IsInvalid || WindowsStartTime(handle) is not { } start)
            return null;
        var parent = NtQueryInformationProcess(handle, 0, out var basic, Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0
            ? (int)basic.ParentPid : 0;
        return new Facts(parent, start, WindowsName(handle), WaitForSingleObject(handle, 0) == WaitTimeout);
    }

    private static string? WindowsName(SafeWaitHandle handle)
    {
        var image = new char[260];
        var length = image.Length;
        if (QueryFullProcessImageName(handle, 0, image, ref length))
            return new string(image, 0, length);

        const int insufficientBuffer = 122;
        if (Marshal.GetLastPInvokeError() != insufficientBuffer)
            return null;
        image = new char[32768];
        length = image.Length;
        return QueryFullProcessImageName(handle, 0, image, ref length) ? new string(image, 0, length) : null;
    }

    private static DateTimeOffset? WindowsStartTime(SafeWaitHandle handle) =>
        GetProcessTimes(handle, out var creation, out _, out _, out _) ? DateTimeOffset.FromFileTime(creation).ToUniversalTime() : null;

    private static async Task WaitWindows(int pid, DateTimeOffset? startedAt, CancellationToken cancellationToken)
    {
        if (pid <= 0)
            return;
        using var process = OpenProcess(QueryLimitedInformation | Synchronize, false, pid);
        if (process.IsInvalid || (startedAt is not null && startedAt != WindowsStartTime(process)))
            return;

        using var handle = new ProcessWaitHandle(process);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => exited.TrySetResult(), null, Timeout.Infinite, true);
        try { await exited.Task.WaitAsync(cancellationToken); }
        finally { registration.Unregister(null); }
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        internal ProcessWaitHandle(SafeWaitHandle process) => SafeWaitHandle = process;
    }

    private static Facts? ReadMac(int pid)
    {
        const int procPidBsdInfo = 3;
        if (ProcPidInfo(pid, procPidBsdInfo, 0, out var info, MacBsdInfo.Size) != MacBsdInfo.Size)
            return null;
        var start = DateTimeOffset.FromUnixTimeSeconds(info.StartSeconds).AddTicks(info.StartMicroseconds * 10);
        return new Facts(info.ParentPid, start, null, info.Status != 5);  // SZOMB
    }

    private static IReadOnlyList<string> MacArguments(int pid)
    {
        if (pid <= 0) return [];
        int[] mib = [1, 49, pid];  // CTL_KERN, KERN_PROCARGS2
        nuint size = 0;
        if (Sysctl(mib, 3, null, ref size, IntPtr.Zero, 0) != 0 || size <= sizeof(int)) return [];
        var bytes = new byte[(int)size];
        if (Sysctl(mib, 3, bytes, ref size, IntPtr.Zero, 0) != 0 || size <= sizeof(int)) return [];
        // The number of arguments, the program's path, zeros, then the arguments; the environment after them does not count.
        var (count, i, end) = (BitConverter.ToInt32(bytes), sizeof(int), (int)size);
        while (i < end && bytes[i] != 0) i++;
        while (i < end && bytes[i] == 0) i++;
        var found = new List<string>();
        while (found.Count < count && i < end)
        {
            var stop = Array.IndexOf(bytes, (byte)0, i, end - i);
            if (stop < 0) break;
            found.Add(Encoding.UTF8.GetString(bytes, i, stop - i));
            i = stop + 1;
        }
        return found;
    }

    private static Facts? ReadLinux(int pid)
    {
        try
        {
            var stat = File.ReadAllText(FormattableString.Invariant($"/proc/{pid}/stat"));
            // The executable name can contain spaces and parentheses, so use its final delimiter.
            var begin = stat.IndexOf('(');
            var end = stat.LastIndexOf(')');
            if (begin < 0 || end <= begin)
                return null;
            var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length <= 19 || LinuxBoot.Value is not { } boot)
                return null;
            var parent = int.Parse(fields[1], CultureInfo.InvariantCulture);
            var start = boot.At.AddSeconds(long.Parse(fields[19], CultureInfo.InvariantCulture) / (double)boot.TicksPerSecond);
            return new Facts(parent, start, stat[(begin + 1)..end], fields[0] is not ("Z" or "X"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static readonly Lazy<(DateTimeOffset At, long TicksPerSecond)?> LinuxBoot = new(() =>
    {
        var ticks = Sysconf(2);  // _SC_CLK_TCK on Linux
        if (ticks <= 0)
            return null;
        var line = File.ReadLines("/proc/stat").FirstOrDefault(s => s.StartsWith("btime ", StringComparison.Ordinal));
        return line is null ? null : (DateTimeOffset.FromUnixTimeSeconds(long.Parse(line.AsSpan(6), CultureInfo.InvariantCulture)), ticks);
    });

    private const uint QueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint WaitTimeout = 258;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        internal IntPtr ExitStatus;
        internal IntPtr PebBaseAddress;
        internal IntPtr AffinityMask;
        internal IntPtr BasePriority;
        internal IntPtr Pid;
        internal IntPtr ParentPid;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int pid);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeWaitHandle process, int informationClass,
        out ProcessBasicInformation information, int length, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeWaitHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeWaitHandle process, int flags, [Out] char[] name, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    // Only these fields of Darwin's proc_bsdinfo are needed. The layout is the same on both supported Mac architectures.
    [StructLayout(LayoutKind.Explicit, Size = Size)]
    private struct MacBsdInfo
    {
        internal const int Size = 136;
        [FieldOffset(4)] internal uint Status;
        [FieldOffset(16)] internal int ParentPid;
        [FieldOffset(120)] internal long StartSeconds;
        [FieldOffset(128)] internal long StartMicroseconds;
    }

    [DllImport("/usr/lib/libproc.dylib", EntryPoint = "proc_pidinfo", SetLastError = true)]
    private static extern int ProcPidInfo(int pid, int flavor, ulong arg, out MacBsdInfo info, int size);

    [DllImport("libc", EntryPoint = "sysctl", SetLastError = true)]
    private static extern int Sysctl(int[] mib, uint count, [Out] byte[]? data, ref nuint size, IntPtr newData, nuint newSize);

    [DllImport("libc", EntryPoint = "sysconf", SetLastError = true)]
    private static extern nint Sysconf(int name);
}
