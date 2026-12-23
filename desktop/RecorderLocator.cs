using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigia;

// Intelbras exposes a device-specific login realm before RTSP authentication.
// It is a routing hint, not cryptographic authentication of the recorder.
internal static class RecorderLocator
{
    internal static string? Fingerprint(string headers)
    {
        if (!headers.StartsWith("RTSP/1.0 401 ", StringComparison.Ordinal)) return null;
        var match = Regex.Match(headers, @"(?im)^WWW-Authenticate:[ \t]*Digest[ \t]+[^\r\n]*?\brealm=""Login to ([A-Z0-9]{12,32})""");
        return match.Success ? Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(match.Groups[1].Value))) : null;
    }

    internal static async Task<string?> Identify(string host, int port, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(1800);
        try
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Parse(host), port, timeout.Token);
            using var stream = socket.GetStream();
            var request = $"DESCRIBE rtsp://{host}:{port}/cam/realmonitor?channel=1&subtype=0 RTSP/1.0\r\nCSeq: 1\r\nAccept: application/sdp\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request), timeout.Token);
            var data = new byte[4096];
            int used = 0;
            while (used < data.Length)
            {
                int read = await stream.ReadAsync(data.AsMemory(used), timeout.Token);
                if (read == 0) break;
                used += read;
                var headers = Encoding.ASCII.GetString(data, 0, used);
                int end = headers.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0) return Fingerprint(headers[..end]);
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException) { }
        token.ThrowIfCancellationRequested();
        return null;
    }

    internal static async Task<string?> Nearby(string host, int port, string expected,
        CancellationToken token, Func<string,int,CancellationToken,Task<string?>>? probe = null)
    {
        probe ??= Identify;
        var bytes = IPAddress.Parse(host).GetAddressBytes();
        var prefix = $"{bytes[0]}.{bytes[1]}.{bytes[2]}.";
        // Restrict recovery to nearby leases on the configured private network.
        for (int radius = 1; radius <= 8; radius += 2)
        {
            token.ThrowIfCancellationRequested();
            var candidates = new[] { radius, -radius, radius+1, -radius-1 }
                .Select(delta => bytes[3] + delta).Where(n => n is > 0 and < 255);
            var matches = await Task.WhenAll(candidates.Select(async n =>
                await probe(prefix + n, port, token) == expected ? prefix + n : null));
            if (matches.Any(ip => ip != null))
                return matches.Count(ip => ip != null) == 1 ? matches.First(ip => ip != null) : null;
        }
        return null;
    }
}
