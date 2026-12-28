using System.ComponentModel;
using System.Diagnostics;

namespace PullPing;

/// <summary>
/// Writes a run's prompt and record under `runs\`, opens the window that runs `pullping.exe agent-run &lt;id&gt;`, and stops: PullPing never talks to the
/// agent. (Swift's AgentLauncher.swift.)
/// </summary>
/// <param name="runsDir">`AutomationStore.RunsDirectory`.</param>
/// <param name="program">null = `AgentRun.Program`.</param>
internal sealed class TerminalLauncher(string runsDir, string? program = null) : ILauncher
{
    private static readonly TimeSpan Keep = TimeSpan.FromDays(7);

    /// <summary>How long a starter (`wt.exe`, the user's own line) may take.</summary>
    internal TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(10);
    internal Func<IReadOnlyList<string>, IReadOnlyDictionary<string, string>> UserEnvironment { get; init; } = AgentRun.UserEnvironment;

    public bool IsInstalled(Launcher launcher) => launcher switch
    {
        Launcher.Console or Launcher.Custom => true,
        Launcher.WindowsTerminal => WindowsTerminal(Paths.Environment) is not null,
        _ => false,
    };

    public Task<(string? Error, string Note)> Launch(LaunchPlan plan) => Task.Run(() => (Open(plan), ""));

    /// <summary>Null when the window opened. After an error nothing of this run can start any more.</summary>
    private string? Open(LaunchPlan plan)
    {
        try
        {
            if (AgentRun.Flaw(plan, plan.RunID, runsDir) is { } flaw) return $"Couldn't write the run files: {flaw}";
            var env = UserEnvironment(plan.DropVariables);
            var line = Line(plan, env);
            plan.Measure(plan.PromptText);  // a resume brings its saved prompt after the planning
            try
            {
                Files.MakeFolder(runsDir);
                RemoveOldRuns(runsDir, DateTimeOffset.UtcNow);
                // The record last: with it the run is complete.
                if ((plan.PromptPath.Length > 0 && !Files.Claim(plan.PromptPath, System.Text.Encoding.UTF8.GetBytes(plan.PromptText))) ||
                    !Files.Claim(AgentRun.RecordPath(runsDir, plan.RunID), Json.Bytes(plan.ToJson(), JsonStyle.Pretties))) return "Couldn't write the run files: this run was launched already";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"Couldn't write the run files: {e.Message}"; }
            // Where the user's own line runs is as on the Mac; ours has no need of the folder, and a running program would hold it.
            using var starter = StartedProgram.Start(line, plan.Launcher == Launcher.Custom ? plan.Cwd : runsDir, env, plan.Focus == OpenFocus.Keep);
            return plan.Launcher == Launcher.Console ? null : Follow(starter, AgentRun.ClaimedPath(runsDir, plan.RunID));
        }
        catch (LaunchError e) { return e.Message; }
        catch (Win32Exception e) { return $"Couldn't start the launcher: {e.Message}"; }
    }

    /// <summary>
    /// The starter ended well, or the run was claimed: many terminals stay as long as their window, and then the claim says that it opened. Otherwise
    /// the claim is taken here, so that a window that comes late starts nothing after the user was told it failed.
    /// </summary>
    private string? Follow(StartedProgram starter, string claimed)
    {
        var clock = Stopwatch.StartNew();
        bool ended;
        while (!(ended = starter.Wait(TimeSpan.FromMilliseconds(50))) && !File.Exists(claimed) && clock.Elapsed < Limit) { }
        if ((ended && starter.ExitCode == 0) || !Files.Claim(claimed)) return null;
        if (ended) return $"The launcher exited with status {starter.ExitCode}";
        starter.Stop();
        return $"The launcher did not finish within {Limit.TotalSeconds:0} seconds";
    }

    /// <summary>What Windows starts: the program's full path and its arguments.</summary>
    internal ValueList<string> Line(LaunchPlan plan, IReadOnlyDictionary<string, string> env)
    {
        var run = AgentRun.Line(plan.RunID, program);
        switch (plan.Launcher)
        {
            case Launcher.Console: return run;
            case Launcher.WindowsTerminal when WindowsTerminal(env, plan.Cwd) is { } terminal:
                return [terminal, "-w", "new", "new-tab", "--title", Escaped(plan.Title), "-d", Escaped(plan.Cwd), .. run.Select(Escaped)];
            case Launcher.Custom when plan.CustomLine.Count > 0:
                // The user's own line may name a shell, but a script would get the title and the folder through `cmd`.
                var found = AgentProgram.Locate(plan.CustomLine[0], env, plan.Cwd) ?? throw LaunchError.ProgramNotFound(plan.CustomLine[0]);
                return AgentProgram.IsProgram(found) ? [found, .. plan.CustomLine.Skip(1)] : throw LaunchError.UnsafeCommand(plan.CustomLine[0]);
            case Launcher.Custom: throw LaunchError.EmptyCustomCommand();
            default: throw LaunchError.NotInstalled(plan.Launcher.Title);
        }
    }

    /// <summary>For `wt.exe`: `;` starts another command of it, also inside an argument.</summary>
    internal static string Escaped(string argument) => argument.Replace(";", "\\;", StringComparison.Ordinal);

    /// <summary>In `PATH`, else where Windows puts it for every user.</summary>
    private static string? WindowsTerminal(IReadOnlyDictionary<string, string> env, string? cwd = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (AgentProgram.Locate("wt.exe", env, cwd) is { } found) return found;
        var usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        return File.Exists(usual) ? usual : null;
    }

    /// <summary>Run files and folders of background runs older than 7 days. One that is held stays for the next time.</summary>
    internal static void RemoveOldRuns(string runsDir, DateTimeOffset now)
    {
        AppHome.Guard(runsDir);
        foreach (var name in RepoIndex.Names(runsDir))
        {
            var path = Path.Combine(runsDir, name);
            try
            {
                if (now - File.GetLastWriteTimeUtc(path) <= Keep) continue;
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                else File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
