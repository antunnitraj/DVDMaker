// Core data model for the dvdauthor port: enums, per-VOBU/per-stream bookkeeping
// structures and the vobgroup attribute model, mirroring da-internal.h.
//
// Ported from dvdauthor 0.7.2 da-internal.h / dvdauthor.h / common.h (GPL-2+),
// Copyright (C) 2002-2016 the dvdauthor authors.
// This file is part of DVDMaker, licensed GPL-2.0-or-later; see LICENSE.

namespace DVDMaker.Core.DvdAuthor;

// da-internal.h:28-38 enums -- keep numeric values, they are baked into IFO bit fields.
internal enum VideoMpeg { None = 0, Mpeg1 = 1, Mpeg2 = 2 }                     // VM_*
internal enum VideoRes { None = 0, R720H = 1, R704H = 2, R352H = 3, R352L = 4 } // VS_*
internal enum VideoFormat { None = 0, Ntsc = 1, Pal = 2 }                      // VF_* (vformatdesc order)
internal enum VideoAspect { None = 0, A4x3 = 1, A16x9 = 2 }                    // VA_*
internal enum Widescreen { None = 0, NoLetterbox = 1, NoPanScan = 2, Crop = 3 } // VW_*
internal enum FrameRateCode                                                     // VR_*
{
    None = 0, NtscFilm = 1, Film = 2, Pal = 3, Ntsc = 4, F30 = 5, PalField = 6, NtscField = 7, F60 = 8
}
internal enum AudioFormat { None = 0, Ac3 = 1, Mp2 = 2, Pcm = 3, Dts = 4 }     // AF_*
internal enum AudioQuant { None = 0, Q16 = 1, Q20 = 2, Q24 = 3, Drc = 4 }      // AQ_*
internal enum SampleRate { None = 0, Khz48 = 1, Khz96 = 2 }                    // AS_*
internal enum LangPresent { None = 0, NoLang = 1, Lang = 2 }                   // AL_*

/// <summary>Cell chapter attribute (common.h:115-119).</summary>
internal enum CellType { Neither = 0, ChapterProgram = 1, Program = 2 }

/// <summary>MPEG header ID codes (common.h:30-73).</summary>
internal static class Mpid
{
    public const byte Picture = 0x00;
    public const byte Sequence = 0xb3;
    public const byte Extension = 0xb5;
    public const byte SequenceEnd = 0xb7;
    public const byte Gop = 0xb8;
    public const byte ProgramEnd = 0xb9;
    public const byte Pack = 0xba;
    public const byte System = 0xbb;
    public const byte Private1 = 0xbd;
    public const byte Pad = 0xbe;
    public const byte Private2 = 0xbf;
    public const byte AudioFirst = 0xc0;
    public const byte AudioLast = 0xdf;
    public const byte VideoFirst = 0xe0;
    public const byte VideoLast = 0xef;
}

/// <summary>Subpicture operation codes (common.h:75-97).</summary>
internal static class Spu
{
    public const byte FstaDsp = 0;
    public const byte StaDsp = 1;
    public const byte StpDsp = 2;
    public const byte SetColor = 3;
    public const byte SetContr = 4;
    public const byte SetDArea = 5;
    public const byte SetDspxa = 6;
    public const byte ChgColcon = 7;
    public const byte CmdEnd = 255;
}

/// <summary>Big-endian byte helpers (write2/write4/read2/read4, dvdauthor.c:255-281).</summary>
internal static class Be
{
    public static void Write2(byte[] p, int o, uint v)
    {
        p[o] = (byte)((v >> 8) & 255);
        p[o + 1] = (byte)(v & 255);
    }

    public static void Write4(byte[] p, int o, uint v)
    {
        p[o] = (byte)((v >> 24) & 255);
        p[o + 1] = (byte)((v >> 16) & 255);
        p[o + 2] = (byte)((v >> 8) & 255);
        p[o + 3] = (byte)(v & 255);
    }

    public static uint Read2(byte[] p, int o) => (uint)((p[o] << 8) | p[o + 1]);

    public static uint Read4(byte[] p, int o) =>
        ((uint)p[o] << 24) | ((uint)p[o + 1] << 16) | ((uint)p[o + 2] << 8) | p[o + 3];
}

/// <summary>Describes a VOBU in a VOB (da-internal.h:64-77).</summary>
internal sealed class VobuInfo
{
    public int Sector;              // starting sector nr within title-VOB domain (space 1)
    public int LastSector;          // ending sector nr of VOBU, space 1
    public int FSect;               // sector nr within its output VOB file
    public int FNum;                // output VOB file number (1-based for titles)
    public int VobCellId;           // cell ID in low byte, VOB ID in rest
    public int FirstVobuInCell;
    public int LastVobuInCell;
    public bool HasSeqEnd;
    public bool HasVideo;
    public long VideoPts0, VideoPts1;   // videopts[2]
    public long SectPts0, SectPts1;     // sectpts[2] -> PCI vobu_s/e_ptm
    public long FirstVideoPts = -1;
    public int NumRef;                  // nr used entries of LastRefSect
    public int FirstIField;             // leading fields belonging to previous GOP
    public int NumFields;
    public readonly int[] LastRefSect = new int[3]; // sector of last sector of ref frames 1..3
    public readonly byte[] SectData = new byte[0x26]; // saved PACK + system header
}

/// <summary>Describes a packet in an audio/subpicture stream (da-internal.h:132-135).</summary>
internal struct AudPts
{
    public long Pts0, Pts1;  // start and end time of packet
    public int ASect;        // sector number in title-VOB space
}

/// <summary>Describes a video stream (da-internal.h:84-86).</summary>
internal sealed class VideoDesc
{
    public VideoMpeg Mpeg;
    public VideoRes Res;
    public VideoFormat Format;
    public VideoAspect Aspect;
    public Widescreen Wide;
    public FrameRateCode Rate;
    public int Caption;      // bit0 = field1, bit1 = field2

    public VideoDesc Clone() => (VideoDesc)MemberwiseClone();
    public void CopyFrom(VideoDesc o)
    {
        Mpeg = o.Mpeg; Res = o.Res; Format = o.Format; Aspect = o.Aspect;
        Wide = o.Wide; Rate = o.Rate; Caption = o.Caption;
    }
}

/// <summary>Describes an audio stream (da-internal.h:88-98).</summary>
internal sealed class AudioDesc
{
    public AudioFormat Format;
    public AudioQuant Quant;
    public bool DolbySurround;   // adolby == AD_SURROUND
    public int Channels;         // 1..8, 0 = unset
    public LangPresent LangPresent;
    public byte Lang0, Lang1;    // two lowercase language bytes
    public SampleRate Sample;
    public int Aid;              // substream low 3 bits + 1; 0 = unassigned
    public int Content;          // ACONTENT_* (0 = unspecified)
}

/// <summary>Info collected from one audio/subpicture channel of a VOB (da-internal.h:137-142).</summary>
internal sealed class AudChannel
{
    public readonly List<AudPts> AudPts = new();
    public readonly AudioDesc Ad = new();
    public readonly AudioDesc AdWarn = new();
}

/// <summary>Subpicture track description (da-internal.h:100-109).</summary>
internal sealed class SubpicDesc
{
    public LangPresent LangPresent;
    public byte Lang0, Lang1;
    public int Content;                       // SCONTENT_*
    public readonly byte[] IdMap = new byte[4]; // per display mode: (128|id) if defined, else 0
}

/// <summary>Colour table for subpictures (da-internal.h:79-82).</summary>
internal sealed class ColorInfo
{
    public const int Unused = 0x1000000;      // COLOR_UNUSED, dvdauthor.h:42
    public readonly long[] Color = new long[16];

    public ColorInfo()
    {
        for (int i = 0; i < 16; i++) Color[i] = Unused; // default_colors, dvdauthor.c:104-124
    }
}

/// <summary>A cell within a source file (da-internal.h:111-123).</summary>
internal sealed class CellInfo
{
    public long StartPts, EndPts;   // EndPts &lt; 0 => to end of VOB
    public CellType IsChapter;
    public int PauseLen;            // seconds; 255 = infinite
    public int SCellId, ECellId;    // 1-based; ECellId = id of next cell
}

/// <summary>An input video file within a PGC (da-internal.h:125-130).</summary>
internal sealed class SourceFile
{
    public readonly List<CellInfo> Cells = new();
    public Vob Vob = null!;
}

/// <summary>One VOB, created for each source in each pgc (da-internal.h:144-157).</summary>
internal sealed class Vob
{
    public int NumVobus => Vobus.Count;
    public int VobId;
    public int NumCells;
    public PgcInfo ProgChain = null!;
    public readonly List<VobuInfo> Vobus = new();
    public readonly AudChannel[] AudCh; // 0-31 audio (format*8+id), 32-63 subpicture (32|substream low 5)

    public Vob()
    {
        AudCh = new AudChannel[64];
        for (int i = 0; i < 64; i++) AudCh[i] = new AudChannel();
    }
}

/// <summary>A program chain (da-internal.h:175-188), title subset only.</summary>
internal sealed class PgcInfo
{
    public readonly List<SourceFile> Sources = new();
    public int NumChapters, NumPrograms, NumCells, PauseLen;
    public ColorInfo Colors = new();
    public readonly byte[,] SubpMap = new byte[32, 4]; // (128|id) present, 127 absent, 0 unset
}

/// <summary>A titleset/menuset attribute container (da-internal.h:212-225).</summary>
internal sealed class VobGroup
{
    public int NumAudioTracks;
    public int NumSubpictureTracks;
    public readonly List<PgcInfo> AllPgcs = new();
    public readonly List<Vob> Vobs = new();
    public readonly VideoDesc Vd = new();
    public readonly VideoDesc VdWarn = new();
    public readonly AudioDesc[] Ad = new AudioDesc[8];
    public readonly AudioDesc[] AdWarn = new AudioDesc[8];
    public readonly SubpicDesc[] Sp = new SubpicDesc[32];
    public readonly SubpicDesc[] SpWarn = new SubpicDesc[32];

    /// <summary>default_video_format equivalent (dvdcli.c:37); VF used when no video scanned.</summary>
    public VideoFormat DefaultVideoFormat;

    public VobGroup()
    {
        for (int i = 0; i < 8; i++) { Ad[i] = new AudioDesc(); AdWarn[i] = new AudioDesc(); }
        for (int i = 0; i < 32; i++) { Sp[i] = new SubpicDesc(); SpWarn[i] = new SubpicDesc(); }
    }

    private static readonly int[] RateDenomTable = { 0, 90090, 90000, 90000, 90090, 90000, 90000, 90090, 90000 };
    private static readonly int[] EvenRateTable = { 0, 24, 24, 25, 30, 30, 50, 60, 60 };

    /// <summary>getratecode (dvdauthor.c:134-159).</summary>
    public int GetRateCode()
    {
        if (Vd.Rate != FrameRateCode.None)
            return (int)Vd.Rate;
        if (Vd.Format != VideoFormat.None || DefaultVideoFormat != VideoFormat.None)
            return (Vd.Format != VideoFormat.None ? Vd.Format : DefaultVideoFormat) == VideoFormat.Pal
                ? (int)FrameRateCode.Pal : (int)FrameRateCode.Ntsc;
        throw new InvalidOperationException("cannot determine default frame rate--no video format specified");
    }

    /// <summary>getratedenom (dvdauthor.c:161-165).</summary>
    public int GetRateDenom() => RateDenomTable[GetRateCode()];

    /// <summary>getframepts (dvdauthor.c:167-172): exact clock units per frame.</summary>
    public long GetFramePts()
    {
        int rc = GetRateCode();
        return RateDenomTable[rc] / EvenRateTable[rc];
    }

    private static int ToBcd(int v) => (v / 10) * 16 + v % 10; // tobcd, dvdauthor.c:174-179

    /// <summary>buildtimehelper (dvdauthor.c:181-216): BCD hhmmssff incl. frame-rate bits.</summary>
    private static uint BuildTimeHelper(long num, long denom)
    {
        long frate;
        int rc;
        if (denom == 90090) { frate = 30; rc = 3; }
        else { frate = 25; rc = 1; }
        num += denom / (frate * 2) + 1; // round duration to nearest whole frame time
        long sec = num / denom;
        long min = sec / 60;
        int hr = ToBcd((int)(min / 60));
        int mn = ToBcd((int)(min % 60));
        int sc = ToBcd((int)(sec % 60));
        num %= denom;
        int fr = ToBcd((int)(num * frate / denom));
        return (uint)((hr << 24) | (mn << 16) | (sc << 8) | fr | (rc << 6));
    }

    /// <summary>buildtimeeven (dvdauthor.c:218-229).</summary>
    public uint BuildTimeEven(long num) => BuildTimeHelper(num, RateDenomTable[GetRateCode()]);

    /// <summary>getaudch (dvdauthor.c:231-240): index into vob.AudCh for configured audio track a.</summary>
    public int GetAudCh(int a)
    {
        if (Ad[a].Aid == 0)
            return -1;
        return Ad[a].Aid - 1 + ((int)Ad[a].Format - 1) * 8;
    }
}

/// <summary>Describes one written VTS for the VMG (da-internal.h:227-234).</summary>
internal sealed class VtsDef
{
    public bool HasMenu;
    public int NumTitles;
    public int[] NumChapters = Array.Empty<int>();
    public int NumSectors;
    public readonly byte[] VtsSummary = new byte[0x300]; // bytes 0x100.. of VTS IFO
    public readonly byte[] VtsCat = new byte[4];         // bytes 0x22..0x25 of VTS IFO
}
