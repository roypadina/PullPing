using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using PadinaDesign;
using Calendar = System.Windows.Controls.Calendar;

namespace PullPing.App.Parts;

internal sealed class DateTimePicker : PDLine
{
    private readonly Input _input;

    public DateTimePicker(string title, DateTimeOffset value, DateTimeOffset earliest, Action<DateTimeOffset> changed)
        : this(title, new Input(title, value, earliest, changed)) { }

    private DateTimePicker(string title, Input input) : base(title, control: input, said: true)
    {
        _input = input;
    }

    public DateTimeOffset Value { get => _input.Value; set => _input.Value = value; }

    private sealed class Input : Border
    {
        private readonly DatePicker _date;
        private readonly TextBox _time;
        private readonly DateTimeOffset _earliest;
        private readonly Action<DateTimeOffset> _changed;
        private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
        private readonly string[] _timePatterns;
        private readonly TimeZoneInfo _zone = TimeZoneInfo.Local;
        private DateTimeOffset _value;
        private bool _setting;

        public Input(string title, DateTimeOffset value, DateTimeOffset earliest, Action<DateTimeOffset> changed)
        {
            _earliest = RoundUp(earliest);
            _changed = changed;
            var pattern = _culture.DateTimeFormat.ShortTimePattern;
            _timePatterns = [pattern, pattern.Replace("HH", "H", StringComparison.Ordinal).Replace("hh", "h", StringComparison.Ordinal)];
            _date = new DatePicker
            {
                Template = PickerTemplate(), CalendarStyle = CalendarStyle(),
                Language = XmlLanguage.GetLanguage(_culture.IetfLanguageTag),
                FontFamily = PDFont.Body.Family, FontSize = PDFont.Body.Size,
                SelectedDateFormat = DatePickerFormat.Short,
                DisplayDateStart = Local(_earliest).Date
            }.Named($"{title} date", "Alt+Down opens the calendar");
            _time = new TextBox
            {
                FontFamily = PDFont.Body.Family, FontSize = PDFont.Body.Size,
                MinWidth = 108, VerticalAlignment = VerticalAlignment.Center
            }.Named($"{title} time", "Up and Down change minutes. Ctrl+Up and Ctrl+Down change hours.");
            Child = new PDFlow(8, _date, _time);
            Value = value;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        public DateTimeOffset Value
        {
            get => _value;
            set => Set(value);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _date.SelectedDateChanged += OnDateChanged;
            _date.DateValidationError += OnInvalidDate;
            _time.LostKeyboardFocus += OnTimeLostFocus;
            _time.PreviewKeyDown += OnTimeKey;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _date.SelectedDateChanged -= OnDateChanged;
            _date.DateValidationError -= OnInvalidDate;
            _time.LostKeyboardFocus -= OnTimeLostFocus;
            _time.PreviewKeyDown -= OnTimeKey;
            _date.IsDropDownOpen = false;
            Set(_value);
        }

        private void OnDateChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (_setting) return;
            if (_date.SelectedDate is not { } day) { Set(_value); return; }
            Change(FromLocal(day.Date + TypedTime()));
        }

        private static void OnInvalidDate(object? sender, DatePickerDateValidationErrorEventArgs e) => e.ThrowException = false;

        private void OnTimeLostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (IsEnabled && IsLoaded) CommitTime();
        }

        private void OnTimeKey(object sender, KeyEventArgs e)
        {
            var modifiers = Keyboard.Modifiers;
            if (e.Key == Key.Enter && modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                CommitTime();
                return;
            }
            if (e.Key is not (Key.Up or Key.Down) || modifiers is not (ModifierKeys.None or ModifierKeys.Control)) return;
            e.Handled = true;
            var step = (e.Key == Key.Up ? 1 : -1) * (modifiers == ModifierKeys.Control ? 60 : 1);
            var local = Local(_value).Date + TypedTime();
            var ticks = Math.Clamp(local.Ticks + step * TimeSpan.TicksPerMinute, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks);
            Change(FromLocal(new DateTime(ticks)));
        }

        private DateTimeOffset Local(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, _zone);

        private void CommitTime() => Change(FromLocal(Local(_value).Date + TypedTime()));

        private TimeSpan TypedTime()
        {
            if (TimeOnly.TryParseExact(_time.Text, _timePatterns, _culture, DateTimeStyles.AllowWhiteSpaces, out var typed))
                return typed.ToTimeSpan();
            var current = Local(_value);
            return new TimeSpan(current.Hour, current.Minute, 0);
        }

        private DateTimeOffset FromLocal(DateTime value)
        {
            // A clock change can skip the time the user entered. Advance to the first usable minute.
            while (_zone.IsInvalidTime(value) && value.Ticks <= DateTime.MaxValue.Ticks - TimeSpan.TicksPerMinute)
                value = value.AddMinutes(1);
            if (!_zone.IsAmbiguousTime(value)) return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(value, _zone));

            var offsets = _zone.GetAmbiguousTimeOffsets(value);
            var previous = Local(_value).Offset;
            if (offsets.Contains(previous))
            {
                var sameOffset = new DateTimeOffset(value, previous);
                if (sameOffset >= _earliest) return sameOffset;
            }
            var first = new DateTimeOffset(value, offsets.Max());
            return first >= _earliest ? first : new DateTimeOffset(value, offsets.Min());
        }

        private static DateTimeOffset RoundUp(DateTimeOffset value)
        {
            var ticks = value.UtcTicks;
            var remainder = ticks % TimeSpan.TicksPerMinute;
            if (remainder != 0) ticks = Math.Min(DateTime.MaxValue.Ticks, ticks + TimeSpan.TicksPerMinute - remainder);
            return new DateTimeOffset(ticks, TimeSpan.Zero);
        }

        private void Set(DateTimeOffset value)
        {
            var minute = new DateTimeOffset(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
            _value = minute < _earliest ? _earliest : minute;
            var local = Local(_value);
            _setting = true;
            try
            {
                _date.SetCurrentValue(DatePicker.SelectedDateProperty, local.Date);
                _date.SetCurrentValue(DatePicker.DisplayDateProperty, local.Date);
                var text = local.ToString("t", _culture);
                if (_time.Text != text) _time.Text = text;
            }
            finally { _setting = false; }
        }

        private void Change(DateTimeOffset value)
        {
            var before = _value;
            Set(value);
            if (before != _value) _changed(_value);
        }
    }

    private static ControlTemplate PickerTemplate()
    {
        var root = Part<DockPanel>("PART_Root");
        var open = Part<Button>("PART_Button");
        open.SetValue(DockPanel.DockProperty, Dock.Right);
        open.SetValue(UIElement.FocusableProperty, false);
        open.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 0, 0));
        open.SetValue(FrameworkElement.WidthProperty, 30d);
        open.SetValue(FrameworkElement.MinHeightProperty, 28d);
        open.SetValue(ToolTipService.ToolTipProperty, "Open calendar (Alt+Down)");
        open.SetValue(AutomationProperties.NameProperty, "Open calendar");
        open.SetResourceReference(StyleProperty, "PD.Plain");
        open.AppendChild(Icon(PDGlyph.Down));
        root.AppendChild(open);

        var popup = Part<Popup>("PART_Popup");
        popup.SetValue(UIElement.FocusableProperty, false);
        popup.SetValue(Popup.StaysOpenProperty, false);
        popup.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
        popup.SetValue(Popup.VerticalOffsetProperty, 2d);
        popup.SetBinding(Popup.PlacementTargetProperty, new Binding { RelativeSource = RelativeSource.TemplatedParent });
        root.AppendChild(popup);

        var date = Part<DatePickerTextBox>("PART_TextBox");
        date.SetResourceReference(StyleProperty, typeof(TextBox));
        date.SetValue(FrameworkElement.MinWidthProperty, 120d);
        date.SetBinding(AutomationProperties.NameProperty, new Binding
        {
            Path = new PropertyPath("(0)", AutomationProperties.NameProperty),
            RelativeSource = RelativeSource.TemplatedParent
        });
        root.AppendChild(date);
        return new ControlTemplate(typeof(DatePicker)) { VisualTree = root };
    }

    // Keep CalendarItem's native navigation, day buttons and automation. Supply the surfaces from the active theme.
    internal static Style CalendarStyle()
    {
        var face = Part<Border>("PART_Root");
        face.SetResourceReference(Border.BackgroundProperty, PDColor.Surface);
        face.SetResourceReference(Border.BorderBrushProperty, PDColor.Stroke);
        face.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        face.SetValue(Border.CornerRadiusProperty, new CornerRadius(PDRadius.Chip));
        face.SetValue(Border.PaddingProperty, new Thickness(8));
        face.SetValue(FrameworkElement.MinWidthProperty, 244d);
        var item = Part<CalendarItem>("PART_CalendarItem");
        item.SetValue(StyleProperty, new Style(typeof(CalendarItem))
        {
            Setters = { new Setter(Control.TemplateProperty, CalendarItemTemplate()) }
        });
        face.AppendChild(item);
        return new Style(typeof(Calendar))
        {
            Setters =
            {
                new Setter(Control.ForegroundProperty, new DynamicResourceExtension(PDColor.Ink)),
                new Setter(Control.FontFamilyProperty, PDFont.Body.Family),
                new Setter(Control.FontSizeProperty, PDFont.Body.Size),
                new Setter(Calendar.CalendarDayButtonStyleProperty, CalendarCellStyle(typeof(CalendarDayButton))),
                new Setter(Calendar.CalendarButtonStyleProperty, CalendarCellStyle(typeof(CalendarButton))),
                new Setter(Control.TemplateProperty, new ControlTemplate(typeof(Calendar)) { VisualTree = face })
            }
        };
    }

    private static ControlTemplate CalendarItemTemplate()
    {
        var root = Part<StackPanel>("PART_Root");
        var header = Part<DockPanel>();
        header.AppendChild(HeaderButton("PART_PreviousButton", "Previous", Dock.Left, PDGlyph.Right, reverse: true));
        header.AppendChild(HeaderButton("PART_NextButton", "Next", Dock.Right, PDGlyph.Right));
        header.AppendChild(HeaderButton("PART_HeaderButton", null, Dock.Left));
        root.AppendChild(header);
        root.AppendChild(Part<MonthGrid>("PART_MonthView"));
        root.AppendChild(Part<YearGrid>("PART_YearView"));

        var template = new ControlTemplate(typeof(CalendarItem)) { VisualTree = root };
        var month = new DataTrigger
        {
            Binding = new Binding(nameof(Calendar.DisplayMode)) { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Calendar), 1) },
            Value = CalendarMode.Month
        };
        month.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed, "PART_YearView"));
        template.Triggers.Add(month);
        foreach (var mode in new[] { CalendarMode.Year, CalendarMode.Decade })
        {
            var other = new DataTrigger { Binding = month.Binding, Value = mode };
            other.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed, "PART_MonthView"));
            template.Triggers.Add(other);
        }
        var heading = Part<TextBlock>();
        heading.SetValue(TextBlock.FontFamilyProperty, PDFont.Caption.Family);
        heading.SetValue(TextBlock.FontSizeProperty, PDFont.Caption.Size);
        heading.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        heading.SetResourceReference(TextBlock.ForegroundProperty, PDColor.SecondaryInk);
        heading.SetBinding(TextBlock.TextProperty, new Binding());
        template.Resources.Add(CalendarItem.DayTitleTemplateResourceKey, new DataTemplate { VisualTree = heading });
        return template;
    }

    // CalendarItem fills these grids with its own day and month buttons.
    public abstract class CalendarGrid : Grid
    {
        protected CalendarGrid(int columns, int rows)
        {
            for (var col = 0; col < columns; col++) ColumnDefinitions.Add(new ColumnDefinition());
            for (var row = 0; row < rows; row++) RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
    }

    public sealed class MonthGrid : CalendarGrid
    {
        public MonthGrid() : base(7, 7) { }
    }

    public sealed class YearGrid : CalendarGrid
    {
        public YearGrid() : base(4, 3) { }
    }

    private static FrameworkElementFactory HeaderButton(string part, string? name, Dock dock, string? glyph = null, bool reverse = false)
    {
        var button = Part<Button>(part);
        button.SetValue(DockPanel.DockProperty, dock);
        button.SetValue(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Center);
        button.SetValue(FrameworkElement.MinHeightProperty, 28d);
        button.SetResourceReference(StyleProperty, "PD.Plain");
        if (name is not null)
        {
            button.SetValue(AutomationProperties.NameProperty, name);
            button.SetValue(ToolTipService.ToolTipProperty, name);
        }
        if (glyph is not null)
        {
            button.SetValue(FrameworkElement.WidthProperty, 30d);
            var arrow = Icon(glyph);
            if (reverse)
            {
                arrow.SetValue(RenderTransformOriginProperty, new Point(0.5, 0.5));
                arrow.SetValue(RenderTransformProperty, new ScaleTransform(-1, 1));
            }
            button.AppendChild(arrow);
        }
        return button;
    }

    private static Style CalendarCellStyle(Type type)
    {
        var edge = Part<Border>("Edge");
        edge.SetValue(Border.CornerRadiusProperty, new CornerRadius(PDRadius.Field));
        edge.SetValue(Border.PaddingProperty, new Thickness(3));
        edge.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        edge.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var text = Part<ContentPresenter>();
        text.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        edge.AppendChild(text);
        var template = new ControlTemplate(type) { VisualTree = edge };
        Paint(UIElement.IsMouseOverProperty, true, Border.BackgroundProperty, new DynamicResourceExtension(PDColor.SoftHover), "Edge");
        if (type == typeof(CalendarDayButton))
        {
            Paint(CalendarDayButton.IsInactiveProperty, true, Control.ForegroundProperty, new DynamicResourceExtension(PDColor.SecondaryInk));
            Paint(CalendarDayButton.IsTodayProperty, true, Border.BorderBrushProperty, new DynamicResourceExtension(PDColor.ControlEdge), "Edge");
            Paint(CalendarDayButton.IsSelectedProperty, true, Border.BackgroundProperty, new DynamicResourceExtension(PDColor.AccentPale), "Edge");
            Paint(CalendarDayButton.IsSelectedProperty, true, Border.BorderBrushProperty, new DynamicResourceExtension(PDColor.Accent), "Edge");
        }
        else
        {
            Paint(CalendarButton.HasSelectedDaysProperty, true, Border.BackgroundProperty, new DynamicResourceExtension(PDColor.AccentPale), "Edge");
        }
        Paint(UIElement.IsKeyboardFocusedProperty, true, Border.BorderBrushProperty, new DynamicResourceExtension(PDColor.Accent), "Edge");
        Paint(UIElement.IsEnabledProperty, false, UIElement.OpacityProperty, 0.5, "Edge");
        return new Style(type)
        {
            Setters =
            {
                new Setter(Control.TemplateProperty, template),
                new Setter(FrameworkElement.MinHeightProperty, 30d),
                new Setter(FrameworkElement.MinWidthProperty, type == typeof(CalendarDayButton) ? 30d : 52d),
                new Setter(Control.FontFamilyProperty, PDFont.Body.Family),
                new Setter(Control.FontSizeProperty, PDFont.Body.Size),
                new Setter(Control.ForegroundProperty, new DynamicResourceExtension(PDColor.Ink)),
                new Setter(FocusVisualStyleProperty, new DynamicResourceExtension("PD.Focus"))
            }
        };

        void Paint(DependencyProperty property, object value, DependencyProperty target, object appearance, string? part = null)
        {
            var trigger = new Trigger { Property = property, Value = value };
            trigger.Setters.Add(part is null ? new Setter(target, appearance) : new Setter(target, appearance, part));
            template.Triggers.Add(trigger);
        }
    }

    private static FrameworkElementFactory Part<T>(string? name = null) where T : DependencyObject => new(typeof(T), name);

    private static FrameworkElementFactory Icon(string glyph)
    {
        var icon = Part<TextBlock>();
        icon.SetValue(TextBlock.TextProperty, glyph);
        icon.SetValue(TextBlock.FontFamilyProperty, PDFont.IconFamily);
        icon.SetValue(TextBlock.FontSizeProperty, 11d);
        icon.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        icon.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        icon.SetResourceReference(TextBlock.ForegroundProperty, PDColor.SecondaryInk);
        return icon;
    }
}
