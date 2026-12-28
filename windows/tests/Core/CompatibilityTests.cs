using static PullPing.TestSupport;

namespace PullPing.Tests;

/// <summary>
/// Files written by the first build (before hide, phone, inbox and badge settings) must still load as-is. On Windows they arrive only by hand,
/// but the stored form is the same on both sides.
/// </summary>
public sealed class CompatibilityTests : IDisposable
{
    private readonly TestFolder dir = new();
    public void Dispose() => dir.Dispose();

    private static AppSettings Settings(string text) => AppSettings.FromJson(Json.Parse(text));
    private static AppSettings Again(AppSettings settings) => Settings(Json.Write(settings.ToJson(), JsonStyle.Compact));

    [Fact]
    public void TestOldStateFileLoads()
    {
        var state = new StateStore(dir.Write(Fixture.Read("old-format-state"), "state.json")).State;
        Assert.False(dir.Has("state.broken.json"));
        var pr = state.Prs["PR_1"];
        Assert.False(pr.Hidden);
        Assert.False(pr.IsIssue);
        Assert.Null(pr.StateReason);
        Assert.Null(pr.HeadRef);  // until the next refresh
        Assert.Null(state.BaselinedIssueAccounts);  // issue baseline still to come
        Assert.Null(state.WatchedSince);
        Assert.False(pr.Watched);
        Assert.True(pr.Muted);
        Assert.Single(pr.Events);
        Assert.Equal(["PR_9"], state.IgnoredIDs);
        Assert.Equal(T0, state.LastPollAt.Values.First());
    }

    [Fact]
    public void TestOldSettingsKeepValuesAndTakeNewDefaults()
    {
        var settings = Settings(Fixture.Text("old-format-settings"));
        Assert.Equal(5, settings.PollIntervalMinutes);
        Assert.Equal(NotificationStyle.Banner, settings.OtherStyles[EventKind.CiPassed]);
        Assert.Equal(InboxLayout.Unified, settings.InboxLayout);
        Assert.Equal(BadgeMode.NeedsMe, settings.BadgeMode);
        Assert.Null(settings.PausedUntil);
        Assert.Equal("https://ntfy.sh", settings.NtfyServer);
        Assert.Equal("", settings.NtfyTopic);
        Assert.Empty(settings.PhoneMine);
        Assert.Empty(settings.PhoneOthers);
        Assert.True(settings.TrackIssues);
        Assert.Equal(NotificationStyle.Banner, settings.Style(EventKind.Labeled, mine: true));
        Assert.Equal(NotificationStyle.Off, settings.Style(EventKind.Labeled, mine: false));
    }

    /// <summary>
    /// Reasons saved before issue tracking gain `Assigned`, before 0.7.0 `ReReview` and `Conflicts`; a later choice to turn
    /// them off sticks.
    /// </summary>
    [Fact]
    public void TestAssignedReasonMigration()
    {
        var old = Settings("""{ "badgeReasons": ["to review", "mentioned"] }""");
        Assert.Equal<ValueSet<NeedReason>>([NeedReason.ToReview, NeedReason.Mentioned, NeedReason.Assigned, NeedReason.ReReview, NeedReason.Conflicts, NeedReason.Reminder, NeedReason.ToTriage, NeedReason.WaitingReply], old.BadgeReasons);
        var again = Again(old with { BadgeReasons = old.BadgeReasons.Except([NeedReason.Assigned, NeedReason.Conflicts, NeedReason.Reminder]) });
        // A reminder I set always counts.
        Assert.Equal<ValueSet<NeedReason>>([NeedReason.ToReview, NeedReason.Mentioned, NeedReason.ReReview, NeedReason.Reminder, NeedReason.ToTriage, NeedReason.WaitingReply], again.BadgeReasons);
        Assert.True(again.TrackIssues);
    }

    /// <summary>
    /// 0.6.1 files: pull requests load without `MyReview` / `AutoMerge` (the Poller refreshes them once); panel styles move
    /// from kinds to reasons, the new reasons start counted.
    /// </summary>
    [Fact]
    public void TestV061FilesLoad()
    {
        var url = dir.Write(Fixture.Read("v061-state"), "state.json");
        var state = new StateStore(url).State;
        Assert.False(dir.Has("state.broken.json"));
        var (mine, theirs, issue) = (state.Prs["PR_1"], state.Prs["PR_2"], state.Prs["I_1"]);
        Assert.Equal<bool?>([null, null, null], [mine.AutoMerge, theirs.AutoMerge, issue.AutoMerge]);
        Assert.Null(theirs.MyReview);
        Assert.Null(theirs.Reviewers[0].CommitOID);
        Assert.True(mine.Events[0].Seeded);
        Assert.Equal(Bucket.Merge, Attention.BucketOf(mine));
        Assert.Equal(Bucket.Reviewed, Attention.BucketOf(theirs));  // re-review needs MyReview from the backfill
        Assert.Equal(Bucket.IssueAssigned, Attention.BucketOf(issue));
        Assert.Equal<DateTimeOffset?>([null, null], [mine.RemindAt, theirs.RemindAt]);
        Assert.Equal([false, false], [mine.MarkedUnread, theirs.MarkedUnread]);
        Assert.Equal([false, false], [mine.Watched, issue.Watched]);  // set by the next poll
        Assert.Null(state.WatchedSince);
        Assert.Null(state.MutedRepos);
        Assert.Equal([false, false, false], [mine.MutedByRepo, theirs.MutedByRepo, issue.MutedByRepo]);
        // Remind Me and Mark as Unread survive a save and a reload.
        var store = new StateStore(url);
        store.Update(s => { s.Prs = s.Prs.SetItem("PR_2", s.Prs["PR_2"] with { RemindAt = T0, MarkedUnread = true }); });
        store.Save();
        var reloaded = new StateStore(url).State.Prs["PR_2"];
        Assert.Equal(T0, reloaded.RemindAt);
        Assert.True(reloaded.MarkedUnread);
        store.Update(s => { RepoMute.Mute(new ValueSet<string>(["octo-org/widgets"]), s); });
        store.Save();
        var muted = new StateStore(url).State;
        Assert.Equal<ValueSet<string>>(["octo-org/widgets"], muted.MutedRepos!);
        Assert.Equal(3, muted.Prs.Values.Count(x => x.MutedByRepo));
        Assert.Equal(store.State, muted);

        var settings = Settings(Fixture.Text("v061-settings"));
        Assert.Equal(AppSettings.DefaultNeedStyles, settings.NeedStyles);
        Assert.Equal(Attention.Counted, settings.BadgeReasons);
        Assert.Equal<ValueSet<EventKind>>([EventKind.Merged, EventKind.CiFailed], settings.PhoneMine);
        Assert.Equal(NotificationStyle.Off, settings.Style(EventKind.Comment, mine: false));  // kept for a downgrade and phone priority
        Assert.Empty(settings.ExcludedIssueRepos);
        Assert.Equal<ValueList<string>>(["octo-org/legacy"], Again(settings with { ExcludedIssueRepos = ["octo-org/legacy"] }).ExcludedIssueRepos);
    }

    /// <summary>
    /// A 0.6.1 automations file shaped like a real one (handler in Ghostex with a wrapper, `{repo_root}`, its own prompt, Look
    /// for earlier sessions on, links and runs): it loads unchanged but for the new keys, and saves back the same.
    /// </summary>
    [Fact]
    public void TestV061AutomationsFileMigrates()
    {
        var url = dir.Write(Fixture.Read("v061-automations"), "automations.json");
        var original = Fixture.Json("v061-automations");
        var store = new AutomationStore(url);
        var file = store.Load();
        Assert.False(dir.Has("automations.broken.json"));
        Assert.Equal<ValueList<LaunchTarget>>([new("ghostex", "Ghostex", Launcher.Ghostex)], file.Targets);
        var h = file.Handler;
        Assert.Equal(["wrapper", "{repo_root}", "ghostex"], [h.AgentCommand, h.WorkingDirectory, h.Launcher.Raw()]);
        Assert.Equal(Json.AsText(original["handler"].At("prompt")), h.Prompt);  // a custom prompt is untouched
        Assert.DoesNotContain("{task}", h.Prompt, StringComparison.Ordinal);
        Assert.True(h.Enabled && file.FindSessions && file.Enabled);
        Assert.Equal(14, h.Kinds.Count);  // the default kinds gain issueOpened, discussionOpened and pullOpened
        Assert.Contains(EventKind.IssueOpened, h.Kinds);
        Assert.Equal(4, file.Version);
        Assert.Equal(["0f3c2a1e-5b7d-4c9e-8a10-2b4d6f8e1c3a"], file.Sessions.Select(x => x.SessionID));
        Assert.Single(file.Runs);
        Assert.Equal(ValueMap.Of(("octo-org/widgets", "~/src/widgets-main")), file.RepoFolders.Overrides);
        Assert.Empty(file.ScenarioPrompts);
        Assert.Equal("ghostex", file.TargetFor(h).Target.Id);
        // The first save writes the targets and keeps every old key as it was.
        store.Mutate(f => { f.Runs = f.Runs.Add(f.Runs[0]); });
        var saved = Json.Object(Json.Parse(File.ReadAllBytes(url)));
        Assert.Equal(["ghostex"], Json.Array(saved["targets"]).Select(x => Json.AsText(x.At("id"))));
        static (System.Text.Json.Nodes.JsonObject Fields, ValueSet<string> Kinds) Handler(System.Text.Json.Nodes.JsonObject json)  // kinds: a set, written in any order
        {
            var one = Json.Object(Json.Copy(json["handler"]));
            var kinds = Json.TextSet(one["kinds"]);
            Assert.Equal<ValueSet<string>>(["involved", "issues"], one["appliesTo"] is { } applies ? Json.TextSet(applies) : ["involved", "issues"]);  // new, the default
            one.Remove("kinds");
            one.Remove("appliesTo");
            return (one, kinds);
        }
        Assert.True(JsonMerge.Same(Handler(original).Fields, Handler(saved).Fields), "0.7 reads the same handler");
        Assert.Equal(Handler(original).Kinds.Union(["issueOpened", "discussionOpened", "pullOpened"]), Handler(saved).Kinds);
        Assert.True(JsonMerge.Same(original["sessions"], saved["sessions"]));
        Assert.True(JsonMerge.Same(original["repoFolders"], saved["repoFolders"]));
        Assert.Equal(file.Targets, new AutomationStore(url).Load().Targets);
    }

    [Fact]
    public void TestOldAccountsLoad()
    {
        var accounts = Json.List(Json.Parse(Fixture.Read("old-format-accounts")), Account.FromJson);
        Assert.Equal(["dana"], accounts.Select(x => x.Login));
        Assert.Equal(Keychain.Service(accounts[0].Id), accounts[0].TokenService);
        Assert.Null(accounts[0].ClientID);
    }

    /// <summary>0.16.0 and older must still load an account that signed in through another GitHub app: a plain extra key, and a kind it knows.</summary>
    [Fact]
    public void TestAnAccountsClientIsAnExtraKey()
    {
        var account = new Account("dana", authKind: AuthKind.Oauth, clientID: "client-2");
        var json = account.ToJson();
        Assert.Equal(account, Account.FromJson(Json.Parse(Json.Write(json, JsonStyle.Compact))));
        Assert.Equal("client-2", Json.AsText(json["clientID"]));
        Assert.Equal("oauth", Json.AsText(json["authKind"]));
        var old = new Account("dana", authKind: AuthKind.Oauth).ToJson();
        Assert.Equal(["clientID"], json.Select(x => x.Key).Except(old.Select(x => x.Key)));
    }
}
