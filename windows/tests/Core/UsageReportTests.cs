using static PullPing.TestSupport;
using static PullPing.ActivityEntry.UsageAction;

namespace PullPing.Tests;

public sealed class UsageReportTests
{
    private static ActivityEntry Popup(ActivityEntry.UsageAction usage, NeedReason? need, EventKind kind, double seconds,
        DateTimeOffset? at = null) => ActivityEntry.OfUsage(usage, at ?? T0, AlertStyle.Hairline, need, kind, seconds: seconds);

    [Fact]
    public void TestAggregatesPopupsAndRuns()
    {
        using var folder = new TestFolder();
        var pr = new TrackedPR("PR_1", Guid.NewGuid(), T0) { Repo = "octo-org/widgets" };
        var rule = new Automation("Fix CI", [EventKind.CiFailed], folder.Path, createdAt: T0);
        var asked = ActivityEntry.OfRun(rule, pr, Me, EventKind.CiFailed, null, T0) with { Ok = null };
        ActivityEntry[] entries =
        [
            Popup(Open, NeedReason.ToReview, EventKind.ReviewRequested, 10),
            Popup(Open, NeedReason.ToReview, EventKind.ReviewRequested, 30),
            Popup(ActivityEntry.UsageAction.Snooze, NeedReason.ToReview, EventKind.ReviewRequested, 2),
            Popup(AutoHidden, NeedReason.ToReview, EventKind.ReviewRequested, 8),
            Popup(Resolved, NeedReason.ToReview, EventKind.NewCommits, 60),
            Popup(Dismissed, null, EventKind.Merged, 1),
            Popup(Open, NeedReason.CiFailed, EventKind.CiFailed, 5, T0.AddDays(-40)),
            ActivityEntry.OfUsage(WindowOpened, T0),
            ActivityEntry.OfRun(rule, pr, Me, EventKind.CiFailed, null, T0),
            ActivityEntry.OfRun(rule, pr, Me, EventKind.CiFailed, "no folder", T0),
            asked,
            ActivityEntry.OfBackground("Review in Background", ActivityEntry.Stages.Started, pr, Me, "R1", T0),
            ActivityEntry.OfBackground("Review in Background", ActivityEntry.Stages.Ready, pr, Me, "R1", T0),
            ActivityEntry.OfSetting("Background Runs", "Turned on", "", T0),
        ];
        var report = UsageReport.Make(entries, T0.AddDays(-30));
        var review = report.ByReason.FirstOrDefault(row => row.Name == NeedReason.ToReview.Raw());
        Assert.Equal(new UsageReport.Row("to review")
        {
            Shown = 5, Acted = 3, Ignored = 1, Resolved = 1, TopActions = ["open", "snooze"], MedianSecondsToAct = 10,
        }, review);
        Assert.Equal(["to review", "update"], report.ByReason.Select(row => row.Name));
        Assert.Equal(["reviewRequested", "merged", "newCommits"], report.ByKind.Select(row => row.Name));
        Assert.Equal(10, report.ByKind.FirstOrDefault()?.MedianSecondsToAct);
        Assert.Equal((ValueList<UsageReport.RuleRow>)
        [
            new("Fix CI") { Runs = 3, Ok = 1, Failed = 1, NotStarted = 1 },
            new("Review in Background") { Runs = 1, Ok = 1 },
        ], report.Automations);
        Assert.Equal(1, report.WindowOpened);
        Assert.Contains("to review", report.Text);
        Assert.Equal(1, UsageReport.Make(entries, null).ByReason.FirstOrDefault(row => row.Name == "CI failed")?.Shown);
    }

    [Fact]
    public void TestUsageLinesStayPrivateAndOutOfActivity()
    {
        using var dir = new TestFolder();
        var file = dir["activity.jsonl"];
        var entry = Popup(Open, NeedReason.Mentioned, EventKind.Mentioned, 3);
        ActivityLog.Write([entry], file);
        Assert.Equal((ValueList<ActivityEntry>)[entry], ActivityLog.Read(file));
        Assert.Equal(["", ""], new[] { entry.Title, entry.Repo });
        Assert.Null(entry.Summary);
        var env = dir.Env(("PULLPING_ACTIVITY", file));
        var store = new AutomationStore(null);
        Assert.Equal("No activity.", AutomationCLI.Run(["activity"], store, env, T0).Output);
        var report = Json.Object(Json.Parse(AutomationCLI.Run(["analytics", "--json"], store, env, T0).Output));
        Assert.Equal(1, Json.Int(Json.Array(report["byReason"])[0]?["acted"]));
    }
}
