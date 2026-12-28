using Alynt.Desktop.Diagnostics;
using Microsoft.UI.Xaml;

namespace Alynt.Desktop;

public partial class App : Application
{
    private MainWindow? _window;
    private Mutex? _instance;
    private EventWaitHandle? _activate;
    private RegisteredWaitHandle? _activationListener;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    private bool ClaimInstance(bool background)
    {
        var name = @"Local\Alynt.Desktop." + System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Show");
        _instance = new Mutex(false, name);
        try { if (_instance.WaitOne(0)) return true; }
        catch (AbandonedMutexException) { return true; }
        if (!background)
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            foreach (var other in System.Diagnostics.Process.GetProcessesByName(self.ProcessName))
            {
                using (other)
                {
                    try
                    {
                        if (other.Id != self.Id && other.SessionId == self.SessionId)
                            AllowSetForegroundWindow(other.Id);
                    }
                    catch (InvalidOperationException) { }
                }
            }
            _activate.Set();
        }
        return false;
    }

    public App()
    {
        StartupLog.Write("App constructor started.");
        InitializeComponent();
        UnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        StartupLog.Write("App constructor completed.");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        StartupLog.Write("App launch started.");
        try
        {
            var startInBackground = args.Arguments
                .Contains("--background", StringComparison.OrdinalIgnoreCase);
            if (!ClaimInstance(startInBackground))
            {
                Exit();
                return;
            }
            _window = new MainWindow();
            var dispatcher = _window.DispatcherQueue;
            _activationListener = ThreadPool.RegisterWaitForSingleObject(_activate!,
                (_, _) => dispatcher.TryEnqueue(_window.BringToFront), null, Timeout.Infinite, false);
            _window.Closed += (_, _) => _activationListener.Unregister(null);
            StartupLog.Write("MainWindow constructed.");
            _window.Activate();
            if (startInBackground)
            {
                _window.StartInBackground();
            }
            StartupLog.Write("MainWindow activated.");
        }
        catch (Exception exception)
        {
            StartupLog.WriteException("App launch failed", exception);
            throw;
        }
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
    {
        StartupLog.WriteException("WinUI unhandled exception", args.Exception);
        System.Diagnostics.Debug.WriteLine(args.Exception);
    }

    private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception exception)
        {
            StartupLog.WriteException("AppDomain unhandled exception", exception);
        }
        else
        {
            StartupLog.Write($"AppDomain unhandled object: {args.ExceptionObject}");
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args) =>
        StartupLog.WriteException("Unobserved task exception", args.Exception);
}
