using static PullPing.TestSupport;

namespace PullPing.Tests;

// Test_N11_thePackagedPluginTakesTheAppsVersion exercises the macOS version rewrite.
// Windows make-plugin.sh copies a fixed manifest and has no version input to exercise.
public sealed class ConnectionQATests
{
    [Fact]
    public void Test_N13_aSessionOpenUnderAnyClaudeProfileFolderCountsAsOpen()
    {
        using var sandbox = new TestFolder();
        var home = sandbox.Folder("home");
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid().Lower();
        var env = sandbox.Env(("HOME", home), ("USERPROFILE", home), ("PULLPING_LIVE_DIR", sandbox["live"]), ("PULLPING_REQUESTS", sandbox["requests"]));
        var processes = new FakeProcesses();
        var agent = processes.Add(7, started: now.Plus(-60));
        string Register(string profile) => sandbox.Write(
            $$"""{"pid":{{agent.Pid}},"sessionId":"{{id}}","status":"idle"}""", "home", profile, "sessions", $"{agent.Pid}.json");

        Delivery.Action[] Looks()
        {
            var store = new AutomationStore(null);
            var record = new PendingDelivery
            {
                RuleID = Guid.NewGuid(), RuleName = "Re-review", PrID = "PR_1", Url = "https://github.com/o/r/pull/12", Repo = "o/r", Number = 12,
                EventID = "e1", Label = "New commits", Actor = "ann", Head = "0123456789abcdef", Conversation = id, Agent = AgentKind.Claude,
                Cwd = sandbox.Path, Prompt = "do it", CreatedAt = now,
            };
            store.Mutate(file => file.Deliveries = [record]);
            var desk = new DeliveryDesk(store, env, new(Live.DirectoryOf(env), processes));
            return [.. new[] { 0, 10 }.SelectMany(after =>
                desk.Current(record) is { } current ? desk.Look(current, now: now.Plus(after))?.Actions ?? [] : [])];
        }

        var file = Register(".claude-work");
        var open = Looks();
        Assert.NotEmpty(open);
        Assert.DoesNotContain(open, action => action is Delivery.Action.Resume);
        File.Delete(file);
        Register(".claudex");
        Assert.Contains(Looks(), action => action is Delivery.Action.Resume);
    }
}
