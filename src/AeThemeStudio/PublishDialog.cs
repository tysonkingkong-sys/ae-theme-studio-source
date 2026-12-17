using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AeThemeStudio;

/// <summary>
/// The question before a theme goes public: what it's called, who it's by, and a tick that it's yours to share.
/// Publish stays off until there's a name and the box is ticked.
/// </summary>
public static class PublishDialog
{
    public readonly record struct Answer(string Name, string Author);

    public static Answer? Ask(Window owner, string name, string author, string storeName)
    {
        Answer? answer = null;
        var window = new Window
        {
            Title = "Publish this theme",
            SizeToContent = SizeToContent.WidthAndHeight,
            Width = 460,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = (Brush)Application.Current.FindResource("Bg"),
            Foreground = (Brush)Application.Current.FindResource("Text"),
            FontFamily = (FontFamily)Application.Current.FindResource("UiFont"),
            FontSize = 14,
            UseLayoutRounding = true,
        };
        WindowLook.Apply(window);

        TextBlock Caption(string text, double top = 0) => new()
        {
            Text = text, Style = (Style)Application.Current.FindResource("Caption"), Margin = new Thickness(0, top, 0, 4),
        };

        var nameBox = new TextBox { Text = name, MaxLength = 80 };
        System.Windows.Automation.AutomationProperties.SetName(nameBox, "Theme name");
        var authorBox = new TextBox { Text = author, MaxLength = 60 };
        System.Windows.Automation.AutomationProperties.SetName(authorBox, "Your name");
        var mine = new CheckBox { Margin = new Thickness(0, 18, 0, 0) };
        mine.Content = new TextBlock
        {
            Text = "I made this, or I'm allowed to share everything in it (pictures, sounds, fonts).",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 340,
        };

        var publish = new Button { Content = "Publish", MinWidth = 92, Padding = new Thickness(16, 8, 16, 8), IsDefault = true, IsEnabled = false };
        publish.Style = (Style)Application.Current.FindResource("PrimaryButton");
        var cancel = new Button { Content = "Cancel", MinWidth = 92, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        void Update() => publish.IsEnabled = mine.IsChecked == true && nameBox.Text.Trim().Length > 0;
        nameBox.TextChanged += (_, _) => Update();
        mine.Checked += (_, _) => Update();
        mine.Unchecked += (_, _) => Update();
        publish.Click += (_, _) =>
        {
            answer = new Answer(nameBox.Text.Trim(), authorBox.Text.Trim());
            window.Close();
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        buttons.Children.Add(publish);
        buttons.Children.Add(cancel);

        var body = new StackPanel { Margin = new Thickness(26, 22, 24, 20), Width = 400 };
        body.Children.Add(new TextBlock
        {
            Text = "Publish this theme", FontSize = 17, FontWeight = FontWeights.SemiBold,
            FontFamily = (FontFamily)Application.Current.FindResource("DisplayFont"),
        });
        body.Children.Add(new TextBlock
        {
            Text = $"It goes to {storeName} with its pictures and sounds, and shows up in the Community section of everyone using AE Theme Studio. Once it's published you can't edit it or take it back from here.",
            TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, 10, 0, 6),
            Foreground = (Brush)Application.Current.FindResource("Muted"),
        });
        body.Children.Add(Caption("Name", 10));
        body.Children.Add(nameBox);
        body.Children.Add(Caption("By (shown on the card; leave empty to stay anonymous)", 12));
        body.Children.Add(authorBox);
        body.Children.Add(mine);
        body.Children.Add(buttons);

        window.Content = body;
        window.Loaded += (_, _) => { Motion.Enter(body, ms: 240); nameBox.Focus(); nameBox.SelectAll(); };
        using (Motion.Dim(owner)) window.ShowDialog();
        return answer;
    }
}
