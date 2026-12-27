using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace DeadMansSwitch
{
    public class App : Application
    {
        public override void Initialize() => AvaloniaXamlLoader.Load(this);

        public override void OnFrameworkInitializationCompleted()
        {
            // The self-test and screenshots build their own window on the headless platform.
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                if (Program.OtherCopy != null)
                {
                    desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnMainWindowClose;
                    desktop.MainWindow = new AlreadyRunningWindow(Program.OtherCopy);
                    base.OnFrameworkInitializationCompleted();
                    return;
                }
                desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
                var settings = Settings.Load();
                AppLog.Write($"Settings: check every {settings.CheckMinutes} min, {settings.WarnSeconds}-second warning, then {settings.EndAction}; "
                           + $"close to tray {(settings.CloseToTray == true ? "on" : "off")}");
                var window = new MainWindow(settings);
                desktop.MainWindow = window;
                SingleInstance.ListenForShow(() => Dispatcher.UIThread.Post(window.ShowWindow));
            }
            base.OnFrameworkInitializationCompleted();
        }
    }
}
