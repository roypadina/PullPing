using System.Text.RegularExpressions;

namespace PullPing;

/// <summary>The words of a pop-up. Pure.</summary>
internal static class PopupText
{
    internal const int ExcerptCap = 400;

    // ICU sees more line endings than RegexOptions.Multiline does, and treats CRLF as one.
    private const string LineStart = @"(?:\A|(?<=[\n\u0085\u2028\u2029])|(?<=\r)(?!\n))";
    private const string LineEnd = @"(?:\z|(?=[\r\u0085\u2028\u2029])|(?<!\r)(?=\n))";

    private static readonly (Regex Pattern, string Replacement)[] CleanRules = new (string Pattern, string Replacement)[]
    {
        (@"<!--[\s\S]*?-->", ""),
        (@"!\[[^\]]*\]\([^)]*\)", ""),
        (@"\[([^\]]+)\]\([^)]*\)", "$1"),
        (@"[ \t]*—+[ \t]*View (job|run)\b", ""),
        (@"</?(details|summary|sub|sup|br|p|div|span|img|b|i|em|strong|kbd|code|pre|a|table|tr|td|th|ul|ol|li|h[1-6])\b[^>\n]*>", ""),
        (LineStart + @"[ \t]*```[^\n]*" + LineEnd, ""),
        (@"`([^`\n]+)`", "$1"),
        (LineStart + @"[ \t]*([-*_])([ \t]*\1){2,}[ \t]*" + LineEnd, ""),
        (@"\*\*|__", ""),
        (LineStart + @"[ \t]*#{1,6}[ \t]*", ""),
        (LineStart + @"[ \t]*>[ \t]?", ""),
    }.Select(rule => (new Regex(rule.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)), rule.Replacement)).ToArray();

    internal static string Clean(string markdown)
    {
        foreach (var (pattern, replacement) in CleanRules)
        {
            try { markdown = pattern.Replace(markdown, replacement); }
            catch (RegexMatchTimeoutException) { break; }
        }
        return string.Join("\n", Text.Lines(markdown).Select(Text.TrimSpaces).Where(line => line.Length > 0));
    }

    internal static string? Excerpt(string markdown, string? me = null)
    {
        var paragraphs = Clean(markdown).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var hit = me is null || paragraphs.Count < 2 ? -1 : paragraphs.FindIndex(1, paragraph => EventEngine.Mentions(paragraph, me));
        if (hit >= 0)
        {
            var mention = paragraphs[hit];
            paragraphs.RemoveAt(hit);
            paragraphs.Insert(0, mention);
        }
        var text = string.Join(" ", paragraphs);
        if (text.Length == 0) return null;
        return Text.Count(text) > ExcerptCap ? Text.Prefix(text, ExcerptCap - 1) + "…" : text;
    }

    internal static string? Place(PREvent e, TrackedPR pr)
    {
        var review = "in a review" + (e.Path is { } path ? $" on {path}" : "");
        return e.Kind switch
        {
            EventKind.ReviewApproved or EventKind.ReviewChangesRequested or EventKind.ReviewCommented => review,
            EventKind.Mentioned when e.Id.StartsWith("mention:", StringComparison.Ordinal) => review,
            EventKind.Mentioned when e.Id.StartsWith("body:", StringComparison.Ordinal) => pr.IsPullRequest ? "in the PR description" : $"in the {pr.Noun}",
            EventKind.Comment or EventKind.Mentioned => Reply(e) ? "in a reply" : "in a comment",
            _ => null,
        };
    }

    internal static bool Reply(PREvent e) => e.Id.StartsWith("reply:", StringComparison.Ordinal);

    internal static string? Context(PREvent e, TrackedPR pr)
    {
        if (e.Actor == "CI" || Place(e, pr) is not { } place) return null;
        if (e.Kind == EventKind.Comment) return $"{e.Actor} {(Reply(e) ? "replied" : "commented")}";
        var what = e.Kind switch
        {
            EventKind.Mentioned => "mentioned you",
            EventKind.ReviewChangesRequested => "requested changes",
            EventKind.ReviewApproved => "approved",
            _ => "commented",
        };
        return $"{e.Actor} {what} {place}";
    }

    internal static string? Sentence(PREvent e, NeedReason? reason, TrackedPR pr, DateTimeOffset now)
    {
        var reviewed = pr.MyReview?.SubmittedAt is { } at ? $" (you reviewed {Age(at, now)} ago)" : "";
        switch (e.Kind)
        {
            case EventKind.ReviewRequested:
                if (e.Summary == PREvent.UnknownTeam) return $"{e.Actor} asked your team to review";
                if (e.Summary.StartsWith("via team ", StringComparison.Ordinal)) return $"{e.Actor} asked team {e.Summary[9..]} to review";
                return reason == NeedReason.ReReview ? $"{e.Actor} asked you to review again{reviewed}" : $"{e.Actor} asked you to review";
            case EventKind.NewCommits when reason == NeedReason.ReReview:
                return $"{e.Actor} {(e.Summary.Length == 0 ? "pushed" : e.Summary)} after your review{reviewed}";
            case EventKind.ReviewDismissed when reason == NeedReason.ReReview:
                return $"{e.Actor} dismissed your review";
            case EventKind.CiFailed:
                var failed = pr.Checks.Where(c => c.State == CIState.Failure).Select(c => c.Name).ToArray();
                if (failed.Length == 0) failed = e.Summary.Split(", ", StringSplitOptions.RemoveEmptyEntries);
                if (failed.Length == 0) return "CI failed";
                if (failed.Length == 1) return $"{failed[0]} failed";
                var names = failed.Take(3);
                if (failed.Length > 3) names = names.Append($"+{failed.Length - 3}");
                return $"{failed.Length} checks failed: " + string.Join(" · ", names);
            case EventKind.Conflicts:
                return "Conflicts with the base branch";
            case EventKind.ReadyToMerge or EventKind.ReviewApproved or EventKind.CiPassed:
                if (e.Kind == EventKind.CiPassed && reason == NeedReason.Update) return "CI passed";
                if (reason != NeedReason.ReadyToMerge) return null;
                var approvers = pr.Reviewers.Where(r => r.State == "APPROVED").Select(r => r.Login).ToArray();
                var parts = new List<string>();
                if (approvers.Length > 0) parts.Add("Approved by " + string.Join(", ", approvers));
                if (pr.Checks.Count > 0) parts.Add($"{pr.Checks.Count(c => c.State == CIState.Success)} of {pr.Checks.Count} checks passed");
                return parts.Count == 0 ? "Approved and all checks passed" : string.Join(" · ", parts);
            case EventKind.Assigned:
                return $"{e.Actor} assigned you";
            case EventKind.ReviewReminder:
                var reviewReason = Reminders.Reason(pr) ?? NeedReason.ToReview;
                if (reviewReason == NeedReason.ReReview) return "Still waiting on your re-review";
                var waited = Age(Reminders.Requested(pr, reviewReason), now);
                return $"Still waiting on {(reviewReason == NeedReason.TeamToReview ? "your team's" : "your")} review — requested {waited} ago by {pr.AuthorLogin}";
            case EventKind.Merged:
                return $"{e.Actor} merged it";
            case EventKind.Closed when !pr.IsPullRequest:
                return $"{e.Actor} closed it" + (e.Summary.Length == 0 ? "" : $" {e.Summary}");
            case EventKind.Closed:
                return $"{e.Actor} closed it without merging";
            case EventKind.Reopened:
                return $"{e.Actor} reopened it";
            case EventKind.Answered:
                return $"{e.Actor} marked an answer";
            case EventKind.NewCommits:
                return $"{e.Actor} {(e.Summary.Length == 0 ? "pushed" : e.Summary)}";
            case EventKind.Retitled:
                return $"{e.Actor} renamed it" + (e.Summary.Length == 0 ? "" : $" to “{e.Summary}”");
            case EventKind.Labeled:
                return $"{e.Actor} {(e.Summary.Length == 0 ? "changed the labels" : e.Summary)}";
            case EventKind.ReadyForReview:
                return $"{e.Actor} marked it ready for review";
            case EventKind.ConvertedToDraft:
                return $"{e.Actor} turned it back into a draft";
            case EventKind.ReviewDismissed:
                return $"{e.Actor} dismissed a review";
            default:
                return null;
        }
    }

    internal static string? Next(PREvent e, NeedReason? reason, TrackedPR pr)
    {
        if (reason is null or NeedReason.Update)
            return e.Kind switch
            {
                EventKind.Merged or EventKind.Answered => "Nothing to do",
                EventKind.Closed => pr.IsPullRequest ? "Nothing to do; reopen it if the change is still needed" : "Nothing to do",
                _ => reason is null ? null : "Take a look",
            };
        var step = reason switch
        {
            NeedReason.ToReview => "Review it",
            NeedReason.ReReview => "Review what changed since your review",
            NeedReason.TeamToReview => "Review it, or leave it to your team",
            NeedReason.ChangesRequested => "Address the review, then push",
            NeedReason.CiFailed => "Fix the failing checks, then push",
            NeedReason.Conflicts => "Update the branch and resolve the conflicts",
            NeedReason.ToTriage => "Triage it: label, reply or close",
            NeedReason.Mentioned => "Reply if it needs you",
            NeedReason.Assigned => "Take it on, or hand it to someone else",
            NeedReason.NewComments => pr.IsDiscussion && pr.Answered == false && pr.Roles.Contains(Role.Author) ? "Reply or mark an answer" : "Read and reply",
            NeedReason.ReadyToMerge => "Merge it",
            NeedReason.Reminder => "Pick it up again",
            NeedReason.WaitingReply => "Reply, or close it",
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };
        return pr.State switch
        {
            PRState.Merged => step + " (already merged)",
            PRState.Closed => step + " (already closed)",
            _ => step,
        };
    }

    internal static string KindTitle(PREvent e, TrackedPR pr) =>
        e.Kind == EventKind.Closed && pr.IsPullRequest ? "Closed without merging" : e.Kind.Label;

    internal static string Age(DateTimeOffset date, DateTimeOffset now)
    {
        var minutes = (long)(now.Since(date) / 60);
        return minutes < 1 ? "now" : minutes < 60 ? $"{minutes} min" : minutes < 1440 ? $"{minutes / 60} h" : $"{minutes / 1440} d";
    }
}
