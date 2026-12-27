using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Desktop.Views;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkspace.Desktop;

public sealed class App : Application
{
    public ServiceProvider? Services { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Services = AppHost.Build(AppPaths.DataDirectory(), new AvaloniaUiPump());
            var services = Services.GetRequiredService<AppServices>();
            var vm = Services.GetRequiredService<MainViewModel>();
            services.Settings.Changed += s => services.Pump.Post(() => ApplyTheme(s.Theme));
            var window = new MainWindow { DataContext = vm };
            services.Dialogs = new DialogService(window);
            desktop.MainWindow = window;
            // The container is not disposed on exit, so the run directory is released here.
            var runDirectory = Services.GetRequiredService<OpenCodeRunDirectory>();
            desktop.Exit += (_, _) => runDirectory.Dispose();
            // The window appears immediately; the database, recovery and providers are initialised in the background.
            _ = Task.Run(async () =>
            {
                await vm.InitializeAsync();
                services.Pump.Post(() => { ApplyTheme(services.Settings.Current.Theme); window.ApplySavedLayout(services.Settings.Current); });
            });
        }
        base.OnFrameworkInitializationCompleted();
    }

    public void ApplyTheme(string theme) => RequestedThemeVariant = theme switch { "Light" => ThemeVariant.Light, "System" => ThemeVariant.Default, _ => ThemeVariant.Dark };
}
