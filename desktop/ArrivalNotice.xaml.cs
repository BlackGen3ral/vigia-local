using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Vigia;

public partial class ArrivalNotice : Window
{
    private readonly Action openMonitor;
    private readonly DispatcherTimer dismissTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    private System.Drawing.Rectangle workArea;

    internal ArrivalNotice(string title, DateTimeOffset time, ImageSource? photo, Action openMonitor)
    {
        this.openMonitor = openMonitor;
        InitializeComponent();
        NoticeTitle.Text = title;
        NoticeTime.Text = time.ToString("HH:mm");
        NoticePhoto.ImageSource = photo;
        PhotoPanel.Visibility = photo is null ? Visibility.Collapsed : Visibility.Visible;
        dismissTimer.Tick += (_, _) => Close();
        SizeChanged += (_, _) => WindowPresentation.PinNotice(this, workArea);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowPresentation.PreventActivation(this);
    }

    internal static BitmapImage? DecodePhoto(byte[]? jpeg)
    {
        if (jpeg is null) return null;
        using var stream = new MemoryStream(jpeg, writable: false);
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException)
        {
            return null;
        }
    }

    internal void ShowNotice()
    {
        workArea = WindowPresentation.ForegroundWorkArea();
        Opacity = 0;
        Show();
        WindowPresentation.PinNotice(this, workArea);
        Opacity = 1;
        dismissTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        dismissTimer.Stop();
        NoticePhoto.ImageSource = null;
        base.OnClosed(e);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        Close();
        openMonitor();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Close();
}
