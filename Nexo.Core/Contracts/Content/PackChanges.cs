using System.Collections.Immutable;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Contracts.Content;

internal enum PackChangeKind { Add, Update, Remove }

internal sealed record PackChange(string Path, PackChangeKind Kind, long Bytes,
    bool Modified = false, bool Extra = false, string? Previous = null, string DisabledSuffix = "")
{
    public bool CanKeep => Modified || Extra;
    public bool Disabled => DisabledSuffix.Length > 0;
    public string Name => Previous is null ? Output : Previous + "  →  " + Output;
    internal string Output => Path + DisabledSuffix;
}

internal sealed record PackOrigin(string Name, string? Version, string? FileId, string Format, string? ArchiveSha256 = null,
    string? ArchiveSha1 = null, long? ArchiveSize = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool HasArchiveIndex => ArchiveSha1 is { Length: 40 } && ArchiveSha256 is { Length: 64 } && ArchiveSize > 0;

    // Public catalogues publish SHA-1 + size. Use that pair only to propose a
    // metadata association. Restores still require the original SHA-256.
    internal bool MatchesCatalogue(string source, string? hash, long? size) =>
        Format == source && HasArchiveIndex && ArchiveSize == size &&
        string.Equals(ArchiveSha1, hash, StringComparison.OrdinalIgnoreCase);
}

internal sealed record PackFingerprint(long Size, string? Sha1, bool ClientOnly = false)
{
    internal bool Matches(PackFingerprint? other) => other is not null &&
        (Size < 0 || other.Size < 0 || Size == other.Size) && Sha1 is { Length: 40 } &&
        Sha1.Equals(other.Sha1, StringComparison.OrdinalIgnoreCase);
}

internal sealed record PackSource(PackFingerprint Fingerprint, string[]? Downloads);
internal sealed record PackLocal(PackFingerprint? Fingerprint, DateTime Written);

// Short lived, shared only by the sequential comparisons of a single identification request.
internal sealed class PackReadSession(Guid instanceId)
{
    internal Guid InstanceId { get; } = instanceId;
    internal Dictionary<string, PackLocal> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class PackChanges(GameInstance instance, PackPreview.Archive? archive, PackOrigin origin,
    ModpackProject? project, string game, ImmutableArray<LoaderInfo> loaders, bool restore) : IDisposable
{
    internal GameInstance Instance { get; } = instance;
    internal bool LinkOnly => archive == null;
    internal PackPreview.Archive Archive => archive ?? throw new InvalidOperationException("请先比较文件。");
    internal PackOrigin Origin { get; } = origin;
    internal ModpackProject? Project { get; } = project;
    internal string Game { get; } = game;
    internal ImmutableArray<LoaderInfo> Loaders { get; } = loaders;
    internal bool Restore { get; } = restore;
    internal bool RuntimeChanged => Instance.GameVersion != Game || !Instance.Loaders.Where(l => l.Type != LoaderType.Vanilla)
        .OrderBy(l => l.Type).SequenceEqual(Loaders.Where(l => l.Type != LoaderType.Vanilla).OrderBy(l => l.Type));
    internal Dictionary<string, PackSource> Targets { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, PackLocal> Local { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<string> DisablePrevious { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<PackChange> Items { get; } = [];
    internal int Matched { get; set; }
    internal bool Tracked { get; set; }
    public void Dispose() => archive?.Dispose();
}
