using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Vigia;

// Garage gate and outdoor notices.
public partial class MainWindow
{
    private static readonly (int From, int To, string Name)[] WatchHours =
        [(0, 0, "O dia todo"), (18, 8, "Das 18:00 às 08:00"), (19, 6, "Das 19:00 às 06:00"), (22, 6, "Das 22:00 às 06:00")];
    private static readonly int[] GateDelays = [1, 2, 5, 10];
    private SafetyWatch? safety;
    private byte[]? gatePicture;
    private WatchArea? chosenArea;
    private Point? areaStart;
    private bool updatingSafety;

    private SafetySettings Safety => settings.Safety ?? new();

    private void PrepareSafety()
    {
        updatingSafety = true;
        foreach (int minutes in GateDelays) GateDelay.Items.Add(new ComboBoxItem { Content = minutes == 1 ? "Depois de 1 minuto" : $"Depois de {minutes} minutos" });
        foreach (var hours in WatchHours) OutsideHours.Items.Add(new ComboBoxItem { Content = hours.Name });
        foreach (var place in SafetyWatch.Outdoor)
        {
            var option = new CheckBox { Content = place.Name, Tag = place.Camera, Margin = new Thickness(0, 8, 0, 0) };
            option.Click += (_, _) => ChangeSafety(Safety with
            {
                OutsideCameras = [.. OutsideOptions.Children.OfType<CheckBox>().Where(item => item.IsChecked == true).Select(item => (int)item.Tag)]
            });
            OutsideOptions.Children.Add(option);
        }
        updatingSafety = false;
        settings = settings with { Safety = Safety with { GateDay = GateWatch.Usable(Safety.GateDay), GateNight = GateWatch.Usable(Safety.GateNight) } };
        UpdateSafety();
    }

    private void ChangeSafety(SafetySettings value)
    {
        settings = settings with { Safety = value };
        Save();
        UpdateSafety();
    }

    private void UpdateSafety()
    {
        safety?.Dispose();
        safety = null;
        var current = Safety;
        updatingSafety = true;
        GateAlert.IsChecked = current.Gate;
        GateDelay.SelectedIndex = Math.Max(0, Array.IndexOf(GateDelays, current.GateMinutes));
        GateOptions.Visibility = current.Gate ? Visibility.Visible : Visibility.Collapsed;
        OutsideAlert.IsChecked = current.Outside;
        OutsideHours.SelectedIndex = Math.Max(0, Array.FindIndex(WatchHours, item => item.From == current.From && item.To == current.To));
        OutsideOptions.Visibility = OutsideHours.Visibility = current.Outside ? Visibility.Visible : Visibility.Collapsed;
        foreach (CheckBox option in OutsideOptions.Children) option.IsChecked = current.Watched.Contains((int)option.Tag);
        updatingSafety = false;

        if (current.Gate && current.GateReady || current.Outside)
        {
            var watch = new SafetyWatch(current, Camera.WatchEndpoint);
            watch.Notice += notice => Dispatcher.BeginInvoke(() => { if (safety == watch) ShowSafetyNotice(notice); });
            watch.GateChanged += _ => Dispatcher.BeginInvoke(() => { if (safety == watch) ShowGateState(); });
            // Remember the gate in today's light without restarting the watch.
            watch.GateLearned += (day, night) => Dispatcher.BeginInvoke(() =>
            {
                if (safety != watch) return;
                settings = settings with { Safety = Safety with { GateDay = day, GateNight = night } };
                Save();
            });
            safety = watch;
        }
        ShowGateState();
    }

    private void ShowGateState() => GateStatus.Text = !Safety.GateReady
        ? "Falta mostrar ao Vigia como é o portão fechado. Não precisa abrir o portão."
        : safety?.Gate switch
        {
            GateState.Closed => "Portão fechado agora.",
            GateState.Open => "Portão aberto agora.",
            _ => "Sem imagem clara do portão agora. No escuro o Vigia não consegue vigiar o portão."
        };

    private async void ShowSafetyNotice(SafetyNotice notice)
    {
        ShowNotice(notice.Title, notice.Time, ArrivalNotice.DecodePhoto(notice.Photo), () => { if (notice.Danger) arrivalAudio.Warn(notice.Spoken); else arrivalAudio.Say(notice.Spoken); });
        if (settings.Writer is null) return;
        try { await CloudRelay.Alert(settings.Writer, notice, settings.IncludeThumbnail); }
        catch { CloudStatus.Text = "Aviso local. Não foi possível encaminhar ao celular."; }
    }

    // The entrance camera went silent while this computer still works.
    private DateTime? lostSince;
    private bool lossTold;

    private void WatchEntrance()
    {
        if (!Camera.Lost) { (lostSince, lossTold) = (null, false); return; }
        lostSince ??= DateTime.UtcNow;
        if (lossTold || DateTime.UtcNow - lostSince < TimeSpan.FromSeconds(85)) return;
        lossTold = true;
        ShowSafetyNotice(new SafetyNotice(Guid.NewGuid().ToString(), "camera", "Câmera da entrada parou",
            "A câmera da entrada parou de enviar imagem.", DateTimeOffset.Now, null, null));
    }

    private void DangerSound_Click(object sender, RoutedEventArgs e) => arrivalAudio.Warn("Este é o som de perigo.");

    private void GateAlert_Click(object sender, RoutedEventArgs e) => ChangeSafety(Safety with { Gate = GateAlert.IsChecked == true });
    private void OutsideAlert_Click(object sender, RoutedEventArgs e) => ChangeSafety(Safety with { Outside = OutsideAlert.IsChecked == true });

    private void GateDelay_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingSafety && GateDelay.SelectedIndex >= 0) ChangeSafety(Safety with { GateMinutes = GateDelays[GateDelay.SelectedIndex] });
    }

    private void OutsideHours_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingSafety || OutsideHours.SelectedIndex < 0) return;
        var (from, to, _) = WatchHours[OutsideHours.SelectedIndex];
        ChangeSafety(Safety with { From = from, To = to });
    }

    private async void GatePicture_Click(object sender, RoutedEventArgs e)
    {
        if (Camera.PhoneEndpoint(SafetyWatch.GarageCamera) is not { } address)
        {
            GateStatus.Text = "Conecte a câmera da entrada primeiro.";
            return;
        }
        GatePictureButton.IsEnabled = false;
        GateStatus.Text = "Buscando a imagem da garagem…";
        byte[]? picture = null;
        try { picture = await Task.Run(() => SafetyWatch.Picture(address)); }
        catch (OpenCvSharp.OpenCVException) { }
        GatePictureButton.IsEnabled = true;
        ShowGatePicture(picture);
    }

    internal void ShowGatePicture(byte[]? picture)
    {
        if (ArrivalNotice.DecodePhoto(picture) is not { } image) { GateStatus.Text = "A câmera da garagem não respondeu. Tente de novo."; return; }
        gatePicture = picture;
        GateImage.Source = image;
        GateCanvas.Height = Math.Round(GateCanvas.Width * image.PixelHeight / image.PixelWidth);
        chosenArea = Safety.GateArea ?? SafetySettings.UsualGate;
        GateSetup.Visibility = Visibility.Visible;
        GateStatus.Text = "Arraste sobre a imagem para marcar só o portão, sem os carros. Depois confirme que ele está fechado.";
        DrawGateArea();
    }

    private void DrawGateArea()
    {
        if (chosenArea is not { } area) return;
        Canvas.SetLeft(GateMark, area.X * GateCanvas.Width);
        Canvas.SetTop(GateMark, area.Y * GateCanvas.Height);
        GateMark.Width = area.Width * GateCanvas.Width;
        GateMark.Height = area.Height * GateCanvas.Height;
        GateClosedButton.IsEnabled = area.Valid;
    }

    private void GateCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        areaStart = e.GetPosition(GateCanvas);
        GateCanvas.CaptureMouse();
    }

    private void GateCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (areaStart is not { } start) return;
        var end = e.GetPosition(GateCanvas);
        double Across(double value) => Math.Clamp(value / GateCanvas.Width, 0, 1);
        double Down(double value) => Math.Clamp(value / GateCanvas.Height, 0, 1);
        chosenArea = new WatchArea(Across(Math.Min(start.X, end.X)), Down(Math.Min(start.Y, end.Y)),
            Math.Abs(Across(end.X) - Across(start.X)), Math.Abs(Down(end.Y) - Down(start.Y)));
        DrawGateArea();
    }

    private void GateCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        areaStart = null;
        GateCanvas.ReleaseMouseCapture();
    }

    private void GateClosed_Click(object sender, RoutedEventArgs e)
    {
        if (gatePicture is null || chosenArea is not { Valid: true } area) return;
        using var frame = OpenCvSharp.Cv2.ImDecode(gatePicture, OpenCvSharp.ImreadModes.Color);
        // The same area seen at another time of day keeps what is already known of the other light.
        bool same = area == Safety.GateArea;
        using var gate = new GateWatch(area, same ? Safety.GateDay : null, same ? Safety.GateNight : null);
        if (!gate.Learn(frame, 0)) { GateStatus.Text = "Essa parte da imagem é lisa ou escura demais. Marque outra parte do portão."; return; }
        var (day, night) = gate.References;
        GateSetup.Visibility = Visibility.Collapsed;
        GateImage.Source = null;
        gatePicture = null;
        ChangeSafety(Safety with { Gate = true, GateArea = area, GateDay = day, GateNight = night });
    }
}
