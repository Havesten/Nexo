using Microsoft.Win32;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    private static readonly Lock GpuPreferenceLock = new();

    // Only undo a preference written by this launcher, and only while it is still unchanged.
    internal static string? DesiredGpuPreference(string? current, bool enabled, string? original)
    {
        if (!enabled) return original is not null && current == DesiredGpuPreference(original, true, null) ? original : current;
        var entries = (current ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in entries)
        {
            var key = entry.Split('=', 2);
            if (!key[0].Trim().Equals("GpuPreference", StringComparison.OrdinalIgnoreCase)) continue;
            if (key.Length != 2 || key[1].Trim() != "0") return current;
            var index = Array.IndexOf(entries, entry);
            entries[index] = "GpuPreference=2";
            return string.Join(';', entries) + ";";
        }
        var prefix = string.IsNullOrEmpty(current) || current.EndsWith(';') ? current : current + ";";
        return prefix + "GpuPreference=2;";
    }

    private void ApplyGpuPreference(string executable, bool enabled)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134) || NexoPaths.IsIsolated
            || !Path.IsPathFullyQualified(executable) || !File.Exists(executable)) return;
        const string preferences = @"Software\Microsoft\DirectX\UserGpuPreferences";
        const string managed = @"Software\Nexo\JavaGpuPreferences";
        try
        {
            lock (GpuPreferenceLock)
            {
                using var values = Registry.CurrentUser.OpenSubKey(preferences);
                var value = values?.GetValue(executable, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value is not null && value is not string) return;
                var current = value as string;
                using var saved = Registry.CurrentUser.OpenSubKey(managed);
                var previous = saved?.GetValue(executable) as string;
                var desired = DesiredGpuPreference(current, enabled, previous);
                if (desired != current)
                {
                    if (enabled)
                    {
                        using var store = Registry.CurrentUser.CreateSubKey(managed);
                        store.SetValue(executable, current ?? "");
                    }
                    using var target = Registry.CurrentUser.CreateSubKey(preferences);
                    if (string.IsNullOrEmpty(desired)) target.DeleteValue(executable, false);
                    else target.SetValue(executable, desired);
                }
                if (!enabled && previous is not null)
                {
                    using var store = Registry.CurrentUser.OpenSubKey(managed, writable: true);
                    store?.DeleteValue(executable, false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            _diag.Record("WARN", "Launch", $"无法设置显卡偏好（{ex.GetType().Name}），将按系统设置启动。");
        }
    }
}
