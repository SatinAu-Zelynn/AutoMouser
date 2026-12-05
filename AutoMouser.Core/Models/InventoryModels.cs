using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoMouser.Core.Constants;
using AutoMouser.Core.Exceptions;
using AutoMouser.Core.Services;

namespace AutoMouser.Core.Models;

public enum BenefitType
{
    Unknown,
    Badge,
    Emote,
    DirectEntitlement
}

public sealed class Benefit
{
    public string Id { get; }
    public string Name { get; }
    public BenefitType Type { get; }
    public string ImageUrl { get; }

    public Benefit(JsonElement edgeData)
    {
        var benefit = edgeData.GetProperty("benefit");
        Id = benefit.GetProperty("id").GetString() ?? string.Empty;
        Name = benefit.GetProperty("name").GetString() ?? string.Empty;
        var distType = benefit.TryGetProperty("distributionType", out var dt) ? dt.GetString() : null;
        Type = distType switch
        {
            "BADGE" => BenefitType.Badge,
            "EMOTE" => BenefitType.Emote,
            "DIRECT_ENTITLEMENT" => BenefitType.DirectEntitlement,
            _ => BenefitType.Unknown
        };
        ImageUrl = benefit.TryGetProperty("imageAssetURL", out var img) ? (img.GetString() ?? string.Empty) : string.Empty;
    }

    public bool IsBadgeOrEmote => Type is BenefitType.Badge or BenefitType.Emote;
}

public sealed class TimedDrop
{
    private readonly TwitchClient _twitch;

    public string Id { get; }
    public string Name { get; }
    public DropsCampaign Campaign { get; }
    public List<Benefit> Benefits { get; } = new();
    public DateTimeOffset StartsAt { get; }
    public DateTimeOffset EndsAt { get; }
    public string? ClaimId { get; private set; }
    public bool IsClaimed { get; private set; }
    public List<string> PreconditionDrops { get; } = new();

    public int RealCurrentMinutes { get; private set; }
    public int RequiredMinutes { get; }
    public int ExtraCurrentMinutes { get; private set; }

    public TimedDrop(DropsCampaign campaign, JsonElement data, IReadOnlyDictionary<string, DateTimeOffset> claimedBenefits)
    {
        Campaign = campaign;
        _twitch = campaign.Twitch;
        Id = data.GetProperty("id").GetString() ?? string.Empty;
        Name = data.GetProperty("name").GetString() ?? string.Empty;

        if (data.TryGetProperty("benefitEdges", out var edges) && edges.ValueKind == JsonValueKind.Array)
        {
            foreach (var edge in edges.EnumerateArray())
            {
                Benefits.Add(new Benefit(edge));
            }
        }

        StartsAt = MinerUtilities.ParseTimestamp(data.GetProperty("startAt").GetString()!);
        EndsAt = MinerUtilities.ParseTimestamp(data.GetProperty("endAt").GetString()!);

        if (data.TryGetProperty("self", out var selfEl) && selfEl.ValueKind == JsonValueKind.Object)
        {
            ClaimId = selfEl.TryGetProperty("dropInstanceID", out var cid) && cid.ValueKind == JsonValueKind.String
                ? cid.GetString()
                : null;
            IsClaimed = selfEl.TryGetProperty("isClaimed", out var ic) && ic.ValueKind == JsonValueKind.True;
            RealCurrentMinutes = selfEl.TryGetProperty("currentMinutesWatched", out var cmw) && cmw.ValueKind == JsonValueKind.Number
                ? cmw.GetInt32()
                : 0;
        }
        else
        {
            var matchedDates = Benefits
                .Where(b => claimedBenefits.ContainsKey(b.Id))
                .Select(b => claimedBenefits[b.Id])
                .ToList();
            if (matchedDates.Count > 0 && matchedDates.All(dt => StartsAt <= dt && dt < EndsAt))
            {
                IsClaimed = true;
            }
        }

        if (data.TryGetProperty("preconditionDrops", out var preEl) && preEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var pre in preEl.EnumerateArray())
            {
                var pid = pre.GetProperty("id").GetString();
                if (!string.IsNullOrEmpty(pid))
                    PreconditionDrops.Add(pid);
            }
        }

        RequiredMinutes = data.TryGetProperty("requiredMinutesWatched", out var rmw) && rmw.ValueKind == JsonValueKind.Number
            ? rmw.GetInt32()
            : 0;

        if (IsClaimed)
        {
            RealCurrentMinutes = RequiredMinutes;
        }
    }

    public int CurrentMinutes => RealCurrentMinutes + ExtraCurrentMinutes;
    public int RemainingMinutes => RequiredMinutes - CurrentMinutes;

    public int TotalRequiredMinutes
    {
        get
        {
            int preMax = 0;
            foreach (var pid in PreconditionDrops)
            {
                if (Campaign.TimedDrops.TryGetValue(pid, out var preDrop))
                    preMax = Math.Max(preMax, preDrop.TotalRequiredMinutes);
            }
            return RequiredMinutes + preMax;
        }
    }

    public int TotalRemainingMinutes
    {
        get
        {
            int preMax = 0;
            foreach (var pid in PreconditionDrops)
            {
                if (Campaign.TimedDrops.TryGetValue(pid, out var preDrop))
                    preMax = Math.Max(preMax, preDrop.TotalRemainingMinutes);
            }
            return RemainingMinutes + preMax;
        }
    }

    public double Progress
    {
        get
        {
            if (CurrentMinutes <= 0 || RequiredMinutes <= 0) return 0.0;
            if (CurrentMinutes >= RequiredMinutes) return 1.0;
            return (double)CurrentMinutes / RequiredMinutes;
        }
    }

    public double Availability
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            if (RequiredMinutes > 0 && TotalRemainingMinutes > 0 && now < EndsAt)
            {
                return (EndsAt - now).TotalMinutes / TotalRemainingMinutes;
            }
            return double.PositiveInfinity;
        }
    }

    public bool PreconditionsMet =>
        PreconditionDrops.All(pid => Campaign.TimedDrops.TryGetValue(pid, out var d) && d.IsClaimed);

    public bool CanClaim =>
        ClaimId is not null
        && !IsClaimed
        && DateTimeOffset.UtcNow < Campaign.EndsAt.AddHours(24);

    public string RewardsText(string delim = ", ") =>
        string.Join(delim, Benefits.Select(b => b.Name));

    private bool BaseEarnConditions() =>
        PreconditionsMet
        && !IsClaimed
        && (Benefits.Count > 0 || Campaign.PreconditionsChain().Contains(Id))
        && RequiredMinutes > 0
        && ExtraCurrentMinutes < TwitchConstants.MaxExtraMinutes;

    internal bool BaseCanEarn()
    {
        var now = DateTimeOffset.UtcNow;
        return BaseEarnConditions() && StartsAt <= now && now < EndsAt;
    }

    internal bool CanEarnWithin(DateTimeOffset stamp)
    {
        var now = DateTimeOffset.UtcNow;
        return BaseEarnConditions() && EndsAt > now && StartsAt < stamp;
    }

    public bool CanEarn(Channel? channel = null, bool ignoreChannelStatus = false) =>
        BaseCanEarn() && Campaign.BaseCanEarn(channel, ignoreChannelStatus);

    public void UpdateClaim(string claimId) => ClaimId = claimId;

    public async Task GenerateClaimAsync(CancellationToken ct = default)
    {
        var auth = await _twitch.GetAuthAsync(ct);
        ClaimId = $"{auth.UserId}#{Campaign.Id}#{Id}";
    }

    public async Task<bool> ClaimAsync(CancellationToken ct = default)
    {
        bool result = await ClaimInternalAsync(ct);
        if (result)
        {
            IsClaimed = true;
            RealCurrentMinutes = RequiredMinutes;
            ExtraCurrentMinutes = 0;

            var claimText = $"{Campaign.Game.Name}\n{RewardsText()} ({Campaign.ClaimedDrops}/{Campaign.TotalDrops})";
            _twitch.UiSink.Print(_twitch.L10n.T("status", "claimed_drop", ("drop", claimText.Replace('\n', ' '))));
            if (_twitch.Settings.Data.TrayNotifications)
            {
                _twitch.UiSink.ShowTrayNotification(
                    _twitch.L10n.T("gui", "tray", "notification_title"),
                    claimText);
            }
        }
        else
        {
            _twitch.LogError($"Drop claim has potentially failed! Drop ID: {Id}");
        }

        _twitch.UiSink.UpdateDropInInventory(this);
        return result;
    }

    private async Task<bool> ClaimInternalAsync(CancellationToken ct)
    {
        if (IsClaimed) return true;
        if (!CanClaim) return false;

        try
        {
            var op = TwitchConstants.GqlQueries["ClaimDrop"].WithVariables(new JsonObject
            {
                ["input"] = new JsonObject { ["dropInstanceID"] = ClaimId }
            });
            var response = await _twitch.GqlRequestAsync(op, ct);
            if (!response.TryGetProperty("data", out var data)) return false;
            if (data.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0)
                return false;

            if (data.TryGetProperty("claimDropRewards", out var claimRewards) && claimRewards.ValueKind == JsonValueKind.Object)
            {
                var status = claimRewards.TryGetProperty("status", out var st) ? st.GetString() : null;
                return status is "ELIGIBLE_FOR_ALL" or "DROP_INSTANCE_ALREADY_CLAIMED";
            }
        }
        catch (GqlException)
        {
            return false;
        }
        return false;
    }

    internal void UpdateRealMinutesInternal(int delta)
    {
        if (RealCurrentMinutes + delta < 0)
            RealCurrentMinutes = 0;
        else if (RealCurrentMinutes + delta < RequiredMinutes)
            RealCurrentMinutes += delta;
        else
            RealCurrentMinutes = RequiredMinutes;

        ExtraCurrentMinutes = 0;
        _twitch.UiSink.UpdateDropInInventory(this);
    }

    internal bool BumpMinutesInternal(Channel? channel)
    {
        if (CanEarn(channel))
        {
            ExtraCurrentMinutes++;
            _twitch.UiSink.UpdateDropInInventory(this);
            if (ExtraCurrentMinutes >= TwitchConstants.MaxExtraMinutes)
                return true;
        }
        return false;
    }

    public void UpdateMinutes(int newMinutes)
    {
        int delta = newMinutes - RealCurrentMinutes;
        if (RealCurrentMinutes + delta < 0)
            delta = -RealCurrentMinutes;
        else if (RealCurrentMinutes + delta > RequiredMinutes)
            delta = RequiredMinutes - RealCurrentMinutes;
        Campaign.UpdateRealMinutes(delta);
    }

    public void Display(bool countdown = true, bool subOne = false)
    {
        _twitch.UiSink.DisplayDrop(this, countdown, subOne);
    }
}

public sealed partial class DropsCampaign
{
    public TwitchClient Twitch { get; }
    public string Id { get; }
    public string Name { get; }
    public Game Game { get; }
    public bool Linked { get; }
    public string LinkUrl { get; }
    public string ImageUrl { get; }
    public DateTimeOffset StartsAt { get; }
    public DateTimeOffset EndsAt { get; }
    private readonly bool _valid;
    public List<Channel> AllowedChannels { get; } = new();
    public Dictionary<string, TimedDrop> TimedDrops { get; } = new();

    public DropsCampaign(TwitchClient twitch, JsonElement data, IReadOnlyDictionary<string, DateTimeOffset> claimedBenefits)
    {
        Twitch = twitch;
        Id = data.GetProperty("id").GetString() ?? string.Empty;
        Name = data.GetProperty("name").GetString() ?? string.Empty;
        Game = Game.FromJson(data.GetProperty("game"));
        Linked = data.TryGetProperty("self", out var selfEl)
            && selfEl.ValueKind == JsonValueKind.Object
            && selfEl.TryGetProperty("isAccountConnected", out var iac)
            && iac.ValueKind == JsonValueKind.True;
        LinkUrl = data.TryGetProperty("accountLinkURL", out var urlEl) ? (urlEl.GetString() ?? string.Empty) : string.Empty;
        var boxArt = data.GetProperty("game").TryGetProperty("boxArtURL", out var ba) ? (ba.GetString() ?? string.Empty) : string.Empty;
        ImageUrl = DimsPattern().Replace(boxArt, string.Empty);

        StartsAt = MinerUtilities.ParseTimestamp(data.GetProperty("startAt").GetString()!);
        EndsAt = MinerUtilities.ParseTimestamp(data.GetProperty("endAt").GetString()!);
        _valid = (data.TryGetProperty("status", out var st) ? st.GetString() : null) != "EXPIRED";

        if (data.TryGetProperty("allow", out var allow) && allow.ValueKind == JsonValueKind.Object)
        {
            bool isEnabled = !allow.TryGetProperty("isEnabled", out var en) || en.ValueKind != JsonValueKind.False;
            if (isEnabled && allow.TryGetProperty("channels", out var chs) && chs.ValueKind == JsonValueKind.Array)
            {
                foreach (var chData in chs.EnumerateArray())
                {
                    AllowedChannels.Add(Channel.FromAcl(twitch, chData));
                }
            }
        }

        if (data.TryGetProperty("timeBasedDrops", out var dropsEl) && dropsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var dropData in dropsEl.EnumerateArray())
            {
                var drop = new TimedDrop(this, dropData, claimedBenefits);
                TimedDrops[drop.Id] = drop;
            }
        }
    }

    public IEnumerable<TimedDrop> Drops => TimedDrops.Values;

    public HashSet<DateTimeOffset> TimeTriggers
    {
        get
        {
            var set = new HashSet<DateTimeOffset> { StartsAt, EndsAt };
            foreach (var d in TimedDrops.Values)
            {
                set.Add(d.StartsAt);
                set.Add(d.EndsAt);
            }
            return set;
        }
    }

    public bool Active => _valid && StartsAt <= DateTimeOffset.UtcNow && DateTimeOffset.UtcNow < EndsAt;
    public bool Upcoming => _valid && DateTimeOffset.UtcNow < StartsAt;
    public bool Expired => !_valid || EndsAt <= DateTimeOffset.UtcNow;
    public int TotalDrops => TimedDrops.Count;
    public bool HasBadgeOrEmote => Drops.Any(d => d.Benefits.Any(b => b.IsBadgeOrEmote));
    public bool Eligible => HasBadgeOrEmote ? Twitch.Settings.Data.EnableBadgesEmotes : Linked;
    public bool Finished => Drops.All(d => d.IsClaimed || d.RequiredMinutes <= 0);
    public int ClaimedDrops => Drops.Count(d => d.IsClaimed);
    public int RemainingDrops => Drops.Count(d => !d.IsClaimed);
    public int RequiredMinutes => Drops.Any() ? Drops.Max(d => d.TotalRequiredMinutes) : 0;
    public int RemainingMinutes => Drops.Any() ? Drops.Max(d => d.TotalRemainingMinutes) : 0;
    public double Progress => TotalDrops > 0 ? Drops.Sum(d => d.Progress) / TotalDrops : 0.0;
    public double Availability => Drops.Any() ? Drops.Min(d => d.Availability) : double.PositiveInfinity;

    public TimedDrop? FirstDrop =>
        Drops.Where(d => d.CanEarn()).OrderBy(d => d.RemainingMinutes).FirstOrDefault();

    public TimedDrop? GetDrop(string dropId) => TimedDrops.GetValueOrDefault(dropId);

    public HashSet<string> PreconditionsChain()
    {
        var set = new HashSet<string>();
        foreach (var drop in Drops.Where(d => !d.IsClaimed))
        {
            foreach (var pid in drop.PreconditionDrops)
                set.Add(pid);
        }
        return set;
    }

    internal bool BaseCanEarn(Channel? channel = null, bool ignoreChannelStatus = false)
    {
        if (!Eligible || !Active) return false;
        if (channel is null) return true;

        bool aclOk = AllowedChannels.Count == 0 || AllowedChannels.Contains(channel);
        bool gameOk = ignoreChannelStatus
            || (channel.Game is not null && channel.Game.Equals(Game))
            || Game.IsSpecial();
        return aclOk && gameOk;
    }

    public bool CanEarn(Channel? channel = null, bool ignoreChannelStatus = false) =>
        BaseCanEarn(channel, ignoreChannelStatus) && Drops.Any(d => d.BaseCanEarn());

    public bool CanEarnWithin(DateTimeOffset stamp) =>
        Eligible
        && _valid
        && EndsAt > DateTimeOffset.UtcNow
        && StartsAt < stamp
        && Drops.Any(d => d.CanEarnWithin(stamp));

    internal void UpdateRealMinutes(int delta)
    {
        foreach (var drop in Drops)
            drop.UpdateRealMinutesInternal(delta);
        FirstDrop?.Display();
    }

    public void BumpMinutes(Channel channel)
    {
        bool anyMaxed = false;
        foreach (var drop in Drops)
        {
            if (drop.BumpMinutesInternal(channel))
                anyMaxed = true;
        }

        if (anyMaxed)
        {
            Twitch.LogWarning(
                $"At least one of the drops in campaign \"{Name}({Game.Name})\" has reached the maximum extra minutes limit!");
            Twitch.ChangeState(MinerState.ChannelSwitch);
        }

        FirstDrop?.Display();
    }

    [GeneratedRegex(@"-\d+x\d+(?=\.(?:jpg|png|gif)$)", RegexOptions.IgnoreCase)]
    private static partial Regex DimsPattern();
}
