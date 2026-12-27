using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Nexo.Core.Contracts.Content;

namespace Nexo.Core.Minecraft;

/// <summary>Flatten only display text and typography. Network descriptions cannot create controls or actions.</summary>
internal sealed class MinecraftMotd
{
    private const int MaxCharacters = 512, MaxRuns = 128, MaxNodes = 512;
    private static readonly int[] Palette =
    [
        0x000000, 0x0000AA, 0x00AA00, 0x00AAAA, 0xAA0000, 0xAA00AA, 0xFFAA00, 0xAAAAAA,
        0x555555, 0x5555FF, 0x55FF55, 0x55FFFF, 0xFF5555, 0xFF55FF, 0xFFFF55, 0xFFFFFF
    ];
    private static readonly string[] ColorNames =
    [
        "black", "dark_blue", "dark_green", "dark_aqua", "dark_red", "dark_purple", "gold", "gray",
        "dark_gray", "blue", "green", "aqua", "red", "light_purple", "yellow", "white"
    ];

    private readonly record struct Format(int? Color, ServerTextStyle Style);
    private readonly ImmutableArray<ServerTextRun>.Builder _runs = ImmutableArray.CreateBuilder<ServerTextRun>();
    private readonly StringBuilder _text = new();
    private Format _format;
    private int _length, _breaks, _nodes;
    private bool Full => _runs.Count >= MaxRuns || _length >= MaxCharacters || _breaks > 1;

    public static ImmutableArray<ServerTextRun> Read(JsonElement description)
    {
        var parser = new MinecraftMotd();
        parser.Visit(description, default, 0);
        parser.Flush();
        return parser._runs.ToImmutable();
    }

    private void Visit(JsonElement node, Format parent, int depth)
    {
        if (depth > 20 || Full || ++_nodes > MaxNodes) return;
        switch (node.ValueKind)
        {
            case JsonValueKind.String:
                Write(node.GetString()!, parent);
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                {
                    if (Full || _nodes >= MaxNodes) break;
                    Visit(item, parent, depth + 1);
                }
                break;
            case JsonValueKind.Object:
                var format = parent;
                if (node.TryGetProperty("color", out var color) && color.ValueKind == JsonValueKind.String)
                {
                    var name = color.GetString()!;
                    if (name.Equals("reset", StringComparison.OrdinalIgnoreCase)) format = default;
                    else if (name.Length == 7 && name[0] == '#' && Hex(name.AsSpan(1), out var rgb))
                        format = format with { Color = rgb };
                    else if (Array.FindIndex(ColorNames, c => c.Equals(name, StringComparison.OrdinalIgnoreCase)) is var i and >= 0)
                        format = format with { Color = Palette[i] };
                }
                void Apply(string name, ServerTextStyle flag)
                {
                    if (!node.TryGetProperty(name, out var value)) return;
                    if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        format = format with { Style = value.GetBoolean() ? format.Style | flag : format.Style & ~flag };
                }
                Apply("bold", ServerTextStyle.Bold);
                Apply("italic", ServerTextStyle.Italic);
                Apply("underline", ServerTextStyle.Underline);
                Apply("underlined", ServerTextStyle.Underline);
                Apply("strikethrough", ServerTextStyle.Strikethrough);
                Apply("obfuscated", ServerTextStyle.Obfuscated);
                if (node.TryGetProperty("text", out var text)) Visit(text, format, depth + 1);
                else if (node.TryGetProperty("fallback", out var fallback)) Visit(fallback, format, depth + 1);
                else if (node.TryGetProperty("translate", out var translation)) Visit(translation, format, depth + 1);
                if (node.TryGetProperty("extra", out var extra)) Visit(extra, format, depth + 1);
                break;
        }
    }

    private static bool Hex(ReadOnlySpan<char> value, out int color) =>
        int.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out color);

    private static bool TryCode(ReadOnlySpan<char> value, ref Format format, out int width)
    {
        width = 2;
        if (value.Length < 2) return false;
        var code = char.ToLowerInvariant(value[1]);
        var index = "0123456789abcdef".IndexOf(code);
        if (index >= 0) { format = new(Palette[index], default); return true; }
        if (code == 'r') { format = default; return true; }
        if (code == '#' && value.Length >= 8 && Hex(value.Slice(2, 6), out var rgb))
        {
            width = 8;
            format = new(rgb, default);
            return true;
        }
        if (code == 'x' && value.Length >= 14)
        {
            Span<char> digits = stackalloc char[6];
            for (var i = 0; i < 6; i++)
            {
                if (value[i * 2 + 2] != '§') return false;
                digits[i] = value[i * 2 + 3];
            }
            if (!Hex(digits, out rgb)) return false;
            width = 14;
            format = new(rgb, default);
            return true;
        }
        var flag = code switch
        {
            'l' => ServerTextStyle.Bold, 'o' => ServerTextStyle.Italic, 'n' => ServerTextStyle.Underline,
            'm' => ServerTextStyle.Strikethrough, 'k' => ServerTextStyle.Obfuscated, _ => default
        };
        format = format with { Style = format.Style | flag };
        return flag != ServerTextStyle.Normal;
    }

    private void Write(string value, Format format)
    {
        for (var i = 0; i < value.Length && !Full; i++)
        {
            var ch = value[i];
            if (ch == '§' && TryCode(value.AsSpan(i), ref format, out var width))
            {
                i += width - 1;
                continue;
            }
            if (ch == '\r') { if (i + 1 < value.Length && value[i + 1] == '\n') i++; ch = '\n'; }
            if (ch is '\u2028' or '\u2029') ch = '\n';
            if (ch == '\n') { if (++_breaks > 1) break; }
            else if (char.IsControl(ch) || ch is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069') continue;
            if (_format != format) { Flush(); _format = format; }
            if (Full) break;
            if (char.IsSurrogate(ch))
            {
                if (_length + 2 > MaxCharacters || !char.IsSurrogatePair(value, i)) continue;
                _text.Append(ch);
                _length++;
                ch = value[++i];
            }
            _text.Append(ch);
            _length++;
        }
    }

    private void Flush()
    {
        if (_text.Length == 0 || _runs.Count >= MaxRuns) return;
        _runs.Add(new(_text.ToString(), _format.Color, _format.Style));
        _text.Clear();
    }
}
