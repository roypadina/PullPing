namespace PullPing.Tests;

public sealed class SessionStateTests
{
    [Fact]
    public void TestRegistryKeepsOnlyLiveEntriesOfTheSession()
    {
        using var config = new TestFolder();
        var env = config.Env(("CLAUDE_CONFIG_DIR", config.Path));
        var socket = config["1.sock"];
        foreach (var (pid, id) in new[] { (1, "s"), (2, "s"), (3, "other") })
        {
            config.Write(Json.Write(Json.Object(("pid", pid), ("sessionId", id), ("name", "n"), ("status", "busy"), ("messagingSocketPath", config[$"{pid}.sock"])), JsonStyle.Line),
                "sessions", $"{pid}.json");
        }

        var processes = new FakeProcesses();
        var mine = config.Write($$"""{"pid":{{processes.Self}},"sessionId":"reused"}""", "sessions", $"{processes.Self}.json");
        DateTimeOffset written = File.GetLastWriteTimeUtc(mine);
        processes.Add(processes.Self, started: written.Plus(-1));
        Assert.Single(ClaudeSessions.RunningNow("reused", env, processes));
        // The current owner of a reused PID started after the registry entry was written.
        processes.Add(processes.Self, started: written.Plus(86_400));
        Assert.Empty(ClaudeSessions.RunningNow("reused", env, processes));
        File.Delete(mine);

        var found = ClaudeSessions.RunningNow("s", env, processes, isAlive: pid => pid != 2);
        var entry = Assert.Single(found);
        Assert.Equal(new[] { "n", socket, "busy" }, new[] { entry.Name, entry.Socket, entry.Status });
        Assert.True(entry.Busy);
    }
}
