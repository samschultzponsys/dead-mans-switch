using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace DeadMansSwitch
{
    /// <summary>
    /// Shown instead of the timer when another copy of the app is running that
    /// can't be asked to come forward (an old version, or another install).
    /// Starting a second timer would leave one running after the other quits.
    /// </summary>
    sealed class AlreadyRunningWindow : Window
    {
        public AlreadyRunningWindow(string message)
        {
            Title = "Dead Man's Switch is already running";
            Width = 440;
            SizeToContent = SizeToContent.Height;
            CanResize = false;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = new SolidColorBrush(Color.Parse("#1B1C20"));

            var ok = new Button
            {
                Content = "OK",
                HorizontalAlignment = HorizontalAlignment.Right,
                MinWidth = 90,
                HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            ok.Click += (s, e) => Close();

            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = "Dead Man's Switch is already running", FontSize = 17, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White },
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#C9CBD1")) },
                    ok,
                },
            };
        }
    }
}
