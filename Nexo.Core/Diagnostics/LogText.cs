using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Nexo.Core.Diagnostics;

/// <summary>Shared by subprocess output, launcher logs and text copied into support archives.</summary>
internal static partial class LogText
{
    private static readonly SearchValues<string> Hints = SearchValues.Create(
        ["token", "session", "bearer", "password", "passwd", "secret", "authorization", "device_code",
            "user_code", "api_key", "apikey", "xbl3.0", "cookie", "://", "captcha", "login_code"],
        StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("""(?i)(\b(?:(?:auth[_-]?)?(?:(?:access|refresh|client|id|mc|ms|auth)[_-]?)?token|(?:auth[_-]?)?session|authorization|cookie|set-cookie|(?:client[_-]?)?secret|password|passwd|api_?key|device_code|user_code|login_code|captcha)\b["']?\s*(?:[:=]\s*|\s+)(?:(?:bearer|basic)\s+)?|\bbearer\s+|\bXBL3\.0\s+x=)("[^"\r\n]*"|'[^'\r\n]*'|[^\s,}\]&"']+)""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 250)]
    private static partial Regex Credential();

    [GeneratedRegex("""(?i)(https?://)[^\s/@:]+:[^\s/@]+@""", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 250)]
    private static partial Regex UriCredentials();

    private const string LongLine = "[Nexo] 已省略超长日志行。";

    public static string Sanitize(string text)
    {
        if (!text.AsSpan().ContainsAny(Hints)) return text;
        try
        {
            text = Credential().Replace(text, "$1***");
            return text.Contains("://", StringComparison.Ordinal) ? UriCredentials().Replace(text, "$1***@") : text;
        }
        catch (RegexMatchTimeoutException) { return "[Nexo] 已省略可能含有账户信息的日志行。"; }
    }

    // Bound a single line before allocating it. A mod or a broken client can emit an endless line without LF.
    internal static async IAsyncEnumerable<string> ReadLinesAsync(TextReader reader,
        int maxLineLength = 32768, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var buffer = ArrayPool<char>.Shared.Rent(8192);
        var partial = new StringBuilder();
        var skipLf = false;
        var oversized = false;
        try
        {
            while (await reader.ReadAsync(buffer.AsMemory(0, 8192), ct).ConfigureAwait(false) is var length && length > 0)
            {
                ct.ThrowIfCancellationRequested();
                var offset = skipLf && buffer[0] == '\n' ? 1 : 0;
                skipLf = false;
                while (offset < length)
                {
                    var newline = buffer.AsSpan(offset, length - offset).IndexOfAny('\r', '\n');
                    var count = newline < 0 ? length - offset : newline;
                    if (partial.Length + count > maxLineLength) oversized = true;
                    if (newline < 0)
                    {
                        if (!oversized) partial.Append(buffer, offset, count);
                        break;
                    }
                    var line = oversized ? LongLine : partial.Length == 0
                        ? new string(buffer, offset, count)
                        : partial.Append(buffer, offset, count).ToString();
                    partial.Clear();
                    oversized = false;
                    offset += count;
                    if (buffer[offset++] == '\r')
                    {
                        if (offset == length) skipLf = true;
                        else if (buffer[offset] == '\n') offset++;
                    }
                    yield return Sanitize(line);
                }
            }
            if (oversized || partial.Length > 0) yield return oversized ? LongLine : Sanitize(partial.ToString());
        }
        finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
    }
}
