namespace PullPing;

/// <summary>`Roomy`: a title of two lines and a line of pills. `Dense`, for long lists: one line each. `Slim`: what needs nothing.</summary>
internal enum RowSize { Roomy, Dense, Slim }

/// <summary>The quiet button that takes a card off the list: "Dismiss", "No Reply Needed", or the way back, "Bring Back" (`Back`).</summary>
internal sealed record DismissStep(string Title, string Tip, bool Back, Act Run)
{
    internal string Glyph => Back ? Glyphs.Undo : Glyphs.Check;
}

/// <summary>One item in a list. Equal when nothing on the row changed.</summary>
internal sealed record RowContent(string Id, string Title, LookRole Role, LookKind Kind)
{
    /// <summary>A dot on the tile.</summary>
    internal bool Unread { get; init; }
    /// <summary>It needs me: a bold title.</summary>
    internal bool Strong { get; init; }
    /// <summary>Muted: a grey title.</summary>
    internal bool Dimmed { get; init; }
    /// <summary>The status is `Filled` while the item needs me.</summary>
    internal ValueList<Chip> Pills { get; init; } = [];
    /// <summary>The pill that keeps its words on a one-line row (an index in `Pills`); null without pills.</summary>
    internal int? Status { get; init; }
    /// <summary>Under the title, after the kind's word. "octo-org/widgets" gives way first (`ShortPlace`); "#125" and "Work" stay; the news goes first.</summary>
    internal string Place { get; init; } = "";
    internal string ShortPlace { get; init; } = "";
    internal string Tag { get; init; } = "";
    internal string? Owner { get; init; }
    internal string? News { get; init; }
    /// <summary>"5m"; "" without an event.</summary>
    internal string Age { get; init; } = "";
    /// <summary>The whole row for a screen reader.</summary>
    internal string Spoken { get; init; } = "";
    internal RowSize Size { get; init; }
    /// <summary>The list's first row says what to do: "First: Review it".</summary>
    internal string? Step { get; init; }
    internal AgentStep? Agent { get; init; }
    internal DismissStep? Dismiss { get; init; }

    /// <summary>"Pull request · octo-org/widgets #125 · Work · alice approved".</summary>
    internal string PlaceLine => string.Join(" · ", new[] { Kind.Word, $"{Place} {Tag}", Owner, News }.Where(x => !string.IsNullOrEmpty(x)));
    /// <summary>The tile's tooltip.</summary>
    internal string TileTip => $"{Kind.Word}: {char.ToLowerInvariant(Role.ItemSentence[0])}{Role.ItemSentence[1..]}{(Unread ? ". Dot: something new" : "")}";
}

/// <summary>One item in the lists: tile (what kind it is), title, where and when, pills (why it needs me).</summary>
internal static class LookRow
{
    /// <summary>Over this many items a list is dense. (The library's `pdDenseAbove`.)</summary>
    internal const int DenseAbove = 12;

    /// <summary>What needs me, or is unread, gets the room; the rest is one slim line and a half.</summary>
    internal static RowSize Size(TrackedPR pr, int count, IReadOnlySet<NeedReason> counting) =>
        !LookRole.Of(pr, counting).NeedsYou && !Attention.IsAttention(pr) ? RowSize.Slim : count > DenseAbove ? RowSize.Dense : RowSize.Roomy;

    /// <param name="account">"Work", only when the list mixes accounts.</param>
    /// <param name="counting">Settings, System Tray: the reasons that count.</param>
    internal static RowContent Content(TrackedPR pr, string? account, IReadOnlySet<NeedReason> counting, DateTimeOffset now)
    {
        var pills = pr.PillsAt(counting, now);
        var role = LookRole.Of(pr, counting);
        var lead = Attention.LeadOf(pr)?.Text;
        var status = pills.FindIndex(x => x.Text == lead);
        if (status < 0) status = pills.FindIndex(x => x.Role != LookRole.Quiet);
        if (status < 0) status = 0;
        return new(pr.Id, pr.Title, role, pr.Kind)
        {
            Unread = Attention.Unread(pr) > 0,
            Strong = Attention.IsAttention(pr),
            Dimmed = pr.Muted,
            // A passed check is one small sign, so the pills stay on one line; a failed or running one keeps its words.
            Pills = pills.Select((x, i) => x with { Shorter = TrackedPR.Shorter(x.Text), IconOnly = x.Text == "CI passed", Filled = i == status && role.NeedsYou && x.Role == role }).ToValueList(),
            Status = pills.Count == 0 ? null : status,
            Place = pr.Repo,
            ShortPlace = pr.Repo.Split('/')[^1],
            Tag = $"#{pr.Number}",
            Owner = account,
            News = pr.NewsBeside(pills),
            Age = pr.Events.Count > 0 ? Ages.ShortAge(pr.Events[^1].At, now) : "",
            Spoken = Spoken(pr, account, counting, now),
        };
    }

    /// <summary>"Pull request, New, Fix flaky test, octo-org/widgets number 128, Work, Changes requested by @carol, CI failed, 2 min ago".</summary>
    internal static string Spoken(TrackedPR pr, string? account, IReadOnlySet<NeedReason> counting, DateTimeOffset now) =>
        string.Join(", ", new[] { pr.Kind.Word, Attention.Unread(pr) > 0 ? "New" : null, pr.Title, $"{pr.Repo} number {pr.Number}", account }
            .Concat(pr.PillsAt(counting, now).Select(x => x.Text)).Append(pr.Events.Count > 0 ? $"{pr.Events[^1].Line}, {Ages.RelativeAge(pr.Events[^1].At, now)}" : null).OfType<string>());
}

/// <summary>An opened row: the next step and the usual clicks first, then the facts. Everything else stays in the row's right-click menu.</summary>
internal sealed record RowDetails(string Id, string? Step, AgentStep? Agent, ValueList<Fact> Facts, string ReadTitle, string ReadTip, string RemindTip)
{
    internal const string OpenTip = "Open in the browser (Enter)", WindowTip = "Show in the main window (Ctrl+Enter)";

    internal static RowDetails Of(Store store, TrackedPR pr)
    {
        var agent = store.AgentStepOf(pr);
        var counting = store.Settings.BadgeReasons;
        var keys = store.Settings.SingleKeyShortcuts;
        var lines = store.DelayedOn(pr.Id).Select(x => x.Text).Where(x => x != agent?.Line).Select(x => x + ".").ToList();
        // More about its agent than the line above the buttons says: what else waits to run, and the linked session.
        if (store.AgentButtons(pr, [], [], store.Now).Waiting is { } waiting) lines.Add(waiting + ".");
        if (store.LinkFor(pr) is { } link) lines.Add($"A {link.Agent.Title} session is linked to it.");
        return new(pr.Id, LookText.Step(pr, counting), agent, LookText.Details(pr, counting, store.AccountOf(pr.AccountID)?.Login, lines, store.Now), store.ReadTitle([pr.Id]),
            (Attention.Unread(pr) > 0 ? "Mark as read: it leaves the list unless it still needs you" : "Mark as unread: it counts as new again") + (keys ? " (U)" : ""),
            "Bring it back at a time you pick" + (keys ? " (R)" : ""));
    }
}
