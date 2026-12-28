using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TranscriptBytes = PullPing.SessionFinder.TranscriptBytes;

namespace PullPing;

/// <summary>How surely a transcript is about one item. Works on bytes: transcripts are long.</summary>
internal sealed class SessionEvidence(Url url, string repo, int number, bool discussion, DateTimeOffset? created)
{
    /// <summary>In order: a later one is surer.</summary>
    internal enum Level { Mention, Asked, Worked, Sent }

    internal const int FewItems = 3;
    internal const int ManyItems = 10;

    internal Url Url { get; } = url;
    internal string Repo { get; } = repo;
    internal int Number { get; } = number;
    internal bool Discussion { get; } = discussion;
    internal DateTimeOffset? Created { get; } = created;

    private string Digits => Number.ToString(CultureInfo.InvariantCulture);
    private bool PullRequest => Url.Path.Contains("/pull/", StringComparison.Ordinal);

    /// <summary>`stop` true = the time is up.</summary>
    internal Level? LevelIn(ReadOnlyMemory<byte> data, AgentKind agent, Func<bool>? stop = null) =>
        LevelIn(new TranscriptBytes(data, stop), agent);

    internal Level? LevelIn(TranscriptBytes data, AgentKind agent)
    {
        var level = Highest(data, agent);
        if (level is null or Level.Sent || !IsAskedAboutMany(data, agent)) return level;
        return level == Level.Worked ? Level.Mention : null;
    }

    private Level? Highest(TranscriptBytes data, AgentKind agent)
    {
        Level? best = null;
        bool? sameRepo = null;
        var digits = Encoding.UTF8.GetBytes(Digits);
        if (data.IndexOf(digits, wholeNumber: true) < 0) return null;

        // Look for the repository, command subcommand (also after gh.exe), or a pull ref. Parse only lines with the number nearby.
        string[] words = PullRequest ? [Repo, " pr ", $"pull/{Digits}/"] : Discussion ? [Repo] : [Repo, " issue "];
        foreach (var word in words)
        {
            var needle = Encoding.UTF8.GetBytes(word);
            var reach = word == Repo ? 14 + digits.Length : 300;
            var from = 0;
            while (!data.Stopped && data.IndexOf(needle, from) is >= 0 and var hit)
            {
                from = hit + needle.Length;
                if (data.IndexOf(digits, hit, Math.Min(from + reach, data.Length), wholeNumber: true) < 0) continue;
                var (start, end) = data.Line(hit);
                from = end + 1;
                var record = data.ReadObject(start, end);
                Level? level;
                if (agent == AgentKind.Codex && Opened(record, data)) level = Level.Worked;
                else
                {
                    level = Judge(record, agent, byNumber: true);
                    if (level is null || level <= best) continue;
                    var sure = Judge(record, agent, byNumber: false);
                    if (sure != level && !(sameRepo ??= IsOfRepository(data))) level = sure;
                }
                if (level is not null && (best is null || level > best)) best = level;
                if (best == Level.Sent) return best;
            }
        }
        return best;
    }

    /// <summary>A bare number names the item only if the transcript identifies the repository and names no fork with that number.</summary>
    private bool IsOfRepository(TranscriptBytes data)
    {
        if (data.IndexOf(Encoding.UTF8.GetBytes(Repo)) < 0 && data.IndexOf(Encoding.UTF8.GetBytes(Repo.ToLowerInvariant())) < 0) return false;
        var parts = Repo.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var owner = Encoding.UTF8.GetBytes(parts.FirstOrDefault()?.ToLowerInvariant() ?? "");
        var name = parts.LastOrDefault() ?? "";
        foreach (var tail in new[] { $"/{name}#{Digits}", $"/{name}/pull/{Digits}", $"/{name}/issues/{Digits}" })
        {
            var needle = Encoding.UTF8.GetBytes(tail);
            var from = 0;
            while (data.IndexOf(needle, from, wholeNumber: true) is >= 0 and var hit)
            {
                from = hit + needle.Length;
                var start = hit - owner.Length;
                if (start < 0) return false;
                for (var i = 0; i < owner.Length; i++)
                {
                    var b = data.ByteAt(start + i);
                    if (b is >= (byte)'A' and <= (byte)'Z') b += 32;
                    if (b != owner[i]) return false;
                }
                if (start > 0 && IsRepoWord(data.ByteAt(start - 1)) && (start < 2 || data.ByteAt(start - 2) != (byte)'\\')) return false;
            }
        }
        return !data.Stopped;
    }

    private static bool IsRepoWord(byte b) => char.IsAsciiLetterOrDigit((char)b) || b is (byte)'-' or (byte)'_' or (byte)'.';

    private bool Opened(JsonObject? record, TranscriptBytes data)
    {
        var item = record.At("payload");
        if (Json.AsText(item.At("type")) != "function_call_output" || Json.AsText(item.At("call_id")) is not { } id) return false;
        var output = Json.AsText(item.At("output")) ?? (Blocks(item.At("output")) is { } blocks ? BlockText(blocks) : null);
        if (output is null || !IsAddress(output) || CountItems(output, 2)?.Count != 1) return false;
        var call = data.IndexOf(Encoding.UTF8.GetBytes($"\"{id}\""));
        if (call < 0) return false;
        var (start, end) = data.Line(call);
        if (data.IndexOf("\"function_call\""u8, start, end) < 0) return false;
        if (data.IndexOf("gh pr create"u8, start, end) >= 0 || data.IndexOf("gh issue create"u8, start, end) >= 0) return true;
        var args = FunctionArguments(data.ReadObject(start, end).At("payload"));
        return CommandText(args.At("cmd") ?? args.At("command")) is { } command &&
            Segments(command).Any(words => words.Length >= 3 && Executable(words[0]) == "gh" && words[1] is "pr" or "issue" && words[2] == "create");
    }

    private static bool IsAskedAboutMany(TranscriptBytes data, AgentKind agent)
    {
        var items = new HashSet<string>(StringComparer.Ordinal);
        var seen = -1;
        foreach (var part in new[] { "/pull/", "/issues/", "/discussions/" })
        {
            var needle = Encoding.UTF8.GetBytes(part);
            var from = 0;
            while (data.IndexOf(needle, from) is >= 0 and var hit)
            {
                var (start, end) = data.Line(hit);
                from = end + 1;
                if (start == seen || data.IndexOf("\"role\":\"user\""u8, start, end) < 0) continue;
                seen = start;
                var record = data.ReadObject(start, end);
                var prompt = agent == AgentKind.Claude ? ClaudePrompt(record) : CodexPrompt(record);
                if (prompt is not null && IsPrompt(prompt) && CountItems(prompt, ManyItems + 1) is { } named) items.UnionWith(named);
                if (items.Count > ManyItems) return true;
            }
        }
        return false;
    }

    private Level? Judge(JsonObject? record, AgentKind agent, bool byNumber)
    {
        if (record is null) return null;
        if (Created is { } created && (Dates.ParseIso(Json.AsText(record.At("timestamp"))) is not { } at || at < created)) return null;
        return agent == AgentKind.Claude ? Claude(record, byNumber) : Codex(record, byNumber);
    }

    private Level? Claude(JsonObject record, bool byNumber)
    {
        if (ClaudePrompt(record) is { } prompt) return Prompt(prompt);
        if (Json.AsText(record.At("type")) != "assistant" || Json.AsFlag(record.At("isSidechain")) == true) return null;
        var blocks = Blocks(record.At("message").At("content"));
        var cwd = Json.AsText(record.At("cwd")) ?? "";
        var best = Says(BlockText(blocks));
        if (blocks is null) return best;
        foreach (var block in blocks)
        {
            if (Json.AsText(block.At("input").At("command")) is { } command && Runs(command, cwd, byNumber) is { } level && (best is null || level > best))
                best = level;
        }
        return best;
    }

    private static string? ClaudePrompt(JsonObject? record)
    {
        if (Json.AsFlag(record.At("isMeta")) == true || Json.AsFlag(record.At("isCompactSummary")) == true || Json.AsFlag(record.At("isSidechain")) == true) return null;
        var attachment = record.At("attachment");
        var content = Json.AsText(record.At("type")) switch
        {
            "user" => record.At("message").At("content"),
            "attachment" when Json.AsText(attachment.At("type")) == "queued_command" => attachment.At("prompt"),
            _ => null,
        };
        if (Json.AsText(content) is { } prompt) return prompt;
        var blocks = Blocks(content);
        return blocks is not null && !blocks.Any(block => Json.AsText(block.At("type")) == "tool_result") ? BlockText(blocks) : null;
    }

    private static string? CodexPrompt(JsonObject? record)
    {
        var item = record.At("payload");
        return Json.AsText(item.At("type")) == "message" && Json.AsText(item.At("role")) == "user" ? BlockText(Blocks(item.At("content"))) : null;
    }

    private Level? Codex(JsonObject record, bool byNumber)
    {
        if (CodexPrompt(record) is { } prompt) return Prompt(prompt);
        var payload = record.At("payload");
        var item = (payload.At("item") as JsonObject) ?? payload;
        switch (Json.AsText(item.At("type")))
        {
            case "message":
                return Json.AsText(item.At("role")) == "assistant" ? Says(BlockText(Blocks(item.At("content")))) : null;
            case "function_call":
                var args = FunctionArguments(item);
                return Command(args.At("cmd") ?? args.At("command"), args.At("workdir"), byNumber);
            case "local_shell_call":
                var action = item.At("action");
                return Command(action.At("command"), action.At("working_directory"), byNumber);
            case "CommandExecution":
                return Command(item.At("command"), item.At("cwd"), byNumber);
            default:
                return null;
        }
    }

    private static JsonNode? FunctionArguments(JsonNode? item) =>
        Json.AsText(item.At("arguments")) is { } raw ? Json.TryParse(Encoding.UTF8.GetBytes(raw)) : null;

    private Level? Command(JsonNode? value, JsonNode? cwd, bool byNumber) =>
        CommandText(value) is { } line ? Runs(line, Json.AsText(cwd) ?? "", byNumber) : null;

    private static string? CommandText(JsonNode? value)
    {
        if (Json.AsText(value) is { } line) return line;
        if (value is not JsonArray args) return null;
        var words = args.Select(Json.AsText).OfType<string>().ToArray();
        if (words.Length != args.Count) return null;
        return ShellLine(words) ?? CommandLine.Join(words);
    }

    private static string? ShellLine(string[] words)
    {
        if (words.Length == 3 && words[1].StartsWith('-') && words[1].EndsWith('c')) return words[2];
        if (words.Length == 0 || Executable(words[0]) is not ("powershell" or "pwsh" or "cmd")) return null;
        var at = Array.FindIndex(words, word => word.ToLowerInvariant() is "-c" or "-command" or "/c" or "/k");
        return at >= 0 && at + 1 < words.Length ? string.Join(' ', words[(at + 1)..]) : null;
    }

    private static JsonArray? Blocks(JsonNode? value) => value is JsonArray blocks && blocks.All(block => block is JsonObject) ? blocks : null;
    private static string BlockText(JsonArray? blocks) =>
        blocks is null ? "" : string.Join('\n', blocks.Select(block => Json.AsText(block.At("text"))).OfType<string>());

    private Level? Prompt(string raw)
    {
        var text = PullPing.Text.Trim(raw);
        if (text.StartsWith("<task-notification", StringComparison.Ordinal))
            return PromptLines(text).Any(line => line.Contains("PullPing", StringComparison.Ordinal) && IsAddress(line)) ? Level.Sent : null;
        if (!IsPrompt(text)) return null;
        if (text.StartsWith("PullPing (stack)", StringComparison.Ordinal))
            return PromptLines(text).Any(line => line.StartsWith("- ", StringComparison.Ordinal) && IsAddress(line)) ? Level.Sent : null;
        if (text.StartsWith("PullPing", StringComparison.Ordinal)) return IsAddress(PromptLines(text).First()) ? Level.Sent : null;
        if (!IsAddress(text) || CountItems(text, FewItems + 1) is not { } items) return null;
        return items.Count <= FewItems ? Level.Asked : Level.Mention;
    }

    private static IEnumerable<string> PromptLines(string text)
    {
        // Swift sees CRLF as one character, so it skips that LF when splitting on LF alone.
        var start = 0;
        for (var end = text.IndexOf('\n'); end >= 0; end = text.IndexOf('\n', end + 1))
        {
            if (end > 0 && text[end - 1] == '\r') continue;
            if (end > start) yield return text[start..end];
            start = end + 1;
        }
        if (start < text.Length) yield return text[start..];
    }

    private static readonly string[] NonPrompts = ["<task-notification", "<cross-session-message", "<local-command", "<bash-", "<system-reminder",
        "<environment_context", "<user_instructions", "# AGENTS.md"];

    private static bool IsPrompt(string text) => !NonPrompts.Any(prefix => text.TrimStart().StartsWith(prefix, StringComparison.Ordinal));

    private Level? Says(string text) => IsAddress(text) && CountItems(text, FewItems + 1) is { Count: <= FewItems } ? Level.Mention : null;

    private static readonly TimeSpan RegexLimit = TimeSpan.FromMilliseconds(200);
    private static readonly Regex Items = new(@"([\w.-]+/[\w.-]+)(?:/(?:pull|issues|discussions)/|#)([0-9]+)", RegexOptions.CultureInvariant, RegexLimit);
    private static readonly Regex HereDocument = new("""<<-?\s*['"\\]?(\w+)['"]?[^\n]*\n[\s\S]*?\n\s*\1(?=\s|$)""", RegexOptions.CultureInvariant, RegexLimit);
    private static readonly Regex HereString = new("""@(['"])[^\S\r\n]*\r?\n[\s\S]*?\r?\n\1@""", RegexOptions.CultureInvariant, RegexLimit);

    private static HashSet<string>? CountItems(string text, int max)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            for (var match = Items.Match(text); match.Success; match = match.NextMatch())
            {
                found.Add($"{match.Groups[1].Value}#{match.Groups[2].Value}");
                if (found.Count >= max) break;
            }
        }
        catch (RegexMatchTimeoutException) { return null; }
        return found;
    }

    /// <summary>Commands can act on the item, read it, or just quote it. Only the first two are evidence.</summary>
    internal Level? Runs(string command, string cwd, bool byNumber = true) => Runs(command, cwd, byNumber, unwrapShell: true);

    private Level? Runs(string command, string cwd, bool byNumber, bool unwrapShell)
    {
        string text;
        try
        {
            text = HereString.Replace(HereDocument.Replace(command, " "), " ")
                .Replace("\\\r\n", " ", StringComparison.Ordinal).Replace("\\\n", " ", StringComparison.Ordinal)
                .Replace("`\r\n", " ", StringComparison.Ordinal).Replace("`\n", " ", StringComparison.Ordinal)
                .Replace("^\r\n", " ", StringComparison.Ordinal).Replace("^\n", " ", StringComparison.Ordinal);
        }
        catch (RegexMatchTimeoutException) { return null; }

        var folder = cwd;
        var name = Repo.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        bool InFolder(string path) => byNumber && Paths.Parts(path).Any(part => string.Equals(Text.Canonical(part), Text.Canonical(name ?? ""), StringComparison.OrdinalIgnoreCase));
        Level? best = null;
        string? shellRepo = null;
        foreach (var words in Segments(text))
        {
            if (unwrapShell && Executable(words[0]) is "powershell" or "pwsh" or "cmd" && ShellLine(words) is { } shell)
            {
                if (Runs(shell, folder, byNumber, unwrapShell: false) is { } match && (best is null || match > best)) best = match;
                continue;
            }
            var cd = Array.FindIndex(words, word => word.ToLowerInvariant() is "cd" or "chdir" or "set-location");
            if (cd >= 0 && words.Take(cd).All(Lead.Contains))
            {
                var at = cd + 1;
                if (at < words.Length && words[at].ToLowerInvariant() is "/d" or "-path" or "-literalpath") at++;
                if (at < words.Length) folder = Where(words[at], folder);
                continue;
            }
            const string envAssignment = "$env:GH_REPO=";
            if (words[0].StartsWith(envAssignment, StringComparison.OrdinalIgnoreCase))
            {
                shellRepo = words[0].Length > envAssignment.Length ? words[0][envAssignment.Length..] : words.ElementAtOrDefault(1);
                continue;
            }
            if (words.Length >= 3 && words[0].Equals("$env:GH_REPO", StringComparison.OrdinalIgnoreCase) && words[1] == "=")
                shellRepo = words[2];
            if (words.Length >= 2 && words[0].Equals("set", StringComparison.OrdinalIgnoreCase) && words[1].StartsWith("GH_REPO=", StringComparison.OrdinalIgnoreCase))
                shellRepo = words[1][8..];

            var commandAt = Array.FindIndex(words, word => Executable(word) is "gh" or "git" or "pullping");
            if (commandAt < 0 || !words.Take(commandAt).Select((word, i) => Lead.Contains(word) || word.Contains('=') || (i > 0 && words[i - 1] == "-u")).All(ok => ok))
                continue;
            var args = words[(commandAt + 1)..];
            Level? level;
            switch (Executable(words[commandAt]))
            {
                case "gh":
                    var assigned = words.Take(commandAt).LastOrDefault(word => word.StartsWith("GH_REPO=", StringComparison.Ordinal));
                    var other = assigned is not null ? assigned[8..] : shellRepo;
                    if (!string.IsNullOrEmpty(other)) args = [.. args, "-R", other]; // The command's own -R comes first.
                    level = Gh(args, InFolder(folder));
                    break;
                case "git":
                    var change = Array.IndexOf(args, "-C");
                    var there = change >= 0 && change + 1 < args.Length ? Where(args[change + 1], folder) : folder;
                    level = InFolder(there) && !Discussion && args.Any(word => IsSingleWord(word) && Holds(word, $"pull/{Digits}/")) ? Level.Worked : null;
                    break;
                default:
                    level = args.FirstOrDefault() is not ("activity" or "session" or "pr" or "dismiss" or "undismiss") && args.Any(ArgumentNamesItem) ? Level.Worked : null;
                    break;
            }
            if (level is not null && (best is null || level > best)) best = level;
        }
        return best;
    }

    // Keep whitespace in quoted arguments for paths, and keep quoted separators inside their arguments.
    private static IEnumerable<string[]> Segments(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else if (quote == '"' && c == '\\')
                {
                    var start = i;
                    while (i + 1 < text.Length && text[i + 1] == '\\') i++;
                    var count = i - start + 1;
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        var windowsPath = word.Length >= 2 && ((char.IsAsciiLetter(word[0]) && word[1] == ':') || (word[0] == '\\' && word[1] == '\\'));
                        if (count == 1 && windowsPath && (i + 2 == text.Length || char.IsWhiteSpace(text[i + 2]) || IsSeparator(text[i + 2])))
                        {
                            word.Append('\\');
                            quote = '\0';
                        }
                        else
                        {
                            word.Append('\\', count / 2);
                            if (count % 2 == 0) quote = '\0';
                            else word.Append('"');
                        }
                        i++;
                    }
                    else word.Append('\\', count);
                }
                else if (quote == '"' && c == '`' && i + 1 < text.Length && text[i + 1] == '"') word.Append(text[++i]);
                else word.Append(c);
                continue;
            }
            if (c is '\'' or '"') { quote = c; continue; }
            var separator = IsSeparator(c);
            if (!separator && !char.IsWhiteSpace(c)) { word.Append(c); continue; }
            FinishWord();
            if (separator && words.Count > 0)
            {
                yield return words.ToArray();
                words.Clear();
            }
        }
        if (quote == '\0')
        {
            FinishWord();
            if (words.Count > 0) yield return words.ToArray();
        }

        void FinishWord()
        {
            if (word.Length == 0) return;
            words.Add(word.ToString());
            word.Clear();
        }
    }

    private static bool IsSeparator(char c) => c is ';' or '&' or '|' or '(' or ')' or '`' or '\n';

    private static string Where(string target, string folder)
    {
        target = Paths.FromGitBash(target, windows: true);
        if (target.StartsWith('/') || target.StartsWith('\\') || Paths.HasTilde(target) || (target.Length >= 2 && char.IsAsciiLetter(target[0]) && target[1] == ':'))
            return target;
        var parts = Paths.Parts(folder).ToList();
        var root = parts.Count > 0 && parts[0].EndsWith(':') ? 1 : 0;
        foreach (var part in Paths.Parts(target))
        {
            if (part == "..")
            {
                if (parts.Count > root) parts.RemoveAt(parts.Count - 1);
            }
            else if (part != ".") parts.Add(part);
        }
        return string.Join('/', parts);
    }

    private static string Executable(string word)
    {
        var at = word.LastIndexOfAny(['/', '\\']);
        var name = word[(at + 1)..].ToLowerInvariant();
        return name.EndsWith(".exe", StringComparison.Ordinal) || name.EndsWith(".cmd", StringComparison.Ordinal) || name.EndsWith(".bat", StringComparison.Ordinal) ? name[..^4] : name;
    }

    private static readonly ValueSet<string> Lead = ["env", "-u", "command", "exec", "time", "nice", "sudo", "then", "do", "else", "if", "while", "until", "!", "{", "$"];

    private Level? Gh(string[] args, bool inFolder)
    {
        if (args.FirstOrDefault() == "api")
        {
            if (Discussion || !args.Any(word => IsSingleWord(word) && (Holds(word, $"{Repo}/pulls/{Digits}") || Holds(word, $"{Repo}/issues/{Digits}")))) return null;
            var at = Array.FindIndex(args, arg => arg is "-X" or "--method");
            var sends = at >= 0 && at + 1 < args.Length ? !args[at + 1].Equals("GET", StringComparison.OrdinalIgnoreCase)
                : args.Any(arg => arg is "-f" or "-F" or "--field" or "--raw-field" or "--input");
            return sends ? Level.Worked : Level.Mention;
        }
        if (args.Length <= 2 || args[0] is not ("pr" or "issue") || args[1] is "list" or "status" or "create" || !Names(args, inFolder)) return null;
        return args[1] is "view" or "diff" or "checks" ? Level.Mention : Level.Worked;
    }

    private bool Names(string[] args, bool inFolder)
    {
        if (args.Any(ArgumentNamesItem)) return true;
        var digits = Digits;
        if (Discussion || !Enumerable.Range(2, args.Length - 2).Any(i => (args[i] == digits || args[i] == "#" + digits) && args[i - 1] is not ("-L" or "--limit")))
            return false;
        for (var i = 0; i < args.Length; i++)
        {
            var word = args[i];
            var value = word.StartsWith("--repo=", StringComparison.Ordinal) ? word[7..]
                : word is "-R" or "--repo" ? args.ElementAtOrDefault(i + 1) ?? "" : null;
            if (value is not null) return value.Equals(Repo, StringComparison.OrdinalIgnoreCase) || value.EndsWith("/" + Repo, StringComparison.OrdinalIgnoreCase);
        }
        return inFolder;
    }

    private bool ArgumentNamesItem(string word) => IsSingleWord(word) && IsAddress(word);
    private static bool IsSingleWord(string word) => !word.Any(char.IsWhiteSpace);

    private bool IsAddress(string word) => Holds(word, Url.Text) || (!Discussion && Holds(word, $"{Repo}#{Digits}"));

    private static bool Holds(string word, string part)
    {
        var from = 0;
        while (word.IndexOf(part, from, StringComparison.Ordinal) is >= 0 and var hit)
        {
            from = hit + part.Length;
            if (from == word.Length || !char.IsAsciiDigit(word[from])) return true;
        }
        return false;
    }
}
