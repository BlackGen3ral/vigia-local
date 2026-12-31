using System.Diagnostics;
using OpenCvSharp;
using Vigia;

// Usage: Replay <video.mp4> [--cpu] [--trace "scenario"]
if (args.Length == 0) { Console.WriteLine("Informe o vídeo gravado da entrada."); return 2; }
bool processorOnly = args.Contains("--cpu");
int traceAt = Array.IndexOf(args, "--trace");
string? trace = traceAt >= 0 ? args[traceAt + 1] : null;
var line = new EntryLine(.33, .4106666666666667, .648, .37333333333333335);
Cv2.SetNumThreads(2);
var (source, fps) = Scenarios.Load(args[0]);
var scenarios = Scenarios.All.Where(s => trace is null || s.Name == trace).ToArray();
int correct = 0;
long inferences = 0;
var clock = Stopwatch.StartNew();
Parallel.ForEach(scenarios, new ParallelOptions { MaxDegreeOfParallelism = processorOnly ? 3 : 4 }, scenario =>
{
    using var pipeline = new ArrivalPipeline(new PersonDetector(!processorOnly));
    var door = scenario.LineFor(line);
    var moments = new List<string>();
    int total = 0;
    foreach (var (frame, now) in scenario.Play(source, fps))
    {
        pipeline.Resize(frame);
        int before = pipeline.Inferences, entries = pipeline.Analyze(frame, door, now);
        if (entries > 0) { total += entries; moments.Add($"{now:F2}s"); }
        if (trace is not null && pipeline.Inferences != before)
            Console.WriteLine($"{now:F2} {string.Join(" / ", pipeline.Visible.Select(p => $"#{p.Id} x={p.Box.FootX:F3} y={p.Box.FootY:F3} h={p.Box.Height:F3} dist={door.Distance(p.Box.FootX, p.Box.FootY):F3} mov={p.Box.HasMotion} fraca={p.Box.Weak}"))}{(entries > 0 ? "  <<< ENTRADA" : "")}");
    }
    bool ok = total == scenario.Expected;
    if (ok) Interlocked.Increment(ref correct);
    Interlocked.Add(ref inferences, pipeline.Inferences);
    Console.WriteLine($"{(ok ? "ok   " : "FALHA")} {scenario.Name,-24} esperado {scenario.Expected}, contou {total} {string.Join(' ', moments)}");
});
Console.WriteLine($"{correct}/{scenarios.Length} corretos, {inferences} análises, {clock.Elapsed.TotalSeconds:F0} s");
return correct == scenarios.Length ? 0 : 1;
