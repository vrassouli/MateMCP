using System.Diagnostics;
using MateMCP.Agent.Browser;
using MateMCP.Agent.Tools;

namespace MateMCP.Agent.Tests;

public sealed class BrowserAutomationTests
{
    [Theory]
    [InlineData(null, "auto")]
    [InlineData("", "auto")]
    [InlineData(" AUTO ", "auto")]
    [InlineData("google-chrome", "chrome")]
    [InlineData("edge", "msedge")]
    [InlineData("microsoft-edge", "msedge")]
    public void Browser_channels_are_normalized(string? input, string expected)
        => Assert.Equal(expected, BrowserAutomationService.NormalizeChannel(input));

    [Fact]
    public void Unsupported_browser_channel_is_rejected()
        => Assert.Throws<ArgumentException>(() => BrowserAutomationService.NormalizeChannel("firefox"));

    [Fact]
    public async Task DevTools_port_is_accepted_after_launcher_process_exits()
    {
        var profile = Path.Combine(Path.GetTempPath(), "MateMCP", "browser-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);

        var launcherStartInfo = new ProcessStartInfo(
            OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe" : "/bin/sh")
        {
            UseShellExecute = false
        };
        if (OperatingSystem.IsWindows())
        {
            launcherStartInfo.ArgumentList.Add("/c");
            launcherStartInfo.ArgumentList.Add("exit 0");
        }
        else
        {
            launcherStartInfo.ArgumentList.Add("-c");
            launcherStartInfo.ArgumentList.Add("exit 0");
        }

        using var launcher = Process.Start(launcherStartInfo)
            ?? throw new InvalidOperationException("Could not start the launcher test process.");

        try
        {
            await launcher.WaitForExitAsync();
            Assert.Equal(0, launcher.ExitCode);

            await File.WriteAllTextAsync(
                Path.Combine(profile, "DevToolsActivePort"),
                "9222" + Environment.NewLine + "/devtools/browser/test");

            var port = await BrowserAutomationService.WaitForDevToolsPortAsync(
                profile, launcher, CancellationToken.None);

            Assert.Equal(9222, port);
        }
        finally
        {
            try { Directory.Delete(profile, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("http://localhost:5000/")]
    [InlineData("https://example.com/path?q=1")]
    [InlineData("http://192.168.1.2:8080/admin")]
    public void Http_urls_are_accepted(string value)
        => Assert.Equal(value, BrowserAutomationService.ValidateUrl(value).AbsoluteUri);

    [Theory]
    [InlineData("file:///tmp/index.html")]
    [InlineData("javascript:alert(1)")]
    [InlineData("about:blank")]
    [InlineData("not-a-url")]
    [InlineData("https://user:pass@example.com/")]
    public void Unsafe_or_non_http_urls_are_rejected(string value)
        => Assert.Throws<ArgumentException>(() => BrowserAutomationService.ValidateUrl(value));

    [Theory]
    [InlineData("return", "ENTER")]
    [InlineData("escape", "ESC")]
    [InlineData("command", "META")]
    [InlineData("win", "META")]
    [InlineData("ArrowLeft", "LEFT")]
    [InlineData("f12", "F12")]
    [InlineData("a", "A")]
    public void Browser_keys_are_normalized(string input, string expected)
        => Assert.Equal(expected, BrowserAutomationService.NormalizeBrowserKey(input));

    [Fact]
    public void Browser_editing_commands_use_cdp_protocol_tokens()
    {
        Assert.Equal(new[] { "selectAll" }, BrowserAutomationService.BrowserEditingCommands("A", ["CTRL"], keyDown: true));
        Assert.Equal(new[] { "selectAll" }, BrowserAutomationService.BrowserEditingCommands("A", ["META"], keyDown: true));
        Assert.Equal(new[] { "undo" }, BrowserAutomationService.BrowserEditingCommands("Z", ["META"], keyDown: true));
        Assert.Equal(new[] { "redo" }, BrowserAutomationService.BrowserEditingCommands("Z", ["META", "SHIFT"], keyDown: true));
        Assert.Empty(BrowserAutomationService.BrowserEditingCommands("A", ["META"], keyDown: false));
        Assert.Empty(BrowserAutomationService.BrowserEditingCommands("A", [], keyDown: true));
    }
    [Fact]
    public void Unsupported_browser_key_is_rejected()
        => Assert.Throws<ArgumentException>(() => BrowserAutomationService.NormalizeBrowserKey("MAGIC_KEY"));

    [Fact]
    public void Browser_tools_are_published_in_the_MCP_catalog()
    {
        var expected = new[]
        {
            "browser_open",
            "browser_snapshot",
            "browser_click",
            "browser_fill",
            "browser_fill_secret",
            "browser_screenshot",
            "browser_set_viewport",
            "browser_reload",
            "browser_back",
            "browser_forward",
            "browser_diagnostics",
            "browser_close"
        };

        foreach (var tool in expected)
            Assert.Contains(tool, McpToolCatalog.Names);
    }
}
