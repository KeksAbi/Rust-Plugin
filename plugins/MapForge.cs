using System.Collections.Generic;
using System.Linq;
using System.Text;
using Oxide.Core;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Map Forge", "Alex", "1.1.0")]
    [Description("Builds the lobby map from the loaded map: flat build plots per biome and godrock, flat arena plots")]
    public class MapForge : RustPlugin
    {
        // ---------- layout knobs ----------

        private const float Half = 80f;          // flat square half size: 160 m, more than 50x50 foundations (150 m)
        private const float Blend = 40f;         // slope from the flat square back to the old terrain
        private const float Sample = 15f;        // sample spacing when judging a spot
        private const float GridStep = 30f;      // candidate spacing
        private const float EdgeMargin = 160f;   // keep away from the map border
        private const float MonumentGap = 40f;   // extra room around every monument
        private const float MaxLandRange = 45f;  // highest minus lowest point of a land spot
        private const float IslandHeight = 8f;   // plots built out of shallow sea stand this high
        private const float MaxSeaDepth = 160f;  // deepest sea floor a plot may be raised from (islands)
        public const string PlotFile = "MapForge_Plots";

        // spots the forge may never touch
        private const int Forbidden = TerrainTopology.MONUMENT | TerrainTopology.ROAD | TerrainTopology.ROADSIDE |
            TerrainTopology.RIVER | TerrainTopology.RIVERSIDE | TerrainTopology.LAKE | TerrainTopology.LAKESIDE |
            TerrainTopology.RAIL | TerrainTopology.RAILSIDE | TerrainTopology.BUILDING | TerrainTopology.SWAMP;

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
            public string Kind;      // build, godrock, arena, lobby
            public int Biome;        // TerrainBiome bit
            public int Splat;        // TerrainSplat bit
            public string Prefab;    // godrock prefab, or null
            public float X, Y, Z;
            public float Size;       // flat square edge in metres
            public bool Island;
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
                P("arena_paintball", "Paintball", "arena", TerrainBiome.TEMPERATE, TerrainSplat.GRASS),
                P("arena_vorstadt", "Vorstadt", "arena", TerrainBiome.TEMPERATE, TerrainSplat.GRASS),
                P("arena_facecheck", "Facecheck", "arena", TerrainBiome.ARID, TerrainSplat.SAND),
                P("arena_duell", "Duell-Boxen", "arena", TerrainBiome.TUNDRA, TerrainSplat.GRAVEL),
                P("arena_container", "Containerhof", "arena", TerrainBiome.ARID, TerrainSplat.DIRT),
                P("build_wiese", "Wiese", "build", TerrainBiome.TEMPERATE, TerrainSplat.GRASS),
                P("build_wald", "Waldboden", "build", TerrainBiome.TEMPERATE, TerrainSplat.FOREST),
                P("build_wueste", "Wüste", "build", TerrainBiome.ARID, TerrainSplat.SAND),
                P("build_schnee", "Schnee", "build", TerrainBiome.ARCTIC, TerrainSplat.SNOW),
                P("build_tundra", "Tundra", "build", TerrainBiome.TUNDRA, TerrainSplat.GRASS),
                P("build_dschungel", "Dschungel", "build", TerrainBiome.JUNGLE, TerrainSplat.FOREST),
                P("build_steine", "Steinfeld", "build", TerrainBiome.ARID, TerrainSplat.STONES),
            };
            foreach (var c in "abcdefghij")
                list.Add(R("godrock_" + c, "Godrock " + char.ToUpper(c), Rocks + "v3_rock_formations_large/rock_formation_" + c + ".prefab", TerrainBiome.TEMPERATE, TerrainSplat.GRASS));
            foreach (var c in "ab")
                list.Add(R("godrock_arid_" + c, "Wüsten-Godrock " + char.ToUpper(c), Rocks + "v3_arid_rock_formations/formation_large_arid_" + c + ".prefab", TerrainBiome.ARID, TerrainSplat.SAND));
            foreach (var c in "abcd")
                list.Add(R("godrock_coast_" + c, "Küsten-Godrock " + char.ToUpper(c), "assets/content/nature/rock_formations_v2/coastal_prefabs/rock_formation_large_" + c + "_coastal.prefab", TerrainBiome.TEMPERATE, TerrainSplat.SAND));
            return list;
        }

        private static Plot P(string key, string name, string kind, int biome, int splat) =>
            new Plot { Key = key, Name = name, Kind = kind, Biome = biome, Splat = splat, Size = Half * 2f };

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
                float lo = float.MaxValue, hi = float.MinValue;
                for (float dx = -Half + 5f; dx <= Half - 5f; dx += 10f)
                for (float dz = -Half + 5f; dz <= Half - 5f; dz += 10f)
                {
                    float h = TerrainMeta.HeightMap.GetHeight(new Vector3(p.X + dx, 0f, p.Z + dz));
                    lo = Mathf.Min(lo, h);
                    hi = Mathf.Max(hi, h);
                }
                RaycastHit hit;
                float top = Physics.Raycast(new Vector3(p.X, 400f, p.Z), Vector3.down, out hit, 500f, mask) ? hit.point.y : float.NaN;
                sb.AppendLine(string.Format("  {0,-20} ground {1:0.0}..{2:0.0}  centre top {3:0.0}  {4}", p.Key, lo, hi, top,
                    hi - lo < 0.5f ? "flat" : p.Kind == "lobby" ? "landscape" : "NOT FLAT"));
            }
            Puts(sb.ToString());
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

        [ConsoleCommand("forge.scan")]
        private void CmdScan(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var land = new List<Spot>();
            var sea = new List<Spot>();
            FindSpots(land, sea);
            Puts("land spots " + land.Count + ", sea spots " + sea.Count + "; picked " + Pick(land, sea, Specs().Count).Count + " of " + Specs().Count +
                 "; rejected: monument " + _rejMonument + ", topology " + _rejTopology + ", steep " + _rejSteep + ", deep/mixed " + _rejWater);
            var bits = new StringBuilder();
            foreach (var pair in _rejBits.OrderByDescending(p => p.Value).Take(8)) bits.Append(" " + pair.Key + "=" + pair.Value);
            Puts("forbidden topology hits:" + bits);
        }

        private int _rejMonument, _rejTopology, _rejSteep, _rejWater;
        private readonly Dictionary<int, int> _rejBits = new Dictionary<int, int>();

        // forge.build <file name>: flattens and paints the plots on the live terrain, then saves the whole map
        [ConsoleCommand("forge.build")]
        private void CmdBuild(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            string name = arg.GetString(0, "lobby_v1");
            var ws = World.Serialization;
            if (ws == null || ws.world == null || ws.world.prefabs.Count == 0) { Puts("No map data loaded."); return; }

            var specs = Specs();
            var land = new List<Spot>();
            var sea = new List<Spot>();
            FindSpots(land, sea);
            var spots = Pick(land, sea, specs.Count);
            if (spots.Count < specs.Count) Puts("Only room for " + spots.Count + " of " + specs.Count + " plots, the rest are left out.");

            var data = new PlotData { Map = name + ".map" };
            for (int i = 0; i < spots.Count; i++)
            {
                var plot = specs[i];
                var s = spots[i];
                plot.X = Mathf.Round(s.X);
                plot.Z = Mathf.Round(s.Z);
                plot.Island = s.Sea;
                plot.Y = s.Sea ? IslandHeight : Mathf.Round(Mathf.Max(s.Median, IslandHeight * 0.5f));
                data.Plots.Add(plot);
            }

            foreach (var plot in data.Plots) ShapeTerrain(plot);
            int removed = ClearPrefabs(ws, data.Plots);
            foreach (var plot in data.Plots)
            {
                if (plot.Prefab == null) continue;
                uint id = StringPool.Get(plot.Prefab);
                if (id == 0) { Puts("Unknown prefab " + plot.Prefab); continue; }
                ws.AddPrefab("Decor", id, new Vector3(plot.X, plot.Y, plot.Z), Quaternion.Euler(0f, (plot.Key.GetHashCode() & 0xff) * 1.4f, 0f), Vector3.one);
            }

            string path = SaveMap(ws, name);
            Interface.Oxide.DataFileSystem.WriteObject(PlotFile, data);

            var sb = new StringBuilder();
            sb.AppendLine("Saved " + path + " (" + data.Plots.Count + " plots, " + removed + " prefabs cleared).");
            foreach (var p in data.Plots) sb.AppendLine(string.Format("  {0,-22} {1,7:0} {2,6:0} {3,7:0} {4}", p.Key, p.X, p.Y, p.Z, p.Island ? "island" : ""));
            Puts(sb.ToString());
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

        // ---------- finding spots ----------

        private class Spot
        {
            public float X, Z, Score, Median;
            public bool Sea;
        }

        private void FindSpots(List<Spot> land, List<Spot> sea)
        {
            float half = World.Size / 2f - EdgeMargin;
            float reach = Half + Blend;
            var monuments = TerrainMeta.Path != null ? TerrainMeta.Path.Monuments : new List<MonumentInfo>();
            var heights = new List<float>();
            for (float x = -half; x <= half; x += GridStep)
            for (float z = -half; z <= half; z += GridStep)
            {
                bool near = false;
                foreach (var m in monuments)
                {
                    if (m == null) continue;
                    // lakes, canyons and swamps count as monuments with huge bounds; their topology already keeps us out
                    float r = Mathf.Min(Mathf.Max(m.Bounds.extents.x, m.Bounds.extents.z), 120f) + reach + MonumentGap;
                    if (Mathf.Abs(m.transform.position.x - x) < r && Mathf.Abs(m.transform.position.z - z) < r) { near = true; break; }
                }
                if (near) { _rejMonument++; continue; }

                heights.Clear();
                bool bad = false;
                for (float dx = -reach; dx <= reach && !bad; dx += Sample)
                for (float dz = -reach; dz <= reach; dz += Sample)
                {
                    var pos = new Vector3(x + dx, 0f, z + dz);
                    int hit = TerrainMeta.TopologyMap.GetTopology(pos) & Forbidden;
                    if (hit != 0)
                    {
                        bad = true;
                        int n;
                        _rejBits.TryGetValue(hit, out n);
                        _rejBits[hit] = n + 1;
                        break;
                    }
                    heights.Add(TerrainMeta.HeightMap.GetHeight(pos));
                }
                if (bad || heights.Count == 0) { _rejTopology++; continue; }
                heights.Sort();
                float lo = heights[0], hi = heights[heights.Count - 1], median = heights[heights.Count / 2];
                if (lo > 1f && hi - lo <= MaxLandRange)
                    land.Add(new Spot { X = x, Z = z, Median = median, Score = hi - lo });
                else if (hi < 1f && lo > -MaxSeaDepth)
                    sea.Add(new Spot { X = x, Z = z, Median = median, Score = 1000f - lo, Sea = true });
                else if (lo > 1f) _rejSteep++;
                else _rejWater++;
            }
        }

        // best spots first, land before sea, squares never overlap
        private static List<Spot> Pick(List<Spot> land, List<Spot> sea, int count)
        {
            float gap = (Half + Blend) * 2f + 20f;
            var picked = new List<Spot>();
            foreach (var s in land.OrderBy(s => s.Score).Concat(sea.OrderBy(s => s.Score)))
            {
                if (picked.Count >= count) break;
                bool clash = false;
                foreach (var p in picked) if (Mathf.Abs(p.X - s.X) < gap && Mathf.Abs(p.Z - s.Z) < gap) { clash = true; break; }
                if (!clash) picked.Add(s);
            }
            return picked;
        }

        // ---------- shaping ----------

        // weight 1 on the flat square, smooth fall-off over the blend band, 0 outside (square, not round)
        private static float Weight(Plot plot, float x, float z)
        {
            float d = Mathf.Max(Mathf.Abs(x - plot.X), Mathf.Abs(z - plot.Z));
            if (d <= Half) return 1f;
            if (d >= Half + Blend) return 0f;
            float t = 1f - (d - Half) / Blend;
            return t * t * (3f - 2f * t);
        }

        private static void ShapeTerrain(Plot plot)
        {
            var pos = TerrainMeta.Position;
            var size = TerrainMeta.Size;
            float reach = Half + Blend;

            var hm = TerrainMeta.HeightMap;
            ForPixels(hm.res, plot, reach, (i, j, x, z) =>
            {
                float w = Weight(plot, x, z);
                if (w <= 0f) return;
                hm.SetHeight(i, j, (Mathf.Lerp(hm.GetHeight(i, j), plot.Y, w) - pos.y) / size.y);   // SetHeight takes 0..1, GetHeight gives metres
            });

            var splat = TerrainMeta.SplatMap;
            ForPixels(splat.res, plot, reach, (i, j, x, z) => { if (Weight(plot, x, z) > 0.5f) splat.SetSplat(i, j, plot.Splat); });

            var biome = TerrainMeta.BiomeMap;
            ForPixels(biome.res, plot, reach, (i, j, x, z) => { if (Weight(plot, x, z) > 0.3f) biome.SetBiome(i, j, plot.Biome); });

            var topo = TerrainMeta.TopologyMap;
            ForPixels(topo.res, plot, reach, (i, j, x, z) =>
            {
                if (Weight(plot, x, z) <= 0f) return;
                topo.RemoveTopology(i, j, Cleared);
                topo.AddTopology(i, j, TerrainTopology.FIELD | TerrainTopology.MAINLAND);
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

        // trees, bushes, rocks and the like inside a plot would float or stick out of the new ground
        private static int ClearPrefabs(WorldSerialization ws, List<Plot> plots)
        {
            float reach = Half + Blend;
            return ws.world.prefabs.RemoveAll(p =>
            {
                if (p.category == "Monument") return false;
                foreach (var plot in plots)
                    if (Mathf.Abs(p.position.x - plot.X) < reach && Mathf.Abs(p.position.z - plot.Z) < reach) return true;
                return false;
            });
        }
    }
}
