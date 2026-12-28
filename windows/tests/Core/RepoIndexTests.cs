using System.Diagnostics;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class RepoIndexTests : IDisposable
{
    private readonly TestFolder home = new();

    public void Dispose() => home.Dispose();

    private async Task<string> Git(string dir, params string[] args)
    {
        var info = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "git.exe" : "/usr/bin/git",
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.Environment.Clear();
        foreach (var pair in home.Env()) info.Environment[pair.Key] = pair.Value;
        if (OperatingSystem.IsWindows())
        {
            foreach (var key in new[] { "SystemRoot", "PATH" })
                info.Environment[key] = Environment.GetEnvironmentVariable(key);
        }
        info.Environment["GIT_CONFIG_GLOBAL"] = home["empty-gitconfig"];
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_TEMPLATE_DIR"] = home.Folder("empty-template");
        foreach (var arg in new[] { "-C", dir, "-c", "user.name=Test", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false" }.Concat(args))
            info.ArgumentList.Add(arg);
        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(p.ExitCode == 0, await error);
        return await output;
    }

    private async Task<string> Clone(string relative, params string[] remotes)
    {
        var dir = home.Folder(relative.Split('/'));
        await Git(dir, "init", "-q", "-b", "main");
        await Git(dir, "commit", "-q", "--allow-empty", "-m", "init");
        for (var i = 0; i < remotes.Length; i++)
            await Git(dir, "remote", "add", i == 0 ? "origin" : $"r{i}", remotes[i]);
        return dir;
    }

    [Fact]
    public void TestKeyFromEveryRemoteForm()
    {
        foreach (var url in new[] { "git@github-team:octo-org/Widgets.git", "https://github.com/octo-org/Widgets.git", "github-work:octo-org/Widgets.git",
            "github-team:octo-org/Widgets", "git@github.com:octo-org/Widgets.git", "git@github-work:octo-org/Widgets.git",
            "https://github.com/octo-org/Widgets/", "ssh://git@host/octo-org/Widgets", "gh:octo-org/Widgets", " git@x:octo-org/Widgets.git/ " })
            Assert.Equal("octo-org/widgets", RepoIndex.Key(url));
        Assert.Null(RepoIndex.Key("git@host:repo.git"));
        Assert.Null(RepoIndex.Key(""));
    }

    [Fact]
    public async Task TestScanFindsClonesWorktreesAndSkipsLeavesAndJunk()
    {
        var widgets = await Clone("Code/Team/widgets", "git@github-team:octo-org/Widgets.git", "https://github.com/fork/widgets");
        var cacheDir = home["Code", "Team", "widgets-cache"];
        var outside = home["Elsewhere", "widgets-out"];
        await Git(widgets, "worktree", "add", "-q", "-b", "feature/cache", cacheDir);
        await Git(widgets, "worktree", "add", "-q", "-b", "outside", outside);
        await Clone("Code/Team/widgets/vendor/inner", "git@x:a/inner.git");
        await Clone("Code/src/github.com/octo-org/gadgets", "https://github.com/octo-org/gadgets.git");
        var gizmo = await Clone("Code/src/octo-org/gizmo", "https://github.com/octo-org/gizmo.git");
        await Clone("Code/.hidden/x", "git@x:a/hidden.git");
        await Clone("Code/node_modules/y", "git@x:a/nm.git");
        var norem = await Clone("Code/norem");
        var index = RepoIndex.Scan(["~/Code", "~/Missing"], home.Path, T0);
        Assert.False(index.Truncated);
        Assert.Equal(new[] { "~/Code", "~/Missing" }, index.Roots);
        Assert.Equal(new[] { widgets, cacheDir, norem, gizmo, outside }.Order(StringComparer.Ordinal), index.Entries.Select(x => x.Path).Order(StringComparer.Ordinal));
        var main = Assert.Single(index.Entries, x => x.Path == widgets);
        Assert.Equal(new RepoEntry(widgets, widgets, "main", ["octo-org/widgets", "fork/widgets"], home["Code"]), main);
        var cache = Assert.Single(index.Entries, x => x.Path.EndsWith("widgets-cache", StringComparison.Ordinal));
        Assert.Equal(new[] { widgets, "feature/cache" }, new[] { cache.Main, cache.Branch });
        Assert.Equal(main.Keys, cache.Keys);
        Assert.Equal(ValueList<string>.Empty, index.Entries.FirstOrDefault(x => x.Path.EndsWith("norem", StringComparison.Ordinal))?.Keys);
        await Git(cacheDir, "checkout", "-q", "--detach");
        Assert.Null(RepoIndex.Scan(["~/Code"], home.Path, T0).Entries.FirstOrDefault(x => x.Path == cacheDir)?.Branch);
        Directory.Delete(outside, recursive: true);
        Assert.DoesNotContain(RepoIndex.Scan(["~/Code"], home.Path, T0).Entries, x => x.Path == outside);
    }

    [Fact]
    public async Task TestMatchesGitWorktreeList()
    {
        var repo = await Clone("Code/repo", "git@github.com:o/r.git");
        await Git(repo, "worktree", "add", "-q", "-b", "topic/one", home["Code", "repo-one"]);
        await Git(repo, "worktree", "add", "-q", "--detach", home["Code", "repo-two"]);
        var porcelain = new List<ValueList<string>>();
        ValueList<string> current = [];
        foreach (var raw in (await Git(repo, "worktree", "list", "--porcelain")).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
                current = [Path.GetFullPath(line[9..].Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar))];
            if (line.StartsWith("branch refs/heads/", StringComparison.Ordinal))
                current = current.Add(line[18..]);
            if (line.Length == 0 && current.Count != 0)
            {
                porcelain.Add(current);
                current = [];
            }
        }
        if (current.Count != 0) porcelain.Add(current);
        var index = RepoIndex.Scan(["~/Code"], home.Path, T0);
        var ours = index.Entries.Select(x => x.Branch is null ? ValueList.Create<string>([x.Path]) : ValueList.Create<string>([x.Path, x.Branch])).ToArray();
        Assert.Equal(porcelain.FirstOrDefault(), ours.FirstOrDefault());
        Assert.True(ours.ToHashSet().SetEquals(porcelain));
        Assert.Equal(3, ours.Length);
        Assert.Equal(repo, Assert.Single(index.Entries.Select(x => x.Main).Distinct()));
    }

    [Fact]
    public async Task TestInspectWalksUpFromASubfolder()
    {
        var repo = await Clone("Code/repo", "git@github.com:o/r.git");
        var linked = home["Code", "repo-wt"];
        await Git(repo, "worktree", "add", "-q", "-b", "wt", linked);
        var sub = home.Folder("Code", "repo-wt", "Sources", "Deep");
        Assert.Equal(new RepoEntry(linked, repo, "wt", ["o/r"], null), RepoIndex.Inspect(sub));
        Assert.Null(RepoIndex.Inspect(home["Code"]));
    }

    [Fact]
    public async Task TestSeparateGitDirAndRelativePaths()
    {
        var sep = home.Folder("Code", "sep");
        home.Folder("GitDirs");
        await Git(sep, "init", "-q", "-b", "main", "--separate-git-dir", home["GitDirs", "sep.git"]);
        await Git(sep, "remote", "add", "origin", "git@github.com:o/sep.git");
        Assert.Equal<ValueList<RepoEntry>>([new(sep, sep, "main", ["o/sep"], null)], RepoIndex.EntriesAt(sep, null));
        var repo = await Clone("Code/repo", "git@github.com:o/r.git");
        var linked = home["Code", "repo-rel"];
        await Git(repo, "worktree", "add", "-q", "-b", "rel", linked);
        System.IO.File.Delete(home["Code", "repo-rel", ".git"]);  // hidden on Windows: it can't be overwritten
        home.Write("gitdir: ../repo/.git/worktrees/repo-rel\n", "Code", "repo-rel", ".git");
        home.Write("../../../../repo-rel/.git\n", "Code", "repo", ".git", "worktrees", "repo-rel", "gitdir");
        Assert.Equal<ValueList<RepoEntry>>([new(linked, repo, "rel", ["o/r"], null)], RepoIndex.EntriesAt(linked, null));
        Assert.Equal(new[] { repo, linked }, RepoIndex.EntriesAt(repo, null)?.Select(x => x.Path));
    }

    [Fact]
    public async Task TestFolderCap()
    {
        for (var i = 0; i < 30; i++) home.Folder("Code", $"d{i}");
        await Clone("Code/zz", "git@x:o/zz.git");
        var full = RepoIndex.Scan(["~/Code"], home.Path, T0);
        Assert.Single(full.Entries);
        Assert.False(full.Truncated);
        var capped = RepoIndex.Scan(["~/Code"], home.Path, T0, cap: 30);
        Assert.Empty(capped.Entries);
        Assert.True(capped.Truncated);
    }

    private RepoLocation Locate(RepoFolders folders, string? headRef = null, params string[] hints) =>
        RepoLocator.Locate("octo-org/widgets", headRef, hints, folders, RepoIndex.Scan(folders.Roots, home.Path, T0), home.Path);

    [Fact]
    public async Task TestEachSourceInOrder()
    {
        var fallback = home.Folder("Fallback");
        var folders = new RepoFolders { Roots = ["~/Code/Team", "~/Code/Work"], Fallback = "~/Fallback" };
        Assert.Equal(new RepoLocation(fallback, fallback, fallback, fallback, "fallback"), Locate(folders));
        var named = home.Folder("Code", "Work", "Widgets");
        Assert.Equal("name", Locate(folders).Source);
        Assert.Equal(named, Locate(folders).RepoDir);
        Assert.Equal(home["Code", "Work"], Locate(folders).RepoRoot);
        var renamed = await Clone("Code/Work/my-widgets-clone", "https://github.com/octo-org/widgets.git");
        Assert.Equal("remote", Locate(folders).Source);
        Assert.Equal(renamed, Locate(folders).RepoDir);
        var hinted = await Clone("Hinted/w", "github-team:octo-org/widgets");
        var sub = home.Folder("Hinted", "w", "sub");
        var unrelated = await Clone("Other", "git@x:someone/else.git");
        var hint = Locate(folders, null, home["Code", "Team"], unrelated, sub);
        Assert.Equal(new[] { "hint", hinted, hinted }, new[] { hint.Source, hint.RepoDir, hint.RepoRoot });
        folders = folders with { Overrides = ValueMap.Of(("octo-org/widgets", "~/Code/Work/Widgets")) };
        var chosen = Locate(folders, null, hinted);
        Assert.Equal(new[] { "override", named, named }, new[] { chosen.Source, chosen.RepoDir, chosen.MainDir });
        folders = folders with { Overrides = ValueMap.Of(("octo-org/widgets", "~/Gone")) };
        Assert.Equal("hint", Locate(folders, null, hinted).Source);
    }

    [Fact]
    public async Task TestRemoteMatchOrderAndWorktrees()
    {
        var folders = new RepoFolders { Roots = ["~/Code/Team", "~/Code/Work"] };
        var work = await Clone("Code/Work/widgets", "github-work:octo-org/widgets.git");
        var team = await Clone("Code/Team/b-widgets", "git@github-team:octo-org/widgets.git");
        var cache = home["Code", "Team", "a-widgets-cache"];
        var far = home["Far", "widgets-far"];
        await Git(team, "worktree", "add", "-q", "-b", "feature/cache", cache);
        await Git(team, "worktree", "add", "-q", "-b", "far", far);
        var found = Locate(folders, "feature/cache");
        Assert.Equal(new[] { "remote", team, team, cache, home["Code", "Team"] }, new[] { found.Source, found.RepoDir, found.MainDir, found.WorktreeDir, found.RepoRoot });
        Assert.Equal(far, Locate(folders, "far").WorktreeDir);
        Assert.Equal(team, Locate(folders, "nope").WorktreeDir);
        Assert.Equal(team, Locate(folders).WorktreeDir);
        folders = folders with { Roots = folders.Roots.Reverse().ToValueList() };
        Assert.Equal(work, Locate(folders).RepoDir);
        Assert.Equal(cache, Locate(folders, "feature/cache").WorktreeDir);
    }

    [Fact]
    public async Task TestNameUnderRootRejectsAnotherRepository()
    {
        var folders = new RepoFolders { Roots = ["~/Code"] };
        var other = await Clone("Code/widgets", "git@github.com:someone/widgets.git");
        Assert.Equal("fallback", Locate(folders).Source);
        Directory.Move(other, home["moved away"]);  // not deleted: git writes its files read-only
        var bare = await Clone("Code/widgets");
        Assert.Equal(new[] { "name", bare }, new[] { Locate(folders).Source, Locate(folders).RepoDir });
    }

    [Fact]
    public async Task TestPlanScansOnlyForFolderPlaceholders()
    {
        var clone = await Clone("Code/w", "git@github.com:octo-org/widgets.git");
        var pr = new TrackedPR("PR_1", Guid.NewGuid(), T0) { Repo = "octo-org/widgets", Number = 12, HeadRef = "main" };
        var a = new Automation("R", [EventKind.Comment], prompt: "{repo_dir}|{repo_root}|{main_dir}|{worktree_dir}|{branch}",
            workingDirectory: "{worktree_dir}", createdAt: T0);
        LaunchPlan Plan(Automation rule, LaunchPlanner.Options? options = null) =>
            LaunchPlanner.Plan(rule, pr, null, "", "R", home["runs"], home.Path, options);
        Assert.Equal($"\n{clone}|{home["Code"]}|{clone}|{clone}|main", Plan(a).PromptText);
        a = a with { WorkingDirectory = "~" };
        var fallback = home.Folder("Fallback");
        var given = Plan(a, new() { Folders = new() { Fallback = fallback }, Index = new(T0) });
        Assert.Equal($"\n{fallback}|{fallback}|{fallback}|{fallback}|main", given.PromptText);
        Assert.Equal("\nwidgets", Plan(a with { Prompt = "{repo_name}" }).PromptText);
    }
}
