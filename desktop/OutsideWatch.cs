using OpenCvSharp;

namespace Vigia;

// Notices a person in an outdoor camera. One notice per visit: the next needs five quiet minutes.
internal sealed class OutsideWatch(PersonDetector detector) : IDisposable
{
    internal const double QuietSeconds = 300;
    private const double MemorySeconds = 4;
    private readonly CameraMotion motion = new();
    private readonly Mat view = new();
    private readonly List<(double Time, Rect2d Box)> sightings = [];
    private double nextLook = double.NegativeInfinity, lastPerson = double.NegativeInfinity;
    private bool announced;

    public PersonBox? Person { get; private set; }

    // Returns true when a notice is due. A plant or a post that looks like a person never moves, so it never counts.
    public bool Update(Mat frame, double now)
    {
        if (now < nextLook) return false;
        nextLook = now + .4;
        int width = Math.Min(640, frame.Width);
        Cv2.Resize(frame, view, new Size(width, Math.Max(1, (int)Math.Round(frame.Height * (double)width / frame.Width))), interpolation: InterpolationFlags.Area);
        motion.Update(view, now);
        if (announced && now - lastPerson > QuietSeconds) announced = false;
        if (motion.Calibrating || !motion.ActiveIn(new Rect(0, 0, view.Width, view.Height))) return false;

        PersonFound[] found;
        lock (detector) found = detector.Find(frame, new Rect(0, 0, frame.Width, frame.Height));
        sightings.RemoveAll(item => now - item.Time > MemorySeconds);
        double sx = view.Width / (double)frame.Width, sy = view.Height / (double)frame.Height;
        bool confirmed = false;
        foreach (var person in found.Where(item => item.Score >= PersonDetector.StrongScore))
        {
            var box = person.Box;
            if (!motion.Overlaps(new Rect((int)(box.X * sx), (int)(box.Y * sy), (int)(box.Width * sx), (int)(box.Height * sy)))) continue;
            var place = new Rect2d(box.X / (double)frame.Width, box.Y / (double)frame.Height, box.Width / (double)frame.Width, box.Height / (double)frame.Height);
            int nearby = sightings.Count(item => item.Time < now && double.Hypot(
                item.Box.X + item.Box.Width / 2 - place.X - place.Width / 2, item.Box.Y + item.Box.Height / 2 - place.Y - place.Height / 2) < .3);
            sightings.Add((now, place));
            if (nearby < 2) continue;
            confirmed = true;
            Person = new PersonBox(place.X, place.Y, place.Width, place.Height);
        }
        if (!confirmed) return false;
        lastPerson = now;
        if (announced) return false;
        return announced = true;
    }

    // Outside the chosen hours the camera is still followed, but the next visit starts from zero.
    public void Forget() => announced = false;

    public void Dispose() { motion.Dispose(); view.Dispose(); }
}
