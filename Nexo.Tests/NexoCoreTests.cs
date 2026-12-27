using System.Collections.Immutable;
using Nexo.Core.Accounts;
using Nexo.Core.Configuration;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Diagnostics;
using Nexo.Core.Java;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;
using Nexo.Core.Contracts.Downloads;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _prevDataRoot;
    private readonly string? _previousClientId = Environment.GetEnvironmentVariable("NEXO_MS_CLIENT_ID");

    public NexoCoreTests()
    {
        Environment.SetEnvironmentVariable("NEXO_MS_CLIENT_ID", "00000000-0000-4000-8000-000000000001");
        _prevDataRoot = NexoPaths.DataRoot;
        _tempRoot = Path.Combine(Path.GetTempPath(), "nexo-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        NexoPaths.DataRoot = _tempRoot;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("NEXO_MS_CLIENT_ID", _previousClientId);
        NexoPaths.DataRoot = _prevDataRoot;
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void GameCoreInstallKey_DistinguishesLoadersAndNormalizesCase()
    {
        var vanilla = GameCoreInstallKey.Create("1.21.4", null);
        var forge = GameCoreInstallKey.Create("1.21.4", "Forge");
        var vanillaWithCaseVariation = GameCoreInstallKey.Create(" 1.21.4 ", "vanilla");

        Assert.NotEqual(vanilla, forge);
        Assert.Equal(vanilla, vanillaWithCaseVariation);
    }

    [Fact]
    public void DownloadTaskProgress_OnlyOffersRetryForFailedOrCancelledTasks()
    {
        var active = new DownloadTaskProgress(Guid.NewGuid(), "active", "下载中", 1, 10, 1, false, false);
        var completed = new DownloadTaskProgress(Guid.NewGuid(), "done", "完成", 10, 10, 0, true, false);
        var failed = new DownloadTaskProgress(Guid.NewGuid(), "failed", "失败", 0, 10, 0, false, true);
        var cancelled = new DownloadTaskProgress(Guid.NewGuid(), "cancelled", "取消", 0, 10, 0, false, false, IsCancelled: true);

        Assert.False(active.CanRetry);
        Assert.False(completed.CanRetry);
        Assert.True(failed.CanRetry);
        Assert.True(cancelled.CanRetry);
    }

    private sealed class RecordingHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<Uri?> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri);
            return send(request, cancellationToken);
        }
    }

    private sealed class BlockingGameCoreInstallService(TaskCompletionSource entered) : IGameCoreInstallService
    {
        public Task<ImmutableArray<LoaderInfo>> InstallAsync(
            string gameVersion, LoaderType loaderType, Action<int, int>? fileProgress = null,
            IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
            => InstallAsync(gameVersion, loaderType, null, null, progress, null, null, ct);

        public async Task<ImmutableArray<LoaderInfo>> InstallAsync(
            string gameVersion, LoaderType loaderType, string? loaderVersion,
            Action<int, int, string?>? fileProgress = null, IProgress<OperationProgress>? progress = null,
            Func<CancellationToken, Task>? waitIfPaused = null, Action<long>? onBytesReceived = null,
            CancellationToken ct = default)
        {
            entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return [new LoaderInfo(LoaderType.Vanilla, gameVersion)];
        }
    }

    private static InstanceService CreateTestInstanceService(IGlobalSettingsService settings, HttpClient http)
    {
        var java = new JavaManagerService(http);
        return new InstanceService(
            new VersionSetupService(), settings, java, new GameAuthenticationService(), new DiagnosticsService());
    }

    private static string WriteTestProfile(string name, string json, string? root = null)
    {
        var dir = Path.Combine(root ?? NexoPaths.DefaultMinecraftDirectory, "versions", name);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    private sealed class CaptureOperationProgress : IProgress<OperationProgress>
    {
        internal readonly List<OperationProgress> Items = [];
        public void Report(OperationProgress value) => Items.Add(value);
    }

    private sealed class ExportProgress(Action<OperationProgress> onReport) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => onReport(value);
    }

}
