using System.Globalization;

namespace PullPing;

/// <summary>Times as people read them.</summary>
internal static class Ages
{
    /// <summary>"now", "5m", "2h", "3d": row trailing times. (Swift's `shortAge`.)</summary>
    internal static string ShortAge(DateTimeOffset date, DateTimeOffset now)
    {
        var s = Math.Max(0, now.Since(date));
        return s < 60 ? "now" : s < 3600 ? $"{(int)(s / 60)}m" : s < 86_400 ? $"{(int)(s / 3600)}h" : $"{(int)(s / 86_400)}d";
    }

    /// <summary>"2 min ago": header and subtitle freshness. (Swift's `relativeAge`: the largest unit, cut, in the short English words.)</summary>
    internal static string RelativeAge(DateTimeOffset date, DateTimeOffset now)
    {
        var s = now.Since(date);
        if (s < 60) return "just now";
        if (s < 3600) return $"{(int)(s / 60)} min ago";
        if (s < 86_400) return $"{(int)(s / 3600)} hr ago";
        var days = (int)(s / 86_400);
        if (days < 7) return days == 1 ? "1 day ago" : $"{days} days ago";
        // Months and years by the calendar, as the Mac counts them.
        var (from, to) = (date.ToLocalTime(), now.ToLocalTime());
        var months = (to.Year - from.Year) * 12 + to.Month - from.Month;
        if (from.AddMonths(months) > to) months--;
        return months < 1 ? $"{days / 7} wk ago" : months < 12 ? $"{months} mo ago" : $"{months / 12} yr ago";
    }

    /// <summary>"14:30", "2:30 PM": the user's own way.</summary>
    internal static string Time(DateTimeOffset date) => date.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

    /// <summary>Nine o'clock tomorrow on this computer's clock.</summary>
    internal static DateTimeOffset TomorrowAtNine(DateTimeOffset now) => Remind.Date(Remind.Option.Tomorrow, now);
}
