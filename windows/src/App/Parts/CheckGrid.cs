using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using PadinaDesign;

namespace PullPing.App.Parts;

/// <summary>Related check boxes. Rows follow the reading direction and labels wrap within a column.</summary>
internal sealed class CheckGrid : Border
{
    public sealed record Option(string Title, bool? Value, bool Enabled = true);

    private readonly TriState[] _boxes;

    public CheckGrid(string title, IEnumerable<Option> options, Action<int, bool> changed)
    {
        _boxes = options.Select((option, index) => new TriState(option.Title, option.Value, on => changed(index, on))
        {
            IsEnabled = option.Enabled
        }).ToArray();
        var columns = new Columns(_boxes);
        Child = PD.V(6, PD.Said(title, PDFont.Title, wrap: true).Heading(2), columns);
        this.Named(title);
    }

    public bool? this[int index]
    {
        get => _boxes[index].Value;
        set => _boxes[index].Value = value;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new GroupPeer(this);

    private sealed class GroupPeer(CheckGrid owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => nameof(CheckGrid);
    }

    private sealed class Columns : Panel
    {
        private const double Gap = 8;
        private readonly List<double> _rowHeights = [];
        private int _count;
        private double _width;

        public Columns(IEnumerable<TriState> boxes)
        {
            foreach (var box in boxes) Children.Add(box);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            // Leave roughly twelve body-size characters per column before giving a label a whole row.
            var least = PDFont.Body.Size * 12;
            var width = double.IsPositiveInfinity(availableSize.Width) ? least * 3 + 2 * Gap : availableSize.Width;
            _count = width >= 3 * least + 2 * Gap ? 3 : width >= 2 * least + Gap ? 2 : 1;
            _count = Math.Min(_count, Math.Max(1, InternalChildren.Count));
            _width = Math.Max(0, (width - (_count - 1) * Gap) / _count);
            _rowHeights.Clear();
            for (var i = 0; i < InternalChildren.Count; i++)
            {
                var child = InternalChildren[i];
                child.Measure(new Size(_width, double.PositiveInfinity));
                if (i % _count == 0) _rowHeights.Add(0);
                _rowHeights[^1] = Math.Max(_rowHeights[^1], child.DesiredSize.Height);
            }
            return new Size(width, _rowHeights.Sum() + Math.Max(0, _rowHeights.Count - 1) * Gap);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            double y = 0;
            for (var i = 0; i < InternalChildren.Count; i++)
            {
                var column = i % _count;
                var height = _rowHeights[i / _count];
                InternalChildren[i].Arrange(new Rect(column * (_width + Gap), y, _width, height));
                if (column == _count - 1) y += height + Gap;
            }
            return finalSize;
        }
    }
}
