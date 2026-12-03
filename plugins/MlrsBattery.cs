using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("MlrsBattery", "Alex", "1.2.0")]
    [Description("/mlrs: a row of synced MLRS trucks. Rockets and target are copied to every truck, firing runs truck after truck, all at once or in groups")]
    public class MlrsBattery : RustPlugin
    {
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

        [ChatCommand("mlrs")]
        private void CmdMlrs(BasePlayer player, string command, string[] args)
        {
            if (!player.IsAdmin) { SendReply(player, "Nur für Admins."); return; }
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
                default: Usage(player); break;
            }
        }

        private void Usage(BasePlayer player)
        {
            SendReply(player,
                "<color=#ffd966>/mlrs spawn [1-" + MaxCount + "]</color>  Trucks nebeneinander vor dir (Standard " + DefaultCount + ", merkt sich die Zahl)\n" +
                "<color=#ffd966>/mlrs load [Anzahl]</color>  Raketen in alle Trucks, bis " + MaxRockets + " (ohne Zahl: " + MaxRockets + ")\n" +
                "<color=#ffd966>/mlrs pos [G4 | x z]</color>  Ziel für alle, ohne Angabe: deine Position\n" +
                "<color=#ffd966>/mlrs start</color>  feuern, Truck nach Truck\n" +
                "<color=#ffd966>/mlrs start sync</color>  alle gleichzeitig\n" +
                "<color=#ffd966>/mlrs battery [Anzahl | off]</color>  danach feuert /mlrs start in Gruppen: so viele gleichzeitig, dann die nächsten\n" +
                "<color=#ffd966>/mlrs battery cd [ms]</color>  in einer Gruppe startet jeder Truck zufällig 0 bis ms nach dem vorigen (0 = aus)\n" +
                "<color=#ffd966>/mlrs stop</color>  Feuer stoppen, Raketen bleiben drin\n" +
                "<color=#ffd966>/mlrs tppos | tptruck</color>  zum Ziel oder zu den Trucks teleportieren\n" +
                "<color=#ffd966>/mlrs delete</color>  alle Trucks löschen\n" +
                "Raketen einlegen oder Ziel im Truck setzen gilt für alle. Feuern im Truck startet die Reihe.");
        }

        private void Spawn(BasePlayer player, string countArg)
        {
            if (_prefab == null) { SendReply(player, "MLRS-Prefab nicht gefunden."); return; }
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
            SendReply(player, b.Trucks.Count + " MLRS gespawnt" + (skipped > 0 ? ", " + skipped + " Plätze ohne Boden übersprungen" : "") +
                ". Raketen: /mlrs load oder in einen Truck legen. Ziel: /mlrs pos G4.");
        }

        // the battery shows on the map like a shop with a yellow circle until its last truck is gone
        private static void AddMarkers(Battery b, Vector3 at, int count)
        {
            var shop = GameManager.server.CreateEntity("assets/prefabs/deployable/vendingmachine/vending_mapmarker.prefab", at) as VendingMachineMapMarker;
            if (shop != null)
            {
                shop.markerShopName = "MLRS Batterie (" + count + " Trucks)";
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
            if (b.Mode != Mode.Idle) { SendReply(player, "Die Trucks feuern gerade."); return; }
            int n;
            if (countArg == null || !int.TryParse(countArg, out n)) n = int.MaxValue;
            int set = SetAmmoAll(b, Mathf.Max(0, n), null);
            SendReply(player, set + " Raketen in jedem der " + b.Trucks.Count + " Trucks.");
        }

        private void Pos(BasePlayer player, string[] args)
        {
            var b = Mine(player);
            if (b == null) return;
            if (b.Mode != Mode.Idle) { SendReply(player, "Die Trucks feuern gerade."); return; }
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
                if (!grid.HasValue) { SendReply(player, "Unbekanntes Feld: " + args[1] + " (z. B. G4)."); return; }
                target = grid.Value;
                label = args[1].ToUpperInvariant();
            }
            else
            {
                target = player.transform.position;
                label = "deine Position (" + MapHelper.PositionToString(target) + ")";
            }
            SetTargetAll(b, target, null);
            float near = float.MaxValue;
            foreach (var t in b.Trucks) near = Mathf.Min(near, Dist2D(t.transform.position, target));
            SendReply(player, "Ziel für alle " + b.Trucks.Count + " Trucks: " + label +
                (near < b.Trucks[0].minRange ? ". <color=#ff8040>Achtung: unter " + b.Trucks[0].minRange.ToString("0") + " m, so nah schießt der MLRS nicht.</color>" : "."));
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
                if (args.Length < 3 || !int.TryParse(args[2], out n)) { SendReply(player, "Benutzung: /mlrs battery cd 0-" + MaxCd + " (ms)"); return; }
                cd = Mathf.Clamp(n, 0, MaxCd);
            }
            else if (a1 == "off" || a1 == "aus") size = 0;
            else if (a1 != null)
            {
                if (!int.TryParse(a1, out n)) { SendReply(player, "Benutzung: /mlrs battery Anzahl | off | cd ms"); return; }
                size = Mathf.Clamp(n, 0, MaxCount);
            }
            _groupSizes[id] = size;
            _cds[id] = cd;
            Battery b;
            if (_batteries.TryGetValue(id, out b)) { b.GroupSize = size; b.CdMs = cd; }
            SendReply(player, (size > 0 ? "Battery: " + size + " Trucks gleichzeitig" : "Battery aus: Truck nach Truck") +
                ", Verzögerung " + (cd > 0 ? "zufällig 0-" + cd + " ms" : "aus") + ". Feuern: /mlrs start");
        }

        private void Start(BasePlayer player, bool all)
        {
            var b = Mine(player);
            if (b == null) return;
            if (b.Mode != Mode.Idle) { SendReply(player, "Läuft schon. /mlrs stop"); return; }
            if (b.Ammo <= 0) { SendReply(player, "Keine Raketen drin: /mlrs load."); return; }
            var mode = all ? Mode.Sync : b.GroupSize > 0 ? Mode.Groups : Mode.Sequence;
            b.Owner = player;
            b.Mode = mode;
            b.Group.Clear();
            b.Waiting.Clear();
            b.NextAt = 0f;
            b.Started.Clear();
            SendReply(player, mode == Mode.Sync ? "Alle " + b.Trucks.Count + " Trucks feuern gleichzeitig." :
                mode == Mode.Groups ? "Feuer in Gruppen zu " + b.GroupSize + ", " + b.Trucks.Count + " Trucks." :
                "Feuer: Truck nach Truck, " + b.Trucks.Count + " Trucks.");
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
            SendReply(player, "Gestoppt. " + b.Trucks.Count + " Trucks mit je " + left + " Raketen.");
        }

        private void TpPos(BasePlayer player)
        {
            Battery b;
            Vector3 target;
            if (_batteries.TryGetValue(player.userID, out b) && b.Target != Vector3.zero) target = b.Target;
            else if (!_lastTarget.TryGetValue(player.userID, out target)) { SendReply(player, "Noch kein Ziel. /mlrs pos"); return; }
            Vector3 ground;
            if (!Ground(target, out ground))
                ground = new Vector3(target.x, Mathf.Max(TerrainMeta.HeightMap.GetHeight(target), TerrainMeta.WaterMap.GetHeight(target)) + 0.5f, target.z);
            player.Teleport(ground + Vector3.up);
            SendReply(player, "Am Ziel (" + MapHelper.PositionToString(ground) + ").");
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
            SendReply(player, "Bei den Trucks (" + b.Trucks.Count + ").");
        }

        private void Delete(BasePlayer player)
        {
            var b = Mine(player);
            if (b == null) return;
            int n = b.Trucks.Count;
            Remove(b);
            _batteries.Remove(player.userID);
            SendReply(player, n + " MLRS gelöscht.");
        }

        private Battery Mine(BasePlayer player)
        {
            Battery b;
            if (_batteries.TryGetValue(player.userID, out b))
            {
                b.Trucks.RemoveAll(t => t == null || t.IsDestroyed);
                if (b.Trucks.Count > 0) return b;
            }
            SendReply(player, "Du hast keine MLRS. /mlrs spawn");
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
                if (b.Owner != null) SendReply(b.Owner, "Feuer: Truck nach Truck, " + b.Trucks.Count + " Trucks.");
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
                if (b.Owner != null) SendReply(b.Owner, "MLRS fertig, alle Raketen raus.");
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

        private static float Dist2D(Vector3 a, Vector3 c)
        {
            a.y = 0f; c.y = 0f;
            return Vector3.Distance(a, c);
        }
    }
}
