using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>What arrives while Run Automations is off or PullPing is paused (Swift: `StoreCatchUpQATests`). The checks bring no events, so nothing pops up.</summary>
public sealed class StoreCatchUpTests
{
    private const string PrID = RunWorld.PrID;

    /// <summary>A store with one automatic rule and one tracked pull request that waits for my review.</summary>
    internal static Store OnlyOne(StoreFixture world, Automation rule, string head)
    {
        var store = world.MakeStore(configure: x => x.Automations = [rule]);
        store.Mutate(x => x.Prs = ValueMap.Of<string, TrackedPR>((PrID, x.Prs[PrID] with
        {
            HeadOID = head, MyReview = null, Roles = [Role.ReviewRequested], IsDraft = false, State = PRState.Open, ClosedAt = null, Muted = false, Hidden = false, SnoozedUntil = null,
        })));
        return store;
    }

    private static async Task<Store> Baseline(StoreFixture world)
    {
        var store = OnlyOne(world, world.Rule("Review") with { MaxRunsPerPR = 10 }, "a1");
        await Check(world, store);
        Assert.True(store.Saved().Heads![PrID].Done);
        return store;
    }

    /// <summary>One check, and what it started has reached the launcher.</summary>
    private static async Task Check(StoreFixture world, Store store)
    {
        await world.Check(store);
        await Until(() => store.Launching.Count == 0);
    }

    private static void Push(Store store, string head) => store.Edit(x => x with { HeadOID = head });

    /// <summary>31 minutes pass for the catch-up, then a check.</summary>
    private static async Task Later(StoreFixture world, Store store)
    {
        store.MutateAutomationFile(x => { if (x.Heads?.Find(PrID) is { } head) x.Heads = x.Heads.SetItem(PrID, head with { Since = world.Clock.Now.Plus(-1860) }); });
        await Check(world, store);
    }

    /// <summary>The new commit arrives while `stop` holds, is looked at twice, then `go` and twice more. The launches before and after `go`.</summary>
    private static async Task<(int Stopped, int After)> OffAndOn(StoreFixture world, Store store, Action stop, Action go)
    {
        stop();
        Push(store, "b2");
        await Check(world, store);
        await Later(world, store);
        var stopped = world.Launcher.Plans.Count;
        go();
        await Check(world, store);
        await Later(world, store);
        await Check(world, store);
        return (stopped, world.Launcher.Plans.Count - stopped);
    }

    [Fact]
    public void A05TurningRunAutomationsBackOnStartsNoBacklog() => On(async world =>
    {
        var store = await Baseline(world);
        Assert.Equal((0, 0), await OffAndOn(world, store, () => store.SetAutomationsEnabled(false), () => store.SetAutomationsEnabled(true)));

        // A commit that arrives after it is on again is caught up. Any run above is moved out of the cooldown.
        store.MutateAutomationFile(x => x.Runs = x.Runs.Select(y => y with { At = world.Clock.Now.Plus(-3600) }).ToValueList());
        var before = world.Launcher.Plans.Count;
        Push(store, "c3");
        await Check(world, store);
        await Later(world, store);
        await Check(world, store);
        Assert.Equal(1, world.Launcher.Plans.Count - before);
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void A06WhatArrivesWhilePausedIsCaughtUpAfterThePause() => On(async world =>
    {
        var store = await Baseline(world);
        Assert.Equal((0, 1), await OffAndOn(world, store, () => store.Pause(world.Clock.Now.Plus(3600)), () => store.Pause(null)));
        Assert.Empty(world.Failures);
    });
}
