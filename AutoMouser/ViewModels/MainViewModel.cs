using System.Collections.ObjectModel;
using System.Text;
using AutoMouser.Core.Constants;
using AutoMouser.Core.Interfaces;
using AutoMouser.Core.Models;
using AutoMouser.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;

namespace AutoMouser.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IMinerUiSink
{
    private readonly DispatcherQueue _dispatcher;
    private readonly SettingsService _settings;
    private readonly LocalizationService _l10n;
    private readonly MainWindow _window;
    private TwitchClient? _client;

    private readonly StringBuilder _consoleBuffer = new();
    private readonly DispatcherQueueTimer _progressTimer;
    private bool _loadingSettings;

    public string AppVersionText { get; } = ResolveAppVersion();
    public string AboutText => $"AutoMouser v{AppVersionText} · 基于 Windows App SDK 2.6 + WinUI 3 + .NET 10 原生架构重构自 TwitchDropsMiner";

    private static string ResolveAppVersion()
    {
        try
        {
            var v = Windows.ApplicationModel.Package.Current.Id.Version;
            return $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        }
        catch
        {
            return System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? TwitchConstants.AppVersion;
        }
    }
    private int _remainingSeconds;
    private int _subMinuteCountdown;
    private TimedDrop? _activeDrop;

    public bool CloseRequested { get; private set; }
    public bool IsMinuteAlmostDone => _subMinuteCountdown <= 5;

    // Header & Status
    [ObservableProperty] private string _statusText = "初始化中...";
    [ObservableProperty] private string _loginStatusText = "未登录";
    [ObservableProperty] private string _userIdText = "-";
    [ObservableProperty] private bool _isInvalidateEnabled;
    [ObservableProperty] private TrayIconState _currentTrayState = TrayIconState.Pickaxe;
    [ObservableProperty] private string _trayTooltip = "AutoMouser";

    // Active Drop Progress
    [ObservableProperty] private string _activeGameName = "-";
    [ObservableProperty] private string _activeCampaignName = "-";
    [ObservableProperty] private string _activeDropName = "-";
    [ObservableProperty] private double _activeDropPercent;
    [ObservableProperty] private string _activeDropProgressText = "0 / 0 min";
    [ObservableProperty] private string _activeDropRemainingText = "--:--:--";
    [ObservableProperty] private double _activeCampaignPercent;
    [ObservableProperty] private string _activeCampaignProgressText = "0%";
    [ObservableProperty] private bool _hasActiveDrop;

    // Console
    [ObservableProperty] private string _consoleText = string.Empty;

    // Collections
    public ObservableCollection<ChannelItemViewModel> Channels { get; } = new();
    [ObservableProperty] private ChannelItemViewModel? _selectedChannel;

    public ObservableCollection<WebsocketShardViewModel> WebsocketShards { get; } = new();

    public ObservableCollection<CampaignCardViewModel> AllCampaigns { get; } = new();
    public ObservableCollection<CampaignCardViewModel> FilteredCampaigns { get; } = new();

    // Inventory Filters
    [ObservableProperty] private bool _filterNotLinked = true;
    [ObservableProperty] private bool _filterExpired = false;
    [ObservableProperty] private bool _filterExcluded = true;
    [ObservableProperty] private bool _filterUpcoming = true;
    [ObservableProperty] private bool _filterFinished = false;

    // Settings
    public ObservableCollection<string> AvailableGames { get; } = new();
    public ObservableCollection<string> PriorityGames { get; } = new();
    public ObservableCollection<string> ExcludedGames { get; } = new();

    [ObservableProperty] private bool _autostart;
    [ObservableProperty] private bool _autostartTray;
    [ObservableProperty] private bool _trayNotifications;
    [ObservableProperty] private int _priorityModeIndex;
    [ObservableProperty] private string _proxyText = string.Empty;
    [ObservableProperty] private int _connectionQuality = 1;
    [ObservableProperty] private bool _enableBadgesEmotes;
    [ObservableProperty] private bool _availableDropsCheck;

    [ObservableProperty] private string _newPriorityGame = string.Empty;
    [ObservableProperty] private string? _selectedPriorityGame;
    [ObservableProperty] private string _newExcludeGame = string.Empty;
    [ObservableProperty] private string? _selectedExcludeGame;

    public MainViewModel(
        DispatcherQueue dispatcher,
        SettingsService settings,
        LocalizationService l10n,
        MainWindow window)
    {
        _dispatcher = dispatcher;
        _settings = settings;
        _l10n = l10n;
        _window = window;

        _progressTimer = _dispatcher.CreateTimer();
        _progressTimer.Interval = TimeSpan.FromSeconds(1);
        _progressTimer.Tick += OnProgressTimerTick;

        LoadSettingsIntoViewModel();
    }

    public void AttachClient(TwitchClient client) => _client = client;
    public void MarkCloseRequested() => CloseRequested = true;

    private async Task LoadAutostartAsync()
    {
        var enabled = await AutostartService.IsEnabledAsync();
        RunOnUi(() => _autostart = enabled);
        RunOnUi(() => OnPropertyChanged(nameof(Autostart)));
    }

    private void LoadSettingsIntoViewModel()
    {
        _loadingSettings = true;
        try
        {
            _ = LoadAutostartAsync();
            AutostartTray = _settings.Data.AutostartTray;
            TrayNotifications = _settings.Data.TrayNotifications;
            PriorityModeIndex = (int)_settings.Data.PriorityMode;
            ProxyText = _settings.Data.Proxy;
            ConnectionQuality = _settings.Data.ConnectionQuality;
            EnableBadgesEmotes = _settings.Data.EnableBadgesEmotes;
            AvailableDropsCheck = _settings.Data.AvailableDropsCheck;

            FilterNotLinked = _settings.Data.FilterNotLinked;
            FilterExpired = _settings.Data.FilterExpired;
            FilterExcluded = _settings.Data.FilterExcluded;
            FilterUpcoming = _settings.Data.FilterUpcoming;
            FilterFinished = _settings.Data.FilterFinished;

            PriorityGames.Clear();
            foreach (var g in _settings.Data.Priority)
                PriorityGames.Add(g);

            ExcludedGames.Clear();
            foreach (var g in _settings.Data.Exclude.OrderBy(x => x))
                ExcludedGames.Add(g);
        }
        finally
        {
            _loadingSettings = false;
        }
        ApplyInventoryFilter();
    }

    partial void OnAutostartChanged(bool value)
    {
        AutostartService.SetEnabled(value, AutostartTray);
    }

    partial void OnAutostartTrayChanged(bool value)
    {
        _settings.Data.AutostartTray = value;
        _settings.MarkAltered();
        if (Autostart)
            AutostartService.SetEnabled(true, value);
        _settings.Save();
    }

    partial void OnTrayNotificationsChanged(bool value)
    {
        _settings.Data.TrayNotifications = value;
        _settings.MarkAltered();
        _settings.Save();
    }

    partial void OnPriorityModeIndexChanged(int value)
    {
        _settings.Data.PriorityMode = (PriorityMode)Math.Clamp(value, 0, 2);
        _settings.MarkAltered();
        _settings.Save();
    }

    partial void OnProxyTextChanged(string value)
    {
        _settings.Data.Proxy = value?.Trim() ?? string.Empty;
        _settings.MarkAltered();
        _settings.Save();
    }

    partial void OnConnectionQualityChanged(int value)
    {
        _settings.Data.ConnectionQuality = Math.Clamp(value, 1, 6);
        _settings.MarkAltered();
        _settings.Save();
    }

    partial void OnEnableBadgesEmotesChanged(bool value)
    {
        _settings.Data.EnableBadgesEmotes = value;
        _settings.MarkAltered();
        _settings.Save();
    }

    partial void OnAvailableDropsCheckChanged(bool value)
    {
        _settings.Data.AvailableDropsCheck = value;
        _settings.MarkAltered();
        _settings.Save();
    }

    partial void OnFilterNotLinkedChanged(bool value)
    {
        if (!_loadingSettings)
        {
            _settings.Data.FilterNotLinked = value;
            _settings.MarkAltered();
            _settings.Save();
        }
        ApplyInventoryFilter();
    }

    partial void OnFilterExpiredChanged(bool value)
    {
        if (!_loadingSettings)
        {
            _settings.Data.FilterExpired = value;
            _settings.MarkAltered();
            _settings.Save();
        }
        ApplyInventoryFilter();
    }

    partial void OnFilterExcludedChanged(bool value)
    {
        if (!_loadingSettings)
        {
            _settings.Data.FilterExcluded = value;
            _settings.MarkAltered();
            _settings.Save();
        }
        ApplyInventoryFilter();
    }

    partial void OnFilterUpcomingChanged(bool value)
    {
        if (!_loadingSettings)
        {
            _settings.Data.FilterUpcoming = value;
            _settings.MarkAltered();
            _settings.Save();
        }
        ApplyInventoryFilter();
    }

    partial void OnFilterFinishedChanged(bool value)
    {
        if (!_loadingSettings)
        {
            _settings.Data.FilterFinished = value;
            _settings.MarkAltered();
            _settings.Save();
        }
        ApplyInventoryFilter();
    }

    private void ApplyInventoryFilter()
    {
        FilteredCampaigns.Clear();
        var priorityOnly = _settings.Data.PriorityMode == PriorityMode.PriorityOnly;
        var prioritySet = _settings.Data.Priority;
        var excludeSet = _settings.Data.Exclude;

        foreach (var card in AllCampaigns)
        {
            if (!FilterNotLinked && !card.IsLinked) continue;
            if (!FilterExpired && card.IsExpired) continue;
            if (!FilterUpcoming && card.IsUpcoming) continue;
            if (!FilterFinished && card.IsFinished) continue;

            bool isExcluded = excludeSet.Contains(card.GameName) || (priorityOnly && !prioritySet.Contains(card.GameName));
            if (!FilterExcluded && isExcluded) continue;

            FilteredCampaigns.Add(card);
        }
    }

    // Commands
    [RelayCommand]
    private void SwitchChannel()
    {
        _client?.ChangeState(MinerState.ChannelSwitch);
    }

    [RelayCommand]
    private void RefreshInventory()
    {
        _client?.ChangeState(MinerState.InventoryFetch);
    }

    [RelayCommand]
    private void ApplyAndReload()
    {
        _settings.Save(force: true);
        _client?.ChangeState(MinerState.GamesUpdate);
    }

    [RelayCommand]
    private void FullRestart()
    {
        _settings.Save(force: true);
        _client?.ChangeState(MinerState.Restart);
    }

    [RelayCommand]
    private void Logout()
    {
        _client?.InvalidateAuth(deleteCookies: true);
    }

    [RelayCommand]
    private void ClearConsole()
    {
        _consoleBuffer.Clear();
        ConsoleText = string.Empty;
    }

    [RelayCommand]
    private void AddPriorityGame()
    {
        var game = NewPriorityGame?.Trim();
        if (string.IsNullOrEmpty(game) || PriorityGames.Contains(game)) return;
        PriorityGames.Add(game);
        _settings.Data.Priority = PriorityGames.ToList();
        _settings.MarkAltered();
        _settings.Save();
        NewPriorityGame = string.Empty;
    }

    [RelayCommand]
    private void RemovePriorityGame()
    {
        if (SelectedPriorityGame is null) return;
        PriorityGames.Remove(SelectedPriorityGame);
        _settings.Data.Priority = PriorityGames.ToList();
        _settings.MarkAltered();
        _settings.Save();
    }

    [RelayCommand]
    private void MovePriorityUp()
    {
        if (SelectedPriorityGame is null) return;
        int idx = PriorityGames.IndexOf(SelectedPriorityGame);
        if (idx <= 0) return;
        PriorityGames.Move(idx, idx - 1);
        _settings.Data.Priority = PriorityGames.ToList();
        _settings.MarkAltered();
        _settings.Save();
    }

    [RelayCommand]
    private void MovePriorityDown()
    {
        if (SelectedPriorityGame is null) return;
        int idx = PriorityGames.IndexOf(SelectedPriorityGame);
        if (idx < 0 || idx >= PriorityGames.Count - 1) return;
        PriorityGames.Move(idx, idx + 1);
        _settings.Data.Priority = PriorityGames.ToList();
        _settings.MarkAltered();
        _settings.Save();
    }

    [RelayCommand]
    private void AddExcludeGame()
    {
        var game = NewExcludeGame?.Trim();
        if (string.IsNullOrEmpty(game) || ExcludedGames.Contains(game)) return;
        ExcludedGames.Add(game);
        _settings.Data.Exclude = new HashSet<string>(ExcludedGames, StringComparer.Ordinal);
        _settings.MarkAltered();
        _settings.Save();
        NewExcludeGame = string.Empty;
    }

    [RelayCommand]
    private void RemoveExcludeGame()
    {
        if (SelectedExcludeGame is null) return;
        ExcludedGames.Remove(SelectedExcludeGame);
        _settings.Data.Exclude = new HashSet<string>(ExcludedGames, StringComparer.Ordinal);
        _settings.MarkAltered();
        _settings.Save();
    }

    private void OnProgressTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_remainingSeconds > 0)
            _remainingSeconds--;
        if (_subMinuteCountdown > 0)
            _subMinuteCountdown--;
        else
            _progressTimer.Stop();

        var ts = TimeSpan.FromSeconds(_remainingSeconds);
        ActiveDropRemainingText = $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
    }

    // IMinerUiSink implementation (all marshaled to UI thread)
    private void RunOnUi(Action action)
    {
        if (_dispatcher.HasThreadAccess)
            action();
        else
            _dispatcher.TryEnqueue(() => action());
    }

    public void Print(string message)
    {
        RunOnUi(() =>
        {
            _consoleBuffer.AppendLine($"[{DateTime.Now:HH:mm:ss}] {message}");
            if (_consoleBuffer.Length > 32000)
                _consoleBuffer.Remove(0, _consoleBuffer.Length - 24000);
            ConsoleText = _consoleBuffer.ToString();
        });
    }

    public void UpdateStatus(string statusText)
    {
        RunOnUi(() =>
        {
            StatusText = statusText;
            TrayTooltip = $"AutoMouser - {statusText}";
            _window.UpdateTrayTooltip(TrayTooltip);
        });
    }

    public void UpdateTrayIcon(TrayIconState state)
    {
        RunOnUi(() =>
        {
            CurrentTrayState = state;
            _window.UpdateTrayIcon(state);
        });
    }

    public void ShowTrayNotification(string title, string message)
    {
        RunOnUi(() => _window.ShowTrayNotification(title, message));
    }

    public void GrabAttention(bool sound = true)
    {
        RunOnUi(() => _window.RestoreFromTray());
    }

    public void UpdateLoginStatus(string statusText, long? userId)
    {
        RunOnUi(() =>
        {
            LoginStatusText = statusText;
            UserIdText = userId.HasValue ? userId.Value.ToString() : "-";
        });
    }

    public void SetInvalidateEnabled(bool enabled)
    {
        RunOnUi(() => IsInvalidateEnabled = enabled);
    }

    public void DisplayDrop(TimedDrop drop, bool countdown = true, bool subOne = false)
    {
        RunOnUi(() =>
        {
            _activeDrop = drop;
            HasActiveDrop = true;
            ActiveGameName = drop.Campaign.Game.Name;
            ActiveCampaignName = drop.Campaign.Name;
            ActiveDropName = drop.RewardsText();
            ActiveDropPercent = drop.Progress * 100.0;
            ActiveDropProgressText = $"{drop.CurrentMinutes} / {drop.RequiredMinutes} min ({drop.Progress:P0})";
            ActiveCampaignPercent = drop.Campaign.Progress * 100.0;
            ActiveCampaignProgressText = $"{drop.Campaign.ClaimedDrops}/{drop.Campaign.TotalDrops} ({drop.Campaign.Progress:P0})";

            int remMinutes = Math.Max(0, drop.RemainingMinutes - (subOne ? 1 : 0));
            _remainingSeconds = remMinutes * 60;
            _subMinuteCountdown = 60;
            var ts = TimeSpan.FromSeconds(_remainingSeconds);
            ActiveDropRemainingText = $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";

            if (countdown && remMinutes > 0)
                _progressTimer.Start();
            else
                _progressTimer.Stop();
        });
    }

    public void ClearDrop()
    {
        RunOnUi(() =>
        {
            _activeDrop = null;
            HasActiveDrop = false;
            _progressTimer.Stop();
            ActiveGameName = "-";
            ActiveCampaignName = "-";
            ActiveDropName = "-";
            ActiveDropPercent = 0;
            ActiveDropProgressText = "0 / 0 min";
            ActiveDropRemainingText = "--:--:--";
            ActiveCampaignPercent = 0;
            ActiveCampaignProgressText = "0%";
        });
    }

    public void StopProgressTimer()
    {
        RunOnUi(() =>
        {
            _progressTimer.Stop();
            _subMinuteCountdown = 0;
        });
    }

    public void SetAvailableGames(IReadOnlyCollection<Game> games)
    {
        RunOnUi(() =>
        {
            AvailableGames.Clear();
            foreach (var g in games.Select(x => x.Name).Distinct().OrderBy(x => x))
                AvailableGames.Add(g);
        });
    }

    public void ClearInventory()
    {
        RunOnUi(() =>
        {
            AllCampaigns.Clear();
            FilteredCampaigns.Clear();
        });
    }

    public void AddCampaign(DropsCampaign campaign)
    {
        RunOnUi(() =>
        {
            var card = new CampaignCardViewModel(campaign, _l10n);
            AllCampaigns.Add(card);
            ApplyInventoryFilter();
        });
    }

    public void UpdateDropInInventory(TimedDrop drop)
    {
        RunOnUi(() =>
        {
            var card = AllCampaigns.FirstOrDefault(c => c.Id == drop.Campaign.Id);
            card?.Refresh(_l10n);
        });
    }

    public void ClearChannels()
    {
        RunOnUi(() =>
        {
            Channels.Clear();
            SelectedChannel = null;
        });
    }

    public void DisplayChannel(Channel channel, bool add = false)
    {
        RunOnUi(() =>
        {
            var existing = Channels.FirstOrDefault(c => c.Id == channel.Id);
            if (existing is not null)
            {
                existing.Refresh(_l10n);
            }
            else if (add)
            {
                Channels.Add(new ChannelItemViewModel(channel, _l10n));
            }
        });
    }

    public void RemoveChannel(Channel channel)
    {
        RunOnUi(() =>
        {
            var existing = Channels.FirstOrDefault(c => c.Id == channel.Id);
            if (existing is not null)
                Channels.Remove(existing);
        });
    }

    public void SetWatchingChannel(Channel? channel)
    {
        RunOnUi(() =>
        {
            foreach (var item in Channels)
                item.IsWatching = channel is not null && item.Id == channel.Id;
        });
    }

    public Channel? GetSelectedChannel()
    {
        return SelectedChannel?.Model;
    }

    public void UpdateWebsocketShard(int index, string? status, int? topicsCount)
    {
        RunOnUi(() =>
        {
            var shard = WebsocketShards.FirstOrDefault(s => s.Index == index);
            if (shard is null)
            {
                shard = new WebsocketShardViewModel(index);
                WebsocketShards.Add(shard);
            }
            shard.Update(status, topicsCount);
        });
    }

    public void RemoveWebsocketShard(int index)
    {
        RunOnUi(() =>
        {
            var shard = WebsocketShards.FirstOrDefault(s => s.Index == index);
            if (shard is not null)
                WebsocketShards.Remove(shard);
        });
    }

    public Task<string?> RequestBrowserLoginAsync(string loginUrl, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUi(async () =>
        {
            try
            {
                var token = await _window.ShowLoginDialogAsync(loginUrl);
                tcs.TrySetResult(token);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task.WaitAsync(cancellationToken);
    }

    public Task<(string VerificationUri, string UserCode)?> ShowDeviceCodePromptAsync(
        string verificationUri, string userCode, CancellationToken cancellationToken)
    {
        Print($"OAuth Device Code: {userCode} -> {verificationUri}");
        return Task.FromResult<(string, string)?>((verificationUri, userCode));
    }
}

