using System.Collections.Concurrent;

namespace PullPing;

/// <summary>Facts of made-up programs. `End` lets one end, and whoever waits for it goes on.</summary>
internal sealed class FakeProcesses : IProcesses
{
    private readonly ConcurrentDictionary<int, (ProcessFacts Facts, IReadOnlyList<string> Arguments, TaskCompletionSource Ended)> all = new();

    public int Self { get; init; } = 1000;

    /// <summary>Returns it. `started`: `TestSupport.T0` when it does not matter.</summary>
    internal ProcessFacts Add(int pid, string path = "claude", int parent = 1, DateTimeOffset? started = null, params string[] arguments)
    {
        var facts = new ProcessFacts(pid, parent, started ?? TestSupport.T0, path);
        all[pid] = (facts, arguments.Length > 0 ? arguments : [path], new(TaskCreationOptions.RunContinuationsAsynchronously));
        return facts;
    }

    internal void End(int pid)
    {
        if (all.TryRemove(pid, out var one)) one.Ended.TrySetResult();
    }

    public ProcessFacts? Read(int pid) => all.TryGetValue(pid, out var one) ? one.Facts : null;
    public IReadOnlyList<string> Arguments(int pid) => all.TryGetValue(pid, out var one) ? one.Arguments : [];
    public IReadOnlyList<int> All() => [.. all.Keys.Where(x => x != Self).Order()];
    public Task WaitForExit(int pid, DateTimeOffset startedAt, CancellationToken stop) =>
        all.TryGetValue(pid, out var one) && one.Facts.StartedAt == startedAt ? one.Ended.Task.WaitAsync(stop) : Task.CompletedTask;
}

/// <summary>Writes down what would have been launched.</summary>
internal sealed class FakeLauncher : ILauncher
{
    private readonly ConcurrentQueue<LaunchPlan> plans = new();
    internal IReadOnlyList<LaunchPlan> Plans => [.. plans];
    internal ValueSet<Launcher> Installed { get; set; } = [Launcher.Console, Launcher.WindowsTerminal, Launcher.Custom];
    /// <summary>What the next launches answer; null = the window opened.</summary>
    internal string? Error { get; set; }

    public bool IsInstalled(Launcher launcher) => Installed.Contains(launcher);
    public Task<(string? Error, string Note)> Launch(LaunchPlan plan)
    {
        plans.Enqueue(plan);
        return Task.FromResult((Error, ""));
    }
}

internal sealed class Clock : IClock
{
    public DateTimeOffset Now { get; set; } = TestSupport.T0;
}

/// <summary>
/// Runs a test the way the app runs: on one thread with a `SynchronizationContext`, so that everything after an `await` is back on it. For tests of `Store`.
/// </summary>
internal static class MainThread
{
    private sealed class Context : SynchronizationContext
    {
        internal readonly BlockingCollection<(SendOrPostCallback Work, object? State)> Queue = [];
        internal int Thread { get; } = Environment.CurrentManagedThreadId;
        public override void Post(SendOrPostCallback d, object? state)
        {
            // What comes after the test's end has nobody to run it, as in an app that quit.
            try { Queue.Add((d, state)); } catch (InvalidOperationException) { }
        }
        public override void Send(SendOrPostCallback d, object? state)
        {
            if (Environment.CurrentManagedThreadId == Thread) { d(state); return; }
            using var done = new ManualResetEventSlim();
            Exception? error = null;
            Post(_ => { try { d(state); } catch (Exception e) { error = e; } finally { done.Set(); } }, null);
            done.Wait();
            if (error is not null) throw new InvalidOperationException("on the main thread", error);
        }
        public override SynchronizationContext CreateCopy() => this;
    }

    /// <param name="limit">A test that hangs fails after it.</param>
    internal static void Run(Func<Task> test, TimeSpan? limit = null)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? error = null;
        var time = limit ?? TimeSpan.FromSeconds(60);
        var thread = new Thread(() =>
        {
            var context = new Context();
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                var work = test();
                work.ContinueWith(_ => context.Queue.CompleteAdding(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                using var stop = new CancellationTokenSource(time);
                try { foreach (var (step, state) in context.Queue.GetConsumingEnumerable(stop.Token)) step(state); }
                catch (OperationCanceledException) { throw new TimeoutException($"the test did not end in {time.TotalSeconds} s"); }
                work.GetAwaiter().GetResult();
            }
            catch (Exception e) { error = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); }
        }) { IsBackground = true, Name = "main thread of a test" };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        error?.Throw();
    }

    internal static T Run<T>(Func<Task<T>> test, TimeSpan? limit = null)
    {
        T result = default!;
        Run(async () => { result = await test(); }, limit);
        return result;
    }
}
