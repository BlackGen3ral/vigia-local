using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vigia;

// Usage: Screens <video.mp4> <output folder>. Never reads the store's settings, sounds or sends notices.
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string output = Path.GetFullPath(args[1]);
        string data = Path.Combine(output, "data");
        Environment.SetEnvironmentVariable("VIGIA_DATA_DIR", data);
        Directory.CreateDirectory(data);
        File.Delete(Path.Combine(data, "chegadas-hoje.json"));
        CameraFeed.Recording = Path.GetFullPath(args[0]);
        MainWindow.Quiet = true;
        var line = new EntryLine(.33, .4106666666666667, .648, .37333333333333335);
        new LocalSettings(Camera: new CameraSettings("10.255.255.1", "554", "1", "teste", "teste", null, line)).Save();

        var app = new App();
        app.InitializeComponent();
        var window = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        var process = System.Diagnostics.Process.GetCurrentProcess();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var used = process.TotalProcessorTime;
        var camera = (CameraView)window.FindName("Camera");
        Until(() => ((TextBlock)camera.FindName("EventCount")).Text != "0", 45);
        process.Refresh();
        Console.WriteLine($"Processador: {(process.TotalProcessorTime - used) / clock.Elapsed:F2} núcleos em média");
        Console.WriteLine("Chegadas exibidas: " + ((TextBlock)camera.FindName("EventCount")).Text);
        Wait(.5); Capture("01-chegada", 1240, 790);
        Capture("02-tela-cheia", 1920, 1010);
        Click("EditLineButton"); Capture("03-ajustar-linha", 1240, 790); Click("LineBannerButton");
        Capture("04-estreita", 520, 760);
        Capture("05-mini", 400, 300);
        window.ShowPage(1); Capture("06-equipe", 1240, 790);
        window.ShowPage(2); Capture("07-configuracoes", 1240, 960);
        window.ShowPage(3); Capture("08-cameras", 1240, 790);
        window.ShowPage(0); camera.Stop();
        Until(() => !camera.Connected, 10);
        Capture("09-desconectada", 1240, 790);

        var notice = new ArrivalNotice("Uma pessoa chegou", DateTimeOffset.Now,
            ((ListBox)camera.FindName("ArrivalsList")).Items.Cast<ArrivalItem>().First().Photo, () => { }) { Left = -12000 };
        var content = (FrameworkElement)notice.Content;
        notice.Content = null;
        content.Measure(new Size(400, 600)); content.Arrange(new Rect(content.DesiredSize)); content.UpdateLayout();
        Save(content, "10-aviso", content.DesiredSize.Width, content.DesiredSize.Height);
        return 0;

        void Click(string name) => ((Button)camera.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        void Capture(string name, double width, double height)
        {
            window.Width = width; window.Height = height;
            Wait(.7);
            var root = (FrameworkElement)window.Content;
            Save(root, name, root.ActualWidth, root.ActualHeight);
        }

        void Save(FrameworkElement element, string name, double width, double height)
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
                context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, width, height));
            }
            var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, name + ".png"));
            encoder.Save(file);
        }
    }

    private static void Wait(double seconds) => Until(() => false, seconds);

    private static void Until(Func<bool> done, double seconds)
    {
        var frame = new DispatcherFrame();
        var end = DateTime.UtcNow.AddSeconds(seconds);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) => { if (done() || DateTime.UtcNow >= end) { timer.Stop(); frame.Continue = false; } };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
