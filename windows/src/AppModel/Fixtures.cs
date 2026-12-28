namespace PullPing;

/// <summary>
/// Generic sample data for `PULLPING_DEMO=1` and pictures: the example world of the Mac app, item by item. Memory only: never saved. Give a `now`,
/// and a picture is the same every time.
/// </summary>
internal static class Fixtures
{
    internal static readonly Account Personal = new("dana", new Guid("00000000-0000-0000-0000-000000000001"), label: "Personal");
    internal static readonly Account Work = new("dana-work", new Guid("00000000-0000-0000-0000-000000000002"), label: "Work");

    /// <param name="seams">null: nothing starts and no window opens.</param>
    /// <param name="at">The world's now, and its clock then stands there; null = the clock of `seams`.</param>
    internal static Store SampleStore(StoreSeams? seams = null, DateTimeOffset? at = null)
    {
        seams ??= new();
        if (at is { } fixedNow) seams = seams with { Clock = new StoppedClock(fixedNow) };
        var now = seams.Clock.Now;
        var settings = new AppSettings { ExcludedIssueRepos = ["octo-org/legacy"], TrackDiscussions = true };
        var store = new Store(new StateStore(null), [Personal, Work], settings, null, seams);
        store.SetTracked(state =>
        {
            state.Prs = SamplePrs(now).Select(x => KeyValuePair.Create(x.Id, x)).ToValueMap();
            state.MutedRepos = ["octo-org/playground"];  // for Settings, Repositories; PR_6 is its only item, so the lists stay full
            state.LastPollAt = new[] { Personal, Work }.Select(x => KeyValuePair.Create(x.Id, now.Plus(-120))).ToValueMap();
            state.BaselinedAccounts = [Personal.Id, Work.Id];
        });
        store.Statuses = new[] { Personal, Work }.Select(x => KeyValuePair.Create(x.Id, AccountStatus.Ok)).ToValueMap();
        store.Record(SampleActivity(store, now));
        store.ActivitySeenAt = now.Plus(-20 * 60);  // the last few entries are New
        return store;
    }

    private sealed class StoppedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset Now => now;
    }

    /// <summary>The sample store with 60 open items, for density checks: made-up repeats of the samples under other titles and numbers.</summary>
    internal static Store LongStore(StoreSeams? seams = null, DateTimeOffset? at = null)
    {
        var store = SampleStore(seams, at);
        var now = store.Clock.Now;
        string[] titles =
        [
            "Sort the export by date", "Cache avatars on disk", "Explain the release steps", "Drop the old export path", "Show the queue length",
            "Keep the session alive after sleep", "Let teams rename a workspace", "Log slow queries", "Trim long file names", "Warn before a full disk",
        ];
        var some = SamplePrs(now).Where(x => x.State == PRState.Open && !x.Hidden && !x.Muted).ToList();
        store.SetTracked(state =>
        {
            for (var i = 0; i < 60 - some.Count; i++)
            {
                var (pr, title) = (some[i % some.Count], titles[i % titles.Length]);
                var id = $"{pr.Id}-{i}";
                var events = pr.Events.Select(x => new PREvent($"{x.Id}-{i}", id, x.Kind, x.Actor, x.At.Plus(-i * 1900.0), x.Summary, null, x.IsOwn)).ToValueList();
                state.Prs = state.Prs.SetItem(id, new(id, pr.AccountID, pr.FirstTrackedAt)
                {
                    IsIssue = pr.IsIssue, IsDiscussion = pr.IsDiscussion, Category = pr.Category, Answered = pr.Answered, Watched = pr.Watched, LastWord = pr.LastWord,
                    Repo = pr.Repo, Number = 200 + i, Title = title, Url = pr.Url, AuthorLogin = pr.AuthorLogin,
                    Roles = pr.Roles, IsDraft = pr.IsDraft, Ci = pr.Ci, MergeState = pr.MergeState, ReviewDecision = pr.ReviewDecision, AutoMerge = pr.AutoMerge,
                    Checks = pr.Checks, Reviewers = pr.Reviewers, RequestedTeams = pr.RequestedTeams, HeadOID = pr.HeadOID, MyReview = pr.MyReview,
                    HeadRef = Branch(title), Events = events,
                    // Half of what can be read is read, so the list mixes both.
                    LastReadAt = i % 2 == 0 ? now : pr.LastReadAt, UpdatedAt = events.Count > 0 ? events[^1].At : now,
                });
            }
        });
        return store;
    }

    /// <summary>Main window, Activity: notified events, phone, activity-only and muted ones, a run, a launch, one pull request no longer tracked.</summary>
    private static ValueList<ActivityEntry> SampleActivity(Store store, DateTimeOffset now)
    {
        DateTimeOffset Ago(double minutes) => now.Plus(-minutes * 60);
        string Login(TrackedPR pr) => store.AccountOf(pr.AccountID)?.Login ?? "";
        ActivityEntry? Shown(double minutes, string prID, string eventID, ActivityEntry.Panels panel, ActivityEntry.Quiets? quiet = null, bool phone = false) =>
            store.Tracked.Prs.Find(prID) is { } pr && pr.Events.FirstOrDefault(x => x.Id == eventID) is { } e
                ? ActivityEntry.OfEvent(e, pr, Login(pr), panel, quiet, phone, UpdateRules.Everything, Ago(minutes)) : null;
        ActivityEntry? Ran(double minutes, string prID, Automation automation, EventKind e) =>
            store.Tracked.Prs.Find(prID) is { } pr ? ActivityEntry.OfRun(automation, pr, Login(pr), e, null, Ago(minutes)) : null;
        const ActivityEntry.Panels banner = ActivityEntry.Panels.Banner, alert = ActivityEntry.Panels.Alert, none = ActivityEntry.Panels.NotShown;

        var gone = new TrackedPR("PR_GONE", Personal.Id, now) { Repo = "octo-org/widgets", Number = 101, Title = "Drop the old config format", Url = new("https://github.com/octo-org/widgets/pull/101") };
        var merged = new PREvent("E0", gone.Id, EventKind.Merged, "alice", Ago(1560), "", null, false);
        var fixCI = new Automation("Fix failing CI", [EventKind.CiFailed], "{worktree_dir}");
        return new[]
        {
            ActivityEntry.OfEvent(merged, gone, Personal.Login, none, ActivityEntry.Quiets.ActivityOnly, true, UpdateRules.Everything, Ago(1560)),
            Shown(1500, "PR_7", "E10", none, ActivityEntry.Quiets.Own), Shown(240, "PR_1", "E1", none, ActivityEntry.Quiets.Own),
            Shown(180, "PR_5", "E8", none, ActivityEntry.Quiets.ActivityOnly), Ran(170, "PR_5", Automation.DefaultHandler(), EventKind.Comment),
            Shown(90, "PR_1", "E2", banner), Shown(40, "PR_2", "E4", alert, phone: true),
            Shown(30, "I_1", "E12", none, ActivityEntry.Quiets.ActivityOnly), Shown(25, "PR_9", "E19", alert),
            Shown(12, "PR_6", "E9", none, ActivityEntry.Quiets.Muted), Shown(8, "PR_15", "E25", alert),
            Shown(5, "PR_1", "E3", banner), Shown(3, "I_1", "E13", banner), Shown(2, "PR_2", "E5", alert, phone: true),
            Ran(1.5, "PR_2", fixCI, EventKind.CiFailed), Shown(1, "PR_3", "E6", alert, phone: true),
        }.OfType<ActivityEntry>().ToValueList();
    }

    /// <summary>"feature/add-retry-with-backoff": a made-up head branch from a title's first four words.</summary>
    internal static string Branch(string title) =>
        "feature/" + string.Join("-", new string(title.ToLowerInvariant().Select(x => char.IsLetterOrDigit(x) ? x : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(4));

    /// <summary>One banner (approved, mine), one alert (CI failed, mine), one review request (someone else's).</summary>
    internal static ValueList<PREvent> DemoEvents(Store store) => new[] { "PR_1", "PR_2", "PR_3" }.Select(x => store.Tracked.Prs.Find(x)?.Events[^1]).OfType<PREvent>().ToValueList();

    internal static ValueList<TrackedPR> SamplePrs(DateTimeOffset now)
    {
        DateTimeOffset Ago(double minutes) => now.Plus(-minutes * 60);
        TrackedPR Pr(string id, Account account, string repo, int number, string title, string author, ValueSet<Role> roles, Func<TrackedPR, TrackedPR> edit)
        {
            var pr = edit(new(id, account.Id, Ago(3000))
            {
                Repo = repo, Number = number, Title = title, Url = new($"https://github.com/{repo}/pull/{number}"), AuthorLogin = author, Roles = roles, MergeState = "CLEAN", LastReadAt = Ago(600),
            });
            return pr with { HeadRef = pr.IsPullRequest ? Branch(title) : null, UpdatedAt = pr.Events.Count > 0 ? pr.Events[^1].At : Ago(900) };
        }
        PREvent Event(string id, string prID, EventKind kind, string actor, double minutes, string summary, bool own = false) => new(id, prID, kind, actor, Ago(minutes), summary, null, own);
        static CheckSummary Check(string name, CIState state) => new(name, state, null);
        ReviewSummary Review(string login, string state, double minutes, string? commit = null) => new(login, state, Ago(minutes), false, commit);
        static ReviewSummary Asked(string login) => new(login, "", null, true);
        static Url Issue(string repo, int number) => new($"https://github.com/{repo}/issues/{number}");
        static Url Discussion(string repo, int number) => new($"https://github.com/{repo}/discussions/{number}");

        return
        [
            Pr("PR_1", Personal, "octo-org/widgets", 123, "Add retry with backoff to the sync worker", "dana", [Role.Author], x => x with
            {
                ReviewDecision = "APPROVED", Ci = CIState.Success,
                Checks = [Check("build", CIState.Success), Check("test (macos-14)", CIState.Success)],
                Reviewers = [Review("alice", "APPROVED", 5), Review("bob", "COMMENTED", 90)],
                Events =
                [
                    Event("E1", "PR_1", EventKind.NewCommits, "dana", 240, "", own: true), Event("E2", "PR_1", EventKind.ReviewCommented, "bob", 90, "left 2 comments"),
                    Event("E3", "PR_1", EventKind.ReviewApproved, "alice", 5, "Looks good, thanks for the tests."),
                ],
            }),
            Pr("PR_2", Personal, "octo-org/widgets", 128, "Fix flaky date parsing test on time zone change", "dana", [Role.Author], x => x with
            {
                ReviewDecision = "CHANGES_REQUESTED", Ci = CIState.Failure, MergeState = "BLOCKED",
                Checks = [Check("build", CIState.Success), Check("test (macos-14)", CIState.Failure)],
                Reviewers = [Review("carol", "CHANGES_REQUESTED", 40)],
                Events = [Event("E4", "PR_2", EventKind.ReviewChangesRequested, "carol", 40, "Please cover the DST edge case too."), Event("E5", "PR_2", EventKind.CiFailed, "CI", 2, "test (macos-14) failed")],
            }),
            Pr("PR_3", Work, "octo-org/gadgets", 57, "Bump build tools to 2.4", "carol", [Role.ReviewRequested], x => x with
            {
                ReviewDecision = "REVIEW_REQUIRED", Ci = CIState.Pending, MergeState = "BLOCKED", Checks = [Check("build", CIState.Pending)],
                Reviewers = [Asked("dana-work")], RequestedTeams = ["platform"], Events = [Event("E6", "PR_3", EventKind.ReviewRequested, "carol", 1, "")],
            }),
            Pr("PR_4", Personal, "octo-org/widgets", 131, "New settings layout", "dana", [Role.Author], x => x with
            {
                IsDraft = true, Ci = CIState.Pending, MergeState = "DRAFT", Events = [Event("E7", "PR_4", EventKind.ConvertedToDraft, "dana", 300, "", own: true)],
            }),
            Pr("PR_5", Work, "octo-org/docs", 12, "Clarify the install steps", "bob", [Role.Commenter], x => x with
            {
                ReviewDecision = "REVIEW_REQUIRED", Ci = CIState.Success, Events = [Event("E8", "PR_5", EventKind.Comment, "bob", 180, "Moved the Homebrew section up.")],
            }),
            Pr("PR_6", Work, "octo-org/playground", 49, "Cache parsed manifests between runs", "alice", [Role.Commenter], x => x with
            {
                Muted = true, MutedByRepo = true, Ci = CIState.Success, Events = [Event("E9", "PR_6", EventKind.Comment, "alice", 700, "Rebased on main.")],
            }),
            Pr("PR_7", Personal, "octo-org/widgets", 119, "Remove the legacy cache", "dana", [Role.Author], x => x with
            {
                State = PRState.Merged, ClosedAt = Ago(1500), ReviewDecision = "APPROVED", Ci = CIState.Success, Events = [Event("E10", "PR_7", EventKind.Merged, "dana", 1500, "", own: true)],
            }),
            Pr("PR_8", Work, "octo-org/docs", 15, "Fix typos in the FAQ", "erin", [Role.Reviewer], x => x with  // reviewed, nothing unread
            {
                ReviewDecision = "APPROVED", Ci = CIState.Success, HeadOID = "f00d001", MyReview = new("APPROVED", "f00d001", Ago(400)),
                Reviewers = [Review("dana-work", "APPROVED", 400, "f00d001")], Events = [Event("E11", "PR_8", EventKind.ReviewApproved, "dana-work", 400, "", own: true)],
            }),
            // One per remaining bucket: re-review after pushes, waiting on reviewers, on CI, on auto-merge, a team request, changes I requested, an unread
            // mention, an issue assigned to me, a hidden one.
            Pr("PR_9", Personal, "octo-org/widgets", 125, "Stream large uploads in chunks", "alice", [Role.Reviewer], x => x with
            {
                ReviewDecision = "CHANGES_REQUESTED", Ci = CIState.Success, HeadOID = "c0ffee2", MyReview = new("CHANGES_REQUESTED", "c0ffee1", Ago(1400)),
                Reviewers = [Review("dana", "CHANGES_REQUESTED", 1400, "c0ffee1")],
                Events =
                [
                    Event("E17", "PR_9", EventKind.ReviewChangesRequested, "dana", 1400, "The retry loop never gives up.", own: true),
                    Event("E18", "PR_9", EventKind.NewCommits, "alice", 300, "pushed c0ffee0"), Event("E19", "PR_9", EventKind.NewCommits, "alice", 25, "pushed c0ffee2"),
                ],
            }),
            Pr("PR_10", Personal, "octo-org/widgets", 130, "Show sync progress in the menu", "dana", [Role.Author], x => x with
            {
                ReviewDecision = "REVIEW_REQUIRED", Ci = CIState.Success, MergeState = "BLOCKED", Reviewers = [Asked("alice"), Asked("bob")],
                Events = [Event("E20", "PR_10", EventKind.NewCommits, "dana", 2800, "", own: true)],
            }),
            Pr("PR_11", Work, "octo-org/gadgets", 63, "Retry flaky uploads once", "dana-work", [Role.Author], x => x with
            {
                ReviewDecision = "APPROVED", Ci = CIState.Pending, MergeState = "BLOCKED", Reviewers = [Review("carol", "APPROVED", 120)],
                Events = [Event("E21", "PR_11", EventKind.ReviewApproved, "carol", 120, "")], LastReadAt = Ago(60),
            }),
            Pr("PR_12", Personal, "octo-org/widgets", 127, "Bump dependencies", "dana", [Role.Author], x => x with
            {
                ReviewDecision = "APPROVED", Ci = CIState.Pending, AutoMerge = true, Events = [Event("E22", "PR_12", EventKind.ReviewApproved, "bob", 1000, "")],
            }),
            Pr("PR_13", Work, "octo-org/docs", 18, "Rewrite the billing page copy", "erin", [Role.TeamReviewRequested], x => x with
            {
                ReviewDecision = "REVIEW_REQUIRED", Ci = CIState.Success, RequestedTeams = ["docs-team"], Events = [Event("E23", "PR_13", EventKind.ReviewRequested, "erin", 700, "via team docs-team")],
            }),
            Pr("PR_14", Personal, "octo-org/widgets", 121, "Add search filters", "bob", [Role.Reviewer], x => x with
            {
                ReviewDecision = "CHANGES_REQUESTED", Ci = CIState.Success, HeadOID = "beef001", MyReview = new("CHANGES_REQUESTED", "beef001", Ago(2000)),
                Reviewers = [Review("dana", "CHANGES_REQUESTED", 2000, "beef001")], Events = [Event("E24", "PR_14", EventKind.ReviewChangesRequested, "dana", 2000, "", own: true)],
            }),
            Pr("PR_15", Work, "octo-org/gadgets", 52, "Plan the 3.0 release", "carol", [Role.Commenter, Role.Mentioned], x => x with
            {
                Ci = CIState.Success, Events = [Event("E25", "PR_15", EventKind.Mentioned, "carol", 8, "@dana-work can you check the migration notes?")],
            }),
            Pr("PR_16", Personal, "octo-org/widgets", 110, "Experiment: new icon set", "erin", [Role.Commenter], x => x with
            {
                Hidden = true, Events = [Event("E26", "PR_16", EventKind.Comment, "erin", 2500, "Parking this for now.")],
            }),
            // Issues: mine with an unread comment (needs me), one assigned and completed, one closed as not planned.
            Pr("I_1", Personal, "octo-org/widgets", 134, "Crash when the sync folder is renamed", "dana", [Role.Author], x => x with
            {
                IsIssue = true, Url = Issue("octo-org/widgets", 134), MergeState = "",
                Events = [Event("E12", "I_1", EventKind.Labeled, "alice", 30, "added bug"), Event("E13", "I_1", EventKind.Comment, "erin", 3, "Same here on macOS 14.6, logs attached.")],
            }),
            Pr("I_2", Work, "octo-org/gadgets", 61, "Upload stalls on slow networks", "carol", [Role.Assigned], x => x with
            {
                IsIssue = true, Url = Issue("octo-org/gadgets", 61), MergeState = "", State = PRState.Closed, StateReason = "COMPLETED", ClosedAt = Ago(240),
                Events = [Event("E14", "I_2", EventKind.Assigned, "carol", 2000, ""), Event("E15", "I_2", EventKind.Closed, "carol", 240, "as completed")],
            }),
            Pr("I_4", Work, "octo-org/gadgets", 66, "Document the retry settings", "carol", [Role.Assigned], x => x with
            {
                IsIssue = true, Url = Issue("octo-org/gadgets", 66), MergeState = "", Events = [Event("E27", "I_4", EventKind.Assigned, "carol", 1200, "")],
            }),
            // Issues in a watched repository: a new one to triage, one already read.
            Pr("I_5", Personal, "octo-org/widgets", 140, "Crash when the list is empty", "dave", [], x => x with
            {
                IsIssue = true, Watched = true, Url = Issue("octo-org/widgets", 140), MergeState = "",
                Events = [Event("E28", "I_5", EventKind.IssueOpened, "dave", 6, "The app crashes on launch when the widget list is empty.")],
            }),
            Pr("I_6", Personal, "octo-org/widgets", 128, "Support custom date formats", "dave", [], x => x with
            {
                IsIssue = true, Watched = true, Url = Issue("octo-org/widgets", 128), MergeState = "", Events = [Event("E29", "I_6", EventKind.IssueOpened, "dave", 2600, "Dates always use the system format.")],
                LastWord = new("dave", Ago(2600), true, Ago(2600)),  // read, still unanswered
            }),
            Pr("I_3", Work, "octo-org/docs", 20, "Add a dark mode screenshot to the README", "erin", [Role.Commenter], x => x with
            {
                IsIssue = true, Url = Issue("octo-org/docs", 20), MergeState = "", State = PRState.Closed, StateReason = "NOT_PLANNED", ClosedAt = Ago(900),
                Events = [Event("E16", "I_3", EventKind.Closed, "bob", 900, "as not planned")],
            }),
            // Discussions: my question with a new reply, a new one in a watched repository, an answered one I take part in.
            Pr("D_1", Personal, "octo-org/widgets", 142, "How do I sync only one folder?", "dana", [Role.Author], x => x with
            {
                IsDiscussion = true, Category = "Q&A", Answered = false, Url = Discussion("octo-org/widgets", 142), MergeState = "", LastWord = new("alice", Ago(12), true, Ago(12)),
                Events = [Event("reply:E30", "D_1", EventKind.Comment, "alice", 12, "Add the folder under Include, then turn Sync All off.")],
            }),
            Pr("D_2", Personal, "octo-org/widgets", 143, "Show the sync queue in the menu bar", "bob", [], x => x with
            {
                IsDiscussion = true, Category = "Ideas", Watched = true, Url = Discussion("octo-org/widgets", 143), MergeState = "",
                Events = [Event("E31", "D_2", EventKind.DiscussionOpened, "bob", 45, "A small list of what is still uploading would help.")],
            }),
            Pr("D_3", Work, "octo-org/docs", 21, "Which Swift version builds the examples?", "erin", [Role.Commenter], x => x with
            {
                IsDiscussion = true, Category = "Q&A", Answered = true, Watched = true, Url = Discussion("octo-org/docs", 21), MergeState = "",
                Events = [Event("E32", "D_3", EventKind.Answered, "erin", 1300, "")],
            }),
        ];
    }

    // MARK: Pop-ups

    private static PanelModel Group(DateTimeOffset now, IEnumerable<PanelModel> rows) =>
        new(new(NotificationPanels.GroupID, Personal.Id, now), [], true, null) { Style = AlertStyle.Digest, Rows = rows.ToValueList() };

    /// <summary>A made-up burst for the group's Preview and the pictures: `count` items (at most 6), newest first. (Swift's `sampleDigest`.)</summary>
    internal static PanelModel SampleGroup(DateTimeOffset now, int count = 6)
    {
        (PopupCase Case, string Repo, int Number, string Title, double Minutes)[] items =
        [
            (PopupCase.Review, "acme/api", 214, "Add rate limits to the export endpoint", 0), (PopupCase.Fix, "acme/web", 88, "Cache the avatar images", 1),
            (PopupCase.Direct, "acme/cli", 131, "Retry uploads on timeout", 4), (PopupCase.Ready, "acme/docs", 57, "Explain the new rate limits", 9),
            (PopupCase.Update, "acme/web", 92, "Lock the session on sleep", 15), (PopupCase.Comments, "acme/api", 40, "Log slow queries", 22),
        ];
        return Group(now, items.Take(count).Select(x =>
        {
            var row = Sample(x.Case, now, $"SAMPLE-{x.Number}");
            row.Pr = row.Pr with { Repo = x.Repo, Number = x.Number, Title = x.Title, HeadRef = Branch(x.Title) };
            row.Events = row.Events.Select(e => e with { At = now.Plus(-x.Minutes * 60) }).ToValueList();
            return row;
        }));
    }

    /// <summary>A made-up notification of each case for Settings, Pop-ups' Preview and the pictures. Fixed, public-clean data; never saved, its buttons do nothing.</summary>
    internal static PanelModel Sample(PopupCase one, DateTimeOffset now, string id = "SAMPLE")
    {
        var pr = new TrackedPR(id, Personal.Id, now)
        {
            Repo = "acme/api", Number = 214, Title = "Add rate limits to the export endpoint", Url = new("https://example.com/acme/api/pull/214"), AuthorLogin = "dana", Roles = [Role.Author], MergeState = "CLEAN",
            HeadRef = "feature/export-rate-limits",
        };
        ValueList<PREvent> Event(EventKind kind, string actor, string summary = "") => [new($"SAMPLE-{one.Raw()}", id, kind, actor, now, summary, null, false)];
        static PanelAction Button(int number, string title) => new(new Guid(number, 0, 0, new byte[8]), title, new($"sample|{title}", () => { }));
        ValueList<PREvent> events = [];
        ValueList<PanelAction> actions = [];
        switch (one)
        {
            case PopupCase.Review:
                (pr, events) = (pr with { AuthorLogin = "riley", Roles = [Role.ReviewRequested] }, Event(EventKind.ReviewRequested, "riley"));
                break;
            case PopupCase.Fix:
                (pr, events) = (pr with { ReviewDecision = "CHANGES_REQUESTED" }, Event(EventKind.ReviewChangesRequested, "sam", "Handle the expired session case too."));
                break;
            case PopupCase.Direct:
                (pr, events) = (pr with { AuthorLogin = "riley", Roles = [Role.Commenter] }, Event(EventKind.Mentioned, "jordan", "@dana can you check the retry limit here?"));
                break;
            case PopupCase.Ready:
                (pr, events) = (pr with { ReviewDecision = "APPROVED", Ci = CIState.Success }, Event(EventKind.ReviewApproved, "jordan", "Looks good."));
                break;
            case PopupCase.Comments:
                events = Event(EventKind.Comment, "sam", "One nit on the error message.");
                break;
            case PopupCase.Update:
                (pr, events) = (pr with { Ci = CIState.Success }, Event(EventKind.CiPassed, "CI"));
                actions = [Button(1, "Run Deploy Preview") with { Quiet = new("sample|quiet", () => { }) }];
                break;
            default:
                actions = [Button(2, "Notification Settings")];
                break;
        }
        return new(pr, events, true, "@dana", actions)
        {
            Me = "dana", Note = one == PopupCase.Note ? ("Example message", "PullPing's own messages look like this, for example when an automation changed.") : null,
        };
    }

    /// <summary>
    /// One pop-up per kind of text, for the pictures: a bot's markdown mention, a review-comment mention, review requested, re-review, changes requested, CI
    /// failed, conflicts, ready to merge, a new issue, three updates in one pop-up, a snoozed one back, and a message.
    /// </summary>
    internal static ValueList<(string Name, PanelModel Model)> TextScenarios(DateTimeOffset now)
    {
        DateTimeOffset Ago(double minutes) => now.Plus(-minutes * 60);
        (string Name, PanelModel Model) Model(string name, int number, string title, string? branch, ValueList<PREvent> events, string author = "riley", ValueSet<Role>? roles = null,
            Func<TrackedPR, TrackedPR>? edit = null)
        {
            var pr = new TrackedPR($"TEXT-{name}", Personal.Id, Ago(3000))
            {
                Repo = "acme/api", Number = number, Title = title, HeadRef = branch, AuthorLogin = author, Roles = roles ?? [Role.Commenter], Url = new($"https://example.com/acme/api/pull/{number}"), MergeState = "CLEAN",
                Checks = Enumerable.Range(1, 9).Select(x => new CheckSummary($"check-{x}", CIState.Success, null)).ToValueList(), Ci = CIState.Success,
            };
            return (name, new(edit?.Invoke(pr) ?? pr, events.Select(x => x with { PrID = pr.Id }).ToValueList(), true, null) { Me = "dana" });
        }
        PREvent Event(string id, EventKind kind, string actor, double minutes, string summary = "", string? body = null, string? path = null) =>
            new(id, "", kind, actor, Ago(minutes), summary, null, false) { Excerpt = body is null ? null : PopupText.Excerpt(body, "dana"), Path = path };
        const string botBody = "**Claude finished @dana's task in 18s** —— [View job](https://example.com/acme/api/actions/runs/1)\n\n---\n### Summary\n"
            + "Added `RateLimiter` and a migration for `export_limits`.\n\n@dana the migration touches live data — needs your OK before merge.";
        const string review = "@dana is this the retry policy we agreed for the sync? I think we said max 5 with jitter\n(+2 more)";
        ValueSet<Role> mine = [Role.Author];
        var snoozed = Model("snoozed", 230, "Retry the sync forever on 429?", "fix/sync-retry", [Event("mention:R2", EventKind.Mentioned, "sam", 62, "src/sync/job.go: @dana is this…", review, "src/sync/job.go")]);
        snoozed.Model.SnoozedAt = Ago(60);
        return
        [
            Model("mention-bot", 214, "Retry flaky uploads with backoff", "fix/upload-retry", [Event("C1", EventKind.Mentioned, "claude", 2, "**Claude finished @dana's task in 18s** —— [View job](…)", botBody)]),
            Model("mention-review", 230, "Retry the sync forever on 429?", "fix/sync-retry", [Event("mention:R1", EventKind.Mentioned, "sam", 6, "src/sync/job.go: @dana is this…", review, "src/sync/job.go")]),
            Model("review-requested", 812, "Add dark mode to the settings page", "feat/settings-dark-mode", [Event("rr:1", EventKind.ReviewRequested, "riley", 0)], roles: [Role.ReviewRequested], edit: x => x with { Ci = CIState.Pending }),
            Model("re-review", 250, "Cache parsed config between runs", "feat/config-cache", [Event("head:9f2c1ab", EventKind.NewCommits, "riley", 15, "pushed 9f2c1ab")], roles: [Role.Reviewer],
                edit: x => x with { HeadOID = "9f2c1ab", MyReview = new("CHANGES_REQUESTED", "1111111", Ago(2 * 1440)) }),
            Model("changes-requested", 25, "Pop-ups: show repo, branch and what a mention says", "feat/popup-clarity",
                [Event("R3", EventKind.ReviewChangesRequested, "jordan", 3, "**Please split the migration**…", "**Please split the migration** into its own PR — it touches live data and I want it reviewed separately.")],
                "dana", mine, x => x with { ReviewDecision = "CHANGES_REQUESTED" }),
            Model("ci-failed", 290, "Batch the sync requests", "feature/sync-batches", [Event("ci:a:failure", EventKind.CiFailed, "CI", 0, "build, lint, test-unit, test-ui, docs")], "dana", mine, x => x with
            {
                Ci = CIState.Failure,
                Checks =
                [
                    .. new[] { "build", "lint", "test-unit", "test-ui", "docs" }.Select(y => new CheckSummary(y, CIState.Failure, null)),
                    .. Enumerable.Range(1, 4).Select(y => new CheckSummary($"shard-{y}", CIState.Success, null)),
                ],
            }),
            Model("conflicts", 290, "Batch the sync requests", "feature/sync-batches", [Event("conflict:a", EventKind.Conflicts, "CI", 4, "conflicts with the base branch")], "dana", mine, x => x with { MergeState = "DIRTY" }),
            Model("ready", 61, "Group block: fix height when 2 rows open", "fix/group-height", [Event("ready:a", EventKind.ReadyToMerge, "CI", 0)], "dana", mine,
                x => x with { ReviewDecision = "APPROVED", Reviewers = [new("jordan", "APPROVED", Ago(5), false)] }),
            Model("issue", 88, "Hidden rows come back after waking from sleep on a second display", null,
                [Event("opened:I", EventKind.IssueOpened, "sam", 60, "### Describe the bug",
                    "### Describe the bug\nAfter waking from sleep with an external display connected, every hidden row shows again until I toggle twice.\n\n**Version:** 1.8.1")],
                "sam", [], x => x with { IsIssue = true, Watched = true }),
            Model("coalesced", 214, "Retry flaky uploads with backoff", "fix/upload-retry",
            [
                Event("head:4e1d0aa", EventKind.NewCommits, "riley", 3, "pushed 4e1d0aa"),
                Event("C2", EventKind.Mentioned, "jordan", 2, "@dana can you OK the migration?", "@dana can you OK the migration? It runs on live data tonight."), Event("ci:b:success", EventKind.CiPassed, "CI", 1),
            ]),
            snoozed,
            ("note", Sample(PopupCase.Note, now, "note:x")),
        ];
    }

    /// <summary>The group of the pictures: seven items, newest first. The Mac's picture has the first row open and the others closed.</summary>
    internal static PanelModel TextGroup(DateTimeOffset now)
    {
        var all = TextScenarios(now).ToDictionary(x => x.Name, x => x.Model);
        return Group(now, new[] { "mention-bot", "mention-review", "review-requested", "changes-requested", "ci-failed", "issue", "ready" }.Select(x => all[x]));
    }
}
