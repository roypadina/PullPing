using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

internal static class RemindSheet
{
    internal const int Width = 420;

    internal static PDWindow Window(Window owner, Store store, ValueSet<string> ids)
    {
        PDWindow? window = null;
        window = new PDWindow("Remind Me", Content(store, ids, () => window!.Close()), Width)
        {
            Owner = owner, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        return window;
    }

    internal static FrameworkElement Content(Store store, ValueSet<string> ids, Action close)
    {
        var picker = new DateTimePicker("Remind me", RemindText.Proposed(store, ids), store.Clock.Now, _ => { });
        void Set()
        {
            var now = store.Clock.Now;
            store.SetReminder(ids, picker.Value < now ? now : picker.Value);
            close();
        }
        var set = new PDButton("Set Reminder", Set, "Set this reminder (Enter)", PDButtonKind.Filled, small: true) { IsDefault = true };
        var cancel = new PDButton("Cancel", close, "Close the reminder sheet (Esc)", small: true).Cancel();
        var clear = RemindText.HasReminder(store, ids) ? new PDButton("Clear Reminder", () =>
        {
            store.SetReminder(ids, null);
            close();
        }, "Clear this reminder", small: true) { HorizontalAlignment = HorizontalAlignment.Left } : null;

        var title = RemindText.Title(store, ids);
        var sheet = new PDSetupSheet(title, "", picker, [cancel, set], leading: clear);
        if (sheet.Children[0] is Border { Child: PDStack words })
            words.Swap(0, MainLook.Said(title, PDFont.Sentence, lines: 2).Heading(1));
        KeyboardNavigation.SetTabIndex(sheet.Children[2], 0);
        KeyboardNavigation.SetTabIndex(sheet.Children[1], 1);
        if (clear is not null) clear.TabIndex = 0;

        // The picker commits a typed date or time on Enter before the dialog accepts it.
        picker.AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || args.OriginalSource is not TextBox) return;
            args.Handled = true;
            Set();
        }), handledEventsToo: true);
        return sheet;
    }
}
