using OpenCvSharp;

namespace Vigia;

internal enum GateState { Unknown, Closed, Open }

// Part of the picture, normalized to its size.
internal sealed record WatchArea(double X, double Y, double Width, double Height)
{
    public bool Valid => new[] { X, Y, Width, Height }.All(double.IsFinite) && X >= 0 && Y >= 0
        && Width >= .04 && Height >= .04 && X + Width <= 1.0001 && Y + Height <= 1.0001;
}

// Knows how the gate looks when closed and notices when it stops looking like that. Nobody has to open
// the gate to teach it. Compares local texture, so slow changes of light do not matter.
internal sealed class GateWatch : IDisposable
{
    private const int Side = 160, Cells = 4, Cell = Side / Cells, Slack = 4;
    // A dim part this flat is just darkness: it says nothing about the gate.
    private const double Dim = 50, Flat = 6;
    private const double OpenShare = .35, ClosedShare = .20, SameTexture = .45;
    private readonly WatchArea area;
    private Mat? day, night;
    private bool? nightMode;
    private double modeSince, lastClosed = double.NegativeInfinity, lastLearned = double.NegativeInfinity;

    public GateState State { get; private set; }
    public double Changed { get; private set; }

    // References are PNG files made by Learn; either may be missing.
    public GateWatch(WatchArea area, byte[]? day, byte[]? night)
    {
        this.area = area;
        this.day = Decode(day);
        this.night = Decode(night);
    }

    public (byte[]? Day, byte[]? Night) References => (Encode(day), Encode(night));

    // The caller vouches that the gate is closed in this picture.
    public bool Learn(Mat frame, double now)
    {
        using var view = View(frame);
        if (Texture(view) < 2 || !Visible(view)) return false;
        bool dark = IsNight(frame);
        Keep(view, dark);
        (nightMode, modeSince, lastClosed, lastLearned) = (dark, now, now, now);
        (State, Changed) = (GateState.Closed, 0);
        return true;
    }

    // Returns true when a reference changed and is worth saving.
    public bool Update(Mat frame, double now)
    {
        bool dark = IsNight(frame);
        if (nightMode != dark) (nightMode, modeSince) = (dark, now);
        using var view = View(frame);
        if ((dark ? night : day) is not { } reference)
        {
            // Night vision turned on or off for the first time. The gate was closed moments ago, so this
            // is how it looks closed in the new light.
            if (State == GateState.Closed && now - lastClosed < 120)
            {
                if (now - modeSince < 20 || Texture(view) < 2 || !Visible(view)) return false;
                Keep(view, dark);
                lastClosed = lastLearned = now;
                return true;
            }
            State = GateState.Unknown;
            return false;
        }
        if (Compare(reference, view) is not { } changed) { State = GateState.Unknown; return false; }
        Changed = changed;
        if (changed >= OpenShare) State = GateState.Open;
        else if (changed <= ClosedShare) State = GateState.Closed;
        else if (State == GateState.Unknown) return false;
        if (State != GateState.Closed || changed > ClosedShare) return false;
        lastClosed = now;
        // Follow the sun across the day, only from pictures that are clearly the closed gate.
        if (changed > .07 || now - lastLearned < 600) return false;
        lastLearned = now;
        Keep(view, dark);
        return true;
    }

    private void Keep(Mat view, bool dark)
    {
        if (dark) { night?.Dispose(); night = view.Clone(); }
        else { day?.Dispose(); day = view.Clone(); }
    }

    private Mat View(Mat frame)
    {
        int x = Math.Clamp((int)(area.X * frame.Width), 0, frame.Width - 2), y = Math.Clamp((int)(area.Y * frame.Height), 0, frame.Height - 2);
        var region = new Rect(x, y, Math.Clamp((int)(area.Width * frame.Width), 1, frame.Width - x), Math.Clamp((int)(area.Height * frame.Height), 1, frame.Height - y));
        using var part = new Mat(frame, region);
        using var gray = new Mat();
        Cv2.CvtColor(part, gray, ColorConversionCodes.BGR2GRAY);
        var view = new Mat();
        Cv2.Resize(gray, view, new Size(Side, Side), interpolation: InterpolationFlags.Area);
        Cv2.GaussianBlur(view, view, new Size(3, 3), 0);
        return view;
    }

    // Cameras drop color when night vision turns on, but some keep a slight tint over the whole picture.
    private static bool IsNight(Mat frame)
    {
        using var small = new Mat();
        Cv2.Resize(frame, small, new Size(64, 36), interpolation: InterpolationFlags.Area);
        double color = 0, light = 0;
        for (int y = 0; y < small.Height; y++)
        for (int x = 0; x < small.Width; x++)
        {
            var pixel = small.At<Vec3b>(y, x);
            int most = Math.Max(pixel.Item0, Math.Max(pixel.Item1, pixel.Item2));
            light += most;
            color += most - Math.Min(pixel.Item0, Math.Min(pixel.Item1, pixel.Item2));
        }
        return color <= light * .08;
    }

    private static bool Dark(Mat part) => Cv2.Mean(part).Val0 < Dim && Texture(part) < Flat;

    // At least half of the gate can be told from the darkness.
    private static bool Visible(Mat view)
    {
        int seen = 0;
        for (int row = 0; row < Cells; row++)
        for (int column = 0; column < Cells; column++)
        {
            using var part = new Mat(view, new Rect(column * Cell, row * Cell, Cell, Cell));
            if (!Dark(part)) seen++;
        }
        return seen >= Cells * Cells / 2;
    }

    // Older versions could keep a picture too dark to show the gate.
    public static byte[]? Usable(byte[]? reference)
    {
        using var view = Decode(reference);
        return view is not null && Visible(view) ? reference : null;
    }

    private static double Texture(Mat view)
    {
        Cv2.MeanStdDev(view, out _, out var deviation);
        return deviation.Val0;
    }

    // Share of the gate that no longer looks like the reference; null when there is nothing to compare.
    private static double? Compare(Mat reference, Mat current)
    {
        if (!Visible(current)) return null;
        int usable = 0, changed = 0;
        using var result = new Mat();
        for (int row = 0; row < Cells; row++)
        for (int column = 0; column < Cells; column++)
        {
            var place = new Rect(column * Cell, row * Cell, Cell, Cell);
            var inner = new Rect(place.X + Slack, place.Y + Slack, Cell - 2 * Slack, Cell - 2 * Slack);
            using var known = new Mat(reference, inner);
            if (Texture(known) < 3) continue;
            using var seen = new Mat(current, place);
            if (Dark(seen)) continue;
            usable++;
            if (Texture(seen) < 1.5) { changed++; continue; }
            // A little slack forgives a camera that shakes in the wind.
            Cv2.MatchTemplate(seen, known, result, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(result, out _, out double best);
            if (!(best >= SameTexture)) changed++;
        }
        return usable < Cells * Cells / 3 ? null : changed / (double)usable;
    }

    private static Mat? Decode(byte[]? png)
    {
        if (png is null) return null;
        var image = Cv2.ImDecode(png, ImreadModes.Grayscale);
        if (image.Width == Side && image.Height == Side) return image;
        image.Dispose();
        return null;
    }

    private static byte[]? Encode(Mat? image) => image is not null && Cv2.ImEncode(".png", image, out byte[] png) ? png : null;

    public void Dispose() { day?.Dispose(); night?.Dispose(); }
}

// Decides when an open gate deserves a notice, and when to repeat it.
internal sealed class GateAlarm(double afterSeconds, double repeatSeconds = 900)
{
    private double openSince = double.NaN, lastNotice = double.NaN, unknownSince = double.NaN;

    public double OpenSince => openSince;

    public bool Update(GateState state, double now)
    {
        // A moment without a clear picture does not restart the clock.
        if (state == GateState.Unknown)
        {
            if (double.IsNaN(unknownSince)) unknownSince = now;
            if (now - unknownSince > 60) openSince = lastNotice = double.NaN;
            return false;
        }
        unknownSince = double.NaN;
        if (state == GateState.Closed) { openSince = lastNotice = double.NaN; return false; }
        if (double.IsNaN(openSince)) openSince = now;
        if (now - openSince < afterSeconds || now - lastNotice < repeatSeconds) return false;
        lastNotice = now;
        return true;
    }
}
