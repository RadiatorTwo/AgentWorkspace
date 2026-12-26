using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AgentWorkspace.Desktop.Views;

public sealed partial class SettingsWindow : Window
{
    public SettingsWindow() => InitializeComponent();
    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
