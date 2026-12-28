using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;

namespace MateMCP.Relay;

public static class RelayForwardedHeadersConfiguration
{
    public static void Configure(ForwardedHeadersOptions forwarded, IConfiguration configuration)
    {
        forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        forwarded.ForwardLimit = 1;
        forwarded.KnownProxies.Clear();
        forwarded.KnownIPNetworks.Clear();

        var trustedProxyAddresses = configuration.GetSection("Relay:TrustedProxyAddresses").Get<string[]>()
            ?? ["127.0.0.1", "::1"];

        foreach (var address in trustedProxyAddresses)
        {
            if (IPAddress.TryParse(address, out var parsed))
                forwarded.KnownProxies.Add(parsed);
        }
    }
}
