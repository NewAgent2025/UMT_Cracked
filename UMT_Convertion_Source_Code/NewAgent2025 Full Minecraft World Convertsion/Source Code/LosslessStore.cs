using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ConsoleNbtConverter
{
    using D = Dictionary<string, object>;

    /// <summary>
    /// Lossless preservation of items and blocks that the target platform cannot represent.
    ///
    /// Rules (as requested):
    ///   * If the target (Console or Java) has no equivalent for an item/block, the original data is
    ///     stored in a hidden far-away chunk (separate from the GRF signs chunk).
    ///   * When converting back, the stored data is restored so the round-trip is lossless.
    ///   * Existing preserved entries are NEVER overwritten. Only missing keys are added.
    ///   * Works for items inside chests and other containers (slot + container position recorded).
    ///   * For blocks: stores name + numeric id + list of world positions.
    ///
    /// Storage layout (Java side, same idea as GrfSigns):
    ///   Chunk 1_000_001 / 1_000_000, sealed in bedrock, payload on signs as sequenced base64.
    ///   Header "LOSS1" so ordinary signs are never mistaken for store data.
    ///
    /// A plain copy is also written next to the world (lossless.nbt) for tools that look for a file.
    /// </summary>
    public static class LosslessStore
    {
        // Separate from GrfSigns (1000000/1000000) so the two never collide.
        public const int ChunkX = 1000001;
        public const int ChunkZ = 1000000;

        private const string Header = "LOSS1";
        private const int SeqDigits = 4;
        private const int LineChars = 900;
        private const int StandingSignId = 63;          // Java 1.12 standing sign

        private static readonly int RegionX = ChunkX >> 5;
        private static readonly int RegionZ = ChunkZ >> 5;

        public static string RegionFileName { get { return "r." + RegionX + "." + RegionZ + ".mca"; } }
        public const string SidecarFileName = "lossless.nbt";

        // ------------------------------------------------------------------
        //  Entry model
        // ------------------------------------------------------------------

        public sealed class Entry
        {
            /// <summary>"item" or "block".</summary>
            public string Kind;
            /// <summary>Original namespaced id (e.g. minecraft:netherite_sword).</summary>
            public string Id;
            /// <summary>For items: slot inside the container (-1 if unknown).</summary>
            public int Slot = -1;
            /// <summary>World / container position.</summary>
            public int X, Y, Z;
            /// <summary>Optional container block id (chest, trapped_chest, ... ) when the item lived in one.</summary>
            public string ContainerId;
            /// <summary>Full original NBT compound of the item or block-state (binary).</summary>
            public byte[] NbtBytes;
            /// <summary>For blocks: list of additional positions that shared the same unmapped block.</summary>
            public List<int[]> ExtraPositions;
        }

        // ------------------------------------------------------------------
        //  Encode / decode the sign lines (identical pattern to GrfSigns)
        // ------------------------------------------------------------------

        public static List<string> Encode(byte[] body)
        {
            if (body == null || body.Length == 0) return null;
            string payload = Header + "|" + body.Length + "|" + Convert.ToBase64String(body);
            List<string> lines = new List<string>();
            int seq = 0;
            for (int i = 0; i < payload.Length; i += LineChars)
            {
                string piece = payload.Substring(i, Math.Min(LineChars, payload.Length - i));
                lines.Add(seq.ToString("D" + SeqDigits) + piece);
                seq++;
            }
            return lines;
        }

        public static byte[] Decode(IEnumerable<string> rawLines)
        {
            if (rawLines == null) return null;
            SortedDictionary<int, string> ordered = new SortedDictionary<int, string>();
            foreach (string line in rawLines)
            {
                if (line == null || line.Length < SeqDigits) continue;
                int seq;
                if (!int.TryParse(line.Substring(0, SeqDigits), out seq)) continue;
                string piece = line.Substring(SeqDigits);
                if (!ordered.ContainsKey(seq)) ordered[seq] = piece;   // first copy wins – never overwrite
            }
            if (ordered.Count == 0) return null;

            StringBuilder sb = new StringBuilder();
            foreach (string piece in ordered.Values) sb.Append(piece);
            string payload = sb.ToString();

            if (!payload.StartsWith(Header + "|")) return null;
            int firstBar = Header.Length + 1;
            int secondBar = payload.IndexOf('|', firstBar);
            if (secondBar < 0) return null;
            int declaredLength;
            if (!int.TryParse(payload.Substring(firstBar, secondBar - firstBar), out declaredLength)) return null;
            string b64 = payload.Substring(secondBar + 1);
            try
            {
                byte[] body = Convert.FromBase64String(b64);
                if (declaredLength > 0 && body.Length != declaredLength) return null;
                return body;
            }
            catch (FormatException) { return null; }
        }

        // ------------------------------------------------------------------
        //  Serialise / deserialise the entry list as a single NBT compound
        // ------------------------------------------------------------------

        public static byte[] SerializeEntries(IList<Entry> entries)
        {
            if (entries == null || entries.Count == 0) return null;
            var list = new List<object>();
            foreach (var e in entries)
            {
                if (e == null || string.IsNullOrEmpty(e.Id) || e.NbtBytes == null) continue;
                var c = new D(StringComparer.OrdinalIgnoreCase);
                c["Kind"] = e.Kind ?? "item";
                c["Id"] = e.Id;
                c["Slot"] = e.Slot;
                c["X"] = e.X; c["Y"] = e.Y; c["Z"] = e.Z;
                if (!string.IsNullOrEmpty(e.ContainerId)) c["Container"] = e.ContainerId;
                c["Data"] = e.NbtBytes;
                if (e.ExtraPositions != null && e.ExtraPositions.Count > 0)
                {
                    var posList = new List<object>();
                    foreach (var p in e.ExtraPositions)
                    {
                        if (p == null || p.Length < 3) continue;
                        var pc = new D(StringComparer.OrdinalIgnoreCase);
                        pc["X"] = p[0]; pc["Y"] = p[1]; pc["Z"] = p[2];
                        posList.Add(pc);
                    }
                    if (posList.Count > 0) c["Positions"] = posList;
                }
                list.Add(c);
            }
            if (list.Count == 0) return null;
            var root = new D(StringComparer.OrdinalIgnoreCase);
            root["Version"] = 1;
            root["Entries"] = list;
            return NbtWriter.Write("", root);
        }

        public static List<Entry> DeserializeEntries(byte[] body)
        {
            var result = new List<Entry>();
            if (body == null || body.Length == 0) return result;
            try
            {
                D root = new NBTReader(body).Parse();
                var list = N.List(root, "Entries");
                if (list == null) return result;
                foreach (var o in list)
                {
                    var c = o as D;
                    if (c == null) continue;
                    var e = new Entry();
                    e.Kind = N.Str(c, "Kind") ?? "item";
                    e.Id = N.Str(c, "Id");
                    e.Slot = N.Int(c, "Slot", -1);
                    e.X = N.Int(c, "X", 0);
                    e.Y = N.Int(c, "Y", 0);
                    e.Z = N.Int(c, "Z", 0);
                    e.ContainerId = N.Str(c, "Container");
                    object dataObj;
                    if (c.TryGetValue("Data", out dataObj) && dataObj is byte[] bytes)
                        e.NbtBytes = bytes;
                    var posList = N.List(c, "Positions");
                    if (posList != null)
                    {
                        e.ExtraPositions = new List<int[]>();
                        foreach (var po in posList)
                        {
                            var pc = po as D;
                            if (pc == null) continue;
                            e.ExtraPositions.Add(new[] {
                                N.Int(pc, "X", 0),
                                N.Int(pc, "Y", 0),
                                N.Int(pc, "Z", 0)
                            });
                        }
                    }
                    if (!string.IsNullOrEmpty(e.Id) && e.NbtBytes != null)
                        result.Add(e);
                }
            }
            catch (Exception) { }
            return result;
        }

        // ------------------------------------------------------------------
        //  Merge rule: never overwrite existing keys
        // ------------------------------------------------------------------

        /// <summary>
        /// Key used to decide "already exists". Items are keyed by (containerX,Y,Z + slot + id);
        /// blocks by (id + first position). Existing entries win.
        /// </summary>
        private static string EntryKey(Entry e)
        {
            if (e == null) return "";
            if (string.Equals(e.Kind, "block", StringComparison.OrdinalIgnoreCase))
                return "b|" + (e.Id ?? "") + "|" + e.X + "," + e.Y + "," + e.Z;
            return "i|" + e.X + "," + e.Y + "," + e.Z + "|" + e.Slot + "|" + (e.Id ?? "");
        }

        /// <summary>
        /// Merge newEntries into existing. Existing keys are kept; only missing keys are added.
        /// Returns the combined list (or null if empty).
        /// </summary>
        public static List<Entry> MergeNeverOverwrite(IList<Entry> existing, IList<Entry> newEntries)
        {
            var map = new Dictionary<string, Entry>(StringComparer.Ordinal);
            if (existing != null)
                foreach (var e in existing)
                {
                    string k = EntryKey(e);
                    if (k.Length > 0 && !map.ContainsKey(k)) map[k] = e;
                }
            if (newEntries != null)
                foreach (var e in newEntries)
                {
                    string k = EntryKey(e);
                    if (k.Length > 0 && !map.ContainsKey(k)) map[k] = e;   // only add if absent
                }
            return map.Count > 0 ? map.Values.ToList() : null;
        }

        // ------------------------------------------------------------------
        //  Build the hidden Java chunk (identical sealing style to GrfSigns)
        // ------------------------------------------------------------------

        private static string JsonText(string s)
        {
            StringBuilder b = new StringBuilder("{\"text\":\"");
            foreach (char c in s)
            {
                if (c == '\\' || c == '"') b.Append('\\');
                b.Append(c);
            }
            b.Append("\"}");
            return b.ToString();
        }

        public static byte[] BuildRegionFile(byte[] body)
        {
            List<string> lines = Encode(body);
            if (lines == null) return null;

            byte[] blocks = new byte[4096];
            byte[] data = new byte[2048];
            Func<int, int, int, int> idx = (x, y, z) => y * 256 + z * 16 + x;

            List<D> tileEntities = new List<D>();
            int bx = ChunkX * 16 + 1, bz = ChunkZ * 16 + 1;
            int signCount = (lines.Count + 3) / 4;
            int cy = 0;
            for (int s = 0; s < signCount && cy + 2 < 16; s++)
            {
                for (int dx = 0; dx < 3; dx++)
                    for (int dz = 0; dz < 3; dz++)
                        blocks[idx(dx, cy, dz)] = 7;            // bedrock floor
                int signY = cy + 1;
                for (int dx = 0; dx < 3; dx++)
                    for (int dz = 0; dz < 3; dz++)
                        if (!(dx == 1 && dz == 1)) blocks[idx(dx, signY, dz)] = 7;
                blocks[idx(1, signY, 1)] = (byte)StandingSignId;

                D sign = new D();
                sign["id"] = "minecraft:sign";
                sign["x"] = bx; sign["y"] = signY; sign["z"] = bz;
                for (int l = 0; l < 4; l++)
                {
                    int li = s * 4 + l;
                    sign["Text" + (l + 1)] = JsonText(li < lines.Count ? lines[li] : "");
                }
                tileEntities.Add(sign);
                cy = signY + 1;
            }
            int lid = Math.Min(cy, 15);
            for (int dx = 0; dx < 3; dx++)
                for (int dz = 0; dz < 3; dz++)
                    blocks[idx(dx, lid, dz)] = 7;

            byte[] skyLight = new byte[2048];
            byte[] blockLight = new byte[2048];

            D section = new D();
            section["Y"] = (sbyte)0;
            section["Blocks"] = blocks;
            section["Data"] = data;
            section["BlockLight"] = blockLight;
            section["SkyLight"] = skyLight;

            int[] heightMap = new int[256];
            for (int i = 0; i < 256; i++) heightMap[i] = lid + 1;

            D level = new D();
            level["xPos"] = ChunkX;
            level["zPos"] = ChunkZ;
            level["TerrainPopulated"] = (sbyte)1;
            level["LightPopulated"] = (sbyte)1;
            level["InhabitedTime"] = 0L;
            level["LastUpdate"] = 0L;
            level["Biomes"] = new byte[256];
            level["HeightMap"] = heightMap;
            level["Sections"] = new List<object> { section };
            level["Entities"] = new List<object>();
            level["TileEntities"] = tileEntities.Cast<object>().ToList();

            D root = new D();
            root["DataVersion"] = ConsoleToJava.OldDataVersion;
            root["Level"] = level;

            byte[] nbt = NbtWriter.Write("", root);
            int index = (ChunkX & 31) + (ChunkZ & 31) * 32;
            Dictionary<int, byte[]> chunks = new Dictionary<int, byte[]> { { index, Zlib.Compress(nbt, 0, nbt.Length) } };
            return BuildRegionBytes(chunks, 0);
        }

        private static byte[] BuildRegionBytes(IDictionary<int, byte[]> chunks, uint timestamp)
        {
            const int Sector = 4096;
            byte[] header = new byte[2 * Sector];
            using (MemoryStream fs = new MemoryStream())
            {
                fs.Write(header, 0, header.Length);
                int sector = 2;
                byte[] padding = new byte[Sector];
                foreach (int index in new SortedSet<int>(chunks.Keys))
                {
                    byte[] d = chunks[index];
                    int length = d.Length + 5;
                    int sectors = (length + Sector - 1) / Sector;
                    if (sectors > 255) continue;
                    byte[] head = new byte[5];
                    BE.Put32(head, 0, (uint)(d.Length + 1));
                    head[4] = 2;
                    fs.Write(head, 0, 5);
                    fs.Write(d, 0, d.Length);
                    int pad = sectors * Sector - length;
                    if (pad > 0) fs.Write(padding, 0, pad);
                    BE.Put32(header, index * 4, (uint)(sector << 8 | sectors));
                    BE.Put32(header, Sector + index * 4, timestamp);
                    sector += sectors;
                }
                byte[] all = fs.ToArray();
                Buffer.BlockCopy(header, 0, all, 0, header.Length);
                return all;
            }
        }

        /// <summary>
        /// Writes the lossless store into the Java world (hidden chunk + optional sidecar).
        /// Existing store data is merged with the never-overwrite rule.
        /// </summary>
        public static bool WriteToWorld(string javaWorldFolder, IList<Entry> newEntries)
        {
            if (string.IsNullOrEmpty(javaWorldFolder) || newEntries == null || newEntries.Count == 0)
                return false;

            // Load whatever is already there so we never overwrite.
            List<Entry> existing = ReadEntriesFromWorld(javaWorldFolder);
            List<Entry> merged = MergeNeverOverwrite(existing, newEntries);
            if (merged == null || merged.Count == 0) return false;

            byte[] body = SerializeEntries(merged);
            if (body == null) return false;

            // Sidecar file (always written; tools can find it easily).
            try
            {
                File.WriteAllBytes(Path.Combine(javaWorldFolder, SidecarFileName), body);
            }
            catch (Exception) { }

            // Hidden signs chunk.
            byte[] region = BuildRegionFile(body);
            if (region == null) return false;
            string dir = Path.Combine(javaWorldFolder, "region");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, RegionFileName), region);
            return true;
        }

        // ------------------------------------------------------------------
        //  Read back
        // ------------------------------------------------------------------

        private static string PlainLine(object raw)
        {
            string s = raw as string;
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim();
            if (s.StartsWith("{\"text\":\"", StringComparison.Ordinal) && s.EndsWith("\"}", StringComparison.Ordinal))
            {
                s = s.Substring(9, s.Length - 11);
                s = s.Replace("\\\"", "\"").Replace("\\\\", "\\");
            }
            else if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"')
                s = s.Substring(1, s.Length - 2);
            return s;
        }

        private static void CollectSignLines(List<object> tileEntities, List<string> into)
        {
            if (tileEntities == null) return;
            foreach (var o in tileEntities)
            {
                var te = o as D;
                if (te == null) continue;
                string id = N.Str(te, "id") ?? "";
                if (id.IndexOf("sign", StringComparison.OrdinalIgnoreCase) < 0) continue;
                for (int i = 1; i <= 4; i++)
                {
                    object t;
                    if (te.TryGetValue("Text" + i, out t)) into.Add(PlainLine(t));
                    if (te.TryGetValue("text" + i, out t)) into.Add(PlainLine(t));
                }
                // 1.20+ front_text.messages
                object front;
                if (te.TryGetValue("front_text", out front) && front is D fd)
                {
                    var msgs = N.List(fd, "messages");
                    if (msgs != null)
                        foreach (var m in msgs) into.Add(PlainLine(m));
                }
            }
        }

        public static byte[] ReadBodyFromWorld(string javaWorldFolder, bool deepScan = false)
        {
            try
            {
                // Prefer the sidecar if present (fast path).
                string side = Path.Combine(javaWorldFolder, SidecarFileName);
                if (File.Exists(side))
                {
                    byte[] b = File.ReadAllBytes(side);
                    if (b != null && b.Length > 0) return b;
                }

                string regionDir = Path.Combine(javaWorldFolder, "region");
                if (!Directory.Exists(regionDir)) return null;

                List<string> lines = new List<string>();
                string own = Path.Combine(regionDir, RegionFileName);
                if (File.Exists(own)) ReadRegionSigns(own, lines);
                byte[] body = Decode(lines);
                if (body != null || !deepScan) return body;

                lines.Clear();
                foreach (string file in Directory.GetFiles(regionDir, "r.*.mca"))
                {
                    if (string.Equals(Path.GetFileName(file), RegionFileName, StringComparison.OrdinalIgnoreCase)) continue;
                    ReadRegionSigns(file, lines);
                }
                return Decode(lines);
            }
            catch (Exception) { return null; }
        }

        public static List<Entry> ReadEntriesFromWorld(string javaWorldFolder, bool deepScan = false)
        {
            return DeserializeEntries(ReadBodyFromWorld(javaWorldFolder, deepScan));
        }

        private static void ReadRegionSigns(string path, List<string> into)
        {
            byte[] d;
            try { d = File.ReadAllBytes(path); } catch (Exception) { return; }
            if (d.Length < 8192) return;
            for (int i = 0; i < 1024; i++)
            {
                uint entry = BE.U32(d, i * 4);
                if (entry == 0) continue;
                int off = (int)(entry >> 8) * 4096;
                if (off <= 0 || off + 5 > d.Length) continue;
                int length = (int)BE.U32(d, off);
                if (length <= 1 || off + 4 + length > d.Length) continue;
                try
                {
                    byte[] nbt = Zlib.Decompress(d, off + 5, length - 1, 0);
                    D root = new NBTReader(nbt).Parse();
                    D level = N.Comp(root, "Level") ?? root;
                    CollectSignLines(N.List(level, "TileEntities"), into);
                    CollectSignLines(N.List(level, "block_entities"), into);
                }
                catch (Exception) { }
            }
        }

        // ------------------------------------------------------------------
        //  Helpers used by the converters
        // ------------------------------------------------------------------

        /// <summary>
        /// Capture a full Java item compound that could not be represented on the console.
        /// The original NBT is kept so a later Console→Java pass can put it back.
        /// </summary>
        public static Entry CaptureItem(D javaItem, int containerX, int containerY, int containerZ, string containerId)
        {
            if (javaItem == null) return null;
            string id = N.Str(javaItem, "id");
            if (string.IsNullOrEmpty(id) || id.EndsWith(":air", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                byte[] bytes = NbtWriter.Write("", javaItem);
                if (bytes == null || bytes.Length == 0) return null;
                var e = new Entry();
                e.Kind = "item";
                e.Id = id;
                e.Slot = N.Int(javaItem, "Slot", N.Int(javaItem, "slot", -1));
                e.X = containerX; e.Y = containerY; e.Z = containerZ;
                e.ContainerId = containerId;
                e.NbtBytes = bytes;
                return e;
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Capture an unmapped block (name + one or more positions).
        /// </summary>
        public static Entry CaptureBlock(string blockId, int x, int y, int z, byte[] stateNbt = null)
        {
            if (string.IsNullOrEmpty(blockId)) return null;
            var e = new Entry();
            e.Kind = "block";
            e.Id = blockId;
            e.X = x; e.Y = y; e.Z = z;
            e.NbtBytes = stateNbt ?? Encoding.UTF8.GetBytes(blockId); // minimal payload
            return e;
        }
    }
}
