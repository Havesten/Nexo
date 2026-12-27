using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long _availableMemory;
    private (Guid Id, int Count)? _memoryMods;

    [ObservableProperty] private double _effectiveMemoryGb = 4;
    [ObservableProperty] private bool _memoryTooHigh;
    [ObservableProperty] private bool _memoryLimitedByJava;
    [ObservableProperty] private int _memoryMaximumTick = 33;
    [ObservableProperty] private bool _canEditInitialHeap;

    public int InstanceMemoryTick
    {
        get => VersionSetupService.MemoryTick(VerMaxMemoryGb);
        set => VerMaxMemoryGb = TickGb(value);
    }

    public int InstanceInitialTick
    {
        get => VersionSetupService.MemoryTick(VerInitialMemoryGb);
        set => VerInitialMemoryGb = value <= 0 ? 0 : TickGb(value);
    }

    public int GlobalMemoryTick
    {
        get => VersionSetupService.MemoryTick(GlobalMaxMemGb);
        set => GlobalMaxMemGb = TickGb(value);
    }

    private static double TickGb(int value) => Math.Round(VersionSetupService.TickToMemoryMb(value) / 1024d, 1);

    public GridLength RamUsedStar => new(RamUsedGb, GridUnitType.Star);
    public GridLength RamGameStar => new(Math.Min(EffectiveMemoryGb, Math.Max(0, RamTotalGb - RamUsedGb)), GridUnitType.Star);
    public GridLength RamFreeStar => new(RamFreeGb, GridUnitType.Star);

    internal async Task RefreshMemoryPreviewAsync()
    {
        if (_lifetime.IsCancellationRequested) return;
        try
        {
            var snapshot = await _setups.GetMemorySnapshotAsync(_lifetime.Token);
            if (!_lifetime.IsCancellationRequested) ApplyMemorySnapshot(snapshot);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    internal void ApplyMemorySnapshot(MemorySnapshot snapshot)
    {
        _availableMemory = Math.Max(0, snapshot.TotalBytes - snapshot.SystemUsedBytes);
        var total = Math.Max(0.3, Math.Round(snapshot.TotalGb, 1));
        var available = Math.Clamp(Math.Round(_availableMemory / 1073741824d, 1), 0, total);
        var used = Math.Round(total - available, 1);
        var changed = total != RamTotalGb || used != RamUsedGb;
        RamTotalGb = total;
        RamUsedGb = used;
        MemoryMaximumTick = Math.Max(1, VersionSetupService.MemoryTick(total));
        RecalculateMemory(changed);
    }

    private bool SelectedJavaIs32Bit(bool global = false)
    {
        var java = !global && !string.IsNullOrEmpty(VerJavaPath)
            ? JavaRuntimes.FirstOrDefault(j => j.IsEnabled && j.ExecutablePath.Equals(VerJavaPath, StringComparison.OrdinalIgnoreCase)) : null;
        java ??= JavaRuntimes.FirstOrDefault(j => j.IsEnabled && j.IsPreferred);
        if (java == null && !global && SelectedInstance is { } instance && JavaRuntimes.Count > 0)
        {
            var (min, max) = Core.Java.JavaManagerService.ResolveJavaVersionRange(instance.GameVersion, instance.Loaders);
            java = Core.Java.JavaManagerService.SelectBestJavaFromPool(JavaRuntimes, min, max);
        }
        return java?.Architecture.Equals("x86", StringComparison.OrdinalIgnoreCase) == true;
    }

    private void RecalculateMemory(bool systemChanged = false)
    {
        if (GlobalSettings is null || RamTotalGb <= 0) return;
        var global = IsSettingsPage && IsSetupLaunch;
        var launch = GlobalSettings.Launch;
        if (global)
            launch = launch with
            {
                DefaultMemoryMode = IsGlobalCustomMem ? MemoryAllocationMode.Custom : MemoryAllocationMode.Auto,
                DefaultMaxMemoryMb = ToHeapMb(GlobalMaxMemGb),
                DefaultJvmPrefixArgs = GlobalDefaultJvmPrefix,
                LockMemory = GlobalLockMemory
            };
        var setup = new VersionSetup(
            MemoryMode: global || VerMemoryModeIndex == 0 ? MemoryAllocationMode.FollowGlobal :
                IsCustomMemoryMode ? MemoryAllocationMode.Custom : MemoryAllocationMode.Auto,
            MaxMemoryMb: ToHeapMb(VerMaxMemoryGb),
            JvmPrefixArgs: global ? null : VerJvmPrefix);
        var is32Bit = SelectedJavaIs32Bit(global);
        var count = _memoryMods is { } cached && cached.Id == SelectedInstance?.Id ? cached.Count : SelectedInstance?.ModCount ?? 0;
        var mb = VersionSetupService.MemoryLimitMb(SelectedInstance, setup, launch, _availableMemory, count, is32Bit);
        var gb = Math.Round(mb / 1024d, 1);
        CanEditInitialHeap = !launch.LockMemory && (global ? IsGlobalCustomMem : IsCustomMemoryMode)
            && !InstanceService.HasExplicitInitialMemory(setup, launch);
        MemoryTooHigh = gb > RamTotalGb * 0.75;
        MemoryLimitedByJava = is32Bit && mb == 1024;
        if (!systemChanged && gb == EffectiveMemoryGb) return;
        EffectiveMemoryGb = gb;
        RamFreeGb = Math.Max(0, Math.Round(RamTotalGb - RamUsedGb - gb, 1));
        OnPropertyChanged(nameof(RamUsedStar));
        OnPropertyChanged(nameof(RamGameStar));
        OnPropertyChanged(nameof(RamFreeStar));
    }

    private static int ToHeapMb(double gb) => (int)Math.Floor(Math.Clamp(gb, 0.3, 256) * 1024);

    partial void OnVerMaxMemoryGbChanged(double value)
    {
        OnPropertyChanged(nameof(InstanceMemoryTick));
        RecalculateMemory();
    }

    partial void OnVerInitialMemoryGbChanged(double value) => OnPropertyChanged(nameof(InstanceInitialTick));
    partial void OnGlobalMaxMemGbChanged(double value)
    {
        OnPropertyChanged(nameof(GlobalMemoryTick));
        RecalculateMemory();
    }

    partial void OnVerMemoryModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsCustomMemoryMode));
        RecalculateMemory();
    }

    partial void OnGlobalMemModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsGlobalCustomMem));
        RecalculateMemory();
    }

    partial void OnVerJavaPathChanged(string value) => RecalculateMemory();
    partial void OnVerJvmPrefixChanged(string value) => RecalculateMemory();
    partial void OnGlobalDefaultJvmPrefixChanged(string value) => RecalculateMemory();
    partial void OnGlobalLockMemoryChanged(bool value) => RecalculateMemory();
}
