using System.Text.Json.Nodes;
using static PullPing.FakeGitHub.Shape;

namespace PullPing.FakeGitHub;

internal sealed partial class GitHub
{
    private sealed record Device(string Code, string UserCode, string Client, DateTimeOffset Expires)
    {
        internal string? Login { get; set; }
        internal bool Denied { get; set; }
        internal bool Used { get; set; }
    }

    private readonly List<Device> devices = [];

    private Reply StartDevice(Request request)
    {
        var client = Request.Form(request.Body).GetValueOrDefault("client_id");
        if (string.IsNullOrEmpty(client)) return OAuthError("incorrect_client_credentials");

        const int expiresIn = 900;
        var code = NextId("device");
        var userCode = $"TEST-{sequence:0000}";
        Remember(code);
        var device = new Device(code, userCode, client, Now.AddSeconds(expiresIn));
        devices.Add(device);
        return Reply.Json(new JsonObject
        {
            ["device_code"] = device.Code, ["user_code"] = device.UserCode,
            ["verification_uri"] = Address + "/login/device", ["expires_in"] = expiresIn, ["interval"] = 1
        });
    }

    private void ApproveDevice(JsonObject body)
    {
        var code = body.Str("userCode");
        var device = devices.LastOrDefault(device => !device.Used && device.Expires > Now &&
            (code is null || Same(device.UserCode, code)));
        if (device is null) throw new BadRequest("No matching active device code.");
        if (body.Bool("deny") == true)
        {
            device.Denied = true;
            return;
        }

        var account = FindAccount(body);
        if (account.ClientId is { } client && client != device.Client)
            throw new BadRequest("Device code belongs to a different OAuth client.");
        if (string.IsNullOrEmpty(account.Token) || expired.Contains(account.Token))
            throw new BadRequest("Account has no active token.");
        device.Login = account.Login;
        device.Denied = false;
    }

    private Reply DeviceToken(Request request)
    {
        var form = Request.Form(request.Body);
        var client = form.GetValueOrDefault("client_id");
        if (string.IsNullOrEmpty(client)) return OAuthError("incorrect_client_credentials");
        switch (form.GetValueOrDefault("grant_type"))
        {
            case "urn:ietf:params:oauth:grant-type:device_code":
                var device = devices.LastOrDefault(device => device.Code == form.GetValueOrDefault("device_code"));
                if (device is null || device.Used || Now >= device.Expires) return OAuthError("expired_token");
                if (device.Client != client) return OAuthError("incorrect_client_credentials");
                if (device.Denied) return OAuthError("access_denied");
                if (device.Login is not { } login) return OAuthError("authorization_pending");
                var approved = Accounts.FirstOrDefault(account => account.Login == login);
                if (approved?.Token is not { Length: > 0 } token || expired.Contains(token)) return OAuthError("expired_token");
                device.Used = true;
                return OAuthTokens(approved);
            case "refresh_token":
                var refresh = form.GetValueOrDefault("refresh_token");
                if (string.IsNullOrEmpty(refresh)) return OAuthError("bad_refresh_token");
                var renewing = Accounts.FirstOrDefault(account => account.Refresh == refresh);
                if (renewing is null) return OAuthError("bad_refresh_token");
                if (renewing.ClientId is not null && renewing.ClientId != client)
                    return OAuthError("incorrect_client_credentials");

                if (renewing.Token is { } old) expired.Add(old);
                renewing.Settings["token"] = (renewing.Kind == "app" ? "ghu_" : "gho_") + NextId("access");
                renewing.Settings["refreshToken"] = NextId("refresh");
                Remember(renewing.Token);
                Remember(renewing.Refresh);
                return OAuthTokens(renewing);
            default:
                return OAuthError("unsupported_grant_type");
        }
    }

    private static Reply OAuthError(string code) => Reply.Json(new JsonObject { ["error"] = code });

    private static Reply OAuthTokens(Account account)
    {
        var reply = new JsonObject { ["access_token"] = account.Token, ["token_type"] = "bearer" };
        if (account.Kind == "classic") reply["scope"] = string.Join(",", account.Scopes);
        if (account.Refresh is { Length: > 0 } refresh)
        {
            reply["refresh_token"] = refresh;
            reply["expires_in"] = 28800;
            reply["refresh_token_expires_in"] = 15897600;
        }
        return Reply.Json(reply);
    }
}
