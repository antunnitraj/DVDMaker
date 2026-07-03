using System.Text;
using Avalonia;

namespace DVDMaker.Ui;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // cp1250 decoding for legacy subtitle files — must run before first use.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // Linux text rasterizer (Windows uses raw GDI for DVD Flick fidelity).
        if (!OperatingSystem.IsWindows())
            Core.Text.SkiaRasterizerFactory.Factory = (face, size, bold) => new SkiaTextRasterizer(face, size, bold);

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder
        .Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        .LogToTrace();
}
