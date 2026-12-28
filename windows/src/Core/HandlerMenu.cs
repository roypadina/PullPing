namespace PullPing;

internal abstract record HandlerChoice
{
    internal sealed record Handle(string Target) : HandlerChoice;
    internal sealed record Resume(string Target, bool Prompt) : HandlerChoice;
    internal sealed record New(string Target) : HandlerChoice;
    internal sealed record ResumeEarlier(string Target) : HandlerChoice;
    internal sealed record FindEarlier : HandlerChoice;
    internal sealed record Background(BackgroundAction Action) : HandlerChoice;
    internal sealed record CancelBackground : HandlerChoice;
}

internal sealed record HandlerMenuItem(string Title, HandlerChoice Choice, OpenFocus Focus = OpenFocus.Show);
internal sealed record HandlerMenuSection(string? Title, ValueList<HandlerMenuItem> Items);

/// <summary>Handle with Agent's choices, by target. Pure.</summary>
internal static class HandlerMenuModel
{
    internal static ValueList<HandlerMenuSection> Sections(IReadOnlyList<LaunchTarget> targets, string? linked, string? earlier, bool weak = false)
    {
        var several = targets.Count > 1;
        var find = new HandlerMenuSection(null, [new("Find Earlier Session…", new HandlerChoice.FindEarlier())]);
        ValueList<HandlerMenuSection> Quiet(Func<string, ValueList<HandlerMenuItem>> items) =>
            targets.FirstOrDefault() is { } first && OpenFocus.Supported(first.Launcher)
                ? [new(OpenFocus.Keep.Title, items(first.Id).Select(item => item with { Focus = OpenFocus.Keep }).ToValueList())]
                : [];

        if (linked is not null)
        {
            var quiet = Quiet(id => [new("Resume Session", new HandlerChoice.Resume(id, true)), new("New Session", new HandlerChoice.New(id))]);
            return
            [
                .. targets.Select((target, i) => new HandlerMenuSection(several ? target.Name : null,
                [
                    new(i == 0 ? $"Resume Session ({Text.Prefix(linked, 4)}…)" : "Resume Session", new HandlerChoice.Resume(target.Id, true)),
                    new("Resume Without Prompt", new HandlerChoice.Resume(target.Id, false)),
                    new("New Session", new HandlerChoice.New(target.Id)),
                ])),
                .. quiet,
            ];
        }
        if (earlier is not null)
        {
            ValueList<HandlerMenuItem> Items(string id)
            {
                var resume = new HandlerMenuItem(weak ? $"Resume {earlier}" : $"Resume Earlier Session ({earlier})", new HandlerChoice.ResumeEarlier(id));
                var start = new HandlerMenuItem("New Session", new HandlerChoice.New(id));
                return weak ? [start, resume] : [resume, start];
            }
            return [.. targets.Select(target => new HandlerMenuSection(several ? target.Name : null, Items(target.Id))), .. Quiet(Items), find];
        }
        var items = targets.Select(target => new HandlerMenuItem(several ? $"Handle in {target.Name}" : "Handle with Agent", new HandlerChoice.Handle(target.Id)));
        return [new(null, items.ToValueList()), .. Quiet(id => [new("Handle with Agent", new HandlerChoice.Handle(id))]), find];
    }

    internal static ValueList<HandlerMenuSection> Background(IReadOnlyList<BackgroundAction> actions, BackgroundAction? running, bool discussion = false)
    {
        ValueList<HandlerMenuItem> items = running is { } action
            ? [new(action switch
                {
                    BackgroundAction.Review => "Cancel Background Review",
                    BackgroundAction.Triage => discussion ? "Cancel Background Reply" : "Cancel Background Triage",
                    _ => "Cancel Summary",
                }, new HandlerChoice.CancelBackground())]
            : actions.Select(a => new HandlerMenuItem(a.TitleFor(discussion), new HandlerChoice.Background(a))).ToValueList();
        return items.Count == 0 ? [] : [new("In Background", items)];
    }
}
