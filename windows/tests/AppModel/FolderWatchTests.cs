using System.Diagnostics;

namespace PullPing.Tests;

public sealed class FolderWatchTests : IDisposable
{
    private readonly string parent = Directory.CreateTempSubdirectory("pullping-watch ‏א").FullName;
    private readonly string dir;
    private int calls;

    public FolderWatchTests()
    {
        dir = Path.Combine(parent, "data");
        Directory.CreateDirectory(Path.Combine(dir, "live"));
        Directory.CreateDirectory(Path.Combine(dir, "requests"));
        Files.Write(At("state.json"), "0"u8);
    }

    public void Dispose() => Directory.Delete(parent, true);
    private string At(string name) => Path.Combine(dir, name);

    [Fact]
    public async Task AChangeIsHeard()
    {
        using var watch = await Watch();
        Files.Write(At("settings.json"), "1"u8);
        await Heard();
        await Heard(() => Files.Write(At("settings.json"), "22"u8));
        await Heard(() => Files.Write(Path.Combine(dir, "requests", "a.json"), "1"u8));
        await Heard(() => File.AppendAllText(At("settings.json"), "3"));
        await Heard(() => Files.Delete(At("settings.json")));
    }

    [Fact]
    public async Task ABurstIsOneCall()
    {
        using var watch = await Watch();
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 40; i++) Files.Write(At($"f{i}.json"), "1"u8);
        await Heard();
        Assert.True(clock.ElapsedMilliseconds >= 240, $"{clock.ElapsedMilliseconds} ms");
        await Task.Delay(700);
        // A slow computer needs longer than one burst for 40 files.
        Assert.InRange(Volatile.Read(ref calls), 1, 1 + (int)(clock.ElapsedMilliseconds - 700) / 250);
    }

    [Fact]
    public async Task TemporaryFilesLocksAndLeftOutFoldersAreNot()
    {
        using var watch = await Watch("live");
        File.WriteAllText(At(".x.tmp"), "1");
        File.Delete(At(".x.tmp"));
        using (Files.Lock(At("settings.lock"), TimeSpan.Zero)) { }
        Files.Write(Path.Combine(dir, "live", "a.json"), "1"u8);
        Directory.CreateDirectory(At("empty"));
        await Quiet();
        await Heard(() => Files.Write(At("live.json"), "1"u8));
    }

    [Fact]
    public async Task WhatTheAppWroteIsNotButTheNextWriterIs()
    {
        using var watch = await Watch();
        Files.Write(At("state.json"), "app"u8);
        watch.Wrote(At("state.json"));
        Files.Delete(At("requests/none.json"));
        watch.Wrote(At("requests/none.json"));
        await Quiet();
        await Heard(() => Files.Write(At("state.json"), "command"u8));

        // Both within one burst: the last one is not the app's.
        Files.Write(At("state.json"), "app again"u8);
        watch.Wrote(At("state.json"));
        await Heard(() => Files.Write(At("state.json"), "command again"u8));

        // Another file in the same burst counts by itself.
        Files.Write(At("state.json"), "app"u8);
        watch.Wrote(At("state.json"));
        await Heard(() => Files.Write(At("settings.json"), "command"u8));
    }

    [Fact]
    public async Task ADeletedFolderThatComesBackIsWatchedAgain()
    {
        using var watch = await Watch();
        Directory.Delete(dir, true);
        await Task.Delay(600);
        Directory.CreateDirectory(dir);
        await Heard(() => { });  // by itself: what happened meanwhile was missed
        await Task.Delay(400);
        await Heard(() => Files.Write(At("settings.json"), "1"u8));
    }

    [Fact]
    public async Task AFolderThatIsNotThereYet()
    {
        Directory.Delete(dir, true);
        using var watch = new FolderWatch(dir, () => Interlocked.Increment(ref calls));
        await Task.Delay(300);
        Assert.Equal(0, calls);
        Files.Write(At("settings.json"), "1"u8);
        await Heard();
    }

    [Fact]
    public async Task NothingAfterItsEnd()
    {
        var watch = await Watch();
        Files.Write(At("settings.json"), "1"u8);
        watch.Dispose();
        watch.Dispose();
        await Quiet();
    }

    [Fact]
    public async Task ItCallsOnTheThreadItWasMadeOn()
    {
        var before = SynchronizationContext.Current;
        var app = new Queued();
        SynchronizationContext.SetSynchronizationContext(app);
        FolderWatch watch;
        try { watch = new FolderWatch(dir, () => Interlocked.Increment(ref calls)); }
        finally { SynchronizationContext.SetSynchronizationContext(before); }
        using (watch)
        {
            await Task.Delay(100);
            Files.Write(At("settings.json"), "1"u8);
            Assert.True(app.Posted.Wait(10_000));
            Assert.Equal(0, calls);
        }
        app.Work!();
        Assert.Equal(0, calls);  // the watch ended while the call was waiting
    }

    private sealed class Queued : SynchronizationContext
    {
        public readonly ManualResetEventSlim Posted = new();
        public Action? Work;
        public override void Post(SendOrPostCallback d, object? state) { Work = () => d(state); Posted.Set(); }
    }

    /// <summary>macOS also reports what happened just before: wait until that is through.</summary>
    private async Task<FolderWatch> Watch(params string[] except)
    {
        if (!OperatingSystem.IsWindows()) await Task.Delay(500);
        var watch = new FolderWatch(dir, () => Interlocked.Increment(ref calls), except);
        await Task.Delay(OperatingSystem.IsWindows() ? 50 : 700);
        Volatile.Write(ref calls, 0);
        return watch;
    }

    private Task Heard(Action after)
    {
        Volatile.Write(ref calls, 0);
        after();
        return Heard();
    }

    private async Task Heard()
    {
        for (var clock = Stopwatch.StartNew(); Volatile.Read(ref calls) == 0 && clock.ElapsedMilliseconds < 10_000;) await Task.Delay(10);
        Assert.NotEqual(0, Volatile.Read(ref calls));
        await Task.Delay(OperatingSystem.IsWindows() ? 350 : 700);  // a late rest of the same change is not the next one
    }

    private async Task Quiet()
    {
        await Task.Delay(1000);
        Assert.Equal(0, Volatile.Read(ref calls));
    }
}
