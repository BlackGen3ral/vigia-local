using System.Diagnostics;
using OpenCvSharp;

namespace Vigia;

// From == To means the whole day. GateDay and GateNight are how the gate looks when closed.
internal sealed record SafetySettings(bool Gate = false, WatchArea? GateArea = null, byte[]? GateDay = null, byte[]? GateNight = null,
    int GateMinutes = 2, bool Outside = false, int[]? OutsideCameras = null, int From = 0, int To = 0)
{
    public static readonly WatchArea UsualGate = new(.165, .02, .255, .30);
    public bool GateReady => GateArea is { Valid: true } && (GateDay ?? GateNight) is not null;
    // The pool is watched only by whoever ticks it.
    public int[] Watched => OutsideCameras ?? [4];
    public bool Active(int hour) => From == To || (From < To ? hour >= From && hour < To : hour >= From || hour < To);
}

internal sealed record SafetyNotice(string Id, string Kind, string Title, string Spoken, DateTimeOffset Time, byte[]? Photo, byte[]? Thumbnail)
{
    public bool Danger => Kind is "gate" or "pool" or "outside";
}

// Follows the garage gate (light stream) and the outdoor cameras (full stream). Nothing is recorded.
internal sealed class SafetyWatch : IDisposable
{
    internal const int GarageCamera = 2;
    internal static double LostSeconds = 180;
    internal static readonly (int Camera, string Name, string Kind, string Title)[] Outdoor =
        [(3, "Piscina", "pool", "Pessoa na piscina"), (4, "Área externa", "outside", "Pessoa na área externa")];

    private sealed class Feed
    {
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public double LastFrame;
        public bool Told;
    }

    private readonly CancellationTokenSource stop = new();
    private readonly SafetySettings settings;
    private readonly Func<int, string?> endpoint;
    private readonly Lazy<PersonDetector> detector = new(() => new PersonDetector());
    private readonly List<Thread> threads = [];

    public GateState Gate { get; private set; }
    public event Action<SafetyNotice>? Notice;
    public event Action<GateState>? GateChanged;
    public event Action<byte[]?, byte[]?>? GateLearned;

    public SafetyWatch(SafetySettings settings, Func<int, string?> endpoint)
    {
        (this.settings, this.endpoint) = (settings, endpoint);
        if (settings.Gate && settings.GateReady) Start(GarageCamera, FollowGate);
        if (settings.Outside)
            foreach (var place in Outdoor.Where(item => settings.Watched.Contains(item.Camera)))
                Start(place.Camera, (address, feed, token) => FollowOutside(place, address, feed, token));
    }

    private void Start(int camera, Action<string, Feed, CancellationToken> follow)
    {
        var token = stop.Token;
        var thread = new Thread(() =>
        {
            var feed = new Feed();
            while (!token.IsCancellationRequested)
            {
                string? address = endpoint(camera);
                // Without the entrance there is no recorder, and that has its own notice.
                if (address is null) feed.LastFrame = feed.Clock.Elapsed.TotalSeconds;
                try { if (address is not null) follow(address, feed, token); }
                catch (Exception ex) when (ex is OpenCVException or InvalidOperationException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
                {
                    Debug.WriteLine($"Câmera {camera}: {ex.GetType().Name}");
                }
                if (!token.IsCancellationRequested && !feed.Told && feed.Clock.Elapsed.TotalSeconds - feed.LastFrame > LostSeconds)
                {
                    feed.Told = true;
                    string name = camera == GarageCamera ? "garagem" : Outdoor.First(item => item.Camera == camera).Name.ToLowerInvariant();
                    Notice?.Invoke(new SafetyNotice(Guid.NewGuid().ToString(), $"camera{camera}", $"Câmera da {name} parou",
                        $"A câmera da {name} parou de enviar imagem.", DateTimeOffset.Now, null, null));
                }
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            }
        }) { IsBackground = true, Name = $"Vigia da câmera {camera}" };
        threads.Add(thread);
        thread.Start();
    }

    private GateWatch? gate;
    private GateAlarm? alarm;

    private void FollowGate(string address, Feed feed, CancellationToken token)
    {
        // Kept across reconnections, so a short network failure does not restart the count.
        gate ??= new GateWatch(settings.GateArea!, settings.GateDay, settings.GateNight);
        alarm ??= new GateAlarm(settings.GateMinutes * 60);
        try
        {
            Read(address, feed, 2, token, (frame, now) =>
            {
                if (gate.Update(frame, now)) { var (day, night) = gate.References; GateLearned?.Invoke(day, night); }
                Report(gate.State);
                if (!alarm.Update(gate.State, now)) return;
                int minutes = Math.Max(1, (int)Math.Round((now - alarm.OpenSince) / 60));
                Announce("gate", "Portão da garagem aberto", $"O portão da garagem está aberto há {(minutes == 1 ? "1 minuto" : $"{minutes} minutos")}.", frame);
            });
        }
        finally { if (!token.IsCancellationRequested) Report(GateState.Unknown); }
    }

    private void Report(GateState state)
    {
        if (Gate == state) return;
        Gate = state;
        GateChanged?.Invoke(state);
    }

    private void FollowOutside((int Camera, string Name, string Kind, string Title) place, string address, Feed feed, CancellationToken token)
    {
        using var watch = new OutsideWatch(detector.Value);
        Read(address, feed, .4, token, (frame, now) =>
        {
            if (!settings.Active(DateTime.Now.Hour)) { watch.Forget(); return; }
            if (watch.Update(frame, now)) Announce(place.Kind, place.Title, $"Tem uma pessoa na {place.Name.ToLowerInvariant()}.", frame);
        });
    }

    private static void Read(string address, Feed feed, double pace, CancellationToken token, Action<Mat, double> look)
    {
        // 53 and 54 are the FFmpeg opening and reading time limits.
        using var capture = new VideoCapture(address, VideoCaptureAPIs.FFMPEG, [53, 5000, 54, 7000]);
        using var frame = new Mat();
        double next = 0;
        while (!token.IsCancellationRequested && capture.Grab())
        {
            double now = feed.Clock.Elapsed.TotalSeconds;
            if (now < next) continue;
            next = now + pace;
            if (!capture.Retrieve(frame) || frame.Empty()) return;
            (feed.LastFrame, feed.Told) = (now, false);
            look(frame, now);
        }
    }

    private void Announce(string kind, string title, string spoken, Mat frame) => Notice?.Invoke(new SafetyNotice(
        Guid.NewGuid().ToString(), kind, title, spoken, DateTimeOffset.Now, CameraFeed.EncodeWithin(frame, 720, 400), CameraFeed.EncodeWithin(frame, 320, 24)));

    // One picture for the setup screen.
    public static byte[]? Picture(string address)
    {
        using var capture = new VideoCapture(address, VideoCaptureAPIs.FFMPEG, [53, 5000, 54, 7000]);
        using var frame = new Mat();
        return capture.Read(frame) && !frame.Empty() && Cv2.ImEncode(".png", frame, out byte[] png) ? png : null;
    }

    public void Dispose()
    {
        Notice = null; GateChanged = null; GateLearned = null;
        stop.Cancel();
        // The threads finish on their own; closing a camera can take seconds and must not hold the window.
        _ = Task.Run(() =>
        {
            foreach (var thread in threads) thread.Join();
            gate?.Dispose();
            if (detector.IsValueCreated) detector.Value.Dispose();
        });
    }
}
