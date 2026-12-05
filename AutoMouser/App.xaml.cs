using AutoMouser.Core.Models;
using AutoMouser.Core.Services;
using AutoMouser.ViewModels;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel;
using Windows.Storage;

namespace AutoMouser;

public partial class App : Application
{
    private SingleInstanceLock? _instanceLock;
    private CancellationTokenSource? _minerCts;

    public static MainWindow? MainWindowInstance { get; private set; }
    public static MainViewModel ViewModel { get; private set; } = null!;
    public static TwitchClient Client { get; private set; } = null!;
    public static SettingsService Settings { get; private set; } = null!;
    public static LocalizationService L10n { get; private set; } = null!;
    public static bool IsPackagedApp { get; private set; }
    public static string DataDirectory { get; private set; } = AppContext.BaseDirectory;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnAppUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnAppUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        WriteCrashLog("XamlUnhandledException", e.Exception);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        WriteCrashLog("DomainUnhandledException", e.ExceptionObject as Exception);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static readonly object _logLock = new();
    [ThreadStatic] private static bool _inLog;

    public static void WriteCrashLog(string source, Exception? ex)
    {
        if (_inLog) return;
        _inLog = true;
        try
        {
            lock (_logLock)
            {
                Directory.CreateDirectory(DataDirectory);
                var logFile = Path.Combine(DataDirectory, "crash.log");
                File.AppendAllText(logFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}] {ex?.GetType().FullName}: {ex?.Message}\n{ex?.StackTrace}\n\n");
            }
        }
        catch { }
        finally
        {
            _inLog = false;
        }
    }

    private static string ResolveDataDirectory()
    {
        try
        {
            _ = Package.Current.Id;
            IsPackagedApp = true;
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoMouser"); Directory.CreateDirectory(dir); return dir;
        }
        catch
        {
            IsPackagedApp = false;
            return AppContext.BaseDirectory;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var cliArgs = LaunchArguments.Parse(Environment.GetCommandLineArgs().Skip(1).ToArray());
            if (cliArgs.ShowVersion)
            {
                Environment.Exit(0);
                return;
            }

            DataDirectory = ResolveDataDirectory();
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(DataDirectory, "WebView2"));
            Settings = new SettingsService(DataDirectory, cliArgs);

            _instanceLock = new SingleInstanceLock();
            if (!_instanceLock.TryAcquire(Settings.LockPath))
            {
                Environment.Exit(3);
                return;
            }

            var langDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Lang");
            L10n = new LocalizationService(langDir);
            L10n.SetLanguage(Settings.Data.Language);
            MainWindowInstance = new MainWindow();
            ViewModel = new MainViewModel(MainWindowInstance.DispatcherQueue, Settings, L10n, MainWindowInstance);
            Client = new TwitchClient(Settings, L10n, ViewModel);
            ViewModel.AttachClient(Client);
            MainWindowInstance.InitializeViewModel(ViewModel);

            bool startMinimized = cliArgs.Tray || (IsPackagedApp && Settings.Data.AutostartTray && WasLaunchedByStartupTask());
            if (startMinimized)
            {
                MainWindowInstance.HideToTray();
            }
            else
            {
                MainWindowInstance.Activate();
            }

            _minerCts = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                await Client.RunAsync(_minerCts.Token);
            });
        }
        catch (Exception ex)
        {
            WriteCrashLog("OnLaunched", ex);
            throw;
        }
    }

    private static bool WasLaunchedByStartupTask()
    {
        try
        {
            var activated = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
            return activated.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.StartupTask;
        }
        catch
        {
            return false;
        }
    }

    public async Task ShutdownApplicationAsync()
    {
        ViewModel.MarkCloseRequested();
        Client.RequestClose();
        _minerCts?.Cancel();
        try
        {
            await Client.ShutdownAsync();
        }
        catch { }
        Settings.Save(force: true);
        _instanceLock?.Dispose();
        Exit();
    }
}






