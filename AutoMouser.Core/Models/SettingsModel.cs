using AutoMouser.Core.Constants;

namespace AutoMouser.Core.Models;

public sealed class SettingsData
{
    public string Proxy { get; set; } = string.Empty;
    public string Language { get; set; } = TwitchConstants.DefaultLanguage;
    public bool DarkMode { get; set; } = false;
    public HashSet<string> Exclude { get; set; } = new(StringComparer.Ordinal);
    public List<string> Priority { get; set; } = new();
    public bool AutostartTray { get; set; } = false;
    public int ConnectionQuality { get; set; } = 1;
    public bool TrayNotifications { get; set; } = true;
    public bool EnableBadgesEmotes { get; set; } = false;
    public bool AvailableDropsCheck { get; set; } = false;
    public PriorityMode PriorityMode { get; set; } = PriorityMode.PriorityOnly;
    public bool FilterNotLinked { get; set; } = true;
    public bool FilterExpired { get; set; } = false;
    public bool FilterExcluded { get; set; } = true;
    public bool FilterUpcoming { get; set; } = true;
    public bool FilterFinished { get; set; } = false;
    public int WindowX { get; set; } = int.MinValue;
    public int WindowY { get; set; } = int.MinValue;
    public int WindowWidth { get; set; } = 0;
    public int WindowHeight { get; set; } = 0;
    public bool WindowMaximized { get; set; } = false;
}

public sealed class LaunchArguments
{
    public bool Tray { get; init; }
    public bool Log { get; init; }
    public bool Dump { get; init; }
    public bool DebugWs { get; init; }
    public bool DebugGql { get; init; }
    public int Verbosity { get; init; }
    public bool ShowVersion { get; init; }

    public static LaunchArguments Parse(string[] args)
    {
        bool tray = false, log = false, dump = false, debugWs = false, debugGql = false, showVersion = false;
        int verbosity = 0;

        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--tray":
                    tray = true;
                    break;
                case "--log":
                    log = true;
                    break;
                case "--dump":
                    dump = true;
                    break;
                case "--debug-ws":
                    debugWs = true;
                    break;
                case "--debug-gql":
                    debugGql = true;
                    break;
                case "--version":
                    showVersion = true;
                    break;
                default:
                    if (arg.StartsWith("-v", StringComparison.Ordinal) && arg.Skip(1).All(c => c == 'v'))
                    {
                        verbosity += arg.Length - 1;
                    }
                    break;
            }
        }

        return new LaunchArguments
        {
            Tray = tray,
            Log = log,
            Dump = dump,
            DebugWs = debugWs,
            DebugGql = debugGql,
            Verbosity = Math.Min(verbosity, 4),
            ShowVersion = showVersion
        };
    }
}
