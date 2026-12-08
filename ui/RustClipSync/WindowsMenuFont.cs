using System.Runtime.InteropServices;

namespace RustClipSync;

internal static class WindowsMenuFont
{
    private const uint GetNonClientMetrics = 0x0029;
    private const uint DefaultDpi = 96; // XAML font sizes are in device-independent pixels.

    internal static (string Family, double Size) Read()
    {
        var metrics = new NonClientMetrics { Size = (uint)Marshal.SizeOf<NonClientMetrics>() };
        if (SystemParametersInfoForDpi(GetNonClientMetrics, metrics.Size, ref metrics, 0, DefaultDpi) &&
            !string.IsNullOrWhiteSpace(metrics.MenuFont.FaceName) && metrics.MenuFont.Height != 0)
        {
            return (metrics.MenuFont.FaceName, Math.Abs((double)metrics.MenuFont.Height));
        }
        return ("Segoe UI", 12);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LogFont
    {
        public int Height, Width, Escapement, Orientation, Weight;
        public byte Italic, Underline, StrikeOut, CharacterSet, OutPrecision, ClipPrecision, Quality, PitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FaceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NonClientMetrics
    {
        public uint Size;
        public int BorderWidth, ScrollWidth, ScrollHeight, CaptionWidth, CaptionHeight;
        public LogFont CaptionFont;
        public int SmallCaptionWidth, SmallCaptionHeight;
        public LogFont SmallCaptionFont;
        public int MenuWidth, MenuHeight;
        public LogFont MenuFont, StatusFont, MessageFont;
        public int PaddedBorderWidth;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoForDpi(uint action, uint size, ref NonClientMetrics metrics, uint flags, uint dpi);
}
