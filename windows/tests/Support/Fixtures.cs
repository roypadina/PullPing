using System.Text;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>`Tests/PullPingCoreTests/Fixtures/&lt;name&gt;.json`, the Mac tests' own files.</summary>
internal static class Fixture
{
    internal static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".json"));
    internal static string Text(string name) => Encoding.UTF8.GetString(Read(name));
    internal static JsonObject Json(string name) => PullPing.Json.Object(PullPing.Json.Parse(Read(name)));
}

/// <summary>`vectors/&lt;name&gt;.json`: what the Swift code answers. `Machine`: the text names the Mac, so this app has its own words.</summary>
internal static class Vector
{
    internal sealed record Case(string Name, JsonNode? Input, JsonNode? Expected, bool Machine)
    {
        public override string ToString() => Name;
    }

    /// <summary>Throws when the file is not there: a test that checks nothing must not be green.</summary>
    internal static IReadOnlyList<Case> Cases(string name)
    {
        var file = Json.Object(Json.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "vectors", name + ".json"))));
        var cases = file.Need("cases", Json.Array).Select(Json.Object)
            .Select(x => new Case(x.Need("name", Json.Text), x["input"], x["expected"], x.Read("machine", Json.Flag) ?? false)).ToList();
        return cases.Count > 0 ? cases : throw new InvalidOperationException($"vectors/{name}.json has no cases");
    }

    /// <summary>
    /// A rule file this app wrote, with the Mac's word where nothing was stored: a target without a launcher is the default terminal here and
    /// Terminal there. The inputs of the vectors never name the default terminal themselves.
    /// </summary>
    internal static string MacDefaults(string rules) => rules.Replace($"\"{Launcher.Default.Raw()}\"", "\"terminal\"", StringComparison.Ordinal)
        .Replace($"\"{Launcher.Default.Title}\"", "\"Terminal\"", StringComparison.Ordinal);

    /// <summary>Runs `check` on every case and says all that failed, not only the first.</summary>
    internal static void Each(string name, Action<Case> check, Func<Case, bool>? only = null)
    {
        var wrong = new List<string>();
        foreach (var one in Cases(name).Where(only ?? (_ => true)))
        {
            try { check(one); }
            catch (Exception e) { wrong.Add($"{one.Name}: {e.GetType().Name}: {e.Message}"); }
        }
        if (wrong.Count > 0) throw new InvalidOperationException($"{wrong.Count} cases of {name}:\n{string.Join("\n", wrong)}");
    }
}
