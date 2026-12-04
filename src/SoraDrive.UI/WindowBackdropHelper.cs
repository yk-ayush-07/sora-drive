using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SoraDrive.UI;

/// <summary>Applies dark abyssal Windows 11 DWM title-bar styling to match the liquid-glass canvas.</summary>
internal static class WindowBackdropHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;

    // COLORREF is 0x00BBGGRR: #001B2B -> 0x002B1B00
    private const uint AbyssCaptionColorRef = 0x002B1B00;
    private const uint AbyssBorderColorRef = 0x00422B00;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref uint pvAttribute, int cbAttribute);

    public static void ApplyAbyssDarkChrome(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int dark = 1;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

            uint caption = AbyssCaptionColorRef;
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(uint));

            uint border = AbyssBorderColorRef;
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(uint));
        }
        catch
        {
            // Older Windows builds without DWMWA_CAPTION_COLOR safely fall back to default chrome
        }
    }
}
