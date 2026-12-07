using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ConsoleNbtConverter
{
    /// <summary>
    /// Writes Aquatic (version 12) console chunks.
    /// The layout is the exact inverse of AquaticChunkDecompiler (which is a port of the HTML decompiler):
    ///   header(26) | block section | 4 light groups | heightmap(256) | flags (u16 BE) | biomes(256) | NBT tail
    /// </summary>
    class AquaticChunkCompiler
    {
        private static readonly int[] V12_GRID_SIZES = { 0, 0, 12, 20, 24, 40, 40, 64, 64, 96, 0, 0, 0, 0, 128, 256 };

        public const int CHUNK_VERSION = 12;
        private const int HEADER_SIZE = 26;                 // version(2) + x(4) + z(4) + lastUpdate(8) + inhabitedTime(8)
        private const int TOTAL_POS = 26;                   // 24 bit big endian: total bytes of all block sections
        private const int OFFSETS_POS = 28;                 // 16 x u16 little endian (section start, in 256 byte units)
        private const int SIZES_POS = 60;                   // 16 x u8 (section size, in 256 byte units)
        private const int BLOCK_DATA_START = 76;
        public const int BLOCKS_BYTES = 131072;             // 16 x 16 x 256 tiles, 2 bytes each, index = (x * 16 + z) * 256 + y
        public const int LIGHT_BYTES = 32768;

        /// <summary>
        /// false (default): 4x4x4 cubes that contain a single non-air tile are written as a 1-bit palette cube.
        ///                  Every decoder (the HTML one included) reads those back exactly.
        /// true:            old behaviour, the 16 bit tile is stored directly in the cube table (smaller files,
        ///                  only used when the second byte of the tile is below 0x10; the HTML decoder cannot read it).
        /// </summary>
        public static bool UseUniformCubeHeaders = false;

        /// <summary>
        /// true (default): Level.Liquid (the water of waterlogged blocks, same layout as Level.Blocks) is written.
        ///                 A 4x4x4 cube that contains any liquid is stored as cube mode 15 (64 block tiles followed by
        ///                 64 liquid tiles), the layout AquaticChunkDecompiler reads back into its "Submerged" array.
        /// false:          old behaviour, Level.Liquid is ignored.
        /// </summary>
        public static bool WriteLiquidLayer = true;

        // ==========================================
        // BYTE PATTERN SWAPS (light / biome / timestamp fix-ups for the template chunk)
        // ==========================================

        // Pattern 1: template light (all four groups completely dark) -> bright sky light
        private static readonly byte[] TargetPattern1 = ParseHex("00 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 00 00 00 00 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 00 00 00 00 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 00 00 00 00 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80");
        internal static readonly byte[] ReplacementPattern1 = ParseHex("01 80 80 80 80 00 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F FF FF FF FF FF FF FF 0F 00 00 00 00 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 81 00 00 00 00 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 00 00 00 00 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80 80");

        // Pattern 2: template biomes (256 x 04) -> last row is biome 05
        private static readonly byte[] TargetPattern2 = ParseHex("04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04");
        private static readonly byte[] ReplacementPattern2 = ParseHex("04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 04 05 05 05 05 05 05 05 05 05 05 05 05 05 05 05 05");

        // Pattern 3 (FE 07 -> 07 FE) is gone: TerrainPopulatedFlags is now written big endian directly,
        // exactly like the decompiler reads it. The old global swap could also hit unrelated data.

        // Pattern 4: template timestamps
        private static readonly byte[] TargetPattern4 = ParseHex("C5 84 BE 00 00 00 00 00 00 00 00");
        private static readonly byte[] ReplacementPattern4 = ParseHex("00 00 00 00 00 00 00 00 04 75 C5");

        private static byte[] ParseHex(string hex)
        {
            return hex.Split(new[] { ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                      .Select(x => Convert.ToByte(x, 16))
                      .ToArray();
        }

        // ==========================================
        // COMPILER AND REGISTERED UTILITY CODES
        // ==========================================

        private static int ToIndex(int x, int y, int z)
        {
            return y + z * 256 + x * 4096;
        }

        private static ushort[] BytesToUShortArray(byte[] srcBytes)
        {
            int length = srcBytes.Length / 2;
            ushort[] outArray = new ushort[length];
            for (int i = 0; i < length; i++)
            {
                outArray[i] = (ushort)(srcBytes[i * 2] | (srcBytes[i * 2 + 1] << 8));
            }
            return outArray;
        }

        public class DumbStream
        {
            private byte[] _buffer = new byte[65536];
            private int _length = 0;
            private int _position = 0;

            private void Ensure(int size)
            {
                if (size > _buffer.Length) Array.Resize(ref _buffer, Math.Max(size, _buffer.Length * 2));
            }

            public int Position
            {
                get { return _position; }
                set
                {
                    _position = value;
                    if (value > _length) { Ensure(value); _length = value; }      // the gap is zero filled
                }
            }

            public void WriteByte(byte b)
            {
                if (_position >= _buffer.Length) Ensure(_position + 1);
                _buffer[_position++] = b;
                if (_position > _length) _length = _position;
            }

            public void WriteBytes(byte[] dataBytes)
            {
                Ensure(_position + dataBytes.Length);
                Buffer.BlockCopy(dataBytes, 0, _buffer, _position, dataBytes.Length);
                _position += dataBytes.Length;
                if (_position > _length) _length = _position;
            }

            public void WriteUInt16BE(ushort v)
            {
                WriteByte((byte)((v >> 8) & 0xFF));
                WriteByte((byte)(v & 0xFF));
            }

            public void WriteUInt16LE(ushort v)
            {
                WriteByte((byte)(v & 0xFF));
                WriteByte((byte)((v >> 8) & 0xFF));
            }

            public void WriteInt32BE(int v)
            {
                WriteByte((byte)((v >> 24) & 0xFF));
                WriteByte((byte)((v >> 16) & 0xFF));
                WriteByte((byte)((v >> 8) & 0xFF));
                WriteByte((byte)(v & 0xFF));
            }

            public void WriteInt64BE(long v)
            {
                for (int i = 56; i >= 0; i -= 8)
                {
                    WriteByte((byte)((v >> i) & 0xFF));
                }
            }

            public byte[] GetBuffer()
            {
                byte[] result = new byte[_length];
                Buffer.BlockCopy(_buffer, 0, result, 0, _length);
                return result;
            }
        }

        /// <summary>
        /// Reads one 4x4x4 cube. Cell order is x (outer), z, y (inner) - the same order the decompiler
        /// uses when it writes a cube back into the Blocks array.
        /// </summary>
        private static void ReadGridU16(ushort[] source, int gridOffset, ushort[] outArray)
        {
            int ptr = 0;
            for (int x = 0; x < 4; x++)
            {
                for (int z = 0; z < 4; z++)
                {
                    int o = gridOffset + z * 256 + x * 4096;
                    outArray[ptr] = source[o];
                    outArray[ptr + 1] = source[o + 1];
                    outArray[ptr + 2] = source[o + 2];
                    outArray[ptr + 3] = source[o + 3];
                    ptr += 4;
                }
            }
        }

        private static void WriteGrid(DumbStream ms, ushort[] palette, int paletteCount, int[] locations, int bitsPerBlock, int paletteSlots)
        {
            for (int i = 0; i < paletteSlots; i++)
            {
                ms.WriteUInt16LE(i < paletteCount ? palette[i] : (ushort)0xFFFF);
            }

            for (int j = 0; j < bitsPerBlock; j++)
            {
                ulong combined = 0;
                for (int k = 0; k < 64; k++)
                {
                    combined |= (ulong)((locations[k] >> j) & 1) << (63 - k);
                }
                ms.WriteInt64BE((long)combined);
            }
        }

        private static void WriteFullGrid(DumbStream ms, ushort[] palette, int[] locations)
        {
            for (int i = 0; i < 64; i++)
            {
                ms.WriteUInt16LE(palette[locations[i]]);
            }
        }

        private static void WriteGridPayload(DumbStream ms, int formatType, ushort[] palette, int paletteCount, int[] blockLoc)
        {
            if (formatType == 2) WriteGrid(ms, palette, paletteCount, blockLoc, 1, 2);
            else if (formatType == 4) WriteGrid(ms, palette, paletteCount, blockLoc, 2, 4);
            else if (formatType == 6) WriteGrid(ms, palette, paletteCount, blockLoc, 3, 8);
            else if (formatType == 8) WriteGrid(ms, palette, paletteCount, blockLoc, 4, 16);
            else if (formatType == 14) WriteFullGrid(ms, palette, blockLoc);
            else throw new InvalidOperationException("Unsupported cube format " + formatType);
        }

        /// <summary>
        /// Level.SkyLight / Level.BlockLight are stored column by column: nibble (x * 16 + z) * 128 + (y % 128), the
        /// tiles with y >= 128 in the second half - the same order as Level.Blocks.
        /// The compiled chunk stores them layer by layer instead: for each half 128 planes, one per y, each holding
        /// the 256 nibbles of that layer at index x * 16 + z. (That is what lets the console store "this whole layer
        /// is dark / fully lit" as a single byte.) This turns the first order into the second.
        /// </summary>
        public static byte[] LightColumnsToPlanes(byte[] columns)
        {
            byte[] planes = new byte[LIGHT_BYTES];
            for (int half = 0; half < 2; half++)
                for (int xz = 0; xz < 256; xz++)
                    for (int y = 0; y < 128; y++)
                    {
                        int from = xz * 128 + y;
                        int value = (columns[half * 16384 + (from >> 1)] >> ((from & 1) * 4)) & 15;
                        if (value != 0) planes[half * 16384 + y * 128 + (xz >> 1)] |= (byte)(value << ((xz & 1) * 4));
                    }
            return planes;
        }

        /// <summary>Inverse of LightColumnsToPlanes.</summary>
        public static byte[] LightPlanesToColumns(byte[] planes)
        {
            byte[] columns = new byte[LIGHT_BYTES];
            for (int half = 0; half < 2; half++)
                for (int xz = 0; xz < 256; xz++)
                    for (int y = 0; y < 128; y++)
                    {
                        int value = (planes[half * 16384 + y * 128 + (xz >> 1)] >> ((xz & 1) * 4)) & 15;
                        int to = xz * 128 + y;
                        if (value != 0) columns[half * 16384 + (to >> 1)] |= (byte)(value << ((to & 1) * 4));
                    }
            return columns;
        }

        private static void WriteLightSection(DumbStream ms, byte[] source, int startOffset)
        {
            byte[] lookupHeaderTable = new byte[128];
            byte[] stored = new byte[128 * 128];
            int storedPlanes = 0;

            for (int i = 0; i < 128; i++)
            {
                int sliceStart = startOffset + i * 128;
                bool allZero = true;
                bool all255 = true;

                for (int offset = 0; offset < 128; offset++)
                {
                    byte b = source[sliceStart + offset];
                    if (b != 0) allZero = false;
                    if (b != 255) all255 = false;
                    if (!allZero && !all255) break;
                }

                if (allZero)
                {
                    lookupHeaderTable[i] = 128;
                }
                else if (all255)
                {
                    lookupHeaderTable[i] = 129;
                }
                else
                {
                    lookupHeaderTable[i] = (byte)storedPlanes;
                    Buffer.BlockCopy(source, sliceStart, stored, storedPlanes * 128, 128);
                    storedPlanes++;
                }
            }

            ms.WriteInt32BE(((lookupHeaderTable.Length + storedPlanes * 128) / 128) - 1);
            ms.WriteBytes(lookupHeaderTable);
            if (storedPlanes > 0)
            {
                byte[] planes = new byte[storedPlanes * 128];
                Buffer.BlockCopy(stored, 0, planes, 0, planes.Length);
                ms.WriteBytes(planes);
            }
        }

        // ==========================================
        // DYNAMIC NBT WRITER
        // ==========================================

        private static byte GetTagType(object val)
        {
            if (val == null) return 0;
            if (val is sbyte) return 1;
            if (val is byte) return 1;
            if (val is short) return 2;
            if (val is int) return 3;
            if (val is long) return 4;
            if (val is float) return 5;
            if (val is double) return 6;
            if (val is byte[]) return 7;
            if (val is string) return 8;
            if (val is List<object>) return 9;
            if (val is Dictionary<string, object>) return 10;
            if (val is int[]) return 11;
            if (val is long[]) return 12;
            throw new Exception("Unsupported type for NBT serialization: " + val.GetType());
        }

        private static void WriteTagPayload(DumbStream ms, object val)
        {
            if (val is sbyte) ms.WriteByte((byte)(sbyte)val);
            else if (val is byte) ms.WriteByte((byte)val);
            else if (val is short) ms.WriteUInt16BE((ushort)(short)val);
            else if (val is int) ms.WriteInt32BE((int)val);
            else if (val is long) ms.WriteInt64BE((long)val);
            else if (val is float)
            {
                byte[] bytes = BitConverter.GetBytes((float)val);
                if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
                ms.WriteBytes(bytes);
            }
            else if (val is double)
            {
                byte[] bytes = BitConverter.GetBytes((double)val);
                if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
                ms.WriteBytes(bytes);
            }
            else if (val is byte[])
            {
                byte[] barr = (byte[])val;
                ms.WriteInt32BE(barr.Length);
                ms.WriteBytes(barr);
            }
            else if (val is string)
            {
                byte[] bytes = Encoding.UTF8.GetBytes((string)val);
                ms.WriteUInt16BE((ushort)bytes.Length);
                ms.WriteBytes(bytes);
            }
            else if (val is List<object>)
            {
                List<object> list = (List<object>)val;
                byte targetType = 10;
                if (list.Count > 0)
                {
                    targetType = GetTagType(list[0]);
                }
                ms.WriteByte(targetType);
                ms.WriteInt32BE(list.Count);
                foreach (var item in list)
                {
                    WriteTagPayload(ms, item);
                }
            }
            else if (val is Dictionary<string, object>)
            {
                foreach (var pair in (Dictionary<string, object>)val)
                {
                    byte t = GetTagType(pair.Value);
                    if (t == 0) continue;
                    ms.WriteByte(t);
                    byte[] nameBytes = Encoding.UTF8.GetBytes(pair.Key);
                    ms.WriteUInt16BE((ushort)nameBytes.Length);
                    ms.WriteBytes(nameBytes);
                    WriteTagPayload(ms, pair.Value);
                }
                ms.WriteByte(0);
            }
            else if (val is int[])
            {
                int[] iarr = (int[])val;
                ms.WriteInt32BE(iarr.Length);
                foreach (int item in iarr) ms.WriteInt32BE(item);
            }
            else if (val is long[])
            {
                long[] larr = (long[])val;
                ms.WriteInt32BE(larr.Length);
                foreach (long item in larr) ms.WriteInt64BE(item);
            }
        }

        private static void WriteNbtTagToStream(DumbStream ms, string tagName, object tagVal)
        {
            byte type = GetTagType(tagVal);
            ms.WriteByte(type);
            byte[] nameBytes = Encoding.UTF8.GetBytes(tagName);
            ms.WriteUInt16BE((ushort)nameBytes.Length);
            ms.WriteBytes(nameBytes);
            WriteTagPayload(ms, tagVal);
        }

        // ==========================================
        // COMPILER LOGIC
        // ==========================================

        private static int GetAsInt(Dictionary<string, object> dict, string key, int defaultValue)
        {
            object val;
            if (dict.TryGetValue(key, out val) && val != null)
            {
                return Convert.ToInt32(val);
            }
            return defaultValue;
        }

        private static long GetAsLong(Dictionary<string, object> dict, string key, long defaultValue)
        {
            object val;
            if (dict.TryGetValue(key, out val) && val != null)
            {
                return Convert.ToInt64(val);
            }
            return defaultValue;
        }

        /// <summary>Returns the array stored under 'key', zero padded / cut to exactly 'length' bytes.</summary>
        private static byte[] GetSizedByteArray(Dictionary<string, object> dict, string key, int length)
        {
            object val;
            byte[] arr = dict.TryGetValue(key, out val) ? val as byte[] : null;
            if (arr == null) return new byte[length];
            if (arr.Length == length) return arr;
            byte[] fixedArr = new byte[length];
            Buffer.BlockCopy(arr, 0, fixedArr, 0, Math.Min(arr.Length, length));
            return fixedArr;
        }

        private static Dictionary<string, object> FindLevel(Dictionary<string, object> rootNbt)
        {
            object levelObj;
            if (rootNbt.TryGetValue("Level", out levelObj) && levelObj is Dictionary<string, object>)
            {
                return (Dictionary<string, object>)levelObj;
            }
            return rootNbt;
        }

        /// <summary>Compiles a parsed console NBT chunk (Level.Blocks, SkyLight, ...) into a raw, uncompressed chunk.</summary>
        public static byte[] CompileToAquatic(Dictionary<string, object> rootNbt)
        {
            Dictionary<string, object> level = FindLevel(rootNbt);

            int xPos = GetAsInt(level, "xPos", 0);
            int zPos = GetAsInt(level, "zPos", 0);
            long lastUpdate = GetAsLong(level, "LastUpdate", 0L);
            long inhabitedTime = GetAsLong(level, "InhabitedTime", 0L);

            object blocksObj;
            byte[] blocksRaw = level.TryGetValue("Blocks", out blocksObj) ? blocksObj as byte[] : null;
            if (blocksRaw == null || blocksRaw.Length != BLOCKS_BYTES)
                throw new InvalidDataException("Level.Blocks must be a byte array of " + BLOCKS_BYTES + " bytes (found " +
                                               (blocksRaw == null ? "none" : blocksRaw.Length.ToString()) + ").");

            byte[] skyLight = GetSizedByteArray(level, "SkyLight", LIGHT_BYTES);
            byte[] blockLight = GetSizedByteArray(level, "BlockLight", LIGHT_BYTES);
            byte[] heightMap = GetSizedByteArray(level, "HeightMap", 256);
            byte[] biomes = GetSizedByteArray(level, "Biomes", 256);
            int terrainPop = GetAsInt(level, "TerrainPopulatedFlags", 0);

            ushort[] blocks = BytesToUShortArray(blocksRaw);

            ushort[] liquid = null;
            object liquidObj;
            if (WriteLiquidLayer && level.TryGetValue("Liquid", out liquidObj))
            {
                byte[] liquidRaw = liquidObj as byte[];
                if (liquidRaw != null && liquidRaw.Length == BLOCKS_BYTES && liquidRaw.Any(b => b != 0)) liquid = BytesToUShortArray(liquidRaw);
            }

            DumbStream ms = new DumbStream();
            ms.WriteUInt16BE(CHUNK_VERSION);
            ms.WriteInt32BE(xPos);
            ms.WriteInt32BE(zPos);
            ms.WriteInt64BE(lastUpdate);
            ms.WriteInt64BE(inhabitedTime);

            int totalPayloadBlocksUsed = 0;
            int[] sectionOffsets = new int[16];
            byte[] sectionSizes = new byte[16];

            ushort[] subBlocks = new ushort[64], subLiquid = new ushort[64], palette = new ushort[64];
            int[] blockLoc = new int[64];
            int[] subGridHeaders = new int[64];

            for (int k = 0; k < 16; k++)
            {
                int relativeSectionStart = totalPayloadBlocksUsed * 256;
                sectionOffsets[k] = totalPayloadBlocksUsed;

                ms.Position = BLOCK_DATA_START + relativeSectionStart + 128;

                int payloadByteSize = 0;
                bool needsWrite = false, anyHeader = false;
                Array.Clear(subGridHeaders, 0, 64);
                int subGridIdx = 0;

                // Cube order: x (outer), z, y (inner) - identical to the decompiler's table order.
                for (int i = 0; i < 4; i++)
                {
                    for (int j = 0; j < 4; j++)
                    {
                        for (int n = 0; n < 4; n++)
                        {
                            int gridOffset = ToIndex(4 * i, 4 * n + 16 * k, 4 * j);
                            ReadGridU16(blocks, gridOffset, subBlocks);

                            // cube with liquid: mode 15 = 64 block tiles + 64 liquid tiles, no palette
                            if (liquid != null)
                            {
                                ReadGridU16(liquid, gridOffset, subLiquid);
                                bool anyLiquid = false;
                                for (int q = 0; q < 64; q++) if (subLiquid[q] != 0) { anyLiquid = true; break; }
                                if (anyLiquid)
                                {
                                    int fullOffset = payloadByteSize / 4;
                                    for (int q = 0; q < 64; q++) ms.WriteUInt16LE(subBlocks[q]);
                                    for (int q = 0; q < 64; q++) ms.WriteUInt16LE(subLiquid[q]);
                                    subGridHeaders[subGridIdx] = (fullOffset & 4095) | (15 << 12);
                                    subGridIdx++;
                                    payloadByteSize += V12_GRID_SIZES[15];
                                    needsWrite = true;
                                    continue;
                                }
                            }

                            // palette in order of first appearance (at most 64 entries: a short linear search)
                            int c = 0;
                            for (int idx = 0; idx < 64; idx++)
                            {
                                ushort bVal = subBlocks[idx];
                                int valIdx = 0;
                                while (valIdx < c && palette[valIdx] != bVal) valIdx++;
                                if (valIdx == c) palette[c++] = bVal;
                                blockLoc[idx] = valIdx;
                            }

                            // Empty cube: table entry 0 (decoder mode 0 -> all zero).
                            // Uniform cube of one tile: only stored in the table when UseUniformCubeHeaders is set.
                            // (A tile whose second byte has a high nibble cannot live in the table: that nibble is the cube mode.)
                            if (c == 1 && (palette[0] == 0 || (UseUniformCubeHeaders && (palette[0] >> 8) < 0x10)))
                            {
                                subGridHeaders[subGridIdx] = palette[0];
                                if (palette[0] != 0) anyHeader = true;
                                subGridIdx++;
                                continue;
                            }

                            int formatType = (c <= 2) ? 2 : (c <= 4) ? 4 : (c <= 8) ? 6 : (c <= 16) ? 8 : 14;

                            int payloadOffsetVal = payloadByteSize / 4;
                            WriteGridPayload(ms, formatType, palette, c, blockLoc);
                            subGridHeaders[subGridIdx] = (payloadOffsetVal & 4095) | (formatType << 12);
                            subGridIdx++;
                            payloadByteSize += V12_GRID_SIZES[formatType];
                            needsWrite = true;
                        }
                    }
                }

                if (needsWrite || anyHeader)
                {
                    int savedEndPos = ms.Position;
                    ms.Position = BLOCK_DATA_START + relativeSectionStart;
                    for (int h = 0; h < 64; h++)
                    {
                        ms.WriteUInt16LE((ushort)subGridHeaders[h]);
                    }
                    ms.Position = savedEndPos;
                    int blockAllocSize = (128 + payloadByteSize + 255) / 256;
                    sectionSizes[k] = (byte)blockAllocSize;
                    totalPayloadBlocksUsed += blockAllocSize;
                }
                else
                {
                    sectionSizes[k] = 0;
                }
            }

            int globalPackedHeaderSize = totalPayloadBlocksUsed * 256;

            ms.Position = OFFSETS_POS;
            for (int idx = 0; idx < 16; idx++) ms.WriteUInt16LE((ushort)sectionOffsets[idx]);
            ms.Position = TOTAL_POS;                                   // 24 bit big endian, as the decompiler reads it
            ms.WriteByte((byte)((globalPackedHeaderSize >> 16) & 0xFF));
            ms.WriteByte((byte)((globalPackedHeaderSize >> 8) & 0xFF));
            ms.WriteByte((byte)(globalPackedHeaderSize & 0xFF));
            ms.Position = SIZES_POS;
            for (int idx = 0; idx < 16; idx++) ms.WriteByte(sectionSizes[idx]);

            ms.Position = BLOCK_DATA_START + globalPackedHeaderSize;
            byte[] skyPlanes = LightColumnsToPlanes(skyLight), blockPlanes = LightColumnsToPlanes(blockLight);
            WriteLightSection(ms, skyPlanes, 0);
            WriteLightSection(ms, skyPlanes, 16384);
            WriteLightSection(ms, blockPlanes, 0);
            WriteLightSection(ms, blockPlanes, 16384);
            ms.WriteBytes(heightMap);
            ms.WriteUInt16BE((ushort)terrainPop);
            ms.WriteBytes(biomes);

            ms.WriteByte(10);
            ms.WriteUInt16BE(0);

            string[] listNames = { "Entities", "TileEntities", "TileTicks" };
            foreach (var listName in listNames)
            {
                object rawList;
                if (level.TryGetValue(listName, out rawList) && rawList is List<object>)
                {
                    WriteNbtTagToStream(ms, listName, rawList);
                }
                else
                {
                    ms.WriteByte(9);
                    byte[] nameBytes = Encoding.UTF8.GetBytes(listName);
                    ms.WriteUInt16BE((ushort)nameBytes.Length);
                    ms.WriteBytes(nameBytes);
                    ms.WriteByte((byte)(listName != "TileTicks" ? 1 : 10));
                    ms.WriteInt32BE(0);
                }
            }
            ms.WriteByte(0);

            return ms.GetBuffer();
        }

        // ==========================================
        // DYNAMIC PATTERN INJECTION MODIFICATION
        // ==========================================

        private static int FindPattern(byte[] input, byte[] target, int start)
        {
            int last = input.Length - target.Length;
            byte first = target[0];
            for (int i = start; i <= last; i++)
            {
                i = Array.IndexOf(input, first, i, last - i + 1);
                if (i < 0) return -1;
                int j = 1;
                while (j < target.Length && input[i + j] == target[j]) j++;
                if (j == target.Length) return i;
            }
            return -1;
        }

        private static byte[] ReplacePattern(byte[] input, byte[] target, byte[] replacement)
        {
            if (input == null || target == null || replacement == null || target.Length == 0 || input.Length < target.Length)
                return input;

            int hit = FindPattern(input, target, 0);
            if (hit < 0) return input;

            using (MemoryStream output = new MemoryStream(input.Length + 64))
            {
                int pos = 0;
                while (hit >= 0)
                {
                    output.Write(input, pos, hit - pos);
                    output.Write(replacement, 0, replacement.Length);
                    pos = hit + target.Length;
                    hit = FindPattern(input, target, pos);
                }
                output.Write(input, pos, input.Length - pos);
                return output.ToArray();
            }
        }

        /// <summary>When true the template fix-up patterns (light, biomes, timestamps) are applied. Disable for byte exact round trips.</summary>
        public static bool ApplyTemplatePatterns = true;

        private static byte[] ApplyPatterns(byte[] compiledPayload, bool lightPattern = true, bool biomePattern = true)
        {
            if (!ApplyTemplatePatterns) return compiledPayload;
            // Pattern 1 turns "no light at all" into full sky light. It is only for chunks that still carry the
            // template's light; a chunk with calculated light may really be dark (Nether, The End).
            byte[] modified = lightPattern ? ReplacePattern(compiledPayload, TargetPattern1, ReplacementPattern1) : compiledPayload;
            // Pattern 2 is a fix-up for the template's biomes; a chunk with its own biomes may really be all forest.
            if (biomePattern) modified = ReplacePattern(modified, TargetPattern2, ReplacementPattern2);
            modified = ReplacePattern(modified, TargetPattern4, ReplacementPattern4);
            return modified;
        }

        // ==========================================
        // RLE ENCODER
        // ==========================================

        /// <summary>The console's run length coding (see ConsoleRle.Encode - identical output to the old list based code).</summary>
        public static byte[] RleEncodeHtmlLogic(byte[] inputBytes)
        {
            return ConsoleRle.Encode(inputBytes);
        }

        /// <summary>Console NBT (Level.Blocks etc.) -> patched raw chunk, before RLE. Useful for tests.</summary>
        public static byte[] CompileNbtToRaw(Dictionary<string, object> rootNbt)
        {
            return ApplyPatterns(CompileToAquatic(rootNbt));
        }

        /// <summary>Console NBT -> patched raw chunk (before RLE) for a chunk whose light was calculated or not.</summary>
        public static byte[] CompileNbtToRaw(Dictionary<string, object> rootNbt, bool lightIsCalculated, bool biomesAreConverted = false)
        {
            return ApplyPatterns(CompileToAquatic(rootNbt), !lightIsCalculated, !biomesAreConverted);
        }

        /// <summary>Console NBT (parsed) -> final RLE compressed chunk.</summary>
        public static byte[] CompileNbt(Dictionary<string, object> rootNbt)
        {
            return RleEncodeHtmlLogic(CompileNbtToRaw(rootNbt));
        }

        /// <summary>Same, for a chunk whose SkyLight / BlockLight were calculated (the template light fix-up is skipped).</summary>
        public static byte[] CompileNbt(Dictionary<string, object> rootNbt, bool lightIsCalculated)
        {
            return RleEncodeHtmlLogic(ApplyPatterns(CompileToAquatic(rootNbt), !lightIsCalculated));
        }

        /// <summary>Console NBT (bytes) -> final RLE compressed chunk.</summary>
        public static byte[] CompilePayload(byte[] inputBytes)
        {
            NBTReader reader = new NBTReader(inputBytes);
            return CompileNbt(reader.Parse());
        }

        // ==========================================
        // EXECUTION PIPELINE
        // ==========================================

        public static int ChunkNumber(int chunkX, int chunkZ)
        {
            return (chunkX & 31) + ((chunkZ & 31) * 32);
        }

        public static void BatchCompileFolder(string inputFolder, string outputFolder)
        {
            if (!Directory.Exists(inputFolder))
            {
                Console.WriteLine("[!] Error: Input folder does not exist: " + inputFolder);
                return;
            }

            Directory.CreateDirectory(outputFolder);
            int compiledCount = 0;

            var files = Directory.GetFiles(inputFolder, "*.*")
                .Where(file => file.EndsWith(".nbt", StringComparison.OrdinalIgnoreCase) ||
                               file.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (!files.Any())
            {
                Console.WriteLine("[!] No .nbt or .dat files found in " + inputFolder);
                return;
            }

            Console.WriteLine("[*] Found " + files.Count + " files to compile...");

            foreach (var filePath in files)
            {
                string fileName = Path.GetFileName(filePath);
                try
                {
                    byte[] fileBytes = File.ReadAllBytes(filePath);
                    NBTReader reader = new NBTReader(fileBytes);
                    Dictionary<string, object> rootNbt = reader.Parse();

                    Dictionary<string, object> level = FindLevel(rootNbt);
                    int chunkNumber = ChunkNumber(GetAsInt(level, "xPos", 0), GetAsInt(level, "zPos", 0));

                    byte[] finalRleBytes = CompileNbt(rootNbt);

                    string outFileName = "chunk_" + chunkNumber + ".nbt";
                    File.WriteAllBytes(Path.Combine(outputFolder, outFileName), finalRleBytes);

                    Console.WriteLine("[+] Compiled: " + fileName + " -> " + outFileName + " (" + finalRleBytes.Length + " bytes)");
                    compiledCount++;
                }
                catch (Exception e)
                {
                    Console.WriteLine("[!] Failed compiling '" + fileName + "': " + e.Message);
                }
            }

            Console.WriteLine("\n[+] Batch compilation complete. Compiled " + compiledCount + " chunk(s).");
        }
    }
}
