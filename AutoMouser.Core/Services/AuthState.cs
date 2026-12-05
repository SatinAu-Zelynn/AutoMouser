using System.Net;
using System.Text.Json;
using AutoMouser.Core.Constants;
using AutoMouser.Core.Exceptions;

namespace AutoMouser.Core.Services;

public sealed class AuthState
{
    private readonly TwitchClient _twitch;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TaskCompletionSource<bool> _loggedInTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long UserId { get; private set; }
    public string? DeviceId { get; private set; }
    public string? SessionId { get; private set; }
    public string? AccessToken { get; private set; }

    public bool IsLoggedIn => UserId > 0 && !string.IsNullOrEmpty(AccessToken);

    public AuthState(TwitchClient twitch)
    {
        _twitch = twitch;
    }

    public Task WaitUntilLoggedInAsync(CancellationToken ct = default) => _loggedInTcs.Task.WaitAsync(ct);

    public void Invalidate(bool deleteCookies = false)
    {
        AccessToken = null;
        UserId = 0;
        ResetLoggedInEvent();
        _twitch.UiSink.SetInvalidateEnabled(false);

        if (deleteCookies)
        {
            _twitch.ClearCookieJar();
            try
            {
                if (File.Exists(_twitch.Settings.CookiesPath))
                    File.Delete(_twitch.Settings.CookiesPath);
            }
            catch { }
        }
    }

    public void Clear()
    {
        UserId = 0;
        DeviceId = null;
        SessionId = null;
        AccessToken = null;
        ResetLoggedInEvent();
        _twitch.UiSink.SetInvalidateEnabled(false);
    }

    private void ResetLoggedInEvent()
    {
        if (_loggedInTcs.Task.IsCompleted)
            _loggedInTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Dictionary<string, string> BuildHeaders(string? userAgent = null, bool gql = false)
    {
        var client = _twitch.ClientType;
        var headers = new Dictionary<string, string>
        {
            ["Accept"] = "*/*",
            ["Accept-Encoding"] = "gzip",
            ["Accept-Language"] = "en-US",
            ["Pragma"] = "no-cache",
            ["Cache-Control"] = "no-cache",
            ["Client-Id"] = client.ClientId
        };

        if (!string.IsNullOrEmpty(userAgent))
            headers["User-Agent"] = userAgent;
        if (!string.IsNullOrEmpty(SessionId))
            headers["Client-Session-Id"] = SessionId;
        if (!string.IsNullOrEmpty(DeviceId))
            headers["X-Device-Id"] = DeviceId;

        if (gql)
        {
            var origin = client.ClientUrl.ToString().TrimEnd('/');
            headers["Origin"] = origin;
            headers["Referer"] = origin;
            headers["Authorization"] = $"OAuth {AccessToken}";
        }

        return headers;
    }

    public async Task ValidateAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await ValidateInternalAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task ValidateInternalAsync(CancellationToken ct)
    {
        var client = _twitch.ClientType;
        SessionId ??= MinerUtilities.CreateNonce(MinerUtilities.CharsHexLower, 16);

        var persisted = LoadPersistedSession();
        if (string.IsNullOrEmpty(DeviceId) && !string.IsNullOrEmpty(persisted.DeviceId))
            DeviceId = persisted.DeviceId;

        if (string.IsNullOrEmpty(DeviceId))
        {
            using var resp = await _twitch.SendRequestAsync(
                HttpMethod.Get,
                client.ClientUrl.ToString(),
                headers: BuildHeaders(),
                ct: ct);
            _ = await resp.Content.ReadAsStringAsync(ct);

            var cookies = _twitch.CookieContainer.GetCookies(client.ClientUrl);
            var uniqueCookie = cookies["unique_id"];
            DeviceId = uniqueCookie?.Value ?? MinerUtilities.CreateNonce(MinerUtilities.CharsHexLower, 32);
        }

        if (string.IsNullOrEmpty(AccessToken) || UserId <= 0)
        {
            _twitch.LogInfo("Checking login");
            _twitch.UiSink.UpdateLoginStatus(_twitch.L10n.T("gui", "login", "logging_in"), null);

            JsonElement? validateJson = null;

            for (int mismatchAttempt = 0; mismatchAttempt < 2; mismatchAttempt++)
            {
                bool validated = false;
                for (int tokenAttempt = 0; tokenAttempt < 2; tokenAttempt++)
                {
                    if (string.IsNullOrEmpty(AccessToken))
                    {
                        if (!string.IsNullOrEmpty(persisted.AuthToken))
                        {
                            _twitch.LogInfo("Restoring session from cookie");
                            AccessToken = persisted.AuthToken;
                        }
                        else
                        {
                            AccessToken = await BrowserLoginAsync(ct);
                        }
                    }

                    using var valResp = await _twitch.SendRequestAsync(
                        HttpMethod.Get,
                        TwitchConstants.OAuthValidateUrl,
                        headers: new Dictionary<string, string>
                        {
                            ["Authorization"] = $"OAuth {AccessToken}"
                        },
                        ct: ct);

                    if (valResp.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        _twitch.LogInfo("Restored session is invalid");
                        AccessToken = null;
                        persisted.AuthToken = null;
                        SavePersistedSession(persisted);
                        continue;
                    }

                    if (valResp.StatusCode == HttpStatusCode.OK)
                    {
                        var text = await valResp.Content.ReadAsStringAsync(ct);
                        using var doc = JsonDocument.Parse(text);
                        validateJson = doc.RootElement.Clone();
                        validated = true;
                        break;
                    }
                }

                if (!validated || !validateJson.HasValue)
                    throw new LoginException("Login verification failure (step #2)");

                var respClientId = validateJson.Value.GetProperty("client_id").GetString();
                if (string.Equals(respClientId, client.ClientId, StringComparison.Ordinal))
                    break;

                _twitch.LogInfo("Cookie client ID mismatch");
                AccessToken = null;
                persisted.AuthToken = null;
                SavePersistedSession(persisted);

                if (mismatchAttempt == 1)
                    throw new LoginException("Login verification failure (step #1)");
            }

            UserId = long.Parse(validateJson!.Value.GetProperty("user_id").GetString()!);
            persisted.AuthToken = AccessToken;
            persisted.DeviceId = DeviceId;
            persisted.UserId = UserId;
            SavePersistedSession(persisted);

            _twitch.LogInfo($"Login successful, user ID: {UserId}");
            _twitch.UiSink.UpdateLoginStatus(_twitch.L10n.T("gui", "login", "logged_in"), UserId);
        }

        _twitch.UiSink.SetInvalidateEnabled(true);
        _loggedInTcs.TrySetResult(true);
    }

    private async Task<string> BrowserLoginAsync(CancellationToken ct)
    {
        var client = _twitch.ClientType;
        var loginUrl =
            $"https://www.twitch.tv/login?client_id={client.ClientId}&" +
            $"redirect_params=client_id%3D{client.ClientId}%26" +
            "redirect_uri%3Dhttps%253A%252F%252Fwww.twitch.tv%252F%26response_type%3Dtoken";

        while (true)
        {
            if (_twitch.UiSink.CloseRequested || ct.IsCancellationRequested)
                throw new ExitRequestException();

            _twitch.UiSink.Print(_twitch.L10n.T("login", "browser", "startup"));
            _twitch.UiSink.Print(_twitch.L10n.T("login", "browser", "login_to_complete"));

            var token = await _twitch.UiSink.RequestBrowserLoginAsync(loginUrl, ct);
            if (!string.IsNullOrWhiteSpace(token))
                return token.Trim();

            _twitch.UiSink.Print(_twitch.L10n.T("login", "browser", "closed_window"));
            await Task.Delay(1000, ct);
        }
    }

    private PersistedSession LoadPersistedSession()
    {
        try
        {
            if (File.Exists(_twitch.Settings.CookiesPath))
            {
                var json = File.ReadAllText(_twitch.Settings.CookiesPath);
                return JsonSerializer.Deserialize<PersistedSession>(json) ?? new PersistedSession();
            }
        }
        catch { }
        return new PersistedSession();
    }

    private void SavePersistedSession(PersistedSession session)
    {
        try
        {
            Directory.CreateDirectory(_twitch.Settings.WorkingDirectory);
            var json = JsonSerializer.Serialize(session, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_twitch.Settings.CookiesPath, json);
        }
        catch { }
    }

    private sealed class PersistedSession
    {
        public string? AuthToken { get; set; }
        public string? DeviceId { get; set; }
        public long? UserId { get; set; }
    }
}
