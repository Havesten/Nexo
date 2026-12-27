using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Nexo.Core.Content;

// ZipArchive allocates a ZipArchiveEntry and strings for every class, texture and
// model on the first GetEntry. For large ordinary JARs give it a read-only view
// with just the requested directory records. The original local entries, data
// descriptors, compression, CRC checks and entry streams all stay with .NET.
// Never use this view for extraction, installation or signature verification.
internal sealed class ModJarIndex : IDisposable
{
    private const int EndSize = 22, RecordSize = 46;
    private readonly Stream _source;
    private readonly CancellationToken _ct;
    private readonly long _start;
    private readonly int _count, _size;
    private byte[]? _directory;
    internal bool Filtered => _directory != null;

    internal ModJarIndex(Stream source, CancellationToken ct)
    {
        _source = source;
        _ct = ct;
        ct.ThrowIfCancellationRequested();
        // Small files, ZIP64, split archives, comments and unusual layouts use
        // the normal reader. Only rent after validating both sizes and offsets.
        if (source.Length < EndSize || source.Length >= uint.MaxValue) return;
        Span<byte> end = stackalloc byte[EndSize];
        source.Position = source.Length - EndSize;
        source.ReadExactly(end);
        if (U32(end) != 0x06054b50 || U32(end[4..]) != 0 || U16(end[20..]) != 0) return;
        _count = U16(end[10..]);
        _start = U32(end[16..]);
        var size = U32(end[12..]);
        if (_count is < 96 or >= ushort.MaxValue || U16(end[8..]) != _count ||
            size > 8 * 1024 * 1024 || size < _count * RecordSize || _start + size + EndSize != source.Length) return;
        _size = (int)size;
        _directory = ArrayPool<byte>.Shared.Rent(_size);
        try
        {
            source.Position = _start;
            source.ReadExactly(_directory.AsSpan(0, _size));
        }
        catch { Dispose(); throw; }
    }

    private static int U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    private ZipArchive Full()
    {
        Dispose();
        _source.Position = 0;
        return new ZipArchive(_source, ZipArchiveMode.Read, leaveOpen: true);
    }

    internal ZipArchive Open(HashSet<string> names)
    {
        _ct.ThrowIfCancellationRequested();
        if (!Filtered || names.Any(n => n.Length > 512 || n.Contains('\uFFFD'))) return Full();
        var longest = names.Count == 0 ? 0 : names.Max(n => Encoding.UTF8.GetByteCount(n));
        var lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<char> chars = stackalloc char[512];
        ReadOnlySpan<byte> records = _directory.AsSpan(0, _size);
        using var selected = new MemoryStream(1024);
        ushort matches = 0;
        for (int i = 0; i < _count; i++)
        {
            if ((i & 255) == 0) _ct.ThrowIfCancellationRequested();
            if (records.Length < RecordSize || U32(records) != 0x02014b50) return Full();
            int nameSize = U16(records[28..]);
            int size = RecordSize + nameSize + U16(records[30..]) + U16(records[32..]);
            if (size > records.Length || U16(records[34..]) != 0 || U32(records[42..]) >= _start) return Full();
            var name = records.Slice(RecordSize, nameSize);
            // A legacy writer may store names in a local code page without the
            // UTF-8 bit. Never lose a referenced icon/JAR by guessing its encoding.
            if (!Ascii.IsValid(name) && ((U16(records[8..]) & 0x800) == 0 || !System.Text.Unicode.Utf8.IsValid(name)))
                return Full();
            if (nameSize <= longest &&
                Encoding.UTF8.TryGetChars(name, chars, out var written) &&
                lookup.Contains(chars[..written]))
            {
                selected.Write(records[..size]);
                ++matches;
            }
            records = records[size..];
        }
        if (!records.IsEmpty) return Full();

        Span<byte> end = stackalloc byte[EndSize];
        end.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(end[8..], matches);
        BinaryPrimitives.WriteUInt16LittleEndian(end[10..], matches);
        BinaryPrimitives.WriteUInt32LittleEndian(end[12..], (uint)selected.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(end[16..], (uint)_start);
        selected.Write(end);
        return new ZipArchive(new DirectoryView(_source, _start, selected.GetBuffer().AsMemory(0, (int)selected.Length)), ZipArchiveMode.Read);
    }

    public void Dispose()
    {
        if (_directory != null) ArrayPool<byte>.Shared.Return(_directory);
        _directory = null;
    }

    // Views are used sequentially. Reading the projected tail never reads beyond
    // the actual directory and never mutates an archive on disk.
    private sealed class DirectoryView(Stream source, long start, ReadOnlyMemory<byte> tail) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => start + tail.Length;
        public override long Position { get; set; }
        public override long Seek(long offset, SeekOrigin origin)
        {
            var position = checked(offset + (origin switch
            {
                SeekOrigin.Begin => 0L, SeekOrigin.Current => Position, SeekOrigin.End => Length,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            }));
            if (position < 0) throw new IOException();
            return Position = position;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (Position < 0) throw new IOException();
            if (Position >= Length || buffer.Length == 0) return 0;
            int n;
            if (Position < start)
            {
                if (source.Position != Position) source.Position = Position;
                n = source.Read(buffer[..(int)Math.Min(buffer.Length, start - Position)]);
            }
            else
            {
                n = (int)Math.Min(buffer.Length, Length - Position);
                tail.Span.Slice((int)(Position - start), n).CopyTo(buffer);
            }
            Position += n;
            return n;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
