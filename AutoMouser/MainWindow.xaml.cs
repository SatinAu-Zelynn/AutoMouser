using System.Runtime.InteropServices;
using AutoMouser.Core.Interfaces;
using AutoMouser.Services;
using AutoMouser.ViewModels;
using AutoMouser.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using WinRT.Interop;

namespace AutoMouser;

public sealed partial class MainWindow : Window
{
    private MainViewModel? _viewModel;
    private NativeTrayService? _trayService;
    private bool _isExiting;
    private bool _pendingMaximize;
    private RectInt32 _lastNormalBounds;
    private readonly TaskCompletionSource<bool> _loadedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    public MainWindow()
    {
        InitializeComponent();

        RootGrid.Loaded += (_, _) => _loadedTcs.TrySetResult(true);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        RestoreWindowPlacement();
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += OnAppWindowClosing;
        Activated += OnFirstActivated;

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Icons", "pickaxe.ico");
        if (File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);

        var pngPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Square44x44Logo.png");
        if (File.Exists(pngPath))
            TitleBarIcon.Source = new BitmapImage(new Uri(pngPath));

        _trayService = new NativeTrayService(iconPath, "AutoMouser");
        _trayService.ShowRequested += () => DispatcherQueue.TryEnqueue(() => NavigateAndRestore("Main"));
        _trayService.InventoryRequested += () => DispatcherQueue.TryEnqueue(() => NavigateAndRestore("Inventory"));
        _trayService.SettingsRequested += () => DispatcherQueue.TryEnqueue(() => NavigateAndRestore("Settings"));
        _trayService.ExitRequested += () => DispatcherQueue.TryEnqueue(async () => await ExitFromTrayAsync());
    }

    public void InitializeViewModel(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.StatusText))
                TitleBarStatusText.Text = $"· {_viewModel.StatusText}";
        };

        TitleBarStatusText.Text = $"· {_viewModel.StatusText}";
        NavView.SelectedItem = NavView.MenuItems[0];
        ContentFrame.Navigate(typeof(MainPage));
    }

    public void UpdateTrayIcon(TrayIconState state)
    {
        var fileName = state switch
        {
            TrayIconState.Active => "active.ico",
            TrayIconState.Idle => "idle.ico",
            TrayIconState.Maint => "maint.ico",
            TrayIconState.Error => "error.ico",
            _ => "pickaxe.ico"
        };

        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Icons", fileName);
        if (File.Exists(path))
        {
            AppWindow.SetIcon(path);
            _trayService?.UpdateIcon(path);
        }
    }

    public void UpdateTrayTooltip(string text) => _trayService?.UpdateTooltip(text);
    public void ShowTrayNotification(string title, string message) => _trayService?.ShowBalloon(title, message);

    public void HideToTray() => AppWindow.Hide();

    public void RestoreFromTray()
    {
        AppWindow.Show();
        Activate();
    }

    public void NavigateAndRestore(string tag)
    {
        RestoreFromTray();
        var item = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag?.ToString() == tag);
        if (item is not null)
            NavView.SelectedItem = item;

        var pageType = tag switch
        {
            "Main" => typeof(MainPage),
            "Inventory" => typeof(InventoryPage),
            "Settings" => typeof(SettingsPage),
            "Help" => typeof(HelpPage),
            _ => null
        };
        if (pageType is not null && ContentFrame.CurrentSourcePageType != pageType)
            ContentFrame.Navigate(pageType);
    }

    public async Task<string?> ShowLoginDialogAsync(string loginUrl)
    {
        RestoreFromTray();
        if (RootGrid.XamlRoot is null)
            await _loadedTcs.Task;

        var loginWin = new LoginWindow(loginUrl);
        loginWin.Activate();
        return await loginWin.TokenTask;
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item) return;
        var pageType = item.Tag?.ToString() switch
        {
            "Main" => typeof(MainPage),
            "Inventory" => typeof(InventoryPage),
            "Settings" => typeof(SettingsPage),
            "Help" => typeof(HelpPage),
            _ => null
        };

        if (pageType is not null && ContentFrame.CurrentSourcePageType != pageType)
            ContentFrame.Navigate(pageType);
    }

    private void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        Activated -= OnFirstActivated;
        if (_pendingMaximize)
        {
            _pendingMaximize = false;
            (AppWindow.Presenter as OverlappedPresenter)?.Maximize();
        }
    }

    private void RestoreWindowPlacement()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        uint dpi = GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)Math.Round(900 * scale);
            presenter.PreferredMinimumHeight = (int)Math.Round(600 * scale);
        }

        var data = App.Settings.Data;
        int w = data.WindowWidth;
        int h = data.WindowHeight;
        int x = data.WindowX;
        int y = data.WindowY;

        bool validSaved = w >= 800 && h >= 560;
        if (validSaved && x != int.MinValue && y != int.MinValue)
        {
            var center = new PointInt32(x + w / 2, y + h / 2);
            var workArea = DisplayArea.GetFromPoint(center, DisplayAreaFallback.Nearest).WorkArea;
            bool intersects = x < workArea.X + workArea.Width && x + w > workArea.X
                           && y < workArea.Y + workArea.Height && y + h > workArea.Y;
            if (intersects)
            {
                AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
                _lastNormalBounds = new RectInt32(x, y, w, h);
                _pendingMaximize = data.WindowMaximized;
                return;
            }
        }

        var primaryWorkArea = DisplayArea.Primary.WorkArea;
        if (validSaved)
        {
            w = Math.Min(w, (int)(primaryWorkArea.Width * 0.9));
            h = Math.Min(h, (int)(primaryWorkArea.Height * 0.9));
        }
        else
        {
            w = Math.Min((int)Math.Round(1280 * scale), (int)(primaryWorkArea.Width * 0.9));
            h = Math.Min((int)Math.Round(880 * scale), (int)(primaryWorkArea.Height * 0.9));
        }

        int cx = primaryWorkArea.X + (primaryWorkArea.Width - w) / 2;
        int cy = primaryWorkArea.Y + (primaryWorkArea.Height - h) / 2;
        AppWindow.MoveAndResize(new RectInt32(cx, cy, w, h));
        _lastNormalBounds = new RectInt32(cx, cy, w, h);
        _pendingMaximize = data.WindowMaximized;
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidSizeChange && !args.DidPositionChange) return;
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State != OverlappedPresenterState.Restored)
            return;

        var pos = AppWindow.Position;
        var size = AppWindow.Size;
        if (size.Width >= 800 && size.Height >= 560)
        {
            _lastNormalBounds = new RectInt32(pos.X, pos.Y, size.Width, size.Height);
        }
    }

    private void SaveWindowPlacement()
    {
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        if (presenter?.State == OverlappedPresenterState.Minimized)
            return;

        var data = App.Settings.Data;
        if (presenter?.State == OverlappedPresenterState.Maximized)
        {
            data.WindowMaximized = true;
            if (_lastNormalBounds.Width >= 800 && _lastNormalBounds.Height >= 560)
            {
                data.WindowX = _lastNormalBounds.X;
                data.WindowY = _lastNormalBounds.Y;
                data.WindowWidth = _lastNormalBounds.Width;
                data.WindowHeight = _lastNormalBounds.Height;
            }
        }
        else
        {
            data.WindowMaximized = false;
            var pos = AppWindow.Position;
            var size = AppWindow.Size;
            if (size.Width >= 800 && size.Height >= 560)
            {
                data.WindowX = pos.X;
                data.WindowY = pos.Y;
                data.WindowWidth = size.Width;
                data.WindowHeight = size.Height;
                _lastNormalBounds = new RectInt32(pos.X, pos.Y, size.Width, size.Height);
            }
        }

        App.Settings.Save(force: true);
    }

    private async Task ExitFromTrayAsync()
    {
        if (_isExiting) return;
        _isExiting = true;
        SaveWindowPlacement();
        _trayService?.Dispose();
        await ((App)Application.Current).ShutdownApplicationAsync();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_isExiting) return;
        args.Cancel = true;
        SaveWindowPlacement();
        HideToTray();
    }
}

