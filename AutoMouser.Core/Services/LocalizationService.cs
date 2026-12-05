using System.Text.Json;

namespace AutoMouser.Core.Services;

public sealed class LocalizationService
{
    private readonly string _langDirectory;
    private Dictionary<string, JsonElement> _currentStrings = new();
    private readonly Dictionary<string, string> _availableLanguages = new(StringComparer.OrdinalIgnoreCase);

    public string CurrentLanguage { get; private set; } = "English";
    public IReadOnlyCollection<string> AvailableLanguages => _availableLanguages.Keys;

    public event Action? LanguageChanged;

    public LocalizationService(string langDirectory)
    {
        _langDirectory = langDirectory;
        DiscoverLanguages();
    }

    private void DiscoverLanguages()
    {
        _availableLanguages.Clear();
        _availableLanguages["English"] = string.Empty;

        if (Directory.Exists(_langDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(_langDirectory, "*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrWhiteSpace(name))
                    _availableLanguages[name] = file;
            }
        }
    }

    public void SetLanguage(string language)
    {
        if (_availableLanguages.TryGetValue(language, out var path) && !string.IsNullOrEmpty(path) && File.Exists(path))
        {
            var doc = JsonDocument.Parse(File.ReadAllText(path));
            _currentStrings = new Dictionary<string, JsonElement>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                _currentStrings[prop.Name] = prop.Value.Clone();
            }
            CurrentLanguage = language;
        }
        else
        {
            _currentStrings.Clear();
            CurrentLanguage = "English";
        }
        LanguageChanged?.Invoke();
    }

    public string T(params string[] path)
    {
        if (path.Length == 0) return string.Empty;
        if (_currentStrings.TryGetValue(path[0], out var el))
        {
            var cur = el;
            bool found = true;
            for (int i = 1; i < path.Length; i++)
            {
                if (cur.ValueKind == JsonValueKind.Object && cur.TryGetProperty(path[i], out var next))
                    cur = next;
                else
                {
                    found = false;
                    break;
                }
            }
            if (found && cur.ValueKind == JsonValueKind.String)
                return cur.GetString()!;
        }

        var key = string.Join(".", path);
        return EnglishFallback.TryGetValue(key, out var fallback) ? fallback : key;
    }

    public string T(string p1, string p2, params (string Name, object Value)[] args)
    {
        return Format(T(new[] { p1, p2 }), args);
    }

    public string T(string p1, string p2, string p3, params (string Name, object Value)[] args)
    {
        return Format(T(new[] { p1, p2, p3 }), args);
    }

    private static string Format(string template, (string Name, object Value)[] args)
    {
        var result = template;
        foreach (var (name, value) in args)
        {
            result = result.Replace($"{{{name}}}", value?.ToString() ?? string.Empty, StringComparison.Ordinal);
        }
        return result;
    }

    private static readonly Dictionary<string, string> EnglishFallback = new()
    {
        ["status.terminated"] = "Application Terminated. Close the window to exit.",
        ["status.watching"] = "Watching: {channel}",
        ["status.goes_online"] = "{channel} goes ONLINE, switching...",
        ["status.goes_offline"] = "{channel} goes OFFLINE, switching...",
        ["status.claimed_drop"] = "Claimed drop: {drop}",
        ["status.no_channel"] = "No available channels to watch. Waiting for an ONLINE channel...",
        ["status.no_campaign"] = "No active campaigns to mine drops for. Waiting for an active campaign...",
        ["login.unexpected_content"] = "Unexpected content type returned, usually due to being redirected. Do you need to login for internet access?",
        ["login.browser.startup"] = "Opening login window...",
        ["login.browser.login_to_complete"] = "Complete the Twitch login in the window to continue.",
        ["login.browser.no_token"] = "Unable to obtain authorization token.",
        ["login.browser.closed_window"] = "Login window was closed before completing login.",
        ["error.captcha"] = "Your login attempt was denied by CAPTCHA. Please try again in >12 hours.",
        ["error.site_down"] = "Twitch is down, retrying in {seconds} seconds...",
        ["error.no_connection"] = "Cannot connect to Twitch. Retrying in {seconds} seconds... ({url})",
        ["gui.status.idle"] = "Idle",
        ["gui.status.exiting"] = "Exiting...",
        ["gui.status.terminated"] = "Terminated",
        ["gui.status.cleanup"] = "Cleaning up channels...",
        ["gui.status.gathering"] = "Gathering channels...",
        ["gui.status.switching"] = "Switching the channel...",
        ["gui.status.fetching_inventory"] = "Fetching inventory...",
        ["gui.status.fetching_campaigns"] = "Fetching campaigns...",
        ["gui.status.adding_campaigns"] = "Adding campaigns to inventory... {counter}",
        ["gui.tray.notification_title"] = "Mined Drop",
        ["gui.login.logged_in"] = "Logged in",
        ["gui.login.logged_out"] = "Logged out",
        ["gui.login.logging_in"] = "Logging in...",
        ["gui.websocket.initializing"] = "Initializing...",
        ["gui.websocket.connected"] = "Connected",
        ["gui.websocket.disconnected"] = "Disconnected",
        ["gui.websocket.connecting"] = "Connecting...",
        ["gui.websocket.disconnecting"] = "Disconnecting...",
        ["gui.websocket.reconnecting"] = "Reconnecting...",
        ["gui.channels.online"] = "ONLINE ✔",
        ["gui.channels.pending"] = "OFFLINE ⏳",
        ["gui.channels.offline"] = "OFFLINE ❌"
    };
}

