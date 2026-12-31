using OpenCvSharp;
using Vigia;

// Usage: Watch <garage.jpg> <street.jpg> <yard.jpg> <side.jpg> <visitor video> <visitor start, seconds>
// The pictures are private and stay out of the repository. Nobody has to open the real gate: opening is
// simulated by sliding the street over it.
int failures = 0;
void Check(string name, bool ok, string detail = "") { if (!ok) failures++; Console.WriteLine($"{(ok ? "ok   " : "FALHA")} {name} {detail}"); }
Mat Load(string path) => Cv2.ImRead(path) is { Width: > 0 } image ? image : throw new FileNotFoundException(path);

var alarm = new GateAlarm(120);
Check("aberto há 1 minuto não avisa", !Enumerable.Range(0, 60).Any(t => alarm.Update(GateState.Open, t)));
Check("aberto há 2 minutos avisa uma vez", Enumerable.Range(60, 600).Count(t => alarm.Update(GateState.Open, t)) == 1);
Check("continua aberto e repete depois de 15 minutos", Enumerable.Range(660, 700).Count(t => alarm.Update(GateState.Open, t)) == 1);
alarm.Update(GateState.Closed, 1400);
Check("fechou e abriu de novo recomeça", !Enumerable.Range(1401, 100).Any(t => alarm.Update(GateState.Open, t)));

using var garage = Load(args[0]);
using var street = Load(args[1]);
var area = new WatchArea(.165, .02, .255, .30);
var changes = new (string Name, Action<Mat> Alter)[]
{
    ("igual", _ => { }), ("mais escuro", f => f.ConvertTo(f, -1, .45, 0)), ("mais claro", f => f.ConvertTo(f, -1, 1.35, 25)),
    ("ruído", f => Noise(f, 14)), ("câmera treme", f => Shift(f, 5, 3)), ("sombra diagonal", Shade),
    ("qualidade baixa", f => { Cv2.ImEncode(".jpg", f, out byte[] b, [(int)ImwriteFlags.JpegQuality, 18]); using var d = Cv2.ImDecode(b, ImreadModes.Color); d.CopyTo(f); }),
};
foreach (var (name, alter) in changes)
foreach (double open in new[] { 0, .5, 1 })
{
    using var gate = Closed();
    using var frame = garage.Clone();
    Slide(frame, open);
    alter(frame);
    gate.Update(frame, 5);
    Check($"portão {(open == 0 ? "fechado" : open == 1 ? "todo aberto" : "meio aberto")}, {name}", gate.State == (open == 0 ? GateState.Closed : GateState.Open), $"{gate.Changed:P0} mudou");
}
using (var gate = Closed())
{
    using var gray = Night(garage, .5);
    for (int t = 1; t <= 60; t += 2) gate.Update(gray, t);
    Check("aprende sozinho a visão noturna", gate.State == GateState.Closed && gate.References.Night is not null);
    using var opened = garage.Clone(); Slide(opened, 1);
    using var dark = Night(opened, .5);
    gate.Update(dark, 70);
    using var again = new GateWatch(area, gate.References.Day, null);
    again.Learn(gray, 0);
    Check("ensinar à noite não apaga o que sabe do dia", again.References is { Day: not null, Night: not null });
    Check("aberto à noite", gate.State == GateState.Open, $"{gate.Changed:P0} mudou");
    using var black = new Mat(garage.Size(), garage.Type(), Scalar.All(2));
    gate.Update(black, 80);
    Check("imagem preta não vira portão aberto", gate.State == GateState.Unknown);
}
foreach (double open in new[] { 0, 1 })
{
    // Night vision that does not reach the gate: nearly black, with a slight tint, as in the real garage.
    using var gate = Closed();
    using var frame = garage.Clone(); Slide(frame, open);
    using var dark = Night(frame, .04);
    Cv2.Add(dark, new Scalar(26, 28, 27), dark);
    Noise(dark, 2);
    var states = new HashSet<GateState>();
    for (int t = 1; t < 400; t += 2) { gate.Update(dark, t); states.Add(gate.State); }
    Check($"portão {(open == 0 ? "fechado" : "aberto")} no escuro: não dá para ver, então não avisa", !states.Contains(GateState.Open) && gate.State == GateState.Unknown && gate.References.Night is null);
    Check("não aprende o portão no escuro", !gate.Learn(dark, 500));
    gate.Update(garage, 600);
    Check("volta a ver quando clareia", gate.State == GateState.Closed);
}
using (var gate = Closed())
{
    // From noon to dusk, one step per ten minutes, never touching the gate.
    bool stayed = true, opened = false;
    double unseen = 0;
    for (int i = 0; i < 40; i++)
    {
        using var frame = garage.Clone();
        frame.ConvertTo(frame, -1, 1 - i * .02, 0);
        gate.Update(frame, i * 610);
        opened |= gate.State == GateState.Open;
        if (gate.State != GateState.Closed) { stayed = false; unseen = Math.Max(unseen, 1 - i * .02); }
    }
    Check("a tarde inteira escurecendo nunca parece aberto", !opened && unseen < .35, stayed ? "" : $"deixa de enxergar com {unseen:P0} da luz");
}

using var detector = new PersonDetector();
foreach (var (name, path) in new[] { ("piscina", args[2]), ("área externa", args[3]) })
{
    using var place = Load(path);
    using (var watch = new OutsideWatch(detector))
    {
        int notices = 0;
        for (double t = 0; t < 40; t += .5) { using var frame = place.Clone(); Noise(frame, 10); if (t > 10) Shift(frame, (int)(3 * Math.Sin(t * 5)), 0); if (watch.Update(frame, t)) notices++; }
        Check($"{name} vazia, com vento", notices == 0);
    }
    using var video = new VideoCapture(args[4]);
    var visitor = Cutouts(video, double.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture));
    foreach (var (light, alter) in new (string, Action<Mat>)[] { ("de dia", _ => { }), ("à noite", f => { using var n = Night(f, .55); n.CopyTo(f); }) })
    {
        using var watch = new OutsideWatch(detector);
        double first = double.NaN; int notices = 0;
        for (double t = 0; t < 60; t += .5)
        {
            using var frame = place.Clone();
            if (t is >= 10 and < 40) Paste(frame, visitor[(int)(t * 2) % visitor.Count], .12 + (t - 10) * .015, .30);
            alter(frame); Noise(frame, 6);
            if (watch.Update(frame, t)) { notices++; if (double.IsNaN(first)) first = t; }
        }
        Check($"pessoa em {name} {light} avisa uma vez", notices == 1 && first < 16, notices == 0 ? "não viu" : $"{notices} aviso(s), após {first - 10:F1} s");
    }
}
// The whole path, from the video to the notice, with a recording in place of the recorder.
string film = Path.Combine(Path.GetTempPath(), $"vigia-{Guid.NewGuid():N}.avi");
try
{
    using (var writer = new VideoWriter(film, FourCC.MJPG, 10, garage.Size()))
    {
        using var opened = garage.Clone(); Slide(opened, 1);
        for (int i = 0; i < 400; i++) writer.Write(opened);
    }
    using var closed = Closed();
    var heard = new System.Collections.Concurrent.ConcurrentQueue<SafetyNotice>();
    using var arrived = new ManualResetEventSlim();
    using (var watch = new SafetyWatch(new SafetySettings(Gate: true, GateArea: area, GateDay: closed.References.Day, GateMinutes: 0), _ => film))
    {
        watch.Notice += notice => { heard.Enqueue(notice); arrived.Set(); };
        arrived.Wait(TimeSpan.FromSeconds(15));
        Thread.Sleep(1500);
    }
    Check("do vídeo ao aviso do portão, uma vez e com foto", heard.Count == 1 && heard.First() is { Kind: "gate", Photo.Length: > 0, Thumbnail.Length: > 0 and <= 24 * 1024 });
}
finally { try { File.Delete(film); } catch (IOException) { } }
// A camera that never answers is reported once.
SafetyWatch.LostSeconds = 2;
var lost = new System.Collections.Concurrent.ConcurrentQueue<SafetyNotice>();
using (var watch = new SafetyWatch(new SafetySettings(Outside: true), _ => film + ".nenhum"))
{
    watch.Notice += lost.Enqueue;
    Thread.Sleep(12000);
}
Check("câmera sem imagem avisa uma vez", lost.Count == 1 && lost.First() is { Kind: "camera4", Danger: false, Title: "Câmera da área externa parou" }, $"{lost.Count} aviso(s)");
Check("piscina só quando marcada", !new SafetySettings(Outside: true).Watched.Contains(3) && new SafetySettings(Outside: true, OutsideCameras: [3, 4]).Watched.Contains(3));
Check("horário que passa da meia-noite", new SafetySettings(From: 18, To: 8) is var night && night.Active(23) && night.Active(3) && !night.Active(12) && new SafetySettings().Active(12));
Console.WriteLine(failures == 0 ? "Tudo certo." : $"{failures} falha(s).");
return failures == 0 ? 0 : 1;

GateWatch Closed() { var gate = new GateWatch(area, null, null); if (!gate.Learn(garage, 0)) throw new InvalidOperationException("Portão sem textura."); return gate; }

void Slide(Mat frame, double share)
{
    if (share == 0) return;
    var gate = new Rect((int)(area.X * frame.Width), 0, (int)(area.Width * frame.Width), (int)((area.Y + area.Height) * frame.Height));
    using var outside = new Mat(street, new Rect((int)(.42 * street.Width), 0, (int)(.14 * street.Width), (int)(.38 * street.Height)));
    using var view = new Mat();
    Cv2.Resize(outside, view, gate.Size);
    int width = (int)(gate.Width * share);
    using var from = new Mat(view, new Rect(0, 0, width, gate.Height));
    using var to = new Mat(frame, new Rect(gate.X, 0, width, gate.Height));
    from.CopyTo(to);
}

static Mat Night(Mat frame, double gain)
{
    using var gray = new Mat(); Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
    gray.ConvertTo(gray, -1, gain, 8);
    var night = new Mat(); Cv2.CvtColor(gray, night, ColorConversionCodes.GRAY2BGR);
    return night;
}

static void Shade(Mat frame)
{
    using var shadow = frame.Clone();
    shadow.ConvertTo(shadow, -1, .5, 0);
    using var mask = new Mat(frame.Size(), MatType.CV_8UC1, Scalar.All(0));
    Cv2.FillConvexPoly(mask, [new Point(0, 0), new Point(frame.Width * .32, 0), new Point(frame.Width * .22, frame.Height), new Point(0, frame.Height)], Scalar.All(255));
    shadow.CopyTo(frame, mask);
}

static void Shift(Mat frame, int x, int y)
{
    using var move = new Mat(2, 3, MatType.CV_64FC1);
    move.Set(0, 0, 1d); move.Set(0, 1, 0d); move.Set(0, 2, (double)x); move.Set(1, 0, 0d); move.Set(1, 1, 1d); move.Set(1, 2, (double)y);
    using var moved = new Mat();
    Cv2.WarpAffine(frame, moved, move, frame.Size(), borderMode: BorderTypes.Replicate);
    moved.CopyTo(frame);
}

static void Noise(Mat frame, double strength)
{
    using var noise = new Mat(frame.Size(), MatType.CV_16SC3); Cv2.Randn(noise, Scalar.All(0), Scalar.All(strength));
    using var wide = new Mat(); frame.ConvertTo(wide, MatType.CV_16SC3); Cv2.Add(wide, noise, wide); wide.ConvertTo(frame, MatType.CV_8UC3);
}

// A real person cut from the shop recording, a few steps of the walk.
List<Mat> Cutouts(VideoCapture video, double start)
{
    var list = new List<Mat>();
    using var frame = new Mat();
    double fps = video.Fps;
    for (int i = 0; list.Count < 6 && video.Read(frame); i++)
    {
        if (i < start * fps || i % 10 != 0) continue;
        var best = detector.Find(frame, new Rect(0, 0, frame.Width, frame.Height)).OrderByDescending(item => item.Score).FirstOrDefault();
        if (best.Score >= .5) { using var cut = new Mat(frame, best.Box); list.Add(cut.Clone()); }
    }
    return list.Count > 0 ? list : throw new InvalidOperationException("Ninguém no vídeo nesse momento.");
}

static void Paste(Mat frame, Mat person, double x, double y)
{
    int height = (int)(frame.Height * .38), width = person.Width * height / person.Height;
    using var sized = new Mat(); Cv2.Resize(person, sized, new Size(width, height), interpolation: InterpolationFlags.Area);
    using var place = new Mat(frame, new Rect(Math.Min((int)(x * frame.Width), frame.Width - width), (int)(y * frame.Height), width, height));
    sized.CopyTo(place);
}
