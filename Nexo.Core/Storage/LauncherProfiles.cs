using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexo.Core.Contracts.Accounts;

namespace Nexo.Core.Storage;

// Legacy installers and mods look for the official launcher's profile file even
// in third-party game directories. No session credentials belong in this file.
internal static class LauncherProfiles
{
    internal const string LocalAccount = "00000111112222233333444445555566";
    internal const string LocalProfile = "66666555554444433333222221111100";
    private const string FileName = "launcher_profiles.json";
    private static readonly object Gate = new();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static void Ensure(string root)
    {
        if (File.Exists(Path.Combine(root, FileName))) return;
        try
        {
            Directory.CreateDirectory(root);
            lock (Gate) Write(root, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void UpdatePlayer(string root, GameAccount player)
    {
        if (!player.IsMicrosoftProfile) return;
        lock (Gate) Write(root, player.Username);
    }

    private static JsonObject NewProfiles() => new()
    {
        ["profiles"] = new JsonObject
        {
            ["Nexo"] = new JsonObject
            {
                ["icon"] = "Grass", ["name"] = "Nexo", ["lastVersionId"] = "latest-release",
                ["type"] = "latest-release", ["lastUsed"] = DateTime.UtcNow
            }
        },
        ["selectedProfile"] = "Nexo",
        ["clientToken"] = Guid.NewGuid().ToString("N")
    };

    private static JsonObject Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException)
        {
            // Some earlier launchers wrote GB18030. The default JSON encoder escapes
            // non-ASCII on save, so both old and new launchers can read the result.
            var gb = CodePagesEncodingProvider.Instance.GetEncoding(54936,
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            if (gb is null) throw;
            text = gb.GetString(bytes);
        }
        return JsonNode.Parse(text.TrimStart('\uFEFF')) as JsonObject
            ?? throw new InvalidDataException("启动档案格式无效。");
    }

    private static void Write(string root, string? player)
    {
        var path = Path.Combine(root, FileName);
        var original = new FileInfo(path);
        if (original.Directory?.LinkTarget is not null || original.LinkTarget is not null ||
            original.Exists && (player is null || original.Length > 8 * 1024 * 1024)) return;
        var data = original.Exists ? Read(path) : NewProfiles();
        if (player is not null)
        {
            if (data["authenticationDatabase"] is not (null or JsonObject) ||
                data["selectedUser"] is not (null or JsonObject)) return;
            var db = (JsonObject)(data["authenticationDatabase"] ??= new JsonObject());
            if (db[LocalAccount] is not (null or JsonObject)) return;
            var account = (JsonObject)(db[LocalAccount] ??= new JsonObject());
            if (account["profiles"] is not (null or JsonObject)) return;
            var profiles = (JsonObject)(account["profiles"] ??= new JsonObject());
            if (profiles[LocalProfile] is not (null or JsonObject)) return;
            var profile = (JsonObject)(profiles[LocalProfile] ??= new JsonObject());
            var selected = (JsonObject)(data["selectedUser"] ??= new JsonObject());
            var choose = string.IsNullOrEmpty(selected["account"]?.ToString()) || selected["account"]?.ToString() == LocalAccount;
            if (account["username"]?.ToString() == player && profile["displayName"]?.ToString() == player &&
                (!choose || selected["profile"]?.ToString() == LocalProfile) && data["profiles"] is JsonObject) return;

            data["profiles"] ??= new JsonObject();
            account["username"] = player;
            profile["displayName"] = player;
            if (choose)
            {
                selected["account"] = LocalAccount;
                selected["profile"] = LocalProfile;
            }
        }

        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, data.ToJsonString(), StrictUtf8);
            var current = new FileInfo(path);
            if (current.Exists != original.Exists || current.LinkTarget is not null ||
                current.Exists && (current.Length != original.Length || current.LastWriteTimeUtc != original.LastWriteTimeUtc)) return;
            File.Move(temp, path, original.Exists);
        }
        finally { try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }
}
