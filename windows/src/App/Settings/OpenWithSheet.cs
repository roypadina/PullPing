using System.Windows;
using PadinaDesign;

namespace PullPing.App;

internal static class OpenWithSheet
{
    internal const double Width = 460;

    internal static void Show(Store store, Window owner, LaunchTarget target)
    {
        PDWindow? window = null;
        var sheet = Make(store, target, () => window!.Close());
        window = new PDWindow("Open With", sheet, Width)
        {
            Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        window.ShowDialog();
    }

    internal static FrameworkElement Make(Store store, LaunchTarget target, Action close)
    {
        var isNew = !store.AutomationFile.Targets.Any(x => x.Id == target.Id);
        var save = new PDButton(isNew ? "Add" : "Save", () =>
        {
            if (!AutomationsText.IsValid(target)) return;
            store.MutateAutomationFile(file => AutomationsText.SaveTarget(target, file));
            close();
        }, isNew ? "Add it to Open With (Enter)" : "Save this app (Enter)", PDButtonKind.Filled).Default();

        var name = new PDField("Name", target.Name, value => target = target with { Name = value }, target.Launcher.Title, width: 230);
        var custom = new PDField("Custom command", target.CustomCommand, value =>
        {
            target = target with { CustomCommand = value };
            save.IsEnabled = AutomationsText.IsValid(target);
        }, AutomationsText.CustomHint, width: 230);
        PDGroup? group = null;
        var picker = new SettingsChoice<Launcher>("Open in", AutomationsText.Launchers(target, store.Terminals), target.Launcher, launcher =>
        {
            target = target with { Launcher = launcher };
            PDHint.SetText(name.Box, launcher.Title);
            group!.Caption = AutomationsText.TargetHelp(target);
            Update();
        });
        group = new PDGroup("", AutomationsText.TargetHelp(target), null, name, picker, custom);
        Update();
        var sheet = new PDSetupSheet(isNew ? "Add to Open With" : "Edit Open With", "", group,
            [new PDButton("Cancel", close, "Close without changes (Esc)").Cancel(), save]);
        name.Loaded += (_, _) => SettingsRows.FocusWhenLoaded(name.Box);
        return sheet;

        void Update()
        {
            custom.ShowWhen(target.Launcher == Launcher.Custom);
            save.IsEnabled = AutomationsText.IsValid(target);
        }
    }
}
