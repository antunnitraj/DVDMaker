// Attribute reconciliation: merge scanned stream properties with declared
// track attributes (warnupdate semantics: first value wins, mismatches are
// remembered but never overwrite), infer defaults, and bind audio/subpicture
// streams to tracks.
//
// Ported from dvdauthor 0.7.2 dvdauthor.c (warnupdate/scanandwarnupdate,
// vobgroup_set_* helpers, inferattr, getsubpmask, setattr; GPL-2+),
// Copyright (C) 2002-2016 the dvdauthor authors.
// This file is part of DVDMaker, licensed GPL-2.0-or-later; see LICENSE.

namespace DVDMaker.Core.DvdAuthor;

internal static class Attributes
{
    /// <summary>
    /// warnupdate (dvdauthor.c:296-331): update *oldval to newval only if unset;
    /// remember mismatches in *warnval (used only to de-duplicate warnings).
    /// Returns true iff a mismatch was found.
    /// </summary>
    private static bool WarnUpdate(ref int oldval, int newval, ref int warnval)
    {
        if (oldval == 0)
        {
            oldval = newval;
            return false;
        }
        if (oldval == newval)
            return false;
        if (warnval != newval)
            warnval = newval; // reference prints a WARN here
        return true;
    }

    // ---- videodesc setters (subset of vobgroup_set_video_attr, dvdauthor.c:371-451) ----

    public static void SetVideoMpeg(VobGroup va, VideoMpeg v)
    {
        int o = (int)va.Vd.Mpeg, w = (int)va.VdWarn.Mpeg;
        WarnUpdate(ref o, (int)v, ref w);
        va.Vd.Mpeg = (VideoMpeg)o; va.VdWarn.Mpeg = (VideoMpeg)w;
    }

    public static void SetVideoFormat(VobGroup va, VideoFormat v)
    {
        int o = (int)va.Vd.Format, w = (int)va.VdWarn.Format;
        WarnUpdate(ref o, (int)v, ref w);
        va.Vd.Format = (VideoFormat)o; va.VdWarn.Format = (VideoFormat)w;
    }

    public static void SetVideoAspect(VobGroup va, VideoAspect v)
    {
        int o = (int)va.Vd.Aspect, w = (int)va.VdWarn.Aspect;
        WarnUpdate(ref o, (int)v, ref w);
        va.Vd.Aspect = (VideoAspect)o; va.VdWarn.Aspect = (VideoAspect)w;
    }

    /// <summary>vobgroup_set_video_framerate (dvdauthor.c:356-366).</summary>
    public static void SetVideoFrameRate(VobGroup va, int rate)
    {
        if (va.Vd.Rate == FrameRateCode.None
            && rate != (int)FrameRateCode.Pal && rate != (int)FrameRateCode.Ntsc)
        {
            // reference warns "not a valid DVD frame rate" and substitutes NTSC
            rate = (int)FrameRateCode.Ntsc;
        }
        int o = (int)va.Vd.Rate, w = (int)va.VdWarn.Rate;
        WarnUpdate(ref o, rate, ref w);
        va.Vd.Rate = (FrameRateCode)o; va.VdWarn.Rate = (FrameRateCode)w;
    }

    /// <summary>VIDEO_RESOLUTION handling from vobgroup_set_video_attr (dvdauthor.c:413-447).</summary>
    public static void SetVideoResolution(VobGroup va, int h, int v)
    {
        VideoRes r;
        if (h > 704)
            r = VideoRes.R720H;
        else if (h > 352)
            r = VideoRes.R704H;
        else if (v >= 384)
            r = VideoRes.R352H;
        else
            r = VideoRes.R352L;
        int o = (int)va.Vd.Res, w = (int)va.VdWarn.Res;
        WarnUpdate(ref o, (int)r, ref w);
        va.Vd.Res = (VideoRes)o; va.VdWarn.Res = (VideoRes)w;

        if (va.Vd.Format == VideoFormat.None)
        {
            if (v % 5 == 0)
                va.Vd.Format = VideoFormat.Ntsc;
            else if (v % 9 == 0)
                va.Vd.Format = VideoFormat.Pal;
        }
    }

    // ---- audiodesc setters (subset of audiodesc_set_audio_attr, dvdauthor.c:453-509) ----

    public static void SetAudioFormat(AudioDesc ad, AudioDesc adwarn, AudioFormat v)
    {
        int o = (int)ad.Format, w = (int)adwarn.Format;
        WarnUpdate(ref o, (int)v, ref w);
        ad.Format = (AudioFormat)o; adwarn.Format = (AudioFormat)w;
    }

    public static void SetAudioQuant(AudioDesc ad, AudioDesc adwarn, AudioQuant v)
    {
        int o = (int)ad.Quant, w = (int)adwarn.Quant;
        WarnUpdate(ref o, (int)v, ref w);
        ad.Quant = (AudioQuant)o; adwarn.Quant = (AudioQuant)w;
    }

    public static void SetAudioDolby(AudioDesc ad, AudioDesc adwarn, bool surround)
    {
        int o = ad.DolbySurround ? 1 : 0, w = adwarn.DolbySurround ? 1 : 0;
        WarnUpdate(ref o, surround ? 1 : 0, ref w);
        ad.DolbySurround = o != 0; adwarn.DolbySurround = w != 0;
    }

    public static void SetAudioChannels(AudioDesc ad, AudioDesc adwarn, int nch)
    {
        int o = ad.Channels, w = adwarn.Channels;
        WarnUpdate(ref o, nch, ref w);
        ad.Channels = o; adwarn.Channels = w;
    }

    public static void SetAudioSampleRate(AudioDesc ad, AudioDesc adwarn, SampleRate v)
    {
        int o = (int)ad.Sample, w = (int)adwarn.Sample;
        WarnUpdate(ref o, (int)v, ref w);
        ad.Sample = (SampleRate)o; adwarn.Sample = (SampleRate)w;
    }

    /// <summary>inferattr (dvdauthor.c:579-584).</summary>
    private static void Infer(ref int a, int def)
    {
        if (a == 0) a = def;
    }

    /// <summary>getsubpmask (dvdauthor.c:586-615): default usage mask of a subpicture stream.</summary>
    public static int GetSubpMask(VideoDesc vd)
    {
        int mask = vd.Aspect == VideoAspect.A16x9 ? 14 : 1;
        switch (vd.Wide)
        {
            case Widescreen.NoLetterbox: mask &= ~4; break;
            case Widescreen.NoPanScan: mask &= ~8; break;
            case Widescreen.Crop: mask |= 2; break;
        }
        return mask;
    }

    /// <summary>set_video_format_attr (dvdauthor.c:617-637).</summary>
    public static void SetVideoFormatAttr(VobGroup va)
    {
        int fmt = (int)va.Vd.Format;
        Infer(ref fmt, (int)va.DefaultVideoFormat);
        va.Vd.Format = (VideoFormat)fmt;
        if (va.Vd.Format == VideoFormat.None)
            throw new InvalidOperationException("no video format specified");
    }

    /// <summary>
    /// setattr (dvdauthor.c:639-992), title (VTYPE_VTS) subset: reconcile scanned
    /// vs declared attributes and bind audio/subpicture streams to tracks.
    /// </summary>
    public static void SetAttr(VobGroup va)
    {
        // default the undetermined settings
        int t = (int)va.Vd.Mpeg; Infer(ref t, (int)VideoMpeg.Mpeg2); va.Vd.Mpeg = (VideoMpeg)t;
        t = (int)va.Vd.Res; Infer(ref t, (int)VideoRes.R720H); va.Vd.Res = (VideoRes)t;
        SetVideoFormatAttr(va);
        t = (int)va.Vd.Aspect; Infer(ref t, (int)VideoAspect.A4x3); va.Vd.Aspect = (VideoAspect)t;
        // check for incompatible combinations of aspect/widescreen settings
        if (va.Vd.Aspect == VideoAspect.A4x3)
        {
            if (va.Vd.Wide == Widescreen.NoLetterbox || va.Vd.Wide == Widescreen.NoPanScan)
                throw new InvalidOperationException(
                    "widescreen conversion should not be set to either noletterbox or nopanscan for 4:3 source material.");
        }
        else
        {
            if (va.Vd.Wide == Widescreen.Crop)
                throw new InvalidOperationException(
                    "widescreen conversion should not be set to crop for 16:9 source material.");
        }

        // collect audio tracks: match scanned streams against declared tracks (dvdauthor.c:690-784)
        for (int i = 0; i < 32; i++)
        {
            int id = (i >> 2) + 1;
            int afmt = (i & 3) + 1; // 1 => AC3, 2 => MPEG audio, 3 => PCM, 4 => DTS
            AudChannel? fad = null;
            bool fnd = false;
            foreach (var vob in va.Vobs)
            {
                fad = vob.AudCh[id - 1 + (afmt - 1) * 8];
                if (fad.AudPts.Count != 0)
                {
                    fnd = true;
                    break;
                }
            }
            if (!fnd)
                continue;

            // do we already know about this stream?
            fnd = false;
            for (int j = 0; j < va.NumAudioTracks; j++)
                if ((int)va.Ad[j].Format == afmt && va.Ad[j].Aid == id)
                {
                    fnd = true;
                    break;
                }
            if (fnd)
                continue;

            int bestmatchcount = -1;
            int matchidx = -1;
            fnd = false;
            for (int j = 0; j < va.NumAudioTracks; j++)
                if (va.Ad[j].Aid == 0)
                {
                    int thismatchcount = 0;
                    // ACMPV(setting, val): skip if a determined value mismatches; count equalities
                    bool mismatch = false;
                    void Cmp(int setting, int val)
                    {
                        if (mismatch) return;
                        if (setting != 0 && val != 0 && setting != val) { mismatch = true; return; }
                        if (setting == val) thismatchcount++;
                    }
                    Cmp((int)va.Ad[j].Format, afmt);
                    Cmp((int)va.Ad[j].Quant, (int)fad!.Ad.Quant);
                    Cmp(va.Ad[j].DolbySurround ? 1 : 0, fad.Ad.DolbySurround ? 1 : 0);
                    Cmp(va.Ad[j].Channels, fad.Ad.Channels);
                    Cmp((int)va.Ad[j].Sample, (int)fad.Ad.Sample);
                    if (mismatch)
                        continue;
                    if (thismatchcount > bestmatchcount)
                    {
                        bestmatchcount = thismatchcount;
                        matchidx = j;
                    }
                    fnd = true;
                }
            int trk;
            if (!fnd)
                trk = va.NumAudioTracks++; // add this stream as a new track
            else
                trk = matchidx;
            va.Ad[trk].Format = (AudioFormat)afmt;
            va.Ad[trk].Aid = id;
            SetAudioQuant(va.Ad[trk], va.AdWarn[trk], fad!.Ad.Quant);
            SetAudioDolby(va.Ad[trk], va.AdWarn[trk], fad.Ad.DolbySurround);
            SetAudioChannels(va.Ad[trk], va.AdWarn[trk], fad.Ad.Channels);
            SetAudioSampleRate(va.Ad[trk], va.AdWarn[trk], fad.Ad.Sample);
        }
        for (int i = 0; i < va.NumAudioTracks; i++)
        {
            // fill in the blanks in the tracks just collected (dvdauthor.c:785-810)
            int fmt = (int)va.Ad[i].Format;
            Infer(ref fmt, (int)AudioFormat.Mp2);
            va.Ad[i].Format = (AudioFormat)fmt;
            int q = (int)va.Ad[i].Quant, ch = va.Ad[i].Channels;
            switch (va.Ad[i].Format)
            {
                case AudioFormat.Ac3:
                case AudioFormat.Dts:
                    Infer(ref q, (int)AudioQuant.Drc);
                    Infer(ref ch, 6);
                    break;
                case AudioFormat.Mp2:
                    Infer(ref q, (int)AudioQuant.Q20);
                    Infer(ref ch, 2);
                    break;
                case AudioFormat.Pcm:
                    Infer(ref ch, 2);
                    Infer(ref q, (int)AudioQuant.Q16);
                    break;
            }
            va.Ad[i].Quant = (AudioQuant)q;
            va.Ad[i].Channels = ch;
            int s = (int)va.Ad[i].Sample;
            Infer(ref s, (int)SampleRate.Khz48);
            va.Ad[i].Sample = (SampleRate)s;
        }

        // subpicture stream binding per PGC (dvdauthor.c:812-935)
        foreach (var pgc in va.AllPgcs)
        {
            int mask = GetSubpMask(va.Vd);
            bool anyset = false;
            for (int m = 0; m < 4; m++)
                if (pgc.SubpMap[0, m] != 0)
                    anyset = true;
            if (!anyset)
            {
                foreach (var src in pgc.Sources)
                {
                    Vob vob = src.Vob;
                    for (int k = 0; k < 32; k++)
                    {
                        if (vob.AudCh[k + 32].AudPts.Count == 0)
                            continue; // subpicture stream not present in the VOB
                        // already referenced by the subpicture table?
                        bool handled = false;
                        for (int l = 0; l < 32 && !handled; l++)
                            for (int m = 0; m < 4; m++)
                                if (pgc.SubpMap[l, m] == 128 + k)
                                {
                                    handled = true;
                                    break;
                                }
                        if (handled)
                            continue;
                        // defined by the vobgroup?
                        bool used = false;
                        for (int l = 0; l < va.NumSubpictureTracks; l++)
                            for (int m = 0; m < 4; m++)
                                if (va.Sp[l].IdMap[m] == 128 + k && pgc.SubpMap[l, m] == 0)
                                {
                                    pgc.SubpMap[l, m] = (byte)(128 + k);
                                    used = true;
                                }
                        if (used)
                            continue;
                        // find an unused subpicture slot
                        int slot = -1;
                        for (int l = 0; l < 32; l++)
                        {
                            bool taken = false;
                            if (l < va.NumSubpictureTracks)
                                for (int m = 0; m < 4; m++)
                                    if (va.Sp[l].IdMap[m] != 0)
                                        taken = true;
                            for (int m = 0; m < 4; m++)
                                if (pgc.SubpMap[l, m] != 0)
                                    taken = true;
                            if (!taken)
                            {
                                slot = l;
                                break;
                            }
                        }
                        if (slot < 0)
                            throw new InvalidOperationException("no free subpicture slot");
                        for (int m = 0; m < 4; m++)
                            pgc.SubpMap[slot, m] = (byte)((mask & (1 << m)) != 0 ? 128 + k : 127);
                    }
                }
            }
            // "noinfer": remove illegal modes, propagate main stream id to unset allowed modes.
            // NOTE the reference reuses the loop variable m inside (dvdauthor.c:878-934), so
            // effectively only the first mode not allowed by the mask triggers one pass.
            for (int m = 0; m < 4; m++)
            {
                if ((mask & (1 << m)) != 0)
                    continue;
                for (int l = 0; l < 32; l++)
                {
                    int mainid = -1;
                    for (int mm = 0; mm < 4; mm++)
                    {
                        if ((mask & (1 << mm)) == 0 && (pgc.SubpMap[l, mm] & 128) == 128)
                        {
                            // illegal for the video characteristics: forcibly remove
                            pgc.SubpMap[l, mm] = 127;
                        }
                        if ((pgc.SubpMap[l, mm] & 128) != 0)
                        {
                            if (mainid == -1)
                                mainid = pgc.SubpMap[l, mm] & 127;
                            else if (mainid >= 0 && mainid != (pgc.SubpMap[l, mm] & 127))
                                mainid = -2;
                        }
                    }
                    if (mainid == -1)
                        continue; // no streams set for this subpicture
                    for (int mm = 0; mm < 4; mm++)
                    {
                        if ((mask & (1 << mm)) == 0)
                            continue;
                        if ((pgc.SubpMap[l, mm] & 128) == 0 && mainid >= 0)
                            pgc.SubpMap[l, mm] = (byte)(128 + mainid);
                    }
                }
                break; // mirror the reference's inner reuse of m: one pass only
            }
        }

        // extend numsubpicturetracks to cover every stream referenced by a PGC (dvdauthor.c:937-951)
        for (int i = 0; i < 32; i++)
        {
            bool fnd = false;
            foreach (var pgc in va.AllPgcs)
                for (int k = 0; k < 4; k++)
                    if (pgc.SubpMap[i, k] != 0)
                        fnd = true;
            if (!fnd)
                continue;
            if (i >= va.NumSubpictureTracks)
                va.NumSubpictureTracks = i + 1;
        }
    }

    // ---- audio gap check used for the cell seamless flag (dvdvob.c:2191-2257) ----

    private static long GetCellAudioPts(VobGroup va, int vcid, int ach, int w)
    {
        Vob v = va.Vobs[(vcid >> 8) - 1];
        AudChannel a = v.AudCh[ach];
        int ai = w != 0 ? a.AudPts.Count - 1 : 0;
        return w != 0 ? a.AudPts[ai].Pts1 : a.AudPts[ai].Pts0;
    }

    private static bool HasAudio(VobGroup va, int vcid, int ach)
    {
        Vob v = va.Vobs[(vcid >> 8) - 1];
        return v.AudCh[ach].AudPts.Count != 0;
    }

    private static long GetCellVideoPts(VobGroup va, int vcid, int w)
    {
        Vob v = va.Vobs[(vcid >> 8) - 1];
        int vi = w != 0 ? v.NumVobus - 1 : 0;
        return w != 0 ? v.Vobus[vi].SectPts1 : v.Vobus[vi].SectPts0;
    }

    private static long CalcAudioDiff(VobGroup va, int vcid, int ach, int w) =>
        GetCellVideoPts(va, vcid, w) - GetCellAudioPts(va, vcid, ach, w);

    /// <summary>calcaudiogap (dvdvob.c:2232-2257).</summary>
    public static int CalcAudioGap(VobGroup va, int vcid0, int vcid1, int ach)
    {
        if (vcid0 == -1 || vcid1 == -1)
            return 0;
        if (vcid1 == vcid0 + 1)
            return 0;
        if ((vcid1 & 255) == 1 && va.Vobs[(vcid0 >> 8) - 1].NumCells == (vcid0 & 255))
        {
            // there is no discontinuity if there is no audio in the second half
            if (!HasAudio(va, vcid1, ach))
                return 0;
            // problems if the second half has audio but the first doesn't
            if (!HasAudio(va, vcid0, ach))
                return 1;
            long g1 = CalcAudioDiff(va, vcid0, ach, 1);
            long g2 = CalcAudioDiff(va, vcid1, ach, 0);
            return g1 != g2 ? 1 : 0;
        }
        return 1; // do not know how to compute the gap: assume discontinuity
    }
}
