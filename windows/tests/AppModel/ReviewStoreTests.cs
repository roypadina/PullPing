namespace PullPing.Tests;

/// <summary>New, the Mac has no such tests: what two attack reviews found in the app's own logic.</summary>
public sealed class ReviewStoreTests
{
    [Fact]
    public void TheDemoLeavesTheUsersSecretsAlone() => MainThread.Run(() =>
    {
        using var world = new StoreFixture();
        world.Secrets.Set(Keychain.NtfyTokenService, "tk_the_users_own");
        Environment.SetEnvironmentVariable("PULLPING_DEMO", "1");
        Store demo;
        try { demo = Store.Launch(world.Seams); }
        finally { Environment.SetEnvironmentVariable("PULLPING_DEMO", null); }
        demo.NtfyToken = "tk_typed_in_the_demo";
        demo.Stop();
        Assert.Equal("tk_the_users_own", world.Secrets.Get(Keychain.NtfyTokenService));
        return Task.CompletedTask;
    });

    /// <summary>The window opened, and `agent-run` wrote down how it went: 127 without `.started` is an agent that never ran, anything else is not known.</summary>
    [Theory]
    [InlineData("127 0\n", true)]
    [InlineData("129 3\n", false)]
    [InlineData(null, false)]
    public void AStartThatIsKnownToHaveFailedIsCalledSo(string? exit, bool failed) => MainThread.Run(async () =>
    {
        using var world = new StoreFixture();
        var files = StoreFiles.In(world.Folder.Folder("data"));
        var rules = new AutomationStore(files.Automations, repair: false);
        var (runs, id) = (rules.RunsDirectory!, Guid.NewGuid().Lower());
        var sample = world.MakeStore();
        var pr = StoreFixture.Pr(sample);
        var rule = world.Rule("Review");
        var admitted = rules.Admit(new()
        {
            Automation = rule, Trying = true, Pr = pr, EventID = "e1", Name = "Review", RunID = id, Now = world.Clock.Now,
        });
        Assert.True(admitted.Go, admitted.Reason);
        rules.Finish(id, null, "Default terminal");
        Files.Write(AgentRun.RecordPath(runs, id), "{}"u8.ToArray());
        if (exit is not null) Files.Write(AgentRun.ExitPath(runs, id), System.Text.Encoding.ASCII.GetBytes(exit));

        var store = new Store(new StateStore(null), [Fixtures.Personal, Fixtures.Work], new AppSettings(), files, world.Seams);
        store.SetTracked(x => x.Prs = ValueMap.Of<string, TrackedPR>((pr.Id, pr)));
        world.Clock.Now = world.Clock.Now.Plus(Delivery.StartLimit + 1);
        for (var i = 0; i < 2; i++) store.Tick();
        for (var i = 0; i < 20; i++) await Task.Delay(1);
        store.ActivityLog.Flush();
        store.Stop();

        var run = Assert.Single(rules.Load().Runs);
        Assert.Equal(!failed, run.Ok);
        var note = Assert.Single(world.Notifications.Notes);  // said once
        var log = Assert.Single(ActivityLog.Read(files.Activity));
        if (failed)
        {
            Assert.Equal(("Review didn't run", 0), (note.Title, note.Actions.Count));
            Assert.Contains("the agent could not start", note.Text);
            Assert.Contains("the agent could not start", run.Detail);
            Assert.Equal((false, run.Detail), (log.Ok, log.Error));
        }
        else
        {
            Assert.Equal(("Review: not confirmed", "Retry"), (note.Title, Assert.Single(note.Actions).Title));
            Assert.StartsWith("not confirmed: ", log.Error);
        }
    });
}
