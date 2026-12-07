using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace ConsoleNbtConverter
{
    /// <summary>
    /// The consoles of Minecraft Legacy Console Edition this tool reads and writes.
    /// Xbox 360, PS3 and Wii U are the big endian 3rd generation. Xbox One is the 4th generation: it shares the
    /// very same world data (chunks, NBT, RLE - all big endian inside), but its save container and region files
    /// are stored little endian, and its save is a zlib "savegame.mcs" (never a split save). See Platforms.IsLittleEndian.
    /// </summary>
    public enum ConsolePlatform
    {
        Xbox360 = 1,
        PS3 = 2,
        WiiU = 3,
        XboxOne = 4
    }

    public static class Platforms
    {
        public static string Name(ConsolePlatform p)
        {
            switch (p)
            {
                case ConsolePlatform.Xbox360: return "Xbox 360";
                case ConsolePlatform.PS3: return "PS3";
                case ConsolePlatform.XboxOne: return "Xbox One";
                default: return "Wii U";
            }
        }

        /// <summary>Folder friendly name.</summary>
        public static string Tag(ConsolePlatform p)
        {
            switch (p)
            {
                case ConsolePlatform.Xbox360: return "Xbox360";
                case ConsolePlatform.PS3: return "PS3";
                case ConsolePlatform.XboxOne: return "XboxOne";
                default: return "WiiU";
            }
        }

        /// <summary>
        /// True for the little endian consoles (4th generation). Only their save container header/index and their
        /// region files (location table, time stamps and the per chunk size words) are little endian; the data
        /// inside every chunk - the version word, the grid palettes, the block entities and all NBT - stays big
        /// endian on every console, so the whole chunk pipeline is shared unchanged.
        /// </summary>
        public static bool IsLittleEndian(ConsolePlatform p)
        {
            return p == ConsolePlatform.XboxOne;
        }

        public static bool TryParse(string text, out ConsolePlatform platform)
        {
            platform = ConsolePlatform.Xbox360;
            string s = (text ?? "").Trim().ToLowerInvariant().Replace(" ", "").Replace("_", "").Replace("-", "");
            switch (s)
            {
                case "1": case "xbox360": case "x360": case "360": platform = ConsolePlatform.Xbox360; return true;
                case "2": case "ps3": case "playstation3": platform = ConsolePlatform.PS3; return true;
                case "3": case "wiiu": case "wii": platform = ConsolePlatform.WiiU; return true;
                case "4": case "xboxone": case "xbox1": case "xb1": case "xone": case "one": platform = ConsolePlatform.XboxOne; return true;
                case "xbox": platform = ConsolePlatform.Xbox360; return true;   // bare "xbox" stays the 360 for backward compatibility
            }
            return false;
        }
    }

    /// <summary>Big endian helpers shared by the save, region and chunk code.</summary>
    internal static class BE
    {
        public static uint U32(byte[] b, int o)
        {
            return (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]);
        }

        public static int U16(byte[] b, int o)
        {
            return b[o] << 8 | b[o + 1];
        }

        public static long I64(byte[] b, int o)
        {
            return ((long)U32(b, o) << 32) | U32(b, o + 4);
        }

        public static void Put32(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
        }

        public static void Put16(byte[] b, int o, int v)
        {
            b[o] = (byte)(v >> 8); b[o + 1] = (byte)v;
        }

        public static void Put64(byte[] b, int o, long v)
        {
            Put32(b, o, (uint)(v >> 32)); Put32(b, o + 4, (uint)v);
        }
    }

    /// <summary>Little endian helpers, the mirror of BE. Used only by the 4th generation container and region files.</summary>
    internal static class LE
    {
        public static uint U32(byte[] b, int o)
        {
            return (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24);
        }

        public static int U16(byte[] b, int o)
        {
            return b[o] | b[o + 1] << 8;
        }

        public static long I64(byte[] b, int o)
        {
            return U32(b, o) | ((long)U32(b, o + 4) << 32);
        }

        public static void Put32(byte[] b, int o, uint v)
        {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
        }

        public static void Put16(byte[] b, int o, int v)
        {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8);
        }

        public static void Put64(byte[] b, int o, long v)
        {
            Put32(b, o, (uint)v); Put32(b, o + 4, (uint)(v >> 32));
        }
    }

    /// <summary>
    /// Endian aware byte access: the same calls as BE / LE but choosing the byte order at run time. The container
    /// and the region files pick big endian for the 3rd generation consoles and little endian for the 4th.
    /// </summary>
    internal static class EB
    {
        public static uint U32(byte[] b, int o, bool little) { return little ? LE.U32(b, o) : BE.U32(b, o); }
        public static int U16(byte[] b, int o, bool little) { return little ? LE.U16(b, o) : BE.U16(b, o); }
        public static long I64(byte[] b, int o, bool little) { return little ? LE.I64(b, o) : BE.I64(b, o); }
        public static void Put32(byte[] b, int o, uint v, bool little) { if (little) LE.Put32(b, o, v); else BE.Put32(b, o, v); }
        public static void Put16(byte[] b, int o, int v, bool little) { if (little) LE.Put16(b, o, v); else BE.Put16(b, o, v); }
        public static void Put64(byte[] b, int o, long v, bool little) { if (little) LE.Put64(b, o, v); else BE.Put64(b, o, v); }
    }

    // =====================================================================
    //  zlib / deflate (PS3 and Wii U) - fully managed, no zlib1.dll needed
    // =====================================================================
    public static class Zlib
    {
        /// <summary>Raw deflate stream (what the PS3 stores).</summary>
        public static byte[] DeflateRaw(byte[] data, int offset, int count)
        {
            using (MemoryStream ms = new MemoryStream(count / 2 + 64))
            {
                using (DeflateStream ds = new DeflateStream(ms, CompressionLevel.Optimal, true))
                    ds.Write(data, offset, count);
                return ms.ToArray();
            }
        }

        public static byte[] InflateRaw(byte[] data, int offset, int count, int sizeHint)
        {
            using (MemoryStream input = new MemoryStream(data, offset, count, false))
            using (DeflateStream ds = new DeflateStream(input, CompressionMode.Decompress))
            using (MemoryStream output = new MemoryStream(sizeHint > 0 ? sizeHint : count * 4 + 64))
            {
                byte[] buf = new byte[65536];
                int n;
                while ((n = ds.Read(buf, 0, buf.Length)) > 0) output.Write(buf, 0, n);
                return output.ToArray();
            }
        }

        /// <summary>zlib stream: 78 9C + deflate + Adler-32 (what the Wii U stores).</summary>
        public static byte[] Compress(byte[] data, int offset, int count)
        {
            byte[] raw = DeflateRaw(data, offset, count);
            byte[] result = new byte[raw.Length + 6];
            result[0] = 0x78; result[1] = 0x9C;
            Buffer.BlockCopy(raw, 0, result, 2, raw.Length);
            BE.Put32(result, raw.Length + 2, Adler32(data, offset, count));
            return result;
        }

        public static bool LooksLikeZlib(byte[] data, int offset)
        {
            if (data == null || offset < 0 || offset + 2 > data.Length) return false;
            return (data[offset] & 0x0F) == 8 && (data[offset] >> 4) <= 7 && ((data[offset] << 8) | data[offset + 1]) % 31 == 0 && (data[offset + 1] & 0x20) == 0;
        }

        /// <summary>Inflates a zlib stream (the Adler-32 at the end is not required: old Wii U files are zero padded).</summary>
        public static byte[] Decompress(byte[] data, int offset, int count, int sizeHint)
        {
            if (!LooksLikeZlib(data, offset)) throw new InvalidDataException("Not a zlib stream.");
            return InflateRaw(data, offset + 2, count - 2, sizeHint);
        }

        public static uint Adler32(byte[] data, int offset, int count)
        {
            uint a = 1, b = 0;
            int end = offset + count;
            while (offset < end)
            {
                int stop = Math.Min(end, offset + 5552);
                for (; offset < stop; offset++) { a += data[offset]; b += a; }
                a %= 65521; b %= 65521;
            }
            return (b << 16) | a;
        }

        private static uint[] _crcTable;

        public static uint Crc32(byte[] data, int offset, int count, uint seed = 0)
        {
            uint[] table = _crcTable;
            if (table == null)
            {
                table = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                    table[n] = c;
                }
                _crcTable = table;
            }
            uint crc = ~seed;
            for (int i = offset; i < offset + count; i++) crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            return ~crc;
        }
    }

    // =====================================================================
    //  Xbox 360 LZX (XMemCompress) through XDecompress32.dll / XDecompress64.dll
    // =====================================================================
    public static class XboxLzx
    {
        [DllImport("XDecompress32.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "Compress")]
        private static extern void Compress32(IntPtr inArray, int inSize, out IntPtr outArray, out int outSize);
        [DllImport("XDecompress32.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "Decompress")]
        private static extern void Decompress32(IntPtr inArray, int inSize, out IntPtr outArray, ref int outSize);
        [DllImport("XDecompress32.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "Release")]
        private static extern void Release32(ref IntPtr array);

        [DllImport("XDecompress64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "Compress")]
        private static extern void Compress64(IntPtr inArray, int inSize, out IntPtr outArray, out int outSize);
        [DllImport("XDecompress64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "Decompress")]
        private static extern void Decompress64(IntPtr inArray, int inSize, out IntPtr outArray, ref int outSize);
        [DllImport("XDecompress64.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "Release")]
        private static extern void Release64(ref IntPtr array);

        // The DLL's decoder needs the five zero bytes its own encoder ends a stream with; without them inside the
        // size it is given it runs past the data and crashes. They are always added behind the input.
        private const int EndMark = 5;

        // The DLL keeps its state in globals: one call at a time.
        private static readonly object Gate = new object();

        public static string DllName { get { return Environment.Is64BitProcess ? "XDecompress64.dll" : "XDecompress32.dll"; } }

        /// <summary>
        /// Decompress: the DLL allocates its output buffer from the size it is handed in 'outSize' and returns the
        /// real size there; a value that is too small makes it write past its buffer. 'capacity' therefore has to
        /// be at least the decompressed size (larger is fine).
        /// </summary>
        private static byte[] Run(byte[] data, int offset, int count, bool compress, int capacity)
        {
            if (count == 0) return new byte[0];
            lock (Gate)
            {
                IntPtr input = IntPtr.Zero, output = IntPtr.Zero;
                try
                {
                    // The decoder looks for the next frame right after the last one; zero bytes there are the end
                    // mark. Data cut out of a save does not bring them along, so they are put behind the copy.
                    input = Marshal.AllocHGlobal(count + 16);
                    Marshal.Copy(data, offset, input, count);
                    Marshal.Copy(new byte[16], 0, IntPtr.Add(input, count), 16);
                    int outSize = capacity;
                    if (!compress) count += EndMark;
                    if (Environment.Is64BitProcess)
                    {
                        if (compress) Compress64(input, count, out output, out outSize); else Decompress64(input, count, out output, ref outSize);
                    }
                    else
                    {
                        if (compress) Compress32(input, count, out output, out outSize); else Decompress32(input, count, out output, ref outSize);
                    }
                    if (output == IntPtr.Zero || outSize < 0 || (!compress && outSize > capacity))
                        throw new InvalidDataException("Xbox 360 " + (compress ? "compression" : "decompression") + " failed.");
                    byte[] result = new byte[outSize];
                    Marshal.Copy(output, result, 0, outSize);
                    return result;
                }
                catch (DllNotFoundException)
                {
                    throw new InvalidOperationException(DllName + " was not found. Xbox 360 saves need XDecompress32.dll and XDecompress64.dll next to the program.");
                }
                catch (BadImageFormatException)
                {
                    throw new InvalidOperationException(DllName + " could not be loaded (wrong 32/64 bit version next to the program).");
                }
                finally
                {
                    if (input != IntPtr.Zero) Marshal.FreeHGlobal(input);
                    if (output != IntPtr.Zero)
                    {
                        try { if (Environment.Is64BitProcess) Release64(ref output); else Release32(ref output); } catch (Exception) { }
                    }
                }
            }
        }

        // The DLL's encoder loses the data of inputs shorter than 23 bytes. Short inputs it stores as one frame
        // holding a single "uncompressed" LZX block anyway, and that frame is simple enough to write here:
        //   FF | u16 size | u16 size + 16 | block header 00 30, (size << 4) low byte first | R0 R1 R2 = 1, 1, 1 | data | 5 x 00
        private const int StoredLimit = 64;

        private static byte[] Stored(byte[] data, int offset, int count)
        {
            byte[] f = new byte[5 + 16 + count + EndMark];
            f[0] = 0xFF;
            BE.Put16(f, 1, count);
            BE.Put16(f, 3, count + 16);
            f[6] = 0x30;
            f[7] = (byte)(count << 4); f[8] = (byte)(count >> 4);
            f[9] = 1; f[13] = 1; f[17] = 1;
            Buffer.BlockCopy(data, offset, f, 21, count);
            return f;
        }

        /// <summary>The data of a stream that is one such stored frame, or null.</summary>
        private static byte[] ReadStored(byte[] data, int offset, int count)
        {
            if (count < 21 || data[offset] != 0xFF) return null;
            int size = BE.U16(data, offset + 1), frame = BE.U16(data, offset + 3);
            if (size == 0 || size >= StoredLimit || frame != size + 16 || count < 5 + frame) return null;
            if (data[offset + 5] != 0 || data[offset + 6] != 0x30 || data[offset + 7] != (byte)(size << 4) || data[offset + 8] != (byte)(size >> 4)) return null;
            for (int i = 5 + frame; i < count; i++) if (data[offset + i] != 0) return null;       // nothing but the end mark may follow
            byte[] result = new byte[size];
            Buffer.BlockCopy(data, offset + 21, result, 0, size);
            return result;
        }

        /// <summary>Always through the DLL (for the self test).</summary>
        public static byte[] CompressWithDll(byte[] data, int offset, int count) { return Run(data, offset, count, true, 0); }
        public static byte[] DecompressWithDll(byte[] data, int offset, int count, int decompressedSize) { return Run(data, offset, count, false, decompressedSize + 65536); }

        public static byte[] Compress(byte[] data, int offset, int count)
        {
            if (count > 0 && count < StoredLimit) return Stored(data, offset, count);
            return Run(data, offset, count, true, 0);
        }

        /// <summary>'decompressedSize' is the size the data is known to unpack to (from the header in front of it).</summary>
        public static byte[] Decompress(byte[] data, int offset, int count, int decompressedSize)
        {
            byte[] stored = ReadStored(data, offset, count);
            if (stored != null) return stored;
            long capacity = Math.Max(0L, decompressedSize) + 65536;
            return Run(data, offset, count, false, (int)Math.Min(capacity, int.MaxValue - 16));
        }

        /// <summary>
        /// True when the bytes can be the start of an XMemCompress stream: a chain of frames, each either
        /// [u16 compressed size] or [FF][u16 uncompressed size][u16 compressed size]. Used to avoid handing
        /// other data to the native DLL.
        /// </summary>
        public static bool LooksLikeLzx(byte[] data, int offset, int count)
        {
            int p = offset, end = offset + count, frames = 0;
            while (p < end && frames < 4096)
            {
                int compressed;
                if (data[p] == 0xFF)
                {
                    if (p + 5 > end) return false;
                    int uncompressed = BE.U16(data, p + 1);
                    compressed = BE.U16(data, p + 3);
                    if (uncompressed == 0 || uncompressed > 0x8000) return false;
                    p += 5;
                }
                else
                {
                    if (p + 2 > end) return false;
                    compressed = BE.U16(data, p);
                    p += 2;
                }
                if (compressed == 0) return frames > 0;             // end mark / padding
                if (p + compressed > end) return false;
                p += compressed;
                frames++;
            }
            return frames > 0;
        }
    }

    // =====================================================================
    //  The console's run length coding (applied to a chunk before the platform compression)
    // =====================================================================
    public static class ConsoleRle
    {
        /// <summary>255,n(&lt;3) = n+1 x 255; 255,n,v = n+1 x v; anything else is literal.</summary>
        public static byte[] Decode(byte[] input, int offset, int count, int expectedSize)
        {
            byte[] output = new byte[expectedSize > 0 ? expectedSize : count * 4 + 64];
            int o = 0, i = offset, end = offset + count;
            while (i < end)
            {
                byte b = input[i++];
                if (b != 255)
                {
                    if (o == output.Length) Array.Resize(ref output, output.Length * 2 + 64);
                    output[o++] = b;
                    continue;
                }
                if (i >= end) throw new InvalidDataException("RLE stream ends after a marker byte.");
                int run = input[i++] + 1;
                byte value = 255;
                if (run > 3)
                {
                    if (i >= end) throw new InvalidDataException("RLE stream ends inside a run.");
                    value = input[i++];
                }
                if (o + run > output.Length) Array.Resize(ref output, Math.Max(output.Length * 2 + 64, o + run));
                for (int n = 0; n < run; n++) output[o++] = value;
            }
            if (o != output.Length) Array.Resize(ref output, o);
            return output;
        }

        /// <summary>Length the stream decodes to, without building it. -1 when the stream is broken.</summary>
        public static int DecodedLength(byte[] input, int offset, int count)
        {
            int o = 0, i = offset, end = offset + count;
            while (i < end)
            {
                if (input[i++] != 255) { o++; continue; }
                if (i >= end) return -1;
                int run = input[i++] + 1;
                if (run > 3) { if (i >= end) return -1; i++; }
                o += run;
            }
            return o;
        }

        /// <summary>Same output as the console (and as AquaticChunkCompiler.RleEncodeHtmlLogic).</summary>
        public static byte[] Encode(byte[] input)
        {
            byte[] output = new byte[input.Length + input.Length / 2 + 16];
            int o = 0, i = 0, n = input.Length;
            while (i < n)
            {
                byte value = input[i];
                int run = 1;
                while (i + run < n && run < 256 && input[i + run] == value) run++;
                i += run;

                if (o + 4 > output.Length) Array.Resize(ref output, output.Length * 2 + 16);
                if (value == 255)
                {
                    output[o++] = 255;
                    output[o++] = (byte)(run - 1);
                    if (run > 3) output[o++] = 255;
                }
                else if (run > 3)
                {
                    output[o++] = 255;
                    output[o++] = (byte)(run - 1);
                    output[o++] = value;
                }
                else
                {
                    for (int k = 0; k < run; k++) output[o++] = value;
                }
            }
            Array.Resize(ref output, o);
            return output;
        }
    }
}
