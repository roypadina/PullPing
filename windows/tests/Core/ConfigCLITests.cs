// TestRequestsQueue checks mode 0600 on Unix. Windows request files have no POSIX permission bits.
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class ConfigCLITests : IDisposable
{
    private readonly Prefs prefs = Prefs.Memory();
    private readonly TestFolder dir = new();
    private readonly AutomationStore store = new(null);

    public void Dispose() => dir.Dispose();

    private CliResult Run(string[] line, TrackedState? state = null, bool running = true) =>
        AutomationCLI.Run(line, store, dir.Env(("PULLPING_REQUESTS", dir.Path)), T0,
            state: () => state ?? new(), prefs: prefs, appRunning: () => running);

    private AppSettings Saved => prefs.Settings;

    [Fact]
    public void TestEveryKeyRoundTrips()
    {
        var full = new AppSettings { PausedUntil = T0 };
        var keys = Setting.All.Where(s => s.Covers == [$"AppSettings.{s.Key}"]).Select(s => s.Key).ToArray();
        Assert.Equal(keys.Concat(["showMenuBarIcon", "styles", "otherStyles"]).Order(StringComparer.Ordinal),
            full.ToJson().Select(pair => pair.Key).Order(StringComparer.Ordinal));
        prefs.Set(DefaultsKey.Settings, full.ToJson());
        foreach (var key in keys)
        {
            var got = Run(["settings", "get", key, "--json"]);
            Assert.True(got.Status == 0, $"{key}: {got.Error}");
            var set = Run(["settings", "set", key, got.Output]);
            Assert.True(set.Status == 0, $"{key}: {set.Error}");
            Assert.Equal(full, Saved);
        }
        Assert.Contains("ignoreBots", Run(["settings", "list"]).Output);
        Assert.DoesNotContain("otherStyles", Run(["settings", "list"]).Output);
    }

    [Fact]
    public void TestSetValidatesAndResets()
    {
        Assert.Equal("ignoreBots = true", Run(["settings", "set", "ignoreBots", "true"]).Output);
        Assert.True(Saved.IgnoreBots);
        Assert.Equal(1, Run(["settings", "set", "nope", "1"]).Status);
        Assert.Equal(1, Run(["settings", "set", "styles", "{}"]).Status);
        Assert.Equal(1, Run(["settings", "set", "playSound", "loud"]).Status);
        Assert.Equal(1, Run(["settings", "set", "groupRows", "sideways"]).Status);
        Assert.Equal(1, Run(["settings", "set", "activityDays", "0"]).Status);
        Assert.Equal(0, Run(["settings", "set", "activityDays", "90"]).Status);
        Assert.Equal(0, Run(["settings", "set", "ntfyTopic", "team-prs"]).Status);
        Assert.Equal("team-prs", Saved.NtfyTopic);
        Assert.Equal("team-…", Run(["settings", "get", "ntfyTopic"]).Output);  // the Mac prints it whole; on a public server it is the password
        Assert.Contains("\"team-…\"", Run(["settings", "list"]).Output);
        Assert.DoesNotContain("team-prs", Run(["settings", "list", "--json"]).Output);
        Assert.Equal("abc…", AutomationCLI.MaskedTopic("abcdef"));
        Assert.Equal("lon…", AutomationCLI.MaskedTopic("longsecretname-x"));
        Assert.Equal(0, Run(["settings", "set", "needStyles", """{"mentioned":"off"}""", "--merge"]).Status);
        Assert.Equal(NotificationStyle.Off, Saved.NeedStyle(NeedReason.Mentioned));
        Assert.Equal(NotificationStyle.Alert, Saved.NeedStyle(NeedReason.ToReview));
        Assert.Equal(2, Run(["settings", "set", "playSound", "true", "--merge"]).Status);
        Assert.Equal(0, Run(["settings", "reset", "needStyles"]).Status);
        Assert.Equal(new AppSettings().NeedStyles, Saved.NeedStyles);
        Assert.True(Saved.IgnoreBots);
    }

    [Fact]
    public void TestDatesAsISO()
    {
        Assert.Equal(0, Run(["settings", "set", "pausedUntil", Iso(T0)]).Status);
        Assert.Equal(T0, Saved.PausedUntil);
        Assert.Equal(Iso(T0), Run(["settings", "get", "pausedUntil"]).Output);
        Assert.Equal(1, Run(["settings", "set", "pausedUntil", "soon"]).Status);
        Assert.Equal(0, Run(["settings", "set", "pausedUntil", "null"]).Status);
        Assert.Null(Saved.PausedUntil);
    }

    [Fact]
    public void TestSettingsThreeWayMerge()
    {
        var old = new AppSettings();
        var disk = old with { IgnoreBots = true, AutoHideSeconds = 12 };
        var updated = old with { PlaySound = false, AutoHideSeconds = 20 };
        var merged = AppSettings.Merged(disk.ToJson(), old, updated);
        Assert.True(merged.IgnoreBots);
        Assert.False(merged.PlaySound);
        Assert.Equal(20, merged.AutoHideSeconds);
        Assert.Equal(updated, AppSettings.Merged(null, old, updated));
    }

    [Fact]
    public void TestAccounts()
    {
        var a = new Account("dana");
        var b = new Account("dana-work", label: "Work", authKind: AuthKind.Oauth);
        prefs.Set(DefaultsKey.Accounts, Json.Array([a.ToJson(), b.ToJson()]));
        var list = Run(["accounts", "list", "--json"]).Output;
        Assert.Contains("dana-work", list);
        Assert.DoesNotContain(a.TokenService, list);
        Assert.Equal("DANA: off", Run(["accounts", "disable", "DANA"]).Output);
        var stored = Assert.IsType<System.Text.Json.Nodes.JsonArray>(prefs.Get(DefaultsKey.Accounts));
        Assert.Equal([false, true], Json.List(stored, Account.FromJson).Select(a => a.Enabled));
        Assert.Equal(1, Run(["accounts", "enable", "nobody"]).Status);
        var renamed = new[] { a, b with { Label = "Job" } };
        Assert.Equal([false, true], Account.Merged(stored, [a, b], renamed).Select(a => a.Enabled));
        Assert.Equal(["", "Job"], Account.Merged(stored, [a, b], renamed).Select(a => a.Label));
    }

    [Fact]
    public void TestRequestsQueue()
    {
        var pr = new TrackedPR("PR_1", Guid.NewGuid(), T0) { Repo = "octo-org/widgets", Number = 12 };
        var state = new TrackedState { Prs = ValueMap.Of((pr.Id, pr)) };
        Assert.Equal("Queued: pr mute octo-org/widgets#12. PullPing applies it within 30 seconds.",
            Run(["pr", "mute", "https://github.com/octo-org/widgets/pull/12"], state).Output);
        Assert.EndsWith("it applies this at its next launch.",
            Run(["pr", "snooze", "octo-org/widgets#12", "1h"], state, running: false).Output);
        Assert.Equal(2, Run(["pr", "snooze", "octo-org/widgets#12", "2h"], state).Status);
        Assert.Equal(1, Run(["dismiss", "octo-org/widgets#13"], state).Status);
        Assert.Equal(0, Run(["dismiss", "https://github.com/octo-org/widgets/pull/12"], state).Status);
        Assert.Equal(0, Run(["undismiss", "octo-org/widgets#12"], state).Status);
        Assert.Equal(0, Run(["pr", "hide", "octo-org/widgets#12"], state).Status);
        Assert.Contains("undismiss", Run(["dismiss", "--help"]).Output);
        Assert.Equal(0, Run(["repos", "mute", "Octo-Org/Widgets"], state).Status);
        var pending = StateRequest.Pending(dir.Path);
        Assert.Equal([StateRequest.Actions.Mute, StateRequest.Actions.Snooze, StateRequest.Actions.Dismiss,
            StateRequest.Actions.Undismiss, StateRequest.Actions.Dismiss, StateRequest.Actions.MuteRepo], pending.Select(x => x.Request.Action));
        Assert.Equal(Enumerable.Repeat("octo-org/widgets#12", 5).Append("octo-org/widgets"), pending.Select(x => x.Request.Target));
        Assert.Equal("1h", pending[1].Request.Snooze);
        Assert.Equal((ValueSet<string>)["PR_1"], pending[0].Request.Ids(state));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(pending[0].File));
        Assert.Equal(0, Run(["repos", "exclude", "octo-org/legacy"], state).Status);
        Assert.Equal((ValueList<string>)["octo-org/legacy"], Saved.ExcludedIssueRepos);
        Assert.Equal(0, Run(["repos", "include", "OCTO-ORG/legacy"], state).Status);
        Assert.Empty(Saved.ExcludedIssueRepos);
    }
}
