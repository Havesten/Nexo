using System.Security.Cryptography;
using System.Text;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Minecraft;

// Both editions use the same per-user namespace. A handle can be held across awaits and
// transferred to a running game. The OS drops it even when the launcher exits abnormally.
internal sealed class GamePathGuard : IDisposable
{
    private sealed class Owner(List<FileStream> handles)
    {
        internal readonly List<FileStream> Handles = handles;
        internal int Uses = 1;
    }

    private static readonly Dictionary<string, Owner> Active = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string Locks = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } appData
            ? appData : Path.GetTempPath(), "Nexo", "FileLocks");
    private string? _key;

    private GamePathGuard(string key) => _key = key;

    internal static string LockFile(string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();
        return Path.Combine(Locks, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))) + ".lock");
    }

    private static FileStream Open(string path, bool exclusive)
    {
        // Lock files are empty and outside the game folder. Never truncate, delete or
        // write through a path controlled by a game or pack.
        var name = LockFile(path);
        if (new FileInfo(name).LinkTarget != null) throw new IOException("目录锁无效。");
        return new FileStream(name, FileMode.OpenOrCreate, FileAccess.Read, exclusive ? FileShare.None : FileShare.Read, 1);
    }

    internal static string SharedContentPath(string root) => Path.Combine(root, ".nexo-shared-content");

    internal static GamePathGuard ForContent(GameInstance game) =>
        Acquire(game.SharedDirectory == null ? game.Directory : SharedContentPath(game.GameDirectory));

    internal static GamePathGuard Acquire(string path, bool removing = false)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var folder = new DirectoryInfo(full);
        if (!removing)
        {
            for (var dir = folder; dir.Parent != null; dir = dir.Parent)
                if (dir.Parent.Name.Equals("versions", StringComparison.OrdinalIgnoreCase))
                { folder = dir; break; }
        }
        var key = folder.FullName;
        lock (Active)
        {
            // The in-process queue owns individual files. Its workers share a single
            // version lease, while a different launcher cannot modify this version.
            if (Active.TryGetValue(key, out var owner))
            {
                if (removing) throw new IOException("游戏目录正在使用。");
                owner.Uses++;
                return new(key);
            }
            Directory.CreateDirectory(Locks);
            var handles = new List<FileStream>();
            try
            {
                for (var parent = folder.Parent; parent != null; parent = parent.Parent)
                    handles.Add(Open(parent.FullName, false));
                handles.Add(Open(key, true));
                Active.Add(key, new(handles));
                return new(key);
            }
            catch (Exception ex)
            {
                foreach (var handle in handles) handle.Dispose();
                if (ex is IOException && (ex.HResult & 0xffff) is 32 or 33)
                    throw new IOException("另一启动器正在使用此游戏目录或版本。", ex);
                throw;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _key, null) is not { } key) return;
        lock (Active)
        {
            var owner = Active[key];
            if (--owner.Uses != 0) return;
            Active.Remove(key);
            foreach (var handle in owner.Handles) handle.Dispose();
        }
    }
}
