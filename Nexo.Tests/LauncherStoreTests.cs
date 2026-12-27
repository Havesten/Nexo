using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Nexo.Core.Storage;
using Nexo.Core.Configuration;
using Xunit;

namespace Nexo.Tests;

public sealed partial class NexoCoreTests
{
    // Reject only the intended write, leaving rollback writes to other records available.
    private sealed class BlockRecordWrites : IDisposable
    {
        private readonly SqliteConnection _db;
        public BlockRecordWrites(string path)
        {
            Assert.True(NexoPaths.IsIsolated);
            Assert.True(LauncherStore.Exists(path));
            _db = LauncherStore.CreateConnection();
            _db.Open();
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"CREATE TRIGGER blocked BEFORE INSERT ON documents WHEN NEW.id='{Path.GetFileName(path)}' BEGIN SELECT RAISE(ABORT,'test'); END;";
            cmd.ExecuteNonQuery();
        }

        public void Dispose()
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DROP TRIGGER blocked";
            cmd.ExecuteNonQuery();
            _db.Dispose();
        }
    }

    [Fact]
    public async Task DatabaseEncryptsPagesAndImportsOldNexoOnlyOnce()
    {
        const string sentinel = "PrivateUser-Example-87439";
        await File.WriteAllTextAsync(NexoPaths.AccountsFile, JsonSerializer.Serialize(new[]{ new { Username = sentinel } }));
        await new GlobalSettingsService().GetAsync();
        Assert.Contains(sentinel, LauncherStore.Read(NexoPaths.AccountsFile));
        Assert.False(File.Exists(NexoPaths.AccountsFile));
        Assert.False(File.Exists(NexoPaths.SettingsFile));
        LauncherStore.Close();
        var bytes = File.ReadAllBytes(NexoPaths.DatabaseFile);
        Assert.False(bytes.AsSpan().StartsWith("SQLite format 3"u8));
        Assert.DoesNotContain(sentinel, Encoding.UTF8.GetString(bytes));
        using (var plain = new SqliteConnection($"Data Source={NexoPaths.DatabaseFile};Pooling=false;Mode=ReadOnly"))
        {
            Assert.Throws<SqliteException>(() =>
            {
                plain.Open();
                using var cmd = plain.CreateCommand();
                cmd.CommandText = "SELECT * FROM sqlite_schema";
                cmd.ExecuteScalar();
            });
        }
        Assert.Contains(sentinel, LauncherStore.Read(NexoPaths.AccountsFile));
        LauncherStore.Delete(NexoPaths.AccountsFile);
        LauncherStore.Close();
        File.WriteAllText(NexoPaths.AccountsFile, "[]");
        Assert.False(LauncherStore.Exists(NexoPaths.AccountsFile));
    }

    [Fact]
    public async Task DatabaseHandlesConcurrentWritesAndRejectsAnotherValidDatabaseKey()
    {
        var paths = Enumerable.Range(1, 50).Select(i => Path.Combine(_tempRoot, $"state-{i}")).ToArray();
        await Task.WhenAll(paths.Select(p => LauncherStore.WriteAsync(p, Path.GetFileName(p))));
        LauncherStore.Close();
        var original = File.ReadAllBytes(NexoPaths.DatabaseFile);
        var key = File.ReadAllBytes(NexoPaths.DatabaseKeyFile);
        NexoPaths.DataRoot = Path.Combine(_tempRoot, "other");
        LauncherStore.Write(NexoPaths.SettingsFile, "{}");
        var other = File.ReadAllBytes(NexoPaths.DatabaseKeyFile);
        NexoPaths.DataRoot = _tempRoot;
        File.WriteAllBytes(NexoPaths.DatabaseKeyFile, other);
        Assert.Throws<IOException>(() => LauncherStore.Write(paths[0], "bad"));
        Assert.Equal(original, File.ReadAllBytes(NexoPaths.DatabaseFile));
        File.WriteAllBytes(NexoPaths.DatabaseKeyFile, key);
        foreach (var path in paths) Assert.Equal(Path.GetFileName(path), LauncherStore.Read(path));
    }

    [Fact]
    public void DatabaseRollsBackAndDoesNotResetOnMissingOrWrongKey()
    {
        var path = NexoPaths.SettingsFile;
        LauncherStore.Write(path, "initial");
        Assert.Throws<IOException>(() => LauncherStore.Transaction<int>(docs =>
        {
            docs.Write(path, "new");
            docs.Write(NexoPaths.AccountsFile, "[]");
            throw new IOException("cancelled");
        }));
        Assert.False(LauncherStore.Exists(NexoPaths.AccountsFile));
        LauncherStore.Close();
        var key = File.ReadAllBytes(NexoPaths.DatabaseKeyFile);
        var original = File.ReadAllBytes(NexoPaths.DatabaseFile);
        File.Delete(NexoPaths.DatabaseKeyFile);
        Assert.Throws<IOException>(() => LauncherStore.Write(path, "bad"));
        Assert.False(File.Exists(NexoPaths.DatabaseKeyFile));
        File.WriteAllBytes(NexoPaths.DatabaseKeyFile, [1,2,3]);
        Assert.Throws<IOException>(() => LauncherStore.Read(path));
        Assert.Equal(original, File.ReadAllBytes(NexoPaths.DatabaseFile));
        File.WriteAllBytes(NexoPaths.DatabaseKeyFile, key);
        Assert.Equal("initial", LauncherStore.Read(path));
    }
}
