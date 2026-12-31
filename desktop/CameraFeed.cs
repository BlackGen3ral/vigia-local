using System.Diagnostics;
using System.Net;
using OpenCvSharp;

namespace Vigia;

internal sealed record DoorZone(double Left, double Top, double Right, double Bottom)
{
    public bool Contains(double x, double y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
}

internal sealed record CameraFrame(byte[] Jpeg, int People, bool InDoor, bool Calibrating);
// Announced immediately, then once more as Final when the group has finished entering.
internal sealed record CameraArrival(string Id, DateTimeOffset Time, byte[]? Photo, byte[]? Thumbnail, int People, bool Final = false);

internal static class CameraFeed
{
    // OpenCV CAP_PROP_* IDs. The managed enum does not expose these two options.
    private const int OpenTimeout = 53;
    private const int ReadTimeout = 54;

    // Set only by the screen tests, which play a recording at its normal pace instead of opening the recorder.
    internal static string? Recording;

    public static string? LocalEndpoint(string host, string port, string channel, string login, string password) =>
        BuildEndpoint(host, port, channel, login, password, subtype: 0);

    public static string? PreviewEndpoint(string host, string port, string channel, string login, string password) =>
        BuildEndpoint(host, port, channel, login, password, subtype: 1);

    private static string? BuildEndpoint(string host, string port, string channel, string login, string password, int subtype)
    {
        if (!IPAddress.TryParse(host.Trim(), out var address) ||
            !IsPrivateIpv4(address.GetAddressBytes()) ||
            !int.TryParse(port, out int portNumber) || portNumber is < 1 or > 65535 ||
            !int.TryParse(channel, out int channelNumber) || channelNumber is < 1 or > 64 ||
            string.IsNullOrWhiteSpace(login) || password.Length == 0)
            return null;

        return $"rtsp://{Uri.EscapeDataString(login.Trim())}:{Uri.EscapeDataString(password)}@{address}:{portNumber}/cam/realmonitor?channel={channelNumber}&subtype={subtype}";
    }

    private static bool IsPrivateIpv4(byte[] ip) => ip.Length == 4 &&
        (ip[0] == 10 || ip[0] == 172 && ip[1] is >= 16 and <= 31 || ip[0] == 192 && ip[1] == 168);

    public static bool RunPreview(string endpoint, bool quickStart, Func<bool> visible,
        Action<byte[]> publish, CancellationToken token)
    {
        if (token.IsCancellationRequested) return false;
        // Limit the shared FFmpeg opening phase for previews, then allow time for the next keyframe.
        using var capture = new VideoCapture(endpoint, VideoCaptureAPIs.FFMPEG,
            [OpenTimeout, quickStart ? 1300 : 5000, ReadTimeout, 7000]);
        if (!capture.IsOpened()) return false;
        using var frame = new Mat();
        var clock = Stopwatch.StartNew();
        long nextFrame = 0;
        bool received = false;
        while (!token.IsCancellationRequested && capture.Read(frame) && !frame.Empty())
        {
            long now = clock.ElapsedMilliseconds;
            if (now < nextFrame) continue;
            nextFrame = now + (visible() ? 125 : 500);
            if (Cv2.ImEncode(".jpg", frame, out byte[] jpeg))
            {
                received = true;
                publish(jpeg);
            }
        }
        return received;
    }

    public static void Run(string endpoint, Func<EntryLine?> readLine, Func<bool> includeThumbnail,
        Action<CameraFrame> publish, Action<CameraArrival> arrival, CancellationToken token)
    {
        using var capture = new VideoCapture(Recording ?? endpoint, VideoCaptureAPIs.FFMPEG, [OpenTimeout, 5000, ReadTimeout, 4000]);
        if (!capture.IsOpened()) return;
        using var pipeline = new ArrivalPipeline();
        using var latest = new LatestFrame(capture, token);
        Mat raw = new();
        var clock = Stopwatch.StartNew();
        double nextPreview = 0, groupDeadline = 0;
        CameraArrival? group = null;
        void FinishGroup()
        {
            if (group is not { } complete) return;
            group = null;
            arrival(complete with { Final = true });
        }
        try
        {
            while (latest.Take(ref raw))
            {
                double now = clock.Elapsed.TotalSeconds;
                if (now >= groupDeadline) FinishGroup();
                pipeline.Resize(raw);
                int entries = pipeline.Analyze(raw, readLine(), now);
                if (entries > 0)
                {
                    groupDeadline = now + 1.5;
                    if (group is null)
                    {
                        using var closeUp = CloseUp(raw, pipeline.LastEntrant);
                        group = new CameraArrival(Guid.NewGuid().ToString(), DateTimeOffset.Now, EncodeWithin(closeUp, 720, 400),
                            includeThumbnail() ? EncodeWithin(closeUp, 320, 24) : null, entries);
                        arrival(group);
                    }
                    else group = group with { People = group.People + entries };
                }
                if (now < nextPreview) continue;
                nextPreview = now + .11;
                var preview = pipeline.Preview;
                foreach (var (_, box) in pipeline.Visible) DrawPerson(preview, box);
                if (Cv2.ImEncode(".jpg", preview, out byte[] jpeg))
                    publish(new CameraFrame(jpeg, pipeline.Visible.Count, false, pipeline.Calibrating));
            }
        }
        finally
        {
            raw.Dispose();
            FinishGroup();
        }
    }

    // Reads the camera on its own thread so a slow analysis never leaves the picture running late.
    private sealed class LatestFrame : IDisposable
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource stop;
        private readonly Thread reader;
        private Mat waiting = new();
        private bool fresh, ended;

        public LatestFrame(VideoCapture capture, CancellationToken token)
        {
            stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            reader = new Thread(() => Read(capture)) { IsBackground = true, Name = "Leitura da câmera" };
            reader.Start();
        }

        private void Read(VideoCapture capture)
        {
            var next = new Mat();
            try
            {
                while (!stop.IsCancellationRequested && capture.Read(next) && !next.Empty())
                {
                    lock (gate)
                    {
                        (waiting, next) = (next, waiting);
                        fresh = true;
                        Monitor.Pulse(gate);
                    }
                    if (Recording is not null) Thread.Sleep(31);
                }
            }
            catch (OpenCVException ex) { Debug.WriteLine($"Leitura interrompida: {ex.GetType().Name}"); }
            finally
            {
                next.Dispose();
                lock (gate) { ended = true; Monitor.Pulse(gate); }
            }
        }

        public bool Take(ref Mat target)
        {
            lock (gate)
            {
                while (!fresh && !ended) Monitor.Wait(gate);
                if (!fresh || stop.IsCancellationRequested) return false;
                fresh = false;
                (waiting, target) = (target, waiting);
                return true;
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            reader.Join();
            waiting.Dispose();
            stop.Dispose();
        }
    }

    // Corner marks leave the person visible inside the frame.
    private static void DrawPerson(Mat preview, PersonBox box)
    {
        var color = new Scalar(255, 149, 91);
        int left = (int)(box.X * preview.Width), top = (int)(box.Y * preview.Height);
        int right = left + Math.Max(1, (int)(box.Width * preview.Width)), bottom = top + Math.Max(1, (int)(box.Height * preview.Height));
        int arm = Math.Clamp((right - left) / 3, 5, 18);
        foreach (var (x, y, dx, dy) in new[] { (left, top, 1, 1), (right, top, -1, 1), (left, bottom, 1, -1), (right, bottom, -1, -1) })
        {
            Cv2.Line(preview, new Point(x, y), new Point(x + dx * arm, y), color, 2, LineTypes.AntiAlias);
            Cv2.Line(preview, new Point(x, y), new Point(x, y + dy * arm), color, 2, LineTypes.AntiAlias);
        }
    }

    // A 16:9 crop around the person who entered, with enough of the shop to recognize the scene.
    private static Mat CloseUp(Mat raw, PersonBox? person)
    {
        if (person is not { } box) return raw.Clone();
        double height = Math.Clamp(box.Height * raw.Height * 1.5, raw.Height * .45, raw.Height);
        double width = Math.Min(raw.Width, height * 16 / 9);
        double x = Math.Clamp((box.X + box.Width / 2) * raw.Width - width / 2, 0, raw.Width - width);
        double y = Math.Clamp((box.Y + box.Height / 2) * raw.Height - height / 2, 0, raw.Height - height);
        using var area = new Mat(raw, new Rect((int)x, (int)y, (int)width, (int)height));
        return area.Clone();
    }

    internal static byte[]? EncodeWithin(Mat image, int longSide, int kilobytes)
    {
        double scale = Math.Min(1, longSide / (double)Math.Max(image.Width, image.Height));
        using var small = new Mat();
        Cv2.Resize(image, small, new Size(Math.Max(1, (int)(image.Width * scale)),
            Math.Max(1, (int)(image.Height * scale))), interpolation: InterpolationFlags.Area);
        foreach (int quality in new[] { 85, 65, 45, 25 })
            if (Cv2.ImEncode(".jpg", small, out byte[] bytes, [(int)ImwriteFlags.JpegQuality, quality]) && bytes.Length <= kilobytes * 1024)
                return bytes;
        return null;
    }
}
