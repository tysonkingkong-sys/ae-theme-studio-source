using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace AeThemeStudio;

/// <summary>
/// The longer explanation behind a section's (i) button: <c>local:Hint.Text="..."</c>. It shows on hover and on
/// keyboard focus like any tooltip, and also on a click, since an (i) looks like something to press. Screen
/// readers get it as the button's help text.
/// </summary>
public static class Hint
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(Hint), new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);
    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);

    static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Button button || e.NewValue is not string text) return;
        var tip = new ToolTip
        {
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 },
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
        };
        button.ToolTip = tip;
        ToolTipService.SetInitialShowDelay(button, 150);
        ToolTipService.SetShowDuration(button, 60000);
        AutomationProperties.SetName(button, "About this section");
        AutomationProperties.SetHelpText(button, text);
        button.Click += (_, _) => tip.IsOpen = !tip.IsOpen;
        button.LostKeyboardFocus += (_, _) => tip.IsOpen = false;
        button.MouseLeave += (_, _) => tip.IsOpen = false;
    }
}
