// Requires: UiKit
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("RaidSim", "Alex", "1.0.0")]
    [Description("Raid simulator: two teams prepare their bases, then one raids the other with what lies in the boxes. Rooms and plots come from Lobby, bases from BaseManager")]
    public class RaidSim : RustPlugin
    {
        [PluginReference] private Plugin Lobby, BaseManager;

        // ---------- knobs ----------

        private const int StartCount = 3;
        private const float GroupGap = 32f;          // foundations closer than this belong to one base: two TC ranges (16 m each) of enemies never touch
        private const float SalvoCooldown = 60f;
        private const int SalvoRockets = 12;
        private const float RocketGap = 0.5f;        // seconds between two rockets, as in the game
        private const float RocketAngle = 60f, RocketHeight = 350f;      // impact angle, and how high above the target a rocket appears
        private const float ChargeEvery = 5f;
        private const string HudUi = "Lobby.Hud", CountUi = "Lobby.Count";      // the lobby's capsule: one HUD at a time
        private const string HudClock = "raid.hudclock", PageClock = "raid.clock", PageRoot = "kit.page";

        private static readonly string[] Names = { "Raiders", "Defenders" };
        private static string ColorOf(int team) => team == 1 ? UiKit.Build : UiKit.Pvp;

        // ---------- state ----------

        // what Lobby knows about a room
        private class Info
        {
            public ulong Owner;
            public int Max = 16;
            public string Code = "", Arena = "-";
            public List<ulong> Players = new List<ulong>();
            public Dictionary<ulong, int> Team = new Dictionary<ulong, int>();
            public int TeamOf(ulong id) { int t; return Team.TryGetValue(id, out t) ? t : 0; }
        }

        // one player in one raid, stays in the result when he leaves
        private class Row { public string Name; public int Team, Kills, Deaths, Shots, Hits, Heads; public float Damage; }

        // a building with a tool cupboard
        private class Base
        {
            public BuildingPrivlidge Tc;
            public ulong Id;                  // of the cupboard: building ids change when a building breaks apart
            public int Parts, Group, Team = -1;
            public Vector3 Center;            // centroid of the foundation footprint
            public readonly List<Vector3> Feet = new List<Vector3>();
            public bool Stands => Tc != null && !Tc.IsDestroyed;
        }

        private class Room
        {
            public int Id;
            public Vector3 Center;
            public float Half;
            public string Phase = "prep";
            public float Since, Ends;         // Ends 0 = no limit
            public int LastLeft = int.MaxValue, PrepMin = 15, RaidMin = 60, Salvos = 2;     // 0 minutes = no limit

            public bool Frozen;               // 3, 2, 1
            public bool Sharing;              // cupboards are handed out on the next tick
            public bool Power;                // everything electric runs without a source, furnaces without wood; off: only what a battery or another source feeds
            public bool BedCd = true;         // beds have a cooldown, for each player and each bed on its own
            public readonly Dictionary<ulong, int> Beds = new Dictionary<ulong, int>();     // bed -> team that spawns there
            public HashSet<ulong> Before = new HashSet<ulong>();                            // stood on the plot before anybody came
            public readonly Dictionary<ulong, int> Side = new Dictionary<ulong, int>();     // cupboard -> team, set by /raid raid|def
            public readonly Dictionary<ulong, int> For = new Dictionary<ulong, int>();      // player -> team he places bases for, chosen in the menu
            public readonly string[] Codes = { Random.Range(1000, 10000).ToString(), Random.Range(1000, 10000).ToString() };     // door locks per team
            public readonly Dictionary<ulong, int> Member = new Dictionary<ulong, int>();   // who is in the room, with the team; Lobby has already forgotten a leaver
            public List<Base> Bases = new List<Base>();                                     // fixed at the start of the raid
            public float ScannedAt = -100f;
            public readonly Dictionary<ulong, Row> Rows = new Dictionary<ulong, Row>();
            public readonly Dictionary<string, int>[] Used = { new Dictionary<string, int>(), new Dictionary<string, int>() }, Destroyed = { new Dictionary<string, int>(), new Dictionary<string, int>() };
            public readonly int[] Fired = new int[2];
            public readonly float[] NextSalvo = new float[2];
            public int Winner = -1;
            public string Reason = "";
            public float Length;

            public Base Main(int team) => Bases.Where(b => b.Team == team).OrderByDescending(b => b.Parts).FirstOrDefault();
            public bool Covers(Vector3 p, float slack = 5f) => Mathf.Abs(p.x - Center.x) <= Half + slack && Mathf.Abs(p.z - Center.z) <= Half + slack;
        }

        private readonly Dictionary<int, Room> _rooms = new Dictionary<int, Room>();
        private readonly Dictionary<ulong, Room> _roomOf = new Dictionary<ulong, Room>();
        private readonly Dictionary<int, Info> _fake = new Dictionary<int, Info>();                     // self-check and previews: rooms Lobby does not know
        private readonly Dictionary<ulong, BasePlayer> _bots = new Dictionary<ulong, BasePlayer>();
        private readonly HashSet<ulong> _hud = new HashSet<ulong>();                                    // who has our capsule on screen
        private readonly Dictionary<Vector3, HashSet<ulong>> _clearing = new Dictionary<Vector3, HashSet<ulong>>();      // plots being emptied -> what stays there
        private float _chargeAt;
        private bool _watching;

        private static float Now => Time.realtimeSinceStartup;

        private Info InfoOf(Room r)
        {
            Info fake;
            if (_fake.TryGetValue(r.Id, out fake)) return fake;
            var d = Lobby?.Call("RaidInfo", r.Id) as Dictionary<string, object>;
            if (d == null) return new Info { Players = r.Member.Keys.ToList(), Team = new Dictionary<ulong, int>(r.Member) };
            return new Info
            {
                Owner = (ulong)d["owner"], Max = (int)d["max"], Code = d["code"] as string ?? "", Arena = d["arena"] as string ?? "-",
                Players = (List<ulong>)d["players"], Team = (Dictionary<ulong, int>)d["team"],
            };
        }

        private BasePlayer Find(ulong id) { BasePlayer bot; return _bots.TryGetValue(id, out bot) ? bot : BasePlayer.FindByID(id); }

        private List<BasePlayer> PlayersOf(Room r) => r.Member.Keys.Select(Find).Where(p => p != null).ToList();

        private Room RoomOf(BasePlayer player) { Room r; return player != null && _roomOf.TryGetValue(player.userID, out r) ? r : null; }

        private bool IsOwner(Room r, BasePlayer player) => InfoOf(r).Owner == (ulong)player.userID;

        private static Row RowOf(Room r, ulong id, int team, string name)
        {
            Row row;
            if (!r.Rows.TryGetValue(id, out row)) r.Rows[id] = row = new Row();
            row.Team = team;
            row.Name = UiKit.Plain(name);
            return row;
        }

        private Row RowOf(Room r, BasePlayer player)
        {
            int team;
            if (!r.Member.TryGetValue(player.userID, out team)) return null;
            Row row;
            return r.Rows.TryGetValue(player.userID, out row) ? row : RowOf(r, player.userID, team, player.displayName);
        }

        // ---------- lifecycle ----------

        // these run for every shot and every entity on the server: only while a raid runs
        private static readonly string[] RaidHooks =
        {
            nameof(OnWeaponFired), nameof(OnRocketLaunched), nameof(OnExplosiveThrown), nameof(OnExplosiveDropped), nameof(OnPlayerAttack), nameof(OnEntityKill),
            nameof(OnSleepingBagValidCheck), nameof(OnPlayerRespawn), nameof(OnPlayerRespawned),
        };

        private void Init()
        {
            foreach (var hook in RaidHooks) Unsubscribe(hook);
        }

        private void OnServerInitialized()
        {
            timer.Every(1f, Tick);
            timer.Every(1f, BedTick);
        }

        private void Watch()
        {
            bool on = _rooms.Values.Any(r => r.Phase == "raid");
            if (on == _watching) return;
            _watching = on;
            foreach (var hook in RaidHooks) if (on) Subscribe(hook); else Unsubscribe(hook);
        }

        // Lobby empties its raid rooms right after this, but can no longer ask for the cleaning
        private void Unload()
        {
            foreach (var r in _rooms.Values.ToList())
            {
                foreach (var p in PlayersOf(r))
                {
                    Unshare(p.userID);
                    UiKit.Hide(p, CountUi);
                    if (UiKit.PageOf(p) == "room") UiKit.Close(p);
                    if (Lobby == null) UiKit.Hide(p, HudUi);
                }
                foreach (var e in NewOn(r)) if (!e.IsDestroyed) e.Kill();
            }
            _rooms.Clear();
            _roomOf.Clear();
        }

        // ---------- called by Lobby ----------

        private void RaidOpen(int room, Vector3 center, float half)
        {
            var r = _rooms[room] = new Room { Id = room, Center = center, Half = half };
            // the last raid is still being cleared away: what stood here before that one counts, or its rest would stay for good
            if (!_clearing.TryGetValue(center, out r.Before))
            {
                r.Before = new HashSet<ulong>();
                foreach (var e in BaseNetworkable.serverEntities) if (e != null && e.net != null && r.Covers(e.transform.position)) r.Before.Add(e.net.ID.Value);
            }
            SetPhase(r, "prep", r.PrepMin);
            Watch();
        }

        private void RaidClose(int room)
        {
            Room r;
            if (!_rooms.TryGetValue(room, out r)) return;
            _rooms.Remove(room);
            foreach (var id in r.Member.Keys) { _roomOf.Remove(id); _hud.Remove(id); Unshare(id); }
            r.Phase = "closed";
            Watch();
            Clean(r, true);
        }

        private string RaidPhase(int room) { Room r; return _rooms.TryGetValue(room, out r) ? r.Phase : "prep"; }

        private void RaidJoined(int room, BasePlayer p)
        {
            Room r;
            if (p == null || !_rooms.TryGetValue(room, out r)) return;
            _roomOf[p.userID] = r;
            r.Member[p.userID] = InfoOf(r).TeamOf(p.userID);
            if (r.Phase == "prep" && p.IsConnected) Commands(p);
            if (r.Phase != "raid") { Reshare(r); return; }
            RowOf(r, p);
            Authorize(r);
            if (!p.IsDead()) p.inventory.Strip();
        }

        private void RaidLeft(int room, BasePlayer p)
        {
            Room r;
            if (p == null) return;
            _roomOf.Remove(p.userID);
            _hud.Remove(p.userID);
            Unshare(p.userID);
            UiKit.Hide(p, CountUi);
            int team;
            if (!_rooms.TryGetValue(room, out r) || !r.Member.TryGetValue(p.userID, out team)) return;
            r.Member.Remove(p.userID);
            if (r.Phase == "raid" && r.Member.Count > 0 && !r.Member.ContainsValue(team)) End(r, 1 - team, "All " + Names[team] + " left.");
        }

        private object[] RaidSpawn(int room, BasePlayer p)
        {
            Room r;
            if (p == null || !_rooms.TryGetValue(room, out r)) return null;
            if (r.Phase == "prep") Scan(r);
            // with a cooldown a bed is only used by picking it; "respawn" without one is outside the base
            return SpawnAt(r, InfoOf(r).TeamOf(p.userID), p.userID, r.Phase != "raid" || !r.BedCd);
        }

        // a dead raider whose team has a bed picks one on the death screen; Lobby then skips its quick respawn
        private bool RaidHasBag(int room, BasePlayer p)
        {
            Room r;
            int team;
            if (p == null || !_rooms.TryGetValue(room, out r) || r.Phase != "raid" || !r.Member.TryGetValue(p.userID, out team)) return false;
            Share(r, p.userID);
            return BedsOf(r, team).Count > 0;
        }

        // ---------- beds: every bed is for the whole team, the cooldown counts for each player and each bed on its own ----------

        private List<SleepingBag> BedsOf(Room r, int team)
        {
            var beds = new List<SleepingBag>();
            foreach (var bag in SleepingBag.sleepingBags)
            {
                if (bag == null || bag.IsDestroyed || bag.net == null || !r.Covers(bag.transform.position) || r.Before.Contains(bag.net.ID.Value)) continue;
                int side;
                if (!r.Beds.TryGetValue(bag.net.ID.Value, out side))
                {
                    r.Beds[bag.net.ID.Value] = side = SideOf(r, bag);
                    bag.perPlayerRespawnCooldown = true;
                }
                if (!r.BedCd) bag.unlockTime = 0f;
                if (side == team) beds.Add(bag);
            }
            return beds;
        }

        // The game only offers beds from a player's own list. The others are in it just while he is dead, so they never count for his bed limit.
        private bool Share(Room r, ulong id)
        {
            int team;
            if (!r.Member.TryGetValue(id, out team)) return false;
            List<SleepingBag> list;
            int before = SleepingBag.bagsPerPlayer.TryGetValue(id, out list) ? list.Count : 0;
            foreach (var bag in BedsOf(r, team)) SleepingBag.AddBagForPlayer(bag, id, false);
            return SleepingBag.bagsPerPlayer.TryGetValue(id, out list) && list.Count != before;
        }

        private static void Unshare(ulong id)
        {
            List<SleepingBag> list;
            if (!SleepingBag.bagsPerPlayer.TryGetValue(id, out list)) return;
            foreach (var bag in list.Where(b => b == null || b.IsDestroyed || b.deployerUserID != id).ToList()) SleepingBag.RemoveBagForPlayer(bag, id);
        }

        private static float ReadyAt(SleepingBag bag, ulong id) { float at; return bag.playerCooldowns.TryGetValue(id, out at) ? at : 0f; }

        private object OnSleepingBagValidCheck(SleepingBag bag, ulong playerID, bool ignoreTimers)
        {
            Room r;
            int side, team;
            if (bag == null || bag.net == null || !_roomOf.TryGetValue(playerID, out r) || r.Phase != "raid" || !r.Beds.TryGetValue(bag.net.ID.Value, out side) || !r.Member.TryGetValue(playerID, out team)) return null;
            return side == team && (ignoreTimers || !r.BedCd || ReadyAt(bag, playerID) < Now);
        }

        // the game now puts every bed nearby on cooldown: only the used one keeps it
        private object OnPlayerRespawn(BasePlayer player, SleepingBag bag)
        {
            var r = bag == null ? null : RoomOf(player);
            int team;
            if (r == null || r.Phase != "raid" || !r.Member.TryGetValue(player.userID, out team)) return null;
            ulong id = player.userID;
            var ready = BedsOf(r, team).ToDictionary(b => b, b => ReadyAt(b, id));
            NextTick(() =>
            {
                foreach (var bed in ready) if (bed.Key != null && !bed.Key.IsDestroyed) bed.Key.playerCooldowns[id] = !r.BedCd ? 0f : bed.Key == bag ? Now + bag.EvaluatedSecondsBetweenReuses() : bed.Value;
                if (player != null) player.MarkRespawn(0f);      // or the next bed would be refused for 5 seconds
            });
            return null;
        }

        private void OnPlayerRespawned(BasePlayer player)
        {
            if (RoomOf(player) != null) NextTick(() => { if (player != null && !player.IsDead()) Unshare(player.userID); });
        }

        // the dead see beds that mates put down meanwhile
        private void BedTick()
        {
            foreach (var r in _rooms.Values)
                if (r.Phase == "raid")
                    foreach (var p in PlayersOf(r)) if (p.IsDead() && Share(r, p.userID) && p.IsConnected) p.SendRespawnOptions();
        }

        private void ResetBeds(Room r)
        {
            foreach (var bag in BedsOf(r, 0).Concat(BedsOf(r, 1))) { bag.unlockTime = 0f; bag.playerCooldowns.Clear(); }
            foreach (var p in PlayersOf(r)) if (p.IsDead() && p.IsConnected) p.SendRespawnOptions();
        }

        private object RaidDamage(int room, BaseCombatEntity victim, HitInfo info)
        {
            Room r;
            if (victim == null || info == null || !_rooms.TryGetValue(room, out r)) return null;
            var attacker = info.InitiatorPlayer;
            int side;
            bool member = attacker != null && r.Member.TryGetValue(attacker.userID, out side);
            side = member ? r.Member[attacker.userID] : -1;
            var target = victim as BasePlayer;
            if (target != null)
            {
                int own;
                if (!r.Member.TryGetValue(target.userID, out own)) return null;
                if (r.Phase != "raid" || r.Frozen) return true;
                // mates are safe from guns and blades, not from rockets
                return member && attacker != target && side == own && !info.damageTypes.Has(Rust.DamageType.Explosion) && !info.damageTypes.Has(Rust.DamageType.Heat) ? (object)true : null;
            }
            if (!(victim is DecayEntity)) return null;
            if (info.damageTypes.Has(Rust.DamageType.Decay) || r.Frozen) return true;
            if (r.Phase == "over") return member ? null : (object)true;      // the result stands: blow up what is left
            if (r.Phase == "prep") return member && OwnerTeam(r, victim.OwnerID) == side ? null : (object)true;     // everybody may break the own things, nobody the enemy's
            if (member && SideOf(r, (BaseEntity)victim) != side) Measure(victim, RowOf(r, attacker));
            return null;
        }

        private static int OwnerTeam(Room r, ulong owner) { int t; return r.Member.TryGetValue(owner, out t) ? t : -1; }

        private void RaidDeath(int room, BasePlayer victim, BasePlayer killer)
        {
            Room r;
            if (victim == null || !_rooms.TryGetValue(room, out r) || r.Phase != "raid") return;
            var dead = RowOf(r, victim);
            if (dead == null) return;
            dead.Deaths++;
            var by = killer != null && killer != victim ? RowOf(r, killer) : null;
            if (by != null && by.Team != dead.Team) by.Kills++;
            foreach (var p in PlayersOf(r)) RaidHud(p);
        }

        // ---------- phases ----------

        private static void SetPhase(Room r, string phase, int minutes)
        {
            r.Phase = phase;
            r.Since = Now;
            SetLimit(r, minutes);
        }

        // the clock counts from the start of the phase; a limit that is already over leaves one more minute
        private static void SetLimit(Room r, int minutes)
        {
            r.Ends = minutes == 0 ? 0f : Mathf.Max(r.Since + minutes * 60f, Now + 60f);
            r.LastLeft = minutes == 0 ? int.MaxValue : Left(r);
        }

        private static int Left(Room r) => Mathf.CeilToInt(r.Ends - Now);

        private void Tick()
        {
            if (_rooms.Count == 0) return;
            bool charge = Now >= _chargeAt;
            if (charge) _chargeAt = Now + ChargeEvery;
            foreach (var r in _rooms.Values.ToList())
            {
                if (r.Phase == "over") continue;
                if (charge) Charge(r);
                if (charge && r.Phase == "raid") { Turrets(r); Stations(r); }
                if (r.Ends > 0f && !r.Frozen)
                {
                    int left = Left(r);
                    foreach (int mark in r.Phase == "prep" ? new[] { 300, 60, 10 } : new[] { 600, 300, 60, 10 })
                        if (left <= mark && r.LastLeft > mark)
                            Tell(r, (r.Phase == "prep" ? "The raid starts in " : "The raid ends in ") + (mark >= 120 ? mark / 60 + " minutes." : mark + " seconds.") + (r.Phase == "prep" ? " All inventories are emptied, only the boxes stay." : ""), "flag", UiKit.Warn);
                    r.LastLeft = left;
                    if (left <= 0)
                    {
                        if (r.Phase == "raid") { End(r, 1, "Time is up, the Defenders held out."); continue; }
                        if (Begin(r)) continue;
                        r.Ends = Now + 60f;
                        r.LastLeft = 60;
                    }
                }
                string clock = Clock(r);
                foreach (var p in PlayersOf(r))
                {
                    if (_hud.Contains(p.userID)) UiKit.Patch(p, HudUi, ui => HudTime(ui, clock, true));
                    if (UiKit.PageOf(p) == "room") UiKit.Patch(p, PageRoot, ui => PageTime(ui, PageRoot, clock, true));
                }
            }
        }

        private static string Clock(Room r)
        {
            if (r.Phase == "over") return Span(r.Length);
            return r.Ends <= 0f ? "No limit" : Span(Mathf.Max(0, Left(r)));
        }

        private static string Span(float seconds) => (int)seconds / 60 + ":" + ((int)seconds % 60).ToString("00");

        // what keeps the raid from starting, null = nothing: whoever has enemies to raid needs a cupboard to destroy
        private string Missing(Room r)
        {
            Scan(r);
            for (int team = 0; team < 2; team++)
                if (r.Member.ContainsValue(1 - team) && r.Main(team) == null)
                    return "The " + Names[team] + " have no tool cupboard yet." + (r.Bases.Count > 1 ? " Look at a cupboard and type /raid raid or /raid def." : "");
            return r.Member.Count == 0 ? "Nobody is here." : null;
        }

        private bool Begin(Room r)
        {
            if (r.Phase != "prep") return false;
            string missing = Missing(r);
            if (missing != null)
            {
                var owner = Find(InfoOf(r).Owner);
                if (owner != null) Refuse(owner, missing);
                return false;
            }
            BaseManager?.Call("BasesReady", r.Center, r.Half);
            Scan(r);            // some buildings have been finished just now
            r.Rows.Clear();
            for (int t = 0; t < 2; t++) { r.Used[t].Clear(); r.Destroyed[t].Clear(); r.Fired[t] = 0; r.NextSalvo[t] = 0f; }
            r.Winner = -1;
            r.Frozen = true;
            SetPhase(r, "raid", r.RaidMin);
            Lobby?.Call("RaidPhaseChanged", r.Id, "raid");       // before the strip: from here on nobody flies or takes items from F1
            Watch();
            foreach (var e in NewOn(r)) if (e is DroppedItem || e is DroppedItemContainer || e is LootableCorpse) e.Kill();      // nothing hidden in the grass
            Authorize(r);
            ResetBeds(r);
            if (!r.Power) CutPower(r);
            Charge(r);
            Stations(r);
            var spots = new Dictionary<ulong, Vector3>();
            foreach (var p in PlayersOf(r))
            {
                RowOf(r, p);
                UiKit.Close(p);
                if (p.IsDead()) continue;        // comes back with nothing
                p.EndLooting();
                p.inventory.crafting.CancelAll();
                p.inventory.Strip();
                p.health = p.MaxHealth();
                p.metabolism.bleeding.SetValue(0f);
                p.metabolism.calories.SetValue(p.metabolism.calories.max);
                p.metabolism.hydration.SetValue(p.metabolism.hydration.max);
                var at = SpawnAt(r, r.Member[p.userID], p.userID);
                var pos = (Vector3)at[0];
                p.EnsureDismounted();
                p.Teleport(pos);
                p.viewAngles = new Vector3(0f, (float)at[1], 0f);
                if (p.IsConnected) p.ClientRPC(RpcTarget.Player("ForceViewAnglesTo", p), p.viewAngles);
                p.SendNetworkUpdateImmediate();
                spots[p.userID] = pos;
            }
            foreach (var p in PlayersOf(r)) RaidHud(p);
            Countdown(r, spots);
            return true;
        }

        private void Countdown(Room r, Dictionary<ulong, Vector3> spots)
        {
            int step = 0;
            Timer t = null;
            t = timer.Every(0.25f, () =>
            {
                if (r.Phase != "raid") { r.Frozen = false; t.Destroy(); foreach (var p in PlayersOf(r)) UiKit.Hide(p, CountUi); return; }
                var players = PlayersOf(r).Where(p => !p.IsDead()).ToList();
                int left = StartCount - step / 4;
                if (step % 4 == 0) foreach (var p in players) ShowCount(p, left > 0 ? left.ToString() : "RAID");
                step++;
                Vector3 pos;
                if (left > 0)
                {
                    foreach (var p in players) if (spots.TryGetValue(p.userID, out pos) && Vector3.Distance(p.transform.position, pos) > 1.5f) p.Teleport(pos);
                    return;
                }
                t.Destroy();
                r.Frozen = false;
                SetPhase(r, "raid", r.RaidMin);      // the countdown does not cost time
                foreach (var p in players) Reply(p, r.Member[p.userID] == 0 ? "Destroy the main tool cupboard of the Defenders." : "Defend your main tool cupboard, or destroy theirs.", "flag", ColorOf(r.Member[p.userID]));
                timer.Once(0.8f, () => { foreach (var p in players) if (p != null) UiKit.Hide(p, CountUi); });
            });
        }

        private static void ShowCount(BasePlayer player, string text) => UiKit.Panel(player, CountUi, "Hud", 0.5f, 0.68f, 0, 0, 132, 84, false, ui =>
            ui.Text(ui.Root, 0, 0, 132, 84, text, text.Length > 1 ? 30 : 52, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Display));

        private void End(Room r, int winner, string reason)
        {
            if (r.Phase != "raid") return;
            r.Length = r.Frozen ? 0f : Now - r.Since;
            r.Winner = winner;
            r.Reason = reason;
            r.Phase = "over";
            r.Frozen = false;
            Watch();
            foreach (var p in PlayersOf(r)) { Unshare(p.userID); if (p.IsDead() && p.IsConnected) p.SendRespawnOptions(); }
            Lobby?.Call("RaidPhaseChanged", r.Id, "over");
            foreach (var p in PlayersOf(r)) { RaidHud(p); RaidPage(p); }
        }

        private void Again(Room r)
        {
            if (r.Phase != "over") return;
            SetPhase(r, "prep", r.PrepMin);
            Lobby?.Call("RaidPhaseChanged", r.Id, "prep");
            BaseManager?.Call("BaseRefill", r.Center, r.Half, (HashSet<ulong>)null);      // here and not at the start: what was put in since would be lost
            Tell(r, "New preparation: repair or load your bases.", "hammer", UiKit.Build);
            foreach (var p in PlayersOf(r)) { RaidHud(p); if (UiKit.PageOf(p) == "room") RaidPage(p); }
        }

        // ---------- whose base is which ----------

        private static bool IsFoundation(BuildingBlock b) => b.ShortPrefabName.StartsWith("foundation") && !b.ShortPrefabName.Contains("steps");

        private void Scan(Room r, bool cached = false)
        {
            if (r.Phase != "prep" || cached && Now - r.ScannedAt < 3f) return;
            r.ScannedAt = Now;
            var list = new List<Base>();
            foreach (var pair in BuildingManager.server.buildingDictionary)
            {
                var building = pair.Value;
                if (!building.HasBuildingPrivileges() || !building.HasBuildingBlocks()) continue;
                var tc = building.buildingPrivileges[0];
                if (tc == null || tc.IsDestroyed || !r.Covers(tc.transform.position) || r.Before.Contains(tc.net.ID.Value)) continue;
                var b = new Base { Tc = tc, Id = tc.net.ID.Value, Parts = building.buildingBlocks.Count, Center = tc.transform.position };
                var owners = new Dictionary<ulong, int>();
                var sum = Vector3.zero;
                float area = 0f;
                foreach (var block in building.buildingBlocks)
                {
                    int n;
                    owners.TryGetValue(block.OwnerID, out n);
                    owners[block.OwnerID] = n + 1;
                    if (!IsFoundation(block)) continue;
                    var at = block.CenterPoint();
                    at.y = block.transform.position.y;
                    float share = block.ShortPrefabName.Contains("triangle") ? 0.433f : 1f;
                    b.Feet.Add(at);
                    sum += at * share;
                    area += share;
                }
                if (area > 0f) b.Center = sum / area;
                else b.Feet.Add(b.Center);
                b.Team = OwnerTeam(r, owners.OrderByDescending(x => x.Value).First().Key);
                list.Add(b);
            }
            Assign(r, list);
            r.Bases = list;
        }

        private static float Gap(Base a, Base b)
        {
            float best = float.MaxValue;
            foreach (var x in a.Feet) foreach (var y in b.Feet) best = Mathf.Min(best, Flat(x, y));
            return best;
        }

        private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.x, a.z), new Vector2(b.x, b.z));

        private static Base Nearest(IEnumerable<Base> list, Base to) => list.OrderBy(x => Flat(x.Center, to.Center)).FirstOrDefault();

        private static void Assign(Room r, List<Base> list)
        {
            // a main base and its externals are one group
            for (int i = 0; i < list.Count; i++) list[i].Group = i;
            for (int i = 0; i < list.Count; i++)
                for (int j = 0; j < i; j++)
                    if (list[i].Group != list[j].Group && Gap(list[i], list[j]) < GroupGap)
                    {
                        int from = list[i].Group, to = list[j].Group;
                        foreach (var b in list) if (b.Group == from) b.Group = to;
                    }
            // cupboards set by hand: the rest joins the nearest of them when it is close (an external), else it is the other side's
            var set = list.Where(b => r.Side.ContainsKey(b.Id)).ToList();
            foreach (var b in set) b.Team = r.Side[b.Id];
            bool forced = set.Count > 0;
            foreach (var b in list.Except(set))
            {
                if (!forced) break;
                var mates = set.Where(x => x.Group == b.Group).ToList();      // also an external of an external
                var near = (mates.Count > 0 ? mates : set).OrderBy(x => Gap(x, b)).First();
                b.Team = mates.Count > 0 || set.Any(x => x.Team != near.Team) ? near.Team : 1 - near.Team;
            }
            if (!forced && list.Count > 0 && list.Where(b => b.Team >= 0).Select(b => b.Team).Distinct().Count() < 2)
            {
                // one person placed everything: the biggest base defends, the next group is the raiders' one
                var big = list.OrderByDescending(b => b.Parts).First();
                var near = Nearest(list.Where(b => b.Group != big.Group), big);
                if (near != null)
                    foreach (var b in list)
                        b.Team = b.Group == big.Group ? 1 : b.Group == near.Group || Flat(b.Center, near.Center) < Flat(b.Center, big.Center) ? 0 : 1;
                else
                {
                    // a single base: the team without players has it, with two teams its owner's
                    bool red = r.Member.ContainsValue(0), blue = r.Member.ContainsValue(1);
                    foreach (var b in list) b.Team = red != blue ? (red ? 1 : 0) : b.Team >= 0 ? b.Team : 1;
                }
            }
            var known = list.Where(b => b.Team >= 0).ToList();
            foreach (var b in list) if (b.Team < 0) b.Team = known.Count > 0 ? Nearest(known, b).Team : 1;       // built by somebody who has left
        }

        private static int SideAt(Room r, Vector3 pos)
        {
            Base best = null;
            float least = float.MaxValue;
            foreach (var b in r.Bases)      // the nearest foundation, not the middle: an external may stand closer to the enemy's middle than to its own
            {
                float d = b.Feet.Count == 0 ? Flat(b.Center, pos) : b.Feet.Min(f => Flat(f, pos));
                if (d < least) { least = d; best = b; }
            }
            return best == null ? -1 : best.Team;
        }

        // the tool cupboard decides, main or external; the place counts only where none is in charge (any more)
        private static int SideOf(Room r, BaseEntity e)
        {
            var part = e as DecayEntity;
            var building = part?.GetBuilding();
            var tc = part as BuildingPrivlidge ?? (building != null ? building.GetDominatingBuildingPrivilege() : e.GetBuildingPrivilege());
            int team;
            if (tc != null && tc.net != null)
            {
                foreach (var b in r.Bases) if (b.Id == tc.net.ID.Value) return b.Team;
                if (r.Member.TryGetValue(tc.OwnerID, out team)) return team;       // put down during the raid
            }
            var bag = e as SleepingBag;
            return bag != null && r.Member.TryGetValue(bag.deployerUserID, out team) ? team : SideAt(r, e.transform.position);
        }

        // a cupboard put down in the preparation belongs to the team its builder has chosen in the menu
        private void OnEntitySpawned(BuildingPrivlidge tc)
        {
            Room r;
            if (tc != null && tc.OwnerID != 0 && _roomOf.TryGetValue(tc.OwnerID, out r)) { Claim(r, tc); Reshare(r, false); }
        }

        // a new cupboard, or somebody came or changed sides: his whole team is on it, also on one put down by hand or during the raid
        private void Reshare(Room r, bool all = true)
        {
            if (r.Sharing && !all) return;
            r.Sharing = true;
            NextTick(() =>
            {
                r.Sharing = false;
                if (!_rooms.ContainsKey(r.Id) || r.Phase == "over") return;
                Scan(r);
                if (all && (r.Phase == "raid" || r.Side.Count > 0)) Authorize(r, r.Phase == "raid");      // a base still being placed brings its own locks
                else ShareCupboards(r);
            });
        }

        // BaseManager has given a base to the team of the one who placed it: the team chosen for it counts more
        private void OnRaidTeamChanged(int id) { Room r; if (_rooms.TryGetValue(id, out r)) Reshare(r); }

        private static void ShareCupboards(Room r)
        {
            foreach (var tc in On<BuildingPrivlidge>(r))
            {
                // nobody has said whose base it is: before the raid it is the builder's team
                int side = r.Phase == "prep" && r.Side.Count == 0 ? OwnerTeam(r, tc.OwnerID) : SideOf(r, tc);
                if (side < 0) continue;
                var team = r.Member.Where(x => x.Value == side).Select(x => x.Key).ToList();
                if (r.Phase == "prep" && r.Member.ContainsKey(tc.OwnerID) && !team.Contains(tc.OwnerID)) team.Add(tc.OwnerID);      // who builds for the others goes on building
                if (tc.authorizedPlayers.SetEquals(team)) continue;
                tc.authorizedPlayers.Clear();
                tc.authorizedPlayers.UnionWith(team);
                tc.UpdateMaxAuthCapacity();
                tc.SendNetworkUpdate();
            }
        }

        private static void Claim(Room r, BuildingPrivlidge tc)
        {
            int team;
            if (r.Phase == "prep" && tc.net != null && r.Covers(tc.transform.position) && r.For.TryGetValue(tc.OwnerID, out team)) r.Side[tc.net.ID.Value] = team;
        }

        // BaseManager has finished a base (or a phase of it): beds, doors, turrets and cupboard go to its team at once
        private void OnRaidBaseBuilt(int id)
        {
            Room r;
            if (!_rooms.TryGetValue(id, out r) || r.Phase != "prep") return;
            Scan(r);
            if (r.Side.Count > 0) Authorize(r);
            else ShareCupboards(r);
            Redraw(r);
        }

        private void SetSide(Room r, BasePlayer player, int team)
        {
            Scan(r);
            RaycastHit hit;
            var looked = Physics.Raycast(player.eyes.HeadRay(), out hit, 60f, Rust.Layers.Mask.Construction | Rust.Layers.Mask.Deployed) ? hit.GetEntity() as DecayEntity : null;
            var tc = looked?.GetBuilding()?.GetDominatingBuildingPrivilege() ?? looked as BuildingPrivlidge ?? player.GetBuildingPrivilege();
            var b = tc == null ? null : r.Bases.FirstOrDefault(x => x.Id == tc.net.ID.Value);
            if (b == null) { Refuse(player, "Stand in a base with a tool cupboard, or look at it. /raid tcs lists them all."); return; }
            SetSide(r, player, b, team);
        }

        private void SetSide(Room r, BasePlayer player, Base b, int team)
        {
            if (r.Phase == "over") { Refuse(player, "The raid is over."); return; }
            if (r.Phase == "raid")
            {
                // only this one, the rest stays: the emergency brake for a wrong guess
                if (!IsOwner(r, player)) { Refuse(player, "During the raid only the owner of the room can do that."); return; }
                if (b.Team != team && !r.Bases.Any(x => x != b && x.Stands && x.Team == b.Team)) { Refuse(player, "The " + Names[b.Team] + " would have no tool cupboard left."); return; }
                b.Team = team;
            }
            r.Side[b.Id] = team;
            Scan(r);
            Authorize(r);
            Tell(r, "This cupboard now belongs to the " + Names[team] + ": " + BaseText(r, team) + ". Its team is on the cupboard, every door and turret, and spawns at its beds.", "flag", ColorOf(team));
            Redraw(r);
        }

        // /raid tcs, /raid tc 2 def
        private void Cupboards(Room r, BasePlayer player, string number, string word)
        {
            Scan(r);
            int n, team = SideWord(word);
            if (number != "")
            {
                if (!int.TryParse(number, out n) || n < 1 || n > r.Bases.Count || team < 0) Refuse(player, "/raid tc number raid or /raid tc number def; /raid tcs shows the numbers.");
                else SetSide(r, player, r.Bases[n - 1], team);
                return;
            }
            var lines = new List<string> { "<color=#ffb400>Tool cupboards</color>  (/raid tc number raid | def changes one)" };
            for (int i = 0; i < r.Bases.Count; i++)
            {
                var b = r.Bases[i];
                var to = b.Center - player.transform.position;
                string way = new[] { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" }[Mathf.RoundToInt((Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg + 360f) / 45f) % 8];
                lines.Add("<color=#ffd966>" + (i + 1) + "</color>  " + Names[b.Team] + (b == r.Main(b.Team) ? ", main" : ", external") + (b.Stands ? "" : ", destroyed") + "  ·  " + b.Parts + " parts, " + Mathf.RoundToInt(Flat(b.Center, player.transform.position)) + " m " + way + (r.Side.ContainsKey(b.Id) ? "  ·  set by hand" : ""));
            }
            SendReply(player, string.Join("\n", lines.ToArray()));
        }

        // a player in another team: cupboards set by hand keep their side, so locks, turrets and beds change for him
        private void SetTeam(Room r, ulong id, int team)
        {
            int old;
            bool moved = r.Member.TryGetValue(id, out old) && old != team;
            r.Member[id] = team;
            if (moved) Reshare(r);
        }

        private static string BaseText(Room r, int team)
        {
            var own = r.Bases.Where(b => b.Team == team).ToList();
            if (own.Count == 0) return "no base yet";
            int standing = own.Count(b => b.Stands);
            string size = own.Max(b => b.Parts) < 40 ? "FOB" : "Base";
            return size + ", " + (r.Phase == "prep" ? own.Count.ToString() : standing + " of " + own.Count) + (own.Count == 1 ? " TC, " : " TCs, ") + own.Sum(b => b.Parts) + " parts";
        }

        // a loaded base knows only the one who placed it: his team may open its doors and is no target for its turrets
        private void Authorize(Room r, bool locks = true)
        {
            ShareCupboards(r);
            // beds of a pasted base belong to whoever saved it: they go to the team, so its players find them on the death screen
            for (int side = 0; side < 2; side++)
            {
                var team = r.Member.Where(x => x.Value == side).Select(x => x.Key).ToList();
                if (team.Count == 0) continue;
                int next = 0;
                foreach (var bag in On<SleepingBag>(r).Where(x => SideOf(r, x) == side && !team.Contains(x.deployerUserID)))
                {
                    ulong old = bag.deployerUserID;
                    bag.deployerUserID = team[next++ % team.Count];
                    bag.OwnerID = bag.deployerUserID;
                    SleepingBag.OnBagChangedOwnership(bag, old);
                    bag.SendNetworkUpdate();
                }
            }
            Turrets(r);
            r.Beds.Clear();
            foreach (var p in PlayersOf(r))
                if (r.Phase == "raid" && p.IsDead()) { Unshare(p.userID); Share(r, p.userID); if (p.IsConnected) p.SendRespawnOptions(); }
            foreach (var e in On<DecayEntity>(r))
            {
                int side = SideOf(r, e);
                var team = r.Member.Where(x => x.Value == side).Select(x => x.Key).ToList();
                if (side < 0) continue;
                var code = e.GetSlot(BaseEntity.Slot.Lock) as CodeLock;
                if (locks && code == null && e is Door && e.HasSlot(BaseEntity.Slot.Lock) && e.GetSlot(BaseEntity.Slot.Lock) == null)
                {
                    code = GameManager.server.CreateEntity("assets/prefabs/locks/keypad/lock.code.prefab", Vector3.zero, Quaternion.identity) as CodeLock;
                    if (code == null) continue;
                    code.SetParent(e, e.GetSlotAnchorName(BaseEntity.Slot.Lock));
                    code.Spawn();
                    e.SetSlot(BaseEntity.Slot.Lock, code);
                }
                if (code == null) continue;
                code.code = r.Codes[side];
                code.SetFlag(BaseEntity.Flags.Locked, true);
                code.guestPlayers.Clear();
                code.whitelistPlayers.Clear();
                code.whitelistPlayers.AddRange(team);
                code.SendNetworkUpdate();
            }
        }

        // ---------- spawning ----------

        private static object[] Spot(Vector3 pos, Vector3 towards)
        {
            var dir = towards - pos;
            dir.y = 0f;
            return new object[] { pos, dir.sqrMagnitude < 0.01f ? 0f : Quaternion.LookRotation(dir).eulerAngles.y };
        }

        private object[] SpawnAt(Room r, int team, ulong who = 0, bool beds = true)
        {
            var main = r.Main(team);
            var foe = r.Main(1 - team);
            var front = foe != null ? foe.Center : r.Center;
            if (main == null)
            {
                // no base: the own half of the plot, as far as possible from the enemy
                var away = r.Center - front;
                away.y = 0f;
                if (away.sqrMagnitude < 1f) away = team == 0 ? Vector3.left : Vector3.right;
                var side = r.Center + away.normalized * r.Half * 0.7f;
                return Spot(Free(r, side, 0f, front) ?? Free(r, r.Center, r.Half * 0.5f, front) ?? r.Center + Vector3.up, front);
            }
            var bags = SleepingBag.sleepingBags.Where(b => b != null && !b.IsDestroyed && b.buildingID != 0 && r.Covers(b.transform.position) && SideOf(r, b) == team &&
                !r.Member.Keys.Select(Find).Any(p => p != null && !p.IsDead() && Vector3.Distance(p.transform.position, b.transform.position) < 1f)).ToList();
            if (beds && bags.Count > 0)
            {
                Vector3 pos;
                Quaternion rot;
                var mine = bags.Where(b => b.deployerUserID == who).ToList();
                if (mine.Count > 0) bags = mine;
                bags[Random.Range(0, bags.Count)].GetSpawnPos(out pos, out rot);
                return new object[] { pos, rot.eulerAngles.y };
            }
            // outside: past everything that belongs to the base, high walls included
            float edge = 0f;
            foreach (var e in On<DecayEntity>(r)) if (Flat(e.transform.position, main.Center) < 45f && SideOf(r, e) == team) edge = Mathf.Max(edge, Flat(e.transform.position, main.Center));
            return Spot(Free(r, main.Center, edge + 4f, front) ?? Free(r, r.Center, r.Half * 0.5f, front) ?? r.Center + Vector3.up, front);
        }

        // open ground on a ring around a point, first on the side that faces the enemy, then farther around and out
        private static Vector3? Free(Room r, Vector3 center, float radius, Vector3 front)
        {
            var dir = front - center;
            dir.y = 0f;
            dir = dir.sqrMagnitude < 0.01f ? Vector3.forward : dir.normalized;
            float turn = Random.Range(-20f, 20f);
            for (float d = radius; d <= radius + 15f; d += 3f)
                for (int i = 0; i < 24; i++)
                {
                    var at = center + Quaternion.Euler(0f, turn + (i % 2 == 0 ? 1 : -1) * (i + 1) / 2 * 15f, 0f) * dir * d;
                    if (!r.Covers(at, -1f)) continue;
                    RaycastHit hit;
                    if (!Physics.Raycast(new Vector3(at.x, center.y + 80f, at.z), Vector3.down, out hit, 160f, Rust.Layers.Mask.Terrain | Rust.Layers.Mask.World | Rust.Layers.Mask.Construction | Rust.Layers.Mask.Deployed)) continue;
                    if (hit.GetEntity() != null || TerrainMeta.WaterMap.GetHeight(hit.point) > hit.point.y) continue;
                    if (Physics.CheckCapsule(hit.point + Vector3.up * 0.7f, hit.point + Vector3.up * 1.4f, 0.5f, Rust.Layers.Mask.World | Rust.Layers.Mask.Construction | Rust.Layers.Mask.Deployed)) continue;
                    return hit.point + Vector3.up * 0.1f;
                }
            return null;
        }

        // ---------- the plot ----------

        // from the list of all entities: the game's sphere search cuts off silently when two big bases have more colliders than its buffer
        private static List<T> On<T>(Room r) where T : BaseEntity =>
            BaseNetworkable.serverEntities.OfType<T>().Where(e => e != null && !e.IsDestroyed && e.net != null && r.Covers(e.transform.position) && !r.Before.Contains(e.net.ID.Value)).ToList();

        // everything that came since RaidOpen, without players and nature; children go with their parents
        private static List<BaseEntity> NewOn(Room r) => BaseNetworkable.serverEntities.OfType<BaseEntity>()
            .Where(e => e != null && !e.IsDestroyed && e.net != null && !(e is BasePlayer) && !(e is ResourceEntity) && !(e is CollectibleEntity) && e.GetParentEntity() == null &&
                        r.Covers(e.transform.position) && !r.Before.Contains(e.net.ID.Value))
            .OrderBy(e => e is BuildingBlock ? 1 : 0).ToList();

        // a big base has thousands of parts: some per step, so the server does not stutter. Then once more for what fell out of it
        private void Clean(Room r, bool again)
        {
            _clearing[r.Center] = r.Before;
            var list = NewOn(r);
            int next = 0;
            Timer t = null;
            t = timer.Every(0.1f, () =>
            {
                for (int stop = Mathf.Min(next + 200, list.Count); next < stop; next++) if (list[next] != null && !list[next].IsDestroyed) list[next].Kill();
                if (next < list.Count) return;
                t.Destroy();
                if (!again) { _clearing.Remove(r.Center); return; }
                timer.Once(1f, () =>
                {
                    if (_rooms.Values.Any(x => x.Center == r.Center)) _clearing.Remove(r.Center);       // somebody builds here again, the rest goes with his things
                    else Clean(r, false);
                });
            });
        }

        // Without the switch "Always electricity" batteries are the only source: the game lets a charged one with a wire deliver without any input. A little more than full,
        // so the "full" output does not flicker between two visits. Everything else gets power through its wires or not at all.
        // "Always electricity" feeds everything itself, except what opens doors.
        private static void Charge(Room r)
        {
            foreach (var io in On<IOEntity>(r))
            {
                var b = io as ElectricBattery;
                if (b != null) b.SetCharge(b.maxCapactiySeconds + b.maxOutput * (ChargeEvery + 2f));
                else if ((r.Power || Wireless(io)) && Fed(io) && !io.IsPowered()) io.UpdateFromInput(Mathf.Max(io.ConsumptionAmount(), 1) + 10, io is Elevator ? 2 : 0);
            }
            if (r.Power) Furnaces(r, true);
        }

        private static void Furnaces(Room r, bool burn)
        {
            foreach (var oven in On<BaseOven>(r))
                if (oven.ShortPrefabName.Contains("furnace") && !oven.ShortPrefabName.Contains("electric") && oven.HasFlag(BaseOven.AlwaysOn) != burn) oven.SetAlwaysOn(burn);
        }

        // a computer station and its cameras work without a wire, also with realistic electricity
        private static bool Wireless(IOEntity io) => (io is CCTV_RC || io.GetParentEntity() is ComputerStation) && io.inputs != null && io.inputs.Length > 0 && io.inputs[0].connectedTo.Get(true) == null;

        // a loaded base has forgotten names and bookmarks: every station gets the turrets and cameras of its own team
        private static void Stations(Room r)
        {
            var stations = On<ComputerStation>(r);
            if (stations.Count == 0) return;
            var devices = On<IOEntity>(r).Where(x => x is AutoTurret || x is CCTV_RC).ToList();
            foreach (var device in devices)
            {
                var remote = (IRemoteControllable)device;
                if (string.IsNullOrEmpty(remote.GetIdentifier())) remote.UpdateIdentifier((device is CCTV_RC ? "CAMERA" : "TURRET") + device.net.ID.Value, true);
            }
            foreach (var station in stations)
            {
                int side = SideOf(r, station), had = station.controlBookmarks.Count;
                foreach (var device in devices) if (SideOf(r, device) == side) station.ForceAddBookmark(((IRemoteControllable)device).GetIdentifier());
                if (station.controlBookmarks.Count == had) continue;
                station.SendNetworkUpdate();
                var user = station.GetMounted();
                if (user != null) station.SendControlBookmarks(user);
            }
        }

        private static bool Fed(IOEntity io) => io.inputs != null && io.inputs.Length > 0 && !(io is ElectricBattery) && !(io is DoorManipulator) && !io.IsRootEntity();

        // back to real wires: what has none goes out, the rest gets what its wire delivers
        private static void CutPower(Room r)
        {
            Furnaces(r, false);
            foreach (var io in On<IOEntity>(r))
            {
                if (!Fed(io) || Wireless(io) || !io.IsPowered()) continue;
                int slot = io is Elevator ? 2 : 0;    // the first two inputs of a lift call it
                var source = io.inputs[slot].connectedTo.Get(true);
                io.UpdateFromInput(0, slot);
                if (source != null) source.MarkDirtyForceUpdateOutputs();
            }
        }

        // AdminChatCommands powers what is placed without wires: not here, unless the room says so
        private object OnAutoPower(BaseEntity entity)
        {
            foreach (var r in _rooms.Values) if (!r.Power && r.Covers(entity.transform.position)) return false;
            return null;
        }

        // turrets know the team of their cupboard and nobody else, also those put down during the raid
        private static void Turrets(Room r)
        {
            foreach (var turret in On<AutoTurret>(r))
            {
                int side = SideOf(r, turret);
                var team = r.Member.Where(x => x.Value == side).Select(x => x.Key).ToList();
                if (turret.authorizedPlayers.SetEquals(team)) continue;
                turret.authorizedPlayers.Clear();
                turret.authorizedPlayers.UnionWith(team);
                turret.SendNetworkUpdate();
            }
        }

        // ---------- MLRS ----------

        private static MLRS _truck;        // the game's prefab, for its spread

        private static MLRS Truck()
        {
            if (_truck != null) return _truck;
            foreach (var path in GameManifest.Current.entities)
            {
                if (path.IndexOf("mlrs", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                var found = GameManager.server.FindPrefab(path)?.GetComponent<MLRS>();
                if (found != null) return _truck = found;
            }
            return null;
        }

        private void Salvo(BasePlayer player)
        {
            var r = RoomOf(player);
            if (r == null || r.Phase != "raid" || r.Frozen) { Refuse(player, "The MLRS fires in a running raid only."); return; }
            int team = r.Member[player.userID];
            if (team != 0) { Refuse(player, "Only the Raiders have the MLRS."); return; }
            var target = r.Main(1 - team);
            if (target == null || !target.Stands) { Refuse(player, "The enemy has no main base."); return; }
            if (r.Fired[team] >= r.Salvos) { Refuse(player, r.Salvos == 0 ? "MLRS is off in this room." : "The Raiders have fired all " + r.Salvos + " salvos."); return; }
            float wait = r.NextSalvo[team] - Now;
            if (wait > 0f) { Refuse(player, "The next salvo is ready in " + Mathf.CeilToInt(wait) + " s."); return; }
            var ammo = ItemManager.FindItemDefinition("ammo.rocket.mlrs")?.GetComponent<ItemModProjectile>();
            if (ammo == null) { Refuse(player, "This game version has no MLRS rocket."); return; }
            r.Fired[team]++;
            r.NextSalvo[team] = Now + SalvoCooldown;
            foreach (var p in PlayersOf(r))
                if (r.Member[p.userID] == team) Reply(p, UiKit.Plain(player.displayName) + " fired an MLRS salvo, " + (r.Salvos - r.Fired[team]) + " left.", "target", UiKit.Warn);
                else Reply(p, "Incoming MLRS! " + SalvoRockets + " rockets on your main base.", "triangle-alert", UiKit.Pvp);
            foreach (var p in PlayersOf(r)) RaidHud(p);
            var own = r.Main(team);
            var dir = target.Center - (own != null ? own.Center : player.transform.position);
            dir.y = 0f;
            dir = dir.sqrMagnitude < 0.01f ? Vector3.forward : dir.normalized;
            int shot = 0;
            timer.Repeat(RocketGap, SalvoRockets, () =>
            {
                if (r.Phase == "raid" && Rocket(ammo.projectileObject.resourcePath, player, target.Center, dir, shot++)) Use(r, team, "ammo.rocket.mlrs", 1);
            });
        }

        // the last part of a real flight: the rocket appears high above the own side with the speed it would have there
        private static bool Rocket(string prefab, BasePlayer owner, Vector3 target, Vector3 dir, int shot)
        {
            var rocket = GameManager.server.CreateEntity(prefab, target + Vector3.up * RocketHeight);
            var flight = rocket?.GetComponent<ServerProjectile>();
            if (flight == null) { if (rocket != null) rocket.Kill(); return false; }
            var bomb = rocket as TimedExplosive;
            var truck = Truck();
            // the first rockets land close, the later ones anywhere in the target area
            float spread = (truck != null ? truck.targetAreaRadius : 30f) - (bomb != null ? bomb.explosionRadius : 0f);
            if (truck != null && truck.radiusMods != null && shot < truck.radiusMods.Length) spread *= truck.radiusMods[shot];
            var off = Random.insideUnitCircle * Mathf.Max(0f, spread);
            target += new Vector3(off.x, 0f, off.y);
            float speed = Mathf.Max(flight.speed, 50f), g = -Physics.gravity.y * flight.gravityModifier, down = speed * Mathf.Sin(RocketAngle * Mathf.Deg2Rad);
            // flight time from that height (or from the top of the curve, if it is lower), then backwards from the impact
            float root = down * down - 2f * g * RocketHeight;
            float time = g < 0.01f ? RocketHeight / down : (down - Mathf.Sqrt(Mathf.Max(0f, root))) / g;
            var gravity = Vector3.down * g;
            var start = dir * speed * Mathf.Cos(RocketAngle * Mathf.Deg2Rad) + Vector3.down * down - gravity * time;
            rocket.transform.position = target - start * time - gravity * time * (time + Time.fixedDeltaTime) / 2f;       // the game adds the gravity before it moves
            flight.InitializeVelocity(start);
            rocket.creatorEntity = owner;
            rocket.OwnerID = owner.userID;
            if (bomb != null)
            {
                bomb.timerAmountMin = Mathf.Max(bomb.timerAmountMin, time + 5f);
                bomb.timerAmountMax = Mathf.Max(bomb.timerAmountMax, bomb.timerAmountMin);
            }
            rocket.Spawn();
            return true;
        }

        // ---------- statistics, hooked only while a raid runs ----------

        private Room Raiding(BasePlayer player) { var r = RoomOf(player); return r != null && r.Phase == "raid" ? r : null; }

        private static void Count(Dictionary<string, int> dict, string key, int n) { int old; dict.TryGetValue(key, out old); dict[key] = old + n; }

        private static void Use(Room r, int team, string item, int n) => Count(r.Used[team], item, n);

        private void OnWeaponFired(BaseProjectile weapon, BasePlayer player, ItemModProjectile mod, ProtoBuf.ProjectileShoot shoot)
        {
            var r = Raiding(player);
            if (r == null) return;
            RowOf(r, player).Shots += Mathf.Max(1, shoot?.projectiles?.Count ?? 1);       // pellets hit one by one, so they count one by one
            var ammo = weapon?.primaryMagazine?.ammoType;
            if (ammo != null && ammo.shortname.Contains("explosive")) Use(r, r.Member[player.userID], ammo.shortname, 1);
        }

        private void OnRocketLaunched(BasePlayer player, BaseEntity rocket)
        {
            var r = Raiding(player);
            var ammo = (player?.GetHeldEntity() as BaseProjectile)?.primaryMagazine?.ammoType;
            if (r != null && ammo != null) Use(r, r.Member[player.userID], ammo.shortname, 1);
        }

        private void OnExplosiveThrown(BasePlayer player, BaseEntity entity, ThrownWeapon weapon) => Thrown(player, weapon);

        private void OnExplosiveDropped(BasePlayer player, BaseEntity entity, ThrownWeapon weapon) => Thrown(player, weapon);

        private static Dictionary<uint, string> _thrown;       // held weapon -> item: the last one of a stack has no item any more when the hook comes

        private void Thrown(BasePlayer player, ThrownWeapon weapon)
        {
            var r = Raiding(player);
            if (r == null || weapon == null) return;
            if (_thrown == null)
            {
                _thrown = new Dictionary<uint, string>();
                foreach (var def in ItemManager.itemList)
                {
                    var held = def.GetComponent<ItemModEntity>()?.entityPrefab?.Get()?.GetComponent<ThrownWeapon>();
                    if (held != null && !_thrown.ContainsKey(held.prefabID)) _thrown[held.prefabID] = def.shortname;
                }
            }
            string item;
            if (_thrown.TryGetValue(weapon.prefabID, out item)) Use(r, r.Member[player.userID], item, 1);
        }

        private void OnPlayerAttack(BasePlayer attacker, HitInfo info)
        {
            var victim = info?.HitEntity as BasePlayer;
            if (victim == null || attacker == null || victim == attacker || !info.IsProjectile()) return;
            var r = Raiding(attacker);
            int team;
            if (r == null || !r.Member.TryGetValue(victim.userID, out team) || team == r.Member[attacker.userID]) return;
            var row = RowOf(r, attacker);
            row.Hits++;
            if (info.isHeadshot) row.Heads++;
        }

        private class Wound { public Row By; public float Health; }
        private readonly Dictionary<BaseCombatEntity, Wound> _wounds = new Dictionary<BaseCombatEntity, Wound>();

        // The real loss of health, after armour and everything else. ponytail: hits of two players on one part in the same frame go to the first
        private void Measure(BaseCombatEntity e, Row by)
        {
            if (by == null || _wounds.ContainsKey(e)) return;
            _wounds[e] = new Wound { By = by, Health = e.health };
            if (_wounds.Count > 1) return;
            NextTick(() =>
            {
                foreach (var w in _wounds) w.Value.By.Damage += Mathf.Max(0f, w.Value.Health - (w.Key == null || w.Key.IsDestroyed || w.Key.IsDead() ? 0f : w.Key.health));
                _wounds.Clear();
            });
        }

        // every end of a part comes by here, also when it falls because the floor below is gone
        private void OnEntityKill(BaseNetworkable entity)
        {
            var e = entity as DecayEntity;
            if (e == null || e.net == null) return;
            var bed = e as SleepingBag;
            if (bed != null)      // the game takes it only from its owner's list
                foreach (var r in _rooms.Values)
                    if (r.Beds.Remove(bed.net.ID.Value))
                    {
                        foreach (var id in r.Member.Keys) SleepingBag.RemoveBagForPlayer(bed, id);
                        foreach (var p in PlayersOf(r)) if (p.IsDead() && p.IsConnected) p.SendRespawnOptions();
                    }
            var block = e as BuildingBlock;
            var tc = e as BuildingPrivlidge;
            if (block == null && tc == null && !e.IsDead()) return;        // picked up
            var pos = e.transform.position;
            foreach (var r in _rooms.Values)
            {
                if (r.Phase != "raid" || !r.Covers(pos)) continue;
                int side = SideOf(r, e);
                if (side >= 0) Count(r.Destroyed[1 - side], block != null ? BlockName(block) : tc != null ? "Tool cupboard" : PartName(e), 1);
                if (tc == null) return;
                ulong id = tc.net.ID.Value;
                for (int team = 0; team < 2; team++)
                {
                    if (r.Main(team)?.Id != id) continue;
                    int loser = team;
                    NextTick(() => End(r, 1 - loser, "The main tool cupboard of the " + Names[loser] + " was destroyed."));
                    return;
                }
                Tell(r, "An external tool cupboard of the " + Names[side] + " was destroyed.", "flag", ColorOf(1 - side));
                return;
            }
        }

        private static readonly string[] Grades = { "Twig", "Wood", "Stone", "Metal", "HQM" };

        private static string BlockName(BuildingBlock block)
        {
            string name = block.ShortPrefabName;
            string kind = name.StartsWith("wall") ? "wall" : name.StartsWith("floor") ? "floor" : name.StartsWith("foundation") ? "foundation" : name.StartsWith("roof") ? "roof" : "stairs";
            return Grades[Mathf.Clamp((int)block.grade, 0, 4)] + " " + kind;
        }

        private static string PartName(DecayEntity e)
        {
            string name = e.pickup.itemTarget != null ? e.pickup.itemTarget.displayName.english : e.ShortPrefabName.Replace(".deployed", "").Replace(".deployable", "").Replace('.', ' ').Replace('_', ' ');
            return char.ToUpperInvariant(name[0]) + name.Substring(1);
        }

        private static readonly Dictionary<string, float> _sulfur = new Dictionary<string, float> { ["sulfur"] = 1f };

        // sulfur in one piece, down to the raw materials; things nobody can craft have none
        private static float Sulfur(ItemDefinition def)
        {
            float sum;
            if (def == null || _sulfur.TryGetValue(def.shortname, out sum)) return def == null ? 0f : _sulfur[def.shortname];
            _sulfur[def.shortname] = 0f;       // recipes that go around in circles end here
            var recipe = def.Blueprint;
            if (recipe != null && recipe.ingredients != null)
                foreach (var part in recipe.ingredients) sum += part.amount * Sulfur(part.itemDef) / Mathf.Max(1, recipe.amountToCreate);
            return _sulfur[def.shortname] = sum;
        }

        private static int SulfurOf(Dictionary<string, int> used) => Mathf.RoundToInt(used.Sum(x => x.Value * Sulfur(ItemManager.FindItemDefinition(x.Key))));

        // ---------- commands ----------

        private Room Mine(BasePlayer player)
        {
            var r = RoomOf(player);
            if (r == null) Refuse(player, "You are not in a raid room.");
            return r;
        }

        [ChatCommand("skip")]
        private void CmdSkip(BasePlayer player, string command, string[] args)
        {
            var r = Mine(player);
            if (r == null) return;
            if (!IsOwner(r, player)) Refuse(player, "Only the owner of the room starts the raid.");
            else if (r.Phase != "prep") Refuse(player, "There is no preparation to skip.");
            else Begin(r);
        }

        [ChatCommand("mls")]
        private void CmdMls(BasePlayer player, string command, string[] args) => Salvo(player);

        [ChatCommand("refill")]
        private void CmdRefill(BasePlayer player, string command, string[] args)
        {
            if (RoomOf(player) == null && Lobby?.Call("InBuildRoom", player) is true) { BaseManager?.Call("RefillOwn", player); return; }
            var r = Mine(player);
            if (r == null) return;
            if (r.Phase == "over") { Refuse(player, "The raid is over."); return; }
            if (r.Phase == "raid" && !IsOwner(r, player)) { Refuse(player, "During the raid only the owner refills the bases."); return; }
            if (BaseManager == null) { Refuse(player, "The base tools are not loaded."); return; }
            HashSet<ulong> own = null;      // all
            if (r.Phase == "prep")
            {
                Scan(r);
                int team = InfoOf(r).TeamOf(player.userID);
                own = new HashSet<ulong>(r.Bases.Where(b => b.Team == team).Select(b => b.Id));
                if (own.Count == 0) { Refuse(player, "Your team has no tool cupboard yet."); return; }
            }
            var filled = BaseManager.Call("BaseRefill", r.Center, r.Half, own);
            Charge(r);
            Tell(r, UiKit.Plain(player.displayName) + " refilled " + (filled is int ? (int)filled : 0) + " boxes and lockers" + (own == null ? " of both teams." : " of the " + Names[InfoOf(r).TeamOf(player.userID)] + "."), "box", UiKit.Success);
        }

        [ChatCommand("raid")]
        private void CmdRaid(BasePlayer player, string command, string[] args)
        {
            var r = Mine(player);
            if (r == null) return;
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "", side = args.Length > 1 ? args[1].ToLowerInvariant() : "";
            if (sub == "mlrs") Salvo(player);
            else if (sub == "help") Commands(player);
            else if (sub == "end") EndByOwner(r, player);
            else if (sub == "tcs") Cupboards(r, player, "", "");
            else if (sub == "tc") Cupboards(r, player, side, args.Length > 2 ? args[2].ToLowerInvariant() : "");
            else if (sub == "side" && side == "") Refuse(player, "Look at a cupboard and type /raid raid or /raid def.");
            else if (SideWord(sub == "side" ? side : sub) >= 0) SetSide(r, player, SideWord(sub == "side" ? side : sub));
            else if (sub == "side") Refuse(player, "Look at a cupboard and type /raid raid or /raid def.");
            else RaidPage(player);
        }

        private void Commands(BasePlayer player) => SendReply(player, "<color=#ffb400>Raid room</color>  (/raid = window with buttons)\n" +
            string.Join("\n", Help.Select(h => "<color=#ffd966>" + h[0] + "</color>  " + h[1]).ToArray()) +
            "\n<color=#ffd966>/skip</color>  start the raid (owner)  ·  <color=#ffd966>/raid tcs</color>  whose cupboard is which  ·  <color=#ffd966>/raid end</color>  end it (owner)\n<color=#ffd966>/bgrade all 1-4</color>  all your parts to this grade");

        private static int SideWord(string word)
        {
            switch (word)
            {
                case "raid": case "raider": case "raiders": case "red": case "attack": return 0;
                case "def": case "defend": case "defender": case "defenders": case "defense": case "blue": return 1;
                default: return -1;
            }
        }

        private void EndByOwner(Room r, BasePlayer player)
        {
            if (!IsOwner(r, player)) Refuse(player, "Only the owner of the room ends the raid.");
            else if (r.Phase != "raid") Refuse(player, "No raid is running.");
            else End(r, -1, UiKit.Plain(player.displayName) + " ended the raid.");
        }

        [ConsoleCommand("raid.ui")]
        private void CmdUi(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            var r = RoomOf(player);
            if (r == null) return;
            // these check for themselves who may do it
            switch (arg.GetString(0))
            {
                case "refill": CmdRefill(player, "refill", new string[0]); Redraw(r); return;
                case "mls": Salvo(player); Redraw(r); return;
                case "side": SetSide(r, player, arg.GetInt(1) == 1 ? 1 : 0); Redraw(r); return;
                case "base":
                    if (r.Phase != "prep") return;
                    int side = r.For[player.userID] = arg.GetInt(1) == 1 ? 1 : 0;
                    Reply(player, "What you place now belongs to the " + Names[side], "flag", ColorOf(side));
                    player.SendConsoleCommand("base.ui open");
                    return;
            }
            if (!IsOwner(r, player)) return;
            int step = arg.GetInt(1) < 0 ? -1 : 1;
            switch (arg.GetString(0))
            {
                case "prep": if (r.Phase != "prep") return; r.PrepMin = Step(r.PrepMin, step * 5, 5, 60); SetLimit(r, r.PrepMin); break;
                case "time": if (r.Phase != "prep") return; r.RaidMin = Step(r.RaidMin, step * 15, 15, 120); break;
                case "salvos": if (r.Phase != "prep") return; r.Salvos = Mathf.Clamp(r.Salvos + step, 0, 10); break;
                case "power": r.Power = !r.Power; if (r.Power) Charge(r); else CutPower(r); break;
                case "bedcd": r.BedCd = !r.BedCd; ResetBeds(r); break;
                case "start": if (!Begin(r)) Redraw(r); return;
                case "end": EndByOwner(r, player); return;
                case "again": Again(r); return;
                default: return;
            }
            Redraw(r);
            foreach (var p in PlayersOf(r)) RaidHud(p);
        }

        // minutes; 0 = no limit, one step above the highest value
        private static int Step(int value, int step, int min, int max)
        {
            int next = (value == 0 ? max + Mathf.Abs(step) : value) + step;
            return next > max ? 0 : Mathf.Max(min, next);
        }

        // ---------- UI ----------

        private static void Reply(BasePlayer player, string message, string icon = "info", string color = null) => UiKit.Toast(player, message, icon, color);

        private static void Refuse(BasePlayer player, string message) => UiKit.Toast(player, message, "triangle-alert", UiKit.Warn);

        private void Tell(Room r, string message, string icon = "info", string color = null) { foreach (var p in PlayersOf(r)) Reply(p, message, icon, color); }

        private static string Short(string text, int max) => text.Length <= max ? text : text.Substring(0, max - 1) + "…";

        private static string Thousands(float n) => Mathf.RoundToInt(n).ToString("#,0", CultureInfo.InvariantCulture);

        private void Redraw(Room r) { foreach (var p in PlayersOf(r)) if (UiKit.PageOf(p) == "room") RaidPage(p); }

        private static void HudTime(UiKit.Ui ui, string clock, bool update) =>
            ui.Text(ui.Root, 272, 0, 86, 46, clock, clock.Length > 6 ? 14 : 20, UiKit.White, TextAnchor.MiddleRight, UiKit.Strong, HudClock, 0f, update);

        private static void PageTime(UiKit.Ui ui, string root, string clock, bool update) =>
            ui.Text(root, 560, 12, 144, 32, clock, clock.Length > 6 ? 18 : 26, UiKit.White, TextAnchor.MiddleRight, UiKit.Display, PageClock, 0f, update);

        private void RaidHud(BasePlayer player)
        {
            var r = RoomOf(player);
            if (r == null || !player.IsConnected && !player.IsBot) return;
            int team = InfoOf(r).TeamOf(player.userID);
            SetTeam(r, player.userID, team);         // the lobby redraws the HUD after every change of the teams
            Row row;
            r.Rows.TryGetValue(player.userID, out row);
            string you = Names[team], title, detail;
            if (r.Phase == "prep") { title = "Preparation · " + you; detail = "/load · /refill · /raid: room"; }
            else if (r.Phase == "raid")
            {
                title = "Raid · " + you + " · " + (row?.Kills ?? 0) + (row != null && row.Kills == 1 ? " kill" : " kills");
                detail = (team == 0 && r.Salvos > 0 ? "/mls (" + (r.Salvos - r.Fired[team]) + " left) · " : "") + "/raid" + (InfoOf(r).Owner == (ulong)player.userID ? " · /refill" : "");
            }
            else { title = r.Winner < 0 ? "Raid over" : Names[r.Winner] + " win"; detail = "/raid: result · /leave"; }
            string clock = Clock(r);
            UiKit.Panel(player, HudUi, "Hud", 0.5f, 1f, 0, -36, 372, 46, false, ui =>
            {
                string tile = ui.Panel(ui.Root, 8, 8, 30, 30, ColorOf(team), 10);
                ui.Icon(tile, r.Phase == "prep" ? "hammer" : r.Phase == "raid" ? "swords" : "trophy", 7, 7, 16, UiKit.White);
                ui.Text(ui.Root, 48, 5, 226, 18, title, 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(ui.Root, 48, 23, 226, 18, detail, 12, ui.T.Muted);
                HudTime(ui, clock, false);
            });
            _hud.Add(player.userID);
        }

        private void RaidPage(BasePlayer player)
        {
            var r = RoomOf(player);
            if (r == null) return;
            var info = InfoOf(r);
            foreach (var id in info.Players) if (r.Member.ContainsKey(id)) SetTeam(r, id, info.TeamOf(id));
            UiKit.Show(player, "room", "rooms", ui => { if (r.Phase == "over") DrawResult(ui, player, r, info); else DrawRoom(ui, player, r, info); });
        }

        private string NameOf(Room r, ulong id)
        {
            Row row;
            var p = Find(id);
            return p != null ? UiKit.Plain(p.displayName) : r.Rows.TryGetValue(id, out row) ? row.Name : "Player " + id;
        }

        private static readonly string[][] Help =
        {
            new[] { "/load name", "place a saved base" }, new[] { "/base quicksave", "save your base now" },
            new[] { "/base register", "remember the boxes" }, new[] { "/refill", "fill boxes and lockers" },
            new[] { "/raid raid | def", "look at a cupboard: whose base" }, new[] { "/mls", "Raiders: MLRS on the enemy base" },
        };

        private void DrawRoom(UiKit.Ui ui, BasePlayer player, Room r, Info info)
        {
            Scan(r, true);
            bool owner = info.Owner == (ulong)player.userID, prep = r.Phase == "prep", edit = owner && prep;
            ui.Header("Raid · " + (prep ? "Preparation" : "Running"), Short((prep ? "Place both bases. The raid starts with empty inventories." : "Destroy the main tool cupboard of the enemy.") + (owner ? " You are the owner." : " Owner: " + NameOf(r, info.Owner)), 90), "lobby.ui tab rooms");
            PageTime(ui, ui.Root, Clock(r), false);
            ui.Danger(ui.Root, 720, 18, 120, 36, "Leave room", "lobby.ui leave");
            ui.Primary(ui.Root, 852, 18, 120, 36, "Play", "lobby.ui close", UiKit.Purple, "play");

            for (int team = 0; team < 2; team++)
            {
                string card = ui.Card(ui.Root, 28 + team * 312, 76, 300, 332);
                var ids = info.Players.Where(id => info.TeamOf(id) == team).Take(8).ToList();
                ui.Panel(card, 16, 18, 10, 10, ColorOf(team), 5);
                ui.Text(card, 34, 10, 150, 26, Names[team], 15, UiKit.Ink(ColorOf(team)), TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(card, 184, 10, 100, 26, ids.Count + " / 8", 13, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);
                for (int i = 0; i < ids.Count; i++)
                {
                    ulong id = ids[i];
                    float y = 42 + i * 30;
                    Row row;
                    r.Rows.TryGetValue(id, out row);
                    bool kick = owner && id != (ulong)player.userID, move = prep && (owner || id == (ulong)player.userID);
                    ui.Avatar(card, id, 16, y + 2, 24, 8);
                    ui.Text(card, 48, y, 116, 28, Short(NameOf(r, id), 15), 13, ui.T.Text);
                    if (id == info.Owner) ui.Icon(card, "crown", 166, y + 7, 13, UiKit.Warn);
                    if (row != null) ui.Text(card, 180, y, 46, 28, row.Kills + " / " + row.Deaths, 12, ui.T.Muted, TextAnchor.MiddleRight);
                    if (move) ui.Secondary(card, 234, y + 3, 22, 22, null, "lobby.ui team " + id, "repeat", 10);
                    if (kick) ui.Danger(card, 262, y + 3, 22, 22, null, "lobby.ui kick " + id, "x", 10);
                }
                if (ids.Count == 0) ui.Text(card, 16, 42, 268, 28, "Nobody yet", 13, ui.T.Faint);
                ui.Panel(card, 16, 288, 268, 1, ui.T.Line);
                bool has = r.Main(team) != null;
                ui.Icon(card, has ? "circle-check" : "triangle-alert", 16, 302, 14, has ? UiKit.Success : UiKit.Warn);
                ui.Text(card, 38, 295, 246, 28, char.ToUpperInvariant(BaseText(r, team)[0]) + BaseText(r, team).Substring(1), 12, ui.T.Muted);
            }

            string help = ui.Card(ui.Root, 28, 420, 612, 94);
            for (int i = 0; i < Help.Length; i++)
            {
                float x = 16 + i % 2 * 300, y = 11 + i / 2 * 24;
                ui.Text(help, x, y, 112, 24, Help[i][0], 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(help, x + 116, y, 168, 24, Help[i][1], 12, ui.T.Muted);
            }

            string set = ui.Card(ui.Root, 652, 76, 320, 438);
            ui.Text(set, 18, 10, 200, 26, "Settings", 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Stepper(set, 18, 36, 284, "Preparation", Minutes(r.PrepMin), edit ? "raid.ui prep -1" : null, "raid.ui prep 1");
            ui.Stepper(set, 18, 63, 284, "Raid time", Minutes(r.RaidMin), edit ? "raid.ui time -1" : null, "raid.ui time 1");
            ui.Stepper(set, 18, 90, 284, "MLRS salvos, Raiders only", r.Salvos == 0 ? "Off" : r.Salvos.ToString(), edit ? "raid.ui salvos -1" : null, "raid.ui salvos 1");
            ui.Stepper(set, 18, 117, 284, "Players", info.Players.Count + " / " + info.Max, owner ? "lobby.ui max -1" : null, "lobby.ui max 1");
            ui.Text(set, 18, 144, 236, 28, "Bed cooldown, per player and bed", 13, ui.T.Text);
            ui.Toggle(set, 258, 145, r.BedCd, owner ? "raid.ui bedcd" : null);
            ui.Text(set, 18, 171, 236, 28, "Always electricity, no battery needed", 13, ui.T.Text);
            ui.Toggle(set, 258, 172, r.Power, owner ? "raid.ui power" : null);
            ui.Text(set, 18, 198, 200, 28, "Private, with a code", 13, ui.T.Text);
            ui.Toggle(set, 258, 199, info.Code != "", owner ? "lobby.ui privacy" : null);
            if (info.Code != "")
            {
                string code = ui.Panel(set, 18, 228, 284, 38, ui.T.Quiet, 12);
                ui.Text(code, 14, 0, 120, 38, "Invite code", 12, ui.T.Muted);
                ui.Text(code, 120, 0, 150, 38, info.Code, 20, ui.T.Text, TextAnchor.MiddleRight, UiKit.Display);
            }
            if (!prep)
            {
                bool raider = info.TeamOf(player.userID) == 0;
                ui.Text(set, 18, 300, 180, 24, "MLRS left, " + Names[0], 13, UiKit.Ink(ColorOf(0)));
                ui.Text(set, 202, 300, 100, 24, (r.Salvos - r.Fired[0]).ToString(), 13, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
                ui.Secondary(set, 18, 332, raider ? 138 : 284, 34, "Refill boxes", owner ? "raid.ui refill" : null, "box");
                if (raider) ui.Secondary(set, 164, 332, 138, 34, "Fire MLRS", r.Salvos > r.Fired[0] ? "raid.ui mls" : null, "crosshair");
                if (owner) ui.Danger(set, 18, 376, 284, 44, "End raid", "raid.ui end", "flag", 15);
                return;
            }
            int mine;
            if (!r.For.TryGetValue(player.userID, out mine)) mine = -1;
            for (int team = 0; team < 2; team++)
            {
                if (mine == team) ui.Primary(set, 18 + team * 146, 272, 138, 30, Names[team] + " base", "raid.ui base " + team, ColorOf(team), "folder-open", 12);
                else ui.Secondary(set, 18 + team * 146, 272, 138, 30, Names[team] + " base", "raid.ui base " + team, "folder-open", 12);
            }
            ui.Secondary(set, 18, 306, 90, 30, "Quick save", "base.ui act quicksave", null, 11);
            ui.Secondary(set, 115, 306, 90, 30, "Register", "base.ui act register", null, 11);
            ui.Secondary(set, 212, 306, 90, 30, "Refill", "raid.ui refill", null, 11);
            ui.Text(set, 18, 340, 100, 28, "Base in front of you:", 11, ui.T.Muted);
            ui.Secondary(set, 132, 340, 82, 28, Names[0], "raid.ui side 0", null, 11);
            ui.Secondary(set, 220, 340, 82, 28, Names[1], "raid.ui side 1", null, 11);
            if (!owner) ui.Text(set, 18, 376, 284, 44, "The owner starts the raid, or the timer does.", 12, ui.T.Muted, TextAnchor.MiddleCenter);
            if (owner) ui.Primary(set, 18, 376, 284, 44, "Start raid", "raid.ui start", UiKit.Pvp, "swords", 16);
        }

        private static string Minutes(int n) => n == 0 ? "None" : n + " min";

        // order in the result; everything else comes after
        private static readonly string[] Boom = { "ammo.rocket.basic", "ammo.rocket.hv", "ammo.rocket.fire", "ammo.rocket.mlrs", "explosive.timed", "explosive.satchel", "ammo.rifle.explosive", "ammo.grenadelauncher.he", "grenade.f1", "grenade.beancan" };

        private void DrawResult(UiKit.Ui ui, BasePlayer player, Room r, Info info)
        {
            bool owner = info.Owner == (ulong)player.userID;
            string color = r.Winner < 0 ? ui.T.Text : UiKit.Ink(ColorOf(r.Winner));
            ui.Text(ui.Root, 28, 12, 944, 46, r.Winner < 0 ? "No winner" : Names[r.Winner] + " win", 36, color, TextAnchor.MiddleCenter, UiKit.Display);
            ui.Text(ui.Root, 28, 56, 944, 20, r.Reason + " Raid time " + Span(r.Length) + ".", 13, ui.T.Muted, TextAnchor.MiddleCenter);
            for (int team = 0; team < 2; team++)
            {
                string card = ui.Card(ui.Root, 28 + team * 478, 86, 466, 370);
                ui.Panel(card, 16, 17, 10, 10, ColorOf(team), 5);
                ui.Text(card, 34, 9, 120, 26, Names[team], 15, UiKit.Ink(ColorOf(team)), TextAnchor.MiddleLeft, UiKit.Strong);
                string[] heads = { "K / D", "Accuracy", "Headshots", "Damage" };
                float[] xs = { 170, 232, 300, 376 }, ws = { 54, 60, 68, 74 };
                for (int c = 0; c < 4; c++) ui.Text(card, xs[c], 9, ws[c], 26, heads[c], 11, ui.T.Faint, TextAnchor.MiddleRight);
                var rows = r.Rows.Where(x => x.Value.Team == team).OrderByDescending(x => x.Value.Kills).ThenByDescending(x => x.Value.Damage).Take(8).ToList();
                for (int i = 0; i < rows.Count; i++)
                {
                    var row = rows[i].Value;
                    float y = 38 + i * 24;
                    ui.Avatar(card, rows[i].Key, 16, y + 2, 20, 6);
                    ui.Text(card, 44, y, 130, 24, Short(row.Name, 16), 13, r.Member.ContainsKey(rows[i].Key) ? ui.T.Text : ui.T.Faint);
                    string[] cells =
                    {
                        row.Kills + " / " + row.Deaths, row.Shots == 0 ? "-" : Mathf.Min(100, Mathf.RoundToInt(100f * row.Hits / row.Shots)) + "%",
                        row.Hits == 0 ? "-" : Mathf.RoundToInt(100f * row.Heads / row.Hits) + "%", Thousands(row.Damage),
                    };
                    for (int c = 0; c < 4; c++) ui.Text(card, xs[c], y, ws[c], 24, cells[c], 12, c == 0 ? ui.T.Text : ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);
                }
                if (rows.Count == 0) ui.Text(card, 16, 38, 300, 24, "Nobody played here", 13, ui.T.Faint);

                ui.Panel(card, 16, 236, 434, 1, ui.T.Line);
                var used = r.Used[team].OrderBy(x => { int i = System.Array.IndexOf(Boom, x.Key); return i < 0 ? 99 : i; }).ToList();
                ui.Text(card, 16, 241, 200, 22, "Explosives used" + (used.Count > 7 ? " (7 of " + used.Count + " kinds)" : ""), 12, ui.T.Muted);
                if (used.Count > 0) ui.Text(card, 250, 241, 200, 22, Thousands(SulfurOf(r.Used[team])) + " sulfur", 12, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);
                if (used.Count == 0) ui.Text(card, 16, 264, 300, 28, "None", 13, ui.T.Faint);
                for (int i = 0; i < used.Count && i < 7; i++)
                {
                    ui.Item(card, used[i].Key, 14 + i * 62, 264, 28);
                    ui.Text(card, 44 + i * 62, 264, 32, 28, used[i].Value.ToString(), 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                }
                ui.Text(card, 16, 296, 300, 22, "Destroyed", 12, ui.T.Muted);
                var broken = r.Destroyed[team].OrderByDescending(x => x.Key == "Tool cupboard" ? 1 : 0).ThenByDescending(x => x.Value).Select(x => x.Value + " " + x.Key).ToList();
                var lines = Lines(broken, 434f, 12, 2);
                for (int i = 0; i < lines.Count; i++) ui.Text(card, 16, 317 + i * 20, 440, 20, lines[i], 12, ui.T.Text);
                if (lines.Count == 0) ui.Text(card, 16, 317, 300, 20, "Nothing", 13, ui.T.Faint);
            }
            ui.Danger(ui.Root, owner ? 332 : 420, 470, 160, 44, "Leave", "lobby.ui leave", "log-out", 14);
            if (owner) ui.Primary(ui.Root, 504, 470, 164, 44, "Prepare again", "raid.ui again", UiKit.Build, "rotate-ccw", 14);
            else ui.Text(ui.Root, 596, 470, 376, 44, "The owner can start a new preparation.", 12, ui.T.Muted, TextAnchor.MiddleRight);
        }

        // as many entries as fit into the lines, the rest as a number
        private static List<string> Lines(List<string> parts, float width, int size, int max)
        {
            var lines = new List<string>();
            for (int i = 0; i < parts.Count; i++)
            {
                string last = lines.Count > 0 ? lines[lines.Count - 1] + ", " + parts[i] : null;
                float room = lines.Count == max ? width - 50f : width;        // for the "+12 more"
                if (last != null && UiKit.Ui.Width(last, size) <= room) lines[lines.Count - 1] = last;
                else if (lines.Count < max) lines.Add(parts[i]);
                else { lines[max - 1] += ", +" + (parts.Count - i) + " more"; break; }
            }
            return lines;
        }

        // offline pictures: RCON "uikit.preview"
        private void OnUiPreview(BasePlayer bot, System.Action<string> snap)
        {
            const int id = -78;
            var r = _rooms[id] = new Room { Id = id, Center = Vector3.up * 5000f, Half = 1f, ScannedAt = float.MaxValue };
            var info = _fake[id] = new Info { Owner = bot.userID, Code = "4821", Arena = "Preview" };
            string[] names = { "Preview", "Wolfgang the Third", "nick", "xX_RaiderKing_Xx", "Mia", "SulfurSam", "Bob", "LongNameLongNameLong" };
            for (int i = 0; i < 16; i++)
            {
                ulong p = i == 0 ? (ulong)bot.userID : 100ul + (ulong)i;
                info.Players.Add(p);
                r.Member[p] = info.Team[p] = i % 2;
                var row = RowOf(r, p, i % 2, i == 0 ? "Preview" : names[i % 8]);
                row.Kills = 17 - i; row.Deaths = i; row.Shots = 420 + i; row.Hits = 120 - i * 5; row.Heads = 31 - i; row.Damage = 48210f / (i + 1);
            }
            r.Bases.Add(new Base { Team = 0, Parts = 38 }); r.Bases.Add(new Base { Team = 1, Parts = 1240 }); r.Bases.Add(new Base { Team = 1, Parts = 12 });
            _roomOf[bot.userID] = r;
            try
            {
                SetPhase(r, "prep", 15);
                RaidPage(bot); snap("raid-prep");
                RaidHud(bot); snap("hud-raid-prep");
                info.Owner = 101; info.Code = ""; r.Power = true;
                RaidPage(bot); snap("raid-prep-guest");
                info.Owner = bot.userID;
                SetPhase(r, "raid", 60);
                r.Fired[0] = 1;
                RaidPage(bot); snap("raid-running");
                RaidHud(bot); snap("hud-raid");
                int n = 3;
                foreach (var item in Boom) Use(r, 0, item, n = n * 7 % 90 + 1);
                Use(r, 1, "ammo.rifle.explosive", 1280);
                foreach (var name in new[] { "Tool cupboard", "Stone wall", "Metal wall", "Garage Door", "Sheet Metal Door", "HQM floor", "Large Wood Box", "Auto Turret", "Stone foundation", "Metal roof", "Locker" }) Count(r.Destroyed[0], name, n = n * 5 % 40 + 1);
                r.Phase = "over"; r.Winner = 0; r.Length = 1393f; r.Reason = "The main tool cupboard of the Defenders was destroyed.";
                RaidPage(bot); snap("raid-result");
                info.Owner = 101; r.Winner = 1;
                RaidPage(bot); snap("raid-result-guest");
            }
            finally
            {
                _rooms.Remove(id);
                _fake.Remove(id);
                _roomOf.Remove(bot.userID);
                _hud.Remove(bot.userID);
            }
        }

        // ---------- self-check ----------

        // RCON: raid.test [x z], a whole raid with two bots on flat land, takes about 30 seconds
        [ConsoleCommand("raid.test")]
        private void CmdTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            if (_fake.ContainsKey(TestRoom)) { Puts("raid.test is already running"); return; }
            var at = arg.HasArgs(2) ? new Vector3(arg.GetFloat(0), 0f, arg.GetFloat(1)) : FlatLand();
            if (at == null) { Puts("raid.test: no flat land found, give a position: raid.test x z"); return; }
            ServerMgr.Instance.StartCoroutine(Test(at.Value));
        }

        private const int TestRoom = -77;

        private static float GroundAt(float x, float z) => TerrainMeta.HeightMap.GetHeight(new Vector3(x, 0f, z));

        private static Vector3? FlatLand()
        {
            for (int i = 0; i < 3000; i++)
            {
                float half = TerrainMeta.Size.x * 0.4f, x = Random.Range(-half, half), z = Random.Range(-half, half), low = float.MaxValue, high = float.MinValue;
                for (int dx = -40; dx <= 40; dx += 20)
                    for (int dz = -10; dz <= 10; dz += 10) { float y = GroundAt(x + dx, z + dz); low = Mathf.Min(low, y); high = Mathf.Max(high, y); }
                var p = new Vector3(x, 0f, z);
                if (high - low > 2f || low < TerrainMeta.WaterMap.GetHeight(p) + 1f || WaterLevel.Test(new Vector3(x, low + 0.3f, z), true, false)) continue;
                if (!Physics.CheckSphere(new Vector3(x, high, z), 60f, Rust.Layers.Mask.Construction | Rust.Layers.Mask.Deployed)) return p;
            }
            return null;
        }

        private static BaseEntity Put(string prefab, Vector3 pos, ulong owner, DecayEntity root)
        {
            var e = GameManager.server.CreateEntity(prefab, pos);
            if (e == null) return null;
            e.enableSaving = false;
            e.OwnerID = owner;
            var part = e as StabilityEntity;
            if (part != null) part.grounded = true;
            e.Spawn();
            var block = e as BuildingBlock;
            if (block != null) { block.SetGrade(BuildingGrade.Enum.Stone); block.SetHealthToMax(); }
            var decay = e as DecayEntity;
            if (decay == null) return e;
            if (root != null) decay.AttachToBuilding(root);
            else decay.AttachToBuilding(BuildingManager.server.NewBuildingID());
            return e;
        }

        private static string Placed(string item) => ItemManager.FindItemDefinition(item)?.GetComponent<ItemModDeployable>()?.entityPrefab?.resourcePath;

        // foundations in a row and a cupboard on the first one
        private static BuildingPrivlidge TestBase(Vector3 at, int size, ulong owner, List<Vector3> feet)
        {
            float y = float.MinValue;
            for (int i = 0; i < size; i++) y = Mathf.Max(y, GroundAt(at.x, at.z + i * 3f) + 0.5f);
            BuildingBlock root = null;
            for (int i = 0; i < size; i++)
            {
                var pos = new Vector3(at.x, y, at.z + i * 3f);
                feet.Add(pos);
                var block = Put("assets/prefabs/building core/foundation/foundation.prefab", pos, owner, root) as BuildingBlock;
                if (root == null) root = block;
            }
            return Put(Placed("cupboard.tool"), new Vector3(at.x, y, at.z), owner, root) as BuildingPrivlidge;
        }

        private IEnumerator Test(Vector3 at)
        {
            var problems = new List<string>();
            var bots = new List<BasePlayer>();
            at.y = GroundAt(at.x, at.z);
            var info = _fake[TestRoom] = new Info { Owner = 990, Players = { 990, 991 }, Team = { [990] = 0, [991] = 1 } };
            Room r = null;
            bool done = false;
            try
            {
                RaidOpen(TestRoom, at, 50f);
                r = _rooms[TestRoom];
                foreach (ulong id in info.Players)
                {
                    var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at + Vector3.up * 2f) as BasePlayer;
                    if (bot == null) { problems.Add("no bot"); yield break; }
                    bot.enableSaving = false;
                    bot.userID = id;
                    bot.UserIDString = id.ToString();
                    bot.displayName = "Bot " + id;
                    bot.Spawn();
                    bots.Add(bot);
                    _bots[id] = bot;
                    RaidJoined(TestRoom, bot);
                }
                if (Missing(r) == null) problems.Add("starts without a cupboard");

                // both bases from one person: the big one must become the defenders'
                var feet = new List<Vector3>();
                var fob = TestBase(at + Vector3.left * 30f, 1, 990, new List<Vector3>());
                var main = TestBase(at + Vector3.right * 30f, 5, 990, feet);
                if (fob == null || main == null) { problems.Add("cupboard not placed"); yield break; }
                var battery = Put(Placed("electric.battery.rechargable.small"), feet[2], 990, main) as ElectricBattery;
                var turret = Put(Placed("autoturret"), feet[4], 990, main) as AutoTurret;
                if (battery == null || turret == null) problems.Add("battery or turret not placed");
                else
                {
                    battery.ConnectTo(turret, 0, 0);
                    Charge(r);
                    for (float end = Now + 10f; Now < end && !turret.IsPowered();) yield return null;
                    if (!turret.IsPowered()) problems.Add("the battery without input does not power the turret");
                    if (battery.rustWattSeconds < battery.maxCapactiySeconds * 0.99f) problems.Add("the battery is not full");
                    battery.Kill();
                    for (float end = Now + 10f; Now < end && turret.IsPowered();) yield return null;
                    if (turret.IsPowered()) problems.Add("the turret lives on without its battery");
                    r.Power = true;
                    Charge(r);
                    for (float end = Now + 5f; Now < end && !turret.IsPowered();) yield return null;
                    if (!turret.IsPowered()) problems.Add("always electricity: no power without wires");
                    r.Power = false;
                    CutPower(r);
                    for (float end = Now + 5f; Now < end && turret.IsPowered();) yield return null;
                    if (turret.IsPowered()) problems.Add("realistic electricity: still powered without wires");
                    if (Oxide.Core.Interface.CallHook("OnAutoPower", turret) == null) problems.Add("realistic electricity: auto power is not refused");
                }
                Scan(r);
                if (r.Bases.Count != 2) problems.Add(r.Bases.Count + " bases found instead of 2");
                if (r.Main(0)?.Tc != fob || r.Main(1)?.Tc != main) problems.Add("the bases went to the wrong teams");
                r.Side[r.Bases[0].Id] = 1 - r.Bases[0].Team;
                int was = r.Bases[0].Team;
                Scan(r);
                if (r.Bases.First(b => r.Side.ContainsKey(b.Id)).Team == was) problems.Add("/raid side changes nothing");
                r.Side.Clear();

                // built for a team chosen in the menu: the big base for the Raiders, the small one for the Defenders
                r.For[main.OwnerID] = 0; Claim(r, main);
                r.For[fob.OwnerID] = 1; Claim(r, fob);
                Scan(r);
                if (r.Main(0)?.Tc != main || r.Main(1)?.Tc != fob) problems.Add("the team chosen before placing changes nothing");
                r.Side.Clear();
                r.For.Clear();

                // one blueprint with both bases and an external: set one cupboard, the rest follows
                var ext = TestBase(at + Vector3.right * 30f + Vector3.back * 14f, 1, 990, new List<Vector3>());
                r.Side[fob.net.ID.Value] = 0;
                Scan(r);
                if (r.Bases.First(x => x.Tc == main).Team != 1 || r.Bases.First(x => x.Tc == ext).Team != 1) problems.Add("/raid raid on one cupboard: the far base or its external is not the Defenders'");
                r.Side.Clear();
                r.Side[main.net.ID.Value] = 0;
                Scan(r);
                if (r.Bases.First(x => x.Tc == ext).Team != 0 || r.Bases.First(x => x.Tc == fob).Team != 1) problems.Add("/raid raid on the big cupboard: external or far base wrong");
                r.Side.Clear();
                // both set, an external further away than usual: to the nearest, and a player who changes his team changes the turrets
                var ext2 = TestBase(at + Vector3.right * 30f + Vector3.forward * 47f, 1, 990, new List<Vector3>());
                r.Side[fob.net.ID.Value] = 0;
                r.Side[main.net.ID.Value] = 1;
                Scan(r);
                if (r.Bases.First(x => x.Tc == ext2).Team != 1 || r.Bases.First(x => x.Tc == ext).Team != 1) problems.Add("both cupboards set: an external went to the enemy");
                Authorize(r);
                if (turret != null && !turret.authorizedPlayers.SetEquals(new ulong[] { 991 })) problems.Add("turret knows " + string.Join(",", turret.authorizedPlayers));
                for (int i = 1; i >= 0; i--)
                {
                    info.Team[990] = i; info.Team[991] = 1 - i;
                    SetTeam(r, 990, i); SetTeam(r, 991, 1 - i);
                    yield return null;
                    yield return null;
                    ulong now = i == 1 ? 990ul : 991ul;
                    var on = new HashSet<ulong> { now, 990 };      // the builder stays on his cupboards until the raid
                    if (turret != null && !turret.authorizedPlayers.SetEquals(new[] { now }) || !main.authorizedPlayers.SetEquals(on) || !ext2.authorizedPlayers.SetEquals(on)) problems.Add("after a change of teams turret or cupboards know the wrong player");
                }
                // a third player comes during the preparation: on the cupboards of his team, also when BaseManager has just given them to the builder's
                info.Team[992] = 1;
                r.Member[992] = 1;
                main.authorizedPlayers.Clear();
                OnRaidTeamChanged(TestRoom);
                yield return null;
                yield return null;
                if (!main.authorizedPlayers.SetEquals(new ulong[] { 990, 991, 992 }) || fob.authorizedPlayers.Contains(992)) problems.Add("who joins in the preparation is on the wrong cupboards: " + string.Join(",", main.authorizedPlayers));
                r.Side.Clear();
                r.Member[992] = 0;
                Reshare(r, false);
                yield return null;
                yield return null;
                if (!main.authorizedPlayers.SetEquals(new ulong[] { 990, 992 })) problems.Add("no team chosen: the builder's mate is not on the cupboard");
                r.Member.Remove(992);
                info.Team.Remove(992);
                var ext2Root = ext2.GetBuilding().buildingBlocks.ToList();
                ext2.Kill();
                foreach (var x in ext2Root) x.Kill();
                var extRoot = ext.GetBuilding().buildingBlocks.ToList();
                ext.Kill();
                foreach (var x in extRoot) x.Kill();
                Scan(r);
                var door = Put("assets/prefabs/building/door.hinged/door.hinged.wood.prefab", feet[1] + Vector3.up * 0.2f, 990, main);
                var bag = Put(Placed("sleepingbag"), feet[3] + Vector3.up * 0.1f, 990, main) as SleepingBag;
                if (bag != null) bag.deployerUserID = bots[1].userID;

                var station = Put(Placed("computerstation"), feet[2] + Vector3.up * 0.1f, 990, main) as ComputerStation;
                bots[0].inventory.GiveItem(ItemManager.CreateByName("wood", 10));
                if (!Begin(r)) { problems.Add("does not start: " + Missing(r)); yield break; }
                if (bots[0].inventory.GetAmount(ItemManager.FindItemDefinition("wood").itemid) > 0) problems.Add("the inventory was not emptied");
                for (int i = 0; i < 2; i++)
                {
                    float near = Flat(bots[i].transform.position, r.Main(i).Center);
                    if (near > 35f) problems.Add(Names[i] + " start " + Mathf.RoundToInt(near) + " m away from their base; bases " + string.Join(", ", r.Bases.Select(x => x.Team + ":" + x.Parts + (x.Stands ? "" : " dead") + " at " + Flat(x.Center, at).ToString("0"))) + "; far " + string.Join(", ", On<DecayEntity>(r).Where(e => Flat(e.transform.position, r.Main(i).Center) < 45f && SideOf(r, e) == i).Select(e => e.ShortPrefabName + " " + Flat(e.transform.position, r.Main(i).Center).ToString("0")).Distinct()));
                }
                var doorLock = door?.GetSlot(BaseEntity.Slot.Lock) as CodeLock;
                if (doorLock == null || !doorLock.whitelistPlayers.Contains(bots[1].userID) || doorLock.code != r.Codes[1] || !doorLock.IsLocked()) problems.Add("the door got no locked code lock for the Defenders");
                if (bag == null || Flat(bots[1].transform.position, bag.transform.position) > 3f) problems.Add("the Defender does not start at his own bag (" + (bag == null ? "no bag" : Flat(bots[1].transform.position, bag.transform.position).ToString("0") + " m") + ")");
                if (!RaidHasBag(TestRoom, bots[1]) || RaidHasBag(TestRoom, bots[0])) problems.Add("bed choice after death: wrong who has a bed");
                if (RaidDamage(TestRoom, main, new HitInfo(bots[0], main, Rust.DamageType.Explosion, 10f)) == null) problems.Add("damage during the countdown");
                for (float end = Now + 10f; Now < end && r.Frozen;) yield return null;
                if (r.Frozen) problems.Add("the countdown does not end");
                var socket = station?.children.OfType<IOEntity>().FirstOrDefault();
                if (socket == null || !socket.IsPowered()) problems.Add("the computer station has no power");
                if (station == null || turret == null || string.IsNullOrEmpty(turret.GetIdentifier()) || !station.controlBookmarks.Contains(turret.GetIdentifier())) problems.Add("the computer station does not know the turret of its team");

                // the salvo, without letting it land
                var middle = Vector3.zero;
                foreach (var f in feet) middle += f / feet.Count;
                if (Flat(middle, r.Main(1).Center) > 0.5f) problems.Add("the MLRS aims " + Flat(middle, r.Main(1).Center).ToString("0.0") + " m beside the footprint");
                Salvo(bots[1]);
                if (r.Fired[1] != 0) problems.Add("the Defenders have an MLRS");
                Salvo(bots[0]);
                var seen = new HashSet<ulong>();
                for (float end = Now + SalvoRockets * RocketGap + 2f; Now < end;)
                {
                    foreach (var rocket in MLRSRocket.serverList.Where(x => x != null && !x.IsDestroyed && x.creatorEntity == bots[0]).ToList())
                    {
                        seen.Add(rocket.net.ID.Value);
                        // where it would come down: same steps as the game
                        var flight = rocket.GetComponent<ServerProjectile>();
                        var pos = rocket.transform.position;
                        var speed = flight.CurrentVelocity;
                        for (int i = 0; i < 5000 && pos.y > middle.y; i++) { speed += Physics.gravity * flight.gravityModifier * Time.fixedDeltaTime; pos += speed * Time.fixedDeltaTime; }
                        if (Flat(pos, middle) > 40f) problems.Add("a rocket would land " + Mathf.RoundToInt(Flat(pos, middle)) + " m away");
                        rocket.Kill();
                    }
                    yield return null;
                }
                int used;
                r.Used[0].TryGetValue("ammo.rocket.mlrs", out used);
                if (seen.Count != SalvoRockets || used != SalvoRockets) problems.Add("MLRS: " + seen.Count + " rockets flew, " + used + " counted");
                Salvo(bots[0]);
                if (r.Fired[0] != 1) problems.Add("no pause between two salvos");
                if (!(Sulfur(ItemManager.FindItemDefinition("explosive.timed")) > 1000f)) problems.Add("no sulfur value for C4");

                // a cupboard put down during the raid is the whole team's
                r.Member[992] = 0;
                var late = TestBase(at + Vector3.left * 30f + Vector3.forward * 20f, 1, 990, new List<Vector3>());
                OnEntitySpawned(late);
                yield return null;
                yield return null;
                if (!late.authorizedPlayers.SetEquals(new ulong[] { 990, 992 }) || main.authorizedPlayers.Contains(990)) problems.Add("a cupboard of the raid knows " + string.Join(",", late.authorizedPlayers) + ", the enemy's " + string.Join(",", main.authorizedPlayers));
                r.Member.Remove(992);

                // rules and numbers
                if (RaidDamage(TestRoom, bots[1], new HitInfo(bots[0], bots[1], Rust.DamageType.Bullet, 10f)) != null) problems.Add("the enemy cannot be hurt");
                info.Team[991] = r.Member[991] = 0;
                if (RaidDamage(TestRoom, bots[1], new HitInfo(bots[0], bots[1], Rust.DamageType.Bullet, 10f)) == null) problems.Add("a mate can be shot");
                info.Team[991] = r.Member[991] = 1;
                // the cupboard says whose bed it is, not who placed it; the last cupboard of a team cannot be given away
                bag.deployerUserID = 990;
                r.Beds.Clear();
                if (!BedsOf(r, 1).Contains(bag) || BedsOf(r, 0).Contains(bag)) problems.Add("beds: the placer counts instead of the cupboard");
                bag.deployerUserID = 991;
                SetSide(r, bots[0], r.Bases.First(x => x.Tc == fob), 1);
                if (r.Bases.First(x => x.Tc == fob).Team != 0) problems.Add("a team lost its last cupboard by hand");

                // beds: both players of a team at both beds, each with an own cooldown, the bed next to it stays free
                var bag2 = Put(Placed("bed"), feet[3] + new Vector3(0.6f, 0.1f, 0.6f), 991, main) as SleepingBag;
                bag2.deployerUserID = 991;
                var stood = bots.Select(b => b.transform.position).ToList();
                string why = null;
                System.Func<int, SleepingBag, bool> spawn = (bot, bed) =>
                {
                    var areas = StaticRespawnArea.staticRespawnAreas.ToList();      // the map's own spawns look for the player in the list of connected ones: a bot is not there
                    StaticRespawnArea.staticRespawnAreas.Clear();
                    try { return SleepingBag.TrySpawnPlayer(bots[bot], bed.net.ID, out why); }
                    finally { foreach (var area in areas) StaticRespawnArea.staticRespawnAreas.Add(area); }
                };
                // not Die(): the game deletes a dead player without a connection
                System.Func<int, SleepingBag, bool> use = (bot, bed) => { bots[bot].lifestate = BaseCombatEntity.LifeState.Dead; RaidHasBag(TestRoom, bots[bot]); return spawn(bot, bed); };
                System.Func<int, int> offered = bot => { var list = new List<ProtoBuf.RespawnInformation.SpawnOptions>(); RaidHasBag(TestRoom, bots[bot]); BasePlayer.GetRespawnOptionsForPlayer(list, bots[bot].userID, false); return list.Count; };
                if (use(0, bag)) problems.Add("beds: an enemy spawns in it");
                info.Team[990] = r.Member[990] = 1;
                if (offered(0) != 2) problems.Add("beds: the mate is offered " + offered(0) + " instead of 2");
                if (!spawn(0, bag)) problems.Add("beds: the mate cannot use a bed: " + why + ", state " + bag.GetRespawnState(990) + ", valid " + bag.ValidForPlayer(990, false));
                if (Flat(bots[0].transform.position, bag.transform.position) > 2f) problems.Add("beds: spawned " + Flat(bots[0].transform.position, bag.transform.position) + " m away");
                yield return null;
                yield return null;
                if (SleepingBag.GetSleepingBagCount(990) != 0) problems.Add("beds: foreign beds count for the limit");
                if (!(bag.GetUnlockSeconds(990) > 60f) || bag2.GetUnlockSeconds(990) > 0f || bag.GetUnlockSeconds(991) > 0f) problems.Add("beds: cooldown " + bag.GetUnlockSeconds(990) + ", bed beside it " + bag2.GetUnlockSeconds(990) + ", for the mate " + bag.GetUnlockSeconds(991));
                if (use(0, bag)) problems.Add("beds: used again during the cooldown");
                if (!spawn(0, bag2)) problems.Add("beds: the bed beside it is blocked: " + why);
                yield return null;
                yield return null;
                if (!use(1, bag)) problems.Add("beds: the mate has to wait too");
                yield return null;
                yield return null;
                r.BedCd = false;
                ResetBeds(r);
                for (int i = 0; i < 2; i++)
                {
                    if (!use(0, bag)) problems.Add("beds: cooldown although it is off");
                    yield return null;
                    yield return null;
                }
                bots[0].lifestate = BaseCombatEntity.LifeState.Dead;
                RaidHasBag(TestRoom, bots[0]);
                bag2.Kill();
                if (offered(0) != 1) problems.Add("beds: a destroyed bed is still offered");
                spawn(0, bag);
                yield return null;
                yield return null;
                info.Team[990] = r.Member[990] = 0;
                for (int i = 0; i < 2; i++) { bots[i].Teleport(stood[i]); bots[i].inventory.Strip(); }

                RaidDeath(TestRoom, bots[1], bots[0]);
                if (r.Rows[990].Kills != 1 || r.Rows[991].Deaths != 1) problems.Add("kill not counted");
                var hit = new HitInfo(bots[0], main, Rust.DamageType.Explosion, 50f);
                if (RaidDamage(TestRoom, main, hit) != null) problems.Add("the cupboard cannot be hurt");
                main.health -= 20f;
                yield return null;
                yield return null;
                if (Mathf.Abs(r.Rows[990].Damage - 20f) > 1f) problems.Add("damage counted: " + r.Rows[990].Damage + " instead of 20");

                main.Die(hit);
                for (float end = Now + 3f; Now < end && r.Phase == "raid";) yield return null;
                if (r.Phase != "over" || r.Winner != 0) problems.Add("the dead main cupboard does not decide the raid: " + r.Phase + ", winner " + r.Winner);
                if (RaidDamage(TestRoom, fob, new HitInfo(bots[1], fob, Rust.DamageType.Explosion, 10f)) != null) problems.Add("after the raid nothing breaks any more");
                int dead;
                r.Destroyed[0].TryGetValue("Tool cupboard", out dead);
                if (dead != 1) problems.Add("destroyed cupboards: " + dead);

                RaidClose(TestRoom);
                yield return new WaitForSeconds(4f);
                int rest = NewOn(r).Count;
                if (rest > 0) problems.Add(rest + " things stay on the plot");
                done = true;
            }
            finally
            {
                if (r != null && _rooms.ContainsKey(TestRoom)) RaidClose(TestRoom);
                foreach (var bot in bots) { _bots.Remove(bot.userID); if (!bot.IsDestroyed) bot.Kill(); }
                _fake.Remove(TestRoom);
                if (!done && problems.Count == 0) problems.Add("stopped by an exception, see the log");
                Puts("raid.test at " + at + ": " + (problems.Count == 0 ? "PASS" : problems.Count + " problems\n  " + string.Join("\n  ", problems)));
            }
        }
    }
}
