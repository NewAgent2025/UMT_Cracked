using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace ConsoleNbtConverter
{
    /// <summary>
    /// Java world folder -> finished console save (savegame.dat / GAMEDATA / Wii U save) in one run.
    /// The chunks come from ConsoleConverter + AquaticChunkCompiler exactly as before; instead of being written
    /// to chunk_N.nbt files they go straight into region files, which go straight into the save.
    /// </summary>
    public static class JavaToConsoleSave
    {
        public class Options
        {
            public bool Extract = true;          // also write level.dat and the .mcr files to extracted_files\
            public string BaseSave;              // optional console save whose level.dat, players ... are kept
            public ConsolePlatform BasePlatform = ConsolePlatform.Xbox360;
            public string Ps3TitleId;

            // The level.dat values that may be chosen; everything else is taken over from the Java world as it is.
            public int[] Spawn;                  // x, y, z (null = the Java world's spawn)
            public int? GameType;                // 0 survival, 1 creative, 2 adventure
            public int? Difficulty;              // 0 peaceful .. 3 hard

            public bool Maps = true;             // data/map_N.dat
            public bool GameRules = true;        // requiredGameRules.grf
            public string GameRulesFile;         // a requiredGameRules.grf to put into the save instead of the built one
        }

        /// <summary>The console world of these three consoles is 54 x 54 chunks around 0,0: chunks -27 to 26.</summary>
        public const int WorldChunks = 54;

        public static readonly string[] RegionFiles = { "r.0.0.mca", "r.0.-1.mca", "r.-1.0.mca", "r.-1.-1.mca" };

        /// <summary>-1 Nether, 1 The End, 0 overworld, null for dimensions the console does not have.</summary>
        public static int? DimensionOf(string relativeRegionPath)
        {
            string p = relativeRegionPath.Replace('\\', '/').ToLowerInvariant().Trim('/');
            if (p == "region" || p.EndsWith("minecraft/overworld/region")) return 0;
            if (p == "dim-1/region" || p.EndsWith("minecraft/the_nether/region")) return -1;
            if (p == "dim1/region" || p.EndsWith("minecraft/the_end/region")) return 1;
            return null;
        }

        private class Pending
        {
            public int Index;
            public Dictionary<string, object> Chunk;
            public bool LightCalculated, BiomesConverted;
        }

        private class Dimension
        {
            public int Id;
            public string Folder;
            public List<string> Files = new List<string>();
            public int OtherRegions;                 // region files outside the area the console world covers
        }

        private static List<Dimension> FindDimensions(string world)
        {
            List<Dimension> result = new List<Dimension>();
            string root = world.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            List<string> dirs = Directory.GetDirectories(root, "region", SearchOption.AllDirectories).ToList();
            if (dirs.Count == 0 && Path.GetFileName(root).Equals("region", StringComparison.OrdinalIgnoreCase)) dirs.Add(root);

            foreach (string dir in dirs)
            {
                string rel = dir == root ? "region" : dir.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                int? id = DimensionOf(rel);
                if (id == null) continue;
                if (result.Any(d => d.Id == id.Value)) continue;                    // first folder of a dimension wins
                Dimension dim = new Dimension { Id = id.Value, Folder = dir };
                foreach (string name in RegionFiles)
                {
                    string file = Path.Combine(dir, name);
                    if (File.Exists(file) && new FileInfo(file).Length >= 8192) dim.Files.Add(file);
                }
                dim.OtherRegions = Directory.GetFiles(dir, "r.*.mca").Count(f => new FileInfo(f).Length >= 8192 && !RegionFiles.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase));
                if (dim.Files.Count > 0) result.Add(dim);
            }
            return result.OrderBy(d => d.Id == 0 ? 0 : d.Id == -1 ? 1 : 2).ToList();
        }

        public static bool Convert(string javaWorld, ConsolePlatform platform, string outputFolder, Options options = null)
        {
            options = options ?? new Options();
            JavaToConsole.ClearLosslessPending();
            Stopwatch watch = Stopwatch.StartNew();
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string dbPath = Path.Combine(baseDir, "BlocksV2.json");
            string templatePath = Path.Combine(baseDir, "Console_TEMP.nbt");

            if (!File.Exists(dbPath) || !File.Exists(templatePath))
            {
                Console.WriteLine("[!] BlocksV2.json and Console_TEMP.nbt must be next to the program.");
                return false;
            }
            javaWorld = (javaWorld ?? "").Trim().Trim('"');
            if (!Directory.Exists(javaWorld))
            {
                Console.WriteLine("[!] The Java world folder does not exist: " + javaWorld);
                return false;
            }

            List<Dimension> dimensions = FindDimensions(javaWorld);
            if (dimensions.Count == 0)
            {
                Console.WriteLine("[!] No r.0.0 / r.0.-1 / r.-1.0 / r.-1.-1 region files found under " + javaWorld);
                Console.WriteLine("    (the console world is the area around x 0, z 0 of the Java world)");
                return false;
            }

            MappingEngine.LoadDatabase(dbPath);

            // base save: everything except the region files is kept from it
            ConsoleSave save;
            if (!string.IsNullOrWhiteSpace(options.BaseSave))
            {
                save = ConsoleSave.Load(options.BaseSave, options.BasePlatform, Console.WriteLine);
                save.Files.RemoveAll(f => f.Name.EndsWith(".mcr", StringComparison.OrdinalIgnoreCase));
                Console.WriteLine("[Save] Using level.dat and the other files of the base save; its region files are replaced.");
            }
            else
            {
                save = new ConsoleSave { OldestVersion = AquaticChunkCompiler.CHUNK_VERSION, LatestVersion = AquaticChunkCompiler.CHUNK_VERSION, VersionKnown = true };
            }

            uint now = (uint)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            int totalChunks = 0, outside = 0, overworldYOffset = 0;
            TextWriter console = Console.Out;

            foreach (Dimension dim in dimensions)
            {
                string label = dim.Id == 0 ? "Overworld" : dim.Id == -1 ? "Nether" : "The End";
                Console.WriteLine("[" + label + "] " + dim.Files.Count + " region file(s)");

                ConsoleConverter.CurrentDimension = dim.Id;
                ConsoleConverter.PrepareLighting(dim.Files, templatePath);
                if (dim.Id == 0) overworldYOffset = ConsoleConverter.WorldYOffset;

                foreach (string mca in dim.Files)
                {
                    // The chunk conversion itself runs one chunk at a time (it shares its tables); compiling the
                    // finished chunk, RLE and the platform compression run on all cores, a batch at a time.
                    List<RegionChunk> chunks = new List<RegionChunk>();
                    List<Pending> batch = new List<Pending>();
                    List<string> problems = new List<string>();
                    Action flush = () =>
                    {
                        RegionChunk[] done = new RegionChunk[batch.Count];
                        Parallel.For(0, batch.Count, i =>
                        {
                            try
                            {
                                Pending p = batch[i];
                                byte[] raw = AquaticChunkCompiler.CompileNbtToRaw(p.Chunk, p.LightCalculated, p.BiomesConverted);
                                done[i] = new RegionChunk { Index = p.Index, Rle = true, NewSave = true, DecSize = raw.Length, Stream = ConsoleRle.Encode(raw), Timestamp = now };
                            }
                            catch (Exception ex) { lock (problems) problems.Add("chunk " + batch[i].Index + ": " + ex.Message); }
                        });
                        chunks.AddRange(done.Where(c => c != null));
                        batch.Clear();
                    };

                    int limit = WorldChunks / 2;
                    ConsoleConverter.CurrentDimension = dim.Id;
                    ConsoleConverter.ProcessMca(mca, templatePath, (x, z, chunk, lightCalculated, biomesConverted) =>
                    {
                        batch.Add(new Pending { Index = AquaticChunkCompiler.ChunkNumber(x, z), Chunk = chunk, LightCalculated = lightCalculated, BiomesConverted = biomesConverted });
                        if (dim.Id == 0 && (x < -limit || x >= limit || z < -limit || z >= limit)) outside++;
                        if (batch.Count >= 48) flush();
                    });
                    flush();
                    if (chunks.Count == 0) continue;

                    string[] parts = Path.GetFileNameWithoutExtension(mca).Split('.');
                    string name = ConsoleRegion.MakeName(dim.Id, int.Parse(parts[1]), int.Parse(parts[2]));
                    save.Put(name, ConsoleRegion.Write(chunks, platform, problems.Add), (long)now * 1000);
                    foreach (string p in problems) Console.WriteLine("  [!] " + name + ": " + p);
                    totalChunks += chunks.Count;
                }
            }
            Console.SetOut(console);

            if (totalChunks == 0)
            {
                Console.WriteLine("[!] No chunk could be converted.");
                return false;
            }

            // The region files above were built on the 32-chunk grid (one console region per Java region). The
            // 4th generation (Xbox One) uses 16-chunk "tiny" regions, so regroup the chunks onto that grid.
            if (ConsoleRegion.RegionScale(platform) != 32)
            {
                List<string> retileWarn = new List<string>();
                List<PlacedChunk> placed = ConsoleRegion.ReadPlacedChunks(save, platform, 32, retileWarn.Add);
                int rr = ConsoleRegion.WritePlacedChunks(save, placed, platform, ConsoleRegion.RegionScale(platform), (long)now * 1000, retileWarn.Add);
                Console.WriteLine("[Save] re-tiled " + placed.Count + " chunk(s) onto " + ConsoleRegion.RegionScale(platform) + "-chunk regions for " + Platforms.Name(platform) + " (" + rr + " region file(s)).");
            }

            if (save.Find("level.dat") == null)
                save.Put("level.dat", BuildLevelDat(javaWorld, overworldYOffset, options), (long)now * 1000);
            if (options.GameRules)
            {
                // A world that came from a console carries its requiredGameRules.grf back on hidden signs (and as a
                // plain file next to it). When the user did not hand one in with --grf, restore it from there so the
                // original game rules are put back exactly, for whichever console this is converted to now.
                bool restored = false;
                if (string.IsNullOrWhiteSpace(options.GameRulesFile) && save.Find(GameRulesFile.FileName) == null)
                {
                    byte[] body = GrfSigns.ReadFromWorld(javaWorld);
                    if (body != null)
                    {
                        GameRulesFile.AddFromBody(save, platform, body, (long)now * 1000, Console.WriteLine);
                        restored = save.Find(GameRulesFile.FileName) != null;
                        if (restored) Console.WriteLine("[Save] " + GameRulesFile.FileName + " restored from the world's hidden signs (the original console game rules).");
                    }
                    if (!restored)
                    {
                        string sidecar = Path.Combine(javaWorld, GameRulesFile.FileName);
                        if (File.Exists(sidecar))
                        {
                            byte[] converted = GameRulesFile.Convert(File.ReadAllBytes(sidecar), platform);
                            if (converted != null) { save.Put(GameRulesFile.FileName, converted, (long)now * 1000); restored = true; Console.WriteLine("[Save] " + GameRulesFile.FileName + " restored from the copy next to the world."); }
                        }
                    }
                }
                if (!restored) GameRulesFile.AddTo(save, platform, options.GameRulesFile, (long)now * 1000, Console.WriteLine);
            }
            int maps = options.Maps ? MapFiles.JavaToConsole(javaWorld, save, (long)now * 1000, Console.WriteLine) : 0;
            Console.WriteLine("[Save] level.dat" + (save.Find(GameRulesFile.FileName) != null ? ", " + GameRulesFile.FileName : "") + (maps > 0 ? ", " + maps + " map(s)" : "") + " added.");
            // level.dat first: that is where the game writes it
            SaveEntry level = save.Find("level.dat");
            save.Files.Remove(level);
            save.Files.Insert(0, level);

            if (string.IsNullOrWhiteSpace(save.WorldName)) save.WorldName = save.DisplayName();

            // Lossless store: items the console cannot hold are written next to the save (and kept for the
            // reverse trip). Existing entries are never overwritten.
            var lost = JavaToConsole.TakeLosslessPending();
            if (lost != null && lost.Count > 0)
            {
                try
                {
                    byte[] body = LosslessStore.SerializeEntries(lost);
                    if (body != null)
                    {
                        string side = Path.Combine(outputFolder, LosslessStore.SidecarFileName);
                        // Merge with any pre-existing sidecar so we never overwrite older preserved data.
                        if (File.Exists(side))
                        {
                            try
                            {
                                var existing = LosslessStore.DeserializeEntries(File.ReadAllBytes(side));
                                lost = LosslessStore.MergeNeverOverwrite(existing, lost);
                                body = LosslessStore.SerializeEntries(lost);
                            }
                            catch (Exception) { }
                        }
                        if (body != null)
                        {
                            File.WriteAllBytes(side, body);
                            Console.WriteLine("[Lossless] " + lost.Count + " item(s)/block(s) the console cannot hold were preserved in " + LosslessStore.SidecarFileName + " (never overwrites existing entries).");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[!] Lossless store could not be written: " + ex.Message);
                }
            }

            WriteReports(outputFolder);
            List<string> written = save.Write(outputFolder, platform, options.Extract, options.Ps3TitleId, Console.WriteLine);

            Console.WriteLine("[Convert] " + totalChunks + " chunk(s) converted for " + Platforms.Name(platform) + " in " + (watch.ElapsedMilliseconds / 1000.0).ToString("0.0") + " s.");
            int ignoredRegions = dimensions.Sum(d => d.OtherRegions);
            if (ignoredRegions > 0)
                Console.WriteLine("[Note] " + ignoredRegions + " Java region file(s) further out than x / z -512 to 511 were not converted: the console world is the area around x 0, z 0.");
            if (outside > 0)
                Console.WriteLine("[Note] " + outside + " overworld chunk(s) lie outside the 864 x 864 block console world (x / z -432 to 431); the console cannot reach them.");
            Program.PrintOutput(platform, written);
            return true;
        }

        private static void WriteReports(string outputFolder)
        {
            Dictionary<string, int> unmapped = ConsoleConverter.GetTotalUnmappedBlocks();
            Dictionary<string, int> pots = ConsoleConverter.GetUnknownPots();
            if (unmapped.Count == 0 && pots.Count == 0) return;

            List<string> lines = new List<string>();
            if (unmapped.Count > 0)
            {
                lines.Add("Blocks found in the Java world that have no row in BlocksV2.json (written as air; a waterlogged one leaves its water):");
                lines.AddRange(unmapped.Keys.OrderBy(k => k, StringComparer.Ordinal));
            }
            if (pots.Count > 0)
            {
                if (lines.Count > 0) lines.Add("");
                lines.Add("Potted plants without a console equivalent (written as empty flower pots):");
                lines.AddRange(pots.Keys.OrderBy(k => k, StringComparer.Ordinal));
            }
            Directory.CreateDirectory(outputFolder);
            string path = Path.Combine(outputFolder, "UnmappedBlocks.txt");
            File.WriteAllLines(path, lines.ToArray());
            Console.WriteLine("[Blocks] " + unmapped.Count + " block type(s) without a console equivalent are listed in " + path);
        }

        // ------------------------------------------------------------------
        //  level.dat
        // ------------------------------------------------------------------

        private static Dictionary<string, object> ReadJavaLevel(string world)
        {
            try
            {
                string path = Path.Combine(world, "level.dat");
                if (!File.Exists(path)) return null;
                Dictionary<string, object> root = NbtWriter.ReadFile(File.ReadAllBytes(path));
                return N.Comp(root, "Data") ?? root;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[!] The Java level.dat could not be read (" + ex.Message + "); default world settings are used.");
                return null;
            }
        }

        /// <summary>Console level.dat (plain NBT, root "" > Data) from the Java world's settings.</summary>
        public static byte[] BuildLevelDat(string javaWorld, int yOffset, Options options = null)
        {
            options = options ?? new Options();
            Dictionary<string, object> j = ReadJavaLevel(javaWorld);

            string name = N.Str(j, "LevelName");
            if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileName(javaWorld.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name)) name = "World";

            // Java 1.16+ moved seed, generator and "generate structures" into WorldGenSettings
            Dictionary<string, object> gen = N.Comp(j, "WorldGenSettings");
            // Seed removed (see also JavaAnvil / the requiredGameRules.grf MapOptions, which read this value): the
            // console world is a finite, pre-generated set of chunks, so it never needs the seed, and leaving it out
            // keeps the game from ever touching the seed. The world only loads the chunks that were converted.
            long seed = 0L;
            int mapFeatures = N.Has(j, "MapFeatures") ? N.Int(j, "MapFeatures", 1) : N.Int(gen, "generate_features", 1);

            string generatorName = N.Str(j, "generatorName");
            if (string.IsNullOrEmpty(generatorName))
            {
                Dictionary<string, object> generator = N.Comp(N.Comp(N.Comp(gen, "dimensions"), "minecraft:overworld"), "generator");
                string type = (N.Str(generator, "type") ?? "").ToLowerInvariant();
                string settings = (N.Str(generator, "settings") ?? "").ToLowerInvariant();
                generatorName = type.EndsWith("flat") ? "flat" : settings.EndsWith("amplified") ? "amplified" : settings.EndsWith("large_biomes") ? "largeBiomes" : "default";
            }
            bool flat = generatorName.Equals("flat", StringComparison.OrdinalIgnoreCase);
            int generatorVersion = N.Has(j, "generatorVersion") ? N.Int(j, "generatorVersion", 0) : (flat ? 0 : 1);

            // --- the three values that may be chosen: spawn, game mode, difficulty ---
            // spawn: the Java owner's own player position wins (so everyone on the console spawns exactly where the
            // player who made the world was standing), then SpawnX/Y/Z, then the 1.21.5+ "spawn" { pos: [x, y, z] }.
            Dictionary<string, object> player = N.Comp(j, "Player");
            int sx = N.Int(j, "SpawnX", 0), sy = N.Int(j, "SpawnY", 64), sz = N.Int(j, "SpawnZ", 0);
            int[] pos = N.Get(N.Comp(j, "spawn"), "pos") as int[];
            if (pos != null && pos.Length == 3) { sx = pos[0]; sy = pos[1]; sz = pos[2]; }
            double[] ownerPos = ReadDoubles(player, "Pos", 3);
            if (ownerPos != null) { sx = (int)Math.Floor(ownerPos[0]); sy = (int)Math.Floor(ownerPos[1]); sz = (int)Math.Floor(ownerPos[2]); }
            sy += yOffset;
            if (options.Spawn != null && options.Spawn.Length == 3) { sx = options.Spawn[0]; sy = options.Spawn[1]; sz = options.Spawn[2]; }
            int edge = WorldChunks / 2 * 16 - 16;
            if (sx < -edge || sx > edge || sz < -edge || sz > edge) { sx = 0; sz = 0; }       // must be inside the console world
            if (sy < 1 || sy > 250) sy = 64;

            int gameType = options.GameType ?? N.Int(j, "GameType", 0);
            if (gameType < 0 || gameType > 2) gameType = gameType == 3 ? 1 : 0;              // spectator -> creative
            int difficulty = options.Difficulty ?? N.Int(j, "Difficulty", 2);
            if (difficulty < 0 || difficulty > 3) difficulty = 2;

            // --- everything below is the Java world's own value ---
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["Time"] = N.Long(j, "Time", 0);
            d["LastPlayed"] = 0L;                                                // always 0 after a conversion
            d["LevelName"] = name;
            d["RandomSeed"] = seed;
            d["SizeOnDisk"] = N.Long(j, "SizeOnDisk", 0);
            d["SpawnX"] = sx; d["SpawnY"] = sy; d["SpawnZ"] = sz;
            d["rainTime"] = N.Int(j, "rainTime", 0);
            d["raining"] = (sbyte)N.Int(j, "raining", 0);
            d["thunderTime"] = N.Int(j, "thunderTime", 0);
            d["thundering"] = (sbyte)N.Int(j, "thundering", 0);
            d["version"] = N.Int(j, "version", 19133) - 1;                       // one below Java's: 19133 -> 19132
            d["GameType"] = gameType;
            d["MapFeatures"] = (sbyte)mapFeatures;
            d["newSeaLevel"] = (sbyte)1;
            d["spawnBonusChest"] = (sbyte)0;
            d["hasBeenInCreative"] = (sbyte)(gameType == 1 ? 1 : 0);
            d["generatorName"] = generatorName;
            d["generatorVersion"] = generatorVersion;
            d["hasStronghold"] = (sbyte)0;
            d["StrongholdX"] = 0; d["StrongholdY"] = 0; d["StrongholdZ"] = 0;
            d["hardcore"] = (sbyte)N.Int(j, "hardcore", 0);
            d["hasStrongholdEndPortal"] = (sbyte)0;
            d["StrongholdEndPortalX"] = 0; d["StrongholdEndPortalZ"] = 0;
            d["allowCommands"] = (sbyte)N.Int(j, "allowCommands", 0);
            d["initialized"] = (sbyte)N.Int(j, "initialized", 1);
            d["XZSize"] = WorldChunks;
            d["HellScale"] = 3;
            d["DayTime"] = N.Long(j, "DayTime", N.Long(j, "Time", 0));
            d["Difficulty"] = (sbyte)difficulty;
            d["clearWeatherTime"] = N.Int(j, "clearWeatherTime", 0);
            d["DifficultyLocked"] = (sbyte)N.Int(j, "DifficultyLocked", 0);
            d["BiomeCentreXChunk"] = 0; d["BiomeCentreZChunk"] = 0;
            d["BiomeScale"] = 0;
            d["ModernEnd"] = (sbyte)1;
            d["DataVersion"] = 1024;

            // The Java world owner's player: position, look, survival stats (Health, foodLevel, XP ...) and the whole
            // inventory are carried onto the console's level.dat player. The console stores its player 1 inside
            // level.dat, so copying it here means the person loading the save starts exactly as the Java owner was.
            if (player != null)
            {
                Dictionary<string, object> cp = BuildConsolePlayer(player, yOffset, gameType, N.Int(j, "DataVersion", 0), sx, sy, sz);
                if (cp != null) d["Player"] = cp;
            }

            Dictionary<string, object> root = new Dictionary<string, object>();
            root["Data"] = d;
            return NbtWriter.Write("", root);
        }

        // ------------------------------------------------------------------
        //  Player: Java level.dat "Player" -> console level.dat "Player"
        // ------------------------------------------------------------------

        /// <summary>Reads a Java list of 'count' numbers as doubles, or null.</summary>
        private static double[] ReadDoubles(Dictionary<string, object> d, string key, int count)
        {
            List<object> l = N.Get(d, key) as List<object>;
            if (l == null || l.Count != count) return null;
            double[] r = new double[count];
            for (int i = 0; i < count; i++)
            {
                if (!N.IsNumber(l[i])) return null;
                try { r[i] = System.Convert.ToDouble(l[i]); } catch (Exception) { return null; }
                if (double.IsNaN(r[i]) || double.IsInfinity(r[i])) return null;      // a NaN position would crash the console
            }
            return r;
        }

        private static List<object> DoubleList(double a, double b, double c)
        {
            return new List<object> { a, b, c };
        }

        private static List<object> FloatList(Dictionary<string, object> d, string key, int count)
        {
            List<object> l = N.Get(d, key) as List<object>;
            List<object> r = new List<object>();
            for (int i = 0; i < count; i++)
            {
                float f = 0f;
                if (l != null && i < l.Count && N.IsNumber(l[i])) { try { f = System.Convert.ToSingle(l[i]); } catch (Exception) { f = 0f; } }
                if (float.IsNaN(f) || float.IsInfinity(f)) f = 0f;
                r.Add(f);
            }
            return r;
        }

        private static float Flt(Dictionary<string, object> d, string key, float def)
        {
            object v = N.Get(d, key);
            if (!N.IsNumber(v)) return def;
            try { float f = System.Convert.ToSingle(v); return float.IsNaN(f) || float.IsInfinity(f) ? def : f; } catch (Exception) { return def; }
        }

        /// <summary>
        /// Builds the console player compound from the Java owner's player. Only the fields the console reads are
        /// written, each with a safe default, and every item goes through the normal item converter so nothing the
        /// console cannot read ends up in the inventory.
        /// </summary>
        private static Dictionary<string, object> BuildConsolePlayer(Dictionary<string, object> jp, int yOffset, int gameType, int dataVersion, int sx, int sy, int sz)
        {
            try
            {
                Dictionary<string, object> p = new Dictionary<string, object>();

                double[] pos = ReadDoubles(jp, "Pos", 3);
                p["Pos"] = pos != null ? DoubleList(pos[0], pos[1] + yOffset, pos[2]) : DoubleList(sx + 0.5, sy, sz + 0.5);
                p["Rotation"] = FloatList(jp, "Rotation", 2);
                double[] motion = ReadDoubles(jp, "Motion", 3);
                p["Motion"] = motion != null ? DoubleList(motion[0], motion[1], motion[2]) : DoubleList(0, 0, 0);
                p["FallDistance"] = Flt(jp, "FallDistance", 0f);
                p["OnGround"] = (sbyte)(N.Int(jp, "OnGround", 1) != 0 ? 1 : 0);
                p["Dimension"] = 0;

                float health = Flt(jp, "Health", 20f);
                if (health < 0f) health = 0f;
                p["Health"] = health;
                p["HurtTime"] = (short)Math.Max(0, N.Int(jp, "HurtTime", 0));
                p["DeathTime"] = (short)Math.Max(0, N.Int(jp, "DeathTime", 0));
                p["AbsorptionAmount"] = Flt(jp, "AbsorptionAmount", 0f);
                p["Air"] = (short)N.Int(jp, "Air", 300);
                p["Fire"] = (short)N.Int(jp, "Fire", -20);
                p["Invulnerable"] = (sbyte)(N.Int(jp, "Invulnerable", 0) != 0 ? 1 : 0);

                // the stats the request asks for by name
                p["foodLevel"] = N.Int(jp, "foodLevel", 20);
                p["foodSaturationLevel"] = Flt(jp, "foodSaturationLevel", 5f);
                p["foodExhaustionLevel"] = Flt(jp, "foodExhaustionLevel", 0f);
                p["foodTickTimer"] = N.Int(jp, "foodTickTimer", 0);

                p["XpLevel"] = N.Int(jp, "XpLevel", 0);
                p["XpP"] = Flt(jp, "XpP", 0f);
                p["XpTotal"] = N.Int(jp, "XpTotal", 0);
                p["XpSeed"] = N.Int(jp, "XpSeed", 0);
                p["Score"] = N.Int(jp, "Score", 0);
                p["SelectedItemSlot"] = Math.Max(0, Math.Min(8, N.Int(jp, "SelectedItemSlot", 0)));
                p["SleepTimer"] = (short)Math.Max(0, N.Int(jp, "SleepTimer", 0));
                p["playerGameType"] = gameType;

                // abilities: built from the game mode so nothing odd carries over
                Dictionary<string, object> ab = new Dictionary<string, object>();
                bool creative = gameType == 1;
                ab["invulnerable"] = (sbyte)(creative ? 1 : 0);
                ab["mayfly"] = (sbyte)(creative ? 1 : 0);
                ab["flying"] = (sbyte)0;
                ab["instabuild"] = (sbyte)(creative ? 1 : 0);
                ab["mayBuild"] = (sbyte)(gameType == 2 ? 0 : 1);
                ab["walkSpeed"] = 0.1f;
                ab["flySpeed"] = 0.05f;
                p["abilities"] = ab;

                // inventory and ender chest, every stack through the item converter
                bool prevRules = MappingEngine.ItemRulesEnabled;
                MappingEngine.ItemRulesEnabled = dataVersion >= 1451;        // 1.13+ items use names the console does not; older ones already match
                try
                {
                    p["Inventory"] = ConvertInventory(N.Get(jp, "Inventory") as List<object>, true);
                    List<object> ender = ConvertInventory(N.Get(jp, "EnderItems") as List<object>, false);
                    if (ender.Count > 0) p["EnderItems"] = ender;
                }
                finally { MappingEngine.ItemRulesEnabled = prevRules; }

                return p;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[!] The Java player could not be carried over (" + ex.Message + "); the console world uses a default player.");
                return null;
            }
        }

        /// <summary>Converts a Java inventory list to console items; keeps the main inventory (0-35) and armor (100-103), drops what the console has no slot for (e.g. the off hand, -106).</summary>
        private static List<object> ConvertInventory(List<object> items, bool allowArmor)
        {
            List<object> result = new List<object>();
            if (items == null) return result;
            foreach (object o in items)
            {
                Dictionary<string, object> item = o as Dictionary<string, object>;
                if (item == null) continue;
                Dictionary<string, object> c = null;
                try { c = JavaToConsole.ConvertItem(item, true); } catch (Exception) { c = null; }
                if (c == null) continue;
                int slot = N.Int(c, "Slot", 0);
                bool ok = allowArmor ? ((slot >= 0 && slot <= 35) || (slot >= 100 && slot <= 103)) : (slot >= 0 && slot <= 26);
                if (!ok) continue;
                result.Add(c);
            }
            return result;
        }
    }
}
