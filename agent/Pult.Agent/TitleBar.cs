using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;

namespace Pult.Agent;

/// <summary>Paints the system title bar (close, minimise) in the window's theme colours.</summary>
internal static class TitleBar
{
    private const int UseImmersiveDarkMode = 20; // Windows 10 20H1 and later.
    private const int CaptionColor = 35;         // Windows 11 and later.
    private const int TextColor = 36;

    public static void Apply(System.Windows.Window window, bool dark, Color caption, Color text)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return; // Not shown yet: SourceInitialized applies it.
        var mode = dark ? 1 : 0;
        // Older Windows ignores attributes it does not know; the title bar then stays system-coloured.
        DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref mode, sizeof(int));
        var background = ColorRef(caption);
        DwmSetWindowAttribute(handle, CaptionColor, ref background, sizeof(int));
        var foreground = ColorRef(text);
        DwmSetWindowAttribute(handle, TextColor, ref foreground, sizeof(int));
    }

    private static int ColorRef(Color color) => color.R | color.G << 8 | color.B << 16;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
