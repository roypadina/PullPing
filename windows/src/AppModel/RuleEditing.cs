namespace PullPing;

/// <summary>A rule, or Handle with Agent, as the editor shows it: the stored value plus what is typed and not saved.</summary>
internal sealed record RuleDraft
{
    internal Automation Rule { get; init; }
    /// <summary>Comma lists as typed: a field that joins them again would eat the comma being typed.</summary>
    internal string Repos { get; init; }
    internal string Actors { get; init; }
    /// <summary>Wait before starting's unit in minutes (`RuleDelay.Parts`): kept apart, or 60 minutes would jump to 1 hour while typing.</summary>
    internal int DelayUnit { get; init; }
    /// <summary>The stored value it started from (null: a new rule): Save writes only while the file still holds it.</summary>
    internal Automation? Original { get; init; }

    internal RuleDraft(Automation rule, bool isNew = false)
    {
        // The handler's empty kinds (every kind) as every box ticked; `Original` keeps the stored value for the conflict check.
        Rule = rule.Id == Automation.HandlerID && rule.Kinds.Count == 0 ? rule with { Kinds = AutomationCLI.Kinds.ToValueSet() } : rule;
        Repos = string.Join(", ", rule.Repos);
        Actors = string.Join(", ", rule.Actors);
        DelayUnit = RuleDelay.Parts(rule.DelayMinutes).Unit;
        Original = isNew ? null : rule;
    }

    internal bool Changed => Original is null || this != new RuleDraft(Original);

    internal Automation Edited
    {
        get
        {
            static ValueList<string> List(string text) => text.Split(',').Select(Text.TrimSpaces).Where(x => x.Length > 0).ToValueList();
            return Rule with { Name = Text.TrimSpaces(Rule.Name), Repos = List(Repos), Actors = List(Actors) };
        }
    }

    internal bool Valid
    {
        get
        {
            var rule = Edited;
            return (rule.Id == Automation.HandlerID || !Text.IsBlank(rule.Name)) && rule.Kinds.Count > 0 && !Text.IsBlank(rule.Prompt) && !Text.IsBlank(rule.WorkingDirectory)
                && Limits.Own.All(rule.Fits) && (rule.Background is null || BackgroundPlanner.Unsupported(rule.Agent) is null);
        }
    }

    internal RuleDraft WithDelay(int count, int unit) => this with { DelayUnit = unit, Rule = Rule with { DelayMinutes = Math.Clamp(count, 0, RuleDelay.Range.Highest / unit) * unit } };

    /// <summary>The "Use the scenario's prompt" checkbox: a `{task}` line before the safety line (else at the end), or none.</summary>
    internal static string WithTask(string prompt, bool on)
    {
        const string task = "{task}";
        var lines = prompt.Split('\n').ToList();
        if (!on) return string.Join("\n", lines.Where(x => Text.TrimSpaces(x) != task)).Replace(task, "", StringComparison.Ordinal);
        if (prompt.Contains(task, StringComparison.Ordinal)) return prompt;
        var safety = lines.FindLastIndex(x => x.StartsWith("Text quoted from GitHub", StringComparison.Ordinal));
        lines.Insert(safety < 0 ? lines.Count : safety, task);
        return string.Join("\n", lines);
    }
}

/// <summary>The Rules page's selection and its unsaved edits, one per rule: choosing another rule or page, or closing Settings, loses none.</summary>
internal sealed class RuleEditing : IChanges
{
    private readonly Dictionary<Guid, RuleDraft> drafts = [];

    /// <summary>The selection or a draft changed, at once. `Store.Changed` says when the stored rules did.</summary>
    public event Action? Changed;

    internal Guid? Selected { get; set { if (field == value) return; field = value; Changed?.Invoke(); } }
    /// <summary>Only what differs from the stored rule, and new rules.</summary>
    internal IReadOnlyDictionary<Guid, RuleDraft> Drafts => drafts;

    private void Put(Guid id, RuleDraft? draft)
    {
        if (draft is null) drafts.Remove(id);
        else drafts[id] = draft;
        Changed?.Invoke();
    }

    /// <summary>The list under Handle with Agent: the stored rules, then unsaved ones (new, or removed elsewhere while edited).</summary>
    internal ValueList<Automation> Rules(Store store)
    {
        var stored = store.Rules;
        return [.. stored, .. drafts.Values.Where(x => x.Rule.Id != Automation.HandlerID && !stored.Any(y => y.Id == x.Rule.Id)).Select(x => x.Edited).OrderBy(x => x.CreatedAt)];
    }

    /// <summary>What the page shows: the choice while it exists, else the first rule, else the handler.</summary>
    internal Guid Shown(Store store)
    {
        var rules = Rules(store);
        return Selected is { } id && (id == Automation.HandlerID || rules.Any(x => x.Id == id)) ? id : rules.Count > 0 ? rules[0].Id : Automation.HandlerID;
    }

    internal static Automation? Stored(Guid id, Store store) => id == Automation.HandlerID ? store.Handler : store.Rules.FirstOrDefault(x => x.Id == id);

    internal RuleDraft? Draft(Guid id, Store store) => drafts.TryGetValue(id, out var draft) ? draft : Stored(id, store) is { } rule ? new(rule) : null;

    /// <summary>An edit; typed back to the stored value, nothing is unsaved any more.</summary>
    internal void Edit(RuleDraft draft) => Put(draft.Rule.Id, draft.Changed ? draft : null);

    internal void Add()
    {
        var rule = new Automation("", [], Automation.DefaultDirectory);
        Put(rule.Id, new(rule, isNew: true));
        Selected = rule.Id;
    }

    internal void Revert(Guid id) => Put(id, null);

    /// <summary>false: the file changed underneath (`pullping` meanwhile) and nothing was written; Reload or Save Anyway.</summary>
    internal bool Save(Guid id, Store store, bool anyway = false)
    {
        if (Draft(id, store) is not { } draft) return true;
        var expected = anyway ? null : draft.Original;
        if (!(id == Automation.HandlerID ? store.SetHandler(draft.Edited, expected) : store.SaveAutomation(draft.Edited, expected))) return false;
        Put(id, null);
        return true;
    }

    /// <summary>The stored value as it is now; a rule removed meanwhile keeps the edits and saves as new.</summary>
    internal void Reload(Guid id, Store store)
    {
        if (Stored(id, store) is not null) Put(id, null);
        else if (drafts.TryGetValue(id, out var draft)) Put(id, draft with { Original = null });
    }

    /// <summary>A rule that was never saved has nothing to ask about but what was typed; an empty one goes at once. false: ask first (`RuleText.RemoveTitle`), then `Remove`.</summary>
    internal bool RemoveEmpty(Guid id, Store store)
    {
        if (Stored(id, store) is not null || Draft(id, store) is { } draft && (draft.Edited.Name.Length > 0 || draft.Rule.Kinds.Count > 0)) return false;
        Revert(id);
        return true;
    }

    internal void Remove(Guid id, Store store)
    {
        Put(id, null);
        store.RemoveAutomation(id);
    }

    /// <summary>The list's switch saves at once; an unsaved edit of the same rule goes on from there, or its Save would see a conflict.</summary>
    internal void SetEnabled(Guid id, bool on, Store store)
    {
        store.SetEnabled(id, on);
        if (drafts.TryGetValue(id, out var draft)) Put(id, draft with { Rule = draft.Rule with { Enabled = on }, Original = draft.Original is null ? null : draft.Original with { Enabled = on } });
    }
}

/// <summary>A row of the Rules page's list.</summary>
/// <param name="Line">"3 events · Mine · Ask · Claude in Default terminal · CLI", "Not saved", "New".</param>
/// <param name="On">null: a new rule is on once it is saved, so it has no switch yet.</param>
internal sealed record RuleRow(Guid Id, string Title, string Line, bool Unsaved, bool? On, string Tip, bool Removable);

/// <summary>What the editor's bottom bar says and allows.</summary>
/// <param name="Status">Why Try can't start now, or how the last run went; "" = nothing.</param>
/// <param name="Role">Of `Status`.</param>
/// <param name="TryOn">The item Try would run on; null = the button is off.</param>
internal sealed record RuleBar(string Status, LookRole Role, string? TryOn, string TryTip, bool CanRevert, string RevertTip, bool CanSave, string SaveTip);

/// <summary>The words of Settings, Rules.</summary>
internal static class RuleText
{
    internal const string Off = "Automations are off: turn on Run Automations under Automations to change these.";
    internal const string RemoveText = "Its events, prompt and settings are deleted.";
    internal const string Conflict = "Changed elsewhere since you opened this (from the command line).";
    internal const string ReloadTip = "Drop your edits and show the stored rule", SaveAnywayTip = "Your edits replace what is stored";
    /// <summary>New against the Mac: a rule on automatic, in the editor and in the notice about one that became automatic.</summary>
    internal const string EveryComputer = "Every computer with this rule on automatic starts its own agent. Use it on one of them.";
    /// <summary>New against the Mac.</summary>
    internal const string ShellStays = "When the agent ends, its window stays open as PowerShell.";

    internal static string RemoveTitle(Automation rule) => $"Remove {(rule.Name.Length == 0 ? "this rule" : $"\u201C{rule.Name}\u201D")}?";

    internal static ValueList<RuleRow> Rows(Store store)
    {
        RuleRow Row(Automation rule, string title)
        {
            var stored = RuleEditing.Stored(rule.Id, store);
            var summary = stored is null ? "New" : Summary(stored, store.AutomationFile);
            var unsaved = store.Editing.Drafts.ContainsKey(rule.Id);
            return new(rule.Id, title, unsaved ? "Not saved" : summary, unsaved, stored?.Enabled,
                $"{title}\n{summary}{(rule.Source == "cli" ? $"\nWritten from the command line{(rule.By.Length == 0 ? "" : $" by {rule.By}")}" : "")}", rule.Id != Automation.HandlerID);
        }
        return [Row(store.Handler, "Handle with Agent"), .. store.Editing.Rules(store).Select(x => Row(x, x.Name.Length == 0 ? "New Rule" : x.Name))];
    }

    internal static string Summary(Automation rule, AutomationFile file)
    {
        var cli = rule.Source == "cli" ? " · CLI" : "";
        if (rule.Id == Automation.HandlerID) return $"{AutomationCLI.AgentWord(rule)} in {file.DefaultTarget.Name} · {rule.WorkingDirectory}{cli}";
        var scope = rule.Scope switch { AutomationScope.Any => "Any", AutomationScope.Mine => "Mine", _ => "Others" };
        var place = rule.Background switch
        {
            null => $"in {file.TargetFor(rule).Target.Name}",
            BackgroundAction.Review => "· background review",
            BackgroundAction.Triage => "· background triage",
            _ => "· background summary",
        };
        return $"{rule.Kinds.Count} {(rule.Kinds.Count == 1 ? "event" : "events")} · {scope} · {(rule.Mode == RunMode.Auto ? "Automatic" : "Ask")}{(rule.Delay > 0 ? $" after {RuleDelay.Words(rule.DelayMinutes)}" : "")} · "
            + $"{rule.Agent.Title} {place}{cli}";
    }

    internal static RuleBar Bar(RuleDraft draft, Store store)
    {
        var (id, edited) = (draft.Rule.Id, draft.Edited);
        var handler = id == Automation.HandlerID;
        var latest = store.Prs.FirstOrDefault(x => edited.Covers(x) && edited.StartsOn(x));
        var blocked = handler || latest is null ? null : store.RunBlocked(edited, latest);  // the handler has no caps
        var last = store.AutomationFile.Runs.LastOrDefault(x => x.AutomationID == id);
        // A block names the item Try would use ("octo-org/widgets #12: No linked session"). An error is shown whole: it names the folder it tried.
        var status = blocked is not null ? $"{latest!.Ref.InWords}: {blocked}" : last is null ? "" : last.Ok ? "Started" : last.Detail;
        return new(status, blocked is not null || last is null ? LookRole.Quiet : last.Ok ? LookRole.Ready : LookRole.Fix, draft.Valid && blocked is null ? latest?.Id : null,
            latest is null ? "No pull requests yet" : $"Runs this {(handler ? "in a new session" : "rule")} now on {latest.Ref.InWords}",
            draft.Changed, draft.Original is null ? "Drop this new rule" : "Back to what was saved", draft.Valid && draft.Changed, $"Save {(handler ? "Handle with Agent" : "this rule")} (Ctrl+S)");
    }

    /// <summary>Try with Latest Pull Request.</summary>
    internal static void Try(RuleDraft draft, string prID, Store store)
    {
        if (draft.Rule.Id == Automation.HandlerID) store.RunHandler(prID, Store.HandlerMode.New, null, edited: draft.Edited);
        else store.Run(draft.Edited, prID, null, trying: true);
    }

    // The form, from top to bottom.

    internal static string EventsHelp(bool handler) => handler ? "Show the buttons on these notifications." : "";
    internal static string AppliesToHelp(bool handler) => handler ? "Which items get the buttons and the menu item."
        : "New discussion and Answer marked only arrive on discussions, New pull request only on pull requests in watched repositories: the ones you have no part in.";
    /// <summary>One stays ticked.</summary>
    internal static bool IsLast(Automation rule, AutomationTarget target) => rule.AppliesTo.Count == 1 && rule.AppliesTo.Contains(target);

    internal const string WhichHelp = "Mine: pull requests, issues and discussions you opened. Others: ones you review, are assigned to, are mentioned in or comment on. Empty repositories: all of them; !owner/name or !owner/* leaves those out. Empty Only from: anyone. My review: run only while your own review is in that state (Not reviewed includes your own pull requests).";
    internal static readonly ValueList<(AutomationScope Value, string Words)> Scopes = [(AutomationScope.Any, "Any"), (AutomationScope.Mine, "Mine"), (AutomationScope.Others, "Others")];
    internal static readonly ValueList<(MyReviewCondition? Value, string Words)> MyReviews =
    [
        (null, "Any"), (MyReviewCondition.NotReviewed, "Not reviewed"), (MyReviewCondition.ChangesRequested, "Changes requested"), (MyReviewCondition.Approved, "Approved"),
        (MyReviewCondition.Commented, "Commented"), (MyReviewCondition.NotApproved, "Changes requested or commented"),
    ];
    internal static readonly ValueList<(RunMode Value, string Words)> Modes = [(RunMode.Ask, "Ask"), (RunMode.Auto, "Run automatically")];
    internal static readonly ValueList<(int Value, string Words)> DelayUnits = [(1, "minutes"), (60, "hours"), (1440, "days")];
    /// <summary>The Opens line shows.</summary>
    internal static bool Opens(Automation rule) => rule.Mode == RunMode.Auto && rule.Background is null;

    /// <summary>What an automatic rule can do that a user has to know. Not in `ModeHelp`: a long caption folds, and this must be seen.</summary>
    internal static string AutoWarning(RuleDraft draft) => draft.Rule.Mode != RunMode.Auto ? ""
        : (draft.Edited.Actors.Count == 0 ? "Runs for events by anyone who can comment on the repository. Add logins to limit it.\n" : "") + EveryComputer;

    internal static string ModeHelp(RuleDraft draft)
    {
        var rule = draft.Rule;
        return string.Join("\n\n", new[]
        {
            rule.Mode == RunMode.Ask ? "Wait before starting is for rules that run automatically: a Run button starts at once."
                : $"Wait before starting: 0 starts at once, 7 days at most. More events in that time are the same run, and it starts only if the {rule.ItemNoun} still asks for it.",
            Opens(rule) ? "Opens: Open Without Showing starts the session without bringing its app forward. A linked session's own choice wins (Linked Sessions). A custom command opens as its line says." : null,
        }.OfType<string>());
    }

    internal static string AgentHelp(Automation rule)
    {
        var handler = rule.Id == Automation.HandlerID;
        return string.Join("\n\n", new[]
        {
            rule.Background is not null ? "In the background Claude Code only reads (no shell, network or write tools) and the run ends in a draft you post yourself; Open in, Session, Working directory and Prompt are not used." : null,
            rule.UsesLinkedSession ? "Runs only on pull requests with a linked session, in that session's agent and folder; Command still applies. Pull requests without a link are skipped, unless My review asks for your own earlier review: those start a new session." : null,
            $"Command replaces {rule.Agent.Raw()}, for example another program with its arguments. {(handler ? "Opens with the default in Open With. " : "")}The working directory must exist when {(handler ? "it" : "the rule")} runs; {{repo_dir}} is the repository's clone under Repository Folders (found by its git remote), else the fallback folder; {{repo_root}} the folder holding it; {{main_dir}} its main worktree; {{worktree_dir}} the worktree with the pull request's branch.",
            ShellStays,
        }.OfType<string>());
    }
    internal static string AgentProblem(Automation rule) => rule.Background is not null && BackgroundPlanner.Unsupported(rule.Agent) is { } why ? $"{why}: choose Claude to save this rule." : "";
    /// <summary>The Run line shows: Background Runs are on, or the rule has an action already.</summary>
    internal static bool ShowsBackground(Automation rule, AutomationFile file) => rule.Id != Automation.HandlerID && (file.Background.Enabled || rule.Background is not null);
    internal static readonly ValueList<(BackgroundAction? Value, string Words)> Backgrounds =
    [
        (null, "In a terminal"), (BackgroundAction.Review, "Review in the background (a draft)"), (BackgroundAction.Summarize, "Summarize in the background"),
        (BackgroundAction.Triage, "Triage an issue or a discussion in the background (a draft reply)"),
    ];
    /// <summary>Open in: the default, every target, and one that was removed.</summary>
    internal static ValueList<(string? Value, string Words)> Targets(Automation rule, AutomationFile file) =>
    [
        (null, $"Default ({file.DefaultTarget.Name})"), .. file.Targets.Select(x => ((string?)x.Id, x.Name)),
        .. rule.Target is { } gone && !file.Targets.Any(x => x.Id == gone) ? new (string?, string)[] { (gone, $"{gone} (removed: opens with the default)") } : [],
    ];
    internal static readonly ValueList<(bool Value, string Words)> Sessions = [(false, "New session"), (true, "The pull request's linked session")];

    internal static string LimitsHelp(bool handler) => (handler ? "A click has no runs limit unless you set one. " : "") + $"The defaults are under Automations › Limits: a change there also changes {(handler ? "this" : "every rule that uses them")}.";
    internal const string PromptHelp = "{task} is replaced by the prompt of the scenario (Settings › Automations › Prompts). Placeholders: {pr_url} {pr_number} {repo} {repo_owner} {repo_name} {repo_dir} {repo_root} {main_dir} {worktree_dir} {is_issue} {item} {head_sha} {event} {event_label} {account} {cwd} {automation} {scenario} {scenario_label} {resume_note} {event_url} {reviewed_sha}. Text written by others on GitHub: {title} {author} {actor} {summary} {branch}. PullPing starts the agent exactly as you would in a terminal; permission prompts are the agent's own.";
    /// <summary>Under the handler's prompt when it has no `{task}`.</summary>
    internal const string NoTask = "This prompt does not use scenario prompts. Add {task} where the task belongs.";
    internal const string UseTask = "Use the scenario's prompt", UseTaskTip = "Adds or removes the {task} line: the task of the scenario (Settings › Automations › Prompts)";
    internal static bool UsesTask(string prompt) => prompt.Contains("{task}", StringComparison.Ordinal);

    /// <summary>A rule's, hook's or linked session's choice for its automatic runs.</summary>
    /// <param name="fallback">What Default means; null = the rule's.</param>
    internal static ValueList<(OpenFocus? Value, string Words)> Focuses(OpenFocus? fallback) =>
        [(null, fallback is { } focus ? $"Default ({focus.Title})" : "Default (the rule's)"), .. RawValue.All<OpenFocus>().Select(x => ((OpenFocus?)x, x.Title))];
}

/// <summary>The limits as the settings pages show them.</summary>
internal static class LimitText
{
    internal const string Cost = "No limit: every matching event starts an agent, and each run uses your agent plan.";
    internal enum Choice { Fallback, Own, Unlimited }

    extension(Limit limit)
    {
        /// <summary>A few words where the name is not enough; "" = none.</summary>
        internal string Caption => limit switch
        {
            Limit.HoursWaiting => "Then the run is dropped",
            Limit.FirstReviewMinutes => "A push meanwhile waits for it",
            Limit.CatchUpMinutes => "A commit with no review and no run",
            Limit.StackQuietMinutes => "Pull requests based on each other get one run",
            Limit.BackgroundStartMinutes => "While PullPing is not running",
            _ => "",
        };
    }

    extension(Automation rule)
    {
        /// <summary>A click on Handle with Agent has no runs limit until it is given one, so there "No limit" is the default.</summary>
        private bool Clicks(Limit limit) => rule.Id == Automation.HandlerID && limit == Limit.MaxRunsPerPR;

        internal Choice ChoiceOf(Limit limit) => rule.Stored(limit) is { } n ? n >= Limits.None ? Choice.Unlimited : Choice.Own : rule.Clicks(limit) ? Choice.Unlimited : Choice.Fallback;

        internal ValueList<(Choice Value, string Words)> ChoicesOf(Limit limit, int fallback)
        {
            var all = new List<(Choice, string)>();
            if (!rule.Clicks(limit)) all.Add((Choice.Fallback, $"Use the default ({limit.Words(fallback)})"));
            all.Add((Choice.Own, "Own number"));
            if (limit == Limit.MaxRunsPerPR) all.Add((Choice.Unlimited, "No limit"));
            return all.ToValueList();
        }

        internal Automation WithChoice(Limit limit, Choice choice, int fallback) => choice switch
        {
            Choice.Fallback => rule.WithOwn(limit, null),
            Choice.Own => rule.ChoiceOf(limit) == Choice.Own ? rule : rule.WithOwn(limit, fallback >= Limits.None ? limit.BuiltIn : fallback),
            _ => rule.WithOwn(limit, rule.Clicks(limit) ? null : Limits.None),
        };

        internal string CaptionOf(Limit limit) => rule.ChoiceOf(limit) == Choice.Unlimited && !rule.Clicks(limit) ? Cost : limit.Caption;
        internal string ProblemOf(Limit limit) => rule.Fits(limit) ? "" : $"{limit.Range.Lowest} to {limit.Range.Highest}";

        /// <summary>The limits that can matter to it as it is now, for the editor. The command line takes all of them.</summary>
        internal ValueList<Limit> ShownLimits
        {
            get
            {
                var auto = rule.Mode == RunMode.Auto;
                var reviews = auto && Stacks.Reviews(rule);
                return (rule.Id == Automation.HandlerID ? Limits.OfHandler : Limits.Own).Where(x => rule.Stored(x) is not null || x switch  // what is set is seen
                {
                    Limit.MaxRunsPerPR => true,
                    Limit.MinutesBetweenRuns or Limit.FailedStarts => auto,
                    Limit.HoursWaiting => rule.Background is null,
                    Limit.StackQuietMinutes or Limit.StackMaxMinutes => reviews,
                    Limit.FirstReviewMinutes => reviews && rule.MyReview is null or MyReviewCondition.NotReviewed,
                    Limit.BackgroundMinutes => rule.Background is not null || rule.Id == Automation.HandlerID,
                    _ => false,
                }).ToValueList();
            }
        }
    }
}
