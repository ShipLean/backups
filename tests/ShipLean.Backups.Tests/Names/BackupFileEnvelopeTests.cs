using System.Text;

namespace ShipLean.Backups.Tests.Names;

[TestFixture]
public class BackupFileEnvelopeTests
{
    [Test]
    public async Task Envelope_WhenWrittenAndRead_ShouldRoundTripKeyTypeAndBytes()
    {
        var bytes = new byte[300_000];
        new Random(781).NextBytes(bytes);
        using var envelope = new MemoryStream();
        await BackupFileEnvelope.WriteAsync(envelope, new("attachments/9f1c2d3e"), "image/png", new MemoryStream(bytes), CancellationToken.None);
        envelope.Position = 0;

        var (file, contentType, content) = await BackupFileEnvelope.ReadAsync(envelope);

        file.ShouldBe(new BackupFile("attachments/9f1c2d3e"));
        contentType.ShouldBe("image/png");
        using var rest = new MemoryStream();
        await content.CopyToAsync(rest);
        rest.ToArray().ShouldBe(bytes);
    }

    [Test]
    public async Task Envelope_WhenSourceNotSeekable_ShouldRoundTrip()
    {
        var bytes = Encoding.UTF8.GetBytes("not seekable, with a newline\nand non-ASCII: é中");
        using var source = new NonSeekableStream(bytes);
        using var envelope = new MemoryStream();
        await BackupFileEnvelope.WriteAsync(envelope, new("notes/café.txt"), "text/plain; charset=\"utf-8\"", source, CancellationToken.None);
        envelope.Position = 0;
        using var readFrom = new NonSeekableStream(envelope.ToArray());

        var (file, contentType, content) = await BackupFileEnvelope.ReadAsync(readFrom);

        file.ShouldBe(new BackupFile("notes/café.txt"));
        contentType.ShouldBe("text/plain; charset=\"utf-8\"");
        using var rest = new MemoryStream();
        await content.CopyToAsync(rest);
        rest.ToArray().ShouldBe(bytes);
    }

    [TestCase("")]
    [TestCase("SLBLOB2\n{\"key\":\"a\",\"contentType\":\"t\"}\nbody")]
    [TestCase("SLBLOB1\n{\"key\":\"a\",\"contentType\":\"t\"}")]
    [TestCase("SLBLOB1\nnot json\nbody")]
    [TestCase("SLBLOB1\n{\"key\":\"a\"}\nbody")]
    [TestCase("SLBLOB1\n{\"key\":\"a\",\"contentType\":null}\nbody")]
    [TestCase("SLBLOB1\nnull\nbody")]
    public async Task Envelope_WhenHeaderDamaged_ShouldThrow(string damaged)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(damaged));

        await Should.ThrowAsync<InvalidDataException>(async () => await BackupFileEnvelope.ReadAsync(input));
    }

    // Backups outlive the code, so the bytes are pinned: the magic, camelCase names, no spaces, one LF, then the content.
    private const string Golden = "SLBLOB1\n{\"key\":\"attachments/ab\",\"contentType\":\"image/png\"}\nBODY";

    [Test]
    public async Task Envelope_WhenNoVersion_ShouldMatchTodaysBytes()
    {
        using var envelope = new MemoryStream();

        await BackupFileEnvelope.WriteAsync(envelope, new("attachments/ab"), "image/png", new MemoryStream("BODY"u8.ToArray()), CancellationToken.None);

        Encoding.UTF8.GetString(envelope.ToArray()).ShouldBe(Golden);
    }

    [Test]
    public async Task Envelope_WhenReadingTheExactBytes_ShouldParseThem()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(Golden));

        var (file, contentType, content) = await BackupFileEnvelope.ReadAsync(input);

        file.ShouldBe(new BackupFile("attachments/ab"));
        contentType.ShouldBe("image/png");
        (await new StreamReader(content).ReadToEndAsync()).ShouldBe("BODY");
    }

    // {"key":"a","contentType":""} is 28 bytes; the content type fills the rest of the limit.
    private static string ContentTypeFor(int metadataBytes) => new('t', metadataBytes - 28);

    [Test]
    public async Task Envelope_WhenMetadataExactlyFourKilobytes_ShouldRoundTrip()
    {
        var contentType = ContentTypeFor(BackupFileEnvelope.MaxMetadataBytes);
        using var envelope = new MemoryStream();
        await BackupFileEnvelope.WriteAsync(envelope, new("a"), contentType, new MemoryStream(), CancellationToken.None);
        // 8 bytes of magic and the closing LF around the JSON line; there is no content.
        (envelope.Length - 9).ShouldBe(4096);
        envelope.Position = 0;

        var (_, readType, _) = await BackupFileEnvelope.ReadAsync(envelope);

        readType.ShouldBe(contentType);
    }

    [Test]
    public async Task Envelope_WhenMetadataOverFourKilobytes_ShouldThrow()
    {
        var contentType = ContentTypeFor(BackupFileEnvelope.MaxMetadataBytes + 1);
        using var output = new MemoryStream();
        await Should.ThrowAsync<ArgumentException>(async () => await BackupFileEnvelope.WriteAsync(
            output, new("a"), contentType, new MemoryStream(), CancellationToken.None));
        output.Length.ShouldBe(0);

        var line = $"{{\"key\":\"a\",\"contentType\":\"{contentType}\"}}";
        Encoding.UTF8.GetByteCount(line).ShouldBe(4097);
        using var oversized = new MemoryStream(Encoding.UTF8.GetBytes($"SLBLOB1\n{line}\nbody"));
        await Should.ThrowAsync<InvalidDataException>(async () => await BackupFileEnvelope.ReadAsync(oversized));
    }

    [TestCase("../outside")]
    [TestCase("/rooted")]
    [TestCase("a/./b")]
    [TestCase("a.tmp")]
    [TestCase("")]
    public async Task Envelope_WhenKeyInvalid_ShouldThrow(string key)
    {
        using var output = new MemoryStream();
        await Should.ThrowAsync<ArgumentException>(async () => await BackupFileEnvelope.WriteAsync(
            output, new(key), "text/plain", new MemoryStream(), CancellationToken.None));
        output.Length.ShouldBe(0);

        var forged = $"SLBLOB1\n{{\"key\":\"{key}\",\"contentType\":\"text/plain\"}}\nbody";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(forged));
        await Should.ThrowAsync<InvalidDataException>(async () => await BackupFileEnvelope.ReadAsync(input));
    }

    [Test]
    public async Task Envelope_WhenVersioned_ShouldAddOnlyTheVersionAndRoundTrip()
    {
        using var envelope = new MemoryStream();
        await BackupFileEnvelope.WriteAsync(envelope, new("a", "0042Ab"), "t", new MemoryStream("BODY"u8.ToArray()), CancellationToken.None);
        Encoding.UTF8.GetString(envelope.ToArray()).ShouldBe("SLBLOB1\n{\"key\":\"a\",\"contentType\":\"t\",\"version\":\"0042Ab\"}\nBODY");
        envelope.Position = 0;

        var (file, _, _) = await BackupFileEnvelope.ReadAsync(envelope);

        file.ShouldBe(new BackupFile("a", "0042Ab"));
    }

    [TestCase("")]
    [TestCase("1/2")]
    [TestCase("123456789012345678901234567890123")]
    public async Task Envelope_WhenVersionInvalid_ShouldThrow(string version)
    {
        using var output = new MemoryStream();
        await Should.ThrowAsync<ArgumentException>(async () => await BackupFileEnvelope.WriteAsync(
            output, new("a", version), "t", new MemoryStream(), CancellationToken.None));
        output.Length.ShouldBe(0);

        using var input = new MemoryStream(Encoding.UTF8.GetBytes($"SLBLOB1\n{{\"key\":\"a\",\"contentType\":\"t\",\"version\":\"{version}\"}}\n"));
        await Should.ThrowAsync<InvalidDataException>(async () => await BackupFileEnvelope.ReadAsync(input));
    }

    // Reads and nothing else: no Length, no Position, no Seek.
    private sealed class NonSeekableStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
