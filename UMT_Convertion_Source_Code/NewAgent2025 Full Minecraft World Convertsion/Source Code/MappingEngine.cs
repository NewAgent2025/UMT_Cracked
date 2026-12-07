using System;
using System.IO;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ConsoleNbtConverter
{
    public class ItemMappingRule
    {
        public string PcItem { get; set; }
        public string ConsoleItem { get; set; }
        public string JavaData { get; set; }
        public string ConsoleData { get; set; }
    }

    // =====================================================================
    //  Small, dependency-free JSON reader (works on .NET Framework and .NET Core).
    //  Tolerates comments and trailing commas so hand-edited database files still load.
    // =====================================================================
    internal static class MiniJson
    {
        public static object Parse(string text)
        {
            int pos = 0;
            SkipWs(text, ref pos);
            object value = ReadValue(text, ref pos);
            SkipWs(text, ref pos);
            if (pos < text.Length) throw new FormatException("Unexpected trailing content at " + pos);
            return value;
        }

        private static void SkipWs(string s, ref int p)
        {
            while (p < s.Length)
            {
                char c = s[p];
                if (char.IsWhiteSpace(c) || c == '﻿') { p++; continue; }
                if (c == '/' && p + 1 < s.Length && s[p + 1] == '/')
                {
                    while (p < s.Length && s[p] != '\n') p++;
                    continue;
                }
                if (c == '/' && p + 1 < s.Length && s[p + 1] == '*')
                {
                    int end = s.IndexOf("*/", p + 2, StringComparison.Ordinal);
                    p = end == -1 ? s.Length : end + 2;
                    continue;
                }
                break;
            }
        }

        private static object ReadValue(string s, ref int p)
        {
            if (p >= s.Length) throw new FormatException("Unexpected end of JSON");
            char c = s[p];
            if (c == '{') return ReadObject(s, ref p);
            if (c == '[') return ReadArray(s, ref p);
            if (c == '"') return ReadString(s, ref p);

            int start = p;
            while (p < s.Length && ",]} \t\r\n".IndexOf(s[p]) == -1) p++;
            string token = s.Substring(start, p - start);
            if (token == "true") return true;
            if (token == "false") return false;
            if (token == "null") return null;
            double dummy;
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out dummy)) return token; // keep raw text
            throw new FormatException("Unexpected token '" + token + "' at " + start);
        }

        private static Dictionary<string, object> ReadObject(string s, ref int p)
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            p++; // {
            while (true)
            {
                SkipWs(s, ref p);
                if (p >= s.Length) throw new FormatException("Unterminated object");
                if (s[p] == '}') { p++; return dict; }
                if (s[p] == ',') { p++; continue; }
                if (s[p] != '"') throw new FormatException("Expected property name at " + p);
                string key = ReadString(s, ref p);
                SkipWs(s, ref p);
                if (p >= s.Length || s[p] != ':') throw new FormatException("Expected ':' at " + p);
                p++;
                SkipWs(s, ref p);
                dict[key] = ReadValue(s, ref p);
            }
        }

        private static List<object> ReadArray(string s, ref int p)
        {
            var list = new List<object>();
            p++; // [
            while (true)
            {
                SkipWs(s, ref p);
                if (p >= s.Length) throw new FormatException("Unterminated array");
                if (s[p] == ']') { p++; return list; }
                if (s[p] == ',') { p++; continue; }
                list.Add(ReadValue(s, ref p));
            }
        }

        private static string ReadString(string s, ref int p)
        {
            var sb = new StringBuilder();
            p++; // opening quote
            while (p < s.Length)
            {
                char c = s[p++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                if (p >= s.Length) break;
                char e = s[p++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (p + 4 <= s.Length)
                        {
                            sb.Append((char)Convert.ToInt32(s.Substring(p, 4), 16));
                            p += 4;
                        }
                        break;
                    default: sb.Append(e); break; // \" \\ \/
                }
            }
            throw new FormatException("Unterminated string");
        }

        /// <summary>
        /// Loads a database file and returns its records as flat string dictionaries.
        /// Accepts [ {...}, {...} ], { "anything": [ {...} ] } and { "a": {...}, "b": {...} }.
        /// If the file is not valid JSON at all, falls back to the old brace-scanning behaviour.
        /// </summary>
        public static List<Dictionary<string, string>> LoadRecords(string path)
        {
            string text = File.ReadAllText(path);
            var records = new List<Dictionary<string, string>>();
            try
            {
                CollectRecords(Parse(text), records);
                return records;
            }
            catch (FormatException)
            {
                Console.WriteLine("[Database] Warning: " + Path.GetFileName(path) + " is not strict JSON, using lenient scan.");
                return LenientScan(text);
            }
        }

        private static void CollectRecords(object node, List<Dictionary<string, string>> records)
        {
            var list = node as List<object>;
            if (list != null)
            {
                foreach (object o in list)
                {
                    var d = o as Dictionary<string, object>;
                    if (d != null) records.Add(Flatten(d));
                    else if (o is List<object>) CollectRecords(o, records);
                }
                return;
            }
            var dict = node as Dictionary<string, object>;
            if (dict != null)
            {
                // An object holding a list of objects is a container ({"blocks": [ {...}, ... ]});
                // an object with plain values is a record; an object of objects is a keyed collection.
                bool holdsRecordList = dict.Values.Any(v => v is List<object> && ((List<object>)v).Any(i => i is Dictionary<string, object>));
                bool hasScalar = dict.Values.Any(v => !(v is List<object>) && !(v is Dictionary<string, object>));
                if (!holdsRecordList && hasScalar) { records.Add(Flatten(dict)); return; }
                foreach (object v in dict.Values)
                {
                    if (v is List<object> || v is Dictionary<string, object>) CollectRecords(v, records);
                }
            }
        }

        private static Dictionary<string, string> Flatten(Dictionary<string, object> d)
        {
            var flat = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in d)
            {
                var sub = kv.Value as Dictionary<string, object>;
                if (sub != null)
                {
                    // {"properties": {"axis": "z"}} -> "axis=z"
                    flat[kv.Key] = string.Join(",", sub.Select(p => p.Key + "=" + (p.Value == null ? "" : Convert.ToString(p.Value, CultureInfo.InvariantCulture))));
                }
                else if (kv.Value is List<object>)
                {
                    flat[kv.Key] = string.Join(",", ((List<object>)kv.Value).Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)));
                }
                else if (kv.Value is bool)
                {
                    flat[kv.Key] = (bool)kv.Value ? "true" : "false";
                }
                else
                {
                    flat[kv.Key] = kv.Value == null ? null : Convert.ToString(kv.Value, CultureInfo.InvariantCulture);
                }
            }
            return flat;
        }

        private static List<Dictionary<string, string>> LenientScan(string content)
        {
            var records = new List<Dictionary<string, string>>();
            int index = 0;
            while ((index = content.IndexOf('{', index)) != -1)
            {
                int end = content.IndexOf('}', index);
                if (end == -1) break;
                string segment = content.Substring(index, end - index + 1);
                index = end + 1;

                var rec = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                int p = 0;
                while (true)
                {
                    int k1 = segment.IndexOf('"', p);
                    if (k1 == -1) break;
                    int k2 = segment.IndexOf('"', k1 + 1);
                    if (k2 == -1) break;
                    string key = segment.Substring(k1 + 1, k2 - k1 - 1);
                    int colon = segment.IndexOf(':', k2);
                    if (colon == -1) break;
                    int v1 = segment.IndexOf('"', colon);
                    if (v1 == -1) break;
                    int v2 = segment.IndexOf('"', v1 + 1);
                    if (v2 == -1) break;
                    rec[key] = segment.Substring(v1 + 1, v2 - v1 - 1);
                    p = v2 + 1;
                }
                if (rec.Count > 0) records.Add(rec);
            }
            return records;
        }
    }

    public static class MappingEngine
    {
        // One row of BlocksV2.json after normalisation.
        private class BlockVariant
        {
            public byte B0, B1;                                  // tile bytes in file order, waterlogged bit (0x80 of B1) removed
            public bool Waterlogged;                             // row is the waterlogged form of the block
            public SortedDictionary<string, string> Props;       // lower-case key -> lower-case value, never contains "waterlogged"
            public int Order;                                    // position in the file (later rows win ties)
        }

        private class BlockAlias
        {
            public string Target;
            public Dictionary<string, string> ForcedProps;
        }

        private const string WaterloggedKey = "waterlogged";
        private const byte WaterloggedBit = 0x80;                // bit 15 of the tile value = second byte, top bit

        private static readonly Dictionary<string, List<BlockVariant>> _blocks =
            new Dictionary<string, List<BlockVariant>>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> _resolveCache =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> _unmapped =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<ItemMappingRule> _itemRules = new List<ItemMappingRule>();

        // Other Java NAMES of a block that BlocksV2.json already has (renames between Java versions, and blocks Java
        // splits in two where the console has one). These are not look-alike replacements: a block the console does
        // not have is never turned into a different block, it becomes air. Only used when the database has no row
        // for the name itself, so adding the block to BlocksV2.json always wins.
        private static readonly Dictionary<string, BlockAlias> _aliases = BuildAliases();

        private static Dictionary<string, BlockAlias> BuildAliases()
        {
            var a = new Dictionary<string, BlockAlias>(StringComparer.OrdinalIgnoreCase);
            Action<string, string, string> add = (from, to, forced) =>
                a["minecraft:" + from] = new BlockAlias { Target = "minecraft:" + to, ForcedProps = forced == null ? null : new Dictionary<string, string>(ParseProperties(forced)) };

            add("cave_air", "air", null);
            add("void_air", "air", null);
            add("structure_void", "air", null);
            add("stone_slab", "smooth_stone_slab", null);            // console slab id 44:0 (1.13 called it stone_slab)
            add("short_grass", "grass", null);                       // renamed in 1.20.3
            add("grass_path", "dirt_path", null);
            add("dirt_path", "grass_path", null);
            add("kelp_plant", "kelp", "age=15");                     // console kelp is one block
            add("attached_melon_stem", "melon_stem", "age=7");
            add("attached_pumpkin_stem", "pumpkin_stem", "age=7");
            add("bubble_column", "water", "level=0");
            add("sign", "oak_sign", null);                           // 1.13 names
            add("wall_sign", "oak_wall_sign", null);

            // Older Java names (pre-1.13 "flattening") that can still turn up in exports from non-official tools or
            // very old / modded saves. BlocksV2.json stores the modern name, so these point the old name at it. They
            // are the SAME block under another name, never a look-alike swap: a block the console truly lacks still
            // becomes air.
            add("waterlily", "lily_pad", null);
            add("web", "cobweb", null);
            add("noteblock", "note_block", null);
            add("yellow_flower", "dandelion", null);
            add("red_flower", "poppy", null);
            add("hardened_clay", "terracotta", null);
            add("magma", "magma_block", null);
            add("slime", "slime_block", null);
            add("quartz_ore", "nether_quartz_ore", null);
            add("flowing_water", "water", null);
            add("stationary_water", "water", null);
            add("flowing_lava", "lava", null);
            add("stationary_lava", "lava", null);
            add("lit_furnace", "furnace", null);
            add("lit_redstone_lamp", "redstone_lamp", null);
            add("snow_layer", "snow", null);
            add("snow", "snow_block", null);                         // 1.12 "snow" = the full block (snow layer = "snow_layer")
            add("mycel", "mycelium", null);
            add("rails", "rail", null);

            // Signs and doors of woods the console (1.13) does not have as their own block: collapse to the oak form,
            // the closest thing the console has, keeping them a sign / door rather than dropping them.
            // (An alias is only consulted when BlocksV2.json has no row for the name itself, so a wood the console
            // really does have keeps its own sign.)
            string[] woods = { "spruce", "birch", "jungle", "acacia", "dark_oak", "crimson", "warped", "mangrove", "cherry", "bamboo" };
            foreach (string w in woods)
            {
                add(w + "_sign", "oak_sign", null);
                add(w + "_wall_sign", "oak_wall_sign", null);
                add(w + "_hanging_sign", "oak_sign", null);
                add(w + "_wall_hanging_sign", "oak_wall_sign", null);
            }
            return a;
        }

        // ------------------------------------------------------------------
        //  BLOCK DATABASE
        // ------------------------------------------------------------------

        public static int BlockDefinitionCount { get; private set; }

        public static void LoadDatabase(string jsonPath)
        {
            if (!File.Exists(jsonPath))
                throw new FileNotFoundException("Mapping database missing at: " + jsonPath);

            _blocks.Clear();
            _resolveCache.Clear();
            _unmapped.Clear();

            int count = 0, skipped = 0, order = 0;
            foreach (var rec in MiniJson.LoadRecords(jsonPath))
            {
                string name = Get(rec, "text_type") ?? Get(rec, "java_block") ?? Get(rec, "name");
                string hex = Get(rec, "type") ?? Get(rec, "console_hex") ?? Get(rec, "hex");
                if (string.IsNullOrWhiteSpace(name)) continue;

                hex = string.IsNullOrWhiteSpace(hex) ? "0000" : hex.Trim().ToUpperInvariant();
                if (hex.StartsWith("0X")) hex = hex.Substring(2);
                ushort parsed;
                if (hex.Length != 4 || !ushort.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed))
                {
                    skipped++;
                    Console.WriteLine("[Database] Skipping '" + name + "': invalid console value '" + hex + "'");
                    continue;
                }

                string cleanName = NormalizeName(name);
                var props = ParseProperties(Get(rec, "properties"));
                byte b0 = (byte)(parsed >> 8), b1 = (byte)(parsed & 0xFF);

                // A row is the waterlogged form when it says so, or when its value carries the waterlogged bit
                // (kelp, seagrass, "pickles=1" -> F090, ...). The bit itself is stored separately.
                bool flagged = (b1 & WaterloggedBit) != 0;
                string wl;
                bool waterlogged = props.TryGetValue(WaterloggedKey, out wl) ? wl == "true" : flagged;
                props.Remove(WaterloggedKey);

                var variant = new BlockVariant { B0 = b0, B1 = (byte)(b1 & ~WaterloggedBit), Waterlogged = waterlogged, Props = props, Order = order++ };

                List<BlockVariant> list;
                if (!_blocks.TryGetValue(cleanName, out list))
                {
                    list = new List<BlockVariant>();
                    _blocks[cleanName] = list;
                }
                // Same block + same properties defined twice: the later definition wins.
                string key = VariantKey(variant);
                int existing = list.FindIndex(v => VariantKey(v) == key);
                if (existing >= 0) list[existing] = variant; else list.Add(variant);
                count++;
            }

            // A property that has the same value in every row of a block cannot tell two rows apart
            // ("shape=straight" on stairs, "east=false" on fences, "locked=false" ...). It is dropped so a Java
            // state with another value (shape=inner_left) is not treated as a mismatch.
            foreach (var list in _blocks.Values)
            {
                var values = new Dictionary<string, HashSet<string>>();
                foreach (var v in list)
                    foreach (var kv in v.Props)
                    {
                        HashSet<string> set;
                        if (!values.TryGetValue(kv.Key, out set)) values[kv.Key] = set = new HashSet<string>();
                        set.Add(kv.Value);
                    }
                foreach (var kv in values)
                {
                    if (kv.Value.Count != 1) continue;
                    foreach (var v in list) v.Props.Remove(kv.Key);
                }
                // rows that became identical: keep the later one
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    string key = VariantKey(list[i]);
                    for (int j = i - 1; j >= 0; j--)
                        if (VariantKey(list[j]) == key) { list.RemoveAt(j); i--; }
                }
            }

            BlockDefinitionCount = count;
            Console.WriteLine("[Database] Successfully parsed " + count + " block definitions for " + _blocks.Count + " blocks" +
                              (skipped > 0 ? " (" + skipped + " skipped)" : "") + ".");
        }

        private static string Get(Dictionary<string, string> rec, string key)
        {
            string v;
            return rec.TryGetValue(key, out v) ? v : null;
        }

        public static string NormalizeName(string name)
        {
            string n = (name ?? "").Trim().ToLowerInvariant();
            if (n.Length > 0 && n.IndexOf(':') == -1) n = "minecraft:" + n;
            return n;
        }

        /// <summary>
        /// Understands every properties notation that has been used with this tool:
        ///   axis=z,half=top      (BlocksV2.json)
        ///   {"axis": "z"}        (old JSON-object style)
        ///   "axis, z, half, top" (old comma list style)
        /// </summary>
        public static SortedDictionary<string, string> ParseProperties(string raw)
        {
            var dict = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(raw)) return dict;

            string s = raw.Trim();
            if (s == "no_properties") return dict;
            if (s.StartsWith("{") && s.EndsWith("}")) s = s.Substring(1, s.Length - 2);
            s = s.Replace("\"", "").Trim();
            if (s.Length == 0) return dict;

            string[] parts = s.Split(',');
            bool keyValueStyle = parts.Any(p => p.IndexOf('=') != -1 || p.IndexOf(':') != -1);
            if (keyValueStyle)
            {
                foreach (string part in parts)
                {
                    int sep = part.IndexOf('=');
                    if (sep == -1) sep = part.IndexOf(':');
                    if (sep <= 0) continue;
                    string k = part.Substring(0, sep).Trim().ToLowerInvariant();
                    string v = part.Substring(sep + 1).Trim().ToLowerInvariant();
                    if (k.Length > 0) dict[k] = v;
                }
            }
            else
            {
                for (int i = 0; i + 1 < parts.Length; i += 2)
                {
                    string k = parts[i].Trim().ToLowerInvariant();
                    string v = parts[i + 1].Trim().ToLowerInvariant();
                    if (k.Length > 0) dict[k] = v;
                }
            }
            return dict;
        }

        private static string PropsToKey(IDictionary<string, string> props)
        {
            if (props == null || props.Count == 0) return "no_properties";
            return string.Join("|", props.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + ":" + kv.Value));
        }

        private static string VariantKey(BlockVariant v)
        {
            return PropsToKey(v.Props) + (v.Waterlogged ? "#wl" : "");
        }

        /// <summary>Kept for compatibility with the old API: "k:v|k:v" or "no_properties".</summary>
        public static string NormalizeRawProperties(string rawValue)
        {
            return PropsToKey(ParseProperties(rawValue));
        }

        /// <summary>True when the block (under this name or another name of the same block) has rows in BlocksV2.json.</summary>
        public static bool IsMapped(string javaName)
        {
            Dictionary<string, string> forced;
            return FindRows(NormalizeName(javaName), out forced) != null;
        }

        private static List<BlockVariant> FindRows(string name, out Dictionary<string, string> forcedProps)
        {
            forcedProps = null;
            List<BlockVariant> rows;
            if (_blocks.TryGetValue(name, out rows) && rows.Count > 0) return rows;

            BlockAlias alias;
            if (_aliases.TryGetValue(name, out alias) && _blocks.TryGetValue(alias.Target, out rows) && rows.Count > 0)
            {
                forcedProps = alias.ForcedProps;
                return rows;
            }
            return null;
        }

        private static bool TryInt(string s, out int value)
        {
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// Finds the console tile value (4 hex chars, file byte order) for a Java block state.
        ///
        /// 1. Rows of BlocksV2.json only list the properties the console cares about; Java properties a row does
        ///    not mention are ignored.
        /// 2. A row whose properties all agree with the Java state is an exact match; of several, the one that
        ///    names the most properties wins.
        /// 3. When no row agrees completely, the row with the fewest disagreeing properties is used; a number that
        ///    is merely a little off (age, distance, ...) counts less than a different word (facing, half, ...).
        /// 4. "waterlogged" never competes with the other properties. It only picks between the dry and the wet
        ///    form of the same state, and afterwards the waterlogged bit is set / cleared to match the Java state.
        /// 5. A block without any row is NEVER replaced by another block. It becomes air; when it was waterlogged
        ///    the air carries the waterlogged bit (= the water it stood in), exactly like main.lua. Set
        ///    UnknownWaterloggedKeepsWater to false to get plain air there too.
        /// </summary>
        public static bool UnknownWaterloggedKeepsWater = true;

        public static string ResolveHexValue(string javaName, IDictionary<string, string> javaProps)
        {
            string name = NormalizeName(javaName);

            var norm = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (javaProps != null)
            {
                foreach (var kv in javaProps)
                    norm[(kv.Key ?? "").Trim().ToLowerInvariant()] = (kv.Value ?? "").Trim().ToLowerInvariant();
            }

            string cacheKey = name + "#" + PropsToKey(norm);
            string cached;
            if (_resolveCache.TryGetValue(cacheKey, out cached)) return cached;

            string javaWl;
            bool hasWl = norm.TryGetValue(WaterloggedKey, out javaWl);
            bool wantWater = hasWl && javaWl == "true";

            byte b0 = 0, b1 = 0;
            Dictionary<string, string> forced;
            List<BlockVariant> variants = FindRows(name, out forced);
            if (variants != null)
            {
                if (forced != null) foreach (var kv in forced) norm[kv.Key] = kv.Value;

                BlockVariant best = null;
                int bestMismatch = int.MaxValue, bestMissing = int.MaxValue, bestMatched = -1, bestWl = int.MaxValue;
                double bestCost = double.MaxValue;

                foreach (var v in variants)
                {
                    int matched = 0, mismatched = 0, missing = 0;
                    double cost = 0;
                    foreach (var kv in v.Props)
                    {
                        string javaValue;
                        if (!norm.TryGetValue(kv.Key, out javaValue)) { missing++; continue; }
                        if (javaValue == kv.Value) { matched++; continue; }
                        mismatched++;
                        int a, b;
                        cost += TryInt(javaValue, out a) && TryInt(kv.Value, out b) ? Math.Min(0.99, 0.5 + Math.Abs(a - b) / 64.0) : 1.0;
                    }
                    int wlDisagree = v.Waterlogged == wantWater ? 0 : 1;

                    int cmp = mismatched.CompareTo(bestMismatch);
                    if (cmp == 0) cmp = cost.CompareTo(bestCost);
                    if (cmp == 0) cmp = missing.CompareTo(bestMissing);
                    if (cmp == 0) cmp = bestMatched.CompareTo(matched);
                    if (cmp == 0) cmp = wlDisagree.CompareTo(bestWl);
                    if (cmp == 0 && best != null) cmp = best.Order.CompareTo(v.Order);     // later row wins
                    if (cmp < 0)
                    {
                        best = v; bestMismatch = mismatched; bestCost = cost; bestMissing = missing; bestMatched = matched; bestWl = wlDisagree;
                    }
                }

                b0 = best.B0;
                b1 = best.B1;
                // blocks that are always under water on Java (kelp, seagrass) have no "waterlogged" property: keep the row's bit
                bool water = hasWl ? wantWater : best.Waterlogged;
                if (water) b1 |= WaterloggedBit;
            }
            else
            {
                Bump(_unmapped, name);
                if (wantWater && UnknownWaterloggedKeepsWater) b1 = WaterloggedBit;     // air + waterlogged bit: the water stays (same as main.lua)
            }

            string result = b0.ToString("X2") + b1.ToString("X2");
            _resolveCache[cacheKey] = result;
            return result;
        }

        private static void Bump(Dictionary<string, int> d, string key)
        {
            int n;
            d.TryGetValue(key, out n);
            d[key] = n + 1;
        }

        /// <summary>Old signature: normalized property string as produced by NormalizeRawProperties.</summary>
        public static string ResolveHexValue(string javaName, string normalizedProps)
        {
            var props = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(normalizedProps) && normalizedProps != "no_properties")
            {
                foreach (string part in normalizedProps.Split('|'))
                {
                    int sep = part.IndexOf(':');
                    if (sep > 0) props[part.Substring(0, sep)] = part.Substring(sep + 1);
                }
            }
            return ResolveHexValue(javaName, props);
        }

        /// <summary>Every normalised row of the database: name, properties, waterlogged form, value. Used by the self test.</summary>
        public static IEnumerable<Tuple<string, Dictionary<string, string>, bool, string>> EnumerateRows()
        {
            foreach (var kv in _blocks)
                foreach (var v in kv.Value)
                    yield return Tuple.Create(kv.Key, new Dictionary<string, string>(v.Props), v.Waterlogged,
                        v.B0.ToString("X2") + ((byte)(v.B1 | (v.Waterlogged ? WaterloggedBit : 0))).ToString("X2"));
        }

        /// <summary>Blocks that were found in the world but have no row in the database (they become air / water).</summary>
        public static Dictionary<string, int> GetUnmappedBlocks()
        {
            return new Dictionary<string, int>(_unmapped, StringComparer.OrdinalIgnoreCase);
        }

        public static void ClearUnmappedBlocks()
        {
            _unmapped.Clear();
        }

        // ------------------------------------------------------------------
        //  ITEM DATABASE
        // ------------------------------------------------------------------

        public static void LoadItemDatabase(string jsonPath)
        {
            if (!File.Exists(jsonPath))
            {
                Console.WriteLine("[Database] Warning: Item mapping database missing at: " + jsonPath);
                return;
            }

            _itemRules.Clear();
            foreach (var rec in MiniJson.LoadRecords(jsonPath))
            {
                string pcItem = Get(rec, "pc_item") ?? Get(rec, "java_item");
                string consoleItem = Get(rec, "console_item");
                if (string.IsNullOrEmpty(pcItem)) continue;

                _itemRules.Add(new ItemMappingRule
                {
                    PcItem = pcItem.Trim().ToLowerInvariant(),
                    ConsoleItem = (consoleItem ?? pcItem).Trim().ToLowerInvariant(),
                    JavaData = Get(rec, "java_data"),
                    ConsoleData = Get(rec, "console_data")
                });
            }
            Console.WriteLine("[Database] Loaded " + _itemRules.Count + " item mapping definitions.");
        }

        /// <summary>
        /// false while a chunk of Java 1.12 or older is converted: its items already use the console's names and
        /// damage values ("minecraft:wool" + Damage), so the item table for modern names must not touch them.
        /// </summary>
        public static bool ItemRulesEnabled = true;

        public static ItemMappingRule MatchItemRule(string pcId, Dictionary<string, object> itemTags)
        {
            if (!ItemRulesEnabled) return null;
            string searchId = pcId.Trim().ToLowerInvariant();
            var potentialRules = _itemRules.Where(r => r.PcItem == searchId).ToList();
            if (potentialRules.Count == 0) return null;

            if (potentialRules.Count > 1)
            {
                // Prefer an exact NBT criteria match (e.g. specific StoredEnchantments on enchanted_book).
                bool anyCriteria = false;
                foreach (var rule in potentialRules)
                {
                    if (string.IsNullOrEmpty(rule.JavaData)) continue;
                    anyCriteria = true;
                    if (NbtCriteriaMatch(itemTags, rule.JavaData))
                        return rule;
                }

                // Damage-only variants (double_wooden_slab, double_stone_slab, ...): match by the item's own Damage.
                int incomingDamage = IncomingItemDamage(itemTags);
                foreach (var rule in potentialRules)
                {
                    int rd;
                    if (TryConsoleDataDamage(rule.ConsoleData, out rd) && rd == incomingDamage) return rule;
                }

                // If every candidate carried a JavaData filter and none matched, do NOT fall back to the
                // first rule (that was turning every enchanted_book into Punch). Let ConvertItem /
                // ConvertEnchantments handle the generic conversion instead.
                if (anyCriteria) return null;
            }

            return potentialRules.FirstOrDefault();
        }

        private static int IncomingItemDamage(Dictionary<string, object> item)
        {
            if (item == null) return 0;
            object tagObj;
            if (item.TryGetValue("tag", out tagObj) && tagObj is Dictionary<string, object> tag)
            {
                object dv;
                if (tag.TryGetValue("Damage", out dv) && dv != null && IsNum(dv)) return Convert.ToInt32(dv);
            }
            object top;
            if (item.TryGetValue("Damage", out top) && top != null && IsNum(top)) return Convert.ToInt32(top);
            return 0;
        }

        private static bool IsNum(object o)
        {
            return o is sbyte || o is byte || o is short || o is ushort || o is int || o is uint || o is long || o is ulong;
        }

        private static bool TryConsoleDataDamage(string consoleData, out int damage)
        {
            damage = 0;
            if (string.IsNullOrEmpty(consoleData)) return false;
            int at = consoleData.IndexOf("Damage, ", StringComparison.Ordinal);
            if (at < 0) return false;
            at += 8;
            int end = consoleData.IndexOf(',', at);
            if (end < 0) end = consoleData.Length;
            return int.TryParse(consoleData.Substring(at, end - at).Trim(), out damage);
        }

        private static bool NbtCriteriaMatch(Dictionary<string, object> tags, string criteria)
        {
            if (string.IsNullOrEmpty(criteria)) return true;

            // Extract an enchantment id from criteria of the form "... String_Tag: id: minecraft:xxx,"
            // (used by the per-enchant enchanted_book rows in Items.json).
            string enchantId = null;
            int idKey = criteria.IndexOf("id:", StringComparison.OrdinalIgnoreCase);
            if (idKey >= 0)
            {
                int start = idKey + 3;
                while (start < criteria.Length && char.IsWhiteSpace(criteria[start])) start++;
                int end = start;
                while (end < criteria.Length && (char.IsLetterOrDigit(criteria[end]) || criteria[end] == ':' || criteria[end] == '_'))
                    end++;
                if (end > start)
                    enchantId = criteria.Substring(start, end - start).Trim();
            }

            if (!string.IsNullOrEmpty(enchantId) && CheckHasEnchantment(tags, enchantId))
                return true;

            return false;
        }

        private static bool CheckHasEnchantment(Dictionary<string, object> tags, string enchantId)
        {
            if (tags == null || string.IsNullOrEmpty(enchantId)) return false;

            // Accept both "minecraft:punch" and bare "punch".
            string bare = enchantId.Contains(':') ? enchantId.Substring(enchantId.IndexOf(':') + 1) : enchantId;

            object tagObj;
            var tagDict = tags.TryGetValue("tag", out tagObj) ? tagObj as Dictionary<string, object> : null;
            if (tagDict == null) return false;

            // StoredEnchantments (books) and ench (items)
            foreach (string listKey in new[] { "StoredEnchantments", "ench", "Enchantments" })
            {
                object enchListObj;
                if (!tagDict.TryGetValue(listKey, out enchListObj) || !(enchListObj is List<object> enchList))
                    continue;

                foreach (var enchObj in enchList)
                {
                    var enchDict = enchObj as Dictionary<string, object>;
                    if (enchDict == null) continue;
                    object idVal;
                    if (!enchDict.TryGetValue("id", out idVal) || idVal == null) continue;

                    string found = idVal.ToString();
                    if (found.Equals(enchantId, StringComparison.OrdinalIgnoreCase) ||
                        found.Equals(bare, StringComparison.OrdinalIgnoreCase) ||
                        (found.Contains(':') && found.Substring(found.IndexOf(':') + 1).Equals(bare, StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }
            return false;
        }
    }
}
