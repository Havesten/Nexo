using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Instances;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const string AutomaticJava = "跟随全局（自动选择最佳 Java）";
    private bool _syncingVersionSetup;
    private bool _reviewingArguments;
    private long _editRevision;
    private DispatcherTimer? _versionSaveTimer;
    private readonly Dictionary<Guid, SetupEdits> _versionEdits = [];
    public bool CanEditVersionSettings => _loadedSetupId is { } id && SelectedInstance?.Id == id;

    private sealed class SetupEdits
    {
        public readonly Dictionary<string, Func<VersionSetup, VersionSetup>> Fields = [];
        public Task<VersionSetup>? Write;
        public long Revision;
        public long Writing;
    }

    private void SelectVersionJava(string? path)
    {
        var selected = string.IsNullOrWhiteSpace(path) ? AutomaticJava : path;
        if (!JavaChoices.Contains(selected)) JavaChoices.Add(selected);
        VerJavaPath = selected;
    }

    private void LoadVersionForm(Guid id, VersionSetup setup, int patchRevision)
    {
        _syncingVersionSetup = true;
        try
        {
            _reviewingArguments = false;
            VerIsolationIndex = setup.Isolation switch { IsolationMode.Enabled => 1, IsolationMode.Disabled => 2, _ => 0 };
            SelectVersionJava(setup.JavaExecutablePath);
            VerWindowTitle = setup.WindowTitle ?? "";
            VerKeepOriginalTitle = setup.KeepOriginalWindowTitle;
            VerWindowModeIndex = setup.WindowMode switch { WindowResolutionMode.Maximized => 1, WindowResolutionMode.Fullscreen => 2, WindowResolutionMode.Custom => 3, WindowResolutionMode.Launcher => 4, _ => 0 };
            VerWindowWidth = setup.WindowWidth;
            VerWindowHeight = setup.WindowHeight;
            VerCustomInfo = setup.CustomVersionInfo ?? "";
            VerMemoryModeIndex = setup.MemoryMode switch { MemoryAllocationMode.FollowGlobal => 0, MemoryAllocationMode.Auto => 1, _ => 2 };
            VerMaxMemoryGb = Math.Round(Math.Clamp(setup.MaxMemoryMb / 1024d, 0.3, 256), 1);
            VerInitialMemoryGb = setup.InitialMemoryMb is > 0 ? Math.Round(Math.Clamp(setup.InitialMemoryMb.Value / 1024d, 0, 256), 1) : 0;
            RecalculateMemory();
            VerExtraClasspath = setup.ExtraClasspath ?? "";
            VerUseDebugLog4j = setup.UseDebugLog4j;
            VerDisableJavaWrapper = setup.DisableJavaWrapper;
            VerDisableLegacyFix = setup.DisableLegacyFix;
            VerDisableLwjglUnsafeAgent = setup.DisableLwjglUnsafeAgent;
            VerAutoJoinServer = setup.AutoJoinServer ?? "";
            VerRendererIndex = (setup.Renderer ?? "").Trim().ToLowerInvariant() switch
            {
                "zink" or "vulkan" => 1,
                "angle" => 2,
                "llvmpipe" or "software" => 3,
                "d3d12" => 4,
                "native" => 5,
                _ => 0
            };
            ImportedOptions = setup.PendingImport;
            if (patchRevision == _gamePatchRevision) InstalledGamePatch = setup.CorePatch;
            VerJvmPrefix = setup.JvmPrefixArgs ?? "";
            VerGameSuffix = setup.GameSuffixArgs ?? "";
            VerPreLaunchCmd = setup.PreLaunchCommand ?? "";
            VerWaitPreCmd = setup.WaitPreLaunchCommand;
            VerDisableVerify = setup.DisableFileVerification;
            VerIgnoreJavaCheck = setup.IgnoreJavaCompatibility;
            VerDisableModUpdate = setup.DisableModUpdateCheck;
            SetLocalUpdatePolicy(setup);
            _loadedSetupId = id;
            ShowHomeOverride(setup.Home);
            OnPropertyChanged(nameof(CanEditVersionSettings));
        }
        finally { _syncingVersionSetup = false; }
    }

    private static Func<VersionSetup, VersionSetup> Edit<T>(T value, Func<VersionSetup, T, VersionSetup> set) =>
        setup => set(setup, value);

    private void TrackVersionSetting(object? sender, PropertyChangedEventArgs args)
    {
        if (_syncingVersionSetup || _loadedSetupId is not { } id || SelectedInstance?.Id != id ||
            ActiveInstanceTab != "setup" || args.PropertyName is not { } name ||
            !name.StartsWith("Ver", StringComparison.Ordinal) || _lifetime.IsCancellationRequested) return;
        // Reviewing a pack never authorizes its commands. Only an explicit save commits those fields.
        if (_reviewingArguments && name is nameof(VerJvmPrefix) or nameof(VerGameSuffix) or nameof(VerPreLaunchCmd)) return;
        var change = VersionFieldChange(name);
        if (change is not null) QueueVersionEdit(id, name, change);
    }

    // Snapshot one field at a time. Never read a live control after the user switched versions.
    private Func<VersionSetup, VersionSetup>? VersionFieldChange(string name) => name switch
    {
        nameof(VerIsolationIndex) => Edit((IsolationMode)Math.Clamp(VerIsolationIndex, 0, 2), static (s, v) => s with { Isolation = v }),
        nameof(VerJavaPath) => Edit(VerJavaPath == AutomaticJava || string.IsNullOrWhiteSpace(VerJavaPath) ? null : VerJavaPath, static (s, v) => s with { JavaExecutablePath = v }),
        nameof(VerWindowTitle) => Edit(VerWindowTitle, static (s, v) => s with { WindowTitle = v }),
        nameof(VerKeepOriginalTitle) => Edit(VerKeepOriginalTitle, static (s, v) => s with { KeepOriginalWindowTitle = v }),
        nameof(VerWindowModeIndex) => Edit((WindowResolutionMode)Math.Clamp(VerWindowModeIndex, 0, 4), static (s, v) => s with { WindowMode = v }),
        nameof(VerWindowWidth) => Edit(Math.Max(100, VerWindowWidth), static (s, v) => s with { WindowWidth = v }),
        nameof(VerWindowHeight) => Edit(Math.Max(100, VerWindowHeight), static (s, v) => s with { WindowHeight = v }),
        nameof(VerCustomInfo) => Edit(VerCustomInfo, static (s, v) => s with { CustomVersionInfo = v }),
        nameof(VerMemoryModeIndex) => Edit((MemoryAllocationMode)Math.Clamp(VerMemoryModeIndex, 0, 2), static (s, v) => s with { MemoryMode = v }),
        nameof(VerMaxMemoryGb) => Edit(ToHeapMb(VerMaxMemoryGb), static (s, v) => s with { MaxMemoryMb = v }),
        nameof(VerInitialMemoryGb) => Edit(VerInitialMemoryGb > 0 ? ToHeapMb(VerInitialMemoryGb) : (int?)null, static (s, v) => s with { InitialMemoryMb = v }),
        nameof(VerAutoJoinServer) => Edit(VerAutoJoinServer, static (s, v) => s with { AutoJoinServer = v }),
        nameof(VerRendererIndex) => Edit(VerRendererIndex switch
            {
                1 => "zink", 2 => "angle", 3 => "llvmpipe", 4 => "d3d12", 5 => "native", _ => null
            }, static (s, v) => s with { Renderer = v }),
        nameof(VerJvmPrefix) => Edit(VerJvmPrefix, static (s, v) => s with { JvmPrefixArgs = v }),
        nameof(VerGameSuffix) => Edit(VerGameSuffix, static (s, v) => s with { GameSuffixArgs = v }),
        nameof(VerExtraClasspath) => Edit(string.IsNullOrWhiteSpace(VerExtraClasspath) ? null : VerExtraClasspath.Trim(), static (s, v) => s with { ExtraClasspath = v }),
        nameof(VerPreLaunchCmd) => Edit(VerPreLaunchCmd, static (s, v) => s with { PreLaunchCommand = v }),
        nameof(VerWaitPreCmd) => Edit(VerWaitPreCmd, static (s, v) => s with { WaitPreLaunchCommand = v }),
        nameof(VerDisableVerify) => Edit(VerDisableVerify, static (s, v) => s with { DisableFileVerification = v }),
        nameof(VerIgnoreJavaCheck) => Edit(VerIgnoreJavaCheck, static (s, v) => s with { IgnoreJavaCompatibility = v }),
        nameof(VerDisableModUpdate) => Edit(VerDisableModUpdate, static (s, v) => s with { DisableModUpdateCheck = v }),
        nameof(VerUseDebugLog4j) => Edit(VerUseDebugLog4j, static (s, v) => s with { UseDebugLog4j = v }),
        nameof(VerDisableJavaWrapper) => Edit(VerDisableJavaWrapper, static (s, v) => s with { DisableJavaWrapper = v }),
        nameof(VerDisableLegacyFix) => Edit(VerDisableLegacyFix, static (s, v) => s with { DisableLegacyFix = v }),
        nameof(VerDisableLwjglUnsafeAgent) => Edit(VerDisableLwjglUnsafeAgent, static (s, v) => s with { DisableLwjglUnsafeAgent = v }),
        _ => null
    };

    private void QueueVersionEdit(Guid id, string name, Func<VersionSetup, VersionSetup> change)
    {
        if (!_versionEdits.TryGetValue(id, out var draft)) _versionEdits.Add(id, draft = new());
        draft.Fields[name] = change;
        draft.Revision = ++_editRevision;
        if (_versionSaveTimer is null)
        {
            _versionSaveTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
            _versionSaveTimer.Tick += (_, _) =>
            {
                _versionSaveTimer.Stop();
                if (_loadedSetupId is { } current) _ = SaveVersionInBackgroundAsync(current);
            };
        }
        _versionSaveTimer.Stop();
        _versionSaveTimer.Start();
    }

    private Task<VersionSetup> BeginVersionWrite(Guid id, SetupEdits draft)
    {
        if (draft.Writing == draft.Revision && draft.Write is { IsFaulted: false, IsCanceled: false } write) return write;
        var changes = draft.Fields.Values.ToArray();
        var heapChanged = draft.Fields.ContainsKey(nameof(VerMaxMemoryGb)) || draft.Fields.ContainsKey(nameof(VerInitialMemoryGb));
        draft.Writing = draft.Revision;
        return draft.Write = _setups.UpdateAsync(id, setup =>
        {
            foreach (var apply in changes) setup = apply(setup);
            if (heapChanged && setup.InitialMemoryMb > setup.MaxMemoryMb)
                setup = setup with { InitialMemoryMb = setup.MaxMemoryMb };
            return setup;
        });
    }

    private async Task FlushVersionEditsAsync(Guid id)
    {
        // An input event may arrive while awaiting the disk write. A launch, clone or
        // repair must observe the newest fields, even when it joined an autosave.
        while (!_lifetime.IsCancellationRequested && _versionEdits.TryGetValue(id, out var draft))
        {
            var write = BeginVersionWrite(id, draft);
            var setup = await write;
            if (_lifetime.IsCancellationRequested) return;
            if (_versionEdits.GetValueOrDefault(id) != draft || draft.Write != write ||
                draft.Writing != draft.Revision) continue;
            _versionEdits.Remove(id);
            if (SelectedInstance?.Id == id) SetLocalUpdatePolicy(setup);
            if (draft.Fields.ContainsKey(nameof(VerIsolationIndex))) await RescanInstancesAsync(_lifetime.Token);
        }
    }

    private async Task SaveVersionInBackgroundAsync(Guid id)
    {
        try { await FlushVersionEditsAsync(id); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(UiText.Text("版本设置保存失败，{0}", ex.Message), true); }
    }

    private void FinishVersionWrites()
    {
        _versionSaveTimer?.Stop();
        // OnExit runs on the dispatcher. Only wait for the storage operation, never a UI continuation.
        foreach (var (id, draft) in _versionEdits)
        {
            try { BeginVersionWrite(id, draft).GetAwaiter().GetResult(); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("Version settings: {0}", ex.Message); }
        }
        _versionEdits.Clear();
    }

    [RelayCommand]
    private async Task SaveVersionSetupAsync()
    {
        if (SelectedInstance is not { } target || target.Id != _loadedSetupId ||
            ConfirmGamePatchCommand.IsRunning || RemoveGamePatchCommand.IsRunning || ResetVersionSetupCommand.IsRunning) return;
        try
        {
            if (_reviewingArguments)
            {
                foreach (var field in new[] { nameof(VerJvmPrefix), nameof(VerGameSuffix), nameof(VerPreLaunchCmd) })
                    QueueVersionEdit(target.Id, field, VersionFieldChange(field)!);
                QueueVersionEdit(target.Id, nameof(ImportedOptions), static s => s with { PendingImport = null });
                _reviewingArguments = false;
            }
            await FlushVersionEditsAsync(target.Id);
            ShowToast($"已保存「{target.Name}」的独立版本设置");
        }
        catch (Exception ex) { ShowToast(UiText.Text("版本设置保存失败，{0}", ex.Message), true); }
    }

    [RelayCommand]
    private async Task ResetVersionSetupAsync()
    {
        if (SelectedInstance is not { } target || target.Id != _loadedSetupId || SaveVersionSetupCommand.IsRunning ||
            ConfirmGamePatchCommand.IsRunning || RemoveGamePatchCommand.IsRunning) return;
        _versionEdits.Remove(target.Id);
        _loadedSetupId = null;
        ++_editRevision;
        OnPropertyChanged(nameof(CanEditVersionSettings));
        try
        {
            // Reset launch preferences only. A core patch belongs to the installed game,
            // and unreviewed pack arguments must remain inactive until explicitly accepted.
            await _setups.UpdateAsync(target.Id, s => new VersionSetup(CorePatch: s.CorePatch, PendingImport: s.PendingImport, Home: s.Home));
            await RescanInstancesAsync();
            ShowToast("已恢复当前实例的默认设置");
        }
        catch (Exception ex) { ShowToast(UiText.Text("版本设置保存失败，{0}", ex.Message), true); }
        finally { if (SelectedInstance?.Id == target.Id) await LoadSelectedInstanceDetailsAsync(); }
    }
}
