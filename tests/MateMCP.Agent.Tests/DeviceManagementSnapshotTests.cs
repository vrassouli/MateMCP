using MateMCP.Agent.Companion.Services;

namespace MateMCP.Agent.Tests;

public sealed class DeviceManagementSnapshotTests
{
    [Theory]
    [InlineData("none", null)]
    [InlineData("active", "old-key")]
    public void Successful_issuance_updates_parent_before_render_and_discards_preissue_poll(
        string previousStatus, string? previousKey)
    {
        var snapshot = new DeviceManagementSnapshot();
        var now = DateTimeOffset.UtcNow;
        var previous = new ManagedDevice("device", "Device", "windows", "online", now,
            now, null, "https://relay.example/mcp/device", true, previousStatus,
            now.AddDays(-1), now.AddDays(-1), previousKey);
        var other = previous with { Id = "other", IsCurrent = false };
        var before = new DeviceManagementStatus(true, false, "device", [previous, other]);
        Assert.True(snapshot.TryApply(snapshot.BeginRefresh(), before));
        var oldPoll = snapshot.BeginRefresh();

        snapshot.ApplyIssuedKey(new DeviceApiKeyIssued("device", "new-key", now));

        var rendered = snapshot.Status!.Devices[0];
        Assert.Equal("active", rendered.ApiKeyStatus);
        Assert.Equal("new-key", rendered.ApiKeyId);
        Assert.Equal(now, rendered.ApiKeyCreatedAt);
        Assert.Null(rendered.ApiKeyLastUsedAt);
        Assert.Equal(previous.McpUrl, rendered.McpUrl);
        Assert.Same(other, snapshot.Status.Devices[1]);
        Assert.False(snapshot.TryApply(oldPoll, before));
        Assert.Equal("new-key", snapshot.Status.Devices[0].ApiKeyId);

        var refresh = snapshot.BeginRefresh();
        Assert.True(snapshot.TryApply(refresh, before with { Devices = [rendered, other] }));
        Assert.Equal("new-key", snapshot.Status!.Devices[0].ApiKeyId);

        var revoked = rendered with { ApiKeyStatus = "revoked" };
        Assert.True(snapshot.TryApply(snapshot.BeginRefresh(), before with { Devices = [revoked, other] }));
        Assert.Equal("revoked", snapshot.Status!.Devices[0].ApiKeyStatus);
    }

    [Fact]
    public void Late_poll_cannot_overwrite_a_newer_device_refresh()
    {
        var snapshot = new DeviceManagementSnapshot();
        var older = snapshot.BeginRefresh();
        var newer = snapshot.BeginRefresh();
        var current = new DeviceManagementStatus(true, false, "device", []);
        Assert.True(snapshot.TryApply(newer, current));
        Assert.False(snapshot.TryApply(older, null));
        Assert.Same(current, snapshot.Status);
    }
}
