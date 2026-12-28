using System.Globalization;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>`pullping analytics`: what I do with pop-ups, from the activity log. Never leaves this computer.</summary>
internal sealed record UsageReport
{
    internal sealed record Row(string Name)
    {
        internal int Shown { get; init; }
        internal int Acted { get; init; }
        internal int Ignored { get; init; }
        internal int Resolved { get; init; }
        internal ValueList<string> TopActions { get; init; } = [];
        internal double? MedianSecondsToAct { get; init; }
        internal JsonObject ToJson() => Json.Object(("name", Name), ("shown", Shown), ("acted", Acted), ("ignored", Ignored), ("resolved", Resolved), ("topActions", Json.Array(TopActions)),
            ("medianSecondsToAct", MedianSecondsToAct));
    }

    internal sealed record RuleRow(string Name)
    {
        internal int Runs { get; init; }
        internal int Ok { get; init; }
        internal int Failed { get; init; }
        internal int NotStarted { get; init; }
        internal JsonObject ToJson() => Json.Object(("name", Name), ("runs", Runs), ("ok", Ok), ("failed", Failed), ("notStarted", NotStarted));
    }

    internal DateTimeOffset? Since { get; init; }
    internal ValueList<Row> ByReason { get; init; } = [];
    internal ValueList<Row> ByKind { get; init; } = [];
    internal ValueList<RuleRow> Automations { get; init; } = [];
    internal int WindowOpened { get; init; }

    internal static UsageReport Make(IReadOnlyList<ActivityEntry> entries, DateTimeOffset? since)
    {
        var recent = entries.Where(e => since is null || e.At >= since).ToArray();
        var popups = recent.Where(e => e.Kind == ActivityEntry.Kinds.Action && e.Usage is not (null or ActivityEntry.UsageAction.WindowOpened)).ToArray();

        ValueList<Row> Rows(Func<ActivityEntry, string> key) => popups.GroupBy(key, StringComparer.Ordinal).Select(group =>
        {
            var acted = group.Where(e => e.Usage?.Acted == true).ToArray();
            var top = acted.GroupBy(e => e.Usage!.Value.Raw(), StringComparer.Ordinal)
                .OrderByDescending(x => x.Count()).ThenBy(x => x.Key, StringComparer.Ordinal).Take(3).Select(x => x.Key);
            var times = acted.Select(e => e.Seconds).OfType<double>().Order().ToArray();
            var middle = times.Length / 2;
            return new Row(group.Key)
            {
                Shown = group.Count(),
                Acted = acted.Length,
                Ignored = group.Count(e => e.Usage?.Ignored == true),
                Resolved = group.Count(e => e.Usage == ActivityEntry.UsageAction.Resolved),
                TopActions = top.ToValueList(),
                MedianSecondsToAct = times.Length == 0 ? null : times.Length % 2 == 1 ? times[middle] : (times[middle - 1] + times[middle]) / 2,
            };
        }).OrderByDescending(x => x.Shown).ThenBy(x => x.Name, StringComparer.Ordinal).ToValueList();

        // Launches use their outcome. Background starts and outcomes arrive on separate lines.
        var runs = recent.Where(e => (e.Kind is ActivityEntry.Kinds.Run or ActivityEntry.Kinds.Handler) && e.PrID is not null
            && e.Stage is null or ActivityEntry.Stages.Started or ActivityEntry.Stages.Ready or ActivityEntry.Stages.Failed or ActivityEntry.Stages.Refused);
        var automations = runs.GroupBy(e => PullPing.Text.Canonical(e.Automation ?? ""), StringComparer.Ordinal).Select(group =>
        {
            int count = 0, ok = 0, failed = 0, notStarted = 0;
            foreach (var e in group)
            {
                switch (e.Stage)
                {
                    case null:
                        count++;
                        if (e.Ok == true) ok++;
                        else if (e.Ok == false) failed++;
                        else notStarted++;
                        break;
                    case ActivityEntry.Stages.Started: count++; break;
                    case ActivityEntry.Stages.Ready: ok++; break;
                    case ActivityEntry.Stages.Failed: failed++; break;
                    case ActivityEntry.Stages.Refused: count++; notStarted++; break;
                }
            }
            return new RuleRow(group.First().Automation ?? "") { Runs = count, Ok = ok, Failed = failed, NotStarted = notStarted };
        }).OrderByDescending(x => x.Runs).ThenBy(x => PullPing.Text.Canonical(x.Name), StringComparer.Ordinal).ToValueList();

        return new()
        {
            Since = since,
            ByReason = Rows(e => e.Need?.Raw() ?? "update"),
            ByKind = Rows(e => e.Event?.Raw() ?? "none"),
            Automations = automations,
            WindowOpened = recent.Count(e => e.Usage == ActivityEntry.UsageAction.WindowOpened),
        };
    }

    internal string Text
    {
        get
        {
            static string Pad(string name)
            {
                if (name.Length <= 22) return name.PadRight(22);
                // Foundation's padding cuts at a UTF-16 boundary and replaces a split surrogate.
                return char.IsHighSurrogate(name[21]) ? name[..21] + "�" : name[..22];
            }

            static IEnumerable<string> Table(string title, ValueList<Row> rows)
            {
                yield return title;
                if (rows.Count == 0) yield return "  none";
                foreach (var r in rows)
                {
                    var median = r.MedianSecondsToAct is { } seconds
                        ? $"  median {Math.Round(seconds, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)} s" : "";
                    yield return $"  {Pad(r.Name)} shown {r.Shown}  acted {r.Acted}  ignored {r.Ignored}  resolved {r.Resolved}"
                        + median + (r.TopActions.Count == 0 ? "" : $"  top: {string.Join(", ", r.TopActions)}");
                }
            }

            List<string> lines = [.. Table("Pop-ups by reason", ByReason), .. Table("Pop-ups by event", ByKind), "Automations"];
            if (Automations.Count == 0) lines.Add("  none");
            lines.AddRange(Automations.Select(r => $"  {Pad(r.Name)} runs {r.Runs}  ok {r.Ok}  failed {r.Failed}"
                + (r.NotStarted > 0 ? $"  not started {r.NotStarted}" : "")));
            lines.Add($"Main window opened {WindowOpened} times");
            return string.Join("\n", lines);
        }
    }
    internal JsonObject ToJson() => Json.Object(("since", Since?.Iso()), ("byReason", Json.Array(ByReason.Select(x => x.ToJson()))), ("byKind", Json.Array(ByKind.Select(x => x.ToJson()))),
        ("automations", Json.Array(Automations.Select(x => x.ToJson()))), ("windowOpened", WindowOpened));
}
