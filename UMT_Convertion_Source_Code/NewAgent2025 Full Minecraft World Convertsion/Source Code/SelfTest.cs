using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;

namespace ConsoleNbtConverter
{
    /// <summary>Checks the block database and the compiler/decompiler round trip. Run with the argument "selftest".</summary>
    public static class SelfTest
    {
        private static int _passed, _failed;

        private static void Check(bool ok, string what)
        {
            if (ok) { _passed++; return; }
            _failed++;
            Console.WriteLine("  [FAIL] " + what);
        }

        public static int Run(string blocksJsonPath)
        {
            _passed = 0; _failed = 0;

            Console.WriteLine("[Self test] RLE");
            TestRle();

            Console.WriteLine("[Self test] compiler <-> decompiler");
            TestCompilerRoundTrip(false);
            TestCompilerRoundTrip(true);

            if (File.Exists(blocksJsonPath))
            {
                Console.WriteLine("[Self test] BlocksV2.json");
                TestDatabase(blocksJsonPath);
                Console.WriteLine("[Self test] Java chunk -> console chunk");
                TestConverter(blocksJsonPath);
                Console.WriteLine("[Self test] world below y 0");
                TestYOffset();
                Console.WriteLine("[Self test] light storage");
                TestLightStorage();
                Console.WriteLine("[Self test] lighting");
                TestLighting();
                Console.WriteLine("[Self test] Java 1.12 and older chunk");
                TestLegacyChunk();
            }
            else
            {
                Console.WriteLine("[Self test] BlocksV2.json not found next to the program, database test skipped.");
            }

            Console.WriteLine("[Self test] " + _passed + " passed, " + _failed + " failed.");
            return _failed == 0 ? 0 : 1;
        }

        private static void TestRle()
        {
            Random rnd = new Random(1);
            for (int round = 0; round < 50; round++)
            {
                List<byte> data = new List<byte>();
                int length = rnd.Next(1, 3000);
                while (data.Count < length)
                {
                    byte value = rnd.Next(4) == 0 ? (byte)255 : (byte)rnd.Next(256);
                    int run = rnd.Next(3) == 0 ? rnd.Next(1, 600) : rnd.Next(1, 4);
                    for (int i = 0; i < run; i++) data.Add(value);
                }
                byte[] original = data.ToArray();
                byte[] decoded = AquaticChunkDecompiler.RleDecode(AquaticChunkCompiler.RleEncodeHtmlLogic(original));
                Check(decoded.SequenceEqual(original), "RLE round trip #" + round);
            }
        }

        /// <summary>Builds a console chunk full of every cube kind (empty, uniform, 2/4/8/16 and 30 tile palettes).</summary>
        public static Dictionary<string, object> MakeTestChunk(int seed, int chunkX, int chunkZ)
        {
            Random rnd = new Random(seed);
            byte[] blocks = new byte[AquaticChunkCompiler.BLOCKS_BYTES];

            // tile = 2 bytes. index = ((x * 16 + z) * 256 + y) * 2
            for (int x = 0; x < 16; x++)
            {
                for (int z = 0; z < 16; z++)
                {
                    int surface = 60 + (x * 3 + z * 5) % 9;
                    for (int y = 0; y < 256; y++)
                    {
                        int p = ((x * 16 + z) * 256 + y) * 2;
                        byte b0 = 0, b1 = 0;
                        if (y < 5) { b0 = 0x60; b1 = 0x0A; }                             // barrier-like
                        else if (y < surface - 4) { b0 = 0x10; b1 = 0x00; }             // stone (uniform cubes)
                        else if (y < surface) { b0 = (byte)(0x20 + rnd.Next(3)); b1 = 0; } // dirt-ish, few types
                        else if (y == surface) { b0 = 0x20; b1 = 0; }
                        else if (y < 100 && rnd.Next(12) == 0) { b0 = (byte)rnd.Next(256); b1 = (byte)rnd.Next(256); } // noise: palettes up to 14 bit
                        else if (y >= 120 && y < 124) { b0 = 0x57; b1 = 0x83; }        // uniform waterlogged stairs (high nibble set)
                        else if (y >= 200 && y < 204 && x < 8) { b0 = (byte)(y * 3 + x + z * 7); b1 = (byte)(x ^ z); } // 30+ tile cubes
                        blocks[p] = b0; blocks[p + 1] = b1;
                    }
                }
            }

            byte[] sky = new byte[AquaticChunkCompiler.LIGHT_BYTES], blockLight = new byte[AquaticChunkCompiler.LIGHT_BYTES];
            for (int i = 0; i < sky.Length; i++)
            {
                sky[i] = (byte)(i / 128 % 5 == 0 ? 0 : (i / 128 % 5 == 1 ? 255 : rnd.Next(256)));
                blockLight[i] = (byte)(i < 8192 ? 0 : (i > 30000 ? 255 : rnd.Next(256)));
            }
            // liquid layer: water under some of the waterlogged stairs and in a few scattered cubes
            byte[] liquid = new byte[AquaticChunkCompiler.BLOCKS_BYTES];
            for (int x = 0; x < 16; x++)
                for (int z = 0; z < 16; z++)
                    for (int y = 0; y < 256; y++)
                    {
                        int p = ((x * 16 + z) * 256 + y) * 2;
                        if ((y >= 120 && y < 124 && x < 6) || (y == 30 && (x + z) % 7 == 0)) { liquid[p] = 0x80; liquid[p + 1] = 0x00; }
                    }

            byte[] height = new byte[256], biomes = new byte[256];
            rnd.NextBytes(height); rnd.NextBytes(biomes);

            var level = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            level["xPos"] = chunkX;
            level["zPos"] = chunkZ;
            level["LastUpdate"] = 123456789L;
            level["InhabitedTime"] = 42L;
            level["Blocks"] = blocks;
            level["Liquid"] = liquid;
            level["SkyLight"] = sky;
            level["BlockLight"] = blockLight;
            level["HeightMap"] = height;
            level["Biomes"] = biomes;
            level["TerrainPopulatedFlags"] = (short)0x07FE;
            level["Entities"] = new List<object>();
            var te = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            te["id"] = "minecraft:chest"; te["x"] = chunkX * 16 + 1; te["y"] = 64; te["z"] = chunkZ * 16 + 2;
            level["TileEntities"] = new List<object> { te };
            level["TileTicks"] = new List<object>();

            var root = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            root["Level"] = level;
            return root;
        }

        private static void TestCompilerRoundTrip(bool legacyUniformHeaders)
        {
            bool oldUniform = AquaticChunkCompiler.UseUniformCubeHeaders;
            AquaticChunkCompiler.UseUniformCubeHeaders = legacyUniformHeaders;
            string label = legacyUniformHeaders ? " (uniform table entries)" : "";
            try
            {
                for (int seed = 1; seed <= 3; seed++)
                {
                    var root = MakeTestChunk(seed, seed * 7 - 20, -seed);
                    var level = (Dictionary<string, object>)root["Level"];
                    byte[] blocks = (byte[])level["Blocks"];

                    byte[] raw = AquaticChunkCompiler.CompileToAquatic(root);
                    byte[] file = AquaticChunkCompiler.RleEncodeHtmlLogic(raw);

                    AquaticChunk direct = AquaticChunkDecompiler.Parse(raw);
                    AquaticChunk viaFile = AquaticChunkDecompiler.ParseAuto(file);

                    foreach (AquaticChunk c in new[] { direct, viaFile })
                    {
                        Check(c.Version == 12, "version" + label);
                        Check(c.X == (int)level["xPos"] && c.Z == (int)level["zPos"], "chunk position" + label);
                        Check(c.LastUpdate == 123456789L && c.InhabitedTime == 42L, "timestamps" + label);
                        Check(c.SkyLight.SequenceEqual((byte[])level["SkyLight"]), "sky light" + label);
                        Check(c.BlockLight.SequenceEqual((byte[])level["BlockLight"]), "block light" + label);
                        Check(c.HeightMap.SequenceEqual((byte[])level["HeightMap"]), "height map" + label);
                        Check(c.Biomes.SequenceEqual((byte[])level["Biomes"]), "biomes" + label);
                        Check(c.TerrainPopulatedFlags == 0x07FE, "terrain flags (big endian)" + label);
                        Check(c.TailNbt != null && c.TailNbt.ContainsKey("TileEntities"), "NBT tail" + label);

                        int firstDiff = -1;
                        for (int i = 0; i < blocks.Length; i++) if (blocks[i] != c.Blocks[i]) { firstDiff = i; break; }
                        Check(firstDiff == -1, "block array identical" + label + (firstDiff == -1 ? "" : " (first difference at byte " + firstDiff + ")"));
                        Check(c.Submerged.SequenceEqual((byte[])level["Liquid"]), "liquid layer identical" + label);
                    }

                    // decompiled chunk must compile back to identical bytes
                    byte[] again = AquaticChunkCompiler.CompileToAquatic(AquaticChunkDecompiler.ToLevelNbt(direct));
                    Check(again.SequenceEqual(raw), "decompile -> compile gives identical bytes" + label);
                }
            }
            finally
            {
                AquaticChunkCompiler.UseUniformCubeHeaders = oldUniform;
            }
        }

        private static void Expect(string name, string props, string expected, string what)
        {
            string got = MappingEngine.ResolveHexValue(name, new Dictionary<string, string>(MappingEngine.ParseProperties(props)));
            Check(got == expected, what + ": " + name + " [" + props + "] -> " + got + " (expected " + expected + ")");
        }

        private static string WithWaterBit(string hex, bool set)
        {
            int b1 = Convert.ToInt32(hex.Substring(2, 2), 16);
            b1 = set ? (b1 | 0x80) : (b1 & 0x7F);
            return hex.Substring(0, 2) + b1.ToString("X2");
        }

        private static void TestDatabase(string path)
        {
            MappingEngine.LoadDatabase(path);
            int checkedRows = 0;

            // Every row must resolve to itself when given its own properties, and also when the Java state
            // carries extra properties the console does not know.
            foreach (var row in MappingEngine.EnumerateRows().ToList())
            {
                string name = row.Item1, expected = row.Item4;
                var state = new Dictionary<string, string>(row.Item2);
                string shown = string.Join(",", state.Select(kv => kv.Key + "=" + kv.Value));

                state["waterlogged"] = row.Item3 ? "true" : "false";
                string got = MappingEngine.ResolveHexValue(name, state);
                Check(got == expected, name + " [" + shown + "] -> " + got + " (expected " + expected + ")");

                state["zzz_extra"] = "1";
                got = MappingEngine.ResolveHexValue(name, state);
                Check(got == expected, name + " [" + shown + "] + extra Java properties -> " + got + " (expected " + expected + ")");

                if (!row.Item3)
                {
                    // the same dry state, waterlogged on Java: the wet row of the block when it has one, else this row + the water bit
                    state.Remove("zzz_extra");
                    state["waterlogged"] = "true";
                    got = MappingEngine.ResolveHexValue(name, state);
                    Check((Convert.ToInt32(got.Substring(2, 2), 16) & 0x80) != 0, name + " [" + shown + "] waterlogged -> " + got + " has no water bit");
                }
                checkedRows++;
            }
            Console.WriteLine("  checked " + checkedRows + " database rows");
            Check(checkedRows > 0, "database contains rows");

            // behaviour that does not depend on single rows
            Expect("minecraft:some_block_that_does_not_exist", "", "0000", "unknown block is air");
            Expect("minecraft:some_block_that_does_not_exist", "waterlogged=true", "0080", "unknown waterlogged block is water");
            Expect("minecraft:cave_air", "", MappingEngine.ResolveHexValue("minecraft:air", ""), "cave air");

            if (MappingEngine.IsMapped("minecraft:smooth_stone_slab"))
            {
                foreach (string t in new[] { "type=bottom", "type=top", "type=double", "type=top,waterlogged=true" })
                    Expect("minecraft:stone_slab", t, MappingEngine.ResolveHexValue("minecraft:smooth_stone_slab", MappingEngine.NormalizeRawProperties(t)), "stone slab");
            }
            if (MappingEngine.IsMapped("minecraft:oak_stairs"))
            {
                foreach (string f in new[] { "north", "south", "east", "west" })
                    foreach (string h in new[] { "top", "bottom" })
                    {
                        string straight = MappingEngine.ResolveHexValue("minecraft:oak_stairs", MappingEngine.NormalizeRawProperties("facing=" + f + ",half=" + h + ",shape=straight,waterlogged=false"));
                        foreach (string shape in new[] { "inner_left", "inner_right", "outer_left", "outer_right" })
                        {
                            Expect("minecraft:oak_stairs", "facing=" + f + ",half=" + h + ",shape=" + shape + ",waterlogged=false", straight, "stair corner");
                            Expect("minecraft:oak_stairs", "facing=" + f + ",half=" + h + ",shape=" + shape + ",waterlogged=true", WithWaterBit(straight, true), "waterlogged stair corner");
                        }
                    }
            }
            if (MappingEngine.IsMapped("minecraft:rail"))
            {
                var seen = new HashSet<string>();
                foreach (string shape in new[] { "north_south", "east_west", "ascending_east", "ascending_west", "ascending_north", "ascending_south", "south_east", "south_west", "north_west", "north_east" })
                    seen.Add(MappingEngine.ResolveHexValue("minecraft:rail", MappingEngine.NormalizeRawProperties("shape=" + shape + ",waterlogged=false")));
                Check(seen.Count == 10, "the 10 rail shapes give 10 different tiles (got " + seen.Count + ")");
            }
            if (MappingEngine.IsMapped("minecraft:lever"))
            {
                foreach (string face in new[] { "floor", "ceiling" })
                    foreach (string powered in new[] { "true", "false" })
                    {
                        Expect("minecraft:lever", "face=" + face + ",facing=south,powered=" + powered,
                            MappingEngine.ResolveHexValue("minecraft:lever", MappingEngine.NormalizeRawProperties("face=" + face + ",facing=north,powered=" + powered)), "lever axis");
                        Expect("minecraft:lever", "face=" + face + ",facing=west,powered=" + powered,
                            MappingEngine.ResolveHexValue("minecraft:lever", MappingEngine.NormalizeRawProperties("face=" + face + ",facing=east,powered=" + powered)), "lever axis");
                    }
            }
            if (MappingEngine.IsMapped("minecraft:oak_leaves"))
            {
                string near = MappingEngine.ResolveHexValue("minecraft:oak_leaves", MappingEngine.NormalizeRawProperties("distance=1,persistent=false,waterlogged=false"));
                for (int d = 2; d <= 6; d++)
                    Expect("minecraft:oak_leaves", "distance=" + d + ",persistent=false,waterlogged=false", near, "leaves next to a log");
            }
            if (MappingEngine.IsMapped("minecraft:vine"))
            {
                Expect("minecraft:vine", "east=true,north=false,south=false,up=true,west=false",
                    MappingEngine.ResolveHexValue("minecraft:vine", MappingEngine.NormalizeRawProperties("east=true,north=false,south=false,up=false,west=false")), "vine under a block");
            }
            if (MappingEngine.IsMapped("minecraft:sea_pickle"))
            {
                string dry = MappingEngine.ResolveHexValue("minecraft:sea_pickle", MappingEngine.NormalizeRawProperties("pickles=1,waterlogged=false"));
                string wet = MappingEngine.ResolveHexValue("minecraft:sea_pickle", MappingEngine.NormalizeRawProperties("pickles=1,waterlogged=true"));
                Check((Convert.ToInt32(dry.Substring(2, 2), 16) & 0x80) == 0 && (Convert.ToInt32(wet.Substring(2, 2), 16) & 0x80) != 0, "sea pickle dry " + dry + " / wet " + wet);
            }
            if (MappingEngine.IsMapped("minecraft:kelp"))
            {
                string kelp = MappingEngine.ResolveHexValue("minecraft:kelp", MappingEngine.NormalizeRawProperties("age=3"));
                Check((Convert.ToInt32(kelp.Substring(2, 2), 16) & 0x80) != 0, "kelp keeps its water bit (" + kelp + ")");
                Check(MappingEngine.IsMapped("minecraft:kelp_plant"), "kelp_plant is converted as kelp");
            }

            // flower pots
            string pots = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? "", "PottedItems.json");
            if (File.Exists(pots))
            {
                Console.WriteLine("[Self test] PottedItems.json");
                ConsoleConverter.LoadPottedItemsDatabase(pots);
            }
            object[][] potCases =
            {
                new object[] { "minecraft:flower_pot", 0, 0 }, new object[] { "minecraft:potted_oak_sapling", 6, 0 }, new object[] { "minecraft:potted_dark_oak_sapling", 6, 5 },
                new object[] { "minecraft:potted_fern", 31, 2 }, new object[] { "minecraft:potted_dead_bush", 32, 0 }, new object[] { "minecraft:potted_dandelion", 37, 0 },
                new object[] { "minecraft:potted_poppy", 38, 0 }, new object[] { "minecraft:potted_blue_orchid", 38, 1 }, new object[] { "minecraft:potted_oxeye_daisy", 38, 8 },
                new object[] { "minecraft:potted_brown_mushroom", 39, 0 }, new object[] { "minecraft:potted_red_mushroom", 40, 0 }, new object[] { "minecraft:potted_cactus", 81, 0 },
            };
            foreach (object[] pc in potCases)
            {
                int[] got = ConsoleConverter.PotContents((string)pc[0]);
                Check(got[0] == (int)pc[1] && got[1] == (int)pc[2], pc[0] + " -> item " + got[0] + " data " + got[1] + " (expected " + pc[1] + " / " + pc[2] + ")");
            }
        }

        // ------------------------------------------------------------------
        //  Whole chunk conversion on a small hand made Java chunk (1.18+ layout)
        // ------------------------------------------------------------------

        private static Dictionary<string, object> State(string name, string props)
        {
            var d = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            d["Name"] = name;
            var p = MappingEngine.ParseProperties(props);
            if (p.Count > 0)
            {
                var pd = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in p) pd[kv.Key] = kv.Value;
                d["Properties"] = pd;
            }
            return d;
        }

        /// <summary>Section whose palette entry k (k >= 1) sits at x = (k-1) % 16, z = (k-1) / 16 of layer 'layer'; everything else is entry 0.</summary>
        private static Dictionary<string, object> Section(int y, int layer, List<object> palette)
        {
            int bits = 4;
            while ((1 << bits) < palette.Count) bits++;
            int perLong = 64 / bits;
            long[] data = new long[(4096 + perLong - 1) / perLong];
            for (int k = 1; k < palette.Count; k++)
            {
                int index = layer * 256 + ((k - 1) / 16) * 16 + (k - 1) % 16;
                data[index / perLong] |= (long)k << ((index % perLong) * bits);
            }
            var states = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            states["palette"] = palette;
            if (palette.Count > 1) states["data"] = data;
            var sec = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            sec["Y"] = (sbyte)y;
            sec["block_states"] = states;
            return sec;
        }

        private static Dictionary<string, object> Tick(string block, int x, int y, int z)
        {
            var t = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            t["i"] = block; t["p"] = 0; t["t"] = 2; t["x"] = x; t["y"] = y; t["z"] = z;
            return t;
        }

        private static string TileAt(byte[] array, int x, int y, int z)
        {
            int p = ((x * 16 + z) * 256 + y) * 2;
            return array[p].ToString("X2") + array[p + 1].ToString("X2");
        }

        private static void TestConverter(string blocksJsonPath)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(blocksJsonPath)) ?? "";
            ConsoleConverter.LoadPottedItemsDatabase(Path.Combine(dir, "PottedItems.json"));
            ConsoleConverter.LoadTileTicksDatabase(Path.Combine(dir, "TileTicks.json"));

            const int cx = 3, cz = -9, layer = 5;      // blocks are placed at y = 5 of section 0
            string[][] placed =
            {
                new[] { "minecraft:stone", "" },                                                        // 1
                new[] { "minecraft:oak_stairs", "facing=east,half=bottom,shape=outer_left,waterlogged=true" },   // 2
                new[] { "minecraft:potted_poppy", "" },                                                 // 3
                new[] { "minecraft:potted_cornflower", "" },                                            // 4  (no console plant: empty pot)
                new[] { "minecraft:potted_dark_oak_sapling", "" },                                      // 5
                new[] { "minecraft:flower_pot", "" },                                                   // 6
                new[] { "minecraft:water", "level=0" },                                                 // 7
                new[] { "minecraft:repeater", "delay=2,facing=north,locked=false,powered=true" },       // 8
                new[] { "minecraft:block_from_a_future_version", "waterlogged=true" },                  // 9
                new[] { "minecraft:block_from_a_future_version", "waterlogged=false" },                 // 10
                new[] { "minecraft:kelp_plant", "" },                                                   // 11
                new[] { "minecraft:stone_slab", "type=top,waterlogged=false" },                         // 12
                new[] { "minecraft:potted_plant_from_a_future_version", "" },                           // 13
                new[] { "minecraft:redstone_torch", "lit=false" },                                      // 14
                new[] { "minecraft:lava", "level=3" },                                                  // 15
                new[] { "minecraft:spruce_wall_sign", "facing=west,waterlogged=false" },                // 16
            };
            var palette = new List<object> { State("minecraft:air", "") };
            foreach (string[] b in placed) palette.Add(State(b[0], b[1]));

            var sections = new List<object>
            {
                Section(-1, 0, new List<object> { State("minecraft:deepslate", "axis=y") }),     // world continues below 0
                Section(0, layer, palette),
                Section(16, 0, new List<object> { State("minecraft:stone", "") }),               // y 256+: must be ignored
            };

            int bx = cx * 16, bz = cz * 16;
            var chunk = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            chunk["DataVersion"] = 3953; chunk["xPos"] = cx; chunk["zPos"] = cz; chunk["yPos"] = -4;
            chunk["sections"] = sections;
            chunk["block_ticks"] = new List<object>
            {
                Tick("minecraft:repeater", bx + 7, layer, bz),            // on the repeater
                Tick("minecraft:redstone_torch", bx + 13, layer, bz),     // on the unlit torch
                Tick("minecraft:stone", bx + 9, layer, bz),               // block became air: no tick
                Tick("minecraft:stone", bx, -20, bz),                     // below the console world
                Tick("minecraft:stone", bx + 15, 300, bz),                // above it
            };
            chunk["fluid_ticks"] = new List<object>
            {
                Tick("minecraft:water", bx + 6, layer, bz),               // on the water block
                Tick("minecraft:flowing_lava", bx + 14, layer, bz),       // on the lava block
                Tick("minecraft:water", bx + 1, layer, bz),               // inside the waterlogged stair: no tick
            };
            var deepChest = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            deepChest["id"] = "minecraft:chest"; deepChest["x"] = bx + 2; deepChest["y"] = -30; deepChest["z"] = bz + 2;
            chunk["block_entities"] = new List<object> { deepChest };
            var deepMob = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            deepMob["id"] = "minecraft:zombie"; deepMob["Pos"] = new List<object> { (double)bx + 4.5, -40.0, (double)bz + 4.5 };
            chunk["entities"] = new List<object> { deepMob };

            var root = ConsoleConverter.ConvertChunk(chunk, null, cx, cz, 3953);
            var level = (Dictionary<string, object>)root["Level"];
            byte[] blocks = (byte[])level["Blocks"], liquid = (byte[])level["Liquid"];

            Func<string, string, string> hex = (n, p) => MappingEngine.ResolveHexValue(n, MappingEngine.NormalizeRawProperties(p));
            string bedrock = hex("minecraft:bedrock", "");

            bool floor = true, nothingAbove = true;
            for (int x = 0; x < 16; x++)
                for (int z = 0; z < 16; z++)
                {
                    if (TileAt(blocks, x, 0, z) != bedrock) floor = false;
                    for (int y = 16; y < 256; y++) if (TileAt(blocks, x, y, z) != "0000") nothingAbove = false;
                }
            Check(floor, "layer 0 is bedrock when the Java chunk continues below y 0");
            Check(nothingAbove, "sections above y 255 are ignored");

            Check(TileAt(blocks, 0, layer, 0) == hex("minecraft:stone", ""), "stone");
            string stair = hex("minecraft:oak_stairs", "facing=east,half=bottom,shape=straight,waterlogged=true");
            Check(TileAt(blocks, 1, layer, 0) == stair && (Convert.ToInt32(stair.Substring(2), 16) & 0x80) != 0, "waterlogged corner stair -> " + TileAt(blocks, 1, layer, 0));
            Check(TileAt(liquid, 1, layer, 0) == "8000", "waterlogged stair has water in the Liquid layer");
            Check(TileAt(blocks, 8, layer, 0) == "0080" && TileAt(liquid, 8, layer, 0) == "8000", "unknown waterlogged block becomes water");
            Check(TileAt(blocks, 9, layer, 0) == "0000" && TileAt(liquid, 9, layer, 0) == "0000", "unknown block becomes air");
            Check(TileAt(blocks, 10, layer, 0) == hex("minecraft:kelp", "age=15") && TileAt(liquid, 10, layer, 0) == "8000", "kelp_plant -> kelp with water");
            Check(TileAt(blocks, 11, layer, 0) == hex("minecraft:smooth_stone_slab", "type=top"), "stone_slab");
            // a wood the console (1.13) has no sign for collapses to the closest thing it does have: the oak sign.
            Check(TileAt(blocks, 15, layer, 0) == hex("minecraft:oak_wall_sign", "facing=west,waterlogged=false"), "spruce wall sign -> oak wall sign (closest console block)");
            foreach (string missing in new[] { "minecraft:deepslate", "minecraft:tuff", "minecraft:mangrove_planks", "minecraft:pale_oak_stairs", "minecraft:copper_ore", "minecraft:cornflower", "minecraft:smoker", "minecraft:stone_brick_wall", "minecraft:lantern" })
                if (!MappingEngine.EnumerateRows().Any(r => r.Item1 == missing))
                    Check(hex(missing, "") == "0000", missing + " has no row and must be air");
            Check(TileAt(liquid, 6, layer, 0) == "0000", "a plain water block is not in the Liquid layer");
            string pot = hex("minecraft:flower_pot", "");
            foreach (int px in new[] { 2, 3, 4, 5, 12 }) Check(TileAt(blocks, px, layer, 0) == pot, "flower pot block at x " + px);

            // flower pot tile entities
            var pots = new Dictionary<int, int[]>();
            int outside = 0;
            foreach (object o in (List<object>)level["TileEntities"])
            {
                var te = (Dictionary<string, object>)o;
                int ty = Convert.ToInt32(te["y"]);
                if (ty < 0 || ty > 255) outside++;
                if ((string)te["id"] == "minecraft:flower_pot") pots[Convert.ToInt32(te["x"]) - bx] = new[] { Convert.ToInt32(te["Item"]), Convert.ToInt32(te["Data"]) };
            }
            Check(outside == 0, "no tile entity outside y 0 - 255");
            int[][] expectPots = { new[] { 2, 38, 0 }, new[] { 3, 0, 0 }, new[] { 4, 6, 5 }, new[] { 5, 0, 0 }, new[] { 12, 0, 0 } };
            foreach (int[] e in expectPots)
            {
                int[] got;
                bool ok = pots.TryGetValue(e[0], out got) && got[0] == e[1] && got[1] == e[2];
                Check(ok, "flower pot at x " + e[0] + ": item " + (got == null ? "none" : got[0] + " data " + got[1]) + " (expected " + e[1] + " / " + e[2] + ")");
            }
            Check(ConsoleConverter.GetUnknownPots().ContainsKey("minecraft:potted_plant_from_a_future_version"), "unknown potted plant is reported");

            // scheduled ticks
            var ticks = new Dictionary<int, int>();
            foreach (object o in (List<object>)level["TileTicks"])
            {
                var t = (Dictionary<string, object>)o;
                Check(Convert.ToInt32(t["y"]) == layer && Convert.ToInt32(t["t"]) == 2, "tick position / delay");
                ticks[Convert.ToInt32(t["x"]) - bx] = Convert.ToInt32(t["i"]);
            }
            Func<string, int> idOf = h => ((Convert.ToInt32(h.Substring(0, 2), 16) | (Convert.ToInt32(h.Substring(2, 2), 16) << 8)) >> 4) & 0x7FF;
            Check(ticks.Count == 4, "4 of the 8 Java ticks survive (got " + ticks.Count + ")");
            int id;
            Check(ticks.TryGetValue(7, out id) && id == idOf(hex("minecraft:repeater", "delay=2,facing=north,powered=true")) && id == 94, "repeater tick uses the powered repeater id (" + id + ")");
            Check(ticks.TryGetValue(13, out id) && id == 75, "unlit redstone torch tick id (" + id + ")");
            Check(ticks.TryGetValue(6, out id) && id == 9, "water tick id (" + id + ")");
            Check(ticks.TryGetValue(14, out id) && id == idOf(hex("minecraft:lava", "level=3")), "lava tick id (" + id + ")");

            Check(((List<object>)level["Entities"]).Count == 0, "entity below y 0 is not written");

            // the converted chunk must survive the compiler and come back identical
            AquaticChunk back = AquaticChunkDecompiler.ParseAuto(AquaticChunkCompiler.RleEncodeHtmlLogic(AquaticChunkCompiler.CompileToAquatic(root)));
            Check(back.Blocks.SequenceEqual(blocks), "compiled blocks identical");
            Check(back.Submerged.SequenceEqual(liquid), "compiled liquid identical");
        }

        // ------------------------------------------------------------------
        //  Lighting
        // ------------------------------------------------------------------

        private static void Put(byte[] blocks, int x, int y, int z, int id, int data)
        {
            int p = ((x * 16 + z) * 256 + y) * 2, v = (id << 4) | data;
            blocks[p] = (byte)(v & 0xFF); blocks[p + 1] = (byte)(v >> 8);
        }

        private static int LightAt(byte[] light, int x, int y, int z)
        {
            int nibble = (x * 16 + z) * 128 + (y & 127);
            return (light[(y >> 7) * 16384 + (nibble >> 1)] >> ((nibble & 1) * 4)) & 15;
        }

        private static void TestLighting()
        {
            // Two chunks side by side (west = A, east = B). Stone from y 0 to 40 with a closed tunnel at y 10 that runs
            // through both chunks; one torch in A next to the border. A hole in B's roof lets sky light in.
            byte[] a = new byte[131072], b = new byte[131072];
            foreach (byte[] c in new[] { a, b })
                for (int x = 0; x < 16; x++)
                    for (int z = 0; z < 16; z++)
                        for (int y = 0; y <= 40; y++)
                            Put(c, x, y, z, y == 10 && z == 8 ? 0 : 1, 0);
            Put(a, 13, 10, 8, 50, 5);                                   // torch, light 14
            for (int y = 11; y <= 40; y++) Put(b, 12, y, 8, 0, 0);       // shaft down to the tunnel
            Put(b, 3, 41, 3, 18, 0);                                    // one leaf block on the surface
            Put(b, 5, 41, 5, 44, 0);                                    // one slab on the surface

            ChunkLightInfo ia = LightEngine.Extract(a), ib = LightEngine.Extract(b);
            byte[] sky, block, height;

            ChunkLightInfo[] area = new ChunkLightInfo[9];
            area[1 * 3 + 1] = ib; area[0 * 3 + 1] = ia;                 // B in the centre, A to the west
            LightEngine.Compute(area, true, out sky, out block, out height);

            Check(LightAt(block, 0, 10, 8) == 11, "torch light crosses the chunk border (A x13 = 14 -> B x0 = 11, got " + LightAt(block, 0, 10, 8) + ")");
            Check(LightAt(block, 5, 10, 8) == 6, "torch light keeps fading inside the next chunk (got " + LightAt(block, 5, 10, 8) + ")");
            Check(LightAt(block, 0, 9, 8) == 0 && LightAt(sky, 0, 9, 8) == 0, "no light inside solid stone");
            Check(LightAt(sky, 12, 10, 8) == 15, "sky light falls down an open shaft at full strength");
            Check(LightAt(sky, 11, 10, 8) == 14 && LightAt(sky, 2, 10, 8) == 5, "sky light spreads along the tunnel (got " + LightAt(sky, 11, 10, 8) + ", " + LightAt(sky, 2, 10, 8) + ")");
            Check(LightAt(sky, 0, 41, 0) == 15 && LightAt(sky, 0, 200, 0) == 15 && LightAt(sky, 9, 255, 9) == 15, "open air is fully lit all the way up");
            Check(LightAt(sky, 3, 41, 3) == 14 && height[3 * 16 + 3] == 42, "leaves take one level and count for the height map");
            Check(LightAt(sky, 5, 41, 5) == 0 && height[5 * 16 + 5] == 42, "a slab is stored as opaque");
            Check(height[0] == 41 && height[8 * 16 + 12] == 10, "height map (got " + height[0] + ", " + height[8 * 16 + 12] + ")");

            // A in the centre: sky light from B's shaft reaches it through the tunnel
            area = new ChunkLightInfo[9];
            area[1 * 3 + 1] = ia; area[2 * 3 + 1] = ib;
            LightEngine.Compute(area, true, out sky, out block, out height);
            Check(LightAt(block, 13, 10, 8) == 14 && LightAt(block, 15, 10, 8) == 12, "torch in its own chunk");
            Check(LightAt(sky, 15, 10, 8) == 2, "sky light arrives from the neighbouring chunk (got " + LightAt(sky, 15, 10, 8) + ")");

            // no neighbours: nothing shines in, nothing breaks
            area = new ChunkLightInfo[9];
            area[4] = ia;
            LightEngine.Compute(area, true, out sky, out block, out height);
            Check(LightAt(sky, 15, 10, 8) == 0 && LightAt(block, 15, 10, 8) == 12, "chunk without neighbours");

            // Nether / End: no sky light at all
            LightEngine.Compute(area, false, out sky, out block, out height);
            Check(sky.All(v => v == 0) && LightAt(block, 13, 10, 8) == 14, "dimension without sky");

            // completely empty chunk
            area = new ChunkLightInfo[9];
            area[4] = LightEngine.Extract(new byte[131072]);
            LightEngine.Compute(area, true, out sky, out block, out height);
            Check(sky.All(v => v == 255) && block.All(v => v == 0) && height.All(v => v == 0), "empty chunk is all sky");
        }

        // ------------------------------------------------------------------
        //  Java 1.2 - 1.12 chunk (numeric block ids)
        // ------------------------------------------------------------------

        private static void TestLegacyChunk()
        {
            const int cx = -2, cz = 5;
            int bx = cx * 16, bz = cz * 16;
            byte[] ids = new byte[4096], data = new byte[2048];
            Action<int, int, int, int, int> set = (x, y, z, id, d) =>
            {
                int i = y * 256 + z * 16 + x;
                ids[i] = (byte)id;
                data[i >> 1] |= (byte)((i & 1) == 0 ? d : d << 4);
            };
            for (int x = 0; x < 16; x++) for (int z = 0; z < 16; z++) set(x, 0, z, 7, 0);     // bedrock
            set(1, 1, 0, 35, 14);      // red wool
            set(2, 1, 0, 144, 1);      // skull on the floor
            set(3, 1, 0, 140, 0);      // flower pot
            set(4, 1, 0, 54, 3);       // chest
            set(5, 1, 0, 53, 7);       // oak stairs, upside down
            set(6, 1, 0, 26, 9);       // bed head
            set(7, 1, 0, 144, 3);      // skull on a wall

            var section = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            section["Y"] = (sbyte)4; section["Blocks"] = ids; section["Data"] = data;
            section["SkyLight"] = new byte[2048]; section["BlockLight"] = new byte[2048];

            Func<string, int, Dictionary<string, object>> te = (id, x) =>
            {
                var d = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                d["id"] = id; d["x"] = bx + x; d["y"] = 65; d["z"] = bz;
                return d;
            };
            var skull = te("Skull", 2); skull["SkullType"] = (sbyte)4; skull["Rot"] = (sbyte)6;
            var wallSkull = te("minecraft:skull", 7); wallSkull["SkullType"] = (sbyte)1; wallSkull["Rot"] = (sbyte)0;
            var pot = te("FlowerPot", 3); pot["Item"] = "minecraft:red_flower"; pot["Data"] = 3;
            var chest = te("Chest", 4);
            var wool = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            wool["id"] = "minecraft:wool"; wool["Damage"] = (short)14; wool["Count"] = (sbyte)20; wool["Slot"] = (sbyte)0;
            chest["Items"] = new List<object> { wool };
            var modded = te("SomeModMachine", 1);

            Func<string, Dictionary<string, object>> mob = id =>
            {
                var d = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                d["id"] = id;
                d["Pos"] = new List<object> { bx + 8.5, 66.0, bz + 8.5 };
                d["Motion"] = new List<object> { 0.0, 0.0, 0.0 };
                d["Rotation"] = new List<object> { 0f, 0f };
                return d;
            };

            var level = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            level["xPos"] = cx; level["zPos"] = cz;
            level["Sections"] = new List<object> { section };
            level["TileEntities"] = new List<object> { skull, wallSkull, pot, chest, modded };
            level["Entities"] = new List<object> { mob("PigZombie"), mob("Creeper"), mob("SomeModMonster"), mob("minecraft:warden") };
            var chunk = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            chunk["DataVersion"] = 1343; chunk["Level"] = level;

            var root = ConsoleConverter.ConvertChunk(chunk, null, cx, cz, 1343);
            var outLevel = (Dictionary<string, object>)root["Level"];
            byte[] blocks = (byte[])outLevel["Blocks"];

            Check(TileAt(blocks, 0, 64, 0) == "7000", "bedrock (7:0)");
            Check(TileAt(blocks, 1, 65, 0) == "3E02", "red wool (35:14) -> " + TileAt(blocks, 1, 65, 0));
            Check(TileAt(blocks, 5, 65, 0) == "5703", "upside down stairs (53:7) -> " + TileAt(blocks, 5, 65, 0));
            Check(TileAt(blocks, 2, 65, 0) == "0109" && TileAt(blocks, 7, 65, 0) == "0309", "skull blocks (144:1, 144:3)");
            Check(TileAt(blocks, 0, 0, 0) == "0000", "no bedrock floor is added to a world that starts at y 0");

            var tiles = new Dictionary<int, Dictionary<string, object>>();
            foreach (object o in (List<object>)outLevel["TileEntities"])
            {
                var t = (Dictionary<string, object>)o;
                tiles[Convert.ToInt32(t["x"]) - bx] = t;
            }
            Dictionary<string, object> got;
            Check(tiles.TryGetValue(2, out got) && (string)got["id"] == "minecraft:skull" && Convert.ToInt32(got["SkullType"]) == 4 && Convert.ToInt32(got["Rot"]) == 6, "old skull tile entity keeps type and rotation");
            Check(tiles.TryGetValue(7, out got) && Convert.ToInt32(got["SkullType"]) == 1, "wall skull tile entity");
            Check(tiles.TryGetValue(3, out got) && (string)got["id"] == "minecraft:flower_pot" && Convert.ToInt32(got["Item"]) == 38 && Convert.ToInt32(got["Data"]) == 3, "old flower pot: red_flower:3 -> item 38 data 3");
            bool chestOk = tiles.TryGetValue(4, out got) && (string)got["id"] == "minecraft:chest";
            Check(chestOk, "old \"Chest\" tile entity is written as minecraft:chest");
            if (chestOk)
            {
                var items = got["Items"] as List<object>;
                var item = items != null && items.Count == 1 ? items[0] as Dictionary<string, object> : null;
                Check(item != null && (string)item["id"] == "minecraft:wool" && Convert.ToInt32(item["Damage"]) == 14 && Convert.ToInt32(item["Count"]) == 20, "1.12 item keeps its id and damage value");
            }
            Check(tiles.TryGetValue(6, out got) && (string)got["id"] == "minecraft:bed", "bed without a tile entity gets one");
            Check(!tiles.ContainsKey(1), "tile entity of a mod is not written");

            var ids2 = ((List<object>)outLevel["Entities"]).Select(o => (string)((Dictionary<string, object>)o)["id"]).ToList();
            Check(ids2.Count == 2 && ids2.Contains("minecraft:zombie_pigman") && ids2.Contains("minecraft:creeper"), "old entity ids are converted, unknown mobs are left out (" + string.Join(", ", ids2) + ")");

            Check(LightAt((byte[])outLevel["SkyLight"], 9, 65, 9) == 15 && LightAt((byte[])outLevel["SkyLight"], 9, 64, 9) == 0, "light is calculated for old chunks too");

            AquaticChunk back = AquaticChunkDecompiler.ParseAuto(AquaticChunkCompiler.CompileNbt(root, true));
            Check(back.Blocks.SequenceEqual(blocks) && back.SkyLight.SequenceEqual((byte[])outLevel["SkyLight"]) && back.BlockLight.SequenceEqual((byte[])outLevel["BlockLight"]) && back.HeightMap.SequenceEqual((byte[])outLevel["HeightMap"]), "old chunk survives the compiler unchanged");
        }

        // ------------------------------------------------------------------
        //  Worlds whose ground lies below y 0 (1.18+ superflat)
        // ------------------------------------------------------------------

        private static void TestYOffset()
        {
            Check(ConsoleConverter.DecideYOffset(new List<int> { -4, -4, -4 }, new List<int> { 4, 5, 6 }) == 0, "normal 1.18+ world keeps its heights");
            Check(ConsoleConverter.DecideYOffset(new List<int> { -4, -4, -4 }, new List<int> { -4, -4, 2 }) == 64, "superflat world at y -64 is moved up by 64");
            Check(ConsoleConverter.DecideYOffset(new List<int> { 0, 0 }, new List<int> { 3, 7 }) == 0, "old world (y 0 - 255) is not moved");
            Check(ConsoleConverter.DecideYOffset(new List<int>(), new List<int>()) == 0, "empty dimension");

            const int cx = 0, cz = 0;
            var floor = new List<object> { State("minecraft:air", ""), State("minecraft:bedrock", ""), State("minecraft:chest", "facing=north,type=single,waterlogged=false"), State("minecraft:water", "level=0") };
            var chunk = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            chunk["DataVersion"] = 3465; chunk["xPos"] = cx; chunk["zPos"] = cz;
            chunk["sections"] = new List<object> { Section(-4, 3, floor) };              // blocks at Java y -61
            var chest = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            chest["id"] = "minecraft:chest"; chest["x"] = 1; chest["y"] = -61; chest["z"] = 0; chest["Items"] = new List<object>();
            chunk["block_entities"] = new List<object> { chest };
            chunk["fluid_ticks"] = new List<object> { Tick("minecraft:water", 2, -61, 0) };
            var cow = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            cow["id"] = "minecraft:cow"; cow["Pos"] = new List<object> { 8.5, -60.0, 8.5 };
            chunk["entities"] = new List<object> { cow };

            int old = ConsoleConverter.WorldYOffset;
            ConsoleConverter.WorldYOffset = 64;
            Dictionary<string, object> level;
            try { level = (Dictionary<string, object>)ConsoleConverter.ConvertChunk(chunk, null, cx, cz, 3465)["Level"]; }
            finally { ConsoleConverter.WorldYOffset = old; }

            byte[] blocks = (byte[])level["Blocks"];
            Check(TileAt(blocks, 0, 3, 0) == "7000", "Java y -61 is console y 3");
            Check(TileAt(blocks, 5, 0, 5) == "0000", "no extra bedrock layer when the world was moved up");
            var tiles = (List<object>)level["TileEntities"];
            Check(tiles.Count == 1 && Convert.ToInt32(((Dictionary<string, object>)tiles[0])["y"]) == 3, "tile entity moves with its block");
            var ticks = (List<object>)level["TileTicks"];
            Check(ticks.Count == 1 && Convert.ToInt32(((Dictionary<string, object>)ticks[0])["y"]) == 3, "scheduled tick moves with its block");
            var ents = (List<object>)level["Entities"];
            Check(ents.Count == 1 && Convert.ToDouble(((List<object>)((Dictionary<string, object>)ents[0])["Pos"])[1]) == 4.0, "entity moves with the world");
        }

        // ------------------------------------------------------------------
        //  Light storage inside the compiled chunk
        // ------------------------------------------------------------------

        private static void SetLight(byte[] light, int x, int y, int z, int value)
        {
            int nibble = (x * 16 + z) * 128 + (y & 127);
            int at = (y >> 7) * 16384 + (nibble >> 1), shift = (nibble & 1) * 4;
            light[at] = (byte)((light[at] & ~(15 << shift)) | (value << shift));
        }

        private static int IndexOf(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= haystack.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && haystack[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        private static void TestLightStorage()
        {
            // The light of the flat template world: dark inside the ground (y 0 - 3), fully lit above, and at y 4
            // one dark tile per row (z = 15). The converter has always carried the correct compiled bytes for exactly
            // this light as a fixed pattern, so compiling it must produce those bytes.
            byte[] sky = new byte[AquaticChunkCompiler.LIGHT_BYTES];
            for (int x = 0; x < 16; x++)
                for (int z = 0; z < 16; z++)
                    for (int y = 4; y < 256; y++)
                        if (!(y == 4 && z == 15)) SetLight(sky, x, y, z, 15);

            var root = MakeTestChunk(1, 0, 0);
            var level = (Dictionary<string, object>)root["Level"];
            level["SkyLight"] = sky;
            level["BlockLight"] = new byte[AquaticChunkCompiler.LIGHT_BYTES];

            byte[] raw = AquaticChunkCompiler.CompileToAquatic(root);
            Check(IndexOf(raw, AquaticChunkCompiler.ReplacementPattern1) >= 0, "flat world light compiles to the known console bytes (layer by layer)");

            AquaticChunk back = AquaticChunkDecompiler.Parse(raw);
            Check(back.SkyLight.SequenceEqual(sky), "and reads back unchanged");

            // one single lit tile ends up in the plane of its y, at nibble x * 16 + z
            byte[] one = new byte[AquaticChunkCompiler.LIGHT_BYTES];
            SetLight(one, 10, 63, 0, 14);
            SetLight(one, 3, 200, 9, 7);
            byte[] planes = AquaticChunkCompiler.LightColumnsToPlanes(one);
            Check(planes[63 * 128 + (10 * 16 + 0) / 2] == 14 && planes[16384 + (200 - 128) * 128 + (3 * 16 + 9) / 2] == 0x70 && planes.Count(v => v != 0) == 2, "tile -> plane position");
            Check(AquaticChunkCompiler.LightPlanesToColumns(planes).SequenceEqual(one), "plane -> tile position");
        }
    }
}
