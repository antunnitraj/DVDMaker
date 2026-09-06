using System.Globalization;

namespace DVDMaker.Core.Platform;

public sealed class AudioStreamInfo
{
    public int TypeIndex;      // 0-based order among audio streams → maps to ffmpeg's 0:a:<TypeIndex>
    public string Codec = "";
    public string Language = "";
    public string Title = "";
    public int Channels;
    public bool Default;

    public string Describe()
    {
        var head = new List<string> { $"Track {TypeIndex + 1}" };
        if (Language.Length > 0) head.Add(Language);
        if (Title.Length > 0) head.Add(Title);

        var tail = new List<string>();
        var ch = Channels switch
        {
            1 => "mono", 2 => "stereo", 6 => "5.1", 8 => "7.1", > 0 => $"{Channels}ch", _ => "",
        };
        if (ch.Length > 0) tail.Add(ch);
        if (Codec.Length > 0) tail.Add(Codec);

        var s = string.Join(" · ", head);
        if (tail.Count > 0) s += $" ({string.Join(", ", tail)})";
        if (Default) s += " — default";
        return s;
    }
}

public sealed class SubtitleStreamInfo
{
    public int TypeIndex;      // 0-based order among subtitle streams → maps to ffmpeg's 0:s:<TypeIndex>
    public string Codec = "";
    public string Language = "";
    public string Title = "";
    public bool Default;

    // Only text-based streams can be turned into DVD text subtitles (via SRT). Image formats
    // (PGS/VobSub/DVB) would need OCR, which this tool doesn't do.
    public bool IsTextBased => Codec is "subrip" or "srt" or "ass" or "ssa"
        or "mov_text" or "webvtt" or "text" or "microdvd" or "jacosub" or "stl" or "subviewer";

    public string Describe()
    {
        var head = new List<string> { $"Track {TypeIndex + 1}" };
        if (Language.Length > 0) head.Add(Language);
        if (Title.Length > 0) head.Add(Title);

        var s = string.Join(" · ", head);
        var note = IsTextBased ? Codec : $"{Codec}, image-based";
        if (note.Length > 0) s += $" ({note})";
        if (Default) s += " — default";
        return s;
    }
}

public sealed class MediaInfo
{
    public double DurationSec;
    public int Width;
    public int Height;
    public double Dar;   // display aspect ratio as a number, best-effort
    public bool HasVideo => Width > 0 && Height > 0;

    public List<AudioStreamInfo> Audio { get; } = new();
    public List<SubtitleStreamInfo> Subtitles { get; } = new();
}

public static class MediaProbe
{
    public static async Task<MediaInfo> ProbeAsync(string ffprobe, string input, CancellationToken ct)
    {
        var info = new MediaInfo();

        // Flat key=value output ([STREAM]…[/STREAM] blocks, DISPOSITION:/TAG: prefixes). Parsing
        // this by hand avoids pulling System.Text.Json into the trimmed single-file build.
        var r = await Proc.RunAsync(ffprobe, new[]
        {
            "-v", "error",
            "-show_entries",
            "format=duration" +
            ":stream=index,codec_type,codec_name,width,height,display_aspect_ratio,channels" +
            ":stream_disposition=default,attached_pic" +
            ":stream_tags=language,title",
            "-of", "default=noprint_wrappers=0",
            input,
        }, ct: ct);

        if (r.ExitCode != 0) return info;   // unreadable — caller reports "no video track" downstream

        var audioIdx = 0;
        var subIdx = 0;
        var haveVideo = false;
        var cur = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Only the [FORMAT] block carries duration= (we don't request per-stream duration), so
        // there's no need to track which section we're in.
        foreach (var raw in r.StdOut.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            switch (line)
            {
                case "[STREAM]":
                case "[FORMAT]": cur.Clear(); continue;
                case "[/STREAM]": EmitStream(cur, info, ref audioIdx, ref subIdx, ref haveVideo); continue;
                case "[/FORMAT]":
                    if (cur.TryGetValue("duration", out var d))
                        double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out info.DurationSec);
                    continue;
            }

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            cur[line[..eq]] = line[(eq + 1)..];   // key may carry a DISPOSITION:/TAG: prefix
        }

        if (info.Dar <= 0 && info.HasVideo)
            info.Dar = (double)info.Width / info.Height;

        return info;
    }

    private static void EmitStream(Dictionary<string, string> s, MediaInfo info,
        ref int audioIdx, ref int subIdx, ref bool haveVideo)
    {
        switch (Get(s, "codec_type"))
        {
            case "video":
                if (Get(s, "DISPOSITION:attached_pic") == "1") return;   // cover-art thumbnail, not the movie
                if (haveVideo) return;
                haveVideo = true;
                info.Width = GetInt(s, "width");
                info.Height = GetInt(s, "height");
                info.Dar = ParseRatio(Get(s, "display_aspect_ratio"));
                break;

            case "audio":
                info.Audio.Add(new AudioStreamInfo
                {
                    TypeIndex = audioIdx++,
                    Codec = Get(s, "codec_name"),
                    Channels = GetInt(s, "channels"),
                    Language = Get(s, "TAG:language"),
                    Title = Get(s, "TAG:title"),
                    Default = Get(s, "DISPOSITION:default") == "1",
                });
                break;

            case "subtitle":
                info.Subtitles.Add(new SubtitleStreamInfo
                {
                    TypeIndex = subIdx++,
                    Codec = Get(s, "codec_name"),
                    Language = Get(s, "TAG:language"),
                    Title = Get(s, "TAG:title"),
                    Default = Get(s, "DISPOSITION:default") == "1",
                });
                break;
        }
    }

    private static string Get(Dictionary<string, string> s, string key)
        => s.TryGetValue(key, out var v) && v != "N/A" ? v : "";

    private static int GetInt(Dictionary<string, string> s, string key)
        => int.TryParse(Get(s, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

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
