using System.IO;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Minecraft;
using Nexo.Core.Storage;

namespace Nexo.Desktop.ViewModels;

public sealed record HomePlayChoice(Guid InstanceId, string Name, string? World, string? Server, bool Continue)
{
    public string Label => UiText.Get(Continue ? "继续游戏" : World != null ? "最近存档" : "常用服务器");
    internal string Key => HomeHistory.Key(World, Server);
}

// Only remember a bounded history of explicit quick launches. Resolve every
// target from this version's current saves and servers.dat, never from history.
internal static class HomeHistory
{
    internal static string Key(string? world, string? server)
    {
        var input = world == null ? "server|" + server?.Trim().ToUpperInvariant() : "world|" + world;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    private static string Document(Guid id) => Path.Combine(NexoPaths.DataRoot, "home-history", id.ToString("N"));
    private static string[] Parse(string? doc) => doc is { Length: > 0 and <= 2080 }
        ? doc.Split(',').Where(s => s.Length == 64 && s.All(char.IsAsciiHexDigit)).Take(32).ToArray() : [];

    internal static string[] Read(Guid id) => Parse(LauncherStore.Read(Document(id)));

    internal static void Record(Guid id, string? world, string? server)
    {
        if (string.IsNullOrWhiteSpace(world) == string.IsNullOrWhiteSpace(server)) return;
        var path = Document(id);
        LauncherStore.Transaction(doc =>
        {
            var list = Parse(doc.Read(path)).Take(31).Prepend(Key(world, server));
            doc.Write(path, string.Join(',', list));
            return true;
        });
    }

    internal static HomePlayChoice[] Select(Guid id, IEnumerable<WorldSaveEntry> saves,
        IEnumerable<ServerEntry> servers, IReadOnlyList<string> history)
    {
        var scores = new Dictionary<string, (int Count, int Index)>(StringComparer.Ordinal);
        for (int i = history.Count - 1; i >= 0; --i)
            scores[history[i]] = (scores.GetValueOrDefault(history[i]).Count + 1, i);
        var worlds = saves.OrderByDescending(w => w.LastPlayed ?? w.LastModified)
            .Select(w => new HomePlayChoice(id, w.Name, Path.GetFileName(Path.TrimEndingDirectorySeparator(w.DirectoryPath)), null, false))
            .Where(w => !string.IsNullOrWhiteSpace(w.World));
        var multiplayer = servers.Where(s => s.Address.Length is > 0 and <= 255 && !s.Address.Any(char.IsControl))
            .DistinctBy(s => s.Address, StringComparer.OrdinalIgnoreCase)
            .Select(s => new HomePlayChoice(id, string.IsNullOrWhiteSpace(s.Name) ? s.Address : s.Name, null, s.Address, false))
            .Select(s => (Value: s, Score: scores.GetValueOrDefault(s.Key)))
            .OrderByDescending(x => x.Score.Count).ThenBy(x => x.Score.Index).Select(x => x.Value);
        var last = history.FirstOrDefault();
        var result = worlds.OrderByDescending(w => w.Key == last).Take(2)
            .Concat(multiplayer.OrderByDescending(s => s.Key == last).Take(2))
            .Select(c => c with { Continue = c.Key == last }).OrderByDescending(c => c.Continue).ToArray();
        return result;
    }
}

public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _homeRequest;
    [ObservableProperty] private HomePlayChoice[] _homePlay = [];

    private async Task EnsureHomeSettingsAsync()
    {
        if (CanEditVersionSettings || SelectedInstance is not { } target || _lifetime.IsCancellationRequested) return;
        try
        {
            var rev = _editRevision;
            var patch = _gamePatchRevision;
            await FlushVersionEditsAsync(target.Id);
            var setup = await _setups.GetAsync(target.Id, _lifetime.Token);
            if (!CanEditVersionSettings && SelectedInstance?.Id == target.Id && IsSetupUi && IsSettingsPage && rev == _editRevision)
                LoadVersionForm(target.Id, setup, patch);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { _diag.Record("WARN", "Home", ex.GetType().Name); }
    }

    private void StopHomePlay()
    {
        _homeRequest?.Cancel();
        if (HomePlay.Length > 0) HomePlay = [];
    }

    private void RefreshHomePlay()
    {
        _homeRequest?.Cancel();
        if (!ShowLaunchMainPage || !IsOverviewTab || IsVersionSelectSubpage || SelectedInstance is not { } game ||
            _lifetime.IsCancellationRequested)
        {
            StopHomePlay();
            return;
        }
        var layout = OverviewLayout;
        var worlds = layout.Worlds && InstanceService.SupportsQuickPlay(game.GameVersion, game.ReleasedAt.UtcDateTime);
        if (HomePlay.Any(c => c.InstanceId != game.Id || (c.World != null ? !worlds : !layout.Servers)))
            HomePlay = [];
        if (worlds || layout.Servers) _ = LoadHomePlayAsync(game, worlds, layout.Servers);
    }

    private async Task LoadHomePlayAsync(GameInstance game, bool worlds, bool servers)
    {
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _homeRequest = owner;
        var ct = owner.Token;
        try
        {
            await Task.Delay(150, ct);
            IReadOnlyList<WorldSaveEntry> saves = [];
            IReadOnlyList<ServerEntry> addresses = [];
            if (worlds)
            {
                try { saves = await _content.GetSaveTargetsAsync(game.Id, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _diag.Record("WARN", "HomeSaves", ex.GetType().Name); }
            }
            ct.ThrowIfCancellationRequested();
            if (servers)
            {
                try { addresses = await _content.GetServersAsync(game.Id, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _diag.Record("WARN", "HomeServers", ex.GetType().Name); }
            }
            var choices = saves.Count == 0 && addresses.Count == 0 ? [] :
                await Task.Run(() => HomeHistory.Select(game.Id, saves, addresses, HomeHistory.Read(game.Id)), ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(owner, _homeRequest) && SelectedInstance?.Id == game.Id &&
                !HomePlay.SequenceEqual(choices)) HomePlay = choices;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _diag.Record("WARN", "Home", ex.GetType().Name); }
        finally { if (ReferenceEquals(owner, _homeRequest)) _homeRequest = null; }
    }

    private async Task RememberHomePlayAsync(Guid id, string? world, string? server)
    {
        try
        {
            await Task.Run(() => HomeHistory.Record(id, world, server));
            if (SelectedInstance?.Id == id) RefreshHomePlay();
        }
        catch (Exception ex) { _diag.Record("WARN", "Home", ex.GetType().Name); }
    }

    [RelayCommand]
    private async Task PlayHomeChoiceAsync(HomePlayChoice? choice)
    {
        if (choice == null || !HomePlay.Contains(choice) || !IsOverviewTab || !ShowLaunchMainPage ||
            IsLaunching || choice.InstanceId != SelectedInstance?.Id) return;
        try
        {
            var current = choice.World != null
                ? (await _content.GetSaveTargetsAsync(choice.InstanceId, _lifetime.Token)).Any(w =>
                    Path.GetFileName(Path.TrimEndingDirectorySeparator(w.DirectoryPath)) == choice.World)
                : (await _content.GetServersAsync(choice.InstanceId, _lifetime.Token)).Any(s => s.Address == choice.Server);
            if (choice.InstanceId != SelectedInstance?.Id || !ShowLaunchMainPage || !HomePlay.Contains(choice)) return;
            if (!current) { RefreshHomePlay(); ShowToast(UiText.Get("列表已更新")); return; }
            await LaunchInstanceCoreAsync(choice.Server, choice.World);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowToast(ex.Message, true); }
    }
}
