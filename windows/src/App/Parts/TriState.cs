using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PadinaDesign;

namespace PullPing.App.Parts;

/// <summary>A check box that can show a partial selection. Activating a partial selection selects it.</summary>
internal sealed class TriState : CheckBox
{
    private readonly Action<bool> _changed;

    public TriState(string title, bool? value, Action<bool> changed)
    {
        _changed = changed;
        IsThreeState = true;
        Value = value;
        Content = PD.Said(title, PDFont.Body, wrap: true);
        ChoiceFace.Apply(this, radio: false);
        this.Named(title);
    }

    public bool? Value { get => IsChecked; set => SetCurrentValue(IsCheckedProperty, value); }

    protected override void OnToggle()
    {
        var next = Value != true;
        Value = next;
        _changed(next);
    }
}

// The native controls keep their keyboard behavior and automation peers. Only their faces change.
internal static class ChoiceFace
{
    public static void Apply(ToggleButton button, bool radio)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, "PD.Bare");
        var template = new ControlTemplate(radio ? typeof(RadioButton) : typeof(CheckBox))
        {
            VisualTree = BuildFace(radio)
        };
        var checkedState = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        checkedState.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension(PDColor.Accent), "Mark"));
        checkedState.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension(PDColor.Accent), "Mark"));
        checkedState.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "Check"));
        template.Triggers.Add(checkedState);
        if (!radio)
        {
            var mixed = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = null };
            mixed.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "Mixed"));
            template.Triggers.Add(mixed);
        }

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Panel.BackgroundProperty, new DynamicResourceExtension(PDColor.SoftHover), "Face"));
        template.Triggers.Add(hover);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5, "Face"));
        template.Triggers.Add(disabled);
        button.Template = template;
        button.MinHeight = 26;
    }

    private static FrameworkElementFactory BuildFace(bool radio)
    {
        var face = new FrameworkElementFactory(typeof(DockPanel), "Face");
        face.SetValue(Panel.BackgroundProperty, System.Windows.Media.Brushes.Transparent);

        var mark = new FrameworkElementFactory(typeof(Border), "Mark");
        mark.SetValue(FrameworkElement.WidthProperty, 18d);
        mark.SetValue(FrameworkElement.HeightProperty, 18d);
        mark.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Top);
        mark.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 4, 8, 4));
        mark.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
        mark.SetValue(Border.CornerRadiusProperty, new CornerRadius(radio ? PDRadius.Chip : 4));
        mark.SetResourceReference(Border.BackgroundProperty, PDColor.Surface);
        mark.SetResourceReference(Border.BorderBrushProperty, PDColor.ControlEdge);

        if (radio)
        {
            var dot = new FrameworkElementFactory(typeof(Border), "Check");
            dot.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            dot.SetValue(FrameworkElement.WidthProperty, 7d);
            dot.SetValue(FrameworkElement.HeightProperty, 7d);
            dot.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            dot.SetResourceReference(Border.BackgroundProperty, PDColor.OnAccent);
            mark.AppendChild(dot);
        }
        else
        {
            var glyphs = new FrameworkElementFactory(typeof(Grid));
            glyphs.AppendChild(Glyph("Check", PDGlyph.Check, PDColor.OnAccent));
            glyphs.AppendChild(Glyph("Mixed", PDGlyph.Remove, PDColor.Ink));
            mark.AppendChild(glyphs);
        }

        face.AppendChild(mark);
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        face.AppendChild(content);
        return face;
    }

    public sealed class MarkText : TextBlock
    {
        public MarkText() { }
        protected override System.Windows.Automation.Peers.AutomationPeer? OnCreateAutomationPeer() => null;
    }

    private static FrameworkElementFactory Glyph(string name, string glyph, string ink)
    {
        var text = new FrameworkElementFactory(typeof(MarkText), name);
        text.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        text.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        text.SetValue(TextBlock.FontFamilyProperty, PDFont.IconFamily);
        text.SetValue(TextBlock.FontSizeProperty, 11d);
        text.SetValue(TextBlock.TextProperty, glyph);
        text.SetResourceReference(TextBlock.ForegroundProperty, ink);
        return text;
    }
}
