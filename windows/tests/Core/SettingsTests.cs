using System.Text;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class SettingsTests
{
    [Fact]
    public void TestDefaultsAndStyles()
    {
        var settings = new AppSettings();
        Assert.Equal([3, 3, 60, 8], [settings.PollIntervalMinutes, settings.RetentionDays, settings.ReminderMinutes, settings.AutoHideSeconds]);
        Assert.Equal(NotificationStyle.Alert, settings.Style(kind: EventKind.CiFailed, mine: true));
        Assert.Equal(NotificationStyle.Banner, settings.Style(kind: EventKind.Comment, mine: true));
        Assert.Equal(NotificationStyle.Alert, settings.Style(kind: EventKind.Mentioned, mine: false));
        Assert.Equal(NotificationStyle.Banner, settings.Style(kind: EventKind.ReviewApproved, mine: false));
        Assert.Equal(NotificationStyle.Off, settings.Style(kind: EventKind.CiPassed, mine: false));
        Assert.Equal(NotificationStyle.Alert, settings.Style(kind: EventKind.ReviewReminder, mine: false));  // follows reviewRequested
        var changed = settings;
        changed = changed with { OtherStyles = changed.OtherStyles.SetItem(EventKind.ReviewRequested, NotificationStyle.Banner) };
        var data = changed.ToJson();
        Assert.Contains("\"reviewRequested\":\"banner\"", Json.Write(data, JsonStyle.Compact));  // keyed object, not a pair array
        var decoded = AppSettings.FromJson(Json.Parse(Json.Bytes(data, JsonStyle.Compact)));
        Assert.Equal(changed, decoded);
        Assert.Equal(NotificationStyle.Banner, decoded.Style(kind: EventKind.ReviewReminder, mine: false));
    }

    // Every field survives a round trip: catches a key missing from the hand-written `init(from:)`.
    [Fact]
    public void TestEveryFieldRoundTrips()
    {
        var settings = new AppSettings();
        settings = settings with { PollIntervalMinutes = 10 };
        settings = settings with { RetentionDays = 7 };
        settings = settings with { ReminderMinutes = 15 };
        settings = settings with { AutoHideSeconds = 20 };
        settings = settings with { PlaySound = false };
        settings = settings with { NotificationsEnabled = false };
        settings = settings with { ShowMenuBarIcon = false };
        settings = settings with { Styles = settings.Styles.SetItem(EventKind.Comment, NotificationStyle.Off) };
        settings = settings with { OtherStyles = settings.OtherStyles.SetItem(EventKind.Merged, NotificationStyle.Alert) };
        settings = settings with { InboxLayout = InboxLayout.PerAccount };
        settings = settings with { BadgeMode = BadgeMode.Off };
        settings = settings with { PausedUntil = T0 };
        settings = settings with { NtfyServer = "https://ntfy.example.com" };
        settings = settings with { NtfyTopic = "team-prs" };
        settings = settings with { PhoneMine = [EventKind.CiFailed, EventKind.Merged] };
        settings = settings with { PhoneOthers = [EventKind.ReviewRequested] };
        settings = settings with { NeedStyles = settings.NeedStyles.SetItem(NeedReason.TeamToReview, NotificationStyle.Off) };
        settings = settings with { BadgeReasons = [NeedReason.ToReview, NeedReason.Reminder] };
        settings = settings with { MarkReadSeconds = -1 };
        settings = settings with { SingleKeyShortcuts = false };
        settings = settings with { MenuBarDot = false };
        settings = settings with { AlertStyles = settings.AlertStyles.SetItem(PopupCase.Note, AlertStyle.Capsule) };
        settings = settings with { GroupRows = GroupRows.AlwaysExpanded };
        settings = settings with { IgnoreBots = true };
        Assert.Equal(settings, AppSettings.FromJson(settings.ToJson()));
    }

    [Fact]
    public void TestIgnoreBotsDefaultsOff()
    {
        Assert.False(AppSettings.FromJson(Json.Parse("{}")).IgnoreBots);
    }

    // Nobody chose: the Island for every case.
    [Fact]
    public void TestAlertStyleLadder()
    {
        var settings = new AppSettings();
        Assert.True(settings.AlertStyles.Count == 0);
        foreach (var c in RawValue.All<PopupCase>())
        {
            Assert.Equal(AlertStyle.Island, settings.AlertStyleFor(c));
        }
    }

    // Unknown cases and styles drop to the default; a wrong type never throws (that would reset every setting).
    [Fact]
    public void TestAlertStylesLenientDecode()
    {
        AppSettings Decode(string json) => AppSettings.FromJson(Json.Parse(json));
        var s = Decode("""{"alertStyles":{"review":"island","fix":"classic","bogus":"capsule","ready":"digest"}}""");
        Assert.Equal(AlertStyle.Island, s.AlertStyleFor(PopupCase.Review));
        Assert.Equal(AlertStyle.Island, s.AlertStyleFor(PopupCase.Fix));
        Assert.Equal(AlertStyle.Island, s.AlertStyleFor(PopupCase.Ready));  // Digest is never a per-case style
        Assert.Single(s.AlertStyles);
        Assert.Equal(GroupRows.ClickToExpand, s.GroupRows);  // saved before the group block: Click to expand
        foreach (var json in new[] { """{"alertStyles":"island","pollIntervalMinutes":10}""", """{"alertStyles":{"review":3},"pollIntervalMinutes":10}""" })
        {
            var t = Decode(json);
            Assert.Equal(AlertStyle.Island, t.AlertStyleFor(PopupCase.Review));
            Assert.Equal(10, t.PollIntervalMinutes);
        }
    }

    // 0.10.0: the Group bursts switch is gone (two or more is always a group) and the "N more" summary's style with it; both
    // are dropped silently, and a bad Updates-in-a-group value keeps the default.
    [Fact]
    public void TestGroupBurstsMigrates()
    {
        var old = AppSettings.FromJson(Json.Parse("""{"groupBursts":false,"alertStyles":{"more":"capsule","fix":"island"},"pollIntervalMinutes":10}"""));
        Assert.Equal(GroupRows.ClickToExpand, old.GroupRows);
        Assert.Equal(ValueMap.Of<PopupCase, AlertStyle>((PopupCase.Fix, AlertStyle.Island)), old.AlertStyles);
        Assert.Equal(10, old.PollIntervalMinutes);
        var saved = Json.Write(old.ToJson(), JsonStyle.Compact);
        Assert.False(saved.Contains("groupBursts"), saved);
        Assert.True(saved.Contains("\"groupRows\":\"clickToExpand\""), saved);
        var bad = AppSettings.FromJson(Json.Parse("""{"groupRows":"sideways","pollIntervalMinutes":10}"""));
        Assert.Equal(GroupRows.ClickToExpand, bad.GroupRows);
        Assert.Equal(10, bad.PollIntervalMinutes);
    }

    [Fact]
    public void TestAlertStylesEncodeAsObject()
    {
        var settings = new AppSettings();
        settings = settings with { AlertStyles = ValueMap.Of<PopupCase, AlertStyle>((PopupCase.Comments, AlertStyle.Hairline)) };
        var json = Json.Write(settings.ToJson(), JsonStyle.Compact);
        Assert.True(json.Contains("\"alertStyles\":{\"comments\":\"hairline\"}"), json);
        Assert.Equal(settings, AppSettings.FromJson(Json.Parse(json)));
    }

    [Fact]
    public void TestPopupCaseOfReason()
    {
        ValueMap<NeedReason, PopupCase> expected = ValueMap.Of<NeedReason, PopupCase>((NeedReason.ToReview, PopupCase.Review), (NeedReason.ReReview, PopupCase.Review), (NeedReason.TeamToReview, PopupCase.Review), (NeedReason.ChangesRequested, PopupCase.Fix), (NeedReason.CiFailed, PopupCase.Fix), (NeedReason.Conflicts, PopupCase.Fix), (NeedReason.Mentioned, PopupCase.Direct), (NeedReason.Assigned, PopupCase.Direct), (NeedReason.ToTriage, PopupCase.Direct), (NeedReason.Reminder, PopupCase.Direct), (NeedReason.ReadyToMerge, PopupCase.Ready), (NeedReason.NewComments, PopupCase.Comments), (NeedReason.WaitingReply, PopupCase.Update), (NeedReason.Update, PopupCase.Update));
        foreach (var reason in RawValue.All<NeedReason>())
        {
            Assert.Equal(expected.Find(reason), PopupCase.Of(reason));
        }
        Assert.Equal(PopupCase.Update, PopupCase.Of(null));
    }

    [Fact]
    public void TestNeedStyles()
    {
        var settings = new AppSettings();
        Assert.Equal([NotificationStyle.Alert, NotificationStyle.Alert, NotificationStyle.Alert, NotificationStyle.Alert, NotificationStyle.Banner, NotificationStyle.Alert, NotificationStyle.Alert, NotificationStyle.Alert, NotificationStyle.Alert, NotificationStyle.Banner, NotificationStyle.Banner, NotificationStyle.Banner, NotificationStyle.Off, NotificationStyle.Banner], RawValue.All<NeedReason>().Select(settings.NeedStyle));  // NeedReason order; waitingReply never alerts
        Assert.Equal(AppSettings.DefaultNeedStyles, AppSettings.NeedStylesFrom(mine: AppSettings.DefaultStyles, others: AppSettings.DefaultOtherStyles));  // an untouched 0.6 setup gets exactly the new defaults
        var data = settings.ToJson();
        Assert.Contains("\"to re-review\":\"alert\"", Json.Write(data, JsonStyle.Compact));  // keyed object
    }

    // Before 0.7.0 panels were styled per kind: each reason takes the stronger style of its kinds, Off stays Off.
    [Fact]
    public void TestNeedStylesMigrateFromKindStyles()
    {
        var json = """
        { "styles": { "reviewChangesRequested": "banner", "ciFailed": "off", "comment": "alert", "reviewApproved": "off", "ciPassed": "off" },
          "otherStyles": { "reviewRequested": "off", "mentioned": "banner", "assigned": "off" },
          "badgeReasons": ["to review", "CI failed"], "trackIssues": true }
        """;
        var s = AppSettings.FromJson(Json.Parse(json));
        Assert.Equal(ValueMap.Of<NeedReason, NotificationStyle>((NeedReason.ToReview, NotificationStyle.Off), (NeedReason.ReReview, NotificationStyle.Off), (NeedReason.TeamToReview, NotificationStyle.Off), (NeedReason.ChangesRequested, NotificationStyle.Banner), (NeedReason.CiFailed, NotificationStyle.Off), (NeedReason.Conflicts, NotificationStyle.Banner), (NeedReason.Mentioned, NotificationStyle.Banner), (NeedReason.Assigned, NotificationStyle.Banner), (NeedReason.NewComments, NotificationStyle.Alert), (NeedReason.ReadyToMerge, NotificationStyle.Off), (NeedReason.Reminder, NotificationStyle.Alert), (NeedReason.ToTriage, NotificationStyle.Alert), (NeedReason.Update, NotificationStyle.Banner)), s.NeedStyles);
        Assert.Equal([NeedReason.ToReview, NeedReason.CiFailed, NeedReason.ReReview, NeedReason.Conflicts, NeedReason.Reminder, NeedReason.ToTriage, NeedReason.WaitingReply], s.BadgeReasons);  // new reasons start counted
        // New comments fire on my pull requests only: others' comment style doesn't turn it back on.
        Assert.Equal(NotificationStyle.Off, AppSettings.NeedStylesFrom(mine: ValueMap.Of<EventKind, NotificationStyle>((EventKind.Comment, NotificationStyle.Off), (EventKind.ReviewCommented, NotificationStyle.Off)), others: ValueMap.Of<EventKind, NotificationStyle>((EventKind.Comment, NotificationStyle.Alert))).Find(NeedReason.NewComments));
        Assert.Equal(NotificationStyle.Alert, AppSettings.NeedStylesFrom(mine: ValueMap.Of<EventKind, NotificationStyle>((EventKind.Comment, NotificationStyle.Off), (EventKind.ReviewCommented, NotificationStyle.Alert)), others: []).Find(NeedReason.NewComments));
        var later = s;
        later = later with { BadgeReasons = later.BadgeReasons.Remove(NeedReason.ReReview) };
        later = later with { NeedStyles = later.NeedStyles.SetItem(NeedReason.ToReview, NotificationStyle.Alert) };
        var again = AppSettings.FromJson(later.ToJson());
        Assert.Equal([NeedReason.ToReview, NeedReason.CiFailed, NeedReason.Conflicts, NeedReason.Reminder, NeedReason.ToTriage, NeedReason.WaitingReply], again.BadgeReasons);  // migrates once
        Assert.Equal(NotificationStyle.Alert, again.NeedStyle(NeedReason.ToReview));
        Assert.Equal(NotificationStyle.Off, again.NeedStyle(NeedReason.ReReview));
    }

    // Issues in my repositories: on by default, no other repositories; files saved before it (0.6.1, 0.7.0 dev) take the
    // defaults and start counting `toTriage`, which alerts; an unticked `toTriage` stays unticked.
    [Fact]
    public void TestWatchedIssuesDefaults()
    {
        Assert.True(new AppSettings().WatchOwnedIssues);
        Assert.Equal([], new AppSettings().WatchedIssueRepos);
        Assert.Equal(NotificationStyle.Alert, new AppSettings().NeedStyle(NeedReason.ToTriage));
        byte[][] blobs = [Fixture.Read("v061-settings"), Encoding.UTF8.GetBytes("""{ "needStyles": { "to review": "banner" }, "badgeReasons": ["to review"], "trackIssues": true }""")];
        foreach (var old in blobs.Select(x => AppSettings.FromJson(Json.Parse(x))))
        {
            Assert.True(old.WatchOwnedIssues);
            Assert.Equal([], old.WatchedIssueRepos);
            Assert.True(old.BadgeReasons.Contains(NeedReason.ToTriage));
            Assert.Equal(NotificationStyle.Alert, old.NeedStyle(NeedReason.ToTriage));
        }
        var mine = new AppSettings();
        mine = mine with { BadgeReasons = mine.BadgeReasons.Remove(NeedReason.ToTriage) };
        mine = mine with { WatchOwnedIssues = false }; mine = mine with { WatchedIssueRepos = ["octo-org/*"] };
        var again = AppSettings.FromJson(mine.ToJson());
        Assert.Equal(mine, again);
        Assert.False(again.BadgeReasons.Contains(NeedReason.ToTriage));
    }

    // Saved before the menu-bar dot: it starts on.
    [Fact]
    public void TestMenuBarDotDefaultsOn()
    {
        Assert.True(new AppSettings().MenuBarDot);
        Assert.True(AppSettings.FromJson(Json.Parse("""{ "badgeMode": "needsMe" }""")).MenuBarDot);
    }

    // Mark as read when selected and single-key shortcuts: defaults, and files saved before them take the defaults; a
    // reminder I set always counts and always alerts.
    [Fact]
    public void TestTriageDefaults()
    {
        var fresh = new AppSettings();
        Assert.Equal(0, fresh.MarkReadSeconds);
        Assert.True(fresh.SingleKeyShortcuts);
        Assert.Equal([0, 1, 2, 5, -1], AppSettings.MarkReadOptions);
        var old = AppSettings.FromJson(Json.Parse(Fixture.Read("v061-settings")));
        Assert.Equal(0, old.MarkReadSeconds);
        Assert.True(old.SingleKeyShortcuts);
        Assert.True(old.BadgeReasons.Contains(NeedReason.Reminder));
        Assert.Equal(NotificationStyle.Alert, old.NeedStyle(NeedReason.Reminder));
        // A 0.7.0 dev build's file: needStyles without the key, badgeReasons without the reason.
        var dev = AppSettings.FromJson(Json.Parse("""{ "needStyles": { "to review": "banner" }, "badgeReasons": ["to review"], "trackIssues": true }"""));
        Assert.Equal([NeedReason.ToReview, NeedReason.Reminder, NeedReason.ToTriage, NeedReason.WaitingReply], dev.BadgeReasons);
        Assert.Equal(NotificationStyle.Alert, dev.NeedStyle(NeedReason.Reminder));
        var never = fresh;
        never = never with { MarkReadSeconds = -1 };
        Assert.Equal(-1, AppSettings.FromJson(never.ToJson()).MarkReadSeconds);
    }
}
