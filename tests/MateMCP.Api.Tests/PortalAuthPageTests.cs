using Microsoft.AspNetCore.Http;
using MateMCP.Api.ExternalAuth;
using MateMCP.Api.Portal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

public sealed class PortalAuthPageTests
{
    [Fact]
    public async Task Registration_page_uses_verified_identity_providers_and_preserves_the_native_return_url()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MateMCP:ExternalAuth:Providers:Google:Enabled"] = "true",
            ["MateMCP:ExternalAuth:Providers:Google:ClientId"] = "google-client",
            ["MateMCP:ExternalAuth:Providers:Google:ClientSecret"] = "google-secret",
            ["MateMCP:ExternalAuth:Providers:Microsoft:Enabled"] = "true",
            ["MateMCP:ExternalAuth:Providers:Microsoft:ClientId"] = "microsoft-client",
            ["MateMCP:ExternalAuth:Providers:Microsoft:ClientSecret"] = "microsoft-secret"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAntiforgery();
        services.AddSingleton(ExternalAuthCatalog.FromConfiguration(configuration));
        using var provider = services.BuildServiceProvider();

        var registrationContext = new DefaultHttpContext { RequestServices = provider };
        registrationContext.Response.Body = new MemoryStream();
        await PortalUi.AuthPage(registrationContext, registration: true, returnUrl: "/native/authorize")
            .ExecuteAsync(registrationContext);
        registrationContext.Response.Body.Position = 0;
        using var reader = new StreamReader(registrationContext.Response.Body);
        var registrationHtml = await reader.ReadToEndAsync();

        Assert.Contains("Create your MateMCP account", registrationHtml, StringComparison.Ordinal);
        Assert.Contains("Continue with Google", registrationHtml, StringComparison.Ordinal);
        Assert.Contains("Continue with Microsoft", registrationHtml, StringComparison.Ordinal);
        Assert.Contains("returnUrl=%2Fnative%2Fauthorize", registrationHtml, StringComparison.Ordinal);
        Assert.Contains("verified identity providers", registrationHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"auth-form\"", registrationHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"password\"", registrationHtml, StringComparison.Ordinal);

        var loginContext = new DefaultHttpContext { RequestServices = provider };
        loginContext.Request.QueryString = new QueryString("?prompt=select_account");
        loginContext.Response.Body = new MemoryStream();
        await PortalUi.AuthPage(loginContext, registration: false, returnUrl: "/native/authorize")
            .ExecuteAsync(loginContext);
        loginContext.Response.Body.Position = 0;
        using var loginReader = new StreamReader(loginContext.Response.Body);
        var loginHtml = await loginReader.ReadToEndAsync();
        Assert.Contains("Sign in to MateMCP", loginHtml, StringComparison.Ordinal);
        Assert.Contains("prompt=select_account", loginHtml, StringComparison.Ordinal);
        Assert.Contains("class=\"auth-form\"", loginHtml, StringComparison.Ordinal);
        Assert.Contains("Create an account", loginHtml, StringComparison.Ordinal);
        Assert.Contains("/register?returnUrl=%2Fnative%2Fauthorize", loginHtml, StringComparison.Ordinal);
    }
}
