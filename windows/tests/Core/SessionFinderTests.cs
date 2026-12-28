using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

// The shared projects case requires permission to create a directory symlink on Windows.
public sealed class SessionFinderTests : IDisposable
{
    private readonly TestFolder dir = new();
    private const string Slug = "sample-project";
    private const string Address = "https://github.com/octo-org/widgets/pull/12";
    private static readonly Url Url = new(Address);
    private const string PrLink = """{"type":"pr-link","sessionId":"x","prNumber":12,"prUrl":"https://github.com/octo-org/widgets/pull/12","prRepository":"octo-org/widgets"}""";
    private Dictionary<string, string> Env(params (string Name, string Value)[] extra) => dir.Env([("CODEX_HOME", dir["codex"]), .. extra]);

    public void Dispose() => dir.Dispose();

    private string Claude(string id, string[] lines, double age, string config = ".claude", string project = Slug) =>
        Transcript(lines, age, config, "projects", project, id + ".jsonl");

    private void Codex(string id, string[] lines, double age) =>
        Transcript(lines, age, "codex", "sessions", "2027", "01", "15", "rollout-2027-01-15T10-00-00-" + id + ".jsonl");

    private string Transcript(string[] lines, double age, params string[] path)
    {
        var file = dir.Write(string.Join('\n', lines), path);
        File.SetLastWriteTimeUtc(file, T0.Plus(-age).UtcDateTime);
        return file;
    }

    private static string Line(string cwd, string branch = "HEAD", string text = "") =>
        Encode(Json.Object(("type", "user"), ("cwd", cwd), ("gitBranch", branch), ("sessionId", "x"), ("message", Json.Object(("content", text)))));

    private SessionFinder.Found Find(string? headRef = null, DateTimeOffset? created = null, string? exclude = null, int days = 60,
        IReadOnlyDictionary<string, string>? env = null, int cap = SessionFinder.MaxFiles) =>
        SessionFinder.Find(Url, "octo-org/widgets", 12, headRef, env ?? Env(), exclude, T0, created, days, cap);

    [Fact]
    public void TestTiersAndOrder()
    {
        var launch = dir["Code"];
        var work = dir["Code", "widgets-wt"];
        Claude("aaaa-link", ["""{"type":"summary"}""", Line(launch), PrLink, Line(work), """{"type":"ai-title","aiTitle":"Widget\ncache"}"""], 7200);
        Claude("bbbb-mention", [Line(dir["a"], text: $"see {Address} please")], 60);
        Claude("cccc-older-mention", [Line(dir["b"], text: "octo-org/widgets#12.")], 600);
        var result = Find();
        Assert.Equal(new[] { "aaaa-link", "bbbb-mention" }, result.Candidates.Select(x => x.SessionID));
        Assert.Equal(new[] { "pr-link", "asked" }, result.Candidates.Select(x => x.Tier));
        var best = result.Candidates[0];
        Assert.Equal(new[] { launch, work, "Widget cache", "HEAD" }, new[] { best.LaunchDir, best.WorkDir, best.Title, best.Branch });
        Assert.Equal(AgentKind.Claude, best.Agent);
        Assert.Equal(T0.Plus(-7200), best.ModifiedAt);
        Assert.False(best.MayBeOpen);
        Assert.True(result.Candidates[1].MayBeOpen);
        Assert.EndsWith(Path.Combine("projects", Slug, "aaaa-link.jsonl"), best.Transcript);
        Assert.Equal(3, result.Scanned);
        Assert.False(result.Truncated);
    }

    [Fact]
    public void TestMentionNeedsTheWholeNumber()
    {
        Claude("one", [Line(dir["a"], text: "octo-org/widgets#123 and https://github.com/octo-org/widgets/pull/120")], 60);
        Assert.Empty(Find().Candidates);
        Claude("two", [Line(dir["a"], text: Address + "/files")], 120);
        Assert.Equal("two", Assert.Single(Find().Candidates).SessionID);
    }

    [Fact]
    public void TestBranchTier()
    {
        Claude("other-repo", [Line(dir["x", "gadgets"], "feature/cache")], 60);
        Claude("on-main", [Line(dir["x", "widgets"], "main")], 60);
        Assert.Empty(Find(headRef: "feature/cache").Candidates);
        Claude("in-wt", [Line(dir["Code", "widgets-wt"], "feature/cache")], 120);
        Assert.Equal("branch", Assert.Single(Find(headRef: "feature/cache").Candidates).Tier);
        Assert.Empty(Find(headRef: "main").Candidates);
        Assert.Empty(Find().Candidates);
    }

    [Fact]
    public void TestSkipsSubAgentsExcludedAndOld()
    {
        dir.Write(PrLink, ".claude", "projects", "-p", "main-session", "subagents", "agent-1.jsonl");
        Claude("me", [PrLink, Line(dir["a"])], 10);
        Claude("old", [PrLink, Line(dir["a"])], 61 * 86_400);
        Assert.Equal("me", Assert.Single(Find().Candidates).SessionID);
        Assert.Empty(Find(exclude: "me").Candidates);
        Assert.Equal("old", Assert.Single(Find(exclude: "me", days: 90).Candidates).SessionID);
    }

    [Fact]
    public void TestFileCapTruncates()
    {
        for (var i = 0; i < 4; i++) Claude($"s{i}", [Line(dir["a"])], 100 + i);
        Claude("hit", [PrLink], 99_000);
        var result = Find(cap: 3);
        Assert.Empty(result.Candidates);
        Assert.Equal(3, result.Scanned);
        Assert.True(result.Truncated);
        Assert.Equal("hit", Assert.Single(Find().Candidates).SessionID);
    }

    [Fact]
    public void TestLastTimestampOrdersTheSearch()
    {
        static string RecordAt(double age) => Encode(Json.Object(("type", "assistant"), ("timestamp", Stamp(age))));
        Claude("restored-old", [PrLink, RecordAt(40 * 86_400)], 60);
        Claude("recent", [PrLink, RecordAt(3600), """{"type":"last-prompt"}"""], 3000);
        Claude("restored-ancient", [PrLink, RecordAt(90 * 86_400)], 30);
        Claude("no-stamp", [Line(dir["a"], text: "octo-org/widgets#12")], 7200);
        var result = Find();
        var best = Assert.Single(result.Candidates);
        Assert.Equal("recent", best.SessionID);
        Assert.Equal(T0.Plus(-3600), best.ModifiedAt);
        Assert.False(best.MayBeOpen);
        Assert.Equal(1, result.Scanned);
        var files = SessionFinder.FilesSince(Env(), T0.Plus(-60 * 86_400));
        Assert.Equal(new[] { "recent.jsonl", "no-stamp.jsonl", "restored-old.jsonl" }, files.Select(x => Path.GetFileName(x.Path)));
        Assert.Equal(T0.Plus(-7200), files[1].Active);
        Assert.Equal(new DateTimeOffset(2027, 1, 15, 10, 0, 0, TimeSpan.Zero),
            SessionFinder.LastTimestamp(Claude("plain", ["""{"timestamp":"2027-01-15T10:00:00Z"}"""], 0), 40));
    }

    [Fact]
    public void TestCodexRollouts()
    {
        const string id = "0199aaaa-0000-7000-8000-000000000001";
        var launch = dir["Code", "widgets"];
        var work = dir["Code", "widgets-wt"];
        Codex(id,
        [
            SessionMeta(id, launch, "2027-01-15T10:00:00Z"),
            Encode(Json.Object(("type", "turn_context"), ("payload", Json.Object(("cwd", work))))),
            """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"fix octo-org/widgets#12 now"}]}}""",
        ], 30);
        var found = Assert.Single(Find().Candidates);
        Assert.Equal(AgentKind.Codex, found.Agent);
        Assert.Equal(new[] { id, launch, work, "", "", "asked" }, new[] { found.SessionID, found.LaunchDir, found.WorkDir, found.Title, found.Branch, found.Tier });
        Assert.True(found.MayBeOpen);
        Assert.Equal(found.Transcript, SessionFinder.TranscriptOf(AgentKind.Codex, found.SessionID, Env()));
        Assert.Empty(Find(exclude: found.SessionID).Candidates);
    }

    private static string Encode(JsonObject obj) => Json.Write(obj, JsonStyle.Line);
    private static string Stamp(double age) => T0.Plus(-age).ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    private static string SessionMeta(string id, string cwd, string? timestamp = null) =>
        Encode(Json.Object(("type", "session_meta"), ("timestamp", timestamp),
            ("payload", Json.Object(("id", id), ("cwd", cwd), ("originator", "codex_cli_rs")))));

    private string Prompt(string text, double age = 100, string? flag = null)
    {
        var node = Json.Object(("type", "user"), ("cwd", dir["x", "widgets"]), ("timestamp", Stamp(age)),
            ("message", Json.Object(("role", "user"), ("content", text))));
        if (flag is not null) node[flag] = true;
        return Encode(node);
    }

    private string Ran(string command, string? cwd = null, double age = 100) =>
        Encode(Json.Object(("type", "assistant"), ("cwd", cwd ?? dir["x", "widgets"]), ("timestamp", Stamp(age)),
            ("message", Json.Object(("role", "assistant"), ("content", Json.Array([Json.Object(("type", "tool_use"), ("name", "Bash"), ("input", Json.Object(("command", command))))]))))));

    private string Output(string text) =>
        Encode(Json.Object(("type", "user"), ("cwd", dir["x", "widgets"]), ("timestamp", Stamp(100)), ("toolUseResult", Json.Object(("stdout", text))),
            ("message", Json.Object(("role", "user"), ("content", Json.Array([Json.Object(("type", "tool_result"), ("tool_use_id", "t"), ("content", text))]))))));

    private string Said(string text, double age = 100) =>
        Encode(Json.Object(("type", "assistant"), ("cwd", dir["x", "widgets"]), ("timestamp", Stamp(age)),
            ("message", Json.Object(("role", "assistant"), ("content", Json.Array([Json.Object(("type", "text"), ("text", text))]))))));

    private IEnumerable<string> Tiers => Find().Candidates.Select(x => $"{x.SessionID} {x.Tier}");

    [Fact]
    public void TestNothingWrittenBeforeTheItemExistedCounts()
    {
        var opened = T0.Plus(-600);
        Claude("before", [Prompt($"see {Address}", 900), Ran($"gh pr comment {Address} --body x", age: 800), Said($"Look at {Address}", 700)], 60);
        Assert.Equal("before worked", Assert.Single(Tiers));
        Assert.Empty(Find(created: opened).Candidates);
        Claude("no-time", [Line(dir["a"], text: "octo-org/widgets#12")], 50);
        Assert.Empty(Find(created: opened).Candidates);
        Claude("after", [Prompt($"see {Address}", 500)], 400);
        Assert.Equal("after", Assert.Single(Find(created: opened).Candidates).SessionID);
    }

    [Fact]
    public void TestTextThatPassedThroughDoesNotCount()
    {
        Claude("read-a-file", [Prompt("Build the design system"), Output($"let sent = URL(string: \"{Address}\")")], 10);
        Claude("listed", [Ran("gh pr list --repo octo-org/widgets"), Output("octo-org/widgets#12 Widget cache"), Ran($"gh search prs {Address}"),
            Said("Open: octo-org/widgets#12, octo-org/widgets#13, octo-org/widgets#14, octo-org/widgets#15")], 20);
        Claude("wrote-a-file", [Ran($"cat > links.md <<'EOF'\ngh pr comment {Address}\nEOF"), Ran($"grep -r '{Address}' ."), Ran($"echo \"run gh pr merge {Address}\"")], 30);
        Claude("looked-it-up", [Ran($"pullping session find --pr {Address} --link"), Ran($"pullping activity --pr {Address}")], 40);
        Claude("told", [Prompt("octo-org/widgets#12", flag: "isMeta"), Prompt("octo-org/widgets#12", flag: "isCompactSummary"),
            Prompt("<cross-session-message from=\"x\">octo-org/widgets#12</cross-session-message>"), Prompt("<task-notification>octo-org/widgets#12</task-notification>"),
            Prompt($"PullPing (Review requested): comment by @bob on https://github.com/octo-org/widgets/pull/9\nRelated: {Address}")], 50);
        const string id = "0199aaaa-0000-7000-8000-000000000002";
        Codex(id, [SessionMeta(id, dir["x"]),
            $$$"""{"type":"response_item","payload":{"type":"function_call_output","output":"{{{Address}}}"}}""",
            $$$"""{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"# AGENTS.md instructions\n{{{Address}}}"}]}}"""], 60);
        Assert.Empty(Tiers);
        Assert.Equal(6, Find().Scanned);
    }

    [Fact]
    public void TestRealWorkIsFound()
    {
        (string Name, string[] Lines)[] asked =
        [
            ("prompt", [Prompt($"Please fix {Address} today")]),
            ("typed-while-busy", [$$$"""{"type":"attachment","timestamp":"{{{Stamp(9)}}}","attachment":{"type":"queued_command","prompt":"also octo-org/widgets#12"}}"""]),
        ];
        foreach (var (name, lines) in asked)
        {
            var transcript = Claude(name, [Output("nothing"), .. lines], 60);
            Assert.Equal($"{name} asked", Assert.Single(Tiers));
            File.Delete(transcript);
        }
        foreach (var (name, line) in new[]
        {
            ("pullping", Prompt($"PullPing (Changes requested): Changes requested by @bob on {Address} (octo-org/widgets #12, issue: false).\nWork.")),
            ("stack", Prompt($"PullPing (stack): this one run covers 2 pull requests.\n- https://github.com/octo-org/widgets/pull/11\n- {Address} (head abc)\n\nPullPing automation")),
            ("live", Prompt($"<task-notification>\n<event>PullPing: Comment on {Address}</event>\n</task-notification>")),
            ("command", Ran($"cd \"{dir["x", "widgets"]}\" && gh pr review 12 --approve") + "\n" + Output("Approved pull request octo-org/widgets#12")),
        })
        {
            var transcript = Claude(name, [line], 60);
            Assert.Equal($"{name} worked", Assert.Single(Tiers));
            File.Delete(transcript);
        }
    }

    [Fact]
    public void TestBetterEvidenceBeatsNewer()
    {
        Claude("reader", [Ran("gh pr view 12 --comments"), Output($"url: {Address}")], 10);
        Assert.Equal("reader mention", Assert.Single(Tiers));
        Assert.True(Find().Candidates[0].IsWeak);
        Claude("asked", [Prompt($"have a look at {Address}")], 20);
        Claude("worker", [Ran("gh pr checkout 12"), Output("From github.com:octo-org/widgets")], 30);
        Assert.Equal(new[] { "worker worked", "asked asked", "reader mention" }, Tiers);
        Assert.Equal(new[] { false, false, true }, Find().Candidates.Select(x => x.IsWeak));
    }

    [Fact]
    public void TestASessionAskedAboutManyItemsIsWeakAtMost()
    {
        var many = Enumerable.Range(20, 11).Select(n => Prompt($"start on https://github.com/octo-org/widgets/pull/{n}")).ToArray();
        Claude("hub", [.. many, Prompt($"and {Address}")], 10);
        Assert.Empty(Tiers);
        Claude("hub", [.. many, Ran("gh pr comment 12 --body ok")], 10);
        Assert.Equal("hub mention", Assert.Single(Tiers));
        Claude("hub", [.. many, Prompt($"PullPing (Comment): Comment by @bob on {Address} (octo-org/widgets #12, issue: false).")], 10);
        Assert.Equal("hub worked", Assert.Single(Tiers));
        Claude("hub", [.. many.SkipLast(2), Prompt($"and {Address}")], 10);
        Assert.Equal("hub asked", Assert.Single(Tiers));
    }

    [Fact]
    public void TestCommands()
    {
        var item = new SessionEvidence(Url, "octo-org/widgets", 12, false, null);
        SessionEvidence.Level? Level(string command, string? cwd = null) => item.Runs(command, cwd ?? dir["x", "gadgets"]);
        foreach (var command in new[]
        {
            $"gh pr review {Address} --approve", "gh pr merge 12 --repo octo-org/widgets --squash",
            "GH_REPO=x env -u GITHUB_TOKEN GH_TOKEN=\"$(gh auth token -u bob)\" command gh pr comment 12 -R octo-org/widgets --body \"see it\"",
            "cd ~/Code/widgets && gh pr checkout 12", "gh issue close 12 --repo=octo-org/widgets",
            "gh api repos/octo-org/widgets/pulls/12/comments -f body=x", "gh api -X PATCH repos/octo-org/widgets/issues/12",
            "cd widgets; git fetch origin pull/12/head", $"\"{dir["bin", "pullping"]}\" hook add --pr octo-org/widgets#12",
        })
            Assert.Equal(SessionEvidence.Level.Worked, Level(command));
        foreach (var command in new[] { "gh pr view 12 -R octo-org/widgets --json title", $"gh pr diff {Address}/files",
            "gh api repos/octo-org/widgets/pulls/12", "gh api --method GET repos/octo-org/widgets/issues/12/comments -f per_page=5" })
            Assert.Equal(SessionEvidence.Level.Mention, Level(command));
        foreach (var command in new[] { "gh pr merge 12", "gh pr merge 12 -R octo-org/gadgets", "gh pr merge 120 -R octo-org/widgets",
            "gh pr list -R octo-org/widgets -L 12", "gh api repos/octo-org/widgets/pulls/123 -f a=b",
            $"git grep {Address}", $"cat {Address}", $"echo gh pr merge {Address}", $"gh pr comment 9 -R octo-org/widgets --body \"like {Address} did\"", "gh pr create --title \"for 12\"" })
            Assert.Null(Level(command));
        Assert.Equal(SessionEvidence.Level.Worked, Level("gh pr merge 12", dir["Code", "widgets"]));
    }

    [Fact]
    public void TestCodexCommands()
    {
        const string id = "0199aaaa-0000-7000-8000-000000000003";
        var cwd = dir["x", "widgets"];
        string Call(string name, JsonObject args) => Encode(Json.Object(("type", "response_item"), ("payload",
            Json.Object(("type", "function_call"), ("name", name), ("arguments", Encode(args))))));
        var execution = Json.Object(("type", "CommandExecution"), ("command", Json.Array(new[] { "/bin/zsh", "-lc", "gh pr merge 12" })), ("cwd", cwd));
        string[] records =
        [
            Call("exec_command", Json.Object(("cmd", "gh pr merge 12"), ("workdir", cwd))),
            Call("shell", Json.Object(("command", Json.Array(new[] { "bash", "-lc", $"gh pr merge {Address}" })))),
            Encode(Json.Object(("type", "event_msg"), ("payload", Json.Object(("type", "item_completed"), ("item", execution))))),
        ];
        foreach (var record in records)
        {
            Codex(id, [SessionMeta(id, cwd), record, """{"type":"event_msg","payload":{"text":"Merged octo-org/widgets#12"}}"""], 30);
            Assert.Equal("worked", Assert.Single(Find().Candidates).Tier);
        }
    }

    [Fact]
    public void TestOneProjectsFolderScannedOnce()
    {
        Claude("shared", [PrLink], 60);
        ClaudeSessionsTests.LinkProjects(dir);
        Claude("mention", [Line(dir["a"], text: "octo-org/widgets#12")], 30);
        var result = Find(env: Env(("CLAUDE_CONFIG_DIR", dir["profile2"])));
        Assert.Equal(2, result.Scanned);
        Assert.Equal(new[] { "shared", "mention" }, result.Candidates.Select(x => x.SessionID));
    }

    [Fact]
    public void TestJSONStringExtraction()
    {
        var data = """{"cwd":"/a"} {"cwd":"/b \"q\" é\\"} {"cwd":"/c"""u8;
        Assert.Equal("/a", SessionFinder.JsonString(data, "\"cwd\":\"", false));
        Assert.Null(SessionFinder.JsonString(data, "\"cwd\":\"", true));
        Assert.Equal("/b \"q\" é\\", SessionFinder.JsonString("""x {"cwd":"/b \"q\" é\\"}"""u8, "\"cwd\":\"", true));
    }
}
