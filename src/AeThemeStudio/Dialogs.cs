using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AeThemeStudio;

/// <summary>
/// The app's own question and message boxes, in its dark look (Windows' MessageBox is a white system dialog).
/// Buttons are named for what they do; the first is the default (Enter), a Cancel/No one answers Escape.
/// </summary>
public static class Dialogs
{
    /// <summary>Asks a question. Returns the chosen button's result; closing the box gives the last button's.</summary>
    public static MessageBoxResult Ask(Window? owner, string title, string message, params (string label, MessageBoxResult result)[] buttons)
    {
        var result = buttons[^1].result;
        var window = new Window
        {
            Title = title,
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 380,
            MaxWidth = 560,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = owner == null,
            WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Background = (Brush)Application.Current.FindResource("Bg"),
            Foreground = (Brush)Application.Current.FindResource("Text"),
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
            FontSize = 13,
            UseLayoutRounding = true,
        };
        if (owner is { IsVisible: true }) window.Owner = owner;
        WindowLook.Apply(window);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        // Escape goes to Cancel if there is one, else to No, else (a lone OK) to that.
        var escape = buttons.Any(b => b.result == MessageBoxResult.Cancel) ? MessageBoxResult.Cancel
            : buttons.Any(b => b.result == MessageBoxResult.No) ? MessageBoxResult.No
            : buttons[^1].result;
        for (var i = 0; i < buttons.Length; i++)
        {
            var (label, value) = buttons[i];
            var button = new Button
            {
                Content = label,
                MinWidth = 92,
                Padding = new Thickness(16, 8, 16, 8),
                Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0),
                IsDefault = i == 0,
                IsCancel = value == escape,
            };
            if (i == 0) button.Style = (Style)Application.Current.FindResource("PrimaryButton");
            button.Click += (_, _) => { result = value; window.Close(); };
            row.Children.Add(button);
        }

        var body = new StackPanel
        {
            Margin = new Thickness(26, 22, 24, 20),
            Children =
            {
                new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, FontFamily = (FontFamily)Application.Current.FindResource("DisplayFont") },
                // A long message (the update log) scrolls instead of growing off the screen.
                new ScrollViewer
                {
                    MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 0),
                    Content = new TextBlock
                    {
                        Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 19,
                        Foreground = (Brush)Application.Current.FindResource("Muted"),
                    },
                },
                row,
            },
        };
        window.Content = body;
        window.Loaded += (_, _) => Motion.Enter(body, ms: 240);
        result = escape;
        // The window that asked steps back while the question is up.
        using (Motion.Dim(owner)) window.ShowDialog();
        return result;
    }

    /// <summary>Tells the user something, with one OK button.</summary>
    public static void Tell(Window? owner, string title, string message) => Ask(owner, title, message, ("OK", MessageBoxResult.OK));
}
