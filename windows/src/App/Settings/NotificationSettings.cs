using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using PullPing.App.Parts;
using static PullPing.App.SettingViews;

namespace PullPing.App;

internal static class NotificationSettings
{
    internal static FrameworkElement Make(Store store)
    {
        bool On() => store.Settings.NotificationsEnabled;
        var general = new PDGroup("General", " ", null,
            Toggle(store, "Show Notifications", On, on => store.Settings = store.Settings with { NotificationsEnabled = on }),
            Picker(store, "Auto-hide banners after", SettingsChoices.AutoHide, () => store.Settings.AutoHideSeconds,
                seconds => store.Settings = store.Settings with { AutoHideSeconds = seconds }, On),
            Toggle(store, "Play Sound", () => store.Settings.PlaySound, on => store.Settings = store.Settings with { PlaySound = on }, On));
        var reasons = new PDGroup(SettingsChoices.ReasonsTitle, SettingsChoices.ReasonsHelp, null,
            [.. NeedReason.NotifyOrder.Select(reason => Picker(store, reason.NotifyLabel, SettingsChoices.Styles,
                () => store.Settings.NeedStyle(reason), style => store.Settings = store.Settings with { NeedStyles = store.Settings.NeedStyles.SetItem(reason, style) }, On))]);

        var kinds = Enum.GetValues<UpdateGroup>();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < kinds.Length; i++)
        {
            var kind = kinds[i];
            if (i % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            bool? Read() => SettingsChoices.Ticked(store.Settings, kind);
            var check = new TriState(kind.Title, Read(), on => store.Settings = SettingsChoices.WithTicked(store.Settings, kind, on));
            var cell = Watch(store, check, Read, value => check.Value = value, () => !SettingsChoices.UpdatesOff(store.Settings))
                .Margin(0, 0, 8, 4);
            Grid.SetRow(cell, i / 2);
            Grid.SetColumn(cell, i % 2);
            grid.Children.Add(cell);
        }
        var updates = new PDGroup("Updates", " ", null, new PDBlock(grid));
        var replies = new PDGroup(SettingsChoices.ReplyTitle, SettingsChoices.ReplyHelp, null,
            Toggle(store, "Count issues opened by bots", () => store.Settings.CountBotIssues, on =>
            {
                store.Settings = store.Settings with { CountBotIssues = on };
                store.ApplyBotIssues();
            }));
        var reminders = new PDGroup(SettingsChoices.RemindersTitle, SettingsChoices.RemindersHelp, null,
            Picker(store, "Remind me every", SettingsChoices.Reminders, () => store.Settings.ReminderMinutes,
                value => store.Settings = store.Settings with { ReminderMinutes = value }, On));
        return new PDPane(Caption(store, general, () => SettingsChoices.NotificationsHelp(On())), reasons,
            Caption(store, updates, () => SettingsChoices.UpdatesHelp(store.Settings)), replies, reminders);
    }

    private sealed record PreviewSettings(ValueMap<PopupCase, AlertStyle> Styles, GroupRows Rows);

    internal static FrameworkElement Popups(Store store)
    {
        PreviewSettings Read() => new(store.Settings.AlertStyles, store.Settings.GroupRows);
        var previous = Read();
        var styles = new PDGroup(SettingsChoices.PopupsTitle, SettingsChoices.PopupsHelp, null,
            [.. RawValue.All<PopupCase>().Select(one => new PDLine(one.Label, control: PD.H(8,
                PickerBox(store, one.Label, SettingsChoices.PopupStyles, () => store.Settings.AlertStyleFor(one),
                    style => store.Settings = store.Settings with { AlertStyles = store.Settings.AlertStyles.SetItem(one, style) }),
                Button("Preview", () => store.Notifications.Preview(one, store.Settings.AlertStyleFor(one)), SettingsChoices.PreviewTip(one))
                    .Named($"Preview {one.Label}", SettingsChoices.PreviewTip(one)))))]);
        var groups = new PDGroup("", SettingsChoices.GroupHelp, null, new PDLine(SettingsChoices.GroupLabel, control: PD.H(8,
            PickerBox(store, SettingsChoices.GroupLabel, SettingsChoices.Groups, () => store.Settings.GroupRows,
                rows => store.Settings = store.Settings with { GroupRows = rows }),
            Button("Preview", store.Notifications.PreviewGroup, SettingsChoices.PreviewGroupTip)
                .Named("Preview updates in a group", SettingsChoices.PreviewGroupTip))));
        var reset = Button("Restore Defaults", () => store.Settings = SettingsChoices.WithDefaultPopups(store.Settings), SettingsChoices.RestoreTip);
        reset.HorizontalAlignment = HorizontalAlignment.Right;
        var restored = new PDGroup("", new PDBlock(Watch(store, reset, Read, next =>
        {
            if (next != previous && store.Notifications.IsPreviewShowing) store.Notifications.RefreshPreview();
            previous = next;
        }, () => !SettingsChoices.HasDefaultPopups(store.Settings))));
        return new PDPane(styles, groups, restored);
    }

    private sealed record Dot(bool Value, bool Allowed);
    private sealed record Count(bool Show);

    internal static FrameworkElement Tray(Store store)
    {
        var dot = new Live<Dot>(store, () => new(store.Settings.MenuBarDot, store.Settings.BadgeMode != BadgeMode.AllUnread),
            s => new PDToggle("Show a dot for new activity", s.Value,
                on => store.Settings = store.Settings with { MenuBarDot = on }, SettingsChoices.DotHelp(store.Settings)) { IsEnabled = s.Allowed });
        var tray = new PDGroup("", SettingsChoices.TrayHelp, null,
            Toggle(store, SettingsChoices.ShowIcon, () => store.TrayIconShown, on => store.TrayIconShown = on),
            Radio(store, SettingsChoices.CountLabel, SettingsChoices.Badges, () => store.Settings.BadgeMode,
                value => store.Settings = store.Settings with { BadgeMode = value }),
            dot, new PDBlock(WelcomeWindow.TrayButton()));
        var counted = new PDGroup(SettingsChoices.CountTitle, SettingsChoices.CountHelp, null,
            [.. NeedReason.CountOrder.Select(reason => Toggle(store, reason.SettingsLabel, () => store.Settings.BadgeReasons.Contains(reason),
                on => store.Settings = SettingsChoices.WithCounted(store.Settings, reason, on)))]);
        var count = new Live<Count>(store, () => new(store.Settings.BadgeMode == BadgeMode.NeedsMe), s =>
        {
            counted.Visibility = s.Show ? Visibility.Visible : Visibility.Collapsed;
            return counted;
        });
        return new PDPane(tray, count);
    }
}
