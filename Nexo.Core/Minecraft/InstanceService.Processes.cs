using System.Collections.Concurrent;
using System.Diagnostics;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Diagnostics;

namespace Nexo.Core.Minecraft;

public sealed partial class InstanceService
{
    private readonly ConcurrentDictionary<Guid, RunningGame> _running = new();
    private readonly ConcurrentDictionary<Guid, (GameProcessInfo Info, string LogTail, string GameDir)> _history = new();
    private readonly ConcurrentQueue<Guid> _historyOrder = new();

    internal sealed class GameStartupLog
    {
        private readonly Queue<string> _tail = new();
        private int _characters;
        private int _stage;
        public bool ReportedCrash { get; private set; }
        public bool ReportedRestart { get; private set; }
        public string Tail { get { lock (_tail) return string.Join('\n', _tail); } }

        public int Observe(string line)
        {
            lock (_tail)
            {
                if (line.Length > 32 * 1024) line = line[^32768..];
                _tail.Enqueue(line);
                _characters += line.Length;
                while (_tail.Count > 500 || _characters > 128 * 1024)
                    _characters -= _tail.Dequeue().Length;
                if (line.Contains("[CHAT]", StringComparison.OrdinalIgnoreCase)) return 0;
                if (line.Contains("Crash report saved to", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("This crash report has been saved to:", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Could not save crash report to", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("/ERROR]: Unable to launch", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("the game will display an error screen and halt", StringComparison.OrdinalIgnoreCase))
                    ReportedCrash = true;
                else if (line.Contains("Someone is closing me!", StringComparison.Ordinal)
                    || line.Contains("Restarting Minecraft with command", StringComparison.Ordinal))
                    ReportedRestart = true;
                if (_stage >= 5) return 0;

                var next = line.Contains("Created", StringComparison.OrdinalIgnoreCase) &&
                    (line.Contains("textures-atlas", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("textures/atlas/", StringComparison.OrdinalIgnoreCase))
                    || line.Contains("Found animation info", StringComparison.Ordinal) ? 5 :
                    line.Contains("OpenAL initialized", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Starting up SoundSystem", StringComparison.Ordinal)
                    || line.Contains("Sound engine started", StringComparison.OrdinalIgnoreCase) ? 4 :
                    line.Contains("lwjgl version", StringComparison.OrdinalIgnoreCase) ? 3 :
                    line.Contains("Setting user:", StringComparison.Ordinal) ? 2 : 1;
                if (next <= _stage) return 0;
                _stage = next;
                return next;
            }
        }

        public GameProcessState EndState(int code, bool ready, bool stopped) =>
            stopped ? GameProcessState.Cancelled :
            ReportedCrash || !ReportedRestart && (!ready || code != 0) ? GameProcessState.Crashed :
            GameProcessState.Exited;
    }

    private sealed class RunningGame(Process process, GameProcessInfo info, string name, string directory,
        IProgress<OperationProgress>? progress)
    {
        private readonly object _gate = new();
        public Process Process { get; } = process;
        public GameProcessInfo Info { get; } = info;
        public GameLogSession Session { get; } = new(info.SessionId, info.InstanceId, name, process.Id,
            info.StartedAt, File.Exists(JstackPath(process.StartInfo.FileName)));
        public string Directory { get; } = directory;
        public GameStartupLog Log { get; } = new();
        public TaskCompletionSource<GameProcessInfo> Startup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IProgress<OperationProgress>? _progress = progress;
        private bool _stopping;
        private bool _ended;

        public void Update(InstanceService owner, int stage)
        {
            if (stage <= 0 || Startup.Task.IsCompleted) return;
            lock (_gate)
            {
                if (_stopping || _ended || Startup.Task.IsCompleted || Process.HasExited) return;
                if (stage < 4)
                {
                    _progress?.Report(new("Starting", 92 + stage * 2, 100, stage switch
                    {
                        1 => "游戏已开始输出日志…",
                        2 => "正在加载玩家信息…",
                        _ => "正在初始化图形窗口…"
                    }));
                    return;
                }
                _progress = null;
                owner._processEvents.Writer.TryWrite(Info);
                Startup.TrySetResult(Info);
            }
        }

        public void RequestStop()
        {
            lock (_gate)
            {
                if (_stopping || _ended || Finished.Task.IsCompleted)
                    return;
                try
                {
                    if (Process.HasExited) return;
                    _stopping = true;
                    Process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) { }
                catch
                {
                    _stopping = false;
                    throw;
                }
            }
        }

        public GameProcessInfo FinalizeState(int code)
        {
            lock (_gate)
            {
                _ended = true;
                var state = Log.EndState(code, Startup.Task.IsCompletedSuccessfully, _stopping);
                _progress = null;
                return Info with
                {
                    ExitCode = code, State = state,
                    Message = state switch
                    {
                        GameProcessState.Cancelled => "游戏已中止",
                        GameProcessState.Exited => "游戏已正常退出",
                        _ => $"游戏异常退出 (ExitCode={code})"
                    }
                };
            }
        }
    }

    private async Task WatchGameAsync(RunningGame game, IDisposable activeLease)
    {
        var process = game.Process;
        var id = game.Info.SessionId;
        using var drain = new CancellationTokenSource();
        async Task PumpAsync(StreamReader reader, bool error)
        {
            try
            {
                await foreach (var outputLine in LogText.ReadLinesAsync(reader, ct: drain.Token).ConfigureAwait(false))
                {
                    var line = error ? "[ERR] " + outputLine : outputLine;
                    _gameLogs.Writer.TryWrite(new(game.Session, line));
                    game.Update(this, game.Log.Observe(line));
                }
            }
            catch (OperationCanceledException) when (drain.IsCancellationRequested) { }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                _diag.Record("WARN", "Game", $"读取游戏输出已中断：{e.Message}");
            }
        }

        var output = PumpAsync(process.StandardOutput, false);
        var errors = PumpAsync(process.StandardError, true);
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            // Child programs can inherit the output handles and keep them open after the game exits.
            try { await Task.WhenAll(output, errors).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { await drain.CancelAsync().ConfigureAwait(false); }
            var result = game.FinalizeState(process.ExitCode);
            _history[id] = (result, game.Log.Tail, game.Directory);
            _historyOrder.Enqueue(id);
            while (_historyOrder.Count > 12 && _historyOrder.TryDequeue(out var oldId)) _history.TryRemove(oldId, out _);
            var elapsed = DateTimeOffset.Now - result.StartedAt;
            if (elapsed > TimeSpan.Zero)
            {
                try
                {
                    await MutateAsync(result.InstanceId, x => x with { TotalPlayTime = x.TotalPlayTime + elapsed }, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) { _diag.Record("WARN", "Game", $"无法记录游玩时长：{ex.Message}"); }
            }

            // Refreshes triggered by an exit must see the final play time and an unlocked version.
            activeLease.Dispose();
            _running.TryRemove(id, out _);
            _processEvents.Writer.TryWrite(result);
            _gameLogs.Writer.TryWrite(new(game.Session, $"[Nexo] {result.Message}", Finished: true));
            game.Startup.TrySetResult(result);
        }
        catch (Exception ex)
        {
            game.Startup.TrySetException(ex);
            _diag.Record("WARN", "Game", $"无法完整记录游戏退出信息：{ex.Message}");
        }
        finally
        {
            await drain.CancelAsync().ConfigureAwait(false);
            activeLease.Dispose();
            _running.TryRemove(id, out _);
            game.Finished.TrySetResult();
            process.Dispose();
        }
    }

    public async Task StopAsync(Guid sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_running.TryGetValue(sessionId, out var game)) return;
        game.RequestStop();
        await game.Finished.Task.WaitAsync(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
    }
}
