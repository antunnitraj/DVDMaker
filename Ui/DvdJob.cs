using System.Globalization;
using DVDMaker.Core.DvdAuthor;
using DVDMaker.Core.Iso;
using DVDMaker.Core.Platform;
using DVDMaker.Core.Spu;
using DVDMaker.Core.Text;

namespace DVDMaker.Ui;

public enum TvStandard { Pal, Ntsc }
public enum AspectMode { Auto, Standard43, Wide169 }

public sealed class DvdOptions
{
    public string VideoPath = "";
    public string? SubtitlePath;
    public string OutputIso = "";
    public TvStandard Standard = TvStandard.Pal;
    public AspectMode Aspect = AspectMode.Auto;

    // -1 => let ffmpeg pick the default audio; otherwise the 0-based index among the input's
    // audio streams to map (ffmpeg 0:a:N).
    public int AudioStreamIndex = -1;

    // >= 0 => extract this 0-based subtitle stream (ffmpeg 0:s:N) from the video and burn it in.
    // Takes precedence over SubtitlePath.
    public int EmbeddedSubIndex = -1;
}

/// <summary>
/// The whole build: ffmpeg (the only external tool) encodes to a DVD-compliant
/// MPEG-2 program stream; everything after that happens in-process — subtitle
/// rendering + SPU muxing (spumux port), VIDEO_TS authoring (dvdauthor port),
/// and ISO/UDF mastering (mkisofs clone).
/// </summary>
public sealed class DvdBuilder
{
    // Usable DVD-5 capacity (decimal 4.7 GB) with a safety margin for filesystem overhead.
    private const double Dvd5Bytes = 4_700_000_000.0;
    private const double SafetyMargin = 0.95;
    private const int AudioKbps = 448;
    private const int MaxVideoKbps = 9000;

    // Chapter every 5 minutes — lets the player's skip buttons work; no UI knob.
    private const double ChapterEverySec = 300;

    // PGC subpicture palette: entries 0..3 = our subtitle classes
    // (transparent background, white text, gray anti-alias, black outline),
    // converted with the video-range BT.601 formulas the reference tools use.
    private static readonly uint[] PgcPalette = BuildPalette();

    private readonly FfmpegPaths _ff;

    public event Action<string>? Log;
    public event Action<string, double>? Stage;   // stage name, 0..1 (-1 = indeterminate)

    public DvdBuilder(FfmpegPaths ffmpeg) => _ff = ffmpeg;

    private void L(string s) => Log?.Invoke(s);
    private void S(string stage, double frac) => Stage?.Invoke(stage, frac);

    public async Task BuildAsync(DvdOptions o, CancellationToken ct)
    {
        if (!_ff.Found) throw new InvalidOperationException("FFmpeg was not found.");
        if (!File.Exists(o.VideoPath)) throw new FileNotFoundException("Video file not found.", o.VideoPath);
        if (string.IsNullOrWhiteSpace(o.OutputIso)) throw new InvalidOperationException("No output ISO path was set.");
        if (o.SubtitlePath != null && !File.Exists(o.SubtitlePath))
            throw new FileNotFoundException("Subtitle file not found.", o.SubtitlePath);

        var work = Path.Combine(Path.GetTempPath(), "DVDMaker", "job_" + Path.GetRandomFileName().Replace(".", ""));
        Directory.CreateDirectory(work);
        L($"Working folder: {work}");

        try
        {
            // ---- probe --------------------------------------------------------------------
            S("Analyzing video", -1);
            var info = await MediaProbe.ProbeAsync(_ff.FFprobe!, o.VideoPath, ct);
            L($"Source: {info.Width}x{info.Height}, {(info.DurationSec > 0 ? $"{info.DurationSec:0.0}s" : "unknown length")}, DAR {info.Dar:0.000}");
            if (!info.HasVideo)
                throw new InvalidOperationException("The selected file has no video track that can be put on a DVD.");
            if (info.DurationSec <= 0)
                L("WARNING: could not read the video duration — using a default bitrate.");

            var pal = o.Standard == TvStandard.Pal;
            var wide = o.Aspect switch
            {
                AspectMode.Wide169 => true,
                AspectMode.Standard43 => false,
                _ => info.Dar >= 1.5,
            };
            L($"Target: {(pal ? "PAL" : "NTSC")} DVD-Video, {(wide ? "16:9 widescreen" : "4:3 standard")}");

            var (canvasW, canvasH, storeW, storeH) = Geometry(pal, wide);
            var kbps = Math.Clamp(ComputeBitrate(info.DurationSec), 500, MaxVideoKbps);
            L($"Video bitrate: {kbps} kbps MPEG-2  +  AC-3 {AudioKbps} kbps @ 48 kHz");

            if (o.AudioStreamIndex >= 0 && o.AudioStreamIndex < info.Audio.Count)
                L($"Audio: using track #{o.AudioStreamIndex + 1} — {info.Audio[o.AudioStreamIndex].Describe()}");

            // ---- stage 1: encode (ffmpeg) ---------------------------------------------------
            var movie = Path.Combine(work, "movie.mpg");
            S("Encoding video", 0);
            await EncodeAsync(o.VideoPath, movie, pal, wide, canvasW, canvasH, storeW, storeH, kbps,
                o.AudioStreamIndex, info.DurationSec, work, ct);

            // ---- stage 2: subtitles (in-process spumux) --------------------------------------
            var subPath = await ResolveSubtitleAsync(o, work, ct);
            var hasSubs = false;
            if (subPath != null)
            {
                S("Rendering subtitles", -1);
                var spus = await BuildSpusAsync(subPath, storeW, storeH, work, ct);
                if (spus.Count > 0)
                {
                    S("Adding subtitles", 0);
                    var muxed = Path.Combine(work, "movie_sub.mpg");
                    await Task.Run(() =>
                    {
                        using var fin = File.OpenRead(movie);
                        using var fout = File.Create(muxed);
                        SpuMuxer.Mux(fin, fout, spus, 0, f => S("Adding subtitles", f), ct);
                    }, ct);
                    File.Delete(movie);
                    movie = muxed;
                    hasSubs = true;
                    L($"Subtitles muxed as a selectable stream ({spus.Count} lines).");
                }
                else
                {
                    L("WARNING: no subtitle lines found — the DVD will have no subtitles.");
                }
            }

            // ---- stage 3: author VIDEO_TS (in-process dvdauthor) -----------------------------
            S("Authoring DVD", 0);
            var dvdRoot = Path.Combine(work, "dvd_root");
            var videoTs = Path.Combine(dvdRoot, "VIDEO_TS");
            Directory.CreateDirectory(videoTs);
            Directory.CreateDirectory(Path.Combine(dvdRoot, "AUDIO_TS"));

            var chapters = new List<double> { 0.0 };
            for (var t = ChapterEverySec; t < info.DurationSec - 30; t += ChapterEverySec)
                chapters.Add(t);
            if (chapters.Count > 1) L($"Chapter marks every {ChapterEverySec / 60:0} min ({chapters.Count} chapters).");

            await Task.Run(() =>
            {
                using var fin = File.OpenRead(movie);
                DvdAuthorRunner.Author(fin, videoTs, new AuthorOptions
                {
                    Pal = pal,
                    Wide = wide,
                    AudioLang = "en",
                    SubLang = hasSubs ? "en" : null,
                    ChapterSeconds = chapters,
                    PgcPalette = PgcPalette,
                }, f => S("Authoring DVD", f), ct);
            }, ct);
            File.Delete(movie);   // free ~4 GB before mastering

            // ---- stage 4: master ISO (in-process mkisofs clone) ------------------------------
            S("Mastering ISO", 0);
            var fullOut = Path.GetFullPath(o.OutputIso);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            var tmpIso = Path.Combine(work, "out.iso");
            await Task.Run(() =>
                IsoWriter.Write(dvdRoot, tmpIso, SanitizeLabel(Path.GetFileNameWithoutExtension(o.OutputIso)),
                    progress: f => S("Mastering ISO", f), ct: ct), ct);

            var size = new FileInfo(tmpIso).Length;
            L($"ISO size: {size / 1024 / 1024} MB");
            if (size > Dvd5Bytes)
                L("WARNING: larger than a single-layer DVD-5 — burn to a dual-layer disc.");
            File.Move(tmpIso, fullOut, overwrite: true);

            S("Done", 1);
            L($"SUCCESS — ISO written to: {fullOut}");
        }
        finally
        {
            try { Directory.Delete(work, true); }
            catch { L("(could not remove the temporary working folder — safe to delete yourself)"); }
        }
    }

    // ---- encode -----------------------------------------------------------------------------

    private static (int cw, int ch, int sw, int sh) Geometry(bool pal, bool wide)
    {
        if (!pal) return wide ? (960, 540, 720, 480) : (720, 540, 720, 480);
        return wide ? (1024, 576, 720, 576) : (768, 576, 720, 576);
    }

    private static int ComputeBitrate(double durationSec)
    {
        if (durationSec <= 0) return 6000;
        var bits = Dvd5Bytes * 8.0 * SafetyMargin;
        return (int)Math.Floor(bits / durationSec / 1000.0) - AudioKbps - 50;
    }

    private async Task EncodeAsync(string input, string output, bool pal, bool wide,
        int cw, int ch, int sw, int sh, int kbps, int audioIndex, double durationSec, string work, CancellationToken ct)
    {
        // De-anamorph, fit into a display-shaped square-pixel canvas, squash to the DVD raster.
        var vf = "scale=iw*sar:ih,setsar=1," +
                 $"scale={cw}:{ch}:force_original_aspect_ratio=decrease," +
                 $"pad={cw}:{ch}:(ow-iw)/2:(oh-ih)/2:color=black," +
                 $"scale={sw}:{sh},setsar=1";

        var args = new List<string> { "-y", "-i", input, "-threads", "0" };

        // When a specific audio track is requested, map it explicitly (0:V:0 picks the real
        // video, skipping any cover-art picture). Otherwise let ffmpeg auto-select its defaults.
        if (audioIndex >= 0)
        {
            args.Add("-map"); args.Add("0:V:0");
            args.Add("-map"); args.Add($"0:a:{audioIndex}");
        }

        args.AddRange(new[]
        {
            "-target", pal ? "pal-dvd" : "ntsc-dvd",
            "-aspect", wide ? "16:9" : "4:3",
            "-vf", vf,
            "-b:v", $"{kbps}k", "-maxrate", "9000k", "-bufsize", "1835008",
            "-b:a", $"{AudioKbps}k",
            "-progress", "pipe:1", "-nostats", output,
        });

        L("> ffmpeg " + Proc.Display(args));
        var r = await Proc.RunAsync(_ff.FFmpeg!, args,
            onStdoutLine: MakeProgressParser(durationSec), workingDir: work, ct: ct);
        if (r.ExitCode != 0)
        {
            L(Tail(r.StdErr, 25));
            throw new Exception($"FFmpeg failed (exit code {r.ExitCode}). See the log for details.");
        }
    }

    // ffmpeg -progress: out_time_us / out_time_ms are both MICROSECONDS (the _ms name is a
    // known trap); pre-4.1 builds emit only out_time.
    private Action<string> MakeProgressParser(double durationSec)
    {
        return line =>
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) return;
            var key = line[..eq];
            var val = line[(eq + 1)..];

            if (key == "progress" && val == "end") { S("Encoding video", 1); return; }

            double sec = -1;
            if (key is "out_time_us" or "out_time_ms")
            {
                if (long.TryParse(val, out var us)) sec = us / 1_000_000.0;
            }
            else if (key == "out_time")
            {
                var parts = val.Trim().Split(':');
                if (parts.Length == 3
                    && int.TryParse(parts[0], out var hh) && int.TryParse(parts[1], out var mm)
                    && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ss))
                    sec = hh * 3600 + mm * 60 + ss;
            }

            if (sec >= 0 && durationSec > 0)
                S("Encoding video", Math.Clamp(sec / durationSec, 0, 1));
        };
    }

    // ---- subtitles ----------------------------------------------------------------------------

    // Turns the chosen subtitle source into a local file the renderer can read: an embedded
    // track is extracted to SRT; an external file is used as-is. Returns null for "no subtitles".
    private async Task<string?> ResolveSubtitleAsync(DvdOptions o, string work, CancellationToken ct)
    {
        if (o.EmbeddedSubIndex >= 0)
        {
            S("Extracting subtitles", -1);
            var extracted = Path.Combine(work, "embedded.srt");
            L($"Extracting embedded subtitle track #{o.EmbeddedSubIndex}…");
            var r = await Proc.RunAsync(_ff.FFmpeg!, new[]
            {
                "-y", "-loglevel", "error",
                "-i", o.VideoPath,
                "-map", $"0:s:{o.EmbeddedSubIndex}",
                "-c:s", "srt",
                extracted,
            }, ct: ct);

            if (r.ExitCode == 0 && File.Exists(extracted) && new FileInfo(extracted).Length > 0)
                return extracted;

            L("WARNING: couldn't extract that subtitle track (image-based tracks like PGS/VobSub " +
              "can't be converted to text) — building without subtitles.");
            return null;
        }

        return o.SubtitlePath;   // external file, or null for none
    }

    private async Task<List<SpuItem>> BuildSpusAsync(string subPath, int rasterW, int rasterH,
        string work, CancellationToken ct)
    {
        string srtText;
        if (subPath.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
        {
            srtText = Subtitles.ReadTextDetect(subPath);
        }
        else
        {
            // Convert .ass/.ssa/.sub etc. to SubRip with ffmpeg.
            var conv = Path.Combine(work, "converted.srt");
            var r = await Proc.RunAsync(_ff.FFmpeg!, new[] { "-y", "-i", subPath, conv }, ct: ct);
            if (r.ExitCode != 0 || !File.Exists(conv))
            {
                L("WARNING: could not read the subtitle file.");
                return new List<SpuItem>();
            }
            srtText = Subtitles.ReadTextDetect(conv);
        }

        var blocks = SubtitleParser.ParseSrt(srtText);
        if (blocks.Count == 0) return new List<SpuItem>();

        L($"Rendering {blocks.Count} subtitle images ({SubtitleImager.DefaultFont} {SubtitleImager.DefaultFontSize} bold, DVD Flick style)…");
        return await Task.Run(() =>
        {
            var images = SubtitleImager.RenderAll(blocks, rasterW, rasterH);
            var spus = new List<SpuItem>(images.Count);
            foreach (var img in images)
            {
                ct.ThrowIfCancellationRequested();
                if (img.EndPts90k <= img.StartPts90k) continue;   // never crash on a stray zero-length line
                spus.Add(new SpuItem(img.StartPts90k, SpuEncoder.Encode(img)));
            }
            return spus;
        }, ct);
    }

    // ---- misc ---------------------------------------------------------------------------------

    // Video-range BT.601 (identical to the reference tools' rgb.h formulas).
    private static uint YCrCb(int r, int g, int b)
    {
        var y = (257 * r + 504 * g + 98 * b + 16500) / 1000;
        var cr = (439 * r - 368 * g - 71 * b + 128500) / 1000;
        var cb = (-148 * r - 291 * g + 439 * b + 128500) / 1000;
        return (uint)((y << 16) | (cr << 8) | cb);
    }

    private static uint[] BuildPalette()
    {
        var p = new uint[16];
        Array.Fill(p, 0x00108080u);          // dvdauthor's "unused" slot value
        p[0] = YCrCb(0, 0, 0);               // background (transparent via alpha anyway)
        p[1] = YCrCb(255, 255, 255);         // text
        p[2] = YCrCb(127, 127, 127);         // anti-alias
        p[3] = YCrCb(0, 0, 0);               // outline
        return p;
    }

    private static string SanitizeLabel(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) label = "DVD_VIDEO";
        var chars = label.ToUpperInvariant()
            .Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '_').ToArray();
        var s = new string(chars).Trim('_');
        if (s.Length == 0) s = "DVD_VIDEO";
        // Cap at 30: the UDF volume identifier is a 32-byte dstring (compression-id byte +
        // chars + trailing length byte), so 30 chars is the real limit the ISO writer enforces.
        return s.Length > 30 ? s[..30] : s;
    }

    private static string Tail(string text, int lines)
    {
        var all = text.Replace("\r", "").Split('\n').Where(l => l.Length > 0).ToArray();
        return string.Join(Environment.NewLine, all.Skip(Math.Max(0, all.Length - lines)));
    }
}
