using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ConsoleNbtConverter
{
    using D = Dictionary<string, object>;

    /// <summary>
    /// Console world (Xbox 360 / PS3 / Wii U) -> Java world folder.
    ///
    ///   Old: Java 1.12.2 chunks - numeric block ids and data values. The console uses the same ids for everything
    ///        Java 1.12 has; Update Aquatic blocks (which 1.12 does not have) become their closest 1.12 block.
    ///   New: Java 1.16.5 chunks - block names and properties, read backwards out of BlocksV2.json. Aquatic blocks
    ///        and waterlogging are kept.
    ///
    /// Every newer Java version upgrades either format by itself when the world is opened.
    /// </summary>
    public static class ConsoleToJava
    {
        public const int OldDataVersion = 1343;      // Java 1.12.2
        public const int NewDataVersion = 2586;      // Java 1.16.5

        private class Stats
        {
            public int Chunks, Failed, TileEntities, Entities;
            public ConcurrentDictionary<string, int> Problems = new ConcurrentDictionary<string, int>();
            public ConcurrentDictionary<int, int> Versions = new ConcurrentDictionary<int, int>();
        }

        public static bool Convert(string input, ConsolePlatform from, string outputFolder, bool newFormat)
        {
            Stopwatch watch = Stopwatch.StartNew();
            Action<string> log = Console.WriteLine;
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string dbPath = Path.Combine(baseDir, "BlocksV2.json");

            ConsoleSave save = ConsoleSave.Load(input, from, log);
            if (!save.Regions().Any())
            {
                Console.WriteLine("[!] The save has no region (.mcr) files - nothing to convert.");
                return false;
            }
            from = ConsoleToConsole.ConfirmPlatform(save, from, log);

            // A 4th-generation save (Xbox One) stores 16-chunk regions; Java uses 32-chunk regions. Re-tile the
            // console regions to the 32-chunk grid first (still in the console's own format), so the conversion
            // below - which maps each console region straight onto a Java region - lands the chunks correctly.
            if (ConsoleRegion.RegionScale(from) != 32)
            {
                List<string> retileWarn = new List<string>();
                List<PlacedChunk> placed = ConsoleRegion.ReadPlacedChunks(save, from, ConsoleRegion.RegionScale(from), retileWarn.Add);
                int rr = ConsoleRegion.WritePlacedChunks(save, placed, from, 32, 0, retileWarn.Add);
                Console.WriteLine("[Convert] re-tiled " + placed.Count + " chunk(s) from " + ConsoleRegion.RegionScale(from) +
                                  "-chunk regions to the 32-chunk grid (" + rr + " region file(s)).");
            }

            ConsoleBlockMap blocks = null;
            if (File.Exists(dbPath)) blocks = new ConsoleBlockMap(dbPath);
            else if (newFormat)
            {
                Console.WriteLine("[!] BlocksV2.json must be next to the program for the 'new' (block names) output.");
                return false;
            }
            else Console.WriteLine("[!] BlocksV2.json not found: Update Aquatic blocks will be written as air.");

            ConsoleToJavaNbt nbt = new ConsoleToJavaNbt(newFormat, blocks, Path.Combine(baseDir, "Items.json"));
            Console.WriteLine("[Convert] " + Platforms.Name(from) + " -> Java " + (newFormat ? "1.16.5 format (block names)" : "1.12.2 format (block IDs)") + ": \"" + save.DisplayName() + "\"");

            outputFolder = Path.GetFullPath(outputFolder);
            Directory.CreateDirectory(outputFolder);
            uint now = (uint)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            Stats stats = new Stats();

            foreach (SaveEntry region in save.Regions())
            {
                int dimension, rx, rz;
                if (!ConsoleRegion.ParseName(region.Name, out dimension, out rx, out rz))
                {
                    Console.WriteLine("  [!] " + region.Name + ": unknown region name, skipped.");
                    continue;
                }
                List<string> problems = new List<string>();
                List<RegionChunk> list = ConsoleRegion.Read(region.Data, from, problems.Add);
                ConcurrentDictionary<int, byte[]> output = new ConcurrentDictionary<int, byte[]>();
                int failedBefore = stats.Failed;

                Parallel.ForEach(list, stored =>
                {
                    try
                    {
                        AquaticChunk chunk = ConsoleChunkReader.Parse(stored.GetRaw());
                        stats.Versions.AddOrUpdate(chunk.Version, 1, (k, v) => v + 1);
                        int cx = rx * 32 + (stored.Index & 31), cz = rz * 32 + (stored.Index >> 5);
                        ChunkBuilder builder = new ChunkBuilder(chunk, cx, cz, dimension, blocks, nbt, stats);
                        D root = newFormat ? builder.BuildNew() : builder.BuildOld();
                        byte[] bytes = NbtWriter.Write("", root);
                        output[stored.Index] = Zlib.Compress(bytes, 0, bytes.Length);
                        Interlocked.Increment(ref stats.Chunks);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref stats.Failed);
                        stats.Problems.AddOrUpdate(ex.Message, 1, (k, v) => v + 1);
                    }
                });

                string folder = dimension == 0 ? "region" : Path.Combine(dimension == -1 ? "DIM-1" : "DIM1", "region");
                if (output.Count > 0)
                    JavaAnvil.WriteRegion(Path.Combine(outputFolder, folder, "r." + rx + "." + rz + ".mca"), output, now);
                int unreadable = Math.Max(0, ConsoleRegion.CountChunks(region.Data, from) - list.Count);
                int bad = unreadable + (stats.Failed - failedBefore);
                Console.WriteLine("  " + region.Name + ": " + output.Count + " chunk(s)" + (bad > 0 ? ", " + bad + " could not be converted" : ""));
                foreach (string p in problems.Take(3)) Console.WriteLine("      [!] " + p);
                stats.Failed += unreadable;
                if (unreadable > 0) stats.Problems.AddOrUpdate("chunk could not be unpacked (" + problems.FirstOrDefault() + ")", unreadable, (k, v) => v + unreadable);
            }

            if (stats.Chunks == 0)
            {
                Console.WriteLine("[!] No chunk could be converted.");
                foreach (KeyValuePair<string, int> p in stats.Problems.OrderByDescending(p => p.Value).Take(5)) Console.WriteLine("    " + p.Value + " x " + p.Key);
                return false;
            }

            File.WriteAllBytes(Path.Combine(outputFolder, "level.dat"), JavaAnvil.BuildLevelDat(save.LevelData(), save.DisplayName()));
            int maps = MapFiles.ConsoleToJava(save, outputFolder, newFormat, Console.WriteLine);
            if (maps > 0) Console.WriteLine("[Convert] " + maps + " map(s) written to data\\.");

            // Keep the console's requiredGameRules.grf so a later Java -> console round trip can restore it exactly:
            // a plain copy next to the world, and the same data hidden on signs inside the world (sealed in bedrock,
            // far from spawn). Java To Console reads either one back.
            SaveEntry grf = save.Find(GameRulesFile.FileName);
            if (grf != null && grf.Data != null)
            {
                try { File.WriteAllBytes(Path.Combine(outputFolder, GameRulesFile.FileName), grf.Data); } catch (Exception ex) { Console.WriteLine("[!] " + GameRulesFile.FileName + " could not be copied: " + ex.Message); }
                byte[] grfBody = GameRulesFile.ReadBody(grf.Data, from);
                if (grfBody != null && GrfSigns.WriteToWorld(outputFolder, grfBody))
                    Console.WriteLine("[Convert] " + GameRulesFile.FileName + " kept (a copy next to the world and hidden signs at chunk " + GrfSigns.ChunkX + " / " + GrfSigns.ChunkZ + ") so it survives a round trip back to a console.");
                else
                    Console.WriteLine("[Convert] " + GameRulesFile.FileName + " copied next to the world.");
            }

            // Lossless store (items/blocks the console could not hold from a previous Java→Console pass).
            // Carried as a sidecar next to the console save; we write it into the Java world as both a file and
            // hidden signs (chunk 1000001/1000000). Existing entries are never overwritten.
            try
            {
                string side = null;
                // Prefer a sidecar sitting next to the console save (output of a prior Java→Console).
                if (!string.IsNullOrEmpty(input))
                {
                    string dir = File.Exists(input) ? Path.GetDirectoryName(input) : input;
                    if (!string.IsNullOrEmpty(dir))
                    {
                        string candidate = Path.Combine(dir, LosslessStore.SidecarFileName);
                        if (File.Exists(candidate)) side = candidate;
                    }
                }
                if (side == null)
                {
                    string candidate = Path.Combine(outputFolder, LosslessStore.SidecarFileName);
                    if (File.Exists(candidate)) side = candidate;
                }
                if (side != null)
                {
                    var entries = LosslessStore.DeserializeEntries(File.ReadAllBytes(side));
                    if (entries != null && entries.Count > 0)
                    {
                        if (LosslessStore.WriteToWorld(outputFolder, entries))
                            Console.WriteLine("[Lossless] " + entries.Count + " preserved item(s)/block(s) written into the Java world (hidden chunk " + LosslessStore.ChunkX + " / " + LosslessStore.ChunkZ + " + " + LosslessStore.SidecarFileName + "). Existing entries were not overwritten.");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("[!] Lossless store could not be carried into the Java world: " + ex.Message);
            }

            Console.WriteLine("[Convert] " + stats.Chunks + " chunk(s), " + stats.TileEntities + " block entities, " + stats.Entities + " entities written in " +
                              (watch.ElapsedMilliseconds / 1000.0).ToString("0.0") + " s.");
            Console.WriteLine("[Convert] Chunk versions in the save: " + string.Join(", ", stats.Versions.OrderBy(v => v.Key).Select(v => (v.Key == 0 ? "NBT" : "v" + v.Key) + " x " + v.Value)));
            if (stats.Failed > 0)
            {
                Console.WriteLine("[!] " + stats.Failed + " chunk(s) could not be converted:");
                foreach (KeyValuePair<string, int> p in stats.Problems.OrderByDescending(p => p.Value).Take(8)) Console.WriteLine("    " + p.Value + " x " + p.Key);
            }
            if (blocks != null)
            {
                List<KeyValuePair<int, int>> unmapped = blocks.Unmapped.ToList();
                if (unmapped.Count > 0)
                {
                    string report = Path.Combine(outputFolder, "UnmappedConsoleBlocks.txt");
                    File.WriteAllLines(report, new[] { "Console blocks without a row in BlocksV2.json (written as air): block id : data value  (times met)" }
                        .Concat(unmapped.Select(u => (u.Key >> 4) + " : " + (u.Key & 15) + "  (" + u.Value + ")")).ToArray());
                    Console.WriteLine("[Blocks] " + unmapped.Count + " console block value(s) without a Java equivalent are listed in " + report);
                }
            }

            Console.WriteLine();
            Console.WriteLine("=== Done ===");
            Console.WriteLine("  " + outputFolder);
            Console.WriteLine("Copy this folder into .minecraft" + Path.DirectorySeparatorChar + "saves. " +
                              (newFormat ? "It opens in Java 1.16.5 and every newer version." : "It opens in Java 1.12.2 and every newer version."));
            return true;
        }

        // ==================================================================
        //  One chunk
        // ==================================================================

        private sealed class ChunkBuilder
        {
            private readonly AquaticChunk _c;
            private readonly int _cx, _cz, _dimension;
            private readonly ConsoleBlockMap _map;
            private readonly ConsoleToJavaNbt _nbt;
            private readonly Stats _stats;
            private readonly byte[] _blocks, _liquid;
            private readonly Dictionary<int, D> _tiles = new Dictionary<int, D>();        // local position -> console tile entity
            private readonly Dictionary<int, JavaState> _plain = new Dictionary<int, JavaState>();

            public ChunkBuilder(AquaticChunk chunk, int cx, int cz, int dimension, ConsoleBlockMap map, ConsoleToJavaNbt nbt, Stats stats)
            {
                _c = chunk; _cx = cx; _cz = cz; _dimension = dimension; _map = map; _nbt = nbt; _stats = stats;
                _blocks = chunk.Blocks;
                _liquid = chunk.Submerged ?? new byte[131072];

                foreach (D te in TailList("TileEntities"))
                {
                    if (!N.Has(te, "x") || !N.Has(te, "y") || !N.Has(te, "z")) continue;
                    int x = N.Int(te, "x", 0), y = N.Int(te, "y", 0), z = N.Int(te, "z", 0);
                    if ((x >> 4) != cx || (z >> 4) != cz || y < 0 || y > 255) continue;
                    _tiles[Local(x & 15, y, z & 15)] = te;
                }
            }

            private IEnumerable<D> TailList(string key)
            {
                List<object> list = _c.TailNbt != null ? N.List(_c.TailNbt, key) : null;
                return list == null ? Enumerable.Empty<D>() : list.OfType<D>();
            }

            private static int Local(int x, int y, int z) { return (x * 16 + z) * 256 + y; }

            /// <summary>Raw 16 bit tile: bits 0-3 data, 4-14 block id, 15 waterlogged.</summary>
            private int Tile(int x, int y, int z)
            {
                if (y < 0 || y > 255) return 0;
                int o = Local(x, y, z) * 2;
                return _blocks[o] | _blocks[o + 1] << 8;
            }

            private int Liquid(int x, int y, int z)
            {
                int o = Local(x, y, z) * 2;
                return _liquid[o] | _liquid[o + 1] << 8;
            }

            private static int Nibble(byte[] columns, int x, int y, int z)
            {
                int n = (x * 16 + z) * 128 + (y & 127);
                return (columns[(y >> 7) * 16384 + (n >> 1)] >> ((n & 1) * 4)) & 15;
            }

            private D Common(D level)
            {
                level["xPos"] = _cx;
                level["zPos"] = _cz;
                level["LastUpdate"] = _c.LastUpdate;
                level["InhabitedTime"] = _c.InhabitedTime;
                return level;
            }

            private List<object> Entities()
            {
                List<object> result = new List<object>();
                foreach (D e in TailList("Entities"))
                {
                    D converted = _nbt.ConvertEntity(e, 0);
                    if (converted != null) result.Add(converted);
                }
                Interlocked.Add(ref _stats.Entities, result.Count);
                return result;
            }

            // ----------------------------------------------------------
            //  Old: Java 1.12.2
            // ----------------------------------------------------------

            /// <summary>Java 1.12 id * 16 + data for a console block that Java 1.12 does not have (ids above 255).</summary>
            private int LegacySubstitute(int tile, bool wet)
            {
                int water = 9 << 4, air = 0;
                if (_map == null) return wet ? water : air;
                JavaState s = _map.Get(tile);
                string n = s.Name.Substring(s.Name.IndexOf(':') + 1);
                int data = tile & 15;
                string[] woods = { "oak", "spruce", "birch", "jungle", "acacia", "dark_oak" };

                if (n.StartsWith("stripped_") && (n.EndsWith("_log") || n.EndsWith("_wood")))
                {
                    int w = Array.IndexOf(woods, n.Substring(9, n.LastIndexOf('_') - 9));
                    int axis = s.Prop("axis") == "x" ? 4 : s.Prop("axis") == "z" ? 8 : 0;
                    if (n.EndsWith("_wood")) axis = 12;
                    if (w >= 0) return ((w < 4 ? 17 : 162) << 4) | (w & 3) | axis;
                }
                if (n.EndsWith("_wood"))
                {
                    int w = Array.IndexOf(woods, n.Substring(0, n.Length - 5));
                    if (w >= 0) return ((w < 4 ? 17 : 162) << 4) | (w & 3) | 12;
                }
                if (n.EndsWith("_trapdoor")) return 96 << 4 | data;
                if (n.EndsWith("_button")) return 143 << 4 | data;
                if (n.EndsWith("_pressure_plate")) return 72 << 4 | (data & 1);
                if (n.EndsWith("prismarine_stairs") || n.EndsWith("prismarine_brick_stairs")) return 109 << 4 | (data & 7);
                if (n.EndsWith("prismarine_slab") || n.EndsWith("prismarine_brick_slab"))
                    return s.Prop("type") == "double" ? 43 << 4 | 5 : 44 << 4 | 5 | (s.Prop("type") == "top" ? 8 : 0);
                if (n == "pumpkin" || n == "carved_pumpkin") return 86 << 4 | (data & 3);
                if (n == "blue_ice") return 174 << 4;
                if (n == "dried_kelp_block") return 159 << 4 | 13;
                if (n.StartsWith("dead_") && n.EndsWith("_coral_block")) return 251 << 4 | 8;
                if (n.EndsWith("_coral_block"))
                {
                    switch (n.Substring(0, n.IndexOf('_')))
                    {
                        case "tube": return 251 << 4 | 11;
                        case "brain": return 251 << 4 | 6;
                        case "bubble": return 251 << 4 | 10;
                        case "fire": return 251 << 4 | 14;
                        default: return 251 << 4 | 4;
                    }
                }
                if (n == "kelp" || n == "kelp_plant" || n == "seagrass" || n == "tall_seagrass" || n == "bubble_column") return water;
                return wet ? water : air;                       // sea pickles, coral fans, turtle eggs, conduits ...
            }

            public D BuildOld()
            {
                D level = Common(new D());
                level["TerrainPopulated"] = (sbyte)1;
                level["LightPopulated"] = (sbyte)1;
                level["Biomes"] = (byte[])_c.Biomes.Clone();
                int[] heightMap = new int[256];
                for (int i = 0; i < 256; i++) heightMap[i] = _c.HeightMap[i];
                level["HeightMap"] = heightMap;

                List<object> sections = new List<object>();
                for (int sy = 0; sy < 16; sy++)
                {
                    byte[] ids = null, data = null, sky = null, light = null;
                    for (int x = 0; x < 16; x++)
                        for (int z = 0; z < 16; z++)
                            for (int y = 0; y < 16; y++)
                            {
                                int gy = sy * 16 + y;
                                int tile = Tile(x, gy, z);
                                bool wet = (tile & 0x8000) != 0 || Liquid(x, gy, z) != 0;
                                tile &= ConsoleBlockMap.TileMask;
                                if (tile == 0 && !wet) continue;
                                if ((tile >> 4) > 255) tile = LegacySubstitute(tile, wet);
                                else if (tile == 0) tile = 9 << 4;                    // water without a block in it
                                if (tile == 0) continue;

                                if (ids == null) { ids = new byte[4096]; data = new byte[2048]; }
                                int i = y << 8 | z << 4 | x;
                                ids[i] = (byte)(tile >> 4);
                                data[i >> 1] |= (byte)((tile & 15) << ((i & 1) * 4));
                            }
                    if (ids == null) continue;

                    sky = new byte[2048]; light = new byte[2048];
                    for (int x = 0; x < 16; x++)
                        for (int z = 0; z < 16; z++)
                            for (int y = 0; y < 16; y++)
                            {
                                int i = y << 8 | z << 4 | x, shift = (i & 1) * 4;
                                sky[i >> 1] |= (byte)(Nibble(_c.SkyLight, x, sy * 16 + y, z) << shift);
                                light[i >> 1] |= (byte)(Nibble(_c.BlockLight, x, sy * 16 + y, z) << shift);
                            }

                    D section = new D();
                    section["Y"] = (sbyte)sy;
                    section["Blocks"] = ids;
                    section["Data"] = data;
                    section["BlockLight"] = light;
                    section["SkyLight"] = sky;
                    sections.Add(section);
                }
                level["Sections"] = sections;
                level["Entities"] = Entities();

                List<object> tiles = new List<object>();
                foreach (D te in _tiles.Values)
                {
                    D converted = _nbt.ConvertTileEntity(te, null);
                    if (converted != null) tiles.Add(converted);
                }
                level["TileEntities"] = tiles;
                Interlocked.Add(ref _stats.TileEntities, tiles.Count);

                List<object> ticks = new List<object>();
                foreach (D t in TailList("TileTicks"))
                {
                    object id = N.Get(t, "i");
                    if (N.IsNumber(id) && (System.Convert.ToInt32(id) <= 0 || System.Convert.ToInt32(id) > 255)) continue;
                    if (!N.Has(t, "x") || !N.Has(t, "y") || !N.Has(t, "z")) continue;
                    D tick = new D();
                    tick["i"] = id is string ? id : (object)System.Convert.ToInt32(id);
                    tick["x"] = N.Int(t, "x", 0); tick["y"] = N.Int(t, "y", 0); tick["z"] = N.Int(t, "z", 0);
                    tick["t"] = N.Int(t, "t", 1);
                    tick["p"] = N.Int(t, "p", 0);
                    ticks.Add(tick);
                }
                if (ticks.Count > 0) level["TileTicks"] = ticks;

                D root = new D();
                root["DataVersion"] = OldDataVersion;
                root["Level"] = level;
                return root;
            }

            // ----------------------------------------------------------
            //  New: Java 1.16.5
            // ----------------------------------------------------------

            private static readonly string[] SkullNames = { "skeleton_skull", "wither_skeleton_skull", "zombie_head", "player_head", "creeper_head", "dragon_head" };
            private static readonly string[] SkullFacing = { "north", "south", "west", "east" };
            private static readonly string[] DoorFacing = { "east", "south", "west", "north" };
            private static readonly string[] TallPlants = { "sunflower", "lilac", "tall_grass", "large_fern", "rose_bush", "peony" };
            private static readonly string[] Saplings = { "oak", "spruce", "birch", "jungle", "acacia", "dark_oak" };
            private static readonly string[] Flowers = { "poppy", "blue_orchid", "allium", "azure_bluet", "red_tulip", "orange_tulip", "white_tulip", "pink_tulip", "oxeye_daisy" };

            private static bool IsDoor(int id) { return id == 64 || id == 71 || (id >= 193 && id <= 197); }

            private static string PottedName(D te)
            {
                if (te == null) return "flower_pot";
                object item = N.Get(te, "Item");
                int data = N.Int(te, "Data", 0);
                int id = 0;
                if (N.IsNumber(item)) id = System.Convert.ToInt32(item);
                else if (item is string)
                {
                    string n = (string)item;
                    n = n.Substring(n.IndexOf(':') + 1).ToLowerInvariant();
                    switch (n)
                    {
                        case "sapling": id = 6; break; case "tallgrass": id = 31; break; case "deadbush": id = 32; break;
                        case "yellow_flower": id = 37; break; case "red_flower": id = 38; break; case "brown_mushroom": id = 39; break;
                        case "red_mushroom": id = 40; break; case "cactus": id = 81; break;
                    }
                }
                switch (id)
                {
                    case 6: return "potted_" + Saplings[Math.Min(data & 7, 5)] + "_sapling";
                    case 31: return "potted_fern";
                    case 32: return "potted_dead_bush";
                    case 37: return "potted_dandelion";
                    case 38: return "potted_" + Flowers[Math.Min(Math.Max(data, 0), 8)];
                    case 39: return "potted_brown_mushroom";
                    case 40: return "potted_red_mushroom";
                    case 81: return "potted_cactus";
                }
                return "flower_pot";
            }

            /// <summary>Blocks whose Java state needs nothing but their own tile value. Cached per chunk.</summary>
            private JavaState Plain(int tile)
            {
                JavaState s;
                if (_plain.TryGetValue(tile, out s)) return s;
                s = _map.Get(tile);
                // leaves that may decay: "distance 1" keeps them alive; Java corrects the value itself when a block next to them changes
                if (s.Name.EndsWith("_leaves") && s.Prop("persistent") != "true") s = _map.With(_map.With(s, "persistent", "false"), "distance", "1");
                _plain[tile] = s;
                return s;
            }

            /// <summary>The Java state of the block at a position, with everything the console keeps outside the tile value.</summary>
            private JavaState StateAt(int x, int y, int z)
            {
                int raw = Tile(x, y, z);
                int liquid = Liquid(x, y, z);
                if (raw == 0 && liquid == 0) return _map.Air;

                bool wet = (raw & 0x8000) != 0 || liquid != 0;
                int tile = raw & ConsoleBlockMap.TileMask;
                int id = tile >> 4, data = tile & 15;
                JavaState s;

                if (tile == 0) s = _map.Air;
                else if (id == 26)                                               // bed: colour in the tile entity
                {
                    D te; _tiles.TryGetValue(Local(x, y, z), out te);
                    int color = te != null ? N.Int(te, "color", 14) : 14;
                    s = _map.Renamed(Plain(tile), "minecraft:" + ConsoleBlockMap.DyeNames[color & 15] + "_bed");
                }
                else if (id == 176 || id == 177)                                 // banner: base colour in the tile entity (dye damage order)
                {
                    D te; _tiles.TryGetValue(Local(x, y, z), out te);
                    int color = 15 - (N.Int(te, "Base", 15) & 15);
                    s = _map.Renamed(Plain(tile), "minecraft:" + ConsoleBlockMap.DyeNames[color] + (id == 177 ? "_wall_banner" : "_banner"));
                }
                else if (id == 144)                                              // skull: kind and rotation in the tile entity
                {
                    D te; _tiles.TryGetValue(Local(x, y, z), out te);
                    int type = N.Int(te, "SkullType", 0);
                    string name = SkullNames[type >= 0 && type < SkullNames.Length ? type : 0];
                    if (data >= 2 && data <= 5)
                        s = _map.State("minecraft:" + name.Replace("_skull", "_wall_skull").Replace("_head", "_wall_head"), "facing", SkullFacing[data - 2]);
                    else
                        s = _map.State("minecraft:" + name, "rotation", (N.Int(te, "Rot", 0) & 15).ToString());
                }
                else if (id == 140)                                              // flower pot: the plant is in the tile entity
                {
                    D te; _tiles.TryGetValue(Local(x, y, z), out te);
                    s = _map.State("minecraft:" + PottedName(te));
                }
                else if (id == 25)                                               // note block: the note is in the tile entity
                {
                    D te; _tiles.TryGetValue(Local(x, y, z), out te);
                    int note = N.Int(te, "note", 0);
                    s = _map.State("minecraft:note_block", "note", Math.Max(0, Math.Min(24, note)).ToString(), "powered", "false");
                }
                else if (id == 69)                                               // lever: give it a definite face + facing so it round-trips
                {
                    // console data 0-7 = orientation (bit 8 = powered). The console stores only one axis per ceiling
                    // / floor lever, so a canonical facing is chosen that maps back to the same console value.
                    string face, facing;
                    switch (data & 7)
                    {
                        case 0: face = "ceiling"; facing = "east"; break;
                        case 1: face = "wall"; facing = "east"; break;
                        case 2: face = "wall"; facing = "west"; break;
                        case 3: face = "wall"; facing = "south"; break;
                        case 4: face = "wall"; facing = "north"; break;
                        case 5: face = "floor"; facing = "north"; break;
                        case 6: face = "floor"; facing = "east"; break;
                        default: face = "ceiling"; facing = "north"; break;     // 7
                    }
                    s = _map.State("minecraft:lever", "face", face, "facing", facing, "powered", (data & 8) != 0 ? "true" : "false");
                }
                else if (id == 175)                                              // two block high plants: the top half only says "top"
                {
                    bool upper = (data & 8) != 0;
                    int kind = upper ? Tile(x, y - 1, z) & 7 : data & 7;
                    if (upper && ((Tile(x, y - 1, z) >> 4) & 0x7FF) != 175) kind = 2;
                    s = _map.State("minecraft:" + TallPlants[Math.Min(kind, 5)], "half", upper ? "upper" : "lower");
                }
                else if (IsDoor(id))                                             // doors: direction in the lower half, hinge in the upper half
                {
                    bool upper = (data & 8) != 0;
                    int other = Tile(x, upper ? y - 1 : y + 1, z) & ConsoleBlockMap.TileMask;
                    bool pair = (other >> 4) == id && ((other & 8) != 0) != upper;
                    int lower = upper ? (pair ? other & 15 : 0) : data;
                    int top = upper ? data : (pair ? other & 15 : 8);
                    s = _map.State(Plain(tile).Name,
                        "facing", DoorFacing[lower & 3], "half", upper ? "upper" : "lower", "hinge", (top & 1) != 0 ? "right" : "left",
                        "open", (lower & 4) != 0 ? "true" : "false", "powered", (top & 2) != 0 ? "true" : "false");
                }
                else
                {
                    s = Plain(tile);
                    if (s.Name == "minecraft:kelp")
                    {
                        // the console has one kelp block; in Java only the tip is "kelp", the stalk below is "kelp_plant"
                        if (_map.Get(Tile(x, y + 1, z)).Name == "minecraft:kelp") s = _map.State("minecraft:kelp_plant");
                    }
                    else if (id == 2 || id == 110 || (id == 3 && data == 2))
                    {
                        int above = (Tile(x, y + 1, z) >> 4) & 0x7FF;
                        if (above == 78 || above == 80) s = _map.With(s, "snowy", "true");
                    }
                }

                if (wet)
                {
                    if (s.IsAir)
                    {
                        int level = ((liquid >> 4) & 0x7FF) == 8 || ((liquid >> 4) & 0x7FF) == 9 ? liquid & 15 : 0;
                        s = _map.State("minecraft:water", "level", level.ToString());
                    }
                    else if (_map.CanBeWaterlogged(s)) s = _map.With(s, "waterlogged", "true");
                }
                return s;
            }

            public D BuildNew()
            {
                D level = Common(new D());
                level["Status"] = "full";

                // biomes: one value per 4 x 4 x 4 cell, the same column value at every height
                int[] biomes = new int[1024];
                for (int i = 0; i < 1024; i++)
                {
                    int bx = (i & 3) * 4 + 1, bz = ((i >> 2) & 3) * 4 + 1;
                    biomes[i] = _c.Biomes[bz * 16 + bx];
                }
                level["Biomes"] = biomes;

                List<object> sections = new List<object>();
                D indices = new D();
                JavaState[] states = new JavaState[4096];

                for (int sy = 0; sy < 16; sy++)
                {
                    bool any = false;
                    List<int> update = null;
                    for (int x = 0; x < 16; x++)
                        for (int z = 0; z < 16; z++)
                            for (int y = 0; y < 16; y++)
                            {
                                int gy = sy * 16 + y;
                                int i = y << 8 | z << 4 | x;
                                int o = Local(x, gy, z) * 2;
                                JavaState s;
                                if (_blocks[o] == 0 && _blocks[o + 1] == 0 && _liquid[o] == 0 && _liquid[o + 1] == 0) s = _map.Air;
                                else
                                {
                                    s = StateAt(x, gy, z);
                                    if (!s.IsAir) any = true;
                                    if (s.NeedsUpdate) { if (update == null) update = new List<int>(); update.Add(i); }
                                }
                                states[i] = s;
                            }
                    if (!any) continue;

                    List<JavaState> palette = new List<JavaState>();
                    Dictionary<JavaState, int> lookup = new Dictionary<JavaState, int>();
                    int[] index = new int[4096];
                    palette.Add(_map.Air); lookup[_map.Air] = 0;
                    for (int i = 0; i < 4096; i++)
                    {
                        int p;
                        if (!lookup.TryGetValue(states[i], out p)) { p = palette.Count; palette.Add(states[i]); lookup[states[i]] = p; }
                        index[i] = p;
                    }

                    // 1.16+: 4096 entries, 'bits' each, never split across two longs
                    int bits = 4;
                    while ((1 << bits) < palette.Count) bits++;
                    int perLong = 64 / bits;
                    long[] packed = new long[(4096 + perLong - 1) / perLong];
                    for (int i = 0; i < 4096; i++) packed[i / perLong] |= (long)index[i] << ((i % perLong) * bits);

                    D section = new D();
                    section["Y"] = (sbyte)sy;
                    section["Palette"] = palette.Select(p => (object)p.ToNbt()).ToList();
                    section["BlockStates"] = packed;
                    sections.Add(section);
                    if (update != null) indices[sy.ToString()] = update.ToArray();
                }
                level["Sections"] = sections;

                // fences, walls, panes, stairs, chests, redstone ...: Java works out their connections when it first loads the chunk
                if (indices.Count > 0)
                {
                    D upgrade = new D();
                    upgrade["Indices"] = indices;
                    upgrade["Sides"] = (sbyte)0;
                    level["UpgradeData"] = upgrade;
                }

                level["Entities"] = Entities();

                List<object> tiles = new List<object>();
                foreach (KeyValuePair<int, D> kv in _tiles)
                {
                    int local = kv.Key, y = local & 255, xz = local >> 8;
                    JavaState s = StateAt(xz >> 4, y, xz & 15);
                    if (s.IsAir) continue;
                    D converted = _nbt.ConvertTileEntity(kv.Value, s.Name);
                    if (converted != null) tiles.Add(converted);
                }
                level["TileEntities"] = tiles;
                Interlocked.Add(ref _stats.TileEntities, tiles.Count);

                List<object> blockTicks = new List<object>(), fluidTicks = new List<object>();
                HashSet<int> seen = new HashSet<int>();
                foreach (D t in TailList("TileTicks"))
                {
                    if (!N.Has(t, "x") || !N.Has(t, "y") || !N.Has(t, "z")) continue;
                    int x = N.Int(t, "x", 0), y = N.Int(t, "y", 0), z = N.Int(t, "z", 0);
                    if ((x >> 4) != _cx || (z >> 4) != _cz || y < 0 || y > 255) continue;
                    if (!seen.Add(Local(x & 15, y, z & 15))) continue;
                    JavaState s = StateAt(x & 15, y, z & 15);
                    if (s.IsAir) continue;
                    D tick = new D();
                    bool fluid = s.Name == "minecraft:water" || s.Name == "minecraft:lava";
                    tick["i"] = fluid ? (s.Prop("level") == "0" ? s.Name : s.Name.Replace("minecraft:", "minecraft:flowing_")) : s.Name;
                    tick["x"] = x; tick["y"] = y; tick["z"] = z;
                    tick["t"] = Math.Max(1, N.Int(t, "t", 1));
                    tick["p"] = N.Int(t, "p", 0);
                    (fluid ? fluidTicks : blockTicks).Add(tick);
                }
                if (blockTicks.Count > 0) level["TileTicks"] = blockTicks;
                if (fluidTicks.Count > 0) level["LiquidTicks"] = fluidTicks;

                D root = new D();
                root["DataVersion"] = NewDataVersion;
                root["Level"] = level;
                return root;
            }
        }
    }
}
