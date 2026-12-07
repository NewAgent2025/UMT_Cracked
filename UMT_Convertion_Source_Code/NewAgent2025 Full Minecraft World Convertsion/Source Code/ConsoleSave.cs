using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ConsoleNbtConverter
{
    public class SaveEntry
    {
        public string Name;        // "level.dat", "r.0.0.mcr", "DIM-1r.0.0.mcr", "DIM1/r.0.0.mcr", "players/....dat"
        public byte[] Data;
        public long Timestamp;
    }

    /// <summary>
    /// A console world: the files of the 4J save container plus what the dashboard shows (name, thumbnail).
    ///
    /// Container ("file listing", big endian on all three consoles):
    ///   u32 offset of the file table | u32 number of files | u16 oldest version | u16 latest version
    ///   file data ...
    ///   file table: per file 64 UTF-16 chars name, u32 size, u32 offset, u64 time stamp        (144 bytes)
    ///
    /// How each console stores the container:
    ///   Xbox 360  savegame.dat  u32 (LZX size + 8) | u32 0 | u32 container size | LZX data
    ///   PS3       GAMEDATA      the container itself, not compressed
    ///   Wii U     (save file)   u32 0 | u32 container size | zlib data
    /// </summary>
    public class ConsoleSave
    {
        public readonly List<SaveEntry> Files = new List<SaveEntry>();
        public int OldestVersion = 12, LatestVersion = 12;
        public bool VersionKnown;
        public string WorldName;
        public byte[] ThumbnailPng;
        public string Origin = "";

        /// <summary>
        /// Byte order of the container header and index (and of the region files that belong to it). Big endian for
        /// the 3rd generation (Xbox 360 / PS3 / Wii U), little endian for the 4th (Xbox One). Set when the save is
        /// read (detected from the data) and before it is written (from the chosen platform).
        /// </summary>
        public bool Little;

        private const int HeaderSize = 12;
        private const int NameChars = 64;

        // ------------------------------------------------------------------
        //  Files
        // ------------------------------------------------------------------

        public static string CleanName(string name)
        {
            return (name ?? "").Replace('\\', '/').TrimStart('/');
        }

        /// <summary>A world name turned into a safe file name for the savegame.mcs (invalid characters removed).</summary>
        private static string SafeFileName(string name)
        {
            string s = (name ?? "").Trim();
            foreach (char bad in Path.GetInvalidFileNameChars()) s = s.Replace(bad, '_');
            s = s.Trim().TrimEnd('.');
            return s.Length == 0 ? "savegame" : (s.Length > 64 ? s.Substring(0, 64) : s);
        }

        public SaveEntry Find(string name)
        {
            string n = CleanName(name);
            return Files.FirstOrDefault(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase));
        }

        public void Put(string name, byte[] data, long timestamp = 0)
        {
            string n = CleanName(name);
            SaveEntry e = Find(n);
            if (e == null) Files.Add(new SaveEntry { Name = n, Data = data, Timestamp = timestamp });
            else { e.Data = data; if (timestamp != 0) e.Timestamp = timestamp; }
        }

        public IEnumerable<SaveEntry> Regions()
        {
            return Files.Where(f => f.Name.EndsWith(".mcr", StringComparison.OrdinalIgnoreCase));
        }

        // ------------------------------------------------------------------
        //  Container
        // ------------------------------------------------------------------

        private static bool ReadTable(byte[] raw, out int oldest, out int latest, List<SaveEntry> files, bool little)
        {
            oldest = latest = 0;
            if (raw == null || raw.Length < HeaderSize) return false;
            long tableOffset = EB.U32(raw, 0, little);
            long countField = EB.U32(raw, 4, little);
            oldest = EB.U16(raw, 8, little);
            latest = EB.U16(raw, 10, little);
            if (oldest > 64 || latest > 64 || latest < oldest) return false;

            bool old = latest <= 1;                          // pre-launch saves: 136 byte entries, count field = table bytes
            int entrySize = old ? 136 : 144;
            long count = old ? countField / 136 : countField;
            if (old && (countField == 0 || countField % 136 != 0)) return false;
            if (count > 32768) return false;
            if (tableOffset < HeaderSize || tableOffset + count * entrySize > raw.Length) return false;
            if (count == 0 && tableOffset != HeaderSize) return false;

            for (int i = 0; i < count; i++)
            {
                int p = (int)(tableOffset + (long)i * entrySize);
                StringBuilder sb = new StringBuilder();
                for (int c = 0; c < NameChars; c++)
                {
                    int ch = EB.U16(raw, p + c * 2, little);
                    if (ch == 0) break;
                    sb.Append((char)ch);
                }
                long size = EB.U32(raw, p + 128, little), offset = EB.U32(raw, p + 132, little);
                if (offset < HeaderSize || offset + size > tableOffset) return false;
                if (sb.Length == 0) return false;
                if (files != null)
                {
                    byte[] data = new byte[size];
                    Buffer.BlockCopy(raw, (int)offset, data, 0, (int)size);
                    files.Add(new SaveEntry { Name = CleanName(sb.ToString()), Data = data, Timestamp = old ? 0 : EB.I64(raw, p + 136, little) });
                }
            }
            return true;
        }

        public static bool IsContainer(byte[] raw, bool little)
        {
            int a, b;
            return ReadTable(raw, out a, out b, null, little);
        }

        /// <summary>True for either byte order; big endian is tried first (the common 3rd generation case).</summary>
        public static bool IsContainer(byte[] raw)
        {
            return IsContainer(raw, false) || IsContainer(raw, true);
        }

        /// <summary>
        /// Works out whether a decompressed container is stored big or little endian. The version word sits at
        /// offset 10 - 11 and is small (&lt;= 64), so a non zero byte at offset 10 means the low byte is first:
        /// little endian. (Same test libLCE uses.) Returns true when the container is little endian.
        /// </summary>
        public static bool DetectLittle(byte[] raw)
        {
            if (IsContainer(raw, false)) return false;
            if (IsContainer(raw, true)) return true;
            return raw != null && raw.Length >= HeaderSize && raw[10] != 0;     // fall back to the offset 10 test
        }

        public static ConsoleSave FromContainer(byte[] raw)
        {
            return FromContainer(raw, DetectLittle(raw));
        }

        public static ConsoleSave FromContainer(byte[] raw, bool little)
        {
            ConsoleSave save = new ConsoleSave { Little = little };
            if (!ReadTable(raw, out save.OldestVersion, out save.LatestVersion, save.Files, little))
                throw new InvalidDataException("The data is not a console save container.");
            save.VersionKnown = true;
            return save;
        }

        public byte[] ToContainer()
        {
            bool old = LatestVersion <= 1;
            int entrySize = old ? 136 : 144;
            long total = HeaderSize;
            foreach (SaveEntry f in Files) total += f.Data.Length;
            long tableOffset = total;
            total += (long)Files.Count * entrySize;
            if (total > int.MaxValue) throw new InvalidDataException("The save is larger than 2 GB.");

            bool little = Little;
            byte[] raw = new byte[total];
            EB.Put32(raw, 0, (uint)tableOffset, little);
            EB.Put32(raw, 4, (uint)(old ? Files.Count * 136 : Files.Count), little);
            EB.Put16(raw, 8, OldestVersion, little);
            EB.Put16(raw, 10, LatestVersion, little);

            int pos = HeaderSize, entry = (int)tableOffset;
            foreach (SaveEntry f in Files)
            {
                Buffer.BlockCopy(f.Data, 0, raw, pos, f.Data.Length);
                string name = f.Name.Length > NameChars - 1 ? f.Name.Substring(0, NameChars - 1) : f.Name;
                for (int c = 0; c < name.Length; c++) EB.Put16(raw, entry + c * 2, name[c], little);
                EB.Put32(raw, entry + 128, (uint)f.Data.Length, little);
                EB.Put32(raw, entry + 132, (uint)pos, little);
                if (!old) EB.Put64(raw, entry + 136, f.Timestamp, little);
                pos += f.Data.Length;
                entry += entrySize;
            }
            return raw;
        }

        // ------------------------------------------------------------------
        //  Reading a save from disk
        // ------------------------------------------------------------------

        /// <summary>Unwraps a save file of any of the three consoles. 'hint' only decides what is tried first.</summary>
        public static ConsoleSave FromFileBytes(byte[] bytes, ConsolePlatform hint, out string how)
        {
            how = null;
            if (bytes == null || bytes.Length < HeaderSize) throw new InvalidDataException("The file is too small to be a console save.");

            uint magic = BE.U32(bytes, 0);
            if (magic == 0x434F4E20 || magic == 0x4C495645 || magic == 0x50495253)       // "CON ", "LIVE", "PIRS"
                throw new InvalidDataException("This is an Xbox 360 package (CON/LIVE). Extract savegame.dat from it first (for example with Horizon: Contents > savegame.dat > Extract) and give that file.");

            if (IsContainer(bytes, false)) { how = "not compressed (PS3 GAMEDATA style)"; return FromContainer(bytes, false); }
            if (IsContainer(bytes, true)) { how = "not compressed (little endian container)"; return FromContainer(bytes, true); }

            uint a = magic, b = BE.U32(bytes, 4), c = BE.U32(bytes, 8);
            List<Func<byte[]>> attempts = new List<Func<byte[]>>();
            List<string> names = new List<string>();
            Action<string, Func<byte[]>> add = (n, f) => { names.Add(n); attempts.Add(f); };

            if (a == 0)
            {
                // Both the Wii U save ([u32 0][u32 size][zlib]) and the Xbox One savegame.mcs ([u64 size, big
                // endian][zlib]) begin with a zero word and a zlib stream at offset 8; the container inside tells
                // the two apart (Wii U is big endian, Xbox One little). 'b' is the size, big endian, at offset 4.
                if (Zlib.LooksLikeZlib(bytes, 8)) add("zlib (Wii U / Xbox One .mcs)", () => Zlib.Decompress(bytes, 8, bytes.Length - 8, (int)Math.Min(b, 1u << 30)));
                if (b == c && bytes.Length > 12) add("deflate (PS3)", () => Zlib.InflateRaw(bytes, 12, bytes.Length - 12, (int)Math.Min(b, 1u << 30)));
                if (XboxLzx.LooksLikeLzx(bytes, 8, bytes.Length - 8)) add("LZX (Xbox 360)", () => XboxLzx.Decompress(bytes, 8, bytes.Length - 8, (int)Math.Min(b, 1u << 30)));
                add("deflate", () => Zlib.InflateRaw(bytes, 8, bytes.Length - 8, (int)Math.Min(b, 1u << 30)));
            }
            else if (b == 0 && bytes.Length > 12)
            {
                int length = (int)Math.Min((long)a - 8, bytes.Length - 12);
                int size = (int)Math.Min(c, 1u << 30);
                if (length > 0 && XboxLzx.LooksLikeLzx(bytes, 12, length)) add("LZX (Xbox 360 savegame.dat)", () => XboxLzx.Decompress(bytes, 12, length, size));
                else if (length > 0 && XboxLzx.LooksLikeLzx(bytes, 12, bytes.Length - 12)) add("LZX (Xbox 360 savegame.dat)", () => XboxLzx.Decompress(bytes, 12, bytes.Length - 12, size));
            }

            // Last resort: a zlib stream at offset 8 whatever the first word holds (a savegame.mcs of a world of
            // 4 GB or more would have a non zero high word), or a bare zlib stream from the very start.
            if (Zlib.LooksLikeZlib(bytes, 8)) add("zlib at offset 8 (.mcs)", () => Zlib.Decompress(bytes, 8, bytes.Length - 8, 1 << 30));
            if (Zlib.LooksLikeZlib(bytes, 0)) add("zlib", () => Zlib.Decompress(bytes, 0, bytes.Length, 1 << 30));

            for (int i = 0; i < attempts.Count; i++)
            {
                byte[] raw;
                try { raw = attempts[i](); }
                catch (InvalidOperationException) { throw; }
                catch (Exception) { continue; }
                if (IsContainer(raw, false)) { how = names[i]; return FromContainer(raw, false); }
                if (IsContainer(raw, true)) { how = names[i] + " (little endian container)"; return FromContainer(raw, true); }
            }
            throw new InvalidDataException("The file is not a save of an Xbox 360, PS3, Wii U or Xbox One world (or it is damaged).");
        }

        /// <summary>
        /// Loads a world from: a save file (savegame.dat / GAMEDATA / Wii U save), a folder that holds one,
        /// or a folder of already extracted files (level.dat, *.mcr, players/, data/ ...).
        /// </summary>
        public static ConsoleSave Load(string path, ConsolePlatform hint, Action<string> log)
        {
            return Load(path, hint, log, 0);
        }

        private static ConsoleSave Load(string path, ConsolePlatform hint, Action<string> log, int depth)
        {
            path = (path ?? "").Trim().Trim('"');
            if (File.Exists(path)) return LoadFile(path, hint, log);
            if (!Directory.Exists(path)) throw new FileNotFoundException("Not found: " + path);

            string dir = Path.GetFullPath(path);
            string[] top = Directory.GetFiles(dir);

            // extracted world: region files directly in the folder
            bool looseRegions = top.Any(f => f.EndsWith(".mcr", StringComparison.OrdinalIgnoreCase)) ||
                                Directory.Exists(Path.Combine(dir, "DIM1")) && Directory.GetFiles(Path.Combine(dir, "DIM1"), "*.mcr").Length > 0;
            if (looseRegions) return LoadLoose(dir, log);

            foreach (string wanted in new[] { "gamedata", "savegame.dat" })
            {
                string hit = top.FirstOrDefault(f => Path.GetFileName(f).Equals(wanted, StringComparison.OrdinalIgnoreCase));
                if (hit != null) return LoadFile(hit, hint, log);
            }

            // anything else that unwraps (Wii U saves have a date as their name); biggest file first
            foreach (string file in top.Where(f => !f.EndsWith(".ext", StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => new FileInfo(f).Length))
            {
                long size = new FileInfo(file).Length;
                if (size < 64 || size > int.MaxValue) continue;
                try { return LoadFile(file, hint, log); }
                catch (InvalidOperationException) { throw; }
                catch (Exception) { }
            }
            // one level down: the folder this tool writes (a PS3 save folder or extracted_files inside it)
            if (depth == 0)
            {
                string[] subs = Directory.GetDirectories(dir);
                foreach (string sub in subs.Where(d => !Path.GetFileName(d).Equals("extracted_files", StringComparison.OrdinalIgnoreCase))
                                           .Concat(subs.Where(d => Path.GetFileName(d).Equals("extracted_files", StringComparison.OrdinalIgnoreCase))))
                {
                    try { return Load(sub, hint, log, 1); }
                    catch (InvalidOperationException) { throw; }
                    catch (Exception) { }
                }
            }
            throw new InvalidDataException("No console save was found in " + dir + " (expected savegame.dat, GAMEDATA, a Wii U save file, or extracted .mcr files).");
        }

        private static ConsoleSave LoadFile(string file, ConsolePlatform hint, Action<string> log)
        {
            byte[] bytes = File.ReadAllBytes(file);
            string how;
            ConsoleSave save = FromFileBytes(bytes, hint, out how);
            save.Origin = file;
            if (log != null) log("[Save] " + Path.GetFileName(file) + ": " + how + ", " + save.Files.Count + " file(s), save version " + save.LatestVersion + ".");
            save.ReadSidecars(file);
            return save;
        }

        private static ConsoleSave LoadLoose(string dir, Action<string> log)
        {
            ConsoleSave save = new ConsoleSave { Origin = dir };
            string root = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string rel = CleanName(file.Substring(root.Length));
                string lower = rel.ToLowerInvariant();
                // leftovers of the older step-by-step tools and of this tool
                if (lower.StartsWith("mcr_output/") || lower.Contains("/mcr_output/") || lower.StartsWith("extracted_files/")) continue;
                if (lower.EndsWith(".nbt") || lower.EndsWith(".bin") || lower.EndsWith(".txt") || lower.EndsWith(".png") || lower.EndsWith(".ext") || lower.EndsWith(".mcs")) continue;
                if (lower == "savegame.dat" || lower == "gamedata" || lower == "metadata" || lower == "thumb" || lower == "param.sfo" || lower == "param.pfd") continue;
                if (rel.Length >= NameChars) continue;
                save.Files.Add(new SaveEntry { Name = rel, Data = File.ReadAllBytes(file), Timestamp = 0 });
            }
            if (log != null) log("[Save] Extracted world folder: " + save.Files.Count + " file(s), " + save.Regions().Count() + " region file(s).");
            save.ReadSidecars(Path.Combine(dir, "GAMEDATA"));
            return save;
        }

        /// <summary>World name and thumbnail stored next to the save (PS3: THUMB + PARAM.SFO, Wii U: name.ext).</summary>
        private void ReadSidecars(string saveFile)
        {
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(saveFile)) ?? "";
                string ext = saveFile + ".ext";
                if (File.Exists(ext))
                {
                    byte[] e = File.ReadAllBytes(ext);
                    if (e.Length >= 256)
                    {
                        StringBuilder sb = new StringBuilder();
                        for (int i = 0; i + 1 < 256; i += 2) { int ch = EB.U16(e, i, this.Little); if (ch == 0) break; sb.Append((char)ch); }
                        if (sb.Length > 0) WorldName = sb.ToString();
                        if (e.Length > 264 && Png.IsPng(e, 256)) { ThumbnailPng = new byte[e.Length - 256]; Buffer.BlockCopy(e, 256, ThumbnailPng, 0, ThumbnailPng.Length); }
                    }
                }
                string thumb = Path.Combine(dir, "THUMB");
                if (ThumbnailPng == null && File.Exists(thumb))
                {
                    byte[] t = File.ReadAllBytes(thumb);
                    if (Png.IsPng(t, 0)) ThumbnailPng = t;
                }
                string sfo = Path.Combine(dir, "PARAM.SFO");
                if (WorldName == null && File.Exists(sfo)) WorldName = ParamSfo.ReadString(File.ReadAllBytes(sfo), "SUB_TITLE");
                if (WorldName == null && ThumbnailPng != null) WorldName = Png.ReadText(ThumbnailPng, "4J_BASESAVENAME");
            }
            catch (Exception) { }
        }

        /// <summary>LevelName / RandomSeed of level.dat, when the save has one.</summary>
        public Dictionary<string, object> LevelData()
        {
            SaveEntry level = Find("level.dat");
            if (level == null || level.Data.Length < 4) return null;
            try
            {
                Dictionary<string, object> root = new NBTReader(level.Data).Parse();
                object data;
                return root.TryGetValue("Data", out data) && data is Dictionary<string, object> ? (Dictionary<string, object>)data : root;
            }
            catch (Exception) { return null; }
        }

        public string DisplayName()
        {
            if (!string.IsNullOrWhiteSpace(WorldName)) return WorldName;
            Dictionary<string, object> data = LevelData();
            object name;
            if (data != null && data.TryGetValue("LevelName", out name) && name is string && ((string)name).Trim().Length > 0) return (string)name;
            return "World";
        }

        // ------------------------------------------------------------------
        //  Writing a save for a console
        // ------------------------------------------------------------------

        /// <summary>
        /// Writes the save the way 'platform' stores it and returns the files that were written.
        ///   Xbox 360: savegame.dat
        ///   PS3:      &lt;title id&gt;--&lt;date&gt;\GAMEDATA, METADATA, THUMB, ICON0.PNG, PARAM.SFO
        ///   Wii U:    &lt;date&gt; and &lt;date&gt;.ext
        /// With 'extract' the single files (level.dat, *.mcr ...) are also written to extracted_files\.
        /// </summary>
        public List<string> Write(string outDir, ConsolePlatform platform, bool extract, string ps3TitleId, Action<string> log)
        {
            List<string> written = new List<string>();
            Directory.CreateDirectory(outDir);
            Little = Platforms.IsLittleEndian(platform);        // decides the byte order of the container and index
            byte[] container = ToContainer();
            string name = DisplayName();
            string stamp = DateTime.UtcNow.ToString("yyMMddHHmmss");
            long seed = 0;
            Dictionary<string, object> data = LevelData();
            object seedObj;
            if (data != null && data.TryGetValue("RandomSeed", out seedObj) && seedObj != null) { try { seed = Convert.ToInt64(seedObj); } catch (Exception) { } }

            if (platform == ConsolePlatform.Xbox360)
            {
                byte[] lzx = XboxLzx.Compress(container, 0, container.Length);
                byte[] file = new byte[12 + lzx.Length];
                BE.Put32(file, 0, (uint)(lzx.Length + 8));
                BE.Put32(file, 4, 0);
                BE.Put32(file, 8, (uint)container.Length);
                Buffer.BlockCopy(lzx, 0, file, 12, lzx.Length);
                string path = Path.Combine(outDir, "savegame.dat");
                File.WriteAllBytes(path, file);
                written.Add(path);
            }
            else if (platform == ConsolePlatform.PS3)
            {
                string folderName = (string.IsNullOrWhiteSpace(ps3TitleId) ? "NPUB31419" : ps3TitleId.Trim().ToUpperInvariant()) + "--" + stamp;
                string folder = Path.Combine(outDir, folderName);
                Directory.CreateDirectory(folder);

                byte[] thumb = ThumbnailPng ?? Png.WithSaveText(Png.Solid(64, 64, 58, 110, 58), seed, null);
                string p;
                File.WriteAllBytes(p = Path.Combine(folder, "GAMEDATA"), container); written.Add(p);
                File.WriteAllBytes(p = Path.Combine(folder, "THUMB"), thumb); written.Add(p);

                byte[] meta = new byte[20];
                BE.Put32(meta, 0, 3);
                BE.Put32(meta, 4, (uint)container.Length);
                BE.Put32(meta, 8, (uint)thumb.Length);
                BE.Put32(meta, 12, Zlib.Crc32(container, 0, container.Length));
                BE.Put32(meta, 16, Zlib.Crc32(thumb, 0, thumb.Length));
                File.WriteAllBytes(p = Path.Combine(folder, "METADATA"), meta); written.Add(p);

                File.WriteAllBytes(p = Path.Combine(folder, "ICON0.PNG"), Png.Solid(320, 176, 58, 110, 58)); written.Add(p);
                File.WriteAllBytes(p = Path.Combine(folder, "PARAM.SFO"), ParamSfo.BuildSaveData(folderName, name)); written.Add(p);
            }
            else if (platform == ConsolePlatform.XboxOne)
            {
                // Xbox One savegame.mcs: an 8 byte header holding the decompressed size at offset 4 (offset 0 - 3
                // stay zero), then a zlib stream of the container. The size's byte order follows the container's,
                // so a little endian world stores it little endian - that is what marks it the standard ".mcs"
                // (not the rarer big endian variant). This is the extracted world blob; a real Xbox One also wraps
                // it in an Xbox "Connected Storage" container with its own hashes, which an external tool must add back.
                byte[] z = Zlib.Compress(container, 0, container.Length);
                byte[] file = new byte[8 + z.Length];
                LE.Put32(file, 4, (uint)container.Length);
                Buffer.BlockCopy(z, 0, file, 8, z.Length);
                string path = Path.Combine(outDir, SafeFileName(name) + ".mcs");
                File.WriteAllBytes(path, file);
                written.Add(path);

                // .ext sidecar: the world name as little endian UTF-16, then the PNG thumbnail (as on the Wii U,
                // but little endian to match the rest of the 4th generation save).
                byte[] png = ThumbnailPng ?? Png.WithSaveText(Png.Solid(64, 64, 58, 110, 58), seed, null);
                byte[] ext = new byte[256 + png.Length];
                string shown = name.Length > 127 ? name.Substring(0, 127) : name;
                for (int i = 0; i < shown.Length; i++) LE.Put16(ext, i * 2, shown[i]);
                Buffer.BlockCopy(png, 0, ext, 256, png.Length);
                File.WriteAllBytes(path + ".ext", ext);
                written.Add(path + ".ext");
            }
            else
            {
                byte[] z = Zlib.Compress(container, 0, container.Length);
                byte[] file = new byte[8 + z.Length];
                BE.Put32(file, 4, (uint)container.Length);
                Buffer.BlockCopy(z, 0, file, 8, z.Length);
                string path = Path.Combine(outDir, stamp);
                File.WriteAllBytes(path, file);
                written.Add(path);

                byte[] png = ThumbnailPng ?? Png.WithSaveText(Png.Solid(64, 64, 58, 110, 58), seed, null);
                byte[] ext = new byte[256 + png.Length];
                string shown = name.Length > 127 ? name.Substring(0, 127) : name;
                for (int i = 0; i < shown.Length; i++) BE.Put16(ext, i * 2, shown[i]);
                Buffer.BlockCopy(png, 0, ext, 256, png.Length);
                File.WriteAllBytes(path + ".ext", ext);
                written.Add(path + ".ext");
            }

            if (extract)
            {
                string folder = Path.Combine(outDir, "extracted_files");
                foreach (SaveEntry f in Files)
                {
                    string target = Path.Combine(folder, f.Name.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.WriteAllBytes(target, f.Data);
                }
                written.Add(folder + Path.DirectorySeparatorChar);
            }

            if (log != null)
            {
                long size = 0;
                foreach (SaveEntry f in Files) size += f.Data.Length;
                log("[Save] " + Platforms.Name(platform) + " save written: " + Files.Count + " file(s), " + (size / 1024) + " KB of world data.");
            }
            return written;
        }
    }

    // =====================================================================
    //  Small PNG helper (save thumbnails carry the 4J text block the dashboard reads)
    // =====================================================================
    internal static class Png
    {
        private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        public static bool IsPng(byte[] data, int offset)
        {
            if (data == null || offset + 8 > data.Length) return false;
            for (int i = 0; i < 8; i++) if (data[offset + i] != Signature[i]) return false;
            return true;
        }

        private static void WriteChunk(Stream s, string type, byte[] payload)
        {
            byte[] body = new byte[4 + payload.Length];
            for (int i = 0; i < 4; i++) body[i] = (byte)type[i];
            Buffer.BlockCopy(payload, 0, body, 4, payload.Length);
            byte[] len = new byte[4], crc = new byte[4];
            BE.Put32(len, 0, (uint)payload.Length);
            BE.Put32(crc, 0, Zlib.Crc32(body, 0, body.Length));
            s.Write(len, 0, 4); s.Write(body, 0, body.Length); s.Write(crc, 0, 4);
        }

        public static byte[] Solid(int width, int height, byte r, byte g, byte b)
        {
            byte[] rows = new byte[(width * 3 + 1) * height];
            for (int y = 0; y < height; y++)
            {
                int o = y * (width * 3 + 1) + 1;
                // a simple two tone picture: sky above, grass below
                bool sky = y < height * 2 / 5;
                for (int x = 0; x < width; x++)
                {
                    rows[o + x * 3] = sky ? (byte)120 : r;
                    rows[o + x * 3 + 1] = sky ? (byte)170 : g;
                    rows[o + x * 3 + 2] = sky ? (byte)235 : b;
                }
            }
            byte[] ihdr = new byte[13];
            BE.Put32(ihdr, 0, (uint)width); BE.Put32(ihdr, 4, (uint)height);
            ihdr[8] = 8; ihdr[9] = 2;
            using (MemoryStream ms = new MemoryStream())
            {
                ms.Write(Signature, 0, 8);
                WriteChunk(ms, "IHDR", ihdr);
                WriteChunk(ms, "IDAT", Zlib.Compress(rows, 0, rows.Length));
                WriteChunk(ms, "IEND", new byte[0]);
                return ms.ToArray();
            }
        }

        /// <summary>Inserts the tEXt block the game stores in save thumbnails (seed, host options ...) in front of IEND.</summary>
        public static byte[] WithSaveText(byte[] png, long seed, string baseSaveName)
        {
            using (MemoryStream text = new MemoryStream())
            {
                Action<string> put = s => { byte[] bytes = Encoding.UTF8.GetBytes(s); text.Write(bytes, 0, bytes.Length); };
                put("4J_SEED"); text.WriteByte(0); put(seed.ToString(System.Globalization.CultureInfo.InvariantCulture)); text.WriteByte(0);
                put("4J_HOSTOPTIONS"); text.WriteByte(0); put("0"); text.WriteByte(0);
                put("4J_TEXTUREPACK"); text.WriteByte(0); put("0"); text.WriteByte(0);
                put("4J_EXTRADATA"); text.WriteByte(0); text.WriteByte(0);
                put("4J_#LOADS"); text.WriteByte(0); put("0");
                if (!string.IsNullOrEmpty(baseSaveName)) { text.WriteByte(0); put("4J_BASESAVENAME"); text.WriteByte(0); put(baseSaveName); }

                int iend = png.Length - 12;
                using (MemoryStream ms = new MemoryStream())
                {
                    ms.Write(png, 0, iend);
                    WriteChunk(ms, "tEXt", text.ToArray());
                    ms.Write(png, iend, 12);
                    return ms.ToArray();
                }
            }
        }

        /// <summary>Value of a key inside the game's tEXt block, or null.</summary>
        public static string ReadText(byte[] png, string key)
        {
            try
            {
                int p = 8;
                while (p + 12 <= png.Length)
                {
                    int length = (int)BE.U32(png, p);
                    string type = Encoding.ASCII.GetString(png, p + 4, 4);
                    if (type == "tEXt")
                    {
                        string[] parts = Encoding.UTF8.GetString(png, p + 8, length).Split('\0');
                        for (int i = 0; i + 1 < parts.Length; i += 2) if (parts[i] == key) return parts[i + 1];
                    }
                    if (type == "IEND") break;
                    p += 12 + length;
                }
            }
            catch (Exception) { }
            return null;
        }
    }

    // =====================================================================
    //  PARAM.SFO of a PS3 save folder
    // =====================================================================
    internal static class ParamSfo
    {
        private class Entry { public string Key; public int Format; public byte[] Data; public int MaxLength; }

        private static Entry Text(string key, string value, int max, int format = 0x0204)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value ?? "");
            int length = format == 0x0004 ? utf8.Length : utf8.Length + 1;
            if (length > max) { length = max; }
            byte[] data = new byte[length];
            Buffer.BlockCopy(utf8, 0, data, 0, Math.Min(utf8.Length, format == 0x0004 ? length : length - 1));
            return new Entry { Key = key, Format = format, Data = data, MaxLength = max };
        }

        private static Entry Number(string key, int value)
        {
            return new Entry { Key = key, Format = 0x0404, Data = BitConverter.GetBytes(value), MaxLength = 4 };
        }

        public static byte[] BuildSaveData(string directory, string worldName)
        {
            List<Entry> entries = new List<Entry>
            {
                Text("ACCOUNT_ID", "0000000000000000", 16, 0x0004),
                Number("ATTRIBUTE", 0),
                Text("CATEGORY", "SD", 4),
                Text("DETAIL", " ", 1024),
                Text("PARAMS", "", 1024),
                Text("PARAMS2", "", 12),
                Number("PARENTAL_LEVEL", 0),
                Text("SAVEDATA_DIRECTORY", directory, 64),
                Text("SAVEDATA_LIST_PARAM", "0", 8),
                Text("SUB_TITLE", worldName, 128),
                Text("TITLE", "Minecraft: PlayStation®3 Edition", 128),
            };
            entries.Sort((x, y) => string.CompareOrdinal(x.Key, y.Key));

            int keyTableSize = 0;
            foreach (Entry e in entries) keyTableSize += e.Key.Length + 1;
            int keyTableStart = 20 + entries.Count * 16;
            int dataTableStart = (keyTableStart + keyTableSize + 3) & ~3;
            int dataSize = 0;
            foreach (Entry e in entries) dataSize += e.MaxLength;

            byte[] sfo = new byte[dataTableStart + dataSize];
            sfo[0] = 0; sfo[1] = (byte)'P'; sfo[2] = (byte)'S'; sfo[3] = (byte)'F';
            sfo[4] = 1; sfo[5] = 1;
            PutLe32(sfo, 8, keyTableStart); PutLe32(sfo, 12, dataTableStart); PutLe32(sfo, 16, entries.Count);

            int keyOffset = 0, dataOffset = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                Entry e = entries[i];
                int p = 20 + i * 16;
                sfo[p] = (byte)keyOffset; sfo[p + 1] = (byte)(keyOffset >> 8);
                sfo[p + 2] = (byte)e.Format; sfo[p + 3] = (byte)(e.Format >> 8);
                PutLe32(sfo, p + 4, e.Data.Length); PutLe32(sfo, p + 8, e.MaxLength); PutLe32(sfo, p + 12, dataOffset);
                for (int c = 0; c < e.Key.Length; c++) sfo[keyTableStart + keyOffset + c] = (byte)e.Key[c];
                Buffer.BlockCopy(e.Data, 0, sfo, dataTableStart + dataOffset, e.Data.Length);
                keyOffset += e.Key.Length + 1;
                dataOffset += e.MaxLength;
            }
            return sfo;
        }

        private static void PutLe32(byte[] b, int o, int v)
        {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
        }

        public static string ReadString(byte[] sfo, string key)
        {
            try
            {
                if (sfo.Length < 20 || sfo[1] != 'P' || sfo[2] != 'S' || sfo[3] != 'F') return null;
                int keyTable = BitConverter.ToInt32(sfo, 8), dataTable = BitConverter.ToInt32(sfo, 12), count = BitConverter.ToInt32(sfo, 16);
                for (int i = 0; i < count; i++)
                {
                    int p = 20 + i * 16;
                    int keyOffset = sfo[p] | sfo[p + 1] << 8;
                    int length = BitConverter.ToInt32(sfo, p + 4), dataOffset = BitConverter.ToInt32(sfo, p + 12);
                    int k = keyTable + keyOffset, end = k;
                    while (end < sfo.Length && sfo[end] != 0) end++;
                    if (Encoding.ASCII.GetString(sfo, k, end - k) != key) continue;
                    string value = Encoding.UTF8.GetString(sfo, dataTable + dataOffset, length);
                    int nul = value.IndexOf('\0');
                    return nul >= 0 ? value.Substring(0, nul) : value;
                }
            }
            catch (Exception) { }
            return null;
        }
    }

    /// <summary>
    /// requiredGameRules.grf - the game rule file a console save carries next to level.dat.
    /// Layout (big endian), taken from files written for the three consoles:
    ///
    ///   u16 1 | u8 0 | u32 0 | 3 x u8 0 | u8 kind (2 Xbox 360, 3 Wii U, 4 PS3)
    ///   Xbox 360 / Wii U:  u32 compressed size | u32 body size | data
    ///   PS3:               u32 compressed size | u32 body size | u32 run length coded size | data, file padded with zeros
    ///   data = body, run length coded, then LZX (Xbox 360) / zlib (Wii U) / raw deflate + four zero bytes (PS3)
    ///
    ///   body:  u32 n | n bytes string table (8 zero bytes = no texts)
    ///          u16 2 | 9 x u8 0
    ///          u32 count | names (u16 length + text)                         the names used below
    ///          u32 count | files (name, u32 size, bytes)
    ///          u32 count | rules: u32 name | u32 count | parameters (u32 name, text value) | child rules (same again)
    ///          zeros up to the size of the buffer the game wrote from (1024, 2048, 4096 ...)
    /// </summary>
    public static class GameRulesFile
    {
        public const string FileName = "requiredGameRules.grf";
        private const int HeaderSize = 11;

        private static readonly ConsolePlatform[] All = { ConsolePlatform.Xbox360, ConsolePlatform.PS3, ConsolePlatform.WiiU };

        private static byte KindOf(ConsolePlatform p)
        {
            // Xbox One shares the Wii U game-rule layout (zlib, same kind byte); its header stays big endian like
            // every console's requiredGameRules.grf, so it round-trips through this tool. (Best effort: the exact
            // Xbox One kind byte is not independently verified, but the world itself does not depend on it.)
            return (byte)(p == ConsolePlatform.Xbox360 ? 2 : (p == ConsolePlatform.WiiU || p == ConsolePlatform.XboxOne) ? 3 : 4);
        }

        /// <summary>The console a game rule file was written for (from its header), or null.</summary>
        public static ConsolePlatform? PlatformOf(byte[] file)
        {
            if (file == null || file.Length < HeaderSize + 8 || BE.U16(file, 0) != 1) return null;
            foreach (ConsolePlatform p in All) if (file[10] == KindOf(p)) return p;
            return null;
        }

        private static int BufferSize(int used)
        {
            int size = 1024;
            while (size < used) size *= 2;
            return size;
        }

        // ---------------- body ----------------

        private class Rule
        {
            public string Name;
            public List<KeyValuePair<string, string>> Parameters = new List<KeyValuePair<string, string>>();
            public List<Rule> Children = new List<Rule>();
            public Rule(string name) { Name = name; }
            public Rule Set(string key, string value) { Parameters.Add(new KeyValuePair<string, string>(key, value)); return this; }
        }

        private static void Text(Stream s, string text)
        {
            byte[] b = System.Text.Encoding.UTF8.GetBytes(text ?? "");
            s.WriteByte((byte)(b.Length >> 8)); s.WriteByte((byte)b.Length);
            s.Write(b, 0, b.Length);
        }

        private static void Int(Stream s, int v)
        {
            s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v);
        }

        private static void WriteRules(Stream s, List<Rule> rules, List<string> names)
        {
            Int(s, rules.Count);
            foreach (Rule r in rules)
            {
                Int(s, names.IndexOf(r.Name));
                Int(s, r.Parameters.Count);
                foreach (KeyValuePair<string, string> p in r.Parameters) { Int(s, names.IndexOf(p.Key)); Text(s, p.Value); }
                WriteRules(s, r.Children, names);
            }
        }

        /// <summary>
        /// The rules of a plain world, as the files of the consoles have them: "MapOptions" (spawn, seed, flat or
        /// not, cloud height, fog, time of day) and an empty "LevelRules". 'level' is the console level.dat.
        /// </summary>
        public static byte[] BuildBody(Dictionary<string, object> level)
        {
            string generator = (N.Str(level, "generatorName") ?? "").ToLowerInvariant();
            long dayTime = N.Long(level, "DayTime", 6000) % 24000;
            if (dayTime < 0) dayTime += 24000;

            Rule map = new Rule("MapOptions")
                .Set("descriptionName", "").Set("promptName", "").Set("dataTag", "0")
                .Set("spawnX", N.Int(level, "SpawnX", 0).ToString()).Set("spawnY", N.Int(level, "SpawnY", 64).ToString()).Set("spawnZ", N.Int(level, "SpawnZ", 0).ToString())
                .Set("seed", N.Long(level, "RandomSeed", 0).ToString())
                .Set("flatworld", generator == "flat" ? "1" : "0")
                .Set("hasBeenInCreative", N.Int(level, "hasBeenInCreative", 0) != 0 ? "1" : "0")
                .Set("cloudHeight", "128").Set("fogDistance", "-1")
                .Set("dayTime", dayTime.ToString());
            Rule rules = new Rule("LevelRules").Set("descriptionName", "").Set("promptName", "").Set("dataTag", "0");
            List<Rule> all = new List<Rule> { map, rules };

            // names: the rules first, then the parameters
            List<string> names = all.Select(r => r.Name).ToList();
            foreach (Rule r in all) foreach (KeyValuePair<string, string> p in r.Parameters) if (!names.Contains(p.Key)) names.Add(p.Key);

            using (MemoryStream s = new MemoryStream())
            {
                Int(s, 8); s.Write(new byte[8], 0, 8);                       // string table without texts
                s.WriteByte(0); s.WriteByte(2); s.Write(new byte[9], 0, 9);  // version 2, not compressed
                Int(s, names.Count);
                foreach (string n in names) Text(s, n);
                Int(s, 0);                                                   // no files
                WriteRules(s, all, names);
                byte[] body = new byte[BufferSize((int)s.Length)];
                Buffer.BlockCopy(s.GetBuffer(), 0, body, 0, (int)s.Length);
                return body;
            }
        }

        /// <summary>A body for a world with default settings (self test).</summary>
        public static byte[] EmptyBody() { return BuildBody(null); }

        // ---------------- file ----------------

        private static byte[] Pack(byte[] rle, ConsolePlatform p)
        {
            switch (p)
            {
                case ConsolePlatform.Xbox360: return XboxLzx.Compress(rle, 0, rle.Length);
                case ConsolePlatform.PS3:
                    {
                        byte[] d = Zlib.DeflateRaw(rle, 0, rle.Length);
                        Array.Resize(ref d, d.Length + 4);                   // the PS3 files end the stream with four zero bytes
                        return d;
                    }
                default: return Zlib.Compress(rle, 0, rle.Length);
            }
        }

        private static byte[] Unpack(byte[] data, int offset, int count, int size, ConsolePlatform p)
        {
            switch (p)
            {
                case ConsolePlatform.Xbox360: return XboxLzx.Decompress(data, offset, count, size);
                case ConsolePlatform.PS3: return Zlib.InflateRaw(data, offset, count, size);
                default: return Zlib.Decompress(data, offset, count, size);
            }
        }

        public static byte[] Build(ConsolePlatform platform) { return Build(EmptyBody(), platform); }

        public static byte[] Build(byte[] body, ConsolePlatform platform)
        {
            byte[] rle = ConsoleRle.Encode(body);
            byte[] packed = Pack(rle, platform);
            bool ps3 = platform == ConsolePlatform.PS3;
            int used = HeaderSize + (ps3 ? 12 : 8) + packed.Length;
            byte[] file = new byte[ps3 ? BufferSize(used) : used];
            BE.Put16(file, 0, 1);
            file[10] = KindOf(platform);
            BE.Put32(file, HeaderSize, (uint)packed.Length);
            BE.Put32(file, HeaderSize + 4, (uint)body.Length);
            if (ps3) BE.Put32(file, HeaderSize + 8, (uint)rle.Length);
            Buffer.BlockCopy(packed, 0, file, HeaderSize + (ps3 ? 12 : 8), packed.Length);
            return file;
        }

        /// <summary>The body of a game rule file of 'platform', or null when the file does not follow the layout above.</summary>
        public static byte[] ReadBody(byte[] file, ConsolePlatform platform)
        {
            try
            {
                if (file == null || file.Length < HeaderSize + 8 || BE.U16(file, 0) != 1) return null;
                bool ps3 = platform == ConsolePlatform.PS3;
                int p = HeaderSize + (ps3 ? 12 : 8);
                if (file.Length < p) return null;
                long comp = BE.U32(file, HeaderSize), size = BE.U32(file, HeaderSize + 4), rleSize = ps3 ? (long)BE.U32(file, HeaderSize + 8) : -1L;
                if (comp <= 0 || comp > file.Length - p || size <= 0 || size > 64 * 1024 * 1024) return null;
                if (platform == ConsolePlatform.Xbox360 && !XboxLzx.LooksLikeLzx(file, p, (int)comp)) return null;
                if (platform == ConsolePlatform.WiiU && !Zlib.LooksLikeZlib(file, p)) return null;
                byte[] rle = Unpack(file, p, (int)comp, (int)Math.Max(size, rleSize), platform);
                if (rleSize >= 0 && rle.Length != rleSize) return null;
                if (ConsoleRle.DecodedLength(rle, 0, rle.Length) != size) return null;
                return ConsoleRle.Decode(rle, 0, rle.Length, (int)size);
            }
            catch (Exception) { return null; }
        }

        /// <summary>A game rule file of any of the three consoles, packed again for 'to'. Null when it cannot be read.</summary>
        public static byte[] Convert(byte[] file, ConsolePlatform to)
        {
            ConsolePlatform? from = PlatformOf(file);
            if (from == null) return null;
            if (from.Value == to) return file;
            byte[] body = ReadBody(file, from.Value);
            return body == null ? null : Build(body, to);
        }

        /// <summary>Adds the game rule file to a save made from a Java world (a file that is already there, from a base save, is kept).</summary>
        public static void AddTo(ConsoleSave save, ConsolePlatform platform, string customFile, long timestamp, Action<string> log)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(customFile))
                {
                    byte[] given = File.ReadAllBytes(customFile);
                    ConsolePlatform? from = PlatformOf(given);
                    byte[] converted = Convert(given, platform);
                    if (converted == null) throw new InvalidDataException(customFile + " is not a game rule file this program can read.");
                    save.Put(FileName, converted, timestamp);
                    log("[Save] " + FileName + " taken from " + customFile + " (" + Platforms.Name(from.Value) + (from.Value != platform ? ", re-packed for " + Platforms.Name(platform) : "") + ").");
                    return;
                }
                if (save.Find(FileName) != null) return;
                save.Put(FileName, Build(BuildBody(save.LevelData()), platform), timestamp);
            }
            catch (Exception ex)
            {
                log("[!] " + FileName + " was not added: " + ex.Message);
            }
        }

        /// <summary>Puts a game rule file built from a body that was recovered elsewhere (e.g. the hidden signs of a Java world).</summary>
        public static void AddFromBody(ConsoleSave save, ConsolePlatform platform, byte[] body, long timestamp, Action<string> log)
        {
            try
            {
                if (body == null || body.Length == 0) return;
                save.Put(FileName, Build(body, platform), timestamp);
            }
            catch (Exception ex) { log("[!] " + FileName + " was not rebuilt from the Java world: " + ex.Message); }
        }

        /// <summary>Console to console: the file is compressed per console, so it is unpacked and packed again.</summary>
        public static void Repack(ConsoleSave save, ConsolePlatform from, ConsolePlatform to, Action<string> log)
        {
            foreach (SaveEntry entry in save.Files.Where(f => f.Name.EndsWith(".grf", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                ConsolePlatform source = PlatformOf(entry.Data) ?? from;
                if (source == to) continue;
                try
                {
                    byte[] body = ReadBody(entry.Data, source);
                    if (body == null) { log("[!] " + entry.Name + " has a layout this program does not know; it is copied unchanged."); continue; }
                    entry.Data = Build(body, to);
                }
                catch (Exception ex) { log("[!] " + entry.Name + " could not be re-packed (" + ex.Message + "); it is copied unchanged."); }
            }
        }
    }

    /// <summary>
    /// Map items. Both games keep one small NBT file per map (128 x 128 colour bytes): Java in data\map_N.dat
    /// (gzip), the console inside the save as data/map_N.dat (not compressed). N is the number the map item carries.
    /// </summary>
    public static class MapFiles
    {
        // Base colours the console (1.12 / Aquatic colour table, 0..51) does not have -> the nearest one it has.
        private static readonly Dictionary<int, int> NewerColours = new Dictionary<int, int>
        {
            { 52, 28 },   // crimson nylium   -> red
            { 53, 43 },   // crimson stem     -> magenta terracotta
            { 54, 35 },   // crimson hyphae   -> netherrack
            { 55, 23 },   // warped nylium    -> cyan
            { 56, 23 },   // warped stem      -> cyan
            { 57, 46 },   // warped hyphae    -> purple terracotta
            { 58, 33 },   // warped wart      -> emerald
            { 59, 11 },   // deepslate        -> stone
            { 60, 2 },    // raw iron         -> sand
            { 61, 23 },   // glow lichen      -> cyan
        };

        private static int NumberOf(string fileName)
        {
            string n = Path.GetFileNameWithoutExtension(fileName) ?? "";
            int id;
            if (!n.StartsWith("map_", StringComparison.OrdinalIgnoreCase)) return -1;
            return int.TryParse(n.Substring(4), out id) && id >= 0 ? id : -1;
        }

        private static int DimensionId(object v)
        {
            string s = v as string;
            if (s != null)
            {
                s = s.ToLowerInvariant();
                return s.EndsWith("the_nether") ? -1 : s.EndsWith("the_end") ? 1 : 0;
            }
            if (N.IsNumber(v)) { long n = System.Convert.ToInt64(v); return n == -1 ? -1 : n == 1 ? 1 : 0; }
            return 0;
        }

        private static byte[] Colours(Dictionary<string, object> data, bool toConsole)
        {
            byte[] result = new byte[128 * 128];
            byte[] colours = N.Get(data, "colors") as byte[];
            if (colours == null) return result;
            int width = N.Int(data, "width", 128), height = N.Int(data, "height", 128);
            if (width <= 0 || height <= 0 || width * height > colours.Length) { width = 128; height = 128; }
            if (colours.Length < width * height) return result;

            // maps of the oldest versions can be smaller than 128 x 128: centred, as the game does
            int ox = (128 - width) / 2, oz = (128 - height) / 2;
            for (int z = 0; z < height; z++)
            {
                int tz = z + oz;
                if (tz < 0 || tz >= 128) continue;
                for (int x = 0; x < width; x++)
                {
                    int tx = x + ox;
                    if (tx < 0 || tx >= 128) continue;
                    int c = colours[x + z * width];
                    if (toConsole && c >= 52 * 4)
                    {
                        int mapped;
                        c = NewerColours.TryGetValue(c >> 2, out mapped) ? mapped * 4 + (c & 3) : 0;
                    }
                    result[tx + tz * 128] = (byte)c;
                }
            }
            return result;
        }

        /// <summary>Java world -> console save. Returns the number of maps added.</summary>
        public static int JavaToConsole(string javaWorld, ConsoleSave save, long timestamp, Action<string> log)
        {
            string folder = Path.Combine(javaWorld, "data");
            if (!Directory.Exists(folder)) return 0;
            int added = 0, failed = 0;
            foreach (string file in Directory.GetFiles(folder, "map_*.dat").OrderBy(f => NumberOf(f)))
            {
                int id = NumberOf(file);
                if (id < 0 || id > short.MaxValue) continue;          // the console numbers maps in the item's 16 bit "Damage"
                try
                {
                    Dictionary<string, object> root = NbtWriter.ReadFile(File.ReadAllBytes(file));
                    Dictionary<string, object> j = N.Comp(root, "data") ?? root;

                    Dictionary<string, object> d = new Dictionary<string, object>();
                    d["dimension"] = (sbyte)DimensionId(N.Get(j, "dimension"));
                    d["xCenter"] = N.Int(j, "xCenter", 0);
                    d["zCenter"] = N.Int(j, "zCenter", 0);
                    d["scale"] = (sbyte)Math.Max(0, Math.Min(4, N.Int(j, "scale", 0)));
                    d["trackingPosition"] = (sbyte)(N.Int(j, "trackingPosition", 1) != 0 ? 1 : 0);
                    d["unlimitedTracking"] = (sbyte)(N.Int(j, "unlimitedTracking", 0) != 0 ? 1 : 0);
                    d["width"] = (short)128;
                    d["height"] = (short)128;
                    d["colors"] = Colours(j, true);

                    Dictionary<string, object> outRoot = new Dictionary<string, object>();
                    outRoot["data"] = d;
                    save.Put("data/map_" + id + ".dat", NbtWriter.Write("", outRoot), timestamp);
                    added++;
                }
                catch (Exception ex)
                {
                    if (failed++ < 3) log("  [!] " + Path.GetFileName(file) + ": " + ex.Message);
                }
            }
            return added;
        }

        /// <summary>Console save -> Java world folder (data\map_N.dat and data\idcounts.dat). Returns the number of maps written.</summary>
        public static int ConsoleToJava(ConsoleSave save, string outputFolder, bool newFormat, Action<string> log)
        {
            int written = 0, highest = -1, failed = 0;
            string folder = Path.Combine(outputFolder, "data");
            foreach (SaveEntry entry in save.Files.ToList())
            {
                string name = entry.Name.Replace('\\', '/');
                if (!name.StartsWith("data/map_", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase)) continue;
                int id = NumberOf(name);
                if (id < 0) continue;
                try
                {
                    Dictionary<string, object> root = NbtWriter.ReadFile(entry.Data);
                    Dictionary<string, object> c = N.Comp(root, "data") ?? root;
                    int dimension = DimensionId(N.Get(c, "dimension"));

                    Dictionary<string, object> d = new Dictionary<string, object>();
                    if (newFormat) d["dimension"] = dimension == -1 ? "minecraft:the_nether" : dimension == 1 ? "minecraft:the_end" : "minecraft:overworld";
                    else d["dimension"] = (sbyte)dimension;
                    d["xCenter"] = N.Int(c, "xCenter", 0);
                    d["zCenter"] = N.Int(c, "zCenter", 0);
                    d["scale"] = (sbyte)Math.Max(0, Math.Min(4, N.Int(c, "scale", 0)));
                    d["trackingPosition"] = (sbyte)(N.Int(c, "trackingPosition", 1) != 0 ? 1 : 0);
                    d["unlimitedTracking"] = (sbyte)(N.Int(c, "unlimitedTracking", 0) != 0 ? 1 : 0);
                    if (newFormat)
                    {
                        d["locked"] = (sbyte)0;
                        d["banners"] = new List<object>();
                        d["frames"] = new List<object>();
                    }
                    else
                    {
                        d["width"] = (short)128;
                        d["height"] = (short)128;
                    }
                    d["colors"] = Colours(c, false);

                    Dictionary<string, object> outRoot = new Dictionary<string, object>();
                    outRoot["data"] = d;
                    outRoot["DataVersion"] = newFormat ? 2586 : 1343;
                    Directory.CreateDirectory(folder);
                    File.WriteAllBytes(Path.Combine(folder, "map_" + id + ".dat"), NbtWriter.Gzip(NbtWriter.Write("", outRoot)));
                    written++;
                    if (id > highest) highest = id;
                }
                catch (Exception ex)
                {
                    if (failed++ < 3) log("  [!] " + entry.Name + ": " + ex.Message);
                }
            }

            if (written > 0)
            {
                // the number of the newest map, so that Java does not hand out a number that is taken
                Dictionary<string, object> root = new Dictionary<string, object>();
                if (newFormat)
                {
                    Dictionary<string, object> data = new Dictionary<string, object>();
                    data["map"] = highest;
                    root["data"] = data;
                    root["DataVersion"] = 2586;
                    File.WriteAllBytes(Path.Combine(folder, "idcounts.dat"), NbtWriter.Gzip(NbtWriter.Write("", root)));
                }
                else
                {
                    root["map"] = (short)Math.Min(highest, short.MaxValue);
                    File.WriteAllBytes(Path.Combine(folder, "idcounts.dat"), NbtWriter.Write("", root));      // 1.12 keeps this one uncompressed
                }
            }
            return written;
        }
    }
}
