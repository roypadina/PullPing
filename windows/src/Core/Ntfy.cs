using System.Globalization;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>`ToString` hides the token and the topics: they are secrets.</summary>
internal sealed record NtfyConfig(string Server, string Topic, string Token, string FallbackURL)
{
    public override string ToString() => "NtfyConfig";
}

internal static class Ntfy
{
    internal sealed record Message(string Title, string Body, int Priority, ValueList<string> Tags, Url? Click, string Flow);

    internal sealed record Publish(string Topic, string Title, string Message, int Priority, ValueList<string> Tags, string? Click)
    {
        internal JsonObject ToJson() => Json.Object(("topic", Topic), ("title", Title), ("message", Message), ("priority", Priority), ("tags", Json.Array(Tags)), ("click", Click));
    }

    /// <summary>true = the server or the fallback took it.</summary>
    /// <param name="now">null = the time of the call.</param>
    internal static async Task<bool> Send(Message message, NtfyConfig config, IHttp http, DateTimeOffset? now = null)
    {
        if (config.Topic.Length == 0 || Url.Parse(config.Server) is not { } server) return false;
        var eventID = EventIDAt(now ?? DateTimeOffset.UtcNow);
        if (await Post(Payload(message, config.Topic, eventID), server.Text, config.Token, eventID, "primary", http)) return true;
        if (FallbackTarget(config.FallbackURL) is not { } fallback) return false;
        return await Post(Payload(message, fallback.Topic, eventID), fallback.Root, "", eventID, "fallback", http);
    }

    internal static Publish Payload(Message m, string topic, string eventID) =>
        new(topic, m.Title, m.Body + Footer(m.Flow, eventID), m.Priority, m.Tags.Insert(0, "pullping"), m.Click?.Text);

    /// <summary>Its last line names this app's log file instead of the Mac's log.</summary>
    internal static string Footer(string flow, string eventID) => $"\n\nsender: pullping@{ShortHost}\nflow: {flow}\nevent: {eventID}\nlog: pullping.log";

    private static readonly Lazy<string> Host = new(() => Environment.MachineName.Split('.', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "pc");
    internal static string ShortHost => Host.Value;

    /// <summary>`YYYYMMDD-HHMMSS-&lt;4 hex&gt;`, local time. (Swift's `eventID`.)</summary>
    internal static string EventIDAt(DateTimeOffset now) => string.Create(CultureInfo.InvariantCulture,
        $"{now.ToLocalTime():yyyyMMdd-HHmmss}-{Random.Shared.Next(0x10000):x4}");

    internal static (string Root, string Topic)? FallbackTarget(string address)
    {
        // Foundation's fallback root omits IPv6 brackets, so it cannot form a URL for those hosts.
        if (Url.Parse(address) is not { } url || !Uri.TryCreate(url.Text, UriKind.Absolute, out var uri) || uri.Host.Length == 0
            || uri.HostNameType == UriHostNameType.IPv6) return null;
        var original = uri.OriginalString;
        var authority = original.IndexOf("://", StringComparison.Ordinal);
        if (authority < 0) return null;
        var rest = original[(authority + 3)..];
        var end = rest.IndexOfAny(['?', '#']);
        if (end >= 0) rest = rest[..end];
        var slash = rest.IndexOf('/');
        if (slash < 0) return null;

        var host = rest[..slash];
        host = host[(host.LastIndexOf('@') + 1)..];
        // Foundation rebuilds an explicit port from its number, including the default port.
        if (host.LastIndexOf(':') is >= 0 and var colon)
            host = host[..colon] + (colon == host.Length - 1 ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture));
        var path = rest[slash..].TrimEnd('/');
        var topic = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
        return topic is "" or "/" ? null : (original[..(authority + 3)] + host, topic);
    }

    private static async Task<bool> Post(Publish payload, string url, string token, string eventID, string logTopic, IHttp http)
    {
        var request = new HttpCall("POST", url, [], Json.Bytes(payload.ToJson(), JsonStyle.Compact), TimeLimit: 15).With("Content-Type", "application/json");
        if (token.Length != 0) request = request.With("Authorization", $"Bearer {token}");

        HttpReply? reply = null;
        try { reply = await http.Send(request); }
        catch (Exception) { }
        var id = Json.TryRead(reply?.Body, x => Json.Object(x).Read("id", Json.Text) ?? "-") ?? "-";
        if (id.Contains(payload.Topic, StringComparison.Ordinal) || (token.Length != 0 && id.Contains(token, StringComparison.Ordinal))) id = "-";
        EventLog.Info("ntfy", $"ntfy event={eventID} topic={logTopic} http={reply?.Status.ToString(CultureInfo.InvariantCulture) ?? "timeout"} id={id}");
        return reply?.IsOk == true;
    }
}
