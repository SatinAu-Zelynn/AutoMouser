using AutoMouser.Core.Models;

namespace AutoMouser.Core.Interfaces;

public enum TrayIconState
{
    Pickaxe,
    Idle,
    Active,
    Maint,
    Error
}

public interface IMinerUiSink
{
    bool CloseRequested { get; }
    bool IsMinuteAlmostDone { get; }

    void Print(string message);
    void UpdateStatus(string statusText);
    void UpdateTrayIcon(TrayIconState state);
    void ShowTrayNotification(string title, string message);
    void GrabAttention(bool sound = true);

    void UpdateLoginStatus(string statusText, long? userId);
    void SetInvalidateEnabled(bool enabled);

    void DisplayDrop(TimedDrop drop, bool countdown = true, bool subOne = false);
    void ClearDrop();
    void StopProgressTimer();

    void SetAvailableGames(IReadOnlyCollection<Game> games);
    void ClearInventory();
    void AddCampaign(DropsCampaign campaign);
    void UpdateDropInInventory(TimedDrop drop);

    void ClearChannels();
    void DisplayChannel(Channel channel, bool add = false);
    void RemoveChannel(Channel channel);
    void SetWatchingChannel(Channel? channel);
    Channel? GetSelectedChannel();

    void UpdateWebsocketShard(int index, string? status, int? topicsCount);
    void RemoveWebsocketShard(int index);

    Task<string?> RequestBrowserLoginAsync(string loginUrl, CancellationToken cancellationToken);
    Task<(string VerificationUri, string UserCode)?> ShowDeviceCodePromptAsync(string verificationUri, string userCode, CancellationToken cancellationToken);
}
