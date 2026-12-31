using OpenCvSharp;

namespace Vigia;

internal sealed class CameraMotion : IDisposable
{
    private const double ReferenceInterval = .22;
    // Shadow detection stays off: a person against a bright door looks just like a shadow to it.
    private readonly BackgroundSubtractorMOG2 background = BackgroundSubtractorMOG2.Create(100, 24, false);
    private readonly Mat gray = new();
    private readonly Mat mask = new();
    private double started = double.NaN, previous;
    private int samples;
    private bool usefulMask;

    public bool Calibrating { get; private set; } = true;

    public void Update(Mat frame, double now)
    {
        if (double.IsNaN(started)) { started = now; previous = now - ReferenceInterval; }
        Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.GaussianBlur(gray, gray, new Size(5, 5), 0);
        // The background is learned per second, whatever the analysis rate.
        double elapsed = Math.Clamp((now - previous) / ReferenceInterval, .1, 3);
        double rate = 1 - Math.Pow(1 - (Calibrating ? .30 : .04), elapsed);
        previous = now;
        background.Apply(gray, mask, rate);
        samples++;
        if (samples >= 8 && now - started >= 1.5) Calibrating = false;
        usefulMask = !Calibrating && Cv2.CountNonZero(mask) < mask.Total() * 0.45;
    }

    public bool Overlaps(Rect person)
    {
        if (!usefulMask) return false;
        int sideInset = person.Width / 5;
        int topInset = person.Height / 10;
        var core = new Rect(person.X + sideInset, person.Y + topInset,
            person.Width - 2 * sideInset, person.Height - 2 * topInset) & new Rect(0, 0, mask.Width, mask.Height);
        if (core.Width < 1 || core.Height < 1) return false;
        using var area = new Mat(mask, core);
        return Cv2.CountNonZero(area) >= Math.Max(12, area.Total() * 0.09);
    }

    // A sudden change of light hides the mask, so it counts as activity too.
    public bool ActiveIn(Rect region)
    {
        if (Calibrating) return false;
        if (!usefulMask) return true;
        using var area = new Mat(mask, region);
        return Cv2.CountNonZero(area) >= Math.Max(20, area.Total() * 0.0015);
    }

    public void Dispose()
    {
        background.Dispose();
        gray.Dispose();
        mask.Dispose();
    }
}
