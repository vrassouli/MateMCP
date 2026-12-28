using System.Net;
using Microsoft.AspNetCore.Builder;
using MateMCP.Relay;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MateMCP.Relay.Tests;

public sealed class RelayForwardedHeadersTests
{
    [Fact]
    public async Task Configured_reverse_proxy_can_forward_public_https_scheme()
    {
        var options = CreateOptions("192.168.200.34");
        var context = CreateForwardedRequest("192.168.200.34");

        await ApplyForwardedHeadersAsync(context, options);

        Assert.True(context.Request.IsHttps);
    }

    [Fact]
    public async Task Untrusted_proxy_cannot_spoof_public_https_scheme()
    {
        var options = CreateOptions("192.168.200.34");
        var context = CreateForwardedRequest("192.168.200.35");

        await ApplyForwardedHeadersAsync(context, options);

        Assert.False(context.Request.IsHttps);
    }

    private static ForwardedHeadersOptions CreateOptions(string trustedProxy)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Relay:TrustedProxyAddresses:0"] = trustedProxy
            })
            .Build();

        var options = new ForwardedHeadersOptions();
        RelayForwardedHeadersConfiguration.Configure(options, configuration);
        return options;
    }

    private static DefaultHttpContext CreateForwardedRequest(string remoteIp)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        return context;
    }

    private static Task ApplyForwardedHeadersAsync(HttpContext context, ForwardedHeadersOptions options)
    {
        var middleware = new ForwardedHeadersMiddleware(
            _ => Task.CompletedTask,
            NullLoggerFactory.Instance,
            Options.Create(options));
        return middleware.Invoke(context);
    }
}
