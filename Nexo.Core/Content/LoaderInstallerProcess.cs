using System.Diagnostics;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Diagnostics;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

internal sealed class LoaderInstallerProcess(LoaderType type, IProgress<OperationProgress>? progress, bool server = false)
{
    private readonly Queue<string> _tail = new(100);
    private int _step;
    private bool _complete;
    private bool _unsupported;

    internal static ProcessStartInfo Create(JavaRuntimeInfo java, string root, NetworkSettings? network = null)
    {
        var info = new ProcessStartInfo(java.ExecutablePath)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var args = info.ArgumentList;
        args.Add("-Djava.awt.headless=true");
        args.Add("-Dsun.net.client.defaultConnectTimeout=15000");
        args.Add("-Dsun.net.client.defaultReadTimeout=30000");
        if (network?.ProxyMode == ProxyMode.System) args.Add("-Djava.net.useSystemProxies=true");
        if (network?.ProxyMode == ProxyMode.Custom && MinecraftLauncherFactory.TryParseProxyUri(network.ProxyAddress, out var address))
        {
            if (address.Scheme.StartsWith("socks", StringComparison.Ordinal))
            {
                args.Add("-DsocksProxyHost=" + address.Host);
                args.Add("-DsocksProxyPort=" + address.Port);
            }
            else
            {
                args.Add("-Dhttp.proxyHost=" + address.Host);
                args.Add("-Dhttp.proxyPort=" + address.Port);
                args.Add("-Dhttps.proxyHost=" + address.Host);
                args.Add("-Dhttps.proxyPort=" + address.Port);
            }
        }
        return info;
    }

    internal static void AddBridge(ProcessStartInfo info, string bridge, string library, string? wrapper = null)
    {
        var args = info.ArgumentList;
        if (wrapper != null) args.Add("-Doolloo.jlw.tmpdir=" + Path.GetDirectoryName(wrapper));
        args.Add("-cp");
        args.Add(bridge + Path.PathSeparator + library);
        if (wrapper != null)
        {
            args.Add("-jar");
            args.Add(wrapper);
        }
        args.Add("nexo.install.LoaderBridge");
    }

    // Only the bridge can request a retry through the installer's CLI. A failed
    // processor, bad checksum or cancelled job must not be reported as a success.
    internal async Task<bool> RunAsync(ProcessStartInfo info, bool bridge, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("未找到 Java，无法执行加载器安装器。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var stdout = DrainAsync(process.StandardOutput, deadline.Token);
        var stderr = DrainAsync(process.StandardError, deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
            // Never make cancellation depend on an inherited pipe closing or an unresponsive installer.
            try
            {
                await Task.WhenAll(process.WaitForExitAsync(), stdout, stderr)
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{type} 安装器执行超时。{LastLines()}");
        }
        ct.ThrowIfCancellationRequested();
        if (bridge && _unsupported && process.ExitCode == 64) return false;
        if (process.ExitCode != 0 || bridge && !_complete)
            throw new InvalidOperationException($"{type} 安装器未成功完成（退出码 {process.ExitCode}）。{LastLines()}");
        return true;
    }

    internal async Task DrainAsync(TextReader reader, CancellationToken ct)
    {
        await foreach (var line in LogText.ReadLinesAsync(reader, maxLineLength: 4096, ct).ConfigureAwait(false))
        {
            var value = line.Trim();
            if (value.Length == 0) continue;
            lock (_tail)
            {
                if (value == "NEXO_INSTALL_OK") { _complete = true; continue; }
                if (value == "NEXO_INSTALL_UNSUPPORTED") { _unsupported = true; continue; }
                if (_tail.Count == 100) _tail.Dequeue();
                _tail.Enqueue(value);
                if (progress is null) continue;
                (int step, string label) = value switch
                {
                    "Extracting json" => (70, "提取启动配置"),
                    "Downloading libraries" => (80, "检查运行库"),
                    "File exists: Checksum validated." when _step is >= 80 and < 176 => (_step + 3, "校验运行库"),
                    "Building Processors" => (180, "准备安装步骤"),
                    "Task: DOWNLOAD_MOJMAPS" => (200, "准备客户端映射"),
                    "Task: MERGE_MAPPING" or "Task: MERGE_MAPPINGS" => (300, "合并映射"),
                    _ when value.StartsWith("Splitting:", StringComparison.Ordinal) => (350, "拆分客户端"),
                    "Parameter Annotations" => (400, "解析参数注解"),
                    "Processing Complete" or "log: null" => (500, "完成预处理"),
                    "Sorting" => (650, "整理类文件"),
                    "Remapping final jar" => (720, "应用客户端映射"),
                    "Remapping jar... 50%" => (760, "应用客户端映射 50%"),
                    "Remapping jar... 100%" => (810, "应用客户端映射 100%"),
                    "Injecting profile" => (910, "写入启动配置"),
                    _ => (0, "")
                };
                if (step <= _step) continue;
                _step = step;
                progress.Report(server
                    ? new("安装服务端", 66000 + 32 * step, 100000, $"{type} {label.Replace("客户端", "服务端")}")
                    : new("执行安装器", 94000 + 2 * step, 100000, $"{type} 正在{label}…"));
            }
        }
    }

    internal string LastLines()
    {
        lock (_tail)
        {
            var text = string.Join(Environment.NewLine, _tail.TakeLast(5));
            return text.Length <= 800 ? text : text[^800..];
        }
    }
}
