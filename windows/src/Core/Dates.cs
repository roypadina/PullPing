using System.Globalization;
using System.Text.RegularExpressions;

namespace PullPing;

/// <summary>Swift's `Date` arithmetic and the four stored forms (`Json.IsoDate`, `.Date2001`, `.Date1970`, `.Millis1970`).</summary>
internal static partial class Dates
{
    /// <summary>`Date.distantPast`. Swift can go below it, .NET cannot: use <see cref="Plus"/>.</summary>
    internal static readonly DateTimeOffset DistantPast = DateTimeOffset.MinValue;
    internal static readonly DateTimeOffset DistantFuture = new(4001, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Year2001 = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>`date + seconds`; stops at the ends of the calendar instead of throwing.</summary>
    internal static DateTimeOffset Plus(this DateTimeOffset date, double seconds)
    {
        var ticks = Math.Round(seconds * TimeSpan.TicksPerSecond) + date.UtcTicks;
        if (ticks <= DateTimeOffset.MinValue.Ticks) return DateTimeOffset.MinValue;
        if (ticks >= DateTimeOffset.MaxValue.Ticks) return DateTimeOffset.MaxValue;
        return new(date.UtcTicks + (long)Math.Round(seconds * TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }

    /// <summary>`date.timeIntervalSince(earlier)`.</summary>
    internal static double Since(this DateTimeOffset date, DateTimeOffset earlier) => (date - earlier).TotalSeconds;

    internal static DateTimeOffset FromUnix(double seconds) => DateTimeOffset.UnixEpoch.Plus(seconds);
    /// <summary>`timeIntervalSince1970`.</summary>
    internal static double Unix(this DateTimeOffset date) => (date - DateTimeOffset.UnixEpoch).TotalSeconds;
    internal static DateTimeOffset From2001(double seconds) => Year2001.Plus(seconds);
    internal static double Since2001(this DateTimeOffset date) => (date - Year2001).TotalSeconds;

    /// <summary>The fraction cut off, not rounded: what a date is after it was saved in the ISO form.</summary>
    internal static DateTimeOffset WholeSecond(this DateTimeOffset date) => new(date.UtcTicks - date.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

    /// <summary>`2027-01-15T08:00:00Z`: whole seconds, cut, UTC.</summary>
    internal static string Iso(this DateTimeOffset date) => date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// What Swift's `.iso8601` takes, checked against it: a zone is needed, a fraction is kept, one-digit parts and days that do not exist
    /// (30 February) are fine, text after the zone is ignored. Null otherwise.
    /// </summary>
    internal static DateTimeOffset? ParseIso(string? text)
    {
        if (text is null || IsoForm().Match(text) is not { Success: true } m) return null;
        int Part(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].ValueSpan, CultureInfo.InvariantCulture) : 0;
        if (Part(1) < 1) return DateTimeOffset.MinValue;
        if (Part(2) is < 1 or > 12 || Part(3) is < 1 or > 31 || Part(4) > 24 || Part(5) > 59 || Part(6) > 60) return null;
        var offset = (Part(9) * 3600 + Part(10) * 60) * (m.Groups[8].Value == "-" ? -1 : 1);
        var fraction = m.Groups[7].Success ? double.Parse("0" + m.Groups[7].Value, CultureInfo.InvariantCulture) : 0;
        return new DateTimeOffset(Part(1), Part(2), 1, 0, 0, 0, TimeSpan.Zero)
            .Plus((Part(3) - 1) * 86_400.0 + Part(4) * 3600 + Part(5) * 60 + Part(6) + fraction - offset);
    }

    [GeneratedRegex(@"\A([0-9]{4})-([0-9]{1,2})-([0-9]{1,2})T([0-9]{1,2}):([0-9]{1,2}):([0-9]{1,2})(\.[0-9]+)?(?:[Zz]|([+-])([0-9]{2}):?([0-9]{2})?)", RegexOptions.CultureInvariant)]
    private static partial Regex IsoForm();
}

/// <summary>What Swift passes as `now: () -> Date`.</summary>
internal interface IClock
{
    DateTimeOffset Now { get; }
}

internal sealed class SystemClock : IClock
{
    internal static readonly SystemClock Shared = new();
    public DateTimeOffset Now => DateTimeOffset.UtcNow;
}
