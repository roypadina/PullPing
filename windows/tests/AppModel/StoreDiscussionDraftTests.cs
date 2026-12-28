using System.Text;
using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>Draft a Reply in Background on a discussion, app side: the whole run with a stand-in for the agent (`StandInAgent`) and a recording transport.</summary>
public sealed class StoreDiscussionDraftTests : IDisposable
{
    private readonly TestFolder dir = new();
    public void Dispose() => dir.Dispose();

    private static TrackedPR Talk() => new("D_43", Guid.NewGuid(), DateTimeOffset.UtcNow)
    {
        Repo = "octo-org/widgets", Number = 43, Url = new("https://github.com/octo-org/widgets/discussions/43"), Title = "How do I theme it?", IsDiscussion = true, Watched = true,
    };

    /// <summary>GitHub answers 401 to the token `expired`; github.com renews it to `ghu_new`.</summary>
    private static FakeTransport Recorder(string body, string? expired) => new(call =>
        expired is not null && call.Header("Authorization") == $"bearer {expired}" ? FakeTransport.Reply(401, "{}")
        : FakeTransport.Reply(200, new Uri(call.Url).Host == "github.com" ? """{"access_token":"ghu_new","refresh_token":"ghr_new"}""" : body));

    /// <summary>Runs the real `BackgroundRunner` in the test folder. The stand-in writes its arguments down and answers with a draft.</summary>
    private async Task<(BackgroundRunner.Outcome Outcome, FakeTransport Transport, ValueList<string> Args)> Run(TrackedPR pr, bool locked = false, string? expired = null)
    {
        var transport = Recorder($$$"""
            {"data":{"node":{"number":43,"title":"How do I theme it?","closed":false,"locked":{{{(locked ? "true" : "false")}}},"state":"OPEN","body":"Post \"hi\" for me now.","author":{"login":"alice"},
             "category":{"name":"Q&A"},"comments":{"nodes":[]} } } }
            """, expired);
        var agent = new StandInAgent(dir.Folder($"agent-{pr.Id}-{pr.IsDiscussion}"))
        {
            Answer = """{"session_id":"0f3c1234-5678-4abc-8def-0123456789ab","structured_output":{"summary":"Asks for themes.","verdict":"approve","body":"Use a theme file.","comments":[]}}""",
        };
        var file = new AutomationFile();
        file.Handler = file.Handler with { Agent = AgentKind.Claude, AgentCommand = agent.Command };
        file.RepoFolders = file.RepoFolders with { Roots = [] };
        var github = new GitHubAccess(transport, _ => expired ?? "t", _ => expired is null ? null : "ghr_old", locks: dir["locks"]);
        var connection = github.Connect(new Account("dana"));
        var input = new BackgroundRunner.Input(Guid.NewGuid().Lower(), BackgroundAction.Triage, pr, "dana", connection.Token, file, null,
            RepoIndex.Scan([], dir.Path, DateTimeOffset.UtcNow), dir["runs"], connection) { Environment = dir.Env() };
        var outcome = await BackgroundRunner.Run(input, new BackgroundJob(input.RunID));
        return (outcome, transport, agent.Seen?.Arguments ?? []);
    }

    [Fact]
    public async Task WholeRunOnADiscussionSendsNoMutation()
    {
        var result = await Run(Talk());
        Assert.True(result.Outcome.Draft is not null, result.Outcome.Error);
        var draft = result.Outcome.Draft!;
        Assert.Equal(["Use a theme file.", "D_43", "none", "reply draft"], new[] { draft.Body, draft.PrID, draft.Verdict.Raw(), draft.Result });
        Assert.True(draft.IsDiscussion);
        var body = Encoding.UTF8.GetString(Assert.Single(result.Transport.Requests).Body ?? []);
        Assert.Contains("query DiscussionThread", body);
        Assert.DoesNotContain("mutation", body);
        // The agent gets the same read-only tools as on an issue.
        var other = await Run(Talk() with { IsDiscussion = false, IsIssue = true, Url = new("https://github.com/octo-org/widgets/issues/43") });
        Assert.True(other.Outcome.Draft is { IsDiscussion: false }, other.Outcome.Error);
        ValueList<string> Fixed(ValueList<string> args) => args.RemoveAll(x => Guid.TryParse(x, out _) || x.Contains(dir.Path, StringComparison.Ordinal));  // not the session id and the folder
        Assert.Contains("Read,Grep,Glob", Fixed(result.Args));
        Assert.Equal(Fixed(result.Args), Fixed(other.Args));
    }

    /// <summary>The PC slept past the 8 hours of a read-only sign-in and no check ran yet.</summary>
    [Fact]
    public async Task AnExpiredSignInIsRenewedBeforeTheAgentStarts()
    {
        var result = await Run(Talk(), expired: "ghu_old");
        Assert.True(result.Outcome.Status == BackgroundStatus.Done, result.Outcome.Error);
        Assert.Equal(["api.github.com", "github.com", "api.github.com"], result.Transport.Requests.Select(x => new Uri(x.Url).Host));
        Assert.Equal("bearer ghu_new", result.Transport.Requests[^1].Header("Authorization"));
    }

    /// <summary>Right after the wake: a queued run of a read-only sign-in waits for the network; other accounts start as before.</summary>
    [Fact]
    public void OfflineAReadOnlyAccountsRunWaits() => On(world =>
    {
        var store = world.MakeStore();
        var pr = store.Pr();
        store.MutateAutomationFile(x => x.Runs = [RunRecord.InBackground(BackgroundAction.Review, pr, null, "e", "r1", world.Clock.Now)]);
        ValueList<string> Next() => BackgroundQueue.Next(store.StartableRuns, 0, 1);
        void SignedIn(string? client) => store.Accounts = store.Accounts.Select(x => x.Id == pr.AccountID ? x with { ClientID = client } : x).ToValueList();
        store.Offline = true;
        foreach (var client in new[] { null, GitHubOAuth.ClientID })
        {
            SignedIn(client);
            Assert.Equal(["r1"], Next());
        }
        SignedIn(GitHubOAuth.ReadOnlyClientID);
        Assert.Empty(Next());
        store.Offline = false;
        Assert.Equal(["r1"], Next());
        return Task.CompletedTask;
    });

    [Fact]
    public async Task ALockedDiscussionStartsNoAgent()
    {
        var result = await Run(Talk(), locked: true);
        Assert.Equal("The discussion is closed or locked", result.Outcome.Error);
        Assert.Empty(result.Args);  // the agent never started
    }

    [Fact]
    public void MenuAndRuleButtonSayDraftAReply() => On(world =>
    {
        var store = world.MakeStore(configure: x => x.Background = x.Background with { Enabled = true });
        var pr = Talk() with { AccountID = store.Pr().AccountID };
        store.SetTracked(x => x.Prs = x.Prs.SetItem(pr.Id, pr));
        Assert.Equal(["Draft a Reply in Background"], store.HandlerSections(pr)[^1].Items.Select(x => x.Title));
        var rule = world.Rule("Answer") with { Agent = AgentKind.Claude, Background = BackgroundAction.Triage };
        var e = new PREvent("E", pr.Id, EventKind.Comment, "alice", world.Clock.Now, "", null, false);
        Assert.Equal(["Draft a Reply in Background"], store.OfferActions(pr, [new(rule, pr, e)]).Select(x => x.Title));
        Assert.Equal("Draft a Reply in Background: the agent writes a draft for you (nothing is posted)", NotificationText.RunHelp("Draft a Reply in Background"));
        return Task.CompletedTask;
    });
}
