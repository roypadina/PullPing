using static PullPing.TestSupport;

namespace PullPing.Tests;

// A pop-up's words: cleaned markdown, the mention first, who/where, a sentence per type.
public sealed class PopupTextTests
{
    private readonly string bot = """
        **Claude finished @dana's task in 18s** —— [View job](https://github.com/octo-org/widgets/actions/runs/1)

        ---
        ### Summary
        Added `RateLimiter` and a migration for `limits`.

        @dana the migration touches live data — needs your OK before merge.
        """;
    [Fact]
    public void TestCleanMarkdown()
    {
        Assert.Equal("""
            Claude finished @dana's task in 18s
            Summary
            Added RateLimiter and a migration for limits.
            @dana the migration touches live data — needs your OK before merge.
            """, PopupText.Clean(bot));
        Assert.Equal("See #12 and  hi", PopupText.Clean("See [#12](https://x/12) and ![shot](https://x/a.png)<!-- meta --> <details>hi</details>"));
        Assert.Equal("quoted\nlet a = 1", PopupText.Clean("> quoted\n***\n```swift\nlet a = 1\n```"));
        Assert.Equal("Use Array<String> when x < 5 and y > 3", PopupText.Clean("Use `Array<String>` when x < 5 and y > 3"));  // not HTML
    }

    // A mention: the paragraph naming me comes first (not a bot's "finished @me's task" opener); ≤ 400 characters.
    [Fact]
    public void TestExcerpt()
    {
        Assert.Equal("@dana the migration touches live data — needs your OK before merge. Claude finished @dana's task in 18s Summary Added RateLimiter and a migration for limits.", PopupText.Excerpt(bot, me: "dana"));
        Assert.Equal("first second", PopupText.Excerpt("first\n\nsecond"));
        Assert.Null(PopupText.Excerpt("---\n<!-- x -->"));
        var longExcerpt = PopupText.Excerpt(string.Concat(Enumerable.Repeat("word ", 200)))!;
        Assert.Equal(400, Text.Count(longExcerpt));
        Assert.EndsWith("…", longExcerpt);
    }

    // EventEngine keeps the cleaned body (`excerpt`) and a review comment's file (`path`); `summary` is unchanged.
    [Fact]
    public void TestEngineFillsExcerptAndPath()
    {
        var old = EventEngine.Diff(old: null, snapshot: Snap(), me: Me, accountID: Guid.NewGuid(), inRequestedSearch: false, inReviewedSearch: false, now: T0).Pr;
        var review = Node("R1", type: "PullRequestReview", by: "sam", at: T0.Plus(60), review: "COMMENTED");
        review = review with { CommentPath = "api/limits.go" }; review = review with { CommentBody = "@dana is **this** the limit we agreed?" }; review = review with { CommentCount = 3 };
        var comment = Node("C1", by: "claude", at: T0.Plus(70), body: bot);
        var events = EventEngine.Diff(old: old, snapshot: Snap(timeline: [review, comment]), me: Me, accountID: Guid.NewGuid(), inRequestedSearch: false, inReviewedSearch: false, now: T0.Plus(80)).Events;
        var mention = events.FirstOrDefault(x => x.Id == "mention:R1");
        Assert.Equal("api/limits.go", mention?.Path);
        Assert.Equal("@dana is this the limit we agreed? (+2 more)", mention?.Excerpt);
        Assert.Equal("api/limits.go: @dana is **this** the limit we agreed? (+2 more)", mention?.Summary);  // summary as before
        Assert.Equal(true, events.FirstOrDefault(x => x.Id == "C1")?.Excerpt?.StartsWith("@dana the migration"));
    }

    private PREvent MakeEvent(EventKind kind, string id = "E", string actor = "sam", string summary = "", string? path = null)
    {
        var e = new PREvent(Id: id, PrID: "P", Kind: kind, Actor: actor, At: T0, Summary: summary, Url: null, IsOwn: false);
        e = e with { Path = path };
        return e;
    }

    [Fact]
    public void TestContext()
    {
        var pull = new TrackedPR(Id: "P", AccountID: Guid.NewGuid(), FirstTrackedAt: T0);
        var issue = pull;
        issue = issue with { IsIssue = true };
        Assert.Equal("claude mentioned you in a comment", PopupText.Context(MakeEvent(EventKind.Mentioned, "C1", actor: "claude"), pr: pull));
        Assert.Equal("sam mentioned you in a review on api/limits.go", PopupText.Context(MakeEvent(EventKind.Mentioned, "mention:R1", path: "api/limits.go"), pr: pull));
        Assert.Equal("sam mentioned you in the PR description", PopupText.Context(MakeEvent(EventKind.Mentioned, "body:P"), pr: pull));
        Assert.Equal("sam requested changes in a review", PopupText.Context(MakeEvent(EventKind.ReviewChangesRequested), pr: pull));
        Assert.Equal("sam commented", PopupText.Context(MakeEvent(EventKind.Comment), pr: issue));
        Assert.Null(PopupText.Context(MakeEvent(EventKind.CiFailed, actor: "CI"), pr: pull));
        Assert.Null(PopupText.Context(MakeEvent(EventKind.ReviewRequested), pr: pull));
    }

    [Fact]
    public void TestSentences()
    {
        var pr = new TrackedPR(Id: "P", AccountID: Guid.NewGuid(), FirstTrackedAt: T0);
        pr = pr with { AuthorLogin = "riley" };
        pr = pr with { Checks = new[] { "build", "lint", "e2e", "docs", "typecheck" }.Select(x => new CheckSummary(Name: x, State: CIState.Failure, Url: null)).ToValueList() };
        var now = T0.Plus(2 * 86_400);
        string? Say(PREvent e, NeedReason? reason) => PopupText.Sentence(e, reason: reason, pr: pr, now: now);
        Assert.Equal("5 checks failed: build · lint · e2e · +2", Say(MakeEvent(EventKind.CiFailed, actor: "CI"), NeedReason.CiFailed));
        Assert.Equal("riley asked you to review", Say(MakeEvent(EventKind.ReviewRequested, actor: "riley"), NeedReason.ToReview));
        Assert.Equal("riley asked team core to review", Say(MakeEvent(EventKind.ReviewRequested, actor: "riley", summary: "via team core"), NeedReason.TeamToReview));
        Assert.Equal("riley asked your team to review", Say(MakeEvent(EventKind.ReviewRequested, actor: "riley", summary: PREvent.UnknownTeam), NeedReason.TeamToReview));
        Assert.Equal("Conflicts with the base branch", Say(MakeEvent(EventKind.Conflicts, actor: "CI"), NeedReason.Conflicts));
        Assert.True(Say(MakeEvent(EventKind.Mentioned), NeedReason.Mentioned) is null, "someone's words: the excerpt");
        pr = pr with { MyReview = new MyReview(State: "APPROVED", CommitOID: "a", SubmittedAt: T0) };
        Assert.Equal("riley pushed 9f2c1ab after your review (you reviewed 2 d ago)", Say(MakeEvent(EventKind.NewCommits, actor: "riley", summary: "pushed 9f2c1ab"), NeedReason.ReReview));
        pr = pr with { Checks = [new CheckSummary(Name: "build", State: CIState.Success, Url: null), new CheckSummary(Name: "test", State: CIState.Success, Url: null)] };
        pr = pr with { Reviewers = [new ReviewSummary(Login: "jordan", State: "APPROVED", SubmittedAt: T0, Requested: false)] };
        Assert.Equal("Approved by jordan · 2 of 2 checks passed", Say(MakeEvent(EventKind.ReadyToMerge, actor: "CI"), NeedReason.ReadyToMerge));
        Assert.True(Say(MakeEvent(EventKind.ReviewApproved), null) is null, "an approval that doesn't make it ready keeps its words");
        Assert.Equal("2 h", PopupText.Age(T0, now: T0.Plus(7200)));
        Assert.Equal("riley merged it", Say(MakeEvent(EventKind.Merged, actor: "riley"), null));
        Assert.Equal("riley closed it without merging", Say(MakeEvent(EventKind.Closed, actor: "riley"), null));
        pr = pr with { IsIssue = true };
        Assert.Equal("riley closed it as not planned", Say(MakeEvent(EventKind.Closed, actor: "riley", summary: "as not planned"), null));
    }

    // Every reason has a next step; a merge or close shown without one says "Nothing to do"; a closed item says it is closed.
    [Fact]
    public void TestNextStep()
    {
        var pr = new TrackedPR(Id: "P", AccountID: Guid.NewGuid(), FirstTrackedAt: T0);
        foreach (var reason in RawValue.All<NeedReason>())
        {
            Assert.False(string.IsNullOrEmpty(PopupText.Next(MakeEvent(EventKind.Comment), reason: reason, pr: pr)), $"{reason} has a next step");
        }
        Assert.Equal("Update the branch and resolve the conflicts", PopupText.Next(MakeEvent(EventKind.Conflicts, actor: "CI"), reason: NeedReason.Conflicts, pr: pr));
        Assert.Equal("Review it", PopupText.Next(MakeEvent(EventKind.ReviewRequested), reason: NeedReason.ToReview, pr: pr));
        Assert.True(PopupText.Next(MakeEvent(EventKind.NewCommits), reason: null, pr: pr) is null, "a reasonless update: its Run button is the step");
        pr = pr with { State = PRState.Merged };
        Assert.Equal("Nothing to do", PopupText.Next(MakeEvent(EventKind.Merged), reason: null, pr: pr));
        Assert.Equal("Read and reply (already merged)", PopupText.Next(MakeEvent(EventKind.Comment), reason: NeedReason.NewComments, pr: pr));
        pr = pr with { State = PRState.Closed };
        Assert.Equal("Nothing to do; reopen it if the change is still needed", PopupText.Next(MakeEvent(EventKind.Closed), reason: null, pr: pr));
        Assert.Equal("Closed without merging", PopupText.KindTitle(MakeEvent(EventKind.Closed), pr: pr));
        Assert.Equal("Merged", PopupText.KindTitle(MakeEvent(EventKind.Merged), pr: pr));
        pr = pr with { IsIssue = true };
        Assert.Equal("Nothing to do", PopupText.Next(MakeEvent(EventKind.Closed), reason: null, pr: pr));
        Assert.Equal("Closed", PopupText.KindTitle(MakeEvent(EventKind.Closed), pr: pr));
    }

    // My own open question in a category that takes answers can be settled by marking one.
    [Fact]
    public void TestNextStepForMyQuestion()
    {
        var pr = new TrackedPR(Id: "D", AccountID: Guid.NewGuid(), FirstTrackedAt: T0);
        pr = pr with { IsDiscussion = true };
        pr = pr with { Roles = [Role.Author] };
        pr = pr with { Answered = false };
        Assert.Equal("Reply or mark an answer", PopupText.Next(MakeEvent(EventKind.Comment), reason: NeedReason.NewComments, pr: pr));
        pr = pr with { Answered = null };  // the category takes no answers
        Assert.Equal("Read and reply", PopupText.Next(MakeEvent(EventKind.Comment), reason: NeedReason.NewComments, pr: pr));
        pr = pr with { Answered = false };
        pr = pr with { Roles = [Role.Commenter] };
        Assert.Equal("Read and reply", PopupText.Next(MakeEvent(EventKind.Comment), reason: NeedReason.NewComments, pr: pr));
    }
}
