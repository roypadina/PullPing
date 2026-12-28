using System.Text.Json.Nodes;

namespace PullPing;

internal enum AuthKind { Pat, Oauth }

/// <summary>Stored in `settings.json` (key `accounts`). No dates in it, so one form.</summary>
internal sealed record Account
{
    internal Guid Id { get; init; }
    internal string Login { get; init; }
    internal Url? AvatarURL { get; init; }
    internal string Label { get; init; }
    internal bool Enabled { get; init; }
    internal AuthKind AuthKind { get; init; }
    internal string TokenService { get; init; }
    /// <summary>
    /// Client ID of the OAuth App or GitHub App that Sign in with GitHub went through: only that one can renew the tokens. null = a personal
    /// access token, or a sign-in from before this field (`GitHubOAuth.ClientID`). Not an `AuthKind` case: an older version could not read it
    /// and would load no accounts.
    /// </summary>
    internal string? ClientID { get; init; }

    internal Account(string login, Guid? id = null, Url? avatarURL = null, string label = "", bool enabled = true, AuthKind authKind = AuthKind.Pat, string? clientID = null)
    {
        Id = id ?? Guid.NewGuid();
        Login = login;
        AvatarURL = avatarURL;
        Label = label;
        Enabled = enabled;
        AuthKind = authKind;
        TokenService = Keychain.Service(Id);
        ClientID = clientID;
    }

    /// <summary>Secret of the Sign in with GitHub refresh token, next to the access token.</summary>
    internal string RefreshService => $"{TokenService}.refresh";

    /// <summary>Signed in through the read-only GitHub App: it can't post, and reads private repositories only where that app is installed.</summary>
    internal bool IsReadOnly => ClientID == GitHubOAuth.ReadOnlyClientID;

    /// <summary>The name the user gave the account in Settings, else `@login`.</summary>
    internal string DisplayName => Text.TrimSpaces(Label).Length == 0 ? $"@{Login}" : Label;

    internal static Account FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new Account(o.Need("login", Json.Text), o.Need("id", Json.Guid), o.Read("avatarURL", Json.Url), o.Need("label", Json.Text),
            o.Need("enabled", Json.Flag), o.Need("authKind", Json.Word<AuthKind>), o.Read("clientID", Json.Text)) { TokenService = o.Need("tokenService", Json.Text) };
    }

    internal JsonObject ToJson() => Json.Object(("id", Id.Upper()), ("login", Login), ("avatarURL", AvatarURL?.Text), ("label", Label), ("enabled", Enabled),
        ("authKind", AuthKind.Raw()), ("tokenService", TokenService), ("clientID", ClientID));

    /// <summary>
    /// Three-way merge by id, as `AppSettings.Merged`: the app's list (added and removed accounts are its own), each account
    /// with what the app changed on it over what is stored (`pullping accounts enable|disable`).
    /// </summary>
    internal static ValueList<Account> Merged(JsonNode? stored, IReadOnlyList<Account> old, IReadOnlyList<Account> @new)
    {
        ValueList<Account> disk;
        try { disk = Json.List(stored, FromJson); } catch (DecodeException) { return @new.ToValueList(); }
        return @new.Select(a =>
        {
            if (old.FirstOrDefault(x => x.Id == a.Id) is not { } was || disk.FirstOrDefault(x => x.Id == a.Id) is not { } now) return a;
            try { return FromJson(JsonMerge.Merged(now.ToJson(), was.ToJson(), a.ToJson())); } catch (DecodeException) { return a; }
        }).ToValueList();
    }
}

internal enum StatusCase { Ok, Syncing, BadToken, MissingScope, MissingPermission, SsoRequired, RateLimited, Offline, Failed }

/// <summary>
/// Whether an account works. Also what `GitHubClient` throws, in <see cref="AccountStatusException"/>.
/// `MissingScope`: a classic token without the scope. `MissingPermission`: a GitHub App or fine-grained token without the
/// permission ("Discussions"; "" when unknown).
/// </summary>
/// <param name="Text">The scope, the permission or the failure.</param>
internal sealed record AccountStatus(StatusCase Case, string Text = "", DateTimeOffset? ResetAt = null)
{
    internal static readonly AccountStatus Ok = new(StatusCase.Ok), Syncing = new(StatusCase.Syncing), BadToken = new(StatusCase.BadToken),
        SsoRequired = new(StatusCase.SsoRequired), Offline = new(StatusCase.Offline);
    internal static AccountStatus MissingScope(string scope) => new(StatusCase.MissingScope, scope);
    internal static AccountStatus MissingPermission(string permission) => new(StatusCase.MissingPermission, permission);
    internal static AccountStatus RateLimited(DateTimeOffset resetAt) => new(StatusCase.RateLimited, "", resetAt);
    internal static AccountStatus Failed(string why) => new(StatusCase.Failed, why);
}

internal sealed class AccountStatusException(AccountStatus status) : Exception($"GitHub: {status.Case.Raw()} {status.Text}".TrimEnd())
{
    internal AccountStatus Status { get; } = status;
}

internal enum Role { Author, ReviewRequested, TeamReviewRequested, Assigned, Mentioned, Commenter, Reviewer }

internal enum PRState { Open, Merged, Closed }

/// <summary>Failure = FAILURE or ERROR; EXPECTED is pending.</summary>
internal enum CIState { None, Pending, Success, Failure }

internal sealed record CheckSummary(string Name, CIState State, Url? Url)
{
    internal static CheckSummary FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("name", Json.Text), o.Need("state", Json.Word<CIState>), o.Read("url", Json.Url));
    }
    internal JsonObject ToJson() => Json.Object(("name", Name), ("state", State.Raw()), ("url", Url?.Text));
}

/// <param name="State">APPROVED, CHANGES_REQUESTED, COMMENTED, DISMISSED; empty when only requested.</param>
/// <param name="CommitOID">The head the review was left on; null when only requested, or the commit is gone (force-push).</param>
internal sealed record ReviewSummary(string Login, string State, DateTimeOffset? SubmittedAt, bool Requested, string? CommitOID = null)
{
    internal static ReviewSummary FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("login", Json.Text), o.Need("state", Json.Text), o.Read("submittedAt", Json.IsoDate), o.Need("requested", Json.Flag), o.Read("commitOID", Json.Text));
    }
    internal JsonObject ToJson() => Json.Object(("login", Login), ("state", State), ("submittedAt", SubmittedAt?.Iso()), ("requested", Requested), ("commitOID", CommitOID));
}

/// <summary>My latest deciding review (APPROVED / CHANGES_REQUESTED), else my latest review (COMMENTED, DISMISSED).</summary>
/// <param name="CommitOID">null when the reviewed commit is gone (force-push): counts as moved.</param>
internal sealed record MyReview(string State, string? CommitOID, DateTimeOffset? SubmittedAt)
{
    /// <summary>
    /// Without a `CommitOID`: true = GitHub did not tell it (`FillCommitDetails`), so nothing says that the head moved; false = it
    /// is gone; null = to be asked on the next poll (also: stored by an older version).
    /// </summary>
    internal bool? CommitUnknown { get; init; } = CommitOID is null ? false : null;

    internal static MyReview FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("state", Json.Text), o.Read("commitOID", Json.Text), o.Read("submittedAt", Json.IsoDate)) { CommitUnknown = o.Read("commitUnknown", Json.Flag) };
    }
    internal JsonObject ToJson() => Json.Object(("state", State), ("commitOID", CommitOID), ("commitUnknown", CommitUnknown), ("submittedAt", SubmittedAt?.Iso()));
}

/// <summary>One `timelineItems` node, normalized. Never stored.</summary>
/// <param name="Type">GraphQL __typename.</param>
internal sealed record TimelineNode(string Id, string Type, DateTimeOffset At, string Actor, string Body = "", Url? Url = null, string? ReviewState = null,
    int CommentCount = 0, string? CommentPath = null, string? CommentBody = null)
{
    /// <summary>
    /// HeadRefForcePushedEvent: abbreviated oid; RenamedTitleEvent: the new title; LabeledEvent/UnlabeledEvent: the label name;
    /// ClosedEvent (issues): the state reason in words ("not planned").
    /// </summary>
    internal string? Detail { get; init; }
    /// <summary>The author is a GitHub App (`__typename` "Bot": `claude`, `github-actions`); comments and reviews only, false elsewhere.</summary>
    internal bool ActorIsBot { get; init; }
    /// <summary>The same for everything else (a push, a merge, a label): `PREvent.App`.</summary>
    internal bool DoneByBot { get; init; }
}

/// <summary>Normalized output of `Refresh` for one PR or issue. Never stored.</summary>
internal sealed record PRSnapshot(string Id)
{
    internal bool IsIssue { get; init; }
    internal bool IsDiscussion { get; init; }
    /// <summary>Discussions: the category's name, and whether an answer is marked (null: its category takes none).</summary>
    internal string? Category { get; init; }
    internal bool? Answered { get; init; }
    /// <summary>Issues: COMPLETED, NOT_PLANNED, DUPLICATE, REOPENED; null for pull requests.</summary>
    internal string? StateReason { get; init; }
    internal string Repo { get; init; } = "";
    internal int Number { get; init; }
    internal string Title { get; init; } = "";
    internal Url Url { get; init; } = TrackedPR.NoUrl;
    internal string AuthorLogin { get; init; } = "";
    /// <summary>The author is a GitHub App (`__typename` "Bot"), e.g. an issue or pull request a bot opened.</summary>
    internal bool AuthorIsBot { get; init; }
    internal string Body { get; init; } = "";
    internal bool IsDraft { get; init; }
    internal PRState State { get; init; }
    internal string? ReviewDecision { get; init; }
    internal string MergeState { get; init; } = "";
    internal CIState Ci { get; init; }
    internal ValueList<CheckSummary> Checks { get; init; } = [];
    /// <summary>When the last check ended; null while one runs or when not all were read.</summary>
    internal DateTimeOffset? CiEndedAt { get; init; }
    internal string HeadOID { get; init; } = "";
    /// <summary>The head branch (`{branch}`); null for issues.</summary>
    internal string? HeadRef { get; init; }
    internal string? BaseRef { get; init; }
    internal string? DefaultBranch { get; init; }
    internal string? HeadAuthorLogin { get; init; }
    internal ValueList<ReviewSummary> Reviewers { get; init; } = [];
    internal ValueList<string> RequestedTeams { get; init; } = [];
    /// <summary>A team was asked for a review, but GitHub did not say which (`FillTeams`).</summary>
    internal bool TeamsUnknown { get; init; }
    internal ValueList<string> Assignees { get; init; } = [];
    /// <summary>null = never reviewed, or I am the author.</summary>
    internal MyReview? MyReview { get; init; }
    /// <summary>Auto-merge enabled or in the merge queue; null for issues.</summary>
    internal bool? AutoMerge { get; init; }
    internal DateTimeOffset UpdatedAt { get; init; } = Dates.DistantPast;
    internal DateTimeOffset? ClosedAt { get; init; }
    /// <summary>`issueOpened`, `discussionOpened`, `pullOpened`.</summary>
    internal DateTimeOffset? CreatedAt { get; init; }
    /// <summary>Discussions: I may close and reopen it. GitHub does not say who did, so it could have been me.</summary>
    internal bool ViewerMayClose { get; init; }
    /// <summary>Discussions: it has comments or replies older than the ones in `Timeline`.</summary>
    internal bool HasOlderComments { get; init; }
    internal ValueList<TimelineNode> Timeline { get; init; } = [];
}

/// <summary>
/// A tracked pull request, an issue (`IsIssue`) or a discussion (`IsDiscussion`): the last two leave the pull-request-only
/// fields empty. "Not an issue" does not mean pull request: ask `IsPullRequest`.
/// </summary>
/// <param name="Id">GraphQL node id.</param>
internal sealed record TrackedPR(string Id, Guid AccountID, DateTimeOffset FirstTrackedAt)
{
    internal static readonly Url NoUrl = new("https://github.com");

    internal bool IsIssue { get; init; }
    internal bool IsDiscussion { get; init; }
    /// <summary>Discussions: the category's name, and whether an answer is marked (null: its category takes none).</summary>
    internal string? Category { get; init; }
    internal bool? Answered { get; init; }
    /// <summary>Issues: COMPLETED, NOT_PLANNED, DUPLICATE, REOPENED; null for pull requests.</summary>
    internal string? StateReason { get; init; }
    /// <summary>owner/name</summary>
    internal string Repo { get; init; } = "";
    internal int Number { get; init; }
    internal string Title { get; init; } = "";
    internal Url Url { get; init; } = NoUrl;
    internal string AuthorLogin { get; init; } = "";
    internal bool IsDraft { get; init; }
    internal PRState State { get; init; }
    internal string? ReviewDecision { get; init; }
    internal string MergeState { get; init; } = "";
    internal CIState Ci { get; init; }
    internal ValueList<CheckSummary> Checks { get; init; } = [];
    internal string HeadOID { get; init; } = "";
    /// <summary>The head branch (`{branch}`, session discovery); null for issues and until the first refresh after 0.5.0.</summary>
    internal string? HeadRef { get; init; }
    /// <summary>The base branch and the repository's default one (`Stacks`); null until the first refresh that reads them.</summary>
    internal string? BaseRef { get; init; }
    internal string? DefaultBranch { get; init; }
    internal ValueList<ReviewSummary> Reviewers { get; init; } = [];
    internal ValueList<string> RequestedTeams { get; init; } = [];
    internal ValueList<string> Assignees { get; init; } = [];
    /// <summary>null = never reviewed, or I am the author (`Attention.Bucket`).</summary>
    internal MyReview? MyReview { get; init; }
    /// <summary>
    /// Auto-merge enabled or in the merge queue. null for issues, and for pull requests not refreshed since 0.7.0 (the
    /// Poller refreshes those once).
    /// </summary>
    internal bool? AutoMerge { get; init; }
    internal ValueSet<Role> Roles { get; init; } = [];
    internal DateTimeOffset UpdatedAt { get; init; } = Dates.DistantPast;
    internal DateTimeOffset? ClosedAt { get; init; }
    /// <summary>When it was opened on GitHub (session discovery); null until the first refresh after 0.15.1.</summary>
    internal DateTimeOffset? CreatedAt { get; init; }
    /// <summary>Timeline watermark.</summary>
    internal DateTimeOffset LastSeenAt { get; init; } = Dates.DistantPast;
    /// <summary>First in, first out, at most 300.</summary>
    internal ValueList<string> SeenEventIDs { get; init; } = [];
    /// <summary>Newest last, at most 50.</summary>
    internal ValueList<PREvent> Events { get; init; } = [];
    internal DateTimeOffset? LastReadAt { get; init; }
    internal bool Muted { get; init; }
    internal DateTimeOffset? SnoozedUntil { get; init; }
    internal DateTimeOffset? LastReminderAt { get; init; }
    /// <summary>
    /// Dismissed (before 0.16.0: hidden): only under Muted &amp; Dismissed, never counted, quiet, until something new happens on it
    /// (`Attention.BringsBack`).
    /// </summary>
    internal bool Hidden { get; init; }
    /// <summary>Remind Me: when the user asked to be reminded; null = none. Cleared when it fires (`Remind.Fire`).</summary>
    internal DateTimeOffset? RemindAt { get; init; }
    /// <summary>Mark as Unread: unread without an event by someone else. Cleared by mark-read.</summary>
    internal bool MarkedUnread { get; init; }
    /// <summary>An issue or discussion in a repository I watch (`IssueWatch`). Set by the Poller every poll, so `Attention.Bucket` stays settings-free.</summary>
    internal bool Watched { get; init; }
    /// <summary>A pull request that only the watch list found (`AppSettings.TrackPullRequests`), none of my own searches. Ask `IsListOnly`.</summary>
    internal bool FoundByList { get; init; }
    /// <summary>In a repository at level Everything (`IssueWatch.Everything`). Set by the Poller every poll, as `Watched`.</summary>
    internal bool Everything { get; init; }
    /// <summary>Who spoke last on an open issue or discussion in a repository I own (`LastWord`); null elsewhere and until it is read.</summary>
    internal LastWord? LastWord { get; init; }
    /// <summary>Muted by its repository's mute (`RepoMute`), not one by one: Unmute Repository clears it.</summary>
    internal bool MutedByRepo { get; init; }
    /// <summary>
    /// Snoozed from its pop-up (Snooze › In 1 Hour…): the same pop-up comes back once `SnoozedUntil` passes
    /// (`Remind.SnoozeBack`). null = none, and in files from before 0.11.0.
    /// </summary>
    internal SnoozedPopup? SnoozedPopup { get; init; }

    /// <summary>Takes over what I chose on `old`, the same item as another account tracked it.</summary>
    internal TrackedPR KeepChoices(TrackedPR old) => this with
    {
        Muted = old.Muted, MutedByRepo = old.MutedByRepo, Hidden = old.Hidden, MarkedUnread = old.MarkedUnread, LastReadAt = old.LastReadAt,
        SnoozedUntil = old.SnoozedUntil, SnoozedPopup = old.SnoozedPopup, RemindAt = old.RemindAt,
    };

    internal bool IsPullRequest => !IsIssue && !IsDiscussion;
    /// <summary>
    /// A pull request tracked only because its repository is on the watch list: no role for me, no review of mine. It starts and
    /// offers only automations that say so (`AutomationTarget.Watched`), is read again only when it changes, and goes when its repository leaves the list.
    /// </summary>
    internal bool IsListOnly => IsPullRequest && FoundByList && Roles.Count == 0 && MyReview is null;
    /// <summary>Tracked only because its repository is watched: a list-only pull request, or an issue or discussion without a role for me.</summary>
    internal bool IsWatchedOnly => IsListOnly || (!IsPullRequest && Watched && Roles.Count == 0);
    /// <summary>"pull request", "issue", "discussion".</summary>
    internal string Noun => IsIssue ? "issue" : IsDiscussion ? "discussion" : "pull request";
    /// <summary>What a rule's `AppliesTo` calls it.</summary>
    internal AutomationTarget Target => IsDiscussion ? AutomationTarget.Discussions : IsIssue ? AutomationTarget.Issues : IsListOnly ? AutomationTarget.Watched : AutomationTarget.Involved;
    /// <summary>What session links, hooks and commands know it by.</summary>
    internal PRRef Ref => new(Repo, Number, IsDiscussion);

    /// <summary>A key that is not there and may be missing is `false` for the later switches; the older ones are needed, as in Swift.</summary>
    internal static TrackedPR FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("id", Json.Text), o.Need("accountID", Json.Guid), o.Need("firstTrackedAt", Json.IsoDate))
        {
            IsIssue = o.Read("isIssue", Json.Flag) ?? false,
            IsDiscussion = o.Read("isDiscussion", Json.Flag) ?? false,
            Category = o.Read("category", Json.Text),
            Answered = o.Read("answered", Json.Flag),
            StateReason = o.Read("stateReason", Json.Text),
            Repo = o.Need("repo", Json.Text),
            Number = o.Need("number", Json.Int),
            Title = o.Need("title", Json.Text),
            Url = o.Need("url", Json.Url),
            AuthorLogin = o.Need("authorLogin", Json.Text),
            IsDraft = o.Need("isDraft", Json.Flag),
            State = o.Need("state", Json.Word<PRState>),
            ReviewDecision = o.Read("reviewDecision", Json.Text),
            MergeState = o.Need("mergeState", Json.Text),
            Ci = o.Need("ci", Json.Word<CIState>),
            Checks = o.Need("checks", x => Json.List(x, CheckSummary.FromJson)),
            HeadOID = o.Need("headOID", Json.Text),
            HeadRef = o.Read("headRef", Json.Text),
            BaseRef = o.Read("baseRef", Json.Text),
            DefaultBranch = o.Read("defaultBranch", Json.Text),
            Reviewers = o.Need("reviewers", x => Json.List(x, ReviewSummary.FromJson)),
            RequestedTeams = o.Need("requestedTeams", Json.Texts),
            Assignees = o.Need("assignees", Json.Texts),
            MyReview = o.Read("myReview", MyReview.FromJson),
            AutoMerge = o.Read("autoMerge", Json.Flag),
            Roles = o.Need("roles", Json.Words<Role>),
            UpdatedAt = o.Need("updatedAt", Json.IsoDate),
            ClosedAt = o.Read("closedAt", Json.IsoDate),
            CreatedAt = o.Read("createdAt", Json.IsoDate),
            LastSeenAt = o.Need("lastSeenAt", Json.IsoDate),
            SeenEventIDs = o.Need("seenEventIDs", Json.Texts),
            Events = o.Need("events", x => Json.List(x, PREvent.FromJson)),
            LastReadAt = o.Read("lastReadAt", Json.IsoDate),
            Muted = o.Need("muted", Json.Flag),
            SnoozedUntil = o.Read("snoozedUntil", Json.IsoDate),
            LastReminderAt = o.Read("lastReminderAt", Json.IsoDate),
            Hidden = o.Read("hidden", Json.Flag) ?? false,
            RemindAt = o.Read("remindAt", Json.IsoDate),
            MarkedUnread = o.Read("markedUnread", Json.Flag) ?? false,
            Watched = o.Read("watched", Json.Flag) ?? false,
            FoundByList = o.Read("foundByList", Json.Flag) ?? false,
            Everything = o.Read("everything", Json.Flag) ?? false,
            LastWord = o.Read("lastWord", LastWord.FromJson),
            MutedByRepo = o.Read("mutedByRepo", Json.Flag) ?? false,
            SnoozedPopup = o.Read("snoozedPopup", SnoozedPopup.FromJson),
        };
    }

    internal JsonObject ToJson() => Json.Object(
        ("id", Id), ("accountID", AccountID.Upper()), ("isIssue", IsIssue), ("isDiscussion", IsDiscussion), ("category", Category), ("answered", Answered),
        ("stateReason", StateReason), ("repo", Repo), ("number", Number), ("title", Title), ("url", Url.Text), ("authorLogin", AuthorLogin), ("isDraft", IsDraft),
        ("state", State.Raw()), ("reviewDecision", ReviewDecision), ("mergeState", MergeState), ("ci", Ci.Raw()), ("checks", Json.Array(Checks.Select(x => x.ToJson()))),
        ("headOID", HeadOID), ("headRef", HeadRef), ("baseRef", BaseRef), ("defaultBranch", DefaultBranch), ("reviewers", Json.Array(Reviewers.Select(x => x.ToJson()))),
        ("requestedTeams", Json.Array(RequestedTeams)), ("assignees", Json.Array(Assignees)), ("myReview", MyReview?.ToJson()), ("autoMerge", AutoMerge),
        ("roles", Json.Words(Roles)), ("updatedAt", UpdatedAt.Iso()), ("closedAt", ClosedAt?.Iso()), ("createdAt", CreatedAt?.Iso()), ("lastSeenAt", LastSeenAt.Iso()),
        ("seenEventIDs", Json.Array(SeenEventIDs)), ("events", Json.Array(Events.Select(x => x.ToJson()))), ("lastReadAt", LastReadAt?.Iso()), ("muted", Muted),
        ("snoozedUntil", SnoozedUntil?.Iso()), ("lastReminderAt", LastReminderAt?.Iso()), ("firstTrackedAt", FirstTrackedAt.Iso()), ("hidden", Hidden),
        ("remindAt", RemindAt?.Iso()), ("markedUnread", MarkedUnread), ("watched", Watched), ("foundByList", FoundByList), ("everything", Everything),
        ("lastWord", LastWord?.ToJson()), ("mutedByRepo", MutedByRepo), ("snoozedPopup", SnoozedPopup?.ToJson()));
}

/// <summary>
/// The last person (never a bot) to write on an open issue or discussion in a repository I own: its newest comment or reply,
/// else its opening; an empty `Login` when that is nobody or not known. How it is read: `LastWords` (LastWord.cs).
/// </summary>
/// <param name="Waits">Someone else has it and it waits for my reply (`NeedReason.WaitingReply`). Decided when read, which knows my logins.</param>
/// <param name="Seen">The item's `UpdatedAt` it was read at; a later one reads it again.</param>
/// <param name="BotOnly">A bot opened it and no person wrote on it: such an issue waits only with `AppSettings.CountBotIssues`.</param>
internal sealed partial record LastWord(string Login, DateTimeOffset At, bool Waits, DateTimeOffset Seen, bool BotOnly = false)
{
    internal static LastWord FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("login", Json.Text), o.Need("at", Json.IsoDate), o.Need("waits", Json.Flag), o.Need("seen", Json.IsoDate), o.Read("botOnly", Json.Flag) ?? false);
    }
    internal JsonObject ToJson() => Json.Object(("login", Login), ("at", At.Iso()), ("waits", Waits), ("seen", Seen.Iso()), ("botOnly", BotOnly));
}

/// <summary>
/// What a pop-up showed when it was snoozed, to show it again: its events (review reminders are not in `Events`, so they are
/// kept here whole) and when.
/// </summary>
internal sealed record SnoozedPopup(DateTimeOffset At, ValueList<PREvent> Events)
{
    internal static SnoozedPopup FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("at", Json.IsoDate), o.Need("events", x => Json.List(x, PREvent.FromJson)));
    }
    internal JsonObject ToJson() => Json.Object(("at", At.Iso()), ("events", Json.Array(Events.Select(x => x.ToJson()))));
}

internal enum EventKind
{
    Comment, Mentioned, ReviewApproved, ReviewChangesRequested, ReviewCommented, ReviewRequested, Assigned, NewCommits,
    CiPassed, CiFailed, ReadyForReview, ConvertedToDraft, Merged, Closed, Reopened, ReviewDismissed, Retitled, Labeled, ReviewReminder,
    Conflicts, ReadyToMerge, Reminder, IssueOpened, DiscussionOpened, Answered, PullOpened,
}

internal static class EventKindText
{
    extension(EventKind kind)
    {
        /// <summary>Settings label and panel kind word; also `{event_label}` and `pullping hook kinds`.</summary>
        internal string Label => kind switch
        {
            EventKind.Comment => "Comment added",
            EventKind.Mentioned => "Mentioned",
            EventKind.ReviewApproved => "Review approved",
            EventKind.ReviewChangesRequested => "Changes requested",
            EventKind.ReviewCommented => "Review comments",
            EventKind.ReviewRequested => "Review requested",
            EventKind.Assigned => "Assigned to me",
            EventKind.NewCommits => "New commits",
            EventKind.CiPassed => "CI passed",
            EventKind.CiFailed => "CI failed",
            EventKind.ReadyForReview => "Ready for review",
            EventKind.ConvertedToDraft => "Converted to draft",
            EventKind.Merged => "Merged",
            EventKind.Closed => "Closed",
            EventKind.Reopened => "Reopened",
            EventKind.ReviewDismissed => "Review dismissed",
            EventKind.Retitled => "Title changed",
            EventKind.Labeled => "Labels changed",
            EventKind.ReviewReminder => "Reminder: review requested",
            EventKind.Conflicts => "Conflicts",
            EventKind.ReadyToMerge => "Ready to merge",
            EventKind.Reminder => "Reminder",
            EventKind.IssueOpened => "New issue",
            EventKind.DiscussionOpened => "New discussion",
            EventKind.Answered => "Answer marked",
            EventKind.PullOpened => "New pull request",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }
}

/// <param name="Id">
/// GitHub node id, or "ci:&lt;oid&gt;:&lt;state&gt;", "head:&lt;oid&gt;", "conflict:&lt;oid&gt;", "ready:&lt;oid&gt;", "rr:&lt;login&gt;:&lt;date&gt;", "assign:&lt;login&gt;:&lt;date&gt;", "reminder:&lt;date&gt;",
/// "remind:&lt;date&gt;" (Remind Me), "opened:&lt;item id&gt;" (`issueOpened`, `discussionOpened`, `pullOpened`), "reply:&lt;node id&gt;" (a reply to a
/// discussion comment), "answered:&lt;comment id&gt;", "closed:&lt;date&gt;", "reopened:&lt;date&gt;" (discussions).
/// Unique per PR only: key lists that mix PRs by `PrID` + `Id`.
/// </param>
/// <param name="Summary">At most 120 characters, first line of the body.</param>
/// <param name="IsOwn">Silent: my own action, or seeded history of a newly tracked PR. Never notified, never unread.</param>
internal sealed record PREvent(string Id, string PrID, EventKind Kind, string Actor, DateTimeOffset At, string Summary, Url? Url, bool IsOwn)
{
    /// <summary>The summary of a review request to my team when GitHub did not say which.</summary>
    internal const string UnknownTeam = "via team (name unknown)";

    /// <summary>
    /// true = part of a newly tracked pull request's silent seeded history (`IsOwn` too), which the activity log skips.
    /// null otherwise, so state files only grow on those.
    /// </summary>
    internal bool? Seeded { get; init; }
    /// <summary>
    /// true = by a GitHub App (a bot) or CI's result (`CiPassed`, `CiFailed`): no person. With `AppSettings.IgnoreBots` such an
    /// event is silent (`IsOwn` too). null otherwise, so state files only grow on those.
    /// </summary>
    internal bool? Bot { get; init; }
    /// <summary>true = by a bot, where `IgnoreBots` does not silence it (a push, a merge, a label): quiet on what I only watch. null otherwise.</summary>
    internal bool? App { get; init; }
    /// <summary>
    /// The body as plain text, at most 400 characters (`PopupText.Excerpt`; a mention's paragraph naming me first): the pop-up's quote.
    /// null for events without text, and on events from before 0.11.0 (the pop-up then shows `Summary`).
    /// </summary>
    internal string? Excerpt { get; init; }
    /// <summary>The file a review's inline comment is on, when the review has no text of its own ("in a review on &lt;path&gt;").</summary>
    internal string? Path { get; init; }

    internal static PREvent FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("id", Json.Text), o.Need("prID", Json.Text), o.Need("kind", Json.Word<EventKind>), o.Need("actor", Json.Text), o.Need("at", Json.IsoDate),
            o.Need("summary", Json.Text), o.Read("url", Json.Url), o.Need("isOwn", Json.Flag))
        {
            Seeded = o.Read("seeded", Json.Flag), Bot = o.Read("bot", Json.Flag), App = o.Read("app", Json.Flag), Excerpt = o.Read("excerpt", Json.Text), Path = o.Read("path", Json.Text),
        };
    }

    internal JsonObject ToJson() => Json.Object(("id", Id), ("prID", PrID), ("kind", Kind.Raw()), ("actor", Actor), ("at", At.Iso()), ("summary", Summary), ("url", Url?.Text),
        ("isOwn", IsOwn), ("seeded", Seeded), ("bot", Bot), ("app", App), ("excerpt", Excerpt), ("path", Path));
}

/// <summary>
/// `state.json`. Its own properties can be set, because `StateStore.Update` hands out a copy to change (Swift's `inout`); everything in it is
/// changed with `with`.
/// </summary>
internal sealed record TrackedState
{
    internal ValueMap<string, TrackedPR> Prs { get; set; } = [];
    internal ValueSet<string> IgnoredIDs { get; set; } = [];
    internal ValueSet<Guid> BaselinedAccounts { get; set; } = [];
    /// <summary>Accounts whose issues have had their silent first sync; null in files from before issue tracking.</summary>
    internal ValueSet<Guid>? BaselinedIssueAccounts { get; set; }
    internal ValueMap<Guid, DateTimeOffset> LastPollAt { get; set; } = [];
    /// <summary>Per account, watch pattern: when PullPing first polled it (`IssueWatch.Since`); null in files from before.</summary>
    internal ValueMap<Guid, ValueMap<string, DateTimeOffset>>? WatchedSince { get; set; }
    /// <summary>The same two for discussions, which are switched on apart from issues (`AppSettings.TrackDiscussions`).</summary>
    internal ValueSet<Guid>? BaselinedDiscussionAccounts { get; set; }
    internal ValueMap<Guid, ValueMap<string, DateTimeOffset>>? DiscussionsSince { get; set; }
    /// <summary>The last poll that read all of an account's changed discussions: apart from `LastPollAt`, since they can fail alone.</summary>
    internal ValueMap<Guid, DateTimeOffset>? DiscussionsPolledAt { get; set; }
    /// <summary>`WatchedSince` for pull requests (`AppSettings.TrackPullRequests`); null while that is off.</summary>
    internal ValueMap<Guid, ValueMap<string, DateTimeOffset>>? PullsSince { get; set; }
    /// <summary>Muted repositories, `owner/name` lowercased (`RepoMute`); null in files from before.</summary>
    internal ValueSet<string>? MutedRepos { get; set; }

    internal static TrackedState FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        static ValueSet<Guid> Ids(JsonNode? x) => Json.Set(x, Json.Guid);
        static ValueMap<Guid, DateTimeOffset> Days(JsonNode? x) => Json.GuidMap(x, Json.IsoDate);
        static ValueMap<Guid, ValueMap<string, DateTimeOffset>> Since(JsonNode? x) => Json.GuidMap(x, y => Json.Map(y, Json.IsoDate));
        return new()
        {
            Prs = o.Need("prs", x => Json.Map(x, TrackedPR.FromJson)),
            IgnoredIDs = o.Need("ignoredIDs", Json.TextSet),
            BaselinedAccounts = o.Need("baselinedAccounts", Ids),
            BaselinedIssueAccounts = o.Read("baselinedIssueAccounts", Ids),
            LastPollAt = o.Need("lastPollAt", Days),
            WatchedSince = o.Read("watchedSince", Since),
            BaselinedDiscussionAccounts = o.Read("baselinedDiscussionAccounts", Ids),
            DiscussionsSince = o.Read("discussionsSince", Since),
            DiscussionsPolledAt = o.Read("discussionsPolledAt", Days),
            PullsSince = o.Read("pullsSince", Since),
            MutedRepos = o.Read("mutedRepos", Json.TextSet),
        };
    }

    internal JsonObject ToJson()
    {
        static JsonNode? Ids(ValueSet<Guid>? x) => x is null ? null : Json.Sorted(x.Select(id => id.Upper()));
        static JsonNode? Days(ValueMap<Guid, DateTimeOffset>? x) => x is null ? null : Json.GuidMap(x, y => y.Iso());
        static JsonNode? Since(ValueMap<Guid, ValueMap<string, DateTimeOffset>>? x) => x is null ? null : Json.GuidMap(x, y => Json.Map(y, z => z.Iso()));
        return Json.Object(("prs", Json.Map(Prs, x => x.ToJson())), ("ignoredIDs", Json.Sorted(IgnoredIDs)), ("baselinedAccounts", Ids(BaselinedAccounts)),
            ("baselinedIssueAccounts", Ids(BaselinedIssueAccounts)), ("lastPollAt", Days(LastPollAt)), ("watchedSince", Since(WatchedSince)),
            ("baselinedDiscussionAccounts", Ids(BaselinedDiscussionAccounts)), ("discussionsSince", Since(DiscussionsSince)),
            ("discussionsPolledAt", Days(DiscussionsPolledAt)), ("pullsSince", Since(PullsSince)), ("mutedRepos", MutedRepos is null ? null : Json.Sorted(MutedRepos)));
    }
}
