using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DVDMaker.Core.Text;

/// <summary>
/// Windows rasterizer using raw GDI (CreateFontIndirectW + DrawTextW with
/// ANTIALIASED_QUALITY into a top-down 32bpp DIB section). This reproduces the
/// exact glyph rasterization DVD Flick used, without System.Drawing.Common.
/// The font "size" is GDI's positive lfHeight (cell height), matching DVD
/// Flick's clsGDIFont which passed its Size straight through.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GdiTextRasterizer : ITextRasterizer
{
    private const int ANTIALIASED_QUALITY = 4;
    private const int TRANSPARENT = 1;
    private const uint DT_CENTER = 0x1;
    private const uint DT_CALCRECT = 0x400;
    private const uint DT_NOPREFIX = 0x800;
    private const uint DIB_RGB_COLORS = 0;
    private const int BI_RGB = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGFONTW
    {
        public int lfHeight, lfWidth, lfEscapement, lfOrientation, lfWeight;
        public byte lfItalic, lfUnderline, lfStrikeOut, lfCharSet,
                    lfOutPrecision, lfClipPrecision, lfQuality, lfPitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string lfFaceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFontIndirectW(ref LOGFONTW lf);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern int SetTextColor(IntPtr hdc, int color);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "DrawTextW")]
    private static extern int DrawTextW(IntPtr hdc, string text, int count, ref RECT rect, uint format);

    private readonly IntPtr _font;

    public GdiTextRasterizer(string fontFace, int cellHeightPx, bool bold)
    {
        var lf = new LOGFONTW
        {
            lfHeight = cellHeightPx,          // positive => cell height (DVD Flick semantics)
            lfWeight = bold ? 700 : 400,
            lfCharSet = 0,                    // ANSI_CHARSET, as DVD Flick's clsGDIFont
            lfQuality = ANTIALIASED_QUALITY,
            lfFaceName = fontFace,
        };
        _font = CreateFontIndirectW(ref lf);
        if (_font == IntPtr.Zero)
            throw new InvalidOperationException($"Could not create GDI font '{fontFace}'.");
    }

    public (int Width, int Height) Measure(string text)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        try
        {
            var old = SelectObject(dc, _font);
            var r = default(RECT);
            DrawTextW(dc, text, -1, ref r, DT_CALCRECT | DT_NOPREFIX);
            SelectObject(dc, old);
            return (Math.Max(1, r.Right), Math.Max(1, r.Bottom));
        }
        finally { DeleteDC(dc); }
    }

    public byte[] Render(string text, int width, int height, int x, int y, int measuredWidth)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        var bmi = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,               // top-down
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BI_RGB,
        };
        var dib = CreateDIBSection(IntPtr.Zero, ref bmi, DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero) { DeleteDC(dc); throw new InvalidOperationException("CreateDIBSection failed."); }

        try
        {
            var oldBmp = SelectObject(dc, dib);
            var oldFont = SelectObject(dc, _font);
            SetBkMode(dc, TRANSPARENT);
            SetTextColor(dc, 0x00FFFFFF);     // white (0x00BBGGRR)

            // DIB sections start zeroed => black background already in place.
            var rect = new RECT { Left = x, Top = y, Right = x + measuredWidth, Bottom = height };
            DrawTextW(dc, text, -1, ref rect, DT_NOPREFIX | DT_CENTER);
            GdiFlush();

            var px = new byte[width * height * 4];
            Marshal.Copy(bits, px, 0, px.Length);
            var gray = new byte[width * height];
            for (int i = 0, p = 0; i < gray.Length; i++, p += 4)
                gray[i] = px[p + 2];          // R channel (grayscale glyphs: R==G==B)

            SelectObject(dc, oldFont);
            SelectObject(dc, oldBmp);
            return gray;
        }
        finally
        {
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    public void Dispose() => DeleteObject(_font);
}
