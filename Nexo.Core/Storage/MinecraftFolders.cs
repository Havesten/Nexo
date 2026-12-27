using Nexo.Core.Contracts.Settings;

namespace Nexo.Core.Storage;

public sealed record MinecraftFolder(string Path, string? Alias = null)
{
    public string Name => Alias ?? DefaultName(Path);
    public static string DefaultName(string path)
    {
        var folder = new DirectoryInfo(path);
        if (folder.Name.Equals(".minecraft", StringComparison.OrdinalIgnoreCase) && folder.Parent is { Parent: not null } parent)
            return parent.Name;
        return folder.Name;
    }
}

/// <summary>Keep the selected directory independent from its position in the list.</summary>
internal static class MinecraftFolders
{
    internal static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    internal static List<MinecraftFolder> Read(DownloadSettings settings)
    {
        var selected = settings.DefaultMinecraftDirectory;
        var roots = (settings.AlternateMinecraftDirectories ?? []).Where(x => !string.IsNullOrWhiteSpace(x) &&
            !Comparer.Equals(x, selected)).Distinct(Comparer).ToList();
        if (!string.IsNullOrWhiteSpace(selected))
            roots.Insert(Math.Clamp(settings.ActiveFolderIndex, 0, roots.Count), selected);
        var aliases = settings.FolderAliases;
        var result = new List<MinecraftFolder>(roots.Count);
        foreach (var path in roots)
        {
            var alias = aliases?.GetValueOrDefault(path)?.Trim();
            result.Add(new(path, ValidName(alias) ? alias : null));
        }
        return result;
    }

    internal static bool ValidName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 30 && !value.Any(c => char.IsControl(c) || c is '>' or '|');

    internal static DownloadSettings Apply(DownloadSettings settings, List<MinecraftFolder> folders, string selected)
    {
        var index = folders.FindIndex(x => Comparer.Equals(x.Path, selected));
        if (index < 0) throw new InvalidOperationException("当前游戏目录已移除，请重新选择。");
        var aliases = folders.Where(x => ValidName(x.Alias)).ToDictionary(x => x.Path, x => x.Alias!, Comparer);
        return settings with
        {
            DefaultMinecraftDirectory = folders[index].Path,
            AlternateMinecraftDirectories = folders.Where((_, i) => i != index).Select(x => x.Path).ToArray(),
            ActiveFolderIndex = index,
            FolderAliases = aliases.Count == 0 ? null : aliases
        };
    }

    // A folder picked in Explorer may be a launcher directory, its .minecraft child,
    // or the versions folder itself. Do not guess between unrelated installations.
    internal static string Resolve(string raw, bool requireExisting = false)
    {
        static string Validate(string value) => value.IndexOfAny(['!', ';']) >= 0
            ? throw new ArgumentException("游戏目录路径中不能含有 ! 或 ;。") : value;
        var path = Validate(NexoPaths.NormalizeMinecraftRoot(raw));
        var root = new DirectoryInfo(path);
        if (root.Parent is null || File.Exists(path)) throw new ArgumentException("请选择一个游戏文件夹。");
        if (root.Exists && Comparer.Equals(root.Name, "versions") && root.Parent.Parent is not null &&
            !Directory.Exists(Path.Combine(path, "versions"))) return Validate(root.Parent.FullName);
        if (Directory.Exists(Path.Combine(path, "versions"))) return path;
        if (root.Exists && !Comparer.Equals(root.Name, ".minecraft"))
        {
            var nested = Path.Combine(path, ".minecraft");
            if (Directory.Exists(Path.Combine(nested, "versions"))) return nested;
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            var children = root.EnumerateDirectories("*", options).Take(513).ToArray();
            if (children.Length > 512) throw new IOException("此处包含大量子目录，请直接选择游戏目录。");
            var candidates = children.Where(d => Directory.Exists(Path.Combine(d.FullName, "versions"))).Take(2).ToArray();
            if (candidates.Length == 1) return Validate(candidates[0].FullName);
            if (candidates.Length > 1) throw new IOException("该文件夹内有多个游戏目录，请直接选择其中一个。");
        }
        if (requireExisting) throw new IOException("请拖入包含 versions 文件夹的游戏目录。");
        return path;
    }

    internal static void CheckRemoval(string path, DownloadSettings settings)
    {
        var folder = new DirectoryInfo(path);
        var all = Read(settings);
        if (folder.Parent is null || !folder.Exists || !all.Any(x => Comparer.Equals(x.Path, folder.FullName)))
            throw new IOException("游戏目录不存在或不在当前列表中。");
        static bool Contains(string parent, string child)
        {
            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar;
            return (Path.TrimEndingDirectorySeparator(Path.GetFullPath(child)) + Path.DirectorySeparatorChar)
                .StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        if (Contains(path, NexoPaths.DataRoot) || Contains(path, AppContext.BaseDirectory) ||
            all.Any(other => !Comparer.Equals(path, other.Path) && Contains(path, other.Path)) ||
            Enum.GetValues<Environment.SpecialFolder>().Select(Environment.GetFolderPath)
                .Any(system => !string.IsNullOrWhiteSpace(system) && Contains(path, system)))
            throw new IOException("此目录包含启动器、系统文件夹或其他游戏目录，只能从列表中移除。");
        if (new Uri(folder.FullName).IsUnc || new DriveInfo(folder.Root.FullName).DriveType != DriveType.Fixed ||
            !LauncherCleanup.SafePath(folder, folder.Root.FullName))
            throw new IOException("请在文件管理器中检查网络、可移动或链接目录。");
        foreach (var child in new[] { "versions", "assets", "libraries" })
        {
            var component = new DirectoryInfo(Path.Combine(path, child));
            if (!component.Exists || component.LinkTarget is not null)
                throw new IOException("此文件夹不符合游戏目录结构，只能从列表中移除。");
        }
        if (!Comparer.Equals(folder.Name, ".minecraft") &&
            !Directory.EnumerateDirectories(Path.Combine(path, "versions")).Any(version =>
                File.Exists(Path.Combine(version, Path.GetFileName(version) + ".json"))))
            throw new IOException("未找到可识别的游戏版本，请在文件管理器中检查该自定义目录。");
        if (Directory.EnumerateDirectories(path, ".nexo-install-*").Any() ||
            Directory.EnumerateDirectories(Path.Combine(path, "versions")).Any(d => File.Exists(Path.Combine(d, ".pclignore"))))
            throw new IOException("游戏正在安装或维护，请稍后再试。");
    }

    // Imported packs sometimes keep everything under the game root. Apply only
    // on first discovery, and never override explicit isolation or local saves.
    internal static bool IsSharedModpack(string versions)
    {
        try
        {
            var parent = Directory.GetParent(versions);
            if (parent is null) return false;
            var mods = new DirectoryInfo(Path.Combine(parent.FullName, "mods"));
            return mods.Exists && mods.LinkTarget is null &&
                mods.EnumerateFiles().Where(x => x.LinkTarget is null).Take(3).Count() == 3 &&
                Directory.EnumerateDirectories(versions).Take(4).Count() <= 3;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
