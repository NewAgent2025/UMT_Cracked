using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ConsoleNbtConverter
{
    public class ConsoleConverter
    {
        private const int SECTOR_SIZE = 4096;
        private const int CONSOLE_GROUP_SIZE = 512; // 256 blocks * 2 bytes per block (one x/z column)

        private static Dictionary<string, int> _tileTicksMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static HashSet<int> _tileTickIds = new HashSet<int>();
        private static Dictionary<string, int> _pottedItemsMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static List<Dictionary<string, object>> _generatedTileEntities = new List<Dictionary<string, object>>();
        private static string _loadedDatabaseKey;
        private static Dictionary<string, int> _pottedDataMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Dimension written into converted entities: 0 overworld, -1 nether, 1 end. Set by the caller per region.</summary>
        public static int CurrentDimension = 0;

        /// <summary>
        /// What a Java potted block holds on the console: the PottedItems.json key (legacy 1.12 name), the data
        /// value of the plant and the numeric item id used when PottedItems.json has no row for the key.
        /// </summary>
        private struct PotPlant
        {
            public string Key; public int Data; public int FallbackId;
            public PotPlant(string legacyName, int data, int fallbackId) { Key = "minecraft:potted_" + legacyName; Data = data; FallbackId = fallbackId; }
        }

        private static readonly Dictionary<string, PotPlant> PotPlants = new Dictionary<string, PotPlant>(StringComparer.OrdinalIgnoreCase)
        {
            { "minecraft:flower_pot", new PotPlant("air", 0, 0) },
            // plants the console pot knows
            { "minecraft:potted_oak_sapling", new PotPlant("sapling", 0, 6) }, { "minecraft:potted_spruce_sapling", new PotPlant("sapling", 1, 6) },
            { "minecraft:potted_birch_sapling", new PotPlant("sapling", 2, 6) }, { "minecraft:potted_jungle_sapling", new PotPlant("sapling", 3, 6) },
            { "minecraft:potted_acacia_sapling", new PotPlant("sapling", 4, 6) }, { "minecraft:potted_dark_oak_sapling", new PotPlant("sapling", 5, 6) },
            { "minecraft:potted_fern", new PotPlant("tallgrass", 2, 31) }, { "minecraft:potted_dead_bush", new PotPlant("deadbush", 0, 32) },
            { "minecraft:potted_dandelion", new PotPlant("yellow_flower", 0, 37) }, { "minecraft:potted_poppy", new PotPlant("red_flower", 0, 38) },
            { "minecraft:potted_blue_orchid", new PotPlant("red_flower", 1, 38) }, { "minecraft:potted_allium", new PotPlant("red_flower", 2, 38) },
            { "minecraft:potted_azure_bluet", new PotPlant("red_flower", 3, 38) }, { "minecraft:potted_red_tulip", new PotPlant("red_flower", 4, 38) },
            { "minecraft:potted_orange_tulip", new PotPlant("red_flower", 5, 38) }, { "minecraft:potted_white_tulip", new PotPlant("red_flower", 6, 38) },
            { "minecraft:potted_pink_tulip", new PotPlant("red_flower", 7, 38) }, { "minecraft:potted_oxeye_daisy", new PotPlant("red_flower", 8, 38) },
            { "minecraft:potted_brown_mushroom", new PotPlant("brown_mushroom", 0, 39) }, { "minecraft:potted_red_mushroom", new PotPlant("red_mushroom", 0, 40) },
            { "minecraft:potted_cactus", new PotPlant("cactus", 0, 81) },
        };

        private static readonly Dictionary<string, int> _unknownPots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Console flower pot contents (item id + data) of a Java potted block. The id always comes from
        /// PottedItems.json when it has the row; the plant's data value comes from the table above (or from an
        /// optional "console_potted_data" in the json).
        ///   1. a row for the Java name itself ("minecraft:potted_cornflower") - lets the json override anything
        ///   2. the row of the legacy console name ("minecraft:potted_red_flower")
        ///   3. the built-in id of that plant
        /// A potted plant that is in neither becomes an empty pot and is listed in the report.
        /// </summary>
        private static void ResolvePot(string nameLower, out int item, out int data)
        {
            item = 0; data = 0;
            PotPlant plant;
            bool known = PotPlants.TryGetValue(nameLower, out plant);

            int id;
            if (nameLower != "minecraft:flower_pot" && _pottedItemsMap.TryGetValue(nameLower, out id) && (!known || plant.Key.Equals(nameLower, StringComparison.OrdinalIgnoreCase) || _pottedDataMap.ContainsKey(nameLower)))
            {
                item = id;
                if (!_pottedDataMap.TryGetValue(nameLower, out data)) data = known ? plant.Data : 0;
                return;
            }
            if (!known)
            {
                int n; _unknownPots.TryGetValue(nameLower, out n); _unknownPots[nameLower] = n + 1;
                return;
            }
            item = _pottedItemsMap.TryGetValue(plant.Key, out id) ? id : plant.FallbackId;
            data = plant.Data;
        }

        /// <summary>Potted plants that had no console equivalent (written as empty pots).</summary>
        public static Dictionary<string, int> GetUnknownPots()
        {
            return new Dictionary<string, int>(_unknownPots, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Test hook: console item id and data for a Java potted block.</summary>
        public static int[] PotContents(string javaName)
        {
            int item, data;
            ResolvePot(MappingEngine.NormalizeName(javaName), out item, out data);
            return new[] { item, data };
        }

        private struct BlockExtraInfo
        {
            public bool IsSkull;
            public byte SkullType;
            public byte Rot;

            public bool IsFlowerPot;
            public int PottedItemId;
            public int PottedData;

            public bool IsChest;
            public bool IsTrappedChest;
            public bool IsEnderChest;
            //public bool IsFurnace;
            public bool IsBrewingStand;
            public bool IsEnchantingTable;
            public bool IsBeacon;
            public bool IsConduit;

            public bool HasTileEntity
            {
                get { return IsSkull || IsFlowerPot || IsChest || IsTrappedChest || IsEnderChest || IsBrewingStand || IsEnchantingTable || IsBeacon || IsConduit; }
            }
        }

        /// <summary>Statistics of the last ProcessMca call.</summary>
        public static int LastConvertedChunks { get; private set; }
        public static int LastFailedChunks { get; private set; }

        // ==========================================
        // REGION FILE READING
        // ==========================================

        private static byte[] ReadExactly(Stream s, int count)
        {
            byte[] buf = new byte[count];
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, total, count - total);
                if (n <= 0) throw new EndOfStreamException("Region file ended early (wanted " + count + " bytes, got " + total + ").");
                total += n;
            }
            return buf;
        }

        private static void ParseRegionName(string mcaPath, out int regionX, out int regionZ)
        {
            regionX = 0; regionZ = 0;
            string[] parts = Path.GetFileNameWithoutExtension(mcaPath).Split('.');   // r.-1.0
            int x, z;
            if (parts.Length == 3 && int.TryParse(parts[1], out x) && int.TryParse(parts[2], out z))
            {
                regionX = x; regionZ = z;
            }
        }

        private static string FindDatabase(string templatePath, string fileName)
        {
            string[] candidates =
            {
                Path.Combine(Path.GetDirectoryName(Path.GetFullPath(templatePath)) ?? "", fileName),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName),
                fileName
            };
            foreach (string c in candidates) if (File.Exists(c)) return c;
            return candidates[0];
        }

        private static void EnsureDatabases(string templatePath)
        {
            string key = Path.GetFullPath(templatePath);
            if (_loadedDatabaseKey == key) return;

            LoadTileTicksDatabase(FindDatabase(templatePath, "TileTicks.json"));
            LoadPottedItemsDatabase(FindDatabase(templatePath, "PottedItems.json"));
            MappingEngine.LoadItemDatabase(FindDatabase(templatePath, "Items.json"));
            _loadedDatabaseKey = key;
        }

        public static void ProcessMca(string mcaPath, string templatePath, string outputFolder)
        {
            Directory.CreateDirectory(outputFolder);
            ProcessMca(mcaPath, templatePath, (xPos, zPos, raw) =>
            {
                // Chunk index inside the region (0 to 1023); "& 31" also gives 0-31 for negative coordinates.
                string outFileName = "chunk_" + AquaticChunkCompiler.ChunkNumber(xPos, zPos) + ".nbt";
                File.WriteAllBytes(Path.Combine(outputFolder, outFileName), AquaticChunkCompiler.RleEncodeHtmlLogic(raw));
                Console.WriteLine("[+] Compiled and Saved Output: " + outFileName);
            });
        }

        /// <summary>
        /// Converts every chunk of a Java region file and hands each finished console chunk (raw Aquatic chunk,
        /// before RLE and before the platform compression) to 'sink' as (chunk x, chunk z, bytes).
        /// </summary>
        public static void ProcessMca(string mcaPath, string templatePath, Action<int, int, byte[]> sink)
        {
            ProcessMca(mcaPath, templatePath, (x, z, chunk, lightCalculated, biomesConverted) =>
                sink(x, z, AquaticChunkCompiler.CompileNbtToRaw(chunk, lightCalculated, biomesConverted)));
        }

        /// <summary>
        /// Same, but the chunk is handed over as console NBT (Level.Blocks, light, tile entities ...) so the caller
        /// can run AquaticChunkCompiler.CompileNbtToRaw(chunk, lightCalculated, biomesConverted) on other threads.
        /// </summary>
        public static void ProcessMca(string mcaPath, string templatePath, Action<int, int, Dictionary<string, object>, bool, bool> sink)
        {
            byte[] templateBytes = File.ReadAllBytes(templatePath);
            ValidateTemplate(templateBytes);
            EnsureDatabases(templatePath);

            int regionX, regionZ;
            ParseRegionName(mcaPath, out regionX, out regionZ);
            string regionDir = Path.GetDirectoryName(Path.GetFullPath(mcaPath)) ?? "";

            int converted = 0, failed = 0, notGenerated = 0;

            string entitiesFile = Path.Combine(Path.GetDirectoryName(regionDir) ?? "", "entities", Path.GetFileName(mcaPath));
            EntityRegion entityRegion = File.Exists(entitiesFile) ? EntityRegion.Open(entitiesFile) : null;

            try
            {
                using (FileStream fs = new FileStream(mcaPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length < SECTOR_SIZE)
                    {
                        Console.WriteLine("[!] Region file is smaller than its header, nothing to convert: " + mcaPath);
                        return;
                    }
                    byte[] header = ReadExactly(fs, SECTOR_SIZE);

                    for (int i = 0; i < 1024; i++)
                    {
                        int headerOffset = i * 4;
                        uint entry = (uint)(header[headerOffset] << 24 | header[headerOffset + 1] << 16 | header[headerOffset + 2] << 8 | header[headerOffset + 3]);
                        if (entry == 0) continue;

                        int chunkWorldX = regionX * 32 + (i % 32);
                        int chunkWorldZ = regionZ * 32 + (i / 32);

                        try
                        {
                            byte[] nbtBytes = ReadChunkPayload(fs, entry, i, regionDir, chunkWorldX, chunkWorldZ);
                            if (nbtBytes == null) { failed++; continue; }

                            Dictionary<string, object> nbtData = new NBTReader(nbtBytes).Parse();

                            int xPos = chunkWorldX;
                            int zPos = chunkWorldZ;
                            try
                            {
                                xPos = GetDeepInt(nbtData, "xPos");
                                zPos = GetDeepInt(nbtData, "zPos");
                            }
                            catch
                            {
                                Console.WriteLine("[!] Warning: Missing coordinates at index [" + i + "]. Using the region position (" + xPos + ", " + zPos + ").");
                            }

                            int dataVersion = 0;
                            try { dataVersion = GetDeepInt(nbtData, "DataVersion"); } catch { }

                            if (IsUngeneratedChunk(nbtData)) { notGenerated++; continue; }

                            // 1.17+ worlds keep mobs in entities/r.x.z.mca - bring them in when the chunk itself has none
                            if (entityRegion != null && !(FindDeepKey(nbtData, "Entities") is List<object> el && el.Count > 0))
                            {
                                List<object> fromFile = entityRegion.ReadEntities(i, chunkWorldX, chunkWorldZ);
                                if (fromFile != null && fromFile.Count > 0)
                                {
                                    Dictionary<string, object> lvl = FindBlocksContainerOrLevel(nbtData);
                                    lvl["Entities"] = fromFile;
                                }
                            }

                            Dictionary<string, object> consoleChunk = ConvertChunk(nbtData, templateBytes, xPos, zPos, dataVersion);
                            sink(xPos, zPos, consoleChunk, ComputeLighting, _lastChunkHasBiomes);
                            converted++;
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            Console.WriteLine("[!] Error processing chunk tracking pointer index [" + i + "]: " + ex.Message);
                        }
                    }
                }

            }
            finally
            {
                if (entityRegion != null) entityRegion.Dispose();
            }

            LastConvertedChunks = converted;
            LastFailedChunks = failed;
            Console.WriteLine("[Summary] " + Path.GetFileName(mcaPath) + ": " + converted + " chunk(s) converted, " + failed + " failed" +
                              (notGenerated > 0 ? ", " + notGenerated + " not generated by Java yet (left out)" : "") + ".");
            ReportUnmappedBlocks();
        }

        // ==========================================
        // WORLD HEIGHT
        // ==========================================

        /// <summary>
        /// true (default): PrepareLighting looks at where the ground of the dimension is. Java 1.18+ worlds reach down
        /// to y -64 while the console only has y 0 - 255. A normal world keeps its heights (y 63 stays y 63, the part
        /// below 0 is cut and closed with bedrock, like main.lua). A world whose ground itself lies below 0 - a 1.18+
        /// superflat world sits at y -64 to -61 - would be cut away completely, so it is moved up as a whole.
        /// </summary>
        public static bool AutoYOffset = true;

        /// <summary>Tiles every Java y coordinate of the current dimension is moved up by (always a multiple of 16).</summary>
        public static int WorldYOffset = 0;

        private static bool IsAirName(object name)
        {
            string n = name == null ? "" : name.ToString();
            return n == "minecraft:air" || n == "minecraft:cave_air" || n == "minecraft:void_air" || n == "air";
        }

        /// <summary>Lowest and highest section of a chunk that holds any block. Returns false for a chunk without blocks.</summary>
        private static bool SectionRange(Dictionary<string, object> root, out int lowest, out int highest)
        {
            lowest = int.MaxValue; highest = int.MinValue;
            List<object> sections = FindSections(root);
            if (sections == null) return false;
            foreach (object sec in sections)
            {
                Dictionary<string, object> d = sec as Dictionary<string, object>;
                if (d == null || !d.ContainsKey("Y")) continue;
                bool filled = false;
                object o;
                Dictionary<string, object> states = d.TryGetValue("block_states", out o) ? o as Dictionary<string, object> : d;
                List<object> palette = states != null && (states.TryGetValue("palette", out o) || states.TryGetValue("Palette", out o)) ? o as List<object> : null;
                if (palette != null)
                {
                    foreach (object p in palette)
                    {
                        Dictionary<string, object> pd = p as Dictionary<string, object>;
                        object name;
                        if (pd != null && pd.TryGetValue("Name", out name) && !IsAirName(name)) { filled = true; break; }
                    }
                }
                else if (d.TryGetValue("Blocks", out o) && o is byte[])
                {
                    foreach (byte b in (byte[])o) if (b != 0) { filled = true; break; }
                }
                if (!filled) continue;
                int y = Convert.ToInt32(d["Y"]);
                if (y < lowest) lowest = y;
                if (y > highest) highest = y;
            }
            return highest != int.MinValue;
        }

        /// <summary>
        /// Offset for a dimension from the block range of its chunks: 0 while the typical chunk has blocks at y 0 or
        /// above; otherwise the lowest used section is moved to y 0.
        /// </summary>
        public static int DecideYOffset(List<int> lowestSections, List<int> highestSections)
        {
            if (highestSections.Count == 0) return 0;
            List<int> tops = new List<int>(highestSections);
            tops.Sort();
            int typicalTop = tops[tops.Count / 2];
            if (typicalTop >= 0) return 0;
            return -lowestSections.Min() * 16;
        }

        private static int FindYOffset(IEnumerable<string> mcaPaths)
        {
            List<int> lows = new List<int>(), highs = new List<int>();
            foreach (string mcaPath in mcaPaths)
            {
                if (!File.Exists(mcaPath)) continue;
                int regionX, regionZ;
                ParseRegionName(mcaPath, out regionX, out regionZ);
                string regionDir = Path.GetDirectoryName(Path.GetFullPath(mcaPath)) ?? "";
                try
                {
                    using (FileStream fs = new FileStream(mcaPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (fs.Length < SECTOR_SIZE) continue;
                        byte[] header = ReadExactly(fs, SECTOR_SIZE);
                        for (int i = 0; i < 1024; i++)
                        {
                            uint entry = (uint)(header[i * 4] << 24 | header[i * 4 + 1] << 16 | header[i * 4 + 2] << 8 | header[i * 4 + 3]);
                            if (entry == 0) continue;
                            try
                            {
                                byte[] nbtBytes = ReadChunkPayload(fs, entry, i, regionDir, regionX * 32 + (i % 32), regionZ * 32 + (i / 32), true);
                                if (nbtBytes == null) continue;
                                Dictionary<string, object> nbtData = new NBTReader(nbtBytes).Parse();
                                int lo, hi;
                                if (IsUngeneratedChunk(nbtData) || !SectionRange(nbtData, out lo, out hi)) continue;
                                lows.Add(lo); highs.Add(hi);
                            }
                            catch (Exception) { }
                        }
                    }
                }
                catch (Exception) { }
            }
            int offset = DecideYOffset(lows, highs);
            if (offset != 0)
                Console.WriteLine("[World] The ground of this dimension lies below y 0 (Java y " + (-offset) + "). Everything is moved up by " + offset +
                                  ": Java y " + (-offset) + " becomes console y 0.");
            return offset;
        }

        private static void ShiftY(Dictionary<string, object> d, string key, int offset)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null && !(v is string)) d[key] = Convert.ToInt32(v) + offset;
        }

        private static void ShiftEntity(Dictionary<string, object> e, int offset, int depth)
        {
            if (e == null || depth > 8) return;
            object o;
            List<object> pos = e.TryGetValue("Pos", out o) ? o as List<object> : null;
            if (pos != null && pos.Count == 3 && pos[1] != null) pos[1] = Convert.ToDouble(pos[1]) + offset;
            ShiftY(e, "TileY", offset);
            int[] blockPos = e.TryGetValue("block_pos", out o) ? o as int[] : null;
            if (blockPos != null && blockPos.Length == 3) blockPos[1] += offset;
            List<object> riders = e.TryGetValue("Passengers", out o) ? o as List<object> : null;
            if (riders != null) foreach (object r in riders) ShiftEntity(r as Dictionary<string, object>, offset, depth + 1);
        }

        /// <summary>Moves a whole Java chunk up: sections, tile entities, entities and scheduled ticks. Done once per parsed chunk.</summary>
        private static void ShiftChunk(Dictionary<string, object> root, int offset)
        {
            if (offset == 0 || root.ContainsKey("__shifted")) return;
            root["__shifted"] = (sbyte)1;

            List<object> sections = FindSections(root);
            if (sections != null)
                foreach (object sec in sections)
                {
                    Dictionary<string, object> d = sec as Dictionary<string, object>;
                    if (d != null && d.ContainsKey("Y")) d["Y"] = Convert.ToInt32(d["Y"]) + offset / 16;
                }

            foreach (string key in new[] { "block_entities", "TileEntities", "block_ticks", "fluid_ticks", "TileTicks", "LiquidTicks" })
            {
                List<object> list = FindDeepKey(root, key) as List<object>;
                if (list == null) continue;
                foreach (object o in list)
                {
                    Dictionary<string, object> d = o as Dictionary<string, object>;
                    if (d != null) ShiftY(d, "y", offset);
                }
            }

            List<object> entities = FindDeepKey(root, "Entities") as List<object>;
            if (entities != null) foreach (object o in entities) ShiftEntity(o as Dictionary<string, object>, offset, 0);
        }

        // ==========================================
        // LIGHTING
        // ==========================================

        /// <summary>
        /// true (default): SkyLight, BlockLight and HeightMap are calculated for every chunk from its converted blocks
        /// and the blocks of the 8 chunks around it. false: the light of Console_TEMP.nbt is kept (old behaviour).
        /// </summary>
        public static bool ComputeLighting = true;

        private static readonly Dictionary<long, ChunkLightInfo> _lightInfo = new Dictionary<long, ChunkLightInfo>();

        private static long ChunkKey(int chunkX, int chunkZ)
        {
            return ((long)chunkX << 32) | (uint)chunkZ;
        }

        /// <summary>A chunk Java has reserved but not filled with terrain yet (world border of 1.13+ worlds): it holds no blocks.</summary>
        private static bool IsUngeneratedChunk(Dictionary<string, object> root)
        {
            string status = FindDeepKey(root, "Status") as string;
            if (status == null) return false;
            status = status.ToLowerInvariant();
            if (status.StartsWith("minecraft:")) status = status.Substring(10);
            return status == "empty" || status == "structure_starts" || status == "structure_references" || status == "biomes";
        }

        /// <summary>
        /// First pass over all region files of ONE dimension: remembers, for every chunk, how its converted blocks
        /// block and give off light. ProcessMca then lights each chunk together with its neighbours - also across
        /// region file borders. Call it before the ProcessMca calls of that dimension.
        /// </summary>
        public static void PrepareLighting(IEnumerable<string> mcaPaths, string templatePath)
        {
            _lightInfo.Clear();
            EnsureDatabases(templatePath);
            mcaPaths = mcaPaths.ToList();
            WorldYOffset = AutoYOffset ? FindYOffset(mcaPaths) : 0;
            if (!ComputeLighting) return;

            byte[] scratch = new byte[256 * 256 * 2];
            int chunks = 0;
            foreach (string mcaPath in mcaPaths)
            {
                if (!File.Exists(mcaPath)) continue;
                int regionX, regionZ;
                ParseRegionName(mcaPath, out regionX, out regionZ);
                string regionDir = Path.GetDirectoryName(Path.GetFullPath(mcaPath)) ?? "";
                try
                {
                    using (FileStream fs = new FileStream(mcaPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (fs.Length < SECTOR_SIZE) continue;
                        byte[] header = ReadExactly(fs, SECTOR_SIZE);
                        for (int i = 0; i < 1024; i++)
                        {
                            uint entry = (uint)(header[i * 4] << 24 | header[i * 4 + 1] << 16 | header[i * 4 + 2] << 8 | header[i * 4 + 3]);
                            if (entry == 0) continue;
                            int xPos = regionX * 32 + (i % 32), zPos = regionZ * 32 + (i / 32);
                            try
                            {
                                byte[] nbtBytes = ReadChunkPayload(fs, entry, i, regionDir, xPos, zPos, true);
                                if (nbtBytes == null) continue;
                                Dictionary<string, object> nbtData = new NBTReader(nbtBytes).Parse();
                                try { xPos = GetDeepInt(nbtData, "xPos"); zPos = GetDeepInt(nbtData, "zPos"); } catch { }
                                int dataVersion = 0;
                                try { dataVersion = GetDeepInt(nbtData, "DataVersion"); } catch { }
                                if (IsUngeneratedChunk(nbtData)) continue;
                                ShiftChunk(nbtData, WorldYOffset);

                                Array.Clear(scratch, 0, scratch.Length);
                                CompileBlockData(nbtData, scratch, null, xPos, zPos, dataVersion, true);
                                _lightInfo[ChunkKey(xPos, zPos)] = LightEngine.Extract(scratch);
                                chunks++;
                            }
                            catch (Exception) { }     // reported by ProcessMca when it reaches the chunk
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[!] Lighting pass could not read " + Path.GetFileName(mcaPath) + ": " + ex.Message);
                }
            }
            Console.WriteLine("[Light] Read the blocks of " + chunks + " chunk(s) for lighting.");
        }

        /// <summary>
        /// One parsed Java chunk -> console chunk NBT (Level.Blocks, Level.Liquid, light, Entities, TileEntities,
        /// TileTicks ...), ready for AquaticChunkCompiler. 'templateBytes' may be null: a blank Level is used then.
        /// </summary>
        public static Dictionary<string, object> ConvertChunk(Dictionary<string, object> nbtData, byte[] templateBytes, int xPos, int zPos, int dataVersion)
        {
            _generatedTileEntities.Clear();
            JavaToConsole.BeginChunk();
            ShiftChunk(nbtData, WorldYOffset);

            // 256 columns * 512 bytes per column = 131072 bytes total, index = ((x * 16 + z) * 256 + y) * 2
            byte[] rawConsoleBuffer = new byte[256 * 256 * 2];
            byte[] liquidBuffer = new byte[256 * 256 * 2];     // water of waterlogged blocks, same layout
            CompileBlockData(nbtData, rawConsoleBuffer, liquidBuffer, xPos, zPos, dataVersion, false);

            byte[] skyLight = null, blockLight = null, heightMap = null;
            if (ComputeLighting)
            {
                _lightInfo[ChunkKey(xPos, zPos)] = LightEngine.Extract(rawConsoleBuffer);
                ChunkLightInfo[] area = new ChunkLightInfo[9];
                for (int dx = -1; dx <= 1; dx++)
                    for (int dz = -1; dz <= 1; dz++)
                        _lightInfo.TryGetValue(ChunkKey(xPos + dx, zPos + dz), out area[(dx + 1) * 3 + (dz + 1)]);
                // the Nether and The End have no sky
                LightEngine.Compute(area, CurrentDimension == 0, out skyLight, out blockLight, out heightMap);
            }

            // Java 1.12 and older: items are already in the console's format
            bool oldItems = MappingEngine.ItemRulesEnabled;
            MappingEngine.ItemRulesEnabled = !_legacyChunk;
            try
            {
                // Process, rewrite, and map item objects before serialization
                ProcessAndConvertItemCompounds(nbtData);

                byte[] entitiesPayload = SerializeDeepList(nbtData, "Entities");
                byte[] tileEntitiesPayload = SerializeTileEntities(nbtData, rawConsoleBuffer, xPos, zPos);
                byte[] tileTicksPayload = SerializeTileTicks(nbtData, rawConsoleBuffer, xPos, zPos);

                Dictionary<string, object> root = BuildConsoleChunk(templateBytes, xPos, zPos, rawConsoleBuffer, liquidBuffer, entitiesPayload, tileEntitiesPayload, tileTicksPayload);

                // the chunk's own biomes instead of the template's
                byte[] biomes = ConvertBiomes ? JavaBiomes.ToConsole(nbtData) : null;
                _lastChunkHasBiomes = biomes != null;
                if (biomes != null) (FindBlocksContainer(root) ?? root)["Biomes"] = biomes;

                if (skyLight != null)
                {
                    Dictionary<string, object> level = FindBlocksContainer(root) ?? root;
                    level["SkyLight"] = skyLight;
                    level["BlockLight"] = blockLight;
                    level["HeightMap"] = heightMap;
                }
                return root;
            }
            finally
            {
                MappingEngine.ItemRulesEnabled = oldItems;
            }
        }

        /// <summary>
        /// true (default): the biomes of the Java chunk are written (grass / leaf colours, snow, rain).
        /// false: every chunk keeps the biomes of Console_TEMP.nbt (old behaviour).
        /// </summary>
        public static bool ConvertBiomes = true;
        private static bool _lastChunkHasBiomes;

        private static readonly Dictionary<string, int> _totalUnmapped = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Blocks without a database row, summed over every region converted so far.</summary>
        public static Dictionary<string, int> GetTotalUnmappedBlocks()
        {
            return new Dictionary<string, int>(_totalUnmapped, StringComparer.OrdinalIgnoreCase);
        }

        private static void ReportUnmappedBlocks()
        {
            var unmapped = MappingEngine.GetUnmappedBlocks();
            if (unmapped.Count == 0) return;
            foreach (var kv in unmapped)
            {
                int old;
                _totalUnmapped.TryGetValue(kv.Key, out old);
                _totalUnmapped[kv.Key] = Math.Max(old, kv.Value);
            }
            Console.WriteLine("[Blocks] " + unmapped.Count + " block type(s) have no entry in BlocksV2.json and were written as air:");
            foreach (var kv in unmapped.OrderByDescending(k => k.Value).Take(25))
                Console.WriteLine("           " + kv.Key + "  (" + kv.Value + " palette lookup(s))");
            if (unmapped.Count > 25) Console.WriteLine("           ... and " + (unmapped.Count - 25) + " more.");
        }

        private static Dictionary<string, object> FindBlocksContainerOrLevel(Dictionary<string, object> root)
        {
            object lv;
            if (root.TryGetValue("Level", out lv) && lv is Dictionary<string, object>) return (Dictionary<string, object>)lv;
            return root;
        }

        /// <summary>Reader for the 1.17+ entities/r.x.z.mca files (same container format as region files).</summary>
        private sealed class EntityRegion : IDisposable
        {
            private FileStream _fs;
            private byte[] _header;
            private string _dir;

            public static EntityRegion Open(string path)
            {
                try
                {
                    var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (fs.Length < SECTOR_SIZE) { fs.Dispose(); return null; }
                    return new EntityRegion { _fs = fs, _header = ReadExactly(fs, SECTOR_SIZE), _dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "" };
                }
                catch (Exception) { return null; }
            }

            public List<object> ReadEntities(int index, int chunkX, int chunkZ)
            {
                int o = index * 4;
                uint entry = (uint)(_header[o] << 24 | _header[o + 1] << 16 | _header[o + 2] << 8 | _header[o + 3]);
                if (entry == 0) return null;
                try
                {
                    byte[] data = ReadChunkPayload(_fs, entry, index, _dir, chunkX, chunkZ);
                    return data == null ? null : FindDeepKey(new NBTReader(data).Parse(), "Entities") as List<object>;
                }
                catch (Exception) { return null; }
            }

            public void Dispose() { if (_fs != null) _fs.Dispose(); }
        }

        /// <summary>Returns the uncompressed NBT bytes of one region entry, or null when it has to be skipped.</summary>
        private static byte[] ReadChunkPayload(FileStream fs, uint entry, int index, string regionDir, int chunkX, int chunkZ, bool quiet = false)
        {
            TextWriter console = Console.Out;
            if (quiet) Console.SetOut(TextWriter.Null);
            try { return ReadChunkPayloadCore(fs, entry, index, regionDir, chunkX, chunkZ); }
            finally { if (quiet) Console.SetOut(console); }
        }

        private static byte[] ReadChunkPayloadCore(FileStream fs, uint entry, int index, string regionDir, int chunkX, int chunkZ)
        {
            long offset = (long)(entry >> 8) * SECTOR_SIZE;
            if (offset + 5 > fs.Length)
            {
                Console.WriteLine("[!] Chunk index [" + index + "] points outside the region file, skipped.");
                return null;
            }
            fs.Seek(offset, SeekOrigin.Begin);

            byte[] lengthData = ReadExactly(fs, 4);
            uint length = (uint)(lengthData[0] << 24 | lengthData[1] << 16 | lengthData[2] << 8 | lengthData[3]);
            int compressionType = fs.ReadByte();
            if (length < 1 || compressionType < 0 || offset + 4 + length > fs.Length)
            {
                Console.WriteLine("[!] Chunk index [" + index + "] has an invalid length (" + length + "), skipped.");
                return null;
            }

            bool external = (compressionType & 0x80) != 0;
            int method = compressionType & 0x7F;
            byte[] data = ReadExactly(fs, (int)length - 1);

            if (external)
            {
                string mcc = Path.Combine(regionDir, "c." + chunkX + "." + chunkZ + ".mcc");
                if (!File.Exists(mcc))
                {
                    Console.WriteLine("[!] Chunk index [" + index + "] is stored externally but " + Path.GetFileName(mcc) + " is missing, skipped.");
                    return null;
                }
                data = File.ReadAllBytes(mcc);
            }

            switch (method)
            {
                case 1: return InflateStream(new GZipStream(new MemoryStream(data), CompressionMode.Decompress));
                case 2: return InflateZlib(data);
                case 3: return data;
                case 4: return InflateLz4Blocks(data);      // 1.20.5+ "region-file-compression=lz4"
                default:
                    Console.WriteLine("[!] Chunk index [" + index + "] uses unsupported compression type " + method + ", skipped.");
                    return null;
            }
        }

        private static byte[] InflateStream(Stream compressed)
        {
            using (compressed)
            using (MemoryStream output = new MemoryStream())
            {
                compressed.CopyTo(output);
                return output.ToArray();
            }
        }

        /// <summary>Managed zlib decoder (2 byte header + deflate); replaces the old zlib1.dll dependency.</summary>
        private static byte[] InflateZlib(byte[] source)
        {
            int skip = 0;
            if (source.Length >= 2 && (source[0] & 0x0F) == 8 && ((source[0] << 8) | source[1]) % 31 == 0)
            {
                skip = 2;
                if ((source[1] & 0x20) != 0) throw new NotSupportedException("zlib preset dictionaries are not supported.");
            }
            return InflateStream(new DeflateStream(new MemoryStream(source, skip, source.Length - skip), CompressionMode.Decompress));
        }

        /// <summary>Java's LZ4 chunk compression: a chain of "LZ4Block" frames (lz4-java LZ4BlockOutputStream).</summary>
        private static byte[] InflateLz4Blocks(byte[] src)
        {
            byte[] magic = { (byte)'L', (byte)'Z', (byte)'4', (byte)'B', (byte)'l', (byte)'o', (byte)'c', (byte)'k' };
            using (MemoryStream output = new MemoryStream())
            {
                int p = 0;
                while (p + 21 <= src.Length)
                {
                    for (int m = 0; m < 8; m++) if (src[p + m] != magic[m]) throw new InvalidDataException("Bad LZ4 block header.");
                    int method = src[p + 8] & 0xF0;
                    int compressedLength = src[p + 9] | src[p + 10] << 8 | src[p + 11] << 16 | src[p + 12] << 24;
                    int originalLength = src[p + 13] | src[p + 14] << 8 | src[p + 15] << 16 | src[p + 16] << 24;
                    p += 21;                                   // + 4 checksum bytes
                    if (originalLength == 0) break;            // end mark
                    if (compressedLength < 0 || originalLength < 0 || p + compressedLength > src.Length) throw new InvalidDataException("Truncated LZ4 block.");

                    if (method == 0x10) output.Write(src, p, originalLength);
                    else if (method == 0x20)
                    {
                        byte[] block = new byte[originalLength];
                        int s = p, end = p + compressedLength, d = 0;
                        while (s < end)
                        {
                            int token = src[s++];
                            int literals = token >> 4;
                            if (literals == 15) { int b; do { b = src[s++]; literals += b; } while (b == 255); }
                            Buffer.BlockCopy(src, s, block, d, literals);
                            s += literals; d += literals;
                            if (s >= end) break;
                            int offset = src[s] | src[s + 1] << 8; s += 2;
                            int length = token & 15;
                            if (length == 15) { int b; do { b = src[s++]; length += b; } while (b == 255); }
                            length += 4;
                            if (offset == 0 || offset > d) throw new InvalidDataException("Bad LZ4 offset.");
                            for (int k = 0; k < length; k++, d++) block[d] = block[d - offset];
                        }
                        output.Write(block, 0, originalLength);
                    }
                    else throw new InvalidDataException("Unknown LZ4 block method " + method + ".");
                    p += compressedLength;
                }
                return output.ToArray();
            }
        }

        // ==========================================
        // TEMPLATE / CONSOLE CHUNK ASSEMBLY
        // ==========================================

        private static Dictionary<string, object> FindBlocksContainer(Dictionary<string, object> node)
        {
            object v;
            if (node.TryGetValue("Blocks", out v) && v is byte[]) return node;
            foreach (object value in node.Values)
            {
                Dictionary<string, object> sub = value as Dictionary<string, object>;
                if (sub != null)
                {
                    Dictionary<string, object> res = FindBlocksContainer(sub);
                    if (res != null) return res;
                }
            }
            return null;
        }

        private static void ValidateTemplate(byte[] templateBytes)
        {
            Dictionary<string, object> root = new NBTReader(templateBytes).Parse();
            Dictionary<string, object> level = FindBlocksContainer(root);
            if (level == null)
                throw new InvalidDataException("Console_TEMP.nbt has no 'Blocks' byte array - it is not a console chunk template.");
            if (((byte[])level["Blocks"]).Length != AquaticChunkCompiler.BLOCKS_BYTES)
                throw new InvalidDataException("Console_TEMP.nbt 'Blocks' array must be " + AquaticChunkCompiler.BLOCKS_BYTES + " bytes.");
        }

        private static List<object> ParseListPayload(byte[] payload)
        {
            return new NBTReader(payload).ReadTag(9) as List<object>;
        }

        private static byte[] _templateBytes;
        private static Dictionary<string, object> _templateRoot;

        /// <summary>Copies the template and fills in the converted chunk (replaces the old byte patching of the template).</summary>
        private static Dictionary<string, object> BuildConsoleChunk(byte[] template, int xPos, int zPos, byte[] consoleBlocks, byte[] liquid, byte[] entities, byte[] tileEntities, byte[] tileTicks)
        {
            Dictionary<string, object> root, level;
            if (template != null)
            {
                // the template is parsed once; every chunk gets its own copy of the two compounds it changes
                if (!ReferenceEquals(_templateBytes, template))
                {
                    _templateRoot = new NBTReader(template).Parse();
                    _templateBytes = template;
                }
                Dictionary<string, object> sourceLevel = FindBlocksContainer(_templateRoot) ?? _templateRoot;
                level = new Dictionary<string, object>(sourceLevel, StringComparer.OrdinalIgnoreCase);
                if (ReferenceEquals(sourceLevel, _templateRoot)) root = level;
                else
                {
                    root = new Dictionary<string, object>(_templateRoot, StringComparer.OrdinalIgnoreCase);
                    foreach (string key in root.Keys.ToList())
                        if (ReferenceEquals(root[key], sourceLevel)) root[key] = level;
                }
            }
            else
            {
                root = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                level = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                root["Level"] = level;
            }

            level["xPos"] = xPos;
            level["zPos"] = zPos;
            level["Blocks"] = consoleBlocks;
            if (liquid != null) level["Liquid"] = liquid;

            // The template's lists must not leak into the converted chunk: a list that is empty here is written empty.
            level["Entities"] = new List<object>();
            level["TileEntities"] = new List<object>();
            level["TileTicks"] = new List<object>();
            if (entities != null) level["Entities"] = ParseListPayload(entities);
            if (tileEntities != null) level["TileEntities"] = ParseListPayload(tileEntities);
            if (tileTicks != null) level["TileTicks"] = ParseListPayload(tileTicks);
            return root;
        }

        public static void LoadTileTicksDatabase(string jsonPath)
        {
            _tileTicksMap.Clear();
            _tileTickIds.Clear();
            if (!File.Exists(jsonPath))
            {
                Console.WriteLine("[Database] Warning: TileTicks.json reference missing, scheduled block ticks are converted without it.");
                return;
            }
            int count = 0;
            foreach (var rec in MiniJson.LoadRecords(jsonPath))
            {
                string pcId, consoleIdStr;
                int cId;
                rec.TryGetValue("pc_block_id", out pcId);
                rec.TryGetValue("console_block_id", out consoleIdStr);
                if (!string.IsNullOrEmpty(pcId) && int.TryParse(consoleIdStr, out cId))
                {
                    string key = MappingEngine.NormalizeName(pcId);
                    if (!_tileTicksMap.ContainsKey(key)) _tileTicksMap[key] = cId;     // first row of a name wins (pumpkin: 86, not 257)
                    _tileTickIds.Add(cId);
                    count++;
                }
            }
            Console.WriteLine("[Database] Parsed " + count + " TileTick structural mappings.");
        }

        public static void LoadPottedItemsDatabase(string jsonPath)
        {
            _pottedItemsMap.Clear();
            _pottedDataMap.Clear();
            if (!File.Exists(jsonPath))
            {
                Console.WriteLine("[Database] Warning: PottedItems.json reference missing.");
                return;
            }
            int count = 0;
            foreach (var rec in MiniJson.LoadRecords(jsonPath))
            {
                string pcPottedId, consolePottedIdStr;
                int cId;
                rec.TryGetValue("pc_potted_id", out pcPottedId);
                rec.TryGetValue("console_potted_id", out consolePottedIdStr);
                if (!string.IsNullOrEmpty(pcPottedId) && int.TryParse(consolePottedIdStr, out cId))
                {
                    string key = MappingEngine.NormalizeName(pcPottedId);
                    if (_pottedItemsMap.ContainsKey(key)) { count++; continue; }       // block ids are listed first and win over the item id of the same name
                    _pottedItemsMap[key] = cId;
                    string dataStr; int dId;
                    if ((rec.TryGetValue("console_potted_data", out dataStr) || rec.TryGetValue("console_potted_damage", out dataStr)) && int.TryParse(dataStr, out dId))
                        _pottedDataMap[key] = dId;
                    count++;
                }
            }
            Console.WriteLine("[Database] Successfully parsed " + count + " Potted Item data definitions.");
        }

        // ==========================================
        // BLOCK CONVERSION
        // ==========================================

        private static readonly string[] SkullBlocks =
        {
            "skeleton_skull", "skeleton_wall_skull", "wither_skeleton_skull", "wither_skeleton_wall_skull",
            "zombie_head", "zombie_wall_head", "player_head", "player_wall_head",
            "creeper_head", "creeper_wall_head", "dragon_head", "dragon_wall_head"
        };

        private static bool IsSkullBlock(string nameLower)
        {
            string bare = nameLower.StartsWith("minecraft:") ? nameLower.Substring(10) : nameLower;
            return SkullBlocks.Contains(bare);   // note: piston_head is NOT a skull
        }

        private static byte SkullTypeOf(string nameLower)
        {
            if (nameLower.Contains("wither_skeleton")) return 1;
            if (nameLower.Contains("skeleton")) return 0;
            if (nameLower.Contains("zombie")) return 2;
            if (nameLower.Contains("player")) return 3;
            if (nameLower.Contains("creeper")) return 4;
            if (nameLower.Contains("dragon")) return 5;
            return 0;
        }

        private static int CeilLog2(int value)
        {
            int bits = 0;
            while ((1 << bits) < value) bits++;
            return bits;
        }

        /// <summary>
        /// Unpacks a section's palette indices. Java 1.13-1.15 packs entries across long boundaries,
        /// 1.16+ never splits an entry over two longs. The layout is picked from the array length
        /// (and DataVersion when the length is ambiguous).
        /// </summary>
        private static int[] UnpackPaletteIndices(long[] data, int paletteCount, int dataVersion)
        {
            int[] result = new int[4096];
            if (data == null || data.Length == 0 || paletteCount <= 1) return result;

            int bits = Math.Max(4, CeilLog2(paletteCount));
            ulong mask = (1UL << bits) - 1UL;
            int perLong = 64 / bits;
            int noSpanLength = (4096 + perLong - 1) / perLong;
            int spanLength = (4096 * bits + 63) / 64;

            bool noSpan;
            if (noSpanLength == spanLength) noSpan = true;                                   // both layouts identical
            else if (data.Length == noSpanLength) noSpan = true;
            else if (data.Length == spanLength) noSpan = false;
            else noSpan = dataVersion >= 2529 || data.Length >= noSpanLength;                // damaged data: best guess

            for (int i = 0; i < 4096; i++)
            {
                ulong value;
                if (noSpan)
                {
                    int longIndex = i / perLong;
                    if (longIndex >= data.Length) break;
                    int shift = (i % perLong) * bits;
                    value = ((ulong)data[longIndex] >> shift) & mask;
                }
                else
                {
                    long bitIndex = (long)i * bits;
                    int longIndex = (int)(bitIndex >> 6);
                    int shift = (int)(bitIndex & 63);
                    if (longIndex >= data.Length) break;
                    value = (ulong)data[longIndex] >> shift;
                    if (shift + bits > 64 && longIndex + 1 < data.Length)
                        value |= (ulong)data[longIndex + 1] << (64 - shift);
                    value &= mask;
                }
                result[i] = (int)value;
            }
            return result;
        }

        /// <summary>Console world height: tiles 0 to 255. Java blocks below 0 or above 255 have no place in the chunk.</summary>
        private const int CONSOLE_HEIGHT = 256;

        // Tile bytes main.lua writes into "Liquid" for a waterlogged block (console block id 8, data 0).
        private const byte LIQUID_WATER_B0 = 0x80, LIQUID_WATER_B1 = 0x00;

        /// <summary>
        /// When the Java chunk continues below y = 0 (1.18+ overworld), layer 0 of the console chunk is replaced by
        /// bedrock so the world gets a floor instead of an opening into the void - main.lua does the same.
        /// </summary>
        public static bool BedrockFloorForDeepWorlds = true;

        /// <summary>The chunk converted last was saved by Java 1.12 or older (numeric block ids).</summary>
        private static bool _legacyChunk;

        private static int Nibble(byte[] array, int index)
        {
            if (array == null || (index >> 1) >= array.Length) return 0;
            return (index & 1) == 0 ? array[index >> 1] & 15 : (array[index >> 1] >> 4) & 15;
        }

        /// <summary>
        /// A section of Java 1.2 - 1.12: "Blocks" (id), "Data" (4 bit) and optionally "Add" (id bits 8 - 11).
        /// The console uses the very same ids and data values, so the tile is simply id * 16 + data.
        /// Ids above 255 only exist in modded worlds and become air.
        /// </summary>
        private static void CompileLegacySection(Dictionary<string, object> section, int sectionY, byte[] ids, byte[] targetBuffer, int xPos, int zPos, bool lightOnly)
        {
            object o;
            byte[] data = section.TryGetValue("Data", out o) ? o as byte[] : null;
            byte[] add = section.TryGetValue("Add", out o) ? o as byte[] : null;

            for (int i = 0; i < 4096; i++)
            {
                int id = ids[i] & 0xFF;
                if (add != null) id |= Nibble(add, i) << 8;
                if (id == 0) continue;
                if (id > 255) continue;

                int localY = i / 256, localZ = (i % 256) / 16, localX = i % 16;
                int globalY = sectionY * 16 + localY;
                int value = (id << 4) | Nibble(data, i);
                int offset = ((localX * 16 + localZ) * CONSOLE_GROUP_SIZE) + globalY * 2;
                targetBuffer[offset] = (byte)(value & 0xFF);
                targetBuffer[offset + 1] = (byte)(value >> 8);

                // beds had no tile entity before 1.12; the console wants one (colour red)
                if (!lightOnly && id == 26)
                    JavaToConsole.RecordBlock(xPos * 16 + localX, globalY, zPos * 16 + localZ, "minecraft:legacy_bed", new Dictionary<string, string>());
            }
        }

        private static void CompileBlockData(Dictionary<string, object> root, byte[] targetBuffer, byte[] liquidBuffer, int xPos, int zPos, int dataVersion, bool lightOnly)
        {
            _legacyChunk = false;
            List<object> sections = FindSections(root);
            if (sections == null) return;

            bool bedrockFloor = false;
            if (BedrockFloorForDeepWorlds && MappingEngine.IsMapped("minecraft:bedrock"))
            {
                foreach (object sec in sections)
                {
                    Dictionary<string, object> d = sec as Dictionary<string, object>;
                    if (d == null || !d.ContainsKey("Y") || Convert.ToInt32(d["Y"]) >= 0) continue;
                    object st;
                    if (d.ContainsKey("block_states") || d.ContainsKey("Palette") || d.ContainsKey("palette") || d.TryGetValue("BlockStates", out st)) { bedrockFloor = true; break; }
                }
            }

            foreach (object sec in sections)
            {
                Dictionary<string, object> sectionDict = sec as Dictionary<string, object>;
                if (sectionDict == null) continue;

                int ySectionVal = sectionDict.ContainsKey("Y") ? Convert.ToInt32(sectionDict["Y"]) : 0;
                if (ySectionVal < 0 || ySectionVal >= CONSOLE_HEIGHT / 16) continue;     // outside the console's 0 - 255

                object legacyBlocks;
                if (!sectionDict.ContainsKey("block_states") && !sectionDict.ContainsKey("Palette") && !sectionDict.ContainsKey("palette")
                    && sectionDict.TryGetValue("Blocks", out legacyBlocks) && legacyBlocks is byte[] && ((byte[])legacyBlocks).Length >= 4096)
                {
                    _legacyChunk = true;
                    CompileLegacySection(sectionDict, ySectionVal, (byte[])legacyBlocks, targetBuffer, xPos, zPos, lightOnly);
                    continue;
                }

                object statesObj;
                Dictionary<string, object> statesContainer = sectionDict.TryGetValue("block_states", out statesObj) ? statesObj as Dictionary<string, object> : sectionDict;
                if (statesContainer == null) continue;

                object paletteObj;
                if (!statesContainer.TryGetValue("palette", out paletteObj) && !statesContainer.TryGetValue("Palette", out paletteObj)) continue;

                List<object> paletteList = paletteObj as List<object>;
                if (paletteList == null || paletteList.Count == 0) continue;

                string[] localPaletteHex = new string[paletteList.Count];
                string[] localPaletteName = new string[paletteList.Count];
                Dictionary<string, string>[] localPaletteProps = new Dictionary<string, string>[paletteList.Count];
                BlockExtraInfo[] localPaletteExtra = new BlockExtraInfo[paletteList.Count];

                for (int pIdx = 0; pIdx < paletteList.Count; pIdx++)
                {
                    localPaletteHex[pIdx] = "0000";
                    localPaletteExtra[pIdx] = new BlockExtraInfo();

                    try
                    {
                        Dictionary<string, object> pDict = paletteList[pIdx] as Dictionary<string, object>;
                        if (pDict == null) continue;

                        string name = pDict.ContainsKey("Name") ? pDict["Name"].ToString() : "minecraft:air";
                        string nameLower = name.ToLowerInvariant();

                        Dictionary<string, object> propsDict = null;
                        object propertiesObj;
                        if (pDict.TryGetValue("Properties", out propertiesObj)) propsDict = propertiesObj as Dictionary<string, object>;

                        if (IsSkullBlock(nameLower))
                        {
                            BlockExtraInfo info = new BlockExtraInfo { IsSkull = true, SkullType = SkullTypeOf(nameLower) };

                            if (propsDict != null)
                            {
                                object rotObj, facingObj;
                                if (propsDict.TryGetValue("rotation", out rotObj)) byte.TryParse(rotObj.ToString(), out info.Rot);
                                else if (propsDict.TryGetValue("facing", out facingObj))
                                {
                                    string f = facingObj.ToString().ToLowerInvariant();
                                    // A head on a wall takes its direction from the block's data value (BlocksV2.json);
                                    // "Rot" is only the 0 - 15 rotation of a head standing on the floor.
                                    info.Rot = 0;
                                }
                            }
                            localPaletteExtra[pIdx] = info;
                        }
                        else if (nameLower.Contains("potted_") || nameLower == "minecraft:flower_pot")
                        {
                            BlockExtraInfo info = new BlockExtraInfo { IsFlowerPot = true };
                            ResolvePot(nameLower, out info.PottedItemId, out info.PottedData);
                            localPaletteExtra[pIdx] = info;
                            name = "minecraft:flower_pot";
                        }
                        else if (nameLower == "minecraft:chest")
                        {
                            localPaletteExtra[pIdx] = new BlockExtraInfo { IsChest = true };
                        }
                        else if (nameLower == "minecraft:trapped_chest")
                        {
                            localPaletteExtra[pIdx] = new BlockExtraInfo { IsTrappedChest = true };
                        }
                        else if (nameLower == "minecraft:ender_chest")
                        {
                            localPaletteExtra[pIdx] = new BlockExtraInfo { IsEnderChest = true };
                        }
                        /* Removed Because It Causes Crashes In Game With Adding Furnaces Reason I Unknown And I Didn't Care To Check
                        else if (nameLower == "minecraft:furnace")
                        {
                            localPaletteExtra[pIdx] = new BlockExtraInfo { IsFurnace = true };
                        }*/
                        else if (nameLower == "minecraft:brewing_stand")
                        {
                            localPaletteExtra[pIdx] = new BlockExtraInfo { IsBrewingStand = true };
                        }
                        else if (nameLower == "minecraft:enchanting_table")
                        {
                            localPaletteExtra[pIdx] = new BlockExtraInfo { IsEnchantingTable = true };
                        }
                        else if (nameLower == "minecraft:beacon")
                        {
                            localPaletteExtra[pIdx] = new BlockExtraInfo { IsBeacon = true };
                        }
                        else if (nameLower == "minecraft:conduit")
                        {
                            localPaletteExtra[pIdx] = new BlockExtraInfo { IsConduit = true };
                        }

                        // The database is keyed by name + the properties the console knows about; extra Java
                        // properties are ignored by the resolver, so the full Java state is passed in.
                        Dictionary<string, string> javaProps = new Dictionary<string, string>();
                        if (propsDict != null)
                        {
                            foreach (var kvp in propsDict)
                                javaProps[kvp.Key] = kvp.Value == null ? "" : kvp.Value.ToString();
                        }

                        localPaletteHex[pIdx] = MappingEngine.ResolveHexValue(name, javaProps);

                        // no console tile entity for a block that was written as air
                        bool placed = localPaletteHex[pIdx] != "0000" && localPaletteHex[pIdx] != "0080";
                        if (!placed) localPaletteExtra[pIdx] = new BlockExtraInfo();
                        if (placed && JavaToConsole.TileIdForBlock(nameLower) != null)
                        {
                            localPaletteName[pIdx] = nameLower;
                            localPaletteProps[pIdx] = javaProps;
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[!] Skipping problematic block at index [" + pIdx + "]: " + ex.Message);
                    }
                }

                // 1.18+ sections that consist of one block have a palette but no data array.
                object dataObj;
                long[] rawLongs = null;
                if (statesContainer.TryGetValue("data", out dataObj) || statesContainer.TryGetValue("BlockStates", out dataObj))
                    rawLongs = dataObj as long[];

                int[] paletteIndices = UnpackPaletteIndices(rawLongs, localPaletteHex.Length, dataVersion);

                for (int i = 0; i < 4096; i++)
                {
                    int paletteVal = paletteIndices[i];

                    // Java order inside a section: y * 256 + z * 16 + x
                    int localY = i / 256;
                    int localZ = (i % 256) / 16;
                    int localX = i % 16;

                    int globalY = (ySectionVal * 16) + localY;
                    int positionIdx = (localX * 16) + localZ;

                    if (paletteVal >= localPaletteHex.Length) paletteVal = 0;
                    if (bedrockFloor && globalY == 0) continue;      // layer 0 is filled with bedrock below

                    BlockExtraInfo info = localPaletteExtra[paletteVal];
                    if (info.HasTileEntity && !lightOnly)
                    {
                        AddGeneratedTileEntity(info, (xPos * 16) + localX, globalY, (zPos * 16) + localZ);
                    }
                    if (localPaletteName[paletteVal] != null && !lightOnly)
                        JavaToConsole.RecordBlock((xPos * 16) + localX, globalY, (zPos * 16) + localZ, localPaletteName[paletteVal], localPaletteProps[paletteVal]);

                    ushort shortVal = Convert.ToUInt16(localPaletteHex[paletteVal], 16);

                    // one column = 256 tiles * 2 bytes; the tile for height globalY sits at globalY * 2 inside it
                    int startByteOffset = (positionIdx * CONSOLE_GROUP_SIZE) + (globalY * 2);
                    targetBuffer[startByteOffset] = (byte)((shortVal >> 8) & 0xFF);
                    targetBuffer[startByteOffset + 1] = (byte)(shortVal & 0xFF);

                    // waterlogged bit set: the water itself is stored in the Liquid layer
                    if ((shortVal & 0x0080) != 0 && liquidBuffer != null)
                    {
                        liquidBuffer[startByteOffset] = LIQUID_WATER_B0;
                        liquidBuffer[startByteOffset + 1] = LIQUID_WATER_B1;
                    }
                }
            }

            if (bedrockFloor)
            {
                ushort bedrock = Convert.ToUInt16(MappingEngine.ResolveHexValue("minecraft:bedrock", (IDictionary<string, string>)null), 16);
                for (int column = 0; column < 256; column++)
                {
                    int o = column * CONSOLE_GROUP_SIZE;
                    targetBuffer[o] = (byte)(bedrock >> 8);
                    targetBuffer[o + 1] = (byte)(bedrock & 0xFF);
                    if (liquidBuffer != null) { liquidBuffer[o] = 0; liquidBuffer[o + 1] = 0; }
                }
            }
        }

        /// <summary>Console block id (0 - 2047) stored at a world position of this chunk, or -1 when the position is outside it.</summary>
        private static int ConsoleBlockIdAt(byte[] blocks, int chunkX, int chunkZ, int x, int y, int z)
        {
            if (y < 0 || y >= CONSOLE_HEIGHT || (x >> 4) != chunkX || (z >> 4) != chunkZ) return -1;
            int o = (((x & 15) * 16 + (z & 15)) * CONSOLE_GROUP_SIZE) + y * 2;
            int value = blocks[o] | (blocks[o + 1] << 8);
            return (value >> 4) & 0x7FF;
        }

        /// <summary>
        /// Java scheduled ticks -> console TileTicks.
        /// The console only runs a tick when its block id equals the block that is really at that position, so the id
        /// is read from the converted chunk (i.e. it is exactly what BlocksV2.json placed there). TileTicks.json says
        /// which console ids may carry a tick and is the name -> id table for ticks whose block the lookup cannot see.
        /// Ticks below y 0 / above 255, on air, or on a block that became something untickable are left out.
        /// </summary>
        private static byte[] SerializeTileTicks(Dictionary<string, object> root, byte[] consoleBlocks, int chunkX, int chunkZ)
        {
            List<byte[]> serialized = new List<byte[]>();
            HashSet<long> seen = new HashSet<long>();

            // 1.18+: block_ticks + fluid_ticks, 1.13 - 1.17: TileTicks + LiquidTicks
            string[] keys = { "block_ticks", "TileTicks", "fluid_ticks", "LiquidTicks" };
            foreach (string key in keys)
            {
                bool fluid = key == "fluid_ticks" || key == "LiquidTicks";
                List<object> list = FindDeepKey(root, key) as List<object>;
                if (list == null) continue;

                foreach (object entry in list)
                {
                    Dictionary<string, object> tick = entry as Dictionary<string, object>;
                    if (tick == null) continue;
                    try
                    {
                        object xo, yo, zo, io, to;
                        if (!tick.TryGetValue("x", out xo) || !tick.TryGetValue("y", out yo) || !tick.TryGetValue("z", out zo)) continue;
                        int x = Convert.ToInt32(xo), y = Convert.ToInt32(yo), z = Convert.ToInt32(zo);
                        if (y < 0 || y >= CONSOLE_HEIGHT) continue;

                        int id = ConsoleBlockIdAt(consoleBlocks, chunkX, chunkZ, x, y, z);
                        if (id < 0)
                        {
                            // not inside this chunk's block array: fall back to the name table
                            if (!tick.TryGetValue("i", out io) || io == null) continue;
                            if (!_tileTicksMap.TryGetValue(MappingEngine.NormalizeName(io.ToString()), out id)) continue;
                        }
                        if (id == 0) continue;
                        if (fluid && (id < 8 || id > 11)) continue;                       // the water of a waterlogged block needs no tick
                        if (_tileTickIds.Count > 0 && !_tileTickIds.Contains(id)) continue;
                        if (!seen.Add(JavaToConsole.PosKey(x, y, z))) continue;           // one tick per position

                        int delay = tick.TryGetValue("t", out to) && to != null ? Convert.ToInt32(to) : 1;

                        using (MemoryStream ms = new MemoryStream())
                        {
                            // tag order of the console example: y, i, x, z, t
                            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, y);
                            ms.WriteByte(3); WriteNbtString(ms, "i"); WriteInt32Raw(ms, id);
                            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, x);
                            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, z);
                            ms.WriteByte(3); WriteNbtString(ms, "t"); WriteInt32Raw(ms, delay);
                            ms.WriteByte(0);
                            serialized.Add(ms.ToArray());
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("[!] Skipping 1 broken scheduled tick: " + ex.Message);
                    }
                }
            }
            if (serialized.Count == 0) return null;

            using (MemoryStream ms = new MemoryStream())
            {
                ms.WriteByte(10);
                WriteInt32Raw(ms, serialized.Count);
                foreach (byte[] bytes in serialized) ms.Write(bytes, 0, bytes.Length);
                return ms.ToArray();
            }
        }

        private static void AddGeneratedTileEntity(BlockExtraInfo info, int globalX, int globalY, int globalZ)
        {
            Dictionary<string, object> te = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            te["x"] = globalX; te["y"] = globalY; te["z"] = globalZ;

            if (info.IsSkull)
            {
                te["id"] = "minecraft:skull"; te["SkullType"] = info.SkullType; te["Rot"] = info.Rot; te["ExtraType"] = "";
            }
            else if (info.IsFlowerPot)
            {
                te["id"] = "minecraft:flower_pot"; te["Item"] = info.PottedItemId; te["Data"] = info.PottedData;
            }
            else if (info.IsChest) { te["id"] = "minecraft:chest"; te["_customType"] = "chest"; }
            else if (info.IsTrappedChest) { te["id"] = "minecraft:trapped_chest"; te["_customType"] = "trapped_chest"; }
            else if (info.IsEnderChest) { te["id"] = "minecraft:ender_chest"; te["_customType"] = "ender_chest"; }
            /* Removed Because It Causes Crashes In Game With Adding Furnaces Reason I Unknown And I Didn't Care To Check
            else if (info.IsFurnace) { te["id"] = "minecraft:furnace"; te["_customType"] = "furnace"; }
            */
            else if (info.IsBrewingStand) { te["id"] = "minecraft:brewing_stand"; te["_customType"] = "brewing_stand"; }
            else if (info.IsEnchantingTable) { te["id"] = "minecraft:enchanting_table"; te["_customType"] = "enchanting_table"; }
            else if (info.IsBeacon) { te["id"] = "minecraft:beacon"; te["_customType"] = "beacon"; }
            else if (info.IsConduit) { te["id"] = "minecraft:conduit"; te["_customType"] = "conduit"; }
            else return;

            _generatedTileEntities.Add(te);
        }

        private static List<object> FindSections(Dictionary<string, object> node)
        {
            object s;
            if (node.TryGetValue("sections", out s) && s is List<object>) return (List<object>)s;
            if (node.TryGetValue("Sections", out s) && s is List<object>) return (List<object>)s;
            foreach (object value in node.Values)
            {
                Dictionary<string, object> subNode = value as Dictionary<string, object>;
                if (subNode != null)
                {
                    List<object> res = FindSections(subNode);
                    if (res != null) return res;
                }
            }
            return null;
        }

        private static int GetDeepInt(Dictionary<string, object> node, string key)
        {
            object v;
            if (node.TryGetValue(key, out v) && v != null) return Convert.ToInt32(v);
            foreach (object value in node.Values)
            {
                Dictionary<string, object> subNode = value as Dictionary<string, object>;
                if (subNode != null)
                {
                    try { return GetDeepInt(subNode, key); } catch { }
                }
            }
            throw new Exception("Missing key: " + key);
        }

        // container / owned blocks the console tags with its ownership fields; chest, trapped_chest, ender_chest,
        // furnace and beacon already get them from their dedicated writers / generators.
        private static readonly HashSet<string> CsOwnerTileEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "minecraft:shulker_box", "minecraft:banner", "minecraft:dispenser", "minecraft:hopper", "minecraft:dropper"
        };

        private static void WriteTileEntityEntry(MemoryStream ms, Dictionary<string, object> compound)
        {
            // normalize to the console tile-entity shape: drop the Java-only "keepPacked", add the console
            // ownership fields the game writes on container blocks when they are missing.
            compound.Remove("keepPacked");
            compound.Remove("RotationC4");
            object idv;
            if (compound.TryGetValue("id", out idv) && idv is string csId && CsOwnerTileEntities.Contains(csId))
            {
                if (!compound.ContainsKey("CScreatedOnHost")) compound["CScreatedOnHost"] = (sbyte)1;
                if (!compound.ContainsKey("CSnamedByRestricted")) compound["CSnamedByRestricted"] = (sbyte)0;
                if (!compound.ContainsKey("CSownerUUID")) compound["CSownerUUID"] = "";
                // the console leaves an empty shulker box with no Items tag at all
                if (string.Equals(csId, "minecraft:shulker_box", StringComparison.OrdinalIgnoreCase))
                {
                    object itv;
                    if (compound.TryGetValue("Items", out itv) && itv is List<object> il && il.Count == 0) compound.Remove("Items");
                }
            }

            object idVal;
            if (compound.TryGetValue("id", out idVal))
            {
                string idStr = idVal == null ? null : idVal.ToString();
                if (idStr == "minecraft:skull") { WriteSkullTileEntity(ms, compound); return; }
                if (idStr == "minecraft:flower_pot") { WriteFlowerPotTileEntity(ms, compound); return; }
            }

            // Check custom generated blocks targets
            object typeVal;
            if (compound.TryGetValue("_customType", out typeVal))
            {
                string typeStr = typeVal == null ? null : typeVal.ToString();
                if (typeStr == "chest") { WriteChestTileEntity(ms, compound); return; }
                if (typeStr == "trapped_chest") { WriteTrappedChestTileEntity(ms, compound); return; }
                if (typeStr == "ender_chest") { WriteEnderChestTileEntity(ms, compound); return; }
                /* Removed Because It Causes Crashes In Game With Adding Furnaces Reason I Unknown And I Didn't Care To Check
                if (typeStr == "furnace") { WriteFurnaceTileEntity(ms, compound); return; }
                */
                if (typeStr == "brewing_stand") { WriteBrewingStandTileEntity(ms, compound); return; }
                if (typeStr == "enchanting_table") { WriteEnchantingTableTileEntity(ms, compound); return; }
                if (typeStr == "beacon") { WriteBeaconTileEntity(ms, compound); return; }
                if (typeStr == "conduit") { WriteConduitTileEntity(ms, compound); return; }
            }

            WriteCompoundPayload(ms, compound);
        }

        /// <summary>Java 1.12 and older store skulls and flower pots as tile entities; they are turned into the console form here.</summary>
        private static void AddLegacySkullOrPot(Dictionary<string, object> java, string id)
        {
            object xo, yo, zo, v;
            if (!java.TryGetValue("x", out xo) || !java.TryGetValue("y", out yo) || !java.TryGetValue("z", out zo)) return;
            Dictionary<string, object> te = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            te["x"] = Convert.ToInt32(xo); te["y"] = Convert.ToInt32(yo); te["z"] = Convert.ToInt32(zo);

            if (id == "minecraft:skull")
            {
                int type = java.TryGetValue("SkullType", out v) && v != null ? Convert.ToInt32(v) : 0;
                int rot = java.TryGetValue("Rot", out v) && v != null ? Convert.ToInt32(v) : 0;
                te["id"] = "minecraft:skull";
                te["SkullType"] = (byte)(type < 0 || type > 5 ? 0 : type);
                te["Rot"] = (byte)(rot & 15);
            }
            else
            {
                int item = 0, data = java.TryGetValue("Data", out v) && v != null ? Convert.ToInt32(v) : 0;
                if (java.TryGetValue("Item", out v) && v != null)
                {
                    string name = v as string;
                    if (name == null) item = Convert.ToInt32(v);                                    // 1.7: numeric id
                    else if (name.Length > 0)
                    {
                        // "minecraft:red_flower" -> PottedItems.json row "minecraft:potted_red_flower"
                        string bare = name.ToLowerInvariant();
                        if (bare.StartsWith("minecraft:")) bare = bare.Substring(10);
                        if (!_pottedItemsMap.TryGetValue("minecraft:potted_" + bare, out item))
                        {
                            // PottedItems.json has no row (or is missing): the built-in id of that plant
                            item = 0;
                            foreach (PotPlant plant in PotPlants.Values)
                                if (plant.Key.Equals("minecraft:potted_" + bare, StringComparison.OrdinalIgnoreCase)) { item = plant.FallbackId; break; }
                        }
                    }
                }
                te["id"] = "minecraft:flower_pot";
                te["Item"] = item;
                te["Data"] = item == 0 ? 0 : data;
            }
            _generatedTileEntities.Add(te);
        }

        private static byte[] SerializeTileEntities(Dictionary<string, object> node, byte[] consoleBlocks, int chunkX, int chunkZ)
        {
            // 1.18+ renamed TileEntities to block_entities
            object match = FindDeepKey(node, "TileEntities") ?? FindDeepKey(node, "block_entities");
            List<object> list = match as List<object> ?? new List<object>();

            // Java 1.10 and older: "Chest", "MobSpawner" ... -> "minecraft:chest", "minecraft:mob_spawner"
            foreach (object e in list)
            {
                var c = e as Dictionary<string, object>;
                if (c == null) continue;
                JavaToConsole.ModerniseTileEntityId(c);
                object idObj;
                string id = c.TryGetValue("id", out idObj) && idObj != null ? idObj.ToString().ToLowerInvariant() : "";
                if (_legacyChunk && (id == "minecraft:skull" || id == "minecraft:flower_pot")) AddLegacySkullOrPot(c, id);
            }

            // Java skull/head tile entities use a different layout; the console ones generated from the block palette replace them.
            list = list.Where(e =>
            {
                var c = e as Dictionary<string, object>;
                object id;
                if (c == null || !c.TryGetValue("id", out id) || id == null) return true;
                string n = id.ToString().ToLowerInvariant();
                return !(n == "minecraft:skull" || n == "minecraft:flower_pot" || n.EndsWith("_skull") || n.EndsWith("_head"));
            }).ToList();

            // A tile entity below y 0 or above 255 belongs to a block that does not exist on the console.
            list = list.Where(e =>
            {
                var c = e as Dictionary<string, object>;
                object y;
                if (c == null || !c.TryGetValue("y", out y) || y == null) return true;
                int yy = Convert.ToInt32(y);
                return yy >= 0 && yy < CONSOLE_HEIGHT;
            }).ToList();

            // Add / fix the tags main.lua writes. A tile entity is only written when the console has that kind of tile
            // entity AND its block really is in the converted chunk; anything else (tile entities of blocks that
            // became air, of mods, of newer Java versions) would be data the console cannot use.
            HashSet<long> javaPositions = new HashSet<long>();
            List<object> usable = new List<object>();
            foreach (object entry in list)
            {
                var c = entry as Dictionary<string, object>;
                if (c == null || !c.ContainsKey("x") || !c.ContainsKey("y") || !c.ContainsKey("z")) continue;
                int tx = Convert.ToInt32(c["x"]), ty = Convert.ToInt32(c["y"]), tz = Convert.ToInt32(c["z"]);
                if (ConsoleBlockIdAt(consoleBlocks, chunkX, chunkZ, tx, ty, tz) <= 0) continue;
                if (!JavaToConsole.MergeTileEntity(c)) continue;
                javaPositions.Add(JavaToConsole.PosKey(tx, ty, tz));
                usable.Add(c);
            }
            list = usable;
            // blocks main.lua gives a tile entity that Java saved without one (note blocks, ...)
            foreach (var te in JavaToConsole.CreateMissingTileEntities(javaPositions)) list.Add(te);

            List<object> combined = new List<object>(list);

            // Set up a lookup table of existing Tile Entity coordinates to avoid overwriting them
            HashSet<Tuple<int, int, int>> existingCoords = new HashSet<Tuple<int, int, int>>();
            foreach (object entry in list)
            {
                var compound = entry as Dictionary<string, object>;
                if (compound != null)
                {
                    int x = compound.ContainsKey("x") ? Convert.ToInt32(compound["x"]) : 0;
                    int y = compound.ContainsKey("y") ? Convert.ToInt32(compound["y"]) : 0;
                    int z = compound.ContainsKey("z") ? Convert.ToInt32(compound["z"]) : 0;
                    existingCoords.Add(Tuple.Create(x, y, z));
                }
            }

            // Only add dynamically generated elements if no Tile Entity exists at that exact coordinate sequence
            foreach (var gen in _generatedTileEntities)
            {
                int x = gen.ContainsKey("x") ? Convert.ToInt32(gen["x"]) : 0;
                int y = gen.ContainsKey("y") ? Convert.ToInt32(gen["y"]) : 0;
                int z = gen.ContainsKey("z") ? Convert.ToInt32(gen["z"]) : 0;

                if (!existingCoords.Contains(Tuple.Create(x, y, z)) && ConsoleBlockIdAt(consoleBlocks, chunkX, chunkZ, x, y, z) > 0)
                {
                    existingCoords.Add(Tuple.Create(x, y, z));
                    combined.Add(gen);
                }
            }

            if (combined.Count == 0) return null;

            // Every entry is serialized on its own so a broken one can be dropped without corrupting the list count.
            List<byte[]> serialized = new List<byte[]>();
            foreach (object entry in combined)
            {
                try
                {
                    var compound = entry as Dictionary<string, object>;
                    if (compound == null) continue;

                    using (MemoryStream entryStream = new MemoryStream())
                    {
                        WriteTileEntityEntry(entryStream, compound);
                        serialized.Add(entryStream.ToArray());
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[!] Skipping 1 broken Tile Entity structure: " + ex.Message);
                }
            }
            if (serialized.Count == 0) return null;

            using (MemoryStream ms = new MemoryStream())
            {
                ms.WriteByte(10); // TAG_Compound
                WriteInt32Raw(ms, serialized.Count);
                foreach (byte[] bytes in serialized) ms.Write(bytes, 0, bytes.Length);
                return ms.ToArray();
            }
        }

        public static void ProcessAndConvertItemCompounds(object node)
        {
            if (node is Dictionary<string, object> dict)
            {
                bool hasId = dict.TryGetValue("id", out var idVal) && idVal is string;
                bool hasCountOrSlot = dict.ContainsKey("Count") || dict.ContainsKey("Slot");

                if (hasId && hasCountOrSlot)
                {
                    // 1.20.5+ stores the stack size as an int called "count"; the console wants a byte called "Count".
                    object countVal;
                    if (dict.TryGetValue("Count", out countVal) && countVal != null && !(countVal is sbyte))
                    {
                        try
                        {
                            int stack = Convert.ToInt32(countVal);
                            dict.Remove("Count");
                            dict["Count"] = (sbyte)Math.Max(-128, Math.Min(127, stack));
                        }
                        catch (Exception) { }
                    }

                    if (!dict.TryGetValue("Damage", out var damageVal))
                    {
                        dict["Damage"] = (short)0;
                    }
                    else
                    {
                        dict["Damage"] = Convert.ToInt16(damageVal);
                    }

                    ConvertSingleItemCompound(dict);
                }

                var keys = dict.Keys.ToList();
                foreach (var key in keys)
                {
                    ProcessAndConvertItemCompounds(dict[key]);
                }
            }
            else if (node is List<object> list)
            {
                foreach (var item in list)
                {
                    ProcessAndConvertItemCompounds(item);
                }
            }
        }

        private static void ConvertSingleItemCompound(Dictionary<string, object> item)
        {
            if (item.TryGetValue("id", out var idVal))
            {
                string pcId = idVal.ToString();
                var rule = MappingEngine.MatchItemRule(pcId, item);
                // wear and enchantments of items that keep their Java compound (chests, mobs ...)
                if (MappingEngine.ItemRulesEnabled) JavaToConsole.FixKeptItem(item, rule != null);
                if (rule != null)
                {
                    item["id"] = rule.ConsoleItem;

                    short damageVal = 0;
                    if (!string.IsNullOrEmpty(rule.ConsoleData))
                    {
                        if (rule.ConsoleData.Contains("Damage, "))
                        {
                            int idx = rule.ConsoleData.IndexOf("Damage, ") + 8;
                            int endIdx = rule.ConsoleData.IndexOf(',', idx);
                            if (endIdx != -1 && short.TryParse(rule.ConsoleData.Substring(idx, endIdx - idx).Trim(), out short parsedDamage))
                            {
                                damageVal = parsedDamage;
                            }
                        }

                        InjectConsoleExtraNbt(item, rule.ConsoleData);
                    }
                    item["Damage"] = damageVal;
                }
                else
                {
                    // named *_spawn_egg ids do not exist on the console (wither, giant, ender_dragon,
                    // illusioner, zombified_piglin ...): fold to spawn_egg + EntityTag like every other egg
                    string bare = pcId.Contains(":") ? pcId.Substring(pcId.IndexOf(':') + 1) : pcId;
                    bare = bare.Trim().ToLowerInvariant();
                    if (bare.EndsWith("_spawn_egg") || bare == "spawn_egg")
                    {
                        Dictionary<string, object> tagC = item.TryGetValue("tag", out var tObj) ? tObj as Dictionary<string, object> : null;
                        Dictionary<string, object> entTag = tagC != null && tagC.TryGetValue("EntityTag", out var eObj) ? eObj as Dictionary<string, object> : null;
                        string mob;
                        if (bare == "spawn_egg")
                        {
                            mob = entTag != null && entTag.TryGetValue("id", out var mid) ? mid.ToString() : "";
                            if (mob.Contains(":")) mob = mob.Substring(mob.IndexOf(':') + 1);
                        }
                        else mob = bare.Substring(0, bare.Length - 10);

                        string cid = JavaToConsole.ConsoleEntityId(mob);
                        if (cid != null)
                        {
                            item["id"] = "minecraft:spawn_egg";
                            if (tagC == null) { tagC = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase); item["tag"] = tagC; }
                            if (entTag == null) { entTag = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase); tagC["EntityTag"] = entTag; }
                            entTag["id"] = cid;
                            item["Damage"] = (short)0;
                        }
                    }
                }
            }
        }

        internal static void InjectConsoleExtraNbt(Dictionary<string, object> item, string consoleData)
        {
            if (string.IsNullOrEmpty(consoleData)) return;

            if (consoleData.Contains("Compound_Tag: tag"))
            {
                Dictionary<string, object> tagCompound;
                if (item.TryGetValue("tag", out var tagObj) && tagObj is Dictionary<string, object> existingTag)
                {
                    tagCompound = existingTag;
                }
                else
                {
                    tagCompound = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    item["tag"] = tagCompound;
                }

                if (consoleData.Contains("Compound_Tag: EntityTag"))
                {
                    Dictionary<string, object> entityTag;
                    if (tagCompound.TryGetValue("EntityTag", out var entityTagObj) && entityTagObj is Dictionary<string, object> existingEntityTag)
                    {
                        entityTag = existingEntityTag;
                    }
                    else
                    {
                        entityTag = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                        tagCompound["EntityTag"] = entityTag;
                    }

                    int idKeyIdx = consoleData.IndexOf("id:");
                    if (idKeyIdx != -1)
                    {
                        int startIdx = idKeyIdx + 3;
                        int endIdx = consoleData.IndexOf(',', startIdx);
                        if (endIdx == -1) endIdx = consoleData.Length;
                        string entityId = consoleData.Substring(startIdx, endIdx - startIdx).Replace("\"", "").Trim();
                        entityTag["id"] = entityId;
                    }
                }

                if (consoleData.Contains("StoredEnchantments"))
                {
                    List<object> enchList;
                    if (tagCompound.TryGetValue("StoredEnchantments", out var storedEnchObj) && storedEnchObj is List<object> existingList)
                    {
                        enchList = existingList;
                    }
                    else
                    {
                        enchList = new List<object>();
                        tagCompound["StoredEnchantments"] = enchList;
                    }

                    Dictionary<string, object> enchComp = null;
                    if (enchList.Count > 0 && enchList[0] is Dictionary<string, object> firstEnch)
                    {
                        enchComp = firstEnch;
                    }
                    else
                    {
                        enchComp = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                        enchList.Add(enchComp);
                    }

                    int idIdx = consoleData.IndexOf("id:");
                    if (idIdx != -1)
                    {
                        int startIdx = idIdx + 3;
                        int endIdx = consoleData.IndexOf(',', startIdx);
                        if (endIdx == -1) endIdx = consoleData.Length;
                        string idStr = consoleData.Substring(startIdx, endIdx - startIdx).Trim();
                        if (short.TryParse(idStr, out short parsedId))
                        {
                            enchComp["id"] = parsedId;
                        }
                    }

                    int lvlIdx = consoleData.IndexOf("lvl:");
                    if (lvlIdx != -1)
                    {
                        int startIdx = lvlIdx + 4;
                        int endIdx = consoleData.IndexOf(',', startIdx);
                        if (endIdx == -1) endIdx = consoleData.Length;
                        string lvlStr = consoleData.Substring(startIdx, endIdx - startIdx).Trim();
                        if (short.TryParse(lvlStr, out short parsedLvl))
                        {
                            enchComp["lvl"] = parsedLvl;
                        }
                    }
                }
            }
        }

        private static void WriteSkullTileEntity(MemoryStream ms, Dictionary<string, object> dict)
        {
            // Tag order and set exactly like the console example: id, x, y, z, SkullType (byte), Rot (byte).
            ms.WriteByte(8); WriteNbtString(ms, "id"); WriteNbtString(ms, "minecraft:skull");
            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, dict.TryGetValue("x", out var x) ? Convert.ToInt32(x) : 0);
            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, dict.TryGetValue("y", out var y) ? Convert.ToInt32(y) : 0);
            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, dict.TryGetValue("z", out var z) ? Convert.ToInt32(z) : 0);
            ms.WriteByte(1); WriteNbtString(ms, "SkullType"); ms.WriteByte(dict.TryGetValue("SkullType", out var st) ? Convert.ToByte(st) : (byte)0);
            ms.WriteByte(1); WriteNbtString(ms, "Rot"); ms.WriteByte(dict.TryGetValue("Rot", out var r) ? Convert.ToByte(r) : (byte)0);
            ms.WriteByte(8); WriteNbtString(ms, "ExtraType"); WriteNbtString(ms, dict.TryGetValue("ExtraType", out var et) && et is string ets ? ets : "");
            ms.WriteByte(0);
        }

        private static void WriteFlowerPotTileEntity(MemoryStream ms, Dictionary<string, object> dict)
        {
            // Same tag order as the console example: id, x, y, z, Item (int), Data (int).
            ms.WriteByte(8); WriteNbtString(ms, "id"); WriteNbtString(ms, "minecraft:flower_pot");
            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, dict.TryGetValue("x", out var x) ? Convert.ToInt32(x) : 0);
            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, dict.TryGetValue("y", out var y) ? Convert.ToInt32(y) : 0);
            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, dict.TryGetValue("z", out var z) ? Convert.ToInt32(z) : 0);
            ms.WriteByte(3); WriteNbtString(ms, "Item"); WriteInt32Raw(ms, dict.TryGetValue("Item", out var item) ? Convert.ToInt32(item) : 0);
            ms.WriteByte(3); WriteNbtString(ms, "Data"); WriteInt32Raw(ms, dict.TryGetValue("Data", out var data) ? Convert.ToInt32(data) : 0);
            ms.WriteByte(0);
        }

        private static void WriteChestTileEntity(MemoryStream ms, Dictionary<string, object> dict)
        {
            int x = dict.TryGetValue("x", out var xVal) ? Convert.ToInt32(xVal) : 0;
            int y = dict.TryGetValue("y", out var yVal) ? Convert.ToInt32(yVal) : 0;
            int z = dict.TryGetValue("z", out var zVal) ? Convert.ToInt32(zVal) : 0;

            ms.WriteByte(1); WriteNbtString(ms, "bonus"); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtString(ms, "id"); WriteNbtString(ms, "minecraft:chest");
            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, y);
            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, x);
            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, z);
            ms.WriteByte(9); WriteNbtString(ms, "Items"); ms.WriteByte(1); WriteInt32Raw(ms, 0); // Empty list of items
            ms.WriteByte(1); WriteNbtString(ms, "CScreatedOnHost"); ms.WriteByte(1);
            ms.WriteByte(1); WriteNbtString(ms, "CSnamedByRestricted"); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtString(ms, "CSownerUUID"); WriteNbtString(ms, "");
            ms.WriteByte(0);
        }

        private static void WriteTrappedChestTileEntity(MemoryStream ms, Dictionary<string, object> dict)
        {
            int x = dict.TryGetValue("x", out var xVal) ? Convert.ToInt32(xVal) : 0;
            int y = dict.TryGetValue("y", out var yVal) ? Convert.ToInt32(yVal) : 0;
            int z = dict.TryGetValue("z", out var zVal) ? Convert.ToInt32(zVal) : 0;

            ms.WriteByte(1); WriteNbtString(ms, "bonus"); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtString(ms, "id"); WriteNbtString(ms, "minecraft:chest");
            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, y);
            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, x);
            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, z);
            ms.WriteByte(9); WriteNbtString(ms, "Items"); ms.WriteByte(1); WriteInt32Raw(ms, 0); // Empty list of items
            ms.WriteByte(1); WriteNbtString(ms, "CScreatedOnHost"); ms.WriteByte(1);
            ms.WriteByte(1); WriteNbtString(ms, "CSnamedByRestricted"); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtString(ms, "CSownerUUID"); WriteNbtString(ms, "");
            ms.WriteByte(0);
        }

        private static void WriteEnderChestTileEntity(MemoryStream ms, Dictionary<string, object> dict)
        {
            int x = dict.TryGetValue("x", out var xVal) ? Convert.ToInt32(xVal) : 0;
            int y = dict.TryGetValue("y", out var yVal) ? Convert.ToInt32(yVal) : 0;
            int z = dict.TryGetValue("z", out var zVal) ? Convert.ToInt32(zVal) : 0;

            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, y);
            ms.WriteByte(8); WriteNbtString(ms, "id"); WriteNbtString(ms, "minecraft:ender_Chest");
            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, x);
            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, z);
            ms.WriteByte(0);
        }

        /* Removed Because It Causes Crashes In Game With Adding Furnaces Reason I Unknown And I Didn't Care To Check
        private static void WriteFurnaceTileEntity(MemoryStream ms, Dictionary<string, object> dict)
        {
            int x = dict.TryGetValue("x", out var xVal) ? Convert.ToInt32(xVal) : 0;
            int y = dict.TryGetValue("y", out var yVal) ? Convert.ToInt32(yVal) : 0;
            int z = dict.TryGetValue("z", out var zVal) ? Convert.ToInt32(zVal) : 0;

            ms.WriteByte(2); WriteNbtString(ms, "CookTime"); ms.WriteByte(0); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtString(ms, "id"); WriteNbtString(ms, "minecraft:furnace");
            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, y);
            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, x);
            ms.WriteByte(2); WriteNbtString(ms, "BurnTime"); ms.WriteByte(0); ms.WriteByte(0);
            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, z);
            ms.WriteByte(2); WriteNbtString(ms, "CookTimeTotal"); ms.WriteByte(0); ms.WriteByte(0);
            ms.WriteByte(1); WriteNbtString(ms, "CScreatedOnHost"); ms.WriteByte(1);
            ms.WriteByte(9); WriteNbtString(ms, "Items"); ms.WriteByte(1); WriteInt32Raw(ms, 0); // Empty list of items
            ms.WriteByte(1); WriteNbtString(ms, "CSnamedByRestricted"); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtString(ms, "CSownerUUID"); WriteNbtString(ms, "");
            ms.WriteByte(1); WriteNbtString(ms, "CharcoalUsed"); ms.WriteByte(0);
            ms.WriteByte(0);
        }
        */

        private static void WriteBrewingStandTileEntity(MemoryStream ms, Dictionary<string, object> dict)
        {
            int x = dict.TryGetValue("x", out var xVal) ? Convert.ToInt32(xVal) : 0;
            int y = dict.TryGetValue("y", out var yVal) ? Convert.ToInt32(yVal) : 0;
            int z = dict.TryGetValue("z", out var zVal) ? Convert.ToInt32(zVal) : 0;

            ms.WriteByte(2); WriteNbtString(ms, "BrewTime"); ms.WriteByte(0); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtString(ms, "id"); WriteNbtString(ms, "minecraft:brewing_stand");
            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, y);
            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, x);
            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, z);
            ms.WriteByte(9); WriteNbtString(ms, "Items"); ms.WriteByte(1); WriteInt32Raw(ms, 0); // Empty list of items
            ms.WriteByte(1); WriteNbtString(ms, "CScreatedOnHost"); ms.WriteByte(1);
            ms.WriteByte(1); WriteNbtString(ms, "CSnamedByRestricted"); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtString(ms, "CSownerUUID"); WriteNbtString(ms, "");
            ms.WriteByte(1); WriteNbtString(ms, "Fuel"); ms.WriteByte(0);
            ms.WriteByte(0);
        }

        private static void WriteEnchantingTableTileEntity(MemoryStream ms, Dictionary<string, object> dict)
        {
            int x = dict.TryGetValue("x", out var xVal) ? Convert.ToInt32(xVal) : 0;
            int y = dict.TryGetValue("y", out var yVal) ? Convert.ToInt32(yVal) : 0;
            int z = dict.TryGetValue("z", out var zVal) ? Convert.ToInt32(zVal) : 0;

            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, y);
            ms.WriteByte(8); WriteNbtString(ms, "id"); WriteNbtString(ms, "minecraft:enchanting_table");
            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, x);
            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, z);
            ms.WriteByte(1); WriteNbtString(ms, "CScreatedOnHost"); ms.WriteByte(1);
            ms.WriteByte(1); WriteNbtString(ms, "CSnamedByRestricted"); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtString(ms, "CSownerUUID"); WriteNbtString(ms, "");
            ms.WriteByte(0);
        }

        private static void WriteBeaconTileEntity(MemoryStream ms, Dictionary<string, object> dict)
        {
            int x = dict.TryGetValue("x", out var xVal) ? Convert.ToInt32(xVal) : 0;
            int y = dict.TryGetValue("y", out var yVal) ? Convert.ToInt32(yVal) : 0;
            int z = dict.TryGetValue("z", out var zVal) ? Convert.ToInt32(zVal) : 0;

            ms.WriteByte(8); WriteNbtString(ms, "id"); WriteNbtString(ms, "minecraft:beacon");
            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, y);
            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, x);
            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, z);
            ms.WriteByte(3); WriteNbtString(ms, "Primary"); WriteInt32Raw(ms, -1);
            ms.WriteByte(1); WriteNbtString(ms, "CScreatedOnHost"); ms.WriteByte(1);
            ms.WriteByte(1); WriteNbtString(ms, "CSnamedByRestricted"); ms.WriteByte(0);
            ms.WriteByte(8); WriteNbtString(ms, "CSownerUUID"); WriteNbtString(ms, "");
            ms.WriteByte(3); WriteNbtString(ms, "Secondary"); WriteInt32Raw(ms, -1);
            ms.WriteByte(3); WriteNbtString(ms, "Levels"); WriteInt32Raw(ms, 0);
            ms.WriteByte(0);
        }

        private static void WriteConduitTileEntity(MemoryStream ms, Dictionary<string, object> dict)
        {
            int x = dict.TryGetValue("x", out var xVal) ? Convert.ToInt32(xVal) : 0;
            int y = dict.TryGetValue("y", out var yVal) ? Convert.ToInt32(yVal) : 0;
            int z = dict.TryGetValue("z", out var zVal) ? Convert.ToInt32(zVal) : 0;

            ms.WriteByte(3); WriteNbtString(ms, "Target"); WriteInt32Raw(ms, -1);
            ms.WriteByte(3); WriteNbtString(ms, "y"); WriteInt32Raw(ms, y);
            ms.WriteByte(8); WriteNbtString(ms, "id"); WriteNbtString(ms, "minecraft:conduit");
            ms.WriteByte(3); WriteNbtString(ms, "x"); WriteInt32Raw(ms, x);
            ms.WriteByte(3); WriteNbtString(ms, "z"); WriteInt32Raw(ms, z);

            ms.WriteByte(1); WriteNbtString(ms, "Active"); ms.WriteByte(0);
            ms.WriteByte(0);
        }


        // ==========================================
        // ENTITY CONVERSION (Java entity -> console entity)
        // ==========================================

        private static readonly string[] EntityLeadKeys =
            { "id", "Pos", "Motion", "Rotation", "OnGround", "Invulnerable", "Air", "Fire", "Dimension", "PortalCooldown", "UUID" };

        /// <summary>Java UUID (int[4], or UUIDMost/UUIDLeast) -> console string "ent" + sign-extended hex of each int.</summary>
        private static string ConsoleUuid(Dictionary<string, object> e)
        {
            int[] ints = null;
            object v;
            if (e.TryGetValue("UUID", out v))
            {
                ints = v as int[];
                if (ints == null && v is string) return (string)v;
            }
            if (ints == null)
            {
                object most, least;
                if (e.TryGetValue("UUIDMost", out most) && e.TryGetValue("UUIDLeast", out least))
                {
                    long m = Convert.ToInt64(most), l = Convert.ToInt64(least);
                    ints = new[] { (int)(m >> 32), (int)m, (int)(l >> 32), (int)l };
                }
            }
            if (ints == null || ints.Length != 4) return null;
            StringBuilder sb = new StringBuilder("ent");
            foreach (int i in ints) sb.Append(((long)i).ToString("x"));
            return sb.ToString();
        }

        private static string PascalCase(string path)
        {
            StringBuilder sb = new StringBuilder();
            foreach (string part in path.Split('_'))
                if (part.Length > 0) sb.Append(char.ToUpperInvariant(part[0])).Append(part.Substring(1));
            return sb.ToString();
        }

        private static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) ? v : null;
        }

        private static void WriteEntityCompound(MemoryStream ms, Dictionary<string, object> e)
        {
            List<KeyValuePair<string, object>> ordered = new List<KeyValuePair<string, object>>();
            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string, object> add = (k, v) => { if (v != null) { ordered.Add(new KeyValuePair<string, object>(k, v)); used.Add(k); } };

            JavaToConsole.MergeEntity(e);

            object id = Get(e, "id");
            string idStr = id == null ? "" : id.ToString().ToLowerInvariant();

            add("id", id);
            add("Pos", Get(e, "Pos"));
            add("Motion", Get(e, "Motion"));
            add("Rotation", Get(e, "Rotation"));
            object t;
            t = Get(e, "OnGround"); if (t != null) add("OnGround", (sbyte)Convert.ToInt32(t));
            t = Get(e, "Invulnerable"); if (t != null) add("Invulnerable", (sbyte)Convert.ToInt32(t));
            t = Get(e, "Air"); if (t != null) add("Air", Convert.ToInt16(t));
            t = Get(e, "Fire"); if (t != null) add("Fire", Convert.ToInt16(t));
            add("Dimension", CurrentDimension);
            t = Get(e, "PortalCooldown"); if (t != null) add("PortalCooldown", Convert.ToInt32(t));
            add("UUID", ConsoleUuid(e));
            used.Add("UUIDMost"); used.Add("UUIDLeast");

            // Java-only tags that have no console counterpart
            used.Add("fall_distance"); used.Add("FallDistance");

            if (idStr == "minecraft:painting")
            {
                // variant "minecraft:sunset" -> Motive "Sunset"; block_pos [x,y,z] -> TileX/TileY/TileZ
                object variant = Get(e, "variant") ?? Get(e, "Motive");
                if (variant != null)
                {
                    string vs = variant.ToString();
                    int colon = vs.IndexOf(':');
                    if (colon >= 0) vs = vs.Substring(colon + 1);
                    add("Motive", PascalCase(vs));
                }
                used.Add("variant"); used.Add("Motive");
                t = Get(e, "Facing") ?? Get(e, "facing"); if (t != null) add("Facing", (sbyte)Convert.ToInt32(t));
                used.Add("facing");

                int[] pos = Get(e, "block_pos") as int[];
                if (pos != null && pos.Length == 3)
                {
                    add("TileX", pos[0]); add("TileY", pos[1]); add("TileZ", pos[2]);
                }
                else
                {
                    t = Get(e, "TileX"); if (t != null) add("TileX", Convert.ToInt32(t));
                    t = Get(e, "TileY"); if (t != null) add("TileY", Convert.ToInt32(t));
                    t = Get(e, "TileZ"); if (t != null) add("TileZ", Convert.ToInt32(t));
                }
                used.Add("block_pos"); used.Add("TileX"); used.Add("TileY"); used.Add("TileZ");
            }

            foreach (var kv in e)
            {
                if (used.Contains(kv.Key) || Array.IndexOf(EntityLeadKeys, kv.Key) >= 0) continue;
                ordered.Add(kv);
            }

            foreach (var kv in ordered)
            {
                byte tagType = DetermineTagType(kv.Value);
                if (tagType == 0) continue;
                ms.WriteByte(tagType);
                WriteNbtString(ms, kv.Key);
                WriteTagValue(ms, tagType, kv.Value);
            }
            ms.WriteByte(0);
        }

        private static byte[] SerializeDeepList(Dictionary<string, object> node, string key)
        {
            object match = FindDeepKey(node, key);
            List<object> list = match as List<object>;
            if (list == null || list.Count == 0) return null;

            List<byte[]> serialized = new List<byte[]>();
            foreach (object entry in list)
            {
                try
                {
                    var compound = entry as Dictionary<string, object>;
                    if (compound == null) continue;
                    if (key == "Entities" && (IsBelowConsoleWorld(compound) || !JavaToConsole.PrepareEntity(compound))) continue;

                    using (MemoryStream entryStream = new MemoryStream())
                    {
                        if (key == "Entities") WriteEntityCompound(entryStream, compound);
                        else WriteCompoundPayload(entryStream, compound);
                        serialized.Add(entryStream.ToArray());
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[!] Skipping 1 broken list entry under tag '" + key + "': " + ex.Message);
                }
            }
            if (serialized.Count == 0) return null;

            using (MemoryStream ms = new MemoryStream())
            {
                ms.WriteByte(10);
                WriteInt32Raw(ms, serialized.Count);
                foreach (byte[] bytes in serialized) ms.Write(bytes, 0, bytes.Length);
                return ms.ToArray();
            }
        }

        private static object FindDeepKey(Dictionary<string, object> node, string key)
        {
            if (node.TryGetValue(key, out object v)) return v;
            foreach (object value in node.Values)
            {
                if (value is Dictionary<string, object> subNode)
                {
                    object res = FindDeepKey(subNode, key);
                    if (res != null) return res;
                }
            }
            return null;
        }

        private static void WriteCompoundPayload(MemoryStream ms, Dictionary<string, object> dict)
        {
            List<string> orderedKeys;
            bool isItem = dict.ContainsKey("id") && (dict.ContainsKey("Count") || dict.ContainsKey("Slot"));

            if (isItem)
            {
                orderedKeys = dict.Keys.OrderBy(k =>
                    k.Equals("Slot", StringComparison.OrdinalIgnoreCase) ? 0 :
                    k.Equals("id", StringComparison.OrdinalIgnoreCase) ? 1 :
                    k.Equals("Damage", StringComparison.OrdinalIgnoreCase) ? 2 :
                    k.Equals("Count", StringComparison.OrdinalIgnoreCase) ? 3 :
                    k.Equals("tag", StringComparison.OrdinalIgnoreCase) ? 4 : 5
                ).ThenBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            }
            else
            {
                orderedKeys = dict.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            }

            foreach (string key in orderedKeys)
            {
                // Prevent temporary layout markers from ending up in serialization output
                if (key == "_customType") continue;

                object val = dict[key];
                byte tagType = DetermineTagType(val);
                if (tagType == 0) continue;
                ms.WriteByte(tagType);
                WriteNbtString(ms, key);
                WriteTagValue(ms, tagType, val);
            }
            ms.WriteByte(0);
        }

        /// <summary>Java caves reach down to y -64; an entity standing there would be dropped into the void under the console world.</summary>
        private static bool IsBelowConsoleWorld(Dictionary<string, object> entity)
        {
            object pos;
            List<object> p = entity.TryGetValue("Pos", out pos) ? pos as List<object> : null;
            if (p == null || p.Count != 3 || p[1] == null) return false;
            try { return Convert.ToDouble(p[1]) < 0.0; } catch (Exception) { return false; }
        }

        private static byte DetermineTagType(object value)
        {
            if (value is sbyte || value is byte) return 1;
            if (value is short) return 2;
            if (value is int) return 3;
            if (value is long) return 4;
            if (value is float) return 5;
            if (value is double) return 6;
            if (value is byte[]) return 7;
            if (value is string) return 8;
            if (value is List<object>) return 9;
            if (value is Dictionary<string, object>) return 10;
            if (value is int[]) return 11;
            if (value is long[]) return 12;
            return 0;
        }

        private static void WriteTagValue(MemoryStream ms, byte tagType, object value)
        {
            switch (tagType)
            {
                case 1: ms.WriteByte((byte)Convert.ToSByte(value)); break;
                case 2: short sVal = Convert.ToInt16(value); ms.WriteByte((byte)((sVal >> 8) & 0xFF)); ms.WriteByte((byte)(sVal & 0xFF)); break;
                case 3: WriteInt32Raw(ms, Convert.ToInt32(value)); break;
                case 4: long lVal = Convert.ToInt64(value); for (int i = 7; i >= 0; i--) ms.WriteByte((byte)((lVal >> (i * 8)) & 0xFF)); break;
                case 5: byte[] fBytes = BitConverter.GetBytes(Convert.ToSingle(value)); if (BitConverter.IsLittleEndian) Array.Reverse(fBytes); ms.Write(fBytes, 0, 4); break;
                case 6: byte[] dBytes = BitConverter.GetBytes(Convert.ToDouble(value)); if (BitConverter.IsLittleEndian) Array.Reverse(dBytes); ms.Write(dBytes, 0, 8); break;
                case 7: byte[] bArr = (byte[])value; WriteInt32Raw(ms, bArr.Length); ms.Write(bArr, 0, bArr.Length); break;
                case 8: string cleanedString = CleanJsonTextComponent((string)value); WriteNbtString(ms, cleanedString); break;
                case 9:
                    List<object> list = (List<object>)value;
                    byte subType = list.Count > 0 ? DetermineTagType(list[0]) : (byte)0;
                    ms.WriteByte(subType); WriteInt32Raw(ms, list.Count);
                    foreach (object item in list) WriteTagValue(ms, subType, item);
                    break;
                case 10: WriteCompoundPayload(ms, (Dictionary<string, object>)value); break;
                case 11: int[] iArr = (int[])value; WriteInt32Raw(ms, iArr.Length); foreach (int val in iArr) WriteInt32Raw(ms, val); break;
                case 12: long[] lArr = (long[])value; WriteInt32Raw(ms, lArr.Length); foreach (long val in lArr) { for (int i = 7; i >= 0; i--) ms.WriteByte((byte)((val >> (i * 8)) & 0xFF)); } break;
            }
        }

        private static string CleanJsonTextComponent(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return input;
            string trimmed = input.Trim();
            if (trimmed.StartsWith("{") && trimmed.EndsWith("}") && trimmed.Contains("\"text\""))
            {
                int textKeyIdx = trimmed.IndexOf("\"text\"");
                int colonIdx = trimmed.IndexOf(':', textKeyIdx);
                if (colonIdx != -1)
                {
                    int startQuote = trimmed.IndexOf('"', colonIdx);
                    if (startQuote != -1)
                    {
                        int endQuote = trimmed.IndexOf('"', startQuote + 1);
                        if (endQuote != -1)
                        {
                            return trimmed.Substring(startQuote + 1, endQuote - startQuote - 1).Replace("\\\"", "\"").Replace("\\\\", "\\");
                        }
                    }
                }
            }
            return input;
        }

        private static void WriteNbtString(MemoryStream ms, string str)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(str);
            ms.WriteByte((byte)((bytes.Length >> 8) & 0xFF));
            ms.WriteByte((byte)(bytes.Length & 0xFF));
            ms.Write(bytes, 0, bytes.Length);
        }

        private static void WriteInt32Raw(MemoryStream ms, int value)
        {
            ms.WriteByte((byte)((value >> 24) & 0xFF));
            ms.WriteByte((byte)((value >> 16) & 0xFF));
            ms.WriteByte((byte)((value >> 8) & 0xFF));
            ms.WriteByte((byte)(value & 0xFF));
        }

    }
}
