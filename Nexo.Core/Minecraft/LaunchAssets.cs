using System.Security.Cryptography;
using Nexo.Core.Storage;

namespace Nexo.Core.Minecraft;

/// <summary>Extract only the Java helpers selected for this launch, independently of the current working directory.</summary>
internal static class LaunchAssets
{
    internal const string LoaderBridge = "loader-bridge.jar";
    internal const string JavaWrapper = "nexo-java-launch.jar";
    internal const string GameFix = "nexo-game-fix.jar";
    internal const string LegacyFix = "legacyfix.jar";
    internal const string DebugConfig = "log4j2-debug.xml";
    internal const string LegacyDebugConfig = "log4j2-legacy-debug.xml";

    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal static async Task<string> EnsureAsync(string name, CancellationToken ct)
    {
        var (hash, license) = name switch
        {
            LoaderBridge => ("78FC8909A823B61A5DD7A6CE3293079336E8BF01C4232871AA967B2EDFDD681F", null),
            JavaWrapper => ("E976D5954614166251E79ADC68277143A04F3D693B5EF9C73DFA8D1DC4755ECF", null),
            GameFix => ("862C78EEE2E18C04D420976DE339C37CBECDD49A7550D7917070535A687B0E89", "asm-LICENSE.txt"),
            LegacyFix => ("A5E47424D6A35D962E70CBE1BF0AB9F23149936B8089FC72EAECC40357C181E4", "legacyfix-LICENSE.txt"),
            DebugConfig or LegacyDebugConfig => (null, null),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        var root = Path.Combine(NexoPaths.DataRoot, "launch-libraries");
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(root);
            if (license is not null)
            {
                await ExtractAsync(root, "THIRD-PARTY-NOTICES.md", null, ct).ConfigureAwait(false);
                await ExtractAsync(root, license, null, ct).ConfigureAwait(false);
            }
            return await ExtractAsync(root, name, hash, ct).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    private static async Task<string> ExtractAsync(string root, string name, string? hash, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var source = typeof(LaunchAssets).Assembly.GetManifestResourceStream("Nexo.Launch." + name)
            ?? throw new FileNotFoundException($"缺少内置启动文件 {name}，请重新下载启动器。");
        var target = Path.Combine(root, name);
        var expected = hash is null ? SHA256.HashData(source) : Convert.FromHexString(hash);
        var file = new FileInfo(target);
        if (file.Exists && file.Length == source.Length && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            await using var current = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, true);
            var actual = await SHA256.HashDataAsync(current, ct).ConfigureAwait(false);
            if (expected.AsSpan().SequenceEqual(actual)) return target;
        }

        var temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            source.Position = 0;
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                await source.CopyToAsync(output, ct).ConfigureAwait(false);
                output.Position = 0;
                var actual = await SHA256.HashDataAsync(output, ct).ConfigureAwait(false);
                if (!expected.AsSpan().SequenceEqual(actual)) throw new InvalidDataException($"内置启动文件 {name} 校验失败。");
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, target, true);
            return target;
        }
        finally { File.Delete(temp); }
    }
}
