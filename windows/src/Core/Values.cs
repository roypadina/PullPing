using System.Collections;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace PullPing;

// Equality in the whole contract: `==` on a record compares whole values, lists, sets and dictionaries included, exactly as Swift's `==`
// on a struct. That is what these three are for: .NET's own immutable collections compare by reference. So there is no `Same` to
// remember, and `with { … }` is the only way to change one. Two exceptions, as in Swift: `Automation.Defaults` never counts
// (`NotStored`), and texts compare by code units (Swift takes two spellings of é as equal: `Text.Same` where people wrote them).

/// <summary>Swift's `[T]`: a copy-on-change list that equals another one with equal items in the same order.</summary>
[CollectionBuilder(typeof(ValueList), nameof(ValueList.Create))]
internal sealed class ValueList<T> : IReadOnlyList<T>, IEquatable<ValueList<T>>
{
    internal static readonly ValueList<T> Empty = new([]);
    private readonly T[] items;

    /// <param name="items">Never changed after this call.</param>
    internal ValueList(T[] items) => this.items = items;

    public int Count => items.Length;
    public T this[int index] => items[index];
    public ValueList<T> Slice(int start, int length) => new(items[start..(start + length)]);
    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => items.GetEnumerator();

    internal ValueList<T> Add(T item) => new([.. items, item]);
    internal ValueList<T> AddRange(IEnumerable<T> more) => new([.. items, .. more]);
    internal ValueList<T> Insert(int index, T item) => new([.. items[..index], item, .. items[index..]]);
    internal ValueList<T> RemoveAt(int index) => new([.. items[..index], .. items[(index + 1)..]]);
    internal ValueList<T> RemoveAll(Func<T, bool> match) => new([.. items.Where(x => !match(x))]);
    internal ValueList<T> SetItem(int index, T item)
    {
        var copy = (T[])items.Clone();
        copy[index] = item;
        return new(copy);
    }

    /// <summary>-1 when there is none.</summary>
    internal int FindIndex(Func<T, bool> match) => Array.FindIndex(items, x => match(x));
    internal int FindLastIndex(Func<T, bool> match) => Array.FindLastIndex(items, x => match(x));
    internal int IndexOf(T item) => Array.IndexOf(items, item);

    public bool Equals(ValueList<T>? other) => ReferenceEquals(this, other) || (other is not null && items.AsSpan().SequenceEqual(other.items));
    public override bool Equals(object? obj) => Equals(obj as ValueList<T>);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var item in items) hash.Add(item);
        return hash.ToHashCode();
    }
    public static bool operator ==(ValueList<T>? a, ValueList<T>? b) => a is null ? b is null : a.Equals(b);
    public static bool operator !=(ValueList<T>? a, ValueList<T>? b) => !(a == b);
    public override string ToString() => $"[{string.Join(", ", items)}]";
}

/// <summary>Swift's `Set<T>`.</summary>
[CollectionBuilder(typeof(ValueSet), nameof(ValueSet.Create))]
internal sealed class ValueSet<T> : IReadOnlySet<T>, IEquatable<ValueSet<T>>
{
    internal static readonly ValueSet<T> Empty = new([]);
    private readonly ImmutableHashSet<T> items;

    internal ValueSet(ImmutableHashSet<T> items) => this.items = items;

    public int Count => items.Count;
    public bool Contains(T item) => items.Contains(item);
    public IEnumerator<T> GetEnumerator() => items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => items.GetEnumerator();

    internal ValueSet<T> Add(T item) => new(items.Add(item));
    internal ValueSet<T> Remove(T item) => new(items.Remove(item));
    internal ValueSet<T> Union(IEnumerable<T> more) => new(items.Union(more));
    internal ValueSet<T> Except(IEnumerable<T> less) => new(items.Except(less));
    internal ValueSet<T> Intersect(IEnumerable<T> with) => new(items.Intersect(with));
    /// <summary>Swift's `!isDisjoint(with:)`.</summary>
    public bool Overlaps(IEnumerable<T> other) => items.Overlaps(other);
    public bool IsSubsetOf(IEnumerable<T> other) => items.IsSubsetOf(other);
    public bool IsSupersetOf(IEnumerable<T> other) => items.IsSupersetOf(other);
    public bool IsProperSubsetOf(IEnumerable<T> other) => items.IsProperSubsetOf(other);
    public bool IsProperSupersetOf(IEnumerable<T> other) => items.IsProperSupersetOf(other);
    public bool SetEquals(IEnumerable<T> other) => items.SetEquals(other);

    public bool Equals(ValueSet<T>? other) => ReferenceEquals(this, other) || (other is not null && Count == other.Count && items.SetEquals(other.items));
    public override bool Equals(object? obj) => Equals(obj as ValueSet<T>);
    public override int GetHashCode() => items.Aggregate(Count, (sum, x) => sum + (x?.GetHashCode() ?? 0));
    public static bool operator ==(ValueSet<T>? a, ValueSet<T>? b) => a is null ? b is null : a.Equals(b);
    public static bool operator !=(ValueSet<T>? a, ValueSet<T>? b) => !(a == b);
    public override string ToString() => $"{{{string.Join(", ", items)}}}";
}

/// <summary>Swift's `[K: V]`. `map.Find(key)` is its `map[key]`: null when there is none.</summary>
[CollectionBuilder(typeof(ValueMap), nameof(ValueMap.Create))]
internal sealed class ValueMap<K, V> : IReadOnlyDictionary<K, V>, IEquatable<ValueMap<K, V>> where K : notnull
{
    internal static readonly ValueMap<K, V> Empty = new(ImmutableDictionary<K, V>.Empty);
    private readonly ImmutableDictionary<K, V> items;

    internal ValueMap(ImmutableDictionary<K, V> items) => this.items = items;

    public int Count => items.Count;
    public V this[K key] => items[key];
    public IEnumerable<K> Keys => items.Keys;
    public IEnumerable<V> Values => items.Values;
    public bool ContainsKey(K key) => items.ContainsKey(key);
    public bool TryGetValue(K key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out V value) => items.TryGetValue(key, out value);
    public IEnumerator<KeyValuePair<K, V>> GetEnumerator() => items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => items.GetEnumerator();

    /// <summary>Adds or replaces.</summary>
    internal ValueMap<K, V> SetItem(K key, V value) => new(items.SetItem(key, value));
    internal ValueMap<K, V> SetItems(IEnumerable<KeyValuePair<K, V>> more) => new(items.SetItems(more));
    internal ValueMap<K, V> Remove(K key) => new(items.Remove(key));
    internal ValueMap<K, V> Filter(Func<K, V, bool> keep) => new(items.RemoveRange(items.Where(x => !keep(x.Key, x.Value)).Select(x => x.Key)));

    public bool Equals(ValueMap<K, V>? other) => ReferenceEquals(this, other) || (other is not null && Count == other.Count &&
        items.All(x => other.items.TryGetValue(x.Key, out var y) && EqualityComparer<V>.Default.Equals(x.Value, y)));
    public override bool Equals(object? obj) => Equals(obj as ValueMap<K, V>);
    public override int GetHashCode() => items.Aggregate(Count, (sum, x) => sum + HashCode.Combine(x.Key, x.Value));
    public static bool operator ==(ValueMap<K, V>? a, ValueMap<K, V>? b) => a is null ? b is null : a.Equals(b);
    public static bool operator !=(ValueMap<K, V>? a, ValueMap<K, V>? b) => !(a == b);
    public override string ToString() => $"{{{string.Join(", ", items.Select(x => $"{x.Key}: {x.Value}"))}}}";
}

internal static class ValueList
{
    internal static ValueList<T> Create<T>(ReadOnlySpan<T> items) => items.IsEmpty ? ValueList<T>.Empty : new(items.ToArray());
    internal static ValueList<T> ToValueList<T>(this IEnumerable<T> items) => items as ValueList<T> ?? new([.. items]);
}

internal static class ValueSet
{
    internal static ValueSet<T> Create<T>(ReadOnlySpan<T> items) => items.IsEmpty ? ValueSet<T>.Empty : new(ImmutableHashSet.Create(items));
    internal static ValueSet<T> ToValueSet<T>(this IEnumerable<T> items) => items as ValueSet<T> ?? new([.. items]);
}

internal static class ValueMap
{
    internal static ValueMap<K, V> Create<K, V>(ReadOnlySpan<KeyValuePair<K, V>> items) where K : notnull =>
        items.IsEmpty ? ValueMap<K, V>.Empty : new(ImmutableDictionary<K, V>.Empty.SetItems(items.ToArray()));
    internal static ValueMap<K, V> Of<K, V>(params ReadOnlySpan<(K Key, V Value)> items) where K : notnull
    {
        var map = ImmutableDictionary.CreateBuilder<K, V>();
        foreach (var (key, value) in items) map[key] = value;
        return new(map.ToImmutable());
    }

    /// <summary>The last one of equal keys stays.</summary>
    internal static ValueMap<K, V> ToValueMap<T, K, V>(this IEnumerable<T> items, Func<T, K> key, Func<T, V> value) where K : notnull =>
        new(ImmutableDictionary<K, V>.Empty.SetItems(items.Select(x => KeyValuePair.Create(key(x), value(x)))));
    internal static ValueMap<K, V> ToValueMap<K, V>(this IEnumerable<KeyValuePair<K, V>> items) where K : notnull =>
        items as ValueMap<K, V> ?? new(ImmutableDictionary<K, V>.Empty.SetItems(items));
}

internal static class FindClass
{
    internal static V? Find<K, V>(this IReadOnlyDictionary<K, V> map, K key) where V : class => map.TryGetValue(key, out var value) ? value : null;
}

internal static class FindStruct
{
    internal static V? Find<K, V>(this IReadOnlyDictionary<K, V> map, K key) where V : struct => map.TryGetValue(key, out var value) ? value : null;
}

/// <summary>Filled in memory, never written, and no difference between two values (Swift's `NotStored`).</summary>
internal readonly struct NotStored<T>(T value) : IEquatable<NotStored<T>>
{
    internal T Value { get; } = value;
    public bool Equals(NotStored<T> other) => true;
    public override bool Equals(object? obj) => obj is NotStored<T>;
    public override int GetHashCode() => 0;
}

/// <summary>
/// The word of an enum value, as Swift's `rawValue`: its name with a small first letter, or the word listed in <see cref="Special"/>.
/// `kind.Raw()`, `RawValue.Parse&lt;EventKind&gt;("comment")`, `RawValue.All&lt;EventKind&gt;()` (Swift's `allCases`, in order).
/// </summary>
internal static class RawValue
{
    private static string? Special(object value) => value switch
    {
        NeedReason.ToReview => "to review",
        NeedReason.ReReview => "to re-review",
        NeedReason.ChangesRequested => "changes requested",
        NeedReason.CiFailed => "CI failed",
        NeedReason.Conflicts => "with conflicts",
        NeedReason.ToTriage => "to triage",
        NeedReason.Reminder => "reminder due",
        NeedReason.NewComments => "with new comments",
        NeedReason.ReadyToMerge => "ready to merge",
        NeedReason.TeamToReview => "team review",
        NeedReason.WaitingReply => "waiting for your reply",
        NeedReason.Update => "updates",
        MyReviewCondition.NotReviewed => "none",
        MyReviewCondition.ChangesRequested => "changes-requested",
        MyReviewCondition.NotApproved => "not-approved",
        BackgroundDraft.Verdicts.RequestChanges => "request_changes",
        DraftPost.Event.Comment => "COMMENT",
        DraftPost.Event.RequestChanges => "REQUEST_CHANGES",
        DraftPost.Event.Approve => "APPROVE",
        Delivery.Button.Retry => "Retry",
        Delivery.Button.ShowSession => "Show Session",
        Delivery.Button.ResumeSession => "Resume Session",
        Delivery.Button.CopyResumeCommand => "Copy Resume Command",
        Delivery.Button.AnotherSession => "Handle with Another Session",
        Delivery.Button.Dismiss => "Dismiss",
        _ => null,
    };

    private static class Table<T> where T : struct, Enum
    {
        internal static readonly ValueList<T> All = new(Enum.GetValues<T>());
        internal static readonly Dictionary<T, string> Words = All.ToDictionary(x => x, x => Special(x) ?? Camel(x.ToString()));
        internal static readonly Dictionary<string, T> Values = Words.ToDictionary(x => x.Value, x => x.Key, StringComparer.Ordinal);
        private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];
    }

    internal static string Raw<T>(this T value) where T : struct, Enum => Table<T>.Words[value];
    internal static T? Parse<T>(string? word) where T : struct, Enum => word is not null && Table<T>.Values.TryGetValue(word, out var value) ? value : null;
    internal static ValueList<T> All<T>() where T : struct, Enum => Table<T>.All;
}
