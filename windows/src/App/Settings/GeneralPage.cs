using System.Security;
using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using WindowsKit;
using static PullPing.App.SettingViews;

namespace PullPing.App;

internal static class GeneralPage
{
    private sealed record Login(bool On, bool Blocked);
    private sealed record KeysState(bool On);

    internal static FrameworkElement Make(Store store, Window? owner, bool blocked = false)
    {
        var startup = new PDGroup("",
            Picker(store, "Check GitHub every", SettingsChoices.Polls, () => store.Settings.PollIntervalMinutes,
                value => store.Settings = store.Settings with { PollIntervalMinutes = value }),
            Startup(store, owner, blocked));
        var inbox = new PDGroup("Inbox", SettingsChoices.InboxHelp, null,
            Radio(store, "Layout", SettingsChoices.Layouts, () => store.Settings.InboxLayout, value => store.Settings = store.Settings with { InboxLayout = value }),
            Picker(store, "Mark as read when selected", SettingsChoices.MarkRead, () => store.Settings.MarkReadSeconds,
                value => store.Settings = store.Settings with { MarkReadSeconds = value }));
        var reset = Button(SettingsChoices.ResetIgnored(store.IgnoredCount), store.ResetIgnored, SettingsChoices.ResetTip, PDButtonKind.Danger);
        reset.HorizontalAlignment = HorizontalAlignment.Left;
        var tracking = new PDGroup("Tracking", SettingsChoices.TrackingHelp, null,
            Picker(store, "Keep merged and closed pull requests for", SettingsChoices.Retention, () => store.Settings.RetentionDays,
                days => store.Settings = store.Settings with { RetentionDays = days }),
            Picker(store, "Keep activity for", SettingsChoices.ActivityDays, () => store.Settings.ActivityDays, days =>
            {
                store.Settings = store.Settings with { ActivityDays = days };
                store.CompactActivity();
            }),
            new PDBlock(Watch(store, reset, () => store.IgnoredCount, n => reset.Label(SettingsChoices.ResetIgnored(n)), () => store.IgnoredCount > 0)));
        var version = Button("About PullPing…", store.Windows.ShowAbout, "Version and where to report an issue");
        var welcome = Button("Welcome Guide…", store.Windows.ShowWelcome, "The window from the first launch");
        var about = new PDGroup("About", new PDBlock(new PDFlow(8, version, welcome)));
        return new PDPane(startup, inbox, tracking, about);
    }

    internal static FrameworkElement Startup(Store store, Window? owner, bool exampleBlocked = false)
    {
        Login Read()
        {
            var on = store.Windows.OpensAtLogin;
            var blocked = exampleBlocked;
            if (store.Persist && Environment.ProcessPath is { } exe)
            {
                try { blocked = new SignInStart("PullPing", exe).State == SignInState.SwitchedOffInWindows; }
                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or SecurityException) { }
            }
            return new(on && !blocked, blocked);
        }

        PDToggle toggle = null!;
        var warning = PD.Text(WelcomeText.OpenAtLoginOff, PDFont.Caption, PDColor.SecondaryInk, wrap: true);
        var line = new PDBlock(warning);
        void Paint(Login state)
        {
            toggle.On = state.On;
            line.Visibility = state.Blocked ? Visibility.Visible : Visibility.Collapsed;
        }
        toggle = new PDToggle(WelcomeText.OpenAtLogin, false, on =>
        {
            store.Windows.OpensAtLogin = on;
            Paint(Read());
        });
        var control = PD.V(0, toggle, line);
        if (owner is not null)
        {
            void Refresh(object? sender, EventArgs e) => Paint(Read());
            control.Loaded += (_, _) => { owner.Activated += Refresh; Refresh(null, EventArgs.Empty); };
            control.Unloaded += (_, _) => owner.Activated -= Refresh;
        }
        return Watch(store, control, Read, Paint);
    }

    internal static FrameworkElement ShortcutsPage(Store store)
    {
        bool On() => store.Settings.SingleKeyShortcuts;
        var toggle = new PDGroup("", SettingsChoices.KeysHelp, null,
            Toggle(store, SettingsChoices.KeysLabel, On, on => store.Settings = store.Settings with { SingleKeyShortcuts = on }));
        var pull = new Live<KeysState>(store, () => new(On()), s => new PDGroup("Pull Request",
            [new PDLine("", control: Columns("Menu", "Key", true, heading: true)),
                .. Shortcuts.PullRequest.Select(x => new PDLine(x.Title, control: Columns(x.Keys, Shortcuts.LetterWords(x), s.On)))]));
        var app = new PDGroup("App", [.. Shortcuts.App.Select(x => new PDLine(x.Title, control: PD.Text(x.Keys, PDFont.Body)))]);
        return new PDPane(toggle, pull, app);
    }

    private static FrameworkElement Columns(string menu, string key, bool enabled, bool heading = false)
    {
        var font = heading ? PDFont.BodyStrong : PDFont.Body;
        var left = PD.Text(menu, font);
        var right = PD.Text(key, font, enabled ? PDColor.Ink : PDColor.SecondaryInk);
        left.Width = 156;
        right.Width = 80;
        left.TextAlignment = right.TextAlignment = TextAlignment.Right;
        if (!enabled) right.Opacity = 0.6;
        return PD.H(8, left, right).Named(heading ? "Menu, Key" : $"Menu {menu}{(enabled && key.Length > 0 ? $", key {key}" : "")}");
    }
}
