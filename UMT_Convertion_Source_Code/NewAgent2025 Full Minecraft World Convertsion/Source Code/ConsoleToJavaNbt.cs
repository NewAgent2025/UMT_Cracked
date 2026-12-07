using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ConsoleNbtConverter
{
    using D = Dictionary<string, object>;

    /// <summary>
    /// Console tile entities, entities and item stacks -> Java.
    ///
    /// The console keeps this data in (nearly) the layout of Java 1.12: item id + Damage, numeric enchantments,
    /// plain text names. The "old" output (Java 1.12.2) therefore passes it on with small repairs. The "new" output
    /// (Java 1.16.5) rewrites it to the flattened layout: one item per name, named enchantments, JSON text,
    /// the newer entity ids.
    /// All methods are free of shared state: chunks are converted on several threads.
    /// </summary>
    public sealed class ConsoleToJavaNbt
    {
        private readonly bool _new;
        private readonly ConsoleBlockMap _blocks;
        private readonly Dictionary<string, string> _itemByIdAndDamage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _itemsWithVariants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public ConsoleToJavaNbt(bool newFormat, ConsoleBlockMap blocks, string itemsJsonPath)
        {
            _new = newFormat;
            _blocks = blocks;
            if (newFormat && itemsJsonPath != null && File.Exists(itemsJsonPath)) LoadItems(itemsJsonPath);
        }

        // ------------------------------------------------------------------
        //  Tables
        // ------------------------------------------------------------------

        private static readonly string[] EnchantmentNames = BuildEnchantments();

        private static string[] BuildEnchantments()
        {
            string[] names = new string[128];
            Action<int, string> set = (id, n) => names[id] = "minecraft:" + n;
            set(0, "protection"); set(1, "fire_protection"); set(2, "feather_falling"); set(3, "blast_protection");
            set(4, "projectile_protection"); set(5, "respiration"); set(6, "aqua_affinity"); set(7, "thorns");
            set(8, "depth_strider"); set(9, "frost_walker"); set(10, "binding_curse"); set(16, "sharpness");
            set(17, "smite"); set(18, "bane_of_arthropods"); set(19, "knockback"); set(20, "fire_aspect");
            set(21, "looting"); set(22, "sweeping"); set(32, "efficiency"); set(33, "silk_touch");
            set(34, "unbreaking"); set(35, "fortune"); set(48, "power"); set(49, "punch"); set(50, "flame");
            set(51, "infinity"); set(61, "luck_of_the_sea"); set(62, "lure"); set(65, "loyalty"); set(66, "impaling");
            set(67, "riptide"); set(68, "channeling"); set(70, "mending"); set(71, "vanishing_curse");
            // ids the item database uses for the trident enchantments
            set(80, "impaling"); set(81, "riptide"); set(82, "loyalty"); set(83, "channeling");
            return names;
        }

        // console (= Java 1.12) entity id -> Java 1.16 id
        private static readonly Dictionary<string, string> EntityIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "xp_orb", "experience_orb" }, { "xp_bottle", "experience_bottle" }, { "ender_crystal", "end_crystal" },
            { "villager_golem", "iron_golem" }, { "snowman", "snow_golem" }, { "evocation_illager", "evoker" },
            { "vindication_illager", "vindicator" }, { "illusion_illager", "illusioner" }, { "evocation_fangs", "evoker_fangs" },
            { "zombie_pigman", "zombified_piglin" }, { "commandblock_minecart", "command_block_minecart" },
            { "eye_of_ender_signal", "eye_of_ender" }, { "fireworks_rocket", "firework_rocket" },
            // the console (Update Aquatic) kept the old fish ids; Java 1.13+ renamed them
            { "fish", "cod" }, { "tropicalfish", "tropical_fish" }, { "cod_mob", "cod" }, { "tropical_fish_mob", "tropical_fish" },
        };

        // pre-1.11 names some old saves still carry -> Java 1.12 id
        private static readonly Dictionary<string, string> AncientEntityIds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "Item", "item" }, { "XPOrb", "xp_orb" }, { "Painting", "painting" }, { "ItemFrame", "item_frame" }, { "ArmorStand", "armor_stand" },
            { "Creeper", "creeper" }, { "Skeleton", "skeleton" }, { "Spider", "spider" }, { "Zombie", "zombie" }, { "Slime", "slime" },
            { "Ghast", "ghast" }, { "PigZombie", "zombie_pigman" }, { "Enderman", "enderman" }, { "CaveSpider", "cave_spider" },
            { "Silverfish", "silverfish" }, { "Blaze", "blaze" }, { "LavaSlime", "magma_cube" }, { "EnderDragon", "ender_dragon" },
            { "WitherBoss", "wither" }, { "Bat", "bat" }, { "Witch", "witch" }, { "Endermite", "endermite" }, { "Guardian", "guardian" },
            { "Pig", "pig" }, { "Sheep", "sheep" }, { "Cow", "cow" }, { "Chicken", "chicken" }, { "Squid", "squid" }, { "Wolf", "wolf" },
            { "MushroomCow", "mooshroom" }, { "SnowMan", "snowman" }, { "Ozelot", "ocelot" }, { "VillagerGolem", "villager_golem" },
            { "EntityHorse", "horse" }, { "Rabbit", "rabbit" }, { "Villager", "villager" }, { "EnderCrystal", "ender_crystal" },
            { "MinecartRideable", "minecart" }, { "MinecartChest", "chest_minecart" }, { "MinecartFurnace", "furnace_minecart" },
            { "MinecartTNT", "tnt_minecart" }, { "MinecartHopper", "hopper_minecart" }, { "MinecartSpawner", "spawner_minecart" },
            { "Boat", "boat" }, { "PrimedTnt", "tnt" }, { "FallingSand", "falling_block" }, { "Arrow", "arrow" }, { "Snowball", "snowball" },
            { "PolarBear", "polar_bear" }, { "Shulker", "shulker" },
        };

        private static readonly Dictionary<string, string> AncientTileIds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "Chest", "chest" }, { "Furnace", "furnace" }, { "Trap", "dispenser" }, { "Dropper", "dropper" }, { "Sign", "sign" },
            { "MobSpawner", "mob_spawner" }, { "Music", "noteblock" }, { "Piston", "piston" }, { "Cauldron", "brewing_stand" },
            { "EnchantTable", "enchanting_table" }, { "Airportal", "end_portal" }, { "EnderChest", "ender_chest" }, { "Beacon", "beacon" },
            { "Skull", "skull" }, { "DLDetector", "daylight_detector" }, { "Hopper", "hopper" }, { "Comparator", "comparator" },
            { "FlowerPot", "flower_pot" }, { "Banner", "banner" }, { "RecordPlayer", "jukebox" }, { "Control", "command_block" },
            { "EndGateway", "end_gateway" }, { "Structure", "structure_block" },
        };

        private static readonly string[] HorseIds = { "horse", "donkey", "mule", "zombie_horse", "skeleton_horse" };

        private static readonly Dictionary<int, string> Professions = new Dictionary<int, string>
        {
            { 0 * 16 + 1, "farmer" }, { 0 * 16 + 2, "fisherman" }, { 0 * 16 + 3, "shepherd" }, { 0 * 16 + 4, "fletcher" },
            { 1 * 16 + 1, "librarian" }, { 1 * 16 + 2, "cartographer" }, { 2 * 16 + 1, "cleric" },
            { 3 * 16 + 1, "armorer" }, { 3 * 16 + 2, "weaponsmith" }, { 3 * 16 + 3, "toolsmith" },
            { 4 * 16 + 1, "butcher" }, { 4 * 16 + 2, "leatherworker" }, { 5 * 16 + 1, "nitwit" },
        };

        private static readonly Dictionary<int, string> SpawnEggMobs = new Dictionary<int, string>
        {
            { 65, "bat" }, { 61, "blaze" }, { 59, "cave_spider" }, { 93, "chicken" }, { 92, "cow" }, { 50, "creeper" }, { 58, "enderman" },
            { 67, "endermite" }, { 56, "ghast" }, { 68, "guardian" }, { 100, "horse" }, { 62, "magma_cube" }, { 96, "mooshroom" },
            { 98, "ocelot" }, { 90, "pig" }, { 101, "rabbit" }, { 91, "sheep" }, { 69, "shulker" }, { 60, "silverfish" }, { 51, "skeleton" },
            { 55, "slime" }, { 52, "spider" }, { 94, "squid" }, { 120, "villager" }, { 66, "witch" }, { 95, "wolf" }, { 54, "zombie" },
            { 57, "zombified_piglin" },
        };

        // ------------------------------------------------------------------
        //  Small helpers
        // ------------------------------------------------------------------

        private static string Bare(string id)
        {
            if (id == null) return "";
            int colon = id.IndexOf(':');
            return (colon >= 0 ? id.Substring(colon + 1) : id).ToLowerInvariant();
        }

        public static string JsonText(string plain)
        {
            StringBuilder sb = new StringBuilder("{\"text\":\"");
            foreach (char ch in plain ?? "")
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4")); else sb.Append(ch);
                        break;
                }
            }
            return sb.Append("\"}").ToString();
        }

        /// <summary>Text that already is a JSON component is kept; plain text is wrapped.</summary>
        private static string AsJsonText(object value)
        {
            string s = value as string ?? "";
            string t = s.TrimStart();
            if (t.StartsWith("{") && t.TrimEnd().EndsWith("}") && t.Contains("\"")) return s;
            return JsonText(s);
        }

        private static D Copy(D source)
        {
            D d = new D(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> kv in source) d[kv.Key] = kv.Value;
            return d;
        }

        private static readonly string[] ConsoleOnlyKeys = { "CScreatedOnHost", "CSnamedByRestricted", "CSownerUUID", "bonus" };

        // ------------------------------------------------------------------
        //  Items
        // ------------------------------------------------------------------

        private void LoadItems(string path)
        {
            foreach (Dictionary<string, string> rec in MiniJson.LoadRecords(path))
            {
                string java, console, data;
                if (!rec.TryGetValue("pc_item", out java) || !rec.TryGetValue("console_item", out console)) continue;
                if (string.IsNullOrWhiteSpace(java) || string.IsNullOrWhiteSpace(console)) continue;
                rec.TryGetValue("console_data", out data);
                int damage = 0;
                int at = (data ?? "").IndexOf("Damage, ", StringComparison.Ordinal);
                if (at >= 0)
                {
                    int end = data.IndexOf(',', at + 8);
                    int.TryParse((end < 0 ? data.Substring(at + 8) : data.Substring(at + 8, end - at - 8)).Trim(), out damage);
                }
                java = java.Trim().ToLowerInvariant(); console = console.Trim().ToLowerInvariant();
                if (console == "minecraft:spawn_egg") continue;                         // decided from the egg's entity
                if (java == "minecraft:zombie_pigman_spawn_egg") java = "minecraft:zombified_piglin_spawn_egg";
                string key = console + "|" + damage;
                string existing;
                // several Java items on one console item: the one with the console's own name wins, else the first row
                if (!_itemByIdAndDamage.TryGetValue(key, out existing) || (java == console && existing != console)) _itemByIdAndDamage[key] = java;
                _itemsWithVariants.Add(console);
            }
        }

        /// <summary>Java 1.16 item id for a console item. 'damageUsed' tells whether Damage picked the item (wool colour ...) or is wear.</summary>
        private string JavaItemId(string consoleId, int damage, D tag, out bool damageUsed)
        {
            damageUsed = false;
            string id = (consoleId ?? "").ToLowerInvariant();
            if (id.IndexOf(':') < 0) id = "minecraft:" + id;

            if (id == "minecraft:spawn_egg")
            {
                damageUsed = true;
                string mob = Bare(N.Str(N.Comp(tag, "EntityTag"), "id"));
                if (mob.Length == 0) SpawnEggMobs.TryGetValue(damage, out mob);
                if (string.IsNullOrEmpty(mob)) return "minecraft:pig_spawn_egg";
                string renamed;
                if (EntityIds.TryGetValue(mob, out renamed)) mob = renamed;
                if (mob == "experience_orb" || mob == "end_crystal") mob = "pig";
                return "minecraft:" + mob + "_spawn_egg";
            }

            string java;
            if (_itemByIdAndDamage.TryGetValue(id + "|" + damage, out java))
            {
                // a pass-through item keeps its own name, so its Damage is a variant the console-only item still needs (double_wooden_slab #0..5): preserve it
                damageUsed = !string.Equals(Bare(java), Bare(id), StringComparison.OrdinalIgnoreCase);
                return java;
            }
            if (_itemsWithVariants.Contains(id) && _itemByIdAndDamage.TryGetValue(id + "|0", out java))
            {
                // an item whose Damage normally selects the variant, with a value the table does not know
                if (string.Equals(Bare(java), Bare(id), StringComparison.OrdinalIgnoreCase)) damageUsed = false;
                else damageUsed = !_itemByIdAndDamage.ContainsKey(id + "|1") ? false : true;
                return java;
            }
            return id;
        }

        private List<object> Enchantments(List<object> console)
        {
            if (console == null) return null;
            List<object> result = new List<object>();
            foreach (D e in console.OfType<D>())
            {
                object id = N.Get(e, "id");
                string name = null;
                if (id is string) name = ((string)id).Contains(":") ? (string)id : "minecraft:" + id;
                else if (N.IsNumber(id))
                {
                    int n = Convert.ToInt32(id);
                    if (n >= 0 && n < EnchantmentNames.Length) name = EnchantmentNames[n];
                }
                if (name == null) continue;
                D o = new D();
                o["id"] = name;
                o["lvl"] = (short)N.Int(e, "lvl", 1);
                result.Add(o);
            }
            return result.Count > 0 ? result : null;
        }

        /// <summary>One console item stack -> Java. Returns null for empty / unusable stacks.</summary>
        public D ConvertItem(D item)
        {
            if (item == null || item.Count == 0) return null;
            object idObj = N.Get(item, "id");
            string consoleId = idObj as string;
            if (consoleId == null && N.IsNumber(idObj)) consoleId = LegacyIds.ItemName(Convert.ToInt32(idObj));   // older saves: a number
            if (string.IsNullOrEmpty(consoleId)) return null;
            int count = N.Int(item, "Count", 1);
            if (count <= 0) return null;
            int damage = N.Int(item, "Damage", 0);
            D tag = N.Comp(item, "tag");

            D result = new D();
            if (N.Has(item, "Slot")) result["Slot"] = (sbyte)N.Int(item, "Slot", 0);

            if (!_new)
            {
                // Java 1.12.2 reads the console layout as it is
                result["id"] = consoleId.Contains(":") ? consoleId.ToLowerInvariant() : "minecraft:" + consoleId.ToLowerInvariant();
                result["Count"] = (sbyte)Math.Min(64, count);
                result["Damage"] = (short)damage;
                if (tag != null && tag.Count > 0) result["tag"] = OldItemTag(tag);
                return result;
            }

            bool damageUsed;
            string javaId = JavaItemId(consoleId, damage, tag, out damageUsed);
            if (Bare(javaId) == "air") return null;
            result["id"] = javaId;
            result["Count"] = (sbyte)Math.Min(64, count);

            D outTag = new D();
            if (Bare(javaId) == "filled_map") outTag["map"] = damage;                 // the map number
            else if (!damageUsed && damage > 0) outTag["Damage"] = damage;
            if (tag != null)
            {
                foreach (KeyValuePair<string, object> kv in tag)
                {
                    switch (kv.Key.ToLowerInvariant())
                    {
                        case "ench": { List<object> e = Enchantments(kv.Value as List<object>); if (e != null) outTag["Enchantments"] = e; break; }
                        case "enchantments": { List<object> e = Enchantments(kv.Value as List<object>); if (e != null) outTag["Enchantments"] = e; break; }
                        case "storedenchantments": { List<object> e = Enchantments(kv.Value as List<object>); if (e != null) outTag["StoredEnchantments"] = e; break; }
                        case "display":
                            {
                                D display = kv.Value as D;
                                if (display == null) break;
                                D o = new D();
                                foreach (KeyValuePair<string, object> dv in display)
                                {
                                    if (dv.Key.Equals("Name", StringComparison.OrdinalIgnoreCase) && dv.Value is string) o["Name"] = AsJsonText(dv.Value);
                                    else if (dv.Key.Equals("Lore", StringComparison.OrdinalIgnoreCase) && dv.Value is List<object>)
                                        o["Lore"] = ((List<object>)dv.Value).OfType<string>().Select(l => (object)AsJsonText(l)).ToList();
                                    else if (!dv.Key.Equals("LocName", StringComparison.OrdinalIgnoreCase)) o[dv.Key] = dv.Value;
                                }
                                if (o.Count > 0) outTag["display"] = o;
                                break;
                            }
                        case "blockentitytag":
                            {
                                D bet = kv.Value as D;
                                if (bet == null) break;
                                D o = Copy(bet);
                                List<object> items = N.List(bet, "Items");
                                if (items != null) o["Items"] = ConvertItems(items);
                                foreach (string k in ConsoleOnlyKeys) o.Remove(k);
                                outTag["BlockEntityTag"] = o;
                                break;
                            }
                        case "entitytag":
                            if (!javaId.EndsWith("_spawn_egg") && kv.Value is D) outTag["EntityTag"] = ConvertEntity((D)kv.Value, 0, false) ?? kv.Value;
                            break;
                        case "pages":
                            {
                                List<object> pages = kv.Value as List<object>;
                                if (pages == null) break;
                                bool written = javaId == "minecraft:written_book";
                                outTag["pages"] = pages.OfType<string>().Select(p => (object)(written ? AsJsonText(p) : p)).ToList();
                                break;
                            }
                        case "attributemodifiers":
                            break;                                             // numeric console attribute ids
                        default:
                            outTag[kv.Key] = kv.Value;
                            break;
                    }
                }
            }
            if (outTag.Count > 0) result["tag"] = outTag;
            return result;
        }

        private D OldItemTag(D tag)
        {
            D o = Copy(tag);
            D bet = N.Comp(tag, "BlockEntityTag");
            if (bet != null && N.List(bet, "Items") != null)
            {
                D b = Copy(bet);
                b["Items"] = ConvertItems(N.List(bet, "Items"));
                o["BlockEntityTag"] = b;
            }
            return o;
        }

        public List<object> ConvertItems(List<object> items)
        {
            List<object> result = new List<object>();
            if (items == null) return result;
            foreach (D item in items.OfType<D>())
            {
                D c = ConvertItem(item);
                if (c != null) result.Add(c);
            }
            return result;
        }

        /// <summary>Item of a fixed slot (hand, armour): an empty compound stays an empty compound.</summary>
        private object SlotItem(object value)
        {
            D d = value as D;
            return ConvertItem(d) ?? new D();
        }

        // ------------------------------------------------------------------
        //  Tile entities
        // ------------------------------------------------------------------

        public static string TileId(D tile)
        {
            string id = N.Str(tile, "id") ?? "";
            string modern;
            if (AncientTileIds.TryGetValue(id, out modern)) return modern;
            return Bare(id);
        }

        /// <summary>
        /// Console tile entity -> Java block entity. 'blockName' is the Java block at its position ("new" output)
        /// or null. Returns null when Java keeps nothing for that block (note blocks and flower pots since 1.13).
        /// </summary>
        public D ConvertTileEntity(D tile, string blockName)
        {
            string id = TileId(tile);
            if (id.Length == 0) return null;
            if (!N.Has(tile, "x") || !N.Has(tile, "y") || !N.Has(tile, "z")) return null;
            int x = N.Int(tile, "x", 0), y = N.Int(tile, "y", 0), z = N.Int(tile, "z", 0);

            D o = new D();
            if (_new)
            {
                if (id == "noteblock" || id == "flower_pot" || id == "piston" || id == "structure_block") return null;
                string block = Bare(blockName);
                if (id == "chest" && block == "trapped_chest") id = "trapped_chest";
                if (id == "ender_chest" && block != "ender_chest" && block.Length > 0) return null;
            }

            o["id"] = "minecraft:" + id;
            o["x"] = x; o["y"] = y; o["z"] = z;
            if (_new) o["keepPacked"] = (sbyte)0;

            foreach (KeyValuePair<string, object> kv in tile)
            {
                string key = kv.Key;
                string lower = key.ToLowerInvariant();
                if (lower == "id" || lower == "x" || lower == "y" || lower == "z") continue;
                if (ConsoleOnlyKeys.Any(k => k.Equals(key, StringComparison.OrdinalIgnoreCase))) continue;

                switch (lower)
                {
                    case "items":
                        o["Items"] = ConvertItems(kv.Value as List<object>);
                        break;
                    case "recorditem":
                    case "item":
                        if (kv.Value is D) { D it = ConvertItem((D)kv.Value); if (it != null) { it.Remove("Slot"); o[key] = it; } }
                        else if (!_new) o[key] = kv.Value;                     // flower pot: numeric item id (Java 1.12 reads it)
                        break;
                    case "customname":
                        if (kv.Value is string && ((string)kv.Value).Length > 0) o["CustomName"] = _new ? AsJsonText(kv.Value) : kv.Value;
                        break;
                    case "text1": case "text2": case "text3": case "text4":
                        o["Text" + lower.Substring(4)] = AsJsonText(kv.Value);
                        break;
                    case "base":
                        if (!_new) o["Base"] = kv.Value;                       // 1.13+: the colour is the block itself
                        break;
                    case "patterns":
                        {
                            List<object> list = kv.Value as List<object>;
                            if (list == null) break;
                            List<object> patterns = new List<object>();
                            foreach (D p in list.OfType<D>())
                            {
                                D q = new D();
                                q["Pattern"] = N.Str(p, "Pattern") ?? "b";
                                int color = N.Int(p, "Color", 0);
                                q["Color"] = _new ? 15 - (color & 15) : color;   // dye damage order -> colour id
                                patterns.Add(q);
                            }
                            if (patterns.Count > 0) o["Patterns"] = patterns;
                            break;
                        }
                    case "spawndata":
                        if (kv.Value is D) o["SpawnData"] = SpawnerEntity((D)kv.Value);
                        break;
                    case "spawnpotentials":
                        {
                            List<object> list = kv.Value as List<object>;
                            if (list == null) break;
                            List<object> potentials = new List<object>();
                            foreach (D p in list.OfType<D>())
                            {
                                D entity = N.Comp(p, "Entity");
                                if (entity == null) continue;
                                D q = new D();
                                q["Entity"] = SpawnerEntity(entity);
                                q["Weight"] = Math.Max(1, N.Int(p, "Weight", 1));
                                potentials.Add(q);
                            }
                            if (potentials.Count > 0) o["SpawnPotentials"] = potentials;
                            break;
                        }
                    case "skulltype": case "rot": case "extratype":
                        if (!_new) o[key] = kv.Value;                          // 1.13+: kind and rotation are the block itself
                        break;
                    case "color":
                        if (!_new) o[key] = kv.Value;                          // bed colour
                        break;
                    case "verified": case "censored":
                    case "front_text": case "back_text": case "is_waxed": case "keeppacked": case "components":
                        break;                                                 // leftovers of newer Java versions in converted worlds
                    default:
                        o[key] = kv.Value;
                        break;
                }
            }

            if (id == "sign")
                for (int i = 1; i <= 4; i++) if (!o.ContainsKey("Text" + i)) o["Text" + i] = JsonText("");
            if (id == "mob_spawner" && !o.ContainsKey("SpawnData")) { D pig = new D(); pig["id"] = "minecraft:pig"; o["SpawnData"] = pig; }
            return o;
        }

        private D SpawnerEntity(D entity)
        {
            D o = new D();
            string id = EntityId(N.Str(entity, "id") ?? "pig");
            o["id"] = id;
            return o;
        }

        // ------------------------------------------------------------------
        //  Entities
        // ------------------------------------------------------------------

        /// <summary>Java entity id (with namespace) for a console entity id.</summary>
        private string EntityId(string consoleId)
        {
            string id = consoleId ?? "";
            string modern;
            if (AncientEntityIds.TryGetValue(id, out modern)) id = modern;
            id = Bare(id);
            if (_new && EntityIds.TryGetValue(id, out modern)) id = modern;
            return "minecraft:" + id;
        }

        private static string SnakeCase(string pascal)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < pascal.Length; i++)
            {
                char ch = pascal[i];
                if (char.IsUpper(ch) && i > 0 && !char.IsDigit(pascal[i - 1])) sb.Append('_');
                sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        /// <summary>
        /// Console entity -> Java entity. 'dimension' is not written (Java knows it from the folder).
        /// Returns null for entries that are not entities.
        /// </summary>
        public D ConvertEntity(D entity, int depth, bool needsPosition = true)
        {
            if (entity == null || depth > 6) return null;
            string consoleId = N.Str(entity, "id");
            if (string.IsNullOrEmpty(consoleId)) return null;
            string bare = Bare(AncientEntityIds.ContainsKey(consoleId) ? AncientEntityIds[consoleId] : consoleId);
            if (needsPosition)
            {
                List<object> pos = N.List(entity, "Pos");
                if (pos == null || pos.Count != 3) return null;
            }

            string javaId = EntityId(consoleId);

            // one console entity that is several Java entities
            if (bare == "horse" && N.Has(entity, "HorseType"))
            {
                int type = N.Int(entity, "HorseType", 0);
                if (type >= 0 && type < HorseIds.Length) javaId = "minecraft:" + HorseIds[type];
            }
            if (_new && bare == "ocelot" && N.Int(entity, "CatType", 0) > 0) javaId = "minecraft:cat";

            D o = new D();
            o["id"] = javaId;

            foreach (KeyValuePair<string, object> kv in entity)
            {
                string key = kv.Key;
                switch (key.ToLowerInvariant())
                {
                    case "id": case "uuid": case "dimension": case "hurtby": case "attributes": case "horsetype":
                        break;                                   // console forms Java does not read (it makes its own)
                    case "customname":
                        if (kv.Value is string && ((string)kv.Value).Length > 0) o["CustomName"] = _new ? AsJsonText(kv.Value) : kv.Value;
                        break;
                    case "item": case "saddleitem": case "armoritem": case "decoritem": case "fireworksitem": case "potion": case "trident":
                        if (kv.Value is D) { D it = ConvertItem((D)kv.Value); if (it != null) { it.Remove("Slot"); o[key] = it; } }
                        else o[key] = kv.Value;
                        break;
                    case "items": case "inventory":
                        o[key] = ConvertItems(kv.Value as List<object>);
                        break;
                    case "handitems": case "armoritems":
                        {
                            List<object> list = kv.Value as List<object>;
                            if (list != null) o[key] = list.Select(SlotItem).ToList();
                            break;
                        }
                    case "offers":
                        {
                            D offers = kv.Value as D;
                            List<object> recipes = N.List(offers, "Recipes");
                            if (recipes == null) break;
                            List<object> outRecipes = new List<object>();
                            foreach (D r in recipes.OfType<D>())
                            {
                                D q = Copy(r);
                                foreach (string k in new[] { "buy", "buyB", "sell" })
                                {
                                    D it = ConvertItem(N.Comp(r, k));
                                    if (it != null) { it.Remove("Slot"); q[k] = it; } else q.Remove(k);
                                }
                                if (q.ContainsKey("buy") && q.ContainsKey("sell")) outRecipes.Add(q);
                            }
                            D oo = new D();
                            oo["Recipes"] = outRecipes;
                            o["Offers"] = oo;
                            break;
                        }
                    case "passengers":
                        {
                            List<object> riders = kv.Value as List<object>;
                            if (riders == null) break;
                            List<object> converted = riders.OfType<D>().Select(r => (object)ConvertEntity(r, depth + 1)).Where(r => r != null).ToList();
                            if (converted.Count > 0) o["Passengers"] = converted;
                            break;
                        }
                    case "motive":
                        if (_new && kv.Value is string) o["Motive"] = "minecraft:" + SnakeCase((string)kv.Value);
                        else o[key] = kv.Value;
                        break;
                    case "anger":
                        if (_new && (bare == "zombie_pigman" || bare == "wolf" || bare == "polar_bear" || bare == "villager_golem" || bare == "enderman"))
                            o["AngerTime"] = N.Int(entity, "Anger", 0);
                        else o[key] = kv.Value;
                        break;
                    case "carried": case "carrieddata":
                        if (!_new) o[key] = kv.Value;
                        break;
                    case "profession": case "career": case "careerlevel":
                        if (!_new) o[key] = kv.Value;
                        break;
                    default:
                        o[key] = kv.Value;
                        break;
                }
            }

            // paintings: the console counts the wall the other way round (0 north, 2 south); Java: 0 south, 2 north
            if (bare == "painting" && N.Has(entity, "Facing"))
            {
                int f = N.Int(entity, "Facing", 0);
                o["Facing"] = (sbyte)(f == 0 ? 2 : f == 2 ? 0 : f);
            }

            if (_new)
            {
                // item frames: 1.13+ counts all six directions (2 north, 3 south, 4 west, 5 east)
                if (bare == "item_frame" && N.Has(entity, "Facing"))
                {
                    switch (N.Int(entity, "Facing", 0)) { case 0: o["Facing"] = (sbyte)3; break; case 1: o["Facing"] = (sbyte)4; break; case 2: o["Facing"] = (sbyte)2; break; default: o["Facing"] = (sbyte)5; break; }
                }

                if (bare == "villager" || bare == "zombie_villager")
                {
                    string profession;
                    if (!Professions.TryGetValue(N.Int(entity, "Profession", 0) * 16 + Math.Max(1, N.Int(entity, "Career", 1)), out profession))
                        Professions.TryGetValue(N.Int(entity, "Profession", 0) * 16 + 1, out profession);
                    D data = new D();
                    data["profession"] = "minecraft:" + (profession ?? "farmer");
                    data["level"] = Math.Max(1, Math.Min(5, N.Int(entity, "CareerLevel", 1)));
                    data["type"] = "minecraft:plains";
                    o["VillagerData"] = data;
                    if (bare == "villager" && !o.ContainsKey("Xp")) o["Xp"] = 1;      // keeps the profession and the trades
                }

                if (bare == "enderman")
                {
                    string carried = N.Str(entity, "carried");
                    if (!string.IsNullOrEmpty(carried) && Bare(carried) != "air" && _blocks != null)
                    {
                        bool used;
                        string asItem = JavaItemId(carried, N.Int(entity, "carriedData", 0), null, out used);
                        D state = new D();
                        state["Name"] = asItem == "minecraft:grass" ? "minecraft:grass_block" : asItem;
                        o["carriedBlockState"] = state;
                    }
                }

                if (javaId == "minecraft:cat")
                {
                    int type = N.Int(entity, "CatType", 1);
                    o["CatType"] = type == 2 ? 2 : type == 3 ? 3 : 1;
                }
            }
            return o;
        }
    }
}
