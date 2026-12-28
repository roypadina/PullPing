namespace PullPing.Tests;

/// <summary>The app beside the `pullping` command: one preferences store in memory, both writing it.</summary>
public sealed class StoreConfigTests
{
    private static void Command(Prefs prefs, params string[] line)
    {
        var result = AutomationCLI.Run(line, new AutomationStore(null), new Dictionary<string, string>(), DateTimeOffset.UtcNow, prefs: prefs);
        Assert.True(result.Status == 0, result.Error);
    }

    private static (Store Store, Prefs Prefs) Both()
    {
        var world = Fixtures.SampleStore();
        var prefs = Prefs.Memory((DefaultsKey.Settings, world.Settings.ToJson()), (DefaultsKey.Accounts, Json.Array(world.Accounts.Select(x => x.ToJson()))));
        return (new(world.State, world.Accounts, world.Settings, prefs: prefs), prefs);
    }

    /// <summary>With what the two commands write; the next one runs the commands themselves.</summary>
    [Fact]
    public void AChangeFromOutsideReachesTheAppAndNeitherLosesTheOthers()
    {
        var (store, prefs) = Both();
        prefs.Save(store.Settings with { UpdateKindsByRepo = ValueMap.Of<string, ValueSet<EventKind>>(("octo-org/widgets", [EventKind.Merged])) }, store.Settings);
        prefs.Save([store.Accounts[0] with { Enabled = false }, store.Accounts[1]], store.Accounts);
        Check(store, prefs);
    }

    [Fact]
    public void TestACommandReachesTheAppAndNeitherLosesTheOthersChange()
    {
        var (store, prefs) = Both();
        Command(prefs, "settings", "set", "updateKindsByRepo", """{"octo-org/widgets":["merged"]}""", "--merge");
        Command(prefs, "accounts", "disable", store.Accounts[0].Login);
        Check(store, prefs);
    }

    private static void Check(Store store, Prefs prefs)
    {
        Assert.Empty(store.Settings.UpdateKindsByRepo);  // not told yet
        // The app saves before it was told: another entry of the same object, and another field of the same account.
        store.Settings = store.Settings with { UpdateKindsByRepo = store.Settings.UpdateKindsByRepo.SetItem("octo-org/api", []) };
        store.ChangeAccount(store.Accounts[0].Id, x => x with { Label = "Work" });
        Assert.Equal(ValueMap.Of<string, ValueSet<EventKind>>(("octo-org/widgets", [EventKind.Merged]), ("octo-org/api", [])), prefs.Settings.UpdateKindsByRepo);
        Assert.Equal(("Work", false), (prefs.Accounts[0].Label, prefs.Accounts[0].Enabled));

        prefs.Changed = false;
        store.PickUp();
        Assert.Equal(prefs.Settings, store.Settings);
        Assert.False(store.Accounts[0].Enabled);
        Assert.False(prefs.Changed, "taking a change in writes nothing: that could undo the next one");
    }

    // The logic of the Mac's `WatchEverythingTests`: repositories at level Everything. Its agent button needs part 2 (`AgentStepTests`), its test of the open
    // Repositories page a window.

    /// <summary>Someone else's pull request in a repository I only watch.</summary>
    private static TrackedPR Watched(Store store, EventKind kind = EventKind.Comment) => new("PR_90", store.Accounts[0].Id, store.Now.Plus(-86_400))
    {
        Repo = "octo-org/website", Number = 90, Title = "Add a dark theme", AuthorLogin = "sam", FoundByList = true, Everything = true, Ci = CIState.Success,
        Url = new("https://github.com/octo-org/website/pull/90"), UpdatedAt = store.Now.Plus(-240),
        Events = [new($"x-{kind.Raw()}", "PR_90", kind, "erin", store.Now.Plus(-240), "Looks good on my side.", null, false)],
    };

    [Fact]
    public void Test_theDotFollowsTheChecklist()
    {
        var store = Fixtures.SampleStore();
        int Dot(EventKind kind = EventKind.Comment, bool everything = true)
        {
            var pr = Watched(store, kind) with { Everything = everything };
            store.SetTracked(x => x.Prs = ValueMap.Of((pr.Id, pr)));
            return store.NewCount;
        }
        store.Settings = store.Settings with { UpdateKinds = [EventKind.Comment] };
        Assert.Equal(1, Dot());
        Assert.Equal(0, Dot(EventKind.Labeled));  // not ticked
        Assert.Equal(0, Dot(everything: false));  // New Items
        store.Settings = store.Settings with { UpdateKindsByRepo = ValueMap.Of<string, ValueSet<EventKind>>(("octo-org/website", [EventKind.Labeled])) };
        Assert.Equal(0, Dot());  // the repository's own list
        Assert.Equal(1, Dot(EventKind.Labeled));
    }

    [Fact]
    public void Test_theirOwnSectionInWatching()
    {
        var store = Fixtures.SampleStore();
        store.SetTracked(x => x.Prs = x.Prs.SetItem("PR_90", Watched(store)));
        var sections = Filter.Watching.Sections(store.PrsIn(Scope.All, Filter.Watching));
        Assert.Equal(["", "In Watched Repositories"], sections.Select(x => x.Title));
        Assert.Equal(["PR_90"], sections[^1].Prs.Select(x => x.Id));
        Assert.DoesNotContain(store.PrsIn(Scope.All, Filter.NeedsMe), x => x.Id == "PR_90");
    }
}
