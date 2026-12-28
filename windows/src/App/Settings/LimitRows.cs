using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using PullPing.App.Parts;

namespace PullPing.App;

internal static class LimitRows
{
    private sealed record Number(int Value);
    private sealed record Own(int? Value, int Fallback, string Title, string Caption, string Problem, LimitText.Choice Choice);

    internal static UIElement Default(Store store, Limit limit)
    {
        var title = limit.Title();
        return NumberRow(store, title, limit.Range, () => store.AutomationFile.LimitOf(limit),
            n => store.MutateAutomationFile(file => file.SetLimit(limit, n)), n => limit.Unit(n), limit.Caption,
            limit == Limit.MaxRunsPerPR ? limit.BuiltIn : null);
    }

    internal static UIElement NumberRow(Store store, string title, (int Lowest, int Highest) range, Func<int> value,
        Action<int> change, Func<int, string>? unit = null, string caption = "", int? unlimitedFallback = null)
    {
        var initial = value();
        var field = new NumberField(title, Finite(initial), range.Lowest, range.Highest, unit?.Invoke(initial) ?? "",
            n => change(n ?? Limits.None), caption, unlimitedFallback);
        var cost = new PDBlock(PD.Text(LimitText.Cost, PDFont.Caption, PDColor.SecondaryInk, wrap: true));
        var row = PD.V(0, field, unlimitedFallback is null ? null : cost);
        return new Live<Number>(store, () => new(value()), s =>
        {
            var finite = Finite(s.Value);
            if (field.Value != finite) field.Value = finite;
            field.Unit = unit?.Invoke(s.Value) ?? "";
            cost.Visibility = finite is null ? Visibility.Visible : Visibility.Collapsed;
            return row;
        });

        int? Finite(int n) => unlimitedFallback is not null && n >= Limits.None ? null : n;
    }

    internal static FrameworkElement ForRule(IChanges changes, Limit limit, Func<Automation> rule, Func<int> fallback,
        Action<Func<Automation, Automation>> edit)
    {
        NumberField? number = null;
        SettingsChoice<LimitText.Choice>? choice = null;
        TextBlock? caption = null;
        Panel? controls = null;
        string? title = null;
        return new Live<Own>(changes, () =>
        {
            var current = rule();
            return new(current.Stored(limit), fallback(), limit.Title(current.ItemNoun), current.CaptionOf(limit),
                current.ProblemOf(limit), current.ChoiceOf(limit));
        }, s =>
        {
            if (title != s.Title)
            {
                title = s.Title;
                choice = new SettingsChoice<LimitText.Choice>(title, rule().ChoicesOf(limit, s.Fallback), s.Choice,
                    picked => edit(current => current.WithChoice(limit, picked, fallback())));
                number = new NumberField("Own number", s.Value ?? s.Fallback, limit.Range.Lowest, limit.Range.Highest,
                    limit.Unit(s.Value ?? s.Fallback), n => edit(current => current.WithOwn(limit, n)), live: true);
                caption = PD.Text("", PDFont.Caption, PDColor.SecondaryInk, wrap: true);
                controls = PD.V(0, choice, number, caption.Margin(16, 0, 16, 6));
            }
            choice!.Set(rule().ChoicesOf(limit, s.Fallback), s.Choice);
            choice.Problem = s.Problem;
            number!.Visibility = s.Choice == LimitText.Choice.Own ? Visibility.Visible : Visibility.Collapsed;
            var value = s.Value ?? s.Fallback;
            if (number.Value != value) number.Value = value;
            number.Unit = limit.Unit(value);
            caption!.Text = s.Caption;
            caption.Visibility = s.Caption.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            return controls!;
        });
    }
}

/// <summary>A picker that can select a null value and update its choices without replacing the control.</summary>
internal sealed class SettingsChoice<T> : PDLine
{
    private readonly ComboBox box;
    private ValueList<(T Value, string Words)> choices = [];
    private bool updating;

    internal SettingsChoice(string title, ValueList<(T Value, string Words)> choices, T value, Action<T> changed)
        : this(title, choices, value, changed, new ComboBox { MaxWidth = 300, MinHeight = 32 }) { }

    private SettingsChoice(string title, ValueList<(T Value, string Words)> choices, T value, Action<T> changed, ComboBox box)
        : base(title, control: box)
    {
        this.box = box;
        Box.Tip(title);
        Set(choices, value);
        box.SelectionChanged += (_, _) =>
        {
            if (!updating && box.SelectedIndex >= 0) changed(this.choices[box.SelectedIndex].Value);
        };
    }

    internal ComboBox Box => box;

    internal void Set(ValueList<(T Value, string Words)> options, T value)
    {
        updating = true;
        try
        {
            if (choices != options)
            {
                choices = options;
                box.Items.Clear();
                foreach (var (_, words) in choices)
                    box.Items.Add(new ComboBoxItem { Content = PD.Said(words, PDFont.Body).Tip(words) }.Named(words));
            }

            box.SelectedIndex = choices.FindIndex(x => EqualityComparer<T>.Default.Equals(x.Value, value));
        }
        finally { updating = false; }
    }
}
