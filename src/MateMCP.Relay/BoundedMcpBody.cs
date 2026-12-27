namespace MateMCP.Relay;

internal static class BoundedMcpBody
{
    public static async Task<byte[]?> ReadAsync(Stream source, int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var remaining = (long)limit - output.Length;
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining + 1)), ct);
            if (read == 0) return output.ToArray();
            if (read > remaining) return null;
            output.Write(buffer, 0, read);
        }
    }
}