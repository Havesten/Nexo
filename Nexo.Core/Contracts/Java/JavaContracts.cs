using System.Collections.Immutable;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Contracts.Java;

public sealed record JavaRuntimeInfo(
    string ExecutablePath,
    string Version,
    int MajorVersion,
    string Vendor,
    string Architecture,
    bool IsPreferred,
    bool IsManaged = false)
{
    public bool IsEnabled { get; init; } = true;
    public bool IsJdk { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName => $"Java {(MajorVersion > 0 ? MajorVersion.ToString() : Version)} {Vendor} ({Version}, {Architecture})";
}

public sealed record JavaInstallOption(
    int MajorVersion,
    string DisplayName,
    string CompatibilityHint,
    string DownloadUrl);

public sealed class JavaRuntimeRequiredException(string message, int majorVersion, bool needsDownload)
    : InvalidOperationException(message)
{
    public int MajorVersion { get; } = majorVersion;
    public bool NeedsDownload { get; } = needsDownload;
}

public delegate Task<bool> JavaInstallerPrompt(JavaRuntimeRequiredException requirement, CancellationToken ct);

public sealed class JavaInstallDeclinedException() : OperationCanceledException("已取消安装 Java。");

public interface IJavaManagerService
{
    Task<ImmutableArray<JavaRuntimeInfo>> ScanAsync(bool forceRescan = false, CancellationToken ct = default);
    Task SetEnabledAsync(string executablePath, bool enabled, CancellationToken ct = default);
    Task SetPreferredAsync(string executablePath, CancellationToken ct = default);
    Task<JavaRuntimeInfo> ImportAsync(string executablePath, CancellationToken ct = default);
    Task RemoveAsync(string executablePath, CancellationToken ct = default);
    ImmutableArray<JavaInstallOption> GetInstallOptions();
    Task<JavaRuntimeInfo> InstallManagedAsync(int majorVersion, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<JavaRuntimeInfo?> ResolveBestForMinecraftAsync(string mcVersion, string? overridePath = null, CancellationToken ct = default);
    Task<JavaRuntimeInfo?> ResolveBestForInstanceAsync(
        string mcVersion,
        ImmutableArray<LoaderInfo> loaders,
        string? overridePath = null,
        CancellationToken ct = default)
        => ResolveBestForMinecraftAsync(mcVersion, overridePath, ct);
}
