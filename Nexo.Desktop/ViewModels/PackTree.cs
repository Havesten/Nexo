using System.Collections.Immutable;
using System.IO;
using System.Windows;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Desktop.ViewModels;

// Keep the rows flat so that a pack with thousands of files uses only the visible WPF containers.
internal sealed class PackTree
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly Folder _root = new("", "");
    private readonly PackFile[] _all;

    internal sealed record Row(string Path, string Name, int Depth, PackFile? File, int Count = 0, bool Expanded = false)
    {
        public Thickness Indent => new(6 + Math.Min(Depth, 8) * 12, 4, 6, 4);
        public string Caption => File is null ? (Expanded ? "▾  " : "▸  ") + Name + $"   ({Count})" : Name;
        public string? Icon => File?.Project?.IconUrl;
        public string Source => File is null ? "" : UiText.Get(File.Source) + (File.Optional ? " (" + UiText.Get("可选") + ")" : "");
        public string Detail => File is null ? "" : Join(File.Version, Side(File),
            File.Project != null || File.Bundled != null ? Path : System.IO.Path.GetDirectoryName(Path)?.Replace('\\', '/'));
        public string? Site => MainWindowViewModel.GetResourceWebUrl(File?.Project);
        public string Description => File is null ? Path : string.Join("\n", new[] { Path, File.Project?.Description ?? File.Bundled?.Description,
            File.AdditionalRelations.IsEmpty ? null : string.Join("\n", File.AdditionalRelations.Select(r =>
                UiText.Get(r.Kind == ProjectRelationKind.Embedded ? "内嵌" : "不兼容") + " " + r.Dependency.Name)),
            File.Dependencies.IsEmpty ? null : UiText.Text("前置与可选依赖：{0}",
                string.Join(", ", File.Dependencies.Select(d => d.Name + (d.IsRequired ? "" : " (" + UiText.Get("可选") + ")")))) }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        public string Size => File?.Size switch
        {
            null => File is null ? "" : "—", < 1024 => $"{File.Size} B", < 1048576 => $"{File.Size / 1024d:0.#} KB",
            _ => $"{File.Size / 1048576d:0.#} MB"
        };
    }

    private static string Join(params string?[] parts) => string.Join("　", parts.Where(s => !string.IsNullOrWhiteSpace(s)));
    private static string? Side(PackFile file) => (file.ClientSide, file.ServerSide) switch
    {
        ("unsupported", _) => UiText.Get("仅服务端"),
        (_, "unsupported") => UiText.Get("仅客户端"),
        ("required" or "optional", "required" or "optional") => UiText.Get("客户端和服务端"),
        _ => null
    };

    private sealed class Folder(string path, string name)
    {
        internal readonly string Path = path;
        internal readonly string Name = name;
        internal readonly Dictionary<string, Folder> Children = new(Names);
        internal readonly List<PackFile> Files = [];
        internal int Count;
        internal int Rank => Name.ToLowerInvariant() switch
        {
            "mods" => 0, "resourcepacks" => 1, "shaderpacks" => 2, "datapacks" => 3, "config" => 4, _ => 5
        };
    }

    private static string Title(PackFile file) => file.Project?.DisplayTitle ?? file.Bundled?.DisplayName ?? Path.GetFileName(file.Path);

    internal PackTree(ImmutableArray<PackFile> files, CancellationToken ct)
    {
        _all = [.. files.OrderBy(f => f.Project == null && f.Bundled == null).ThenBy(Title, Names)];
        foreach (var file in _all)
        {
            ct.ThrowIfCancellationRequested();
            var folder = _root;
            var start = 0;
            // Group deep paths at the final level. The full path remains searchable.
            for (int level = 0; level < 10; level++)
            {
                var slash = file.Path.IndexOf('/', start);
                if (slash < 0) break;
                var name = file.Path[start..slash];
                if (!folder.Children.TryGetValue(name, out var next))
                    folder.Children[name] = next = new(file.Path[..slash], name);
                folder = next;
                folder.Count++;
                start = slash + 1;
            }
            folder.Files.Add(file);
        }
    }

    internal Row[] List(string query, bool modsOnly, HashSet<string> expanded, CancellationToken ct)
    {
        var rows = new List<Row>();
        bool Match(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        if (!modsOnly && query.Length == 0) Visit(_root, 0);
        else foreach (var file in _all)
        {
            ct.ThrowIfCancellationRequested();
            if (modsOnly && !file.IsMod) continue;
            if (query.Length != 0 && !Match(file.Path) && !Match(file.Source) && !Match(file.ProjectId) &&
                !Match(file.CurseFile?.ToString()) && !Match(file.Version) && !Match(file.Project?.DisplayTitle) &&
                !Match(file.Project?.Title) && !Match(file.Bundled?.DisplayName) && !Match(file.Bundled?.Id) &&
                !file.Dependencies.Any(d => Match(d.Id) || Match(d.Name)) &&
                !file.AdditionalRelations.Any(r => Match(r.Dependency.Id) || Match(r.Dependency.Name))) continue;
            rows.Add(new(file.Path, Title(file), 0, file));
        }
        return [.. rows];

        void Visit(Folder folder, int depth)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var child in folder.Children.Values.OrderBy(x => x.Rank).ThenBy(x => x.Name, Names))
            {
                var open = expanded.Contains(child.Path);
                rows.Add(new(child.Path, child.Name, depth, null, child.Count, open));
                if (open) Visit(child, depth + 1);
            }
            foreach (var file in folder.Files) rows.Add(new(file.Path, Title(file), depth, file));
        }
    }

    internal static ModEntry[] ToMods(ImmutableArray<PackFile> files, CancellationToken ct)
    {
        var mods = files.Where(f => f.IsMod).DistinctBy(f => f.Path, Names).ToArray();
        var index = mods.Where(m => m.ProjectId != null).ToLookup(f => (f.Source, f.ProjectId));
        // Only flag a declared conflict when both matching files will actually load.
        // Project IDs are case-sensitive and scoped to their source.
        var conflicts = new Dictionary<string, HashSet<ModConflict>>(Names);
        foreach (var mod in mods)
        {
            ct.ThrowIfCancellationRequested();
            if (mod.Disabled || mod.ProjectId is null) continue;
            foreach (var reference in mod.AdditionalRelations)
            {
                if (reference.Kind != ProjectRelationKind.Incompatible) continue;
                var dependency = reference.Dependency;
                foreach (var other in index[(dependency.Source ?? mod.Source, dependency.Id)])
                {
                    if (other.Disabled || other == mod || !Matches(dependency, other.ReleaseId)) continue;
                    Flag(mod, other);
                    Flag(other, mod);
                }
            }
        }

        static bool Matches(ResourceDependency dep, string? release) =>
            string.IsNullOrWhiteSpace(dep.VersionId) || dep.VersionId == release;

        void Flag(PackFile file, PackFile other)
        {
            if (!conflicts.TryGetValue(file.Path, out var rows)) conflicts[file.Path] = rows = [];
            rows.Add(new(file.ProjectId!, other.ProjectId!, true, other.Path));
        }

        var entries = new List<ModEntry>(mods.Length);
        foreach (var file in mods)
        {
            ct.ThrowIfCancellationRequested();
            if (file.Bundled != null) { entries.Add(file.Bundled); continue; }
            var id = file.ProjectId ?? Path.GetFileNameWithoutExtension(file.Path);
            var rels = ImmutableArray.CreateBuilder<ModDependencyRelation>();
            var embedded = file.AdditionalRelations.Where(r => r.Kind == ProjectRelationKind.Embedded)
                .Select(r => r.Dependency).DistinctBy(r => (r.Id, r.VersionId, r.Name))
                .Select(d => new EmbeddedModInfo(d.Id, d.Name, d.VersionId ?? "", d.Name) { IsSelected = !file.Disabled })
                .ToImmutableArray();
            foreach (var dep in file.Dependencies.DistinctBy(d => (d.Id, d.VersionId, d.IsRequired)))
            {
                var candidates = index[(dep.Source ?? file.Source, dep.Id)].Where(f => !Names.Equals(f.Path, file.Path)).ToArray();
                var matched = candidates.Where(f => Matches(dep, f.ReleaseId)).ToArray();
                var active = matched.Where(f => !f.Disabled).ToArray();
                var state = active.Length > 0 ? ModDependencyStatus.Installed :
                    matched.Length > 0 ? ModDependencyStatus.Disabled :
                    candidates.Length > 0 ? ModDependencyStatus.VersionMismatch : ModDependencyStatus.Missing;
                var key = dep.Id.Length > 0 ? dep.Id : dep.Name;
                rels.Add(new(id, new(key, dep.VersionId ?? "", dep.IsRequired)
                {
                    DisplayName = string.IsNullOrWhiteSpace(dep.Name) ? null : dep.Name,
                    Identity = (dep.Source ?? file.Source) + ":" + key
                }, state,
                    [.. candidates.Select(Title)], [.. active.Select(f => f.Path)])
                    { OtherProviderPaths = [.. (matched.Length > 0 ? matched : candidates).Select(f => f.Path)] });
            }
            entries.Add(new(id, Title(file), Path.GetFileName(file.Path), file.Path, file.Version ?? "",
                !file.Disabled)
            {
                ProjectId = file.ProjectId, ProjectSource = file.Source, Authors = file.Project?.Author,
                Loader = Join(UiText.Get(file.Source), file.Optional ? UiText.Get("可选") : null,
                    file.ServerSide != "unsupported" ? Side(file) : null),
                Description = file.Project?.Description, ClientOnly = file.ServerSide == "unsupported",
                SizeBytes = file.Size ?? 0, Dependencies = rels.ToImmutable(),
                EmbeddedMods = embedded, EmbeddedModCount = embedded.Length,
                Conflicts = conflicts.TryGetValue(file.Path, out var issues) ? [.. issues] : []
            });
        }
        return [.. entries.OrderBy(m => m.DisplayName, Names)];
    }
}
