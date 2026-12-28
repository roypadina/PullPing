using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using static PullPing.App.SettingViews;

namespace PullPing.App;

internal static class AccountsPage
{
    private sealed record Status(string Word, string Glyph, bool Problem);

    internal static FrameworkElement Make(Store store, Window? owner)
    {
        var rows = new SettingsRows<Guid>(SettingsPages.Accounts, id => Row(store, owner, store.AccountOf(id)!));
        var empty = new PDNothing(AccountText.None, PDGlyph.People);
        var body = PD.V(0, rows, empty);
        var list = new Live<Rows<Guid>>(store, () => new(store.Accounts.Select(a => a.Id).ToArray()), s =>
        {
            rows.Set(s);
            empty.Visibility = s.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            return body;
        });
        return new PDPane(new PDGroup(SettingsPages.Accounts, AccountText.Help,
            Button("Add Account…", () => AddAccountSheet.Open(store, owner), AccountText.AddTip), list));
    }

    private static FrameworkElement Row(Store store, Window? owner, Account account)
    {
        var id = account.Id;
        var login = account.Login;
        Account Current() => store.AccountOf(id) ?? account;
        Status CurrentStatus()
        {
            var current = Current();
            var status = store.Statuses.Find(id);
            return new(AccountText.StatusWord(current, status), AccountText.StatusGlyph(current, status),
                current.Enabled && status?.IsError == true);
        }

        var label = new TextBox { Width = 120 }.Named($"Label for @{login}", AccountText.LabelHint);
        PDHint.SetText(label, AccountText.LabelHint);
        label.Text = account.Label;
        label.FlowDirection = PD.Direction(label.Text);
        label.TextChanged += (_, _) => label.FlowDirection = PD.Direction(label.Text);
        var edit = TextEdit(store, label, label, () => Current().Label, value => store.ChangeAccount(id, a => a with { Label = value }));

        var enabled = new CheckBox().Named($"Enabled for @{login}");
        enabled.SetResourceReference(FrameworkElement.StyleProperty, "PD.Switch");
        enabled.Click += (_, _) => store.ChangeAccount(id, a => a with { Enabled = enabled.IsChecked == true });
        var toggle = Watch(store, enabled, () => Current().Enabled, on =>
        {
            enabled.IsChecked = on;
            enabled.Tip(AccountText.EnabledTip(Current()));
        });

        var remove = Button("Remove…", () =>
        {
            if (PDWindow.Ask(owner, AccountText.RemoveTitle(Current()), AccountText.RemoveText, "Remove", danger: true))
                store.RemoveAccount(id);
        }, AccountText.RemoveTip, PDButtonKind.Danger).Named($"Remove @{login}…", AccountText.RemoveTip);

        var statusView = new Live<Status>(store, CurrentStatus, s =>
        {
            var ink = s.Problem ? PDColor.RoleInk(PDRole.Fix) : PDColor.SecondaryInk;
            return PD.Fill(Said(s.Word, PDFont.Meta, ink), left: AppIcons.Icon(AppIcons.Of(s.Glyph), 12, ink).Margin(0, 0, 4));
        });
        var words = PD.V(1, Said($"@{login}", PDFont.BodyStrong), statusView);
        var header = PD.Fill(words.Margin(0, 0, 8), left: Avatar().Margin(0, 0, 10),
            right: PD.H(8, edit, toggle, remove));
        var note = account.IsReadOnly ? new Live<InstallationVisible>(store, () => new(Current().Enabled),
            s => s.On ? InstallationNote(store, owner, login, () => StoredInstallations(store, Current())) : new Border { Visibility = Visibility.Collapsed }) : null;
        return new PDBlock(PD.V(6, header, note));
    }

    internal static FrameworkElement Avatar() => AppIcons.Sign(PDRole.Quiet, PDGlyph.Person, 26);

    private sealed record InstallationVisible(bool On);

    private static async Task<ValueList<GitHubClient.Installation>?> StoredInstallations(Store store, Account account)
    {
        if (!store.Persist) return null;
        var github = store.GitHub;
        var connection = await Task.Run(() => github.Connect(account));
        return connection.Token.Length == 0 ? null : await new GitHubClient(connection, connection.Token).Installations();
    }

    internal static FrameworkElement InstallationNote(Store store, Window? owner, string login,
        Func<Task<ValueList<GitHubClient.Installation>?>> fetch, ValueList<GitHubClient.Installation>? example = null)
    {
        var note = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Focusable = false };
        var installed = example;
        var initial = AccountText.Installed(installed);
        var open = Button(initial.Button, () => store.Windows.Open(GitHubOAuth.InstallURL), AccountText.InstallTip)
            .Named($"{initial.Button.TrimEnd('…')} for @{login}", AccountText.InstallTip);
        var words = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, Focusable = false };
        note.Content = PD.Fill(words.Margin(0, 0, 8), right: open);
        void Show()
        {
            var view = AccountText.Installed(installed);
            open.Label(view.Button);
            open.Named($"{view.Button.TrimEnd('…')} for @{login}", AccountText.InstallTip);
            var ink = view.Problem ? PDColor.RoleInk(PDRole.Turn) : PDColor.SecondaryInk;
            words.Content = PD.Fill(Said(view.Text, PDFont.Caption, ink, lines: 2),
                left: view.Problem ? AppIcons.Icon(PDGlyph.Warning, 12, ink).Margin(0, 0, 6) : null);
        }
        Show();
        Window? window = null;
        var checking = false;
        async void Check(object? sender, EventArgs e)
        {
            if (checking || !note.IsLoaded || !note.IsVisible || window?.IsActive != true) return;
            checking = true;
            ValueList<GitHubClient.Installation>? found;
            try { found = await fetch(); }
            catch (Exception) { found = null; }
            finally { checking = false; }
            if (!note.IsLoaded || found == installed) return;
            installed = found;
            Show();
        }
        note.Loaded += (sender, e) =>
        {
            window = Window.GetWindow(note) ?? owner;
            if (window is null) return;
            window.Activated += Check;
            Check(sender, e);
        };
        note.Unloaded += (_, _) =>
        {
            if (window is not null) window.Activated -= Check;
            window = null;
        };
        return note;
    }
}
