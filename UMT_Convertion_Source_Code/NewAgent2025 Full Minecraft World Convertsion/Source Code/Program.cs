using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ConsoleNbtConverter
{
    class Program
    {
        static int Main(string[] args)
        {
            Console.WriteLine("=== Minecraft World Converter: Java <-> Xbox 360 / PS3 / Wii U / Xbox One ===");
            try
            {
                if (args.Length > 0) return RunCommand(args);
                int result = RunMenu();
                Pause();
                return result;
            }
            catch (Exception ex)
            {
                Exception e = ex;
                while (e is AggregateException && e.InnerException != null) e = e.InnerException;
                Console.WriteLine();
                Console.WriteLine("[!] " + e.Message);
                if (args.Length == 0) Pause();
                return 1;
            }
        }

        static void Pause()
        {
            try
            {
                if (Console.IsInputRedirected) return;
                Console.WriteLine();
                Console.Write("Press Enter to close...");
                Console.ReadLine();
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------
        //  Menu
        // ------------------------------------------------------------------

        static string Ask(string prompt)
        {
            Console.Write(prompt);
            string line = Console.ReadLine();
            return (line ?? "").Trim().Trim('"').Trim();
        }

        static ConsolePlatform AskPlatform(string title, ConsolePlatform? exclude = null)
        {
            while (true)
            {
                Console.WriteLine();
                Console.WriteLine(title);
                foreach (ConsolePlatform p in new[] { ConsolePlatform.Xbox360, ConsolePlatform.PS3, ConsolePlatform.WiiU, ConsolePlatform.XboxOne })
                    if (p != exclude) Console.WriteLine("  " + (int)p + ") " + Platforms.Name(p));
                ConsolePlatform chosen;
                if (Platforms.TryParse(Ask("Choose: "), out chosen) && chosen != exclude) return chosen;
                Console.WriteLine("[!] Please type one of the numbers shown.");
            }
        }

        static string AskExisting(string prompt, bool folderOnly)
        {
            while (true)
            {
                string path = Ask(prompt);
                if (path.Length > 0 && (Directory.Exists(path) || (!folderOnly && File.Exists(path)))) return path;
                Console.WriteLine("[!] Not found: " + path);
            }
        }

        static string AskOutput(string prompt, string defaultFolder)
        {
            string path = Ask(prompt + " (Enter = " + defaultFolder + "): ");
            return path.Length == 0 ? defaultFolder : path;
        }

        static string DefaultOutput(string input, string suffix)
        {
            string full = Path.GetFullPath(input).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(full) ?? full;
            string name = Path.GetFileName(full);
            if (File.Exists(full)) { name = Path.GetFileName(parent); parent = Path.GetDirectoryName(parent) ?? parent; }
            if (string.IsNullOrEmpty(name)) name = "World";
            return Path.Combine(parent, name + "_" + suffix);
        }

        static int RunMenu()
        {
            Console.WriteLine();
            Console.WriteLine("  1) Java To Console");
            Console.WriteLine("  2) Console To Java");
            Console.WriteLine("  3) Console To Console");
            string choice = Ask("Choose [1-3]: ");

            if (choice == "1")
            {
                Console.WriteLine();
                string world = AskExisting("Java world folder: ", true);
                ConsolePlatform to = AskPlatform("Platform output:");
                string output = AskOutput("Output folder", DefaultOutput(world, Platforms.Tag(to)));
                var o = new JavaToConsoleSave.Options();
                Console.WriteLine();
                Console.WriteLine("Spawn point, game mode and difficulty are taken from the Java world.");
                string change = Ask("Change them? (y = yes, Enter = no): ").ToLowerInvariant();
                if (change == "y" || change == "yes")
                {
                    while (true)
                    {
                        string text = Ask("  Spawn X Y Z (Enter = keep): ");
                        if (text.Length == 0) break;
                        try { o.Spawn = ParseSpawn(text.Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)); break; }
                        catch (ArgumentException ex) { Console.WriteLine("  [!] " + ex.Message); }
                    }
                    while (true)
                    {
                        string text = Ask("  Game mode: 0 survival, 1 creative, 2 adventure (Enter = keep): ");
                        if (text.Length == 0) break;
                        try { o.GameType = ParseChoice(text, GameModes, "game mode"); break; }
                        catch (ArgumentException ex) { Console.WriteLine("  [!] " + ex.Message); }
                    }
                    while (true)
                    {
                        string text = Ask("  Difficulty: 0 peaceful, 1 easy, 2 normal, 3 hard (Enter = keep): ");
                        if (text.Length == 0) break;
                        try { o.Difficulty = ParseChoice(text, Difficulties, "difficulty"); break; }
                        catch (ArgumentException ex) { Console.WriteLine("  [!] " + ex.Message); }
                    }
                }
                Console.WriteLine();
                return JavaToConsoleSave.Convert(world, to, output, o) ? 0 : 1;
            }
            if (choice == "2")
            {
                ConsolePlatform from = AskPlatform("Platform input:");
                Console.WriteLine();
                string save = AskExisting("Console world (savegame.dat / GAMEDATA / Wii U save / Xbox One .mcs, or the folder that holds it): ", false);
                string output = AskOutput("Java world output folder", DefaultOutput(save, "Java"));
                Console.WriteLine();
                Console.WriteLine("Java version:");
                Console.WriteLine("  1) Old - block IDs   (Java 1.12.2 format, opens in 1.12.2 and every newer version)");
                Console.WriteLine("  2) New - block names (Java 1.16.5 format, opens in 1.16.5 and every newer version)");
                string v;
                do { v = Ask("Choose: ").ToLowerInvariant(); } while (v != "1" && v != "2" && v != "old" && v != "new");
                Console.WriteLine();
                return ConsoleToJava.Convert(save, from, output, v == "2" || v == "new") ? 0 : 1;
            }
            if (choice == "3")
            {
                ConsolePlatform from = AskPlatform("Platform input:");
                Console.WriteLine();
                string save = AskExisting("Console world (savegame.dat / GAMEDATA / Wii U save / Xbox One .mcs, or the folder that holds it): ", false);
                ConsolePlatform to = AskPlatform("Platform output:", from);
                string output = AskOutput("Output folder", DefaultOutput(save, Platforms.Tag(to)));
                Console.WriteLine();
                return ConsoleToConsole.Convert(save, from, to, output) ? 0 : 1;
            }

            Console.WriteLine("[!] Unknown choice.");
            return 1;
        }

        // ------------------------------------------------------------------
        //  Command line
        // ------------------------------------------------------------------

        static void Usage()
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  (no arguments)                                       menu");
            Console.WriteLine("  j2c <javaWorld> <xbox360|ps3|wiiu|xboxone> <outFolder>   Java -> console save");
            Console.WriteLine("        [--base <consoleSave>] [--base-platform <p>]   keep level.dat / players of an existing console save");
            Console.WriteLine("        [--spawn <x> <y> <z>] [--gametype <0-2|survival|creative|adventure>] [--difficulty <0-3|peaceful|easy|normal|hard>]");
            Console.WriteLine("        [--grf <requiredGameRules.grf>] [--no-grf] [--no-maps]");
            Console.WriteLine("  c2j <xbox360|ps3|wiiu|xboxone> <consoleSave> <outFolder> <old|new>   console -> Java world");
            Console.WriteLine("  c2c <from> <consoleSave> <to> <outFolder>            console -> console");
            Console.WriteLine("  Options for j2c / c2c: --no-extract (do not also write extracted_files), --ps3-id <TITLEID>");
            Console.WriteLine("  inspect <platform> <consoleSave> [<region.mcr> <chunkX> <chunkZ>]   show what is inside a save");
            Console.WriteLine("  Single steps: convert <javaWorld> <outFolder> | compile <nbtFolder> <outFolder> | decompile <chunkFolder> <outFolder> | selftest");
        }

        static string Option(List<string> args, string name)
        {
            int i = args.FindIndex(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (i < 0 || i + 1 >= args.Count) return null;
            string value = args[i + 1];
            args.RemoveRange(i, 2);
            return value;
        }

        static bool Flag(List<string> args, string name)
        {
            int i = args.FindIndex(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (i < 0) return false;
            args.RemoveAt(i);
            return true;
        }

        static readonly string[] GameModes = { "survival", "creative", "adventure" };
        static readonly string[] Difficulties = { "peaceful", "easy", "normal", "hard" };

        /// <summary>A number or one of the names: "1" / "creative".</summary>
        static int ParseChoice(string text, string[] names, string what)
        {
            text = (text ?? "").Trim().ToLowerInvariant();
            int n;
            if (int.TryParse(text, out n) && n >= 0 && n < names.Length) return n;
            n = Array.IndexOf(names, text);
            if (n >= 0) return n;
            throw new ArgumentException("Unknown " + what + " '" + text + "' (use " + string.Join(", ", names.Select((x, i) => i + " " + x)) + ").");
        }

        static int[] ParseSpawn(IList<string> parts)
        {
            int x, y, z;
            if (parts.Count != 3 || !int.TryParse(parts[0], out x) || !int.TryParse(parts[1], out y) || !int.TryParse(parts[2], out z))
                throw new ArgumentException("The spawn point is three whole numbers: X Y Z.");
            return new[] { x, y, z };
        }

        /// <summary>--name a b c</summary>
        static string[] Option3(List<string> args, string name)
        {
            int i = args.FindIndex(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (i < 0) return null;
            if (i + 3 >= args.Count) throw new ArgumentException(name + " needs three values.");
            string[] values = { args[i + 1], args[i + 2], args[i + 3] };
            args.RemoveRange(i, 4);
            return values;
        }

        static ConsolePlatform NeedPlatform(string text)
        {
            ConsolePlatform p;
            if (!Platforms.TryParse(text, out p)) throw new ArgumentException("Unknown platform '" + text + "' (use xbox360, ps3, wiiu or xboxone).");
            return p;
        }

        static int RunCommand(string[] argv)
        {
            List<string> args = argv.ToList();
            string command = args[0].ToLowerInvariant();
            args.RemoveAt(0);

            bool noExtract = Flag(args, "--no-extract");
            string ps3Id = Option(args, "--ps3-id");
            string baseSave = Option(args, "--base");
            string basePlatform = Option(args, "--base-platform");
            string[] spawn = Option3(args, "--spawn");
            string gameType = Option(args, "--gametype");
            string difficulty = Option(args, "--difficulty");
            string grfFile = Option(args, "--grf");
            bool noGrf = Flag(args, "--no-grf");
            bool noMaps = Flag(args, "--no-maps");

            switch (command)
            {
                case "j2c":
                    if (args.Count < 3) break;
                    {
                        ConsolePlatform to = NeedPlatform(args[1]);
                        var o = new JavaToConsoleSave.Options { Extract = !noExtract, Ps3TitleId = ps3Id, BaseSave = baseSave, BasePlatform = basePlatform != null ? NeedPlatform(basePlatform) : to };
                        if (spawn != null) o.Spawn = ParseSpawn(spawn);
                        if (gameType != null) o.GameType = ParseChoice(gameType, GameModes, "game mode");
                        if (difficulty != null) o.Difficulty = ParseChoice(difficulty, Difficulties, "difficulty");
                        o.GameRules = !noGrf; o.Maps = !noMaps; o.GameRulesFile = grfFile;
                        if (grfFile != null && !File.Exists(grfFile)) throw new ArgumentException("--grf: file not found: " + grfFile);
                        return JavaToConsoleSave.Convert(args[0], to, args[2], o) ? 0 : 1;
                    }
                case "c2j":
                    if (args.Count < 4) break;
                    {
                        string mode = args[3].ToLowerInvariant();
                        if (mode != "old" && mode != "new") throw new ArgumentException("The last argument must be 'old' or 'new'.");
                        return ConsoleToJava.Convert(args[1], NeedPlatform(args[0]), args[2], mode == "new") ? 0 : 1;
                    }
                case "c2c":
                    if (args.Count < 4) break;
                    return ConsoleToConsole.Convert(args[1], NeedPlatform(args[0]), NeedPlatform(args[2]), args[3],
                        new ConsoleToConsole.Options { Extract = !noExtract, Ps3TitleId = ps3Id }) ? 0 : 1;

                case "inspect":
                    if (args.Count < 2) break;
                    {
                        bool chunk = args.Count >= 5;
                        return Inspect.Run(args[1], NeedPlatform(args[0]), chunk ? args[2] : null, chunk ? int.Parse(args[3]) : 0, chunk ? int.Parse(args[4]) : 0, chunk);
                    }
                case "selftest":
                    {
                        int failed = SelfTest.Run(FindNextToExe("BlocksV2.json"));
                        return failed + PipelineTest.Run();
                    }
                case "decompile":
                    if (args.Count < 2) break;
                    AquaticChunkDecompiler.BatchDecompileFolder(args[0], args[1]);
                    return 0;
                case "compile":
                    if (args.Count < 2) break;
                    AquaticChunkCompiler.BatchCompileFolder(args[0], args[1]);
                    return 0;
                case "convert":
                    if (args.Count < 2) break;
                    return ConvertWorldToChunkFolders(args[0], args[1]) ? 0 : 1;
            }
            Usage();
            return 1;
        }

        static string FindNextToExe(string fileName)
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName);
        }

        /// <summary>Tells the user what was written and where it belongs on the console.</summary>
        public static void PrintOutput(ConsolePlatform platform, List<string> written)
        {
            Console.WriteLine();
            Console.WriteLine("=== Done ===");
            foreach (string path in written) Console.WriteLine("  " + path);
            switch (platform)
            {
                case ConsolePlatform.Xbox360:
                    Console.WriteLine("Xbox 360: savegame.dat is the world. Put it into your save package (replace savegame.dat, then rehash / resign).");
                    break;
                case ConsolePlatform.PS3:
                    Console.WriteLine("PS3: GAMEDATA is the world; METADATA and THUMB belong to it. Copy them into your save folder and resign it for a real PS3.");
                    break;
                case ConsolePlatform.XboxOne:
                    Console.WriteLine("Xbox One: the .mcs file is the world (the .ext file is its name and picture). It is the extracted save blob;");
                    Console.WriteLine("          to load it on a real Xbox One it must be put back into an Xbox 'Connected Storage' container (with the");
                    Console.WriteLine("          save's own hashes recomputed) using an external tool - this converter writes the inner world, not that wrapper.");
                    break;
                default:
                    Console.WriteLine("Wii U: the file without extension is the world, the .ext file is its name and picture. Copy both into the save's user folder.");
                    break;
            }
        }

        // ------------------------------------------------------------------
        //  Old single step: Java world -> folders of chunk_N.nbt files (RLE coded console chunks)
        // ------------------------------------------------------------------

        static bool ConvertWorldToChunkFolders(string rootWorldPath, string outputRoot)
        {
            string dbPath = FindNextToExe("BlocksV2.json");
            string templatePath = FindNextToExe("Console_TEMP.nbt");
            if (!File.Exists(dbPath) || !File.Exists(templatePath))
            {
                Console.WriteLine("[!] Database or Template file missing (BlocksV2.json / Console_TEMP.nbt must be next to the program).");
                return false;
            }
            if (string.IsNullOrEmpty(rootWorldPath) || !Directory.Exists(rootWorldPath))
            {
                Console.WriteLine("[!] The Java world folder does not exist.");
                return false;
            }

            MappingEngine.LoadDatabase(dbPath);
            rootWorldPath = rootWorldPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string[] regionDirs = Directory.GetDirectories(rootWorldPath, "region", SearchOption.AllDirectories);
            if (regionDirs.Length == 0 && Path.GetFileName(rootWorldPath).Equals("region", StringComparison.OrdinalIgnoreCase))
                regionDirs = new[] { rootWorldPath };

            int regionsFound = 0;
            foreach (string dirPath in regionDirs)
            {
                string relativePath = dirPath == rootWorldPath ? "region" : dirPath.Substring(rootWorldPath.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                int? dimension = JavaToConsoleSave.DimensionOf(relativePath);
                if (dimension == null) continue;

                ConsoleConverter.CurrentDimension = dimension.Value;
                ConsoleConverter.PrepareLighting(JavaToConsoleSave.RegionFiles.Select(f => Path.Combine(dirPath, f)), templatePath);

                foreach (string fileName in JavaToConsoleSave.RegionFiles)
                {
                    string mcaFilePath = Path.Combine(dirPath, fileName);
                    if (!File.Exists(mcaFilePath)) continue;
                    regionsFound++;
                    string region = Path.GetFileNameWithoutExtension(fileName);
                    string sub = dimension.Value == 0 ? region : dimension.Value == -1 ? "DIM-1" + region : Path.Combine("DIM1", region);
                    string outputDirPath = Path.Combine(outputRoot, sub);
                    Directory.CreateDirectory(outputDirPath);

                    ConsoleConverter.CurrentDimension = dimension.Value;
                    Console.WriteLine("[Process] Compiling: " + sub);
                    try { ConsoleConverter.ProcessMca(mcaFilePath, templatePath, outputDirPath); }
                    catch (Exception ex) { Console.WriteLine("[!] Error processing " + fileName + ": " + ex.Message); }
                }
            }

            if (regionsFound == 0)
            {
                Console.WriteLine("[!] No r.0.0 / r.0.-1 / r.-1.0 / r.-1.-1 region files found under " + rootWorldPath);
                return false;
            }
            Console.WriteLine("\n=== Operation Completed Successfully ===");
            return true;
        }
    }
}
