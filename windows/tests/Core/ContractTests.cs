using System.Text;
using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

/// <summary>What every other file rests on: the JSON forms, dates, addresses, paths, settings.json. The expected texts were printed by Swift.</summary>
public sealed class ContractTests : IDisposable
{
    private readonly TestFolder dir = new();
    public void Dispose() => dir.Dispose();

    private static JsonObject Object(string text) => Json.Object(Json.Parse(text));

    // Writing

    [Fact]
    public void TestPrettyAndCompactText()
    {
        var o = Json.Object(("url", "https://a.b/c"), ("c", new JsonArray(new JsonArray())), ("b", new JsonObject()), ("a", new JsonArray()), ("n", 1.0), ("gone", null),
            ("s", "\u0001\u001f\u007f\b\f\n\t\r\"\\<>&+'é😀א"));
        const string s = "\\u0001\\u001f\u007f\\b\\f\\n\\t\\r\\\"\\\\<>&+'é😀א";
        Assert.Equal("{\n  \"a\" : [\n\n  ],\n  \"b\" : {\n\n  },\n  \"c\" : [\n    [\n\n    ]\n  ],\n  \"n\" : 1,\n  \"s\" : \"" + s + "\",\n  \"url\" : \"https:\\/\\/a.b\\/c\"\n}", Json.Write(o, JsonStyle.Pretties));
        Assert.Equal("{\"a\":[],\"b\":{},\"c\":[[]],\"n\":1,\"s\":\"" + s + "\",\"url\":\"https://a.b/c\"}", Json.Write(o, JsonStyle.Line));
    }

    [Fact]
    public void TestNumbers()
    {
        double[] all = [1, 0.1, 1e15, 1e16, 123456789012345680, 9007199254740992, 18014398509481984, 1e-4, 1e-5, 0.00012345, 1.5e300, 788918400.123456, 1e21, 1234567.891, -0.0, -2.5e-7, 1e17, 99999999999999984];
        Assert.Equal("1,0.1,1000000000000000,1e+16,1.2345678901234568e+17,9007199254740992,1.8014398509481984e+16,0.0001,1e-05,0.00012345,1.5e+300,788918400.123456,1e+21,1234567.891,-0,-2.5e-07,1e+17,9.999999999999998e+16",
            string.Join(",", all.Select(x => Json.Number(x, KeyOrder.Bytes))));
        Assert.Equal("1,0.10000000000000001,1000000000000000,10000000000000000,1.2345678901234568e+17,9007199254740992,18014398509481984,0.0001,1.0000000000000001e-05,0.00012344999999999999,1.5000000000000001e+300,788918400.123456,1e+21,1234567.8910000001,-0,-2.4999999999999999e-07,1e+17,99999999999999984",
            string.Join(",", all.Select(x => Json.Number(x, KeyOrder.Names))));
    }

    [Fact]
    public void TestBothKeyOrders()
    {
        string[] keys = ["_x", "a2", "A3", "a10", "b", "B", "é", "e", "f", "a.b", "a-b", "a/b", "ab", "a_b", "a b", "a", "1", "10", "2", "02", "a02", "a2b", "A2", "Z", "z", "[", "~", "octo-org/a", "octo-org/b",
            "octo-org2/a", "octo-org/*", "Octo-org/a", "x01", "x1", "x001", "z9", "ss", "ssa", "a:b", "a*b", "a+b", "א", "ж", "I", "i"];
        Assert.Equal(["_x", "[", "~", "1", "2", "02", "10", "a", "a b", "a_b", "a-b", "a:b", "a.b", "a*b", "a/b", "a+b", "a2", "a02", "A2", "a2b", "A3", "a10", "ab", "b", "B", "e", "é", "f", "i", "I", "octo-org/*",
            "octo-org/a", "Octo-org/a", "octo-org/b", "octo-org2/a", "ss", "ssa", "x1", "x01", "x001", "z", "Z", "z9", "ж", "א"], keys.Order(Json.ByNames));
        Assert.Equal(["02", "1", "10", "2", "A2", "A3", "B", "I", "Octo-org/a", "Z", "[", "_x", "a", "a b", "a*b", "a+b", "a-b", "a.b", "a/b", "a02", "a10", "a2", "a2b", "a:b", "a_b", "ab", "b", "e", "f", "i", "octo-org/*",
            "octo-org/a", "octo-org/b", "octo-org2/a", "ss", "ssa", "x001", "x01", "x1", "z", "z9", "~", "é", "ж", "א"], keys.Order(Json.ByBytes));
    }

    // Reading

    [Fact]
    public void TestReading()
    {
        Assert.Equal(1, Object("""{"a":1,"a":2}""").Need("a", Json.Int));  // the first of repeated keys
        Assert.Equal(1, Object("\ufeff{\"a\":1.0,}").Need("a", Json.Int));
        Assert.Equal(100, Object("""{"a":1e2}""").Need("a", Json.Int));
        foreach (var wrong in new[] { "1.5", "true", "\"1\"", "null", "9223372036854775808" }) Assert.Throws<DecodeException>(() => Object($$"""{"a":{{wrong}}}""").Need("a", Json.Int));
        Assert.Throws<DecodeException>(() => Object("""{"a":1}""").Need("a", Json.Flag));
        Assert.Throws<DecodeException>(() => Object("{}").Need("a", Json.Int));
        foreach (var broken in new[] { "", "{", "{\"a\":1}x", "[\"\\ud800\"]", "[1e999]", "nul" }) Assert.Throws<DecodeException>(() => Json.Parse(broken));
        Assert.Throws<DecodeException>(() => Json.Parse([(byte)'"', 0xFF, (byte)'"']));
        var o = Object("""{"a":"x","b":null}""");
        Assert.Null(o.Read("b", Json.Int));
        Assert.Null(o.Read("c", Json.Text));
        Assert.Throws<DecodeException>(() => o.Read("a", Json.Int));
        Assert.Null(o.Try("a", Json.Int));
        // No braces, no missing hyphens.
        Assert.Throws<DecodeException>(() => Json.Guid("00000000000040008000000000000000"));
        Assert.Throws<DecodeException>(() => Json.Guid("{00000000-0000-4000-8000-000000000000}"));
        Assert.Equal("00000000-0000-4000-8000-00000000AC71", Json.Guid("00000000-0000-4000-8000-00000000ac71").Upper());
    }

    [Fact]
    public void TestGuidMapsAreLists()
    {
        var map = ValueMap.Of((new Guid("0000000A-0000-0000-0000-000000000000"), 1), (new Guid("00000001-0000-0000-0000-000000000000"), 2));
        var json = Json.GuidMap(map, x => x);
        Assert.Equal("""["00000001-0000-0000-0000-000000000000",2,"0000000A-0000-0000-0000-000000000000",1]""", Json.Write(json, JsonStyle.Compact));
        Assert.Equal(map, Json.GuidMap(json, Json.Int));
        Assert.Throws<DecodeException>(() => Json.GuidMap(new JsonArray("0000000A-0000-0000-0000-000000000000"), Json.Int));
    }

    [Fact]
    public void TestIsoDates()
    {
        foreach (var (text, unix) in new (string, double?)[]
        {
            ("2027-01-15T08:00:00Z", 1_800_000_000), ("2027-01-15T08:00:00.75Z", 1_800_000_000.75), ("2027-01-15T08:00:00+02:00", 1_799_992_800), ("2027-01-15T08:00:00+0200", 1_799_992_800),
            ("2027-01-15T08:00:00", null), ("2027-01-15 08:00:00Z", null), ("2027-01-15", null), ("2027-1-15T08:00:00Z", 1_800_000_000), ("2027-01-15T24:00:00Z", 1_800_057_600),
            ("2027-02-30T08:00:00Z", 1_803_974_400), ("20270115T080000Z", null), ("2027-01-15T08:00Z", null), ("2027-01-15T08:00:60Z", 1_800_000_060), ("2027-01-15T08:00:00-02", 1_800_007_200),
        }) Assert.Equal((text, unix), (text, Dates.ParseIso(text)?.Unix()));
        Assert.Equal("1970-01-01T00:00:01Z", Dates.FromUnix(1.9).Iso());  // cut, not rounded
        Assert.Equal("1969-12-31T23:59:59Z", Dates.FromUnix(-0.5).Iso());
        Assert.Equal("0001-01-01T00:00:00Z", Dates.DistantPast.Iso());
        Assert.Equal(Dates.DistantPast, Dates.ParseIso("0001-01-01T00:00:00Z"));
        Assert.Equal("4001-01-01T00:00:00Z", Dates.DistantFuture.Iso());
        Assert.Equal(Dates.DistantPast, Dates.DistantPast.Plus(-60));
        Assert.Equal(-0.5, Dates.FromUnix(-0.5).Unix());
        Assert.Equal(800_000_000, Dates.From2001(800_000_000).Since2001());
        Assert.Equal(1_788_918_400.123456, Dates.FromUnix(1_788_918_400.123456).Unix(), 6);
    }

    // The Mac's own files

    [Fact]
    public void TestFixturesSurviveASecondWriting()
    {
        foreach (var name in new[] { "old-format-state", "v061-state", "v0141-state" })
        {
            var state = StateStore.Decode(Fixture.Read(name));
            Assert.Equal(state, StateStore.Decode(StateStore.Encode(state)));
        }
        foreach (var name in new[] { "v061-automations", "v0141-automations" })
        {
            var file = AutomationStore.Decode(Fixture.Read(name));
            var written = AutomationStore.Encode(file);
            Assert.Equal(file, AutomationStore.Decode(written));
            Assert.Equal(written, AutomationStore.Encode(AutomationStore.Decode(written)));
        }
        foreach (var name in new[] { "old-format-settings", "v061-settings", "v0141-settings" })
        {
            var settings = AppSettings.FromJson(Fixture.Json(name));
            Assert.Equal(settings, AppSettings.FromJson(Json.Parse(Json.Write(settings.ToJson(), JsonStyle.Compact))));
        }
        Assert.Equal("\"pausedUntil\":800000000", Json.Write(AppSettings.FromJson(Fixture.Json("v0141-settings")).ToJson(), JsonStyle.Compact).Split(',').First(x => x.Contains("pausedUntil", StringComparison.Ordinal)));
    }

    [Fact]
    public void TestEnumsWithValuesAndLiveFiles()
    {
        var r = new PendingDelivery
        {
            RuleID = Automation.HandlerID, RuleName = "R", PrID = "PR_1", Url = "https://github.com/octo-org/widgets/pull/1", Repo = "octo-org/widgets", Number = 1, EventID = "e", Label = "l", Actor = "alice",
            Head = "aaa", Conversation = "s1", Agent = AgentKind.Claude, Cwd = "C:\\w", Prompt = "p", CreatedAt = T0.Plus(0.7),
        };
        Assert.Equal(T0, r.CreatedAt);
        Assert.Equal(new PendingDelivery.States.Waiting(T0), r.State);
        Assert.Equal("""{"waiting":{"since":"2027-01-15T08:00:00Z"}}""", Json.Write(r.State.ToJson(), JsonStyle.Compact));
        foreach (var (failure, text) in new (Delivery.Failure, string)[] { (new Delivery.Failure.Command("x"), """{"command":{"_0":"x"}}"""), (new Delivery.Failure.EndedAtOnce(1), """{"endedAtOnce":{"code":1}}"""), (new Delivery.Failure.NoSign(), """{"noSign":{}}""") })
        {
            Assert.Equal(text, Json.Write(failure.ToJson(), JsonStyle.Compact));
            Assert.Equal(failure, Delivery.Failure.FromJson(Json.Parse(text)));
        }
        var sent = r with { State = new PendingDelivery.States.Pushed(7, 1_800_000_000.25, T0), Failure = new Delivery.Failure.NoSign(), Repeated = true, Focus = OpenFocus.Keep };
        Assert.Equal(sent, PendingDelivery.FromJson(Json.Parse(Json.Write(sent.ToJson(), JsonStyle.Compact))));
        var agent = new LiveAgent("claude", 7, 1_800_000_000.25, "s1", "C:\\w", T0.Plus(0.5));
        Assert.Contains("\"updatedAt\" : 1800000000.5", Json.Write(agent.ToJson(), JsonStyle.Live), StringComparison.Ordinal);
        Assert.Equal(agent, LiveAgent.FromJson(Json.Parse(Json.Write(agent.ToJson(), JsonStyle.Live))));
        var taken = new TakenEvent(new LiveEvent("pp-0", "s1", "u", "l", "p", T0), "stop", T0.Plus(0.25), agent);
        Assert.Equal(taken, TakenEvent.FromJson(Json.Parse(Json.Write(taken.ToJson(), JsonStyle.Live))));
        Assert.Equal((0, T0), (TakenEvent.FromJson(taken.Event.ToJson()).AgentPid, TakenEvent.FromJson(taken.Event.ToJson()).At));
        Assert.True(taken.Went(agent));
    }

    [Fact]
    public void TestValuesCompareByContent()
    {
        Assert.Equal(Snap(timeline: [Node("a", "bob", T0)]), Snap(timeline: [Node("a", "bob", T0)]));
        var a = new Automation("R", [EventKind.Comment], "~", id: Automation.HandlerID, createdAt: T0);
        Assert.Equal(a, a with { Kinds = [EventKind.Comment], Defaults = ValueMap.Of(("hoursWaiting", 5)) });  // the app's defaults are no part of it
        Assert.NotEqual(a, a with { UnknownKinds = ["\"x\""] });
        Assert.Equal<ValueSet<int>>([1, 2], [2, 1]);
        Assert.NotEqual<ValueList<int>>([1, 2], [2, 1]);
        Assert.Equal(ValueMap.Of(("a", 1), ("b", 2)), ValueMap.Of(("b", 2), ("a", 1)));
        Assert.Null(ValueMap.Of(("a", 1)).Find("b"));
    }

    // Texts, addresses, paths

    [Fact]
    public void TestAddresses()
    {
        foreach (var (text, want) in new (string, string?)[] { ("", null), ("a b", "a%20b"), ("https://x.y/é", "https://x.y/%C3%A9"), ("http://[", null), ("https://a.b/%zz", "https://a.b/%25zz"), ("https://a.b/%20", "https://a.b/%20") })
            Assert.Equal(want, Url.Parse(text)?.Text);
        var url = new Url("HTTPS://GitHub.com/octo-org/widgets/pull/12/?w=1#x");
        Assert.Equal(("https", "github.com", "/octo-org/widgets/pull/12"), (url.Scheme, url.Host, url.Path));
        Assert.Equal("HTTPS://GitHub.com/octo-org/widgets/pull/12/?w=1#x", url.ToString());
        Assert.Equal("discussion ", PRRef.KindWord("https://github.com/orgs/octo-org/discussions/4"));
    }

    [Fact]
    public void TestPaths()
    {
        Assert.Equal(@"C:\Users\dana\x", Paths.FromGitBash("/c/Users/dana/x", windows: true));
        Assert.Equal(@"C:\", Paths.FromGitBash("/c", windows: true));
        Assert.Equal("/cc/x", Paths.FromGitBash("/cc/x", windows: true));
        Assert.Equal("/c/x", Paths.FromGitBash("/c/x", windows: false));
        Assert.True(Paths.Same(@"C:\Users\Dana\", "c:/users/dana"));
        Assert.True(Paths.Inside(@"C:\Code\widgets", "c:/code"));
        Assert.False(Paths.Inside(@"C:\Codex", "c:/code"));
        Assert.True(Paths.Inside(@"C:\x", @"C:\"));
        Assert.Equal(dir["x"], Paths.Expand("~/x", dir.Path));
        Assert.Equal(dir["x"], Paths.Expand(@"~\x", dir.Path));
        Assert.Equal("~x", Paths.Expand("~x", dir.Path));
        Assert.Equal(dir.Path, Paths.Home(dir.Env()));
        Assert.Equal(dir["b"], AutomationCLI.PathOf("a/../b", dir.Env(("PWD", dir.Path))));
        Assert.Equal(dir["there", "activity.jsonl"], Paths.Data(dir.Env(("PULLPING_ACTIVITY", dir["there", "activity.jsonl"])), "PULLPING_ACTIVITY", "activity.jsonl"));
        dir.Folder("work");
        Assert.Equal(dir["work"], LaunchPlanner.FindDirectory("~/work", dir.Path));
        Assert.Null(LaunchPlanner.FindDirectory("~/work/../work", dir.Path));
        Assert.Null(LaunchPlanner.FindDirectory("work", dir.Path));
    }

    [Fact]
    public void TestWordsAndClean()
    {
        Assert.Equal("not on this PC, see the system tray; kept in Windows", Words.Pc("not on this Mac, see the menu bar; kept in the keychain"));
        Assert.Equal("a b", PromptTemplate.Clean(" a\nb\u200B\uFE0F ", 10));
        Assert.Equal("x{no}{b}", PromptTemplate.Render("{a}{no}{b}", new Dictionary<string, string> { ["a"] = "x", ["b"] = "{b}" }));
        Assert.Equal("a\n\tb", BackgroundPlanner.Clean("a\r\n\t\u0007b\u202E"));
        Assert.Equal(("ab\n[PullPing: the diff is cut at 0 KB; 0 KB more not shown]\n", new BackgroundDraft.Cut(2, 6)), BackgroundPlanner.Capped("ab\ncde"u8.ToArray(), 5, "diff"));
        Assert.Equal(5, Text.Int("+5"));
        Assert.Null(Text.Int(" 5"));
        Assert.Null(Text.Int("٥"));
    }

    [Fact]
    public void TestCommandLineParts()
    {
        var (values, flags, positional) = AutomationCLI.Parse(["x", "--name", "--json", "--json"], new ValueSet<string>(["name"]), new ValueSet<string>(["json"]));
        Assert.Equal(("--json", 1, "x"), (values["name"], flags.Count, positional[0]));
        Assert.Throws<AutomationCLI.HelpRequested>(() => AutomationCLI.Parse(["--help"], ValueSet<string>.Empty, ValueSet<string>.Empty));
        Assert.Equal("unknown option --x", Assert.Throws<AutomationCLI.Usage>(() => AutomationCLI.Parse(["--x"], ValueSet<string>.Empty, ValueSet<string>.Empty)).Message);
        Assert.Equal(new PRRef("octo-org/widgets", 12), AutomationCLI.ParseRef("https://github.com/octo-org/widgets/pull/12/files"));
        Assert.Null(AutomationCLI.ParseRef("https://github.com/orgs/octo-org/discussions/12"));
        dir.Write([0xEF, 0xBB, 0xBF, (byte)'a'], "p.txt");
        Assert.Equal("a", AutomationCLI.Contents("p.txt", "--prompt-file", dir.Env(("PWD", dir.Path))));
        Assert.Throws<AutomationCLI.Usage>(() => AutomationCLI.Contents("no.txt", "--prompt-file", dir.Env(("PWD", dir.Path))));
    }

    // Servers, secrets, log

    [Fact]
    public void TestAnotherServerOnlyOnThisComputer()
    {
        Assert.Equal("http://127.0.0.1:8080", GitHubServer.From("http://127.0.0.1:8080/", isTest: true));
        Assert.Null(GitHubServer.From("http://127.0.0.1:8080", isTest: false));
        foreach (var bad in new[] { "https://github.example.org", "http://127.0.0.1.example.org", "http://127.0.0.1@example.org", "file:///x", "", null }) Assert.Null(GitHubServer.From(bad, isTest: true));
    }

    [Fact]
    public void TestOffline()
    {
        Assert.True(WebHttp.IsOffline(new HttpRequestException("x", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound))));
        Assert.False(WebHttp.IsOffline(new HttpRequestException("x", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused))));
        Assert.False(WebHttp.IsOffline(new HttpRequestException(HttpRequestError.SecureConnectionError)));
        var reply = FakeTransport.Reply(200, "", ("X-OAuth-Scopes", ""));
        Assert.Equal(("", null), (reply.Header("x-oauth-scopes"), reply.Header("x-other")));
        var call = new HttpCall("GET", "https://api.github.com/user", ValueMap.Of(("authorization", "a"))).With("Authorization", "b");
        Assert.Equal(("b", 1), (call.Header("AUTHORIZATION"), call.Headers.Count));
    }

    private sealed class Reversed : ISecretWrap
    {
        public string Protect(string plain) => Convert.ToBase64String([.. Encoding.UTF8.GetBytes(plain).Reverse()]);
        public string Unprotect(string stored) => stored == "broken" ? throw new System.Security.Cryptography.CryptographicException() : Encoding.UTF8.GetString([.. Convert.FromBase64String(stored).Reverse()]);
    }

    [Fact]
    public void TestSecretFiles()
    {
        var secrets = new SecretFiles(dir["secrets"], new Reversed());
        var account = new Account("dana");
        Assert.Equal("", secrets.Get(account.TokenService));
        Assert.True(Keychain.Save(new OAuthTokens("access", "refresh"), account, secrets));
        Assert.Equal(("access", "refresh"), (secrets.Get(account.TokenService), secrets.Get(account.RefreshService)));
        Assert.DoesNotContain("access", dir.Text("secrets", account.TokenService + ".bin"), StringComparison.Ordinal);
        Assert.True(secrets.Set(account.TokenService, ""));
        Assert.False(dir.Has("secrets", account.TokenService + ".bin"));
        dir.Write("broken", "secrets", "x.bin");
        Assert.ThrowsAny<Exception>(() => secrets.Get("x"));  // no reason to write a new one over it
        Assert.Throws<ArgumentException>(() => secrets.Get("../x"));
        Assert.DoesNotContain("access", new OAuthTokens("access", "refresh").ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TestLogKeepsOneLineEach()
    {
        EventLog.Write(dir["pullping.log"], "info", "test", "a\nb");
        EventLog.Write(dir["pullping.log"], "info", "test", "c");
        Assert.Equal(2, dir.Text("pullping.log").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        dir.Write(new byte[EventLog.MaxBytes + 1], "pullping.log");
        EventLog.Write(dir["pullping.log"], "info", "test", "d");
        Assert.True(dir.Has("pullping.log.old") && new FileInfo(dir["pullping.log"]).Length < 200);
    }

    // settings.json

    [Fact]
    public void TestTwoWritersOfSettingsKeepBothChanges()
    {
        var (app, cli) = (Prefs.File(dir["settings.json"]), Prefs.File(dir["settings.json"]));
        app.Save(new AppSettings(), new AppSettings());
        var loaded = app.Settings;
        // The command line changes one thing while the app holds what it read before.
        cli.Locked(() => cli.Set(DefaultsKey.Settings, (cli.Settings with { RetentionDays = 7, WatchedIssueRepos = ["octo-org/a"] }).ToJson()));
        app.Save(loaded with { PlaySound = false, WatchedIssueRepos = ["octo-org/b"] }, loaded);
        var now = Prefs.File(dir["settings.json"]).Settings;
        Assert.Equal((7, false), (now.RetentionDays, now.PlaySound));
        Assert.Equal<ValueList<string>>(["octo-org/a", "octo-org/b"], now.WatchedIssueRepos);
        Assert.True(app.Changed && cli.Changed);
    }

    [Fact]
    public void TestManyWritersOfSettings()
    {
        Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            var prefs = Prefs.File(dir["settings.json"]);
            for (var n = 0; n < 25; n++) prefs.Locked(() => prefs.Set("count", (Json.AsInt(prefs.Get("count")) ?? 0) + 1));
        });
        Assert.Equal(100, Json.AsInt(Prefs.File(dir["settings.json"]).Get("count")));
    }

    [Fact]
    public void TestAccountsMergeById()
    {
        var prefs = Prefs.Memory();
        var (a, b) = (new Account("dana"), new Account("erin"));
        prefs.Save([a, b], []);
        prefs.Set(DefaultsKey.Accounts, Json.Array([(a with { Enabled = false }).ToJson(), b.ToJson()]));
        prefs.Save([a with { Label = "Work" }], [a, b]);
        Assert.Equal<ValueList<Account>>([a with { Enabled = false, Label = "Work" }], prefs.Accounts);
    }

    [Fact]
    public void TestSettingsThatFailOrAreBroken()
    {
        dir.Write("""{ "settings": { "playSound": "yes" }, "other": [1] }""", "settings.json");
        var prefs = Prefs.File(dir["settings.json"]);
        Assert.Equal(new AppSettings(), prefs.Settings);  // one wrong type: all defaults, as on the Mac
        prefs.Set(DefaultsKey.OpenAtLogin, true);
        Assert.True(Prefs.File(dir["settings.json"]).Flag(DefaultsKey.OpenAtLogin));
        Assert.Equal("[1]", Json.Write(prefs.Get("other"), JsonStyle.Compact));
        Assert.Throws<InvalidOperationException>(() => prefs.Locked(() => { prefs.Set("other", null); throw new InvalidOperationException(); }));
        Assert.NotNull(prefs.Get("other"));
        dir.Write("not json", "settings.json");
        Assert.Null(prefs.Flag(DefaultsKey.OpenAtLogin));
        Assert.True(dir.Has("settings.json"));
        prefs.Set(DefaultsKey.OpenAtLogin, false);
        Assert.Equal("not json", dir.Text("settings.broken.json"));
        Assert.False(prefs.Flag(DefaultsKey.OpenAtLogin));
    }
}
