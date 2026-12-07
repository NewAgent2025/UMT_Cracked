using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace ConsoleNbtConverter
{
    /// <summary>
    /// One chunk of a console region file after the platform compression (LZX / deflate / zlib) has been removed.
    /// "Stream" is what all three consoles share: the RLE coded chunk (or the plain chunk when the RLE flag is off).
    /// </summary>
    public class RegionChunk
    {
        public int Index;              // 0 - 1023 = (x &amp; 31) + (z &amp; 31) * 32
        public bool Rle = true;        // bit 31 of the size word
        public bool NewSave = true;    // bit 30 of the size word (set by the Aquatic versions)
        public int DecSize;            // size of the chunk after RLE decoding
        public byte[] Stream;
        public uint Timestamp;
        public string Note;            // set by the reader when something about the stored chunk is unusual

        /// <summary>The plain chunk (RLE removed).</summary>
        public byte[] GetRaw()
        {
            return Rle ? ConsoleRle.Decode(Stream, 0, Stream.Length, DecSize) : Stream;
        }

        /// <summary>A copy with the same payload but a different slot index (used when re-tiling regions).</summary>
        public RegionChunk WithIndex(int index)
        {
            return new RegionChunk { Index = index, Rle = Rle, NewSave = NewSave, DecSize = DecSize, Stream = Stream, Timestamp = Timestamp, Note = Note };
        }
    }

    /// <summary>One chunk together with its absolute chunk coordinate and dimension - the form used while re-tiling.</summary>
    public class PlacedChunk
    {
        public int Dimension;      // 0 overworld, -1 nether, 1 the end
        public int ChunkX, ChunkZ; // absolute chunk coordinates (not region-local)
        public RegionChunk Chunk;
    }

    /// <summary>
    /// Console .mcr region files.
    ///   0x0000  1024 x u32: (sector offset &lt;&lt; 8) | sector count
    ///   0x1000  1024 x u32: time stamps
    ///   0x2000  chunks, each starting on a 4096 byte sector:
    ///             u32  flags (bit 31 RLE, bit 30 new save) | compressed size
    ///             u32  size of the decoded chunk
    ///             u32  size of the RLE stream                       (PS3 only)
    ///             compressed RLE stream: LZX (Xbox 360), raw deflate (PS3), zlib (Wii U)
    /// </summary>
    public static class ConsoleRegion
    {
        public const int Sector = 4096;
        private const uint SizeMask = 0x0FFFFFFF;

        public static int HeaderSize(ConsolePlatform p) { return p == ConsolePlatform.PS3 ? 12 : 8; }

        /// <summary>Little endian region files belong to the 4th generation consoles (Xbox One); the rest are big endian.</summary>
        private static bool IsLittle(ConsolePlatform p) { return Platforms.IsLittleEndian(p); }

        private struct Slot { public int Index, Offset, Sectors; }

        private static List<Slot> ReadTable(byte[] mcr, bool little)
        {
            List<Slot> slots = new List<Slot>();
            if (mcr == null || mcr.Length < Sector) return slots;
            for (int i = 0; i < 1024; i++)
            {
                uint entry = EB.U32(mcr, i * 4, little);
                int offset = (int)(entry >> 8), sectors = (int)(entry & 0xFF);
                if (offset == 0 || sectors == 0) continue;
                if ((long)offset * Sector + 8 > mcr.Length) continue;
                slots.Add(new Slot { Index = i, Offset = offset, Sectors = sectors });
            }
            return slots;
        }

        public static int CountChunks(byte[] mcr, ConsolePlatform platform) { return ReadTable(mcr, IsLittle(platform)).Count; }

        /// <summary>Removes the platform compression of one stored chunk. Returns null for an empty slot.</summary>
        private static RegionChunk DecodeSlot(byte[] mcr, Slot slot, ConsolePlatform platform, bool hasTimestamps)
        {
            bool little = IsLittle(platform);
            int pos = slot.Offset * Sector;
            int header = HeaderSize(platform);
            if (pos + header > mcr.Length) return null;

            uint word = EB.U32(mcr, pos, little);
            int compSize = (int)(word & SizeMask);
            int decSize = (int)EB.U32(mcr, pos + 4, little);
            if (compSize == 0 || decSize <= 0) return null;
            if (pos + header + compSize > mcr.Length)
                throw new InvalidDataException("compressed data runs past the end of the region file");

            RegionChunk chunk = new RegionChunk
            {
                Index = slot.Index,
                Rle = (word & 0x80000000u) != 0,
                NewSave = (word & 0x40000000u) != 0,
                DecSize = decSize,
                Timestamp = hasTimestamps && mcr.Length >= 2 * Sector ? EB.U32(mcr, Sector + slot.Index * 4, little) : 0
            };

            int data = pos + header;
            switch (platform)
            {
                case ConsolePlatform.Xbox360:
                    if (!XboxLzx.LooksLikeLzx(mcr, data, compSize))
                        throw new InvalidDataException("the data is not Xbox 360 LZX");
                    // the LZX data unpacks to the RLE stream; that is never much larger than the decoded chunk
                    chunk.Stream = XboxLzx.Decompress(mcr, data, compSize, (int)Math.Min((long)decSize * 2 + 4096, 64 << 20));
                    break;
                case ConsolePlatform.PS3:
                    chunk.Stream = Zlib.InflateRaw(mcr, data, compSize, (int)Math.Min(EB.U32(mcr, pos + 8, little), 8u << 20));
                    break;
                default:
                    // Wii U and Xbox One both store each chunk as a zlib stream.
                    chunk.Stream = Zlib.Decompress(mcr, data, compSize, Math.Min(decSize, 8 << 20));
                    break;
            }

            // The chunk is kept even when its size does not match its header (it is passed on as it is);
            // the caller is told so it can be reported.
            int len = chunk.Rle ? ConsoleRle.DecodedLength(chunk.Stream, 0, chunk.Stream.Length) : chunk.Stream.Length;
            if (len != decSize) chunk.Note = "unpacks to " + len + " bytes but its header says " + decSize + " (kept as it is)";
            if (chunk.Stream.Length == 0) return null;
            return chunk;
        }

        /// <summary>
        /// Which console wrote this region file, judged from its first chunks - without touching the native Xbox DLL.
        /// Null when the file has no chunk or nothing fits.
        /// </summary>
        public static ConsolePlatform? Detect(byte[] mcr)
        {
            int[] votes = new int[5];

            // Big endian pass: the 3rd generation. The table and chunk header words are big endian.
            foreach (Slot slot in ReadTable(mcr, false).Take(6))
            {
                int pos = slot.Offset * Sector;
                if (pos + 16 > mcr.Length) continue;
                uint word = BE.U32(mcr, pos);
                int compSize = (int)(word & SizeMask);
                int decSize = (int)BE.U32(mcr, pos + 4);
                if (compSize == 0 || decSize <= 0) continue;

                // Wii U: a zlib header directly behind the 8 byte chunk header
                if (pos + 8 + compSize <= mcr.Length && Zlib.LooksLikeZlib(mcr, pos + 8))
                {
                    try
                    {
                        byte[] s = Zlib.Decompress(mcr, pos + 8, compSize, decSize);
                        if (s.Length > 0 && (ConsoleRle.DecodedLength(s, 0, s.Length) == decSize || s.Length == decSize)) { votes[(int)ConsolePlatform.WiiU]++; continue; }
                    }
                    catch (Exception) { }
                }
                // PS3: a third header word (size of the RLE stream) and raw deflate behind it
                uint rleSize = BE.U32(mcr, pos + 8);
                if (rleSize > 0 && rleSize <= (uint)decSize && pos + 12 + compSize <= mcr.Length)
                {
                    try
                    {
                        byte[] s = Zlib.InflateRaw(mcr, pos + 12, compSize, (int)rleSize);
                        if (s.Length == rleSize) { votes[(int)ConsolePlatform.PS3]++; continue; }
                    }
                    catch (Exception) { }
                }
                if (pos + 8 + compSize <= mcr.Length && XboxLzx.LooksLikeLzx(mcr, pos + 8, compSize)) votes[(int)ConsolePlatform.Xbox360]++;
            }

            // Little endian pass: Xbox One. Same zlib chunks as the Wii U, but the table and the chunk header
            // words are little endian (and the save is a savegame.mcs, never a split save).
            foreach (Slot slot in ReadTable(mcr, true).Take(6))
            {
                int pos = slot.Offset * Sector;
                if (pos + 16 > mcr.Length) continue;
                uint word = LE.U32(mcr, pos);
                int compSize = (int)(word & SizeMask);
                int decSize = (int)LE.U32(mcr, pos + 4);
                if (compSize == 0 || decSize <= 0) continue;
                if (pos + 8 + compSize <= mcr.Length && Zlib.LooksLikeZlib(mcr, pos + 8))
                {
                    try
                    {
                        byte[] s = Zlib.Decompress(mcr, pos + 8, compSize, decSize);
                        if (s.Length > 0 && (ConsoleRle.DecodedLength(s, 0, s.Length) == decSize || s.Length == decSize)) votes[(int)ConsolePlatform.XboxOne]++;
                    }
                    catch (Exception) { }
                }
            }

            int best = 0;
            for (int p = 1; p <= 4; p++) if (votes[p] > votes[best]) best = p;
            return best == 0 ? (ConsolePlatform?)null : (ConsolePlatform)best;
        }

        /// <summary>Reads every chunk of a region file. Chunks that cannot be decoded are reported through 'warn' and left out.</summary>
        public static List<RegionChunk> Read(byte[] mcr, ConsolePlatform platform, Action<string> warn)
        {
            List<Slot> slots = ReadTable(mcr, IsLittle(platform));
            if (slots.Count == 0) return new List<RegionChunk>();

            // Files written by older tools start their chunks in sector 1: then there is no time stamp table.
            bool hasTimestamps = slots.All(s => s.Offset >= 2);

            RegionChunk[] result = new RegionChunk[slots.Count];
            string[] errors = new string[slots.Count];
            Parallel.For(0, slots.Count, i =>
            {
                try { result[i] = DecodeSlot(mcr, slots[i], platform, hasTimestamps); }
                catch (InvalidOperationException) { throw; }               // missing DLL: stop, do not skip every chunk
                catch (Exception ex) { errors[i] = ex.Message; }
            });

            if (warn != null)
                for (int i = 0; i < errors.Length; i++)
                {
                    if (errors[i] != null) warn("chunk " + slots[i].Index + ": " + errors[i]);
                    else if (result[i] != null && result[i].Note != null) warn("chunk " + slots[i].Index + " " + result[i].Note);
                }
            return result.Where(c => c != null).ToList();
        }

        /// <summary>The stored form of one chunk: header + platform compressed stream.</summary>
        public static byte[] EncodeChunk(RegionChunk chunk, ConsolePlatform platform)
        {
            byte[] stream = chunk.Stream;
            byte[] compressed;
            switch (platform)
            {
                case ConsolePlatform.Xbox360: compressed = XboxLzx.Compress(stream, 0, stream.Length); break;
                case ConsolePlatform.PS3: compressed = Zlib.DeflateRaw(stream, 0, stream.Length); break;
                default: compressed = Zlib.Compress(stream, 0, stream.Length); break;   // Wii U and Xbox One
            }

            bool little = IsLittle(platform);
            int header = HeaderSize(platform);
            byte[] stored = new byte[header + compressed.Length];
            uint word = (uint)compressed.Length;
            if (chunk.Rle) word |= 0x80000000u;
            if (chunk.NewSave) word |= 0x40000000u;
            EB.Put32(stored, 0, word, little);
            EB.Put32(stored, 4, (uint)chunk.DecSize, little);
            if (platform == ConsolePlatform.PS3) EB.Put32(stored, 8, (uint)stream.Length, little);
            Buffer.BlockCopy(compressed, 0, stored, header, compressed.Length);
            return stored;
        }

        /// <summary>Builds a region file for 'platform'. Chunks too large for a region slot (255 sectors) are reported and left out.</summary>
        public static byte[] Write(IList<RegionChunk> chunks, ConsolePlatform platform, Action<string> warn)
        {
            byte[][] stored = new byte[chunks.Count][];
            string[] errors = new string[chunks.Count];
            Parallel.For(0, chunks.Count, i =>
            {
                try { stored[i] = EncodeChunk(chunks[i], platform); }
                catch (InvalidOperationException) { throw; }               // missing DLL: stop, do not skip every chunk
                catch (Exception ex) { errors[i] = ex.Message; }
            });

            int[] order = Enumerable.Range(0, chunks.Count).OrderBy(i => chunks[i].Index).ToArray();
            int totalSectors = 2;
            int[] offsets = new int[chunks.Count], sectors = new int[chunks.Count];
            HashSet<int> used = new HashSet<int>();
            foreach (int i in order)
            {
                if (stored[i] == null) { if (warn != null) warn("chunk " + chunks[i].Index + ": " + errors[i]); continue; }
                int need = (stored[i].Length + Sector - 1) / Sector;
                if (need > 255) { if (warn != null) warn("chunk " + chunks[i].Index + " is too large for a region file (" + stored[i].Length + " bytes), left out"); stored[i] = null; continue; }
                if (chunks[i].Index < 0 || chunks[i].Index > 1023 || !used.Add(chunks[i].Index)) { stored[i] = null; continue; }
                offsets[i] = totalSectors;
                sectors[i] = need;
                totalSectors += need;
            }

            bool little = IsLittle(platform);
            byte[] mcr = new byte[totalSectors * Sector];
            foreach (int i in order)
            {
                if (stored[i] == null) continue;
                EB.Put32(mcr, chunks[i].Index * 4, (uint)(offsets[i] << 8 | sectors[i]), little);
                EB.Put32(mcr, Sector + chunks[i].Index * 4, chunks[i].Timestamp, little);
                Buffer.BlockCopy(stored[i], 0, mcr, offsets[i] * Sector, stored[i].Length);
            }
            return mcr;
        }

        // ------------------------------------------------------------------
        //  Region tiling (how many chunks wide a region file is)
        // ------------------------------------------------------------------

        /// <summary>
        /// How many chunks a region file spans along each axis. The 3rd-generation consoles (and Java) use
        /// 32 x 32 chunk regions; the 4th generation (Xbox One, and the other "new gen" consoles) use 16 x 16
        /// "tiny" regions. A chunk's region is floor(chunkCoord / scale); its slot in the 1024-entry table is
        /// always localX + localZ * 32.
        /// </summary>
        public static int RegionScale(ConsolePlatform p) { return Platforms.IsLittleEndian(p) ? 16 : 32; }

        /// <summary>Floor division (so negative chunk coordinates land in the right region, like the game's own math).</summary>
        public static int FloorDiv(int v, int n) { return v >= 0 ? v / n : (v - (n - 1)) / n; }

        /// <summary>
        /// Reads every chunk of a save's region files into absolute chunk coordinates. 'platform' removes each
        /// chunk's compression; 'scale' is how many chunks a region spans for that save (use RegionScale).
        /// </summary>
        public static List<PlacedChunk> ReadPlacedChunks(ConsoleSave save, ConsolePlatform platform, int scale, Action<string> warn)
        {
            List<PlacedChunk> placed = new List<PlacedChunk>();
            foreach (SaveEntry region in save.Regions().ToList())
            {
                int dim, rx, rz;
                if (!ParseName(region.Name, out dim, out rx, out rz)) continue;
                foreach (RegionChunk ch in Read(region.Data, platform, warn))
                    placed.Add(new PlacedChunk { Dimension = dim, ChunkX = rx * scale + (ch.Index & 31), ChunkZ = rz * scale + (ch.Index >> 5), Chunk = ch });
            }
            return placed;
        }

        /// <summary>
        /// Replaces the save's region files with ones built for 'platform' at 'scale' chunks per region,
        /// placing every chunk by its absolute coordinate. Chunk payloads are untouched; only which region file
        /// holds each chunk and its slot index change. Returns the number of region files written.
        /// </summary>
        public static int WritePlacedChunks(ConsoleSave save, IEnumerable<PlacedChunk> placed, ConsolePlatform platform, int scale, long timestamp, Action<string> warn)
        {
            save.Files.RemoveAll(f => f.Name.EndsWith(".mcr", StringComparison.OrdinalIgnoreCase));
            Dictionary<string, List<RegionChunk>> groups = new Dictionary<string, List<RegionChunk>>(StringComparer.OrdinalIgnoreCase);
            foreach (PlacedChunk pc in placed)
            {
                int trx = FloorDiv(pc.ChunkX, scale), trz = FloorDiv(pc.ChunkZ, scale);
                int lx = pc.ChunkX - trx * scale, lz = pc.ChunkZ - trz * scale;
                string name = MakeName(pc.Dimension, trx, trz);
                List<RegionChunk> list;
                if (!groups.TryGetValue(name, out list)) { list = new List<RegionChunk>(); groups[name] = list; }
                list.Add(pc.Chunk.WithIndex(lx + lz * 32));
            }
            foreach (KeyValuePair<string, List<RegionChunk>> kv in groups)
                save.Put(kv.Key, Write(kv.Value, platform, warn), timestamp);
            return groups.Count;
        }

        /// <summary>
        /// Re-tiles every region of 'save' from the way 'from' stores them to the way 'to' stores them, in place.
        /// When both consoles use the same region size (e.g. any two of the 3rd-generation consoles) this still
        /// re-groups by absolute coordinate, which leaves each chunk in the same region and slot - so the output
        /// is the same as a plain re-wrap. It matters when one side is the 4th generation (16-chunk regions) and
        /// the other is not (32-chunk regions): the chunks are then regrouped into the target's region grid.
        /// Returns the number of region files written.
        /// </summary>
        public static int Retile(ConsoleSave save, ConsolePlatform from, ConsolePlatform to, long timestamp, Action<string> warn)
        {
            List<PlacedChunk> placed = ReadPlacedChunks(save, from, RegionScale(from), warn);
            return WritePlacedChunks(save, placed, to, RegionScale(to), timestamp, warn);
        }

        /// <summary>Region position from a file name: "r.-1.0.mcr", "DIM-1r.0.0.mcr", "DIM1/r.0.-1.mcr".</summary>
        public static bool ParseName(string name, out int dimension, out int regionX, out int regionZ)
        {
            dimension = 0; regionX = 0; regionZ = 0;
            string n = (name ?? "").Replace('\\', '/');
            if (!n.EndsWith(".mcr", StringComparison.OrdinalIgnoreCase)) return false;
            n = n.Substring(0, n.Length - 4);

            int r = n.LastIndexOf("r.", StringComparison.OrdinalIgnoreCase);
            while (r > 0 && n[r - 1] != '/' && n[r - 1] != '1') r = n.LastIndexOf("r.", r - 1, StringComparison.OrdinalIgnoreCase);
            if (r < 0) return false;

            string prefix = n.Substring(0, r).Trim('/').ToUpperInvariant();
            string[] parts = n.Substring(r).Split('.');
            if (parts.Length != 3 || !int.TryParse(parts[1], out regionX) || !int.TryParse(parts[2], out regionZ)) return false;

            if (prefix.Length == 0) dimension = 0;
            else if (prefix.EndsWith("DIM-1")) dimension = -1;
            else if (prefix.EndsWith("DIM1")) dimension = 1;
            else return false;
            return true;
        }

        /// <summary>Name the console uses for a region file of a dimension.</summary>
        public static string MakeName(int dimension, int regionX, int regionZ)
        {
            string r = "r." + regionX + "." + regionZ + ".mcr";
            if (dimension == -1) return "DIM-1" + r;
            if (dimension == 1) return "DIM1/" + r;
            return r;
        }
    }
}
