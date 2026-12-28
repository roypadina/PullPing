using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

internal static class SettingViews
{
    private sealed record View<T>(T Value, bool Enabled);
    private static readonly DependencyProperty CommitProperty =
        DependencyProperty.RegisterAttached("Commit", typeof(Action), typeof(SettingViews));

    // Keep the same control when settings arrive from the command line or another window.
    internal static FrameworkElement Watch<T>(Store store, FrameworkElement control, Func<T> read, Action<T> show,
        Func<bool>? enabled = null) =>
        new Live<View<T>>(store, () => new(read(), enabled?.Invoke() ?? true), s =>
        {
            show(s.Value);
            control.IsEnabled = s.Enabled;
            return control;
        });

    internal static FrameworkElement Toggle(Store store, string title, Func<bool> read, Action<bool> write,
        Func<bool>? enabled = null)
    {
        var toggle = new PDToggle(title, read(), write);
        return Watch(store, toggle, read, on => toggle.On = on, enabled);
    }

    internal static FrameworkElement Picker<T>(Store store, string title, IEnumerable<(T Value, string Words)> choices,
        Func<T> read, Action<T> write, Func<bool>? enabled = null) =>
        new PDLine(title, control: PickerBox(store, title, choices, read, write, enabled));

    internal static FrameworkElement PickerBox<T>(Store store, string name, IEnumerable<(T Value, string Words)> choices,
        Func<T> read, Action<T> write, Func<bool>? enabled = null)
    {
        var box = new ComboBox { MaxWidth = 300 }.Named(name).Tip(name);
        var values = choices.ToArray();
        foreach (var (_, words) in values) box.Items.Add(new ComboBoxItem { Content = words });
        var updating = false;
        box.SelectionChanged += (_, _) =>
        {
            if (!updating && box.SelectedIndex >= 0) write(values[box.SelectedIndex].Value);
        };
        return Watch(store, box, read, value =>
        {
            updating = true;
            box.SelectedIndex = Array.FindIndex(values, x => EqualityComparer<T>.Default.Equals(value, x.Value));
            updating = false;
        }, enabled);
    }

    internal static RadioGroup<T> Radios<T>(string title, IEnumerable<(T Value, string Words)> choices, T value, Action<T> write) =>
        new(title, choices.Select(x => new RadioGroup<T>.Option(x.Value, x.Words)), value, write);

    internal static FrameworkElement Radio<T>(Store store, string title, IEnumerable<(T Value, string Words)> choices,
        Func<T> read, Action<T> write)
    {
        var radio = Radios(title, choices, read(), write);
        return new PDLine(title, control: Watch(store, radio, read, value => radio.Value = value));
    }

    internal static FrameworkElement Caption(Store store, PDGroup group, Func<string> read)
    {
        var words = group.Children.OfType<TextBlock>().Single();
        return Watch(store, group, read, caption =>
        {
            group.Caption = caption;
            words.Visibility = caption.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    internal static FrameworkElement TextEdit(Store store, FrameworkElement line, TextBox box, Func<string> read,
        Action<string> save)
    {
        var dirty = false;
        var syncing = false;
        void Show(string text)
        {
            if (box.Text == text) return;
            syncing = true;
            box.Text = text;
            syncing = false;
        }
        box.TextChanged += (_, _) => { if (!syncing) dirty = true; };
        void Commit()
        {
            if (dirty)
            {
                dirty = false;
                save(box.Text);
            }
            Show(read());
        }
        CommitOnExit(box, Commit);
        return Watch(store, line, read, value =>
        {
            if (!dirty && !box.IsKeyboardFocusWithin) Show(value);
        });
    }

    internal static void CommitOnExit(FrameworkElement field, Action commit)
    {
        field.SetValue(CommitProperty, commit);
        field.LostKeyboardFocus += (_, _) => commit();
        field.Unloaded += (_, _) => commit();
        field.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            commit();
        };
    }

    internal static void CommitFocused(Window window)
    {
        if (FocusManager.GetFocusedElement(window) is FrameworkElement field && field.GetValue(CommitProperty) is Action commit)
            commit();
    }

    internal static PDSetupSheet FormFirst(PDSetupSheet sheet)
    {
        // The sheet docks its footer before its body. Tab goes through the form first.
        KeyboardNavigation.SetTabIndex(sheet.Children[1], 1);
        KeyboardNavigation.SetTabNavigation(sheet.Children[1], KeyboardNavigationMode.Local);
        KeyboardNavigation.SetTabIndex(sheet.Children[2], 0);
        KeyboardNavigation.SetTabNavigation(sheet.Children[2], KeyboardNavigationMode.Local);
        return sheet;
    }

    internal static PDButton Button(string text, Action click, string tip, PDButtonKind kind = PDButtonKind.Quiet) =>
        new(text, click, tip, kind, small: true);

    internal static TextBlock Said(string words, PDFont font, string color = PDColor.Ink, int lines = 1) =>
        PD.Said(words, font, color, lines: lines).Tip(words);

    internal static PDBanner Problem(string words) => new(words, PDGlyph.Warning, PDRole.Fix);
    internal static FrameworkElement Working(string words) =>
        PD.Fill(PD.Text(words, PDFont.Meta, PDColor.SecondaryInk, wrap: true), left: new ProgressBar
        {
            IsIndeterminate = true, Width = 28, Height = 4, VerticalAlignment = VerticalAlignment.Center
        }.Color(Control.ForegroundProperty, PDColor.Accent).Margin(0, 0, 8)).Named(words);
}

/// <summary>Setting rows contain their own tab stops. Incremental updates leave the other rows and their editors in place.</summary>
internal sealed class SettingsRows<T> : ItemsControl where T : notnull
{
    private readonly ObservableCollection<T> rows = [];
    private readonly Func<T, FrameworkElement> make;

    internal SettingsRows(string title, Func<T, FrameworkElement> make)
    {
        this.make = make;
        this.Named(title);
        Focusable = false;
        ItemsSource = rows;
        ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        VirtualizingPanel.SetScrollUnit(this, ScrollUnit.Pixel);
        VirtualizingPanel.SetIsVirtualizing(this, true);

        var scroll = new FrameworkElementFactory(typeof(RowScroll));
        scroll.SetValue(FocusableProperty, false);
        scroll.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        Template = new ControlTemplate(typeof(ItemsControl)) { VisualTree = scroll };
    }

    internal void Set(Rows<T> next)
    {
        for (var i = rows.Count - 1; i >= 0; i--)
            if (!next.Contains(rows[i])) rows.RemoveAt(i);
        for (var i = 0; i < next.Count; i++)
        {
            if (i < rows.Count && EqualityComparer<T>.Default.Equals(rows[i], next[i])) continue;
            var at = rows.IndexOf(next[i]);
            if (at >= 0) rows.Move(at, i);
            else rows.Insert(i, next[i]);
        }
        MaxHeight = next.Count > 60 ? 420 : double.PositiveInfinity;
        Visibility = next.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    protected override DependencyObject GetContainerForItemOverride() =>
        new ContentControl { Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        var host = (ContentControl)element;
        host.Content = new Border { Child = make((T)item), BorderThickness = new Thickness(0, 0, 0, 1) }
            .Color(Border.BorderBrushProperty, PDColor.Stroke);
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item) =>
        ((ContentControl)element).Content = null;

    // At the ends, the wheel keeps scrolling the surrounding pane.
    public sealed class RowScroll : ScrollViewer
    {
        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            if (e.Delta > 0 ? VerticalOffset > 0 : VerticalOffset < ScrollableHeight) base.OnMouseWheel(e);
        }
    }
}
