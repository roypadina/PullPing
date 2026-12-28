using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using PullPing.App.Parts;
using static PullPing.App.SettingViews;

namespace PullPing.App;

internal static class PhonePage
{
    private const double Column = 64;
    private const string Locked = "Windows can't unlock this one any more. Enter it again.";
    private sealed record SecretState(bool Saved, bool Unreadable);
    internal enum TestState { Ready, Sending, Sent, Failed }

    internal static FrameworkElement Make(Store store, TestState example = TestState.Ready)
    {
        var server = Field("Server", () => store.Settings.NtfyServer, value => store.Settings = store.Settings with { NtfyServer = value });
        var topic = Field("Topic", () => store.Settings.NtfyTopic, value => store.Settings = store.Settings with { NtfyTopic = value }, SettingsChoices.TopicHint);
        var test = new TestRow(store, example);
        var setup = new PDGroup("ntfy", SettingsChoices.NtfyHelp, null, server, topic,
            Secret("Access token (optional)", Keychain.NtfyTokenService, () => store.NtfyToken, value => store.NtfyToken = value),
            Secret("Fallback topic URL (optional)", Keychain.NtfyFallbackService, () => store.NtfyFallbackURL,
                value => store.NtfyFallbackURL = value, SettingsChoices.FallbackHint),
            new PDBlock(test));

        bool CanSend() => store.Settings.NotificationsEnabled && store.Settings.NtfyTopic.Length > 0;
        FrameworkElement Header(string title)
        {
            var words = PD.Text(title, PDFont.BodyStrong, PDColor.SecondaryInk);
            words.Width = Column;
            words.TextAlignment = TextAlignment.Center;
            return words;
        }
        var tableHeader = new PDLine("", control: PD.H(8, Header("Mine"), Header("Others")));
        var options = SettingsChoices.PhoneKinds.Select(kind =>
            new PDLine(kind.Label, control: PD.H(8, Tick(kind, true), Tick(kind, false))));
        var send = new PDGroup("Send to Phone", " ", null, [tableHeader, .. options]);
        return new PDPane(setup, Caption(store, send, () => SettingsChoices.PhoneHelp(store.Settings)));

        FrameworkElement Field(string title, Func<string> read, Action<string> write, string hint = "")
        {
            var field = new PDField(title, read(), _ => { }, hint, width: 300);
            return TextEdit(store, field, field.Box, read, write);
        }

        FrameworkElement Secret(string title, string key, Func<string> read, Action<string> write, string hint = "")
        {
            var field = new PDSecret(title, _ => { }, hint, width: 300);
            CommitOnExit(field.Box, () =>
            {
                using var password = field.Box.SecurePassword;
                if (password.Length == 0) return;
                var replacement = field.Box.Password;
                field.Box.Clear();
                write(replacement);
            });
            var clear = Button("Clear", () =>
            {
                field.Box.Clear();
                write("");
            }, $"Clear {title.ToLowerInvariant()}").Named($"Clear {title}");
            clear.VerticalAlignment = VerticalAlignment.Center;
            var body = PD.Fill(field, right: clear.Margin(0, 0, 16));
            return Watch(store, body, () => new SecretState(read().Length > 0, store.UnreadableSecrets.Contains(key)), s =>
            {
                var prompt = s.Saved && !s.Unreadable ? "Saved. Type to replace it" : hint;
                PDHint.SetText(field.Box, prompt);
                field.Box.Named(title, s.Unreadable ? Locked : prompt);
                field.Problem = s.Unreadable ? Locked : "";
                clear.Visibility = s.Saved && !s.Unreadable ? Visibility.Visible : Visibility.Collapsed;
            });
        }

        FrameworkElement Tick(EventKind kind, bool mine)
        {
            bool Read() => (mine ? store.Settings.PhoneMine : store.Settings.PhoneOthers).Contains(kind);
            var box = new TriState($"{kind.Label}, {(mine ? "mine" : "others")}", Read(),
                on => store.Settings = SettingsChoices.WithPhone(store.Settings, kind, mine, on))
            {
                Content = null, HorizontalAlignment = HorizontalAlignment.Center
            };
            return new Border { Child = Watch(store, box, Read, value => box.Value = value, CanSend), Width = Column };
        }
    }

    private sealed class TestRow : StackPanel
    {
        private TestState state;
        private readonly Store store;
        private readonly PDButton send;
        private readonly ContentControl result;

        internal TestRow(Store store, TestState example)
        {
            this.store = store;
            state = example;
            send = Button("Send Test Notification", Send, SettingsChoices.TestTip);
            send.HorizontalAlignment = HorizontalAlignment.Left;
            result = new ContentControl { Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            Children.Add(Watch(store, send, () => CanTest, _ => { }, () => CanTest));
            Children.Add(result);
            Paint();
        }

        private async void Send()
        {
            if (state == TestState.Sending) return;
            state = TestState.Sending;
            Paint();
            bool sent;
            try { sent = await store.SendTestPush(); }
            catch (Exception) { sent = false; }
            state = sent ? TestState.Sent : TestState.Failed;
            Paint();
            if (IsVisible) store.Windows.Announce(sent ? SettingsChoices.TestSent : SettingsChoices.TestFailed);
        }

        private void Paint()
        {
            PaintEnabled();
            result.Content = state switch
            {
                TestState.Sending => Working("Sending…").Margin(0, 8),
                TestState.Sent => new PDBanner(SettingsChoices.TestSent, PDGlyph.Check, PDRole.Ready).Margin(0, 8),
                TestState.Failed => Problem(SettingsChoices.TestFailed).Margin(0, 8),
                _ => null,
            };
        }

        private bool CanTest => state != TestState.Sending && store.Settings.NtfyTopic.Length > 0;
        private void PaintEnabled() => send.IsEnabled = CanTest;
    }
}
