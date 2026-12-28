using MateMCP.Relay;

namespace MateMCP.Relay.Tests;

public sealed class BoundedMcpBodyTests
{
    [Theory]
    [InlineData(0, 64)]
    [InlineData(64, 64)]
    [InlineData(32768, 32768)]
    public async Task Accepts_body_at_or_below_limit(int size, int limit)
    {
        using var body = new MemoryStream(new byte[size]);
        var bytes = await BoundedMcpBody.ReadAsync(body, limit, CancellationToken.None);
        Assert.NotNull(bytes);
        Assert.Equal(size, bytes.Length);
    }

    [Fact]
    public async Task Stops_reading_as_soon_as_body_exceeds_limit()
    {
        using var body = new MemoryStream(new byte[1024 * 1024]);
        Assert.Null(await BoundedMcpBody.ReadAsync(body, 65536, CancellationToken.None));
        Assert.Equal(65537, body.Position);
    }
}