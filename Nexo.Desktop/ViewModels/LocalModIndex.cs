using Nexo.Core.Contracts.Content;
using Nexo.Core.Download;

namespace Nexo.Desktop.ViewModels;

// Shared by the list and the dependency graph. Build the keys once per scan,
// retaining the original graph rows so selecting a result still navigates to it.
internal readonly record struct ModSearchRow(ModEntry Row, string? Translation, string Short, string Code)
{
    internal static ModSearchRow Create(ModEntry mod) => new(mod, DownloadCenterService.GetModTranslation(mod.Id),
        ModNames.Initials(mod.DisplayName), ModNames.Initials(mod.Id));
}

internal sealed class LocalModIndex
{
    private IReadOnlyList<ModEntry>? _source;
    private (string, int) _style;
    private ModSearchRow[] _rows = [];

    public void Clear() { _rows = []; _source = null; }

    internal void Prepare(IReadOnlyList<ModEntry> source, string sort, int style)
    {
        if (!ReferenceEquals(_source, source) || _style != (sort, style))
        {
            _source = source;
            _style = (sort, style);
            var rows = source.Select(m =>
            {
                var entry = ModSearchRow.Create(m);
                var title = style == 1 ? m.FileName : entry.Translation ?? m.DisplayName;
                var row = m with { ListTitle = title, ListSubtitle = title == m.FileName ? m.DisplayName : m.FileName };
                return entry with { Row = row };
            });
            _rows = (sort switch
            {
                "time" => rows.OrderByDescending(x => x.Row.ModifiedUtc),
                "state" => rows.OrderByDescending(x => x.Row.IsEnabled).ThenBy(x => x.Row.ListTitle, StringComparer.OrdinalIgnoreCase),
                _ => rows.OrderBy(x => x.Row.ListTitle, StringComparer.OrdinalIgnoreCase)
            }).ToArray();
        }
    }

    internal ModEntry[] Filter(IReadOnlyList<ModEntry> source, string search, string mode, string sort, int style)
    {
        Prepare(source, sort, style);
        return Match(_rows, search, mode);
    }

    internal static ModEntry[] Match(ModSearchRow[] rows, string search, string mode, ModGraph? graph = null,
        CancellationToken ct = default)
    {
        var term = search.Trim();
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var matches = new List<ModEntry>(rows.Length);
        List<ModEntry>? exact = null, initials = null;
        var shortName = ModNames.IsShort(term);
        var known = shortName ? ModNames.Known(term.ToLowerInvariant()) : null;
        foreach (ref readonly var entry in rows.AsSpan())
        {
            ct.ThrowIfCancellationRequested();
            var m = entry.Row;
            var eligible = mode switch
            {
                "enabled" => m.IsEnabled,
                "disabled" => !m.IsEnabled,
                "updates" => m.HasUpdate,
                "errors" => m.HasConflict || m.HasMissingDependencies,
                "duplicate" => m.IsDuplicate,
                "problems" when graph != null => graph.HasProblem(m),
                _ => true
            };
            if (!eligible) continue;
            if (term.Length == 0) matches.Add(m);
            else if (m.Id.Equals(term, comparison) || m.DisplayName.Equals(term, comparison) || m.FileName.Equals(term, comparison))
                (exact ??= []).Add(m);
            else if (shortName && (entry.Short.Equals(term, comparison) || entry.Code.Equals(term, comparison) ||
                known != null && m.DisplayName.StartsWith(known, comparison)))
                (initials ??= []).Add(m);
            else if (m.DisplayName.Contains(term, comparison) || m.Id.Contains(term, comparison) ||
                m.FileName.Contains(term, comparison) || entry.Translation?.Contains(term, comparison) == true ||
                graph?.MatchesDetail(m, term) == true)
                matches.Add(m);
        }
        if (exact == null && initials == null) return matches.ToArray();
        return [.. exact ?? [], .. initials ?? [], .. matches];
    }
}
