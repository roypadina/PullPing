namespace PullPing;

/// <summary>A label and its lines in an opened row ("Checks": "All 2 checks passed.").</summary>
internal sealed record Fact(string Heading, ValueList<string> Lines);

/// <summary>The panel's words: the sentence in its header, the folded lines, and an opened row's details. Pure, plain sentences.</summary>
internal static class LookText
{
    /// <summary>"3 of 8 need you", "Nothing needs you", "Nothing open". (The library's `PDSentence`.)</summary>
    internal static string NeedsYou(int needs, int open) => open == 0 ? "Nothing open" : needs == 0 ? "Nothing needs you" : $"{needs} of {open} {(needs == 1 ? "needs" : "need")} you";

    /// <summary>How things are, in one sentence. `needs` of `open` items need me.</summary>
    internal static string Headline(int needs, int open, bool accounts, bool firstSync, bool failed)
    {
        if (!accounts) return "Welcome!";
        if (open == 0 && firstSync) return failed ? "Nothing loaded yet" : "Getting your pull requests";
        if (needs == 0 && failed) return "Clear, but not all loaded";
        return NeedsYou(needs, open);
    }

    /// <summary>A folded group's one line.</summary>
    internal static string Fold(string title, int count) => title switch
    {
        "Waiting on Others" => $"{count} waiting on others",
        "Reviewed" => $"{count} reviewed by you",
        "Drafts" => $"{count} {(count == 1 ? "draft" : "drafts")}",
        _ => $"{count} in {title}",
    };

    /// <summary>The chip's words after its count: short, so the filters fit one line.</summary>
    internal static string ChipWords(Filter filter, int count) => filter switch
    {
        Filter.NeedsMe => count == 1 ? "Needs Me" : "Need Me",
        Filter.Reviews when count == 1 => "Review",
        Filter.Issues when count == 1 => "Issue",
        Filter.Discussions when count == 1 => "Discussion",
        Filter.MyPRs => "Mine",
        Filter.MutedHidden => "Muted",
        _ => filter.Title,
    };

    /// <summary>The next step in words ("Review it"); null when it doesn't need me.</summary>
    internal static string? Step(TrackedPR pr, IReadOnlySet<NeedReason> counting)
    {
        if (Attention.NeedReasonOf(pr, counting) is not { } reason) return null;
        var e = pr.Events.Count > 0 ? pr.Events[^1] : new PREvent("", pr.Id, EventKind.Comment, "", pr.UpdatedAt, "", null, false);
        return PopupText.Next(e, reason, pr);
    }

    /// <summary>
    /// An opened row: what happened last (unless the row says it), who reviews, the checks, the branch. `me`: the account's login, so my own review
    /// reads "You". `agent`: what an agent does or waits for on it.
    /// </summary>
    internal static ValueList<Fact> Details(TrackedPR pr, IReadOnlySet<NeedReason> counting, string? me, IReadOnlyList<string> agent, DateTimeOffset now)
    {
        var facts = new List<Fact>();
        void Add(string heading, params IEnumerable<string?> lines)
        {
            var said = lines.Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToValueList();
            if (said.Count > 0) facts.Add(new(heading, said));
        }
        if (pr.Events.Count > 0)
        {
            var last = pr.Events[^1];
            var said = last.Excerpt ?? PopupText.Excerpt(last.Summary);
            if (said is not null || pr.NewsBeside(pr.PillsAt(counting, now)) is not null)
                Add("Latest", $"{last.Line}, {Ages.RelativeAge(last.At, now)}.", said is null ? null : $"\u201C{said}\u201D");
        }
        if (pr.IsPullRequest)
        {
            Add("Reviewers", Reviewers(pr, me));
            Add("Checks", Checks(pr));
            Add("Branch", pr.HeadRef, pr.State == PRState.Open ? Branch(pr) : null);
        }
        else
            Add(char.ToUpperInvariant(pr.Noun[0]) + pr.Noun[1..], $"Opened by {pr.AuthorLogin}{(pr.Category is { } category ? $" in {category}" : "")}.",
                pr.Answered is { } answered ? answered ? "An answer is marked." : "No answer is marked yet." : null);
        if (pr.RemindAt is { } at) Add("Reminder", $"Comes back {Remind.Label(at, now)}.");
        Add("Agent", agent);
        return facts.ToValueList();
    }

    private static List<string> Reviewers(TrackedPR pr, string? me)
    {
        var people = pr.Reviewers.Select(r =>
        {
            var mine = r.Login == me;
            var who = mine ? "You" : r.Login;
            if (r.Requested) return $"{who} {(mine ? "have" : "has")} not reviewed yet.";
            return r.State switch
            {
                "APPROVED" => $"{who} approved.",
                "CHANGES_REQUESTED" => $"{who} asked for changes.",
                "DISMISSED" => mine ? "Your review was dismissed." : $"{who}'s review was dismissed.",
                _ => $"{who} commented.",
            };
        }).Concat(pr.RequestedTeams.Select(x => $"Team {x} has not reviewed yet.")).ToList();
        return people.Count == 0 ? ["Nobody is asked to review yet."] : people.Count <= 4 ? people : [.. people.Take(4), $"And {people.Count - 4} more."];
    }

    private static string Checks(TrackedPR pr)
    {
        var failed = pr.Checks.Where(x => x.State == CIState.Failure).Select(x => x.Name).ToList();
        int passed = pr.Checks.Count(x => x.State == CIState.Success), running = pr.Checks.Count(x => x.State == CIState.Pending), all = pr.Checks.Count;
        if (failed.Count > 0) return $"{string.Join(", ", failed.Take(3))} failed. {passed} of {all} passed.";
        if (running > 0) return $"{running} {(running == 1 ? "check is" : "checks are")} still running.";
        if (all > 0) return all == 1 ? "The one check passed." : $"All {all} checks passed.";
        return pr.Ci switch  // no names, only the overall state
        {
            CIState.Success => "All checks passed.",
            CIState.Failure => "A check failed.",
            CIState.Pending => "Checks are still running.",
            _ => "No checks.",
        };
    }

    private static string? Branch(TrackedPR pr) => pr.AutoMerge == true ? "GitHub merges it by itself when it is ready." : pr.MergeState switch
    {
        "CLEAN" or "HAS_HOOKS" => "It can be merged.",
        "BLOCKED" => "It can't be merged yet: a review or a check is missing.",
        "BEHIND" => "It is behind the base branch, so it needs an update.",
        "DIRTY" => "It has conflicts with the base branch.",
        "UNSTABLE" => "It can be merged, but a check is not green.",
        _ => null,
    };
}
