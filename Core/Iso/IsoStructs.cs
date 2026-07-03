// SPDX-License-Identifier: GPL-2.0-or-later
/*
 * ISO9660 (ECMA-119) on-disk structure builders: Primary Volume Descriptor,
 * volume descriptor set terminator, directory records, L/M path tables and
 * the two ISO date formats, matching byte-for-byte what mkisofs 2.01 emits
 * for a `-dvd-video -udf` image.
 *
 * Part of DVDMaker's from-scratch clone of the output of
 * `mkisofs -dvd-video -udf` (reference binary: mkisofs 2.01,
 * Copyright (C) 1993 Eric Youngdale, (C) 1997-2004 James Pearson /
 * Joerg Schilling, GPL-2+). No mkisofs source code was consulted or copied;
 * the byte layout is specified empirically in tests/specs/iso-udf-spec.md
 * (§1.3, §4) and was measured from reference images.
 *
 * This file is part of DVDMaker, free software distributed under the
 * GNU General Public License version 2 or later; see the LICENSE file
 * in the repository root for details.
 */

namespace DVDMaker.Core.Iso;

internal static class Iso9660
{
    public const int SectorSize = 2048;

    /// <summary>Exact application-identifier string written by the cloned mkisofs build.</summary>
    public const string ApplicationId =
        "MKISOFS ISO 9660/HFS FILESYSTEM BUILDER & CDRECORD CD-R/DVD CREATOR " +
        "(C) 1993 E.YOUNGDALE (C) 1997 J.PEARSON/J.SCHILLING";

    /// <summary>System identifier of the Windows mkisofs build being cloned.</summary>
    public const string SystemId = "Win32";

    /// <summary>Timezone offset in 15-minute units in effect (per local DST rules) at the given local time.</summary>
    public static int TzQuarterHours(DateTime local) =>
        (int)(TimeZoneInfo.Local.GetUtcOffset(local).TotalMinutes / 15);

    /// <summary>ECMA-119 8.4.26.1 17-byte volume descriptor date; null = "unset" (sixteen '0' digits, tz 0).</summary>
    public static void LongDate(byte[] b, int off, DateTime? local)
    {
        if (local is null)
        {
            Bin.Fill(b, off, 16, (byte)'0');
            b[off + 16] = 0;
            return;
        }
        DateTime t = local.Value;
        Bin.Digits(b, off, t.Year, 4);
        Bin.Digits(b, off + 4, t.Month, 2);
        Bin.Digits(b, off + 6, t.Day, 2);
        Bin.Digits(b, off + 8, t.Hour, 2);
        Bin.Digits(b, off + 10, t.Minute, 2);
        Bin.Digits(b, off + 12, t.Second, 2);
        Bin.Digits(b, off + 14, 0, 2);          // hundredths of a second — mkisofs always writes 00
        b[off + 16] = (byte)(sbyte)TzQuarterHours(t);
    }

    /// <summary>ECMA-119 9.1.5 7-byte directory-record date.</summary>
    public static void ShortDate(byte[] b, int off, DateTime t)
    {
        int y = t.Year - 1900;
        if (y < 0 || y > 255)
            throw new InvalidDataException($"timestamp {t:yyyy-MM-dd} is outside the ISO9660 directory-record range");
        b[off + 0] = (byte)y;
        b[off + 1] = (byte)t.Month;
        b[off + 2] = (byte)t.Day;
        b[off + 3] = (byte)t.Hour;
        b[off + 4] = (byte)t.Minute;
        b[off + 5] = (byte)t.Second;
        b[off + 6] = (byte)(sbyte)TzQuarterHours(t);
    }

    /// <summary>Directory record length: 33 + len_fi + 1 pad byte when len_fi is even (records have even length).</summary>
    public static int DirRecordLength(int lenFi) => 33 + lenFi + ((lenFi & 1) == 0 ? 1 : 0);

    /// <summary>
    /// One ECMA-119 9.1 directory record (no system-use area, volume sequence number 1).
    /// Identifier bytes: {0x00} for ".", {0x01} for "..", otherwise the ASCII name
    /// (directories bare, files with ";1" version suffix).
    /// </summary>
    public static byte[] DirRecord(uint extentLba, uint sizeBytes, DateTime mtime, byte flags, byte[] identifier)
    {
        int len = DirRecordLength(identifier.Length);
        var r = new byte[len];
        r[0] = (byte)len;
        // r[1] = extended attribute record length = 0
        Bin.Both32(r, 2, extentLba);
        Bin.Both32(r, 10, sizeBytes);
        ShortDate(r, 18, mtime);
        r[25] = flags;                           // 0x02 directory, 0x00 file
        // r[26] file unit size = 0, r[27] interleave gap size = 0
        Bin.Both16(r, 28, 1);                    // volume sequence number
        r[32] = (byte)identifier.Length;
        Array.Copy(identifier, 0, r, 33, identifier.Length);
        return r;
    }

    /// <summary>ISO9660 Primary Volume Descriptor (sector 16) per iso-udf-spec.md §4.1.</summary>
    public static byte[] BuildPvd(string volumeId, uint volumeSpaceSize, uint pathTableSize,
        uint pathTableLLba, uint pathTableMLba, byte[] rootDirRecord, DateTime mastering)
    {
        if (rootDirRecord.Length != 34)
            throw new InvalidDataException("root directory record must be 34 bytes");
        var s = new byte[SectorSize];
        s[0] = 1;                                // type: primary
        Bin.Ascii(s, 1, "CD001");
        s[6] = 1;                                // version
        Bin.AsciiPadded(s, 8, SystemId, 32);
        Bin.AsciiPadded(s, 40, volumeId, 32);
        Bin.Both32(s, 80, volumeSpaceSize);
        Bin.Both16(s, 120, 1);                   // volume set size
        Bin.Both16(s, 124, 1);                   // volume sequence number
        Bin.Both16(s, 128, 2048);                // logical block size
        Bin.Both32(s, 132, pathTableSize);
        Bin.U32LE(s, 140, pathTableLLba);        // L path table
        // 144: optional L path table = 0
        Bin.U32BE(s, 148, pathTableMLba);        // M path table
        // 152: optional M path table = 0
        Array.Copy(rootDirRecord, 0, s, 156, 34);
        Bin.Fill(s, 190, 128, 0x20);             // volume set identifier: spaces
        Bin.Fill(s, 318, 128, 0x20);             // publisher identifier: spaces
        Bin.Fill(s, 446, 128, 0x20);             // data preparer identifier: spaces
        Bin.AsciiPadded(s, 574, ApplicationId, 128);
        Bin.Fill(s, 702, 37, 0x20);              // copyright file identifier: spaces
        Bin.Fill(s, 739, 37, 0x20);              // abstract file identifier: spaces
        Bin.Fill(s, 776, 37, 0x20);              // bibliographic file identifier: spaces
        LongDate(s, 813, mastering);             // creation
        LongDate(s, 830, mastering);             // modification
        LongDate(s, 847, null);                  // expiration: unset
        LongDate(s, 864, mastering);             // effective
        s[881] = 1;                              // file structure version
        // 882: reserved 0
        Bin.Fill(s, 883, 512, 0x20);             // application use: 512 spaces
        // 1395..2047: reserved 0
        return s;
    }

    /// <summary>Volume Descriptor Set Terminator (sector 17).</summary>
    public static byte[] BuildSetTerminator()
    {
        var s = new byte[SectorSize];
        s[0] = 255;
        Bin.Ascii(s, 1, "CD001");
        s[6] = 1;
        return s;
    }

    public static int PathTableEntryLength(int lenDi) => 8 + lenDi + (lenDi & 1);

    /// <summary>
    /// ECMA-119 path table sector: root record then the given subdirectories
    /// (all children of root, caller supplies ASCII order). L table when
    /// <paramref name="bigEndian"/> is false, M table when true.
    /// </summary>
    public static byte[] BuildPathTable(bool bigEndian, uint rootExtent,
        IReadOnlyList<(string Name, uint Extent)> subdirs, out int tableBytes)
    {
        var s = new byte[SectorSize];
        int off = 0;
        void Entry(byte[] nameBytes, uint extent, ushort parent)
        {
            s[off] = (byte)nameBytes.Length;     // len_di
            // s[off+1] = extended attribute record length = 0
            if (bigEndian)
            {
                Bin.U32BE(s, off + 2, extent);
                Bin.U16BE(s, off + 6, parent);
            }
            else
            {
                Bin.U32LE(s, off + 2, extent);
                Bin.U16LE(s, off + 6, parent);
            }
            Array.Copy(nameBytes, 0, s, off + 8, nameBytes.Length);
            off += PathTableEntryLength(nameBytes.Length);   // odd names get one 0 pad byte
        }

        Entry(new byte[] { 0 }, rootExtent, 1);
        foreach ((string name, uint extent) in subdirs)
        {
            var nb = new byte[name.Length];
            Bin.Ascii(nb, 0, name);
            Entry(nb, extent, 1);
        }
        tableBytes = off;
        return s;
    }
}
