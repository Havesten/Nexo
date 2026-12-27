using System.Collections.Immutable;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Core.Contracts.Content;

public sealed record PackFile(string Path, string Source, long? Size, bool Optional = false,
    int? CurseProject = null, int? CurseFile = null, string? Folder = null)
{
    internal ModEntry? Bundled { get; init; }
    internal ImmutableArray<RelatedReference> AdditionalRelations { get; init; } = [];
    internal bool Disabled => Path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ||
        Path.EndsWith(".old", StringComparison.OrdinalIgnoreCase);
    internal string? Hash { get; init; }
    public string? ClientSide { get; init; }
    public string? ServerSide { get; init; }
    public string? ProjectId { get; init; }
    public string? Version { get; init; }
    internal string? ReleaseId { get; init; }
    internal bool CanResolve => Unresolved || Project is null && (ProjectId is not null ||
        Hash is { Length: 40 } hash && hash.All(char.IsAsciiHexDigit));
    public ResourceSearchItem? Project { get; init; }
    public ImmutableArray<ResourceDependency> Dependencies { get; init; } = [];
    public bool IsMod
    {
        get
        {
            if (!Path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)) return false;
            if (CurseFile.HasValue) return true;
            var file = Path.AsSpan();
            if (Disabled) file = file[..file.LastIndexOf('.')];
            return file.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".litemod", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        }
    }
    // A manifest supplies IDs only. Resolved metadata can also omit the file size.
    public bool Unresolved { get; internal init; } = CurseFile.HasValue && !Size.HasValue;
}

/// <summary>Keeps the inspected archive read-only until the window closes or the queue takes ownership.</summary>
public sealed class PackPreview : IDisposable
{
    internal sealed class Archive(FileStream guard, string? temporaryDirectory) : IDisposable
    {
        public string Path => guard.Name;
        public void Dispose()
        {
            guard.Dispose();
            if (temporaryDirectory is null) return;
            try { File.Delete(Path); Directory.Delete(temporaryDirectory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private Archive? _archive;
    internal PackPreview(Archive archive, ResourceSearchItem? resource, string name, string? version,
        string format, string game, ImmutableArray<LoaderInfo> loaders, ImmutableArray<PackFile> files)
    {
        _archive = archive;
        Resource = resource;
        Name = name;
        Version = version;
        Format = format;
        Game = game;
        Loaders = loaders;
        Files = files;
    }
    public string Name { get; }
    public string? Version { get; }
    public string Format { get; }
    public string Game { get; }
    public ImmutableArray<LoaderInfo> Loaders { get; }
    public ImmutableArray<PackFile> Files { get; }
    internal ResourceSearchItem? Resource { get; }
    internal string ArchivePath => _archive?.Path ?? throw new ObjectDisposedException(nameof(PackPreview));
    internal Archive TakeArchive() => Interlocked.Exchange(ref _archive, null) ?? throw new ObjectDisposedException(nameof(PackPreview));
    public void Dispose() => Interlocked.Exchange(ref _archive, null)?.Dispose();
}
