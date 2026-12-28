using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// A stand-in for Claude Code in tests of the whole chain: it writes down how it was started, keeps a transcript, runs PullPing's session hook and listener as
// the plugin does, and writes down every event that reaches it. It asks no model and uses no network.
//
// FAKE_CLAUDE: its folder. `starts.jsonl` and `events.jsonl` are written there; a file `stop` ends every copy. FAKE_CLAUDE_PULLPING: pullping.exe.
// FAKE_CLAUDE_SECONDS: ends by itself after so long (default 600). With `-p` (a background run) it answers with a draft after the seconds in the file `thinks`.
if (Environment.GetEnvironmentVariable("FAKE_CLAUDE") is not { Length: > 0 } folder) { Console.Error.WriteLine("FAKE_CLAUDE is not set"); return 2; }
Directory.CreateDirectory(folder);
var session = "";
for (var i = 0; i + 1 < args.Length; i++) if (args[i] is "--session-id" or "--resume") session = args[i + 1];
var variables = Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(x => x.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || x.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)).Order();
Append("starts.jsonl", new JsonObject
{
    ["at"] = DateTime.UtcNow.ToString("O"), ["pid"] = Environment.ProcessId, ["cwd"] = Environment.CurrentDirectory,
    ["args"] = new JsonArray([.. args.Select(x => (JsonNode)x)]), ["variables"] = new JsonArray([.. variables.Select(x => (JsonNode)x)]),
});
if (args.Contains("-p"))
{
    var prompt = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8).ReadToEnd();
    var thinks = Path.Combine(folder, "thinks");
    if (File.Exists(thinks)) Thread.Sleep(TimeSpan.FromSeconds(int.Parse(File.ReadAllText(thinks), System.Globalization.CultureInfo.InvariantCulture)));
    using var answer = Console.OpenStandardOutput();
    answer.Write(Encoding.UTF8.GetBytes(new JsonObject
    {
        ["type"] = "result", ["is_error"] = false, ["session_id"] = session,
        ["structured_output"] = new JsonObject
        {
            ["summary"] = $"Read {prompt.Length} characters", ["verdict"] = "comment", ["body"] = "Looks good — one question about the cache. שלום", ["comments"] = new JsonArray(),
        },
    }.ToJsonString()));
    Append("answers.jsonl", new JsonObject { ["pid"] = Environment.ProcessId });
    return 0;
}
if (session.Length == 0 || Environment.GetEnvironmentVariable("FAKE_CLAUDE_PULLPING") is not { Length: > 0 } pullping) return 0;

var home = Environment.GetEnvironmentVariable("HOME") ?? throw new InvalidOperationException("HOME must name a test folder");
var project = Path.Combine(home, ".claude", "projects", string.Concat(Environment.CurrentDirectory.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')));
Directory.CreateDirectory(project);
var transcript = Path.Combine(project, session + ".jsonl");
File.AppendAllText(transcript, new JsonObject
{
    ["type"] = "user", ["sessionId"] = session, ["cwd"] = Environment.CurrentDirectory, ["timestamp"] = DateTime.UtcNow.ToString("O"),
    ["message"] = new JsonObject { ["role"] = "user", ["content"] = args[^1] },
}.ToJsonString() + "\n");

Hook("session-start");
using var listener = Start(["live", "listen"], reads: false);
listener.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line) Append("events.jsonl", new JsonObject { ["at"] = DateTime.UtcNow.ToString("O"), ["pid"] = Environment.ProcessId, ["session"] = session, ["line"] = line }); };
listener.BeginOutputReadLine();
Console.WriteLine($"Stand-in for Claude Code, session {session}");
var seconds = double.TryParse(Environment.GetEnvironmentVariable("FAKE_CLAUDE_SECONDS"), out var given) ? given : 600;
for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < seconds && !File.Exists(Path.Combine(folder, "stop")); Thread.Sleep(100)) { }
Hook("session-end");
try { listener.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
return 0;

void Hook(string name)
{
    using var hook = Start(["live", "hook", name], reads: true);
    hook.StandardInput.Write(new JsonObject { ["session_id"] = session, ["cwd"] = Environment.CurrentDirectory, ["transcript_path"] = transcript, ["hook_event_name"] = name, ["source"] = "startup" }.ToJsonString());
    hook.StandardInput.Close();
    hook.WaitForExit(5000);
}

Process Start(string[] arguments, bool reads)
{
    var info = new ProcessStartInfo(pullping) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = reads, StandardOutputEncoding = Encoding.UTF8 };
    foreach (var one in arguments) info.ArgumentList.Add(one);
    info.Environment["CLAUDE_CODE_SESSION_ID"] = session;
    return Process.Start(info)!;
}

void Append(string name, JsonObject line)
{
    var data = Encoding.UTF8.GetBytes(line.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
    for (var tries = 0; ; tries++)
    {
        try
        {
            using var file = new FileStream(Path.Combine(folder, name), FileMode.Append, FileAccess.Write, FileShare.Read);
            file.Write(data);
            return;
        }
        catch (IOException) when (tries < 100) { Thread.Sleep(20); }
    }
}
