using System.Security.Cryptography;
using System.Text;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

internal sealed partial class GameKeyBindings
{
    internal sealed record CopyTarget(string File, string Name, string Version, bool Legacy, bool Shared = false)
    {
        public string Path => File;
        public string Title => string.IsNullOrWhiteSpace(Version) ? Name : $"{Name}（{Version}）";
    }

    private static bool IsLegacy(string version) => version.StartsWith("a1.", StringComparison.Ordinal) ||
        version.StartsWith("b1.", StringComparison.Ordinal) || version.StartsWith("1.", StringComparison.Ordinal) &&
        int.TryParse(version.Split('.')[1], out var minor) && minor < 13;

    internal CopyTarget[] Targets(IEnumerable<GameInstance> instances) => instances
        .GroupBy(i => Path.GetFullPath(Path.Combine(i.GameDirectory, "options.txt")), StringComparer.OrdinalIgnoreCase)
        .Where(g => !string.Equals(g.Key, Path.GetFullPath(_file), StringComparison.OrdinalIgnoreCase))
        .Select(g =>
        {
            var first = g.First();
            var name = first.SharedDirectory == null ? first.Name : $"{MinecraftFolder.DefaultName(first.GameDirectory)} 的共享设置";
            return new CopyTarget(g.Key, name, string.Join(" / ", g.Select(x => x.GameVersion).Distinct()),
                IsLegacy(first.GameVersion), first.SharedDirectory != null);
        }).ToArray();

    private static void RequireBackupPath(string file)
    {
        var backup = new FileInfo(file + ".nexo.bak");
        if (backup.LinkTarget is not null || Directory.Exists(backup.FullName) ||
            backup.Exists && (backup.IsReadOnly || backup.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("按键备份文件不可写。");
    }

    private byte[] MergeKeys(GameKeyBindings source, CopyTarget target)
    {
        var lines = _lines.ToList();
        bool crlf = Array.Exists(_lines, s => s.EndsWith('\r'));
        var trailingNewline = lines.Count > 0 && lines[^1] == "";
        if (trailingNewline) lines.RemoveAt(lines.Count - 1);
        var legacy = _bindings.Count == 0 ? target.Legacy : _bindings[0].Legacy;
        var modifiers = _bindings.Any(x => x.Suffixed);
        var existing = _bindings.ToLookup(x => x.Id);
        foreach (var binding in source.Bindings.GroupBy(x => x.Id).Select(g => g.Last()))
        {
            var combo = binding.Modifier is "" or "NONE" || binding.Key == Unbound ? "NONE" : binding.Modifier;
            foreach (var entry in existing[binding.Id].DefaultIfEmpty())
            {
                var old = entry?.Legacy ?? legacy;
                var suffix = (entry?.Suffixed ?? modifiers) || modifiers && combo != "NONE";
                var key = binding.Key;
                if (old && Codes.TryGetValue(key, out var code)) key = code.ToString(System.Globalization.CultureInfo.InvariantCulture);
                else if (old != binding.Legacy && (old || !Codes.ContainsKey(key))) throw Incompatible();
                if (combo != "NONE" && !suffix) throw Incompatible();
                var value = $"key_{binding.Id}:{key}" + (suffix ? ":" + combo : "");
                if (entry is not null)
                {
                    var previous = lines[entry.Line];
                    lines[entry.Line] = (previous.StartsWith('\uFEFF') ? "\uFEFF" : "") + value +
                        (previous.EndsWith('\r') ? "\r" : "");
                }
                else
                {
                    if (crlf && lines.Count > 0 && !lines[^1].EndsWith('\r')) lines[^1] += "\r";
                    lines.Add(value);
                }
            }
            InvalidDataException Incompatible() => new($"{target.Name} 不支持 {binding.Title}（{binding.Label}）。");
        }
        if (trailingNewline)
        {
            if (crlf && lines.Count > 0 && !lines[^1].EndsWith('\r')) lines[^1] += "\r";
            lines.Add("");
        }
        var result = Encoding.UTF8.GetBytes(string.Join('\n', lines));
        if (result.Length > 4 * 1024 * 1024) throw new InvalidDataException("按键设置文件过大。");
        return result;
    }

    private sealed record Write(string File, string Stage, byte[]? OriginalHash);

    // Check compatibility and stage every file before the first replacement. Only key_* entries
    // are copied. Other game settings and the previous target files remain available.
    internal Task<int> CopyToAsync(IEnumerable<CopyTarget> targets, CancellationToken ct) => Task.Run(async () =>
    {
        ct.ThrowIfCancellationRequested();
        if (Bindings.Count == 0) throw new InvalidOperationException("没有可复制的按键。");
        if (!_original.AsSpan().SequenceEqual(Read(_file))) throw new IOException("游戏已修改按键设置，请重新打开。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(_file) };
        var pending = new List<Write>();
        var reservations = new List<IDisposable>();
        int copied = 0;
        try
        {
            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                var path = Path.GetFullPath(target.File);
                if (!seen.Add(path)) continue;
                if (!Path.GetFileName(path).Equals("options.txt", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("目标设置文件无效。");
                var dir = Path.GetDirectoryName(path)!;
                GameTransfer.RequireRegularPath(dir);
                if (!Directory.Exists(dir)) throw new DirectoryNotFoundException(dir);
                // Match the launch reservation. Locking the whole shared root also
                // blocks isolated versions selected in the same copy operation.
                reservations.Add(GameInstallWorkspace.ReservePath(target.Shared ? GamePathGuard.SharedContentPath(dir) : dir));
                var file = new FileInfo(path);
                if (file.LinkTarget is not null || Directory.Exists(path) || file.Exists && file.IsReadOnly)
                    throw new IOException($"无法写入 {target.Name} 的按键设置。");
                var old = file.Exists ? Read(path) : null;
                if (old is not null)
                {
                    RequireBackupPath(path);
                    using var access = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                }
                var bytes = new GameKeyBindings(path, old ?? []).MergeKeys(this, target);
                if (old is not null && old.AsSpan().SequenceEqual(bytes)) continue;
                var part = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                pending.Add(new(path, part, old is null ? null : SHA256.HashData(old)));
                await using var stream = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            foreach (var write in pending)
            {
                GameTransfer.RequireRegularPath(Path.GetDirectoryName(write.File)!);
                if (write.OriginalHash is null) File.Move(write.Stage, write.File);
                else
                {
                    if (!SHA256.HashData(Read(write.File)).AsSpan().SequenceEqual(write.OriginalHash))
                        throw new IOException("目标按键设置已变化。");
                    RequireBackupPath(write.File);
                    File.Replace(write.Stage, write.File, write.File + ".nexo.bak");
                }
                copied++;
            }
            return copied;
        }
        catch (Exception ex) when (copied > 0)
        {
            throw new IOException($"已复制到 {copied} 个位置，其余未完成。{ex.Message}", ex);
        }
        finally
        {
            foreach (var item in reservations) item.Dispose();
            foreach (var item in pending)
                try { File.Delete(item.Stage); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }, ct);
}
