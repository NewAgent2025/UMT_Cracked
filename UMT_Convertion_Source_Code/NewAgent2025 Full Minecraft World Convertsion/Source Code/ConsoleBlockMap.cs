using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ConsoleNbtConverter
{
    /// <summary>A Java block state: name + properties. Instances are shared (one per distinct state).</summary>
    public sealed class JavaState
    {
        public readonly string Name;                              // "minecraft:oak_stairs"
        public readonly KeyValuePair<string, string>[] Props;     // sorted by key
        public readonly string Key;                               // "minecraft:oak_stairs[facing=north,half=top]"
        public readonly bool IsAir;
        /// <summary>The block connects to / depends on its neighbours: Java works its final shape out when the chunk is first loaded.</summary>
        public readonly bool NeedsUpdate;

        internal JavaState(string name, KeyValuePair<string, string>[] props)
        {
            Name = name;
            Props = props;
            StringBuilder sb = new StringBuilder(name);
            if (props.Length > 0)
            {
                sb.Append('[');
                for (int i = 0; i < props.Length; i++) { if (i > 0) sb.Append(','); sb.Append(props[i].Key).Append('=').Append(props[i].Value); }
                sb.Append(']');
            }
            Key = sb.ToString();
            IsAir = name == "minecraft:air";
            NeedsUpdate = ConsoleBlockMap.DependsOnNeighbours(name, this);
        }

        public string Prop(string key)
        {
            foreach (KeyValuePair<string, string> p in Props) if (p.Key == key) return p.Value;
            return null;
        }

        public Dictionary<string, object> ToNbt()
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["Name"] = Name;
            if (Props.Length > 0)
            {
                Dictionary<string, object> p = new Dictionary<string, object>();
                foreach (KeyValuePair<string, string> kv in Props) p[kv.Key] = kv.Value;
                d["Properties"] = p;
            }
            return d;
        }
    }

    /// <summary>
    /// Console tile value (block id * 16 + data) -> Java block state, built by reading BlocksV2.json backwards.
    ///
    /// A tile can have several rows in the database (every chest "type", every fence connection ...). The state used
    /// here keeps the properties all rows of the tile agree on - that is exactly the part the console really stores.
    /// What the console does not store (connections, stair shapes, double chests, door halves, the colour of beds and
    /// banners, the plant in a flower pot ...) is filled in by ConsoleToJava from the neighbours and tile entities.
    /// </summary>
    public sealed class ConsoleBlockMap
    {
        public const int TileMask = 0x7FFF;          // bit 15 of a tile is the "waterlogged" flag

        private readonly JavaState[] _byTile = new JavaState[TileMask + 1];
        private readonly ConcurrentDictionary<string, JavaState> _states = new ConcurrentDictionary<string, JavaState>(StringComparer.Ordinal);
        private readonly HashSet<string> _waterloggable = new HashSet<string>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<int, int> _unmapped = new ConcurrentDictionary<int, int>();

        public readonly JavaState Air;
        public int MappedTiles { get; private set; }

        // Java blocks that are always under water and have no "waterlogged" property
        private static readonly HashSet<string> AlwaysWet = new HashSet<string>
        {
            "minecraft:kelp", "minecraft:kelp_plant", "minecraft:seagrass", "minecraft:tall_seagrass", "minecraft:bubble_column", "minecraft:water"
        };

        // names of newer Java versions -> the name the same block has in 1.16.5
        private static readonly Dictionary<string, string> TargetNames = new Dictionary<string, string>
        {
            { "minecraft:dirt_path", "minecraft:grass_path" },
            { "minecraft:water_cauldron", "minecraft:cauldron" },
            { "minecraft:short_grass", "minecraft:grass" },
        };

        public static readonly string[] DyeNames =
        {
            "white", "orange", "magenta", "light_blue", "yellow", "lime", "pink", "gray",
            "light_gray", "cyan", "purple", "blue", "brown", "green", "red", "black"
        };

        internal static bool DependsOnNeighbours(string name, JavaState state)
        {
            string n = name.Substring(name.IndexOf(':') + 1);
            if (n.EndsWith("_fence") || n.EndsWith("_fence_gate") || n.EndsWith("_wall") || n.EndsWith("glass_pane") || n.EndsWith("_stairs")) return true;
            switch (n)
            {
                case "iron_bars": case "chest": case "trapped_chest": case "redstone_wire": case "tripwire":
                case "note_block": case "repeater": case "chorus_plant":
                    return true;
                case "melon_stem": case "pumpkin_stem":
                    return state.Prop("age") == "7";
            }
            return false;
        }

        /// <summary>
        /// Properties Java works out from the neighbours are left to Java (they get their default first and are
        /// corrected when the chunk is loaded) - the database rows only carry placeholder values for them.
        /// </summary>
        private static void DropComputed(string name, Dictionary<string, string> props)
        {
            string n = name.Substring(name.IndexOf(':') + 1);
            string[] drop = null;
            if (n.EndsWith("_fence") || n.EndsWith("glass_pane") || n == "iron_bars" || n.EndsWith("_wall") || n == "fire") drop = new[] { "north", "south", "east", "west", "up" };
            else if (n == "redstone_wire" || n == "tripwire") drop = new[] { "north", "south", "east", "west" };
            else if (n == "chorus_plant") drop = new[] { "north", "south", "east", "west", "up", "down" };
            else if (n.EndsWith("_stairs")) drop = new[] { "shape" };
            else if (n == "chest" || n == "trapped_chest") drop = new[] { "type" };
            // in_wall is kept (not dropped): the console stores it, so keeping it makes the gate round-trip exactly;
            // Java still recomputes it from neighbouring walls on load, so keeping the stored value is harmless.
            else if (n == "repeater") drop = new[] { "locked" };
            else if (n == "note_block") drop = new[] { "instrument" };
            else if (n == "vine") drop = new[] { "up" };
            if (drop != null) foreach (string key in drop) props.Remove(key);
        }

        public JavaState State(string name, IEnumerable<KeyValuePair<string, string>> props)
        {
            KeyValuePair<string, string>[] sorted = props == null ? new KeyValuePair<string, string>[0] : props.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray();
            JavaState fresh = new JavaState(name, sorted);
            return _states.GetOrAdd(fresh.Key, fresh);
        }

        public JavaState State(string name, params string[] keyValues)
        {
            List<KeyValuePair<string, string>> props = new List<KeyValuePair<string, string>>();
            for (int i = 0; i + 1 < keyValues.Length; i += 2) props.Add(new KeyValuePair<string, string>(keyValues[i], keyValues[i + 1]));
            return State(name, props);
        }

        /// <summary>Same block with one property set (added or replaced).</summary>
        public JavaState With(JavaState s, string key, string value)
        {
            if (s.Prop(key) == value) return s;
            List<KeyValuePair<string, string>> props = s.Props.Where(p => p.Key != key).ToList();
            props.Add(new KeyValuePair<string, string>(key, value));
            return State(s.Name, props);
        }

        /// <summary>Same properties, other block (bed / banner colours).</summary>
        public JavaState Renamed(JavaState s, string name)
        {
            return s.Name == name ? s : State(name, s.Props);
        }

        public bool CanBeWaterlogged(JavaState s) { return _waterloggable.Contains(s.Name); }
        public bool IsAlwaysWet(JavaState s) { return AlwaysWet.Contains(s.Name); }

        /// <summary>Tiles that had no row (written as air), with how often they were met.</summary>
        public IEnumerable<KeyValuePair<int, int>> Unmapped { get { return _unmapped.OrderByDescending(k => k.Value); } }

        private class Row { public string Name; public SortedDictionary<string, string> Props; }

        public ConsoleBlockMap(string blocksJsonPath)
        {
            Air = State("minecraft:air");
            if (!File.Exists(blocksJsonPath)) throw new FileNotFoundException("BlocksV2.json must be next to the program.", blocksJsonPath);

            Dictionary<int, List<Row>> rows = new Dictionary<int, List<Row>>();
            Dictionary<string, Dictionary<int, int>> idsOfName = new Dictionary<string, Dictionary<int, int>>();

            foreach (Dictionary<string, string> rec in MiniJson.LoadRecords(blocksJsonPath))
            {
                string name, hex, raw;
                if (!rec.TryGetValue("text_type", out name) || string.IsNullOrWhiteSpace(name)) continue;
                if (!rec.TryGetValue("type", out hex) || hex == null) continue;
                hex = hex.Trim();
                int parsed;
                if (hex.Length != 4 || !int.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out parsed)) continue;
                if (name.Any(ch => char.IsUpper(ch))) continue;                       // placeholder rows ("potted_ANY_ITEM_NAME_HERE")

                name = MappingEngine.NormalizeName(name);
                string renamed;
                if (TargetNames.TryGetValue(name, out renamed)) name = renamed;

                int value = (parsed >> 8) | (parsed & 0xFF) << 8;                      // the hex is in file byte order
                int tile = value & TileMask;
                rec.TryGetValue("properties", out raw);
                SortedDictionary<string, string> props = MappingEngine.ParseProperties(raw);
                bool explicitWater = props.ContainsKey("waterlogged");
                props.Remove("waterlogged");
                if ((explicitWater || (value & 0x8000) != 0) && !AlwaysWet.Contains(name) && name != "minecraft:air") _waterloggable.Add(name);

                List<Row> list;
                if (!rows.TryGetValue(tile, out list)) rows[tile] = list = new List<Row>();
                list.Add(new Row { Name = name, Props = props });

                Dictionary<int, int> ids;
                if (!idsOfName.TryGetValue(name, out ids)) idsOfName[name] = ids = new Dictionary<int, int>();
                int n; ids.TryGetValue(tile >> 4, out n); ids[tile >> 4] = n + 1;
            }

            foreach (KeyValuePair<int, List<Row>> kv in rows)
            {
                int id = kv.Key >> 4;
                // the block this tile belongs to: a name whose rows mostly use this block id beats stray rows
                string best = null; int bestScore = -1;
                foreach (IGrouping<string, Row> g in kv.Value.GroupBy(r => r.Name))
                {
                    Dictionary<int, int> ids = idsOfName[g.Key];
                    int mine; ids.TryGetValue(id, out mine);
                    bool home = mine == ids.Values.Max();
                    int score = (home ? 1000000 : 0) + g.Count();
                    if (score > bestScore) { bestScore = score; best = g.Key; }
                }

                List<Row> own = kv.Value.Where(r => r.Name == best).ToList();
                if (own.Any(r => r.Props.Count > 0)) own = own.Where(r => r.Props.Count > 0).ToList();
                Dictionary<string, string> common = new Dictionary<string, string>(own[0].Props);
                foreach (Row r in own.Skip(1))
                    foreach (string key in common.Keys.ToList())
                    {
                        string v;
                        if (!r.Props.TryGetValue(key, out v) || v != common[key]) common.Remove(key);
                    }
                DropComputed(best, common);
                _byTile[kv.Key] = State(best, common);
            }

            // blocks the database has no row for
            for (int d = 0; d < 16; d++)
            {
                string level = d.ToString();
                if (_byTile[8 << 4 | d] == null) _byTile[8 << 4 | d] = State("minecraft:water", "level", level);     // flowing water
                if (_byTile[9 << 4 | d] == null) _byTile[9 << 4 | d] = State("minecraft:water", "level", level);
                if (_byTile[10 << 4 | d] == null) _byTile[10 << 4 | d] = State("minecraft:lava", "level", level);    // flowing lava
                if (_byTile[11 << 4 | d] == null) _byTile[11 << 4 | d] = State("minecraft:lava", "level", level);
                if (_byTile[32 << 4 | d] == null) _byTile[32 << 4 | d] = State("minecraft:dead_bush");
                if (_byTile[217 << 4 | d] == null) _byTile[217 << 4 | d] = Air;                                       // structure void
                JavaState comparator = _byTile[149 << 4 | d];                                                          // 150 = powered comparator
                if (_byTile[150 << 4 | d] == null && comparator != null) _byTile[150 << 4 | d] = With(comparator, "powered", "true");
            }
            _byTile[0] = Air;
            MappedTiles = _byTile.Count(s => s != null);
        }

        /// <summary>Java state of a console tile. Unknown data values fall back to the nearest known one, unknown blocks to air.</summary>
        public JavaState Get(int tile)
        {
            tile &= TileMask;
            JavaState s = _byTile[tile];
            if (s != null) return s;

            int id = tile >> 4, data = tile & 15;
            foreach (int d in new[] { data & 7, data & 3, data & 1, 0 })
            {
                s = _byTile[id << 4 | d];
                if (s != null) { _byTile[tile] = s; return s; }
            }
            for (int d = 0; d < 16; d++)
            {
                s = _byTile[id << 4 | d];
                if (s != null) { _byTile[tile] = s; return s; }
            }
            _unmapped.AddOrUpdate(tile, 1, (k, v) => v + 1);
            return Air;
        }

        public bool Knows(int id)
        {
            for (int d = 0; d < 16; d++) if (_byTile[(id << 4 | d) & TileMask] != null) return true;
            return false;
        }
    }
}
