using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Download;
using Nexo.Core.Minecraft;

namespace Nexo.Core.Content;

public sealed partial class InstanceContentService
{
    private static async Task<ImmutableArray<LoaderVersionOption>> ReadCatalogueAsync(int mode,
        Func<CancellationToken, Task<ImmutableArray<LoaderVersionOption>>> official,
        Func<CancellationToken, Task<ImmutableArray<LoaderVersionOption>>> mirror,
        CancellationToken ct) => await FirstValidCatalogueAsync(
            mode switch { 3 => [official], 2 => [official, mirror], _ => [mirror, official] }, 1300, ct).ConfigureAwait(false);

    private async Task<ImmutableArray<LoaderVersionOption>> ReadVersionUrlsAsync(IReadOnlyList<string> addresses,
        Func<string, string, ImmutableArray<LoaderVersionOption>> parse, CancellationToken ct)
    {
        var policy = (await _settings.GetAsync(ct).ConfigureAwait(false)).Download;
        var urls = DownloadNetworkPolicy.GameUrls(addresses, policy, DownloadNetworkPolicy.GameMode(policy, catalogue: true));
        async Task<ImmutableArray<LoaderVersionOption>> ReadAsync(string url, CancellationToken token)
        {
            var text = await TryGetSingleStringAsync(url, null, token, reportFailure: true).ConfigureAwait(false);
            return text is null ? [] : parse(url, text);
        }
        return await FirstValidCatalogueAsync(Array.ConvertAll<string, Func<CancellationToken, Task<ImmutableArray<LoaderVersionOption>>>>(
            urls, url => token => ReadAsync(url, token)), 950, ct).ConfigureAwait(false);
    }

    // An empty but valid list means this game has no builds. Never turn an outage
    // on every source into a permanently disabled card with no retry action.
    private static async Task<ImmutableArray<LoaderVersionOption>> FirstValidCatalogueAsync(
        IReadOnlyList<Func<CancellationToken, Task<ImmutableArray<LoaderVersionOption>>>> providers,
        int delayMs, CancellationToken ct)
    {
        if (providers.Count == 0) return [];
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = race.Token;
        async Task<(ImmutableArray<LoaderVersionOption> Entries, Exception? Failure)> ReadAsync(
            Func<CancellationToken, Task<ImmutableArray<LoaderVersionOption>>> provider)
        {
            try { return (await provider(token).ConfigureAwait(false), null); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException
                or InvalidOperationException or System.Text.Json.JsonException or RegexMatchTimeoutException or FormatException)
            { return ([], ex); }
        }

        var first = ReadAsync(providers[0]);
        var remaining = new List<Task<(ImmutableArray<LoaderVersionOption> Entries, Exception? Failure)>> { first };
        if (providers.Count > 1)
        {
            if (await Task.WhenAny(first, Task.Delay(delayMs, token)).ConfigureAwait(false) == first &&
                !(await first.ConfigureAwait(false)).Entries.IsDefaultOrEmpty)
            {
                race.Cancel();
                ct.ThrowIfCancellationRequested();
                return (await first.ConfigureAwait(false)).Entries;
            }
            ct.ThrowIfCancellationRequested();
            for (var i = 1; i < providers.Count; i++) remaining.Add(ReadAsync(providers[i]));
        }
        Exception? last = null;
        var valid = false;
        while (remaining.Count > 0)
        {
            var task = await Task.WhenAny(remaining).ConfigureAwait(false);
            remaining.Remove(task);
            var (entries, failure) = await task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (failure is not null) { last = failure; continue; }
            valid = true;
            if (entries.IsDefaultOrEmpty) continue;
            race.Cancel();
            return entries;
        }
        if (!valid) throw new IOException("获取加载器版本列表失败，请检查下载源后重试。", last);
        return [];
    }

    private Task<ImmutableArray<LoaderVersionOption>> FetchForgeDetailedVersionsAsync(
        string mcVersion, int mode, bool refresh, DownloadSettings policy, CancellationToken ct)
    {
        var name = Uri.EscapeDataString(mcVersion.Replace('-', '_'));
        var official = $"https://files.minecraftforge.net/maven/net/minecraftforge/forge/index_{name}.html";
        async Task<ImmutableArray<LoaderVersionOption>> Read(string url, CancellationToken token)
        {
            var html = await TryGetSingleStringAsync(url,
                static s => s.Contains("download-version", StringComparison.Ordinal), token, reportFailure: true).ConfigureAwait(false);
            return html is null ? [] : ParseOfficialForgeVersions(html, mcVersion);
        }
        Task<ImmutableArray<LoaderVersionOption>> Fallback(CancellationToken token) => ReadCatalogueAsync(mode,
            t => Read(official, t), t => ReadMirrorForgeVersionsAsync(mcVersion, mode == 2, refresh, t), token);
        return Fallback(ct);
    }

    internal static ImmutableArray<LoaderVersionOption> ParseOfficialForgeVersions(string html, string game)
    {
        var parsed = new List<LoaderVersionOption>();
        var timeout = TimeSpan.FromSeconds(2);
        var prefix = "forge-" + game.Replace('-', '_') + "-";
        foreach (Match cell in Regex.Matches(html, """<td\s+class=["']download-version[^"']*["'][^>]*>\s*(?<version>[0-9]+(?:\.[0-9]+)+)""",
                     RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, timeout))
        {
            var end = html.IndexOf("</tr>", cell.Index, StringComparison.OrdinalIgnoreCase);
            if (end < 0 || end - cell.Index > 512 * 1024) continue;
            var row = html[cell.Index..end];
            var marker = row.IndexOf("classifier-installer", StringComparison.Ordinal);
            if (marker < 0) continue;
            var version = cell.Groups["version"].Value;
            var start = row.IndexOf(prefix + version, StringComparison.Ordinal);
            var suffix = start < 0 ? -1 : row.IndexOf("-installer.jar", start, StringComparison.OrdinalIgnoreCase);
            if (suffix < 0) continue;
            // Use the installer filename to recover the actual branch, including historical 1710ls builds.
            var fileStart = row.LastIndexOf(prefix + version, suffix, StringComparison.Ordinal);
            var branchStart = fileStart + prefix.Length + version.Length;
            if (fileStart < 0 || branchStart > suffix) continue;
            var branch = row[branchStart..suffix];
            if (branch.Length > 0 && (branch[0] != '-' || !ValidBranch(branch[1..]))) continue;
            var release = Regex.Match(row, """class=["']download-time["'][^>]*\btitle=["']([^"']+)""", RegexOptions.IgnoreCase, timeout);
            var date = DateTimeOffset.TryParse(release.Groups[1].Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var time) ? time.ToLocalTime().ToString("yyyy-MM-dd") : null;
            var recommended = row.Contains("promo-recommended", StringComparison.OrdinalIgnoreCase);
            var liEnd = row.IndexOf("</li>", marker, StringComparison.OrdinalIgnoreCase);
            var block = row[marker..(liEnd < 0 ? row.Length : liEnd)];
            var checksum = Regex.Match(block, @"SHA1:\s*(?:</strong>)?\s*([a-fA-F0-9]{40})\b", RegexOptions.IgnoreCase, timeout);
            parsed.Add(ForgeOption(game, version, branch.Length > 1 ? branch[1..] : null, date, recommended,
                checksum.Success ? checksum.Groups[1].Value : null));
        }
        return SortForgeVersions(parsed);
    }

    private static bool ValidBranch(string? value) => value is { Length: > 0 and <= 80 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static LoaderVersionOption ForgeOption(string game, string version, string? branch, string? date, bool recommended, string? hash)
    {
        if (!ValidBranch(branch)) branch = null;
        var coordinate = $"{game.Replace('-', '_')}-{version}" + (branch is null ? "" : "-" + branch);
        var name = $"forge-{coordinate}-installer.jar";
        var uri = $"https://maven.minecraftforge.net/net/minecraftforge/forge/{coordinate}/{name}";
        return new LoaderVersionOption(version, branch is null ? version : $"{version} ({branch})",
            IsRecommended: recommended, ChannelBadge: recommended ? "推荐" : "稳定",
            ReleaseDate: date, Branch: branch, DownloadUrl: uri, FileName: name)
        {
            DownloadSha1 = hash is { Length: 40 } && hash.All(char.IsAsciiHexDigit) ? hash : null
        };
    }

    private static ImmutableArray<LoaderVersionOption> SortForgeVersions(List<LoaderVersionOption> parsed)
    {
        var sorted = parsed.DistinctBy(x => x.Version, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(x => x.Version, Comparer<string>.Create(MinecraftVersionHelper.CompareLooseVersion)).ToList();
        if (sorted.Count > 0 && !sorted[0].IsRecommended)
            sorted[0] = sorted[0] with { IsRecommended = !sorted.Any(item => item.IsRecommended), ChannelBadge = "最新" };
        return sorted.ToImmutableArray();
    }

    private LoaderVersionOption? CachedForgeVersion(string game, string version, DownloadSettings policy)
    {
        var key = $"{LoaderType.Forge}|{game}|{DownloadNetworkPolicy.GameMode(policy, catalogue: true)}";
        return _loaderVersionsCache.TryGetValue(key, out var cached)
            ? cached.Items.FirstOrDefault(x => x.Version == version) : null;
    }
}
