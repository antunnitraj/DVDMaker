// SPDX-License-Identifier: GPL-2.0-or-later
/*
 * IsoWriter — writes a DVD-Video ISO9660 + UDF 1.02 bridge image from a
 * VIDEO_TS/AUDIO_TS tree, cloning the output of `mkisofs -dvd-video -udf`
 * byte for byte (the only sanctioned deviations: mkisofs' unreferenced
 * signature sector 21 and the uninitialized-buffer garbage it leaves in
 * DVD gap sectors are both written as zeros here).
 *
 * Reference binary: mkisofs 2.01 ("mkisofs 2.01-bootcd.ru"),
 * Copyright (C) 1993 Eric Youngdale, (C) 1997-2004 James Pearson /
 * Joerg Schilling, GPL-2+. No mkisofs source code was consulted or copied;
 * every structure, constant and ordering rule is specified empirically in
 * tests/specs/iso-udf-spec.md and was measured from reference images.
 *
 * This file is part of DVDMaker, free software distributed under the
 * GNU General Public License version 2 or later; see the LICENSE file
 * in the repository root for details.
 */

using System.Text.RegularExpressions;

namespace DVDMaker.Core.Iso;

public static class IsoWriter
{
    private const int SectorSize = 2048;

    /// <summary>Maximum bytes a single file may occupy (must fit one UDF short_ad; DVDMaker splits VOBs well below this).</summary>
    private const long MaxFileBytes = 0x3FFF_F800;

    /// <summary>Number of subdirectories of the root (AUDIO_TS, VIDEO_TS) — fixed for DVD-Video.</summary>
    private const int SubdirCount = 2;

    private static readonly Regex Name83Re =
        new(@"^[A-Z0-9_]{1,8}\.[A-Z0-9_]{3}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Writes <paramref name="dvdRoot"/> (which must contain a VIDEO_TS directory with the
    /// DVD-Video files and an empty AUDIO_TS directory) to <paramref name="outIso"/> as an
    /// ISO9660+UDF image identical to what `mkisofs -dvd-video -udf -V volumeId` produces.
    /// </summary>
    /// <param name="masteringTime">Mastering wall-clock time, local; null = now. Pinnable for tests.</param>
    /// <param name="volumeSetId">UDF volume set identifier; null = derived from the mastering time
    /// like mkisofs derives its (time + serial) hex string. Pinnable for tests.</param>
    /// <param name="progress">Fraction of image bytes written, 0..1.</param>
    public static void Write(string dvdRoot, string outIso, string volumeId,
        DateTime? masteringTime = null, string? volumeSetId = null,
        Action<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(dvdRoot);
        ArgumentNullException.ThrowIfNull(outIso);
        ArgumentNullException.ThrowIfNull(volumeId);

        // ------------------------------------------------------------ scan the tree
        var rootInfo = new DirectoryInfo(dvdRoot);
        Check(rootInfo.Exists, $"DVD root '{dvdRoot}' does not exist");

        DirectoryInfo? audioInfo = null, videoInfo = null;
        foreach (FileSystemInfo e in rootInfo.EnumerateFileSystemInfos())
        {
            if (e is DirectoryInfo d && d.Name == "AUDIO_TS") audioInfo = d;
            else if (e is DirectoryInfo d2 && d2.Name == "VIDEO_TS") videoInfo = d2;
            else throw new InvalidDataException(
                $"unexpected entry '{e.Name}' in the DVD root — only AUDIO_TS and VIDEO_TS directories are supported");
        }
        Check(audioInfo is not null, "AUDIO_TS directory is missing from the DVD root");
        Check(videoInfo is not null, "VIDEO_TS directory is missing from the DVD root");
        Check(!audioInfo!.EnumerateFileSystemInfos().Any(), "AUDIO_TS must be empty");

        var files = new List<VideoTsFile>();
        foreach (FileSystemInfo e in videoInfo!.EnumerateFileSystemInfos())
        {
            if (e is not FileInfo fi)
                throw new InvalidDataException($"unexpected subdirectory '{e.Name}' in VIDEO_TS");
            Check(Name83Re.IsMatch(fi.Name), $"'{fi.Name}' is not an uppercase 8.3 DVD-Video file name");
            Check(fi.Length > 0 && fi.Length % SectorSize == 0,
                $"VIDEO_TS/{fi.Name}: size {fi.Length} is not a positive multiple of 2048 — not a valid DVD-Video file");
            Check(fi.Length < MaxFileBytes,
                $"VIDEO_TS/{fi.Name} is {fi.Length} bytes; files must be smaller than 0x3FFFF800 bytes (split the VOB)");
            files.Add(new VideoTsFile
            {
                Name = fi.Name,
                FullPath = fi.FullName,
                SizeBytes = fi.Length,
                MtimeLocal = FloorToSecond(fi.LastWriteTime),
            });
        }
        Check(files.Count > 0, "VIDEO_TS is empty");

        DateTime rootMtime = FloorToSecond(rootInfo.LastWriteTime);
        DateTime audioMtime = FloorToSecond(audioInfo.LastWriteTime);
        DateTime videoMtime = FloorToSecond(videoInfo.LastWriteTime);

        // ------------------------------------------------------------ orders and geometry
        // UDF directory order: VIDEO_TS.IFO always first, the rest in strict ASCII order (§6.4).
        var udfOrder = files
            .OrderBy(f => f.Name == "VIDEO_TS.IFO" ? 0 : 1)
            .ThenBy(f => f.Name, StringComparer.Ordinal)
            .ToList();
        // ISO directory order: strict ASCII order of the identifier NAME.EXT;1 (§4.3).
        var isoOrder = files.OrderBy(f => f.Name, StringComparer.Ordinal).ToList();

        int fileCount = files.Count;
        long ptL = 265 + fileCount;                       // first ISO path table sector (§2)
        long dataStart = ptL + 7;                         // D, first file-data sector
        long lastData = DvdVideoLayout.Plan(files, dataStart);   // L
        long totalSectors = lastData + 152;               // N = L + 1 tail AVDP in-partition + 150 pad AVDPs
        Check(totalSectors <= 4_600_000,
            $"computed image size ({totalSectors} sectors) exceeds any DVD capacity — the IFO pointer fields are corrupt");
        uint volumeSpaceSize = (uint)totalSectors;
        uint partitionLength = (uint)(lastData - 255);    // partition covers LBA 257 .. L+1

        // one sector per directory's FID area / per ISO directory — assert we fit (§2 note)
        int videoFidBytes = Udf.FidLength(0) + udfOrder.Sum(f => Udf.FidLength(f.Name.Length));
        Check(videoFidBytes <= SectorSize,
            $"too many files in VIDEO_TS ({fileCount}): UDF directory needs {videoFidBytes} bytes > 2048");
        int videoDirBytes = 34 + 34 + isoOrder.Sum(f => Iso9660.DirRecordLength(f.Name.Length + 2));
        Check(videoDirBytes <= SectorSize,
            $"too many files in VIDEO_TS ({fileCount}): ISO directory needs {videoDirBytes} bytes > 2048");

        // ------------------------------------------------------------ mastering time / identifiers
        DateTime mastering = masteringTime ?? DateTime.Now;
        if (mastering.Kind == DateTimeKind.Utc) mastering = mastering.ToLocalTime();
        mastering = FloorToSecond(mastering);

        string volSet = volumeSetId ?? DefaultVolumeSetId(mastering);
        CheckPrintableAscii(volumeId, nameof(volumeId));
        Check(volumeId.Length is >= 1 and <= 30, "volumeId must be 1..30 characters");
        CheckPrintableAscii(volSet, nameof(volumeSetId));
        Check(volSet.Length is >= 1 and <= 126, "volumeSetId must be 1..126 characters");

        // ------------------------------------------------------------ UDF metadata (partition lbn 2..7+F)
        // lbn: 0 FSD, 1 TD, 2 root FE, 3 root FIDs, 4 AUDIO_TS FE, 5 AUDIO_TS FIDs,
        //      6 VIDEO_TS FE, 7 VIDEO_TS FIDs, 8.. one FE per file in UDF order.
        var rootFids = new byte[SectorSize];
        int rootFidBytes = Udf.AppendFid(rootFids, 0, 3, 0x0A, null, 2, null);
        rootFidBytes = Udf.AppendFid(rootFids, rootFidBytes, 3, 0x02, "AUDIO_TS", 4, Udf.PartitionStartLba + 4);
        rootFidBytes = Udf.AppendFid(rootFids, rootFidBytes, 3, 0x02, "VIDEO_TS", 6, Udf.PartitionStartLba + 6);

        var audioFids = new byte[SectorSize];
        int audioFidBytes = Udf.AppendFid(audioFids, 0, 5, 0x0A, null, 2, null);

        var videoFids = new byte[SectorSize];
        int vOff = Udf.AppendFid(videoFids, 0, 7, 0x0A, null, 2, null);
        for (int i = 0; i < udfOrder.Count; i++)
            vOff = Udf.AppendFid(videoFids, vOff, 7, 0x00, udfOrder[i].Name,
                (uint)(8 + i), (uint)(265 + i));
        Check(vOff == videoFidBytes, "internal error: VIDEO_TS FID size mismatch");

        // File Entries. UniqueID = absolute LBA of the FE sector (root: 0); link count of a
        // directory = 1 + its subdirectory count.
        byte[] rootFe = Udf.BuildFileEntry(2, isDirectory: true, (ushort)(1 + SubdirCount),
            (ulong)rootFidBytes, 1, rootMtime, 0, (uint)rootFidBytes, 3);
        byte[] audioFe = Udf.BuildFileEntry(4, isDirectory: true, 1,
            (ulong)audioFidBytes, 1, audioMtime, Udf.PartitionStartLba + 4, (uint)audioFidBytes, 5);
        byte[] videoFe = Udf.BuildFileEntry(6, isDirectory: true, 1,
            (ulong)videoFidBytes, 1, videoMtime, Udf.PartitionStartLba + 6, (uint)videoFidBytes, 7);
        var fileFes = new byte[udfOrder.Count][];
        for (int i = 0; i < udfOrder.Count; i++)
        {
            VideoTsFile f = udfOrder[i];
            fileFes[i] = Udf.BuildFileEntry((uint)(8 + i), isDirectory: false, 1,
                (ulong)f.SizeBytes, (ulong)f.Sectors, f.MtimeLocal, (ulong)(265 + i),
                (uint)f.SizeBytes, (uint)(f.StartLba - Udf.PartitionStartLba));
        }

        // ------------------------------------------------------------ ISO9660 metadata
        uint rootLba = (uint)(ptL + 4), audioLba = (uint)(ptL + 5), videoLba = (uint)(ptL + 6);
        byte[] dot = { 0x00 }, dotdot = { 0x01 };

        byte[] rootDot = Iso9660.DirRecord(rootLba, SectorSize, rootMtime, 0x02, dot);
        byte[] rootDirSector = BuildDirectorySector(
            rootDot,
            Iso9660.DirRecord(rootLba, SectorSize, rootMtime, 0x02, dotdot),      // root's parent = root
            Iso9660.DirRecord(audioLba, SectorSize, audioMtime, 0x02, AsciiBytes("AUDIO_TS")),
            Iso9660.DirRecord(videoLba, SectorSize, videoMtime, 0x02, AsciiBytes("VIDEO_TS")));

        byte[] audioDirSector = BuildDirectorySector(
            Iso9660.DirRecord(audioLba, SectorSize, audioMtime, 0x02, dot),
            Iso9660.DirRecord(rootLba, SectorSize, rootMtime, 0x02, dotdot));     // ".." describes the parent

        var videoRecords = new List<byte[]>
        {
            Iso9660.DirRecord(videoLba, SectorSize, videoMtime, 0x02, dot),
            Iso9660.DirRecord(rootLba, SectorSize, rootMtime, 0x02, dotdot),
        };
        foreach (VideoTsFile f in isoOrder)
            videoRecords.Add(Iso9660.DirRecord((uint)f.StartLba, (uint)f.SizeBytes, f.MtimeLocal,
                0x00, AsciiBytes(f.Name + ";1")));
        byte[] videoDirSector = BuildDirectorySector(videoRecords.ToArray());

        var subdirs = new (string, uint)[] { ("AUDIO_TS", audioLba), ("VIDEO_TS", videoLba) };
        byte[] pathTableL = Iso9660.BuildPathTable(false, rootLba, subdirs, out int pathTableBytes);
        byte[] pathTableM = Iso9660.BuildPathTable(true, rootLba, subdirs, out _);

        byte[] isoPvd = Iso9660.BuildPvd(volumeId, volumeSpaceSize, (uint)pathTableBytes,
            (uint)ptL, (uint)(ptL + 2), rootDot, mastering);

        // ------------------------------------------------------------ emit all N sectors in order (§2)
        FileStream fs = new(outIso, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        try
        {
            var w = new SequentialWriter(fs, totalSectors * SectorSize, progress, ct);

            w.ZeroSectors(16);                                            // 0..15  system area
            w.Sector(isoPvd);                                             // 16
            w.Sector(Iso9660.BuildSetTerminator());                       // 17
            w.Sector(Udf.BuildVolumeRecognitionSector("BEA01"));          // 18
            w.Sector(Udf.BuildVolumeRecognitionSector("NSR02"));          // 19
            w.Sector(Udf.BuildVolumeRecognitionSector("TEA01"));          // 20
            w.ZeroSectors(11);                                            // 21..31 (21 = mkisofs' unreferenced
                                                                          //         signature sector — zeros here)
            foreach (uint vdsBase in new uint[] { 32, 48 })               // main VDS / byte-identical reserve VDS
            {
                w.Sector(Udf.BuildPrimaryVolumeDescriptor(vdsBase, volumeId, volSet, mastering));
                w.Sector(Udf.BuildImplementationUseVolumeDescriptor(vdsBase + 1, volumeId));
                w.Sector(Udf.BuildPartitionDescriptor(vdsBase + 2, partitionLength));
                w.Sector(Udf.BuildLogicalVolumeDescriptor(vdsBase + 3, volumeId));
                w.Sector(Udf.BuildUnallocatedSpaceDescriptor(vdsBase + 4));
                w.Sector(Udf.BuildTerminatingDescriptor(vdsBase + 5));
                w.ZeroSectors(10);                                        // rest of the 16-sector extent
            }
            w.Sector(Udf.BuildLogicalVolumeIntegrityDescriptor(mastering,
                (ulong)(265 + fileCount), partitionLength, (uint)fileCount, 1 + SubdirCount));   // 64
            w.Sector(Udf.BuildTerminatingDescriptor(65));                 // 65
            w.ZeroSectors(190);                                           // 66..255
            w.Sector(Udf.BuildAnchorVolumeDescriptorPointer(256));        // 256

            w.Sector(Udf.BuildFileSetDescriptor(volumeId, mastering));    // 257  (lbn 0)
            w.Sector(Udf.BuildTerminatingDescriptor(1));                  // 258  (lbn 1)
            w.Sector(rootFe);                                             // 259  (lbn 2)
            w.Sector(rootFids);                                           // 260  (lbn 3)
            w.Sector(audioFe);                                            // 261  (lbn 4)
            w.Sector(audioFids);                                          // 262  (lbn 5)
            w.Sector(videoFe);                                            // 263  (lbn 6)
            w.Sector(videoFids);                                          // 264  (lbn 7)
            foreach (byte[] fe in fileFes) w.Sector(fe);                  // 265..265+F-1

            w.Sector(pathTableL);                                         // PT_L (2 sectors allocated)
            w.ZeroSectors(1);
            w.Sector(pathTableM);                                         // PT_L+2 (2 sectors allocated)
            w.ZeroSectors(1);
            w.Sector(rootDirSector);                                      // PT_L+4
            w.Sector(audioDirSector);                                     // PT_L+5
            w.Sector(videoDirSector);                                     // PT_L+6

            Check(w.CurrentLba == dataStart, "internal error: metadata area size mismatch");
            foreach (VideoTsFile f in files.OrderBy(x => x.StartLba))
            {
                w.ZeroSectors(f.StartLba - w.CurrentLba);                 // IFO-mandated gap: zero-filled
                w.FileData(f);
            }
            Check(w.CurrentLba == lastData + 1, "internal error: data area size mismatch");

            for (long lba = lastData + 1; lba < totalSectors; lba++)     // 151 tail AVDP copies
                w.Sector(Udf.BuildAnchorVolumeDescriptorPointer((uint)lba));

            w.Finish();
            fs.Dispose();
        }
        catch
        {
            // don't leave a half-written image behind
            fs.Dispose();
            try { File.Delete(outIso); } catch { /* best effort */ }
            throw;
        }
    }

    // ---------------------------------------------------------------- helpers

    private static DateTime FloorToSecond(DateTime t) =>
        t.AddTicks(-(t.Ticks % TimeSpan.TicksPerSecond));

    /// <summary>
    /// mkisofs derives the UDF VolumeSetIdentifier as 16 hex chars: %08X of the unix mastering
    /// time plus %08X of a per-run serial. The spec (§5.1) sanctions any hex string, so the
    /// derived default repeats the timestamp — deterministic for a pinned mastering time.
    /// </summary>
    private static string DefaultVolumeSetId(DateTime masteringLocal)
    {
        TimeSpan offset = TimeZoneInfo.Local.GetUtcOffset(masteringLocal);
        long unix = new DateTimeOffset(DateTime.SpecifyKind(masteringLocal, DateTimeKind.Unspecified), offset)
            .ToUnixTimeSeconds();
        uint t = unchecked((uint)unix);
        return t.ToString("X8") + t.ToString("X8");
    }

    private static byte[] AsciiBytes(string s)
    {
        var b = new byte[s.Length];
        Bin.Ascii(b, 0, s);
        return b;
    }

    private static byte[] BuildDirectorySector(params byte[][] records)
    {
        var s = new byte[SectorSize];
        int off = 0;
        foreach (byte[] r in records)
        {
            if (off + r.Length > SectorSize)
                throw new InvalidDataException("ISO directory exceeds its single allocated sector");
            Array.Copy(r, 0, s, off, r.Length);
            off += r.Length;
        }
        return s;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static void CheckPrintableAscii(string s, string what)
    {
        foreach (char c in s)
            Check(c is >= ' ' and <= '~', $"{what} contains a non-printable or non-ASCII character");
    }

    /// <summary>Strictly sequential image writer with byte-accurate progress.</summary>
    private sealed class SequentialWriter
    {
        private static readonly byte[] ZeroChunk = new byte[1 << 20];

        private readonly FileStream _fs;
        private readonly long _totalBytes;
        private readonly Action<double>? _progress;
        private readonly CancellationToken _ct;
        private readonly byte[] _copyBuf = new byte[1 << 20];
        private long _written;

        public SequentialWriter(FileStream fs, long totalBytes, Action<double>? progress, CancellationToken ct)
        {
            _fs = fs;
            _totalBytes = totalBytes;
            _progress = progress;
            _ct = ct;
        }

        public long CurrentLba => _written / SectorSize;

        public void Sector(byte[] sector)
        {
            if (sector.Length != SectorSize)
                throw new InvalidOperationException("sector buffer must be 2048 bytes");
            Raw(sector, 0, SectorSize);
        }

        public void ZeroSectors(long count)
        {
            if (count < 0)
                throw new InvalidDataException("layout error: would need to seek backwards while writing");
            long bytes = count * SectorSize;
            while (bytes > 0)
            {
                int n = (int)Math.Min(bytes, ZeroChunk.Length);
                Raw(ZeroChunk, 0, n);
                bytes -= n;
            }
        }

        public void FileData(VideoTsFile f)
        {
            using var src = new FileStream(f.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                1 << 16, FileOptions.SequentialScan);
            if (src.Length != f.SizeBytes)
                throw new InvalidDataException($"VIDEO_TS/{f.Name} changed size while the image was being written");
            long remaining = f.SizeBytes;
            while (remaining > 0)
            {
                int n = src.Read(_copyBuf, 0, (int)Math.Min(_copyBuf.Length, remaining));
                if (n <= 0)
                    throw new InvalidDataException($"VIDEO_TS/{f.Name}: unexpected end of file");
                Raw(_copyBuf, 0, n);
                remaining -= n;
            }
            int pad = (int)((SectorSize - f.SizeBytes % SectorSize) % SectorSize);
            if (pad > 0) Raw(ZeroChunk, 0, pad);   // unreachable for validated input (sizes are sector multiples)
        }

        private void Raw(byte[] b, int off, int len)
        {
            _ct.ThrowIfCancellationRequested();
            _fs.Write(b, off, len);
            _written += len;
            _progress?.Invoke(_totalBytes <= 0 ? 1.0 : (double)_written / _totalBytes);
        }

        public void Finish()
        {
            if (_written != _totalBytes)
                throw new InvalidOperationException($"internal error: wrote {_written} bytes, expected {_totalBytes}");
            _fs.Flush();
        }
    }
}
