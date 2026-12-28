using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace PullPing.Tests;

/// <summary>
/// The Claude Code plugin for Windows (`windows/plugin`) against the Mac's (`plugin/pullping`): the same hooks, monitor and skill. It reads the sources, so it
/// is skipped where only the built tests are.
/// </summary>
public sealed class PluginTests
{
    private static string Root([CallerFilePath] string file = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", ".."));
        Assert.SkipUnless(Directory.Exists(Path.Combine(root, "windows", "plugin")), "the sources are not here");
        return root;
    }

    private static string Mac(params string[] name) => File.ReadAllText(Path.Combine([Root(), "plugin", "pullping", .. name])).ReplaceLineEndings("\n");
    private static string Pc(params string[] name) => File.ReadAllText(Path.Combine([Root(), "windows", "plugin", .. name])).ReplaceLineEndings("\n");

    /// <summary>The hooks start the program itself, without a shell: that is the only difference.</summary>
    [Fact]
    public void HooksAreTheMacsInExecForm()
    {
        const string program = "${CLAUDE_PLUGIN_ROOT}/bin/pullping";
        var (mac, pc) = (Json.Object(Json.Parse(Mac("hooks", "hooks.json"))), Json.Object(Json.Parse(Pc("hooks", "hooks.json"))));
        var count = 0;
        foreach (var hook in pc["hooks"]!.AsObject().SelectMany(x => x.Value!.AsArray()).SelectMany(x => x!["hooks"]!.AsArray()).Select(x => x!.AsObject()))
        {
            Assert.Equal(program, Json.AsText(hook["command"]));
            var args = Json.Texts(hook["args"]);
            Assert.Equal(["live", "hook"], args.Take(2));
            // What the program answers to: an unknown name would be silent.
            Assert.Contains(args[2], new[] { "session-start", "stop", "ask-open", "ask-closed", "session-end" });
            hook["command"] = $"\"{program}\" {string.Join(" ", args)}";
            hook.Remove("args");
            count++;
        }
        Assert.Equal(6, count);
        Assert.Equal(Json.Write(mac, JsonStyle.Pretties), Json.Write(pc, JsonStyle.Pretties));
    }

    [Fact]
    public void MonitorAndNameAreTheMacs()
    {
        Assert.Equal(Mac("monitors", "monitors.json"), Pc("monitors", "monitors.json"));
        Assert.Equal(Mac(".claude-plugin", "plugin.json"), Pc(".claude-plugin", "plugin.json"));
    }

    [Fact]
    public void TheSkillIsTheMacsButForWindowsWords()
    {
        var (mac, pc) = (Text.Lines(Mac("skills", "pullping", "SKILL.md")), Text.Lines(Pc("skills", "pullping", "SKILL.md")));
        Assert.StartsWith("- Told that the PullPing monitor stopped:", Assert.Single(mac.Except(pc)), StringComparison.Ordinal);
        Assert.Collection(pc.Except(mac), x => Assert.Contains("$env:CLAUDE_CODE_SESSION_ID", x, StringComparison.Ordinal),
            x => Assert.StartsWith("- Told that the PullPing monitor stopped: run `pullping live status` first.", x, StringComparison.Ordinal));
        Assert.DoesNotContain("Mac", string.Join("\n", pc).Replace("macOS", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    /// <summary>The Mac's shell script has no place here: the packaging step puts the program into `bin`.</summary>
    [Fact]
    public void ItHoldsNoProgramOfItsOwn() => Assert.False(Directory.Exists(Path.Combine(Root(), "windows", "plugin", "bin")));

    [Fact]
    public void ThePackageHasAMarketplaceThatFindsThePlugin()
    {
        var root = Root();
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the package is made on the Mac");
        using var folder = new TestFolder();
        using var make = Process.Start("/bin/sh", [Path.Combine(root, "windows", "Scripts", "make-plugin.sh"), folder["market"]]);
        make.WaitForExit();
        Assert.Equal(0, make.ExitCode);
        var market = Json.Object(Json.Parse(folder.Text("market", ".claude-plugin", "marketplace.json")));
        var plugin = Assert.Single(market.Need("plugins", Json.Array))!.AsObject();
        Assert.Equal(("pullping", "pullping", "./plugin"), (Json.AsText(market["name"]), Json.AsText(plugin["name"]), Json.AsText(plugin["source"])));
        foreach (var file in new[] { ".claude-plugin/plugin.json", "hooks/hooks.json", "monitors/monitors.json", "skills/pullping/SKILL.md" }) Assert.True(folder.Has("market", "plugin", file), file);
    }
}
