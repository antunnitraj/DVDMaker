using System.Globalization;

namespace DVDMaker.Core.Platform;

public sealed class MediaInfo
{
    public double DurationSec;
    public int Width;
    public int Height;
    public double Dar;   // display aspect ratio as a number, best-effort
    public bool HasVideo => Width > 0 && Height > 0;
}

public static class MediaProbe
{
    public static async Task<MediaInfo> ProbeAsync(string ffprobe, string input, CancellationToken ct)
    {
        var info = new MediaInfo();

        var dur = await Proc.RunAsync(ffprobe, new[]
        {
            "-v", "error",
            "-show_entries", "format=duration",
            "-of", "default=noprint_wrappers=1:nokey=1",
            input,
        }, ct: ct);
        double.TryParse(dur.StdOut.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out info.DurationSec);

        var v = await Proc.RunAsync(ffprobe, new[]
        {
            "-v", "error",
            "-select_streams", "v:0",
            "-show_entries", "stream=width,height,display_aspect_ratio",
            "-of", "default=noprint_wrappers=1",
            input,
        }, ct: ct);

        foreach (var raw in v.StdOut.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("width=", StringComparison.Ordinal))
                int.TryParse(line.AsSpan(6), out info.Width);
            else if (line.StartsWith("height=", StringComparison.Ordinal))
                int.TryParse(line.AsSpan(7), out info.Height);
            else if (line.StartsWith("display_aspect_ratio=", StringComparison.Ordinal))
                info.Dar = ParseRatio(line["display_aspect_ratio=".Length..]);
        }

        if (info.Dar <= 0 && info.HasVideo)
            info.Dar = (double)info.Width / info.Height;

        return info;
    }

    private static double ParseRatio(string s)
    {
        s = s.Trim();
        if (s.Length == 0 || s == "N/A") return 0;

        if (s.Contains(':'))
        {
            var p = s.Split(':');
            if (p.Length == 2
                && double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
                && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
                && b != 0)
                return a / b;
            return 0;
        }
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }
}
