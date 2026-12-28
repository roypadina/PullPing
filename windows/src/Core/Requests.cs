using System.Globalization;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>
/// A change to tracked state from `pullping pr|repos`, or Open at Login (`pullping settings`), which only the app itself does. The app owns state.json in memory and rewrites it whole, so the CLI
/// never writes it: it queues one file per request in `requests`, which the running app applies on its clock and deletes
/// (at the next launch when it is not running).
/// </summary>
/// <param name="Target">`owner/name#n` for an item, `owner/name` for a repository, `on` or `off` for `OpenAtLogin`.</param>
/// <param name="Snooze">`Actions.Snooze`: one of `SnoozeWords`.</param>
internal sealed record StateRequest(StateRequest.Actions Action, string Target, DateTimeOffset At, string? Snooze = null, string By = "")
{
    internal enum Actions { Mute, Unmute, Snooze, Dismiss, Undismiss, Read, MuteRepo, UnmuteRepo, OpenAtLogin }

    /// <summary>`pullping pr snooze` choices, as the pop-up's Snooze menu.</summary>
    internal static readonly ValueList<string> SnoozeWords = ["15m", "1h", "3h", "tomorrow"];

    /// <summary>`PULLPING_REQUESTS=&lt;dir&gt;` points the app and the CLI elsewhere (tests).</summary>
    internal static string DirectoryOf(IReadOnlyDictionary<string, string>? env = null) => Paths.Data(env ?? Paths.Environment, "PULLPING_REQUESTS", "requests");

    internal static StateRequest FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        // Queued by 0.15.1 or older, where Dismiss was Hide.
        var word = o.Need("action", Json.Text) switch { "hide" => "dismiss", "unhide" => "undismiss", var other => other };
        return new(RawValue.Parse<Actions>(word) ?? throw new DecodeException("unknown action"), o.Need("target", Json.Text), o.Need("at", Json.IsoDate), o.Read("snooze", Json.Text), o.Need("by", Json.Text));
    }
    internal JsonObject ToJson() => Json.Object(("action", Action.Raw()), ("target", Target), ("snooze", Snooze), ("at", At.Iso()), ("by", By));

    /// <summary>The tracked items an item request names (every account's copy); none for a repository request.</summary>
    internal ValueSet<string> Ids(TrackedState state) =>
        AutomationCLI.ParseRef(Target) is { } pr ? state.Prs.Values.Where(x => pr.Matches(x)).Select(x => x.Id).ToValueSet() : [];
    /// <summary>Writes `&lt;microseconds&gt;-&lt;uuid&gt;.json` into `folder`: the name keeps the order (`At` has whole seconds only). Returns the file.</summary>
    internal string Enqueue(string folder)
    {
        var micros = (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond;
        var file = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{micros}-{Guid.NewGuid().Upper()}.json"));
        Files.Write(file, Json.Bytes(ToJson(), JsonStyle.Compact));
        return file;
    }

    /// <summary>Queued requests, in the order they were queued. A file that doesn't decode is deleted; one that is only busy stays.</summary>
    internal static ValueList<(string File, StateRequest Request)> Pending(string folder)
    {
        string[] files;
        try { files = Directory.GetFiles(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }  // no folder: nothing was ever queued
        var all = new List<(string, StateRequest)>();
        foreach (var file in files.Where(x => x.EndsWith(".json", StringComparison.Ordinal)).OrderBy(x => Path.GetFileName(x), StringComparer.Ordinal))
        {
            try { if (Files.Read(file) is { } data) all.Add((file, FromJson(Json.Parse(data)))); }
            catch (DecodeException)
            {
                EventLog.Error("requests", $"unreadable request {Path.GetFileName(file)} deleted");
                Files.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { EventLog.Error("requests", $"request {Path.GetFileName(file)} is busy", e); }
        }
        return all.ToValueList();
    }
}
