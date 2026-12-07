using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ConsoleNbtConverter
{
    using D = Dictionary<string, object>;

    /// <summary>
    /// Keeps a console save's requiredGameRules.grf alive across a console -> Java -> console round trip by hiding it
    /// inside the Java world itself, on signs, exactly as asked for:
    ///
    ///   * Console To Java writes the game rule file's bytes onto signs in a single, dedicated chunk placed very far
    ///     from spawn (chunk 1,000,000 / 1,000,000). With the void superflat generator the converter now writes,
    ///     nothing else is ever there, so no one stumbles on it. Every sign is sealed inside a solid bedrock box:
    ///     it cannot burn (there is no fire next to it) and it cannot be broken (it is buried and unreachable).
    ///   * Java To Console reads those signs back and rebuilds the exact same game rule file for the new console.
    ///
    /// The bytes are base64 text, split over as many sign lines as needed, each line tagged with a sequence number
    /// so the order can never be lost. The whole payload is marked with a version header so a normal sign is never
    /// mistaken for game rule data.
    ///
    /// A plain copy of requiredGameRules.grf is also written next to the Java world (see ConsoleToJava); the signs
    /// are the in-world carrier the request describes, the file is a convenience for tools that look for it directly.
    /// </summary>
    public static class GrfSigns
    {
        // The hidden chunk. Far enough out that it is never reached by hand; the surrounding world is void.
        public const int ChunkX = 1000000;
        public const int ChunkZ = 1000000;

        private const string Header = "GRF1";          // payload prefix: tells our reader these signs carry rule data
        private const int SeqDigits = 4;                // zero padded sequence number in front of every data line
        private const int LineChars = 900;              // base64 characters carried per sign line (after the number); large enough that a whole game rule file fits in one chunk section
        private const int StandingSignId = 63;          // Java 1.12 numeric id for a standing sign

        private static readonly int RegionX = ChunkX >> 5;
        private static readonly int RegionZ = ChunkZ >> 5;

        /// <summary>The Java region file name our hidden chunk lives in (overworld).</summary>
        public static string RegionFileName { get { return "r." + RegionX + "." + RegionZ + ".mca"; } }

        // ------------------------------------------------------------------
        //  Encode / decode the lines
        // ------------------------------------------------------------------

        /// <summary>The ordered sign lines that carry a game rule file, or null when there is nothing to store.</summary>
        public static List<string> Encode(byte[] grfBody)
        {
            if (grfBody == null || grfBody.Length == 0) return null;
            string payload = Header + "|" + grfBody.Length + "|" + Convert.ToBase64String(grfBody);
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

        /// <summary>Rebuilds a game rule file from sign lines gathered in any order, or null when they are not ours.</summary>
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
                if (!ordered.ContainsKey(seq)) ordered[seq] = piece;      // first copy of a sequence number wins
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
        //  Build the hidden chunk (Java 1.12 layout; newer versions upgrade it on load)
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

        /// <summary>A complete Java region file (bytes) holding only the hidden chunk, or null when there is nothing to store.</summary>
        public static byte[] BuildRegionFile(byte[] grfBody)
        {
            List<string> lines = Encode(grfBody);
            if (lines == null) return null;

            byte[] blocks = new byte[4096];       // one section, YZX order: y * 256 + z * 16 + x
            byte[] data = new byte[2048];
            Func<int, int, int, int> idx = (x, y, z) => y * 256 + z * 16 + x;

            // A 3 x 3 column of bedrock around x,z = 1,1. Signs sit at (1, y, 1) on a bedrock floor; every other cell
            // in the column is bedrock, so each sign is fully sealed in.
            List<D> tileEntities = new List<D>();
            int bx = ChunkX * 16 + 1, bz = ChunkZ * 16 + 1;     // world position of the sign column
            int signCount = (lines.Count + 3) / 4;              // four lines per sign
            int cy = 0;
            for (int s = 0; s < signCount && cy + 2 < 16; s++)
            {
                // bedrock floor slab for this sign
                for (int dx = 0; dx < 3; dx++)
                    for (int dz = 0; dz < 3; dz++)
                        blocks[idx(dx, cy, dz)] = 7;            // bedrock
                int signY = cy + 1;
                // bedrock ring around the sign at signY (leave the centre for the sign)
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
                cy = signY + 1;                                  // next sign one above, on its own bedrock floor
            }
            // bedrock lid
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
            root["DataVersion"] = ConsoleToJava.OldDataVersion;     // 1.12.2; newer versions upgrade it (signs included)
            root["Level"] = level;

            byte[] nbt = NbtWriter.Write("", root);
            int index = (ChunkX & 31) + (ChunkZ & 31) * 32;
            Dictionary<int, byte[]> chunks = new Dictionary<int, byte[]> { { index, Zlib.Compress(nbt, 0, nbt.Length) } };
            // JavaAnvil.WriteRegion writes straight to a path; we pack the same layout in memory.
            return BuildRegionBytes(chunks, 0);
        }

        /// <summary>Region file bytes for a set of chunks (same layout as JavaAnvil.WriteRegion).</summary>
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
                    head[4] = 2;                          // zlib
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

        /// <summary>Writes the hidden game rule chunk into the Java world's region folder. Does nothing when grfBody is null.</summary>
        public static bool WriteToWorld(string javaWorldFolder, byte[] grfBody)
        {
            byte[] region = BuildRegionFile(grfBody);
            if (region == null) return false;
            string dir = Path.Combine(javaWorldFolder, "region");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, RegionFileName), region);
            return true;
        }

        // ------------------------------------------------------------------
        //  Read the signs back
        // ------------------------------------------------------------------

        /// <summary>Strips {"text":"..."} (and simple quoted) wrappers a sign line may be stored as.</summary>
        private static string PlainLine(object raw)
        {
            string s = raw as string;
            if (string.IsNullOrEmpty(s)) return "";
            string t = s.Trim();
            if (t.StartsWith("{") && t.Contains("\"text\""))
            {
                int k = t.IndexOf("\"text\"", StringComparison.Ordinal);
                int colon = t.IndexOf(':', k);
                if (colon >= 0)
                {
                    int q1 = t.IndexOf('"', colon);
                    if (q1 >= 0)
                    {
                        StringBuilder b = new StringBuilder();
                        for (int i = q1 + 1; i < t.Length; i++)
                        {
                            char c = t[i];
                            if (c == '\\' && i + 1 < t.Length) { b.Append(t[++i]); continue; }
                            if (c == '"') break;
                            b.Append(c);
                        }
                        return b.ToString();
                    }
                }
            }
            if (t.Length >= 2 && t[0] == '"' && t[t.Length - 1] == '"') return t.Substring(1, t.Length - 2);
            return s;
        }

        /// <summary>Collects our data lines from a list of Java sign tile entities (Text1-4, or 1.20 front_text.messages).</summary>
        private static void CollectSignLines(IEnumerable<object> tileEntities, List<string> into)
        {
            if (tileEntities == null) return;
            foreach (object o in tileEntities)
            {
                D te = o as D;
                if (te == null) continue;
                string id = (N.Str(te, "id") ?? "").ToLowerInvariant();
                if (id.IndexOf("sign", StringComparison.Ordinal) < 0 && id != "sign") continue;

                for (int l = 1; l <= 4; l++)
                    if (N.Has(te, "Text" + l)) into.Add(PlainLine(N.Get(te, "Text" + l)));

                // 1.20+ : front_text { messages: [ ... ] }
                D front = N.Comp(te, "front_text");
                List<object> messages = front != null ? N.List(front, "messages") : null;
                if (messages != null) foreach (object m in messages) into.Add(PlainLine(m));
            }
        }

        /// <summary>
        /// Reads the game rule file back out of a Java world, or null when it is not there. Looks at the hidden
        /// chunk's own region file only; with deepScan it also scans every region (slow on big worlds), used when the
        /// world may have been re-saved and the chunk relocated.
        /// </summary>
        public static byte[] ReadFromWorld(string javaWorldFolder, bool deepScan = false)
        {
            try
            {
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
                    CollectSignLines(N.List(level, "block_entities"), into);     // 1.18+
                }
                catch (Exception) { }
            }
        }
    }
}
