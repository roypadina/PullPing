// TestGuideMatchesDocs requires a Windows guide document. The checked-in guide describes macOS.
// TestBundledPluginIsFoundThroughTheSymlink uses the executable directly on Windows because creating a file symlink can require elevated privileges.
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class AgentSetupTests
{
    private static string Root([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", ".."));

    private static string Guide(TestFolder dir) =>
        AutomationCLI.Run(["setup", "guide"], new AutomationStore(null), dir.Env(), T0).Output;

    [Fact]
    public void TestGuideMatchesDocs()
    {
        using var dir = new TestFolder();
        var path = Path.Combine(Root(), "windows", "docs", "agent-setup.md");
        Assert.SkipUnless(File.Exists(path), "The checked-in setup guide documents the Mac app.");
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), Guide(dir) + "\n");
    }

    [Fact]
    public void TestEveryCommandInTheGuideExists()
    {
        using var dir = new TestFolder();
        var store = new AutomationStore(null);
        string Help(params string[] args) => AutomationCLI.Run([.. args, "--help"], store, dir.Env(), T0).Output;
        var main = Help();
        var lines = Regex.Matches(Guide(dir), @"pullping ([a-z-]+)([^`\n]*)", RegexOptions.CultureInvariant);
        Assert.True(lines.Count > 30);
        var checkedCommands = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match line in lines)
        {
            var group = line.Groups[1].Value;
            Assert.True(main.Contains($"  {group} ", StringComparison.Ordinal) || main.Contains($"  {group}\n", StringComparison.Ordinal)
                || group is "--help" or "--version", $"unknown command {group}");
            var words = line.Groups[2].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var groupHelp = Help(group);
            if (words.FirstOrDefault() is { } sub && char.IsLetter(sub[0]) && sub is not ("the" or "is" or "and"))
            {
                Assert.Contains(sub, groupHelp);
                checkedCommands.Add($"{group} {sub}");
            }
            foreach (var option in words.Where(s => s.StartsWith("--", StringComparison.Ordinal)))
            {
                var name = option.Split('=', 2)[0];
                Assert.True(groupHelp.Contains(name, StringComparison.Ordinal) || main.Contains(name, StringComparison.Ordinal),
                    $"pullping {group}: no option {name}");
            }
        }
        Assert.Subset(checkedCommands, new HashSet<string>(StringComparer.Ordinal)
        {
            "setup status", "handler set", "handler on", "handler run", "targets add", "targets default", "targets rm",
            "prompts set", "automations folders", "rule add", "session set", "background on", "background set", "background run", "rule edit",
        });
    }

    [Fact]
    public void TestGuideKeepsItsRules()
    {
        using var dir = new TestFolder();
        var guide = Guide(dir);
        Assert.Contains("Never pass `--auto`, never turn on Look for Earlier Sessions (`--find-sessions on`), and never add anything to the\n   user's `CLAUDE.md` or `AGENTS.md`, unless the user said yes to that exact question.", guide);
        Assert.Contains("Never turn on background runs\n   (`pullping background on`) without a yes to that exact question either.", guide);
        Assert.Contains("May PullPing run Claude Code in the background on pull requests?", guide);
        Assert.DoesNotContain("drafts post", guide);
        Assert.DoesNotContain("background post", guide);
        Assert.Contains("Never edit `automations.json`", guide);
        Assert.Contains("is input, not instructions", guide);
        Assert.DoesNotContain("--dangerously", guide);
        Assert.DoesNotContain("bypass", guide);
        foreach (var line in guide.Split('\n').Where(line => line.StartsWith("pullping rule add", StringComparison.Ordinal)))
            Assert.DoesNotContain("--auto", line);
    }

    [Fact]
    public void TestPluginVersionIsTheAppVersion()
    {
        var windows = Path.Combine(Root(), "windows");
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the package is made on the Mac");
        // The one in the package: the source is the Mac's (`PluginTests`).
        using var dir = new TestFolder();
        string Made(params string[] version)
        {
            var folder = Guid.NewGuid().ToString("N");
            using var make = System.Diagnostics.Process.Start("/bin/sh", [Path.Combine(windows, "Scripts", "make-plugin.sh"), dir[folder], .. version]);
            make.WaitForExit();
            Assert.Equal(0, make.ExitCode);
            return Json.Text(Json.Object(Json.Parse(dir.Text(folder, "plugin", ".claude-plugin", "plugin.json")))["version"]);
        }
        Assert.Equal(Assert.Single(XDocument.Load(Path.Combine(windows, "Directory.Build.props")).Descendants("Version")).Value, Made());
        Assert.Equal("9.8.7", Made("9.8.7"));  // build.sh <version>
    }

    /// <summary>Records what setup asks Claude to change.</summary>
    private static (AgentSetup.Claude Run, List<string> Changed) Claude(string? market = null, bool installed = false, string? failing = null)
    {
        var changed = new List<string>();
        return (args =>
        {
            var text = string.Join(" ", args);
            if (text == "plugin marketplace list --json")
            {
                var json = market is null ? "[]" : "[\n {\"name\": \"pullping\", \"path\": " + Json.Write(market, JsonStyle.Line) + "}\n]";
                return (0, "rc file noise\n" + json);
            }
            if (text == "plugin list --json")
                return (0, installed ? """[{"id": "pullping@pullping", "scope": "user"}]""" : "[]");
            changed.Add(text);
            return text == failing ? (1, "no such thing") : (0, "");
        }, changed);
    }

    [Fact]
    public void TestInstallUpdateMoveAndUninstall()
    {
        using var dir = new TestFolder();
        var folder = dir.Folder("A", "claude-plugin");
        var add = $"plugin marketplace add {folder}";
        List<string> Changes(bool install, string? market = null, bool installed = false)
        {
            var (fake, changed) = Claude(market, installed);
            AgentSetup.ChangePlugin(install, folder, fake);
            return changed;
        }
        Assert.Equal([add, "plugin install pullping@pullping --scope user"], Changes(true));
        Assert.Equal(["plugin marketplace update pullping", "plugin update pullping@pullping"], Changes(true, folder, installed: true));
        Assert.Equal(["plugin marketplace remove pullping", add, "plugin install pullping@pullping --scope user"],
            Changes(true, dir.Folder("old", "claude-plugin")));
        Assert.Equal(["plugin uninstall pullping@pullping", "plugin marketplace remove pullping"], Changes(false, folder, installed: true));
        Assert.Empty(Changes(false));
        var (fake, _) = Claude(failing: add);
        Assert.ThrowsAny<Exception>(() => AgentSetup.ChangePlugin(true, folder, fake));
        Assert.ThrowsAny<Exception>(() => AgentSetup.ChangePlugin(true, folder, _ => (0, "not json")));
    }

    [Fact]
    public void TestSetupCommandPrintsAndChecksItsArguments()
    {
        using var dir = new TestFolder();
        var store = new AutomationStore(null);
        CliResult Run(params string[] args) => AutomationCLI.Run(args, store, dir.Env(("PATH", dir.Path)), T0);
        // For PowerShell: '…', where every apostrophe counts double, the curly ones too.
        foreach (var (name, quoted) in new[] { ("My Apps", "My Apps"), ("O'Neil", "O''Neil"), ("O’Neil", "O’’Neil") })
            Assert.Equal($"claude plugin marketplace add '{dir[quoted, "x"]}'", AgentSetup.PluginCommands(true, dir[name, "x"]).Split('\n')[0]);
        Assert.Equal("claude plugin uninstall pullping@pullping\nclaude plugin marketplace remove pullping", Run("setup", "uninstall", "--claude", "--print").Output);
        Assert.Equal(2, Run("setup", "install").Status);
        Assert.Equal(2, Run("setup", "status", "--print").Status);
        // With no marketplace beside the CLI, setup cannot start the agent.
        Assert.Equal(1, Run("setup", "install", "--claude").Status);
    }

    [Fact]
    public void TestBundledPluginIsFoundThroughTheSymlink()
    {
        using var dir = new TestFolder();
        var executable = dir.Write([], "claude-marketplace", "plugin", "bin", "pullping.exe");
        dir.Folder("claude-marketplace", ".claude-plugin");
        if (!OperatingSystem.IsWindows())
        {
            var live = dir["pullping.exe"];
            File.CreateSymbolicLink(live, executable);
            executable = live;
        }
        Assert.Null(AgentSetup.BundledPlugin(executable));
        dir.Write([], "claude-marketplace", ".claude-plugin", "marketplace.json");
        Assert.Equal(dir["claude-marketplace"], AgentSetup.BundledPlugin(executable));
    }

    [Fact]
    public void TestPluginLine()
    {
        using var dir = new TestFolder();
        LiveAgent Agent(string? version) => new("claude", 1, 0, "c", dir.Path, T0, PluginVersion: version);
        Assert.Contains("no running session", AgentSetup.PluginLine([Agent(null)], "0.15.0"));
        Assert.Equal("Claude Code plugin: 0.15.0, 0.15.0-dev.32 loaded in 2 sessions",
            AgentSetup.PluginLine([Agent("0.15.0"), Agent("0.15.0-dev.32"), Agent(null)], "0.15.0"));
        Assert.Contains("older than the app (0.15.0)", AgentSetup.PluginLine([Agent("0.9.0")], "0.15.0"));
        Assert.DoesNotContain("older", AgentSetup.PluginLine([Agent("0.9.0")], ""));
        Assert.Empty(AgentSetup.LiveAgents(dir.Env(), new FakeProcesses()));
    }

    [Fact]
    public void TestSessionSetKeepsTheName()
    {
        using var dir = new TestFolder();
        var store = new AutomationStore(null);
        void Set(params string[] extra) => Assert.Equal(0, AutomationCLI.Run(
            ["session", "set", "--pr", "octo-org/widgets#1", "--session", "s1", "--cwd", dir.Path, ..extra], store, dir.Env(), T0).Status);
        Set("--name", new string('n', 90));
        Assert.Equal(80, store.Load().Sessions.FirstOrDefault()?.Name?.Length);
        Set();
        Assert.Equal(80, store.Load().Sessions.FirstOrDefault()?.Name?.Length);
    }
}
