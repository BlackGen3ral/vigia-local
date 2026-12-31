using System.Net.Http;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Vigia;

public partial class MainWindow : Window
{
    private readonly Forms.NotifyIcon tray;
    private readonly System.Drawing.Icon? trayIcon;
    private readonly DispatcherTimer heartbeat = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromMinutes(30) };
    private readonly DispatcherTimer layoutSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private LocalSettings settings = LocalSettings.Load();
    private bool quitting;
    private bool cloudBusy;
    private bool updateBusy;
    private ArrivalNotice? arrivalNotice;
    private readonly ArrivalAudio arrivalAudio = new();
    private string? preparedUpdate;
    private bool compactNavigation;
    private bool compactCameraWindow;
    private int activePage;
    private bool cameraExpanded;
    private bool maximizedBeforeMinimize;
    private bool cornerPlacementPending;
    private bool updatingPositionControls;
    private int announcedPeople;
    internal static bool Quiet; // Screen tests must not sound or pop up like a real arrival.
    private bool IsWindowPinned => settings.PinnedCorner != WindowCorner.None;

    public MainWindow()
    {
        InitializeComponent();
        ShowPage(settings.Window?.CameraGrid == true ? 3 : 0);
        RestoreWindowLayout();
        CornerSelector.SelectedIndex = (int)settings.PinnedCorner;
        Topmost = IsWindowPinned;
        layoutSaveTimer.Tick += (_, _) => SaveWindowLayout();
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized)
                maximizedBeforeMinimize = WindowState == WindowState.Maximized;
            QueueWindowLayoutSave();
            QueueCornerPlacement();
        };
        LocationChanged += (_, _) => QueueCornerPlacement();
        IsVisibleChanged += (_, _) => QueueCornerPlacement();
        VersionLabel.Text = "Versão " + typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        if (Environment.ProcessPath is string path)
            trayIcon = System.Drawing.Icon.ExtractAssociatedIcon(path);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Abrir Vigia Local", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        menu.Items.Add("Posição da janela", null, (_, _) => Dispatcher.Invoke(() =>
        {
            ShowFromTray();
            ShowPage(2);
            SettingsPage.ScrollToTop();
            CornerSelector.Focus();
        }));
        menu.Items.Add("Testar notificação do Vigia", null, (_, _) => Dispatcher.Invoke(TestLocalNotice));
        menu.Items.Add("Encerrar", null, (_, _) => Dispatcher.Invoke(Quit));
        tray = new Forms.NotifyIcon { Icon = trayIcon ?? System.Drawing.SystemIcons.Information, Text = "Vigia Local", ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowFromTray);
        Camera.Restore(settings.Camera, settings.Window?.CameraGrid == true);
        Camera.ExpandRequested += ToggleCameraExpanded;
        Camera.GridPreferenceChanged += QueueWindowLayoutSave;
        Camera.MonitorRequested += () => ShowPage(0);
        Camera.TestRequested += TestBoth_Click;
        Camera.IncludeThumbnail = settings.IncludeThumbnail;
        IncludeThumbnail.IsChecked = settings.IncludeThumbnail;
        Camera.SettingsChanged += value =>
        {
            bool sameCamera = settings.Camera?.Channel == value.Channel;
            settings = settings with { Camera = value };
            Save();
            if (!sameCamera || live is null) UpdateLiveShare();
        };
        Camera.Arrival += async entry =>
        {
            // The first person is announced at once; a group is announced again only if it grew.
            if (!entry.Final || entry.People > announcedPeople)
            {
                announcedPeople = entry.People;
                string title = entry.People == 1 ? "Uma pessoa chegou" : $"{entry.People} pessoas chegaram";
                ShowArrivalNotice(title, entry.Time, ArrivalNotice.DecodePhoto(entry.Photo), entry.People);
            }
            if (!entry.Final || settings.Writer is null) return;
            try { await CloudRelay.Arrival(settings.Writer, entry); }
            catch { CloudStatus.Text = "Aviso local. Não foi possível encaminhar ao celular."; }
        };
        using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            StartWithWindows.IsChecked = run?.GetValue("VigiaLocal") is string;
        Camera.EntrancePicture += (channel, jpeg) => live?.Offer(channel, jpeg);
        UpdateLinkedState();
        PrepareSafety();
        Camera.History.Changed += () => { if (activePage == 4) ShowHistory(historyDays); };
        heartbeat.Tick += async (_, _) => { WatchEntrance(); await Ping(); };
        updateTimer.Tick += async (_, _) => await CheckUpdate(false);
        heartbeat.Start();
        updateTimer.Start();
        Loaded += async (_, _) =>
        {
            if (settings.Camera is not null) Camera.Resume();
            var enroll = Environment.GetEnvironmentVariable("VIGIA_ENROLL_ONCE");
            Environment.SetEnvironmentVariable("VIGIA_ENROLL_ONCE", null);
            if (settings.Writer is null && !string.IsNullOrEmpty(enroll)) await Activate(enroll);
            await CheckUpdate(false);
        };
    }

    private void TestLocalNotice_Click(object sender, RoutedEventArgs e) => TestLocalNotice();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowPresentation.ApplyDarkFrame(this);
        ((HwndSource)PresentationSource.FromVisual(this)).AddHook(WindowMessage);
        QueueCornerPlacement();
    }

    private nint WindowMessage(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int systemCommand = 0x0112, displayChange = 0x007E, settingChange = 0x001A, dpiChanged = 0x02E0;
        const int move = 0xF010, maximize = 0xF030;
        if (IsWindowPinned && message == systemCommand && (wParam.ToInt64() & 0xFFF0) is move or maximize)
            handled = true;
        if (message is displayChange or settingChange or dpiChanged)
        {
            QueueCornerPlacement();
            if (activePage == 2) Dispatcher.BeginInvoke(RefreshMonitors, DispatcherPriority.Background);
        }
        return 0;
    }

    private void QueueCornerPlacement()
    {
        if (!IsWindowPinned || cornerPlacementPending) return;
        cornerPlacementPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            cornerPlacementPending = false;
            if (!IsWindowPinned || !IsVisible || WindowState == WindowState.Minimized) return;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            WindowPresentation.PlaceInCorner(this, settings.PinnedCorner, settings.PinnedMonitor);
        }, DispatcherPriority.Loaded);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.IsRepeat || (e.Key != Key.F11 && !(e.Key == Key.Escape && cameraExpanded))) return;
        if (Camera.Visibility != Visibility.Visible) return;
        ToggleCameraExpanded();
        e.Handled = true;
    }

    private void ToggleCameraExpanded() => SetCameraExpanded(!cameraExpanded);

    private void SetCameraExpanded(bool expanded)
    {
        if (cameraExpanded == expanded) return;
        cameraExpanded = expanded;
        UpdateWorkspace();
        Camera.SetExpanded(expanded);
        QueueWindowLayoutSave();
    }

    private void RestoreWindowLayout()
    {
        if (settings.Window is not WindowLayout layout) return;
        if (double.IsFinite(layout.Width) && layout.Width > 0)
            Width = Math.Clamp(layout.Width, MinWidth, Math.Max(MinWidth, SystemParameters.VirtualScreenWidth));
        if (double.IsFinite(layout.Height) && layout.Height > 0)
            Height = Math.Clamp(layout.Height, MinHeight, Math.Max(MinHeight, SystemParameters.VirtualScreenHeight));
        maximizedBeforeMinimize = layout.Maximized && !IsWindowPinned;
        if (maximizedBeforeMinimize) WindowState = WindowState.Maximized;
        SetCameraExpanded(layout.CameraExpanded);
    }

    private void QueueWindowLayoutSave()
    {
        if (!IsLoaded || !IsVisible || quitting) return;
        layoutSaveTimer.Stop();
        layoutSaveTimer.Start();
    }

    private void SaveWindowLayout()
    {
        layoutSaveTimer.Stop();
        if (!IsLoaded) return;
        var bounds = WindowState == WindowState.Normal
            ? new Rect(0, 0, ActualWidth, ActualHeight) : RestoreBounds;
        if (bounds.IsEmpty || bounds.Width < MinWidth || bounds.Height < MinHeight) return;
        var layout = new WindowLayout(bounds.Width, bounds.Height, maximizedBeforeMinimize, cameraExpanded, Camera.PreferGrid);
        if (layout == settings.Window) return;
        settings = settings with { Window = layout };
        Save();
    }

    private void TestLocalNotice() =>
        ShowArrivalNotice("Aviso de teste", DateTimeOffset.Now, Camera.CurrentPreview, 2);

    private void ShowArrivalNotice(string title, DateTimeOffset time, ImageSource? photo, int people) =>
        ShowNotice(title, time, photo, () => arrivalAudio.Play(people));

    private void ShowNotice(string title, DateTimeOffset time, ImageSource? photo, Action sound)
    {
        if (Quiet) return;
        arrivalNotice?.Close();
        var notice = new ArrivalNotice(title, time, photo, () =>
        {
            ShowPage(0);
            ShowFromTray();
        });
        notice.Closed += (_, _) => arrivalNotice = null;
        arrivalNotice = notice;
        notice.ShowNotice();
        sound();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!quitting)
        {
            e.Cancel = true;
            SaveWindowLayout();
            Hide();
        }
        base.OnClosing(e);
    }

    internal void ShowPage(int page)
    {
        activePage = page;
        Camera.Visibility = page is 0 or 3 ? Visibility.Visible : Visibility.Collapsed;
        if (page is 0 or 3) Camera.SetGallery(page == 3);
        UpdateWorkspace();
        TeamPage.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = page == 4 ? Visibility.Visible : Visibility.Collapsed;
        if (page == 2) RefreshMonitors();
        if (page == 4) ShowHistory(historyDays);
        Button[] navigation = [MonitorNav, TeamNav, SettingsNav, CamerasNav, HistoryNav];
        for (int index = 0; index < navigation.Length; index++)
        {
            bool selected = index == page;
            navigation[index].Background = selected ? (Brush)FindResource("SurfaceRaised") : Brushes.Transparent;
            navigation[index].Foreground = (Brush)FindResource(selected ? "Ink" : "Muted");
        }
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        QueueWindowLayoutSave();
        QueueCornerPlacement();
        bool compactCamera = e.NewSize.Width < 520 || e.NewSize.Height < 350;
        if (compactCamera != compactCameraWindow)
        {
            compactCameraWindow = compactCamera;
            UpdateWorkspace();
        }
        bool compact = e.NewSize.Width < 830 || e.NewSize.Height < 480;
        if (compact == compactNavigation) return;
        compactNavigation = compact;

        NavigationColumn.Width = new GridLength(compact ? 56 : 204);
        Sidebar.Padding = compact ? new Thickness(7, 10, 7, 8) : new Thickness(12, 22, 4, 18);
        SidebarBrand.Margin = compact ? new Thickness(7, 0, 0, 12) : new Thickness(8, 0, 0, 28);
        Visibility labels = compact ? Visibility.Collapsed : Visibility.Visible;
        SidebarBrandText.Visibility = SidebarPrivacy.Visibility = labels;
        MonitorNavLabel.Visibility = CamerasNavLabel.Visibility = HistoryNavLabel.Visibility = TeamNavLabel.Visibility = SettingsNavLabel.Visibility = labels;
        TeamContent.HorizontalAlignment = HistoryContent.HorizontalAlignment = SettingsContent.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        foreach (Button button in new[] { MonitorNav, CamerasNav, HistoryNav, TeamNav, SettingsNav })
        {
            button.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            button.Padding = compact ? new Thickness(0) : new Thickness(14, 8, 14, 8);
            button.MinHeight = compact ? 36 : 42;
        }
        HistorySummary.Columns = compact ? 2 : 4;
        TeamContent.Width = HistoryContent.Width = SettingsContent.Width = compact ? double.NaN : 680;
        TeamContent.Margin = HistoryContent.Margin = SettingsContent.Margin = compact ? new Thickness(16) : new Thickness(32, 24, 32, 24);
    }

    private void UpdateWorkspace()
    {
        if (Camera is null) return;
        bool cameraPage = activePage is 0 or 3;
        bool cleanPreview = cameraPage && compactCameraWindow;
        bool hideSidebar = cameraPage && (cameraExpanded || cleanPreview);
        Sidebar.Visibility = hideSidebar ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(Workspace, hideSidebar ? 0 : 1);
        Grid.SetColumnSpan(Workspace, hideSidebar ? 2 : 1);
        Camera.SetCompactDisplay(cleanPreview);
    }

    private void Monitor_Click(object sender, RoutedEventArgs e) => ShowPage(0);
    private void Cameras_Click(object sender, RoutedEventArgs e) => ShowPage(3);
    private void History_Click(object sender, RoutedEventArgs e) => ShowPage(4);
    private void Team_Click(object sender, RoutedEventArgs e) => ShowPage(1);
    private void Settings_Click(object sender, RoutedEventArgs e) => ShowPage(2);

    private void CornerSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || CornerSelector.SelectedIndex < 0) return;
        var corner = (WindowCorner)CornerSelector.SelectedIndex;
        if (corner == settings.PinnedCorner) return;

        settings = settings with
        {
            PinnedCorner = corner,
            PinnedMonitor = corner == WindowCorner.None ? null : settings.PinnedMonitor ?? WindowPresentation.ScreenFor(this).DeviceName
        };
        Topmost = IsWindowPinned;
        RefreshMonitors();
        QueueCornerPlacement();
        Save();
    }

    private sealed record MonitorOption(string DeviceName, string Label);

    private void RefreshMonitors()
    {
        if (!IsLoaded) return;
        var monitors = Forms.Screen.AllScreens.Select((screen, index) => new MonitorOption(
            screen.DeviceName, $"Monitor {index + 1}" + (screen.Primary ? " (principal)" : ""))).ToArray();
        updatingPositionControls = true;
        MonitorSelector.ItemsSource = monitors;
        MonitorSelector.SelectedItem = monitors.FirstOrDefault(monitor => monitor.DeviceName == settings.PinnedMonitor)
            ?? monitors.FirstOrDefault(monitor => monitor.DeviceName == WindowPresentation.ScreenFor(this).DeviceName);
        MonitorSelector.Visibility = IsWindowPinned && monitors.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        updatingPositionControls = false;
    }

    private void MonitorSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingPositionControls || !IsWindowPinned || MonitorSelector.SelectedItem is not MonitorOption monitor) return;
        settings = settings with { PinnedMonitor = monitor.DeviceName };
        QueueCornerPlacement();
        Save();
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = maximizedBeforeMinimize ? WindowState.Maximized : WindowState.Normal;
        Activate();
    }

    private void Quit()
    {
        if (quitting) return;
        SaveWindowLayout();
        if (preparedUpdate is string installer)
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(installer,
                    "/VERYSILENT /NORESTART /CLOSEAPPLICATIONS") { UseShellExecute = true });
                if (process is null) throw new InvalidOperationException("Instalador não iniciado.");
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                preparedUpdate = null;
                UpdateButton.Content = "Verificar atualizações";
                UpdateStatus.Text = "Não foi possível abrir o instalador. Tente verificar novamente.";
                ShowPage(2);
                ShowFromTray();
                return;
            }
        }
        quitting = true;
        arrivalNotice?.Close();
        arrivalAudio.Dispose();
        Camera.Stop();
        live?.Dispose();
        safety?.Dispose();
        heartbeat.Stop();
        updateTimer.Stop();
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        trayIcon?.Dispose();
        Application.Current.Shutdown();
    }

    private void Quit_Click(object sender, RoutedEventArgs e) => Quit();

    private async Task Activate(string enrollment)
    {
        ActivateButton.IsEnabled = false;
        var writer = CloudRelay.NewWriter();
        try
        {
            await CloudRelay.Activate(writer, enrollment);
            settings = settings with { Writer = writer };
            Save();
            UpdateLinkedState();
            await Ping();
        }
        catch { CloudStatus.Text = "Não foi possível vincular. Confira a chave de instalação e a internet."; }
        finally { ActivateButton.IsEnabled = true; }
    }

    private async void Activate_Click(object sender, RoutedEventArgs e)
    {
        string key = Enrollment.Password.Trim();
        Enrollment.Clear();
        if (key.Length == 64) await Activate(key);
        else CloudStatus.Text = "Digite a chave de instalação fornecida pelo administrador do Vigia.";
    }

    private void UpdateLinkedState()
    {
        bool linked = settings.Writer is not null;
        EnrollmentPanel.Visibility = linked ? Visibility.Collapsed : Visibility.Visible;
        PasswordPanel.Visibility = PasswordButton.Visibility = TestButton.Visibility = linked ? Visibility.Visible : Visibility.Collapsed;
        PasswordButton.Content = settings.PasswordSet ? "Trocar senha" : "Salvar senha";
        CloudStatus.Text = linked ? settings.PasswordSet ? "Senha definida. A equipe entra no celular com ela." : "Crie a senha que a equipe vai usar para entrar no celular." : "Loja ainda não vinculada";
        UpdateLiveShare();
    }

    private volatile LiveShare? live;

    private void LiveOnPhone_Click(object sender, RoutedEventArgs e)
    {
        settings = settings with { LiveOnPhone = LiveOnPhone.IsChecked == true };
        Save();
        UpdateLiveShare();
    }

    // Restarts the connection so the phones always see exactly the cameras allowed here.
    private void UpdateLiveShare()
    {
        live?.Dispose();
        live = null;
        var available = Camera.AvailableCameras();
        var entrance = Camera.EntranceChannel;
        bool ready = settings.Writer is not null && entrance is not null;
        LiveOnPhone.IsEnabled = ready;
        LiveOnPhone.IsChecked = ready && settings.LiveOnPhone;
        int[] chosen = settings.LiveCameras ?? (entrance is { } first ? [first] : []);
        bool sameOptions = LiveCameraOptions.Children.OfType<CheckBox>().Select(option => option.Tag).SequenceEqual(available.Cast<object>());
        if (sameOptions)
            foreach (CheckBox option in LiveCameraOptions.Children) option.IsChecked = chosen.Contains(((LiveCamera)option.Tag).Id);
        else LiveCameraOptions.Children.Clear();
        LiveCameraOptions.Visibility = ready && settings.LiveOnPhone ? Visibility.Visible : Visibility.Collapsed;
        foreach (var camera in sameOptions ? [] : available)
        {
            var option = new CheckBox { Content = camera.Name, Tag = camera, IsChecked = chosen.Contains(camera.Id), Margin = new Thickness(0, 8, 0, 0) };
            option.Click += (_, _) =>
            {
                var current = settings.LiveCameras ?? (Camera.EntranceChannel is { } own ? [own] : []);
                settings = settings with { LiveCameras = option.IsChecked == true ? [.. current.Union([camera.Id])] : [.. current.Except([camera.Id])] };
                Save();
                UpdateLiveShare();
            };
            LiveCameraOptions.Children.Add(option);
        }
        var shared = available.Where(camera => chosen.Contains(camera.Id)).ToArray();
        if (ready && settings.LiveOnPhone && shared.Length > 0)
        {
            var share = new LiveShare(settings.Writer!, shared, entrance!.Value, Camera.PhoneEndpoint);
            share.Changed += () => Dispatcher.BeginInvoke(() => { if (live == share) ShowLiveState(); });
            live = share;
        }
        ShowLiveState();
    }

    private void ShowLiveState()
    {
        LiveStatus.Text = settings.Writer is null ? "Vincule a loja para usar a câmera no celular."
            : Camera.EntranceChannel is null ? "Conecte a câmera da entrada primeiro."
            : !settings.LiveOnPhone ? "Desligado. Nenhum vídeo sai deste computador."
            : live is null ? "Escolha ao menos uma câmera."
            : !live.Online ? "Conectando ao serviço…"
            : live.Viewers switch { 0 => "Pronto. Ninguém assistindo agora.", 1 => "1 celular assistindo agora.", int count => $"{count} celulares assistindo agora." };
        SidebarPrivacy.Text = live is not { Online: true } ? "O vídeo fica neste computador."
            : live.Viewers switch { 0 => "Câmera liberada no celular.", 1 => "1 celular assistindo.", int count => $"{count} celulares assistindo." };
    }

    private async void Password_Click(object sender, RoutedEventArgs e)
    {
        if (settings.Writer is null) return;
        string password = StorePassword.Text.Trim();
        if (password.Length < 6) { CloudStatus.Text = "Use uma senha com 6 letras ou números ou mais."; return; }
        PasswordButton.IsEnabled = false;
        try
        {
            await CloudRelay.SetPassword(settings.Writer, password);
            settings = settings with { PasswordSet = true };
            Save();
            StorePassword.Clear();
            UpdateLinkedState();
            CloudStatus.Text = "Senha salva. Use-a para entrar no celular.";
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict) { CloudStatus.Text = "Escolha outra senha."; }
        catch { CloudStatus.Text = "Não foi possível salvar a senha. Confira a internet e tente de novo."; }
        finally { PasswordButton.IsEnabled = true; }
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        TestButton.IsEnabled = false;
        try { CloudStatus.Text = (await SendRemoteTest()).Message; }
        finally { TestButton.IsEnabled = true; }
    }

    private async void TestBoth_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        try
        {
            TestLocalNotice();
            var result = await SendRemoteTest();
            CloudStatus.Text = result.Message;
            button.ToolTip = result.Message;
            button.Content = result.Accepted ? "Teste enviado" : "Ver resultado";
        }
        finally { button.IsEnabled = true; }
    }

    private async Task<(bool Accepted, string Message)> SendRemoteTest()
    {
        if (settings.Writer is not string writer) return (false, "Vincule o celular em Equipe e avisos para receber o teste.");
        try
        {
            var result = await CloudRelay.Test(writer);
            string message = result switch
            {
                { Accepted: false } => "Aguarde alguns segundos antes de enviar outro teste.",
                { Push.Subscribed: 0 } => "Teste registrado. Abra o app Android com os avisos ativos e aguarde a próxima consulta.",
                { Push.Accepted: 0 } => "Teste registrado. O aviso pelo navegador falhou. Confira também no app Android.",
                { Push.Accepted: > 0 } => "O serviço aceitou o aviso. Confira se ele aparece e toca no celular.",
                _ => "Confira o painel e os avisos do celular."
            };
            return (result?.Accepted == true, message);
        }
        catch { return (false, "O teste não foi enviado. Confira a internet."); }
    }

    private void Thumbnail_Click(object sender, RoutedEventArgs e)
    {
        Camera.IncludeThumbnail = IncludeThumbnail.IsChecked == true;
        settings = settings with { IncludeThumbnail = Camera.IncludeThumbnail };
        Save();
    }

    private async Task Ping()
    {
        if (settings.Writer is null || !Camera.Monitoring || cloudBusy) return;
        cloudBusy = true;
        try { await CloudRelay.Heartbeat(settings.Writer); }
        catch { CloudStatus.Text = "Sem conexão com os avisos remotos. O vídeo continua local."; }
        finally { cloudBusy = false; }
    }

    private void Startup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (StartWithWindows.IsChecked == true) run.SetValue("VigiaLocal", $"\"{Environment.ProcessPath}\" --tray");
            else run.DeleteValue("VigiaLocal", false);
        }
        catch { CloudStatus.Text = "Não foi possível alterar a inicialização automática."; }
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (preparedUpdate is not null)
        {
            Quit();
            return;
        }
        await CheckUpdate(true);
    }

    private async Task CheckUpdate(bool manual)
    {
        if (updateBusy || preparedUpdate is not null) return;
        updateBusy = true;
        UpdateButton.IsEnabled = false;
        UpdateStatus.Text = "Verificando o GitHub. Se houver uma versão nova, o Vigia vai baixá-la.";
        try
        {
            preparedUpdate = await DesktopUpdate.Prepare();
            if (preparedUpdate is not null)
            {
                UpdateButton.Content = "Instalar atualização";
                UpdateStatus.Text = "Atualização pronta. O monitoramento pausa durante a instalação e o Vigia reabre em seguida.";
                if (!Camera.Connected) Quit();
            }
            else UpdateStatus.Text = manual ? "Você está na versão mais recente." : "";
        }
        catch { UpdateStatus.Text = "Não foi possível baixar ou verificar a atualização agora. Tente novamente."; }
        finally { updateBusy = false; UpdateButton.IsEnabled = true; }
    }

    private void Save()
    {
        try { settings.Save(); }
        catch { CloudStatus.Text = "Não foi possível salvar as configurações neste Windows."; }
    }
}
