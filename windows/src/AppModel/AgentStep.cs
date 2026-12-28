namespace PullPing;

/// <summary>
/// What an agent can do on an item, or does already: the lists show it on every card, closed and open. The same choice as Handle with Agent's menu: start, resume the
/// linked (or a found) session, or, instead, the run that waits or goes on.
/// </summary>
/// <param name="Title">The button's words: "Handle with Agent", "Resume Session", "Run Now". A run that goes on has no button, only `Words`.</param>
/// <param name="Short">The button's word on a closed card: "Handle", "Resume".</param>
/// <param name="Help">The tooltip: which agent, where, and whether it resumes or starts new.</param>
internal sealed record AgentStep(AgentStep.States State, string Title, string Short, string Help)
{
    internal enum States { Offer, Starts, Running }

    /// <summary>
    /// What goes on, in place of the button on a closed card: "Starts at 14:30", "Agent running". With an offer: how the run the user clicked last ended, "Agent
    /// finished 13:53", beside its button.
    /// </summary>
    internal string? Words { get; init; }
    /// <summary>The same on a closed card, where the button stands beside it: "Done 13:53".</summary>
    internal string? Brief { get; init; }
    /// <summary>The same in full, on an open card: "Starts at 14:30 · Review".</summary>
    internal string? Line { get; init; }
    internal Act? Run { get; init; }
    internal Act? Cancel { get; init; }
    /// <summary>Every other choice (`Menus.Handler`).</summary>
    internal MenuSource? Menu { get; init; }

    /// <summary>Beside `Words`.</summary>
    internal string Glyph => State == States.Offer ? Glyphs.Check : State == States.Starts ? Glyphs.Clock : Glyphs.Terminal;
    /// <summary>The button's tooltip.</summary>
    internal string RunTip => State == States.Starts ? "Start it now instead of waiting" : Help;
    internal const string CancelTip = "Cancel this run: a new event can start another", MenuTip = "More agent choices: new session, without showing it, in the background";
}

internal sealed partial class Store
{
    /// <summary>
    /// null: an agent can't handle it (Handle with Agent is off, or not for this kind of item, or it is only on the watch list) and none runs on it.
    /// (Swift's `agentStep(_:)`.)
    /// </summary>
    internal AgentStep? AgentStepOf(TrackedPR pr)
    {
        var id = pr.Id;
        var menu = AgentMenuShown(pr) ? new MenuSource($"handler|{id}", () => Menus.Handler(this, pr)) : null;
        var clicked = ClickedRuns.Find(id);
        if (clicked is { GoesOn: true })
        {
            var running = $"{clicked.Name} is running in {clicked.Place}";
            return clicked.Phase is ClickedRun.Phases.Starting
                ? new(AgentStep.States.Running, "", "", $"PullPing starts it in {clicked.Place}; reopening a session takes up to 20 seconds") { Words = "Starting…", Line = $"Starting {clicked.Name} in {clicked.Place}…" }
                : new(AgentStep.States.Running, "", "", running) { Words = "Agent running", Line = running, Menu = menu };
        }
        if (BackgroundRunOf(pr) is { Status: { IsActive: true } status } run)
        {
            var what = $"{run.Background?.TitleFor(pr.IsDiscussion) ?? "A background run"} is {status.Word.ToLowerInvariant()}";
            return new(AgentStep.States.Running, "", "", $"{what}. To cancel it, open the card and use its ⌄ menu") { Words = "Agent running", Line = what, Menu = menu };
        }
        if (AutomationFile.Deliveries.LastOrDefault(x => x.PrID == id && x.State is not PendingDelivery.States.Waiting) is { } delivery)
        {
            var sent = $"{delivery.RuleName} was sent to its session";
            return new(AgentStep.States.Running, "", "", sent) { Words = "Agent running", Line = sent, Menu = menu };
        }
        if (DelayedOn(id) is { Count: > 0 } delayed)
        {
            // "Starts at 14:30 · Review", or why it would not start now ("Waits: PullPing is paused · Review").
            var next = delayed[0];
            var when = next.Text.Split(" · ")[0];
            return new(AgentStep.States.Starts, "Run Now", "Run Now", $"{next.Text}. Open the card to run it now or cancel it")
            {
                Words = when.StartsWith("Starts", StringComparison.Ordinal) ? when : "Waits", Line = next.Text, Menu = menu,
                Run = new($"now|{next.Id}", () => RunDelayed(next.Id)), Cancel = new($"cancel|{next.Id}", () => CancelDelayed(next.Id)),
            };
        }
        if (AgentOffer(pr, menu) is not { } offer) return null;
        return clicked?.Ended is { } ended ? offer with { Words = ended, Brief = clicked.Brief, Line = $"{ended} · {clicked.Name}" } : offer;
    }

    /// <summary>What a click would start; a pull request that is only on the watch list offers nothing until the user started a run on it from its menu.</summary>
    private AgentStep? AgentOffer(TrackedPR pr, MenuSource? menu)
    {
        if (!HandlerShownFor(pr) || (!Handler.StartsOn(pr) && !ClickedRuns.ContainsKey(pr.Id))) return null;
        var (id, place, noun) = (pr.Id, AutomationFile.DefaultTarget.Name, pr.IsPullRequest ? "pull request" : pr.Noun);
        AgentStep Offer(string title, string @short, string help, Action run) => new(AgentStep.States.Offer, title, @short, help) { Run = new($"{title}|{id}", run), Menu = menu };
        if (LinkFor(pr) is { } link)
            return Offer("Resume Session", "Resume", $"Resume the {link.Agent.Title} session linked to this {noun}, in {place}", () => RunHandler(id, HandlerMode.Resume, null));
        var start = $"Start a new {Handler.Agent.Title} session on this {noun}, in {place}";
        if (FoundSession(pr) is not { } found) return Offer("Handle with Agent", "Handle", start, () => RunHandler(id, HandlerMode.Handle, null));
        if (found.IsWeak) return Offer("New Session", "New", start, () => RunHandler(id, HandlerMode.New, null));  // that one is in the menu, by its name
        return Offer("Resume Earlier", "Resume", $"Resume the {found.Agent.Title} session found for this {noun} ({Ages.RelativeAge(found.ModifiedAt, Now)}), in {place}", () => ResumeFound(found, id, null));
    }
}
