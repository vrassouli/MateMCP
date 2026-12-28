namespace MateMCP.Agent.Companion.Services;

// Only non-secret metadata crosses from the issuance panel to the device list.
public sealed record DeviceApiKeyIssued(string DeviceId, string? KeyId, DateTimeOffset CreatedAt);

internal sealed class DeviceManagementSnapshot
{
    private long _generation;
    public DeviceManagementStatus? Status { get; private set; }

    public long BeginRefresh() => ++_generation;

    public bool TryApply(long generation, DeviceManagementStatus? status)
    {
        if (generation != _generation)
            return false;

        Status = status;
        return true;
    }

    public void ApplyIssuedKey(DeviceApiKeyIssued issue)
    {
        // A poll started before issuance can contain obsolete key metadata.
        ++_generation;
        if (Status is not { } status)
            return;

        Status = status with
        {
            Devices = status.Devices.Select(device => device.Id == issue.DeviceId
                ? device with
                {
                    ApiKeyStatus = "active",
                    ApiKeyId = issue.KeyId,
                    ApiKeyCreatedAt = issue.CreatedAt,
                    ApiKeyLastUsedAt = null
                }
                : device).ToArray()
        };
    }
}
