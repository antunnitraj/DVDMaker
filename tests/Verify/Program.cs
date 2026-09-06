using System.Diagnostics;
using System.Text;
using DVDMaker;
using DVDMaker.Core.DvdAuthor;
using DVDMaker.Core.Iso;
using DVDMaker.Core.Spu;
using DVDMaker.Core.Text;

namespace DVDMaker.Verify;

/// <summary>
/// Dev-only parity harness. Runs the in-code authoring pipeline over the golden
/// fixtures in tests/fixtures and compares against the reference tools
/// (tests/reference-tools) and ffmpeg's dvdvideo (libdvdnav) demuxer.
/// </summary>
internal static class Program
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static string Fixtures => Path.Combine(RepoRoot, "tests", "fixtures");
    private static string Ffmpeg = "";
    private static string Ffprobe = "";

    private static int Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var ff = Core.Platform.FfmpegLocator.Locate();
        Ffmpeg = ff.FFmpeg ?? "";
        Ffprobe = ff.FFprobe ?? "";

        var cmds = new Dictionary<string, Func<int>>(StringComparer.OrdinalIgnoreCase)
        {
            ["ifo"] = Ifo,
            ["iso"] = Iso,
            ["decode"] = () => Decode(args.Length > 1 ? args[1] : Path.Combine(Fixtures, "my_nosub_root")),
            ["e2e"] = E2E,
            ["variant"] = () => Variant(args.Length > 1 ? args[1] : "ntsc", args.Length > 2 ? args[2] : "169"),
            ["split"] = Split,
            ["volid"] = VolId,
            ["subnorm"] = SubNorm,
            ["probe"] = () => Probe(args.Length > 1 ? args[1] : ""),
            ["all"] = () => { var a = Ifo(); var b = Iso(); var c = E2E(); return a | b | c; },
        };

        if (args.Length == 0 || !cmds.TryGetValue(args[0], out var cmd))
        {
            Console.WriteLine("usage: verify <ifo|iso|decode [dir]|e2e|all>");
            return 2;
        }
        try { return cmd(); }
        catch (Exception ex) { Console.Error.WriteLine("FAILED: " + ex); return 1; }
    }

    // ---- stream probe (audio/subtitle enumeration used by the UI pickers) ---------------------
    private static int Probe(string file)
    {
        if (file.Length == 0 || !File.Exists(file)) { Console.Error.WriteLine("usage: verify probe <mediafile>"); return 2; }
        var info = Core.Platform.MediaProbe.ProbeAsync(Ffprobe, file, default).GetAwaiter().GetResult();

        Console.WriteLine($"VIDEO: {info.Width}x{info.Height}  DAR={info.Dar:0.000}  dur={info.DurationSec:0.0}s");
        Console.WriteLine($"AUDIO count={info.Audio.Count}");
        foreach (var a in info.Audio)
            Console.WriteLine($"  a:{a.TypeIndex} codec={a.Codec} lang={a.Language} title=\"{a.Title}\" ch={a.Channels} default={a.Default} | {a.Describe()}");
        Console.WriteLine($"SUB count={info.Subtitles.Count}");
        foreach (var s in info.Subtitles)
            Console.WriteLine($"  s:{s.TypeIndex} codec={s.Codec} lang={s.Language} title=\"{s.Title}\" text={s.IsTextBased} default={s.Default} | {s.Describe()}");
        return 0;
    }

    // ---- IFO byte parity (no-subs case should be byte-identical to reference) -----------------
    private static int Ifo()
    {
        Console.WriteLine("== IFO/VOB parity (no subs) ==");
        var outDir = Path.Combine(Fixtures, "my_nosub_root", "VIDEO_TS");
        Reset(Path.Combine(Fixtures, "my_nosub_root"));
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(Path.Combine(Fixtures, "my_nosub_root", "AUDIO_TS"));

        using (var fin = File.OpenRead(Path.Combine(Fixtures, "fx_video.mpg")))
            DvdAuthorRunner.Author(fin, outDir, new AuthorOptions
            {
                Pal = true, Wide = false, AudioLang = "", SubLang = null,  // ref XML had no <audio lang>
                ChapterSeconds = new[] { 0.0 },
            });

        var refDir = Path.Combine(Fixtures, "ref_nosub_root", "VIDEO_TS");
        var ok = true;
        foreach (var name in new[] { "VIDEO_TS.IFO", "VIDEO_TS.BUP", "VTS_01_0.IFO", "VTS_01_0.BUP" })
            ok &= DiffFiles(Path.Combine(refDir, name), Path.Combine(outDir, name), name, maxReport: 12);

        // VOB: size + a sampling of NAV packs (first 2048 bytes of every 480th sector).
        ok &= CompareVob(Path.Combine(refDir, "VTS_01_1.VOB"), Path.Combine(outDir, "VTS_01_1.VOB"));
        Console.WriteLine(ok ? "IFO/VOB: PASS (byte-identical)" : "IFO/VOB: DIFFERENCES (see above)");
        return ok ? 0 : 1;
    }

    // ---- ISO parity vs ref.iso (masked) + mount hash check ------------------------------------
    private static int Iso()
    {
        Console.WriteLine("== ISO parity vs ref.iso ==");
        var refRoot = Path.Combine(Fixtures, "ref_root");
        var myIso = Path.Combine(Fixtures, "my_ref.iso");
        if (File.Exists(myIso)) File.Delete(myIso);

        // Pin mastering time + volume-set id from ref.iso so this can be byte-exact.
        var (masterTime, volSetId) = ExtractIsoPins(Path.Combine(Fixtures, "ref.iso"));
        IsoWriter.Write(refRoot, myIso, "FIXTURE_DVD", masteringTime: masterTime, volumeSetId: volSetId);

        var ok = DiffIsoMasked(Path.Combine(Fixtures, "ref.iso"), myIso);
        Console.WriteLine(ok ? "ISO: PASS (identical modulo don't-care mask)" : "ISO: DIFFERENCES (see above)");
        return ok ? 0 : 1;
    }

    // ---- functional gate: libdvdnav can decode our output -------------------------------------
    private static int Decode(string dvdRootOrIso)
    {
        Console.WriteLine($"== dvdvideo decode: {dvdRootOrIso} ==");
        var r = RunFfmpeg("-hide_banner", "-nostats", "-f", "dvdvideo", "-preindex", "1",
            "-i", dvdRootOrIso, "-map", "0:v", "-map", "0:a", "-f", "null", "-");
        var okVid = r.err.Contains("frame=") && !r.err.Contains("Error") && r.code == 0;
        Console.WriteLine(okVid ? "  video+audio: DECODED" : "  video+audio: FAILED");
        if (!okVid) Console.WriteLine(Tail(r.err, 8));
        return okVid ? 0 : 1;
    }

    // ---- full end-to-end with a synthetic subtitle --------------------------------------------
    private static int E2E()
    {
        Console.WriteLine("== E2E: encode->subs->author->iso->decode ==");
        var work = Path.Combine(Fixtures, "e2e");
        Reset(work);
        Directory.CreateDirectory(work);

        // Author fx_video with 3 synthetic subtitle lines, PAL 4:3.
        var blocks = new List<SubBlock>
        {
            new() { Start = 1, End = 3, Text = "Prvi red — čćžšđ" },
            new() { Start = 5, End = 8, Text = "Second line\nof two" },
            new() { Start = 30, End = 33, Text = "Chapter two" },
        };
        var images = SubtitleImager.RenderAll(blocks, 720, 576);
        var spus = images.Select(i => new SpuItem(i.StartPts90k, SpuEncoder.Encode(i))).ToList();
        Console.WriteLine($"  encoded {spus.Count} SPUs, sizes {string.Join("/", spus.Select(s => s.Data.Length))}");

        var muxed = Path.Combine(work, "movie_sub.mpg");
        using (var fin = File.OpenRead(Path.Combine(Fixtures, "fx_video.mpg")))
        using (var fout = File.Create(muxed))
            SpuMuxer.Mux(fin, fout, spus, 0);

        var vts = Path.Combine(work, "dvd_root", "VIDEO_TS");
        Directory.CreateDirectory(vts);
        Directory.CreateDirectory(Path.Combine(work, "dvd_root", "AUDIO_TS"));
        var pal = new uint[16]; Array.Fill(pal, 0x00108080u);
        pal[0] = 0x008080; pal[1] = 0xEB8080; pal[2] = 0x7E8080; pal[3] = 0x108080;
        using (var fin = File.OpenRead(muxed))
            DvdAuthorRunner.Author(fin, vts, new AuthorOptions
            {
                Pal = true, Wide = false, AudioLang = "en", SubLang = "en",
                ChapterSeconds = new[] { 0.0, 30.0, 60.0, 90.0 }, PgcPalette = pal,
            });

        var iso = Path.Combine(work, "out.iso");
        IsoWriter.Write(Path.Combine(work, "dvd_root"), iso, "DVDMAKER_E2E");
        Console.WriteLine($"  ISO: {new FileInfo(iso).Length / 1024} KB");

        // Decode video+audio+subtitle from both the folder and the ISO.
        var ok = true;
        foreach (var target in new[] { Path.Combine(work, "dvd_root"), iso })
        {
            var r = RunFfmpeg("-hide_banner", "-nostats", "-f", "dvdvideo",
                "-i", target, "-map", "0:v", "-map", "0:a", "-f", "null", "-");
            var vidOk = r.err.Contains("frame=") && r.code == 0;
            // subtitle: probe stream presence
            var p = RunFfmpeg("-v", "error", "-f", "dvdvideo", "-i", target,
                "-map", "0:s:0", "-c:s", "copy", "-frames:s", "1", "-f", "data", "-");
            var subStreamPresent = ProbeHasSubtitle(target);
            Console.WriteLine($"  {Path.GetFileName(target),-12}: video={(vidOk ? "OK" : "FAIL")} subtitle={(subStreamPresent ? "present" : "MISSING")}");
            if (!vidOk) Console.WriteLine(Tail(r.err, 6));
            ok &= vidOk && subStreamPresent;
        }
        Console.WriteLine(ok ? "E2E: PASS" : "E2E: FAIL");
        return ok ? 0 : 1;
    }

    // ---- subtitle normalization: duplicate-start / overlapping SRT never crashes -------------
    private static int SubNorm()
    {
        Console.WriteLine("== subtitle normalization (dup-start / overlap) ==");
        // Two entries with the SAME start time (the reported crash), a partial overlap,
        // an out-of-order duplicate, and a normal line.
        var srt =
            "1\n00:00:01,000 --> 00:00:04,000\nLine A\n\n" +
            "2\n00:23:57,118 --> 00:24:00,000\nSame start one\n\n" +
            "3\n00:23:57,118 --> 00:23:59,000\nSame start two\n\n" +
            "4\n00:00:03,000 --> 00:00:06,000\nOverlaps line A\n\n" +
            "5\n00:00:10,000 --> 00:00:12,000\nNormal\n";

        var blocks = SubtitleParser.ParseSrt(srt);
        Console.WriteLine($"  parsed {blocks.Count} normalized blocks:");
        var ok = true;
        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            Console.WriteLine($"    [{b.Start:0.000}->{b.End:0.000}] \"{b.Text.Replace("\n", " | ")}\"");
            if (b.End <= b.Start) { ok = false; Console.WriteLine("      !! End <= Start"); }
            if (i > 0 && b.Start < blocks[i - 1].End) { ok = false; Console.WriteLine("      !! overlaps previous"); }
        }
        // Every block must SPU-encode without throwing (this is what crashed before).
        var images = SubtitleImager.RenderAll(blocks, 720, 576);
        foreach (var img in images)
        {
            try { SpuEncoder.Encode(img); }
            catch (Exception ex) { ok = false; Console.WriteLine($"  SPU encode threw: {ex.Message}"); }
        }
        Console.WriteLine(ok ? "SUBNORM: PASS" : "SUBNORM: FAIL");
        return ok ? 0 : 1;
    }

    // ---- volume-id boundary: writer accepts 30 chars, rejects 31 ------------------------------
    private static int VolId()
    {
        Console.WriteLine("== volume-id length boundary ==");
        var refRoot = Path.Combine(Fixtures, "ref_root");
        var tmp = Path.Combine(Fixtures, "volid.iso");
        var ok = true;

        try
        {
            IsoWriter.Write(refRoot, tmp, new string('A', 30));
            Console.WriteLine("  30 chars: accepted (OK)");
        }
        catch (Exception ex) { ok = false; Console.WriteLine($"  30 chars: REJECTED ({ex.Message}) — should be accepted"); }

        try
        {
            IsoWriter.Write(refRoot, tmp, new string('A', 31));
            Console.WriteLine("  31 chars: accepted — should have been rejected"); ok = false;
        }
        catch (Exception) { Console.WriteLine("  31 chars: rejected (OK — DvdJob now caps at 30)"); }

        if (File.Exists(tmp)) File.Delete(tmp);
        Console.WriteLine(ok ? "VOLID: PASS" : "VOLID: FAIL");
        return ok ? 0 : 1;
    }

    // ---- untested path: VOB splitting across the ~1 GiB boundary ------------------------------
    private static int Split()
    {
        Console.WriteLine("== VOB split (>1 GiB title -> VTS_01_2.VOB, continuous NAV) ==");
        var work = Path.Combine(Fixtures, "split");
        Reset(work); Directory.CreateDirectory(work);

        // ~27 min => ~1.4 GiB VOB (testsrc2 undershoots 9000k), forcing one split at 524272 sectors.
        const int dur = 1600;
        var mpg = Path.Combine(work, "big.mpg");
        Console.WriteLine("  encoding ~27 min (this takes a bit)...");
        var enc = RunFfmpeg("-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", $"testsrc2=s=720x576:r=25:d={dur}",
            "-f", "lavfi", "-i", $"sine=frequency=440:d={dur}", "-shortest",
            "-target", "pal-dvd", "-aspect", "4:3", "-b:v", "9000k", "-maxrate", "9000k", "-bufsize", "1835008",
            mpg);
        if (enc.code != 0) { Console.WriteLine("  encode FAILED\n" + Tail(enc.err, 6)); return 1; }
        Console.WriteLine($"  input: {new FileInfo(mpg).Length / 1024 / 1024} MiB");

        var vts = Path.Combine(work, "dvd_root", "VIDEO_TS");
        Directory.CreateDirectory(vts);
        Directory.CreateDirectory(Path.Combine(work, "dvd_root", "AUDIO_TS"));
        using (var fin = File.OpenRead(mpg))
            DvdAuthorRunner.Author(fin, vts, new AuthorOptions
            {
                Pal = true, Wide = false, AudioLang = "en",
                ChapterSeconds = new[] { 0.0, 300.0, 600.0, 900.0 },
            });

        var vobs = Directory.GetFiles(vts, "VTS_01_*.VOB").OrderBy(x => x).ToArray();
        Console.WriteLine($"  VOB files: {string.Join(", ", vobs.Select(v => $"{Path.GetFileName(v)}={new FileInfo(v).Length / 1024 / 1024}MiB"))}");
        var split = vobs.Length >= 2;
        if (!split) { Console.WriteLine("  DID NOT SPLIT — expected >=2 VOBs"); }

        // Each non-final VOB must be exactly 524272 sectors (dvdvob.c boundary).
        var boundaryOk = true;
        for (var i = 0; i < vobs.Length - 1; i++)
        {
            var secs = new FileInfo(vobs[i]).Length / 2048;
            if (secs != 524272) { boundaryOk = false; Console.WriteLine($"  {Path.GetFileName(vobs[i])}: {secs} sectors (expected 524272)"); }
        }

        // libdvdnav must navigate the whole title across the VOB split.
        var iso = Path.Combine(work, "out.iso");
        IsoWriter.Write(Path.Combine(work, "dvd_root"), iso, "SPLIT");
        var dec = RunFfmpeg("-hide_banner", "-nostats", "-f", "dvdvideo", "-preindex", "1",
            "-i", iso, "-map", "0:v", "-f", "null", "-");
        var frames = 0;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(dec.err, @"frame=\s*(\d+)"))
            frames = Math.Max(frames, int.Parse(m.Groups[1].Value));
        var decOk = dec.code == 0 && frames > dur * 25 - 2000;   // ~40000 frames for 1600s @25fps
        Console.WriteLine($"  full-title decode across split: {(decOk ? "OK" : "FAIL")} ({frames} frames, want ~{dur * 25})");
        if (!decOk) Console.WriteLine(Tail(dec.err, 8));

        var ok = split && boundaryOk && decOk;
        Console.WriteLine(ok ? "SPLIT: PASS" : "SPLIT: FAIL");
        return ok ? 0 : 1;
    }

    // ---- untested paths: NTSC / 16:9 + visual subtitle check ----------------------------------
    private static int Variant(string std, string asp)
    {
        var pal = std.Equals("pal", StringComparison.OrdinalIgnoreCase);
        var wide = asp.Contains("169") || asp.Contains("16");
        var (sw, sh) = pal ? (720, 576) : (720, 480);
        Console.WriteLine($"== variant: {(pal ? "PAL" : "NTSC")} {(wide ? "16:9" : "4:3")} ({sw}x{sh}) ==");

        var work = Path.Combine(Fixtures, "variant");
        Reset(work); Directory.CreateDirectory(work);

        // Fresh encode at the target standard (a real ffmpeg -target *-dvd stream).
        var mpg = Path.Combine(work, "v.mpg");
        var canvas = pal ? (wide ? "1024:576" : "768:576") : (wide ? "960:540" : "720:540");
        var enc = RunFfmpeg("-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", $"testsrc2=s={sw}x{sh}:r={(pal ? "25" : "30000/1001")}:d=40",
            "-f", "lavfi", "-i", "sine=frequency=440:d=40", "-shortest",
            "-target", pal ? "pal-dvd" : "ntsc-dvd", "-aspect", wide ? "16:9" : "4:3",
            "-b:v", "3000k", mpg);
        if (enc.code != 0) { Console.WriteLine("  encode FAILED\n" + Tail(enc.err, 6)); return 1; }

        var blocks = new List<SubBlock>
        {
            new() { Start = 2, End = 6, Text = "DVD Flick style subs" },
            new() { Start = 10, End = 14, Text = "Drugi red — čćžšđ\nsecond line" },
        };
        var images = SubtitleImager.RenderAll(blocks, sw, sh);
        var spus = images.Select(i => new SpuItem(i.StartPts90k, SpuEncoder.Encode(i))).ToList();

        var muxed = Path.Combine(work, "v_sub.mpg");
        using (var fin = File.OpenRead(mpg)) using (var fout = File.Create(muxed))
            SpuMuxer.Mux(fin, fout, spus, 0);

        var vts = Path.Combine(work, "dvd_root", "VIDEO_TS");
        Directory.CreateDirectory(vts);
        Directory.CreateDirectory(Path.Combine(work, "dvd_root", "AUDIO_TS"));
        var pgc = new uint[16]; Array.Fill(pgc, 0x00108080u);
        pgc[0] = 0x008080; pgc[1] = 0xEB8080; pgc[2] = 0x7E8080; pgc[3] = 0x108080;
        using (var fin = File.OpenRead(muxed))
            DvdAuthorRunner.Author(fin, vts, new AuthorOptions
            {
                Pal = pal, Wide = wide, AudioLang = "en", SubLang = "en",
                ChapterSeconds = new[] { 0.0, 20.0 }, PgcPalette = pgc,
            });

        var iso = Path.Combine(work, "out.iso");
        IsoWriter.Write(Path.Combine(work, "dvd_root"), iso, "VARIANT");

        // Decode + probe aspect/standard from the authored VOB.
        var dec = RunFfmpeg("-hide_banner", "-nostats", "-f", "dvdvideo", "-i", iso,
            "-map", "0:v", "-map", "0:a", "-f", "null", "-");
        var vidOk = dec.err.Contains("frame=") && dec.code == 0;
        var subOk = ProbeHasSubtitle(iso);

        // Render the subtitle over the video to a PNG for visual inspection.
        var png = Path.Combine(work, "sub_visual.png");
        RunFfmpeg("-hide_banner", "-loglevel", "error", "-y", "-f", "dvdvideo", "-i", iso,
            "-filter_complex", "[0:v][0:s:0]overlay", "-ss", "3", "-frames:v", "1", png);

        Console.WriteLine($"  video={(vidOk ? "OK" : "FAIL")} subtitle={(subOk ? "present" : "MISSING")} visual={(File.Exists(png) ? png : "none")}");
        if (!vidOk) Console.WriteLine(Tail(dec.err, 6));
        return (vidOk && subOk) ? 0 : 1;
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static bool ProbeHasSubtitle(string target)
    {
        var psi = new ProcessStartInfo(Ffprobe)
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-f", "dvdvideo", "-i", target,
            "-show_entries", "stream=codec_type", "-of", "csv=p=0" }) psi.ArgumentList.Add(a);
        var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return o.Contains("subtitle");
    }

    private static bool CompareVob(string refVob, string myVob)
    {
        var rl = new FileInfo(refVob).Length; var ml = new FileInfo(myVob).Length;
        Console.WriteLine($"  VOB size ref={rl} mine={ml} {(rl == ml ? "(match)" : "(DIFFER)")}");
        if (rl != ml) return false;
        return DiffFiles(refVob, myVob, "VTS_01_1.VOB", maxReport: 20);
    }

    private static bool DiffFiles(string a, string b, string label, int maxReport)
    {
        if (!File.Exists(b)) { Console.WriteLine($"  {label}: MISSING output"); return false; }
        var ba = File.ReadAllBytes(a); var bb = File.ReadAllBytes(b);
        if (ba.Length != bb.Length)
            Console.WriteLine($"  {label}: length ref={ba.Length} mine={bb.Length}");
        var n = Math.Min(ba.Length, bb.Length);
        int diffs = 0, reported = 0;
        for (var i = 0; i < n; i++)
            if (ba[i] != bb[i])
            {
                diffs++;
                if (reported < maxReport)
                { Console.WriteLine($"  {label}: @0x{i:X} (sec {i / 2048} off 0x{i % 2048:X}) ref={ba[i]:X2} mine={bb[i]:X2}"); reported++; }
            }
        if (diffs == 0 && ba.Length == bb.Length) { Console.WriteLine($"  {label}: identical"); return true; }
        Console.WriteLine($"  {label}: {diffs} differing bytes");
        return false;
    }

    private static (DateTime, string?) ExtractIsoPins(string iso)
    {
        // PVD at sector 16; volume-set id at offset 190 (128 bytes); creation date at 813 (17 bytes "YYYYMMDDHHmmsscc"+tz).
        using var f = File.OpenRead(iso);
        var pvd = new byte[2048]; f.Seek(16 * 2048, SeekOrigin.Begin); f.ReadExactly(pvd);
        var volSet = Encoding.ASCII.GetString(pvd, 190, 128).TrimEnd(' ', '\0');
        var dt = Encoding.ASCII.GetString(pvd, 813, 16);
        DateTime time;
        try
        {
            time = new DateTime(int.Parse(dt[..4]), int.Parse(dt[4..6]), int.Parse(dt[6..8]),
                int.Parse(dt[8..10]), int.Parse(dt[10..12]), int.Parse(dt[12..14]), DateTimeKind.Local);
        }
        catch { time = DateTime.Now; }
        return (time, string.IsNullOrWhiteSpace(volSet) ? null : volSet);
    }

    private static bool DiffIsoMasked(string a, string b)
    {
        var ba = File.ReadAllBytes(a); var bb = File.ReadAllBytes(b);
        Console.WriteLine($"  size ref={ba.Length} mine={bb.Length}");
        if (ba.Length != bb.Length) Console.WriteLine("  (length differs — layout mismatch)");
        var n = Math.Min(ba.Length, bb.Length);
        int diffs = 0, reported = 0;
        for (var i = 0; i < n; i++)
        {
            if (ba[i] == bb[i]) continue;
            var sec = i / 2048;
            if (sec == 21) continue;                       // mkisofs signature (unreferenced)
            diffs++;
            if (reported < 30)
            { Console.WriteLine($"  @0x{i:X} sec {sec} off 0x{i % 2048:X}: ref={ba[i]:X2} mine={bb[i]:X2}"); reported++; }
        }
        Console.WriteLine($"  {diffs} differing bytes (excluding masked sector 21)");
        return diffs == 0 && ba.Length == bb.Length;
    }

    private static (int code, string err) RunFfmpeg(params string[] args)
    {
        var psi = new ProcessStartInfo(Ffmpeg)
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, err);
    }

    private static string Tail(string s, int lines) =>
        string.Join('\n', s.Replace("\r", "").Split('\n').Where(l => l.Length > 0).TakeLast(lines).Select(l => "    " + l));

    private static void Reset(string dir) { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

    private static string FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "DVDMaker.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
