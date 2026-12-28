namespace MateMCP.Agent.Companion.Services;

public sealed record DeviceManagementStatus(bool Enrolled, bool EnrollmentSuppressed, string? CurrentDeviceId,
    IReadOnlyList<ManagedDevice> Devices, string? UpstreamError = null, string? AccountEmail = null);
public sealed record ManagedDevice(string Id, string Name, string Platform, string Status, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt, DateTimeOffset? LastUsedAt, string McpUrl, bool IsCurrent, string ApiKeyStatus = "none", DateTimeOffset? ApiKeyCreatedAt = null, DateTimeOffset? ApiKeyLastUsedAt = null, string? ApiKeyId = null, bool? ApiKeyRecoverable = null);
