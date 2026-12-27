using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Content;

namespace Nexo.Desktop.ViewModels;

public sealed record ModInspectionRow(string Title, string Detail, string Section, bool Warning = false);

public sealed partial class MainWindowViewModel
{
    // Each replacement of the immutable list starts a new session. The weak key lets
    // old graphs and labels go as soon as their version or scan is no longer in use.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<List<ModEntry>, Views.ModGraphPanel.Cache> _modLayouts = new();

    internal async Task ShowModGraphAsync(System.Windows.FrameworkElement owner, ModEntry? selected)
    {
        if (!IsModsTab || _modsInstanceId != SelectedInstance?.Id || _allMods.Count == 0)
        { ShowToast("暂无模组"); return; }
        var cached = _modLayouts.GetValue(_allMods, static list => new([.. list]));
        var graph = new Views.ModGraphPanel(cached.Items, selected, canBrowse: true, cached,
            (owner as Views.LaunchModularView)?.Thumbnails);
        await graph.OpenAsync(owner);
        if (_modsInstanceId != SelectedInstance?.Id || !IsModsTab) return;
        if (graph.RequestedDependency is { } missing) BrowseMod(missing);
        else if (graph.RequestedProject is { } item) _ = OpenGraphProjectAsync(item);
    }

    private async Task OpenGraphProjectAsync(ModEntry mod)
    {
        var seq = _detailSeq;
        var instance = SelectedInstance?.Id;
        bool Active() => !_lifetime.IsCancellationRequested && _detailSeq == seq && IsModsTab &&
            SelectedInstance?.Id == instance && ShowLaunchMainPage;
        try
        {
            if (mod is { ProjectSource: "Modrinth" or "CurseForge", ProjectId.Length: > 0 })
            {
                var item = await _downloads.GetProjectAsync(new(mod.ProjectSource, "mod", mod.ProjectId), _lifetime.Token);
                if (!Active()) return;
                if (item is { Loader: "mod" }) { OpenResourceDetailSubpage(item); return; }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception ex) { if (Active()) ShowToast(ex.Message, true); }
        if (Active()) BrowseMod(mod.DisplayName);
    }

    private string? _inspectedModPath;
    private CancellationTokenSource? _inspectorScan;
    [ObservableProperty] private string _embeddedSearch = "";
    [ObservableProperty] private ModInspectionRow[] _modInspectionRows = [];

    partial void OnEmbeddedSearchChanged(string value) => RefreshModInspector();

    [RelayCommand]
    private void OpenEmbeddedMods(ModEntry? mod)
    {
        if (!IsModsTab || _modsInstanceId != SelectedInstance?.Id) return;
        _inspectedModPath = mod?.FilePath;
        EmbeddedModsParentName = mod?.DisplayName ?? $"全部模组（{_allMods.Count} 个）";
        EmbeddedSearch = "";
        IsEmbeddedModsOpen = true;
        RefreshModInspector();
    }

    [RelayCommand]
    private void CloseEmbeddedMods()
    {
        _inspectorScan?.Cancel();
        IsEmbeddedModsOpen = false;
        _inspectedModPath = null;
        ModInspectionRows = [];
        EmbeddedSearch = "";
    }

    private async void RefreshModInspector()
    {
        if (!IsEmbeddedModsOpen) return;
        _inspectorScan?.Cancel();
        var path = _inspectedModPath;
        var query = EmbeddedSearch.Trim();
        // A pack can contain thousands of dependency rows. Never build that
        // list on the dispatcher or publish an old search after closing it.
        if (path == null) EmbeddedModsParentName = $"全部模组（{_allMods.Count} 个）";
        else if (!_allMods.Any(m => string.Equals(m.FilePath, path, StringComparison.OrdinalIgnoreCase)))
        { CloseEmbeddedMods(); return; }
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _inspectorScan = scan;
        try
        {
            ModInspectionRow[] rows;
            if (path == null && _allMods.Count >= 150)
            {
                var snapshot = _allMods.ToArray();
                if (ModInspectionRows.Length == 0) ModInspectionRows = [new(UiText.Get("正在读取模组…"), "", "")];
                rows = await Task.Run(() => InspectModRows(snapshot, null, query, scan.Token), scan.Token);
            }
            else rows = InspectModRows(_allMods, path, query, scan.Token);
            if (!scan.IsCancellationRequested && _inspectorScan == scan && IsEmbeddedModsOpen) ModInspectionRows = rows;
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
        catch (Exception ex) { if (_inspectorScan == scan && !scan.IsCancellationRequested) ShowToast(ex.Message, true); }
        finally { if (_inspectorScan == scan) _inspectorScan = null; }
    }

    private static ModInspectionRow[] InspectModRows(IReadOnlyList<ModEntry> mods, string? path, string query, CancellationToken ct)
    {
        bool Match(string? label) => label?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        var problems = new List<ModInspectionRow>();
        var conflicts = new List<ModInspectionRow>();
        var relations = new List<ModInspectionRow>();
        var nested = new List<ModInspectionRow>();
        var shown = new HashSet<(string, string, string, string)>();
        foreach (var mod in mods)
        {
            ct.ThrowIfCancellationRequested();
            if (path != null && !string.Equals(mod.FilePath, path, StringComparison.OrdinalIgnoreCase)) continue;
            var hostMatch = query.Length == 0 || Match(mod.DisplayName) || Match(mod.Id) || Match(mod.FileName);
            var childMatch = !hostMatch && mod.EmbeddedMods.Any(m => Match(m.Name) || Match(m.FileName) || Match(m.Id));
            foreach (var relation in mod.Dependencies)
            {
                var dep = relation.Dependency;
                if (!hostMatch && !childMatch && !Match(relation.DeclaredBy) && !Match(dep.Id) && !relation.Providers.Any(Match)) continue;
                var source = mod.Id == relation.DeclaredBy ? mod.DisplayName : $"{relation.DeclaredBy}（来自 {mod.DisplayName}）";
                var title = $"{source} → {dep.Id} {dep.VersionRange}";
                var detail = (dep.IsRequired ? "必需" : "可选") + "，" + relation.StateLabel;
                if (!relation.Providers.IsEmpty) detail += "（" + string.Join("、", relation.Providers) + "）";
                var issue = mod.IsEnabled && relation.IsProblem;
                if (issue) problems.Add(new(title, detail, "前置警告", true));
                else relations.Add(new(title, detail, "依赖关系"));
            }
            foreach (var conflict in mod.Conflicts)
            {
                if (!hostMatch && !childMatch && !Match(conflict.Source) && !Match(conflict.Other) && !Match(conflict.OtherFilePath)) continue;
                if (shown.Contains((conflict.OtherFilePath, mod.FilePath, conflict.Other, conflict.Source))) continue;
                shown.Add((mod.FilePath, conflict.OtherFilePath, conflict.Source, conflict.Other));
                conflicts.Add(new($"{conflict.Source} ↔ {conflict.Other}",
                    $"{mod.FileName} ↔ {System.IO.Path.GetFileName(conflict.OtherFilePath)}",
                    conflict.Hard ? "不兼容" : "不建议同时使用", true));
            }
            if (!hostMatch && !childMatch) continue;
            foreach (var child in mod.EmbeddedMods)
            {
                var indent = new string('　', child.Depth - 1);
                var state = child.Note ?? (child.IsSelected ? "当前选中" : "未选中");
                nested.Add(new($"{indent}└ {child.Name} {child.Version}",
                    $"{mod.FileName}/{child.PathInArchive}（{child.Id}）", string.IsNullOrEmpty(child.Loader)
                        ? state : $"{child.Loader}（{state}）"));
            }
        }
        if (problems.Count + conflicts.Count + relations.Count + nested.Count == 0)
            return [new(query.Length == 0 ? "暂无内嵌模组或依赖关系" : "未找到匹配的模组或依赖", "", "")];
        return [.. problems, .. conflicts, .. relations, .. nested];
    }
}
