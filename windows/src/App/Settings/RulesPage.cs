using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PadinaDesign;

namespace PullPing.App;

internal static class RulesPage
{
    private sealed record Selection(Guid Id, bool On);
    private sealed record ListState(Rows<RuleRow> Rows, Guid Selected, bool On);

    internal static FrameworkElement Make(Store store, Window owner)
    {
        var editing = store.Editing;
        var changes = new RuleChanges(store);
        var list = new SettingsRows<Guid, RuleRow>(SettingsPages.Rules, BuildRow);
        var remove = PDButton.OnlyIcon(PDGlyph.Remove, "Remove Rule", () =>
        {
            if (list.SelectedItem is SettingsRows<Guid, RuleRow>.Entry { Key: var id }) Remove(id);
        }, PDButtonKind.Quiet, 13);
        var bar = new Border
        {
            Child = PD.H(8, PDButton.OnlyIcon(PDGlyph.Add, "Add Rule", editing.Add, PDButtonKind.Quiet, 13), remove),
            Padding = new Thickness(12, 9, 12, 10), BorderThickness = new Thickness(0, 1, 0, 0)
        }.Color(Border.BorderBrushProperty, PDColor.Stroke);
        var box = new Border
        {
            Width = 220, Margin = new Thickness(20, 4, 0, 18), CornerRadius = new CornerRadius(PDRadius.Group),
            Child = PD.Fill(list, bottom: bar)
        }.Color(Border.BackgroundProperty, PDColor.Soft);
        KeyboardNavigation.SetTabNavigation(box, KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(list, 0);
        KeyboardNavigation.SetTabIndex(bar, 1);
        var filling = false;
        list.SelectionChanged += (_, _) =>
        {
            if (!filling && list.SelectedItem is SettingsRows<Guid, RuleRow>.Entry { Key: var id }) editing.Selected = id;
        };
        list.PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Delete &&
                list.SelectedItem is SettingsRows<Guid, RuleRow>.Entry { Key: var id } && id != Automation.HandlerID)
            {
                e.Handled = true;
                if (!e.IsRepeat) Remove(id);
            }
        };
        var master = new Live<ListState>(changes, () => new(new(RuleText.Rows(store)), editing.Shown(store), store.AutomationsEnabled), s =>
        {
            filling = true;
            try
            {
                list.Set(s.Rows, row => row.Id);
                var selected = list.Find(s.Selected);
                if (list.SelectedItem != selected)
                {
                    list.SelectedItem = selected;
                    if (selected is not null) list.ScrollIntoView(selected);
                }
            }
            finally { filling = false; }
            remove.IsEnabled = s.Selected != Automation.HandlerID;
            box.IsEnabled = s.On;
            return box;
        });

        Guid? shown = null;
        FrameworkElement? editor = null;
        var detail = new Live<Selection>(changes, () => new(editing.Shown(store), store.AutomationsEnabled), s =>
        {
            if (shown != s.Id)
            {
                shown = s.Id;
                editor = RuleEditor.Make(store, s.Id, changes);
            }
            editor!.IsEnabled = s.On;
            return editor;
        });
        var off = new Live<EnabledState>(changes, () => new(store.AutomationsEnabled), s =>
            PD.Text(RuleText.Off, PDFont.Caption, PDColor.SecondaryInk, wrap: true).Margin(24, 0, 24, 8)
                .ShowWhen(!s.On));
        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        split.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(detail, 1);
        split.Children.Add(master);
        split.Children.Add(detail);
        return PD.Fill(split, top: off);

        FrameworkElement BuildRow(RuleRow row)
        {
            var title = PD.Said(row.Title, PDFont.BodyStrong).Tip(row.Title);
            var summary = PD.Said(row.Line, row.Unsaved ? PDFont.SmallStrong : PDFont.Small,
                row.Unsaved ? PDColor.RoleInk(PDRole.Turn) : PDColor.SecondaryInk).Tip(row.Line);
            var toggle = row.On is { } on
                ? Switch($"{row.Title}, enabled", on, value => editing.SetEnabled(row.Id, value, store), on ? "On" : "Off")
                : null;
            var face = PD.V(1, title, PD.Fill(summary, right: toggle?.Margin(8, 0, 0)));
            face.Named(row.Title, row.Line).Tip(row.Tip);
            if (row.Removable)
                face.ContextMenu = PDMenu.Make([new("Remove…", () => Remove(row.Id))]);
            return face;
        }

        void Remove(Guid id)
        {
            if (id == Automation.HandlerID || editing.RemoveEmpty(id, store)) return;
            var rule = editing.Rules(store).FirstOrDefault(x => x.Id == id);
            if (rule is not null && PDWindow.Ask(owner, RuleText.RemoveTitle(rule), RuleText.RemoveText, "Remove", danger: true))
                editing.Remove(id, store);
        }
    }

    internal static CheckBox Switch(string name, bool value, Action<bool> changed, string tip)
    {
        var box = new CheckBox { IsChecked = value, VerticalAlignment = VerticalAlignment.Center };
        box.SetResourceReference(FrameworkElement.StyleProperty, "PD.Switch");
        box.Named(name).Tip(tip);
        box.Click += (_, _) => changed(box.IsChecked == true);
        return box;
    }

    private sealed class RuleChanges(Store store) : IChanges
    {
        public event Action? Changed
        {
            add { store.Changed += value; store.Editing.Changed += value; }
            remove { store.Changed -= value; store.Editing.Changed -= value; }
        }
    }

    private sealed record EnabledState(bool On);
}

/// <summary>Keep equal list rows, their controls and the scroll viewer across updates.</summary>
internal sealed class SettingsRows<TKey, TRow> : ListBox where TKey : notnull
{
    internal sealed class Entry(TKey key, TRow data)
    {
        internal TKey Key { get; } = key;
        internal TRow Data { get; set; } = data;
        internal FrameworkElement? Face { get; set; }
        internal ContextMenu? Menu { get; set; }
    }

    private readonly Dictionary<TKey, Entry> items = [];
    private readonly ObservableCollection<Entry> visible = [];
    private readonly Func<TRow, FrameworkElement> make;

    internal SettingsRows(string title, Func<TRow, FrameworkElement> make)
    {
        this.make = make;
        this.Named(title);
        Padding = new Thickness(0, 5, 0, 5);
        SetResourceReference(StyleProperty, "PD.List");
        SetResourceReference(ItemContainerStyleProperty, "PD.CardItem");
        ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        ScrollViewer.SetCanContentScroll(this, true);
        VirtualizingPanel.SetIsVirtualizing(this, true);
        VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
        var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
        scroll.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scroll.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroll.SetValue(FocusableProperty, false);
        scroll.SetValue(PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        Template = new ControlTemplate(typeof(ListBox)) { VisualTree = scroll };
        ItemsSource = visible;
        PreviewKeyDown += (_, e) =>
        {
            var select = Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.Space or Key.Enter ||
                Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter;
            if (!select || e.OriginalSource is not ListBoxItem item) return;
            item.IsSelected = true;
            e.Handled = true;
        };
    }

    internal Entry? Find(TKey key) => items.GetValueOrDefault(key);

    internal void Set(Rows<TRow> rows, Func<TRow, TKey> key)
    {
        var wanted = rows.Select(key).ToHashSet();
        var focus = LiveFocus.Capture(this);
        foreach (var gone in items.Keys.Where(x => !wanted.Contains(x)).ToArray())
        {
            visible.Remove(items[gone]);
            items.Remove(gone);
        }
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var id = key(row);
            if (!items.TryGetValue(id, out var entry))
            {
                var item = new Entry(id, row);
                items.Add(id, item);
                visible.Insert(i, item);
                continue;
            }

            if (!EqualityComparer<TRow>.Default.Equals(entry.Data, row))
            {
                entry.Data = row;
                entry.Face = null;
                if (ItemContainerGenerator.ContainerFromItem(entry) is ListBoxItem item)
                    SetFace(item, entry);
            }
            if (visible[i] != entry) visible.Move(visible.IndexOf(entry), i);
        }
        focus?.Restore(this);
    }

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        SetFace((ListBoxItem)element, (Entry)item);
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        var row = (ListBoxItem)element;
        row.Content = null;
        row.ClearValue(ContextMenuProperty);
        base.ClearContainerForItemOverride(element, item);
    }

    private void SetFace(ListBoxItem item, Entry entry)
    {
        if (entry.Face is null)
        {
            var face = make(entry.Data);
            entry.Menu = face.ContextMenu;
            face.ContextMenu = null;
            entry.Face = face;
        }
        item.Content = entry.Face;
        item.ContextMenu = entry.Menu;
        item.Named(AutomationProperties.GetName(entry.Face), AutomationProperties.GetHelpText(entry.Face));
        AutomationProperties.SetAutomationId(item, entry.Key.ToString() ?? "");
    }
}

internal static class SettingsRows
{
    internal static T ShowWhen<T>(this T control, bool show) where T : UIElement
    {
        control.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        return control;
    }

    internal static void FocusWhenLoaded(FrameworkElement element)
    {
        element.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (element.IsVisible) element.Focus(); });
    }
}
