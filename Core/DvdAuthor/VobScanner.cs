// Scan the input MPEG-2 program stream, produce the output VTS_xx_n.VOB files
// (NAV packs blank, filled later by NavFixer), collect per-VOBU timing and
// per-stream PTS bookkeeping, and map chapter marks onto cells.
//
// Ported from dvdauthor 0.7.2 dvdvob.c (FindVobus, MarkChapters and helpers,
// GPL-2+), Copyright (C) 2002-2016 the dvdauthor authors.
// This file is part of DVDMaker, licensed GPL-2.0-or-later; see LICENSE.

namespace DVDMaker.Core.DvdAuthor;

/// <summary>Binary searches over VOBU/cell tables (dvdauthor.c:994-1059).</summary>
internal static class VobSearch
{
    /// <summary>findvobu (dvdauthor.c:1023-1042): element of vob.Vobus within [l..h] that includes pts.</summary>
    public static int FindVobu(Vob va, long pts, int l, int h)
    {
        if (h < l)
            return l - 1;
        if (pts < va.Vobus[l].SectPts0)
            return l - 1;
        if (pts >= va.Vobus[h].SectPts1)
            return h + 1;
        while (l < h)
        {
            int m = (l + h + 1) / 2;
            if (pts < va.Vobus[m].SectPts0)
                h = m - 1;
            else
                l = m;
        }
        return l;
    }

    /// <summary>findcellvobu (dvdauthor.c:994-1013): first VOBU of the cell with ID cellid.</summary>
    public static int FindCellVobu(Vob va, int cellid)
    {
        int l = 0, h = va.NumVobus - 1;
        if (h < l)
            return 0;
        cellid = (cellid & 255) | (va.VobId * 256);
        if (cellid < va.Vobus[0].VobCellId)
            return 0;
        if (cellid > va.Vobus[h].VobCellId)
            return h + 1;
        while (l < h)
        {
            int m = (l + h) / 2;
            if (cellid <= va.Vobus[m].VobCellId)
                h = m;
            else
                l = m + 1;
        }
        return l;
    }

    /// <summary>getcellpts (dvdauthor.c:1015-1021): duration of the specified cell.</summary>
    public static long GetCellPts(Vob va, int cellid)
    {
        int s = FindCellVobu(va, cellid), e = FindCellVobu(va, cellid + 1);
        if (s == e) return 0;
        return va.Vobus[e - 1].SectPts1 - va.Vobus[s].SectPts0;
    }

    /// <summary>getptsspan (dvdauthor.c:1044-1059): duration of the PGC.</summary>
    public static long GetPtsSpan(PgcInfo ch)
    {
        long ptsspan = 0;
        foreach (var sc in ch.Sources)
            foreach (var cl in sc.Cells)
                for (int ci = cl.SCellId; ci < cl.ECellId; ci++)
                    ptsspan += GetCellPts(sc.Vob, ci);
        return ptsspan;
    }
}

/// <summary>PES/pack timestamp field codecs (dvdvob.c:260-315).</summary>
internal static class PsTimestamps
{
    /// <summary>readscr (dvdvob.c:260-280); SCR_ext ignored.</summary>
    public static long ReadScr(byte[] buf, int o) =>
          ((long)(buf[o] & 0x38)) << 27
        | ((long)(buf[o] & 3)) << 28
        | ((long)buf[o + 1]) << 20
        | ((long)(buf[o + 2] & 0xf8)) << 12
        | ((long)(buf[o + 2] & 3)) << 13
        | ((long)buf[o + 3]) << 5
        | ((long)(buf[o + 4] & 0xf8)) >> 3;

    /// <summary>writescr (dvdvob.c:282-291).</summary>
    public static void WriteScr(byte[] buf, int o, long scr)
    {
        buf[o] = (byte)(((scr >> 27) & 0x38) | ((scr >> 28) & 3) | 68);
        buf[o + 1] = (byte)(scr >> 20);
        buf[o + 2] = (byte)(((scr >> 12) & 0xf8) | ((scr >> 13) & 3) | 4);
        buf[o + 3] = (byte)(scr >> 5);
        buf[o + 4] = (byte)(((scr << 3) & 0xf8) | (buf[o + 4] & 7));
    }

    /// <summary>readpts (dvdvob.c:293-306).</summary>
    public static long ReadPts(byte[] buf, int o)
    {
        int a1 = (buf[o] & 0xe) >> 1;
        int a2 = ((buf[o + 1] << 8) | buf[o + 2]) >> 1;
        int a3 = ((buf[o + 3] << 8) | buf[o + 4]) >> 1;
        return (((long)a1) << 30) | ((long)a2 << 15) | (long)a3;
    }

    /// <summary>writepts (dvdvob.c:308-315).</summary>
    public static void WritePts(byte[] buf, int o, long pts)
    {
        buf[o] = (byte)(((pts >> 29) & 0xe) | (buf[o] & 0xf1)); // preserves PTS/DTS marker top bits
        Be.Write2(buf, o + 1, (uint)((pts >> 14) | 1));
        Be.Write2(buf, o + 3, (uint)((pts << 1) | 1));
    }

    /// <summary>transpose_ts (dvdvob.c:329-381): shift pack SCR and first packet PTS/DTS by tsoffs.</summary>
    public static void TransposeTs(byte[] buf, long tsoffs)
    {
        if (buf[0] == 0 && buf[1] == 0 && buf[2] == 1 && buf[3] == Mpid.Pack)
        {
            int sysoffs =
                buf[14] == 0 && buf[15] == 0 && buf[16] == 1 && buf[17] == Mpid.System
                    ? ((buf[18] << 8 | buf[19]) + 6)
                    : 0;
            WriteScr(buf, 4, ReadScr(buf, 4) + tsoffs);
            if (buf[14 + sysoffs] == 0 && buf[15 + sysoffs] == 0 && buf[16 + sysoffs] == 1
                && (buf[17 + sysoffs] == Mpid.Private1
                    || (buf[17 + sysoffs] >= Mpid.AudioFirst && buf[17 + sysoffs] <= Mpid.VideoLast))
                && (buf[21 + sysoffs] & 128) != 0) // PTS present
            {
                WritePts(buf, 23 + sysoffs, ReadPts(buf, 23 + sysoffs) + tsoffs);
                if ((buf[21 + sysoffs] & 64) != 0) // DTS present
                    WritePts(buf, 28 + sysoffs, ReadPts(buf, 28 + sysoffs) + tsoffs);
            }
        }
    }
}

/// <summary>
/// SPU parser state machine (procremap, dvdvob.c:785-1022). In this port the
/// colour nibbles are left untouched (identity remap -- the SPU encoder already
/// emits final PGC palette indexes; sanctioned deviation), but the walk is kept
/// so SP_DCSQ_TM delays extend the stream's last audpts end time exactly like
/// the reference.
/// </summary>
internal sealed class ColorRemap
{
    private enum St
    {
        Begin0, Begin1, Begin2, Begin3, Skip0,
        Skip1, NextOffs0, NextOffs1, Wait, Cmd,
        SkipWait, Col0, Col1, ChgArg, ChgLn0,
        ChgLn1, ChgLn2, ChgLn3, ChgPx0, ChgPx1,
        ChgPx2,
    }

    private St _state;
    private int _curOffs, _maxLen, _nextOffs, _skip, _lnCtli;

    /// <summary>initremap (dvdvob.c:803-812).</summary>
    public void Init()
    {
        _state = St.Begin0;
    }

    /// <summary>
    /// procremap (dvdvob.c:849-1022). Walks blen SPU bytes at buf[off..], returns the
    /// total display-duration delta (SP_DCSQ_TM * 1024 sums) to add to the stream's
    /// last audpts end time. Colour bytes are not rewritten (identity remap).
    /// </summary>
    public long ProcRemap(byte[] buf, int off, int blen)
    {
        long timespan = 0;
        while (blen != 0)
        {
            byte b = buf[off];
            switch (_state)
            {
                case St.Begin0: // high byte of SPU length
                    _curOffs = 0;
                    _skip = 0;
                    _maxLen = b * 256;
                    _state = St.Begin1;
                    break;
                case St.Begin1: // low byte of SPU length
                    _maxLen += b;
                    _state = St.Begin2;
                    break;
                case St.Begin2: // high byte of offset to SP_DCSQT
                    _nextOffs = b * 256;
                    _state = St.Begin3;
                    break;
                case St.Begin3: // low byte of offset to SP_DCSQT
                    _nextOffs += b;
                    _state = St.Wait;
                    break;
                case St.Wait: // skipping bytes until start of SP_DCSQT
                    if (_curOffs == _maxLen)
                    {
                        _state = St.Begin0;
                        continue; // execute Begin0 right away, same byte
                    }
                    if (_curOffs != _nextOffs)
                        break;
                    _state = St.Skip0;
                    goto case St.Skip0; // fall through
                case St.Skip0: // high byte of SP_DCSQ_TM
                    timespan += 1024L * b * 256;
                    _state = St.Skip1;
                    break;
                case St.Skip1: // low byte of SP_DCSQ_TM
                    timespan += 1024L * b;
                    _state = St.NextOffs0;
                    break;
                case St.NextOffs0:
                    _nextOffs = b * 256;
                    _state = St.NextOffs1;
                    break;
                case St.NextOffs1:
                    _nextOffs += b;
                    _state = St.Cmd;
                    break;
                case St.SkipWait: // skipping rest of current command
                    if (_skip != 0)
                    {
                        _skip--;
                        break;
                    }
                    _state = St.Cmd;
                    goto case St.Cmd; // fall through
                case St.Cmd:
                    switch (b)
                    {
                        case Spu.FstaDsp:
                        case Spu.StaDsp:
                        case Spu.StpDsp:
                            break;
                        case Spu.SetColor:
                            _state = St.Col0;
                            break;
                        case Spu.SetContr:
                            _skip = 2;
                            _state = St.SkipWait;
                            break;
                        case Spu.SetDArea:
                            _skip = 6;
                            _state = St.SkipWait;
                            break;
                        case Spu.SetDspxa:
                            _skip = 4;
                            _state = St.SkipWait;
                            break;
                        case Spu.ChgColcon:
                            _skip = 2; // skip size of parameter area
                            _state = St.ChgArg;
                            break;
                        case Spu.CmdEnd:
                            _state = St.Wait;
                            break;
                        default:
                            throw new InvalidDataException(
                                $"procremap encountered unknown subtitle command: {b}");
                    }
                    break;
                case St.Col0: // first two of four colours for SET_COLOR (identity remap: unchanged)
                    _state = St.Col1;
                    break;
                case St.Col1: // last two of four colours for SET_COLOR
                    _state = St.Cmd;
                    break;
                case St.ChgArg: // skipping size word for CHG_COLCON
                    if (--_skip == 0)
                        _state = St.ChgLn0;
                    break;
                case St.ChgLn0:
                    _lnCtli = b << 24;
                    _state = St.ChgLn1;
                    break;
                case St.ChgLn1:
                    _lnCtli |= b << 16;
                    _state = St.ChgLn2;
                    break;
                case St.ChgLn2:
                    _lnCtli |= b << 8;
                    _state = St.ChgLn3;
                    break;
                case St.ChgLn3:
                    _lnCtli |= b;
                    if (_lnCtli == 0x0fffffff)
                        _state = St.Cmd;
                    else
                    {
                        _lnCtli >>= 12;
                        _lnCtli &= 0xf;
                        _skip = 2;
                        _state = St.ChgPx0;
                    }
                    break;
                case St.ChgPx0:
                    if (--_skip == 0)
                    {
                        _skip = 2;
                        _state = St.ChgPx1;
                    }
                    break;
                case St.ChgPx1: // new colour values (identity remap: unchanged)
                    if (--_skip == 0)
                    {
                        _skip = 2;
                        _state = St.ChgPx2;
                    }
                    break;
                case St.ChgPx2:
                    if (--_skip == 0)
                    {
                        if (--_lnCtli == 0)
                            _state = St.ChgLn0;
                        else
                        {
                            _skip = 2;
                            _state = St.ChgPx0;
                        }
                    }
                    break;
                default:
                    throw new InvalidOperationException("procremap: bad state");
            }
            _curOffs++;
            off++;
            blen--;
        }
        return timespan;
    }
}

/// <summary>Video elementary-stream scan state (struct vscani, dvdvob.c:42-47).</summary>
internal sealed class VScanInfo
{
    public int LastRefSect;    // flag: last sector should be recorded as reference sector
    public int FirstGop;       // 1 => looking for first GOP, 2 => found, 0 => stop looking
    public int FirstTemporal;  // first temporal sequence number in current sequence
    public int LastAdjust;     // temporal sequence reset flag
}

/// <summary>FindVobus / MarkChapters port (dvdvob.c:1119-2189).</summary>
internal sealed class VobScanner
{
    private const int SectorSize = 2048;

    // videoslidebuf (dvdvob.c:84)
    private readonly byte[] _slide = { 255, 255, 255, 255, 255, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0 };

    private readonly VobGroup _va;

    public VobScanner(VobGroup va) => _va = va;

    // ------------------------------------------------------------------ calcpts

    /// <summary>calcpts (dvdvob.c:94-122): align basepts to a whole number of fields.</summary>
    private long CalcPts(bool canComplain, ref bool didComplain, ref long align, long basepts, int nfields)
    {
        long fpts = _va.GetFramePts();
        int bpframe = (int)((basepts * 2 - align + fpts / 2) / fpts); // nearest whole field number
        if ((align + bpframe * fpts) / 2 != basepts)
        {
            if (!didComplain)
            {
                _ = canComplain; // reference prints "Video PTS does not line up" here
                didComplain = true;
            }
            align = basepts * 2;
        }
        else
            nfields += bpframe;
        return (align + (long)nfields * fpts) / 2;
    }

    // ------------------------------------------------------- video ES scanning

    /// <summary>closelastref (dvdvob.c:508-516).</summary>
    private static void CloseLastRef(VobuInfo thisvi, VScanInfo vsi, int cursect)
    {
        if (vsi.LastRefSect != 0 && thisvi.NumRef < 3)
        {
            thisvi.LastRefSect[thisvi.NumRef++] = cursect;
            vsi.LastRefSect = 0;
        }
    }

    /// <summary>
    /// scanvideoptr (dvdvob.c:521-721). May update buf[o+7] (aspect nibble) in place.
    /// prevbytesect = sector of the byte immediately preceding buf[o].
    /// </summary>
    private void ScanVideoPtr(byte[] buf, int o, VobuInfo thisvi, int prevbytesect, VScanInfo vsi)
    {
        if (!(buf[o] == 0 && buf[o + 1] == 0 && buf[o + 2] == 1))
            return;
        switch (buf[o + 3])
        {
            case Mpid.Picture:
            {
                int ptype = (buf[o + 5] >> 3) & 7;
                int temporal = (buf[o + 4] << 2) | (buf[o + 5] >> 6);
                CloseLastRef(thisvi, vsi, prevbytesect);
                if (vsi.FirstTemporal == -1)
                    vsi.FirstTemporal = temporal;
                vsi.LastAdjust = temporal < vsi.FirstTemporal ? 1 : 0;
                if (ptype == 1 || ptype == 2) // I or P frame
                    vsi.LastRefSect = 1;
                if (_va.Vd.Mpeg == VideoMpeg.Mpeg1)
                {
                    thisvi.NumFields += 2;
                    if (vsi.LastAdjust != 0 && vsi.FirstGop == 2)
                        thisvi.FirstIField += 2;
                }
                break;
            }

            case Mpid.Sequence:
            {
                CloseLastRef(thisvi, vsi, prevbytesect);
                int hsize = (buf[o + 4] << 4) | (buf[o + 5] >> 4);
                int vsize = ((buf[o + 5] << 8) & 0xf00) | buf[o + 6];
                int aspect = buf[o + 7] >> 4;
                int framerate = buf[o + 7] & 0xf;

                Attributes.SetVideoFrameRate(_va, framerate);
                switch ((FrameRateCode)framerate)
                {
                    case FrameRateCode.NtscFilm:
                    case FrameRateCode.Ntsc:
                    case FrameRateCode.NtscField:
                        Attributes.SetVideoFormat(_va, VideoFormat.Ntsc);
                        break;
                    case FrameRateCode.Pal:
                    case FrameRateCode.PalField:
                        Attributes.SetVideoFormat(_va, VideoFormat.Pal);
                        break;
                    // Film / F30 / F60: nonstandard but known; others: warning only
                }
                Attributes.SetVideoResolution(_va, hsize, vsize);
                if (_va.Vd.Mpeg == VideoMpeg.Mpeg1)
                {
                    switch (aspect)
                    {
                        case 3:
                            Attributes.SetVideoAspect(_va, VideoAspect.A16x9);
                            Attributes.SetVideoFormat(_va, VideoFormat.Pal);
                            break;
                        case 6:
                            Attributes.SetVideoAspect(_va, VideoAspect.A16x9);
                            Attributes.SetVideoFormat(_va, VideoFormat.Ntsc);
                            break;
                        case 8:
                            Attributes.SetVideoAspect(_va, VideoAspect.A4x3);
                            Attributes.SetVideoFormat(_va, VideoFormat.Pal);
                            break;
                        case 12:
                            Attributes.SetVideoAspect(_va, VideoAspect.A4x3);
                            Attributes.SetVideoFormat(_va, VideoFormat.Ntsc);
                            break;
                    }
                    int newaspect = 3
                        + (_va.Vd.Aspect == VideoAspect.A4x3 ? 5 : 0)
                        + (_va.Vd.Format == VideoFormat.Ntsc ? 3 : 0);
                    if (newaspect == 11)
                        newaspect++;
                    buf[o + 7] = (byte)((buf[o + 7] & 0xf) | (newaspect << 4)); // reset the aspect ratio
                }
                else if (_va.Vd.Mpeg == VideoMpeg.Mpeg2)
                {
                    if (aspect == 2)
                        Attributes.SetVideoAspect(_va, VideoAspect.A4x3);
                    else if (aspect == 3)
                        Attributes.SetVideoAspect(_va, VideoAspect.A16x9);
                    buf[o + 7] = (byte)((buf[o + 7] & 0xf)
                        | (_va.Vd.Aspect == VideoAspect.A4x3 ? 2 : 3) << 4); // reset the aspect ratio
                }
                break;
            }

            case Mpid.Extension:
            {
                Attributes.SetVideoMpeg(_va, VideoMpeg.Mpeg2);
                switch (buf[o + 4] & 0xF0)
                {
                    case 0x10: // sequence extension
                        CloseLastRef(thisvi, vsi, prevbytesect);
                        break;
                    case 0x20: // sequence display extension
                        CloseLastRef(thisvi, vsi, prevbytesect);
                        switch (buf[o + 4] & 0xE)
                        {
                            case 2: Attributes.SetVideoFormat(_va, VideoFormat.Pal); break;
                            case 4: Attributes.SetVideoFormat(_va, VideoFormat.Ntsc); break;
                        }
                        break;
                    case 0x80: // picture coding extension
                    {
                        int padj = 1; // default field pic
                        if ((buf[o + 6] & 3) == 3)
                            padj++; // adj for frame pic
                        if ((buf[o + 7] & 2) != 0)
                            padj++; // adj for repeat first field
                        thisvi.NumFields += padj;
                        if (vsi.LastAdjust != 0 && vsi.FirstGop == 2)
                            thisvi.FirstIField += padj;
                        break;
                    }
                }
                break;
            }

            case Mpid.SequenceEnd:
                thisvi.HasSeqEnd = true;
                break;

            case Mpid.Gop:
                CloseLastRef(thisvi, vsi, prevbytesect);
                if (vsi.FirstGop == 1)
                {
                    vsi.FirstGop = 2;
                    vsi.FirstTemporal = -1;
                    vsi.LastAdjust = 0;
                }
                else if (vsi.FirstGop == 2)
                    vsi.FirstGop = 0;
                break;
        }
    }

    /// <summary>scanvideoframe (dvdvob.c:723-766). buf/o: pack start (+sysoffs already applied by caller).</summary>
    private void ScanVideoFrame(byte[] buf, int o, VobuInfo thisvi, int cursect, int prevsect, VScanInfo vsi)
    {
        int f = 0x17 + buf[o + 0x16], l = 0x14 + buf[o + 0x12] * 256 + buf[o + 0x13];
        if (l - f < 8)
        {
            if (l - f < 0)
                return; // defensive; cannot occur with conformant input
            Array.Copy(buf, o + f, _slide, 7, l - f);
            for (int i = 0; i < l - f; i++)
                ScanVideoPtr(_slide, i, thisvi, prevsect, vsi);
            Array.Copy(_slide, 7, buf, o + f, l - f);
            for (int i = 0; i < 7; i++) _slide[i] = 255;
            return;
        }
        while (true)
        {
            VideoMpeg mpf = _va.Vd.Mpeg;
            // snapshot state so we can rescan if the mpeg version flips (aspect rewrite depends on it)
            var oldNumFields = thisvi.NumFields;
            var oldFirstIField = thisvi.FirstIField;
            var oldNumRef = thisvi.NumRef;
            var oldHasSeqEnd = thisvi.HasSeqEnd;
            var oldRefs = (int[])thisvi.LastRefSect.Clone();
            var oldVsi = new VScanInfo
            {
                LastRefSect = vsi.LastRefSect, FirstGop = vsi.FirstGop,
                FirstTemporal = vsi.FirstTemporal, LastAdjust = vsi.LastAdjust
            };

            // scan the first header using the slide buffer (7 prev bytes + first 8 new bytes)
            Array.Copy(buf, o + f, _slide, 7, 8);
            for (int i = 0; i <= 7; i++)
                ScanVideoPtr(_slide, i, thisvi, prevsect, vsi);
            Array.Copy(_slide, 7, buf, o + f, 8);
            // quickly scan all but the last 7 bytes for a header
            for (int i = f + 1; i < l - 7; i++)
            {
                if (buf[o + i] == 0 && buf[o + i + 1] == 0 && buf[o + i + 2] == 1)
                    ScanVideoPtr(buf, o + i, thisvi, cursect, vsi);
            }
            if (_va.Vd.Mpeg == VideoMpeg.None)
                Attributes.SetVideoMpeg(_va, VideoMpeg.Mpeg1);
            if (mpf != _va.Vd.Mpeg)
            {
                // undo all the frame pointer changes and rescan
                thisvi.NumFields = oldNumFields;
                thisvi.FirstIField = oldFirstIField;
                thisvi.NumRef = oldNumRef;
                thisvi.HasSeqEnd = oldHasSeqEnd;
                Array.Copy(oldRefs, thisvi.LastRefSect, 3);
                vsi.LastRefSect = oldVsi.LastRefSect;
                vsi.FirstGop = oldVsi.FirstGop;
                vsi.FirstTemporal = oldVsi.FirstTemporal;
                vsi.LastAdjust = oldVsi.LastAdjust;
                continue; // rescan
            }
            // keep the last 7 bytes for the next iteration
            Array.Copy(buf, o + l - 7, _slide, 0, 7);
            break;
        }
    }

    /// <summary>finishvideoscan (dvdvob.c:768-777).</summary>
    private void FinishVideoScan(Vob vob, int prevsect, VScanInfo vsi)
    {
        VobuInfo lastvi = vob.Vobus[vob.NumVobus - 1];
        for (int i = 7; i < 14; i++) _slide[i] = 0;
        for (int i = 0; i < 7; i++)
            ScanVideoPtr(_slide, i, lastvi, prevsect, vsi);
        for (int i = 0; i < 7; i++) _slide[i] = 255;
        CloseLastRef(lastvi, vsi, prevsect);
    }

    // -------------------------------------------------------------- audio scan

    /// <summary>audio_scan_ac3 (dvdvob.c:1040-1094).</summary>
    private static void AudioScanAc3(AudChannel ach, byte[] buf, int bo, int sof, int len)
    {
        if (sof + 8 > len)
            return;
        if (buf[bo + sof] != 0x0b || buf[bo + sof + 1] != 0x77) // verify ac3 sync
            return;
        uint parse = Be.Read4(buf, bo + sof + 4);
        // fscod: must be 48kHz (code 0); reference warns otherwise but proceeds
        Attributes.SetAudioSampleRate(ach.Ad, ach.AdWarn, SampleRate.Khz48);
        parse <<= 8;
        // bsid must be 8 or 6
        if ((parse >> 27) != 8 && (parse >> 27) != 6)
            return;
        parse <<= 5;
        parse <<= 3; // ignore bsmod
        int acmod = (int)(parse >> 29);
        parse <<= 3;
        if ((acmod & 1) != 0 && acmod != 1) // centre channel present
            parse <<= 2; // skip cmixlev
        if ((acmod & 4) != 0) // surround channel(s) present
            parse <<= 2; // skip surmixlev
        if (acmod == 2) // simple stereo: process dsurmod
        {
            if ((parse >> 30) == 2)
                Attributes.SetAudioDolby(ach.Ad, ach.AdWarn, true);
            parse <<= 2;
        }
        int lfeon = (int)(parse >> 31);
        int nch = acmod switch
        {
            0 => 2, 1 => 1, 2 => 2, 3 => 3, 4 => 3, 5 => 4, 6 => 4, 7 => 5, _ => 0
        };
        if (lfeon != 0) nch++;
        Attributes.SetAudioChannels(ach.Ad, ach.AdWarn, nch);
    }

    /// <summary>audio_scan_pcm (dvdvob.c:1102-1117).</summary>
    private static void AudioScanPcm(AudChannel ach, byte[] buf, int bo, int len)
    {
        if (len < 2)
            return; // defensive
        switch (buf[bo + 1] >> 6)
        {
            case 0: Attributes.SetAudioQuant(ach.Ad, ach.AdWarn, AudioQuant.Q16); break;
            case 1: Attributes.SetAudioQuant(ach.Ad, ach.AdWarn, AudioQuant.Q20); break;
            case 2: Attributes.SetAudioQuant(ach.Ad, ach.AdWarn, AudioQuant.Q24); break;
        }
        Attributes.SetAudioSampleRate(ach.Ad, ach.AdWarn,
            ((buf[bo + 1] >> 4) & 1) != 0 ? SampleRate.Khz96 : SampleRate.Khz48);
        Attributes.SetAudioChannels(ach.Ad, ach.AdWarn, (buf[bo + 1] & 7) + 1);
    }

    /// <summary>mpa_valid (dvdvob.c:425-441).</summary>
    private static bool MpaValid(byte[] b, int o)
    {
        uint v = ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        // sync, mpeg1, layer2, 48khz
        if ((v & 0xFFFE0C00) != 0xFFFC0400)
            return false;
        int t = (int)(v >> 12) & 15;
        if (t == 0 || t == 15)
            return false;
        if ((v & 3) == 2) // emphasis reserved
            return false;
        return true;
    }

    private static readonly int[] MpaBitrateTable = { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 0 };

    /// <summary>mpa_len (dvdvob.c:443-450).</summary>
    private static int MpaLen(byte[] b, int o)
    {
        int padding = (b[o + 2] >> 1) & 1;
        int bitrate = MpaBitrateTable[(b[o + 2] >> 4) & 15];
        return 3 * bitrate + padding; // 144 * bitrate / sampling; 144 / 48 = 3
    }

    /// <summary>has_gop (dvdvob.c:383-423).</summary>
    private static bool HasGop(byte[] buf)
    {
        if (buf[14] == 0 && buf[15] == 0 && buf[16] == 1 && buf[17] == Mpid.System
            && buf[38] == 0 && buf[39] == 0 && buf[40] == 1 && buf[41] == Mpid.VideoFirst)
        {
            int i = 42;
            while (i < 1024)
            {
                if (buf[i] == 0 && buf[i + 1] == 0 && buf[i + 2] == 1 && buf[i + 3] == Mpid.Gop)
                    return true;
                i += 4;
            }
        }
        return false;
    }

    private struct Mp2Info // struct mp2info, dvdvob.c:1130-1134
    {
        public int HdrPtr;
        public byte[] Buf; // 6 bytes
    }

    // ----------------------------------------------------------------- FindVobus

    /// <summary>
    /// FindVobus (dvdvob.c:1119-2016) for a titleset with a single vob read from
    /// <paramref name="input"/>. Writes {fbase}_{n}.VOB files.
    /// </summary>
    public void FindVobus(string fbase, Stream input, Action<double>? progress, CancellationToken ct)
    {
        var deferredBuf = new byte[SectorSize];
        int cursect = 0;
        int fsect = -1;
        int outnum = 1; // VTYPE_VTS
        int vobid = 0;
        FileStream? writeFile = null;
        long inputLen = 0;
        try { inputLen = input.Length; } catch (NotSupportedException) { }

        var crs = new ColorRemap[32];
        for (int i = 0; i < 32; i++) crs[i] = new ColorRemap();

        try
        {
            foreach (var thisvob in _va.Vobs)
            {
                bool hadfirstvobu = false;
                long backoffs = 0, lastscr = 0;
                bool fillInVobus = false, gotDeferredBuf = false;
                int prevvidsect = -1;
                var vsi = new VScanInfo { LastRefSect = 0, FirstGop = 1 };
                long inoffset = 0;
                var mp2hdr = new Mp2Info[8];
                for (int i = 0; i < 8; i++) mp2hdr[i].Buf = new byte[6];
                for (int i = 0; i < 32; i++) crs[i].Init();

                vobid++;
                thisvob.VobId = vobid;

                var buf = new byte[SectorSize];
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (fsect == 524272)
                    {
                        // VOB file reached maximum allowed size
                        writeFile?.Flush();
                        writeFile?.Dispose();
                        writeFile = null;
                        outnum++;
                        fsect = -1;
                    }
                    if (gotDeferredBuf)
                        Array.Copy(deferredBuf, buf, SectorSize);
                    else
                    {
                        int got = 0;
                        while (got < SectorSize)
                        {
                            int n = input.Read(buf, got, SectorSize - got);
                            if (n <= 0) break;
                            got += n;
                        }
                        if (got != SectorSize)
                        {
                            if (got > 0)
                                throw new InvalidDataException(
                                    $"Partial sector read ({got} bytes at inoffset 0x{inoffset:x})");
                            break; // EOF
                        }
                        if (progress != null && inputLen > 0 && (inoffset & 0x7FFFF) == 0)
                            progress(0.6 * inoffset / inputLen);
                    }

                    if (buf[14] == 0 && buf[15] == 0 && buf[16] == 1 && buf[17] == Mpid.Pad
                        && IsDvdauthorData(buf))
                    {
                        // private dvdauthor data from spumux: validate, then remove from final stream.
                        // (Colormap contents are intentionally NOT applied -- identity remap; see F.3.)
                        ParseDvdauthorDataPack(buf, inoffset);
                        continue; // drop from output (writeundo)
                    }

                    // we should get a VOBU before a video with GOP
                    if ((fillInVobus || !hadfirstvobu) && !gotDeferredBuf && HasGop(buf))
                    {
                        // create VOBU (NAV-less input): defer this sector, turn buffer into NAV skeleton
                        fillInVobus = true;
                        Array.Copy(buf, deferredBuf, SectorSize);
                        gotDeferredBuf = true;
                        // buf already has a system header
                        buf[41] = Mpid.Private2;
                        buf[42] = 0x03;
                        buf[43] = 0xd4;
                        buf[44] = 0x81; // rest of PCI will be correctly filled in later by FixVobus
                        Array.Clear(buf, 45, 2048 - 45);
                        buf[1026] = 1;
                        buf[1027] = Mpid.Private2;
                        buf[1028] = 0x03;
                        buf[1029] = 0xfa;
                        buf[1030] = 0x81; // rest of DSI will be correctly filled in later by FixVobus
                    }
                    else if (gotDeferredBuf)
                        gotDeferredBuf = false; // already picked it up

                    if (buf[0] == 0 && buf[1] == 0 && buf[2] == 1 && buf[3] == Mpid.Pack)
                    {
                        long newscr = PsTimestamps.ReadScr(buf, 4);
                        if (hadfirstvobu && newscr == 0 && lastscr > 0)
                            backoffs -= lastscr; // SCR reset: adjust to remove discontinuity
                        else if (newscr < lastscr)
                            throw new InvalidDataException(
                                $"SCR moves backwards at inoffset 0x{inoffset:x}, remultiplex input: {newscr} < {lastscr}");
                        lastscr = newscr;
                        if (!hadfirstvobu)
                            backoffs = newscr; // start SCR from 0
                    }
                    PsTimestamps.TransposeTs(buf, -backoffs);
                    if (fsect == -1)
                    {
                        // start a new VOB file
                        fsect = 0;
                        writeFile = new FileStream($"{fbase}_{outnum}.VOB", FileMode.Create,
                            FileAccess.Write, FileShare.Read, 1 << 16);
                    }

                    if (buf[14] == 0 && buf[15] == 0 && buf[16] == 1 && buf[17] == Mpid.System)
                    {
                        if (buf[38] == 0 && buf[39] == 0 && buf[40] == 1 && buf[41] == Mpid.Private2
                            && buf[1024] == 0 && buf[1025] == 0 && buf[1026] == 1 && buf[1027] == Mpid.Private2)
                        {
                            // looks like a NAV PACK => start of a new VOBU
                            if (thisvob.NumVobus != 0)
                                FinishVideoScan(thisvob, prevvidsect, vsi);
                            hadfirstvobu = true;
                            var vi = new VobuInfo
                            {
                                Sector = cursect,
                                FSect = fsect,
                                FNum = outnum,
                                FirstVideoPts = -1,
                            };
                            Array.Copy(buf, vi.SectData, 0x26); // save pack and system header
                            thisvob.Vobus.Add(vi);
                            vsi.LastRefSect = 0;
                            vsi.FirstGop = 1; // restart scan for first GOP
                        }
                    }
                    if (!hadfirstvobu)
                        continue; // skipping sector, waiting for first VOBU (writeundo)
                    thisvob.Vobus[thisvob.NumVobus - 1].LastSector = cursect;

                    // merge program-end code into a preceding padding packet (dvdvob.c:1520-1548)
                    {
                        int i = 14, j = -1;
                        while (i <= 2044)
                        {
                            if (buf[i] == 0 && buf[i + 1] == 0 && buf[i + 2] == 1)
                            {
                                if (buf[i + 3] >= Mpid.Private1 && buf[i + 3] <= Mpid.VideoLast)
                                {
                                    j = i;
                                    i += 6 + (int)Be.Read2(buf, i + 4); // start of next packet
                                    continue;
                                }
                                else if (buf[i + 3] == Mpid.ProgramEnd && j >= 14 && buf[j + 3] == Mpid.Pad)
                                {
                                    Be.Write2(buf, j + 4, Be.Read2(buf, j + 4) + 4);
                                    buf[i] = buf[i + 1] = buf[i + 2] = buf[i + 3] = 0;
                                }
                            }
                            break;
                        }
                    }

                    int sysoffs = buf[14] == 0 && buf[15] == 0 && buf[16] == 1 && buf[17] == Mpid.System
                        ? ((buf[18] << 8 | buf[19]) + 6)
                        : 0;

                    if (buf[0] == 0 && buf[1] == 0 && buf[2] == 1 && buf[3] == Mpid.Pack
                        && buf[14 + sysoffs] == 0 && buf[15 + sysoffs] == 0 && buf[16 + sysoffs] == 1
                        && buf[17 + sysoffs] == Mpid.VideoFirst) // only video stream 0xE0
                    {
                        VobuInfo vi = thisvob.Vobus[thisvob.NumVobus - 1];
                        vi.HasVideo = true;
                        ScanVideoFrame(buf, sysoffs, vi, cursect, prevvidsect, vsi);
                        if ((buf[21 + sysoffs] & 128) != 0 && vi.FirstVideoPts == -1)
                            vi.FirstVideoPts = PsTimestamps.ReadPts(buf, 23 + sysoffs);
                        prevvidsect = cursect;
                    }

                    if (buf[0] == 0 && buf[1] == 0 && buf[2] == 1 && buf[3] == Mpid.Pack
                        && buf[14 + sysoffs] == 0 && buf[15 + sysoffs] == 0 && buf[16 + sysoffs] == 1
                        && ((buf[17 + sysoffs] & 0xf8) == 0xc0 || buf[17 + sysoffs] == Mpid.Private1))
                    {
                        long pts0 = 0, pts1 = 0, backpts1 = 0;
                        int dptr = buf[22 + sysoffs] + 23 + sysoffs; // offset to packet data
                        int endop = (int)Be.Read2(buf, 18 + sysoffs) + 20 + sysoffs; // end of packet
                        int audch;
                        bool haspts = (buf[21 + sysoffs] & 128) != 0;
                        if (buf[17 + sysoffs] == Mpid.Private1) // DVD audio or subpicture
                        {
                            int sid = buf[dptr];
                            int offs = (int)Be.Read2(buf, dptr + 2);
                            int nrframes = buf[dptr + 1];
                            switch (sid & 0xf8)
                            {
                                case 0x20: case 0x28: case 0x30: case 0x38: // subpicture
                                    audch = sid;
                                    break;
                                case 0x80: // ac3 audio
                                    pts1 += 2880L * nrframes;
                                    audch = sid & 7;
                                    AudioScanAc3(thisvob.AudCh[audch], buf, dptr + 4, offs - 1, endop - (dptr + 4));
                                    break;
                                case 0x88: // dts audio
                                    audch = 24 | (sid & 7);
                                    break;
                                case 0xa0: // pcm audio
                                    pts1 += 150L * nrframes;
                                    audch = 16 | (sid & 7);
                                    AudioScanPcm(thisvob.AudCh[audch], buf, dptr + 4, endop - (dptr + 4));
                                    break;
                                default: // unknown
                                    audch = -1;
                                    break;
                            }
                        }
                        else // regular MPEG audio
                        {
                            int len = endop - dptr;
                            int index = buf[17 + sysoffs] & 7;
                            audch = 8 | index; // mp2
                            if (len >= 3)
                                Array.Copy(buf, dptr, mp2hdr[index].Buf, 3, 3);
                            while (mp2hdr[index].HdrPtr + 4 <= len)
                            {
                                byte[] h;
                                int ho;
                                if (mp2hdr[index].HdrPtr < 0)
                                {
                                    h = mp2hdr[index].Buf;
                                    ho = 3 + mp2hdr[index].HdrPtr;
                                }
                                else
                                {
                                    h = buf;
                                    ho = dptr + mp2hdr[index].HdrPtr;
                                }
                                if (!MpaValid(h, ho))
                                {
                                    mp2hdr[index].HdrPtr++;
                                    continue;
                                }
                                if (mp2hdr[index].HdrPtr < 0)
                                    backpts1 += 2160;
                                else
                                    pts1 += 2160;
                                mp2hdr[index].HdrPtr += MpaLen(h, ho);
                            }
                            mp2hdr[index].HdrPtr -= len; // will be -ve if extends into next sector
                            if (len >= 3)
                                Array.Copy(buf, dptr + len - 3, mp2hdr[index].Buf, 0, 3);
                            Attributes.SetAudioSampleRate(thisvob.AudCh[audch].Ad,
                                thisvob.AudCh[audch].AdWarn, SampleRate.Khz48);
                        }
                        // pts1 now = duration of the audio in the packet (0 for subpicture)
                        if (haspts)
                        {
                            pts0 = PsTimestamps.ReadPts(buf, 23 + sysoffs);
                            pts1 += pts0;
                        }
                        if (audch < 0 || audch >= 64)
                        {
                            // invalid audio channel: ignore
                        }
                        else if (haspts)
                        {
                            AudChannel ach = thisvob.AudCh[audch];
                            if (ach.AudPts.Count != 0)
                            {
                                var prev = ach.AudPts[^1];
                                // DTS length is unknowable: backfill; else add mp2 span carry
                                if ((audch & 0x38) == 0x18) // is this DTS?
                                    prev.Pts1 = pts0;
                                else
                                    prev.Pts1 += backpts1;

                                bool show = true;
                                if (prev.Pts1 < pts0)
                                {
                                    if (audch >= 32)
                                        show = false; // subpicture gap: no truncation
                                    // else: audio discontinuity warning
                                }
                                else if (prev.Pts1 > pts0)
                                {
                                    // pts moves backwards warning
                                }
                                else
                                    show = false;
                                if (show)
                                    prev.Pts1 = pts0;
                                ach.AudPts[^1] = prev;
                            }
                            ach.AudPts.Add(new AudPts { Pts0 = pts0, Pts1 = pts1, ASect = cursect });
                        }
                    }

                    // scan subtitle data to remap colours (identity here) and update the end pts
                    if (buf[0] == 0 && buf[1] == 0 && buf[2] == 1 && buf[3] == Mpid.Pack
                        && buf[14 + sysoffs] == 0 && buf[15 + sysoffs] == 0 && buf[16 + sysoffs] == 1
                        && buf[17 + sysoffs] == Mpid.Private1)
                    {
                        int dptr = buf[22 + sysoffs] + 23 + sysoffs;
                        // NOTE: reference reads the PES length at fixed offset 18 here (dvdvob.c:1799)
                        int ml = (int)Be.Read2(buf, 18) + 20 + sysoffs;
                        int st = buf[dptr];
                        dptr++; // skip sub-stream ID
                        if ((st & 0xe0) == 0x20) // subpicture stream
                        {
                            var ach = thisvob.AudCh[st];
                            long delta = crs[st & 31].ProcRemap(buf, dptr, ml - dptr);
                            if (ach.AudPts.Count != 0 && delta != 0)
                            {
                                var last = ach.AudPts[^1];
                                last.Pts1 += delta;
                                ach.AudPts[^1] = last;
                            }
                        }
                    }

                    cursect++;
                    fsect++;
                    inoffset += SectorSize;
                    writeFile!.Write(buf, 0, SectorSize);
                }

                if (thisvob.NumVobus != 0)
                {
                    FinishVideoScan(thisvob, prevvidsect, vsi);
                    // find end of audio
                    long finalaudiopts = -1;
                    for (int i = 0; i < 32; i++)
                    {
                        var ach = thisvob.AudCh[i];
                        if (ach.AudPts.Count != 0 && ach.AudPts[^1].Pts1 > finalaudiopts)
                            finalaudiopts = ach.AudPts[^1].Pts1;
                    }
                    // pin down all video vobus: two passes (exact PTS / PTS off by half),
                    // third pass accepts with warning (dvdvob.c:1837-1880)
                    for (int i = 0; i < 3; i++)
                    {
                        long ptsAlign = -1;
                        bool complained = false;
                        for (int j = 0; j < thisvob.NumVobus; j++)
                        {
                            VobuInfo vi = thisvob.Vobus[j];
                            if (vi.HasVideo)
                            {
                                if (ptsAlign == -1)
                                {
                                    ptsAlign = vi.FirstVideoPts * 2;
                                    if (i == 1)
                                        ptsAlign++;
                                }
                                vi.VideoPts0 = CalcPts(i == 2, ref complained, ref ptsAlign,
                                    vi.FirstVideoPts, -vi.FirstIField);
                                vi.VideoPts1 = CalcPts(i == 2, ref complained, ref ptsAlign,
                                    vi.FirstVideoPts, -vi.FirstIField + vi.NumFields);
                                if (complained && i < 2)
                                    break; // looks like a dud; try the next pass
                                vi.SectPts0 = vi.VideoPts0;
                                if (j + 1 == thisvob.NumVobus && finalaudiopts > vi.VideoPts1)
                                    vi.SectPts1 = finalaudiopts;
                                else
                                    vi.SectPts1 = vi.VideoPts1;
                            }
                        }
                        if (!complained)
                            break;
                    }
                    // guess at non-video vobus (dvdvob.c:1881-1984)
                    for (int i = 0; i < thisvob.NumVobus; i++)
                    {
                        VobuInfo vi = thisvob.Vobus[i];
                        if (vi.HasVideo)
                            continue;
                        long firstaudiopts = -1, p;
                        for (int j = 0; j < 32; j++)
                        {
                            var ach = thisvob.AudCh[j];
                            for (int k = 0; k < ach.AudPts.Count; k++)
                                if (ach.AudPts[k].ASect >= vi.Sector)
                                {
                                    if (firstaudiopts == -1 || ach.AudPts[k].Pts0 < firstaudiopts)
                                        firstaudiopts = ach.AudPts[k].Pts0;
                                    break;
                                }
                        }
                        if (firstaudiopts == -1)
                        {
                            // cannot detect pts; use SCR instead
                            firstaudiopts = PsTimestamps.ReadScr(vi.SectData, 4) + 4 * 147;
                        }
                        if (i != 0)
                        {
                            long frpts = _va.GetFramePts();
                            p = firstaudiopts - thisvob.Vobus[i - 1].SectPts0;
                            // ensure this is a multiple of a framerate, just to be nice
                            p += frpts - 1;
                            p -= p % frpts;
                            p += thisvob.Vobus[i - 1].SectPts0;
                            if (p < thisvob.Vobus[i - 1].SectPts1)
                                throw new InvalidDataException(
                                    $"pts {firstaudiopts} rounded up to {p} at rate {frpts} lies within previous vobu {i - 1}");
                            thisvob.Vobus[i - 1].SectPts1 = p;
                        }
                        else
                            throw new InvalidDataException(
                                "Cannot infer pts for VOBU if there is no audio or video and it is the first VOBU.");
                        vi.SectPts0 = p;
                        if (i + 1 == thisvob.NumVobus)
                        {
                            // end of the vob: use the final audio pts as the last pts
                            if (finalaudiopts > vi.SectPts0)
                                p = finalaudiopts;
                            else
                                p = vi.SectPts0 + _va.GetFramePts(); // one frame buffer
                        }
                        else if (thisvob.Vobus[i + 1].HasVideo)
                            p = thisvob.Vobus[i + 1].SectPts0;
                        else
                            continue; // next audio-only vobu will backfill
                        if (p <= vi.SectPts0)
                            throw new InvalidDataException(
                                "Audio and video are too poorly synchronised; you must remultiplex.");
                        vi.SectPts1 = p;
                    }
                }
            }
        }
        finally
        {
            writeFile?.Flush();
            writeFile?.Dispose();
        }

        int nv = 0;
        foreach (var v in _va.Vobs) nv += v.NumVobus;
        if (nv == 0)
            throw new InvalidDataException("no VOBUs found.");
    }

    private static bool IsDvdauthorData(byte[] buf)
    {
        // strcmp(buf + 20, "dvdauthor-data") == 0
        ReadOnlySpan<byte> tag = "dvdauthor-data"u8;
        for (int i = 0; i < tag.Length; i++)
            if (buf[20 + i] != tag[i])
                return false;
        return buf[20 + tag.Length] == 0;
    }

    /// <summary>
    /// Walks a spumux "dvdauthor-data" pad pack (dvdvob.c:1200-1354) so malformed
    /// packets are rejected the same way, then discards it. Colormap and button
    /// data are intentionally ignored (sanctioned deviation; palette comes from
    /// AuthorOptions.PgcPalette and SET_COLOR indexes are already final).
    /// </summary>
    private static void ParseDvdauthorDataPack(byte[] buf, long inoffset)
    {
        int i = 35;
        if (buf[i] != 2)
            throw new InvalidDataException(
                $"dvd info packet at inoffset 0x{inoffset:x} is unexpected version {buf[i]}");
        switch (buf[i + 1]) // packet type
        {
            case 1: // subtitle/menu color and button information
                i += 3;
                i += 8; // skip start pts and end pts
                while (buf[i] != 0xff)
                {
                    switch (buf[i])
                    {
                        case 1: // new colormap (ignored: identity remap)
                            i += 2 + 3 * buf[i + 1];
                            break;
                        case 2: // new buttoncoli (ignored: no buttons in subset)
                            i += 2 + 8 * buf[i + 1];
                            break;
                        case 3: // button position information (ignored: no buttons in subset)
                        {
                            int nrbuttons = buf[i + 1];
                            i += 2;
                            for (int j = 0; j < nrbuttons; j++)
                            {
                                SkipCString(buf, ref i); // button name
                                i += 2; // modifier
                                i += 1; // auto action
                                i += 9; // grp, x1, y1, x2, y2
                                SkipCString(buf, ref i); // up
                                SkipCString(buf, ref i); // down
                                SkipCString(buf, ref i); // left
                                SkipCString(buf, ref i); // right
                            }
                            break;
                        }
                        default:
                            throw new InvalidDataException(
                                $"dvd info packet command within subtitle at inoffset 0x{inoffset:x}: {buf[i]}");
                    }
                }
                break;
            default:
                throw new InvalidDataException(
                    $"unknown dvdauthor-data packet type at inoffset 0x{inoffset:x}: {buf[i + 1]}");
        }
    }

    private static void SkipCString(byte[] buf, ref int i)
    {
        while (buf[i] != 0) i++;
        i++;
    }

    // -------------------------------------------------------------- MarkChapters

    private static long PAbs(long pts) => pts < 0 ? -pts : pts;

    /// <summary>findnearestvobu (dvdvob.c:2026-2045).</summary>
    private static int FindNearestVobu(Vob va, long pts)
    {
        int l = 0, h = va.NumVobus - 1;
        if (h < 0)
            return -1;
        pts += va.Vobus[0].SectPts0;
        int i = VobSearch.FindVobu(va, pts, l, h);
        if (i + 1 < va.NumVobus && i >= 0
            && PAbs(pts - va.Vobus[i + 1].SectPts0) < PAbs(pts - va.Vobus[i].SectPts0))
            i++;
        return i;
    }

    /// <summary>MarkChapters (dvdvob.c:2047-2189).</summary>
    public static void MarkChapters(VobGroup va)
    {
        // mark start and stop points (scellid/ecellid temporarily hold VOBU indexes)
        int lastvobuid = -1;
        foreach (var pgc in va.AllPgcs)
            foreach (var thissource in pgc.Sources)
                foreach (var cell in thissource.Cells)
                {
                    int v = FindNearestVobu(thissource.Vob, cell.StartPts);
                    if (v >= 0 && v < thissource.Vob.NumVobus)
                        thissource.Vob.Vobus[v].VobCellId = 1; // cell starts here
                    cell.SCellId = v;
                    // reference warns here if the VOBU's GOP may not be closed (FirstIField != 0)
                    _ = lastvobuid;
                    if (cell.EndPts >= 0)
                    {
                        v = FindNearestVobu(thissource.Vob, cell.EndPts);
                        if (v >= 0 && v < thissource.Vob.NumVobus)
                            thissource.Vob.Vobus[v].VobCellId = 1; // another cell starts here
                    }
                    else
                        v = thissource.Vob.NumVobus; // cell goes to end of vob
                    cell.ECellId = v;
                    lastvobuid = v;
                }

        // assign real cell ids and first/last VOBU-in-cell indexes
        foreach (var vob in va.Vobs)
        {
            int cellvobu = 0;
            int cellid = 0;
            vob.Vobus[0].VobCellId = 1; // ensure first vobu starts a cell
            for (int j = 0; j < vob.NumVobus; j++)
            {
                VobuInfo thisvobu = vob.Vobus[j];
                if (thisvobu.VobCellId != 0)
                {
                    cellid++;
                    cellvobu = j;
                }
                thisvobu.VobCellId = cellid + vob.VobId * 256;
                thisvobu.FirstVobuInCell = cellvobu;
            }
            cellvobu = vob.NumVobus - 1;
            for (int j = cellvobu; j >= 0; j--)
            {
                VobuInfo thisvobu = vob.Vobus[j];
                thisvobu.LastVobuInCell = cellvobu;
                if (thisvobu.FirstVobuInCell == j)
                    cellvobu = j - 1;
            }
            vob.NumCells = cellid;
            if (cellid >= 256)
                throw new InvalidDataException($"VOB has too many cells ({cellid}, 256 allowed)");
        }

        // replace scellid/ecellid VOBU indexes with the corresponding cell ids
        foreach (var pgc in va.AllPgcs)
            foreach (var thissource in pgc.Sources)
                foreach (var thiscell in thissource.Cells)
                {
                    if (thiscell.SCellId < 0)
                        thiscell.SCellId = 1;
                    else if (thiscell.SCellId < thissource.Vob.NumVobus)
                        thiscell.SCellId = thissource.Vob.Vobus[thiscell.SCellId].VobCellId & 255;
                    else
                        thiscell.SCellId = thissource.Vob.NumCells + 1;
                    if (thiscell.ECellId < 0)
                        thiscell.ECellId = 1;
                    else if (thiscell.ECellId < thissource.Vob.NumVobus)
                        thiscell.ECellId = thissource.Vob.Vobus[thiscell.ECellId].VobCellId & 255;
                    else
                        thiscell.ECellId = thissource.Vob.NumCells + 1;
                    pgc.NumCells += thiscell.ECellId - thiscell.SCellId;
                    if (thiscell.SCellId != thiscell.ECellId && thiscell.IsChapter != CellType.Neither)
                    {
                        pgc.NumPrograms++;
                        if (thiscell.IsChapter == CellType.ChapterProgram)
                            pgc.NumChapters++;
                        if (pgc.NumPrograms >= 256)
                            throw new InvalidDataException(
                                $"PGC has too many programs ({pgc.NumPrograms}, 256 allowed)");
                    }
                }
    }
}
