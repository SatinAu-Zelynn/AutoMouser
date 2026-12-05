using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoMouser.Core.Constants;

public enum MinerState
{
    Idle,
    InventoryFetch,
    GamesUpdate,
    ChannelsFetch,
    ChannelsCleanup,
    ChannelSwitch,
    Restart,
    Exit
}

public enum PriorityMode
{
    PriorityOnly = 0,
    EndingSoonest = 1,
    LowAvailabilityFirst = 2
}

public sealed class ClientInfo
{
    public Uri ClientUrl { get; }
    public string ClientId { get; }
    public string UserAgent { get; }

    public ClientInfo(string clientUrl, string clientId, params string[] userAgents)
    {
        ClientUrl = new Uri(clientUrl);
        ClientId = clientId;
        UserAgent = userAgents.Length == 1
            ? userAgents[0]
            : userAgents[Random.Shared.Next(userAgents.Length)];
    }
}

public sealed class GqlOperation
{
    public string? OperationName { get; init; }
    public string? Sha256Hash { get; init; }
    public string? Query { get; init; }
    public JsonObject? Variables { get; init; }

    public GqlOperation WithVariables(JsonObject overrides)
    {
        var merged = Variables is not null
            ? (JsonObject)Variables.DeepClone()
            : new JsonObject();
        MergeJsonObjects(merged, overrides);
        return new GqlOperation
        {
            OperationName = OperationName,
            Sha256Hash = Sha256Hash,
            Query = Query,
            Variables = merged
        };
    }

    public JsonObject ToJsonObject()
    {
        var obj = new JsonObject();
        if (!string.IsNullOrEmpty(Query))
        {
            obj["query"] = Query;
        }
        else
        {
            obj["operationName"] = OperationName;
            obj["extensions"] = new JsonObject
            {
                ["persistedQuery"] = new JsonObject
                {
                    ["version"] = 1,
                    ["sha256Hash"] = Sha256Hash
                }
            };
        }

        if (Variables is not null)
        {
            obj["variables"] = Variables.DeepClone();
        }
        return obj;
    }

    private static void MergeJsonObjects(JsonObject target, JsonObject source)
    {
        foreach (var kvp in source)
        {
            if (kvp.Value is JsonObject srcChild && target[kvp.Key] is JsonObject dstChild)
            {
                MergeJsonObjects(dstChild, srcChild);
            }
            else
            {
                target[kvp.Key] = kvp.Value?.DeepClone();
            }
        }
    }
}

public sealed class WebsocketTopic : IEquatable<WebsocketTopic>
{
    public string Id { get; }
    public long TargetId { get; }
    public Func<long, JsonElement, Task> Handler { get; }

    public WebsocketTopic(string category, string topicName, long targetId, Func<long, JsonElement, Task> handler)
    {
        TargetId = targetId;
        Handler = handler;
        Id = FormatTopicId(category, topicName, targetId);
    }

    public static string FormatTopicId(string category, string topicName, long targetId)
    {
        return $"{TwitchConstants.WebsocketTopics[category][topicName]}.{targetId}";
    }

    public Task ProcessAsync(JsonElement message) => Handler(TargetId, message);

    public override string ToString() => Id;
    public bool Equals(WebsocketTopic? other) => other is not null && Id == other.Id;
    public override bool Equals(object? obj) => obj is WebsocketTopic other && Equals(other);
    public override int GetHashCode() => Id.GetHashCode(StringComparison.Ordinal);
}

public static class TwitchConstants
{
    public const string AppName = "AutoMouser";
    public const string AppVersion = "1.0.0";
    public const string DefaultLanguage = "简体中文";

    public const int MaxExtraMinutes = 15;
    public const int BaseTopics = 2;
    public const int MaxWebsockets = 8;
    public const int WsTopicsLimit = 50;
    public const int TopicsPerChannel = 2;
    public const int MaxTopics = (MaxWebsockets * WsTopicsLimit) - BaseTopics;
    public const int MaxChannels = MaxTopics / TopicsPerChannel; // 199

    public static readonly TimeSpan PingInterval = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan OnlineDelay = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(20);

    public const string PubSubUrl = "wss://pubsub-edge.twitch.tv/v1";
    public const string GqlUrl = "https://gql.twitch.tv/gql";
    public const string OAuthValidateUrl = "https://id.twitch.tv/oauth2/validate";
    public const string OAuthDeviceUrl = "https://id.twitch.tv/oauth2/device";
    public const string OAuthTokenUrl = "https://id.twitch.tv/oauth2/token";

    public static readonly ClientInfo WebClient = new(
        "https://www.twitch.tv",
        "kimne78kx3ncx6brgo4mv6wki5h1ko",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.0.0 Safari/537.36"
    );

    public static readonly ClientInfo MobileWebClient = new(
        "https://m.twitch.tv",
        "r8s4dac0uhzifbpu9sjdiwzctle17ff",
        "Mozilla/5.0 (Linux; Android 16) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.8078.54 Mobile Safari/537.36",
        "Mozilla/5.0 (Linux; Android 16; SM-A205U) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.8078.54 Mobile Safari/537.36",
        "Mozilla/5.0 (Linux; Android 16; SM-A102U) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.8078.54 Mobile Safari/537.36",
        "Mozilla/5.0 (Linux; Android 16; SM-G960U) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.8078.54 Mobile Safari/537.36",
        "Mozilla/5.0 (Linux; Android 16; SM-N960U) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.8078.54 Mobile Safari/537.36",
        "Mozilla/5.0 (Linux; Android 16; LM-Q720) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.8078.54 Mobile Safari/537.36",
        "Mozilla/5.0 (Linux; Android 16; LM-X420) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.8078.54 Mobile Safari/537.36"
    );

    public static readonly ClientInfo AndroidAppClient = new(
        "https://www.twitch.tv",
        "kd1unb4b3q4t58fwlpcbzcbnm76a8fp",
        "Dalvik/2.1.0 (Linux; U; Android 16; SM-S911B Build/TP1A.220624.014) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 16; SM-S938B Build/BP2A.250605.031) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 16; SM-X716N Build/UP1A.231005.007) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 15; SM-G990B Build/AP3A.240905.015.A2) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 15; SM-G970F Build/AP3A.241105.008) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 15; SM-A566E Build/AP3A.240905.015.A2) tv.twitch.android.app/31.8.0/3108006",
        "Dalvik/2.1.0 (Linux; U; Android 14; SM-X306B Build/UP1A.231005.007) tv.twitch.android.app/31.8.0/3108006"
    );

    public static readonly ClientInfo SmartboxClient = new(
        "https://android.tv.twitch.tv",
        "ue6666qo983tsx6so1t0vnawi233wa",
        "Mozilla/5.0 (Linux; Android 7.1; Smart Box C1) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.0.0 Safari/537.36"
    );

    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> WebsocketTopics =
        new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["User"] = new Dictionary<string, string>
            {
                ["Presence"] = "presence",
                ["Drops"] = "user-drop-events",
                ["Notifications"] = "onsite-notifications",
                ["CommunityPoints"] = "community-points-user-v1",
            },
            ["Channel"] = new Dictionary<string, string>
            {
                ["Drops"] = "channel-drop-events",
                ["StreamState"] = "video-playback-by-id",
                ["StreamUpdate"] = "broadcast-settings-update",
                ["CommunityPoints"] = "community-points-channel-v1",
            }
        };

    public static readonly IReadOnlyDictionary<string, GqlOperation> GqlQueries = new Dictionary<string, GqlOperation>
    {
        ["GetStreamInfo"] = new GqlOperation
        {
            OperationName = "VideoPlayerStreamInfoOverlayChannel",
            Sha256Hash = "198492e0857f6aedead9665c81c5a06d67b25b58034649687124083ff288597d",
            Variables = new JsonObject { ["channel"] = "" }
        },
        ["ClaimCommunityPoints"] = new GqlOperation
        {
            OperationName = "ClaimCommunityPoints",
            Sha256Hash = "46aaeebe02c99afdf4fc97c7c0cba964124bf6b0af229395f1f6d1feed05b3d0",
            Variables = new JsonObject
            {
                ["input"] = new JsonObject
                {
                    ["claimID"] = "",
                    ["channelID"] = ""
                }
            }
        },
        ["ClaimDrop"] = new GqlOperation
        {
            OperationName = "DropsPage_ClaimDropRewards",
            Sha256Hash = "a455deea71bdc9015b78eb49f4acfbce8baa7ccbedd28e549bb025bd0f751930",
            Variables = new JsonObject
            {
                ["input"] = new JsonObject
                {
                    ["dropInstanceID"] = ""
                }
            }
        },
        ["ChannelPointsContext"] = new GqlOperation
        {
            OperationName = "ChannelPointsContext",
            Sha256Hash = "374314de591e69925fce3ddc2bcf085796f56ebb8cad67a0daa3165c03adc345",
            Variables = new JsonObject { ["channelLogin"] = "" }
        },
        ["Inventory"] = new GqlOperation
        {
            OperationName = "Inventory",
            Sha256Hash = "8337eb8541b314040b0edde0c09c5c7a2783ba1960aa9edfbf3bac16d0fec404",
            Variables = new JsonObject { ["fetchRewardCampaigns"] = false }
        },
        ["CurrentDrop"] = new GqlOperation
        {
            OperationName = "DropCurrentSessionContext",
            Sha256Hash = "4d06b702d25d652afb9ef835d2a550031f1cf762b193523a92166f40ea3d142b",
            Variables = new JsonObject
            {
                ["channelID"] = "",
                ["channelLogin"] = ""
            }
        },
        ["Campaigns"] = new GqlOperation
        {
            OperationName = "ViewerDropsDashboard",
            Sha256Hash = "c16bb890cc8ce7647a96ee69cd313d423a378a3dedadf630a1017cde18975feb",
            Variables = new JsonObject { ["fetchRewardCampaigns"] = false }
        },
        ["CampaignDetails"] = new GqlOperation
        {
            OperationName = "DropCampaignDetails",
            Sha256Hash = "039277bf98f3130929262cc7c6efd9c141ca3749cb6dca442fc8ead9a53f77c1",
            Variables = new JsonObject
            {
                ["channelLogin"] = "",
                ["dropID"] = ""
            }
        },
        ["AvailableDrops"] = new GqlOperation
        {
            OperationName = "DropsHighlightService_AvailableDrops",
            Sha256Hash = "782dad0f032942260171d2d80a654f88bdd0c5a9dddc392e9bc92218a0f42d20",
            Variables = new JsonObject { ["channelID"] = "" }
        },
        ["PlaybackAccessToken"] = new GqlOperation
        {
            OperationName = "PlaybackAccessToken",
            Sha256Hash = "ed230aa1e33e07eebb8928504583da78a5173989fadfb1ac94be06a04f3cdbe9",
            Variables = new JsonObject
            {
                ["isLive"] = true,
                ["isVod"] = false,
                ["login"] = "",
                ["platform"] = "web",
                ["playerType"] = "site",
                ["vodID"] = ""
            }
        },
        ["GameDirectory"] = new GqlOperation
        {
            OperationName = "DirectoryPage_Game",
            Sha256Hash = "86bcceb4e8b1a51256ff8eed8bd8aae4acacf80d737efe904f84f3aeadf8cafd",
            Variables = new JsonObject
            {
                ["limit"] = 30,
                ["slug"] = "",
                ["imageWidth"] = 50,
                ["includeCostreaming"] = false,
                ["options"] = new JsonObject
                {
                    ["broadcasterLanguages"] = new JsonArray(),
                    ["freeformTags"] = null,
                    ["includeRestricted"] = new JsonArray("SUB_ONLY_LIVE"),
                    ["recommendationsContext"] = new JsonObject { ["platform"] = "web" },
                    ["sort"] = "RELEVANCE",
                    ["systemFilters"] = new JsonArray(),
                    ["tags"] = new JsonArray(),
                    ["requestID"] = "JIRA-VXP-2397"
                },
                ["sortTypeIsRecency"] = false
            }
        },
        ["SlugRedirect"] = new GqlOperation
        {
            OperationName = "DirectoryGameRedirect",
            Sha256Hash = "1f0300090caceec51f33c5e20647aceff9017f740f223c3c532ba6fa59f6b6cc",
            Variables = new JsonObject { ["name"] = "" }
        },
        ["NotificationsDelete"] = new GqlOperation
        {
            OperationName = "OnsiteNotifications_DeleteNotification",
            Sha256Hash = "13d463c831f28ffe17dccf55b3148ed8b3edbbd0ebadd56352f1ff0160616816",
            Variables = new JsonObject
            {
                ["input"] = new JsonObject { ["id"] = "" }
            }
        }
    };
}
