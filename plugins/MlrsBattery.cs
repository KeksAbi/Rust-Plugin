using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("MlrsBattery", "Alex", "1.3.0")]
    [Description("/mlrs: a row of synced MLRS trucks. Rockets and target are copied to every truck, firing runs truck after truck, all at once or in groups")]
    public class MlrsBattery : RustPlugin
    {
        [PluginReference] private Plugin Lobby;

        private const int DefaultCount = 10;
        private const int MaxCount = 50;
        private const float Spacing = 6f;           // metres between trucks, side by side
        private const float Ahead = 14f;            // the row stands this far in front of the player
        private const float Tick = 0.5f;
        private const string RocketItem = "ammo.rocket.mlrs";
        private const string ModuleItem = "aiming.module.mlrs";
        private const int MaxRockets = 12;          // one salvo, the vanilla rocket box
        private const int MaxCd = 10000;            // ms, random delay per truck within a group

        private static readonly BindingFlags Priv = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;  // Carbon publicizes members
        private static readonly MethodInfo SetTarget = typeof(MLRS).GetMethod("SetUserTargetHitPos", Priv);
        private static readonly MethodInfo FireNext = typeof(MLRS).GetMethod("FireNextRocket", Priv);
        private static readonly MethodInfo RocketBox = typeof(MLRS).GetMethod("GetRocketContainer", Priv);
        private static readonly MethodInfo DashBox = typeof(MLRS).GetMethod("GetDashboardContainer", Priv);
        private static readonly FieldInfo NextIndex = typeof(MLRS).GetField("nextRocketIndex", Priv);
        private static readonly FieldInfo RadiusIndex = typeof(MLRS).GetField("radiusModIndex", Priv);
        private static readonly FieldInfo OwnerRef = typeof(MLRS).GetField("rocketOwnerRef", Priv);
        private static readonly FieldInfo Tubes = typeof(MLRS).GetField("rocketTubes", Priv);
        private static readonly MethodInfo EndFire = typeof(MLRS).GetMethod("EndFiring", Priv);

        private enum Mode { Idle, Sequence, Sync, Groups }

        private class Battery
        {
            public BasePlayer Owner;
            public readonly List<MLRS> Trucks = new List<MLRS>();
            public int Ammo;                       // rockets every truck holds while idle
            public Vector3 Target;
            public Mode Mode;
            public readonly HashSet<MLRS> Started = new HashSet<MLRS>();  // trucks that fired at least once in this run
            public int GroupSize;                  // > 0: start fires in groups of this many, the next group waits until they are all empty
            public int CdMs;                       // each truck of a group fires after a random 0..CdMs ms
            public readonly HashSet<MLRS> Waiting = new HashSet<MLRS>();
            public float NextAt;                   // when the last scheduled truck fires; the next one rolls its delay on top
            public readonly List<MLRS> Group = new List<MLRS>();
            public readonly List<BaseEntity> Markers = new List<BaseEntity>();  // shop icon + yellow circle on the map
            public MapMarkerGenericRadius TargetMarker;                         // red circle at the target
            public readonly HashSet<Network.Visibility.Group> Pinned = new HashSet<Network.Visibility.Group>(); // kept loaded for the owner
        }

        private readonly Dictionary<ulong, Battery> _batteries = new Dictionary<ulong, Battery>();
        private readonly Dictionary<ulong, int> _counts = new Dictionary<ulong, int>();
        private readonly Dictionary<ulong, int> _groupSizes = new Dictionary<ulong, int>();
        private readonly Dictionary<ulong, int> _cds = new Dictionary<ulong, int>();
        private readonly Dictionary<ulong, Vector3> _lastTarget = new Dictionary<ulong, Vector3>();  // tppos still works once the trucks are gone
        private string _prefab;

        // ---------- setup ----------

        private void OnServerInitialized()
        {
            if (SetTarget == null || FireNext == null || RocketBox == null || DashBox == null ||
                NextIndex == null || RadiusIndex == null || OwnerRef == null || Tubes == null || EndFire == null)
                PrintError("MLRS internals changed (reflection lookup failed), firing will not work: " +
                    (SetTarget == null) + (FireNext == null) + (RocketBox == null) + (DashBox == null) +
                    (NextIndex == null) + (RadiusIndex == null) + (OwnerRef == null) + (Tubes == null));
            _prefab = FindPrefab();
            if (_prefab == null) PrintError("No MLRS prefab found, /mlrs spawn will not work.");
            else Puts("MLRS prefab: " + _prefab);
            timer.Every(Tick, Poll);
        }

        private void Unload()
        {
            foreach (var b in _batteries.Values) Remove(b);
            _batteries.Clear();
            foreach (var s in _strikes) if (s.Temp) Kill(s.Truck);
        }

        // the prefab path is looked up instead of hard-coded
        private static string FindPrefab()
        {
            string fallback = null;
            foreach (var path in GameManifest.Current.entities)
            {
                if (path.IndexOf("mlrs", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var go = GameManager.server.FindPrefab(path);
                if (go == null || go.GetComponent<MLRS>() == null) continue;
                // the normal truck, not the event/modding variants
                if (path.IndexOf("content/vehicles", StringComparison.OrdinalIgnoreCase) >= 0) return path;
                if (fallback == null || path.IndexOf("bare", StringComparison.OrdinalIgnoreCase) < 0) fallback = path;
            }
            return fallback;
        }

        // ---------- command ----------

        // an admin of the server by its list, also with /admin switched off
        private static bool Listed(BasePlayer player) => ServerUsers.Is(player.userID, ServerUsers.UserGroup.Owner) || ServerUsers.Is(player.userID, ServerUsers.UserGroup.Moderator);

        // this gives power: with /admin switched off not in a match or raid
        private bool MayUse(BasePlayer player) => Listed(player) && (player.IsAdmin || Lobby?.Call("InFight", player) is false);

        [ChatCommand("mlrs")]
        private void CmdMlrs(BasePlayer player, string command, string[] args)
        {
            if (!MayUse(player)) { SendReply(player, Listed(player) ? "Not in a match while /admin is off." : "Admins only."); return; }
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            switch (sub)
            {
                case "spawn": Spawn(player, args.Length > 1 ? args[1] : null); break;
                case "load": Load(player, args.Length > 1 ? args[1] : null); break;
                case "pos": Pos(player, args); break;
                case "start": Start(player, args.Length > 1 && args[1].ToLowerInvariant() == "sync"); break;
                case "battery": BatterySettings(player, args); break;
                case "stop": Stop(player); break;
                case "tppos": TpPos(player); break;
                case "tptruck": TpTruck(player); break;
                case "delete": Delete(player); break;
                case "smoke": GiveSmoke(player); break;
                default: Usage(player); break;
            }
        }

        private void Usage(BasePlayer player)
        {
            SendReply(player,
                "<color=#ffd966>/mlrs spawn [1-" + MaxCount + "]</color>  trucks side by side in front of you (default " + DefaultCount + ", remembers the number)\n" +
                "<color=#ffd966>/mlrs load [amount]</color>  rockets into all trucks, up to " + MaxRockets + " (no number: " + MaxRockets + ")\n" +
                "<color=#ffd966>/mlrs pos [G4 | x z]</color>  target for all, nothing given: your position\n" +
                "<color=#ffd966>/mlrs start</color>  fire, truck by truck\n" +
                "<color=#ffd966>/mlrs start sync</color>  all at once\n" +
                "<color=#ffd966>/mlrs battery [amount | off]</color>  /mlrs start then fires in groups: that many at once, then the next ones\n" +
                "<color=#ffd966>/mlrs battery cd [ms]</color>  within a group every truck starts randomly 0 to ms after the previous one (0 = off)\n" +
                "<color=#ffd966>/mlrs stop</color>  stop firing, rockets stay loaded\n" +
                "<color=#ffd966>/mlrs tppos | tptruck</color>  teleport to the target or to the trucks\n" +
                "<color=#ffd966>/mlrs delete</color>  delete all trucks\n" +
                "<color=#ffd966>/mlrs smoke</color>  a supply signal that calls an MLRS strike instead of a plane\n" +
                "Loading rockets or setting the target in one truck counts for all. Firing in a truck starts the row.");
        }

        private void Spawn(BasePlayer player, string countArg)
        {
            if (_prefab == null) { SendReply(player, "MLRS prefab not found."); return; }
            int count;
            if (countArg == null || !int.TryParse(countArg, out count))
                count = _counts.ContainsKey(player.userID) ? _counts[player.userID] : DefaultCount;
            count = Mathf.Clamp(count, 1, MaxCount);
            _counts[player.userID] = count;

            Battery old;
            if (_batteries.TryGetValue(player.userID, out old)) Remove(old);
            var b = new Battery { Owner = player };
            _groupSizes.TryGetValue(player.userID, out b.GroupSize);
            _cds.TryGetValue(player.userID, out b.CdMs);
            _batteries[player.userID] = b;

            var forward = player.eyes.HeadForward();
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.01f) forward = Vector3.forward;
            forward.Normalize();
            var right = Vector3.Cross(Vector3.up, forward);
            var rotation = Quaternion.LookRotation(forward);
            var centre = player.transform.position + forward * Ahead;
            int skipped = 0;
            for (int i = 0; i < count; i++)
            {
                var spot = centre + right * ((i - (count - 1) / 2f) * Spacing);
                Vector3 ground;
                if (!Ground(spot, out ground)) { skipped++; continue; }
                var truck = GameManager.server.CreateEntity(_prefab, ground, rotation) as MLRS;
                if (truck == null) { skipped++; continue; }
                truck.Spawn();
                b.Trucks.Add(truck);
            }
            if (b.Trucks.Count > 0) AddMarkers(b, centre, b.Trucks.Count);
            // the storage boxes are child entities that exist only after spawn, so the aiming module goes in a moment later
            timer.Once(1f, () =>
            {
                var module = ItemManager.FindItemDefinition(ModuleItem);
                foreach (var truck in b.Trucks)
                {
                    if (truck == null || truck.IsDestroyed) continue;
                    var dash = Dash(truck);
                    if (dash != null && dash.inventory.IsEmpty()) dash.inventory.AddItem(module, 1);
                }
                if (b.Trucks.Count > 0) { b.Target = b.Trucks[0].UserTargetHitPos; b.Ammo = AmmoOf(b.Trucks[0]); }
            });
            SendReply(player, b.Trucks.Count + " MLRS spawned" + (skipped > 0 ? ", " + skipped + " spots without ground skipped" : "") +
                ". Rockets: /mlrs load or put them into a truck. Target: /mlrs pos G4.");
        }

        // the battery shows on the map like a shop with a yellow circle until its last truck is gone
        private static void AddMarkers(Battery b, Vector3 at, int count)
        {
            var shop = GameManager.server.CreateEntity("assets/prefabs/deployable/vendingmachine/vending_mapmarker.prefab", at) as VendingMachineMapMarker;
            if (shop != null)
            {
                shop.markerShopName = "MLRS battery (" + count + " Trucks)";
                shop.enableSaving = false;
                shop.Spawn();
                b.Markers.Add(shop);
            }
            var circle = GameManager.server.CreateEntity("assets/prefabs/tools/map/genericradiusmarker.prefab", at) as MapMarkerGenericRadius;
            if (circle != null)
            {
                circle.color1 = new Color(1f, 0.85f, 0f);
                circle.color2 = new Color(1f, 0.6f, 0f);
                circle.alpha = 0.45f;
                circle.radius = Mathf.Clamp(count * Spacing / 150f, 0.25f, 1.5f);
                circle.enableSaving = false;
                circle.Spawn();
                circle.SendUpdate();
                b.Markers.Add(circle);
            }
        }

        private const float MapCell = 146.3f;       // metres per map grid cell; radius markers are sized in cells

        // the area MLRS rockets may hit (vanilla targetAreaRadius) as a red circle, moved when the target changes
        private static void UpdateTargetMarker(Battery b)
        {
            if (b.Target == Vector3.zero) return;
            var m = b.TargetMarker;
            if (m != null && !m.IsDestroyed && Dist2D(m.transform.position, b.Target) < 1f) return;
            if (m != null && !m.IsDestroyed) m.Kill();
            m = GameManager.server.CreateEntity("assets/prefabs/tools/map/genericradiusmarker.prefab", b.Target) as MapMarkerGenericRadius;
            b.TargetMarker = m;
            if (m == null) return;
            float area = b.Trucks.Count > 0 && b.Trucks[0] != null ? b.Trucks[0].targetAreaRadius : 30f;
            m.color1 = new Color(1f, 0.15f, 0.1f);
            m.color2 = new Color(1f, 0.85f, 0f);
            m.alpha = 0.5f;
            m.radius = Mathf.Max(0.12f, area / MapCell);
            m.enableSaving = false;
            m.Spawn();
            m.SendUpdate();
        }

        // "force load": the network groups around the trucks and the target stay subscribed for the owner,
        // so after a teleport the trucks are already on his client instead of streaming in
        private static void Pin(Battery b)
        {
            var owner = b.Owner;
            if (owner == null || !owner.IsConnected || owner.net == null || owner.net.subscriber == null) return;
            var want = new HashSet<Network.Visibility.Group>();
            foreach (var t in b.Trucks)
                if (t != null && !t.IsDestroyed) want.Add(Network.Net.sv.visibility.GetGroup(t.transform.position, t.networkRange));
            if (b.Target != Vector3.zero)
                for (int dx = -1; dx <= 1; dx += 2)
                    for (int dz = -1; dz <= 1; dz += 2)
                        foreach (EntityNetworkRange r in Enum.GetValues(typeof(EntityNetworkRange)))
                            want.Add(Network.Net.sv.visibility.GetGroup(b.Target + new Vector3(dx * 40f, 0f, dz * 40f), r));
            want.RemoveWhere(g => g == null);
            b.Pinned.Clear();
            b.Pinned.UnionWith(want);
            foreach (var g in want)
            {
                if (owner.net.subscriber.IsSubscribed(g)) continue;
                owner.net.subscriber.Subscribe(g);
                owner.OnNetworkGroupEnter(g);
            }
        }

        // the game drops far groups on every subscription update; keep the pinned ones
        private object OnNetworkSubscriptionsUpdate(Network.Networkable net, List<Network.Visibility.Group> add, List<Network.Visibility.Group> remove)
        {
            if (remove == null || remove.Count == 0 || _batteries.Count == 0 || net == null) return null;
            var player = net.handler as BasePlayer;
            Battery b;
            if (player == null || !_batteries.TryGetValue(player.userID, out b) || b.Pinned.Count == 0 || b.Owner != player) return null;
            remove.RemoveAll(g => b.Pinned.Contains(g));
            return null;
        }

        private static bool Ground(Vector3 spot, out Vector3 ground)
        {
            RaycastHit hit;
            var from = spot + Vector3.up * 60f;
            if (Physics.Raycast(from, Vector3.down, out hit, 150f, Rust.Layers.Mask.Terrain | Rust.Layers.Mask.World | Rust.Layers.Mask.Construction))
            {
                ground = hit.point + Vector3.up * 0.2f;
                return ground.y > TerrainMeta.WaterMap.GetHeight(ground) - 0.5f;
            }
            ground = spot;
            return false;
        }

        private void Load(BasePlayer player, string countArg)
        {
            var b = Mine(player);
            if (b == null) return;
            if (b.Mode != Mode.Idle) { SendReply(player, "The trucks are firing right now."); return; }
            int n;
            if (countArg == null || !int.TryParse(countArg, out n)) n = int.MaxValue;
            int set = SetAmmoAll(b, Mathf.Max(0, n), null);
            SendReply(player, set + " rockets in each of the " + b.Trucks.Count + " trucks.");
        }

        private void Pos(BasePlayer player, string[] args)
        {
            var b = Mine(player);
            if (b == null) return;
            if (b.Mode != Mode.Idle) { SendReply(player, "The trucks are firing right now."); return; }
            Vector3 target;
            string label;
            float x, z;
            if (args.Length >= 3 && float.TryParse(args[1], out x) && float.TryParse(args[2], out z))
            {
                target = new Vector3(x, 0f, z);
                label = x.ToString("0") + " " + z.ToString("0");
            }
            else if (args.Length >= 2)
            {
                var grid = MapHelper.StringToPosition(args[1]);
                if (!grid.HasValue) { SendReply(player, "Unknown grid: " + args[1] + " (e.g. G4)."); return; }
                target = grid.Value;
                label = args[1].ToUpperInvariant();
            }
            else
            {
                target = player.transform.position;
                label = "your position (" + MapHelper.PositionToString(target) + ")";
            }
            SetTargetAll(b, target, null);
            float near = float.MaxValue;
            foreach (var t in b.Trucks) near = Mathf.Min(near, Dist2D(t.transform.position, target));
            SendReply(player, "Target for all " + b.Trucks.Count + " trucks: " + label +
                (near < b.Trucks[0].minRange ? ". <color=#ff8040>Warning: below " + b.Trucks[0].minRange.ToString("0") + " m, the MLRS cannot fire that close.</color>" : "."));
        }

        // /mlrs battery [n | off] and /mlrs battery cd [ms]: settings only, /mlrs start fires
        private void BatterySettings(BasePlayer player, string[] args)
        {
            ulong id = player.userID;
            int size, cd;
            _groupSizes.TryGetValue(id, out size);
            _cds.TryGetValue(id, out cd);
            string a1 = args.Length > 1 ? args[1].ToLowerInvariant() : null;
            int n;
            if (a1 == "cd")
            {
                if (args.Length < 3 || !int.TryParse(args[2], out n)) { SendReply(player, "Usage: /mlrs battery cd 0-" + MaxCd + " (ms)"); return; }
                cd = Mathf.Clamp(n, 0, MaxCd);
            }
            else if (a1 == "off" || a1 == "aus") size = 0;
            else if (a1 != null)
            {
                if (!int.TryParse(a1, out n)) { SendReply(player, "Usage: /mlrs battery amount | off | cd ms"); return; }
                size = Mathf.Clamp(n, 0, MaxCount);
            }
            _groupSizes[id] = size;
            _cds[id] = cd;
            Battery b;
            if (_batteries.TryGetValue(id, out b)) { b.GroupSize = size; b.CdMs = cd; }
            SendReply(player, (size > 0 ? "Battery: " + size + " trucks at once" : "Battery off: truck by truck") +
                ", delay " + (cd > 0 ? "random 0-" + cd + " ms" : "off") + ". Fire: /mlrs start");
        }

        private void Start(BasePlayer player, bool all)
        {
            var b = Mine(player);
            if (b == null) return;
            if (b.Mode != Mode.Idle) { SendReply(player, "Already running. /mlrs stop"); return; }
            if (b.Ammo <= 0) { SendReply(player, "No rockets loaded: /mlrs load."); return; }
            var mode = all ? Mode.Sync : b.GroupSize > 0 ? Mode.Groups : Mode.Sequence;
            b.Owner = player;
            b.Mode = mode;
            b.Group.Clear();
            b.Waiting.Clear();
            b.NextAt = 0f;
            b.Started.Clear();
            SendReply(player, mode == Mode.Sync ? "All " + b.Trucks.Count + " trucks fire at once." :
                mode == Mode.Groups ? "Firing in groups of " + b.GroupSize + ", " + b.Trucks.Count + " trucks." :
                "Firing: truck by truck, " + b.Trucks.Count + " trucks.");
        }

        // stops every truck; rockets not yet fired stay, and all trucks get the same count again for the next start
        private void Stop(BasePlayer player)
        {
            var b = Mine(player);
            if (b == null) return;
            int left = 0;
            foreach (var t in b.Trucks)
            {
                if (t.IsFiringRockets) EndFire.Invoke(t, null);
                Repair(t);
                left = Mathf.Max(left, AmmoOf(t));
            }
            b.Mode = Mode.Idle;
            b.Group.Clear();
            b.Waiting.Clear();
            b.NextAt = 0f;
            SetAmmoAll(b, left, null);
            SendReply(player, "Stopped. " + b.Trucks.Count + " trucks with " + left + " rockets each.");
        }

        private void TpPos(BasePlayer player)
        {
            Battery b;
            Vector3 target;
            if (_batteries.TryGetValue(player.userID, out b) && b.Target != Vector3.zero) target = b.Target;
            else if (!_lastTarget.TryGetValue(player.userID, out target)) { SendReply(player, "No target yet. /mlrs pos"); return; }
            Vector3 ground;
            if (!Ground(target, out ground))
                ground = new Vector3(target.x, Mathf.Max(TerrainMeta.HeightMap.GetHeight(target), TerrainMeta.WaterMap.GetHeight(target)) + 0.5f, target.z);
            player.Teleport(ground + Vector3.up);
            SendReply(player, "At the target (" + MapHelper.PositionToString(ground) + ").");
        }

        // behind the first truck
        private void TpTruck(BasePlayer player)
        {
            var b = Mine(player);
            if (b == null) return;
            var t = b.Trucks[0];
            Vector3 ground;
            if (!Ground(t.transform.position - t.transform.forward * 8f, out ground)) ground = t.transform.position + Vector3.up * 4f;
            player.Teleport(ground + Vector3.up);
            SendReply(player, "At the trucks (" + b.Trucks.Count + ").");
        }

        private void Delete(BasePlayer player)
        {
            var b = Mine(player);
            if (b == null) return;
            int n = b.Trucks.Count;
            Remove(b);
            _batteries.Remove(player.userID);
            SendReply(player, n + " MLRS deleted.");
        }

        private Battery Mine(BasePlayer player)
        {
            Battery b;
            if (_batteries.TryGetValue(player.userID, out b))
            {
                b.Trucks.RemoveAll(t => t == null || t.IsDestroyed);
                if (b.Trucks.Count > 0) return b;
            }
            SendReply(player, "You have no MLRS. /mlrs spawn");
            return null;
        }

        // ---------- sync + firing ----------

        private void Poll()
        {
            List<ulong> done = null;
            foreach (var pair in _batteries)
            {
                var b = pair.Value;
                b.Trucks.RemoveAll(t => t == null || t.IsDestroyed);
                if (b.Trucks.Count == 0) { Remove(b); (done ?? (done = new List<ulong>())).Add(pair.Key); continue; }
                if (b.Target != Vector3.zero) _lastTarget[pair.Key] = b.Target;
                UpdateTargetMarker(b);
                Pin(b);
                if (b.Mode == Mode.Idle) Mirror(b);
                if (b.Mode != Mode.Idle) Run(b);
            }
            if (done != null) foreach (var id in done) _batteries.Remove(id);
        }

        // copy what the player did in one truck (rockets, target) to all others; a truck fired from its seat starts the row
        private void Mirror(Battery b)
        {
            foreach (var t in b.Trucks)
            {
                if (!t.IsFiringRockets) continue;
                var rider = t.GetMounted();
                if (rider != null) b.Owner = rider;
                b.Mode = b.GroupSize > 0 ? Mode.Groups : Mode.Sequence;
                b.Group.Clear();
                b.Started.Clear();
                b.Started.Add(t);
                b.Trucks.Remove(t);
                b.Trucks.Insert(0, t);   // the clicked truck goes first
                if (b.Owner != null) SendReply(b.Owner, "Firing: truck by truck, " + b.Trucks.Count + " trucks.");
                return;
            }
            foreach (var t in b.Trucks)
            {
                if (Dist2D(t.UserTargetHitPos, b.Target) > 0.5f) { SetTargetAll(b, t.UserTargetHitPos, t); break; }
            }
            foreach (var t in b.Trucks)
            {
                int ammo = AmmoOf(t);
                if (ammo != b.Ammo) { SetAmmoAll(b, ammo, t); break; }
            }
        }

        // Sequence: one truck at a time; Sync: every truck at once; Groups: GroupSize trucks at once, the next
        // group starts once the whole group is empty. A truck removes itself once empty.
        private void Run(Battery b)
        {
            bool sync = b.Mode != Mode.Sequence;
            var list = b.Trucks;
            if (b.Mode == Mode.Groups)
            {
                b.Group.RemoveAll(t => t == null || t.IsDestroyed);
                if (b.Group.Count == 0)
                    for (int k = 0; k < b.Trucks.Count && b.Group.Count < b.GroupSize; k++) b.Group.Add(b.Trucks[k]);
                list = b.Group;
            }
            for (int i = 0; i < list.Count; i++)
            {
                var t = list[i];
                if (t.IsFiringRockets || b.Waiting.Contains(t)) { if (sync) continue; return; }
                if (AmmoOf(t) <= 0)
                {
                    Kill(t);
                    list.RemoveAt(i);
                    if (list != b.Trucks) b.Trucks.Remove(t);
                    i--;
                    continue;
                }
                Repair(t);
                if (sync && b.CdMs > 0 && !b.Started.Contains(t))
                {
                    // staggered: the first truck fires at once, each next one a random 0..CdMs ms after the one before
                    float now = Time.realtimeSinceStartup;
                    float at = b.NextAt >= now ? b.NextAt + UnityEngine.Random.Range(0, b.CdMs + 1) / 1000f : now;
                    b.NextAt = at;
                    var truck = t;
                    b.Waiting.Add(truck);
                    timer.Once(at - now, () =>
                    {
                        if (!b.Waiting.Remove(truck) || b.Mode == Mode.Idle || truck == null || truck.IsDestroyed || truck.IsRealigning) return;
                        Fire(truck, b.Owner);
                        b.Started.Add(truck);
                    });
                    continue;
                }
                if (!t.IsRealigning)
                {
                    Fire(t, b.Owner);
                    b.Started.Add(t);
                }
                if (!sync) return;
            }
            if (b.Trucks.Count == 0 || AllIdleEmpty(b))
            {
                b.Mode = Mode.Idle;
                b.Ammo = 0;
                if (b.Owner != null) SendReply(b.Owner, "MLRS done, all rockets fired.");
            }
        }

        // a salvo wears the aiming module out; put a fresh one in so the truck stays usable from the seat
        private static void Repair(MLRS t)
        {
            if (!t.IsBroken()) return;
            t.SetFlag(BaseEntity.Flags.Broken, false);
            var dash = Dash(t);
            if (dash != null && dash.inventory.IsEmpty()) dash.inventory.AddItem(ItemManager.FindItemDefinition(ModuleItem), 1);
        }

        private static bool AllIdleEmpty(Battery b)
        {
            foreach (var t in b.Trucks) if (t.IsFiringRockets || AmmoOf(t) > 0) return false;
            return true;
        }

        // same as MLRS.Fire, minus the "someone sits in it" check; the rockets belong to the player so they show on his map
        private static void Fire(MLRS t, BasePlayer owner)
        {
            int ammo = AmmoOf(t);
            var tubes = (Array)Tubes.GetValue(t);
            if (ammo <= 0 || tubes == null) return;
            t.SetFlag(BaseEntity.Flags.Reserved6, true);
            RadiusIndex.SetValue(t, 0);
            NextIndex.SetValue(t, Mathf.Min(ammo - 1, tubes.Length - 1));
            var owned = new EntityRef();
            owned.Set(owner);
            OwnerRef.SetValue(t, owned);
            // a delegate equal to the one EndFiring cancels (same target, same method)
            t.InvokeRepeating((Action)Delegate.CreateDelegate(typeof(Action), t, FireNext), 0f, 0.5f);
        }

        private static void SetTargetAll(Battery b, Vector3 target, MLRS except)
        {
            foreach (var t in b.Trucks)
                if (t != except) SetTarget.Invoke(t, new object[] { target });
            b.Target = (except ?? b.Trucks[0]).UserTargetHitPos;
        }

        // returns the count each truck ended up with (capped by the rocket box size)
        private static int SetAmmoAll(Battery b, int count, MLRS except)
        {
            var def = ItemManager.FindItemDefinition(RocketItem);
            int result = count;
            foreach (var t in b.Trucks)
            {
                if (t == except) continue;
                var box = Rockets(t);
                if (box == null) continue;
                int want = Mathf.Min(count, MaxRockets);
                result = want;
                box.inventory.Clear();
                ItemManager.DoRemoves();
                for (int left = want; left > 0; left -= def.stackable)
                {
                    var item = ItemManager.Create(def, Mathf.Min(left, def.stackable));
                    if (!item.MoveToContainer(box.inventory)) item.Remove();
                }
            }
            b.Ammo = except != null ? count : result;
            return b.Ammo;
        }

        private static int AmmoOf(MLRS t)
        {
            var box = Rockets(t);
            return box == null ? 0 : box.inventory.GetAmmoAmount(Rust.AmmoTypes.MLRS_ROCKET);
        }

        private static StorageContainer Rockets(MLRS t) => RocketBox.Invoke(t, null) as StorageContainer;
        private static StorageContainer Dash(MLRS t) => DashBox.Invoke(t, null) as StorageContainer;

        private static void Kill(MLRS t)
        {
            if (t == null || t.IsDestroyed) return;
            // empty the boxes first so nothing drops on the ground
            var box = Rockets(t);
            if (box != null) box.inventory.Clear();
            var dash = Dash(t);
            if (dash != null) dash.inventory.Clear();
            ItemManager.DoRemoves();
            t.Kill();
        }

        private static void Remove(Battery b)
        {
            foreach (var t in b.Trucks) Kill(t);
            b.Trucks.Clear();
            foreach (var m in b.Markers) if (m != null && !m.IsDestroyed) m.Kill();
            b.Markers.Clear();
            if (b.TargetMarker != null && !b.TargetMarker.IsDestroyed) b.TargetMarker.Kill();
            b.TargetMarker = null;
            b.Pinned.Clear();
        }

        // ---------- /mlrs smoke: a supply signal that calls the MLRS of the map ----------

        private const ulong SmokeSkin = 1212;       // marks the item; the game copies it to the held and to the thrown signal
        private const float SmokeSeconds = 60f;     // the signal is gone this long after the throw
        private const float RestWait = 2.5f;        // at most this long until the signal has to lie still

        private class Strike
        {
            public MLRS Truck;
            public bool Temp;                       // spawned for this strike only
            public Vector3 Target;
            public readonly List<ServerProjectile> Rockets = new List<ServerProjectile>();
        }

        private readonly List<Strike> _strikes = new List<Strike>();

        private static bool IsSmoke(BaseEntity signal) => signal.skinID == SmokeSkin;

        private static Item SmokeItem()
        {
            var item = ItemManager.CreateByName("supply.signal", 1, SmokeSkin);
            item.name = "MLRS smoke";
            return item;
        }

        private void GiveSmoke(BasePlayer player)
        {
            player.GiveItem(SmokeItem());
            SendReply(player, "MLRS smoke: throw it, the MLRS of the map fires " + MaxRockets + " rockets at it.");
        }

        private void OnEntitySpawned(SupplySignal signal)
        {
            if (signal == null || !IsSmoke(signal)) return;
            signal.CancelInvoke(signal.Explode);            // this would call the plane
            signal.EnableSaving(false);                     // loaded from a save it would get a new fuse
            signal.Invoke(signal.FinishUp, SmokeSeconds);
            var thrower = signal.creatorEntity as BasePlayer;
            var last = signal.transform.position;
            float until = Time.realtimeSinceStartup + RestWait;
            Timer wait = null;
            wait = timer.Every(0.25f, () =>
            {
                bool gone = signal == null || signal.IsDestroyed;
                var now = gone ? last : signal.transform.position;
                bool rest = gone || Vector3.Distance(now, last) < 0.05f;
                last = now;
                if (!rest && Time.realtimeSinceStartup < until) return;
                wait.Destroy();
                if (!gone) signal.SetFlag(BaseEntity.Flags.On, true);   // the smoke
                var strike = Launch(now, thrower, false);
                if (thrower == null) return;
                SendReply(thrower, strike == null ? "No MLRS available." : "MLRS strike on " + MapHelper.PositionToString(strike.Target) +
                    (strike.Temp ? " (no MLRS on the map in range, sent from elsewhere)." : "."));
            });
        }

        // The rockets start at the truck the way MLRS.FireNextRocket does it, but past its rocket box, module and cooldown:
        // the truck stays as it was, and any number of strikes can run at once.
        // ponytail: the launcher does not turn to the target, set its target for the length of the strike if that matters
        private Strike Launch(Vector3 at, BasePlayer owner, bool spawnTruck)
        {
            var s = new Strike();
            float best = float.MaxValue;
            if (!spawnTruck)
                foreach (var t in MapTrucks())
                {
                    float d = Dist2D(t.transform.position, at);
                    if (d < t.minRange || d >= best) continue;
                    best = d;
                    s.Truck = t;
                }
            if (s.Truck == null)
            {
                // no truck far enough away: one in the air, 500 m off towards the middle of the map, for the length of the strike
                if (_prefab == null) return null;
                var dir = TerrainMeta.Center - at;
                dir.y = 0f;
                dir = dir.sqrMagnitude < 1f ? Vector3.forward : dir.normalized;
                var spot = at + dir * 500f;
                spot.y = WaterLevel.GetWaterOrTerrainSurface(spot, false, false, null) + 100f;
                s.Truck = GameManager.server.CreateEntity(_prefab, spot, Quaternion.LookRotation(-dir)) as MLRS;
                if (s.Truck == null) return null;
                s.Temp = true;
                s.Truck.enableSaving = false;
                s.Truck.Spawn();
            }
            // the game's own rule for a target (inside the map, on the surface, not in a safe zone); the truck keeps its own one
            Vector3 user = s.Truck.UserTargetHitPos, real = s.Truck.trueTargetHitPos;
            SetTarget.Invoke(s.Truck, new object[] { at });
            s.Target = s.Truck.trueTargetHitPos;
            s.Target.y = WaterLevel.GetWaterOrTerrainSurface(s.Target, false, false, null);     // the game leaves 0 here once the map has a safe zone
            s.Truck.UserTargetHitPos = user;
            s.Truck.trueTargetHitPos = real;

            _strikes.Add(s);
            FireOne(s, owner);
            timer.Repeat(0.5f, MaxRockets, () =>
            {
                if (s.Rockets.Count < MaxRockets && s.Truck != null && !s.Truck.IsDestroyed) { FireOne(s, owner); return; }
                if (_strikes.Remove(s) && s.Temp) Kill(s.Truck);
            });
            return s;
        }

        private static void FireOne(Strike s, BasePlayer owner)
        {
            var t = s.Truck;
            int i = s.Rockets.Count;
            var from = t.firingPoint.position;
            var spread = UnityEngine.Random.insideUnitCircle * (t.targetAreaRadius - t.RocketDamageRadius) * (i < t.radiusMods.Length ? t.radiusMods[i] : 1f);
            var goal = s.Target + new Vector3(spread.x, 0f, spread.y);
            float gravity, x = Mathf.Max(1f, Dist2D(from, goal));
            var dir = Ballistics.GetAimToTarget(from, goal, t.rocketSpeed, t.vRotMax, t.rocketBaseGravity, t.minRange, out gravity);
            ServerProjectile rocket;
            t.FireProjectile(t.mlrsRocket, from + t.firingPoint.rotation * t.rocketTubes[i % t.rocketTubes.Length].firingOffset, dir, owner, 0f, 0f, out rocket);
            s.Rockets.Add(rocket);
            if (rocket == null) return;
            // the game's own gravity value is up to 15 m off for steep shots, so it is solved again for this direction
            float flat = new Vector2(dir.x, dir.z).magnitude;
            gravity = 2f * t.rocketSpeed * t.rocketSpeed * flat * (x * dir.y - (goal.y - from.y) * flat) / (x * x);
            rocket.gravityModifier = gravity / -Physics.gravity.y;
            // the 60 s fuse is too short for shots over about 4 km
            var bomb = rocket.GetComponent<TimedExplosive>();
            bomb.CancelInvoke(bomb.Explode);
            bomb.SetFuse(Mathf.Max(bomb.timerAmountMin, x / (t.rocketSpeed * flat) + 15f));
            rocket.ignoreEntity = t;                        // the tubes may point elsewhere
        }

        // every truck that is not part of a battery or spawned for a strike
        private IEnumerable<MLRS> MapTrucks() => BaseNetworkable.serverEntities.OfType<MLRS>().Where(t => !t.IsDestroyed &&
            !_batteries.Values.Any(b => b.Trucks.Contains(t)) && !_strikes.Any(s => s.Temp && s.Truck == t));

        // RCON: two marked signals right after each other and one strike without a map truck, far from everything; rockets are removed in flight
        [ConsoleCommand("mlrs.smoketest")]
        private void CcSmokeTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var keep = BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => e.OwnerID != 0 || e is BasePlayer || e is MLRS).Select(e => e.transform.position).ToList();
            Vector3 at = Vector3.zero;
            float room = 0f;
            for (int x = 1; x < 20; x++)
                for (int z = 1; z < 20; z++)
                {
                    var p = TerrainMeta.Position + new Vector3(TerrainMeta.Size.x * x / 20f, 0f, TerrainMeta.Size.z * z / 20f);
                    float d = keep.Count == 0 ? 9999f : keep.Min(k => Dist2D(k, p));
                    if (d > room) { room = d; at = p; }
                }
            at.y = WaterLevel.GetWaterOrTerrainSurface(at, false, false, null) + 1f;
            var trucks = MapTrucks().ToList();
            string info = trucks.Count + " map trucks" + string.Concat(trucks.Select(t => " " + t.transform.position)) + ", target " + at + ", nearest player thing " + room.ToString("0") + " m";
            if (room < 400f || arg.GetString(0) == "dry") { Puts("mlrs.smoketest: " + (room < 400f ? "FAIL no free place, " : "DRY ") + info); return; }

            var bad = new List<string>();
            var item = SmokeItem();
            var plain = ItemManager.CreateByName("supply.signal", 1);
            if (!IsSmoke(item.GetHeldEntity() as BaseEntity)) bad.Add("mark does not reach the held signal");
            if (IsSmoke(plain.GetHeldEntity() as BaseEntity)) bad.Add("ordinary signal taken for a marked one");
            string thrown = (item.GetHeldEntity() as ThrownWeapon).prefabToThrow.resourcePath;
            item.Remove();
            plain.Remove();

            Func<string> state = () => string.Concat(trucks.Select(t => t.UserTargetHitPos + "" + t.trueTargetHitPos + t.flags + AmmoOf(t) + ";"));
            string before = state();
            Func<int> planes = () => BaseNetworkable.serverEntities.Count(e => e is CargoPlane || e is SupplyDrop);
            int planesBefore = planes();
            var signals = new List<SupplySignal>();
            Action signal = () =>
            {
                var sig = GameManager.server.CreateEntity(thrown, at) as SupplySignal;
                sig.skinID = SmokeSkin;
                sig.Spawn();
                if (sig.IsInvoking(sig.Explode)) bad.Add("plane still armed");
                if (!sig.IsInvoking(sig.FinishUp)) bad.Add("signal stays forever");
                signals.Add(sig);
            };
            signal();
            timer.Once(0.5f, () => signal());
            var strikes = new List<Strike> { Launch(at, null, true) };
            var born = new Dictionary<ServerProjectile, float>();
            var flown = 0;
            float end = Time.realtimeSinceStartup + 10f, worst = 0f, spread = strikes[0].Truck.targetAreaRadius - strikes[0].Truck.RocketDamageRadius;
            Timer watch = null;
            watch = timer.Every(0.05f, () =>
            {
                float now = Time.realtimeSinceStartup;
                foreach (var s in _strikes) if (!strikes.Contains(s) && Dist2D(s.Target, at) < 60f) strikes.Add(s);
                foreach (var s in strikes)
                    foreach (var rocket in s.Rockets)
                    {
                        if (ReferenceEquals(rocket, null)) continue;
                        float since;
                        if (!born.TryGetValue(rocket, out since))
                        {
                            born[rocket] = now;
                            if (rocket == null) continue;
                            // where it comes down
                            var v = rocket.CurrentVelocity;
                            float g = rocket.gravityModifier * -Physics.gravity.y, high = rocket.transform.position.y - s.Target.y;
                            float air = (v.y + Mathf.Sqrt(Mathf.Max(0f, v.y * v.y + 2f * g * high))) / g;
                            worst = Mathf.Max(worst, Dist2D(rocket.transform.position + v * air, s.Target));
                        }
                        else if (since > 0f && now - since > 0.7f)
                        {
                            born[rocket] = 0f;
                            if (rocket == null || rocket.Impacted) continue;
                            flown++;
                            rocket.GetComponent<BaseEntity>().Kill();
                        }
                    }
                if (now < end) return;
                watch.Destroy();
                foreach (var s in strikes) foreach (var rocket in s.Rockets) if (rocket != null) rocket.GetComponent<BaseEntity>().Kill();
                foreach (var sig in signals) if (sig != null && !sig.IsDestroyed) sig.Kill();
                if (strikes.Count != 3 || strikes.Any(s => s.Rockets.Count != MaxRockets)) bad.Add("rockets per strike: " + string.Join(" ", strikes.Select(s => s.Rockets.Count)));
                if (flown != 3 * MaxRockets) bad.Add("only " + flown + " rockets in the air");
                if (worst > spread + 2f) bad.Add("a rocket comes down " + worst.ToString("0") + " m off");
                if (planes() != planesBefore) bad.Add("a plane or drop came");
                if (state() != before) bad.Add("map truck changed: " + before + " -> " + state());
                if (_strikes.Any(s => strikes.Contains(s)) || strikes.Any(s => s.Temp && s.Truck != null && !s.Truck.IsDestroyed)) bad.Add("spawned truck left over");
                Puts("mlrs.smoketest: " + (bad.Count == 0 ? "PASS " : "FAIL " + string.Join(", ", bad) + "; ") + flown + " rockets, from map trucks: " +
                    strikes.Count(s => !s.Temp) + " of 2 signals, widest " + worst.ToString("0") + " m; " + info);
            });
        }

        private static float Dist2D(Vector3 a, Vector3 c)
        {
            a.y = 0f; c.y = 0f;
            return Vector3.Distance(a, c);
        }
    }
}
