// Requires: UiKit
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Lobby", "Alex", "2.1.0")]
    [Description("Arena lobby: players create rooms, the owner picks mode, arena and kit; build rooms on flat plots")]
    public class Lobby : RustPlugin
    {
        [PluginReference] private Plugin AdminChatCommands, BaseManager, PlotTools, LobbyWorld, ReactionTrainer, RaidSim, Loadout, SkyControl, BuildKeys;

        // ---------- knobs ----------

        private const float RespawnDelay = 2f;
        private const float RoundPause = 2.5f;
        private const int MatchCountdown = 3;
        private const float LoadPatience = 12f;     // a match waits this long for somebody who is still loading
        private const float WallLife = 90f;         // seconds a placed wall stays in modes without rounds
        private const float ZoneSlack = 15f;        // metres past an arena's radius before a player is put back
        private const float PlotHalf = 80f;
        private const float FightGap = 60f;         // nobody builds closer to an arena or a raid
        private const float PlotEdge = 3f;          // a part of the plot may stand this far over its edge, as in BaseManager
        private const float AdminReach = 130f;      // farther from his island (without one: the nearest) an admin builds on the map, not on a base
        private const float StationReach = 60f, StationSide = 25f;      // the boat station in the water behind the east edge (LobbyWorld puts it there)
        private const float LobbyRadius = 73f;      // half a map grid (146 m) from the lobby spawn, measured flat
        private const float FenceWidth = 10f;       // walking into this ring outside LobbyRadius = back to spawn; beyond it you are free
        // Rating of one round: an even win gives 12, an even loss takes 8. The smallest win is more than the biggest loss, so nobody sinks by playing.
        private const int WinK = 24, LossK = 16, MinWin = 10, MaxWin = 20, MinLoss = 3, MaxLoss = 8;
        private const string HudUi = "Lobby.Hud", VersusUi = "Lobby.Versus", FoesUi = "Lobby.Foes", CountUi = "Lobby.Count", ToolsUi = "Lobby.Tools";

        // ---------- kits ----------

        private class Weapon
        {
            public string Key, Name, Item, Ammo;
            public int AmmoAmount;
            public string Mods, Armor;      // the armour people wear with it
            public bool Extra;              // Extra: in the matchmaking pools only, the weapon grid of a room has no place left
        }

        // attachments are rolled: "|" separates what can come, listed more often = more likely, an empty one = nothing on it.
        // Muzzle slot left empty: silencer, boost and brake change damage or recoil, that is a matter of taste
        private const string Laser = "weapon.mod.lasersight", Holo = "weapon.mod.holosight", Simple = "weapon.mod.simplesight", Overdrive = "weapon.mod.gascompressionovedrive",
            Full = Holo + " " + Laser + " weapon.mod.extendedmags|" + Simple + " " + Laser + " weapon.mod.extendedmags|" + Holo + " weapon.mod.extendedmags|" + Simple + " " + Laser + "|" + Holo + " " + Laser,
            Sight = Holo + " " + Laser + "|" + Simple + " " + Laser + "|" + Laser,
            Plain = "|||" + Overdrive + "|" + Overdrive + "|" + Holo,      // Thompson and SAR: mostly iron sights
            Bare = "|||" + Overdrive;                                     // small guns; nothing fits on the MP5 besides sights

        private static readonly Weapon[] Weapons =
        {
            W("ak", "AK", "rifle.ak", "ammo.rifle", 128, Full, "metal"), W("lr", "LR-300", "rifle.lr300", "ammo.rifle", 128, Full, "metal"),
            W("m39", "M39", "rifle.m39", "ammo.rifle", 128, Full, "metal"), W("sar", "SAR", "rifle.semiauto", "ammo.rifle", 128, Plain, "roadsign"),
            W("bolt", "Bolt", "rifle.bolt", "ammo.rifle", 64, Scoped, "metal"), W("l96", "L96", "rifle.l96", "ammo.rifle", 64, Scoped + " weapon.mod.extendedmags", "metal"),
            W("m249", "M249", "lmg.m249", "ammo.rifle", 256, Sight, "metal"), W("hmlmg", "HMLMG", "hmlmg", "ammo.rifle", 256, Sight, "metal"),
            W("mp5", "MP5", "smg.mp5", "ammo.pistol", 128, "", "metal"), W("thompson", "Thompson", "smg.thompson", "ammo.pistol", 128, Plain, "roadsign"),
            W("csmg", "Custom SMG", "smg.2", "ammo.pistol", 128, Bare, "roadsign"), W("python", "Python", "pistol.python", "ammo.pistol", 64, Sight, "roadsign"),
            W("revolver", "Revolver", "pistol.revolver", "ammo.pistol", 64, "", "wood"), W("p2", "Semi pistol", "pistol.semiauto", "ammo.pistol", 128, Bare, "roadsign"),
            W("m92", "M92", "pistol.m92", "ammo.pistol", 128, Bare, "roadsign"), W("pump", "Pump", "shotgun.pump", "ammo.shotgun", 64, Sight, "roadsign"),
            W("spas", "Spas-12", "shotgun.spas12", "ammo.shotgun", 64, Sight, "metal"), W("db", "Double barrel", "shotgun.double", "ammo.shotgun", 64, Laser, "roadsign"),
            W("crossbow", "Crossbow", "crossbow", "arrow.wooden", 64, "weapon.mod.simplesight", "wood"), W("bow", "Bow", "bow.hunting", "arrow.wooden", 64, "", "wood"),
            W("sks", "SKS", "rifle.sks", "ammo.rifle", 128, Full, "metal"), W("m16", "M16A2", "m16a2", "ammo.rifle", 128, Full, "metal"),
            W("uzi", "Uzi", "smg.uzi", "ammo.pistol", 128, Bare, "roadsign"), W("p17", "Prototype 17", "pistol.prototype17", "ammo.pistol", 128, "", "roadsign"),
            W("hc", "HC revolver", "revolver.hc", "ammo.pistol", 64, Sight, "roadsign"), W("m4", "M4 Shotgun", "shotgun.m4", "ammo.shotgun", 64, Full, "metal"),
            W("compound", "Compound", "bow.compound", "arrow.wooden", 64, "", "wood"),
            W("nailgun", "Nailgun", "pistol.nailgun", "ammo.nailgun.nails", 128, "", "wood", true), W("waterpipe", "Waterpipe", "shotgun.waterpipe", "ammo.handmade.shell", 64, Laser, "wood", true),
        };

        private const string Shield = "metal.shield";

        private static readonly Weapon[] RoomWeapons = Weapons.Where(w => !w.Extra).ToArray();

        private static Weapon W(string key, string name, string item, string ammo, int amount, string mods, string armor, bool extra = false) =>
            new Weapon { Key = key, Name = name, Item = item, Ammo = ammo, AmmoAmount = amount, Mods = mods, Armor = armor, Extra = extra };

        // "a+b" wears what the better one of the two needs
        private static string ArmorFor(string key) =>
            Armors.Last(a => a.Key == "none" || key.Split('+').Any(k => Weapons.Any(w => w.Key == k && w.Armor == a.Key))).Key;

        private static readonly string[] GungameOrder =
        {
            "revolver", "p2", "python", "m92", "csmg", "mp5", "thompson", "pump", "spas", "sar", "m39", "lr", "ak", "m249", "bolt", "l96", "knife"
        };

        // Supplies follow the gear: bandages and one lucky syringe on the first day, a full set of meds with metal armour.
        // Supplies and Walls are "item amount" pairs, the most important first: one stack of each goes into the belt
        private class Armor { public string Key, Name, Supplies, Walls = ""; public string[] Items; }

        private static readonly Armor[] Armors =
        {
            new Armor { Key = "none", Name = "None", Items = new[] { "hoodie", "pants", "shoes.boots" }, Supplies = "bandage 4 syringe.medical 1" },
            new Armor { Key = "wood", Name = "Wood", Items = new[] { "wood.armor.helmet", "wood.armor.jacket", "wood.armor.pants", "hoodie", "pants", "shoes.boots" },
                Supplies = "bandage 5 syringe.medical 1", Walls = "barricade.wood.cover 2" },
            new Armor { Key = "roadsign", Name = "Roadsign", Items = new[] { "coffeecan.helmet", "roadsign.jacket", "roadsign.kilt", "roadsign.gloves", "hoodie", "pants", "shoes.boots" },
                Supplies = "syringe.medical 4 bandage 4", Walls = "wall.external.high 2 barricade.wood.cover 3" },
            new Armor { Key = "metal", Name = "Metal", Items = new[] { "metal.facemask", "metal.plate.torso", "roadsign.kilt", "tactical.gloves", "hoodie", "pants", "shoes.boots" },
                Supplies = "syringe.medical 8 largemedkit 2", Walls = "wall.external.high 5 barricade.wood.cover 3" },
        };

        private class Choice { public string Key, Name; }

        // "armor" keeps the helmet that belongs to the armour
        private static readonly Choice[] Helmets =
        {
            new Choice { Key = "armor", Name = "Armor" }, new Choice { Key = "", Name = "None" }, new Choice { Key = "coffeecan.helmet", Name = "Coffee can" },
            new Choice { Key = "metal.facemask", Name = "Facemask" }, new Choice { Key = "heavy.plate.helmet", Name = "Heavy plate" },
        };

        private static readonly Choice[] AmmoKinds =
        {
            new Choice { Key = "normal", Name = "Normal" }, new Choice { Key = "fire", Name = "Fire" }, new Choice { Key = "hv", Name = "HV" }, new Choice { Key = "explosive", Name = "Explosive" },
        };

        private static Choice Next(Choice[] list, string key) => list[(System.Array.FindIndex(list, c => c.Key == key) + 1) % list.Length];

        // guns without a fitting kind keep their normal ammo
        private static string AmmoFor(string normal, string kind)
        {
            switch (normal + " " + kind)
            {
                case "ammo.rifle fire": return "ammo.rifle.incendiary";
                case "ammo.rifle hv": return "ammo.rifle.hv";
                case "ammo.rifle explosive": return "ammo.rifle.explosive";
                case "ammo.pistol fire": return "ammo.pistol.fire";
                case "ammo.pistol hv": return "ammo.pistol.hv";
                case "ammo.shotgun fire": return "ammo.shotgun.fire";
                case "arrow.wooden fire": return "arrow.fire";
                case "arrow.wooden hv": return "arrow.hv";
            }
            return normal;
        }

        private static bool IsHelmet(string item) => item.Contains("helmet") || item == "metal.facemask";

        // what a player spawns with; a room has one per team, and the owner can give single players their own
        private class Kit
        {
            public readonly List<string> Guns = new List<string> { "ak" };   // several: a random one at every spawn
            public string Armor = "auto", Helmet = "armor", Ammo = "normal";  // auto: what people wear with the gun
            public bool Mods = true;
            public int Syringes = -1, Bandages = -1;                          // -1: what belongs to the armour

            public Kit Copy()
            {
                var k = new Kit { Armor = Armor, Helmet = Helmet, Ammo = Ammo, Mods = Mods, Syringes = Syringes, Bandages = Bandages };
                k.Guns.Clear();
                k.Guns.AddRange(Guns);
                return k;
            }
        }

        // ---------- modes ----------

        private class Mode
        {
            public string Key, Name, Desc;
            public bool Pvp, Duel, Teams;
            public int Max, Limit;
        }

        private static readonly Mode[] Modes =
        {
            new Mode { Key = "ffa", Name = "Free For All", Desc = "Everyone for themselves, first to the kill limit wins", Pvp = true, Max = 12, Limit = 20 },
            new Mode { Key = "tdm", Name = "Team Deathmatch", Desc = "Red against blue, team kills count", Pvp = true, Teams = true, Max = 12, Limit = 30 },
            new Mode { Key = "duel", Name = "1v1", Desc = "Two players, rounds up to the limit", Pvp = true, Duel = true, Max = 2, Limit = 5 },
            new Mode { Key = "ranked", Name = "Ranked 1v1", Desc = "1v1 with ELO rating on the leaderboard", Pvp = true, Duel = true, Max = 2, Limit = 5 },
            new Mode { Key = "facecheck", Name = "Facecheck", Desc = "1v1 in a tiny box: fights at arm's length", Pvp = true, Duel = true, Max = 2, Limit = 7 },
            new Mode { Key = "gungame", Name = "Gungame", Desc = "Every kill gives the next weapon, the knife wins", Pvp = true, Max = 10, Limit = 0 },
            new Mode { Key = "build", Name = "Build", Desc = "Creative building on flat ground, no damage", Max = 8, Limit = 0 },
            new Mode { Key = "raid", Name = "Raid", Desc = "Two teams, two bases: prepare, then raid", Teams = true, Max = 16, Limit = 0 },
        };

        private static bool Raids(Room room) => room.ModeKey == "raid";

        // free building, flying and items: build rooms, and raid rooms while they prepare
        private static bool Builds(Room room) => room.ModeKey == "build" || Raids(room) && room.Phase == "prep";

        private static Mode ModeOf(string key) => Modes.FirstOrDefault(m => m.Key == key) ?? Modes[0];

        // ---------- arenas and plots ----------

        private class Spot { public Vector3 Pos; public float Yaw; }

        private class Arena
        {
            public string Key, Name, Category, Group;
            public Vector3 Center;
            public float Radius;
            public bool Pair, Build, Lazy, Looked;
            public bool Station;            // water behind the east edge: LobbyWorld puts a boat station there
            public bool NoWalls;            // too close to a monument: game and client refuse every wall there, so no matchmaking
            public int Open;                // pairs of team starts that still see each other
            public MonumentInfo Monument;
            public List<Spot> Spawns = new List<Spot>(), A = new List<Spot>(), B = new List<Spot>();
            public List<Spot>[] Starts;     // team starts side by side, the first one is the duel start of that side
            public Spot[] Duel;             // the two starts of a 1v1: no view of each other, the farthest of those
        }

        private readonly List<Arena> _arenas = new List<Arena>();
        private Arena[] _plots = new Arena[0];      // the build islands among them
        private Spot _lobbySpawn;

        // file shapes written by LobbyWorld and MapForge
        private class WorldFile { public List<WorldArena> Arenas; public float[] LobbySpawn; }
        private class WorldArena { public string Key, Name, Category, Group; public float X, Y, Z, Radius; public bool Pair; public List<float[]> Spawns, SpawnsA, SpawnsB; }
        private class PlotFile { public string Map; public List<PlotEntry> Plots; }
        private class PlotEntry { public string Key, Name, Kind; public float X, Y, Z; }

        // ---------- rooms ----------

        private class Room
        {
            public int Id;
            public ulong Owner;
            public string ModeKey = "ffa", ArenaKey;
            public readonly Kit[] Kits = { new Kit(), new Kit() };                             // red (and every mode without teams), blue
            public readonly Dictionary<ulong, Kit> Own = new Dictionary<ulong, Kit>();          // players with their own kit
            // the same gun for everybody
            public string WeaponKey
            {
                get { return Kits[0].Guns[0]; }
                set { foreach (var k in Kits) { k.Guns.Clear(); k.Guns.Add(value); k.Armor = "auto"; } }
            }
            public int Max = 12, Limit = 20;
            public readonly List<ulong> Players = new List<ulong>();
            public readonly Dictionary<ulong, int> Kills = new Dictionary<ulong, int>(), Deaths = new Dictionary<ulong, int>();
            public readonly Dictionary<ulong, int> Team = new Dictionary<ulong, int>(), Level = new Dictionary<ulong, int>();
            public int ScoreA, ScoreB;
            public bool Paused, Over, Fresh;      // Fresh: a round starts right now, everybody goes to the start positions
            public Playlist Match;                // set = made by matchmaking: nobody owns it, nobody joins, one round and everybody goes on to the next
            public readonly HashSet<ulong> Out = new HashSet<ulong>();      // died in this round
            public readonly Dictionary<ulong, int[]> Seats = new Dictionary<ulong, int[]>();     // a match: side and rating of everybody who started, also of who left
            public readonly Dictionary<ulong, Spot> Spots = new Dictionary<ulong, Spot>();       // a match: where everybody starts
            public readonly Dictionary<ulong, int> Left = new Dictionary<ulong, int>();          // health everybody had when the round ended
            public readonly Dictionary<string, string> Rolled = new Dictionary<string, string>();   // weapon -> attachments of this round
            public string Phase = "prep", Code = "";                                              // raid: prep, raid or over; a code = private
            public readonly List<BaseEntity> Placed = new List<BaseEntity>();                    // walls the players put up
            public Mode Mode => ModeOf(ModeKey);
        }

        private readonly List<Room> _rooms = new List<Room>();   // room n is at n - 1; without players it does not exist for anyone

        // a new room with default settings, under the lowest number nobody uses
        private Room NewRoom()
        {
            int i = _rooms.FindIndex(r => r.Players.Count == 0);
            if (i < 0) { i = _rooms.Count; _rooms.Add(null); }
            return _rooms[i] = new Room { Id = i + 1 };
        }

        private void JoinNumber(BasePlayer player, int n)
        {
            if (n < 1 || n > _rooms.Count || _rooms[n - 1].Players.Count == 0 || _rooms[n - 1].Match != null) Refuse(player, "There is no room " + n + ".");
            else if (_rooms[n - 1].Code != "" && !_rooms[n - 1].Players.Contains(player.userID)) Refuse(player, "Room " + n + " is private, you need its code.");
            else JoinRoom(player, _rooms[n - 1]);
        }
        private readonly Dictionary<ulong, Room> _roomOf = new Dictionary<ulong, Room>();

        private static int TeamOf(Room room, ulong id)
        {
            int team;
            return room.Mode.Teams && room.Team.TryGetValue(id, out team) ? team : 0;
        }

        private static Kit KitOf(Room room, ulong id)
        {
            Kit own;
            return room.Own.TryGetValue(id, out own) ? own : room.Kits[TeamOf(room, id)];
        }

        // which kit the owner edits in the room window: "0" red or everyone, "1" blue, or a player id
        private readonly Dictionary<ulong, string> _editing = new Dictionary<ulong, string>();

        private string EditTarget(BasePlayer player, Room room)
        {
            string t;
            ulong id;
            if (!_editing.TryGetValue(player.userID, out t)) return "0";
            if (t == "1") return room.Mode.Teams ? "1" : "0";
            return ulong.TryParse(t, out id) && room.Own.ContainsKey(id) ? t : "0";
        }

        private static Kit KitAt(Room room, string target) => target == "0" ? room.Kits[0] : target == "1" ? room.Kits[1] : room.Own[ulong.Parse(target)];

        // ---------- matchmaking ----------

        private class Playlist { public string Key, Name, Desc, Icon, Item; public string[] Pool; public bool SoloOnly; }

        // one main weapon each; only the bolt action rifles come with a second one for close range ("a+b", the first one in hand)
        private static readonly string[] Primitive = { "crossbow", "bow", "compound", "nailgun", "waterpipe", "revolver" };
        // workbench level 2; listed twice = drawn twice as often. "shield" is worn, the gun stays the only weapon
        private static readonly string[] Tier2 = { "thompson", "thompson", "sar", "sar", "csmg", "pump", "python", "p2", "uzi+shield", "p2+shield", "python+shield", "hc+shield" };
        private static readonly string[] Tier3 = { "ak", "lr", "m16", "m39", "sks", "m249", "hmlmg", "mp5", "spas", "m4", "bolt+mp5", "l96+ak" };
        private static readonly string[] Close = { "ak", "lr", "mp5", "thompson", "csmg", "python", "p2", "pump", "spas", "m4", "db" };

        private static readonly Playlist[] Playlists =
        {
            new Playlist { Key = "any", Name = "Any weapon", Desc = "One random kit out of everything", Icon = "dices", Item = "rifle.lr300", Pool = Primitive.Concat(Tier2).Concat(Tier2).Concat(Tier3).ToArray() },
            new Playlist { Key = "ak", Name = "AK only", Desc = "Assault rifle and full metal", Icon = "crosshair", Item = "rifle.ak", Pool = new[] { "ak" } },
            new Playlist { Key = "t3", Name = "Tier 3", Desc = "Guns from workbench level 3", Icon = "crown", Item = "rifle.bolt", Pool = Tier3 },
            new Playlist { Key = "t2", Name = "Tier 2", Desc = "Guns from workbench level 2", Icon = "target", Item = "smg.thompson", Pool = Tier2 },
            new Playlist { Key = "prim", Name = "Primitive", Desc = "Crossbow, bow, nailgun, revolver", Icon = "leaf", Item = "bow.hunting", Pool = Primitive },
            new Playlist { Key = "facecheck", Name = "Facecheck", Desc = "Tiny box, shortest fights", Icon = "shield", Item = "shotgun.pump", Pool = Close, SoloOnly = true },
        };

        private class Ticket { public ulong Id; public Playlist List; public int Size; public float Since = Time.realtimeSinceStartup; }      // Size = players per team

        private readonly List<Ticket> _queue = new List<Ticket>();          // longest waiting first
        private readonly Dictionary<ulong, int> _teamSize = new Dictionary<ulong, int>();

        private readonly Dictionary<ulong, int[]> _run = new Dictionary<ulong, int[]>();        // won and lost rounds since the search began
        private readonly Dictionary<ulong, BasePlayer> _bots = new Dictionary<ulong, BasePlayer>();   // filled by the self-check only

        private BasePlayer Find(ulong id) { BasePlayer bot; return _bots.TryGetValue(id, out bot) ? bot : BasePlayer.FindByID(id); }

        // whoever comes out of a round may still lie dead there, the next one stands them up
        private bool Ready(BasePlayer p)
        {
            Room room;
            return p != null && (_bots.ContainsKey(p.userID) || (p.IsConnected && (!p.IsSleeping() || (_roomOf.TryGetValue(p.userID, out room) && room.Match != null))));
        }

        private Ticket TicketOf(BasePlayer player) => _queue.FirstOrDefault(t => t.Id == player.userID);

        private void Enqueue(BasePlayer player, string key)
        {
            var list = Playlists.FirstOrDefault(p => p.Key == key);
            int size;
            if (list == null) return;
            if (!_teamSize.TryGetValue(player.userID, out size) || list.SoloOnly) size = 1;
            Room room;
            if (_roomOf.TryGetValue(player.userID, out room) && room.Match != null) { Refuse(player, "You are in a match already."); return; }
            var old = TicketOf(player);
            _queue.RemoveAll(t => t.Id == player.userID);
            _run.Remove(player.userID);
            if (old == null || old.List != list || old.Size != size) _queue.Add(new Ticket { Id = player.userID, List = list, Size = size });   // the same card again = stop searching
            MakeMatches();
            if (!_roomOf.TryGetValue(player.userID, out room) || room.Match == null) ShowHud(player);
            RefreshPages();
        }

        private void MakeMatches()
        {
            foreach (var group in _queue.GroupBy(t => new { t.List, t.Size }).ToList())
            {
                var waiting = group.Where(t => Ready(Find(t.Id))).ToList();
                int need = group.Key.Size * 2;
                while (waiting.Count >= need)
                {
                    // in the order of the queue: the winners of the last round stand in front, then whoever waits longest
                    var drawn = waiting.Take(need).ToList();
                    if (!StartMatch(group.Key.List, group.Key.Size, drawn.Select(t => Find(t.Id)).ToList())) break;       // no arena free: keep waiting
                    waiting.RemoveAll(drawn.Contains);
                }
            }
        }

        private bool StartMatch(Playlist list, int size, List<BasePlayer> players)
        {
            var mode = ModeOf(size > 1 ? "tdm" : list.Key == "facecheck" ? "facecheck" : "ranked");
            var free = _arenas.Where(a => !a.Lazy && !a.NoWalls && Fits(mode, a) && ClaimOf(a) == null).ToList();
            if (free.Count == 0) return false;
            if (mode.Duel && free.Any(a => a.Pair)) free.RemoveAll(a => !a.Pair);     // the big arenas are the only ones for teams
            players = players.OrderBy(p => p.currentTeam).ToList();                    // who is in a Rust team stays together
            Room before;
            var played = players.Select(p => _roomOf.TryGetValue(p.userID, out before) ? before.WeaponKey : null).ToList();
            var pool = list.Pool.Where(k => !played.Contains(k)).ToArray();
            if (pool.Length == 0) pool = list.Pool;
            foreach (var p in players)
            {
                _queue.RemoveAll(t => t.Id == p.userID);
                LeaveRoom(p, false);
                SetSolo(p, false);
            }
            var room = NewRoom();
            room.Match = list;
            room.ModeKey = mode.Key;
            room.Max = players.Count;
            room.WeaponKey = pool[UnityEngine.Random.Range(0, pool.Length)];      // one kit for everybody, never the last one again
            room.ArenaKey = free[UnityEngine.Random.Range(0, free.Count)].Key;
            room.Paused = true;
            for (int i = 0; i < players.Count; i++)
            {
                room.Players.Add(players[i].userID);
                _roomOf[players[i].userID] = room;
                room.Team[players[i].userID] = i / size;
                room.Seats[players[i].userID] = new[] { i / size, StatsOf(players[i]).Elo };
                SetBuffs(players[i], false);
                ClearLobbyKit(players[i]);
                UiKit.Close(players[i]);
            }
            var arena = ArenaOf(room);
            LookAround(arena);
            for (int side = 0; side < 2; side++)
            {
                var spots = size == 1 ? new List<Spot> { arena.Duel[side] } : arena.Starts[side];
                for (int i = 0; i < size; i++) room.Spots[players[side * size + i].userID] = spots[i % spots.Count];
            }
            foreach (var p in players) PutIntoArena(p, room);
            RefreshHuds(room);
            WaitForAll(room);
            return true;
        }

        // the countdown begins when the last one has loaded; whoever was faster goes back to the start
        private void WaitForAll(Room room)
        {
            float since = Time.realtimeSinceStartup;
            Timer t = null;
            t = timer.Every(0.1f, () =>
            {
                if (room.Over || room.Players.Count == 0) { t.Destroy(); return; }
                var players = room.Players.Select(Find).Where(p => p != null).ToList();
                float waited = Time.realtimeSinceStartup - since;
                if (waited < LoadPatience && (waited < 0.3f || players.Any(p => p.IsConnected && (p.IsDead() || p.IsSleeping() || p.IsReceivingSnapshot)))) return;
                t.Destroy();
                if (players.Any(p => p.IsConnected)) Puts("match in " + ArenaOf(room)?.Name + ": everybody loaded after " + waited.ToString("0.0") + " s");
                Broadcast(room, "You all have the " + WeaponName(room.WeaponKey) + ".", "swords", UiKit.Pvp);
                Countdown(room);
            });
        }

        // 3, 2, 1 in the middle of the screen; until then everybody stays at the start and the last things load
        private void Countdown(Room room)
        {
            int step = 0;
            Timer t = null;
            t = timer.Every(0.25f, () =>
            {
                if (room.Over) { t.Destroy(); return; }       // leaving the room takes the number away
                var players = room.Players.Select(Find).Where(p => p != null && !p.IsDead()).ToList();
                int left = MatchCountdown - step / 4;
                if (step % 4 == 0) foreach (var p in players) ShowCount(p, left > 0 ? left.ToString() : "FIGHT");
                step++;
                if (left > 0)
                {
                    foreach (var p in players) if (Vector3.Distance(p.transform.position, room.Spots[p.userID].Pos) > 1.5f) p.Teleport(room.Spots[p.userID].Pos);
                    return;
                }
                t.Destroy();
                room.Paused = false;
                foreach (var p in players)
                {
                    KeepLayout(p);
                    string[] given;
                    if (_given.TryGetValue(p.userID, out given) && !BeltRoles(p).SequenceEqual(given)) KeepBelt(p);
                }
                foreach (var p in players) DrawTools(p, room);       // too late to change the loadout
                timer.Once(0.8f, () => { foreach (var p in players) if (p != null) UiKit.Hide(p, CountUi); });
            });
        }

        private static void ShowCount(BasePlayer player, string text) => UiKit.Panel(player, CountUi, "Hud", 0.5f, 0.68f, 0, 0, 132, 84, false, ui =>
            ui.Text(ui.Root, 0, 0, 132, 84, text, text.Length > 1 ? 30 : 52, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Display));

        // somebody died or left: the round is over when one side has nobody standing
        private void CheckRound(Room room, BasePlayer loser, BasePlayer killer)
        {
            if (room.Match == null || room.Over || room.Players.Count == 0) return;
            if (room.Paused)
            {
                // somebody left before the fight began: nobody wins, nobody loses, the others go on searching
                room.Over = true;
                foreach (var id in room.Players)
                {
                    var p = Find(id);
                    if (p == null || !p.IsConnected) continue;
                    UiKit.Hide(p, CountUi);
                    Reply(p, "Somebody left before the start, no ELO changed. Next match is coming.");
                }
                timer.Once(RoundPause, () => NextMatch(room, new List<ulong>()));
                return;
            }
            for (int side = 0; side < 2; side++)
            {
                if (room.Players.Any(id => room.Team[id] == side && !room.Out.Contains(id))) continue;
                var winners = room.Players.Where(id => room.Team[id] != side).ToList();
                var own = winners.Count == 0 ? null : Settle(winners, room.Seats.Where(x => x.Value[0] == side).Select(x => x.Key).ToList(), true);
                foreach (var id in room.Players)
                {
                    int[] run;
                    if (!_run.TryGetValue(id, out run)) _run[id] = run = new int[2];
                    run[winners.Contains(id) ? 0 : 1]++;
                }
                foreach (var id in room.Players)
                {
                    var p = Find(id);
                    if (p != null && p.IsConnected) Reply(p, own == null ? "Draw. Next match is coming." : (winners.Contains(id) ? "You won" : "You lost") + own[id] + ". Next match is coming.", "trophy", winners.Contains(id) ? UiKit.Success : UiKit.Pvp);
                }
                room.Over = room.Paused = true;
                KeepHealth(room);
                timer.Once(RoundPause, () => NextMatch(room, winners));
                return;
            }
        }

        // straight on: the winner stays and is first in the queue, the loser goes to its end. With three players
        // the winner so meets the two others in turn until somebody beats them
        private void NextMatch(Room room, List<ulong> winners)
        {
            int front = 0;
            foreach (var id in room.Players.OrderBy(id => winners.Contains(id) ? 0 : 1).ToList())
            {
                if (Find(id) == null || _queue.Any(t => t.Id == id)) continue;
                var ticket = new Ticket { Id = id, List = room.Match, Size = room.Max / 2 };
                if (winners.Contains(id)) _queue.Insert(front++, ticket); else _queue.Add(ticket);
            }
            MakeMatches();
            // no opponent yet: wait in the lobby, the search goes on
            foreach (var id in room.Players.ToList()) { var p = Find(id); if (p != null) LeaveRoom(p, true); }
            MakeMatches();
        }

        // ---------- stats ----------

        private class Stats { public string Name; public int Elo = 1000, Kills, Deaths, Wins, Losses, Hits, Heads; }   // Hits, Heads: bullets and arrows on other players

        private Dictionary<ulong, Stats> _stats = new Dictionary<ulong, Stats>();

        private Stats StatsOf(BasePlayer player)
        {
            var s = StatsOf(player.userID);
            s.Name = player.displayName;
            return s;
        }

        private Stats StatsOf(ulong id)
        {
            Stats s;
            if (!_stats.TryGetValue(id, out s)) _stats[id] = s = new Stats();
            return s;
        }

        private void SaveStats()
        {
            Interface.Oxide.DataFileSystem.WriteObject("Lobby_Stats", _stats);
            Interface.Oxide.DataFileSystem.WriteObject("Lobby_Layouts", _layouts);
            Interface.Oxide.DataFileSystem.WriteObject("Lobby_Belts", _belts);
        }

        // ---------- lifecycle ----------

        private void Init()
        {
            _stats = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, Stats>>("Lobby_Stats") ?? new Dictionary<ulong, Stats>();
            _layouts = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, Dictionary<string, List<Slot>>>>("Lobby_Layouts") ?? _layouts;
            _kits = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, List<KitItem>>>("Lobby_Kits") ?? _kits;
            _belts = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, Belt>>("Lobby_Belts") ?? _belts;
            _owners = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, ulong>>("Lobby_Plots") ?? _owners;
            _private = Interface.Oxide.DataFileSystem.ReadObject<HashSet<ulong>>("Lobby_PrivatePlots") ?? _private;
            _found = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, bool>>("Lobby_FoundPlots") ?? _found;
            _guests = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, HashSet<ulong>>>("Lobby_PlotGuests") ?? _guests;
            _raids = Interface.Oxide.DataFileSystem.ReadObject<HashSet<string>>("Lobby_RaidPlots") ?? _raids;
        }

        private void OnServerInitialized()
        {
            ConVar.Server.radiation = false;   // monument arenas would poison players without protection
            foreach (var c in new[] { "env.progresstime false", "env.time 11", "weather.rain 0", "weather.fog 0" }) ConsoleSystem.Run(ConsoleSystem.Option.Server, c);
            // After a teleport the game hands out the new surroundings once per second, about 100 objects at a time (made for walking).
            // Around the lobby are 2000, so platform and targets took many seconds to appear.
            ConVar.Server.entitybatchtime = 0.1f;
            ConVar.Server.entitybatchsize = 10000;
            UiKit.Navigation = Tabs;
            LoadArenas();
            foreach (var def in ItemManager.itemList)
            {
                var mod = def.GetComponent<ItemModDeployable>();
                if (mod?.entityPrefab != null && mod.entityPrefab.isValid) _deployed.Add(mod.entityPrefab.resourceID);
            }
            foreach (var loot in BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => (e is DroppedItem || e is DroppedItemContainer) && InLobby(e, LobbyRadius + FenceWidth)).ToList()) loot.Kill();
            foreach (var player in BasePlayer.activePlayerList) Welcome(player);
            foreach (var sleeper in BasePlayer.sleepingPlayerList.ToList()) RemoveBody(sleeper);
            // older saves: shopkeepers of the monuments stand in the lobby as if they had joined
            var strays = Strays();
            foreach (var npc in strays) npc.Kill();
            if (strays.Count > 0) Puts("Removed " + strays.Count + " shopkeepers from the lobby.");
            timer.Every(2f, ZoneTick);
            timer.Every(0.5f, LobbyFence);
            timer.Every(0.1f, () => { foreach (var p in BasePlayer.activePlayerList) Wall(p); });
            timer.Every(300f, SaveStats);
            timer.Every(60f, KeepBuilds);
            timer.Once(5f, SweepPlots);
            timer.Every(2f, MakeMatches);      // arenas that private rooms gave back
        }

        private List<BasePlayer> Strays() => BaseNetworkable.serverEntities.OfType<BasePlayer>().Where(p => p.IsNpc && InLobby(p)).ToList();

        private void OnLobbyWorldBuilt() => LoadArenas();

        private bool _unloading;

        private void OnServerShutdown()
        {
            _unloading = true;
            KeepBuilds();
        }

        private void Unload()
        {
            _unloading = true;          // every builder keeps the island, it stands as it is until he comes back
            foreach (var room in _rooms) { room.Over = true; ClearWalls(room); }      // a reload is nobody's defeat
            foreach (var player in BasePlayer.activePlayerList)
            {
                if (_roomOf.ContainsKey(player.userID)) LeaveRoom(player, true);   // the rooms end with the plugin, nobody stays behind in an arena
                SetAdmin(player, true);      // without this plugin there is no button to get it back
                SetBuffs(player, null);
                UiKit.Close(player);
                UiKit.Hide(player, HudUi);
                UiKit.Hide(player, VersusUi);
                UiKit.Hide(player, FoesUi);
                UiKit.Hide(player, ToolsUi);
            }
            // the next load arms everybody again: the lobby kit must not count as their own then
            foreach (var player in BasePlayer.activePlayerList) if (_armed.Contains(player.userID) && !player.IsDead()) LeaveLobbyKit(player);
            foreach (var id in _stash.Keys.ToList()) DropStash(id);
            foreach (var id in _solo.ToList()) { var p = BasePlayer.FindByID(id); if (p != null) SetSolo(p, false); }
            UiKit.Navigation = new UiKit.NavItem[0];
            if (_painter != null && ServerMgr.Instance != null) ServerMgr.Instance.StopCoroutine(_painter);
            SaveStats();
        }

        private void LoadArenas()
        {
            _arenas.Clear();
            var world = Interface.Oxide.DataFileSystem.ReadObject<WorldFile>("LobbyWorld_Arenas");
            if (world != null && world.Arenas != null)
            {
                foreach (var w in world.Arenas)
                {
                    var a = new Arena { Key = w.Key, Name = w.Name, Category = w.Category ?? "Custom", Group = w.Group, Center = new Vector3(w.X, w.Y, w.Z), Radius = w.Radius, Pair = w.Pair };
                    a.Spawns.AddRange(Spots(w.Spawns));
                    a.A.AddRange(Spots(w.SpawnsA));
                    a.B.AddRange(Spots(w.SpawnsB));
                    a.NoWalls = a.Group != "facecheck" && a.Spawns.Any(s => ConstructionErrors.IsBuildBlockedByMonument(s.Pos));
                    _arenas.Add(a);
                }
                if (world.LobbySpawn != null) _lobbySpawn = Spots(new List<float[]> { world.LobbySpawn }).First();

            }

            var plots = Interface.Oxide.DataFileSystem.ReadObject<PlotFile>("MapForge_Plots");
            if (plots != null && plots.Plots != null)
            {
                foreach (var p in plots.Plots.Where(p => p.Kind == "build" || p.Kind == "godrock"))
                {
                    var a = new Arena { Key = p.Key, Name = p.Name, Category = p.Kind == "build" ? "Biome" : "Godrocks", Center = new Vector3(p.X, p.Y, p.Z), Radius = PlotHalf, Build = true };
                    // godrock plots: spawn at the edge, the rock stands in the middle
                    var spawn = p.Kind == "godrock" ? new Vector3(p.X, p.Y, p.Z - PlotHalf + 8f) : new Vector3(p.X, p.Y, p.Z);
                    a.Spawns.Add(new Spot { Pos = spawn + Vector3.up * 0.5f });
                    a.Station = TerrainMeta.HeightMap.GetHeight(new Vector3(p.X + 94f, 0f, p.Z)) < -3f;
                    _arenas.Add(a);
                }
                if (_lobbySpawn == null)
                {
                    var lobby = plots.Plots.FirstOrDefault(p => p.Kind == "lobby");
                    if (lobby != null) _lobbySpawn = new Spot { Pos = new Vector3(lobby.X, lobby.Y + 1f, lobby.Z) };
                }
            }

            var names = new Dictionary<string, int>();
            int caves = 0;
            foreach (var m in TerrainMeta.Path != null ? TerrainMeta.Path.Monuments : new List<MonumentInfo>())
            {
                if (m == null) continue;
                string name = m.displayPhrase != null && !string.IsNullOrEmpty(m.displayPhrase.english) ? m.displayPhrase.english : m.name;
                if (m.Type == MonumentType.Cave)
                {
                    caves++;
                    var cave = new Arena { Key = "cave_" + caves, Name = "Cave " + caves, Category = "Caves", Center = m.transform.position, Radius = 70f, Build = true, Lazy = true, Monument = m };
                    _arenas.Add(cave);
                    continue;
                }
                if (m.Type != MonumentType.Radtown && m.Type != MonumentType.Airport) continue; // lighthouses: tiny rocks in water, only 1 spawn spot
                if (name.IndexOf("outpost", System.StringComparison.OrdinalIgnoreCase) >= 0 && name.IndexOf("mining", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                int n;
                names.TryGetValue(name, out n);
                names[name] = ++n;
                float radius = Mathf.Clamp(Mathf.Max(m.Bounds.extents.x, m.Bounds.extents.z), 30f, 160f);
                _arenas.Add(new Arena { Key = "mon_" + _arenas.Count, Name = n > 1 ? name + " " + n : name, Category = "Monuments", Center = m.transform.position, Radius = radius, Lazy = true, Monument = m });
            }
            AddLandscapes();
            _plots = _arenas.Where(a => a.Build && !a.Lazy).ToArray();
            Puts(_arenas.Count + " arenas: " + string.Join(", ", _arenas.GroupBy(a => a.Category).Select(g => g.Key + " " + g.Count())));
        }

        // something other than terrain near the middle, and ground under a spawn
        private static bool Stands(Arena a)
        {
            int solid = LayerMask.GetMask("World", "Construction", "Deployed", "Default");
            return Physics.CheckSphere(a.Center, Mathf.Max(6f, a.Radius * 0.7f), solid, QueryTriggerInteraction.Ignore)
                && a.Spawns.Concat(a.A).Any(s => Physics.Raycast(s.Pos + Vector3.up, Vector3.down, 6f, solid | LayerMask.GetMask("Terrain"), QueryTriggerInteraction.Ignore));
        }

        private static IEnumerable<Spot> Spots(List<float[]> list)
        {
            if (list == null) yield break;
            foreach (var s in list) yield return new Spot { Pos = new Vector3(s[0], s[1], s[2]), Yaw = s.Length > 3 ? s[3] : 0f };
        }

        // one open area per biome, away from monuments, roads and the plots
        private void AddLandscapes()
        {
            var wanted = new[]
            {
                new { Biome = TerrainBiome.ARCTIC, Name = "Snowfield" }, new { Biome = TerrainBiome.ARID, Name = "Desert" },
                new { Biome = TerrainBiome.TEMPERATE, Name = "Forest" }, new { Biome = TerrainBiome.JUNGLE, Name = "Jungle" },
                new { Biome = TerrainBiome.TUNDRA, Name = "Tundra" },
            };
            var rng = new System.Random((int)World.Size * 31 + 7);
            float half = World.Size / 2f - 300f;
            const int blocked = TerrainTopology.MONUMENT | TerrainTopology.ROAD | TerrainTopology.RAIL | TerrainTopology.RIVER | TerrainTopology.LAKE | TerrainTopology.OCEAN | TerrainTopology.BUILDING;
            foreach (var w in wanted)
            {
                for (int tries = 0; tries < 4000; tries++)
                {
                    var p = new Vector3((float)(rng.NextDouble() * 2 - 1) * half, 0f, (float)(rng.NextDouble() * 2 - 1) * half);
                    if (TerrainMeta.BiomeMap.GetBiomeMaxType(p) != w.Biome) continue;
                    p.y = TerrainMeta.HeightMap.GetHeight(p);
                    if (p.y < 5f) continue;
                    bool bad = false;
                    for (float dx = -90f; dx <= 90f && !bad; dx += 30f)
                    for (float dz = -90f; dz <= 90f; dz += 30f)
                        if ((TerrainMeta.TopologyMap.GetTopology(p + new Vector3(dx, 0f, dz)) & blocked) != 0) { bad = true; break; }
                    if (bad || _arenas.Any(a => Vector3.Distance(a.Center, p) < a.Radius + 200f)) continue;
                    _arenas.Add(new Arena { Key = "land_" + w.Name.ToLowerInvariant(), Name = w.Name, Category = "Landscape", Center = p, Radius = 90f, Lazy = true });
                    break;
                }
            }
        }

        // monuments, caves and landscapes get their spawn points on first use
        private void EnsureSpawns(Arena a)
        {
            if (!a.Lazy || a.Spawns.Count > 0) return;
            int mask = LayerMask.GetMask("Terrain", "World", "Construction", "Default");
            var rng = new System.Random(a.Key.GetHashCode());
            var found = new List<Vector3>();
            float startHeight = a.Center.y + (a.Build ? 40f : 90f);
            for (int i = 0; i < 400 && found.Count < 16; i++)
            {
                float ang = (float)(rng.NextDouble() * Mathf.PI * 2), r = (float)Mathf.Sqrt((float)rng.NextDouble()) * a.Radius * 0.85f;
                var top = new Vector3(a.Center.x + Mathf.Cos(ang) * r, startHeight, a.Center.z + Mathf.Sin(ang) * r);
                RaycastHit hit;
                if (!Physics.Raycast(top, Vector3.down, out hit, startHeight + 200f, mask, QueryTriggerInteraction.Ignore)) continue;
                var p = hit.point;
                if (hit.normal.y < 0.75f || TerrainMeta.WaterMap.GetHeight(p) > p.y - 0.3f) continue;
                if (a.Monument != null && !a.Build && !a.Monument.IsInBounds(p)) continue;
                if (Physics.CheckCapsule(p + Vector3.up * 0.6f, p + Vector3.up * 1.6f, 0.35f, mask, QueryTriggerInteraction.Ignore)) continue;
                if (found.Any(f => Vector3.Distance(f, p) < 6f)) continue;
                found.Add(p);
            }
            // caves: the generated points are mostly on the hill above; start in the entrance instead
            if (a.Build && a.Monument != null) found.Insert(0, GroundNear(a.Center));
            if (found.Count == 0) found.Add(GroundNear(a.Center));
            foreach (var p in found) a.Spawns.Add(new Spot { Pos = p + Vector3.up * 0.2f, Yaw = (float)rng.NextDouble() * 360f });
            // teams: split along the longest axis of the spawn spread
            var ordered = a.Spawns.OrderBy(s => s.Pos.x + s.Pos.z).ToList();
            a.A.AddRange(ordered.Take(ordered.Count / 2));
            a.B.AddRange(ordered.Skip(ordered.Count / 2));
        }

        private static Vector3 GroundNear(Vector3 p)
        {
            RaycastHit hit;
            int mask = LayerMask.GetMask("Terrain", "World", "Construction", "Default");
            if (Physics.Raycast(p + Vector3.up * 3f, Vector3.down, out hit, 30f, mask, QueryTriggerInteraction.Ignore)) return hit.point + Vector3.up * 0.2f;
            return new Vector3(p.x, Mathf.Max(TerrainMeta.HeightMap.GetHeight(p), p.y) + 0.5f, p.z);
        }

        private Arena ArenaOf(Room room) => room == null ? null : _arenas.FirstOrDefault(a => a.Key == room.ArenaKey);

        private Room ClaimOf(Arena arena) => _rooms.FirstOrDefault(r => r.Players.Count > 0 && r.ArenaKey == arena.Key);

        // which arenas a mode may use
        private static bool Fits(Mode mode, Arena a)
        {
            if (mode.Key == "build") return a.Build;
            if (mode.Key == "raid") return a.Build && !a.Lazy && a.Category == "Biome";      // the flat islands
            if (a.Build) return false;
            if (mode.Key == "facecheck") return a.Group == "facecheck";
            if (a.Group == "facecheck") return false;
            if (a.Pair) return mode.Duel;
            return true;
        }

        // who has buildings standing on which build plot
        private Dictionary<string, HashSet<ulong>> PlotOwners()
        {
            var plots = _arenas.Where(a => a.Build).ToList();
            var result = new Dictionary<string, HashSet<ulong>>();
            foreach (var building in BuildingManager.server.buildingDictionary.Values)
            {
                var block = building.buildingBlocks != null ? building.buildingBlocks.FirstOrDefault(b => b != null && b.OwnerID != 0) : null;
                var plot = block != null ? plots.FirstOrDefault(a => a.Lazy ? Vector3.Distance(a.Center, block.transform.position) <= a.Radius : InSquare(a, block.transform.position, PlotHalf)) : null;
                if (plot == null) continue;
                HashSet<ulong> owners;
                if (!result.TryGetValue(plot.Key, out owners)) result[plot.Key] = owners = new HashSet<ulong>();
                owners.Add(block.OwnerID);
            }
            return result;
        }

        // An island of somebody else is never free, and nobody builds on one that is still being cleared of a raid. builder 0 = a raid
        private bool MayTake(Arena a, ulong builder)
        {
            ulong holder;
            if (_owners.TryGetValue(a.Key, out holder)) return holder == builder;
            return builder == 0 ? !Resting(a) || _rests.ContainsKey(a.Key) : a.Lazy || _swept && !Resting(a);       // RaidSim copes with the rest of the last raid, not with one from before a crash
        }

        private bool Resting(Arena a) => _raids.Contains(a.Key);

        // RaidSim clears the island in steps
        private void RaidOver(string key)
        {
            _rests[key] = Time.realtimeSinceStartup + 30f;
            timer.Once(31f, () =>
            {
                if (Time.realtimeSinceStartup < _rests[key] || _rooms.Any(r => r.Players.Count > 0 && r.ArenaKey == key)) return;       // the next raid is on or just over
                _raids.Remove(key);
                SavePlots();
            });
        }

        // without these two nothing is saved or put back
        private bool CanStore(BasePlayer player)
        {
            if (BaseManager != null && PlotTools != null) return true;
            Refuse(player, "The building plots are not ready, try again in a moment.");
            return false;
        }

        private Arena FirstFree(Mode mode, Room except)
        {
            // building: back to the own island or the cave with the own base, else an empty place; a cave with somebody else's base only when all are taken
            var built = mode.Key == "build" || mode.Key == "raid" ? PlotOwners() : null;
            System.Func<Arena, int> rank = a =>
            {
                HashSet<ulong> owners;
                if (built == null || _owners.ContainsKey(a.Key)) return 0;
                return !built.TryGetValue(a.Key, out owners) ? 1 : mode.Key == "build" && owners.Contains(except.Owner) ? 0 : 2;
            };
            // custom arenas first: they are built for it
            return _arenas.Where(a => Fits(mode, a) && MayTake(a, mode.Key == "build" ? except.Owner : 0)).OrderBy(rank).ThenBy(a => !a.Lazy ? 0 : a.Category == "Monuments" ? 1 : 2)
                .FirstOrDefault(a => { var c = ClaimOf(a); return c == null || c == except; });
        }

        // ---------- joining and leaving ----------

        // ---------- admin switch: admins join as normal players and turn their rights on in the menu ----------

        // the server's own admin list decides who may; the switch never changes that list
        private static uint AdminLevel(ulong id)
        {
            var user = ServerUsers.Get(id);
            return user == null ? 0u : user.group == ServerUsers.UserGroup.Owner ? 2u : user.group == ServerUsers.UserGroup.Moderator ? 1u : 0u;
        }

        private void SetAdmin(BasePlayer player, bool on)
        {
            uint level = AdminLevel(player.userID);
            if (level == 0 || player.net?.connection == null) return;
            player.net.connection.authLevel = on ? level : 0u;
            player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, on);
            player.SendNetworkUpdateImmediate();
            if (!on) AdminChatCommands?.Call("DropPowers", (ulong)player.userID);
            if (!_roomOf.ContainsKey(player.userID)) SetBuffs(player, on ? (object)null : false);
        }

        private void Welcome(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return;
            if (!player.IsFlying) SetAdmin(player, false);      // plugin reload: nobody falls out of noclip
            SetBuffs(player, player.IsAdmin ? (object)null : false);
            ShowHud(player);
            if (!player.IsSleeping() && !player.IsDead() && InLobby(player)) GiveLobbyKit(player);   // plugin reload
        }

        private void OnPlayerConnected(BasePlayer player)
        {
            // the body still lies where the player logged out, maybe in an arena: move it before the world loads around it
            if (_lobbySpawn != null && player.IsSleeping() && !player.IsDead()) Teleport(player, _lobbySpawn);
            NextTick(() =>
            {
                if (player != null && player.IsConnected && player.IsDead()) player.Respawn();      // the old body is gone: no death screen
                Welcome(player);
            });
        }

        // whoever joins starts on the platform with the full lobby inventory; rooms end when their players disconnect
        private readonly HashSet<ulong> _greeted = new HashSet<ulong>();

        private void OnPlayerSleepEnded(BasePlayer player)
        {
            // the shopkeepers of the monuments wake up too when the server loads a save
            if (_lobbySpawn == null || !RealPlayer(player) || _roomOf.ContainsKey(player.userID) || !_greeted.Add(player.userID)) return;
            Teleport(player, _lobbySpawn);
            Heal(player);
            GiveLobbyKit(player);
        }

        // shooting range: nobody has to reload, admin or not
        private void OnWeaponFired(BaseProjectile weapon, BasePlayer player, ItemModProjectile mod, ProtoBuf.ProjectileShoot projectiles)
        {
            if (weapon?.primaryMagazine == null || player == null || !IsTraining(player)) return;
            weapon.primaryMagazine.contents = weapon.primaryMagazine.capacity;
            weapon.SendNetworkUpdateImmediate();
        }

        // for AimTrainer and ReactionTrainer
        private bool IsInLobby(BasePlayer player) => player != null && IsTraining(player);
        private bool IsInRoom(BasePlayer player) => player != null && _roomOf.ContainsKey(player.userID);

        private bool IsTraining(BasePlayer player) => !_roomOf.ContainsKey(player.userID) && InLobby(player);

        private bool InLobby(BaseEntity entity, float radius = LobbyRadius)
        {
            if (_lobbySpawn == null) return false;
            var d = entity.transform.position - _lobbySpawn.Pos;
            d.y = 0f;
            return d.magnitude < radius;
        }

        // ---------- lobby inventory: every gun with attachments, all ammo in hidden slots ----------

        private const string Auto = "weapon.mod.holosight weapon.mod.lasersight", Scoped = "weapon.mod.small.scope weapon.mod.lasersight";

        private static readonly string[][] LobbyBelt =
        {
            new[] { "rifle.ak", Auto }, new[] { "rifle.lr300", Auto }, new[] { "smg.mp5", Auto }, new[] { "smg.thompson", Auto }, new[] { "rifle.bolt", Scoped }, new[] { "pistol.python", "weapon.mod.holosight weapon.mod.lasersight" },
        };

        private static readonly string[][] LobbyMain =
        {
            new[] { "lmg.m249", Auto }, new[] { "hmlmg", Auto }, new[] { "m16a2", Auto }, new[] { "rifle.m39", Auto }, new[] { "rifle.sks", Auto }, new[] { "rifle.semiauto", Auto },
            new[] { "rifle.l96", Scoped }, new[] { "smg.2", Auto }, new[] { "smg.uzi", Auto }, new[] { "pistol.semiauto", Auto }, new[] { "pistol.m92", Auto }, new[] { "pistol.prototype17", Auto },
            new[] { "shotgun.spas12", "weapon.mod.holosight weapon.mod.lasersight" }, new[] { "shotgun.m4", "weapon.mod.holosight weapon.mod.lasersight" }, new[] { "bow.compound", "" },
        };

        // the rest waits in the backpack
        private static readonly string[][] LobbyPack =
        {
            new[] { "shotgun.pump", "weapon.mod.holosight" }, new[] { "shotgun.double", "" }, new[] { "shotgun.waterpipe", "" }, new[] { "revolver.hc", "weapon.mod.holosight" }, new[] { "pistol.revolver", "" },
            new[] { "t1_smg", "" }, new[] { "pistol.nailgun", "" }, new[] { "crossbow", "weapon.mod.holosight" }, new[] { "minicrossbow", "" }, new[] { "bow.hunting", "" }, new[] { "knife.combat", "" },
        };

        private static readonly string[] LobbyMods =
        {
            "weapon.mod.holosight", "weapon.mod.simplesight", "weapon.mod.small.scope", "weapon.mod.8x.scope", "weapon.mod.silencer", "weapon.mod.muzzlebrake", "weapon.mod.muzzleboost", "weapon.mod.lasersight", "weapon.mod.extendedmags",
        };

        private static readonly string[] LobbyAmmo =
        {
            "ammo.rifle", "ammo.rifle.hv", "ammo.rifle.incendiary", "ammo.rifle.explosive", "ammo.pistol", "ammo.pistol.hv", "ammo.pistol.fire", "ammo.shotgun", "ammo.shotgun.slug", "ammo.shotgun.fire", "ammo.handmade.shell",
            "arrow.wooden", "arrow.hv", "arrow.bone", "arrow.fire", "ammo.nailgun.nails",
        };

        private const int MainSlots = 24;   // what the client shows; lobby ammo and build stock sit in the slots after these

        private class Kept { public Item Item; public int Box, Pos; }
        private readonly HashSet<ulong> _armed = new HashSet<ulong>();                          // carries the lobby kit
        private readonly Dictionary<ulong, List<Kept>> _stash = new Dictionary<ulong, List<Kept>>();  // what they had on before it; ponytail: in memory, gone with a reload or restart

        private void GiveLobbyKit(BasePlayer player)
        {
            StopEditing(player);
            if (_armed.Add(player.userID))
            {
                var own = new List<Kept>();
                for (int box = 0; box < 3; box++)
                    foreach (var item in BoxOf(player, box).itemList.ToList()) { own.Add(new Kept { Item = item, Box = box, Pos = item.position }); item.RemoveFromContainer(); }
                if (own.Count > 0) { DropStash(player.userID); _stash[player.userID] = own; }
            }
            var inv = player.inventory;
            inv.Strip();
            inv.containerMain.capacity = MainSlots + LobbyAmmo.Length;
            for (int i = 0; i < LobbyBelt.Length; i++) Put(Gun(LobbyBelt[i]), inv.containerBelt, i, 1);
            int slot = 0;
            foreach (var gun in LobbyMain) Put(Gun(gun), inv.containerMain, slot++, 1);
            foreach (var mod in LobbyMods) Put(ItemManager.CreateByName(mod, 1), inv.containerMain, slot++, 100);
            for (int i = 0; i < LobbyAmmo.Length; i++) Put(ItemManager.CreateByName(LobbyAmmo[i], 1), inv.containerMain, MainSlots + i, 10000);
            var pack = ItemManager.CreateByName("largebackpack", 1);
            if (pack != null && pack.MoveToContainer(inv.containerWear) && pack.contents != null)
                for (int i = 0; i < LobbyPack.Length && i < pack.contents.capacity; i++) Put(Gun(LobbyPack[i]), pack.contents, i, 1);
            player.SendNetworkUpdate();
        }

        private void DropStash(ulong id)
        {
            List<Kept> old;
            if (_stash.TryGetValue(id, out old)) foreach (var k in old) k.Item.Remove();
            _stash.Remove(id);
        }

        // off the island: the lobby kit goes, what they had on before comes back
        private void LeaveLobbyKit(BasePlayer player)
        {
            ClearLobbyKit(player);
            List<Kept> own;
            if (!_stash.TryGetValue(player.userID, out own)) return;
            _stash.Remove(player.userID);
            foreach (var k in own)
                if (!k.Item.MoveToContainer(BoxOf(player, k.Box), k.Pos) && !player.inventory.GiveItem(k.Item)) k.Item.Drop(player.transform.position + Vector3.up, Vector3.zero);
        }

        private void ClearLobbyKit(BasePlayer player)
        {
            StopEditing(player);
            _armed.Remove(player.userID);
            StripAll(player);
        }

        // straight into a slot: stacks far above the normal limit would be split by MoveToContainer
        private static void Put(Item item, ItemContainer container, int slot, int amount)
        {
            if (item == null) return;
            item.amount = amount;
            item.position = slot;
            item.SetParent(container);
            item.MarkDirty();
        }

        // { shortname, attachments separated by spaces }, loaded
        private static Item Gun(string[] spec)
        {
            var item = ItemManager.CreateByName(spec[0], 1);
            if (item == null) return null;
            if (item.contents != null)
                foreach (var name in spec[1].Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries))
                {
                    var mod = ItemManager.CreateByName(name, 1);
                    if (mod != null && !mod.MoveToContainer(item.contents)) mod.Remove();
                }
            var weapon = item.GetHeldEntity() as BaseProjectile;
            if (weapon != null)
            {
                weapon.DelayedModsChanged();        // extended magazine: the game counts it only a moment later
                weapon.primaryMagazine.contents = weapon.primaryMagazine.capacity;
            }
            return item;
        }

        // ---------- solo: alone in the lobby. LobbyTargets does it: own targets, nothing seen or heard of the others ----------

        [PluginReference] private Plugin LobbyTargets, Skins;
        private readonly HashSet<ulong> _solo = new HashSet<ulong>();

        private static bool RealPlayer(BasePlayer p) => p != null && !p.IsNpc && !p.IsBot;

        private void SetSolo(BasePlayer player, bool on)
        {
            if (on == _solo.Contains(player.userID)) return;
            if (!on) { _solo.Remove(player.userID); LobbyTargets?.Call("SoloEnd", (ulong)player.userID); }
            else if (LobbyTargets?.Call("SoloStart", player) != null) _solo.Add(player.userID);
        }

        private List<ulong> SoloPlayers() => _solo.ToList();      // LobbyTargets asks after a reload

        // middle mouse: lobby menu, on a build island the building tools (with a tab for the phases of the base), in other rooms the room window; hammer, building plan and named tools keep their own menus
        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (input == null || !input.WasJustPressed(BUTTON.FIRE_THIRD) || player.IsDead()) return;
            var item = player.GetActiveItem();
            // whoever may not use the building tools here gets the menu of the lobby with hammer and plan too, a weapon with a name is no tool
            bool tool = item != null && (item.info.shortname == "hammer" || item.info.shortname == "building.planner");
            if (tool && (!string.IsNullOrEmpty(item.name) || AdminChatCommands?.Call("HasBuffs", player) is true)) return;
            if (item?.name != null && (item.name.StartsWith("Base: ") || item.name.StartsWith("Module: "))) return;
            if (UiKit.PageOf(player) != null) UiKit.Close(player);
            else if (InBuildRoom(player)) AdminChatCommands?.Call("ShowMenu", player);
            else if (_roomOf.ContainsKey(player.userID)) OpenRoom(player);
            else OpenMenu(player, "play");
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            NextTick(() => RemoveBody(player));      // first: an error in the tidying below must not leave the body lying
            SetSolo(player, false);
            if (_roomOf.ContainsKey(player.userID)) LeaveRoom(player, false);
            else GiveBack(player, null);        // after a reload his build stands there without a room
            _greeted.Remove(player.userID);
            _queue.RemoveAll(t => t.Id == player.userID);
            _run.Remove(player.userID);
            _kitOf.Remove(player.userID);
            _given.Remove(player.userID);
            _spare.Remove(player.userID);
            _landing.Remove(player.userID);
            _wallTold.Remove(player.userID);
            _armed.Remove(player.userID);
            RefreshPages();
        }

        // everything that lays a body down comes through here, whatever the reason: offline it goes away, online it gets up by itself
        private void OnPlayerSleep(BasePlayer player)
        {
            if (!RealPlayer(player)) return;
            NextTick(() =>
            {
                if (player == null || player.IsDestroyed) return;
                if (player.IsConnected) StandUp(player);
                else RemoveBody(player);
            });
        }

        // who is offline leaves no sleeping body behind: coming back means a new body on the lobby platform anyway
        private static void RemoveBody(BasePlayer player)
        {
            if (player != null && !player.IsDestroyed && !player.IsConnected && RealPlayer(player) && player.userID > 76561190000000000UL) player.Kill();
        }

        private void SetBuffs(BasePlayer player, object state)
        {
            if (AdminChatCommands != null) AdminChatCommands.Call("SetLobbyBuffs", player.userID, state);
            SkyControl?.Call("ApplySky", player);       // his own time and weather only while he may build
        }

        private bool JoinRoom(BasePlayer player, Room room, string arenaKey = null, string modeKey = null)
        {
            Room current;
            if (_roomOf.TryGetValue(player.userID, out current) && current == room) { OpenRoom(player); return true; }
            // all of this before he gives up the room he is in
            if (room.Players.Count >= room.Max && room.Players.Count > 0) { Refuse(player, "Room " + room.Id + " is full."); return false; }
            if (room.Players.Count > 0 && !MayEnter(player, PlotOf(room))) { Refuse(player, OwnerOnly); return false; }
            var wanted = arenaKey != null ? _arenas.FirstOrDefault(a => a.Key == arenaKey) : null;
            if (room.Players.Count == 0 && (modeKey ?? room.ModeKey) == "build" && !(wanted != null && wanted.Lazy) && !CanStore(player)) return false;
            bool builds = (room.Players.Count == 0 ? modeKey ?? room.ModeKey : room.ModeKey) == "build";
            // the plot of a teammate who is not there himself: the room is still his
            ulong host = player.userID, holder;
            if (builds && room.Players.Count == 0 && wanted != null && _owners.TryGetValue(wanted.Key, out holder) && holder != host && MayEnter(player, wanted.Key)) host = holder;
            if (builds && room.Players.Count == 0 && wanted != null && host == player.userID && TooMany(player, wanted)) return false;
            if (current != null) LeaveRoom(player, false, false, builds);       // from island to island: what he has stays his

            if (room.Players.Count == 0)
            {
                room.Owner = host;
                room.ModeKey = modeKey ?? room.ModeKey;
                var mode = room.Mode;
                room.Max = mode.Max;
                room.Limit = mode.Limit;
                if (mode.Key == "build" || mode.Key == "raid") AdoptPlots();
                var arena = wanted != null && Fits(mode, wanted) && ClaimOf(wanted) == null && MayTake(wanted, mode.Key == "build" ? host : 0ul) ? wanted : host == player.userID ? FirstFree(mode, room) : null;
                if (arena == null) Refuse(player, "No matching arena is free right now.");
                if (arena == null || mode.Key == "build" && !arena.Lazy && host == player.userID && !GiveBack(player, arena.Key, true))
                {
                    if (builds && arena == null) GiveBack(player, null);
                    if (current != null) ToLobby(player);
                    return false;
                }
                room.ArenaKey = arena.Key;
                ResetScores(room);
                if (Raids(room))
                {
                    if (_raids.Add(arena.Key)) SavePlots();
                    RaidSim?.Call("RaidOpen", room.Id, arena.Center, PlotHalf);
                }
            }
            SetSolo(player, false);
            _queue.RemoveAll(t => t.Id == player.userID);
            room.Players.Add(player.userID);
            _roomOf[player.userID] = room;
            if (room.Mode.Teams) room.Team[player.userID] = room.Team.Count(t => t.Value == 0) <= room.Team.Count(t => t.Value == 1) ? 0 : 1;
            SetBuffs(player, Builds(room));
            ClearLobbyKit(player);
            string plot = PlotOf(room);
            if (plot != null && room.Owner == player.userID) TakePlot(player, plot);      // before BuildEntered
            else if (plot != null) AddGuests(plot, player.userID);
            Broadcast(room, UiKit.Plain(player.displayName) + " joined room " + room.Id, "circle-check", UiKit.Success);
            if (Raids(room)) RaidSim?.Call("RaidJoined", room.Id, player);
            PutIntoArena(player, room);
            FlyRights(room);
            if (PlotOf(room) != null) { UiKit.Close(player); ShowHud(player); }       // straight to building
            else if (room.Owner == player.userID) OpenRoom(player);
            else UiKit.Close(player);
            RefreshHuds(room);
            RefreshPages(player);
            return true;
        }

        // kept: his bag and recording are saved already. stays = he goes on building on another island, so his plots stay as they are
        private void LeaveRoom(BasePlayer player, bool toLobby, bool kept = false, bool stays = false)
        {
            Room room;
            if (!_roomOf.TryGetValue(player.userID, out room)) return;
            if (room.ModeKey == "build" && !kept) KeepIsland(player);      // before the island is emptied
            if (room.Owner == player.userID && PlotOf(room) != null && !stays && !_unloading)       // stays: his team may go on building there without him
            {
                var guests = GuestsIn(room);
                foreach (var guest in guests) KeepIsland(guest);
                GiveBack(player, null);         // the guests are still in: what they built beyond the edge goes with it
                foreach (var guest in guests) Expel(guest, OwnerLeft, true);
            }
            else if (room.ModeKey == "build" && !stays && !_unloading) GiveBack(player, null);      // from a cave or a teammate's plot
            _roomOf.Remove(player.userID);
            room.Players.Remove(player.userID);
            Fly(player, false);
            room.Team.Remove(player.userID);
            room.Level.Remove(player.userID);
            room.Out.Remove(player.userID);
            room.Own.Remove(player.userID);
            _editing.Remove(player.userID);
            if (player.IsConnected && !player.IsDead()) StripAll(player);
            SetBuffs(player, player.IsAdmin ? (object)null : false);
            UiKit.Close(player);
            UiKit.Hide(player, CountUi);
            if (Raids(room))
            {
                RaidSim?.Call("RaidLeft", room.Id, player);
                if (room.Players.Count == 0) { RaidSim?.Call("RaidClose", room.Id); RaidOver(room.ArenaKey ?? ""); }
            }
            if (room.Players.Count == 0) { ClearWalls(room); room.Owner = 0; room.ArenaKey = null; ResetScores(room); }
            else if (room.Match != null) CheckRound(room, player, null);
            else if (room.Owner == player.userID && PlotOf(room) == null)       // a plot stays with its owner
            {
                room.Owner = room.Players[0];
                var heir = BasePlayer.FindByID(room.Owner);
                if (heir != null) Reply(heir, "You now own room " + room.Id + ".", "crown", UiKit.Warn);
                FlyRights(room);
            }
            if (toLobby && player.IsConnected) ToLobby(player);
            ShowHud(player);
            RefreshHuds(room);
            RefreshPages();
        }

        private void ToLobby(BasePlayer player)
        {
            if (player.IsDead()) { player.Respawn(); return; }   // OnPlayerRespawned gives the lobby kit
            if (_lobbySpawn != null) Teleport(player, _lobbySpawn);
            Heal(player);
            GiveLobbyKit(player);
        }

        private static void ResetScores(Room room)
        {
            room.Kills.Clear();
            room.Deaths.Clear();
            room.Level.Clear();
            room.ScoreA = room.ScoreB = 0;
            room.Paused = false;
        }

        // ---------- spawning ----------

        private Spot SpawnFor(BasePlayer player, Room room)
        {
            var arena = ArenaOf(room);
            if (arena == null) return _lobbySpawn;
            var at = Raids(room) ? RaidSim?.Call("RaidSpawn", room.Id, player) as object[] : null;
            if (at != null) return new Spot { Pos = (Vector3)at[0], Yaw = (float)at[1] };
            EnsureSpawns(arena);
            var mode = room.Mode;
            LookAround(arena);
            Spot spot;
            if (room.Spots.TryGetValue(player.userID, out spot)) return spot;
            if (mode.Duel && arena.Duel != null) return arena.Duel[room.Players.IndexOf(player.userID) % 2 == 0 ? 0 : 1];
            List<Spot> pool = arena.Spawns;
            if (mode.Teams && arena.Starts != null) return TeamSpawn(player, room, arena);
            if (pool.Count == 0) return new Spot { Pos = arena.Center + Vector3.up };
            // out of sight of everyone else in the room, then as far away as possible
            var others = room.Players.Where(id => id != player.userID).Select(BasePlayer.FindByID).Where(p => p != null && !p.IsDead()).Select(p => p.transform.position).ToList();
            if (others.Count == 0) return pool[UnityEngine.Random.Range(0, pool.Count)];
            return pool.OrderBy(s => others.Count(o => Sees(s.Pos, o))).ThenByDescending(s => others.Min(o => Vector3.Distance(o, s.Pos))).Take(3)
                .OrderBy(s => others.Count(o => Sees(s.Pos, o))).ThenBy(_ => UnityEngine.Random.value).First();
        }

        // could somebody standing at a see any part of somebody standing at b, also after a small step to the side
        private static bool Sees(Vector3 a, Vector3 b)
        {
            var flat = new Vector3(b.x - a.x, 0f, b.z - a.z).normalized;
            var right = new Vector3(flat.z, 0f, -flat.x) * 0.5f;
            int mask = LayerMask.GetMask("Terrain", "World", "Default", "Construction", "Deployed", "Tree");
            for (int from = -1; from <= 1; from++)
            for (int to = -1; to <= 1; to++)
            foreach (float height in new[] { 1.65f, 1.1f, 0.4f })
                if (!Physics.Linecast(a + right * from + Vector3.up * 1.6f, b + right * to + Vector3.up * height, mask, QueryTriggerInteraction.Ignore)) return true;
            return false;
        }

        // once per arena: the starts of a duel, and team starts without a view of the other team as far as there are any
        private void LookAround(Arena a)
        {
            if (a.Looked || a.Build) return;
            a.Looked = true;
            if (a.Spawns.Count >= 2)
            {
                var left = a.A.Count > 0 && a.B.Count > 0 ? a.A : a.Spawns;
                var right = left == a.A ? a.B : a.Spawns;
                a.Duel = left.SelectMany(x => right.Where(y => y != x).Select(y => new[] { x, y })).OrderBy(p => Sees(p[0].Pos, p[1].Pos) || Sees(p[1].Pos, p[0].Pos) ? 1 : 0)
                    .ThenByDescending(p => Vector3.Distance(p[0].Pos, p[1].Pos)).First();
            }
            var views = a.A.SelectMany(x => a.B.Where(y => Sees(x.Pos, y.Pos) || Sees(y.Pos, x.Pos)).Select(y => new[] { x, y })).ToList();
            while (views.Count > 0)
            {
                // drop the start that is in most views, two stay on each side
                var worst = views.SelectMany(v => v).Where(x => (a.A.Contains(x) ? a.A : a.B).Count > 2).GroupBy(x => x).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
                if (worst == null) break;
                a.A.Remove(worst);
                a.B.Remove(worst);
                views.RemoveAll(v => v.Contains(worst));
            }
            a.Open = views.Count;
            if (a.Duel == null || a.Pair) return;
            var rings = a.Duel.Select(home => new List<Spot> { home }.Concat(Around(home, 12)).ToList()).ToArray();
            a.Starts = new List<Spot>[2];
            for (int side = 0; side < 2; side++)
            {
                var foes = rings[1 - side].Take(4).ToList();
                var own = side == 0 ? a.A : a.B;
                a.Starts[side] = rings[side].Concat(own.Where(x => rings[side].All(y => Vector3.Distance(x.Pos, y.Pos) > 1f)))
                    .OrderBy(x => foes.Count(y => Sees(x.Pos, y.Pos) || Sees(y.Pos, x.Pos))).ThenBy(x => Vector3.Distance(x.Pos, a.Duel[side].Pos)).Take(8).ToList();
            }
        }

        // free ground in rings around a spot, on the same floor and not behind a wall
        private static List<Spot> Around(Spot spot, int wanted)
        {
            var free = new List<Spot>();
            int mask = LayerMask.GetMask("Terrain", "World", "Construction", "Deployed", "Default");
            for (int i = 0; i < 24 && free.Count < wanted; i++)
            {
                float ang = i * Mathf.PI / 4f, dist = 1.3f * (1 + i / 8);
                var p = spot.Pos + new Vector3(Mathf.Cos(ang), 0f, Mathf.Sin(ang)) * dist;
                RaycastHit hit;
                if (Physics.Linecast(spot.Pos + Vector3.up, p + Vector3.up, mask, QueryTriggerInteraction.Ignore)) continue;      // behind a wall
                if (!Physics.Raycast(p + Vector3.up, Vector3.down, out hit, 2.5f, mask, QueryTriggerInteraction.Ignore)) continue;
                if (Physics.CheckCapsule(hit.point + Vector3.up * 0.6f, hit.point + Vector3.up * 1.6f, 0.35f, mask, QueryTriggerInteraction.Ignore)) continue;
                free.Add(new Spot { Pos = hit.point + Vector3.up * 0.1f, Yaw = spot.Yaw });
            }
            return free;
        }

        // round start: both teams at the two ends of the arena, each team in one group.
        // Respawn: near a living teammate, away from the enemies and out of their sight.
        private Spot TeamSpawn(BasePlayer player, Room room, Arena arena)
        {
            int team = TeamOf(room, player.userID);
            var mates = new List<Vector3>();
            var foes = new List<Vector3>();
            foreach (var id in room.Players)
            {
                var p = id == player.userID ? null : BasePlayer.FindByID(id);
                if (p != null && !p.IsDead()) (TeamOf(room, id) == team ? mates : foes).Add(p.transform.position);
            }
            if (room.Fresh || foes.Count == 0)
            {
                var starts = arena.Starts[team];
                return starts[room.Players.Where(id => TeamOf(room, id) == team).ToList().IndexOf(player.userID) % starts.Count];
            }
            var all = arena.Spawns.Concat(arena.A).Concat(arena.B).Concat(mates.SelectMany(m => Around(new Spot { Pos = m }, 2))).Where(s => mates.All(m => Vector3.Distance(m, s.Pos) > 1f)).ToList();
            return all.OrderBy(s => foes.Count(f => Sees(s.Pos, f))).ThenBy(s => foes.Min(f => Vector3.Distance(f, s.Pos)) > 25f ? 0 : 1)
                .ThenBy(s => mates.Count > 0 ? mates.Min(m => Vector3.Distance(m, s.Pos)) : -foes.Min(f => Vector3.Distance(f, s.Pos))).First();
        }

        private void PutIntoArena(BasePlayer player, Room room)
        {
            if (player.IsDead()) { player.Respawn(); return; }   // OnPlayerRespawn places them
            var spot = SpawnFor(player, room);
            if (spot == null) return;
            Teleport(player, spot);
            Heal(player);
            if (room.Mode.Pvp) GiveKit(player, room);
            else if (Builds(room)) GiveBuild(player, room);
            if (room.ModeKey == "build")
            {
                AdminChatCommands?.Call("PlotEntered", player, room.ArenaKey, room.Owner);       // every plot has build settings of its own
                BaseManager?.Call("BuildEntered", player);
            }
        }

        // build rooms: what they carried there last time, the first time a building plan and a hammer
        private void GiveBuild(BasePlayer player, Room room)
        {
            var inv = player.inventory;
            bool empty = !inv.containerMain.itemList.Concat(inv.containerBelt.itemList).Concat(inv.containerWear.itemList).Any(i => i.parent != inv.containerMain || i.position < MainSlots);
            if (room.ModeKey == "build" && empty && !(Loadout?.Call("LoadBuild", player) is true))
            {
                Put(ItemManager.CreateByName("building.planner", 1), inv.containerBelt, 0, 1);
                Put(ItemManager.CreateByName("hammer", 1), inv.containerBelt, 1, 1);
            }
            if (room.ModeKey == "build") Skins?.Call("SuitUp", player);        // the standard clothes there; own ones stay on
            AdminChatCommands?.Call("UpdateStock", player);      // material in hidden slots, also while a raid prepares: the client only offers to craft what the inventory could pay for
        }

        private void KeepBuild(BasePlayer player)
        {
            if (!player.IsDead()) Loadout?.Call("SaveBuild", player);
        }

        // whoever is about to leave a build island: his bag and the running recording
        private void KeepIsland(BasePlayer player)
        {
            KeepBuild(player);
            BaseManager?.Call("BuildLeft", player);
        }

        // for the case that the server stops without a goodbye
        private void KeepBuilds()
        {
            foreach (var player in BasePlayer.activePlayerList) if (InBuildRoom(player)) KeepBuild(player);
        }

        private bool InBuildRoom(BasePlayer player)
        {
            Room room;
            return player != null && _roomOf.TryGetValue(player.userID, out room) && room.ModeKey == "build";
        }

        // a match or a raid: Loadout, Summon and MlrsBattery hand nothing to an admin who is switched off there
        private bool InFight(BasePlayer player) => player != null && _roomOf.ContainsKey(player.userID) && !InBuildRoom(player);

        // BaseManager: the plot of his build island (half its width in w), and who builds there with him
        private object BuildPlot(BasePlayer player)
        {
            if (!InBuildRoom(player)) return null;
            var a = ArenaOf(_roomOf[player.userID]);
            return a == null ? null : (object)new Vector4(a.Center.x, a.Center.y, a.Center.z, PlotHalf);
        }

        private HashSet<ulong> BuildMates(ulong id)
        {
            Room room;
            return _roomOf.TryGetValue(id, out room) && room.ModeKey == "build" ? new HashSet<ulong>(room.Players) { room.Owner } : null;       // the owner may be on another plot
        }

        // empty, and without hidden slots that would swallow what the player picks up later
        private static void StripAll(BasePlayer player)
        {
            player.inventory.Strip();
            player.inventory.containerMain.capacity = MainSlots;
        }

        // X is the game's key for "swap seats" and reaches the server as a command; on foot in a build room it switches flying
        private object OnServerCommand(ConsoleSystem.Arg arg)
        {
            if (arg?.cmd == null || arg.cmd.FullName != "vehicle.swapseats" || BuildKeys != null && BuildKeys.IsLoaded) return null;     // BuildKeys has X as a key he can change
            var player = arg.Player();
            Room room;
            if (player == null || player.IsDead() || player.isMounted || !_roomOf.TryGetValue(player.userID, out room) || !Builds(room)) return null;
            player.SendConsoleCommand("noclip");
            return true;
        }

        // the F1 item list in build rooms, for players without admin: the give commands and nothing else, one stack
        // at a time, no supply signal (it calls a plane). Every other admin command stays refused by the server.
        // Hooked before the server's permission check, which would refuse them.
        private object OnClientCommand(Network.Connection connection, string command)
        {
            if (command == null || command.IndexOf("inventory.give", System.StringComparison.OrdinalIgnoreCase) < 0) return null;
            var arg = new ConsoleSystem.Arg(ConsoleSystem.Option.Server.FromConnection(connection), command);
            string name = arg.cmd?.FullName;
            if (name != "inventory.giveid" && name != "inventory.give" && name != "inventory.givearm") return null;
            var player = arg.Player();
            Room room;
            if (player == null || player.IsAdmin || player.IsDead() || !_roomOf.TryGetValue(player.userID, out room) || !Builds(room)) return null;
            var def = name == "inventory.give" ? ItemManager.FindItemDefinition(arg.GetString(0)) : ItemManager.FindItemDefinition(arg.GetInt(0));
            if (def == null) return true;
            if (def.shortname == "supply.signal") { Refuse(player, "No supply signals in a build room."); return true; }
            var item = ItemManager.Create(def, Mathf.Clamp(arg.GetInt(1, 1), 1, Mathf.Max(1, def.stackable)));
            if (item == null) return true;
            bool placed = name == "inventory.givearm" && item.MoveToContainer(player.inventory.containerBelt) || player.inventory.GiveItem(item);
            if (!placed) { item.Remove(); Refuse(player, "Your inventory is full."); }
            return true;
        }

        // everybody in a build room may fly (noclip) there: the developer flag, which the client and the
        // anti-hack accept like admin; plugins and server commands still see a normal player
        private void FlyRights(Room room)
        {
            foreach (var id in room.Players)
            {
                var p = BasePlayer.FindByID(id);
                if (p != null) Fly(p, Builds(room));
            }
        }

        private static void Fly(BasePlayer player, bool on)
        {
            if (player.HasPlayerFlag(BasePlayer.PlayerFlags.IsDeveloper) == on) return;
            if (!on && player.IsFlying) player.SendConsoleCommand("noclip");      // nobody takes it along into a fight
            player.SetPlayerFlag(BasePlayer.PlayerFlags.IsDeveloper, on);
            player.SendNetworkUpdateImmediate();
            if (on) Reply(player, "Press X to fly, F1 for items.", "crown", UiKit.Warn);
        }

        private object OnPlayerRespawn(BasePlayer player)
        {
            Room room;
            Spot spot = _roomOf.TryGetValue(player.userID, out room) && !room.Out.Contains(player.userID) ? SpawnFor(player, room) : _lobbySpawn;
            if (spot == null) return null;
            return new BasePlayer.SpawnPoint { pos = spot.Pos, rot = Quaternion.Euler(0f, spot.Yaw, 0f) };
        }

        private void OnPlayerRespawned(BasePlayer player)
        {
            if (!RealPlayer(player)) return;
            Room room;
            Heal(player);
            StandUp(player);
            if (!_roomOf.TryGetValue(player.userID, out room) || room.Out.Contains(player.userID)) GiveLobbyKit(player);     // out of the round: train until it ends
            else if (room.Mode.Pvp) GiveKit(player, room);
            else if (Builds(room)) GiveBuild(player, room);
            else StripAll(player);      // a raid: only what is in the base
        }

        // the game lets everybody sleep after a respawn until they press a key; here they get up as soon as the world is there
        private void StandUp(BasePlayer player)
        {
            int tries = 0;
            Timer t = null;
            t = timer.Every(0.1f, () =>
            {
                if (player == null || !player.IsConnected || player.IsDead() || !player.IsSleeping() || ++tries > 600) { t.Destroy(); return; }
                if (!player.IsReceivingSnapshot) player.EndSleeping();
            });
        }

        // no loading screen of the game here: when a plugin reload cuts it off, the player stays in the dark
        private void Teleport(BasePlayer player, Spot spot)
        {
            _landing[player.userID] = new KeyValuePair<float, Vector3>(Time.realtimeSinceStartup + 4f, spot.Pos);
            player.EnsureDismounted();
            player.Teleport(spot.Pos);
            player.viewAngles = new Vector3(0f, spot.Yaw, 0f);
            if (player.IsConnected) player.ClientRPC(RpcTarget.Player("ForceViewAnglesTo", player), player.viewAngles);
            player.SendNetworkUpdateImmediate();
        }

        private static void Heal(BasePlayer player)
        {
            player.health = player.MaxHealth();
            player.metabolism.calories.SetValue(player.metabolism.calories.max);
            player.metabolism.hydration.SetValue(player.metabolism.hydration.max);
            player.metabolism.bleeding.SetValue(0f);
            player.metabolism.radiation_poison.SetValue(0f);
            player.metabolism.radiation_level.SetValue(0f);
            player.SendNetworkUpdate();
        }

        // a duel or match: the same attachments for everybody until the next round; otherwise new ones at every spawn
        private static string Roll(Room room, Weapon w)
        {
            string mods;
            if (room.Rolled.TryGetValue(w.Key, out mods)) return mods;
            var all = w.Mods.Split('|');
            mods = all[UnityEngine.Random.Range(0, all.Length)];
            if (room.Mode.Duel || room.Match != null) room.Rolled[w.Key] = mods;
            return mods;
        }

        private void GiveKit(BasePlayer player, Room room)
        {
            StripAll(player);
            var kit = KitOf(room, player.userID);
            string key = kit.Guns[UnityEngine.Random.Range(0, kit.Guns.Count)];
            List<KitItem> edited;
            if (room.Match != null && _kits.TryGetValue(key, out edited)) { GiveEdited(player, room, key, edited); return; }
            string wears = kit.Armor != "auto" ? kit.Armor : room.ModeKey == "gungame" ? "roadsign" : ArmorFor(key);
            if (room.ModeKey == "gungame")
            {
                int level;
                room.Level.TryGetValue(player.userID, out level);
                key = GungameOrder[Mathf.Clamp(level, 0, GungameOrder.Length - 1)];
            }
            if (key == "knife") Give(player, "knife.combat", 1, player.inventory.containerBelt);
            else foreach (var part in key.Split('+'))
            {
                if (part == "shield") { Wear(player, Shield); continue; }
                var w = Weapons.FirstOrDefault(x => x.Key == part) ?? Weapons[0];
                string ammo = AmmoFor(w.Ammo, kit.Ammo);
                var gun = Gun(new[] { w.Item, kit.Mods ? Roll(room, w) : "" });
                var magazine = (gun?.GetHeldEntity() as BaseProjectile)?.primaryMagazine;
                if (magazine != null) magazine.ammoType = ItemManager.FindItemDefinition(ammo) ?? magazine.ammoType;
                if (gun != null && !gun.MoveToContainer(player.inventory.containerBelt)) gun.Remove();
                Give(player, ammo, w.AmmoAmount, player.inventory.containerMain);
            }
            var armor = Armors.FirstOrDefault(a => a.Key == wears) ?? Armors[0];
            foreach (var item in Clothes(armor, ArenaOf(room))) if (kit.Helmet == "armor" || !IsHelmet(item)) Wear(player, item);
            if (kit.Helmet != "armor" && kit.Helmet != "") Wear(player, kit.Helmet);
            // one stack of everything into the belt, what is left fills it up, the rest goes into the inventory
            bool walls = room.ModeKey != "gungame" && ArenaOf(room)?.Group != "facecheck";
            string supplies = armor.Supplies;
            if (kit.Syringes >= 0) supplies = Supply(supplies, "syringe.medical", kit.Syringes);
            if (kit.Bandages >= 0) supplies = Supply(supplies, "bandage", kit.Bandages);
            var pack = (supplies + (walls ? " " + armor.Walls : "")).Trim().Split(' ');
            var rest = new List<Item>();
            for (int i = 0; i + 1 < pack.Length; i += 2)
            {
                var def = ItemManager.FindItemDefinition(pack[i]);
                int left = int.Parse(pack[i + 1]);
                for (bool first = true; def != null && left > 0; first = false)
                {
                    var item = ItemManager.Create(def, Mathf.Min(left, def.stackable));
                    left -= item.amount;
                    if (!first || !item.MoveToContainer(player.inventory.containerBelt, -1, false)) rest.Add(item);
                }
            }
            foreach (var item in rest)
                if (!item.MoveToContainer(player.inventory.containerBelt, -1, false) && !item.MoveToContainer(player.inventory.containerMain)) item.Remove();
            if (room.Mode.Teams) Wear(player, room.Team.ContainsKey(player.userID) && room.Team[player.userID] == 1 ? "hat.cap" : "hat.beenie");
            Arrange(player);
            ArrangeBelt(player);
        }

        // ---------- own order of a kit: whatever a player moves around before the fight starts is kept for exactly this kit ----------

        private class Slot { public string Item; /* without its skin */ public int Amount, Pos; public bool Belt; }

        private Dictionary<ulong, Dictionary<string, List<Slot>>> _layouts = new Dictionary<ulong, Dictionary<string, List<Slot>>>();
        private readonly Dictionary<ulong, string> _kitOf = new Dictionary<ulong, string>();      // the kit a player got last: all its items

        private static List<Item> Carried(BasePlayer player) =>
            new[] { player.inventory.containerBelt, player.inventory.containerMain }.SelectMany(c => c.itemList.OrderBy(i => i.position)).ToList();

        private void KeepLayout(BasePlayer player)
        {
            string kit;
            if (!_kitOf.TryGetValue(player.userID, out kit)) return;
            Dictionary<string, List<Slot>> own;
            if (!_layouts.TryGetValue(player.userID, out own)) _layouts[player.userID] = own = new Dictionary<string, List<Slot>>();
            own[kit] = Carried(player).Select(i => new Slot { Item = (i.info.isRedirectOf ?? i.info).shortname, Amount = i.amount, Pos = i.position, Belt = i.parent == player.inventory.containerBelt }).ToList();
        }

        // ---------- loadouts: every kit of the matchmaking can be arranged in the lobby, admins change what is in it ----------

        private class KitItem { public string Item, Mods, Ammo; public int Amount, Box, Pos; }      // Box: 0 belt, 1 inventory, 2 worn. Mods null: rolled as usual

        private Dictionary<string, List<KitItem>> _kits = new Dictionary<string, List<KitItem>>();           // changed by an admin: kit -> everything in it
        private readonly Dictionary<ulong, Room> _loadout = new Dictionary<ulong, Room>();                    // who arranges a kit in the lobby, with a room that stands for the match

        private static ItemContainer BoxOf(BasePlayer player, int box) => box == 0 ? player.inventory.containerBelt : box == 1 ? player.inventory.containerMain : player.inventory.containerWear;

        private static string ModsOf(Item item) => item.contents == null ? "" : string.Join(" ", item.contents.itemList.Select(i => i.info.shortname));

        private void GiveEdited(BasePlayer player, Room room, string key, List<KitItem> edited)
        {
            var arena = ArenaOf(room);
            foreach (var k in edited)
            {
                if (arena?.Group == "facecheck" && (k.Item.StartsWith("wall.external") || k.Item.StartsWith("barricade."))) continue;
                var w = Weapons.FirstOrDefault(x => x.Item == k.Item);
                string name = k.Box == 2 ? Clothes(new Armor { Items = new[] { k.Item } }, arena)[0] : k.Item;
                var item = Gun(new[] { name, k.Mods ?? (w != null ? Roll(room, w) : "") });
                if (item == null) continue;
                var magazine = (item.GetHeldEntity() as BaseProjectile)?.primaryMagazine;
                if (magazine != null && k.Ammo != null) magazine.ammoType = ItemManager.FindItemDefinition(k.Ammo) ?? magazine.ammoType;
                item.amount = Mathf.Max(1, k.Amount);
                if (!item.MoveToContainer(BoxOf(player, k.Box), k.Pos, false) && !item.MoveToContainer(player.inventory.containerMain)) item.Remove();
            }
            if (room.Mode.Teams) Wear(player, TeamOf(room, player.userID) == 1 ? "hat.cap" : "hat.beenie");
            Arrange(player);
        }

        private static List<KitItem> KitFrom(BasePlayer player, Room room)
        {
            var list = new List<KitItem>();
            for (int box = 0; box < 3; box++)
                foreach (var item in BoxOf(player, box).itemList.OrderBy(i => i.position))
                {
                    var w = Weapons.FirstOrDefault(x => x.Item == item.info.shortname);
                    string mods = ModsOf(item), rolled;
                    // attachments nobody touched stay a matter of luck
                    bool same = w != null && room.Rolled.TryGetValue(w.Key, out rolled) && new HashSet<string>(rolled.Split(' ')).SetEquals(mods.Split(' '));
                    list.Add(new KitItem { Item = (item.info.isRedirectOf ?? item.info).shortname, Amount = item.amount, Box = box, Pos = item.position, Mods = same ? null : mods,
                        Ammo = (item.GetHeldEntity() as BaseProjectile)?.primaryMagazine?.ammoType?.shortname });
                }
            return list;
        }

        private void StopEditing(BasePlayer player)
        {
            if (_loadout.Remove(player.userID)) UiKit.Hide(player, ToolsUi);
        }

        private void EditLoadout(BasePlayer player, string key)
        {
            if (_roomOf.ContainsKey(player.userID)) { Refuse(player, "Leave the room first."); return; }
            if (Playlists.All(p => !p.Pool.Contains(key)) || player.IsDead()) return;
            ClearLobbyKit(player);
            var room = _loadout[player.userID] = new Room { ModeKey = "ranked", WeaponKey = key, Match = Playlists[0] };
            GiveKit(player, room);
            UiKit.Close(player);
            DrawTools(player, null);
            Reply(player, "Open the inventory and put everything where you want it, then save.", "info", UiKit.Build);
        }

        // save, reset, all (everybody gets it like this), normal (back to the built-in kit), done
        private void LoadoutAction(BasePlayer player, string action)
        {
            Room room, edit;
            _roomOf.TryGetValue(player.userID, out room);
            bool editing = _loadout.TryGetValue(player.userID, out edit), start = room?.Match != null && room.Paused && !room.Over;
            if (player.IsDead() || !editing && !start) { Refuse(player, "Only before the fight starts, or in the lobby."); return; }
            string kit;
            switch (action)
            {
                case "save":
                    if (editing && _kitOf.TryGetValue(player.userID, out kit) && Sorted(kit) != KitText(player)) { Refuse(player, AdminLevel(player.userID) > 0 ? "The content is different. Use \"Save for everyone\"." : "Something is missing or split. Press reset and try again."); return; }
                    KeepLayout(player);
                    SaveStats();
                    Reply(player, "Loadout saved, you get it like this from now on.", "check", UiKit.Success);
                    return;
                case "reset":
                    Dictionary<string, List<Slot>> own;
                    if (_layouts.TryGetValue(player.userID, out own) && _kitOf.TryGetValue(player.userID, out kit)) own.Remove(kit);
                    GiveKit(player, editing ? edit : room);
                    SaveStats();
                    Reply(player, "Loadout reset.", "repeat");
                    return;
                case "all":
                    if (!editing || AdminLevel(player.userID) == 0) return;
                    _kits[edit.WeaponKey] = KitFrom(player, edit);
                    break;
                case "normal":
                    if (!editing || AdminLevel(player.userID) == 0) return;
                    _kits.Remove(edit.WeaponKey);
                    GiveKit(player, edit);
                    break;
                case "done":
                    if (editing) GiveLobbyKit(player);
                    OpenMenu(player, "loadouts");
                    return;
                default: return;
            }
            Interface.Oxide.DataFileSystem.WriteObject("Lobby_Kits", _kits);
            Reply(player, WeaponName(edit.WeaponKey) + (action == "all" ? ": everybody gets this kit from the next round on." : ": back to the built-in kit."), "check", UiKit.Success);
        }

        // what is in belt and inventory, however it is split and ordered
        private static string KitText(BasePlayer player) => Sorted(string.Join(" ", Carried(player).Select(i => i.info.shortname + "*" + i.amount)));

        private static string Sorted(string kit) => string.Join(" ", kit.Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('*')).GroupBy(x => x[0]).OrderBy(g => g.Key)
            .Select(g => g.Key + "*" + g.Sum(x => int.Parse(x[1]))));

        // bottom left, usable while the inventory is open: leave, and before a fight or in the lobby the loadout
        private void DrawTools(BasePlayer player, Room room)
        {
            Room edit;
            bool editing = _loadout.TryGetValue(player.userID, out edit), start = room?.Match != null && room.Paused && !room.Over;
            if (room == null && !editing) { UiKit.Hide(player, ToolsUi); return; }
            bool admin = editing && AdminLevel(player.userID) > 0;
            float w = editing ? 396 : start ? 352 : 124, h = editing ? (admin ? 118 : 80) : 44;
            UiKit.Panel(player, ToolsUi, "Overlay", 0f, 0f, 18, 18, w, h, false, ui =>
            {
                if (!editing)
                {
                    if (start)
                    {
                        ui.Primary(ui.Root, 8, 7, 130, 30, "Save loadout", "lobby.ui kit save", UiKit.Success, "check", 12);
                        ui.Secondary(ui.Root, 144, 7, 92, 30, "Reset", "lobby.ui kit reset", "repeat", 12);
                    }
                    ui.Danger(ui.Root, w - 108, 7, 100, 30, "Leave", "lobby.ui leave");
                    return;
                }
                ui.Text(ui.Root, 14, 8, 370, 22, "Loadout: " + WeaponName(edit.WeaponKey), 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Primary(ui.Root, 10, 40, 140, 30, "Save for me", "lobby.ui kit save", UiKit.Success, "check", 12);
                ui.Secondary(ui.Root, 158, 40, 110, 30, "Reset", "lobby.ui kit reset", "repeat", 12);
                ui.Secondary(ui.Root, 276, 40, 110, 30, "Done", "lobby.ui kit done", null, 12);
                if (!admin) return;
                ui.Primary(ui.Root, 10, 78, 200, 30, "Save for everyone", "lobby.ui kit all", UiKit.Warn, "users", 12);
                ui.Secondary(ui.Root, 218, 78, 168, 30, "Built-in kit", "lobby.ui kit normal", null, 12);
            });
        }

        private void DrawLoadouts(UiKit.Ui ui, BasePlayer player)
        {
            ui.Header("Loadouts", AdminLevel(player.userID) > 0 ? "Pick a kit and arrange it. As admin you also change what is in it, for everyone: drag items in from F1 (/admin on)." : "Pick a kit, put everything where you want it and save. You get it like this in every match.", "lobby.ui tab match");
            var keys = Playlists.SelectMany(p => p.Pool).Distinct().ToList();
            const float w = 177, h = 112, gap = 14.75f;
            string list = ui.Scroll(28, 80, 960, 432, (keys.Count + 4) / 5 * (h + gap) - gap);
            for (int i = 0; i < keys.Count; i++)
            {
                var parts = keys[i].Split('+').Select(k => k == "shield" ? Shield : Weapons.First(x => x.Key == k).Item).ToList();
                string card = ui.CardTap(list, i % 5 * (w + gap), i / 5 * (h + gap), w, h, "lobby.ui loadout " + keys[i]);
                for (int n = 0; n < parts.Count; n++) ui.Item(card, parts[n], parts.Count == 1 ? 54 : 22 + n * 70, 8, 66);
                ui.Text(card, 8, 76, w - 16, 18, WeaponName(keys[i]), 13, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
                if (_kits.ContainsKey(keys[i])) ui.Text(card, 8, 93, w - 16, 14, "Changed by an admin", 10, UiKit.Ink(UiKit.Warn), TextAnchor.MiddleCenter);
            }
        }

        private void Arrange(BasePlayer player)
        {
            var items = Carried(player);
            string kit = _kitOf[player.userID] = string.Join(" ", items.Select(i => i.info.shortname + "*" + i.amount));
            Dictionary<string, List<Slot>> own;
            List<Slot> slots;
            if (!_layouts.TryGetValue(player.userID, out own) || !own.TryGetValue(kit, out slots)) return;
            ItemContainer belt = player.inventory.containerBelt, main = player.inventory.containerMain;
            foreach (var item in items) item.RemoveFromContainer();
            foreach (var slot in slots)
            {
                var item = items.FirstOrDefault(i => i.parent == null && i.info.shortname == slot.Item);
                if (item == null) continue;
                if (item.amount > slot.Amount) items.Add(item = item.SplitItem(slot.Amount));
                item.MoveToContainer(slot.Belt ? belt : main, slot.Pos, false);
            }
            // used up or thrown away before the start: it comes back wherever there is room
            foreach (var item in items.Where(i => i.parent == null && i.amount > 0))
                if (!item.MoveToContainer(belt) && !item.MoveToContainer(main)) item.Remove();
        }

        // ---------- own belt order: for every kit and every match, so it remembers what a slot is for (first gun, wall, healing), not the exact item ----------

        private class Belt
        {
            public string[] Slots = new string[BeltSlots];
            public HashSet<string> Bag = new HashSet<string>();     // moved out of the belt on purpose
        }

        private const int BeltSlots = 6;
        private Dictionary<ulong, Belt> _belts = new Dictionary<ulong, Belt>();
        private readonly Dictionary<ulong, string[]> _given = new Dictionary<ulong, string[]>();      // the belt as the player got it last
        private readonly Dictionary<ulong, List<string>> _spare = new Dictionary<ulong, List<string>>();      // and the inventory without ammo

        // "gun0" and "gun1" for the weapons of the kit, the name for everything else, null for a weapon that was picked up
        private string Role(BasePlayer player, Item item)
        {
            if (item == null) return null;
            var info = item.info.isRedirectOf ?? item.info;
            if (info.category != ItemCategory.Weapon) return info.shortname;
            string kit;
            if (!_kitOf.TryGetValue(player.userID, out kit)) return null;
            int n = kit.Split(' ').Select(x => x.Split('*')[0]).Where(x => KindOf(x) == ItemCategory.Weapon).ToList().IndexOf(info.shortname);
            return n < 0 ? null : "gun" + n;
        }

        private static ItemCategory? KindOf(string role) => role.StartsWith("gun") ? ItemCategory.Weapon : ItemManager.FindItemDefinition(role)?.category;

        private string[] BeltRoles(BasePlayer player) => Enumerable.Range(0, BeltSlots).Select(i => Role(player, player.inventory.containerBelt.GetSlot(i))).ToArray();

        private List<string> BagRoles(BasePlayer player) =>
            player.inventory.containerMain.itemList.Where(i => i.info.category != ItemCategory.Ammunition).Select(i => Role(player, i)).Where(r => r != null).ToList();

        // the player moved something: in the countdown, in the fight or in a private room
        private void CanMoveItem(Item item, PlayerInventory inventory, ItemContainerId target, int slot, int amount, ItemMoveModifier modifier)
        {
            var player = inventory?.baseEntity;
            if (item == null || player == null || !HasKit(player) || (item.parent != inventory.containerBelt && item.parent != inventory.containerMain)) return;
            NextTick(() => { if (player != null && !player.IsDestroyed && !player.IsDead() && HasKit(player)) KeepBelt(player); });
        }

        // not the lobby kit and not the stock of a build room
        private bool HasKit(BasePlayer player)
        {
            Room room;
            return _roomOf.TryGetValue(player.userID, out room) && room.Mode.Pvp && !room.Out.Contains(player.userID) && _given.ContainsKey(player.userID);
        }

        private void KeepBelt(BasePlayer player)
        {
            var now = BeltRoles(player).ToList();       // a list: Carbon's Contains for arrays fails on empty slots
            string[] given;
            if (now.All(r => r == null) || !_given.TryGetValue(player.userID, out given)) return;
            Belt own;
            if (!_belts.TryGetValue(player.userID, out own)) _belts[player.userID] = own = new Belt();
            var old = own.Slots;
            var bag = BagRoles(player);
            own.Bag.ExceptWith(now);
            own.Bag.UnionWith(bag.Where(r => !now.Contains(r) && bag.Count(x => x == r) > _spare[player.userID].Count(x => x == r)));     // more than the spare ones from the start
            for (int i = 0; i < BeltSlots; i++)
            {
                if (old[i] == null || now[i] == old[i] || own.Bag.Contains(old[i])) continue;
                // used up, or not in this kit and something else was put there for it: the slot stays reserved
                if ((now[i] == null || now[i] == given[i]) && old.Count(r => r == old[i]) > now.Count(r => r == old[i])) now[i] = old[i];
            }
            own.Slots = now.ToArray();
        }

        private void ArrangeBelt(BasePlayer player)
        {
            Belt own;
            if (_belts.TryGetValue(player.userID, out own)) SortBelt(player, own);
            _given[player.userID] = BeltRoles(player);
            _spare[player.userID] = BagRoles(player);
        }

        private void SortBelt(BasePlayer player, Belt own)
        {
            ItemContainer belt = player.inventory.containerBelt, main = player.inventory.containerMain;
            var before = belt.itemList.OrderBy(i => i.position).ToList();
            var free = Carried(player);
            var order = new Item[BeltSlots];
            System.Action<int, Item> take = (i, item) => { if (item != null) { order[i] = item; free.Remove(item); } };
            for (int i = 0; i < BeltSlots; i++) if (own.Slots[i] != null && Role(player, belt.GetSlot(i)) == own.Slots[i]) take(i, belt.GetSlot(i));
            for (int i = 0; i < BeltSlots; i++) if (own.Slots[i] != null && order[i] == null) take(i, free.FirstOrDefault(x => Role(player, x) == own.Slots[i]));
            for (int i = 0; i < BeltSlots; i++) if (own.Slots[i] != null && order[i] == null) take(i, free.FirstOrDefault(x => KindOf(own.Slots[i]) == x.info.category && !own.Bag.Contains(Role(player, x) ?? "")));
            for (int i = 0; i < BeltSlots; i++) if (order[i] == null) take(i, free.FirstOrDefault(x => before.Contains(x) && !own.Bag.Contains(Role(player, x) ?? "")));
            if (Enumerable.Range(0, BeltSlots).All(i => belt.GetSlot(i) == order[i])) return;
            foreach (var item in before.Concat(order.Where(x => x != null)).Distinct()) item.RemoveFromContainer();
            for (int i = 0; i < BeltSlots; i++) if (order[i] != null) order[i].MoveToContainer(belt, i, false);
            foreach (var item in before.Where(x => x.parent == null))
                if (!item.MoveToContainer(main) && !item.MoveToContainer(belt)) item.Remove();
        }

        // "item amount" pairs with another amount of one item
        private static string Supply(string pairs, string item, int amount)
        {
            var p = pairs.Split(' ').ToList();
            int i = p.IndexOf(item);
            if (i >= 0) p[i + 1] = amount.ToString(); else { p.Add(item); p.Add(amount.ToString()); }
            return string.Join(" ", p);
        }

        // a changed kit reaches everyone at once, without a new round
        private void Rekit(Room room)
        {
            if (!room.Mode.Pvp) return;
            foreach (var id in room.Players)
            {
                var p = BasePlayer.FindByID(id);
                if (p != null && !p.IsDead()) GiveKit(p, room);
            }
            RefreshHuds(room);
        }

        // in the snow people wear a jacket over the hoodie instead of the chest plate
        private static string[] Clothes(Armor armor, Arena arena)
        {
            if (arena == null || TerrainMeta.BiomeMap.GetBiomeMaxType(arena.Center) != TerrainBiome.ARCTIC) return armor.Items;
            return armor.Items.Select(i => i == "metal.plate.torso" || i == "roadsign.jacket" || i == "wood.armor.jacket" ? "jacket" : i).ToArray();
        }

        // only what fits on the body: a team hat does not go over a facemask and would lie in the inventory
        private static void Wear(BasePlayer player, string shortname)
        {
            var item = ItemManager.CreateByName(shortname, 1);
            if (item != null && !item.MoveToContainer(player.inventory.containerWear)) item.Remove();
        }

        private static void Give(BasePlayer player, string shortname, int amount, ItemContainer container)
        {
            var item = ItemManager.CreateByName(shortname, amount);
            if (item == null) return;
            if (!item.MoveToContainer(container) && !item.MoveToContainer(player.inventory.containerMain)) item.Remove();
        }

        // ---------- combat rules ----------

        private object OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            var victim = entity as BasePlayer;
            if (victim != null && !victim.IsNpc && !victim.IsBot)   // bots belong to LobbyTargets
            {
                Room room;
                bool inRoom = _roomOf.TryGetValue(victim.userID, out room);
                if (!inRoom) return true;   // the lobby is safe
                if (Raids(room)) return RaidDamage(room, entity, info);
                if (!room.Mode.Pvp || room.Paused || Outsider(room, info)) return true;
                var attacker = info?.InitiatorPlayer;
                if (attacker == null || attacker == victim) return null;   // falling, bleeding, own grenade
                if (attacker.IsNpc) return true;
                Room other;
                if (!_roomOf.TryGetValue(attacker.userID, out other) || other != room) return true;
                if (room.Mode.Teams && room.Team.ContainsKey(attacker.userID) && room.Team.ContainsKey(victim.userID) &&
                    room.Team[attacker.userID] == room.Team[victim.userID]) return true;
                return null;
            }
            foreach (var x in _rooms)
                if (Raids(x) && x.Players.Count > 0 && Covers(ArenaOf(x), entity.transform.position)) return RaidDamage(x, entity, info);
            // buildings, barricades, doors, barrels: only builders may break things on their own plot, and fighters the walls they put up
            if (entity is DecayEntity)
            {
                var fight = _rooms.FirstOrDefault(x => x.Placed.Contains(entity));
                if (fight != null) return Outsider(fight, info) ? (object)true : null;
                var pos = entity.transform.position;
                var attacker = info?.InitiatorPlayer;
                bool outside;
                if (attacker == null) return _arenas.Any(a => Covers(a, pos)) || entity.OwnerID != 0 && IslandOf(entity, out outside) != null ? (object)true : null;   // fire, decay, the turret of a neighbour
                if (!_roomOf.ContainsKey(attacker.userID)) return attacker.IsAdmin ? null : (object)true;
                return MayChange(attacker.userID, entity) ? null : (object)true;
            }
            return null;
        }

        // comes from a player of another room, or from his turret or trap
        private bool Outsider(Room room, HitInfo info)
        {
            ulong by = info?.InitiatorPlayer != null ? (ulong)info.InitiatorPlayer.userID : info?.Initiator != null ? info.Initiator.OwnerID : 0;
            Room other;
            return by != 0 && (!_roomOf.TryGetValue(by, out other) || other != room);
        }

        // AdminChatCommands and damage: may he change, paint or break this part? In a build room everything of its island, in a raid only the
        // things of his own team while it prepares
        private bool MayChange(ulong player, BaseEntity entity)
        {
            if (entity == null || entity.IsDestroyed) return false;
            Room room;
            if (!_roomOf.TryGetValue(player, out room)) return Find(player)?.IsAdmin ?? false;
            var arena = ArenaOf(room);
            if (arena == null || !Builds(room) || LobbyWorld?.Call("IsWorld", entity) is true) return false;
            ulong owner = entity.OwnerID;
            for (var up = entity.GetParentEntity(); up != null; up = entity.GetParentEntity()) { entity = up; if (owner == 0) owner = up.OwnerID; }
            var pos = entity.transform.position;
            if (Raids(room))
            {
                int mine, team;
                return InSquare(arena, pos, PlotHalf + PlotEdge) && room.Team.TryGetValue(player, out mine) && room.Team.TryGetValue(owner, out team) && mine == team;
            }
            if (arena.Lazy) return owner != 0 && (Covers(arena, pos) || owner == player && ForeignPlot(player, pos) == null);
            bool outside;
            return InSquare(arena, pos, PlotHalf + PlotEdge) || AtStation(arena, pos) || owner != 0 && IslandOf(entity, out outside) == arena;
        }

        // null = allowed. Nobody from outside takes part, the rest is up to RaidSim
        private object RaidDamage(Room room, BaseCombatEntity victim, HitInfo info)
        {
            var attacker = info?.InitiatorPlayer;
            Room other;
            if (attacker != null && RealPlayer(attacker) && (!_roomOf.TryGetValue(attacker.userID, out other) || other != room)) return true;
            // a builder's turret next to it. On the plot everything belongs to the raid, also the turret of somebody who has left
            if (attacker == null && info?.Initiator != null && !Covers(ArenaOf(room), info.Initiator.transform.position) && Outsider(room, info)) return true;
            return RaidSim == null ? true : RaidSim.Call("RaidDamage", room.Id, victim, info);
        }

        private static bool Covers(Arena a, Vector3 p) => a.Build && !a.Lazy ? InSquare(a, p, PlotHalf + 5f) || AtStation(a, p) : Vector3.Distance(p, a.Center) <= a.Radius + 5f;

        private static bool AtStation(Arena a, Vector3 p) => a.Station && p.x > a.Center.x + PlotHalf && p.x < a.Center.x + PlotHalf + StationReach && Mathf.Abs(p.z - a.Center.z) < StationSide;

        private static bool InSquare(Arena a, Vector3 p, float half) => Mathf.Abs(p.x - a.Center.x) <= half && Mathf.Abs(p.z - a.Center.z) <= half;

        private object CanBeWounded(BasePlayer player, HitInfo info)
        {
            Room room;
            return _roomOf.TryGetValue(player.userID, out room) && room.Mode.Pvp ? (object)false : null;
        }

        // a fight: high walls and barricades inside the arena, nothing else
        private bool CanWall(Room room, Construction prefab, Vector3 pos)
        {
            var a = ArenaOf(room);
            return a != null && !room.Over && (prefab.fullName.Contains("/wall.external.high") || prefab.fullName.Contains("/barricades/")) &&
                   Vector2.Distance(new Vector2(pos.x, pos.z), new Vector2(a.Center.x, a.Center.z)) <= a.Radius;
        }

        private void OnEntityBuilt(Planner planner, GameObject go)
        {
            var player = planner?.GetOwnerPlayer();
            var entity = go?.ToBaseEntity();
            Room room;
            if (player == null || entity == null || !_roomOf.TryGetValue(player.userID, out room) || !room.Mode.Pvp) return;
            entity.enableSaving = false;
            room.Placed.Add(entity);
            if (!room.Mode.Duel && room.Match == null) timer.Once(WallLife, () => { if (entity != null && !entity.IsDestroyed) entity.Kill(); });     // no rounds, so they would pile up
        }

        private static void ClearWalls(Room room)
        {
            foreach (var e in room.Placed) if (e != null && !e.IsDestroyed) e.Kill();
            room.Placed.Clear();
        }

        // builders build on their plot and beyond its edge, but not on the plots of others, in the arenas and the lobby (admins outside rooms may)
        private object CanBuild(Planner planner, Construction prefab, Construction.Target target)
        {
            var player = planner?.GetOwnerPlayer();
            return player == null ? null : BuildAt(player, prefab, target.entity != null ? target.entity.transform.position : target.position);
        }

        private object BuildAt(BasePlayer player, Construction prefab, Vector3 pos)
        {
            Room room;
            if (!_roomOf.TryGetValue(player.userID, out room)) return player.IsAdmin ? null : (object)false;
            var arena = ArenaOf(room);
            if (room.ModeKey != "build" && !Raids(room)) return CanWall(room, prefab, pos) ? null : (object)false;
            if (arena == null) return false;
            // in the raid everybody builds by the rules of the game: with the material from the boxes and where the cupboard lets him
            if (Raids(room) && !Builds(room) && room.Phase != "raid") { Refuse(player, "The raid is over."); return false; }
            bool inside = arena.Lazy ? Vector3.Distance(arena.Center, pos) <= arena.Radius : InSquare(arena, pos, PlotHalf);
            if (inside) return null;
            bool owned = false;
            string place = Raids(room) ? "" : Closed(player.userID, pos, out owned);
            if (place == null) return null;
            Refuse(player, Raids(room) ? "You can only build on the raid plot." : owned ? "This plot belongs to " + place + "." : "You cannot build here: " + place + ".");
            return false;
        }

        private void OnPlayerDeath(BasePlayer victim, HitInfo info)
        {
            if (victim == null || victim.IsNpc || victim.IsBot) return;
            Room room;
            if (!_roomOf.TryGetValue(victim.userID, out room)) return;
            if (Raids(room))
            {
                if (room.Phase != "raid") victim.inventory.Strip();      // in the raid the dead can be looted
                var by = info?.InitiatorPlayer;
                RaidSim?.Call("RaidDeath", room.Id, victim, by != null && by != victim && room.Players.Contains(by.userID) ? by : null);
                if (RaidSim?.Call("RaidHasBag", room.Id, victim) is true) { victim.ChatMessage("Pick a bed on the death screen."); return; }
                timer.Once(RespawnDelay, () => { if (victim != null && victim.IsConnected && victim.IsDead() && _roomOf.ContainsKey(victim.userID)) victim.Respawn(); });
                return;
            }
            if (room.ModeKey == "build") { Loadout?.Call("SaveBuild", victim); victim.inventory.Strip(); return; }      // comes back with everything
            if (!room.Mode.Pvp) return;
            victim.inventory.Strip();   // nothing to loot, nothing dropped
            var attacker = info?.InitiatorPlayer;
            Room other;
            bool kill = attacker != null && attacker != victim && !attacker.IsNpc && _roomOf.TryGetValue(attacker.userID, out other) && other == room;
            Count(room.Deaths, victim.userID);
            StatsOf(victim).Deaths++;
            if (kill)
            {
                Count(room.Kills, attacker.userID);
                StatsOf(attacker).Kills++;
                // the chat stays readable on the death screen
                victim.ChatMessage(UiKit.Plain(attacker.displayName) + " had " + Mathf.CeilToInt(attacker.health) + " HP left.");
                if (room.Match == null) OnKill(room, attacker, victim);
            }
            else if (room.Mode.Duel && room.Match == null) OnKill(room, OpponentOf(room, victim), victim);
            if (room.Match != null) { room.Out.Add(victim.userID); CheckRound(room, victim, kill ? attacker : null); }
            timer.Once(RespawnDelay, () =>
            {
                if (room.Over) return;      // the next match stands them up
                if (victim != null && victim.IsConnected && victim.IsDead() && _roomOf.ContainsKey(victim.userID)) victim.Respawn();
            });
            RefreshHuds(room);
        }

        private BasePlayer OpponentOf(Room room, BasePlayer player) =>
            room.Players.Where(id => id != player.userID).Select(BasePlayer.FindByID).FirstOrDefault(p => p != null);

        private void OnPlayerAttack(BasePlayer attacker, HitInfo info)
        {
            var victim = info?.HitEntity as BasePlayer;
            Room room, other;
            if (attacker == null || !RealPlayer(victim) || victim == attacker || !info.IsProjectile() || !_roomOf.TryGetValue(attacker.userID, out room) || !room.Mode.Pvp || room.Paused) return;
            if (!_roomOf.TryGetValue(victim.userID, out other) || other != room || (room.Mode.Teams && TeamOf(room, attacker.userID) == TeamOf(room, victim.userID))) return;
            var s = StatsOf(attacker);
            s.Hits++;
            if (info.isHeadshot) s.Heads++;
        }

        private static string Kd(Stats s) => (s.Kills / (float)Mathf.Max(1, s.Deaths)).ToString("0.00", CultureInfo.InvariantCulture);

        private static string HeadRate(Stats s) => s.Hits > 0 ? Mathf.RoundToInt(s.Heads * 100f / s.Hits) + "%" : "-";

        private static void Count(Dictionary<ulong, int> dict, ulong id)
        {
            int n;
            dict.TryGetValue(id, out n);
            dict[id] = n + 1;
        }

        private void OnKill(Room room, BasePlayer killer, BasePlayer victim)
        {
            if (killer == null) return;
            var mode = room.Mode;
            if (mode.Duel)
            {
                // a round: the winner scores, then both start fresh
                if (room.Players.IndexOf(killer.userID) % 2 == 0) room.ScoreA++; else room.ScoreB++;
                int best = Mathf.Max(room.ScoreA, room.ScoreB);
                room.Paused = true;
                KeepHealth(room);
                if (best >= room.Limit)
                {
                    var own = Settle(new List<ulong> { killer.userID }, new List<ulong> { victim.userID }, room.ModeKey == "ranked");
                    foreach (var p in new[] { killer, victim }) Reply(p, UiKit.Plain(killer.displayName) + " wins the match " + room.ScoreA + " : " + room.ScoreB + own[p.userID], "trophy", UiKit.Warn);
                    room.ScoreA = room.ScoreB = 0;
                }
                else Broadcast(room, UiKit.Plain(killer.displayName) + " takes the round, " + room.ScoreA + " : " + room.ScoreB, "flag", UiKit.Pvp);
                timer.Once(RoundPause, () => RestartRound(room));
                return;
            }
            if (mode.Teams)
            {
                int team;
                room.Team.TryGetValue(killer.userID, out team);
                if (team == 0) room.ScoreA++; else room.ScoreB++;
                if (room.Limit > 0 && Mathf.Max(room.ScoreA, room.ScoreB) >= room.Limit)
                    EndMatch(room, (room.ScoreA > room.ScoreB ? "Red" : "Blue") + " wins " + room.ScoreA + " : " + room.ScoreB);
                return;
            }
            if (room.ModeKey == "gungame")
            {
                int level;
                room.Level.TryGetValue(killer.userID, out level);
                if (level >= GungameOrder.Length - 1) { EndMatch(room, UiKit.Plain(killer.displayName) + " wins with the knife"); return; }
                room.Level[killer.userID] = level + 1;
                if (!killer.IsDead()) GiveKit(killer, room);
                Reply(killer, "Level " + (level + 2) + "/" + GungameOrder.Length + ": " + WeaponName(GungameOrder[level + 1]), "chevron-up", UiKit.Success);
                return;
            }
            int kills;
            room.Kills.TryGetValue(killer.userID, out kills);
            if (room.Limit > 0 && kills >= room.Limit) EndMatch(room, UiKit.Plain(killer.displayName) + " wins with " + kills + " kills");
        }

        // what the others had left is only told when the round is over
        private void KeepHealth(Room room)
        {
            room.Left.Clear();
            foreach (var id in room.Seats.Count > 0 ? room.Seats.Keys.ToList() : room.Players)
            {
                var p = room.Out.Contains(id) || !room.Players.Contains(id) ? null : Find(id);
                room.Left[id] = p == null || p.IsDead() ? 0 : Mathf.CeilToInt(p.health);
            }
        }

        private static string HealthText(int hp) => hp > 0 ? hp + " HP left" : "Dead";

        private static string WeaponName(string key) => key == "knife" ? "Knife" : string.Join(" + ", key.Split('+').Select(k => Weapons.FirstOrDefault(w => w.Key == k)?.Name ?? (k == "shield" ? "Shield" : k)));

        // counts the win and the loss; a rated fight also moves the rating, for teams by their average.
        // Returns what each of them reads, the own rating only
        private Dictionary<ulong, string> Settle(List<ulong> winners, List<ulong> losers, bool rated)
        {
            foreach (var id in winners) StatsOf(id).Wins++;
            foreach (var id in losers) StatsOf(id).Losses++;
            if (!rated || winners.Count == 0 || losers.Count == 0) return winners.Concat(losers).ToDictionary(id => id, id => "");
            float gap = (float)(losers.Average(id => StatsOf(id).Elo) - winners.Average(id => StatsOf(id).Elo));
            float surprise = 1f - 1f / (1f + Mathf.Pow(10f, gap / 400f));       // 0.5 = even, towards 1 = the weaker side won
            int win = Mathf.Clamp(Mathf.RoundToInt(WinK * surprise), MinWin, MaxWin), loss = Mathf.Clamp(Mathf.RoundToInt(LossK * surprise), MinLoss, MaxLoss);
            foreach (var id in winners) StatsOf(id).Elo += win;
            foreach (var id in losers) StatsOf(id).Elo = Mathf.Max(0, StatsOf(id).Elo - loss);
            SaveStats();
            return winners.Concat(losers).ToDictionary(id => id, id => ", ELO " + StatsOf(id).Elo + (winners.Contains(id) ? " (+" + win : " (-" + loss) + ")");
        }

        private void EndMatch(Room room, string message)
        {
            Broadcast(room, message + ". New match starts.", "trophy", UiKit.Warn);
            room.Paused = true;
            timer.Once(RoundPause + 1f, () =>
            {
                ResetScores(room);
                RestartRound(room);
            });
        }

        private void RestartRound(Room room)
        {
            if (room.Over) return;
            room.Paused = false;
            room.Left.Clear();
            room.Rolled.Clear();
            ClearWalls(room);
            room.Fresh = true;
            foreach (var id in room.Players.ToList())
            {
                var p = BasePlayer.FindByID(id);
                if (p != null && p.IsConnected) PutIntoArena(p, room);
            }
            room.Fresh = false;
            RefreshHuds(room);
        }

        // ---------- zones ----------
        // only players in no room: who walks into the ring just past half a grid from the lobby spawn goes back to it.
        // Anyone in noclip crosses the ring; landing beyond it is fine, so you can fly out and walk around there.
        // Players in a room are in their arena and never pulled back.
        private void LobbyFence()
        {
            if (_lobbySpawn == null) return;
            foreach (var player in BasePlayer.activePlayerList)
            {
                if (_roomOf.ContainsKey(player.userID) || player.IsDead() || player.IsSleeping() || player.IsFlying) continue;
                var d = player.transform.position - _lobbySpawn.Pos;
                d.y = 0f;
                float r = d.magnitude;
                if (r < LobbyRadius || r >= LobbyRadius + FenceWidth) continue;
                Reply(player, "The lobby ends here.");
                player.EnsureDismounted();
                Teleport(player, _lobbySpawn);
            }
        }

        private void ZoneTick()
        {
            foreach (var player in BasePlayer.activePlayerList)
            {
                if (_lobbySpawn == null || _roomOf.ContainsKey(player.userID) || player.IsDead() || player.IsSleeping()) continue;
                if (InLobby(player)) { var held = player.GetActiveItem(); if (held != null && held.hasCondition) held.condition = held.maxCondition; }
                if (!RealPlayer(player) || ReactionTrainer?.Call("InRange", (ulong)player.userID) is true) continue;
                KeyValuePair<float, Vector3> landing;
                if (_landing.TryGetValue(player.userID, out landing) && Time.realtimeSinceStartup < landing.Key) continue;      // the client still reports where it was before
                bool armed = _armed.Contains(player.userID);
                if (armed && !InLobby(player, LobbyRadius + FenceWidth)) { LeaveLobbyKit(player); Reply(player, "You left the lobby: its weapons stay there."); }
                else if (!armed && InLobby(player) && !player.IsFlying) GiveLobbyKit(player);       // back on the island
            }
            foreach (var room in _rooms.ToList())
            {
                if (room.Players.Count == 0) continue;
                var arena = ArenaOf(room);
                if (arena == null) continue;
                foreach (var id in room.Players.ToList())
                {
                    var p = BasePlayer.FindByID(id);
                    if (p == null || p.IsDead() || p.IsSleeping() || room.Out.Contains(id)) continue;
                    var pos = p.transform.position;
                    bool outside = room.Mode.Pvp
                        ? Vector2.Distance(new Vector2(pos.x, pos.z), new Vector2(arena.Center.x, arena.Center.z)) > arena.Radius + ZoneSlack
                        : !p.IsAdmin && (Raids(room) ? !InSquare(arena, pos, PlotHalf + 60f)
                            : InLobby(p) || _arenas.Any(a => !a.Build && ClaimOf(a) != null && Covers(a, pos)));       // builders go anywhere, only not into the lobby or a fight
                    if (!outside) continue;
                    Refuse(p, "Back to the arena.");
                    Teleport(p, SpawnFor(p, room));
                }
            }
        }

        // ---------- build islands: each belongs to one player, an invisible wall keeps everybody else out ----------

        private const string OwnerOnly = "Only the owner and his team get onto this plot.", OwnerLeft = "The owner has left this plot.";
        private const float WallGap = 11f;          // the wall stands where the island ends in the water

        // Island -> whose build stands there. Leaving saves the build and empties the island, the next island gets it back.
        // After a restart or a reload the entry is still there, and so is the build: its owner gets the same island again.
        private Dictionary<string, ulong> _owners = new Dictionary<string, ulong>();
        private Dictionary<string, bool> _found = new Dictionary<string, bool>();     // islands somebody got because his base stood there already (AdoptPlots); true = he has been there since
        private bool _swept;                                                 // the islands are checked, before that nobody gets a new one
        private Dictionary<string, HashSet<ulong>> _guests = new Dictionary<string, HashSet<ulong>>();      // who has built along on an island
        private HashSet<string> _raids = new HashSet<string>();              // a raid runs there or is being cleared away; saved, a crash leaves its bases behind
        private readonly Dictionary<string, float> _rests = new Dictionary<string, float>();       // a raid has just ended there: until when it is cleared away
        private readonly HashSet<uint> _deployed = new HashSet<uint>();      // prefabs that players put up
        private HashSet<ulong> _private = new HashSet<ulong>();              // owners who keep even their team out
        private readonly Dictionary<ulong, float> _wallTold = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, KeyValuePair<float, Vector3>> _landing = new Dictionary<ulong, KeyValuePair<float, Vector3>>();     // teleported a moment ago: until when, where to

        private void SavePlots()
        {
            Interface.Oxide.DataFileSystem.WriteObject("Lobby_Plots", _owners);
            Interface.Oxide.DataFileSystem.WriteObject("Lobby_FoundPlots", _found);
            Interface.Oxide.DataFileSystem.WriteObject("Lobby_PlotGuests", _guests);
            Interface.Oxide.DataFileSystem.WriteObject("Lobby_RaidPlots", _raids);
        }

        // the island this room builds on
        private string PlotOf(Room room)
        {
            var arena = room.ModeKey == "build" ? ArenaOf(room) : null;
            return arena == null || arena.Lazy ? null : arena.Key;
        }

        private void AddGuests(string plot, params ulong[] ids)
        {
            HashSet<ulong> guests;
            if (!_guests.TryGetValue(plot, out guests)) _guests[plot] = guests = new HashSet<ulong>();
            int was = guests.Count;
            guests.UnionWith(ids);
            if (guests.Count != was) SavePlots();
        }

        private List<BasePlayer> GuestsIn(Room room) => room.Players.Where(x => x != room.Owner).Select(Find).Where(x => x != null).ToList();

        // A guest who may not stay goes to a plot of his own, else to the lobby. kept = his bag and recording are saved already
        private void Expel(BasePlayer guest, string why, bool kept = false)
        {
            bool been;
            string home = PlotsOf(guest.userID).FirstOrDefault(k => !_found.TryGetValue(k, out been) || been);
            LeaveRoom(guest, home == null, kept, home != null);
            // a tick later: somebody may be about to join an empty room, and NewRoom would hand out that one a second time
            if (home != null) NextTick(() =>
            {
                if (guest == null || guest.IsDestroyed || Find(guest.userID) != guest || _roomOf.ContainsKey(guest.userID)) return;
                if (PlotsOf(guest.userID).Contains(home)) JoinBuild(guest, home);
                if (!_roomOf.ContainsKey(guest.userID)) ToLobby(guest);
            });
            Refuse(guest, why);
        }

        private void Free(string key)
        {
            _owners.Remove(key);
            _found.Remove(key);
            _guests.Remove(key);
        }

        // Saves and empties the islands of this player, except this one. null = all but the old bases he has not been to, they stay until he takes a new
        // island. false = one could not be saved: it stays his, and he gets no other
        // unseen = only the old bases he has not been to
        private bool GiveBack(BasePlayer player, string except, bool unseen = false)
        {
            if (_unloading) return false;
            // the one he is on comes last: when an old base cannot be saved he can stay there
            foreach (var old in _owners.Where(x => x.Value == player.userID && x.Key != except).Select(x => x.Key).OrderBy(x => { bool b; return _found.TryGetValue(x, out b) && !b ? 0 : 1; }).ToList())
            {
                bool been, found = _found.TryGetValue(old, out been);
                if (except == null && found && !been || unseen && !(found && !been)) continue;
                if (!GiveBackOne(player, old, found, been)) return false;
            }
            return true;
        }

        private bool GiveBackOne(BasePlayer player, string old, bool found, bool been)
        {
            var was = _plots.FirstOrDefault(a => a.Key == old);
            // teammates who build there without him; those in the same room with him are up to the caller
            Room on, his;
            on = was == null ? null : ClaimOf(was);
            var guests = on == null || _roomOf.TryGetValue(player.userID, out his) && his == on ? new List<BasePlayer>() : GuestsIn(on);
            foreach (var guest in guests) KeepIsland(guest);
            if (was != null && !(PlotTools?.Call("PlotLeft", player, old, was.Center, PlotHalf, found, been) is true))
            {
                Refuse(player, "Your build on " + was.Name + " could not be saved, so it stays there for you.");
                return false;
            }
            Free(old);
            SavePlots();
            foreach (var guest in guests) Expel(guest, OwnerLeft, true);
            return true;
        }

        // ---------- several plots of one player ----------

        private const int MaxPlots = 3;             // the map has only a few flat islands

        private List<string> PlotsOf(ulong id) => _owners.Where(x => x.Value == id).Select(x => x.Key).OrderBy(k => k, System.StringComparer.Ordinal).ToList();

        // one more would be too many
        private bool TooMany(BasePlayer player, Arena wanted)
        {
            bool b;
            if (wanted.Lazy || PlotsOf(player.userID).Where(k => k == wanted.Key || !_found.TryGetValue(k, out b) || b).Count(k => k != wanted.Key) < MaxPlots) return false;
            Refuse(player, "You have " + MaxPlots + " plots already. /plots shows them, /plots free 1 saves one and gives it back.");
            return true;
        }

        [ChatCommand("plots")]
        private void CmdPlots(BasePlayer player, string command, string[] args)
        {
            if (!InBuildRoom(player)) { Refuse(player, "You are not on a build island. Pick a biome, or /home."); return; }
            var mine = PlotsOf(player.userID);
            string here = PlotOf(_roomOf[player.userID]), word = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            int n;
            if (word == "new")
            {
                // the same kind of island as here if there is one
                var now = _plots.FirstOrDefault(a => a.Key == here);
                var next = _plots.Where(a => a.Category == "Biome" && !_owners.ContainsKey(a.Key) && ClaimOf(a) == null && MayTake(a, player.userID)).OrderBy(a => now != null && BiomeOf(a) == BiomeOf(now) ? 0 : 1).FirstOrDefault();
                if (next == null) Refuse(player, "All plots are taken right now."); else JoinBuild(player, next.Key);
                return;
            }
            if (word == "free" && args.Length == 2 && int.TryParse(args[1], out n) && n >= 1 && n <= mine.Count)
            {
                string key = mine[n - 1];
                if (key == here) { Refuse(player, "You are on this plot. Go to another one first: /home <number>"); return; }
                bool been, found = _found.TryGetValue(key, out been);
                if (GiveBackOne(player, key, found, been)) Reply(player, _plots.First(a => a.Key == key).Name + " is saved and free again. Your build comes back when you pick that island.", "check", UiKit.Success);
                RefreshPages();
                return;
            }
            SendReply(player, "<color=#ffcc00>Your plots</color> (" + mine.Count + " of " + MaxPlots + ")\n" + string.Join("\n", mine.Select((k, i) => i + 1 + "  " + _plots.First(a => a.Key == k).Name + (k == here ? "  <color=#7ed957>you are here</color>" : ""))) +
                "\n<color=#ffd966>/home 2</color>  go there, or just fly over  ·  <color=#ffd966>/plots new</color>  one more  ·  <color=#ffd966>/plots free 2</color>  save it and give it back\nEvery plot has its own grade, skin, symmetry and other build settings.");
        }

        // he flew over to another plot of his or of a teammate: from now on that one is the one he builds on, with his settings for it
        private void Cross(BasePlayer player)
        {
            Room room;
            ulong holder;
            if (!_roomOf.TryGetValue(player.userID, out room) || room.ModeKey != "build" || _landing.ContainsKey(player.userID) && Time.realtimeSinceStartup < _landing[player.userID].Key) return;
            var p = player.transform.position;
            Arena to = null;
            foreach (var a in _plots) if (InSquare(a, p, PlotHalf)) { to = a; break; }
            if (to == null || to.Key == room.ArenaKey || !_owners.TryGetValue(to.Key, out holder) || holder != player.userID && !TeamMay(player, holder)) return;
            var next = ClaimOf(to);
            if (next != null && (PlotOf(next) == null || next.Players.Count >= next.Max)) return;
            BaseManager?.Call("BuildLeft", player);
            room.Players.Remove(player.userID);         // whoever else builds there stays
            if (room.Players.Count == 0) { room.Owner = 0; room.ArenaKey = null; }
            if (next == null)
            {
                next = NewRoom();
                next.ModeKey = "build";
                next.Max = next.Mode.Max;
                next.Limit = next.Mode.Limit;
                next.Owner = holder;
                next.ArenaKey = to.Key;
            }
            next.Players.Add(player.userID);
            _roomOf[player.userID] = next;
            if (holder != player.userID) AddGuests(to.Key, player.userID);
            else if (_found.ContainsKey(to.Key)) { _found[to.Key] = true; SavePlots(); }
            AdminChatCommands?.Call("PlotEntered", player, to.Key, holder);
            BaseManager?.Call("BuildEntered", player);
            Reply(player, "Now building on " + to.Name + (holder == player.userID ? "" : ", the plot of " + UiKit.Plain(NameOf(holder))) + ", with your settings for this plot.", "check", UiKit.Success);
            RefreshHuds(room);
            RefreshHuds(next);
            RefreshPages();
        }

        // gives back the old bases he does not want and takes this one
        private void TakePlot(BasePlayer player, string key)
        {
            if (!GiveBack(player, key, true)) return;
            if (!_owners.ContainsKey(key))
            {
                var held = PlotsOf(player.userID);
                _guests.Remove(key);
                _owners[key] = player.userID;        // first: what comes back beyond the edge belongs to this island
                if (!(PlotTools?.Call("PlotTaken", player, key, _plots.First(a => a.Key == key).Center, PlotHalf, held) is true))
                {
                    Free(key);
                    Refuse(player, "Your last build could not be put back. It is still saved.");
                }
            }
            if (_found.ContainsKey(key)) _found[key] = true;
            Room room;
            if (_roomOf.TryGetValue(player.userID, out room) && room.Players.Count > 1) AddGuests(key, room.Players.ToArray());      // they came along from the last one
            SavePlots();
        }

        // what a player has put up, without what hangs on something else. The self-checks leave parts with made-up owners
        private bool Built(BaseEntity e) => e != null && e.OwnerID != 0 && (e.OwnerID.IsSteamId() || _bots.ContainsKey(e.OwnerID)) && !e.IsDestroyed && !(e is BoatBuildingBlock) && !(e is BaseVehicle) &&
            (e is BuildingBlock || e is GrowableEntity || _deployed.Contains(e.prefabID)) && !e.HasParent();

        // The island a part belongs to. Beyond every plot (outside): the nearest island that its builder owns or has built
        // along on, else the nearest one. Not where he is right now: that changes, and the part would move to another island with him.
        // Null = none: lobby, arenas, caves, and what an admin builds far out on the map
        private Arena IslandOf(BaseEntity e, out bool outside)
        {
            var p = e.transform.position;
            outside = false;
            foreach (var a in _plots) if (InSquare(a, p, PlotHalf + PlotEdge)) return a;
            outside = true;
            if (InLobby(e, LobbyRadius + FenceWidth)) return null;
            Arena near = null, own = null;
            float best = float.MaxValue, bestOwn = float.MaxValue;
            foreach (var a in _arenas)
            {
                float d = Flat(p, a.Center);
                if (!a.Build && d <= a.Radius + 5f || a.Lazy && a.Build && Covers(a, p)) return null;
                if (!a.Build) continue;
                if (d < best) { best = d; near = a; }
                ulong holder;
                HashSet<ulong> guests;
                if (d < bestOwn && (_owners.TryGetValue(a.Key, out holder) && holder == e.OwnerID || _guests.TryGetValue(a.Key, out guests) && guests.Contains(e.OwnerID))) { bestOwn = d; own = a; }
            }
            var island = own ?? near;
            // farther out an admin builds on the map, also when he has a plot
            return island == null || island.Lazy || AdminLevel(e.OwnerID) > 0 && !InSquare(island, p, PlotHalf + AdminReach) ? null : island;
        }

        private static float Flat(Vector3 a, Vector3 b) => new Vector2(a.x - b.x, a.z - b.z).magnitude;

        // BaseManager and PlotTools: the parts of this island beyond its edge. plot = what BuildPlot returns
        private HashSet<BaseEntity> OutsideParts(Vector4 plot)
        {
            var set = new HashSet<BaseEntity>();
            var island = _plots.FirstOrDefault(a => Flat(a.Center, plot) < 1f);
            if (island == null) return set;
            foreach (var n in BaseNetworkable.serverEntities)
            {
                var e = n as BaseEntity;
                bool outside;
                if (Built(e) && IslandOf(e, out outside) == island && outside) set.Add(e);
            }
            return set;
        }

        // BaseManager: null = this player may build there, else whose plot or which place it is
        private string ForeignPlot(ulong player, Vector3 at) { bool owned; return Closed(player, at, out owned); }

        private string Closed(ulong player, Vector3 at, out bool owned)
        {
            owned = false;
            Room room;
            _roomOf.TryGetValue(player, out room);
            if (_lobbySpawn != null && Flat(at, _lobbySpawn.Pos) <= LobbyRadius + FenceWidth) return "lobby";
            foreach (var a in _arenas)
            {
                if (room != null && room.ArenaKey == a.Key) continue;
                bool here = !a.Build ? Flat(at, a.Center) <= a.Radius + FightGap : a.Lazy ? Covers(a, at) : InSquare(a, at, PlotHalf + (_raids.Contains(a.Key) ? FightGap : WallGap)) || AtStation(a, at);
                if (!here) continue;
                ulong holder;
                if (!a.Build || !_owners.TryGetValue(a.Key, out holder)) return a.Name;       // also a raid, a cave, and an island nobody has picked
                if (holder == player) continue;
                owned = true;
                return NameOf(holder);
            }
            return null;
        }

        // Bases from before the islands had owners, and worlds saved at another moment than the list: where something stands that nobody
        // owns, or not a single part of the owner and his guests, the island goes to whoever built most of it. So nothing built is ever cleared unsaved.
        // Returns the islands on which anything stands
        private HashSet<string> AdoptPlots()
        {
            var parts = new Dictionary<Arena, Dictionary<ulong, int>>();
            foreach (var n in BaseNetworkable.serverEntities)
            {
                var e = n as BaseEntity;
                bool outside;
                var a = Built(e) ? IslandOf(e, out outside) : null;
                if (a == null) continue;
                Dictionary<ulong, int> by;
                if (!parts.TryGetValue(a, out by)) parts[a] = by = new Dictionary<ulong, int>();
                Count(by, e.OwnerID);
            }
            bool changed = false;
            foreach (var x in parts)
            {
                ulong holder;
                HashSet<ulong> guests;
                _guests.TryGetValue(x.Key.Key, out guests);
                if (ClaimOf(x.Key) != null || Resting(x.Key) || _owners.TryGetValue(x.Key.Key, out holder) && x.Value.Keys.Any(id => id == holder || guests != null && guests.Contains(id))) continue;
                var most = x.Value.OrderByDescending(y => y.Value).First();
                Free(x.Key.Key);
                _owners[x.Key.Key] = most.Key;
                _found[x.Key.Key] = false;
                changed = true;
                Puts(x.Key.Name + ": " + x.Value.Values.Sum() + " parts without an owner, now the plot of " + NameOf(most.Key));
            }
            if (changed) SavePlots();
            return new HashSet<string>(parts.Keys.Select(a => a.Key));
        }

        private void SweepPlots()
        {
            if (BaseManager == null) { timer.Once(10f, SweepPlots); return; }
            // a raid the server did not survive: its bases belong to nobody, and nothing else stood there before
            foreach (var a in _plots.Where(a => _raids.Contains(a.Key) && ClaimOf(a) == null && !_rests.ContainsKey(a.Key)))
                if (_owners.ContainsKey(a.Key) || BaseManager.Call("PlotClear", null, a.Center, PlotHalf) is int) _raids.Remove(a.Key);
            var built = AdoptPlots();
            // the world is older than the list: the island stands empty, so let its owner claim it anew and get the save back
            foreach (var a in _plots.Where(a => _owners.ContainsKey(a.Key) && !built.Contains(a.Key) && ClaimOf(a) == null).ToList()) Free(a.Key);
            SavePlots();
            // nothing of a player stands on the rest, only cars and things on the ground
            foreach (var a in _plots.Where(a => !_owners.ContainsKey(a.Key) && !built.Contains(a.Key) && ClaimOf(a) == null && !Resting(a))) BaseManager?.Call("PlotClear", null, a.Center, PlotHalf);
            _swept = true;
        }

        private void OnNewSave(string filename)
        {
            _owners.Clear();            // a new map: the builds come back from their saves
            _found.Clear();
            _guests.Clear();
            _raids.Clear();
            SavePlots();
        }

        // the next free island of this kind; who already has one there goes back to it
        private void JoinBiome(BasePlayer player, string biome)
        {
            var all = _plots.Where(a => BiomeOf(a) == biome).ToList();
            ulong holder;
            var parked = PlotTools?.Call("ParkedOn", player) as string[] ?? new string[0];
            var plot = all.FirstOrDefault(a => _owners.TryGetValue(a.Key, out holder) && holder == player.userID) ?? all.FirstOrDefault(a => parked.Contains(a.Key) && ClaimOf(a) == null && MayTake(a, player.userID)) ?? all.FirstOrDefault(a => ClaimOf(a) == null && MayTake(a, player.userID));
            if (plot == null) { Refuse(player, "All these plots are taken right now, pick another biome."); return; }
            JoinBuild(player, plot.Key);
        }

        // "build_snow3" of map v4, "build_schnee" of v3
        private static string BiomeOf(Arena a)
        {
            if (!a.Key.StartsWith("build_")) return null;
            string name = a.Key.Substring(6).TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
            switch (name)
            {
                case "wiese": case "wald": return "grass";
                case "wueste": case "steine": return "desert";
                case "schnee": return "snow";
                case "dschungel": return "jungle";
                default: return name;
            }
        }

        private bool MayEnter(BasePlayer player, string plot)
        {
            ulong owner;
            if (plot == null || player.IsAdmin) return true;
            if (!_owners.TryGetValue(plot, out owner)) return false;
            return owner == player.userID || TeamMay(player, owner);
        }

        // the team of the owner may in and build along, unless he has switched "Private plot" on
        private bool TeamMay(BasePlayer player, ulong owner) => !_private.Contains(owner) && player.Team != null && player.Team.members.Contains(owner) && player.Team.members.Contains(player.userID);

        // Ten times a second: who has come through the wall of a foreign island stands in front of it again. A real wall is not
        // possible, the client only collides with what it can see.
        private void Wall(BasePlayer player)
        {
            if (player == null || player.IsDead() || player.IsSleeping()) return;
            Room room;
            // out of the team, or the plot became private, while he builds there
            if (_roomOf.TryGetValue(player.userID, out room) && PlotOf(room) != null && room.Owner != player.userID && !MayEnter(player, PlotOf(room)))
            {
                Expel(player, _private.Contains(room.Owner) ? "This plot is private now." : "You are not in the team of this plot any more.");
                return;
            }
            Cross(player);
            if (player.IsAdmin) return;
            var p = player.transform.position;
            Arena a = null;
            foreach (var x in _plots) if (InSquare(x, p, PlotHalf + WallGap) || AtStation(x, p)) { a = x; break; }
            if (a == null) return;
            if (_roomOf.TryGetValue(player.userID, out room) && room.ArenaKey == a.Key) return;
            // The client still reports its old place for a moment after a teleport, and that may be the island he has just given
            // back. Pushing him out there would undo the teleport, so he goes on to where he was sent.
            KeyValuePair<float, Vector3> landing;
            if (_landing.TryGetValue(player.userID, out landing) && Time.realtimeSinceStartup < landing.Key) { player.Teleport(landing.Value); return; }
            if (MayEnter(player, a.Key)) return;
            float dx = p.x - a.Center.x, dz = p.z - a.Center.z, out1 = PlotHalf + WallGap + 1f;
            if (AtStation(a, p) && dx > PlotHalf + WallGap) dz = (dz < 0f ? -1f : 1f) * (StationSide + 1f);
            else if (Mathf.Abs(dx) > Mathf.Abs(dz) && !(a.Station && dx > 0f && Mathf.Abs(dz) < StationSide)) dx = dx < 0f ? -out1 : out1;
            else dz = dz < 0f ? -out1 : out1;
            player.EnsureDismounted();
            if (player.HasParent()) player.SetParent(null, true, true);
            var to = new Vector3(a.Center.x + dx, 0f, a.Center.z + dz);
            to.y = Mathf.Max(p.y, 0.5f, TerrainMeta.HeightMap.GetHeight(to) + 0.2f);      // map v3 has hills around the plots
            player.Teleport(to);
            float told;
            if (_wallTold.TryGetValue(player.userID, out told) && Time.realtimeSinceStartup < told) return;
            _wallTold[player.userID] = Time.realtimeSinceStartup + 4f;
            Refuse(player, OwnerOnly);
        }

        // for PlotTools and others: key, centre and half size of the island this player builds on, may he change the plot, is it private, who is in, the owner,
        // is it an old base with a save of its own; null = not on an island
        private object[] PlotInfo(BasePlayer player)
        {
            Room room;
            if (player == null || !_roomOf.TryGetValue(player.userID, out room) || room.ModeKey != "build") return null;
            var arena = ArenaOf(room);
            return arena == null || arena.Lazy ? null : new object[] { arena.Key, arena.Center, PlotHalf, room.Owner == player.userID || MayEnter(player, arena.Key), _private.Contains(room.Owner), room.Players.ToList(), room.Owner, _found.ContainsKey(arena.Key) };
        }

        // for PlotTools: key -> middle of every island, w = 1 while a raid runs there, -1 = without a boat station
        private Dictionary<string, Vector4> BuildIslands() => _plots.ToDictionary(a => a.Key, a =>
        {
            var claim = ClaimOf(a);
            return new Vector4(a.Center.x, a.Center.y, a.Center.z, claim != null && claim.ModeKey != "build" ? 1f : a.Station ? 0f : -1f);
        });

        private void RefreshHud(BasePlayer player) => ShowHud(player);

        private bool SetPlotPrivate(BasePlayer player, bool on)
        {
            var plot = PlotInfo(player);
            if (plot == null) return false;
            ulong owner = (ulong)plot[6];
            if (owner != player.userID && !player.IsAdmin) return false;
            if (on) _private.Add(owner); else _private.Remove(owner);       // Wall sends the guests away
            Interface.Oxide.DataFileSystem.WriteObject("Lobby_PrivatePlots", _private);
            RefreshPages();
            return true;
        }

        // RCON self-check with three people without admin rights: wall, team, and a build and its bag that move along. Nobody may build meanwhile
        [ConsoleCommand("lobby.plottest")]
        private void CmdPlotTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var inWall = _arenas.Where(a => !a.Build).SelectMany(a => a.Spawns.Concat(a.A).Concat(a.B)).Concat(new[] { _lobbySpawn }).Count(s => _arenas.Any(x => x.Build && !x.Lazy && (InSquare(x, s.Pos, PlotHalf + WallGap) || AtStation(x, s.Pos))));
            if (inWall > 0) { Puts("plottest: " + inWall + " spawns lie behind a plot wall"); return; }
            if (!_swept) { Puts("plottest: the islands are not checked yet, try again in a few seconds"); return; }
            // any two biomes with a free island: map v3 has only one or two of each
            var places = _plots.Where(a => BiomeOf(a) != null && ClaimOf(a) == null && !_owners.ContainsKey(a.Key)).Select(BiomeOf).Distinct().Take(2).ToArray();
            if (places.Length < 2) { Puts("plottest: needs a free plot in two biomes"); return; }
            var problems = new List<string>();
            var bots = new List<BasePlayer>();
            for (int i = 0; i < 3; i++)
            {
                var b = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", new Vector3(0f, 700f, 0f)) as BasePlayer;
                b.enableSaving = false;
                b.userID = 9100UL + (ulong)i;
                b.UserIDString = b.userID.ToString();
                b.displayName = "Plot " + i;
                b.Spawn();
                bots.Add(b);
                _bots[b.userID] = b;
                RelationshipManager.ServerInstance.playerToTeam.Remove(b.userID);
            }
            System.Action forget = () => { foreach (var b in bots) foreach (var plugin in new[] { Loadout, BaseManager, PlotTools }) plugin?.Call("ForgetTester", (ulong)b.userID); };
            forget();
            BasePlayer host = bots[0], mate = bots[1], stranger = bots[2];
            var team = RelationshipManager.ServerInstance.CreateTeam();
            team.AddPlayer(host);
            team.AddPlayer(mate);
            System.Func<BasePlayer, Arena> at = b => { Room r; return _roomOf.TryGetValue(b.userID, out r) ? ArenaOf(r) : null; };
            System.Func<BasePlayer, Arena, bool> pushed = (b, a) => { _landing.Remove(b.userID); b.Teleport(a.Center + new Vector3(20f, 3f, -60f)); Wall(b); return !InSquare(a, b.transform.position, PlotHalf + WallGap) && !AtStation(a, b.transform.position); };
            System.Func<Arena, int> parts = a => BaseNetworkable.serverEntities.OfType<DecayEntity>().Count(e => !e.IsDestroyed && !(e is BoatBuildingStation) && InSquare(a, e.transform.position, PlotHalf));
            System.Func<string, int, int> carries = (item, slot) => { var i = host.inventory.containerMain.GetSlot(slot); return i != null && i.info.shortname == item ? i.amount : 0; };
            System.Func<BasePlayer, Vector3, BuildingBlock> found = (b, spot) =>
            {
                var block = GameManager.server.CreateEntity("assets/prefabs/building core/foundation/foundation.prefab", spot) as BuildingBlock;
                block.OwnerID = b.userID;
                block.grounded = true;
                block.Spawn();
                block.AttachToBuilding(BuildingManager.server.NewBuildingID());
                return block;
            };
            System.Func<BasePlayer, Vector3, bool> may = (b, spot) => !(BuildAt(b, null, spot) is bool);
            var beyond = new Vector3(-PlotHalf - 20f, 0.5f, 7f);
            BuildingBlock far = null;
            Arena snow = null, desert = null;       // the two places, whatever biomes they are
            System.Action[] steps =
            {
                () =>
                {
                    JoinBiome(host, places[0]);
                    snow = at(host);
                    if (snow == null || BiomeOf(snow) != places[0] || !_owners.ContainsKey(snow.Key)) throw new System.Exception("no plot in the first biome");
                    if (host.IsAdmin) problems.Add("a builder counts as admin");
                    var belt = host.inventory.containerBelt;
                    if (belt.GetSlot(0)?.info.shortname != "building.planner" || belt.GetSlot(1)?.info.shortname != "hammer" || host.inventory.containerMain.itemList.Any(i => i.position < MainSlots)) problems.Add("the first inventory is not just plan and hammer");
                    if (!pushed(stranger, snow)) problems.Add("somebody gets through the wall");
                    stranger.Teleport(snow.Center + new Vector3(PlotHalf + 30f, 2f, 5f));
                    Wall(stranger);
                    if (AtStation(snow, stranger.transform.position)) problems.Add("somebody gets to the boat station");
                    host.Teleport(snow.Center + Vector3.up * 3f);
                    Wall(host);
                    if (!InSquare(snow, host.transform.position, PlotHalf)) problems.Add("the owner bounces off his own wall");
                    var empty = _plots.First(a => BiomeOf(a) == places[1] && !_owners.ContainsKey(a.Key));
                    if (!pushed(host, empty)) problems.Add("somebody gets onto an empty plot without picking it");
                    if (pushed(mate, snow)) problems.Add("the team does not get onto the plot");
                    if (SetPlotPrivate(stranger, true) || !SetPlotPrivate(host, true) || !pushed(mate, snow)) problems.Add("a private plot lets the team in");
                    if (JoinRoom(stranger, _roomOf[host.userID]) || JoinRoom(mate, _roomOf[host.userID])) problems.Add("somebody joins a closed plot from the list");
                    if (!SetPlotPrivate(host, false) || !pushed(stranger, snow) || pushed(mate, snow)) problems.Add("open for the team does not mean the team only");
                    if (!JoinRoom(mate, _roomOf[host.userID])) problems.Add("the team cannot build along");
                    if (!(bool)PlotInfo(mate)[3] || SetPlotPrivate(mate, true)) problems.Add("the team cannot change the plot, or closes it for its owner");
                    // out of the team while he stands there: he goes, and does not get back in
                    team.RemovePlayer(mate.userID);
                    if ((bool)PlotInfo(mate)[3]) problems.Add("who has left the team may still change the plot");
                    Wall(mate);
                    if (at(mate) != null || may(mate, snow.Center) || !pushed(mate, snow) || JoinRoom(mate, _roomOf[host.userID])) problems.Add("who has left the team stays on the plot");
                    mate.currentTeam = 0UL;        // the game clears this for connected players only, not for a bot
                    team.AddPlayer(mate);
                    if (!JoinRoom(mate, _roomOf[host.userID])) problems.Add("back in the team he does not get in");
                    SetPlotPrivate(host, true);
                    Wall(mate);
                    if (at(mate) != null) problems.Add("the guest stays on a plot that became private");
                    SetPlotPrivate(host, false);
                    if (!JoinRoom(mate, _roomOf[host.userID])) problems.Add("the open plot does not let him in again");

                    found(host, snow.Center + new Vector3(12f, 0.5f, 7f));
                    // beyond the edge: his, but not on the plots of others, in the lobby or an arena, and never in a raid
                    if (!may(host, snow.Center + beyond)) problems.Add("nobody builds beyond the edge of his plot");
                    if (ForeignPlot(host.userID, snow.Center + beyond) != null) problems.Add("the place beyond the edge counts as " + ForeignPlot(host.userID, snow.Center + beyond));
                    _owners[empty.Key] = stranger.userID;
                    bool owned;
                    if (may(host, empty.Center) || Closed(host.userID, empty.Center, out owned) == null || !owned) problems.Add("somebody builds on the plot of another");
                    _owners.Remove(empty.Key);
                    if (may(host, _lobbySpawn.Pos) || may(host, _arenas.First(a => !a.Build).Center)) problems.Add("somebody builds in the lobby or an arena");
                    var raid = new Room { ModeKey = "raid", ArenaKey = snow.Key, Phase = "raid", Owner = stranger.userID };
                    _roomOf[stranger.userID] = raid;
                    ServerUsers.Set(stranger.userID, ServerUsers.UserGroup.Owner, stranger.displayName, "plottest");
                    try { foreach (var p in new[] { "Loadout", "Summon", "MlrsBattery" }) if (plugins.Find(p)?.Call("MayUse", stranger) is true) problems.Add(p + " helps a switched-off admin in a raid"); }
                    finally { ServerUsers.Remove(stranger.userID); }
                    if (!may(stranger, snow.Center) || may(stranger, snow.Center + beyond)) problems.Add("a raid is not limited to its plot");
                    _roomOf.Remove(stranger.userID);
                    far = found(host, snow.Center + beyond);
                    var outside = OutsideParts((Vector4)BuildPlot(host));
                    if (outside.Count != 1 || !outside.Contains(far) || OutsideParts(empty.Center).Contains(far)) problems.Add("the part beyond the edge is not found: " + outside.Count);
                    if (!MayChange(host.userID, far) || !MayChange(mate.userID, far) || MayChange(stranger.userID, far)) problems.Add("the wrong people may change a part beyond the edge");
                    // far out: still his, but what an admin builds there belongs to the map, also when he has a plot
                    var spots = from r in Enumerable.Range(0, 20) from way in new[] { Vector3.left, Vector3.back, Vector3.right, Vector3.forward } select snow.Center + way * (PlotHalf + AdminReach + 20f + r * 20f) + Vector3.up * 0.5f;
                    var away = found(host, spots.First(x => Flat(x, _lobbySpawn.Pos) > LobbyRadius + FenceWidth + 5f && _arenas.All(a => a.Build && !a.Lazy ? !InSquare(a, x, PlotHalf + 10f) : Flat(x, a.Center) > a.Radius + 10f)));
                    bool beyondIt;
                    if (IslandOf(away, out beyondIt) != snow) problems.Add("a part far out is lost for the plot of its builder");
                    ServerUsers.Set(host.userID, ServerUsers.UserGroup.Owner, host.displayName, "plottest");
                    try
                    {
                        if (IslandOf(away, out beyondIt) != null) problems.Add("what an admin builds far out counts for his plot");
                        if (IslandOf(far, out beyondIt) != snow) problems.Add("what an admin builds next to his plot does not count for it");
                    }
                    finally { ServerUsers.Remove(host.userID); }
                    away.Kill();
                    // the guest builds there too, and has an old base of his own somewhere else
                    var his = found(mate, snow.Center + beyond + Vector3.forward * 9f);
                    _owners[empty.Key] = mate.userID;
                    if (!OutsideParts(snow.Center).Contains(his)) problems.Add("what a guest builds beyond the edge counts for his own island");
                    _owners.Remove(empty.Key);
                    var arena = _arenas.First(a => !a.Build);
                    if (may(host, arena.Center + Vector3.right * (arena.Radius + 40f))) problems.Add("somebody builds next to an arena");
                    ItemManager.CreateByName("scrap", 77).MoveToContainer(host.inventory.containerMain, 5);
                },
                () =>
                {
                    if (parts(snow) != 1) problems.Add("the test foundation is missing: " + parts(snow));
                    JoinBiome(host, places[1]);
                    desert = at(host);
                    if (desert == null || BiomeOf(desert) != places[1]) throw new System.Exception("no plot in the second biome");
                    if (!InSquare(desert, host.transform.position, 5f)) problems.Add("he does not start on the plot he picked");
                    host.Teleport(snow.Center + Vector3.up);         // a late report of the old place
                    Wall(host);
                    if (!InSquare(desert, host.transform.position, 5f)) problems.Add("the wall of the old plot undoes the teleport to the new one");
                    host.Teleport(_lobbySpawn.Pos);
                    CmdHome(host, "home", null);
                    if (at(host) != desert || !InSquare(desert, host.transform.position, 5f)) problems.Add("/home does not lead to the plot");
                    if (at(mate) != snow || _roomOf[mate.userID].Owner != host.userID) problems.Add("the guest does not stay while the owner is on another plot of his");
                    if (!_owners.ContainsKey(snow.Key) || _owners[snow.Key] != host.userID) problems.Add("the first plot is given back while he builds on the second");
                    if (parts(desert) != 0) problems.Add("the second plot does not start empty: " + parts(desert));
                    found(host, desert.Center + new Vector3(-9f, 0.5f, 7f));
                    // flying over makes the other one his current plot, and back
                    _landing.Remove(host.userID);
                    host.Teleport(snow.Center + Vector3.up * 3f);
                    Wall(host);
                    if (at(host) != snow || _roomOf[host.userID] != _roomOf[mate.userID]) problems.Add("flying to the other plot does not switch to it");
                    CmdHome(host, "home", new[] { (PlotsOf(host.userID).IndexOf(desert.Key) + 1).ToString() });
                    if (at(host) != desert) problems.Add("/home with a number does not lead there");
                    // a teammate picks a plot on which nobody is right now, then flies over to the other one
                    LeaveRoom(mate, false);
                    JoinBuild(mate, snow.Key);
                    if (at(mate) != snow || _roomOf[mate.userID].Owner != host.userID || _owners[snow.Key] != host.userID) problems.Add("the team does not get onto the plot while its owner is on another");
                    _landing.Remove(mate.userID);
                    mate.Teleport(desert.Center + Vector3.up * 3f);
                    Wall(mate);
                    if (at(mate) != desert || _roomOf[mate.userID] != _roomOf[host.userID] || !may(mate, desert.Center)) problems.Add("flying to the plot of a teammate does not switch to it");
                },
                () =>
                {
                    if (parts(snow) != 1 || far == null || far.IsDestroyed || OutsideParts(snow.Center).Count != 2) problems.Add("the first plot does not stay as it was: " + parts(snow) + ", " + OutsideParts(snow.Center).Count);
                    if (parts(desert) != 1 || OutsideParts(desert.Center).Count != 0) problems.Add("the second plot is not as he left it: " + parts(desert));
                    if (carries("scrap", 5) != 77) problems.Add("the bag did not come along");
                    LeaveRoom(host, false);
                    if (_owners.ContainsValue(host.userID)) problems.Add("a plot stays taken after leaving");
                    if (at(mate) != null) problems.Add("the guest stays behind on a plot without owner");
                    host.inventory.Strip();
                },
                () =>
                {
                    foreach (var a in new[] { snow, desert }) if (parts(a) != 0 || OutsideParts(a.Center).Count != 0) problems.Add("leaving does not clear " + a.Name);
                    JoinBiome(host, places[0]);
                },
                () =>
                {
                    snow = at(host);
                    if (snow == null) throw new System.Exception("coming back later leads to no plot");
                    if (parts(snow) != 1) problems.Add("coming back later does not bring the build back: " + parts(snow));
                    if (carries("scrap", 5) != 77) problems.Add("coming back later does not bring the bag back");
                    JoinBiome(host, places[1]);
                },
                () =>
                {
                    if (at(host) != desert || parts(desert) != 1 || parts(snow) != 1) problems.Add("coming back later does not bring the second build back: " + parts(desert) + ", first " + parts(snow));
                    else if (!BaseNetworkable.serverEntities.OfType<BuildingBlock>().Any(e => Vector3.Distance(e.transform.position, desert.Center + new Vector3(-9f, 0.5f, 7f)) < 0.1f)) problems.Add("the second build stands somewhere else");
                    CmdPlots(host, "plots", new[] { "free", (PlotsOf(host.userID).IndexOf(snow.Key) + 1).ToString() });
                    if (_owners.ContainsKey(snow.Key) || parts(snow) != 0 || !_owners.ContainsKey(desert.Key)) problems.Add("/plots free does not give back that one plot");
                    LeaveRoom(host, false);
                    // bases from before the islands had owners: two of one player, a single part of somebody else between them
                    foreach (var a in new[] { snow, desert }) if (parts(a) != 0 || _owners.ContainsKey(a.Key)) throw new System.Exception(a.Name + " is not free for the old bases");
                    // what a crash leaves of a raid belongs to nobody
                    _raids.Add(desert.Key);
                    _rests.Remove(desert.Key);
                    found(stranger, desert.Center);
                    AdoptPlots();
                    if (_owners.ContainsKey(desert.Key)) problems.Add("the rest of a raid becomes somebody's plot");
                    SweepPlots();
                    if (parts(desert) != 0 || _raids.Contains(desert.Key)) problems.Add("the rest of a raid is not cleared");
                    // only a guest has built: the island stays with its owner, with parts of an unknown player it does not
                    var alone = found(mate, desert.Center);
                    _owners[desert.Key] = host.userID;
                    _guests[desert.Key] = new HashSet<ulong> { mate.userID };
                    AdoptPlots();
                    if (_owners[desert.Key] != host.userID) problems.Add("the owner loses the island on which only his guest has built");
                    _guests.Remove(desert.Key);
                    AdoptPlots();
                    if (_owners[desert.Key] != mate.userID) problems.Add("the island does not go to the only one who has built there");
                    alone.Kill();
                    Free(desert.Key);
                    for (int i = 0; i < 2; i++) { found(mate, snow.Center + new Vector3(9f * i, 0.5f, 7f)); found(mate, desert.Center + new Vector3(9f * i, 0.5f, 7f)); }
                    found(stranger, snow.Center + new Vector3(-20f, 0.5f, 7f));
                    far = found(mate, snow.Center + beyond);
                    SweepPlots();
                    ulong who;
                    foreach (var a in new[] { snow, desert }) if (!_owners.TryGetValue(a.Key, out who) || who != mate.userID || !_found.ContainsKey(a.Key)) problems.Add("the old base on " + a.Name + " does not go to its builder");
                    if (parts(snow) != 3 || parts(desert) != 2 || far.IsDestroyed) problems.Add("the first start clears old bases: " + parts(snow) + ", " + parts(desert));
                    JoinBuild(mate, snow.Key);
                },
                () =>
                {
                    if (at(mate) != snow || parts(snow) != 3 || far.IsDestroyed) problems.Add("the builder does not get his old base as it stands: " + parts(snow));
                    if (_owners.ContainsKey(desert.Key) || parts(desert) != 0) problems.Add("the second old base stays after he has picked the first");
                    if (BaseManager?.Call("FindBase", mate, "autosave-" + desert.Key) == null) problems.Add("the second old base is lost");
                    BaseManager?.Call("PlotStore", mate, "autosave", snow.Center, PlotHalf);        // an earlier build that waits in his bases
                    LeaveRoom(mate, false);
                    if (parts(snow) != 0 || BaseManager?.Call("FindBase", mate, "autosave-" + snow.Key) == null) problems.Add("the first old base is not saved and cleared");
                    JoinBiome(mate, places[1]);
                },
                () =>
                {
                    if (at(mate) == null || parts(at(mate)) != 3) problems.Add("the old base he left does not come along: " + (at(mate) == null ? 0 : parts(at(mate))));
                    LeaveRoom(mate, false);
                    if (BaseManager?.Call("FindBase", mate, "earlier-build") == null) problems.Add("an old base replaces the last build of its owner");
                },
            };
            System.Action<int> run = null;
            run = n =>
            {
                try { if (n < steps.Length) { steps[n](); timer.Once(1.5f, () => run(n + 1)); return; } }
                catch (System.Exception e) { problems.Add("step " + n + ": " + e); }
                foreach (var b in bots) try { LeaveRoom(b, false); } catch (System.Exception e) { problems.Add("leaving: " + e); _roomOf.Remove(b.userID); }
                // after a failure: nothing of the test may stay as an old base of somebody
                foreach (var e in BaseNetworkable.serverEntities.OfType<BuildingBlock>().Where(e => bots.Any(b => b.userID == e.OwnerID)).ToList()) e.Kill();
                foreach (var key in _owners.Where(x => bots.Any(b => b.userID == x.Value)).Select(x => x.Key).ToList()) Free(key);
                SavePlots();
                if (desert != null) _raids.Remove(desert.Key);
                if (_private.Remove(host.userID)) Interface.Oxide.DataFileSystem.WriteObject("Lobby_PrivatePlots", _private);
                team.Disband();
                forget();
                foreach (var b in bots) { RelationshipManager.ServerInstance.playerToTeam.Remove(b.userID); _bots.Remove(b.userID); _stats.Remove(b.userID); if (!b.IsDestroyed) b.Kill(); }
                Puts("plottest: " + (problems.Count == 0 ? "PASS" : string.Join("; ", problems)));
            };
            run(0);
        }

        // RCON self-check: every arena has spawn points, every kit item exists, the lobby spawn is known
        [ConsoleCommand("lobby.check")]
        private void CmdCheck(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            var farView = new List<string>();        // monuments and landscapes: not built for it, known and accepted
            foreach (var a in _arenas)
            {
                EnsureSpawns(a);
                LookAround(a);
                if (a.Duel != null && (Sees(a.Duel[0].Pos, a.Duel[1].Pos) || Sees(a.Duel[1].Pos, a.Duel[0].Pos))) (a.Lazy ? farView : problems).Add(a.Category + "/" + a.Name + ": the two starts of a duel see each other");
                if (!a.Pair && a.Open > 0) (a.Lazy ? farView : problems).Add(a.Category + "/" + a.Name + ": " + a.Open + " pairs of team starts see each other");
                if (a.Category == "Custom" && !Stands(a)) problems.Add(a.Name + " is in the list, but nothing stands at " + a.Center);
                if (a.Starts != null && a.Starts.Any(x => x.Count < 2)) problems.Add(a.Category + "/" + a.Name + ": no room for a team of two");
                else if (a.Starts != null && a.Starts[0].Take(2).Any(x => a.Starts[1].Take(2).Any(y => Sees(x.Pos, y.Pos)))) (a.Lazy ? farView : problems).Add(a.Category + "/" + a.Name + ": the starts of a 2v2 see each other");
                if (a.Spawns.Count < (a.Build ? 1 : 2)) problems.Add(a.Category + "/" + a.Name + " has " + a.Spawns.Count + " spawns");
            }
            var items = Weapons.SelectMany(w => new[] { w.Item, w.Ammo }).Concat(Armors.SelectMany(a => a.Items))
                .Concat(Helmets.Select(h => h.Key).Where(k => k != "armor" && k != ""))
                .Concat(Weapons.SelectMany(w => AmmoKinds.Select(k => AmmoFor(w.Ammo, k.Key)))).Concat(new[] { "knife.combat", "hat.cap", "hat.beenie" }).Distinct();
            foreach (var item in items) if (ItemManager.FindItemDefinition(item) == null) problems.Add("unknown item " + item);
            foreach (var key in GungameOrder) if (key != "knife" && Weapons.All(w => w.Key != key)) problems.Add("gungame weapon " + key);
            foreach (var list in Playlists)
            {
                foreach (var key in list.Pool.SelectMany(k => k.Split('+'))) if (key != "shield" && Weapons.All(w => w.Key != key)) problems.Add("matchmaking weapon " + key);
                foreach (var size in list.SoloOnly ? new[] { 1 } : new[] { 1, 2 })
                {
                    var mode = ModeOf(size > 1 ? "tdm" : list.Key == "facecheck" ? "facecheck" : "ranked");
                    if (!_arenas.Any(a => !a.Lazy && Fits(mode, a))) problems.Add("no arena for " + list.Key + " " + size + "v" + size);
                }
            }
            if (_lobbySpawn == null) problems.Add("no lobby spawn");
            if (Strays().Count > 0) problems.Add(Strays().Count + " NPCs stand in the lobby");
            foreach (var item in LobbyBelt.Concat(LobbyMain).Concat(LobbyPack).Select(g => g[0]).Concat(LobbyMods).Concat(LobbyAmmo)) if (ItemManager.FindItemDefinition(item) == null) problems.Add("unknown lobby item " + item);
            // the lobby kit on a throwaway bot: all guns loaded, attachments on, ammo in the hidden slots, nothing left afterwards
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", (_lobbySpawn?.Pos ?? Vector3.zero) + Vector3.up * 200f) as BasePlayer;
            if (bot != null)
            {
                bot.enableSaving = false;
                bot.userID = 999;
                bot.UserIDString = "999";
                bot.Spawn();
                // waking up away from the lobby must lead to the platform: that is how everybody starts after joining
                bot.StartSleeping();
                bot.EndSleeping();
                _greeted.Remove(bot.userID);
                if (!InLobby(bot)) problems.Add("waking up does not lead to the lobby");
                GiveLobbyKit(bot);
                var inv = bot.inventory;
                var pack = inv.containerWear.itemList.FirstOrDefault(i => i.info.shortname == "largebackpack");
                var guns = inv.containerBelt.itemList.Concat(inv.containerMain.itemList).Concat(pack?.contents?.itemList ?? new List<Item>()).Where(i => i.GetHeldEntity() is BaseProjectile).ToList();
                Puts("lobby kit: belt " + inv.containerBelt.itemList.Count + ", main " + inv.containerMain.itemList.Count(i => i.position < MainSlots) + ", hidden ammo " + inv.containerMain.itemList.Count(i => i.position >= MainSlots) +
                     ", backpack " + (pack?.contents?.itemList.Count ?? 0) + ", rifle ammo " + inv.GetAmount(ItemManager.FindItemDefinition("ammo.rifle"), false) +
                     "; " + string.Join(", ", guns.Select(g => g.info.shortname + " " + (g.contents?.itemList.Count ?? 0) + "m/" + ((BaseProjectile)g.GetHeldEntity()).primaryMagazine.contents)));
                ClearLobbyKit(bot);
                int left = inv.containerBelt.itemList.Count + inv.containerMain.itemList.Count + inv.containerWear.itemList.Count;
                if (left > 0) problems.Add("lobby kit leaves " + left + " items behind");
                // whoever prepares a raid gets the hidden material only, in a build room plan and hammer too
                SetBuffs(bot, true);
                foreach (var mode in new[] { "raid", "build" })
                {
                    GiveBuild(bot, new Room { ModeKey = mode, Phase = "prep" });
                    if (inv.containerBelt.itemList.Count != (mode == "build" ? 2 : 0) || inv.containerMain.itemList.Any(i => i.position < MainSlots)) problems.Add(mode + ": the builder does not start with the right things");
                    if (Skins != null && inv.containerWear.itemList.Count != (mode == "build" ? 4 : 0)) problems.Add(mode + ": the builder wears " + inv.containerWear.itemList.Count + " pieces");
                    if (AdminChatCommands != null && !inv.containerMain.itemList.Any(i => i.position >= MainSlots)) problems.Add(mode + ": no hidden building material");
                }
                SetBuffs(bot, null);
                StripAll(bot);
                foreach (var key in Weapons.Select(w => w.Key).Concat(Playlists.SelectMany(p => p.Pool)).Distinct()) TestKit(bot, key, problems);
                try { TestLayout(bot, problems); TestBelt(bot, problems); }
                catch (System.Exception e) { problems.Add("layout test stopped: " + e); _layouts.Remove(bot.userID); _belts.Remove(bot.userID); }
                bot.Kill();
            }
            try { TestMatch(problems); }
            catch (System.Exception e)
            {
                problems.Add("match test stopped: " + e);
                _queue.RemoveAll(t => _bots.ContainsKey(t.Id));
                foreach (var b in _bots.Values.ToList()) { LeaveRoom(b, false); _run.Remove(b.userID); _stats.Remove(b.userID); b.Kill(); }
                _bots.Clear();
                SaveStats();
            }
            TestSnow(problems);
            var spawnCounts = _arenas.Where(a => !a.Build).GroupBy(a => a.Category).Select(g => g.Key + " min " + g.Min(a => a.Spawns.Count) + " avg " + g.Average(a => a.Spawns.Count).ToString("0"));
            // counter-check of the view test: of all spawn pairs some must see each other, otherwise it tests nothing
            var pairs = _arenas.Where(a => !a.Build && !a.Lazy).SelectMany(a => a.Spawns.SelectMany((x, i) => a.Spawns.Skip(i + 1).Select(y => Sees(x.Pos, y.Pos)))).ToList();
            Puts("view test: " + pairs.Count(x => x) + " of " + pairs.Count + " spawn pairs see each other, no duel uses one of them");
            if (pairs.All(x => !x)) problems.Add("the view test finds nothing");
            Puts("no walls possible, not in matchmaking: " + string.Join(", ", _arenas.Where(a => a.NoWalls).Select(a => a.Name)));
            if (farView.Count > 0) Puts("starts in view, private rooms only: " + string.Join("; ", farView));
            Puts("check: " + _arenas.Count + " arenas (" + string.Join(", ", spawnCounts) + "); " + (problems.Count == 0 ? "no problems" : problems.Count + " problems:\n  " + string.Join("\n  ", problems)));
        }

        // one kit on a bot: every attachment on the gun, magazine full, every piece of armour worn, belt in the right order
        private void TestKit(BasePlayer bot, string key, List<string> problems)
        {
            int sets = key.Split('+').Max(k => Weapons.FirstOrDefault(w => w.Key == k)?.Mods.Split('|').Length ?? 1);
            for (int i = 0; i < sets; i++) TestKit(bot, key, i, problems);
        }

        private void TestKit(BasePlayer bot, string key, int set, List<string> problems)
        {
            var room = new Room { ModeKey = "ranked", WeaponKey = key };
            foreach (var w in Weapons) { var all = w.Mods.Split('|'); room.Rolled[w.Key] = all[set % all.Length]; }
            GiveKit(bot, room);
            var inv = bot.inventory;
            var belt = inv.containerBelt.itemList.OrderBy(i => i.position).ToList();
            var parts = key.Split('+').Where(k => k != "shield").Select(k => Weapons.First(w => w.Key == k)).ToList();
            var armor = Armors.First(a => a.Key == ArmorFor(key));
            for (int i = 0; i < parts.Count; i++)
            {
                var gun = belt.Count > i && belt[i].info.shortname == parts[i].Item ? belt[i] : null;
                var mods = room.Rolled[parts[i].Key].Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries);
                if (gun == null) { problems.Add("kit " + key + ": " + parts[i].Name + " is not in slot " + (i + 1)); continue; }
                foreach (var mod in mods) if (gun.contents == null || gun.contents.itemList.All(m => m.info.shortname != mod)) problems.Add("kit " + key + ": " + mod + " does not fit");
                var magazine = (gun.GetHeldEntity() as BaseProjectile)?.primaryMagazine;
                if (magazine != null && (magazine.contents != magazine.capacity || (mods.Contains("weapon.mod.extendedmags") && magazine.capacity <= magazine.definition.builtInSize))) problems.Add("kit " + key + ": magazine " + magazine.contents + " of " + magazine.capacity);
                if (magazine != null && !inv.containerMain.itemList.Concat(belt).Any(a => a.info.shortname == parts[i].Ammo)) problems.Add("kit " + key + ": no ammo");
            }
            foreach (var item in key.EndsWith("+shield") ? armor.Items.Concat(new[] { Shield }) : armor.Items) if (inv.containerWear.itemList.All(w => w.info.shortname != item)) problems.Add("kit " + key + ": " + item + " is not worn");
            var pack = (armor.Supplies + " " + armor.Walls).Trim().Split(' ');
            for (int i = 0; i < pack.Length; i += 2)
            {
                var def = ItemManager.FindItemDefinition(pack[i]);
                if (def == null) { problems.Add("unknown item " + pack[i]); continue; }
                if (inv.GetAmount(def.itemid) != int.Parse(pack[i + 1])) problems.Add("kit " + key + ": " + pack[i] + " " + inv.GetAmount(def.itemid) + " instead of " + pack[i + 1]);
                if (belt.All(b => b.info != def)) problems.Add("kit " + key + ": no " + pack[i] + " in the belt");
            }
            Puts("kit " + key + ": " + string.Join(", ", belt.Select(b => b.info.shortname + (b.amount > 1 ? " x" + b.amount : "") +
                 (b.contents != null && b.contents.itemList.Count > 0 ? " (" + string.Join(" ", b.contents.itemList.Select(m => m.info.shortname.Replace("weapon.mod.", ""))) + ")" : ""))) + "; " + armor.Name);
            inv.Strip();
        }

        // wall, gun, healing: sorted once with one kit, it holds for every other kit, also after something was used up
        private void TestBelt(BasePlayer bot, List<string> problems)
        {
            System.Action<string> give = key => GiveKit(bot, new Room { ModeKey = "ranked", WeaponKey = key });
            ItemContainer belt = bot.inventory.containerBelt;
            System.Func<string> order = () => string.Join(" ", Enumerable.Range(0, BeltSlots).Select(i => (belt.GetSlot(i)?.info.shortname ?? "-") + "*" + (belt.GetSlot(i)?.amount ?? 0)));
            System.Action<string, string> expect = (what, wanted) => { if (order() != wanted) problems.Add("own belt, " + what + ": " + order() + " instead of " + wanted); };
            System.Action<string[]> sort = names =>
            {
                var items = Carried(bot);
                foreach (var item in items) item.RemoveFromContainer();
                for (int i = 0; i < names.Length; i++) { var item = items.First(x => x.parent == null && x.info.shortname == names[i]); item.MoveToContainer(belt, i, false); }
                foreach (var item in items.Where(x => x.parent == null)) item.MoveToContainer(bot.inventory.containerMain);
            };
            int carried = 0;
            System.Func<int> count = () => Carried(bot).Sum(i => i.amount);
            give("ak");
            carried = count();
            sort(new[] { "barricade.wood.cover", "rifle.ak", "syringe.medical", "largemedkit", "syringe.medical", "syringe.medical" });
            string ak = order();
            KeepBelt(bot);
            give("ak"); expect("same gun", ak);
            if (count() != carried) problems.Add("own belt: " + count() + " items instead of " + carried);
            give("lr"); expect("another gun", ak.Replace("rifle.ak", "rifle.lr300"));
            give("bow+nailgun"); expect("primitive kit", "barricade.wood.cover*2 bow.hunting*1 syringe.medical*1 bandage*3 bandage*2 pistol.nailgun*1");
            KeepBelt(bot);                                                        // the bandages only stand in for the medkit
            give("ak"); expect("after a primitive kit", ak);
            belt.GetSlot(3).Remove(); belt.GetSlot(0).Remove(); ItemManager.DoRemoves();
            KeepBelt(bot);
            give("ak"); expect("after using things up", ak);
            Puts("own belt: " + order());
            _belts.Remove(bot.userID);
            _given.Remove(bot.userID); _spare.Remove(bot.userID);
            _kitOf.Remove(bot.userID);
            bot.inventory.Strip();
        }

        // moved around before the start, the same kit comes back in the same order; another kit does not care
        private void TestLayout(BasePlayer bot, List<string> problems)
        {
            System.Action<string> give = key => GiveKit(bot, new Room { ModeKey = "ranked", WeaponKey = key });
            System.Func<string> order = () => string.Join(" ", Carried(bot).Select(i => (i.parent == bot.inventory.containerBelt ? "b" : "m") + i.position + ":" + i.info.shortname + "*" + i.amount));
            ItemContainer belt = bot.inventory.containerBelt, main = bot.inventory.containerMain;
            give("lr");
            string other = order();
            give("ak");
            string normal = order();
            belt.GetSlot(1).MoveToContainer(main, 20, false);
            belt.GetSlot(0).MoveToContainer(belt, 1, false);                                    // the gun to slot 2
            main.FindItemByItemName("ammo.rifle").SplitItem(28).MoveToContainer(belt, 0, false);   // part of the ammo to slot 1
            string wanted = order();
            KeepLayout(bot);
            give("ak");
            if (wanted == normal || order() != wanted) problems.Add("own order of a kit: " + order() + " instead of " + wanted);
            Puts("own order: " + order());
            give("lr");
            if (order() != other) problems.Add("the order of one kit changes another one: " + order() + " instead of " + other);
            _layouts.Remove(bot.userID);
            List<KitItem> before;
            _kits.TryGetValue("ak", out before);
            _kits.Remove("ak");
            var edit = new Room { ModeKey = "ranked", WeaponKey = "ak", Match = Playlists[0] };
            GiveKit(bot, edit);
            belt.GetSlot(0).MoveToContainer(belt, 5, false);
            Give(bot, "grenade.f1", 3, main);
            string changed = order();
            _kits["ak"] = KitFrom(bot, edit);
            if (_kits["ak"].First(k => k.Item == "rifle.ak").Mods != null) problems.Add("changed kit: untouched attachments are not rolled any more");
            int worn = bot.inventory.containerWear.itemList.Count;
            GiveKit(bot, new Room { ModeKey = "ranked", WeaponKey = "ak", Match = Playlists[0] });
            if (order() != changed || bot.inventory.containerWear.itemList.Count != worn) problems.Add("changed kit: " + order() + " instead of " + changed);
            if (before == null) _kits.Remove("ak"); else _kits["ak"] = before;
            _kitOf.Remove(bot.userID);
            bot.inventory.Strip();
        }

        // every armour in a snow arena: no chest plate, every piece worn
        private void TestSnow(List<string> problems)
        {
            var snow = _arenas.Where(a => !a.Build && Clothes(Armors.Last(), a) != Armors.Last().Items).ToList();
            Puts("snow arenas: " + string.Join(", ", snow.Select(a => a.Name)));
            if (snow.Count == 0) { problems.Add("no arena counts as snow"); return; }
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", snow[0].Center + Vector3.up * 200f) as BasePlayer;
            if (bot == null) return;
            bot.enableSaving = false;
            bot.userID = 998;
            bot.UserIDString = "998";
            bot.Spawn();
            foreach (var armor in Armors)
            {
                var room = new Room { ModeKey = "ranked", ArenaKey = snow[0].Key };
                room.Kits[0].Armor = armor.Key;
                GiveKit(bot, room);
                var worn = bot.inventory.containerWear.itemList.Select(i => i.info.shortname).ToList();
                foreach (var item in Clothes(armor, snow[0])) if (!worn.Contains(item)) problems.Add("snow kit " + armor.Name + ": " + item + " is not worn");
                Puts("snow kit " + armor.Name + ": " + string.Join(", ", worn));
            }
            bot.Kill();
        }

        // one ranked and one team match between bots, from the first spawn to the end
        private void TestMatch(List<string> problems)
        {
            foreach (int size in new[] { 1, 2 })
            {
                var bots = new List<BasePlayer>();
                for (ulong id = 990; id < 990 + (ulong)size * 2; id++)
                {
                    var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", (_lobbySpawn?.Pos ?? Vector3.zero) + Vector3.up * 200f) as BasePlayer;
                    if (bot == null) return;
                    bot.enableSaving = false;
                    bot.userID = id;
                    bot.UserIDString = id.ToString();
                    bot.Spawn();
                    bots.Add(bot);
                }
                string label = "match " + size + "v" + size + ": ";
                // a list of its own, so nobody who is really searching meets a bot
                var list = new Playlist { Key = "test", Name = "Test", Pool = new[] { Primitive[0], Primitive[1] } };
                foreach (var bot in bots) _bots[bot.userID] = bot;
                Room room;
                if (!StartMatch(list, size, bots) || !_roomOf.TryGetValue(990, out room)) problems.Add(label + "did not start");
                else
                {
                    string kit = null;
                    var elo = StatsOf(bots[0]).Elo;
                    for (int round = 1; round <= 3; round++)
                    {
                        if (room.WeaponKey == kit) problems.Add(label + "same kit twice");
                        kit = room.WeaponKey;
                        var items = kit.Split('+').Where(k => k != "shield").Select(k => Weapons.First(w => w.Key == k).Item).ToList();
                        foreach (var bot in bots)
                        {
                            if (!bot.inventory.containerBelt.itemList.OrderBy(i => i.position).Select(i => i.info.shortname).Take(items.Count).SequenceEqual(items)) problems.Add(label + "player without " + WeaponName(kit));
                            if (ArenaOf(room) == null || Vector3.Distance(bot.transform.position, ArenaOf(room).Center) > ArenaOf(room).Radius + 5f) problems.Add(label + "player not in the arena");
                        }
                        room.Paused = false;      // the countdown is over
                        if (round == 1) TestWalls(bots[0], room, label, problems);
                        if (room.Team.Values.Count(t => t == 0) != size) problems.Add(label + "teams are uneven");
                        var winner = bots[0];
                        var losers = bots.Where(b => room.Team[b.userID] != room.Team[winner.userID]).ToList();
                        for (int i = 0; i < losers.Count; i++)
                        {
                            if (room.Over) problems.Add(label + "over too early");
                            room.Out.Add(losers[i].userID);
                            CheckRound(room, losers[i], winner);
                        }
                        if (!room.Over) problems.Add(label + "does not end");
                        Puts(label + "round " + round + ", " + WeaponName(kit) + ", " + ArenaOf(room)?.Name + ", winner has " + RunText(winner));
                        var old = room;
                        NextMatch(room, new List<ulong> { winner.userID });
                        if (!_roomOf.TryGetValue(winner.userID, out room) || room == old || room.Players.Count != size * 2) { problems.Add(label + "no next match after round " + round); break; }
                        if (old.Players.Count > 0) problems.Add(label + "somebody stayed in the old arena");
                        if (old.Placed.Count > 0) problems.Add(label + "walls stayed in the old arena");
                    }
                    if (size == 1 && StatsOf(bots[0]).Elo <= elo) problems.Add(label + "rating did not move");
                    // one leaves during the countdown: no win, no loss, the others go on searching in the lobby
                    if (room != null)
                    {
                        System.Func<string> ratings = () => string.Join(" ", bots.Select(b => StatsOf(b.userID)).Select(x => x.Elo + "/" + x.Wins + "/" + x.Losses));
                        string before = ratings();
                        LeaveRoom(bots[1], false);
                        if (!room.Over) problems.Add(label + "leaving before the start does not end the round");
                        if (ratings() != before) problems.Add(label + "leaving before the start moves the rating: " + before + " to " + ratings());
                        Puts(label + "left before the start, ELO/wins/losses " + ratings());
                        NextMatch(room, new List<ulong> { 990 });
                        if (_roomOf.ContainsKey(990) || TicketOf(bots[0]) == null) problems.Add(label + "the one who stayed is not searching");
                        // and once the fight runs, leaving is a defeat
                        _queue.RemoveAll(t => t.List == list);
                        int rating = StatsOf(bots[1]).Elo;
                        if (!StartMatch(list, size, bots)) problems.Add(label + "did not start again");
                        else
                        {
                            room = _roomOf[990];
                            room.Paused = false;
                            foreach (var b in bots.Where(b => room.Team[b.userID] == room.Team[bots[1].userID]).ToList()) LeaveRoom(b, false);
                            if (!room.Over || StatsOf(bots[1]).Elo >= rating) problems.Add(label + "leaving a running fight costs nothing");
                        }
                    }
                    foreach (var bot in bots) LeaveRoom(bot, false);
                    _queue.RemoveAll(t => t.List == list);
                    if (size == 2) TestDraw(bots, problems);
                }
                foreach (var bot in bots) { _bots.Remove(bot.userID); _run.Remove(bot.userID); }
                foreach (var bot in bots) { _stats.Remove(bot.userID); _layouts.Remove(bot.userID); _belts.Remove(bot.userID); _given.Remove(bot.userID); _spare.Remove(bot.userID); _kitOf.Remove(bot.userID); bot.Kill(); }
            }
            SaveStats();
        }

        // the bot puts up one of each wall in its kit near its start: it must stand, cost one piece and belong to the room
        private void TestWalls(BasePlayer bot, Room room, string label, List<string> problems)
        {
            GiveKit(bot, new Room { ModeKey = "ranked" });      // the primitive kits have no high wall
            foreach (var name in new[] { "wall.external.high", "barricade.wood.cover" })
            {
                var item = bot.inventory.containerBelt.itemList.First(i => i.info.shortname == name);
                int before = bot.inventory.GetAmount(item.info.itemid), placed = room.Placed.Count;
                bot.UpdateActiveItem(item.uid);
                var planner = item.GetHeldEntity() as Planner;
                var part = planner == null ? null : PrefabAttribute.server.Find<Construction>(planner.GetDeployable().prefabID);
                if (part == null) { problems.Add(label + name + " cannot be held"); continue; }
                planner.serverStartDurationPlacementPosition = bot.transform.position;      // a high wall goes up only after the button was held for a moment
                planner.serverStartDurationPlacementTime = part.holdToPlaceDuration;
                for (int n = 0; n < 72 && room.Placed.Count == placed; n++)
                {
                    var dir = Quaternion.Euler(0f, n * 30f, 0f) * Vector3.forward;
                    var ray = new Ray(bot.eyes.position, (dir * (2f + n / 12) - Vector3.up * 1.5f).normalized);
                    RaycastHit hit;
                    if (!Physics.Raycast(ray, out hit, 8f, LayerMask.GetMask("Terrain"), QueryTriggerInteraction.Ignore)) continue;
                    // another bot in the way: Rust wants to tell its name and fails, because a bot has no connection. Blocked, so try the next direction
                    try { planner.DoBuild(new Construction.Target { valid = true, onTerrain = true, player = bot, ray = ray, position = hit.point, normal = hit.normal, rotation = Vector3.zero }, part); }
                    catch (System.NullReferenceException) { }
                }
                if (room.Placed.Count == placed) problems.Add(label + name + " cannot be placed at the start in " + ArenaOf(room)?.Name);
                else if (bot.inventory.GetAmount(item.info.itemid) != before - 1) problems.Add(label + name + " costs " + (before - bot.inventory.GetAmount(item.info.itemid)) + " instead of 1");
            }
        }

        // three people: the winner plays on at once and meets the two others in turn
        private void TestDraw(List<BasePlayer> bots, List<string> problems)
        {
            var list = new Playlist { Key = "test", Name = "Test", Pool = new[] { Primitive[0], Primitive[1] } };
            foreach (var bot in bots.Take(3)) _queue.Add(new Ticket { Id = bot.userID, List = list, Size = 1 });
            MakeMatches();
            ulong king = bots[0].userID, before = 0;
            for (int i = 0; i < 4; i++)
            {
                Room fight;
                if (!_roomOf.TryGetValue(king, out fight) || fight.Match != list) { problems.Add("queue: the winner waits before round " + (i + 1)); break; }
                ulong foe = fight.Players.First(id => id != king);
                if (foe == before) problems.Add("queue: the same opponent twice although another one waits");
                before = foe;
                foreach (var id in fight.Players)
                    if (Vector3.Distance(Find(id).transform.position, fight.Spots[id].Pos) > 3f) problems.Add("queue: player is not at the start");
                fight.Paused = false;
                fight.Out.Add(foe);
                CheckRound(fight, Find(foe), Find(king));
                NextMatch(fight, new List<ulong> { king });
            }
            foreach (var bot in bots) LeaveRoom(bot, false);
            _queue.RemoveAll(t => t.List == list);
        }

        // RCON: team spawns in groups, kits, random guns and the F1 gate, on throwaway bodies in a fake room
        [ConsoleCommand("lobby.kittest")]
        private void CmdKitTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            var room = new Room { Id = 99, ModeKey = "tdm", Fresh = true };
            var bodies = new List<BasePlayer>();
            try
            {
                for (int i = 0; i < 8; i++)
                {
                    var b = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", new Vector3(0f, 700f, 0f)) as BasePlayer;
                    b.enableSaving = false;
                    b.userID = (ulong)(9100 + i);
                    b.UserIDString = b.userID.ToString();
                    b.Spawn();
                    bodies.Add(b);
                    room.Players.Add(b.userID);
                    room.Team[b.userID] = i % 2;
                }
                foreach (var arena in _arenas.Where(a => !a.Build && !a.Pair && a.Group != "facecheck"))
                {
                    EnsureSpawns(arena);
                    LookAround(arena);
                    if (arena.Starts == null) { problems.Add(arena.Name + ": no team starts"); continue; }
                    var at = bodies.Select(b => TeamSpawn(b, room, arena).Pos).ToList();
                    float foes = float.MaxValue;
                    for (int i = 0; i < 8; i++) for (int k = i + 1; k < 8; k++) if (i % 2 != k % 2) foes = Mathf.Min(foes, Vector3.Distance(at[i], at[k]));
                    if (foes < 8f || at.Distinct().Count() < 8) problems.Add(arena.Name + ": enemies " + foes.ToString("0.0") + " m, " + at.Distinct().Count() + " different places");
                }

                var body = bodies[0];
                var red = room.Kits[0];
                red.Guns.Clear();
                red.Guns.AddRange(new[] { "thompson", "crossbow" });
                red.Ammo = "fire";
                red.Helmet = "heavy.plate.helmet";
                red.Syringes = 7;
                room.Own[bodies[2].userID] = new Kit { Armor = "metal", Helmet = "", Syringes = 0 };
                var seen = new HashSet<string>();
                for (int i = 0; i < 40; i++)
                {
                    GiveKit(body, room);
                    var gun = body.inventory.containerBelt.GetSlot(0);
                    seen.Add(gun.info.shortname + "/" + ((BaseProjectile)gun.GetHeldEntity()).primaryMagazine.ammoType.shortname);
                }
                if (!seen.SetEquals(new[] { "smg.thompson/ammo.pistol.fire", "crossbow/arrow.fire" })) problems.Add("random guns: " + string.Join(", ", seen));
                System.Func<BasePlayer, string, int> has = (b, n) => b.inventory.GetAmount(ItemManager.FindItemDefinition(n).itemid);
                if (has(body, "syringe.medical") != 7 || has(body, "heavy.plate.helmet") != 1 || has(body, "coffeecan.helmet") != 0) problems.Add("red kit wrong");
                GiveKit(bodies[1], room);
                if (has(bodies[1], "rifle.ak") != 1 || has(bodies[1], "metal.facemask") != 1 || has(bodies[1], "syringe.medical") != 8) problems.Add("blue kit wrong");
                GiveKit(bodies[2], room);
                if (has(bodies[2], "metal.facemask") != 0 || has(bodies[2], "metal.plate.torso") != 1 || has(bodies[2], "syringe.medical") != 0) problems.Add("own kit wrong");

                // F1 items as a connected player without admin: our hook first, then the server's own check, like a real client command
                var con = new Network.Connection { connected = true, trusted = true, authLevel = 0, userid = body.userID, player = body };
                System.Action<string> run = c => { if (OnClientCommand(con, c) == null) ConsoleSystem.Run(ConsoleSystem.Option.Server.FromConnection(con).Quiet(), c); };
                int id = ItemManager.FindItemDefinition("scrap").itemid, signal = ItemManager.FindItemDefinition("supply.signal").itemid;
                body.inventory.Strip();
                run("inventory.giveid " + id + " 10");
                if (has(body, "scrap") != 0) problems.Add("F1 items work outside build rooms");
                _roomOf[body.userID] = room;
                room.ModeKey = "build";
                run("inventory.giveid " + id + " 99999999");
                int got = has(body, "scrap");
                if (got != ItemManager.FindItemDefinition("scrap").stackable) problems.Add("F1 gave " + got + " scrap");
                run("inventory.giveid " + signal + " 1");
                if (has(body, "supply.signal") != 0) problems.Add("F1 gave a supply signal");
                int helis = BaseNetworkable.serverEntities.Count(e => e is PatrolHelicopter);
                run("entity.spawn patrolhelicopter");
                run("heli.call");
                if (BaseNetworkable.serverEntities.Count(e => e is PatrolHelicopter) != helis) problems.Add("a build player could spawn a helicopter");
            }
            catch (System.Exception e) { problems.Add(e.ToString()); }
            finally
            {
                foreach (var b in bodies) { _roomOf.Remove(b.userID); _stats.Remove(b.userID); if (!b.IsDestroyed) b.Kill(); }
            }
            Puts("kittest: " + (problems.Count == 0 ? "PASS" : "FAIL\n  " + string.Join("\n  ", problems)));
        }

        // ---------- chat commands ----------

        [ChatCommand("lobby")]
        private void CmdLobby(BasePlayer player, string command, string[] args) => OpenMenu(player, "play");

        [ChatCommand("room")]
        private void CmdRoom(BasePlayer player, string command, string[] args)
        {
            if (!_roomOf.ContainsKey(player.userID)) { Refuse(player, "You are not in a room."); return; }
            OpenRoom(player);
        }

        [ChatCommand("leave")]
        private void CmdLeave(BasePlayer player, string command, string[] args)
        {
            if (!_roomOf.ContainsKey(player.userID)) { Refuse(player, "You are not in a room."); return; }
            LeaveRoom(player, true);
            Reply(player, "Back in the lobby.", "check", UiKit.Success);
        }

        [ChatCommand("home")]
        private void CmdHome(BasePlayer player, string command, string[] args)
        {
            Room room;
            if (player.IsDead()) return;
            if (_roomOf.TryGetValue(player.userID, out room) && room.ModeKey != "build") { Refuse(player, "Leave this room first: /leave"); return; }
            var mine = PlotsOf(player.userID);
            int n;
            string key = args != null && args.Length > 0 && int.TryParse(args[0], out n) && n >= 1 && n <= mine.Count ? mine[n - 1] : room != null && mine.Contains(PlotOf(room)) ? PlotOf(room) : _owners.Where(x => x.Value == player.userID).OrderBy(x => _found.ContainsKey(x.Key) ? 1 : 0).FirstOrDefault().Key ?? (room != null ? PlotOf(room) : null);      // a guest: the plot he builds on
            if (key == null) { Refuse(player, "You have no plot right now. Pick a biome, your last build comes back there."); OpenMenu(player, "build"); return; }
            JoinBuild(player, key);
        }

        [ChatCommand("join")]
        private void CmdJoin(BasePlayer player, string command, string[] args)
        {
            int n;
            if (args.Length == 0 || !int.TryParse(args[0], out n) || n < 1) { Refuse(player, "/join and the number or the code of the room"); return; }
            if (n >= 1000) JoinCode(player, args[0]); else JoinNumber(player, n);
        }

        [ChatCommand("top")]
        private void CmdTop(BasePlayer player, string command, string[] args) => OpenMenu(player, "top");

        // ---------- UI actions ----------

        [ConsoleCommand("lobby.ui")]
        private void CmdUi(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null) return;
            string action = arg.GetString(0);
            switch (action)
            {
                case "close": UiKit.Close(player); return;
                case "tab": OpenMenu(player, arg.GetString(1, "play")); return;
                case "plots": _plotTab[player.userID] = arg.GetString(1, "Biome"); OpenMenu(player, "build"); return;
                case "set": ChangeSetting(player, arg.GetString(1)); return;
                case "create": JoinRoom(player, NewRoom()); return;
                case "raid": CreateRaid(player, arg.GetString(1) == "private"); return;
                case "loadout": EditLoadout(player, arg.GetString(1)); return;
                case "kit": LoadoutAction(player, arg.GetString(1)); return;
                case "code": JoinCode(player, arg.GetString(1)); return;
                case "search": Enqueue(player, arg.GetString(1)); return;
                case "size": _teamSize[player.userID] = Mathf.Clamp(arg.GetInt(1, 1), 1, 2); OpenMenu(player, "match"); return;
                case "join": JoinNumber(player, arg.GetInt(1)); return;
                case "build": JoinBuild(player, arg.GetString(1)); return;
                case "biomes": OpenBiomes(player); return;
                case "biome": JoinBiome(player, arg.GetString(1)); return;
                case "leave": _queue.RemoveAll(t => t.Id == player.userID); LeaveRoom(player, true); ShowHud(player); return;
                case "solo":
                    if (_roomOf.ContainsKey(player.userID)) { Refuse(player, "Solo works in the lobby only."); return; }
                    SetSolo(player, !_solo.Contains(player.userID));
                    Reply(player, _solo.Contains(player.userID) ? "Solo on: only you and the targets are here." : "Solo off: you see everyone again.");
                    OpenMenu(player, "rooms");
                    return;
                case "roomtab": OpenRoom(player, arg.GetString(1, "Custom")); return;
                case "admin":
                    if (player.IsAdmin && player.IsFlying) { Refuse(player, "Turn noclip off first."); return; }
                    SetAdmin(player, !player.IsAdmin);
                    OpenMenu(player, "play");
                    return;
            }
            Room room;
            if (!_roomOf.TryGetValue(player.userID, out room)) return;
            if (action == "team")       // everyone picks their own team, the owner sorts all players
            {
                ulong id = arg.GetULong(1);
                if (room.Match != null || !room.Mode.Teams || !room.Team.ContainsKey(id) || (id != player.userID && room.Owner != player.userID)) return;
                if (Raids(room) && room.Phase == "raid") { Refuse(player, "The teams stay as they are during the raid."); return; }
                room.Team[id] = 1 - room.Team[id];
                var moved = BasePlayer.FindByID(id);
                if (moved != null && !moved.IsDead()) PutIntoArena(moved, room);
                OpenRoom(player);
                RefreshHuds(room);
                return;
            }
            if (room.Owner != player.userID) { Refuse(player, "Only the owner can change the room."); return; }
            switch (action)
            {
                case "mode":
                {
                    var mode = ModeOf(arg.GetString(1));
                    if (mode.Key == "ranked" || mode.Key == "raid" || Raids(room)) break;       // the rating moves in matchmaking only
                    if (mode.Duel && room.Players.Count > 2) { Refuse(player, mode.Name + " allows only 2 players in the room."); break; }
                    if (mode.Key == "build")
                    {
                        if (room.ModeKey == "build" || !CanStore(player)) break;
                        AdoptPlots();
                    }
                    var arena = ArenaOf(room);
                    if (arena == null || !Fits(mode, arena)) arena = FirstFree(mode, room);
                    if (arena == null) { Refuse(player, "No free arena for " + mode.Name + "."); break; }
                    var people = room.Players.Select(BasePlayer.FindByID).Where(p => p != null).ToList();
                    if (room.ModeKey == "build")
                    {
                        foreach (var p in people) KeepIsland(p);
                        if (PlotOf(room) != null && !GiveBack(player, null)) break;        // while the room is still there: what guests built beyond the edge goes with it
                    }
                    room.ModeKey = mode.Key;
                    room.Max = mode.Max;
                    room.Limit = mode.Limit;
                    room.ArenaKey = arena.Key;
                    room.Team.Clear();
                    int t = 0;
                    foreach (var id in room.Players) { if (mode.Teams) room.Team[id] = t++ % 2; }
                    foreach (var p in people) { SetBuffs(p, mode.Key == "build"); if (!mode.Pvp) StripAll(p); }
                    ResetScores(room);
                    if (PlotOf(room) != null) TakePlot(player, PlotOf(room));
                    RestartRound(room);
                    FlyRights(room);
                    break;
                }
                case "arena":
                {
                    var arena = _arenas.FirstOrDefault(a => a.Key == arg.GetString(1));
                    if (arena == null || !Fits(room.Mode, arena) || Raids(room)) break;
                    var claim = ClaimOf(arena);
                    if (claim != null && claim != room) { Refuse(player, arena.Name + " is in use by room " + claim.Id + "."); break; }
                    if (room.ModeKey == "build")
                    {
                        if (arena.Key == room.ArenaKey || !arena.Lazy && !CanStore(player)) break;
                        AdoptPlots();
                        if (!MayTake(arena, player.userID)) { Refuse(player, arena.Name + " is taken."); break; }
                        if (TooMany(player, arena)) break;
                        foreach (var id in room.Players) { var p = Find(id); if (p != null) KeepIsland(p); }
                        if (!GiveBack(player, arena.Key, true)) break;        // while the room is still there: what guests built beyond the edge goes with it
                    }
                    room.ArenaKey = arena.Key;
                    if (PlotOf(room) != null) TakePlot(player, PlotOf(room));
                    ResetScores(room);
                    RestartRound(room);
                    break;
                }
                case "privacy": room.Code = room.Code == "" ? NewCode() : ""; break;
                case "edit": _editing[player.userID] = arg.GetString(1, "0"); break;
                case "ownkit":
                {
                    // click on a player: give them their own kit, starting from the team's; again: back to the team's
                    ulong id = arg.GetULong(1);
                    if (!room.Players.Contains(id)) break;
                    if (room.Own.ContainsKey(id) && EditTarget(player, room) == id.ToString()) { room.Own.Remove(id); _editing.Remove(player.userID); Rekit(room); break; }
                    if (!room.Own.ContainsKey(id)) room.Own[id] = KitOf(room, id).Copy();
                    _editing[player.userID] = id.ToString();
                    break;
                }
                case "weapon":
                {
                    string key = arg.GetString(1);
                    var guns = KitAt(room, EditTarget(player, room)).Guns;
                    if (key == "random")
                    {
                        bool all = guns.Count == RoomWeapons.Length;
                        guns.Clear();
                        if (all) guns.Add("ak"); else guns.AddRange(RoomWeapons.Select(w => w.Key));
                    }
                    else if (RoomWeapons.All(w => w.Key != key)) break;
                    else if (!guns.Remove(key)) guns.Add(key);
                    else if (guns.Count == 0) guns.Add(key);      // one weapon always stays
                    Rekit(room);
                    break;
                }
                case "armor": { string key = arg.GetString(1); if (key == "auto" || Armors.Any(a => a.Key == key)) KitAt(room, EditTarget(player, room)).Armor = key; Rekit(room); break; }
                case "helmet": { var kit = KitAt(room, EditTarget(player, room)); kit.Helmet = Next(Helmets, kit.Helmet).Key; Rekit(room); break; }
                case "ammo": { var kit = KitAt(room, EditTarget(player, room)); kit.Ammo = Next(AmmoKinds, kit.Ammo).Key; Rekit(room); break; }
                case "syringes": { var kit = KitAt(room, EditTarget(player, room)); kit.Syringes = Mathf.Clamp(kit.Syringes + arg.GetInt(1), -1, 20); Rekit(room); break; }
                case "bandages": { var kit = KitAt(room, EditTarget(player, room)); kit.Bandages = Mathf.Clamp(kit.Bandages + arg.GetInt(1), -1, 20); Rekit(room); break; }
                case "mods": { var kit = KitAt(room, EditTarget(player, room)); kit.Mods = !kit.Mods; Rekit(room); break; }
                case "limit": room.Limit = Mathf.Clamp(room.Limit + arg.GetInt(1), 0, 100); break;
                case "max": room.Max = Mathf.Clamp(room.Max + arg.GetInt(1), Mathf.Max(1, room.Players.Count), room.Mode.Duel ? 2 : 16); break;
                case "kick":
                {
                    var target = BasePlayer.FindByID(arg.GetULong(1));
                    if (target != null && target != player && _roomOf.ContainsKey(target.userID) && _roomOf[target.userID] == room) { LeaveRoom(target, true); Refuse(target, "The owner removed you from the room."); }
                    break;
                }
            }
            string shown = arg.GetString(2, null);
            if (shown != null) _arenaTab[player.userID] = shown;
            RefreshHuds(room);
            RefreshPages();
        }

        private static string NewCode() => UnityEngine.Random.Range(1000, 10000).ToString();

        private void CreateRaid(BasePlayer player, bool hidden)
        {
            if (RaidSim == null) { Refuse(player, "The raid simulator is not loaded."); return; }
            var room = NewRoom();
            if (hidden) room.Code = NewCode();
            JoinRoom(player, room, null, "raid");
        }

        private void JoinCode(BasePlayer player, string code)
        {
            var room = string.IsNullOrEmpty(code) ? null : _rooms.FirstOrDefault(x => x.Players.Count > 0 && x.Code == code.Trim());
            if (room == null) Refuse(player, "No room has this code."); else JoinRoom(player, room);
        }

        // ---------- called by RaidSim and BaseManager ----------

        private Room RaidRoom(int id) => _rooms.FirstOrDefault(x => x.Id == id && x.Players.Count > 0 && Raids(x));

        private int RaidRoomOf(ulong id) { Room room; return _roomOf.TryGetValue(id, out room) && Raids(room) ? room.Id : 0; }

        private Dictionary<string, object> RaidInfo(int id)
        {
            var room = RaidRoom(id);
            if (room == null) return null;
            return new Dictionary<string, object>
            {
                ["owner"] = room.Owner, ["max"] = room.Max, ["code"] = room.Code, ["arena"] = ArenaOf(room)?.Name ?? "-",
                ["players"] = room.Players.ToList(), ["team"] = new Dictionary<ulong, int>(room.Team),
            };
        }

        private void RaidPhaseChanged(int id, string phase)
        {
            var room = RaidRoom(id);
            if (room == null) return;
            room.Phase = phase;
            foreach (var p in room.Players.Select(BasePlayer.FindByID).Where(p => p != null))
            {
                SetBuffs(p, Builds(room));
                if (Builds(room) && !p.IsDead()) GiveBuild(p, room);
                else if (phase == "raid" && !room.Out.Contains(p.userID)) StripAll(p);
            }
            FlyRights(room);
            RefreshHuds(room);
            RefreshPages();
        }

        private bool IsRaidRoom(BasePlayer player) => player != null && RaidRoomOf(player.userID) != 0;

        private bool CanUseBases(BasePlayer player)
        {
            Room room;
            return player != null && _roomOf.TryGetValue(player.userID, out room) && Builds(room);
        }

        private string BasePlaceError(BasePlayer player, List<Vector3> foundations)
        {
            Room room;
            if (player == null || foundations == null) return null;
            if (!_roomOf.TryGetValue(player.userID, out room)) return player.IsAdmin ? null : "Only in a build or raid room";
            if (!Builds(room)) return "Not now";
            var arena = ArenaOf(room);
            if (arena == null || Raids(room)) return arena != null && foundations.All(p => InSquare(arena, p, PlotHalf)) ? null : "Outside the raid plot";
            string place = foundations.Select(p => ForeignPlot(player.userID, p)).FirstOrDefault(x => x != null);
            return place == null ? null : "Not on this place: " + place;
        }

        // without its rules a raid room is nothing
        private void OnPluginUnloaded(Plugin plugin)
        {
            if (plugin == null || plugin.Name != "RaidSim") return;
            foreach (var room in _rooms.Where(Raids).ToList())
                foreach (var id in room.Players.ToList()) { var p = BasePlayer.FindByID(id); if (p != null) LeaveRoom(p, true); }
        }

        // BaseManager: a base was chosen in the main menu. False = he is in another room (a match), that one is not left for him
        private bool BuildFromMenu(BasePlayer player)
        {
            if (player == null || _roomOf.ContainsKey(player.userID)) return false;
            return JoinRoom(player, NewRoom(), null, "build");
        }

        // build tiles: join the room that already builds there, or open a new build room on it
        private void JoinBuild(BasePlayer player, string arenaKey)
        {
            var arena = _arenas.FirstOrDefault(a => a.Key == arenaKey && a.Build);
            if (arena == null) return;
            var claim = ClaimOf(arena);
            Room room;
            if (claim != null)
            {
                if (!_roomOf.TryGetValue(player.userID, out room) || room != claim) { if (PlotOf(claim) != null) JoinRoom(player, claim); else JoinNumber(player, claim.Id); }       // a plot goes by its owner and his team, not by a code
                else { UiKit.Close(player); PutIntoArena(player, room); }        // back to the start of his own plot
                return;
            }
            if (!MayTake(arena, player.userID) && !(_owners.ContainsKey(arena.Key) && MayEnter(player, arena.Key))) { Refuse(player, _owners.ContainsKey(arena.Key) ? arena.Name + " belongs to " + NameOf(_owners[arena.Key]) + "." : arena.Name + " is being cleared, try again in a moment."); return; }
            JoinRoom(player, NewRoom(), arena.Key, "build");
        }

        // ---------- UI drawing (window, colours and components come from UiKit) ----------

        private static readonly UiKit.NavItem[] Tabs =
        {
            new UiKit.NavItem { Key = "play", Label = "Play", Icon = "play", Command = "lobby.ui tab play" },
            new UiKit.NavItem { Key = "rooms", Label = "Private", Icon = "layers", Command = "lobby.ui tab rooms" },
            new UiKit.NavItem { Key = "skins", Label = "Skins", Icon = "shirt", Command = "skins.ui open" },
            new UiKit.NavItem { Key = "top", Label = "Leaderboard", Icon = "trophy", Command = "lobby.ui tab top" },
            new UiKit.NavItem { Key = "settings", Label = "Settings", Icon = "settings", Command = "lobby.ui tab settings" },
        };

        private static string ColorOf(Mode mode) => mode.Pvp ? UiKit.Pvp : mode.Key == "raid" ? UiKit.Purple : UiKit.Build;

        private readonly Dictionary<ulong, string> _plotTab = new Dictionary<ulong, string>(), _arenaTab = new Dictionary<ulong, string>();

        private void OpenMenu(BasePlayer player, string tab)
        {
            switch (tab)
            {
                case "match": UiKit.Show(player, "match", "play", ui => DrawMatchmaking(ui, player)); break;
                case "rooms": UiKit.Show(player, "rooms", "rooms", ui => DrawRooms(ui, player)); break;
                case "build": UiKit.Show(player, "build", "play", ui => DrawBuild(ui, player)); break;
                case "loadouts": UiKit.Show(player, "loadouts", "play", ui => DrawLoadouts(ui, player)); break;
                case "raid": UiKit.Show(player, "raid", "play", ui => DrawRaids(ui, player)); break;
                case "top": UiKit.Show(player, "top", "top", ui => DrawTop(ui, player)); break;
                case "settings": UiKit.Show(player, "settings", "settings", ui => DrawSettings(ui, player)); break;
                default: UiKit.Show(player, "play", "play", ui => DrawPlay(ui, player)); break;
            }
        }

        private void DrawPlay(UiKit.Ui ui, BasePlayer player)
        {
            ui.Text(ui.Root, 0, 26, UiKit.WindowW, 40, "Choose your mode.", 32, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Display);
            ui.Text(ui.Root, 0, 68, UiKit.WindowW, 22, "Build creative bases, fight your friends, or raid each other.", 14, ui.T.Muted, TextAnchor.MiddleCenter);
            ModeCard(ui, 0, 28, "Build", "hammer", UiKit.Build, "hammer", "Start building", "lobby.ui tab build", "Creative building", "Your own building plot", BaseManager != null ? "Save and load bases" : "Godrocks and caves", "Building tools");
            ModeCard(ui, 1, 348, "PvP", "swords", UiKit.Pvp, "rifle.ak", "Find a match", "lobby.ui tab match", "1v1 with rating, 2v2", "Same weapon for everyone", "Primitive to tier 3", "Private matches with friends");
            ModeCard(ui, 2, 668, "Raid", "shield", UiKit.Purple, "rocket.launcher", "Raid simulator", "lobby.ui tab raid", "Two teams, two bases", "Place your saved bases", "Rockets, C4 and MLRS", "Public or private");

            System.Func<System.Func<Room, bool>, string, string> count = (fits, name) => { int n = _rooms.Count(x => x.Players.Count > 0 && fits(x)); return n + " " + name + (n == 1 ? " room" : " rooms"); };
            string[] facts = { BasePlayer.activePlayerList.Count + " online", count(x => x.ModeKey == "build", "build"), count(x => x.Mode.Pvp, "PvP"), count(Raids, "raid") };
            for (int i = 0; i < facts.Length; i++)
            {
                float x = 236 + i * 140;
                if (i == 0)
                {
                    if (ReactionTrainer != null) ui.Secondary(ui.Root, 28, 484, 150, 34, "Reaction range", "reaction.ui", "target");
                    if (AdminLevel(player.userID) > 0 && player.IsAdmin) ui.Primary(ui.Root, 832, 18, 140, 36, "Admin: on", "lobby.ui admin", UiKit.Success, "shield", 13);
                    else if (AdminLevel(player.userID) > 0) ui.Secondary(ui.Root, 832, 18, 140, 36, "Admin: off", "lobby.ui admin", "shield");
                }
                ui.Panel(ui.Root, x + 8, 497, 8, 8, i == 0 ? UiKit.Success : i == 1 ? UiKit.Build : i == 2 ? UiKit.Pvp : UiKit.Purple, 4);
                ui.Text(ui.Root, x + 24, 490, 120, 22, facts[i], 13, ui.T.Muted);
            }
        }

        private static void ModeCard(UiKit.Ui ui, int index, float x, string title, string icon, string color, string item, string action, string command, params string[] points)
        {
            const float w = 304, h = 350;
            string box = ui.Box(ui.Root, x, 116, w, h, ui.Step(index * 2));
            string card = ui.Tap(box, 0, 0, w, h, command, UiKit.Alpha(color, 0.26f), UiKit.Alpha(color, 0.36f), UiKit.Alpha(color, 0.44f), 20);
            ui.Outline(card, 0, 0, w, h, UiKit.Alpha(color, 0.8f), 20);
            ui.Item(card, item, 142, 10, 142);
            string tile = ui.Panel(card, 28, 28, 52, 52, color, 14);
            ui.Icon(tile, icon, 13, 13, 26, UiKit.White);
            ui.Text(card, 28, 94, 120, 36, title, 28, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            for (int i = 0; i < points.Length; i++)
            {
                ui.Icon(card, "check", 28, 157 + i * 28, 14, UiKit.White);
                ui.Text(card, 52, 152 + i * 28, 236, 24, points[i], 14, ui.T.Muted);
            }
            ui.Primary(card, 28, h - 68, 180, 40, action, command, color, null, 15);
        }

        // open raids on the left, a new one or the code of a private one on the right
        private void DrawRaids(UiKit.Ui ui, BasePlayer player)
        {
            ui.Header("Raid simulator", "Both teams place a base. When the preparation is over, only what lies in the boxes counts.", "lobby.ui tab play");
            var open = _rooms.Where(x => x.Players.Count > 0 && Raids(x) && (x.Code == "" || x.Players.Contains(player.userID))).ToList();
            string card = ui.Card(ui.Root, 28, 80, 560, 432);
            ui.Text(card, 20, 12, 300, 24, "Open raids", 13, ui.T.Muted);
            if (open.Count == 0)
            {
                ui.Icon(card, "shield", 260, 150, 40, ui.T.Faint);
                ui.Text(card, 0, 200, 560, 30, "No raid yet.", 22, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Display);
                ui.Text(card, 0, 230, 560, 20, "Open the first one, others can join it here.", 13, ui.T.Muted, TextAnchor.MiddleCenter);
            }
            else
            {
                string list = ui.Scroll(40, 122, 544, 378, open.Count * 64 - 8);
                for (int i = 0; i < open.Count; i++)
                {
                    var room = open[i];
                    bool full = room.Players.Count >= room.Max, inside = room.Players.Contains(player.userID);
                    string row = ui.Panel(list, 0, i * 64, 530, 56, ui.T.Fill, 12);
                    ui.Text(row, 16, 0, 40, 56, room.Id.ToString(), 22, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
                    ui.Text(row, 60, 9, 230, 20, Short(NameOf(room.Owner), 24), 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(row, 60, 29, 230, 18, KitText(room) + " · " + (ArenaOf(room)?.Name ?? "-"), 12, ui.T.Muted);
                    ui.Text(row, 300, 0, 100, 56, room.Players.Count + " / " + room.Max, 14, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
                    ui.Primary(row, 418, 11, 100, 34, inside ? "Open" : full ? "Full" : "Join", full && !inside ? null : "lobby.ui join " + room.Id, UiKit.Purple, null, 13);
                }
            }
            string side = ui.Card(ui.Root, 604, 80, 368, 432);
            ui.Item(side, "explosive.timed", 40, 34, 76);
            ui.Item(side, "rocket.launcher", 118, 6, 132);
            ui.Item(side, "ammo.rocket.mlrs", 252, 34, 76);
            string[] steps = { "Place a saved base or build one", "Fill boxes and lockers, then /build register", "The owner starts with /skip or the timer does", "Destroy the main tool cupboard to win" };
            for (int i = 0; i < steps.Length; i++)
            {
                string dot = ui.Panel(side, 24, 150 + i * 32, 22, 22, UiKit.Purple, 11);
                ui.Text(dot, 0, 0, 22, 22, (i + 1).ToString(), 12, UiKit.White, TextAnchor.MiddleCenter, UiKit.Strong);
                ui.Text(side, 58, 149 + i * 32, 296, 24, steps[i], 13, ui.T.Text);
            }
            bool can = RaidSim != null;
            ui.Primary(side, 24, 296, 320, 42, can ? "Open a public raid" : "Not available right now", can ? "lobby.ui raid public" : null, UiKit.Purple, "users", 15);
            ui.Secondary(side, 24, 346, 320, 34, "Open a private raid", can ? "lobby.ui raid private" : null, "lock");
            ui.Text(side, 24, 388, 170, 32, "Code of a private raid", 13, ui.T.Muted);
            ui.Field(side, 204, 388, 140, 32, "", "lobby.ui code", 4);
        }

        private void DrawRooms(UiKit.Ui ui, BasePlayer player)
        {
            Room mine;
            _roomOf.TryGetValue(player.userID, out mine);
            var open = _rooms.Where(r => r.Players.Count > 0 && r.Match == null && (r.Code == "" || r == mine)).ToList();
            ui.Header("Private matches", "Join a room, or create one and pick mode, arena and kit yourself.");
            if (open.Count == 0)
            {
                ui.Icon(ui.Root, "layers", 480, 170, 40, ui.T.Faint);
                ui.Text(ui.Root, 0, 222, UiKit.WindowW, 30, "No rooms yet.", 22, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Display);
                ui.Text(ui.Root, 0, 252, UiKit.WindowW, 20, "Create the first one, others can join it here.", 13, ui.T.Muted, TextAnchor.MiddleCenter);
                ui.Primary(ui.Root, 415, 292, 170, 42, "Create room", "lobby.ui create", UiKit.Build, "plus");
                SoloButton(ui, player, 832);
                return;
            }
            if (mine != null) ui.Danger(ui.Root, 852, 18, 120, 36, "Leave room", "lobby.ui leave");
            else ui.Primary(ui.Root, 832, 18, 140, 36, "Create room", "lobby.ui create", UiKit.Build, "plus", 13);
            if (mine == null) SoloButton(ui, player, 680);

            const float w = 177, h = 208, gap = 14.75f;
            // two rows of five are in view, the rest scrolls; the bar stands in the margin right of the cards
            string list = ui.Scroll(28, 80, 960, 2 * h + gap, ((open.Count + 4) / 5) * (h + gap) - gap);
            for (int i = 0; i < open.Count; i++)
            {
                var room = open[i];
                var mode = room.Mode;
                bool full = room.Players.Count >= room.Max;
                string box = ui.Box(list, i % 5 * (w + gap), i / 5 * (h + gap), w, h, ui.Step(i));
                string card = ui.Card(box, 0, 0, w, h);
                ui.Text(card, 16, 12, 60, 32, room.Id.ToString(), 24, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
                ui.Text(card, 80, 14, w - 96, 28, room.Players.Count + " / " + room.Max, 14, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
                ui.Badge(card, 16, 54, mode.Name, ColorOf(mode));
                ui.Text(card, 16, 80, w - 32, 20, ArenaOf(room)?.Name ?? "No arena", 13, ui.T.Text);
                ui.Text(card, 16, 100, w - 32, 18, KitText(room), 12, ui.T.Muted);
                ui.Icon(card, "crown", 16, 126, 12, UiKit.Warn);
                ui.Text(card, 33, 122, w - 49, 20, Short(NameOf(room.Owner), 20), 12, ui.T.Muted);
                if (room == mine)
                {
                    ui.Outline(card, 0, 0, w, h, ColorOf(mode), 16, 2);
                    ui.Primary(card, 16, h - 50, w - 32, 34, "Room settings", "lobby.ui join " + room.Id, ColorOf(mode), null, 13);
                }
                else ui.Primary(card, 16, h - 50, w - 32, 34, full ? "Full" : "Join", full ? null : "lobby.ui join " + room.Id, ColorOf(mode), null, 13);
            }
        }

        private void DrawMatchmaking(UiKit.Ui ui, BasePlayer player)
        {
            int size;
            if (!_teamSize.TryGetValue(player.userID, out size)) size = 1;
            var ticket = TicketOf(player);
            ui.Header("Find a match", "One round, then straight into the next one with a new kit. Everyone has the same. 1v1 moves your rating.", "lobby.ui tab play");
            ui.Segments(ui.Root, 792, 20, 180, 32, new[] { new[] { "1", "1v1" }, new[] { "2", "2v2" } }, size.ToString(), "lobby.ui size");
            const float w = 304, h = 192, gap = 16;
            for (int i = 0; i < Playlists.Length; i++)
            {
                var list = Playlists[i];
                bool open = size == 1 || !list.SoloOnly, on = ticket != null && ticket.List == list && ticket.Size == size;
                int waiting = _queue.Count(t => t.List == list && t.Size == size);
                string box = ui.Box(ui.Root, 28 + i % 3 * (w + gap), 76 + i / 3 * (h + gap), w, h, ui.Step(i));
                string card = open ? ui.CardTap(box, 0, 0, w, h, "lobby.ui search " + list.Key) : ui.Panel(box, 0, 0, w, h, ui.T.Quiet, 16);
                if (on) ui.Outline(card, 0, 0, w, h, UiKit.Pvp, 16, 2);
                ui.Item(card, list.Item, 168, 34, 124);
                string tile = ui.Panel(card, 18, 18, 38, 38, open ? UiKit.Pvp : ui.T.Fill, 10);
                ui.Icon(tile, list.Icon, 10, 10, 18, UiKit.White);
                ui.Text(card, 18, 66, 190, 26, list.Name, 20, open ? ui.T.Text : ui.T.Faint, TextAnchor.MiddleLeft, UiKit.Display);
                ui.Text(card, 18, 92, 160, 34, list.Desc, 12, open ? ui.T.Muted : ui.T.Faint, TextAnchor.UpperLeft);
                ui.Text(card, 18, 146, w - 36, 28, !open ? "1v1 only" : on ? "Searching, click to stop" : waiting > 0 ? waiting + " searching, join them" : "Click to search", 13,
                    !open ? ui.T.Faint : on ? UiKit.Ink(UiKit.Pvp) : waiting > 0 ? UiKit.Ink(UiKit.Success) : ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
            }
            ui.Text(ui.Root, 28, 490, 590, 32, ticket != null ? "Searching for " + ticket.List.Name + " " + ticket.Size + "v" + ticket.Size + ". You can keep training in the lobby." : "Want to fight friends only? Open a private match.", 13, ui.T.Muted);
            ui.Secondary(ui.Root, 660, 488, 140, 36, "Loadouts", "lobby.ui tab loadouts", "layers");
            ui.Secondary(ui.Root, 812, 488, 160, 36, "Private matches", "lobby.ui tab rooms", "lock");
        }

        // middle mouse during a matchmade fight: the score, nothing to set
        private void DrawMatch(UiKit.Ui ui, BasePlayer player, Room room)
        {
            ui.Header(room.Match.Name + " · " + WeaponName(room.WeaponKey), (ArenaOf(room)?.Name ?? "-") + ", one round. Then the next match with a new kit, until you leave.");
            ui.Danger(ui.Root, 720, 18, 120, 36, "Leave", "lobby.ui leave");
            ui.Primary(ui.Root, 852, 18, 120, 36, "Play", "lobby.ui close", UiKit.Pvp, "play");
            ui.Text(ui.Root, 0, 76, UiKit.WindowW, 64, RunText(player), 52, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Display);
            ui.Text(ui.Root, 0, 140, UiKit.WindowW, 22, "Rounds won and lost", 13, ui.T.Muted, TextAnchor.MiddleCenter);
            for (int side = 0; side < 2; side++)
            {
                string card = ui.Card(ui.Root, 28 + side * 480, 176, 464, 180);
                ui.Text(card, 20, 12, 200, 26, room.Mode.Teams ? (side == 0 ? "Red" : "Blue") : "Player " + (side + 1), 13, ui.T.Muted);
                int row = 0;
                for (int i = 0; i < room.Players.Count; i++)
                {
                    ulong id = room.Players[i];
                    int team;
                    if ((room.Team.TryGetValue(id, out team) ? team : i % 2) != side) continue;
                    ui.Text(card, 20, 46 + row * 40, 300, 32, Short(NameOf(id), 24), 17, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(card, 320, 46 + row++ * 40, 124, 32, room.Out.Contains(id) ? "Out" : "Fighting", 15, ui.T.Muted, TextAnchor.MiddleRight);
                }
            }
        }

        private string RunText(BasePlayer player)
        {
            int[] run;
            return _run.TryGetValue(player.userID, out run) ? run[0] + " : " + run[1] : "0 : 0";
        }

        private void SoloButton(UiKit.Ui ui, BasePlayer player, float x)
        {
            if (_solo.Contains(player.userID)) ui.Primary(ui.Root, x, 18, 140, 36, "Show players", "lobby.ui solo", UiKit.Success, "users", 13);
            else ui.Secondary(ui.Root, x, 18, 140, 36, "Train solo", "lobby.ui solo", "crosshair");
        }

        private static string KitText(Room room)
        {
            if (Raids(room)) return room.Phase == "prep" ? "Preparing" : room.Phase == "raid" ? "Raid is running" : "Finished";
            if (!room.Mode.Pvp) return "Creative";
            var kit = room.Kits[0];
            string key = kit.Armor != "auto" ? kit.Armor : room.ModeKey == "gungame" ? "roadsign" : ArmorFor(kit.Guns[0]);
            string armor = key == "none" ? "No armor" : Armors.First(a => a.Key == key).Name;
            return room.ModeKey == "gungame" ? "All weapons · " + armor : kit.Guns.Count > 1 ? "Random out of " + kit.Guns.Count : WeaponName(kit.Guns[0]) + " · " + armor;
        }

        private static string Short(string text, int max) => text.Length <= max ? text : text.Substring(0, max - 1) + "…";

        private static readonly string[][] PlotTabs = { new[] { "Biome", "Plots" }, new[] { "Godrocks", "Godrocks" }, new[] { "Caves", "Caves" } };

        private void DrawBuild(UiKit.Ui ui, BasePlayer player)
        {
            string tab;
            if (!_plotTab.TryGetValue(player.userID, out tab)) tab = "Biome";
            ui.Header("Build", "Pick a place. You get your own building room there.", "lobby.ui tab play");
            ui.Segments(ui.Root, 672, 20, 300, 32, PlotTabs, tab, "lobby.ui plots");

            ui.Secondary(ui.Root, 548, 20, 112, 32, "All places", "lobby.ui biomes", "map", 12);
            bool cards = tab == "Biome" && _plots.Any(a => Biomes.Any(b => b[0] == BiomeOf(a)));
            if (cards) DrawBiomeCards(ui, player);
            var list = cards ? new List<Arena>() : _arenas.Where(a => a.Build && a.Category == tab).Take(20).ToList();
            int columns = list.Count > 16 ? 5 : 4;        // the islands lie in rows of five
            const float h = 66, gap = 12;
            float w = (944f - (columns - 1) * gap) / columns;
            for (int i = 0; i < list.Count; i++)
            {
                var claim = ClaimOf(list[i]);
                bool closed = Taken(player, list[i]);
                string box = ui.Box(ui.Root, 28 + i % columns * (w + gap), 80 + i / columns * (h + gap), w, h, ui.Step(i / columns));
                string card = closed ? ui.Panel(box, 0, 0, w, h, ui.T.Quiet, 14) : ui.CardTap(box, 0, 0, w, h, "lobby.ui build " + list[i].Key, 14);
                string tile = ui.Panel(card, 14, 14, 38, 38, claim == null ? ui.T.Fill : UiKit.Build, 10);
                ui.Icon(tile, closed ? "lock" : tab == "Biome" ? "leaf" : tab == "Caves" ? "flag" : "hexagon", 10, 10, 18, ui.T.Text);
                ui.Text(card, 64, 13, w - 74, 20, list[i].Name, 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(card, 64, 33, w - 74, 18, PlaceText(player, list[i]), 12, claim == null ? ui.T.Muted : UiKit.Ink(UiKit.Build));
            }

            Room room;
            bool tools = player.IsAdmin || _roomOf.TryGetValue(player.userID, out room) && Builds(room), bases = BaseManager != null;
            ToolCard(ui, 28, bases ? 466 : 944, "wrench", "Building tools", tools ? "Grades, skins, colors and symmetry" : "Available as soon as you are in a build room", tools ? "menu.open" : null);
            if (bases) ToolCard(ui, 506, 466, "folder-open", "Saved bases", tools ? "Place, record and plan your bases" : "Look at your bases and place one", "base.ui open");
        }

        private static readonly string[][] Biomes = { new[] { "grass", "Grass" }, new[] { "desert", "Desert" }, new[] { "snow", "Snow" }, new[] { "tundra", "Tundra" }, new[] { "jungle", "Jungle" } };

        // one picture per biome of this map, a click leads to the next free island there
        private void DrawBiomeCards(UiKit.Ui ui, BasePlayer player)
        {
            const float w = 179f, h = 316f, gap = 12.25f;
            int i = 0;
            foreach (var biome in Biomes)
            {
                var all = _plots.Where(a => BiomeOf(a) == biome[0]).ToList();
                if (all.Count == 0) continue;
                ulong holder;
                bool mine = all.Any(a => _owners.TryGetValue(a.Key, out holder) && holder == player.userID);
                int free = all.Count(a => !_owners.ContainsKey(a.Key) && ClaimOf(a) == null);
                string box = ui.Box(ui.Root, 28 + i * (w + gap), 80, w, h, ui.Step(i++));
                string card = mine || free > 0 ? ui.CardTap(box, 0, 0, w, h, "lobby.ui biome " + biome[0]) : ui.Card(box, 0, 0, w, h);
                ui.Picture(card, "biome-" + biome[0], 8, 8, w - 16, 232, 12);
                ui.Text(card, 0, 246, w, 32, biome[1], 22, mine || free > 0 ? ui.T.Text : ui.T.Faint, TextAnchor.MiddleCenter, UiKit.Display);
                ui.Text(card, 0, 278, w, 22, mine ? "Your plot" : free > 0 ? free + " free" : "All taken", 13, mine ? UiKit.Ink(UiKit.Build) : ui.T.Muted, TextAnchor.MiddleCenter);
                if (mine) ui.Outline(card, 0, 0, w, h, UiKit.Build, 16, 2);
            }
        }

        // ---------- build menu, page "Biomes": all islands with a picture ----------

        private void OpenBiomes(BasePlayer player)
        {
            ShowBiomes(player);
            StartPictures(false);
        }

        // the other tabs of the build menu only for who may build right now
        private void ShowBiomes(BasePlayer player) => UiKit.ShowBuild(player, "biomes", !player.IsAdmin && !CanUseBases(player), true, ui => DrawBiomes(ui, player));

        private string ClaimText(Room claim) => claim == null ? "Free" : Raids(claim) ? "Raid room " + claim.Id : Short(NameOf(claim.Owner), 14) + " · " + claim.Players.Count + " building";

        // an island of somebody else who is not in his team
        private bool Taken(BasePlayer player, Arena a)
        {
            ulong holder;
            return _owners.TryGetValue(a.Key, out holder) && holder != player.userID && !MayEnter(player, a.Key);
        }

        private string PlaceText(BasePlayer player, Arena a)
        {
            ulong holder;
            if (!_owners.TryGetValue(a.Key, out holder)) return ClaimText(ClaimOf(a));
            return holder == player.userID ? "Your plot" : Taken(player, a) ? "Taken by " + Short(NameOf(holder), 16) : ClaimOf(a) == null ? "Plot of " + Short(NameOf(holder), 16) : ClaimText(ClaimOf(a));
        }

        private void DrawBiomes(UiKit.Ui ui, BasePlayer player)
        {
            Room room;
            var here = _roomOf.TryGetValue(player.userID, out room) ? ArenaOf(room) : null;
            if (here != null && !here.Build) here = null;

            const float left = 290f, photo = left * 9f / 16f, page = UiKit.BoardPage;
            string now = ui.Strip(ui.Root, 0, 0, left, 72 + photo, "Current island");
            if (here == null) ui.Text(now, 14, 24, left - 28, photo + 40, "You are not on an island.\nClick one to build there.", 14, ui.T.Muted, TextAnchor.MiddleCenter);
            else
            {
                IslandPicture(ui, now, here, 0, 24, left, photo);
                ui.Text(now, 10, 26 + photo, 150, 24, here.Name, 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(now, 130, 26 + photo, left - 140, 24, SizeText(here), 12, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);
                ui.Text(now, 10, 46 + photo, left - 20, 20, PlaceText(player, here), 12, ui.T.Accent);
            }
            ui.Outline(now, 0, 0, left, 72 + photo, ui.T.Accent, 0, 2);

            float top = 80 + photo;
            var caves = _arenas.Where(a => a.Build && a.Category == "Caves").ToList();
            string list = ui.Strip(ui.Root, 0, top, left, page - top, "Caves");
            float row = Mathf.Min(30f, (page - top - 34f) / Mathf.Max(1, caves.Count));
            for (int i = 0; i < caves.Count; i++)
            {
                var claim = ClaimOf(caves[i]);
                bool on = caves[i] == here;
                string line = on ? ui.Panel(list, 8, 29 + i * row, left - 16, row - 3, ui.T.Accent) : ui.Tap(list, 8, 29 + i * row, left - 16, row - 3, "lobby.ui build " + caves[i].Key, ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 0);
                ui.Text(line, 10, 0, 110, row - 3, caves[i].Name, 13, on ? UiKit.Hex("#160A02") : ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(line, 110, 0, left - 136, row - 3, on ? "You are here" : ClaimText(claim), 12, on ? UiKit.Hex("#160A02") : claim == null ? ui.T.Muted : ui.T.Accent, TextAnchor.MiddleRight);
            }

            const float x0 = left + 8f, w = 216f, gap = 8f, h = w * 9f / 16f + 44f, head = 30f;
            var groups = new[] { new[] { "Biome", "Flat islands" }, new[] { "Godrocks", "Godrock islands" } }
                .Select(g => new { Title = g[1], List = _arenas.Where(a => a.Build && a.Category == g[0]).ToList() }).Where(g => g.List.Count > 0).ToList();
            string grid = ui.Scroll(x0, 0, UiKit.BoardW - x0, page, groups.Sum(g => head + (g.List.Count + 3) / 4 * (h + gap)));
            float y = 0f;
            foreach (var g in groups)
            {
                ui.Text(ui.Panel(grid, 0, y, 4 * w + 3 * gap, head - 6, ui.T.Window), 10, 0, 400, head - 6, g.Title.ToUpperInvariant(), 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                y += head;
                for (int i = 0; i < g.List.Count; i++)
                {
                    var a = g.List[i];
                    var claim = ClaimOf(a);
                    float x = i % 4 * (w + gap), at = y + i / 4 * (h + gap);
                    string card = a == here || Taken(player, a) ? ui.Panel(grid, x, at, w, h, ui.T.Quiet) : ui.Tap(grid, x, at, w, h, "lobby.ui build " + a.Key, ui.T.Quiet, ui.T.CardHover, ui.T.CardPressed, 0);
                    IslandPicture(ui, card, a, 0, 0, w, w * 9f / 16f);
                    ui.Text(card, 10, h - 42, 130, 20, a.Name, 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(card, 126, h - 42, w - 136, 20, SizeText(a), 11, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);
                    ui.Text(card, 10, h - 23, w - 20, 18, a == here ? "You are here" : PlaceText(player, a), 12, a == here || claim != null || _owners.ContainsKey(a.Key) ? ui.T.Accent : ui.T.Muted);
                    ui.Outline(card, 0, 0, w, h, a == here ? ui.T.Accent : ui.T.Edge, 0, a == here ? 2 : 1);
                }
                y += (g.List.Count + 3) / 4 * (h + gap);
            }
        }

        private static string SizeText(Arena a) => a.Lazy ? "Cave" : 2 * PlotHalf + " × " + 2 * PlotHalf + " m";

        private void IslandPicture(UiKit.Ui ui, string parent, Arena a, float x, float y, float w, float h)
        {
            uint crc;
            if (_pictures.TryGetValue(a.Key, out crc)) ui.Photo(parent, crc, x, y, w, h, 0);
            else ui.Icon(ui.Panel(parent, x, y, w, h, ui.T.Card), a.Lazy ? "flag" : "map", w / 2f - 14, h / 2f - 14, 28, ui.T.Faint);
        }

        // ---------- pictures of the islands: rays from a camera on the server, a few per frame, kept as files ----------

        private const int PictureW = 288, PictureH = 162;
        private const double PictureBudget = 3.5;      // milliseconds per frame
        private readonly Dictionary<string, uint> _pictures = new Dictionary<string, uint>();
        private Coroutine _painter;

        private static bool HasPicture(Arena a) => a.Build && !a.Lazy;

        // the place is part of the name: another map gets its own pictures
        private static string PictureFile(Arena a) => System.IO.Path.Combine(Interface.Oxide.DataDirectory, "Lobby_Pictures",
            string.Format(CultureInfo.InvariantCulture, "{0}_{1:0}_{2:0.0}_{3:0}.jpg", a.Key, a.Center.x, a.Center.y, a.Center.z));

        private bool LoadPicture(Arena a)
        {
            if (_pictures.ContainsKey(a.Key)) return true;
            string file = PictureFile(a);
            if (!System.IO.File.Exists(file)) return false;
            _pictures[a.Key] = UiKit.Store(System.IO.File.ReadAllBytes(file));
            return true;
        }

        private bool StartPictures(bool again)
        {
            if (_painter != null) return false;
            var todo = _arenas.Where(a => HasPicture(a) && (again || !_pictures.ContainsKey(a.Key))).ToList();
            if (todo.Count > 0) _painter = ServerMgr.Instance.StartCoroutine(PaintAll(todo, again));
            return true;
        }

        private System.Collections.IEnumerator PaintAll(List<Arena> todo, bool again)
        {
            yield return null;      // all from files = done in one go, _painter has to be set before that
            float start = Time.realtimeSinceStartup;
            double longest = 0;
            var watch = new System.Diagnostics.Stopwatch();
            for (int i = 0; i < todo.Count; i++)
            {
                if (again || !LoadPicture(todo[i]))
                {
                    var job = Paint(todo[i]);
                    while (true)
                    {
                        watch.Restart();
                        bool more = false;
                        try { more = job.MoveNext(); }
                        catch (System.Exception e) { PrintError("Picture of " + todo[i].Key + ": " + e.Message); }     // the others still get theirs
                        longest = System.Math.Max(longest, watch.Elapsed.TotalMilliseconds);
                        yield return null;
                        if (!more) break;
                    }
                }
                if (i % 4 != 3 && i != todo.Count - 1) continue;
                foreach (var p in BasePlayer.activePlayerList) if (UiKit.PageOf(p) == "biomes") ShowBiomes(p);
            }
            _painter = null;
            if (again) Puts("lobby.pictures: " + todo.Count(a => _pictures.ContainsKey(a.Key)) + " of " + todo.Count + " pictures, longest frame " + longest.ToString("0.0") + " ms, " + (Time.realtimeSinceStartup - start).ToString("0.0") + " s");
        }

        // RCON: makes every picture again and says how long it took
        [ConsoleCommand("lobby.pictures")]
        private void CmdPictures(ConsoleSystem.Arg arg)
        {
            if (arg.Connection == null && !StartPictures(true)) Puts("lobby.pictures: already at work");
        }

        private static readonly Vector3 PictureSun = new Vector3(-0.55f, 0.7f, -0.2f).normalized;

        private System.Collections.IEnumerator Paint(Arena a)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int solid = LayerMask.GetMask("Terrain", "World");
            var eye = a.Center + new Vector3(-0.62f * PlotHalf, 34f, -0.72f * PlotHalf);
            eye.y = Mathf.Max(eye.y, TerrainMeta.HeightMap.GetHeight(eye) + 14f);
            var turn = Quaternion.LookRotation(a.Center + Vector3.up * 7f - eye);
            var back = Quaternion.Inverse(turn);
            float zoom = PictureH / 2f / Mathf.Tan(29f * Mathf.Deg2Rad);
            var px = new Color[PictureW * PictureH];
            var depth = new float[px.Length];
            int biome = TerrainMeta.BiomeMap.GetBiomeMaxType(a.Center);
            for (int i = 0; i < px.Length; i++)
            {
                if ((i & 31) == 0 && watch.Elapsed.TotalMilliseconds > PictureBudget) { yield return null; watch.Restart(); }
                var dir = turn * new Vector3(i % PictureW - PictureW / 2f, i / PictureW - PictureH / 2f, zoom).normalized;
                var sky = Color.Lerp(new Color(0.74f, 0.83f, 0.9f), new Color(0.33f, 0.53f, 0.78f), Mathf.Clamp01(dir.y * 2.2f));
                RaycastHit hit;
                bool ground = Physics.Raycast(eye, dir, out hit, 900f, solid, QueryTriggerInteraction.Ignore);
                float far = ground ? hit.distance : 1200f, sea = dir.y < 0f ? -eye.y / dir.y : float.MaxValue;
                Color c;
                if (sea < far || ground && TerrainMeta.WaterMap.GetHeight(hit.point) > hit.point.y + 0.1f)
                {
                    far = Mathf.Min(far, sea);
                    c = Color.Lerp(new Color(0.12f, 0.27f, 0.36f), sky, 0.3f + 0.4f * (1f + dir.y));
                }
                else if (!ground) { px[i] = sky; depth[i] = 1200f; continue; }
                else
                {
                    c = hit.collider is TerrainCollider ? GroundColour(hit.point) : RockColour(hit.point, hit.normal);
                    float light = Mathf.Max(0f, Vector3.Dot(hit.normal, PictureSun));
                    if (light > 0f && Physics.Raycast(hit.point + hit.normal * 0.15f, PictureSun, 120f, solid, QueryTriggerInteraction.Ignore)) light = 0f;
                    c *= 0.5f + 0.62f * light;
                }
                px[i] = Color.Lerp(c, sky, Mathf.Clamp01((far - 120f) / 700f));
                depth[i] = far;
            }

            // trees have no leaves on the server: a cone or a ball in front of what is behind them
            var trees = new List<TreeEntity>();
            Vis.Entities(a.Center, 220f, trees, LayerMask.GetMask("Tree"));
            foreach (var tree in trees.Distinct().Where(t => t != null && !t.IsDestroyed).OrderByDescending(t => (t.transform.position - eye).sqrMagnitude).ToList())
            {
                if (watch.Elapsed.TotalMilliseconds > PictureBudget) { yield return null; watch.Restart(); }
                if (tree == null || tree.IsDestroyed) continue;
                string kind = tree.ShortPrefabName;
                bool cone = kind.Contains("pine") || kind.Contains("douglas") || kind.Contains("fir") || kind.Contains("spruce"), palm = kind.Contains("palm");
                float tall = Mathf.Clamp(tree.bounds.size.y, 5f, 24f), wide = cone ? tall * 0.2f : palm ? 2.6f : tall * 0.32f;
                float low = cone ? 0.12f : palm ? 0.72f : 0.3f;
                var foot = back * (tree.transform.position + Vector3.up * tall * low - eye);
                var tip = back * (tree.transform.position + Vector3.up * tall - eye);
                if (foot.z < 6f || tip.z < 6f) continue;
                var leaf = kind.Contains("dead") || kind.Contains("snag") ? new Color(0.38f, 0.33f, 0.28f) : palm ? new Color(0.36f, 0.46f, 0.2f) : cone ? new Color(0.17f, 0.27f, 0.17f) : new Color(0.29f, 0.4f, 0.17f);
                if (biome == TerrainBiome.ARCTIC) leaf = Color.Lerp(leaf, new Color(0.86f, 0.9f, 0.94f), 0.45f);
                float x = PictureW / 2f + tip.x / tip.z * zoom, y0 = PictureH / 2f + foot.y / foot.z * zoom, y1 = PictureH / 2f + tip.y / tip.z * zoom, r = wide / foot.z * zoom;
                for (int y = Mathf.Max(0, (int)y0); y <= Mathf.Min(PictureH - 1, (int)y1); y++)
                {
                    float t = Mathf.Clamp01((y - y0) / Mathf.Max(1f, y1 - y0));
                    float half = cone ? r * (1f - t) * (y % 3 == 0 ? 0.75f : 1f) : r * Mathf.Sqrt(Mathf.Max(0f, 1f - (2f * t - 1f) * (2f * t - 1f)));
                    for (int at = Mathf.Max(0, Mathf.CeilToInt(x - half)); at <= Mathf.Min(PictureW - 1, (int)(x + half)); at++)
                    {
                        int i = y * PictureW + at;
                        if (depth[i] < foot.z - wide) continue;
                        px[i] = leaf * (0.72f + 0.25f * t - 0.22f * (at - x) / Mathf.Max(1f, half) + 0.16f * Mathf.PerlinNoise(at * 0.7f, y * 0.7f));
                    }
                }
            }
            yield return null;

            var image = new Texture2D(PictureW, PictureH, TextureFormat.RGB24, false);
            image.SetPixels(px);
            var bytes = image.EncodeToJPG(88);
            UnityEngine.Object.Destroy(image);
            string file = PictureFile(a);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file));
            System.IO.File.WriteAllBytes(file, bytes);
            _pictures[a.Key] = UiKit.Store(bytes);
        }

        private static Color GroundColour(Vector3 p)
        {
            int biome = TerrainMeta.BiomeMap.GetBiomeMaxType(p);
            bool arid = biome == TerrainBiome.ARID;
            Color c;
            switch (TerrainMeta.SplatMap.GetSplatMaxType(p))
            {
                case TerrainSplat.SNOW: c = new Color(0.88f, 0.91f, 0.95f); break;
                case TerrainSplat.SAND: c = arid ? new Color(0.76f, 0.57f, 0.38f) : new Color(0.78f, 0.7f, 0.53f); break;
                case TerrainSplat.ROCK: c = arid ? new Color(0.62f, 0.45f, 0.32f) : new Color(0.46f, 0.44f, 0.42f); break;
                case TerrainSplat.GRASS: c = arid ? new Color(0.62f, 0.5f, 0.3f) : biome == TerrainBiome.TUNDRA ? new Color(0.5f, 0.46f, 0.25f) : new Color(0.36f, 0.45f, 0.19f); break;
                case TerrainSplat.FOREST: c = biome == TerrainBiome.TUNDRA ? new Color(0.44f, 0.35f, 0.2f) : new Color(0.29f, 0.34f, 0.17f); break;
                case TerrainSplat.STONES: case TerrainSplat.GRAVEL: c = new Color(0.52f, 0.49f, 0.45f); break;
                default: c = arid ? new Color(0.66f, 0.47f, 0.31f) : new Color(0.42f, 0.34f, 0.24f); break;
            }
            return c * (0.84f + 0.2f * Mathf.PerlinNoise(p.x * 0.11f + 500f, p.z * 0.11f + 500f) + 0.12f * Mathf.PerlinNoise(p.x * 1.3f + 500f, p.z * 1.3f + 500f));
        }

        private static Color RockColour(Vector3 p, Vector3 normal)
        {
            int biome = TerrainMeta.BiomeMap.GetBiomeMaxType(p);
            if (biome == TerrainBiome.ARCTIC && normal.y > 0.62f) return new Color(0.86f, 0.89f, 0.93f);
            var c = biome == TerrainBiome.ARID ? new Color(0.68f, 0.5f, 0.35f) : new Color(0.47f, 0.45f, 0.43f);
            return c * (0.85f + 0.3f * Mathf.PerlinNoise((p.x + p.z) * 0.35f + 500f, p.y * 0.9f + 500f));
        }

        private static void ToolCard(UiKit.Ui ui, float x, float w, string icon, string title, string text, string command)
        {
            string card = command == null ? ui.Panel(ui.Root, x, 412, w, 92, ui.T.Quiet, 16) : ui.CardTap(ui.Root, x, 412, w, 92, command);
            ui.Icon(card, icon, 24, 33, 26, command == null ? ui.T.Faint : ui.T.Text);
            ui.Text(card, 70, 22, w - 120, 26, title, 17, command == null ? ui.T.Faint : ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            ui.Text(card, 70, 47, w - 120, 20, text, 13, ui.T.Muted);
            if (command != null) ui.Icon(card, "chevron-right", w - 40, 37, 18, ui.T.Faint);
        }

        private void DrawTop(UiKit.Ui ui, BasePlayer player)
        {
            ui.Header("Leaderboard", "Ranked 1v1 decides the rating.");
            string table = ui.Card(ui.Root, 28, 80, 640, 432);
            float[] at = { 20, 64, 330, 420, 520 };
            string[] heads = { "#", "Player", "Rating", "Won / lost", "K/D" };
            for (int i = 0; i < heads.Length; i++) ui.Text(table, at[i], 12, 120, 24, heads[i], 12, ui.T.Muted);
            var top = _stats.OrderByDescending(s => s.Value.Elo).Take(10).ToList();
            for (int i = 0; i < top.Count; i++)
            {
                var s = top[i].Value;
                string row = ui.Box(table, 8, 42 + i * 38, 624, 36, ui.Step(i));
                if (top[i].Key == player.userID) ui.Panel(row, 0, 0, 624, 36, UiKit.Alpha(UiKit.Build, 0.55f), 10);
                else if (i > 0) ui.Panel(row, 12, -1, 600, 1, ui.T.Line);
                ui.Text(row, at[0] - 8, 0, 36, 36, (i + 1).ToString(), 14, i == 0 ? UiKit.Warn : ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(row, at[1] - 8, 0, 260, 36, Short(UiKit.Plain(s.Name ?? top[i].Key.ToString()), 28), 14, ui.T.Text);
                ui.Text(row, at[2] - 8, 0, 80, 36, s.Elo.ToString(), 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(row, at[3] - 8, 0, 90, 36, s.Wins + " / " + s.Losses, 14, ui.T.Muted);
                ui.Text(row, at[4] - 8, 0, 100, 36, Kd(s), 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            }
            if (top.Count == 0) ui.Text(table, 0, 180, 640, 30, "Nobody has played yet. Be the first.", 14, ui.T.Muted, TextAnchor.MiddleCenter);

            var mine = StatsOf(player);
            string card = ui.Card(ui.Root, 684, 80, 288, 432);
            ui.Text(card, 24, 20, 240, 22, "Your rating", 13, ui.T.Muted);
            ui.Text(card, 24, 42, 240, 56, mine.Elo.ToString(), 46, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            string[][] facts =
            {
                new[] { "Duels won", mine.Wins.ToString() }, new[] { "Duels lost", mine.Losses.ToString() }, new[] { "Kills", mine.Kills.ToString() }, new[] { "Deaths", mine.Deaths.ToString() },
                new[] { "K/D", Kd(mine) },
                new[] { "Headshots", HeadRate(mine) },
            };
            for (int i = 0; i < facts.Length; i++)
            {
                ui.Panel(card, 24, 110 + i * 42, 240, 1, ui.T.Line);
                ui.Text(card, 24, 111 + i * 42, 160, 41, facts[i][0], 14, ui.T.Muted);
                ui.Text(card, 164, 111 + i * 42, 100, 41, facts[i][1], 15, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
            }
            ui.Primary(card, 24, 372, 240, 38, "Play ranked", "lobby.ui tab match", UiKit.Pvp, "swords");
        }

        private void DrawSettings(UiKit.Ui ui, BasePlayer player)
        {
            var p = UiKit.PrefsOf(player);
            ui.Header("Settings", "Only for you, saved on this server.");
            var rows = new[]
            {
                new { Key = "motion", Icon = "sparkles", Name = "Animations", Text = "Menus and pages fade in and out", On = !p.NoMotion },
                new { Key = "stats", Icon = "target", Name = "Aim statistics", Text = "Shots, accuracy and headshots in the top right corner of the lobby", On = !p.NoAimStats },
                new { Key = "hint", Icon = "mouse", Name = "Menu hint", Text = "Shows below the compass which button opens the menu", On = !p.NoHint },
            };
            string card = ui.Card(ui.Root, 28, 80, 944, rows.Length * 76);
            for (int i = 0; i < rows.Length; i++)
            {
                float y = i * 76;
                if (i > 0) ui.Panel(card, 76, y, 844, 1, ui.T.Line);
                string tile = ui.Panel(card, 24, y + 20, 36, 36, ui.T.Fill, 10);
                ui.Icon(tile, rows[i].Icon, 9, 9, 18, ui.T.Text);
                ui.Text(card, 76, y + 17, 600, 22, rows[i].Name, 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(card, 76, y + 39, 700, 20, rows[i].Text, 13, ui.T.Muted);
                ui.Toggle(card, 876, y + 25, rows[i].On, "lobby.ui set " + rows[i].Key);
            }
        }

        private void ChangeSetting(BasePlayer player, string key)
        {
            var p = UiKit.PrefsOf(player);
            switch (key)
            {
                case "motion": p.NoMotion = !p.NoMotion; break;
                case "stats": p.NoAimStats = !p.NoAimStats; break;
                case "hint": p.NoHint = !p.NoHint; ShowHud(player); break;
                default: return;
            }
            UiKit.SavePrefs();
            OpenMenu(player, "settings");
        }

        private static string IconOf(string mode)
        {
            switch (mode)
            {
                case "tdm": return "users";
                case "duel": return "crosshair";
                case "ranked": return "trophy";
                case "facecheck": return "shield";
                case "gungame": return "repeat";
                case "build": return "hammer";
                case "raid": return "shield";
                default: return "swords";
            }
        }

        private void OpenRoom(BasePlayer player, string arenaTab = null)
        {
            Room room;
            if (!_roomOf.TryGetValue(player.userID, out room)) return;
            if (Raids(room)) { RaidSim?.Call("RaidPage", player); return; }
            if (arenaTab != null) _arenaTab[player.userID] = arenaTab;
            UiKit.Show(player, "room", "rooms", ui => DrawRoom(ui, player, room));
        }

        private void DrawRoom(UiKit.Ui ui, BasePlayer player, Room room)
        {
            if (room.Match != null) { DrawMatch(ui, player, room); return; }
            var mode = room.Mode;
            bool owner = room.Owner == player.userID;
            string color = ColorOf(mode);
            var choices = Modes.Where(m => m.Key != "ranked" && m.Key != "raid").ToList();      // the rating moves in matchmaking only
            ui.Header("Room " + room.Id + " · " + mode.Name, mode.Desc + (owner ? ". You are the owner." : ". Owner: " + NameOf(room.Owner)), "lobby.ui tab rooms");
            ui.Danger(ui.Root, 720, 18, 120, 36, "Leave room", "lobby.ui leave");
            ui.Primary(ui.Root, 852, 18, 120, 36, "Play", "lobby.ui close", color, "play");

            // modes
            string modes = ui.Card(ui.Root, 28, 76, 204, 438);
            ui.Text(modes, 18, 12, 160, 24, "Mode", 13, ui.T.Muted);
            for (int i = 0; i < choices.Count; i++)
            {
                var m = choices[i];
                bool on = m.Key == room.ModeKey;
                string back = on ? ColorOf(m) : UiKit.Clear, ink = on ? UiKit.White : owner ? ui.T.Text : ui.T.Faint;
                float y = 42 + i * 46;
                string cell = owner && !on ? ui.Tap(modes, 8, y, 188, 42, "lobby.ui mode " + m.Key, back, ui.T.Fill, ui.T.FillPressed, 12) : ui.Panel(modes, 8, y, 188, 42, back, 12);
                ui.Icon(cell, IconOf(m.Key), 12, 13, 16, ink);
                ui.Text(cell, 38, 0, 146, 42, m.Name, 14, ink, TextAnchor.MiddleLeft, on ? UiKit.Strong : UiKit.Body);
            }

            // arenas, grouped by category
            var fitting = _arenas.Where(a => Fits(mode, a)).ToList();
            var cats = fitting.Select(a => a.Category).Distinct().ToList();
            var current = ArenaOf(room);
            string cat;
            if (!_arenaTab.TryGetValue(player.userID, out cat) || !cats.Contains(cat)) cat = current != null && cats.Contains(current.Category) ? current.Category : cats.FirstOrDefault();
            string arenas = ui.Card(ui.Root, 244, 76, 380, 292);
            if (cats.Count > 1) ui.Segments(arenas, 12, 12, 356, 30, cats.Select(c => new[] { c, c == "Biome" ? "Plots" : c }).ToList(), cat, "lobby.ui roomtab", 12);
            else ui.Text(arenas, 18, 12, 200, 24, "Arena", 13, ui.T.Muted);
            var shown = fitting.Where(a => a.Category == cat).Take(24).ToList();
            for (int i = 0; i < shown.Count; i++)
            {
                var a = shown[i];
                var claim = ClaimOf(a);
                bool on = current != null && current.Key == a.Key, taken = claim != null && claim != room || !on && Taken(player, a);
                float x = 12 + i % 3 * 120, y = 50 + i / 3 * 29.5f;
                string cell = owner && !taken && !on ? ui.Tap(arenas, x, y, 116, 26, "lobby.ui arena " + a.Key + " " + cat, ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 8)
                    : ui.Panel(arenas, x, y, 116, 26, on ? color : ui.T.Quiet, 8);
                ui.Text(cell, 4, 0, 108, 26, Short(a.Name, taken ? 17 : 19) + (taken && claim != null ? " · " + claim.Id : ""), a.Name.Length > 15 ? 11 : 12, on ? UiKit.White : taken || !owner ? ui.T.Faint : ui.T.Text, TextAnchor.MiddleCenter, on ? UiKit.Strong : UiKit.Body);
            }

            // players
            string list = ui.Card(ui.Root, 244, 380, 380, 134);
            ui.Stepper(list, 18, 8, 346, "Players", room.Players.Count + " / " + room.Max, owner ? "lobby.ui max -1" : null, "lobby.ui max 1");
            for (int i = 0; i < room.Players.Count && i < 8; i++)
            {
                ulong id = room.Players[i];
                float x = 18 + i % 2 * 178, y = 40 + i / 2 * 22;
                int k, d;
                room.Kills.TryGetValue(id, out k);
                room.Deaths.TryGetValue(id, out d);
                string team = !mode.Teams ? null : room.Team.ContainsKey(id) && room.Team[id] == 1 ? UiKit.Build : UiKit.Pvp;
                // the coloured dot switches the team, the shirt gives this player an own kit
                if (team != null && (owner || id == player.userID)) ui.Tap(list, x, y + 3, 14, 14, "lobby.ui team " + id, team, UiKit.Ink(team), UiKit.Ink(team), 7);
                else if (id == room.Owner) ui.Icon(list, "crown", x, y + 4, 12, UiKit.Warn);
                else ui.Panel(list, x + 2, y + 6, 8, 8, team ?? ui.T.Faint, 4);
                ui.Text(list, x + 18, y, 78, 20, Short(NameOf(id), 12), 12, team == null ? ui.T.Text : UiKit.Ink(team));
                if (mode.Pvp) ui.Text(list, x + 92, y, 34, 20, k + "/" + d, 12, ui.T.Muted, TextAnchor.MiddleRight);
                if (owner && mode.Pvp && mode.Key != "gungame")
                {
                    if (room.Own.ContainsKey(id)) ui.Primary(list, x + 130, y + 1, 18, 18, null, "lobby.ui ownkit " + id, UiKit.Build, "shirt", 8);
                    else ui.Secondary(list, x + 130, y + 1, 18, 18, null, "lobby.ui ownkit " + id, "shirt", 8);
                }
                if (owner && id != player.userID) ui.Danger(list, x + 152, y + 1, 18, 18, null, "lobby.ui kick " + id, "x", 8);
            }

            // kit (PvP) or build info
            string kit = ui.Card(ui.Root, 636, 76, 336, 438);
            if (!mode.Pvp)
            {
                ui.Item(kit, "building.planner", 98, 30, 140);
                ui.Text(kit, 24, 190, 288, 30, "Creative for everyone", 19, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Display);
                ui.Text(kit, 24, 228, 288, 130, "Free building and upgrading, no damage.\n\nMiddle mouse opens the building tools\nand the phases of your base.\n/room opens this window,\n/home brings you back to your plot.", 13, ui.T.Muted, TextAnchor.UpperCenter);
                ui.Primary(kit, 68, 380, 200, 38, "Building tools", "menu.open", UiKit.Build, "wrench");
                return;
            }
            bool gungame = mode.Key == "gungame";
            // whose kit the clicks below change; everybody else sees the own one
            string target = owner ? EditTarget(player, room) : "0";
            var set = owner ? KitAt(room, target) : KitOf(room, player.userID);
            var targets = new List<string[]> { new[] { "0", mode.Teams ? "Red" : "Everyone" } };
            if (mode.Teams) targets.Add(new[] { "1", "Blue" });
            if (target.Length > 1) targets.Add(new[] { target, Short(NameOf(ulong.Parse(target)), 12) });
            if (gungame || !owner || targets.Count == 1) ui.Text(kit, 18, 10, 300, 24, gungame ? "Every kill gives the next weapon" : "Weapon, several = a random one", 13, ui.T.Muted);
            else ui.Segments(kit, 12, 8, 312, 28, targets, target, "lobby.ui edit", 12);
            if (gungame)
                for (int i = 0; i < GungameOrder.Length; i++)
                {
                    var w = Weapons.FirstOrDefault(a => a.Key == GungameOrder[i]);
                    float x = 12 + i % 6 * 52, y = 46 + i / 6 * 62;
                    ui.Item(kit, w == null ? "knife.combat" : w.Item, x + 6, y, 40);
                    ui.Text(kit, x, y + 40, 52, 14, (i + 1).ToString(), 10, ui.T.Muted, TextAnchor.MiddleCenter);
                }
            else
                for (int i = 0; i <= RoomWeapons.Length; i++)
                {
                    bool random = i == RoomWeapons.Length;
                    string key = random ? "random" : RoomWeapons[i].Key;
                    bool on = random ? set.Guns.Count == RoomWeapons.Length : set.Guns.Contains(key);
                    float x = 12 + i % 7 * 44.6f, y = 42 + i / 7 * 50;
                    string back = on ? UiKit.Alpha(color, 0.55f) : ui.T.Fill;
                    string cell = owner ? ui.Tap(kit, x, y, 43, 48, "lobby.ui weapon " + key, back, on ? back : ui.T.FillHover, ui.T.FillPressed, 10) : ui.Panel(kit, x, y, 43, 48, back, 10);
                    if (random) ui.Icon(cell, "dices", 11, 8, 21, ui.T.Text);
                    else ui.Item(cell, RoomWeapons[i].Item, 6, 2, 31);
                    ui.Text(cell, -2, 33, 47, 13, random ? "Random" : RoomWeapons[i].Name, !random && RoomWeapons[i].Name.Length > 9 ? 8 : 9, on ? ui.T.Text : ui.T.Muted, TextAnchor.MiddleCenter, UiKit.Strong);
                    if (on) ui.Outline(cell, 0, 0, 43, 48, color, 10);
                }
            ui.Segments(kit, 12, 248, 312, 28, new[] { new[] { "auto", "Auto" } }.Concat(Armors.Select(a => new[] { a.Key, a.Name })).ToList(), set.Armor, owner ? "lobby.ui armor" : null, 11);
            string helmet = "Helmet: " + Helmets.First(h => h.Key == set.Helmet).Name, ammo = "Ammo: " + AmmoKinds.First(a => a.Key == set.Ammo).Name;
            if (owner) { ui.Secondary(kit, 12, 282, 152, 28, helmet, "lobby.ui helmet", null, 12); ui.Secondary(kit, 172, 282, 152, 28, ammo, "lobby.ui ammo", null, 12); }
            else { ui.Text(kit, 18, 282, 146, 28, helmet, 12, ui.T.Muted); ui.Text(kit, 178, 282, 146, 28, ammo, 12, ui.T.Muted); }
            ui.Stepper(kit, 18, 315, 300, "Syringes", set.Syringes < 0 ? "Auto" : set.Syringes.ToString(), owner ? "lobby.ui syringes -1" : null, "lobby.ui syringes 1");
            ui.Stepper(kit, 18, 345, 300, "Bandages", set.Bandages < 0 ? "Auto" : set.Bandages.ToString(), owner ? "lobby.ui bandages -1" : null, "lobby.ui bandages 1");
            ui.Text(kit, 18, 375, 200, 28, "Attachments on the weapon", 13, ui.T.Text);
            ui.Toggle(kit, 274, 376, set.Mods, owner ? "lobby.ui mods" : null);
            string step = mode.Duel ? "1" : "5";
            ui.Stepper(kit, 18, 405, 300, mode.Duel ? "Rounds to win" : "Kills to win", gungame ? "Knife kill" : room.Limit == 0 ? "No limit" : room.Limit.ToString(), owner && !gungame ? "lobby.ui limit -" + step : null, "lobby.ui limit " + step);
        }

        // whoever looks at the rooms or at this room sees a change at once
        private void RefreshPages(BasePlayer except = null)
        {
            foreach (var p in BasePlayer.activePlayerList)
            {
                if (p == except) continue;       // has just got a fresh page
                string page = UiKit.PageOf(p);
                if (page == "rooms" || page == "build" || page == "play" || page == "match" || page == "raid") OpenMenu(p, page);
                else if (page == "room") OpenRoom(p);
                else if (page == "biomes") OpenBiomes(p);
            }
        }

        // ---------- HUD: a small capsule below the compass (which fills the top 4 % of the screen) ----------

        private void ShowHud(BasePlayer player)
        {
            if (player == null || !player.IsConnected && !player.IsBot) return;
            Room room;
            _roomOf.TryGetValue(player.userID, out room);
            DrawVersus(player, room);
            DrawTools(player, room);
            if (room == null)
            {
                var ticket = TicketOf(player);
                if (ticket != null)
                {
                    UiKit.Panel(player, HudUi, "Hud", 0.5f, 1f, 0, -36, 250, 28, false, ui =>
                    {
                        ui.Icon(ui.Root, "search", 14, 7, 14, UiKit.Ink(UiKit.Pvp));
                        ui.Text(ui.Root, 36, 0, 206, 28, "Searching: " + ticket.List.Name + " " + ticket.Size + "v" + ticket.Size, 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    });
                    return;
                }
                if (UiKit.PrefsOf(player).NoHint || UiKit.PrefsOf(player).NoOverlay) { UiKit.Hide(player, HudUi); return; }
                UiKit.Panel(player, HudUi, "Hud", 0.5f, 1f, 0, -36, 208, 28, false, ui =>
                {
                    ui.Icon(ui.Root, "mouse", 14, 7, 14, ui.T.Text);
                    ui.Text(ui.Root, 35, 0, 50, 28, "Lobby", 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(ui.Root, 73, 0, 130, 28, "Middle mouse: menu", 13, ui.T.Muted);
                });
                return;
            }
            var mode = room.Mode;
            if (mode.Duel) { DrawDuel(player, room); return; }
            if (Raids(room)) { RaidSim?.Call("RaidHud", player); return; }
            if (room.ModeKey == "build" && UiKit.PrefsOf(player).NoOverlay) { UiKit.Hide(player, HudUi); return; }
            string score = null, detail;
            int kills, deaths;
            room.Kills.TryGetValue(player.userID, out kills);
            room.Deaths.TryGetValue(player.userID, out deaths);
            if (mode.Teams)
            {
                score = "<color=#ff6b86>" + room.ScoreA + "</color> : <color=#4da3ff>" + room.ScoreB + "</color>";
                detail = (room.Team.ContainsKey(player.userID) && room.Team[player.userID] == 1 ? "You are blue" : "You are red") + (room.Limit > 0 ? ", first to " + room.Limit : "");
            }
            else if (mode.Key == "gungame")
            {
                int level;
                room.Level.TryGetValue(player.userID, out level);
                score = level + 1 + " / " + GungameOrder.Length;
                detail = WeaponName(GungameOrder[Mathf.Clamp(level, 0, GungameOrder.Length - 1)]);
            }
            else if (mode.Pvp)
            {
                var lead = room.Kills.OrderByDescending(x => x.Value).FirstOrDefault();
                score = kills + " / " + deaths;
                detail = (lead.Value > 0 ? "Leader " + Short(NameOf(lead.Key), 14) + " " + lead.Value : "Kills / deaths") + (room.Limit > 0 ? ", first to " + room.Limit : "");
            }
            else detail = "Middle mouse: tools, phases · /home · /plots · /room · /leave";
            if (room.Match != null)
            {
                int side;
                room.Team.TryGetValue(player.userID, out side);
                detail = room.Out.Contains(player.userID) ? "You are out, the round goes on" : side == 1 ? "You are blue" : "You are red";
            }
            UiKit.Panel(player, HudUi, "Hud", 0.5f, 1f, 0, -36, 372, 46, false, ui =>
            {
                string tile = ui.Panel(ui.Root, 8, 8, 30, 30, ColorOf(mode), 10);
                ui.Icon(tile, IconOf(mode.Key), 7, 7, 16, UiKit.White);
                ui.Text(ui.Root, 48, 5, 230, 18, (room.Match != null ? room.Match.Name + " · " + WeaponName(room.WeaponKey) : mode.Name + " · " + Short(ArenaOf(room)?.Name ?? "-", 20)), 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(ui.Root, 48, 23, score == null || room.Match != null ? 316 : 240, 18, detail, 12, ui.T.Muted);
                if (score != null && room.Match == null) ui.Text(ui.Root, 272, 0, 86, 46, score, 20, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
            });
        }

        // a team fight: the own team on the left edge of the screen, the enemies on the right edge, each with Steam picture and record
        private void DrawVersus(BasePlayer player, Room room)
        {
            bool show = room != null && room.Mode.Teams && room.Mode.Pvp && (room.Match != null || room.Team.ContainsKey(player.userID));
            for (int col = 0; col < 2; col++)
            {
                string panel = col == 0 ? VersusUi : FoesUi;
                int mine = !show ? 0 : room.Match != null ? room.Seats[player.userID][0] : TeamOf(room, player.userID), side = col == 0 ? mine : 1 - mine;
                var ids = !show ? null : (room.Match != null ? room.Seats.Where(x => x.Value[0] == side).Select(x => x.Key) : room.Players.Where(id => TeamOf(room, id) == side))
                    .OrderBy(id => id == player.userID ? 0 : 1).Take(8).ToList();
                if (ids == null || ids.Count == 0) { UiKit.Hide(player, panel); continue; }
                bool left = col == 0, small = ids.Count > 4;      // more than four: one line less each
                float row = small ? 42 : 60, pic = small ? 30 : 44, w = 224;
                var align = left ? TextAnchor.MiddleLeft : TextAnchor.MiddleRight;
                string color = side == 0 ? UiKit.Pvp : UiKit.Build;
                UiKit.Panel(player, panel, "Hud", left ? 0f : 1f, 1f, left ? 18 : -18, -96, w, 12 + ids.Count * row, false, ui =>
                {
                    for (int i = 0; i < ids.Count; i++)
                    {
                        ulong id = ids[i];
                        float y = 6 + i * row, x = left ? 20 + pic : 10, tw = w - pic - 30;
                        bool gone = room.Out.Contains(id) || !room.Players.Contains(id);
                        Stats s;
                        if (!_stats.TryGetValue(id, out s)) s = new Stats();
                        int hp;
                        ui.Avatar(ui.Root, id, left ? 10 : w - pic - 10, y + (row - pic) / 2, pic, 10);
                        ui.Panel(ui.Root, left ? 3 : w - 6, y + (row - pic) / 2, 3, pic, gone ? ui.T.Faint : color, 1);
                        ui.Text(ui.Root, x, y + 4, tw, 18, Short(NameOf(id), 18), 13, gone ? ui.T.Faint : ui.T.Text, align, UiKit.Strong);
                        string state = room.Left.TryGetValue(id, out hp) ? HealthText(hp) : gone ? "Out" : "ELO " + s.Elo;
                        ui.Text(ui.Root, x, y + 21, tw, 16, state, 12, gone ? ui.T.Faint : UiKit.Ink(color), align, UiKit.Strong);
                        if (!small) ui.Text(ui.Root, x, y + 37, tw, 16, "K/D " + Kd(s) + " · HS " + HeadRate(s), 11, ui.T.Muted, align);
                    }
                });
            }
        }

        // 1v1: yourself on the left, the opponent on the right, with Steam picture and record; weapon, score and arena between them
        private void DrawDuel(BasePlayer player, Room room)
        {
            ulong me = player.userID, foe = (room.Match != null ? room.Seats.Keys : (IEnumerable<ulong>)room.Players).FirstOrDefault(id => id != me);
            bool first = room.Players.IndexOf(me) % 2 == 0;
            string score = room.Match != null ? "VS" : (first ? room.ScoreA : room.ScoreB) + " : " + (first ? room.ScoreB : room.ScoreA);
            var guns = KitOf(room, me).Guns;
            string arena = ArenaOf(room)?.Name ?? "-";
            UiKit.Panel(player, HudUi, "Hud", 0.5f, 1f, 0, -36, 600, 84, false, ui =>
            {
                for (int i = 0; i < 2; i++)
                {
                    ulong id = i == 0 ? me : foe;
                    var align = i == 0 ? TextAnchor.MiddleLeft : TextAnchor.MiddleRight;
                    float x = i == 0 ? 82 : 368;
                    if (id == 0) { ui.Text(ui.Root, x, 28, 150, 28, "Waiting for an opponent", 12, ui.T.Muted, align); continue; }
                    Stats s;
                    if (!_stats.TryGetValue(id, out s)) s = new Stats();
                    ui.Avatar(ui.Root, id, i == 0 ? 12 : 528, 12, 60, 12);
                    ui.Text(ui.Root, x, 8, 150, 20, Short(NameOf(id), 18), 14, ui.T.Text, align, UiKit.Strong);
                    ui.Text(ui.Root, x, 27, 150, 18, "ELO " + s.Elo, 13, UiKit.Ink(i == 0 ? UiKit.Success : UiKit.Pvp), align, UiKit.Strong);
                    ui.Text(ui.Root, x, 44, 150, 16, s.Wins + " W · " + s.Losses + " L · K/D " + Kd(s), 11, ui.T.Muted, align);
                    int hp;
                    if (room.Left.TryGetValue(id, out hp)) ui.Text(ui.Root, x, 59, 150, 16, HealthText(hp), 12, hp > 0 ? UiKit.Ink(UiKit.Success) : UiKit.Ink(UiKit.Pvp), align, UiKit.Strong);
                    else ui.Text(ui.Root, x, 59, 150, 16, "Headshots " + (s.Hits == 0 ? "-" : Mathf.RoundToInt(100f * s.Heads / s.Hits) + "%"), 11, ui.T.Muted, align);
                }
                ui.Text(ui.Root, 232, 7, 136, 16, Short(guns.Count > 1 ? "Random out of " + guns.Count : WeaponName(guns[0]), 26), 10, ui.T.Muted, TextAnchor.MiddleCenter);
                ui.Text(ui.Root, 232, 23, 136, 36, score, 28, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Display);
                ui.Text(ui.Root, 232, 61, 136, 16, Short(arena, room.Match != null ? 24 : 15) + (room.Match != null ? "" : ", first to " + room.Limit), 10, ui.T.Muted, TextAnchor.MiddleCenter);
            });
        }

        private void RefreshHuds(Room room)
        {
            foreach (var id in room.Players) ShowHud(BasePlayer.FindByID(id));
        }

        // offline pictures of every page: RCON "uikit.preview"
        private void OnUiPreview(BasePlayer bot, System.Action<string> snap)
        {
            if (_rooms.Any(r => r.Players.Count > 0)) { Puts("preview skipped: rooms are in use"); return; }
            _rooms.Clear();
            System.Func<string, string, ulong[], Room> fill = (mode, weapon, ids) =>
            {
                var r = NewRoom();
                r.ModeKey = mode;
                r.WeaponKey = weapon;
                r.Max = ModeOf(mode).Max;
                r.Owner = ids[0];
                r.ArenaKey = FirstFree(ModeOf(mode), r)?.Key;
                r.Players.AddRange(ids);
                return r;
            };
            var pages = new[] { "play", "rooms", "build", "top", "settings" };
            try
            {
                foreach (var tab in pages) { OpenMenu(bot, tab); snap("lobby-" + tab + "-empty"); }
                _queue.Add(new Ticket { Id = 101, List = Playlists[2], Size = 1 });
                _queue.Add(new Ticket { Id = bot.userID, List = Playlists[3], Size = 1 });
                OpenMenu(bot, "match"); snap("lobby-match");
                ShowHud(bot); snap("hud-search");
                _teamSize[bot.userID] = 2; OpenMenu(bot, "match"); snap("lobby-match-2v2");
                _queue.Clear();
                fill("ffa", "ak", new ulong[] { 998, 101, 102, 103, 104, 105, 106, 107 });
                var plot = fill("build", "ak", new ulong[] { 201, 202 });
                fill("raid", "ak", new ulong[] { 601, 602, 603 }); fill("raid", "ak", new ulong[] { 604 }).Phase = "raid";
                OpenMenu(bot, "raid"); snap("lobby-raid");
                OpenMenu(bot, "loadouts"); snap("lobby-loadouts"); UiKit.Close(bot);
                _loadout[bot.userID] = new Room { WeaponKey = "bolt+mp5" }; DrawTools(bot, null); snap("hud-loadout"); StopEditing(bot);
                fill("ranked", "bolt", new ulong[] { 301, 302 });
                fill("tdm", "lr", new ulong[] { 401, 402, 403 });
                foreach (var tab in pages) { OpenMenu(bot, tab); snap("lobby-" + tab); }
                for (ulong id = 501; id <= 508; id++) fill("ffa", "ak", new[] { id });
                OpenMenu(bot, "rooms"); OpenMenu(bot, "rooms"); snap("lobby-rooms-scroll");
                _roomOf[bot.userID] = _rooms[0];
                OpenRoom(bot); snap("lobby-room-ffa");
                OpenRoom(bot, "Monuments"); snap("lobby-room-monuments");
                _rooms[0].ModeKey = "tdm"; for (int i = 0; i < 8; i++) _rooms[0].Team[_rooms[0].Players[i]] = i % 2;
                _rooms[0].Own[101] = new Kit { Syringes = 12 }; _editing[bot.userID] = "101"; _rooms[0].Own[101].Guns.Add("thompson");
                OpenRoom(bot); snap("lobby-room-tdm");
                _rooms[0].Own.Clear(); _editing.Remove(bot.userID); _rooms[0].Team.Clear();
                _rooms[0].ModeKey = "gungame"; OpenRoom(bot); snap("lobby-room-gungame");
                _rooms[0].ModeKey = "ffa"; _rooms[0].Owner = 101; OpenRoom(bot); snap("lobby-room-guest");
                _rooms[0].Owner = 998;
                _roomOf[bot.userID] = plot; OpenRoom(bot); snap("lobby-room-build");
                foreach (var a in _arenas.Where(HasPicture).GroupBy(a => a.Category).SelectMany(g => g.Take(2)).Concat(new[] { ArenaOf(plot) }))
                    if (HasPicture(a) && !LoadPicture(a)) for (var job = Paint(a); job.MoveNext();) { }
                ShowBiomes(bot); snap("biomes");
                UiKit.Close(bot);
                _roomOf.Remove(bot.userID);
                ShowHud(bot); Reply(bot, "Back in the lobby.", "check", UiKit.Success); snap("hud-lobby");
                _roomOf[bot.userID] = _rooms[0];
                foreach (int size in new[] { 1, 2 })
                {
                    var match = fill(size == 1 ? "ranked" : "tdm", "bolt+mp5", size == 1 ? new[] { (ulong)bot.userID, 101ul } : new[] { (ulong)bot.userID, 102ul, 101ul, 103ul });
                    match.Match = Playlists[2];
                    match.Paused = true;
                    for (int i = 0; i < match.Players.Count; i++) { match.Team[match.Players[i]] = i / size; match.Seats[match.Players[i]] = new[] { i / size, 1016 - i * 13 }; }
                    _roomOf[bot.userID] = match;
                    ShowHud(bot); ShowCount(bot, size == 1 ? "3" : "FIGHT"); snap("hud-match-" + size + "v" + size);
                    match.Left[bot.userID] = 37; match.Left[101] = 0; match.Left[102] = 81; match.Left[103] = 12;
                    ShowHud(bot); snap("hud-match-" + size + "v" + size + "-end");
                }
                _roomOf[bot.userID] = _rooms[0];
                foreach (var mode in new[] { "ffa", "tdm", "duel", "gungame", "build" }) { _rooms[0].ModeKey = mode; ShowHud(bot); snap("hud-" + mode); }
            }
            finally
            {
                _roomOf.Remove(bot.userID);
                _stats.Remove(bot.userID);
                _teamSize.Remove(bot.userID);
                _arenaTab.Remove(bot.userID);
                _rooms.Clear();
            }
        }

        // ---------- helpers ----------

        private string NameOf(ulong id)
        {
            var p = Find(id) ?? BasePlayer.FindSleeping(id);
            string name = p != null ? p.displayName : covalence.Players.FindPlayerById(id.ToString())?.Name;
            return name != null ? UiKit.Plain(name) : "Player " + id;
        }

        private static void Reply(BasePlayer player, string message, string icon = "info", string color = null) => UiKit.Toast(player, message, icon, color);

        private static void Refuse(BasePlayer player, string message) => UiKit.Toast(player, message, "triangle-alert", UiKit.Warn);

        private static void Broadcast(Room room, string message, string icon = "info", string color = null)
        {
            foreach (var id in room.Players) { var p = BasePlayer.FindByID(id); if (p != null) Reply(p, message, icon, color); }
        }

        // kill corpses, backpacks and dropped guns from arena fights; in the lobby nobody leaves loot, neither players nor targets
        private void OnEntitySpawned(PlayerCorpse corpse)
        {
            Room room;
            if (corpse != null && _roomOf.TryGetValue(corpse.playerSteamID, out room) && !(Raids(room) && room.Phase == "raid")) NextTick(() => { if (corpse != null && !corpse.IsDestroyed) corpse.Kill(); });
        }

        private void OnEntitySpawned(DroppedItemContainer pack)
        {
            Room room;
            if (pack != null && (_roomOf.TryGetValue(pack.playerSteamID, out room) && !(Raids(room) && room.Phase == "raid") || InLobby(pack, LobbyRadius + FenceWidth))) NextTick(() => { if (pack != null && !pack.IsDestroyed) pack.Kill(); });
        }

        private void OnEntitySpawned(DroppedItem dropped)
        {
            if (dropped == null) return;
            if (InLobby(dropped, LobbyRadius + FenceWidth)) { NextTick(() => { if (dropped != null && !dropped.IsDestroyed) dropped.Kill(); }); return; }
            var pos = dropped.transform.position;
            foreach (var room in _rooms)
            {
                if (room.Players.Count == 0 || !room.Mode.Pvp) continue;
                var a = ArenaOf(room);
                if (a != null && Vector3.Distance(pos, a.Center) < a.Radius + ZoneSlack) { NextTick(() => { if (dropped != null && !dropped.IsDestroyed) dropped.Kill(); }); return; }
            }
        }
    }
}
