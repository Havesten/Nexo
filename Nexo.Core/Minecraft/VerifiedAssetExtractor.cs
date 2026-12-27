using System.Text.Json;
using CmlLib.Core;
using CmlLib.Core.FileExtractors;
using CmlLib.Core.Files;
using CmlLib.Core.Rules;
using CmlLib.Core.Version;

namespace Nexo.Core.Minecraft;

/// <summary>Fetch the shared asset index using the same cancellation, atomic writes and hash checks as game files.</summary>
internal sealed class VerifiedAssetExtractor(VerifiedGameInstaller installer) : IFileExtractor
{
    public async ValueTask<IEnumerable<GameFile>> Extract(MinecraftPath path, IVersion version, RulesEvaluatorContext rulesContext,
        CancellationToken cancellationToken)
    {
        if (version.AssetIndex is not { Id: { Length: > 0 } id } metadata) return [];
        VersionProfile.RequireName(id);
        var target = path.GetIndexFilePath(id);
        if (!string.IsNullOrWhiteSpace(metadata.Url))
        {
            var index = new GameFile(id + ".json")
            {
                Path = target, Url = metadata.Url, Hash = metadata.GetSha1(), Size = metadata.Size
            };
            await installer.Install([index], null, null, cancellationToken).ConfigureAwait(false);
        }
        else if (!File.Exists(target)) return [];
        await using var input = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var doc = await JsonDocument.ParseAsync(input, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"资源索引 {id} 无效。");
        using var assets = new JsonAssetIndex(id, doc);
        return AssetFileExtractor.Extractor.ExtractTasksFromAssetIndex(assets, path,
            "https://resources.download.minecraft.net/", dispose: false).ToArray();
    }
}
