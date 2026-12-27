using System.Text.Json;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private sealed record Suspect(string Path, string Name, long Size, DateTime Written);
    private sealed record Trial(string Root, Suspect[] Original, int[][] Groups, int Round)
    {
        internal int Split => (Groups.Length + 1) / 2;
        internal string Summary => Groups.Length == 1
            ? "可疑模组：" + string.Join("、", Groups[0].Select(i => Original[i].Name))
            : $"第 {Round} 轮已启用 {Groups.Take(Split).Sum(g => g.Length)} 项，请启动测试";
    }

    private static Trial StartTrial(GameInstance game, ModEntry[] enabled)
    {
        var index = enabled.Select((m, i) => (m.FilePath, i)).ToDictionary(x => x.FilePath, x => x.i, FileNames);
        var parent = Enumerable.Range(0, enabled.Length).ToArray();
        int Root(int n)
        {
            while (parent[n] != n) n = parent[n] = parent[parent[n]];
            return n;
        }
        for (int i = 0; i < enabled.Length; i++)
            foreach (var dep in enabled[i].Dependencies.Where(d => d.Dependency.IsRequired))
                foreach (var path in dep.ActiveProviderPaths)
                    if (index.TryGetValue(path, out var other)) parent[Root(i)] = Root(other);
        var groups = Enumerable.Range(0, enabled.Length).GroupBy(Root).Select(g => g.ToArray()).ToArray();
        if (groups.Length < 2) throw new InvalidOperationException("当前模组无法按依赖拆分。");
        return new(game.GameDirectory, [.. enabled.Select(m => new Suspect(m.FilePath, m.DisplayName, m.SizeBytes, m.ModifiedUtc))], groups, 1);
    }

    internal static void RequireNoModTrial(GameInstance game)
    {
        if (LauncherStore.Exists(ContentRecord(game, "trial")))
            throw new IOException("请先结束模组排查。");
        if (game.SharedDirectory != null && LauncherStore.ModTrials().Any(json =>
            FileNames.Equals(JsonSerializer.Deserialize<Trial>(json)?.Root, game.GameDirectory)))
            throw new IOException("共享目录正在排查模组，请先在原版本结束排查。");
    }

    internal static (string Status, bool Testing) TrialState(Guid id)
    {
        var record = Path.Combine(NexoPaths.DataRoot, "maintenance", id.ToString("N"), "trial");
        if (LauncherStore.Read(record) is not { } json || JsonSerializer.Deserialize<Trial>(json) is not { } trial)
            return ("", false);
        return (trial.Summary, trial.Groups.Length > 1);
    }

    internal async Task<string> BisectAsync(Guid id, string operation, CancellationToken ct)
    {
        var game = await RequireInstanceAsync(id, ct).ConfigureAwait(false);
        using var guard = await _instances.BeginMaintenanceAsync(game, ct).ConfigureAwait(false);
        using var lease = GameInstallWorkspace.ReservePath(game.Directory);
        var key = ContentRecord(game, "trial");
        var skipped = 0;
        var previous = LauncherStore.Read(key);
        Trial next;
        if (previous == null)
        {
            if (operation != "start") throw new InvalidOperationException("请先开始排查。");
            RequireNoModTrial(game);
            var list = await GetModsAsync(id, ct).ConfigureAwait(false);
            next = StartTrial(game, [.. list.Where(m => m.IsEnabled)]);
        }
        else
        {
            var trial = JsonSerializer.Deserialize<Trial>(previous) ?? throw new InvalidDataException("排查记录无效。");
            if (!FileNames.Equals(trial.Root, game.GameDirectory)) throw new IOException("请先恢复原隔离设置。");
            next = operation switch
            {
                "end" => trial,
                "crash" when trial.Groups.Length > 1 => trial with { Groups = trial.Groups[..trial.Split], Round = trial.Round + 1 },
                "pass" when trial.Groups.Length > 1 => trial with { Groups = trial.Groups[trial.Split..], Round = trial.Round + 1 },
                _ => throw new InvalidOperationException("请先结束当前排查。")
            };
        }
        var keep = next.Groups.Take(next.Split).SelectMany(g => g).ToHashSet();
        var changes = new List<(string Source, string Target)>();
        for (var i = 0; i < next.Original.Length; i++)
        {
            var mod = next.Original[i];
            var normal = ValidModPath(game, mod.Path);
            GameTransfer.RequireRegularPath(Path.GetDirectoryName(normal)!);
            var disabled = ValidModPath(game, normal + ".disabled");
            var active = File.Exists(normal);
            var file = new FileInfo(active ? normal : disabled);
            if (active == File.Exists(disabled) || file.Length != mod.Size || file.LastWriteTimeUtc != mod.Written)
            {
                if (operation == "end") { skipped++; continue; }
                throw new IOException($"文件发生变化，请检查 {mod.Name}。");
            }
            if (active != (operation == "end" || keep.Contains(i)))
                changes.Add((file.FullName, active ? disabled : normal));
        }
        var applied = new Stack<(string Source, string Target)>();
        var json = JsonSerializer.Serialize(next);
        if (previous == null) LauncherStore.Write(key, json);
        try
        {
            foreach (var change in changes)
            {
                ct.ThrowIfCancellationRequested();
                File.Move(change.Source, change.Target);
                applied.Push(change);
            }
            if (operation == "end") LauncherStore.Delete(key);
            else LauncherStore.Write(key, json);
        }
        catch
        {
            while (applied.TryPop(out var change)) File.Move(change.Target, change.Source);
            if (previous == null) LauncherStore.Delete(key);
            throw;
        }
        if (skipped > 0) return $"已恢复其余模组，跳过 {skipped} 个变更文件";
        return operation == "end" ? "已恢复原启用状态" : next.Summary;
    }
}
