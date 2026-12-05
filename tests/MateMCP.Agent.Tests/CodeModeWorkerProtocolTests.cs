using System.Buffers.Binary;
using System.Text;
using MateMCP.Agent.Tools;

namespace MateMCP.Agent.Tests;

public sealed class CodeModeWorkerProtocolTests
{
    [Fact]
    public async Task Writes_and_reads_a_length_prefixed_frame()
    {
        var message = CodeModeWorkerProtocol.SerializeMessage("execute", 42, new { source = "return 42;" });
        using var stream = new MemoryStream();

        await CodeModeWorkerProtocol.WriteFrameAsync(stream, message);
        stream.Position = 0;
        var frame = await CodeModeWorkerProtocol.ReadFrameAsync(stream);

        Assert.Equal(message, frame);
        var decoded = CodeModeWorkerProtocol.DeserializeMessage(frame!);
        Assert.Equal(CodeModeWorkerProtocol.CurrentVersion, decoded.Version);
        Assert.Equal("execute", decoded.Type);
        Assert.Equal(42, decoded.Id);
        Assert.Equal("return 42;", decoded.Payload.GetProperty("source").GetString());
    }

    [Fact]
    public async Task Reads_frames_when_stream_returns_partial_chunks()
    {
        var message = CodeModeWorkerProtocol.SerializeMessage("completed", 7, new { result = 7 });
        using var buffer = new MemoryStream();
        await CodeModeWorkerProtocol.WriteFrameAsync(buffer, message);
        using var stream = new ChunkedReadStream(buffer.ToArray(), 2);

        var frame = await CodeModeWorkerProtocol.ReadFrameAsync(stream);

        Assert.Equal(message, frame);
    }

    [Fact]
    public async Task Returns_null_only_for_clean_end_of_stream()
    {
        using var stream = new MemoryStream();

        Assert.Null(await CodeModeWorkerProtocol.ReadFrameAsync(stream));
    }

    [Fact]
    public async Task Rejects_empty_and_oversized_frames_before_payload_allocation()
    {
        using var empty = new MemoryStream(new byte[4]);
        await Assert.ThrowsAsync<InvalidDataException>(() => CodeModeWorkerProtocol.ReadFrameAsync(empty));

        var oversizedHeader = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(oversizedHeader, 4096);
        using var oversized = new MemoryStream(oversizedHeader);
        await Assert.ThrowsAsync<InvalidDataException>(() => CodeModeWorkerProtocol.ReadFrameAsync(oversized, 128));
    }

    [Fact]
    public async Task Rejects_truncated_headers_and_payloads()
    {
        using var shortHeader = new MemoryStream([0, 0]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => CodeModeWorkerProtocol.ReadFrameAsync(shortHeader));

        using var shortPayload = new MemoryStream([0, 0, 0, 3, 1, 2]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => CodeModeWorkerProtocol.ReadFrameAsync(shortPayload));
    }

    [Theory]
    [InlineData("{\"version\":2,\"type\":\"execute\",\"id\":1,\"payload\":{}}")]
    [InlineData("{\"version\":1,\"type\":\"unknown\",\"id\":1,\"payload\":{}}")]
    [InlineData("{\"version\":1,\"type\":\"execute\",\"id\":0,\"payload\":{}}")]
    [InlineData("{\"version\":1,\"type\":\"execute\",\"id\":1,\"payload\":{},\"extra\":true}")]
    [InlineData("{\"version\":1,\"type\":\"execute\",\"type\":\"failed\",\"id\":1,\"payload\":{}}")]
    public void Rejects_unsupported_or_ambiguous_messages(string json)
    {
        Assert.Throws<InvalidDataException>(() =>
            CodeModeWorkerProtocol.DeserializeMessage(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void Rejects_non_object_payloads_when_deserializing()
    {
        const string json = """{"version":1,"type":"execute","id":1,"payload":null}""";
        Assert.Throws<InvalidDataException>(() =>
            CodeModeWorkerProtocol.DeserializeMessage(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void Rejects_unknown_types_and_invalid_ids_when_serializing()
    {
        Assert.Throws<InvalidDataException>(() =>
            CodeModeWorkerProtocol.SerializeMessage("not-a-message", 1, new { }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CodeModeWorkerProtocol.SerializeMessage("execute", 0, new { }));
    }

    private sealed class ChunkedReadStream(byte[] data, int chunkSize) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var slice = buffer[..Math.Min(buffer.Length, chunkSize)];
            return base.ReadAsync(slice, cancellationToken);
        }
    }
}
