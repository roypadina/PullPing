using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

internal static class AutomationsPage
{
    internal static FrameworkElement Make(Store store, Window owner) => new AutomationSettings(store, owner).Make();
}

internal sealed class AutomationSettings
{
    private sealed record State<T>(T Value);
    private sealed record HandlerState(Automation Handler, string Summary);
    private sealed record TargetRow(LaunchTarget Target, bool Default, bool Removable);
    private sealed record TargetVisual(OrderList.Row Row, TextBlock Default, PDButton Remove);
    private sealed record PromptRow(string Label, bool Custom, Scenario? Scenario, PromptNote? Note);
    private sealed record PromptsState(string Summary, Rows<PromptRow> Rows);
    private sealed record OverrideRow(string Repo, string Folder);
    private sealed record HookRow(Automation Hook, string Line, bool CanKeep, OpenFocus Fallback);
    private sealed record LinkRow(SessionLink Link, string Line, bool CanKeep);

    private readonly Store store;
    private readonly Window owner;
    private static readonly string Version = typeof(Store).Assembly.GetName().Version?.ToString(3) ?? "";

    internal AutomationSettings(Store store, Window owner) => (this.store, this.owner) = (store, owner);
    private AutomationFile File => store.AutomationFile;

    internal FrameworkElement Make() => new PDPane(General(), Defaults(), Handler(), OpenWith(), Background(), Prompts(),
        Folders(), Overrides(), Hooks(), Links(), Runs());

    private PDGroup General()
    {
        string? setup;
        try { setup = AutomationCLI.SetupCommand("prompt", [], store.AutomationStore, store.LiveEnvironment, store.Terminals.IsInstalled, Version); }
        catch (NotImplementedException) { setup = null; }
        PDButton? copy = null;
        var copied = new PDLater(TimeSpan.FromSeconds(2), () => copy!.Label(AutomationsText.SetupButton));
        copy = new PDButton(AutomationsText.SetupButton, () =>
        {
            if (setup is null) return;
            store.Windows.Copy(setup);
            copy!.Label(AutomationsText.SetupDone);
            copied.Start();
        }, setup is null ? "The setup prompt is unavailable in this build." : AutomationsText.SetupTip, small: true)
        {
            IsEnabled = setup is not null
        };
        copy.Unloaded += (_, _) => copied.Stop();
        var intro = PD.V(1, PD.Text(AutomationsText.SetupTitle, PDFont.BodyStrong, wrap: true),
            PD.Text(AutomationsText.SetupText, PDFont.Body, wrap: true));
        var focus = new SettingsChoice<OpenFocus>("Automatic runs", AutomationsText.Focuses, File.AutoFocus,
            value => store.MutateAutomationFile(file => file.AutoFocus = value));
        var automatic = Watch(focus, () => (store.AutomationsEnabled, CanKeep, File.AutoFocus), state =>
        {
            var choices = state.CanKeep ? AutomationsText.Focuses : AutomationsText.Focuses.Where(x => x.Value == OpenFocus.Show).ToValueList();
            focus.Set(choices, state.CanKeep ? state.AutoFocus : OpenFocus.Show);
            focus.IsEnabled = state.AutomationsEnabled;
        });
        return new PDGroup(SettingsPages.Automations, AutomationsText.Help + "\n\n" + AutomationsText.FocusHelp, null,
            new PDBlock(PD.Fill(intro, right: copy.Margin(10, 0, 0))),
            Toggle("Run Automations", () => store.AutomationsEnabled, store.SetAutomationsEnabled), automatic, Plugin());
    }

    private FrameworkElement Plugin()
    {
        var state = PD.Text(AutomationsText.LiveUnknown, PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var progress = new ProgressBar { IsIndeterminate = true, Width = 60, Height = 4, VerticalAlignment = VerticalAlignment.Center }
            .Named("Installing the plugin").ShowWhen(false);
        string? folder = null;
        var loaded = false;
        var working = false;
        PDButton? button = null;
        button = new PDButton("Install", async () =>
        {
            if (working || folder is not { } plugin) return;
            working = true;
            Update();
            try
            {
                await Task.Run(() =>
                {
                    var environment = LaunchPlanner.LaunchEnvironment(store.LiveEnvironment);
                    AgentSetup.ChangePlugin(install: true, plugin, AgentSetup.RealClaude(environment));
                });
                state.Text = AutomationsText.LiveInstalled;
            }
            catch (Exception error) { state.Text = error.Message; }
            finally { working = false; Update(); }
        }, "Install the Claude Code plugin", small: true);
        var line = new PDLine(AutomationsText.LiveTitle, control: PD.H(8, progress, button));
        var content = PD.V(0, line, state.Margin(16, 0, 16, 8));
        content.Loaded += async (_, _) =>
        {
            if (!store.Persist || working) return;
            try
            {
                var (path, count, words) = await Task.Run(() =>
                {
                    var bundled = AgentSetup.BundledPlugin();
                    var agents = AgentSetup.LiveAgents(store.LiveEnvironment, store.Programs);
                    return (bundled, AgentSetup.PluginState(agents, Version).Sessions, AgentSetup.PluginLine(agents, Version));
                });
                (folder, loaded) = (path, count > 0);
                const string prefix = "Claude Code plugin: ";
                state.Text = words.StartsWith(prefix, StringComparison.Ordinal) ? words[prefix.Length..] : words;
            }
            catch (NotImplementedException) { folder = null; }
            catch (Exception error) { state.Text = error.Message; }
            Update();
        };
        Update();
        return content;

        void Update()
        {
            var label = loaded ? "Update" : "Install";
            var tip = $"{label} the Claude Code plugin";
            button!.Label(label);
            button.Named(tip).Tip(tip);
            button.IsEnabled = !working && folder is not null;
            progress.ShowWhen(working);
        }
    }

    private PDGroup Defaults()
    {
        var lines = AutomationsText.FirstLimits.Select(limit => LimitRows.Default(store, limit)).ToList();
        lines.Add(LimitRows.NumberRow(store, AutomationsText.PerCheck, AppSettings.AutoRunsPerPollRange,
            () => store.Settings.AutoRunsPerPoll, n => store.Settings = store.Settings with { AutoRunsPerPoll = n }, caption: AutomationsText.PerCheckHelp));
        lines.AddRange(AutomationsText.OtherLimits.Select(limit => LimitRows.Default(store, limit)));
        return Group("Limits", AutomationsText.LimitsHelp, null, [.. lines]);
    }

    private PDGroup Handler()
    {
        var row = new Live<HandlerState>(store, () => new(store.Handler, RuleText.Summary(store.Handler, File)), s =>
        {
            var by = s.Handler.Source == "cli" ? WrittenBy(s.Handler.By) : "";
            var toggle = RulesPage.Switch("Handle with Agent", s.Handler.Enabled,
                on => store.Editing.SetEnabled(Automation.HandlerID, on, store), "Handle with Agent");
            return SettingLine("Handle with Agent", s.Summary,
                PD.H(8, Button("Edit…", () => store.ShowAutomation(store.Handler), AutomationsText.HandlerEditTip, "Edit Handle with Agent"), toggle), by);
        });
        return Group("Handle with Agent", AutomationsText.HandlerHelp, null, row,
            Toggle("Look for earlier sessions", () => File.FindSessions, store.SetFindSessions));
    }

    private PDGroup OpenWith()
    {
        var add = Button("Add…", () => OpenWithSheet.Show(store, owner, AutomationsText.NewTarget(File, store.Terminals)),
            "One more app for agent sessions");
        var list = new OrderList(AutomationsText.OpenWithTitle, [], ordered =>
        {
            var ids = ordered.Select(row => (string)((FrameworkElement)row.Content).Tag).ToValueList();
            store.MutateAutomationFile(file =>
            {
                if (ids.Count == file.Targets.Count && ids.All(id => file.Targets.Any(x => x.Id == id)))
                    file.Targets = ids.Select(id => file.Targets.First(x => x.Id == id)).ToValueList();
            });
        });
        var items = new Dictionary<string, (LaunchTarget Target, TargetVisual Visual)>();
        var live = new Live<State<Rows<TargetRow>>>(store, () => new(new(File.Targets.Select((target, i) =>
            new TargetRow(target, i == 0, File.Targets.Count > 1)).ToArray())), state =>
        {
            var next = new List<OrderList.Row>();
            foreach (var row in state.Value)
            {
                if (!items.TryGetValue(row.Target.Id, out var item) || item.Target != row.Target)
                    items[row.Target.Id] = item = (row.Target, Target(row.Target));
                item.Visual.Default.ShowWhen(row.Default);
                item.Visual.Remove.IsEnabled = row.Removable;
                next.Add(item.Visual.Row);
            }
            foreach (var gone in items.Keys.Where(id => !state.Value.Any(row => row.Target.Id == id)).ToArray()) items.Remove(gone);
            if (!list.Rows.SequenceEqual(next)) list.SetRows(next);
            return list;
        });
        return Group(AutomationsText.OpenWithTitle, AutomationsText.OpenWithHelp + " " + RuleText.ShellStays,
            Watch(add, () => File.Targets.Count < LaunchTarget.MaxCount, can => add.IsEnabled = can), new PDBlock(live));

        TargetVisual Target(LaunchTarget t)
        {
            var edit = Button("Edit…", () =>
            {
                if (File.Targets.FirstOrDefault(x => x.Id == t.Id) is { } target) OpenWithSheet.Show(store, owner, target);
            }, "Change its name or app", $"Edit {t.Name}");
            var remove = Button("Remove", () =>
            {
                var users = AutomationsText.Users(t, File);
                if (users == 0 || PDWindow.Ask(owner, AutomationsText.RemoveTargetTitle(t), AutomationsText.RemoveTargetText(users), "Remove", danger: true))
                    store.MutateAutomationFile(file => file.RemoveTarget(t.Id));
            }, "Take it off this list", $"Remove {t.Name}", danger: true);
            var defaultLabel = PD.Text("Default", PDFont.Small, PDColor.SecondaryInk);
            var face = SettingLine(t.Name, AutomationsText.TargetLine(t),
                new PDFlow(8, defaultLabel, edit, remove),
                t.Source == "cli" ? WrittenBy(t.By) : "");
            face.Tag = t.Id;
            return new(new(t.Name, face, () => [new("Make Default", () => store.MutateAutomationFile(file => file.MakeDefault(t.Id)),
                Enabled: File.DefaultTarget.Id != t.Id)]), defaultLabel, remove);
        }
    }

    private PDGroup Background()
    {
        var number = LimitRows.NumberRow(store, AutomationsText.PerDay, BackgroundSettings.DailyCapRange, () => File.Background.DailyCap,
            n => store.MutateAutomationFile(file => file.Background = file.Background with { DailyCap = n }), caption: AutomationsText.PerDayHelp);
        var limits = PD.V(0, [number, .. AutomationsText.BackgroundLimits.Select(limit => LimitRows.Default(store, limit))]);
        return Group("Background Runs", AutomationsText.BackgroundHelp, null,
            Toggle("Background Runs", () => File.Background.Enabled, on => store.MutateAutomationFile(file => file.Background = file.Background with { Enabled = on })),
            Watch(limits, () => File.Background.Enabled, on => limits.IsEnabled = on));
    }

    private PDGroup Prompts()
    {
        var summary = PD.Text("", PDFont.Body, PDColor.SecondaryInk);
        var rows = PD.V(0).ShowWhen(false);
        var labels = new List<TextBlock>();
        PDButton? show = null;
        show = new PDButton("Show", () =>
        {
            var open = rows.Visibility != Visibility.Visible;
            rows.ShowWhen(open);
            ShowLabel(open);
        }, "List them, to read or change one", small: true).Named("Show scenario prompts");
        var block = new Live<PromptsState>(store, () => new(AutomationsText.CustomWords(AutomationsText.CustomPrompts(File)),
            new([.. RawValue.All<Scenario>().Select(s => new PromptRow(s.Label, File.TaskText(s) != s.BuiltIn, s, null)),
                .. AutomationFile.PromptNotes.Select(n => new PromptRow(n.Label, File.Note(n) != n.BuiltIn, null, n))])), state =>
        {
            summary.Text = state.Summary;
            if (labels.Count == 0)
            {
                foreach (var row in state.Rows)
                {
                    var label = PD.Text("", PDFont.Small, PDColor.SecondaryInk);
                    labels.Add(label);
                    rows.Children.Add(new PDLine(row.Label, control: PD.H(8, label,
                        Button("Edit…", () => PromptSheet.Show(store, owner, row.Scenario, row.Note), "Read or change this text", $"Edit {row.Label}"))));
                }
            }
            for (var i = 0; i < labels.Count; i++) labels[i].Text = state.Rows[i].Custom ? "Custom" : "Built-in";
            return rows;
        });
        return Group("Prompts", AutomationsText.PromptsHelp, null, new PDLine("Scenario prompts", control: PD.H(8, summary, show)), block);

        void ShowLabel(bool open)
        {
            var tip = open ? "Fold the list" : "List them, to read or change one";
            show!.Label(open ? "Hide" : "Show");
            show.Named(open ? "Hide scenario prompts" : "Show scenario prompts", tip).Tip(tip);
        }
    }

    private PDGroup Folders()
    {
        var add = Button("Add Folder…", () =>
        {
            if (ChooseFolder() is { } folder)
                store.MutateRepoFolders(folders => AutomationsText.WithFolder(folders, folder, Home));
        }, "Look for clones in one more folder");
        return Group(AutomationsText.FoldersTitle, AutomationsText.FoldersHelp, add,
            List(AutomationsText.FoldersTitle, () => File.RepoFolders.Roots.Distinct(StringComparer.Ordinal).ToValueList(), root => root, root =>
                SettingLine(root, "", Button("Remove", () => store.MutateRepoFolders(folders => folders with { Roots = folders.Roots.RemoveAll(x => x == root) }),
                    "Stop looking for clones here; the folder stays", $"Remove {root}", danger: true)), "No folders."),
            new Live<State<string>>(store, () => new(File.RepoFolders.Fallback), s => SettingLine("Fallback folder", s.Value,
                Button("Choose…", () =>
                {
                    if (ChooseFolder() is { } folder) store.MutateRepoFolders(folders => folders with { Fallback = folder });
                }, "Pick another folder"))));
    }

    private PDGroup Overrides()
    {
        PDField? field = null;
        var choose = Button("Choose Folder…", () =>
        {
            var repo = Text.TrimSpaces(field!.Box.Text).ToLowerInvariant();
            if (LaunchPlanner.IsValidRepo(repo) && ChooseFolder() is { } folder)
            {
                store.MutateRepoFolders(folders => folders with { Overrides = folders.Overrides.SetItem(repo, folder) });
                field.Box.Clear();
            }
        }, "Pick the folder for this repository");
        choose.IsEnabled = false;
        field = new PDField("Repository", "", text => choose.IsEnabled = LaunchPlanner.IsValidRepo(Text.TrimSpaces(text)),
            "owner/repo", width: 200, button: choose);
        field.Box.KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter || !choose.IsEnabled) return;
            e.Handled = true;
            choose.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        };
        return Group(AutomationsText.OverridesTitle, AutomationsText.OverridesHelp, null,
            List(AutomationsText.OverridesTitle, () => File.RepoFolders.Overrides.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new OverrideRow(x.Key, x.Value)).ToValueList(), row => row.Repo, row =>
                SettingLine($"{row.Repo} → {row.Folder}", "", Button("Remove", () => store.MutateRepoFolders(folders =>
                    folders with { Overrides = folders.Overrides.Remove(row.Repo) }), "Use the lookup again",
                    $"Remove the folder for {row.Repo}", danger: true))), field);
    }

    private PDGroup Hooks() => Group(AutomationsText.HooksTitle, "", null,
        List(AutomationsText.HooksTitle, () => store.Hooks.Select(hook =>
            new HookRow(hook, AutomationsText.Line(hook), OpenFocus.Supported(File.TargetFor(hook).Target.Launcher), File.AutoFocus)).ToValueList(),
            row => row.Hook.Id, row => SettingLine(row.Line, "", new PDFlow(8,
                row.Hook.Mode == RunMode.Auto && row.CanKeep ? Focus("When it runs automatically", row.Hook.Focus, row.Fallback,
                    value => store.MutateAutomationFile(file =>
                    {
                        var index = file.Automations.FindIndex(x => x.Id == row.Hook.Id);
                        if (index >= 0) file.Automations = file.Automations.SetItem(index, file.Automations[index] with { Focus = value });
                    })) : null,
                Button("Remove", () => store.RemoveAutomation(row.Hook.Id), "Delete this hook", $"Remove {row.Line}", danger: true))),
            AutomationsText.NoHooks),
        new PDBlock(PD.Fill(PD.Text(AutomationsText.CommandLineHelp, PDFont.Caption, PDColor.SecondaryInk, wrap: true),
            right: Button("Copy", () => store.Windows.Copy(AutomationsText.CommandLineCopy), "Copy pullping --help for the terminal").Margin(8, 0, 0))));

    private PDGroup Links()
    {
        var after = new SettingsChoice<int>("After", SettingsChoices.CleanupDays, store.Settings.SessionCleanupDays,
            days => store.Settings = store.Settings with { SessionCleanupDays = days });
        return Group(AutomationsText.LinksTitle, AutomationsText.LinksHelp, null,
            Toggle(AutomationsText.CleanUp, () => store.Settings.SessionCleanup, on => store.Settings = store.Settings with { SessionCleanup = on }),
            Watch(after, () => (store.Settings.SessionCleanup, store.Settings.SessionCleanupDays), s =>
            {
                after.IsEnabled = s.SessionCleanup;
                after.Set(SettingsChoices.CleanupDays, s.SessionCleanupDays);
            }),
            List(AutomationsText.LinksTitle, () => store.Links.Select(link => new LinkRow(link, AutomationsText.Line(link, store.Now, pr: true), CanKeep)).ToValueList(),
                row => row.Link.Pr, row => SettingLine(row.Line, "", new PDFlow(8,
                    row.CanKeep ? Focus("When an automatic run resumes it", row.Link.Focus, null, value =>
                        store.MutateAutomationFile(file =>
                        {
                            var i = file.Sessions.FindIndex(x => x.Pr.Matches(row.Link.Pr));
                            if (i >= 0) file.Sessions = file.Sessions.SetItem(i, file.Sessions[i] with { Focus = value });
                        })) : null,
                    Button("Remove", () => store.RemoveLink(row.Link), "Drop the link; the session stays",
                        $"Remove {row.Link.Pr.InWords}", danger: true)), row.Link.By.Length > 0 ? $"Linked by {row.Link.By}" : ""),
                AutomationsText.NoLinks));
    }

    private PDGroup Runs()
    {
        var recent = new Live<State<Rows<RunRecord>>>(store, () => new(new(AutomationsText.RecentRuns(File))), s =>
        {
            if (s.Value.Count == 0) return new PDNothing(AutomationsText.NoRuns);
            return PD.V(0, s.Value.Select(run =>
            {
                var line = AutomationsText.Line(run);
                var glyph = AppIcons.Of(run.Ok ? Glyphs.Check : Glyphs.Warning);
                var role = run.Ok ? PDRole.Ready : PDRole.Fix;
                return new PDBlock(PD.Fill(PD.Said(line, PDFont.Body, lines: 2).Tip(line),
                    left: AppIcons.Icon(glyph, 16, PDColor.RoleInk(role)).Margin(0, 0, 8)));
            }).ToArray());
        });
        return Group(AutomationsText.RunsTitle, "", null, recent);
    }

    private bool CanKeep => File.Targets.Any(x => OpenFocus.Supported(x.Launcher));
    private string Home => Paths.Home(store.LiveEnvironment);
    private string? ChooseFolder() => store.Windows.ChooseFolder() is { } path ? AutomationsText.Shortened(path, Home) : null;
    private static string WrittenBy(string by) => "Written from the command line" + (by.Length == 0 ? "" : $" by {by}");

    private PDGroup Group(string title, string caption, FrameworkElement? trailing, params UIElement[] lines)
    {
        if (trailing is not null)
            trailing = Enabled(trailing);
        return new PDGroup(title, caption, trailing, lines.Select(line => Enabled(line)).ToArray());
    }

    private FrameworkElement Enabled(UIElement element)
    {
        var host = new Border { Child = element };
        return Watch(host, () => store.AutomationsEnabled, on => host.IsEnabled = on);
    }

    private FrameworkElement Toggle(string title, Func<bool> value, Action<bool> changed)
    {
        var line = new PDToggle(title, value(), changed);
        return Watch(line, value, on => line.On = on);
    }

    private FrameworkElement Watch<T>(FrameworkElement element, Func<T> read, Action<T> update) =>
        new Live<State<T>>(store, () => new(read()), state => { update(state.Value); return element; });

    private FrameworkElement List<TKey, TRow>(string title, Func<ValueList<TRow>> read, Func<TRow, TKey> key,
        Func<TRow, FrameworkElement> row, string empty = "") where TKey : notnull
    {
        var list = new SettingsRows<TKey, TRow>(title, row);
        var nothing = new PDNothing(empty);
        var block = PD.V(0, list, nothing);
        return new Live<State<Rows<TRow>>>(store, () => new(new(read())), state =>
        {
            list.Set(state.Value, key);
            list.MaxHeight = state.Value.Count > 60 ? 420 : double.PositiveInfinity;
            list.ShowWhen(state.Value.Count > 0);
            nothing.ShowWhen(state.Value.Count == 0 && empty.Length > 0);
            block.ShowWhen(state.Value.Count > 0 || empty.Length > 0);
            return block;
        });
    }

    private static FrameworkElement Focus(string title, OpenFocus? value, OpenFocus? fallback, Action<OpenFocus?> change)
    {
        var picker = new SettingsChoice<OpenFocus?>(title, RuleText.Focuses(fallback), value, change);
        picker.Children.Remove(picker.Box);
        return picker.Box;
    }

    private static PDButton Button(string label, Action action, string tip, string? name = null, bool danger = false)
    {
        var button = new PDButton(label, action, tip, danger ? PDButtonKind.Danger : PDButtonKind.Quiet, small: true);
        return name is null ? button : button.Named(name, tip);
    }

    private static FrameworkElement SettingLine(string title, string caption, FrameworkElement actions, string tip = "")
    {
        var words = PD.V(1, PD.Said(title, PDFont.BodyStrong).Tip(title),
            caption.Length > 0 ? PD.Said(caption, PDFont.Caption, PDColor.SecondaryInk).Tip(caption) : null);
        return new PDBlock(PD.Fill(words, right: actions.Margin(8, 0, 0)))
            .Tip(string.Join("\n", new[] { title, caption, tip }.Where(x => x.Length > 0)));
    }
}
