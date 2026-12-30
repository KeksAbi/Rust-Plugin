using System.Collections.Generic;
using System.Linq;
using System.Text;
using Oxide.Core;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Map Forge", "Alex", "2.0.0")]
    [Description("Builds the server map: a bigger world, islands for lobby, build plots and arenas far out at sea, walled fight boxes in the landscape")]
    public class MapForge : RustPlugin
    {
        // ---------- layout knobs ----------

        private const int NewSize = 6000;        // the game allows no bigger world
        private const float Shift = -648f;       // the old land moves into one corner; 3 x 216 m keeps the train tunnel grid
        private const float Half = 80f;          // flat square half size: 160 m, more than 50x50 foundations (150 m)
        private const float RimUp = 34f;         // width of the inner slope of the hills around an island
        private const float RimDown = 60f;       // width of the outer slope down to the sea floor
        private const float IslandHeight = 8f;   // the flat part stands this high above the sea
        private const float IslandGap = 400f;    // between two island centres
        private const float Reach = Half + RimUp + RimDown;
        private const float MonumentGap = 50f;   // extra room between a fight box and a monument
        // build islands: plain squares in a grid, flat to a steep edge, without hills around them
        private const float SquareHeight = 5f;
        private const float SquareGap = 260f;    // between two centres: 100 m of water, a boat building station (43 m) fits
        private const float EdgeFlat = 4f;       // the flat part goes this far past the plot
        private const float EdgeDrop = 6f;       // and falls to EdgeDepth within this many metres
        private const float EdgeDepth = -8f;
        private const float EdgeFoot = 40f;      // from there to the sea floor
        private const float SquareReach = Half + EdgeFlat + EdgeDrop + EdgeFoot;
        private const float GridToLand = 260f;   // the nearest land, measured from a centre
        public const string PlotFile = "MapForge_Plots";

        // spots a fight box may never touch
        private const int Forbidden = TerrainTopology.MONUMENT | TerrainTopology.ROAD | TerrainTopology.ROADSIDE |
            TerrainTopology.RIVER | TerrainTopology.RIVERSIDE | TerrainTopology.LAKE | TerrainTopology.LAKESIDE |
            TerrainTopology.RAIL | TerrainTopology.RAILSIDE | TerrainTopology.BUILDING | TerrainTopology.SWAMP |
            TerrainTopology.OCEAN | TerrainTopology.BEACH | TerrainTopology.CLIFF;

        // topology cleared on a plot so nothing there counts as cliff, beach, forest, ocean...
        private const int Cleared = TerrainTopology.CLIFF | TerrainTopology.CLIFFSIDE | TerrainTopology.SUMMIT |
            TerrainTopology.BEACH | TerrainTopology.BEACHSIDE | TerrainTopology.FOREST | TerrainTopology.FORESTSIDE |
            TerrainTopology.OCEAN | TerrainTopology.OCEANSIDE | TerrainTopology.OFFSHORE | TerrainTopology.DECOR |
            TerrainTopology.MOUNTAIN | TerrainTopology.HILLTOP | TerrainTopology.CLUTTER | TerrainTopology.SWAMP;

        private const string Rocks = "assets/bundled/prefabs/autospawn/decor/";

        public class Plot
        {
            public string Key;
            public string Name;
            public string Kind;      // lobby, build, godrock, arena (island), box, duo, facecheck (walled spot in the landscape)
            public int Biome;        // TerrainBiome bit
            public int Splat;        // TerrainSplat bit
            public string Prefab;    // godrock prefab, or null
            public float X, Y, Z;
            public float Size;       // flat square edge in metres
            public float HalfX, HalfZ;   // walls of arenas and boxes
            [Newtonsoft.Json.JsonIgnore] public float Relief;   // how many metres of hill a box may have
            [Newtonsoft.Json.JsonIgnore] public bool Square => Kind == "build" || Kind == "godrock";
            [Newtonsoft.Json.JsonIgnore] public float Span => Square ? SquareReach : Reach;
        }

        public class PlotData
        {
            public string Map;
            public List<Plot> Plots = new List<Plot>();
        }

        // what the map gets, in this order (best spots first: lobby and arenas)
        private static List<Plot> Specs()
        {
            var list = new List<Plot>
            {
                P("lobby", "Lobby", "lobby", TerrainBiome.TEMPERATE, TerrainSplat.GRAVEL),
                A("nuketown", "Nuketown", 42f, 24f, TerrainBiome.TEMPERATE, TerrainSplat.GRASS),
                A("shipment", "Shipment", 24f, 24f, TerrainBiome.ARID, TerrainSplat.GRAVEL),
                A("busdepot", "Bus depot", 36f, 24f, TerrainBiome.ARID, TerrainSplat.DIRT),
                A("ruins", "Ruins", 30f, 30f, TerrainBiome.TUNDRA, TerrainSplat.GRAVEL),
            };
            // four rows of five
            for (int i = 1; i <= 5; i++) list.Add(P("build_grass" + i, "Grass " + i, "build", TerrainBiome.TEMPERATE, TerrainSplat.GRASS));
            for (int i = 1; i <= 5; i++) list.Add(P("build_desert" + i, "Desert " + i, "build", TerrainBiome.ARID, TerrainSplat.SAND));
            for (int i = 1; i <= 5; i++) list.Add(P("build_snow" + i, "Snow " + i, "build", TerrainBiome.ARCTIC, TerrainSplat.SNOW));
            for (int i = 1; i <= 3; i++) list.Add(P("build_tundra" + i, "Tundra " + i, "build", TerrainBiome.TUNDRA, TerrainSplat.GRASS));
            for (int i = 1; i <= 2; i++) list.Add(P("build_jungle" + i, "Jungle " + i, "build", TerrainBiome.JUNGLE, TerrainSplat.GRASS));
            foreach (var c in "abcdefghij")
                list.Add(R("godrock_" + c, "Godrock " + char.ToUpper(c), Rocks + "v3_rock_formations_large/rock_formation_" + c + ".prefab", TerrainBiome.TEMPERATE, TerrainSplat.GRASS));
            foreach (var c in "ab")
                list.Add(R("godrock_arid_" + c, "Desert godrock " + char.ToUpper(c), Rocks + "v3_arid_rock_formations/formation_large_arid_" + c + ".prefab", TerrainBiome.ARID, TerrainSplat.SAND));
            foreach (var c in "abcd")
                list.Add(R("godrock_coast_" + c, "Coastal godrock " + char.ToUpper(c), "assets/content/nature/rock_formations_v2/coastal_prefabs/rock_formation_large_" + c + "_coastal.prefab", TerrainBiome.TEMPERATE, TerrainSplat.SAND));
            return list;
        }

        private static Plot P(string key, string name, string kind, int biome, int splat) =>
            new Plot { Key = key, Name = name, Kind = kind, Biome = biome, Splat = splat, Size = Half * 2f };

        private static Plot A(string key, string name, float halfX, float halfZ, int biome, int splat)
        {
            var p = P("arena_" + key, name, "arena", biome, splat);
            p.HalfX = halfX;
            p.HalfZ = halfZ;
            return p;
        }

        private static Plot R(string key, string name, string prefab, int biome, int splat)
        {
            var p = P(key, name, "godrock", biome, splat);
            p.Prefab = prefab;
            return p;
        }

        // ---------- commands (server console / RCON only) ----------

        // self-check: SetHeight takes 0..1 while GetHeight gives metres (the shaping relies on that); forge.htest <m> repairs the test pixel
        [ConsoleCommand("forge.htest")]
        private void CmdHeightTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var hm = TerrainMeta.HeightMap;
            int i = hm.res / 2, j = hm.res / 2;
            float wanted = arg.GetFloat(0, float.NaN);
            if (!float.IsNaN(wanted)) hm.SetHeight(i, j, (wanted - TerrainMeta.Position.y) / TerrainMeta.Size.y);   // repair a pixel
            float before = hm.GetHeight(i, j);
            hm.SetHeight(i, j, (before - TerrainMeta.Position.y) / TerrainMeta.Size.y);
            float after = hm.GetHeight(i, j);
            Puts("height test: before " + before + " after " + after + (Mathf.Abs(before - after) < 0.05f ? " OK" : " MISMATCH"));
        }

        // after loading the forged map: is every plot flat at its height, and is there rock on the godrock plots?
        [ConsoleCommand("forge.verify")]
        private void CmdVerify(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var data = Interface.Oxide.DataFileSystem.ReadObject<PlotData>(PlotFile);
            if (data == null || data.Plots.Count == 0) { Puts("No plot data."); return; }
            var sb = new StringBuilder("map " + World.Name + "\n");
            int mask = LayerMask.GetMask("Terrain", "World", "Default");
            foreach (var p in data.Plots)
            {
                bool box = p.Kind == "box" || p.Kind == "duo" || p.Kind == "facecheck";
                float reach = box ? p.HalfX : Half;
                float lo = float.MaxValue, hi = float.MinValue;
                for (float dx = -reach + 2f; dx <= reach - 2f; dx += reach / 8f)
                for (float dz = -reach + 2f; dz <= reach - 2f; dz += reach / 8f)
                {
                    float h = TerrainMeta.HeightMap.GetHeight(new Vector3(p.X + dx, 0f, p.Z + dz));
                    lo = Mathf.Min(lo, h);
                    hi = Mathf.Max(hi, h);
                }
                RaycastHit hit;
                float top = Physics.Raycast(new Vector3(p.X, 400f, p.Z), Vector3.down, out hit, 500f, mask) ? hit.point.y : float.NaN;
                string state = box ? "walls " + WallsFound(p, mask) : (hi - lo < 0.5f ? "flat" : p.Kind == "lobby" ? "landscape" : "NOT FLAT") + ", other land in view " + LandInView(p) + " %";
                if (p.Kind == "arena") state += ", walls " + WallsFound(p, mask);
                sb.AppendLine(string.Format("  {0,-22} {1,6:0} {2,6:0} ground {3:0.0}..{4:0.0}  centre top {5:0.0}  {6}", p.Key, p.X, p.Z, lo, hi, top, state));
            }
            Puts(sb.ToString());
        }

        // how much of the horizon shows land beyond the island's own hills, from eye height on the middle and the four edges of the plot
        private static int LandInView(Plot p)
        {
            int seen = 0, all = 0;
            foreach (var from in new[] { Vector2.zero, new Vector2(70f, 0f), new Vector2(-70f, 0f), new Vector2(0f, 70f), new Vector2(0f, -70f) })
            for (int a = 0; a < 72; a++)
            {
                float sin = Mathf.Sin(a * 5f * Mathf.Deg2Rad), cos = Mathf.Cos(a * 5f * Mathf.Deg2Rad), best = -10f;
                float eye = TerrainMeta.HeightMap.GetHeight(new Vector3(p.X + from.x, 0f, p.Z + from.y)) + 1.7f;
                bool visible = false;
                for (float d = 10f; d < 5000f && !visible; d += 10f)
                {
                    var at = new Vector3(p.X + from.x + sin * d, 0f, p.Z + from.y + cos * d);
                    if (Mathf.Abs(at.x) > World.Size / 2f || Mathf.Abs(at.z) > World.Size / 2f) break;
                    float h = TerrainMeta.HeightMap.GetHeight(at), slope = (h - eye) / d;
                    bool own = Mathf.Max(Mathf.Abs(at.x - p.X), Mathf.Abs(at.z - p.Z)) < Reach;
                    if (!own && h > 1f && slope > best) visible = true;
                    best = Mathf.Max(best, slope);
                }
                all++;
                if (visible) seen++;
            }
            return seen * 100 / all;
        }

        // rays from the inside at 4 m above the local ground: every one must end at the concrete wall
        private static string WallsFound(Plot p, int mask)
        {
            int hits = 0, all = 0;
            for (int side = 0; side < 4; side++)
            {
                float yaw = side * 90f, along = side % 2 == 0 ? p.HalfX : p.HalfZ, depth = side % 2 == 0 ? p.HalfZ : p.HalfX;
                var rot = Quaternion.Euler(0f, yaw, 0f);
                for (float a = -along + 1f; a < along; a += 2f)
                {
                    var from = new Vector3(p.X, 0f, p.Z) + rot * new Vector3(a, 0f, depth - 1.2f);
                    from.y = TerrainMeta.HeightMap.GetHeight(from) + 4f;
                    all++;
                    if (Physics.Raycast(from, rot * Vector3.forward, 2.5f, mask)) hits++;
                }
            }
            return hits + "/" + all;
        }

        // forge.prefabs <regex>: list prefab paths the game knows (for picking rocks, building parts...)
        [ConsoleCommand("forge.prefabs")]
        private void CmdPrefabs(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var rx = new System.Text.RegularExpressions.Regex(arg.FullString.ToString().Trim('"'), System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var sb = new StringBuilder();
            int n = 0;
            foreach (var s in GameManifest.Current.pooledStrings)
            {
                string path = s.str.ToString();   // string on staging, StringView on main
                if (!path.EndsWith(".prefab") || !rx.IsMatch(path)) continue;
                sb.AppendLine(path);
                if (++n >= 200) break;
            }
            Puts(n + " prefabs\n" + sb);
        }

        // forge.sockets <prefab>: socket names, sides and local transforms of a building part
        [ConsoleCommand("forge.sockets")]
        private void CmdSockets(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            string prefab = arg.GetString(0);
            var construction = PrefabAttribute.server.Find<Construction>(StringPool.Get(prefab));
            if (construction == null) { Puts("no construction for " + prefab); return; }
            var sb = new StringBuilder(prefab + "\n");
            foreach (var s in construction.allSockets)
                sb.AppendLine(string.Format("  {0} {1}{2} pos {3} rot {4}", s.socketName, s.male ? "M" : "", s.female ? "F" : "", s.position, s.rotation.eulerAngles));
            Puts(sb.ToString());
        }

        // ---------- step 1: the bigger world ----------

        // forge.world <file name>: moves the loaded procedural map into one corner of a 6000 world, the rest is open sea.
        // The running server keeps the old picture: stop it and load the new file.
        [ConsoleCommand("forge.world")]
        private void CmdWorld(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            string name = arg.GetString(0, "");
            var ws = World.Serialization;
            float old = World.Size;
            if (name == "" || ws == null || ws.world == null || ws.world.prefabs.Count == 0 || old >= NewSize) { Puts("Usage: forge.world <new map name>, with the untouched procedural map loaded."); return; }

            var maps = new Dictionary<string, byte[]>
            {
                { "height", Grow(TerrainMeta.HeightMap.ToByteArray(), 2, TerrainMeta.HeightMap.res, old, true) },
                { "water", Grow(TerrainMeta.WaterMap.ToByteArray(), 2, TerrainMeta.WaterMap.res, old, true) },
                { "splat", Grow(TerrainMeta.SplatMap.ToByteArray(), 1, TerrainMeta.SplatMap.res, old, false) },
                { "biome", Grow(TerrainMeta.BiomeMap.ToByteArray(), 1, TerrainMeta.BiomeMap.res, old, false) },
                { "alpha", Grow(TerrainMeta.AlphaMap.ToByteArray(), 1, TerrainMeta.AlphaMap.res, old, false) },
                { "topology", Grow(TerrainMeta.TopologyMap.ToByteArray(), 4, TerrainMeta.TopologyMap.res, old, false) },
            };
            maps["terrain"] = maps["height"];
            foreach (var p in ws.world.prefabs) { var v = p.position; v.x += Shift; v.z += Shift; p.position = v; }
            foreach (var path in ws.world.paths)
                for (int i = 0; i < path.nodes.Count; i++) { var v = path.nodes[i]; v.x += Shift; v.z += Shift; path.nodes[i] = v; }
            ws.ClearMaps();
            foreach (var m in maps) ws.AddMap(m.Key, m.Value);
            ws.world.size = NewSize;
            Puts("Saved " + Write(ws, name) + " (" + old + " into " + NewSize + ", " + ws.world.prefabs.Count + " prefabs, " + ws.world.paths.Count + " paths). Restart with this map, then forge.build.");
        }

        // resamples one terrain map (layout [channel][z][x]) onto the bigger world; outside the old one its border goes on
        private static byte[] Grow(byte[] src, int bytes, int res, float old, bool heights)
        {
            int layer = res * res * bytes, channels = src.Length / layer;
            var dst = new byte[src.Length];
            var at = new float[res];
            for (int i = 0; i < res; i++)
            {
                float world = (heights ? i / (float)(res - 1) : (i + 0.5f) / res) * NewSize - NewSize / 2f;
                float u = (world - Shift + old / 2f) / old;
                at[i] = Mathf.Clamp(heights ? u * (res - 1) : Mathf.Floor(u * res), 0f, res - 1);
            }
            System.Threading.Tasks.Parallel.For(0, res, z =>
            {
                for (int c = 0; c < channels; c++)
                for (int x = 0; x < res; x++)
                {
                    int to = c * layer + (z * res + x) * bytes;
                    if (!heights)
                    {
                        int from = c * layer + ((int)at[z] * res + (int)at[x]) * bytes;
                        for (int b = 0; b < bytes; b++) dst[to + b] = src[from + b];
                        continue;
                    }
                    int x0 = (int)at[x], z0 = (int)at[z], x1 = System.Math.Min(x0 + 1, res - 1), z1 = System.Math.Min(z0 + 1, res - 1);
                    float fx = at[x] - x0, fz = at[z] - z0;
                    float h = (Short(src, (z0 * res + x0) * 2) * (1f - fx) + Short(src, (z0 * res + x1) * 2) * fx) * (1f - fz)
                            + (Short(src, (z1 * res + x0) * 2) * (1f - fx) + Short(src, (z1 * res + x1) * 2) * fx) * fz;
                    short v = (short)System.Math.Round(h);
                    dst[to] = (byte)v;
                    dst[to + 1] = (byte)(v >> 8);
                }
            });
            return dst;
        }

        private static short Short(byte[] a, int i) => (short)(a[i] | a[i + 1] << 8);

        // ---------- step 2: islands and fight boxes ----------

        // forge.build <file name>: raises the islands, walls in the fight boxes, then saves the whole map
        [ConsoleCommand("forge.build")]
        private void CmdBuild(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            string name = arg.GetString(0, "");
            var ws = World.Serialization;
            if (name == "" || ws == null || ws.world == null || World.Size != NewSize) { Puts("Usage: forge.build <new map name>, with the map from forge.world loaded."); return; }

            var specs = Specs();
            string trouble = FindIslands(ws, specs);
            if (trouble != null) { Puts(trouble); return; }
            var data = new PlotData { Map = name + ".map" };
            foreach (var plot in specs)
            {
                if (plot.Square) ShapeSquare(plot); else ShapeTerrain(plot);
                data.Plots.Add(plot);
            }
            int removed = ws.world.prefabs.RemoveAll(p => specs.Any(q => Mathf.Abs(p.position.x - q.X) < q.Span && Mathf.Abs(p.position.z - q.Z) < q.Span));

            foreach (var plot in specs)
            {
                if (plot.Prefab != null) Put(ws, plot.Prefab, new Vector3(plot.X, plot.Y, plot.Z), (plot.Key.GetHashCode() & 0xff) * 1.4f);
                if (plot.Kind != "arena") continue;
                WallRing(ws, plot);
                foreach (var p in Props(plot.Key)) Put(ws, p.Prefab, new Vector3(plot.X + p.X, plot.Y + p.Y, plot.Z + p.Z), p.Yaw);
            }

            var boxes = FindBoxes(ws, specs);
            foreach (var box in boxes)
            {
                removed += Soften(ws, box);
                // nothing that is as high as the wall may stand next to it
                removed += ws.world.prefabs.RemoveAll(p => p.category != "Monument" && Mathf.Abs(Mathf.Max(Mathf.Abs(p.position.x - box.X), Mathf.Abs(p.position.z - box.Z)) - box.HalfX) < 5f);
                WallRing(ws, box);
                data.Plots.Add(box);
            }

            string path = SaveMap(ws, name);
            Interface.Oxide.DataFileSystem.WriteObject(PlotFile, data);
            var sb = new StringBuilder("Saved " + path + " (" + specs.Count + " islands, " + boxes.Count + " fight boxes, " + removed + " prefabs cleared). Next: forge.lobby.\n");
            foreach (var p in data.Plots) sb.AppendLine(string.Format("  {0,-22} {1,7:0} {2,6:0} {3,7:0}", p.Key, p.X, p.Y, p.Z));
            Puts(sb.ToString());
        }

        private static bool Put(WorldSerialization ws, string prefab, Vector3 pos, float yaw)
        {
            uint id = StringPool.Get(prefab);
            if (id == 0) { Interface.Oxide.LogWarning("[Map Forge] unknown prefab " + prefab); return false; }
            ws.AddPrefab("Decor", id, pos, Quaternion.Euler(0f, yaw, 0f), Vector3.one);
            return true;
        }

        // forge.boxes: dry run, where would the fight boxes go?
        [ConsoleCommand("forge.boxes")]
        private void CmdBoxes(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || World.Serialization == null) return;
            var islands = Interface.Oxide.DataFileSystem.ReadObject<PlotData>(PlotFile).Plots.Where(p => p.Kind == "lobby" || p.Kind == "build" || p.Kind == "godrock" || p.Kind == "arena").ToList();
            var boxes = FindBoxes(World.Serialization, islands);
            Puts(boxes.Count + " fight boxes: " + string.Join(", ", boxes.Select(b => b.Key + " " + b.X + "," + b.Z)));
        }

        // forge.islands: dry run, where would the islands go?
        [ConsoleCommand("forge.islands")]
        private void CmdIslands(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || World.Serialization == null) return;
            var specs = Specs();
            Puts(FindIslands(World.Serialization, specs) ?? string.Join("\n", specs.Select(p => string.Format("  {0,-18} {1,7:0} {2,7:0}", p.Key, p.X, p.Z))));
        }

        // a place for every island: the two grids first, they need the most room, then the lobby and the arenas as far from land as possible
        private static string FindIslands(WorldSerialization ws, List<Plot> specs)
        {
            var land = Land();
            var taken = new List<Vector2>();
            var build = specs.Where(p => p.Kind == "build").ToList();
            var rocks = specs.Where(p => p.Kind == "godrock").ToList();
            var other = specs.Where(p => !p.Square).ToList();
            if (!Grid(ws, land, build, 5, taken)) return "No room for the " + build.Count + " build islands.";
            if (!Grid(ws, land, rocks, 4, taken) && !Grid(ws, land, rocks, 2, taken) && !Grid(ws, land, rocks, 8, taken)) return "No room for the " + rocks.Count + " godrock islands.";
            foreach (var p in build.Concat(rocks)) p.Y = SquareHeight;
            var spots = IslandSpots(other.Count, land, taken);
            if (spots.Count < other.Count) return "Only room for " + spots.Count + " of " + other.Count + " other islands.";
            for (int i = 0; i < other.Count; i++) { other[i].X = spots[i].x; other[i].Z = spots[i].y; other[i].Y = IslandHeight; }
            return null;
        }

        // `row` islands next to each other, the rows behind one another; the place whose nearest land is farthest away
        private static bool Grid(WorldSerialization ws, List<Vector2> land, List<Plot> plots, int row, List<Vector2> taken)
        {
            int lines = (plots.Count + row - 1) / row;
            float width = (row - 1) * SquareGap, depth = (lines - 1) * SquareGap, edge = World.Size / 2f - SquareReach - 110f;
            var sights = ws.world.prefabs.Where(p => p.category == "Monument").Select(p => new Vector2(p.position.x, p.position.z)).ToList();
            float best = GridToLand;
            Vector2 corner = Vector2.zero;
            bool found = false;
            for (float x = -edge; x + width <= edge; x += 50f)
            for (float z = -edge; z + depth <= edge; z += 50f)
            {
                System.Func<Vector2, float> away = p => Mathf.Sqrt(Mathf.Pow(Mathf.Max(0f, Mathf.Max(x - p.x, p.x - x - width)), 2f) + Mathf.Pow(Mathf.Max(0f, Mathf.Max(z - p.y, p.y - z - depth)), 2f));
                if (taken.Any(p => away(p) < IslandGap) || sights.Any(p => away(p) < SquareReach + 120f)) continue;
                float near = land.Min(away);
                if (near <= best) continue;
                best = near;
                corner = new Vector2(x, z);
                found = true;
            }
            for (int i = 0; found && i < plots.Count; i++)
            {
                plots[i].X = corner.x + i % row * SquareGap;
                plots[i].Z = corner.y + depth - i / row * SquareGap;
                taken.Add(new Vector2(plots[i].X, plots[i].Z));
            }
            return found;
        }

        private static List<Vector2> Land()
        {
            var land = new List<Vector2>();
            float half = World.Size / 2f;
            for (float x = -half; x <= half; x += 60f)
            for (float z = -half; z <= half; z += 60f)
                if (TerrainMeta.HeightMap.GetHeight(new Vector3(x, 0f, z)) > 0.5f) land.Add(new Vector2(x, z));
            return land;
        }

        // the spots farthest from any land, one after the other
        private static List<Vector2> IslandSpots(int count, List<Vector2> land, List<Vector2> taken)
        {
            float half = World.Size / 2f;
            var free = new List<KeyValuePair<float, Vector2>>();
            float edge = half - Reach - 10f;
            for (float x = -edge; x <= edge; x += 25f)
            for (float z = -edge; z <= edge; z += 25f)
            {
                var p = new Vector2(x, z);
                float d = float.MaxValue;
                foreach (var l in land) d = Mathf.Min(d, (l - p).sqrMagnitude);
                if (d > 500f * 500f) free.Add(new KeyValuePair<float, Vector2>(d, p));
            }
            var picked = new List<Vector2>();
            foreach (var f in free.OrderByDescending(f => f.Key))
            {
                if (picked.Count >= count) break;
                if (picked.Concat(taken).All(p => (p - f.Value).sqrMagnitude >= IslandGap * IslandGap)) picked.Add(f.Value);
            }
            return picked;
        }

        private static readonly KeyValuePair<int, string>[] BoxBiomes =
        {
            new KeyValuePair<int, string>(TerrainBiome.TEMPERATE, "Forest"), new KeyValuePair<int, string>(TerrainBiome.ARID, "Desert"),
            new KeyValuePair<int, string>(TerrainBiome.TUNDRA, "Tundra"), new KeyValuePair<int, string>(TerrainBiome.ARCTIC, "Snow"), new KeyValuePair<int, string>(TerrainBiome.JUNGLE, "Jungle"),
        };

        // random spots in the natural landscape of every biome: one big box for teams, four for duels, two small ones for facecheck
        private static List<Plot> FindBoxes(WorldSerialization ws, List<Plot> islands)
        {
            var rng = new System.Random(1337);
            var found = new List<Plot>();
            var big = ws.world.prefabs.Where(p => { string n = StringPool.Get(p.id); return n.Contains("cliff") || n.Contains("formation_large") || n.Contains("rock_formation_huge") || n.Contains("canyon"); })
                .Select(p => new Vector2(p.position.x, p.position.z)).ToList();
            var monuments = TerrainMeta.Path != null ? TerrainMeta.Path.Monuments.Where(m => m != null).ToList() : new List<MonumentInfo>();
            float half = World.Size / 2f - 100f;
            foreach (var want in new[] { new { Kind = "duo", Half = 36f, Count = 1, Range = 10f, Name = " arena" }, new { Kind = "box", Half = 24f, Count = 4, Range = 8f, Name = " box " }, new { Kind = "facecheck", Half = 12f, Count = 2, Range = 3.5f, Name = " facecheck " } })
            foreach (var biome in BoxBiomes)
            {
                int n = 0;
                // gentle ground first, hilly ground (Soften lowers it, big rocks go) only when there is not enough of it
                for (int tries = 0; tries < 150000 && n < want.Count; tries++)
                {
                    float relax = tries < 25000 ? 1f : 4f;
                    var c = new Vector3((float)(rng.NextDouble() * 2 - 1) * half, 0f, (float)(rng.NextDouble() * 2 - 1) * half);
                    if (TerrainMeta.BiomeMap.GetBiomeMaxType(c) != biome.Key || TerrainMeta.HeightMap.GetHeight(c) < 4f) continue;
                    if (islands.Any(i => Mathf.Abs(i.X - c.x) < Reach + want.Half && Mathf.Abs(i.Z - c.z) < Reach + want.Half)) continue;
                    if (found.Any(f => Mathf.Abs(f.X - c.x) < f.HalfX + want.Half + 60f && Mathf.Abs(f.Z - c.z) < f.HalfZ + want.Half + 60f)) continue;
                    if (relax == 1f && big.Any(b => Mathf.Abs(b.x - c.x) < want.Half + 15f && Mathf.Abs(b.y - c.z) < want.Half + 15f)) continue;
                    if (monuments.Any(m => Mathf.Abs(m.transform.position.x - c.x) < Mathf.Min(m.Bounds.extents.x, 150f) + want.Half + MonumentGap && Mathf.Abs(m.transform.position.z - c.z) < Mathf.Min(m.Bounds.extents.z, 150f) + want.Half + MonumentGap)) continue;
                    float lo = float.MaxValue, hi = float.MinValue, steep = 0f;
                    bool bad = false;
                    for (float dx = -want.Half - 3f; dx <= want.Half + 3f && !bad; dx += 3f)
                    for (float dz = -want.Half - 3f; dz <= want.Half + 3f; dz += 3f)
                    {
                        var p = c + new Vector3(dx, 0f, dz);
                        if ((TerrainMeta.TopologyMap.GetTopology(p) & (relax == 1f ? Forbidden : Forbidden & ~TerrainTopology.CLIFF)) != 0) { bad = true; break; }
                        float h = TerrainMeta.HeightMap.GetHeight(p);
                        lo = Mathf.Min(lo, h);
                        hi = Mathf.Max(hi, h);
                        steep = Mathf.Max(steep, Mathf.Abs(TerrainMeta.HeightMap.GetHeight(p + Vector3.right * 3f) - h), Mathf.Abs(TerrainMeta.HeightMap.GetHeight(p + Vector3.forward * 3f) - h));
                    }
                    if (bad || lo < 3f || hi - lo > want.Range * relax || steep * Mathf.Min(1f, want.Range / (hi - lo)) > 1.7f) continue;
                    n++;
                    found.Add(new Plot
                    {
                        Key = want.Kind + "_" + biome.Value.ToLowerInvariant() + "_" + n, Name = biome.Value + want.Name + (want.Count > 1 ? n.ToString() : ""), Kind = want.Kind, Biome = biome.Key,
                        X = Mathf.Round(c.x), Y = TerrainMeta.HeightMap.GetHeight(c), Z = Mathf.Round(c.z), Size = want.Half * 2f, Relief = want.Range, HalfX = want.Half, HalfZ = want.Half,
                    });
                }
            }
            return found;
        }

        // a box on hilly ground: the same hills, only lower, and the big rocks gone
        private static int Soften(WorldSerialization ws, Plot box)
        {
            var hm = TerrainMeta.HeightMap;
            float lo = float.MaxValue, hi = float.MinValue;
            ForPixels(hm.res, box, box.HalfX, (i, j, x, z) => { float h = hm.GetHeight(i, j); lo = Mathf.Min(lo, h); hi = Mathf.Max(hi, h); });
            if (hi - lo <= box.Relief) return 0;
            float middle = (lo + hi) / 2f, factor = box.Relief / (hi - lo);
            const float blend = 24f;
            ForPixels(hm.res, box, box.HalfX + blend, (i, j, x, z) =>
            {
                float off = Mathf.Max(Mathf.Abs(x - box.X), Mathf.Abs(z - box.Z)) - box.HalfX - 2f;
                float k = Mathf.Lerp(factor, 1f, Smooth(off / (blend - 2f)));
                hm.SetHeight(i, j, (middle + (hm.GetHeight(i, j) - middle) * k - TerrainMeta.Position.y) / TerrainMeta.Size.y);
            });
            box.Y = hm.GetHeight(new Vector3(box.X, 0f, box.Z));
            return ws.world.prefabs.RemoveAll(p => p.category != "Monument" && Mathf.Abs(p.position.x - box.X) < box.HalfX + blend && Mathf.Abs(p.position.z - box.Z) < box.HalfX + blend);
        }

        // grey concrete wall around an arena: 12 m pieces, each stands on the lowest ground under it; a second row where a slope would let players over
        private const string WallPart = "assets/content/structures/perimeter_walls/perimeter_wall_straight.prefab";

        private static void WallRing(WorldSerialization ws, Plot plot)
        {
            for (int side = 0; side < 4; side++)
            {
                float yaw = side * 90f, along = side % 2 == 0 ? plot.HalfX : plot.HalfZ, depth = side % 2 == 0 ? plot.HalfZ : plot.HalfX;
                var rot = Quaternion.Euler(0f, yaw, 0f);
                for (float a = -along + 6f; a < along; a += 12f)
                {
                    float lo = float.MaxValue, hi = float.MinValue;
                    for (float d = -6f; d <= 6f; d += 1f)
                    for (float w = -3f; w <= 0f; w += 1f)
                    {
                        float h = TerrainMeta.HeightMap.GetHeight(new Vector3(plot.X, 0f, plot.Z) + rot * new Vector3(a + d, 0f, depth + w));
                        if (w == 0f) lo = Mathf.Min(lo, h);
                        hi = Mathf.Max(hi, h);
                    }
                    // the piece reaches from its origin 12 m to the left and 6 m up
                    var at = new Vector3(plot.X, lo, plot.Z) + rot * new Vector3(a + 6f, 0f, depth);
                    Put(ws, WallPart, at, yaw);
                    if (lo + 6f - hi < 4.5f) Put(ws, WallPart, at + Vector3.up * 5.9f, yaw);
                }
            }
        }

        // ---------- what stands on the arena islands ----------

        private class Prop { public string Prefab; public float X, Y, Z, Yaw; }

        private const string Ruin = "assets/content/structures/house_ruins/rowhouse_ruin_";
        private const string Box = "assets/content/props/shipping_containers/shipping_container_";
        private const string Cars = "assets/content/vehicles/";

        // x, z in metres from the middle, the same for both sides: Twin adds the part turned by 180 degrees, Four by 90 each
        private static List<Prop> Props(string key)
        {
            var list = new List<Prop>();
            System.Action<string, float, float, float, float> one = (prefab, x, z, yaw, y) => list.Add(new Prop { Prefab = prefab + ".prefab", X = x, Y = y, Z = z, Yaw = yaw });
            System.Action<string, float, float, float, float> twin = (prefab, x, z, yaw, y) => { one(prefab, x, z, yaw, y); one(prefab, -x, -z, yaw + 180f, y); };
            System.Action<string, float, float, float, float> four = (prefab, x, z, yaw, y) => { twin(prefab, x, z, yaw, y); twin(prefab, z, -x, yaw + 90f, y); };
            switch (key)
            {
                case "arena_nuketown":     // two houses with garages look at each other across a street with a bus and a truck
                    twin(Ruin + "2st_9x12", -24f, 8f, 90f, 0f);
                    twin("assets/content/structures/portacabin_buildings/portacabin_building_900_1200_a", -25f, -12f, 270f, 0f);
                    one(Cars + "bus/bus_green", -3.5f, 8f, 12f, 0f);
                    one(Cars + "trailer/trailer_lorry", 4f, -14f, 350f, 0f);
                    twin(Cars + "compact/compact_car_a_light_blue", -13f, -10f, 100f, 0f);
                    twin(Cars + "van/van_e_white", -10f, 20f, 80f, 0f);
                    twin(Cars + "compact/compact_car_a_red", -35f, 17f, 15f, 0f);
                    break;
                case "arena_shipment":     // containers in a pinwheel, tight corners
                    one(Box + "300_a_yellow", 0f, 0f, 45f, 0f);
                    four(Box + "600_a_blue", 7f, 8f, 0f, 0f);
                    four(Box + "900_a_red", 14f, 16.5f, 0f, 0f);
                    four(Box + "300_a_white", 14f, 16.5f, 8f, 3f);
                    break;
                case "arena_busdepot":     // rows of parked buses and trucks
                    twin(Cars + "bus/bus_green", -18f, 7f, 0f, 0f);
                    twin(Cars + "bus/bus_white", -11f, -8f, 0f, 0f);
                    twin(Cars + "bus/bus_white", -4f, 8f, 4f, 0f);
                    twin(Cars + "truck_cabin/truck_trailer_a", -25f, -10f, 350f, 0f);
                    twin(Cars + "van/van_f_yellow", -27f, 14f, 70f, 0f);
                    twin(Cars + "compact/compact_car_a_rusty", 0f, -17f, 80f, 0f);
                    break;
                case "arena_ruins":        // a block of burnt out row houses
                    one(Ruin + "2st_9x12b", 0f, 0f, 45f, 0f);
                    twin(Ruin + "1st_6x12", -16f, 13f, 0f, 0f);
                    twin(Ruin + "2st_6x12", -14f, -14f, 90f, 0f);
                    break;
            }
            return list;
        }

        private static string SaveMap(WorldSerialization ws, string name)
        {
            ws.ClearMaps();
            ws.AddMap("terrain", TerrainMeta.HeightMap.ToByteArray());
            ws.AddMap("height", TerrainMeta.HeightMap.ToByteArray());
            ws.AddMap("splat", TerrainMeta.SplatMap.ToByteArray());
            ws.AddMap("biome", TerrainMeta.BiomeMap.ToByteArray());
            ws.AddMap("alpha", TerrainMeta.AlphaMap.ToByteArray());
            ws.AddMap("topology", TerrainMeta.TopologyMap.ToByteArray());
            ws.AddMap("water", TerrainMeta.WaterMap.ToByteArray());
            ws.world.size = (uint)World.Size;
            return Write(ws, name);
        }

        private static string Write(WorldSerialization ws, string name)
        {
            string folder = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "..", "..", "maps_public"));
            System.IO.Directory.CreateDirectory(folder);
            string path = System.IO.Path.Combine(folder, name + ".map");
            ws.Save(path);
            return path;
        }

        // ---------- lobby landscape ----------

        // forge.lobby <file name>: turns the flat lobby plot of the loaded lobby map into a bowl with four biomes and saves a new map.
        // North = temperate forest, east = desert, south = jungle, west = snow. LobbyWorld builds on the flat pads.
        [ConsoleCommand("forge.lobby")]
        private void CmdLobbyLandscape(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            string name = arg.GetString(0, "");
            var ws = World.Serialization;
            var data = Interface.Oxide.DataFileSystem.ReadObject<PlotData>(PlotFile);
            var plot = data?.Plots.FirstOrDefault(p => p.Key == "lobby");
            if (name == "" || plot == null || ws == null || ws.world == null) { Puts("Usage: forge.lobby <new map name>, with a forged map loaded."); return; }
            var hm = TerrainMeta.HeightMap;
            float lo = float.MaxValue, hi = float.MinValue;
            for (float dx = -70f; dx <= 70f; dx += 10f)
            for (float dz = -70f; dz <= 70f; dz += 10f)
            {
                float h = hm.GetHeight(new Vector3(plot.X + dx, 0f, plot.Z + dz));
                lo = Mathf.Min(lo, h);
                hi = Mathf.Max(hi, h);
            }
            if (hi - lo > 0.5f) { Puts("The lobby plot is not flat any more (" + lo + ".." + hi + "), load the map from forge.build first."); return; }

            var pos = TerrainMeta.Position;
            var size = TerrainMeta.Size;
            const float reach = 120f;
            ForPixels(hm.res, plot, reach, (i, j, x, z) =>
            {
                float delta = LobbyDelta(x - plot.X, z - plot.Z);
                if (delta != 0f) hm.SetHeight(i, j, (hm.GetHeight(i, j) + delta - pos.y) / size.y);
            });

            var splat = TerrainMeta.SplatMap;
            ForPixels(splat.res, plot, reach, (i, j, x, z) =>
            {
                float dx = x - plot.X, dz = z - plot.Z, r = Mathf.Sqrt(dx * dx + dz * dz);
                if (r > 105f) return;
                float patch = Noise(dx, dz, 11f, 300f), rim = Noise(dx, dz, 15f, 500f);
                int sector = LobbySector(dx, dz);
                int s;
                if (r < 13f) s = TerrainSplat.GRAVEL;
                else if (sector == 1) s = rim > 0.62f && r > 60f ? TerrainSplat.STONES : patch > 0.68f ? TerrainSplat.DIRT : TerrainSplat.SAND;
                else if (sector == 3) s = rim > 0.64f && r > 60f ? TerrainSplat.ROCK : TerrainSplat.SNOW;
                else if (rim > 0.62f && r > 60f) s = TerrainSplat.ROCK;
                else s = patch > 0.6f ? TerrainSplat.FOREST : TerrainSplat.GRASS;
                splat.SetSplat(i, j, s);
            });

            int[] biomes = { TerrainBiome.TEMPERATE, TerrainBiome.ARID, TerrainBiome.JUNGLE, TerrainBiome.ARCTIC };
            var biome = TerrainMeta.BiomeMap;
            ForPixels(biome.res, plot, reach, (i, j, x, z) =>
            {
                float dx = x - plot.X, dz = z - plot.Z, r = Mathf.Sqrt(dx * dx + dz * dz);
                if (r < 108f) biome.SetBiome(i, j, r < 13f ? TerrainBiome.TEMPERATE : biomes[LobbySector(dx, dz)]);
            });

            // monument topology keeps ore, animals and junk piles out
            var topo = TerrainMeta.TopologyMap;
            ForPixels(topo.res, plot, reach, (i, j, x, z) =>
            {
                float dx = x - plot.X, dz = z - plot.Z;
                if (dx * dx + dz * dz < 108f * 108f) topo.AddTopology(i, j, TerrainTopology.MONUMENT);
            });

            // rocks: a broken ring on the rim, a few small ones as cover
            string[][] large =
            {
                new[] { "v3_rock_formations/rock_formation_medium_a", "v3_rock_formations/rock_formation_medium_c", "v3_rock_formations/rock_formation_medium_e" },
                new[] { "v3_arid_rock_formations/formation_medium_arid_a", "v3_arid_rock_formations/formation_medium_arid_b", "v3_arid_rock_formations/formation_medium_arid_d" },
                new[] { "v3_rock_formations/rock_formation_medium_b", "v3_rock_formations/rock_formation_medium_d", "v3_rock_formations/rock_formation_medium_e" },
                new[] { "coastal_rocks_large_arctic/coastal_rocks_large_a", "coastal_rocks_large_arctic/coastal_rocks_large_c", "coastal_rocks_large_arctic/coastal_rocks_large_e" },
            };
            var rng = new System.Random(77);
            int rocks = 0;
            for (int n = 0; n < 18; n++)
            {
                float angle = (n * 20f + (float)rng.NextDouble() * 10f) * Mathf.Deg2Rad, r = 74f + (float)rng.NextDouble() * 14f;
                var set = large[LobbySector(Mathf.Sin(angle) * r, Mathf.Cos(angle) * r)];
                rocks += AddRock(ws, plot, set[rng.Next(set.Length)], angle, r, 0.8f, rng);
            }
            for (int n = 0; n < 60 && rocks < 30; n++)
            {
                float angle = (float)rng.NextDouble() * Mathf.PI * 2f, r = 30f + (float)rng.NextDouble() * 26f;
                float dx = Mathf.Sin(angle) * r, dz = Mathf.Cos(angle) * r;
                if (Mathf.Abs(dx) < 13f || Mathf.Abs(dz) < 13f) continue;   // sight lines to the target stands
                rocks += AddRock(ws, plot, "v3_rock_formations_small/rock_formation_small_" + "abcd"[rng.Next(4)], angle, r, 0.3f, rng);
            }
            Puts("Saved " + SaveMap(ws, name) + " with the lobby landscape, " + rocks + " rocks. Load it, then run lobbyworld.build.");
        }

        private static int AddRock(WorldSerialization ws, Plot plot, string rock, float angle, float r, float sink, System.Random rng)
        {
            uint id = StringPool.Get(Rocks + rock + ".prefab");
            if (id == 0) return 0;
            var p = new Vector3(plot.X + Mathf.Sin(angle) * r, 0f, plot.Z + Mathf.Cos(angle) * r);
            p.y = TerrainMeta.HeightMap.GetHeight(p) - sink;
            ws.AddPrefab("Decor", id, p, Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f), Vector3.one);
            return 1;
        }

        private static float Noise(float x, float z, float scale, float seed) => Mathf.PerlinNoise(x / scale + seed, z / scale + seed);

        private static float Smooth(float t)
        {
            t = Mathf.Clamp01(t);
            return t * t * (3f - 2f * t);
        }

        // 0 north, 1 east, 2 south, 3 west; the borders wander a little
        private static int LobbySector(float dx, float dz)
        {
            float angle = Mathf.Atan2(dx, dz) * Mathf.Rad2Deg + (Noise(dx, dz, 24f, 900f) - 0.5f) * 40f;
            return Mathf.FloorToInt(Mathf.Repeat(angle + 45f, 360f) / 90f) % 4;
        }

        // metres added to the flat plot: platform hill in the middle, rolling ground, a ridge all round
        private static float LobbyDelta(float dx, float dz)
        {
            float r = Mathf.Sqrt(dx * dx + dz * dz);
            float hill = 3f * Smooth((21f - r) / 9.5f);
            float ground = (Noise(dx, dz, 26f, 100f) - 0.5f) * 5f * Smooth((r - 21f) / 10f) * Smooth((100f - r) / 20f);
            float ridge = (9f + 12f * Noise(dx, dz, 22f, 200f)) * Smooth((r - 58f) / 32f) * Smooth((118f - r) / 24f);
            // flat pads for the target stands (LobbyWorld.Stand): 25 m north, 40 m east, 55 m south
            float pad = 1f;
            foreach (var c in new[] { new Vector2(0f, 25.5f), new Vector2(43.5f, 0f), new Vector2(0f, -55.5f) })
                pad = Mathf.Min(pad, Smooth((Vector2.Distance(new Vector2(dx, dz), c) - 7.5f) / 7f));
            return hill + (ground + ridge) * pad;
        }

        // ---------- shaping ----------

        // 0 on the flat square, then metres from it (rounded corners)
        private static float Off(Plot plot, float x, float z)
        {
            float dx = Mathf.Max(0f, Mathf.Abs(x - plot.X) - Half), dz = Mathf.Max(0f, Mathf.Abs(z - plot.Z) - Half);
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        // an island out of the sea floor: flat in the middle, a ring of hills that hides everything else, a beach
        private static void ShapeTerrain(Plot plot)
        {
            var pos = TerrainMeta.Position;
            var size = TerrainMeta.Size;

            var hm = TerrainMeta.HeightMap;
            ForPixels(hm.res, plot, Reach, (i, j, x, z) =>
            {
                float off = Off(plot, x, z);
                if (off >= RimUp + RimDown) return;
                float top = plot.Y + 24f + 14f * Noise(x - plot.X, z - plot.Z, 30f, 40f + plot.X);
                float h = off <= RimUp ? Mathf.Lerp(plot.Y, top, Smooth(off / RimUp)) : Mathf.Lerp(top, Mathf.Min(hm.GetHeight(i, j), -3f), Smooth((off - RimUp) / RimDown));
                hm.SetHeight(i, j, (h - pos.y) / size.y);   // SetHeight takes 0..1, GetHeight gives metres
            });

            int hills = plot.Biome == TerrainBiome.ARID ? TerrainSplat.SAND : plot.Biome == TerrainBiome.ARCTIC ? TerrainSplat.SNOW : TerrainSplat.GRASS;
            var splat = TerrainMeta.SplatMap;
            ForPixels(splat.res, plot, Reach, (i, j, x, z) =>
            {
                float off = Off(plot, x, z), noise = Noise(x - plot.X, z - plot.Z, 12f, 700f);
                if (off < RimUp + RimDown) splat.SetSplat(i, j, off < 2f ? plot.Splat : off > RimUp + RimDown * 0.6f ? TerrainSplat.SAND : noise > 0.68f ? TerrainSplat.ROCK : noise < 0.35f && hills == TerrainSplat.GRASS ? TerrainSplat.FOREST : hills);
            });

            var biome = TerrainMeta.BiomeMap;
            ForPixels(biome.res, plot, Reach, (i, j, x, z) => { if (Off(plot, x, z) < RimUp + RimDown) biome.SetBiome(i, j, plot.Biome); });

            // trees grow on the hills; on arenas and in the lobby nothing grows (monument)
            var topo = TerrainMeta.TopologyMap;
            ForPixels(topo.res, plot, Reach, (i, j, x, z) =>
            {
                float off = Off(plot, x, z);
                if (off >= RimUp + RimDown * 0.65f) return;
                topo.RemoveTopology(i, j, Cleared);
                topo.AddTopology(i, j, TerrainTopology.MAINLAND | (off > 4f ? TerrainTopology.FOREST : TerrainTopology.FIELD | (plot.Kind == "arena" ? TerrainTopology.MONUMENT : 0)));
            });
        }

        // a build island: one flat square with a steep edge all round, water right behind it
        private static void ShapeSquare(Plot plot)
        {
            var pos = TerrainMeta.Position;
            var size = TerrainMeta.Size;
            const float foot = EdgeFlat + EdgeDrop;
            var hm = TerrainMeta.HeightMap;
            ForPixels(hm.res, plot, SquareReach, (i, j, x, z) =>
            {
                float off = Off(plot, x, z);
                if (off >= foot + EdgeFoot) return;
                float h = off <= EdgeFlat ? plot.Y : off <= foot ? Mathf.Lerp(plot.Y, EdgeDepth, (off - EdgeFlat) / EdgeDrop)
                    : Mathf.Lerp(EdgeDepth, Mathf.Min(hm.GetHeight(i, j), EdgeDepth), Smooth((off - foot) / EdgeFoot));
                hm.SetHeight(i, j, (h - pos.y) / size.y);
            });
            var splat = TerrainMeta.SplatMap;
            ForPixels(splat.res, plot, SquareReach, (i, j, x, z) =>
            {
                float off = Off(plot, x, z);
                if (off < foot + EdgeFoot) splat.SetSplat(i, j, off < foot ? plot.Splat : TerrainSplat.SAND);
            });
            var biome = TerrainMeta.BiomeMap;
            ForPixels(biome.res, plot, SquareReach, (i, j, x, z) => { if (Off(plot, x, z) < foot + EdgeFoot) biome.SetBiome(i, j, plot.Biome); });
            // LobbyWorld keeps trees, ore and the rest off the plots: a topology that stops them would stop building too
            var topo = TerrainMeta.TopologyMap;
            ForPixels(topo.res, plot, SquareReach, (i, j, x, z) =>
            {
                if (Off(plot, x, z) >= foot) return;
                topo.RemoveTopology(i, j, Cleared);
                topo.AddTopology(i, j, TerrainTopology.MAINLAND | TerrainTopology.FIELD);
            });
        }

        private static void ForPixels(int res, Plot plot, float reach, System.Action<int, int, float, float> act)
        {
            var pos = TerrainMeta.Position;
            var size = TerrainMeta.Size;
            int x0 = Mathf.Clamp(Mathf.FloorToInt((plot.X - reach - pos.x) / size.x * (res - 1)), 0, res - 1);
            int x1 = Mathf.Clamp(Mathf.CeilToInt((plot.X + reach - pos.x) / size.x * (res - 1)), 0, res - 1);
            int z0 = Mathf.Clamp(Mathf.FloorToInt((plot.Z - reach - pos.z) / size.z * (res - 1)), 0, res - 1);
            int z1 = Mathf.Clamp(Mathf.CeilToInt((plot.Z + reach - pos.z) / size.z * (res - 1)), 0, res - 1);
            for (int j = z0; j <= z1; j++)
            for (int i = x0; i <= x1; i++)
                act(i, j, pos.x + i / (float)(res - 1) * size.x, pos.z + j / (float)(res - 1) * size.z);
        }
    }
}
