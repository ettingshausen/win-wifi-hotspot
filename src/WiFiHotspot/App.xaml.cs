using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WiFiHotspot.Core.Diagnostics;
using WiFiHotspot.Services;
using WiFiHotspot.ViewModels;
using WiFiHotspot.Views;

namespace WiFiHotspot;

public partial class App : Application
{
    private IHost? _host;
    private static readonly string CrashLogPath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "crash.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        // Global exception handlers - write to crash.log
        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            WriteCrashLog("AppDomain.UnhandledException", args.ExceptionObject as Exception);
        };
        DispatcherUnhandledException += (s, args) =>
        {
            WriteCrashLog("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            WriteCrashLog("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        try
        {
            base.OnStartup(e);

            _host = Host.CreateDefaultBuilder()
                .ConfigureServices((_, services) =>
                {
                    services.AddCoreServices();
                    services.AddUiServices();
                })
                .Build();

            var mainWindow = new MainWindow
            {
                DataContext = _host.Services.GetRequiredService<MainWindowViewModel>()
            };

            // Wire up shutdown when main window closes
            mainWindow.Closed += (_, _) => Shutdown();

            mainWindow.Show();
        }
        catch (Exception ex)
        {
            WriteCrashLog("OnStartup", ex);
            MessageBox.Show(
                $"启动失败:\n{ex.Message}\n\n详细信息已写入:\n{CrashLogPath}",
                "WiFi Hotspot - 错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_host?.Services is not null)
            {
                var orchestrator = _host.Services.GetService<Core.Orchestration.IHotspotOrchestrator>();
                if (orchestrator is not null)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await orchestrator.StopAsync(cts.Token);
                }
            }
        }
        catch { /* best effort cleanup */ }

        try
        {
            if (_host is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync();
            else
                _host?.Dispose();
        }
        catch { }

        base.OnExit(e);
    }

    private static void WriteCrashLog(string source, Exception? ex)
    {
        try
        {
            var message = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}\n" +
                $"{ex?.ToString() ?? "null exception"}\n" +
                new string('-', 80) + "\n";
            File.AppendAllText(CrashLogPath, message);
        }
        catch { /* can't write log */ }
    }
}
