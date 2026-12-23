using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace Vigia;

internal enum WindowCorner { None, TopLeft, TopRight, BottomLeft, BottomRight }

internal static class WindowPresentation
{
    private const int ExtendedStyle = -20;
    private const int NoActivateStyle = 0x08000000;
    private const uint NoSize = 0x0001;
    private const uint NoZOrder = 0x0004;
    private const uint NoActivate = 0x0010;
    private static readonly nint Topmost = new(-1);

    public static void ApplyDarkFrame(Window window)
    {
        if (SystemParameters.HighContrast) return;
        var handle = new WindowInteropHelper(window).Handle;
        // DWM colors use COLORREF (00BBGGRR).
        SetAttribute(20, 1);          // Immersive dark mode
        SetAttribute(34, 0x0041332C); // Border
        SetAttribute(35, 0x00221915); // Caption
        SetAttribute(36, 0x00F7F3F0); // Caption text

        void SetAttribute(int attribute, uint value) =>
            DwmSetWindowAttribute(handle, attribute, ref value, sizeof(uint));
    }

    public static System.Drawing.Rectangle ForegroundWorkArea()
    {
        var handle = GetForegroundWindow();
        var screen = handle == 0 ? Forms.Screen.PrimaryScreen : Forms.Screen.FromHandle(handle);
        return (screen ?? Forms.Screen.AllScreens[0]).WorkingArea;
    }

    public static void PreventActivation(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        int style = GetWindowLong(handle, ExtendedStyle);
        SetWindowLong(handle, ExtendedStyle, style | NoActivateStyle);
    }

    public static void PinNotice(Window window, System.Drawing.Rectangle area)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!GetWindowRect(handle, out var rect)) return;
        int margin = (int)Math.Round(16 * System.Windows.Media.VisualTreeHelper.GetDpi(window).DpiScaleX);
        int x = Math.Max(area.Left, area.Right - (rect.Right - rect.Left) - margin);
        int y = Math.Max(area.Top, area.Bottom - (rect.Bottom - rect.Top) - margin);
        SetWindowPos(handle, Topmost, x, y, 0, 0, NoSize | NoActivate);
    }

    public static Forms.Screen ScreenFor(Window window) =>
        Forms.Screen.FromHandle(new WindowInteropHelper(window).Handle);

    public static void PlaceInCorner(Window window, WindowCorner corner, string? monitor)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (!GetWindowRect(handle, out var rect)) return;

        var screen = Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == monitor)
            ?? Forms.Screen.PrimaryScreen ?? ScreenFor(window);
        var area = screen.WorkingArea;
        const int extendedFrameBounds = 9;
        var frame = DwmGetWindowAttribute(handle, extendedFrameBounds, out var visible, Marshal.SizeOf<NativeRect>()) == 0
            ? visible : rect;
        int x = corner is WindowCorner.TopRight or WindowCorner.BottomRight
            ? Math.Max(area.Left, area.Right - (frame.Right - frame.Left)) : area.Left;
        int y = corner is WindowCorner.BottomLeft or WindowCorner.BottomRight
            ? Math.Max(area.Top, area.Bottom - (frame.Bottom - frame.Top)) : area.Top;
        if (x == frame.Left && y == frame.Top) return;
        SetWindowPos(handle, 0, x + rect.Left - frame.Left, y + rect.Top - frame.Top, 0, 0, NoSize | NoZOrder | NoActivate);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint handle, int attribute, ref uint value, uint size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint handle, int attribute, out NativeRect value, int size);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint handle, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint handle, int index, int value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint handle, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint handle, out NativeRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }
}
