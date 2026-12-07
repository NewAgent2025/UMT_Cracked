using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ConsoleNbtConverter
{
    /// <summary>Everything the decompiler recovers from one Aquatic (version 12) chunk.</summary>
    public class AquaticChunk
    {
        public int Version;
        public int X;
        public int Z;
        public long LastUpdate;
        public long InhabitedTime;
        public byte[] Blocks;                 // 131072 bytes, 2 per tile, index = ((x * 16 + z) * 256 + y) * 2
        public byte[] Submerged;              // 131072 bytes, liquid layer (water of waterlogged blocks); filled by the odd cube modes 3/5/7/9/15
        public byte[] SkyLight;               // 32768 bytes
        public byte[] BlockLight;             // 32768 bytes
        public byte[] HeightMap;              // 256 bytes
        public int TerrainPopulatedFlags;
        public byte[] Biomes;                 // 256 bytes
        public int DataGroupCount;
        public Dictionary<string, object> TailNbt;   // root compound of the trailing NBT (Entities, TileEntities, TileTicks), or null
        public string TailNote;                       // why TailNbt is null / what was found
    }

    /// <summary>
    /// C# port of the HTML "Aquatic Chunk Decompiler". Every check and every cube mode of the
    /// HTML version is kept; AquaticChunkCompiler writes exactly what this class reads.
    /// </summary>
    public static class AquaticChunkDecompiler
    {
        public const int SupportedVersion = 12;
        private const int HeaderSize = 26;
        private const int BlocksSize = 131072;

        // [light array index, offset] per light group
        private static readonly int[][] LightMap = { new[] { 0, 0 }, new[] { 0, 16384 }, new[] { 1, 0 }, new[] { 1, 16384 } };

        // ------------------------------------------------------------------
        //  Bounds checked big endian reader (throws on truncation instead of returning garbage)
        // ------------------------------------------------------------------
        private class Reader
        {
            public readonly byte[] B;
            public int P;

            public Reader(byte[] buf) { B = buf; }
            public int Length { get { return B.Length; } }

            public void Seek(int p)
            {
                if (p < 0 || p > B.Length) throw new InvalidDataException("Seek out of range: " + p);
                P = p;
            }

            public void Need(int n)
            {
                if (n < 0 || P + n > B.Length)
                    throw new InvalidDataException("Unexpected end of data at offset " + P + " (need " + n + ", have " + (B.Length - P) + ")");
            }

            public int U8() { Need(1); return B[P++]; }
            public int U16() { int hi = U8(); return (hi << 8) | U8(); }
            public int I32() { int a = U8(), b = U8(), c = U8(), d = U8(); return (a << 24) | (b << 16) | (c << 8) | d; }
            public long I64() { long hi = I32(); long lo = (uint)I32(); return (hi << 32) | lo; }

            public byte[] Bytes(int n)
            {
                Need(n);
                byte[] s = new byte[n];
                Buffer.BlockCopy(B, P, s, 0, n);
                P += n;
                return s;
            }
        }

        // ------------------------------------------------------------------
        //  Public API
        // ------------------------------------------------------------------

        /// <summary>
        /// Reads a chunk file. Files written by AquaticChunkCompiler are RLE compressed; the HTML tool works on
        /// data that is already RLE-decoded. Both are accepted: raw is tried first, then RLE-decoded.
        /// </summary>
        public static AquaticChunk ParseAuto(byte[] fileBytes)
        {
            Exception rawError = null;
            try
            {
                return Parse(fileBytes);
            }
            catch (Exception ex)
            {
                rawError = ex;
            }

            try
            {
                return Parse(RleDecode(fileBytes));
            }
            catch (Exception)
            {
                throw rawError; // the error of the first attempt is the more useful one
            }
        }

        /// <summary>Decompiles an already RLE-decoded chunk (this is what the HTML tool expects).</summary>
        public static AquaticChunk Parse(byte[] bytes)
        {
            Reader r = new Reader(bytes);
            AquaticChunk c = new AquaticChunk();

            c.Version = r.U16();
            if (c.Version != SupportedVersion)
                throw new InvalidDataException("Unsupported chunk version " + c.Version + " (this decompiler only handles version " + SupportedVersion + ")");
            c.X = r.I32();
            c.Z = r.I32();
            c.LastUpdate = r.I64();
            c.InhabitedTime = r.I64();
            r.Seek(HeaderSize);

            c.Blocks = new byte[BlocksSize];
            c.Submerged = new byte[BlocksSize];
            ReadBlocks(r, c.Blocks, c.Submerged);
            ReadLight(r, c);
            c.HeightMap = r.Bytes(256);
            c.TerrainPopulatedFlags = r.U16();
            c.Biomes = r.Bytes(256);
            ReadTail(r, c);
            return c;
        }

        /// <summary>LCE run length decoding: 255,n(&lt;3) = n+1 x 255; 255,n,v = n+1 x v; anything else is literal.</summary>
        public static byte[] RleDecode(byte[] input)
        {
            List<byte> output = new List<byte>(input.Length * 2);
            int i = 0;
            while (i < input.Length)
            {
                byte b = input[i++];
                if (b != 255) { output.Add(b); continue; }

                if (i >= input.Length) throw new InvalidDataException("RLE stream ends after a marker byte.");
                int count = input[i++];
                if (count < 3)
                {
                    for (int n = 0; n <= count; n++) output.Add(255);
                }
                else
                {
                    if (i >= input.Length) throw new InvalidDataException("RLE stream ends inside a run.");
                    byte value = input[i++];
                    for (int n = 0; n <= count; n++) output.Add(value);
                }
            }
            return output.ToArray();
        }

        /// <summary>Builds a Level compound from a decompiled chunk so it can be handed straight back to AquaticChunkCompiler.</summary>
        public static Dictionary<string, object> ToLevelNbt(AquaticChunk c)
        {
            var level = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            level["xPos"] = c.X;
            level["zPos"] = c.Z;
            level["LastUpdate"] = c.LastUpdate;
            level["InhabitedTime"] = c.InhabitedTime;
            level["Blocks"] = c.Blocks;
            if (c.Submerged != null && c.Submerged.Any(b => b != 0)) level["Liquid"] = c.Submerged;
            level["SkyLight"] = c.SkyLight;
            level["BlockLight"] = c.BlockLight;
            level["HeightMap"] = c.HeightMap;
            level["TerrainPopulatedFlags"] = (short)c.TerrainPopulatedFlags;
            level["Biomes"] = c.Biomes;
            if (c.TailNbt != null)
            {
                foreach (var kv in c.TailNbt) level[kv.Key] = kv.Value;
            }
            var root = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            root["Level"] = level;
            return root;
        }

        /// <summary>Text summary equal to the "Chunk Metadata" panel of the HTML tool.</summary>
        public static string Describe(AquaticChunk c)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Version: " + c.Version);
            sb.AppendLine("Chunk X: " + c.X);
            sb.AppendLine("Chunk Z: " + c.Z);
            sb.AppendLine("LastUpdate: " + c.LastUpdate);
            sb.AppendLine("InhabitedTime: " + c.InhabitedTime);
            sb.AppendLine("Terrain Populated Flags: " + c.TerrainPopulatedFlags);
            sb.AppendLine("Data Group Count: " + c.DataGroupCount);
            sb.AppendLine("Tail: " + (c.TailNbt != null ? "compound with " + c.TailNbt.Count + " tag(s): " + string.Join(", ", c.TailNbt.Keys) : c.TailNote));
            return sb.ToString();
        }

        /// <summary>Decompiles every chunk file in a folder: writes &lt;name&gt;_blocks.bin (raw Blocks array, like the HTML download) and &lt;name&gt;_info.txt.</summary>
        public static void BatchDecompileFolder(string inputFolder, string outputFolder)
        {
            if (!Directory.Exists(inputFolder))
            {
                Console.WriteLine("[!] Error: Input folder does not exist: " + inputFolder);
                return;
            }
            Directory.CreateDirectory(outputFolder);

            var files = Directory.GetFiles(inputFolder, "*.nbt").Concat(Directory.GetFiles(inputFolder, "*.dat")).ToList();
            if (files.Count == 0)
            {
                Console.WriteLine("[!] No .nbt or .dat chunk files found in " + inputFolder);
                return;
            }

            int ok = 0;
            foreach (string path in files)
            {
                string baseName = Path.GetFileNameWithoutExtension(path);
                try
                {
                    AquaticChunk chunk = ParseAuto(File.ReadAllBytes(path));
                    File.WriteAllBytes(Path.Combine(outputFolder, baseName + "_blocks.bin"), chunk.Blocks);
                    File.WriteAllBytes(Path.Combine(outputFolder, baseName + "_skylight.bin"), chunk.SkyLight);
                    File.WriteAllBytes(Path.Combine(outputFolder, baseName + "_blocklight.bin"), chunk.BlockLight);
                    File.WriteAllBytes(Path.Combine(outputFolder, baseName + "_heightmap.bin"), chunk.HeightMap);
                    if (chunk.Submerged.Any(b => b != 0))
                        File.WriteAllBytes(Path.Combine(outputFolder, baseName + "_liquid.bin"), chunk.Submerged);
                    File.WriteAllText(Path.Combine(outputFolder, baseName + "_info.txt"), Describe(chunk));
                    Console.WriteLine("[+] Decompiled: " + Path.GetFileName(path) + " (chunk " + chunk.X + ", " + chunk.Z + ")");
                    ok++;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[!] Failed decompiling '" + Path.GetFileName(path) + "': " + ex.Message);
                }
            }
            Console.WriteLine("\n[+] Decompiled " + ok + " of " + files.Count + " chunk(s).");
        }

        // ------------------------------------------------------------------
        //  Sections (port of readBlocks / readSection / decodeCube)
        // ------------------------------------------------------------------

        private static void ReadBlocks(Reader r, byte[] blocks, byte[] sub)
        {
            // u16 total size / 256 | 16 x u16 section start / 256 (stored low byte first) | 16 x u8 section size / 256
            int total = (r.U8() << 16) | (r.U8() << 8);
            int[] starts = new int[16];
            for (int i = 0; i < 16; i++) { int lo = r.U8(), hi = r.U8(); starts[i] = (lo | hi << 8) << 8; }
            byte[] sizes = r.Bytes(16);   // per section size in 256 byte units; 0 = empty (all air) section
            if (total == 0) return;

            int dataStart = r.P;
            if (dataStart + total > r.Length)
                throw new InvalidDataException("Block data (" + total + " bytes) runs past the end of the chunk");

            // Chunks written by this tool (and normally by the game) store the sections one after the other. The
            // start table is used when it is consistent; otherwise the sections are read in order.
            bool useStarts = true;
            int expected = 0, accounted = 0;
            for (int i = 0; i < 16; i++)
            {
                int size = sizes[i] << 8;
                if (size == 0) continue;
                if (size < 128) throw new InvalidDataException("Invalid section size " + size + " (section " + i + ")");
                if (starts[i] + size > total) useStarts = false;
                accounted += size;
                expected += size;
            }
            if (accounted > total)
                throw new InvalidDataException("Invalid section sizes: " + accounted + " bytes of sections in " + total + " bytes of block data");

            int next = 0;
            for (int i = 0; i < 16; i++)
            {
                int size = sizes[i] << 8;
                if (size == 0) continue;
                int start = useStarts ? starts[i] : next;
                next = start + size;
                r.Seek(dataStart + start);
                byte[] table = r.Bytes(128);
                byte[] data = r.Bytes(size - 128);
                ReadSection(blocks, table, data, i, sub);
            }
            r.Seek(dataStart + total);
        }

        private static void ReadSection(byte[] blocks, byte[] table, byte[] data, int sec, byte[] sub)
        {
            int n = 0;
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 4; j++)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        int b = table[n], b2 = table[n + 1];
                        int hi = (b2 & 15) << 10, mode = b2 >> 4;
                        int dst = sec * 32 + k * 8 + j * 2048 + i * 32768;

                        if (mode == 0 || mode == 1)
                        {
                            // The whole cube is one tile and the table entry IS that tile (13 bits: block ids up to 511).
                            // Entries that start with 1 are therefore not a layout of their own but a cube of one
                            // Update Aquatic block (id 256 and up). The HTML tool fills the cube with the low byte only,
                            // which is only right for air.
                            byte[] cube = new byte[128];
                            for (int q = 0; q < 128; q += 2) { cube[q] = (byte)b; cube[q + 1] = (byte)b2; }
                            WriteCube(blocks, dst, cube, 0);
                        }
                        else
                        {
                            int start = b * 4 + hi;
                            int len = EncodedSize(mode);
                            if (start + len > data.Length)
                                throw new InvalidDataException("Cube data out of range (section " + sec + ", offset " + start + ", length " + len + ")");
                            byte[] cube = new byte[len];
                            Buffer.BlockCopy(data, start, cube, 0, len);
                            DecodeCube(blocks, dst, cube, sub, mode);
                        }
                        n += 2;
                    }
                }
            }
        }

        private static int EncodedSize(int mode)
        {
            switch (mode)
            {
                case 2: return 12;
                case 3: return 20;
                case 4: return 24;
                case 5: return 40;
                case 6: return 40;
                case 7: return 64;
                case 8: return 64;
                case 9: return 96;
                case 14: return 128;
                case 15: return 256;
                default: throw new InvalidDataException("Unknown cube encoding mode " + mode);
            }
        }

        // Layout is chosen by MODE (not length). The odd modes 3, 5, 7 and 9 are the 1-/2-/3-/4-bit layouts followed
        // by a second set of bit planes (8 / 16 / 24 / 32 bytes): the liquid ("submerged") layer, which uses the
        // same palette as the block layer.
        private static void DecodeCube(byte[] blocks, int dst, byte[] d, byte[] sub, int mode)
        {
            if (mode == 15)
            {
                WriteCube(blocks, dst, d, 0);
                WriteCube(sub, dst, d, 128);
                return;
            }
            if (mode == 14)
            {
                WriteCube(blocks, dst, d, 0);
                return;
            }

            int planes;
            switch (mode)
            {
                case 2: planes = 1; break;
                case 3: planes = 1; break;
                case 4: planes = 2; break;
                case 5: planes = 2; break;
                case 6: planes = 3; break;
                case 7: planes = 3; break;
                case 8: planes = 4; break;
                case 9: planes = 4; break;
                default: throw new InvalidDataException("Unsupported cube mode " + mode);
            }

            int baseOffset = 2 << planes;   // palette bytes: 4, 8, 16, 32
            WriteCube(blocks, dst, DecodePlanes(d, baseOffset, planes), 0);
            if ((mode & 1) != 0 && d.Length >= baseOffset + planes * 16)
                WriteCube(sub, dst, DecodePlanes(d, baseOffset + planes * 8, planes), 0);
        }

        /// <summary>Expands 'planes' bit planes (8 bytes each, starting at planeOffset) into 64 tiles through the palette at the start of the cube.</summary>
        private static byte[] DecodePlanes(byte[] d, int planeOffset, int planes)
        {
            byte[] outCube = new byte[128];
            int o = 0;
            for (int l = 0; l < 8; l++)
            {
                int[] bytes = new int[planes];
                for (int p = 0; p < planes; p++) bytes[p] = d[planeOffset + l + p * 8];
                for (int m = 0; m < 8; m++)
                {
                    int v = 0;
                    for (int p = 0; p < planes; p++)
                    {
                        if ((bytes[p] & 128) != 0) v |= 1 << p;
                        bytes[p] = (bytes[p] << 1) & 0xFF;
                    }
                    outCube[o++] = d[v * 2];
                    outCube[o++] = d[v * 2 + 1];
                }
            }
            return outCube;
        }

        private static void WriteCube(byte[] target, int dst, byte[] src, int srcOffset)
        {
            if (src.Length - srcOffset < 128) throw new InvalidDataException("Cube shorter than 128 bytes");
            int n = srcOffset;
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 4; j++)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        int p = i * 8192 + j * 512 + k * 2 + dst;
                        target[p] = src[n++];
                        target[p + 1] = src[n++];
                    }
                }
            }
        }

        // ------------------------------------------------------------------
        //  Light, tail
        // ------------------------------------------------------------------

        private static void ReadLight(Reader r, AquaticChunk c)
        {
            byte[][] groups = new byte[4][];
            for (int i = 0; i < 4; i++)
            {
                int n = r.I32();
                if (n < 0 || n > 128) throw new InvalidDataException("Invalid light group size " + n + " at offset " + (r.P - 4));
                groups[i] = r.Bytes((n + 1) * 128);
            }
            c.DataGroupCount = groups[0].Length + groups[1].Length;

            byte[][] output = { new byte[32768], new byte[32768] };
            for (int i = 0; i < output[1].Length; i++) output[1][i] = 255;

            for (int j = 0; j < 4; j++)
            {
                byte[] g = groups[j];
                int arrayIndex = LightMap[j][0], off = LightMap[j][1];
                for (int k = 0; k < 128; k++)
                {
                    int t = g[k], dst = k * 128 + off;
                    if (t == 128 || t == 129)
                    {
                        byte fill = (byte)(t == 128 ? 0 : 255);
                        for (int q = 0; q < 128; q++) output[arrayIndex][dst + q] = fill;
                    }
                    else
                    {
                        int src = (t + 1) * 128;
                        if (src + 128 > g.Length) throw new InvalidDataException("Light index " + t + " out of range");
                        Buffer.BlockCopy(g, src, output[arrayIndex], dst, 128);
                    }
                }
            }
            // the file stores light layer by layer; Level.SkyLight / Level.BlockLight are column ordered like Level.Blocks
            c.SkyLight = AquaticChunkCompiler.LightPlanesToColumns(output[0]);
            c.BlockLight = AquaticChunkCompiler.LightPlanesToColumns(output[1]);
        }

        private static void ReadTail(Reader r, AquaticChunk c)
        {
            int rest = r.Length - r.P;
            if (rest <= 0) { c.TailNote = "Empty (no trailing data)"; return; }
            if (r.B[r.P] != 10) { c.TailNote = "Empty TagNodeCompound (" + rest + " trailing bytes)"; return; }
            try
            {
                c.TailNbt = new NBTReader(Slice(r.B, r.P, rest)).Parse();
                c.TailNote = "NBT compound";
            }
            catch (Exception e)
            {
                c.TailNote = "TagNodeCompound (unparsed, " + rest + " bytes): " + e.Message;
            }
        }

        private static byte[] Slice(byte[] src, int offset, int count)
        {
            byte[] s = new byte[count];
            Buffer.BlockCopy(src, offset, s, 0, count);
            return s;
        }
    }
}
