namespace MateMCP.Agent.Companion.Services;

public static class DeviceTimestampFormatter
{
    public static string FormatLastUsed(DateTimeOffset? lastUsedAt) =>
        lastUsedAt is null || lastUsedAt.Value.Year == 1
            ? "Never used"
            : $"Last used {lastUsedAt.Value.LocalDateTime:g}";
}