// IFO/BUP generation: VTS_PTT_SRPT, VTS_PGCI (PGC header, program map, cell
// playback/position tables), VTS_TMAPTI, C_ADT, VOBU_ADMAP, the VTSI_MAT and
// VMGI_MAT headers, VMG TT_SRPT and VTS_ATRT -- all byte layouts and running
// sector arithmetic per the reference.
//
// Ported from dvdauthor 0.7.2 dvdifo.c and dvdpgc.c (GPL-2+), with ScanIfo from
// dvdauthor.c, Copyright (C) 2002-2016 the dvdauthor authors.
// This file is part of DVDMaker, licensed GPL-2.0-or-later; see LICENSE.

using System.Text;

namespace DVDMaker.Core.DvdAuthor;

/// <summary>Growable zero-filled buffer with big-endian writes (bigbuf, dvdifo.c:31-113).</summary>
internal sealed class BigBuf
{
    private byte[] _buf = new byte[2048];
    private int _size;

    private void Need(int sizeneeded)
    {
        if (sizeneeded > _buf.Length)
        {
            int newlen = (sizeneeded + 2047) / 2048 * 2048;
            Array.Resize(ref _buf, newlen);
        }
        if (sizeneeded > _size)
            _size = sizeneeded;
    }

    public void Write1(int o, byte b) { Need(o + 1); _buf[o] = b; }
    public void Write2(int o, uint w) { Need(o + 2); Be.Write2(_buf, o, w); }
    public void Write4(int o, uint l) { Need(o + 4); Be.Write4(_buf, o, l); }

    /// <summary>Content padded with zeros up to len bytes.</summary>
    public byte[] ToArray(int len)
    {
        Need(len);
        var outb = new byte[len];
        Array.Copy(_buf, outb, len);
        return outb;
    }
}

internal static class IfoWriter
{
    private const int MinIfoSectors = 16; // MIN_IFO_SECTORS, dvdifo.c:36
    private const string ProviderStr = "DVDAuthor 0.7.2"; // PACKAGE_STRING, written at VMGI_MAT 0x40
    private const int ProviderSize = 32;

    // ------------------------------------------------------------ PGC (dvdpgc.c)

    /// <summary>genpgc (dvdpgc.c:158-420), title subset: no menus, buttons, pre/post/cell commands.</summary>
    private static int GenPgc(byte[] buf, int off, VobGroup va, PgcInfo thispgc)
    {
        // PGC header
        buf[off + 2] = (byte)thispgc.NumPrograms;
        buf[off + 3] = (byte)thispgc.NumCells;
        Be.Write4(buf, off + 4, va.BuildTimeEven(VobSearch.GetPtsSpan(thispgc))); // BCD playback time
        // off+8..11 prohibited user ops -- none
        for (int i = 0; i < va.NumAudioTracks; i++)
        {
            if (va.Ad[i].Aid != 0)
                buf[off + 12 + i * 2] = (byte)(0x80 | (va.Ad[i].Aid - 1)); // PGC_AST_CTL
        }
        for (int i = 0; i < va.NumSubpictureTracks; i++)
        {
            bool e = false;
            for (int m = 0; m < 4; m++)
                if ((thispgc.SubpMap[i, m] & 128) != 0)
                {
                    buf[off + 28 + i * 4 + m] = (byte)(thispgc.SubpMap[i, m] & 127); // PGC_SPST_CTL
                    e = true;
                }
            if (e)
                buf[off + 28 + i * 4] |= 0x80; // stream-available flag
        }
        buf[off + 163] = (byte)thispgc.PauseLen; // PGC still time
        for (int i = 0; i < 16; i++) // colour lookup table (0, Y, Cr, Cb)
            Be.Write4(buf, off + 164 + i * 4,
                thispgc.Colors.Color[i] < ColorInfo.Unused ? (uint)thispgc.Colors.Color[i] : 0x108080u);

        int d = 0xEC; // command table goes here
        {
            // no jumppad / pre / buttons: pre command count 0; a single "Exit" post command
            int cd = off + d + 8;
            int preptr = cd;
            int postptr = cd;
            buf[cd] = 0x30; buf[cd + 1] = 0x01; // exit (dvdpgc.c:245)
            // remaining 6 bytes zero
            cd += 8;
            int cellptr = cd;

            Be.Write2(buf, off + 228, (uint)d); // offset to commands
            Be.Write2(buf, off + d, (uint)((postptr - preptr) / 8)); // nr pre commands
            Be.Write2(buf, off + d + 2, (uint)((cellptr - postptr) / 8)); // nr post commands
            Be.Write2(buf, off + d + 4, (uint)((cd - cellptr) / 8)); // nr cell commands
            Be.Write2(buf, off + d + 6, (uint)(cd - (off + d) - 1)); // end address rel. to command table
            d = cd - off;
        }

        if (thispgc.Sources.Count != 0)
        {
            // program map
            Be.Write2(buf, off + 230, (uint)d);
            int j = 1;
            foreach (var thissource in thispgc.Sources)
                foreach (var cell in thissource.Cells)
                {
                    if (cell.SCellId == cell.ECellId)
                        continue; // empty cell
                    if (cell.IsChapter != CellType.Neither)
                        buf[off + d++] = (byte)j; // this cell starts a program
                    j += cell.ECellId - cell.SCellId;
                }
            d += d & 1; // round up to word boundary

            // cell playback information table
            Be.Write2(buf, off + 232, (uint)d);
            j = -1;
            int cellline = 1;
            bool notseamless = true; // first cell never seamless
            foreach (var thissource in thispgc.Sources)
                foreach (var cell in thissource.Cells)
                    for (int l = cell.SCellId; l < cell.ECellId; l++)
                    {
                        int id = thissource.Vob.VobId * 256 + l;
                        for (int m = 0; m < va.NumAudioTracks; m++)
                            if (j >= 0 && va.GetAudCh(m) >= 0
                                && Attributes.CalcAudioGap(va, j, id, va.GetAudCh(m)) != 0)
                                notseamless = true;
                        buf[off + d] = (byte)((notseamless ? 0 : 8 /* seamless multiplex */)
                            | (j + 1 != id ? 2 /* STC discontinuity */ : 0));
                        notseamless = false;
                        j = id;

                        int vi = VobSearch.FindCellVobu(thissource.Vob, l);
                        long firsttime = thissource.Vob.Vobus[vi].SectPts0;
                        Be.Write4(buf, off + 8 + d, (uint)thissource.Vob.Vobus[vi].Sector); // first VOBU start
                        // first ILVU end sector not supported
                        vi = VobSearch.FindCellVobu(thissource.Vob, l + 1) - 1;
                        if (l == cell.ECellId - 1)
                        {
                            if (cell.PauseLen > 0)
                            {
                                buf[off + 2 + d] = (byte)cell.PauseLen; // cell still time
                                notseamless = true;
                            }
                            // (cell commands out of scope)
                        }
                        _ = cellline;
                        Be.Write4(buf, off + 4 + d,
                            va.BuildTimeEven(thissource.Vob.Vobus[vi].SectPts1 - firsttime)); // playback time
                        Be.Write4(buf, off + 16 + d, (uint)thissource.Vob.Vobus[vi].Sector); // last VOBU start
                        Be.Write4(buf, off + 20 + d, (uint)thissource.Vob.Vobus[vi].LastSector); // last VOBU end
                        d += 24;
                    }

            // cell position information table
            Be.Write2(buf, off + 234, (uint)d);
            foreach (var thissource in thispgc.Sources)
                foreach (var cell in thissource.Cells)
                    for (int k = cell.SCellId; k < cell.ECellId; k++)
                    {
                        buf[off + 1 + d] = (byte)thissource.Vob.VobId;
                        buf[off + 3 + d] = (byte)k;
                        d += 4;
                    }
        }

        return d;
    }

    /// <summary>createpgcgroup + CreatePGC (dvdpgc.c:422-563) for VTYPE_VTS; returns whole sectors.</summary>
    public static byte[] CreatePgc(VobGroup va, IReadOnlyList<PgcInfo> pgcs)
    {
        int totcells = 0;
        foreach (var p in pgcs) totcells += p.NumCells;
        var buf = new byte[(pgcs.Count * (236 + 256 + 16) + totcells * (24 + 4) + 4096 + 2047) / 2048 * 2048 + 2048];

        int len = pgcs.Count; // nr program chains (no entry duplicates in subset)
        Be.Write2(buf, 0, (uint)len);
        len = len * 8 + 8;
        int pgcidx = 8;
        int nrtitles = 0;
        foreach (var pgc in pgcs)
        {
            ++nrtitles;
            buf[pgcidx] = (byte)(0x80 | nrtitles); // title type & nr for VTS_PGC
            Be.Write4(buf, pgcidx + 4, (uint)len); // offset to VTS_PGC
            len += GenPgc(buf, len, va, pgc);
            pgcidx += 8;
        }
        Be.Write4(buf, 4, (uint)(len - 1)); // end address

        int ph = (len + 2047) & ~2047;
        var outb = new byte[ph];
        Array.Copy(buf, outb, len);
        return outb;
    }

    // ------------------------------------------------- VTS tables (dvdifo.c)

    /// <summary>getvoblen (dvdifo.c:204-214).</summary>
    private static int GetVobLen(VobGroup va)
    {
        for (int i = va.Vobs.Count - 1; i >= 0; i--)
            if (va.Vobs[i].NumVobus != 0)
                return va.Vobs[i].Vobus[va.Vobs[i].NumVobus - 1].LastSector + 1;
        return 0;
    }

    /// <summary>globalfindvobu (dvdifo.c:161-202).</summary>
    private static VobuInfo? GlobalFindVobu(PgcInfo ch, int pts)
    {
        foreach (var thissource in ch.Sources)
        {
            foreach (var thiscell in thissource.Cells)
            {
                int span = 0;
                int fv = VobSearch.FindCellVobu(thissource.Vob, thiscell.SCellId);
                if (pts < 0)
                    return thissource.Vob.Vobus[fv];
                for (int ci = thiscell.SCellId; ci < thiscell.ECellId; ci++)
                    span += (int)VobSearch.GetCellPts(thissource.Vob, ci);
                if (pts < span)
                {
                    int r = VobSearch.FindVobu(thissource.Vob,
                        pts + thissource.Vob.Vobus[fv].SectPts0, fv, thissource.Vob.NumVobus - 1);
                    return thissource.Vob.Vobus[r];
                }
                pts -= span;
            }
        }
        return null;
    }

    /// <summary>get_pgc_duration_seconds (dvdifo.c:228-236).</summary>
    private static int GetPgcDurationSeconds(VobGroup va, PgcInfo pgc) =>
        (int)((VobSearch.GetPtsSpan(pgc) - 1) / va.GetRateDenom());

    /// <summary>secunit (dvdifo.c:238-247).</summary>
    private static int SecUnit(int ns)
    {
        const int maxunits = 2040;
        if (ns == 0)
            return 1;
        return (ns + maxunits - 1) / maxunits;
    }

    private static int TmaptBlockSize(VobGroup va, PgcInfo pgc)
    {
        int v = GetPgcDurationSeconds(va, pgc);
        v /= SecUnit(v);
        return v * 4 + 4;
    }

    private static int SizeTmapt(VobGroup va, IReadOnlyList<PgcInfo> pgcs)
    {
        int s = 0;
        foreach (var p in pgcs)
            s += TmaptBlockSize(va, p);
        return s + pgcs.Count * 4 + 8;
    }

    /// <summary>CreateTMAPT (dvdifo.c:276-344): VTS_TMAPTI with time maps for each PGC.</summary>
    public static byte[] CreateTmapt(VobGroup va, IReadOnlyList<PgcInfo> pgcs)
    {
        int size = SizeTmapt(va, pgcs);
        int total = (size + 2047) & ~2047;
        var outb = new byte[total];
        int p = 0;

        Be.Write2(outb, 0, (uint)pgcs.Count); // nr program chains, low word
        // 2..3: high word 0
        Be.Write4(outb, 4, (uint)(size - 1)); // end address
        p = 8;
        int mapblock = 8 + 4 * pgcs.Count;
        foreach (var pgc in pgcs)
        {
            Be.Write4(outb, p, (uint)mapblock); // offset to VTS_TMAP
            p += 4;
            mapblock += TmaptBlockSize(va, pgc);
        }
        foreach (var thispgc in pgcs)
        {
            int numtmapt = GetPgcDurationSeconds(va, thispgc);
            int units = SecUnit(numtmapt);
            numtmapt /= units;
            outb[p] = (byte)units; // time unit, seconds
            outb[p + 1] = 0;
            Be.Write2(outb, p + 2, (uint)numtmapt); // nr entries
            p += 4;
            if (numtmapt > 0)
            {
                const int ptsbase = 0; // "this matches Bullitt", dvdifo.c:313
                VobuInfo? vobu1 = GlobalFindVobu(thispgc, ptsbase + units * va.GetRateDenom());
                for (int j = 0; j < numtmapt; j++)
                {
                    VobuInfo? vobu2 = GlobalFindVobu(thispgc, ptsbase + (j + 2) * units * va.GetRateDenom());
                    uint v = (uint)vobu1!.Sector;
                    if (vobu2 == null || vobu1.VobCellId != vobu2.VobCellId)
                        v |= 0x80000000; // next entry is for a different cell
                    Be.Write4(outb, p, v);
                    p += 4;
                    vobu1 = vobu2;
                }
            }
        }
        return outb; // remainder already zero
    }

    /// <summary>numsectVOBUAD (dvdifo.c:346-353).</summary>
    private static int NumSectVobuAd(VobGroup va)
    {
        int nv = 0;
        foreach (var v in va.Vobs) nv += v.NumVobus;
        return (4 + nv * 4 + 2047) / 2048;
    }

    /// <summary>CreateCellAddressTable (dvdifo.c:355-389): VTS_C_ADT.</summary>
    public static byte[] CreateCellAddressTable(VobGroup va)
    {
        var b = new BigBuf();
        int p = 8;
        foreach (var thisvob in va.Vobs)
        {
            int i;
            for (i = 0; i < thisvob.NumVobus; i++)
            {
                if (i == 0 || thisvob.Vobus[i].VobCellId != thisvob.Vobus[i - 1].VobCellId)
                {
                    // starting a new cell
                    if (i != 0)
                    {
                        b.Write4(p + 8, (uint)thisvob.Vobus[i - 1].LastSector); // end previous entry
                        p += 12;
                    }
                    b.Write2(p, (uint)(thisvob.Vobus[i].VobCellId >> 8)); // VOBidn
                    b.Write1(p + 2, (byte)thisvob.Vobus[i].VobCellId); // CELLidn
                    b.Write4(p + 4, (uint)thisvob.Vobus[i].Sector); // starting sector
                }
            }
            b.Write4(p + 8, (uint)thisvob.Vobus[i - 1].LastSector); // ending sector in last entry
            p += 12;
        }
        b.Write4(4, (uint)(p - 1)); // end address
        b.Write2(0, (uint)va.Vobs.Count); // number of vobs
        p = (p + 2047) & ~2047;
        return b.ToArray(p);
    }

    /// <summary>CreateVOBUAD (dvdifo.c:391-423): VOBU_ADMAP.</summary>
    public static byte[] CreateVobuAd(VobGroup va)
    {
        int nv = 0;
        foreach (var v in va.Vobs) nv += v.NumVobus;
        int total = (4 + nv * 4 + 2047) & ~2047;
        var outb = new byte[total];
        Be.Write4(outb, 0, (uint)(nv * 4 + 3)); // end address
        int p = 4;
        foreach (var thisvob in va.Vobs)
            foreach (var vobu in thisvob.Vobus)
            {
                Be.Write4(outb, p, (uint)vobu.Sector);
                p += 4;
            }
        return outb;
    }

    /// <summary>Create_PTT_SRPT (dvdifo.c:425-465).</summary>
    public static byte[] CreatePttSrpt(IReadOnlyList<PgcInfo> pgcs)
    {
        var b = new BigBuf();
        b.Write2(0, (uint)pgcs.Count); // nr titles
        int p = 8 + pgcs.Count * 4;
        if (p > 2048)
            throw new InvalidOperationException("VTS_PTT_SRPT pgc pointers exceed first sector");
        for (int j = 0; j < pgcs.Count; j++)
        {
            var pgc = pgcs[j];
            int pgm = 1;
            b.Write4(8 + j * 4, (uint)p); // offset to VTS_PTT for title
            foreach (var src in pgc.Sources)
                foreach (var thiscell in src.Cells)
                {
                    if (thiscell.SCellId != thiscell.ECellId)
                        switch (thiscell.IsChapter)
                        {
                            case CellType.ChapterProgram:
                                b.Write1(1 + p, (byte)(j + 1)); // PGCN low byte
                                b.Write1(3 + p, (byte)pgm); // PGN low byte
                                p += 4;
                                goto case CellType.Program; // fallthru
                            case CellType.Program:
                                pgm++;
                                break;
                            case CellType.Neither:
                                break;
                        }
                }
        }
        b.Write4(4, (uint)(p - 1)); // end address
        p = (p + 2047) & ~2047;
        return b.ToArray(p);
    }

    /// <summary>BuildAVInfo (dvdifo.c:504-576) at IFO offset `off` (0x200 for VTS title domain).</summary>
    private static void BuildAvInfo(byte[] buf, int off, VobGroup va)
    {
        int[] widescreenBits = { 0, 0x100, 0x200, 2 }; // VW_NONE..VW_CROP
        Be.Write2(buf, off, (uint)(
              (va.Vd.Mpeg == VideoMpeg.Mpeg2 ? 0x4000 : 0)
            | widescreenBits[(int)va.Vd.Wide]
            | (va.Vd.Format == VideoFormat.Pal ? 0x1000 : 0)
            | (va.Vd.Aspect == VideoAspect.A16x9 ? 0xc00 : 0x300)
            | ((va.Vd.Caption & 1) != 0 ? 0x80 : 0)
            | ((va.Vd.Caption & 2) != 0 ? 0x40 : 0)
            | (((int)va.Vd.Res - 1) << 3)));
        buf[off + 3] = (byte)va.NumAudioTracks;
        for (int i = 0; i < va.NumAudioTracks; i++)
        {
            buf[off + 4 + i * 8] = (byte)(((int)va.Ad[i].Format - 1) << 6); // audio coding mode
            if (va.Ad[i].LangPresent == LangPresent.Lang)
            {
                buf[off + 4 + i * 8] |= 4; // language type = as per language code
                buf[off + 6 + i * 8] = va.Ad[i].Lang0;
                buf[off + 7 + i * 8] = va.Ad[i].Lang1;
            }
            if (va.Ad[i].DolbySurround)
            {
                buf[off + 4 + i * 8] |= 2; // application mode = surround
                buf[off + 11 + i * 8] = 8; // suitable for Dolby surround decoding
            }
            buf[off + 5 + i * 8] = (byte)(
                  (((int)va.Ad[i].Quant - 1) << 6)
                | (((int)va.Ad[i].Sample - 1) << 4)
                | (va.Ad[i].Channels - 1));
            buf[off + 9 + i * 8] = (byte)va.Ad[i].Content; // audio code extension
        }
        buf[off + 0x55] = (byte)va.NumSubpictureTracks;
        for (int i = 0; i < va.NumSubpictureTracks; i++)
        {
            // coding mode always RLE
            if (va.Sp[i].LangPresent == LangPresent.Lang)
            {
                buf[off + 0x56 + i * 6] = 1; // language type = as per language code
                buf[off + 0x58 + i * 6] = va.Sp[i].Lang0;
                buf[off + 0x58 + i * 6 + 1] = va.Sp[i].Lang1;
            }
            buf[off + 0x56 + i * 6 + 5] = (byte)va.Sp[i].Content; // code extension
        }
    }

    /// <summary>
    /// WriteIFO + WriteIFOs (dvdifo.c:587-726) for a menu-less titleset: builds the
    /// whole VTS IFO image and writes it to {fbase}_0.IFO and {fbase}_0.BUP.
    /// </summary>
    public static void WriteIfos(string fbase, VobGroup titlesVg, IReadOnlyList<PgcInfo> pgcs)
    {
        var hdr = new byte[2048];
        Encoding.ASCII.GetBytes("DVDVIDEO-VTS").CopyTo(hdr, 0);
        hdr[33] = 0x11; // version number
        Be.Write4(hdr, 128, 0x7ff); // end byte address of VTSI_MAT
        int nextsector = 1;

        Be.Write4(hdr, 0xC8, (uint)nextsector); // VTS_PTT_SRPT
        byte[] ptt = CreatePttSrpt(pgcs);
        nextsector += ptt.Length / 2048;

        Be.Write4(hdr, 0xCC, (uint)nextsector); // VTS_PGCI
        byte[] pgci = CreatePgc(titlesVg, pgcs);
        nextsector += pgci.Length / 2048;

        // no VTSM_PGCI_UT (no menus)

        Be.Write4(hdr, 0xD4, (uint)nextsector); // VTS_TMAPT
        byte[] tmapt = CreateTmapt(titlesVg, pgcs);
        nextsector += tmapt.Length / 2048;

        // no VTSM_C_ADT / VTSM_VOBU_ADMAP (no menus)

        Be.Write4(hdr, 0xE0, (uint)nextsector); // VTS_C_ADT
        byte[] cadt = CreateCellAddressTable(titlesVg);
        nextsector += cadt.Length / 2048;

        Be.Write4(hdr, 0xE4, (uint)nextsector); // VTS_VOBU_ADMAP
        byte[] vobuad = CreateVobuAd(titlesVg);
        nextsector += vobuad.Length / 2048;

        Be.Write4(hdr, 28, (uint)(nextsector - 1)); // last sector of IFO
        Be.Write4(hdr, 0xC4, (uint)nextsector); // start sector of title VOB
        if (pgcs.Count != 0)
            nextsector += GetVobLen(titlesVg);
        nextsector += (int)Be.Read4(hdr, 28); // offset by last sector of IFO (the BUP copy)
        if (nextsector < MinIfoSectors - 1)
            nextsector = MinIfoSectors - 1; // actual zero-padding left to the image builder
        Be.Write4(hdr, 12, (uint)nextsector); // last sector of title set (last sector of BUP)

        BuildAvInfo(hdr, 512, titlesVg);

        var ifo = new byte[hdr.Length + ptt.Length + pgci.Length + tmapt.Length + cadt.Length + vobuad.Length];
        int o = 0;
        foreach (var part in new[] { hdr, ptt, pgci, tmapt, cadt, vobuad })
        {
            part.CopyTo(ifo, o);
            o += part.Length;
        }
        File.WriteAllBytes($"{fbase}_0.IFO", ifo);
        File.WriteAllBytes($"{fbase}_0.BUP", ifo);
    }

    // ---------------------------------------------------------- VMG (dvdifo.c)

    /// <summary>ScanIfo (dvdauthor.c:1095-1140): read back a written VTS IFO.</summary>
    public static VtsDef ScanIfo(string ifoPath)
    {
        using var h = new FileStream(ifoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buf = new byte[2048];
        h.ReadExactly(buf, 0, 2048);
        var vd = new VtsDef
        {
            HasMenu = Be.Read4(buf, 0xc0) != 0,
            NumSectors = (int)Be.Read4(buf, 0xc) + 1,
        };
        Array.Copy(buf, 0x22, vd.VtsCat, 0, 4);
        Array.Copy(buf, 0x100, vd.VtsSummary, 0, 0x300);
        h.ReadExactly(buf, 0, 2048); // VTS_PTT_SRPT is 2nd sector; only pgc pointers needed
        vd.NumTitles = (int)Be.Read2(buf, 0);
        vd.NumChapters = new int[vd.NumTitles];
        int first = 8 + vd.NumTitles * 4;
        int i;
        for (i = 0; i < vd.NumTitles - 1; i++)
        {
            int n = (int)Be.Read4(buf, 12 + i * 4);
            vd.NumChapters[i] = (n - first) / 4;
            first = n;
        }
        vd.NumChapters[i] = ((int)Be.Read4(buf, 4) + 1 - first) / 4;
        return vd;
    }

    /// <summary>Create_TT_SRPT (dvdifo.c:467-502).</summary>
    private static byte[] CreateTtSrpt(IReadOnlyList<VtsDef> vts, int vtsstart)
    {
        var b = new BigBuf();
        int j = vtsstart;
        int tn = 0;
        int p = 8;
        for (int i = 0; i < vts.Count; i++)
        {
            for (int k = 0; k < vts[i].NumTitles; k++)
            {
                b.Write1(0 + p, 0x3c);
                    // title type: one sequential PGC, jump/link/call allowed, no uop inhibitions
                b.Write1(1 + p, 0x1); // number of angles = 1
                b.Write2(2 + p, (uint)vts[i].NumChapters[k]); // number of chapters (PTTs)
                b.Write1(6 + p, (byte)(i + 1)); // VTSN
                b.Write1(7 + p, (byte)(k + 1)); // VTS_TTN
                b.Write4(8 + p, (uint)j); // start sector for VTS
                tn++;
                p += 12;
            }
            j += vts[i].NumSectors;
        }
        b.Write2(0, (uint)tn); // nr titles
        b.Write4(4, (uint)(p - 1)); // end address
        p = (p + 2047) & ~2047;
        return b.ToArray(p);
    }

    /// <summary>
    /// TocGen (dvdifo.c:728-908) for a menu-less disc: builds VIDEO_TS.IFO image
    /// (VMGI_MAT + FPC + TT_SRPT + VMG_VTS_ATRT) and writes it to fname.
    /// </summary>
    public static void TocGen(IReadOnlyList<VtsDef> vts, int vmgRateDenom, string fname)
    {
        var hdr = new byte[2048];
        Encoding.ASCII.GetBytes("DVDVIDEO-VMG").CopyTo(hdr, 0);
        hdr[0x21] = 0x11; // version number
        hdr[0x27] = 1; // number of volumes
        hdr[0x29] = 1; // volume number
        hdr[0x2a] = 1; // side ID
        Be.Write2(hdr, 0x3e, (uint)vts.Count); // number of title sets
        var prov = Encoding.ASCII.GetBytes(ProviderStr);
        Array.Copy(prov, 0, hdr, 0x40, Math.Min(prov.Length, ProviderSize - 1)); // provider ID
        hdr[0x86] = 4; // start address of FP_PGC = 0x400
        int nextsector = 1;

        Be.Write4(hdr, 0xc4, (uint)nextsector); // sector pointer to TT_SRPT
        nextsector += CreateTtSrpt(vts, 0).Length / 2048; // sizing pass

        // no VMGM_PGCI_UT (no menus)

        Be.Write4(hdr, 0xd0, (uint)nextsector); // sector pointer to VMG_VTS_ATRT
        nextsector += (8 + vts.Count * 0x30c + 2047) / 2048;

        // no VMGM_C_ADT / VMGM_VOBU_ADMAP (no menus)

        Be.Write4(hdr, 0x1c, (uint)(nextsector - 1)); // last sector of IFO
        int vtsstart = nextsector * 2; // two copies of everything above (IFO + BUP)
        if (vtsstart < 2 * MinIfoSectors)
            vtsstart = 2 * MinIfoSectors;
        Be.Write4(hdr, 0xc, (uint)(vtsstart - 1)); // last sector of VMG set (last sector of BUP)

        // FPC at 0x400
        hdr[0x407] = (byte)((vmgRateDenom == 90090 ? 3 : 1) << 6); // frame rate bits
        hdr[0x4e5] = 0xec; // offset to command table, low byte
        int offset = 0x4f4; // commands start after 8-byte command table header
        if (vts.Count != 0 && vts[0].HasMenu)
        {
            hdr[offset + 0] = 0x30; // jump to VTSM vts=1, ttn=1, menu=1
            hdr[offset + 1] = 0x06;
            hdr[offset + 2] = 0x00;
            hdr[offset + 3] = 0x01;
            hdr[offset + 4] = 0x01;
            hdr[offset + 5] = 0x83;
            hdr[offset + 6] = 0x00;
            hdr[offset + 7] = 0x00;
        }
        else
        {
            hdr[offset + 0] = 0x30; // jump to title 1
            hdr[offset + 1] = 0x02;
            hdr[offset + 2] = 0x00;
            hdr[offset + 3] = 0x00;
            hdr[offset + 4] = 0x00;
            hdr[offset + 5] = 0x01;
            hdr[offset + 6] = 0x00;
            hdr[offset + 7] = 0x00;
        }
        hdr[0x4ed] = 1; // number of pre commands, low byte
        Be.Write2(hdr, 0x4f2, (uint)(7 + hdr[0x4ed] * 8)); // end address rel. to command table
        Be.Write2(hdr, 0x82, 0x4ecu + Be.Read2(hdr, 0x4f2)); // end byte address of VMGI_MAT

        byte[] ttsrpt = CreateTtSrpt(vts, vtsstart); // generate it for real

        // VMG_VTS_ATRT: copies of menu and title attributes from all titlesets
        int atrtLen = 8 + vts.Count * 4 + vts.Count * 0x308;
        int atrtTotal = (atrtLen + 2047) & ~2047;
        var atrt = new byte[atrtTotal];
        int jj = 8 + vts.Count * 4;
        Be.Write2(atrt, 0, (uint)vts.Count);
        Be.Write4(atrt, 4, (uint)(vts.Count * 0x30c + 8 - 1)); // end address
        for (int i = 0; i < vts.Count; i++)
            Be.Write4(atrt, 8 + i * 4, (uint)(jj + i * 0x308)); // offset to VTS_ATRT i
        int po = jj;
        for (int i = 0; i < vts.Count; i++)
        {
            Be.Write4(atrt, po, 0x307); // end address of this record
            vts[i].VtsCat.CopyTo(atrt, po + 4);
            vts[i].VtsSummary.CopyTo(atrt, po + 8);
            po += 0x308;
        }

        var ifo = new byte[hdr.Length + ttsrpt.Length + atrt.Length];
        int o = 0;
        foreach (var part in new[] { hdr, ttsrpt, atrt })
        {
            part.CopyTo(ifo, o);
            o += part.Length;
        }
        File.WriteAllBytes(fname, ifo);
    }
}
