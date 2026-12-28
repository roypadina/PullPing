using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PadinaDesign;

namespace PullPing.App.Parts;

internal sealed class Columns : Panel
{
    internal sealed record Column(UIElement Content, double Least, double Best, double Most);

    private const double Grip = 7;
    private const double Step = 8;
    private readonly Column[] _columns;
    private readonly Divider[] _dividers;
    private readonly Action<IReadOnlyList<double>>? _changed;
    private double[] _preferred;
    private double[] _widths;

    public Columns(IReadOnlyList<Column> columns, Action<IReadOnlyList<double>>? changed = null, string name = "Columns")
    {
        if (columns.Count is < 2 or > 3) throw new ArgumentException("Use two or three columns.", nameof(columns));
        if (columns.Any(c => !double.IsFinite(c.Least) || !double.IsFinite(c.Best) || double.IsNaN(c.Most) ||
            c.Least < 0 || c.Least > c.Best || c.Best > c.Most))
            throw new ArgumentException("Widths must be ordered and nonnegative.", nameof(columns));
        _columns = [.. columns];
        _changed = changed;
        this.Named(name);
        _preferred = _columns.Select(c => c.Best).ToArray();
        _widths = [.. _preferred];
        _dividers = new Divider[_columns.Length - 1];
        UseLayoutRounding = true;
        ClipToBounds = true;
        MinWidth = _columns.Sum(c => c.Least) + Grip * _dividers.Length;
        for (var i = 0; i < _columns.Length; i++)
        {
            Children.Add(_columns[i].Content);
            if (i >= _dividers.Length) continue;
            _dividers[i] = new Divider(this, i);
            Children.Add(_dividers[i]);
        }
    }

    public IReadOnlyList<double> Widths => Array.AsReadOnly(_widths);

    /// <summary>The leading widths, or a prior Widths value. The final column fills within its limits.</summary>
    public void SetWidths(IReadOnlyList<double> widths)
    {
        if (widths.Count != _dividers.Length && widths.Count != _columns.Length)
            throw new ArgumentException("Supply a width for each leading column.", nameof(widths));
        if (widths.Any(w => !double.IsFinite(w))) throw new ArgumentException("Widths must be finite.", nameof(widths));
        var preferred = (double[])_preferred.Clone();
        for (var i = 0; i < _dividers.Length; i++)
            preferred[i] = Math.Clamp(widths[i], _columns[i].Least, _columns[i].Most);
        Use(preferred);
    }

    private double[] Fit(double width)
    {
        var widths = (double[])_preferred.Clone();
        var last = widths.Length - 1;
        var room = Math.Max(width, MinWidth) - Grip * _dividers.Length;
        widths[last] = Math.Clamp(room - widths.Take(last).Sum(), _columns[last].Least, _columns[last].Most);
        var extra = room - widths.Sum();
        for (var i = last - 1; i >= 0 && extra != 0; i--)
        {
            var next = Math.Clamp(widths[i] + extra, _columns[i].Least, _columns[i].Most);
            extra -= next - widths[i];
            widths[i] = next;
        }
        return widths;
    }

    protected override Size MeasureOverride(Size room)
    {
        var width = double.IsPositiveInfinity(room.Width) ? _preferred.Sum() + Grip * _dividers.Length : room.Width;
        var widths = Fit(width);
        double height = 0;
        for (var i = 0; i < _columns.Length; i++)
        {
            var child = _columns[i].Content;
            child.Measure(new Size(widths[i], room.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        foreach (var divider in _dividers) divider.Measure(new Size(Grip, room.Height));
        return new Size(Math.Min(width, widths.Sum() + Grip * _dividers.Length), height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var widths = Fit(size.Width);
        var old = _widths;
        _widths = widths;
        double x = 0;
        for (var i = 0; i < _columns.Length; i++)
        {
            _columns[i].Content.Arrange(new Rect(x, 0, widths[i], size.Height));
            x += widths[i];
            if (i >= _dividers.Length) continue;
            _dividers[i].Arrange(new Rect(x, 0, Grip, size.Height));
            _dividers[i].WidthChanged(old[i], widths[i]);
            x += Grip;
        }
        return size;
    }

    private (double Least, double Most) Limits(int i, double[] widths)
    {
        var pair = widths[i] + widths[i + 1];
        return (Math.Max(_columns[i].Least, pair - _columns[i + 1].Most),
            Math.Min(_columns[i].Most, pair - _columns[i + 1].Least));
    }

    private double[] Resize(int i, double[] from, double requested)
    {
        var (least, most) = Limits(i, from);
        var next = (double[])from.Clone();
        next[i] = Math.Clamp(requested, least, Math.Max(least, most));
        next[i + 1] += from[i] - next[i];
        return next;
    }

    private void Use(double[] widths)
    {
        _preferred = widths;
        InvalidateMeasure();
    }

    private void ResizeOnce(int i, double requested)
    {
        var next = Resize(i, _widths, requested);
        if (next[i] == _widths[i]) return;
        Use(next);
        _changed?.Invoke(Array.AsReadOnly(next));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ColumnsPeer(this);

    private sealed class ColumnsPeer(Columns owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
    }

    private sealed class Divider : Thumb
    {
        private readonly Columns _owner;
        private readonly int _index;
        private double[]? _start;
        private double[]? _previous;
        private double[]? _preview;
        private double _pointer;

        public Divider(Columns owner, int index)
        {
            (_owner, _index) = (owner, index);
            Focusable = true;
            IsTabStop = true;
            Cursor = Cursors.SizeWE;
            SetResourceReference(StyleProperty, "PD.Thumb");
            SetResourceReference(FocusVisualStyleProperty, "PD.Focus");
            Template = GripTemplate();
            this.Named($"Resize column {index + 1}", "Use the Left and Right arrow keys.")
                .Tip($"Resize column {index + 1}");
            Loaded += StartListening;
            Unloaded += StopListening;
        }

        private static ControlTemplate GripTemplate()
        {
            var surface = new FrameworkElementFactory(typeof(Grid));
            var hit = new FrameworkElementFactory(typeof(Border));
            hit.SetResourceReference(Border.BackgroundProperty, PDColor.Stroke);
            hit.SetValue(OpacityProperty, 0.0);
            surface.AppendChild(hit);
            var line = new FrameworkElementFactory(typeof(Border), "Line");
            line.SetValue(WidthProperty, 1.0);
            line.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            line.SetValue(SnapsToDevicePixelsProperty, true);
            line.SetResourceReference(Border.BackgroundProperty, PDColor.Stroke);
            surface.AppendChild(line);
            var template = new ControlTemplate(typeof(Thumb)) { VisualTree = surface };
            template.Triggers.Add(new Trigger { Property = IsMouseOverProperty, Value = true,
                Setters = { new Setter(Border.BackgroundProperty, new DynamicResourceExtension(PDColor.Accent), "Line") } });
            template.Triggers.Add(new Trigger { Property = IsEnabledProperty, Value = false,
                Setters = { new Setter(OpacityProperty, 0.5, "Line") } });
            return template;
        }

        private void StartListening(object sender, RoutedEventArgs e)
        {
            DragStarted += Start;
            DragDelta += Move;
            DragCompleted += Finish;
        }

        private void StopListening(object sender, RoutedEventArgs e)
        {
            CancelDrag();
            DragStarted -= Start;
            DragDelta -= Move;
            DragCompleted -= Finish;
        }

        private void Start(object sender, DragStartedEventArgs e)
        {
            Focus();
            _start = _owner._widths;
            _previous = _owner._preferred;
            _preview = null;
            _pointer = Mouse.GetPosition(_owner).X;
        }

        private void Move(object sender, DragDeltaEventArgs e)
        {
            if (_start is not { } start) return;
            _preview = _owner.Resize(_index, start, start[_index] + Mouse.GetPosition(_owner).X - _pointer);
            _owner.Use(_preview);
        }

        private void Finish(object sender, DragCompletedEventArgs e)
        {
            var (start, previous, preview) = (_start, _previous, _preview);
            (_start, _previous, _preview) = (null, null, null);
            if (start is null || previous is null || preview is null) return;
            if (e.Canceled || preview[_index] == start[_index]) _owner.Use(previous);
            else _owner._changed?.Invoke(Array.AsReadOnly(preview));
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape && IsDragging)
            {
                CancelDrag();
                e.Handled = true;
            }
            else if (e.Key is Key.Left or Key.Right)
            {
                _owner.ResizeOnce(_index, _owner._widths[_index] + (PartLook.TowardEnd(e.Key, FlowDirection) ? Step : -Step));
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        public void WidthChanged(double old, double value)
        {
            if (old != value && UIElementAutomationPeer.FromElement(this) is DividerPeer peer)
                peer.RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, old, value);
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new DividerPeer(this);

        private sealed class DividerPeer(Divider divider) : ThumbAutomationPeer(divider), IRangeValueProvider
        {
            private Columns Columns => divider._owner;
            private int Index => divider._index;
            public override object? GetPattern(PatternInterface patternInterface) =>
                patternInterface == PatternInterface.RangeValue ? this : base.GetPattern(patternInterface);

            bool IRangeValueProvider.IsReadOnly => !divider.IsEnabled;
            double IRangeValueProvider.Value => Columns._widths[Index];
            double IRangeValueProvider.Minimum => Columns.Limits(Index, Columns._widths).Least;
            double IRangeValueProvider.Maximum => Columns.Limits(Index, Columns._widths).Most;
            double IRangeValueProvider.SmallChange => Step;
            double IRangeValueProvider.LargeChange => Step * 4;

            void IRangeValueProvider.SetValue(double value)
            {
                if (!divider.IsEnabled) throw new ElementNotEnabledException();
                var (least, most) = Columns.Limits(Index, Columns._widths);
                if (!double.IsFinite(value) || value < least || value > most) throw new ArgumentOutOfRangeException(nameof(value));
                Columns.ResizeOnce(Index, value);
            }
        }
    }
}
