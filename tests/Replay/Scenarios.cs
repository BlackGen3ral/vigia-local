using OpenCvSharp;

// Real recording replayed under harder conditions. The recording itself is private and stays out of the repository.
internal sealed record Scenario(string Name, int Expected, double Speed = 1, double Phase = 0, double From = 0,
    double To = double.MaxValue, bool Backwards = false, bool Mirror = false,
    double LineShift = 0, Action<Mat>? Alter = null);

internal static class Scenarios
{
    public static readonly Scenario[] All =
    [
        new("original", 1),
        new("fase +50 ms", 1, Phase: .05),
        new("fase +100 ms", 1, Phase: .10),
        new("fase +150 ms", 1, Phase: .15),
        new("espelhada", 1, Mirror: true),
        new("de trás para frente", 1, Backwards: true),
        new("trás p/ frente 2x", 1, Speed: 2, Backwards: true),
        new("linha 1,5% acima", 1, LineShift: -.015),
        new("linha 3% acima", 1, LineShift: -.03),
        new("linha 1,5% abaixo", 1, LineShift: .015),
        new("passo rápido 1,5x", 1, Speed: 1.5),
        new("correndo 2x", 1, Speed: 2),
        new("correndo 2x +100 ms", 1, Speed: 2, Phase: .10),
        new("muito rápido 3x", 1, Speed: 3),
        new("escura", 1, Alter: frame => Adjust(frame, .35, 0)),
        new("pouco contraste", 1, Alter: frame => Adjust(frame, .35, 110)),
        new("estourada", 1, Alter: frame => Adjust(frame, 1.5, 40)),
        new("ruído forte", 1, Alter: frame => Noise(frame, 28)),
        new("escura com ruído", 1, Alter: frame => { Adjust(frame, .4, 0); Noise(frame, 14); }),
        new("desfocada", 1, Alter: frame => Cv2.GaussianBlur(frame, frame, new Size(9, 9), 0)),
        new("baixa resolução", 1, Alter: LowResolution),
        new("escura 2x", 1, Speed: 2, Alter: frame => Adjust(frame, .35, 0)),
        new("só saída", 0, To: 12.5),
        new("só saída 2x", 0, Speed: 2, To: 12.5),
        new("só saída com ruído", 0, To: 12.5, Alter: frame => Noise(frame, 28)),
        new("loja vazia", 0, From: 19.5),
        new("loja vazia com ruído", 0, From: 19.5, Alter: frame => Noise(frame, 28)),
    ];

    public static (List<Mat> Frames, double Fps) Load(string path)
    {
        using var capture = new VideoCapture(path);
        if (!capture.IsOpened()) throw new InvalidOperationException("Não foi possível abrir o vídeo.");
        var frames = new List<Mat>();
        while (true)
        {
            var frame = new Mat();
            if (!capture.Read(frame) || frame.Empty()) { frame.Dispose(); break; }
            frames.Add(frame);
        }
        return (frames, capture.Fps);
    }

    public static IEnumerable<(Mat Frame, double Time)> Play(this Scenario scenario, List<Mat> source, double fps)
    {
        Cv2.SetTheRNG(7);
        int first = Math.Clamp((int)((scenario.From + scenario.Phase * scenario.Speed) * fps), 0, source.Count);
        int last = (int)Math.Min(source.Count, scenario.To * fps);
        for (int i = 0; ; i++)
        {
            // Speed skips frames while the clock keeps the camera's own frame rate.
            int offset = (int)(i * scenario.Speed);
            if (first + offset >= last) yield break;
            int index = scenario.Backwards ? source.Count - 1 - first - offset : first + offset;
            using var frame = source[index].Clone();
            if (scenario.Mirror) Cv2.Flip(frame, frame, FlipMode.Y);
            scenario.Alter?.Invoke(frame);
            yield return (frame, i / fps);
        }
    }

    public static Vigia.EntryLine LineFor(this Scenario scenario, Vigia.EntryLine line)
    {
        line = line with { Y1 = line.Y1 + scenario.LineShift, Y2 = line.Y2 + scenario.LineShift };
        return scenario.Mirror ? new(1 - line.X2, line.Y2, 1 - line.X1, line.Y1, line.Reverse) : line;
    }

    private static void Adjust(Mat frame, double gain, double offset) => frame.ConvertTo(frame, -1, gain, offset);

    private static void Noise(Mat frame, double strength)
    {
        using var noise = new Mat(frame.Size(), MatType.CV_16SC3);
        Cv2.Randn(noise, Scalar.All(0), Scalar.All(strength));
        using var wide = new Mat();
        frame.ConvertTo(wide, MatType.CV_16SC3);
        Cv2.Add(wide, noise, wide);
        wide.ConvertTo(frame, MatType.CV_8UC3);
    }

    private static void LowResolution(Mat frame)
    {
        using var small = new Mat();
        Cv2.Resize(frame, small, new Size(320, 180), interpolation: InterpolationFlags.Area);
        Cv2.Resize(small, frame, frame.Size());
    }
}
