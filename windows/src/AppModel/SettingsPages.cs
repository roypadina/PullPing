namespace PullPing;

/// <summary>
/// What the settings pages say that is not in Core: the pages, and per page its groups' help texts and choices. Rules and limits are in `RuleText` and
/// `LimitText`. A choice is a pair of the value and its words. Groups keep the Mac's titles: `IWindows.ShowSettings(page, group)` names them.
/// </summary>
internal static class SettingsPages
{
    internal const string Accounts = "Accounts", Repositories = "Repositories", Notifications = "Notifications", Popups = "Pop-ups", Tray = "System Tray", Phone = "Phone", Automations = "Automations",
        Rules = "Rules", ShortcutKeys = "Shortcuts", General = "General";

    internal static readonly ValueList<(string Title, string Glyph)> All =
    [
        (Accounts, Glyphs.People), (Repositories, Glyphs.Folder), (Notifications, Glyphs.Bell), (Popups, Glyphs.Picture), (Tray, Glyphs.Up), (Phone, Glyphs.Send), (Automations, Glyphs.Run), (Rules, Glyphs.File),
        (ShortcutKeys, Glyphs.Keyboard), (General, Glyphs.Gear),
    ];
}

/// <summary>Settings, Accounts, and Add Account.</summary>
internal static class AccountText
{
    internal const string Help = "Tokens are stored on this PC, encrypted for your Windows user.", None = "No accounts yet.", AddTip = "Sign in with GitHub or a token";
    internal const string LabelHint = "Work", RemoveTip = "Delete its token and take its pull requests off the list";
    internal const string RemoveText = "Its token is deleted and its pull requests leave the list. This can't be undone.";
    internal static string RemoveTitle(Account account) => $"Remove {account.DisplayName}?";
    internal static string EnabledTip(Account account) => account.Enabled ? "Checking this account" : "Not checking this account";
    internal static string StatusWord(Account account, AccountStatus? status) => !account.Enabled ? "Off" : status?.Word ?? "Not checked yet";
    internal static string StatusGlyph(Account account, AccountStatus? status) =>
        !account.Enabled || status is null ? Glyphs.Clock : status.IsError ? Glyphs.Warning : status.Case == StatusCase.Offline ? Glyphs.Offline : Glyphs.Check;

    /// <summary>Where the read-only GitHub App is installed. Sign-in works without that, but private repositories would just be missing.</summary>
    /// <param name="installed">null: not known.</param>
    internal static (string Text, bool Problem, string Button) Installed(IReadOnlyList<GitHubClient.Installation>? installed)
    {
        static string List(IEnumerable<string> owners) => owners.ToList() switch
        {
            [] => "", [var one] => one, [var one, var two] => $"{one} and {two}", var many => $"{string.Join(", ", many.SkipLast(1))}, and {many[^1]}",
        };
        var button = installed is { Count: 0 } ? "Install…" : "Repositories…";
        if (installed is not null && installed.All(x => x.Suspended))
            return (installed.Count == 0
                ? "Not installed on GitHub yet, so private repositories are missing. Install it on your account or organization; an organization owner may have to approve it."
                : $"Suspended on GitHub for {List(installed.Select(x => x.Owner))}, so private repositories are missing. Unsuspend it there.", true, button);
        var owners = List((installed ?? []).Where(x => !x.Suspended).Select(x => x.Owner));
        return ($"Read-only{(owners.Length == 0 ? "" : $" · installed on {owners}")}", false, button);
    }
    internal const string InstallTip = "Choose on GitHub what PullPing may read";

    internal static readonly ValueList<(AuthKind Value, string Words)> Methods = [(AuthKind.Pat, "Personal Access Token"), (AuthKind.Oauth, "Sign in with GitHub")];
    internal static readonly ValueList<(bool Value, string Words)> Access = [(false, "Read and Write"), (true, "Read-Only")];
    internal const string TokenHint = "Personal access token", VerifyTip = "Ask GitHub whose token this is";
    internal const string ClassicTitle = "Classic token:", ClassicHelp = "scopes repo (private repositories) and read:org (team review requests). Public repositories only: public_repo. Organizations with SAML SSO: click \"Configure SSO\" on the token and authorize each organization.";
    internal const string FineTitle = "Fine-grained token:", FineHelp = "Resource owner = your user or the organization (one token per organization); Repository access = All repositories (or select); Permissions: Pull requests: Read, Issues: Read, Discussions: Read (discussions), Commit statuses: Read, Checks: Read, Actions: Read (which run replaced a cancelled check; Metadata: Read is implied). Organizations may require admin approval; until approved the token sees only public data. CI status may be incomplete with fine-grained tokens (GitHub lists the Checks API as a gap); use a classic token when CI matters.";
    internal static string AccessHelp(bool readOnly) => readOnly
        ? "PullPing can read pull requests with their diffs, issues, discussions and checks, but not the rest of your code, and can't change anything. You choose the repositories by installing PullPing's GitHub App on your account or organization. Reviews and replies drafted by your agent can't be posted with this sign-in."
        : "Organizations that restrict OAuth apps block this token until an owner approves PullPing. Use a personal access token if a repository stays invisible.";
    internal const string SignInTip = "Get a code to approve on github.com", CopyCode = "Copy Code and Open GitHub", CopyCodeTip = "Paste the code on the page that opens", Waiting = "Waiting for approval…", Verifying = "Verifying…";
    internal const string CancelTip = "Close without adding (Esc)", AddButtonTip = "Add this account (Enter)";
    internal static string SignedIn(Viewer viewer) => $"Signed in as @{viewer.Login}";
    internal static string Scopes(Viewer viewer) => viewer.Scopes is { } scopes ? $"Scopes: {(scopes.Count == 0 ? "none" : string.Join(", ", scopes))}" : "Fine-grained or GitHub App token (GitHub lists no scopes)";
    /// <summary>null: not added yet.</summary>
    internal static string? Existing(Viewer viewer, IReadOnlyList<Account> accounts) =>
        accounts.FirstOrDefault(x => x.Login.Equals(viewer.Login, StringComparison.OrdinalIgnoreCase)) is { } old ? $"Already added as {(old.Label.Length == 0 ? $"@{old.Login}" : old.Label)}; this adds a second token." : null;
}

/// <summary>Settings, Repositories: the words, and what each control changes. Pure; the page puts the result into `Store.Settings`.</summary>
internal static class RepositoryText
{
    internal const string WatchTitle = "What to Watch", WatchHelp = "Every open one in the repositories below, with one notification when someone opens a new one. What you are part of is tracked anywhere: your pull requests always, your issues with Track Issues. Watched pull requests and discussions you have no part in never need you, and rules and Handle with Agent leave them alone unless you tick them under Applies to. A fine-grained token needs “Discussions: Read”.";
    internal const string WatchedTitle = "Watched Repositories", WatchedHelp = "New Items tells you when someone opens something. Everything also tells you what other people do on it later: the events ticked under Settings › Notifications › Updates, or the repository's own list under Events. Bots stay quiet. A repository's own entry wins over owner/*, and both win over My Repositories. To watch only some of your own, exclude the rest.";
    internal const string Mine = "My Repositories", AddHint = "owner/name or owner/*", AddTip = "Watch this repository (Enter)", ExcludedHint = "owner/name", EventsTip = "Choose what Everything tells you here";
    internal const string OthersTitle = "Other Repositories with Their Own Events";
    internal const string MutedTitle = "Muted Repositories", MutedNone = "No Muted Repositories", MutedHelp = "Pull requests and issues in a muted repository stay listed, but never notify, never count and never start automations on their own, new ones included. To mute one, right-click a pull request or issue and choose Mute owner/name. Undo (Ctrl+Z) reverses it.";
    internal static readonly ValueList<(bool Value, string Words)> Levels = [(false, "New Items"), (true, "Everything")];
    internal static readonly ValueList<(bool Value, string Words)> Lists = [(false, "As in Settings › Notifications › Updates"), (true, "Its own list")];

    internal static string NotAdded(IReadOnlyList<string> rejected) =>
        rejected.Count == 0 ? "" : $"Not added: {string.Join(", ", rejected)}. Use owner/name, or owner/* for every repository of an owner (at most {IssueWatch.MaxRepos}).";
    internal static string NotExcluded(IReadOnlyList<string> rejected) => rejected.Count == 0 ? "" : $"Not excluded: {string.Join(", ", rejected)}. Use owner/name (at most {IssueWatch.MaxRepos}).";

    internal static bool NothingTracked(AppSettings s) => !s.TrackIssues && !s.TrackPullRequests && !s.TrackDiscussions;
    /// <summary>My repositories have no entry of their own: an account's are `login/*`.</summary>
    internal static ValueList<string> MinePatterns(IReadOnlyList<Account> accounts) => accounts.Select(x => x.Login.ToLowerInvariant() + "/*").ToValueList();
    /// <summary>Lists for repositories without a row: set with `pullping`, or left from an entry that was removed. They still count.</summary>
    internal static ValueList<string> Others(AppSettings s, IReadOnlyList<Account> accounts) =>
        s.UpdateKindsByRepo.Keys.Except(s.WatchedIssueRepos).Except(MinePatterns(accounts)).Order(StringComparer.Ordinal).ToValueList();

    internal static AppSettings WithEverything(AppSettings s, string repo, bool on) => s with { EverythingRepos = on ? s.EverythingRepos.RemoveAll(x => x == repo).Add(repo) : s.EverythingRepos.RemoveAll(x => x == repo) };
    internal static AppSettings Without(AppSettings s, string repo) => WithEverything(s, repo, false) with { WatchedIssueRepos = s.WatchedIssueRepos.RemoveAll(x => x == repo) };
    /// <summary>What was typed into Add Repository. Unchanged settings: nothing to refresh.</summary>
    internal static (AppSettings Settings, ValueList<string> Rejected) Adding(AppSettings s, string typed)
    {
        if (Text.TrimSpaces(typed).Length == 0) return (s, []);
        var (patterns, rejected) = IssueWatch.Parse(string.Join(",", [.. s.WatchedIssueRepos, typed]));
        return (s with { WatchedIssueRepos = patterns }, rejected);
    }
    internal static string ExcludedText(AppSettings s) => string.Join(", ", s.ExcludedIssueRepos);
    internal static (AppSettings Settings, ValueList<string> Rejected) Excluding(AppSettings s, string typed)
    {
        var (patterns, rejected) = IssueWatch.Parse(typed, wildcards: false);
        return (s with { ExcludedIssueRepos = patterns }, rejected);
    }

    /// <param name="patterns">More than one: My Repositories with several accounts, changed together.</param>
    internal static bool HasOwnEvents(AppSettings s, IReadOnlyList<string> patterns) => patterns.Any(s.UpdateKindsByRepo.ContainsKey);
    internal static string EventsTitle(AppSettings s, IReadOnlyList<string> patterns) => HasOwnEvents(s, patterns) ? "Own Events…" : "Events…";
    /// <summary>Its own list starts as what applies now, so choosing it changes nothing by itself.</summary>
    internal static AppSettings WithOwnEvents(AppSettings s, IReadOnlyList<string> patterns, bool on) => s with
    {
        UpdateKindsByRepo = patterns.Aggregate(s.UpdateKindsByRepo, (all, x) => on ? all.ContainsKey(x) ? all : all.SetItem(x, s.Updates.KindsFor(x)) : all.Remove(x)),
    };
    /// <summary>A checkbox of the list; null = some of its kinds.</summary>
    internal static bool? Ticked(AppSettings s, IReadOnlyList<string> patterns, UpdateGroup group) => SettingsChoices.Mixed(patterns.SelectMany(x => group.Kinds.Select(s.Updates.KindsFor(x).Contains)));
    internal static AppSettings WithTicked(AppSettings s, IReadOnlyList<string> patterns, UpdateGroup group, bool on) => s with
    {
        UpdateKindsByRepo = patterns.Aggregate(s.UpdateKindsByRepo, (all, x) => all.SetItem(x, on ? s.Updates.KindsFor(x).Union(group.Kinds) : s.Updates.KindsFor(x).Except(group.Kinds))),
    };
}

/// <summary>Settings, Notifications, Pop-ups, System Tray, Phone and General: words and choices.</summary>
internal static class SettingsChoices
{
    /// <summary>All on = true, none = false, some = null.</summary>
    internal static bool? Mixed(IEnumerable<bool> all)
    {
        var values = all.Distinct().ToList();
        return values.Count == 1 ? values[0] : null;
    }

    // Notifications
    internal static string NotificationsHelp(bool on) => on ? "" : "Notifications are off: no panels and no reminders. The system tray count still updates.";
    internal static readonly ValueList<(int Value, string Words)> AutoHide = AppSettings.AutoHideOptions.Select(x => (x, $"{x} seconds")).ToValueList();
    internal const string ReasonsTitle = "Notify Me When", ReasonsHelp = "A notification means something needs you, or is an Update: nobody waits for you, but you should know, such as someone else merging or closing your pull request or issue. Everything else is listed in Activity without a notification. A banner hides after a few seconds; an alert stays until you act on it.";
    internal static readonly ValueList<(NotificationStyle Value, string Words)> Styles = [(NotificationStyle.Off, "Off"), (NotificationStyle.Banner, "Banner"), (NotificationStyle.Alert, "Alert")];
    /// <summary>The checklist below can't be changed.</summary>
    internal static bool UpdatesOff(AppSettings s) => !s.NotificationsEnabled || s.NeedStyle(NeedReason.Update) == NotificationStyle.Off;
    internal static string UpdatesHelp(AppSettings s) => (UpdatesOff(s) ? "Off: turn notifications on and set Updates under Notify Me When to Banner or Alert to choose. " : "")
        + "These events alert as Updates on your own pull requests, issues and discussions, and on everything in repositories set to Everything in Settings › Repositories, where a repository can also have a list of its own. New pull requests and New discussions are about every repository you watch. Comments and reviews on your own items come as New comments instead.";
    internal static bool? Ticked(AppSettings s, UpdateGroup group) => Mixed(group.Kinds.Select(s.UpdateKinds.Contains));
    internal static AppSettings WithTicked(AppSettings s, UpdateGroup group, bool on) => s with { UpdateKinds = on ? s.UpdateKinds.Union(group.Kinds) : s.UpdateKinds.Except(group.Kinds) };
    internal const string ReplyTitle = "Waiting for My Reply", ReplyHelp = "Lists an issue in your repositories that a bot opened and nobody answered, such as a bug report an app filed.";
    internal const string RemindersTitle = "Review Reminders", RemindersHelp = "For reviews and re-reviews asked of you (team requests while their notification is on). Repeats until you review, the request is removed, or the pull request is merged or closed.";
    internal static readonly ValueList<(int Value, string Words)> Reminders = AppSettings.ReminderOptions.Select(x => (x, x == 0 ? "Off" : $"{x} minutes")).ToValueList();

    // Pop-ups
    internal const string PopupsTitle = "Pop-up Style", PopupsHelp = "Island is a card in PullPing's sky colours, always open; Hairline is the same card without them; Capsule is a one-line pill that opens when you point at it, and its pin keeps it open. Notifications with a Run button and PullPing's own messages open fully. A change applies to the next notification.";
    internal static readonly ValueList<(AlertStyle Value, string Words)> PopupStyles = [(AlertStyle.Hairline, "Hairline"), (AlertStyle.Capsule, "Capsule"), (AlertStyle.Island, "Island")];
    internal const string GroupLabel = "Updates in a group", GroupHelp = "Two or more notifications at once share one card, newest first, up to five; the rest wait in the window. Click a row to open it and see its buttons. Fixes, Run offers and PullPing's own messages start open. While you point at the card, new notifications wait.";
    internal static readonly ValueList<(GroupRows Value, string Words)> Groups = [(GroupRows.ClickToExpand, "Click to expand"), (GroupRows.AlwaysExpanded, "Always expanded")];
    internal static string PreviewTip(PopupCase one) => $"Show an example {one.Label.ToLowerInvariant()} notification in this style";
    internal const string PreviewGroupTip = "Show an example group of notifications", RestoreTip = "Every style and the group as PullPing came";
    internal static AppSettings WithDefaultPopups(AppSettings s) => s with { AlertStyles = [], GroupRows = GroupRows.ClickToExpand };
    internal static bool HasDefaultPopups(AppSettings s) => s.GroupRows == GroupRows.ClickToExpand && RawValue.All<PopupCase>().All(x => s.AlertStyleFor(x) == x.DefaultStyle);

    // System Tray
    internal const string TrayHelp = "Icon missing? Windows may keep it behind the ^ in the taskbar: drag it out, or turn it on in the taskbar settings. Opening PullPing again shows the window.";
    internal const string ShowIcon = "Show in the System Tray", CountLabel = "System tray count";
    internal static readonly ValueList<(BadgeMode Value, string Words)> Badges = [(BadgeMode.NeedsMe, "Pull requests that need me"), (BadgeMode.AllUnread, "All unread"), (BadgeMode.Off, "Off")];
    internal static string DotHelp(AppSettings s) => s.BadgeMode == BadgeMode.AllUnread ? "The count already shows unread" : "";
    internal const string CountTitle = "Count in the System Tray", CountHelp = "Each pull request or issue counts once. Muted, dismissed, merged and closed ones never count. A dot marks new activity you have not opened yet. Reminders you set always count.";
    internal static AppSettings WithCounted(AppSettings s, NeedReason reason, bool on) => s with { BadgeReasons = on ? s.BadgeReasons.Add(reason) : s.BadgeReasons.Remove(reason) };

    // Phone
    internal const string NtfyHelp = "Subscribe to the same topic in the ntfy phone app. Keep the topic private: anyone who knows it can read it. The access token (for a protected server) and the fallback topic URL (used when the server can't be reached) are kept encrypted on this PC.";
    internal const string TopicHint = "Empty = phone notifications off", FallbackHint = "https://ntfy.sh/…", TestTip = "Sends one message to the topic", TestSent = "Sent. Check your phone.", TestFailed = "Couldn't send. Check the server, topic and token, then try again.";
    internal static string PhoneHelp(AppSettings s) => !s.NotificationsEnabled ? "Notifications are off in Settings › Notifications, so nothing is sent."
        : s.NtfyTopic.Length == 0 ? "Add a topic to choose what goes to your phone."
        : "Mine: pull requests, issues and discussions you opened. Others: ones you review, are assigned to, are mentioned in or comment on. Sent whatever the desktop style, except for your own actions and muted, snoozed or paused ones. Review reminders follow Review requested.";
    internal static readonly ValueList<EventKind> PhoneKinds = RawValue.All<EventKind>().RemoveAll(x => x == EventKind.ReviewReminder);
    internal static AppSettings WithPhone(AppSettings s, EventKind kind, bool mine, bool on)
    {
        ValueSet<EventKind> Set(ValueSet<EventKind> all) => on ? all.Add(kind) : all.Remove(kind);
        return mine ? s with { PhoneMine = Set(s.PhoneMine) } : s with { PhoneOthers = Set(s.PhoneOthers) };
    }

    // General
    internal static readonly ValueList<(int Value, string Words)> Polls = AppSettings.PollIntervalOptions.Select(x => (x, x == 1 ? "1 minute" : $"{x} minutes")).ToValueList();
    internal const string InboxHelp = "Unified lists all accounts together, then each account. Per account lists each account on its own. Selecting a pull request in the window marks it read; with Never, use Mark as Read (Ctrl+Shift+U).";
    internal static readonly ValueList<(InboxLayout Value, string Words)> Layouts = [(InboxLayout.Unified, "Unified"), (InboxLayout.PerAccount, "Per account")];
    internal static readonly ValueList<(int Value, string Words)> MarkRead =
        AppSettings.MarkReadOptions.Select(x => (x, x < 0 ? "Never" : x == 0 ? "Immediately" : x == 1 ? "After 1 second" : $"After {x} seconds")).ToValueList();
    internal const string TrackingHelp = "Activity, in the window's sidebar, lists every event and run, at most 5000.";
    internal static readonly ValueList<(int Value, string Words)> Retention = AppSettings.RetentionOptions.Select(Days).ToValueList();
    internal static readonly ValueList<(int Value, string Words)> ActivityDays = AppSettings.ActivityOptions.Select(Days).ToValueList();
    internal static readonly ValueList<(int Value, string Words)> CleanupDays = AppSettings.SessionCleanupOptions.Select(Days).ToValueList();
    private static (int, string) Days(int n) => (n, n == 1 ? "1 day" : $"{n} days");
    internal static string ResetIgnored(int count) => $"Reset Ignored Pull Requests ({count})";
    internal const string ResetTip = "Track them again. Undo (Ctrl+Z) reverses it";

    // Shortcuts
    internal const string KeysLabel = "Single-key shortcuts", KeysHelp = "While a pull request list has keyboard focus, in the window and the system tray panel: the keys in the Key column, without Ctrl.";

    extension(PopupCase one)
    {
        /// <summary>Settings, Pop-ups row label.</summary>
        internal string Label => one switch
        {
            PopupCase.Review => "Review requests",
            PopupCase.Fix => "Changes requested, CI failed, conflicts",
            PopupCase.Direct => "Mentions, assignments, new issues, reminders",
            PopupCase.Ready => "Ready to merge",
            PopupCase.Comments => "New comments",
            PopupCase.Update => "Other updates with a Run button",
            _ => "PullPing messages",
        };
    }

    extension(NeedReason reason)
    {
        /// <summary>Settings, Notifications, in this order.</summary>
        internal static ValueList<NeedReason> NotifyOrder =>
        [
            NeedReason.ToReview, NeedReason.ReReview, NeedReason.TeamToReview, NeedReason.ChangesRequested, NeedReason.CiFailed, NeedReason.Conflicts, NeedReason.Mentioned, NeedReason.Assigned,
            NeedReason.ToTriage, NeedReason.NewComments, NeedReason.ReadyToMerge, NeedReason.Update,
        ];
        /// <summary>Settings, System Tray: the same order, for the reasons that count.</summary>
        internal static ValueList<NeedReason> CountOrder => NeedReason.NotifyOrder.RemoveAll(x => x == NeedReason.Update).Add(NeedReason.WaitingReply);

        /// <summary>Settings, Notifications.</summary>
        internal string NotifyLabel => reason switch
        {
            NeedReason.ToReview => "Review requested",
            NeedReason.ReReview => "Re-review: requested again or updated",
            NeedReason.TeamToReview => "Team review requested",
            NeedReason.ChangesRequested => "Changes requested on your pull request",
            NeedReason.CiFailed => "CI failed on your pull request",
            NeedReason.Conflicts => "Conflicts on your pull request",
            NeedReason.ToTriage => "New issue in your repositories",
            NeedReason.Mentioned => "Mentioned",
            NeedReason.Assigned => "Assigned to you",
            NeedReason.NewComments => "New comments on your pull requests and issues",
            NeedReason.ReadyToMerge => "Your pull request is ready to merge",
            NeedReason.Reminder => "Reminders you set",
            NeedReason.WaitingReply => "Issues and discussions in my repositories waiting for my reply",
            _ => "Updates: nobody waits for you",
        };

        /// <summary>Settings, System Tray, Count in the System Tray.</summary>
        internal string SettingsLabel => reason switch
        {
            NeedReason.ToReview => "Review requested from me",
            NeedReason.ReReview => "Re-review: re-requested, or updated after I requested changes",
            NeedReason.Conflicts => "Conflicts on my pull requests",
            NeedReason.TeamToReview => "Review requested from my team",
            NeedReason.Assigned => "Assigned to me",
            NeedReason.ToTriage => "New issues in my repositories",
            NeedReason.ChangesRequested => "Changes requested on my pull requests",
            NeedReason.CiFailed => "CI failed on my pull requests",
            NeedReason.Mentioned => "Unread mentions of me",
            NeedReason.NewComments => "New comments or reviews on my pull requests and issues",
            NeedReason.ReadyToMerge => "My pull requests ready to merge",
            NeedReason.Reminder => "Reminders you set",
            NeedReason.WaitingReply => "Issues and discussions in my repositories waiting for my reply",
            _ => "Updates",
        };
    }

    extension(AgentKind agent)
    {
        internal string Title => agent == AgentKind.Claude ? "Claude" : "Codex";
    }
}

/// <summary>Settings, Automations: words, choices and lines of its lists. The limits are in `LimitText`.</summary>
internal static class AutomationsText
{
    internal const string Help = "An automation starts an agent in a terminal when a matching pull request event arrives. Ask puts a Run button on the notification and in the pull request's menu; Run automatically starts it at once.";
    /// <summary>The Mac's text with this PC's terminals.</summary>
    internal const string FocusHelp = "Automatic runs: Open Without Showing starts the session without bringing its window forward, where the terminal can: the default terminal opens minimized, Windows Terminal always shows its window, and a custom command opens as its line says. Buttons you click open and show; the notification's eye button and the menus' Open Without Showing open without showing.";
    internal const string SetupTitle = "Easiest: let your agent set this up.", SetupText = "Copy the prompt, paste it into Claude Code or Codex, and it walks you through every option below.";
    internal const string SetupButton = "Copy Setup Prompt", SetupDone = "Copied", SetupTip = "Copies the text of pullping setup prompt";
    internal static readonly ValueList<(OpenFocus Value, string Words)> Focuses = RawValue.All<OpenFocus>().Select(x => (x, x.Title)).ToValueList();
    internal const string LiveTitle = "Live connection (Claude Code plugin)", LiveUnknown = "New events reach an open Claude Code session at once.", LiveInstalled = "Installed. New sessions connect by themselves; restart (or resume) running ones.";

    internal const string LimitsHelp = "The defaults for every rule. A rule can have its own numbers (Rules › Limits), and a hook runs once unless it says otherwise. The time between runs and failed starts are for automatic runs.";
    internal const string PerCheck = "Runs started per check", PerCheckHelp = "The rest start at the next checks";
    /// <summary>`PerCheck` stands between the two.</summary>
    internal static readonly ValueList<Limit> FirstLimits = [Limit.MaxRunsPerPR, Limit.MinutesBetweenRuns, Limit.FailedStarts, Limit.HoursWaiting];
    internal static readonly ValueList<Limit> OtherLimits = [Limit.FirstReviewMinutes, Limit.CatchUpMinutes, Limit.StackQuietMinutes, Limit.StackMaxMinutes, Limit.HookDays];

    internal const string HandlerHelp = "Adds Handle with Agent to the system tray panel's cards, the notifications you pick in Edit… and the pull request's menu. With a linked session (pullping session set, or one PullPing started) it becomes Resume Session and New Session. It opens with the default under Open With; the menu and the notification's chevron offer the others.\n\nLook for earlier sessions: with nothing linked, PullPing searches your Claude Code and Codex transcripts (~/.claude/projects, ~/.codex/sessions) for one that worked on the item: it was asked to, ran a command on it, or was on its branch. One that only mentions it is a second choice, by name. Nothing leaves your PC.";
    internal const string HandlerEditTip = "Its events, agent, folder and prompt, on the Rules page";

    internal const string OpenWithTitle = "Open With", OpenWithHelp = "Notification buttons use the first one. Drag to reorder, or right-click a row. Every run opens a new window.";
    internal static string TargetLine(LaunchTarget target) => target.Summary + (target.Source == "cli" ? " · CLI" : "");
    /// <summary>Rules and hooks that open with it (they fall back to the default when it goes).</summary>
    internal static int Users(LaunchTarget target, AutomationFile file) => file.Automations.Count(x => x.Target == target.Id);
    internal static string RemoveTargetTitle(LaunchTarget target) => $"Remove {target.Name}?";
    internal static string RemoveTargetText(int users) => $"{users} {(users == 1 ? "rule uses" : "rules use")} it and will use the default.";
    /// <summary>For Add…: the first installed terminal that is not in the list yet.</summary>
    internal static LaunchTarget NewTarget(AutomationFile file, ILauncher terminals) =>
        file.NewTarget(LauncherText.Here.Where(x => terminals.IsInstalled(x) && !file.Targets.Any(y => y.Launcher == x)).Append(LauncherText.Here[0]).First());
    /// <summary>What is installed, and a saved one that is gone, so the picker shows it.</summary>
    internal static ValueList<(Launcher Value, string Words)> Launchers(LaunchTarget target, ILauncher terminals) =>
        RawValue.All<Launcher>().Where(x => x == target.Launcher || (x.IsHere && terminals.IsInstalled(x))).Select(x => (x, x.IsHere && terminals.IsInstalled(x) ? x.Title : $"{x.Title} (not installed)")).ToValueList();
    internal static string TargetHelp(LaunchTarget target) => target.Launcher == Launcher.Custom
        ? "The launch line for any other terminal. Placeholders, each one argument of its own: {script} {cwd} {title} {prompt_file} {agent_command}." : "Opens a new window for every run.";
    internal const string CustomHint = "wt.exe {script}";
    internal static bool IsValid(LaunchTarget target) => target.Launcher != Launcher.Custom || !Text.IsBlank(target.CustomCommand);
    /// <summary>The sheet's Save, on the stored value; a new one gets an id from its app.</summary>
    internal static void SaveTarget(LaunchTarget target, AutomationFile file)
    {
        var name = PromptTemplate.Clean(target.Name, 40);
        target = target with { Name = name.Length == 0 ? target.Launcher.Title : name, CustomCommand = target.Launcher == Launcher.Custom ? target.CustomCommand : "", Source = "ui", By = "" };
        var i = file.Targets.FindIndex(x => x.Id == target.Id);
        if (i >= 0) file.Targets = file.Targets.SetItem(i, target);
        else if (file.Targets.Count < LaunchTarget.MaxCount) file.Targets = file.Targets.Add(target with { Id = file.NewTargetID(target.Launcher.Raw()) });
    }
    /// <summary>Drag, Move Up and Move Down.</summary>
    internal static void MoveTarget(AutomationFile file, int from, int to)
    {
        if (from < 0 || from >= file.Targets.Count || to < 0 || to >= file.Targets.Count) return;
        file.Targets = file.Targets.RemoveAt(from).Insert(to, file.Targets[from]);
    }

    internal const string BackgroundHelp = "Claude Code runs without a terminal and can only read the repository folder and the pull request's diff and discussion; the result is a draft, and PullPing posts nothing until you click Post. Start one from a pull request's Handle with Agent menu or from a rule. Codex can't run in the background yet.";
    internal const string PerDay = "Background runs a day", PerDayHelp = "Rules and clicks together";
    internal static readonly ValueList<Limit> BackgroundLimits = [Limit.BackgroundMinutes, Limit.BackgroundAtOnce, Limit.BackgroundWaiting, Limit.BackgroundStartMinutes];

    internal const string PromptsHelp = "{task} in the Handle with Agent prompt (and in a rule's) becomes the task of the run's scenario: what the pull request needs from you. The built-in tasks explain and propose, then wait for your OK. The resume note fills {resume_note} when an earlier session gets the event, the take-over note when a new session replaces one that could not be reached, and the session life note fills {session_life_note}.";
    internal static int CustomPrompts(AutomationFile file) => RawValue.All<Scenario>().Count(x => file.TaskText(x) != x.BuiltIn) + AutomationFile.PromptNotes.Count(x => file.Note(x) != x.BuiltIn);
    internal static string CustomWords(int custom) => custom == 0 ? "All built-in" : $"{custom} custom";
    internal static string PromptSheetHelp(string text) => $"Placeholders as in the prompt, for example {{pr_url}} {{head_sha}} {{event_url}} (the comment or review) {{reviewed_sha}} (the commit of your last review). At most {ScenarioText.MaxTaskLength} characters{(Text.Count(text) > ScenarioText.MaxTaskLength ? $" (now {Text.Count(text)})" : "")}.";
    internal static bool IsValidPrompt(string text) => !Text.IsBlank(text) && Text.Count(text) <= ScenarioText.MaxTaskLength;

    internal const string FoldersTitle = "Repository Folders", FoldersHelp = "{repo_dir}, the default working directory, is the clone whose git remote matches the pull request's owner/repo, searched 3 levels deep in these folders. Not cloned: the fallback folder. Somewhere else: add an override below.";
    internal const string OverridesTitle = "Repository Overrides", OverridesHelp = "A folder for one repository, used instead of the lookup above (pullping automations repos).";
    /// <summary>A folder under the home folder with `~`. (Swift's `abbreviatingWithTildeInPath`.)</summary>
    internal static string Shortened(string path, string? home = null)
    {
        home ??= Paths.Home(Paths.Environment);
        return Paths.Same(path, home) ? "~" : Paths.Inside(path, home) ? "~" + Path.GetFullPath(path)[Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)).Length..] : path;
    }
    internal static RepoFolders WithFolder(RepoFolders folders, string folder, string? home = null)
    {
        home ??= Paths.Home(Paths.Environment);
        return folders.Roots.Any(x => Paths.Same(Paths.Expand(x, home), Paths.Expand(folder, home))) ? folders : folders with { Roots = folders.Roots.Add(folder) };
    }

    internal const string HooksTitle = "Agent Hooks", NoHooks = "No hooks. Agents add them from the command line.";
    /// <summary>Instead of the Mac's `ln -s` line: the setup puts the command on PATH.</summary>
    internal const string CommandLineHelp = "pullping is on your PATH in every terminal you open after the installation. See pullping --help.", CommandLineCopy = "pullping --help";
    internal const string LinksTitle = "Linked Sessions", NoLinks = "No linked sessions. Agents link themselves with pullping session set.", LinksHelp = "Each session's menu: whether an automatic run that resumes it shows it; Default follows the rule. A link is dropped an hour after a tracked pull request is merged or closed, and 30 days after it was set. Clean up also drops, once a day, links of pull requests PullPing no longer tracks, looked up on GitHub; one it can't look up stays (pullping session prune).";
    internal const string CleanUp = "Clean up session links of finished pull requests";
    internal const string RunsTitle = "Recent Runs", NoRuns = "No runs yet.";

    /// <summary>"octo-org/widgets #12 · claude · 1a2b3c4d… · ~/Code/widgets · 2 hr ago · cli"; `pr` false: without the item.</summary>
    internal static string Line(SessionLink link, DateTimeOffset now, bool pr) => string.Join(" · ", new[] { pr ? link.Pr.InWords : null, link.Agent.Raw(), $"{Text.Prefix(link.SessionID, 8)}…", Shortened(link.Cwd), Ages.RelativeAge(link.SetAt, now), link.Source }.OfType<string>());
    /// <summary>"octo-org/widgets #12 · reviewApproved, comment · claude · resume 0f3c…"</summary>
    internal static string Line(Automation hook) => string.Join(" · ", hook.Pr?.InWords ?? "", string.Join(", ", RawValue.All<EventKind>().Where(hook.Kinds.Contains).Select(x => x.Raw())), AutomationCLI.AgentWord(hook),
        AutomationCLI.SessionWord(hook), hook.Mode == RunMode.Auto ? "auto" : "ask") + (hook.Source == "cli" ? " · cli" : "");
    /// <summary>The last ten, newest first.</summary>
    internal static ValueList<RunRecord> RecentRuns(AutomationFile file) => file.Runs.TakeLast(10).Reverse().ToValueList();
    internal static string Line(RunRecord run) => $"{run.At.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)} · {run.Label} · {(run.Ok ? "OK" : run.Detail)}";
}

/// <summary>The welcome window, shown once at the first start.</summary>
internal static class WelcomeText
{
    internal const string WindowTitle = "Welcome", Title = "Welcome to PullPing";
    internal const string Intro = "Pull request emails get buried and reviews wait on you without you knowing. PullPing tracks every pull request and issue you are part of, across your GitHub accounts, and tells you when something happens.";
    internal static readonly ValueList<(string Glyph, string Title, string Text)> Lines =
    [
        (Glyphs.Pull, "PullPing lives in the system tray.", "Click its icon for what needs you: reviews to do, your pull requests to fix or merge. A number shows how many."),
        (Glyphs.Bell, "Notifications stay out of your way.", "A small panel appears at the lower right only when something needs you. Everything else is listed in Activity."),
        (Glyphs.Info, "Icon missing?", "Windows may keep it behind the ^ in the taskbar: drag it out, or turn it on in the taskbar settings. Opening PullPing again shows the window."),
    ];
    internal const string TraySettings = "Taskbar Settings…", TraySettingsTip = "Opens Windows' settings for the icons in the taskbar";
    internal const string AddAccount = "Add Account…", AddAccountTip = "Sign in with GitHub or a token, in Settings", Done = "Done", DoneTip = "Close this window (Enter)";
    /// <summary>Also on Settings, General.</summary>
    internal const string OpenAtLogin = "Start with Windows", OpenAtLoginOff = "Windows holds it back: turn PullPing on in Task Manager › Startup apps.";
}

/// <summary>The About window.</summary>
internal static class AboutText
{
    internal const string WindowTitle = "About PullPing", Name = "PullPing", MadeBy = "Made by Roy Padina", Copyright = "© Roy Padina · MIT";
    internal const string Story = "I'm a software engineer from Israel who builds small, focused tools to fix the little annoyances in my own day — then shares them free and open source.";
    internal const string HelpTitle = "Have an idea, or want to help build it?", HelpText = "Feature requests and pull requests are welcome.";
    /// <summary>"0.18.0".</summary>
    internal static string Version => typeof(AboutText).Assembly.GetName().Version?.ToString(3) ?? "";
    internal static readonly Url GitHub = new("https://github.com/roypadina/PullPing"), Issues = new("https://github.com/roypadina/PullPing/issues"), Help = new("https://github.com/roypadina/PullPing#readme"),
        ReportBug = new("https://github.com/roypadina/PullPing/issues/new?template=bug_report.yml"), RequestFeature = new("https://github.com/roypadina/PullPing/issues/new?template=feature_request.yml"),
        Contribute = new("https://github.com/roypadina/PullPing/blob/main/CONTRIBUTING.md"), License = new("https://github.com/roypadina/PullPing/blob/main/LICENSE");
}
