using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace ShipLean.Backups;

// TarReader allocates as many bytes as an extended header (or a GNU long name) says it holds, before it reads them. This
// follows the tar blocks as they are read and throws InvalidDataException at a header that claims more than
// MaxMetadataBytes, so the allocation never happens. It can't seek, so every block passes through here. Source stays open.
internal sealed class TarLengthGuardStream(Stream source) : Stream
{
    public const int MaxMetadataBytes = 1024 * 1024;

    private const int BlockSize = 512;
    private const int SizeOffset = 124;
    private const int SizeLength = 12;
    private const int TypeOffset = 156;

    private readonly byte[] _header = new byte[BlockSize];
    private int _headerFilled;

    // What is left of the entry's data and padding before the next header.
    private long _skip;

    // The data of an extended header while it passes, since it may give the next entry's size.
    private MemoryStream? _attributes;
    private long? _nextSize;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = source.Read(buffer);
        Follow(buffer[..read]);
        return read;
    }

    public override void Flush()
    {
        // Nothing is ever written.
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void Follow(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            if (_skip > 0)
            {
                var data = (int)Math.Min(_skip, bytes.Length);
                _attributes?.Write(bytes[..(int)Math.Min(data, _attributes.Capacity - _attributes.Length)]);
                _skip -= data;
                bytes = bytes[data..];
                continue;
            }

            var part = Math.Min(BlockSize - _headerFilled, bytes.Length);
            bytes[..part].CopyTo(_header.AsSpan(_headerFilled));
            _headerFilled += part;
            bytes = bytes[part..];
            if (_headerFilled == BlockSize)
            {
                _headerFilled = 0;
                FollowHeader();
            }
        }
    }

    private void FollowHeader()
    {
        if (_attributes is not null)
        {
            _nextSize = SizeAttribute(_attributes) ?? _nextSize;
            _attributes = null;
        }

        var type = (char)_header[TypeOffset];
        var size = HeaderSize(_header.AsSpan(SizeOffset, SizeLength));
        if (type is 'x' or 'g' or 'L' or 'K')
        {
            if (size > MaxMetadataBytes)
            {
                throw new InvalidDataException($"An archive header claims {size} bytes of metadata; the limit is {MaxMetadataBytes}.");
            }

            _attributes = type == 'x' ? new MemoryStream(new byte[size], 0, (int)size, writable: true, publiclyVisible: true) : null;
            _attributes?.SetLength(0);
        }
        else
        {
            size = _nextSize ?? size;
            _nextSize = null;
        }

        _skip = (Math.Min(size, long.MaxValue - BlockSize) + BlockSize - 1) / BlockSize * BlockSize;
    }

    // Octal digits, or a binary number when the first bit is set.
    private static long HeaderSize(ReadOnlySpan<byte> field)
    {
        if ((field[0] & 0x80) != 0)
        {
            var binary = BinaryPrimitives.ReadUInt64BigEndian(field[^sizeof(ulong)..]);
            var tooLarge = field[0] != 0x80 || field[1..^sizeof(ulong)].ContainsAnyExcept((byte)0) || binary > long.MaxValue;
            return tooLarge ? long.MaxValue : (long)binary;
        }

        var size = 0L;
        foreach (var digit in field.Trim(" \0"u8))
        {
            size = digit is >= (byte)'0' and <= (byte)'7'
                ? (size * 8) + digit - '0'
                : throw new InvalidDataException("An archive header holds a size that is not a number.");
        }

        return size;
    }

    // The records are lines of "<length> <key>=<value>".
    private static long? SizeAttribute(MemoryStream attributes)
    {
        var values = Encoding.UTF8.GetString(attributes.ToArray())
            .Split('\n')
            .Select(record => record[(record.IndexOf(' ', StringComparison.Ordinal) + 1)..])
            .Where(record => record.StartsWith("size=", StringComparison.Ordinal))
            .Select(record => long.TryParse(record.AsSpan("size=".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                ? size
                : throw new InvalidDataException("An archive header holds a size that is not a number."))
            .ToList();
        return values.Count == 0 ? null : values[^1];
    }
}
