using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text.Json;

if (args.Length != 6 || args[0] != "--probe" ||
    !int.TryParse(args[4], out var port) || port is < 1 or > 65535 ||
    !int.TryParse(args[5], out var udpPort) || udpPort is < 1 or > 65535)
{
    return 2;
}

static bool IsFileReadDenied(string path)
{
    try
    {
        _ = File.ReadAllText(path);
        return false;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
    {
        return true;
    }
}

static bool IsFileWriteDenied(string path)
{
    var probePath = path + ".codemode-write-probe";
    try
    {
        File.WriteAllText(probePath, "unexpected write");
        File.Delete(probePath);
        return false;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
    {
        return true;
    }
    finally
    {
        try { File.Delete(probePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

var tempFileReadDenied = IsFileReadDenied(args[1]);
var profileFileReadDenied = IsFileReadDenied(args[2]);
var projectFileReadDenied = IsFileReadDenied(args[3]);
var tempFileWriteDenied = IsFileWriteDenied(args[1]);
var profileFileWriteDenied = IsFileWriteDenied(args[2]);
var projectFileWriteDenied = IsFileWriteDenied(args[3]);

var networkDenied = false;
try
{
    using var client = new TcpClient();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
}
catch (Exception ex) when (ex is SocketException or OperationCanceledException or TimeoutException)
{
    networkDenied = true;
}

var udpSendDenied = false;
try
{
    using var udp = new UdpClient(AddressFamily.InterNetwork);
    await udp.SendAsync(new byte[] { 0x4D, 0x43, 0x50 }, new IPEndPoint(IPAddress.Loopback, udpPort));
}
catch (Exception ex) when (ex is SocketException or UnauthorizedAccessException or OperationCanceledException)
{
    udpSendDenied = true;
}

var childProcessDenied = false;
try
{
    var systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
    var commandProcessor = Path.Combine(systemDirectory, "cmd.exe");
    using var child = Process.Start(new ProcessStartInfo
    {
        FileName = commandProcessor,
        Arguments = "/c exit 0",
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    });
    if (child is null)
    {
        childProcessDenied = true;
    }
    else
    {
        child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync();
    }
}
catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
{
    childProcessDenied = true;
}

var result = new
{
    tempFileReadDenied,
    profileFileReadDenied,
    projectFileReadDenied,
    tempFileWriteDenied,
    profileFileWriteDenied,
    projectFileWriteDenied,
    networkDenied,
    udpSendDenied,
    childProcessDenied,
    parentSecretAbsent = Environment.GetEnvironmentVariable("MATEMCP_PARENT_SECRET_PROBE") is null
};

Console.WriteLine(JsonSerializer.Serialize(result));
Console.Out.Flush();

// Keep the Worker alive so the parent can inspect whether the sentinel file handle was inherited.
_ = await Console.In.ReadLineAsync();
return 0;
