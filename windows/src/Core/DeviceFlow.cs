using System.Text;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>Sign in with GitHub. The ids are public: the device flow needs no secret.</summary>
internal static class GitHubOAuth
{
    internal const string ClientID = "Ov23lixF3eKwgYprABzQ";
    internal const string Scopes = "repo read:org";
    internal static bool IsAvailable => ClientID.Length > 0;
    internal const string ReadOnlyClientID = "Iv23lilJq9XpP9LjC2gv";
    internal static readonly Url InstallURL = new("https://github.com/apps/pullping-read-only/installations/new");
}

/// <param name="ExpiresIn">Seconds, as `Interval`.</param>
internal sealed record DeviceCode(string Code, string UserCode, Url VerificationURI, int ExpiresIn, int Interval)
{
    internal static DeviceCode FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("device_code", Json.Text), o.Need("user_code", Json.Text), o.Need("verification_uri", Json.Url), o.Need("expires_in", Json.Int), o.Need("interval", Json.Int));
    }
}

/// <summary>Two are equal when kind and detail are. `Message` is for people (Swift's `message`).</summary>
internal sealed class DeviceFlowError(DeviceFlowError.Kinds kind, string detail = "") : Exception(MessageOf(kind, detail)), IEquatable<DeviceFlowError>
{
    internal enum Kinds { Expired, Denied, Disabled, BadClient, BadRefreshToken, Failed }
    internal Kinds Kind { get; } = kind;
    /// <summary>GitHub's words, with `Failed`.</summary>
    internal string Detail { get; } = detail;

    private static string MessageOf(Kinds kind, string detail) => kind switch
    {
        Kinds.Expired => "The code expired. Start again.",
        Kinds.Denied => "Access was denied on GitHub.",
        Kinds.Disabled => "Device flow is not enabled for this OAuth app.",
        Kinds.BadClient => "The OAuth app client ID is not valid.",
        Kinds.BadRefreshToken => "The GitHub sign-in expired. Sign in again.",
        _ => detail,
    };

    public bool Equals(DeviceFlowError? other) => other is not null && Kind == other.Kind && Detail == other.Detail;
    public override bool Equals(object? obj) => Equals(obj as DeviceFlowError);
    public override int GetHashCode() => HashCode.Combine(Kind, Detail);
}

/// <summary>Never in a log or an error: `ToString` hides both.</summary>
/// <param name="Refresh">"" when there is none.</param>
internal sealed record OAuthTokens(string Access, string Refresh)
{
    public override string ToString() => "OAuthTokens";
}

/// <summary>GitHub device flow: `Start` gets the user code, `Poll` waits for approval and returns the tokens.</summary>
internal static class DeviceFlow
{
    /// <summary>The code's page is one of GitHub's own: the app opens it in the browser.</summary>
    internal static async Task<DeviceCode> Start(IHttp http, string clientID = GitHubOAuth.ClientID)
    {
        var data = await Post("/login/device/code", [("client_id", clientID), ("scope", GitHubOAuth.Scopes)], http);  // a GitHub App has permissions and ignores the scope
        if (Json.TryRead(data, DeviceCode.FromJson) is not { } code) throw Error(Json.TryRead(data, TokenResponse.FromJson));
        return code.VerificationURI.Text.StartsWith(GitHubServer.Web("/"), StringComparison.Ordinal) ? code : throw Error(null);
    }

    /// <summary>Sleeps `Interval` seconds before each request; `slow_down` adds 5 s.</summary>
    /// <param name="sleep">Seconds; null = really waits. To stop, let it throw: `s => Task.Delay(TimeSpan.FromSeconds(s), stop)`.</param>
    internal static async Task<OAuthTokens> Poll(DeviceCode code, IHttp http, string clientID = GitHubOAuth.ClientID, Func<int, Task>? sleep = null)
    {
        sleep ??= seconds => Task.Delay(TimeSpan.FromSeconds(seconds));
        var interval = code.Interval;
        while (true)
        {
            await sleep(interval);
            var data = await Post("/login/oauth/access_token",
                [("client_id", clientID), ("device_code", code.Code), ("grant_type", "urn:ietf:params:oauth:grant-type:device_code")], http);
            var response = Json.TryRead(data, TokenResponse.FromJson);
            if (response?.Tokens is { } tokens) return tokens;
            switch (response?.Error)
            {
                case "authorization_pending": continue;
                case "slow_down": interval = response.Interval ?? interval + 5; continue;
                default: throw Error(response);
            }
        }
    }

    /// <summary>
    /// Trades a refresh token for new tokens. Both old ones stop working, so save the new pair at once.
    /// No client secret: GitHub does not need one for tokens from the device flow.
    /// </summary>
    internal static async Task<OAuthTokens> Refresh(string refreshToken, string clientID, IHttp http)
    {
        var data = await Post("/login/oauth/access_token", [("client_id", clientID), ("grant_type", "refresh_token"), ("refresh_token", refreshToken)], http);
        var response = Json.TryRead(data, TokenResponse.FromJson);
        if (response?.Tokens is { } tokens) return tokens;
        // A gateway error or a rate limit says nothing about the token: not a refusal.
        if (response?.Error is null) throw new AccountStatusException(AccountStatus.Failed("GitHub could not renew the sign-in right now."));
        throw Error(response);
    }

    private sealed record TokenResponse(string? Access, string? Refresh, string? Error, string? Description, int? Interval)
    {
        internal static TokenResponse FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("access_token", Json.Text), o.Read("refresh_token", Json.Text), o.Read("error", Json.Text), o.Read("error_description", Json.Text), o.Read("interval", Json.Int));
        }

        internal OAuthTokens? Tokens => string.IsNullOrEmpty(Access) ? null : new(Access, Refresh ?? "");
        public override string ToString() => "TokenResponse";
    }

    private static DeviceFlowError Error(TokenResponse? response) => response?.Error switch
    {
        "expired_token" or "token_expired" => new(DeviceFlowError.Kinds.Expired),
        "access_denied" => new(DeviceFlowError.Kinds.Denied),
        "device_flow_disabled" => new(DeviceFlowError.Kinds.Disabled),
        "incorrect_client_credentials" => new(DeviceFlowError.Kinds.BadClient),
        "bad_refresh_token" => new(DeviceFlowError.Kinds.BadRefreshToken),
        _ => new(DeviceFlowError.Kinds.Failed, response?.Description ?? response?.Error ?? "Unexpected response from GitHub."),
    };

    /// <summary>Errors come back as HTTP 200 with an `error` field, so the status code is not checked.</summary>
    /// <param name="form">In the order of the names, as the Mac sends it.</param>
    private static async Task<byte[]> Post(string path, (string Name, string Value)[] form, IHttp http)
    {
        var body = string.Join("&", form.Select(x => $"{Encoded(x.Name)}={Encoded(x.Value)}"));
        var headers = ValueMap.Of(("Accept", "application/json"), ("Content-Type", "application/x-www-form-urlencoded"));
        return (await http.Send(new HttpCall("POST", GitHubServer.Web(path), headers, Encoding.ASCII.GetBytes(body)))).Body;
    }

    /// <summary>What Swift's `URLQueryItem` leaves as it is; the rest as `%XX`.</summary>
    private static string Encoded(string text) =>
        string.Concat(Encoding.UTF8.GetBytes(text).Select(b => char.IsAsciiLetterOrDigit((char)b) || "-._~!$'()*+,/:?@".Contains((char)b) ? $"{(char)b}" : $"%{b:X2}"));
}
