using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PadinaDesign;

namespace PullPing.App.Parts;

internal sealed class OrderList : Grid
{
    public sealed record Row(string Name, UIElement Content, Func<IEnumerable<PDMenuEntry?>>? Menu = null);

    private const string DragFormat = nameof(OrderList);
    private const string MoveHelp = "Alt+Up or Alt+Down to reorder. Menu key for actions.";
    private readonly ListBox _list = new();
    private readonly Border _line = new()
    {
        Height = 2, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Visibility = Visibility.Collapsed
    };
    private readonly Action<IReadOnlyList<Row>> _changed;
    private RowItem? _candidate, _dragged;
    private string? _dragToken;
    private Point _start;
    private ContextMenu? _menu;

    public OrderList(string name, IEnumerable<Row> rows, Action<IReadOnlyList<Row>> changed)
    {
        _changed = changed;
        _list.SetResourceReference(StyleProperty, "PD.List");
        _list.Named(name, MoveHelp);
        _list.AllowDrop = true;
        _line.SetResourceReference(Border.BackgroundProperty, PDColor.Accent);
        Children.Add(_list);
        Children.Add(_line);
        SetRows(rows);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public IReadOnlyList<Row> Rows => _list.Items.OfType<RowItem>().Select(item => item.Row).ToArray();

    public void SetRows(IEnumerable<Row> rows)
    {
        var next = rows.ToArray();
        var selected = (_list.SelectedItem as RowItem)?.Row.Content;
        var focused = _list.IsKeyboardFocusWithin;
        CloseMenu();
        _candidate = null;
        _dragged = null;
        HideLine();
        foreach (RowItem item in _list.Items) item.DetachContent();
        _list.Items.Clear();
        foreach (var row in next)
        {
            var item = new RowItem(row);
            _list.Items.Add(item);
            if (ReferenceEquals(row.Content, selected)) _list.SelectedItem = item;
        }
        if (focused) (_list.SelectedItem as RowItem)?.Focus();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _list.PreviewMouseLeftButtonDown += OnMouseDown;
        _list.PreviewMouseLeftButtonUp += OnMouseUp;
        _list.PreviewMouseMove += OnMouseMove;
        _list.PreviewDragOver += OnDragOver;
        _list.DragLeave += OnDragLeave;
        _list.PreviewDrop += OnDrop;
        _list.PreviewKeyDown += OnKey;
        _list.ContextMenuOpening += OnContextMenu;
        IsEnabledChanged += OnEnabledChanged;
        UpdateEnabled();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _list.PreviewMouseLeftButtonDown -= OnMouseDown;
        _list.PreviewMouseLeftButtonUp -= OnMouseUp;
        _list.PreviewMouseMove -= OnMouseMove;
        _list.PreviewDragOver -= OnDragOver;
        _list.DragLeave -= OnDragLeave;
        _list.PreviewDrop -= OnDrop;
        _list.PreviewKeyDown -= OnKey;
        _list.ContextMenuOpening -= OnContextMenu;
        IsEnabledChanged -= OnEnabledChanged;
        CloseMenu();
        _candidate = null;
        _dragged = null;
        HideLine();
    }

    private void OnEnabledChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateEnabled();

    private void UpdateEnabled()
    {
        Opacity = IsEnabled ? 1 : 0.6;
        if (!IsEnabled) CloseMenu();
    }

    private RowItem? RowFrom(object? source) =>
        source is DependencyObject obj ? ItemsControl.ContainerFromElement(_list, obj) as RowItem : null;

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _candidate = null;
        if (RowFrom(e.OriginalSource) is not { } row || !row.Handle.IsMouseOver) return;
        _candidate = row;
        _start = e.GetPosition(_list);
        row.Focus();
        row.IsSelected = true;
        e.Handled = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e) => _candidate = null;

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) _candidate = null;
        if (_candidate is not { } row || _list.Items.Count < 2) return;
        var at = e.GetPosition(_list);
        if (Math.Abs(at.X - _start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(at.Y - _start.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _candidate = null;
        _dragged = row;
        _dragToken = Guid.NewGuid().ToString();
        try { DragDrop.DoDragDrop(row, new DataObject(DragFormat, _dragToken, autoConvert: false), DragDropEffects.Move); }
        finally
        {
            _dragged = null;
            _dragToken = null;
            HideLine();
        }
    }

    private (int Index, double Line) Insertion(double at)
    {
        var line = 0d;
        for (var index = 0; index < _list.Items.Count; index++)
        {
            var row = (RowItem)_list.Items[index];
            var top = row.TranslatePoint(new Point(), this).Y;
            if (at < top + row.ActualHeight / 2) return (index, top);
            line = top + row.ActualHeight;
        }
        return (_list.Items.Count, line);
    }

    private RowItem? Dragged(DragEventArgs e) =>
        _dragged is { } row && e.Data.GetData(DragFormat, autoConvert: false) is string token && token == _dragToken ? row : null;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (Dragged(e) is not { } row) return;
        var from = _list.Items.IndexOf(row);
        var (index, line) = Insertion(e.GetPosition(this).Y);
        if (index == from || index == from + 1) { HideLine(); return; }
        _line.Margin = new Thickness(5, Math.Clamp(line - 1, 0, Math.Max(0, ActualHeight - 2)), 5, 0);
        _line.Visibility = Visibility.Visible;
        e.Effects = DragDropEffects.Move;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => HideLine();

    private void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        HideLine();
        if (Dragged(e) is not { } row) return;
        var from = _list.Items.IndexOf(row);
        var (index, _) = Insertion(e.GetPosition(this).Y);
        if (Move(row, index > from ? index - 1 : index)) e.Effects = DragDropEffects.Move;
    }

    private void HideLine() => _line.Visibility = Visibility.Collapsed;

    private void OnKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (RowFrom(e.OriginalSource) is not { } row) return;
        if (key == Key.Apps && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (!e.IsRepeat) ShowMenu(row, PlacementMode.Bottom);
            return;
        }
        if (key is not (Key.Up or Key.Down) || Keyboard.Modifiers != ModifierKeys.Alt) return;
        e.Handled = true;
        Move(row, _list.Items.IndexOf(row) + (key == Key.Up ? -1 : 1));
    }

    private void OnContextMenu(object sender, ContextMenuEventArgs e)
    {
        if (e.Handled || RowFrom(e.OriginalSource) is not { } row) return;
        e.Handled = true;
        ShowMenu(row, e.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint);
    }

    private void ShowMenu(RowItem row, PlacementMode placement)
    {
        CloseMenu();
        var index = _list.Items.IndexOf(row);
        var entries = new List<PDMenuEntry?>
        {
            new("Move Up", () => Move(row, _list.Items.IndexOf(row) - 1), "Alt+Up", Enabled: index > 0),
            new("Move Down", () => Move(row, _list.Items.IndexOf(row) + 1), "Alt+Down", Enabled: index < _list.Items.Count - 1)
        };
        if (row.Row.Menu?.Invoke().ToArray() is { Length: > 0 } extra)
        {
            entries.Add(null);
            entries.AddRange(extra);
        }

        _menu = PDMenu.Make(entries);
        _menu.PlacementTarget = row;
        _menu.FlowDirection = row.FlowDirection;
        _menu.Placement = placement;
        _menu.Closed += OnMenuClosed;
        _menu.IsOpen = true;
    }

    private void OnMenuClosed(object sender, RoutedEventArgs e) => CloseMenu();

    private void CloseMenu()
    {
        if (_menu is not { } menu) return;
        _menu = null;
        menu.Closed -= OnMenuClosed;
        menu.IsOpen = false;
        menu.PlacementTarget = null;
    }

    private bool Move(RowItem row, int to)
    {
        var from = _list.Items.IndexOf(row);
        if (from < 0 || to < 0 || to >= _list.Items.Count || to == from) return false;
        var focused = Keyboard.FocusedElement;
        var inRow = RowFrom(focused) == row;
        _list.Items.RemoveAt(from);
        _list.Items.Insert(to, row);
        _list.SelectedItem = row;
        _list.ScrollIntoView(row);
        _list.UpdateLayout();
        if (!inRow || focused is null || Keyboard.Focus(focused) != focused) row.Focus();
        _changed(Rows);
        return true;
    }

    private sealed class RowItem : ListBoxItem
    {
        private readonly DockPanel _face;
        public Row Row { get; }
        public Border Handle { get; }

        public RowItem(Row row)
        {
            Row = row;
            Handle = PD.Box(PD.Icon("\uE76F", 14, PDColor.SecondaryInk), PDColor.Soft, PDRadius.Field, 6, 3);
            Handle.Cursor = Cursors.SizeNS;
            Handle.VerticalAlignment = VerticalAlignment.Center;
            Handle.Margin = new Thickness(0, 0, 8, 0);
            Handle.Tip("Drag to reorder");
            Content = _face = PD.Fill(row.Content, left: Handle);
            ContextMenu = new ContextMenu();
            SetResourceReference(StyleProperty, "PD.CardItem");
            this.Named(row.Name, MoveHelp);
        }

        public void DetachContent() => _face.Children.Remove(Row.Content);
    }
}
