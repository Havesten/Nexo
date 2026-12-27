namespace Nexo.Core.Storage;

public static class NexoPaths
{
    private static readonly string DefaultAppDataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Nexo.Open");

    private static string _dataRoot = DefaultAppDataRoot;
    public static string DataRoot
    {
        get => _dataRoot;
        set
        {
            LauncherStore.Close();
            _dataRoot = value;
        }
    }
    public static string LauncherDirectory => IsIsolated ? DataRoot : AppContext.BaseDirectory;
    public static string DatabaseFile => Path.Combine(LauncherDirectory, "Nexo.Open.db");
    public static string DatabaseKeyFile => DatabaseFile + ".key";
    public static string SelectionFile(string root) => Path.Combine(SetupsDirectory,
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(root.ToUpperInvariant()))) + ".selection");
    public static bool IsIsolated => !string.Equals(DataRoot, DefaultAppDataRoot, StringComparison.OrdinalIgnoreCase);

    public static string ConfigureDataRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return InstanceSuffix(LauncherDirectory);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("独立数据目录必须为绝对路径。", nameof(root));
        DataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return InstanceSuffix(LauncherDirectory);
    }

    private static string InstanceSuffix(string directory)
    {
        var name = System.Text.Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(directory).ToUpperInvariant());
        return "_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(name))[..20];
    }

    public static string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public static string InstancesFile => Path.Combine(DataRoot, "instances.json");
    public static string SetupsDirectory => Path.Combine(DataRoot, "setups");
    public static string AccountsFile => Path.Combine(DataRoot, "game-accounts.json");
    public static string JavaRegistryFile => Path.Combine(DataRoot, "java-runtimes.json");
    public static string ManagedRuntimesDirectory => Path.Combine(DataRoot, "runtimes");
    public static string CacheDirectory => Path.Combine(DataRoot, "cache");
    public static string LogsDirectory => Path.Combine(DataRoot, "logs");
    public static string MigrationMarkerFile => Path.Combine(DataRoot, ".legacy-migrated.json");

    /// <summary>
    /// Matches PCL's portable layout: creates &amp; uses <c>.minecraft</c> right next to <c>Nexo.exe</c>
    /// when writable, falling back to <c>%AppData%\Nexo.Open\.minecraft</c> if running from a read-only location
    /// (or during isolated unit tests).
    /// </summary>
    public static string DefaultMinecraftDirectory
    {
        get
        {
            if (IsIsolated)
                return Path.Combine(DataRoot, ".minecraft");

            var portable = Path.Combine(AppContext.BaseDirectory, ".minecraft");
            if (Directory.Exists(portable) || IsDirectoryWritable(AppContext.BaseDirectory))
                return portable;

            return Path.Combine(DataRoot, ".minecraft");
        }
    }

    public static string NormalizeMinecraftRoot(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')), IsIsolated ? DataRoot : AppContext.BaseDirectory));

    public static void EnsureMinecraftStructure(string mcRoot, string? versionDirectory = null)
    {
        Directory.CreateDirectory(mcRoot);
        Directory.CreateDirectory(Path.Combine(mcRoot, "assets"));
        Directory.CreateDirectory(Path.Combine(mcRoot, "libraries"));
        Directory.CreateDirectory(Path.Combine(mcRoot, "versions"));
        Directory.CreateDirectory(Path.Combine(mcRoot, "runtime"));
        LauncherProfiles.Ensure(mcRoot);

        if (!string.IsNullOrWhiteSpace(versionDirectory))
        {
            Directory.CreateDirectory(versionDirectory);
            Directory.CreateDirectory(Path.Combine(versionDirectory, "mods"));
            Directory.CreateDirectory(Path.Combine(versionDirectory, "saves"));
            Directory.CreateDirectory(Path.Combine(versionDirectory, "resourcepacks"));
            Directory.CreateDirectory(Path.Combine(versionDirectory, "shaderpacks"));
            Directory.CreateDirectory(Path.Combine(versionDirectory, "screenshots"));
            Directory.CreateDirectory(Path.Combine(versionDirectory, "config"));
        }
    }

    public static IReadOnlyList<string> LegacyCandidateRoots()
    {
        if (IsIsolated) return [];
        var list = new List<string>();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            list.Add(Path.Combine(appData, "PCL"));
            list.Add(Path.Combine(appData, "PCLCE"));
            list.Add(Path.Combine(appData, ".PCLCE"));
            list.Add(Path.Combine(appData, "PCL2"));
        }
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            list.Add(Path.Combine(localAppData, "PCL"));
            list.Add(Path.Combine(localAppData, "PCLCE"));
        }
        list.Add(Path.Combine(AppContext.BaseDirectory, "PCL"));
        return list;
    }

    public static void EnsureAll()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(SetupsDirectory);
        Directory.CreateDirectory(ManagedRuntimesDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".nexo-write-test-{Guid.NewGuid():N}");
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
