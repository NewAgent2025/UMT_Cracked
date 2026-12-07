using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace ConsoleNbtConverter
{
    /// <summary>
    /// Xbox 360 &lt;-&gt; PS3 &lt;-&gt; Wii U.
    ///
    /// The three consoles store the very same chunk data (same byte order, same RLE coding); only the compression
    /// around each chunk and around the save differs. So nothing is extracted to disk and no chunk is decoded:
    /// every chunk is unwrapped and wrapped again in memory, the region files and the save are rebuilt, and
    /// everything else in the save (level.dat, players, maps, villages ...) is carried over unchanged.
    /// That is lossless for every chunk version, old or Aquatic.
    /// </summary>
    public static class ConsoleToConsole
    {
        public class Options
        {
            public bool Extract = true;          // also write the single files to extracted_files\
            public string Ps3TitleId;
        }

        /// <summary>
        /// Checks the platform the user chose against what the region files really contain and returns the one to use.
        /// </summary>
        public static ConsolePlatform ConfirmPlatform(ConsoleSave save, ConsolePlatform chosen, Action<string> log)
        {
            foreach (SaveEntry region in save.Regions())
            {
                ConsolePlatform? detected = ConsoleRegion.Detect(region.Data);
                if (detected == null) continue;
                if (detected.Value != chosen && log != null)
                    log("[!] The world was given as " + Platforms.Name(chosen) + " but its chunks are stored the " + Platforms.Name(detected.Value) +
                        " way. Reading it as " + Platforms.Name(detected.Value) + ".");
                return detected.Value;
            }
            return chosen;
        }

        /// <summary>Save version for worlds given as a folder of extracted files: the newest chunk version found.</summary>
        public static void GuessVersion(ConsoleSave save, ConsolePlatform platform)
        {
            if (save.VersionKnown) return;
            int newest = 0;
            foreach (SaveEntry region in save.Regions().Take(4))
            {
                try
                {
                    foreach (RegionChunk chunk in ConsoleRegion.Read(region.Data, platform, null).Take(16))
                    {
                        byte[] raw = chunk.GetRaw();
                        if (raw.Length < 2 || raw[0] == 10) continue;       // NBT chunk of the first game versions
                        int v = BE.U16(raw, 0);
                        if (v > newest && v < 64) newest = v;
                    }
                }
                catch (Exception) { }
                if (newest > 0) break;
            }
            if (newest > 0) { save.OldestVersion = save.LatestVersion = newest; save.VersionKnown = true; }
        }

        public static bool Convert(string input, ConsolePlatform from, ConsolePlatform to, string outputFolder, Options options = null)
        {
            options = options ?? new Options();
            Stopwatch watch = Stopwatch.StartNew();
            Action<string> log = Console.WriteLine;

            ConsoleSave save = ConsoleSave.Load(input, from, log);
            if (!save.Regions().Any())
            {
                Console.WriteLine("[!] The save has no region (.mcr) files - nothing to convert.");
                return false;
            }
            from = ConfirmPlatform(save, from, log);
            GuessVersion(save, from);

            Console.WriteLine("[Convert] " + Platforms.Name(from) + " -> " + Platforms.Name(to) + ": \"" + save.DisplayName() + "\"");

            int chunks = 0, failed = 0, regions = 0;

            if (ConsoleRegion.RegionScale(from) != ConsoleRegion.RegionScale(to))
            {
                // One side is the 4th generation (16-chunk regions) and the other is not (32-chunk regions).
                // The chunks are the same, but which region file holds each one differs, so they are regrouped
                // by absolute coordinate into the target's region grid instead of copied region-for-region.
                List<string> problems = new List<string>();
                int before = save.Regions().Sum(r => ConsoleRegion.CountChunks(r.Data, from));
                List<PlacedChunk> placed = ConsoleRegion.ReadPlacedChunks(save, from, ConsoleRegion.RegionScale(from), problems.Add);
                regions = ConsoleRegion.WritePlacedChunks(save, placed, to, ConsoleRegion.RegionScale(to), 0, problems.Add);
                chunks = placed.Count;
                failed = Math.Max(0, before - chunks);
                Console.WriteLine("  re-tiled " + chunks + " chunk(s) from " + ConsoleRegion.RegionScale(from) + "-chunk regions to " +
                                  ConsoleRegion.RegionScale(to) + "-chunk regions -> " + regions + " region file(s)" + (problems.Count > 0 ? ", " + problems.Count + " problem(s)" : ""));
                foreach (string p in problems.Take(5)) Console.WriteLine("      [!] " + p);
                if (problems.Count > 5) Console.WriteLine("      ... and " + (problems.Count - 5) + " more.");
            }
            else
            foreach (SaveEntry region in save.Regions().ToList())
            {
                List<string> problems = new List<string>();
                List<RegionChunk> list = ConsoleRegion.Read(region.Data, from, problems.Add);
                byte[] rebuilt = ConsoleRegion.Write(list, to, problems.Add);
                chunks += list.Count;
                failed += ConsoleRegion.CountChunks(rebuilt, to) < ConsoleRegion.CountChunks(region.Data, from) ? ConsoleRegion.CountChunks(region.Data, from) - ConsoleRegion.CountChunks(rebuilt, to) : 0;
                region.Data = rebuilt;
                regions++;
                Console.WriteLine("  " + region.Name + ": " + list.Count + " chunk(s)" + (problems.Count > 0 ? ", " + problems.Count + " problem(s)" : ""));
                foreach (string p in problems.Take(5)) Console.WriteLine("      [!] " + p);
                if (problems.Count > 5) Console.WriteLine("      ... and " + (problems.Count - 5) + " more.");
            }

            GameRulesFile.Repack(save, from, to, log);

            List<string> written = save.Write(outputFolder, to, options.Extract, options.Ps3TitleId, log);
            Console.WriteLine("[Convert] " + chunks + " chunk(s) in " + regions + " region file(s) re-packed" +
                              (failed > 0 ? ", " + failed + " chunk(s) could not be read and were left out" : "") +
                              " in " + (watch.ElapsedMilliseconds / 1000.0).ToString("0.0") + " s.");
            Program.PrintOutput(to, written);
            return chunks > 0;
        }
    }
}
