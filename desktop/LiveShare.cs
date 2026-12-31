using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OpenCvSharp;

namespace Vigia;

internal sealed record LiveCamera(int Id, string Name);

// Sends the shared cameras to linked phones. The connection only goes out from this computer, the
// recorder's password never leaves it, and pictures are sent only while a phone is watching.
internal sealed class LiveShare : IDisposable
{
    private const int Window = 3;   // pictures travelling before new ones are skipped
    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(110);
    // The service itself, without the site in between. Changed only by tests, which use a local service.
    internal static string Origin = "wss://vigia-local.arthurgabrielfera.workers.dev";

    private readonly CancellationTokenSource stop = new();
    private readonly string writer;
    private readonly LiveCamera[] cameras;
    private readonly Func<int, string?> endpoint;
    private readonly int entrance;
    private readonly ConcurrentDictionary<int, byte[]> pictures = new();
    private readonly SemaphoreSlim fresh = new(0, 1);
    private readonly Dictionary<int, CancellationTokenSource> feeds = [];
    private volatile int[] watched = [];

    private sealed class Flow { public int Pending; }

    public int Viewers { get; private set; }
    public bool Online { get; private set; }
    public event Action? Changed;

    public LiveShare(string writer, LiveCamera[] cameras, int entrance, Func<int, string?> endpoint)
    {
        (this.writer, this.cameras, this.entrance, this.endpoint) = (writer, cameras, entrance, endpoint);
        _ = Task.Run(Run);
    }

    // Called from the camera threads. Keeps only the newest picture of each watched camera.
    public void Offer(int camera, byte[] jpeg)
    {
        if (Array.IndexOf(watched, camera) < 0) return;
        pictures[camera] = jpeg;
        Signal();
    }

    private void Signal()
    {
        try { if (fresh.CurrentCount == 0) fresh.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task Run()
    {
        int failures = 0;
        while (!stop.IsCancellationRequested)
        {
            var clock = Stopwatch.StartNew();
            bool replaced = false;
            try
            {
                using var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("Authorization", "Bearer " + writer);
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                opening.CancelAfter(TimeSpan.FromSeconds(15));
                await socket.ConnectAsync(new Uri(Origin + "/api/live/host"), opening.Token);
                await Talk(socket);
                replaced = (int?)socket.CloseStatus == 4000;
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException or InvalidOperationException or System.IO.IOException)
            {
                Debug.WriteLine($"Transmissão interrompida: {ex.GetType().Name}");
            }
            Update([], 0, online: false);
            failures = clock.Elapsed > TimeSpan.FromMinutes(1) ? 0 : failures + 1;
            // Another computer using the same link took over; do not fight for it.
            int seconds = replaced ? 60 : Math.Min(60, 2 << Math.Min(failures, 5));
            try { await Task.Delay(TimeSpan.FromSeconds(seconds), stop.Token); }
            catch (OperationCanceledException) { }
        }
    }

    private async Task Talk(ClientWebSocket socket)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var travelling = new Flow();
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { cameras = cameras.Select(item => new { id = item.Id, name = item.Name }) }),
            WebSocketMessageType.Text, true, session.Token);
        Online = true;
        Changed?.Invoke();
        var sender = Send(socket, travelling, session.Token);
        try
        {
            var buffer = new byte[8192];
            while (true)
            {
                int length = 0;
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), session.Token);
                    length += part.Count;
                    if (part.MessageType == WebSocketMessageType.Close) return;
                    if (length == buffer.Length) throw new InvalidOperationException("Mensagem inesperada.");
                } while (!part.EndOfMessage);
                string text = Encoding.UTF8.GetString(buffer, 0, length);
                if (text == "ok")
                {
                    if (Interlocked.Decrement(ref travelling.Pending) < 0) Interlocked.Exchange(ref travelling.Pending, 0);
                    Signal();
                    continue;
                }
                using var message = JsonDocument.Parse(text);
                Update(message.RootElement.GetProperty("watch").EnumerateArray().Select(item => item.GetInt32())
                    .Where(id => cameras.Any(item => item.Id == id)).ToArray(), message.RootElement.GetProperty("viewers").GetInt32(), online: true);
            }
        }
        finally
        {
            session.Cancel();
            try { await sender; } catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        }
    }

    private async Task Send(ClientWebSocket socket, Flow travelling, CancellationToken token)
    {
        var sent = new Dictionary<int, long>();
        while (true)
        {
            await fresh.WaitAsync(token);
            foreach (int camera in watched)
            {
                if (Volatile.Read(ref travelling.Pending) >= Window) break;
                if (sent.TryGetValue(camera, out long last) && Stopwatch.GetElapsedTime(last) < Pace) continue;
                if (!pictures.TryRemove(camera, out var jpeg) || Shrink(camera, jpeg) is not { } message) continue;
                sent[camera] = Stopwatch.GetTimestamp();
                Interlocked.Increment(ref travelling.Pending);
                await socket.SendAsync(message, WebSocketMessageType.Binary, true, token);
            }
        }
    }

    // First byte: camera. The rest: a JPEG light enough for a mobile connection.
    internal static byte[]? Shrink(int camera, byte[] jpeg)
    {
        using var image = Cv2.ImDecode(jpeg, ImreadModes.Color);
        if (image.Empty()) return null;
        double scale = Math.Min(1, 640d / image.Width);
        using var small = new Mat();
        Cv2.Resize(image, small, new Size((int)(image.Width * scale), (int)(image.Height * scale)), interpolation: InterpolationFlags.Area);
        if (!Cv2.ImEncode(".jpg", small, out byte[] bytes, [(int)ImwriteFlags.JpegQuality, 58])) return null;
        var message = new byte[bytes.Length + 1];
        message[0] = (byte)camera;
        bytes.CopyTo(message, 1);
        return message;
    }

    private void Update(int[] watch, int viewers, bool online)
    {
        watched = watch;
        foreach (int camera in pictures.Keys) if (Array.IndexOf(watch, camera) < 0) pictures.TryRemove(camera, out _);
        lock (feeds)
        {
            foreach (int camera in feeds.Keys.Where(id => Array.IndexOf(watch, id) < 0).ToArray())
            {
                feeds[camera].Cancel();
                feeds.Remove(camera);
            }
            // The entrance is already open for the arrival notices; the others open while watched.
            foreach (int camera in watch.Where(id => id != entrance && !feeds.ContainsKey(id)))
            {
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                feeds[camera] = cancellation;
                _ = Task.Run(() => Feed(camera, cancellation));
            }
        }
        (Viewers, Online) = (viewers, online);
        Changed?.Invoke();
    }

    private async Task Feed(int camera, CancellationTokenSource cancellation)
    {
        using (cancellation)
        {
            var token = cancellation.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (endpoint(camera) is { } address)
                            CameraFeed.RunPreview(address, false, () => true, jpeg => Offer(camera, jpeg), token);
                    }
                    catch (Exception ex) when (ex is OpenCVException or InvalidOperationException)
                    {
                        Debug.WriteLine($"Câmera {camera} no celular: {ex.GetType().Name}");
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                }
            }
            catch (OperationCanceledException) { }
        }
    }

    public void Dispose()
    {
        Changed = null;
        stop.Cancel();
    }
}
