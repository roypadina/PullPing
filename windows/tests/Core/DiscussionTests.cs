using System.Globalization;
using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

// `FakeGitHub` plus discussions and issue comments: the three discussion queries and `LastWords`.
internal sealed class FakeDiscussions
{
    internal sealed record Said(string Id = "", string Author = "alice", DateTimeOffset At = default, string Body = "Any news?",
        bool Bot = false, ValueList<Said>? Replies = null, int OlderReplies = 0);

    internal sealed record Discussion(int Number = 1, string Repo = "dana/app", string Author = "alice", bool Bot = false,
        string Body = "", DateTimeOffset? Created = null, DateTimeOffset? Updated = null, DateTimeOffset? ClosedAt = null,
        string? Reason = null, bool MayClose = false, bool Answerable = true, (string Id, string By, DateTimeOffset At)? Answer = null,
        ValueList<Said>? Comments = null, int Older = 0);

    internal FakeGitHub Github { get; }
    internal Dictionary<string, Discussion> Items { get; } = new(StringComparer.Ordinal);
    internal ValueList<string>? Found { get; set; }
    internal Dictionary<string, (string Author, bool Bot, ValueList<Said> Comments, int Older)> IssueComments { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, HttpReply> Overrides { get; } = new(StringComparer.Ordinal);
    internal HashSet<string> FailIDs { get; } = new(StringComparer.Ordinal);
    internal int? Remaining { get; set; }
    internal FakeTransport Transport { get; }

    internal FakeDiscussions(FakeGitHub? github = null)
    {
        Github = github ?? new FakeGitHub();
        Transport = new FakeTransport(Reply);
    }

    internal static readonly HttpReply Refused = FakeTransport.Reply(200,
        """{ "data": null, "errors": [{ "type": "FORBIDDEN", "path": ["search"], "message": "Resource not accessible by personal access token" }] }""");

    private static JsonObject Who(string login, bool bot) => Json.Object(("__typename", bot ? "Bot" : "User"), ("login", login));

    private static JsonObject Comment(Said said, bool reply = false)
    {
        var result = Json.Object(("id", said.Id), ("url", $"https://github.com/x#{said.Id}"),
            ("createdAt", Iso(said.At == default ? T0 : said.At)), ("body", said.Body), ("author", Who(said.Author, said.Bot)));
        var replies = said.Replies ?? [];
        if (!reply) result["replies"] = Json.Object(("totalCount", replies.Count + said.OlderReplies),
            ("nodes", new JsonArray(replies.Select(x => Comment(x, reply: true)).ToArray())));
        return result;
    }

    private static JsonObject Node(string id, Discussion d)
    {
        var comments = d.Comments ?? [];
        var answer = d.Answer;
        var value = Json.Object(("id", id), ("number", d.Number), ("title", $"Discussion {d.Number}"),
            ("url", $"https://github.com/{d.Repo}/discussions/{d.Number}"), ("body", d.Body),
            ("createdAt", Iso(d.Created ?? T0.Plus(-86_400 * 30))), ("updatedAt", Iso(d.Updated ?? T0)), ("closed", d.ClosedAt is not null),
            ("closedAt", d.ClosedAt?.Iso()), ("stateReason", d.Reason), ("viewerCanClose", false), ("viewerCanReopen", d.MayClose),
            ("author", Who(d.Author, d.Bot)), ("category", Json.Object(("name", "Q&A"), ("isAnswerable", d.Answerable))),
            ("repository", Json.Object(("nameWithOwner", d.Repo))), ("isAnswered", d.Answerable ? JsonValue.Create(answer is not null) : null),
            ("answerChosenAt", answer?.At.Iso()), ("answerChosenBy", answer is { } a ? Who(a.By, false) : null),
            ("answer", answer is { } marked ? Json.Object(("id", marked.Id), ("url", $"https://github.com/x#{marked.Id}")) : null),
            ("comments", Json.Object(("totalCount", comments.Count + d.Older), ("nodes", new JsonArray(comments.Select(c => Comment(c)).ToArray())))));
        foreach (var optional in new[] { "closedAt", "stateReason", "isAnswered", "answerChosenAt", "answerChosenBy", "answer" })
            if (!value.ContainsKey(optional)) value[optional] = null;
        return value;
    }

    private JsonObject? Stamp(string id) => Items.TryGetValue(id, out var discussion) ? new JsonObject
    {
        ["id"] = id,
        ["updatedAt"] = Iso(discussion.Updated ?? T0),
        ["closed"] = discussion.ClosedAt is not null,
        ["isAnswered"] = discussion.Answerable ? JsonValue.Create(discussion.Answer is not null) : null,
    } : null;

    private JsonObject? LastWords(string id) => IssueComments.TryGetValue(id, out var item) ? Json.Object(
        ("id", id), ("createdAt", Iso(T0.Plus(-9000))), ("author", Who(item.Author, item.Bot)),
        ("comments", Json.Object(("totalCount", item.Comments.Count + item.Older),
            ("nodes", new JsonArray(item.Comments.Select(x => Comment(x, reply: true)).ToArray()))))) : null;

    private HttpReply Reply(HttpCall request)
    {
        var (name, variables) = FakeTransport.Operation(request);
        if (Overrides.TryGetValue(name, out var reply)) return reply;
        var ids = variables["ids"] is JsonArray list ? Json.Texts(list) : [];
        var data = new JsonObject();
        switch (name)
        {
            case "DiscoverDiscussions":
                var all = Found?.ToArray() ?? Items.Where(x => x.Value.ClosedAt is null).OrderBy(x => x.Key, StringComparer.Ordinal)
                    .OrderByDescending(x => x.Value.Updated ?? T0).Select(x => x.Key).ToArray();
                int.TryParse(Json.AsText(variables["after"]), CultureInfo.InvariantCulture, out var start);
                data["search"] = Json.Object(("discussionCount", all.Length),
                    ("pageInfo", Json.Object(("hasNextPage", start + 100 < all.Length), ("endCursor", (start + 100).ToString(CultureInfo.InvariantCulture)))),
                    ("nodes", new JsonArray(all.Skip(start).Take(100).Select(Stamp).ToArray())));
                break;
            case "DiscussionStamps":
                data["nodes"] = new JsonArray(ids.Select(Stamp).ToArray());
                break;
            case "RefreshDiscussions":
                if (FailIDs.Overlaps(ids)) return FakeTransport.Reply(500, "oops");
                data["nodes"] = new JsonArray(ids.Select(id => Items.TryGetValue(id, out var d) ? Node(id, d) : null).ToArray());
                break;
            case "LastWords":
                data["nodes"] = new JsonArray(ids.Select(LastWords).ToArray());
                break;
            default:
                return Github.Reply(request);
        }
        data["rateLimit"] = Json.Object(("cost", 1), ("remaining", Remaining ?? Github.Remaining), ("resetAt", Iso(T0.Plus(3600))));
        return FakeTransport.Reply(200, Json.Write(Json.Object(("data", data)), JsonStyle.Line));
    }

    internal string[] Operations(int from = 0) => Transport.Requests.Skip(from).Select(x => FakeTransport.Operation(x).Name).ToArray();
}

public sealed class DiscussionTests
{
    private readonly Account account = new("dana");
    private readonly FakeDiscussions hub = new();
    private readonly Clock clock = new();
    private readonly StateStore store = new(null);
    private readonly Poller poller;
    private AppSettings settings = new() { TrackDiscussions = true };

    public DiscussionTests() => poller = MakePoller(hub);

    private Poller MakePoller(FakeDiscussions server) => new(server.Transport, _ => "test-token", store, () => settings, clock: clock);

    private DateTimeOffset At(double seconds) => T0.Plus(seconds);

    private async Task<AccountResult> Poll(double seconds)
    {
        clock.Now = At(seconds);
        var result = await poller.Poll(account: account);
        return Assert.IsType<AccountResult>(result);
    }

    // An empty first sync at t0, then D_1: alice's new question.
    private async Task Started()
    {
        await Poll(0);
        hub.Items["D_1"] = new FakeDiscussions.Discussion(Created: At(100), Updated: At(100));
        await Poll(180);
    }

    private TrackedPR Item(string id = "D_1") => Assert.IsType<TrackedPR>(store.State.Prs.Find(id));

    // Search and decoding
    [Fact]
    public void TestQueryFollowsTheWatchList()
    {
        Assert.Equal("is:open sort:updated-desc user:@me repo:octo-org/widgets user:octo-org -repo:dana/old", DiscussionWatch.Query(owned: true, extra: ["octo-org/widgets", "octo-org/*"], excluded: ["dana/old"]));
        Assert.Null(DiscussionWatch.Query(owned: false, extra: []));
        Assert.True(DiscussionWatch.Query(owned: false, extra: ["octo-org/widgets"], excluded: ["Octo-Org/Widgets"]) is null, "negatives alone would search all of GitHub");
    }

    [Fact]
    public async Task TestDecodesADiscussionWithReplies()
    {
        var transport = new FakeTransport(_ => new HttpReply(200, [], Fixture.Read("refresh-discussions")));
        var snapshots = await new GitHubClient(transport, "t").RefreshDiscussions(["D_kwDOTest01", "gone"]);
        Assert.Single(snapshots);
        var s = snapshots[0];
        Assert.Equal(["octo-org/widgets", "How do I pin a widget version?", "alice", "Q&A", "RESOLVED"], [s.Repo, s.Title, s.AuthorLogin, s.Category, s.StateReason]);
        Assert.Equal([true, false, true, true, true, true], [s.IsDiscussion, s.IsIssue, s.Answered, s.State == PRState.Closed, s.ViewerMayClose, s.HasOlderComments]);
        Assert.Equal("https://github.com/octo-org/widgets/discussions/43", s.Url.Text);  // an organization's own address names no repository
        Assert.Equal("https://github.com/orgs/octo-org/discussions/43#discussioncomment-1", s.Timeline[0].Url?.Text);
        Assert.Equal(["DC_kwDOTest01", "DC_kwDOTest02", "reply:DC_kwDOTest04", "DC_kwDOTest03", "answered:DC_kwDOTest02"], s.Timeline.Select(x => x.Id));
        Assert.Equal(["github-actions", "bob", "alice", "ghost", "alice"], s.Timeline.Select(x => x.Actor));
        Assert.Equal([true, false, false, false, false], s.Timeline.Select(x => x.ActorIsBot));
    }

    [Fact]
    public async Task TestAnsweredIsNilWhereTheCategoryTakesNone()
    {
        hub.Items["D_1"] = new();
        hub.Items["D_2"] = new(Answerable: false);
        await Poll(0);
        Assert.Equal(false, Item("D_1").Answered);
        Assert.Null(Item("D_2").Answered);
        Assert.Equal("Q&A", Item("D_1").Category);
    }

    // Events
    [Fact]
    public async Task TestFirstSyncIsSilentThenANewOneNotifies()
    {
        hub.Items["D_0"] = new FakeDiscussions.Discussion(Body: "@dana look", Created: At(-600), Updated: At(-60), Comments: [new FakeDiscussions.Said(Id: "C_0", At: At(-60), Body: "@dana?")]);
        var first = await Poll(0);
        Assert.True(first.Events.Count == 0);
        Assert.Equal([1, 1], [first.Stats.Discussions, first.Stats.DiscussionsRefreshed]);
        Assert.Equal([Role.Mentioned], Item("D_0").Roles);
        Assert.True(Attention.NeedReasonOf(Item("D_0"), counting: (ValueSet<NeedReason>)[NeedReason.Mentioned]) is null, "read");
        Assert.True(Item("D_0").Watched);
        Assert.Equal(ValueMap.Of(("dana/*", T0)), store.State.DiscussionsSince?.Find(account.Id));
        hub.Items["D_1"] = new FakeDiscussions.Discussion(Created: At(100), Updated: At(100));
        hub.Items["D_2"] = new FakeDiscussions.Discussion(Number: 2, Author: "helper", Bot: true, Created: At(110), Updated: At(110));
        hub.Items["D_3"] = new FakeDiscussions.Discussion(Number: 3, Author: "dana", Created: At(120), Updated: At(120));  // mine
        hub.Items["D_4"] = new FakeDiscussions.Discussion(Number: 4, Body: "@dana old", Created: At(-86_400 * 90), Updated: At(130));  // open before, seen only now
        var next = await Poll(180);
        Assert.Equal(["opened:D_1", "opened:D_2"], next.Events.Where(x => !x.IsOwn).Select(x => x.Id).ToValueSet());
        Assert.Equal(EventKind.DiscussionOpened, next.Events.FirstOrDefault(x => x.Id == "opened:D_1")?.Kind);
        Assert.Equal(true, next.Events.FirstOrDefault(x => x.Id == "opened:D_2")?.Bot);
        Assert.Equal([Role.Author], Item("D_3").Roles);
        Assert.Equal([Role.Mentioned], Item("D_4").Roles);  // named in it, without an alert
        var sent = hub.Transport.Requests.Count;
        var quiet = await Poll(360);
        Assert.True(quiet.Events.Count == 0);
        Assert.False(hub.Operations(@from: sent).Contains("RefreshDiscussions"), "nothing changed");
    }

    [Fact]
    public async Task TestCommentReplyMentionAndMyOwn()
    {
        await Started();
        hub.Items["D_1"] = hub.Items["D_1"] with { Updated = At(300) };
        hub.Items["D_1"] = hub.Items["D_1"] with { Comments = [new FakeDiscussions.Said(Id: "C_1", Author: "bob", At: At(200), Replies: [new FakeDiscussions.Said(Id: "R_1", At: At(250)), new FakeDiscussions.Said(Id: "R_2", At: At(260), Body: "ping @dana")]), new FakeDiscussions.Said(Id: "C_2", Author: "dana", At: At(300))] };
        var result = await Poll(360);
        Assert.Equal(["C_1", "reply:R_1", "reply:R_2", "C_2"], result.Events.Select(x => x.Id));
        Assert.Equal([EventKind.Comment, EventKind.Comment, EventKind.Mentioned, EventKind.Comment], result.Events.Select(x => x.Kind));
        Assert.Equal([false, false, false, true], result.Events.Select(x => x.IsOwn));
        Assert.Equal("alice replied", PopupText.Context(result.Events[1], pr: Item()));
        Assert.Equal([Role.Commenter, Role.Mentioned], Item().Roles);
        // My comment fell out of the last 20: I still take part. Old nodes are not told again.
        hub.Items["D_1"] = hub.Items["D_1"] with { Updated = At(500) };
        hub.Items["D_1"] = hub.Items["D_1"] with { Comments = [new FakeDiscussions.Said(Id: "C_1", Author: "bob", At: At(200)), new FakeDiscussions.Said(Id: "C_3", At: At(500))] };
        var later = await Poll(540);
        Assert.Equal(["C_3"], later.Events.Select(x => x.Id));
        Assert.Equal(NeedReason.NewComments, Notify.Reason(later.Events[0], pr: Item(), updates: UpdateRules.Everything));
        Assert.Equal([Role.Commenter, Role.Mentioned], Item().Roles);
    }

    [Fact]
    public async Task TestAnswerMarked()
    {
        await Started();
        // Even if marking one did not move the date.
        hub.Items["D_1"] = hub.Items["D_1"] with { Answer = ("C_1", "alice", At(200)) };
        var marked = await Poll(360);
        Assert.Equal(["answered:C_1"], marked.Events.Select(x => x.Id));
        Assert.Equal([EventKind.Answered], marked.Events.Select(x => x.Kind));
        Assert.Equal(["alice"], marked.Events.Select(x => x.Actor));
        Assert.Equal("https://github.com/x#C_1", marked.Events[0].Url?.Text);
        Assert.Equal(true, Item().Answered);
        hub.Items["D_1"] = hub.Items["D_1"] with { Answer = ("C_2", "dana", At(400)) };
        hub.Items["D_1"] = hub.Items["D_1"] with { Updated = At(400) };
        var mine = await Poll(540);
        Assert.Equal(["answered:C_2"], mine.Events.Select(x => x.Id));
        Assert.Equal([true], mine.Events.Select(x => x.IsOwn));
    }

    // GitHub names no closer: an alert only when it can't have been me.
    [Fact]
    public async Task TestClosedAndReopened()
    {
        await Started();
        hub.Items["D_1"] = hub.Items["D_1"] with { ClosedAt = At(300) };
        hub.Items["D_1"] = hub.Items["D_1"] with { Reason = "RESOLVED" };
        hub.Items["D_1"] = hub.Items["D_1"] with { Updated = At(300) };
        var closed = await Poll(360);
        Assert.Equal([$"closed:{Iso(At(300))}"], closed.Events.Select(x => x.Id));
        Assert.Equal(["someone"], closed.Events.Select(x => x.Actor));
        Assert.Equal([false], closed.Events.Select(x => x.IsOwn));
        Assert.Equal("someone closed it as resolved", PopupText.Sentence(closed.Events[0], reason: NeedReason.Update, pr: Item(), now: clock.Now));
        Assert.Equal(PRState.Closed, Item().State);
        var again = await Poll(400);
        Assert.True(again.Events.Count == 0);
        hub.Items["D_1"] = hub.Items["D_1"] with { ClosedAt = null };
        hub.Items["D_1"] = hub.Items["D_1"] with { MayClose = true };
        hub.Items["D_1"] = hub.Items["D_1"] with { Updated = At(500) };
        var reopened = await Poll(540);
        Assert.Equal([EventKind.Reopened], reopened.Events.Select(x => x.Kind));
        Assert.Equal([true], reopened.Events.Select(x => x.IsOwn));  // I may do that, so it may have been me
        Assert.Equal(PRState.Open, Item().State);
        store.Update(x => { if (x.Prs.TryGetValue("D_1", out var item)) x.Prs = x.Prs.SetItem("D_1", item with { ClosedAt = null }); });
        hub.Items["D_1"] = hub.Items["D_1"] with { ClosedAt = this.At(600) };
        await Poll(660);
        await Poll(660 + 86_400 * 60);
        Assert.True(store.State.Prs.Find("D_1") is null, "past retention");
    }

    [Fact]
    public async Task TestMyOwnDiscussionClosedStaysQuiet()
    {
        await Poll(0);
        hub.Items["D_1"] = new FakeDiscussions.Discussion(Author: "dana", Created: At(100), Updated: At(100));
        await Poll(180);
        hub.Items["D_1"] = hub.Items["D_1"] with { ClosedAt = At(300) };
        var closed = await Poll(360);
        Assert.Equal([true], closed.Events.Select(x => x.IsOwn));
    }

    // The documented limit: a reply under a comment that is not among the last 20 gives no event, but the item is updated.
    [Fact]
    public async Task TestReplyUnderAnOldCommentIsMissed()
    {
        await Started();
        hub.Items["D_1"] = hub.Items["D_1"] with { Older = 5 };
        hub.Items["D_1"] = hub.Items["D_1"] with { Updated = At(300) };
        var result = await Poll(360);
        Assert.True(result.Events.Count == 0);
        Assert.Equal(At(300), Item().UpdatedAt);
    }

    [Fact]
    public async Task TestALongDiscussionStartsWithADayOfHistory()
    {
        ValueList<FakeDiscussions.Said> comments = [];
        foreach (var i in Enumerable.Range(0, 20))
        {
            var daysAgo = (double)20 - i;
            var reply = new FakeDiscussions.Said(Id: $"R_{i}", At: At(-3600 - (double)i));
            comments = comments.Add(new FakeDiscussions.Said(Id: $"C_{i}", Author: i == 0 ? "dana" : "bob", At: At(-86_400 * daysAgo - 100), Replies: [reply]));
        }
        hub.Items["D_1"] = new FakeDiscussions.Discussion(Comments: comments);
        await Poll(0);
        Assert.Equal(20, Item().Events.Count);  // the replies only
        Assert.Equal([Role.Commenter], Item().Roles);
    }

    // The switch and the watch list
    // Off (the default): the requests of a poll are the ones from before, on every poll.
    [Fact]
    public async Task TestOffSendsNothingMore()
    {
        settings = settings with { TrackDiscussions = false };
        hub.Items["D_1"] = new FakeDiscussions.Discussion();
        hub.Github.Prs["PR_1"] = new FakeGitHub.PR(UpdatedAt: T0, Node: PrNode("PR_1", number: 1, updatedAt: T0));
        hub.Github.Prs["I_1"] = new FakeGitHub.PR(UpdatedAt: T0, Node: IssueNode("I_1", number: 1, author: "alice", updatedAt: T0, repo: "dana/app", createdAt: At(-600)), Issue: true);
        hub.Github.Prs["I_2"] = new FakeGitHub.PR(UpdatedAt: T0, Node: IssueNode("I_2", number: 2, author: "alice", updatedAt: T0), Issue: true);
        hub.Github.Involved = ["PR_1"]; hub.Github.Issues = ["I_2"]; hub.Github.Watched = ["I_1"];
        hub.IssueComments["I_1"] = ("alice", false, [], 0);
        var searches = Enumerable.Repeat("Discover", 5).ToArray();
        await Poll(0);
        Assert.Equal([.. searches, "Refresh", "LastWords"], hub.Operations());
        Assert.Equal(["I_1"], Json.Texts(FakeTransport.Operation(hub.Transport.Requests.Last()).Variables["ids"]));  // mine only
        var sent = hub.Transport.Requests.Count;
        // PR_1 has been refreshed for `autoMerge` by now; an unchanged poll is the searches alone.
        await Poll(180);
        Assert.DoesNotContain(hub.Operations(@from: sent), x => !new string[] { "Discover", "Refresh" }.Contains(x));
        // Someone else's issue changed: no last word asked.
        hub.Github.Prs["I_2"] = hub.Github.Prs["I_2"] with { UpdatedAt = At(200) };
        hub.Github.Prs["I_2"] = hub.Github.Prs["I_2"] with { Node = IssueNode("I_2", number: 2, author: "alice", updatedAt: At(200)) };
        sent = hub.Transport.Requests.Count;
        await Poll(360);
        Assert.DoesNotContain(hub.Operations(@from: sent), x => !new string[] { "Discover", "Refresh" }.Contains(x));
        Assert.Null(store.State.BaselinedDiscussionAccounts);
    }

    [Fact]
    public async Task TestTurningItOffForgetsThem()
    {
        await Started();
        settings = settings with { TrackDiscussions = false };
        var sent = hub.Transport.Requests.Count;
        await Poll(360);
        Assert.DoesNotContain(hub.Operations(@from: sent), x => x.Contains("Discussion") || x == "Stamps");
        Assert.Null(store.State.Prs.Find("D_1"));
        Assert.Equal([], store.State.BaselinedDiscussionAccounts);
        Assert.Null(store.State.DiscussionsSince?.Find(account.Id));
        Assert.Null(store.State.DiscussionsPolledAt?.Find(account.Id));
        hub.Items["D_2"] = new FakeDiscussions.Discussion(Created: At(400), Updated: At(400));  // opened while off
        settings = settings with { TrackDiscussions = true };
        var on = await Poll(540);
        Assert.True(on.Events.Count == 0);
        Assert.NotNull(store.State.Prs.Find("D_2"));
    }

    // The main part's stamps know no discussions: one would come back as deleted.
    [Fact]
    public async Task TestTrackedDiscussionsStayOutOfTheMainStamps()
    {
        settings = settings with { TrackIssues = false };  // works without Track Issues
        await Started();
        hub.Found = [];  // past the search's 500
        var sent = hub.Transport.Requests.Count;
        await Poll(360);
        Assert.Equal(["DiscussionStamps"], hub.Operations(@from: sent).Where(x => x.Contains("tamps")));
        Assert.NotNull(store.State.Prs.Find("D_1"));
        hub.Items.Remove("D_1");  // deleted
        await Poll(540);
        Assert.Null(store.State.Prs.Find("D_1"));
    }

    [Fact]
    public async Task TestLeavingTheWatchListDropsWhatIHaveNoPartIn()
    {
        settings = settings with { WatchedIssueRepos = ["octo-org/*"] };
        hub.Items["D_1"] = new FakeDiscussions.Discussion(Repo: "octo-org/widgets");
        hub.Items["D_2"] = new FakeDiscussions.Discussion(Number: 2, Repo: "octo-org/widgets", Comments: [new FakeDiscussions.Said(Id: "C_1", Author: "dana", At: At(-86_400 * 3))]);
        hub.Items["D_3"] = new FakeDiscussions.Discussion(Number: 3, Repo: "octo-org/tools");
        await Poll(0);
        Assert.Equal(3, store.State.Prs.Count);
        settings = settings with { ExcludedIssueRepos = ["octo-org/widgets"] };
        hub.Found = ["D_3"];
        await Poll(180);
        Assert.Equal(["D_2", "D_3"], store.State.Prs.Keys.ToValueSet());
        Assert.False(Item("D_2").Watched);
        settings = settings with { WatchedIssueRepos = [] };
        hub.Found = [];
        await Poll(360);
        Assert.Equal(["D_2"], store.State.Prs.Keys.ToValueSet());
        // Back on the list: silent, also for one opened meanwhile and long before this poll.
        settings = settings with { WatchedIssueRepos = ["octo-org/*"] };
        settings = settings with { ExcludedIssueRepos = [] };
        hub.Items["D_4"] = new FakeDiscussions.Discussion(Number: 4, Repo: "octo-org/tools", Created: At(400), Updated: At(400));
        hub.Found = null;
        var back = await Poll(540);
        Assert.True(back.Events.Count == 0);
        Assert.Equal(4, store.State.Prs.Count);
    }

    [Fact]
    public async Task TestStopTrackingAndComingBack()
    {
        await Started();
        store.Update(x => { x.Prs = x.Prs.Remove("D_1"); x.IgnoredIDs = ["D_1"]; });
        var sent = hub.Transport.Requests.Count;
        await Poll(1200);
        Assert.Null(store.State.Prs.Find("D_1"));
        Assert.False(hub.Operations(@from: sent).Contains("RefreshDiscussions"));
        store.Update(x => { x.IgnoredIDs = []; });
        var back = await Poll(1800);
        Assert.NotNull(store.State.Prs.Find("D_1"));
        Assert.True(back.Events.Count == 0, "not new again");
    }

    [Fact]
    public async Task TestMutedRepositoryAndTheHundredAPollLimit()
    {
        store.Update(x => { x.MutedRepos = ["dana/app"]; });
        foreach (var i in Enumerable.Range(1, 150 - 1 + 1))
        {
            hub.Items[$"D_{i}"] = new FakeDiscussions.Discussion(Number: i, Updated: At(-(double)i));
        }
        await Poll(0);
        Assert.Equal(100, store.State.Prs.Count);
        Assert.True(store.State.Prs.Find("D_1") is not null, "last updated first");
        Assert.Null(store.State.Prs.Find("D_150"));
        Assert.True(Item("D_1").Muted && Item("D_1").MutedByRepo);
        var rest = await Poll(180);
        Assert.True(rest.Events.Count == 0);
        Assert.Equal(150, store.State.Prs.Count);
        Assert.Equal(4, hub.Operations().Count(x => x == "DiscoverDiscussions"));  // two pages a poll
    }

    [Fact]
    public async Task TestLowRateLimitReadsNoDiscussions()
    {
        hub.Github.Remaining = 200;
        hub.Items["D_1"] = new FakeDiscussions.Discussion();
        var result = await Poll(0);
        Assert.Equal(StatusCase.RateLimited, result.Status.Case);
        Assert.DoesNotContain(hub.Operations(), x => x.Contains("Discussion"));
        // Used up by the search: found, not read.
        hub.Github.Remaining = 4000; hub.Remaining = 200;
        var stopped = await Poll(180);
        Assert.Equal(AccountStatus.Ok, stopped.Status);
        Assert.False(hub.Operations().Contains("RefreshDiscussions"));
        Assert.Null(store.State.BaselinedDiscussionAccounts);
    }

    [Fact]
    public async Task TestIgnoredBotsMentionGivesNoPart()
    {
        settings = settings with { IgnoreBots = true };
        hub.Items["D_1"] = new FakeDiscussions.Discussion(Author: "helper", Bot: true, Body: "@dana welcome");
        await Poll(0);
        Assert.Equal([], Item().Roles);
    }

    // Failures
    private void SeedPullRequest(DateTimeOffset updated, string timeline = "")
    {
        hub.Github.Prs["PR_1"] = new FakeGitHub.PR(UpdatedAt: updated, Node: PrNode("PR_1", number: 1, updatedAt: updated, timeline: timeline));
        hub.Github.Involved = ["PR_1"];
    }

    // The pull request's comment is told once, its polling goes on, and the discussion opened meanwhile is still new later.
    [Fact]
    public async Task TestAFailedDiscussionPartLosesNothing()
    {
        SeedPullRequest(updated: T0);
        await Poll(0);
        SeedPullRequest(updated: At(100), timeline: $$"""{ "__typename": "IssueComment", "id": "IC_1", "createdAt": "{{Iso(At(100))}}", "url": null, "body": "Hi", "author": { "login": "bob" } }""");
        hub.Items["D_1"] = new FakeDiscussions.Discussion(Created: At(100), Updated: At(100));
        hub.Overrides["DiscoverDiscussions"] = FakeTransport.Reply(500, "oops");
        var failed = await Poll(180);
        Assert.Equal(AccountStatus.Ok, failed.Status);
        Assert.Equal(["IC_1"], failed.Events.Select(x => x.Id));
        Assert.Equal(T0, store.State.DiscussionsPolledAt?.Find(account.Id));
        await Poll(360);  // the second failure in a row: the next poll leaves discussions out
        var sent = hub.Transport.Requests.Count;
        hub.Overrides.Clear();
        var timer = await poller.PollAll(accounts: [account], reason: PollReason.Timer);
        Assert.Equal(AccountStatus.Ok, timer.Results.Find(account.Id)?.Status);  // the account itself is not backed off
        Assert.False(hub.Operations(@from: sent).Contains("DiscoverDiscussions"));
        sent = hub.Transport.Requests.Count;
        var back = await Poll(360 + 1800);
        Assert.Equal(["opened:D_1"], back.Events.Select(x => x.Id));
    }

    [Fact]
    public async Task TestAFailedBatchKeepsTheOthersAndIsReadLater()
    {
        await Poll(0);
        foreach (var i in Enumerable.Range(10, 50 - 10))
        {
            hub.Items[$"D_{i}"] = new FakeDiscussions.Discussion(Number: i, Created: At(600), Updated: At(1100 - (double)i));
        }
        hub.FailIDs.Add("D_10");
        var partial = await Poll(1200);
        Assert.Equal(AccountStatus.Ok, partial.Status);
        Assert.Equal(20, partial.Events.Count);
        hub.FailIDs.Clear();
        var sent = hub.Transport.Requests.Count;
        var rest = await Poll(2400);
        Assert.Equal(20, rest.Events.Count);  // still new
        Assert.False(rest.Events.Select(x => x.Id).ToValueSet().Overlaps(partial.Events.Select(x => x.Id)));
        Assert.Equal(1, hub.Operations(@from: sent).Count(x => x == "RefreshDiscussions"));
    }

    [Fact]
    public async Task TestMissingPermissionShowsAndIsNoFirstSync()
    {
        hub.Overrides["DiscoverDiscussions"] = FakeDiscussions.Refused;
        foreach (var i in Enumerable.Range(0, 4))
        {
            var result = await Poll((double)i * 180);
            Assert.Equal(AccountStatus.MissingPermission("Discussions"), result.Status);  // it shows on every poll
        }
        // The same with an empty answer beside the refusal.
        var empty = "\"search\": { \"discussionCount\": 1, \"pageInfo\": { \"hasNextPage\": false, \"endCursor\": null }, \"nodes\": [null] }";
        var error = """{ "type": "FORBIDDEN", "path": ["search", "nodes", 0], "message": "Resource not accessible by integration" }""";
        hub.Overrides["DiscoverDiscussions"] = FakeTransport.Reply(200, $"{{ \"data\": {{ {empty} }}, \"errors\": [{error}] }}");
        var partial = await Poll(700);
        Assert.Equal(AccountStatus.MissingPermission("Discussions"), partial.Status);
        Assert.Null(store.State.BaselinedDiscussionAccounts);
        hub.Overrides.Clear();
        hub.Items["D_1"] = new FakeDiscussions.Discussion(Created: At(500), Updated: At(500));
        var allowed = await Poll(720);
        Assert.Equal(AccountStatus.Ok, allowed.Status);
        Assert.True(allowed.Events.Count == 0);
    }

    // Stamps refused (null nodes with an error) are not deletions.
    [Fact]
    public async Task TestRefusedStampsKeepTheDiscussion()
    {
        await Started();
        hub.Found = [];
        hub.Overrides["DiscussionStamps"] = FakeTransport.Reply(200, """{ "data": { "nodes": [null] }, "errors": [{ "type": "FORBIDDEN", "path": ["nodes", 0], "message": "Resource not accessible by integration" }] }""");
        var result = await Poll(360);
        Assert.Equal(AccountStatus.MissingPermission("Discussions"), result.Status);
        Assert.NotNull(store.State.Prs.Find("D_1"));
    }

    // Two accounts
    [Fact]
    public async Task TestTwoAccountsTellItOnce()
    {
        var erin = new Account(login: "erin");
        var other = new FakeDiscussions(new FakeGitHub());
        other.Github.Login = "erin";
        settings = settings with { WatchedIssueRepos = ["octo-org/*"] };
        var erinPoller = MakePoller(other);
        await Poll(0);
        hub.Items["D_1"] = new FakeDiscussions.Discussion(Repo: "octo-org/widgets", Created: At(100), Updated: At(100));
        var first = await Poll(180);
        Assert.Equal(["opened:D_1"], first.Events.Select(x => x.Id));
        // erin's first sync refreshes the one dana tracks: it stays unread, and what is new on it is told.
        hub.Items["D_1"] = hub.Items["D_1"] with { Comments = [new FakeDiscussions.Said(Id: "C_1", At: At(200))] };
        hub.Items["D_1"] = hub.Items["D_1"] with { Updated = At(200) };
        foreach (var (id, discussion) in hub.Items) other.Items[id] = discussion;
        other.Items["D_2"] = new FakeDiscussions.Discussion(Number: 2, Repo: "erin/app", Created: At(150), Updated: At(150));
        clock.Now = At(240);
        var result = await erinPoller.Poll(account: erin);
        Assert.Equal(["C_1"], result?.Events.Select(x => x.Id));
        Assert.Equal(erin.Id, Item().AccountID);
        Assert.True(Attention.Unread(Item()) > 0);
        Assert.True(Item("D_2").Watched);
        var again = await Poll(360);
        Assert.True(again.Events.Count == 0);
        Assert.Equal(2, store.State.Prs.Count);  // each account cleans up its own only
    }

    [Fact]
    public async Task TestOpenedByMyOtherAccountIsNotNew()
    {
        var erin = new Account(login: "erin", enabled: false);
        _ = await poller.PollAll(accounts: [account, erin], reason: PollReason.Timer);
        hub.Items["D_1"] = new FakeDiscussions.Discussion(Author: "Erin", Created: At(100), Updated: At(100));
        clock.Now = At(180);
        var report = await poller.PollAll(accounts: [account, erin], reason: PollReason.Timer);
        Assert.True(report.Events.Count == 0);
        Assert.Equal(false, Item().LastWord?.Waits);
    }
}
