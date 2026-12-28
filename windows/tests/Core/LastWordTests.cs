using static PullPing.FakeTransport;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class LastWordTests
{
    private readonly Account account = new("dana");
    private readonly FakeDiscussions hub = new();
    private readonly Clock clock = new();
    private readonly StateStore store = new(null);

    private static DateTimeOffset At(double seconds) => T0.Plus(seconds);

    private async Task<AccountResult> Poll(double seconds, bool discussions = false, bool bots = false)
    {
        clock.Now = At(seconds);
        var poller = new Poller(hub.Transport, _ => "t", store, () => new AppSettings
        { TrackDiscussions = discussions, CountBotIssues = bots }, clock: clock);
        return Assert.IsType<AccountResult>(await poller.Poll(account));
    }

    private void Issue(string id = "I_1", string repo = "Dana/app", string author = "alice", bool bot = false, DateTimeOffset? updated = null,
        Said[]? comments = null, int older = 0, string state = "OPEN")
    {
        var at = updated ?? T0;
        hub.GitHub.Prs[id] = new(at, IssueNode(id, 1, at, author: author, state: state, repo: repo, createdAt: At(-9000)), state, Issue: true);
        hub.GitHub.Watched = state == "OPEN"
            ? hub.GitHub.Watched.Append(id).Distinct().Order(StringComparer.Ordinal).ToList()
            : hub.GitHub.Watched.Where(x => x != id).ToList();
        hub.IssueComments[id] = (author, bot, comments ?? [], older);
    }

    private TrackedPR Item(string id = "I_1") => store.State.Prs[id];

    private string[][] Asked() => hub.Transport.Requests.Select(Operation).Where(x => x.Name == "LastWords")
        .Select(x => Json.Array(x.Variables["ids"]).Select(Json.Text).ToArray()).ToArray();

    [Fact]
    public async Task TestWaitsForMeUntilIReply()
    {
        Issue(comments: [new("dana", At(-500)), new("bob", At(-400))]);
        await Poll(0);
        store.Update(s => s.Prs = s.Prs.SetItem("I_1", s.Prs["I_1"] with { LastWord = null }));
        var result = await Poll(180);
        Assert.Empty(result.Events);
        Assert.Equal(1, result.Stats.LastWords);
        Assert.Equal(new LastWord("bob", At(-400), true, T0), Item().LastWord);
        Assert.Equal(NeedReason.WaitingReply, Attention.NeedReasonOf(Item()));
        await Poll(360);
        Assert.Equal(2, Asked().Length);

        Issue(updated: At(400), comments: [new("bob", At(-400)), new("Dana", At(400))]);
        await Poll(540);
        Assert.Equal(false, Item().LastWord?.Waits);
        Assert.Null(Attention.NeedReasonOf(Item()));

        Issue(updated: At(600), comments: [new("bob", At(600))]);
        await Poll(720);
        store.Update(s =>
        {
            var pr = s.Prs["I_1"];
            Attention.MarkRead(ref pr, At(720));
            s.Prs = s.Prs.SetItem(pr.Id, pr);
        });
        Assert.Equal(NeedReason.WaitingReply, Attention.NeedReasonOf(Item()));
    }

    [Fact]
    public async Task TestTheOpeningCountsWithoutComments()
    {
        Issue();
        Issue("I_2", author: "dana");
        await Poll(0);
        Assert.Equal([true, false], new[] { Item().LastWord?.Waits, Item("I_2").LastWord?.Waits });
    }

    [Fact]
    public async Task TestBotsNeverHaveTheLastWord()
    {
        var bots = Enumerable.Range(0, 5).Select(i => new Said("helper", At(-i), Bot: true)).ToArray();
        Issue(comments: [new("bob", At(-900)), .. bots[..^1]]);
        Issue("I_2", comments: bots, older: 3);
        Issue("I_3", author: "helper", bot: true);
        await Poll(0);
        Assert.Equal("bob", Item().LastWord?.Login);
        Assert.Equal([false, false], new[] { Item("I_2").LastWord?.Waits, Item("I_3").LastWord?.Waits });
        await Poll(180);
        Assert.Single(Asked());
    }

    [Fact]
    public async Task TestIssuesOpenedByBotsWaitWithTheSetting()
    {
        var bot = new Said("helper", At(-50), Bot: true);
        Issue(author: "helper", bot: true, comments: [bot]);
        Issue("I_2", author: "helper", bot: true, comments: [bot], older: 3);
        Issue("I_3", author: "helper", bot: true, comments: [new("dana", At(-60)), bot]);
        await Poll(0);
        bool?[] Waits() => [Item().LastWord?.Waits, Item("I_2").LastWord?.Waits, Item("I_3").LastWord?.Waits];
        Assert.Equal([false, false, false], Waits());
        var on = await Poll(180, bots: true);
        Assert.Empty(on.Events);
        Assert.Equal([true, false, false], Waits());
        Assert.Equal(At(-9000), Item().LastWord?.At);
        store.CountBotIssues(false);
        Assert.Equal([false, false, false], Waits());
        Assert.Single(Asked());

        Issue("I_4", author: "helper", bot: true, updated: At(200));
        await Poll(360, bots: true);
        Assert.True(Item("I_4").LastWord?.Waits);
        Issue(author: "helper", bot: true, updated: At(400), comments: [new("Dana", At(400))]);
        await Poll(540, bots: true);
        Assert.Equal(false, Item().LastWord?.Waits);
    }

    [Fact]
    public async Task TestMutedClosedAndSomeoneElsesRepository()
    {
        Issue();
        Issue("I_2", repo: "octo-org/widgets");
        Issue("I_3", repo: "dana-org/app");
        await Poll(0);
        Assert.Equal(["I_1"], Assert.Single(Asked()));
        Assert.Null(Item("I_2").LastWord);
        Assert.Null(Item("I_3").LastWord);
        store.Update(s => s.Prs = s.Prs.SetItem("I_1", s.Prs["I_1"] with { Muted = true }));
        Assert.Null(Attention.NeedReasonOf(Item()));
        store.Update(s => s.Prs = s.Prs.SetItem("I_1", s.Prs["I_1"] with { Muted = false }));
        Assert.Equal(NeedReason.WaitingReply, Attention.NeedReasonOf(Item()));
        Issue(updated: At(100), state: "CLOSED");
        await Poll(180);
        Assert.Null(Attention.NeedReasonOf(Item()));
        Assert.Single(Asked());
    }

    [Fact]
    public async Task TestAtMostAHundredAPollAndAFailureIsTriedAgain()
    {
        for (var i = 1; i <= 120; i++) Issue($"I_{i}", updated: At(-i));
        hub.Override["LastWords"] = Reply(500, "oops");
        var failed = await Poll(0);
        Assert.Equal(AccountStatus.Ok, failed.Status);
        Assert.Null(Item().LastWord);
        hub.Override.Clear();
        await Poll(180);
        await Poll(360);
        await Poll(540);
        Assert.Equal([100, 100, 20], Asked().Select(x => x.Length));
        Assert.All(store.State.Prs.Values, pr => Assert.True(pr.LastWord?.Waits));
    }

    [Fact]
    public async Task TestDiscussions()
    {
        hub.Items["D_1"] = new(Comments:
        [
            new("dana", At(-300), "C_1", Replies: [new("bob", At(-100), "R_1")]),
            new("helper", At(-50), "C_2", Bot: true),
        ]);
        hub.Items["D_2"] = new(Comments: [new("bob", At(-300), "C_3", Replies: [new("dana", At(-100), "R_2")])]);
        hub.Items["D_3"] = new(Comments: [new("helper", At(-300), "C_4", Bot: true, OlderReplies: 2)]);
        hub.Items["D_4"] = new();
        await Poll(0, discussions: true);
        Assert.Equal(new LastWord("bob", At(-100), true, T0), Item("D_1").LastWord);
        Assert.Equal(NeedReason.WaitingReply, Attention.NeedReasonOf(Item("D_1")));
        Assert.Equal([false, false, true], new[] { Item("D_2").LastWord?.Waits, Item("D_3").LastWord?.Waits, Item("D_4").LastWord?.Waits });
        Assert.Empty(Asked());
        hub.Items["D_1"] = hub.Items["D_1"] with { ClosedAt = At(100) };
        await Poll(180, discussions: true);
        Assert.Null(Item("D_1").LastWord);
    }

    [Fact]
    public void TestDiscussionInSomeoneElsesRepository()
    {
        var s = new PRSnapshot("D_1") { IsDiscussion = true, Repo = "octo-org/widgets", AuthorLogin = "alice" };
        Assert.Null(LastWord.Of(s, new HashSet<string> { "dana" }));
        Assert.True(LastWord.Of(s, new HashSet<string> { "octo-org" })?.Waits);
    }

    private sealed record Said(string Author, DateTimeOffset At, string Id = "", bool Bot = false, Said[]? Replies = null, int OlderReplies = 0);
    private sealed record Discussion(Said[]? Comments = null, DateTimeOffset? ClosedAt = null);

    // The shared fake handles pull requests and issues. These are the discussion and last-word queries.
    private sealed class FakeDiscussions
    {
        internal FakeGitHub GitHub { get; } = new();
        internal Dictionary<string, Discussion> Items { get; } = [];
        internal Dictionary<string, (string Author, bool Bot, Said[] Comments, int Older)> IssueComments { get; } = [];
        internal Dictionary<string, HttpReply> Override { get; } = [];
        internal FakeTransport Transport { get; }

        internal FakeDiscussions() => Transport = new(Respond);

        private static string Who(string login, bool bot) => $$"""{ "__typename": "{{(bot ? "Bot" : "User")}}", "login": "{{login}}" }""";

        private static string Comment(Said said, bool reply = false)
        {
            var replies = said.Replies ?? [];
            var inner = reply ? "" : $$""", "replies": { "totalCount": {{replies.Length + said.OlderReplies}}, "nodes": [{{string.Join(",", replies.Select(x => Comment(x, reply: true)))}}] }""";
            return $$"""{ "id": "{{said.Id}}", "url": "https://github.com/x#{{said.Id}}", "createdAt": "{{Iso(said.At)}}", "body": "Any news?", "author": {{Who(said.Author, said.Bot)}}{{inner}} }""";
        }

        private static string DiscussionNode(string id, Discussion discussion)
        {
            var comments = discussion.Comments ?? [];
            var closed = discussion.ClosedAt is null ? "false" : "true";
            var closedAt = discussion.ClosedAt is { } when ? $"\"{Iso(when)}\"" : "null";
            return $$"""
                { "id": "{{id}}", "number": 1, "title": "Discussion 1", "url": "https://github.com/dana/app/discussions/1", "body": "",
                  "createdAt": "{{Iso(At(-86400 * 30))}}", "updatedAt": "{{Iso(T0)}}", "closed": {{closed}}, "closedAt": {{closedAt}}, "stateReason": null,
                  "viewerCanClose": false, "viewerCanReopen": false, "author": {{Who("alice", false)}},
                  "category": { "name": "Q&A", "isAnswerable": true }, "repository": { "nameWithOwner": "dana/app" },
                  "isAnswered": false, "answerChosenAt": null, "answerChosenBy": null, "answer": null,
                  "comments": { "totalCount": {{comments.Length}}, "nodes": [{{string.Join(",", comments.Select(x => Comment(x)))}}] } }
                """;
        }

        private string Stamp(string id) => !Items.TryGetValue(id, out var discussion) ? "null" :
            $$"""{ "id": "{{id}}", "updatedAt": "{{Iso(T0)}}", "closed": {{(discussion.ClosedAt is null ? "false" : "true")}}, "isAnswered": false }""";

        private string LastWords(string id) => !IssueComments.TryGetValue(id, out var issue) ? "null" :
            $$"""
            { "id": "{{id}}", "createdAt": "{{Iso(At(-9000))}}", "author": {{Who(issue.Author, issue.Bot)}},
              "comments": { "totalCount": {{issue.Comments.Length + issue.Older}}, "nodes": [{{string.Join(",", issue.Comments.Select(x => Comment(x, reply: true)))}}] } }
            """;

        private HttpReply Respond(HttpCall call)
        {
            var (name, variables) = Operation(call);
            if (Override.TryGetValue(name, out var reply)) return reply;
            var ids = variables["ids"] is { } nodes ? Json.Array(nodes).Select(Json.Text).ToArray() : [];
            string data;
            switch (name)
            {
                case "DiscoverDiscussions":
                    var open = Items.Where(x => x.Value.ClosedAt is null).Select(x => x.Key).Order(StringComparer.Ordinal).ToArray();
                    var start = int.TryParse(Json.AsText(variables["after"]), out var after) ? after : 0;
                    var more = start + 100 < open.Length ? "true" : "false";
                    data = $$"""
                        "search": { "discussionCount": {{open.Length}}, "pageInfo": { "hasNextPage": {{more}}, "endCursor": "{{start + 100}}" }, "nodes": [{{string.Join(",", open.Skip(start).Take(100).Select(Stamp))}}] }
                        """;
                    break;
                case "DiscussionStamps":
                    data = $"\"nodes\": [{string.Join(",", ids.Select(Stamp))}]";
                    break;
                case "RefreshDiscussions":
                    data = $"\"nodes\": [{string.Join(",", ids.Select(id => Items.TryGetValue(id, out var item) ? DiscussionNode(id, item) : "null"))}]";
                    break;
                case "LastWords":
                    data = $"\"nodes\": [{string.Join(",", ids.Select(LastWords))}]";
                    break;
                default:
                    return GitHub.Reply(call);
            }
            return Reply(200, $$"""{ "data": { {{data}}, "rateLimit": { "cost": 1, "remaining": {{GitHub.Remaining}}, "resetAt": "{{Iso(T0.Plus(3600))}}" } } }""");
        }
    }
}
