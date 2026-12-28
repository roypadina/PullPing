using System.IO;
using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

internal static class PromptSheet
{
    internal const double Width = 560, Height = 600;

    internal static void Show(Store store, Window owner, Scenario? scenario, PromptNote? note)
    {
        PDWindow? window = null;
        var sheet = Make(store, scenario, note, () => window!.Close());
        window = new PDWindow(note?.Label ?? scenario!.Value.Label, sheet, Width, Height)
        {
            Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        window.ShowDialog();
    }

    internal static FrameworkElement Make(Store store, Scenario? scenario, PromptNote? note, Action close)
    {
        var title = note?.Label ?? scenario!.Value.Label;
        var key = note?.Key ?? scenario!.Value.Raw();
        var builtIn = note?.BuiltIn ?? scenario!.Value.BuiltIn;
        var placeholder = note?.Placeholder ?? "{task}";
        var text = note is null ? store.AutomationFile.TaskText(scenario!.Value) : store.AutomationFile.Note(note);
        var help = PD.Text("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var preview = new PDSelectable("", PDFont.Code) { TextWrapping = TextWrapping.Wrap }.Named("Preview");
        var tip = PD.Text("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var save = new PDButton("Save", Save, "Save this text (Enter)", PDButtonKind.Filled).Default();
        CodeEditor? code = null;
        PDButton? reset = null;
        PDLater? previewLater = null;
        reset = new PDButton("Reset to Built-in", () =>
        {
            code!.Value = builtIn;
            Change(builtIn);
        }, "PullPing's own text") { HorizontalAlignment = HorizontalAlignment.Left };

        var index = new RepoIndex(store.Now);
        var home = store.Persist ? Paths.Home(store.LiveEnvironment) : Path.GetTempPath();
        previewLater = new PDLater(TimeSpan.FromMilliseconds(200), UpdatePreview);
        code = new CodeEditor(title, text, ScenarioText.MaxTaskLength, Change, Save);
        var body = PD.V(16, help, code,
            new PDGroup("Preview", new PDBlock(PD.V(6, tip, preview))));
        var sheet = new PDSetupSheet(title, "", body, [new PDButton("Cancel", close, "Close without changes (Esc)").Cancel(), save], reset, scrolls: true);
        UpdateControls();
        UpdatePreview();
        sheet.Loaded += async (_, _) =>
        {
            store.Changed += SchedulePreview;
            if (LiveFocus.Descendants(code).OfType<TextBox>().FirstOrDefault() is { } input)
                SettingsRows.FocusWhenLoaded(input);
            if (!store.Persist) return;
            var (roots, now) = (store.AutomationFile.RepoFolders.Roots, store.Now);
            index = await Task.Run(() => RepoIndex.Scan(roots, home, now));
            if (sheet.IsLoaded) UpdatePreview();
        };
        sheet.Unloaded += (_, _) => { store.Changed -= SchedulePreview; previewLater.Stop(); };
        return sheet;

        void Change(string value)
        {
            text = value.Replace("\r\n", "\n", StringComparison.Ordinal);
            UpdateControls();
            SchedulePreview();
        }

        void UpdateControls()
        {
            help.Text = AutomationsText.PromptSheetHelp(text);
            reset!.IsEnabled = text != builtIn;
            save.IsEnabled = AutomationsText.IsValidPrompt(text);
        }

        void SchedulePreview() => previewLater!.Start();

        void UpdatePreview()
        {
            var file = store.AutomationFile;
            var handler = file.Handler;
            var hint = note?.Key != AutomationFile.TakeOverKey && !handler.Prompt.Contains(placeholder, StringComparison.Ordinal)
                ? $"The Handle with Agent prompt has no {placeholder}, so it doesn't use this text yet." : "";
            if (tip.Text != hint) tip.Text = hint;
            tip.ShowWhen(hint.Length > 0);
            var pr = store.Prs.FirstOrDefault() ?? new TrackedPR("PREVIEW", Guid.Empty, store.Now)
            {
                Repo = "octo-org/widgets", Number = 12, Title = "Add a widget cache",
                Url = Url.Parse("https://github.com/octo-org/widgets/pull/12")!
            };
            var blank = Text.IsBlank(text);
            string Edited(string noteKey, string saved) => note?.Key == noteKey && !blank ? text : saved;
            var lost = new Dictionary<string, string>
            {
                ["lost_session_name"] = "widget cache", ["lost_session_id"] = "1a2b3c4d", ["lost_agent"] = "claude",
                ["lost_session_dir"] = "~/Code/widgets", ["lost_reason"] = "the agent ended at once", ["lost_transcript"] = "not found",
            };
            handler = handler with
            {
                WorkingDirectory = "~",
                SessionID = note?.Key == AutomationFile.ResumeKey ? "preview" : handler.SessionID
            };
            string result;
            try
            {
                result = LaunchPlanner.Plan(handler, pr, null, store.AccountOf(pr.AccountID)?.Login ?? "", "preview", Path.GetTempPath(),
                    home, new LaunchPlanner.Options
                    {
                        Folders = file.RepoFolders, Index = index, Scenario = scenario ?? Scenario.General,
                        Task = scenario is null ? file.TaskText(Scenario.General) : blank ? null : text,
                        ResumeNote = Edited(AutomationFile.ResumeKey, file.ResumeNote),
                        SessionLife = Edited(AutomationFile.SessionLifeKey, file.SessionLifeNote),
                        TakeOver = note?.Key == AutomationFile.TakeOverKey ? new(blank ? builtIn : text, lost.ToValueMap()) : null
                    }).PromptText.Trim('\r', '\n');
            }
            catch (LaunchError error) { result = error.Message; }
            if (preview.Text == result) return;
            preview.Text = result;
            preview.FlowDirection = PD.Direction(result);
        }

        void Save()
        {
            if (!AutomationsText.IsValidPrompt(text)) return;
            store.MutateAutomationFile(file => file.ScenarioPrompts = text == builtIn
                ? file.ScenarioPrompts.Remove(key) : file.ScenarioPrompts.SetItem(key, text));
            close();
        }
    }
}
