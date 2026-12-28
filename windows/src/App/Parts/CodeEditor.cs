using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace PullPing.App.Parts;

internal sealed class CodeEditor : Border
{
    private readonly TextBox _box;
    private readonly TextBlock _count = PD.Text("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
    private readonly Action<string> _changed;
    private readonly Action _save;
    private readonly Func<string, string>? _preview;
    private readonly TextBox? _previewText;
    private readonly PDLater _later;
    private readonly int _limit;
    private bool _setting;
    private string? _previewSource;

    public CodeEditor(string name, string value, int limit, Action<string> changed, Action save, Func<string, string>? preview = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        (_limit, _changed, _save, _preview) = (limit, changed, save, preview);
        _box = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = false,
            FontFamily = PDFont.Code.Family,
            FontSize = PDFont.Code.Size,
            Height = 150,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        }.Named(name, "Ctrl+S saves");
        var layout = PD.V(6, _box, _count);
        if (preview is not null)
        {
            _previewText = new TextBox
            {
                IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                FontFamily = PDFont.Code.Family, FontSize = PDFont.Code.Size,
                VerticalContentAlignment = VerticalAlignment.Top
            }.Named("Preview");
            layout.Children.Add(PD.V(4, PD.Text("Preview", PDFont.BodyStrong).Heading(2), _previewText));
        }
        Child = layout;
        _later = new PDLater(TimeSpan.FromMilliseconds(200), UpdatePreview);
        _box.Text = value;
        UpdateCount();
        UpdatePreview();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public string Value
    {
        get => _box.Text;
        set
        {
            if (_box.Text == value) return;
            _later.Stop();
            _setting = true;
            try { _box.Text = value; }
            finally { _setting = false; }
            UpdateCount();
            UpdatePreview();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _box.TextChanged += OnTextChanged;
        UpdatePreview();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _box.TextChanged -= OnTextChanged;
        _later.Stop();
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_setting) return;
        UpdateCount();
        if (_preview is not null) _later.Start();
        _changed(Value);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.Key != Key.S || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        if (!e.IsRepeat) _save();
    }

    private void UpdateCount()
    {
        var count = Text.Count(Value);
        var culture = CultureInfo.CurrentCulture;
        _count.Text = string.Format(culture, "{0:N0} / {1:N0} characters", count, _limit);
        _count.Visibility = count >= _limit - _limit / 10 ? Visibility.Visible : Visibility.Collapsed;
        _count.SetResourceReference(TextBlock.ForegroundProperty, count > _limit ? PDColor.RoleInk(PDRole.Fix) : PDColor.SecondaryInk);
        AutomationProperties.SetItemStatus(_box, _count.Visibility == Visibility.Visible ? _count.Text : "");
    }

    private void UpdatePreview()
    {
        var source = Value;
        if (_previewText is null || _previewSource == source) return;
        var text = _preview!(source);
        _previewSource = source;
        if (_previewText.Text == text) return;
        _previewText.FlowDirection = PD.Direction(text);
        _previewText.Text = text;
    }
}
