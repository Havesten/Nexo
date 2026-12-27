using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Storage;

namespace Nexo.Core.Content;

internal sealed record ShaderConfigFile(string Path, string DisplayName);

/// <summary>A snapshot of one pack. Only the known settings and language files are writable.</summary>
internal sealed class ShaderPackFiles
{
    private const int TextLimit = 512 * 1024, PackLimit = 128 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _pack;
    private readonly bool _directory;
    private readonly Dictionary<string, string?> _versions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _texts = new(StringComparer.OrdinalIgnoreCase);
    internal string OptionsName => Path.GetFileName(_pack) + ".txt";
    internal ShaderPreset[] Presets { get; }
    internal IReadOnlyList<ShaderConfigFile> ConfigurationFiles { get; }
    internal string? SelectedConfigurationPath { get; private set; }

    internal ShaderPackFiles(GameInstance game, InstanceResourceEntry item)
    {
        if (item.Kind != InstanceResourceKind.ShaderPack || item.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("请选择光影包。");
        _pack = InstanceContentService.ValidResourcePath(game, item);
        _directory = item.IsDirectory;
        if (new Uri(_pack).IsUnc || _directory != Directory.Exists(_pack) ||
            (!_directory && !item.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("请选择本地光影包。");

        ReadLocal(_pack + ".txt");
        if (_directory)
        {
            var shaders = Path.Combine(_pack, "shaders");
            GameTransfer.RequireRegularPath(shaders);
            if (!Directory.Exists(shaders)) throw new InvalidDataException("未找到 shaders 目录。");
            foreach (var path in EnumerateTextFiles(_pack)) ReadLocal(path);
        }
        else
        {
            LoadArchive();
        }

        var properties = _texts.Keys.Where(path => Path.GetFileName(path).Equals("shaders.properties", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path.Length).FirstOrDefault();
        Presets = ShaderPreset.Read(properties == null ? null : _texts[properties]);
        var configs = BuildConfigurationFiles();
        ConfigurationFiles = configs;
        if (configs.Count > 0) SelectConfiguration(configs[0].Path);
    }

    private void LoadArchive()
    {
        CheckFile(_pack);
        using var file = File.OpenRead(_pack);
        if (file.Length > PackLimit) throw new InvalidDataException("光影包超过 128 MB。");
        _versions[_pack] = Fingerprint(file);
        file.Position = 0;
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        if (zip.Entries.Count > 20000) throw new InvalidDataException("光影包文件过多。");
        var names = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (entry.Length > PackLimit - total || name.Contains('\\') || name.Contains(':') ||
                name.StartsWith('/') || name.Split('/').Any(part => part is "." or "..") ||
                !names.TryAdd(name, entry))
                throw new InvalidDataException("光影包过大或路径异常。");
            total += entry.Length;
        }

        var roots = names.Keys
            .Select(name => name.IndexOf("shaders/", StringComparison.OrdinalIgnoreCase) is var pos &&
                (pos == 0 || pos > 0 && name[pos - 1] == '/') ? name[..(pos + 8)] : null)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (roots.Length == 0) throw new InvalidDataException("未找到 shaders 目录。");
        var ranked = roots.Select(root => (Root: root, Count: names.Keys.Count(name =>
            name.StartsWith(root, StringComparison.OrdinalIgnoreCase) && IsConfigTextPath(name))))
            .OrderByDescending(item => item.Count).ThenBy(item => item.Root.Length).ToArray();
        if (ranked[0].Count == 0) throw new InvalidDataException("未找到光影配置文件。");
        if (ranked.Length > 1 && ranked[0].Count == ranked[1].Count)
            throw new InvalidDataException("光影包包含多个无法确定的 shaders 目录。");

        var root = ranked[0].Root;
        foreach (var name in names.Keys.Where(name => name.StartsWith(root, StringComparison.OrdinalIgnoreCase) && IsConfigTextPath(name)))
        {
            var entry = names[name];
            if (entry.Length > TextLimit) throw new InvalidDataException("配置文件过大。");
            using var stream = entry.Open();
            _texts[entry.FullName] = Decode(stream, (int)entry.Length);
        }
    }

    private static IEnumerable<string> EnumerateTextFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var count = 0;
        while (pending.Count > 0)
        {
            var folder = pending.Pop();
            foreach (var directory in Directory.EnumerateDirectories(folder))
            {
                var info = new DirectoryInfo(directory);
                if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint)) pending.Push(directory);
            }
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                if (++count > 20000) throw new InvalidDataException("光影包文件过多。");
                if (IsConfigTextPath(path)) yield return path;
            }
        }
    }

    private static bool IsConfigTextPath(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".lang", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".properties", StringComparison.OrdinalIgnoreCase);
    }

    private IReadOnlyList<ShaderConfigFile> BuildConfigurationFiles()
    {
        var options = _pack + ".txt";
        EnsureTextSlot(options);
        var result = new List<ShaderConfigFile>
        {
            new(options, OptionsName)
        };
        foreach (var path in _texts.Keys.Where(path => !string.Equals(path, options, StringComparison.OrdinalIgnoreCase)
                     && IsConfigTextPath(path)).OrderBy(path => path.Length).ThenBy(path => path, StringComparer.OrdinalIgnoreCase))
            result.Add(new(path, DisplayPath(path)));
        return result;
    }

    private string DisplayPath(string path) => _directory
        ? Path.GetRelativePath(_pack, path).Replace('\\', '/')
        : path.Replace('\\', '/');

    private void EnsureTextSlot(string path)
    {
        if (!_texts.ContainsKey(path)) _texts[path] = null;
        if (_directory || path.Equals(_pack + ".txt", StringComparison.OrdinalIgnoreCase)) _versions.TryAdd(path, null);
    }

    internal void SelectConfiguration(string path)
    {
        if (!ConfigurationFiles.Any(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("未找到配置文件。");
        SelectedConfigurationPath = path;
        EnsureTextSlot(path);
    }

    internal string ConfigurationText(string path) => _texts.GetValueOrDefault(path) ?? "";
    private bool IsArchiveEntry(string path) => !_directory &&
        !string.Equals(path, _pack + ".txt", StringComparison.OrdinalIgnoreCase);
    private string ConfigurationTarget(string path) => IsArchiveEntry(path) ? _pack : path;
    internal bool CanRestoreConfiguration(string path) => File.Exists(ConfigurationTarget(path) + ".nexo.bak");
    internal bool EditsArchiveConfiguration(string path) => IsArchiveEntry(path);

    internal void SaveConfiguration(string path, string text, CancellationToken ct)
    {
        if (!ConfigurationFiles.Any(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("未找到配置文件。");
        SavePath(path, text, ct);
    }

    internal void RestoreConfiguration(string path, CancellationToken ct)
    {
        if (!ConfigurationFiles.Any(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("未找到配置文件。");
        RestorePath(path, ct);
    }

    private static string Fingerprint(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));

    private static void CheckFile(string path)
    {
        GameTransfer.RequireRegularPath(Path.GetDirectoryName(path)!);
        var file = new FileInfo(path);
        if (file.LinkTarget != null || Directory.Exists(path) || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("无法编辑链接文件。");
    }

    private static string Decode(Stream input, int length)
    {
        var bytes = new byte[length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("配置文件长度异常。");
        var text = Utf8.GetString(bytes);
        if (text.Contains('\0')) throw new InvalidDataException("配置文件不是文本。");
        return text;
    }

    private void ReadLocal(string path)
    {
        CheckFile(path);
        _versions[path] = null;
        if (!File.Exists(path)) return;
        using var file = File.OpenRead(path);
        if (file.Length > TextLimit) throw new InvalidDataException("配置文件超过 512 KB。");
        _versions[path] = Fingerprint(file);
        file.Position = 0;
        _texts[path] = Decode(file, (int)file.Length);
    }

    private void CheckVersion(string path)
    {
        CheckFile(path);
        if (File.Exists(path))
        {
            using var file = File.OpenRead(path);
            if (file.Length <= (path == _pack ? PackLimit : TextLimit) &&
                _versions.TryGetValue(path, out var version) && Fingerprint(file) == version) return;
        }
        else if (_versions.TryGetValue(path, out var expected) && expected == null) return;
        throw new IOException("文件已更改，请重新打开光影包。");
    }

    private void SavePath(string path, string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Utf8.GetByteCount(text) > TextLimit || text.Contains('\0')) throw new InvalidDataException("配置内容无效或超过 512 KB。");
        var target = IsArchiveEntry(path) ? _pack : path;
        CheckVersion(target);
        var folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        var tmp = Path.Combine(folder, $".nexo-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                if (IsArchiveEntry(path))
                {
                    using (var input = File.OpenRead(_pack)) input.CopyTo(output);
                    output.Position = 0;
                    using var zip = new ZipArchive(output, ZipArchiveMode.Update, true);
                    string name = path.Replace('\\', '/');
                    zip.GetEntry(name)?.Delete();
                    using var entry = zip.CreateEntry(name).Open();
                    entry.Write(Utf8.GetBytes(text));
                }
                else output.Write(Utf8.GetBytes(text));
                output.Flush(true);
            }
            CheckVersion(target);
            CheckFile(target + ".nexo.bak");
            ct.ThrowIfCancellationRequested();
            if (_versions[target] == null) File.Move(tmp, target);
            else File.Replace(tmp, target, target + ".nexo.bak");
        }
        finally { File.Delete(tmp); }
    }

    private void RestorePath(string path, CancellationToken ct)
    {
        var target = IsArchiveEntry(path) ? _pack : path;
        var backup = target + ".nexo.bak";
        CheckFile(backup);
        CheckVersion(target);
        if (!File.Exists(backup) || new FileInfo(backup).Length > (target == _pack ? PackLimit : TextLimit))
            throw new IOException("备份不可用。");
        if (target == _pack)
        {
            using var archive = ZipFile.OpenRead(backup);
            if (archive.Entries.Count == 0) throw new InvalidDataException("备份无效。");
        }
        ct.ThrowIfCancellationRequested();
        File.Replace(backup, target, null);
    }
}
