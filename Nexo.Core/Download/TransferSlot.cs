using System.Buffers;
using System.Security.Cryptography;

namespace Nexo.Core.Download;

/// <summary>One active file stream or range. Paused downloads yield their slot to the rest of the queue.</summary>
internal sealed class TransferSlot : IDisposable
{
    internal static readonly HttpRequestOptionsKey<TransferSlot> RequestKey = new("Nexo.TransferSlot");
    private readonly SemaphoreSlim? _semaphore;
    private readonly Func<CancellationToken, Task>? _pause;
    private readonly TransferMetrics? _metrics = InstallTransferScope.Current?.Metrics;
    private bool _held;

    private TransferSlot(SemaphoreSlim? semaphore, Func<CancellationToken, Task>? pause)
    {
        _semaphore = semaphore;
        _pause = pause;
    }

    internal static async ValueTask<TransferSlot> AcquireAsync(SemaphoreSlim? semaphore,
        Func<CancellationToken, Task>? pause, CancellationToken ct)
    {
        var slot = new TransferSlot(semaphore, pause);
        await slot.WaitAsync(ct).ConfigureAwait(false);
        return slot;
    }

    // A slot is used by one reader. Never hold a second permit while waiting to acquire the first.
    internal async Task WaitAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var resumed = _pause?.Invoke(ct) ?? Task.CompletedTask;
                if (!resumed.IsCompletedSuccessfully)
                {
                    Dispose();
                    await resumed.ConfigureAwait(false);
                }
                if (_held) return;
                if (_semaphore is not null)
                    await _semaphore.WaitAsync(ct).ConfigureAwait(false);
                _held = true;
                _metrics?.Connected();
                // Recheck because the task may have been paused while it was waiting in the queue.
                if (_pause is null) return;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (!_held) return;
        _held = false;
        _metrics?.Disconnected();
        _semaphore?.Release();
    }
}

/// <summary>Hash sequential data in the same pass as writing it. Unordered range downloads verify the completed file.</summary>
internal static class VerifiedTransfer
{
    internal static async Task<long> CopyAsync(Stream source, Stream output, long? size, string? sha1,
        CancellationToken ct, Action<long>? onBytes = null, long maxBytes = long.MaxValue,
        Func<CancellationToken, Task>? pause = null)
    {
        if (size > maxBytes) throw new InvalidDataException("文件超出预期长度。");
        if (!string.IsNullOrWhiteSpace(sha1) && (sha1.Length != 40 || !sha1.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("文件校验值无效。");
        using var hash = string.IsNullOrWhiteSpace(sha1) ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        long written = 0;
        try
        {
            while (true)
            {
                if (pause is not null) await pause(ct).ConfigureAwait(false);
                var count = await source.ReadAsync(buffer.AsMemory(0, 65536), ct).ConfigureAwait(false);
                if (count == 0) break;
                written = checked(written + count);
                if (written > maxBytes || size is > 0 && written > size)
                    throw new InvalidDataException("文件超出预期长度。");
                hash?.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                onBytes?.Invoke(count);
            }
            ct.ThrowIfCancellationRequested();
            if (written == 0 || size is > 0 && written != size) throw new InvalidDataException("文件大小与所选版本不符。");
            if (hash is not null && !Convert.ToHexString(hash.GetHashAndReset()).Equals(sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("文件内容与所选版本不符。");
            return written;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
