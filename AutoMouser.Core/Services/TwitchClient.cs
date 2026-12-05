using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoMouser.Core.Constants;
using AutoMouser.Core.Exceptions;
using AutoMouser.Core.Interfaces;
using AutoMouser.Core.Models;

namespace AutoMouser.Core.Services;

public sealed class TwitchClient : IDisposable
{
    public SettingsService Settings { get; }
    public LocalizationService L10n { get; }
    public IMinerUiSink UiSink { get; }
    public ClientInfo ClientType { get; } = TwitchConstants.AndroidAppClient;

    public CookieContainer CookieContainer { get; private set; } = new();
    private HttpClient? _httpClient;
    private readonly RateLimiter _gqlLimiter = new(capacity: 5, windowSeconds: 1);

    private readonly AuthState _authState;
    public WebsocketPool Websocket { get; }

    private MinerState _state = MinerState.Idle;
    private TaskCompletionSource<bool> _stateChangeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _stateLock = new();

    public List<Game> WantedGames { get; } = new();
    public List<DropsCampaign> Inventory { get; } = new();
    public Dictionary<string, TimedDrop> DropsById { get; } = new();
    public Dictionary<string, DropsCampaign> CampaignsById { get; } = new();
    private readonly Queue<DateTimeOffset> _mntTriggers = new();

    public Dictionary<long, Channel> Channels { get; } = new();
    private readonly List<long> _channelOrder = new();
    public AwaitableValue<Channel> WatchingChannel { get; } = new();

    private CancellationTokenSource? _watchingTaskCts;
    private CancellationTokenSource? _watchingRestartCts;
    private CancellationTokenSource? _mntTaskCts;

    private readonly object _logLock = new();

    public TwitchClient(SettingsService settings, LocalizationService l10n, IMinerUiSink uiSink)
    {
        Settings = settings;
        L10n = l10n;
        UiSink = uiSink;
        _authState = new AuthState(this);
        Websocket = new WebsocketPool(this);
    }

    public HttpClient GetHttpClient()
    {
        if (_httpClient is not null)
            return _httpClient;

        int quality = Math.Clamp(Settings.Data.ConnectionQuality, 1, 6);
        Settings.Data.ConnectionQuality = quality;

        var handler = new SocketsHttpHandler
        {
            CookieContainer = CookieContainer,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.GZip,
            MaxConnectionsPerServer = 50,
            ConnectTimeout = TimeSpan.FromSeconds(5 * quality)
        };

        if (!string.IsNullOrWhiteSpace(Settings.Data.Proxy))
        {
            handler.Proxy = new WebProxy(Settings.Data.Proxy);
            handler.UseProxy = true;
        }

        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10 * quality)
        };
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ClientType.UserAgent);
        return _httpClient;
    }

    public void ClearCookieJar()
    {
        CookieContainer = new CookieContainer();
        _httpClient?.Dispose();
        _httpClient = null;
    }

    public Task WaitUntilLoginAsync(CancellationToken ct = default) => _authState.WaitUntilLoggedInAsync(ct);

    public async Task<AuthState> GetAuthAsync(CancellationToken ct = default)
    {
        await _authState.ValidateAsync(ct);
        return _authState;
    }

    public void InvalidateAuth(bool deleteCookies = true)
    {
        _authState.Invalidate(deleteCookies);
        ChangeState(MinerState.Restart);
    }

    public void ChangeState(MinerState newState)
    {
        TaskCompletionSource<bool> tcs;
        lock (_stateLock)
        {
            if (_state != MinerState.Exit)
                _state = newState;
            tcs = _stateChangeTcs;
        }
        tcs.TrySetResult(true);
    }

    private void ClearStateSignal()
    {
        lock (_stateLock)
        {
            if (_stateChangeTcs.Task.IsCompleted)
                _stateChangeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private Task WaitStateChangeAsync(CancellationToken ct)
    {
        lock (_stateLock)
        {
            return _stateChangeTcs.Task.WaitAsync(ct);
        }
    }

    public void RequestClose() => ChangeState(MinerState.Exit);

    public int GetPriority(Channel channel)
    {
        if (channel.Game is null) return int.MaxValue;
        int idx = WantedGames.IndexOf(channel.Game);
        return idx < 0 ? int.MaxValue : idx;
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        if (Settings.Args.Dump)
        {
            File.WriteAllText(Settings.DumpPath, string.Empty);
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunInternalAsync(ct);
                break;
            }
            catch (ReloadRequestException)
            {
                await ShutdownAsync();
            }
            catch (ExitRequestException)
            {
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (CaptchaRequiredException)
            {
                UiSink.Print(L10n.T("error", "captcha"));
                UiSink.UpdateTrayIcon(TrayIconState.Error);
                UiSink.UpdateStatus(L10n.T("gui", "status", "terminated"));
                UiSink.GrabAttention(sound: true);
                break;
            }
            catch (Exception ex)
            {
                LogError($"Fatal error: {ex}");
                UiSink.Print($"Fatal error encountered:\n{ex}");
                UiSink.UpdateTrayIcon(TrayIconState.Error);
                UiSink.UpdateStatus(L10n.T("gui", "status", "terminated"));
                UiSink.GrabAttention(sound: true);
                break;
            }
        }

        await ShutdownAsync();
    }

    private async Task RunInternalAsync(CancellationToken ct)
    {
        var auth = await GetAuthAsync(ct);
        await Websocket.StartAsync();

        _watchingTaskCts?.Cancel();
        _watchingTaskCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(() => WatchLoopAsync(_watchingTaskCts.Token));

        Websocket.AddTopics(new[]
        {
            new WebsocketTopic("User", "Drops", auth.UserId, ProcessDropsAsync),
            new WebsocketTopic("User", "Notifications", auth.UserId, ProcessNotificationsAsync)
        });

        bool fullCleanup = false;
        ChangeState(MinerState.InventoryFetch);

        while (!ct.IsCancellationRequested)
        {
            MinerState current;
            lock (_stateLock) current = _state;

            switch (current)
            {
                case MinerState.Idle:
                    if (Settings.Args.Dump)
                    {
                        RequestClose();
                        continue;
                    }
                    UiSink.UpdateTrayIcon(TrayIconState.Idle);
                    UiSink.UpdateStatus(L10n.T("gui", "status", "idle"));
                    StopWatching();
                    ClearStateSignal();
                    break;

                case MinerState.InventoryFetch:
                    UiSink.UpdateTrayIcon(TrayIconState.Maint);
                    await Websocket.StartAsync();
                    if (!await FetchInventoryAsync(ct))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(60), ct);
                        continue;
                    }
                    UiSink.SetAvailableGames(Inventory.Select(c => c.Game).Distinct().ToList());
                    Settings.Save();
                    ChangeState(MinerState.GamesUpdate);
                    break;

                case MinerState.GamesUpdate:
                    foreach (var campaign in Inventory)
                    {
                        if (!campaign.Upcoming)
                        {
                            foreach (var drop in campaign.Drops)
                            {
                                if (drop.CanClaim)
                                    await drop.ClaimAsync(ct);
                            }
                        }
                    }

                    WantedGames.Clear();
                    var exclude = Settings.Data.Exclude;
                    var priority = Settings.Data.Priority;
                    var priorityMode = Settings.Data.PriorityMode;
                    bool priorityOnly = priorityMode == PriorityMode.PriorityOnly;
                    var nextHour = DateTimeOffset.UtcNow.AddHours(1);

                    var sortedCampaigns = Inventory.ToList();
                    if (!priorityOnly)
                    {
                        if (priorityMode == PriorityMode.EndingSoonest)
                            sortedCampaigns = sortedCampaigns.OrderBy(c => c.EndsAt).ToList();
                        else if (priorityMode == PriorityMode.LowAvailabilityFirst)
                            sortedCampaigns = sortedCampaigns.OrderBy(c => c.Availability).ToList();
                    }

                    sortedCampaigns = sortedCampaigns
                        .OrderBy(c =>
                        {
                            int idx = priority.IndexOf(c.Game.Name);
                            return idx >= 0 ? idx : int.MaxValue;
                        })
                        .ToList();

                    foreach (var campaign in sortedCampaigns)
                    {
                        var game = campaign.Game;
                        if (!WantedGames.Contains(game)
                            && !exclude.Contains(game.Name)
                            && (!priorityOnly || priority.Contains(game.Name))
                            && campaign.CanEarnWithin(nextHour))
                        {
                            WantedGames.Add(game);
                        }
                    }

                    fullCleanup = true;
                    RestartWatching();
                    ChangeState(MinerState.ChannelsCleanup);
                    break;

                case MinerState.ChannelsCleanup:
                    UiSink.UpdateStatus(L10n.T("gui", "status", "cleanup"));
                    List<Channel> toRemove = (WantedGames.Count == 0 || fullCleanup)
                        ? Channels.Values.ToList()
                        : Channels.Values.Where(ch =>
                            !ch.AclBased && (ch.Offline || ch.Game is null || !WantedGames.Contains(ch.Game))).ToList();
                    fullCleanup = false;

                    if (toRemove.Count > 0)
                    {
                        var removeTopics = new List<string>(toRemove.Count * 2);
                        foreach (var ch in toRemove)
                        {
                            removeTopics.Add(WebsocketTopic.FormatTopicId("Channel", "StreamState", ch.Id));
                            removeTopics.Add(WebsocketTopic.FormatTopicId("Channel", "StreamUpdate", ch.Id));
                        }
                        Websocket.RemoveTopics(removeTopics);
                        foreach (var ch in toRemove)
                        {
                            Channels.Remove(ch.Id);
                            _channelOrder.Remove(ch.Id);
                            ch.Remove();
                        }
                    }

                    if (WantedGames.Count > 0)
                        ChangeState(MinerState.ChannelsFetch);
                    else
                    {
                        UiSink.Print(L10n.T("status", "no_campaign"));
                        ChangeState(MinerState.Idle);
                    }
                    break;

                case MinerState.ChannelsFetch:
                    UiSink.UpdateStatus(L10n.T("gui", "status", "gathering"));
                    var newChannels = new HashSet<Channel>(Channels.Values);
                    Channels.Clear();
                    _channelOrder.Clear();
                    UiSink.ClearChannels();

                    var noAcl = new HashSet<Game>();
                    var aclChannels = new HashSet<Channel>();
                    var fetchNextHour = DateTimeOffset.UtcNow.AddHours(1);

                    foreach (var campaign in Inventory)
                    {
                        if (WantedGames.Contains(campaign.Game) && campaign.CanEarnWithin(fetchNextHour))
                        {
                            if (campaign.AllowedChannels.Count > 0)
                                aclChannels.UnionWith(campaign.AllowedChannels);
                            else
                                noAcl.Add(campaign.Game);
                        }
                    }

                    aclChannels.ExceptWith(newChannels);
                    await BulkCheckOnlineAsync(aclChannels, ct);
                    newChannels.UnionWith(aclChannels);

                    foreach (var game in noAcl)
                    {
                        var live = await GetLiveStreamsAsync(game, limit: 20, dropsEnabled: true, ct: ct);
                        newChannels.UnionWith(live);
                    }

                    var orderedChannels = newChannels
                        .OrderBy(GetPriority)
                        .ThenByDescending(ch => ch.AclBased)
                        .ThenByDescending(ch => ch.Viewers ?? -1)
                        .ToList();

                    if (orderedChannels.Count > TwitchConstants.MaxChannels)
                    {
                        var trimmed = orderedChannels.Skip(TwitchConstants.MaxChannels).ToList();
                        orderedChannels = orderedChannels.Take(TwitchConstants.MaxChannels).ToList();
                        var trimTopics = new List<string>(trimmed.Count * 2);
                        foreach (var ch in trimmed)
                        {
                            trimTopics.Add(WebsocketTopic.FormatTopicId("Channel", "StreamState", ch.Id));
                            trimTopics.Add(WebsocketTopic.FormatTopicId("Channel", "StreamUpdate", ch.Id));
                        }
                        Websocket.RemoveTopics(trimTopics);
                    }

                    foreach (var ch in orderedChannels)
                    {
                        Channels[ch.Id] = ch;
                        _channelOrder.Add(ch.Id);
                        ch.Display(add: true);
                    }

                    var addTopics = new List<WebsocketTopic>(Channels.Count * 2);
                    foreach (var channelId in _channelOrder)
                    {
                        addTopics.Add(new WebsocketTopic("Channel", "StreamState", channelId, ProcessStreamStateAsync));
                        addTopics.Add(new WebsocketTopic("Channel", "StreamUpdate", channelId, ProcessStreamUpdateAsync));
                    }
                    Websocket.AddTopics(addTopics);

                    var prevWatching = WatchingChannel.GetOrDefault();
                    if (prevWatching is not null)
                    {
                        if (Channels.TryGetValue(prevWatching.Id, out var newWatching) && CanWatch(newWatching))
                            Watch(newWatching, updateStatus: false);
                        else
                            StopWatching();
                    }

                    foreach (var ch in orderedChannels)
                    {
                        if (CanWatch(ch))
                        {
                            var activeCamp = GetActiveCampaign(ch);
                            activeCamp?.FirstDrop?.Display(countdown: false, subOne: true);
                            break;
                        }
                    }

                    ChangeState(MinerState.ChannelSwitch);
                    break;

                case MinerState.ChannelSwitch:
                    if (Settings.Args.Dump)
                    {
                        RequestClose();
                        continue;
                    }
                    UiSink.UpdateStatus(L10n.T("gui", "status", "switching"));
                    Channel? nextWatching = null;
                    var selected = UiSink.GetSelectedChannel();
                    if (selected is not null && CanWatch(selected))
                    {
                        nextWatching = selected;
                    }
                    else
                    {
                        foreach (var ch in Channels.Values.OrderBy(GetPriority))
                        {
                            if (ShouldSwitch(ch))
                            {
                                nextWatching = ch;
                                break;
                            }
                        }
                    }

                    var currentWatching = WatchingChannel.GetOrDefault();
                    if (nextWatching is not null)
                    {
                        Watch(nextWatching);
                        ClearStateSignal();
                    }
                    else if (currentWatching is not null && CanWatch(currentWatching))
                    {
                        UiSink.UpdateStatus(L10n.T("status", "watching", ("channel", currentWatching.Name)));
                        ClearStateSignal();
                    }
                    else
                    {
                        UiSink.Print(L10n.T("status", "no_channel"));
                        ChangeState(MinerState.Idle);
                    }
                    break;

                case MinerState.Restart:
                    throw new ReloadRequestException();

                case MinerState.Exit:
                    UiSink.UpdateTrayIcon(TrayIconState.Pickaxe);
                    UiSink.UpdateStatus(L10n.T("gui", "status", "exiting"));
                    return;
            }

            await WaitStateChangeAsync(ct);
        }
    }

    private async Task WatchLoopAsync(CancellationToken ct)
    {
        var interval = TwitchConstants.WatchInterval;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var channel = await WatchingChannel.GetAsync(ct);
                if (!channel.Online)
                {
                    StopWatching();
                    continue;
                }

                var start = DateTimeOffset.UtcNow;
                bool succeeded = await channel.SendWatchAsync(ct);
                if (!succeeded)
                    LogCall($"Watch request failed for channel: {channel.Name}");

                var elapsed1 = (DateTimeOffset.UtcNow - start).TotalSeconds;
                var wait1 = Math.Max(0, 15.0 - Math.Min(elapsed1, 15.0));
                if (wait1 > 0)
                    await Task.Delay(TimeSpan.FromSeconds(wait1), ct);

                if (UiSink.IsMinuteAlmostDone)
                {
                    bool handled = false;
                    try
                    {
                        var op = TwitchConstants.GqlQueries["CurrentDrop"].WithVariables(new JsonObject
                        {
                            ["channelID"] = channel.Id.ToString()
                        });
                        var context = await GqlRequestAsync(op, ct);
                        if (context.TryGetProperty("data", out var data)
                            && data.TryGetProperty("currentUser", out var cu)
                            && cu.ValueKind == JsonValueKind.Object
                            && cu.TryGetProperty("dropCurrentSession", out var session)
                            && session.ValueKind == JsonValueKind.Object)
                        {
                            var dropId = session.GetProperty("dropID").GetString();
                            int currentMin = session.GetProperty("currentMinutesWatched").GetInt32();
                            if (dropId is not null && DropsById.TryGetValue(dropId, out var gqlDrop) && gqlDrop.CanEarn(channel))
                            {
                                gqlDrop.UpdateMinutes(currentMin);
                                LogCall($"Drop progress from GQL: {gqlDrop.Name} ({gqlDrop.Campaign.Game}, {gqlDrop.CurrentMinutes}/{gqlDrop.RequiredMinutes})");
                                handled = true;
                            }
                        }
                    }
                    catch (GqlException) { }

                    if (!handled)
                    {
                        var activeCampaign = GetActiveCampaign(channel);
                        if (activeCampaign is not null)
                        {
                            activeCampaign.BumpMinutes(channel);
                            var first = activeCampaign.FirstDrop;
                            if (first is not null)
                            {
                                first.Display();
                                LogCall($"Drop progress from active search: {first.Name} ({first.Campaign.Game}, {first.CurrentMinutes}/{first.RequiredMinutes})");
                            }
                        }
                        else
                        {
                            LogCall("No active drop could be determined");
                        }
                    }
                }

                var elapsed2 = (DateTimeOffset.UtcNow - start).TotalSeconds;
                var remaining = Math.Max(0, interval.TotalSeconds - Math.Min(elapsed2, interval.TotalSeconds));
                if (remaining > 0)
                {
                    await WatchSleepAsync(TimeSpan.FromSeconds(remaining), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogError($"WatchLoop error: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    private async Task WatchSleepAsync(TimeSpan delay, CancellationToken ct)
    {
        var restartCts = new CancellationTokenSource();
        var old = Interlocked.Exchange(ref _watchingRestartCts, restartCts);
        old?.Dispose();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, restartCts.Token);
        try
        {
            await Task.Delay(delay, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Woken early by RestartWatching()
        }
    }

    private async Task MaintenanceLoopAsync(CancellationToken ct)
    {
        var nextPeriod = DateTimeOffset.UtcNow.AddHours(1);
        while (!ct.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= nextPeriod) break;

            var nextTrigger = nextPeriod;
            while (_mntTriggers.Count > 0 && _mntTriggers.Peek() <= nextTrigger)
            {
                nextTrigger = _mntTriggers.Dequeue();
            }

            string triggerType = nextTrigger == nextPeriod ? "Reload" : "Cleanup";
            LogCall($"Maintenance task waiting until: {nextTrigger.ToLocalTime():T} ({triggerType})");

            var wait = nextTrigger - now;
            if (wait > TimeSpan.Zero)
            {
                try { await Task.Delay(wait, ct); }
                catch (OperationCanceledException) { return; }
            }

            if (DateTimeOffset.UtcNow >= nextPeriod) break;
            if (nextTrigger != nextPeriod)
            {
                LogCall("Maintenance task requests channels cleanup");
                ChangeState(MinerState.ChannelsCleanup);
            }
        }

        if (!ct.IsCancellationRequested)
        {
            LogCall("Maintenance task requests a reload");
            ChangeState(MinerState.InventoryFetch);
        }
    }

    public bool CanWatch(Channel channel)
    {
        if (!channel.Online) return false;
        foreach (var campaign in Inventory)
        {
            if (campaign.CanEarn(channel)
                && ((channel.Game is not null && channel.DropsEnabled && WantedGames.Contains(channel.Game))
                    || campaign.Game.IsSpecial()))
            {
                return true;
            }
        }
        return false;
    }

    public bool ShouldSwitch(Channel channel)
    {
        if (!CanWatch(channel)) return false;
        var watching = WatchingChannel.GetOrDefault();
        if (watching is null || !CanWatch(watching)) return true;

        int chOrder = GetPriority(channel);
        int watchOrder = GetPriority(watching);
        return chOrder < watchOrder || (chOrder == watchOrder && channel.AclBased && !watching.AclBased);
    }

    public void Watch(Channel channel, bool updateStatus = true)
    {
        UiSink.UpdateTrayIcon(TrayIconState.Active);
        UiSink.SetWatchingChannel(channel);
        WatchingChannel.Set(channel);
        if (updateStatus)
        {
            var statusText = L10n.T("status", "watching", ("channel", channel.Name));
            UiSink.Print(statusText);
            UiSink.UpdateStatus(statusText);
        }
    }

    public void StopWatching()
    {
        UiSink.ClearDrop();
        WatchingChannel.Clear();
        UiSink.SetWatchingChannel(null);
    }

    public void RestartWatching()
    {
        UiSink.StopProgressTimer();
        try { _watchingRestartCts?.Cancel(); } catch { }
    }

    private Task ProcessStreamStateAsync(long channelId, JsonElement message)
    {
        if (!Channels.TryGetValue(channelId, out var channel))
            return Task.CompletedTask;

        var msgType = message.TryGetProperty("type", out var t) ? t.GetString() : null;
        switch (msgType)
        {
            case "viewcount":
                if (!channel.Online)
                    channel.CheckOnline();
                else if (message.TryGetProperty("viewers", out var v) && v.ValueKind == JsonValueKind.Number)
                {
                    channel.Viewers = v.GetInt32();
                    channel.Display();
                }
                break;
            case "stream-down":
                channel.SetOffline();
                break;
            case "stream-up":
                channel.CheckOnline();
                break;
            case "commercial":
                break;
        }
        return Task.CompletedTask;
    }

    private Task ProcessStreamUpdateAsync(long channelId, JsonElement message)
    {
        if (!Channels.TryGetValue(channelId, out var channel))
            return Task.CompletedTask;

        channel.CheckOnline();
        return Task.CompletedTask;
    }

    public void OnChannelUpdate(Channel channel, StreamInfo? before, StreamInfo? after)
    {
        if (before is null)
        {
            if (after is not null)
            {
                if (ShouldSwitch(channel))
                {
                    UiSink.Print(L10n.T("status", "goes_online", ("channel", channel.Name)));
                    Watch(channel);
                }
                else
                {
                    LogInfo($"{channel.Name} goes ONLINE");
                }
            }
        }
        else
        {
            var watching = WatchingChannel.GetOrDefault();
            if (watching is not null && watching.Equals(channel))
            {
                if (!CanWatch(channel))
                {
                    if (after is null)
                        UiSink.Print(L10n.T("status", "goes_offline", ("channel", channel.Name)));
                    ChangeState(MinerState.ChannelSwitch);
                }
            }
            else if (after is not null && ShouldSwitch(channel))
            {
                Watch(channel);
            }
        }
        channel.Display();
    }

    private async Task ProcessDropsAsync(long userId, JsonElement message)
    {
        var msgType = message.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (msgType is not ("drop-progress" or "drop-claim"))
            return;

        var data = message.GetProperty("data");
        var dropId = data.GetProperty("drop_id").GetString() ?? string.Empty;
        DropsById.TryGetValue(dropId, out var drop);
        var watching = WatchingChannel.GetOrDefault();

        if (msgType == "drop-claim")
        {
            if (drop is null) return;
            var instanceId = data.GetProperty("drop_instance_id").GetString() ?? string.Empty;
            drop.UpdateClaim(instanceId);
            var campaign = drop.Campaign;
            await drop.ClaimAsync();
            drop.Display();

            await Task.Delay(TimeSpan.FromSeconds(4));
            if (watching is not null)
            {
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    try
                    {
                        var op = TwitchConstants.GqlQueries["CurrentDrop"].WithVariables(new JsonObject
                        {
                            ["channelID"] = watching.Id.ToString()
                        });
                        var ctx = await GqlRequestAsync(op);
                        if (!ctx.TryGetProperty("data", out var d)
                            || !d.TryGetProperty("currentUser", out var cu)
                            || cu.ValueKind != JsonValueKind.Object
                            || !cu.TryGetProperty("dropCurrentSession", out var session)
                            || session.ValueKind != JsonValueKind.Object
                            || session.GetProperty("dropID").GetString() != drop.Id)
                        {
                            break;
                        }
                    }
                    catch { break; }
                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
            }

            if (campaign.CanEarn(watching))
                RestartWatching();
            else
                ChangeState(MinerState.InventoryFetch);
            return;
        }

        if (drop is not null && drop.CanEarn(watching))
        {
            int currentMin = data.GetProperty("current_progress_min").GetInt32();
            LogCall($"Drop update from websocket: {drop.Name} ({drop.Campaign.Game}, {currentMin}/{drop.RequiredMinutes})");
            drop.UpdateMinutes(currentMin);
        }
    }

    private async Task ProcessNotificationsAsync(long userId, JsonElement message)
    {
        if (message.TryGetProperty("type", out var t) && t.GetString() == "create-notification")
        {
            var notif = message.GetProperty("data").GetProperty("notification");
            var notifType = notif.GetProperty("type").GetString();
            if (notifType is "user_drop_reward_reminder_notification" or "quests_viewer_reward_campaign_earned_emote")
            {
                ChangeState(MinerState.InventoryFetch);
                var op = TwitchConstants.GqlQueries["NotificationsDelete"].WithVariables(new JsonObject
                {
                    ["input"] = new JsonObject { ["id"] = notif.GetProperty("id").GetString() }
                });
                try { await GqlRequestAsync(op); } catch { }
            }
        }
    }

    public async Task<HttpResponseMessage> SendRequestAsync(
        HttpMethod method,
        string url,
        Dictionary<string, string>? headers = null,
        HttpContent? content = null,
        DateTimeOffset? invalidateAfter = null,
        CancellationToken ct = default)
    {
        var http = GetHttpClient();
        var backoff = new ExponentialBackoff(maximum: 180.0);

        while (true)
        {
            if (UiSink.CloseRequested || ct.IsCancellationRequested)
                throw new ExitRequestException();
            if (invalidateAfter.HasValue && DateTimeOffset.UtcNow >= invalidateAfter.Value - http.Timeout)
                throw new RequestInvalidException();

            var delay = backoff.NextDelaySeconds();
            try
            {
                using var req = new HttpRequestMessage(method, url);
                if (headers is not null)
                {
                    foreach (var kvp in headers)
                        req.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
                }

                if (content is not null)
                {
                    var bytes = await content.ReadAsByteArrayAsync(ct);
                    var clone = new ByteArrayContent(bytes);
                    if (content.Headers.ContentType is not null)
                        clone.Headers.ContentType = content.Headers.ContentType;
                    req.Content = clone;
                }

                var response = await http.SendAsync(req, ct);
                if ((int)response.StatusCode < 500)
                    return response;

                response.Dispose();
                UiSink.Print(L10n.T("error", "site_down", ("seconds", Math.Round(delay))));
            }
            catch (HttpRequestException)
            {
                if (backoff.Steps > 1)
                    UiSink.Print(L10n.T("error", "no_connection", ("seconds", Math.Round(delay)), ("url", url)));
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                if (backoff.Steps > 1)
                    UiSink.Print(L10n.T("error", "no_connection", ("seconds", Math.Round(delay)), ("url", url)));
            }

            await Task.Delay(TimeSpan.FromSeconds(delay), ct);
        }
    }

    public async Task<JsonElement> GqlRequestAsync(GqlOperation op, CancellationToken ct = default)
    {
        var result = await GqlRequestRawAsync(op.ToJsonObject(), ct);
        return result;
    }

    public async Task<List<JsonElement>> GqlRequestBatchAsync(IEnumerable<GqlOperation> ops, CancellationToken ct = default)
    {
        var arr = new JsonArray(ops.Select(o => (JsonNode)o.ToJsonObject()).ToArray());
        var result = await GqlRequestRawAsync(arr, ct);
        return result.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private async Task<JsonElement> GqlRequestRawAsync(JsonNode payloadNode, CancellationToken ct)
    {
        var payloadJson = payloadNode.ToJsonString();
        if (Settings.Args.DebugGql)
            LogGql($"GQL Request: {payloadJson}");

        var backoff = new ExponentialBackoff(maximum: 60.0);
        bool singleRetry = true;

        while (true)
        {
            var delay = backoff.NextDelaySeconds();
            JsonNode? responseNode;

            using (await _gqlLimiter.AcquireAsync(ct))
            {
                var auth = await GetAuthAsync(ct);
                using var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
                using var resp = await SendRequestAsync(
                    HttpMethod.Post,
                    TwitchConstants.GqlUrl,
                    headers: auth.BuildHeaders(ClientType.UserAgent, gql: true),
                    content: content,
                    ct: ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (Settings.Args.DebugGql)
                    LogGql($"GQL Response: {text}");
                responseNode = JsonNode.Parse(text);
            }

            if (responseNode is null)
                throw new GqlException("Empty GQL response");

            var list = responseNode is JsonArray arr
                ? arr.OfType<JsonObject>().ToList()
                : new List<JsonObject> { (JsonObject)responseNode };

            bool forceRetry = false;
            foreach (var item in list)
            {
                if (item.TryGetPropertyValue("errors", out var errorsNode) && errorsNode is JsonArray errorsArr)
                {
                    bool handled = false;
                    foreach (var errObj in errorsArr.OfType<JsonObject>())
                    {
                        var msg = errObj["message"]?.GetValue<string>();
                        if (singleRetry && msg is "service error" or "PersistedQueryNotFound")
                        {
                            singleRetry = false;
                            if (delay < 5) delay = 5;
                            forceRetry = true;
                            handled = true;
                            break;
                        }
                        if (msg == "server error")
                        {
                            NullifyErrorPath(item, errObj);
                            handled = true;
                            break;
                        }
                        if (msg is "service timeout" or "request cancelled" or "service unavailable" or "context deadline exceeded")
                        {
                            forceRetry = true;
                            handled = true;
                            break;
                        }
                    }

                    if (!handled)
                        throw new GqlException(errorsArr.ToJsonString());
                }
                else if (item.TryGetPropertyValue("error", out var errVal))
                {
                    throw new GqlException($"{errVal}: {item["message"]}");
                }
                else if (singleRetry && item["data"] is JsonObject dataObj && dataObj.Count == 0)
                {
                    singleRetry = false;
                    if (delay < 1) delay = 1;
                    forceRetry = true;
                    LogGql("GQL 返回空数据，重试中");
                }

                if (forceRetry) break;
            }

            if (!forceRetry)
            {
                using var doc = JsonDocument.Parse(responseNode.ToJsonString());
                return doc.RootElement.Clone();
            }

            await Task.Delay(TimeSpan.FromSeconds(delay), ct);
        }
    }

    private static void NullifyErrorPath(JsonObject responseObj, JsonObject errorObj)
    {
        if (responseObj["data"] is not JsonObject dataObj) return;
        if (errorObj["path"] is not JsonArray pathArr || pathArr.Count == 0) return;

        JsonNode? current = dataObj;
        for (int i = 0; i < pathArr.Count - 1; i++)
        {
            var key = pathArr[i]?.GetValue<string>();
            if (key is not null && current is JsonObject obj)
                current = obj[key];
            else
                return;
        }
        var lastKey = pathArr[^1]?.GetValue<string>();
        if (lastKey is not null && current is JsonObject target)
            target[lastKey] = null;
    }

    public async Task<bool> FetchInventoryAsync(CancellationToken ct = default)
    {
        UiSink.UpdateStatus(L10n.T("gui", "status", "fetching_inventory"));

        var invResp = await GqlRequestAsync(TwitchConstants.GqlQueries["Inventory"], ct);
        if (!invResp.TryGetProperty("data", out var invDataEl) || invDataEl.ValueKind != JsonValueKind.Object
            || !invDataEl.TryGetProperty("currentUser", out var invUserEl) || invUserEl.ValueKind != JsonValueKind.Object
            || !invUserEl.TryGetProperty("inventory", out var invEl) || invEl.ValueKind != JsonValueKind.Object)
        {
            UiSink.Print($"Inventory 响应结构异常: {invResp.GetRawText()}");
            UiSink.Print("账户会话可能失效，请在帮助页点击'注销/重新登录'");
            return false;
        }

        var claimedBenefits = new Dictionary<string, DateTimeOffset>();
        if (invEl.TryGetProperty("gameEventDrops", out var ged) && ged.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in ged.EnumerateArray())
            {
                if (b.ValueKind == JsonValueKind.Object
                    && b.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                    && b.TryGetProperty("lastAwardedAt", out var awEl) && awEl.ValueKind == JsonValueKind.String)
                {
                    var id = idEl.GetString();
                    var awarded = awEl.GetString();
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(awarded))
                        claimedBenefits[id] = MinerUtilities.ParseTimestamp(awarded);
                }
            }
        }

        var inventoryData = new Dictionary<string, JsonObject>();
        if (invEl.TryGetProperty("dropCampaignsInProgress", out var inProg) && inProg.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in inProg.EnumerateArray())
            {
                if (c.ValueKind == JsonValueKind.Object
                    && c.TryGetProperty("id", out var cidEl) && cidEl.ValueKind == JsonValueKind.String)
                {
                    var obj = (JsonObject)JsonNode.Parse(c.GetRawText())!;
                    inventoryData[cidEl.GetString()!] = obj;
                }
            }
        }

        var campResp = await GqlRequestAsync(TwitchConstants.GqlQueries["Campaigns"], ct);
        var availableCampaigns = new Dictionary<string, JsonObject>();
        if (campResp.TryGetProperty("data", out var campDataEl) && campDataEl.ValueKind == JsonValueKind.Object
            && campDataEl.TryGetProperty("currentUser", out var campUserEl) && campUserEl.ValueKind == JsonValueKind.Object
            && campUserEl.TryGetProperty("dropCampaigns", out var availEl) && availEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in availEl.EnumerateArray())
            {
                if (c.ValueKind == JsonValueKind.Object
                    && c.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String
                    && c.TryGetProperty("id", out var cidEl) && cidEl.ValueKind == JsonValueKind.String)
                {
                    var status = stEl.GetString();
                    if (status is "ACTIVE" or "UPCOMING")
                    {
                        var obj = (JsonObject)JsonNode.Parse(c.GetRawText())!;
                        availableCampaigns[cidEl.GetString()!] = obj;
                    }
                }
            }
        }
        else
        {
            UiSink.Print($"Campaigns 响应结构异常: {campResp.GetRawText()}");
        }

        UiSink.UpdateStatus(L10n.T("gui", "status", "fetching_campaigns"));
        var auth = await GetAuthAsync(ct);

        var chunks = MinerUtilities.ChunkList(availableCampaigns, 20).ToList();
        var tasks = chunks.Select(async batch =>
        {
            var ops = batch.Select(kvp => TwitchConstants.GqlQueries["CampaignDetails"].WithVariables(new JsonObject
            {
                ["channelLogin"] = auth.UserId.ToString(),
                ["dropID"] = kvp.Key
            }));
            var responses = await GqlRequestBatchAsync(ops, ct);
            var mergedBatch = new Dictionary<string, JsonObject>();
            foreach (var r in responses)
            {
                if (r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
                    && d.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object
                    && u.TryGetProperty("dropCampaign", out var dc) && dc.ValueKind == JsonValueKind.Object
                    && dc.TryGetProperty("id", out var cidEl) && cidEl.ValueKind == JsonValueKind.String)
                {
                    var cid = cidEl.GetString()!;
                    var detailNode = (JsonObject)JsonNode.Parse(dc.GetRawText())!;
                    var match = batch.FirstOrDefault(b => b.Key == cid);
                    mergedBatch[cid] = match.Value is not null ? MergeJsonNodes(match.Value, detailNode) : detailNode;
                }
            }
            return mergedBatch;
        }).ToList();

        foreach (var batchResult in await Task.WhenAll(tasks))
        {
            foreach (var kvp in batchResult)
            {
                inventoryData[kvp.Key] = inventoryData.TryGetValue(kvp.Key, out var existing)
                    ? MergeJsonNodes(existing, kvp.Value)
                    : kvp.Value;
            }
        }

        var campaigns = new List<DropsCampaign>();
        foreach (var kvp in inventoryData)
        {
            if (kvp.Value["game"] is null) continue;
            using var doc = JsonDocument.Parse(kvp.Value.ToJsonString());
            campaigns.Add(new DropsCampaign(this, doc.RootElement.Clone(), claimedBenefits));
        }

        campaigns = campaigns
            .OrderByDescending(c => c.Eligible)
            .ThenBy(c => c.Upcoming ? c.StartsAt : c.EndsAt)
            .ThenByDescending(c => c.Active)
            .ToList();

        DropsById.Clear();
        CampaignsById.Clear();
        Inventory.Clear();
        _mntTriggers.Clear();
        UiSink.ClearInventory();

        var switchTriggers = new HashSet<DateTimeOffset>();
        var nextHour = DateTimeOffset.UtcNow.AddHours(1);

        for (int i = 0; i < campaigns.Count; i++)
        {
            var campaign = campaigns[i];
            foreach (var drop in campaign.Drops)
                DropsById[drop.Id] = drop;
            if (campaign.CanEarnWithin(nextHour))
                switchTriggers.UnionWith(campaign.TimeTriggers);
            Inventory.Add(campaign);
            CampaignsById[campaign.Id] = campaign;
            UiSink.AddCampaign(campaign);
            UiSink.UpdateStatus(L10n.T("gui", "status", "adding_campaigns", ("counter", $"({i + 1}/{campaigns.Count})")));
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var trigger in switchTriggers.Where(t => t > now).OrderBy(t => t))
            _mntTriggers.Enqueue(trigger);

        _mntTaskCts?.Cancel();
        _mntTaskCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(() => MaintenanceLoopAsync(_mntTaskCts.Token));
        return true;
    }

    private static JsonObject MergeJsonNodes(JsonObject primary, JsonObject secondary)
    {
        var merged = new JsonObject();
        var keys = new HashSet<string>(primary.Select(k => k.Key).Concat(secondary.Select(k => k.Key)));
        foreach (var key in keys)
        {
            bool inP = primary.ContainsKey(key);
            bool inS = secondary.ContainsKey(key);
            if (inP && inS)
            {
                if (primary[key] is JsonObject po && secondary[key] is JsonObject so)
                    merged[key] = MergeJsonNodes(po, so);
                else
                    merged[key] = primary[key]?.DeepClone();
            }
            else if (inP)
            {
                merged[key] = primary[key]?.DeepClone();
            }
            else
            {
                merged[key] = secondary[key]?.DeepClone();
            }
        }
        return merged;
    }

    public DropsCampaign? GetActiveCampaign(Channel? channel = null)
    {
        if (WantedGames.Count == 0) return null;
        var watching = WatchingChannel.GetOrDefault(channel);
        if (watching is null) return null;

        return Inventory
            .Where(c => c.CanEarn(watching))
            .OrderBy(c => c.RemainingMinutes)
            .FirstOrDefault();
    }

    public async Task<List<Channel>> GetLiveStreamsAsync(Game game, int limit = 20, bool dropsEnabled = true, CancellationToken ct = default)
    {
        var filters = new JsonArray();
        if (dropsEnabled)
            filters.Add("DROPS_ENABLED");

        var op = TwitchConstants.GqlQueries["GameDirectory"].WithVariables(new JsonObject
        {
            ["limit"] = limit,
            ["slug"] = game.Slug,
            ["options"] = new JsonObject
            {
                ["includeRestricted"] = new JsonArray("SUB_ONLY_LIVE"),
                ["systemFilters"] = filters
            }
        });

        var resp = await GqlRequestAsync(op, ct);
        var list = new List<Channel>();
        if (resp.TryGetProperty("data", out var data)
            && data.TryGetProperty("game", out var gameEl)
            && gameEl.ValueKind == JsonValueKind.Object
            && gameEl.TryGetProperty("streams", out var streams)
            && streams.ValueKind == JsonValueKind.Object
            && streams.TryGetProperty("edges", out var edges)
            && edges.ValueKind == JsonValueKind.Array)
        {
            foreach (var edge in edges.EnumerateArray())
            {
                var node = edge.GetProperty("node");
                if (node.TryGetProperty("broadcaster", out var b) && b.ValueKind == JsonValueKind.Object)
                {
                    list.Add(Channel.FromDirectory(this, node, dropsEnabled));
                }
            }
        }
        return list;
    }

    public async Task BulkCheckOnlineAsync(IEnumerable<Channel> channels, CancellationToken ct = default)
    {
        var chList = channels.ToList();
        if (chList.Count == 0) return;

        var streamsMap = new Dictionary<long, JsonElement>();
        var ops = chList.Select(c => c.StreamGql).ToList();
        foreach (var batch in MinerUtilities.ChunkList(ops, 20))
        {
            var responses = await GqlRequestBatchAsync(batch, ct);
            foreach (var r in responses)
            {
                if (r.TryGetProperty("data", out var d)
                    && d.TryGetProperty("user", out var u)
                    && u.ValueKind == JsonValueKind.Object)
                {
                    long id = long.Parse(u.GetProperty("id").GetString()!);
                    streamsMap[id] = u.Clone();
                }
            }
        }

        var availDropsMap = new Dictionary<long, JsonElement>();
        if (Settings.Data.AvailableDropsCheck)
        {
            var onlineIds = streamsMap
                .Where(kvp => kvp.Value.TryGetProperty("stream", out var st) && st.ValueKind == JsonValueKind.Object)
                .Select(kvp => kvp.Key)
                .ToList();

            var availOps = onlineIds.Select(id => TwitchConstants.GqlQueries["AvailableDrops"].WithVariables(new JsonObject
            {
                ["channelID"] = id.ToString()
            }));

            foreach (var batch in MinerUtilities.ChunkList(availOps, 20))
            {
                var responses = await GqlRequestBatchAsync(batch, ct);
                foreach (var r in responses)
                {
                    if (r.TryGetProperty("data", out var d)
                        && d.TryGetProperty("channel", out var chEl)
                        && chEl.ValueKind == JsonValueKind.Object)
                    {
                        long id = long.Parse(chEl.GetProperty("id").GetString()!);
                        if (chEl.TryGetProperty("viewerDropCampaigns", out var vdc))
                            availDropsMap[id] = vdc.Clone();
                    }
                }
            }
        }

        foreach (var ch in chList)
        {
            if (streamsMap.TryGetValue(ch.Id, out var chData)
                && chData.TryGetProperty("stream", out var st)
                && st.ValueKind == JsonValueKind.Object)
            {
                JsonElement? avail = availDropsMap.TryGetValue(ch.Id, out var av) ? av : null;
                ch.ExternalUpdate(chData, avail);
            }
        }
    }

    public async Task ShutdownAsync()
    {
        StopWatching();
        _watchingTaskCts?.Cancel();
        _mntTaskCts?.Cancel();
        await Websocket.StopAsync(clearTopics: true);
        _httpClient?.Dispose();
        _httpClient = null;
        DropsById.Clear();
        CampaignsById.Clear();
        Channels.Clear();
        _channelOrder.Clear();
        Inventory.Clear();
        WantedGames.Clear();
        _mntTriggers.Clear();
        _authState.Clear();
    }

    public void LogInfo(string msg) => WriteLog("INFO", msg);
    public void LogCall(string msg) { if (Settings.Args.Verbosity >= 3) WriteLog("CALL", msg); }
    public void LogWarning(string msg) => WriteLog("WARNING", msg);
    public void LogError(string msg) => WriteLog("ERROR", msg);
    public void LogWs(string msg) { if (Settings.Args.DebugWs || Settings.Args.Verbosity >= 2) WriteLog("WS", msg); }
    public void LogGql(string msg) { if (Settings.Args.DebugGql) WriteLog("GQL", msg); }

    private void WriteLog(string level, string msg)
    {
        if (!Settings.Args.Log) return;
        lock (_logLock)
        {
            try
            {
                File.AppendAllText(Settings.LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}\t{level,7}\t{msg}{Environment.NewLine}");
            }
            catch { }
        }
    }

    public void Dispose()
    {
        _watchingTaskCts?.Dispose();
        _watchingRestartCts?.Dispose();
        _mntTaskCts?.Dispose();
        _httpClient?.Dispose();
        _gqlLimiter.Dispose();
    }
}

