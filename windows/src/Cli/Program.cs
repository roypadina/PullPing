using System.Diagnostics;
using System.Text;
using PullPing;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var hook = args is ["live", "hook", ..];
        try
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            var env = Paths.Environment;
            if (args is ["--version" or "version", ..])
                return Print(CliResult.Done(Version() is { Length: > 0 } version ? version : "unknown (a development build)"));
            if (args is ["agent-run", var id]) return AgentRun.Run(id);
            if (args is ["smoke", ..])
                return await SmokeRunner.Run(env.GetValueOrDefault("PULLPING_TOKEN") ?? "", env.GetValueOrDefault("PULLPING_STATE"));
            return Print(await Dispatch(args, env), hook);
        }
        catch (Exception e)
        {
            if (hook) return 0;
            // The kind of error only: its text could quote what was read.
            Console.Error.WriteLine($"pullping: unexpected error ({e.GetType().Name})");
            return 1;
        }
    }

    private static async Task<CliResult> Dispatch(string[] args, IReadOnlyDictionary<string, string> env)
    {
        var now = DateTimeOffset.UtcNow;
        var store = new AutomationStore(AutomationStore.DefaultPath, repair: false);
        var prefs = Prefs.File();
        var launcher = new TerminalLauncher(store.RunsDirectory!);
        var setup = new RunCLI.Setup { Env = env, Store = store, Prefs = prefs, Launcher = launcher, Now = now };
        try
        {
            var result = args switch
            {
                ["live", "listen", .. var rest] => LiveCLI.Listen(rest, env),
                ["live", "retry", ..] => await RunCLI.Retry(args, setup),
                ["live", .. var rest] => LiveCLI.Run(rest, store, env, now),
                ["run", ..] or ["session", "resume", ..] or ["handler", "run", ..] => await RunCLI.Run(args, setup),
                ["session", "prune", ..] => await RunCLI.Prune(args, setup),
                ["agent-run", ..] => throw new AutomationCLI.Usage("agent-run takes one run id"),
                _ => AutomationCLI.Run(args, store, env, now, launcher.IsInstalled, () => StateStore.Peek(), Version(), prefs, AppRunning),
            };
            return args is ["live", ..] && store.Failure is { } broken ? new("", $"pullping: {broken}", 1) : result;
        }
        catch (Exception e) when (e is AutomationCLI.Usage or AutomationCLI.Failure or AutomationCLI.HelpRequested)
        {
            return AutomationCLI.Outcome(e, args.FirstOrDefault() ?? "--help");
        }
        catch (Exception e) when (store.Failure is not null && e is (IOException or UnauthorizedAccessException or TimeoutException))
        {
            return new("", $"pullping: {store.Failure}", 1);
        }
    }

    private static int Print(CliResult result, bool hook = false)
    {
        if (result.Output.Length > 0 && (!hook || (result.Status == 0 && result.Error.Length == 0))) Console.WriteLine(result.Output);
        if (!hook && result.Error.Length > 0) Console.Error.WriteLine(result.Error);
        return hook ? 0 : result.Status;
    }

    private static string Version()
    {
        // In a development build the managed program is beside the app host. The Windows package is a single file.
        var program = Path.Combine(AppContext.BaseDirectory, "pullping.dll");
        if (!File.Exists(program)) program = Environment.ProcessPath ?? program;
        return FileVersionInfo.GetVersionInfo(program).ProductVersion?.Split('+', 2)[0] ?? "";
    }

    private static bool AppRunning()
    {
        var processes = Processes.Current;
        return processes.All().Any(pid => processes.Read(pid) is { } facts &&
            string.Equals(Path.GetFileNameWithoutExtension(facts.Path), "PullPingApp", StringComparison.OrdinalIgnoreCase));
    }
}
