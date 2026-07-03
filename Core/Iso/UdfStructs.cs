// SPDX-License-Identifier: GPL-2.0-or-later
/*
 * UDF 1.02 / ECMA-167 2nd edition (NSR02) on-disk structure builders:
 * descriptor tags with CRC-ITU-T, the volume descriptor sequence (PVD, IUVD,
 * PD, LVD, USD, TD), AVDP, LVID, File Set Descriptor, File Entries and File
 * Identifier Descriptors — all matching byte-for-byte what mkisofs 2.01
 * emits for a `-dvd-video -udf` image (tag serial 0, "*mkisofs" regids,
 * UDF revision 0x0102 suffixes, ICB flags 0x0230, etc.).
 *
 * Part of DVDMaker's from-scratch clone of the output of
 * `mkisofs -dvd-video -udf` (reference binary: mkisofs 2.01,
 * Copyright (C) 1993 Eric Youngdale, (C) 1997-2004 James Pearson /
 * Joerg Schilling, GPL-2+). No mkisofs source code was consulted or copied;
 * the byte layout is specified empirically in tests/specs/iso-udf-spec.md
 * (§1, §5, §6) and was measured from reference images.
 *
 * This file is part of DVDMaker, free software distributed under the
 * GNU General Public License version 2 or later; see the LICENSE file
 * in the repository root for details.
 */

namespace DVDMaker.Core.Iso;

internal static class Udf
{
    public const int SectorSize = 2048;

    /// <summary>Absolute LBA of partition-relative logical block 0 (constant in mkisofs' layout).</summary>
    public const uint PartitionStartLba = 257;

    // regid suffixes (8 bytes each)
    private static readonly byte[] NoSuffix = new byte[8];
    /// <summary>UDF 1.02 domain suffix: revision 0x0102, domain flags 0x03 (hard+soft write-protect).</summary>
    private static readonly byte[] DomainSuffix102 = { 0x02, 0x01, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00 };
    /// <summary>UDF 1.02 implementation suffix: revision 0x0102, OS class 0, OS id 0.</summary>
    private static readonly byte[] LvInfoSuffix102 = { 0x02, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };

    // ---------------------------------------------------------------- CRC

    /// <summary>CRC-ITU-T (CRC-16/CCITT): polynomial 0x1021, init 0x0000, no reflection, no final XOR.</summary>
    public static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (byte b in data)
        {
            crc ^= (ushort)(b << 8);
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }
        return crc;
    }

    /// <summary>
    /// Fills the 16-byte ECMA-167 descriptor tag at <paramref name="off"/>
    /// (DescriptorVersion 2, TagSerialNumber 0). The descriptor body
    /// [off+16, off+16+crcLength) must already be complete, including any
    /// zero padding the CRC is defined over.
    /// </summary>
    public static void FinishTag(byte[] b, int off, ushort tagId, uint tagLocation, int crcLength)
    {
        Bin.U16LE(b, off + 0, tagId);
        Bin.U16LE(b, off + 2, 2);                // DescriptorVersion: NSR02
        b[off + 5] = 0;                          // reserved
        Bin.U16LE(b, off + 6, 0);                // TagSerialNumber
        Bin.U16LE(b, off + 10, (ushort)crcLength);
        Bin.U32LE(b, off + 12, tagLocation);
        Bin.U16LE(b, off + 8, Crc16(new ReadOnlySpan<byte>(b, off + 16, crcLength)));
        int sum = 0;
        for (int i = 0; i < 16; i++)
            if (i != 4)
                sum += b[off + i];
        b[off + 4] = (byte)sum;                  // TagChecksum
    }

    // ------------------------------------------------ primitive fields

    /// <summary>64-byte charspec: CharacterSetType 0 + "OSTA Compressed Unicode", zero padded.</summary>
    public static void Charspec(byte[] b, int off)
    {
        b[off] = 0;
        Bin.Ascii(b, off + 1, "OSTA Compressed Unicode");
    }

    /// <summary>
    /// dstring in an n-byte field: compression id 8 + ASCII bytes, zeros between,
    /// last byte = stored length (1 + strlen). Empty string = all-zero field.
    /// </summary>
    public static void Dstring(byte[] b, int off, string s, int fieldLen)
    {
        if (s.Length == 0) return;
        if (s.Length > fieldLen - 2)
            throw new ArgumentException($"'{s}' does not fit a {fieldLen}-byte dstring");
        b[off] = 8;
        Bin.Ascii(b, off + 1, s);
        b[off + fieldLen - 1] = (byte)(1 + s.Length);
    }

    /// <summary>32-byte regid / EntityID: flags(1) + identifier(23, NUL padded) + suffix(8).</summary>
    public static void Regid(byte[] b, int off, byte flags, string id, ReadOnlySpan<byte> suffix)
    {
        if (id.Length > 23) throw new ArgumentException($"regid '{id}' longer than 23 bytes");
        b[off] = flags;
        Bin.Ascii(b, off + 1, id);
        for (int i = 0; i < suffix.Length; i++) b[off + 24 + i] = suffix[i];
    }

    /// <summary>12-byte ECMA-167 timestamp, type 1 (local time), sub-second fields 0.</summary>
    public static void Timestamp(byte[] b, int off, DateTime local)
    {
        int tzMin = (int)TimeZoneInfo.Local.GetUtcOffset(local).TotalMinutes;
        Bin.U16LE(b, off, (ushort)(0x1000 | (tzMin & 0x0FFF)));
        Bin.U16LE(b, off + 2, (ushort)local.Year);
        b[off + 4] = (byte)local.Month;
        b[off + 5] = (byte)local.Day;
        b[off + 6] = (byte)local.Hour;
        b[off + 7] = (byte)local.Minute;
        b[off + 8] = (byte)local.Second;
        // centiseconds / hundreds-of-microseconds / microseconds: always 0
    }

    /// <summary>8-byte extent_ad: length in bytes + absolute LBA.</summary>
    public static void ExtentAd(byte[] b, int off, uint lengthBytes, uint locationLba)
    {
        Bin.U32LE(b, off, lengthBytes);
        Bin.U32LE(b, off + 4, locationLba);
    }

    /// <summary>8-byte short_ad: length (extent type 0 in top bits) + partition-relative block.</summary>
    public static void ShortAd(byte[] b, int off, uint lengthBytes, uint positionLbn)
    {
        Bin.U32LE(b, off, lengthBytes);
        Bin.U32LE(b, off + 4, positionLbn);
    }

    /// <summary>16-byte long_ad: length + lb_addr{block, partition 0} + 6 implementation-use bytes (zero).</summary>
    public static void LongAd(byte[] b, int off, uint lengthBytes, uint lbn, ushort partition)
    {
        Bin.U32LE(b, off, lengthBytes);
        Bin.U32LE(b, off + 4, lbn);
        Bin.U16LE(b, off + 8, partition);
        // bytes off+10..off+15: implementation use, left zero
    }

    // ------------------------------------------------ whole descriptors

    /// <summary>Volume recognition sequence sector: "BEA01", "NSR02" or "TEA01" (type 0, version 1).</summary>
    public static byte[] BuildVolumeRecognitionSector(string id)
    {
        var s = new byte[SectorSize];
        s[0] = 0;
        Bin.Ascii(s, 1, id);
        s[6] = 1;
        return s;
    }

    /// <summary>UDF Primary Volume Descriptor (tag 1), spec §5.1.</summary>
    public static byte[] BuildPrimaryVolumeDescriptor(uint tagLocation, string volumeId,
        string volumeSetId, DateTime mastering)
    {
        var s = new byte[SectorSize];
        Bin.U32LE(s, 16, 0);                     // VolumeDescriptorSequenceNumber
        Bin.U32LE(s, 20, 0);                     // PrimaryVolumeDescriptorNumber
        Dstring(s, 24, volumeId, 32);
        Bin.U16LE(s, 56, 1);                     // VolumeSequenceNumber
        Bin.U16LE(s, 58, 1);                     // MaximumVolumeSequenceNumber
        Bin.U16LE(s, 60, 2);                     // InterchangeLevel
        Bin.U16LE(s, 62, 2);                     // MaximumInterchangeLevel
        Bin.U32LE(s, 64, 1);                     // CharacterSetList
        Bin.U32LE(s, 68, 1);                     // MaximumCharacterSetList
        Dstring(s, 72, volumeSetId, 128);
        Charspec(s, 200);                        // DescriptorCharacterSet
        Charspec(s, 264);                        // ExplanatoryCharacterSet
        // 328 VolumeAbstract / 336 VolumeCopyrightNotice: zero extent_ads
        // 344 ApplicationIdentifier: zero regid
        Timestamp(s, 376, mastering);            // RecordingDateTime
        Regid(s, 388, 0, "*mkisofs", NoSuffix);  // ImplementationIdentifier
        // 420 ImplementationUse(64), 484 PredecessorVDSLocation, 488 Flags: zero
        FinishTag(s, 0, 1, tagLocation, 496);
        return s;
    }

    /// <summary>Implementation Use Volume Descriptor (tag 4), spec §5.2.</summary>
    public static byte[] BuildImplementationUseVolumeDescriptor(uint tagLocation, string volumeId)
    {
        var s = new byte[SectorSize];
        Bin.U32LE(s, 16, 1);                     // VolumeDescriptorSequenceNumber
        Regid(s, 20, 0, "*UDF LV Info", LvInfoSuffix102);
        Charspec(s, 52);                         // LVICharset
        Dstring(s, 116, volumeId, 128);          // LogicalVolumeIdentifier
        // 244/280/316 LVInfo1..3 (dstring 36): empty
        Regid(s, 352, 0, "*mkisofs", NoSuffix);  // ImplementationID
        // 384 ImplementationUse(128): zero
        FinishTag(s, 0, 4, tagLocation, 496);
        return s;
    }

    /// <summary>Partition Descriptor (tag 5), spec §5.3.</summary>
    public static byte[] BuildPartitionDescriptor(uint tagLocation, uint partitionLength)
    {
        var s = new byte[SectorSize];
        Bin.U32LE(s, 16, 2);                     // VolumeDescriptorSequenceNumber
        Bin.U16LE(s, 20, 1);                     // PartitionFlags: space allocated
        Bin.U16LE(s, 22, 0);                     // PartitionNumber
        Regid(s, 24, 0x02, "+NSR02", NoSuffix);  // PartitionContents
        // 56 PartitionContentsUse(128): zero
        Bin.U32LE(s, 184, 1);                    // AccessType: read-only
        Bin.U32LE(s, 188, PartitionStartLba);
        Bin.U32LE(s, 192, partitionLength);
        Regid(s, 196, 0, "*mkisofs", NoSuffix);
        // 228 ImplementationUse(128): zero
        FinishTag(s, 0, 5, tagLocation, 496);
        return s;
    }

    /// <summary>Logical Volume Descriptor (tag 6), spec §5.4. CRC length 430 (= 440 + 6-byte map − 16).</summary>
    public static byte[] BuildLogicalVolumeDescriptor(uint tagLocation, string volumeId)
    {
        var s = new byte[SectorSize];
        Bin.U32LE(s, 16, 3);                     // VolumeDescriptorSequenceNumber
        Charspec(s, 20);                         // DescriptorCharacterSet
        Dstring(s, 84, volumeId, 128);           // LogicalVolumeIdentifier
        Bin.U32LE(s, 212, 2048);                 // LogicalBlockSize
        Regid(s, 216, 0, "*OSTA UDF Compliant", DomainSuffix102);
        LongAd(s, 248, 4096, 0, 0);              // LogicalVolumeContentsUse: FSD sequence, 2 sectors at lbn 0
        Bin.U32LE(s, 264, 6);                    // MapTableLength
        Bin.U32LE(s, 268, 1);                    // NumberOfPartitionMaps
        Regid(s, 272, 0, "*mkisofs", NoSuffix);
        // 304 ImplementationUse(128): zero
        ExtentAd(s, 432, 4096, 64);              // IntegritySequenceExtent
        s[440] = 1;                              // partition map: type 1
        s[441] = 6;                              // length
        Bin.U16LE(s, 442, 1);                    // VolumeSequenceNumber
        Bin.U16LE(s, 444, 0);                    // PartitionNumber
        FinishTag(s, 0, 6, tagLocation, 430);
        return s;
    }

    /// <summary>Unallocated Space Descriptor (tag 7), spec §5.5. CRC length 8, no allocation descriptors.</summary>
    public static byte[] BuildUnallocatedSpaceDescriptor(uint tagLocation)
    {
        var s = new byte[SectorSize];
        Bin.U32LE(s, 16, 4);                     // VolumeDescriptorSequenceNumber
        // 20 NumberOfAllocationDescriptors = 0
        FinishTag(s, 0, 7, tagLocation, 8);
        return s;
    }

    /// <summary>Terminating Descriptor (tag 8): all-zero body, CRC length 496 → CRC 0.</summary>
    public static byte[] BuildTerminatingDescriptor(uint tagLocation)
    {
        var s = new byte[SectorSize];
        FinishTag(s, 0, 8, tagLocation, 496);
        return s;
    }

    /// <summary>Anchor Volume Descriptor Pointer (tag 2): main VDS {32768 @ 32}, reserve {32768 @ 48}.</summary>
    public static byte[] BuildAnchorVolumeDescriptorPointer(uint tagLocation)
    {
        var s = new byte[SectorSize];
        ExtentAd(s, 16, 32768, 32);
        ExtentAd(s, 24, 32768, 48);
        FinishTag(s, 0, 2, tagLocation, 496);
        return s;
    }

    /// <summary>Logical Volume Integrity Descriptor (tag 9) at LBA 64, spec §5.8. CRC length 118.</summary>
    public static byte[] BuildLogicalVolumeIntegrityDescriptor(DateTime mastering, ulong nextUniqueId,
        uint partitionLength, uint fileCount, uint directoryCount)
    {
        var s = new byte[SectorSize];
        Timestamp(s, 16, mastering);             // RecordingDateTime
        Bin.U32LE(s, 28, 1);                     // IntegrityType: close
        // 32 NextIntegrityExtent: zero extent_ad
        Bin.U64LE(s, 40, nextUniqueId);          // LogicalVolumeContentsUse[0..7]; rest zero
        Bin.U32LE(s, 72, 1);                     // NumberOfPartitions
        Bin.U32LE(s, 76, 46);                    // LengthOfImplementationUse
        Bin.U32LE(s, 80, 0);                     // FreeSpaceTable[0]
        Bin.U32LE(s, 84, partitionLength);       // SizeTable[0]
        Regid(s, 88, 0, "*mkisofs", NoSuffix);   // ImplementationID
        Bin.U32LE(s, 120, fileCount);
        Bin.U32LE(s, 124, directoryCount);
        Bin.U16LE(s, 128, 0x0102);               // MinimumUDFReadRevision
        Bin.U16LE(s, 130, 0x0102);               // MinimumUDFWriteRevision
        Bin.U16LE(s, 132, 0x0102);               // MaximumUDFWriteRevision
        FinishTag(s, 0, 9, 64, 118);
        return s;
    }

    /// <summary>File Set Descriptor (tag 256) at partition block 0, spec §6.1.</summary>
    public static byte[] BuildFileSetDescriptor(string volumeId, DateTime mastering)
    {
        var s = new byte[SectorSize];
        Timestamp(s, 16, mastering);             // RecordingDateTime
        Bin.U16LE(s, 28, 3);                     // InterchangeLevel
        Bin.U16LE(s, 30, 3);                     // MaximumInterchangeLevel
        Bin.U32LE(s, 32, 1);                     // CharacterSetList
        Bin.U32LE(s, 36, 1);                     // MaximumCharacterSetList
        // 40 FileSetNumber / 44 FileSetDescriptorNumber: 0
        Charspec(s, 48);                         // LogicalVolumeIdentifierCharacterSet
        Dstring(s, 112, volumeId, 128);          // LogicalVolumeIdentifier
        Charspec(s, 240);                        // FileSetCharacterSet
        Dstring(s, 304, volumeId, 32);           // FileSetIdentifier
        // 336 CopyrightFileIdentifier / 368 AbstractFileIdentifier: empty dstrings
        LongAd(s, 400, 2048, 2, 0);              // RootDirectoryICB: root FE at lbn 2
        Regid(s, 416, 0, "*OSTA UDF Compliant", DomainSuffix102);
        // 448 NextExtent: zero long_ad
        FinishTag(s, 0, 256, 0, 496);
        return s;
    }

    /// <summary>
    /// File Entry (tag 261), one 2048-byte sector, spec §6.2. Body is 184 bytes
    /// (CRC length 168): ICB strategy 4, flags 0x0230 (short_ad, non-relocatable,
    /// archive, contiguous), uid/gid 0xFFFFFFFF, one short_ad.
    /// </summary>
    public static byte[] BuildFileEntry(uint lbn, bool isDirectory, ushort fileLinkCount,
        ulong informationLength, ulong logicalBlocksRecorded, DateTime mtime, ulong uniqueId,
        uint adLengthBytes, uint adPositionLbn)
    {
        var s = new byte[SectorSize];
        // ICB tag (offsets 16..35)
        // 16 PriorRecordedNumberOfDirectEntries = 0
        Bin.U16LE(s, 20, 4);                     // StrategyType
        // 22 StrategyParameter = 0
        Bin.U16LE(s, 24, 1);                     // MaximumNumberOfEntries
        // 26 reserved
        s[27] = (byte)(isDirectory ? 4 : 5);     // FileType
        // 28..33 ParentICBLocation = 0
        Bin.U16LE(s, 34, 0x0230);                // Flags
        Bin.U32LE(s, 36, 0xFFFFFFFF);            // Uid
        Bin.U32LE(s, 40, 0xFFFFFFFF);            // Gid
        Bin.U32LE(s, 44, isDirectory ? 0x14A5u : 0x1084u);   // Permissions
        Bin.U16LE(s, 48, fileLinkCount);
        // 50 RecordFormat, 51 RecordDisplayAttributes, 52 RecordLength: 0
        Bin.U64LE(s, 56, informationLength);
        Bin.U64LE(s, 64, logicalBlocksRecorded);
        Timestamp(s, 72, mtime);                 // AccessTime
        Timestamp(s, 84, mtime);                 // ModificationTime
        Timestamp(s, 96, mtime);                 // AttributeTime
        Bin.U32LE(s, 108, 1);                    // Checkpoint
        // 112 ExtendedAttributeICB: zero long_ad
        Regid(s, 128, 0, "*mkisofs", NoSuffix);  // ImplementationIdentifier
        Bin.U64LE(s, 160, uniqueId);
        // 168 L_EA = 0
        Bin.U32LE(s, 172, 8);                    // L_AD: one short_ad
        ShortAd(s, 176, adLengthBytes, adPositionLbn);
        FinishTag(s, 0, 261, lbn, 168);
        return s;
    }

    /// <summary>Total stored length of a FID with an n-character ASCII name (0 = parent FID): 38 + L_FI, padded to a multiple of 4.</summary>
    public static int FidLength(int nameChars)
    {
        int lfi = nameChars == 0 ? 0 : nameChars + 1;   // + compression-id byte
        return (38 + lfi + 3) & ~3;
    }

    /// <summary>
    /// Appends a File Identifier Descriptor (tag 257) to a directory-data sector;
    /// returns the offset just past it. Parent FIDs (name null): characteristics
    /// 0x0A, all-zero long_ad implementation use. Child FIDs carry the child FE's
    /// UniqueID in long_ad implementation-use bytes 2..5 (LE32).
    /// </summary>
    public static int AppendFid(byte[] sector, int off, uint tagLocation, byte fileCharacteristics,
        string? name, uint icbLbn, uint? childUniqueId)
    {
        int nameChars = name?.Length ?? 0;
        int len = FidLength(nameChars);
        if (off + len > sector.Length)
            throw new InvalidDataException("UDF directory FID area overflows its allocated sector");
        Bin.U16LE(sector, off + 16, 1);          // FileVersionNumber
        sector[off + 18] = fileCharacteristics;
        sector[off + 19] = (byte)(nameChars == 0 ? 0 : nameChars + 1);   // L_FI
        LongAd(sector, off + 20, 2048, icbLbn, 0);
        if (childUniqueId is uint uid)
            Bin.U32LE(sector, off + 32, uid);    // impl-use bytes 2..5 of the ICB long_ad
        // off+36 L_IU = 0
        if (name is not null)
        {
            sector[off + 38] = 8;                // compression id
            Bin.Ascii(sector, off + 39, name);
        }
        FinishTag(sector, off, 257, tagLocation, len - 16);
        return off + len;
    }
}
