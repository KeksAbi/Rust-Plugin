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
        private const string WallHalf = "assets/prefabs/building core/wall.half/wall.half.prefab";
        private const string Doorway = "assets/prefabs/building core/wall.doorway/wall.doorway.prefab";
        private const string Window = "assets/prefabs/building core/wall.window/wall.window.prefab";
        private const string Floor = "assets/prefabs/building core/floor/floor.prefab";
        private const string Sandbags = "assets/prefabs/deployable/barricades/barricade.sandbags.prefab";
        private const string Concrete = "assets/prefabs/deployable/barricades/barricade.concrete.prefab";


        private const string SignLarge = "assets/prefabs/deployable/signs/sign.large.wood.prefab";   // 3 x 1.5 m
        private const string SignHuge = "assets/prefabs/deployable/signs/sign.huge.wood.prefab";     // 6 x 2 m
        private const string SignFile = "LobbyWorld_Signs";
        private const string WoodCover = "assets/prefabs/deployable/barricades/barricade.cover.wood.prefab";
        private const string StoneCover = "assets/prefabs/deployable/barricades/barricade.stone.prefab";
        private const string HighWood = "assets/prefabs/building/wall.external.high.wood/wall.external.high.wood.prefab";
        private const string Trees = "assets/bundled/prefabs/autospawn/resource/";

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

        // ground checks come back when the server loads the save
        private void OnServerInitialized()
        {
            foreach (var id in _ids) Settle(BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity);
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
            Puts("signs painted " + painted + "/" + _signs.Count);
            Puts("walls " + walls + ", odd " + wrong + ", missing parts " + missing + "; gone since this build: " + string.Join(", ", gone));
        }

        // ---------- build command ----------

        [ConsoleCommand("lobbyworld.build")]
        private void CmdBuild(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && (arg.Player() == null || !arg.Player().IsAdmin)) return;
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
                var b = new Builder(this, new Vector3(plot.X, plot.Y + Lift, plot.Z));
                switch (plot.Key)
                {
                    case "lobby": BuildLobby(b, data); break;
                    case "arena_paintball": BuildPaintball(b, data); break;
                    case "arena_vorstadt": BuildSuburb(b, data); break;
                    case "arena_facecheck": BuildFacecheck(b, data); break;
                    case "arena_duell": BuildBoxes(b, data); break;
                    case "arena_container": BuildMaze(b, data); break;
                }
            }
            foreach (var e in _spawned) if (e != null && e.net != null) _ids.Add(e.net.ID.Value);
            Interface.Oxide.DataFileSystem.WriteObject(EntityFile, _ids);
            Interface.Oxide.DataFileSystem.WriteObject(SignFile, _signs);

            Interface.Oxide.DataFileSystem.WriteObject(ArenaFile, data);
            Puts("Lobby world built: " + _ids.Count + " parts (" + killed + " old parts removed), " + data.Arenas.Count + " arenas, " + data.Dummies.Count + " standing targets.");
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
            public float X, Y, Z;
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

        // a ring of foundations from (x0, z0) to (x1, z1) with outer walls `height` high; returns nothing
        private static void Ring(Builder b, int x0, int z0, int x1, int z1, int height, bool floorInside = false)
        {
            for (int x = x0; x <= x1; x++)
            for (int z = z0; z <= z1; z++)
            {
                bool edge = x == x0 || x == x1 || z == z0 || z == z1;
                if (!edge && !floorInside) continue;
                b.Found(x, z);
                if (z == z0) b.Tower(x, z, S, height);
                if (z == z1) b.Tower(x, z, N, height);
                if (x == x0) b.Tower(x, z, W, height);
                if (x == x1) b.Tower(x, z, E, height);
            }
        }

        private static Arena NewArena(string key, string name, Builder b, float gx, float gz, float radius, string group = null, bool pair = false)
        {
            var c = b.At(gx, gz);
            return new Arena { Key = key, Name = name, Category = "Custom", Group = group ?? key, X = c.x, Y = c.y, Z = c.z, Radius = radius, Pair = pair };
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
            b.Sign(SignLarge, cx + dx, cz + dz, back, 6.6f, range, "ZIELE");
            if (title) b.Sign(SignHuge, cx + dx, cz + dz, back, 9.4f, "KEKSARENA", "MITTLERE MAUSTASTE = MENÜ");
        }
        private static int Opposite(int side) => side == S ? N : side == N ? S : side == W ? E : W;

        // ---------- paintball: 16 x 10 field, mirrored cover ----------

        private void BuildPaintball(Builder b, ArenaData data)
        {
            Ring(b, -8, -5, 8, 5, 2);
            // cover on the west half, mirrored to the east: (x, z, side, low/half)
            var cover = new[] { new[] { -6, -3, E, 0 }, new[] { -6, 3, E, 0 }, new[] { -4, 0, E, 1 }, new[] { -3, -3, N, 0 }, new[] { -3, 3, S, 0 },
                                new[] { -2, -1, E, 1 }, new[] { -2, 1, E, 1 }, new[] { -5, -1, N, 0 }, new[] { -5, 1, S, 0 } };
            foreach (var c in cover)
            {
                foreach (var mirror in new[] { 1, -1 })
                {
                    int x = c[0] * mirror, z = c[1] * mirror;
                    int side = mirror == 1 ? c[2] : Opposite(c[2]);
                    b.Found(x, z, BuildingGrade.Enum.Wood);
                    b.WallAt(x, z, side, 0, c[3] == 1 ? WallHalf : WallLow, BuildingGrade.Enum.Wood);
                }
            }
            b.Deploy(Sandbags, 0f, 0f, 0f);
            b.Deploy(Sandbags, 0f, 3f, 90f);
            b.Deploy(Sandbags, 0f, -3f, 90f);
            var a = NewArena("paintball", "Paintball", b, 0f, 0f, 30f);
            for (int z = -4; z <= 4; z += 2) { a.SpawnsA.Add(b.Spawn(-7f, z, 90f)); a.SpawnsB.Add(b.Spawn(7f, z, 270f)); }
            a.Spawns.AddRange(a.SpawnsA);
            a.Spawns.AddRange(a.SpawnsB);
            foreach (var p in new[] { new[] { -4, -4 }, new[] { 4, 4 }, new[] { -4, 4 }, new[] { 4, -4 }, new[] { 0, -2 }, new[] { 0, 2 } }) a.Spawns.Add(b.Spawn(p[0], p[1], 0f));
            data.Arenas.Add(a);
        }

        // ---------- Vorstadt: two houses across a street, fenced yards ----------

        private void BuildSuburb(Builder b, ArenaData data)
        {
            House(b, -6, 0, E);   // west house, front door facing the street (east)
            House(b, 6, 0, W);
            // yard fences
            for (int z = -6; z <= 6; z++)
            {
                b.Found(-10, z, BuildingGrade.Enum.Wood); b.WallAt(-10, z, W, 0, WallLow, BuildingGrade.Enum.Wood);
                b.Found(10, z, BuildingGrade.Enum.Wood); b.WallAt(10, z, E, 0, WallLow, BuildingGrade.Enum.Wood);
            }
            for (int x = -9; x <= 9; x++)
            {
                b.Found(x, -7, BuildingGrade.Enum.Wood); b.WallAt(x, -7, S, 0, WallLow, BuildingGrade.Enum.Wood);
                b.Found(x, 7, BuildingGrade.Enum.Wood); b.WallAt(x, 7, N, 0, WallLow, BuildingGrade.Enum.Wood);
            }
            // street cover
            b.Deploy(Concrete, 0f, -3f, 0f);
            b.Deploy(Concrete, 0f, 3f, 0f);
            b.Deploy(Sandbags, -1.5f, 0f, 90f);
            b.Deploy(Sandbags, 1.5f, 0f, 90f);
            var a = NewArena("vorstadt", "Vorstadt", b, 0f, 0f, 36f);
            foreach (var p in new[] { new[] { -6f, -1f, 0f }, new[] { -6f, 1f, 1f }, new[] { -9f, -5f, 0f }, new[] { -9f, 5f, 0f } }) a.SpawnsA.Add(b.Spawn(p[0], p[1], 90f, p[2]));
            foreach (var p in new[] { new[] { 6f, -1f, 0f }, new[] { 6f, 1f, 1f }, new[] { 9f, -5f, 0f }, new[] { 9f, 5f, 0f } }) a.SpawnsB.Add(b.Spawn(p[0], p[1], 270f, p[2]));
            a.Spawns.AddRange(a.SpawnsA);
            a.Spawns.AddRange(a.SpawnsB);
            data.Arenas.Add(a);
        }

        // 3 x 3 cells, two storeys, windows all round, front and back door, flat roof
        private void House(Builder b, int cx, int cz, int front)
        {
            for (int x = cx - 1; x <= cx + 1; x++)
            for (int z = cz - 1; z <= cz + 1; z++)
            {
                b.Found(x, z, BuildingGrade.Enum.Wood);
                b.FloorAt(x, z, 1, BuildingGrade.Enum.Wood);
                b.FloorAt(x, z, 2, BuildingGrade.Enum.Stone);
                foreach (var side in new[] { S, W, N, E })
                {
                    bool outer = (side == S && z == cz - 1) || (side == N && z == cz + 1) || (side == W && x == cx - 1) || (side == E && x == cx + 1);
                    if (!outer) continue;
                    bool middle = (side == S || side == N) ? x == cx : z == cz;
                    string ground = middle && (side == front || side == Opposite(front)) ? Doorway : middle ? Window : Wall;
                    b.WallAt(x, z, side, 0, ground, BuildingGrade.Enum.Wood);
                    b.WallAt(x, z, side, 1, middle || (x + z) % 2 == 0 ? Window : Wall, BuildingGrade.Enum.Wood);
                }
            }
            // shortcut: no stairs inside, the upper storey is reached only by spawning there; add stairs when the houses get used a lot
        }

        // ---------- Facecheck: 4 lanes, a room at each end, doorways facing down a corridor ----------

        private void BuildFacecheck(Builder b, ArenaData data)
        {
            for (int lane = 0; lane < 4; lane++)
            {
                int x = -9 + lane * 6;
                for (int z = -4; z <= 4; z++)
                {
                    b.Found(x, z, BuildingGrade.Enum.Stone);
                    b.FloorAt(x, z, 1, BuildingGrade.Enum.Metal);
                    b.WallAt(x, z, W, 0, Wall, BuildingGrade.Enum.Stone);
                    b.WallAt(x, z, E, 0, Wall, BuildingGrade.Enum.Stone);
                }
                b.WallAt(x, -4, S, 0, Wall, BuildingGrade.Enum.Stone);
                b.WallAt(x, 4, N, 0, Wall, BuildingGrade.Enum.Stone);
                b.WallAt(x, -3, S, 0, Doorway, BuildingGrade.Enum.Metal);   // south room door, opens north
                b.WallAt(x, 3, N, 0, Doorway, BuildingGrade.Enum.Metal);    // north room door, opens south
                b.WallAt(x, 0, S, 0, WallLow, BuildingGrade.Enum.Stone);    // waist-high cover mid-lane
                var a = NewArena("facecheck_" + (lane + 1), "Facecheck " + (lane + 1), b, x, 0f, 16f, "facecheck", true);
                a.SpawnsA.Add(b.Spawn(x, -4f, 0f));
                a.SpawnsB.Add(b.Spawn(x, 4f, 180f));
                a.Spawns.AddRange(a.SpawnsA);
                a.Spawns.AddRange(a.SpawnsB);
                data.Arenas.Add(a);
            }
        }

        // ---------- Duell-Boxen: 2 x 2 boxes, 7 x 7 cells each ----------

        private void BuildBoxes(Builder b, ArenaData data)
        {
            int n = 0;
            foreach (var ox in new[] { -9, 3 })
            foreach (var oz in new[] { -9, 3 })
            {
                Ring(b, ox, oz, ox + 6, oz + 6, 2);
                foreach (var c in new[] { new[] { 2, 2 }, new[] { 4, 4 }, new[] { 2, 4 }, new[] { 4, 2 } })
                {
                    b.Found(ox + c[0], oz + c[1], BuildingGrade.Enum.Metal);
                    b.WallAt(ox + c[0], oz + c[1], (c[0] + c[1]) % 4 == 0 ? E : N, 0, WallHalf, BuildingGrade.Enum.Metal);
                }
                n++;
                var a = NewArena("duell_" + n, "Duell-Box " + n, b, ox + 3, oz + 3, 12f, "duell", true);
                a.SpawnsA.Add(b.Spawn(ox + 1, oz + 1, 45f));
                a.SpawnsB.Add(b.Spawn(ox + 5, oz + 5, 225f));
                a.Spawns.AddRange(a.SpawnsA);
                a.Spawns.AddRange(a.SpawnsB);
                data.Arenas.Add(a);
            }
        }

        // ---------- Labyrinth: 11 x 11 maze (fixed seed), walls one storey ----------

        private void BuildMaze(Builder b, ArenaData data)
        {
            const int size = 11, off = -5;
            var rng = new System.Random(4242);
            // passages[x, z, side] = open; carve with depth-first search
            var open = new bool[size, size, 5];
            var seen = new bool[size, size];
            var stack = new Stack<int[]>();
            stack.Push(new[] { 0, 0 });
            seen[0, 0] = true;
            int[] dx = { 0, 0, -1, 0, 1 }, dz = { 0, -1, 0, 1, 0 };
            while (stack.Count > 0)
            {
                var cur = stack.Peek();
                var options = new List<int>();
                for (int s = 1; s <= 4; s++)
                {
                    int nx = cur[0] + dx[s], nz = cur[1] + dz[s];
                    if (nx >= 0 && nz >= 0 && nx < size && nz < size && !seen[nx, nz]) options.Add(s);
                }
                if (options.Count == 0) { stack.Pop(); continue; }
                int side = options[rng.Next(options.Count)];
                int tx = cur[0] + dx[side], tz = cur[1] + dz[side];
                open[cur[0], cur[1], side] = true;
                open[tx, tz, Opposite(side)] = true;
                seen[tx, tz] = true;
                stack.Push(new[] { tx, tz });
            }
            // extra openings so it plays as an arena, not a puzzle
            for (int i = 0; i < 25; i++)
            {
                int x = rng.Next(1, size - 1), z = rng.Next(1, size - 1), s = rng.Next(1, 5);
                open[x, z, s] = true;
                open[x + dx[s], z + dz[s], Opposite(s)] = true;
            }
            for (int x = 0; x < size; x++)
            for (int z = 0; z < size; z++)
            {
                b.Found(x + off, z + off, BuildingGrade.Enum.Stone);
                // each inner wall once: only the north and east sides, plus the outer south and west edges
                if (!open[x, z, N]) b.WallAt(x + off, z + off, N, 0, Wall, BuildingGrade.Enum.Stone);
                if (!open[x, z, E]) b.WallAt(x + off, z + off, E, 0, Wall, BuildingGrade.Enum.Stone);
                if (z == 0) b.WallAt(x + off, z + off, S, 0, Wall, BuildingGrade.Enum.Stone);
                if (x == 0) b.WallAt(x + off, z + off, W, 0, Wall, BuildingGrade.Enum.Stone);
            }
            var a = NewArena("labyrinth", "Labyrinth", b, 0f, 0f, 22f);
            foreach (var p in new[] { new[] { -5, -5 }, new[] { -5, 5 }, new[] { 5, -5 }, new[] { 5, 5 }, new[] { 0, 0 }, new[] { -2, 3 }, new[] { 3, -2 }, new[] { -3, -3 } })
                a.Spawns.Add(b.Spawn(p[0], p[1], 0f));
            a.SpawnsA.AddRange(a.Spawns.Take(4).Where((s, i) => i % 2 == 0));
            a.SpawnsB.AddRange(a.Spawns.Take(4).Where((s, i) => i % 2 == 1));
            data.Arenas.Add(a);
        }
    }
}
