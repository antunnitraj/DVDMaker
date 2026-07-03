// SPDX-License-Identifier: GPL-2.0-or-later
/*
 * Byte-order primitives shared by the ISO9660/UDF image writer and the
 * DVD-Video IFO readers: ECMA-119 both-byte ("723"/"733") fields, UDF
 * little-endian fields, and the big-endian pointer fields of IFO files.
 *
 * Part of DVDMaker's from-scratch clone of the output of
 * `mkisofs -dvd-video -udf` (reference binary: mkisofs 2.01,
 * Copyright (C) 1993 Eric Youngdale, (C) 1997-2004 James Pearson /
 * Joerg Schilling, GPL-2+). No mkisofs source code was consulted or copied;
 * the byte layout is specified empirically in tests/specs/iso-udf-spec.md.
 *
 * This file is part of DVDMaker, free software distributed under the
 * GNU General Public License version 2 or later; see the LICENSE file
 * in the repository root for details.
 */

namespace DVDMaker.Core.Iso;

internal static class Bin
{
    public static void U16LE(byte[] b, int off, ushort v)
    {
        b[off + 0] = (byte)v;
        b[off + 1] = (byte)(v >> 8);
    }

    public static void U32LE(byte[] b, int off, uint v)
    {
        b[off + 0] = (byte)v;
        b[off + 1] = (byte)(v >> 8);
        b[off + 2] = (byte)(v >> 16);
        b[off + 3] = (byte)(v >> 24);
    }

    public static void U64LE(byte[] b, int off, ulong v)
    {
        U32LE(b, off, (uint)v);
        U32LE(b, off + 4, (uint)(v >> 32));
    }

    public static void U16BE(byte[] b, int off, ushort v)
    {
        b[off + 0] = (byte)(v >> 8);
        b[off + 1] = (byte)v;
    }

    public static void U32BE(byte[] b, int off, uint v)
    {
        b[off + 0] = (byte)(v >> 24);
        b[off + 1] = (byte)(v >> 16);
        b[off + 2] = (byte)(v >> 8);
        b[off + 3] = (byte)v;
    }

    /// <summary>ECMA-119 7.2.3 both-byte 16-bit field (little-endian then big-endian).</summary>
    public static void Both16(byte[] b, int off, ushort v)
    {
        U16LE(b, off, v);
        U16BE(b, off + 2, v);
    }

    /// <summary>ECMA-119 7.3.3 both-byte 32-bit field (little-endian then big-endian).</summary>
    public static void Both32(byte[] b, int off, uint v)
    {
        U32LE(b, off, v);
        U32BE(b, off + 4, v);
    }

    public static ushort ReadU16BE(byte[] b, int off) => (ushort)((b[off] << 8) | b[off + 1]);

    public static uint ReadU32BE(byte[] b, int off) =>
        ((uint)b[off] << 24) | ((uint)b[off + 1] << 16) | ((uint)b[off + 2] << 8) | b[off + 3];

    /// <summary>Writes the ASCII bytes of <paramref name="s"/> (no padding, no terminator).</summary>
    public static void Ascii(byte[] b, int off, string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c > 0x7F) throw new ArgumentException($"non-ASCII character in '{s}'");
            b[off + i] = (byte)c;
        }
    }

    /// <summary>ASCII text padded with <paramref name="pad"/> to exactly <paramref name="len"/> bytes.</summary>
    public static void AsciiPadded(byte[] b, int off, string s, int len, byte pad = 0x20)
    {
        if (s.Length > len) throw new ArgumentException($"'{s}' is longer than {len} bytes");
        Ascii(b, off, s);
        for (int i = s.Length; i < len; i++) b[off + i] = pad;
    }

    public static void Fill(byte[] b, int off, int len, byte v)
    {
        for (int i = 0; i < len; i++) b[off + i] = v;
    }

    /// <summary>ASCII decimal digits, zero-padded on the left to <paramref name="count"/> digits.</summary>
    public static void Digits(byte[] b, int off, int value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            b[off + i] = (byte)('0' + value % 10);
            value /= 10;
        }
    }
}
