// SPDX-License-Identifier: GPL-2.0-or-later
/*
 * DVD-Video data placement (`mkisofs -dvd-video` sort): parses the big-endian
 * pointer fields of VIDEO_TS.IFO / VTS_nn_0.IFO and places every VIDEO_TS file
 * exactly where the IFOs say, leaving zero-filled gaps, exactly like mkisofs
 * (which pads holes and derives the image size from the IFO pointers, not from
 * the actual VOB sizes). Fails loudly whenever the IFO-declared layout
 * conflicts with the actual file sizes.
 *
 * Part of DVDMaker's from-scratch clone of the output of
 * `mkisofs -dvd-video -udf` (reference binary: mkisofs 2.01,
 * Copyright (C) 1993 Eric Youngdale, (C) 1997-2004 James Pearson /
 * Joerg Schilling, GPL-2+). No mkisofs source code was consulted or copied;
 * the placement algorithm is specified empirically in
 * tests/specs/iso-udf-spec.md §3.
 *
 * This file is part of DVDMaker, free software distributed under the
 * GNU General Public License version 2 or later; see the LICENSE file
 * in the repository root for details.
 */

using System.Globalization;
using System.Text.RegularExpressions;

namespace DVDMaker.Core.Iso;

/// <summary>One source file inside VIDEO_TS.</summary>
internal sealed class VideoTsFile
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required long SizeBytes { get; init; }
    /// <summary>Source mtime, local time, floored to whole seconds.</summary>
    public required DateTime MtimeLocal { get; init; }

    /// <summary>ceil(size / 2048)</summary>
    public long Sectors => (SizeBytes + 2047) / 2048;

    /// <summary>Absolute LBA of the file's data, assigned by <see cref="DvdVideoLayout.Plan"/>.</summary>
    public long StartLba { get; set; } = -1;
}

internal static class DvdVideoLayout
{
    private static readonly Regex VtsNameRe =
        new(@"^VTS_([0-9]{2})_([0-9])\.(IFO|BUP|VOB)$", RegexOptions.CultureInvariant);

    // IFO pointer fields (all big-endian, in 2048-byte sectors):
    //   VMG IFO 0x0C  last sector of VMG (VMGI + VMGM_VOBS + VMGI_BUP), relative to VMG start
    //   VMG IFO 0xC0  start sector of VMGM_VOBS (VIDEO_TS.VOB); 0 = absent
    //   VMG IFO 0xC4  sector of TT_SRPT, relative to VMGI
    //   TT_SRPT entry byte 6 = VTS number, u32 at +8 = VTS start sector relative to data start
    //   VTS IFO 0x0C  last sector of the whole VTS, relative to VTS start
    //   VTS IFO 0xC0  start sector of VTSM_VOBS (VTS_nn_0.VOB); 0 = absent
    //   VTS IFO 0xC4  start sector of VTSTT_VOBS (VTS_nn_1..9.VOB)

    /// <summary>
    /// Assigns <see cref="VideoTsFile.StartLba"/> for every file per the IFO
    /// pointers and returns L, the last data sector of the image.
    /// </summary>
    public static long Plan(IReadOnlyList<VideoTsFile> files, long dataStart)
    {
        var byName = files.ToDictionary(f => f.Name, StringComparer.Ordinal);

        VideoTsFile Require(string name)
        {
            if (!byName.TryGetValue(name, out var f))
                throw new InvalidDataException($"required file VIDEO_TS/{name} is missing");
            return f;
        }

        void Place(VideoTsFile f, long lba)
        {
            if (f.StartLba >= 0)
                throw new InvalidDataException($"internal error: VIDEO_TS/{f.Name} placed twice");
            if (lba < dataStart)
                throw new InvalidDataException(
                    $"VIDEO_TS/{f.Name}: IFO pointers place it at sector {lba}, before the data area at {dataStart}");
            f.StartLba = lba;
        }

        // ---- classify names / find title sets
        var titleSets = new SortedSet<int>();
        foreach (var f in files)
        {
            if (f.Name is "VIDEO_TS.IFO" or "VIDEO_TS.BUP" or "VIDEO_TS.VOB") continue;
            Match m = VtsNameRe.Match(f.Name);
            if (!m.Success)
                throw new InvalidDataException($"unsupported file name in VIDEO_TS: '{f.Name}'");
            int nn = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int k = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (nn < 1)
                throw new InvalidDataException($"'{f.Name}': title set number must be 01..99");
            if (m.Groups[3].Value != "VOB" && k != 0)
                throw new InvalidDataException($"'{f.Name}': only part 0 may be an IFO/BUP");
            titleSets.Add(nn);
        }

        // ---- VMG
        var vmgIfo = Require("VIDEO_TS.IFO");
        byte[] vmg = File.ReadAllBytes(vmgIfo.FullPath);
        CheckMagic(vmg, "DVDVIDEO-VMG", vmgIfo.Name);
        uint vmgLast = Bin.ReadU32BE(vmg, 0x0C);
        uint vmgmVobs = Bin.ReadU32BE(vmg, 0xC0);
        uint ttSrptSector = Bin.ReadU32BE(vmg, 0xC4);

        Place(vmgIfo, dataStart);
        if (vmgmVobs != 0)
            Place(Require("VIDEO_TS.VOB"), dataStart + vmgmVobs);
        else if (byName.ContainsKey("VIDEO_TS.VOB"))
            throw new InvalidDataException(
                "VIDEO_TS.VOB is present but VIDEO_TS.IFO (field 0xC0) declares no menu VOB");
        var vmgBup = Require("VIDEO_TS.BUP");
        Place(vmgBup, dataStart + vmgLast + 1 - vmgBup.Sectors);

        // ---- TT_SRPT (title search pointer table)
        long tt = (long)ttSrptSector * 2048;
        if (tt <= 0 || tt + 8 > vmg.Length)
            throw new InvalidDataException("VIDEO_TS.IFO: TT_SRPT pointer (field 0xC4) is out of range");
        int numTitles = Bin.ReadU16BE(vmg, (int)tt);
        var titles = new List<(int Vtsn, uint StartSector)>(numTitles);
        for (int i = 0; i < numTitles; i++)
        {
            int e = (int)tt + 8 + 12 * i;
            if (e + 12 > vmg.Length)
                throw new InvalidDataException("VIDEO_TS.IFO: TT_SRPT is truncated");
            titles.Add((vmg[e + 6], Bin.ReadU32BE(vmg, e + 8)));
        }

        // ---- title sets, ascending
        foreach (int nn in titleSets)
        {
            long vtsStartRel = -1;
            foreach ((int vtsn, uint start) in titles)
            {
                if (vtsn == nn) { vtsStartRel = start; break; }   // first title of this VTS
            }
            if (vtsStartRel < 0)
                throw new InvalidDataException($"VIDEO_TS.IFO: TT_SRPT has no title for title set {nn:D2}");
            long s = dataStart + vtsStartRel;

            var ifo = Require($"VTS_{nn:D2}_0.IFO");
            byte[] vts = File.ReadAllBytes(ifo.FullPath);
            CheckMagic(vts, "DVDVIDEO-VTS", ifo.Name);
            uint vtsLast = Bin.ReadU32BE(vts, 0x0C);
            uint vtsmVobs = Bin.ReadU32BE(vts, 0xC0);
            uint vtsttVobs = Bin.ReadU32BE(vts, 0xC4);

            Place(ifo, s);
            string menuVob = $"VTS_{nn:D2}_0.VOB";
            if (vtsmVobs != 0)
                Place(Require(menuVob), s + vtsmVobs);
            else if (byName.ContainsKey(menuVob))
                throw new InvalidDataException(
                    $"{menuVob} is present but VTS_{nn:D2}_0.IFO (field 0xC0) declares no menu VOB");

            var titleVobs = new List<VideoTsFile>();
            for (int k = 1; k <= 9; k++)
            {
                if (!byName.TryGetValue($"VTS_{nn:D2}_{k}.VOB", out var v)) break;
                titleVobs.Add(v);
            }
            int presentVobs = files.Count(f => f.Name.StartsWith($"VTS_{nn:D2}_", StringComparison.Ordinal)
                                               && f.Name.EndsWith(".VOB", StringComparison.Ordinal)
                                               && f.Name != menuVob);
            if (presentVobs != titleVobs.Count)
                throw new InvalidDataException($"title set {nn:D2}: VTS_{nn:D2}_k.VOB parts are not consecutive from 1");
            if (titleVobs.Count == 0)
                throw new InvalidDataException($"title set {nn:D2} has no VTS_{nn:D2}_1.VOB");
            if (vtsttVobs == 0)
                throw new InvalidDataException(
                    $"VTS_{nn:D2}_0.IFO (field 0xC4) declares no title VOBs, but VTS_{nn:D2}_1.VOB exists");
            long cur = s + vtsttVobs;
            foreach (var v in titleVobs)
            {
                Place(v, cur);
                cur += v.Sectors;
            }

            var bup = Require($"VTS_{nn:D2}_0.BUP");
            Place(bup, s + vtsLast + 1 - bup.Sectors);
        }

        // ---- completeness: everything in VIDEO_TS must be referenced by the layout
        foreach (var f in files)
        {
            if (f.StartLba < 0)
                throw new InvalidDataException($"VIDEO_TS/{f.Name} is not referenced by the IFO layout");
        }

        // ---- overlap check + L
        long cursor = dataStart;
        VideoTsFile? prev = null;
        foreach (var f in files.OrderBy(x => x.StartLba))
        {
            if (f.StartLba < cursor)
                throw new InvalidDataException(
                    $"DVD layout conflict: VIDEO_TS/{f.Name} (sector {f.StartLba}, {f.Sectors} sectors) overlaps " +
                    $"{(prev is null ? "the data area start" : "VIDEO_TS/" + prev.Name)} ending at sector {cursor - 1}; " +
                    "the IFO pointer fields disagree with the actual file sizes");
            cursor = f.StartLba + f.Sectors;
            prev = f;
        }
        return cursor - 1;   // L, the last data sector
    }

    private static void CheckMagic(byte[] ifo, string magic, string name)
    {
        if (ifo.Length < 0xC8)
            throw new InvalidDataException($"VIDEO_TS/{name} is too short to be an IFO file");
        for (int i = 0; i < magic.Length; i++)
        {
            if (ifo[i] != (byte)magic[i])
                throw new InvalidDataException($"VIDEO_TS/{name} does not start with \"{magic}\"");
        }
    }
}
