using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>A text that is no JSON, or a value that is not what it has to be (Swift's `DecodingError`).</summary>
internal sealed class DecodeException(string message, Exception? inner = null) : Exception(message, inner);

internal enum KeyOrder
{
    /// <summary>Swift's `JSONEncoder` with sorted keys: by bytes, capitals first. Doubles in their shortest form.</summary>
    Bytes,
    /// <summary>`JSONSerialization` with sorted keys: without case, numbers by their value. Doubles with 17 digits.</summary>
    Names,
}

/// <param name="Pretty">Two spaces, `"key" : value`, an empty list as `[`, empty line, `]`.</param>
/// <param name="Slashes">`/` as `\/`.</param>
internal sealed record JsonStyle(bool Pretty, KeyOrder Order, bool Slashes)
{
    /// <summary>`state.json`, requests, the settings and accounts, request bodies (`StateStore.encoder`, a plain `JSONEncoder`; Swift leaves the order of keys open).</summary>
    internal static readonly JsonStyle Compact = new(false, KeyOrder.Bytes, true);
    /// <summary>`automations.json`, drafts, `--json` of a rule (`AutomationStore.encoder`).</summary>
    internal static readonly JsonStyle Pretties = new(true, KeyOrder.Bytes, true);
    /// <summary>The live folder (`Live.encoder`).</summary>
    internal static readonly JsonStyle Live = new(true, KeyOrder.Bytes, false);
    /// <summary>One line of `activity.jsonl` (`ActivityLog.encoder`).</summary>
    internal static readonly JsonStyle Line = new(false, KeyOrder.Bytes, false);
    /// <summary>Most `--json` output (`AutomationCLI.json`).</summary>
    internal static readonly JsonStyle Output = new(true, KeyOrder.Names, true);
    /// <summary>The settings export and `settings … --json`.</summary>
    internal static readonly JsonStyle Export = new(true, KeyOrder.Names, false);
    /// <summary>One value on one line (`AutomationCLI.text`).</summary>
    internal static readonly JsonStyle Value = new(false, KeyOrder.Names, false);
}

/// <summary>
/// JSON by hand. Reading: `Json.Parse` builds the tree itself, so the first of repeated keys wins, broken text is refused at once and no value
/// throws later; `o.Need("key", Json.Text)` is Swift's `decode`, `o.Read(…)` its `decodeIfPresent` (null when it is not there, throws when it is
/// something else), `o.Try(…)` its `try? decodeIfPresent`. Writing: build a tree with `Json.Object(("key", value), …)`, where null is left
/// out, and print it with `Json.Write(tree, style)`.
/// </summary>
internal static class Json
{
    private static readonly UTF8Encoding Utf8 = new(false);

    // Reading

    /// <summary>Throws <see cref="DecodeException"/>. A comma too many is fine, as in Swift; text after the value is not.</summary>
    internal static JsonNode? Parse(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) data = data[3..];
        try
        {
            var reader = new Utf8JsonReader(data, new JsonReaderOptions { MaxDepth = 512, AllowTrailingCommas = true });
            if (!reader.Read()) throw new DecodeException("no JSON");
            var node = Node(ref reader);
            while (reader.Read()) { }  // throws on anything but white space
            return node;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new DecodeException("not JSON: " + e.Message, e); }
    }

    internal static JsonNode? Parse(string text) => Parse(Encoding.UTF8.GetBytes(text));

    /// <summary>Null instead of an error: Swift's `try? JSONSerialization.jsonObject`.</summary>
    internal static JsonNode? TryParse(ReadOnlySpan<byte> data)
    {
        try { return Parse(data); } catch (DecodeException) { return null; }
    }

    /// <summary>Swift's `try? decoder.decode(T.self, from: data)`; null for no data.</summary>
    internal static T? TryRead<T>(byte[]? data, Func<JsonNode?, T> read) where T : class
    {
        if (data is null) return null;
        try { return read(Parse(data)); } catch (DecodeException) { return null; }
    }

    private static JsonNode? Node(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                var o = new JsonObject();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var key = reader.GetString()!;
                    reader.Read();
                    var value = Node(ref reader);
                    if (!o.ContainsKey(key)) o.Add(key, value);
                }
                return o;
            case JsonTokenType.StartArray:
                var a = new JsonArray();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) a.Add(Node(ref reader));
                return a;
            case JsonTokenType.String: return JsonValue.Create(reader.GetString());
            case JsonTokenType.True: return JsonValue.Create(true);
            case JsonTokenType.False: return JsonValue.Create(false);
            case JsonTokenType.Null: return null;
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var whole)) return JsonValue.Create(whole);
                var number = reader.GetDouble();
                if (!double.IsFinite(number)) throw new DecodeException("a number is too large");
                // `1.0` is an Int to Swift.
                return number == Math.Truncate(number) && Math.Abs(number) < 9.2e18 ? JsonValue.Create((long)number) : JsonValue.Create(number);
            default: throw new DecodeException("not JSON");
        }
    }

    private static DecodeException Wrong(string what) => new($"expected {what}");

    internal static JsonObject Object(JsonNode? node) => node as JsonObject ?? throw Wrong("an object");
    internal static JsonArray Array(JsonNode? node) => node as JsonArray ?? throw Wrong("a list");
    internal static string Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : throw Wrong("a text");
    internal static bool Flag(JsonNode? node) => node is JsonValue v && v.TryGetValue(out bool b) ? b : throw Wrong("true or false");
    internal static double Double(JsonNode? node) => AsNumber(node) ?? throw Wrong("a number");
    /// <summary>`1.0` counts, `1.5` and `true` do not.</summary>
    internal static long Long(JsonNode? node) => AsLong(node) ?? throw Wrong("a whole number");
    internal static int Int(JsonNode? node) => AsLong(node) is >= int.MinValue and <= int.MaxValue and var n ? (int)n : throw Wrong("a whole number");
    internal static Guid Guid(JsonNode? node) => System.Guid.TryParseExact(Text(node), "D", out var id) ? id : throw Wrong("an id");
    internal static Url Url(JsonNode? node) => PullPing.Url.Parse(Text(node)) ?? throw Wrong("an address");
    internal static T Word<T>(JsonNode? node) where T : struct, Enum => RawValue.Parse<T>(Text(node)) ?? throw Wrong($"a known word for {typeof(T).Name}");

    /// <summary>State, rules, activity, requests, drafts, GitHub.</summary>
    internal static DateTimeOffset IsoDate(JsonNode? node) => Dates.ParseIso(Text(node)) ?? throw Wrong("a date");
    /// <summary>Seconds since 2001: the settings.</summary>
    internal static DateTimeOffset Date2001(JsonNode? node) => Dates.From2001(Double(node));
    /// <summary>Seconds since 1970 with a fraction: the live folder.</summary>
    internal static DateTimeOffset Date1970(JsonNode? node) => Dates.FromUnix(Double(node));
    /// <summary>Milliseconds since 1970: Claude's own files.</summary>
    internal static DateTimeOffset Millis1970(JsonNode? node) => Dates.FromUnix(Double(node) / 1000);

    internal static ValueList<T> List<T>(JsonNode? node, Func<JsonNode?, T> read) => Array(node).Select(read).ToValueList();
    internal static ValueSet<T> Set<T>(JsonNode? node, Func<JsonNode?, T> read) => Array(node).Select(read).ToValueSet();
    internal static ValueList<string> Texts(JsonNode? node) => List(node, Text);
    internal static ValueSet<string> TextSet(JsonNode? node) => Set(node, Text);
    internal static ValueSet<T> Words<T>(JsonNode? node) where T : struct, Enum => Set(node, Word<T>);
    internal static ValueMap<string, T> Map<T>(JsonNode? node, Func<JsonNode?, T> read) => Object(node).ToValueMap(x => x.Key, x => read(x.Value));
    /// <summary>Keys are words of an enum; an unknown one is an error.</summary>
    internal static ValueMap<K, T> WordMap<K, T>(JsonNode? node, Func<JsonNode?, T> read) where K : struct, Enum =>
        Object(node).ToValueMap(x => RawValue.Parse<K>(x.Key) ?? throw Wrong("a known key"), x => read(x.Value));
    /// <summary>`["&lt;id&gt;", value, …]`: how Swift writes a dictionary with ids as keys.</summary>
    internal static ValueMap<Guid, T> GuidMap<T>(JsonNode? node, Func<JsonNode?, T> read)
    {
        var items = Array(node);
        if (items.Count % 2 != 0) throw Wrong("pairs");
        return Enumerable.Range(0, items.Count / 2).ToValueMap(i => Guid(items[2 * i]), i => read(items[2 * i + 1]));
    }

    private static double? AsNumber(JsonNode? node) => node is not JsonValue v ? null
        : v.TryGetValue(out double d) ? d : v.TryGetValue(out long l) ? l : v.TryGetValue(out int i) ? i : null;
    private static long? AsLong(JsonNode? node) => node is not JsonValue v ? null
        : v.TryGetValue(out long l) ? l : v.TryGetValue(out int i) ? i
        : v.TryGetValue(out double d) && d == Math.Truncate(d) && Math.Abs(d) < 9.2e18 ? (long)d : null;

    // The same without an error: `value as? String` and its kind, for trees whose form is not known.
    internal static string? AsText(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
    internal static bool? AsFlag(JsonNode? node) => node is JsonValue v && v.TryGetValue(out bool b) ? b : null;
    internal static double? AsDouble(JsonNode? node) => AsNumber(node);
    internal static int? AsInt(JsonNode? node) => AsLong(node) is >= int.MinValue and <= int.MaxValue and var n ? (int)n : null;
    /// <summary>The value at a key of an object; null when it is no object or has none.</summary>
    internal static JsonNode? At(this JsonNode? node, string key) => node is JsonObject o && o.TryGetPropertyValue(key, out var value) ? value : null;

    /// <summary>Swift's `decode`: missing, null or something else is an error.</summary>
    internal static T Need<T>(this JsonObject o, string key, Func<JsonNode?, T> read)
    {
        if (!o.TryGetPropertyValue(key, out var value) || value is null) throw new DecodeException($"{key} is missing");
        try { return read(value); } catch (DecodeException e) { throw new DecodeException($"{key}: {e.Message}", e); }
    }

    // Writing

    /// <summary>An object of these entries, in this order; an entry whose value is null is left out.</summary>
    internal static JsonObject Object(params ReadOnlySpan<(string Key, JsonNode? Value)> entries)
    {
        var o = new JsonObject();
        foreach (var (key, value) in entries) if (value is not null) o[key] = value;
        return o;
    }

    internal static JsonArray Array(IEnumerable<JsonNode?> items) => new([.. items]);
    internal static JsonArray Array(IEnumerable<string> items) => new([.. items.Select(x => (JsonNode?)x)]);
    /// <summary>Swift writes a set in no order; here by its words.</summary>
    internal static JsonArray Words<T>(IEnumerable<T> items) where T : struct, Enum => Array(items.Select(x => x.Raw()).Order(StringComparer.Ordinal));
    internal static JsonArray Sorted(IEnumerable<string> items) => Array(items.Order(StringComparer.Ordinal));
    internal static JsonObject Map<T>(IEnumerable<KeyValuePair<string, T>> items, Func<T, JsonNode?> write) => new(items.Select(x => KeyValuePair.Create(x.Key, write(x.Value))));
    internal static JsonArray GuidMap<T>(IEnumerable<KeyValuePair<Guid, T>> items, Func<T, JsonNode?> write) =>
        Array(items.OrderBy(x => x.Key.Upper(), StringComparer.Ordinal).SelectMany(x => new[] { x.Key.Upper(), write(x.Value) }));

    /// <summary>An id as Swift's `uuidString`: upper case, in JSON and in every text built from one.</summary>
    internal static string Upper(this Guid id) => id.ToString("D").ToUpperInvariant();
    /// <summary>`uuidString.lowercased()`: run ids, session ids, what the command line prints.</summary>
    internal static string Lower(this Guid id) => id.ToString("D");

    /// <summary>A tree of its own: a node can stand in one tree only.</summary>
    internal static JsonNode? Copy(JsonNode? node) => node?.DeepClone();

    internal static byte[] Bytes(JsonNode? node, JsonStyle style) => Utf8.GetBytes(Write(node, style));

    internal static string Write(JsonNode? node, JsonStyle style)
    {
        var text = new StringBuilder();
        Write(node, style, 0, text);
        return text.ToString();
    }

    private static void Write(JsonNode? node, JsonStyle style, int depth, StringBuilder text)
    {
        switch (node)
        {
            case null: text.Append("null"); break;
            case JsonObject o:
                var entries = o.OrderBy(x => x.Key, style.Order == KeyOrder.Bytes ? ByBytes : ByNames);
                Block('{', '}', entries, x =>
                {
                    Quote(x.Key, style.Slashes, text);
                    text.Append(style.Pretty ? " : " : ":");
                    Write(x.Value, style, depth + 1, text);
                });
                break;
            case JsonArray a: Block('[', ']', a, x => Write(x, style, depth + 1, text)); break;
            case JsonValue v when v.TryGetValue(out string? s): Quote(s, style.Slashes, text); break;
            case JsonValue v when v.TryGetValue(out bool b): text.Append(b ? "true" : "false"); break;
            case JsonValue v when AsLong(v) is { } n && !v.TryGetValue(out double _): text.Append(n.ToString(CultureInfo.InvariantCulture)); break;
            case JsonValue v when AsNumber(v) is { } d: text.Append(Number(d, style.Order)); break;
            default: throw new InvalidOperationException("a value of a type JSON has no form for");
        }

        void Block<T>(char open, char close, IEnumerable<T> items, Action<T> write)
        {
            text.Append(open);
            var first = true;
            foreach (var item in items)
            {
                if (!first) text.Append(',');
                first = false;
                if (style.Pretty) text.Append('\n').Append(' ', 2 * (depth + 1));
                write(item);
            }
            if (style.Pretty) text.Append(first ? "\n\n" : "\n").Append(' ', 2 * depth);
            text.Append(close);
        }
    }

    private static void Quote(string s, bool slashes, StringBuilder text)
    {
        text.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            _ = c switch
            {
                '"' => text.Append("\\\""),
                '\\' => text.Append("\\\\"),
                '/' when slashes => text.Append("\\/"),
                '\b' => text.Append("\\b"),
                '\f' => text.Append("\\f"),
                '\n' => text.Append("\\n"),
                '\r' => text.Append("\\r"),
                '\t' => text.Append("\\t"),
                < ' ' => text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)),
                _ => text.Append(c),
            };
        }
        text.Append('"');
    }

    /// <summary>Swift's `description` without `.0` (JSONEncoder), or C's `%.17g` (JSONSerialization).</summary>
    internal static string Number(double d, KeyOrder order)
    {
        if (!double.IsFinite(d)) throw new InvalidOperationException("JSON has no form for this number");
        // d.ddde±x: the digits and the place of the point, whatever form .NET picks.
        var form = d.ToString(order == KeyOrder.Bytes ? "R" : "E16", CultureInfo.InvariantCulture);
        if (order == KeyOrder.Bytes) form = Scientific(form);
        var minus = form[0] == '-';
        var parts = form.TrimStart('-').Split('E');
        var digits = parts[0].Replace(".", "", StringComparison.Ordinal).TrimEnd('0');
        if (digits.Length == 0) return minus ? "-0" : "0";
        var power = int.Parse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        string text;
        if (power < -4 || (order == KeyOrder.Bytes ? Math.Abs(d) > 9007199254740992 : power >= 17))
            text = digits[..1] + (digits.Length > 1 ? "." + digits[1..] : "") + (power < 0 ? "e-" : "e+") + Math.Abs(power).ToString("00", CultureInfo.InvariantCulture);
        else if (power < 0) text = "0." + new string('0', -power - 1) + digits;
        else if (digits.Length <= power + 1) text = digits + new string('0', power + 1 - digits.Length);
        else text = digits[..(power + 1)] + "." + digits[(power + 1)..];
        return minus ? "-" + text : text;
    }

    /// <summary>`123.45` or `1.2E+20` as `1.2345E2`.</summary>
    private static string Scientific(string form)
    {
        var minus = form[0] == '-' ? "-" : "";
        var parts = form.TrimStart('-').Split('E');
        var power = parts.Length > 1 ? int.Parse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : 0;
        var point = parts[0].IndexOf('.', StringComparison.Ordinal);
        var whole = point < 0 ? parts[0] : parts[0][..point];
        var all = whole + (point < 0 ? "" : parts[0][(point + 1)..]);
        var digits = all.TrimStart('0');
        power += whole.Length - 1 - (all.Length - digits.Length);
        return minus + (digits.Length == 0 ? "0" : digits) + "E" + (digits.Length == 0 ? 0 : power).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>`JSONEncoder`'s order: by UTF-8 bytes, which is by code point.</summary>
    internal static readonly IComparer<string> ByBytes = Comparer<string>.Create((a, b) => Utf8.GetBytes(a).AsSpan().SequenceCompareTo(Utf8.GetBytes(b)));

    /// <summary>`JSONSerialization`'s order: without case, numbers by their value; equal so far: small letters first, then the shorter one.</summary>
    internal static readonly IComparer<string> ByNames = Comparer<string>.Create((a, b) =>
    {
        var info = CultureInfo.InvariantCulture.CompareInfo;
        var order = info.Compare(a, b, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
        if (order == 0) order = info.Compare(a, b, CompareOptions.NumericOrdering);
        if (order == 0) order = a.Length.CompareTo(b.Length);
        return order != 0 ? order : string.CompareOrdinal(a, b);
    });

    // Entries a build cannot read (Swift's `KeepsUnknown`)

    /// <summary>
    /// A list whose unreadable entries are set aside as text and written back as they were. `Unknown` belongs beside the list in its record
    /// (`Automation.UnknownKinds`), so replacing the list keeps them.
    /// </summary>
    internal static (ValueList<T> Known, ValueList<string> Unknown) Kept<T>(JsonNode? node, Func<JsonNode?, T> read)
    {
        var known = new List<T>();
        var unknown = new List<string>();
        foreach (var entry in Array(node))
        {
            try { known.Add(read(entry)); }
            catch (DecodeException) { unknown.Add(Write(entry, JsonStyle.Compact)); }
        }
        return (known.ToValueList(), unknown.ToValueList());
    }

    internal static JsonArray Kept(IEnumerable<JsonNode?> known, IEnumerable<string> unknown) => Array(known.Concat(unknown.Select(x => Parse(x))));
}

internal static class JsonReadClass
{
    /// <summary>Swift's `decodeIfPresent`: null when missing or null; an error when it is something else.</summary>
    internal static T? Read<T>(this JsonObject o, string key, Func<JsonNode?, T> read) where T : class =>
        o.TryGetPropertyValue(key, out var value) && value is not null ? o.Need(key, read) : null;

    /// <summary>Swift's `try? decodeIfPresent`: null also when it is something else.</summary>
    internal static T? Try<T>(this JsonObject o, string key, Func<JsonNode?, T> read) where T : class
    {
        try { return o.Read(key, read); } catch (DecodeException) { return null; }
    }
}

internal static class JsonReadStruct
{
    /// <inheritdoc cref="JsonReadClass.Read"/>
    internal static T? Read<T>(this JsonObject o, string key, Func<JsonNode?, T> read) where T : struct =>
        o.TryGetPropertyValue(key, out var value) && value is not null ? o.Need(key, read) : null;

    /// <inheritdoc cref="JsonReadClass.Try"/>
    internal static T? Try<T>(this JsonObject o, string key, Func<JsonNode?, T> read) where T : struct
    {
        try { return o.Read(key, read); } catch (DecodeException) { return null; }
    }
}
