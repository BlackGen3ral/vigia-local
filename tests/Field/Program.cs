using OpenCvSharp;
using Vigia;

// Runs real recordings through the gate and outdoor detection, exactly as the app does, and says what it saw.
// Usage: Field gate <closed.jpg> <video>...   |   Field outside <video>...   |   Field dusk <closed.jpg> <day video>...
//        Field reach <visitor video> <visitor start, seconds> <video>...
// The recordings are private and stay out of the repository.
if (args[0] == "gate")
{
    using var closed = Cv2.ImRead(args[1]);
    foreach (string path in args[2..])
    {
        using var gate = new GateWatch(SafetySettings.UsualGate, null, null);
        if (!gate.Learn(closed, 0)) { Console.WriteLine("Foto sem textura."); return 1; }
        var states = new Dictionary<GateState, int>();
        double most = 0;
        // Far from the first picture, so nothing is relearned from the recording before it is judged.
        Each(path, 2, (frame, t) =>
        {
            gate.Update(frame, 10 + t);
            states[gate.State] = states.GetValueOrDefault(gate.State) + 1;
            most = Math.Max(most, gate.Changed);
        });
        Console.WriteLine($"{Path.GetFileName(path)}: {string.Join(", ", states.Select(item => $"{item.Key} {item.Value}"))}; mudou no máximo {most:P0} (abre em 35%)");
    }
    return 0;
}
if (args[0] == "dusk")
{
    // The recording gets darker until it is black, as a slow evening would, with the grain of a dark picture.
    using var closed = Cv2.ImRead(args[1]);
    foreach (string path in args[2..])
    {
        using var gate = new GateWatch(SafetySettings.UsualGate, null, null);
        gate.Learn(closed, 0);
        var seen = new List<string>();
        var last = GateState.Closed;
        int step = 0;
        Each(path, .5, (frame, t) =>
        {
            double light = Math.Max(0, 1 - step / 100.0);
            using var noise = new Mat(frame.Size(), MatType.CV_16SC3);
            Cv2.Randn(noise, Scalar.All(12), Scalar.All(4));
            using var wide = new Mat();
            frame.ConvertTo(wide, MatType.CV_16SC3, light);
            Cv2.Add(wide, noise, wide);
            wide.ConvertTo(frame, MatType.CV_8UC3);
            gate.Update(frame, 700.0 * ++step);
            if (gate.State != last) seen.Add($"{gate.State} com {light:P0} da luz");
            last = gate.State;
        });
        Console.WriteLine($"{Path.GetFileName(path)}: {step} imagens; {(seen.Count == 0 ? "sempre fechado" : string.Join(", ", seen))}");
    }
    return 0;
}
using var detector = new PersonDetector();
if (args[0] == "reach")
{
    // How small a person can be and still be noticed: a real one, cut from another recording, walks across each place.
    var visitor = Cutouts(args[1], double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));
    foreach (string path in args[3..])
    foreach (bool light in new[] { false, true })
    {
        Console.Write($"{Path.GetFileName(path)}, {(light ? "imagem leve" : "imagem boa ")}:");
        foreach (double share in new[] { .40, .30, .22, .16, .12, .09 })
        {
            using var watch = new OutsideWatch(detector);
            double first = double.NaN;
            Each(path, .4, (full, t) =>
            {
                if (!double.IsNaN(first)) return;
                if (t >= 8) Paste(full, visitor[(int)(t * 2) % visitor.Count], share, .05 + (t - 8) * .03);
                using var small = new Mat();
                if (light)
                {
                    Cv2.Resize(full, small, new Size(352, 240), interpolation: InterpolationFlags.Area);
                    Cv2.ImEncode(".jpg", small, out byte[] jpeg, [(int)ImwriteFlags.JpegQuality, 45]);
                    using var decoded = Cv2.ImDecode(jpeg, ImreadModes.Color);
                    decoded.CopyTo(small);
                }
                if (watch.Update(light ? small : full, t)) first = t - 8;
            }, 30);
            Console.Write($"  {share:P0} {(double.IsNaN(first) ? "NÃO" : $"{first:F1}s")}");
        }
        Console.WriteLine();
    }
    return 0;
}
foreach (string path in args[1..])
{
    using var watch = new OutsideWatch(detector);
    int looks = 0, notices = 0, seen = 0;
    float best = 0; string where = "";
    Each(path, .4, (frame, t) =>
    {
        looks++;
        if (watch.Update(frame, t)) { notices++; Console.WriteLine($"  aviso aos {t:F1} s em {watch.Person}"); }
        // What the detector alone thinks, including what the app rightly ignores because it never moves.
        foreach (var item in detector.Find(frame, new Rect(0, 0, frame.Width, frame.Height)))
        {
            if (item.Score >= PersonDetector.StrongScore) seen++;
            if (item.Score > best) (best, where) = (item.Score, $"{item.Box} aos {t:F1} s");
        }
    });
    Console.WriteLine($"{Path.GetFileName(path)}: {looks} olhadas, {notices} aviso(s); detector viu pessoa {seen} vez(es), maior nota {best:F2} {where} (vale a partir de {PersonDetector.StrongScore:F2})");
}
return 0;

static void Each(string path, double pace, Action<Mat, double> look, double until = 1e9)
{
    using var video = new VideoCapture(path, VideoCaptureAPIs.FFMPEG);
    using var frame = new Mat();
    double next = 0;
    for (int i = 0; video.Grab(); i++)
    {
        double t = i / video.Fps;
        if (t > until) return;
        if (t < next) continue;
        next = t + pace;
        if (video.Retrieve(frame) && !frame.Empty()) look(frame, t);
    }
}

List<Mat> Cutouts(string path, double start)
{
    var list = new List<Mat>();
    Each(path, .4, (frame, t) =>
    {
        if (t < start || list.Count >= 6) return;
        var best = detector.Find(frame, new Rect(0, 0, frame.Width, frame.Height)).OrderByDescending(item => item.Score).FirstOrDefault();
        if (best.Score >= .5) { using var cut = new Mat(frame, best.Box); list.Add(cut.Clone()); }
    }, start + 15);
    return list.Count > 0 ? list : throw new InvalidOperationException("Ninguém no vídeo nesse momento.");
}

static void Paste(Mat frame, Mat person, double share, double x)
{
    int height = (int)(frame.Height * share), width = person.Width * height / person.Height;
    using var sized = new Mat();
    Cv2.Resize(person, sized, new Size(width, height), interpolation: InterpolationFlags.Area);
    using var place = new Mat(frame, new Rect(Math.Clamp((int)(x * frame.Width), 0, frame.Width - width), (int)(.35 * frame.Height), width, height));
    sized.CopyTo(place);
}
