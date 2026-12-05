using System.Text.Json;
using System.Text.Json.Serialization;
using AutoMouser.Core.Models;

namespace AutoMouser.Core.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter() }
    };

    public string WorkingDirectory { get; }
    public string SettingsPath => Path.Combine(WorkingDirectory, "settings.json");
    public string CookiesPath => Path.Combine(WorkingDirectory, "cookies.json");
    public string LogPath => Path.Combine(WorkingDirectory, "log.txt");
    public string DumpPath => Path.Combine(WorkingDirectory, "dump.dat");
    public string LockPath => Path.Combine(WorkingDirectory, "lock.file");
    public string CachePath => Path.Combine(WorkingDirectory, "cache");

    public SettingsData Data { get; private set; }
    public LaunchArguments Args { get; }
    private bool _altered;

    public SettingsService(string workingDirectory, LaunchArguments args)
    {
        WorkingDirectory = workingDirectory;
        Args = args;
        Data = Load();
    }

    private SettingsData Load()
    {
        var newPath = SettingsPath + ".new";
        SettingsData? loaded = TryReadFile(newPath) ?? TryReadFile(SettingsPath);
        if (loaded is null)
            return new SettingsData();

        loaded.ConnectionQuality = Math.Clamp(loaded.ConnectionQuality, 1, 6);
        loaded.Priority ??= new List<string>();
        loaded.Exclude ??= new HashSet<string>(StringComparer.Ordinal);
        return loaded;
    }

    private static SettingsData? TryReadFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<SettingsData>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public void MarkAltered() => _altered = true;

    public void Save(bool force = false)
    {
        if (!_altered && !force) return;

        Directory.CreateDirectory(WorkingDirectory);
        var newPath = SettingsPath + ".new";
        var json = JsonSerializer.Serialize(Data, JsonOptions);
        File.WriteAllText(newPath, json);
        File.Move(newPath, SettingsPath, overwrite: true);
        _altered = false;
    }
}
