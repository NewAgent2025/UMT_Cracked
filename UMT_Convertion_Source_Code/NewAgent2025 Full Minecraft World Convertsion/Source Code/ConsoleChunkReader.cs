using System;
using System.Collections.Generic;
using System.IO;

namespace ConsoleNbtConverter
{
    /// <summary>
    /// Decodes a raw console chunk (platform compression and RLE already removed) of any version into the
    /// same AquaticChunk the Aquatic decompiler produces:
    ///   version 12 / 13   Aquatic chunks            -> AquaticChunkDecompiler
    ///   version 8 - 11    compressed tile storage   (8 bit block ids + data nibbles, two 128 high halves)
    ///   first byte 0x0A   NBT chunks of the first game versions
    /// </summary>
    public static class ConsoleChunkReader
    {
        public static int VersionOf(byte[] raw)
        {
            if (raw == null || raw.Length < 2) return -1;
            if (raw[0] == 10) return 0;                 // NBT
            return BE.U16(raw, 0);
        }

        public static AquaticChunk Parse(byte[] raw)
        {
            int version = VersionOf(raw);
            if (version < 0) throw new InvalidDataException("empty chunk");
            if (version == 0) return ParseNbt(raw);
            if (version == 12) return AquaticChunkDecompiler.Parse(raw);
            if (version == 13)
            {
                // version 13 = version 12 with one extra u16 behind the version number
                byte[] v12 = new byte[raw.Length - 2];
                v12[0] = 0; v12[1] = 12;
                Buffer.BlockCopy(raw, 4, v12, 2, raw.Length - 4);
                AquaticChunk chunk = AquaticChunkDecompiler.Parse(v12);
                chunk.Version = 13;
                return chunk;
            }
            if (version >= 8 && version <= 11) return ParseTileStorage(raw, version);
            throw new InvalidDataException("unsupported chunk version " + version);
        }

        // ------------------------------------------------------------------
        //  Versions 8 - 11
        // ------------------------------------------------------------------

        private class Reader
        {
            public readonly byte[] B;
            public int P;
            public Reader(byte[] b, int p) { B = b; P = p; }
            public void Need(int n) { if (n < 0 || P + n > B.Length) throw new InvalidDataException("chunk data ends early at offset " + P); }
            public int I32() { Need(4); int v = (int)BE.U32(B, P); P += 4; return v; }
            public long I64() { Need(8); long v = BE.I64(B, P); P += 8; return v; }
            public int U16() { Need(2); int v = BE.U16(B, P); P += 2; return v; }
            public byte[] Bytes(int n) { Need(n); byte[] s = new byte[n]; Buffer.BlockCopy(B, P, s, 0, n); P += n; return s; }
        }

        /// <summary>
        /// One 128 high half of the block ids: 512 cubes of 4x4x4 tiles. 1024 bytes of little endian cube entries
        /// (cube = x/4 * 128 + z/4 * 32 + y/4), then the cube data. Entry: bits 0-1 format (0/1/2 = 1/2/4 bit palette,
        /// 3 = 64 plain bytes), entry &amp; 7 == 7 = the whole cube is the id in bits 8-15, bits 2-15 = data offset / 2.
        /// </summary>
        private static void ReadTileHalf(byte[] storage, byte[] ids, int yBase)
        {
            if (storage.Length == 0) return;
            if (storage.Length < 1024) throw new InvalidDataException("block storage shorter than its index");
            for (int cube = 0; cube < 512; cube++)
            {
                int entry = storage[cube * 2] | storage[cube * 2 + 1] << 8;
                int x0 = ((cube >> 7) & 3) * 4, z0 = ((cube >> 5) & 3) * 4, y0 = (cube & 31) * 4 + yBase;
                int format = entry & 3;
                int offset = 1024 + ((entry >> 2) & 0x3FFF) * 2;

                bool single = (entry & 7) == 7;
                int singleId = (entry >> 8) & 0xFF;
                if (single && singleId == 0) continue;

                int bits = 0, paletteSize = 0;
                if (!single)
                {
                    if (format == 3) { if (offset + 64 > storage.Length) throw new InvalidDataException("cube data out of range"); }
                    else
                    {
                        bits = 1 << format; paletteSize = 1 << bits;
                        if (offset + paletteSize + 8 * bits > storage.Length) throw new InvalidDataException("cube data out of range");
                    }
                }

                for (int t = 0; t < 64; t++)
                {
                    int id;
                    if (single) id = singleId;
                    else if (format == 3) id = storage[offset + t];
                    else
                    {
                        int bit = t * bits;
                        int index = (storage[offset + paletteSize + (bit >> 3)] >> (bit & 7)) & (paletteSize - 1);
                        id = storage[offset + index];
                    }
                    if (id == 0) continue;
                    int x = x0 + ((t >> 4) & 3), z = z0 + ((t >> 2) & 3), y = y0 + (t & 3);
                    ids[(x * 16 + z) * 256 + y] = (byte)id;
                }
            }
        }

        /// <summary>Sparse nibble storage of one half: 128 plane indices, then the stored planes (128 bytes each).</summary>
        private static void ReadPlanes(Reader r, byte[] planes, int offset, bool fullIsFifteen)
        {
            int count = r.I32();
            if (count < 0 || count > 128) throw new InvalidDataException("invalid nibble storage size " + count);
            byte[] g = r.Bytes((count + 1) * 128);
            for (int y = 0; y < 128; y++)
            {
                int t = g[y];
                if (t == 128) continue;
                if (t == 129) { if (fullIsFifteen) for (int q = 0; q < 128; q++) planes[offset + y * 128 + q] = 255; continue; }
                int src = (t + 1) * 128;
                if (src + 128 > g.Length) throw new InvalidDataException("nibble plane index out of range");
                Buffer.BlockCopy(g, src, planes, offset + y * 128, 128);
            }
        }

        private static AquaticChunk ParseTileStorage(byte[] raw, int version)
        {
            Reader r = new Reader(raw, 2);
            AquaticChunk c = new AquaticChunk { Version = version };
            c.X = r.I32();
            c.Z = r.I32();
            c.LastUpdate = r.I64();
            if (version > 8) c.InhabitedTime = r.I64();

            byte[] ids = new byte[65536];
            ReadTileHalf(r.Bytes(CheckSize(r.I32())), ids, 0);
            ReadTileHalf(r.Bytes(CheckSize(r.I32())), ids, 128);

            byte[] dataPlanes = new byte[32768], skyPlanes = new byte[32768], blockPlanes = new byte[32768];
            ReadPlanes(r, dataPlanes, 0, true);
            ReadPlanes(r, dataPlanes, 16384, true);
            ReadPlanes(r, skyPlanes, 0, true);
            ReadPlanes(r, skyPlanes, 16384, true);
            ReadPlanes(r, blockPlanes, 0, true);
            ReadPlanes(r, blockPlanes, 16384, true);

            byte[] data = AquaticChunkCompiler.LightPlanesToColumns(dataPlanes);
            c.SkyLight = AquaticChunkCompiler.LightPlanesToColumns(skyPlanes);
            c.BlockLight = AquaticChunkCompiler.LightPlanesToColumns(blockPlanes);

            c.Blocks = new byte[131072];
            c.Submerged = new byte[131072];
            for (int xz = 0; xz < 256; xz++)
                for (int y = 0; y < 256; y++)
                {
                    int id = ids[xz * 256 + y];
                    if (id == 0) continue;
                    int n = xz * 128 + (y & 127);
                    int nibble = (data[(y >> 7) * 16384 + (n >> 1)] >> ((n & 1) * 4)) & 15;
                    int value = id << 4 | nibble;
                    int o = (xz * 256 + y) * 2;
                    c.Blocks[o] = (byte)value;
                    c.Blocks[o + 1] = (byte)(value >> 8);
                }

            c.HeightMap = r.Bytes(256);
            c.TerrainPopulatedFlags = r.U16();
            c.Biomes = r.Bytes(256);
            ReadTail(r, c);
            return c;
        }

        private static int CheckSize(int size)
        {
            if (size < 0 || size > 1024 + 65536 * 2) throw new InvalidDataException("invalid block storage size " + size);
            return size;
        }

        private static void ReadTail(Reader r, AquaticChunk c)
        {
            int rest = r.B.Length - r.P;
            if (rest <= 0 || r.B[r.P] != 10) { c.TailNote = "no NBT tail"; return; }
            try
            {
                byte[] tail = new byte[rest];
                Buffer.BlockCopy(r.B, r.P, tail, 0, rest);
                c.TailNbt = new NBTReader(tail).Parse();
            }
            catch (Exception e) { c.TailNote = "NBT tail unreadable: " + e.Message; }
        }

        // ------------------------------------------------------------------
        //  NBT chunks (first game versions): Level { Blocks, Data, SkyLight, BlockLight, HeightMap, ... }
        // ------------------------------------------------------------------

        private static AquaticChunk ParseNbt(byte[] raw)
        {
            Dictionary<string, object> root = new NBTReader(raw).Parse();
            Dictionary<string, object> level = N.Comp(root, "Level") ?? root;
            byte[] blocks = N.Get(level, "Blocks") as byte[];
            if (blocks == null || blocks.Length < 256 || blocks.Length % 256 != 0)
                throw new InvalidDataException("NBT chunk without a Blocks array");
            int height = Math.Min(256, blocks.Length / 256);
            byte[] data = N.Get(level, "Data") as byte[];
            byte[] sky = N.Get(level, "SkyLight") as byte[];
            byte[] light = N.Get(level, "BlockLight") as byte[];

            AquaticChunk c = new AquaticChunk { Version = 0 };
            c.X = N.Int(level, "xPos", 0);
            c.Z = N.Int(level, "zPos", 0);
            c.LastUpdate = N.Long(level, "LastUpdate", 0);
            c.InhabitedTime = N.Long(level, "InhabitedTime", 0);
            c.Blocks = new byte[131072];
            c.Submerged = new byte[131072];
            c.SkyLight = new byte[32768];
            c.BlockLight = new byte[32768];
            for (int i = 16384; i < 32768; i++) c.SkyLight[i] = 255;        // open sky above the old world height

            for (int xz = 0; xz < 256; xz++)
                for (int y = 0; y < height; y++)
                {
                    // 128 high: (x * 16 + z) * 128 + y.  256 high: the same for each half, upper half behind the lower one.
                    int src = xz * 128 + (y & 127) + (y >> 7) * 32768;
                    int id = blocks[src];
                    int n = xz * 128 + (y & 127), half = (y >> 7) * 16384;
                    SetNibble(c.SkyLight, half, n, Nibble(sky, src, 15));
                    SetNibble(c.BlockLight, half, n, Nibble(light, src, 0));
                    if (id == 0) continue;
                    int value = id << 4 | Nibble(data, src, 0);
                    int o = (xz * 256 + y) * 2;
                    c.Blocks[o] = (byte)value;
                    c.Blocks[o + 1] = (byte)(value >> 8);
                }

            byte[] hm = N.Get(level, "HeightMap") as byte[];
            c.HeightMap = new byte[256];
            if (hm != null) Buffer.BlockCopy(hm, 0, c.HeightMap, 0, Math.Min(256, hm.Length));
            byte[] biomes = N.Get(level, "Biomes") as byte[];
            c.Biomes = new byte[256];
            if (biomes != null) Buffer.BlockCopy(biomes, 0, c.Biomes, 0, Math.Min(256, biomes.Length));
            else for (int i = 0; i < 256; i++) c.Biomes[i] = 1;
            c.TerrainPopulatedFlags = N.Int(level, "TerrainPopulatedFlags", N.Int(level, "TerrainPopulated", 1) != 0 ? 2046 : 0);

            Dictionary<string, object> tail = N.NewCompound();
            foreach (string key in new[] { "Entities", "TileEntities", "TileTicks" })
                if (N.List(level, key) != null) tail[key] = N.List(level, key);
            c.TailNbt = tail;
            return c;
        }

        private static int Nibble(byte[] array, int index, int missing)
        {
            if (array == null || (index >> 1) >= array.Length) return missing;
            return (array[index >> 1] >> ((index & 1) * 4)) & 15;
        }

        private static void SetNibble(byte[] array, int offset, int index, int value)
        {
            int i = offset + (index >> 1), shift = (index & 1) * 4;
            array[i] = (byte)((array[i] & ~(15 << shift)) | (value & 15) << shift);
        }
    }
}
