using System;
using System.Collections.Generic;

namespace ConsoleNbtConverter
{
    /// <summary>
    /// Biomes of a Java chunk -> the console's 256 byte biome array (index z * 16 + x, one biome per column).
    /// Reads every Java layout:
    ///   up to 1.12   Level.Biomes   byte[256]
    ///   1.13 - 1.14  Level.Biomes   int[256]
    ///   1.15 - 1.17  Level.Biomes   int[1024]  (4 x 4 x 4 cells; the cell at sea level is used)
    ///   1.18+        sections[].biomes { palette of names, data }  (4 x 4 x 4 cells per section)
    /// Only biomes every console version has (ids 0 - 39) are written: variants and newer biomes become the
    /// biome they are a variant of, so grass / leaf colours, snow and rain stay right.
    /// </summary>
    public static class JavaBiomes
    {
        private static readonly Dictionary<string, byte> ByName = Build();

        private static Dictionary<string, byte> Build()
        {
            Dictionary<string, byte> m = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            Action<byte, string> add = (id, names) => { foreach (string n in names.Split(' ')) m[n] = id; };
            add(0, "ocean warm_ocean lukewarm_ocean cold_ocean");
            add(1, "plains sunflower_plains meadow the_void lush_caves dripstone_caves deep_dark");
            add(2, "desert desert_lakes");
            add(3, "mountains extreme_hills windswept_hills gravelly_mountains windswept_gravelly_hills modified_gravelly_mountains stony_peaks");
            add(4, "forest flower_forest cherry_grove");
            add(5, "taiga taiga_mountains");
            add(6, "swamp swampland swamp_hills mangrove_swamp");
            add(7, "river");
            add(8, "nether nether_wastes hell soul_sand_valley crimson_forest warped_forest basalt_deltas");
            add(9, "the_end sky small_end_islands end_midlands end_highlands end_barrens");
            add(10, "frozen_ocean deep_frozen_ocean");
            add(11, "frozen_river");
            add(12, "snowy_tundra snowy_plains ice_flats ice_spikes snowy_slopes");
            add(13, "snowy_mountains ice_mountains frozen_peaks jagged_peaks");
            add(14, "mushroom_fields mushroom_island");
            add(15, "mushroom_field_shore mushroom_island_shore");
            add(16, "beach beaches");
            add(17, "desert_hills");
            add(18, "wooded_hills forest_hills");
            add(19, "taiga_hills");
            add(20, "mountain_edge smaller_extreme_hills");
            add(21, "jungle modified_jungle bamboo_jungle");
            add(22, "jungle_hills bamboo_jungle_hills");
            add(23, "jungle_edge sparse_jungle modified_jungle_edge");
            add(24, "deep_ocean deep_warm_ocean deep_lukewarm_ocean deep_cold_ocean");
            add(25, "stone_shore stony_shore stone_beach");
            add(26, "snowy_beach cold_beach");
            add(27, "birch_forest tall_birch_forest old_growth_birch_forest");
            add(28, "birch_forest_hills tall_birch_hills");
            add(29, "dark_forest roofed_forest dark_forest_hills pale_garden");
            add(30, "snowy_taiga taiga_cold snowy_taiga_mountains grove");
            add(31, "snowy_taiga_hills taiga_cold_hills");
            add(32, "giant_tree_taiga old_growth_pine_taiga redwood_taiga giant_spruce_taiga old_growth_spruce_taiga");
            add(33, "giant_tree_taiga_hills redwood_taiga_hills giant_spruce_taiga_hills");
            add(34, "wooded_mountains extreme_hills_with_trees windswept_forest");
            add(35, "savanna shattered_savanna windswept_savanna");
            add(36, "savanna_plateau savanna_rock shattered_savanna_plateau");
            add(37, "badlands mesa eroded_badlands");
            add(38, "wooded_badlands_plateau wooded_badlands mesa_rock modified_wooded_badlands_plateau");
            add(39, "badlands_plateau mesa_clear_rock modified_badlands_plateau");
            return m;
        }

        // numeric Java ids above 39 -> the console biome used for them
        private static readonly Dictionary<int, byte> ById = new Dictionary<int, byte>
        {
            { 40, 9 }, { 41, 9 }, { 42, 9 }, { 43, 9 }, { 44, 0 }, { 45, 0 }, { 46, 0 }, { 47, 24 }, { 48, 24 }, { 49, 24 }, { 50, 10 },
            { 127, 1 }, { 129, 1 }, { 130, 2 }, { 131, 3 }, { 132, 4 }, { 133, 5 }, { 134, 6 }, { 140, 12 }, { 149, 21 }, { 151, 23 },
            { 155, 27 }, { 156, 28 }, { 157, 29 }, { 158, 30 }, { 160, 32 }, { 161, 33 }, { 162, 34 }, { 163, 35 }, { 164, 36 },
            { 165, 37 }, { 166, 38 }, { 167, 39 }, { 168, 21 }, { 169, 22 }, { 170, 8 }, { 171, 8 }, { 172, 8 }, { 173, 8 },
        };

        public static byte FromId(int id)
        {
            if (id >= 0 && id <= 39) return (byte)id;
            byte mapped;
            return ById.TryGetValue(id, out mapped) ? mapped : (byte)1;
        }

        public static byte FromName(string name)
        {
            string n = name ?? "";
            int colon = n.IndexOf(':');
            if (colon >= 0) n = n.Substring(colon + 1);
            byte id;
            return ByName.TryGetValue(n, out id) ? id : (byte)1;
        }

        private static object Find(Dictionary<string, object> node, string key, int depth)
        {
            object v;
            if (node.TryGetValue(key, out v)) return v;
            if (depth > 2) return null;
            foreach (object child in node.Values)
            {
                Dictionary<string, object> d = child as Dictionary<string, object>;
                if (d == null) continue;
                object r = Find(d, key, depth + 1);
                if (r != null) return r;
            }
            return null;
        }

        /// <summary>Console biome array of a parsed Java chunk, or null when the chunk carries no biomes.</summary>
        public static byte[] ToConsole(Dictionary<string, object> chunk)
        {
            try
            {
                object b = Find(chunk, "Biomes", 0);
                byte[] result = new byte[256];

                byte[] bytes = b as byte[];
                if (bytes != null && bytes.Length >= 256)
                {
                    for (int i = 0; i < 256; i++) result[i] = FromId(bytes[i]);
                    return result;
                }
                int[] ints = b as int[];
                if (ints != null && ints.Length == 256)
                {
                    for (int i = 0; i < 256; i++) result[i] = FromId(ints[i]);
                    return result;
                }
                if (ints != null && ints.Length >= 1024)
                {
                    int layer = Math.Min(ints.Length / 16 - 1, 16);          // the 4 block high layer that holds y 64
                    for (int z = 0; z < 16; z++)
                        for (int x = 0; x < 16; x++)
                            result[z * 16 + x] = FromId(ints[layer * 16 + (z >> 2) * 4 + (x >> 2)]);
                    return result;
                }

                // 1.18+: biomes per section
                List<object> sections = (Find(chunk, "sections", 0) ?? Find(chunk, "Sections", 0)) as List<object>;
                if (sections == null) return null;
                Dictionary<string, object> best = null;
                int bestDistance = int.MaxValue;
                foreach (object o in sections)
                {
                    Dictionary<string, object> s = o as Dictionary<string, object>;
                    if (s == null || !(N.Get(s, "biomes") is Dictionary<string, object>) || !s.ContainsKey("Y")) continue;
                    int distance = Math.Abs(Convert.ToInt32(s["Y"]) - 4);          // section 4 = y 64 - 79 (around sea level)
                    if (distance < bestDistance) { bestDistance = distance; best = (Dictionary<string, object>)s["biomes"]; }
                }
                if (best == null) return null;

                List<object> palette = N.List(best, "palette");
                if (palette == null || palette.Count == 0) return null;
                long[] data = N.Get(best, "data") as long[];
                int bits = 1;
                while ((1 << bits) < palette.Count) bits++;
                int perLong = 64 / bits;
                for (int z = 0; z < 16; z++)
                    for (int x = 0; x < 16; x++)
                    {
                        int index = 0;
                        if (data != null && palette.Count > 1)
                        {
                            int cell = (z >> 2) * 4 + (x >> 2);                     // lowest layer of the section
                            int li = cell / perLong;
                            if (li < data.Length) index = (int)(((ulong)data[li] >> ((cell % perLong) * bits)) & ((1UL << bits) - 1));
                        }
                        if (index >= palette.Count) index = 0;
                        result[z * 16 + x] = FromName(palette[index] as string);
                    }
                return result;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
