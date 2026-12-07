using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ConsoleNbtConverter
{
    /// <summary>"inspect": shows what is inside a console save (files, regions, chunk versions; optionally one chunk).</summary>
    public static class Inspect
    {
        public static string Describe(object v, int depth = 0)
        {
            if (v is Dictionary<string, object>)
            {
                var d = (Dictionary<string, object>)v;
                return "{" + string.Join(", ", d.Select(kv => kv.Key + ": " + Describe(kv.Value, depth + 1))) + "}";
            }
            if (v is List<object>) return "[" + string.Join(", ", ((List<object>)v).Select(x => Describe(x, depth + 1))) + "]";
            if (v is byte[]) return "bytes(" + ((byte[])v).Length + ")";
            if (v is int[]) return "ints(" + string.Join(",", ((int[])v).Take(8)) + (((int[])v).Length > 8 ? ",..." : "") + ")";
            if (v is long[]) return "longs(" + ((long[])v).Length + ")";
            if (v is string) return "\"" + v + "\"";
            if (v is sbyte) return v + "b";
            if (v is short) return v + "s";
            if (v is long) return v + "L";
            if (v is float) return ((float)v).ToString(System.Globalization.CultureInfo.InvariantCulture) + "f";
            if (v is double) return ((double)v).ToString(System.Globalization.CultureInfo.InvariantCulture) + "d";
            return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        }

        public static int Run(string input, ConsolePlatform platform, string regionName, int chunkX, int chunkZ, bool chunkGiven)
        {
            ConsoleSave save = ConsoleSave.Load(input, platform, Console.WriteLine);
            platform = ConsoleToConsole.ConfirmPlatform(save, platform, Console.WriteLine);
            Console.WriteLine("World: \"" + save.DisplayName() + "\"  platform: " + Platforms.Name(platform) + "  save version " + save.OldestVersion + " / " + save.LatestVersion);
            Dictionary<string, object> level = save.LevelData();
            if (level != null) Console.WriteLine("level.dat: " + Describe(level));

            foreach (SaveEntry f in save.Files)
            {
                if (!f.Name.EndsWith(".mcr", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("  " + f.Name.PadRight(32) + f.Data.Length + " bytes"); continue; }
                List<string> problems = new List<string>();
                List<RegionChunk> chunks = ConsoleRegion.Read(f.Data, platform, problems.Add);
                Dictionary<int, int> versions = new Dictionary<int, int>();
                foreach (RegionChunk c in chunks)
                {
                    int v = -1;
                    try { v = ConsoleChunkReader.VersionOf(c.GetRaw()); } catch (Exception) { }
                    int n; versions.TryGetValue(v, out n); versions[v] = n + 1;
                }
                Console.WriteLine("  " + f.Name.PadRight(32) + f.Data.Length + " bytes, " + chunks.Count + " chunk(s)  [" +
                                  string.Join(", ", versions.OrderBy(v => v.Key).Select(v => (v.Key == 0 ? "NBT" : "v" + v.Key) + " x " + v.Value)) + "]" +
                                  (problems.Count > 0 ? "  " + problems.Count + " unreadable" : ""));

                if (!chunkGiven || !string.Equals(ConsoleSave.CleanName(regionName), f.Name, StringComparison.OrdinalIgnoreCase)) continue;
                int index = (chunkX & 31) + (chunkZ & 31) * 32;
                RegionChunk stored = chunks.FirstOrDefault(c => c.Index == index);
                if (stored == null) { Console.WriteLine("      chunk " + chunkX + "," + chunkZ + " is not in this region file"); continue; }
                AquaticChunk chunk = ConsoleChunkReader.Parse(stored.GetRaw());
                Console.WriteLine("      chunk " + chunk.X + "," + chunk.Z + " version " + chunk.Version + " lastUpdate " + chunk.LastUpdate + " flags " + chunk.TerrainPopulatedFlags +
                                  " rle=" + stored.Rle + " newSave=" + stored.NewSave + " size " + stored.DecSize);
                Console.WriteLine("      biomes: " + string.Join(",", chunk.Biomes.Take(16)) + " ...   heightmap: " + string.Join(",", chunk.HeightMap.Take(16)) + " ...");
                if (chunk.TailNbt != null)
                    foreach (var kv in chunk.TailNbt)
                    {
                        List<object> list = kv.Value as List<object>;
                        Console.WriteLine("      " + kv.Key + ": " + (list == null ? Describe(kv.Value) : list.Count + " entr" + (list.Count == 1 ? "y" : "ies")));
                        if (list != null) foreach (object o in list) Console.WriteLine("        " + Describe(o));
                    }
            }
            return 0;
        }
    }
}
