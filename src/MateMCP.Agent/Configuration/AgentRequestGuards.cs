using System.Net;

namespace MateMCP.Agent.Configuration;

public static class AgentRequestGuards
{
    public static bool IsLoopback(IPAddress? remoteAddress)
        => remoteAddress is not null && IPAddress.IsLoopback(remoteAddress);
}
