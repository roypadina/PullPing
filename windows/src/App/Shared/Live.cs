using System.Collections;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PullPing.App;

/// <summary>
/// Shows build(snapshot()) and builds again only when the snapshot changed. A screen is several of these, so that typing, focus,
/// scroll position, open folds and a selection survive a change elsewhere. Snapshots are records; lists in them are <see cref="Rows{T}"/>.
/// </summary>
internal sealed class Live<T> : ContentControl where T : notnull
{
    public Live(IChanges model, Func<T> snapshot, Func<T, UIElement> build)
    {
        Focusable = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        var current = snapshot();
        Content = build(current);

        var pending = false;
        void Update() => Queue();
        void Queue()
        {
            if (pending) return;
            pending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
            {
                pending = false;
                if (!IsLoaded) return;
                var next = snapshot();
                if (EqualityComparer<T>.Default.Equals(current, next)) return;
                current = next;
                var focus = LiveFocus.Capture(this);
                Content = build(next);
                focus?.Restore(this);
            });
        }

        Loaded += (_, _) => { model.Changed += Update; Queue(); };
        Unloaded += (_, _) => model.Changed -= Update;
    }
}

/// <summary>A live snapshot whose rows compare by value, in display order.</summary>
internal readonly struct Rows<T>(IReadOnlyList<T> items) : IReadOnlyList<T>, IEquatable<Rows<T>>
{
    private readonly IReadOnlyList<T> values = items;
    public int Count => values.Count;
    public T this[int index] => values[index];
    public IEnumerator<T> GetEnumerator() => values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public bool Equals(Rows<T> other) => ReferenceEquals(values, other.values) || values.SequenceEqual(other.values);
    public override bool Equals(object? obj) => obj is Rows<T> other && Equals(other);
    public override int GetHashCode() => Count;
}

internal sealed record LiveFocus(FrameworkElement Element, string Id, string Name)
{
    public static LiveFocus? Capture(FrameworkElement root)
    {
        if (Keyboard.FocusedElement is not FrameworkElement focus || !root.IsAncestorOf(focus)) return null;
        return new(focus, AutomationProperties.GetAutomationId(focus), AutomationProperties.GetName(focus));
    }

    public void Restore(FrameworkElement root)
    {
        root.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            // A refresh in the background must not pull focus into this section.
            if (!root.IsVisible || Keyboard.FocusedElement is FrameworkElement current &&
                (root.IsAncestorOf(current) || current is not Window && current.IsVisible && current != Element))
                return;
            if (root.IsAncestorOf(Element) && Element.Focus()) return;
            var target = Descendants(root).OfType<FrameworkElement>().FirstOrDefault(e => e.Focusable && e.IsEnabled && e.IsVisible &&
                (Id.Length > 0 ? AutomationProperties.GetAutomationId(e) == Id : Name.Length > 0 && AutomationProperties.GetName(e) == Name));
            target?.Focus();
        });
    }

    public static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
