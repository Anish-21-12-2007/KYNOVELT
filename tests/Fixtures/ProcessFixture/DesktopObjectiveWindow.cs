using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;

namespace ProcessFixture;

internal static class DesktopObjectiveWindow
{
    internal static int Run(bool browser, bool checkbox = false, string? closePrompt = null)
    {
        var panel = new StackPanel { Margin = new Thickness(60) };
        var window = new Window
        {
            Title = checkbox ? "KYNOVELT scratch checkbox fixture" : browser ? "Chrome profile picker fixture" : "Visual Studio Code fixture",
            WindowState = browser ? WindowState.Maximized : WindowState.Normal,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Width = 590,
            Height = 410,
            Background = Brushes.WhiteSmoke,
            Content = panel
        };
        if (closePrompt != null)
        {
            window.Closing += (_, e) =>
            {
                var close = new Button { Content = "Close all tabs" };
                var dialog = new Window
                {
                    Owner = window, Width = 360, Height = 150, Title = "Offline tab close fixture",
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new StackPanel { Children = { new TextBlock { Text = closePrompt }, close } }
                };
                close.Click += (_, _) => dialog.DialogResult = true;
                e.Cancel = dialog.ShowDialog() != true;
            };
        }
        if (checkbox)
        {
            panel.Children.Add(new CheckBox { Content = "Show sample details", HorizontalAlignment = HorizontalAlignment.Left });
        }
        else if (browser)
        {
            AddButton("Perplexity profile", () =>
            {
                panel.Children.Clear();
                window.Title = "Perplexity browser fixture";
                AddText("Perplexity profile active");
                AddButton("Search codex", () =>
                {
                    panel.Children.RemoveAt(1);
                    window.Title = "codex search results · Perplexity fixture";
                    AddText("Search results for codex");
                });
                var address = new TextBox { Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
                panel.Children.Add(address);
                window.PreviewKeyDown += (_, e) =>
                {
                    if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
                    {
                        address.Focus();
                        address.SelectAll();
                        e.Handled = true;
                    }
                    else if (e.Key == Key.Enter && address.IsKeyboardFocused)
                    {
                        window.Title = address.Text + " search results · Perplexity fixture";
                        e.Handled = true;
                    }
                };
            });
        }
        else
        {
            AddButton("Open Copilot Chat", () =>
            {
                panel.Children.Clear();
                AddText("Copilot Chat panel");
            });
        }
        return new Application { ShutdownMode = ShutdownMode.OnMainWindowClose }.Run(window);

        void AddButton(string title, Action action)
        {
            var button = new Button
            {
                Content = title,
                HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(18, 8, 18, 8)
            };
            button.Click += (_, _) => action();
            panel.Children.Add(button);
        }

        void AddText(string title) => panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 24,
            Margin = new Thickness(0, 0, 0, 14)
        });
    }
}
