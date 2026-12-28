using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace PullPing.FakeGitHub;

internal sealed record Request(string Method, string Path, Dictionary<string, string> Query,
    Dictionary<string, string> Headers, string Body)
{
    internal string Token
    {
        get
        {
            var header = Headers.GetValueOrDefault("Authorization") ?? "";
            var space = header.IndexOf(' ');
            return space < 0 ? "" : header[(space + 1)..].Trim();
        }
    }

    internal static Dictionary<string, string> Form(string value)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in value.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = field.Split('=', 2);
            result[WebUtility.UrlDecode(pair[0])] = pair.Length == 2 ? WebUtility.UrlDecode(pair[1]) : "";
        }
        return result;
    }
}

internal sealed record Reply(int Status, string Body, string ContentType, Dictionary<string, string> Headers)
{
    internal static Reply Json(JsonNode node, int status = 200) =>
        new(status, node.ToJsonString(), "application/json", new(StringComparer.OrdinalIgnoreCase));

    internal static Reply Text(string body, int status, string type = "text/plain") =>
        new(status, body, type, new(StringComparer.OrdinalIgnoreCase));

    internal static Reply Error(int status, string message) => Json(new JsonObject { ["message"] = message }, status);
}

internal static class Http
{
    private const int MaxHeaders = 64 * 1024;
    private const int MaxBody = 16 * 1024 * 1024;

    internal static async Task Serve(TcpClient client, GitHub github, CancellationToken stop)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var response = await ReadAndRoute(stream, github, stop);
                if (response is null) return;
                var body = Encoding.UTF8.GetBytes(response.Body);
                var status = (HttpStatusCode)response.Status;
                var headers = new StringBuilder($"HTTP/1.1 {response.Status} {status}\r\n");
                headers.Append($"Content-Type: {response.ContentType}; charset=utf-8\r\n");
                headers.Append($"Content-Length: {body.Length}\r\nConnection: close\r\n");
                foreach (var (key, value) in response.Headers)
                    headers.Append($"{key}: {value}\r\n");
                headers.Append("\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers.ToString()), stop);
                await stream.WriteAsync(body, stop);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
                // A cancelled poll can close its socket before we reply.
            }
        }
    }

    private static async Task<Reply?> ReadAndRoute(NetworkStream stream, GitHub github, CancellationToken stop)
    {
        try
        {
            var request = await Read(stream, stop);
            return request is null ? null : await github.Handle(request, stop);
        }
        catch (Exception error) when (error is FormatException or InvalidDataException)
        {
            return Reply.Error(400, "Invalid HTTP request.");
        }
    }

    private static async Task<Request?> Read(NetworkStream stream, CancellationToken stop)
    {
        var reader = new Reader(stream, stop);
        var line = await reader.Line();
        if (line is null) return null;
        var first = line.Split(' ', 3);
        if (first.Length != 3 || !first[1].StartsWith('/') || first[2] is not ("HTTP/1.1" or "HTTP/1.0"))
            throw new InvalidDataException();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var length = line.Length;
        while ((line = await reader.Line()) is { Length: > 0 })
        {
            length += line.Length + 2;
            var split = line.IndexOf(':');
            if (length > MaxHeaders || split < 1) throw new InvalidDataException();
            var key = line[..split];
            var value = line[(split + 1)..].Trim();
            headers[key] = headers.TryGetValue(key, out var old) ? old + ", " + value : value;
        }
        if (line is null) throw new InvalidDataException();

        var chunked = headers.TryGetValue("Transfer-Encoding", out var encoding);
        var bodyLength = 0;
        if (chunked && (!string.Equals(encoding, "chunked", StringComparison.OrdinalIgnoreCase) ||
            headers.ContainsKey("Content-Length")))
            throw new InvalidDataException();
        if (headers.TryGetValue("Content-Length", out var field) &&
            (!int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out bodyLength) || bodyLength > MaxBody))
            throw new InvalidDataException();
        if (headers.TryGetValue("Expect", out var expect) &&
            string.Equals(expect, "100-continue", StringComparison.OrdinalIgnoreCase))
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), stop);

        using var body = new MemoryStream();
        if (chunked)
        {
            while (true)
            {
                var size = (await reader.Line())?.Split(';', 2)[0];
                if (!int.TryParse(size, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var count) ||
                    count < 0 || count > MaxBody - body.Length)
                    throw new InvalidDataException();
                if (count == 0)
                {
                    var trailers = 0;
                    while ((line = await reader.Line()) is { Length: > 0 })
                    {
                        trailers += line.Length + 2;
                        if (trailers > MaxHeaders) throw new InvalidDataException();
                    }
                    if (line is null) throw new InvalidDataException();
                    break;
                }
                await reader.Copy(count, body);
                if (await reader.Line() != "") throw new InvalidDataException();
            }
        }
        else
        {
            await reader.Copy(bodyLength, body);
        }

        var target = first[1].Split('?', 2);
        return new Request(first[0], Uri.UnescapeDataString(target[0]),
            Request.Form(target.Length == 2 ? target[1] : ""), headers,
            Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length));
    }

    private sealed class Reader(NetworkStream stream, CancellationToken stop)
    {
        private readonly byte[] buffer = new byte[8192];
        private int end;
        private int start;

        internal async Task<string?> Line()
        {
            using var line = new MemoryStream();
            do
            {
                if (start == end && !await Fill())
                    return line.Length == 0 ? null : throw new InvalidDataException();
                var newline = Array.IndexOf(buffer, (byte)'\n', start, end - start);
                var count = (newline < 0 ? end : newline) - start;
                line.Write(buffer, start, count);
                start += count;
                if (line.Length > MaxHeaders) throw new InvalidDataException();
                if (newline >= 0)
                {
                    start++;
                    return Encoding.ASCII.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
                }
            } while (true);
        }

        internal async Task Copy(int count, MemoryStream output)
        {
            while (count > 0)
            {
                if (start == end && !await Fill()) throw new InvalidDataException();
                var read = Math.Min(count, end - start);
                output.Write(buffer, start, read);
                start += read;
                count -= read;
            }
        }

        private async Task<bool> Fill()
        {
            end = await stream.ReadAsync(buffer, stop);
            start = 0;
            return end > 0;
        }
    }
}
