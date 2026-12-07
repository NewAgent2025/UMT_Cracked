using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ConsoleNbtConverter
{
    using D = Dictionary<string, object>;

    /// <summary>
    /// Self test of the save pipeline: RLE, zlib, region files, save containers, the three platforms, the old chunk
    /// formats, and whole worlds going Java -> console -> console -> Java. Run with "selftest".
    /// The Xbox 360 part needs XDecompress32/64.dll next to the program and is skipped without them.
    /// </summary>
    public static class PipelineTest
    {
        private static int _passed, _failed;
        private static TextWriter _out = Console.Out;

        private static void Check(bool ok, string what)
        {
            if (ok) { _passed++; return; }
            _failed++;
            _out.WriteLine("  [FAIL] " + what);
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public static int Run()
        {
            _passed = 0; _failed = 0;
            _out = Console.Out;
            string temp = Path.Combine(Path.GetTempPath(), "worldconverter_selftest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(temp);
            TextWriter console = Console.Out;
            try
            {
                Console.WriteLine("[Pipeline test] RLE and zlib");
                TestCodecs();

                bool xbox = XboxAvailable();
                Console.WriteLine("[Pipeline test] Xbox 360 compression DLL: " + (xbox ? "found, included in the tests" : "not available here, Xbox 360 steps skipped"));
                // short data: stored without the DLL (it loses inputs under 23 bytes)
                {
                    Random random = new Random(11);
                    bool roundTrip = true, likeDll = true, dllReads = true;
                    for (int n = 1; n < 64; n++)
                    {
                        byte[] d = new byte[n];
                        random.NextBytes(d);
                        byte[] packed = XboxLzx.Compress(d, 0, n);
                        if (!XboxLzx.LooksLikeLzx(packed, 0, packed.Length) || !Same(XboxLzx.Decompress(packed, 0, packed.Length, n), d)) roundTrip = false;
                        if (!Same(XboxLzx.Decompress(packed, 0, packed.Length - 5, n), d)) roundTrip = false;          // without the end mark
                        if (xbox && n >= 23)
                        {
                            // identical apart from R0 (bytes 9 - 12), the encoder's last match distance, which a stored block does not use
                            byte[] dll = XboxLzx.CompressWithDll(d, 0, n);
                            if (dll.Length == packed.Length) Buffer.BlockCopy(packed, 9, dll, 9, 4);
                            if (!Same(dll, packed)) likeDll = false;
                            if (!Same(XboxLzx.DecompressWithDll(packed, 0, packed.Length, n), d)) dllReads = false;
                        }
                    }
                    Check(roundTrip, "Xbox 360: short data (1 - 63 bytes) is stored and read back");
                    if (xbox) Check(likeDll && dllReads, "Xbox 360: the stored form is what the DLL writes, and the DLL reads it");
                    foreach (ConsolePlatform p in platforms0(xbox))
                    {
                        byte[] grf = GameRulesFile.Build(p);
                        Check(Same(GameRulesFile.ReadBody(grf, p), GameRulesFile.EmptyBody()), Platforms.Name(p) + ": " + GameRulesFile.FileName + " reads back");
                        foreach (ConsolePlatform q in platforms0(xbox))
                        {
                            ConsoleSave s2 = new ConsoleSave();
                            s2.Put(GameRulesFile.FileName, grf);
                            GameRulesFile.Repack(s2, p, q, m => { });
                            Check(Same(s2.Find(GameRulesFile.FileName).Data, GameRulesFile.Build(q)), GameRulesFile.FileName + " " + Platforms.Tag(p) + " -> " + Platforms.Tag(q));
                        }
                    }
                    // files written for the consoles (the same world for Xbox 360 and Wii U, another one for PS3)
                    {
                        byte[] realXbox = System.Convert.FromBase64String(RealGrfXbox), realWiiU = System.Convert.FromBase64String(RealGrfWiiU), realPs3 = System.Convert.FromBase64String(RealGrfPs3);
                        Check(GameRulesFile.PlatformOf(realXbox) == ConsolePlatform.Xbox360 && GameRulesFile.PlatformOf(realWiiU) == ConsolePlatform.WiiU && GameRulesFile.PlatformOf(realPs3) == ConsolePlatform.PS3,
                              "real " + GameRulesFile.FileName + ": the console is read from the header");
                        byte[] wiiBody = GameRulesFile.ReadBody(realWiiU, ConsolePlatform.WiiU), ps3Body = GameRulesFile.ReadBody(realPs3, ConsolePlatform.PS3);
                        Check(wiiBody != null && wiiBody.Length == 1024 && ps3Body != null && ps3Body.Length == 4096, "real Wii U and PS3 files unpack");
                        Check(Same(GameRulesFile.Build(wiiBody, ConsolePlatform.WiiU), realWiiU), "the Wii U file is rebuilt byte for byte");
                        Check(Same(GameRulesFile.Build(ps3Body, ConsolePlatform.PS3), realPs3), "the PS3 file is rebuilt byte for byte");
                        Check(Same(GameRulesFile.ReadBody(GameRulesFile.Convert(realWiiU, ConsolePlatform.PS3), ConsolePlatform.PS3), wiiBody), "Wii U -> PS3 keeps the rules");
                        if (xbox)
                        {
                            byte[] xboxBody = GameRulesFile.ReadBody(realXbox, ConsolePlatform.Xbox360);
                            Check(Same(xboxBody, wiiBody), "the real Xbox 360 file unpacks to the same rules as the Wii U one");
                            Check(Same(GameRulesFile.Convert(realXbox, ConsolePlatform.WiiU), realWiiU), "Xbox 360 -> Wii U gives the real Wii U file byte for byte");
                            Check(Same(GameRulesFile.Build(wiiBody, ConsolePlatform.Xbox360), realXbox), "Wii U -> Xbox 360 gives the real Xbox 360 file byte for byte");
                        }
                        // our own body has the shape of the real one: same first 23 bytes (string table, version), same size
                        byte[] own = GameRulesFile.EmptyBody();
                        bool sameStart = own.Length == 1024;
                        for (int i = 0; i < 23 && sameStart; i++) sameStart = own[i] == wiiBody[i];
                        Check(sameStart, "the rule file written for a Java world starts like the real one");
                    }

                    // a rule file with content (long, with FF bytes): the general path
                    if (true)
                    {
                        byte[] body = new byte[5000];
                        for (int i = 0; i < body.Length; i++) body[i] = (byte)(i % 97 == 0 ? 255 : i / 50);
                        foreach (ConsolePlatform p in platforms0(xbox))
                            Check(Same(GameRulesFile.ReadBody(GameRulesFile.Build(body, p), p), body), Platforms.Name(p) + ": a larger " + GameRulesFile.FileName + " reads back");
                    }
                }

                ConsolePlatform[] platforms = xbox
                    ? new[] { ConsolePlatform.Xbox360, ConsolePlatform.PS3, ConsolePlatform.WiiU }
                    : new[] { ConsolePlatform.PS3, ConsolePlatform.WiiU };

                Console.WriteLine("[Pipeline test] region files and save containers");
                TestRegionsAndSaves(temp, platforms);

                Console.WriteLine("[Pipeline test] chunk versions 8 - 11 and NBT chunks");
                TestOldChunks();

                Console.WriteLine("[Pipeline test] Java -> console -> console -> Java");
                Console.SetOut(TextWriter.Null);
                try { TestWorldRoundTrip(temp, platforms); }
                finally { Console.SetOut(console); }

                Console.WriteLine("[Pipeline test] console blocks -> Java block names");
                Console.SetOut(TextWriter.Null);
                try { TestNewFormat(temp); }
                finally { Console.SetOut(console); }

                Console.WriteLine("[Pipeline test] Java player -> console level.dat player");
                Console.SetOut(TextWriter.Null);
                try { TestPlayerCopy(temp); }
                finally { Console.SetOut(console); }

                Console.WriteLine("[Pipeline test] requiredGameRules.grf hidden on signs, round trip");
                Console.SetOut(TextWriter.Null);
                try { TestGrfSigns(temp, platforms); }
                finally { Console.SetOut(console); }

                Console.WriteLine("[Pipeline test] console -> Java -> console keeps requiredGameRules.grf");
                Console.SetOut(TextWriter.Null);
                try { TestGrfEndToEnd(temp, platforms); }
                finally { Console.SetOut(console); }
            }
            catch (Exception ex)
            {
                Console.SetOut(console);
                _failed++;
                Console.WriteLine("  [FAIL] test run stopped: " + ex);
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch (Exception) { }
            }
            Console.WriteLine("[Pipeline test] " + _passed + " passed, " + _failed + " failed.");
            return _failed;
        }

        private const string RealGrfXbox = "AAEAAAAAAAAAAAIAAAGwAAAEAP8DbwGmABDyNgAAAwA1MgAAXlU3Z231PmPAt/sQLWMS6QRI60M2St6WwYkX585gbdpjtfvvUf4AhAAAjRwAXBgBNzaR53AV6zYtXGIUbg+MJcy/IU1E7UN66iYrXP3vlP8AEAAAAAA0QzAAyDn5VJdIf39/fwsMnBEIjElOqAZsJH0F2qVlTQRZwF9BhdWh63uIj25qoDZK7FzdsUGgto1rS4DWEwmTHvlqyJqMC7t4VVH27HtDNBFQ8xMBRZ9AYeurVXvdW8Bv/0YF8MhR2a5m1pREWIakafYjK8IbNT0KMsyy2ilc2ZU1698/uCT8J1GVAttnmOBZkI78QffTXwwD4gckGMnSxdYa/BJ1mmtUAqb9QcuWVitn8dEi1xcCUEJDLhhyuDMF3nwZ6svEflAkmec/a0KTjdYgrWkW+tMyfdN86mx6ZFwm/fRf8Csqjwnr3Z4kDXbE9xm+CCtKlnmaZugIUq0ZUplDzo0GSOtktiNjsvXFqZ26CovfN3wl/z572lm2TuZCfrMu213x5UbOvHuva2Esv86/kd9WdSLGvMgP6J7zgdGtAIAAAAAAAA==";
        private const string RealGrfWiiU = "AAEAAAAAAAAAAAMAAAF/AAAEAHicfZHJTsMwEIb/LKTpAqWsT4GUpSrlyHKgEpsQIOBm1dM2kpuExAH69MV1cqjocrB+z/LNjMcA3LkLc97EKRr3LH1MZZTEOWqXnA8kTdG4o28Sz4WgHK3XlDNJT4LNKEObUz7MIg08sCmhkWbJNJX6XlOJ7IWN4USqyoDD/SpYLCM5g8uK3zcmCoKdi0TCHiUJhzMhJuRE+Yg46iPB5E+SCRXIU/YTv1f6Uekn6jyaUpyr5uhMWH5FFA/i64yYjL4JzaFICn5L0Xgi0Rwl45solywe6slmLwqdO+rZDloA7LmNHXUcGJ4y26Xsw+x1lXZKc7eUvVIOSzmC5Qd9dTmGeeYrPYHd8zxvUVxZ1mpxo3LXl0JNmMEidlCmVJmtytuGfRaGXT2R5XsXeiQr6C5iblWxpk4DZnix2rAGI9CZhq/bGovhlpn+OsYKvfOtVG8D5W+hdNYqFPT62yB/A7S1U7ABKldRfuwqdb7+UTp7M7V+gd3w/wI9/AH5uYi+";
        private const string RealGrfPs3 = "AAEAAAAAAAAAAAQAAATUAAAQAAAACIiNVt1vFFUUP7PtLv1AERX8jLnxQRN0SLdtUKI+lLaESr/SLqi8mNud2927nZ2ZztzZun1i+xFQCBqRAEq0jcWPCEiVSiOFPrS+zm7/hrFYpP4N9czOTNuEhjQ7s+d37/2dc+4993fvLkD03FoM9q5VgATVHcyyaIqROESZJrd2AsAgRJOW3NyL8E2IKlRuaUL4OkImt7QibESuKre2I+xCaMmtHvcNiPZz+XCb79Zvyod7EO6DKBdyWwLhfohmqPx+N8IjEB3Q5aMe4V2IqVRubwrSaarc2e77abrc2eVDQ5W7vd46hEI+1OOnQ9id8KFpyz3HEB6GqJWTe48jlCEqTDnRU84cG07LzUc8Mi7Uw53laAAR2Fi4BB8nTN1I51/T+izjnQ90U1V82EEV5qNDwWCzrg9wZokOXbMEM/3OlvZmH8R9I/SgWbffB0HCsLwSvHhCYaSTGvyvScGIldNtMmyYC5M5e3/ADesvwZ7eAZPniMI10sesAaaQNDPXacHeSPBqbzJtMt7HNNLLGeHYwAzYx5NpQdJ8wyfcRAnecyacO85t58/iWLHgzCOed353bhRHi2PODMGveeLMOTecu8VxtNdIcdSZLo4QZ8a5VTy3Hi4QggQvtFpJE2dAhE2yTLNohhE6aC9cD6mhULAAR7mZ0bmgJOeVkxOxMLUwpaoLU+vcQEkSPJ+gBhsmOV3gkrKBcHmSh8xQaBK83Iv5c5wM2pxwFaehB/wU10N2qEUJDriF8+XnF3d00h0ddUfuuKNz7sisO/Ll8vjV5c++cQsX3cIPbuFztzDhFi64hTH35EgQJxSyBPtWL177d/bm6sUvyMOfv1o9c2X1x5MPr86R1W/HH05c/e/CpdUz173eS+HaNpS/jZqFJwPr4O0wz/QTpPSxR/c1PDgesyyZLFNRNSlUhCeeTaoJz5UEryRsQTNkyODWMLGG9MziOBniVNGzurV4ap0fHD6cbgtPcU+yNvWnm2JZb758E7U7sT1qeHglaCx9V5pdOo3vSGmGlH4r3cTGDFkqlO7hZ3rp09JM6W5p1hu7XbpVmlkqLJ0No4TnXoKXwoMiBCZUFKZSDY9ZemFqfeHhzYBSwRuQZhantcXp4cVp0mebNE9JnmJDC7dp/fLAOi1f+enBycsr30+uzM2iOP6+O/HP12P3/zh9v/DrhibCG8bnr8xffnDq7Mq981vwI2u18BzUdFCjyxAcLxPY0aQobYJloaad5ZjaY6vMgtpmXVVZUpQHsJE1VCZYk6rCzmOGQgXrVmmembBLYZ6MyqE6aZZBjWEiWZTxDiTSBE1BDLcj26ZA1aBNNcFFHqqo/clxqtoMKi1VF1Ddr1Ix5F2AUJnvwY6YZdAh7cPAfhTYE1CtcG9PMR3sTlPrEGNam9ZsMip4jkFtUtVt5QjjqbSA2n491cItQbVkeS75BLriL1EE31osVhVI3o28Y60SYvjugor6ukbseAoi8Qa0uyHy1kG0T/i8Z3zzLFTE699GsAcichztXs+vzouLjYpH43rd0XI3wNP+0JO+2e4EKss7i0R8d/o+tb6pgcgBz6MaKhrrHglZtdkrvrVX48HHeUUaDm7pFm9oeGyy+u0nq9yiapv/JvhL9xixcrTNC9k65hps8bTC/wAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

        private static ConsolePlatform[] platforms0(bool xbox)
        {
            return xbox ? new[] { ConsolePlatform.Xbox360, ConsolePlatform.PS3, ConsolePlatform.WiiU } : new[] { ConsolePlatform.PS3, ConsolePlatform.WiiU };
        }

        private static bool XboxAvailable()
        {
            try
            {
                byte[] data = new byte[20000];
                for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 7 / 13);
                byte[] packed = XboxLzx.Compress(data, 0, data.Length);
                return Same(XboxLzx.Decompress(packed, 0, packed.Length, data.Length), data);
            }
            catch (Exception) { return false; }
        }

        // ------------------------------------------------------------------

        /// <summary>The list based encoder this tool used before (reference for ConsoleRle.Encode).</summary>
        private static byte[] ReferenceRle(byte[] input)
        {
            List<byte> output = new List<byte>();
            int i = 0;
            while (i < input.Length)
            {
                byte b = input[i];
                if (i < input.Length - 1 && b == input[i + 1])
                {
                    int count = 1;
                    while (i + 1 < input.Length && input[i + 1] == b && count < 256) { count++; i++; }
                    if (b == 255) { output.Add(255); output.Add((byte)(count == 1 ? 0 : (count - 1) & 0xFF)); if (count > 3) output.Add(255); }
                    else if (count > 3) { output.Add(255); output.Add((byte)((count - 1) & 0xFF)); output.Add(b); }
                    else for (int k = 0; k < count; k++) output.Add(b);
                }
                else
                {
                    output.Add(b);
                    if (b == 255) output.Add(0);
                }
                i++;
            }
            return output.ToArray();
        }

        private static void TestCodecs()
        {
            Random rnd = new Random(1234);
            for (int round = 0; round < 60; round++)
            {
                byte[] data = new byte[rnd.Next(0, 6000)];
                int p = 0;
                while (p < data.Length)
                {
                    byte value = rnd.Next(4) == 0 ? (byte)255 : (byte)rnd.Next(round % 3 == 0 ? 3 : 256);
                    int run = rnd.Next(3) == 0 ? rnd.Next(1, 700) : rnd.Next(1, 5);
                    for (int k = 0; k < run && p < data.Length; k++) data[p++] = value;
                }
                byte[] rle = ConsoleRle.Encode(data);
                Check(Same(rle, ReferenceRle(data)), "RLE encoder differs from the reference (round " + round + ")");
                Check(Same(ConsoleRle.Decode(rle, 0, rle.Length, data.Length), data), "RLE round trip (round " + round + ")");
                Check(Same(AquaticChunkDecompiler.RleDecode(rle), data), "RLE: old decoder reads the new encoder (round " + round + ")");
                Check(ConsoleRle.DecodedLength(rle, 0, rle.Length) == data.Length, "RLE decoded length (round " + round + ")");

                byte[] z = Zlib.Compress(data, 0, data.Length);
                Check(Zlib.LooksLikeZlib(z, 0) && Same(Zlib.Decompress(z, 0, z.Length, data.Length), data), "zlib round trip (round " + round + ")");
                byte[] raw = Zlib.DeflateRaw(data, 0, data.Length);
                Check(Same(Zlib.InflateRaw(raw, 0, raw.Length, 0), data), "deflate round trip (round " + round + ")");
            }
            Check(Zlib.Adler32(System.Text.Encoding.ASCII.GetBytes("Wikipedia"), 0, 9) == 0x11E60398, "Adler-32");
            Check(Zlib.Crc32(System.Text.Encoding.ASCII.GetBytes("123456789"), 0, 9) == 0xCBF43926, "CRC-32");
        }

        private static List<RegionChunk> MakeChunks(int seed, int count)
        {
            Random rnd = new Random(seed);
            List<RegionChunk> chunks = new List<RegionChunk>();
            HashSet<int> used = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                int index;
                do { index = rnd.Next(1024); } while (!used.Add(index));
                byte[] raw = AquaticChunkCompiler.CompileToAquatic(SelfTest.MakeTestChunk(seed * 100 + i, index & 31, index >> 5));
                chunks.Add(new RegionChunk { Index = index, DecSize = raw.Length, Stream = ConsoleRle.Encode(raw), Rle = true, NewSave = i % 2 == 0, Timestamp = (uint)(1000 + i) });
            }
            return chunks;
        }

        private static void TestRegionsAndSaves(string temp, ConsolePlatform[] platforms)
        {
            List<RegionChunk> chunks = MakeChunks(3, 12);
            Dictionary<ConsolePlatform, byte[]> regions = new Dictionary<ConsolePlatform, byte[]>();

            foreach (ConsolePlatform p in platforms)
            {
                string name = Platforms.Name(p);
                List<string> problems = new List<string>();
                byte[] mcr = ConsoleRegion.Write(chunks, p, problems.Add);
                regions[p] = mcr;
                Check(problems.Count == 0, name + ": region written without problems");
                Check(mcr.Length % 4096 == 0 && mcr.Length >= 3 * 4096, name + ": region size is whole sectors");
                Check(ConsoleRegion.Detect(mcr) == p, name + ": region is recognised as " + name + " (got " + ConsoleRegion.Detect(mcr) + ")");

                List<RegionChunk> back = ConsoleRegion.Read(mcr, p, problems.Add);
                Check(problems.Count == 0 && back.Count == chunks.Count, name + ": all chunks read back");
                foreach (RegionChunk c in chunks)
                {
                    RegionChunk b = back.FirstOrDefault(x => x.Index == c.Index);
                    Check(b != null && Same(b.Stream, c.Stream) && b.DecSize == c.DecSize && b.Rle == c.Rle && b.NewSave == c.NewSave && b.Timestamp == c.Timestamp,
                          name + ": chunk " + c.Index + " identical after write + read");
                }

                // a save with this region, written the platform's way and loaded again
                ConsoleSave save = new ConsoleSave { OldestVersion = 9, LatestVersion = 12, WorldName = "Test Ä World" };
                save.Put("level.dat", JavaToConsoleSave.BuildLevelDat(temp, 0), 77);
                save.Put("r.0.0.mcr", mcr, 78);
                save.Put("DIM-1r.-1.0.mcr", mcr, 79);
                save.Put("DIM1/r.0.-1.mcr", mcr, 80);
                save.Put("players/1234.dat", new byte[] { 1, 2, 3 }, 81);
                Check(ConsoleSave.IsContainer(save.ToContainer()), name + ": container is valid");

                string dir = Path.Combine(temp, "save_" + Platforms.Tag(p));
                List<string> written = save.Write(dir, p, true, null, null);
                ConsoleSave loaded = ConsoleSave.Load(written[0], ConsolePlatform.Xbox360, null);     // deliberately the wrong hint for two of them
                Check(loaded.Files.Count == save.Files.Count && loaded.OldestVersion == 9 && loaded.LatestVersion == 12, name + ": save loads with all files and versions");
                foreach (SaveEntry f in save.Files)
                {
                    SaveEntry g = loaded.Find(f.Name);
                    Check(g != null && Same(g.Data, f.Data) && g.Timestamp == f.Timestamp, name + ": file " + f.Name + " identical after save + load");
                }
                Check(ConsoleToConsole.ConfirmPlatform(loaded, ConsolePlatform.Xbox360, null) == p, name + ": platform of the loaded save is detected");
                if (p != ConsolePlatform.Xbox360) Check(loaded.DisplayName() == "Test Ä World", name + ": world name is kept (" + loaded.DisplayName() + ")");

                // the folder that holds the save, and the folder of extracted files
                ConsoleSave fromFolder = ConsoleSave.Load(Path.GetDirectoryName(written[0]), p, null);
                Check(fromFolder.Files.Count == save.Files.Count, name + ": save is found when its folder is given");
                ConsoleSave loose = ConsoleSave.Load(Path.Combine(dir, "extracted_files"), p, null);
                Check(loose.Files.Count == save.Files.Count && loose.Find("DIM1/r.0.-1.mcr") != null && Same(loose.Find("r.0.0.mcr").Data, mcr), name + ": extracted folder loads");
            }

            // region names
            int dim, rx, rz;
            Check(ConsoleRegion.ParseName("r.-1.0.mcr", out dim, out rx, out rz) && dim == 0 && rx == -1 && rz == 0, "region name r.-1.0.mcr");
            Check(ConsoleRegion.ParseName("DIM-1r.0.-1.mcr", out dim, out rx, out rz) && dim == -1 && rx == 0 && rz == -1, "region name DIM-1r.0.-1.mcr");
            Check(ConsoleRegion.ParseName("DIM1/r.-1.-1.mcr", out dim, out rx, out rz) && dim == 1 && rx == -1 && rz == -1, "region name DIM1/r.-1.-1.mcr");
            Check(ConsoleRegion.ParseName("DIM1\\r.0.0.mcr", out dim, out rx, out rz) && dim == 1, "region name DIM1\\r.0.0.mcr");
            Check(!ConsoleRegion.ParseName("level.dat", out dim, out rx, out rz), "level.dat is not a region");
            foreach (int d in new[] { 0, -1, 1 })
                Check(ConsoleRegion.ParseName(ConsoleRegion.MakeName(d, -1, 0), out dim, out rx, out rz) && dim == d && rx == -1 && rz == 0, "region name round trip, dimension " + d);

            // every platform pair: re-wrap and compare the chunk streams
            foreach (ConsolePlatform from in platforms)
                foreach (ConsolePlatform to in platforms)
                {
                    if (from == to) continue;
                    List<RegionChunk> read = ConsoleRegion.Read(regions[from], from, null);
                    byte[] converted = ConsoleRegion.Write(read, to, null);
                    List<RegionChunk> again = ConsoleRegion.Read(converted, to, null);
                    bool same = again.Count == chunks.Count && chunks.All(c => { RegionChunk b = again.FirstOrDefault(x => x.Index == c.Index); return b != null && Same(b.Stream, c.Stream) && b.DecSize == c.DecSize && b.NewSave == c.NewSave; });
                    Check(same, Platforms.Name(from) + " -> " + Platforms.Name(to) + ": every chunk identical");
                }
        }

        // ------------------------------------------------------------------
        //  Old chunk formats (test encoder = mirror of the reader)
        // ------------------------------------------------------------------

        private static void Put32(List<byte> o, int v) { o.Add((byte)(v >> 24)); o.Add((byte)(v >> 16)); o.Add((byte)(v >> 8)); o.Add((byte)v); }
        private static void Put64(List<byte> o, long v) { Put32(o, (int)(v >> 32)); Put32(o, (int)v); }

        private static void WriteTileHalf(List<byte> o, byte[] ids, int yBase)
        {
            byte[] index = new byte[1024];
            List<byte> data = new List<byte>();
            for (int cube = 0; cube < 512; cube++)
            {
                int x0 = ((cube >> 7) & 3) * 4, z0 = ((cube >> 5) & 3) * 4, y0 = (cube & 31) * 4 + yBase;
                byte[] t = new byte[64];
                for (int i = 0; i < 64; i++) t[i] = ids[((x0 + ((i >> 4) & 3)) * 16 + z0 + ((i >> 2) & 3)) * 256 + y0 + (i & 3)];
                List<byte> palette = t.Distinct().ToList();
                int entry;
                if (palette.Count == 1) entry = 7 | palette[0] << 8;
                else
                {
                    int format = palette.Count <= 2 ? 0 : palette.Count <= 4 ? 1 : palette.Count <= 16 ? 2 : 3;
                    entry = (data.Count / 2) << 2 | format;
                    if (format == 3) data.AddRange(t);
                    else
                    {
                        int bits = 1 << format, size = 1 << bits;
                        for (int i = 0; i < size; i++) data.Add(i < palette.Count ? palette[i] : (byte)0);
                        byte[] packed = new byte[8 * bits];
                        for (int i = 0; i < 64; i++) { int bit = i * bits; packed[bit >> 3] |= (byte)(palette.IndexOf(t[i]) << (bit & 7)); }
                        data.AddRange(packed);
                    }
                    if (data.Count % 2 != 0) data.Add(0);
                }
                index[cube * 2] = (byte)entry; index[cube * 2 + 1] = (byte)(entry >> 8);
            }
            Put32(o, 1024 + data.Count);
            o.AddRange(index); o.AddRange(data);
        }

        private static void WritePlanes(List<byte> o, byte[] planes, int offset)
        {
            byte[] table = new byte[128];
            List<byte> stored = new List<byte>();
            for (int y = 0; y < 128; y++)
            {
                bool zero = true, full = true;
                for (int q = 0; q < 128; q++) { byte b = planes[offset + y * 128 + q]; if (b != 0) zero = false; if (b != 255) full = false; }
                if (zero) table[y] = 128;
                else if (full) table[y] = 129;
                else { table[y] = (byte)(stored.Count / 128); for (int q = 0; q < 128; q++) stored.Add(planes[offset + y * 128 + q]); }
            }
            Put32(o, stored.Count / 128);
            o.AddRange(table); o.AddRange(stored);
        }

        private static void TestOldChunks()
        {
            Random rnd = new Random(99);
            foreach (int version in new[] { 8, 9, 10, 11 })
            {
                byte[] ids = new byte[65536], data = new byte[32768], sky = new byte[32768], light = new byte[32768];
                for (int xz = 0; xz < 256; xz++)
                {
                    int height = 40 + rnd.Next(30) + (xz % 7 == 0 ? 120 : 0);
                    for (int y = 0; y < height; y++)
                    {
                        int id = y == 0 ? 7 : y < height - 4 ? (rnd.Next(40) == 0 ? rnd.Next(1, 200) : 1) : y < height - 1 ? 3 : 2;
                        if (xz < 16 && y > 30 && y < 34) id = rnd.Next(1, 256);                       // cubes with many different blocks
                        ids[xz * 256 + y] = (byte)id;
                        int n = xz * 128 + (y & 127), half = (y >> 7) * 16384;
                        if (id == 35 || rnd.Next(20) == 0) data[half + (n >> 1)] |= (byte)(rnd.Next(1, 16) << ((n & 1) * 4));
                    }
                    for (int y = height; y < 256; y++)
                    {
                        int n = xz * 128 + (y & 127), half = (y >> 7) * 16384;
                        sky[half + (n >> 1)] |= (byte)(15 << ((n & 1) * 4));
                        if (y == height) light[half + (n >> 1)] |= (byte)(rnd.Next(16) << ((n & 1) * 4));
                    }
                }

                List<byte> o = new List<byte> { 0, (byte)version };
                Put32(o, -3); Put32(o, 5); Put64(o, 123456789L);
                if (version > 8) Put64(o, 4242L);
                WriteTileHalf(o, ids, 0); WriteTileHalf(o, ids, 128);
                byte[] dp = AquaticChunkCompiler.LightColumnsToPlanes(data), sp = AquaticChunkCompiler.LightColumnsToPlanes(sky), lp = AquaticChunkCompiler.LightColumnsToPlanes(light);
                WritePlanes(o, dp, 0); WritePlanes(o, dp, 16384);
                WritePlanes(o, sp, 0); WritePlanes(o, sp, 16384);
                WritePlanes(o, lp, 0); WritePlanes(o, lp, 16384);
                byte[] heightMap = new byte[256], biomes = new byte[256];
                for (int i = 0; i < 256; i++) { heightMap[i] = (byte)(60 + i % 9); biomes[i] = (byte)(i % 24); }
                o.AddRange(heightMap); o.Add(0x07); o.Add(0xFE); o.AddRange(biomes);
                D tail = new D(); tail["Entities"] = new List<object>(); tail["TileEntities"] = new List<object>();
                D sign = new D(); sign["id"] = "Sign"; sign["x"] = -48; sign["y"] = 70; sign["z"] = 80; sign["Text1"] = "old";
                ((List<object>)tail["TileEntities"]).Add(sign);
                o.AddRange(NbtWriter.Write("", tail));

                AquaticChunk c = ConsoleChunkReader.Parse(o.ToArray());
                string v = "version " + version + ": ";
                Check(c.Version == version && c.X == -3 && c.Z == 5 && c.LastUpdate == 123456789L && c.InhabitedTime == (version > 8 ? 4242L : 0L), v + "header");
                bool blocksOk = true;
                for (int xz = 0; xz < 256 && blocksOk; xz++)
                    for (int y = 0; y < 256; y++)
                    {
                        int n = xz * 128 + (y & 127), half = (y >> 7) * 16384;
                        int want = ids[xz * 256 + y] == 0 ? 0 : ids[xz * 256 + y] << 4 | ((data[half + (n >> 1)] >> ((n & 1) * 4)) & 15);
                        int got = c.Blocks[(xz * 256 + y) * 2] | c.Blocks[(xz * 256 + y) * 2 + 1] << 8;
                        if (want != got) { blocksOk = false; break; }
                    }
                Check(blocksOk, v + "blocks and data values");
                Check(Same(c.SkyLight, sky) && Same(c.BlockLight, light), v + "light");
                Check(Same(c.HeightMap, heightMap) && Same(c.Biomes, biomes) && c.TerrainPopulatedFlags == 0x07FE, v + "height map, biomes, flags");
                Check(c.TailNbt != null && N.List(c.TailNbt, "TileEntities") != null && N.List(c.TailNbt, "TileEntities").Count == 1, v + "tile entities");
            }

            // NBT chunk of the first game versions (128 high)
            {
                byte[] blocks = new byte[32768], data = new byte[16384], sky = new byte[16384], light = new byte[16384];
                for (int xz = 0; xz < 256; xz++)
                    for (int y = 0; y < 128; y++)
                    {
                        int i = xz * 128 + y;
                        if (y < 60) blocks[i] = (byte)(y == 0 ? 7 : 1 + xz % 5);
                        if (y == 59) data[i >> 1] |= (byte)((xz % 16) << ((i & 1) * 4));
                        if (y >= 60) sky[i >> 1] |= (byte)(15 << ((i & 1) * 4));
                    }
                D level = new D();
                level["xPos"] = 2; level["zPos"] = -7; level["LastUpdate"] = 5L;
                level["Blocks"] = blocks; level["Data"] = data; level["SkyLight"] = sky; level["BlockLight"] = light; level["HeightMap"] = new byte[256];
                level["Entities"] = new List<object>(); level["TileEntities"] = new List<object>();
                D root = new D(); root["Level"] = level;
                AquaticChunk c = ConsoleChunkReader.Parse(NbtWriter.Write("", root));
                bool ok = c.Version == 0 && c.X == 2 && c.Z == -7;
                for (int xz = 0; xz < 256 && ok; xz++)
                    for (int y = 0; y < 256; y++)
                    {
                        int want = y >= 60 ? 0 : (y == 0 ? 7 : 1 + xz % 5) << 4 | (y == 59 ? xz % 16 : 0);
                        int got = c.Blocks[(xz * 256 + y) * 2] | c.Blocks[(xz * 256 + y) * 2 + 1] << 8;
                        if (want != got) { ok = false; break; }
                    }
                Check(ok, "NBT chunk: blocks and data values");
            }

            // Aquatic chunk whose block table holds a whole cube of one Update Aquatic block (entry = the tile itself)
            {
                D level = new D();
                level["xPos"] = 0; level["zPos"] = 0; level["Blocks"] = new byte[131072];
                level["SkyLight"] = new byte[32768]; level["BlockLight"] = new byte[32768]; level["HeightMap"] = new byte[256]; level["Biomes"] = new byte[256];
                D root = new D(); root["Level"] = level;
                byte[] air = AquaticChunkCompiler.CompileToAquatic(root);
                byte[] raw = new byte[air.Length + 256];
                Buffer.BlockCopy(air, 0, raw, 0, 26);
                raw[27] = 1;                               // block data: 256 bytes
                raw[60] = 1;                               // section 0: 256 bytes
                raw[76] = 0xC0; raw[77] = 0x12;            // cube 0 = tile 0x12C0 (block id 300)
                raw[76 + 2 * 5] = 0x10;                    // cube 5 = stone (block id 1)
                Buffer.BlockCopy(air, 76, raw, 76 + 256, air.Length - 76);
                AquaticChunk c = ConsoleChunkReader.Parse(raw);
                Func<int, int, int, int> tile = (x, y, z) => c.Blocks[((x * 16 + z) * 256 + y) * 2] | c.Blocks[((x * 16 + z) * 256 + y) * 2 + 1] << 8;
                Check(tile(0, 0, 0) == 0x12C0 && tile(3, 3, 3) == 0x12C0 && tile(0, 4, 0) == 0 && tile(0, 4, 4) == 0x10 && tile(4, 0, 0) == 0,
                      "cube of one Aquatic block stored in the block table (" + tile(0, 0, 0).ToString("X") + ", " + tile(0, 4, 4).ToString("X") + ")");
            }

            // version 13 = version 12 with two extra header bytes
            {
                byte[] v12 = AquaticChunkCompiler.CompileToAquatic(SelfTest.MakeTestChunk(5, 1, 2));
                byte[] v13 = new byte[v12.Length + 2];
                v13[1] = 13; v13[2] = 0; v13[3] = 64;
                Buffer.BlockCopy(v12, 2, v13, 4, v12.Length - 2);
                AquaticChunk a = ConsoleChunkReader.Parse(v12), b = ConsoleChunkReader.Parse(v13);
                Check(b.Version == 13 && Same(a.Blocks, b.Blocks) && a.X == b.X && a.Z == b.Z, "version 13 chunk reads like version 12");
            }
        }

        // ------------------------------------------------------------------
        //  Whole worlds
        // ------------------------------------------------------------------

        private static void SetNibble(byte[] a, int i, int v) { a[i >> 1] |= (byte)(v << ((i & 1) * 4)); }

        /// <summary>A Java 1.12.2 world: terrain plus one of every block id / data value the console also has.</summary>
        private static Dictionary<long, byte[][]> WriteLegacyWorld(string world)
        {
            Dictionary<long, byte[][]> expected = new Dictionary<long, byte[][]>();     // chunk -> per section [ids, data]
            Random rnd = new Random(5);
            int[] plain = { 1, 2, 3, 4, 5, 7, 12, 13, 14, 15, 16, 17, 18, 20, 21, 22, 24, 35, 41, 42, 43, 44, 45, 47, 48, 49, 53, 56, 57, 58, 73, 79, 80, 82,
                            85, 87, 88, 89, 98, 101, 102, 103, 108, 109, 112, 113, 114, 121, 125, 126, 128, 129, 133, 134, 135, 136, 139, 152, 153, 155, 156,
                            159, 160, 161, 162, 163, 164, 168, 169, 170, 172, 173, 174, 179, 180, 188, 189, 190, 191, 192, 201, 202, 203, 206, 213, 214, 215, 216, 251, 252 };
            foreach (int rx in new[] { 0, -1 })
                foreach (int rz in new[] { 0, -1 })
                {
                    Dictionary<int, byte[]> chunks = new Dictionary<int, byte[]>();
                    for (int n = 0; n < 5; n++)
                    {
                        int lx = rx == 0 ? n : 31 - n, lz = rz == 0 ? (n * 3) % 5 : 31 - (n * 3) % 5;
                        int cx = rx * 32 + lx, cz = rz * 32 + lz;
                        byte[][] sections = new byte[32][];
                        List<object> list = new List<object>();
                        for (int sy = 0; sy < 6; sy++)
                        {
                            byte[] ids = new byte[4096], data = new byte[2048];
                            for (int i = 0; i < 4096; i++)
                            {
                                int y = sy * 16 + (i >> 8);
                                int id = y == 0 ? 7 : y < 50 ? 1 : y < 60 ? 3 : y == 60 ? 2 : 0;
                                int d = 0;
                                if (y > 2 && y < 50 && rnd.Next(11) == 0) { id = plain[rnd.Next(plain.Length)]; d = rnd.Next(id == 35 || id == 159 || id == 160 || id == 251 || id == 252 ? 16 : id == 1 ? 7 : id == 5 ? 6 : 4); if (id == 43 || id == 125 || id == 161 || id == 162) d &= 1; }
                                ids[i] = (byte)id;
                                if (d != 0) SetNibble(data, i, d);
                            }
                            D s = new D();
                            s["Y"] = (sbyte)sy; s["Blocks"] = ids; s["Data"] = data; s["SkyLight"] = new byte[2048]; s["BlockLight"] = new byte[2048];
                            list.Add(s);
                            sections[sy * 2] = ids; sections[sy * 2 + 1] = data;
                        }
                        D level = new D();
                        level["xPos"] = cx; level["zPos"] = cz; level["LastUpdate"] = 9L; level["InhabitedTime"] = 3L;
                        level["TerrainPopulated"] = (sbyte)1; level["LightPopulated"] = (sbyte)1;
                        byte[] biomes = new byte[256];
                        for (int i = 0; i < 256; i++) biomes[i] = (byte)((i + n) % 40);
                        level["Biomes"] = biomes;
                        level["HeightMap"] = new int[256];
                        level["Sections"] = list;
                        level["Entities"] = new List<object>();
                        List<object> tiles = new List<object>();
                        D chest = new D();
                        chest["id"] = "minecraft:chest"; chest["x"] = cx * 16 + 3; chest["y"] = 70; chest["z"] = cz * 16 + 4;
                        D item = new D(); item["Slot"] = (sbyte)2; item["id"] = "minecraft:wool"; item["Count"] = (sbyte)9; item["Damage"] = (short)14;
                        chest["Items"] = new List<object> { item };
                        tiles.Add(chest);
                        level["TileEntities"] = tiles;
                        // the chest block for that tile entity (y 70 = section 4)
                        {
                            int i = (70 & 15) << 8 | 4 << 4 | 3;
                            byte[] ids4 = sections[8], data4 = sections[9];
                            ids4[i] = 54; data4[i >> 1] = (byte)((data4[i >> 1] & ~(15 << ((i & 1) * 4))) | 2 << ((i & 1) * 4));
                        }
                        sections[30] = biomes;
                        D root = new D(); root["DataVersion"] = 1343; root["Level"] = level;
                        byte[] nbt = NbtWriter.Write("", root);
                        chunks[lx + lz * 32] = Zlib.Compress(nbt, 0, nbt.Length);
                        expected[((long)cx << 32) | (uint)cz] = sections;
                    }
                    JavaAnvil.WriteRegion(Path.Combine(world, "region", "r." + rx + "." + rz + ".mca"), chunks, 1);
                }
            D data0 = new D(); data0["LevelName"] = "Round Trip"; data0["RandomSeed"] = 424242L; data0["SpawnX"] = 5; data0["SpawnY"] = 64; data0["SpawnZ"] = -5; data0["GameType"] = 1;
            data0["Time"] = 123456L; data0["DayTime"] = 654321L; data0["SizeOnDisk"] = 987L; data0["LastPlayed"] = 1600000000000L;
            data0["version"] = 19133; data0["rainTime"] = 4321; data0["thunderTime"] = 8765; data0["raining"] = (sbyte)1; data0["thundering"] = (sbyte)1;
            data0["clearWeatherTime"] = 77; data0["generatorName"] = "largeBiomes"; data0["generatorVersion"] = 5; data0["MapFeatures"] = (sbyte)0;
            data0["initialized"] = (sbyte)1; data0["hardcore"] = (sbyte)1; data0["DifficultyLocked"] = (sbyte)1; data0["allowCommands"] = (sbyte)1; data0["Difficulty"] = (sbyte)3;
            { D v = new D(); v["Id"] = 1343; v["Name"] = "1.12.2"; data0["Version"] = v; }

            // a map: every colour the console knows, and one it does not (crimson nylium, 52)
            byte[] colours = new byte[16384];
            for (int i = 0; i < colours.Length; i++) colours[i] = (byte)(i % 208);
            colours[5] = 52 * 4 + 2;
            D map = new D(); map["dimension"] = (sbyte)-1; map["xCenter"] = 64; map["zCenter"] = -64; map["scale"] = (sbyte)2; map["trackingPosition"] = (sbyte)1;
            map["unlimitedTracking"] = (sbyte)0; map["width"] = (short)128; map["height"] = (short)128; map["colors"] = colours;
            D mroot = new D(); mroot["data"] = map;
            Directory.CreateDirectory(Path.Combine(world, "data"));
            File.WriteAllBytes(Path.Combine(world, "data", "map_3.dat"), NbtWriter.Gzip(NbtWriter.Write("", mroot)));
            D lroot = new D(); lroot["Data"] = data0;
            File.WriteAllBytes(Path.Combine(world, "level.dat"), NbtWriter.Gzip(NbtWriter.Write("", lroot)));
            return expected;
        }

        private static Dictionary<long, D> ReadJavaWorld(string world)
        {
            Dictionary<long, D> result = new Dictionary<long, D>();
            string dir = Path.Combine(world, "region");
            if (!Directory.Exists(dir)) return result;
            foreach (string file in Directory.GetFiles(dir, "*.mca"))
            {
                if (string.Equals(Path.GetFileName(file), GrfSigns.RegionFileName, StringComparison.OrdinalIgnoreCase)) continue;  // the hidden game-rule chunk, not world terrain
                byte[] d = File.ReadAllBytes(file);
                for (int i = 0; i < 1024; i++)
                {
                    uint entry = BE.U32(d, i * 4);
                    if (entry == 0) continue;
                    int off = (int)(entry >> 8) * 4096;
                    int length = (int)BE.U32(d, off);
                    D chunk = new NBTReader(Zlib.Decompress(d, off + 5, length - 1, 0)).Parse();
                    D level = N.Comp(chunk, "Level") ?? chunk;
                    result[((long)N.Int(level, "xPos", 0) << 32) | (uint)N.Int(level, "zPos", 0)] = chunk;
                }
            }
            return result;
        }

        /// <summary>Full pipeline: a console save's game rule file survives console -> Java -> console through the hidden signs.</summary>
        private static void TestGrfEndToEnd(string temp, ConsolePlatform[] platforms)
        {
            ConsolePlatform platform = platforms[0];

            // make a console save from a small Java world
            string java = Path.Combine(temp, "grf_e2e_java");
            WriteLegacyWorld(java);
            string consoleA = Path.Combine(temp, "grf_e2e_cA");
            if (!JavaToConsoleSave.Convert(java, platform, consoleA)) { Check(false, "e2e: Java -> console"); return; }

            ConsoleSave a = ConsoleSave.Load(Path.Combine(consoleA, "extracted_files"), platform, null);
            SaveEntry grfA = a.Find(GameRulesFile.FileName);
            byte[] bodyA = grfA != null ? GameRulesFile.ReadBody(grfA.Data, platform) : null;
            Check(bodyA != null, "e2e: the first console save has a requiredGameRules.grf");

            // console -> Java (writes the hidden signs + the sidecar file)
            string javaMid = Path.Combine(temp, "grf_e2e_javaMid");
            Check(ConsoleToJava.Convert(Path.Combine(consoleA, "extracted_files"), platform, javaMid, false), "e2e: console -> Java");
            Check(File.Exists(Path.Combine(javaMid, "region", GrfSigns.RegionFileName)), "e2e: the Java world holds the hidden game-rule chunk");
            Check(GrfSigns.ReadFromWorld(javaMid) != null, "e2e: the hidden signs are readable in the Java world");

            // Java -> console again: the game rule file must come back, rebuilt from the signs
            string consoleB = Path.Combine(temp, "grf_e2e_cB");
            Check(JavaToConsoleSave.Convert(javaMid, platform, consoleB), "e2e: Java -> console again");
            ConsoleSave b = ConsoleSave.Load(Path.Combine(consoleB, "extracted_files"), platform, null);
            SaveEntry grfB = b.Find(GameRulesFile.FileName);
            byte[] bodyB = grfB != null ? GameRulesFile.ReadBody(grfB.Data, platform) : null;
            Check(bodyB != null && bodyA != null && Same(bodyA, bodyB), "e2e: the requiredGameRules.grf after the round trip is the same as before");
        }

        /// <summary>requiredGameRules.grf hidden on signs inside a Java world and read back, byte for byte.</summary>
        private static void TestGrfSigns(string temp, ConsolePlatform[] platforms)
        {
            // small and large bodies, including bytes that would break a naive text store
            foreach (int size in new[] { 1, 200, 1024, 4096 })
            {
                byte[] body = new byte[size];
                new Random(size * 31 + 7).NextBytes(body);
                byte[] back = GrfSigns.Decode(GrfSigns.Encode(body));
                Check(back != null && Same(back, body), "GRF " + size + " B encodes to signs and decodes back");
            }

            // a real body: hide it in a Java world folder, read it back, rebuild the file for every console
            byte[] real = GameRulesFile.EmptyBody();
            string world = Path.Combine(temp, "grf_world");
            Directory.CreateDirectory(world);
            Check(GrfSigns.WriteToWorld(world, real), "the hidden game-rule chunk is written into the world");
            Check(File.Exists(Path.Combine(world, "region", GrfSigns.RegionFileName)), "the hidden chunk lands in its own far-away region file");

            byte[] recovered = GrfSigns.ReadFromWorld(world);
            Check(recovered != null && Same(recovered, real), "the game rule body is read back out of the world's signs unchanged");

            foreach (ConsolePlatform p in platforms)
            {
                byte[] file = GameRulesFile.Build(recovered, p);
                byte[] bodyBack = GameRulesFile.ReadBody(file, p);
                Check(bodyBack != null && Same(bodyBack, real), Platforms.Name(p) + ": the restored signs rebuild a valid " + GameRulesFile.FileName);
            }

            // a deep scan (used when a re-saved world may have moved the chunk) also finds the hidden signs
            byte[] other = GrfSigns.ReadFromWorld(world, true);
            Check(other != null && Same(other, real), "a full region scan also finds the hidden signs");
        }

        /// <summary>The Java owner's player (position, survival stats, inventory) is carried onto the console level.dat player.</summary>
        private static void TestPlayerCopy(string temp)
        {
            string world = Path.Combine(temp, "player_in");
            Directory.CreateDirectory(world);

            // a Java level.dat with a Player: position, look, survival stats and an inventory (incl. armor and an off-hand item)
            D player = new D();
            player["Pos"] = new List<object> { 10.5, 65.0, -20.5 };
            player["Rotation"] = new List<object> { 90.0f, -12.0f };
            player["Motion"] = new List<object> { 0.0, 0.0, 0.0 };
            player["Health"] = 17.5f;
            player["foodLevel"] = 7;
            player["foodSaturationLevel"] = 2.5f;
            player["XpLevel"] = 30;
            player["XpTotal"] = 1395;
            player["SelectedItemSlot"] = 3;
            D main = new D(); main["Slot"] = (sbyte)0; main["id"] = "minecraft:diamond"; main["Count"] = (sbyte)5;
            D boots = new D(); boots["Slot"] = (sbyte)100; boots["id"] = "minecraft:stone"; boots["Count"] = (sbyte)1;
            D offhand = new D(); offhand["Slot"] = (sbyte)(-106); offhand["id"] = "minecraft:stick"; offhand["Count"] = (sbyte)1;
            player["Inventory"] = new List<object> { main, boots, offhand };

            D data = new D();
            data["LevelName"] = "Player World";
            data["DataVersion"] = 1343;                        // 1.12: item ids already match the console
            data["GameType"] = 0;
            data["SpawnX"] = 0; data["SpawnY"] = 64; data["SpawnZ"] = 0;
            data["Player"] = player;
            D lroot = new D(); lroot["Data"] = data;
            File.WriteAllBytes(Path.Combine(world, "level.dat"), NbtWriter.Gzip(NbtWriter.Write("", lroot)));

            D consoleData = N.Comp(NbtWriter.ReadFile(JavaToConsoleSave.BuildLevelDat(world, 0, null)), "Data");
            Check(consoleData != null && N.Int(consoleData, "SpawnX", 0) == 10 && N.Int(consoleData, "SpawnY", 0) == 65 && N.Int(consoleData, "SpawnZ", 0) == -21,
                  "console spawn is the Java owner's player position");

            D cp = N.Comp(consoleData, "Player");
            List<object> cpos = cp == null ? null : N.Get(cp, "Pos") as List<object>;
            Check(cp != null && cpos != null && cpos.Count == 3 && Math.Abs(Convert.ToDouble(cpos[0]) - 10.5) < 1e-6 && Math.Abs(Convert.ToDouble(cpos[2]) + 20.5) < 1e-6,
                  "console player keeps the Java position");
            Check(cp != null && Math.Abs(Convert.ToSingle(N.Get(cp, "Health")) - 17.5f) < 1e-4 && N.Int(cp, "foodLevel", -1) == 7 && N.Int(cp, "XpLevel", -1) == 30 && N.Int(cp, "SelectedItemSlot", -1) == 3,
                  "console player keeps Health, foodLevel, XP and the selected slot");

            List<object> inv = cp == null ? null : N.Get(cp, "Inventory") as List<object>;
            bool hasDiamond = inv != null && inv.OfType<D>().Any(it => N.Str(it, "id") == "minecraft:diamond" && N.Int(it, "Count", 0) == 5 && N.Int(it, "Slot", -1) == 0);
            bool hasArmor = inv != null && inv.OfType<D>().Any(it => N.Int(it, "Slot", -1) == 100);
            bool droppedOffhand = inv != null && inv.OfType<D>().All(it => N.Int(it, "Slot", 0) != -106);
            Check(inv != null && inv.Count == 2 && hasDiamond && hasArmor && droppedOffhand,
                  "console player inventory keeps the main and armor items and drops the off-hand the console has no slot for");
        }

        private static void TestWorldRoundTrip(string temp, ConsolePlatform[] platforms)
        {
            string java = Path.Combine(temp, "java_in");
            Dictionary<long, byte[][]> expected = WriteLegacyWorld(java);

            // Java -> first platform -> ... -> last platform -> Java
            string current = Path.Combine(temp, "c0");
            Check(JavaToConsoleSave.Convert(java, platforms[0], current), "Java -> " + Platforms.Name(platforms[0]));
            ConsolePlatform at = platforms[0];
            List<ConsolePlatform> route = platforms.Skip(1).Concat(new[] { platforms[0] }).ToList();
            int step = 1;
            ConsoleSave first = ConsoleSave.Load(Path.Combine(current, "extracted_files"), at, null);
            foreach (ConsolePlatform to in route)
            {
                string next = Path.Combine(temp, "c" + step++);
                Check(ConsoleToConsole.Convert(Path.Combine(current, "extracted_files"), at, to, next), Platforms.Name(at) + " -> " + Platforms.Name(to));
                current = next; at = to;
            }
            ConsoleSave last = ConsoleSave.Load(Path.Combine(current, "extracted_files"), at, null);
            bool identical = first.Files.Count == last.Files.Count;
            foreach (SaveEntry f in first.Files) { SaveEntry g = last.Find(f.Name); if (g == null || !Same(g.Data, f.Data)) identical = false; }
            Check(identical, "after a full circle through every platform the save is byte for byte the same");

            Dictionary<string, object> level = last.LevelData();
            Check(level != null && N.Str(level, "LevelName") == "Round Trip" && N.Long(level, "RandomSeed", 0) == 0L && N.Int(level, "SpawnX", 0) == 5 && N.Int(level, "XZSize", 0) == 54,
                  "console level.dat carries name and spawn, with the seed removed (0)");
            Check(N.Long(level, "Time", 0) == 123456L && N.Long(level, "DayTime", 0) == 654321L && N.Long(level, "SizeOnDisk", 0) == 987L &&
                  N.Int(level, "rainTime", 0) == 4321 && N.Int(level, "thunderTime", 0) == 8765 && N.Int(level, "raining", 0) == 1 && N.Int(level, "thundering", 0) == 1 &&
                  N.Int(level, "clearWeatherTime", 0) == 77 && N.Str(level, "generatorName") == "largeBiomes" && N.Int(level, "generatorVersion", 0) == 5 &&
                  N.Int(level, "MapFeatures", 1) == 0 && N.Int(level, "initialized", 0) == 1,
                  "console level.dat: the fixed values are the Java world's own");
            Check(N.Long(level, "LastPlayed", -1) == 0 && N.Int(level, "version", 0) == 19132, "console level.dat: LastPlayed is 0 and version is Java's minus one");
            Check(N.Int(level, "hardcore", 0) == 1 && N.Int(level, "DifficultyLocked", 0) == 1 && N.Int(level, "allowCommands", 0) == 1 &&
                  N.Int(level, "GameType", 0) == 1 && N.Int(level, "Difficulty", 0) == 3 && N.Int(level, "SpawnY", 0) == 64 && N.Int(level, "SpawnZ", 0) == -5,
                  "console level.dat: hardcore, locked difficulty, commands, game mode, difficulty and spawn follow Java");

            D chosen = N.Comp(NbtWriter.ReadFile(JavaToConsoleSave.BuildLevelDat(java, 0, new JavaToConsoleSave.Options { Spawn = new[] { 100, 70, -200 }, GameType = 0, Difficulty = 1 })), "Data");
            Check(N.Int(chosen, "SpawnX", 0) == 100 && N.Int(chosen, "SpawnY", 0) == 70 && N.Int(chosen, "SpawnZ", 0) == -200 && N.Int(chosen, "GameType", 9) == 0 && N.Int(chosen, "Difficulty", 9) == 1 &&
                  N.Long(chosen, "Time", 0) == 123456L && N.Int(chosen, "hardcore", 0) == 1,
                  "spawn, game mode and difficulty can be chosen; nothing else changes");

            foreach (ConsoleSave s0 in new[] { first, last })
            {
                SaveEntry grf = s0.Find(GameRulesFile.FileName);
                Check(grf != null && Same(GameRulesFile.ReadBody(grf.Data, s0 == first ? platforms[0] : at), GameRulesFile.BuildBody(s0.LevelData())), "the save has " + GameRulesFile.FileName + " with the world's spawn and seed");
                SaveEntry mapEntry = s0.Find("data/map_3.dat");
                D cm = mapEntry == null ? null : N.Comp(NbtWriter.ReadFile(mapEntry.Data), "data");
                byte[] cc = N.Get(cm, "colors") as byte[];
                Check(cm != null && mapEntry.Data[0] == 10 && N.Int(cm, "dimension", 0) == -1 && N.Int(cm, "xCenter", 0) == 64 && N.Int(cm, "zCenter", 0) == -64 && N.Int(cm, "scale", 0) == 2 &&
                      cc != null && cc.Length == 16384 && cc[5] == 28 * 4 + 2 && cc[6] == 6 && cc[207] == 207,
                      "the save has the map (data/map_3.dat), newer colours replaced");
            }

            // back to Java with block ids: must be the very blocks that went in
            string javaOut = Path.Combine(temp, "java_out");
            Check(ConsoleToJava.Convert(Path.Combine(current, "extracted_files"), at, javaOut, false), "console -> Java (old)");
            Dictionary<long, D> chunks = ReadJavaWorld(javaOut);
            Check(chunks.Count == expected.Count, "all " + expected.Count + " chunks arrive (" + chunks.Count + ")");
            int wrong = 0, chests = 0, biomeErrors = 0;
            foreach (KeyValuePair<long, byte[][]> kv in expected)
            {
                D chunk;
                if (!chunks.TryGetValue(kv.Key, out chunk)) { wrong++; continue; }
                D lv = N.Comp(chunk, "Level");
                Dictionary<int, D> bySection = new Dictionary<int, D>();
                foreach (D s in N.List(lv, "Sections").OfType<D>()) bySection[N.Int(s, "Y", 0)] = s;
                for (int sy = 0; sy < 6; sy++)
                {
                    D s;
                    bySection.TryGetValue(sy, out s);
                    byte[] ids = s == null ? new byte[4096] : (byte[])s["Blocks"], data = s == null ? new byte[2048] : (byte[])s["Data"];
                    if (!Same(ids, kv.Value[sy * 2]) || !Same(data, kv.Value[sy * 2 + 1])) wrong++;
                }
                List<object> tiles = N.List(lv, "TileEntities");
                if (tiles != null && tiles.OfType<D>().Any(t => N.Str(t, "id") == "minecraft:chest" && N.List(t, "Items") != null && N.List(t, "Items").Count == 1 &&
                                                               N.Str((D)N.List(t, "Items")[0], "id") == "minecraft:wool" && N.Int((D)N.List(t, "Items")[0], "Damage", 0) == 14)) chests++;
                byte[] biomes = N.Get(lv, "Biomes") as byte[];
                if (!Same(biomes, kv.Value[30])) biomeErrors++;
            }
            Check(wrong == 0, "every block id and data value is back unchanged (" + wrong + " section(s) differ)");
            Check(chests == expected.Count, "chests keep their items (" + chests + " of " + expected.Count + ")");
            Check(biomeErrors == 0, "biomes survive the round trip");
            D jl = N.Comp(NbtWriter.ReadFile(File.ReadAllBytes(Path.Combine(javaOut, "level.dat"))), "Data");
            Check(N.Str(jl, "LevelName") == "Round Trip" && N.Long(jl, "RandomSeed", 0) == 0L && N.Int(jl, "GameType", 0) == 1 && N.Str(jl, "generatorName") == "flat",
                  "Java level.dat carries name and game mode, seed removed (0) and a void superflat generator so no seed terrain generates");
            string mapOut = Path.Combine(javaOut, "data", "map_3.dat");
            D jm = File.Exists(mapOut) ? N.Comp(NbtWriter.ReadFile(File.ReadAllBytes(mapOut)), "data") : null;
            byte[] jc = N.Get(jm, "colors") as byte[];
            Check(jm != null && N.Int(jm, "dimension", 0) == -1 && N.Int(jm, "xCenter", 0) == 64 && N.Int(jm, "scale", 0) == 2 && jc != null && jc.Length == 16384 && jc[207] == 207 &&
                  File.Exists(Path.Combine(javaOut, "data", "idcounts.dat")), "the map comes back to Java (data\\map_3.dat, idcounts.dat)");
        }

        // ------------------------------------------------------------------
        //  Console tiles -> Java names
        // ------------------------------------------------------------------

        private static void Tile(byte[] blocks, int x, int y, int z, int id, int data, bool wet = false)
        {
            int v = id << 4 | data | (wet ? 0x8000 : 0);
            int o = ((x * 16 + z) * 256 + y) * 2;
            blocks[o] = (byte)v; blocks[o + 1] = (byte)(v >> 8);
        }

        private static D TileEntity(string id, int x, int y, int z, params object[] more)
        {
            D d = new D();
            d["id"] = id; d["x"] = x; d["y"] = y; d["z"] = z;
            for (int i = 0; i + 1 < more.Length; i += 2) d[(string)more[i]] = more[i + 1];
            return d;
        }

        private static void TestNewFormat(string temp)
        {
            string db = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BlocksV2.json");
            if (!File.Exists(db)) { Check(false, "BlocksV2.json is next to the program"); return; }

            byte[] blocks = new byte[131072], liquid = new byte[131072];
            List<object> tiles = new List<object>();
            for (int x = 0; x < 16; x++) for (int z = 0; z < 16; z++) { Tile(blocks, x, 0, z, 7, 0); Tile(blocks, x, 1, z, 1, 0); Tile(blocks, x, 2, z, 2, 0); }
            int y0 = 3;
            Tile(blocks, 0, y0, 0, 64, 3); Tile(blocks, 0, y0 + 1, 0, 64, 9);                       // oak door: north, closed, hinge right
            Tile(blocks, 1, y0, 0, 71, 4 | 1); Tile(blocks, 1, y0 + 1, 0, 71, 8 | 2);               // iron door: south, open, powered
            Tile(blocks, 2, y0, 0, 26, 0); tiles.Add(TileEntity("minecraft:bed", 2, y0, 0, "color", 11));
            Tile(blocks, 3, y0, 0, 176, 4); tiles.Add(TileEntity("minecraft:banner", 3, y0, 0, "Base", 14));
            Tile(blocks, 4, y0, 0, 144, 1); tiles.Add(TileEntity("minecraft:skull", 4, y0, 0, "SkullType", (sbyte)4, "Rot", (sbyte)9));
            Tile(blocks, 5, y0, 0, 144, 3); tiles.Add(TileEntity("minecraft:skull", 5, y0, 0, "SkullType", (sbyte)3, "Rot", (sbyte)0));
            Tile(blocks, 6, y0, 0, 140, 0); tiles.Add(TileEntity("minecraft:flower_pot", 6, y0, 0, "Item", 38, "Data", 2));
            Tile(blocks, 7, y0, 0, 25, 0); tiles.Add(TileEntity("minecraft:noteblock", 7, y0, 0, "note", (sbyte)17));
            Tile(blocks, 8, y0, 0, 175, 4); Tile(blocks, 8, y0 + 1, 0, 175, 10);                    // rose bush
            Tile(blocks, 9, y0, 0, 53, 2, true);                                                    // waterlogged oak stairs
            Tile(blocks, 10, y0, 0, 0, 0, true);                                                    // water without a block
            Tile(blocks, 11, y0, 0, 18, 0); Tile(blocks, 12, y0, 0, 18, 4);                         // leaves: natural, player placed
            Tile(blocks, 13, y0, 0, 85, 0); Tile(blocks, 14, y0, 0, 85, 0);                         // two fences
            Tile(blocks, 15, y0, 0, 54, 3); tiles.Add(TileEntity("minecraft:chest", 15, y0, 0, "Items", new List<object> { Item("minecraft:wool", 3, 14, 5), Item("minecraft:diamond_sword", 1, 7, 0) }));
            Tile(blocks, 0, y0, 1, 78, 0); Tile(blocks, 0, 2, 1, 2, 0);                             // snow layer on grass
            Tile(blocks, 1, y0, 1, 63, 12); tiles.Add(TileEntity("minecraft:sign", 1, y0, 1, "Text1", "He said \"hi\"", "Text2", "", "Text3", "", "Text4", ""));
            Tile(blocks, 2, y0, 1, 9, 0); Tile(blocks, 3, y0, 1, 8, 3); Tile(blocks, 4, y0, 1, 35, 14); Tile(blocks, 5, y0, 1, 17, 9);

            D level = new D();
            level["xPos"] = 0; level["zPos"] = 0; level["LastUpdate"] = 1L; level["InhabitedTime"] = 0L;
            level["Blocks"] = blocks; level["Liquid"] = liquid;
            level["SkyLight"] = new byte[32768]; level["BlockLight"] = new byte[32768]; level["HeightMap"] = new byte[256];
            byte[] biomes = new byte[256]; for (int i = 0; i < 256; i++) biomes[i] = 2;
            level["Biomes"] = biomes; level["TerrainPopulatedFlags"] = (short)2046;
            level["Entities"] = new List<object>(); level["TileEntities"] = tiles; level["TileTicks"] = new List<object>();
            D root = new D(); root["Level"] = level;
            bool patterns = AquaticChunkCompiler.ApplyTemplatePatterns;
            AquaticChunkCompiler.ApplyTemplatePatterns = false;
            byte[] raw;
            try { raw = AquaticChunkCompiler.CompileToAquatic(root); } finally { AquaticChunkCompiler.ApplyTemplatePatterns = patterns; }

            ConsoleSave save = new ConsoleSave();
            RegionChunk rc = new RegionChunk { Index = 0, DecSize = raw.Length, Stream = ConsoleRle.Encode(raw) };
            save.Put("r.0.0.mcr", ConsoleRegion.Write(new[] { rc }, ConsolePlatform.WiiU, null));
            save.Put("level.dat", JavaToConsoleSave.BuildLevelDat(temp, 0));
            string consoleDir = Path.Combine(temp, "names_console");
            save.Write(consoleDir, ConsolePlatform.WiiU, true, null, null);

            string javaDir = Path.Combine(temp, "names_java");
            Check(ConsoleToJava.Convert(Path.Combine(consoleDir, "extracted_files"), ConsolePlatform.WiiU, javaDir, true), "console -> Java (new)");
            Dictionary<long, D> chunks = ReadJavaWorld(javaDir);
            D chunk;
            if (!chunks.TryGetValue(0, out chunk)) { Check(false, "the chunk is in the Java world"); return; }
            Check(N.Int(chunk, "DataVersion", 0) == ConsoleToJava.NewDataVersion, "DataVersion of Java 1.16.5");
            D lv = N.Comp(chunk, "Level");
            Check(N.Str(lv, "Status") == "full" && (N.Get(lv, "Biomes") as int[]) != null && ((int[])N.Get(lv, "Biomes")).Length == 1024 && ((int[])N.Get(lv, "Biomes"))[500] == 2, "status and biomes");

            // unpack section 0
            D section = N.List(lv, "Sections").OfType<D>().First(s => N.Int(s, "Y", -1) == 0);
            List<object> palette = N.List(section, "Palette");
            long[] packed = (long[])section["BlockStates"];
            int bits = 4; while ((1 << bits) < palette.Count) bits++;
            int perLong = 64 / bits;
            Check(packed.Length == (4096 + perLong - 1) / perLong, "block state array has the length Java 1.16 expects");
            Func<int, int, int, string> at = (x, y, z) =>
            {
                int i = y << 8 | z << 4 | x;
                D p = (D)palette[(int)(((ulong)packed[i / perLong] >> ((i % perLong) * bits)) & ((1UL << bits) - 1))];
                D props = N.Comp(p, "Properties");
                string name = ((string)p["Name"]).Substring(10);
                return props == null ? name : name + "[" + string.Join(",", props.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key + "=" + k.Value)) + "]";
            };
            Action<int, int, int, string> expect = (x, y, z, want) => Check(at(x, y, z) == want, "block at " + x + "," + y + "," + z + ": expected " + want + ", got " + at(x, y, z));

            expect(0, 0, 0, "bedrock"); expect(0, 1, 0, "stone"); expect(5, 2, 5, "grass_block[snowy=false]"); expect(0, 2, 1, "grass_block[snowy=true]");
            expect(0, y0, 0, "oak_door[facing=north,half=lower,hinge=right,open=false,powered=false]");
            expect(0, y0 + 1, 0, "oak_door[facing=north,half=upper,hinge=right,open=false,powered=false]");
            expect(1, y0, 0, "iron_door[facing=south,half=lower,hinge=left,open=true,powered=true]");
            expect(1, y0 + 1, 0, "iron_door[facing=south,half=upper,hinge=left,open=true,powered=true]");
            Check(at(2, y0, 0).StartsWith("blue_bed["), "bed colour from its tile entity: " + at(2, y0, 0));
            Check(at(3, y0, 0) == "orange_banner[rotation=4]", "banner colour from its tile entity: " + at(3, y0, 0));
            expect(4, y0, 0, "creeper_head[rotation=9]");
            expect(5, y0, 0, "player_wall_head[facing=south]");
            expect(6, y0, 0, "potted_allium");
            expect(7, y0, 0, "note_block[note=17,powered=false]");
            expect(8, y0, 0, "rose_bush[half=lower]"); expect(8, y0 + 1, 0, "rose_bush[half=upper]");
            Check(at(9, y0, 0).StartsWith("oak_stairs[") && at(9, y0, 0).Contains("waterlogged=true") && at(9, y0, 0).Contains("facing=south"), "waterlogged stairs: " + at(9, y0, 0));
            expect(10, y0, 0, "water[level=0]");
            expect(11, y0, 0, "oak_leaves[distance=1,persistent=false]");
            Check(at(12, y0, 0).StartsWith("oak_leaves[") && at(12, y0, 0).Contains("persistent=true"), "player placed leaves stay persistent: " + at(12, y0, 0));
            expect(13, y0, 0, "oak_fence");
            expect(15, y0, 0, "chest[facing=south]");
            expect(1, y0, 1, "oak_sign[rotation=12]");
            expect(2, y0, 1, "water[level=0]"); expect(3, y0, 1, "water[level=3]"); expect(4, y0, 1, "red_wool"); expect(5, y0, 1, "spruce_log[axis=z]");

            D upgrade = N.Comp(lv, "UpgradeData");
            int[] indices = upgrade == null ? null : N.Get(N.Comp(upgrade, "Indices"), "0") as int[];
            Check(indices != null && indices.Contains(y0 << 8 | 13) && indices.Contains(y0 << 8 | 14) && indices.Contains(y0 << 8 | 15) && indices.Contains(y0 << 8 | 9),
                  "fences, stairs and chests are listed for Java's connection update");

            List<D> javaTiles = N.List(lv, "TileEntities").OfType<D>().ToList();
            D chest = javaTiles.FirstOrDefault(t => N.Str(t, "id") == "minecraft:chest");
            List<object> items = chest == null ? null : N.List(chest, "Items");
            Check(items != null && items.Count == 2 && N.Str((D)items[0], "id") == "minecraft:red_wool" && N.Int((D)items[0], "Count", 0) == 3 && N.Int((D)items[0], "Slot", 0) == 5,
                  "chest item: wool with Damage 14 becomes red_wool");
            D sword = items == null || items.Count < 2 ? null : (D)items[1];
            Check(sword != null && N.Str(sword, "id") == "minecraft:diamond_sword" && N.Int(N.Comp(sword, "tag"), "Damage", 0) == 7 &&
                  N.List(N.Comp(sword, "tag"), "Enchantments") != null && N.Str((D)N.List(N.Comp(sword, "tag"), "Enchantments")[0], "id") == "minecraft:sharpness",
                  "chest item: sword keeps its wear and gets named enchantments");
            D signTile = javaTiles.FirstOrDefault(t => N.Str(t, "id") == "minecraft:sign");
            Check(signTile != null && N.Str(signTile, "Text1") == "{\"text\":\"He said \\\"hi\\\"\"}", "sign text becomes a JSON text component: " + (signTile == null ? "" : N.Str(signTile, "Text1")));
            Check(!javaTiles.Any(t => N.Str(t, "id") == "minecraft:flower_pot" || N.Str(t, "id") == "minecraft:noteblock"), "flower pot and note block need no block entity in the new format");
        }

        private static D Item(string id, int count, int damage, int slot)
        {
            D d = new D();
            d["Slot"] = (sbyte)slot; d["id"] = id; d["Damage"] = (short)damage; d["Count"] = (sbyte)count;
            if (id.EndsWith("sword"))
            {
                D tag = new D(), e = new D();
                e["id"] = (short)16; e["lvl"] = (short)2;
                tag["ench"] = new List<object> { e };
                d["tag"] = tag;
            }
            return d;
        }
    }
}
