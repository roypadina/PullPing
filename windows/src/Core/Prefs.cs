using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>
/// The app's preferences, for the app and `pullping settings|accounts`: one JSON object in `settings.json` in the data folder, with the keys
/// the Mac keeps in UserDefaults (`DefaultsKey`). On the Mac the values of `settings` and `accounts` are JSON inside data; here they stand in
/// the file as they are, with the same dates (seconds since 2001). Any other key keeps what it holds.
/// Every change is read, changed and written under `settings.lock`. `Prefs.Memory` is the one for tests.
/// </summary>
internal sealed class Prefs
{
    internal static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);
    private readonly string? path;
    private readonly string? lockPath;
    private readonly Lock gate = new();
    private JsonObject memory;
    /// <summary>The object of the change that is under way on this thread (`Locked`); null outside.</summary>
    private JsonObject? open;
    private bool dirty;

    /// <summary>Something was written, or queued for the app: the command tells the running app.</summary>
    internal bool Changed { get; set; }

    private Prefs(string? path, string? lockPath, JsonObject memory) => (this.path, this.lockPath, this.memory) = (path, lockPath, memory);

    /// <summary>`settings.json` beside `automations.json` (and so elsewhere with `PULLPING_AUTOMATIONS`), with `settings.lock`.</summary>
    internal static string DefaultPath => Path.Combine(Path.GetDirectoryName(AutomationStore.DefaultPath)!, "settings.json");

    internal static Prefs File(string? path = null)
    {
        var file = path ?? DefaultPath;
        return new(file, Path.Combine(Path.GetDirectoryName(file)!, "settings.lock"), []);
    }

    /// <summary>A dictionary (tests); `values` is the starting content.</summary>
    internal static Prefs Memory(params ReadOnlySpan<(string Key, JsonNode? Value)> values) => new(null, null, Json.Object(values));

    /// <summary>
    /// One read-change-write: what another process wrote is read inside, and what `body` writes is out before the lock goes.
    /// Take `automations.lock` inside it, never the other way round. Not reentrant: calls of this object's own `Set` belong inside.
    /// Throws when the lock or the save fails; then nothing changed.
    /// </summary>
    internal T Locked<T>(Func<T> body)
    {
        lock (gate)
        {
            if (open is not null) throw new InvalidOperationException("Prefs.Locked inside Prefs.Locked");
            using var held = lockPath is null ? null : Files.Lock(lockPath, LockWait);
            var stored = Load();
            (open, dirty) = ((JsonObject?)Json.Copy(stored) ?? [], false);
            try
            {
                var result = body();
                if (dirty)
                {
                    if (path is null) memory = open;
                    else
                    {
                        if (stored is null) EventLog.Error("settings", $"settings file unreadable, moved to {Files.SetAside(path, "settings")}");
                        Files.Write(path, Json.Bytes(open, JsonStyle.Pretties));
                    }
                    Changed = true;
                }
                return result;
            }
            finally { open = null; }
        }
    }

    internal void Locked(Action body) => Locked(() => { body(); return true; });

    /// <summary>
    /// The stored value, a copy; null when it was never set. A file that is no JSON object counts as empty for reading; the next write moves
    /// it aside first (`Files.SetAside`).
    /// </summary>
    internal JsonNode? Get(string key) { lock (gate) return Json.Copy((open ?? Load())?[key]); }

    /// <summary>A switch; null when it was never set.</summary>
    internal bool? Flag(string key) => Json.AsFlag(Get(key));
    internal string? Text(string key) => Json.AsText(Get(key));

    /// <summary>Alone it is a read-change-write of its own; inside `Locked` it is part of that one. null removes the key.</summary>
    internal void Set(string key, JsonNode? value)
    {
        lock (gate)
        {
            if (open is null) { Locked(() => Set(key, value)); return; }
            if (value is null) open.Remove(key); else open[key] = Json.Copy(value);
            dirty = true;
        }
    }

    internal AppSettings Settings
    {
        get { try { return Get(DefaultsKey.Settings) is { } stored ? AppSettings.FromJson(stored) : new(); } catch (DecodeException) { return new(); } }
    }

    internal ValueList<Account> Accounts
    {
        get { try { return Get(DefaultsKey.Accounts) is { } stored ? Json.List(stored, Account.FromJson) : []; } catch (DecodeException) { return []; } }
    }

    /// <summary>The app's saves: only what the app itself changed, on what is stored now.</summary>
    internal void Save(AppSettings @new, AppSettings was) =>
        Locked(() => Set(DefaultsKey.Settings, AppSettings.Merged(Get(DefaultsKey.Settings), was, @new).ToJson()));
    internal void Save(IReadOnlyList<Account> @new, IReadOnlyList<Account> was) =>
        Locked(() => Set(DefaultsKey.Accounts, Json.Array(Account.Merged(Get(DefaultsKey.Accounts), was, @new).Select(x => x.ToJson()))));

    /// <summary>null: there is a file, but it is no JSON object. Throws when it cannot be read: that is not the same as empty.</summary>
    private JsonObject? Load() => path is null ? memory : Files.Read(path) is not { } data ? [] : Json.TryParse(data) as JsonObject;
}

/// <summary>Three-way merge of JSON (Swift's `mergedJSON` and `sameJSON`).</summary>
internal static class JsonMerge
{
    /// <summary>
    /// `stored` with the change from `old` to `new` applied: an object entry by entry and a list value by value, so two sides that
    /// changed different entries both keep theirs; the same entry, or a plain value, changed on both sides takes `new`.
    /// The result is a tree of its own.
    /// </summary>
    internal static JsonNode? Merged(JsonNode? stored, JsonNode? old, JsonNode? @new)
    {
        if (Same(old, @new)) return Json.Copy(stored);
        if (stored is JsonObject s && old is JsonObject o && @new is JsonObject n)
        {
            var result = (JsonObject)Json.Copy(s)!;
            foreach (var key in o.Select(x => x.Key).Union(n.Select(x => x.Key)))
            {
                if (Merged(s[key], o[key], n[key]) is { } value) result[key] = value;
                else result.Remove(key);
            }
            return result;
        }
        if (stored is JsonArray sa && old is JsonArray oa && @new is JsonArray na)
        {
            static bool Has(JsonArray list, JsonNode? value) => list.Any(x => Same(x, value));
            return Json.Array(sa.Where(x => Has(na, x) || !Has(oa, x)).Concat(na.Where(x => !Has(oa, x) && !Has(sa, x))).Select(Json.Copy));
        }
        return Json.Copy(@new);
    }

    /// <summary>JSON values equal, lists compared in any order (sets are written in no fixed order), null the same as absent; `1` equals `true`.</summary>
    internal static bool Same(JsonNode? a, JsonNode? b) => (a, b) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        (JsonObject x, JsonObject y) => x.Select(e => e.Key).Union(y.Select(e => e.Key)).All(key => Same(x[key], y[key])),
        (JsonArray x, JsonArray y) => SameItems(x, y),
        (JsonValue x, JsonValue y) => Json.AsText(x) is { } text ? Text.Same(text, Json.AsText(y)) : Number(x) is { } n && Number(y) == n,
        _ => false,
    };

    private static bool SameItems(JsonArray a, JsonArray b)
    {
        var rest = b.Where(x => x is not null).ToList();
        foreach (var item in a.Where(x => x is not null))
        {
            var i = rest.FindIndex(x => Same(x, item));
            if (i < 0) return false;
            rest.RemoveAt(i);
        }
        return rest.Count == 0;
    }

    private static double? Number(JsonValue value) => Json.AsFlag(value) is { } flag ? flag ? 1 : 0 : Json.AsDouble(value);
}
