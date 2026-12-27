using System.Globalization;
using System.Text;

namespace Nexo.Core.Minecraft;

internal sealed partial class GameKeyBindings
{
    internal const string Unbound = "key.keyboard.unknown";
    private static readonly Dictionary<int, string> KeyMap = CreateCodes();
    private static readonly Dictionary<string, int> Codes = KeyMap.ToDictionary(p => p.Value, p => p.Key);
    private readonly string _file;
    private readonly byte[] _original;
    private readonly string[] _lines;
    private readonly List<Binding> _bindings = [];
    internal IReadOnlyList<Binding> Bindings => _bindings;

    internal sealed class Binding(int line, string id, string key, string modifier, bool legacy, bool suffixed)
    {
        internal int Line => line;
        public string Id => id;
        public string OriginalKey { get; } = key;
        public string OriginalModifier { get; } = modifier;
        public bool Legacy => legacy;
        public bool Suffixed => suffixed;
        public string Key { get; private set; } = key;
        public string Modifier { get; private set; } = modifier;
        public bool Changed => Key != OriginalKey || Modifier != OriginalModifier;
        public bool Conflict { get; internal set; }
        public string Group { get; } = GroupOf(id);
        public string Title => CustomTitle ?? Labels.GetValueOrDefault(Id, Id.StartsWith("key.") ? Id[4..] : Id);
        public string GroupTitle => CustomGroup ?? Group;
        public string Choice => $"{GroupTitle} / {Title}（{Label}）";
        internal string? CustomGroup { get; set; }
        internal string? CustomTitle { get; set; }
        internal bool Debug => Group == "debug";
        internal Func<string, string>? KeyCaption { get; set; }
        public string Label => (Modifier switch { "" or "NONE" => "", "CONTROL" => "Ctrl + ", "SHIFT" => "Shift + ",
                "ALT" => "Alt + ", _ => Modifier + " + " }) +
            (Key == Unbound ? "—" : KeyCaption?.Invoke(Key) ?? Key);

        public bool IsBound => Key != Unbound;
        public void Reset() { Key = OriginalKey; Modifier = OriginalModifier; }
        public bool Set(string name, string? combo = null)
        {
            if (!Codes.ContainsKey(name) && (Legacy || !ModernFunctionKey(name))) return false;
            if (!Suffixed && combo is not (null or "" or "NONE")) return false;
            if (combo is not (null or "" or "NONE" or "ALT" or "SHIFT" or "CONTROL")) return false;
            Key = name;
            Modifier = !Suffixed ? "" : Key == Unbound ? "NONE" : combo ?? Modifier;
            return true;
        }

        private static bool ModernFunctionKey(string name) =>
            name.StartsWith("key.keyboard.f", StringComparison.Ordinal) &&
            int.TryParse(name.AsSpan("key.keyboard.f".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
            n is >= 20 and <= 25;

        internal string Encode() => (Legacy ? Codes[Key].ToString(CultureInfo.InvariantCulture) : Key)
            + (Suffixed ? ":" + Modifier : "");
    }

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["key.forward"]="前进", ["key.back"]="后退", ["key.left"]="向左", ["key.right"]="向右",
        ["key.jump"]="跳跃", ["key.sneak"]="潜行", ["key.sprint"]="疾跑", ["key.drop"]="丢弃物品",
        ["key.attack"]="攻击", ["key.use"]="使用物品", ["key.pickItem"]="选取方块", ["key.inventory"]="物品栏",
        ["key.chat"]="聊天", ["key.command"]="命令", ["key.screenshot"]="截图", ["key.togglePerspective"]="切换视角",
        ["key.fullscreen"]="全屏", ["key.advancements"]="进度", ["key.playerlist"]="玩家列表", ["key.swapOffhand"]="切换副手",
        ["key.saveToolbarActivator"]="保存工具栏", ["key.loadToolbarActivator"]="加载工具栏", ["key.socialInteractions"]="社交互动",
        ["key.smoothCamera"]="平滑视角", ["key.spectatorOutlines"]="高亮玩家", ["key.quickActions"]="快捷操作",
        ["key.streamStartStop"]="开始或结束直播", ["key.streamPauseUnpause"]="暂停或继续直播",
        ["key.streamCommercials"]="播放广告", ["key.streamToggleMic"]="切换麦克风"
    };

    static GameKeyBindings()
    {
        for (var n = 1; n <= 9; n++) Labels["key.hotbar." + n] = "快捷栏 " + n;
    }

    private static string GroupOf(string id)
    {
        if (Labels.ContainsKey(id)) return "Minecraft";
        var value = id.StartsWith("key.", StringComparison.Ordinal) ? id[4..] : id;
        var end = value.IndexOfAny(['.', ':']);
        return end < 1 ? "其他" : value[..end] switch { "of" => "OptiFine", var name => name };
    }

    private static Dictionary<int, string> CreateCodes()
    {
        var map = new Dictionary<int, string> { [0] = Unbound };
        void Row(int index, string names)
        {
            foreach (var name in names.Split(' ')) map[index++] = "key.keyboard." + name;
        }
        Row(1, "escape 1 2 3 4 5 6 7 8 9 0 minus equal backspace tab q w e r t y u i o p left.bracket right.bracket enter left.control");
        Row(30, "a s d f g h j k l semicolon apostrophe grave.accent left.shift backslash z x c v b n m comma period slash right.shift");
        Row(55, "keypad.multiply left.alt space caps.lock f1 f2 f3 f4 f5 f6 f7 f8 f9 f10 num.lock scroll.lock");
        Row(71, "keypad.7 keypad.8 keypad.9 keypad.subtract keypad.4 keypad.5 keypad.6 keypad.add keypad.1 keypad.2 keypad.3 keypad.0 keypad.decimal");
        Row(87, "f11 f12"); Row(100, "f13 f14 f15 f16 f17 f18"); Row(113, "f19");
        Row(141, "keypad.equal"); Row(156, "keypad.enter right.control"); Row(181, "keypad.divide");
        Row(183, "print.screen right.alt"); Row(197, "pause"); Row(199, "home up page.up");
        Row(203, "left"); Row(205, "right"); Row(207, "end down page.down insert delete");
        Row(219, "left.win right.win menu");
        for (int n = 1; n <= 8; ++n)
            map[n - 101] = "key.mouse." + (n switch { 1 => "left", 2 => "right", 3 => "middle", _ => n.ToString() });
        return map;
    }

    private GameKeyBindings(string file, byte[] original)
    {
        _file = file;
        _original = original;
        _lines = new UTF8Encoding(false, true).GetString(original).Split('\n');
        for (int i = 0; i < _lines.Length; i++)
        {
            string line = _lines[i].TrimStart('\uFEFF').TrimEnd('\r');
            if (!line.StartsWith("key_", StringComparison.Ordinal)) continue;
            if (line.Length > 4096) continue;
            int colon = line.LastIndexOf(':');
            if (colon <= 4) continue;
            if (line[(colon + 1)..] is "ALT" or "SHIFT" or "CONTROL" or "NONE")
                colon = line.LastIndexOf(':', colon - 1);
            if (colon <= 4) continue;
            var parts = line[(colon + 1)..].Split(':', 2);
            var legacy = int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code);
            if (!legacy && !parts[0].StartsWith("key.keyboard.", StringComparison.Ordinal) &&
                !parts[0].StartsWith("key.mouse.", StringComparison.Ordinal)) continue;
            var key = legacy ? KeyMap.GetValueOrDefault(code, parts[0]) : parts[0];
            _bindings.Add(new Binding(i, line[4..colon], key, parts.Length > 1 ? parts[1] : "", legacy, parts.Length > 1));
            if (_bindings.Count > 16384) throw new InvalidDataException("按键数量过多。");
        }
        CheckConflicts();
    }

    internal void CheckConflicts()
    {
        foreach (var item in _bindings) item.Conflict = false;
        foreach (var scope in _bindings.Where(x => x.Key != Unbound).GroupBy(x => x.Debug))
        {
            // Debug shortcuts are only active in their own context. Plain keys also
            // conflict with modified forms, but distinct combinations can coexist.
            var modifierKeys = new HashSet<string>();
            var combos = new HashSet<string>();
            foreach (var sameKey in scope.GroupBy(x => x.Key))
            {
                if (ModifierOf(sameKey.Key) is { } name) modifierKeys.Add(name);
                var seen = new Dictionary<string, Binding>();
                foreach (var item in sameKey)
                {
                    var modifier = item.Modifier == "NONE" ? "" : item.Modifier;
                    if (modifier.Length > 0) combos.Add(modifier);
                    if (!seen.TryAdd(modifier, item)) seen[modifier].Conflict = item.Conflict = true;
                }
                if (seen.Count > 1 && seen.ContainsKey(""))
                    foreach (var item in sameKey) item.Conflict = true;
            }
            if (combos.Count == 0) continue;
            foreach (var item in scope)
                if (modifierKeys.Contains(item.Modifier) || ModifierOf(item.Key) is { } name && combos.Contains(name))
                    item.Conflict = true;
        }

        static string? ModifierOf(string key) => key switch
        {
            "key.keyboard.left.shift" or "key.keyboard.right.shift" => "SHIFT",
            "key.keyboard.left.control" or "key.keyboard.right.control" => "CONTROL",
            "key.keyboard.left.alt" or "key.keyboard.right.alt" => "ALT",
            _ => null
        };
    }

    internal int CopyFrom(GameKeyBindings source)
    {
        var byName = source.Bindings.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Last());
        var count = 0;
        foreach (var entry in _bindings)
            if (byName.TryGetValue(entry.Id, out var src) && entry.Set(src.Key, src.Modifier == "" ? "NONE" : src.Modifier)) ++count;
        CheckConflicts();
        return count;
    }

    private static byte[] Read(string path)
    {
        Storage.GameTransfer.RequireRegularPath(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("请先启动一次游戏，生成按键设置。");
        if (file.LinkTarget is not null || file.Directory?.LinkTarget is not null || file.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("无法安全读取按键设置。");
        return File.ReadAllBytes(path);
    }

    internal static GameKeyBindings Open(string dir, bool allowMissing = false)
    {
        var path = Path.Combine(dir, "options.txt");
        try { return new(path, Read(path)); }
        catch (FileNotFoundException) when (allowMissing) { return new(path, []); }
    }

    internal async Task SaveAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_bindings.Any(x => x.Changed)) return;
        var output = (string[])_lines.Clone();
        foreach (var item in _bindings.Where(x => x.Changed))
        {
            var line = output[item.Line];
            var start = (line.StartsWith('\uFEFF') ? 1 : 0) + "key_".Length + item.Id.Length + 1;
            output[item.Line] = line[..start] + item.Encode() + (line.EndsWith('\r') ? "\r" : "");
        }
        var tmp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, string.Join('\n', output), new UTF8Encoding(false), ct).ConfigureAwait(false);
            if (!_original.AsSpan().SequenceEqual(Read(_file))) throw new IOException("游戏已修改按键设置，请重新打开。");
            ct.ThrowIfCancellationRequested();
            RequireBackupPath(_file);
            File.Replace(tmp, _file, _file + ".nexo.bak");
        }
        finally { File.Delete(tmp); }
    }
}
