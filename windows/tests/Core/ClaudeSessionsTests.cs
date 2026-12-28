using static PullPing.TestSupport;

namespace PullPing.Tests;

// The directory symlink case requires permission to create symlinks on Windows.
public sealed class ClaudeSessionsTests : IDisposable
{
    private readonly TestFolder dir = new();
    private const string Id = "1a2b3c4d-0000-4000-8000-000000000001";
    private const string Slug = "sample-project";
    private Dictionary<string, string> Env => dir.Env();

    public ClaudeSessionsTests()
    {
        dir.Folder("Code", "widgets");
        dir.Folder("Code", "gadgets");
    }

    public void Dispose() => dir.Dispose();

    private void Transcript(string[] lines, string config = ".claude", string slug = Slug, string id = Id) =>
        dir.Write(string.Join('\n', lines), config, "projects", slug, id + ".jsonl");

    private static string CwdLine(string path) => Json.Write(Json.Object(("type", "user"), ("cwd", path), ("sessionId", "x")), JsonStyle.Line);

    [Fact]
    public void TestFirstCwdAfterACwdLessLine()
    {
        Transcript(["""{"type":"summary","summary":"Hi"}""", "not json", CwdLine(dir["Code"]), CwdLine(dir["elsewhere"])]);
        Transcript([CwdLine(dir["other"])], slug: "other", id: "someone-else");
        Assert.Equal(dir["Code"], ClaudeSessions.LaunchDirectory(Id, Env));
        Assert.Null(ClaudeSessions.LaunchDirectory("unknown-id", Env));
        Assert.Null(ClaudeSessions.LaunchDirectory("../" + Id, Env));
    }

    [Fact]
    public void TestPrefersClaudeConfigDir()
    {
        Transcript([CwdLine(dir["from", "home"])]);
        Transcript([CwdLine(dir["from", "config"])], config: "profile2");
        Assert.Equal(dir["from", "config"], ClaudeSessions.LaunchDirectory(Id, dir.Env(("CLAUDE_CONFIG_DIR", dir["profile2"]))));
        Assert.Equal(dir["from", "home"], ClaudeSessions.LaunchDirectory(Id, dir.Env(("CLAUDE_CONFIG_DIR", dir["empty"]))));
    }

    [Fact]
    public void TestReadsOnlyTheFirstLines()
    {
        var filler = Json.Write(Json.Object(("type", "user"), ("message", new string('x', 50_000))), JsonStyle.Line);
        Transcript([.. Enumerable.Repeat("""{"type":"summary"}""", 20), CwdLine(dir["late"]), .. Enumerable.Repeat(filler, 20)]);
        Assert.Null(ClaudeSessions.LaunchDirectory(Id, Env));
        Transcript(["""{"type":"summary"}""", CwdLine(dir["early"]), .. Enumerable.Repeat(filler, 20)]);
        Assert.Equal(dir["early"], ClaudeSessions.LaunchDirectory(Id, Env));
    }

    private static Automation Linked(AgentKind agent = AgentKind.Claude, string command = "") =>
        new("Rule", [EventKind.Comment], workingDirectory: "~/Code/{repo_name}", createdAt: T0)
        { Agent = agent, AgentCommand = command, SessionID = Automation.LinkedSession };

    private static AutomationFile FileFor(AgentKind agent, string cwd, string session = Id)
    {
        var file = new AutomationFile();
        file.SetLink(new(new("octo-org/widgets", 12), agent, session, cwd, T0, "cli", ""));
        return file;
    }

    [Fact]
    public void TestResolvedTakesTheLink()
    {
        var widgets = dir["Code", "widgets"];
        var item = new PRRef("octo-org/widgets", 12);
        var plain = new Automation("Rule", [EventKind.Comment], workingDirectory: dir.Path, createdAt: T0);
        Assert.Equal(plain, new AutomationFile().Resolved(plain, item, Env).Automation);
        Assert.Equal(LaunchError.NoLinkedSession(), Assert.Throws<LaunchError>(() => new AutomationFile().Resolved(Linked(), item, Env)));
        var same = FileFor(AgentKind.Claude, widgets).Resolved(Linked(command: "cc"), new("Octo-Org/Widgets", 12), Env);
        Assert.Equal(new[] { Id, widgets, "cc" }, new[] { same.Automation.SessionID, same.Automation.WorkingDirectory, same.Automation.AgentCommand });
        Assert.Null(same.Relinked);
        var other = FileFor(AgentKind.Codex, widgets, "thread.2").Resolved(Linked(command: "cc"), item, Env);
        Assert.Equal(AgentKind.Codex, other.Automation.Agent);
        Assert.Empty(other.Automation.AgentCommand);
        Assert.Equal("thread.2", other.Automation.SessionID);
    }

    [Fact]
    public void TestResolvedFindsAMovedFolder()
    {
        var gone = dir["Code", "gone"];
        var gadgets = dir["Code", "gadgets"];
        var widgets = dir["Code", "widgets"];
        var item = new PRRef("octo-org/widgets", 12);
        var chained = FileFor(AgentKind.Claude, gone).Resolved(Linked(), item, Env);
        Assert.Equal(new[] { widgets, widgets }, new[] { chained.Automation.WorkingDirectory, chained.Relinked?.Cwd });
        Assert.Equal($" (folder gone, resumed in {widgets})", chained.Note);
        Transcript([CwdLine(gadgets)]);
        var found = FileFor(AgentKind.Claude, gone).Resolved(Linked(), item, Env);
        Assert.Equal(gadgets, found.Automation.WorkingDirectory);
        Assert.Equal(gadgets, found.Relinked?.Cwd);
        Assert.Equal(Id, found.Relinked?.SessionID);
        var codex = FileFor(AgentKind.Codex, gone).Resolved(Linked(AgentKind.Codex), item, Env);
        Assert.Equal(new[] { widgets, widgets }, new[] { codex.Automation.WorkingDirectory, codex.Relinked?.Cwd });
        var nowhere = FileFor(AgentKind.Codex, gone);
        nowhere.RepoFolders = nowhere.RepoFolders with { Roots = [], Fallback = "~/missing" };
        Assert.Equal(LaunchError.SessionFolderGone(gone), Assert.Throws<LaunchError>(() => nowhere.Resolved(Linked(AgentKind.Codex), item, Env)));
        var here = FileFor(AgentKind.Claude, widgets).Resolved(Linked(), item, Env);
        Assert.Equal(new[] { widgets, "" }, new[] { here.Automation.WorkingDirectory, here.Note });
        Assert.Null(here.Relinked);
    }

    [Fact]
    public void TestResolvedRefusesAGoneTranscript()
    {
        var widgets = dir["Code", "widgets"];
        var item = new PRRef("octo-org/widgets", 12);
        Transcript([CwdLine(widgets)], id: "someone-else");
        var error = Assert.Throws<LaunchError>(() => FileFor(AgentKind.Claude, widgets).Resolved(Linked(), item, Env));
        Assert.Equal(LaunchError.SessionGone(Id), error);
        Assert.Equal("The session's transcript is gone: " + Id, error.Message);
        Assert.Null(Record.Exception(() => FileFor(AgentKind.Codex, widgets).Resolved(Linked(AgentKind.Codex), item, Env)));
        Assert.Equal(dir[".claude", "projects", Slug, "someone-else.jsonl"], ClaudeSessions.TranscriptPath("someone-else", Env));
        Assert.Null(ClaudeSessions.TranscriptPath("../someone-else", Env));
    }

    [Fact]
    public void TestProjectDirectoriesDedupeSymlinks()
    {
        Transcript([CwdLine(dir["x"])]);
        LinkProjects(dir);
        Assert.Equal(new[] { dir["profile2", "projects"] }, ClaudeSessions.ProjectDirectories(dir.Env(("CLAUDE_CONFIG_DIR", dir["profile2"]))));
    }

    internal static void LinkProjects(TestFolder dir)
    {
        dir.Folder("profile2");
        try { Directory.CreateSymbolicLink(dir["profile2", "projects"], dir[".claude", "projects"]); }
        catch (IOException e) when (OperatingSystem.IsWindows() && (e.HResult & 0xFFFF) == 1314)
        {
            Assert.Skip("This Windows account cannot create directory symlinks.");
        }
    }
}
