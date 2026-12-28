using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace PullPing.App;

internal sealed class SettingsWindow : PDWindow
{
    private readonly Store store;
    private readonly PDSettings settings;

    internal SettingsWindow(Store store) : base("PullPing Settings", new Border(), 940, 660)
    {
        this.store = store;
        MinHeight = Math.Min(480, SystemParameters.WorkArea.Height);
        MinWidth = MaxWidth = Width;
        settings = Make(store, store.SettingsPage, this, page => store.SettingsPage = page);
        Content = settings;
        this.AddAppKeys(store);
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Undo, (_, _) => store.Undo.Undo(),
            (_, e) => e.CanExecute = store.Undo.CanUndo));
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Redo, (_, _) => store.Undo.Redo(),
            (_, e) => e.CanExecute = store.Undo.CanRedo));
        InputBindings.Add(new KeyBinding(ApplicationCommands.Redo, Key.Z, ModifierKeys.Control | ModifierKeys.Shift));
    }

    internal void Show(string? page, string? group)
    {
        page ??= store.SettingsPage;
        if (SettingsPages.All.Any(x => x.Title == page) && (settings.Open != page || !string.IsNullOrEmpty(group)))
        {
            SettingViews.CommitFocused(this);
            settings.Go(page, group ?? "");
        }
        Bring();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        SettingViews.CommitFocused(this);
        e.Cancel = true;
        Hide();
    }

    internal static PDSettings Make(Store store, string page, Window? owner = null, Action<string>? opened = null)
    {
        UIElement Body(string title) => title switch
        {
            SettingsPages.Accounts => AccountsPage.Make(store, owner),
            SettingsPages.Repositories => RepositoriesPage.Make(store),
            SettingsPages.Notifications => NotificationSettings.Make(store),
            SettingsPages.Popups => NotificationSettings.Popups(store),
            SettingsPages.Tray => NotificationSettings.Tray(store),
            SettingsPages.Phone => PhonePage.Make(store),
            SettingsPages.ShortcutKeys => GeneralPage.ShortcutsPage(store),
            SettingsPages.General => GeneralPage.Make(store, owner),
            SettingsPages.Automations => AutomationsPage.Make(store, owner!),
            SettingsPages.Rules => RulesPage.Make(store, owner!),
            _ => new PDPane(),
        };
        return new PDSettings(SettingsPages.All.Select(x => new PDPage(x.Title, AppIcons.Of(x.Glyph), () => Body(x.Title))).ToArray(), page, opened);
    }
}
