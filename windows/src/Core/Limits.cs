using System.Text;

namespace PullPing;

/// <summary>
/// A limit on whether, when or how often PullPing starts an agent. The default is a setting (`AutomationFile.Limits`, Settings,
/// Automations, `pullping settings set limits.&lt;name&gt;`); a rule, a hook and Handle with Agent may have their own number instead
/// (`Automation.Limits`, the rule editor, `rule edit --&lt;name&gt;`). The raw value is the name in both files and on the command line.
/// </summary>
internal enum Limit
{
    MaxRunsPerPR, MinutesBetweenRuns, FailedStarts, HoursWaiting, StackQuietMinutes, StackMaxMinutes, FirstReviewMinutes, BackgroundMinutes,
    // One number for all (`IsShared` says why).
    CatchUpMinutes, HookDays, BackgroundAtOnce, BackgroundWaiting, BackgroundStartMinutes,
}

/// <summary>`Limits.None`, `Limits.Own`, `Limits.OfHandler`, `Limits.OfHook` (Swift: statics of `Limit`) and the properties of one: `Limit.HookDays.BuiltIn`.</summary>
internal static class Limits
{
    /// <summary>"No limit" for `MaxRunsPerPR`, as stored: a number, so that 0.17 reads it too. Nobody sees it: `Words`, "none".</summary>
    internal const int None = 1_000_000;

    internal static readonly ValueList<Limit> Own = RawValue.All<Limit>().Where(x => !x.IsShared).ToValueList();
    /// <summary>What a click on Handle with Agent takes part in: it waits for nothing but its session.</summary>
    internal static readonly ValueList<Limit> OfHandler = [Limit.MaxRunsPerPR, Limit.HoursWaiting, Limit.BackgroundMinutes];
    /// <summary>A hook is never a first review and never a background run.</summary>
    internal static readonly ValueList<Limit> OfHook = Own.RemoveAll(x => x is Limit.FirstReviewMinutes or Limit.BackgroundMinutes);

    extension(Limit limit)
    {
        internal int BuiltIn => limit switch
        {
            Limit.FailedStarts or Limit.StackQuietMinutes => 3,
            Limit.HoursWaiting => 24,
            Limit.StackMaxMinutes => 15,
            Limit.FirstReviewMinutes or Limit.CatchUpMinutes => 30,
            Limit.HookDays => 14,
            Limit.BackgroundAtOnce => 2,
            _ => 10,
        };

        /// <summary>Both ends count.</summary>
        internal (int Lowest, int Highest) Range => limit switch
        {
            Limit.MaxRunsPerPR => (1, 1000),
            Limit.MinutesBetweenRuns => (1, 10_080),
            Limit.FailedStarts or Limit.BackgroundWaiting => (1, 100),
            Limit.HoursWaiting => (1, 168),  // the files of a waiting event are kept 7 days (`Live.MaxAge`)
            Limit.BackgroundMinutes => (1, 240),
            Limit.HookDays => (1, 365),
            Limit.BackgroundAtOnce => (1, 10),
            _ => (1, 1440),
        };

        /// <summary>
        /// No own number on a rule: the missed-review check looks at the pull request before any rule is picked; the three background
        /// ones are one line shared by all rules and clicks; a hook's own days are its `--expires`.
        /// </summary>
        internal bool IsShared => limit is Limit.CatchUpMinutes or Limit.HookDays or Limit.BackgroundAtOnce or Limit.BackgroundWaiting or Limit.BackgroundStartMinutes;

        /// <summary>Settings, the rule editor and `pullping rule show`.</summary>
        internal string Title(string noun = "pull request") => limit switch
        {
            Limit.MaxRunsPerPR => $"Runs per {noun}",
            Limit.MinutesBetweenRuns => "Time between runs",
            Limit.FailedStarts => "Failed starts before it stops",
            Limit.HoursWaiting => "Longest wait for a session",
            Limit.StackQuietMinutes => "Quiet time before a stack's run",
            Limit.StackMaxMinutes => "Longest wait for a quiet stack",
            Limit.FirstReviewMinutes => "Time for a first review",
            Limit.BackgroundMinutes => "Time per background run",
            Limit.CatchUpMinutes => "Catch up a missed review after",
            Limit.HookDays => "An unused hook expires after",
            Limit.BackgroundAtOnce => "Background runs at once",
            Limit.BackgroundWaiting => "Background runs waiting",
            Limit.BackgroundStartMinutes => "A waiting run expires after",
            _ => throw new ArgumentOutOfRangeException(nameof(limit)),
        };

        /// <summary>`settings describe`, `rule --help`.</summary>
        internal string Help => limit switch
        {
            Limit.MaxRunsPerPR => "Successful runs of one rule on one pull request. none = no limit: every matching event starts an agent on your agent plan. A new hook has 1 of its own.",
            Limit.MinutesBetweenRuns => "Minutes between two automatic runs of a rule on one pull request. What happens in that time starts one run after it.",
            Limit.FailedStarts => "Failed starts on one pull request before a rule stops trying there, until a new commit.",
            Limit.HoursWaiting => "Hours a run waits for its session, its stack or a first review before it is dropped.",
            Limit.StackQuietMinutes => "Minutes without a push before the one run for stacked pull requests starts.",
            Limit.StackMaxMinutes => "Minutes a stack that stays busy can put its run off.",
            Limit.FirstReviewMinutes => "Minutes a push waits for a first review that is still running; with nothing posted by then the review runs again.",
            Limit.BackgroundMinutes => "Minutes a background run may take before it is stopped.",
            Limit.CatchUpMinutes => "Minutes a commit goes without a review or a run before the missed one is caught up. For all rules: it looks at the pull request before a rule is picked.",
            Limit.HookDays => "Days until an unused hook expires; a hook's own number is --expires. For hooks added from now on.",
            Limit.BackgroundAtOnce => "Background runs at the same time. For all rules and clicks: they share one line.",
            Limit.BackgroundWaiting => "Background runs that may wait in that line.",
            Limit.BackgroundStartMinutes => "Minutes a waiting background run stays good while PullPing is not running; an older one does not start.",
            _ => throw new ArgumentOutOfRangeException(nameof(limit)),
        };

        private string OneUnit => limit switch
        {
            Limit.MaxRunsPerPR or Limit.FailedStarts or Limit.BackgroundAtOnce or Limit.BackgroundWaiting => "",
            Limit.HoursWaiting => "hour",
            Limit.HookDays => "day",
            _ => "minute",
        };

        internal string Unit(int n) => limit.OneUnit.Length == 0 || n == 1 ? limit.OneUnit : limit.OneUnit + "s";
        /// <summary>"10 minutes", "3", "no limit".</summary>
        internal string Words(int n) => n >= None ? "no limit" : limit.OneUnit.Length == 0 ? $"{n}" : $"{n} {limit.Unit(n)}";

        /// <summary>The command-line option: `--minutes-between-runs`; runs per pull request was `--repeat` before there were others.</summary>
        internal string Option
        {
            get
            {
                if (limit == Limit.MaxRunsPerPR) return "repeat";
                var option = new StringBuilder();
                foreach (var c in limit.Raw())
                    if (char.IsAsciiLetterUpper(c)) option.Append('-').Append(char.ToLowerInvariant(c)); else option.Append(c);
                return option.ToString();
            }
        }

        /// <summary>"1 to 1000, none" and the refusal's words.</summary>
        internal string Allowed => $"{limit.Range.Lowest} to {limit.Range.Highest}" + (limit == Limit.MaxRunsPerPR ? ", none" : "");

        /// <summary>`none`, or a number in the range; null = neither.</summary>
        internal int? Parse(string raw) => limit == Limit.MaxRunsPerPR && raw == "none" ? None
            : Text.Int(raw) is { } n && n >= limit.Range.Lowest && n <= limit.Range.Highest ? n : null;

        /// <summary>A stored number: out of range (a file written by hand) is the nearest one in it.</summary>
        internal int Read(int n) => limit == Limit.MaxRunsPerPR && n >= None ? None : Math.Clamp(n, limit.Range.Lowest, limit.Range.Highest);
    }
}

internal sealed partial record AutomationFile
{
    /// <summary>The default for every rule, hook and click without a number of its own.</summary>
    internal int LimitOf(Limit l) => Limits?.Find(l.Raw()) is { } n ? l.Read(n) : l.BuiltIn;

    /// <summary>null (or the built-in number) = as PullPing comes: nothing is stored.</summary>
    internal void SetLimit(Limit l, int? n)
    {
        var all = Limits ?? [];
        all = n is { } own && own != l.BuiltIn ? all.SetItem(l.Raw(), own) : all.Remove(l.Raw());
        Limits = all.Count == 0 ? null : all;
    }
}

internal sealed partial record Automation
{
    /// <summary>Its own number; null = the default. The handler's stored `MaxRunsPerPR` never counted (a click had no limit), so it is not read.</summary>
    internal int? Own(Limit l) => (l == Limit.MaxRunsPerPR && Id != HandlerID ? MaxRunsPerPR : Limits?.Find(l.Raw())) is { } n ? l.Read(n) : null;

    /// <summary>Its own number as stored or typed, also one out of range.</summary>
    internal int? Stored(Limit l) => l == Limit.MaxRunsPerPR && Id != HandlerID ? MaxRunsPerPR : Limits?.Find(l.Raw());
    /// <summary>Whether that number can be saved.</summary>
    internal bool Fits(Limit l) => Stored(l) is not { } n || (n >= l.Range.Lowest && n <= l.Range.Highest) || (l == Limit.MaxRunsPerPR && n >= PullPing.Limits.None);

    /// <summary>Swift's `setOwn`: the automation with it.</summary>
    internal Automation WithOwn(Limit l, int? n)
    {
        if (l == Limit.MaxRunsPerPR && Id != HandlerID) return this with { MaxRunsPerPR = n };
        var all = Limits ?? [];
        all = n is { } own ? all.SetItem(l.Raw(), own) : all.Remove(l.Raw());
        return this with { Limits = all.Count == 0 ? null : all };
    }

    /// <summary>The number that counts: its own, else the app's default. Handle with Agent has no runs limit unless it was given one.</summary>
    internal int LimitOf(Limit l) => Own(l) ??
        (l == Limit.MaxRunsPerPR && Id == HandlerID ? PullPing.Limits.None : Defaults.Find(l.Raw()) is { } n ? l.Read(n) : l.BuiltIn);

    internal double Seconds(Limit l) => (double)LimitOf(l) * (l == Limit.HoursWaiting ? 3600 : 60);

    /// <summary>
    /// How long a held run may wait before it is dropped: `HoursWaiting`, but never less than what its other times ask for, or a long
    /// one of those would lose the run.
    /// </summary>
    internal double LongestWait =>
        Math.Max(Seconds(Limit.HoursWaiting), Seconds(Limit.MinutesBetweenRuns) + Math.Max(Seconds(Limit.StackMaxMinutes), Seconds(Limit.FirstReviewMinutes)) + 3600);
    internal string LongestWaitWords => Limit.HoursWaiting.Words((int)Math.Ceiling(LongestWait / 3600));

    /// <summary>Where the number comes from: "this rule", "this hook", "the default".</summary>
    internal string SourceOf(Limit l) => Id == HandlerID ? "Handle with Agent" : Own(l) is null ? "the default" : IsHook ? "this hook" : "this rule";
}
