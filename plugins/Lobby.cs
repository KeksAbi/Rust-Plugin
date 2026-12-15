using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using Oxide.Game.Rust.Cui;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Lobby", "Alex", "1.1.0")]
    [Description("Arena lobby: 10 rooms, first in owns the room and picks mode, arena and kit; build rooms on flat plots")]
    public class Lobby : RustPlugin
    {
        [PluginReference] private Plugin AdminChatCommands;

        // ---------- knobs ----------

        private const int RoomCount = 10;
        private const float RespawnDelay = 2f;
        private const float RoundPause = 2.5f;
        private const float ZoneSlack = 15f;        // metres past an arena's radius before a player is put back
        private const float BuildSlack = 60f;
        private const float PlotHalf = 80f;
        private const float LobbyRadius = 73f;      // half a map grid (146 m) from the lobby spawn, measured flat
        private const float FenceWidth = 10f;       // walking into this ring outside LobbyRadius = back to spawn; beyond it you are free
        private const int EloK = 32;
        private const string Prefix = "<color=#ff7a1a>[Lobby]</color> ";
        private const string MenuUi = "Lobby.Menu", RoomUi = "Lobby.Room", HudUi = "Lobby.Hud";

        // ---------- kits ----------

        private class Weapon
        {
            public string Key, Name, Item, Ammo;
            public int AmmoAmount;
            public bool Sights;
        }

        private static readonly Weapon[] Weapons =
        {
            W("ak", "AK", "rifle.ak", "ammo.rifle", 120, true), W("lr", "LR-300", "rifle.lr300", "ammo.rifle", 120, true),
            W("m39", "M39", "rifle.m39", "ammo.rifle", 80, true), W("sar", "SAR", "rifle.semiauto", "ammo.rifle", 80, true),
            W("bolt", "Bolt", "rifle.bolt", "ammo.rifle", 40, true), W("l96", "L96", "rifle.l96", "ammo.rifle", 40, true),
            W("m249", "M249", "lmg.m249", "ammo.rifle", 200, true), W("hmlmg", "HMLMG", "hmlmg", "ammo.rifle", 180, true),
            W("mp5", "MP5", "smg.mp5", "ammo.pistol", 120, true), W("thompson", "Thompson", "smg.thompson", "ammo.pistol", 120, true),
            W("csmg", "Custom SMG", "smg.2", "ammo.pistol", 120, true), W("python", "Python", "pistol.python", "ammo.pistol", 60, true),
            W("revolver", "Revolver", "pistol.revolver", "ammo.pistol", 60, false), W("p2", "Semi-Pistole", "pistol.semiauto", "ammo.pistol", 80, true),
            W("m92", "M92", "pistol.m92", "ammo.pistol", 80, true), W("pump", "Pump", "shotgun.pump", "ammo.shotgun", 40, false),
            W("spas", "Spas-12", "shotgun.spas12", "ammo.shotgun", 40, false), W("db", "Doppelflinte", "shotgun.double", "ammo.shotgun", 30, false),
            W("crossbow", "Armbrust", "crossbow", "arrow.wooden", 30, false), W("bow", "Bogen", "bow.hunting", "arrow.wooden", 40, false),
            W("sks", "SKS", "rifle.sks", "ammo.rifle", 80, true), W("m16", "M16A2", "m16a2", "ammo.rifle", 120, true),
            W("uzi", "Uzi", "smg.uzi", "ammo.pistol", 120, true), W("p17", "Prototype 17", "pistol.prototype17", "ammo.pistol", 80, true),
            W("hc", "HC-Revolver", "revolver.hc", "ammo.pistol", 60, true), W("m4", "M4 Shotgun", "shotgun.m4", "ammo.shotgun", 40, false),
            W("compound", "Compound", "bow.compound", "arrow.wooden", 40, false),
        };

        private static Weapon W(string key, string name, string item, string ammo, int amount, bool sights) =>
            new Weapon { Key = key, Name = name, Item = item, Ammo = ammo, AmmoAmount = amount, Sights = sights };

        private static readonly string[] GungameOrder =
        {
            "revolver", "p2", "python", "m92", "csmg", "mp5", "thompson", "pump", "spas", "sar", "m39", "lr", "ak", "m249", "bolt", "l96", "knife"
        };

        private class Armor { public string Key, Name; public string[] Items; }

        private static readonly Armor[] Armors =
        {
            new Armor { Key = "none", Name = "Keine", Items = new[] { "hoodie", "pants", "shoes.boots" } },
            new Armor { Key = "wood", Name = "Holz", Items = new[] { "wood.armor.helmet", "wood.armor.jacket", "wood.armor.pants", "hoodie", "shoes.boots" } },
            new Armor { Key = "roadsign", Name = "Roadsign", Items = new[] { "coffeecan.helmet", "roadsign.jacket", "roadsign.kilt", "roadsign.gloves", "hoodie", "pants", "shoes.boots" } },
            new Armor { Key = "metal", Name = "Metall", Items = new[] { "metal.facemask", "metal.plate.torso", "roadsign.kilt", "tactical.gloves", "hoodie", "pants", "shoes.boots" } },
        };

        private class Choice { public string Key, Name; }

        // "armor" keeps the helmet that belongs to the armour
        private static readonly Choice[] Helmets =
        {
            new Choice { Key = "armor", Name = "zur Rüstung" }, new Choice { Key = "", Name = "keiner" }, new Choice { Key = "coffeecan.helmet", Name = "Coffee Can" },
            new Choice { Key = "metal.facemask", Name = "Metall" }, new Choice { Key = "heavy.plate.helmet", Name = "Heavy Plate" },
        };

        private static readonly Choice[] AmmoKinds =
        {
            new Choice { Key = "normal", Name = "normal" }, new Choice { Key = "fire", Name = "Brand" }, new Choice { Key = "hv", Name = "HV" }, new Choice { Key = "explosive", Name = "Explosiv" },
        };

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
            public string Armor = "roadsign", Helmet = "armor", Ammo = "normal";
            public bool Sights = true;
            public int Syringes = 4, Bandages = 3;

            public Kit Copy()
            {
                var k = new Kit { Armor = Armor, Helmet = Helmet, Ammo = Ammo, Sights = Sights, Syringes = Syringes, Bandages = Bandages };
                k.Guns.Clear();
                k.Guns.AddRange(Guns);
                return k;
            }
        }

        // ---------- modes ----------

        private class Mode
        {
            public string Key, Name, Desc, Color;
            public bool Pvp, Duel, Teams;
            public int Max, Limit;
        }

        private static readonly Mode[] Modes =
        {
            new Mode { Key = "ffa", Name = "Free For All", Desc = "Jeder gegen jeden, wer zuerst das Kill-Limit hat, gewinnt", Color = "0.95 0.33 0.25 1", Pvp = true, Max = 12, Limit = 20 },
            new Mode { Key = "tdm", Name = "Team Deathmatch", Desc = "Rot gegen Blau, Team-Kills zählen", Color = "0.3 0.55 1 1", Pvp = true, Teams = true, Max = 12, Limit = 30 },
            new Mode { Key = "duel", Name = "1v1", Desc = "Zwei Spieler, Runden bis zum Limit", Color = "0.98 0.75 0.2 1", Pvp = true, Duel = true, Max = 2, Limit = 5 },
            new Mode { Key = "ranked", Name = "Ranked 1v1", Desc = "1v1 mit ELO-Wertung in der Rangliste", Color = "0.75 0.4 1 1", Pvp = true, Duel = true, Max = 2, Limit = 5 },
            new Mode { Key = "facecheck", Name = "Facecheck", Desc = "1v1 in den Facecheck-Bahnen: Tür gegen Tür", Color = "0.2 0.85 0.75 1", Pvp = true, Duel = true, Max = 2, Limit = 7 },
            new Mode { Key = "gungame", Name = "Gungame", Desc = "Jeder Kill bringt die nächste Waffe, das Messer gewinnt", Color = "0.4 0.9 0.35 1", Pvp = true, Max = 10, Limit = 0 },
            new Mode { Key = "build", Name = "Bauen", Desc = "Creative-Bauen auf einer flachen Fläche, ohne Schaden", Color = "0.35 0.8 1 1", Max = 8, Limit = 0 },
        };

        private static Mode ModeOf(string key) => Modes.FirstOrDefault(m => m.Key == key) ?? Modes[0];

        // ---------- arenas and plots ----------

        private class Spot { public Vector3 Pos; public float Yaw; }

        private class Arena
        {
            public string Key, Name, Category, Group;
            public Vector3 Center;
            public float Radius;
            public bool Pair, Build, Lazy;
            public MonumentInfo Monument;
            public List<Spot> Spawns = new List<Spot>(), A = new List<Spot>(), B = new List<Spot>();
        }

        private readonly List<Arena> _arenas = new List<Arena>();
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
            public int Max = 12, Limit = 20;
            public readonly List<ulong> Players = new List<ulong>();
            public readonly Dictionary<ulong, int> Kills = new Dictionary<ulong, int>(), Deaths = new Dictionary<ulong, int>();
            public readonly Dictionary<ulong, int> Team = new Dictionary<ulong, int>(), Level = new Dictionary<ulong, int>();
            public int ScoreA, ScoreB;
            public bool Paused, Fresh;      // Fresh: a round starts right now, everybody goes to the start positions
            public Mode Mode => ModeOf(ModeKey);
        }

        private readonly Room[] _rooms = new Room[RoomCount];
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

        // ---------- stats ----------

        private class Stats { public string Name; public int Elo = 1000, Kills, Deaths, Wins, Losses, Hits, Heads; }   // Hits, Heads: bullets and arrows on other players

        private Dictionary<ulong, Stats> _stats = new Dictionary<ulong, Stats>();

        private Stats StatsOf(BasePlayer player)
        {
            Stats s;
            if (!_stats.TryGetValue(player.userID, out s)) _stats[player.userID] = s = new Stats();
            s.Name = player.displayName;
            return s;
        }

        private void SaveStats() => Interface.Oxide.DataFileSystem.WriteObject("Lobby_Stats", _stats);

        // ---------- lifecycle ----------

        private void Init()
        {
            for (int i = 0; i < RoomCount; i++) _rooms[i] = new Room { Id = i + 1 };
            _stats = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, Stats>>("Lobby_Stats") ?? new Dictionary<ulong, Stats>();
            // CanNetworkTo runs for every entity sent to every player (a teleport sends thousands): only hook it while someone is solo
            Unsubscribe(nameof(CanNetworkTo));
        }

        private void OnServerInitialized()
        {
            ConVar.Server.radiation = false;   // monument arenas would poison players without protection
            foreach (var c in new[] { "env.progresstime false", "env.time 11", "weather.rain 0", "weather.fog 0" }) ConsoleSystem.Run(ConsoleSystem.Option.Server, c);
            LoadArenas();
            foreach (var player in BasePlayer.activePlayerList) Welcome(player);
            timer.Every(2f, ZoneTick);
            timer.Every(0.5f, LobbyFence);
            timer.Every(300f, SaveStats);
        }

        private void OnLobbyWorldBuilt() => LoadArenas();

        private void Unload()
        {
            foreach (var player in BasePlayer.activePlayerList)
            {
                if (_roomOf.ContainsKey(player.userID)) LeaveRoom(player, false);
                SetAdmin(player, true);      // without this plugin there is no button to get it back
                SetBuffs(player, null);
                foreach (var ui in new[] { MenuUi, RoomUi, HudUi }) CuiHelper.DestroyUi(player, ui);
            }
            foreach (var id in _solo.ToList()) { var p = BasePlayer.FindByID(id); if (p != null) SetSolo(p, false); }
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
                    var a = new Arena { Key = w.Key, Name = w.Name, Category = "Custom", Group = w.Group, Center = new Vector3(w.X, w.Y, w.Z), Radius = w.Radius, Pair = w.Pair };
                    a.Spawns.AddRange(Spots(w.Spawns));
                    a.A.AddRange(Spots(w.SpawnsA));
                    a.B.AddRange(Spots(w.SpawnsB));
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
                    var cave = new Arena { Key = "cave_" + caves, Name = "Höhle " + caves, Category = "Höhlen", Center = m.transform.position, Radius = 70f, Build = true, Lazy = true, Monument = m };
                    _arenas.Add(cave);
                    continue;
                }
                if (m.Type != MonumentType.Radtown && m.Type != MonumentType.Airport) continue; // lighthouses: tiny rocks in water, only 1 spawn spot
                if (name.IndexOf("outpost", System.StringComparison.OrdinalIgnoreCase) >= 0 && name.IndexOf("mining", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                int n;
                names.TryGetValue(name, out n);
                names[name] = ++n;
                float radius = Mathf.Clamp(Mathf.Max(m.Bounds.extents.x, m.Bounds.extents.z), 30f, 160f);
                _arenas.Add(new Arena { Key = "mon_" + _arenas.Count, Name = n > 1 ? name + " " + n : name, Category = "Monumente", Center = m.transform.position, Radius = radius, Lazy = true, Monument = m });
            }
            AddLandscapes();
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
                new { Biome = TerrainBiome.ARCTIC, Name = "Schneefeld" }, new { Biome = TerrainBiome.ARID, Name = "Wüste" },
                new { Biome = TerrainBiome.TEMPERATE, Name = "Wald" }, new { Biome = TerrainBiome.JUNGLE, Name = "Dschungel" },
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
                    _arenas.Add(new Arena { Key = "land_" + w.Name.ToLowerInvariant(), Name = w.Name, Category = "Landschaft", Center = p, Radius = 90f, Lazy = true });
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
            if (a.Build) return false;
            if (mode.Key == "facecheck") return a.Group == "facecheck";
            if (a.Group == "facecheck") return false;
            if (a.Pair) return mode.Duel;
            return true;
        }

        private Arena FirstFree(Mode mode, Room except)
        {
            // custom arenas first: they are built for it
            return _arenas.Where(a => Fits(mode, a)).OrderBy(a => a.Category == "Custom" ? 0 : a.Category == "Monumente" ? 1 : 2)
                .FirstOrDefault(a => { var c = ClaimOf(a); return c == null || c == except; });
        }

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
            if (!_roomOf.ContainsKey(player.userID)) SetBuffs(player, on ? (object)null : false);
        }

        private void AdminButton(CuiElementContainer ui, string win, BasePlayer player)
        {
            if (AdminLevel(player.userID) == 0) return;
            bool on = player.IsAdmin;
            Button(ui, win, on ? "ADMIN AN" : "ADMIN AUS", "lobby.ui admin", on ? "0.25 0.6 0.35 0.95" : "0.2 0.21 0.25 0.9", 0.84f, 0.93f, 0.945f, 0.985f, 12, on ? "0.05 0.05 0.05 1" : Text);
        }

        // ---------- joining and leaving ----------

        private void Welcome(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return;
            if (!player.IsFlying) SetAdmin(player, false);      // plugin reload: nobody falls out of noclip
            SetBuffs(player, player.IsAdmin ? (object)null : false);
            ShowHud(player);
            if (!player.IsSleeping() && !player.IsDead() && InLobby(player)) GiveLobbyKit(player);   // plugin reload
        }

        private void OnPlayerConnected(BasePlayer player) => NextTick(() => Welcome(player));

        // whoever joins starts on the platform with the full lobby inventory; rooms end when their players disconnect
        private readonly HashSet<ulong> _greeted = new HashSet<ulong>();

        private void OnPlayerSleepingStopped(BasePlayer player)
        {
            if (_lobbySpawn == null || _roomOf.ContainsKey(player.userID) || !_greeted.Add(player.userID)) return;
            Teleport(player, _lobbySpawn);
            Heal(player);
            GiveLobbyKit(player);
        }

        private bool InLobby(BasePlayer player)
        {
            if (_lobbySpawn == null) return false;
            var d = player.transform.position - _lobbySpawn.Pos;
            d.y = 0f;
            return d.magnitude < LobbyRadius;
        }

        // for AimTrainer and ReactionTrainer
        private bool IsInLobby(BasePlayer player) => player != null && !_roomOf.ContainsKey(player.userID) && InLobby(player);
        private bool IsInRoom(BasePlayer player) => player != null && _roomOf.ContainsKey(player.userID);

        // ---------- lobby inventory: every gun with attachments, all ammo in hidden slots ----------

        private const string Auto = "weapon.mod.holosight weapon.mod.muzzlebrake weapon.mod.lasersight", Scoped = "weapon.mod.small.scope weapon.mod.lasersight";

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

        private const int MainSlots = 24;   // what the client shows; ammo sits in the slots after these

        private static void GiveLobbyKit(BasePlayer player)
        {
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

        private static void ClearLobbyKit(BasePlayer player)
        {
            player.inventory.Strip();
            player.inventory.containerMain.capacity = MainSlots;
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
            if (weapon != null) weapon.primaryMagazine.contents = weapon.primaryMagazine.capacity;
            return item;
        }

        // middle mouse: lobby menu, inside a room the room window; hammer, building plan and named tools keep their own menus
        private readonly HashSet<ulong> _menuOpen = new HashSet<ulong>();

        // ---------- solo: alone in the lobby, other players and their items are not sent to you, nor you to them ----------

        private readonly HashSet<ulong> _solo = new HashSet<ulong>();

        private static bool RealPlayer(BasePlayer p) => p != null && !p.IsNpc && !p.IsBot;

        private bool Hidden(BasePlayer viewer, BasePlayer other) =>
            viewer != other && RealPlayer(viewer) && RealPlayer(other) && (_solo.Contains(viewer.userID) || _solo.Contains(other.userID));

        private object CanNetworkTo(BaseNetworkable entity, BasePlayer target)
        {
            if (_solo.Count == 0 || target == null) return null;
            var be = entity as BaseEntity;
            var owner = entity as BasePlayer ?? (be != null ? be.GetParentEntity() as BasePlayer : null);
            return owner != null && Hidden(target, owner) ? (object)false : null;
        }

        private void SetSolo(BasePlayer player, bool on)
        {
            if (on == _solo.Contains(player.userID)) return;
            var others = BasePlayer.activePlayerList.Where(o => o != player && RealPlayer(o)).ToList();
            if (on)
            {
                _solo.Add(player.userID);
                if (_solo.Count == 1) Subscribe(nameof(CanNetworkTo));
                // take what is already on the clients away: the others from this player, this player from the others
                var mine = new List<Network.Connection> { player.net.connection };
                foreach (var o in others)
                {
                    if (o.net?.connection == null) continue;
                    Leave(o, mine);
                    Leave(player, new List<Network.Connection> { o.net.connection });
                }
            }
            else
            {
                _solo.Remove(player.userID);
                if (_solo.Count == 0) Unsubscribe(nameof(CanNetworkTo));
                foreach (var o in others) Resend(o);
                Resend(player);
            }
        }

        private static void Leave(BasePlayer body, List<Network.Connection> from)
        {
            foreach (var child in body.children.ToList()) child.OnNetworkSubscribersLeave(from);
            body.OnNetworkSubscribersLeave(from);
        }

        private static void Resend(BasePlayer body)
        {
            body.SendNetworkUpdateImmediate();
            foreach (var child in body.children) child.SendNetworkUpdateImmediate();
        }

        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (input == null || !input.WasJustPressed(BUTTON.FIRE_THIRD) || player.IsDead()) return;
            var item = player.GetActiveItem();
            if (item != null && (item.info.shortname == "hammer" || item.info.shortname == "building.planner" || !string.IsNullOrEmpty(item.name))) return;
            if (_menuOpen.Contains(player.userID)) CloseMenus(player);
            else if (_roomOf.ContainsKey(player.userID)) OpenRoom(player);
            else OpenMenu(player, "rooms");
        }

        private void CloseMenus(BasePlayer player)
        {
            _menuOpen.Remove(player.userID);
            CuiHelper.DestroyUi(player, MenuUi);
            CuiHelper.DestroyUi(player, RoomUi);
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (_roomOf.ContainsKey(player.userID)) LeaveRoom(player, false);
            _greeted.Remove(player.userID);
            _menuOpen.Remove(player.userID);
            if (_solo.Remove(player.userID) && _solo.Count == 0) Unsubscribe(nameof(CanNetworkTo));
        }

        private void SetBuffs(BasePlayer player, object state)
        {
            if (AdminChatCommands != null) AdminChatCommands.Call("SetLobbyBuffs", player.userID, state);
        }

        private bool JoinRoom(BasePlayer player, Room room, string arenaKey = null, string modeKey = null)
        {
            Room current;
            if (_roomOf.TryGetValue(player.userID, out current))
            {
                if (current == room) { OpenRoom(player); return true; }
                LeaveRoom(player, false);
            }
            if (room.Players.Count >= room.Max && room.Players.Count > 0) { Reply(player, "Raum " + room.Id + " ist voll."); return false; }

            if (room.Players.Count == 0)
            {
                room.Owner = player.userID;
                room.ModeKey = modeKey ?? room.ModeKey;
                var mode = room.Mode;
                room.Max = mode.Max;
                room.Limit = mode.Limit;
                var wanted = arenaKey != null ? _arenas.FirstOrDefault(a => a.Key == arenaKey) : null;
                var arena = wanted != null && Fits(mode, wanted) && ClaimOf(wanted) == null ? wanted : FirstFree(mode, room);
                if (arena == null) { Reply(player, "Gerade ist keine passende Arena frei."); return false; }
                room.ArenaKey = arena.Key;
                ResetScores(room);
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            SetSolo(player, false);
            room.Players.Add(player.userID);
            _roomOf[player.userID] = room;
            if (room.Mode.Teams) room.Team[player.userID] = room.Team.Count(t => t.Value == 0) <= room.Team.Count(t => t.Value == 1) ? 0 : 1;
            SetBuffs(player, room.Mode.Key == "build");
            long buffs = sw.ElapsedMilliseconds;
            ClearLobbyKit(player);
            long kit = sw.ElapsedMilliseconds;
            Broadcast(room, player.displayName + " ist beigetreten.");
            CloseMenus(player);
            PutIntoArena(player, room);
            long tp = sw.ElapsedMilliseconds;
            BuildPowers(room);
            if (room.Owner == player.userID) OpenRoom(player);
            RefreshHuds(room);
            SlowLog("join", sw, buffs, kit, tp);
            return true;
        }

        private void LeaveRoom(BasePlayer player, bool toLobby)
        {
            Room room;
            if (!_roomOf.TryGetValue(player.userID, out room)) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _roomOf.Remove(player.userID);
            room.Players.Remove(player.userID);
            Fly(player, false);
            room.Team.Remove(player.userID);
            room.Level.Remove(player.userID);
            room.Own.Remove(player.userID);
            _editing.Remove(player.userID);
            if (player.IsConnected && !player.IsDead()) player.inventory.Strip();
            SetBuffs(player, player.IsAdmin ? (object)null : false);
            long buffs = sw.ElapsedMilliseconds;
            CloseMenus(player);
            if (room.Players.Count == 0) { room.Owner = 0; room.ArenaKey = null; ResetScores(room); }
            else if (room.Owner == player.userID)
            {
                room.Owner = room.Players[0];
                var heir = BasePlayer.FindByID(room.Owner);
                if (heir != null) Reply(heir, "Du bist jetzt Owner von Raum " + room.Id + ". /room zum Einstellen.");
                BuildPowers(room);
            }
            bool kitNow = false;
            if (toLobby && player.IsConnected)
            {
                if (player.IsDead()) player.Respawn();   // OnPlayerRespawned gives the lobby kit
                else
                {
                    if (_lobbySpawn != null) Teleport(player, _lobbySpawn);
                    Heal(player);
                    kitNow = true;
                }
            }
            long tp = sw.ElapsedMilliseconds;
            if (kitNow) GiveLobbyKit(player);
            long kit = sw.ElapsedMilliseconds;
            ShowHud(player);
            RefreshHuds(room);
            SlowLog("leave", sw, buffs, kit, tp);
        }

        // lag hunt: which part of a room change is slow (only logged above 10 ms)
        private void SlowLog(string what, System.Diagnostics.Stopwatch sw, long buffs, long kit, long tp)
        {
            if (sw.ElapsedMilliseconds > 10) Puts(what + " took " + sw.ElapsedMilliseconds + " ms (buffs at " + buffs + ", kit at " + kit + ", teleport at " + tp + ")");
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
            EnsureSpawns(arena);
            var mode = room.Mode;
            List<Spot> pool = arena.Spawns;
            if (mode.Duel)
            {
                int index = room.Players.IndexOf(player.userID);
                var side = index % 2 == 0 ? arena.A : arena.B;
                if (side.Count > 0) return side[0];
                // monuments: the two spawns farthest apart
                if (arena.Spawns.Count >= 2)
                {
                    var far = arena.Spawns.OrderByDescending(s => Vector3.Distance(s.Pos, arena.Spawns[0].Pos)).First();
                    return index % 2 == 0 ? arena.Spawns[0] : far;
                }
            }
            else if (mode.Teams) return TeamSpawn(player, room, arena);
            if (pool.Count == 0) return new Spot { Pos = arena.Center + Vector3.up };
            // the spot farthest from everyone else in the room
            var others = room.Players.Where(id => id != player.userID).Select(BasePlayer.FindByID).Where(p => p != null && !p.IsDead()).Select(p => p.transform.position).ToList();
            if (others.Count == 0) return pool[UnityEngine.Random.Range(0, pool.Count)];
            return pool.OrderByDescending(s => others.Min(o => Vector3.Distance(o, s.Pos))).Take(3).OrderBy(_ => UnityEngine.Random.value).First();
        }

        // round start: both teams at the two ends of the arena, each team in one group.
        // Respawn: near a living teammate and away from the enemies.
        private static Spot TeamSpawn(BasePlayer player, Room room, Arena arena)
        {
            int team = TeamOf(room, player.userID);
            var all = arena.Spawns.Concat(arena.A).Concat(arena.B).ToList();
            if (all.Count == 0) return new Spot { Pos = arena.Center + Vector3.up };
            var mates = new List<Vector3>();
            var foes = new List<Vector3>();
            if (!room.Fresh)
                foreach (var id in room.Players)
                {
                    var p = id == player.userID ? null : BasePlayer.FindByID(id);
                    if (p != null && !p.IsDead()) (TeamOf(room, id) == team ? mates : foes).Add(p.transform.position);
                }
            if (foes.Count > 0)
            {
                var safe = all.Where(s => foes.Min(f => Vector3.Distance(f, s.Pos)) > 25f).ToList();
                if (safe.Count == 0 || mates.Count == 0) return all.OrderByDescending(s => foes.Min(f => Vector3.Distance(f, s.Pos))).First();
                return Beside(safe.OrderBy(s => mates.Min(m => Vector3.Distance(m, s.Pos))).First(), mates.Count, all);
            }
            List<Spot> red = arena.A.Count > 0 && arena.B.Count > 0 ? arena.A : all, blue = red == all ? all : arena.B;
            // only where the whole team fits next to each other
            int size = room.Players.GroupBy(id => TeamOf(room, id)).Max(g => g.Count()) - 1;
            var wideRed = red.Where(s => Around(s, size).Count == size).ToList();
            var wideBlue = red == blue ? wideRed : blue.Where(s => Around(s, size).Count == size).ToList();
            if (wideRed.Count > (red == blue ? 1 : 0) && wideBlue.Count > 0) { red = wideRed; blue = wideBlue; }
            Spot homeRed = red[0], homeBlue = blue[0];
            float best = -1f;
            foreach (var a in red)
            foreach (var b in blue)
            {
                float d = Vector3.Distance(a.Pos, b.Pos);
                if (d > best) { best = d; homeRed = a; homeBlue = b; }
            }
            return Beside(team == 0 ? homeRed : homeBlue, room.Players.Where(id => TeamOf(room, id) == team).ToList().IndexOf(player.userID), all);
        }

        // the n-th player of a group: free ground in a ring around the spot, on the same floor; in a tight place the next spawns
        private static Spot Beside(Spot spot, int n, List<Spot> all)
        {
            if (n <= 0) return spot;
            var free = Around(spot, n);
            return free.Count == n ? free[n - 1] : all.OrderBy(s => Vector3.Distance(s.Pos, spot.Pos)).ElementAtOrDefault(n) ?? spot;
        }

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

        private void PutIntoArena(BasePlayer player, Room room)
        {
            if (player.IsDead()) { player.Respawn(); return; }   // OnPlayerRespawn places them
            var spot = SpawnFor(player, room);
            if (spot == null) return;
            Teleport(player, spot);
            Heal(player);
            if (room.Mode.Pvp) GiveKit(player, room);
            else if (room.Mode.Key == "build") GiveBuildStock(player);
        }

        // build rooms craft for free (AdminChatCommands), but the quick craft menu only offers what the
        // inventory could pay for: so every player there carries one full stack of each resource and part
        private static readonly string[] BuildStock =
        {
            "wood", "stones", "metal.fragments", "metal.refined", "cloth", "lowgradefuel", "scrap", "leather",
            "gunpowder", "sulfur", "charcoal", "fat.animal", "gears", "metalspring", "metalpipe", "rope",
            "sewingkit", "tarp", "sheetmetal", "roadsigns", "techparts", "riflebody", "smgbody", "semibody",
        };

        private static void GiveBuildStock(BasePlayer player)
        {
            foreach (var name in BuildStock)
            {
                var def = ItemManager.FindItemDefinition(name);
                if (def == null || player.inventory.GetAmount(def.itemid) > 0) continue;
                var item = ItemManager.Create(def, def.stackable);
                if (item != null && !item.MoveToContainer(player.inventory.containerMain)) item.Remove();
            }
        }

        // everyone in a build room may fly (noclip) there: the developer flag, which the client and the
        // anti-hack accept like admin; plugins and server commands still see a normal player
        private void BuildPowers(Room room)
        {
            foreach (var id in room.Players)
            {
                var p = BasePlayer.FindByID(id);
                if (p != null) Fly(p, room.Mode.Key == "build");
            }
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
            if (player == null || player.IsAdmin || player.IsDead() || !_roomOf.TryGetValue(player.userID, out room) || room.ModeKey != "build") return null;
            var def = name == "inventory.give" ? ItemManager.FindItemDefinition(arg.GetString(0)) : ItemManager.FindItemDefinition(arg.GetInt(0));
            if (def == null) return true;
            if (def.shortname == "supply.signal") { Reply(player, def.displayName.english + " gibt es im Bau-Raum nicht."); return true; }
            var item = ItemManager.Create(def, Mathf.Clamp(arg.GetInt(1, 1), 1, Mathf.Max(1, def.stackable)));
            if (item == null) return true;
            bool placed = name == "inventory.givearm" && item.MoveToContainer(player.inventory.containerBelt) || player.inventory.GiveItem(item);
            if (!placed) { item.Remove(); Reply(player, "Inventar voll."); }
            return true;
        }

        private static void Fly(BasePlayer player, bool on)
        {
            if (player.HasPlayerFlag(BasePlayer.PlayerFlags.IsDeveloper) == on) return;
            player.SetPlayerFlag(BasePlayer.PlayerFlags.IsDeveloper, on);
            player.SendNetworkUpdateImmediate();
            if (on) player.ChatMessage("<color=#ff7a1a>Bau-Raum:</color> <color=#ffffff>noclip</color> zum Fliegen, Items über F1.");
        }

        private object OnPlayerRespawn(BasePlayer player)
        {
            Room room;
            Spot spot = _roomOf.TryGetValue(player.userID, out room) ? SpawnFor(player, room) : _lobbySpawn;
            if (spot == null) return null;
            return new BasePlayer.SpawnPoint { pos = spot.Pos, rot = Quaternion.Euler(0f, spot.Yaw, 0f) };
        }

        private void OnPlayerRespawned(BasePlayer player)
        {
            Room room;
            Heal(player);
            if (!_roomOf.TryGetValue(player.userID, out room)) GiveLobbyKit(player);
            else if (room.Mode.Pvp) GiveKit(player, room);
            else if (room.Mode.Key == "build") GiveBuildStock(player);
        }

        private static void Teleport(BasePlayer player, Spot spot)
        {
            player.EnsureDismounted();
            player.Teleport(spot.Pos);
            player.viewAngles = new Vector3(0f, spot.Yaw, 0f);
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

        private void GiveKit(BasePlayer player, Room room)
        {
            player.inventory.Strip();
            var kit = KitOf(room, player.userID);
            string key = kit.Guns[UnityEngine.Random.Range(0, kit.Guns.Count)];
            if (room.ModeKey == "gungame")
            {
                int level;
                room.Level.TryGetValue(player.userID, out level);
                key = GungameOrder[Mathf.Clamp(level, 0, GungameOrder.Length - 1)];
            }
            if (key == "knife") Give(player, "knife.combat", 1, player.inventory.containerBelt);
            else
            {
                var w = Weapons.FirstOrDefault(x => x.Key == key) ?? Weapons[0];
                string ammo = AmmoFor(w.Ammo, kit.Ammo);
                var gun = ItemManager.CreateByName(w.Item, 1);
                if (gun != null)
                {
                    if (kit.Sights && w.Sights && gun.contents != null)
                    {
                        var sight = ItemManager.CreateByName("weapon.mod.holosight", 1);
                        if (sight != null && !sight.MoveToContainer(gun.contents)) sight.Remove();
                    }
                    var projectile = gun.GetHeldEntity() as BaseProjectile;
                    if (projectile != null)
                    {
                        projectile.primaryMagazine.ammoType = ItemManager.FindItemDefinition(ammo) ?? projectile.primaryMagazine.ammoType;
                        projectile.primaryMagazine.contents = projectile.primaryMagazine.capacity;
                    }
                    if (!gun.MoveToContainer(player.inventory.containerBelt, 0)) gun.Remove();
                }
                Give(player, ammo, w.AmmoAmount, player.inventory.containerMain);
            }
            if (kit.Syringes > 0) Give(player, "syringe.medical", kit.Syringes, player.inventory.containerBelt);
            if (kit.Bandages > 0) Give(player, "bandage", kit.Bandages, player.inventory.containerBelt);
            var armor = Armors.FirstOrDefault(a => a.Key == kit.Armor) ?? Armors[0];
            foreach (var item in armor.Items) if (kit.Helmet == "armor" || !IsHelmet(item)) Give(player, item, 1, player.inventory.containerWear);
            if (kit.Helmet != "armor" && kit.Helmet != "") Give(player, kit.Helmet, 1, player.inventory.containerWear);
            if (room.Mode.Teams) Give(player, room.Team.ContainsKey(player.userID) && room.Team[player.userID] == 1 ? "hat.cap" : "hat.beenie", 1, player.inventory.containerWear);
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
                if (!room.Mode.Pvp || room.Paused) return true;
                var attacker = info?.InitiatorPlayer;
                if (attacker == null || attacker == victim) return null;   // falling, bleeding, own grenade
                if (attacker.IsNpc) return true;
                Room other;
                if (!_roomOf.TryGetValue(attacker.userID, out other) || other != room) return true;
                if (room.Mode.Teams && room.Team.ContainsKey(attacker.userID) && room.Team.ContainsKey(victim.userID) &&
                    room.Team[attacker.userID] == room.Team[victim.userID]) return true;
                return null;
            }
            // buildings, barricades, doors, barrels: only builders may break things, and only on their own plot
            if (entity is DecayEntity)
            {
                var pos = entity.transform.position;
                var attacker = info?.InitiatorPlayer;
                if (attacker == null) return _arenas.Any(a => Covers(a, pos)) ? (object)true : null;   // fire, decay
                Room room;
                if (!_roomOf.TryGetValue(attacker.userID, out room)) return attacker.IsAdmin ? null : (object)true;
                var arena = room.ModeKey == "build" ? ArenaOf(room) : null;
                return arena != null && Covers(arena, pos) ? null : (object)true;
            }
            return null;
        }

        private static bool Covers(Arena a, Vector3 p) => a.Build && !a.Lazy ? InSquare(a, p, PlotHalf + 5f) : Vector3.Distance(p, a.Center) <= a.Radius + 5f;

        private static bool InSquare(Arena a, Vector3 p, float half) => Mathf.Abs(p.x - a.Center.x) <= half && Mathf.Abs(p.z - a.Center.z) <= half;

        private object CanBeWounded(BasePlayer player, HitInfo info)
        {
            Room room;
            return _roomOf.TryGetValue(player.userID, out room) && room.Mode.Pvp ? (object)false : null;
        }

        // builders build only on their own plot; nobody builds in the lobby or the arenas (admins outside rooms may)
        private object CanBuild(Planner planner, Construction prefab, Construction.Target target)
        {
            var player = planner?.GetOwnerPlayer();
            if (player == null) return null;
            Room room;
            if (!_roomOf.TryGetValue(player.userID, out room)) return player.IsAdmin ? null : (object)false;
            if (room.ModeKey != "build") return false;
            var arena = ArenaOf(room);
            var pos = target.entity != null ? target.entity.transform.position : target.position;
            if (arena == null) return false;
            bool inside = arena.Lazy ? Vector3.Distance(arena.Center, pos) <= arena.Radius : InSquare(arena, pos, PlotHalf);
            if (inside) return null;
            Reply(player, "Bauen geht nur auf deiner Fläche.");
            return false;
        }

        private void OnPlayerDeath(BasePlayer victim, HitInfo info)
        {
            if (victim == null || victim.IsNpc || victim.IsBot) return;
            Room room;
            if (!_roomOf.TryGetValue(victim.userID, out room) || !room.Mode.Pvp) return;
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
                OnKill(room, attacker, victim);
            }
            else if (room.Mode.Duel) OnKill(room, OpponentOf(room, victim), victim);
            timer.Once(RespawnDelay, () =>
            {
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
                if (best >= room.Limit)
                {
                    Broadcast(room, "<color=#ffd34d>" + killer.displayName + " gewinnt das Match " + room.ScoreA + ":" + room.ScoreB + "!</color>");
                    FinishDuel(room, killer, victim);
                    room.ScoreA = room.ScoreB = 0;
                }
                else Broadcast(room, killer.displayName + " holt die Runde (" + room.ScoreA + ":" + room.ScoreB + ")");
                timer.Once(RoundPause, () => RestartRound(room));
                return;
            }
            if (mode.Teams)
            {
                int team;
                room.Team.TryGetValue(killer.userID, out team);
                if (team == 0) room.ScoreA++; else room.ScoreB++;
                if (room.Limit > 0 && Mathf.Max(room.ScoreA, room.ScoreB) >= room.Limit)
                    EndMatch(room, (room.ScoreA > room.ScoreB ? "<color=#ff5544>Team Rot</color>" : "<color=#4d8cff>Team Blau</color>") + " gewinnt " + room.ScoreA + ":" + room.ScoreB + "!");
                return;
            }
            if (room.ModeKey == "gungame")
            {
                int level;
                room.Level.TryGetValue(killer.userID, out level);
                if (level >= GungameOrder.Length - 1) { EndMatch(room, killer.displayName + " gewinnt Gungame mit dem Messer!"); return; }
                room.Level[killer.userID] = level + 1;
                if (!killer.IsDead()) GiveKit(killer, room);
                Reply(killer, "Stufe " + (level + 2) + "/" + GungameOrder.Length + ": " + WeaponName(GungameOrder[level + 1]));
                return;
            }
            int kills;
            room.Kills.TryGetValue(killer.userID, out kills);
            if (room.Limit > 0 && kills >= room.Limit) EndMatch(room, killer.displayName + " gewinnt mit " + kills + " Kills!");
        }

        private static string WeaponName(string key) => key == "knife" ? "Messer" : (Weapons.FirstOrDefault(w => w.Key == key)?.Name ?? key);

        private void FinishDuel(Room room, BasePlayer winner, BasePlayer loser)
        {
            if (winner == null || loser == null) return;
            var w = StatsOf(winner);
            var l = StatsOf(loser);
            w.Wins++;
            l.Losses++;
            if (room.ModeKey != "ranked") return;
            float expected = 1f / (1f + Mathf.Pow(10f, (l.Elo - w.Elo) / 400f));
            int delta = Mathf.Max(1, Mathf.RoundToInt(EloK * (1f - expected)));
            w.Elo += delta;
            l.Elo -= delta;
            Broadcast(room, "ELO: " + winner.displayName + " " + w.Elo + " (+" + delta + "), " + loser.displayName + " " + l.Elo + " (-" + delta + ")");
            SaveStats();
        }

        private void EndMatch(Room room, string message)
        {
            Broadcast(room, "<color=#ffd34d>" + message + "</color> Neue Runde startet.");
            room.Paused = true;
            timer.Once(RoundPause + 1f, () =>
            {
                ResetScores(room);
                RestartRound(room);
            });
        }

        private void RestartRound(Room room)
        {
            room.Paused = false;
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
                Reply(player, "Zurück zum Spawn: Die Lobby endet nach einem halben Grid.");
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
            }
            foreach (var room in _rooms)
            {
                if (room.Players.Count == 0) continue;
                var arena = ArenaOf(room);
                if (arena == null) continue;
                foreach (var id in room.Players)
                {
                    var p = BasePlayer.FindByID(id);
                    if (p == null || p.IsDead() || p.IsSleeping()) continue;
                    var pos = p.transform.position;
                    bool outside = room.Mode.Pvp
                        ? Vector2.Distance(new Vector2(pos.x, pos.z), new Vector2(arena.Center.x, arena.Center.z)) > arena.Radius + ZoneSlack
                        : !p.IsAdmin && (arena.Lazy ? Vector3.Distance(pos, arena.Center) > arena.Radius + BuildSlack : !InSquare(arena, pos, PlotHalf + BuildSlack));
                    if (!outside) continue;
                    Reply(p, "Zurück ins Spielfeld.");
                    Teleport(p, SpawnFor(p, room));
                }
            }
        }

        // RCON self-check: every arena has spawn points, every kit item exists, the lobby spawn is known
        [ConsoleCommand("lobby.check")]
        private void CmdCheck(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            foreach (var a in _arenas)
            {
                EnsureSpawns(a);
                if (a.Category == "Custom" && !Stands(a)) problems.Add(a.Name + " is in the list, but nothing stands at " + a.Center);
                if (a.Spawns.Count < (a.Build ? 1 : 2)) problems.Add(a.Category + "/" + a.Name + " has " + a.Spawns.Count + " spawns");
            }
            var items = Weapons.SelectMany(w => new[] { w.Item, w.Ammo }).Concat(Armors.SelectMany(a => a.Items))
                .Concat(Helmets.Select(h => h.Key).Where(k => k != "armor" && k != ""))
                .Concat(Weapons.SelectMany(w => AmmoKinds.Select(k => AmmoFor(w.Ammo, k.Key)))).Concat(new[] { "knife.combat", "syringe.medical", "bandage", "weapon.mod.holosight", "hat.cap", "hat.beenie" }).Distinct();
            foreach (var item in items) if (ItemManager.FindItemDefinition(item) == null) problems.Add("unknown item " + item);
            foreach (var key in GungameOrder) if (key != "knife" && Weapons.All(w => w.Key != key)) problems.Add("gungame weapon " + key);
            if (_lobbySpawn == null) problems.Add("no lobby spawn");
            foreach (var item in LobbyBelt.Concat(LobbyMain).Concat(LobbyPack).Select(g => g[0]).Concat(LobbyMods).Concat(LobbyAmmo)) if (ItemManager.FindItemDefinition(item) == null) problems.Add("unknown lobby item " + item);
            // the lobby kit on a throwaway bot: all guns loaded, attachments on, ammo in the hidden slots, nothing left afterwards
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", (_lobbySpawn?.Pos ?? Vector3.zero) + Vector3.up * 200f) as BasePlayer;
            if (bot != null)
            {
                bot.enableSaving = false;
                bot.userID = 999;
                bot.UserIDString = "999";
                bot.Spawn();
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
                bot.Kill();
            }
            var spawnCounts = _arenas.Where(a => !a.Build).GroupBy(a => a.Category).Select(g => g.Key + " min " + g.Min(a => a.Spawns.Count) + " avg " + g.Average(a => a.Spawns.Count).ToString("0"));
            Puts("check: " + _arenas.Count + " arenas (" + string.Join(", ", spawnCounts) + "); " + (problems.Count == 0 ? "no problems" : problems.Count + " problems:\n  " + string.Join("\n  ", problems)));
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
                foreach (var arena in _arenas.Where(a => !a.Build && !a.Pair))
                {
                    EnsureSpawns(arena);
                    var at = bodies.Select(b => TeamSpawn(b, room, arena).Pos).ToList();
                    float mates = 0f, foes = float.MaxValue;
                    for (int i = 0; i < 8; i++) for (int k = i + 1; k < 8; k++)
                    {
                        float d = Vector3.Distance(at[i], at[k]);
                        if (i % 2 == k % 2) mates = Mathf.Max(mates, d); else foes = Mathf.Min(foes, d);
                    }
                    if (mates > 10f || foes < 8f || at.Distinct().Count() < 8) problems.Add(arena.Name + ": team spread " + mates.ToString("0.0") + " m, enemies " + foes.ToString("0.0") + " m, " + at.Distinct().Count() + " different spots");
                }

                var body = bodies[0];
                room.Kits[0].Guns.Clear();
                room.Kits[0].Guns.AddRange(new[] { "thompson", "crossbow" });
                room.Kits[0].Ammo = "fire";
                room.Kits[0].Helmet = "heavy.plate.helmet";
                room.Kits[0].Syringes = 7;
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
                if (has(bodies[1], "rifle.ak") != 1 || has(bodies[1], "coffeecan.helmet") != 1 || has(bodies[1], "syringe.medical") != 4) problems.Add("blue kit wrong");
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

                room.ModeKey = "duel";
                string json = CuiHelper.ToJson(VersusHud(room, null));
                if (!json.Contains("steamid") || !json.Contains("ELO 1000")) problems.Add("versus panel: " + json);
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
        private void CmdLobby(BasePlayer player, string command, string[] args) => OpenMenu(player, "rooms");

        [ChatCommand("room")]
        private void CmdRoom(BasePlayer player, string command, string[] args)
        {
            if (!_roomOf.ContainsKey(player.userID)) { Reply(player, "Du bist in keinem Raum. /lobby öffnet die Räume."); return; }
            OpenRoom(player);
        }

        [ChatCommand("leave")]
        private void CmdLeave(BasePlayer player, string command, string[] args)
        {
            if (!_roomOf.ContainsKey(player.userID)) { Reply(player, "Du bist in keinem Raum."); return; }
            LeaveRoom(player, true);
            Reply(player, "Zurück in der Lobby.");
        }

        [ChatCommand("join")]
        private void CmdJoin(BasePlayer player, string command, string[] args)
        {
            int n;
            if (args.Length == 0 || !int.TryParse(args[0], out n) || n < 1 || n > RoomCount) { Reply(player, "/join 1-" + RoomCount); return; }
            JoinRoom(player, _rooms[n - 1]);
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
                case "close": CloseMenus(player); return;
                case "tab": OpenMenu(player, arg.GetString(1, "rooms")); return;
                case "join": JoinRoom(player, _rooms[Mathf.Clamp(arg.GetInt(1, 1), 1, RoomCount) - 1]); return;
                case "build": JoinBuild(player, arg.GetString(1)); return;
                case "leave": LeaveRoom(player, true); return;
                case "solo":
                    if (_roomOf.ContainsKey(player.userID)) { Reply(player, "Solo geht nur in der Lobby."); return; }
                    SetSolo(player, !_solo.Contains(player.userID));
                    Reply(player, _solo.Contains(player.userID) ? "Solo an: Du bist allein in der Lobby, nur die Ziele sind da." : "Solo aus: Du siehst wieder alle Spieler.");
                    OpenMenu(player, "rooms");
                    return;
                case "admin":
                    if (player.IsAdmin && player.IsFlying) { Reply(player, "Erst noclip ausschalten, dann Admin."); return; }
                    SetAdmin(player, !player.IsAdmin);
                    if (_roomOf.ContainsKey(player.userID)) OpenRoom(player); else OpenMenu(player, "rooms");
                    return;
                case "roomtab": OpenRoom(player, arg.GetString(1, "Custom")); return;
            }
            Room room;
            if (!_roomOf.TryGetValue(player.userID, out room)) return;
            if (action == "team")       // everyone picks their own team, the owner sorts all players
            {
                ulong id = arg.GetULong(1);
                if (!room.Mode.Teams || !room.Team.ContainsKey(id) || (id != player.userID && room.Owner != player.userID)) return;
                room.Team[id] = 1 - room.Team[id];
                var moved = BasePlayer.FindByID(id);
                if (moved != null && !moved.IsDead()) PutIntoArena(moved, room);
                OpenRoom(player);
                RefreshHuds(room);
                return;
            }
            if (room.Owner != player.userID) { Reply(player, "Nur der Owner kann den Raum einstellen."); return; }
            switch (action)
            {
                case "mode":
                {
                    var mode = ModeOf(arg.GetString(1));
                    if (mode.Duel && room.Players.Count > 2) { Reply(player, "Für " + mode.Name + " dürfen höchstens 2 Spieler im Raum sein."); break; }
                    bool wasBuild = room.ModeKey == "build";
                    room.ModeKey = mode.Key;
                    room.Max = mode.Max;
                    room.Limit = mode.Limit;
                    var arena = ArenaOf(room);
                    if (arena == null || !Fits(mode, arena)) { var free = FirstFree(mode, room); room.ArenaKey = free?.Key; }
                    if (room.ArenaKey == null) { Reply(player, "Keine freie Arena für " + mode.Name + "."); room.ModeKey = wasBuild ? "build" : "ffa"; break; }
                    room.Team.Clear();
                    int t = 0;
                    foreach (var id in room.Players) { if (mode.Teams) room.Team[id] = t++ % 2; }
                    foreach (var id in room.Players) { var p = BasePlayer.FindByID(id); if (p != null) { SetBuffs(p, mode.Key == "build"); if (!mode.Pvp) p.inventory.Strip(); } }
                    ResetScores(room);
                    RestartRound(room);
                    BuildPowers(room);
                    break;
                }
                case "arena":
                {
                    var arena = _arenas.FirstOrDefault(a => a.Key == arg.GetString(1));
                    if (arena == null || !Fits(room.Mode, arena)) break;
                    var claim = ClaimOf(arena);
                    if (claim != null && claim != room) { Reply(player, arena.Name + " ist gerade von Raum " + claim.Id + " belegt."); break; }
                    room.ArenaKey = arena.Key;
                    ResetScores(room);
                    RestartRound(room);
                    break;
                }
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
                        bool all = guns.Count == Weapons.Length;
                        guns.Clear();
                        if (all) guns.Add("ak"); else guns.AddRange(Weapons.Select(w => w.Key));
                    }
                    else if (Weapons.All(w => w.Key != key)) break;
                    else if (!guns.Remove(key)) guns.Add(key);
                    else if (guns.Count == 0) guns.Add(key);      // one weapon always stays
                    Rekit(room);
                    break;
                }
                case "armor": { string key = arg.GetString(1); if (Armors.Any(a => a.Key == key)) KitAt(room, EditTarget(player, room)).Armor = key; Rekit(room); break; }
                case "helmet": { var kit = KitAt(room, EditTarget(player, room)); kit.Helmet = Next(Helmets, kit.Helmet).Key; Rekit(room); break; }
                case "ammo": { var kit = KitAt(room, EditTarget(player, room)); kit.Ammo = Next(AmmoKinds, kit.Ammo).Key; Rekit(room); break; }
                case "syringes": { var kit = KitAt(room, EditTarget(player, room)); kit.Syringes = Mathf.Clamp(kit.Syringes + arg.GetInt(1), 0, 20); Rekit(room); break; }
                case "bandages": { var kit = KitAt(room, EditTarget(player, room)); kit.Bandages = Mathf.Clamp(kit.Bandages + arg.GetInt(1), 0, 20); Rekit(room); break; }
                case "sights": { var kit = KitAt(room, EditTarget(player, room)); kit.Sights = !kit.Sights; Rekit(room); break; }
                case "limit": room.Limit = Mathf.Clamp(room.Limit + arg.GetInt(1), 0, 100); break;
                case "max": room.Max = Mathf.Clamp(room.Max + arg.GetInt(1), Mathf.Max(1, room.Players.Count), room.Mode.Duel ? 2 : 16); break;
                case "kick":
                {
                    var target = BasePlayer.FindByID(arg.GetULong(1));
                    if (target != null && target != player && _roomOf.ContainsKey(target.userID) && _roomOf[target.userID] == room) { LeaveRoom(target, true); Reply(target, "Der Owner hat dich aus dem Raum geschickt."); }
                    break;
                }
            }
            OpenRoom(player, arg.GetString(2, null));
            foreach (var id in room.Players) { var p = BasePlayer.FindByID(id); if (p != null && p != player) ShowHud(p); }
        }

        private static Choice Next(Choice[] list, string key) => list[(System.Array.FindIndex(list, c => c.Key == key) + 1) % list.Length];

        // build tiles: join the room that already builds there, or open a new build room on it
        private void JoinBuild(BasePlayer player, string arenaKey)
        {
            var arena = _arenas.FirstOrDefault(a => a.Key == arenaKey && a.Build);
            if (arena == null) return;
            var claim = ClaimOf(arena);
            if (claim != null) { JoinRoom(player, claim); return; }
            var free = _rooms.FirstOrDefault(r => r.Players.Count == 0);
            if (free == null) { Reply(player, "Alle " + RoomCount + " Räume sind belegt."); return; }
            JoinRoom(player, free, arena.Key, "build");
        }

        // ---------- UI drawing ----------

        private const string Bg = "0.06 0.07 0.09 0.97", Card = "0.12 0.13 0.16 0.96", CardHi = "0.18 0.19 0.23 0.98", Line = "1 1 1 0.06";
        private const string Accent = "1 0.48 0.1 1", Text = "0.93 0.94 0.96 1", Muted = "0.6 0.63 0.68 1", Dim = "0.35 0.37 0.41 1";

        private static string F(float v) => v.ToString("0.####", CultureInfo.InvariantCulture);

        private static void Panel(CuiElementContainer ui, string parent, string color, float x0, float y0, float x1, float y1, string name = null)
        {
            ui.Add(new CuiPanel { Image = { Color = color }, RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) } }, parent, name);
        }

        private static void Label(CuiElementContainer ui, string parent, string text, int size, string color, float x0, float y0, float x1, float y1, TextAnchor align = TextAnchor.MiddleLeft)
        {
            ui.Add(new CuiLabel { Text = { Text = text, FontSize = size, Color = color, Align = align, Font = "robotocondensed-bold.ttf" },
                RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) } }, parent);
        }

        private static void Button(CuiElementContainer ui, string parent, string text, string command, string color, float x0, float y0, float x1, float y1, int size = 12, string textColor = Text)
        {
            ui.Add(new CuiButton { Button = { Command = command, Color = color }, Text = { Text = text, FontSize = size, Color = textColor, Align = TextAnchor.MiddleCenter, Font = "robotocondensed-bold.ttf" },
                RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) } }, parent);
        }

        private static void Icon(CuiElementContainer ui, string parent, string shortname, float x0, float y0, float x1, float y1)
        {
            var def = ItemManager.FindItemDefinition(shortname);
            if (def == null) return;
            ui.Add(new CuiElement { Parent = parent, Components = { new CuiImageComponent { ItemId = def.itemid }, new CuiRectTransformComponent { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) } } });
        }

        private static void Counter(CuiElementContainer ui, string win, string text, string action, bool owner, float x, float y)
        {
            Label(ui, win, text, 11, Text, x + 0.004f, y, x + 0.075f, y + 0.04f);
            if (!owner) return;
            Button(ui, win, "−", "lobby.ui " + action + " -1", Card, x + 0.076f, y, x + 0.1f, y + 0.04f, 13);
            Button(ui, win, "+", "lobby.ui " + action + " 1", Card, x + 0.104f, y, x + 0.128f, y + 0.04f, 13);
        }

        private CuiElementContainer Window(string name, string title, string subtitle)
        {
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0 0 0 0.55" }, RectTransform = { AnchorMin = "0 0", AnchorMax = "1 1" }, CursorEnabled = true }, "Overlay", name);
            Panel(ui, name, Bg, 0.14f, 0.1f, 0.86f, 0.9f, name + ".win");
            string win = name + ".win";
            Panel(ui, win, Accent, 0f, 0.995f, 1f, 1f);
            Label(ui, win, title, 26, Text, 0.025f, 0.9f, 0.6f, 0.985f);
            Label(ui, win, subtitle, 12, Muted, 0.025f, 0.865f, 0.8f, 0.91f);
            Button(ui, win, "✕", "lobby.ui close", "0.2 0.21 0.25 0.9", 0.955f, 0.93f, 0.99f, 0.985f, 16);
            return ui;
        }

        private void OpenMenu(BasePlayer player, string tab)
        {
            CuiHelper.DestroyUi(player, MenuUi);
            CuiHelper.DestroyUi(player, RoomUi);
            var ui = Window(MenuUi, "ARENA LOBBY", "Raum wählen und los. Wer einen leeren Raum betritt, ist Owner und stellt Modus, Arena und Kit ein. Alle Waffen sind frei.");
            string win = MenuUi + ".win";
            var tabs = new[] { new[] { "rooms", "RÄUME" }, new[] { "build", "BAUEN" }, new[] { "top", "RANGLISTE" } };
            for (int i = 0; i < tabs.Length; i++)
            {
                bool on = tabs[i][0] == tab;
                Button(ui, win, tabs[i][1], "lobby.ui tab " + tabs[i][0], on ? Accent : Card, 0.025f + i * 0.13f, 0.79f, 0.145f + i * 0.13f, 0.845f, 13, on ? "0.05 0.05 0.05 1" : Text);
            }
            Panel(ui, win, Line, 0.025f, 0.775f, 0.975f, 0.777f);
            AdminButton(ui, win, player);
            if (tab == "build") DrawBuildTab(ui, win, player);
            else if (tab == "top") DrawTopTab(ui, win, player);
            else DrawRoomsTab(ui, win, player);
            CuiHelper.AddUi(player, ui);
            _menuOpen.Add(player.userID);
        }

        private void DrawRoomsTab(CuiElementContainer ui, string win, BasePlayer player)
        {
            for (int i = 0; i < RoomCount; i++)
            {
                var room = _rooms[i];
                int col = i % 5, row = i / 5;
                float x0 = 0.025f + col * 0.19f, x1 = x0 + 0.18f, y1 = 0.75f - row * 0.36f, y0 = y1 - 0.34f;
                string card = win + ".room" + i;
                bool empty = room.Players.Count == 0;
                var mode = room.Mode;
                Panel(ui, win, empty ? Card : CardHi, x0, y0, x1, y1, card);
                Panel(ui, card, empty ? Dim : mode.Color, 0f, 0.97f, 1f, 1f);
                Label(ui, card, room.Id.ToString(), 34, empty ? Dim : Text, 0.07f, 0.68f, 0.45f, 0.95f);
                Label(ui, card, empty ? "FREI" : mode.Name.ToUpperInvariant(), 12, empty ? Muted : mode.Color, 0.07f, 0.56f, 0.95f, 0.68f);
                Label(ui, card, empty ? "Betreten = Owner werden" : (ArenaOf(room)?.Name ?? "-"), 12, Text, 0.07f, 0.44f, 0.95f, 0.56f);
                Label(ui, card, empty ? "" : "Owner: " + NameOf(room.Owner), 11, Muted, 0.07f, 0.33f, 0.95f, 0.44f);
                Label(ui, card, room.Players.Count + " / " + room.Max, 16, empty ? Dim : Text, 0.55f, 0.72f, 0.93f, 0.92f, TextAnchor.MiddleRight);
                bool full = !empty && room.Players.Count >= room.Max;
                bool mine = _roomOf.ContainsKey(player.userID) && _roomOf[player.userID] == room;
                Button(ui, card, mine ? "DEIN RAUM" : full ? "VOLL" : empty ? "ERÖFFNEN" : "BEITRETEN", full && !mine ? "" : "lobby.ui join " + room.Id,
                    full && !mine ? "0.2 0.2 0.22 0.9" : mine ? "0.25 0.6 0.35 0.95" : Accent, 0.07f, 0.07f, 0.93f, 0.26f, 13, full ? Muted : "0.05 0.05 0.05 1");
            }
            if (_roomOf.ContainsKey(player.userID))
                Button(ui, win, "RAUM VERLASSEN", "lobby.ui leave", "0.6 0.2 0.18 0.95", 0.8f, 0.79f, 0.975f, 0.845f, 12);
            else
            {
                bool solo = _solo.Contains(player.userID);
                Button(ui, win, "REAKTION", "reaction.ui", Card, 0.6f, 0.79f, 0.75f, 0.845f, 12);
                Button(ui, win, solo ? "SOLO AN · ALLE ZEIGEN" : "SOLO TRAINIEREN", "lobby.ui solo", solo ? "0.25 0.6 0.35 0.95" : Card, 0.76f, 0.79f, 0.975f, 0.845f, 12, solo ? "0.05 0.05 0.05 1" : Text);
            }
        }

        private void DrawBuildTab(CuiElementContainer ui, string win, BasePlayer player)
        {
            Label(ui, win, "Flache Bauflächen (über 50 x 50 Foundations), Godrocks und Höhlen. Antippen: Bau-Raum öffnen oder dazukommen.", 12, Muted, 0.025f, 0.72f, 0.975f, 0.77f);
            var groups = new[] { "Biome", "Godrocks", "Höhlen" };
            float y = 0.7f;
            foreach (var g in groups)
            {
                var list = _arenas.Where(a => a.Build && a.Category == g).ToList();
                if (list.Count == 0) continue;
                Label(ui, win, g.ToUpperInvariant(), 13, Accent, 0.025f, y - 0.04f, 0.4f, y);
                y -= 0.045f;
                int perRow = 8;
                for (int i = 0; i < list.Count; i++)
                {
                    int col = i % perRow;
                    if (col == 0 && i > 0) y -= 0.075f;
                    float x0 = 0.025f + col * 0.1185f, x1 = x0 + 0.112f;
                    var claim = ClaimOf(list[i]);
                    string label = list[i].Name + (claim != null ? "\n<size=10>" + NameOf(claim.Owner) + " · " + claim.Players.Count + " drin</size>" : "");
                    Button(ui, win, label, "lobby.ui build " + list[i].Key, claim != null ? "0.18 0.36 0.5 0.95" : Card, x0, y - 0.068f, x1, y, 11);
                }
                y -= 0.09f;
            }
        }

        private void DrawTopTab(CuiElementContainer ui, string win, BasePlayer player)
        {
            Label(ui, win, "RANKED 1v1 · ELO", 13, Accent, 0.025f, 0.72f, 0.5f, 0.765f);
            var top = _stats.OrderByDescending(s => s.Value.Elo).Take(12).ToList();
            float y = 0.71f;
            Label(ui, win, "#", 11, Muted, 0.03f, y - 0.04f, 0.06f, y);
            Label(ui, win, "SPIELER", 11, Muted, 0.07f, y - 0.04f, 0.4f, y);
            Label(ui, win, "ELO", 11, Muted, 0.4f, y - 0.04f, 0.5f, y);
            Label(ui, win, "SIEGE", 11, Muted, 0.5f, y - 0.04f, 0.6f, y);
            Label(ui, win, "K / D", 11, Muted, 0.6f, y - 0.04f, 0.75f, y);
            y -= 0.045f;
            for (int i = 0; i < top.Count; i++)
            {
                var s = top[i].Value;
                bool me = top[i].Key == player.userID;
                Panel(ui, win, me ? "1 0.48 0.1 0.15" : i % 2 == 0 ? "1 1 1 0.03" : "0 0 0 0", 0.025f, y - 0.045f, 0.975f, y);
                Label(ui, win, (i + 1).ToString(), 13, i < 3 ? Accent : Text, 0.03f, y - 0.045f, 0.06f, y);
                Label(ui, win, s.Name ?? top[i].Key.ToString(), 13, Text, 0.07f, y - 0.045f, 0.4f, y);
                Label(ui, win, s.Elo.ToString(), 13, Text, 0.4f, y - 0.045f, 0.5f, y);
                Label(ui, win, s.Wins + " / " + s.Losses, 13, Text, 0.5f, y - 0.045f, 0.6f, y);
                Label(ui, win, s.Kills + " / " + s.Deaths, 13, Text, 0.6f, y - 0.045f, 0.75f, y);
                y -= 0.047f;
            }
            var mine = StatsOf(player);
            Label(ui, win, "Du: ELO " + mine.Elo + " · Siege " + mine.Wins + " · Kills " + mine.Kills + " · Tode " + mine.Deaths, 13, Text, 0.025f, 0.03f, 0.975f, 0.08f);
        }

        private void OpenRoom(BasePlayer player, string arenaTab = null)
        {
            Room room;
            if (!_roomOf.TryGetValue(player.userID, out room)) return;
            CuiHelper.DestroyUi(player, RoomUi);
            CuiHelper.DestroyUi(player, MenuUi);
            var mode = room.Mode;
            bool owner = room.Owner == player.userID;
            var ui = Window(RoomUi, "RAUM " + room.Id + " · " + mode.Name.ToUpperInvariant(),
                owner ? "Du bist Owner. Änderungen gelten sofort für alle im Raum." : "Owner: " + NameOf(room.Owner) + ". Nur der Owner kann einstellen.");
            string win = RoomUi + ".win";
            AdminButton(ui, win, player);

            // modes
            Label(ui, win, "MODUS", 12, Accent, 0.025f, 0.8f, 0.2f, 0.84f);
            for (int i = 0; i < Modes.Length; i++)
            {
                var m = Modes[i];
                bool on = m.Key == room.ModeKey;
                float y1 = 0.79f - i * 0.075f;
                string cell = win + ".mode" + i;
                Panel(ui, win, on ? CardHi : Card, 0.025f, y1 - 0.065f, 0.22f, y1, cell);
                Panel(ui, cell, m.Color, 0f, 0f, 0.025f, 1f);
                Label(ui, cell, m.Name, 13, on ? Text : Muted, 0.08f, 0.45f, 0.98f, 0.95f);
                Label(ui, cell, m.Desc, 9, Dim, 0.08f, 0.05f, 0.98f, 0.5f);
                if (owner) Button(ui, cell, "", "lobby.ui mode " + m.Key, "0 0 0 0", 0f, 0f, 1f, 1f);
            }

            // arenas, grouped by category
            var fitting = _arenas.Where(a => Fits(mode, a)).ToList();
            var cats = fitting.Select(a => a.Category).Distinct().ToList();
            var current = ArenaOf(room);
            string cat = arenaTab != null && cats.Contains(arenaTab) ? arenaTab : current != null && cats.Contains(current.Category) ? current.Category : cats.FirstOrDefault();
            Label(ui, win, "ARENA", 12, Accent, 0.24f, 0.8f, 0.4f, 0.84f);
            for (int i = 0; i < cats.Count; i++)
                Button(ui, win, cats[i], "lobby.ui roomtab " + cats[i], cats[i] == cat ? Accent : Card, 0.31f + i * 0.085f, 0.8f, 0.39f + i * 0.085f, 0.84f, 11, cats[i] == cat ? "0.05 0.05 0.05 1" : Text);
            var shown = fitting.Where(a => a.Category == cat).ToList();
            for (int i = 0; i < shown.Count && i < 24; i++)
            {
                int col = i % 3, row = i / 3;
                float x0 = 0.24f + col * 0.15f, y1 = 0.785f - row * 0.075f;
                var a = shown[i];
                var claim = ClaimOf(a);
                bool on = current != null && current.Key == a.Key;
                bool taken = claim != null && claim != room;
                string color = on ? Accent : taken ? "0.16 0.16 0.18 0.9" : Card;
                string label = a.Name + (taken ? "\n<size=9>belegt: Raum " + claim.Id + "</size>" : "");
                Button(ui, win, label, owner && !taken ? "lobby.ui arena " + a.Key + " " + cat : "", color, x0, y1 - 0.068f, x0 + 0.145f, y1, 11, on ? "0.05 0.05 0.05 1" : taken ? Dim : Text);
            }

            // kit (PvP) or build info
            float kx = 0.71f;
            if (mode.Pvp)
            {
                string target = EditTarget(player, room);
                var kit = owner ? KitAt(room, target) : KitOf(room, player.userID);
                Label(ui, win, mode.Key == "gungame" ? "KIT (Waffen: Gungame)" : "WAFFEN · mehrere = zufällig", 11, Accent, kx, 0.8f, 0.86f, 0.84f);
                if (owner)
                {
                    // whose kit the clicks below change
                    var targets = new List<string[]> { new[] { "0", mode.Teams ? "ROT" : "ALLE", mode.Teams ? "0.7 0.22 0.18 1" : Accent } };
                    if (mode.Teams) targets.Add(new[] { "1", "BLAU", "0.2 0.4 0.8 1" });
                    if (target.Length > 1) targets.Add(new[] { target, NameOf(ulong.Parse(target)), Accent });
                    for (int i = 0; i < targets.Count; i++)
                        Button(ui, win, targets[i][1], "lobby.ui edit " + targets[i][0], targets[i][0] == target ? targets[i][2] : Card, 0.86f + i * 0.039f, 0.803f, 0.897f + i * 0.039f, 0.838f, 9);
                }
                if (mode.Key != "gungame")
                {
                    var list = Weapons.Select(w => new { w.Key, w.Name, w.Item }).ToList();
                    list.Add(new { Key = "random", Name = "Zufall", Item = "" });
                    for (int i = 0; i < list.Count; i++)
                    {
                        int col = i % 7, row = i / 7;
                        float x0 = kx + col * 0.038f, y1 = 0.79f - row * 0.064f;
                        bool on = list[i].Key == "random" ? kit.Guns.Count == Weapons.Length : kit.Guns.Contains(list[i].Key);
                        string cell = win + ".w" + i;
                        Panel(ui, win, on ? "1 0.48 0.1 0.35" : Card, x0, y1 - 0.061f, x0 + 0.036f, y1, cell);
                        if (list[i].Item != "") Icon(ui, cell, list[i].Item, 0.12f, 0.3f, 0.88f, 0.95f);
                        else Label(ui, cell, "?", 22, Text, 0f, 0.3f, 1f, 0.95f, TextAnchor.MiddleCenter);
                        Label(ui, cell, list[i].Name, 7, on ? Text : Muted, 0f, 0f, 1f, 0.3f, TextAnchor.MiddleCenter);
                        if (owner) Button(ui, cell, "", "lobby.ui weapon " + list[i].Key, "0 0 0 0", 0f, 0f, 1f, 1f);
                    }
                }
                for (int i = 0; i < Armors.Length; i++)
                {
                    bool on = Armors[i].Key == kit.Armor;
                    Button(ui, win, Armors[i].Name, owner ? "lobby.ui armor " + Armors[i].Key : "", on ? Accent : Card, kx + i * 0.066f, 0.485f, kx + i * 0.066f + 0.062f, 0.525f, 11, on ? "0.05 0.05 0.05 1" : Text);
                }
                Button(ui, win, "Helm: " + Helmets.First(h => h.Key == kit.Helmet).Name, owner ? "lobby.ui helmet" : "", Card, kx, 0.438f, kx + 0.128f, 0.478f, 11);
                Button(ui, win, "Munition: " + AmmoKinds.First(a => a.Key == kit.Ammo).Name, owner ? "lobby.ui ammo" : "", Card, kx + 0.132f, 0.438f, kx + 0.26f, 0.478f, 11);
                Counter(ui, win, "Spritzen: " + kit.Syringes, "syringes", owner, kx, 0.391f);
                Counter(ui, win, "Bandagen: " + kit.Bandages, "bandages", owner, kx + 0.132f, 0.391f);
                const float ay = 0.464f;
                Button(ui, win, "Visier: " + (kit.Sights ? "AN" : "AUS"), owner ? "lobby.ui sights" : "", kit.Sights ? "0.25 0.6 0.35 0.95" : Card, kx, ay - 0.12f, kx + 0.128f, ay - 0.08f, 11);
                string limitText = mode.Duel ? "Runden: " + room.Limit : mode.Key == "gungame" ? "Limit: Messer" : "Limit: " + (room.Limit == 0 ? "∞" : room.Limit.ToString());
                Label(ui, win, limitText, 12, Text, kx + 0.135f, ay - 0.12f, 0.9f, ay - 0.08f);
                if (owner && mode.Key != "gungame")
                {
                    Button(ui, win, "−", "lobby.ui limit " + (mode.Duel ? -1 : -5), Card, 0.905f, ay - 0.12f, 0.935f, ay - 0.08f, 14);
                    Button(ui, win, "+", "lobby.ui limit " + (mode.Duel ? 1 : 5), Card, 0.94f, ay - 0.12f, 0.97f, ay - 0.08f, 14);
                }
            }
            else Label(ui, win, "BAUEN\n\n<size=12>Creative für alle im Raum: kostenlos bauen und upgraden, Symmetrie, B-Grade und Skins über /menu oder die mittlere Maustaste mit Hammer oder Bauplan. Keine Schäden, gebaut wird nur auf eurer Fläche.</size>", 13, Text, kx, 0.45f, 0.975f, 0.84f, TextAnchor.UpperLeft);

            // players
            float py = 0.295f;
            Label(ui, win, "SPIELER " + room.Players.Count + " / " + room.Max, 12, Accent, kx, py, 0.9f, py + 0.04f);
            if (owner)
            {
                Button(ui, win, "−", "lobby.ui max -1", Card, 0.905f, py, 0.935f, py + 0.04f, 14);
                Button(ui, win, "+", "lobby.ui max 1", Card, 0.94f, py, 0.97f, py + 0.04f, 14);
            }
            for (int i = 0; i < room.Players.Count && i < 8; i++)
            {
                ulong id = room.Players[i];
                float y1 = py - 0.005f - i * 0.03f;
                int k, d;
                room.Kills.TryGetValue(id, out k);
                room.Deaths.TryGetValue(id, out d);
                if (mode.Teams)
                {
                    bool blue = TeamOf(room, id) == 1;
                    Button(ui, win, blue ? "BLAU" : "ROT", owner || id == player.userID ? "lobby.ui team " + id : "", blue ? "0.2 0.4 0.8 1" : "0.7 0.22 0.18 1", kx, y1 - 0.026f, kx + 0.035f, y1 - 0.002f, 9);
                }
                Label(ui, win, NameOf(id) + (id == room.Owner ? "  <color=#ff7a1a>Owner</color>" : ""), 11, Text, mode.Teams ? kx + 0.04f : kx, y1 - 0.028f, 0.845f, y1);
                if (owner && mode.Pvp) Button(ui, win, "KIT", "lobby.ui ownkit " + id, room.Own.ContainsKey(id) ? Accent : Card, 0.85f, y1 - 0.026f, 0.88f, y1 - 0.002f, 9);
                Label(ui, win, mode.Pvp ? k + "/" + d : "", 11, Muted, 0.88f, y1 - 0.028f, 0.93f, y1, TextAnchor.MiddleRight);
                if (owner && id != player.userID) Button(ui, win, "✕", "lobby.ui kick " + id, "0.5 0.18 0.16 0.9", 0.94f, y1 - 0.026f, 0.97f, y1 - 0.002f, 10);
            }

            Button(ui, win, "RAUM VERLASSEN", "lobby.ui leave", "0.6 0.2 0.18 0.95", 0.025f, 0.03f, 0.2f, 0.09f, 12);
            Button(ui, win, "ALLE RÄUME", "lobby.ui tab rooms", Card, 0.21f, 0.03f, 0.36f, 0.09f, 12);
            Button(ui, win, "SPIELEN", "lobby.ui close", Accent, 0.8f, 0.03f, 0.975f, 0.09f, 14, "0.05 0.05 0.05 1");
            CuiHelper.AddUi(player, ui);
            _menuOpen.Add(player.userID);
        }

        // small bar below the compass (which fills the top 4 % of the screen)
        private void ShowHud(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return;
            CuiHelper.DestroyUi(player, HudUi);
            var ui = new CuiElementContainer();
            Room room;
            if (!_roomOf.TryGetValue(player.userID, out room))
            {
                ui.Add(new CuiPanel { Image = { Color = "0.06 0.07 0.09 0.75" }, RectTransform = { AnchorMin = "0.4 0.925", AnchorMax = "0.6 0.955" } }, "Hud", HudUi);
                Label(ui, HudUi, "<color=#ff7a1a>LOBBY</color>  ·  Mittlere Maustaste = Menü", 11, Text, 0f, 0f, 1f, 1f, TextAnchor.MiddleCenter);
                CuiHelper.AddUi(player, ui);
                return;
            }
            var mode = room.Mode;
            var arena = ArenaOf(room);
            if (mode.Duel) { CuiHelper.AddUi(player, VersusHud(room, arena)); return; }
            ui.Add(new CuiPanel { Image = { Color = "0.06 0.07 0.09 0.8" }, RectTransform = { AnchorMin = "0.36 0.91", AnchorMax = "0.64 0.955" } }, "Hud", HudUi);
            Panel(ui, HudUi, mode.Color, 0f, 0f, 0.01f, 1f);
            Label(ui, HudUi, "RAUM " + room.Id + " · " + mode.Name.ToUpperInvariant() + " · " + (arena?.Name ?? "-"), 11, Text, 0.03f, 0.5f, 0.98f, 1f);
            string line;
            if (mode.Teams) line = "<color=#ff5544>Rot " + room.ScoreA + "</color>  :  <color=#4d8cff>" + room.ScoreB + " Blau</color>" + (room.Limit > 0 ? "   (bis " + room.Limit + ")" : "");
            else if (mode.Key == "gungame")
            {
                int level;
                room.Level.TryGetValue(player.userID, out level);
                line = "Stufe " + (level + 1) + "/" + GungameOrder.Length + ": " + WeaponName(GungameOrder[Mathf.Clamp(level, 0, GungameOrder.Length - 1)]);
            }
            else if (mode.Pvp)
            {
                int k, d;
                room.Kills.TryGetValue(player.userID, out k);
                room.Deaths.TryGetValue(player.userID, out d);
                var lead = room.Kills.OrderByDescending(x => x.Value).FirstOrDefault();
                line = "Du " + k + " / " + d + (lead.Value > 0 ? "   ·   Führt: " + NameOf(lead.Key) + " " + lead.Value : "") + (room.Limit > 0 ? "   (bis " + room.Limit + ")" : "");
            }
            else line = "Creative an · /menu für Bau-Optionen · /room Einstellungen · /leave";
            Label(ui, HudUi, line, 11, Muted, 0.03f, 0f, 0.98f, 0.5f);
            CuiHelper.AddUi(player, ui);
        }

        // 1v1: both players with Steam picture and stats, the score between them, arena and weapon small on top
        private CuiElementContainer VersusHud(Room room, Arena arena)
        {
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0.06 0.07 0.09 0.85" }, RectTransform = { AnchorMin = "0.29 0.855", AnchorMax = "0.71 0.955" } }, "Hud", HudUi);
            Panel(ui, HudUi, room.Mode.Color, 0f, 0.975f, 1f, 1f);
            string guns = string.Join(" vs ", room.Players.Take(2).Select(id => { var k = KitOf(room, id); return k.Guns.Count == 1 ? WeaponName(k.Guns[0]) : "Zufall"; }).Distinct());
            Label(ui, HudUi, room.Mode.Name.ToUpperInvariant() + " · " + (arena?.Name ?? "-") + " · " + guns, 9, Muted, 0.2f, 0.76f, 0.8f, 0.97f, TextAnchor.MiddleCenter);
            Label(ui, HudUi, room.ScoreA + " : " + room.ScoreB, 24, "1 0.83 0.3 1", 0.4f, 0.24f, 0.6f, 0.78f, TextAnchor.MiddleCenter);
            Label(ui, HudUi, "bis " + room.Limit, 9, Muted, 0.4f, 0.04f, 0.6f, 0.24f, TextAnchor.MiddleCenter);
            for (int side = 0; side < 2; side++) VersusSide(ui, room, side);
            return ui;
        }

        private void VersusSide(CuiElementContainer ui, Room room, int side)
        {
            bool left = side == 0;
            float x0 = left ? 0.1f : 0.6f, x1 = left ? 0.4f : 0.9f;
            var align = left ? TextAnchor.MiddleLeft : TextAnchor.MiddleRight;
            if (room.Players.Count <= side) { Label(ui, HudUi, "wartet auf Gegner …", 12, Muted, x0, 0.3f, x1, 0.75f, align); return; }
            ulong id = room.Players[side];
            Stats s;
            if (!_stats.TryGetValue(id, out s)) s = new Stats();
            ui.Add(new CuiElement { Parent = HudUi, Components = { new CuiRawImageComponent { SteamId = id.ToString() }, new CuiRectTransformComponent { AnchorMin = left ? "0.01 0.1" : "0.91 0.1", AnchorMax = left ? "0.09 0.88" : "0.99 0.88" } } });
            Label(ui, HudUi, NameOf(id), 14, Text, x0, 0.52f, x1, 0.8f, align);
            Label(ui, HudUi, "ELO " + s.Elo + "  ·  <color=#59cc73>" + s.Wins + " W</color> <color=#e0564a>" + s.Losses + " L</color>", 11, Text, x0, 0.28f, x1, 0.54f, align);
            Label(ui, HudUi, "K/D " + (s.Kills / (float)Mathf.Max(1, s.Deaths)).ToString("0.00", CultureInfo.InvariantCulture) + "  ·  HS " + (s.Hits > 0 ? Mathf.RoundToInt(s.Heads * 100f / s.Hits) + "%" : "-"), 11, Muted, x0, 0.05f, x1, 0.3f, align);
        }

        private void RefreshHuds(Room room)
        {
            foreach (var id in room.Players) ShowHud(BasePlayer.FindByID(id));
        }

        // ---------- helpers ----------

        private static string NameOf(ulong id)
        {
            var p = BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);
            return p != null ? p.displayName : id.ToString();
        }

        private void Reply(BasePlayer player, string message) => player.ChatMessage(Prefix + message);

        private void Broadcast(Room room, string message)
        {
            foreach (var id in room.Players) { var p = BasePlayer.FindByID(id); if (p != null) Reply(p, message); }
        }

        // kill corpses, backpacks and dropped guns from arena fights
        private void OnEntitySpawned(PlayerCorpse corpse)
        {
            if (corpse != null && _roomOf.ContainsKey(corpse.playerSteamID)) NextTick(() => { if (corpse != null && !corpse.IsDestroyed) corpse.Kill(); });
        }

        private void OnEntitySpawned(DroppedItemContainer pack)
        {
            if (pack != null && _roomOf.ContainsKey(pack.playerSteamID)) NextTick(() => { if (pack != null && !pack.IsDestroyed) pack.Kill(); });
        }

        private void OnEntitySpawned(DroppedItem dropped)
        {
            if (dropped == null) return;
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
