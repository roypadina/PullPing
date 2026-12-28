using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using PullPing.FakeGitHub;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

var options = new Dictionary<string, string>(StringComparer.Ordinal);
var withStdin = false;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--with-stdin" && !withStdin)
    {
        withStdin = true;
        continue;
    }

    if (args[i] is not ("--port" or "--world" or "--log") || i + 1 == args.Length ||
        args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[i], args[i + 1]))
        return Usage();

    i++;
}

if (!options.TryGetValue("--world", out var worldFile) ||
    !int.TryParse(options.GetValueOrDefault("--port"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
    port is < 0 or > 65535)
    return Usage();

try
{
    var world = JsonNode.Parse(await File.ReadAllTextAsync(worldFile)) as JsonObject
        ?? throw new InvalidDataException();
    using var log = options.TryGetValue("--log", out var logFile)
        ? new StreamWriter(logFile, append: true) { AutoFlush = true }
        : null;
    using var stop = new CancellationTokenSource();
    using var listener = new TcpListener(IPAddress.Loopback, port);
    var github = new GitHub(world, log ?? Console.Error);

    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stop.Cancel();
    };

    listener.Start();
    github.Address = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    Console.WriteLine($"listening {github.Address}");
    Console.Out.Flush();

    if (withStdin)
    {
        _ = Task.Run(() =>
        {
            try
            {
                using var input = Console.OpenStandardInput();
                input.CopyTo(Stream.Null);
            }
            catch (IOException) { }
            stop.Cancel();
        });
    }

    while (!stop.IsCancellationRequested)
    {
        var client = await listener.AcceptTcpClientAsync(stop.Token);
        _ = Http.Serve(client, github, stop.Token);
    }
}
catch (OperationCanceledException) { }
catch (JsonException)
{
    Console.Error.WriteLine("Could not read world JSON.");
    return 1;
}
catch (SocketException error)
{
    Console.Error.WriteLine($"Could not listen on loopback ({error.SocketErrorCode}).");
    return 1;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
{
    Console.Error.WriteLine("Could not read the world or open the log.");
    return 1;
}

return 0;

static int Usage()
{
    Console.Error.WriteLine("Usage: fake-github --port <n|0> --world <file.json> [--log <file>] [--with-stdin]");
    return 2;
}
