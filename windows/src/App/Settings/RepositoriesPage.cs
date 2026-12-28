using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PadinaDesign;
using PullPing.App.Parts;
using static PullPing.App.SettingViews;

namespace PullPing.App;

internal static class RepositoriesPage
{
    private sealed record EventsState(ValueList<string> Patterns, bool Own);
    private sealed record GroupState(bool Show);

    internal static FrameworkElement Make(Store store)
    {
        FrameworkElement Track(string title, Func<bool> get, Func<bool, AppSettings> set) =>
            Toggle(store, title, get, on => { store.Settings = set(on); store.Refresh(); });
        var watch = new PDGroup(RepositoryText.WatchTitle, RepositoryText.WatchHelp, null,
            Track("Track Issues", () => store.Settings.TrackIssues, on => store.Settings with { TrackIssues = on }),
            Track("Track Pull Requests", () => store.Settings.TrackPullRequests, on => store.Settings with { TrackPullRequests = on }),
            Track("Track Discussions", () => store.Settings.TrackDiscussions, on => store.Settings with { TrackDiscussions = on }));
        var rows = new SettingsRows<string>(RepositoryText.WatchedTitle, repo => RepoRow(store, repo));
        var list = new Live<Rows<string>>(store, () => new(store.Settings.WatchedIssueRepos), s =>
        {
            rows.Set(s);
            return rows;
        });

        var watched = new PDGroup(RepositoryText.WatchedTitle, RepositoryText.WatchedHelp, null,
            MineRow(store), list, AddField(store), Exclusions(store));
        var active = new Live<GroupState>(store, () => new(!RepositoryText.NothingTracked(store.Settings)), s =>
        {
            foreach (var child in LogicalTreeHelper.GetChildren(watched).OfType<Border>()) child.IsEnabled = s.Show;
            return watched;
        });

        var otherRows = new SettingsRows<string>(RepositoryText.OthersTitle,
            repo => RepositoryLine(repo, Events(store, repo, () => [repo])));
        var others = new PDGroup(RepositoryText.OthersTitle, otherRows);
        var otherList = new Live<Rows<string>>(store, () => new(RepositoryText.Others(store.Settings, store.Accounts)), s =>
        {
            otherRows.Set(s);
            return s.Count == 0 ? new Border { Visibility = Visibility.Collapsed } : others;
        });

        var mutedRows = new SettingsRows<string>(RepositoryText.MutedTitle, repo => RepositoryLine(repo,
            Button("Unmute", () => store.SetReposMuted([repo], false), "Let it notify and count again").Named($"Unmute {repo}")));
        var empty = new PDNothing(RepositoryText.MutedNone);
        var mutedBody = PD.V(0, mutedRows, empty);
        var muted = new Live<Rows<string>>(store, () => new(store.MutedRepos), s =>
        {
            mutedRows.Set(s);
            empty.Visibility = s.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            return mutedBody;
        });
        return new PDPane(watch, active, otherList, new PDGroup(RepositoryText.MutedTitle, RepositoryText.MutedHelp, null, muted));
    }

    private static FrameworkElement MineRow(Store store)
    {
        var on = new CheckBox().Named("Watch my repositories");
        on.SetResourceReference(FrameworkElement.StyleProperty, "PD.Switch");
        on.Click += (_, _) =>
        {
            store.Settings = store.Settings with { WatchOwnedIssues = on.IsChecked == true };
            store.Refresh();
        };
        bool Enabled() => store.Settings.WatchOwnedIssues;
        return RepositoryLine(RepositoryText.Mine, PD.H(8,
            PickerBox(store, $"Notify about, {RepositoryText.Mine}", RepositoryText.Levels, () => store.Settings.EverythingInMine,
                value => { store.Settings = store.Settings with { EverythingInMine = value }; store.ApplyLevels(); }, Enabled),
            Events(store, RepositoryText.Mine, () => RepositoryText.MinePatterns(store.Accounts), Enabled),
            Watch(store, on, Enabled, value => on.IsChecked = value)));
    }

    private static FrameworkElement RepoRow(Store store, string repo)
    {
        var remove = PDButton.OnlyIcon(PDGlyph.Remove, $"Stop watching {repo}", () =>
        {
            store.Settings = RepositoryText.Without(store.Settings, repo);
            store.ApplyLevels();
            store.Refresh();
        }, PDButtonKind.Quiet);
        return RepositoryLine(repo, PD.H(8,
            PickerBox(store, $"Notify about, {repo}", RepositoryText.Levels, () => store.Settings.EverythingRepos.Contains(repo),
                value => { store.Settings = RepositoryText.WithEverything(store.Settings, repo, value); store.ApplyLevels(); }),
            Events(store, repo, () => [repo]), remove));
    }

    private static FrameworkElement RepositoryLine(string name, FrameworkElement controls) =>
        new PDBlock(PD.Fill(Said(name, PDFont.BodyStrong).Margin(0, 0, 14), right: controls));

    private static FrameworkElement AddField(Store store)
    {
        PDField field = null!;
        void Commit(string text)
        {
            // A pointer click may first commit the field by taking its focus.
            if (Text.TrimSpaces(text).Length == 0) return;
            var (settings, rejected) = RepositoryText.Adding(store.Settings, text);
            field.Problem = RepositoryText.NotAdded(rejected);
            if (settings == store.Settings) return;
            store.Settings = settings;
            store.Refresh();
        }
        var add = Button("Add", () =>
        {
            Commit(field.Box.Text);
            field.Box.Clear();
        }, RepositoryText.AddTip);
        add.IsEnabled = false;
        field = new PDField("Add Repository", "", value => add.IsEnabled = Text.TrimSpaces(value).Length > 0,
            RepositoryText.AddHint, width: 270, button: add);
        return TextEdit(store, field, field.Box, () => "", Commit);
    }

    private static FrameworkElement Exclusions(Store store)
    {
        string Read() => RepositoryText.ExcludedText(store.Settings);
        var field = new PDField("Excluded Repositories", Read(), _ => { }, RepositoryText.ExcludedHint, width: 300);
        return TextEdit(store, field, field.Box, Read, text =>
        {
            var (settings, rejected) = RepositoryText.Excluding(store.Settings, text);
            field.Problem = RepositoryText.NotExcluded(rejected);
            if (settings == store.Settings) return;
            store.Settings = settings;
            store.ApplyLevels();
            store.Refresh();
        });
    }

    private static FrameworkElement Events(Store store, string title, Func<ValueList<string>> patterns, Func<bool>? enabled = null)
    {
        PDButton opener = null!;
        Popup? popup = null;
        void Open()
        {
            if (popup is { IsOpen: true }) return;
            popup = new Popup { Child = EventList(store, title, patterns), PlacementTarget = opener, Placement = PlacementMode.Right, StaysOpen = false };
            var body = (FrameworkElement)popup.Child;
            popup.Opened += (_, _) => body.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            popup.Closed += (_, _) => popup = null;
            body.PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                e.Handled = true;
                if (popup is not null) popup.IsOpen = false;
                opener.Focus();
            };
            opener.Unloaded += Close;
            popup.Closed += (_, _) => opener.Unloaded -= Close;
            popup.IsOpen = true;

            void Close(object sender, RoutedEventArgs e)
            {
                if (popup is not null) popup.IsOpen = false;
            }
        }

        opener = Button(RepositoryText.EventsTitle(store.Settings, patterns()), Open, RepositoryText.EventsTip);
        return Watch(store, opener, () => new EventsState(patterns(), RepositoryText.HasOwnEvents(store.Settings, patterns())), _ =>
        {
            opener.Label(RepositoryText.EventsTitle(store.Settings, patterns()));
            opener.Named($"Events, {title}", RepositoryText.EventsTip);
        }, enabled);
    }

    internal static FrameworkElement EventList(Store store, string title, Func<ValueList<string>> patterns)
    {
        bool Read() => RepositoryText.HasOwnEvents(store.Settings, patterns());
        RadioGroup<bool> radio = null!;
        radio = Radios("Events", RepositoryText.Lists, Read(), on =>
        {
            store.Settings = RepositoryText.WithOwnEvents(store.Settings, patterns(), on);
            radio.Value = Read();
        });
        var boxes = Enum.GetValues<UpdateGroup>().Select(kind =>
        {
            bool? Ticked() => RepositoryText.Ticked(store.Settings, patterns(), kind);
            var box = new TriState(kind.Title, Ticked(),
                on => store.Settings = RepositoryText.WithTicked(store.Settings, patterns(), kind, on));
            return Watch(store, box, Ticked, value => box.Value = value, Read);
        });
        var face = PD.V(10, Said(title, PDFont.Title).Heading(1), Watch(store, radio, Read, on => radio.Value = on),
            PD.V(4, [.. boxes]).Margin(20));
        var panel = PD.Box(face, PDColor.Window, PDRadius.Group, 16, 16, PDColor.Stroke);
        panel.Width = 320;
        KeyboardNavigation.SetTabNavigation(panel, KeyboardNavigationMode.Cycle);
        return panel;
    }
}
