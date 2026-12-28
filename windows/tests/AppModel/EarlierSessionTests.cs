using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>
/// A found earlier session on the buttons: one that worked on the item is resumed, one that only mentions it is a second choice, by its name; and a click does
/// what its label says.
/// </summary>
public sealed class EarlierSessionTests
{
    private const string PrID = RunWorld.PrID, Thread1 = RunWorld.Thread1;

    private static Store Make(StoreFixture world, string tier)
    {
        var store = world.MakeStore(targets: [StoreFixture.Target("t", Launcher.Console)], handler: true);
        store.MutateAutomationFile(x => x.Handler = x.Handler with { WorkingDirectory = world.Work });
        store.Found[PrID] = (new(AgentKind.Codex, Thread1, world.Folder["x.jsonl"], world.Work, world.Work, "Menu-bar look", "", tier, world.Clock.Now.Plus(-7200), false), 1, world.Clock.Now);
        return store;
    }

    [Fact]
    public void AMentionIsASecondChoiceByItsName() => On(world =>
    {
        var store = Make(world, "mention");
        var step = store.AgentStepOf(store.Pr())!;
        Assert.Equal(("New Session", "New"), (step.Title, step.Short));
        var actions = store.HandlerActions(store.Pr(), null, null);
        Assert.Equal(["New Session", "Resume “Menu-bar look”"], actions.Take(2).Select(x => x.Title));
        Assert.Contains("only mentions", actions[1].Help);
        var items = store.HandlerSections(store.Pr())[0].Items;
        Assert.Equal("New Session", items[0].Title);
        Assert.StartsWith($"Resume “Menu-bar look” ({Thread1[..4]}…, ", items[1].Title);
        return Task.CompletedTask;
    });

    [Fact]
    public void OneThatWorkedOnItIsResumed() => On(world =>
    {
        var store = Make(world, "worked");
        Assert.Equal("Resume Earlier", store.AgentStepOf(store.Pr())?.Title);
        Assert.Equal(["Resume Earlier", "New Session"], store.HandlerActions(store.Pr(), null, null).Take(2).Select(x => x.Title));
        return Task.CompletedTask;
    });

    /// <summary>
    /// Every New Session button and menu item, whatever was found: a new session, no link to the old one, and no word in its prompt that sends it back there.
    /// </summary>
    [Fact]
    public void AClickOnNewSessionStartsOne() => On(async world =>
    {
        foreach (var tier in new[] { "pr-link", "worked", "mention" })
        {
            List<Action<Store>> clicks =
            [
                s => s.HandlerActions(s.Pr(), null, null).First(x => x.Title == "New Session").Run.Run(),
                s => s.Perform(new HandlerChoice.New("t"), PrID, null),
            ];
            if (tier == "mention") clicks.Add(s => s.AgentStepOf(s.Pr())!.Run!.Run());
            foreach (var click in clicks)
            {
                var store = Make(world, tier);
                var plan = Assert.Single(await world.Capture(store, () => click(store)));
                Assert.DoesNotContain("session find", plan.PromptText);
                Assert.DoesNotContain("session resume", plan.PromptText);
                Assert.DoesNotContain(Thread1, plan.ToJson().ToJsonString() + plan.PromptText);
                Assert.NotEqual(Thread1, store.LinkFor(store.Pr())?.SessionID);
                Assert.Empty(store.Saved().Deliveries);
            }
        }
        Assert.Empty(world.Failures);
    });

    /// <summary>The activity log once said "(new session) → resumed" for a click on Resume.</summary>
    [Fact]
    public void ActivityNamesTheResumedSession() => On(async world =>
    {
        var store = Make(world, "worked");
        await store.Lines();
        var before = store.Activity.Count;
        store.AgentStepOf(store.Pr())!.Run!.Run();
        await store.Settle(3);
        world.Open(connected: true);  // reopened
        await store.Settle();
        await store.Lines();
        var lines = store.Activity.Skip(before).Where(x => x.PrID == PrID && x.Kind == ActivityEntry.Kinds.Handler).Select(x => x.Automation).ToList();
        Assert.True(lines.Count > 1);
        Assert.DoesNotContain(lines, x => x!.Contains("new session"));
    });

    /// <summary>New: the search itself, in a made-up home. One at a time, its answer kept, and an open pop-up gets the new buttons.</summary>
    [Fact]
    public void ASearchTurnsTheButtonIntoResumeEarlier() => On(async world =>
    {
        var store = world.MakeStore(targets: [StoreFixture.Target("t", Launcher.Console)], handler: true);
        store.MutateAutomationFile(x => x.FindSessions = true);
        Assert.Equal("Handle with Agent", store.HandlerActions(store.Pr(), null, null)[0].Title);
        await Until(() => store.Found.ContainsKey(PrID));
        Assert.Null(store.FoundSession(store.Pr()));  // a miss is kept too
        Assert.Empty(world.Notifications.Replaced);

        var url = store.Pr().Url.Text;
        world.Folder.Write($$"""{"type":"pr-link","sessionId":"{{Thread1}}","prNumber":{{store.Pr().Number}},"prUrl":"{{url}}","cwd":"{{world.Work.Replace("\\", "\\\\")}}"}""" + "\n", ".claude", "projects", "p", $"{Thread1}.jsonl");
        store.FindEarlierSession(PrID);
        await Until(() => world.Notifications.Notes.Count > 0);
        var note = world.Notifications.Notes[^1];
        Assert.Equal($"Earlier session · {store.Pr().Ref.InWords}", note.Title);
        Assert.StartsWith($"Found claude {Thread1[..8]}…", note.Text);
        Assert.Equal(["Resume", "New Session"], note.Actions.Select(x => x.Title));
        Assert.Equal("Resume Earlier", world.Notifications.Replaced[^1].Actions[0].Title);
        Assert.Equal("Resume Earlier", store.AgentStepOf(store.Pr())?.Title);
    });
}
