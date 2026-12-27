using Nexo.Core.Contracts.Instances;

namespace Nexo.Desktop.ViewModels;

internal sealed class GameLogBuffer(GameLogSession session)
{
    internal GameLogSession Session { get; } = session;
    internal bool Finished { get; set; }
    private readonly List<string> _lines = [];
    private readonly List<string> _warnings = [];
    private readonly List<string> _errors = [];
    private readonly List<Level> _levels = [];
    private readonly int[] _counts = new int[5];
    private enum Level { Debug, Info, Warning, Error, Fatal }

    internal string Counters => $"FATAL {_counts[4]}   ERROR {_counts[3]}   WARN {_counts[2]}   INFO {_counts[1]}   DEBUG {_counts[0]}";

    internal static int Limit(int tick) => Math.Clamp(tick, 0, 29) switch
    {
        <= 5 and var a => a * 10 + 50,
        <= 13 and var b => b * 50 - 150,
        <= 28 and var c => c * 100 - 800,
        _ => int.MaxValue
    };

    internal void Append(string line)
    {
        var level = GetLevel(line);
        _levels.Add(level);
        _lines.Add(line);
        _counts[(int)level]++;
        if (level >= Level.Warning) _warnings.Add(line);
        if (level >= Level.Error) _errors.Add(line);
    }

    private static Level GetLevel(string text)
    {
        if (text.Contains("FATAL", StringComparison.OrdinalIgnoreCase)) return Level.Fatal;
        if (text.StartsWith("[ERR]", StringComparison.Ordinal) ||
            text.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Exception", StringComparison.OrdinalIgnoreCase)) return Level.Error;
        if (text.Contains("WARN", StringComparison.OrdinalIgnoreCase)) return Level.Warning;
        if (text.Contains("DEBUG", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("TRACE", StringComparison.OrdinalIgnoreCase)) return Level.Debug;
        return Level.Info;
    }

    // One trim per batch. Only the three lists of references are retained, never copies of the log text.
    internal void Trim(int limit)
    {
        var extra = _lines.Count - limit;
        if (extra <= 0) return;
        var errors = 0;
        var warnings = 0;
        for (var i = 0; i < extra; i++)
        {
            var level = _levels[i];
            _counts[(int)level]--;
            if (level >= Level.Warning) warnings++;
            if (level >= Level.Error) errors++;
        }
        _levels.RemoveRange(0, extra);
        _lines.RemoveRange(0, extra);
        _errors.RemoveRange(0, errors);
        _warnings.RemoveRange(0, warnings);
        if (limit == 0 || _lines.Capacity > Math.Max(limit, 4096) * 4L)
        {
            _levels.TrimExcess();
            _lines.TrimExcess();
            _warnings.TrimExcess();
            _errors.TrimExcess();
        }
    }

    internal IReadOnlyList<string> View(string filter) => filter switch
    {
        "error" => _errors.AsReadOnly(),
        "warn" => _warnings.AsReadOnly(),
        _ => _lines.AsReadOnly()
    };
}
