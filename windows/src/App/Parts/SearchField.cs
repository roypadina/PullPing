using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace PullPing.App.Parts;

internal sealed class SearchField : Border
{
    private readonly TextBox _box;
    private readonly Button _clear;
    private readonly Action<string> _changed;
    private readonly PDLater _later;
    private string _reported;
    private bool _setting;

    public SearchField(string name, string value, Action<string> changed, string hint = "")
    {
        (_changed, _reported) = (changed, value);
        _box = new TextBox { MinWidth = 96, Padding = new Thickness(8, 4, 34, 4), FontFamily = PDFont.Body.Family, FontSize = PDFont.Body.Size }.Named(name);
        PDHint.SetText(_box, hint);
        _clear = new Button { Content = PD.Icon(PDGlyph.Close, 12, PDColor.SecondaryInk), Width = 30, Height = 28 };
        _clear.SetResourceReference(StyleProperty, "PD.Plain");
        _clear.Named("Clear search").Tip("Clear search (Esc)");
        _clear.HorizontalAlignment = HorizontalAlignment.Right;
        Child = PD.Fill(new Grid { Children = { _box, _clear.Margin(0, 0, 4) } }, left: PD.Icon(PDGlyph.Search, 15, PDColor.SecondaryInk).Margin(0, 0, 6));
        _later = new PDLater(TimeSpan.FromMilliseconds(150), Report);
        Value = value;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public string Value
    {
        get => _box.Text;
        set
        {
            _later.Stop();
            _setting = true;
            try { if (_box.Text != value) _box.Text = value; }
            finally { _setting = false; }
            _reported = value;
            Show();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _box.TextChanged += OnTextChanged;
        _clear.Click += OnClear;
        IsEnabledChanged += OnEnabledChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _box.TextChanged -= OnTextChanged;
        _clear.Click -= OnClear;
        IsEnabledChanged -= OnEnabledChanged;
        Value = _reported;
    }

    private void OnEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsEnabled) Value = _reported;
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_setting) return;
        Show();
        _later.Start();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || Keyboard.Modifiers != ModifierKeys.None || Value.Length == 0) return;
        e.Handled = true;
        Clear();
    }

    private void OnClear(object sender, RoutedEventArgs e) => Clear();

    private void Clear()
    {
        if (Value.Length == 0) return;
        _box.Focus();
        Value = "";
        _changed("");
    }

    private void Report()
    {
        var value = Value;
        if (!IsEnabled || _reported == value) return;
        _reported = value;
        _changed(value);
    }

    private void Show()
    {
        if (Value.Length > 0) _box.FlowDirection = PD.Direction(Value);
        else _box.ClearValue(FlowDirectionProperty);
        _clear.Visibility = Value.Length == 0 ? Visibility.Hidden : Visibility.Visible;
    }
}
