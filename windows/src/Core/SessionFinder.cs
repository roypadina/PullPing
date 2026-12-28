using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace PullPing;

/// <param name="Tier">"pr-link", "worked", "asked", "branch" or "mention"</param>
internal sealed record SessionCandidate(AgentKind Agent, string SessionID, string Transcript, string LaunchDir, string WorkDir, string Title, string Branch, string Tier, DateTimeOffset ModifiedAt, bool MayBeOpen)
{
    internal bool IsWeak => Tier == "mention";
    internal string ShownName => Title.Length == 0 ? $"{Text.Prefix(SessionID, 8)}…" : $"\u201C{PromptTemplate.Clean(Title, 40)}\u201D";
    internal SessionLink? Link(PRRef pr, DateTimeOffset now, string by)
    {
        var home = Paths.Home(Paths.Environment);
        var cwd = LaunchPlanner.FindDirectory(Paths.FromGitBash(LaunchDir), home) ?? LaunchPlanner.FindDirectory(Paths.FromGitBash(WorkDir), home);
        return cwd is null ? null : new(pr, Agent, SessionID, cwd, now, "found", by);
    }

    internal static SessionCandidate FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("agent", Json.Word<AgentKind>), o.Need("sessionID", Json.Text), o.Need("transcript", Json.Text), o.Need("launchDir", Json.Text), o.Need("workDir", Json.Text),
            o.Need("title", Json.Text), o.Need("branch", Json.Text), o.Need("tier", Json.Text), o.Need("modifiedAt", Json.IsoDate), o.Need("mayBeOpen", Json.Flag));
    }
    internal JsonObject ToJson() => Json.Object(("agent", Agent.Raw()), ("sessionID", SessionID), ("transcript", Transcript), ("launchDir", LaunchDir), ("workDir", WorkDir), ("title", Title),
        ("branch", Branch), ("tier", Tier), ("modifiedAt", ModifiedAt.Iso()), ("mayBeOpen", MayBeOpen));
}

internal static class SessionFinder
{
    private const int Parallelism = 4;
    internal const int MaxFiles = 5000;
    internal const long MaxBytes = 1_500_000_000;
    /// <summary>Seconds.</summary>
    internal const double MaxSeconds = 10, OpenWithin = 120;
    internal static readonly ValueSet<string> CommonBranches = ["main", "master", "dev", "develop", "HEAD"];
    internal static readonly ValueList<string> Tiers = ["pr-link", "worked", "asked", "branch", "mention"];

    internal sealed record Found(ValueList<SessionCandidate> Candidates, int Scanned, bool Truncated);
    internal static Found Find(Url url, string repo, int number, string? headRef, IReadOnlyDictionary<string, string> env, string? exclude, DateTimeOffset now, DateTimeOffset? created = null,
        int days = 60, int cap = MaxFiles)
    {
        var clock = Stopwatch.StartNew();
        bool Stop() => clock.Elapsed.TotalSeconds > MaxSeconds;
        var link = Encoding.UTF8.GetBytes($"\"prUrl\":\"{url.Text}\"");
        var evidence = new SessionEvidence(url, repo, number, new PRRef(repo, number, url.Text).Discussion == true, created);
        var branch = string.IsNullOrEmpty(headRef) || CommonBranches.Contains(headRef) ? null : Encoding.UTF8.GetBytes($"\"gitBranch\":\"{headRef}\"");
        var repoName = repo.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        var repoTail = Encoding.UTF8.GetBytes("/" + repoName);
        var repoFull = Encoding.UTF8.GetBytes(repo);
        var files = FilesSince(env, now.Plus(-days * 86_400.0))
            .Where(file => exclude is null || (Path.GetFileName(file.Path) != exclude + ".jsonl" && !file.Path.EndsWith("-" + exclude + ".jsonl", StringComparison.Ordinal)))
            .ToArray();
        var best = new Dictionary<string, SessionCandidate>(StringComparer.Ordinal);
        var scanned = 0;
        long bytes = 0;
        var next = 0;
        while (next < files.Length)
        {
            if (scanned >= cap || files[next].Size > MaxBytes - bytes || Stop()) return Result(truncated: true);

            // Look ahead by a few files, then apply the tiers in the same order as the serial search.
            var count = 0;
            var available = MaxBytes - bytes;
            while (count < Parallelism && count < cap - scanned && next + count < files.Length && files[next + count].Size <= available)
            {
                available -= files[next + count].Size;
                count++;
            }

            var workAlreadyFound = best.ContainsKey("worked");
            var branchAlreadyFound = best.ContainsKey("branch");
            var results = new Scanned?[count];
            var skipped = new bool[count];
            Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = Parallelism }, i =>
            {
                if (Stop()) { skipped[i] = true; return; }
                var file = files[next + i];
                try
                {
                    using var stream = Files.Open(file.Path);
                    var size = Math.Min(stream.Length, file.Size);
                    var data = new TranscriptBytes(stream, (int)size, Stop);
                    var linked = file.Agent == AgentKind.Claude && data.IndexOf(link) >= 0;
                    var level = linked || workAlreadyFound ? null : evidence.LevelIn(data, file.Agent);
                    var branched = !linked && !branchAlreadyFound && file.Agent == AgentKind.Claude && branch is not null
                        && data.IndexOf(branch) >= 0 && (data.IndexOf(repoFull) >= 0 || data.IndexOf(repoTail) >= 0 || data.HasRepositoryFolder(repoName));
                    var candidate = linked || level is not null || branched ? Describe(file, data, now) : null;
                    results[i] = new(size, linked, level, branched, candidate, data.Stopped);
                }
                catch (Exception e) when (ClaudeSessions.Unreadable(e)) { }
            });

            for (var i = 0; i < count; i++)
            {
                if (skipped[i]) return Result(truncated: true);
                if (results[i] is not { } result) continue;
                scanned++;
                bytes += result.Size;
                var level = best.ContainsKey("worked") ? null : result.Level;
                var tier = result.Linked ? "pr-link"
                    : level is SessionEvidence.Level.Sent or SessionEvidence.Level.Worked ? "worked"
                    : level == SessionEvidence.Level.Asked ? "asked"
                    : result.Branched && !best.ContainsKey("branch") ? "branch"
                    : level == SessionEvidence.Level.Mention ? "mention" : null;
                if (tier is not null && result.Candidate is { } candidate && candidate.SessionID != exclude
                    && best.TryAdd(tier, candidate with { Tier = tier }) && result.Linked) return Result(truncated: false);
                if (result.TimedOut) return Result(truncated: true);
            }
            next += count;
        }
        return Result(truncated: false);

        Found Result(bool truncated) => new(Tiers.Where(best.ContainsKey).Select(tier => best[tier]).Take(3).ToValueList(), scanned, truncated);
    }

    private sealed record Scanned(long Size, bool Linked, SessionEvidence.Level? Level, bool Branched, SessionCandidate? Candidate, bool TimedOut);

    internal static string? TranscriptOf(AgentKind agent, string sessionID, IReadOnlyDictionary<string, string> env)
    {
        if (!LaunchPlanner.IsValidSessionID(sessionID)) return null;
        return agent == AgentKind.Claude ? ClaudeSessions.TranscriptPath(sessionID, env)
            : CodexFiles(env).FirstOrDefault(path => path.EndsWith("-" + sessionID + ".jsonl", StringComparison.Ordinal));
    }

    internal sealed record TranscriptFile(AgentKind Agent, string Path, long Size, DateTimeOffset Modified, DateTimeOffset Active);

    /// <summary>Swift's `files(env:since:)`. A copy or restore can reset the modification time.</summary>
    internal static ValueList<TranscriptFile> FilesSince(IReadOnlyDictionary<string, string> env, DateTimeOffset since)
    {
        var claude = ClaudeSessions.ProjectDirectories(env).SelectMany(ClaudeSessions.Entries).SelectMany(ClaudeSessions.Entries)
            .Where(IsJsonl).Select(path => (AgentKind.Claude, path));
        var paths = claude.Concat(CodexFiles(env).Select(path => (AgentKind.Codex, path))).ToArray();
        var files = new TranscriptFile?[paths.Length];
        Parallel.For(0, paths.Length, new ParallelOptions { MaxDegreeOfParallelism = Parallelism }, i =>
        {
            var (agent, path) = paths[i];
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return;
                var modified = new DateTimeOffset(info.LastWriteTimeUtc);
                if (modified < since) return;
                var size = info.Length;
                var active = LastTimestamp(path, size) ?? modified;
                if (active >= since) files[i] = new(agent, path, size, modified, active);
            }
            catch (Exception e) when (ClaudeSessions.Unreadable(e)) { }
        });
        return files.OfType<TranscriptFile>().OrderByDescending(file => file.Active).ToValueList();
    }

    internal static DateTimeOffset? LastTimestamp(string path, long size)
    {
        try
        {
            using var stream = Files.Open(path);
            stream.Position = Math.Max(0, size - 4096);
            Span<byte> tail = stackalloc byte[4096];
            var read = stream.ReadAtLeast(tail, tail.Length, false);
            return Dates.ParseIso(JsonString(tail[..read], "\"timestamp\":\"", last: true));
        }
        catch (Exception e) when (ClaudeSessions.Unreadable(e)) { return null; }
    }

    internal static ValueList<string> CodexFiles(IReadOnlyDictionary<string, string> env)
    {
        var home = Paths.Variable(env, "CODEX_HOME") ?? Path.Combine(ClaudeSessions.AgentHome(env), ".codex");
        return Walk(Path.Combine(home, "sessions")).ToValueList();

        static IEnumerable<string> Walk(string folder)
        {
            foreach (var path in ClaudeSessions.Entries(folder))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (Exception e) when (ClaudeSessions.Unreadable(e)) { continue; }
                if (IsJsonl(path)) yield return path;
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) continue;
                foreach (var child in Walk(path)) yield return child;
            }
        }
    }

    private static bool IsJsonl(string path) => path.EndsWith(".jsonl", StringComparison.Ordinal);

    internal static SessionCandidate? Describe(TranscriptFile file, ReadOnlyMemory<byte> data, DateTimeOffset now) =>
        Describe(file, new TranscriptBytes(data), now);

    private static SessionCandidate? Describe(TranscriptFile file, TranscriptBytes data, DateTimeOffset now)
    {
        string id, launch;
        if (file.Agent == AgentKind.Claude)
        {
            id = Path.GetFileNameWithoutExtension(file.Path);
            launch = data.JsonString("\"cwd\":\"", last: false) ?? "";
        }
        else
        {
            var end = data.IndexOf("\n"u8);
            var payload = data.ReadObject(0, end < 0 ? data.Length : end).At("payload") as JsonObject;
            if (payload is null) return null;
            try
            {
                id = payload.Read("id", Json.Text) ?? "";
                launch = payload.Read("cwd", Json.Text) ?? "";
            }
            catch (DecodeException) { return null; }
        }
        if (!LaunchPlanner.IsValidSessionID(id)) return null;
        var title = file.Agent == AgentKind.Claude ? data.JsonString("\"aiTitle\":\"", last: true) ?? "" : "";
        var branch = file.Agent == AgentKind.Claude ? data.JsonString("\"gitBranch\":\"", last: false) ?? "" : "";
        return new(file.Agent, id, file.Path, launch, data.JsonString("\"cwd\":\"", last: true) ?? launch, PromptTemplate.Clean(title, 80),
            branch, "", file.Active, now.Since(file.Modified) < OpenWithin);
    }

    internal static bool Includes(ReadOnlySpan<byte> data, ReadOnlySpan<byte> needle, bool notFollowedByDigit = false) =>
        FirstOffset(data, needle, 0, notFollowedByDigit) >= 0;

    internal static int FirstOffset(ReadOnlySpan<byte> data, ReadOnlySpan<byte> needle, int start, bool notFollowedByDigit = false)
    {
        if (needle.IsEmpty) return -1;
        while (start < data.Length)
        {
            var offset = data[start..].IndexOf(needle);
            if (offset < 0) return -1;
            var hit = start + offset;
            var end = hit + needle.Length;
            if (!notFollowedByDigit || end == data.Length || !IsDigit(data[end])) return hit;
            start = hit + 1;
        }
        return -1;
    }

    internal static bool IsDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';

    internal static string? JsonString(ReadOnlySpan<byte> data, string after, bool last)
    {
        var key = Encoding.UTF8.GetBytes(after);
        if (key.Length == 0) return null;
        var hit = last ? data.LastIndexOf(key) : data.IndexOf(key);
        if (hit < 0) return null;
        var start = hit + key.Length;
        var length = StringEnd(data[start..], out _);
        return length < 0 ? null : DecodeString(data[(start - 1)..(start + length + 1)]);
    }

    private static string? DecodeString(ReadOnlySpan<byte> quoted)
    {
        if (quoted[0] == (byte)'"') return Json.AsText(Json.TryParse(quoted));
        // The helper also accepts a key without the opening quote.
        var value = quoted.ToArray();
        value[0] = (byte)'"';
        return Json.AsText(Json.TryParse(value));
    }

    private static int StringEnd(ReadOnlySpan<byte> value, out bool continuesEscape)
    {
        for (var at = 0; at < value.Length; at++)
        {
            if (value[at] == (byte)'"') { continuesEscape = false; return at; }
            if (value[at] == (byte)'\\') at++;
            if (at == value.Length) { continuesEscape = true; return -1; }
        }
        continuesEscape = false;
        return -1;
    }

    // A small window over the file keeps searches bounded and lets an agent append, truncate or replace its transcript.
    internal sealed class TranscriptBytes
    {
        private const int BlockSize = 64 * 1024;
        private const int MaxRecordBytes = 16 * 1024 * 1024;
        private readonly ReadOnlyMemory<byte> memory;
        private readonly FileStream? stream;
        private byte[] buffer = [];
        private int bufferStart;
        private int bufferLength;
        private readonly Func<bool>? stop;

        internal int Length { get; }
        internal bool Stopped => stop?.Invoke() == true;

        internal TranscriptBytes(ReadOnlyMemory<byte> data, Func<bool>? stop = null) => (memory, Length, this.stop) = (data, data.Length, stop);
        internal TranscriptBytes(FileStream stream, int length, Func<bool> stop) => (this.stream, Length, this.stop) = (stream, length, stop);

        private ReadOnlySpan<byte> Window(int start, int length)
        {
            if (stream is null) return memory.Span.Slice(start, length);
            if (start >= bufferStart && start + length <= bufferStart + bufferLength)
                return buffer.AsSpan(start - bufferStart, length);

            if (length > BlockSize)
            {
                var record = new byte[length];
                stream.Position = start;
                stream.ReadExactly(record);
                return record;
            }
            if (buffer.Length == 0) buffer = new byte[BlockSize];
            bufferStart = start;
            bufferLength = Math.Min(BlockSize, Length - start);
            stream.Position = start;
            stream.ReadExactly(buffer.AsSpan(0, bufferLength));
            return buffer.AsSpan(0, length);
        }

        internal int IndexOf(ReadOnlySpan<byte> needle, int start = 0, int end = -1, bool wholeNumber = false)
        {
            if (end < 0) end = Length;
            if (needle.IsEmpty) return -1;
            var block = Math.Max(BlockSize, needle.Length);
            while (end - start >= needle.Length)
            {
                if (Stopped) return -1;
                var length = stream is null ? end - start : Math.Min(block, end - start);
                if (stream is not null && start >= bufferStart && bufferStart + bufferLength - start >= needle.Length)
                    length = Math.Min(length, bufferStart + bufferLength - start);
                var found = FirstOffset(Window(start, length), needle, 0, wholeNumber);
                if (found >= 0)
                {
                    var hit = start + found;
                    var after = hit + needle.Length;
                    if (!wholeNumber || after >= end || found + needle.Length < length || !IsDigit(Window(after, 1)[0])) return hit;
                    start = hit + 1;
                }
                else start += length - needle.Length + 1;
            }
            return -1;
        }

        private int LastIndexOf(ReadOnlySpan<byte> needle, int end)
        {
            var block = Math.Max(BlockSize, needle.Length);
            while (end >= needle.Length)
            {
                if (Stopped) return -1;
                var start = stream is null ? 0 : Math.Max(0, end - block);
                if (stream is not null && end <= bufferStart + bufferLength && end - bufferStart >= needle.Length)
                    start = Math.Max(start, bufferStart);
                var found = Window(start, end - start).LastIndexOf(needle);
                if (found >= 0) return start + found;
                end = start + needle.Length - 1;
            }
            return -1;
        }

        internal (int Start, int End) Line(int hit)
        {
            var start = LastIndexOf("\n"u8, hit) + 1;
            var end = IndexOf("\n"u8, hit);
            return (start, end < 0 ? Length : end);
        }

        internal byte ByteAt(int index) => Window(index, 1)[0];

        internal JsonObject? ReadObject(int start, int end) =>
            stream is not null && end - start > MaxRecordBytes ? null : Json.TryParse(Window(start, end - start)) as JsonObject;

        internal string? JsonString(string after, bool last)
        {
            var needle = Encoding.UTF8.GetBytes(after);
            var hit = last ? LastIndexOf(needle, Length) : IndexOf(needle);
            return hit < 0 ? null : ReadString(hit + needle.Length);
        }

        internal bool HasRepositoryFolder(string repo)
        {
            var from = 0;
            while (IndexOf("\"cwd\":\""u8, from) is >= 0 and var hit)
            {
                from = hit + "\"cwd\":\""u8.Length;
                if (ReadString(from) is { } cwd && Paths.Parts(cwd).Any(part => part.StartsWith(repo, StringComparison.OrdinalIgnoreCase))) return true;
            }
            return false;
        }

        private string? ReadString(int start)
        {
            var from = start;
            var limit = stream is null ? Length : Math.Min(Length, start + MaxRecordBytes - 1);
            while (from < limit && !Stopped)
            {
                var length = Math.Min(BlockSize, limit - from);
                var end = StringEnd(Window(from, length), out var escaped);
                if (end >= 0)
                {
                    var total = from + end - start + 2;
                    return DecodeString(Window(start - 1, total));
                }
                from += length + (escaped ? 1 : 0);
            }
            return null;
        }
    }
}
