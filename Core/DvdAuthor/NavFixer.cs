// Second pass over the written VOB files: build and fill in the NAV packs
// (PCI and DSI packets) for every VOBU, including the DSI seek/search tables.
//
// Ported from dvdauthor 0.7.2 dvdvob.c (FixVobus, getsect, findaudsect,
// findvobubysect, findspuidx, findnextvideo; GPL-2+),
// Copyright (C) 2002-2016 the dvdauthor authors.
// This file is part of DVDMaker, licensed GPL-2.0-or-later; see LICENSE.

namespace DVDMaker.Core.DvdAuthor;

internal static class NavFixer
{
    // various time steps for VOBU offsets needed in the DSI packet, in half seconds (dvdvob.c:49-51)
    private static readonly long[] Timeline = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 20, 60, 120, 240 };

    private const long DvdFfRewHalfSec = 45000; // DVD_FFREW_HALFSEC, dvdvob.c:91

    /// <summary>findnextvideo (dvdvob.c:124-145): next (dir=1) / previous (dir=-1) VOBU with video.</summary>
    private static int FindNextVideo(Vob va, int cur, int dir)
    {
        int numvobus = va.NumVobus;
        switch (dir)
        {
            case 1:
                for (int i = cur + 1; i < numvobus; i++)
                    if (va.Vobus[i].HasVideo)
                        return i;
                return -1;
            case -1:
                for (int i = cur - 1; i > -1; i--)
                    if (va.Vobus[i].HasVideo)
                        return i;
                return -1;
            default:
                return -1;
        }
    }

    /// <summary>findaudsect (dvdvob.c:147-167): audpts entry that includes pts0..pts1, or -1.</summary>
    private static int FindAudSect(Vob va, int aind, long pts0, long pts1)
    {
        AudChannel ach = va.AudCh[aind];
        int l = 0, h = ach.AudPts.Count - 1;
        if (h < l)
            return -1;
        while (h > l)
        {
            int m = (l + h + 1) / 2;
            if (pts0 < ach.AudPts[m].Pts0)
                h = m - 1;
            else
                l = m;
        }
        if (ach.AudPts[l].Pts0 > pts1)
            return -1;
        return ach.AudPts[l].ASect;
    }

    /// <summary>findvobubysect (dvdvob.c:169-186): index of the VOBU spanning the sector.</summary>
    private static int FindVobuBySect(Vob va, int sect)
    {
        int l = 0, h = va.NumVobus - 1;
        if (h < 0)
            return -1;
        if (sect < va.Vobus[0].Sector)
            return -1;
        while (l < h)
        {
            int m = (l + h + 1) / 2;
            if (sect < va.Vobus[m].Sector)
                h = m - 1;
            else
                l = m;
        }
        return l;
    }

    /// <summary>findspuidx (dvdvob.c:188-203): index of the subpicture packet spanning pts0.</summary>
    private static int FindSpuIdx(Vob va, int ach, long pts0)
    {
        int l = 0, h = va.AudCh[ach].AudPts.Count - 1;
        if (h < l)
            return -1;
        while (h > l)
        {
            int m = (l + h + 1) / 2;
            if (pts0 < va.AudCh[ach].AudPts[m].Pts0)
                h = m - 1;
            else
                l = m;
        }
        return l;
    }

    /// <summary>
    /// getsect (dvdvob.c:205-258): relative VOBU offset for the DSI tables, with the
    /// video bit (0x80000000) and optionally the multi-VOBU skip bit (0x40000000).
    /// </summary>
    private static uint GetSect(Vob va, int curvobunum, int jumpvobunum, bool skipRequested, uint notfound)
    {
        uint skip = 0;
        if (skipRequested)
        {
            // only set skip bit if one of the VOBUs from here to there contains video
            int l, h;
            if (curvobunum < jumpvobunum)
            {
                l = curvobunum + 1;
                h = jumpvobunum - 1;
            }
            else
            {
                l = jumpvobunum + 1;
                h = curvobunum - 1;
            }
            int i;
            for (i = l; i <= h; i++)
                if (va.Vobus[i].HasVideo)
                    break;
            skip = i <= h ? 0x40000000u : 0u;
        }
        if (jumpvobunum < 0 || jumpvobunum >= va.NumVobus
            || va.Vobus[jumpvobunum].VobCellId != va.Vobus[curvobunum].VobCellId) // never cross cells
            return notfound | skip;
        return (uint)Math.Abs(va.Vobus[jumpvobunum].Sector - va.Vobus[curvobunum].Sector)
            | (va.Vobus[jumpvobunum].HasVideo ? 0x80000000u : 0u)
            | skip;
    }

    /// <summary>
    /// FixVobus (dvdvob.c:2259-2640): fill in the NAV packs in the already-written
    /// output VOB files. Menu button handling is out of scope (no buttons in subset).
    /// </summary>
    public static void FixVobus(string fbase, VobGroup va, Action<double>? progress, CancellationToken ct)
    {
        FileStream? outvob = null;
        int fnum = -2;

        int totvob = 0, curvob = 0;
        foreach (var vob in va.Vobs)
            totvob += vob.NumVobus;

        try
        {
            foreach (var thisvob in va.Vobs)
            {
                for (int vobuindex = 0; vobuindex < thisvob.NumVobus; vobuindex++)
                {
                    ct.ThrowIfCancellationRequested();
                    VobuInfo thisvobu = thisvob.Vobus[vobuindex];
                    var buf = new byte[2048];

                    if (thisvobu.FNum != fnum)
                    {
                        // time to start a new output file
                        outvob?.Flush();
                        outvob?.Dispose();
                        fnum = thisvobu.FNum;
                        outvob = new FileStream($"{fbase}_{fnum}.VOB", FileMode.Open,
                            FileAccess.Write, FileShare.Read);
                    }

                    Array.Copy(thisvobu.SectData, buf, 0x26);
                    Be.Write4(buf, 0x26, 0x100 + Mpid.Private2); // private stream 2
                    Be.Write2(buf, 0x2a, 0x3d4); // length
                    buf[0x2c] = 0; // substream ID, 0 = PCI
                    // bytes 0x2d..0x3ff and 0x407..0x7ff remain zero
                    Be.Write4(buf, 0x400, 0x100 + Mpid.Private2); // private stream 2
                    Be.Write2(buf, 0x404, 0x3fa); // length
                    buf[0x406] = 1; // substream ID, 1 = DSI

                    long scr = PsTimestamps.ReadScr(buf, 4);

                    // ---- PCI ----
                    Be.Write4(buf, 0x2d, (uint)thisvobu.Sector); // nv_pck_lbn
                    // 0x35..0x38 prohibited user ops -- none
                    Be.Write4(buf, 0x39, (uint)thisvobu.SectPts0); // vobu_s_ptm
                    Be.Write4(buf, 0x3d, (uint)thisvobu.SectPts1); // vobu_e_ptm
                    if (thisvobu.HasSeqEnd) // sequence_end_code seen
                        Be.Write4(buf, 0x41, (uint)thisvobu.VideoPts1); // vobu_se_e_ptm
                    Be.Write4(buf, 0x45, va.BuildTimeEven(
                        thisvobu.SectPts0 - thisvob.Vobus[thisvobu.FirstVobuInCell].SectPts0));
                        // c_eltm: BCD cell elapsed time + frame rate

                    // (menu button highlight info would go at 0x8d..; no buttons in subset)

                    // ---- DSI ----
                    Be.Write4(buf, 0x407, (uint)scr); // nv_pck_scr
                    Be.Write4(buf, 0x40b, (uint)thisvobu.Sector); // current lbn
                    if (thisvobu.NumRef > 0)
                    {
                        // up to three reference frame relative end blocks
                        int j;
                        for (j = 0; j < thisvobu.NumRef; j++)
                            Be.Write4(buf, 0x413 + j * 4, (uint)(thisvobu.LastRefSect[j] - thisvobu.Sector));
                        for (; j < 3; j++) // duplicate last one if fewer than 3
                            Be.Write4(buf, 0x413 + j * 4,
                                (uint)(thisvobu.LastRefSect[thisvobu.NumRef - 1] - thisvobu.Sector));
                    }
                    Be.Write2(buf, 0x41f, (uint)(thisvobu.VobCellId >> 8)); // VOB number
                    buf[0x422] = (byte)thisvobu.VobCellId; // cell number within VOB
                    Be.Write4(buf, 0x423, Be.Read4(buf, 0x45)); // c_eltm copy
                    // interleaved unit stuff not supported
                    Be.Write4(buf, 0x433, (uint)thisvob.Vobus[0].SectPts0); // vob_v_s_ptm
                    Be.Write4(buf, 0x437, (uint)thisvob.Vobus[thisvob.NumVobus - 1].SectPts1); // vob_v_e_ptm
                    // audio gap / seamless angle stuff not supported
                    Be.Write4(buf, 0x4f1,
                        GetSect(thisvob, vobuindex, FindNextVideo(thisvob, vobuindex, 1), false, 0xbfffffff));
                        // offset to next VOBU with video
                    Be.Write4(buf, 0x541, GetSect(thisvob, vobuindex, vobuindex + 1, false, 0x3fffffff));
                        // offset to next VOBU
                    Be.Write4(buf, 0x545, GetSect(thisvob, vobuindex, vobuindex - 1, false, 0x3fffffff));
                        // offset to previous VOBU
                    Be.Write4(buf, 0x595,
                        GetSect(thisvob, vobuindex, FindNextVideo(thisvob, vobuindex, -1), false, 0xbfffffff));
                        // offset to previous VOBU with video

                    for (int j = 0; j < va.NumAudioTracks; j++)
                    {
                        int s = va.GetAudCh(j);
                        if (s >= 0)
                            s = FindAudSect(thisvob, s, thisvobu.SectPts0, thisvobu.SectPts1);
                        uint v;
                        if (s >= 0)
                        {
                            s -= thisvobu.Sector;
                            if (s > 0x1fff || s < -0x1fff)
                                s = 0; // audio sector out of range (reference warns)
                            v = s < 0 ? (uint)(-s) | 0x8000u : (uint)s;
                        }
                        else
                            v = 0x3fff; // no more audio for this stream
                        Be.Write2(buf, 0x599 + j * 2, v);
                    }

                    for (int j = 0; j < va.NumSubpictureTracks; j++)
                    {
                        AudChannel ach = thisvob.AudCh[j | 32];
                        uint sv;
                        if (ach.AudPts.Count != 0)
                        {
                            int id = FindSpuIdx(thisvob, j | 32, thisvobu.SectPts0);
                            int s;
                            // if overlaps A, point to A; else if (A before here or missing) and
                            // (B after here or missing), point to here; else point to B
                            if (id >= 0
                                && ach.AudPts[id].Pts0 < thisvobu.SectPts1
                                && ach.AudPts[id].Pts1 >= thisvobu.SectPts0)
                                s = FindVobuBySect(thisvob, ach.AudPts[id].ASect);
                            else if ((id < 0 || ach.AudPts[id].Pts1 < thisvobu.SectPts0)
                                     && (id + 1 == ach.AudPts.Count
                                         || ach.AudPts[id + 1].Pts0 >= thisvobu.SectPts1))
                                s = vobuindex;
                            else
                                s = FindVobuBySect(thisvob, ach.AudPts[id + 1].ASect);
                            bool prior = s < vobuindex;
                            sv = GetSect(thisvob, vobuindex, s, false, 0x7fffffff) & 0x7fffffff;
                            if (sv == 0) // same VOBU
                                sv = 0x7fffffff; // current or later VOBU, no explicit forward offset
                            if (sv != 0x7fffffff && prior)
                                sv |= 0x80000000; // offset is to a prior VOBU
                        }
                        else
                            sv = 0; // stream doesn't exist
                        Be.Write4(buf, 0x5a9 + j * 4, sv);
                    }

                    Be.Write4(buf, 0x40f, (uint)(thisvobu.LastSector - thisvobu.Sector)); // vobu_ea

                    int vff = vobuindex, vrew = vobuindex;
                    for (int j = 0; j < 19; j++)
                    {
                        // offsets to next/previous VOBUs at various time steps
                        int nff = VobSearch.FindVobu(thisvob,
                            thisvobu.SectPts0 + Timeline[j] * DvdFfRewHalfSec,
                            thisvobu.FirstVobuInCell,
                            thisvobu.LastVobuInCell);
                        int nrew = VobSearch.FindVobu(thisvob,
                            thisvobu.SectPts0 - Timeline[j] * DvdFfRewHalfSec,
                            thisvobu.FirstVobuInCell,
                            thisvobu.LastVobuInCell);
                        // table entries are in order of decreasing time step
                        Be.Write4(buf, 0x53d - j * 4, // forward jump
                            GetSect(thisvob, vobuindex, nff, j >= 15 && nff > vff + 1, 0x3fffffff));
                        Be.Write4(buf, 0x549 + j * 4, // backward jump
                            GetSect(thisvob, vobuindex, nrew, j >= 15 && nrew < vrew - 1, 0x3fffffff));
                        vff = nff;
                        vrew = nrew;
                    }

                    // NAV pack all done, write it in place
                    outvob!.Seek((long)thisvobu.FSect * 2048, SeekOrigin.Begin);
                    outvob.Write(buf, 0, 2048);

                    curvob++;
                    if (progress != null && (curvob & 15) == 0 && totvob > 0)
                        progress(0.6 + 0.35 * curvob / totvob);
                }
            }
        }
        finally
        {
            outvob?.Flush();
            outvob?.Dispose();
        }
    }
}
