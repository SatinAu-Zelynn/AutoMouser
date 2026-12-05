using AutoMouser.Core.Models;
using AutoMouser.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AutoMouser.ViewModels;

public sealed partial class ChannelItemViewModel : ObservableObject
{
    public Channel Model { get; }
    public long Id => Model.Id;

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _gameName = string.Empty;
    [ObservableProperty] private string _viewersText = "-";
    [ObservableProperty] private bool _isWatching;
    [ObservableProperty] private bool _isAclBased;

    public ChannelItemViewModel(Channel model, LocalizationService l10n)
    {
        Model = model;
        IsAclBased = model.AclBased;
        Refresh(l10n);
    }

    public void Refresh(LocalizationService l10n)
    {
        Name = Model.Name;
        GameName = Model.Game?.Name ?? "-";
        ViewersText = Model.Viewers.HasValue ? Model.Viewers.Value.ToString("N0") : "-";
        StatusText = Model.Online
            ? l10n.T("gui", "channels", "online")
            : Model.PendingOnline
                ? l10n.T("gui", "channels", "pending")
                : l10n.T("gui", "channels", "offline");
    }
}

public sealed partial class WebsocketShardViewModel : ObservableObject
{
    public int Index { get; }
    public string Title => $"WS #{Index}";

    [ObservableProperty] private string _status = string.Empty;
    [ObservableProperty] private int _topicsCount;
    [ObservableProperty] private string _summary = string.Empty;

    public WebsocketShardViewModel(int index)
    {
        Index = index;
    }

    public void Update(string? status, int? topics)
    {
        if (status is not null) Status = status;
        if (topics.HasValue) TopicsCount = topics.Value;
        Summary = $"{Title}: {Status} ({TopicsCount}/50)";
    }
}

public sealed partial class DropItemViewModel : ObservableObject
{
    public TimedDrop Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string RewardsText => Model.RewardsText();
    public string? ImageUrl => Model.Benefits.FirstOrDefault()?.ImageUrl;

    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _progressLabel = string.Empty;
    [ObservableProperty] private string _statusBadge = string.Empty;
    [ObservableProperty] private bool _isClaimed;

    public DropItemViewModel(TimedDrop model, LocalizationService l10n)
    {
        Model = model;
        Refresh(l10n);
    }

    public void Refresh(LocalizationService l10n)
    {
        IsClaimed = Model.IsClaimed;
        ProgressPercent = Model.Progress * 100.0;
        ProgressLabel = $"{Model.CurrentMinutes} / {Model.RequiredMinutes} min ({Model.Progress:P0})";
        StatusBadge = Model.IsClaimed
            ? l10n.T("gui", "inventory", "status", "claimed")
            : Model.CanClaim
                ? l10n.T("gui", "inventory", "status", "ready_to_claim")
                : $"{Model.RequiredMinutes} min";
    }
}

public sealed partial class CampaignCardViewModel : ObservableObject
{
    public DropsCampaign Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string GameName => Model.Game.Name;
    public string ImageUrl => Model.ImageUrl;
    public string LinkUrl => Model.LinkUrl;
    public bool IsLinked => Model.Linked;
    public bool IsActive => Model.Active;
    public bool IsUpcoming => Model.Upcoming;
    public bool IsExpired => Model.Expired;
    public bool IsFinished => Model.Finished;

    [ObservableProperty] private string _linkStatusText = string.Empty;
    [ObservableProperty] private string _timeStatusText = string.Empty;
    [ObservableProperty] private string _timeRangeText = string.Empty;
    [ObservableProperty] private string _channelsSummary = string.Empty;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _progressText = string.Empty;
    [ObservableProperty] private bool _isVisible = true;

    public List<DropItemViewModel> Drops { get; } = new();

    public CampaignCardViewModel(DropsCampaign model, LocalizationService l10n)
    {
        Model = model;
        foreach (var d in model.Drops)
            Drops.Add(new DropItemViewModel(d, l10n));
        Refresh(l10n);
    }

    public void Refresh(LocalizationService l10n)
    {
        LinkStatusText = Model.Linked
            ? l10n.T("gui", "inventory", "status", "linked")
            : l10n.T("gui", "inventory", "status", "not_linked");

        TimeStatusText = Model.Active
            ? l10n.T("gui", "inventory", "status", "active")
            : Model.Upcoming
                ? l10n.T("gui", "inventory", "status", "upcoming")
                : l10n.T("gui", "inventory", "status", "expired");

        TimeRangeText = $"{Model.StartsAt.ToLocalTime():yyyy-MM-dd HH:mm} ~ {Model.EndsAt.ToLocalTime():yyyy-MM-dd HH:mm}";

        if (Model.AllowedChannels.Count == 0)
        {
            ChannelsSummary = l10n.T("gui", "inventory", "all_channels");
        }
        else
        {
            var top = Model.AllowedChannels.Take(4).Select(c => c.Name);
            var extra = Model.AllowedChannels.Count - 4;
            ChannelsSummary = extra > 0
                ? $"{string.Join(", ", top)} (+{extra})"
                : string.Join(", ", top);
        }

        ProgressPercent = Model.Progress * 100.0;
        ProgressText = $"{Model.ClaimedDrops}/{Model.TotalDrops} ({Model.Progress:P0})";

        foreach (var d in Drops)
            d.Refresh(l10n);
    }
}
