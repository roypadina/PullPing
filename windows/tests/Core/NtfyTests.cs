using static PullPing.TestSupport;
using static PullPing.FakeTransport;

namespace PullPing.Tests;

public sealed class NtfyTests
{
    private static TrackedPR Pr(bool author = false) => new("PR_1", Guid.NewGuid(), T0)
    {
        Roles = author ? [Role.Author] : [Role.ReviewRequested],
    };

    private static PREvent Event(EventKind kind, bool own = false) => new("e", "PR_1", kind, "alice", T0, "", null, own);

    private static AppSettings Settings => new()
    {
        NtfyTopic = "team-prs",
        PhoneMine = [EventKind.CiFailed],
        PhoneOthers = [EventKind.ReviewRequested],
    };

    [Fact]
    public void TestSendDecision()
    {
        var settings = Settings;
        Assert.True(settings.PushesToPhone(Event(EventKind.CiFailed), Pr(author: true), T0));
        Assert.False(settings.PushesToPhone(Event(EventKind.CiFailed), Pr(), T0)); // Others use their own set.
        Assert.True(settings.PushesToPhone(Event(EventKind.ReviewRequested), Pr(), T0));
        Assert.True(settings.PushesToPhone(Event(EventKind.ReviewReminder), Pr(), T0)); // Follows reviewRequested.
        Assert.False(settings.PushesToPhone(Event(EventKind.ReviewRequested, own: true), Pr(), T0));

        var offDesktop = settings with { OtherStyles = settings.OtherStyles.SetItem(EventKind.ReviewRequested, NotificationStyle.Off) };
        Assert.True(offDesktop.PushesToPhone(Event(EventKind.ReviewRequested), Pr(), T0)); // Independent of the panel style.

        var hidden = Pr() with { Hidden = true };
        Assert.False(settings.PushesToPhone(Event(EventKind.ReviewRequested), hidden, T0));
        var muted = Pr() with { Muted = true };
        Assert.False(settings.PushesToPhone(Event(EventKind.ReviewRequested), muted, T0));
        var snoozed = Pr() with { SnoozedUntil = T0.Plus(60) };
        Assert.False(settings.PushesToPhone(Event(EventKind.ReviewRequested), snoozed, T0));
        Assert.True(settings.PushesToPhone(Event(EventKind.ReviewRequested), snoozed, T0.Plus(61)));

        var paused = settings with { PausedUntil = T0.Plus(60) };
        Assert.False(paused.PushesToPhone(Event(EventKind.ReviewRequested), Pr(), T0));
        Assert.False(paused.AllowsNotifications(Pr(), T0)); // Panels and reminders too.
        Assert.True(paused.PushesToPhone(Event(EventKind.ReviewRequested), Pr(), T0.Plus(61)));

        var disabled = settings with { NotificationsEnabled = false };
        Assert.False(disabled.PushesToPhone(Event(EventKind.ReviewRequested), Pr(), T0));
        var noTopic = settings with { NtfyTopic = "" };
        Assert.False(noTopic.PushesToPhone(Event(EventKind.ReviewRequested), Pr(), T0));
        Assert.False(new AppSettings().PushesToPhone(Event(EventKind.ReviewRequested), Pr(), T0)); // Opt-in.
    }

    [Fact]
    public async Task TestPublishPayloadAndToken()
    {
        var transport = new FakeTransport(_ => Reply(200, """{"id":"abc"}"""));
        var message = new Ntfy.Message("CI failed: octo-org/widgets #1", "Add widget cache\nCI failed", 4,
            ["ciFailed"], new("https://github.com/octo-org/widgets/pull/1"), "pr-event");
        var ok = await Ntfy.Send(message, new("https://ntfy.example.com", "team-prs", "tk_1", ""), transport, T0);
        Assert.True(ok);
        var request = transport.Requests.First();
        Assert.Equal("https://ntfy.example.com", request.Url);
        Assert.Equal("Bearer tk_1", request.Header("Authorization"));
        var body = Json.Object(Json.Parse(request.Body!));
        Assert.Equal("team-prs", body.Need("topic", Json.Text));
        Assert.Equal("CI failed: octo-org/widgets #1", body.Need("title", Json.Text));
        Assert.Equal(["pullping", "ciFailed"], body.Need("tags", Json.Array).Select(Json.Text));
        Assert.Equal(4, body.Need("priority", Json.Int));
        Assert.Equal("https://github.com/octo-org/widgets/pull/1", body.Need("click", Json.Text));
        var text = body.Need("message", Json.Text);
        Assert.StartsWith("Add widget cache\nCI failed\n\nsender: pullping@", text);
        Assert.Contains($"\nflow: pr-event\nevent: {Text.Prefix(Ntfy.EventIDAt(T0), 15)}", text);
    }

    [Fact]
    public async Task TestFallbackOnFailureWithoutToken()
    {
        var transport = new FakeTransport(call => Reply(new Uri(call.Url).Host == "ntfy.example.com" ? 500 : 200, ""));
        var config = new NtfyConfig("https://ntfy.example.com", "team-prs", "tk_1", "https://backup.example.org/backup-topic");
        var ok = await Ntfy.Send(new("t", "b", 3, [], null, "test"), config, transport);
        Assert.True(ok);
        Assert.Equal(2, transport.Requests.Count);
        var fallback = transport.Requests[1];
        Assert.Equal("https://backup.example.org", fallback.Url);
        Assert.Null(fallback.Header("Authorization"));
        Assert.Equal("backup-topic", Json.Object(Json.Parse(fallback.Body!)).Need("topic", Json.Text));

        var noFallback = new FakeTransport(_ => Reply(500, ""));
        var failed = await Ntfy.Send(new("t", "b", 3, [], null, "test"), new("https://ntfy.example.com", "team-prs", "", ""), noFallback);
        Assert.False(failed);
        Assert.Single(noFallback.Requests);
    }
}
