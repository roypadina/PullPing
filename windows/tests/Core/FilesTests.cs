using System.Diagnostics;
using System.Text;

namespace PullPing.Tests;

public sealed class FilesTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("pullping-files ‏א").FullName;
    public void Dispose() => Directory.Delete(dir, true);
    private string At(string name) => Path.Combine(dir, name);

    [Fact]
    public void OneClaimWins()
    {
        var wins = 0;
        for (var i = 0; i < 100; i++) Parallel.For(0, 8, _ => { if (Files.Claim(At($"c{i}"))) Interlocked.Increment(ref wins); });
        Assert.Equal(100, wins);
    }

    [Fact]
    public async Task ReplacingWhileOthersReadNeverFailsOrTears()
    {
        var path = At("state.json");
        Files.Write(path, Whole('0'));
        using var stop = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var n = 0;
            do { var b = Files.Read(path)!; Assert.Equal(50_000, b.Length); Assert.All(new[] { b[1], b[^1] }, x => Assert.Equal(b[0], x)); n++; } while (!stop.IsCancellationRequested);
            return n;
        })).ToArray();
        Parallel.For(0, 4, w => { for (var i = 0; i < 60; i++) Files.Write(path, Whole((char)('a' + w))); });
        stop.Cancel();
        Assert.All(await Task.WhenAll(readers), n => Assert.True(n > 0));
        Assert.Single(Directory.GetFiles(dir));
        static byte[] Whole(char c) => Encoding.ASCII.GetBytes(new string(c, 50_000));
    }

    [Fact]
    public void AReadChangeWriteUnderTheLockLosesNothing()
    {
        Parallel.For(0, 8, _ =>
        {
            for (var i = 0; i < 25; i++)
                using (Files.Lock(At("n.lock"), TimeSpan.FromSeconds(30)))
                    Files.Write(At("n"), Encoding.ASCII.GetBytes($"{int.Parse(Encoding.ASCII.GetString(Files.Read(At("n")) ?? "0"u8.ToArray())) + 1}"));
        });
        Assert.Equal("200", Encoding.ASCII.GetString(Files.Read(At("n"))!));
    }

    [Fact]
    public void AHeldLockIsAnErrorNotAGoAhead()
    {
        using var held = Files.Lock(At("l"), TimeSpan.Zero);
        var clock = Stopwatch.StartNew();
        Assert.Throws<TimeoutException>(() => Files.Lock(At("l"), TimeSpan.FromMilliseconds(80)));
        Assert.InRange(clock.ElapsedMilliseconds, 60, 5000);
        Assert.Null(Files.TryLock(At("l"), TimeSpan.Zero));
    }

    /// <summary>A scanner holds a file without letting others move it: the write waits for it.</summary>
    [Fact]
    public async Task AFileHeldForAMomentIsTriedAgain()
    {
        if (!OperatingSystem.IsWindows()) return;  // no such hold elsewhere
        Files.Write(At("h"), "old"u8);
        var held = new FileStream(At("h"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var write = Task.Run(() => Files.Write(At("h"), "new"u8));
        await Task.Delay(150);
        Assert.False(write.IsCompleted);
        held.Dispose();
        await write;
        Assert.Equal("new", Encoding.ASCII.GetString(Files.Read(At("h"))!));
    }

    [Fact]
    public void NothingThere()
    {
        Assert.Null(Files.Read(At("no")));
        Assert.Null(Files.Read(At("no/no")));
        Assert.True(Files.Delete(At("no")));
    }

    [Fact]
    public void TheMacAppsFolderIsRefused()
    {
        if (OperatingSystem.IsWindows()) return;
        var real = Path.Combine("/Users", Environment.UserName, "Library/Application Support/PullPing/state.json");
        Assert.Throws<InvalidOperationException>(() => Files.Write(real, "x"u8));
        Assert.Throws<InvalidOperationException>(() => Files.Delete(real));
        Assert.Throws<InvalidOperationException>(() => AppHome.FolderFrom(null));
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("")]
    [InlineData("a \"b\" c")]
    [InlineData("""C:\a b\""")]
    [InlineData("""x\\"y\""")]
    [InlineData("--settings={\"a\": 1} & echo %PATH% | > < ^ !\nשלום 🎉 \\")]
    public void ACommandLineComesBackAsItWas(string argument) =>
        Assert.Equal(["C:\\Program Files\\x.exe", argument, "end"], CommandLine.Split(CommandLine.Join(["C:\\Program Files\\x.exe", argument, "end"])));

    [Fact]
    public void AProgramIsFoundWithItsArguments()
    {
        var info = OperatingSystem.IsWindows() ? new ProcessStartInfo("ping", ["-n", "30", "127.0.0.1"]) : new ProcessStartInfo("/bin/sleep", ["30"]);
        info.RedirectStandardOutput = true;
        using var child = Process.Start(info)!;
        try
        {
            var facts = Processes.Current.Read(child.Id)!;
            Assert.Equal(Environment.ProcessId, facts.Parent);
            Assert.Contains("30", Processes.Current.Arguments(child.Id));
            Assert.Contains(child.Id, Processes.Current.All());
            Assert.InRange(facts.StartedAt, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddSeconds(1));
            var gone = Processes.Current.WaitForExit(child.Id, facts.StartedAt, TestContext.Current.CancellationToken);
            Assert.False(gone.IsCompleted);
            child.Kill();
            Assert.True(gone.Wait(5000, TestContext.Current.CancellationToken));
            Assert.Null(Processes.Current.Read(child.Id));
        }
        finally { if (!child.HasExited) child.Kill(); }
    }
}
