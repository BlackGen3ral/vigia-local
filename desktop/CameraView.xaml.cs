using System.IO;
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Vigia;

public partial class CameraView : UserControl
{
    private static readonly string[] HouseCameras = ["Entrada da loja", "Garagem", "Piscina", "Área externa"];
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(130) };
    private CancellationTokenSource? session;
    private DoorZone? zone; // Preserve the previous area in saved settings.
    private EntryLine? line;
    private readonly ConcurrentQueue<CameraArrival> arrivals = new();
    private Point? dragStart;
    private CameraFrame? latest;
    private PreviewRequest[] otherRequests = [];
    private bool showGrid;
    private int? focusedGridChannel;
    private Task otherTask = Task.CompletedTask;
    private bool hasVideo;
    private bool stacked;
    private bool editingLine;
    private readonly ArrivalLog log = new();
    private bool previewExpanded;
    private bool gallery;
    private bool compactDisplay;
    private bool ViewingOther => showGrid || otherRequests.Length != 0;

    private CameraSettings? activeSettings;
    public bool Connected => session is not null;
    public bool Monitoring => hasVideo && line?.Valid == true && session?.IsCancellationRequested == false;
    internal event Action<CameraSettings>? SettingsChanged;
    internal event Action<CameraArrival>? Arrival;
    internal event Action? ExpandRequested;
    internal event Action? GridPreferenceChanged;
    internal event Action? MonitorRequested;
    internal event RoutedEventHandler? TestRequested;
    internal bool PreferGrid { get; private set; }
    internal volatile bool IncludeThumbnail;
    // Every entrance picture, for the phones watching live. Raised on the camera thread.
    internal event Action<int, byte[]>? EntrancePicture;
    internal System.Windows.Media.ImageSource? CurrentPreview => Preview.Source;

    public CameraView()
    {
        InitializeComponent();
        Host.Text = Environment.GetEnvironmentVariable("VIGIA_CAMERA_IP") ?? "";
        refresh.Tick += (_, _) => ShowLatest();
        ArrivalsList.ItemsSource = log.Items;
        ShowArrivals();
    }

    internal void Restore(CameraSettings? settings, bool preferGrid)
    {
        PreferGrid = preferGrid;
        if (settings is null) return;
        activeSettings = settings;
        Host.Text = settings.Host;
        Port.Text = settings.Port;
        Channel.Text = settings.Channel;
        Login.Text = settings.Login;
        Secret.Password = settings.Password;
        zone = settings.Zone;
        line = settings.Line is { Valid: true } ? settings.Line : null;
        ShowSelectedZone();
    }

    internal int? EntranceChannel => int.TryParse(activeSettings?.Channel, out int entrance) ? entrance : null;

    internal LiveCamera[] AvailableCameras()
    {
        if (EntranceChannel is not { } entrance) return [];
        var cameras = HouseCameras.Select((name, index) => new LiveCamera(index + 1, name)).ToList();
        if (entrance > HouseCameras.Length) cameras.Insert(0, new LiveCamera(entrance, "Entrada da loja"));
        return [.. cameras];
    }

    // Only while the recorder answers, so another camera never competes with the entrance for the connection.
    internal string? PhoneEndpoint(int channel) => hasVideo && activeSettings is { } camera
        ? CameraFeed.PreviewEndpoint(camera.Host, camera.Port, channel.ToString(), camera.Login, camera.Password) : null;

    internal void Resume() => Connect_Click(this, new RoutedEventArgs());

    private void Expand_Click(object sender, RoutedEventArgs e) => ExpandRequested?.Invoke();
    private void TestNotice_Click(object sender, RoutedEventArgs e) => TestRequested?.Invoke(sender, e);

    internal void SetGallery(bool enabled)
    {
        if (gallery == enabled)
        {
            if (enabled && activeSettings is { } current && int.TryParse(current.Channel, out int currentEntrance))
                StartGrid(currentEntrance);
            return;
        }
        gallery = enabled;
        UpdatePreviewLayout();
        GalleryTestButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (enabled && activeSettings is { } camera && int.TryParse(camera.Channel, out int entrance))
            StartGrid(entrance);
        else if (!enabled)
            ShowEntrancePreview();
    }

    private void PickChannel_Click(object sender, RoutedEventArgs e)
    {
        if (activeSettings is not CameraSettings camera || !int.TryParse(camera.Channel, out int entrance)) return;
        CameraOptions.Children.Clear();
        AddOption("Grade 2×2", showGrid && focusedGridChannel is null, () => StartGrid(entrance));
        for (int channel = 1; channel <= HouseCameras.Length; channel++)
        {
            int selected = channel;
            bool current = showGrid ? focusedGridChannel == channel :
                channel == entrance ? !ViewingOther : otherRequests.Length == 1 && otherRequests[0].Channel == channel;
            AddOption($"CAM {channel} · {HouseCameras[channel - 1]}", current, () =>
            {
                if (selected == entrance && !showGrid) ShowEntrancePreview();
                else StartOtherPreview(selected);
            });
        }
        if (entrance < 1 || entrance > HouseCameras.Length)
            AddOption($"Entrada da loja · CAM {entrance}", !ViewingOther, ShowEntrancePreview);
        CameraMenu.IsOpen = true;
        if (CameraOptions.Children[0] is Button first) first.Focus();

        void AddOption(string label, bool selected, Action action)
        {
            var option = new Button { Content = label, Style = (Style)FindResource("CameraOptionButton") };
            if (selected)
            {
                option.Background = (Brush)FindResource("SurfaceRaised");
                option.Foreground = (Brush)FindResource("AccentSoft");
            }
            option.Click += (_, _) =>
            {
                CameraMenu.IsOpen = false;
                action();
                ChannelPicker.Focus();
            };
            CameraOptions.Children.Add(option);
        }
    }

    private void CameraMenu_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CameraMenu.IsOpen = false;
        ChannelPicker.Focus();
        e.Handled = true;
    }

    private void StartOtherPreview(int channel)
    {
        if (!Connected || (!showGrid && otherRequests.Length == 1 && otherRequests[0].Channel == channel)) return;
        if (showGrid && channel >= 1 && channel <= HouseCameras.Length)
        {
            SetGridFocus(channel);
            return;
        }
        StopOtherPreview();
        SetGridPreference(false);
        if (PreviewSurface.IsMouseCaptured) PreviewSurface.ReleaseMouseCapture();
        OtherPreview.Visibility = Visibility.Visible;
        SetLineEditing(false);
        ChannelPicker.Content = $"CAM {channel} ▾";
        StartPreviews([new PreviewRequest(channel, OtherImage, OtherStatus)]);
    }

    private void ShowEntrancePreview()
    {
        StopOtherPreview();
        SetGridPreference(false);
        UpdateZoneVisibility(hasVideo);
    }

    private void SetGridPreference(bool enabled)
    {
        if (PreferGrid == enabled) return;
        PreferGrid = enabled;
        GridPreferenceChanged?.Invoke();
    }

    private void StartGrid(int entrance)
    {
        if (!Connected) return;
        if (showGrid)
        {
            SetGridFocus(null);
            return;
        }
        StopOtherPreview();
        if (PreviewSurface.IsMouseCaptured) PreviewSurface.ReleaseMouseCapture();
        showGrid = true;
        GridPreview.Visibility = Visibility.Visible;

        var feeds = new List<PreviewRequest>(HouseCameras.Length);
        for (int channel = 1; channel <= HouseCameras.Length; channel++)
        {
            var image = new Image { Stretch = Stretch.Uniform };
            var status = new TextBlock
            {
                Foreground = (Brush)FindResource("Muted"), TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            var label = new Border
            {
                Background = FrozenBrush(26, 28, 33), CornerRadius = new CornerRadius(8),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(6), Padding = new Thickness(7, 3, 7, 3),
                Child = new TextBlock { Text = $"CAM {channel} · {HouseCameras[channel - 1]}", FontWeight = FontWeights.SemiBold }
            };
            label.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = PreviewTools });
            var tile = new Grid { ClipToBounds = true, Background = Brushes.Transparent };
            tile.Children.Add(image);
            tile.Children.Add(status);
            tile.Children.Add(label);
            var tileButton = new Button
            {
                Content = tile, Style = (Style)FindResource("CameraTileButton"), Tag = channel
            };
            int selected = channel;
            tileButton.Click += (_, _) => SetGridFocus(focusedGridChannel == selected ? null : selected);
            CameraTiles.Children.Add(tileButton);

            if (channel == entrance)
            {
                image.SetBinding(Image.SourceProperty, new System.Windows.Data.Binding(nameof(Image.Source)) { Source = Preview });
                status.Text = "Aguardando a entrada da loja…";
                var style = new Style(typeof(TextBlock));
                style.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
                var noImage = new DataTrigger
                {
                    Binding = new System.Windows.Data.Binding(nameof(Image.Source)) { Source = Preview },
                    Value = null
                };
                noImage.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
                style.Triggers.Add(noImage);
                status.Style = style;
            }
            else
                feeds.Add(new PreviewRequest(channel, image, status));
        }
        StartPreviews(feeds.ToArray());
        SetGridFocus(null);
    }

    private void SetGridFocus(int? channel)
    {
        focusedGridChannel = channel;
        int dimension = channel.HasValue ? 1 : 2;
        CameraTiles.Rows = CameraTiles.Columns = dimension;
        UpdateGridMargin();
        foreach (Button tile in CameraTiles.Children)
        {
            int tileChannel = (int)tile.Tag;
            bool visible = !channel.HasValue || channel == tileChannel;
            tile.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            string label = channel.HasValue ? "Voltar à grade das quatro câmeras" : $"Abrir CAM {tileChannel}";
            tile.ToolTip = label;
            AutomationProperties.SetName(tile, label);
        }
        foreach (var request in otherRequests)
            request.Visible = !channel.HasValue || request.Channel == channel;
        ChannelPicker.Content = channel.HasValue ? $"CAM {channel} ▾" : "Grade 2×2 ▾";
        SetGridPreference(!channel.HasValue);
        ChannelPicker.Focus();
    }

    private void StartPreviews(PreviewRequest[] requests)
    {
        var previous = otherTask;
        otherRequests = requests;
        var tasks = new List<Task>(requests.Length);
        foreach (var request in requests)
        {
            request.Status.Text = $"Conectando à CAM {request.Channel}…";

            tasks.Add(RunOtherPreview(request, previous));
        }
        otherTask = Task.WhenAll(tasks);
    }

    private async Task RunOtherPreview(PreviewRequest request, Task previous)
    {
        using var cancellation = request.Cancellation;
        var token = cancellation.Token;
        await previous;
        bool quickStart = true;
        try
        {
            while (!token.IsCancellationRequested)
            {
                // Only open auxiliary channels after the main stream confirms the recorder.
                if (!hasVideo || activeSettings is not { } camera)
                {
                    await Task.Delay(500, token);
                    continue;
                }
                var endpoint = CameraFeed.PreviewEndpoint(camera.Host, camera.Port, request.Channel.ToString(), camera.Login, camera.Password);
                bool received = false;
                try
                {
                    if (endpoint is not null)
                        received = await Task.Run(() => CameraFeed.RunPreview(endpoint, quickStart, () => request.Visible,
                            jpeg => Interlocked.Exchange(ref request.Latest, jpeg), token));
                }
                catch (Exception ex) when (ex is OpenCvSharp.OpenCVException or InvalidOperationException
                    or DllNotFoundException or BadImageFormatException or TypeInitializationException)
                {
                    System.Diagnostics.Debug.WriteLine($"Prévia da CAM {request.Channel}: {ex.GetType().Name}");
                }
                if (token.IsCancellationRequested) break;
                if (quickStart && !received)
                {
                    quickStart = false;
                    continue;
                }
                quickStart = true;
                Interlocked.Exchange(ref request.Latest, null);
                request.Image.Source = null;
                request.Status.Text = $"Sem imagem na CAM {request.Channel}. Tentando novamente…";
                await Task.Delay(TimeSpan.FromSeconds(3), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void StopOtherPreview()
    {
        foreach (var request in otherRequests)
            request.Cancellation.Cancel();
        otherRequests = [];
        focusedGridChannel = null;
        showGrid = false;
        GridPreview.Visibility = Visibility.Collapsed;
        CameraTiles.Children.Clear();
        OtherPreview.Visibility = Visibility.Collapsed;
        OtherImage.Source = null;
        ChannelPicker.Content = "Câmeras ▾";
    }

    private sealed class PreviewRequest(int channel, Image image, TextBlock status)
    {
        public int Channel { get; } = channel;
        public Image Image { get; } = image;
        public TextBlock Status { get; } = status;
        public CancellationTokenSource Cancellation { get; } = new();
        public volatile bool Visible = true;
        public byte[]? Latest;
    }

    internal void SetExpanded(bool enabled)
    {
        previewExpanded = enabled;
        UpdatePreviewLayout();
        ExpandIcon.Data = Geometry.Parse(enabled
            ? "M0,6 H6 V0 M10,0 V6 H16 M16,10 H10 V16 M6,16 V10 H0"
            : "M0,6 V0 H6 M10,0 H16 V6 M16,10 V16 H10 M6,16 H0 V10");
        ExpandButton.ToolTip = enabled ? "Restaurar visualização (Esc)" : "Expandir câmera na janela (F11)";
        AutomationProperties.SetName(ExpandButton, enabled ? "Restaurar visualização" : "Expandir câmera");
        ExpandButton.Focus();
    }

    private void UpdatePreviewLayout()
    {
        bool largePreview = previewExpanded || gallery || compactDisplay;
        if (PreviewSurface.IsMouseCaptured) PreviewSurface.ReleaseMouseCapture();
        if (largePreview && ExpandedPreviewSlot.Child is null)
        {
            InlinePreviewSlot.Child = null;
            ExpandedPreviewSlot.Child = PreviewHost;
        }
        else if (!largePreview && InlinePreviewSlot.Child is null)
        {
            ExpandedPreviewSlot.Child = null;
            InlinePreviewSlot.Child = PreviewHost;
        }

        NormalLayout.Visibility = largePreview ? Visibility.Collapsed : Visibility.Visible;
        ExpandedPreviewSlot.Visibility = largePreview ? Visibility.Visible : Visibility.Collapsed;
        if (largePreview) SetLineEditing(false);
        UpdateZoneVisibility(hasVideo);
        ArrangePage(ActualWidth, ActualHeight);
    }

    internal void SetCompactDisplay(bool enabled)
    {
        if (compactDisplay == enabled) return;
        compactDisplay = enabled;
        if (enabled) CameraMenu.IsOpen = false;
        PreviewTools.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        UpdateGridMargin();
        UpdatePreviewLayout();
    }

    private void UpdateGridMargin() =>
        CameraTiles.Margin = focusedGridChannel.HasValue ? new Thickness(0)
            : new Thickness(6, compactDisplay ? 6 : 56, 6, 6);

    private void CameraView_SizeChanged(object sender, SizeChangedEventArgs e) => ArrangePage(e.NewSize.Width, e.NewSize.Height);

    // Wide windows give the video all the height; small ones stack the arrivals below it and scroll.
    private void ArrangePage(double width, double height)
    {
        bool largePreview = previewExpanded || gallery || compactDisplay;
        stacked = width < 820 || height < 440;
        bool small = width < 560 || height < 440;
        double margin = small ? 12 : 24;
        RoundPreview();
        if (largePreview) return;

        NormalLayout.VerticalScrollBarVisibility = stacked ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        VideoRow.Height = stacked ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        ArrivalsColumn.Width = new GridLength(stacked ? 0 : Math.Clamp(width * .27, 264, 360));
        Grid.SetColumn(ArrivalsPanel, stacked ? 0 : 1);
        Grid.SetRow(ArrivalsPanel, stacked ? 4 : 0);
        Grid.SetRowSpan(ArrivalsPanel, stacked ? 1 : 4);
        ArrivalsPanel.Margin = stacked ? new Thickness(0, 16, 0, 0) : new Thickness(20, 0, 0, 0);
        ArrivalsList.MaxHeight = stacked ? 420 : double.PositiveInfinity;
        PageContent.Margin = new Thickness(margin, small ? 10 : 20, margin, margin);
        PageHeader.Margin = new Thickness(0, 0, 0, small ? 8 : 16);
        PageTitle.FontSize = small ? 20 : 28;
        ConfigureButton.Content = small ? "Câmera" : "Configurar câmera";
        EditLineButton.Content = small ? "Ajustar linha" : "Ajustar linha da porta";
        EmptyIcon.Visibility = small ? Visibility.Collapsed : Visibility.Visible;
        FitVideo(width - 2 * margin, height - (small ? 80 : 160));
    }

    private void VideoArea_SizeChanged(object sender, SizeChangedEventArgs e) => FitVideo(e.NewSize.Width, e.NewSize.Height);

    // The frame takes the camera's own proportions, and the hours chart uses the height that is left.
    private void FitVideo(double width, double height)
    {
        if (!stacked) (width, height) = (VideoArea.ActualWidth, VideoArea.ActualHeight);
        if (width <= 0 || height <= 0) return;
        const double chart = 156;
        double natural = width * PreviewSurface.Height / PreviewSurface.Width;
        bool showHours = stacked || height - chart >= 200;
        InlinePreviewSlot.Height = Math.Max(150, Math.Min(natural, stacked || !showHours ? height : height - chart));
        HoursCard.Visibility = showHours ? Visibility.Visible : Visibility.Collapsed;
        HoursCard.Height = stacked ? 170 : double.NaN;
    }

    private void PreviewHost_SizeChanged(object sender, SizeChangedEventArgs e) => RoundPreview();

    private void RoundPreview()
    {
        double radius = previewExpanded || gallery || compactDisplay ? 0 : 16;
        PreviewHost.Clip = new RectangleGeometry(new Rect(PreviewHost.RenderSize), radius, radius);
        ArrivalGlow.CornerRadius = new CornerRadius(radius);
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (session is not null) return;
        bool retry = activeSettings is not null && Host.Text.Trim() == activeSettings.Host &&
            Port.Text.Trim() == activeSettings.Port && Channel.Text.Trim() == activeSettings.Channel &&
            Login.Text.Trim() == activeSettings.Login && Secret.Password == activeSettings.Password;

        var endpoint = CameraFeed.LocalEndpoint(Host.Text, Port.Text, Channel.Text, Login.Text, Secret.Password);
        if (endpoint is null)
        {
            CameraStatus.Text = "Confira o IP local, a porta, o canal, o usuário e a senha do DVR.";
            ConnectionPanel.Visibility = Visibility.Visible;
            return;
        }

        if (activeSettings is not null && (Host.Text.Trim() != activeSettings.Host ||
            Port.Text.Trim() != activeSettings.Port || Channel.Text.Trim() != activeSettings.Channel))
        {
            zone = null;
            line = null;
            ShowSelectedZone();
        }
        activeSettings = new CameraSettings(Host.Text.Trim(), Port.Text.Trim(), Channel.Text.Trim(),
            Login.Text.Trim(), Secret.Password, zone, line, retry ? activeSettings?.RecorderId : null);
        Secret.Clear();
        using var current = new CancellationTokenSource();
        session = current;
        SetConnectionControls(true);
        if ((PreferGrid || gallery) && int.TryParse(activeSettings.Channel, out int entrance))
            StartGrid(entrance);
        ConnectionPanel.Visibility = Visibility.Collapsed;
        RenderSignal("Conectando", "Conectando à câmera", "Aguardando resposta do gravador.", live: false);
        CameraStatus.Text = "Abrindo o vídeo na rede local…";
        refresh.Start();
        try
        {
            long nextSearch = 0;
            int failures = 0;
            int port = int.Parse(activeSettings.Port);
            while (!current.IsCancellationRequested)
            {
                int frames = 0;
                var camera = activeSettings;
                var id = await RecorderLocator.Identify(camera.Host, port, current.Token);
                string? target = camera.Host;
                if (camera.RecorderId is { } expected && id != expected)
                {
                    target = null;
                    CameraStatus.Text = "Procurando o gravador na rede local…";
                    if (Environment.TickCount64 >= nextSearch)
                    {
                        target = await RecorderLocator.Nearby(camera.Host, port, expected, current.Token);
                        nextSearch = Environment.TickCount64 + 60000;
                    }
                }
                current.Token.ThrowIfCancellationRequested();
                if (target != null)
                {
                    var candidate = camera with { Host = target, RecorderId = camera.RecorderId ?? id };
                    endpoint = CameraFeed.LocalEndpoint(target, camera.Port, camera.Channel, camera.Login, camera.Password);
                    try
                    {
                        await Task.Run(() => CameraFeed.Run(endpoint!, () => Volatile.Read(ref line), () => IncludeThumbnail, frame =>
                        {
                            if (frames++ == 0)
                            {
                                Dispatcher.Invoke(() =>
                                {
                                    if (current.IsCancellationRequested) return;
                                    activeSettings = candidate with { Line = line };
                                    Host.Text = candidate.Host;
                                    if (camera.Host != candidate.Host && ViewingOther)
                                    {
                                        bool grid = showGrid;
                                        var focus = focusedGridChannel;
                                        int channel = grid ? 0 : otherRequests[0].Channel;
                                        StopOtherPreview();
                                        if (grid)
                                        {
                                            StartGrid(int.Parse(candidate.Channel));
                                            SetGridFocus(focus);
                                        }
                                        else StartOtherPreview(channel);
                                    }
                                });
                            }
                            Interlocked.Exchange(ref latest, frame);
                            EntrancePicture?.Invoke(int.Parse(candidate.Channel), frame.Jpeg);
                        }, arrivals.Enqueue, current.Token), current.Token);
                    }
                    catch (Exception ex) when (ex is OpenCvSharp.OpenCVException or IOException or InvalidOperationException)
                    {
                        System.Diagnostics.Debug.WriteLine($"Falha de vídeo: {ex.GetType().Name}");
                    }
                }
                ShowLatest(updateConnection: false);
                retry |= frames > 0;
                if (!retry || current.IsCancellationRequested) break;
                hasVideo = false;
                Preview.Source = null;
                RenderSignal("Reconectando", "Tentando reconectar", "O vídeo voltará quando o gravador responder.", live: false);

                if (frames > 0) { failures = 0; nextSearch = 0; }
                int seconds = Math.Min(30, 2 << Math.Min(failures++, 4));
                CameraStatus.Text = target is null ? "Gravador não localizado. Busca automática ativa."
                    : $"Vídeo interrompido. Nova tentativa em {seconds} s.";
                await Task.Delay(TimeSpan.FromSeconds(seconds), current.Token);
            }
            CameraStatus.Text = current.IsCancellationRequested ? "Câmera desconectada."
                : "Vídeo indisponível. Confira a rede, o canal e as credenciais do DVR.";
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            CameraStatus.Text = "Câmera desconectada.";
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            CameraStatus.Text = "O componente de vídeo não pôde iniciar neste Windows.";
        }
        catch (Exception)
        {
            CameraStatus.Text = "Não foi possível iniciar o vídeo ou a detecção. Tente conectar novamente.";
        }
        finally
        {
            StopOtherPreview();
            ShowLatest(updateConnection: false);
            refresh.Stop();
            Interlocked.Exchange(ref latest, null);
            Preview.Source = null;
            hasVideo = false;
            dragStart = null;
            if (PreviewSurface.IsMouseCaptured) PreviewSurface.ReleaseMouseCapture();
            Secret.Password = activeSettings.Password;
            session = null;
            SetConnectionControls(false);
            RenderSignal("Sem sinal", "Câmera desconectada", "Conecte o gravador para ver a entrada da loja.", live: false);
            if (!current.IsCancellationRequested) ConnectionPanel.Visibility = Visibility.Visible;
        }
    }

    public void Stop() => session?.Cancel();

    private void Configure_Click(object sender, RoutedEventArgs e)
    {
        if (gallery) MonitorRequested?.Invoke();
        if (previewExpanded) ExpandRequested?.Invoke();
        bool opening = ConnectionPanel.Visibility != Visibility.Visible;
        ConnectionPanel.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        if (opening && !Connected) Host.Focus();
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        CameraStatus.Text = "Desconectando…";
        Stop();
    }

    private void SetConnectionControls(bool active)
    {
        ChannelPicker.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (!active) CameraMenu.IsOpen = false;
        ConnectionFields.IsEnabled = !active;
        ConnectButton.IsEnabled = !active;
        StopButton.IsEnabled = active;
        StopButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        EmptyConnect.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
    }

    private static Brush FrozenBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private void RenderSignal(string signal, string title, string description, bool live)
    {
        SignalLabel.Text = signal;
        SignalDot.Fill = (Brush)FindResource(live ? "Live" : "Muted");
        if (!live) PeopleLabel.Text = "";
        PreviewEmpty.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        UpdateZoneVisibility(live);
        if (!live)
        {
            EmptyTitle.Text = title;
            EmptyDescription.Text = description;
        }
    }

    private void UpdateZoneVisibility(bool live)
    {
        bool plain = live && !previewExpanded && !gallery && !compactDisplay;
        ZoneLayer.Visibility = plain ? Visibility.Visible : Visibility.Collapsed;
        PreviewSurface.Cursor = plain && editingLine ? Cursors.Cross : Cursors.Arrow;
        EditLineButton.IsEnabled = live;
        EditLineButton.Visibility = editingLine || line is null ? Visibility.Collapsed : Visibility.Visible;
        // Without a line there are no arrivals, so the video itself asks for it.
        LineBanner.Visibility = plain && !ViewingOther && (editingLine || line is null) ? Visibility.Visible : Visibility.Collapsed;
        LineHint.Text = !editingLine ? "Falta marcar a porta. Sem ela, o Vigia não avisa quando alguém chega."
            : line is null ? "Arraste no chão, de um lado ao outro da porta."
            : "Arraste no chão, de um lado ao outro da porta. A seta deve apontar para dentro da loja.";
        ReverseButton.Visibility = editingLine && line is not null ? Visibility.Visible : Visibility.Collapsed;
        LineBannerButton.Content = editingLine ? "Concluir" : "Marcar porta";
    }

    private void SetLineEditing(bool enabled)
    {
        editingLine = enabled;
        UpdateZoneVisibility(hasVideo);
    }

    private void EditLine_Click(object sender, RoutedEventArgs e)
    {
        ShowEntrancePreview();
        SetLineEditing(!editingLine);
        InlinePreviewSlot.BringIntoView();
    }

    private void ShowArrivals()
    {
        EventCount.Text = log.Total.ToString();
        EventStatus.Text = log.Items.Count == 0 ? "Ninguém entrou ainda" : $"Última às {log.Items[0].Clock}";
        ArrivalsEmpty.Visibility = log.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowHours();
    }

    private void ShowHours()
    {
        var counts = new int[24];
        foreach (var item in log.Items) counts[item.Time.LocalDateTime.Hour] += item.People;
        int peak = counts.Max(), best = Array.IndexOf(counts, peak);
        int first = Math.Min(8, peak == 0 ? 8 : Array.FindIndex(counts, count => count > 0));
        int last = Math.Max(18, Array.FindLastIndex(counts, count => count > 0));
        HourBars.Children.Clear();
        HourBars.Columns = last - first + 1;
        for (int hour = first; hour <= last; hour++)
        {
            int count = counts[hour];
            string people = count == 1 ? "1 pessoa" : $"{count} pessoas";
            var column = new Grid { Background = Brushes.Transparent, ToolTip = $"Das {hour}h às {hour + 1}h: {people}" };
            ToolTipService.SetInitialShowDelay(column, 0);
            AutomationProperties.SetName(column, $"{hour} horas: {people}");
            column.RowDefinitions.Add(new RowDefinition());
            column.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            // Star rows keep the bars in proportion at any height; the top 20 px hold the peak's label.
            var plot = new Grid { Margin = new Thickness(0, 20, 0, 0) };
            plot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(peak - count, GridUnitType.Star) });
            plot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(count, GridUnitType.Star) });
            if (count > 0)
            {
                var bar = new Border { Background = (Brush)FindResource("AccentSoft"), CornerRadius = new CornerRadius(4, 4, 0, 0), MaxWidth = 24, Margin = new Thickness(3, 0, 3, 0) };
                bar.HorizontalAlignment = HorizontalAlignment.Stretch;
                Grid.SetRow(bar, 1);
                plot.Children.Add(bar);
                if (hour == best)
                {
                    var value = new TextBlock { Text = count.ToString(), FontSize = 12, FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -18, 0, 0) };
                    Grid.SetRow(value, 1);
                    plot.Children.Add(value);
                }
            }
            var axis = new Border { BorderBrush = (Brush)FindResource("Hairline"), BorderThickness = new Thickness(0, 1, 0, 0),
                Child = new TextBlock { Text = $"{hour}h", FontSize = 12, Foreground = (Brush)FindResource("Muted"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) } };
            Grid.SetRow(axis, 1);
            column.Children.Add(plot);
            column.Children.Add(axis);
            HourBars.Children.Add(column);
        }
    }

    private void ShowLatest(bool updateConnection = true)
    {
        while (arrivals.TryDequeue(out var entry))
        {
            log.Record(entry);
            ShowArrivals();
            if (!entry.Final)
                ArrivalGlow.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromSeconds(3.5))
                    { BeginTime = TimeSpan.FromSeconds(1) });
            Arrival?.Invoke(entry);
        }
        if (log.StartNewDay()) ShowArrivals();
        if (updateConnection)
        {
            foreach (var request in otherRequests)
            {
                if (Interlocked.Exchange(ref request.Latest, null) is not byte[] secondaryJpeg) continue;
                using var secondaryBuffer = new MemoryStream(secondaryJpeg, writable: false);
                request.Image.Source = BitmapFrame.Create(secondaryBuffer, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                request.Status.Text = "";
            }
        }
        var frame = Interlocked.Exchange(ref latest, null);
        if (frame is null) return;

        if (updateConnection)
        {
            using var buffer = new MemoryStream(frame.Jpeg, writable: false);
            var image = BitmapFrame.Create(buffer, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            if (PreviewSurface.Width != image.PixelWidth || PreviewSurface.Height != image.PixelHeight)
            {
                PreviewSurface.Width = image.PixelWidth;
                PreviewSurface.Height = image.PixelHeight;
                ArrangePage(ActualWidth, ActualHeight);
                if (dragStart is null) ShowSelectedZone();
            }
            Preview.Source = image;
            if (!hasVideo)
            {
                hasVideo = true;
                RenderSignal("Ao vivo", "", "", live: true);
                if (activeSettings is not null) SettingsChanged?.Invoke(activeSettings);
            }
            hasVideo = true;
            if (session?.IsCancellationRequested == false)
            {
                PeopleLabel.Text = frame.Calibrating || line is null ? ""
                    : frame.People switch { 0 => "Ninguém na porta", 1 => "1 pessoa na porta", _ => $"{frame.People} pessoas na porta" };
                CameraStatus.Text = frame.Calibrating ? "Preparando a detecção. Leva poucos segundos."
                    : line is null ? "Marque a porta para começar a receber avisos." : "Avisos ligados para quem entrar pela porta.";
            }
        }
    }

    private void Zone_Down(object sender, MouseButtonEventArgs e)
    {
        if (!editingLine || previewExpanded || gallery || compactDisplay || ViewingOther || !hasVideo || !PreviewSurface.CaptureMouse()) return;
        dragStart = e.GetPosition(PreviewSurface);
        RenderLine(dragStart.Value, dragStart.Value, false);
    }

    private void Zone_Move(object sender, MouseEventArgs e)
    {
        if (dragStart is Point start)
            RenderLine(start, ClampToPreview(e.GetPosition(PreviewSurface)), false);
    }

    private void Zone_Up(object sender, MouseButtonEventArgs e)
    {
        if (dragStart is not Point start) return;
        var end = ClampToPreview(e.GetPosition(PreviewSurface));
        var selected = new EntryLine(start.X / PreviewSurface.Width, start.Y / PreviewSurface.Height,
            end.X / PreviewSurface.Width, end.Y / PreviewSurface.Height);
        if (selected.Valid)
        {
            Volatile.Write(ref line, selected);
            SaveLine();
        }
        dragStart = null;
        PreviewSurface.ReleaseMouseCapture();
        ShowSelectedZone();
    }

    private void Zone_LostCapture(object sender, MouseEventArgs e)
    {
        dragStart = null;
        ShowSelectedZone();
    }

    private void SaveLine()
    {
        if (activeSettings is null) return;
        activeSettings = activeSettings with { Line = line };
        SettingsChanged?.Invoke(activeSettings);
    }

    private void Reverse_Click(object sender, RoutedEventArgs e)
    {
        if (line is null) return;
        Volatile.Write(ref line, line with { Reverse = !line.Reverse });
        SaveLine(); ShowSelectedZone();
    }

    private void ShowSelectedZone()
    {
        UpdateZoneVisibility(hasVideo);
        if (line is EntryLine selected)
            RenderLine(new Point(selected.X1*PreviewSurface.Width, selected.Y1*PreviewSurface.Height),
                new Point(selected.X2*PreviewSurface.Width, selected.Y2*PreviewSurface.Height), selected.Reverse);
        else { EntryStrip.Visibility = ZoneOutline.Visibility = DirectionArrow.Visibility = Visibility.Collapsed; }
    }

    private Point ClampToPreview(Point point) => new(Math.Clamp(point.X, 0, PreviewSurface.Width),
        Math.Clamp(point.Y, 0, PreviewSurface.Height));

    private void RenderLine(Point start, Point end, bool reverse)
    {
        ZoneOutline.X1 = start.X; ZoneOutline.Y1 = start.Y;
        ZoneOutline.X2 = end.X; ZoneOutline.Y2 = end.Y;
        ZoneOutline.Visibility = Visibility.Visible;
        // Normal in normalized coordinates, transformed back to the preview.
        double dx = (end.X-start.X)/PreviewSurface.Width, dy = (end.Y-start.Y)/PreviewSurface.Height;
        double length = double.Hypot(dx, dy);
        if (length < .05) { EntryStrip.Visibility = DirectionArrow.Visibility = Visibility.Collapsed; return; }
        double sign = reverse ? -1 : 1;
        var center = new Point((start.X+end.X)/2, (start.Y+end.Y)/2);
        var selected = new EntryLine(start.X / PreviewSurface.Width, start.Y / PreviewSurface.Height,
            end.X / PreviewSurface.Width, end.Y / PreviewSurface.Height, reverse);
        var depth = new Vector(-dy / length * sign * PreviewSurface.Width * selected.InsideDepth,
            dx / length * sign * PreviewSurface.Height * selected.InsideDepth);
        EntryStrip.Points = new PointCollection { start, end, end + depth, start + depth };
        EntryStrip.Visibility = Visibility.Visible;
        var tip = center + depth * .84;
        var wing = new Vector(-depth.Y, depth.X) * .24;
        DirectionArrow.Points = new PointCollection { center, tip, tip - depth * .3 + wing, tip, tip - depth * .3 - wing };
        DirectionArrow.Visibility = Visibility.Visible;
    }
}
