using System.Windows;
using System.Windows.Threading;
using System;
using System.IO;
using System.Threading;
using CodeXUsageFloat.Services;

namespace CodeXUsageFloat;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = "Local\\CodeXUsageFloat.Singleton";
    private const string ActivateEventName = "Local\\CodeXUsageFloat.Activate";

    private MainWindow? _window;
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _activateCancellation;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            // Do not create a second tray/window instance. Ask the existing
            // process to show itself, then terminate this launcher quietly.
            try
            {
                using var activateEvent = EventWaitHandle.OpenExisting(ActivateEventName);
                activateEvent.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // The existing process may be between startup and event setup.
            }
            finally
            {
                mutex.Dispose();
            }

            Shutdown();
            return;
        }

        _singleInstanceMutex = mutex;
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateCancellation = new CancellationTokenSource();
        _ = WatchForActivationAsync(_activateCancellation.Token);

        var settings = new SettingsService();
        var provider = new CodexCliUsageProvider();
        _window = new MainWindow(provider, settings);
        MainWindow = _window;
        _window.Show();
    }

    private async Task WatchForActivationAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && _activateEvent is not null)
            {
                await Task.Run(() => _activateEvent.WaitOne(), cancellationToken);
                if (!cancellationToken.IsCancellationRequested)
                {
                    await Dispatcher.InvokeAsync(() => _window?.ActivateFromExternalLaunch());
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void ExitApplication()
    {
        _window?.AllowShutdown();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateCancellation?.Cancel();
        _activateEvent?.Dispose();
        _activateCancellation?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logPath = Path.Combine(AppContext.BaseDirectory, "codex-float-errors.log");
        try
        {
            File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] {e.Exception}\n");
        }
        catch
        {
            // Logging must never become the reason the tray app terminates.
        }

        e.Handled = true;
    }
}
