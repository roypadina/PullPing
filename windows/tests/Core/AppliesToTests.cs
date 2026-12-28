using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

// Which items a rule or Handle with Agent acts on (`Automation.appliesTo`): nothing written before discussions were tracked may act
// on one, and pull requests and issues behave as before.
// `Fixtures/v0141-automations.json` was written by 0.14.1's own encoder; `Fixtures/v0141-behaviour.json` is what the matcher
// did with it just before the targets came (`V0141.behaviour`, run once on that code).
public sealed class AppliesToTests : IDisposable
{
    private readonly TestFolder dir = new();
    private readonly AutomationStore store;

    public AppliesToTests() => store = new AutomationStore(dir["automations.json"]);

    public void Dispose() => dir.Dispose();

    private AutomationFile Write(Action<JsonObject>? change = null)
    {
        var json = Fixture.Json("v0141-automations");
        change?.Invoke(json);
        dir.Write(Json.Bytes(json, JsonStyle.Compact), "automations.json");
        return store.Load();
    }

    private TrackedPR Discussion(string id = "D_43", ValueSet<Role>? roles = null)
    {
        roles ??= [];
        var d = V0141.Item(id, 43, roles: roles);
        d = d with { IsDiscussion = true }; d = d with { Url = new Url("https://github.com/octo-org/widgets/discussions/43")! };
        return d;
    }

    private TrackedPR Issue() => V0141.Items().FirstOrDefault(x => x.Id == "I_43")!;

    private CliResult Run(ValueList<string> args, ValueList<TrackedPR>? state = null, ValueMap<string, string>? env = null)
    {
        var environment = dir.Env(("PWD", dir.Path), ("PULLPING_REQUESTS", dir["requests"]));
        if (env is not null)
            foreach (var (key, value) in env) environment[key] = value;
        return AutomationCLI.Run(args, store, environment, V0141.Now, state: () => Tracked(state ?? []));
    }

    private TrackedState Tracked(ValueList<TrackedPR> prs)
    {
        var state = new TrackedState();
        foreach (var pr in prs)
        {
            state.Prs = state.Prs.SetItem(pr.Id, pr);
        }
        return state;
    }

    // A file from 0.14.1
    // Every kind of event on a discussion, whoever wrote it and whatever part I have in it: no run, offer, queue entry, skip line,
    // heads-up, menu entry or button, and no missed run is caught up.
    [Fact]
    public void TestNothingFromBeforeActsOnADiscussion()
    {
        var file = Write();
        Assert.Equal(9, file.Automations.Count);
        Assert.True(file.Automations.All(x => x.AppliesTo == [AutomationTarget.Involved, AutomationTarget.Issues]) && file.Handler.AppliesTo == [AutomationTarget.Involved, AutomationTarget.Issues]);
        foreach (var (i, roles) in new ValueSet<Role>[] { [], [Role.Author], [Role.Commenter], [Role.Mentioned], [Role.Author, Role.Commenter] }.Select((value, index) => (index, value)))
        {
            foreach (var state in new[] { PRState.Open, PRState.Closed })
            {
                var d = Discussion($"D_{i}", roles: roles);
                d = d with { State = state }; d = d with { Watched = !roles.Any() }; d = d with { HeadOID = "ddd" };
                var result = V0141.Behaviour(file, items: [d], kinds: RawValue.All<EventKind>());
                Assert.Equal([], result.Where(x => x.Value.Any()));
                // Only a click drafts a reply to an open one.
                foreach (var action in RawValue.All<BackgroundAction>())
                {
                    Assert.Equal(action == BackgroundAction.Triage && state == PRState.Open, BackgroundQueue.Eligible(action, pr: d) == null);
                }
                // Held and queued runs, had one come from somewhere: dropped, never started.
                var a = file.Automations[0];
                var e = V0141.Event(d, EventKind.NewCommits);
                ValueList<WaitingRun> held = [new WaitingRun(AutomationID: a.Id, Event: e, SessionID: "s", Since: V0141.Now.Plus(-600))];
                var waiting = AutomationMatcher.Resume(waiting: held, prs: ValueMap.Of<string, TrackedPR>((d.Id, d)), automations: file.Automations, runs: [], settingsEnabled: true, paused: false, accounts: [V0141.Account], now: V0141.Now, sessions: file.Sessions);
                Assert.True(!waiting.Start.Any() && !waiting.Keep.Any());
                var stack = Stacks.Release(held: held, prs: ValueMap.Of<string, TrackedPR>((d.Id, d)), automations: file.Automations, runs: [], settingsEnabled: true, paused: false, accounts: [V0141.Account], now: V0141.Now, sessions: file.Sessions, count: 3);
                Assert.True(stack.Start.Count == 0 && stack.Keep.Count == 0);
                ValueList<QueuedRun> queue = [new QueuedRun(AutomationID: a.Id, Event: e), new QueuedRun(AutomationID: file.Automations[5].Id, Event: e, FirstReview: V0141.Now)];
                var plan = V0141.Plan([], [d], file, queue: queue);
                Assert.False(plan.Any(x => x.StartsWith("auto") || x.StartsWith("offer")), $"{plan}");
            }
        }
    }

    // The same for a pull request that is only on the watch list, whatever its repository's level: every kind of event, alone and all at
    // once, by anyone, held and queued runs, a manual first review running, missed runs. Only a click reaches one.
    [Fact]
    public void TestNothingFromBeforeStartsOnAPullRequestIOnlyWatch()
    {
        var file = Write();
        foreach (var everything in new[] { false, true })
        {
            foreach (var state in new[] { PRState.Open, PRState.Merged, PRState.Closed })
            {
                var pr = V0141.Item("PR_list", 90, roles: []);
                pr = pr with { FoundByList = true }; pr = pr with { Everything = everything }; pr = pr with { State = state }; pr = pr with { HeadOID = "ddd" };
                Assert.True(pr.IsListOnly);
                var result = V0141.Behaviour(file, items: [pr], kinds: RawValue.All<EventKind>()).Where(x => !x.Key.EndsWith(" menu"));
                Assert.Equal([], result.Where(x => x.Value.Any()));
                var all = RawValue.All<EventKind>().Select(x => V0141.Event(pr, x)).ToArray();
                Assert.Equal([], V0141.Plan(all, [pr], file));
                Assert.Null(file.Handler.HandlerEvent(events: all, pr: pr));
                foreach (var a in file.Automations)
                {
                    ValueList<WaitingRun> held = [new WaitingRun(AutomationID: a.Id, Event: all[0], SessionID: "s", Since: V0141.Now.Plus(-600))];
                    var waiting = AutomationMatcher.Resume(waiting: held, prs: ValueMap.Of<string, TrackedPR>((pr.Id, pr)), automations: file.Automations, runs: [], settingsEnabled: true, paused: false, accounts: [V0141.Account], now: V0141.Now, sessions: file.Sessions);
                    Assert.True(!waiting.Start.Any() && !waiting.Keep.Any(), a.Name);
                    var stack = Stacks.Release(held: held, prs: ValueMap.Of<string, TrackedPR>((pr.Id, pr)), automations: file.Automations, runs: [], settingsEnabled: true, paused: false, accounts: [V0141.Account], now: V0141.Now, sessions: file.Sessions, count: 3);
                    Assert.True(stack.Start.Count == 0 && stack.Keep.Count == 0, a.Name);
                    ValueList<QueuedRun> queue = [new QueuedRun(AutomationID: a.Id, Event: all[0]), new QueuedRun(AutomationID: a.Id, Event: all[0], FirstReview: V0141.Now), new QueuedRun(AutomationID: a.Id, Event: all[0], Delay: new RunDelay(Since: V0141.Now.Plus(-7200), Rule: a.Name, Item: pr.Ref))];
                    var plan = V0141.Plan([], [pr], file, queue: queue);
                    Assert.False(plan.Any(x => x.StartsWith("auto") || x.StartsWith("offer")), $"{a.Name}: {plan}");
                }
            }
        }
        // I started a review there by hand, and then they push: nothing follows it by itself.
        var manuallyReviewed = V0141.Item("PR_list", 90, roles: []);
        manuallyReviewed = manuallyReviewed with { FoundByList = true }; manuallyReviewed = manuallyReviewed with { HeadOID = "ddd" };
        foreach (var a in file.Automations)
        {
            file.Runs = file.Runs.Add(new RunRecord(AutomationID: a.Id, PrID: manuallyReviewed.Id, EventID: "manual:1", At: V0141.Now.Plus(-300), Ok: true, Detail: ""));
        }
        Assert.Equal([], V0141.Plan([V0141.Event(manuallyReviewed, EventKind.NewCommits), V0141.Event(manuallyReviewed, EventKind.Comment)], [manuallyReviewed], file));
    }

    // The opt-in: a rule or Handle with Agent that applies to `watched` acts there like anywhere else, and only that one does.
    [Fact]
    public void TestTheWatchedTarget()
    {
        var watched = V0141.Item("PR_list", 90, roles: []);
        watched = watched with { FoundByList = true };
        var involved = watched;
        involved = involved with { Roles = [Role.Commenter] };
        Assert.Equal([AutomationTarget.Watched, AutomationTarget.Involved], [watched.Target, involved.Target]);
        foreach (var mode in new[] { RunMode.Auto, RunMode.Ask })
        {
            foreach (var kind in new[] { EventKind.PullOpened, EventKind.Comment, EventKind.Merged, EventKind.NewCommits, EventKind.CiFailed })
            {
                ValueList<string> Plan(ValueSet<AutomationTarget> targets, TrackedPR pr)
                {
                    var file = new AutomationFile();
                    var a = new Automation(name: "R", kinds: [kind], workingDirectory: dir.Path, createdAt: T0);
                    a = a with { AppliesTo = targets };
                    a = a with { Mode = mode };
                    file.Automations = [a];
                    return V0141.Plan([V0141.Event(pr, kind)], [pr], file);
                }
                string[] started = [mode == RunMode.Auto ? "auto R" : "offer R"];
                Assert.Equal(started, Plan([AutomationTarget.Watched], watched));
                Assert.Equal([], Plan([AutomationTarget.Watched], involved));  // not the ones that involve me
                Assert.Equal([], Plan([AutomationTarget.Involved, AutomationTarget.Issues, AutomationTarget.Discussions], watched));
                Assert.Equal(started, Plan([AutomationTarget.Involved], involved));
            }
        }
        var a = new Automation(name: "R", kinds: [EventKind.Comment], workingDirectory: dir.Path, createdAt: T0);
        Assert.True(a.Refusal(pr: watched) is null, "by hand, a rule for pull requests runs on any");
        a = a with { AppliesTo = [AutomationTarget.Issues] };
        Assert.Equal("R does not apply to pull requests you only watch", a.Refusal(pr: watched));
        a = a with { AppliesTo = [AutomationTarget.Watched] };
        Assert.Equal("R does not apply to pull requests that involve you", a.Refusal(pr: involved));
        Assert.Equal("pull request", a.ItemNoun);
        // Handle with Agent: the default kinds have the opening, and it shows once the target is ticked.
        var handler = Automation.DefaultHandler();
        Assert.Null(handler.HandlerEvent(events: [V0141.Event(watched, EventKind.PullOpened)], pr: watched));
        handler = handler with { AppliesTo = handler.AppliesTo.Add(AutomationTarget.Watched) };
        Assert.Equal(EventKind.PullOpened, handler.HandlerEvent(events: [V0141.Event(watched, EventKind.PullOpened)], pr: watched)?.Kind);
    }

    // Background triage can run on a discussion, so nothing but the target keeps an old broad triage rule from one: it is not even
    // considered there (no "not started" line either), also when it ran on the issue of the same number.
    [Fact]
    public void TestAnOldTriageRuleStaysOnIssues()
    {
        var file = Write();
        file.Automations = file.Automations.Where(x => x.Background == BackgroundAction.Triage).ToValueList();
        var rule = Assert.IsType<Automation>(file.Automations.FirstOrDefault());
        Assert.True(rule.Mode == RunMode.Auto && rule.Scope == AutomationScope.Any && rule.Repos.Count == 0 && rule.Kinds.Count > 20);
        var d = Discussion();
        foreach (var kind in RawValue.All<EventKind>())
        {
            Assert.False(AutomationMatcher.Matches(rule, pr: d, e: V0141.Event(d, kind), me: Me, sessions: file.Sessions), kind.Raw());
            Assert.Equal([], V0141.Plan([V0141.Event(d, kind)], [d], file));
        }
        Assert.Equal(["auto Triage"], V0141.Plan([V0141.Event(Issue(), EventKind.Comment), V0141.Event(d, EventKind.Comment)], [Issue(), d], file));
        Assert.Equal([], AutomationMatcher.Applicable([rule], pr: d));
        Assert.NotNull(rule.Refusal(pr: d));
        rule = rule with { AppliesTo = rule.AppliesTo.Add(AutomationTarget.Discussions) };
        Assert.True(AutomationMatcher.Matches(rule, pr: d, e: V0141.Event(d, EventKind.Comment), me: Me), "ticked: the rule sees it");
    }

    // "Runs per …", "Already ran 3 times on this …".
    [Fact]
    public void TestItemNoun()
    {
        string Noun(ValueSet<AutomationTarget> targets, ValueSet<EventKind>? kinds = null, bool triage = false, PRRef? hook = null)
        {
            kinds ??= [EventKind.Comment];
            var a = new Automation(name: "R", kinds: kinds, workingDirectory: dir.Path, createdAt: T0);
            a = a with { AppliesTo = targets };
            a = a with { Background = triage ? BackgroundAction.Triage : null };
            a = a with { Pr = hook };
            return a.ItemNoun;
        }
        var before = Automation.DefaultTargets;
        var all = RawValue.All<AutomationTarget>().ToValueSet();
        Assert.Equal(["pull request", "issue", "issue"], [Noun(before), Noun(before, [EventKind.IssueOpened]), Noun(before, triage: true)]);  // as before
        Assert.Equal(["pull request", "issue", "issue or discussion"], [Noun(all), Noun(all, [EventKind.IssueOpened]), Noun(all, triage: true)]);
        Assert.Equal(["discussion", "discussion", "issue", "issue or discussion"], [Noun([AutomationTarget.Discussions]), Noun([AutomationTarget.Discussions], triage: true), Noun([AutomationTarget.Issues]), Noun([AutomationTarget.Issues, AutomationTarget.Discussions])]);
        Assert.Equal(["pull request", "discussion"], [Noun(before, hook: Issue().Ref), Noun(before, hook: Discussion().Ref)]);
    }

    // The same file on pull requests and issues: exactly what the code before the targets did, event by event.
    // One entry was changed since: a first review that started within 30 minutes is no missed run (`PR_first missed`).
    [Fact]
    public void TestPullRequestsAndIssuesBehaveAsBefore()
    {
        var file = Write();
        var before = RawValue.All<EventKind>().RemoveAll(x => x is EventKind.DiscussionOpened or EventKind.Answered or EventKind.PullOpened);
        var recorded = Json.Map(Fixture.Json("v0141-behaviour"), Json.Texts);
        var now = V0141.Behaviour(file, items: V0141.Items(), kinds: before);
        Assert.True(recorded.Values.Count(x => x.Any()) > 200, "the recording is about something");
        Assert.Equal(recorded.Keys.ToValueSet(), now.Keys.ToValueSet());
        foreach (var (key, expected) in recorded.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            Assert.Equal(expected, now[key]);
        }
    }

    // The handler gains the new kind only when it still has the previous defaults, once; its prompts move on like older ones did.
    [Fact]
    public void TestTheHandlerAndPromptsMigrate()
    {
        var previous = Automation.HandlerKinds2.Select(x => x.Raw()).ToArray();
        AutomationFile Handler(IReadOnlyList<string> kinds) => Write(json => Json.Object(json["handler"])["kinds"] = Json.Array(kinds));
        var gained = Handler(previous);
        Assert.Equal(Automation.DefaultHandlerKinds, gained.Handler.Kinds);
        Assert.Equal(4, gained.Version);
        Assert.True(gained.Handler.HandlerEvent(events: RawValue.All<EventKind>().Select(x => V0141.Event(Discussion(), x)).ToArray(), pr: Discussion()) is null, "and still shows nothing there");
        Assert.Equal([], Handler([]).Handler.Kinds);  // every kind stays every kind
        Assert.Equal([EventKind.Comment], Handler(["comment"]).Handler.Kinds);
        store.Mutate(x => { x.Handler = x.Handler with { Kinds = Automation.HandlerKinds2 }; });
        Assert.Equal(Automation.HandlerKinds2, store.Load().Handler.Kinds);  // a current file is not migrated again
        Assert.Equal(Automation.DefaultHandlerPrompt, gained.Handler.Prompt);
        Assert.True(gained.Automations.All(x => x.Prompt == Automation.DefaultPrompt));
    }

    // The targets
    [Fact]
    public void TestEachTargetMatchesItsItemsOnly()
    {
        var items = V0141.Items().Add(Discussion());
        ValueSet<string> Covered(ValueSet<AutomationTarget> targets)
        {
            var file = new AutomationFile();
            var a = new Automation(name: "R", kinds: [EventKind.Comment], workingDirectory: dir.Path, createdAt: T0);
            a = a with { AppliesTo = targets };
            file.Automations = [a];
            var offered = items.Where(x => V0141.Plan([V0141.Event(x, EventKind.Comment)], [x], file).Count != 0).Select(x => x.Id).ToValueSet();
            Assert.Equal(items.Where(x => AutomationMatcher.Applicable([a], pr: x).Count != 0).Select(x => x.Id).ToValueSet(), offered);
            a = a with { Kinds = [] };
            Assert.Equal(items.Where(x => a.HandlerEvent(events: [V0141.Event(x, EventKind.Comment)], pr: x) != null).Select(x => x.Id).ToValueSet(), offered);
            Assert.Equal(items.Where(x => a.Refusal(pr: x) == null).Select(x => x.Id).ToValueSet(), offered);
            return offered;
        }
        var pulls = items.Where(x => x.IsPullRequest).Select(x => x.Id).ToValueSet();
        var issues = items.Where(x => x.IsIssue).Select(x => x.Id).ToValueSet();
        Assert.True(pulls.Contains("PR_none"), "a pull request without a role of mine ran rules before, so it still does");
        Assert.Equal(pulls, Covered([AutomationTarget.Involved]));
        Assert.Equal(issues, Covered([AutomationTarget.Issues]));
        Assert.Equal(["D_43"], Covered([AutomationTarget.Discussions]));
        Assert.Equal([], Covered([]));
    }

    // A value from a newer build is kept and written back; alone, the rule acts on nothing here.
    [Fact]
    public void TestUnknownTargetsAreKept()
    {
        AutomationFile Targets(JsonNode? value) => Write(json =>
        {
            var rule = Json.Object(Json.Array(json["automations"])[0]);
            if (value is null) rule.Remove("appliesTo");
            else rule["appliesTo"] = value;
        });
        var mixed = Targets(new JsonArray("issues", "newer"));
        Assert.Equal([AutomationTarget.Issues], mixed.Automations[0].AppliesTo);
        Assert.Equal([], Targets(new JsonArray("newer")).Automations[0].AppliesTo);
        Assert.DoesNotContain(V0141.Items(), x => mixed.Automations[0].Covers(x) && !x.IsIssue);
        store.Mutate(x => { x.FindSessions = true; });
        var saved = Json.Object(Json.Parse(File.ReadAllBytes(store.File!)));
        Assert.Equal(["newer"], Json.Texts(Json.Array(saved["automations"])[0]?["appliesTo"]));
        Assert.Equal(Automation.DefaultTargets, Targets("nonsense").Automations[0].AppliesTo);
    }

    // A first review is a pull request's: a rule the user points at discussions too must not read its run there as one.
    [Fact]
    public void TestNoFirstReviewOnADiscussion()
    {
        var a = new Automation(name: "R", kinds: [EventKind.ReviewRequested, EventKind.Comment], workingDirectory: dir.Path, createdAt: T0);
        a = a with { AppliesTo = [AutomationTarget.Discussions] };
        var run = new RunRecord(AutomationID: a.Id, PrID: "D_43", EventID: "e", At: V0141.Now, Ok: true, Detail: "");
        Assert.Null(FirstReview.RunOn(pr: Discussion(), automations: [a], runs: [run], now: V0141.Now));
    }

    // Commands
    [Fact]
    public void TestCommandLine()
    {
        CliResult Add(ValueList<string> more) => Run(["rule", "add", "--name", "R", "--on", "comment", .. more]);
        var plain = Add([]);
        Assert.Equal([AutomationTarget.Involved, AutomationTarget.Issues], store.Load().Automations.LastOrDefault()?.AppliesTo);
        Assert.False(plain.Output.Contains("only"), plain.Output);
        var both = Add(["--applies-to", "discussions, issues"]);
        Assert.Equal([AutomationTarget.Issues, AutomationTarget.Discussions], store.Load().Automations.LastOrDefault()?.AppliesTo);
        Assert.True(both.Output.Contains("comment on any, only issues,discussions →"), both.Output);
        var id = store.Load().Automations.Last().Id.Upper()[..8];
        Assert.Contains("\napplies to      issues,discussions\n", Run(["rule", "show", id]).Output);
        Assert.Contains("  any issues,discussions  ", Run(["rule", "list"]).Output);
        var json = Automation.FromJson(Json.Parse(Run(["rule", "show", id, "--json"]).Output));
        Assert.Equal([AutomationTarget.Issues, AutomationTarget.Discussions], json.AppliesTo);
        Assert.Equal(0, Run(["rule", "edit", id, "--applies-to", "involved"]).Status);
        Assert.Equal([AutomationTarget.Involved], store.Load().Automations.LastOrDefault()?.AppliesTo);
        foreach (var (value, words) in new[] { ("", "needs at least one"), (" , ", "needs at least one"), ("issues,wathced", "got wathced") })
        {
            var bad = Run(["rule", "edit", id, "--applies-to", value]);
            Assert.Equal(2, bad.Status);
            Assert.True(bad.Error.Contains(words), bad.Error);
        }
        Assert.Equal([AutomationTarget.Involved], store.Load().Automations.LastOrDefault()?.AppliesTo);  // a refused edit changes nothing
        var hook = Run(["hook", "add", "--pr", "octo-org/widgets#1", "--on", "comment", "--prompt", "p", "--applies-to", "issues"]);
        Assert.Equal(2, hook.Status);
        Assert.True(hook.Error.Contains("--applies-to is for rules only"), hook.Error);
        Assert.Equal(0, Run(["handler", "set", "--applies-to", "issues,discussions"]).Status);
        Assert.Equal([AutomationTarget.Issues, AutomationTarget.Discussions], store.Load().Handler.AppliesTo);
        Assert.Contains("\napplies to      issues,discussions\n", Run(["handler", "show"]).Output);
        // A kind that only a discussion has, on a rule that never sees one: said at once.
        Assert.Contains("--applies-to discussions", Run(["rule", "add", "--name", "D", "--on", "discussionOpened"]).Error);
        Assert.Equal("", Run(["rule", "add", "--name", "D", "--on", "discussionOpened", "--applies-to", "discussions"]).Error);
        Assert.Contains("--applies-to watched", Run(["rule", "add", "--name", "P", "--on", "pullOpened"]).Error);
        Assert.Equal("", Run(["rule", "add", "--name", "P", "--on", "pullOpened", "--applies-to", "watched"]).Error);
        Assert.Equal([AutomationTarget.Watched], store.Load().Automations.LastOrDefault()?.AppliesTo);
    }

    // `run`, `handler run --dry-run`, `session resume` and `background run` on a discussion.
    [Fact]
    public void TestRunsByHand()
    {
        var work = dir.Folder("work");
        var d = Discussion();
        var state = Tracked([d, Issue()]);
        var page = d.Url.Text;
        var env = dir.Env(("PWD", dir.Path));
        store.Mutate(file =>
        {
            file.Automations = [new Automation("Everything", [EventKind.Comment], work, createdAt: T0) { Agent = AgentKind.Codex }];
            file.Handler = file.Handler with { Enabled = true, Agent = AgentKind.Codex };
        });
        var id = store.Load().Automations[0].Id.Upper();
        string Error(Func<RunRequest> body)
        {
            try { _ = body(); return ""; }
            catch (Exception error) { return AutomationCLI.Outcome(error, "run").Error; }
        }
        string Rule() => Error(() => AutomationCLI.PrepareRun([id, "--pr", page], store: store, state: state, env: env, now: V0141.Now));
        string Dry() => Error(() => AutomationCLI.PrepareHandlerDryRun(["--pr", page, "--dry-run"], store: store, state: state, env: env, now: V0141.Now));
        string Resume() => Error(() => AutomationCLI.PrepareHandlerRun(["--pr", page], store: store, state: state, env: env, now: V0141.Now));
        void Link(string source)
        {
            store.Mutate(x => x.SetLink(new SessionLink(Pr: d.Ref, Agent: AgentKind.Codex, SessionID: "thread", Cwd: dir.Path, SetAt: T0, Source: source, By: "")));
        }
        Assert.True(Rule().Contains("Everything does not apply to discussions"), Rule());
        Assert.True(Dry().Contains("Handle with Agent does not apply to discussions"), Dry());
        Assert.True(Resume().Contains("No session linked to octo-org/widgets discussion #43"), Resume());
        Link("app");
        Assert.True(Resume().Contains("does not apply to discussions"), Resume());
        foreach (var source in new[] { "cli", "found" })
        {
            Link(source);
            Assert.Equal("", Resume());
        }
        store.Mutate(file =>
        {
            file.Handler = file.Handler with { AppliesTo = file.Handler.AppliesTo.Add(AutomationTarget.Discussions) };
            var rule = file.Automations[0];
            file.Automations = file.Automations.SetItem(0, rule with { AppliesTo = rule.AppliesTo.Add(AutomationTarget.Discussions) });
        });
        Link("app");
        Assert.Equal(["", "", ""], [Rule(), Dry(), Resume()]);
        store.Mutate(x => { x.Handler = x.Handler with { Agent = AgentKind.Claude }; });  // background runs need it
        var background = Run(["background", "run", "summarize", "--pr", page, "--dry-run"], state: [d, Issue()]);
        Assert.Equal(1, background.Status);
        Assert.True(background.Error.Contains("is for pull requests"), background.Error);
    }

    // Discussion 43 and issue 43
    [Fact]
    public async Task TestTheSameNumberNeverCrosses()
    {
        var d = Discussion();
        var i = Issue();
        var page = d.Url.Text;
        var shortRef = "octo-org/widgets#43";
        Assert.Equal([i.Repo, $"{i.Number}"], [d.Repo, $"{d.Number}"]);
        // Links.
        foreach (var (reference, session) in new[] { (page, "for-discussion"), (shortRef, "for-issue") })
        {
            Assert.Equal(0, Run(["session", "set", "--pr", reference, "--session", session, "--agent", "codex", "--cwd", dir.Path]).Status);
        }
        Assert.Equal("for-discussion", store.Load().LinkFor(d.Ref)?.SessionID);
        Assert.Equal("for-issue", store.Load().LinkFor(i.Ref)?.SessionID);
        Assert.Contains("for-discussion", Run(["session", "show", "--pr", page]).Output);
        Assert.Contains("for-issue", Run(["session", "show", "--pr", i.Url.Text]).Output);
        Assert.Contains("octo-org/widgets discussion #43", Run(["session", "list"]).Output);
        // A linked-session rule, on both, reads its own item's link.
        var linked = new Automation(name: "L", kinds: [EventKind.Comment], workingDirectory: dir.Path, createdAt: T0);
        linked = linked with { SessionID = Automation.LinkedSession };
        linked = linked with { AppliesTo = [AutomationTarget.Issues, AutomationTarget.Discussions] };
        foreach (var (item, session) in new[] { (d, "for-discussion"), (i, "for-issue") })
        {
            Assert.Equal(session, store.Load().Resolved(linked, item: item.Ref, env: ValueMap.Of<string, string>(("HOME", dir.Path))).Automation.SessionID);
            var other = store.Load().Sessions.RemoveAll(x => x.SessionID == session);
            Assert.False(AutomationMatcher.Fits(linked, item, sessions: other), "the other one's link is no link");
        }
        // Cleanup: each closes alone.
        foreach (var (item, session) in new[] { (d, "for-discussion"), (i, "for-issue") })
        {
            var closed = item;
            var open = item.IsDiscussion ? i : d;
            closed = closed with { State = PRState.Closed };
            closed = closed with { ClosedAt = T0.Plus(-90 * 86_400) };
            open = open with { State = PRState.Open };
            var result = await SessionCleanup.Run(store: store, state: Tracked([closed, open]), readers: [], days: 14, now: T0, dryRun: true, http: new FakeTransport(_ => FakeTransport.Reply(500, "")));
            Assert.Equal([session], result.Removed.Select(x => x.Link.SessionID));
            Assert.Equal([item.Ref], SessionCleanup.Entries(result, at: T0).Select(x => x.Ref));  // its Activity line is about the same item
        }
        // Hooks.
        Automation Hook(string reference)
        {
            Assert.Equal(0, Run(["hook", "add", "--pr", reference, "--on", "comment", "--prompt", "p"]).Status);
            return Assert.IsType<Automation>(store.Load().Automations.LastOrDefault());
        }
        var hooks = (Discussion: Hook(page), Issue: Hook(shortRef));
        Assert.Equal("octo-org/widgets discussion #43 hook", hooks.Discussion.Name);
        foreach (var (item, own, other) in new[] { (d, hooks.Discussion, hooks.Issue), (i, hooks.Issue, hooks.Discussion) })
        {
            Assert.Equal([own.Id], AutomationMatcher.Applicable(store.Load().Automations, pr: item).Select(x => x.Id));  // a hook needs no target, and only its item
            Assert.Equal([$"offer {own.Name}"], V0141.Plan([V0141.Event(item, EventKind.Comment)], [item], store.Load()));
            Assert.ThrowsAny<Exception>(() => AutomationCLI.PrepareRun([other.Id.Upper(), "--pr", item.Ref.Text], store: store, state: Tracked([d, i]), env: dir.Env(), now: V0141.Now));
        }
        Assert.Single(Run(["hook", "list", "--pr", page]).Output.Split("\n", StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("Removed 1 hook on octo-org/widgets discussion #43", Run(["hook", "rm", "--pr", page, "--all"]).Output);
        Assert.Equal([hooks.Issue.Id], store.Load().Automations.Select(x => x.Id));
        // Mute requests.
        foreach (var (reference, item) in new[] { (page, d), (shortRef, i) })
        {
            Assert.Equal(0, Run(["pr", "mute", reference], state: [d, i]).Status);
            var request = Assert.IsType<StateRequest>(StateRequest.Pending(dir["requests"]).LastOrDefault().Request);
            Assert.Equal([item.Id], request.Ids(state: Tracked([d, i])));
        }
        // Deliveries: which one waits, and what its session is told.
        PendingDelivery Pending(TrackedPR item) => new PendingDelivery { RuleID = Automation.HandlerID, RuleName = "Rule", PrID = item.Id, Url = item.Url.Text, Repo = item.Repo, Number = item.Number, EventID = "e", Label = "Comment added", Actor = "alice", Head = "", Conversation = "c", Agent = AgentKind.Codex, Cwd = dir.Path, Prompt = "", CreatedAt = T0 };
        store.Mutate(x => { x.Deliveries = [Pending(d), Pending(i)]; });
        Assert.Equal(d.Id, LiveCLI.Waiting(["--pr", page], store: store).PrID);
        Assert.Equal(i.Id, LiveCLI.Waiting(["--pr", shortRef], store: store).PrID);
        Assert.NotEqual(Pending(i).Id, Pending(d).Id);
        var desk = new DeliveryDesk(store, dir.Env(("PULLPING_LIVE_DIR", dir["live"])), new Live(dir["live"], new FakeProcesses()));
        Assert.Equal("for-discussion", desk.FactsOf(Pending(d), file: store.Load(), launchError: null, now: T0).Link?.SessionID);
        Assert.Equal("for-issue", desk.FactsOf(Pending(i), file: store.Load(), launchError: null, now: T0).Link?.SessionID);
        // The activity log.
        var log = dir["activity.jsonl"];
        ActivityLog.Write(new[] { d, i }.Select(x => ActivityEntry.OfEvent(V0141.Event(x, EventKind.Comment), x, Me, ActivityEntry.Panels.Banner, null, false, UpdateRules.Everything, T0)).ToArray(), log);
        foreach (var (reference, words, other) in new[] { (page, "octo-org/widgets discussion #43", "octo-org/widgets #43"), (shortRef, "octo-org/widgets #43", "discussion") })
        {
            var lines = Run(["activity", "--pr", reference], env: ValueMap.Of(("PULLPING_ACTIVITY", log))).Output;
            Assert.Single(lines.Split("\n", StringSplitOptions.RemoveEmptyEntries));
            Assert.True(lines.Contains(words) && !lines.Contains(other), lines);
        }
    }

    // `octo-org/widgets#43` in a transcript is the issue: not a session of the discussion.
    [Fact]
    public void TestFindingSessionsNeverCrosses()
    {
        foreach (var (id, text) in new[] { ("on-issue", "octo-org/widgets#43"), ("on-discussion", "https://github.com/octo-org/widgets/discussions/43") })
        {
            var entry = Json.Object(("type", "user"), ("cwd", dir.Path), ("sessionId", "x"), ("message", Json.Object(("content", text))));
            var file = dir.Write(Json.Write(entry, JsonStyle.Line), ".claude", "projects", "p", $"{id}.jsonl");
            File.SetLastWriteTimeUtc(file, T0.Plus(id == "on-issue" ? -60 : -120).UtcDateTime);
        }
        IEnumerable<string> Find(TrackedPR item) => SessionFinder.Find(item.Url, item.Repo, 43, null, dir.Env(), null, T0).Candidates.Select(x => x.SessionID);
        Assert.Equal(["on-discussion"], Find(Discussion()));
        Assert.Equal(["on-issue"], Find(Issue()));
    }

    // Words
    [Fact]
    public void TestAddresses()
    {
        foreach (var (page, isDiscussion) in new[] { ("https://github.com/octo-org/widgets/discussions/43", true), ("https://github.com/octo-org/widgets/discussions/43#discussioncomment-1", true), ("https://github.com/orgs/octo-org/discussions/43", true), ("https://github.com/octo-org/widgets/issues/43", false), ("https://github.com/octo-org/discussions/issues/43", false), ("", false) })
        {
            Assert.Equal(isDiscussion, new PRRef(repo: "octo-org/widgets", number: 43, page: page).Discussion == true);
        }
        Assert.True(AutomationCLI.ParseRef("https://github.com/orgs/octo-org/discussions/43") is null, "names no repository");
        foreach (var reference in new[] { Discussion().Ref, Issue().Ref })
        {
            Assert.Equal(reference, AutomationCLI.ParseRef(reference.Text));  // what is printed to be passed back reads back
        }
    }

    [Fact]
    public void TestLinesSayTheKind()
    {
        string Line(string page) => Delivery.Line(rule: "R", label: "Comment added", actor: "bob", url: $"https://github.com/octo-org/widgets/{page}", repo: "octo-org/widgets", number: 43, head: "", id: "pp-1");
        Assert.True(Line("pull/43").StartsWith("PullPing (R): Comment added by @bob on https://github.com/octo-org/widgets/pull/43 (octo-org/widgets #43). Run"), Line("pull/43"));
        Assert.StartsWith("PullPing (R): Comment added by @bob on issue https://github.com/octo-org/widgets/issues/43 (", Line("issues/43"));
        Assert.StartsWith("PullPing (R): Comment added by @bob on discussion https://github.com/octo-org/widgets/discussions/43 (", Line("discussions/43"));
        Assert.Contains(" on discussion https://", Delivery.HeadsUp(label: "Comment added", actor: "bob", url: Discussion().Url.Text, head: ""));
        string Title(TrackedPR item)
        {
            var r = new PendingDelivery { RuleID = Automation.HandlerID, RuleName = "R", PrID = item.Id, Url = item.Url.Text, Repo = item.Repo, Number = item.Number, EventID = "e", Label = "Comment added", Actor = "bob", Head = "", Conversation = "c", Agent = AgentKind.Codex, Cwd = dir.Path, Prompt = "", CreatedAt = T0 };
            return Delivery.TextFor(Delivery.Notice.GaveUp, r, place: null, canShow: false, home: dir.Path).Title;
        }
        Assert.Equal("octo-org/widgets discussion #43: Comment added by @bob", Title(Discussion()));
        Assert.Equal("octo-org/widgets issue #43: Comment added by @bob", Title(Issue()));
        Assert.Equal("octo-org/widgets #12: Comment added by @bob", Title(V0141.Items()[0]));
    }

    [Fact]
    public void TestPrompts()
    {
        var work = dir.Folder("work");
        string Text(string prompt, TrackedPR item, string? session = null)
        {
            var a = new Automation(name: "R", kinds: [EventKind.Comment], prompt: prompt, workingDirectory: dir.Path, createdAt: T0);
            a = a with { SessionID = session };
            return LaunchPlanner.Plan(a, item, V0141.Event(item, EventKind.Comment), Me, "R", work, dir.Path).PromptText;
        }
        Assert.Equal(["a pull request false", "a issue true", "a discussion false"], new[] { V0141.Items()[0], Issue(), Discussion() }.Select(x => Text("a {item} {is_issue}", x)));
        foreach (var prompt in new[] { Automation.DefaultPrompt, Automation.DefaultHandlerPrompt })
        {
            var there = Text(prompt, Discussion(), session: "thread");
            Assert.False(there.Contains("this pull request") || there.Contains("{item}"), there);
            Assert.True(there.Contains("for a discussion, `gh api graphql`") && there.Contains(Discussion().Url.Text));
            Assert.Contains("If you have no earlier context on this pull request, run", Text(prompt, V0141.Items()[0]));
        }
        Assert.Equal("This is the session that worked on this pull request before; start from what changed since your last turn.", Text("{resume_note}", V0141.Items()[0], session: "thread").Trim('\r', '\n'));
    }

    // A discussion I only watch rings the phone only for what also alerts on the Mac; my own and all other items as ever.
    [Fact]
    public void TestPhone()
    {
        var settings = new AppSettings();
        settings = settings with { NtfyTopic = "t" };
        settings = settings with { PhoneOthers = RawValue.All<EventKind>().ToValueSet() };
        settings = settings with { PhoneMine = [EventKind.Comment] };
        bool Rings(EventKind kind, TrackedPR item) => settings.PushesToPhone(V0141.Event(item, kind), pr: item, now: V0141.Now);
        Assert.True(Rings(EventKind.DiscussionOpened, Discussion()));
        Assert.False(Rings(EventKind.Comment, Discussion()));
        Assert.False(Rings(EventKind.Closed, Discussion()));
        settings = settings with { UpdateKinds = [] };
        Assert.False(Rings(EventKind.DiscussionOpened, Discussion()), "off in the Updates list: off on the phone too");
        Assert.True(Rings(EventKind.Comment, Discussion(roles: [Role.Commenter])));
        Assert.True(Rings(EventKind.Comment, Discussion(roles: [Role.Author])));
        Assert.True(Rings(EventKind.Labeled, V0141.Items().FirstOrDefault(x => x.Id == "I_watched")!), "issues and pull requests: every ticked kind, as before");
        Assert.True(Rings(EventKind.NewCommits, V0141.Items().FirstOrDefault(x => x.Id == "PR_none")!));
    }
}

// The items and the question asked about each event, the same on both sides of the change (see `AppliesToTests`).
// V0141-BEGIN
// V0141-END
// The same items and questions were used to record the 0.14.1 behaviour fixture.
internal static class V0141
{
    internal static readonly Account Account = new("dana", Guid.Parse("00000000-0000-0000-0000-0000000000A1"));
    internal static readonly DateTimeOffset Now = Dates.FromUnix(1_800_007_200);

    internal static TrackedPR Item(string id, int number, ValueSet<Role> roles) =>
        new(id, Account.Id, Now.Plus(-7200))
        {
            Repo = "octo-org/widgets",
            Number = number,
            Roles = roles,
            AuthorLogin = roles.Contains(Role.Author) ? "dana" : "alice",
            Url = new($"https://github.com/octo-org/widgets/pull/{number}"),
        };

    internal static ValueList<TrackedPR> Items()
    {
        TrackedPR Pull(string id, int number, ValueSet<Role> roles) => Item(id, number, roles) with { HeadOID = "ccc" };
        TrackedPR Issue(string id, int number, ValueSet<Role> roles) => Item(id, number, roles) with
        {
            IsIssue = true,
            Url = new($"https://github.com/octo-org/widgets/issues/{number}"),
        };
        return [
            Pull("PR_mine", 12, [Role.Author]), Pull("PR_review", 13, [Role.ReviewRequested]), Pull("PR_none", 14, []),
            Pull("PR_first", 15, [Role.ReviewRequested]),
            Pull("PR_reviewed", 16, [Role.Reviewer]) with { MyReview = new("CHANGES_REQUESTED", "bbb", Now.Plus(-3600)) },
            Issue("I_43", 43, [Role.Author]), Issue("I_watched", 44, []) with { Watched = true },
        ];
    }

    internal static PREvent Event(TrackedPR pr, EventKind kind, bool own = false) =>
        new($"{pr.Id}-{kind.Raw()}", pr.Id, kind, own ? "dana" : "bob", Now.Plus(-60), "", null, own);

    internal static ValueList<string> Plan(IReadOnlyList<PREvent> events, IReadOnlyList<TrackedPR> prs, AutomationFile file, IReadOnlyList<QueuedRun>? queue = null)
    {
        var p = AutomationMatcher.Plan(events, prs.ToValueMap(x => x.Id, x => x), file.Automations, file.Runs,
            settingsEnabled: true, paused: false, accounts: [Account], Now, file.Sessions, background: true, queue: queue);
        string Name(Guid id) => file.Automations.FirstOrDefault(x => x.Id == id)?.Name ?? "?";
        return [
            .. p.Auto.Select(x => $"auto {x.Automation.Name}"), .. p.Offers.Select(x => $"offer {x.Automation.Name}"),
            .. p.Queued.Select(x => $"queued {Name(x.AutomationID)}"), .. p.Limited.Select(x => $"limited {x.Automation.Name}"),
            .. p.Skipped.Select(x => $"skipped {x.Match.Automation.Name}: {x.Why}"), .. p.Failed.Select(x => $"failed {x.Automation.Name}"),
            .. p.HeadsUp.Select(x => $"heads-up {x.Automation.Name}"),
        ];
    }

    internal static ValueMap<string, ValueList<string>> Behaviour(AutomationFile file, IReadOnlyList<TrackedPR> items, IReadOnlyList<EventKind> kinds)
    {
        var result = new Dictionary<string, ValueList<string>>(StringComparer.Ordinal);
        foreach (var pr in items)
        {
            foreach (var kind in kinds)
            {
                var e = Event(pr, kind);
                var lines = Plan([e], [pr], file);
                result[$"{pr.Id} {kind.Raw()}"] = file.Handler.HandlerEvent([e], pr) is null ? lines : lines.Add("button");
                result[$"{pr.Id} {kind.Raw()} by me"] = Plan([Event(pr, kind, own: true)], [pr], file);
            }
            result[$"{pr.Id} menu"] = AutomationMatcher.Applicable(file.Automations, pr, file.Sessions).Select(x => x.Name).ToValueList();
            ValueMap<string, SeenHead>? heads = ValueMap.Of((pr.Id, new SeenHead(pr.HeadOID, Now.Plus(-7200), false)));
            result[$"{pr.Id} missed"] = CatchUp.Missed(ref heads, ValueMap.Of((pr.Id, pr)), file.Automations, file.Runs, (ValueSet<string>)[], [],
                [Account], file.Sessions, Now).Select(x => $"missed {x.Event.Kind.Raw()}").ToValueList();
        }
        return result.ToValueMap(x => x.Key, x => x.Value);
    }
}
