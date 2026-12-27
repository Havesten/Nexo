using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Nexo.Core.Contracts.Downloads;

namespace Nexo.Desktop.ViewModels;

/// <summary>
/// Represents a PCL-style collapsible Minecraft version category card
/// (最新版本 / 正式版 / 快照版 / 远古版 / 愚人节版).
/// </summary>
public sealed partial class GameVersionGroup : ObservableObject
{
    public string Key { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public ObservableCollection<ResourceSearchItem> Versions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandGlyph))]
    private bool _isExpanded;

    public string ExpandGlyph => IsExpanded ? "▴" : "▾";
    public string CountLabel => $"{Versions.Count} 个版本";

    public GameVersionGroup(string key, string title, string subtitle, bool isExpanded, IEnumerable<ResourceSearchItem> versions)
    {
        Key = key;
        Title = title;
        Subtitle = subtitle;
        _isExpanded = isExpanded;
        foreach (var v in versions) Versions.Add(v);
    }
}

internal static class GameVersionClassifier
{
    public static bool IsAprilFools(GameVersionManifestItem item) =>
        Core.Minecraft.InstanceCatalog.IsAprilFools(item.Id, item.ReleaseTime, item.Type);

    public static bool IsOldVersion(GameVersionManifestItem item) =>
        string.Equals(item.Type, "old_beta", StringComparison.OrdinalIgnoreCase)
        || string.Equals(item.Type, "old_alpha", StringComparison.OrdinalIgnoreCase);
}
