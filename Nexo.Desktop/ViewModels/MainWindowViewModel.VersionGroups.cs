using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;

namespace Nexo.Desktop.ViewModels;

public sealed class VersionGroupHeader(int number, int count, bool expanded, Action<bool> remember) : ObservableObject
{
    private bool _isExpanded = expanded;
    public int Number { get; } = number;
    public int Count { get; } = count;
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (SetProperty(ref _isExpanded, value)) remember(value); }
    }

    public string Label => UiText.Get(Number switch
    {
        0 => "已收藏", 1 => "隐藏版本", 2 => "模组版", 3 => "常规版", 4 => "不常用",
        5 => "愚人节", 6 => "错误版本", _ => "全部"
    });
    internal void UpdateLanguage() => OnPropertyChanged(nameof(Label));
}

public sealed partial class MainWindowViewModel
{
    private sealed class VersionGroupDescription(Dictionary<int, VersionGroupHeader> sections) : GroupDescription
    {
        public override object GroupNameFromItem(object item, int level, CultureInfo culture) =>
            sections[InstanceCatalog.Order((GameInstance)item)];
    }

    private readonly Dictionary<int, bool> _versionExpansion = [];
    private string? _groupedRoot;
    private bool _groupSearchActive;
    private int _groupFilter = -1;
    public ICollectionView? VersionRows { get; private set; }
    internal VersionGroupHeader[] VersionSections { get; private set; } = [];

    // Keep the list and both drop-down selectors independent. Grouping a shared collection
    // view would also group download destinations and reset their selected value.
    private void GroupVersionList(ImmutableArray<GameInstance> games, bool itemsChanged)
    {
        var search = !string.IsNullOrWhiteSpace(InstanceSearch);
        var changedRoot = !string.Equals(_groupedRoot, GlobalMinecraftDir, StringComparison.OrdinalIgnoreCase);
        if (!changedRoot && !itemsChanged && _groupFilter == InstanceCategoryFilter && _groupSearchActive == search) return;
        if (changedRoot) _versionExpansion.Clear();
        _groupedRoot = GlobalMinecraftDir;
        _groupSearchActive = search;
        _groupFilter = InstanceCategoryFilter;
        if (games.Length == 0)
        {
            VersionSections = [];
            VersionRows = null;
        }
        else
        {
            var counts = games.CountBy(InstanceCatalog.Order).ToArray();
            var sections = new Dictionary<int, VersionGroupHeader>();
            var root = _groupedRoot;
            foreach (var (number, count) in counts)
            {
                var expanded = counts.Length == 1 || search || _versionExpansion.GetValueOrDefault(number, number is not (4 or 5 or 6));
                sections[number] = new(number, count, expanded, value =>
                {
                    if (!search && root == _groupedRoot) _versionExpansion[number] = value;
                });
            }
            VersionSections = sections.Values.ToArray();
            var rows = new ListCollectionView(games.ToArray());
            rows.GroupDescriptions.Add(new VersionGroupDescription(sections));
            VersionRows = rows;
        }
        OnPropertyChanged(nameof(VersionRows));
    }
}
