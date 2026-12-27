using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Nexo.Core.Storage;

// One connection per running launcher. The legacy paths below identify records only;
// no consumer opens a loose file after the first transaction.
internal static class LauncherStore
{
    private static readonly object Gate = new();
    private static SqliteConnection? _connection;
    private static readonly byte[] Purpose = "Nexo Open launcher database v1"u8.ToArray();
    private const int Schema = 1;

    internal static void Close()
    {
        lock (Gate)
        {
            _connection?.Dispose();
            _connection = null;
        }
    }

    private static byte[] LoadKey()
    {
        var path = NexoPaths.DatabaseKeyFile;
        if (!File.Exists(path))
        {
            if (File.Exists(NexoPaths.DatabaseFile))
                throw new IOException("找不到 Nexo.Open.db.key，请恢复与数据库配套的密钥文件。");
            var key = RandomNumberGenerator.GetBytes(32);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var wrapped = ProtectedData.Protect(key, Purpose, DataProtectionScope.CurrentUser);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(wrapped);
                    stream.Flush(true);
                }
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { } // Another process initialized first.
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                File.Delete(temp);
            }
        }
        if (new FileInfo(path) is not { Length: > 0 and <= 16384, LinkTarget: null })
            throw new IOException("数据库密钥文件异常。");
        var result = ProtectedData.Unprotect(File.ReadAllBytes(path), Purpose, DataProtectionScope.CurrentUser);
        if (result.Length != 32) throw new CryptographicException("数据库密钥无效。");
        return result;
    }

    internal static SqliteConnection CreateConnection()
    {
        NexoPaths.EnsureAll();
        var file = new FileInfo(NexoPaths.DatabaseFile);
        if (file.LinkTarget is not null) throw new IOException("数据库不能使用符号链接。");
        var key = LoadKey();
        try
        {
            return new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = file.FullName, Password = Convert.ToBase64String(key),
                Pooling = false, DefaultTimeout = 5, Cache = SqliteCacheMode.Private
            }.ToString());
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static SqliteConnection Open()
    {
        if (_connection is not null) return _connection;
        var db = CreateConnection();
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT sqlite3mc_version()";
            if (cmd.ExecuteScalar() is not string) throw new IOException("未加载数据库加密组件。");
            cmd.CommandText = "PRAGMA temp_store=MEMORY; PRAGMA trusted_schema=OFF; PRAGMA user_version;";
            var version = (long)cmd.ExecuteScalar()!;
            if (version > Schema) throw new IOException("此数据库需要更高版本的 Nexo。");
            if (version == 0) ImportNexo(db);
            cmd.CommandText = "SELECT 1 FROM documents LIMIT 1";
            cmd.ExecuteScalar();
            return _connection = db;
        }
        catch { db.Dispose(); throw; }
    }

    private static T WithStore<T>(Func<SqliteConnection, T> action)
    {
        lock (Gate)
        {
            try { return action(Open()); }
            catch (SqliteException e) when (e.SqliteErrorCode is 11 or 26)
            {
                throw new IOException("数据库已损坏或密钥不匹配。", e);
            }
            catch (SqliteException e) { throw new IOException($"无法读写 Nexo.Open.db（SQLite {e.SqliteErrorCode}）。", e); }
            catch (CryptographicException e) { throw new IOException("请使用创建此数据库的 Windows 账户和原密钥文件。", e); }
        }
    }

    // All operations within a transaction use the same connection and thread.
    internal static T Transaction<T>(Func<Documents, T> work) => WithStore(db =>
    {
        using var tx = db.BeginTransaction();
        var result = work(new(db, tx));
        tx.Commit();
        return result;
    });

    internal sealed class Documents(SqliteConnection db, SqliteTransaction? tx = null)
    {
        private SqliteCommand Command(string path, string sql)
        {
            var id = Path.GetRelativePath(NexoPaths.DataRoot, path).Replace('\\', '/');
            if (Path.IsPathRooted(id) || id.StartsWith("../", StringComparison.Ordinal))
                throw new ArgumentOutOfRangeException(nameof(path));
            var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$id", id);
            return cmd;
        }

        internal string? Read(string path)
        {
            using var cmd = Command(path, "SELECT value FROM documents WHERE id=$id");
            return cmd.ExecuteScalar() as string;
        }

        internal bool Exists(string path)
        {
            using var cmd = Command(path, "SELECT 1 FROM documents WHERE id=$id");
            return cmd.ExecuteScalar() != null;
        }

        internal void Write(string path, string text)
        {
            using var cmd = Command(path, "INSERT INTO documents VALUES ($id,$value) ON CONFLICT(id) DO UPDATE SET value=excluded.value");
            cmd.Parameters.AddWithValue("$value", text);
            cmd.ExecuteNonQuery();
        }

        internal void Delete(string path)
        {
            using var cmd = Command(path, "DELETE FROM documents WHERE id=$id");
            cmd.ExecuteNonQuery();
        }
    }

    internal static List<string> ModTrials() => WithStore(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM documents WHERE id GLOB 'maintenance/*/trial'";
        using var reader = cmd.ExecuteReader();
        var results = new List<string>();
        while (reader.Read()) results.Add(reader.GetString(0));
        return results;
    });

    internal static List<(Guid Id, string Json)> PendingDownloads() => WithStore(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id, value FROM documents WHERE id GLOB 'downloads/*' ORDER BY id";
        using var reader = cmd.ExecuteReader();
        var results = new List<(Guid, string)>();
        while (reader.Read())
            if (Guid.TryParseExact(reader.GetString(0).AsSpan("downloads/".Length), "N", out var id))
                results.Add((id, reader.GetString(1)));
        return results;
    });

    internal static bool Exists(string path) => WithStore(db => new Documents(db).Exists(path));
    internal static string? Read(string path) => WithStore(db => new Documents(db).Read(path));
    internal static void Write(string path, string value) =>
        WithStore(db => { new Documents(db).Write(path, value); return true; });
    internal static void Delete(string path) =>
        WithStore(db => { new Documents(db).Delete(path); return true; });

    internal static Task<string> ReadAsync(string path, CancellationToken ct = default) =>
        Task.Run(() => Read(path) ?? throw new FileNotFoundException("未找到设置记录。"), ct);

    internal static Task WriteAsync(string path, string text, CancellationToken ct = default) =>
        Task.Run(() => { ct.ThrowIfCancellationRequested(); Write(path, text); }, ct);

    private static IEnumerable<string> OldFiles()
    {
        foreach (var name in new[] { "settings.json", "game-accounts.json", "instances.json", "java-runtimes.json",
            "download-favorites.json", "tools.json", "window-state.json",
            "minecraft-notices.json", ".legacy-migrated.json" })
            yield return Path.Combine(NexoPaths.DataRoot, name);
        if (!LauncherCleanup.SafePath(new(NexoPaths.SetupsDirectory), NexoPaths.DataRoot)) yield break;
        foreach (var path in Directory.EnumerateFiles(NexoPaths.SetupsDirectory))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(name, "N", out _) ||
                path.EndsWith(".selection", StringComparison.OrdinalIgnoreCase) && name.Length == 64 && name.All(char.IsAsciiHexDigit))
                yield return path;
        }
    }

    private static void ImportNexo(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA user_version";
        if ((long)cmd.ExecuteScalar()! != 0) return;
        cmd.CommandText = "CREATE TABLE documents(id TEXT PRIMARY KEY COLLATE NOCASE, value TEXT NOT NULL) WITHOUT ROWID";
        cmd.ExecuteNonQuery();
        var docs = new Documents(db, tx);
        var imported = new List<(string Path, byte[] Hash)>();
        foreach (var path in OldFiles())
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget != null) continue;
            if (file.Length > 64 * 1024 * 1024) throw new IOException($"旧数据过大，请检查 {file.Name}。");
            var bytes = File.ReadAllBytes(path);
            var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
            docs.Write(path, text);
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                try { using var valid = JsonDocument.Parse(text); }
                catch (JsonException) { continue; } // Leave malformed originals available for recovery.
            }
            imported.Add((path, SHA256.HashData(bytes)));
        }
        cmd.CommandText = $"PRAGMA user_version={Schema}";
        cmd.ExecuteNonQuery();
        tx.Commit();
        // Only retire unchanged Nexo files after commit. Never modify PCL installation files.
        foreach (var (path, hash) in imported)
        {
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
                if (SHA256.HashData(input).AsSpan().SequenceEqual(hash)) File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
