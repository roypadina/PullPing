using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PadinaDesign;

namespace PullPing.App.Parts;

internal sealed class RadioGroup<T> : StackPanel
{
    public sealed record Option(T Value, string Title, string Detail = "");

    private readonly Option[] _options;
    private readonly RadioButton[] _buttons;
    private readonly Action<T> _changed;
    private int _selected;

    public RadioGroup(string name, IEnumerable<Option> options, T value, Action<T> changed)
    {
        _options = options.ToArray();
        _changed = changed;
        _selected = IndexOf(value);
        var group = Guid.NewGuid().ToString();
        _buttons = _options.Select(option =>
        {
            var words = PD.V(1, PD.Said(option.Title, PDFont.Body, wrap: true),
                option.Detail.Length > 0 ? PD.Said(option.Detail, PDFont.Caption, PDColor.SecondaryInk, wrap: true) : null);
            var button = new Choice(this) { GroupName = group, Content = words, IsTabStop = false };
            ChoiceFace.Apply(button, radio: true);
            return button.Named(option.Title, option.Detail);
        }).ToArray();

        this.Named(name);
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Once);
        Children.Add(PD.V(4, _buttons));
        Select(_selected);
        Loaded += (_, _) => AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(OnChecked));
        Unloaded += (_, _) => RemoveHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(OnChecked));
    }

    public T Value
    {
        get => _options[_selected].Value;
        set => Select(IndexOf(value));
    }

    private int IndexOf(T value)
    {
        var index = Array.FindIndex(_options, option => EqualityComparer<T>.Default.Equals(option.Value, value));
        return index >= 0 ? index : throw new ArgumentOutOfRangeException(nameof(value));
    }

    private void Select(int index)
    {
        _buttons[_selected].IsTabStop = false;
        _selected = index;
        _buttons[index].IsTabStop = true;
        _buttons[index].SetCurrentValue(ToggleButton.IsCheckedProperty, true);
    }

    private void OnChecked(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not RadioButton button) return;
        var index = Array.IndexOf(_buttons, button);
        if (index < 0 || index == _selected) return;
        Select(index);
        _changed(Value);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None || Keyboard.FocusedElement is not RadioButton button) return;
        var index = Array.IndexOf(_buttons, button);
        if (index < 0 || e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right)) return;
        var step = e.Key switch
        {
            Key.Up => -1,
            Key.Down => 1,
            Key.Left => FlowDirection == FlowDirection.LeftToRight ? -1 : 1,
            _ => FlowDirection == FlowDirection.LeftToRight ? 1 : -1
        };
        var next = _buttons[(index + step + _buttons.Length) % _buttons.Length];
        e.Handled = true;
        next.Focus();
        next.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new GroupPeer(this);

    private sealed class Choice(RadioGroup<T> group) : RadioButton
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new ChoicePeer(this, group);
    }

    private sealed class ChoicePeer(Choice button, RadioGroup<T> group) : RadioButtonAutomationPeer(button), ISelectionItemProvider
    {
        IRawElementProviderSimple ISelectionItemProvider.SelectionContainer => ProviderFromPeer(CreatePeerForElement(group));
    }

    private sealed class GroupPeer(RadioGroup<T> owner) : FrameworkElementAutomationPeer(owner), ISelectionProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override string GetClassNameCore() => "RadioGroup";

        public override object? GetPattern(PatternInterface pattern) =>
            pattern == PatternInterface.Selection ? this : base.GetPattern(pattern);

        public bool CanSelectMultiple => false;
        public bool IsSelectionRequired => true;

        public IRawElementProviderSimple[] GetSelection() =>
            [ProviderFromPeer(CreatePeerForElement(owner._buttons[owner._selected]))];
    }
}
