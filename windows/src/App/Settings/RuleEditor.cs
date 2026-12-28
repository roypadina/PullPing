using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

internal sealed class RuleEditor
{
    private sealed record FieldState<T>(T Value);
    private sealed record PickerState<T>(ValueList<(T Value, string Words)> Choices, T Value, bool Visible = true);
    private sealed record SaveState(RuleBar Bar, bool Conflict, bool Saved);
    private sealed record DelayState(int Unit, int Count, bool Active);

    private readonly Store store;
    private readonly RuleEditing editing;
    private readonly IChanges changes;
    private readonly Guid id;
    private readonly RuleDraft initial;
    private bool updating, conflict, saved;

    private RuleEditor(Store store, Guid id, IChanges changes, RuleDraft initial) =>
        (this.store, editing, this.id, this.changes, this.initial) = (store, store.Editing, id, changes, initial);

    internal static FrameworkElement Make(Store store, Guid id, IChanges changes) =>
        store.Editing.Draft(id, store) is { } draft ? new RuleEditor(store, id, changes, draft).Make() : new Border();

    private bool Handler => id == Automation.HandlerID;
    private RuleDraft Draft => editing.Draft(id, store) ?? initial;
    private Automation Rule => Draft.Rule;
    private AutomationFile File => store.AutomationFile;

    private FrameworkElement Make()
    {
        var name = Handler ? null : new PDGroup("", Field("Name", () => Rule.Name, value => Edit(rule => rule with { Name = value }), "Fix failing CI", 300,
            focus: initial.Original is null && initial.Rule.Name.Length == 0));
        var pane = new PDPane(name, Events(), AppliesTo(), Handler ? null : Which(), Handler ? null : Mode(), Agent(), LimitsGroup(), Prompt());
        var bottom = Bottom();
        var editor = PD.Fill(pane, bottom: bottom);
        KeyboardNavigation.SetTabNavigation(editor, KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(pane, 0);
        KeyboardNavigation.SetTabIndex(bottom, 1);
        editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.S || Keyboard.Modifiers != ModifierKeys.Control) return;
            e.Handled = true;
            if (!e.IsRepeat) Save();
        };
        return editor;
    }

    private PDGroup Events()
    {
        var kinds = AutomationCLI.Kinds;
        var checks = new CheckGrid("", kinds.Select(x => new CheckGrid.Option(x.Label, Rule.Kinds.Contains(x))),
            (i, on) => Edit(rule => rule with { Kinds = on ? rule.Kinds.Add(kinds[i]) : rule.Kinds.Remove(kinds[i]) }));
        if (checks.Child is Panel face) face.Children[0].Visibility = Visibility.Collapsed;
        checks.Named("Events");
        return new PDGroup("Events", RuleText.EventsHelp(Handler), null, new PDBlock(Watch(checks, () => Rule.Kinds, selected =>
        {
            for (var i = 0; i < kinds.Count; i++) checks[i] = selected.Contains(kinds[i]);
        })));
    }

    private PDGroup AppliesTo()
    {
        var targets = RawValue.All<AutomationTarget>();
        var boxes = targets.Select(target => new TriState(target.Title, Rule.AppliesTo.Contains(target), on =>
            Edit(rule => rule with { AppliesTo = on ? rule.AppliesTo.Add(target) : rule.AppliesTo.Remove(target) }))).ToArray();
        return new PDGroup("Applies to", RuleText.AppliesToHelp(Handler), null,
            new PDBlock(Watch(PD.V(6, boxes), () => Rule.AppliesTo, selected =>
            {
                for (var i = 0; i < boxes.Length; i++)
                {
                    boxes[i].Value = selected.Contains(targets[i]);
                    boxes[i].IsEnabled = !RuleText.IsLast(Rule, targets[i]);
                }
            })));
    }

    private PDGroup Which() => new("", RuleText.WhichHelp, null,
        Radio("Pull requests", RuleText.Scopes, () => Rule.Scope, value => Edit(rule => rule with { Scope = value })),
        Picker("My review", () => new PickerState<MyReviewCondition?>(RuleText.MyReviews, Rule.MyReview), value => Edit(rule => rule with { MyReview = value })),
        Field("Repositories", () => Draft.Repos, value => Change(draft => draft with { Repos = value }), "owner/name, owner/*, !owner/*"),
        Field("Only from", () => Draft.Actors, value => Change(draft => draft with { Actors = value }), "login, login"));

    private FrameworkElement Mode()
    {
        const string wait = "Wait before starting";
        var delay = new TextBox { Width = 60, TextAlignment = TextAlignment.Right }.Named(wait);
        var units = new SettingsChoice<int>("Unit", RuleText.DelayUnits, Draft.DelayUnit, unit =>
            Change(draft => draft.WithDelay(draft.Rule.DelayMinutes / draft.DelayUnit, unit)));
        delay.TextChanged += (_, _) =>
        {
            if (updating) return;
            var digits = string.Concat(delay.Text.Where(char.IsDigit));
            var count = long.TryParse(digits, NumberStyles.None, CultureInfo.CurrentCulture, out var typed) ? (int)Math.Min(typed, int.MaxValue) : 0;
            Change(draft => draft.WithDelay(count, draft.DelayUnit));
        };
        delay.LostKeyboardFocus += (_, _) => FormatDelay(Draft.Rule.DelayMinutes / Draft.DelayUnit);
        // The dropdown is the second control on the wait row, so it has no separate line.
        units.Children.Remove(units.Box);
        var row = new PDLine(wait, control: new PDFlow(6, delay, units.Box));
        var waitRow = Watch(row, () => new DelayState(Draft.DelayUnit, Rule.DelayMinutes / Draft.DelayUnit, Rule.Mode == RunMode.Auto), state =>
        {
            if (!delay.IsKeyboardFocused || units.Box.SelectedIndex != RuleText.DelayUnits.FindIndex(x => x.Value == state.Unit))
                FormatDelay(state.Count);
            units.Set(RuleText.DelayUnits, state.Unit);
            row.IsEnabled = state.Active;
        });

        var warning = PD.Text("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var warningLine = new PDBlock(warning);
        var group = new PDGroup("", ModeHelp(), null,
            Radio("Mode", RuleText.Modes, () => Rule.Mode, value => Edit(rule => rule with { Mode = value })),
            Watch(warningLine, () => RuleText.AutoWarning(Draft), words =>
            {
                warning.Text = words;
                warningLine.Visibility = words.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }),
            waitRow,
            Picker("Opens", () =>
            {
                var supported = OpenFocus.Supported(File.TargetFor(Rule).Target.Launcher);
                return new PickerState<OpenFocus?>(RuleText.Focuses(File.AutoFocus), Rule.Focus, RuleText.Opens(Rule) && supported);
            }, value => Edit(rule => rule with { Focus = value }))) { Tag = "Mode" };
        return Watch(group, ModeHelp, caption => group.Caption = caption);

        string ModeHelp()
        {
            var help = RuleText.ModeHelp(Draft);
            return RuleText.Opens(Rule) && !OpenFocus.Supported(File.TargetFor(Rule).Target.Launcher)
                ? help[..help.LastIndexOf("\n\n", StringComparison.Ordinal)] : help;
        }

        void FormatDelay(int count)
        {
            var wasUpdating = updating;
            updating = true;
            try { delay.Text = count.ToString(CultureInfo.CurrentCulture); }
            finally { updating = wasUpdating; }
        }
    }

    private FrameworkElement Agent()
    {
        var command = new PDField("Command", Rule.AgentCommand, value => Edit(rule => rule with { AgentCommand = value }), Rule.Agent.Raw(), width: 260);
        var problem = new PDLine("") { Problem = RuleText.AgentProblem(Rule) };
        var group = new PDGroup("", RuleText.AgentHelp(Rule), null,
            Picker("Agent", () => new PickerState<AgentKind>(RawValue.All<AgentKind>().Select(x => (x, x.Title)).ToValueList(), Rule.Agent),
                value => Edit(rule => rule with { Agent = value })),
            Watch(problem, () => RuleText.AgentProblem(Rule), why => { problem.Problem = why; problem.ShowWhen(why.Length > 0); }),
            Watch(command, () => (Rule.AgentCommand, Rule.Agent), data =>
            {
                if (command.Box.Text != data.AgentCommand) command.Box.Text = data.AgentCommand;
                PDHint.SetText(command.Box, data.Agent.Raw());
            }),
            Handler ? null : Picker("Run", () => new PickerState<BackgroundAction?>(RuleText.Backgrounds, Rule.Background, RuleText.ShowsBackground(Rule, File)),
                value => Edit(rule => rule with { Background = value })),
            Handler ? null : Picker("Open in", () => new PickerState<string?>(RuleText.Targets(Rule, File), Rule.Target), value => Edit(rule => rule with { Target = value })),
            Field("Working directory", () => Rule.WorkingDirectory, value => Edit(rule => rule with { WorkingDirectory = value }), Automation.DefaultDirectory),
            Handler ? null : Picker("Session", () => new PickerState<bool>(RuleText.Sessions, Rule.UsesLinkedSession),
                value => Edit(rule => rule with { SessionID = value ? Automation.LinkedSession : null })));
        return Watch(group, () => RuleText.AgentHelp(Rule), caption => group.Caption = caption);
    }

    private PDGroup LimitsGroup()
    {
        var limits = Handler ? PullPing.Limits.OfHandler : PullPing.Limits.Own;
        return new PDGroup("Limits", RuleText.LimitsHelp(Handler), null, limits.Select(limit =>
        {
            var line = LimitRows.ForRule(changes, limit, () => Rule, () => File.LimitOf(limit), Edit);
            return Watch(line, () => Rule.ShownLimits.Contains(limit), visible => line.ShowWhen(visible));
        }).ToArray());
    }

    private PDGroup Prompt()
    {
        var editor = new CodeEditor("Prompt", Rule.Prompt, int.MaxValue, value => Edit(rule => rule with { Prompt = Newlines(value) }), () => Save());
        var prompt = Watch(editor, () => Rule.Prompt, value =>
        {
            if (Newlines(editor.Value) != Newlines(value)) editor.Value = value;
        });
        FrameworkElement task;
        if (Handler)
        {
            var note = PD.Text(RuleText.NoTask, PDFont.Caption, PDColor.SecondaryInk, wrap: true);
            task = Watch(note, () => RuleText.UsesTask(Rule.Prompt), uses => note.ShowWhen(!uses));
        }
        else
        {
            var check = new TriState(RuleText.UseTask, RuleText.UsesTask(Rule.Prompt),
                on => Edit(rule => rule with { Prompt = RuleDraft.WithTask(rule.Prompt, on) })).Tip(RuleText.UseTaskTip);
            task = Watch(check, () => RuleText.UsesTask(Rule.Prompt), uses => check.Value = uses);
        }
        return new PDGroup("Prompt", RuleText.PromptHelp, null, new PDBlock(PD.V(6, prompt, task)));

        static string Newlines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private FrameworkElement Bottom()
    {
        var tryIt = new PDButton("Try with Latest Pull Request", () =>
        {
            var draft = Draft;
            if (store.AutomationsEnabled && RuleText.Bar(draft, store).TryOn is { } pr) RuleText.Try(draft, pr, store);
        }, "Try now");
        var revert = new PDButton("Revert", () => { conflict = saved = false; editing.Revert(id); }, "Back to what was saved");
        var save = new PDButton("Save", () => Save(), "Save (Ctrl+S)", PDButtonKind.Filled);
        var bar = new PDSaveBar(new PDFlow(8, tryIt, revert, save));
        var status = new PDSelectable("", PDFont.Caption) { MaxLines = 3, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var strip = new PDBlock(status);
        var saveAnyway = new PDButton("Save Anyway", () => Save(anyway: true), RuleText.SaveAnywayTip, small: true);
        var conflictStrip = new PDBlock(new PDFlow(8, PD.Text(RuleText.Conflict, PDFont.Caption, wrap: true),
            new PDButton("Reload", () => { conflict = saved = false; editing.Reload(id, store); }, RuleText.ReloadTip, small: true),
            saveAnyway));
        return Watch(PD.V(0, conflictStrip, strip, bar), () => new SaveState(RuleText.Bar(Draft, store), conflict, saved), state =>
        {
            var words = state.Bar;
            (tryIt.IsEnabled, revert.IsEnabled, save.IsEnabled) = (words.TryOn is not null, words.CanRevert, words.CanSave);
            saveAnyway.IsEnabled = words.CanSave;
            tryIt.Named("Try with Latest Pull Request", words.TryTip).Tip(words.TryTip);
            revert.Named("Revert", words.RevertTip).Tip(words.RevertTip);
            save.Named("Save", words.SaveTip).Tip(words.SaveTip);
            if (status.Text != words.Status)
            {
                status.Text = words.Status;
                status.FlowDirection = PD.Direction(words.Status);
                status.Tip(words.Status);
            }
            status.SetResourceReference(Control.ForegroundProperty, PDColor.RoleInk((PDRole)words.Role));
            strip.ShowWhen(words.Status.Length > 0);
            conflictStrip.ShowWhen(state.Conflict);
            bar.Say(state.Saved && !words.CanRevert ? "Saved" : "");
        });
    }

    private void Save(bool anyway = false)
    {
        if (!store.AutomationsEnabled || !Draft.Valid || !Draft.Changed) return;
        saved = editing.Save(id, store, anyway);
        conflict = !saved;
        if (conflict) editing.Edit(Draft);  // A failed save did not otherwise publish a draft change.
    }

    private void Edit(Func<Automation, Automation> edit) => Change(draft => draft with { Rule = edit(draft.Rule) });

    private void Change(Func<RuleDraft, RuleDraft> edit)
    {
        if (updating) return;
        saved = false;
        editing.Edit(edit(Draft));
    }

    private FrameworkElement Field(string name, Func<string> value, Action<string> changed, string hint, double width = 260, bool focus = false)
    {
        var field = new PDField(name, value(), changed, hint, width: width);
        if (focus) field.Loaded += (_, _) => SettingsRows.FocusWhenLoaded(field.Box);
        return Watch(field, value, text => { if (field.Box.Text != text) field.Box.Text = text; });
    }

    private FrameworkElement Picker<T>(string name, Func<PickerState<T>> state, Action<T> changed)
    {
        var first = state();
        var picker = new SettingsChoice<T>(name, first.Choices, first.Value, changed);
        var live = new Live<PickerState<T>>(changes, state, s =>
        {
            picker.Set(s.Choices, s.Value);
            picker.ShowWhen(s.Visible);
            return picker;
        });
        return live;
    }

    private FrameworkElement Radio<T>(string name, ValueList<(T Value, string Words)> options, Func<T> value, Action<T> changed)
    {
        var control = new RadioGroup<T>(name, options.Select(x => new RadioGroup<T>.Option(x.Value, x.Words)), value(), changed);
        return new PDLine(name, control: Watch(control, value, selected => control.Value = selected));
    }

    private FrameworkElement Watch<T>(FrameworkElement element, Func<T> read, Action<T> update) =>
        new Live<FieldState<T>>(changes, () => new(read()), state =>
        {
            updating = true;
            try { update(state.Value); }
            finally { updating = false; }
            return element;
        });
}
