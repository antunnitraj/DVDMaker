namespace DVDMaker.Core.Text;

/// <summary>
/// Rasterizes subtitle text as white anti-aliased glyphs on a black background.
/// One instance is created per (font face, cell height, bold) combination.
///
/// Implementations must follow GDI DrawText semantics, because the reference
/// look (DVD Flick) was defined by GDI: multi-line text is split on '\n',
/// every line is horizontally centered, and lines advance by the font's line
/// height. <see cref="Measure"/> mirrors DrawText(DT_CALCRECT|DT_NOPREFIX):
/// width of the longest line, height = lineHeight * lineCount.
/// </summary>
public interface ITextRasterizer : IDisposable
{
    /// <summary>Measure the text block (longest line width, total height).</summary>
    (int Width, int Height) Measure(string text);

    /// <summary>
    /// Render into a width×height canvas with the text block's top-left placed
    /// at (x, y); each line centered within measuredWidth. Returns an 8-bit
    /// grayscale buffer (width*height): 0 = background, 255 = full glyph
    /// coverage, intermediate = anti-aliased edge.
    /// </summary>
    byte[] Render(string text, int width, int height, int x, int y, int measuredWidth);
}
