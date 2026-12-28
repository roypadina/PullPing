using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace PullPing.App.Parts;

internal sealed class NumberField : PDLine
{
    private readonly Input _input;

    /// <param name="noLimitFallback">Adds the No limit choice and supplies the number when At most is chosen.</param>
    /// <param name="live">Reports each draft edit, including numbers outside the range, for a caller that validates on save.</param>
    public NumberField(string title, int? value, int least, int most, string unit, Action<int?> changed,
        string caption = "", int? noLimitFallback = null, bool live = false)
        : this(title, caption, new Input(title, value, least, most, unit, changed, noLimitFallback, live)) { }

    private NumberField(string title, string caption, Input input) : base(title, caption, input, said: true)
    {
        _input = input;
    }

    public int? Value { get => _input.Value; set => _input.Value = value; }

    public string Unit { get => _input.Unit; set => _input.Unit = value; }

    private sealed class Input : Border
    {
        private readonly TextBox _number = new() { TextAlignment = TextAlignment.Right, FlowDirection = FlowDirection.LeftToRight };
        private readonly Button _less, _more;
        private readonly TextBlock _unit = PD.Text("", PDFont.Body, wrap: true);
        private readonly ComboBox? _mode;
        private readonly PDStack _finite;
        private readonly PDLater _later;
        private readonly Action<int?> _changed;
        private readonly int _least, _most;
        private readonly int? _fallback;
        private readonly bool _live;
        private int? _value;
        private bool _setting;

        public Input(string title, int? value, int least, int most, string unit, Action<int?> changed, int? fallback, bool live)
        {
            if (least > most) throw new ArgumentOutOfRangeException(nameof(least));
            (_least, _most, _changed, _fallback, _live) = (least, most, changed, fallback, live);
            var range = $"{least} to {most}";
            _number.Named(title, range).Tip(range);
            _number.MinWidth = 60;
            _number.FontFamily = PDFont.Body.Family;
            _number.FontSize = PDFont.Body.Size;

            _less = StepButton(PDGlyph.Down, $"Decrease {title}");
            _more = StepButton(PDGlyph.Up, $"Increase {title}");
            var steps = PD.H(4, _more, _less);
            Unit = unit;
            _unit.VerticalAlignment = VerticalAlignment.Center;
            _finite = PD.H(6, _number, steps, _unit);
            _later = new PDLater(TimeSpan.FromMilliseconds(700), ReportTyped);

            if (fallback is not null)
            {
                _mode = new ComboBox { Height = double.NaN, MinHeight = 32, VerticalAlignment = VerticalAlignment.Center };
                _mode.Items.Add("At most");
                _mode.Items.Add("No limit");
                _mode.Named($"{title} limit");
            }
            Child = new PDFlow(8, _mode, _finite);
            Value = value;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private static Button StepButton(string glyph, string name)
        {
            var button = new Button
            {
                Content = PD.Icon(glyph, 12, PDColor.SecondaryInk),
                Width = 30, Height = 28, ClickMode = ClickMode.Press
            };
            button.SetResourceReference(StyleProperty, "PD.Plain");
            return button.Named(name).Tip(name);
        }

        public string Unit
        {
            get => _unit.Text;
            set
            {
                _unit.Text = value;
                _unit.FlowDirection = PD.Direction(value);
                _unit.Visibility = value.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        public int? Value
        {
            get => _value;
            set
            {
                if (value is null && _fallback is null) throw new ArgumentNullException(nameof(value));
                var finite = value is int n && !_live ? Math.Clamp(n, _least, _most) : value;
                Set(finite, format: true);
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _number.TextChanged += OnTextChanged;
            _number.PreviewKeyDown += OnNumberKey;
            _number.LostKeyboardFocus += OnNumberFocusLost;
            _less.Click += OnLess;
            _more.Click += OnMore;
            IsEnabledChanged += OnEnabledChanged;
            if (_mode is not null) _mode.SelectionChanged += OnModeChanged;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _number.TextChanged -= OnTextChanged;
            _number.PreviewKeyDown -= OnNumberKey;
            _number.LostKeyboardFocus -= OnNumberFocusLost;
            _less.Click -= OnLess;
            _more.Click -= OnMore;
            IsEnabledChanged -= OnEnabledChanged;
            if (_mode is not null) _mode.SelectionChanged -= OnModeChanged;
            Set(_value, format: true);
        }

        private void OnEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!IsEnabled) Set(_value, format: true);
        }

        private void OnNumberFocusLost(object sender, KeyboardFocusChangedEventArgs e)
        {
            // A click on a step button commits the edit and step together.
            if (Mouse.LeftButton == MouseButtonState.Pressed && e.NewFocus is Button button &&
                (button == _less || button == _more) && button.IsMouseOver) return;
            if (IsEnabled && IsLoaded) Settle();
        }

        private void OnModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_setting || _mode is null) return;
            Change(_mode.SelectedIndex == 1 ? null : Math.Clamp(_fallback!.Value, _least, _most), format: true);
        }

        private void OnTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_setting) return;
            if (_live)
            {
                var draft = Parse(out var typed) && typed is >= int.MinValue and <= int.MaxValue ? (int)typed : 0;
                Change(draft, format: false);
            }
            else
            {
                _later.Start();
                UpdateSteps();
            }
        }

        private void OnNumberKey(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            switch (e.Key)
            {
                case Key.Enter: e.Handled = true; Settle(); break;
                case Key.Up: e.Handled = true; Step(1); break;
                case Key.Down: e.Handled = true; Step(-1); break;
            }
        }

        private bool Parse(out long value)
        {
            value = 0;
            return !_number.Text.Contains('\0') &&
                long.TryParse(_number.Text, NumberStyles.AllowLeadingSign, CultureInfo.CurrentCulture, out value);
        }

        private void ReportTyped()
        {
            if (IsEnabled && _value is not null && Parse(out var typed) && typed >= _least && typed <= _most)
                Change((int)typed, format: false);
        }

        private int SettledNumber() => Parse(out var typed)
            ? (int)Math.Clamp(typed, _least, _most)
            : _value is int n && n >= _least && n <= _most ? n : _least;

        private void Settle()
        {
            if (_value is not null) Change(SettledNumber(), format: true);
        }

        private void OnLess(object sender, RoutedEventArgs e) => Step(-1);
        private void OnMore(object sender, RoutedEventArgs e) => Step(1);

        private void Step(int step)
        {
            if (_value is not null) Change((int)Math.Clamp((long)SettledNumber() + step, _least, _most), format: true);
        }

        private void UpdateSteps()
        {
            var at = SettledNumber();
            _less.IsEnabled = at > _least;
            _more.IsEnabled = at < _most;
        }

        private void Set(int? value, bool format)
        {
            _later.Stop();
            _value = value;
            _setting = true;
            try
            {
                if (format)
                {
                    if (_mode is not null) _mode.SelectedIndex = value is null ? 1 : 0;
                    _finite.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
                    var text = value?.ToString(CultureInfo.CurrentCulture) ?? "";
                    if (_number.Text != text) _number.Text = text;
                }
                UpdateSteps();
            }
            finally { _setting = false; }
        }

        private void Change(int? value, bool format)
        {
            var changed = _value != value;
            Set(value, format);
            if (changed) _changed(value);
        }
    }
}
