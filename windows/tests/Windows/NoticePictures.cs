using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using PullPing.App;
using static PadinaDesign.PD;

namespace PullPing.Tests;

public sealed class NoticePictures
{
    private static readonly DateTimeOffset Now = TestSupport.T0;

    /// <summary>What Settings, Pop-ups previews: every case, in all three shapes of a card.</summary>
    [Fact]
    public Task Cases() => Save("notice-cases", 1404, () =>
        H(0, V(0, One(PopupCase.Review), One(PopupCase.Fix), One(PopupCase.Direct)),
            V(0, One(PopupCase.Ready, AlertStyle.Hairline), One(PopupCase.Comments, AlertStyle.Hairline), One(PopupCase.Update, AlertStyle.Hairline), One(PopupCase.Note, AlertStyle.Hairline)),
            V(0, One(PopupCase.Review, AlertStyle.Capsule), One(PopupCase.Review, AlertStyle.Capsule, open: true), One(PopupCase.Update, AlertStyle.Capsule), One(PopupCase.Update, AlertStyle.Capsule, open: true),
                One(PopupCase.Note, AlertStyle.Capsule))));

    [Fact]
    public Task Texts() => Save("notice-texts", 1404, () =>
    {
        var all = Fixtures.TextScenarios(Now).Select(x => (UIElement)View(x.Model, AlertStyle.Island)).ToList();
        return H(0, V(0, [.. all.Take(4)]), V(0, [.. all.Skip(4).Take(4)]), V(0, [.. all.Skip(8)]));
    });

    /// <summary>The agent's buttons, a run in each of its states, several updates with an account, and long words of both directions.</summary>
    [Fact]
    public Task Runs() => Save("notice-runs", 1404, () =>
    {
        PanelModel Agent(params PanelAction[] more)
        {
            var model = Fixtures.Sample(PopupCase.Fix, Now);
            model.Actions = [.. more, Handler("Resume Session", Automation.HandlerResumeActionID), Handler("New Session", Automation.HandlerID),
                new(Automation.HandlerMenuActionID, "More", new("more", () => { })) { Menu = new("more", () => [new("Copy Prompt", new("copy", () => { }))]) }];
            return model;
        }
        PanelModel Line(RunLine.Phases phase, string text)
        {
            var model = Fixtures.Sample(PopupCase.Direct, Now);
            NotificationPanels.Apply(new(phase, text), model);
            return model;
        }
        var delayed = Fixtures.Sample(PopupCase.Review, Now);
        delayed.Starts = (new(RunLine.Phases.Waiting, "Starts at 14:30 · Review"), [new(Guid.Empty, "Run Now", new("now", () => { })) { Glyph = Glyphs.Run }, new(Guid.Empty, "Cancel", new("cancel", () => { }))]);
        var many = Fixtures.TextScenarios(Now).Single(x => x.Name == "coalesced").Model;
        many.Account = "Work";
        var hebrew = Fixtures.Sample(PopupCase.Direct, Now);
        hebrew.Pr = hebrew.Pr with { Title = "תיקון חישוב המס בחשבוניות עם כמה מטבעות, כולל עיגול לפי שער היום הקודם", Repo = "a-very-long-organisation-name/a-very-long-repository-name", HeadRef = "feature/a-branch-name-that-is-much-longer-than-the-card-can-ever-show" };
        hebrew.Events = [hebrew.Events[0] with { Summary = "@dana אפשר לבדוק את גבול הניסיונות כאן? נראה לי שאמרנו חמישה לכל היותר", Actor = "a-person-with-a-very-long-login" }];
        return H(0,
            V(0, View(Agent(), AlertStyle.Island), View(Agent(new PanelAction(new Guid(7, 0, 0, new byte[8]), "Fix the Failing Checks and Push Again", new("rule", () => { })) { Quiet = new("quiet", () => { }) }), AlertStyle.Island),
                View(Agent(), AlertStyle.Capsule)),
            V(0, View(delayed, AlertStyle.Island), View(Line(RunLine.Phases.Starting, "Starting Review…"), AlertStyle.Island), View(Line(RunLine.Phases.Running, "Review is running in a new window"), AlertStyle.Hairline)),
            V(0, View(Line(RunLine.Phases.Failed, "The folder of acme/api is not on this PC. Choose it in Settings, Automations. · Review"), AlertStyle.Island), View(many, AlertStyle.Island), View(hebrew, AlertStyle.Island)));
    });

    [Fact]
    public Task Groups() => Save("notice-group", 1404, () =>
    {
        var few = Fixtures.SampleGroup(Now, 2);
        var open = Fixtures.SampleGroup(Now, 3);
        open.RowsAlwaysOpen = true;
        var noted = Fixtures.SampleGroup(Now, 2);
        noted.Rows = noted.Rows.Insert(0, Fixtures.Sample(PopupCase.Note, Now, "note:x"));
        // On a low screen the group shows fewer rows and counts the rest.
        var low = View(Fixtures.TextGroup(Now), AlertStyle.Digest);
        low.SetRoom(480);
        var frame = new Border { Height = 480, Child = low, BorderThickness = new Thickness(1) }.Color(Border.BorderBrushProperty, PDColor.Stroke);
        return H(0, V(0, View(Fixtures.TextGroup(Now), AlertStyle.Digest)), V(0, View(few, AlertStyle.Digest), View(noted, AlertStyle.Digest), frame), View(open, AlertStyle.Digest));
    });

    private static PanelAction Handler(string title, Guid id) => new(id, title, new(title, () => { })) { Quiet = id == Automation.HandlerResumeActionID ? new("quiet", () => { }) : null };

    private static NoticeView One(PopupCase one, AlertStyle style = AlertStyle.Island, bool open = false) => View(Fixtures.Sample(one, Now), style, open);

    private static NoticeView View(PanelModel model, AlertStyle style, bool open = false) =>
        new(NotificationText.Content(model, PanelCommands.None, Now), style, model.Pinned || open, model.RowsAlwaysOpen, () => { }, () => { }) { VerticalAlignment = VerticalAlignment.Top };

    private static async Task Save(string name, double width, Func<FrameworkElement> page)
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() => WpfHost.Save(name, page, width, 0));
    }
}
