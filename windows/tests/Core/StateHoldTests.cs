namespace PullPing.Tests;

/// <summary>New against the Mac: a check's events are saved after the runs that follow from them.</summary>
public sealed class StateHoldTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public async Task NothingIsWrittenWhileHeld()
    {
        using var folder = new TestFolder();
        var file = Path.Combine(folder.Path, "state.json");
        var id = Guid.NewGuid();
        var store = new StateStore(file);
        var outer = store.Hold();
        var inner = store.Hold();
        store.Update(s => { s.LastPollAt = s.LastPollAt.SetItem(id, T0); });
        Assert.False(store.Save());
        inner.Dispose();
        inner.Dispose();  // twice counts once
        Assert.False(store.Save());
        Assert.False(File.Exists(file));

        outer.Dispose();
        for (var i = 0; i < 100 && !File.Exists(file); i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(T0, StateStore.Peek(file).LastPollAt[id]);
        Assert.True(store.Save());
    }

    [Fact]
    public async Task ASaveThatWaitedBeforeTheHoldDoesNotWriteDuringIt()
    {
        using var folder = new TestFolder();
        var file = Path.Combine(folder.Path, "state.json");
        var store = new StateStore(file);
        store.Update(s => { s.LastPollAt = s.LastPollAt.SetItem(Guid.NewGuid(), T0); });
        using var hold = store.Hold();
        await Task.Delay(StateStore.SaveDelay + TimeSpan.FromMilliseconds(400), TestContext.Current.CancellationToken);
        Assert.False(File.Exists(file));
    }
}
