namespace DVDMaker.Core.Platform;

public sealed class FfmpegPaths
{
    public string? FFmpeg { get; init; }
    public string? FFprobe { get; init; }
    public bool Found => FFmpeg != null && FFprobe != null;
}

/// <summary>
/// Finds ffmpeg/ffprobe — the only external dependency of the app.
/// Search order: next to the executable, PATH, then OS-specific fallbacks
/// (the per-user winget package folder on Windows, common prefixes on Linux —
/// winget updates PATH only for NEW processes, so a just-installed ffmpeg is
/// otherwise invisible to the running app).
/// </summary>
public static class FfmpegLocator
{
    public static string ExeDir =>
        Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    public static FfmpegPaths Locate() => new()
    {
        FFmpeg = Find(OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"),
        FFprobe = Find(OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe"),
    };

    private static string? Find(string name)
    {
        var local = Path.Combine(ExeDir, name);
        if (File.Exists(local)) return local;

        var onPath = SearchPath(name);
        if (onPath != null) return onPath;

        if (OperatingSystem.IsWindows())
        {
            var w = SearchWinget(name);
            if (w != null) return w;
        }
        else
        {
            foreach (var dir in new[] { "/usr/bin", "/usr/local/bin", "/snap/bin",
                                        "/var/lib/flatpak/exports/bin", "/opt/ffmpeg/bin" })
            {
                var p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }

    private static string? SearchPath(string fileName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* malformed PATH entry */ }
        }
        return null;
    }

    private static string? SearchWinget(string fileName)
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var pkgs = Path.Combine(local, "Microsoft", "WinGet", "Packages");
            if (!Directory.Exists(pkgs)) return null;

            foreach (var pattern in new[] { "Gyan.FFmpeg*", "BtbN.FFmpeg*" })
                foreach (var dir in Directory.EnumerateDirectories(pkgs, pattern))
                {
                    try
                    {
                        var hit = Directory.EnumerateFiles(dir, fileName, SearchOption.AllDirectories).FirstOrDefault();
                        if (hit != null) return hit;
                    }
                    catch { /* permissions */ }
                }
        }
        catch { /* ignore */ }
        return null;
    }

    /// <summary>Per-OS guidance shown when ffmpeg is missing.</summary>
    public static string InstallInstructions()
    {
        if (OperatingSystem.IsWindows())
            return "FFmpeg is required. Click \"Install FFmpeg\" (uses winget), or download it from gyan.dev and put ffmpeg.exe + ffprobe.exe next to DVDMaker.";
        return "FFmpeg is required. Install it with your package manager, e.g.:\n" +
               "  Debian/Ubuntu:  sudo apt install ffmpeg\n" +
               "  Fedora:         sudo dnf install ffmpeg\n" +
               "  Arch:           sudo pacman -S ffmpeg\n" +
               "then restart DVDMaker.";
    }
}
