using System.Text.Json.Nodes;

namespace PullPing;

internal enum NotificationStyle { Off, Banner, Alert }

/// <summary>Unified: All Accounts first, then each account. Per account: each account on its own.</summary>
internal enum InboxLayout { Unified, PerAccount }

/// <summary>The number on the tray icon: pull requests that need me (`Attention.NeedsMe`), every attention one, or none.</summary>
internal enum BadgeMode { NeedsMe, AllUnread, Off }

/// <summary>
/// How a notification panel looks (Settings, Pop-ups), one per `PopupCase`. `Digest`: two or more notifications at once, as one card
/// (the group block, `AppSettings.GroupRows`); never a per-case choice.
/// </summary>
internal enum AlertStyle { Hairline, Capsule, Island, Digest }

/// <summary>
/// Which kind of notification a panel is, for its style. Precedence: `Note`, then the lead reason's case, then `Update`.
/// (0.10.0 dropped `more`, the "N more" summary: the group block counts the rest; a saved style for it is ignored.)
/// </summary>
internal enum PopupCase { Review, Fix, Direct, Ready, Comments, Update, Note }

/// <summary>Settings, Pop-ups, Updates in a group.</summary>
internal enum GroupRows { ClickToExpand, AlwaysExpanded }

internal static class SettingsText
{
    extension(AlertStyle)
    {
        /// <summary>The styles a case can take (Settings, Pop-ups).</summary>
        internal static ValueList<AlertStyle> PerCase => [AlertStyle.Hairline, AlertStyle.Capsule, AlertStyle.Island];
    }

    extension(PopupCase one)
    {
        /// <summary>The Island for every case (0.11.0); Settings can still pick Hairline or Capsule per case.</summary>
        internal AlertStyle DefaultStyle => AlertStyle.Island;

        /// <summary>A panel's lead reason; null (an event shown only for its Run offer) is `Update`.</summary>
        internal static PopupCase Of(NeedReason? reason) => reason switch
        {
            NeedReason.ToReview or NeedReason.ReReview or NeedReason.TeamToReview => PopupCase.Review,
            NeedReason.ChangesRequested or NeedReason.CiFailed or NeedReason.Conflicts => PopupCase.Fix,
            NeedReason.Mentioned or NeedReason.Assigned or NeedReason.ToTriage or NeedReason.Reminder => PopupCase.Direct,
            NeedReason.ReadyToMerge => PopupCase.Ready,
            NeedReason.NewComments => PopupCase.Comments,
            _ => PopupCase.Update,
        };
    }
}

/// <summary>
/// The settings, stored in `settings.json` under the key `settings`; dates in seconds since 2001. Strict: one value of a wrong type and
/// `Prefs.Settings` gives the defaults, as on the Mac.
/// </summary>
internal sealed record AppSettings
{
    internal static readonly ValueList<int> PollIntervalOptions = [1, 2, 3, 5, 10, 15];
    internal static readonly ValueList<int> RetentionOptions = [1, 3, 7, 14];
    internal static readonly ValueList<int> ReminderOptions = [0, 15, 30, 60, 120, 240];
    internal static readonly ValueList<int> AutoHideOptions = [5, 8, 12, 20];
    internal static readonly ValueList<int> ActivityOptions = [7, 30, 90];
    /// <summary>Seconds a row stays selected in the window before it is marked read; -1 = never.</summary>
    internal static readonly ValueList<int> MarkReadOptions = [0, 1, 2, 5, -1];
    /// <summary>Days after merge or close a linked session is dropped (`SessionCleanupDays`).</summary>
    internal static readonly ValueList<int> SessionCleanupOptions = [3, 7, 14, 30, 60];
    internal static readonly (int Lowest, int Highest) AutoRunsPerPollRange = (1, 100);

    internal static readonly ValueMap<EventKind, NotificationStyle> DefaultStyles = RawValue.All<EventKind>().ToValueMap(x => x, x =>
        x is EventKind.ReviewChangesRequested or EventKind.CiFailed or EventKind.Merged ? NotificationStyle.Alert : NotificationStyle.Banner);
    internal static readonly ValueMap<EventKind, NotificationStyle> DefaultOtherStyles = RawValue.All<EventKind>().ToValueMap(x => x, x => x switch
    {
        EventKind.ReviewRequested or EventKind.Assigned or EventKind.Mentioned => NotificationStyle.Alert,
        EventKind.Comment or EventKind.ReviewApproved or EventKind.ReviewChangesRequested or EventKind.ReviewCommented or EventKind.Merged or EventKind.Closed => NotificationStyle.Banner,
        _ => NotificationStyle.Off,
    });
    /// <summary>Settings, Notifications, one row per reason.</summary>
    internal static readonly ValueMap<NeedReason, NotificationStyle> DefaultNeedStyles = ValueMap.Of(
        (NeedReason.ToReview, NotificationStyle.Alert), (NeedReason.ReReview, NotificationStyle.Alert), (NeedReason.TeamToReview, NotificationStyle.Banner),
        (NeedReason.ChangesRequested, NotificationStyle.Alert), (NeedReason.CiFailed, NotificationStyle.Alert), (NeedReason.Conflicts, NotificationStyle.Banner),
        (NeedReason.ToTriage, NotificationStyle.Alert), (NeedReason.Mentioned, NotificationStyle.Alert), (NeedReason.Assigned, NotificationStyle.Alert),
        (NeedReason.NewComments, NotificationStyle.Banner), (NeedReason.ReadyToMerge, NotificationStyle.Banner), (NeedReason.Update, NotificationStyle.Banner),
        (NeedReason.Reminder, NotificationStyle.Alert));  // not a setting: a reminder I set always stays until dismissed

    internal int PollIntervalMinutes { get; init; } = 3;
    internal int RetentionDays { get; init; } = 3;
    /// <summary>0 = off</summary>
    internal int ReminderMinutes { get; init; } = 60;
    internal int AutoHideSeconds { get; init; } = 8;
    internal bool PlaySound { get; init; } = true;
    internal bool NotificationsEnabled { get; init; } = true;
    internal bool ShowMenuBarIcon { get; init; } = true;
    /// <summary>Panel style per reason (`Notify.Reason`); events without a reason are Activity only. Replaces `Styles` / `OtherStyles`.</summary>
    internal ValueMap<NeedReason, NotificationStyle> NeedStyles { get; init; } = DefaultNeedStyles;
    /// <summary>Per event kind, pull requests I authored. Panels used these before 0.7.0; kept in the file so a downgrade keeps them.</summary>
    internal ValueMap<EventKind, NotificationStyle> Styles { get; init; } = DefaultStyles;
    /// <summary>Per event kind, everything else (as `Styles`).</summary>
    internal ValueMap<EventKind, NotificationStyle> OtherStyles { get; init; } = DefaultOtherStyles;
    internal InboxLayout InboxLayout { get; init; } = InboxLayout.Unified;
    internal BadgeMode BadgeMode { get; init; } = BadgeMode.NeedsMe;
    /// <summary>What "Pull requests that need me" counts; all reasons by default.</summary>
    internal ValueSet<NeedReason> BadgeReasons { get; init; } = Attention.Counted;
    /// <summary>The tray icon shows a dot while something is new (`Attention.IsNew`); not with the All unread count.</summary>
    internal bool MenuBarDot { get; init; } = true;
    /// <summary>Panels, phone pushes and reminders stay quiet until then.</summary>
    internal DateTimeOffset? PausedUntil { get; init; }
    /// <summary>ntfy server and topic; the access token and the fallback topic URL are secrets.</summary>
    internal string NtfyServer { get; init; } = "https://ntfy.sh";
    internal string NtfyTopic { get; init; } = "";
    /// <summary>Kinds pushed to the phone, for my pull requests and for others. Empty until the user opts in.</summary>
    internal ValueSet<EventKind> PhoneMine { get; init; } = [];
    internal ValueSet<EventKind> PhoneOthers { get; init; } = [];
    /// <summary>Open issues I'm involved in are tracked alongside pull requests (Settings, Repositories).</summary>
    internal bool TrackIssues { get; init; } = true;
    /// <summary>
    /// My Repositories are watched: the open issues (with `TrackIssues`), pull requests (`TrackPullRequests`) and discussions
    /// (`TrackDiscussions`) in what the account owns (`IssueWatch`).
    /// </summary>
    internal bool WatchOwnedIssues { get; init; } = true;
    /// <summary>With `TrackIssues`: more repositories, `owner/name` or `owner/*` (`IssueWatch.Parse`d patterns).</summary>
    internal ValueList<string> WatchedIssueRepos { get; init; } = [];
    /// <summary>With `TrackIssues`: repositories left out of the watched search.</summary>
    internal ValueList<string> ExcludedIssueRepos { get; init; } = [];
    /// <summary>
    /// The entries of `WatchedIssueRepos` at level Everything: every event the checklist has alerts there, not only what is new
    /// (`IssueWatch.Everything`). One that is not in that list means nothing.
    /// </summary>
    internal ValueList<string> EverythingRepos { get; init; } = [];
    /// <summary>The same for the repositories my accounts own, with `WatchOwnedIssues`.</summary>
    internal bool EverythingInMine { get; init; }
    /// <summary>Open pull requests in the watched repositories (the same list as the watched issues), whether or not issues are on (`TrackedPR.IsListOnly`).</summary>
    internal bool TrackPullRequests { get; init; }
    /// <summary>Discussions in the watched repositories (`DiscussionWatch`): the same list as the watched issues, whether or not those are on.</summary>
    internal bool TrackDiscussions { get; init; }
    /// <summary>An issue in my own repositories that a bot opened and no person answered waits for my reply (`LastWord.BotOnly`).</summary>
    internal bool CountBotIssues { get; init; }
    /// <summary>Settings, Notifications, Updates: the kinds that alert though nobody waits for me (`UpdateRules`).</summary>
    internal ValueSet<EventKind> UpdateKinds { get; init; } = UpdateRules.Defaults;
    /// <summary>`owner/name` or `owner/*`: its own list instead of `UpdateKinds` (`UpdateRules.KindsFor`).</summary>
    internal ValueMap<string, ValueSet<EventKind>> UpdateKindsByRepo { get; init; } = [];
    /// <summary>Days the activity log keeps (`ActivityLog`, also capped at 5000 entries).</summary>
    internal int ActivityDays { get; init; } = 30;
    /// <summary>Settings, General, Mark as read when selected (`MarkReadOptions`).</summary>
    internal int MarkReadSeconds { get; init; }
    /// <summary>Settings, Shortcuts: O, U, M, D, R on a focused pull request list.</summary>
    internal bool SingleKeyShortcuts { get; init; } = true;
    /// <summary>Settings, Pop-ups: the user's choices only; a missing case uses its default (`AlertStyleFor`).</summary>
    internal ValueMap<PopupCase, AlertStyle> AlertStyles { get; init; } = [];
    /// <summary>The group block's rows open on a click, one at a time, or are all open.</summary>
    internal GroupRows GroupRows { get; init; } = GroupRows.ClickToExpand;
    /// <summary>
    /// Bots and CI stay quiet: comments, reviews and mentions by a GitHub App, an issue or pull request a bot opened, and CI
    /// passed/failed neither notify (panel, phone, unread) nor start or offer automations; they still show in the list and the
    /// activity log ("not shown: a bot"). Conflicts and Ready to merge still notify: they are the pull request's state, not bot
    /// chatter. Applies to events from the next poll on, not to earlier ones. Off by default.
    /// </summary>
    internal bool IgnoreBots { get; init; }
    /// <summary>
    /// Settings, Automations, Linked Sessions: once a day, drop the session links of pull requests and issues merged or closed
    /// `SessionCleanupDays` ago, looking up on GitHub the ones PullPing no longer tracks (`SessionCleanup`).
    /// </summary>
    internal bool SessionCleanup { get; init; } = true;
    internal int SessionCleanupDays { get; init; } = 14;
    /// <summary>Automatic runs started per poll at most (`pullping settings set autoRunsPerPoll`); the rest queue for later polls.</summary>
    internal int AutoRunsPerPoll { get; init; } = AutomationMatcher.AutoBudget;

    internal AlertStyle AlertStyleFor(PopupCase one) => AlertStyles.Find(one) ?? one.DefaultStyle;

    /// <summary>Every key is optional: settings saved by an older build keep their values, newer keys take the defaults.</summary>
    internal static AppSettings FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        var d = new AppSettings();
        // A kind this build doesn't know (a newer one's) is left out instead of failing every setting.
        static ValueSet<EventKind> Kinds(JsonNode? x) => Json.Texts(x).Select(RawValue.Parse<EventKind>).OfType<EventKind>().ToValueSet();
        static ValueMap<K, NotificationStyle> Styled<K>(JsonNode? x) where K : struct, Enum => Json.WordMap<K, NotificationStyle>(x, Json.Word<NotificationStyle>);

        var styles = o.Read("styles", Styled<EventKind>) ?? d.Styles;
        var otherStyles = o.Read("otherStyles", Styled<EventKind>) ?? d.OtherStyles;
        var reasons = o.Read("badgeReasons", Json.Words<NeedReason>) ?? d.BadgeReasons;
        // Saved before issue tracking (no trackIssues key): the newer `Assigned` reason starts on, like the rest.
        if (!o.ContainsKey("trackIssues")) reasons = reasons.Add(NeedReason.Assigned);
        // Saved before issues in my repositories: the new `ToTriage` reason starts counted.
        if (!o.ContainsKey("watchOwnedIssues")) reasons = reasons.Add(NeedReason.ToTriage);
        // Saved before 0.7.0 (no needStyles key): styles come from the per-kind ones, the new reasons start counted.
        var needStyles = o.Read("needStyles", Styled<NeedReason>);
        if (needStyles is null)
        {
            needStyles = NeedStylesFrom(styles, otherStyles);
            reasons = reasons.Union([NeedReason.ReReview, NeedReason.Conflicts]);
        }
        // Saved before 0.15.0: items waiting for my reply start counted. `Update` never counts.
        if (!o.ContainsKey("updateKinds")) reasons = reasons.Add(NeedReason.WaitingReply);
        // Not a setting: a reminder I set always counts (also fixes files saved by 0.7.0 dev builds).
        reasons = reasons.Remove(NeedReason.Update).Add(NeedReason.Reminder);
        var updateKinds = o.Read("updateKinds", Kinds) ?? d.UpdateKinds;
        // Saved before Track Pull Requests: the new kind starts ticked.
        if (!o.ContainsKey("trackPullRequests")) updateKinds = updateKinds.Add(EventKind.PullOpened);
        return new()
        {
            PollIntervalMinutes = o.Read("pollIntervalMinutes", Json.Int) ?? d.PollIntervalMinutes,
            RetentionDays = o.Read("retentionDays", Json.Int) ?? d.RetentionDays,
            ReminderMinutes = o.Read("reminderMinutes", Json.Int) ?? d.ReminderMinutes,
            AutoHideSeconds = o.Read("autoHideSeconds", Json.Int) ?? d.AutoHideSeconds,
            PlaySound = o.Read("playSound", Json.Flag) ?? d.PlaySound,
            NotificationsEnabled = o.Read("notificationsEnabled", Json.Flag) ?? d.NotificationsEnabled,
            ShowMenuBarIcon = o.Read("showMenuBarIcon", Json.Flag) ?? d.ShowMenuBarIcon,
            NeedStyles = needStyles,
            Styles = styles,
            OtherStyles = otherStyles,
            InboxLayout = o.Read("inboxLayout", Json.Word<InboxLayout>) ?? d.InboxLayout,
            BadgeMode = o.Read("badgeMode", Json.Word<BadgeMode>) ?? d.BadgeMode,
            BadgeReasons = reasons,
            MenuBarDot = o.Read("menuBarDot", Json.Flag) ?? d.MenuBarDot,
            PausedUntil = o.Read("pausedUntil", Json.Date2001),
            NtfyServer = o.Read("ntfyServer", Json.Text) ?? d.NtfyServer,
            NtfyTopic = o.Read("ntfyTopic", Json.Text) ?? d.NtfyTopic,
            PhoneMine = o.Read("phoneMine", Json.Words<EventKind>) ?? d.PhoneMine,
            PhoneOthers = o.Read("phoneOthers", Json.Words<EventKind>) ?? d.PhoneOthers,
            TrackIssues = o.Read("trackIssues", Json.Flag) ?? d.TrackIssues,
            WatchOwnedIssues = o.Read("watchOwnedIssues", Json.Flag) ?? d.WatchOwnedIssues,
            WatchedIssueRepos = o.Read("watchedIssueRepos", Json.Texts) ?? d.WatchedIssueRepos,
            ExcludedIssueRepos = o.Read("excludedIssueRepos", Json.Texts) ?? d.ExcludedIssueRepos,
            EverythingRepos = o.Read("everythingRepos", Json.Texts) ?? d.EverythingRepos,
            EverythingInMine = o.Read("everythingInMine", Json.Flag) ?? d.EverythingInMine,
            TrackPullRequests = o.Read("trackPullRequests", Json.Flag) ?? d.TrackPullRequests,
            TrackDiscussions = o.Read("trackDiscussions", Json.Flag) ?? d.TrackDiscussions,
            CountBotIssues = o.Read("countBotIssues", Json.Flag) ?? d.CountBotIssues,
            UpdateKinds = updateKinds,
            UpdateKindsByRepo = o.Read("updateKindsByRepo", x => Json.Map(x, Kinds)) ?? [],
            ActivityDays = o.Read("activityDays", Json.Int) ?? d.ActivityDays,
            MarkReadSeconds = o.Read("markReadSeconds", Json.Int) ?? d.MarkReadSeconds,
            SingleKeyShortcuts = o.Read("singleKeyShortcuts", Json.Flag) ?? d.SingleKeyShortcuts,
            // Never throws: an unknown case or style is dropped (that case keeps its default).
            // shortcut: one non-text value drops the whole map (all defaults), as in Swift; per-entry reading if it ever matters.
            AlertStyles = (o.Try("alertStyles", x => Json.Map(x, Json.Text)) ?? [])
                .Select(x => (Case: RawValue.Parse<PopupCase>(x.Key), Style: RawValue.Parse<AlertStyle>(x.Value)))
                .Where(x => x is { Case: not null, Style: not null and not AlertStyle.Digest }).ToValueMap(x => x.Case!.Value, x => x.Style!.Value),
            // Never throws: an unknown value keeps the default. The 0.9 `groupBursts` switch is gone (two or more is always a group).
            GroupRows = o.Try("groupRows", Json.Word<GroupRows>) ?? d.GroupRows,
            IgnoreBots = o.Read("ignoreBots", Json.Flag) ?? d.IgnoreBots,
            SessionCleanup = o.Read("sessionCleanup", Json.Flag) ?? d.SessionCleanup,
            SessionCleanupDays = o.Read("sessionCleanupDays", Json.Int) ?? d.SessionCleanupDays,
            AutoRunsPerPoll = o.Read("autoRunsPerPoll", Json.Int) ?? d.AutoRunsPerPoll,
        };
    }

    /// <summary>Also Swift's `jsonObject`: keyed like the stored data.</summary>
    internal JsonObject ToJson()
    {
        static JsonObject Styled<K, V>(ValueMap<K, V> map) where K : struct, Enum where V : struct, Enum =>
            Json.Map(map.Select(x => KeyValuePair.Create(x.Key.Raw(), x.Value.Raw())), x => x);
        return Json.Object(
            ("pollIntervalMinutes", PollIntervalMinutes), ("retentionDays", RetentionDays), ("reminderMinutes", ReminderMinutes), ("autoHideSeconds", AutoHideSeconds),
            ("playSound", PlaySound), ("notificationsEnabled", NotificationsEnabled), ("showMenuBarIcon", ShowMenuBarIcon), ("needStyles", Styled(NeedStyles)),
            ("styles", Styled(Styles)), ("otherStyles", Styled(OtherStyles)), ("inboxLayout", InboxLayout.Raw()), ("badgeMode", BadgeMode.Raw()),
            ("badgeReasons", Json.Words(BadgeReasons)), ("menuBarDot", MenuBarDot), ("pausedUntil", PausedUntil?.Since2001()), ("ntfyServer", NtfyServer), ("ntfyTopic", NtfyTopic),
            ("phoneMine", Json.Words(PhoneMine)), ("phoneOthers", Json.Words(PhoneOthers)), ("trackIssues", TrackIssues), ("watchOwnedIssues", WatchOwnedIssues),
            ("watchedIssueRepos", Json.Array(WatchedIssueRepos)), ("excludedIssueRepos", Json.Array(ExcludedIssueRepos)), ("everythingRepos", Json.Array(EverythingRepos)),
            ("everythingInMine", EverythingInMine), ("trackPullRequests", TrackPullRequests), ("trackDiscussions", TrackDiscussions), ("countBotIssues", CountBotIssues),
            ("updateKinds", Json.Words(UpdateKinds)), ("updateKindsByRepo", Json.Map(UpdateKindsByRepo, x => Json.Words(x))), ("activityDays", ActivityDays),
            ("markReadSeconds", MarkReadSeconds), ("singleKeyShortcuts", SingleKeyShortcuts), ("alertStyles", Styled(AlertStyles)), ("groupRows", GroupRows.Raw()),
            ("ignoreBots", IgnoreBots), ("sessionCleanup", SessionCleanup), ("sessionCleanupDays", SessionCleanupDays), ("autoRunsPerPoll", AutoRunsPerPoll));
    }

    /// <summary>
    /// 0.6 per-kind styles to per-reason ones: each reason takes the stronger style of the kinds that raised it, so a kind
    /// switched Off stays Off. Team review keeps its Banner default unless review requests were Off. (Swift's `needStyles(mine:others:)`.)
    /// </summary>
    internal static ValueMap<NeedReason, NotificationStyle> NeedStylesFrom(ValueMap<EventKind, NotificationStyle> mine, ValueMap<EventKind, NotificationStyle> others)
    {
        NotificationStyle M(EventKind kind) => mine.Find(kind) ?? DefaultStyles.Find(kind) ?? NotificationStyle.Off;
        NotificationStyle O(EventKind kind) => others.Find(kind) ?? DefaultOtherStyles.Find(kind) ?? NotificationStyle.Off;
        static NotificationStyle Stronger(NotificationStyle a, NotificationStyle b) => a > b ? a : b;  // Off, Banner, Alert
        return DefaultNeedStyles
            .SetItem(NeedReason.ToReview, O(EventKind.ReviewRequested))
            .SetItem(NeedReason.ReReview, O(EventKind.ReviewRequested))
            .SetItem(NeedReason.TeamToReview, O(EventKind.ReviewRequested) == NotificationStyle.Off ? NotificationStyle.Off : NotificationStyle.Banner)
            .SetItem(NeedReason.ChangesRequested, M(EventKind.ReviewChangesRequested))
            .SetItem(NeedReason.CiFailed, M(EventKind.CiFailed))
            .SetItem(NeedReason.Mentioned, Stronger(M(EventKind.Mentioned), O(EventKind.Mentioned)))
            .SetItem(NeedReason.Assigned, Stronger(M(EventKind.Assigned), O(EventKind.Assigned)))
            .SetItem(NeedReason.NewComments, Stronger(M(EventKind.Comment), M(EventKind.ReviewCommented)))  // fires on my pull requests only (`Notify.Reason`)
            .SetItem(NeedReason.ReadyToMerge, Stronger(M(EventKind.ReviewApproved), M(EventKind.CiPassed)));
    }

    /// <summary>The panel style of a reason (Settings, Notifications).</summary>
    internal NotificationStyle NeedStyle(NeedReason reason) => NeedStyles.Find(reason) ?? DefaultNeedStyles.Find(reason) ?? NotificationStyle.Off;

    internal UpdateRules Updates => new(UpdateKinds, UpdateKindsByRepo);

    internal bool IsPaused(DateTimeOffset now) => (PausedUntil ?? Dates.DistantPast) > now;

    /// <summary>Panels, phone pushes and reminders alike: master switch, Pause, and the pull request's mute, snooze and Dismiss.</summary>
    internal bool AllowsNotifications(TrackedPR pr, DateTimeOffset now) =>
        NotificationsEnabled && !IsPaused(now) && !pr.Muted && !pr.Hidden && (pr.SnoozedUntil ?? Dates.DistantPast) <= now;

    /// <summary>
    /// One push per opted-in event, whatever its panel style (Off included). `ReviewReminder` follows `ReviewRequested`.
    /// A discussion or pull request I only watch: only what also has a reason here, or a busy one would ring for every comment.
    /// </summary>
    internal bool PushesToPhone(PREvent e, TrackedPR pr, DateTimeOffset now)
    {
        var kind = e.Kind == EventKind.ReviewReminder ? EventKind.ReviewRequested : e.Kind;
        return NtfyTopic.Length > 0 && !e.IsOwn && AllowsNotifications(pr, now)
            && (pr.Roles.Contains(Role.Author) ? PhoneMine : PhoneOthers).Contains(kind)
            && ((!pr.IsListOnly && (!pr.IsDiscussion || pr.Roles.Count > 0)) || Notify.Reason(e, pr, Updates) is not null);
    }

    /// <summary>
    /// The 0.6.x per-kind style, kept for a downgrade; `ReviewReminder` follows `ReviewRequested`. Panels and phone priority
    /// use `NeedStyle` since 0.7.0.
    /// </summary>
    internal NotificationStyle Style(EventKind kind, bool mine)
    {
        kind = kind == EventKind.ReviewReminder ? EventKind.ReviewRequested : kind;
        return (mine ? Styles : OtherStyles).Find(kind) ?? (mine ? DefaultStyles : DefaultOtherStyles).Find(kind) ?? NotificationStyle.Off;
    }

    /// <summary>
    /// Three-way merge: what is `stored` now, with what changed between `old` and `new` applied (`JsonMerge`). The app saves
    /// through this, so a `pullping settings set` since its last load survives its next save. Nothing readable stored: `new`.
    /// </summary>
    internal static AppSettings Merged(JsonNode? stored, AppSettings old, AppSettings @new)
    {
        try { return FromJson(JsonMerge.Merged(FromJson(stored).ToJson(), old.ToJson(), @new.ToJson())); }
        catch (DecodeException) { return @new; }
    }
}

/// <summary>The keys of `settings.json`, the same as in the Mac's preferences.</summary>
internal static class DefaultsKey
{
    internal const string Settings = "settings";
    /// <summary>A list of `Account`, no secrets.</summary>
    internal const string Accounts = "accounts";
    internal const string DidShowWelcome = "didShowWelcome";
    internal const string SettingsTab = "settingsTab";
    internal const string ShowMenuBarIcon = "showMenuBarIcon";
    /// <summary>Whether Windows opens PullPing at sign-in, as the app last saw it: only the app asks or changes it (`StateRequest.Actions.OpenAtLogin`).</summary>
    internal const string OpenAtLogin = "openAtLogin";
    /// <summary>Status panel: last filter and account (empty = All Accounts).</summary>
    internal const string PanelFilter = "panelFilter";
    internal const string PanelAccount = "panelAccount";
    /// <summary>Main window, Activity: entries after this date are new (sidebar dot, New section).</summary>
    internal const string ActivitySeenAt = "activitySeenAt";
    /// <summary>The one-time "what changed in 0.7" note was shown (or the welcome window was).</summary>
    internal const string DidShowWhatsNew070 = "didShowWhatsNew070";
    /// <summary>Logins PullPing has posted a review as, after the one-time "PullPing will post this as @login" question.</summary>
    internal const string PostConfirmedLogins = "postConfirmedLogins";
}
