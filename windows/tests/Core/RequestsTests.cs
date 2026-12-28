using static PullPing.TestSupport;

namespace PullPing.Tests;

/// <summary>The queue between `pullping pr|repos` and the app. The verbs themselves: `ConfigCLITests`.</summary>
public sealed class RequestsTests : IDisposable
{
    private readonly TestFolder folder = new();
    private string Queue => folder["requests"];
    public void Dispose() => folder.Dispose();

    [Fact]
    public void TheyComeInTheirOrderAndNameTheirItem()
    {
        Assert.Empty(StateRequest.Pending(Queue));  // no folder yet
        StateRequest[] asked =
        [
            new(StateRequest.Actions.Snooze, "octo-org/widgets#12", T0, "1h", "s1"), new(StateRequest.Actions.Dismiss, "https://github.com/octo-org/widgets/discussions/12", T0),
            new(StateRequest.Actions.MuteRepo, "Octo-Org/Widgets", T0),
        ];
        var files = asked.Select(x => { Thread.Sleep(2); return x.Enqueue(Queue); }).ToList();
        folder.Write("half", "requests", ".x.tmp");
        var pending = StateRequest.Pending(Queue);
        Assert.Equal(files, pending.Select(x => x.File));
        Assert.Equal(asked, pending.Select(x => x.Request));
        Assert.Matches(@"\A[0-9]{16}-[0-9A-F-]{36}\.json\z", Path.GetFileName(files[0]));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(files[0]));

        TrackedPR Pr(string id, int number, bool discussion = false) => new(id, Guid.NewGuid(), T0)
        {
            Repo = "octo-org/widgets", Number = number, IsDiscussion = discussion, Url = new($"https://github.com/octo-org/widgets/{(discussion ? "discussions" : "pull")}/{number}"),
        };
        var state = new TrackedState { Prs = new[] { Pr("A", 12), Pr("B", 12), Pr("C", 13), Pr("D", 12, true) }.ToValueMap(x => x.Id, x => x) };
        Assert.Equal(["A", "B"], asked[0].Ids(state));  // every account's copy
        Assert.Equal(["D"], asked[1].Ids(state));
        Assert.Empty(asked[2].Ids(state));
    }

    /// <summary>Swift: `ReviewFixesTests.testRequestQueuedBy0151`.</summary>
    [Fact]
    public void ARequestQueuedByAnOlderVersion()
    {
        folder.Write("""{"action":"hide","target":"octo-org/widgets#12","at":"2027-01-15T10:00:00Z","by":""}""", "requests", "1-a.json");
        Assert.Equal(StateRequest.Actions.Dismiss, Assert.Single(StateRequest.Pending(Queue)).Request.Action);
    }

    [Fact]
    public void OneThatIsNoRequestGoesAndTheRestStay()
    {
        folder.Write("""{"action":"explode","target":"x","at":"2027-01-15T10:00:00Z","by":""}""", "requests", "1-a.json");
        folder.Write("[", "requests", "2-b.json");
        folder.Write("mine", "requests", "notes.txt");
        new StateRequest(StateRequest.Actions.Read, "octo-org/widgets#12", T0).Enqueue(Queue);
        Assert.Single(StateRequest.Pending(Queue));
        Assert.Equal((false, false, true), (folder.Has("requests", "1-a.json"), folder.Has("requests", "2-b.json"), folder.Has("requests", "notes.txt")));
        Assert.Single(StateRequest.Pending(Queue));  // looking takes nothing away
    }
}
