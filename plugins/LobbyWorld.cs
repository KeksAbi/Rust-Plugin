using System.Collections.Generic;
using System.Linq;
using Oxide.Core;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Lobby World", "Alex", "1.1.0")]
    [Description("Builds the lobby hall and the custom arenas on the MapForge plots and protects them")]
    public class LobbyWorld : RustPlugin
    {
        public const string ArenaFile = "LobbyWorld_Arenas";
        private const string EntityFile = "LobbyWorld_Entities";

        private const string Foundation = "assets/prefabs/building core/foundation/foundation.prefab";
        private const string Wall = "assets/prefabs/building core/wall/wall.prefab";
        private const string WallLow = "assets/prefabs/building core/wall.low/wall.low.prefab";
        private const string Floor = "assets/prefabs/building core/floor/floor.prefab";


        private const string SignLarge = "assets/prefabs/deployable/signs/sign.large.wood.prefab";   // 3 x 1.5 m
        private const string SignHuge = "assets/prefabs/deployable/signs/sign.huge.wood.prefab";     // 6 x 2 m
        private const string SignFile = "LobbyWorld_Signs";
        private const string WoodCover = "assets/prefabs/deployable/barricades/barricade.cover.wood.prefab";
        private const string WideCover = "assets/prefabs/deployable/barricades/barricade.cover.wood_double.prefab";   // 3.3 m, twice the normal one
        private const string StoneCover = "assets/prefabs/deployable/barricades/barricade.stone.prefab";
        private const string HighWood = "assets/prefabs/building/wall.external.high.wood/wall.external.high.wood.prefab";
        private const string Trees = "assets/bundled/prefabs/autospawn/resource/";

        private const string BoatStation = "assets/prefabs/deployable/boat building platform/boatbuildingstation.static.prefab";
        private const float PlotHalf = 80f;       // as in MapForge
        private const float StationOut = 94f;     // from the middle of a build island to the platform of its station, in the water behind the east edge

        private const float Cell = 3f;
        private const float Lift = 0.6f;     // foundation tops stand this far above the flat plot

        // wall-female sockets of foundations and floors: side 1 = -z, 2 = -x, 3 = +z, 4 = +x (from forge.sockets)
        private static readonly Vector3[] SidePos = { Vector3.zero, new Vector3(0f, 0f, -1.5f), new Vector3(-1.5f, 0f, 0f), new Vector3(0f, 0f, 1.5f), new Vector3(1.5f, 0f, 0f) };
        private static readonly float[] SideYaw = { 0f, 0f, 90f, 180f, 270f };
        private static readonly Quaternion WallMale = Quaternion.Euler(90f, 90f, 0f);
        public const int S = 1, W = 2, N = 3, E = 4;

        // ---------- data shared with Lobby ----------

        public class Arena
        {
            public string Key;
            public string Name;
            public string Category;          // Custom
            public string Group;             // lanes of one plot share a group
            public float X, Y, Z, Radius;
            public bool Pair;                // made for exactly two players (lanes, boxes)
            public List<float[]> Spawns = new List<float[]>();    // x, y, z, yaw
            public List<float[]> SpawnsA = new List<float[]>();   // team A side
            public List<float[]> SpawnsB = new List<float[]>();   // team B side
        }

        public class ArenaData
        {
            public List<Arena> Arenas = new List<Arena>();
            public float[] LobbySpawn;                    // x, y, z, yaw
            public float[] LobbyCenter;                   // x, y, z
            public List<float[]> Dummies = new List<float[]>();   // standing targets: x, y, z, yaw
        }

        private HashSet<ulong> _ids = new HashSet<ulong>();
        private List<BaseEntity> _spawned = new List<BaseEntity>();

        private void Init()
        {
            _ids = Interface.Oxide.DataFileSystem.ReadObject<HashSet<ulong>>(EntityFile) ?? new HashSet<ulong>();
            _signs = Interface.Oxide.DataFileSystem.ReadObject<List<ulong>>(SignFile) ?? new List<ulong>();
        }

        // a new map starts empty: the remembered numbers would belong to other things there
        private void OnNewSave(string filename)
        {
            _ids.Clear();
            _signs.Clear();
            Interface.Oxide.DataFileSystem.WriteObject(EntityFile, _ids);
            Interface.Oxide.DataFileSystem.WriteObject(SignFile, _signs);
        }

        // ground checks come back when the server loads the save
        private void OnServerInitialized()
        {
            foreach (var id in _ids) Settle(BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity);
            FindView();
            foreach (var p in AnimalPopulations) ConsoleSystem.Run(ConsoleSystem.Option.Server.Quiet(), p, 0);
            foreach (var animal in BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(IsAnimal).ToList()) animal.Kill();
            foreach (var c in NoClutter) ConsoleSystem.Run(ConsoleSystem.Option.Server.Quiet(), c);
            foreach (var clutter in BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => e is HotAirBalloon || e is HalloweenDungeon).ToList()) clutter.Kill();
            foreach (var tree in BaseNetworkable.serverEntities.OfType<TreeEntity>().Where(BlocksView).ToList()) tree.Kill();
            FindPlots();
            ClearIslands();
            // the server may have a new name
            foreach (var id in _signs)
            {
                var sign = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as Signage;
                if (sign != null && sign.PrefabName == SignHuge) PaintSign(sign, ServerName, MenuHint);
            }
        }

        // ---------- no animals on this map: none grow back, and what monuments and ranches spawn goes at once ----------

        private static readonly string[] AnimalPopulations =
        {
            "bear.population", "polarbear.population", "boar.population", "chicken.population", "cow.population", "crabs.population", "crocodile.population", "frog.population",
            "jellyfish.population", "birdflock.crowpopulation", "birdflock.seagullpopulation", "panther.population", "rabbit.population", "ridablehorse.population", "seagullgroup.population",
            "seaturtle.population", "sheep.population", "snakehazard.population", "squirrel.population", "stag.population", "tiger.population", "wolf2.population",

        };

        // these land on the build islands too: balloons, the gingerbread houses and gifts of the Christmas event, the Halloween portals
        private static readonly string[] NoClutter = { "hotairballoon.population 0", "xmasdungeon.xmaspopulation 0", "halloweendungeon.population 0", "xmas.enabled false" };

        // the game keeps every animal in this folder, next to the human NPCs
        private static bool IsAnimal(BaseEntity entity) =>
            entity is RidableHorse || (entity.PrefabName.StartsWith("assets/rust.ai/agents/") && !entity.PrefabName.Contains("/npcplayer/"));

        // the only one: with a second one for trees the server would call just that for a tree
        private void OnEntitySpawned(BaseEntity entity)
        {
            if (entity == null || !(entity is TreeEntity || IsAnimal(entity) || OnBuildPlot(entity))) return;
            // a tick later the build has noted its own trees
            NextTick(() => { if (entity != null && !entity.IsDestroyed && (IsAnimal(entity) || OnBuildPlot(entity) || BlocksView(entity as TreeEntity))) entity.Kill(); });
        }

        // ---------- build islands stay empty: no trees, bushes, ore, hemp, barrels or junk grow on them ----------

        private readonly List<Vector2> _plots = new List<Vector2>();

        private void FindPlots()
        {
            _plots.Clear();
            var plots = Interface.Oxide.DataFileSystem.ReadObject<MapForgePlots>("MapForge_Plots");
            if (plots?.Plots != null) _plots.AddRange(plots.Plots.Where(IsBuildPlot).Select(p => new Vector2(p.X, p.Z)));
        }

        // the islands of lobby_v3 have hills where the station would stand
        private static bool AtSea(MapForgePlot plot) => TerrainMeta.HeightMap.GetHeight(new Vector3(plot.X + StationOut, 0f, plot.Z)) < -3f;

        private static bool IsBuildPlot(MapForgePlot plot) => plot.Kind == "build" || plot.Kind == "godrock";

        // what the map lets grow; a player's own planter crops and boxes are other kinds, and the crates of a /summon stay
        private bool OnBuildPlot(BaseEntity entity)
        {
            if (entity is LockedByEntCrate || entity is HackableLockedCrate || entity is SupplyDrop) return false;
            if (!(entity is ResourceEntity || entity is BushEntity || entity is BasePortal || entity is CollectibleEntity || entity is JunkPile || entity is LootContainer) || entity.OwnerID != 0) return false;
            var at = entity.transform.position;
            foreach (var p in _plots) if (Mathf.Abs(p.x - at.x) < PlotHalf + 12f && Mathf.Abs(p.y - at.z) < PlotHalf + 12f) return true;
            return false;
        }

        // ---------- build islands stay bare: no trees, cacti, bushes, ore or loot ----------

        private const float IslandHalf = 174f;      // MapForge: flat square and the hills around it down to the sea

        // The game draws the places of everything that grows from one weight map per population. The islands get weight 0 there and
        // the wanted number shrinks with it, so the rest of the map keeps its density. Doing it twice changes nothing.
        private void ClearIslands()
        {
            var plots = Interface.Oxide.DataFileSystem.ReadObject<MapForgePlots>("MapForge_Plots");
            var handler = SingletonComponent<SpawnHandler>.Instance;
            if (plots?.Plots == null || handler?.population2distribution == null) return;
            var islands = plots.Plots.Where(p => p.Kind == "build" || p.Kind == "godrock").ToList();
            if (islands.Count == 0) return;
            // one map per step: 117 maps with 4 million cells each at once would freeze the server for seconds
            var maps = new Queue<SpawnDistribution>(handler.population2distribution.Values);
            timer.Repeat(0.1f, maps.Count, () =>
            {
                var d = maps.Dequeue();
                var tree = d.quadtree;
                int size = tree.Size;
                float cell = d.area.x;      // the size of one cell
                var bare = new HashSet<int>();
                foreach (var p in islands)
                {
                    int x0 = Mathf.Max(0, Mathf.FloorToInt((p.X - IslandHalf - d.origin.x) / cell)), x1 = Mathf.Min(size - 1, Mathf.CeilToInt((p.X + IslandHalf - d.origin.x) / cell));
                    int z0 = Mathf.Max(0, Mathf.FloorToInt((p.Z - IslandHalf - d.origin.z) / cell)), z1 = Mathf.Min(size - 1, Mathf.CeilToInt((p.Z + IslandHalf - d.origin.z) / cell));
                    for (int z = z0; z <= z1; z++) for (int x = x0; x <= x1; x++) if (tree.GetValue(0, x, z) > 0) bare.Add(z * size + x);
                }
                if (bare.Count == 0) { if (maps.Count == 0) ClearGrown(islands); return; }
                var map = new byte[size * size];
                double before = 0, after = 0;
                for (int z = 0, i = 0; z < size; z++)
                    for (int x = 0; x < size; x++, i++)
                    {
                        uint v = tree.GetValue(0, x, z);
                        before += v;
                        if (v == 0 || bare.Contains(i)) continue;
                        map[i] = (byte)v;
                        after += v;
                    }
                tree.UpdateValues(map);
                d.Density *= (float)(after / before);
                if (maps.Count == 0) ClearGrown(islands);
            });
        }

        // what already grows there goes in small steps too
        private void ClearGrown(List<MapForgePlot> islands)
        {
            var grown = new Queue<BaseEntity>(BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e =>
            {
                var at = e.transform.position;
                if (!islands.Any(p => Mathf.Abs(at.x - p.X) < IslandHalf && Mathf.Abs(at.z - p.Z) < IslandHalf)) return false;
                return OnBuildPlot(e) || e.GetComponent<Spawnable>()?.Population != null;
            }));
            if (grown.Count == 0) return;
            Puts("Clearing " + grown.Count + " plants, rocks and barrels off " + islands.Count + " build islands.");
            timer.Repeat(0.1f, grown.Count / 300 + 1, () =>
            {
                for (int i = 0; i < 300 && grown.Count > 0; i++) { var e = grown.Dequeue(); if (e != null && !e.IsDestroyed) e.Kill(); }
            });
        }

        // ---------- free view from the platform to the target stands: the map keeps growing trees there ----------

        private Vector3? _viewCenter;
        private readonly List<float[]> _spawnSpots = new List<float[]>();

        private void FindView()
        {
            var data = Interface.Oxide.DataFileSystem.ReadObject<ArenaData>(ArenaFile);
            _spawnSpots.Clear();
            if (data?.Arenas != null) _spawnSpots.AddRange(data.Arenas.SelectMany(a => a.Spawns));
            var c = data?.LobbyCenter;
            _viewCenter = c == null ? (Vector3?)null : new Vector3(c[0], c[1], c[2]);
        }

        private bool BlocksView(TreeEntity tree)
        {
            if (_viewCenter == null || tree == null || tree.net == null || _ids.Contains(tree.net.ID.Value)) return false;   // planted by the build
            var at = tree.transform.position;
            foreach (var s in _spawnSpots) if (Mathf.Abs(s[0] - at.x) < 2f && Mathf.Abs(s[2] - at.z) < 2f) return true;
            float dx = tree.transform.position.x - _viewCenter.Value.x, dz = tree.transform.position.z - _viewCenter.Value.z;
            return (Mathf.Abs(dx) < 15f && dz > -66f && dz < 37f) || (Mathf.Abs(dz) < 15f && dx > 0f && dx < 54f);
        }

        // signs and cover would be removed when the game decides they float
        private static void Settle(BaseEntity entity)
        {
            if (entity == null || entity.IsDestroyed || entity is BuildingBlock) return;
            foreach (var c in entity.GetComponents<DestroyOnGroundMissing>()) UnityEngine.Object.Destroy(c);
            foreach (var c in entity.GetComponents<GroundWatch>()) UnityEngine.Object.Destroy(c);

        }

        // ---------- signs: text painted with a small 5 x 7 pixel font ----------

        private List<ulong> _signs = new List<ulong>();

        // seven rows per letter, five bits per row
        private static readonly Dictionary<char, string> Font = new Dictionary<char, string>
        {
            ['A'] = "0E11111F111111", ['B'] = "1E11111E11111E", ['C'] = "0E11101010110E", ['D'] = "1E11111111111E", ['E'] = "1F10101E10101F",
            ['F'] = "1F10101E101010", ['G'] = "0E11101711110F", ['H'] = "1111111F111111", ['I'] = "0E04040404040E", ['J'] = "0702020202120C",
            ['K'] = "11121418141211", ['L'] = "1010101010101F", ['M'] = "111B1515111111", ['N'] = "11111915131111", ['O'] = "0E11111111110E",
            ['P'] = "1E11111E101010", ['Q'] = "0E11111115120D", ['R'] = "1E11111E141211", ['S'] = "0F10100E01011E", ['T'] = "1F040404040404",
            ['U'] = "1111111111110E", ['V'] = "11111111110A04", ['W'] = "1111111515150A", ['X'] = "11110A040A1111", ['Y'] = "1111110A040404",
            ['Z'] = "1F01020408101F", ['Ä'] = "0A000E111F1111", ['Ö'] = "0A000E1111110E", ['Ü'] = "0A00111111110E",
            ['0'] = "0E11131519110E", ['1'] = "040C040404040E", ['2'] = "0E11010204081F", ['3'] = "1F02040201110E", ['4'] = "02060A121F0202",
            ['5'] = "1F101E0101110E", ['6'] = "0608101E11110E", ['7'] = "1F010204080808", ['8'] = "0E11110E11110E", ['9'] = "0E11110F01020C",
            ['/'] = "01010204081010", ['-'] = "0000001F000000", ['='] = "00001F001F0000", ['.'] = "00000000000C0C", [':'] = "000C0C000C0C00",
        };

        private const string MenuHint = "MIDDLE MOUSE = MENU";
        private static string ServerName => ConVar.Server.hostname.Split('|')[0].Trim();

        private void PaintSign(Signage sign, string title, string detail)
        {
            if (sign == null || sign.textureIDs == null || sign.textureIDs.Length == 0) return;
            int width = sign.PrefabName == SignHuge ? 512 : 256;
            const int height = 128;
            var pixels = new Color32[width * height];
            Color32 back = new Color32(16, 18, 23, 255), accent = new Color32(255, 122, 26, 255), white = new Color32(240, 242, 245, 255);
            for (int i = 0; i < pixels.Length; i++) pixels[i] = i / width < 6 || i / width >= height - 6 ? accent : back;
            Write(pixels, width, height, title, 52, 9, accent);
            Write(pixels, width, height, detail, 102, 3, white);
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            texture.SetPixels32(pixels);
            var png = texture.EncodeToPNG();
            UnityEngine.Object.Destroy(texture);

            FileStorage.server.Remove(sign.net.ID, 0);
            sign.textureIDs[0] = FileStorage.server.Store(sign.net.ID, 0, FileStorage.Type.png, png);
            sign.SetFlag(BaseEntity.Flags.Locked, true);
            sign.SendNetworkUpdate();
        }

        // one centred line; shrinks until it fits, `middle` is counted from the top
        private static void Write(Color32[] pixels, int width, int height, string text, int middle, int scale, Color32 color)
        {
            text = (text ?? "").ToUpperInvariant();
            while (scale > 1 && text.Length * 6 * scale > width - 12) scale--;
            int left = (width - (text.Length * 6 - 1) * scale) / 2, top = middle - 7 * scale / 2;
            for (int n = 0; n < text.Length; n++)
            {
                string glyph;
                if (!Font.TryGetValue(text[n], out glyph)) continue;
                for (int row = 0; row < 7; row++)
                {
                    int bits = System.Convert.ToInt32(glyph.Substring(row * 2, 2), 16);
                    for (int col = 0; col < 5; col++)
                    {
                        if ((bits & (16 >> col)) == 0) continue;
                        for (int dx = 0; dx < scale; dx++)
                        for (int dy = 0; dy < scale; dy++)
                        {
                            int x = left + (n * 6 + col) * scale + dx, y = height - 1 - (top + row * scale + dy);   // textures start at the bottom
                            if (x >= 0 && x < width && y >= 0 && y < height) pixels[y * width + x] = color;
                        }
                    }
                }
            }
        }

        // ---------- protection ----------

        private bool IsWorld(BaseEntity entity) => entity != null && entity.net != null && _ids.Contains(entity.net.ID.Value);

        private object OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info) => IsWorld(entity) ? (object)true : null;

        private object OnStructureDemolish(BaseCombatEntity entity, BasePlayer player, bool immediate) => IsWorld(entity) ? (object)true : null;

        private object OnStructureUpgrade(BaseCombatEntity entity, BasePlayer player, BuildingGrade.Enum grade) => IsWorld(entity) && !player.IsAdmin ? (object)true : null;

        private object OnStructureRotate(BaseCombatEntity entity, BasePlayer player) => IsWorld(entity) ? (object)true : null;

        private object CanPickupEntity(BasePlayer player, BaseEntity entity) => IsWorld(entity) ? (object)false : null;

        // self-check after a build: every wall must lie along its cell edge (long in x on S/N sides, long in z on W/E sides)
        [ConsoleCommand("lobbyworld.check")]
        private void CmdCheck(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            int walls = 0, wrong = 0, missing = 0;
            foreach (var id in _ids)
            {
                var entity = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity;
                if (entity == null) { missing++; continue; }
                var block = entity as BuildingBlock;
                if (block == null || !block.ShortPrefabName.StartsWith("wall")) continue;
                walls++;
                var ext = block.WorldSpaceBounds().extents;
                // a wall is 3 m long and thin; its long world axis must be x or z, never both
                bool alongX = ext.x > 1.2f && Mathf.Abs(ext.z) < 0.6f;
                bool alongZ = ext.z > 1.2f && Mathf.Abs(ext.x) < 0.6f;
                if (!alongX && !alongZ) { if (wrong++ < 3) Puts("odd wall " + block.ShortPrefabName + " at " + block.transform.position + " extents " + ext + " rot " + block.transform.eulerAngles); }
            }
            var gone = _spawned.Where(e => e == null || e.IsDestroyed).Select(e => e == null ? "null" : e.ShortPrefabName + " " + e.transform.position).Take(10);

            int painted = _signs.Select(id => BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as Signage).Count(s => s != null && s.textureIDs[0] != 0 && FileStorage.server.Get(s.net.ID, 0) != null);
            Puts("animals " + BaseNetworkable.serverEntities.OfType<BaseEntity>().Count(IsAnimal));
            Puts("signs painted " + painted + "/" + _signs.Count);
            var arenas = Interface.Oxide.DataFileSystem.ReadObject<ArenaData>(ArenaFile)?.Arenas ?? new List<Arena>();
            Physics.SyncTransforms();
            var cut = arenas.Select(a => new { a.Key, Lost = Unreachable(a).Count }).Where(a => a.Lost > 0).ToList();
            Puts(arenas.Count + " arenas, spawns cut off: " + (cut.Count == 0 ? "none" : string.Join(", ", cut.Select(a => a.Key + " " + a.Lost))) +
                 "; barricades " + _ids.Select(id => BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity).Count(e => e != null && e.PrefabName == WideCover));
            var stations = BaseNetworkable.serverEntities.OfType<BoatBuildingStation>().Where(x => x.IsStatic && IsWorld(x)).ToList();
            Puts("build islands " + _plots.Count + ", boat stations " + stations.Count + (stations.Any(x => Mathf.Abs(x.transform.position.y) > 2f) ? " NOT AT SEA LEVEL" : "") + ", things growing on islands " + BaseNetworkable.serverEntities.OfType<BaseEntity>().Count(OnBuildPlot));
            Puts("walls " + walls + ", odd " + wrong + ", missing parts " + missing + "; gone since this build: " + string.Join(", ", gone));
        }

        // ---------- build command ----------

        [ConsoleCommand("lobbyworld.build")]
        private void CmdBuild(ConsoleSystem.Arg arg)
        {
            // on the server's list, also with /admin switched off
            if (arg.Connection != null && !(ServerUsers.Is(arg.Connection.userid, ServerUsers.UserGroup.Owner) || ServerUsers.Is(arg.Connection.userid, ServerUsers.UserGroup.Moderator))) return;
            var plots = Interface.Oxide.DataFileSystem.ReadObject<MapForgePlots>("MapForge_Plots");
            if (plots == null || plots.Plots == null || plots.Plots.Count == 0) { Puts("No MapForge plots: run forge.build and load that map first."); return; }

            int killed = 0;
            foreach (var id in _ids)
            {
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity;
                if (e != null && !e.IsDestroyed) { e.Kill(); killed++; }
            }
            _ids.Clear();
            _spawned.Clear();
            _signs.Clear();

            var data = new ArenaData();
            foreach (var plot in plots.Plots)
            {
                if (plot.Kind == "lobby") BuildLobby(new Builder(this, new Vector3(plot.X, plot.Y + Lift, plot.Z)), data);
                else if (plot.HalfX > 0f) BuildArena(plot, data);
                else if (IsBuildPlot(plot) && AtSea(plot)) Entity(BoatStation, new Vector3(plot.X + StationOut, 0f, plot.Z), Quaternion.Euler(0f, 270f, 0f));      // its net lies behind it, away from the island
            }
            FindPlots();
            foreach (var e in _spawned) if (e != null && e.net != null) _ids.Add(e.net.ID.Value);
            Interface.Oxide.DataFileSystem.WriteObject(EntityFile, _ids);
            Interface.Oxide.DataFileSystem.WriteObject(SignFile, _signs);

            Interface.Oxide.DataFileSystem.WriteObject(ArenaFile, data);
            Puts("Lobby world built: " + _ids.Count + " parts (" + killed + " old parts removed), " + data.Arenas.Count + " arenas, " + data.Dummies.Count + " standing targets.");
            FindView();
            Interface.CallHook("OnLobbyWorldBuilt");
        }

        private class MapForgePlots
        {
            public string Map;
            public List<MapForgePlot> Plots;
        }

        private class MapForgePlot
        {
            public string Key, Name, Kind;
            public float X, Y, Z, HalfX, HalfZ;
        }

        // ---------- the builder ----------

        private class Builder
        {
            private readonly LobbyWorld _owner;
            public readonly Vector3 Origin;   // foundation top of cell (0, 0)

            public Builder(LobbyWorld owner, Vector3 origin) { _owner = owner; Origin = origin; }

            public Vector3 At(float gx, float gz, float level = 0f) => Origin + new Vector3(gx * Cell, level * Cell, gz * Cell);

            public BuildingBlock Found(int gx, int gz, BuildingGrade.Enum grade = BuildingGrade.Enum.Stone) =>
                _owner.Block(Foundation, At(gx, gz), Quaternion.identity, grade);

            public BuildingBlock FloorAt(int gx, int gz, int level, BuildingGrade.Enum grade = BuildingGrade.Enum.Metal) =>
                _owner.Block(Floor, At(gx, gz, level), Quaternion.identity, grade);

            // a wall on one edge of a cell; level 0 stands on the foundation, level 1 on the wall below / a floor
            public BuildingBlock WallAt(int gx, int gz, int side, int level = 0, string prefab = Wall, BuildingGrade.Enum grade = BuildingGrade.Enum.Stone)
            {
                var femaleRot = Quaternion.Euler(90f, SideYaw[side], 0f);
                var rot = femaleRot * Quaternion.Inverse(WallMale);
                return _owner.Block(prefab, At(gx, gz, level) + SidePos[side], rot, grade);
            }

            public void Tower(int gx, int gz, int side, int height, BuildingGrade.Enum grade = BuildingGrade.Enum.Stone)
            {
                for (int l = 0; l < height; l++) WallAt(gx, gz, side, l, Wall, grade);
            }

            // deployables stand on the terrain (the game removes floating ones), foundations stand `Lift` higher
            public BaseEntity Deploy(string prefab, float gx, float gz, float yaw) => _owner.Entity(prefab, At(gx, gz) - new Vector3(0f, Lift, 0f), Quaternion.Euler(0f, yaw, 0f));

            // a sign on the inner face of a wall, its lower edge `height` metres above the foundation
            public void Sign(string prefab, int gx, int gz, int side, float height, string title, string detail)
            {
                var inward = -SidePos[side].normalized;
                var sign = _owner.Entity(prefab, At(gx, gz) + SidePos[side] + inward * 0.2f + new Vector3(0f, height, 0f), Quaternion.LookRotation(inward)) as Signage;
                if (sign == null) return;
                _owner.PaintSign(sign, title, detail);
                _owner._signs.Add(sign.net.ID.Value);
            }

            // trees and cover on the terrain, `dx`/`dz` in metres from the plot centre
            public void OnGround(string prefab, float dx, float dz, float yaw, float halfWidth = 0f)
            {
                var p = new Vector3(Origin.x + dx, 0f, Origin.z + dz);
                var rot = Quaternion.Euler(0f, yaw, 0f);
                p.y = TerrainMeta.HeightMap.GetHeight(p);
                // wide cover on a slope: stand on the highest ground under it, or the uphill half sinks in
                if (halfWidth > 0f)
                    foreach (var off in new[] { new Vector3(-halfWidth, 0f, -0.5f), new Vector3(halfWidth, 0f, -0.5f), new Vector3(-halfWidth, 0f, 0.5f), new Vector3(halfWidth, 0f, 0.5f) })
                        p.y = Mathf.Max(p.y, TerrainMeta.HeightMap.GetHeight(p + rot * off));
                _owner.Entity(prefab, p, rot);
            }
            public float[] Spawn(float gx, float gz, float yaw, float level = 0f)
            {
                var p = At(gx, gz, level);
                return new[] { p.x, p.y + 0.1f, p.z, yaw };
            }
        }

        private BuildingBlock Block(string prefab, Vector3 pos, Quaternion rot, BuildingGrade.Enum grade)
        {
            var block = GameManager.server.CreateEntity(prefab, pos, rot, true) as BuildingBlock;
            if (block == null) return null;
            block.OwnerID = 0;
            block.grounded = true;      // never collapses, whatever holds it
            block.Spawn();
            block.ChangeGradeAndSkin(grade, 0, false, true);
            block.SetHealthToMax();
            block.SendNetworkUpdate();
            _spawned.Add(block);
            return block;
        }

        private BaseEntity Entity(string prefab, Vector3 pos, Quaternion rot)
        {
            if (StringPool.Get(prefab) == 0) return null;
            var e = GameManager.server.CreateEntity(prefab, pos, rot, true);
            if (e == null) return null;
            e.OwnerID = 0;
            e.Spawn();
            Settle(e);
            _spawned.Add(e);
            return e;
        }

        // ---------- lobby: platform on the hill, three target stands, trees and cover (terrain comes from forge.lobby) ----------

        private const float HillHeight = 3f;   // MapForge.LobbyDelta raises the middle by this much

        private void BuildLobby(Builder ground, ArenaData data)
        {
            var b = new Builder(this, ground.Origin + new Vector3(0f, HillHeight, 0f));
            for (int x = -2; x <= 2; x++)
            for (int z = -2; z <= 2; z++)
            {
                if (Mathf.Abs(x) == 2 && Mathf.Abs(z) == 2) continue;   // cut corners
                b.Found(x, z, (x + z) % 2 == 0 ? BuildingGrade.Enum.Stone : BuildingGrade.Enum.Metal);
                // low walls to shoot over, the middle of every side stays open
                if (z == -2 && x != 0) b.WallAt(x, z, S, 0, WallLow, BuildingGrade.Enum.Stone);
                if (z == 2 && x != 0) b.WallAt(x, z, N, 0, WallLow, BuildingGrade.Enum.Stone);
                if (x == -2 && z != 0) b.WallAt(x, z, W, 0, WallLow, BuildingGrade.Enum.Stone);
                if (x == 2 && z != 0) b.WallAt(x, z, E, 0, WallLow, BuildingGrade.Enum.Stone);
            }
            data.LobbySpawn = b.Spawn(0f, 0f, 0f);
            data.LobbyCenter = data.LobbySpawn.Take(3).ToArray();

            Stand(ground, data, 0, 8, N, "25 M", true);
            Stand(ground, data, 14, 0, E, "40 M", false);
            Stand(ground, data, 0, -18, S, "55 M", false);

            string[][] trees =
            {
                new[] { "v3_tundra_forest/pine_a", "v3_tundra_forest/pine_c", "v3_tundra_forest/douglas_fir_b", "v3_temp_field/oak_e", "v3_temp_forest/birch_medium_temp", "v3_temp_forest/american_beech_b" },
                new[] { "v3_arid_cactus/cactus-1", "v3_arid_cactus/cactus-3", "v3_arid_cactus/cactus-5", "v3_arid_cactus/cactus-7", "v3_arid_field/palm_tree_short_a_entity", "v3_arid_field/palm_tree_small_b_entity" },
                new[] { "v3_jungle_forest/trumpet_tree_a", "v3_jungle_forest/trumpet_tree_c", "v3_jungle_forest/mauritia_flexuosa_s", "v3_jungle_forest/mauritia_flexuosa_m", "v3_jungle_forest/schizolobium_a" },
                new[] { "v3_arctic_forest/pine_a_snow", "v3_arctic_forest/pine_c_snow", "v3_arctic_forest/douglas_fir_b_snow", "v3_arctic_forest/pine_dead_snow_b" },
            };
            var rng = new System.Random(5);
            var used = new List<Vector2>();
            for (int n = 0; n < 400 && used.Count < 80; n++)
            {
                bool cover = used.Count < 16;   // cover first, close in; then trees, mostly towards the ridge
                float angle = (float)rng.NextDouble() * 360f, r = cover ? 27f + (float)rng.NextDouble() * 26f : 30f + Mathf.Sqrt((float)rng.NextDouble()) * 58f;
                float dx = Mathf.Sin(angle * Mathf.Deg2Rad) * r, dz = Mathf.Cos(angle * Mathf.Deg2Rad) * r;
                // keep the view from the platform to the stands free
                if ((Mathf.Abs(dx) < 10f && dz > -66f && dz < 34f) || (Mathf.Abs(dz) < 10f && dx > 0f && dx < 54f)) continue;
                var p = new Vector2(dx, dz);
                if (used.Any(u => Vector2.Distance(u, p) < 5f)) continue;
                if (Physics.CheckSphere(new Vector3(ground.Origin.x + dx, TerrainMeta.HeightMap.GetHeight(new Vector3(ground.Origin.x + dx, 0f, ground.Origin.z + dz)) + 1.5f, ground.Origin.z + dz), 1.2f, LayerMask.GetMask("World"))) continue;   // rock
                used.Add(p);
                int sector = Mathf.FloorToInt(Mathf.Repeat(angle + 45f, 360f) / 90f) % 4;   // 0 forest, 1 desert, 2 jungle, 3 snow
                string prefab = cover ? (used.Count % 4 == 0 ? HighWood : used.Count % 2 == 0 ? StoneCover : WoodCover) : Trees + trees[sector][rng.Next(trees[sector].Length)] + ".prefab";
                ground.OnGround(prefab, dx, dz, cover ? angle : (float)rng.NextDouble() * 360f, cover ? 1.5f : 0f);
            }
        }

        // two tiers with three standing targets each, facing the platform; `back` is the side away from it, (cx, cz) the middle front cell
        private void Stand(Builder b, ArenaData data, int cx, int cz, int back, string range, bool title)
        {
            int dx = back == E ? 1 : back == W ? -1 : 0, dz = back == N ? 1 : back == S ? -1 : 0;
            bool alongX = dz != 0;
            int front = Opposite(back);
            float yaw = SideYaw[back];   // points away from that side, so the targets look at the platform
            for (int i = -1; i <= 1; i++)
            {
                int fx = cx + (alongX ? i : 0), fz = cz + (alongX ? 0 : i), bx = fx + dx, bz = fz + dz;
                b.Found(fx, fz);
                b.Found(bx, bz);
                b.WallAt(bx, bz, front);
                b.FloorAt(bx, bz, 1, BuildingGrade.Enum.Stone);
                b.Tower(bx, bz, back, title ? 4 : 3);
                if (i != 0) b.WallAt(bx, bz, alongX ? (i < 0 ? W : E) : (i < 0 ? S : N));
                data.Dummies.Add(b.Spawn(fx, fz, yaw));
                data.Dummies.Add(b.Spawn(bx, bz, yaw, 1f));
            }
            b.Sign(SignLarge, cx + dx, cz + dz, back, 6.6f, range, "TARGETS");
            if (title) b.Sign(SignHuge, cx + dx, cz + dz, back, 9.4f, ServerName, MenuHint);
        }
        private static int Opposite(int side) => side == S ? N : side == N ? S : side == W ? E : W;

        // ---------- fights: walls and big props come from the map (MapForge), here wooden cover and spawn points ----------

        private static int FightMask => LayerMask.GetMask("Terrain", "World", "Default", "Construction", "Deployed", "Tree");

        private void BuildArena(MapForgePlot plot, ArenaData data)
        {
            bool duel = plot.Kind == "box" || plot.Kind == "facecheck", island = plot.Kind == "arena";
            var a = new Arena
            {
                Key = plot.Key, Name = plot.Name, Category = island ? "Custom" : plot.Kind == "facecheck" ? "Facecheck" : "Boxes", Group = plot.Kind == "facecheck" ? "facecheck" : plot.Key,
                X = plot.X, Y = plot.Y, Z = plot.Z, Radius = Mathf.Sqrt(plot.HalfX * plot.HalfX + plot.HalfZ * plot.HalfZ) + 2f, Pair = duel,
            };
            int seed = 17;
            foreach (char c in plot.Key) seed = seed * 31 + c;
            var rng = new System.Random(seed);
            Physics.SyncTransforms();

            // team A in the west, team B in the east, the same spots turned by 180 degrees; a duel uses the first of each side
            float depth = plot.HalfX - (plot.Kind == "facecheck" ? 2.5f : 4f);
            foreach (float z in duel ? new[] { -0.5f, 0.5f } : new[] { -0.3f, 0.3f, -0.75f, 0.75f, 0f })
            {
                a.SpawnsA.Add(FreeSpot(plot, -depth, z * plot.HalfZ, 90f));
                a.SpawnsB.Add(FreeSpot(plot, depth, -z * plot.HalfZ, 270f));
            }
            a.Spawns.AddRange(a.SpawnsA);
            a.Spawns.AddRange(a.SpawnsB);
            if (!duel)
                foreach (float x in new[] { -0.35f, 0.35f }) { a.Spawns.Add(FreeSpot(plot, x * plot.HalfX, plot.HalfZ - 4f, 180f)); a.Spawns.Add(FreeSpot(plot, -x * plot.HalfX, -plot.HalfZ + 4f, 0f)); }

            // wide wooden barricades: one right in front of every spawn, so nobody starts in view, the rest at random and in pairs so both sides have the same cover
            var used = new List<Vector2>();
            foreach (var s in a.Spawns) Shield(plot, used, s);
            int pairs = plot.Kind == "facecheck" ? 3 : plot.Kind == "box" ? 6 : plot.Kind == "duo" ? 10 : 7;
            for (int n = 0, tries = 0; n < pairs && tries < 600; tries++)
                if (Cover(plot, a, used, ((float)rng.NextDouble() * 2f - 1f) * (plot.HalfX - 3.5f), ((float)rng.NextDouble() * 2f - 1f) * (plot.HalfZ - 3f), 90f + ((float)rng.NextDouble() - 0.5f) * 80f)) n++;
            Physics.SyncTransforms();
            foreach (var s in Unreachable(a))
            {
                if ((a.SpawnsA.Contains(s) && a.SpawnsA.Count == 1) || (a.SpawnsB.Contains(s) && a.SpawnsB.Count == 1)) continue;     // lobbyworld.check reports it
                a.Spawns.Remove(s);
                a.SpawnsA.Remove(s);
                a.SpawnsB.Remove(s);
            }
            data.Arenas.Add(a);
        }

        private void Shield(MapForgePlot plot, List<Vector2> used, float[] spawn)
        {
            foreach (float distance in new[] { 2.4f, 3f, 3.6f })
            foreach (float turn in new[] { 0f, 20f, -20f })
            {
                var dir = Quaternion.Euler(0f, spawn[3] + turn, 0f) * Vector3.forward * distance;
                var at = Ground(plot, spawn[0] - plot.X + dir.x, spawn[2] - plot.Z + dir.z);
                var normal = TerrainMeta.HeightMap.GetNormal(at);
                if (normal.y < 0.8f || Physics.CheckBox(at + Vector3.up * 1.7f, new Vector3(1.7f, 0.9f, 0.4f), Quaternion.Euler(0f, spawn[3] + turn, 0f), FightMask, QueryTriggerInteraction.Ignore)) continue;
                Entity(WideCover, at, Quaternion.FromToRotation(Vector3.up, normal) * Quaternion.Euler(0f, spawn[3] + turn, 0f));
                used.Add(new Vector2(at.x - plot.X, at.z - plot.Z));
                return;
            }
        }

        // one barricade and its twin on the other side, or none when one of the two has no room
        private bool Cover(MapForgePlot plot, Arena arena, List<Vector2> used, float x, float z, float yaw)
        {
            float gap = plot.Kind == "facecheck" ? 4f : 6f;
            var p = new Vector2(x, z);
            if (p.magnitude * 2f < gap || used.Any(u => Vector2.Distance(u, p) < gap || Vector2.Distance(u, -p) < gap)) return false;
            for (int side = 0; side < 2; side++)
            {
                var at = Ground(plot, side == 0 ? x : -x, side == 0 ? z : -z);
                if (arena.Spawns.Any(s => Vector2.Distance(new Vector2(s[0], s[2]), new Vector2(at.x, at.z)) < 2.4f)) return false;
                if (TerrainMeta.HeightMap.GetNormal(at).y < 0.85f) return false;
                if (Physics.CheckBox(at + Vector3.up * 1.7f, new Vector3(1.8f, 0.9f, 0.9f), Quaternion.Euler(0f, yaw, 0f), FightMask, QueryTriggerInteraction.Ignore)) return false;
            }
            for (int side = 0; side < 2; side++)
            {
                var at = Ground(plot, side == 0 ? x : -x, side == 0 ? z : -z);
                Entity(WideCover, at, Quaternion.FromToRotation(Vector3.up, TerrainMeta.HeightMap.GetNormal(at)) * Quaternion.Euler(0f, yaw + side * 180f, 0f));
            }
            used.Add(p);
            used.Add(-p);
            return true;
        }

        private static Vector3 Ground(MapForgePlot plot, float x, float z)
        {
            var p = new Vector3(plot.X + x, 0f, plot.Z + z);
            p.y = TerrainMeta.HeightMap.GetHeight(p);
            return p;
        }

        // the nearest place to (x, z) where a player can stand
        private static float[] FreeSpot(MapForgePlot plot, float x, float z, float yaw)
        {
            for (int n = 0; n < 60; n++)
            {
                float r = n * 0.12f, angle = n * 2.4f;
                var p = Ground(plot, Mathf.Clamp(x + Mathf.Cos(angle) * r, -plot.HalfX + 1.5f, plot.HalfX - 1.5f), Mathf.Clamp(z + Mathf.Sin(angle) * r, -plot.HalfZ + 1.5f, plot.HalfZ - 1.5f));
                if (!Physics.CheckCapsule(p + Vector3.up * 0.9f, p + Vector3.up * 1.6f, 0.5f, FightMask, QueryTriggerInteraction.Ignore)) return new[] { p.x, p.y + 0.1f, p.z, yaw };
            }
            var c = Ground(plot, x, z);
            return new[] { c.x, c.y + 0.1f, c.z, yaw };
        }

        // spawns that a player cannot reach on foot from the first one
        private static List<float[]> Unreachable(Arena a)
        {
            const float step = 0.6f;
            var start = new Vector3(a.Spawns[0][0], a.Spawns[0][1], a.Spawns[0][2]);
            var seen = new Dictionary<Vector2i, float> { { new Vector2i(0, 0), start.y } };
            var open = new Queue<Vector2i>();
            open.Enqueue(new Vector2i(0, 0));
            while (open.Count > 0)
            {
                var c = open.Dequeue();
                foreach (var n in new[] { new Vector2i(c.x + 1, c.y), new Vector2i(c.x - 1, c.y), new Vector2i(c.x, c.y + 1), new Vector2i(c.x, c.y - 1) })
                {
                    if (seen.ContainsKey(n)) continue;
                    var p = new Vector3(start.x + n.x * step, seen[c] + 1f, start.z + n.y * step);
                    if (Vector2.Distance(new Vector2(p.x, p.z), new Vector2(a.X, a.Z)) > a.Radius) continue;
                    RaycastHit hit;
                    if (!Physics.Raycast(p, Vector3.down, out hit, 4f, FightMask, QueryTriggerInteraction.Ignore)) continue;
                    if (Physics.CheckCapsule(hit.point + Vector3.up * 0.8f, hit.point + Vector3.up * 1.5f, 0.3f, FightMask, QueryTriggerInteraction.Ignore)) continue;
                    seen[n] = hit.point.y;
                    open.Enqueue(n);
                }
            }
            return a.Spawns.Where(s => !seen.Keys.Any(k => Mathf.Abs(start.x + k.x * step - s[0]) < step && Mathf.Abs(start.z + k.y * step - s[2]) < step)).ToList();
        }
    }
}
