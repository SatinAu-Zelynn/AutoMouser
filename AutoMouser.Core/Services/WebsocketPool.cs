using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoMouser.Core.Constants;
using AutoMouser.Core.Exceptions;

namespace AutoMouser.Core.Services;

public sealed class WebsocketShard
{
    private readonly WebsocketPool _pool;
    private readonly TwitchClient _twitch;
    private readonly int _index;
    private readonly SemaphoreSlim _stateLock = new(1, 1);

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _runCts;
    private Task? _handleTask;
    private volatile bool _reconnectRequested;
    private volatile bool _topicsChanged;

    private DateTimeOffset _nextPing = DateTimeOffset.UtcNow;
    private DateTimeOffset _maxPong = DateTimeOffset.UtcNow + TwitchConstants.PingTimeout;

    public ConcurrentDictionary<string, WebsocketTopic> Topics { get; } = new(StringComparer.Ordinal);
    private readonly HashSet<WebsocketTopic> _submitted = new();

    public WebsocketShard(WebsocketPool pool, int index)
    {
        _pool = pool;
        _twitch = pool.Twitch;
        _index = index;
        SetStatus(_twitch.L10n.T("gui", "websocket", "disconnected"), refreshTopics: true);
    }

    private void SetStatus(string? status = null, bool refreshTopics = false)
    {
        _twitch.UiSink.UpdateWebsocketShard(_index, status, refreshTopics ? Topics.Count : null);
    }

    public void RequestReconnect()
    {
        _nextPing = DateTimeOffset.UtcNow;
        _reconnectRequested = true;
    }

    public void StartNoWait()
    {
        if (_handleTask is null || _handleTask.IsCompleted)
        {
            _runCts = new CancellationTokenSource();
            _handleTask = Task.Run(() => HandleLoopAsync(_runCts.Token));
        }
    }

    public async Task StartAsync()
    {
        await _stateLock.WaitAsync();
        try
        {
            StartNoWait();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task StopAsync(bool remove = false)
    {
        await _stateLock.WaitAsync();
        try
        {
            if (_runCts is not null)
            {
                SetStatus(_twitch.L10n.T("gui", "websocket", "disconnecting"));
                try { _runCts.Cancel(); } catch { }
            }

            if (_ws is not null && _ws.State == WebSocketState.Open)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopping", closeCts.Token);
                }
                catch { }
            }

            if (_handleTask is not null)
            {
                try { await _handleTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                _handleTask = null;
            }

            _ws?.Dispose();
            _ws = null;
            _runCts?.Dispose();
            _runCts = null;

            if (remove)
            {
                Topics.Clear();
                _topicsChanged = true;
                _twitch.UiSink.RemoveWebsocketShard(_index);
            }
            else
            {
                SetStatus(_twitch.L10n.T("gui", "websocket", "disconnected"), refreshTopics: true);
            }
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public void AddTopics(HashSet<WebsocketTopic> incoming)
    {
        bool changed = false;
        while (incoming.Count > 0 && Topics.Count < TwitchConstants.WsTopicsLimit)
        {
            var topic = incoming.First();
            incoming.Remove(topic);
            Topics[topic.Id] = topic;
            changed = true;
        }
        if (changed)
            _topicsChanged = true;
    }

    public void RemoveTopics(HashSet<string> topicIds)
    {
        var existing = topicIds.Where(id => Topics.ContainsKey(id)).ToList();
        if (existing.Count == 0) return;

        foreach (var id in existing)
        {
            topicIds.Remove(id);
            Topics.TryRemove(id, out _);
        }
        _topicsChanged = true;
    }

    private async Task HandleLoopAsync(CancellationToken ct)
    {
        SetStatus(_twitch.L10n.T("gui", "websocket", "initializing"));
        try
        {
            await _twitch.WaitUntilLoginAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var backoff = new ExponentialBackoff(maximum: 180.0);

        while (!ct.IsCancellationRequested)
        {
            SetStatus(_twitch.L10n.T("gui", "websocket", "connecting"));
            _twitch.LogWs($"Websocket[{_index}] connecting...");

            using var ws = new ClientWebSocket();
            if (!string.IsNullOrWhiteSpace(_twitch.Settings.Data.Proxy))
            {
                ws.Options.Proxy = new WebProxy(_twitch.Settings.Data.Proxy);
            }

            try
            {
                await ws.ConnectAsync(new Uri(TwitchConstants.PubSubUrl), ct);
                backoff.Reset();
                _ws = ws;
                _reconnectRequested = false;
                _nextPing = DateTimeOffset.UtcNow;
                _maxPong = _nextPing + TwitchConstants.PingTimeout;
                SetStatus(_twitch.L10n.T("gui", "websocket", "connected"), refreshTopics: true);
                _twitch.LogWs($"Websocket[{_index}] connected.");

                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var recvTask = ReceiveLoopAsync(ws, connCts.Token);

                try
                {
                    while (!ct.IsCancellationRequested && !_reconnectRequested && ws.State == WebSocketState.Open && !recvTask.IsCompleted)
                    {
                        await HandlePingAsync(ws, ct);
                        await HandleTopicsAsync(ws, ct);
                        await Task.WhenAny(recvTask, Task.Delay(500, ct));
                    }
                    if (recvTask.IsFaulted && recvTask.Exception is not null)
                    {
                        throw recvTask.Exception.InnerException ?? recvTask.Exception;
                    }
                }
                finally
                {
                    connCts.Cancel();
                    if (ws.State == WebSocketState.Open)
                    {
                        try
                        {
                            using var closeOutCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", closeOutCts.Token);
                        }
                        catch { }
                    }
                    try { await recvTask; } catch { }
                    _ws = null;
                    _submitted.Clear();
                    _topicsChanged = true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _twitch.LogWs($"Websocket[{_index}] stopped.");
                SetStatus(_twitch.L10n.T("gui", "websocket", "disconnected"));
                return;
            }
            catch (Exception ex)
            {
                _twitch.LogWs($"Websocket[{_index}] connection error: {ex.Message}");
            }

            if (ct.IsCancellationRequested)
                return;

            SetStatus(_twitch.L10n.T("gui", "websocket", "reconnecting"));
            var delay = backoff.NextDelaySeconds();
            _twitch.LogWs($"Websocket[{_index}] reconnecting in {Math.Round(delay)}s...");
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task HandlePingAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now >= _nextPing)
        {
            _nextPing = now + TwitchConstants.PingInterval;
            _maxPong = now + TwitchConstants.PingTimeout;
            await SendJsonAsync(ws, new JsonObject { ["type"] = "PING" }, ct);
        }
        else if (now >= _maxPong)
        {
            _twitch.LogWs($"Websocket[{_index}] didn't receive a PONG, reconnecting...");
            RequestReconnect();
        }
    }

    private async Task HandleTopicsAsync(ClientWebSocket ws, CancellationToken ct)
    {
        if (!_topicsChanged) return;
        _topicsChanged = false;
        SetStatus(refreshTopics: true);

        var auth = await _twitch.GetAuthAsync(ct);
        var current = new HashSet<WebsocketTopic>(Topics.Values);

        var removed = _submitted.Except(current).ToList();
        if (removed.Count > 0)
        {
            foreach (var batch in MinerUtilities.ChunkList(removed.Select(t => t.Id), 20))
            {
                await SendJsonAsync(ws, new JsonObject
                {
                    ["type"] = "UNLISTEN",
                    ["data"] = new JsonObject
                    {
                        ["topics"] = new JsonArray(batch.Select(id => JsonValue.Create(id)).ToArray()),
                        ["auth_token"] = auth.AccessToken
                    }
                }, ct);
            }
            _submitted.ExceptWith(removed);
        }

        var added = current.Except(_submitted).ToList();
        if (added.Count > 0)
        {
            foreach (var batch in MinerUtilities.ChunkList(added.Select(t => t.Id), 20))
            {
                await SendJsonAsync(ws, new JsonObject
                {
                    ["type"] = "LISTEN",
                    ["data"] = new JsonObject
                    {
                        ["topics"] = new JsonArray(batch.Select(id => JsonValue.Create(id)).ToArray()),
                        ["auth_token"] = auth.AccessToken
                    }
                }, ct);
            }
            _submitted.UnionWith(added);
        }
        SetStatus(_twitch.L10n.T("gui", "websocket", "connected"), refreshTopics: true);
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new WebsocketClosedException("Server closed websocket", received: true);
                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text)
                continue;

            var raw = Encoding.UTF8.GetString(ms.ToArray());
            if (_twitch.Settings.Args.DebugWs)
                _twitch.LogWs($"Websocket[{_index}] received: {raw}");

            ProcessMessage(raw);
        }
    }

    private void ProcessMessage(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl))
                return;

            var msgType = typeEl.GetString();
            switch (msgType)
            {
                case "MESSAGE":
                    var data = root.GetProperty("data");
                    var topicId = data.GetProperty("topic").GetString();
                    var payloadStr = data.GetProperty("message").GetString();
                    if (topicId is not null && payloadStr is not null && Topics.TryGetValue(topicId, out var topic))
                    {
                        using var innerDoc = JsonDocument.Parse(payloadStr);
                        var cloned = innerDoc.RootElement.Clone();
                        _ = Task.Run(() => topic.ProcessAsync(cloned));
                    }
                    break;
                case "PONG":
                    _maxPong = _nextPing;
                    break;
                case "RESPONSE":
                    break;
                case "RECONNECT":
                    _twitch.LogWs($"Websocket[{_index}] requested reconnect.");
                    RequestReconnect();
                    break;
            }
        }
        catch (Exception ex)
        {
            _twitch.LogWs($"Websocket[{_index}] message parse error: {ex.Message}");
        }
    }

    private async Task SendJsonAsync(ClientWebSocket ws, JsonObject message, CancellationToken ct)
    {
        if (message["type"]?.GetValue<string>() != "PING")
        {
            message["nonce"] = MinerUtilities.CreateNonce(MinerUtilities.CharsAscii, 30);
        }

        var json = message.ToJsonString();
        var bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        if (_twitch.Settings.Args.DebugWs)
            _twitch.LogWs($"Websocket[{_index}] sent: {json}");
    }
}

public sealed class WebsocketPool
{
    public TwitchClient Twitch { get; }
    private readonly List<WebsocketShard> _shards = new();
    private readonly object _lock = new();
    private bool _running;

    public WebsocketPool(TwitchClient twitch)
    {
        Twitch = twitch;
    }

    public async Task StartAsync()
    {
        List<WebsocketShard> snapshot;
        lock (_lock)
        {
            _running = true;
            snapshot = _shards.ToList();
        }
        await Task.WhenAll(snapshot.Select(s => s.StartAsync()));
    }

    public async Task StopAsync(bool clearTopics = false)
    {
        List<WebsocketShard> snapshot;
        lock (_lock)
        {
            _running = false;
            snapshot = _shards.ToList();
            if (clearTopics)
                _shards.Clear();
        }
        await Task.WhenAll(snapshot.Select(s => s.StopAsync(remove: clearTopics)));
    }

    public void AddTopics(IEnumerable<WebsocketTopic> topics)
    {
        lock (_lock)
        {
            var topicsSet = new HashSet<WebsocketTopic>(topics);
            if (topicsSet.Count == 0) return;

            foreach (var shard in _shards)
                topicsSet.ExceptWith(shard.Topics.Values);
            if (topicsSet.Count == 0) return;

            for (int idx = 0; idx < TwitchConstants.MaxWebsockets; idx++)
            {
                WebsocketShard shard;
                if (idx < _shards.Count)
                {
                    shard = _shards[idx];
                }
                else
                {
                    shard = new WebsocketShard(this, idx);
                    if (_running)
                        shard.StartNoWait();
                    _shards.Add(shard);
                }

                shard.AddTopics(topicsSet);
                if (topicsSet.Count == 0)
                    return;
            }

            throw new MinerException("Maximum topics limit has been reached");
        }
    }

    public void RemoveTopics(IEnumerable<string> topicIds)
    {
        List<WebsocketTopic> recycled = new();
        List<WebsocketShard> toStop = new();

        lock (_lock)
        {
            var set = new HashSet<string>(topicIds, StringComparer.Ordinal);
            if (set.Count == 0) return;

            foreach (var shard in _shards)
                shard.RemoveTopics(set);

            while (_shards.Count > 0)
            {
                int total = _shards.Sum(s => s.Topics.Count);
                if (total <= (_shards.Count - 1) * TwitchConstants.WsTopicsLimit)
                {
                    var last = _shards[^1];
                    _shards.RemoveAt(_shards.Count - 1);
                    recycled.AddRange(last.Topics.Values);
                    toStop.Add(last);
                }
                else
                {
                    break;
                }
            }
        }

        foreach (var shard in toStop)
            _ = shard.StopAsync(remove: true);

        if (recycled.Count > 0)
            AddTopics(recycled);
    }
}
