using DVDMaker.Core.Text;
using SkiaSharp;

namespace DVDMaker.Ui;

/// <summary>
/// Linux text rasterizer using SkiaSharp (ships with Avalonia). Mirrors GDI
/// DrawText semantics so shared layout code behaves identically: the given
/// size is treated as the *cell height* (ascent+descent), like GDI's positive
/// lfHeight, and each line of multi-line text is centered independently.
/// On Linux "Verdana" typically resolves to a metric-compatible fallback
/// (DejaVu Sans) through fontconfig.
/// </summary>
public sealed class SkiaTextRasterizer : ITextRasterizer
{
    private readonly SKTypeface _typeface;
    private readonly SKFont _font;
    private readonly float _lineHeight;
    private readonly float _ascent;

    public SkiaTextRasterizer(string fontFace, int cellHeightPx, bool bold)
    {
        _typeface = SKTypeface.FromFamilyName(
                        fontFace,
                        bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal,
                        SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
                    ?? SKTypeface.Default;

        // Solve textSize so that ascent+descent == cellHeight (GDI positive
        // lfHeight semantics). Metrics scale linearly with textSize.
        var probe = new SKFont(_typeface, 100f);
        probe.GetFontMetrics(out var m);
        var cellAt100 = m.Descent - m.Ascent;
        var size = cellAt100 > 0 ? 100f * cellHeightPx / cellAt100 : cellHeightPx;
        probe.Dispose();

        _font = new SKFont(_typeface, size) { Edging = SKFontEdging.Antialias };
        _font.GetFontMetrics(out var fm);
        _ascent = -fm.Ascent;
        _lineHeight = fm.Descent - fm.Ascent;
    }

    public (int Width, int Height) Measure(string text)
    {
        var lines = text.Split('\n');
        float w = 0;
        foreach (var line in lines)
            w = Math.Max(w, LineWidth(line));
        var h = _lineHeight * lines.Length;
        return (Math.Max(1, (int)Math.Ceiling(w)), Math.Max(1, (int)Math.Ceiling(h)));
    }

    // SkiaSharp 3.x dropped the string/char-span MeasureText overloads; the SKTextBlob
    // high-level API is stable, so measure and draw both go through it.
    private float LineWidth(string line)
    {
        if (line.Length == 0) return 0f;
        using var blob = SKTextBlob.Create(line, _font);
        return blob?.Bounds.Width ?? 0f;
    }

    public byte[] Render(string text, int width, int height, int x, int y, int measuredWidth)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Gray8, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Black);

        using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            using var blob = SKTextBlob.Create(lines[i], _font);
            if (blob == null) continue;
            var b = blob.Bounds;
            // Center the glyph run's visual box within measuredWidth.
            var lx = x + measuredWidth / 2f - (b.Left + b.Width / 2f);
            var baseline = y + i * _lineHeight + _ascent;
            canvas.DrawText(blob, lx, baseline, paint);
        }
        canvas.Flush();

        var gray = new byte[width * height];
        var pixels = bmp.GetPixelSpan();
        // Gray8: rowBytes may exceed width; copy row by row.
        var rowBytes = bmp.RowBytes;
        for (var yy = 0; yy < height; yy++)
            pixels.Slice(yy * rowBytes, width).CopyTo(gray.AsSpan(yy * width, width));
        return gray;
    }

    public void Dispose()
    {
        _font.Dispose();
        _typeface.Dispose();
    }
}
