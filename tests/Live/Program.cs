using Vigia;

// Usage: Live <video.mp4> <ws origin> <writer> <seconds>. Sends a recording to a local service as the shop computer would.
if (!args[1].StartsWith("ws://127.0.0.1:")) { Console.WriteLine("Use apenas um serviço local."); return 2; }
CameraFeed.Recording = Path.GetFullPath(args[0]);
LiveShare.Origin = args[1];
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(double.Parse(args[3])));
int produced = 0;
using var live = new LiveShare(args[2], [new(1, "Entrada da loja"), new(4, "Área externa")], 1, _ => null);
string last = "";
live.Changed += () => { string now = $"conectado={live.Online} assistindo={live.Viewers}"; if (now != last) Console.WriteLine(last = now); };
while (!stop.IsCancellationRequested)
    CameraFeed.Run("", () => null, () => false, frame => { produced++; live.Offer(1, frame.Jpeg); }, _ => { }, stop.Token);
Console.WriteLine($"quadros da câmera: {produced}");
return 0;
