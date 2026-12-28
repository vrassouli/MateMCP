using System.Net;
using System.Net.Sockets;
using System.Text;
using MateMCP.Agent.Browser;

namespace MateMCP.Agent.Tests;

[Collection("Browser runtime serial")]
public sealed class BrowserRuntimeIntegrationTests
{
    [Fact]
    public async Task Dedicated_browser_open_snapshot_close_releases_profile()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MATEMCP_BROWSER_INTEGRATION"), "1", StringComparison.Ordinal))
            return;

        var channel = Environment.GetEnvironmentVariable("MATEMCP_BROWSER_CHANNEL") ??
            (OperatingSystem.IsWindows() ? "msedge" : "chrome");
        var profileRoot = Path.Combine(Path.GetTempPath(), "MateMCP", "browser");
        Directory.CreateDirectory(profileRoot);
        var profilesBefore = Directory.GetDirectories(profileRoot)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        await using var server = new LoopbackPageServer();
        await using var browser = new BrowserAutomationService();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var opened = await browser.OpenAsync(server.Url, channel, timeout.Token);
        Assert.True(opened.Active);

        var snapshot = await browser.SnapshotAsync(cancellationToken: timeout.Token);
        Assert.Equal(server.Url, snapshot.Url);

        await browser.CloseAsync(timeout.Token);
        Assert.False((await browser.GetStatusAsync(timeout.Token)).Active);

        var leftoverProfiles = Directory.GetDirectories(profileRoot)
            .Where(path => !profilesBefore.Contains(path))
            .ToArray();
        Assert.Empty(leftoverProfiles);
    }

    [Fact]
    public async Task Dedicated_browser_disposal_is_idempotent_and_bounded()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MATEMCP_BROWSER_INTEGRATION"), "1", StringComparison.Ordinal))
            return;

        var channel = Environment.GetEnvironmentVariable("MATEMCP_BROWSER_CHANNEL") ??
            (OperatingSystem.IsWindows() ? "msedge" : "chrome");
        await using var server = new LoopbackPageServer();
        var browser = new BrowserAutomationService();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var opened = await browser.OpenAsync(server.Url, channel, timeout.Token);
        Assert.True(opened.Active);

        await browser.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        await browser.DisposeAsync();
    }

    [Fact]
    public async Task Dedicated_browser_disposal_aborts_a_stalled_operation_within_bound()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MATEMCP_BROWSER_INTEGRATION"), "1", StringComparison.Ordinal))
            return;

        var channel = Environment.GetEnvironmentVariable("MATEMCP_BROWSER_CHANNEL") ??
            (OperatingSystem.IsWindows() ? "msedge" : "chrome");
        await using var server = new LoopbackPageServer();
        var browser = new BrowserAutomationService();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            var opened = await browser.OpenAsync(server.Url, channel, timeout.Token);
            Assert.True(opened.Active);

            Task stalledOperation = browser.ClickAsync(
                new BrowserSelector(Role: "button", Name: "Hang"),
                CancellationToken.None);
            await Task.Delay(250);
            if (stalledOperation.IsCompleted)
            {
                stalledOperation = browser.SnapshotAsync(cancellationToken: CancellationToken.None);
                await Task.Delay(250);
            }
            Assert.False(stalledOperation.IsCompleted, "The test page did not stall a browser operation.");

            await browser.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            var completed = await Task.WhenAny(stalledOperation, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(stalledOperation, completed);
            try { await stalledOperation; } catch { }
        }
        finally
        {
            await browser.DisposeAsync();
        }
    }
    [Fact]
    public async Task Dedicated_browser_executes_real_semantic_flow()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MATEMCP_BROWSER_INTEGRATION"), "1", StringComparison.Ordinal))
            return;

        var channel = Environment.GetEnvironmentVariable("MATEMCP_BROWSER_CHANNEL") ??
            (OperatingSystem.IsWindows() ? "msedge" : "chrome");

        await using var server = new LoopbackPageServer();
        var profileRoot = Path.Combine(Path.GetTempPath(), "MateMCP", "browser");
        Directory.CreateDirectory(profileRoot);
        var profilesBefore = Directory.GetDirectories(profileRoot)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lastStep = "starting";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var flow = RunFlowAsync(timeout.Token);
        try
        {
            await flow.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            try { await flow.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            throw new TimeoutException($"Browser runtime integration timed out after step '{lastStep}'.");
        }

        async Task RunFlowAsync(CancellationToken cancellationToken)
        {
            await using var browser = new BrowserAutomationService();

            Mark("open");
            var opened = await browser.OpenAsync(server.Url, channel, cancellationToken);
            Assert.True(opened.Active);
            Assert.Equal(channel, opened.Channel);

            Mark("initial snapshot");
            var initial = await browser.SnapshotAsync(cancellationToken: cancellationToken);
            Assert.Equal(server.Url, initial.Url);
            Assert.Contains(initial.Elements, element => element.Role == "textbox" && element.Name == "Name");
            Assert.Contains(initial.Elements, element => element.Role == "combobox" && element.Name == "Country");
            Assert.Contains(initial.Elements, element => element.Role == "checkbox" && element.Name == "Enabled" && element.Checked == false);
            Assert.Contains(initial.Elements, element => element.Role == "button" && element.Name == "Increment");
            Assert.Contains(initial.Elements, element => element.Role == "heading" && element.Name == "Count 0");

            Mark("diagnostics");
            BrowserDiagnostics diagnostics = new([], false);
            for (var attempt = 0; attempt < 20; attempt++)
            {
                diagnostics = await browser.GetDiagnosticsAsync(100, includeInfo: true, clear: false, cancellationToken: cancellationToken);
                var hasConsole = diagnostics.Entries.Any(entry => entry.Text.Contains("MateMCP diagnostic error", StringComparison.Ordinal));
                var hasException = diagnostics.Entries.Any(entry => entry.Text.Contains("MateMCP page exception", StringComparison.Ordinal));
                if (hasConsole && hasException) break;
                await Task.Delay(100, cancellationToken);
            }
            Assert.Contains(diagnostics.Entries, entry => entry.Text.Contains("MateMCP diagnostic error", StringComparison.Ordinal));
            Assert.Contains(diagnostics.Entries, entry => entry.Text.Contains("MateMCP page exception", StringComparison.Ordinal));
            _ = await browser.GetDiagnosticsAsync(100, includeInfo: true, clear: true, cancellationToken: cancellationToken);

            Mark("fill");
            var filled = await browser.FillAsync(new BrowserSelector(Role: "textbox", Name: "Name"), "MateMCP", cancellationToken);
            Assert.True(filled.Ok);

            Mark("select");
            var selected = await browser.FillAsync(new BrowserSelector(Role: "combobox", Name: "Country"), "ir", cancellationToken);
            Assert.True(selected.Ok);

            Mark("snapshot after fill/select");
            var afterFill = await browser.SnapshotAsync(cancellationToken: cancellationToken);
            Assert.Contains(afterFill.Elements, element =>
                element.Role == "textbox" && element.Name == "Name" && element.Value == "MateMCP");
            Assert.Contains(afterFill.Elements, element =>
                element.Role == "combobox" && element.Name == "Country" && element.Value == "ir");

            Mark("check");
            var checkedResult = await browser.CheckAsync(new BrowserSelector(Role: "checkbox", Name: "Enabled"), true, cancellationToken);
            Assert.True(checkedResult.Ok);
            Assert.True(checkedResult.Checked);
            var afterCheck = await browser.SnapshotAsync(cancellationToken: cancellationToken);
            Assert.Contains(afterCheck.Elements, element => element.Role == "checkbox" && element.Name == "Enabled" && element.Checked == true);
            var uncheckedResult = await browser.CheckAsync(new BrowserSelector(Role: "checkbox", Name: "Enabled"), false, cancellationToken);
            Assert.False(uncheckedResult.Checked);

            Mark("keyboard shortcut");
            await browser.ClickAsync(new BrowserSelector(Role: "textbox", Name: "Name"), cancellationToken);
            await browser.PressAsync("A", [OperatingSystem.IsMacOS() ? "META" : "CTRL"], cancellationToken);
            await browser.PressAsync("X", cancellationToken: cancellationToken);
            var afterPress = await browser.SnapshotAsync(cancellationToken: cancellationToken);
            var pressedText = afterPress.Elements.FirstOrDefault(element => element.Role == "textbox" && element.Name == "Name")?.Value;
            Console.WriteLine($"[MateMCP browser integration] textbox after shortcut: '{pressedText}'");
            Assert.Contains(afterPress.Elements, element =>
                element.Role == "textbox" && element.Name == "Name" && string.Equals(element.Value, "x", StringComparison.OrdinalIgnoreCase));

            Mark("click");
            var clicked = await browser.ClickAsync(new BrowserSelector(Role: "button", Name: "Increment"), cancellationToken);
            Assert.True(clicked.Ok);

            Mark("snapshot after click");
            var afterClick = await browser.SnapshotAsync(cancellationToken: cancellationToken);
            Assert.Contains(afterClick.Elements, element => element.Role == "heading" && element.Name == "Count 1");

            Mark("viewport");
            var resized = await browser.SetViewportAsync(840, 620, 1, cancellationToken);
            Assert.Equal(840, resized.Viewport?.Width);
            Assert.Equal(620, resized.Viewport?.Height);

            Mark("screenshot");
            var screenshot = await browser.ScreenshotAsync(cancellationToken: cancellationToken);
            Assert.Equal("image/png", screenshot.MimeType);
            Assert.True(screenshot.Bytes.Length > 8);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, screenshot.Bytes[..4]);

            Mark("visual QA before/after");
            var visual = new BrowserVisualQaService(browser);
            var visualBefore = await visual.CaptureAsync(new VisualCaptureOptions(Preset: "mobile", SettleMs: 50), cancellationToken);
            Assert.Equal(390, visualBefore.Metadata.Viewport.Width);
            Assert.Equal(844, visualBefore.Metadata.Viewport.Height);
            Assert.Equal(390, visualBefore.Metadata.ImageWidth);
            Assert.Equal(844, visualBefore.Metadata.ImageHeight);
            var identical = visual.Compare(visualBefore.Metadata.Id, visualBefore.Metadata.Id, tolerance: 0);
            Assert.True(identical.Comparable);
            Assert.Equal(0, identical.ChangedPixels);

            await browser.ClickAsync(new BrowserSelector(Role: "button", Name: "Increment"), cancellationToken);
            var visualAfter = await visual.CaptureAsync(new VisualCaptureOptions(Preset: "mobile", SettleMs: 50), cancellationToken);
            var visualDiff = visual.Compare(visualBefore.Metadata.Id, visualAfter.Metadata.Id, tolerance: 8);
            Assert.True(visualDiff.Comparable);
            Assert.False(visualDiff.SizeMismatch);
            Assert.True(visualDiff.ChangedPixels > 0);
            Assert.NotEmpty(visualDiff.Regions);
            Assert.Contains(visualAfter.Metadata.Snapshot.Elements, element => element.Role == "heading" && element.Name == "Count 2");

            Mark("history navigation");
            var secondUrl = server.Url + "second";
            var second = await browser.OpenAsync(secondUrl, channel, cancellationToken);
            Assert.Equal(secondUrl, second.Url);
            var back = await browser.BackAsync(cancellationToken);
            Assert.Equal(server.Url, back.Url);
            var forward = await browser.ForwardAsync(cancellationToken);
            Assert.Equal(secondUrl, forward.Url);

            Mark("close");
            await browser.CloseAsync(cancellationToken);

            Mark("status after close");
            var closed = await browser.GetStatusAsync(cancellationToken);
            Assert.False(closed.Active);

            var leftoverProfiles = Directory.GetDirectories(profileRoot)
                .Where(path => !profilesBefore.Contains(path))
                .ToArray();
            Assert.Empty(leftoverProfiles);
            Mark("complete");
        }

        void Mark(string step)
        {
            lastStep = step;
            Console.WriteLine($"[MateMCP browser integration] {OperatingSystem.IsMacOS() switch { true => "macOS", false => OperatingSystem.IsWindows() ? "Windows" : "other" }} / {channel}: {step}");
        }
    }

    private sealed class LoopbackPageServer : IAsyncDisposable
    {
        private static readonly byte[] Body = Encoding.UTF8.GetBytes("""
<!doctype html>
<html>
<head><meta charset="utf-8"><title>MateMCP browser integration</title></head>
<body>
  <script>console.error('MateMCP diagnostic error');setTimeout(()=>{throw new Error('MateMCP page exception')},10);</script>
  <label for="name">Name</label>
  <input id="name" type="text">
  <label for="country">Country</label>
  <select id="country">
    <option value="us">United States</option>
    <option value="ir">Iran</option>
  </select>
  <label for="enabled">Enabled</label>
  <input id="enabled" type="checkbox">
  <button aria-label="Increment" onclick="const h=document.getElementById('count');const n=Number(h.dataset.count)+1;h.dataset.count=String(n);h.textContent='Count '+n;">Increment</button>
  <button aria-label="Hang" onclick="while(true){}">Hang</button>
  <h1 id="count" data-count="0">Count 0</h1>
</body>
</html>
""");

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Task _serveTask;

        public LoopbackPageServer()
        {
            _listener.Start();
            var endpoint = (IPEndPoint)_listener.LocalEndpoint;
            Url = $"http://127.0.0.1:{endpoint.Port}/";
            _serveTask = ServeAsync(_shutdown.Token);
        }

        public string Url { get; }

        public async ValueTask DisposeAsync()
        {
            _shutdown.Cancel();
            _listener.Stop();
            try { await _serveTask; }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            _shutdown.Dispose();
        }

        private async Task ServeAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(cancellationToken); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }

                _ = HandleAsync(client, cancellationToken);
            }
        }

        private static async Task HandleAsync(TcpClient client, CancellationToken cancellationToken)
        {
            using (client)
            {
                var stream = client.GetStream();
                var request = new byte[8192];
                _ = await stream.ReadAsync(request, cancellationToken);

                var header = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, cancellationToken);
                await stream.WriteAsync(Body, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
        }
    }
}
