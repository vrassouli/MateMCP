using System.Buffers.Binary;
using System.Text.Json;

namespace MateMCP.Agent.Tools;

public readonly record struct CodeModeWorkerMessage(
    int Version,
    string Type,
    long Id,
    JsonElement Payload);

/// <summary>
/// Strict, bounded framing for the private Code Mode worker IPC channel.
/// This type does not create processes or provide an isolation boundary.
/// </summary>
public static class CodeModeWorkerProtocol
{
    public const int CurrentVersion = 1;
    public const int MaxFrameBytes = 8 * 1024 * 1024;
    private const int HeaderLength = sizeof(uint);

    private static readonly HashSet<string> MessageTypes = new(StringComparer.Ordinal)
    {
        "execute",
        "invoke",
        "invoke_batch",
        "include",
        "completed",
        "failed",
        "invoke_result",
        "cancelled"
    };

    public static byte[] SerializeMessage<TPayload>(string type, long id, TPayload payload)
    {
        ValidateMessageType(type);
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        ArgumentNullException.ThrowIfNull(payload);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = CurrentVersion,
            type,
            id,
            payload
        });

        ValidateFrameLength(bytes.Length);
        using (var document = JsonDocument.Parse(bytes))
        {
            if (document.RootElement.GetProperty("payload").ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Worker IPC payload must be a JSON object.");
        }
        return bytes;
    }

    public static CodeModeWorkerMessage DeserializeMessage(ReadOnlySpan<byte> utf8Json)
    {
        ValidateFrameLength(utf8Json.Length);

        using var document = JsonDocument.Parse(utf8Json.ToArray());
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Worker IPC message must be a JSON object.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!names.Add(property.Name))
                throw new InvalidDataException($"Worker IPC message contains duplicate property '{property.Name}'.");
        }

        if (names.Count != 4 ||
            !names.Contains("version") ||
            !names.Contains("type") ||
            !names.Contains("id") ||
            !names.Contains("payload"))
        {
            throw new InvalidDataException("Worker IPC message must contain exactly version, type, id, and payload.");
        }

        var version = root.GetProperty("version");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var versionNumber) ||
            versionNumber != CurrentVersion)
        {
            throw new InvalidDataException("Worker IPC protocol version is unsupported.");
        }

        var typeElement = root.GetProperty("type");
        if (typeElement.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Worker IPC message type must be a string.");

        var type = typeElement.GetString()!;
        ValidateMessageType(type);

        var idElement = root.GetProperty("id");
        if (idElement.ValueKind != JsonValueKind.Number || !idElement.TryGetInt64(out var id) || id <= 0)
            throw new InvalidDataException("Worker IPC message ID must be a positive integer.");

        var payload = root.GetProperty("payload");
        if (payload.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Worker IPC payload must be a JSON object.");

        return new CodeModeWorkerMessage(versionNumber, type, id, payload.Clone());
    }

    public static async Task WriteFrameAsync(
        Stream destination,
        ReadOnlyMemory<byte> utf8Json,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ValidateFrameLength(utf8Json.Length);

        var header = new byte[HeaderLength];
        BinaryPrimitives.WriteUInt32BigEndian(header, checked((uint)utf8Json.Length));
        await destination.WriteAsync(header, cancellationToken);
        await destination.WriteAsync(utf8Json, cancellationToken);
        await destination.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Returns null only when the stream ends before any byte of a new frame.
    /// A partial header or payload is a protocol error.
    /// </summary>
    public static async Task<byte[]?> ReadFrameAsync(
        Stream source,
        int maxFrameBytes = MaxFrameBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (maxFrameBytes is < 1 or > MaxFrameBytes)
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes));

        var header = new byte[HeaderLength];
        var headerRead = 0;
        while (headerRead < HeaderLength)
        {
            var count = await source.ReadAsync(header.AsMemory(headerRead), cancellationToken);
            if (count == 0)
            {
                if (headerRead == 0) return null;
                throw new EndOfStreamException("Worker IPC frame header was truncated.");
            }

            headerRead += count;
        }

        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length == 0)
            throw new InvalidDataException("Worker IPC frame cannot be empty.");
        if (length > maxFrameBytes)
            throw new InvalidDataException($"Worker IPC frame exceeds the {maxFrameBytes} byte limit.");

        var payload = new byte[checked((int)length)];
        var payloadRead = 0;
        while (payloadRead < payload.Length)
        {
            var count = await source.ReadAsync(payload.AsMemory(payloadRead), cancellationToken);
            if (count == 0)
                throw new EndOfStreamException("Worker IPC frame payload was truncated.");

            payloadRead += count;
        }

        return payload;
    }

    private static void ValidateMessageType(string type)
    {
        if (string.IsNullOrWhiteSpace(type) || !MessageTypes.Contains(type))
            throw new InvalidDataException("Worker IPC message type is unknown.");
    }

    private static void ValidateFrameLength(int length)
    {
        if (length is < 1 or > MaxFrameBytes)
            throw new InvalidDataException($"Worker IPC frame length must be between 1 and {MaxFrameBytes} bytes.");
    }
}
