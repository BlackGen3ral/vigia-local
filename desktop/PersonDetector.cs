using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace Vigia;

internal readonly record struct PersonFound(Rect Box, float Score);

// YOLOX-S from OpenCV Zoo. The COCO person class is index zero.
// Runs on the graphics card through DirectML and falls back to the processor.
internal sealed class PersonDetector : IDisposable
{
    // Weak detections may only continue a person who is already being followed.
    public const float WeakScore = 0.12f;
    public const float StrongScore = 0.40f;
    private const int InputSize = 640;
    private const int OutputsPerCell = 85;
    private static readonly int[] Strides = [8, 16, 32];
    private static readonly long[] InputShape = [1, 3, InputSize, InputSize];
    private static readonly int OutputLength =
        Strides.Sum(stride => (InputSize / stride) * (InputSize / stride)) * OutputsPerCell;
    private readonly byte[] model;
    private readonly Mat input = new(InputSize, InputSize, MatType.CV_8UC3);
    private readonly float[] pixels = new float[3 * InputSize * InputSize];
    private InferenceSession session;

    public bool Accelerated { get; private set; }

    public PersonDetector(bool preferGraphics = true)
    {
        using var resource = typeof(PersonDetector).Assembly.GetManifestResourceStream("Vigia.Camera.YoloX.onnx")
            ?? throw new InvalidOperationException("Modelo de detecção ausente.");
        model = new byte[checked((int)resource.Length)];
        resource.ReadExactly(model);
        session = (preferGraphics ? TryGraphics() : null) ?? OnProcessor();
    }

    private InferenceSession? TryGraphics()
    {
        try
        {
            using var options = new SessionOptions
            {
                EnableMemoryPattern = false, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
            };
            options.AppendExecutionProvider_DML(0);
            var candidate = new InferenceSession(model, options);
            try
            {
                // The first run compiles shaders. A software adapter would be slower than the processor path.
                Infer(candidate);
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < 3; i++) Infer(candidate);
                if (clock.ElapsedMilliseconds <= 240) { Accelerated = true; return candidate; }
            }
            catch { candidate.Dispose(); throw; }
            candidate.Dispose();
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            Debug.WriteLine($"Detecção sem placa de vídeo: {ex.GetType().Name}");
        }
        return null;
    }

    private InferenceSession OnProcessor()
    {
        using var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 4, 1, 4),
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
        // Idle worker threads must sleep: this program shares the store's computer.
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return new InferenceSession(model, options);
    }

    private float[] Infer(InferenceSession target)
    {
        using var tensor = OrtValue.CreateTensorValueFromMemory(pixels, InputShape);
        using var run = new RunOptions();
        using var results = target.Run(run, target.InputNames, [tensor], target.OutputNames);
        var values = results[0].GetTensorDataAsSpan<float>();
        if (values.Length != OutputLength) throw new InvalidOperationException("Formato de saída do detector inesperado.");
        return values.ToArray();
    }

    // Finds people inside one region of the frame. Boxes are returned in whole-frame pixels.
    public PersonFound[] Find(Mat frame, Rect region)
    {
        using var source = new Mat(frame, region);
        double ratio = Math.Min(InputSize / (double)region.Width, InputSize / (double)region.Height);
        var size = new Size(Math.Clamp((int)(region.Width * ratio), 1, InputSize), Math.Clamp((int)(region.Height * ratio), 1, InputSize));
        input.SetTo(Scalar.All(114));
        using (var imageArea = new Mat(input, new Rect(0, 0, size.Width, size.Height)))
            Cv2.Resize(source, imageArea, size, interpolation: ratio < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);
        using (var blob = CvDnn.BlobFromImage(input, 1, new Size(InputSize, InputSize), Scalar.All(0), swapRB: true))
            Marshal.Copy(blob.Data, pixels, 0, pixels.Length);

        float[] values;
        try { values = Infer(session); }
        catch (OnnxRuntimeException) when (Accelerated)
        {
            // Driver update, sleep or a crash in a game can remove the graphics device.
            session.Dispose();
            Accelerated = false;
            session = OnProcessor();
            values = Infer(session);
        }

        var boxes = new List<Rect>();
        var scores = new List<float>();
        int offset = 0;
        foreach (int stride in Strides)
        {
            int cells = InputSize / stride;
            for (int y = 0; y < cells; y++)
            for (int x = 0; x < cells; x++, offset += OutputsPerCell)
            {
                float personScore = values[offset + 5];
                float score = values[offset + 4] * personScore;
                if (!float.IsFinite(score) || score <= WeakScore) continue;
                if (!PersonIsBestClass(values.AsSpan(offset + 6, OutputsPerCell - 6), personScore)) continue;
                double centerX = (values[offset] + x) * stride / ratio;
                double centerY = (values[offset + 1] + y) * stride / ratio;
                double halfWidth = Math.Exp(values[offset + 2]) * stride / (2 * ratio);
                double halfHeight = Math.Exp(values[offset + 3]) * stride / (2 * ratio);
                if (!double.IsFinite(centerX + centerY + halfWidth + halfHeight)) continue;
                int left = (int)Math.Clamp(centerX - halfWidth, 0, region.Width - 1);
                int top = (int)Math.Clamp(centerY - halfHeight, 0, region.Height - 1);
                int right = (int)Math.Clamp(centerX + halfWidth, 0, region.Width - 1);
                int bottom = (int)Math.Clamp(centerY + halfHeight, 0, region.Height - 1);
                if (right <= left || bottom <= top) continue;
                boxes.Add(new Rect(region.X + left, region.Y + top, right - left, bottom - top));
                scores.Add(score);
            }
        }

        if (boxes.Count == 0) return [];
        CvDnn.NMSBoxes(boxes, scores, WeakScore, 0.45f, out int[] keep);
        return keep.Select(index => new PersonFound(boxes[index], scores[index])).ToArray();
    }

    private static bool PersonIsBestClass(ReadOnlySpan<float> otherClasses, float personScore)
    {
        foreach (float other in otherClasses)
            if (other >= personScore) return false;
        return true;
    }

    public void Dispose()
    {
        session.Dispose();
        input.Dispose();
    }
}
