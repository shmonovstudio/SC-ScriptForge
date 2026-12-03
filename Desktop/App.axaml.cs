using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace SC.ScriptForge;

public sealed partial class App : Application
{
    private ServiceProvider? _services;
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _services = Bootstrap.CreateServices();
            var window = _services.GetRequiredService<MainWindow>();
            desktop.MainWindow = window;
            // Async click handlers rethrow on the UI thread; an error in one action must not close the whole app
            // with unsaved work. Such errors are logged and shown in the notice bar like guarded actions.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                if (e.Exception is OutOfMemoryException or InsufficientExecutionStackException) return;
                e.Handled = true;
                window.ReportUnexpectedError(e.Exception);
            };
            desktop.Exit += (_, _) => _services.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
