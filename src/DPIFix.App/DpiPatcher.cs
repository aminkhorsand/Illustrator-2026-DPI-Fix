// Lossless DPI metadata patcher.
//
// Illustrator writes 96 DPI into exported files regardless of the resolution
// chosen. Re-encoding the image with an image library to fix that changes the
// compressed pixel data and can triple the file size. This class instead
// edits only the bytes that hold the resolution, so the pixel data stays
// byte-for-byte identical and the file size changes by a few bytes at most.
//
// Kept to C# 5 syntax on purpose, so it can also be compiled and tested with
// the .NET Framework compiler that ships with Windows.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DPIFix.App
{
    internal enum ImageKind { Unknown, Jpeg, Png, Tiff }

    /// <summary>One place inside the file that stores a resolution.</summary>
    internal sealed class DpiEntry
    {
        public string Location;
        public double X;
        public double Y;
        /// <summary>False when the value has no physical unit (e.g. JFIF units = 0).</summary>
        public bool HasUnit;

        public DpiEntry(string location, double x, double y, bool hasUnit)
        {
            Location = location;
            X = x;
            Y = y;
            HasUnit = hasUnit;
        }

        public override string ToString()
        {
            if (!HasUnit)
                return string.Format("{0}: بدون واحد ({1:0.##} × {2:0.##})", Location, X, Y);
            return string.Format("{0}: {1:0.##} × {2:0.##} dpi", Location, X, Y);
        }
    }

    internal static class DpiPatcher
    {
        public static ImageKind Detect(byte[] d)
        {
            if (d.Length >= 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF)
                return ImageKind.Jpeg;
            if (d.Length >= 8 && d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47 &&
                d[4] == 0x0D && d[5] == 0x0A && d[6] == 0x1A && d[7] == 0x0A)
                return ImageKind.Png;
            if (d.Length >= 8 &&
                ((d[0] == 0x49 && d[1] == 0x49 && d[2] == 0x2A && d[3] == 0x00) ||
                 (d[0] == 0x4D && d[1] == 0x4D && d[2] == 0x00 && d[3] == 0x2A)))
                return ImageKind.Tiff;
            return ImageKind.Unknown;
        }

        /// <summary>Lists every resolution value found in the file.</summary>
        public static List<DpiEntry> Read(byte[] data)
        {
            var found = new List<DpiEntry>();
            Process(data, 0, found);
            return found;
        }

        /// <summary>
        /// Returns a copy of the file with every resolution field set to dpi.
        /// 'before' receives the values that were there. The input is not changed.
        /// </summary>
        public static byte[] SetDpi(byte[] data, int dpi, List<DpiEntry> before)
        {
            if (dpi < 1 || dpi > 30000)
                throw new ArgumentOutOfRangeException("dpi", "DPI باید بین 1 و 30000 باشد.");
            return Process(data, dpi, before);
        }

        // dpi == 0 means read only.
        private static byte[] Process(byte[] data, int dpi, List<DpiEntry> found)
        {
            switch (Detect(data))
            {
                case ImageKind.Jpeg: return ProcessJpeg(data, dpi, found);
                case ImageKind.Png: return ProcessPng(data, dpi, found);
                case ImageKind.Tiff: return ProcessTiffFile(data, dpi, found);
                default:
                    throw new NotSupportedException(
                        "فرمت فایل پشتیبانی نمی‌شود. فقط JPEG، PNG و TIFF قابل اصلاح هستند.");
            }
        }

        // ------------------------------------------------------------------ JPEG

        private static readonly byte[] JfifId = { 0x4A, 0x46, 0x49, 0x46, 0x00 };          // "JFIF\0"
        private static readonly byte[] ExifId = { 0x45, 0x78, 0x69, 0x66, 0x00, 0x00 };    // "Exif\0\0"
        private static readonly byte[] XmpId = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
        private static readonly byte[] PhotoshopId = Encoding.ASCII.GetBytes("Photoshop 3.0\0");

        private static byte[] ProcessJpeg(byte[] data, int dpi, List<DpiEntry> found)
        {
            bool write = dpi > 0;
            var segments = new List<byte[]>();   // full segments (marker + length + payload) between SOI and SOS
            bool haveJfif = false;
            int pos = 2;                          // after SOI
            int rest = -1;                        // where SOS (entropy-coded data) starts

            while (pos < data.Length)
            {
                if (data[pos] != 0xFF)
                    throw new InvalidDataException("ساختار فایل JPEG نامعتبر است.");
                int markerStart = pos;
                while (pos < data.Length && data[pos] == 0xFF) pos++;   // fill bytes
                if (pos >= data.Length) break;
                byte marker = data[pos++];

                if (marker == 0xDA || marker == 0xD9) { rest = markerStart; break; }
                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    segments.Add(new byte[] { 0xFF, marker });
                    continue;
                }

                if (pos + 2 > data.Length)
                    throw new InvalidDataException("فایل JPEG ناقص است.");
                int len = (data[pos] << 8) | data[pos + 1];
                if (len < 2 || pos + len > data.Length)
                    throw new InvalidDataException("طول یک بخش JPEG نامعتبر است.");
                var payload = new byte[len - 2];
                Buffer.BlockCopy(data, pos + 2, payload, 0, payload.Length);
                pos += len;

                if (marker == 0xE0 && StartsWith(payload, 0, JfifId) && payload.Length >= 12)
                {
                    haveJfif = true;
                    ProcessJfif(payload, dpi, found);
                }
                else if (marker == 0xE1 && StartsWith(payload, 0, ExifId))
                {
                    ProcessTiffIfd0(payload, ExifId.Length, payload.Length - ExifId.Length, dpi, found, "EXIF", false);
                }
                else if (marker == 0xE1 && StartsWith(payload, 0, XmpId))
                {
                    byte[] newPayload = ProcessXmpBlock(payload, XmpId.Length, dpi, found);
                    if (newPayload.Length + 2 <= 0xFFFF) payload = newPayload;
                }
                else if (marker == 0xED && StartsWith(payload, 0, PhotoshopId))
                {
                    Process8Bim(payload, PhotoshopId.Length, payload.Length - PhotoshopId.Length, dpi, found);
                }

                segments.Add(MakeJpegSegment(marker, payload));
            }

            if (rest < 0)
                throw new InvalidDataException("داده تصویر JPEG پیدا نشد.");
            if (!write) return data;

            if (!haveJfif)
            {
                // No JFIF header: add one right after SOI so every reader finds a resolution.
                var jfif = new byte[] { 0x4A, 0x46, 0x49, 0x46, 0x00, 1, 1, 1, 0, 0, 0, 0, 0, 0 };
                WriteBE16(jfif, 8, dpi);
                WriteBE16(jfif, 10, dpi);
                segments.Insert(0, MakeJpegSegment(0xE0, jfif));
            }

            using (var ms = new MemoryStream(data.Length + 64))
            {
                ms.WriteByte(0xFF);
                ms.WriteByte(0xD8);
                foreach (var s in segments) ms.Write(s, 0, s.Length);
                ms.Write(data, rest, data.Length - rest);   // compressed pixels, copied unchanged
                return ms.ToArray();
            }
        }

        private static void ProcessJfif(byte[] p, int dpi, List<DpiEntry> found)
        {
            int units = p[7];
            double x = (p[8] << 8) | p[9];
            double y = (p[10] << 8) | p[11];
            if (units == 2) { x *= 2.54; y *= 2.54; }
            found.Add(new DpiEntry("JFIF", x, y, units == 1 || units == 2));

            if (dpi > 0)
            {
                // JFIF stores whole numbers up to 65535, which the dpi range respects.
                p[7] = 1;
                WriteBE16(p, 8, dpi);
                WriteBE16(p, 10, dpi);
            }
        }

        private static byte[] MakeJpegSegment(byte marker, byte[] payload)
        {
            var seg = new byte[payload.Length + 4];
            seg[0] = 0xFF;
            seg[1] = marker;
            WriteBE16(seg, 2, payload.Length + 2);
            Buffer.BlockCopy(payload, 0, seg, 4, payload.Length);
            return seg;
        }

        // ------------------------------------------------------------------- PNG

        private static byte[] ProcessPng(byte[] data, int dpi, List<DpiEntry> found)
        {
            bool write = dpi > 0;
            bool havePhys = false;
            int pos = 8;

            using (var ms = new MemoryStream(data.Length + 64))
            {
                ms.Write(data, 0, 8);

                while (pos + 12 <= data.Length)
                {
                    int clen = ReadBE32(data, pos);
                    string type = Encoding.ASCII.GetString(data, pos + 4, 4);
                    int dataPos = pos + 8;
                    if (clen < 0 || dataPos + clen + 4 > data.Length)
                        throw new InvalidDataException("ساختار فایل PNG نامعتبر است.");
                    int next = dataPos + clen + 4;

                    if (type == "pHYs" && clen == 9)
                    {
                        havePhys = true;
                        double px = (uint)ReadBE32(data, dataPos);
                        double py = (uint)ReadBE32(data, dataPos + 4);
                        bool meters = data[dataPos + 8] == 1;
                        if (meters) { px *= 0.0254; py *= 0.0254; }
                        found.Add(new DpiEntry("PNG pHYs", px, py, meters));
                        if (write) WritePngChunk(ms, "pHYs", MakePhys(dpi));
                        else ms.Write(data, pos, next - pos);
                    }
                    else if (type == "IDAT" && !havePhys && write)
                    {
                        // pHYs must come before the image data.
                        WritePngChunk(ms, "pHYs", MakePhys(dpi));
                        havePhys = true;
                        ms.Write(data, pos, next - pos);
                    }
                    else if (type == "eXIf")
                    {
                        var chunk = Slice(data, dataPos, clen);
                        ProcessTiffIfd0(chunk, 0, chunk.Length, dpi, found, "EXIF", false);
                        if (write) WritePngChunk(ms, type, chunk);
                        else ms.Write(data, pos, next - pos);
                    }
                    else if (type == "iTXt" && IsUncompressedXmpItxt(data, dataPos, clen))
                    {
                        var chunk = Slice(data, dataPos, clen);
                        int textStart = ItxtTextStart(chunk);
                        var newChunk = ProcessXmpBlock(chunk, textStart, dpi, found);
                        if (write) WritePngChunk(ms, type, newChunk);
                        else ms.Write(data, pos, next - pos);
                    }
                    else
                    {
                        ms.Write(data, pos, next - pos);   // copied unchanged (IDAT included)
                    }

                    pos = next;
                    if (type == "IEND") break;
                }

                if (pos < data.Length) ms.Write(data, pos, data.Length - pos);
                return write ? ms.ToArray() : data;
            }
        }

        private static byte[] MakePhys(int dpi)
        {
            // PNG stores pixels per metre. 300 dpi -> 11811 ppm -> reads back as 299.9994.
            uint ppm = (uint)Math.Round(dpi / 0.0254);
            var p = new byte[9];
            WriteBE32(p, 0, ppm);
            WriteBE32(p, 4, ppm);
            p[8] = 1;
            return p;
        }

        private static bool IsUncompressedXmpItxt(byte[] d, int start, int len)
        {
            const string key = "XML:com.adobe.xmp";
            if (len < key.Length + 3) return false;
            if (Encoding.ASCII.GetString(d, start, key.Length) != key) return false;
            if (d[start + key.Length] != 0) return false;
            return d[start + key.Length + 1] == 0;   // compression flag
        }

        private static int ItxtTextStart(byte[] chunk)
        {
            // keyword \0 compression-flag compression-method language \0 translated-keyword \0 text
            int p = Array.IndexOf(chunk, (byte)0) + 3;
            p = Array.IndexOf(chunk, (byte)0, p) + 1;
            p = Array.IndexOf(chunk, (byte)0, p) + 1;
            return p;
        }

        private static void WritePngChunk(Stream s, string type, byte[] body)
        {
            var head = new byte[8];
            WriteBE32(head, 0, (uint)body.Length);
            Encoding.ASCII.GetBytes(type, 0, 4, head, 4);
            s.Write(head, 0, 8);
            s.Write(body, 0, body.Length);
            uint crc = Crc32(head, 4, 4, 0xFFFFFFFFu);
            crc = Crc32(body, 0, body.Length, crc) ^ 0xFFFFFFFFu;
            var c = new byte[4];
            WriteBE32(c, 0, crc);
            s.Write(c, 0, 4);
        }

        private static uint[] crcTable;

        private static uint Crc32(byte[] buf, int off, int len, uint crc)
        {
            if (crcTable == null)
            {
                var t = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (int k = 0; k < 8; k++)
                        c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                    t[n] = c;
                }
                crcTable = t;
            }
            for (int i = off; i < off + len; i++)
                crc = crcTable[(crc ^ buf[i]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        // ------------------------------------------------------------------ TIFF

        private static byte[] ProcessTiffFile(byte[] data, int dpi, List<DpiEntry> found)
        {
            byte[] buf = dpi > 0 ? (byte[])data.Clone() : data;
            bool hasTags = ProcessTiffIfd0(buf, 0, buf.Length, dpi, found, "TIFF", true);
            if (dpi > 0 && !hasTags)
                throw new NotSupportedException(
                    "این فایل TIFF تگ رزولوشن ندارد و بدون بازنویسی کامل فایل قابل اصلاح نیست.");
            return buf;
        }

        /// <summary>
        /// Reads/patches XResolution, YResolution and ResolutionUnit in IFD0 of a
        /// TIFF structure (a TIFF file or an EXIF block) in place. Offsets inside
        /// the structure are relative to 'start'. Returns true if X/Y tags exist.
        /// </summary>
        private static bool ProcessTiffIfd0(byte[] b, int start, int length, int dpi,
                                            List<DpiEntry> found, string label, bool isTiffFile)
        {
            if (length < 8) return false;
            bool le;
            if (b[start] == 0x49 && b[start + 1] == 0x49) le = true;
            else if (b[start] == 0x4D && b[start + 1] == 0x4D) le = false;
            else return false;

            long ifd = (uint)Read32(b, start + 4, le);
            if (ifd + 2 > length) return false;
            int count = Read16(b, start + (int)ifd, le);

            int xPos = -1, yPos = -1, unitPos = -1, unit = 2;   // TIFF default unit is inch
            for (int i = 0; i < count; i++)
            {
                long e = ifd + 2 + 12L * i;
                if (e + 12 > length) break;
                int ep = start + (int)e;
                int tag = Read16(b, ep, le);
                int type = Read16(b, ep + 2, le);
                long n = (uint)Read32(b, ep + 4, le);

                if ((tag == 0x011A || tag == 0x011B) && type == 5 && n >= 1)
                {
                    long off = (uint)Read32(b, ep + 8, le);
                    if (off + 8 > length) continue;
                    if (tag == 0x011A) xPos = start + (int)off; else yPos = start + (int)off;
                }
                else if (tag == 0x0128 && type == 3)
                {
                    unitPos = ep + 8;
                    unit = Read16(b, unitPos, le);
                }
                else if (tag == 0x8649 && isTiffFile && (type == 1 || type == 7) && n > 4)
                {
                    // Photoshop resources stored inside a TIFF.
                    long off = (uint)Read32(b, ep + 8, le);
                    if (off + n <= length) Process8Bim(b, start + (int)off, (int)n, dpi, found);
                }
            }

            if (xPos < 0 || yPos < 0) return false;

            double factor = unit == 3 ? 2.54 : 1.0;
            found.Add(new DpiEntry(label, ReadRational(b, xPos, le) * factor,
                                   ReadRational(b, yPos, le) * factor, unit == 2 || unit == 3));

            if (dpi > 0)
            {
                Write32(b, xPos, (uint)dpi, le);
                Write32(b, xPos + 4, 1, le);
                Write32(b, yPos, (uint)dpi, le);
                Write32(b, yPos + 4, 1, le);
                if (unitPos >= 0) Write16(b, unitPos, 2, le);
            }
            return true;
        }

        private static double ReadRational(byte[] b, int p, bool le)
        {
            uint num = (uint)Read32(b, p, le);
            uint den = (uint)Read32(b, p + 4, le);
            return den == 0 ? 0 : (double)num / den;
        }

        // --------------------------------------------------- Photoshop resources

        /// <summary>Patches the ResolutionInfo (0x03ED) Photoshop resource in place.</summary>
        private static void Process8Bim(byte[] b, int start, int length, int dpi, List<DpiEntry> found)
        {
            int p = start, end = start + length;
            while (p + 12 <= end && b[p] == 0x38 && b[p + 1] == 0x42 && b[p + 2] == 0x49 && b[p + 3] == 0x4D)
            {
                int id = (b[p + 4] << 8) | b[p + 5];
                int nameField = 1 + b[p + 6];
                if (nameField % 2 == 1) nameField++;
                int sizePos = p + 6 + nameField;
                if (sizePos + 4 > end) break;
                int size = ReadBE32(b, sizePos);
                int dataPos = sizePos + 4;
                if (size < 0 || dataPos + size > end) break;

                if (id == 0x03ED && size >= 16)
                {
                    double h = (uint)ReadBE32(b, dataPos) / 65536.0;
                    int hu = (b[dataPos + 4] << 8) | b[dataPos + 5];
                    double v = (uint)ReadBE32(b, dataPos + 8) / 65536.0;
                    int vu = (b[dataPos + 12] << 8) | b[dataPos + 13];
                    if (hu == 2) h *= 2.54;
                    if (vu == 2) v *= 2.54;
                    found.Add(new DpiEntry("Photoshop", h, v, true));

                    if (dpi > 0)
                    {
                        WriteBE32(b, dataPos, (uint)dpi << 16);
                        WriteBE16(b, dataPos + 4, 1);
                        WriteBE32(b, dataPos + 8, (uint)dpi << 16);
                        WriteBE16(b, dataPos + 12, 1);
                    }
                }
                p = dataPos + size + (size % 2);
            }
        }

        // -------------------------------------------------------------------- XMP

        /// <summary>
        /// Reads/updates tiff:XResolution, tiff:YResolution and tiff:ResolutionUnit
        /// in an XMP packet that starts at textStart. Returns the (possibly new) block.
        /// </summary>
        private static byte[] ProcessXmpBlock(byte[] block, int textStart, int dpi, List<DpiEntry> found)
        {
            string xml = Encoding.UTF8.GetString(block, textStart, block.Length - textStart);
            string xs = XmpValue(xml, "XResolution");
            string ys = XmpValue(xml, "YResolution");
            if (xs == null && ys == null) return block;

            string us = XmpValue(xml, "ResolutionUnit");
            int unit = 2;
            if (us != null) int.TryParse(us.Trim(), out unit);
            double factor = unit == 3 ? 2.54 : 1.0;
            double x = ParseXmpNumber(xs) * factor;
            double y = ParseXmpNumber(ys ?? xs) * factor;
            found.Add(new DpiEntry("XMP", x, y, unit == 2 || unit == 3));

            if (dpi <= 0) return block;

            string value = dpi.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/1";
            xml = XmpReplace(xml, "XResolution", value);
            xml = XmpReplace(xml, "YResolution", value);
            if (us != null) xml = XmpReplace(xml, "ResolutionUnit", "2");

            byte[] text = Encoding.UTF8.GetBytes(xml);
            var result = new byte[textStart + text.Length];
            Buffer.BlockCopy(block, 0, result, 0, textStart);
            Buffer.BlockCopy(text, 0, result, textStart, text.Length);
            return result;
        }

        private static Regex XmpAttr(string name)
        {
            return new Regex("(tiff:" + name + "\\s*=\\s*[\"'])([^\"']*)([\"'])");
        }

        private static Regex XmpElem(string name)
        {
            return new Regex("(<tiff:" + name + ">)([^<]*)(</tiff:" + name + ">)");
        }

        private static string XmpValue(string xml, string name)
        {
            Match m = XmpAttr(name).Match(xml);
            if (!m.Success) m = XmpElem(name).Match(xml);
            return m.Success ? m.Groups[2].Value : null;
        }

        private static string XmpReplace(string xml, string name, string value)
        {
            string r = "${1}" + value + "${3}";
            xml = XmpAttr(name).Replace(xml, r);
            return XmpElem(name).Replace(xml, r);
        }

        private static double ParseXmpNumber(string s)
        {
            if (s == null) return 0;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var style = System.Globalization.NumberStyles.Float;
            string[] parts = s.Trim().Split('/');
            double a, c;
            if (parts.Length == 2 && double.TryParse(parts[0], style, inv, out a) &&
                double.TryParse(parts[1], style, inv, out c) && c != 0)
                return a / c;
            return double.TryParse(s.Trim(), style, inv, out a) ? a : 0;
        }

        // ---------------------------------------------------------------- helpers

        private static bool StartsWith(byte[] b, int off, byte[] prefix)
        {
            if (b.Length - off < prefix.Length) return false;
            for (int i = 0; i < prefix.Length; i++)
                if (b[off + i] != prefix[i]) return false;
            return true;
        }

        private static byte[] Slice(byte[] b, int off, int len)
        {
            var r = new byte[len];
            Buffer.BlockCopy(b, off, r, 0, len);
            return r;
        }

        private static int ReadBE32(byte[] b, int p)
        {
            return (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3];
        }

        private static void WriteBE32(byte[] b, int p, uint v)
        {
            b[p] = (byte)(v >> 24); b[p + 1] = (byte)(v >> 16); b[p + 2] = (byte)(v >> 8); b[p + 3] = (byte)v;
        }

        private static void WriteBE16(byte[] b, int p, int v)
        {
            b[p] = (byte)(v >> 8); b[p + 1] = (byte)v;
        }

        private static int Read16(byte[] b, int p, bool le)
        {
            return le ? b[p] | (b[p + 1] << 8) : (b[p] << 8) | b[p + 1];
        }

        private static int Read32(byte[] b, int p, bool le)
        {
            return le ? b[p] | (b[p + 1] << 8) | (b[p + 2] << 16) | (b[p + 3] << 24) : ReadBE32(b, p);
        }

        private static void Write16(byte[] b, int p, int v, bool le)
        {
            if (le) { b[p] = (byte)v; b[p + 1] = (byte)(v >> 8); }
            else WriteBE16(b, p, v);
        }

        private static void Write32(byte[] b, int p, uint v, bool le)
        {
            if (le) { b[p] = (byte)v; b[p + 1] = (byte)(v >> 8); b[p + 2] = (byte)(v >> 16); b[p + 3] = (byte)(v >> 24); }
            else WriteBE32(b, p, v);
        }
    }
}
