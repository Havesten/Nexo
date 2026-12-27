using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Settings;

namespace Nexo.Desktop.ViewModels;

// Only the overview uses the temporary layout. The settings always show the saved choices.
public readonly record struct HomeLayout(HomeModule Hidden)
{
    public bool Actions => !Hidden.HasFlag(HomeModule.Actions);
    public bool Tools => !Hidden.HasFlag(HomeModule.Tools);
    public bool Memory => !Hidden.HasFlag(HomeModule.Memory);
    public bool Mods => !Hidden.HasFlag(HomeModule.Mods);
    public bool Saves => !Hidden.HasFlag(HomeModule.Saves);
    public bool Details => !Hidden.HasFlag(HomeModule.Details);
    public bool Folders => !Hidden.HasFlag(HomeModule.Folders);
    public bool Worlds => !Hidden.HasFlag(HomeModule.Worlds);
    public bool Servers => !Hidden.HasFlag(HomeModule.Servers);
    public bool AnyStats => Memory || Mods || Saves;
    public bool ShowSideCard => Folders;
}

public sealed partial class MainWindowViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverviewLayout))]
    private bool _homeRevealed;

    private HomePreferences? _versionHome;
    private HomePreferences HomeChoice => _versionHome ?? new(CurrentAppearance.HiddenHomeModules, CurrentAppearance.HomeOrder);
    public HomeLayout OverviewLayout => new(HomeRevealed ? HomeModule.None : HomeChoice.Hidden);
    public bool HasHiddenHomeModules => HomeChoice.Hidden != HomeModule.None;
    public string HomeSectionOrder => HomePreferences.SafeOrder(HomeChoice.Order);
    public HomeSectionChoice[] HomeSections => HomeSectionOrder.Select((c, i) => new HomeSectionChoice(c, i)).ToArray();
    public bool HasCustomHomeOrder => HomeSectionOrder != HomePreferences.DefaultOrder;

    public bool VersionHome
    {
        get => _versionHome != null;
        set
        {
            if (_syncingSettings || value == VersionHome || !CanEditVersionSettings || SelectedInstance is not { } target) return;
            SaveHomeOverride(target.Id, value ? HomeChoice : null);
        }
    }

    private void SaveHomeOverride(Guid id, HomePreferences? choice)
    {
        QueueVersionEdit(id, nameof(VersionHome), s => s with { Home = choice });
        ShowHomeOverride(choice);
    }

    private void ShowHomeOverride(HomePreferences? choice)
    {
        if (choice != null) choice = choice with { Hidden = choice.Hidden & HomeModule.All,
            Order = HomePreferences.SafeOrder(choice.Order) };
        if (_versionHome == choice) return;
        _versionHome = choice;
        OnPropertyChanged(nameof(VersionHome));
        RefreshHomeModules();
    }

    private void ChangeHome(HomePreferences next)
    {
        if (_syncingSettings || next == HomeChoice) return;
        if (VersionHome)
        {
            if (CanEditVersionSettings && SelectedInstance is { } target) SaveHomeOverride(target.Id, next);
            return;
        }
        SetWindowPreference(a => a with { HiddenHomeModules = next.Hidden, HomeOrder = next.Order });
    }

    private void SetHomeModule(HomeModule module, bool enabled) =>
        ChangeHome(HomeChoice with { Hidden = enabled ? HomeChoice.Hidden & ~module : HomeChoice.Hidden | module });

    internal void MoveHomeSection(char key, int index)
    {
        var order = HomeSectionOrder;
        var from = order.IndexOf(key);
        if (from < 0 || index < 0 || index >= order.Length || index == from) return;
        ChangeHome(HomeChoice with { Order = order.Remove(from, 1).Insert(index, key.ToString()) });
    }

    [RelayCommand]
    private void ResetHomeOrder() => ChangeHome(HomeChoice with { Order = HomePreferences.DefaultOrder });

    public bool HomeWorlds
    {
        get => !HomeChoice.Hidden.HasFlag(HomeModule.Worlds);
        set => SetHomeModule(HomeModule.Worlds, value);
    }
    public bool HomeServers
    {
        get => !HomeChoice.Hidden.HasFlag(HomeModule.Servers);
        set => SetHomeModule(HomeModule.Servers, value);
    }

    public bool HomeActions
    {
        get => !HomeChoice.Hidden.HasFlag(HomeModule.Actions);
        set => SetHomeModule(HomeModule.Actions, value);
    }
    public bool HomeTools
    {
        get => !HomeChoice.Hidden.HasFlag(HomeModule.Tools);
        set => SetHomeModule(HomeModule.Tools, value);
    }
    public bool HomeMemory
    {
        get => !HomeChoice.Hidden.HasFlag(HomeModule.Memory);
        set => SetHomeModule(HomeModule.Memory, value);
    }
    public bool HomeMods
    {
        get => !HomeChoice.Hidden.HasFlag(HomeModule.Mods);
        set => SetHomeModule(HomeModule.Mods, value);
    }
    public bool HomeSaves
    {
        get => !HomeChoice.Hidden.HasFlag(HomeModule.Saves);
        set => SetHomeModule(HomeModule.Saves, value);
    }
    public bool HomeDetails
    {
        get => !HomeChoice.Hidden.HasFlag(HomeModule.Details);
        set => SetHomeModule(HomeModule.Details, value);
    }
    public bool HomeFolders
    {
        get => !HomeChoice.Hidden.HasFlag(HomeModule.Folders);
        set => SetHomeModule(HomeModule.Folders, value);
    }

    private void RefreshHomeModules()
    {
        RestoreHomeModules();
        OnPropertyChanged(nameof(OverviewLayout));
        OnPropertyChanged(nameof(HasHiddenHomeModules));
        OnPropertyChanged(nameof(HomeActions));
        OnPropertyChanged(nameof(HomeTools));
        OnPropertyChanged(nameof(HomeMemory));
        OnPropertyChanged(nameof(HomeMods));
        OnPropertyChanged(nameof(HomeSaves));
        OnPropertyChanged(nameof(HomeDetails));
        OnPropertyChanged(nameof(HomeFolders));
        OnPropertyChanged(nameof(HomeServers));
        OnPropertyChanged(nameof(HomeWorlds));
        OnPropertyChanged(nameof(HomeSections));
        OnPropertyChanged(nameof(HomeSectionOrder));
        OnPropertyChanged(nameof(HasCustomHomeOrder));
        RefreshHomePlay();
    }

    partial void OnActiveSubpageChanged(string value)
    {
        RestoreHomeModules();
        RefreshHomePlay();
    }

    private void RestoreHomeModules() => HomeRevealed = false;

    internal bool CanToggleHomeModules => ShowLaunchMainPage && IsOverviewTab && HasHiddenHomeModules;

    [RelayCommand]
    private void ToggleHomeModules()
    {
        if (!CanToggleHomeModules) return;
        HomeRevealed = !HomeRevealed;
        RefreshHomePlay();
        if (HomeRevealed && !HomeMemory) _ = LoadSelectedInstanceDetailsAsync();
    }

    [RelayCommand]
    private void ShowAllHomeModules() =>
        ChangeHome(HomeChoice with { Hidden = HomeModule.None });
}

public sealed record HomeSectionChoice(char Key, int Index)
{
    public bool CanMoveUp => Index > 0;
    public bool CanMoveDown => Index + 1 < HomePreferences.DefaultOrder.Length;
    public string Name => UiText.Get(Key switch
    {
        'R' => "最近游玩", 'T' => "版本工具", 'S' => "版本概览", _ => "版本信息"
    });
}
