using System;
using System.Collections.Generic;
using System.IO;

namespace ConsoleNbtConverter
{
    /// <summary>Writes Java region files (r.x.z.mca) and the Java level.dat.</summary>
    public static class JavaAnvil
    {
        private const int Sector = 4096;

        /// <summary>'chunks': index (x &amp; 31) + (z &amp; 31) * 32 -> zlib compressed chunk NBT.</summary>
        public static void WriteRegion(string path, IDictionary<int, byte[]> chunks, uint timestamp)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            byte[] header = new byte[2 * Sector];
            int sector = 2;
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                fs.Write(header, 0, header.Length);
                byte[] padding = new byte[Sector];
                foreach (int index in new SortedSet<int>(chunks.Keys))
                {
                    byte[] data = chunks[index];
                    int length = data.Length + 5;
                    int sectors = (length + Sector - 1) / Sector;
                    if (sectors > 255) continue;                       // cannot be stored in a region file
                    byte[] head = new byte[5];
                    BE.Put32(head, 0, (uint)(data.Length + 1));
                    head[4] = 2;                                       // zlib
                    fs.Write(head, 0, 5);
                    fs.Write(data, 0, data.Length);
                    int pad = sectors * Sector - length;
                    if (pad > 0) fs.Write(padding, 0, pad);

                    BE.Put32(header, index * 4, (uint)(sector << 8 | sectors));
                    BE.Put32(header, Sector + index * 4, timestamp);
                    sector += sectors;
                }
                fs.Position = 0;
                fs.Write(header, 0, header.Length);
            }
        }

        /// <summary>
        /// Java level.dat in the 1.12.2 layout. Every newer Java version upgrades it by itself when the world is
        /// opened (the chunks carry their own version number), so it serves both the "old" and the "new" output.
        /// </summary>
        public static byte[] BuildLevelDat(Dictionary<string, object> console, string fallbackName)
        {
            string name = N.Str(console, "LevelName");
            if (string.IsNullOrWhiteSpace(name)) name = string.IsNullOrWhiteSpace(fallbackName) ? "Console World" : fallbackName;
            int gameType = N.Int(console, "GameType", 0);
            if (gameType < 0 || gameType > 3) gameType = 0;
            int difficulty = N.Int(console, "Difficulty", 2);
            if (difficulty < 0 || difficulty > 3) difficulty = 2;

            Dictionary<string, object> d = new Dictionary<string, object>();
            d["DataVersion"] = 1343;
            Dictionary<string, object> version = new Dictionary<string, object>();
            version["Id"] = 1343; version["Name"] = "1.12.2"; version["Snapshot"] = (sbyte)0;
            d["Version"] = version;
            d["version"] = 19133;
            d["LevelName"] = name;
            // Seed removed. The console world is a fixed, finite set of chunks; a Java world is infinite and would
            // otherwise fill everything around the converted chunks with terrain generated from the seed. A void
            // superflat generator with no seed and no structures makes every chunk that was not converted an empty
            // (void) chunk instead, so the world only ever loads the chunks that actually came from the console save.
            d["RandomSeed"] = 0L;
            d["generatorName"] = "flat";
            d["generatorVersion"] = 0;
            d["generatorOptions"] = "3;minecraft:air;1;";      // one air layer = the void
            d["MapFeatures"] = (sbyte)0;                        // no seed-generated structures
            d["GameType"] = gameType;
            d["hardcore"] = (sbyte)(N.Int(console, "hardcore", 0) != 0 ? 1 : 0);
            d["allowCommands"] = (sbyte)(N.Int(console, "allowCommands", gameType == 1 ? 1 : 0) != 0 ? 1 : 0);
            d["Difficulty"] = (sbyte)difficulty;
            d["DifficultyLocked"] = (sbyte)0;
            d["initialized"] = (sbyte)1;
            d["SpawnX"] = N.Int(console, "SpawnX", 0);
            d["SpawnY"] = N.Int(console, "SpawnY", 64);
            d["SpawnZ"] = N.Int(console, "SpawnZ", 0);
            d["Time"] = N.Long(console, "Time", 0);
            d["DayTime"] = N.Long(console, "DayTime", N.Long(console, "Time", 0));
            d["LastPlayed"] = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds;
            d["SizeOnDisk"] = 0L;
            d["raining"] = (sbyte)(N.Int(console, "raining", 0) != 0 ? 1 : 0);
            d["rainTime"] = N.Int(console, "rainTime", 60000);
            d["thundering"] = (sbyte)(N.Int(console, "thundering", 0) != 0 ? 1 : 0);
            d["thunderTime"] = N.Int(console, "thunderTime", 60000);
            d["clearWeatherTime"] = N.Int(console, "clearWeatherTime", 0);
            d["BorderCenterX"] = 0.0; d["BorderCenterZ"] = 0.0;
            d["BorderSize"] = 60000000.0; d["BorderSizeLerpTarget"] = 60000000.0; d["BorderSizeLerpTime"] = 0L;
            d["BorderSafeZone"] = 5.0; d["BorderDamagePerBlock"] = 0.2; d["BorderWarningBlocks"] = 5.0; d["BorderWarningTime"] = 15.0;
            d["GameRules"] = new Dictionary<string, object>();

            Dictionary<string, object> root = new Dictionary<string, object>();
            root["Data"] = d;
            return NbtWriter.Gzip(NbtWriter.Write("", root));
        }
    }
}
