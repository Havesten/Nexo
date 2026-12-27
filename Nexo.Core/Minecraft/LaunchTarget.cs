namespace Nexo.Core.Minecraft;

/// <summary>Stable shortcut payload. The leading slash cannot collide with a Windows version folder.</summary>
internal readonly record struct LaunchTarget(Guid InstanceId, Guid? AccountId = null)
{
    public override string ToString() => AccountId is { } account
        ? $"/id/{InstanceId:N}/{account:N}" : $"/id/{InstanceId:N}";

    public static bool TryParse(string value, out LaunchTarget target)
    {
        target = default;
        var parts = value.Split('/');
        if (parts.Length is not (3 or 4) || parts[0] != "" || parts[1] != "id" ||
            !Guid.TryParseExact(parts[2], "N", out var instance) || instance == Guid.Empty) return false;
        Guid? account = null;
        if (parts.Length == 4)
        {
            if (!Guid.TryParseExact(parts[3], "N", out var id) || id == Guid.Empty) return false;
            account = id;
        }
        target = new(instance, account);
        return true;
    }

    internal string BuildScript(string exe)
    {
        if (!Path.IsPathFullyQualified(exe) || exe.IndexOfAny(['\r', '\n', '"']) >= 0)
            throw new InvalidDataException("无法定位启动器。");
        return "@echo off\r\nsetlocal DisableDelayedExpansion\r\nchcp 65001 >nul\r\n" +
            $"\"{exe.Replace("%", "%%")}\" --launch {this}\r\n";
    }
}
