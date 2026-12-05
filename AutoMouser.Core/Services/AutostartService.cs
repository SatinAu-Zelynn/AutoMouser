using Microsoft.Win32;
using Windows.ApplicationModel;

namespace AutoMouser.Core.Services;

public static class AutostartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "AutoMouser";
    private const string StartupTaskId = "AutoMouserStartup";

    private static bool IsPackaged()
    {
        try
        {
            _ = Package.Current.Id;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> IsEnabledAsync()
    {
        if (IsPackaged())
        {
            try
            {
                var task = await StartupTask.GetAsync(StartupTaskId);
                return task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
            }
            catch
            {
                return false;
            }
        }
        return IsEnabled();
    }

    public static bool IsEnabled()
    {
        if (IsPackaged())
            return false;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(AppValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled, bool startInTray)
    {
        if (IsPackaged())
        {
            _ = SetPackagedStartupAsync(enabled);
            return;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;

            if (!enabled)
            {
                key.DeleteValue(AppValueName, throwOnMissingValue: false);
                return;
            }

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return;

            var cmd = startInTray ? $"\"{exePath}\" --tray" : $"\"{exePath}\"";
            key.SetValue(AppValueName, cmd, RegistryValueKind.String);
        }
        catch { }
    }

    private static async Task SetPackagedStartupAsync(bool enabled)
    {
        try
        {
            var task = await StartupTask.GetAsync(StartupTaskId);
            if (enabled)
            {
                if (task.State == StartupTaskState.Disabled)
                    await task.RequestEnableAsync();
            }
            else
            {
                if (task.State == StartupTaskState.Enabled)
                    task.Disable();
            }
        }
        catch { }
    }
}
