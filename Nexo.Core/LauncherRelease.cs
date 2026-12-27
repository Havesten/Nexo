namespace Nexo.Core;

internal static class LauncherRelease
{
    internal static readonly string Version = typeof(LauncherRelease).Assembly.GetName().Version!.ToString(3);
    internal static readonly string UserAgent = "NexoOpen/" + Version;
}
