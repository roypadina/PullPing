using System.Text;

namespace PullPing;

/// <summary>A new folder for one test, with a space and a Hebrew letter in its name; gone at the end. `test["a", "b.json"]` is a path in it.</summary>
internal sealed class TestFolder : IDisposable
{
    internal string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(AppHome.Resolved(System.IO.Path.GetTempPath()), $"pull ping א {Guid.NewGuid():N}")).FullName;

    internal string this[params string[] parts] => System.IO.Path.Combine([Path, .. parts]);

    /// <summary>Its folder is made too. Returns the path.</summary>
    internal string Write(string text, params string[] parts) => Write(Encoding.UTF8.GetBytes(text), parts);
    internal string Write(byte[] data, params string[] parts)
    {
        var file = this[parts];
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, data);
        return file;
    }

    internal string Folder(params string[] parts) => Directory.CreateDirectory(this[parts]).FullName;
    internal string Text(params string[] parts) => File.ReadAllText(this[parts]);
    internal bool Has(params string[] parts) => File.Exists(this[parts]);

    /// <summary>An environment whose home is this folder and that names nothing of the real one.</summary>
    internal Dictionary<string, string> Env(params (string Name, string Value)[] more)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["HOME"] = Path, ["USERPROFILE"] = Path, ["PULLPING_HOME"] = this["data"] };
        foreach (var (name, value) in more) env[name] = value;
        return env;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }  // a program that still ends holds it; it is a temporary folder
    }
}
