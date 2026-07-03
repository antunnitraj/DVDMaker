// Subpicture multiplexer: copies a DVD-compliant MPEG-2 program stream
// (2048-byte packs, as produced by "ffmpeg -target pal-dvd|ntsc-dvd") to the
// output while inserting pre-encoded SPUs as private_stream_1 packs, exactly
// the way spumux "-m dvd" does: pack SCRs are restamped through the fixgts
// minimum-increment rule, each SPU is preceded by a "dvdauthor-data" padding
// pack carrying the colour map, SPU packs are inserted 0.15 s ahead of the
// display PTS, and SPUs larger than one pack are split across whole sectors
// with the PTS only on the first fragment.
//
// Ported from dvdauthor 0.7.2 subgen.c (GPL-2+),
// Copyright (C) 2002, 2003 Jan Panteltje, with many changes by Scott Smith,
// i.e. Copyright (C) 2002-2016 the dvdauthor authors.
// This file is part of DVDMaker and is licensed under the GNU General Public
// License version 2 or later; see the LICENSE file in the repository root.
//
// Port notes (see also the deviations list in the port report):
//  * DVD mode only (secsize 2048, muxrate 25200, substream 0x20+index); the
//    CVD/SVCD paths, --nomux and --nodvdauthor-data are not ported.
//  * SPUs arrive pre-encoded (SpuEncoder output), so the reference's mux-time
//    duration rewrite for overlapping subtitles (subgen.c:516-561) cannot
//    re-encode anything here; callers must supply non-overlapping SPUs
//    (DVDMaker's SubtitleParser already fixes overlaps upstream).
//  * The "dvdauthor-data" colour map describes the fixed DVDMaker class
//    palette in SET_COLOR identity order (entry n = colour of pixel class n)
//    instead of spumux's per-image master palette, and its end pts is
//    reconstructed from the SPU's own DCSQ delay, i.e. quantized to 1024-tick
//    units. dvdauthor 0.7.2 skips those 8 bytes (dvdvob.c:1226) and remaps
//    colours by value, so both remain fully compatible.
//  * Input packs must not use pack-header stuffing bytes (the ffmpeg muxer
//    never emits them); we throw instead of mis-copying like the reference.

namespace DVDMaker.Core.Spu;

/// <summary>One pre-encoded subpicture unit to insert into the program stream.</summary>
/// <param name="Pts90k">Display start time in 90 kHz ticks, relative to the video
/// (the first video PTS found in the stream is added, like spumux's <c>tofs</c>).</param>
/// <param name="Data">Complete SPU as produced by <see cref="SpuEncoder.Encode"/>.</param>
public sealed record SpuItem(long Pts90k, byte[] Data);

/// <summary>
/// Inserts SPU packs into a DVD program stream (port of the spumux mainline).
/// </summary>
public static class SpuMuxer
{
    /// <summary>
    /// Copy <paramref name="inputPs"/> to <paramref name="outputPs"/>, inserting
    /// the given SPUs (which must be in ascending display order, video-relative).
    /// <paramref name="substreamIndex"/> 0 maps to substream ID 0x20.
    /// <paramref name="progress"/> reports the fraction of input consumed (0..1).
    /// </summary>
    public static void Mux(Stream inputPs, Stream outputPs, IReadOnlyList<SpuItem> spus,
        int substreamIndex = 0, Action<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputPs);
        ArgumentNullException.ThrowIfNull(outputPs);
        ArgumentNullException.ThrowIfNull(spus);
        if (substreamIndex is < 0 or > 31)      // subgen.c:940-944
            throw new ArgumentOutOfRangeException(nameof(substreamIndex), "substream index must be in 0..31");
        for (int i = 0; i < spus.Count; i++)
        {
            var s = spus[i];
            if (s is null || s.Data is null)
                throw new ArgumentException($"spus[{i}] is null or has no data", nameof(spus));
            if (s.Data.Length < 7 || (s.Data[0] << 8 | s.Data[1]) != s.Data.Length)
                throw new ArgumentException($"spus[{i}].Data is not a well-formed SPU (size header mismatch)", nameof(spus));
            if (s.Pts90k < 0)
                throw new ArgumentException($"spus[{i}].Pts90k is negative", nameof(spus));
        }
        new Muxer(inputPs, outputPs, spus, substreamIndex, progress, ct).Run();
    }

    private sealed class Muxer
    {
        // (90000*300)/(1260000/2048): minimum SCR step per 2048-byte pack in
        // 27 MHz units at the DVD mux rate (subgen.c:48).
        private const long DvdRate = 43886;
        private const int SecSize = 2048;                   // DVD sector (subgen.c:980)
        private const long InvalidGts = -1;

        // DVDMaker pixel-class palette in SET_COLOR identity order; entry 0 is
        // the invisible background (kept black, like dvdauthor's unused palette
        // slots), then text white, anti-alias gray, outline black.
        private static readonly byte[] ClassPaletteRgb = { 0, 0, 0, 255, 255, 255, 128, 128, 128, 0, 0, 0 };

        private readonly BufferedStream _in;
        private readonly Stream _rawOut;
        private readonly BufferedStream _out;
        private readonly IReadOnlyList<SpuItem> _spus;
        private readonly Action<double>? _progress;
        private readonly CancellationToken _ct;

        private readonly byte[] _header = new byte[32];     // scratch like subgen.c "header"
        private readonly byte[] _cbuf = new byte[65536];    // PES packet contents
        private readonly byte[] _code = new byte[4];
        private readonly byte[] _psbuf = new byte[10];      // pack header after the start code
        private readonly byte[] _lenbuf = new byte[2];

        private readonly byte _substr;                      // 0x20 + substreamIndex
        private int _muxrate = 10080 * 10 / 4;              // units of 50 bytes/s (subgen.c:979)
        private long _lastgts;                              // 27 MHz
        private long _nextgts;                              // 27 MHz
        private long _tofs = -1;                            // first video PTS (90 kHz)
        private int _headerSize = 12;                       // first SPU PES header has PTS + PES extension
        private long _lps;                                  // output bytes written

        private int _spuIndex;
        private PendingSpu? _cur;                           // "newsti"

        private readonly long _inTotal;                     // input bytes for progress, -1 unknown
        private long _inRead;
        private double _lastReported = -1;

        private sealed class PendingSpu
        {
            public required SpuItem Item;
            public long Spts;                               // Pts90k, tofs-adjusted once known
        }

        public Muxer(Stream inputPs, Stream outputPs, IReadOnlyList<SpuItem> spus,
            int substreamIndex, Action<double>? progress, CancellationToken ct)
        {
            _inTotal = inputPs.CanSeek ? Math.Max(0, inputPs.Length - inputPs.Position) : -1;
            _in = new BufferedStream(inputPs, 1 << 16);
            _rawOut = outputPs;
            _out = new BufferedStream(outputPs, 1 << 16);
            _spus = spus;
            _progress = progress;
            _ct = ct;
            _substr = (byte)(0x20 + substreamIndex);        // DVD_SUB_CHANNEL (subgen.c:55,978)
            _cur = LoadNext();                              // like the getnextsub() before the loop
        }

        /// <summary>Main copy loop (subgen.c:1027-1171).</summary>
        public void Run()
        {
            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                MuxNext(false);
                if (ReadFully(_code, 0, 4) != 4)
                    break;                                  // end of input
                uint ch = (uint)(_code[0] << 24 | _code[1] << 16 | _code[2] << 8 | _code[3]);
                if (ch == 0x100 + 0xBA)                     // MPID_PACK
                {
                    if (!HandlePackTail(writeStartCode: true))
                        break;
                }
                else if (ch >= 0x100 + 0xBB && ch <= 0x100 + 0xEF)  // MPID_SYSTEM .. MPID_VIDEO_LAST
                {
                    WriteOut(_code, 0, 4);
                    if (ReadFully(_lenbuf, 0, 2) != 2)
                        break;
                    WriteOut(_lenbuf, 0, 2);
                    int blen = _lenbuf[0] << 8 | _lenbuf[1];
                    if (ReadFully(_cbuf, 0, blen) != blen)
                        break;
                    if (ch == 0x100 + 0xBD && blen >= 3)    // MPID_PRIVATE1: duplicate substream check
                    {
                        int dptr = _cbuf[2] + 3;            // PES header data length + offset to data
                        if (dptr < blen)
                        {
                            // Not DVD-Video-specific audio (0x80..0x9F) => substream ID byte.
                            int substreamid = (_cbuf[dptr] & 0xE0) != 0x80 ? _cbuf[dptr] : -1;
                            if (substreamid == _substr)
                                throw new InvalidDataException(
                                    $"input already contains substream ID 0x{_substr:x2}");
                        }
                    }
                    WriteOut(_cbuf, 0, blen);
                    if (ch == 0x100 + 0xE0 && _tofs == -1)  // first video packet fixes the time offset
                    {
                        long a = GetPts(_cbuf, blen);
                        if (a != -1)
                        {
                            if (_cur != null)
                                _cur.Spts += a;             // first sub was queued before tofs was known
                            _tofs = a;
                        }
                    }
                }
                else if (ch == 0x100 + 0xB9)                // MPID_PROGRAM_END
                {
                    WriteOut(_code, 0, 4);
                }
                else
                {
                    // Unrecognized: copy bytes until the next pack start code, then
                    // process that pack. (The reference then re-writes its stale 4-byte
                    // code buffer, corrupting the output — subgen.c:1167 — which we do
                    // not reproduce; the start code has already been copied here.)
                    WriteOut(_code, 0, 4);
                    uint a = 0;
                    var one = new byte[1];
                    bool eof = false;
                    while (a != 0x100 + 0xBA)
                    {
                        if (ReadFully(one, 0, 1) < 1) { eof = true; break; }
                        WriteOut(one, 0, 1);
                        a = (a << 8) | one[0];
                    }
                    if (eof)
                        break;
                    if (!HandlePackTail(writeStartCode: false))
                        break;
                }
            }
            MuxNext(true);                                  // end of input: flush pending SPUs
            _out.Flush();
            _rawOut.Flush();
            Report(1.0);
        }

        /// <summary>
        /// The pack-header path (label l_01ba, subgen.c:1035-1061): read the 10
        /// remaining header bytes, restamp the SCR, re-emit the header. Returns
        /// false on short read (treated as end of input, like the reference).
        /// </summary>
        private bool HandlePackTail(bool writeStartCode)
        {
            if (ReadFully(_psbuf, 0, 10) != 10)
                return false;
            long gts = GetGts(_psbuf);
            if (gts != InvalidGts)
            {
                // ffmpeg's dvd muxer never emits pack stuffing; the reference would
                // silently rewrite the count to 0 and mis-copy the stuffing bytes.
                if ((_psbuf[9] & 7) != 0)
                    throw new InvalidDataException("input pack header uses stuffing bytes; remultiplex the input");
                _lastgts = gts;
                MuxNext(false);                             // check for due SPUs *before* fixgts
                FixGts();
                _muxrate = GetMuxR(_psbuf);
            }
            else
            {
                _lastgts = _nextgts;                        // malformed header: keep going
            }
            MkPackH(_lastgts, _muxrate, 0);
            if (writeStartCode)
            {
                _code[0] = 0; _code[1] = 0; _code[2] = 1; _code[3] = 0xBA;
                WriteOut(_code, 0, 4);
            }
            WriteOut(_header, 0, 10);
            Report(_inTotal > 0 ? Math.Min(1.0, (double)_inRead / _inTotal) : -1);
            return true;
        }

        /// <summary>Advance to the next pending SPU (getnextsub, subgen.c:442-469).</summary>
        private PendingSpu? LoadNext()
        {
            if (_spuIndex >= _spus.Count)
                return null;
            var item = _spus[_spuIndex++];
            return new PendingSpu
            {
                Item = item,
                Spts = item.Pts90k + (_tofs > 0 ? _tofs : 0),
            };
        }

        /// <summary>
        /// Insert all SPUs that are due (muxnext, subgen.c:482-836). Called before
        /// every input pack and at end of input.
        /// </summary>
        private void MuxNext(bool eoinput)
        {
            if (_lastgts == 0 || _tofs == -1 || (_lps % SecSize != 0 && !eoinput))
                return;
            while (_cur != null)
            {
                // Wait for the right time: insert 0.15 s before the display PTS,
                // compared against the current pack SCR (both in 27 MHz units).
                long duegts = (_cur.Spts - (long)(.15 * 90000)) * 300;
                if (duegts < 0)
                    duegts = 0;
                if (duegts > _lastgts && !eoinput)
                    break;                                  // not yet time
                PendingSpu cursti = _cur;
                _cur = LoadNext();

                _lastgts = duegts;                          // inserted packs start at the due time
                WriteDvdauthorDataPack(cursti);
                WriteSpuPackets(cursti);
            }
        }

        /// <summary>
        /// The private "dvdauthor-data" padding pack preceding each SPU
        /// (subgen.c:598-720), carrying the subtitle timespan and colour map for
        /// dvdauthor. One full sector; dvdauthor removes it from the final VOB.
        /// </summary>
        private void WriteDvdauthorDataPack(PendingSpu cursti)
        {
            const int pdl = SecSize - 6 - 10 - 4;           // padding PES length: 2028
            _code[0] = 0; _code[1] = 0; _code[2] = 1; _code[3] = 0xBA;
            WriteOut(_code, 0, 4);
            MkPackH(_lastgts, _muxrate, 0);                 // reference order: build header,
            FixGts();                                       // then bump lastgts for the next pack
            WriteOut(_header, 0, 10);
            _header[0] = 0;
            _header[1] = 0;
            _header[2] = 1;
            _header[3] = 0xBE;                              // MPID_PAD, for the private data
            _header[4] = pdl >> 8;
            _header[5] = unchecked((byte)pdl);
            WriteOut(_header, 0, 6);

            var sector = new byte[pdl];
            Array.Fill(sector, (byte)0xFF);
            int w = 0;
            foreach (char c in "dvdauthor-data")
                sector[w++] = (byte)c;
            sector[w++] = 0;
            sector[w++] = 2;                                // version
            sector[w++] = 1;                                // subtitle info
            sector[w++] = _substr;                          // sub number
            WriteBe32(sector, ref w, (uint)cursti.Spts);    // start pts

            // End pts: reconstructed from the SPU's own stop-command delay (see
            // header note); 0xFFFFFFFF when the SPU has no stop command.
            long sd = DecodeDurationTicks(cursti.Item.Data);
            WriteBe32(sector, ref w, sd == -1 ? 0xFFFFFFFFu : (uint)(sd + cursti.Spts));

            sector[w++] = 1;                                // colormap block
            sector[w++] = 4;                                // number of colors
            for (int i = 0; i < 4; i++)
            {
                int r = ClassPaletteRgb[i * 3], g = ClassPaletteRgb[i * 3 + 1], b = ClassPaletteRgb[i * 3 + 2];
                sector[w++] = (byte)Rgb2Y(r, g, b);
                sector[w++] = (byte)Rgb2Cr(r, g, b);
                sector[w++] = (byte)Rgb2Cb(r, g, b);
            }
            // (No ST_COLI/BUTTONS blocks: menus are out of scope.)
            WriteOut(sector, 0, pdl);
        }

        /// <summary>
        /// Write the SPU itself as one or more full-sector private_stream_1 packs
        /// (subgen.c:732-822). Only the first fragment carries the PTS; the very
        /// first SPU pack of the file additionally carries the P-STD PES extension.
        /// </summary>
        private void WriteSpuPackets(PendingSpu cursti)
        {
            byte[] sub = cursti.Item.Data;
            int subSize = sub.Length;
            int bytesSent = 0;
            while (bytesSent != subSize)
            {
                if (bytesSent != 0)
                    _headerSize = 4;                        // continuation: empty PES header extension
                else if (_headerSize != 12)
                    _headerSize = 9;                        // later SPUs: PTS but no PES extension

                // header_size counts the PES extension bytes incl. the substream ID byte.
                int bytesThisPacket = SecSize - 20 - _headerSize;
                int stuffing = bytesThisPacket - (subSize - bytesSent);
                if (stuffing < 0)
                {
                    stuffing = 0;
                }
                else
                {
                    bytesThisPacket -= stuffing;
                    if (stuffing > 7)
                        stuffing = 0;                       // too much: use a padding packet instead
                }

                _code[0] = 0; _code[1] = 0; _code[2] = 1; _code[3] = 0xBA;
                WriteOut(_code, 0, 4);
                MkPackH(_lastgts, _muxrate, 0);
                FixGts();
                WriteOut(_header, 0, 10);

                _code[0] = 0; _code[1] = 0; _code[2] = 1; _code[3] = 0xBD;  // MPID_PRIVATE1
                WriteOut(_code, 0, 4);
                int pesLen = bytesThisPacket + _headerSize + stuffing;
                _lenbuf[0] = (byte)(pesLen >> 8);
                _lenbuf[1] = (byte)pesLen;
                WriteOut(_lenbuf, 0, 2);

                if (_headerSize == 9)
                    MkPesH0(cursti.Spts);
                else if (_headerSize == 12)
                    MkPesH1(cursti.Spts);
                else
                    MkPesH2();
                _header[2] += (byte)stuffing;               // stuffing counts as PES header data
                for (int i = 0; i < stuffing; i++)
                    _header[_headerSize - 1 + i] = 0xFF;
                _header[_headerSize + stuffing - 1] = _substr;  // substream ID = first payload byte
                WriteOut(_header, 0, _headerSize + stuffing);

                WriteOut(sub, bytesSent, bytesThisPacket);
                bytesSent += bytesThisPacket;

                int packTotal = bytesThisPacket + 20 + _headerSize + stuffing;
                if (packTotal != SecSize)
                {
                    // Fill the sector with a plain padding packet.
                    _code[0] = 0; _code[1] = 0; _code[2] = 1; _code[3] = 0xBE;
                    WriteOut(_code, 0, 4);
                    int b = SecSize - packTotal - 6;
                    _lenbuf[0] = (byte)(b >> 8);
                    _lenbuf[1] = (byte)b;
                    WriteOut(_lenbuf, 0, 2);
                    var pad = new byte[b];
                    Array.Fill(pad, (byte)0xFF);
                    WriteOut(pad, 0, b);
                }
            }
        }

        // ---------- pack/PES header construction (subgen.c:151-208) ----------

        /// <summary>mkpackh: MPEG-2 PACK header contents (10 bytes after the start code).</summary>
        private void MkPackH(long time, int muxrate, byte stuffing)
        {
            long th = time / 300, tl = time % 300;
            _header[0] = (byte)(0x44 | ((th >> 27) & 0x38) | ((th >> 28) & 3));
            _header[1] = (byte)(th >> 20);
            _header[2] = (byte)(4 | ((th >> 12) & 0xf8) | ((th >> 13) & 3));
            _header[3] = (byte)(th >> 5);
            _header[4] = (byte)(4 | ((th & 31) << 3) | ((tl >> 7) & 3));
            _header[5] = (byte)(1 | (tl << 1));
            _header[6] = (byte)(muxrate >> 14);
            _header[7] = (byte)(muxrate >> 6);
            _header[8] = (byte)(3 | (muxrate << 2));
            _header[9] = (byte)(0xF8 | stuffing);
        }

        /// <summary>mkpesh0: PES header extension with PTS only.</summary>
        private void MkPesH0(long pts)
        {
            _header[0] = 0x81;                              // original flag set
            _header[1] = 0x80;                              // PTS flag
            _header[2] = 5;                                 // PES header data length
            _header[3] = (byte)(0x21 | ((pts >> 29) & 6));
            _header[4] = (byte)(pts >> 22);
            _header[5] = (byte)(1 | (pts >> 14));
            _header[6] = (byte)(pts >> 7);
            _header[7] = (byte)(1 | (pts << 1));
        }

        /// <summary>mkpesh1: PES header extension with PTS and P-STD buffer info.</summary>
        private void MkPesH1(long pts)
        {
            _header[0] = 0x81;
            _header[1] = 0x81;                              // PTS flag + PES extension flag
            _header[2] = 8;
            _header[3] = (byte)(0x21 | ((pts >> 29) & 6));
            _header[4] = (byte)(pts >> 22);
            _header[5] = (byte)(1 | (pts >> 14));
            _header[6] = (byte)(pts >> 7);
            _header[7] = (byte)(1 | (pts << 1));
            _header[8] = 0x1e;                              // PES extension: P-STD buffer flag
            _header[9] = 0x60;                              // buffer scale 1024, size high bits 0
            _header[10] = 0x3a;                             // buffer size = 58 * 1024 bytes
        }

        /// <summary>mkpesh2: empty PES header extension (continuation packets).</summary>
        private void MkPesH2()
        {
            _header[0] = 0x81;
            _header[1] = 0;
            _header[2] = 0;
        }

        // ---------- pack/PES header parsing (subgen.c:210-294) ----------

        /// <summary>getmuxr: data rate in 50-byte/s units from PACK header contents.</summary>
        private static int GetMuxR(byte[] buf) => (buf[8] >> 2) | (buf[7] * 64) | (buf[6] * 16384);

        /// <summary>getgts: 27 MHz timestamp from PACK header contents, or -1 if malformed.</summary>
        private static long GetGts(byte[] buf)
        {
            if ((buf[8] & 3) != 3
                || (buf[5] & 1) != 1
                || (buf[4] & 4) != 4
                || (buf[2] & 4) != 4
                || (buf[0] & 0xc4) != 0x44)
                return InvalidGts;
            long th =
                (buf[4] >> 3)
                + buf[3] * 32
                + (buf[2] & 3) * 32 * 256
                + (buf[2] & 0xf8) * 32 * 128
                + buf[1] * 1024 * 1024
                + (long)(buf[0] & 3) * 1024 * 1024 * 256
                + (long)(buf[0] & 0x38) * 1024 * 1024 * 128;
            long tl = ((buf[4] & 3) << 7) | (buf[5] >> 1);
            return th * 300 + tl;
        }

        /// <summary>getpts: PTS from a PES packet's contents (after the 6-byte start), or -1.</summary>
        private static long GetPts(byte[] buf, int len)
        {
            if (len < 8)
                return -1;
            if ((buf[1] & 0xc0) == 0                        // no PTS
                || buf[2] < 4                               // PES header data too short
                || (buf[3] & 0xe1) != 0x21                  // PTS first byte marker
                || (buf[5] & 1) != 1
                || (buf[7] & 1) != 1)
                return -1;
            return
                (buf[7] >> 1)
                + buf[6] * 128
                + (buf[5] & 254) * 16384
                + (long)buf[4] * 16384 * 256
                + (long)(buf[3] & 14) * 16384 * 256 * 128;
        }

        /// <summary>
        /// fixgts: force SCRs to increase by at least DVDRATE (43886 units of
        /// 27 MHz = one 2048-byte pack at 10.08 Mb/s) per pack (subgen.c:256-265).
        /// </summary>
        private void FixGts()
        {
            if (_lastgts < _nextgts)
                _lastgts = _nextgts;
            _nextgts = _lastgts + DvdRate;
        }

        // ---------- helpers ----------

        /// <summary>
        /// Total display delay (90 kHz ticks) encoded in the SPU's DCSQ chain,
        /// or -1 when the SPU never issues a stop command.
        /// </summary>
        private static long DecodeDurationTicks(byte[] spu)
        {
            int dcsq = spu[2] << 8 | spu[3];
            long sum = 0;
            int cur = dcsq;
            for (int guard = 0; ; guard++)
            {
                if (guard > spu.Length / 5 || cur < 0 || cur + 4 > spu.Length)
                    throw new InvalidDataException("malformed SPU: bad DCSQ chain");
                int stm = spu[cur] << 8 | spu[cur + 1];
                int next = spu[cur + 2] << 8 | spu[cur + 3];
                sum += stm;
                if (next == cur)                            // last block points at itself
                    return cur == dcsq ? -1 : sum * 1024;   // first block terminal => no stop
                if (next <= cur)
                    throw new InvalidDataException("malformed SPU: DCSQ chain does not advance");
                cur = next;
            }
        }

        // Integer RGB -> YCrCb exactly as rgb.h:5-18 (shared with dvdauthor).
        private static int Rgb2Y(int r, int g, int b) => (257 * r + 504 * g + 98 * b + 16500) / 1000;
        private static int Rgb2Cr(int r, int g, int b) => (439 * r - 368 * g - 71 * b + 128500) / 1000;
        private static int Rgb2Cb(int r, int g, int b) => (-148 * r - 291 * g + 439 * b + 128500) / 1000;

        private static void WriteBe32(byte[] buf, ref int pos, uint v)
        {
            buf[pos++] = (byte)(v >> 24);
            buf[pos++] = (byte)(v >> 16);
            buf[pos++] = (byte)(v >> 8);
            buf[pos++] = (byte)v;
        }

        private int ReadFully(byte[] buf, int off, int len)
        {
            int total = 0;
            while (total < len)
            {
                int r = _in.Read(buf, off + total, len - total);
                if (r <= 0)
                    break;
                total += r;
            }
            _inRead += total;
            return total;
        }

        private void WriteOut(byte[] buf, int off, int len)
        {
            _out.Write(buf, off, len);
            _lps += len;
        }

        private void Report(double fraction)
        {
            if (_progress == null || fraction < 0)
                return;
            if (fraction < 1.0 && fraction - _lastReported < 1.0 / 256)
                return;
            _lastReported = fraction;
            _progress(fraction);
        }
    }
}
