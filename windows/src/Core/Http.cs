using System.Net;
using System.Net.Sockets;

namespace PullPing;

/// <summary>One request, as often as needed (`HttpRequestMessage` can be sent only once).</summary>
/// <param name="Url">The text as it came.</param>
/// <param name="TimeLimit">Seconds. ntfy uses 15.</param>
internal sealed record HttpCall(string Method, string Url, ValueMap<string, string> Headers, byte[]? Body = null, double TimeLimit = 60)
{
    /// <summary>Adds or replaces, whatever the case of the name.</summary>
    internal HttpCall With(string name, string value) =>
        this with { Headers = Headers.Filter((key, _) => !key.Equals(name, StringComparison.OrdinalIgnoreCase)).SetItem(name, value) };
    internal string? Header(string name) => Headers.Where(x => x.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(x => x.Value).FirstOrDefault();
    /// <summary>The headers hold the token: never in a log or an error.</summary>
    public override string ToString() => $"{Method} {Url}";
}

/// <param name="Headers">Several of one name are joined with ", ".</param>
internal sealed record HttpReply(int Status, ValueMap<string, string> Headers, byte[] Body)
{
    /// <summary>Whatever the case of the name; null when it did not come. An empty one is "".</summary>
    internal string? Header(string name) => Headers.Where(x => x.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(x => x.Value).FirstOrDefault();
    internal bool IsOk => Status is >= 200 and < 300;
}

/// <summary>No connection: the four cases Swift counts (no network, host not found, connection lost, timed out). Any other failure is not offline.</summary>
internal sealed class OfflineException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The HTTP seam (Swift's `GraphQLTransport`): <see cref="WebHttp"/> in the app, scripted answers in tests. Also used by `DeviceFlow` and `Ntfy`.</summary>
internal interface IHttp
{
    /// <summary>Any status is an answer. Throws <see cref="OfflineException"/>, or another exception whose message is for people.</summary>
    Task<HttpReply> Send(HttpCall call);
}

internal sealed class WebHttp : IHttp
{
    internal static readonly WebHttp Shared = new();
    /// <summary>GitHub refuses requests without one.</summary>
    internal static readonly string UserAgent = $"PullPing/{typeof(WebHttp).Assembly.GetName().Version?.ToString(3)} (Windows)";

    // No cookies and no cache: an answer is always GitHub's own. Connections are renewed, so a changed address is seen. A small packed answer
    // can unpack to gigabytes: past the limit it is an error.
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseCookies = false, AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 64 << 20 };

    public async Task<HttpReply> Send(HttpCall call)
    {
        using var request = new HttpRequestMessage(new HttpMethod(call.Method), new Uri(call.Url));
        if (call.Body is not null) request.Content = new ByteArrayContent(call.Body);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        foreach (var (name, value) in call.Headers)
            if (!request.Headers.TryAddWithoutValidation(name, value)) request.Content?.Headers.TryAddWithoutValidation(name, value);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(call.TimeLimit));
        try
        {
            using var response = await Client.SendAsync(request, limit.Token);
            var body = await response.Content.ReadAsByteArrayAsync(limit.Token);
            return new((int)response.StatusCode, response.Headers.Concat(response.Content.Headers).ToValueMap(x => x.Key, x => string.Join(", ", x.Value)), body);
        }
        catch (OperationCanceledException e) { throw new OfflineException("The request timed out.", e); }
        catch (Exception e) when (IsOffline(e)) { throw new OfflineException("There is no connection.", e); }
    }

    /// <summary>A refused connection is not offline: the host is there.</summary>
    internal static bool IsOffline(Exception e)
    {
        for (var one = e; one is not null; one = one.InnerException)
        {
            if (one is SocketException socket)
                return socket.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or SocketError.NetworkDown or SocketError.NetworkUnreachable
                    or SocketError.HostUnreachable or SocketError.HostDown or SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.NetworkReset or SocketError.TimedOut;
            if (one is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded } or HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }) return true;
        }
        return false;
    }
}

/// <summary>
/// The only place with GitHub's addresses. `PULLPING_GITHUB` names another server, for tests: taken only when it is this computer (loopback) and
/// `PULLPING_HOME` names a test folder, so that no setting can send a token elsewhere.
/// </summary>
internal static class GitHubServer
{
    internal const string Variable = "PULLPING_GITHUB";
    private const string ApiRoot = "https://api.github.com", WebRoot = "https://github.com";

    /// <summary>Every REST address; `path` starts with `/`.</summary>
    internal static string Api(string path) => (Other ?? ApiRoot) + path;
    internal static string GraphQL => Api("/graphql");
    /// <summary>The sign-in pages (`/login/device/code`, `/login/oauth/access_token`).</summary>
    internal static string Web(string path) => (Other ?? WebRoot) + path;

    /// <summary>A test's own server is in use: the app says so.</summary>
    internal static bool IsOther => Other is not null;

    private static string? Other => From(Environment.GetEnvironmentVariable(Variable), AppHome.IsTest);

    /// <summary>The address without a slash at its end; null for none and for one that is not allowed.</summary>
    internal static string? From(string? named, bool isTest) =>
        isTest && Uri.TryCreate(named, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.IsLoopback && uri.UserInfo.Length == 0
            ? uri.GetLeftPart(UriPartial.Authority) : null;
}
