// SPU (DVD subpicture unit) encoder: turns one positioned 4-class subtitle
// bitmap into a complete subpicture unit — RLE-compressed pixel data for the
// two interlace fields plus the SP_DCSQ display-control command blocks.
//
// Ported from dvdauthor 0.7.2 subgen-encode.c (GPL-2+),
// Copyright (C) 2002, 2003 Jan Panteltje, with many changes by Scott Smith,
// i.e. Copyright (C) 2002-2016 the dvdauthor authors.
// This file is part of DVDMaker and is licensed under the GNU General Public
// License version 2 or later; see the LICENSE file in the repository root.
//
// Port notes (see also the deviations list in the port report):
//  * Only the DVD-Video variant (dvd_encode) is ported; CVD/SVCD are out of scope.
//  * Pixel values in SubpictureImage.Classes are already the final 2-bit codes
//    (0 = transparent background, 1 = text, 2 = anti-alias, 3 = outline), so
//    SET_COLOR uses the identity mapping onto PGC palette indexes 0..3 instead
//    of the reference's findmasterpal() machinery (sanctioned by the port spec,
//    section F.3: the on-disc contract is only "SET_COLOR nibble n means PGC
//    palette entry n holds that colour").
//  * SET_CONTR keeps the reference's structure (store_nibble(pal[i].a >> 4) for
//    i = 3,2,1,0) with our fixed alphas: background 0, all other classes 255,
//    giving contrast nibbles 15,15,15,0.
//  * The force flag (SPU_FSTA_DSP) is never emitted — matches spumux "-m dvd"
//    with the default force="no".

using DVDMaker.Core.Text;

namespace DVDMaker.Core.Spu;

/// <summary>Encodes one <see cref="SubpictureImage"/> into a DVD subpicture unit.</summary>
public static class SpuEncoder
{
    /// <summary>SUB_BUFFER_MAX (subgen.h:63): an encoded SPU must be smaller than this.</summary>
    public const int SubBufferMax = 53220;

    // SPU display control commands (common.h:77-96).
    private const byte SpuFstaDsp = 0;    // forced start display (unused, see header)
    private const byte SpuStaDsp = 1;     // start display
    private const byte SpuStpDsp = 2;     // stop display
    private const byte SpuSetColor = 3;   // four nibble indexes into the PGC CLUT
    private const byte SpuSetContr = 4;   // four nibble contrast/alpha values
    private const byte SpuSetDArea = 5;   // display area
    private const byte SpuSetDspXa = 6;   // pixel data offsets
    private const byte SpuCmdEnd = 255;   // ends one SP_DCSQ

    /// <summary>
    /// Encode the image as a complete SPU. Duration is
    /// <c>EndPts90k - StartPts90k</c>; a negative <c>EndPts90k</c> means
    /// "no stop command" (display until the next subpicture unit), matching the
    /// reference's <c>sd = -1</c>. Throws <see cref="InvalidDataException"/> if
    /// the encoded unit reaches 53220 bytes (SUB_BUFFER_MAX) or a row exceeds
    /// 1440 bits, matching the reference's error paths.
    /// </summary>
    public static byte[] Encode(SubpictureImage img)
    {
        ArgumentNullException.ThrowIfNull(img);
        if (img.Width <= 0 || img.Height <= 0)
            throw new ArgumentException($"subpicture has empty size {img.Width}x{img.Height}", nameof(img));
        if (img.Classes is null || img.Classes.Length != img.Width * img.Height)
            throw new ArgumentException("Classes length does not match Width*Height", nameof(img));
        if (img.X < 0 || img.Y < 0)
            throw new ArgumentException($"subpicture position ({img.X},{img.Y}) is negative", nameof(img));

        long sd;                                    // duration in 90 kHz ticks, -1 = indefinite
        if (img.EndPts90k < 0)
            sd = -1;
        else if (img.EndPts90k < img.StartPts90k)
            throw new ArgumentException($"EndPts90k {img.EndPts90k} before StartPts90k {img.StartPts90k}", nameof(img));
        else
            sd = img.EndPts90k - img.StartPts90k;

        var w = new BitWriter();

        // dvd_encode (subgen-encode.c:480-660)
        int xstart = img.X, xsize = img.Width;
        int ystart = img.Y, ysize = img.Height;

        // 2 bytes packet size + 2 bytes pointer to control area, filled in later.
        w.Skip(4);

        // Image data, top field (even rows) then bottom field (odd rows).
        int offset0 = w.Position;
        for (int y = 0; y < ysize; y += 2)
            EncodeRow(w, y, xsize, img.Classes);
        int offset1 = w.Position;
        for (int y = 1; y < ysize; y += 2)
            EncodeRow(w, y, xsize, img.Classes);

        // First SP_DCSQ command block; SPU header points at it.
        int a = w.Position;
        w.Poke(2, (byte)(a >> 8));
        w.Poke(3, (byte)a);

        w.Store2(0);                                // SP_DCSQ_STM: execute immediately
        int nextCommandPtr = w.Position;            // SP_NXT_DCSQ_SA, patched below
        w.Skip(2);

        w.Store1(SpuStaDsp);                        // never SpuFstaDsp: force unsupported here

        w.Store1(SpuSetColor);                      // identity mapping (see header note)
        w.StoreNibble(3);
        w.StoreNibble(2);
        w.StoreNibble(1);
        w.StoreNibble(0);

        w.Store1(SpuSetContr);                      // alphas 255,255,255,0 >> 4
        w.StoreNibble(255 >> 4);
        w.StoreNibble(255 >> 4);
        w.StoreNibble(255 >> 4);
        w.StoreNibble(0 >> 4);

        w.Store1(SpuSetDArea);                      // inclusive end coordinates
        w.StoreTrinibble(xstart);
        w.StoreTrinibble(xstart + xsize - 1);
        w.StoreTrinibble(ystart);
        w.StoreTrinibble(ystart + ysize - 1);

        w.Store1(SpuSetDspXa);
        w.Store2(offset0);
        w.Store2(offset1);

        w.Store1(SpuCmdEnd);

        // Second command block: the delayed stop command (only when a duration is set).
        if (sd >= 0)
        {
            a = w.Position;
            w.Poke(nextCommandPtr + 0, (byte)(a >> 8));
            w.Poke(nextCommandPtr + 1, (byte)a);
            nextCommandPtr = w.Position;

            // Delay in 90kHz/1024 units, rounded to nearest (subgen-encode.c:615).
            long duration = (sd + 512) / 1024;
            while (duration >= 65536)
            {
                // Too long for one block: chain do-nothing blocks eating 65535 each.
                w.Store2(65535);
                duration -= 65535;
                w.Store2(nextCommandPtr + 5);
                w.Store1(SpuCmdEnd);
                nextCommandPtr = w.Position;
            }
            w.Store2((int)duration);
            w.Store2(nextCommandPtr);               // last block points to itself
            w.Store1(SpuStpDsp);
            w.Store1(SpuCmdEnd);
        }
        else
        {
            // No stop: first block is also the last, pointing at itself.
            a = nextCommandPtr - 2;
            w.Poke(nextCommandPtr + 0, (byte)(a >> 8));
            w.Poke(nextCommandPtr + 1, (byte)a);
        }

        if ((w.Position & 1) != 0)                  // make total size even
            w.Store1(SpuCmdEnd);

        a = w.Position;
        w.Poke(0, (byte)(a >> 8));
        w.Poke(1, (byte)a);

        if (a >= SubBufferMax)                      // reference: return -1 => skip subtitle
            throw new InvalidDataException(
                $"encoded subpicture is {a} bytes; the DVD limit is {SubBufferMax - 1} (SUB_BUFFER_MAX). Simplify the subtitle.");
        return w.ToArray();
    }

    /// <summary>dvd_encode_row (subgen-encode.c:423-478): RLE-encode one row, byte aligned.</summary>
    private static void EncodeRow(BitWriter w, int y, int xd, byte[] classes)
    {
        int osubo = w.Position;
        int rowBase = y * xd;
        int newPos = 0;
        for (int x = 0; x < xd - 1; x++)
        {
            if (classes[rowBase + x + 1] != classes[rowBase + x])
            {
                int count = x + 1 - newPos;
                while (count > 255)
                {
                    DoRle(w, 255, classes[rowBase + x]);
                    count -= 255;
                }
                if (count != 0)
                    DoRle(w, count, classes[rowBase + x]);
                newPos = x + 1;
            }
        }

        // Final run: a count of zero in the 16-bit form means "same colour until
        // the end of the line".
        if (xd != newPos)
        {
            int count = xd - newPos;
            if (count < 64)
            {
                DoRle(w, count, classes[rowBase + newPos]);
            }
            else
            {
                w.StoreNibble(0);
                w.StoreNibble(0);
                w.StoreNibble(0);
                w.StoreNibble(CheckClass(classes[rowBase + newPos]));
            }
        }

        // If the row bit count is not a multiple of 8, fill bits of 0 are added.
        w.Align();

        if (w.Position - osubo >= 1440 / 8)
            throw new InvalidDataException("encoded subpicture row takes more than 1440 bits; simplify the subtitle");
    }

    /// <summary>do_rle (subgen-encode.c:381-420): one nibble-aligned run code.</summary>
    private static void DoRle(BitWriter w, int count, byte color)
    {
        if (count < 1 || count > 255) throw new ArgumentOutOfRangeException(nameof(count));
        int a = (count << 2) | CheckClass(color);

        if (count >= 64)
        {
            // 64-255, 16 bits: 0 0 0 0  0 0 n n  n n n n  n n c c
            w.StoreNibble(0);
            w.StoreNibble((a & 0xf00) >> 8);
            w.StoreNibble((a & 0xf0) >> 4);
            w.StoreNibble(a & 0xf);
        }
        else if (count >= 16)
        {
            // 16-63, 12 bits: 0 0 0 0  n n n n  n n c c
            w.StoreNibble(0);
            w.StoreNibble((a & 0xf0) >> 4);
            w.StoreNibble(a & 0xf);
        }
        else if (count >= 4)
        {
            // 4-15, 8 bits: 0 0 n n  n n c c
            w.StoreNibble((a & 0xf0) >> 4);
            w.StoreNibble(a & 0xf);
        }
        else
        {
            // 1-3, 4 bits: n n c c
            w.StoreNibble(a & 0xf);
        }
    }

    private static byte CheckClass(byte c) =>
        c <= 3 ? c : throw new ArgumentException($"pixel class {c} out of range 0..3");

    /// <summary>
    /// MSB-first bit writer over a growable zero-filled buffer — port of
    /// store_init/store_bits/store_align (subgen-encode.c:32-102). Bits are OR-ed
    /// into the current byte exactly like the reference, and bytes can be poked
    /// directly for the back-patched size/pointer fields.
    /// </summary>
    private sealed class BitWriter
    {
        private byte[] _buf = new byte[8192];
        private int _subo;                          // next byte index
        private int _remainBit = 8;                 // free bits in current byte

        public int Position => _subo;

        public void StoreBits(uint val, int bits)
        {
            Ensure(_subo + (bits + 15) / 8);
            while (bits != 0)
            {
                if (bits > _remainBit)
                {
                    _buf[_subo++] |= (byte)((val >> (bits - _remainBit)) & BitMask[_remainBit]);
                    bits -= _remainBit;
                    _remainBit = 8;
                }
                else if (bits == _remainBit)
                {
                    _buf[_subo++] |= (byte)(val & BitMask[_remainBit]);
                    _remainBit = 8;
                    return;
                }
                else
                {
                    _buf[_subo] |= (byte)((val & BitMask[bits]) << (_remainBit - bits));
                    _remainBit -= bits;
                    return;
                }
            }
        }

        private static readonly uint[] BitMask = { 0, 1, 3, 7, 15, 31, 63, 127, 255 };

        public void StoreNibble(int val) => StoreBits((uint)val, 4);
        public void Store1(int val) => StoreBits((uint)val, 8);
        public void Store2(int val) => StoreBits((uint)val, 16);

        public void StoreTrinibble(int val)
        {
            StoreNibble((val >> 8) & 15);
            StoreNibble((val >> 4) & 15);
            StoreNibble(val & 15);
        }

        /// <summary>store_align: pad the current byte with zero bits.</summary>
        public void Align()
        {
            if (_remainBit != 8)
                StoreBits(0, _remainBit);
        }

        /// <summary>Reserve <paramref name="n"/> zero bytes (fields patched later).</summary>
        public void Skip(int n)
        {
            Ensure(_subo + n);
            _subo += n;
        }

        public void Poke(int index, byte value) => _buf[index] = value;

        public byte[] ToArray() => _buf[.._subo];

        private void Ensure(int size)
        {
            if (size <= _buf.Length) return;
            int cap = _buf.Length;
            while (cap < size) cap *= 2;
            Array.Resize(ref _buf, cap);
        }
    }
}
