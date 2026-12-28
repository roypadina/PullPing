namespace PullPing;

/// <summary>Rules, the handler, linked sessions and folders as the screens read and change them: Swift's `Store` 1380 to 1470, 1543, 1812 to 1830.</summary>
internal sealed partial class Store
{
    /// <summary>Settings, Automations, Run Automations; in automations.json, so `pullping automations on|off` reaches it.</summary>
    internal bool AutomationsEnabled => AutomationFile.Enabled;
    internal void SetAutomationsEnabled(bool on) => MutateAutomationFile(x => x.Enabled = on);

    internal ValueList<Automation> Rules => AutomationFile.Automations.RemoveAll(x => x.IsHook);
    internal ValueList<Automation> Hooks => AutomationFile.Automations.RemoveAll(x => !x.IsHook);
    /// <summary>The item's Run Automation menu: rules that fit it plus its hooks. (Swift's `automations(for:)`.)</summary>
    internal ValueList<Automation> AutomationsFor(TrackedPR pr) => AutomationMatcher.Applicable(AutomationFile.Automations, pr, AutomationFile.Sessions);
    /// <summary>Why a run by hand can't start now (not for this kind of item, no linked session, or its runs on this item are used up), or null.</summary>
    internal string? RunBlocked(Automation automation, TrackedPR pr)
    {
        if (automation.Refusal(pr) is { } reason) return reason;
        if (automation.UsesLinkedSession && !automation.StartsNewWithoutLink && LinkFor(pr) is null) return "No linked session";
        // The editor's copy may be new, or from before the default changed.
        return AutomationMatcher.Blocked(automation with { Defaults = AutomationFile.Limits ?? [] }, pr.Id, "manual:", AutomationFile.Runs, Now, manual: true);
    }

    internal Automation Handler => AutomationFile.Handler;
    /// <summary>The handler's buttons and menu items show only with Run Automations on.</summary>
    internal bool HandlerShown => AutomationFile.Enabled && Handler.Enabled;
    /// <summary>And only on the kinds of item it applies to.</summary>
    internal bool HandlerShownFor(TrackedPR pr) => HandlerShown && Handler.Covers(pr);
    internal ValueList<SessionLink> Links => AutomationFile.Sessions.OrderByDescending(x => x.SetAt).ToValueList();
    internal SessionLink? LinkFor(TrackedPR pr) => AutomationFile.LinkFor(pr.Ref);
    internal void RemoveLink(SessionLink link) => MutateAutomationFile(x => x.Sessions = x.Sessions.RemoveAll(y => y.Pr.Matches(link.Pr)));

    /// <summary>
    /// The editor's Save. `expecting` (the value the editor opened with) must still be the stored one, else nothing is written and false comes back: changed from the
    /// command line meanwhile. null = no check (a new rule, Save Anyway).
    /// </summary>
    internal bool SetHandler(Automation handler, Automation? expecting = null)
    {
        var saved = Clicked(file =>
        {
            if (expecting is not null && !Same(file.Handler, expecting)) return false;
            file.Handler = handler with { Source = "ui" };
            return true;
        });
        Reload();
        return saved;
    }

    /// <summary>The rule editor's Save; `expecting` as in `SetHandler`.</summary>
    internal bool SaveAutomation(Automation automation, Automation? expecting = null)
    {
        automation = automation with { Source = "ui" };  // last writer; the command line sets "cli"
        var saved = Clicked(file =>
        {
            var i = file.Automations.FindIndex(x => x.Id == automation.Id);
            if (expecting is not null && !Same(i < 0 ? null : file.Automations[i], expecting)) return false;
            file.Automations = i < 0 ? file.Automations.Add(automation) : file.Automations.SetItem(i, automation);
            return true;
        });
        Reload();
        return saved;
    }

    /// <summary>
    /// Equal but for provenance and the auto-run notice: what a conflict check compares. The launcher and the custom command mirror the target: a change of the
    /// default is no edit of this automation.
    /// </summary>
    private static bool Same(Automation? a, Automation? b)
    {
        static Automation? Plain(Automation? x) => x is null ? null : x with { Source = "", By = "", AutoNoticeAt = null, Launcher = Launcher.Default, CustomCommand = "" };
        return Plain(a) == Plain(b);
    }

    internal void RemoveAutomation(Guid id) => MutateAutomationFile(x => x.Automations = x.Automations.RemoveAll(y => y.Id == id));

    /// <summary>One switch, changed on the stored value (a rule's Enabled, Handle with Agent): a copy held by a row would undo edits of the command line.</summary>
    internal void SetEnabled(Guid id, bool on) => MutateAutomationFile(file =>
    {
        if (id == Automation.HandlerID) file.Handler = file.Handler with { Enabled = on, Source = "ui" };
        else file.Automations = file.Automations.Select(x => x.Id == id ? x with { Enabled = on, Source = "ui" } : x).ToValueList();
    });

    /// <summary>Settings, Automations: changed on the stored value.</summary>
    internal void MutateAutomationFile(Action<AutomationFile> body)
    {
        Clicked(file => { body(file); return true; });
        Reload();
    }

    /// <summary>What a click saves waits longer for the rule file than the clock's work does; after that the app says that it was not saved.</summary>
    private T Clicked<T>(Func<AutomationFile, T> body)
    {
        for (var tries = 0; ; tries++)
        {
            try { return AutomationStore.Mutate(body); }
            catch (TimeoutException) when (tries < 4) { }
        }
    }
    internal void MutateRepoFolders(Func<RepoFolders, RepoFolders> body) => MutateAutomationFile(x => x.RepoFolders = body(x.RepoFolders));
    internal void SetFindSessions(bool on) => MutateAutomationFile(x => x.FindSessions = on);

    /// <summary>The clones under Repository Folders, scanned again when older than a minute or the roots changed. (Swift's `index(_:)`.)</summary>
    internal RepoIndex IndexOf(RepoFolders folders)
    {
        var now = Clock.Now;
        if (repoIndex is { } index && index.Roots == folders.Roots && now.Since(index.ScannedAt) < 60) return index;
        return repoIndex = RepoIndex.Scan(folders.Roots, Paths.Home(LiveEnvironment), now);
    }
    private RepoIndex? repoIndex;

    /// <summary>Where `automation` is changed: the Rules page for a rule, Automations for an agent's hook. `limits`: at its Limits.</summary>
    internal void ShowAutomation(Automation automation, bool limits = false)
    {
        if (!automation.IsHook) Editing.Selected = automation.Id;
        Windows.ShowSettings(automation.IsHook ? SettingsPages.Automations : SettingsPages.Rules, limits ? "Limits" : null);
    }
}
