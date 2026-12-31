using OpenCvSharp;

namespace Vigia;

// Turns camera frames into counted entries. Used by the live camera and by the recorded replay.
internal sealed class ArrivalPipeline : IDisposable
{
    private const int PreviewWidth = 640;
    private readonly PersonDetector detector;
    private readonly CameraMotion motion = new();
    private readonly EntryTracker tracker = new();
    private double nextAnalysis = double.NegativeInfinity, nextIdleLook = double.NegativeInfinity, lastPerson = double.NegativeInfinity;

    public ArrivalPipeline(PersonDetector? detector = null) => this.detector = detector ?? new PersonDetector();

    public Mat Preview { get; } = new();
    public bool Calibrating => motion.Calibrating;
    public bool Accelerated => detector.Accelerated;
    public int Inferences { get; private set; }
    public IReadOnlyList<(int Id, PersonBox Box)> Visible => tracker.Visible;
    public PersonBox? LastEntrant => tracker.LastEntrant;

    public void Resize(Mat raw)
    {
        int width = Math.Min(PreviewWidth, raw.Width);
        int height = Math.Max(1, (int)Math.Round(raw.Height * (double)width / raw.Width));
        Cv2.Resize(raw, Preview, new Size(width, height), interpolation: InterpolationFlags.Area);
    }

    // Returns how many people entered in this frame. Call Resize first.
    public int Analyze(Mat raw, EntryLine? line, double now)
    {
        if (now < nextAnalysis) return 0;
        nextAnalysis = now + (Accelerated ? .10 : .20);
        motion.Update(Preview, now);
        if (motion.Calibrating) return 0;

        var door = DoorRegion(line);
        // An empty, still doorway needs only an occasional look.
        bool active = now - lastPerson < 2 || motion.ActiveIn(Scale(door, Preview));
        if (!active && now < nextIdleLook) return tracker.Update([], line, now);
        nextIdleLook = now + 1;

        Inferences++;
        var boxes = new List<PersonBox>();
        foreach (var person in detector.Find(raw, Scale(door, raw)))
        {
            var box = new PersonBox(person.Box.X / (double)raw.Width, person.Box.Y / (double)raw.Height,
                person.Box.Width / (double)raw.Width, person.Box.Height / (double)raw.Height, Weak: person.Score < PersonDetector.StrongScore);
            boxes.Add(box with { HasMotion = motion.Overlaps(Scale((box.X, box.Y, box.X + box.Width, box.Y + box.Height), Preview)) });
        }
        int entries = tracker.Update(boxes, line, now);
        if (tracker.Visible.Count > 0) lastPerson = now;
        return entries;
    }

    // Zooms into the doorway using the camera's full resolution, leaving room for a whole body above the feet.
    internal static (double Left, double Top, double Right, double Bottom) DoorRegion(EntryLine? line)
    {
        if (line?.Valid != true) return (0, 0, 1, 1);
        const double side = .14, above = .46, below = .16;
        return (Math.Max(0, Math.Min(line.X1, line.X2) - side), Math.Max(0, Math.Min(line.Y1, line.Y2) - above),
            Math.Min(1, Math.Max(line.X1, line.X2) + side), Math.Min(1, Math.Max(line.Y1, line.Y2) + below));
    }

    private static Rect Scale((double Left, double Top, double Right, double Bottom) area, Mat image)
    {
        int left = Math.Clamp((int)(area.Left * image.Width), 0, image.Width - 1);
        int top = Math.Clamp((int)(area.Top * image.Height), 0, image.Height - 1);
        int right = Math.Clamp((int)Math.Ceiling(area.Right * image.Width), left + 1, image.Width);
        int bottom = Math.Clamp((int)Math.Ceiling(area.Bottom * image.Height), top + 1, image.Height);
        return new Rect(left, top, right - left, bottom - top);
    }

    public void Dispose()
    {
        detector.Dispose();
        motion.Dispose();
        Preview.Dispose();
    }
}
