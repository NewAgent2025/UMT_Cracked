using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using D = System.Collections.Generic.Dictionary<string, object>;

namespace ConsoleNbtConverter
{
    /// <summary>
    /// Java (1.13 - 1.21+) entity / tile entity / item NBT  ->  Console (Aquatic, 1.12-style) NBT.
    ///
    /// This is a C# port of main.lua's  Base.From.Java.*  ->  Base.To.Console.*  path, collapsed into one step
    /// (Java NBT is read directly instead of going through the "UNI" intermediate). Every console entity /
    /// tile entity function in main.lua that writes data is ported, including the "context.required" defaults
    /// the console needs, so the output tag set matches what main.lua produces.
    ///
    /// All output compounds keep insertion order (= the tag order main.lua writes).
    /// </summary>
    public static class JavaToConsole
    {
        // ------------------------------------------------------------------
        //  Options
        // ------------------------------------------------------------------

        /// <summary>main.lua converts furnaces, but furnaces were reported to crash the game with this template. Off by default.</summary>
        public static bool ConvertFurnaces = true;

        /// <summary>Copy Java mob attributes. main.lua's console attribute ids come from a table that is not part of main.lua, so this is off by default (the game rebuilds default attributes itself).</summary>
        public static bool WriteAttributes = false;

        /// <summary>Riders (Java "Passengers") are written as normal entities next to their mount.</summary>
        public static bool FlattenPassengers = false;

        // ------------------------------------------------------------------
        //  Report of things that could not be converted
        // ------------------------------------------------------------------

        private static readonly Dictionary<string, int> _skippedEntities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> _skippedTileEntities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> _unmappedItems = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public static int ConvertedEntities, ConvertedTileEntities, ConvertedItems;

        /// <summary>Items/blocks that could not be represented on the console and are kept for a lossless round-trip.</summary>
        private static readonly List<LosslessStore.Entry> _losslessPending = new List<LosslessStore.Entry>();

        /// <summary>Call at the start of a conversion run to clear any previous pending lossless data.</summary>
        public static void ClearLosslessPending() { _losslessPending.Clear(); }

        /// <summary>Pending lossless entries collected during this conversion (never overwrites existing store keys).</summary>
        public static List<LosslessStore.Entry> TakeLosslessPending()
        {
            var list = new List<LosslessStore.Entry>(_losslessPending);
            _losslessPending.Clear();
            return list;
        }

        /// <summary>Record an item that the console cannot hold so it can be restored later.</summary>
        public static void RememberLostItem(D javaItem, int cx, int cy, int cz, string containerId)
        {
            var e = LosslessStore.CaptureItem(javaItem, cx, cy, cz, containerId);
            if (e != null) _losslessPending.Add(e);
        }

        private static void Count(Dictionary<string, int> d, string key)
        {
            if (string.IsNullOrEmpty(key)) key = "(no id)";
            int n; d.TryGetValue(key, out n); d[key] = n + 1;
        }

        public static IEnumerable<string> ReportLines()
        {
            yield return "Entities converted: " + ConvertedEntities + ", tile entities converted: " + ConvertedTileEntities + ", items converted: " + ConvertedItems;
            if (_skippedEntities.Count > 0)
            {
                yield return "";
                yield return "Entities with no console equivalent (dropped):";
                foreach (var kv in _skippedEntities.OrderByDescending(k => k.Value)) yield return "  " + kv.Key + "  x" + kv.Value;
            }
            if (_skippedTileEntities.Count > 0)
            {
                yield return "";
                yield return "Tile entities with no console equivalent (dropped):";
                foreach (var kv in _skippedTileEntities.OrderByDescending(k => k.Value)) yield return "  " + kv.Key + "  x" + kv.Value;
            }
            if (_unmappedItems.Count > 0)
            {
                yield return "";
                yield return "Item ids with no row in Items.json (written with their Java id):";
                foreach (var kv in _unmappedItems.OrderByDescending(k => k.Value)) yield return "  " + kv.Key + "  x" + kv.Value;
            }
            if (_losslessPending.Count > 0)
            {
                yield return "";
                yield return "Items preserved for lossless round-trip (not present on console): " + _losslessPending.Count;
            }
        }

        // ------------------------------------------------------------------
        //  Per chunk block information (filled by ConsoleConverter while it reads the block palette)
        // ------------------------------------------------------------------

        public class BlockRef
        {
            public string Name;                         // full java name, lower case
            public Dictionary<string, string> Props;    // block state properties
        }

        private static readonly Dictionary<long, BlockRef> _chunkBlocks = new Dictionary<long, BlockRef>();

        public static long PosKey(int x, int y, int z)
        {
            return ((long)(x & 0x3FFFFF) << 42) | ((long)(y & 0xFFFFF) << 22) | (long)(z & 0x3FFFFF);
        }

        public static void BeginChunk() { _chunkBlocks.Clear(); }

        public static void RecordBlock(int x, int y, int z, string nameLower, Dictionary<string, string> props)
        {
            _chunkBlocks[PosKey(x, y, z)] = new BlockRef { Name = nameLower, Props = props };
        }

        private static BlockRef BlockAt(int x, int y, int z)
        {
            BlockRef b;
            return _chunkBlocks.TryGetValue(PosKey(x, y, z), out b) ? b : null;
        }

        /// <summary>
        /// Java tile entity id that belongs to a block, or null. Used to remember block positions and to
        /// create console tile entities for blocks whose Java version keeps the data in the block state
        /// (note blocks) or that were saved without block entity data.
        /// Skulls, flower pots, chests, ender chests, brewing stands, enchanting tables, beacons and conduits
        /// are created by ConsoleConverter's own generator and are not listed here.
        /// </summary>
        public static string TileIdForBlock(string nameLower)
        {
            string n = Bare(nameLower);
            if (n == "note_block") return "noteblock";
            if (n.EndsWith("_bed")) return "bed";
            if (n.EndsWith("_banner")) return "banner";
            if (n == "shulker_box" || n.EndsWith("_shulker_box")) return "shulker_box";
            if (n == "comparator") return "comparator";
            if (n == "daylight_detector") return "daylight_detector";
            if (n == "end_portal") return "end_portal";
            if (n == "end_gateway") return "end_gateway";
            if (n == "jukebox") return "jukebox";
            if (n == "hopper") return "hopper";
            if (n == "dropper") return "dropper";
            if (n == "dispenser") return "dispenser";
            if (n == "spawner") return "mob_spawner";
            if (n.EndsWith("_sign") && !n.Contains("hanging")) return "sign";
            if (n == "furnace") return "furnace";
            return null;
        }

        // ------------------------------------------------------------------
        //  Small NBT helpers
        // ------------------------------------------------------------------

        private static D NewC() { return new D(StringComparer.OrdinalIgnoreCase); }

        private static string Bare(string id)
        {
            if (id == null) return "";
            id = id.Trim().ToLowerInvariant();
            return id.StartsWith("minecraft:") ? id.Substring(10) : id;
        }

        private static object Get(D d, string key)
        {
            if (d == null) return null;
            object v;
            return d.TryGetValue(key, out v) ? v : null;
        }

        private static D Comp(D d, string key) { return Get(d, key) as D; }
        private static List<object> List(D d, string key) { return Get(d, key) as List<object>; }

        private static string Str(D d, string key)
        {
            object v = Get(d, key);
            return v as string;
        }

        private static bool IsNum(object v)
        {
            return v is sbyte || v is byte || v is short || v is int || v is long || v is float || v is double;
        }

        private static int? Int(D d, string key)
        {
            object v = Get(d, key);
            if (!IsNum(v)) return null;
            double x = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            if (x > int.MaxValue) return int.MaxValue;
            if (x < int.MinValue) return int.MinValue;
            return (int)x;
        }

        private static long? Long(D d, string key)
        {
            object v = Get(d, key);
            if (!IsNum(v)) return null;
            return Convert.ToInt64(v, CultureInfo.InvariantCulture);
        }

        private static double? Dbl(D d, string key)
        {
            object v = Get(d, key);
            if (!IsNum(v)) return null;
            return Convert.ToDouble(v, CultureInfo.InvariantCulture);
        }

        private static float? Flt(D d, string key)
        {
            double? v = Dbl(d, key);
            return v.HasValue ? (float?)(float)v.Value : null;
        }

        private static sbyte B(bool b) { return b ? (sbyte)1 : (sbyte)0; }
        private static sbyte SB(int v) { return (sbyte)Math.Max(sbyte.MinValue, Math.Min(sbyte.MaxValue, v)); }
        private static short SH(int v) { return (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, v)); }

        /// <summary>The value of a byte-ish flag tag, or null when the tag is missing.</summary>
        private static bool? Flag(D d, string key)
        {
            int? v = Int(d, key);
            return v.HasValue ? (bool?)(v.Value != 0) : null;
        }

        /// <summary>Byte flag: copied when present, written as 'def' when missing and required.</summary>
        private static void PutFlag(D IN, string inKey, D OUT, string outKey, bool required, int def)
        {
            bool? f = Flag(IN, inKey);
            if (f.HasValue) OUT[outKey] = B(f.Value);
            else if (required) OUT[outKey] = (sbyte)def;
        }

        private static void PutShort(D IN, string inKey, D OUT, string outKey, bool required, int def)
        {
            int? v = Int(IN, inKey);
            if (v.HasValue) OUT[outKey] = SH(v.Value);
            else if (required) OUT[outKey] = SH(def);
        }

        private static void PutInt(D IN, string inKey, D OUT, string outKey, bool required, int def)
        {
            int? v = Int(IN, inKey);
            if (v.HasValue) OUT[outKey] = v.Value;
            else if (required) OUT[outKey] = def;
        }

        private static void PutByte(D IN, string inKey, D OUT, string outKey, bool required, int def)
        {
            int? v = Int(IN, inKey);
            if (v.HasValue) OUT[outKey] = SB(v.Value);
            else if (required) OUT[outKey] = SB(def);
        }

        private static List<object> DoubleList(params double[] v) { return v.Select(x => (object)x).ToList(); }
        private static List<object> FloatList(params float[] v) { return v.Select(x => (object)x).ToList(); }

        private static double[] ReadDoubles(D d, string key, int count)
        {
            var l = List(d, key);
            if (l == null || l.Count != count || !l.All(IsNum)) return null;
            return l.Select(x => Convert.ToDouble(x, CultureInfo.InvariantCulture)).ToArray();
        }

        private static readonly string[] DyeColors =
        {
            "white", "orange", "magenta", "light_blue", "yellow", "lime", "pink", "gray",
            "light_gray", "cyan", "purple", "blue", "brown", "green", "red", "black"
        };

        private static int DyeIndex(string name)
        {
            string n = Bare(name);
            if (n == "silver") n = "light_gray";
            int idx = Array.IndexOf(DyeColors, n);
            return idx;
        }

        /// <summary>Color index from a block name such as "minecraft:light_blue_wall_banner".</summary>
        private static int DyeFromBlockName(string blockName)
        {
            string n = Bare(blockName);
            // longest colour names first so "light_blue" wins over "blue"
            foreach (string c in DyeColors.OrderByDescending(s => s.Length))
                if (n.StartsWith(c + "_")) return Array.IndexOf(DyeColors, c);
            return -1;
        }

        // ------------------------------------------------------------------
        //  Java text components -> plain text   (Base.Common.Java.Utils:GetSimpleJSONText)
        // ------------------------------------------------------------------

        public static string PlainText(object value)
        {
            if (value == null) return null;
            string s = value as string;
            if (s != null)
            {
                string t = s.Trim();
                if (t.Length > 0 && (t[0] == '{' || t[0] == '[' || t[0] == '"'))
                {
                    try { return TextFromNode(MiniJson.Parse(t)); }
                    catch (Exception) { return s; }
                }
                return s;
            }
            return TextFromNode(value);
        }

        private static string TextFromNode(object node)
        {
            if (node == null) return "";
            if (node is string) return (string)node;
            var list = node as List<object>;
            if (list != null) return string.Concat(list.Select(TextFromNode));
            var d = node as D;
            if (d == null) return Convert.ToString(node, CultureInfo.InvariantCulture);

            var sb = new StringBuilder();
            object text;
            if (d.TryGetValue("text", out text) && text != null) sb.Append(TextFromNode(text));
            else if (d.TryGetValue("translate", out text) && text != null)
            {
                object fb;
                if (d.TryGetValue("fallback", out fb) && fb is string) sb.Append((string)fb);
                else sb.Append(TranslateFallback(text.ToString()));
            }
            object extra;
            if (d.TryGetValue("extra", out extra)) sb.Append(TextFromNode(extra));
            return sb.ToString();
        }

        private static string TranslateFallback(string key)
        {
            if (key == "block.minecraft.ominous_banner") return "Ominous Banner";
            return "";
        }

        // ------------------------------------------------------------------
        //  Lookup tables
        // ------------------------------------------------------------------

        private class EntityDef
        {
            public string ConsoleId;
            public string Kind;      // name of the main.lua To.Console.Entity function
            public EntityDef(string id, string kind) { ConsoleId = id; Kind = kind; }
        }

        // Java id (with and without old names) -> console id + handler
        private static readonly Dictionary<string, EntityDef> Entities = new Dictionary<string, EntityDef>(StringComparer.OrdinalIgnoreCase)
        {
            { "armor_stand", new EntityDef("minecraft:armor_stand", "ArmorStand") },
            { "bat", new EntityDef("minecraft:bat", "Bat") },
            { "blaze", new EntityDef("minecraft:blaze", "Blaze") },
            { "boat", new EntityDef("minecraft:boat", "Boat") },
            { "cat", new EntityDef("minecraft:ocelot", "Cat") },
            { "cave_spider", new EntityDef("minecraft:cave_spider", "CaveSpider") },
            { "chest_minecart", new EntityDef("minecraft:chest_minecart", "ChestMinecart") },
            { "chicken", new EntityDef("minecraft:chicken", "Chicken") },
            { "cod", new EntityDef("minecraft:fish", "Cod") },
            { "fish", new EntityDef("minecraft:fish", "Cod") },
            { "cow", new EntityDef("minecraft:cow", "Cow") },
            { "creeper", new EntityDef("minecraft:creeper", "Creeper") },
            { "dolphin", new EntityDef("minecraft:dolphin", "Dolphin") },
            { "donkey", new EntityDef("minecraft:donkey", "Horse") },
            { "drowned", new EntityDef("minecraft:drowned", "Drowned") },
            { "elder_guardian", new EntityDef("minecraft:elder_guardian", "ElderGuardian") },
            { "end_crystal", new EntityDef("minecraft:ender_crystal", "EnderCrystal") },
            { "ender_crystal", new EntityDef("minecraft:ender_crystal", "EnderCrystal") },
            { "ender_dragon", new EntityDef("minecraft:ender_dragon", "EnderDragon") },
            { "enderman", new EntityDef("minecraft:enderman", "Enderman") },
            { "endermite", new EntityDef("minecraft:endermite", "Endermite") },
            { "evoker", new EntityDef("minecraft:evocation_illager", "EvocationIllager") },
            { "evocation_illager", new EntityDef("minecraft:evocation_illager", "EvocationIllager") },
            { "experience_orb", new EntityDef("minecraft:xp_orb", "ExperienceOrb") },
            { "xp_orb", new EntityDef("minecraft:xp_orb", "ExperienceOrb") },
            { "furnace_minecart", new EntityDef("minecraft:furnace_minecart", "FurnaceMinecart") },
            { "ghast", new EntityDef("minecraft:ghast", "Ghast") },
            { "giant", new EntityDef("minecraft:giant", "Giant") },
            { "glow_item_frame", new EntityDef("minecraft:item_frame", "ItemFrame") },
            { "glow_squid", new EntityDef("minecraft:squid", "Squid") },
            { "guardian", new EntityDef("minecraft:guardian", "Guardian") },
            { "hopper_minecart", new EntityDef("minecraft:hopper_minecart", "HopperMinecart") },
            { "horse", new EntityDef("minecraft:horse", "Horse") },
            { "husk", new EntityDef("minecraft:husk", "Husk") },
            { "illusioner", new EntityDef("minecraft:illusioner", "Illusioner") },
            { "illusion_illager", new EntityDef("minecraft:illusioner", "Illusioner") },
            { "iron_golem", new EntityDef("minecraft:villager_golem", "IronGolem") },
            { "villager_golem", new EntityDef("minecraft:villager_golem", "IronGolem") },
            { "item", new EntityDef("minecraft:item", "ItemDrop") },
            { "item_frame", new EntityDef("minecraft:item_frame", "ItemFrame") },
            { "llama", new EntityDef("minecraft:llama", "Llama") },
            { "trader_llama", new EntityDef("minecraft:llama", "Llama") },
            { "magma_cube", new EntityDef("minecraft:magma_cube", "MagmaCube") },
            { "minecart", new EntityDef("minecraft:minecart", "Minecart") },
            { "mooshroom", new EntityDef("minecraft:mooshroom", "Mooshroom") },
            { "mule", new EntityDef("minecraft:mule", "Horse") },
            { "ocelot", new EntityDef("minecraft:ocelot", "Ocelot") },
            { "painting", new EntityDef("minecraft:painting", "Painting") },
            { "parrot", new EntityDef("minecraft:parrot", "Parrot") },
            { "phantom", new EntityDef("minecraft:phantom", "Phantom") },
            { "pig", new EntityDef("minecraft:pig", "Pig") },
            { "polar_bear", new EntityDef("minecraft:polar_bear", "PolarBear") },
            { "pufferfish", new EntityDef("minecraft:pufferfish", "Pufferfish") },
            { "rabbit", new EntityDef("minecraft:rabbit", "Rabbit") },
            { "salmon", new EntityDef("minecraft:salmon", "Salmon") },
            { "sheep", new EntityDef("minecraft:sheep", "Sheep") },
            { "shulker", new EntityDef("minecraft:shulker", "Shulker") },
            { "silverfish", new EntityDef("minecraft:silverfish", "Silverfish") },
            { "skeleton", new EntityDef("minecraft:skeleton", "Skeleton") },
            { "skeleton_horse", new EntityDef("minecraft:skeleton_horse", "Horse") },
            { "slime", new EntityDef("minecraft:slime", "Slime") },
            { "snow_golem", new EntityDef("minecraft:snowman", "SnowGolem") },
            { "snowman", new EntityDef("minecraft:snowman", "SnowGolem") },
            { "spider", new EntityDef("minecraft:spider", "Spider") },
            { "squid", new EntityDef("minecraft:squid", "Squid") },
            { "stray", new EntityDef("minecraft:stray", "Stray") },
            { "tnt", new EntityDef("minecraft:tnt", "TNT") },
            { "tnt_minecart", new EntityDef("minecraft:tnt_minecart", "TNTMinecart") },
            { "tropical_fish", new EntityDef("minecraft:tropicalfish", "TropicalFish") },
            { "tropicalfish", new EntityDef("minecraft:tropicalfish", "TropicalFish") },
            { "turtle", new EntityDef("minecraft:turtle", "Turtle") },
            { "vex", new EntityDef("minecraft:vex", "Vex") },
            { "villager", new EntityDef("minecraft:villager", "Villager") },
            { "vindicator", new EntityDef("minecraft:vindication_illager", "Vindicator") },
            { "vindication_illager", new EntityDef("minecraft:vindication_illager", "Vindicator") },
            { "witch", new EntityDef("minecraft:witch", "Witch") },
            { "wither", new EntityDef("minecraft:wither", "Wither") },
            { "wither_skeleton", new EntityDef("minecraft:wither_skeleton", "WitherSkeleton") },
            { "wolf", new EntityDef("minecraft:wolf", "Wolf") },
            { "zombie", new EntityDef("minecraft:zombie", "Zombie") },
            { "zombie_horse", new EntityDef("minecraft:zombie_horse", "Horse") },
            { "zombified_piglin", new EntityDef("minecraft:zombie_pigman", "ZombiePigman") },
            { "zombie_pigman", new EntityDef("minecraft:zombie_pigman", "ZombiePigman") },
            { "zombie_villager", new EntityDef("minecraft:zombie_villager", "ZombieVillager") },
        };

        /// <summary>Console entity id for a Java entity id, or null.</summary>
        public static string ConsoleEntityId(string javaId)
        {
            EntityDef def;
            string bare = Bare(javaId);
            if (IsPlainBoat(bare)) return "minecraft:boat";
            return Entities.TryGetValue(bare, out def) ? def.ConsoleId : null;
        }

        private static bool IsPlainBoat(string bare)
        {
            return bare == "boat" || (bare.EndsWith("_boat") && !bare.Contains("chest"));
        }

        // Legacy numeric ids (Java 1.12 / console)
        private static readonly Dictionary<string, short> Enchantments = new Dictionary<string, short>(StringComparer.OrdinalIgnoreCase)
        {
            { "protection", 0 }, { "fire_protection", 1 }, { "feather_falling", 2 }, { "blast_protection", 3 },
            { "projectile_protection", 4 }, { "respiration", 5 }, { "aqua_affinity", 6 }, { "thorns", 7 },
            { "depth_strider", 8 }, { "frost_walker", 9 }, { "binding_curse", 10 }, { "sharpness", 16 },
            { "smite", 17 }, { "bane_of_arthropods", 18 }, { "knockback", 19 }, { "fire_aspect", 20 },
            { "looting", 21 }, { "sweeping", 22 }, { "sweeping_edge", 22 }, { "efficiency", 32 },
            { "silk_touch", 33 }, { "unbreaking", 34 }, { "fortune", 35 }, { "power", 48 }, { "punch", 49 },
            { "flame", 50 }, { "infinity", 51 }, { "luck_of_the_sea", 61 }, { "lure", 62 }, { "loyalty", 65 },
            { "impaling", 66 }, { "riptide", 67 }, { "channeling", 68 }, { "mending", 70 }, { "vanishing_curse", 71 },
        };

        private static readonly Dictionary<string, int> Effects = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { "speed", 1 }, { "slowness", 2 }, { "haste", 3 }, { "mining_fatigue", 4 }, { "strength", 5 },
            { "instant_health", 6 }, { "instant_damage", 7 }, { "jump_boost", 8 }, { "nausea", 9 },
            { "regeneration", 10 }, { "resistance", 11 }, { "fire_resistance", 12 }, { "water_breathing", 13 },
            { "invisibility", 14 }, { "blindness", 15 }, { "night_vision", 16 }, { "hunger", 17 },
            { "weakness", 18 }, { "poison", 19 }, { "wither", 20 }, { "health_boost", 21 }, { "absorption", 22 },
            { "saturation", 23 }, { "glowing", 24 }, { "levitation", 25 }, { "luck", 26 }, { "unluck", 27 },
            { "slow_falling", 28 }, { "conduit_power", 29 }, { "dolphins_grace", 30 },
        };

        private static readonly Dictionary<string, string> BannerPatterns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "base", "b" }, { "square_bottom_left", "bl" }, { "square_bottom_right", "br" }, { "square_top_left", "tl" },
            { "square_top_right", "tr" }, { "stripe_bottom", "bs" }, { "stripe_top", "ts" }, { "stripe_left", "ls" },
            { "stripe_right", "rs" }, { "stripe_center", "cs" }, { "stripe_middle", "ms" }, { "stripe_downright", "drs" },
            { "stripe_downleft", "dls" }, { "small_stripes", "ss" }, { "cross", "cr" }, { "straight_cross", "sc" },
            { "triangle_bottom", "bt" }, { "triangle_top", "tt" }, { "triangles_bottom", "bts" }, { "triangles_top", "tts" },
            { "diagonal_left", "ld" }, { "diagonal_up_right", "rd" }, { "diagonal_up_left", "lud" }, { "diagonal_right", "rud" },
            { "circle", "mc" }, { "rhombus", "mr" }, { "half_vertical", "vh" }, { "half_horizontal", "hh" },
            { "half_vertical_right", "vhr" }, { "half_horizontal_bottom", "hhb" }, { "border", "bo" }, { "curly_border", "cbo" },
            { "gradient", "gra" }, { "gradient_up", "gru" }, { "bricks", "bri" }, { "creeper", "cre" }, { "skull", "sku" },
            { "flower", "flo" }, { "mojang", "moj" },
        };

        private static readonly HashSet<string> SpawnerMobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "pig", "silverfish", "magma_cube", "zombie", "skeleton", "creeper", "spider", "cave_spider", "blaze"
        };

        // Base.To.Console.Item:SpawnEgg - console spawn egg damage values
        private static readonly Dictionary<string, short> SpawnEggDamage = new Dictionary<string, short>(StringComparer.OrdinalIgnoreCase)
        {
            { "bat", 65 }, { "blaze", 61 }, { "cave_spider", 59 }, { "chicken", 93 }, { "cow", 92 }, { "creeper", 50 },
            { "enderman", 58 }, { "endermite", 67 }, { "ghast", 56 }, { "guardian", 68 }, { "horse", 100 }, { "magma_cube", 62 },
            { "mooshroom", 96 }, { "ocelot", 98 }, { "pig", 90 }, { "rabbit", 101 }, { "sheep", 91 }, { "shulker", 69 },
            { "silverfish", 60 }, { "skeleton", 51 }, { "slime", 55 }, { "spider", 52 }, { "squid", 94 }, { "villager", 120 },
            { "witch", 66 }, { "wolf", 95 }, { "zombie", 54 }, { "zombified_piglin", 57 }, { "zombie_pigman", 57 },
        };
        private static readonly HashSet<string> SpawnEggNoDamage = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cod", "dolphin", "donkey", "drowned", "elder_guardian", "evoker", "husk", "llama", "mule", "parrot", "polar_bear",
            "pufferfish", "salmon", "stray", "tropical_fish", "turtle", "vex", "vindicator", "wither_skeleton", "zombie_horse",
        };

        // ==================================================================
        //  ENTITIES   (Base.To.Console.Entity:main + per-entity functions)
        // ==================================================================

        /// <summary>Converts every entity of a Java chunk. Riders are flattened into the same list.</summary>
        public static List<object> ConvertEntityList(List<object> javaEntities)
        {
            var result = new List<object>();
            if (javaEntities == null) return result;
            foreach (object o in javaEntities) AddEntity(o as D, result, 0);
            return result;
        }

        private static void AddEntity(D java, List<object> result, int depth)
        {
            if (java == null || depth > 8) return;
            D c = null;
            try { c = ConvertEntity(java, true); }
            catch (Exception ex) { Console.WriteLine("[!] Entity " + Str(java, "id") + " skipped: " + ex.Message); }
            if (c != null) { result.Add(c); ConvertedEntities++; }

            if (FlattenPassengers)
            {
                var riders = List(java, "Passengers");
                if (riders != null) foreach (object r in riders) AddEntity(r as D, result, depth + 1);
            }
        }

        /// <summary>One Java entity -> console entity (or null when the console has no such entity).</summary>
        public static D ConvertEntity(D IN, bool required)
        {
            string javaId = Str(IN, "id");
            if (string.IsNullOrEmpty(javaId)) return null;
            string bare = Bare(javaId);

            EntityDef def;
            string boatWood = null;
            if (IsPlainBoat(bare))
            {
                def = Entities["boat"];
                boatWood = bare == "boat" ? Str(IN, "Type") : bare.Substring(0, bare.Length - 5);
            }
            else if (!Entities.TryGetValue(bare, out def))
            {
                Count(_skippedEntities, javaId);
                return null;
            }

            D OUT = NewC();
            OUT["id"] = def.ConsoleId;

            double[] pos = ReadDoubles(IN, "Pos", 3);
            if (pos != null)
            {
                OUT["Pos"] = DoubleList(pos);
            }
            else if (required) return null;

            double[] mot = ReadDoubles(IN, "Motion", 3);
            if (mot != null) OUT["Motion"] = DoubleList(mot);
            else if (required) OUT["Motion"] = DoubleList(0, 0, 0);       // Java may omit it; console needs it

            double[] rot = ReadDoubles(IN, "Rotation", 2);
            if (rot != null) OUT["Rotation"] = FloatList((float)rot[0], (float)rot[1]);
            else if (required) OUT["Rotation"] = FloatList(0f, 0f);

            var ctx = new Ctx { Required = required, Bare = bare };

            switch (def.Kind)
            {
                case "ArmorStand": return ArmorStand(IN, OUT, ctx);
                case "Bat": return Living(IN, OUT, ctx, o => PutFlag(IN, "BatFlags", o, "BatFlags", required, 0));
                case "Blaze": return Living(IN, OUT, ctx, null);
                case "Boat": return Boat(IN, OUT, ctx, boatWood);
                case "Cat": return Cat(IN, OUT, ctx);
                case "CaveSpider": return Living(IN, OUT, ctx, null);
                case "ChestMinecart": E_Base(IN, OUT, ctx); E_ContainerItems(IN, OUT, ctx, false); return OUT;
                case "Chicken": return Breedable(IN, OUT, ctx, o => PutInt(IN, "EggLayTime", o, "EggLayTime", false, 0));
                case "Cod": return Living(IN, OUT, ctx, null);
                case "Cow": return Breedable(IN, OUT, ctx, null);
                case "Creeper": return Creeper(IN, OUT, ctx);
                case "Dolphin": return Dolphin(IN, OUT, ctx);
                case "Drowned": return Living(IN, OUT, ctx, o => E_BaseZombie(IN, o, ctx));
                case "ElderGuardian": return Living(IN, OUT, ctx, null);
                case "EnderCrystal": return EnderCrystal(IN, OUT, ctx);
                case "EnderDragon":
                    return Living(IN, OUT, ctx, o =>
                    {
                        PutShort(IN, "RemainingCrystals", o, "RemainingCrystals", false, 0);
                        if (Int(IN, "DragonPhase") == 10) o["DragonState"] = 0;
                    });
                case "Enderman": return Enderman(IN, OUT, ctx);
                case "Endermite": return Living(IN, OUT, ctx, o => PutInt(IN, "Lifetime", o, "Lifetime", required, 0));
                case "EvocationIllager": return Living(IN, OUT, ctx, o => PutInt(IN, "SpellTicks", o, "SpellTicks", required, 0));
                case "ExperienceOrb": return ExperienceOrb(IN, OUT, ctx);
                case "FurnaceMinecart": return FurnaceMinecart(IN, OUT, ctx);
                case "Ghast": return Living(IN, OUT, ctx, o => PutByte(IN, "ExplosionPower", o, "ExplosionPower", required, 1));
                case "Guardian": return Living(IN, OUT, ctx, null);
                case "HopperMinecart": return HopperMinecart(IN, OUT, ctx);
                case "Horse": return Horse(IN, OUT, ctx);
                case "Husk": return Living(IN, OUT, ctx, o => E_BaseZombie(IN, o, ctx));
                case "IronGolem": return Living(IN, OUT, ctx, o => { E_BaseAnger(IN, o, ctx); PutFlag(IN, "PlayerCreated", o, "PlayerCreated", required, 0); });
                case "ItemDrop": return ItemDrop(IN, OUT, ctx);
                case "ItemFrame": return ItemFrame(IN, OUT, ctx);
                case "Llama": return Llama(IN, OUT, ctx);
                case "MagmaCube": return Living(IN, OUT, ctx, o => PutInt(IN, "Size", o, "Size", required, 1));
                case "Minecart": E_Base(IN, OUT, ctx); return OUT;
                case "Mooshroom": return Breedable(IN, OUT, ctx, null);
                case "Ocelot": return Breedable(IN, OUT, ctx, null);
                case "Painting": return Painting(IN, OUT, ctx);
                case "Parrot":
                    return Breedable(IN, OUT, ctx, o =>
                    {
                        int? v = Int(IN, "Variant");
                        o["Variant"] = (v.HasValue && v.Value >= 0 && v.Value <= 4) ? v.Value : 0;
                    });
                case "Phantom": return Phantom(IN, OUT, ctx);
                case "Pig":
                    return Breedable(IN, OUT, ctx, o =>
                    {
                        bool saddled = (Flag(IN, "Saddle") ?? false) || Comp(Comp(IN, "equipment"), "saddle") != null;
                        if (saddled || IN.ContainsKey("Saddle")) o["Saddle"] = B(saddled);
                    });
                case "PolarBear": return Breedable(IN, OUT, ctx, o => E_BaseAnger(IN, o, ctx));
                case "Pufferfish":
                    return Living(IN, OUT, ctx, o =>
                    {
                        PutFlag(IN, "FromBucket", o, "FromBucket", required, 0);
                        PutInt(IN, "PuffState", o, "PuffState", required, 0);
                    });
                case "Rabbit": return Rabbit(IN, OUT, ctx);
                case "Salmon": return Living(IN, OUT, ctx, null);
                case "Sheep":
                    return Breedable(IN, OUT, ctx, o =>
                    {
                        PutFlag(IN, "Sheared", o, "Sheared", false, 0);
                        PutByte(IN, "Color", o, "Color", false, 0);
                    });
                case "Shulker": return Living(IN, OUT, ctx, o => PutByte(IN, "Color", o, "Color", required, 16));
                case "Silverfish": return Living(IN, OUT, ctx, null);
                case "Skeleton": return Living(IN, OUT, ctx, o => PutInt(IN, "StrayConversionTime", o, "StrayConversionTime", false, 0));
                case "Slime": return Living(IN, OUT, ctx, o => PutInt(IN, "Size", o, "Size", required, 1));
                case "SnowGolem": return Living(IN, OUT, ctx, o => PutFlag(IN, "Pumpkin", o, "Pumpkin", required, 1));
                case "Spider": return Living(IN, OUT, ctx, null);
                case "Squid": return Living(IN, OUT, ctx, null);
                case "Stray": return Living(IN, OUT, ctx, null);
                case "TNT": E_Base(IN, OUT, ctx); PutShort(IN, Int(IN, "fuse").HasValue ? "fuse" : "Fuse", OUT, "Fuse", required, 80); return OUT;
                case "TNTMinecart": E_Base(IN, OUT, ctx); PutInt(IN, Int(IN, "fuse").HasValue ? "fuse" : "TNTFuse", OUT, "TNTFuse", required, -1); return OUT;
                case "TropicalFish":
                    return Living(IN, OUT, ctx, o =>
                    {
                        PutFlag(IN, "FromBucket", o, "FromBucket", required, 0);
                        int? v = Int(IN, "Variant") ?? Int(IN, "BucketVariantTag");
                        if (v.HasValue) o["Variant"] = v.Value; else if (required) o["Variant"] = new Random().Next(0, 252642561);
                    });
                case "Turtle": return Breedable(IN, OUT, ctx, null);
                case "Vex":
                    return Living(IN, OUT, ctx, o =>
                    {
                        int? life = Int(IN, "LifeTicks") ?? Int(IN, "life_ticks");
                        if (life.HasValue) o["LifeTicks"] = life.Value;
                        int[] bound = Get(IN, "bound_pos") as int[];
                        if (bound != null && bound.Length == 3) { o["BoundX"] = bound[0]; o["BoundY"] = bound[1]; o["BoundZ"] = bound[2]; }
                        else { PutInt(IN, "BoundX", o, "BoundX", false, 0); PutInt(IN, "BoundY", o, "BoundY", false, 0); PutInt(IN, "BoundZ", o, "BoundZ", false, 0); }
                    });
                case "Villager": return Villager(IN, OUT, ctx, false);
                case "Vindicator": return Living(IN, OUT, ctx, null);
                case "Witch": return Living(IN, OUT, ctx, null);
                case "Wither": return Living(IN, OUT, ctx, o => PutInt(IN, "Invul", o, "Invul", required, 0));
                case "WitherSkeleton": return Living(IN, OUT, ctx, null);
                case "Wolf": return Living(IN, OUT, ctx, o => { E_BaseAnger(IN, o, ctx); E_BaseBreedable(IN, o, ctx); });
                case "Zombie": return Living(IN, OUT, ctx, o => E_BaseZombie(IN, o, ctx));
                case "ZombiePigman": return Living(IN, OUT, ctx, o => { E_BaseAnger(IN, o, ctx); E_BaseZombie(IN, o, ctx); });
                case "ZombieVillager": return Villager(IN, OUT, ctx, true);
            }
            return null;
        }

        private class Ctx
        {
            public bool Required;
            public string Bare;
        }

        private static D Living(D IN, D OUT, Ctx ctx, Action<D> extra)
        {
            E_Base(IN, OUT, ctx);
            E_BaseLiving(IN, OUT, ctx);
            if (extra != null) extra(OUT);
            return OUT;
        }

        private static D Breedable(D IN, D OUT, Ctx ctx, Action<D> extra)
        {
            E_Base(IN, OUT, ctx);
            E_BaseLiving(IN, OUT, ctx);
            E_BaseBreedable(IN, OUT, ctx);
            if (extra != null) extra(OUT);
            return OUT;
        }

        // ---------------- Base.To.Console.Utils:E_Base ----------------
        private static void E_Base(D IN, D OUT, Ctx ctx)
        {
            bool req = ctx.Required;
            PutFlag(IN, "OnGround", OUT, "OnGround", req, 1);
            PutFlag(IN, "Invulnerable", OUT, "Invulnerable", req, 0);
            PutFlag(IN, "NoGravity", OUT, "NoGravity", false, 0);
            PutFlag(IN, "Silent", OUT, "Silent", false, 0);
            PutShort(IN, "Air", OUT, "Air", req, 300);
            PutShort(IN, "Fire", OUT, "Fire", req, -1);
            if (req) OUT["Dimension"] = ConsoleConverter.CurrentDimension;
            PutInt(IN, "PortalCooldown", OUT, "PortalCooldown", false, 0);
            double? fall = Dbl(IN, "FallDistance") ?? Dbl(IN, "fall_distance");
            if (fall.HasValue) OUT["FallDistance"] = (float)fall.Value;

            // E_CustomName
            string name = PlainText(Get(IN, "CustomName"));
            if (!string.IsNullOrEmpty(name)) OUT["CustomName"] = name;
            PutFlag(IN, "CustomNameVisible", OUT, "CustomNameVisible", false, 0);

            // E_UUID: "ent" + %08x of each int (negative ints become 16 hex digits, like Lua's 64 bit format)
            int[] uuid = JavaUuid(IN);
            if (uuid != null)
                OUT["UUID"] = "ent" + string.Concat(uuid.Select(i => ((long)i).ToString("x8")));
        }

        private static int[] JavaUuid(D IN)
        {
            int[] ints = Get(IN, "UUID") as int[];
            if (ints != null && ints.Length == 4) return ints;
            long? most = Long(IN, "UUIDMost"), least = Long(IN, "UUIDLeast");
            if (most.HasValue && least.HasValue)
                return new[] { (int)(most.Value >> 32), (int)most.Value, (int)(least.Value >> 32), (int)least.Value };
            return null;
        }

        // ---------------- Base.To.Console.Utils:E_BaseLiving ----------------
        private static void E_BaseLiving(D IN, D OUT, Ctx ctx)
        {
            bool req = ctx.Required;
            PutFlag(IN, "CanPickUpLoot", OUT, "CanPickUpLoot", req, 0);
            PutFlag(IN, "FallFlying", OUT, "FallFlying", req, 0);
            PutFlag(IN, "LeftHanded", OUT, "LeftHanded", req, 0);
            PutFlag(IN, "PersistenceRequired", OUT, "PersistenceRequired", req, 0);
            PutFlag(IN, "NoAI", OUT, "NoAI", false, 0);
            PutShort(IN, "DeathTime", OUT, "DeathTime", req, 0);
            PutShort(IN, "HurtTime", OUT, "HurtTime", req, 0);
            PutShort(IN, "HurtByTimestamp", OUT, "HurtByTimestamp", req, 0);
            float? abs = Flt(IN, "AbsorptionAmount");
            if (abs.HasValue) OUT["AbsorptionAmount"] = abs.Value; else if (req) OUT["AbsorptionAmount"] = 0f;
            float? hp = Flt(IN, "Health");
            if (hp.HasValue) OUT["Health"] = hp.Value; else if (req) OUT["Health"] = 20f;

            // equipment: Java 1.13-1.21.4 ArmorItems/HandItems lists, 1.21.5+ "equipment" compound
            D feet = null, legs = null, chest = null, head = null, main = null, off = null;
            var armor = List(IN, "ArmorItems");
            var hands = List(IN, "HandItems");
            var equip = Comp(IN, "equipment");
            if (armor != null && armor.Count == 4) { feet = armor[0] as D; legs = armor[1] as D; chest = armor[2] as D; head = armor[3] as D; }
            if (hands != null && hands.Count == 2) { main = hands[0] as D; off = hands[1] as D; }
            if (equip != null)
            {
                feet = feet ?? Comp(equip, "feet"); legs = legs ?? Comp(equip, "legs");
                chest = chest ?? Comp(equip, "chest"); head = head ?? Comp(equip, "head");
                main = main ?? Comp(equip, "mainhand"); off = off ?? Comp(equip, "offhand");
            }

            bool anyArmor = HasItem(feet) || HasItem(legs) || HasItem(chest) || HasItem(head);
            if (anyArmor || req)
                OUT["ArmorItems"] = new List<object> { ItemOrEmpty(feet), ItemOrEmpty(legs), ItemOrEmpty(chest), ItemOrEmpty(head) };

            bool anyHand = HasItem(main) || HasItem(off);
            if (anyHand || req)
                OUT["HandItems"] = new List<object> { ItemOrEmpty(main), ItemOrEmpty(off) };

            float[] armorChances = null, handChances = null;
            var ac = List(IN, "ArmorDropChances");
            var hc = List(IN, "HandDropChances");
            var dc = Comp(IN, "drop_chances");
            if (ac != null && ac.Count == 4 && ac.All(IsNum)) armorChances = ac.Select(x => Convert.ToSingle(x)).ToArray();
            else if (dc != null) armorChances = new[] { Flt(dc, "feet") ?? 0.085f, Flt(dc, "legs") ?? 0.085f, Flt(dc, "chest") ?? 0.085f, Flt(dc, "head") ?? 0.085f };
            if (hc != null && hc.Count == 2 && hc.All(IsNum)) handChances = hc.Select(x => Convert.ToSingle(x)).ToArray();
            else if (dc != null) handChances = new[] { Flt(dc, "mainhand") ?? 0.085f, Flt(dc, "offhand") ?? 0.085f };

            if (armorChances != null) OUT["ArmorDropChances"] = FloatList(armorChances);
            else if (req) OUT["ArmorDropChances"] = FloatList(0f, 0f, 0f, 0f);
            if (handChances != null) OUT["HandDropChances"] = FloatList(handChances);
            else if (req) OUT["HandDropChances"] = FloatList(0f, 0f);

            var effects = ConvertEffects(List(IN, "active_effects") ?? List(IN, "ActiveEffects"));
            if (effects != null) OUT["ActiveEffects"] = effects;

            if (WriteAttributes) ConvertAttributes(IN, OUT);
        }

        private static bool HasItem(D item)
        {
            if (item == null || item.Count == 0) return false;
            string id = Str(item, "id");
            return !string.IsNullOrEmpty(id) && Bare(id) != "air";
        }

        private static object ItemOrEmpty(D javaItem)
        {
            if (!HasItem(javaItem)) return NewC();
            var c = ConvertItem(javaItem, false);
            if (c == null) return NewC();
            c.Remove("Slot");                 // equipment slots are positional
            return c;
        }

        /// <summary>Java effect list (old "Id" byte or new "id" string) -> console ActiveEffects/CustomPotionEffects.</summary>
        private static List<object> ConvertEffects(List<object> list)
        {
            if (list == null) return null;
            var outList = new List<object>();
            foreach (D e in list.OfType<D>())
            {
                int id;
                string sid = Str(e, "id");
                if (sid != null) { if (!Effects.TryGetValue(Bare(sid), out id)) continue; }
                else { int? n = Int(e, "Id"); if (!n.HasValue) continue; id = n.Value; }

                var o = NewC();
                o["Id"] = SB(id);
                o["ShowParticles"] = B(Flag(e, "show_particles") ?? Flag(e, "ShowParticles") ?? true);
                o["Ambient"] = B(Flag(e, "ambient") ?? Flag(e, "Ambient") ?? false);
                o["Amplifier"] = SB(Int(e, "amplifier") ?? Int(e, "Amplifier") ?? 0);
                o["Duration"] = Int(e, "duration") ?? Int(e, "Duration") ?? 100;
                outList.Add(o);
            }
            return outList;
        }

        // Optional: Java attributes -> console {ID int, Base double}. Ids follow the 4J attribute enum.
        private static readonly Dictionary<string, int> AttributeIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { "generic.max_health", 0 }, { "max_health", 0 }, { "generic.maxHealth", 0 },
            { "generic.follow_range", 1 }, { "follow_range", 1 }, { "generic.followRange", 1 },
            { "generic.knockback_resistance", 2 }, { "knockback_resistance", 2 }, { "generic.knockbackResistance", 2 },
            { "generic.movement_speed", 3 }, { "movement_speed", 3 }, { "generic.movementSpeed", 3 },
            { "generic.attack_damage", 4 }, { "attack_damage", 4 }, { "generic.attackDamage", 4 },
            { "horse.jump_strength", 5 }, { "jump_strength", 5 }, { "horse.jumpStrength", 5 },
            { "zombie.spawn_reinforcements", 6 }, { "spawn_reinforcements", 6 }, { "zombie.spawnReinforcements", 6 },
        };

        private static void ConvertAttributes(D IN, D OUT)
        {
            var attrs = List(IN, "attributes") ?? List(IN, "Attributes");
            if (attrs == null) return;
            var outList = new List<object>();
            foreach (D a in attrs.OfType<D>())
            {
                string name = Str(a, "id") ?? Str(a, "Name");
                double? b = Dbl(a, "base") ?? Dbl(a, "Base");
                int id;
                if (name == null || !b.HasValue || !AttributeIds.TryGetValue(Bare(name), out id)) continue;
                var o = NewC();
                o["ID"] = id;
                o["Base"] = b.Value;
                outList.Add(o);
            }
            if (outList.Count > 0) OUT["Attributes"] = outList;
        }

        // ---------------- Breedable / Anger / Horse / Zombie / Containers ----------------
        private static void E_BaseBreedable(D IN, D OUT, Ctx ctx)
        {
            PutInt(IN, "Age", OUT, "Age", ctx.Required, 0);
            PutInt(IN, "InLove", OUT, "InLove", ctx.Required, 0);
            PutInt(IN, "ForcedAge", OUT, "ForcedAge", ctx.Required, 0);
        }

        private static void E_BaseAnger(D IN, D OUT, Ctx ctx)
        {
            // Java 1.16+: AngerTime int.  1.13-1.15: Anger short (pigman) / Angry byte (wolf)
            int anger = Int(IN, "AngerTime") ?? Int(IN, "Anger") ?? 0;
            if (anger <= 0 && (Flag(IN, "Angry") ?? false)) anger = new Random().Next(400, 801);
            if (anger > 0) OUT["Anger"] = SH(anger);
            else if (ctx.Required) OUT["Anger"] = (short)0;

            string hurtBy = Str(IN, "HurtBy");
            if (hurtBy != null) OUT["HurtBy"] = hurtBy;
            else if (ctx.Required) OUT["HurtBy"] = "";
        }

        private static void E_BaseHorse(D IN, D OUT, Ctx ctx)
        {
            bool req = ctx.Required;
            PutFlag(IN, "Bred", OUT, "Bred", req, 0);
            PutFlag(IN, "EatingHaystack", OUT, "EatingHaystack", req, 0);
            PutFlag(IN, "Tame", OUT, "Tame", req, 0);
            PutInt(IN, "Temper", OUT, "Temper", req, 50);

            var equip = Comp(IN, "equipment");
            D saddle = Comp(IN, "SaddleItem") ?? Comp(equip, "saddle");
            if (HasItem(saddle)) { var it = ConvertItem(saddle, false); if (it != null) { it.Remove("Slot"); OUT["SaddleItem"] = it; } }

            D armor = Comp(IN, "ArmorItem") ?? Comp(IN, "body_armor_item") ?? Comp(equip, "body");
            if (HasItem(armor)) { var it = ConvertItem(armor, false); if (it != null) { it.Remove("Slot"); OUT["ArmorItem"] = it; } }
        }

        private static void E_BaseZombie(D IN, D OUT, Ctx ctx)
        {
            bool req = ctx.Required;
            PutFlag(IN, "CanBreakDoors", OUT, "CanBreakDoors", req, 0);
            PutFlag(IN, "IsBaby", OUT, "IsBaby", req, 0);
            PutInt(IN, "DrownedConversionTime", OUT, "DrownedConversionTime", req, -1);
            PutInt(IN, "InWaterTime", OUT, "InWaterTime", req, -1);
        }

        private static void E_ContainerItems(D IN, D OUT, Ctx ctx, bool requireItems)
        {
            var items = List(IN, "Items");
            if (items != null)
            {
                var outItems = new List<object>();
                foreach (D it in items.OfType<D>())
                {
                    var c = ConvertItem(it, true);
                    if (c != null) outItems.Add(c);
                }
                OUT["Items"] = outItems;
            }
            if (requireItems && !OUT.ContainsKey("Items")) OUT["Items"] = new List<object>();

            string loot = Str(IN, "LootTable");
            if (loot != null)
            {
                OUT["LootTable"] = loot;
                long? seed = Long(IN, "LootTableSeed");
                if (seed.HasValue) OUT["LootTableSeed"] = seed.Value;
            }
        }

        // ---------------- individual entities ----------------

        private static D ArmorStand(D IN, D OUT, Ctx ctx)
        {
            E_Base(IN, OUT, ctx);
            E_BaseLiving(IN, OUT, ctx);
            bool req = ctx.Required;
            PutFlag(IN, "Invisible", OUT, "Invisible", req, 0);
            PutFlag(IN, "Marker", OUT, "Marker", false, 0);
            PutFlag(IN, "NoBasePlate", OUT, "NoBasePlate", req, 0);
            PutFlag(IN, "ShowArms", OUT, "ShowArms", req, 0);
            PutFlag(IN, "Small", OUT, "Small", req, 0);
            PutInt(IN, "DisabledSlots", OUT, "DisabledSlots", req, 0);

            var pose = Comp(IN, "Pose");
            if (pose != null)
            {
                var outPose = NewC();
                foreach (var kv in pose)
                {
                    var l = kv.Value as List<object>;
                    if (l == null || l.Count != 3 || !l.All(IsNum)) continue;
                    outPose[kv.Key] = FloatList(l.Select(x => Convert.ToSingle(x)).ToArray());
                }
                OUT["Pose"] = outPose;
            }
            else if (req)
            {
                // main.lua's default pose (NBT "0a0004506f7365...")
                var p = NewC();
                p["Head"] = FloatList(BitsToFloat(0x3fe3fc18), BitsToFloat(0x40b781ee), 0f);
                p["Body"] = FloatList(0f, BitsToFloat(0x400e082a), 0f);
                OUT["Pose"] = p;
            }
            return OUT;
        }

        private static float BitsToFloat(uint bits) { return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0); }

        private static D Boat(D IN, D OUT, Ctx ctx, string wood)
        {
            E_Base(IN, OUT, ctx);
            string w = Bare(wood ?? "oak");
            int id;
            switch (w)
            {
                case "oak": id = 0; break;
                case "spruce": id = 1; break;
                case "birch": id = 2; break;
                case "jungle": id = 3; break;
                case "acacia": id = 4; break;
                case "dark_oak": id = 5; break;
                default: id = 0; break;      // newer woods -> oak (console only has these six)
            }
            OUT["Type"] = id;
            return OUT;
        }

        private static D Cat(D IN, D OUT, Ctx ctx)
        {
            Breedable(IN, OUT, ctx, null);
            // console only has the ocelot: keep the cat look through CatType (0 ocelot, 1 tuxedo, 2 ginger, 3 siamese)
            string variant = Bare(Str(IN, "variant") ?? "");
            int? oldType = Int(IN, "CatType");
            int type = 1;
            if (variant == "red" || variant == "british_shorthair" || variant == "calico" || variant == "persian") type = 2;
            else if (variant == "siamese" || variant == "white" || variant == "ragdoll" || variant == "jellie") type = 3;
            else if (oldType.HasValue) type = oldType.Value == 2 ? 2 : (oldType.Value == 3 ? 3 : 1);
            OUT["CatType"] = type;
            return OUT;
        }

        private static D Creeper(D IN, D OUT, Ctx ctx)
        {
            Living(IN, OUT, ctx, null);
            bool req = ctx.Required;
            PutByte(IN, "ExplosionRadius", OUT, "ExplosionRadius", req, 3);
            PutFlag(IN, "ignited", OUT, "ignited", req, 0);
            PutFlag(IN, "powered", OUT, "powered", req, 0);
            PutShort(IN, "Fuse", OUT, "Fuse", req, 30);
            return OUT;
        }

        private static D Dolphin(D IN, D OUT, Ctx ctx)
        {
            Living(IN, OUT, ctx, null);
            bool req = ctx.Required;
            PutFlag(IN, "IsBaby", OUT, "IsBaby", false, 0);
            PutFlag(IN, "GotFish", OUT, "GotFish", req, 0);
            PutInt(IN, "Moistness", OUT, "Moistness", req, 2400);
            PutInt(IN, "TreasurePosX", OUT, "TreasurePosX", req, 0);
            PutInt(IN, "TreasurePosY", OUT, "TreasurePosY", req, 0);
            PutInt(IN, "TreasurePosZ", OUT, "TreasurePosZ", req, 0);
            return OUT;
        }

        private static D EnderCrystal(D IN, D OUT, Ctx ctx)
        {
            E_Base(IN, OUT, ctx);
            PutFlag(IN, "ShowBottom", OUT, "ShowBottom", false, 0);
            var bt = Comp(IN, "BeamTarget");
            int[] btArr = Get(IN, "beam_target") as int[];
            if (bt != null && Int(bt, "X").HasValue && Int(bt, "Y").HasValue && Int(bt, "Z").HasValue)
            {
                var o = NewC(); o["X"] = Int(bt, "X").Value; o["Y"] = Int(bt, "Y").Value; o["Z"] = Int(bt, "Z").Value;
                OUT["BeamTarget"] = o;
            }
            else if (btArr != null && btArr.Length == 3)
            {
                var o = NewC(); o["X"] = btArr[0]; o["Y"] = btArr[1]; o["Z"] = btArr[2];
                OUT["BeamTarget"] = o;
            }
            return OUT;
        }

        // blocks an enderman can carry whose console name is known (1.13 name -> 1.12 name, data)
        private static readonly Dictionary<string, KeyValuePair<string, short>> CarriedBlocks = new Dictionary<string, KeyValuePair<string, short>>(StringComparer.OrdinalIgnoreCase)
        {
            { "grass_block", new KeyValuePair<string, short>("minecraft:grass", 0) },
            { "dirt", new KeyValuePair<string, short>("minecraft:dirt", 0) },
            { "coarse_dirt", new KeyValuePair<string, short>("minecraft:dirt", 1) },
            { "podzol", new KeyValuePair<string, short>("minecraft:dirt", 2) },
            { "sand", new KeyValuePair<string, short>("minecraft:sand", 0) },
            { "red_sand", new KeyValuePair<string, short>("minecraft:sand", 1) },
            { "gravel", new KeyValuePair<string, short>("minecraft:gravel", 0) },
            { "dandelion", new KeyValuePair<string, short>("minecraft:yellow_flower", 0) },
            { "poppy", new KeyValuePair<string, short>("minecraft:red_flower", 0) },
            { "brown_mushroom", new KeyValuePair<string, short>("minecraft:brown_mushroom", 0) },
            { "red_mushroom", new KeyValuePair<string, short>("minecraft:red_mushroom", 0) },
            { "tnt", new KeyValuePair<string, short>("minecraft:tnt", 0) },
            { "cactus", new KeyValuePair<string, short>("minecraft:cactus", 0) },
            { "clay", new KeyValuePair<string, short>("minecraft:clay", 0) },
            { "pumpkin", new KeyValuePair<string, short>("minecraft:pumpkin", 0) },
            { "carved_pumpkin", new KeyValuePair<string, short>("minecraft:pumpkin", 0) },
            { "melon", new KeyValuePair<string, short>("minecraft:melon_block", 0) },
            { "mycelium", new KeyValuePair<string, short>("minecraft:mycelium", 0) },
            { "netherrack", new KeyValuePair<string, short>("minecraft:netherrack", 0) },
        };

        private static D Enderman(D IN, D OUT, Ctx ctx)
        {
            Living(IN, OUT, ctx, null);
            E_BaseAnger(IN, OUT, ctx);
            var state = Comp(IN, "carriedBlockState") ?? Comp(IN, "carried_block_state");
            KeyValuePair<string, short> carried;
            if (state != null && Str(state, "Name") != null && CarriedBlocks.TryGetValue(Bare(Str(state, "Name")), out carried))
            {
                OUT["carried"] = carried.Key;
                OUT["carriedData"] = carried.Value;
            }
            else if (ctx.Required)
            {
                OUT["carried"] = "minecraft:air";
                OUT["carriedData"] = (short)0;
            }
            return OUT;
        }

        private static D ExperienceOrb(D IN, D OUT, Ctx ctx)
        {
            E_Base(IN, OUT, ctx);
            PutShort(IN, "Age", OUT, "Age", false, 0);
            int? v = Int(IN, "Value");
            if (v.HasValue) OUT["Value"] = Math.Min(v.Value, 32767);
            PutShort(IN, "Health", OUT, "Health", false, 0);
            PutInt(IN, "Count", OUT, "Count", false, 0);
            return OUT;
        }

        private static D FurnaceMinecart(D IN, D OUT, Ctx ctx)
        {
            E_Base(IN, OUT, ctx);
            PutShort(IN, "Fuel", OUT, "Fuel", false, 0);
            double? px = Dbl(IN, "PushX"), pz = Dbl(IN, "PushZ");
            if (px.HasValue) OUT["PushX"] = px.Value;
            if (pz.HasValue) OUT["PushZ"] = pz.Value;
            return OUT;
        }

        private static D HopperMinecart(D IN, D OUT, Ctx ctx)
        {
            E_Base(IN, OUT, ctx);
            PutInt(IN, "TransferCooldown", OUT, "TransferCooldown", false, 0);
            PutFlag(IN, "Enabled", OUT, "Enabled", ctx.Required, 0);
            E_ContainerItems(IN, OUT, ctx, false);
            return OUT;
        }

        private static D Horse(D IN, D OUT, Ctx ctx)
        {
            Breedable(IN, OUT, ctx, null);
            E_BaseHorse(IN, OUT, ctx);

            // The Update Aquatic console stores each horse kind as its own entity id (donkey, mule, skeleton_horse,
            // zombie_horse, horse) - exactly like Java 1.11+ - and does NOT use the old "HorseType" field. The id is
            // already set from the entity table; here we only add the fields that kind actually carries.
            switch (ctx.Bare)
            {
                case "donkey":
                case "mule":
                    PutFlag(IN, "ChestedHorse", OUT, "ChestedHorse", ctx.Required, 0);
                    E_ContainerItems(IN, OUT, ctx, false);
                    break;
                case "skeleton_horse":
                    PutFlag(IN, "SkeletonTrap", OUT, "SkeletonTrap", false, 0);
                    PutInt(IN, "SkeletonTrapTime", OUT, "SkeletonTrapTime", false, 0);
                    break;
                case "zombie_horse":
                    break;
                default:    // plain horse: colour (0-6) + markings (0-4) << 8
                    {
                        int v = Int(IN, "Variant") ?? 0;
                        OUT["Variant"] = ((v & 0xFF) % 7) + ((((v >> 8) & 0xFF) % 5) << 8);
                        break;
                    }
            }
            return OUT;
        }

        private static D ItemDrop(D IN, D OUT, Ctx ctx)
        {
            E_Base(IN, OUT, ctx);
            var item = Comp(IN, "Item");
            if (!HasItem(item)) return null;                // an item entity without an item is useless
            var c = ConvertItem(item, false);
            if (c == null) return null;
            c.Remove("Slot");
            OUT["Item"] = c;
            bool req = ctx.Required;
            PutShort(IN, "Age", OUT, "Age", req, 0);
            PutShort(IN, "Health", OUT, "Health", req, 5);
            PutShort(IN, "PickupDelay", OUT, "PickupDelay", req, 0);
            return OUT;
        }

        private static D ItemFrame(D IN, D OUT, Ctx ctx)
        {
            E_Base(IN, OUT, ctx);

            // From.Java: 1.13+ Facing is 3D (0 down .. 5 east); console item frames only hang on walls.
            int? f = Int(IN, "Facing") ?? Int(IN, "facing");
            string facing = null;
            if (f.HasValue)
            {
                switch (f.Value) { case 2: facing = "north"; break; case 3: facing = "south"; break; case 4: facing = "west"; break; case 5: facing = "east"; break; }
            }
            if (facing == null) { Count(_skippedEntities, Str(IN, "id") + " (on floor/ceiling)"); return null; }

            var item = Comp(IN, "Item");
            if (HasItem(item))
            {
                var c = ConvertItem(item, false);
                if (c != null) { c.Remove("Slot"); OUT["Item"] = c; }
            }

            if (ctx.Required)
            {
                if (facing == "north") OUT["Facing"] = (sbyte)2;
                else if (facing == "south") OUT["Facing"] = (sbyte)0;
                else if (facing == "west") OUT["Facing"] = (sbyte)1;
                else OUT["Facing"] = (sbyte)3;

                var pos = (List<object>)OUT["Pos"];
                OUT["TileX"] = (int)Math.Floor((double)pos[0]);
                OUT["TileY"] = (int)Math.Floor((double)pos[1]);
                OUT["TileZ"] = (int)Math.Floor((double)pos[2]);
            }
            PutByte(IN, "ItemRotation", OUT, "ItemRotation", ctx.Required, 0);
            float? chance = Flt(IN, "ItemDropChance");
            if (chance.HasValue) OUT["ItemDropChance"] = chance.Value; else if (ctx.Required) OUT["ItemDropChance"] = 1.0f;
            return OUT;
        }

        private static D Llama(D IN, D OUT, Ctx ctx)
        {
            Breedable(IN, OUT, ctx, null);
            bool req = ctx.Required;
            PutFlag(IN, "ChestedHorse", OUT, "ChestedHorse", req, 0);
            PutFlag(IN, "Tame", OUT, "Tame", req, 0);
            PutInt(IN, "Temper", OUT, "Temper", req, 50);
            int str = Int(IN, "Strength") ?? 3;
            OUT["Strength"] = Math.Max(1, Math.Min(5, str));

            D decor = Comp(IN, "DecorItem") ?? Comp(IN, "body_armor_item") ?? Comp(Comp(IN, "equipment"), "body");
            if (HasItem(decor)) { var c = ConvertItem(decor, false); if (c != null) { c.Remove("Slot"); OUT["DecorItem"] = c; } }

            int v = Int(IN, "Variant") ?? 0;           // Java: 0 creamy, 1 white, 2 brown, 3 gray (same as console)
            OUT["Variant"] = (v >= 0 && v <= 3) ? v : 0;

            E_ContainerItems(IN, OUT, ctx, false);
            return OUT;
        }

        private class PaintingInfo { public string Name; public int W, H; public PaintingInfo(string n, int w, int h) { Name = n; W = w; H = h; } }

        // only the paintings the console has (Base.To.Console.Entity:Painting)
        private static readonly Dictionary<string, PaintingInfo> Paintings = new Dictionary<string, PaintingInfo>(StringComparer.OrdinalIgnoreCase)
        {
            { "kebab", new PaintingInfo("Kebab", 1, 1) }, { "aztec", new PaintingInfo("Aztec", 1, 1) }, { "alban", new PaintingInfo("Alban", 1, 1) },
            { "aztec2", new PaintingInfo("Aztec2", 1, 1) }, { "bomb", new PaintingInfo("Bomb", 1, 1) }, { "plant", new PaintingInfo("Plant", 1, 1) },
            { "wasteland", new PaintingInfo("Wasteland", 1, 1) }, { "wanderer", new PaintingInfo("Wanderer", 1, 2) }, { "graham", new PaintingInfo("Graham", 1, 2) },
            { "pool", new PaintingInfo("Pool", 2, 1) }, { "courbet", new PaintingInfo("Courbet", 2, 1) }, { "sunset", new PaintingInfo("Sunset", 2, 1) },
            { "sea", new PaintingInfo("Sea", 2, 1) }, { "creebet", new PaintingInfo("Creebet", 2, 1) }, { "match", new PaintingInfo("Match", 2, 2) },
            { "bust", new PaintingInfo("Bust", 2, 2) }, { "stage", new PaintingInfo("Stage", 2, 2) }, { "void", new PaintingInfo("Void", 2, 2) },
            { "skull_and_roses", new PaintingInfo("SkullAndRoses", 2, 2) }, { "skullandroses", new PaintingInfo("SkullAndRoses", 2, 2) },
            { "wither", new PaintingInfo("Wither", 2, 2) }, { "fighters", new PaintingInfo("Fighters", 4, 2) }, { "skeleton", new PaintingInfo("Skeleton", 4, 3) },
            { "donkey_kong", new PaintingInfo("DonkeyKong", 4, 3) }, { "donkeykong", new PaintingInfo("DonkeyKong", 4, 3) },
            { "pointer", new PaintingInfo("Pointer", 4, 4) }, { "pigscene", new PaintingInfo("Pigscene", 4, 4) },
            { "burning_skull", new PaintingInfo("BurningSkull", 4, 4) }, { "burningskull", new PaintingInfo("BurningSkull", 4, 4) },
        };

        private static D Painting(D IN, D OUT, Ctx ctx)
        {
            E_Base(IN, OUT, ctx);
            var posList = OUT.ContainsKey("Pos") ? (List<object>)OUT["Pos"] : null;
            if (posList == null) return null;

            object motiveObj = Get(IN, "variant") ?? Get(IN, "Motive");
            string motive = motiveObj as string;
            if (motive == null) { Count(_skippedEntities, "painting (no motive)"); return null; }
            PaintingInfo info;
            if (!Paintings.TryGetValue(Bare(motive), out info))
            {
                // a non-standard / custom motive the console has no size for: keep the painting as a 1x1 so its place
                // and facing survive, with the motive carried over as given, instead of dropping it or writing it wrong.
                info = new PaintingInfo(Bare(motive), 1, 1);
                Count(_skippedEntities, "painting (non-standard motive '" + motive + "', kept as 1x1)");
            }
            OUT["Motive"] = info.Name;

            // From.Java facing  (new lower case 'facing': 0 S, 1 W, 2 N, 3 E;  old 'Facing' as main.lua reads it: 2 S, 1 W, 0 N, 3 E)
            string facing = null;
            int? f = Int(IN, "facing");
            if (f.HasValue) facing = f == 0 ? "south" : f == 1 ? "west" : f == 2 ? "north" : f == 3 ? "east" : null;
            else
            {
                f = Int(IN, "Facing") ?? Int(IN, "Direction");
                if (f.HasValue && IN.ContainsKey("Facing")) facing = f == 2 ? "south" : f == 1 ? "west" : f == 0 ? "north" : f == 3 ? "east" : null;
                else if (f.HasValue) facing = f == 0 ? "south" : f == 1 ? "west" : f == 2 ? "north" : f == 3 ? "east" : null;
            }
            if (facing == null) return null;

            double px = (double)posList[0], py = (double)posList[1], pz = (double)posList[2];
            int w = info.W, h = info.H;
            int tileX, tileY, tileZ;
            int[] blockPos = Get(IN, "block_pos") as int[];
            if (blockPos != null && blockPos.Length == 3) { tileX = blockPos[0]; tileY = blockPos[1]; tileZ = blockPos[2]; }
            else if (Int(IN, "TileX").HasValue && Int(IN, "TileY").HasValue && Int(IN, "TileZ").HasValue)
            {
                tileX = Int(IN, "TileX").Value; tileY = Int(IN, "TileY").Value; tileZ = Int(IN, "TileZ").Value;
            }
            else
            {
                tileY = (int)Math.Floor(py) - (1 - (h % 2));
                tileX = (int)Math.Floor(px); tileZ = (int)Math.Floor(pz);
                if (facing == "south") tileX -= (1 - (w % 2));
                else if (facing == "west") tileZ -= (1 - (w % 2));
            }

            // To.Console
            if (facing == "south") OUT["Facing"] = (sbyte)2;
            else if (facing == "west") OUT["Facing"] = (sbyte)1;
            else if (facing == "north") OUT["Facing"] = (sbyte)0;
            else OUT["Facing"] = (sbyte)3;

            if (facing == "south") { px = tileX + ((w % 2) * 0.5) + (1 - (w % 2)); pz = tileZ + 0.03125; }
            else if (facing == "north") { px = tileX + ((w % 2) * 0.5); pz = tileZ + 0.96875; }
            else if (facing == "west") { px = tileX + 0.96875; pz = tileZ + ((w % 2) * 0.5) + (1 - (w % 2)); }
            else { px = tileX + 0.03125; pz = tileZ + ((w % 2) * 0.5); }
            OUT["Pos"] = DoubleList(px, py, pz);

            OUT["TileX"] = tileX;
            OUT["TileY"] = tileY;
            OUT["TileZ"] = tileZ;
            return OUT;
        }

        private static D Phantom(D IN, D OUT, Ctx ctx)
        {
            Living(IN, OUT, ctx, null);
            var pos = OUT.ContainsKey("Pos") ? (List<object>)OUT["Pos"] : null;
            int[] anchor = Get(IN, "anchor_pos") as int[];
            for (int i = 0; i < 3; i++)
            {
                string k = "A" + "XYZ"[i];
                int? v = Int(IN, k);
                if (v.HasValue) OUT[k] = v.Value;
                else if (anchor != null && anchor.Length == 3) OUT[k] = anchor[i];
                else if (ctx.Required && pos != null) OUT[k] = (int)Math.Floor((double)pos[i]);
            }
            PutInt(IN, Int(IN, "size").HasValue ? "size" : "Size", OUT, "Size", ctx.Required, 0);
            return OUT;
        }

        private static D Rabbit(D IN, D OUT, Ctx ctx)
        {
            Breedable(IN, OUT, ctx, null);
            int? t = Int(IN, "RabbitType");
            if (t.HasValue) OUT["RabbitType"] = (t.Value >= 0 && t.Value <= 5) || t.Value == 99 ? t.Value : 0;
            else if (ctx.Required) OUT["RabbitType"] = 0;
            string name = PlainText(Get(IN, "CustomName"));
            if (name == "Toast") OUT["CustomName"] = "Toast";
            return OUT;
        }

        // 1.14+ profession -> (console Profession, Career)
        private static readonly Dictionary<string, int[]> Professions = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "none", new[] { 0, 1 } }, { "farmer", new[] { 0, 1 } }, { "fisherman", new[] { 0, 2 } }, { "shepherd", new[] { 0, 3 } },
            { "fletcher", new[] { 0, 4 } }, { "librarian", new[] { 1, 1 } }, { "cartographer", new[] { 1, 2 } }, { "cleric", new[] { 2, 1 } },
            { "armorer", new[] { 3, 1 } }, { "weaponsmith", new[] { 3, 2 } }, { "toolsmith", new[] { 3, 3 } }, { "mason", new[] { 3, 1 } },
            { "butcher", new[] { 4, 1 } }, { "leatherworker", new[] { 4, 2 } }, { "nitwit", new[] { 5, 1 } },
        };

        private static D Villager(D IN, D OUT, Ctx ctx, bool zombie)
        {
            Breedable(IN, OUT, ctx, null);

            int profession = 0, career = 1;
            var vdata = Comp(IN, "VillagerData");
            int[] pc;
            if (vdata != null && Str(vdata, "profession") != null && Professions.TryGetValue(Bare(Str(vdata, "profession")), out pc))
            {
                profession = pc[0]; career = pc[1];
            }
            else
            {
                profession = Int(IN, "Profession") ?? 0;
                career = Int(IN, "Career") ?? 1;
                if (profession < 0 || profession > 5) profession = 0;
            }
            OUT["Career"] = career;
            OUT["Profession"] = profession;

            if (!zombie)
            {
                var recipes = List(Comp(IN, "Offers"), "Recipes");
                if (recipes != null && recipes.Count > 0)
                {
                    var outRecipes = new List<object>();
                    foreach (D r in recipes.OfType<D>())
                    {
                        D buy = Comp(r, "buy"), sell = Comp(r, "sell"), buyB = Comp(r, "buyB");
                        if (!HasItem(buy) || !HasItem(sell)) continue;
                        var cb = ConvertItem(buy, false);
                        var cs = ConvertItem(sell, false);
                        if (cb == null || cs == null) continue;
                        cb.Remove("Slot"); cs.Remove("Slot");
                        var o = NewC();
                        o["buy"] = cb;
                        o["sell"] = cs;
                        if (HasItem(buyB)) { var cbb = ConvertItem(buyB, false); if (cbb != null) { cbb.Remove("Slot"); o["buyB"] = cbb; } }
                        o["maxUses"] = Int(r, "maxUses") ?? 7;
                        o["uses"] = Int(r, "uses") ?? 0;
                        o["rewardExp"] = B((Int(r, "rewardExp") ?? 1) != 0);
                        outRecipes.Add(o);
                    }
                    if (outRecipes.Count > 0)
                    {
                        var offers = NewC();
                        offers["Recipes"] = outRecipes;
                        OUT["Offers"] = offers;
                    }
                }
            }
            else
            {
                PutInt(IN, "Xp", OUT, "Xp", false, 0);
                PutInt(IN, "ConversionTime", OUT, "ConversionTime", ctx.Required, -1);
            }
            return OUT;
        }

        // ==================================================================
        //  ITEMS   (Base.To.Console.Item:main and its helpers)
        // ==================================================================

        /// <summary>
        /// Java item stack (old "tag" format or 1.20.5+ "components") -> console item.
        /// Tag order: Slot, id, Damage, Count, tag. Returns null for air / broken stacks.
        /// </summary>
        public static D ConvertItem(D IN, bool slotRequired)
        {
            if (IN == null) return null;
            string javaId = Str(IN, "id");
            if (string.IsNullOrEmpty(javaId) || Bare(javaId) == "air") return null;

            int count = Int(IN, "Count") ?? Int(IN, "count") ?? 1;
            if (count <= 0) return null;

            int? slot = Int(IN, "Slot") ?? Int(IN, "slot");
            if (slotRequired && !slot.HasValue) return null;

            D tag = Comp(IN, "tag");
            D comps = Comp(IN, "components");

            int damage = Int(tag, "Damage") ?? Int(comps, "minecraft:damage") ?? Int(IN, "Damage") ?? 0;

            string outId = javaId;
            ItemMappingRule rule = MappingEngine.MatchItemRule(javaId, IN);
            if (rule != null)
            {
                outId = rule.ConsoleItem;
                short ruleDamage;
                if (TryRuleDamage(rule.ConsoleData, out ruleDamage)) damage = ruleDamage;
            }
            else if (false)
            {
                Count(_unmappedItems, javaId);
            }

            // a map item is numbered in "Damage" on the console (Java 1.13+: tag "map", 1.20.5+: component "minecraft:map_id")
            if (Bare(javaId) == "filled_map") damage = Int(tag, "map") ?? Int(comps, "minecraft:map_id") ?? damage;

            D outTag = NewC();

            // spawn eggs (Base.To.Console.Item:SpawnEgg)
            string bareId = Bare(javaId);
            if (bareId.EndsWith("_spawn_egg") || bareId == "spawn_egg")
            {
                D javaEgg = Comp(tag, "EntityTag") ?? Comp(comps, "minecraft:entity_data");
                string mob = bareId == "spawn_egg" ? Bare(Str(javaEgg, "id") ?? "") : bareId.Substring(0, bareId.Length - 10);
                string cid = ConsoleEntityId(mob);
                // any mob the console knows becomes the unified spawn_egg + EntityTag (named *_spawn_egg ids do not exist on the console)
                if (cid != null)
                {
                    if (rule == null)
                    {
                        // the aquatic console carries the mob in EntityTag and leaves Damage 0 for every egg
                        outId = "minecraft:spawn_egg";
                        damage = 0;
                    }
                    var et = NewC();
                    if (javaEgg != null)
                        foreach (var kv in javaEgg)
                            if (!string.Equals(kv.Key, "id", StringComparison.OrdinalIgnoreCase)) et[kv.Key] = kv.Value;
                    et["id"] = cid;
                    outTag["EntityTag"] = et;
                }
            }

            // BlockEntityTag: shulker box / container contents
            var blockItems = ContainerContents(tag, comps);
            if (blockItems != null)
            {
                var bet = NewC();
                bet["Items"] = blockItems;
                outTag["BlockEntityTag"] = bet;
            }

            // RepairCost
            int? repair = Int(tag, "RepairCost") ?? Int(comps, "minecraft:repair_cost");
            if (repair.HasValue) outTag["RepairCost"] = repair.Value;

            // Enchantments -> ench
            var ench = ConvertEnchantments(Get(tag, "Enchantments") ?? Get(tag, "ench") ?? Get(comps, "minecraft:enchantments"));
            if (ench != null) outTag["ench"] = ench;

            // Display name / colour
            D display = NewC();
            string name = PlainText(Get(Comp(tag, "display"), "Name") ?? Get(comps, "minecraft:custom_name"));
            if (!string.IsNullOrEmpty(name)) display["Name"] = name;
            int? color = Int(Comp(tag, "display"), "color");
            object dyed = Get(comps, "minecraft:dyed_color");
            if (!color.HasValue && dyed != null) color = IsNum(dyed) ? Convert.ToInt32(dyed) : Int(dyed as D, "rgb");
            if (color.HasValue) display["color"] = color.Value & 0xFFFFFF;
            if (display.Count > 0) outTag["display"] = display;

            // Stored enchantments (enchanted books)
            var stored = ConvertEnchantments(Get(tag, "StoredEnchantments") ?? Get(comps, "minecraft:stored_enchantments"));
            if (stored != null) outTag["StoredEnchantments"] = stored;

            // Unbreakable
            if ((Flag(tag, "Unbreakable") ?? false) || (comps != null && comps.ContainsKey("minecraft:unbreakable"))) outTag["Unbreakable"] = (sbyte)1;

            // Potions
            ConvertPotion(tag, comps, outTag);

            // Fireworks
            var fw = ConvertFireworks(Comp(tag, "Fireworks"), Comp(comps, "minecraft:fireworks"));
            if (fw != null) outTag["Fireworks"] = fw;
            var star = ConvertExplosion(Comp(tag, "Explosion")) ?? ConvertExplosion(Comp(comps, "minecraft:firework_explosion"));
            if (star != null) outTag["Explosion"] = star;

            // Books
            ConvertBook(bareId, tag, comps, outTag);

            var OUT = NewC();
            if (slot.HasValue) OUT["Slot"] = SB(slot.Value);
            OUT["id"] = outId;
            OUT["Damage"] = SH(damage);
            OUT["Count"] = SB(count);
            if (outTag.Count > 0) OUT["tag"] = outTag;

            if (rule != null && !string.IsNullOrEmpty(rule.ConsoleData))
                ConsoleConverter.InjectConsoleExtraNbt(OUT, rule.ConsoleData);

            ConvertedItems++;
            return OUT;
        }

        private static bool TryRuleDamage(string consoleData, out short damage)
        {
            damage = 0;
            if (string.IsNullOrEmpty(consoleData)) return false;
            int idx = consoleData.IndexOf("Damage, ", StringComparison.Ordinal);
            if (idx == -1) return false;
            idx += 8;
            int end = consoleData.IndexOf(',', idx);
            if (end == -1) end = consoleData.Length;
            return short.TryParse(consoleData.Substring(idx, end - idx).Trim(), out damage);
        }

        private static List<object> ContainerContents(D tag, D comps)
        {
            var bet = Comp(tag, "BlockEntityTag") ?? Comp(comps, "minecraft:block_entity_data");
            var items = List(bet, "Items");
            var outList = new List<object>();
            if (items != null)
            {
                foreach (D it in items.OfType<D>()) { var c = ConvertItem(it, true); if (c != null) outList.Add(c); }
                return outList;
            }
            var container = List(comps, "minecraft:container");
            if (container != null)
            {
                foreach (D entry in container.OfType<D>())
                {
                    D item = Comp(entry, "item");
                    int? slot = Int(entry, "slot");
                    if (item == null || !slot.HasValue) continue;
                    var copy = new D(item, StringComparer.OrdinalIgnoreCase);
                    copy["Slot"] = SB(slot.Value);
                    var c = ConvertItem(copy, true);
                    if (c != null) outList.Add(c);
                }
                return outList;
            }
            return null;
        }

        /// <summary>
        /// Brings the tag of an item that kept its Java layout (items inside containers and on mobs) to what the
        /// console reads: wear in "Damage", enchantments as numeric "ench" / "StoredEnchantments".
        /// Only adds / converts; unknown tags stay as they are.
        /// </summary>
        public static void FixKeptItem(D item, bool damageSetByRule)
        {
            if (item == null) return;
            D tag = Comp(item, "tag");
            D comps = Comp(item, "components");
            if (tag == null && comps == null) return;

            int? wear = Int(tag, "Damage") ?? Int(comps, "minecraft:damage");
            if (wear.HasValue && !damageSetByRule && (Int(item, "Damage") ?? 0) == 0) item["Damage"] = SH(wear.Value);
            if (tag != null) tag.Remove("Damage");

            object enchants = Get(tag, "Enchantments") ?? Get(comps, "minecraft:enchantments");
            object stored = Get(comps, "minecraft:stored_enchantments");
            List<object> storedList = List(tag, "StoredEnchantments");
            bool storedHasNames = storedList != null && storedList.OfType<D>().Any(e => Get(e, "id") is string);
            string customName = comps != null ? PlainText(Get(comps, "minecraft:custom_name")) : null;
            if (enchants == null && stored == null && !storedHasNames && string.IsNullOrEmpty(customName)) return;

            if (tag == null) { tag = NewC(); item["tag"] = tag; }
            if (enchants != null && !tag.ContainsKey("ench"))
            {
                var e = ConvertEnchantments(enchants);
                if (e != null) tag["ench"] = e;
            }
            tag.Remove("Enchantments");
            if (stored != null || storedHasNames)
            {
                var e = ConvertEnchantments(stored ?? storedList);
                if (e != null) tag["StoredEnchantments"] = e; else tag.Remove("StoredEnchantments");
            }
            if (!string.IsNullOrEmpty(customName) && Comp(tag, "display") == null)
            {
                var display = NewC();
                display["Name"] = customName;
                tag["display"] = display;
            }
        }

        /// <summary>Old list [{id, lvl}] or 1.20.5+ {levels:{id:lvl}} / 1.21.5+ {id:lvl} -> console [{lvl short, id short}].</summary>
        private static List<object> ConvertEnchantments(object src)
        {
            if (src == null) return null;
            var pairs = new List<KeyValuePair<object, int>>();

            var list = src as List<object>;
            var dict = src as D;
            if (list != null)
            {
                foreach (D e in list.OfType<D>())
                {
                    object id = Get(e, "id");
                    int? lvl = Int(e, "lvl");
                    if (id != null && lvl.HasValue) pairs.Add(new KeyValuePair<object, int>(id, lvl.Value));
                }
            }
            else if (dict != null)
            {
                D levels = Comp(dict, "levels") ?? dict;
                foreach (var kv in levels)
                    if (IsNum(kv.Value)) pairs.Add(new KeyValuePair<object, int>(kv.Key, Convert.ToInt32(kv.Value)));
            }

            var outList = new List<object>();
            foreach (var p in pairs)
            {
                short id;
                if (p.Key is string) { if (!Enchantments.TryGetValue(Bare((string)p.Key), out id)) continue; }
                else if (IsNum(p.Key)) id = Convert.ToInt16(p.Key);
                else continue;
                var o = NewC();
                o["lvl"] = SH(p.Value);
                o["id"] = id;
                outList.Add(o);
            }
            return outList.Count > 0 ? outList : null;
        }

        private static void ConvertPotion(D tag, D comps, D outTag)
        {
            string potion = Str(tag, "Potion");
            List<object> custom = List(tag, "CustomPotionEffects") ?? List(tag, "custom_potion_effects");
            object pc = Get(comps, "minecraft:potion_contents");
            if (pc is string) potion = (string)pc;
            else if (pc is D)
            {
                potion = Str((D)pc, "potion") ?? potion;
                custom = List((D)pc, "custom_effects") ?? custom;
            }
            if (potion != null) outTag["Potion"] = potion.Contains(":") ? potion : "minecraft:" + potion;
            var effects = ConvertEffects(custom);
            if (effects != null && effects.Count > 0) outTag["CustomPotionEffects"] = effects;
        }

        private static D ConvertFireworks(D oldFw, D newFw)
        {
            if (oldFw != null)
            {
                var o = NewC();
                int? flight = Int(oldFw, "Flight");
                if (flight.HasValue) o["Flight"] = SB(flight.Value);
                var ex = List(oldFw, "Explosions");
                if (ex != null) o["Explosions"] = ex.OfType<D>().Select(ConvertExplosion).Where(e => e != null).Cast<object>().ToList();
                return o;
            }
            if (newFw != null)
            {
                var o = NewC();
                int? flight = Int(newFw, "flight_duration");
                if (flight.HasValue) o["Flight"] = SB(flight.Value);
                var ex = List(newFw, "explosions");
                if (ex != null) o["Explosions"] = ex.OfType<D>().Select(ConvertExplosion).Where(e => e != null).Cast<object>().ToList();
                return o;
            }
            return null;
        }

        private static readonly string[] FireworkShapes = { "small_ball", "large_ball", "star", "creeper", "burst" };

        /// <summary>Base.To.Console.Utils:I_FireworkExplosion for both Java layouts.</summary>
        private static D ConvertExplosion(D e)
        {
            if (e == null) return null;
            var o = NewC();
            int[] colors = Get(e, "Colors") as int[] ?? Get(e, "colors") as int[];
            if (colors == null) return null;
            o["Colors"] = colors;
            bool? flicker = Flag(e, "Flicker") ?? Flag(e, "has_twinkle");
            bool? trail = Flag(e, "Trail") ?? Flag(e, "has_trail");
            if (flicker.HasValue) o["Flicker"] = B(flicker.Value);
            if (trail.HasValue) o["Trail"] = B(trail.Value);
            int? type = Int(e, "Type");
            string shape = Str(e, "shape");
            if (!type.HasValue && shape != null) { int s = Array.IndexOf(FireworkShapes, Bare(shape)); if (s >= 0) type = s; }
            o["Type"] = SB(type ?? 1);
            int[] fade = Get(e, "FadeColors") as int[] ?? Get(e, "fade_colors") as int[];
            if (fade != null) o["FadeColors"] = fade;
            return o;
        }

        private static void ConvertBook(string bareId, D tag, D comps, D outTag)
        {
            bool written = bareId == "written_book";
            bool writable = bareId == "writable_book";
            if (!written && !writable) return;

            D content = Comp(comps, written ? "minecraft:written_book_content" : "minecraft:writable_book_content");
            List<object> pages = List(tag, "pages") ?? List(content, "pages");
            if (tag == null && content == null) return;

            string author = Str(tag, "author") ?? Str(content, "author") ?? "";
            object titleObj = Get(tag, "title") ?? Get(content, "title");
            string title = titleObj is D ? (Str((D)titleObj, "raw") ?? "") : (titleObj as string ?? "");
            int generation = Int(tag, "generation") ?? Int(content, "generation") ?? 0;

            outTag["author"] = author;
            outTag["title"] = title;
            outTag["generation"] = generation;
            var outPages = new List<object>();
            if (pages != null)
            {
                foreach (object p in pages)
                {
                    object raw = p is D ? (Get((D)p, "raw") ?? Get((D)p, "text") ?? p) : p;
                    outPages.Add(written ? (PlainText(raw) ?? "") : (raw as string ?? PlainText(raw) ?? ""));
                }
            }
            outTag["pages"] = outPages;
        }

        // ==================================================================
        //  TILE ENTITIES   (Base.To.Console.TileEntity:main + per-tile functions)
        // ==================================================================

        /// <summary>One Java block entity -> console tile entity, or null (no console equivalent / left to the block generator).</summary>
        public static D ConvertTileEntity(D IN, bool required = true)
        {
            string javaId = Str(IN, "id");
            if (string.IsNullOrEmpty(javaId)) return null;
            int? xi = Int(IN, "x"), yi = Int(IN, "y"), zi = Int(IN, "z");
            if (!xi.HasValue || !yi.HasValue || !zi.HasValue) return null;
            int x = xi.Value, y = yi.Value, z = zi.Value;
            if (y < 0 || y > 255) return null;

            string id = Bare(javaId);
            BlockRef block = BlockAt(x, y, z);
            var ctx = new Ctx { Required = required, Bare = id };

            D OUT;
            switch (id)
            {
                case "chest":
                case "trapped_chest":
                    OUT = NewC();
                    OUT["bonus"] = (sbyte)0;
                    OUT["id"] = "minecraft:chest";
                    OUT["y"] = y; OUT["x"] = x; OUT["z"] = z;
                    E_ContainerItems(IN, OUT, ctx, true);
                    AddHostFlags(OUT);
                    TE_CustomName(IN, OUT);
                    return Done(OUT);

                case "ender_chest":
                    OUT = NewC();
                    OUT["y"] = y; OUT["id"] = "minecraft:ender_Chest"; OUT["x"] = x; OUT["z"] = z;
                    return Done(OUT);

                case "enchanting_table":
                    OUT = NewC();
                    OUT["y"] = y; OUT["id"] = "minecraft:enchanting_table"; OUT["x"] = x; OUT["z"] = z;
                    AddHostFlags(OUT);
                    TE_CustomName(IN, OUT);
                    return Done(OUT);

                case "brewing_stand":
                    OUT = NewC();
                    PutShort(IN, "BrewTime", OUT, "BrewTime", required, 0);
                    OUT["id"] = "minecraft:brewing_stand";
                    OUT["y"] = y; OUT["x"] = x; OUT["z"] = z;
                    E_ContainerItems(IN, OUT, ctx, true);
                    AddHostFlags(OUT);
                    PutByte(IN, "Fuel", OUT, "Fuel", required, 0);
                    TE_CustomName(IN, OUT);
                    return Done(OUT);

                case "beacon":
                    OUT = NewC();
                    OUT["id"] = "minecraft:beacon";
                    OUT["y"] = y; OUT["x"] = x; OUT["z"] = z;
                    OUT["Primary"] = BeaconEffect(IN, "Primary", "primary_effect");
                    AddHostFlags(OUT);
                    OUT["Secondary"] = BeaconEffect(IN, "Secondary", "secondary_effect");
                    OUT["Levels"] = Int(IN, "Levels") ?? 0;
                    return Done(OUT);

                case "conduit":
                    OUT = NewC();
                    OUT["Target"] = -1;
                    OUT["y"] = y; OUT["id"] = "minecraft:conduit"; OUT["x"] = x; OUT["z"] = z;
                    OUT["RotationC4"] = 0f;
                    OUT["Active"] = (sbyte)0;
                    return Done(OUT);

                case "furnace":
                case "lit_furnace":
                    if (!ConvertFurnaces) return Skip(javaId + " (disabled, see ConvertFurnaces)");
                    OUT = Header("minecraft:furnace", x, y, z);
                    TE_CustomName(IN, OUT);
                    E_ContainerItems(IN, OUT, ctx, true);
                    PutShort(IN, Int(IN, "lit_time_remaining").HasValue ? "lit_time_remaining" : "BurnTime", OUT, "BurnTime", required, 0);
                    PutShort(IN, Int(IN, "cooking_time_spent").HasValue ? "cooking_time_spent" : "CookTime", OUT, "CookTime", required, 0);
                    PutShort(IN, Int(IN, "cooking_total_time").HasValue ? "cooking_total_time" : "CookTimeTotal", OUT, "CookTimeTotal", required, 200);
                    AddHostFlags(OUT);
                    OUT["CharcoalUsed"] = (sbyte)0;
                    return Done(OUT);

                case "hopper":
                    OUT = Header("minecraft:hopper", x, y, z);
                    TE_CustomName(IN, OUT);
                    E_ContainerItems(IN, OUT, ctx, true);
                    PutInt(IN, "TransferCooldown", OUT, "TransferCooldown", required, 0);
                    return Done(OUT);

                case "dropper":
                case "dispenser":
                    OUT = Header("minecraft:" + id, x, y, z);
                    TE_CustomName(IN, OUT);
                    E_ContainerItems(IN, OUT, ctx, true);
                    return Done(OUT);

                case "shulker_box":
                    OUT = Header("minecraft:shulker_box", x, y, z);
                    TE_CustomName(IN, OUT);
                    E_ContainerItems(IN, OUT, ctx, true);
                    return Done(OUT);

                case "banner":
                    return Banner(IN, x, y, z, block);

                case "bed":
                    {
                        OUT = Header("minecraft:bed", x, y, z);
                        int color = block != null ? DyeFromBlockName(block.Name) : -1;
                        int? old = Int(IN, "color");
                        if (color < 0 && old.HasValue && old.Value >= 0 && old.Value <= 15) color = old.Value;
                        if (color >= 0) OUT["color"] = color; else if (required) OUT["color"] = 14;
                        return Done(OUT);
                    }

                case "sign":
                    return Sign(IN, x, y, z, required);

                case "mob_spawner":
                case "spawner":
                    return Spawner(IN, x, y, z, required);

                case "jukebox":
                    {
                        OUT = Header("minecraft:jukebox", x, y, z);
                        D rec = Comp(IN, "RecordItem");
                        if (HasItem(rec)) { var c = ConvertItem(rec, false); if (c != null) { c.Remove("Slot"); OUT["RecordItem"] = c; } }
                        return Done(OUT);
                    }

                case "comparator":
                    OUT = Header("minecraft:comparator", x, y, z);
                    PutInt(IN, "OutputSignal", OUT, "OutputSignal", false, 0);
                    return Done(OUT);

                case "daylight_detector":
                    return Done(Header("minecraft:daylight_detector", x, y, z));

                case "end_portal":
                    return Done(Header("minecraft:end_portal", x, y, z));

                case "end_gateway":
                    {
                        OUT = Header("minecraft:end_gateway", x, y, z);
                        PutFlag(IN, "ExactTeleport", OUT, "ExactTeleport", false, 0);
                        long? age = Long(IN, "Age");
                        if (age.HasValue) OUT["Age"] = age.Value; else if (required) OUT["Age"] = 0L;
                        D exit = Comp(IN, "ExitPortal") ?? Comp(IN, "exit_portal");
                        int[] exitArr = Get(IN, "exit_portal") as int[] ?? Get(IN, "ExitPortal") as int[];
                        int[] e = null;
                        if (exit != null && Int(exit, "X").HasValue) e = new[] { Int(exit, "X").Value, Int(exit, "Y") ?? 0, Int(exit, "Z") ?? 0 };
                        else if (exitArr != null && exitArr.Length == 3) e = exitArr;
                        else if (required) e = new[] { 0, 0, 0 };
                        if (e != null) { var ep = NewC(); ep["X"] = e[0]; ep["Y"] = e[1]; ep["Z"] = e[2]; OUT["ExitPortal"] = ep; }
                        return Done(OUT);
                    }

                case "noteblock":
                case "note_block":
                    {
                        OUT = Header("minecraft:noteblock", x, y, z);
                        TE_CustomName(IN, OUT);
                        int note = Int(IN, "note") ?? 0;
                        bool powered = Flag(IN, "powered") ?? false;
                        string s;
                        if (block != null && block.Props != null)
                        {
                            int n; if (block.Props.TryGetValue("note", out s) && int.TryParse(s, out n)) note = n;
                            if (block.Props.TryGetValue("powered", out s)) powered = s == "true";
                        }
                        OUT["note"] = SB(note);
                        OUT["powered"] = B(powered);
                        return Done(OUT);
                    }

                case "command_block":
                    {
                        OUT = Header("minecraft:command_block", x, y, z);
                        OUT["Command"] = Str(IN, "Command") ?? "";
                        OUT["CustomName"] = PlainText(Get(IN, "CustomName")) ?? "";
                        OUT["SuccessCount"] = Int(IN, "SuccessCount") ?? 0;
                        OUT["LastOutput"] = Str(IN, "LastOutput") ?? "";
                        PutFlag(IN, "TrackOutput", OUT, "TrackOutput", true, 1);
                        PutFlag(IN, "auto", OUT, "auto", true, 0);
                        PutFlag(IN, "powered", OUT, "powered", true, 0);
                        PutFlag(IN, "conditionMet", OUT, "conditionMet", true, 0);
                        // console (LCE) command-block UI modes; defaults match a plain impulse/unconditional/always-active block
                        OUT["LPCommandMode"] = 0;
                        OUT["LPCondionalMode"] = (sbyte)0;     // console spelling (not "Conditional")
                        OUT["LPRedstoneMode"] = (sbyte)0;
                        return Done(OUT);
                    }

                // skulls and flower pots are written by ConsoleConverter's block generator
                case "skull":
                case "flower_pot":
                    return null;
            }

            return Skip(javaId);
        }

        private static D Done(D te) { if (te != null) ConvertedTileEntities++; return te; }
        private static D Skip(string id) { Count(_skippedTileEntities, id); return null; }

        private static D Header(string id, int x, int y, int z)
        {
            var o = NewC();
            o["id"] = id; o["x"] = x; o["y"] = y; o["z"] = z;
            return o;
        }

        private static void AddHostFlags(D o)
        {
            o["CScreatedOnHost"] = (sbyte)1;
            o["CSnamedByRestricted"] = (sbyte)0;
            o["CSownerUUID"] = "";
        }

        private static void TE_CustomName(D IN, D OUT)
        {
            string name = PlainText(Get(IN, "CustomName"));
            if (!string.IsNullOrEmpty(name)) OUT["CustomName"] = name;
        }

        private static int BeaconEffect(D IN, string oldKey, string newKey)
        {
            int? n = Int(IN, oldKey);
            if (n.HasValue) return n.Value;
            string s = Str(IN, newKey);
            int id;
            if (s != null && Effects.TryGetValue(Bare(s), out id)) return id;
            return -1;
        }

        private static D Banner(D IN, int x, int y, int z, BlockRef block)
        {
            var OUT = Header("minecraft:banner", x, y, z);
            TE_CustomName(IN, OUT);

            var patterns = List(IN, "patterns") ?? List(IN, "Patterns");
            if (patterns != null && patterns.Count > 0)
            {
                var outList = new List<object>();
                foreach (D p in patterns.OfType<D>())
                {
                    string code = null; int color = -1;
                    // 1.13 - 1.20.4: {Pattern:"bs", Color:int}      1.20.5+: {pattern:"minecraft:stripe_bottom", color:"red"}
                    // (tag names are matched without case here, so the two layouts are told apart by their values)
                    string pattern = Str(p, "Pattern");
                    if (pattern != null)
                    {
                        string c;
                        if (BannerPatterns.TryGetValue(Bare(pattern), out c)) code = c;
                        else if (pattern.IndexOf(':') < 0 && pattern.Length <= 3) code = pattern;
                    }
                    object colorTag = Get(p, "Color");
                    if (colorTag is string) color = DyeIndex((string)colorTag);
                    else if (IsNum(colorTag)) color = Convert.ToInt32(colorTag);
                    if (code == null || color < 0 || color > 15) continue;

                    var o = NewC();
                    o["Pattern"] = code;
                    o["Color"] = 15 - color;          // console uses dye damage order
                    outList.Add(o);
                }
                if (outList.Count > 0) OUT["Patterns"] = outList;
            }

            int baseColor = block != null ? DyeFromBlockName(block.Name) : -1;
            if (baseColor < 0) { int? b = Int(IN, "Base"); if (b.HasValue) baseColor = 15 - b.Value; }
            if (baseColor >= 0 && baseColor <= 15) OUT["Base"] = 15 - baseColor;
            return Done(OUT);
        }

        private static D Sign(D IN, int x, int y, int z, bool required)
        {
            var OUT = Header("minecraft:sign", x, y, z);
            string[] lines = new string[4];

            var front = Comp(IN, "front_text");
            var messages = List(front, "messages");
            if (messages != null)
            {
                for (int i = 0; i < 4 && i < messages.Count; i++) lines[i] = PlainText(messages[i]);
            }
            else
            {
                for (int i = 0; i < 4; i++) lines[i] = PlainText(Get(IN, "Text" + (i + 1)));
            }

            for (int i = 0; i < 4; i++)
            {
                string t = lines[i] ?? "";
                if (t.Length > 16) t = t.Substring(0, 16);
                if (lines[i] != null || required) OUT["Text" + (i + 1)] = t;
            }
            if (required)
            {
                OUT["Verified"] = (sbyte)1;
                OUT["Censored"] = (sbyte)0;
            }
            return Done(OUT);
        }

        private static D Spawner(D IN, int x, int y, int z, bool required)
        {
            var OUT = Header("minecraft:mob_spawner", x, y, z);
            PutShort(IN, "SpawnCount", OUT, "SpawnCount", required, 4);
            PutShort(IN, "SpawnRange", OUT, "SpawnRange", required, 4);
            PutShort(IN, "Delay", OUT, "Delay", required, 0);
            PutShort(IN, "MinSpawnDelay", OUT, "MinSpawnDelay", required, 200);
            int? maxDelay = Int(IN, "MaxSpawnDelay");
            if (maxDelay.HasValue && maxDelay.Value > 0) OUT["MaxSpawnDelay"] = SH(maxDelay.Value);
            else if (maxDelay.HasValue || required) OUT["MaxSpawnDelay"] = (short)800;
            PutShort(IN, "MaxNearbyEntities", OUT, "MaxNearbyEntities", required, 6);
            PutShort(IN, "RequiredPlayerRange", OUT, "RequiredPlayerRange", required, 16);

            // SpawnData: 1.18+ {entity:{id..}}, older {id..}
            D sd = Comp(IN, "SpawnData");
            D sdEntity = Comp(sd, "entity") ?? (Str(sd, "id") != null ? sd : null);
            if (sdEntity != null)
            {
                string mob = Bare(Str(sdEntity, "id"));
                if (!SpawnerMobs.Contains(mob)) return Skip("mob_spawner (" + mob + ")");
                var e = ConvertEntity(sdEntity, false);
                if (e != null) OUT["SpawnData"] = e;
            }

            var potentials = List(IN, "SpawnPotentials");
            if (potentials != null)
            {
                var outList = new List<object>();
                foreach (D p in potentials.OfType<D>())
                {
                    D ent = Comp(Comp(p, "data"), "entity") ?? Comp(p, "Entity");
                    if (ent == null || !SpawnerMobs.Contains(Bare(Str(ent, "id")))) continue;
                    var e = ConvertEntity(ent, false);
                    if (e == null) continue;
                    var o = NewC();
                    o["Entity"] = e;
                    o["Weight"] = Int(p, "weight") ?? Int(p, "Weight") ?? 1;
                    outList.Add(o);
                }
                OUT["SpawnPotentials"] = outList;
                if (!OUT.ContainsKey("SpawnData")) OUT["SpawnData"] = NewC();
            }
            return Done(OUT);
        }

        /// <summary>Console tile entities for remembered blocks that had no Java block entity (note blocks, beds, ...).</summary>
        public static List<D> CreateMissingTileEntities(HashSet<long> javaTilePositions)
        {
            var result = new List<D>();
            foreach (var kv in _chunkBlocks)
            {
                if (javaTilePositions.Contains(kv.Key)) continue;
                string tileId = TileIdForBlock(kv.Value.Name);
                if (tileId == null) continue;
                long k = kv.Key;
                int x = (int)(k >> 42); if ((x & 0x200000) != 0) x |= unchecked((int)0xFFC00000);
                int y = (int)((k >> 22) & 0xFFFFF);
                int z = (int)(k & 0x3FFFFF); if ((z & 0x200000) != 0) z |= unchecked((int)0xFFC00000);

                var fake = NewC();
                fake["id"] = "minecraft:" + tileId;
                fake["x"] = x; fake["y"] = y; fake["z"] = z;
                var te = ConvertTileEntity(fake, true);
                if (te != null) result.Add(te);
            }
            return result;
        }

        // ==================================================================
        //  MERGE: keep the original (already processed) Java compound, add / fix what main.lua writes
        // ==================================================================

        // tags that hold items: the original code's item handling is kept for these when they already exist
        private static readonly HashSet<string> KeepOriginal = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Items", "Item", "HandItems", "ArmorItems", "SaddleItem", "ArmorItem", "DecorItem", "RecordItem", "Offers", "Passengers"
        };

        /// <summary>
        /// Adds every tag main.lua writes for this entity to 'original' (and corrects same-named tags whose console
        /// type/meaning differs). Nothing is ever removed, and the entity is never dropped.
        /// </summary>
        public static bool MergeEntity(D original)
        {
            if (original == null) return false;
            D console = null;
            try { console = ConvertEntity(original, true); } catch (Exception) { }
            if (console == null) return false;
            Merge(original, console);
            ConvertedEntities++;
            return true;
        }

        // Entity ids of Java 1.10 and older (changed to lower_case ids in 1.11).
        private static readonly Dictionary<string, string> OldEntityIds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "AreaEffectCloud", "area_effect_cloud" }, { "ArmorStand", "armor_stand" }, { "CaveSpider", "cave_spider" }, { "DragonFireball", "dragon_fireball" },
            { "ThrownEgg", "egg" }, { "EnderCrystal", "ender_crystal" }, { "EnderDragon", "ender_dragon" }, { "ThrownEnderpearl", "ender_pearl" },
            { "EyeOfEnderSignal", "eye_of_ender_signal" }, { "FallingSand", "falling_block" }, { "FireworksRocketEntity", "fireworks_rocket" },
            { "EntityHorse", "horse" }, { "ItemFrame", "item_frame" }, { "LavaSlime", "magma_cube" }, { "LeashKnot", "leash_knot" },
            { "MinecartChest", "chest_minecart" }, { "MinecartCommandBlock", "commandblock_minecart" }, { "MinecartFurnace", "furnace_minecart" },
            { "MinecartHopper", "hopper_minecart" }, { "MinecartRideable", "minecart" }, { "MinecartSpawner", "spawner_minecart" }, { "MinecartTNT", "tnt_minecart" },
            { "MushroomCow", "mooshroom" }, { "Ozelot", "ocelot" }, { "PigZombie", "zombie_pigman" }, { "PolarBear", "polar_bear" }, { "PrimedTnt", "tnt" },
            { "ShulkerBullet", "shulker_bullet" }, { "SmallFireball", "small_fireball" }, { "SnowMan", "snowman" }, { "SpectralArrow", "spectral_arrow" },
            { "ThrownPotion", "potion" }, { "ThrownExpBottle", "xp_bottle" }, { "VillagerGolem", "villager_golem" }, { "WitherBoss", "wither" },
            { "WitherSkull", "wither_skull" }, { "XPOrb", "xp_orb" },
        };

        // Tile entity ids of Java 1.10 and older.
        private static readonly Dictionary<string, string> OldTileEntityIds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "Furnace", "furnace" }, { "Chest", "chest" }, { "EnderChest", "ender_chest" }, { "RecordPlayer", "jukebox" }, { "Trap", "dispenser" },
            { "Dropper", "dropper" }, { "Sign", "sign" }, { "MobSpawner", "mob_spawner" }, { "Music", "noteblock" }, { "Piston", "piston" },
            { "Cauldron", "brewing_stand" }, { "EnchantTable", "enchanting_table" }, { "Airportal", "end_portal" }, { "Control", "command_block" },
            { "Beacon", "beacon" }, { "Skull", "skull" }, { "DLDetector", "daylight_detector" }, { "Hopper", "hopper" }, { "Comparator", "comparator" },
            { "FlowerPot", "flower_pot" }, { "Banner", "banner" }, { "Structure", "structure_block" }, { "EndGateway", "end_gateway" },
        };

        private static void ModerniseId(D compound, Dictionary<string, string> oldIds)
        {
            string id = Get(compound, "id") as string;
            if (id == null || id.IndexOf(':') >= 0) return;
            string modern;
            compound["id"] = "minecraft:" + (oldIds.TryGetValue(id, out modern) ? modern : id.ToLowerInvariant());
        }

        /// <summary>Gives a tile entity saved by Java 1.10 or older ("Chest", "MobSpawner") the id later versions use.</summary>
        public static void ModerniseTileEntityId(D tileEntity) { ModerniseId(tileEntity, OldTileEntityIds); }

        /// <summary>
        /// Makes an entity safe to write: old ids ("PigZombie") become the current ones, and riders the console does
        /// not know are taken off. Returns false when the console has no such entity at all - it must not be written.
        /// </summary>
        public static bool PrepareEntity(D entity, int depth = 0)
        {
            if (entity == null || depth > 8) return false;
            ModerniseId(entity, OldEntityIds);
            string id = Str(entity, "id");
            if (string.IsNullOrEmpty(id) || ConsoleEntityId(id) == null || ReadDoubles(entity, "Pos", 3) == null)
            {
                Count(_skippedEntities, string.IsNullOrEmpty(id) ? null : id);
                return false;
            }

            // pre-1.9 "Riding" chains are not supported by the console format
            entity.Remove("Riding");
            var riders = List(entity, "Passengers");
            if (riders != null)
            {
                var kept = new List<object>();
                foreach (object r in riders)
                {
                    D rider = r as D;
                    if (PrepareEntity(rider, depth + 1) && MergeEntity(rider)) kept.Add(rider);
                }
                if (kept.Count > 0) entity["Passengers"] = kept; else entity.Remove("Passengers");
            }
            return true;
        }

        /// <summary>Same as MergeEntity for a tile entity.</summary>
        public static bool MergeTileEntity(D original)
        {
            if (original == null) return false;
            D console = null;
            try { console = ConvertTileEntity(original, true); } catch (Exception) { }
            if (console == null) return false;
            Merge(original, console);
            return true;
        }

        private static void Merge(D original, D console)
        {
            foreach (var kv in console)
            {
                if (kv.Key.Equals("id", StringComparison.OrdinalIgnoreCase))
                {
                    // Always take the console's exact id, including its casing: the console uses "minecraft:ender_Chest"
                    // (capital C), which a case-insensitive check would wrongly leave as Java's lower-case "ender_chest".
                    original["id"] = kv.Value;
                    continue;
                }
                if (KeepOriginal.Contains(kv.Key) && original.ContainsKey(kv.Key)) continue;
                original[kv.Key] = kv.Value;
            }
        }

        // ==================================================================
        //  Ordered NBT writer (keeps insertion order, bool-free typed values)
        // ==================================================================

        /// <summary>Serializes a list of compounds in the same layout ConsoleConverter uses: [10][count][payload...].</summary>
        public static byte[] SerializeCompoundList(IList<D> compounds)
        {
            if (compounds == null || compounds.Count == 0) return null;
            using (var ms = new MemoryStream())
            {
                ms.WriteByte(10);
                WriteI32(ms, compounds.Count);
                foreach (var c in compounds) WriteCompound(ms, c);
                return ms.ToArray();
            }
        }

        public static void WriteCompound(Stream ms, D d)
        {
            foreach (var kv in d)
            {
                if (kv.Key == "_customType") continue;
                byte t = TagType(kv.Value);
                if (t == 0) continue;
                ms.WriteByte(t);
                WriteStr(ms, kv.Key);
                WritePayload(ms, t, kv.Value);
            }
            ms.WriteByte(0);
        }

        private static byte TagType(object v)
        {
            if (v is sbyte || v is byte || v is bool) return 1;
            if (v is short) return 2;
            if (v is int) return 3;
            if (v is long) return 4;
            if (v is float) return 5;
            if (v is double) return 6;
            if (v is byte[]) return 7;
            if (v is string) return 8;
            if (v is List<object>) return 9;
            if (v is D) return 10;
            if (v is int[]) return 11;
            if (v is long[]) return 12;
            return 0;
        }

        private static void WritePayload(Stream ms, byte t, object v)
        {
            switch (t)
            {
                case 1: ms.WriteByte(v is bool ? (byte)((bool)v ? 1 : 0) : v is byte ? (byte)v : (byte)(sbyte)v); break;
                case 2: { short s = (short)v; ms.WriteByte((byte)(s >> 8)); ms.WriteByte((byte)s); break; }
                case 3: WriteI32(ms, (int)v); break;
                case 4: WriteI64(ms, (long)v); break;
                case 5: WriteI32(ms, BitConverter.ToInt32(BitConverter.GetBytes((float)v), 0)); break;
                case 6: WriteI64(ms, BitConverter.DoubleToInt64Bits((double)v)); break;
                case 7: { byte[] b = (byte[])v; WriteI32(ms, b.Length); ms.Write(b, 0, b.Length); break; }
                case 8: WriteStr(ms, (string)v); break;
                case 9:
                    {
                        var list = (List<object>)v;
                        byte et = list.Count > 0 ? TagType(list[0]) : (byte)10;
                        ms.WriteByte(et);
                        WriteI32(ms, list.Count);
                        foreach (object o in list) WritePayload(ms, et, o);
                        break;
                    }
                case 10: WriteCompound(ms, (D)v); break;
                case 11: { int[] a = (int[])v; WriteI32(ms, a.Length); foreach (int i in a) WriteI32(ms, i); break; }
                case 12: { long[] a = (long[])v; WriteI32(ms, a.Length); foreach (long l in a) WriteI64(ms, l); break; }
            }
        }

        private static void WriteI32(Stream ms, int v)
        {
            ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)(v >> 16)); ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v);
        }

        private static void WriteI64(Stream ms, long v)
        {
            for (int i = 56; i >= 0; i -= 8) ms.WriteByte((byte)(v >> i));
        }

        private static void WriteStr(Stream ms, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s ?? "");
            ms.WriteByte((byte)(b.Length >> 8)); ms.WriteByte((byte)b.Length);
            ms.Write(b, 0, b.Length);
        }
    }
}
