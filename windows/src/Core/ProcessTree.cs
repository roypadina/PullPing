using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PullPing;

/// <summary>
/// A program and everything it starts (a background run). On Windows they live in a job object from the first moment, so nothing gets out, and
/// the job ends with PullPing, however that ends: Windows closes its handles. There is no "please end" as on the Mac: stopping is at once.
/// Elsewhere (tests) it is a process group.
/// </summary>
internal sealed class ProcessTree : IDisposable
{
    private readonly StartedProgram program;
    private readonly SafeWaitHandle? job;
    private readonly Lock gate = new();
    private bool closed;

    private ProcessTree(StartedProgram program, SafeWaitHandle? job) => (this.program, this.job) = (program, job);

    internal int Pid => program.Pid;

    /// <param name="command">Looked up with `AgentProgram.Find`: `LaunchError` when it is not found or a script. `Win32Exception` when it does not start.</param>
    /// <param name="env">All of it: `AgentRun.UserEnvironment()`.</param>
    /// <param name="input">A file: its standard input.</param>
    /// <param name="output">A file, made new; so is `errors`.</param>
    internal static ProcessTree Start(IReadOnlyList<string> command, string cwd, IReadOnlyDictionary<string, string> env, string input, string output, string errors)
    {
        var line = AgentProgram.Find(command, env, cwd);
        AppHome.Guard(output);
        AppHome.Guard(errors);
        if (!OperatingSystem.IsWindows())
        {
            // .NET cannot start a process group of its own, and only `exec` keeps the number.
            const string group = "setpgrp(0,0); open(STDIN,'<',shift) && open(STDOUT,'>',shift) && open(STDERR,'>',shift) or exit 126; exec {$ARGV[0]} @ARGV; exit 127";
            return new(StartedProgram.Start(["/usr/bin/perl", "-e", group, input, output, errors, .. line], cwd, env), null);
        }
        const FileShare inherited = FileShare.ReadWrite | FileShare.Delete | FileShare.Inheritable;
        using var stdin = new FileStream(input, FileMode.Open, FileAccess.Read, inherited);
        using var stdout = new FileStream(output, FileMode.Create, FileAccess.Write, inherited);
        using var stderr = new FileStream(errors, FileMode.Create, FileAccess.Write, inherited);
        var job = StartedProgram.NewJob();
        try { return new(StartedProgram.StartHidden(line, cwd, env, job, stdin.SafeFileHandle, stdout.SafeFileHandle, stderr.SafeFileHandle), job); }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    /// <summary>Its exit code; null: `limit` passed. What it started ends with it either way.</summary>
    internal Task<int?> Wait(TimeSpan limit) =>
        Task.Factory.StartNew<int?>(() =>
        {
            var ended = program.Wait(limit);
            var left = job is null ? [] : StartedProgram.InJob(job);
            Stop();
            // Windows ends a job without waiting for it, and until they are gone their files are still open.
            for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 5 && left.Any(x => Processes.Current.Read(x) is not null);) Thread.Sleep(5);
            return ended ? program.ExitCode : null;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>Ends all of it, now. Again, or after its end: nothing happens.</summary>
    internal void Stop()
    {
        lock (gate)
        {
            if (closed) return;
            if (job is not null) StartedProgram.EndJob(job);
            else if (StartedProgram.Signal(-Pid, 9) != 0) program.Stop();  // not a group yet
        }
    }

    /// <summary>Not while a `Wait` is under way: `Stop` ends that one first.</summary>
    public void Dispose()
    {
        Stop();
        lock (gate) closed = true;
        job?.Dispose();
        program.Dispose();
    }
}

/// <summary>One started program. On Windows with what .NET has no words for: a new console, minimized without the focus, a job from the first moment.</summary>
internal sealed class StartedProgram : IDisposable
{
    private readonly SafeWaitHandle? handle;
    private readonly Process? process;

    private StartedProgram(int pid, SafeWaitHandle? handle, Process? process) => (Pid, this.handle, this.process) = (pid, handle, process);

    internal int Pid { get; }

    /// <summary>In a console window of its own on Windows. `keep`: minimized, and the focus stays where it is.</summary>
    /// <param name="command">Its first word is the full path of a program. Throws `Win32Exception`.</param>
    internal static StartedProgram Start(IReadOnlyList<string> command, string cwd, IReadOnlyDictionary<string, string> env, bool keep = false)
    {
        if (OperatingSystem.IsWindows()) return Create(command, cwd, env, NewConsole, keep ? ShowMinimizedInactive : ShowNormal, null, []);
        var info = Info(command, cwd, env);
        var process = Process.Start(info)!;
        return new(process.Id, null, process);
    }

    /// <summary>Without a window, in `job`, with these three files; no other handle of ours goes along.</summary>
    internal static StartedProgram StartHidden(IReadOnlyList<string> command, string cwd, IReadOnlyDictionary<string, string> env, SafeWaitHandle job, params SafeFileHandle[] files) =>
        Create(command, cwd, env, NoWindow, null, job, files);

    /// <summary>For a start in this console: arguments as a list, no shell, exactly these variables.</summary>
    internal static ProcessStartInfo Info(IReadOnlyList<string> command, string cwd, IReadOnlyDictionary<string, string> env)
    {
        var info = new ProcessStartInfo(command[0], command.Skip(1)) { UseShellExecute = false, WorkingDirectory = cwd };
        info.Environment.Clear();
        foreach (var (name, value) in env) info.Environment[name] = value;
        return info;
    }

    /// <summary>False: `limit` passed.</summary>
    internal bool Wait(TimeSpan limit)
    {
        var time = (int)Math.Min(limit.TotalMilliseconds, int.MaxValue);
        return handle is not null ? WaitForSingleObject(handle, (uint)time) == 0 : process!.WaitForExit(time);
    }

    /// <summary>After its end.</summary>
    internal int ExitCode => handle is null ? process!.ExitCode : GetExitCodeProcess(handle, out var code) ? code : throw new Win32Exception();

    internal void Stop()
    {
        if (handle is not null) _ = TerminateProcess(handle, 1);
        else process!.Kill();
    }

    public void Dispose()
    {
        handle?.Dispose();
        process?.Dispose();
    }

    /// <summary>Everything in it ends when its last handle closes. The handle is ours alone.</summary>
    internal static unsafe SafeWaitHandle NewJob()
    {
        var job = CreateJobObject(0, 0);
        if (job.IsInvalid) throw new Win32Exception();
        const int size = 144;  // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on 64 bits
        var limits = stackalloc byte[size];
        new Span<byte>(limits, size).Clear();
        *(uint*)(limits + 16) = 0x2000;  // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        return SetInformationJobObject(job, 9, limits, size) ? job : throw new Win32Exception();
    }

    internal static void EndJob(SafeWaitHandle job) => TerminateJobObject(job, 1);

    /// <summary>The numbers of the processes in it, at most 500.</summary>
    internal static unsafe int[] InJob(SafeWaitHandle job)
    {
        const int most = 500, size = 8 + most * 8;  // JOBOBJECT_BASIC_PROCESS_ID_LIST: how many there are, how many follow, the numbers
        var list = stackalloc byte[size];
        *(int*)(list + 4) = 0;
        _ = QueryInformationJobObject(job, 3, list, size, 0);  // false: more than fit
        return [.. new ReadOnlySpan<long>(list + 8, *(int*)(list + 4)).ToArray().Select(x => (int)x)];
    }

    private const uint NewConsole = 0x10, NoWindow = 0x0800_0000, UnicodeEnvironment = 0x400, Extended = 0x80000;
    private const ushort ShowNormal = 1, ShowMinimizedInactive = 7;

    private static unsafe StartedProgram Create(IReadOnlyList<string> command, string cwd, IReadOnlyDictionary<string, string> env, uint flags, ushort? show, SafeWaitHandle? job,
        SafeFileHandle[] files)
    {
        var info = new StartupInfo { Size = sizeof(StartupInfo) };
        if (show is { } way) (info.Flags, info.Show) = (0x1, way);  // STARTF_USESHOWWINDOW
        nuint size = 0;
        _ = InitializeProcThreadAttributeList(null, 2, 0, ref size);
        var list = (byte*)NativeMemory.Alloc(size);
        var handles = stackalloc nint[3];
        var jobs = stackalloc nint[1];
        var held = false;
        try
        {
            if (!InitializeProcThreadAttributeList(list, 2, 0, ref size)) throw new Win32Exception();
            info.Attributes = list;
            if (job is not null)
            {
                job.DangerousAddRef(ref held);
                jobs[0] = job.DangerousGetHandle();
                for (var i = 0; i < 3; i++) handles[i] = files[i].DangerousGetHandle();
                (info.Input, info.Output, info.Errors) = (handles[0], handles[1], handles[2]);
                info.Flags |= 0x100;  // STARTF_USESTDHANDLES
                if (!UpdateProcThreadAttribute(list, 0, 0x2000D, jobs, (nuint)sizeof(nint), 0, 0) ||  // PROC_THREAD_ATTRIBUTE_JOB_LIST
                    !UpdateProcThreadAttribute(list, 0, 0x20002, handles, (nuint)(3 * sizeof(nint)), 0, 0)) throw new Win32Exception();  // …_HANDLE_LIST
            }
            var line = (CommandLine.Join(command) + '\0').ToCharArray();  // Windows writes in it
            fixed (char* text = line)
                if (!CreateProcess(command[0], text, 0, 0, job is not null, flags | UnicodeEnvironment | Extended, Block(env), cwd, in info, out var made)) throw new Win32Exception();
                else
                {
                    new SafeWaitHandle(made.Thread, true).Dispose();
                    return new(made.Pid, new(made.Process, true), null);
                }
        }
        finally
        {
            if (held) job!.DangerousRelease();
            if (info.Attributes is not null) DeleteProcThreadAttributeList(list);
            NativeMemory.Free(list);
            GC.KeepAlive(files);
        }
    }

    /// <summary>`name=value`, a zero after each and one more at the end, sorted as Windows wants it.</summary>
    private static string Block(IReadOnlyDictionary<string, string> env) =>
        string.Concat(env.Where(x => x.Key.Length > 0 && !x.Key.Contains('=') && !x.Key.Contains('\0') && !x.Value.Contains('\0'))
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => $"{x.Key}={x.Value}\0")) + "\0";

    /// <summary>Unix: to a process, or with a minus to its group. 0 = sent.</summary>
    [DllImport("libc", EntryPoint = "kill")]
    internal static extern int Signal(int pid, int signal);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct StartupInfo
    {
        internal int Size;
        internal nint Reserved, Desktop, Title;
        internal int X, Y, Width, Height, Columns, Rows, Fill;
        internal uint Flags;
        internal ushort Show, More;
        internal nint MoreData, Input, Output, Errors;
        internal byte* Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal nint Process, Thread;
        internal int Pid, ThreadID;
    }

    [DllImport("kernel32", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool CreateProcess(string program, char* line, nint security, nint threadSecurity, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, string environment,
        string folder, in StartupInfo info, out ProcessInformation made);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool InitializeProcThreadAttributeList(byte* list, int count, uint flags, ref nuint size);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool UpdateProcThreadAttribute(byte* list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returned);

    [DllImport("kernel32")]
    private static extern unsafe void DeleteProcThreadAttributeList(byte* list);

    [DllImport("kernel32", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeWaitHandle CreateJobObject(nint security, nint name);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool SetInformationJobObject(SafeWaitHandle job, int kind, void* info, int size);

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool QueryInformationJobObject(SafeWaitHandle job, int kind, void* info, int size, nint needed);

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeWaitHandle job, uint code);

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeWaitHandle process, uint code);

    [DllImport("kernel32", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int code);
}
