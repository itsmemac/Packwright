using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Packwright.App.Services;
using Packwright.Core.Services;
using Packwright.Core.Tasks;
using Packwright.Infrastructure;

namespace Packwright.SmokeTests;

/// <summary>
/// Install by URL with and without PACKWRIGHT_SERVE_PORT / PACKWRIGHT_SERVE_ADDRESS, against a fake console installer on
/// this PC that downloads the link it is sent (and, for "address:port", plays the forwarded port).
/// Usage: SmokeTests file-sharing &lt;work folder&gt;
/// </summary>
internal static class FileSharingTests
{
    private static int _failures;

    public static async Task<int> Run(string[] args)
    {
        string work = Path.GetFullPath(args[1]);
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        Environment.SetEnvironmentVariable("PACKWRIGHT_DATA", Path.Combine(work, "data"));
        try
        {
            string package = Path.Combine(work, "game.pkg");
            byte[] data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17);
            await File.WriteAllBytesAsync(package, data);

            Console.WriteLine("\n== no variables (desktop)");
            Set(null, null);
            (string? link, byte[]? got, Exception? error) = await InstallAsync(package, forwardTo: null);
            Check("installs", error is null && got.AsSpan().SequenceEqual(data), error);
            Check("the link is the local address", link?.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) == true, link);

            int port = FreePort();
            Console.WriteLine($"\n== fixed port {port}");
            Set(null, port.ToString());
            (link, got, error) = await InstallAsync(package, forwardTo: null);
            Check("installs", error is null && got.AsSpan().SequenceEqual(data), error);
            Check("the link has the fixed port", link?.StartsWith($"http://127.0.0.1:{port}/", StringComparison.Ordinal) == true, link);

            Console.WriteLine("\n== fixed port and address");
            Set("127.0.0.1", port.ToString());
            (link, got, error) = await InstallAsync(package, forwardTo: null);
            Check("installs", error is null && got.AsSpan().SequenceEqual(data), error);
            Check("the link has the address and port", link?.StartsWith($"http://127.0.0.1:{port}/", StringComparison.Ordinal) == true, link);

            Console.WriteLine("\n== address:port (host port forwarded to a different container port)");
            Set("127.0.0.1:41999", port.ToString());
            (link, got, error) = await InstallAsync(package, forwardTo: port);
            Check("installs", error is null && got.AsSpan().SequenceEqual(data), error);
            Check("the link has the host port", link?.StartsWith("http://127.0.0.1:41999/", StringComparison.Ordinal) == true, link);

            Console.WriteLine("\n== two installs at once on the fixed port");
            Set("127.0.0.1", port.ToString());
            var first = InstallAsync(package, forwardTo: null);
            var second = InstallAsync(package, forwardTo: null);
            var both = await Task.WhenAll(first, second);
            Check("both install", both.All(result => result.Error is null && result.Got.AsSpan().SequenceEqual(data)),
                both.Select(result => result.Error).FirstOrDefault(e => e is not null));

            Console.WriteLine("\n== port already in use");
            using (var blocker = new TcpListener(IPAddress.Any, 0))
            {
                blocker.Start();
                int taken = ((IPEndPoint)blocker.LocalEndpoint).Port;
                Set("127.0.0.1", taken.ToString());
                (_, _, error) = await InstallAsync(package, forwardTo: null, expectRequest: false);
                Check("says the port is in use and names the variable",
                    error is UserMessageException && error.Message.Contains(FileSharing.PortVariable, StringComparison.Ordinal), error);
            }

            Console.WriteLine("\n== bad values");
            Set(null, "99999");
            (_, _, error) = await InstallAsync(package, forwardTo: null, expectRequest: false);
            Check("a port out of range is refused", error is UserMessageException && error.Message.Contains(FileSharing.PortVariable), error);
            Set("8.8.8.8", null);
            (_, _, error) = await InstallAsync(package, forwardTo: null, expectRequest: false);
            Check("an internet address is refused", error is UserMessageException && error.Message.Contains(FileSharing.AddressVariable), error);
            Set("127.0.0.1:abc", null);
            (_, _, error) = await InstallAsync(package, forwardTo: null, expectRequest: false);
            Check("a bad port after the address is refused", error is UserMessageException && error.Message.Contains(FileSharing.AddressVariable), error);
        }
        finally
        {
            Set(null, null);
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
        Console.WriteLine(_failures == 0 ? "\nALL PASSED" : $"\n{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Set(string? address, string? port)
    {
        Environment.SetEnvironmentVariable(FileSharing.AddressVariable, address);
        Environment.SetEnvironmentVariable(FileSharing.PortVariable, port);
    }

    /// <summary>Runs one install against a fake installer. forwardTo: the port the link's port is forwarded to.</summary>
    private static async Task<(string? Link, byte[]? Got, Exception? Error)> InstallAsync(string package, int? forwardTo, bool expectRequest = true)
    {
        using var installer = new TcpListener(IPAddress.Loopback, 0);
        installer.Start();
        int installerPort = ((IPEndPoint)installer.LocalEndpoint).Port;
        var profile = new ConsoleProfile
        {
            Name = "test console", Host = "127.0.0.1", InstallUrl = $"http://{{host}}:{installerPort}/api/install",
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        Task<(string? Link, byte[]? Got)> fake = FakeInstallerAsync(installer, forwardTo, stop.Token);
        Exception? error = null;
        try { await ConsoleSender.InstallByUrlAsync(profile, package, new Progress<PackageTaskProgress>(), stop.Token); }
        catch (Exception ex) { error = ex; }
        if (!expectRequest) return (null, null, error);
        (string? link, byte[]? got) = await fake;
        return (link, got, error);
    }

    private static async Task<(string? Link, byte[]? Got)> FakeInstallerAsync(TcpListener listener, int? forwardTo, CancellationToken token)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(token);
        NetworkStream stream = client.GetStream();
        var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
        int length = 0;
        string? line;
        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(token)))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line[15..].Trim());
        char[] body = new char[length];
        for (int read = 0; read < length;) read += await reader.ReadAsync(body.AsMemory(read), token);
        string link = JsonDocument.Parse(new string(body)).RootElement.GetProperty("packages")[0].GetString()!;
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), token);
        await stream.FlushAsync(token);

        var uri = new Uri(link);
        if (forwardTo is { } port) uri = new UriBuilder(uri) { Port = port }.Uri;
        using var http = new HttpClient();
        byte[] got = await http.GetByteArrayAsync(uri, token);
        return (link, got);
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Any, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static void Check(string what, bool ok, object? detail = null)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}{(ok || detail is null ? "" : ": " + detail)}");
        if (!ok) _failures++;
    }
}
