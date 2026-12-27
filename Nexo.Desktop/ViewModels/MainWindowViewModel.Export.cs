using System.Collections.Immutable;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Common;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Desktop.ViewModels;

public sealed partial class ExportChoiceRow : ObservableObject
{
    public ExportChoice Choice { get; }
    public string Title => Choice.Title;
    [ObservableProperty] private bool _selected;
    public IReadOnlyList<ExportChoiceRow> Children { get; }

    internal ExportChoiceRow(ExportChoice choice, IReadOnlyList<ExportChoiceRow>? children = null)
    {
        Choice = choice;
        _selected = choice.Selected;
        Children = children ?? [];
    }
}

public sealed partial class MainWindowViewModel
{
    private Guid? _exportInstance;
    [ObservableProperty] private IReadOnlyList<ExportChoiceRow> _exportRows = [];
    [ObservableProperty] private string _exportPackName = "";
    [ObservableProperty] private string _exportPackVersion = "1.0.0";
    [ObservableProperty] private int _exportFormatIndex;
    [ObservableProperty] private bool _exportDontCheckHosted;
    [ObservableProperty] private bool _exportMrUpload;
    [ObservableProperty] private bool _exportLauncher;
    [ObservableProperty] private bool _exportLauncherCustom;
    [ObservableProperty] private string _exportRules = "";
    [ObservableProperty] private string _exportExtraFiles = "";
    [ObservableProperty] private string _exportPathHint = "";
    [ObservableProperty] private bool _allowExtraFiles;
    [ObservableProperty] private bool _editExportRules;
    [ObservableProperty] private bool _exportReady;
    public bool ShowHostedOption => ExportFormatIndex != 2;
    public bool ShowUploadOption => ExportFormatIndex == 0;
    public bool CanIncludeLauncher => ShowHostedOption && InstanceContentService.BundledLauncherPath() is not null;
    public bool ShowExportChoices => !EditExportRules;
    public bool HasExtraFiles => !string.IsNullOrWhiteSpace(ExportExtraFiles);
    public bool CanExportPack => ExportReady && (!HasExtraFiles || AllowExtraFiles);
    private IEnumerable<ExportChoiceRow> AllExportRows => ExportRows.SelectMany(r => r.Children.Prepend(r));

    partial void OnExportReadyChanged(bool value) => OnPropertyChanged(nameof(CanExportPack));
    partial void OnAllowExtraFilesChanged(bool value) => OnPropertyChanged(nameof(CanExportPack));
    partial void OnExportExtraFilesChanged(string value)
    {
        AllowExtraFiles = false;
        OnPropertyChanged(nameof(HasExtraFiles));
        OnPropertyChanged(nameof(CanExportPack));
    }

    partial void OnEditExportRulesChanged(bool value) => OnPropertyChanged(nameof(ShowExportChoices));
    partial void OnExportFormatIndexChanged(int value)
    {
        if (value != 0) ExportMrUpload = false;
        if (value == 2) ExportLauncher = false;
        OnPropertyChanged(nameof(ShowHostedOption));
        OnPropertyChanged(nameof(ShowUploadOption));
        OnPropertyChanged(nameof(CanIncludeLauncher));
    }
    partial void OnExportMrUploadChanged(bool value)
    {
        if (!value) return;
        ExportDontCheckHosted = false;
        ExportLauncher = false;
    }
    partial void OnExportDontCheckHostedChanged(bool value) { if (value) ExportMrUpload = false; }
    partial void OnExportLauncherChanged(bool value) { if (value) ExportMrUpload = false; }

    private async Task LoadExportChoicesAsync(GameInstance instance, CancellationToken ct)
    {
        ExportReady = false;
        var same = _exportInstance == instance.Id;
        var previous = same ? AllExportRows.ToDictionary(x => x.Choice.Key, x => x.Selected) : null;
        if (!same)
        {
            ExportRows = [];
            ResetExportConfig();
            _exportInstance = instance.Id;
        }
        try
        {
            var choices = await Task.Run(() => ModpackExportRules.GetChoices(instance, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (SelectedInstance?.Id != instance.Id) return;
            var children = choices.Where(x => x.Parent is not null).ToLookup(x => x.Parent);
            ExportChoiceRow Row(ExportChoice choice, IReadOnlyList<ExportChoiceRow>? nested = null)
            {
                var row = new ExportChoiceRow(choice, nested);
                if (previous?.TryGetValue(choice.Key, out var selected) == true) row.Selected = selected;
                return row;
            }
            ExportRows = choices.Where(x => x.Parent is null)
                .Select(x => Row(x, children[x.Key].Select(c => Row(c)).ToArray())).ToArray();
            ExportReady = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!ct.IsCancellationRequested) ShowToast($"无法读取导出选项：{ex.Message}", true);
        }
    }

    [RelayCommand]
    private void ResetExportConfig()
    {
        ExportPackName = SelectedInstance?.Name ?? "";
        ExportPackVersion = SelectedInstance?.ModpackVersion ?? "1.0.0";
        ExportFormatIndex = 0;
        ExportMrUpload = ExportDontCheckHosted = ExportLauncher = ExportLauncherCustom = false;
        EditExportRules = false;
        ExportPathHint = ExportRules = ExportExtraFiles = "";
        foreach (var row in AllExportRows) row.Selected = row.Choice.Selected;
    }

    private string CurrentExportRules() => EditExportRules ? ExportRules :
        ModpackExportRules.SelectedRules(AllExportRows.Select(r => r.Choice with { Selected = r.Selected }));

    [RelayCommand]
    private void ToggleExportRules()
    {
        if (!EditExportRules) ExportRules = CurrentExportRules();
        EditExportRules = !EditExportRules;
    }

    internal ModpackExportConfig CurrentExportConfig() => new(ExportPackName.Trim(), ExportPackVersion.Trim(),
        CurrentExportRules(), ExportExtraFiles.Trim(), ExportDontCheckHosted, ExportMrUpload, ExportPathHint,
        ExportLauncher, ExportLauncher && ExportLauncherCustom, (ModpackExportFormat)ExportFormatIndex);

    [RelayCommand]
    private async Task SaveExportConfigAsync()
    {
        var dialog = new LauncherPicker(PickerMode.Save) { Title = "保存导出配置", FileName = "export_config.txt", Filter = "导出配置 (*.txt)|*.txt" };
        if (await dialog.ShowAsync() != true) return;
        var temp = dialog.FileName + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temp, CurrentExportConfig().Serialize(), _lifetime.Token);
            File.Move(temp, dialog.FileName, true);
            ShowToast("已保存导出配置");
        }
        catch (Exception ex) { ShowToast(ex.Message, true); }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }

    [RelayCommand]
    private async Task OpenExportConfigAsync()
    {
        var dialog = new LauncherPicker(PickerMode.Open) { Title = "读取导出配置", Filter = "导出配置 (*.txt)|*.txt" };
        if (await dialog.ShowAsync()) await LoadExportConfigAsync(dialog.FileName);
    }

    internal async Task LoadExportConfigAsync(string path)
    {
        var id = SelectedInstance?.Id;
        try
        {
            if (new FileInfo(path).Length > 2 * 1024 * 1024) throw new InvalidDataException("导出配置文件过大。");
            var config = ModpackExportConfig.Parse(await File.ReadAllTextAsync(path, _lifetime.Token));
            if (id is null || SelectedInstance?.Id != id) return;
            ExportPackName = config.Name;
            ExportPackVersion = config.Version;
            ExportFormatIndex = (int)config.Format;
            ExportDontCheckHosted = config.DontCheckHostedAssets;
            ExportLauncher = CanIncludeLauncher && config.IncludeLauncher;
            ExportLauncherCustom = config.IncludeLauncherCustom;
            ExportMrUpload = ShowUploadOption && config.ModrinthUploadMode && !ExportDontCheckHosted;
            ExportRules = config.Rules;
            EditExportRules = true;
            ExportExtraFiles = string.Join(Environment.NewLine, ModpackExportRules.Lines(config.ExtraFiles));
            AllowExtraFiles = false;
            ExportPathHint = config.PackPath;
            ShowToast(HasExtraFiles ? "已读取导出配置，请确认追加内容后再导出。" : "已读取导出配置。");
        }
        catch (Exception ex) { ShowToast($"读取配置失败：{ex.Message}", true); }
    }

    [RelayCommand]
    private async Task AddExtraFileAsync()
    {
        var dialog = new LauncherPicker(PickerMode.Open) { Multiselect = true, Title = "将文件追加到整合包根目录" };
        if (await dialog.ShowAsync() == true)
            ExportExtraFiles = string.Join(Environment.NewLine, ModpackExportRules.Lines(ExportExtraFiles)
                .Concat(dialog.FileNames).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private async Task ExportModpackAsync()
    {
        if (!CanExportPack || SelectedInstance is not { } instance || instance.Id != _exportInstance) return;
        var options = CurrentExportConfig();
        var name = string.IsNullOrWhiteSpace(options.Name) ? instance.Name : options.Name;
        var version = string.IsNullOrWhiteSpace(options.Version) ? "1.0.0" : options.Version;
        try
        {
            var mr = options.Format == ModpackExportFormat.ModrinthMrpack && !options.IncludeLauncher;
            var ext = mr ? ".mrpack" : ".zip";
            var safeName = string.Concat((name + "-" + version).Split(Path.GetInvalidFileNameChars())).Trim();
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "modpack";
            var dlg = new LauncherPicker(PickerMode.Save)
            {
                Title = "导出整合包",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                FileName = safeName + ext, DefaultExt = ext, OverwritePrompt = true,
                Filter = mr
                    ? "Modrinth 整合包 (*.mrpack)|*.mrpack"
                    : "整合包压缩文件 (*.zip)|*.zip"
            };
            if (Path.IsPathFullyQualified(options.PackPath) && !options.PackPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var folder = Path.EndsInDirectorySeparator(options.PackPath) ? options.PackPath : Path.GetDirectoryName(options.PackPath);
                if (Directory.Exists(folder)) dlg.InitialDirectory = folder;
                if (Path.GetExtension(options.PackPath).Equals(ext, StringComparison.OrdinalIgnoreCase))
                    dlg.FileName = Path.GetFileName(options.PackPath);
            }
            if (await dlg.ShowAsync() != true || string.IsNullOrWhiteSpace(dlg.FileName) || instance.Id != SelectedInstance?.Id) return;

            if (BeginCancellableOperation("正在准备导出…", 1) is not { } cts) return;
            try
            {
                var outPath = dlg.FileName;
                var prog = new Progress<OperationProgress>(p =>
                {
                    if (_operationCts != cts) return;
                    OperationStage = p.Message ?? p.Stage;
                    if (p.Ratio is { } r) OperationPercent = Math.Max(OperationPercent, r * 100);
                });
                await _content.ExportModpackAsync(new ModpackExportRequest(
                    instance.Id, options.Format, name, version, outPath, Rules: options.Rules,
                    DontCheckHostedAssets: options.DontCheckHostedAssets, ModrinthUploadMode: options.ModrinthUploadMode,
                    AdditionalFiles: ModpackExportRules.Lines(options.ExtraFiles).ToImmutableArray(),
                    IncludeLauncher: options.IncludeLauncher, IncludeLauncherCustom: options.IncludeLauncherCustom), prog, cts.Token);
                if (SelectedInstance?.Id == instance.Id) ExportPathHint = outPath;
                var outDir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrWhiteSpace(outDir) && Directory.Exists(outDir))
                    await _content.OpenPathAsync(outDir);
                ShowToast($"整合包已导出：{Path.GetFileName(outPath)}");
            }
            catch (OperationCanceledException) { ShowToast("已取消整合包导出"); }
            finally { EndCancellableOperation(cts); }
        }
        catch (Exception ex) { ShowToast(ex.Message, isError: true); }
    }
}
