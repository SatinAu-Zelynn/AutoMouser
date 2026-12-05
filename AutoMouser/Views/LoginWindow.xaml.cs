using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;

namespace AutoMouser.Views;

public sealed partial class LoginWindow : Window
{
    private readonly string _loginUrl;
    private readonly TaskCompletionSource<string?> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string?> TokenTask => _tcs.Task;

    public LoginWindow(string loginUrl)
    {
        _loginUrl = loginUrl;
        InitializeComponent();
        AppWindow.Resize(new SizeInt32(560, 720));
        Closed += (_, _) => _tcs.TrySetResult(null);
        Activated += OnFirstActivated;
    }

    private bool _initialized;
    private async void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            await LoginWebView.EnsureCoreWebView2Async();
            LoginWebView.CoreWebView2.NavigationStarting += OnNavigationStarting;
            LoginWebView.CoreWebView2.SourceChanged += OnSourceChanged;
            LoginWebView.Source = new Uri(_loginUrl);
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("LoginWindow.WebView2", ex);
            StatusInfoBar.Severity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error;
            StatusInfoBar.Message = $"WebView2 初始化失败：{ex.Message}";
        }
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        TryCaptureToken(args.Uri);
    }

    private void OnSourceChanged(CoreWebView2 sender, CoreWebView2SourceChangedEventArgs args)
    {
        TryCaptureToken(sender.Source);
    }

    private void TryCaptureToken(string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        var match = AccessTokenRegex().Match(url);
        if (match.Success)
        {
            var token = match.Groups[1].Value;
            _tcs.TrySetResult(token);
            DispatcherQueue.TryEnqueue(Close);
        }
    }

    [GeneratedRegex(@"#access_token=([A-Za-z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex AccessTokenRegex();
}
