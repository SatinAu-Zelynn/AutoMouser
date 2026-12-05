using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoMouser.Core.Constants;
using AutoMouser.Core.Exceptions;
using AutoMouser.Core.Services;

namespace AutoMouser.Core.Models;

public sealed class StreamInfo : IEquatable<StreamInfo>
{
    public Channel Channel { get; }
    public long BroadcastId { get; }
    public int Viewers { get; set; }
    public bool DropsEnabled { get; set; }
    public Game? Game { get; }
    public string Title { get; }
    private string? _streamUrl;

    public StreamInfo(Channel channel, long broadcastId, Game? game, int viewers, string title, bool? dropsEnabled = null)
    {
        Channel = channel;
        BroadcastId = broadcastId;
        Game = game;
        Viewers = viewers;
        Title = title;
        DropsEnabled = dropsEnabled ?? !channel.Twitch.Settings.Data.AvailableDropsCheck;
    }

    public static StreamInfo FromGetStream(Channel channel, JsonElement channelData)
    {
        var stream = channelData.GetProperty("stream");
        var settings = channelData.GetProperty("broadcastSettings");
        long id = stream.GetProperty("id").ValueKind == JsonValueKind.Number
            ? stream.GetProperty("id").GetInt64()
            : long.Parse(stream.GetProperty("id").GetString()!);
        Game? game = settings.TryGetProperty("game", out var gEl) && gEl.ValueKind == JsonValueKind.Object
            ? Game.FromJson(gEl)
            : null;
        int viewers = stream.TryGetProperty("viewersCount", out var vc) && vc.ValueKind == JsonValueKind.Number
            ? vc.GetInt32()
            : 0;
        string title = settings.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString() ?? string.Empty
            : string.Empty;

        return new StreamInfo(channel, id, game, viewers, title);
    }

    public static StreamInfo FromDirectory(Channel channel, JsonElement nodeData, bool dropsEnabled = false)
    {
        long id = nodeData.GetProperty("id").ValueKind == JsonValueKind.Number
            ? nodeData.GetProperty("id").GetInt64()
            : long.Parse(nodeData.GetProperty("id").GetString()!);
        Game? game = nodeData.TryGetProperty("game", out var gEl) && gEl.ValueKind == JsonValueKind.Object
            ? Game.FromJson(gEl)
            : null;
        int viewers = nodeData.TryGetProperty("viewersCount", out var vc) && vc.ValueKind == JsonValueKind.Number
            ? vc.GetInt32()
            : 0;
        string title = nodeData.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString() ?? string.Empty
            : string.Empty;

        return new StreamInfo(channel, id, game, viewers, title, dropsEnabled);
    }

    public async Task<string?> GetStreamUrlAsync(CancellationToken ct = default)
    {
        if (_streamUrl is not null)
            return _streamUrl;

        var op = TwitchConstants.GqlQueries["PlaybackAccessToken"].WithVariables(new JsonObject
        {
            ["login"] = Channel.Login
        });
        var tokenResponse = await Channel.Twitch.GqlRequestAsync(op, ct);
        if (!tokenResponse.TryGetProperty("data", out var data)
            || !data.TryGetProperty("streamPlaybackAccessToken", out var tokenData)
            || tokenData.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var tokenValue = Uri.EscapeDataString(tokenData.GetProperty("value").GetString() ?? string.Empty);
        var tokenSig = Uri.EscapeDataString(tokenData.GetProperty("signature").GetString() ?? string.Empty);

        var hlsUrl = $"https://usher.ttvnw.net/api/channel/hls/{Channel.Login}.m3u8?sig={tokenSig}&token={tokenValue}";
        using var response = await Channel.Twitch.SendRequestAsync(HttpMethod.Get, hlsUrl, ct: ct);
        var availableQualities = await response.Content.ReadAsStringAsync(ct);

        if (TryParseErrorJson(availableQualities, out var errMsg))
        {
            Channel.Twitch.LogError($"Stream URL get error: \"{errMsg}\"");
            Channel.SetOffline();
            return null;
        }

        var lines = availableQualities.Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var lastLine = lines.LastOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(lastLine) || !Uri.TryCreate(lastLine, UriKind.Absolute, out _))
        {
            return null;
        }

        _streamUrl = lastLine;
        return _streamUrl;
    }

    internal static bool TryParseErrorJson(string raw, out string? errorMessage)
    {
        errorMessage = null;
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                root = root[0];
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var errEl))
            {
                errorMessage = errEl.GetString() ?? errEl.ToString();
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return false;
    }

    public bool Equals(StreamInfo? other) => other is not null && BroadcastId == other.BroadcastId;
    public override bool Equals(object? obj) => obj is StreamInfo other && Equals(other);
    public override int GetHashCode() => BroadcastId.GetHashCode();
}

public sealed partial class Channel : IEquatable<Channel>
{
    public TwitchClient Twitch { get; }
    public long Id { get; }
    public string Login { get; }
    private string? _displayName;
    private StreamInfo? _stream;
    private CancellationTokenSource? _pendingStreamUpCts;

    public bool AclBased { get; }

    public Channel(TwitchClient twitch, long id, string login, string? displayName = null, bool aclBased = false)
    {
        Twitch = twitch;
        Id = id;
        Login = login;
        _displayName = displayName;
        AclBased = aclBased;
    }

    public static Channel FromAcl(TwitchClient twitch, JsonElement data)
    {
        long id = data.GetProperty("id").ValueKind == JsonValueKind.Number
            ? data.GetProperty("id").GetInt64()
            : long.Parse(data.GetProperty("id").GetString()!);
        string login = data.GetProperty("name").GetString()!;
        string? displayName = data.TryGetProperty("displayName", out var dn) && dn.ValueKind == JsonValueKind.String
            ? dn.GetString()
            : null;
        return new Channel(twitch, id, login, displayName, aclBased: true);
    }

    public static Channel FromDirectory(TwitchClient twitch, JsonElement nodeData, bool dropsEnabled = false)
    {
        var broadcaster = nodeData.GetProperty("broadcaster");
        long id = broadcaster.GetProperty("id").ValueKind == JsonValueKind.Number
            ? broadcaster.GetProperty("id").GetInt64()
            : long.Parse(broadcaster.GetProperty("id").GetString()!);
        string login = broadcaster.GetProperty("login").GetString()!;
        string? displayName = broadcaster.TryGetProperty("displayName", out var dn) && dn.ValueKind == JsonValueKind.String
            ? dn.GetString()
            : null;

        var ch = new Channel(twitch, id, login, displayName);
        ch._stream = StreamInfo.FromDirectory(ch, nodeData, dropsEnabled);
        return ch;
    }

    public string Name => !string.IsNullOrEmpty(_displayName) ? _displayName : Login;
    public string Url => $"{Twitch.ClientType.ClientUrl.ToString().TrimEnd('/')}/{Login}";
    public GqlOperation StreamGql => TwitchConstants.GqlQueries["GetStreamInfo"].WithVariables(new JsonObject { ["channel"] = Login });

    public bool Online => _stream is not null;
    public bool Offline => _stream is null && _pendingStreamUpCts is null;
    public bool PendingOnline => _stream is null && _pendingStreamUpCts is not null;
    public Game? Game => _stream?.Game;
    public int? Viewers
    {
        get => _stream?.Viewers;
        set
        {
            if (_stream is not null && value.HasValue)
                _stream.Viewers = value.Value;
        }
    }
    public bool DropsEnabled => _stream?.DropsEnabled ?? false;

    public void Display(bool add = false) => Twitch.UiSink.DisplayChannel(this, add);

    public void Remove()
    {
        CancelPendingOnline();
        Twitch.UiSink.RemoveChannel(this);
    }

    private void CancelPendingOnline()
    {
        var cts = Interlocked.Exchange(ref _pendingStreamUpCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private bool CheckDropsEnabled(JsonElement availableDrops)
    {
        if (availableDrops.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var campaignData in availableDrops.EnumerateArray())
        {
            var cid = campaignData.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (cid is not null && Twitch.CampaignsById.TryGetValue(cid, out var campaign)
                && campaign.CanEarn(this, ignoreChannelStatus: true))
            {
                return true;
            }
        }
        return false;
    }

    public void ExternalUpdate(JsonElement channelData, JsonElement? availableDrops)
    {
        if (!channelData.TryGetProperty("stream", out var streamEl) || streamEl.ValueKind != JsonValueKind.Object)
        {
            _stream = null;
            return;
        }
        var stream = StreamInfo.FromGetStream(this, channelData);
        if (!stream.DropsEnabled && availableDrops.HasValue)
        {
            stream.DropsEnabled = CheckDropsEnabled(availableDrops.Value);
        }
        _stream = stream;
    }

    public async Task<StreamInfo?> GetStreamAsync(CancellationToken ct = default)
    {
        JsonElement response;
        try
        {
            response = await Twitch.GqlRequestAsync(StreamGql, ct);
        }
        catch (MinerException ex)
        {
            throw new MinerException($"Channel: {Login}", ex);
        }

        if (!response.TryGetProperty("data", out var data)
            || !data.TryGetProperty("user", out var channelData)
            || channelData.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (_displayName is null && channelData.TryGetProperty("displayName", out var dn) && dn.ValueKind == JsonValueKind.String)
        {
            _displayName = dn.GetString();
        }

        if (!channelData.TryGetProperty("stream", out var streamEl) || streamEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var stream = StreamInfo.FromGetStream(this, channelData);
        if (!stream.DropsEnabled)
        {
            try
            {
                var op = TwitchConstants.GqlQueries["AvailableDrops"].WithVariables(new JsonObject
                {
                    ["channelID"] = Id.ToString()
                });
                var availResp = await Twitch.GqlRequestAsync(op, ct);
                if (availResp.TryGetProperty("data", out var ad)
                    && ad.TryGetProperty("channel", out var chEl)
                    && chEl.ValueKind == JsonValueKind.Object
                    && chEl.TryGetProperty("viewerDropCampaigns", out var vdc))
                {
                    stream.DropsEnabled = CheckDropsEnabled(vdc);
                }
            }
            catch (MinerException)
            {
                Twitch.LogCall($"AvailableDrops GQL call failed for channel: {Login}");
            }
        }
        return stream;
    }

    public async Task<bool> UpdateStreamAsync(CancellationToken ct = default)
    {
        var oldStream = _stream;
        _stream = await GetStreamAsync(ct);
        Twitch.OnChannelUpdate(this, oldStream, _stream);
        return _stream is not null;
    }

    public void CheckOnline()
    {
        if (_pendingStreamUpCts is not null)
            return;

        var cts = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _pendingStreamUpCts, cts, null) != null)
        {
            cts.Dispose();
            return;
        }

        Display();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TwitchConstants.OnlineDelay, cts.Token);
                CancelPendingOnline();
                await UpdateStreamAsync(CancellationToken.None);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Twitch.LogError($"Error checking online status for {Name}: {ex.Message}");
            }
        });
    }

    public void SetOffline()
    {
        bool needsDisplay = false;
        if (_pendingStreamUpCts is not null)
        {
            CancelPendingOnline();
            needsDisplay = true;
        }

        if (Online)
        {
            var oldStream = _stream;
            _stream = null;
            Twitch.OnChannelUpdate(this, oldStream, null);
            needsDisplay = false;
        }

        if (needsDisplay)
            Display();
    }

    public async Task<bool> SendWatchAsync(CancellationToken ct = default)
    {
        if (_stream is null)
            return false;

        var streamUrl = await _stream.GetStreamUrlAsync(ct);
        if (streamUrl is null)
            return false;

        string availableChunks;
        using (var chunksResponse = await Twitch.SendRequestAsync(
            HttpMethod.Get,
            streamUrl,
            headers: new Dictionary<string, string> { ["Connection"] = "close" },
            ct: ct))
        {
            if ((int)chunksResponse.StatusCode >= 400)
                return false;
            availableChunks = await chunksResponse.Content.ReadAsStringAsync(ct);
        }

        availableChunks = InvalidUrlJsonRegex().Replace(availableChunks, string.Empty);
        if (StreamInfo.TryParseErrorJson(availableChunks, out var errMsg))
        {
            Twitch.LogError($"Send watch error: \"{errMsg}\"");
            return false;
        }

        var chunksList = availableChunks
            .Trim()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var chunkUrl in chunksList)
        {
            using var headResponse = await Twitch.SendRequestAsync(HttpMethod.Head, chunkUrl, ct: ct);
            if ((int)headResponse.StatusCode != 200)
                return false;
        }

        return chunksList.Count > 0;
    }

    public bool Equals(Channel? other) => other is not null && Id == other.Id;
    public override bool Equals(object? obj) => obj is Channel other && Equals(other);
    public override int GetHashCode() => Id.GetHashCode();
    public override string ToString() => $"Channel({Name}, {Id})";

    [GeneratedRegex("\"url\": ?\".+}\",")]
    private static partial Regex InvalidUrlJsonRegex();
}
