using DVDMaker;   // SubBlock (SubtitleParser.cs)

namespace DVDMaker.Core.Text;

/// <summary>One subtitle image positioned on the DVD raster, as 2-bit class indices.</summary>
public sealed class SubpictureImage
{
    public const byte ClassBack = 0;      // transparent background
    public const byte ClassText = 1;      // text fill (white)
    public const byte ClassAA = 2;        // anti-alias edge (gray)
    public const byte ClassOutline = 3;   // outline (black)

    public required byte[] Classes;       // Width*Height values 0..3
    public required int Width;
    public required int Height;
    public required int X;                // top-left on the DVD raster
    public required int Y;
    public required long StartPts90k;
    public required long EndPts90k;
}

/// <summary>
/// Turns timed subtitle text blocks into positioned 4-color subpicture images,
/// following the DVD Flick look: Verdana 26 bold, white text with a 2px black
/// outline (Bresenham-circle dilation), gray anti-alias edge, bottom-centered
/// with 40px margins. The rasterizer supplies platform text rendering (GDI on
/// Windows for 1:1 fidelity, Skia elsewhere); everything else is shared.
/// </summary>
public static class SubtitleImager
{
    public const string DefaultFont = "Verdana";
    public const int DefaultFontSize = 26;    // GDI cell height, like DVD Flick
    public const bool DefaultBold = true;
    public const int DefaultOutline = 2;
    public const int DefaultMargin = 40;

    public static ITextRasterizer CreateRasterizer()
    {
        if (OperatingSystem.IsWindows())
            return new GdiTextRasterizer(DefaultFont, DefaultFontSize, DefaultBold);
        return SkiaRasterizerFactory.Create(DefaultFont, DefaultFontSize, DefaultBold);
    }

    public static List<SubpictureImage> RenderAll(
        IReadOnlyList<SubBlock> blocks, int rasterWidth, int rasterHeight)
    {
        using var rast = CreateRasterizer();
        var result = new List<SubpictureImage>(blocks.Count);
        foreach (var b in blocks)
        {
            var img = RenderBlock(rast, b.Text, rasterWidth, rasterHeight);
            img.StartPts90k = (long)Math.Round(b.Start * 90000);
            img.EndPts90k = (long)Math.Round(b.End * 90000);
            result.Add(img);
        }
        return result;
    }

    private static SubpictureImage RenderBlock(ITextRasterizer rast, string text, int rasterW, int rasterH)
    {
        const int outline = DefaultOutline;
        var (tw, th) = rast.Measure(text);

        // DVD Flick sizing: 5% width fudge, outline padding, round up to even.
        var w = (int)(tw * 1.05) + outline * 2;
        var h = th + outline * 2;
        w += w % 2;
        h += h % 2;

        var tx = (int)(tw * 0.025) + outline;   // centers the measured block
        var gray = rast.Render(text, w, h, tx, outline, tw);

        var classes = Quantize(gray);
        RenderOutline(classes, w, h, outline);

        // Crop to the raster if oversized (matches DVD Flick's clamp).
        var cw = Math.Min(w, rasterW);
        var ch = Math.Min(h, rasterH);
        if (cw != w || ch != h)
        {
            var cropped = new byte[cw * ch];
            for (var yy = 0; yy < ch; yy++)
                Array.Copy(classes, yy * w, cropped, yy * cw, cw);
            classes = cropped;
            w = cw; h = ch;
        }

        // Bottom-center with margins.
        var x = (rasterW / 2) - (w / 2);
        var y = rasterH - DefaultMargin - h;
        if (x < 0) x = 0;
        if (y < 0) y = 0;
        // SPU coordinates must be even to land on field boundaries cleanly.
        x -= x % 2; y -= y % 2;

        return new SubpictureImage
        {
            Classes = classes, Width = w, Height = h, X = x, Y = y,
            StartPts90k = 0, EndPts90k = 0,
        };
    }

    /// <summary>Nearest of black(0)/gray(128)/white(255) → back/AA/text classes.</summary>
    private static byte[] Quantize(byte[] gray)
    {
        var cls = new byte[gray.Length];
        for (var i = 0; i < gray.Length; i++)
        {
            int g = gray[i];
            int dBack = g, dText = 255 - g, dAA = Math.Abs(g - 128);
            byte c = SubpictureImage.ClassBack;
            var best = dBack;
            if (dText < best) { best = dText; c = SubpictureImage.ClassText; }
            if (dAA < best) c = SubpictureImage.ClassAA;
            cls[i] = c;
        }
        return cls;
    }

    /// <summary>
    /// DVD Flick's outline: for each text pixel, stamp Bresenham circles of radius
    /// 1..outlineSize, painting only background pixels — preserves the AA edge.
    /// </summary>
    private static void RenderOutline(byte[] cls, int w, int h, int outlineSize)
    {
        for (var i = 1; i <= outlineSize; i++)
            for (var x = i; x < w - i; x++)
                for (var y = i; y < h - i; y++)
                {
                    if (cls[y * w + x] != SubpictureImage.ClassText) continue;
                    int cX = 0, cY = i, p = 3 - (2 * i);
                    while (cX < cY)
                    {
                        Paint(cls, w, h, x + cX, y + cY); Paint(cls, w, h, x + cY, y + cX);
                        Paint(cls, w, h, x + cY, y - cX); Paint(cls, w, h, x + cX, y - cY);
                        Paint(cls, w, h, x - cX, y - cY); Paint(cls, w, h, x - cY, y - cX);
                        Paint(cls, w, h, x - cY, y + cX); Paint(cls, w, h, x - cX, y + cY);
                        cX++;
                        if (p < 0) p += (cX << 2) + 6;
                        else { cY--; p += ((cX - cY) << 2) + 1; }
                    }
                }
    }

    private static void Paint(byte[] cls, int w, int h, int x, int y)
    {
        if (x < 0 || y < 0 || x >= w || y >= h) return;
        var idx = y * w + x;
        if (cls[idx] == SubpictureImage.ClassBack) cls[idx] = SubpictureImage.ClassOutline;
    }
}

/// <summary>
/// Indirection so the Skia-based rasterizer (used on Linux) can live in a file
/// that is only compiled when the SkiaSharp package is referenced.
/// </summary>
public static class SkiaRasterizerFactory
{
    public static Func<string, int, bool, ITextRasterizer>? Factory { get; set; }

    public static ITextRasterizer Create(string face, int cellHeight, bool bold) =>
        Factory?.Invoke(face, cellHeight, bold)
        ?? throw new PlatformNotSupportedException("No text rasterizer registered for this platform.");
}
