using Microsoft.Extensions.Logging;

namespace MateMCP.Relay;

public static class RelayLoggingConfiguration
{
    public static void Configure(ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);

        // ASP.NET Core's Hosting.Diagnostics request-start/request-finish messages include
        // the complete request URL, including query parameters. API-key MCP links carry
        // credentials in the query string, so suppress this category and rely on Relay's
        // structured request diagnostics, which log Path (never QueryString).
        logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);
    }
}
