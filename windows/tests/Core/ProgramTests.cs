using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace PullPing.Tests;

public sealed class ProgramTests
{
    [Fact]
    public async Task NoArgumentsPrintHelp()
    {
        using var folder = new TestFolder();
        var (output, error, status) = await Run(folder, []);
        Assert.Equal(0, status);
        Assert.Empty(error);
        Assert.Contains("Usage: pullping <command> [options]", output, StringComparison.Ordinal);
        Assert.Contains("session set|show|list|rm|find|resume|prune", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VersionComesFromTheProgramFile()
    {
        using var folder = new TestFolder();
        var (output, error, status) = await Run(folder, ["--version"]);
        var version = FileVersionInfo.GetVersionInfo(Path.ChangeExtension(Executable(), ".dll")).ProductVersion?.Split('+', 2)[0];
        Assert.False(string.IsNullOrEmpty(version));
        Assert.Equal(0, status);
        Assert.Empty(error);
        Assert.Equal(version, output.TrimEnd('\r', '\n'));
    }

    [Fact]
    public async Task RuleNameRoundTripsHebrewAndEmoji()
    {
        using var folder = new TestFolder();
        const string name = "בדיקת שינויים 🐙";
        var added = await Run(folder, ["rule", "add", "--name", name, "--on", "ciFailed", "--json"]);
        Assert.Equal(0, added.Status);
        Assert.Empty(added.Error);
        Assert.Equal(name, Json.Object(Json.Parse(added.Output)).Need("name", Json.Text));

        var listed = await Run(folder, ["rule", "list", "--json"]);
        Assert.Equal(0, listed.Status);
        Assert.Empty(listed.Error);
        var rule = Assert.Single(Json.Array(Json.Parse(listed.Output)));
        Assert.Equal(name, Json.Object(rule).Need("name", Json.Text));
        Assert.Contains(name, listed.Output, StringComparison.Ordinal);
        Assert.True(folder.Has("data", "automations.json"));
    }

    [Fact]
    public async Task UsageErrorGoesToStandardError()
    {
        using var folder = new TestFolder();
        var (output, error, status) = await Run(folder, ["rule", "add", "--name", "Check CI"]);
        Assert.Equal(2, status);
        Assert.Empty(output);
        Assert.Contains("--on is required", error, StringComparison.Ordinal);
        Assert.Contains("pullping rule --help", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HookWithBrokenInputIsSilentAndSucceeds()
    {
        using var folder = new TestFolder();
        var (output, error, status) = await Run(folder, ["live", "hook", "session-start"], "{broken");
        Assert.Equal(0, status);
        Assert.Empty(output);
        Assert.Empty(error);
    }

    private static string Executable([CallerFilePath] string source = "")
    {
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));
        var program = Path.Combine(root, "src", "Cli", "bin", configuration, "net10.0", OperatingSystem.IsWindows() ? "pullping.exe" : "pullping");
        Assert.True(File.Exists(program), $"Build windows/src/Cli first ({configuration}).");
        return program;
    }

    private static async Task<(string Output, string Error, int Status)> Run(TestFolder folder, IReadOnlyList<string> args, string input = "")
    {
        var info = new ProcessStartInfo(Executable(), args)
        {
            UseShellExecute = false,
            WorkingDirectory = folder.Path,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "DOTNET_ROOT", "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X64" })
            if (Environment.GetEnvironmentVariable(key) is { } value) info.Environment[key] = value;
        foreach (var (key, value) in folder.Env()) info.Environment[key] = value;

        using var process = Process.Start(info)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await Task.WhenAll(output, error, process.WaitForExitAsync(deadline.Token));
            return (await output, await error, process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw new TimeoutException("pullping did not finish within 15 seconds");
        }
    }
}
