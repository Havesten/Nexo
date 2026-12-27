using System.Globalization;
using System.Text.RegularExpressions;

namespace Nexo.Core.Minecraft;

/// <summary>
/// Clean-room Minecraft & loader version helper supporting classic 1.x.y versions,
/// modern year-based 25.x / 26.x versions, pre-releases/RC, NeoForge Inherit mapping,
/// and OptiFine ↔ Forge compatibility checks (1:1 with PCLCE semantics).
/// </summary>
public static class MinecraftVersionHelper
{
    public static bool IsStandardReleaseOrPreFormat(string? mcVersion)
    {
        if (string.IsNullOrWhiteSpace(mcVersion)) return false;
        var v = mcVersion.Trim();
        return Regex.IsMatch(v, @"^(1\.\d+(\.\d+)?|[2-9]\d\.\d+(\.\d+)?)([-_ ](pre|rc|snapshot).*)?$", RegexOptions.IgnoreCase);
    }

    public static bool TryParseReleaseNumbers(string? mcVersion, out int major, out int minor, out int patch)
    {
        major = 0;
        minor = 0;
        patch = 0;
        if (string.IsNullOrWhiteSpace(mcVersion)) return false;

        var core = mcVersion.Trim().Split('-', '_', ' ', '+')[0];
        var parts = core.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out major)) return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out minor)) return false;
        if (parts.Length >= 3 && !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out patch))
            patch = 0;
        return true;
    }

    /// <summary>
    /// Compares two Minecraft versions (e.g. 1.7.10 &lt; 1.12.2 &lt; 1.20.1 &lt; 1.20.5 &lt; 1.21.11 &lt; 26.1 &lt; 26.4.1).
    /// Returns false for unparseable weekly snapshots (e.g. 24w14a) unless fallbackForSnapshot is provided.
    /// </summary>
    public static int CompareRelease(string? left, string? right)
    {
        var leftOk = TryParseReleaseNumbers(left, out var lMaj, out var lMin, out var lPat);
        var rightOk = TryParseReleaseNumbers(right, out var rMaj, out var rMin, out var rPat);
        if (!leftOk || !rightOk)
            return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);

        var c = lMaj.CompareTo(rMaj);
        if (c != 0) return c;
        c = lMin.CompareTo(rMin);
        if (c != 0) return c;
        return lPat.CompareTo(rPat);
    }

    public static bool IsAtLeast(string? mcVersion, string minVersion, bool snapshotDefault = true)
    {
        if (string.IsNullOrWhiteSpace(mcVersion)) return false;
        if (TryParseReleaseNumbers(mcVersion, out _, out _, out _)
            && TryParseReleaseNumbers(minVersion, out _, out _, out _))
            return CompareRelease(mcVersion, minVersion) >= 0;

        // Weekly snapshot format like "24w14a" or "18w43b"
        var m = Regex.Match(mcVersion.Trim(), @"^(?<yy>\d{2})w(?<ww>\d{2})", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups["yy"].Value, out var yy) && int.TryParse(m.Groups["ww"].Value, out var ww))
        {
            return minVersion switch
            {
                "1.20.5" => yy > 24 || (yy == 24 && ww >= 14),
                "1.20.2" => yy > 23 || (yy == 23 && ww >= 31),
                "1.20.1" => yy > 23 || (yy == 23 && ww >= 20),
                "1.20" => yy > 23 || (yy == 23 && ww >= 14),
                "1.14" or "18w43b" => yy > 18 || (yy == 18 && (ww > 43 || ww == 43
                    && string.Compare(mcVersion.Trim(), "18w43b", StringComparison.OrdinalIgnoreCase) >= 0)),
                "1.13" => yy > 17 || (yy == 17 && ww >= 43),
                "1.7.2" => yy >= 13,
                _ => snapshotDefault
            };
        }

        return snapshotDefault;
    }

    public static bool IsLegacyFabricSupportedRange(string? mcVersion)
    {
        if (string.IsNullOrWhiteSpace(mcVersion)) return false;
        if (Regex.IsMatch(mcVersion, @"^1[2-8]w\d{2}", RegexOptions.IgnoreCase)) return true;
        if (!TryParseReleaseNumbers(mcVersion, out var maj, out var min, out _)) return false;
        // Legacy Fabric targets Minecraft 1.3 through 1.13.2
        return maj == 1 && min >= 3 && min <= 13;
    }

    public static bool IsLiteLoaderSupportedRange(string? mcVersion)
    {
        if (string.IsNullOrWhiteSpace(mcVersion)) return false;
        if (!TryParseReleaseNumbers(mcVersion, out var maj, out var min, out var pat)) return false;
        if (maj != 1) return false;
        // LiteLoader targets Minecraft 1.5.2 through 1.12.2
        if (min < 5 || min > 12) return false;
        if (min == 5 && pat < 2 || min == 12 && pat > 2) return false;
        return true;
    }

    /// <summary>
    /// Derives the target Minecraft version for a NeoForge Maven artifact version string.
    /// Supports:
    /// - Legacy 1.20.1 builds: "1.20.1-47.1.106" -> "1.20.1"
    /// - Classic NeoForge builds: "20.4.237" -> "1.20.4", "21.0.167" -> "1.21", "21.4.120-beta" -> "1.21.4"
    /// - Year-based NeoForge builds (Major >= 24): "26.1.0.12" / "26.4.1-beta" -> "26.1" / "26.4.1"
    /// - April-fools/snapshot 0.x builds: "0.25w14craftmine.3" -> "25w14craftmine"
    /// </summary>
    public static bool DoesNeoForgeVersionMatchMinecraft(string neoForgeApiVersion, string mcVersion)
    {
        if (string.IsNullOrWhiteSpace(neoForgeApiVersion) || string.IsNullOrWhiteSpace(mcVersion))
            return false;

        var raw = neoForgeApiVersion.Trim();
        var targetMc = mcVersion.Trim();
        if (string.Equals(raw, "47.1.82", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "1.20.1-47.1.82", StringComparison.OrdinalIgnoreCase))
            return false;

        if (raw.StartsWith("1.20.1-", StringComparison.OrdinalIgnoreCase))
            return string.Equals(targetMc, "1.20.1", StringComparison.OrdinalIgnoreCase);

        if (raw.StartsWith("0.", StringComparison.Ordinal))
        {
            var beforeDash = raw.Split('-')[0];
            var segs = beforeDash.Split('.');
            return segs.Length >= 2 && string.Equals(segs[1], targetMc, StringComparison.OrdinalIgnoreCase);
        }

        // Snapshot suffix e.g. "21.5.0-beta+pre-1"
        string? plusSuffix = null;
        var corePart = raw;
        var plusIdx = corePart.IndexOf('+');
        if (plusIdx > 0)
        {
            plusSuffix = corePart[(plusIdx + 1)..];
            corePart = corePart[..plusIdx];
        }
        corePart = corePart.Split('-')[0];
        var nums = corePart.Split('.');
        if (nums.Length < 2
            || !int.TryParse(nums[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n0)
            || !int.TryParse(nums[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n1))
            return false;

        var n2 = nums.Length >= 3 && int.TryParse(nums[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed2)
            ? parsed2
            : 0;

        if (n0 < 24)
        {
            var derived = n1 > 0 ? $"1.{n0}.{n1}" : $"1.{n0}";
            if (!string.IsNullOrEmpty(plusSuffix)) derived += $"-{plusSuffix}";
            return string.Equals(derived, targetMc, StringComparison.OrdinalIgnoreCase);
        }

        // For year-based builds the third field is the game patch, the fourth
        // is the loader revision. Prereleases target only that exact snapshot.
        var target = n2 == 0 ? $"{n0}.{n1}" : $"{n0}.{n1}.{n2}";
        if (!string.IsNullOrEmpty(plusSuffix)) target += "-" + plusSuffix;
        return string.Equals(target, targetMc, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks whether an OptiFine entry is compatible with a specific Forge version (1:1 with PCLCE).
    /// - requiredForge == null -> OptiFine explicitly marked "Forge N/A" (incompatible with Forge).
    /// - requiredForge == ""   -> No restriction.
    /// - requiredForge contains '.' (e.g. "47.2.18") -> exact semantic Forge version match.
    /// - requiredForge is build number (e.g. "2838") -> matches last numeric segment of Forge version (e.g. "14.23.5.2838").
    /// </summary>
    public static bool IsOptiFineCompatibleWithForge(string? requiredForge, bool hasForgeMetadata, string? forgeVersion)
    {
        if (string.IsNullOrWhiteSpace(forgeVersion)) return true;
        if (!hasForgeMetadata) return true;
        if (requiredForge is null) return false;
        var req = requiredForge.Trim();
        if (req.Length == 0) return true;

        var cleanForge = forgeVersion.Trim();
        if (req.Contains('.'))
            return CompareLooseVersion(cleanForge, req) == 0;

        var lastDot = cleanForge.LastIndexOf('.');
        var forgeRevision = lastDot >= 0 ? cleanForge[(lastDot + 1)..] : cleanForge;
        return string.Equals(forgeRevision, req, StringComparison.OrdinalIgnoreCase);
    }

    public static int CompareLooseVersion(string? left, string? right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.IsNullOrWhiteSpace(left)) return -1;
        if (string.IsNullOrWhiteSpace(right)) return 1;

        var lTokens = Regex.Matches(left, @"\d+|[A-Za-z]+");
        var rTokens = Regex.Matches(right, @"\d+|[A-Za-z]+");
        var count = Math.Min(lTokens.Count, rTokens.Count);
        for (var i = 0; i < count; i++)
        {
            var ls = lTokens[i].Value;
            var rs = rTokens[i].Value;
            var lIsNum = int.TryParse(ls, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ln);
            var rIsNum = int.TryParse(rs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rn);
            if (lIsNum && rIsNum)
            {
                var cmp = ln.CompareTo(rn);
                if (cmp != 0) return cmp;
            }
            else
            {
                var cmp = string.Compare(ls, rs, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
            }
        }
        return lTokens.Count.CompareTo(rTokens.Count);
    }
}
