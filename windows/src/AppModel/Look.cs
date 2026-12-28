namespace PullPing;

/// <summary>Whose turn something is. The names and the order of the look library's `PDRole`; the app turns one into the other by its number. Never a colour here.</summary>
internal enum LookRole
{
    /// <summary>Broken or sent back: only you can fix it.</summary>
    Fix,
    /// <summary>Your move: answer, decide, a reminder that is due.</summary>
    Turn,
    /// <summary>Done from your side but for one last click.</summary>
    Ready,
    /// <summary>Someone or something else's move.</summary>
    Waiting,
    /// <summary>Nothing to do.</summary>
    Quiet,
    /// <summary>Over.</summary>
    Done,
    /// <summary>Something happened; it asks for nothing.</summary>
    News,
}

/// <summary>The names and the order of `PDMark`: navy circle, pink square, teal speech bubble.</summary>
internal enum LookMark { Circle, Square, Bubble }

/// <summary>What an item is: its tile and the first word of the line under its title.</summary>
internal sealed record LookKind(string Word, LookMark Mark, string Glyph)
{
    internal static readonly LookKind PullRequest = new("Pull request", LookMark.Circle, Glyphs.Pull);
    internal static readonly LookKind Issue = new("Issue", LookMark.Square, Glyphs.Issue);
    internal static readonly LookKind Discussion = new("Discussion", LookMark.Bubble, Glyphs.Chat);
}

/// <summary>A pill: an icon in the role's hue plus words, so that the state never rests on colour.</summary>
internal sealed record Chip(string Text, string Glyph, LookRole Role = LookRole.Quiet)
{
    /// <summary>The same in fewer words, each form shorter than the one before: used where the row has no room.</summary>
    internal ValueList<string> Shorter { get; init; } = [];
    /// <summary>Its icon says enough beside other pills; the words stay in its tooltip.</summary>
    internal bool IconOnly { get; init; }
    /// <summary>Why the item needs the user: in the role's own full colour, so it is read first.</summary>
    internal bool Filled { get; init; }
}

/// <summary>A count and its role, for the header's ring and legend; `Words` come after the count: "to fix". (`PDCount`.)</summary>
internal sealed record LookCount(LookRole Role, int Count, string Words);

internal static class LookRules
{
    extension(LookRole role)
    {
        internal bool NeedsYou => role is LookRole.Fix or LookRole.Turn or LookRole.Ready;

        /// <summary>After a count in the header's legend: "3 your turn", "5 with others".</summary>
        internal string CountWords => role switch
        {
            LookRole.Fix => "to fix",
            LookRole.Turn => "your turn",
            LookRole.Ready => "ready",
            LookRole.Waiting => "with others",
            LookRole.Quiet => "quiet",
            LookRole.Done => "closed",
            _ => "new",
        };

        /// <summary>The tile's tooltip, after the kind.</summary>
        internal string ItemSentence => role switch
        {
            LookRole.Fix => "Needs a fix from you",
            LookRole.Turn => "Your turn",
            LookRole.Ready => "Ready: you can merge it",
            LookRole.Waiting => "Waiting on others",
            LookRole.Quiet => "Nothing to do",
            LookRole.Done => "Merged or closed",
            _ => "Something new",
        };

        /// <summary>
        /// Whose turn an item is: `Fix` changes requested, CI failed, conflicts; `Turn` review, answer, triage, a due reminder; `Ready` mine, approved
        /// and green. (Swift's `PDRole(pr, counting:)`.)
        /// </summary>
        internal static LookRole Of(TrackedPR pr, IReadOnlySet<NeedReason>? counting = null)
        {
            if (pr.State != PRState.Open) return LookRole.Done;
            switch (Attention.NeedReasonOf(pr, counting ?? Attention.Counted))
            {
                case NeedReason.ChangesRequested or NeedReason.CiFailed or NeedReason.Conflicts: return LookRole.Fix;
                case NeedReason.ReadyToMerge: return LookRole.Ready;
                case NeedReason.NewComments when Attention.BucketOf(pr) == Bucket.Merge: return LookRole.Ready;  // the approval itself is the unread comment
                case not null: return LookRole.Turn;
                default:
                    return !pr.Muted && !pr.Hidden && Attention.BucketOf(pr) is Bucket.WaitingReview or Bucket.WaitingCI or Bucket.WaitingMerge or Bucket.Reviewed ? LookRole.Waiting : LookRole.Quiet;
            }
        }
    }

    extension(Attention.Tone tone)
    {
        internal LookRole Role => tone switch
        {
            Attention.Tone.NeedsYou => LookRole.Turn,
            Attention.Tone.Good => LookRole.Ready,
            Attention.Tone.Bad => LookRole.Fix,
            Attention.Tone.Merged => LookRole.Done,
            _ => LookRole.Quiet,
        };
    }

    extension(EventKind kind)
    {
        /// <summary>After the actor's name in a row: "alice approved". The Settings label and the pop-up's word, `Label`, is in Core.</summary>
        internal string Verb => kind.Look.Verb;
        internal string Glyph => kind.Look.Glyph;
        internal LookRole Role => kind.Look.Role;

        private (string Verb, string Glyph, LookRole Role) Look => kind switch
        {
            EventKind.Comment => ("commented", Glyphs.Chat, LookRole.Quiet),
            EventKind.Mentioned => ("mentioned you", Glyphs.At, LookRole.Turn),
            EventKind.ReviewApproved => ("approved", Glyphs.Passed, LookRole.Ready),
            EventKind.ReviewChangesRequested => ("requested changes", Glyphs.Important, LookRole.Fix),
            EventKind.ReviewCommented => ("reviewed", Glyphs.Chat, LookRole.Quiet),
            EventKind.ReviewRequested => ("requested your review", Glyphs.Eye, LookRole.Turn),
            EventKind.Assigned => ("assigned you", Glyphs.Person, LookRole.Turn),
            EventKind.NewCommits => ("pushed commits", Glyphs.Branch, LookRole.Quiet),
            EventKind.CiPassed => ("CI passed", Glyphs.Passed, LookRole.Ready),
            EventKind.CiFailed => ("CI failed", Glyphs.Failed, LookRole.Fix),
            EventKind.ReadyForReview => ("marked ready", Glyphs.Eye, LookRole.Quiet),
            EventKind.ConvertedToDraft => ("converted to draft", Glyphs.Edit, LookRole.Quiet),
            EventKind.Merged => ("merged", Glyphs.Check, LookRole.Done),
            EventKind.Closed => ("closed", Glyphs.Close, LookRole.Quiet),
            EventKind.Reopened => ("reopened", Glyphs.Undo, LookRole.Quiet),
            EventKind.ReviewDismissed => ("dismissed a review", Glyphs.Remove, LookRole.Quiet),
            EventKind.Retitled => ("renamed", Glyphs.Edit, LookRole.Quiet),
            EventKind.Labeled => ("changed labels", Glyphs.Text, LookRole.Quiet),
            EventKind.ReviewReminder => ("reminder", Glyphs.Bell, LookRole.Turn),
            EventKind.Conflicts => ("Conflicts with base", Glyphs.Warning, LookRole.Fix),
            EventKind.ReadyToMerge => ("Ready to merge", Glyphs.Check, LookRole.Ready),
            EventKind.Reminder => ("reminded you", Glyphs.Clock, LookRole.Turn),
            EventKind.IssueOpened => ("opened this issue", Glyphs.Add, LookRole.Turn),
            EventKind.DiscussionOpened => ("started this discussion", Glyphs.Chat, LookRole.Quiet),
            EventKind.PullOpened => ("opened this pull request", Glyphs.Add, LookRole.Quiet),
            EventKind.Answered => ("marked an answer", Glyphs.Check, LookRole.Ready),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    extension(NeedReason reason)
    {
        /// <summary>A pop-up's title: what the event asks of me.</summary>
        internal string PanelTitle => reason switch
        {
            NeedReason.ToReview => "Review requested",
            NeedReason.ReReview => "Re-review needed",
            NeedReason.ChangesRequested => "Changes requested",
            NeedReason.CiFailed => "CI failed",
            NeedReason.Conflicts => "Conflicts with base",
            NeedReason.ToTriage => "New issue",
            NeedReason.Mentioned => "Mentioned",
            NeedReason.Assigned => "Assigned to you",
            NeedReason.NewComments => "New comments",
            NeedReason.ReadyToMerge => "Ready to merge",
            NeedReason.TeamToReview => "Team review requested",
            NeedReason.Reminder => "Reminder",
            NeedReason.WaitingReply => "Waiting for your reply",
            _ => "Update",
        };

        /// <summary>A pop-up's icon and hue: a turn, something broken, ready.</summary>
        internal (string Glyph, LookRole Role) Look => reason switch
        {
            NeedReason.ToReview => (Glyphs.Eye, LookRole.Turn),
            NeedReason.ReReview => (Glyphs.Refresh, LookRole.Turn),
            NeedReason.TeamToReview => (Glyphs.People, LookRole.Turn),
            NeedReason.ChangesRequested => (Glyphs.Important, LookRole.Fix),
            NeedReason.CiFailed => (Glyphs.Failed, LookRole.Fix),
            NeedReason.Conflicts => (Glyphs.Warning, LookRole.Fix),
            NeedReason.ToTriage => (Glyphs.Add, LookRole.Turn),
            NeedReason.Mentioned => (Glyphs.At, LookRole.Turn),
            NeedReason.Assigned => (Glyphs.Person, LookRole.Turn),
            NeedReason.NewComments => (Glyphs.Chat, LookRole.Turn),
            NeedReason.ReadyToMerge => (Glyphs.Check, LookRole.Ready),
            NeedReason.Reminder => (Glyphs.Clock, LookRole.Turn),
            NeedReason.WaitingReply => (Glyphs.Chat, LookRole.Turn),
            _ => (Glyphs.Bell, LookRole.Quiet),
        };
    }

    extension(PREvent e)
    {
        /// <summary>"alice approved"; CI events (actor "CI") read "CI failed".</summary>
        internal string Line => e.Actor == "CI" ? e.Kind.Verb : $"{e.Actor} {e.Kind.Verb}";
    }

    extension(TrackedPR pr)
    {
        internal LookKind Kind => pr.IsIssue ? LookKind.Issue : pr.IsDiscussion ? LookKind.Discussion : LookKind.PullRequest;

        /// <summary>The status chip of its bucket (`Attention.LeadOf`), the reminder, Draft, CI and Muted, in reading order. (Swift's `chips`.)</summary>
        internal ValueList<Chip> ChipsAt(DateTimeOffset now)
        {
            var chips = new List<Chip>();
            void Add(string text, string glyph, LookRole role = LookRole.Quiet) => chips.Add(new(text, glyph, role));
            var lead = Attention.LeadOf(pr);
            if (lead is not null)
                Add(lead.Text, Glyphs.Of(lead.Symbol), lead.Tone == Attention.Tone.Neutral ? LookRole.Of(pr) == LookRole.Waiting ? LookRole.Waiting : LookRole.Quiet : lead.Tone.Role);
            if (pr.Answered == true) Add("Answered", Glyphs.Check, LookRole.Ready);
            if (Attention.ReminderDue(pr)) Add("Reminder", Glyphs.Clock, LookRole.Turn);
            else if (pr.RemindAt is { } at) Add("Remind " + Remind.Label(at, now), Glyphs.Clock);
            if (pr.State == PRState.Open && pr.IsDraft && Attention.BucketOf(pr) != Bucket.Draft) Add("Draft", Glyphs.Edit);
            if (pr.State == PRState.Open && lead?.Text.StartsWith("CI", StringComparison.Ordinal) != true)  // the status chip may already be about CI
            {
                if (pr.Ci == CIState.Success) Add("CI passed", Glyphs.Passed, LookRole.Ready);
                else if (pr.Ci == CIState.Failure) Add("CI failed", Glyphs.Failed, LookRole.Fix);
                else if (pr.Ci == CIState.Pending) Add("CI running", Glyphs.Refresh, LookRole.Waiting);
            }
            if (pr.Muted) Add("Muted", Glyphs.BellOff);
            return chips.ToValueList();
        }

        /// <summary>The lists' pills: the chips, and for an item that needs me with no status of its own, why ("Mentioned"). (Swift's `pills(counting:)`.)</summary>
        internal ValueList<Chip> PillsAt(IReadOnlySet<NeedReason> counting, DateTimeOffset now)
        {
            var pills = pr.ChipsAt(now);
            var role = LookRole.Of(pr, counting);
            if (!role.NeedsYou || Attention.NeedReasonOf(pr, counting) is not { } reason) return pills;
            if (Attention.LeadOf(pr) is { } lead)
            {
                if (pills.FindIndex(x => x.Text == lead.Text) is >= 0 and var i && pills[i].Role == LookRole.Quiet) pills = pills.SetItem(i, pills[i] with { Role = role });
            }
            else if (!(reason == NeedReason.Reminder && Attention.ReminderDue(pr)))  // "Reminder" is there already
                pills = pills.Insert(0, new(reason == NeedReason.WaitingReply ? "Reply needed" : reason.PanelTitle, reason.Look.Glyph, role));
            return pills.Select(x => x with { Text = x.Text.Replace(" since your review", "", StringComparison.Ordinal) }).ToValueList();
        }

        /// <summary>A status in fewer words, for a row that shares its line with the agent's button; each form shorter than the one before.</summary>
        internal static ValueList<string> Shorter(string status)
        {
            if (status.StartsWith("Requested from ", StringComparison.Ordinal))
                return new[] { status.Replace("Requested from team ", "Team ", StringComparison.Ordinal), "Team" }.Where(x => x != status).ToValueList();
            var what = status.Split(" by @")[0];  // who asked is in the row's details
            var bare = new[] { " · ", ": ", " requested" }.Aggregate(what, (text, mark) => text.Split(mark)[0]);
            return new[] { what, bare }.Where(x => x != status).Distinct().ToValueList();
        }

        /// <summary>The last event's line, unless a pill or the title's age says the same ("CI failed", "carol requested your review").</summary>
        internal string? NewsBeside(IReadOnlyList<Chip> pills)
        {
            if (pr.Events.Count == 0) return null;
            var last = pr.Events[^1];
            var said = last.Kind switch
            {
                EventKind.ReviewRequested or EventKind.ReviewChangesRequested => $"requested by @{last.Actor}",
                EventKind.CiPassed or EventKind.CiFailed => "CI ",
                EventKind.Conflicts => "Conflicts",
                EventKind.ReadyToMerge => "Ready to merge",
                EventKind.Mentioned => NeedReason.Mentioned.PanelTitle,
                EventKind.Assigned => NeedReason.Assigned.PanelTitle,
                EventKind.Reminder => "Reminder",
                EventKind.IssueOpened => "New issue by",
                EventKind.DiscussionOpened => "New discussion by",
                EventKind.PullOpened => "New pull request by",
                EventKind.NewCommits => "Re-review",
                _ => null,
            };
            return said is not null && pills.Any(x => x.Text.Contains(said, StringComparison.Ordinal)) ? null : last.Line;
        }
    }
}
