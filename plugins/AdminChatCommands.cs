// Requires: UiKit
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Admin Chat Commands", "Alex", "1.25.1")]
    [Description("Admin tools: chat commands, marker teleport, instant free crafting, free building, no workbench, infinite ammo, hammer remove, creative toggle, admin management")]
    public class AdminChatCommands : RustPlugin
    {
        // Container skin colours exist only on staging (and future builds), not on main: reach them by
        // reflection so one plugin file compiles and runs on both server branches.
        private static readonly System.Reflection.PropertyInfo ColourProp = typeof(BuildingBlock).GetProperty("customColour");
        private static readonly System.Reflection.MethodInfo SetColourMethod = typeof(BuildingBlock).GetMethod("SetCustomColour", new[] { typeof(uint) });
        private static readonly System.Reflection.MethodInfo PlayerColourMethod = typeof(BuildingBlock).GetMethod("GetShippingContainerBlockColourForPlayer");
        private static readonly System.Reflection.MethodInfo GradeColourMethod = typeof(BuildingBlock).GetMethod("ChangeGradeAndSkin",
            new[] { typeof(BuildingGrade.Enum), typeof(ulong), typeof(bool), typeof(bool), typeof(uint?) });

        private static object MemberOf(object target, string name)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var field = target.GetType().GetField(name, flags);
            if (field != null) return field.GetValue(target);
            var property = target.GetType().GetProperty(name, flags);
            return property != null ? property.GetValue(target) : null;
        }

        private static uint ColourOf(BuildingBlock block) => ColourProp != null ? (uint)ColourProp.GetValue(block) : 0u;

        private static void SetColour(BuildingBlock block, uint colour)
        {
            if (SetColourMethod != null) SetColourMethod.Invoke(block, new object[] { colour });
        }

        private static uint PlayerColour(BasePlayer player) => PlayerColourMethod != null ? (uint)PlayerColourMethod.Invoke(null, new object[] { player }) : 0u;

        private static void ChangeGrade(BuildingBlock block, BuildingGrade.Enum grade, ulong skin, uint? colour)
        {
            if (GradeColourMethod != null) GradeColourMethod.Invoke(block, new object[] { grade, skin, false, true, colour });
            else block.ChangeGradeAndSkin(grade, skin, false, true);
        }
        private const float MarkerTeleportHeightOffset = 3f;
        private const float RaycastStartHeight = 1000f;
        private const float HammerRemoveRange = 30f;      // hammer + R removes, hammer + Ctrl+E honeycombs, this far
        private const string HarmonyId = "alex.adminchatcommands";

        [PluginReference] private Plugin Lobby, BaseManager, Loadout, BuildKeys, SkyControl;
        private static AdminChatCommands _instance;
        private Harmony _harmony;
        private int _removeMask, _entityMask;       // building parts and deployables; for hammer + R also vehicles, items, corpses

        private readonly HashSet<ulong> _godPlayers = new HashSet<ulong>();
        // players who switched to legit mode with /creative; saved so it survives restarts
        private HashSet<ulong> _legitPlayers = new HashSet<ulong>();
        private int _groundMask;

        // ---------- setup ----------

        private void Init()
        {
            // trees left out on purpose so you land on the ground or a building, not a treetop
            _groundMask = LayerMask.GetMask("Terrain", "World", "Construction", "Deployed", "Default");
            _removeMask = LayerMask.GetMask("Construction", "Deployed");
            _entityMask = _removeMask | LayerMask.GetMask("Default", "World", "Terrain", "Vehicle Detailed", "Vehicle World", "Vehicle Large", "Harvestable", "Ragdoll", "Physics Debris", "AI");
            _legitPlayers = Interface.Oxide.DataFileSystem.ReadObject<HashSet<ulong>>(Name) ?? new HashSet<ulong>();
            LoadBuildStates();

            // workbench level 3 for buffed players: the game derives crafting, research and the
            // client's workbench flags from this one getter
            _instance = this;
            _tunnelFriends = Interface.Oxide.DataFileSystem.ReadObject<HashSet<ulong>>("AdminChatCommands_TunnelFriends") ?? new HashSet<ulong>();
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(AccessTools.PropertyGetter(typeof(BasePlayer), "currentCraftLevel"),
                postfix: new HarmonyMethod(typeof(AdminChatCommands), nameof(CraftLevelPostfix)));

            // Steam rejects tickets with NetworkIdentityFailure when a friend joins over the
            // Tailscale IP instead of the public IP. Accept that one error for Tailscale peers and for
            // players from the playit tunnel. Admins from the tunnel stay out, because a stolen ticket would carry their rights;
            // only the Steam IDs in data/AdminChatCommands_TunnelFriends.json are let in anyway.
            _harmony.Patch(AccessTools.Method(typeof(Auth_Steam), "ValidateConnecting"),
                prefix: new HarmonyMethod(typeof(AdminChatCommands), nameof(SteamAuthPrefix)));
        }

        private static readonly System.Reflection.FieldInfo AuthWaitingList = AccessTools.Field(typeof(Auth_Steam), "waitingList");

        private static HashSet<ulong> _tunnelFriends = new HashSet<ulong>();

        private static void SteamAuthPrefix(ulong steamid, ref AuthResponse response)
        {
            if (response != AuthResponse.NetworkIdentityFailure) return;
            var waiting = AuthWaitingList?.GetValue(null) as List<Network.Connection>;
            var connection = waiting?.Find(c => c.userid == steamid);
            if (connection == null) return;
            if (!AcceptsMismatch(steamid, connection.ipaddress)) return;
            Debug.LogWarning($"[AdminChatCommands] Steam NetworkIdentityFailure for {steamid} from {connection.ipaddress} - accepted");
            response = AuthResponse.OK;
        }

        private static bool AcceptsMismatch(ulong steamid, string address)
        {
            if (IsTailscaleAddress(address)) return true;
            if (!(address ?? "").StartsWith("127.")) return false;      // the playit agent on this PC hands every tunnel player a 127.x address
            return _tunnelFriends.Contains(steamid) || !(ServerUsers.Is(steamid, ServerUsers.UserGroup.Owner) || ServerUsers.Is(steamid, ServerUsers.UserGroup.Moderator));
        }

        // Tailscale hands out addresses from 100.64.0.0/10
        private static bool IsTailscaleAddress(string address)
        {
            var parts = (address ?? "").Split(':')[0].Split('.');
            int a, b;
            return parts.Length == 4 && int.TryParse(parts[0], out a) && int.TryParse(parts[1], out b)
                && a == 100 && b >= 64 && b <= 127;
        }

        private void Unload()
        {
            if (_harmony != null) _harmony.UnpatchAll(HarmonyId);
            SaveBuildStates();
            Interface.Oxide.DataFileSystem.WriteObject(LobbyBuffsFile, _lobbyBuffs.Where(p => BasePlayer.FindByID(p.Key) != null).ToDictionary(p => p.Key, p => p.Value));
            foreach (var boost in UnityEngine.Object.FindObjectsOfType<VehicleSpeedBoost>()) UnityEngine.Object.Destroy(boost);
            foreach (var player in BasePlayer.activePlayerList) { CloseMenu(player); UiKit.Hide(player, GradeBarUi); }
            _instance = null;
        }

        private static void CraftLevelPostfix(BasePlayer __instance, ref float __result)
        {
            if (_instance != null && _instance.HasBuffs(__instance)) __result = 3f;
        }

        private void SaveLegit() => Interface.Oxide.DataFileSystem.WriteObject(Name, _legitPlayers);

        private void OnServerInitialized()
        {
            // serverauto.cfg can reset these to false, so enforce them here
            ConVar.Creative.freeBuild = true;
            ConVar.Creative.freeRepair = true;
            LoadGradeOptions();
            RestoreLobbyBuffs();
            foreach (var player in BasePlayer.activePlayerList) ApplyMode(player);
            timer.Every(KeepMarkInterval, KeepMarkTick);
            // turrets and SAM sites placed with auto power before a reload keep it
            foreach (var e in BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(x => x is AutoTurret || x is SamSite || x is GunTrap).ToList())
            {
                BuildState s;
                if (e.OwnerID != 0 && _build.TryGetValue(e.OwnerID, out s) && s.AutoPower) _powered.Add(e.net.ID.Value);
            }
            // placed before the plugin knew them
            foreach (var socket in BaseNetworkable.serverEntities.OfType<IOEntity>().ToList())
            {
                var owner = socket.GetParentEntity();
                BuildState s;
                if (owner != null && !(owner is IOEntity) && owner.OwnerID != 0 && _build.TryGetValue(owner.OwnerID, out s) && s.AutoPower) PowerUp(socket);
            }
            timer.Every(PowerInterval, PowerTick);
            ConVar.Server.max_sleeping_bags = -1000;    // below 0 = no limit; the game mode sets 15 on every start, and the game adds 1 in places
            foreach (var e in BaseNetworkable.serverEntities.OfType<Elevator>()) if (!e.IsStatic && ButtonOf(e) != null) _elevators.Add(e);
            timer.Every(60f, () => { foreach (var v in SpawnedVehicles()) if (!HasIsland(v.OwnerID)) v.Kill(); });
        }

        private void OnPlayerConnected(BasePlayer player) { _creativeNow.Remove(player.userID); ApplyMode(player); }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            ulong id = player.userID;
            _godPlayers.Remove(id);
            _speed.Remove(id);
            _keep.Remove(id);
            _rambo.Remove(id);
            _keysHinted.Remove(id);
            _brushes.Remove(id);
        }

        // Admins get creative mode unless they switched it off (the Lobby plugin turns it on for build rooms);
        // everyone in creative also gets all blueprints.
        private void ApplyMode(BasePlayer player)
        {
            if (player == null) return;
            ulong id = player.userID;
            bool forced;
            bool creative = _lobbyBuffs.TryGetValue(id, out forced) ? forced : player.IsAdmin && !_legitPlayers.Contains(id);
            // room changes call this every time: only touch creative and blueprints when the mode really changes
            bool was;
            if (_creativeNow.TryGetValue(id, out was) && was == creative) return;
            _creativeNow[id] = creative;
            SetCreative(id, creative);
            if (creative) player.blueprints.UnlockAll();      // the client only crafts blueprints it knows: rockets, C4, AK ... also in build rooms and with admin off
        }
        private readonly Dictionary<ulong, bool> _creativeNow = new Dictionary<ulong, bool>();

        private static void SetCreative(ulong id, bool on)
        {
            ConsoleSystem.Run(ConsoleSystem.Option.Server.Quiet(), "creative.togglecreativemodeuser", id.ToString(), on ? "true" : "false");
        }

        // ---------- permission helpers ----------

        // Set by the Lobby plugin per player: true = creative and buffs on (build rooms, admins or not),
        // false = everything off (PvP rooms, normal players in the lobby). No entry = the rules below.
        private readonly Dictionary<ulong, bool> _lobbyBuffs = new Dictionary<ulong, bool>();

        // a reload of this plugin keeps the rights: the Lobby plugin only sends them when somebody changes rooms
        private const string LobbyBuffsFile = "AdminChatCommands_LobbyBuffs";

        private void RestoreLobbyBuffs()
        {
            if (Lobby == null) return;
            var saved = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, bool>>(LobbyBuffsFile) ?? new Dictionary<ulong, bool>();
            foreach (var player in BasePlayer.activePlayerList)
            {
                bool on;
                if (Lobby.Call("InBuildRoom", player) is true) _lobbyBuffs[player.userID] = true;
                else if (saved.TryGetValue(player.userID, out on)) _lobbyBuffs[player.userID] = on;
            }
        }

        private void SetLobbyBuffs(ulong id, object state)
        {
            if (state is bool) _lobbyBuffs[id] = (bool)state;
            else _lobbyBuffs.Remove(id);
            var player = BasePlayer.FindByID(id);
            if (player == null) return;
            ApplyMode(player);
            GradeBar(player, player.GetActiveItem());
            if (state is bool && !(bool)state)
            {
                _godPlayers.Remove(id);
                _rambo.Remove(id);
                _speed.Remove(id);
            }
            SkyControl?.Call("ApplySky", player);
        }

        private bool HasBuffs(BasePlayer player)
        {
            if (player == null) return false;
            bool forced;
            if (_lobbyBuffs.TryGetValue(player.userID, out forced)) return forced;
            if (!player.IsAdmin) return false;
            ulong id = player.userID;
            return !_legitPlayers.Contains(id);
        }

        private bool IsAllowed(BasePlayer player)
        {
            if (player == null) return false;
            if (player.IsAdmin) return true;
            SendReply(player, "Admins only.");
            return false;
        }

        private bool IsBuffAllowed(BasePlayer player)
        {
            bool forced;
            if (player != null && _lobbyBuffs.TryGetValue(player.userID, out forced))
            {
                if (forced) return true;
                SendReply(player, "Not here: buffs are only available in the lobby build rooms.");
                return false;
            }
            if (!IsAllowed(player)) return false;
            if (HasBuffs(player)) return true;
            SendReply(player, "You are playing legit. Use /creative to turn the admin buffs back on.");
            return false;
        }

        private static BasePlayer PlayerOf(Component component)
        {
            return component == null ? null : component.GetComponent<BasePlayer>();
        }

        // ---------- chat commands ----------

        [ChatCommand("help")]
        private void CmdHelp(BasePlayer player, string command, string[] args)
        {
            if (!IsAllowed(player)) return;
            string topic = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            // German topic names still work, English ones are shown
            topic = topic == "spieler" ? "player" : topic == "bauen" ? "build" : topic == "natur" ? "nature" : topic;
            var names = new List<string>();
            var pick = new List<string[]>();
            foreach (var t in HelpTopics)
            {
                names.Add(t[0]);
                if (t[0].StartsWith(topic)) pick.Add(t);
            }
            if (pick.Count == 0)
            {
                SendReply(player, "No topic '" + topic + "'. Topics: " + string.Join(", ", names.ToArray()));
                return;
            }
            if (topic == "")
            {
                string mode = HasBuffs(player) ? "<color=#7ed957>Creative ON</color>" : "<color=#ff6b6b>Legit</color>";
                SendReply(player, "<size=16><color=#ffb400>Admin commands</color></size>   Mode: " + mode + "\n" +
                    "<color=#9a9a9a>One topic only: /help " + string.Join(" | ", names.ToArray()) + "</color>");
            }
            // one message per topic: one long chat message gets cut off by the client
            foreach (var t in pick) SendReply(player, HelpText(t));
            if (topic == "") SendReply(player, "<size=11><color=#9a9a9a>Automatic in creative: instant craft, free crafting and building, no workbench, infinite ammo</color></size>");
        }

        // topic name, title, then command/text pairs
        private static readonly string[][] HelpTopics =
        {
            new[] { "player", "Player",
                "/creative", "admin buffs on/off (play legit)",
                "/noclip", "fly on/off",
                "/flyspeed 1-100", "fly speed, 10 = normal; Shift is five times as fast",
                "/god", "god mode on/off",
                "/heal", "full health, food, water",
                "/spawn mini | list | clear", "a vehicle in front of you, full tank; F1 works too",
                "/summon bradley | chinook | patrol [n] [drive]", "tanks and helicopters where you look; drive = you drive it",
                "/speed 0.1-10", "vehicle speed, 1 = normal",
                "/rambo [real|hv|pyro|c4 [freq]|off]", "every shot a rocket or C4 (freq = RF C4), endless explosives",
                "/unlockall", "unlock all blueprints",
                "Map marker", "teleport there" },
            new[] { "build", "Build",
                "/menu", "build menu (middle-click with hammer/plan if switched on there)",
                "F, Ctrl + F", "next and last grade you build in, with hammer or plan in hand (every key can be changed: build menu, Keybinds)",
                "/bgrade hammer", "on/off: hold left click with the hammer and sweep over parts = your chosen grade and skin, right click = one grade down",
                "/bgrade all 1-4|skin [force]", "your parts within 100 m to this grade, force = better ones too",
                "/showtc", "building blocked zones as spheres, hammer on a tool cupboard: only its building stays visible",
                "Hammer + R", "remove what you look at: building parts, deployables, vehicles, items, corpses",
                "/color", "container pieces in one color",
                "/merge", "sort the parts within 40 m into buildings by what really touches",
                "/clear inventory", "empty your inventory",
                "/autoturretgun", "auto turrets get the gun in your hand, with its ammo and attachments (reset = Python)",
                "/doors [close]", "open or close every door of the base you look at",
                "/clear entities", "items, wrecks, crates and corpses away",
                "/clearground", "remove everything that lies on the ground",
                "/clear", "delete all buildings of your island",
                "/undo, /redo", "the last 8 states of your island",
                "/clear buildings [type] [radius]", "delete only some, /undo works too",
                "/clear except", "pick foundations to keep, then /clear buildings" },
            new[] { "base", "Save and load bases (Base Manager)",
                "/base", "menu: bases, phases, costs, raid calculator",
                "/phase", "phases of the base here (tab in the middle mouse menu)",
                "/phase save [name] | 0 | back", "save the phase, preview phase 0, your base again",
                "/base new | name | auto", "another base, rename, autosave",
                "/base register | /refill", "remember what is in the boxes, fill them again",
                "/raise 0.1 | -0.1 | max", "your whole base on the build island up or down, as it stands",
                "/base backup [1 | now]", "copies of your island made by themselves, bring one back",
                "/easylocker save | get name", "hotbar and armor as a kit, hammer fills a locker row per hit, or puts the kit into a box",
                "/easylocker nextrow 1-3", "the next hit replaces this row",
                "/easybox save | get name", "hammer saves a box, hammer fills others with it",
                "/easybox fill 1-6 stacks", "hammer puts full stacks of this hotbar slot into boxes, 1000 = full",
                "/easybox clearbox", "hammer empties every box it hits",
                "/base start name", "record: build, upgrade, demolish",
                "/base save [name]", "save current phase, next one starts",
                "/base save finish", "save last phase, base done",
                "/base area", "pick an area with the hammer, save as phase",
                "/base load name [phase]", "tool with preview, left-click builds",
                "/base next | prev | complete", "while building: next phase, previous, all",
                "/base speed | fake | real", "pieces per second, color mode, real materials",
                "/base delete name | list", "delete, show all",
                "/base share name | get [name|all]", "bases on GitHub: give one, list or take",
                "/base snap | lock | tol", "with tool: best spot, freeze preview, tolerance",
                "/base stop | desc text", "stop recording, set description",
                "Middle-click", "with tool: mode, rotate, move, snap" },
            new[] { "raid", "Raid room",
                "/load name", "place a saved base, before the raid",
                "/base quicksave [name]", "save the base you stand in",
                "/base register", "remember what is in the boxes",
                "/refill", "fill boxes and lockers again",
                "/raid raid | def", "look at a tool cupboard: whose base",
                "/skip", "start the raid (owner)",
                "/mls", "MLRS on the enemy base",
                "/raid", "room window",
                "/raid end", "end the raid (owner)" },
            new[] { "nature", "Nature (Lorax)",
                "/lorax what [1-500]", "nodes, trees, farm, animals or all faster",
                "/lorax off | status | list", "normal, values, spawn groups" },
            new[] { "server", "Server",
                "/time hh:mm", "set the time of day",
                "/save", "save now",
                "/admin", "switch your own admin off and on again",
                "/admin give | remove name", "owners only: grant or take admin (name, link or ID)",
                "/admin list", "all admins" },
        };

        private static string HelpText(string[] topic)
        {
            var sb = new StringBuilder("<color=#4fa3ff><b>" + topic[1] + "</b></color>");
            for (int i = 2; i + 1 < topic.Length; i += 2)
                sb.Append("\n<color=#ffd966>" + topic[i] + "</color>  <color=#cfcfcf>" + topic[i + 1] + "</color>");
            return sb.ToString();
        }

        [ChatCommand("creative")]
        private void CmdCreative(BasePlayer player, string command, string[] args)
        {
            if (!IsAllowed(player)) return;
            ulong id = player.userID;
            bool nowLegit = _legitPlayers.Add(id);
            if (!nowLegit) _legitPlayers.Remove(id);
            SaveLegit();
            if (nowLegit) { _godPlayers.Remove(id); _speed.Remove(id); }
            ApplyMode(player);
            SkyControl?.Call("ApplySky", player);
            SendReply(player, nowLegit
                ? "Legit mode: creative and admin buffs OFF. Turn off noclip with /noclip first if needed."
                : "Creative mode: admin buffs ON.");
        }

        // like noclip a setting of the client: the server asks the player's game to change it
        [ChatCommand("flyspeed")]
        private void CmdFlySpeed(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            float speed;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (args.Length != 1 || !float.TryParse(args[0].Replace(',', '.'), System.Globalization.NumberStyles.Float, inv, out speed) || !(speed >= 1f && speed <= 100f))
            {
                SendReply(player, "Usage: /flyspeed 1-100, e.g. /flyspeed 5 for careful building (10 = normal)");
                return;
            }
            player.SendConsoleCommand("noclipspeed " + speed.ToString(inv));
            player.SendConsoleCommand("noclipspeedfast " + (speed * 5f).ToString(inv));
            player.SendConsoleCommand("noclipspeedslow " + (speed / 5f).ToString(inv));
            SendReply(player, "Fly speed " + speed.ToString(inv) + ", with Shift " + (speed * 5f).ToString(inv) + ". /flyspeed 10 = normal");
        }

        [ChatCommand("noclip")]
        private void CmdNoclip(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            // noclip is a client-side admin command, so the server asks the client to run it
            player.SendConsoleCommand("noclip");
        }

        [ChatCommand("god")]
        private void CmdGod(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            ulong id = player.userID;
            bool on = _godPlayers.Add(id);
            if (!on) _godPlayers.Remove(id);
            SendReply(player, on ? "God mode ON" : "God mode OFF");
        }

        [ChatCommand("heal")]
        private void CmdHeal(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            player.health = player.MaxHealth();
            player.metabolism.calories.SetValue(player.metabolism.calories.max);
            player.metabolism.hydration.SetValue(player.metabolism.hydration.max);
            player.metabolism.bleeding.SetValue(0f);
            player.metabolism.radiation_poison.SetValue(0f);
            player.SendNetworkUpdateImmediate();
            SendReply(player, "Healed.");
        }

        [ChatCommand("unlockall")]
        private void CmdUnlockAll(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            player.blueprints.UnlockAll();
            SendReply(player, "All blueprints unlocked.");
        }

        [ChatCommand("time")]
        private void CmdTime(BasePlayer player, string command, string[] args)
        {
            if (!IsAllowed(player)) return;
            // accepts 10, 1:00, 01:00, 24:00 (= midnight)
            var match = args.Length == 1 ? System.Text.RegularExpressions.Regex.Match(args[0], @"^(\d{1,2})(?::(\d{2}))?$") : System.Text.RegularExpressions.Match.Empty;
            int hours = match.Success ? int.Parse(match.Groups[1].Value) : -1;
            int minutes = match.Success && match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0;
            if (hours < 0 || hours > 24 || minutes > 59 || (hours == 24 && minutes > 0))
            {
                SendReply(player, "Usage: /time [0:00 to 24:00], e.g. /time 10:00");
                return;
            }
            float time = (hours % 24) + minutes / 60f;
            ConsoleSystem.Run(ConsoleSystem.Option.Server.Quiet(), "env.time", time.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SendReply(player, string.Format("Time set to {0:00}:{1:00}.", hours, minutes));
        }

        [ChatCommand("save")]
        private void CmdSave(BasePlayer player, string command, string[] args)
        {
            if (!IsAllowed(player)) return;
            ConsoleSystem.Run(ConsoleSystem.Option.Server, "server.save");
            SendReply(player, "Server saved.");
            Puts(string.Format("{0} saved the server", player.displayName));
        }

        private const float FoundationSize = 3f;
        private const int DefaultClearRadius = 80;    // in foundations
        private const int MaxClearRadius = 300;

        private const float KeepMarkInterval = 2f;

        // /clear except: foundations picked with the hammer survive the next /clear confirm, with everything on them
        private readonly Dictionary<ulong, HashSet<BuildingBlock>> _keep = new Dictionary<ulong, HashSet<BuildingBlock>>();

        private const float ConfirmTime = 30f;
        private class PendingClear { public List<DecayEntity> Doomed; public int Radius; public float Until; }
        private readonly Dictionary<ulong, PendingClear> _pending = new Dictionary<ulong, PendingClear>();

        private const string ClearUsage = "/clear inventory = empty your inventory\n/clear entities = items on the ground, wrecks and crates of bradley, helicopter and chinook, corpses\n" +
            "/clear = delete all buildings of your build island at once, /undo brings them back\n" +
            "/clear buildings [type] [radius in foundations, 1-300, default 80] = the same for a part. Away from the islands there is no /undo: there it asks for /confirm\n" +
            "Type: walls, floors, foundations, doors, deployables (no type = everything)\n" +
            "/clear except = pick foundations to keep, then /clear buildings [radius]; /clear cancel drops the pick";

        // every door, garage door, hatch and shutter of the building the player looks at, else of the one he stands in
        [ChatCommand("doors")]
        private void CmdDoors(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            RaycastHit hit;
            var looked = Physics.Raycast(player.eyes.HeadRay(), out hit, 60f, _removeMask, QueryTriggerInteraction.Ignore) ? (hit.GetEntity() as DecayEntity)?.GetBuilding() : null;
            var building = looked ?? player.GetBuildingPrivilege()?.GetBuilding();
            if (building == null) { SendReply(player, "Look at a base or stand in it. /doors opens all its doors, /doors close closes them."); return; }
            bool open = args.Length == 0 || args[0].ToLowerInvariant() != "close";
            int n = SetDoors(building, open);
            SendReply(player, n == 0 ? "No door to " + (open ? "open." : "close.") : n + (n == 1 ? " door " : " doors ") + (open ? "opened. /doors close closes them again." : "closed."));
        }

        private static int SetDoors(BuildingManager.Building building, bool open)
        {
            var doors = building.decayEntities.OfType<Door>().Where(d => !d.IsDestroyed && d.IsOpen() != open).ToList();
            foreach (var door in doors) door.SetOpen(open, true);
            return doors.Count;
        }

        // RCON: a foundation high up with two doors, opened and closed
        [ConsoleCommand("doors.test")]
        private void ConDoorsTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var at = new Vector3(0f, 900f, 0f);
            var parts = new List<DecayEntity>();
            try
            {
                foreach (var path in new[] { "assets/prefabs/building core/foundation/foundation.prefab", "assets/prefabs/building/door.hinged/door.hinged.metal.prefab", "assets/prefabs/building/wall.frame.garagedoor/wall.frame.garagedoor.prefab" })
                {
                    var e = GameManager.server.CreateEntity(path, at + Vector3.right * 3f * parts.Count) as DecayEntity;
                    if (e is BuildingBlock) ((BuildingBlock)e).grounded = true;
                    e.enableSaving = false;
                    e.Spawn();
                    e.AttachToBuilding(parts.Count == 0 ? BuildingManager.server.NewBuildingID() : parts[0].buildingID);
                    parts.Add(e);
                }
                var building = parts[0].GetBuilding();
                int opened = SetDoors(building, true);
                bool open = parts.OfType<Door>().All(d => d.IsOpen());
                int closed = SetDoors(building, false);
                bool shut = parts.OfType<Door>().All(d => !d.IsOpen());
                Puts("doors.test: " + (opened == 2 && open && closed == 2 && shut ? "PASS" : "FAIL opened " + opened + " " + open + ", closed " + closed + " " + shut));
            }
            finally { foreach (var e in parts) if (!e.IsDestroyed) e.Kill(); }
        }

        // what lies on the ground: the whole build island, elsewhere (raid preparation, admins) 100 m around the player
        [ChatCommand("clearground")]
        private void CmdClearGround(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            var plot = Lobby?.Call("BuildPlot", player);
            bool wrecks = command == "entities";
            int n = plot is Vector4 ? ClearGround((Vector4)plot, IslandReach, wrecks) : ClearGround(player.transform.position, 100f, wrecks);
            if (wrecks) { SendReply(player, n == 0 ? "Nothing to clear." : n + (n == 1 ? " thing" : " things") + " removed: items, bags, wrecks, crates and corpses."); return; }
            SendReply(player, n == 0 ? "Nothing lies on the ground." : n + (n == 1 ? " item" : " items") + " removed from the ground.");
        }

        // wrecks and their fire, the crates of a bradley, helicopter or chinook, and corpses
        private static bool IsWreck(BaseEntity e) => e is ServerGib || e is FireBall || e is LockedByEntCrate || e is HackableLockedCrate || e is BaseCorpse;

        private static int ClearGround(Vector3 center, float half, bool wrecks = false)
        {
            var lying = BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => (e is DroppedItem || e is DroppedItemContainer || wrecks && IsWreck(e)) && !e.IsDestroyed &&
                Mathf.Abs(e.transform.position.x - center.x) <= half && Mathf.Abs(e.transform.position.z - center.z) <= half).ToList();
            foreach (var e in lying)
            {
                (e as DroppedItemContainer)?.inventory?.Clear();        // a bag would drop its content
                (e as StorageContainer)?.inventory?.Clear();
                if (e is LootableCorpse && ((LootableCorpse)e).containers != null) foreach (var c in ((LootableCorpse)e).containers) c?.Clear();
                e.Kill();
            }
            return lying.Count;
        }

        // RCON: things on the ground go, a box and what lies further away stay
        [ConsoleCommand("ground.test")]
        private void CcGroundTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var at = new Vector3(0f, 720f, -900f);
            System.Func<float, BaseEntity> drop = x => ItemManager.CreateByName("wood", 5).Drop(at + Vector3.right * x, Vector3.zero);
            BaseEntity near = drop(0f), far = drop(60f);
            var bag = GameManager.server.CreateEntity("assets/prefabs/misc/item drop/item_drop_backpack.prefab", at + Vector3.right * 3f) as DroppedItemContainer;
            bag.inventory = new ItemContainer();
            bag.inventory.ServerInitialize(null, 6);
            bag.inventory.GiveUID();
            bag.Spawn();
            ItemManager.CreateByName("stones", 5).MoveToContainer(bag.inventory);
            var box = GameManager.server.CreateEntity("assets/prefabs/deployable/large wood storage/box.wooden.large.prefab", at + Vector3.right * 6f);
            box.enableSaving = false;
            box.Spawn();
            // wrecks only go with /clear entities
            var wreck = new List<BaseEntity>();
            foreach (var path in new[] { "assets/prefabs/npc/m2bradley/bradley_crate.prefab", "assets/prefabs/npc/m2bradley/servergibs_bradley.prefab", "assets/prefabs/npc/m2bradley/oilfireball2.prefab", "assets/prefabs/deployable/chinooklockedcrate/codelockedhackablecrate.prefab" })
            {
                var e = GameManager.server.CreateEntity(path, at + Vector3.right * (9f + wreck.Count));
                if (e == null) { Puts("ground.test: no " + path); continue; }
                e.enableSaving = false;
                e.Spawn();
                wreck.Add(e);
            }
            int n = ClearGround(at, 30f);
            bool stayed = wreck.All(e => !e.IsDestroyed);
            int w = ClearGround(at, 30f, true);
            bool wrecksOk = wreck.Count == 4 && stayed && w == 4 && wreck.All(e => e == null || e.IsDestroyed);
            NextTick(() =>
            {
                bool ok = wrecksOk && n == 2 && (near == null || near.IsDestroyed) && (bag == null || bag.IsDestroyed) && far != null && !far.IsDestroyed && box != null && !box.IsDestroyed && ClearGround(at, 30f) == 0;
                Puts("ground.test: " + (ok ? "PASS" : "FAIL, removed " + n + ", wrecks " + w + " of " + wreck.Count + " " + stayed));
                if (far != null && !far.IsDestroyed) far.Kill();
                if (box != null && !box.IsDestroyed) box.Kill();
            });
        }

        private Vector4? _testIsland;

        // RCON: what asks and what does not, with one foundation high up
        [ConsoleCommand("clear.test")]
        private void CcClearTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var at = new Vector3(0f, 720f, -900f);
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at) as BasePlayer;
            bot.enableSaving = false;
            bot.userID = 996;
            bot.UserIDString = "996";
            bot.displayName = "Clear test";
            bot.Spawn();
            bot.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);
            var bad = new List<string>();
            BuildingBlock block = null;
            System.Action<string, string, bool> want = (command, words, removed) =>
            {
                if (block == null || block.IsDestroyed)
                {
                    block = GameManager.server.CreateEntity("assets/prefabs/building core/foundation/foundation.prefab", at) as BuildingBlock;
                    block.enableSaving = false;
                    block.grounded = true;
                    block.Spawn();
                    block.AttachToBuilding(BuildingManager.server.NewBuildingID());
                }
                CmdClear(bot, command, words.Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries));
                if (block.IsDestroyed != removed) bad.Add((_testIsland.HasValue ? "island: " : "elsewhere: ") + command + " " + words + (removed ? " removed nothing" : " removed at once"));
            };
            try
            {
                if (!IsBuffAllowed(bot)) bad.Add("the bot may not build");
                want("clear", "buildings 2", false);
                CmdConfirm(bot, "confirm", new string[0]);
                if (!block.IsDestroyed) bad.Add("/confirm removed nothing");
                _testIsland = new Vector4(at.x, at.y, at.z, 80f);
                want("clear", "help", false);
                want("clear", "buildings walls", false);
                want("clear", "", true);
                want("clear", "buildings", true);
            }
            catch (System.Exception e) { bad.Add(e.ToString()); }
            _testIsland = null;
            _pending.Remove(996);
            if (block != null && !block.IsDestroyed) block.Kill();
            bot.Kill();
            Puts("clear.test: " + (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad.ToArray())));
        }

        // On a build island /clear removes at once, after keeping the state for /undo (BaseManager). Where that is not possible, away
        // from the islands or during a preview, it only counts and /confirm removes. Removed are building blocks plus everything attached (doors, TCs, boxes ...)
        [ChatCommand("clear")]
        private void CmdClear(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (sub == "") args = new[] { sub = "buildings" };
            if (sub == "inventory" || sub == "inv")
            {
                var inv = player.inventory;      // slots from 24 on are hidden: ammo and build material of the Lobby plugin
                foreach (var item in inv.containerMain.itemList.Where(i => i.position < 24).Concat(inv.containerBelt.itemList).Concat(inv.containerWear.itemList).ToList()) { item.RemoveFromContainer(); item.Remove(); }
                SendReply(player, "Inventory emptied.");
                return;
            }
            if (sub == "entities" || sub == "entity") { CmdClearGround(player, "entities", args); return; }
            if (sub == "ground") { CmdClearGround(player, command, args); return; }
            if (sub == "except")
            {
                _keep[player.userID] = new HashSet<BuildingBlock>();
                SendReply(player, "Hit the foundations you want to keep with the hammer (again = deselect). " +
                    "Then /clear buildings [radius] deletes everything else, /clear cancel aborts.");
                return;
            }
            if (sub == "cancel")
            {
                bool had = _keep.Remove(player.userID) | _pending.Remove(player.userID);
                SendReply(player, had ? "Cancelled." : "Nothing to cancel.");
                return;
            }
            if (sub != "buildings" && sub != "building")
            {
                SendReply(player, ClearUsage);
                return;
            }
            args = args.Skip(1).ToArray();
            HashSet<BuildingBlock> keep;
            if (_keep.TryGetValue(player.userID, out keep))
            {
                keep.RemoveWhere(b => b == null || b.IsDestroyed);
                if (keep.Count == 0) { SendReply(player, "No foundation selected. Hit one with the hammer or use /clear cancel."); return; }
            }
            // optional kind first: only walls, floors, foundations, doors or deployables
            string kind = keep == null && args.Length > 0 ? ClearKind(args[0]) : null;
            if (kind != null) args = args.Length > 1 ? new[] { args[1] } : new string[0];
            int radius = DefaultClearRadius;
            if (args.Length > 1 || (args.Length == 1 && (!int.TryParse(args[0], out radius) || radius < 1 || radius > MaxClearRadius)))
            {
                SendReply(player, ClearUsage);
                return;
            }
            // Vis has a fixed collider buffer that a 240 m radius can overflow, so scan every entity by distance
            float range = radius * FoundationSize;
            Vector3 centre = player.transform.position;
            var island = _testIsland ?? Lobby?.Call("BuildPlot", player) as Vector4?;       // on a build island only what stands there, never the neighbour's base
            var doomed = new List<DecayEntity>();
            foreach (var networkable in BaseNetworkable.serverEntities)
            {
                var entity = networkable as DecayEntity;
                if (entity == null || entity.IsDestroyed || (!(entity is BuildingBlock) && entity.buildingID == 0)) continue;
                if ((entity.transform.position - centre).sqrMagnitude > range * range) continue;
                if (island.HasValue && (Mathf.Abs(entity.transform.position.x - island.Value.x) > IslandReach || Mathf.Abs(entity.transform.position.z - island.Value.z) > IslandReach)) continue;
                if (keep != null && OnKeptFoundation(entity, keep)) continue;
                if (kind != null && !IsClearKind(entity, kind)) continue;
                doomed.Add(entity);
            }
            if (doomed.Count == 0) { SendReply(player, "Nothing to remove within " + radius + " foundations."); return; }
            _pending[player.userID] = new PendingClear { Doomed = doomed, Radius = radius, Until = Time.realtimeSinceStartup + ConfirmTime };
            if (island.HasValue && (_testIsland.HasValue || BaseManager?.Call("UndoPoint", player, "before /clear") is true)) { CmdConfirm(player, "undo", args); return; }
            SendReply(player, string.Format("{0} building parts and objects within {1} foundations ({2:0} m){3} would be removed. No /undo here: type /confirm within {4:0} s.",
                doomed.Count, radius, radius * FoundationSize, keep != null ? ", without the kept foundations," : "", ConfirmTime));
        }

        [ChatCommand("confirm")]
        private void CmdConfirm(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            PendingClear p;
            if (!_pending.TryGetValue(player.userID, out p) || Time.realtimeSinceStartup > p.Until)
            {
                _pending.Remove(player.userID);
                SendReply(player, "Nothing to confirm. First /clear.");
                return;
            }
            _pending.Remove(player.userID);
            _keep.Remove(player.userID);
            BaseManager?.Call("BackupIsland", player, "before /clear");
            int removed = 0;
            foreach (var entity in p.Doomed)
            {
                if (entity == null || entity.IsDestroyed) continue;
                entity.Kill(BaseNetworkable.DestroyMode.None);
                removed++;
            }
            Interface.CallHook("OnBuildingsCleared", player);
            SendReply(player, string.Format("Removed {0} building parts and building objects within {1} foundations ({2:0} m).", removed, p.Radius, p.Radius * FoundationSize) + (command == "undo" ? " <color=#40ff40>/undo brings them back.</color>" : ""));
            Puts(string.Format("{0} cleared {1} entities in {2} m", player.displayName, removed, p.Radius * FoundationSize));
        }

        // chat word (singular, plural or German) to a /clear kind, null when it is no kind
        private static string ClearKind(string word)
        {
            switch (word.ToLowerInvariant())
            {
                case "wall": case "walls": case "wand": case "wände": return "wall";
                case "floor": case "floors": case "boden": case "böden": return "floor";
                case "foundation": case "foundations": case "fundament": case "fundamente": return "foundation";
                case "door": case "doors": case "tür": case "türen": return "door";
                case "deployable": case "deployables": return "deployable";
                default: return null;
            }
        }

        // walls include doorways, windows, half and low walls; deployables are everything that is no building block and no door
        private static bool IsClearKind(BaseEntity entity, string kind)
        {
            if (kind == "door") return entity is Door;
            if (kind == "deployable") return !(entity is BuildingBlock) && !(entity is Door);
            var block = entity as BuildingBlock;
            return block != null && block.ShortPrefabName.StartsWith(kind);
        }

        // the kept foundation itself, or anything standing over its footprint (walls on its edges, floors, doors, TCs ...)
        private static bool OnKeptFoundation(BaseEntity entity, HashSet<BuildingBlock> keep)
        {
            var block = entity as BuildingBlock;
            if (block != null && keep.Contains(block)) return true;
            Vector3 pos = entity.transform.position;
            foreach (var f in keep)
            {
                if (f == null || f.IsDestroyed) continue;
                Vector3 local = f.transform.InverseTransformPoint(pos);
                Bounds b = f.bounds;
                if (local.y < b.min.y - 0.5f) continue;
                if (local.x >= b.min.x - 0.05f && local.x <= b.max.x + 0.05f && local.z >= b.min.z - 0.05f && local.z <= b.max.z + 0.05f) return true;
            }
            return false;
        }

        // hammer hits toggle the kept foundations while /clear except is active (no repair or upgrade on that hit)
        private object OnHammerHit(BasePlayer player, HitInfo info)
        {
            if (player == null || info == null) return null;
            BuildState sym;
            if (_build.TryGetValue(player.userID, out sym) && sym.Pick != null)
            {
                var hit = info.HitEntity as BuildingBlock;
                if (hit == null || !IsFoundation(hit)) return null;
                bool picked = sym.Pick.Add(hit);
                if (!picked) sym.Pick.Remove(hit);
                SendReply(player, (picked ? "Pattern: " : "Deselected: ") + sym.Pick.Count + " foundations. Then press Finish pattern in the menu.");
                DrawPick(player, sym.Pick, KeepMarkInterval + 0.1f);
                return true;
            }
            HashSet<BuildingBlock> keep;
            if (!_keep.TryGetValue(player.userID, out keep)) return null;
            var block = info.HitEntity as BuildingBlock;
            if (block == null || !block.ShortPrefabName.Contains("foundation")) return null;
            bool added = keep.Add(block);
            if (!added) keep.Remove(block);
            SendReply(player, (added ? "Kept: " : "Deselected: ") + keep.Count + " foundations selected.");
            DrawKeep(player, keep, KeepMarkInterval + 0.1f);
            return true;
        }

        private void KeepMarkTick()
        {
            foreach (var player in BasePlayer.activePlayerList)
            {
                HashSet<BuildingBlock> keep;
                if (player != null && _keep.TryGetValue(player.userID, out keep)) DrawKeep(player, keep, KeepMarkInterval + 0.1f);
                BuildState sym;
                if (player != null && _build.TryGetValue(player.userID, out sym) && sym.Pick != null) DrawPick(player, sym.Pick, KeepMarkInterval + 0.1f);
            }
        }

        // client-side marks: a green box and a "KEEP" text (text keeps its colour at distance) on every kept foundation
        private static void DrawKeep(BasePlayer player, HashSet<BuildingBlock> keep, float duration)
        {
            var green = new Color(0.25f, 1f, 0.25f);
            foreach (var f in keep)
            {
                if (f == null || f.IsDestroyed) continue;
                Vector3 top = f.transform.position + Vector3.up * 0.2f;
                player.SendConsoleCommand("ddraw.box", duration, green, top, 2.6f);
                player.SendConsoleCommand("ddraw.text", duration, green, top + Vector3.up * 0.6f, "<size=16><b>KEEP</b></size>");
            }
        }

        private static void DrawPick(BasePlayer player, HashSet<BuildingBlock> pick, float duration)
        {
            var blue = new Color(0.3f, 0.7f, 1f);
            foreach (var f in pick)
            {
                if (f == null || f.IsDestroyed) continue;
                Vector3 top = f.transform.position + Vector3.up * 0.2f;
                player.SendConsoleCommand("ddraw.box", duration, blue, top, 2.6f);
                player.SendConsoleCommand("ddraw.text", duration, blue, top + Vector3.up * 0.6f, "<size=16><b>PATTERN</b></size>");
            }
        }

        // ---------- who is an admin ----------

        private static bool Listed(ulong id) => ServerUsers.Is(id, ServerUsers.UserGroup.Owner) || ServerUsers.Is(id, ServerUsers.UserGroup.Moderator);

        private static bool Given(ServerUsers.User user) => (user?.notes ?? "").StartsWith("giveadmin by");

        // the owners of the server, not those who got it from somebody: only they give admin and take it away
        private static bool IsHead(ulong id) => ServerUsers.Is(id, ServerUsers.UserGroup.Owner) &&
            (!Given(ServerUsers.Get(id)) || ServerUsers.GetAll(ServerUsers.UserGroup.Owner).All(Given));

        // also with admin switched off
        private bool Head(BasePlayer player)
        {
            if (player != null && IsHead(player.userID)) return true;
            if (player != null) SendReply(player, "Only the owner of the server gives admin or takes it away.");
            return false;
        }

        [ChatCommand("admin")]
        private void CmdAdmin(BasePlayer player, string command, string[] args)
        {
            if (player == null || !Listed(player.userID)) { SendReply(player, "You are not an admin."); return; }
            string word = args.Length > 0 ? args[0].ToLowerInvariant() : "", who = string.Join(" ", args.Skip(1).ToArray()).Trim();
            if (word == "" || word == "on" || word == "off")
            {
                bool on = word == "" ? !player.IsAdmin : word == "on";
                if (!on && player.IsAdmin && player.IsFlying) { SendReply(player, "Turn noclip off first."); return; }
                SwitchAdmin(player, on);
                SendReply(player, on ? "Admin is on." : "Admin is off: you are a normal player. /admin switches it on again.");
                return;
            }
            if (word == "list") { AdminList(player); return; }
            if (word != "give" && word != "remove" || who == "") { SendReply(player, "/admin  you: on or off\n/admin list\n/admin give Name  ·  /admin remove Name"); return; }
            if (!Head(player)) return;
            if (word == "give")
            {
                var found = BasePlayer.activePlayerList.Where(p => p != null && p.displayName.ToLowerInvariant().Contains(who.ToLowerInvariant())).ToList();
                if (found.Count > 1) { SendReply(player, "Several players match: " + string.Join(", ", found.Select(p => p.displayName).ToArray())); return; }
                if (found.Count == 1) GiveAdmin(player, found[0].userID);
                else CmdGiveAdmin(player, command, new[] { who });
                return;
            }
            var admins = FindAdmins(who);
            if (admins.Count != 1) { SendReply(player, admins.Count == 0 ? "No admin named '" + who + "'. /admin list shows them." : "Several admins match, use the SteamID64 from /admin list."); return; }
            if (admins[0] == player.userID) { SendReply(player, "You stay an owner, or nobody could give it back. /admin off makes you a normal player."); return; }
            if (IsHead(admins[0])) { SendReply(player, "That is an owner of the server: only the users.cfg changes that."); return; }
            RemoveAdmin(admins[0]);
            SendReply(player, "Admin removed: " + admins[0]);
            Puts(player.displayName + " took admin from " + admins[0]);
        }

        private static List<ulong> FindAdmins(string who)
        {
            ulong id;
            var all = ServerUsers.GetAll(ServerUsers.UserGroup.Owner).Concat(ServerUsers.GetAll(ServerUsers.UserGroup.Moderator)).ToList();
            if (IsSteamId64(who, out id)) return all.Where(u => u.steamid == id).Select(u => u.steamid).ToList();
            who = who.ToLowerInvariant();
            return all.Where(u => ((BasePlayer.FindByID(u.steamid) ?? BasePlayer.FindSleeping(u.steamid))?.displayName ?? u.username ?? "").ToLowerInvariant().Contains(who)).Select(u => u.steamid).ToList();
        }

        private void SwitchAdmin(BasePlayer player, bool on)
        {
            if (!on) _godPlayers.Remove(player.userID);
            var connection = player.net?.connection;
            if (connection != null) connection.authLevel = !on ? 0u : ServerUsers.Is(player.userID, ServerUsers.UserGroup.Owner) ? 2u : 1u;
            player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, on);
            player.SendNetworkUpdateImmediate();
            if (Lobby != null) Lobby.Call("SetAdmin", player, on);       // and what goes with it in the lobby
            else if (on) ApplyMode(player);
        }

        private void RemoveAdmin(ulong id)
        {
            var target = BasePlayer.FindByID(id);
            if (target != null && target.IsConnected)
            {
                if (target.IsAdmin && target.IsFlying) target.SendConsoleCommand("noclip");
                SwitchAdmin(target, false);
                SendReply(target, "You are no longer an admin.");
            }
            ServerUsers.Remove(id);
            ServerUsers.Save();
        }

        // RCON: who may give and take admin; nothing is saved
        [ConsoleCommand("admin.test")]
        private void ConAdminTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            const ulong a = 76561190000000001UL, b = 76561190000000002UL;
            var problems = new List<string>();
            try
            {
                ServerUsers.Set(a, ServerUsers.UserGroup.Owner, "TestOwner", "owner", -1L);
                ServerUsers.Set(b, ServerUsers.UserGroup.Owner, "TestGiven", "giveadmin by TestOwner", -1L);
                if (!IsHead(a) || IsHead(b)) problems.Add("the wrong one may give admin");
                if (!Listed(b) || Listed(b + 1) || IsHead(b + 1)) problems.Add("the wrong one is listed");
                if (FindAdmins("testgiv").Count != 1 || FindAdmins("testgiv")[0] != b || FindAdmins(a.ToString()).Count != 1) problems.Add("an admin is not found");
            }
            finally { ServerUsers.Remove(a); ServerUsers.Remove(b); }
            if (Listed(a) || Listed(b)) problems.Add("the test admins stay");
            Puts("admin.test: " + (problems.Count == 0 ? "PASS, " + ServerUsers.GetAll(ServerUsers.UserGroup.Owner).Count() + " admin(s)" : "FAIL " + string.Join("; ", problems.ToArray())));
        }

        [ChatCommand("giveadmin")]
        private void CmdGiveAdmin(BasePlayer player, string command, string[] args)
        {
            if (!Head(player)) return;
            const string usage = "Usage: /giveadmin [Steam name from the profile link, e.g. StumblyPenguin] or [SteamID64]";
            if (args.Length != 1)
            {
                SendReply(player, usage);
                return;
            }

            // accepts a SteamID64, a profile link, or the custom name from steamcommunity.com/id/<name>
            string input = args[0].Trim().TrimEnd('/');
            var link = System.Text.RegularExpressions.Regex.Match(input, @"steamcommunity\.com/(id|profiles)/([^/?#]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (link.Success) input = link.Groups[2].Value;

            ulong targetId;
            if (IsSteamId64(input, out targetId))
            {
                GiveAdmin(player, targetId);
                return;
            }
            if (!System.Text.RegularExpressions.Regex.IsMatch(input, @"^[A-Za-z0-9_-]{2,32}$"))
            {
                SendReply(player, usage);
                return;
            }

            SendReply(player, string.Format("Looking up Steam profile '{0}'...", input));
            webrequest.Enqueue("https://steamcommunity.com/id/" + input + "/?xml=1", null, (code, body) =>
            {
                if (player == null || !player.IsConnected) return;
                var found = code == 200 && body != null
                    ? System.Text.RegularExpressions.Regex.Match(body, @"<steamID64>(\d{17})</steamID64>")
                    : System.Text.RegularExpressions.Match.Empty;
                ulong resolvedId;
                if (!found.Success || !IsSteamId64(found.Groups[1].Value, out resolvedId))
                {
                    SendReply(player, string.Format("No Steam profile named '{0}' found.", input));
                    return;
                }
                GiveAdmin(player, resolvedId);
            }, this);
        }

        private static bool IsSteamId64(string value, out ulong id)
        {
            id = 0;
            return value.Length == 17 && value.StartsWith("7656") && ulong.TryParse(value, out id);
        }

        private void GiveAdmin(BasePlayer player, ulong targetId)
        {
            if (ServerUsers.Is(targetId, ServerUsers.UserGroup.Owner))
            {
                SendReply(player, string.Format("{0} is already an admin.", targetId));
                return;
            }

            var target = BasePlayer.FindByID(targetId) ?? BasePlayer.FindSleeping(targetId);
            string name = target != null ? target.displayName : "unknown";
            ServerUsers.Set(targetId, ServerUsers.UserGroup.Owner, name, "giveadmin by " + player.displayName, -1L);
            ServerUsers.Save();

            if (target != null && target.IsConnected)
            {
                target.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);
                if (target.net != null && target.net.connection != null) target.net.connection.authLevel = 2;
                target.SendNetworkUpdateImmediate();
                ApplyMode(target);
                SendReply(target, "You are an admin now. Commands: /help");
            }
            SendReply(player, string.Format("Admin granted: {0} ({1})", name, targetId));
            Puts(string.Format("{0} gave admin to {1} ({2})", player.displayName, name, targetId));
        }

        [ChatCommand("adminlist")]
        private void CmdAdminList(BasePlayer player, string command, string[] args)
        {
            if (IsAllowed(player)) AdminList(player);
        }

        private void AdminList(BasePlayer player)
        {
            var sb = new StringBuilder("<color=#ffb400>Admins</color>");
            int count = 0;
            foreach (var user in ServerUsers.GetAll(ServerUsers.UserGroup.Owner))
            {
                var p = BasePlayer.FindByID(user.steamid) ?? BasePlayer.FindSleeping(user.steamid);
                string name = p != null ? p.displayName : user.username;
                if (string.IsNullOrEmpty(name) || name == "unnamed") name = "unknown";
                sb.Append('\n').Append(name).Append(" - ").Append(user.steamid);
                if (IsHead(user.steamid)) sb.Append(" (owner)");
                if (p != null && p.IsConnected) sb.Append(p.IsAdmin ? " (online)" : " (online, switched off)");
                count++;
            }
            if (count == 0) sb.Append("\nnone");
            SendReply(player, sb.ToString());
        }

        // ---------- vehicles on the build islands ----------
        // The game's own spawn command is for admins only, and builders are none. Only what is on this list, never an NPC.

        private const int MaxVehicles = 10;         // per player
        private const float IslandReach = 174f;     // the island with its hills down to the sea

        // word for /spawn, prefab file name
        private static readonly string[][] Vehicles =
        {
            new[] { "mini", "minicopter.entity" }, new[] { "scrapheli", "scraptransporthelicopter" }, new[] { "attackheli", "attackhelicopter.entity" }, new[] { "chinook", "ch47.entity" },
            new[] { "car", "car_4mod_01" }, new[] { "car2", "car_2mod_01" }, new[] { "car3", "car_3mod_01" }, new[] { "car4", "car_4mod_01" }, new[] { "sedan", "sedantest.entity" },
            new[] { "motorbike", "motorbike" }, new[] { "sidecar", "motorbike_sidecar" }, new[] { "bike", "pedalbike" }, new[] { "trike", "pedaltrike" },
            new[] { "snowmobile", "snowmobile" }, new[] { "tomaha", "tomahasnowmobile" }, new[] { "crane", "magnetcrane.entity" },
            new[] { "rowboat", "rowboat" }, new[] { "rhib", "rhib" }, new[] { "tugboat", "tugboat" }, new[] { "ptboat", "ptboat" }, new[] { "kayak", "kayak" },
            new[] { "sub", "submarinesolo.entity" }, new[] { "sub2", "submarineduo.entity" },
            new[] { "ballista", "ballista.entity" }, new[] { "catapult", "catapult.entity" }, new[] { "ram", "batteringram.entity" }, new[] { "siegetower", "siegetower.entity" },
        };

        private static string FileOf(string path) => System.IO.Path.GetFileName(path.Replace('\\', '/')).ToLowerInvariant().Replace(".prefab", "");

        // word, file name or whole path to the prefab, null when it is no vehicle a builder may have
        private static string VehiclePrefab(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            string file = FileOf(name);
            var known = Vehicles.FirstOrDefault(v => v[0] == file || v[1] == file || v[1] == file + ".entity");
            if (known != null) file = known[1];
            return GameManifest.Current.entities.FirstOrDefault(p =>
            {
                if (FileOf(p) != file) return false;
                string low = p.ToLowerInvariant();
                return known != null || low.Contains("/modularcar/") && !file.StartsWith("_");       // the car variants of the F1 list
            })?.ToLowerInvariant();
        }

        private static List<BaseVehicle> SpawnedVehicles() => BaseNetworkable.serverEntities.OfType<BaseVehicle>()
            .Where(v => v != null && !v.IsDestroyed && !v.enableSaving && v.OwnerID != 0 && VehiclePrefab(v.PrefabName) != null).ToList();

        private bool HasIsland(ulong id)
        {
            var player = BasePlayer.FindAwakeOrSleepingByID(id);
            return player != null && (player.IsAdmin || Lobby?.Call("BuildPlot", player) is Vector4);
        }

        private static BaseVehicle MakeVehicle(string prefab, Vector3 pos, Quaternion rot, ulong owner)
        {
            var v = GameManager.server.CreateEntity(prefab, pos, rot) as BaseVehicle;
            if (v == null) return null;
            v.OwnerID = owner;
            v.enableSaving = false;
            v.Spawn();
            return v;
        }

        // engine parts and fuel; the modules of a car are there a moment later
        private static void ReadyVehicle(BaseVehicle v)
        {
            if (v == null || v.IsDestroyed) return;
            v.AdminFixUp(3);
            var fuel = v.GetFuelSystem();
            if (fuel != null && fuel.GetFuelAmount() < 100) fuel.AddFuel(500);
        }

        [ChatCommand("spawn")]
        private void CmdSpawn(BasePlayer player, string command, string[] args)
        {
            string word = args.Length > 0 ? string.Join("", args).ToLowerInvariant() : "list";
            if (word == "list") { SendReply(player, "<color=#ffb400>/spawn</color>  " + string.Join(", ", Vehicles.Select(v => v[0])) + "\n/spawn clear removes yours."); return; }
            if (word == "clear")
            {
                var mine = SpawnedVehicles().Where(v => v.OwnerID == player.userID).ToList();
                foreach (var v in mine) v.Kill();
                SendReply(player, mine.Count + " vehicles removed.");
                return;
            }
            SpawnVehicle(player, word);
        }

        private void SpawnVehicle(BasePlayer player, string name)
        {
            if (!IsBuffAllowed(player)) return;
            var plot = Lobby?.Call("BuildPlot", player);
            if (!(plot is Vector4) && !player.IsAdmin) { SendReply(player, "Vehicles are for the build islands."); return; }
            string prefab = VehiclePrefab(name);
            if (prefab == null) { SendReply(player, "No such vehicle. /spawn list shows them all."); return; }
            if (SpawnedVehicles().Count(v => v.OwnerID == player.userID) >= MaxVehicles) { SendReply(player, "You have " + MaxVehicles + " vehicles already. /spawn clear removes them."); return; }
            var ray = player.eyes.HeadRay();
            RaycastHit hit;
            var pos = Physics.Raycast(ray, out hit, 60f, Rust.Layers.Mask.Terrain | Rust.Layers.Mask.World | Rust.Layers.Mask.Construction | Rust.Layers.Mask.Water) ? hit.point : ray.GetPoint(12f);
            if (Vector3.Distance(pos, player.transform.position) < 5f) pos = player.transform.position + Quaternion.Euler(0f, player.eyes.rotation.eulerAngles.y, 0f) * Vector3.forward * 5f;       // not on his own head
            if (plot is Vector4)
            {
                var p = (Vector4)plot;
                if (Mathf.Abs(pos.x - p.x) > IslandReach || Mathf.Abs(pos.z - p.z) > IslandReach) { SendReply(player, "Too far from your island."); return; }
            }
            var made = MakeVehicle(prefab, pos + Vector3.up, Quaternion.Euler(0f, player.eyes.rotation.eulerAngles.y + 90f, 0f), player.userID);
            if (made == null) { SendReply(player, "The game cannot spawn this one."); return; }
            timer.Once(0.5f, () => ReadyVehicle(made));
        }

        // "spawn minicopter" and the vehicles of the F1 list, before the server refuses them; real admins use the game's own command
        private object OnClientCommand(Network.Connection connection, string command)
        {
            if (command == null || command.IndexOf("spawn", System.StringComparison.OrdinalIgnoreCase) < 0) return null;
            string name = SpawnName(new ConsoleSystem.Arg(ConsoleSystem.Option.Server.FromConnection(connection), command), command);
            if (name == null) return null;
            var player = connection.player as BasePlayer;
            if (player == null || player.IsAdmin || player.IsDead() || !(Lobby?.Call("BuildPlot", player) is Vector4)) return null;
            SpawnVehicle(player, name);
            return true;
        }

        private static string SpawnName(ConsoleSystem.Arg arg, string command) =>
            arg.cmd?.FullName == "entity.spawn" || command.TrimStart().StartsWith("spawn ", System.StringComparison.OrdinalIgnoreCase) ? arg.GetString(0) : null;

        // RCON: every vehicle of the list spawns, with fuel if it needs any, and nothing else gets through
        [ConsoleCommand("vehicle.test")]
        private void CcVehicleTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            foreach (var bad in new[] { "patrolhelicopter", "bradleyapc", "ch47scientists.entity", "codelock", "locomotive.entity", "assets/prefabs/npc/patrol helicopter/patrolhelicopter.prefab", "" })
                if (VehiclePrefab(bad) != null) problems.Add(bad + " would spawn");
            foreach (var good in new[] { "minicopter", "minicopter.entity", "assets/content/vehicles/minicopter/minicopter.entity.prefab", "car_3mod_05", "4module_car_spawned.entity" })
                if (VehiclePrefab(good) == null) problems.Add(good + " not found");
            foreach (var line in new[] { "spawn minicopter", "entity.spawn \"minicopter.entity\" \"(1.0, 2.0, 3.0)\" \"(0.0, 0.0, 1.0)\"", "entity.spawn minicopter" })
                if (VehiclePrefab(SpawnName(new ConsoleSystem.Arg(ConsoleSystem.Option.Server, line), line)) == null) problems.Add("console: " + line);
            foreach (var line in new[] { "entity.spawnitem rock", "inventory.giveid 1" })
                if (SpawnName(new ConsoleSystem.Arg(ConsoleSystem.Option.Server, line), line) != null) problems.Add("console lets through: " + line);
            var made = new List<BaseVehicle>();
            for (int i = 0; i < Vehicles.Length; i++)
            {
                string prefab = VehiclePrefab(Vehicles[i][0]);
                var v = prefab == null ? null : MakeVehicle(prefab, new Vector3(i * 40f - 500f, 700f, -460f), Quaternion.identity, 990);
                if (v == null) problems.Add(Vehicles[i][0] + " does not spawn"); else made.Add(v);
            }
            int listed = SpawnedVehicles().Count(v => v.OwnerID == 990);
            if (listed != made.Count) problems.Add("cleaning finds " + listed + " of " + made.Count);
            timer.Once(0.5f, () =>
            {
                foreach (var v in made) ReadyVehicle(v);
                foreach (var v in made)
                {
                    if (v == null || v.IsDestroyed) { problems.Add("one is gone at once"); continue; }
                    var fuel = v.GetFuelSystem();
                    if (fuel != null && !v.ShortPrefabName.StartsWith("pedal") && !fuel.HasFuel(true)) problems.Add(v.ShortPrefabName + " has no fuel");
                    v.Kill();
                }
                Puts("vehicle.test: " + (problems.Count == 0 ? "PASS, " + made.Count + " vehicles" : "FAIL " + string.Join("; ", problems)));
            });
        }

        // ---------- vehicle speed ----------

        private const float MinSpeed = 0.1f;
        private const float MaxSpeed = 10f;
        private readonly Dictionary<ulong, float> _speed = new Dictionary<ulong, float>();

        [ChatCommand("speed")]
        private void CmdSpeed(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            ulong id = player.userID;
            float value;
            if (args.Length == 0)
            {
                SendReply(player, string.Format("Vehicle speed: {0:0.##}x. Usage: /speed [0.1-10], /speed 1 = normal", SpeedOf(id)));
                return;
            }
            if (args.Length != 1 || !float.TryParse(args[0].Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)
                || value < MinSpeed || value > MaxSpeed)
            {
                SendReply(player, "Usage: /speed [0.1-10], e.g. /speed 2.5 (1 = normal)");
                return;
            }
            if (Mathf.Approximately(value, 1f)) _speed.Remove(id);
            else _speed[id] = value;
            var vehicle = player.GetMountedVehicle();
            if (vehicle != null) AttachSpeed(player, vehicle);
            SendReply(player, string.Format("Vehicle speed {0:0.##}x{1}", value, vehicle != null ? "" : " (applies the next time you mount)"));
        }

        private float SpeedOf(ulong id)
        {
            float value;
            return _speed.TryGetValue(id, out value) ? value : 1f;
        }

        private void OnEntityMounted(BaseMountable mountable, BasePlayer player)
        {
            if (player == null || !_speed.ContainsKey(player.userID) || !HasBuffs(player)) return;
            // the mount hook fires before the seat is fully set up, so look up the vehicle on the next tick
            NextTick(() =>
            {
                var vehicle = player != null ? player.GetMountedVehicle() : null;
                if (vehicle != null) AttachSpeed(player, vehicle);
            });
        }

        private static void AttachSpeed(BasePlayer player, BaseVehicle vehicle)
        {
            // no ?? here: Unity's destroyed-object null does not work with it
            var boost = vehicle.GetComponent<VehicleSpeedBoost>();
            if (boost == null) boost = vehicle.gameObject.AddComponent<VehicleSpeedBoost>();
            boost.Init(player, vehicle);
        }

        // Works for any vehicle without touching type-specific fields: each physics step the vehicle moves by its own
        // physics as usual, then gets pushed (mult - 1) times that step further (or pulled back for mult < 1).
        // Engine, steering and speed limits stay untouched, so the vehicle feels the same, it just covers more ground.
        private class VehicleSpeedBoost : MonoBehaviour
        {
            private const float MaxStep = 5f;   // a bigger jump in one step is a teleport, not driving
            private const float Skin = 0.15f;   // gap kept to walls so the push never ends inside them

            private BasePlayer _driver;
            private BaseVehicle _vehicle;
            private Rigidbody _body;
            private Vector3 _last;

            public void Init(BasePlayer driver, BaseVehicle vehicle)
            {
                _driver = driver;
                _vehicle = vehicle;
                _body = vehicle.GetComponent<Rigidbody>();
                _last = vehicle.transform.position;
            }

            private void FixedUpdate()
            {
                var plugin = _instance;
                if (plugin == null || _vehicle == null || _vehicle.IsDestroyed || _driver == null || !_driver.IsConnected
                    || _driver.GetMountedVehicle() != _vehicle || !plugin.HasBuffs(_driver))
                {
                    Destroy(this);
                    return;
                }
                float mult = plugin.SpeedOf(_driver.userID);
                if (Mathf.Approximately(mult, 1f))
                {
                    Destroy(this);
                    return;
                }

                Vector3 position = _vehicle.transform.position;
                Vector3 step = position - _last;
                float length = step.magnitude;
                if (length > 0.001f && length < MaxStep)
                {
                    Vector3 extra = step * (mult - 1f);
                    float distance = extra.magnitude;
                    Vector3 direction = extra / distance;
                    RaycastHit hit;
                    // forward pushes stop short of anything solid instead of tunnelling through it
                    if (mult > 1f && _body != null && _body.SweepTest(direction, out hit, distance + Skin, QueryTriggerInteraction.Ignore))
                        distance = Mathf.Max(0f, hit.distance - Skin);
                    position += direction * distance;
                    if (_body != null && !_body.isKinematic) _body.position = position;
                    else _vehicle.transform.position = position;
                }
                _last = position;
            }
        }

        // ---------- teleport to map marker ----------

        private void OnMapMarkerAdded(BasePlayer player, ProtoBuf.MapNote note)
        {
            if (note == null || !HasBuffs(player)) return;
            Vector3 target = FindTopPosition(note.worldPosition);
            // teleport on the next tick, outside the marker RPC
            NextTick(() =>
            {
                if (player == null || !player.IsConnected) return;
                player.EnsureDismounted();
                player.SetParent(null, true, true);
                player.Teleport(target);
                player.SendNetworkUpdateImmediate();
                SendReply(player, string.Format("Teleported to {0:0} / {1:0} / {2:0}", target.x, target.y, target.z));
            });
        }

        // Highest solid point at x/z (terrain, rocks, monuments, buildings), never below the water surface.
        private Vector3 FindTopPosition(Vector3 marker)
        {
            var start = new Vector3(marker.x, RaycastStartHeight, marker.z);
            float top = TerrainMeta.HeightMap.GetHeight(start);
            RaycastHit hit;
            if (Physics.Raycast(start, Vector3.down, out hit, RaycastStartHeight + 500f, _groundMask, QueryTriggerInteraction.Ignore))
                top = hit.point.y;
            top = Mathf.Max(top, TerrainMeta.WaterMap.GetHeight(start));
            return new Vector3(marker.x, top + MarkerTeleportHeightOffset, marker.z);
        }

        // ---------- god mode ----------

        private object OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            var player = entity as BasePlayer;
            if (player == null) return null;
            ulong id = player.userID;
            return _godPlayers.Contains(id) ? (object)true : null;
        }

        // ---------- crafting perks ----------

        // craft without the resources in the inventory
        private object CanCraft(ItemCrafter itemCrafter, ItemBlueprint bp, int amount, bool free)
        {
            return HasBuffs(PlayerOf(itemCrafter)) ? (object)true : null;
        }

        // craft without blueprint or workbench
        private object CanCraft(PlayerBlueprints playerBlueprints, ItemDefinition itemDefinition, int skinItemId)
        {
            return HasBuffs(PlayerOf(playerBlueprints)) ? (object)true : null;
        }

        // do not take the ingredients
        private object OnIngredientsCollect(ItemCrafter itemCrafter, ItemBlueprint blueprint, ItemCraftTask task, int amount, BasePlayer player)
        {
            return HasBuffs(player) ? (object)true : null;
        }

        // instant craft: an end time in the past finishes the task on the next crafter update
        private void OnItemCraft(ItemCraftTask task, BasePlayer player, Item fromTempBlueprint)
        {
            if (HasBuffs(player)) task.endTime = 1f;
        }

        // ---------- infinite ammo ----------

        // the magazine itself stays full: no spare ammo is put into the inventory

        // ---------- rambo: every shot is a rocket ----------

        // rocket type -> its ammo item; the rocket prefab is read from the item, so it always matches the game
        private static readonly Dictionary<string, string> RocketAmmo = new Dictionary<string, string>
        {
            { "real", "ammo.rocket.basic" },
            { "hv", "ammo.rocket.hv" },
            { "pyro", "ammo.rocket.fire" },
            { "he", "grenade.f1" },
            { "smoke", "grenade.smoke" },
            { "40mm", "ammo.grenadelauncher.he" },
            { "c4", "explosive.timed" }
        };
        private const float GrenadeSpeed = 25f;   // thrown grenades fly like a hard throw, rockets keep their own speed
        private readonly Dictionary<ulong, string> _rambo = new Dictionary<ulong, string>();   // "c4 1234" = RF C4 on that frequency
        private const int WarnC4 = 100;           // a chat warning every that many live C4, no limit: RF C4 waits for ages and all of it goes off at once
        private readonly List<TimedExplosive> _c4 = new List<TimedExplosive>();

        // The gun's own bullet is simulated by the client and cannot be removed, so a rocket flies along with it.
        [ChatCommand("rambo")]
        private void CmdRambo(BasePlayer player, string command, string[] args)
        {
            if (!IsAllowed(player)) return;
            ulong id = player.userID;
            string type = args.Length > 0 ? args[0].ToLowerInvariant() : null;
            if (type == "off" || (type == null && _rambo.ContainsKey(id)))
            {
                _rambo.Remove(id);
                SendReply(player, "Rambo OFF.");
                return;
            }
            if (type == null) type = "real";
            int freq = 0;
            if (type == "c4" && args.Length == 2 && (!int.TryParse(args[1], out freq) || freq < 1 || freq > 9999 || RFManager.IsReserved(freq)))
            {
                SendReply(player, "Usage: /rambo c4 [frequency 1-9999, without the game's reserved " + RFManager.reserveRangeMin + "-" + RFManager.reserveRangeMax + "]");
                return;
            }
            if (args.Length > (type == "c4" ? 2 : 1) || RocketPrefab(type) == null)
            {
                SendReply(player, "Usage: /rambo [real|hv|pyro|he|smoke|40mm|c4 [frequency]|off] (no word = on/off)");
                return;
            }
            _rambo[id] = freq > 0 ? type + " " + freq : type;
            var item = player.GetActiveItem();
            var weapon = item != null ? item.GetHeldEntity() as BaseProjectile : null;
            RefillMagazine(weapon);
            if (type == "c4")
            {
                SendReply(player, "Rambo C4: every shot puts " + (freq > 0 ? "an RF C4 on frequency " + freq + " where it lands. Like a thrown one it needs a few seconds to arm, then it waits for the signal" : "a C4 where it lands") + ". Infinite ammo, off: /rambo off");
                return;
            }
            SendReply(player, "Rambo " + type.ToUpperInvariant() + ": every shot is a rocket or grenade, infinite ammo. Switch: /rambo real|hv|pyro|he|smoke|40mm|c4, off: /rambo off");
        }

        private static string RocketPrefab(string type)
        {
            string shortname;
            if (type == null || !RocketAmmo.TryGetValue(type, out shortname)) return null;
            var def = ItemManager.FindItemDefinition(shortname);
            var mod = def != null ? def.GetComponent<ItemModProjectile>() : null;
            if (mod != null && mod.projectileObject != null) return mod.projectileObject.resourcePath;
            // thrown grenades: the entity the grenade item throws
            var held = def != null ? def.GetComponent<ItemModEntity>() : null;
            var thrown = held != null && held.entityPrefab != null && held.entityPrefab.Get() != null ? held.entityPrefab.Get().GetComponent<ThrownWeapon>() : null;
            return thrown != null && thrown.prefabToThrow != null ? thrown.prefabToThrow.resourcePath : null;
        }

        private bool InfiniteAmmo(BasePlayer player)
        {
            if (player == null) return false;
            ulong id = player.userID;
            return HasBuffs(player) || _rambo.ContainsKey(id);
        }

        private void OnWeaponFired(BaseProjectile projectile, BasePlayer player, ItemModProjectile mod, ProtoBuf.ProjectileShoot projectiles)
        {
            if (!InfiniteAmmo(player)) return;
            RefillMagazine(projectile);
            string type;
            ulong id = player.userID;
            if (!_rambo.TryGetValue(id, out type)) return;
            if (type.StartsWith("c4"))
            {
                int freq = type.Length > 3 ? int.Parse(type.Substring(3)) : 0;
                if (projectiles?.projectiles == null || projectiles.projectiles.Count == 0) { ShootC4(player, player.eyes.HeadForward() * 300f, mod, freq); return; }
                // buckshot: one C4 per pellet, each along its own spread
                foreach (var p in projectiles.projectiles) ShootC4(player, p.startVel.sqrMagnitude > 0.01f ? p.startVel : player.eyes.HeadForward() * 300f, mod, freq);
                return;
            }
            string prefab = RocketPrefab(type);
            // one rocket per bullet, so buckshot fires a rocket per pellet, each along its own spread
            if (projectiles == null || projectiles.projectiles == null || projectiles.projectiles.Count == 0) { FireRocket(player, prefab, player.eyes.HeadForward()); return; }
            foreach (var shot in projectiles.projectiles)
                FireRocket(player, prefab, shot.startVel.sqrMagnitude > 0.01f ? shot.startVel.normalized : player.eyes.HeadForward());
        }

        private void OnRocketLaunched(BasePlayer player, BaseEntity entity)
        {
            if (!InfiniteAmmo(player)) return;
            var item = player.GetActiveItem();
            var weapon = item != null ? item.GetHeldEntity() as BaseProjectile : null;
            RefillMagazine(weapon);
        }

        // C4, satchels, grenades: the stack never runs out (the item stays in hand) and the server cooldown is cleared,
        // so the next throw is ready as soon as the client's own throw animation ends
        private void OnExplosiveThrown(BasePlayer player, BaseEntity entity, ThrownWeapon weapon)
        {
            ulong id = player != null ? (ulong)player.userID : 0UL;
            if (weapon == null || !_rambo.ContainsKey(id)) return;
            var item = weapon.GetOwnerItem();
            if (item != null) { item.amount++; item.MarkDirty(); } // the game takes 1 right after this hook
            NextTick(() => { if (weapon != null && !weapon.IsDestroyed) weapon.ResetAttackCooldown(); });
        }

        // spawned like the launcher does it: creator set, speed from the rocket itself (HV flies faster)
        private static void FireRocket(BasePlayer player, string prefab, Vector3 direction)
        {
            if (prefab == null || player == null || player.IsDead()) return;
            Vector3 start = player.eyes.position + direction * 1.5f;
            var rocket = GameManager.server.CreateEntity(prefab, start, Quaternion.LookRotation(direction), true);
            if (rocket == null) return;
            rocket.creatorEntity = player;
            var explosive = rocket as TimedExplosive;
            if (explosive != null) explosive.SetCreator(player);
            var flight = rocket.GetComponent<ServerProjectile>();
            if (flight != null) flight.InitializeVelocity(direction * flight.speed);
            else rocket.SetVelocity(direction * GrenadeSpeed);
            rocket.Spawn();
        }

        // follows the bullet's flight (with its drop) and puts a C4 where it lands; freq > 0 = RF C4
        private TimedExplosive ShootC4(BasePlayer player, Vector3 velocity, ItemModProjectile mod, int freq)
        {
            if (player.IsDead()) return null;
            var bullet = mod?.projectileObject?.Get()?.GetComponent<Projectile>();
            var gravity = bullet != null ? Physics.gravity * bullet.gravityModifier : Vector3.zero;
            const float step = 0.1f;
            var from = player.eyes.position;
            var hit = new RaycastHit();
            bool landed = false;
            for (float t = 0f; t < 8f && !landed; t += step)      // 8 s: a bullet's life in the game
            {
                var move = (velocity + gravity * (step / 2f)) * step;
                landed = Physics.Raycast(from, move, out hit, move.magnitude, _entityMask | Rust.Layers.Mask.Tree | Rust.Layers.Mask.Player_Server, QueryTriggerInteraction.Ignore);
                from += move;
                velocity = (velocity + gravity * step) * (1f - (bullet != null ? bullet.drag : 0f) * step);
            }
            if (!landed) return null;
            _c4.RemoveAll(x => x == null || x.IsDestroyed);
            var c4 = GameManager.server.CreateEntity(RocketPrefab("c4"), hit.point, Quaternion.LookRotation(hit.normal)) as TimedExplosive;
            if (c4 == null) return null;
            c4.SetCreatorEntity(player);
            c4.SetCreator(player);
            c4.OwnerID = player.userID;
            if (freq > 0) (c4 as RFTimedExplosive)?.SetFrequency(freq);     // before Spawn: that starts either the countdown or the arming
            c4.Spawn();
            _c4.Add(c4);
            int live = _c4.Count(x => x.creatorEntity == player);
            if (live % WarnC4 == 0) SendReply(player, "<color=#ff8040>Warning: " + live + " of your C4 are live.</color> The server can lag when they go off together.");
            var target = hit.GetEntity();
            if (target == null) c4.SetMotionEnabled(false);                 // ground and rocks have no entity to stick to
            else if (!(target is BasePlayer) && c4.CanStickTo(target)) c4.DoStick(hit.point, hit.normal, target, hit.collider);
            return c4;                                                      // from a player it drops down, as a thrown one does
        }

        // RCON: /rambo c4 through the real shot hook: a normal and an RF one on a wall each, a third one on the ground
        [ConsoleCommand("rambo.test")]
        private void CcRamboTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            const ulong id = 990;
            const int freq = 987651;        // no player can pick it with /rambo
            var problems = new List<string>();
            var at = new Vector3(0f, 780f, -1500f);
            var made = new List<BaseEntity>();
            System.Func<string, Vector3, BaseEntity> put = (path, p) =>
            {
                var e = GameManager.server.CreateEntity(path, p);
                e.enableSaving = false;
                if (e is StabilityEntity) ((StabilityEntity)e).grounded = true;
                e.Spawn();
                made.Add(e);
                return e;
            };
            var bot = (BasePlayer)put("assets/prefabs/player/player.prefab", at + new Vector3(-8f, 0f, 0f));
            bot.userID = id;
            bot.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);        // the Lobby lets nobody else break things outside a room
            var walls = new List<BuildingBlock>();
            for (int i = 0; i < 2; i++)
            {
                var floor = (BuildingBlock)put(FoundationPrefab, at + Vector3.forward * 40f * i);
                floor.AttachToBuilding(BuildingManager.server.NewBuildingID());
                var wall = (BuildingBlock)put(WallPrefab, at + Vector3.forward * 40f * i + Vector3.left * 1.5f);
                wall.AttachToBuilding(floor);
                wall.ChangeGradeAndSkin(BuildingGrade.Enum.TopTier, 0, false, true);
                wall.SetHealthToMax();
                walls.Add(wall);
            }
            Physics.SyncTransforms();
            var mod = ItemManager.FindItemDefinition("ammo.rifle").GetComponent<ItemModProjectile>();
            System.Func<string, Vector3, Vector3, TimedExplosive> shoot = (type, stand, aim) =>
            {
                bot.transform.position = stand;
                _rambo[id] = type;
                int before = _c4.Count(x => x != null && !x.IsDestroyed);
                var pellet = new ProtoBuf.ProjectileShoot.Projectile { startVel = (aim - bot.eyes.position).normalized * 375f };
                OnWeaponFired(null, bot, mod, new ProtoBuf.ProjectileShoot { projectiles = new List<ProtoBuf.ProjectileShoot.Projectile> { pellet } });
                var bombs = _c4.Where(x => x != null && !x.IsDestroyed && x.creatorEntity == bot).ToList();
                if (_c4.Count(x => x != null && !x.IsDestroyed) != before + 1) { problems.Add(type + " from " + stand + ": no C4, or more than one"); return null; }
                var bomb = bombs.Last();
                bomb.enableSaving = false;
                made.Add(bomb);
                return bomb;
            };
            System.Action finish = () =>
            {
                _rambo.Remove(id);
                foreach (var e in made) if (e != null && !e.IsDestroyed) e.Kill();
                Puts("rambo.test: " + (problems.Count == 0 ? "PASS, C4 and RF C4 stick, explode and credit the shooter" : "FAIL " + string.Join("; ", problems)));
            };
            var side = new Vector3(-8f, 0f, 0f);
            var normal = shoot("c4", walls[0].transform.position + side, walls[0].transform.position + Vector3.up * 1.5f);
            var rf = shoot("c4 " + freq, walls[1].transform.position + side, walls[1].transform.position + Vector3.up * 1.5f) as RFTimedExplosive;
            var land = at + Vector3.left * 60f;
            land.y = TerrainMeta.HeightMap.GetHeight(land);
            var ground = shoot("c4", land + Vector3.up * 20f, land);
            if (normal == null || rf == null || ground == null) { finish(); return; }
            // buckshot: every pellet its own C4, spread over the wall
            bot.transform.position = walls[1].transform.position + side;
            var shells = new List<ProtoBuf.ProjectileShoot.Projectile>();
            for (int i = -2; i <= 2; i++) shells.Add(new ProtoBuf.ProjectileShoot.Projectile { startVel = (walls[1].transform.position + new Vector3(0f, 1.5f, i * 0.5f) - bot.eyes.position).normalized * 225f });
            var had = _c4.ToList();
            OnWeaponFired(null, bot, ItemManager.FindItemDefinition("ammo.shotgun").GetComponent<ItemModProjectile>(), new ProtoBuf.ProjectileShoot { projectiles = shells });
            var spread = _c4.Except(had).ToList();
            if (spread.Count != 5 || spread.Any(x => spread.Any(y => y != x && Vector3.Distance(x.transform.position, y.transform.position) < 0.3f))) problems.Add("buckshot: " + spread.Count + " C4 for 5 pellets, or not spread");
            foreach (var x in spread) x.Kill();
            if (normal.GetParentEntity() != walls[0] || rf.GetParentEntity() != walls[1]) problems.Add("not stuck to the wall");
            if (!normal.IsInvoking(normal.Explode) || rf.IsInvoking(rf.Explode)) problems.Add("the countdown is wrong");
            var lies = ground.transform.position;
            float full = walls[0].health;
            normal.SetFuse(1f);
            rf.SetFuse(1f);         // RF: the time until it is armed
            timer.Once(3f, () =>
            {
                if (!normal.IsDestroyed) problems.Add("the C4 did not explode");
                if (walls[0].health >= full || walls[0].lastAttacker != bot) problems.Add("wall 1: " + walls[0].health + " of " + full + ", attacker " + walls[0].lastAttacker);
                if (rf.IsDestroyed || !rf.IsArmed()) problems.Add("the RF C4 is gone or not armed");
                if (ground.IsDestroyed || ground.transform.position != lies) problems.Add("the C4 on the ground moved");
                RFManager.AddBroadcaster(freq, rf);
                RFManager.RemoveBroadcaster(freq, rf);
                timer.Once(1.5f, () =>
                {
                    if (!rf.IsDestroyed) problems.Add("the RF C4 ignored its frequency");
                    if (walls[1].health >= full || walls[1].lastAttacker != bot) problems.Add("wall 2: " + walls[1].health + " of " + full + ", attacker " + walls[1].lastAttacker);
                    finish();
                });
            });
        }

        private void OnActiveItemChanged(BasePlayer player, Item oldItem, Item newItem)
        {
            GradeBar(player, newItem);
            if (newItem == null || !InfiniteAmmo(player)) return;
            RefillMagazine(newItem.GetHeldEntity() as BaseProjectile);
        }

        private static void RefillMagazine(BaseProjectile weapon)
        {
            if (weapon == null || weapon.primaryMagazine == null) return;
            weapon.primaryMagazine.contents = weapon.primaryMagazine.capacity;
            weapon.SendNetworkUpdateImmediate();
        }

        // ---------- hammer + reload removes what you look at ----------

        // what hammer + R would remove
        private BaseEntity Aimed(Ray ray)
        {
            RaycastHit hit;
            if (!Physics.Raycast(ray, out hit, HammerRemoveRange, _entityMask, QueryTriggerInteraction.Ignore)) return null;
            var entity = hit.GetEntity();
            if (entity == null || entity.IsDestroyed || entity is BasePlayer) return null;
            // a seat, tank or module means its vehicle; what somebody built on a boat means itself
            for (var parent = entity.GetParentEntity(); parent != null && !(entity is DecayEntity && entity.OwnerID != 0); parent = parent.GetParentEntity())
                if (parent is BaseVehicle) entity = parent;
            if ((_removeMask & 1 << hit.collider.gameObject.layer) != 0 || entity.OwnerID != 0) return entity;
            // the map's own things stay
            return entity is BaseVehicle || entity is DroppedItem || entity is DroppedItemContainer || entity is BaseCorpse || entity is DebrisEntity || entity is HelicopterDebris ? entity : null;
        }

        // RCON: hammer + R finds everything a player can put down, and leaves the map alone
        [ConsoleCommand("remove.test")]
        private void CcRemoveTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            var at = new Vector3(0f, 740f, -1100f);
            var made = new List<BaseEntity>();
            System.Func<string, ulong, BaseEntity> put = (path, owner) =>
            {
                var e = GameManager.server.CreateEntity(path, at + Vector3.right * made.Count * 25f);
                if (e == null) { problems.Add("no " + path); return null; }
                e.OwnerID = owner;
                e.enableSaving = false;
                e.Spawn();
                made.Add(e);
                return e;
            };
            System.Func<string, string> item = n => ItemManager.FindItemDefinition(n).GetComponent<ItemModDeployable>().entityPrefab.resourcePath;
            foreach (var n in new[] { "box.wooden.large", "autoturret", "furnace", "small.oil.refinery", "spikes.floor", "electric.battery.rechargable.small", "water.catcher.large" }) put(item(n), 990);
            foreach (var v in new[] { "mini", "car", "motorbike", "tugboat", "scrapheli", "catapult" }) put(VehiclePrefab(v), 0);
            put("assets/prefabs/misc/item drop/item_drop_backpack.prefab", 0);
            put("assets/prefabs/player/player_corpse.prefab", 0);
            var drop = ItemManager.CreateByName("rifle.ak", 1).Drop(at + Vector3.right * made.Count * 25f, Vector3.zero);
            made.Add(drop);
            var fixedBox = put(item("small.oil.refinery"), 0);
            timer.Once(0.2f, () =>
            {
                Physics.SyncTransforms();
                foreach (var e in made)
                {
                    if (e == null || e.IsDestroyed) { problems.Add("one is gone at once"); continue; }
                    // from above onto each of its solid colliders, as somebody who aims at it
                    bool found = false;
                    foreach (var col in e.GetComponentsInChildren<Collider>())
                    {
                        if (col.isTrigger || !col.enabled) continue;
                        var from = col.bounds.center + Vector3.up * 12f;
                        if (Aimed(new Ray(from, Vector3.down)) == e) { found = true; break; }
                    }
                    if (found == (e == fixedBox)) problems.Add(e.ShortPrefabName + (found ? " of the map would be removed" : " is not found"));
                }
                foreach (var e in made) if (e != null && !e.IsDestroyed) e.Kill();
                Puts("remove.test: " + (problems.Count == 0 ? "PASS, " + made.Count + " things" : "FAIL " + string.Join("; ", problems)));
            });
        }

        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (input == null) return;
            bool down = input.WasJustPressed(BUTTON.FIRE_SECONDARY);
            if (down || input.IsDown(BUTTON.FIRE_PRIMARY))
            {
                // not while the hammer does something else: picking a pattern, kept foundations, the named ones of /easybox and /easylocker
                BuildState mine;
                var held = _build.TryGetValue(player.userID, out mine) && mine.GradeHammer && mine.Pick == null && !_keep.ContainsKey(player.userID) && HasBuffs(player) ? player.GetActiveItem() : null;
                if (held != null && held.info.shortname == "hammer" && string.IsNullOrEmpty(held.name))
                {
                    if (down) GradeClick(player, -1);
                    else Paint(player, mine, input.WasJustPressed(BUTTON.FIRE_PRIMARY));
                    return;
                }
            }
            if (BuildKeys != null) return;      // there every player has his own keys, it calls the methods below
            if (input.IsDown(BUTTON.DUCK) && input.WasJustPressed(BUTTON.USE)) KeyHoneycomb(player);
            else if (input.WasJustPressed(BUTTON.FIRE_THIRD)) KeyMenu(player, true);
            else if (input.WasJustPressed(BUTTON.RELOAD)) KeyRemove(player);
        }

        // ---------- what a key does (called by BuildKeys) ----------

        private bool Hammers(BasePlayer player) => HasBuffs(player) && player.GetActiveItem()?.info.shortname == "hammer";

        // on a foundation or floor: walls on all its edges and a floor on top (a honeycomb cell)
        private void KeyHoneycomb(BasePlayer player) { if (Hammers(player)) Honeycomb(player); }

        // The build menu, again = closed. plain = middle mouse alone: only with hammer or building plan in hand, on a build island always,
        // elsewhere if that is switched on.
        private void KeyMenu(BasePlayer player, bool plain)
        {
            if (!HasBuffs(player)) return;
            bool island = Lobby?.Call("InBuildRoom", player) is true;
            if (plain && (!BuildsWith(player.GetActiveItem()) || !StateOf(player).MiddleMenu && !island)) return;
            if ((island || !plain) && UiKit.PageOf(player) != null) UiKit.Close(player);
            else if (UiKit.PageOf(player) == ToolsPage) CloseMenu(player);
            else ShowMenu(player);
        }

        private bool KeyGrade(BasePlayer player, int step) => ChangeGradeOf(player, s => StepGrade(s, step));

        private bool KeySkin(BasePlayer player) => ChangeGradeOf(player, StepSkin);

        private void KeyRemove(BasePlayer player)
        {
            if (!Hammers(player)) return;
            var entity = Aimed(player.eyes.HeadRay());
            if (entity == null) return;
            if (BaseManager?.Call("HiddenFor", player, entity) is true) { SendReply(player, "A part hidden by /showtc is in the way. Show everything first: hit the tool cupboard again, or /showtc."); return; }

            string name = entity.ShortPrefabName;
            // collect the symmetric twins before the original is gone
            var twins = entity is BuildingBlock ? SymmetricTwins((BuildingBlock)entity, StateOf(player)).Cast<BaseEntity>().ToList() : DeployableTwins(entity, StateOf(player));
            (entity as DroppedItemContainer)?.inventory?.Clear();        // a bag would drop its content
            entity.Kill(entity is BaseVehicle ? BaseNetworkable.DestroyMode.None : BaseNetworkable.DestroyMode.Gib);
            foreach (var twin in twins) if (!twin.IsDestroyed) twin.Kill(BaseNetworkable.DestroyMode.Gib);
            SendReply(player, "Removed: " + name + (twins.Count > 0 ? " (+" + twins.Count + " symmetric)" : ""));
        }

        // ---------- hammer + Ctrl+E: honeycomb cell ----------

        private const string WallPrefab = "assets/prefabs/building core/wall/wall.prefab";
        private static readonly Dictionary<string, string> FloorAbove = new Dictionary<string, string>
        {
            { "foundation", "assets/prefabs/building core/floor/floor.prefab" },
            { "floor", "assets/prefabs/building core/floor/floor.prefab" },
            { "foundation.triangle", "assets/prefabs/building core/floor.triangle/floor.triangle.prefab" },
            { "floor.triangle", "assets/prefabs/building core/floor.triangle/floor.triangle.prefab" },
        };

        private void Honeycomb(BasePlayer player)
        {
            RaycastHit hit;
            if (!Physics.Raycast(player.eyes.HeadRay(), out hit, HammerRemoveRange, _removeMask, QueryTriggerInteraction.Ignore)) return;
            var block = hit.GetEntity() as BuildingBlock;
            string floorPrefab;
            if (block == null || !FloorAbove.TryGetValue(block.ShortPrefabName, out floorPrefab))
            {
                SendReply(player, "Ctrl+E: look at a foundation or a floor.");
                return;
            }
            int roofs, twins;
            int walls = HoneycombAll(block, floorPrefab, player.userID, StateOf(player), out roofs, out twins);
            SendReply(player, "Honeycomb: placed " + walls + (walls == 1 ? " wall" : " walls") + (roofs == 0 ? "" : roofs == 1 ? " and a ceiling" : " and " + roofs + " ceilings") + (twins > 0 ? " (with " + twins + " symmetric)." : "."));
        }

        // the cell and, with symmetry on, its twins: each one is filled up for itself
        private int HoneycombAll(BuildingBlock block, string floorPrefab, ulong ownerId, BuildState state, out int roofs, out int twins)
        {
            var cells = SymmetricTwins(block, state);
            twins = cells.Count;
            cells.Insert(0, block);
            int walls = roofs = 0;
            foreach (var cell in cells)
            {
                bool roof;
                walls += HoneycombAt(cell, floorPrefab, ownerId, out roof);
                if (roof) roofs++;
            }
            return walls;
        }

        private static int HoneycombAt(BuildingBlock block, string floorPrefab, ulong ownerId, out bool roof)
        {
            uint colour = ColourOf(block);
            int walls = 0;
            foreach (var spot in WallSpots(block))
                if (!BlockNear(spot.Key, 0.6f, "wall") && Place(WallPrefab, spot.Key, spot.Value, block, ownerId, colour) != null) walls++;
            var top = block.transform.position + block.transform.up * 3f;
            roof = !FloorOver(block) && Place(floorPrefab, top, block.transform.rotation, block, ownerId, colour) != null;
            return walls;
        }

        // where the game would put a wall on each edge: the block's wall sockets matched with the wall's own socket
        private static List<KeyValuePair<Vector3, Quaternion>> WallSpots(BuildingBlock block)
        {
            var spots = new List<KeyValuePair<Vector3, Quaternion>>();
            var def = PrefabAttribute.server.Find<Construction>(block.prefabID);
            var wallDef = PrefabAttribute.server.Find<Construction>(StringPool.Get(WallPrefab));
            if (def == null || wallDef == null) return spots;
            var male = wallDef.allSockets.FirstOrDefault(x => x.male && x.socketName.Contains("wall-male"));
            if (male == null) return spots;
            foreach (var female in def.allSockets)
            {
                // triangles spell it with an en dash: "wall–female"
                if (!female.female || !female.socketName.Replace('\u2013', '-').Contains("wall-female")) continue;
                var rot = block.transform.rotation * female.rotation * Quaternion.Inverse(male.rotation);
                var pos = block.transform.position + block.transform.rotation * female.position - rot * male.position;
                // the sockets do not agree on a facing: a wall's hard side is its right (forward runs along it) and goes outside
                if (Vector3.Dot(rot * Vector3.right, pos - Middle(block)) < 0f)
                {
                    rot = Quaternion.AngleAxis(180f, Vector3.up) * rot;
                    pos = block.transform.position + block.transform.rotation * female.position - rot * male.position;
                }
                spots.Add(new KeyValuePair<Vector3, Quaternion>(pos, rot));
            }
            return spots;
        }

        // middle of the footprint; triangles have their pivot in the middle of one edge, which the neighbour shares
        private static Vector3 Middle(BaseEntity e) => e.transform.position + (e.ShortPrefabName.Contains("triangle") ? e.transform.forward * 0.866f : Vector3.zero);

        private static bool FloorOver(BuildingBlock block)
        {
            var at = Middle(block) + block.transform.up * 3f;
            var found = new List<BuildingBlock>();
            Vis.Entities(at, 0.6f, found, LayerMask.GetMask("Construction"));
            return found.Any(b => b != null && !b.IsDestroyed && b.ShortPrefabName.StartsWith("floor") && Vector3.Distance(Middle(b), at) < 0.6f);
        }

        private static bool BlockNear(Vector3 at, float radius, string kind)
        {
            var found = new List<BuildingBlock>();
            Vis.Entities(at, radius, found, LayerMask.GetMask("Construction"));
            return found.Any(b => b != null && !b.IsDestroyed && b.ShortPrefabName.StartsWith(kind) && Vector3.Distance(b.transform.position, at) < radius);
        }

        private static BuildingBlock Place(string prefab, Vector3 pos, Quaternion rot, BuildingBlock source, ulong ownerId, uint colour)
        {
            var block = GameManager.server.CreateEntity(prefab, pos, rot, true) as BuildingBlock;
            if (block == null) return null;
            block.OwnerID = ownerId;
            block.Spawn();
            if (!JoinBuilding(block)) { block.Kill(); return null; }
            ChangeGrade(block, source.grade, source.skinID, colour > 0 ? (uint?)colour : null);
            block.SetHealthToMax();
            block.SendNetworkUpdate();
            return block;
        }

        // server console: a stone square and triangle foundation in the air above the map centre, honeycombed twice
        // (the second time must add nothing), wall middles checked against the edge middles, then all removed
        [ConsoleCommand("honeycomb.test")]
        private void CmdHoneyTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var spawned = new List<BaseEntity>();
            foreach (var kind in new[] { "foundation", "foundation.triangle" })
            {
                var at = new Vector3(kind == "foundation" ? 0f : 20f, 400f, 0f);
                var rot = Quaternion.Euler(0f, 37f, 0f);
                var found = GameManager.server.CreateEntity("assets/prefabs/building core/" + kind + "/" + kind + ".prefab", at, rot, true) as BuildingBlock;
                found.grounded = true;
                found.Spawn();
                found.ChangeGradeAndSkin(BuildingGrade.Enum.Stone, 0, false, true);
                spawned.Add(found);
                // the neighbour cell is already roofed: its triangle has the same pivot as ours and must not count as our roof
                if (kind != "foundation")
                {
                    var beside = (BuildingBlock)GameManager.server.CreateEntity(FloorAbove[kind], at + Vector3.up * 3f, rot * Quaternion.Euler(0f, 180f, 0f), true);
                    beside.grounded = true;
                    beside.Spawn();
                    beside.AttachToBuilding(found);
                    spawned.Add(beside);
                }
                bool roof, roof2;
                int walls = HoneycombAt(found, FloorAbove[kind], 0, out roof);
                int again = HoneycombAt(found, FloorAbove[kind], 0, out roof2);
                var near = new List<BuildingBlock>();
                Vis.Entities(at + Vector3.up * 1.5f, 4f, near, LayerMask.GetMask("Construction"));
                var parts = near.Where(b => b != found && !spawned.Contains(b)).ToList();
                spawned.AddRange(parts.Cast<BaseEntity>());
                var lines = new List<string>();
                foreach (var w in parts.Where(b => b.ShortPrefabName == "wall"))
                {
                    var mid = w.transform.position + w.transform.up * 1.5f;   // wall middle, 1.5 m up
                    var flat = found.transform.InverseTransformPoint(w.transform.position);
                    lines.Add("wall at " + flat.ToString("F2") + " grade " + w.grade + ", up " + w.transform.up.ToString("F2") + ", front " + (Vector3.Dot(w.transform.right, w.transform.position - Middle(found)) > 0.1f ? "outside" : "INSIDE (wrong)"));
                }
                var floor = parts.FirstOrDefault(b => b.ShortPrefabName.StartsWith("floor"));
                bool good = walls == (kind == "foundation" ? 4 : 3) && roof && again == 0 && !roof2 && !lines.Any(l => l.Contains("wrong"));
                Puts((good ? "PASS " : "FAIL ") + kind + ": " + walls + " walls, roof " + roof + "; again " + again + " walls, roof " + roof2 + "; floor " + (floor != null ? floor.ShortPrefabName + " at " + found.transform.InverseTransformPoint(floor.transform.position).ToString("F2") + " grade " + floor.grade : "none") + "\n  " + string.Join("\n  ", lines.ToArray()));
            }
            foreach (var e in spawned) if (e != null && !e.IsDestroyed) e.Kill();
        }

        [ConsoleCommand("honeycomb.sockets")]
        private void CmdHoneySockets(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            foreach (var path in new[] { "assets/prefabs/building core/foundation/foundation.prefab", "assets/prefabs/building core/foundation.triangle/foundation.triangle.prefab", "assets/prefabs/building core/floor/floor.prefab", WallPrefab })
            {
                var def = PrefabAttribute.server.Find<Construction>(StringPool.Get(path));
                if (def == null) { Puts(path + ": no Construction"); continue; }
                foreach (var x in def.allSockets) Puts(path.Substring(path.LastIndexOf('/') + 1) + "  " + x.socketName + (x.male ? " male" : "") + (x.female ? " female" : "") + "  pos " + x.position.ToString("F2") + " rot " + x.rotation.eulerAngles.ToString("F0"));
            }
        }

        // the same piece rotated around the symmetry centre; only exact matches (same prefab, same slot) count
        // hammer upgrades carry over to the symmetric twins (grade, skin and colour of the upgraded piece)
        private void OnStructureUpgrade(BuildingBlock block, BasePlayer player, BuildingGrade.Enum grade)
        {
            if (block == null || player == null || !HasBuffs(player) || StateOf(player).ActiveOrder == 0) return;
            var twins = SymmetricTwins(block, StateOf(player));
            if (twins.Count == 0) return;
            NextTick(() =>
            {
                if (block == null || block.IsDestroyed) return;
                foreach (var twin in twins)
                {
                    if (twin == null || twin.IsDestroyed || (twin.grade == block.grade && twin.skinID == block.skinID)) continue;
                    ChangeGrade(twin, block.grade, block.skinID, ColourOf(block) > 0 ? (uint?)ColourOf(block) : null);
                    twin.SetHealthToMax();
                    twin.SendNetworkUpdate();
                }
                // the recording looks at one building at a time: twins of separate buildings (externals) need their own call
                foreach (var other in twins.Where(t => t != null && !t.IsDestroyed && t.buildingID != block.buildingID).GroupBy(t => t.buildingID)) BaseManager?.Call("OnStructureUpgrade", other.First(), player);
            });
        }

        // The modes of the symmetry. BuildState.Orders holds them: 2, 3, 4, 6 = turned that often, the ones below are mirrored
        private const int MirrorA = 101, MirrorB = 102, Quad = 104;      // over the axis, square to it, both

        private static string ModeName(int mode) => mode == MirrorA || mode == MirrorB ? "SINGLE" : mode == Quad ? "QUAD" : mode + "-WAY";

        private static string ModeList(List<int> modes) => string.Join(", ", modes.Select(n => n == MirrorA ? "single" : n == MirrorB ? "single across" : n == Quad ? "quad" : n + "-way").ToArray());

        // one copy: turned around the centre, or mirrored over an upright plane through it
        private struct Move
        {
            public bool Mirror;
            public Quaternion Turn;
            public Vector3 Normal;
            public Vector3 Of(Vector3 v) => Mirror ? Vector3.Reflect(v, Normal) : Turn * v;
        }

        private static Move Turned(float angle) => new Move { Turn = Quaternion.Euler(0f, angle, 0f) };
        private static Move Mirrored(float axis) => new Move { Mirror = true, Normal = Quaternion.Euler(0f, axis, 0f) * Vector3.right };

        // every copy of the active mode, without the original
        private static List<Move> Moves(BuildState state) => Moves(state.ActiveOrder, state.Axis);

        private static List<Move> Moves(int mode, float axis)
        {
            var moves = new List<Move>();
            if (mode == MirrorA || mode == Quad) moves.Add(Mirrored(axis));
            if (mode == MirrorB || mode == Quad) moves.Add(Mirrored(axis + 90f));
            if (mode == Quad) moves.Add(Turned(180f));
            if (mode < MirrorA) for (int k = 1; k < mode; k++) moves.Add(Turned(360f * k / mode));
            return moves;
        }

        private static Vector3 PlaceOf(BaseEntity source, Vector3 center, Move move)
        {
            var at = center + move.Of(source.transform.position - center);
            at.y = source.transform.position.y;
            return at;
        }

        // Nothing can really be mirrored, only turned. Most parts look the same mirrored left to right, so their front is mirrored.
        // Walls and what fills them run along their forward axis and have the soft side left: there the right side is mirrored.
        // Hinged doors and gates have a hinge: it goes to the mirrored spot, so the door opens to the other side.
        // L and U stairs only exist in one direction: they start at the mirrored edge and turn the same way as the original.
        private static Quaternion TurnOf(BaseEntity source, Move move)
        {
            var t = source.transform;
            if (!move.Mirror) return move.Turn * t.rotation;
            string name = source.ShortPrefabName;
            bool side = (name.StartsWith("wall") || name.StartsWith("shutter") || name.StartsWith("door.double") || !(source is BuildingBlock) && name.StartsWith("floor.triangle"))
                && !IsHighWall(source) && !name.Contains(".gate");
            return Quaternion.LookRotation(side ? -move.Of(t.forward) : move.Of(t.forward), move.Of(t.up));
        }

        // where the middle of the copy is
        private static Vector3 SlotOf(BaseEntity source, Vector3 center, Move move) => PlaceOf(source, center, move) + TurnOf(source, move) * source.bounds.center;

        private List<BuildingBlock> SymmetricTwins(BuildingBlock source, BuildState state)
        {
            var twins = new List<BuildingBlock>();
            foreach (var move in Moves(state))
            {
                Vector3 slot = SlotOf(source, state.Center, move);
                var found = new List<BuildingBlock>();
                Vis.Entities(slot, 2f, found, LayerMask.GetMask("Construction"));
                foreach (var block in found)
                    if (block != source && !block.IsDestroyed && block.prefabID == source.prefabID
                        && SameSlot(WorldCenter(block), slot) && !twins.Contains(block))
                        twins.Add(block);
            }
            return twins;
        }

        // Loadout: the symmetric copies of a box or locker, null while symmetry is off
        private List<BaseEntity> TwinsOf(BasePlayer player, BaseEntity source) =>
            HasBuffs(player) && StateOf(player).ActiveOrder > 1 ? DeployableTwins(source, StateOf(player)) : null;

        // deployables: same prefab at the symmetric pivots
        private static List<BaseEntity> DeployableTwins(BaseEntity source, BuildState state)
        {
            var twins = new List<BaseEntity>();
            foreach (var spot in Spots(source, state))
                foreach (var e in SameAt(source, spot.Key)) if (!twins.Contains(e)) twins.Add(e);
            return twins;
        }

        private static bool IsHighWall(BaseEntity e) => e.ShortPrefabName.Contains("external.high");

        // Same thing already standing there. The search ball is large because a pivot can lie inside a hollow mesh (high external
        // walls) where a small one touches nothing; high walls put up by hand may be a little off.
        private static List<BaseEntity> SameAt(BaseEntity source, Vector3 position)
        {
            var found = new List<BaseEntity>();
            Vis.Entities(position, 4f, found);
            float near = IsHighWall(source) ? 1f : 0.3f;
            return found.Where(e => e != null && e != source && !e.IsDestroyed && e.prefabID == source.prefabID && Vector3.Distance(e.transform.position, position) < near).Distinct().ToList();
        }

        // Where the copies of a deployable belong. A high wall stands around the whole base: it follows the symmetry the foundations
        // really have (not a 4x the base has outgrown), and where the base is mirrored it is mirrored too.
        private struct Spot { public Vector3 Key; public Quaternion Value; public bool Mirror; }

        private static List<Spot> Spots(BaseEntity source, BuildState state)
        {
            var spots = new List<Spot>();
            int order = state.ActiveOrder;
            if (order == 0 || source.GetParentEntity() != null) return spots;
            Vector3 center = state.Center, position = source.transform.position;
            bool high = IsHighWall(source);
            var moves = Moves(state);
            if (high && order < MirrorA)
            {
                Vector3 normal;
                order = RealSymmetry(center, state, out normal);
                moves = Moves(order, 0f);
                // a mirrored and turned copy is mirrored over another plane, half the angle further
                if (normal != Vector3.zero)
                    for (int k = 0; k < order; k++) moves.Add(new Move { Mirror = true, Normal = Quaternion.Euler(0f, 180f * k / order, 0f) * normal });
            }
            foreach (var move in moves)
            {
                Vector3 spot = PlaceOf(source, center, move);
                // what stands on the mirror axis is its own mirror image; a copy that would stick in the original is none either
                float own = !moves.Any(m => m.Mirror) ? 0.3f : high ? 2f : Mathf.Max(0.3f, Mathf.Min(source.bounds.size.x, source.bounds.size.z) * 0.8f);
                if (Dist2D(spot, position) < own || spots.Any(x => Dist2D(x.Key, spot) < own)) continue;
                spots.Add(new Spot { Key = spot, Value = TurnOf(source, move), Mirror = move.Mirror });
            }
            return spots;
        }

        private const float SymmetryShare = 0.85f;    // of the foundations have a partner

        // the chosen order if the foundations have it, else the highest possible one that they have; axis = normal of a mirror plane, zero without one
        private static int RealSymmetry(Vector3 center, BuildState state, out Vector3 axis)
        {
            axis = Vector3.zero;
            var blocks = new List<BuildingBlock>();
            Vis.Entities(center, MergeRadius, blocks, LayerMask.GetMask("Construction"));
            var foundations = blocks.Where(b => b != null && !b.IsDestroyed && b.OwnerID != 0 && IsFoundation(b)).Distinct().ToList();
            if (foundations.Count == 0) return state.ActiveOrder;
            var points = foundations.Select(b => new KeyValuePair<uint, Vector3>(b.prefabID, FoundationCenter(b) - center)).ToList();
            System.Func<System.Func<Vector3, Vector3>, float> share = move =>
                points.Count(p => { var to = move(p.Value); return points.Any(q => q.Key == p.Key && Dist2D(q.Value, to) < SymmetryTolerance); }) / (float)points.Count;
            System.Func<int, bool> turns = n => share(v => Quaternion.Euler(0f, 360f / n, 0f) * v) >= SymmetryShare;
            int order = state.ActiveOrder;
            if (!turns(order)) order = state.Orders.Where(n => n < MirrorA).OrderByDescending(n => n).Where(turns).DefaultIfEmpty(order).First();
            // mirror planes run along or across the foundations, or in the steps of triangles
            float best = SymmetryShare;
            foreach (int yaw in foundations.Select(b => Mathf.RoundToInt(b.transform.eulerAngles.y * 2f) % 30).Distinct())
                for (int k = 0; k < 12; k++)
                {
                    var normal = Quaternion.Euler(0f, yaw / 2f + 15f * k, 0f) * Vector3.forward;
                    float now = share(v => Vector3.Reflect(v, normal));
                    if (now <= best) continue;
                    best = now;
                    axis = normal;
                }
            return order;
        }

        // ---------- build menu: auto-upgrade grade/skin and symmetry ----------

        private const string FoundationPrefab = "assets/prefabs/building core/foundation/foundation.prefab";
        private const float SymmetryTolerance = 0.35f;
        private const float CenterSearchRadius = 6f;
        private static readonly int[] SymmetryOrders = { 2, 3, 4, 6 };

        private class GradeOption
        {
            public BuildingGrade.Enum Grade;
            public ulong Skin;
            public string Name;
        }

        // saved to data/AdminChatCommands_Build.json, so menu choices survive plugin reloads and restarts
        private class BuildState
        {
            public bool GradeKeys;          // has used grade.next or grade.prev once, so the keys are bound
            public int GradeType = -1;      // BuildingGrade.Enum as int, -1 = no auto-upgrade
            public ulong SkinId;
            public Dictionary<int, ulong> Skins = new Dictionary<int, ulong>();   // grade -> skin last picked for it
            public bool GradeHammer;        // /bgrade hammer: left mouse held paints the chosen grade, right click one grade down
            public bool HasCenter;
            public float CenterX, CenterY, CenterZ;
            public string CenterInfo = "";
            public List<int> Orders = new List<int>(); // symmetry modes the base around the center allows
            public float Axis;              // yaw of the mirror axis of SINGLE and QUAD
            public List<float> Shape = new List<float>();   // outline of the foundations at the center, x/y pairs with the axis up, for the pictures
            public int Order;               // index into Orders
            public bool Enabled;            // "Toggle Symmetry" keeps the centre but pauses copying
            public uint ContainerColour;    // locked container colour, 0 = not decided yet
            public bool BgradeOn = true;    // BGRADE switch in the menu; keeps the chosen grade while off
            public bool AutoLock = true;    // every door you place gets a code lock with your code
            public bool AutoPower = true;   // placed electrics get power; turrets a gun and ammo, SAM sites and shotgun traps ammo
            public GunKind TurretGun;       // /autoturretgun: what auto turrets get, null = Python
            public bool MiddleMenu;         // middle mouse with hammer or plan opens this menu (off: middle click splits stacks in peace)
            public Dictionary<string, string> AutoParts = new Dictionary<string, string>();   // frame, doorway, window -> item that is put in as soon as you build one
            [Newtonsoft.Json.JsonIgnore] public string GunTab = "rifle";     // the open tab of the turret tile
            [Newtonsoft.Json.JsonIgnore] public int AskGrade;                // "all parts to this grade": asked, not answered yet
            public string LockCode = "";    // your code, made once; you and your team are on every lock

            [Newtonsoft.Json.JsonIgnore]
            public Vector3 Center
            {
                get { return new Vector3(CenterX, CenterY, CenterZ); }
                set { CenterX = value.x; CenterY = value.y; CenterZ = value.z; }
            }

            [Newtonsoft.Json.JsonIgnore]
            public HashSet<BuildingBlock> Pick;    // while choosing the pattern: foundations hit with the hammer

            [Newtonsoft.Json.JsonIgnore]
            public int ActiveOrder => HasCenter && Enabled && Order >= 0 && Order < Orders.Count ? Orders[Order] : 0;
        }

        private class GunKind { public string Name, Ammo; public ulong Skin; public List<string> Mods = new List<string>(); }

        private const string BuildDataFile = "AdminChatCommands_Build";

        private void LoadBuildStates()
        {
            try { _build = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, BuildState>>(BuildDataFile); }
            catch (System.Exception e) { PrintWarning("Could not read build data, starting empty: " + e.Message); }
            if (_build == null) _build = new Dictionary<ulong, BuildState>();
        }

        private void SaveBuildStates() => Interface.Oxide.DataFileSystem.WriteObject(BuildDataFile, _build);

        private readonly List<BuildingGrade.Enum> _grades = new List<BuildingGrade.Enum>();
        private readonly Dictionary<BuildingGrade.Enum, List<GradeOption>> _skins = new Dictionary<BuildingGrade.Enum, List<GradeOption>>();
        private Dictionary<ulong, BuildState> _build = new Dictionary<ulong, BuildState>();

        // read grades and skins from the game so names and skin ids always match the current build
        private void LoadGradeOptions()
        {
            _grades.Clear();
            _skins.Clear();
            var construction = PrefabAttribute.server.Find<Construction>(StringPool.Get(FoundationPrefab));
            if (construction == null || construction.grades == null) return;
            foreach (var grade in construction.grades)
            {
                if (grade == null || grade.gradeBase == null || grade.gradeBase.type == BuildingGrade.Enum.Twigs) continue;
                var phrase = grade.gradeBase.upgradeMenu.name;
                string name = phrase != null && !string.IsNullOrEmpty(phrase.english) ? phrase.english : grade.gradeBase.type.ToString();
                List<GradeOption> list;
                if (!_skins.TryGetValue(grade.gradeBase.type, out list))
                {
                    list = new List<GradeOption>();
                    _skins[grade.gradeBase.type] = list;
                    _grades.Add(grade.gradeBase.type);
                }
                list.Add(new GradeOption { Grade = grade.gradeBase.type, Skin = grade.gradeBase.skin, Name = name });
            }
            _grades.Sort();
            foreach (var list in _skins.Values) list.Sort((a, b) => a.Skin.CompareTo(b.Skin));
        }

        private BuildState StateOf(BasePlayer player)
        {
            ulong id = player.userID;
            BuildState state;
            if (!_build.TryGetValue(id, out state)) _build[id] = state = new BuildState();
            return state;
        }

        // grade/skin the menu shows as selected, even while auto-upgrade is switched off
        private GradeOption SelectedGrade(BuildState state)
        {
            List<GradeOption> skins;
            if (state.GradeType < 0 || !_skins.TryGetValue((BuildingGrade.Enum)state.GradeType, out skins)) return null;
            foreach (var option in skins) if (option.Skin == state.SkinId) return option;
            return skins[0];
        }

        // grade/skin actually applied when placing
        private GradeOption ChosenGrade(BuildState state) => state.BgradeOn ? SelectedGrade(state) : null;

        [ChatCommand("menu")]
        private void CmdMenu(BasePlayer player, string command, string[] args)
        {
            if (IsBuffAllowed(player)) ShowMenu(player);
        }

        [ChatCommand("bgrade")]
        private void CmdBgrade(BasePlayer player, string command, string[] args)
        {
            if (args.Length > 0 && args[0].ToLowerInvariant() == "all") GradeAll(player, args.Skip(1).ToList());
            else if (args.Length > 0 && args[0].ToLowerInvariant() == "hammer") ToggleGradeHammer(player);
            else CmdMenu(player, command, args);
        }

        // ---------- /bgrade hammer: left mouse held paints the chosen grade, right click one grade down ----------

        private void ToggleGradeHammer(BasePlayer player)
        {
            if (!IsBuffAllowed(player)) return;
            var state = StateOf(player);
            state.GradeHammer = !state.GradeHammer;
            SaveBuildStates();
            SendReply(player, state.GradeHammer
                ? "<color=#40ff40>Grade hammer on.</color> <color=#ffd966>Hold left click</color> with your hammer and sweep over parts: they get exactly the grade and skin you picked. <color=#ffd966>Right click</color> one grade down. Symmetry counts. Off: /bgrade hammer"
                : "Grade hammer off.");
        }

        private const float PaintInterval = 0.08f;

        private class Brush { public float Next; public ulong Last; public readonly HashSet<BuildingBlock> Done = new HashSet<BuildingBlock>(); }
        private readonly Dictionary<ulong, Brush> _brushes = new Dictionary<ulong, Brush>();

        // every tick while the left mouse is held; first = just pressed, only then it answers what does not work
        private void Paint(BasePlayer player, BuildState state, bool first)
        {
            Brush brush;
            if (!_brushes.TryGetValue(player.userID, out brush)) _brushes[player.userID] = brush = new Brush();
            if (first) brush.Last = 0;
            else if (Time.realtimeSinceStartup < brush.Next) return;
            brush.Next = Time.realtimeSinceStartup + PaintInterval;
            RaycastHit hit;
            if (!Physics.Raycast(player.eyes.HeadRay(), out hit, HammerRemoveRange, _removeMask, QueryTriggerInteraction.Ignore)) return;
            var block = hit.GetEntity() as BuildingBlock;
            if (block == null || block.IsDestroyed || block.net == null || block.net.ID.Value == brush.Last) return;
            if (ChosenGrade(state) == null) { if (first) UiKit.Toast(player, "Pick a grade first", "circle-alert", UiKit.Warn); return; }
            if (BaseManager?.Call("HiddenFor", player, block) is true) { if (first) UiKit.Toast(player, "A part hidden by /showtc is in the way", "circle-alert", UiKit.Warn); return; }
            brush.Last = block.net.ID.Value;
            var changed = PaintBlock(player, block, state);
            if (changed.Count == 0) return;
            // one message and one entry in the recording for a whole sweep, not one per part
            if (brush.Done.Count == 0) timer.Once(0.6f, () => Painted(player, brush));
            brush.Done.UnionWith(changed);
        }

        private void Painted(BasePlayer player, Brush brush)
        {
            var done = brush.Done.Where(b => b != null && !b.IsDestroyed).ToList();
            brush.Done.Clear();
            if (player == null || done.Count == 0) return;
            var look = ChosenGrade(StateOf(player));
            UiKit.Toast(player, done.Count + (done.Count == 1 ? " part" : " parts") + (look != null ? ": " + (look.Skin != 0 ? GradeName(look) : GradeWords[(int)look.Grade]) : ""), "circle-check", UiKit.Success);
            foreach (var building in done.GroupBy(b => b.buildingID)) BaseManager?.Call("OnStructureUpgrade", building.First(), player);
        }

        // The part and its symmetric twins in exactly the chosen look, up or down; returns what was changed. A part without that skin
        // gets the plain grade.
        private List<BuildingBlock> PaintBlock(BasePlayer player, BuildingBlock block, BuildState state)
        {
            var changed = new List<BuildingBlock>();
            var chosen = ChosenGrade(state);
            if (chosen == null || block.blockDefinition == null) return changed;
            ulong skin = block.blockDefinition.GetGrade(chosen.Grade, chosen.Skin) != null ? chosen.Skin : 0;
            if (skin == 0 && block.blockDefinition.GetGrade(chosen.Grade, 0) == null) return changed;
            uint colour = skin != 0 ? ResolveColour(player, block, state, skin) : 0;
            foreach (var b in new[] { block }.Concat(SymmetricTwins(block, state)))
            {
                if (b.grade == chosen.Grade && b.skinID == skin && (colour == 0 || ColourOf(b) == 0 || ColourOf(b) == colour)) continue;
                ChangeGrade(b, chosen.Grade, skin, colour > 0 ? (uint?)colour : null);
                b.SetHealthToMax();
                b.SendNetworkUpdate();
                changed.Add(b);
                if (colour == 0 && skin != 0 && ColourOf(b) > 0) state.ContainerColour = colour = ColourOf(b);      // the game rolled one: it stays
            }
            return changed;
        }

        // RCON: stone, metal, HQM, wood and twig all become the picked skin, once; twig picked = nothing
        [ConsoleCommand("paint.test")]
        private void ConPaintTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            if (_grades.Count == 0) LoadGradeOptions();
            var bad = new List<string>();
            var made = new List<BuildingBlock>();
            var at = new Vector3(0f, 900f, 200f);
            try
            {
                for (int i = 0; i < 10; i++)        // two rows, each the half turn of the other
                {
                    int n = i < 5 ? i : 9 - i;
                    var b = (BuildingBlock)GameManager.server.CreateEntity(FoundationPrefab, at + new Vector3(i < 5 ? 6f * (n - 2) : -6f * (n - 2), 0f, i < 5 ? 6f : -6f));
                    b.grounded = true;
                    b.enableSaving = false;
                    b.Spawn();
                    b.AttachToBuilding(BuildingManager.server.NewBuildingID());
                    if (n > 0) ChangeGrade(b, (BuildingGrade.Enum)n, _skins[(BuildingGrade.Enum)n].Last().Skin, 1);
                    made.Add(b);
                }
                Physics.SyncTransforms();
                foreach (var grade in new[] { BuildingGrade.Enum.Stone, BuildingGrade.Enum.Metal, BuildingGrade.Enum.Wood })
                {
                    var state = new BuildState { GradeType = (int)grade, SkinId = _skins[grade].Last().Skin, ContainerColour = 2, HasCenter = true, Enabled = true, Center = at };
                    state.Orders.Add(2);
                    int first = 0, again = 0;
                    foreach (var b in made.Take(5)) first += PaintBlock(null, b, state).Count;
                    foreach (var b in made) again += PaintBlock(null, b, state).Count;
                    int wrong = made.Count(b => b.grade != grade || b.skinID != state.SkinId);
                    if (first < 8 || again > 0 || wrong > 0) bad.Add(grade + ": " + first + " painted, " + again + " again, " + wrong + " wrong");
                    state.BgradeOn = false;
                    if (PaintBlock(null, made[0], state).Count > 0) bad.Add("twig painted");
                }
            }
            catch (System.Exception e) { bad.Add(e.ToString()); }
            finally { foreach (var b in made) if (!b.IsDestroyed) b.Kill(); }
            Puts("paint.test: " + (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad.ToArray())));
        }

        private void GradeClick(BasePlayer player, int step)
        {
            RaycastHit hit;
            if (!Physics.Raycast(player.eyes.HeadRay(), out hit, HammerRemoveRange, _removeMask, QueryTriggerInteraction.Ignore)) return;
            var block = hit.GetEntity() as BuildingBlock;
            if (block == null || block.IsDestroyed) return;
            if (BaseManager?.Call("HiddenFor", player, block) is true) { UiKit.Toast(player, "A part hidden by /showtc is in the way", "circle-alert", UiKit.Warn); return; }
            var state = StateOf(player);
            var changed = StepGrade(player, block, step, state);
            if (changed.Count == 0) { UiKit.Toast(player, step > 0 ? "Already the highest grade" : "Already the lowest grade"); return; }
            string name = block.grade == BuildingGrade.Enum.Twigs ? "Twig" : block.grade == BuildingGrade.Enum.TopTier ? "HQM" : block.grade.ToString();
            var look = block.skinID != 0 && _skins.ContainsKey(block.grade) ? _skins[block.grade].FirstOrDefault(o => o.Skin == block.skinID) : null;
            UiKit.Toast(player, name + (look != null ? " · " + GradeName(look) : "") + (changed.Count > 1 ? "  (+" + (changed.Count - 1) + " symmetric)" : ""), "circle-check", UiKit.Success);
            foreach (var building in changed.GroupBy(b => b.buildingID)) BaseManager?.Call("OnStructureUpgrade", building.First(), player);
        }

        // the next grade this part has, in the player's skin; its symmetric twins get the same look
        private List<BuildingBlock> StepGrade(BasePlayer player, BuildingBlock block, int step, BuildState state)
        {
            var changed = new List<BuildingBlock>();
            if (_grades.Count == 0) LoadGradeOptions();
            if (block.blockDefinition == null) return changed;
            int grade = (int)block.grade + step;
            while (grade >= (int)BuildingGrade.Enum.Twigs && grade <= (int)BuildingGrade.Enum.TopTier && block.blockDefinition.GetGrade((BuildingGrade.Enum)grade, 0) == null) grade += step;
            if (grade < (int)BuildingGrade.Enum.Twigs || grade > (int)BuildingGrade.Enum.TopTier) return changed;
            ulong skin = SkinFor(block, (BuildingGrade.Enum)grade, state);
            uint colour = skin != 0 ? ResolveColour(player, block, state, skin) : 0;
            changed.Add(block);
            changed.AddRange(SymmetricTwins(block, state).Where(t => t != null && !t.IsDestroyed));
            foreach (var b in changed)
            {
                ChangeGrade(b, (BuildingGrade.Enum)grade, skin, colour > 0 ? (uint?)colour : null);
                b.SetHealthToMax();
                b.SendNetworkUpdate();
            }
            return changed;
        }

        // the skin picked in the menu for this grade, else the one most parts of this grade in the building have
        private static ulong SkinFor(BuildingBlock block, BuildingGrade.Enum grade, BuildState state)
        {
            ulong skin = 0;
            if (state.GradeType == (int)grade && state.SkinId != 0) skin = state.SkinId;
            else if (!state.Skins.TryGetValue((int)grade, out skin))
            {
                var building = block.GetBuilding();
                var most = building == null ? null : building.buildingBlocks.Where(b => b != null && b != block && !b.IsDestroyed && b.grade == grade).GroupBy(b => b.skinID).OrderByDescending(g => g.Count()).FirstOrDefault();
                skin = most != null ? most.Key : 0;
            }
            return skin != 0 && block.blockDefinition.GetGrade(grade, skin) != null ? skin : 0;
        }

        private const float GradeAllRadius = 100f;    // metres

        // /bgrade all <1-4 | grade | skin> [force]: own building parts around the player in this look. Without force only what is
        // lower, or the same grade in another skin
        private void GradeAll(BasePlayer player, List<string> words)
        {
            if (!IsBuffAllowed(player)) return;
            if (_grades.Count == 0) LoadGradeOptions();
            bool force = words.Count > 0 && words[words.Count - 1].ToLowerInvariant() == "force";
            if (force) words.RemoveAt(words.Count - 1);
            var option = FindGrade(string.Join(" ", words.ToArray()));
            if (option == null)
            {
                SendReply(player, "Usage: /bgrade all 1-4 or name [force]\n1 Wood, 2 Stone, 3 Metal, 4 HQM, or a skin: " +
                    string.Join(", ", _grades.SelectMany(g => _skins[g]).Where(o => o.Skin != 0).Select(GradeName).ToArray()));
                return;
            }
            var blocks = new List<BuildingBlock>();
            int higher = 0;
            foreach (var networkable in BaseNetworkable.serverEntities)
            {
                var block = networkable as BuildingBlock;
                if (block == null || block.IsDestroyed || block.OwnerID != player.userID || (block.transform.position - player.transform.position).sqrMagnitude > GradeAllRadius * GradeAllRadius) continue;
                if (block.grade == option.Grade && block.skinID == option.Skin || block.blockDefinition == null || block.blockDefinition.GetGrade(option.Grade, option.Skin) == null) continue;
                if (!force && block.grade > option.Grade) { higher++; continue; }
                blocks.Add(block);
            }
            string more = higher > 0 ? " " + higher + " better parts stay, add force to change them too." : "";
            if (blocks.Count == 0) { SendReply(player, "Nothing to change to " + GradeName(option) + "." + more); return; }
            SendReply(player, blocks.Count + " parts become " + GradeName(option) + "." + more);
            GradeSome(player, option, blocks, 0);
        }

        // a few per tick: a big base at once would freeze the server
        private void GradeSome(BasePlayer player, GradeOption option, List<BuildingBlock> blocks, int from)
        {
            if (player == null || !IsBuffAllowed(player)) return;
            var state = StateOf(player);
            for (int i = from; i < blocks.Count && i < from + 40; i++)
            {
                var block = blocks[i];
                if (block == null || block.IsDestroyed) continue;
                uint wanted = ResolveColour(player, block, state, option.Skin);
                ChangeGrade(block, option.Grade, option.Skin, wanted > 0 ? (uint?)wanted : null);
                block.SetHealthToMax();
                block.SendNetworkUpdate();
            }
            if (from + 40 < blocks.Count) { timer.Once(0.05f, () => GradeSome(player, option, blocks, from + 40)); return; }
            // the recording takes the upgrades of a whole building at once
            foreach (var building in blocks.Where(b => b != null && !b.IsDestroyed).GroupBy(b => b.buildingID)) BaseManager?.Call("OnStructureUpgrade", building.First(), player);
        }

        private GradeOption FindGrade(string text)
        {
            System.Func<string, string> plain = t => new string(t.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
            string word = plain(text);
            if (word == "") return null;
            int n;
            string[][] names = { new[] { "wood", "holz" }, new[] { "stone", "stein" }, new[] { "metal", "sheetmetal", "metall" }, new[] { "hqm", "toptier", "armored", "armoured", "armor" } };
            if (!int.TryParse(word, out n)) n = System.Array.FindIndex(names, x => x.Contains(word)) + 1;
            if (n >= 1 && n <= 4) { List<GradeOption> list; return _skins.TryGetValue((BuildingGrade.Enum)n, out list) ? list[0] : null; }
            var all = _grades.SelectMany(g => _skins[g]).Where(o => o.Skin != 0).ToList();
            return all.FirstOrDefault(o => plain(GradeName(o)) == word) ?? all.FirstOrDefault(o => plain(GradeName(o)).StartsWith(word)) ?? all.FirstOrDefault(o => plain(GradeName(o)).Contains(word));
        }

        // ---------- building tools page (window and components come from UiKit) ----------

        private const string ToolsPage = "tools";

        private static readonly Dictionary<BuildingGrade.Enum, string> GradeIcons = new Dictionary<BuildingGrade.Enum, string>
        {
            { BuildingGrade.Enum.Wood, "wood" },
            { BuildingGrade.Enum.Stone, "stones" },
            { BuildingGrade.Enum.Metal, "metal.fragments" },
            { BuildingGrade.Enum.TopTier, "metal.refined" }
        };

        private static string F(float v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

        private readonly Dictionary<ulong, Color[]> _palettes = new Dictionary<ulong, Color[]>();

        // Container-style skins carry a colour palette on their skin prefab; colour index n is AllColours[n - 1].
        private Color[] PaletteFor(GradeOption option)
        {
            if (option == null || option.Skin == 0) return null;
            Color[] palette;
            if (_palettes.TryGetValue(option.Skin, out palette)) return palette;
            try
            {
                var construction = PrefabAttribute.server.Find<Construction>(StringPool.Get(FoundationPrefab));
                foreach (var grade in construction.grades)
                {
                    if (grade == null || grade.gradeBase == null || grade.gradeBase.skin != option.Skin || grade.skinObject == null) continue;
                    if (string.IsNullOrEmpty(grade.skinObject.resourcePath)) continue;
                    var prefab = GameManager.server.FindPrefab(grade.skinObject.resourcePath);
                    var detail = prefab != null ? prefab.GetComponent<ConstructionSkin_CustomDetail>() : null;
                    // ColourLookup exists only on staging, so read it by reflection like the other colour members
                    object lookup = detail != null ? MemberOf(detail, "ColourLookup") : null;
                    if (lookup != null) palette = MemberOf(lookup, "AllColours") as Color[];
                    break;
                }
            }
            catch (System.Exception e)
            {
                PrintWarning("Could not read colour palette for skin " + option.Skin + ": " + e.Message);
            }
            _palettes[option.Skin] = palette;
            return palette;
        }

        private void ShowMenu(BasePlayer player)
        {
            if (_grades.Count == 0) LoadGradeOptions();
            var state = StateOf(player);
            SaveBuildStates(); // every menu change ends here, so this is the one save point
            bool tabs = BaseManager != null && (player.IsAdmin || Lobby?.Call("CanUseBases", player) is true);
            UiKit.ShowBuild(player, ToolsPage, !tabs, true, ui => DrawTools(ui, player, state));
            GradeBar(player, player.GetActiveItem());
        }

        // after a menu command: a key can send it too, then the page stays closed and a toast says what changed
        private void Refresh(BasePlayer player, string told = null)
        {
            if (UiKit.PageOf(player) == ToolsPage) { ShowMenu(player); return; }
            SaveBuildStates();
            GradeBar(player, player.GetActiveItem());
            if (told != null) UiKit.Toast(player, told, "circle-check", UiKit.Success);
        }

        // answers go to the chat, and on top of the build menu while that covers the chat
        private new void SendReply(BasePlayer player, string text)
        {
            base.SendReply(player, text);
            UiKit.Told(player, text);
        }

        // ---------- the page: strips on the left, four columns of tiles beside them ----------

        private const float TileW = 226f, TileH = 184f;
        private static float Col(int c) => 270f + c * (TileW + 8.6f);
        private static float Row(int r) => r * (TileH + 8f);

        private void DrawTools(UiKit.Ui ui, BasePlayer player, BuildState state)
        {
            DrawStrips(ui, player, state);
            DrawGradeTile(ui, state);
            DrawSymmetryTile(ui, state);
            DrawUpgradeTile(ui, state);
            string doors = AutoTile(ui, 0, 1, "Auto doors", state, new[] { "wall.doorway", "wall.frame" }, 42f,
                "door.hinged.wood", "door.hinged.metal", "door.hinged.toptier", "wall.frame.garagedoor", "door.double.hinged.metal", "door.double.hinged.toptier");
            ui.Secondary(doors, 10, 122, 100, 24, "Open doors", "menu.run doors", null, 12);
            ui.Secondary(doors, 116, 122, 100, 24, "Close doors", "menu.run doors close", null, 12);
            ui.Switch(doors, 10, 151, 206, state.LockCode.Length > 0 ? "Code lock  " + state.LockCode : "Code lock", state.AutoLock, "menu.autolock");
            AutoTile(ui, 1, 1, "Auto windows", state, new[] { "wall.window" }, 69f,
                "wall.window.bars.wood", "wall.window.bars.metal", "wall.window.bars.toptier", "wall.window.glass.reinforced", "shutter.metal.embrasure.a", "shutter.metal.embrasure.b");
            string hatch = AutoTile(ui, 2, 1, "Auto hatch", state, new[] { "floor.frame" }, 92f, "floor.ladder.hatch", "floor.grill");
            ui.Text(hatch, 10, 130, 206, 44, "Goes into every floor frame you build, square or triangle.", 12, ui.T.Muted, TextAnchor.UpperLeft);
            DrawPowerTile(ui, state);
            DrawTurretTile(ui, state);
            DrawVehicleTile(ui, player.IsAdmin ? 1 : 2);
            DrawBoxTile(ui);
            if (player.IsAdmin) DrawRamboTile(ui, player);
        }

        private static string GradeName(GradeOption option) => option.Skin == 0 && option.Name == "Default" ? "Default" : option.Name.Replace("Upgrade to ", "");

        // a cell of a strip: { label, command } = button, with a third word "on"/"off" = switch
        private void DrawStrips(UiKit.Ui ui, BasePlayer player, BuildState state)
        {
            // everybody has a time of his own with SkyControl, without it only admins set the one of the server
            bool sky = SkyControl != null, time = sky || player.IsAdmin;
            float row = Mathf.Min((UiKit.BoardPage - (time ? 4 * 40f - 8f : 3 * 40f - 8f)) / (time ? 13f : 12f), 39f), y = 0f;
            var bases = BaseManager?.Call("MenuState", player) as bool[] ?? new bool[2];
            System.Func<bool, string> sw = on => on ? "on" : "off";

            var personal = new List<string[]>
            {
                new[] { "Noclip", "menu.run noclip", sw(player.IsFlying) }, new[] { "God mode", "menu.run god", sw(_godPlayers.Contains(player.userID)) },
                new[] { "Middle mouse", "menu.middle", sw(state.MiddleMenu) }, new[] { "Heal", "menu.run heal" },
                new[] { "Clear inventory", "menu.run clear inventory" }, new[] { "Unlock all", "menu.run unlockall" },
            };
            string card = Strip(ui, ref y, row, 4, "Personal", personal);
            float at = 28f + 3 * row;
            ui.Text(card, 10, at, 70, row - 4, "Fly speed", 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            for (int i = 0; i < 4; i++) ui.Secondary(card, 84 + i * 43, at, 39, row - 4, new[] { "3", "10", "25", "60" }[i], "menu.run flyspeed " + new[] { "3", "10", "25", "60" }[i], null, 12);

            card = Strip(ui, ref y, row, 5, "Island", new List<string[]>
            {
                new[] { "TC range", "menu.run showtc", sw(bases[0]) }, new[] { "Auto save", "menu.run base auto", sw(bases[1]) },
                new[] { "Save base", "menu.run base quicksave" }, new[] { "New base", "menu.run base new" },
                new[] { "Backup now", "menu.run base backup now" }, new[] { "End preview", "menu.run base back" },
                new[] { "Clear ground", "menu.run clearground" }, new[] { "Merge parts", "menu.run merge" },
            });
            at = 28f + 4 * row;
            ui.Text(card, 10, at, 50, row - 4, "Height", 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            var steps = new[] { "-1", "-0.1", "+0.1", "+1", "max" };
            for (int i = 0; i < steps.Length; i++) ui.Secondary(card, 58 + i * 39.6f, at, 36, row - 4, steps[i], "menu.run raise " + steps[i].TrimStart('+'), null, 12);

            PendingClear p;
            bool ask = _pending.TryGetValue(player.userID, out p) && Time.realtimeSinceStartup < p.Until;
            card = Strip(ui, ref y, row, 3, "Wipe", ask ? new List<string[]>() : new List<string[]>
            {
                new[] { "Deployables", "menu.run clear buildings deployables" }, new[] { "Doors", "menu.run clear buildings doors" },
                new[] { "Walls", "menu.run clear buildings walls" }, new[] { "Floors", "menu.run clear buildings floors" },
                new[] { "Foundations", "menu.run clear buildings foundations" }, new[] { "Everything", "menu.run clear buildings" },
            });
            if (ask)
            {
                ui.Text(card, 10, 28, 242, 2 * row - 6, "Remove " + p.Doomed.Count.ToString("N0") + " parts?\nA backup of your island is made first.", 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Danger(card, 10, 28 + 2 * row, 118, row - 4, "Remove", "menu.run confirm");
                ui.Secondary(card, 134, 28 + 2 * row, 118, row - 4, "Keep", "menu.run clear cancel");
            }

            if (time) Strip(ui, ref y, row, 1, sky ? "Your time" : "Time", new[] { "Dawn 6", "Noon 12", "Dusk 19", "Night 0" }
                .Select(t => t.Split(' ')).Select(t => new[] { t[0], sky ? "sky.ui time " + t[1] : "menu.run time " + t[1] + ":00" }).ToList(), 4);
        }

        private static string Strip(UiKit.Ui ui, ref float y, float row, int rows, string title, List<string[]> cells, int columns = 2)
        {
            float h = 32f + rows * row, w = (242f - (columns - 1) * 6f) / columns;
            string card = ui.Strip(ui.Root, 0, y, 262, h, title);
            for (int i = 0; i < cells.Count; i++)
            {
                float x = 10f + i % columns * (w + 6f), at = 28f + i / columns * row;
                var c = cells[i];
                if (c.Length > 2) ui.Switch(card, x, at + (row - 30f) / 2f, w, c[0], c[2] == "on", c[1]);
                else ui.Secondary(card, x, at, w, row - 4f, c[0], c[1], null, 12);
            }
            y += h + 8f;
            return card;
        }

        private void DrawGradeTile(UiKit.Ui ui, BuildState state)
        {
            var selected = SelectedGrade(state);
            string card = ui.Tile(ui.Root, Col(0), Row(0), 2 * TileW + 8.6f, TileH, "Building grade", selected == null ? "Pick what you build with" : state.BgradeOn ? "You build in " + GradeName(_skins[selected.Grade][0]) : "Off", "menu.bgtoggle", state.BgradeOn);
            for (int i = 0; i < _grades.Count; i++)
            {
                string cell = ui.Pick(card, 10 + i * 111, 32, 107, 60, selected != null && selected.Grade == _grades[i], "menu.gradeset " + (int)_grades[i]);
                string shortname;
                if (GradeIcons.TryGetValue(_grades[i], out shortname)) ui.Item(cell, shortname, 34, 3, 38);
                ui.Text(cell, 0, 41, 107, 16, GradeName(_skins[_grades[i]][0]).ToUpperInvariant(), 11, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            }
            if (selected == null) { ui.Text(card, 10, 100, 440, 26, "Pick a material, then its skin and color.", 13, ui.T.Muted); return; }
            var skins = _skins[selected.Grade];
            for (int i = 0; i < skins.Count && i < 6; i++)
            {
                string cell = ui.Pick(card, 10 + i % 3 * 148, 97 + i / 3 * 27, 144, 24, skins[i].Skin == selected.Skin, "menu.skinset " + skins[i].Skin);
                ui.Text(cell, 0, 0, 144, 24, skins[i].Skin == 0 ? "Default" : GradeName(skins[i]), 12, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            }
            // container colours, only for skins that have a palette
            var palette = PaletteFor(selected);
            if (palette == null || palette.Length == 0) return;
            float step = Mathf.Min(441f / palette.Length, 40f);
            for (int i = 0; i < palette.Length; i++)
            {
                uint index = (uint)(i + 1);
                var c = palette[i];
                string color = F(c.r) + " " + F(c.g) + " " + F(c.b) + " 1";
                string cell = ui.Tap(card, 10 + i * step, 153, step - 4, 22, "menu.colour " + index, color, UiKit.Alpha(color, 0.8f), UiKit.Alpha(color, 0.6f), 0);
                if (state.ContainerColour == index) { ui.Outline(cell, 0, 0, step - 4, 22, UiKit.White, 0, 2); ui.Panel(card, 10 + i * step, 177, step - 4, 2, ui.T.Accent); }
            }
        }

        private void DrawSymmetryTile(UiKit.Ui ui, BuildState state)
        {
            bool set = state.HasCenter && state.Orders.Count > 0, on = state.HasCenter && state.Enabled;
            int shown = set ? state.Orders[Mathf.Clamp(state.Order, 0, state.Orders.Count - 1)] : 0;
            string card = ui.Tile(ui.Root, Col(2), Row(0), TileW, TileH, "Symmetry", state.HasCenter ? null : "No center set", "menu.toggle", on);
            var modes = set ? state.Orders : new List<int> { MirrorA, Quad, 2, 4 };
            bool two = modes.Count > 4;         // two rows leave no room for the text
            int columns = two ? (modes.Count + 1) / 2 : 4;
            float w = (206f - (columns - 1) * 4f) / columns, h = two ? 44f : 60f;
            if (state.Pick != null) ui.Text(card, 10, 32, 206, 88, "Hit the foundations of the center with the hammer: one, two triangles, a square of four, or the whole pattern. Then finish here.", 12, ui.T.Muted, TextAnchor.UpperLeft);
            else
            {
                for (int i = 0; i < modes.Count; i++)
                {
                    int mode = modes[i];
                    bool chosen = set && mode == shown;
                    string cell = ui.Pick(card, 10 + i % columns * (w + 4f), 31 + i / columns * (h + 3f), w, h, chosen, set ? "menu.symset " + mode : null);
                    DrawSymmetryShape(ui, cell, state, mode, w, h - 15f, set ? ui.T.Muted : ui.T.FillPressed, !set ? ui.T.FillPressed : chosen && on ? ui.T.Accent : ui.T.Text);
                    ui.Text(cell, 0, h - 16f, w, 14, ModeName(mode), 10, set ? ui.T.Text : ui.T.Faint, TextAnchor.MiddleCenter, UiKit.Strong);
                }
                if (!two) ui.Text(card, 10, 94, 206, 30, set ? state.CenterInfo : "Stand on the center, or hit its foundations with the hammer.", 11, ui.T.Muted);
            }
            if (state.Pick != null) ui.Primary(card, 10, 126, 206, 24, "Finish pattern (" + state.Pick.Count + ")", "menu.center", ui.T.Accent, null, 13);
            else ui.Secondary(card, 10, 126, 206, 24, "SET CENTER", "menu.center", null, 13);
            ui.Secondary(card, 10, 153, 100, 22, "Copy nearby", "menu.copysym", null, 12);
            ui.Danger(card, 116, 153, 100, 22, "Delete", state.HasCenter ? "menu.delete" : null, null, 12);
        }

        // the foundations at the centre from above: one edge and all its copies are marked, the mirror axes dotted
        private static void DrawSymmetryShape(UiKit.Ui ui, string parent, BuildState state, int mode, float w, float h, string line, string mark)
        {
            var v = new List<Vector2>();
            for (int i = 0; i + 1 < state.Shape.Count; i += 2) v.Add(new Vector2(state.Shape[i], state.Shape[i + 1]));
            if (v.Count < 3)       // no center, or one of an older version
            {
                v.Clear();
                int sides = mode == 3 || mode == 6 ? mode : 4;
                for (int i = 0; i < sides; i++) { float angle = (i + (sides == 4 ? 0.5f : 0f)) * 2f * Mathf.PI / sides; v.Add(new Vector2(Mathf.Sin(angle), Mathf.Cos(angle))); }
            }
            float cx = w / 2f, cy = h / 2f + 1f, scale = Mathf.Min((w - 14f) / 2f / v.Max(p => Mathf.Abs(p.x)), (h - 12f) / 2f / v.Max(p => Mathf.Abs(p.y)));
            System.Action<Vector2, Vector2, float, string> draw = (a, b, width, color) => ui.Line(parent, cx + a.x * scale, cy - a.y * scale, cx + b.x * scale, cy - b.y * scale, width, color);
            var ray = new Vector2(0.02f, 1f);       // just right of the axis: the edge there is the marked one
            Vector2 from = Vector2.zero, to = Vector2.zero;
            for (int i = 0; i < v.Count; i++)
            {
                Vector2 a = v[i], b = v[(i + 1) % v.Count], along = b - a;
                draw(a, b, 1.5f, line);
                float turn = Cross(along, ray), t = Mathf.Abs(turn) < 0.0001f ? -1f : -Cross(a, ray) / turn;
                if (t < 0f || t > 1f || (a + along * t).y <= 0f) continue;
                // an edge across the axis is its own mirror image: only its right half
                if (a.x * b.x < -0.01f) { Vector2 middle = a + along * (-a.x / along.x); if (a.x < 0f) a = middle; else b = middle; }
                from = a;
                to = b;
            }
            draw(from, to, 3f, mark);
            foreach (var move in Moves(mode, 0f))
            {
                Vector3 a = move.Of(new Vector3(from.x, 0f, from.y)), b = move.Of(new Vector3(to.x, 0f, to.y));
                draw(new Vector2(a.x, a.z), new Vector2(b.x, b.z), 3f, mark);
            }
            if (mode == MirrorA || mode == Quad) for (float y = 2f; y < h; y += 5f) ui.Panel(parent, cx - 0.5f, y, 1, 2, mark);
            if (mode == MirrorB || mode == Quad) for (float x = 4f; x < w - 4f; x += 5f) ui.Panel(parent, x, cy - 0.5f, 2, 1, mark);
        }

        private void DrawUpgradeTile(UiKit.Ui ui, BuildState state)
        {
            string card = ui.Tile(ui.Root, Col(3), Row(0), TileW, TileH, "Upgrade");
            ui.Switch(card, 10, 32, 206, "Grade hammer", state.GradeHammer, "menu.run bgrade hammer");
            ui.Text(card, 10, 55, 206, 16, "Hold left: your grade. Right: one down", 11, ui.T.Muted);
            GradeOption ask = state.AskGrade > 0 ? FindGrade(state.AskGrade.ToString()) : null;
            if (ask != null)
            {
                ui.Text(card, 10, 78, 206, 60, "All your parts within " + GradeAllRadius + " m become " + GradeName(ask) + ", better ones too?", 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Primary(card, 10, 145, 100, 28, "Change all", "menu.run bgrade all " + state.AskGrade + " force", ui.T.Accent, null, 13);
                ui.Secondary(card, 116, 145, 100, 28, "Cancel", "menu.askgrade 0");
                return;
            }
            ui.Text(card, 10, 80, 206, 18, "CHANGE ALL YOUR PARTS", 11, ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
            int i = 0;
            foreach (var grade in GradeIcons)
            {
                string cell = ui.Pick(card, 10 + i * 52, 101, 50, 72, false, "menu.askgrade " + (int)grade.Key);
                ui.Item(cell, grade.Value, 6, 8, 38);
                ui.Text(cell, 0, 52, 50, 16, new[] { "WOOD", "STONE", "METAL", "HQM" }[i++], 11, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            }
        }

        private static void DrawPowerTile(UiKit.Ui ui, BuildState state)
        {
            string card = ui.Tile(ui.Root, Col(3), Row(1), TileW, TileH, "Electricity", null, "menu.autopower", state.AutoPower);
            int i = 0;
            foreach (var item in new[] { "autoturret", "samsite", "guntrap", "electric.teslacoil", "searchlight", "elevator" })
            {
                string cell = ui.Pick(card, 10 + i % 3 * 70, 32 + i / 3 * 52, 66, 48, state.AutoPower, "menu.autopower");
                ui.Item(cell, item, 13, 4, 40);
                i++;
            }
            ui.Text(card, 10, 138, 206, 38, state.AutoPower ? "What you place runs without wires, loaded with ammo. Lifts get a call button." : "Off: you wire and load everything yourself.", 12, ui.T.Muted);
        }

        // every gun the game allows in an auto turret, by the first word of its name
        private List<string> _turretGuns;
        private static readonly string[][] GunTabs = { new[] { "rifle", "RIFLES" }, new[] { "pistol", "PISTOLS" }, new[] { "smg", "SMG" }, new[] { "misc", "MISC" } };

        private List<string> TurretGuns(string tab)
        {
            if (_turretGuns == null)
                _turretGuns = ItemManager.itemList.Where(d => d.category == ItemCategory.Weapon && d.isRedirectOf == null && !d.hidden &&
                    (GameManager.server.FindPrefab(d.GetComponent<ItemModEntity>()?.entityPrefab?.resourcePath ?? "")?.GetComponent<BaseProjectile>()?.usableByTurret ?? false)).Select(d => d.shortname).OrderBy(n => n).ToList();
            return _turretGuns.Where(n => tab == "misc" ? !GunTabs.Any(t => n.StartsWith(t[0] + ".")) : n.StartsWith(tab + ".")).ToList();
        }

        private void DrawTurretTile(UiKit.Ui ui, BuildState state)
        {
            string card = ui.Tile(ui.Root, Col(0), Row(2), TileW, TileH, "Turret autofill", state.AutoPower ? null : "Needs electricity on");
            ui.Segments(card, 10, 32, 206, 24, GunTabs, state.GunTab, "menu.guntab", 11);
            var guns = TurretGuns(state.GunTab);
            string mine = state.TurretGun?.Name ?? TurretGun;
            for (int i = 0; i < guns.Count && i < 8; i++)
                ui.Item(ui.Pick(card, 10 + i % 4 * 52, 60 + i / 4 * 44, 50, 41, guns[i] == mine, "menu.turretgun " + guns[i]), guns[i], 7, 2, 36);
            ui.Secondary(card, 10, 150, 206, 25, "Use the gun in my hotbar", "menu.turretgun mine", null, 12);
        }

        private static readonly string[][] VehicleItems =       // word of /spawn, item with its picture
        {
            new[] { "mini", "minicopter" }, new[] { "scrapheli", "scraptransportheli" }, new[] { "attackheli", "attackhelicopter" }, new[] { "car", "4module.car" }, new[] { "car2", "2module.car" }, new[] { "motorbike", "motorbike" },
            new[] { "sidecar", "motorbike_sidecar" }, new[] { "bike", "bicycle" }, new[] { "trike", "trike" }, new[] { "snowmobile", "snowmobile" }, new[] { "rowboat", "rowboat" }, new[] { "rhib", "rhib" },
            new[] { "tugboat", "tugboat" }, new[] { "ptboat", "ptboat" }, new[] { "sub", "submarinesolo" }, new[] { "catapult", "catapult" }, new[] { "ram", "batteringram" }, new[] { "siegetower", "siegetower" },
            new[] { "ballista", "ballista.mounted" }, new[] { "kayak", "kayak" }, new[] { "sub2", "submarineduo" }, new[] { "tomaha", "snowmobiletomaha" }, new[] { "sedan", "sedan" }, new[] { "car3", "3module.car" },
        };

        private static void DrawVehicleTile(UiKit.Ui ui, int span)
        {
            float w = span * TileW + (span - 1) * 8.6f;
            string card = ui.Tile(ui.Root, Col(1), Row(2), w, TileH, "Transportation");
            int columns = span == 1 ? 6 : 8, count = columns * 3;
            float step = (w - 16f) / columns;
            for (int i = 0; i < count && i < VehicleItems.Length; i++)
            {
                string cell = ui.Pick(card, 10 + i % columns * step, 32 + i / columns * 39, step - 4, 36, false, "menu.run spawn " + VehicleItems[i][0]);
                if (ItemManager.FindItemDefinition(VehicleItems[i][1]) != null) ui.Item(cell, VehicleItems[i][1], (step - 36) / 2f, 2, 32);
                else ui.Text(cell, 0, 0, step - 4, 36, VehicleItems[i][0], 9, ui.T.Text, TextAnchor.MiddleCenter);
            }
            ui.Secondary(card, 10, 152, (w - 26) / 2f, 24, "BRING IT", "menu.bring", null, 12);
            ui.Danger(card, 16 + (w - 26) / 2f, 152, (w - 26) / 2f, 24, "DESTROY MINE", "menu.run spawn clear", null, 12);
        }

        private static void DrawBoxTile(UiKit.Ui ui)
        {
            string card = ui.Tile(ui.Root, Col(3), Row(2), TileW, TileH, "Boxes and lockers");
            ui.Secondary(card, 10, 32, 206, 25, "Remember what is inside", "menu.run base register", null, 12);
            ui.Secondary(card, 10, 60, 206, 25, "Refill them all", "menu.run base refill", null, 12);
            ui.Secondary(card, 10, 88, 206, 25, "Hammer that empties boxes", "menu.easybox clearbox", null, 12);
            ui.Text(card, 10, 118, 206, 18, "HAMMER THAT FILLS THEM WITH HOTBAR SLOT", 10, ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
            for (int i = 1; i <= 6; i++) ui.Secondary(card, 10 + (i - 1) * 34.6f, 140, 32, 34, i.ToString(), "menu.easybox fill " + i + " 1000", null, 13);
        }

        private void DrawRamboTile(UiKit.Ui ui, BasePlayer player)
        {
            string now;
            _rambo.TryGetValue(player.userID, out now);
            now = now?.Split(' ')[0];
            string card = ui.Tile(ui.Root, Col(2), Row(2), TileW, TileH, "Rambo", null, "menu.run rambo " + (now != null ? "off" : "real"), now != null);
            int i = 0;
            foreach (var type in RocketAmmo)
            {
                if (i == 6) break;
                string cell = ui.Pick(card, 10 + i % 3 * 70, 32 + i / 3 * 52, 66, 48, now == type.Key, "menu.run rambo " + type.Key);
                ui.Item(cell, type.Value, 13, 4, 40);
                i++;
            }
            string c4 = ui.Pick(card, 10, 140, 206, 34, now == "c4", "menu.run rambo c4");
            ui.Item(c4, "explosive.timed", 12, 3, 28);
            ui.Text(c4, 48, 0, 150, 34, "Every shot is a C4", 12, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
        }

        // ---------- auto doors, windows, hatches: put in as soon as the part they fit into is built ----------

        // pictures of what can be put in; the chosen one again = nothing any more
        private static string AutoTile(UiKit.Ui ui, int col, int row, string title, BuildState state, string[] hosts, float high, params string[] items)
        {
            bool on = hosts.Any(h => state.AutoParts.ContainsKey(h));
            string card = ui.Tile(ui.Root, Col(col), Row(row), TileW, TileH, title, null, "menu.auto " + (on ? "off " : "on ") + string.Join(" ", hosts), on);
            int columns = items.Length < 3 ? items.Length : 3;
            float w = (206f - (columns - 1) * 4f) / columns, size = Mathf.Min(high - 6f, w - 8f, 60f);
            for (int i = 0; i < items.Length; i++)
            {
                string host = HostOf(items[i]), chosen;
                bool mine = state.AutoParts.TryGetValue(host, out chosen) && chosen == items[i];
                ui.Item(ui.Pick(card, 10 + i % columns * (w + 4f), 32 + i / columns * (high + 3f), w, high, mine, "menu.auto pick " + items[i]), items[i], (w - size) / 2f, (high - size) / 2f, size);
            }
            return card;
        }

        private static string HostOf(string item) => item.StartsWith("door.hinged.") ? "wall.doorway" : item.StartsWith("door.double.") || item.StartsWith("wall.frame.") ? "wall.frame" :
            item.StartsWith("wall.window.") || item.StartsWith("shutter.") ? "wall.window" : item.StartsWith("floor.") ? "floor.frame" : null;

        private static readonly Dictionary<string, string> AutoDefault = new Dictionary<string, string>
            { { "wall.doorway", "door.hinged.metal" }, { "wall.frame", "wall.frame.garagedoor" }, { "wall.window", "wall.window.bars.metal" }, { "floor.frame", "floor.ladder.hatch" } };

        private static string[] Words(ConsoleSystem.Arg arg) => Enumerable.Range(0, arg.Args == null ? 0 : arg.Args.Length).Select(i => arg.GetString(i)).ToArray();

        [ConsoleCommand("menu.auto")]
        private void ConMenuAuto(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var parts = StateOf(player).AutoParts;
            string what = arg.GetString(0, "");
            foreach (var word in Words(arg).Skip(1))
            {
                string host = what == "pick" ? HostOf(word) : word, now;
                if (host == null || !AutoDefault.ContainsKey(host)) continue;
                if (what == "on") parts[host] = AutoDefault[host];
                else if (what == "off" || parts.TryGetValue(host, out now) && now == word) parts.Remove(host);
                else if (PartPrefab(word) != null) parts[host] = word;
            }
            Refresh(player);
        }

        private static string PartPrefab(string item) => ItemManager.FindItemDefinition(item)?.GetComponent<ItemModDeployable>()?.entityPrefab?.resourcePath;

        // Where it sits in its frame, measured on saved bases: windows 1 m up, everything else at the origin of the part. The hatch
        // of a triangle frame sits in the middle of the triangle.
        private static BaseEntity PutIn(BuildingBlock host, string item, ulong owner)
        {
            bool triangle = host.ShortPrefabName == "floor.triangle.frame";
            string path = PartPrefab(triangle ? item.Replace("floor.", "floor.triangle.") : item);
            if (path == null) return null;
            var at = triangle ? new Vector3(0f, 0f, 0.7f) : host.ShortPrefabName == "wall.window" ? Vector3.up : Vector3.zero;
            var e = GameManager.server.CreateEntity(path, host.transform.TransformPoint(at), host.transform.rotation * Quaternion.Euler(0f, triangle ? 90f : 0f, 0f));
            if (e == null) return null;
            e.OwnerID = owner;
            e.Spawn();
            (e as DecayEntity)?.AttachToBuilding(host.buildingID);
            return e;
        }

        private void AutoPart(Planner planner, BasePlayer player, BuildingBlock host)
        {
            if (host == null || host.IsDestroyed || planner == null || !HasBuffs(player)) return;
            string item;
            if (!StateOf(player).AutoParts.TryGetValue(host.ShortPrefabName.Replace("floor.triangle.", "floor."), out item)) return;
            var e = PutIn(host, item, player.userID);
            // for every plugin it is placed by hand: code lock, symmetric copies, the recording of the base
            if (e != null) Interface.CallHook("OnEntityBuilt", planner, e.gameObject);
        }

        // RCON: every door, window and hatch of the tiles into its frame, high up; each has to sit in it and to stay
        [ConsoleCommand("autoparts.test")]
        private void ConAutoPartsTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var made = new List<BaseEntity>();
            var bad = new List<string>();
            var at = new Vector3(0f, 900f, 60f);
            uint building = BuildingManager.server.NewBuildingID();
            int n = 0;
            foreach (var item in new[] { "door.hinged.wood", "door.hinged.metal", "door.hinged.toptier", "wall.frame.garagedoor", "door.double.hinged.metal", "door.double.hinged.toptier", "wall.window.bars.wood", "wall.window.bars.metal",
                "wall.window.bars.toptier", "wall.window.glass.reinforced", "shutter.metal.embrasure.a", "shutter.metal.embrasure.b", "floor.ladder.hatch", "floor.grill", "3 floor.ladder.hatch", "3 floor.grill" })
            {
                string part = item.TrimStart('3', ' '), host = item[0] == '3' ? "floor.triangle.frame" : HostOf(part);
                var block = GameManager.server.CreateEntity("assets/prefabs/building core/" + host + "/" + host + ".prefab", at + Vector3.right * 6f * n++, Quaternion.Euler(0f, 37f, 0f)) as BuildingBlock;
                if (block == null) { bad.Add(host + " missing"); continue; }
                block.grounded = true;
                block.enableSaving = false;
                block.Spawn();
                block.AttachToBuilding(building);
                made.Add(block);
                var e = PutIn(block, part, 0);
                if (e == null) { bad.Add(item + " not made"); continue; }
                e.enableSaving = false;
                made.Add(e);
                var middle = block.transform.TransformPoint(host == "floor.triangle.frame" ? new Vector3(0f, 0f, 0.87f) : host == "floor.frame" ? Vector3.zero : new Vector3(0f, 1.5f, 0f));
                float off = Vector3.Distance(e.WorldSpaceBounds().position, middle);
                if (off > 0.75f || !(e is DecayEntity) || ((DecayEntity)e).buildingID != building) bad.Add(item + " " + off.ToString("0.00") + " m off");
            }
            timer.Once(3f, () =>
            {
                foreach (var e in made) if (e == null || e.IsDestroyed) bad.Add("one part fell off");
                foreach (var e in made) if (e != null && !e.IsDestroyed) e.Kill();
                Puts("autoparts.test: " + (bad.Count == 0 ? "PASS " + n + " parts" : "FAIL " + string.Join(", ", bad.ToArray())));
            });
        }

        // ---------- grade bar: what you build in, above the hotbar while you hold plan or hammer ----------

        private const string GradeBarUi = "AdminChatCommands.Grade";
        private static readonly string[] GradeWords = { "TWIG", "WOOD", "STONE", "METAL", "HQM" };

        private static bool BuildsWith(Item item) => item != null && (item.info.shortname == "building.planner" || item.info.shortname == "hammer");

        private void GradeBar(BasePlayer player, Item held)
        {
            if (player == null || !player.IsConnected) return;
            if (!BuildsWith(held) || !HasBuffs(player)) { UiKit.Hide(player, GradeBarUi); return; }
            var state = StateOf(player);
            DrawGradeBar(player, state);
            if (BuildKeys == null && NeedsKeyHint(player.userID, state)) base.SendReply(player, KeyHint);
        }

        private const string KeyHint = "<color=#FF6B12>Grade keys are not bound yet.</color> Press F1 and enter once:\n<color=#ffd966>bind rightarrow grade.next</color>\n<color=#ffd966>bind leftarrow grade.prev</color>\nThen the arrow keys change the grade you build in.";
        private readonly HashSet<ulong> _keysHinted = new HashSet<ulong>();

        // the server cannot read binds: once per visit until one of the two commands has come from the player (the bar itself sends grade.set)
        private bool NeedsKeyHint(ulong id, BuildState state) => !state.GradeKeys && _keysHinted.Add(id);

        private void KeyStep(ConsoleSystem.Arg arg, int step)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            if (!state.GradeKeys) { state.GradeKeys = true; SaveBuildStates(); }
            KeyGrade(player, step);
        }

        private void DrawGradeBar(BasePlayer player, BuildState state)
        {
            if (_grades.Count == 0) LoadGradeOptions();
            var chosen = ChosenGrade(state);
            int now = chosen == null ? 0 : (int)chosen.Grade;
            UiKit.Panel(player, GradeBarUi, "Hud", 0.5f, 0f, 0, 88, 372, 72, false, ui =>
            {
                ui.Text(ui.Root, 8, 2, 200, 18, "PLACING  <color=#FF6B12>" + GradeWords[now] + "</color>", 12, ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(ui.Root, 164, 2, 200, 18, "SKIN  <color=#FF6B12>" + (chosen == null || chosen.Skin == 0 ? "DEFAULT" : GradeName(chosen).ToUpperInvariant()) + "</color>", 12, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);
                // clickable while the mouse is free (inventory or chat open)
                for (int i = 0; i < GradeWords.Length; i++) BarCell(ui, i, 0, GradeWords[i], "grade.set " + i, i == now);
                BarCell(ui, 5, 0, "SKIN", "grade.skin", false);
                BarCell(ui, 0, 1, "MENU", "menu.open", false);
                BarCell(ui, 1, 1, "BUILDS", "base.ui tab bases", false);
                BarCell(ui, 2, 1, "PHASES", "base.ui tab phases", false);
                BarCell(ui, 3, 1, "LIST", "base.ui tab checklist", false);
                BarCell(ui, 4, 1, "SETTINGS", "base.ui tab base.settings", false);
                BarCell(ui, 5, 1, "SAVE", "menu.run base quicksave", false);
            }, true);
        }

        private static void BarCell(UiKit.Ui ui, int column, int row, string text, string command, bool on)
        {
            float x = 6 + column * 60.4f, y = 21 + row * 24;
            string c = on ? ui.Panel(ui.Root, x, y, 58, 22, ui.T.Accent) : ui.Tap(ui.Root, x, y, 58, 22, command, ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 0);
            ui.Text(c, 0, 0, 58, 22, text, 11, on ? UiKit.Hex("#160A02") : ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
        }

        // 0 = twig, else the grade with the skin last picked for it
        private static void SetGrade(BuildState state, int grade)
        {
            state.BgradeOn = grade > 0;
            if (grade == 0) return;
            ulong skin;
            state.GradeType = grade;
            state.SkinId = state.Skins.TryGetValue(grade, out skin) ? skin : 0;
        }

        private void StepGrade(BuildState state, int step) => SetGrade(state, Cycle(ChosenGrade(state) == null ? 0 : state.GradeType, step, 0, GradeWords.Length - 1));

        // from a key or the bar; does nothing without plan or hammer in the hand, he would not see what changes
        private bool ChangeGradeOf(BasePlayer player, System.Action<BuildState> change)
        {
            if (player == null || !HasBuffs(player) || !BuildsWith(player.GetActiveItem())) return false;
            if (_grades.Count == 0) LoadGradeOptions();
            change(StateOf(player));
            Refresh(player);
            return true;
        }

        [ConsoleCommand("grade.next")] private void ConGradeNext(ConsoleSystem.Arg arg) => KeyStep(arg, 1);
        [ConsoleCommand("grade.prev")] private void ConGradePrev(ConsoleSystem.Arg arg) => KeyStep(arg, -1);
        [ConsoleCommand("grade.set")] private void ConGradeSet(ConsoleSystem.Arg arg) => ChangeGradeOf(arg.Player(), s => SetGrade(s, Mathf.Clamp(arg.GetInt(0, 0), 0, GradeWords.Length - 1)));
        [ConsoleCommand("grade.skin")] private void ConGradeSkin(ConsoleSystem.Arg arg) => ChangeGradeOf(arg.Player(), StepSkin);

        private void StepSkin(BuildState state)
        {
            var now = ChosenGrade(state);
            if (now == null) return;
            var skins = _skins[now.Grade];
            state.SkinId = state.Skins[(int)now.Grade] = skins[(skins.IndexOf(now) + 1) % skins.Count].Skin;
        }

        // RCON: once around in both directions, and a picked skin is still there afterwards
        [ConsoleCommand("grade.test")]
        private void ConGradeTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            if (_grades.Count == 0) LoadGradeOptions();
            var state = new BuildState { BgradeOn = false };
            string way = "";
            for (int i = 0; i < 5; i++) { StepGrade(state, 1); way += ChosenGrade(state) == null ? 0 : (int)ChosenGrade(state).Grade; }
            for (int i = 0; i < 5; i++) { StepGrade(state, -1); way += ChosenGrade(state) == null ? 0 : (int)ChosenGrade(state).Grade; }
            SetGrade(state, 2);
            StepSkin(state);
            ulong skin = ChosenGrade(state).Skin;
            StepGrade(state, 1);
            StepGrade(state, -1);
            bool kept = ChosenGrade(state).Skin == skin && (skin != 0 || _skins[BuildingGrade.Enum.Stone].Count == 1);
            // the hint: once, again after a new visit, never once the keys were used
            bool hint = NeedsKeyHint(1, state) && !NeedsKeyHint(1, state) && _keysHinted.Remove(1) && NeedsKeyHint(1, state);
            _keysHinted.Remove(1);
            state.GradeKeys = true;
            hint &= !NeedsKeyHint(1, state);
            Puts("grade.test: " + (way == "1234043210" && kept && hint ? "PASS" : "FAIL " + way + " skin kept " + kept + " hint " + hint));
        }

        // ---------- commands of the page ----------

        // The buttons run the chat commands, so each keeps its own checks.
        [ConsoleCommand("menu.run")]
        private void ConMenuRun(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            string name = arg.GetString(0, "");
            var args = Words(arg).Skip(1).ToArray();
            float wait = 0f;
            switch (name)
            {
                case "noclip": CmdNoclip(player, name, args); wait = 0.6f; break;        // his game does it, then tells the server
                case "god": CmdGod(player, name, args); break;
                case "heal": CmdHeal(player, name, args); break;
                case "unlockall": CmdUnlockAll(player, name, args); break;
                case "flyspeed": CmdFlySpeed(player, name, args); break;
                case "clear":
                    // an admin away from the islands: only what is near, not every base of the server
                    if (args.Length > 0 && args[0] == "buildings" && !(Lobby?.Call("BuildPlot", player) is Vector4)) args = args.Concat(new[] { "15" }).ToArray();
                    CmdClear(player, name, args);
                    break;
                case "confirm": CmdConfirm(player, name, args); break;
                case "clearground": CmdClearGround(player, name, args); break;
                case "merge": CmdMerge(player, name, args); break;
                case "doors": CmdDoors(player, name, args); break;
                case "bgrade": StateOf(player).AskGrade = 0; CmdBgrade(player, name, args); break;
                case "spawn": CmdSpawn(player, name, args); break;
                case "rambo": CmdRambo(player, name, args); break;
                case "time": CmdTime(player, name, args); break;
                case "undo": case "redo": BaseManager?.Call(name == "undo" ? "CmdUndo" : "CmdRedo", player, name, args); break;
                case "raise": BaseManager?.Call("CmdRaise", player, name, args); break;
                case "showtc": BaseManager?.Call("CmdShowTc", player, name, args); break;
                case "base": BaseManager?.Call("CmdBase", player, name, args); break;
                default: return;
            }
            if (wait > 0f) timer.Once(wait, () => { if (player != null && UiKit.PageOf(player) == ToolsPage) ShowMenu(player); });
            else if (UiKit.PageOf(player) == ToolsPage) ShowMenu(player);
        }

        [ConsoleCommand("menu.easybox")]
        private void ConMenuEasyBox(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            CloseMenu(player);         // the hammer is for the world behind the menu
            Loadout?.Call("CmdEasyBox", player, "easybox", Words(arg));
        }

        [ConsoleCommand("menu.askgrade")]
        private void ConMenuAskGrade(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            StateOf(player).AskGrade = arg.GetInt(0, 0);
            Refresh(player);
        }

        [ConsoleCommand("menu.symset")]
        private void ConMenuSymSet(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            int at = state.Orders.IndexOf(arg.GetInt(0, 0));
            if (at >= 0) { state.Order = at; state.Enabled = state.HasCenter; }
            Refresh(player);
        }

        [ConsoleCommand("menu.guntab")]
        private void ConMenuGunTab(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            StateOf(player).GunTab = arg.GetString(0, "rifle");
            Refresh(player);
        }

        [ConsoleCommand("menu.turretgun")]
        private void ConMenuTurretGun(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            string name = arg.GetString(0, "");
            // the menu opens with hammer or plan in the hand: the first gun of the hotbar counts, with its attachments
            var kind = name == "mine" ? player.inventory.containerBelt.itemList.OrderBy(i => i.position).Select(KindOf).FirstOrDefault(k => k != null)
                : GunTabs.Any(t => TurretGuns(t[0]).Contains(name)) ? new GunKind { Name = name } : null;
            if (kind == null) SendReply(player, "No gun in your hotbar that works in an auto turret.");
            else SetTurretGun(player, kind);
            Refresh(player);
        }

        [ConsoleCommand("menu.bring")]
        private void ConMenuBring(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var last = SpawnedVehicles().Where(v => v.OwnerID == player.userID).OrderByDescending(v => v.net.ID.Value).FirstOrDefault();
            if (last == null) SendReply(player, "You have no vehicle. Click one to get it.");
            else if (last.AnyMounted()) SendReply(player, "Somebody sits in it.");
            else
            {
                float yaw = player.eyes.rotation.eulerAngles.y;
                last.transform.SetPositionAndRotation(player.transform.position + Quaternion.Euler(0f, yaw, 0f) * Vector3.forward * 6f + Vector3.up * 1.5f, Quaternion.Euler(0f, yaw + 90f, 0f));
                if (last.rigidBody != null) { last.rigidBody.velocity = Vector3.zero; last.rigidBody.angularVelocity = Vector3.zero; }
                last.TransformChanged();
                last.SendNetworkUpdateImmediate();
                SendReply(player, "Here it is.");
            }
            Refresh(player);
        }

        private void OnUiPreview(BasePlayer bot, System.Action<string> snap)
        {
            if (_grades.Count == 0) LoadGradeOptions();
            var state = new BuildState();
            System.Action<string> draw = name => { UiKit.ShowBuild(bot, ToolsPage, false, true, ui => DrawTools(ui, bot, state)); snap(name); };
            draw("tools-empty");
            DrawGradeBar(bot, new BuildState { BgradeOn = false });
            snap("hud-grade-twig");
            DrawGradeBar(bot, new BuildState { GradeType = 2 });
            snap("hud-grade");
            state.BgradeOn = true;
            state.GradeType = (int)BuildingGrade.Enum.Metal;
            foreach (var option in _skins[BuildingGrade.Enum.Metal]) if (PaletteFor(option) != null) state.SkinId = option.Skin;
            state.ContainerColour = 3;
            state.HasCenter = state.Enabled = state.AutoLock = true;
            state.LockCode = "4821";
            state.CenterInfo = "8 foundations: single, single across, quad, 2-way";
            state.Orders.AddRange(new[] { MirrorA, MirrorB, Quad, 2 });
            state.Shape.AddRange(new[] { 0f, 1.5f, 2.6f, 0f, 0f, -1.5f, -2.6f, 0f });
            state.Order = 2;
            state.AutoParts["wall.doorway"] = "door.hinged.metal";
            state.AutoParts["wall.window"] = "shutter.metal.embrasure.a";
            state.AutoParts["floor.frame"] = "floor.ladder.hatch";
            _rambo[bot.userID] = "hv";
            draw("tools");
            state.Shape = new List<float> { 1.5f, 1.5f, 1.5f, -1.5f, -1.5f, -1.5f, -1.5f, 1.5f };
            state.Orders = new List<int> { MirrorA, MirrorB, Quad, 2, 4 };
            draw("tools-square");
            state.Shape = new List<float>();
            for (int i = 0; i < 6; i++) { state.Shape.Add(Mathf.Sin(i * Mathf.PI / 3f) * 3f); state.Shape.Add(Mathf.Cos(i * Mathf.PI / 3f) * 3f); }
            state.Orders = new List<int> { MirrorA, MirrorB, Quad, 2, 3, 6 };
            draw("tools-hexagon");
            // from the main menu here and back: other frame, same cursor
            UiKit.Show(bot, "switch", "play", ui => ui.Header("Main menu", "before"));
            UiKit.ShowBuild(bot, ToolsPage, false, true, ui => DrawTools(ui, bot, state));
            UiKit.Show(bot, "switch", "play", ui => ui.Header("Main menu", "after"));
            snap("tools-switch");
            state.AskGrade = 3;
            _pending[bot.userID] = new PendingClear { Doomed = new List<DecayEntity>(new DecayEntity[1204]), Until = Time.realtimeSinceStartup + 60f };
            bot.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, false);
            draw("tools-guest");
            bot.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);
            _pending.Remove(bot.userID);
            _rambo.Remove(bot.userID);
        }

        private static int Cycle(int value, int delta, int min, int max)
        {
            int range = max - min + 1;
            if (range <= 0) return min;
            return ((value - min + delta) % range + range) % range + min;
        }

        private BasePlayer MenuPlayer(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            return player != null && HasBuffs(player) ? player : null;
        }

        [ConsoleCommand("menu.bgtoggle")]
        private void ConMenuBgToggle(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            state.BgradeOn = !state.BgradeOn;
            if (state.BgradeOn && state.GradeType < 0 && _grades.Count > 0) state.GradeType = (int)_grades[0];
            Refresh(player);
        }

        [ConsoleCommand("menu.gradeset")]
        private void ConMenuGradeSet(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            int grade = arg.GetInt(0, -1);
            if (!_skins.ContainsKey((BuildingGrade.Enum)grade)) return;
            if (state.GradeType != grade) state.SkinId = 0;
            state.GradeType = grade;
            state.BgradeOn = true;
            Refresh(player);
        }

        [ConsoleCommand("menu.skinset")]
        private void ConMenuSkinSet(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            var selected = SelectedGrade(state);
            ulong skin;
            if (selected == null || !ulong.TryParse(arg.GetString(0, ""), out skin)) return;
            foreach (var option in _skins[selected.Grade]) if (option.Skin == skin) state.SkinId = state.Skins[(int)selected.Grade] = skin;
            Refresh(player);
        }

        [ConsoleCommand("menu.colour")]
        private void ConMenuColour(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            var palette = PaletteFor(SelectedGrade(state));
            uint index = (uint)arg.GetInt(0, 0);
            if (palette == null || index < 1 || index > palette.Length) return;
            state.ContainerColour = index;
            Refresh(player);
        }

        [ConsoleCommand("menu.sym")]
        private void ConMenuSym(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            if (state.HasCenter && state.Orders.Count > 0) state.Order = Cycle(state.Order, arg.GetInt(0, 1), 0, state.Orders.Count - 1);
            Refresh(player);
        }

        [ConsoleCommand("menu.toggle")]
        private void ConMenuToggle(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            if (state.HasCenter) state.Enabled = !state.Enabled;
            else SendReply(player, "Set the center first.");
            Refresh(player, state.HasCenter ? "Symmetry " + (state.Enabled ? "on: " + ModeName(state.ActiveOrder) : "off") : null);
        }

        [ConsoleCommand("menu.delete")]
        private void ConMenuDelete(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            state.HasCenter = false;
            state.Enabled = false;
            state.Orders.Clear();
            state.Order = 0;
            Refresh(player);
        }

        // takes over the symmetry of another player whose centre is closest to you (their base, within CopyRange)
        private const float CopyRange = 80f;

        [ConsoleCommand("menu.copysym")]
        private void ConMenuCopySym(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            ulong fromId = 0;
            BuildState from = null;
            float best = CopyRange;
            foreach (var entry in _build)
            {
                if (entry.Key == player.userID || !entry.Value.HasCenter || entry.Value.Orders.Count == 0) continue;
                float d = Dist2D(entry.Value.Center, player.transform.position);
                if (d >= best) continue;
                best = d;
                from = entry.Value;
                fromId = entry.Key;
            }
            if (from == null) { SendReply(player, "No symmetry within " + CopyRange + " m."); return; }
            var state = StateOf(player);
            state.Pick = null;
            state.Center = from.Center;
            state.CenterInfo = from.CenterInfo;
            state.Orders = new List<int>(from.Orders);
            state.Order = Mathf.Clamp(from.Order, 0, from.Orders.Count - 1);
            state.Axis = from.Axis;
            state.Shape = new List<float>(from.Shape);
            state.HasCenter = true;
            state.Enabled = true;
            var owner = BasePlayer.FindByID(fromId) ?? BasePlayer.FindSleeping(fromId);
            SendReply(player, "Symmetry copied from " + (owner != null ? owner.displayName : fromId.ToString()) + ": " + ModeName(state.ActiveOrder) + ".");
            Refresh(player);
        }

        [ConsoleCommand("menu.center")]
        private void ConMenuCenter(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            if (state.Pick == null)
            {
                state.Pick = new HashSet<BuildingBlock>();
                CloseMenu(player);
                SendReply(player, "Hit the symmetric foundations with the hammer (again = deselect). " +
                    "Then press Finish pattern in the menu. With no selection, the whole base around you counts.");
                return;
            }
            var pick = state.Pick;
            state.Pick = null;
            pick.RemoveWhere(f => f == null || f.IsDestroyed);
            SetCenter(player, state, pick.Count > 0 ? pick : null);
            Refresh(player);
        }

        [ConsoleCommand("menu.open")]
        private void ConMenuOpen(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player != null && IsBuffAllowed(player)) ShowMenu(player);
        }

        [ConsoleCommand("menu.close")]
        private void ConMenuClose(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player != null) CloseMenu(player);
        }

        private void CloseMenu(BasePlayer player)
        {
            if (UiKit.PageOf(player) == ToolsPage) UiKit.Close(player);
        }

        [ConsoleCommand("menu.autolock")]
        private void ConMenuAutoLock(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            state.AutoLock = !state.AutoLock;
            Refresh(player, "Auto code lock " + (state.AutoLock ? "on" : "off"));
        }

        [ConsoleCommand("menu.middle")]
        private void ConMenuMiddle(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            StateOf(player).MiddleMenu = !StateOf(player).MiddleMenu;
            Refresh(player);
        }

        [ConsoleCommand("menu.autopower")]
        private void ConMenuAutoPower(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            state.AutoPower = !state.AutoPower;
            Refresh(player, "Electricity " + (state.AutoPower ? "on" : "off"));
        }

        // ---------- auto power: electrics run without wiring; turrets get a Python and ammo, SAM sites and shotgun traps ammo ----------
        // Nobody is on the turret list, not even you: like a shotgun trap, the turret spares whoever is
        // authorised on the TC of its building.

        private const float PowerInterval = 5f;
        private const string TurretGun = "pistol.python";
        private readonly HashSet<ulong> _powered = new HashSet<ulong>();

        private void AutoPower(BasePlayer player, BaseEntity e)
        {
            if (e == null || e.IsDestroyed || e.net == null) return;
            if (e is GunTrap) { _powered.Add(e.net.ID.Value); Refill(e); return; }
            var io = e as IOEntity;
            // computer station, electric furnace, shutter frame...: the power socket is a part of its own below it
            if (io == null) { foreach (var socket in e.children.OfType<IOEntity>().ToList()) PowerUp(socket); return; }
            var turret = io as AutoTurret;
            if (turret != null)
            {
                turret.authorizedPlayers.Clear();
                if (turret.inventory.GetSlot(0) == null) GiveGun(turret, player != null ? StateOf(player).TurretGun : null);
            }
            if (turret != null || io is SamSite) _powered.Add(io.net.ID.Value);
            Refill(io);
            PowerUp(io);
            // the turret first unloads and reloads the new gun, which keeps one slot busy
            if (turret != null) timer.Once(2f, () => { if (turret != null && !turret.IsDestroyed) Refill(turret); });
        }

        // called by BaseManager: the electrics of a loaded base count as placed by the one who loads it
        private void PowerLoaded(BasePlayer player, List<BaseEntity> parts)
        {
            if (!HasBuffs(player) || !StateOf(player).AutoPower) return;
            foreach (var e in parts) if (!(e is DoorManipulator) && e.net != null && !_powered.Contains(e.net.ID.Value)) AutoPower(player, e);
        }

        private static void GiveGun(AutoTurret turret, GunKind kind)
        {
            var gun = ItemManager.CreateByName(kind?.Name ?? TurretGun, 1, kind?.Skin ?? 0);
            if (gun == null) return;
            if (kind != null)
                foreach (var name in kind.Mods)
                {
                    var mod = ItemManager.CreateByName(name, 1);
                    if (mod != null && (gun.contents == null || !mod.MoveToContainer(gun.contents))) mod.Remove();
                }
            var weapon = gun.GetHeldEntity() as BaseProjectile;
            var ammo = kind?.Ammo != null ? ItemManager.FindItemDefinition(kind.Ammo) : null;
            if (weapon != null && ammo != null) weapon.primaryMagazine.ammoType = ammo;
            if (!gun.MoveToContainer(turret.inventory, 0)) { gun.Remove(); return; }
            turret.UpdateAttachedWeapon();
        }

        // the gun in the hand, with its attachments and the ammo in it, into every auto turret of the island and into later ones
        [ChatCommand("autoturretgun")]
        private void CmdAutoTurretGun(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            GunKind kind = null;
            if (args.Length == 0)
            {
                var item = player.GetActiveItem();
                kind = KindOf(item);
                if (kind == null) { SendReply(player, "Hold a gun that works in an auto turret.  <color=#ffd966>/autoturretgun reset</color>  Python again"); return; }
            }
            else if (args[0].ToLowerInvariant() != "reset") { SendReply(player, "<color=#ffd966>/autoturretgun</color>  every auto turret gets the gun in your hand and its ammo  ·  <color=#ffd966>/autoturretgun reset</color>  Python again"); return; }
            SetTurretGun(player, kind);
        }

        private void SetTurretGun(BasePlayer player, GunKind kind)
        {
            StateOf(player).TurretGun = kind;
            SaveBuildStates();
            var plot = Lobby?.Call("BuildPlot", player);
            Vector3 at = plot is Vector4 ? (Vector3)(Vector4)plot : player.transform.position;
            float reach = plot is Vector4 ? IslandReach : 60f;
            int n = 0;
            foreach (var turret in BaseNetworkable.serverEntities.OfType<AutoTurret>().Where(t => t.OwnerID != 0 && !t.IsDestroyed && Dist2D(t.transform.position, at) <= reach && (plot is Vector4 || t.OwnerID == player.userID)).ToList()) { SwapGun(turret, kind); n++; }
            string name = ItemManager.FindItemDefinition(kind?.Name ?? TurretGun).displayName.english;
            SendReply(player, "Auto turrets now get: <color=#ffd966>" + name + "</color>" + (kind?.Ammo != null ? " with " + ItemManager.FindItemDefinition(kind.Ammo).displayName.english : "") + ". " + n + (n == 1 ? " turret" : " turrets") + " here changed.");
        }

        private static GunKind KindOf(Item item)
        {
            var weapon = item?.GetHeldEntity() as BaseProjectile;
            if (weapon == null || !weapon.usableByTurret) return null;
            return new GunKind { Name = item.info.shortname, Skin = item.skin, Ammo = weapon.primaryMagazine.ammoType?.shortname, Mods = item.contents != null ? item.contents.itemList.Select(x => x.info.shortname).ToList() : new List<string>() };
        }

        private void SwapGun(AutoTurret turret, GunKind kind)
        {
            turret.inventory.Clear();
            ItemManager.DoRemoves();
            turret.UpdateAttachedWeapon();
            GiveGun(turret, kind);
            Refill(turret);
            timer.Once(2f, () => { if (turret != null && !turret.IsDestroyed) Refill(turret); });
        }

        // ---------- lift shafts: a call button on every floor, wired to its call input ----------

        private readonly HashSet<Elevator> _elevators = new HashSet<Elevator>();   // with a call button

        private static PressButton ButtonOf(Elevator e) => e.children.OfType<PressButton>().FirstOrDefault(b => !b.IsDestroyed);

        // the side of the shaft its button is on
        private static Vector3 ButtonSide(Elevator e) => NearestAxis(e, ButtonOf(e).transform.forward);

        private static Vector3 NearestAxis(Elevator e, Vector3 to)
        {
            var t = e.transform;
            return new[] { t.forward, -t.forward, t.right, -t.right }.OrderByDescending(a => Vector3.Dot(a, to)).First();
        }

        // side: given for symmetric copies; else like the floor below, else where the player stands
        private void CallButton(BasePlayer player, Elevator e, Vector3 side = default(Vector3))
        {
            if (e == null || e.IsDestroyed || e.IsStatic || ButtonOf(e) != null) return;
            if (side == Vector3.zero)
            {
                var below = _elevators.FirstOrDefault(x => x != null && !x.IsDestroyed && (x.transform.position + Vector3.up * x.FloorHeight - e.transform.position).sqrMagnitude < 0.1f);
                if (below != null && ButtonOf(below) != null) side = ButtonSide(below);
                else
                {
                    Vector3 away = player.transform.position - e.transform.position;
                    away.y = 0f;
                    side = NearestAxis(e, away.magnitude > 1.2f ? away : -player.eyes.HeadForward());
                }
            }
            var button = GameManager.server.CreateEntity(ItemManager.FindItemDefinition("electric.button").GetComponent<ItemModDeployable>().entityPrefab.resourcePath, ButtonSpot(e, side), Quaternion.LookRotation(side)) as PressButton;
            if (button == null) return;
            button.OwnerID = e.OwnerID;
            button.enableSaving = e.enableSaving;
            button.SetParent(e, true);
            button.Spawn();
            // it hangs on the shaft, not on the wall behind it
            UnityEngine.Object.Destroy(button.GetComponent<DestroyOnGroundMissing>());
            UnityEngine.Object.Destroy(button.GetComponent<GroundWatch>());
            button.ConnectTo(e, 0, 0);
            PowerUp(button);
            _elevators.Add(e);
        }

        // at hand height beside the opening, on whatever is there: the shaft itself or the wall in front of it
        private static Vector3 ButtonSpot(Elevator e, Vector3 side)
        {
            Vector3 across = Vector3.Cross(Vector3.up, side), from = e.transform.position + Vector3.up * 1.2f + side * 2.3f;
            int mask = LayerMask.GetMask("Construction", "Deployed", "Transparent");
            foreach (float x in new[] { 1.25f, -1.25f, 1.35f, -1.35f })
                foreach (var hit in Physics.RaycastAll(from + across * x, -side, 1.2f, mask, QueryTriggerInteraction.Ignore).OrderBy(h => h.distance))
                {
                    var on = hit.GetEntity();
                    if (Vector3.Dot(hit.normal, side) > 0.8f && (on == e || on is BuildingBlock)) return hit.point;
                }
            return e.transform.position + Vector3.up * 1.2f + side * 1.5f + across * 1.25f;
        }

        private void MoveButton(Elevator e)
        {
            var button = e != null && !e.IsDestroyed ? ButtonOf(e) : null;
            if (button == null) { _elevators.Remove(e); return; }
            var spot = ButtonSpot(e, ButtonSide(e));
            if (Vector3.Distance(spot, button.transform.position) < 0.03f) return;
            button.transform.position = spot;
            button.SendNetworkUpdateImmediate();
        }

        // the lift is no child of the shaft
        private static float LiftHeight(Elevator top) => BaseNetworkable.serverEntities.OfType<ElevatorLift>().Where(l => Dist2D(l.transform.position, top.transform.position) < 0.5f).Select(l => l.transform.position.y).DefaultIfEmpty(-1f).First();

        // RCON: a shaft with three floors has power and a button per floor that brings the lift; a turret takes over a gun
        [ConsoleCommand("lift.test")]
        private void CcLiftTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            var at = new Vector3(0f, 760f, -1300f);
            var made = new List<BaseEntity>();
            System.Func<string, Vector3, float, BaseEntity> put = (path, p, yaw) =>
            {
                var e = GameManager.server.CreateEntity(path, p, Quaternion.Euler(0f, yaw, 0f));
                e.enableSaving = false;
                if (e is StabilityEntity) ((StabilityEntity)e).grounded = true;
                e.Spawn();
                made.Add(e);
                return e;
            };
            System.Func<string, string> item = n => ItemManager.FindItemDefinition(n).GetComponent<ItemModDeployable>().entityPrefab.resourcePath;
            ((DecayEntity)put(FoundationPrefab, at, 0f)).AttachToBuilding(BuildingManager.server.NewBuildingID());
            var shaft = new List<Elevator>();
            for (int i = 0; i < 3; i++)
            {
                var e = (Elevator)put(item("elevator"), at + Vector3.up * (3f * i), 0f);
                e.OnDeployed(null, null, null);
                AutoPower(null, e);
                Physics.SyncTransforms();
                CallButton(null, e, i == 0 ? Vector3.forward : Vector3.zero);
                shaft.Add(e);
            }
            var top = shaft[2];
            if (!top.IsTop || top.Floor != 2) problems.Add("floors " + string.Join(",", shaft.Select(x => x.Floor + (x.IsTop ? "t" : ""))));
            if (!shaft.All(x => x.IsPowered() && ButtonOf(x) != null)) problems.Add("power or buttons missing");
            float z = ButtonOf(shaft[0]).transform.position.z - at.z;
            var wall = put("assets/prefabs/building core/wall.doorway/wall.doorway.prefab", at + new Vector3(0f, 0f, 1.5f), 90f);
            Physics.SyncTransforms();
            foreach (var x in shaft) MoveButton(x);
            float z2 = ButtonOf(shaft[0]).transform.position.z - at.z;
            if (z2 < z + 0.02f) problems.Add("the button stays inside the wall: " + z + " then " + z2);
            var gun = ItemManager.CreateByName("rifle.ak", 1);
            ItemManager.CreateByName("weapon.mod.holosight", 1).MoveToContainer(gun.contents);
            ((BaseProjectile)gun.GetHeldEntity()).primaryMagazine.ammoType = ItemManager.FindItemDefinition("ammo.rifle.hv");
            var turret = (AutoTurret)put(item("autoturret"), at + Vector3.right * 20f, 0f);
            AutoPower(null, turret);
            SwapGun(turret, KindOf(gun));
            gun.Remove();
            var sockets = new[] { "computerstation", "electric.furnace" }.Select((n, i) => put(item(n), at + Vector3.right * (30f + 10f * i), 0f)).ToList();
            foreach (var e in sockets) AutoPower(null, e);
            timer.Once(1f, () => ButtonOf(shaft[0]).Press());
            timer.Once(9f, () =>
            {
                float down = LiftHeight(top) - at.y;
                if (Mathf.Abs(down - 1f) > 0.3f) problems.Add("called to floor 0 the lift is at " + down);
                ButtonOf(shaft[1]).Press();
                foreach (var e in sockets) if (!e.children.OfType<IOEntity>().Any(x => x.IsPowered())) problems.Add(e.ShortPrefabName + " has no power");
                var weapon = turret.GetAttachedWeapon();
                string has = string.Join(", ", turret.inventory.itemList.Select(x => x.amount + " " + x.info.shortname));
                if (weapon == null || weapon.ShortPrefabName != "ak47u.entity" || weapon.primaryMagazine.contents != weapon.primaryMagazine.capacity || weapon.primaryMagazine.ammoType.shortname != "ammo.rifle.hv" || turret.inventory.itemList.Any(x => x.info.shortname != "rifle.ak" && x.info.shortname != "ammo.rifle.hv") || turret.inventory.itemList.Count != turret.inventory.capacity || turret.inventory.GetSlot(0).contents.itemList.Count != 1)
                    problems.Add("turret " + (weapon == null ? "without gun" : weapon.ShortPrefabName + " " + weapon.primaryMagazine.contents + "/" + weapon.primaryMagazine.capacity) + ": " + has);
            });
            timer.Once(15f, () =>
            {
                float up = LiftHeight(top) - at.y;
                if (Mathf.Abs(up - 4f) > 0.3f) problems.Add("called to floor 1 the lift is at " + up);
                foreach (var e in made) if (e != null && !e.IsDestroyed) e.Kill();
                if (LiftHeight(top) != -1f || BaseNetworkable.serverEntities.OfType<PressButton>().Any(b => Vector3.Distance(b.transform.position, at) < 15f)) problems.Add("lift or buttons left behind");
                Puts("lift.test: " + (problems.Count == 0 ? "PASS, button " + z.ToString("0.00") + " then " + z2.ToString("0.00") + " m from the middle" : "FAIL " + string.Join("; ", problems)));
            });
        }

        // full magazine and every free slot full of the right ammo
        private static void Refill(BaseEntity e)
        {
            var turret = e as AutoTurret;
            var inv = (e as IItemContainerEntity)?.inventory;
            ItemDefinition ammo = (e as SamSite)?.ammoType ?? (e as GunTrap)?.ammoType;
            if (turret != null)
            {
                var weapon = turret.GetAttachedWeapon();
                if (weapon == null) return;
                weapon.primaryMagazine.contents = weapon.primaryMagazine.capacity;
                ammo = weapon.primaryMagazine.ammoType;
            }
            if (inv == null || ammo == null) return;
            for (int slot = turret != null ? 1 : 0; slot < inv.capacity; slot++)
            {
                var item = inv.GetSlot(slot);
                if (item == null)
                {
                    var stack = ItemManager.Create(ammo, ammo.stackable);
                    if (!stack.MoveToContainer(inv, slot)) stack.Remove();
                }
                else if (item.info == ammo && item.amount < ammo.stackable) { item.amount = ammo.stackable; item.MarkDirty(); }
            }
            if (turret != null) { turret.UpdateAttachedWeapon(); turret.UpdateTotalAmmo(); }
            e.SendNetworkUpdate();
        }

        // what was filled for free is gone with it instead of lying on the ground
        private void OnEntityDeath(BaseCombatEntity entity, HitInfo info) => EmptyFilled(entity);
        private void OnEntityKill(BaseNetworkable entity) => EmptyFilled(entity);

        private void EmptyFilled(BaseNetworkable entity)
        {
            if (_powered.Count == 0 || !(entity is AutoTurret || entity is SamSite || entity is GunTrap) || entity.net == null || !_powered.Contains(entity.net.ID.Value)) return;
            ((IItemContainerEntity)entity).inventory?.Clear();
        }

        // RCON: turret, SAM site and shotgun trap are full after placing and leave nothing behind, killed or shot
        [ConsoleCommand("trap.test")]
        private void CcTrapTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var at = new Vector3(0f, 780f, -460f);
            var all = new List<BaseCombatEntity>();
            foreach (var name in new[] { "guntrap", "guntrap", "autoturret", "autoturret", "samsite", "samsite" })
            {
                var e = GameManager.server.CreateEntity(ItemManager.FindItemDefinition(name).GetComponent<ItemModDeployable>().entityPrefab.resourcePath, at + Vector3.right * (all.Count * 20f)) as BaseCombatEntity;
                e.enableSaving = false;
                e.Spawn();
                AutoPower(null, e);
                all.Add(e);
            }
            timer.Once(3f, () =>
            {
                for (int i = 0; i < all.Count; i++)
                {
                    var e = all[i];
                    var where = e.transform.position;
                    var inv = ((IItemContainerEntity)e).inventory;
                    int slots = inv.capacity;
                    string content = string.Join(", ", inv.itemList.Select(x => x.amount + " " + x.info.shortname));
                    bool full = inv.itemList.Count == slots && inv.itemList.All(x => x.info.stackable == 1 || x.amount == x.info.stackable);
                    if (i % 2 == 1) e.Die(); else e.Kill();
                    var left = new List<BaseEntity>();
                    foreach (var n in BaseNetworkable.serverEntities) if ((n is DroppedItem || n is DroppedItemContainer) && Vector3.Distance(n.transform.position, where) < 9f) left.Add((BaseEntity)n);
                    Puts("trap.test: " + (full && left.Count == 0 ? "PASS " : "FAIL ") + e.ShortPrefabName + (i % 2 == 1 ? " shot" : " removed") + ": " + content + " in " + slots + " slots, left behind " + left.Count);
                    foreach (var one in left) one.Kill();
                }
            });
        }

        private static void PowerUp(IOEntity io)
        {
            if (io.inputs == null || io.inputs.Length == 0 || io.IsPowered()) return;
            if (io is Elevator)
            {
                // inputs 0 and 1 call the lift, 2 is the power
                if (io.inputs[2].connectedTo.Get(true) == null && Interface.CallHook("OnAutoPower", io) == null) io.UpdateFromInput(10, 2);
                return;
            }
            foreach (var slot in io.inputs) if (slot.connectedTo.Get(true) != null) return;
            if (Interface.CallHook("OnAutoPower", io) != null) return;      // a raid room with realistic electricity
            io.UpdateFromInput(Mathf.Max(io.ConsumptionAmount(), 1) + 10, 0);
        }

        // keeps them powered; with infinite ammo they are topped up again
        private void PowerTick()
        {
            if (_powered.Count == 0) return;
            foreach (ulong id in _powered.ToList())
            {
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity;
                if (e == null || e.IsDestroyed) { _powered.Remove(id); continue; }
                if (e is IOEntity) PowerUp((IOEntity)e);
                var owner = BasePlayer.FindAwakeOrSleepingByID(e.OwnerID);
                if (owner != null && InfiniteAmmo(owner)) Refill(e);
            }
        }

        private object CanBeTargeted(BaseCombatEntity target, MonoBehaviour behaviour)
        {
            var turret = behaviour as AutoTurret;
            var player = target as BasePlayer;
            if (turret == null || player == null || turret.net == null || !_powered.Contains(turret.net.ID.Value)) return null;
            var tc = turret.GetBuildingPrivilege();
            return tc != null && tc.IsAuthed(player) ? (object)false : null;
        }

        // ---------- auto-lock: doors get a code lock with your code, and so does every code lock you place ----------

        private const string CodeLockPrefab = "assets/prefabs/locks/keypad/lock.code.prefab";

        private void OnItemDeployed(Deployer deployer, BaseEntity entity, BaseEntity slotEntity)
        {
            var player = deployer != null ? deployer.GetOwnerPlayer() : null;
            if (!HasBuffs(player) || !StateOf(player).AutoLock) return;
            var codeLock = slotEntity as CodeLock;
            if (codeLock != null) NextTick(() => { if (codeLock != null && !codeLock.IsDestroyed) ApplyCode(player, codeLock); });
            else if (entity is Door) NextTick(() => AutoLockDoor(player, entity));
        }

        private void AutoLockDoor(BasePlayer player, BaseEntity door)
        {
            if (door == null || door.IsDestroyed || !door.HasSlot(BaseEntity.Slot.Lock) || door.GetSlot(BaseEntity.Slot.Lock) != null) return;
            var codeLock = GameManager.server.CreateEntity(CodeLockPrefab, Vector3.zero, Quaternion.identity) as CodeLock;
            if (codeLock == null) return;
            codeLock.OwnerID = player.userID;
            codeLock.SetParent(door, door.GetSlotAnchorName(BaseEntity.Slot.Lock));
            codeLock.Spawn();
            door.SetSlot(BaseEntity.Slot.Lock, codeLock);
            ApplyCode(player, codeLock);
        }

        // sets your code, puts you and your team on the lock and locks it: it opens for you without typing
        private void ApplyCode(BasePlayer player, CodeLock codeLock)
        {
            var state = StateOf(player);
            if (state.LockCode.Length != 4)
            {
                state.LockCode = UnityEngine.Random.Range(0, 10000).ToString("0000");
                SaveBuildStates();
                SendReply(player, "Auto-lock: your code is " + state.LockCode + " (also shown in the build menu).");
            }
            codeLock.code = state.LockCode;
            codeLock.hasCode = true;
            if (!codeLock.whitelistPlayers.Contains(player.userID)) codeLock.whitelistPlayers.Add(player.userID);
            if (player.Team != null)
                foreach (var member in player.Team.members)
                    if (!codeLock.whitelistPlayers.Contains(member)) codeLock.whitelistPlayers.Add(member);
            codeLock.SetFlag(BaseEntity.Flags.Locked, true);
            codeLock.SendNetworkUpdate();
        }

        // ---------- symmetry analysis ----------

        private static bool IsFoundation(BuildingBlock block)
        {
            return block != null && !block.IsDestroyed && block.ShortPrefabName.StartsWith("foundation") && !block.ShortPrefabName.Contains("steps");
        }

        // centre of a foundation: the mean of its corner sockets (triangle pivots sit on an edge, not the centre)
        private static Vector3 FoundationCenter(BuildingBlock block)
        {
            var sockets = block.blockDefinition != null ? block.blockDefinition.allSockets : null;
            if (sockets == null) return block.transform.position;
            Vector3 sum = Vector3.zero;
            int count = 0;
            foreach (var socket in sockets)
            {
                if (socket.socketName == null || !socket.socketName.Contains("/corner/")) continue;
                sum += socket.position;
                count++;
            }
            if (count == 0) return block.transform.position;
            Vector3 local = sum / count;
            local.y = 0f;
            return block.transform.TransformPoint(local);
        }

        private void SetCenter(BasePlayer player, BuildState state, HashSet<BuildingBlock> pick = null)
        {
            state.HasCenter = false;
            state.Enabled = false;
            state.Orders.Clear();
            state.Order = 0;

            var nearby = new List<BuildingBlock>();
            BuildingBlock anchor = null;
            if (pick != null) foreach (var f in pick) { anchor = f; break; }
            else
            {
                Vis.Entities(player.transform.position, CenterSearchRadius, nearby, LayerMask.GetMask("Construction"));
                foreach (var block in nearby)
                    if (IsFoundation(block) && (anchor == null || Dist2D(block.transform.position, player.transform.position) < Dist2D(anchor.transform.position, player.transform.position)))
                        anchor = block;
            }
            if (anchor == null)
            {
                SendReply(player, "No foundation found nearby.");
                return;
            }

            var building = anchor.GetBuilding();
            var foundations = new List<BuildingBlock>();
            if (pick != null) foundations.AddRange(pick);
            else if (building != null) foreach (var block in building.buildingBlocks) if (IsFoundation(block)) foundations.Add(block);
            if (pick == null)      // arms that do not touch the core are buildings of their own, but part of the same symmetry
            {
                var own = new List<BuildingBlock>();
                Vis.Entities(anchor.transform.position, MergeRadius, own, LayerMask.GetMask("Construction"));
                foreach (var block in own) if (block != null && !block.IsDestroyed && block.OwnerID == player.userID && IsFoundation(block) && !foundations.Contains(block)) foundations.Add(block);
            }
            if (foundations.Count == 0) foundations.Add(anchor);
            var centers = new List<Vector3>(foundations.Count);
            foreach (var f in foundations) centers.Add(FoundationCenter(f));

            // candidate centres: foundation centres plus every socket (corners and edge midpoints) near the player
            // with a picked pattern: all of its sockets, nearest to the pattern's centroid first (the player may stand anywhere)
            Vector3 aim = player.transform.position;
            if (pick != null)
            {
                aim = Vector3.zero;
                foreach (var c in centers) aim += c;
                aim /= centers.Count;
            }
            var candidates = new List<Vector3>();
            if (pick != null) candidates.Add(aim);
            for (int i = 0; i < foundations.Count; i++)
            {
                if (pick == null && Dist2D(centers[i], player.transform.position) > CenterSearchRadius) continue;
                candidates.Add(centers[i]);
                var sockets = foundations[i].blockDefinition != null ? foundations[i].blockDefinition.allSockets : null;
                if (sockets == null) continue;
                foreach (var socket in sockets) candidates.Add(foundations[i].transform.TransformPoint(socket.position));
            }
            candidates.Sort((a, b) => Dist2D(a, aim).CompareTo(Dist2D(b, aim)));

            FindCenter(state, foundations, candidates, anchor.transform.position.y, player.eyes.rotation.eulerAngles.y);

            if (!state.HasCenter)
            {
                SendReply(player, pick != null ? "The selected foundations are not symmetric. Press Set symmetry and pick again."
                    : "The base is not symmetric around this point. Stand closer to the center.");
                return;
            }
            state.CenterInfo = string.Format("{0} foundations: {1}", foundations.Count, ModeList(state.Orders));
            player.SendConsoleCommand("ddraw.sphere", 15f, Color.green, state.Center + Vector3.up * 0.3f, 0.35f);
            if (state.Orders.Contains(MirrorA))
            {
                Vector3 along = Quaternion.Euler(0f, state.Axis, 0f) * Vector3.forward * 8f, low = state.Center + Vector3.up * 0.3f;
                player.SendConsoleCommand("ddraw.line", 15f, Color.green, low - along, low + along);
            }
            SendReply(player, "Center set. Symmetry: " + ModeList(state.Orders));
        }

        private const float MergeRadius = 40f;

        // copies made by older versions were glued to the building of the original: sort everything here by what really touches
        [ChatCommand("merge")]
        private void CmdMerge(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            var result = BaseManager?.Call("RegroupAround", player.transform.position, MergeRadius) as string;
            SendReply(player, result ?? "BaseManager is not loaded.");
        }

        // world corners of a foundation (each corner socket appears twice, so deduplicate)
        private static List<Vector3> FoundationCorners(BuildingBlock block)
        {
            var result = new List<Vector3>();
            var sockets = block.blockDefinition != null ? block.blockDefinition.allSockets : null;
            if (sockets == null) return result;
            foreach (var socket in sockets)
            {
                if (socket.socketName == null || !socket.socketName.Contains("/corner/")) continue;
                Vector3 p = block.transform.TransformPoint(new Vector3(socket.position.x, 0f, socket.position.z));
                bool known = false;
                foreach (var q in result) if (Dist2D(p, q) < 0.05f) { known = true; break; }
                if (!known) result.Add(p);
            }
            return result;
        }

        // The nearest candidate the base is symmetric around wins; this snaps small standing offsets. look: of several mirror axes the
        // one the player looks along becomes the first. False: neither turned nor mirrored it fits.
        private static bool FindCenter(BuildState state, List<BuildingBlock> foundations, List<Vector3> candidates, float height, float look)
        {
            var centers = foundations.Select(FoundationCenter).ToList();
            var corners = foundations.Select(FoundationCorners).ToList();
            // a base symmetric around a point has its foundation centroid exactly there; the socket candidate
            // may be off by up to the tolerance, which would shift every copy and leave roofs hanging
            Vector3 exact = centers.Aggregate(Vector3.zero, (a, b) => a + b) / centers.Count;
            Vector3 chosen = exact;         // and on every mirror axis too, so without a turn it is the centre as well
            var orders = new List<int>();
            foreach (var candidate in candidates)
            {
                orders = SymmetryOrders.Where(n => Fits(candidate, Turned(360f / n), foundations, centers, corners)).ToList();
                if (orders.Count == 0) continue;
                chosen = Dist2D(exact, candidate) < SymmetryTolerance ? exact : candidate;
                break;
            }
            float axis;
            bool across, mirrored = FindAxis(chosen, foundations, centers, corners, look, out axis, out across);
            if (mirrored) orders.InsertRange(0, across ? new[] { MirrorA, MirrorB, Quad } : new[] { MirrorA });
            if (orders.Count == 0) return false;
            state.HasCenter = state.Enabled = true;
            state.Center = new Vector3(chosen.x, height, chosen.z);
            state.Orders = orders;
            state.Order = orders.Count - 1;
            state.Axis = mirrored ? axis : foundations[0].transform.eulerAngles.y;
            state.Shape = ShapeOf(state, centers, corners);
            return true;
        }

        // Mirror axes run along the edges of a square, else in the steps of triangles (a rhombus of two: its diagonals). One with a
        // second axis square to it is better, that gives the quad.
        private static bool FindAxis(Vector3 center, List<BuildingBlock> foundations, List<Vector3> centers, List<List<Vector3>> corners, float look, out float axis, out bool across)
        {
            axis = 0f;
            across = false;
            foreach (bool edges in new[] { true, false })
            {
                float best = float.MaxValue;
                // the exact yaw counts, rounding it would shift copies far out
                var yaws = foundations.Where(b => !edges || b.ShortPrefabName == "foundation").Select(b => Mathf.Repeat(b.transform.eulerAngles.y, edges ? 90f : 15f)).GroupBy(y => Mathf.RoundToInt(y * 2f)).Select(g => g.First());
                foreach (float yaw in yaws)
                    for (float a = yaw; a < 180f; a += edges ? 90f : 15f)
                    {
                        if (!Fits(center, Mirrored(a), foundations, centers, corners)) continue;
                        bool two = Fits(center, Mirrored(a + 90f), foundations, centers, corners);
                        float off = Mathf.Abs(Mathf.DeltaAngle(a, look));
                        off = Mathf.Min(off, 180f - off) + (two ? 0f : 1000f);
                        if (off >= best) continue;
                        best = off;
                        axis = Mathf.Abs(Mathf.DeltaAngle(a, look)) > 90f ? a + 180f : a;       // up in the pictures = ahead of him
                        across = two;
                    }
                if (best < float.MaxValue) return true;
            }
            return false;
        }

        // the symmetry holds when the move takes every foundation exactly onto one of the same kind, corners included:
        // a lone triangle turned by 60° keeps its centre but not its corners, so it only allows 3x
        private static bool Fits(Vector3 center, Move move, List<BuildingBlock> foundations, List<Vector3> centers, List<List<Vector3>> corners)
        {
            for (int i = 0; i < foundations.Count; i++)
            {
                Vector3 moved = center + move.Of(centers[i] - center);
                bool match = false;
                for (int j = 0; j < foundations.Count && !match; j++)
                    match = foundations[j].prefabID == foundations[i].prefabID
                            && Dist2D(centers[j], moved) < SymmetryTolerance
                            && Mathf.Abs(centers[j].y - centers[i].y) < 1f
                            && corners[i].All(c => corners[j].Any(t => Dist2D(center + move.Of(c - center), t) < SymmetryTolerance));
                if (!match) return false;
            }
            return true;
        }

        // outline around the foundations next to the centre, seen from above with the mirror axis up
        private static List<float> ShapeOf(BuildState state, List<Vector3> centers, List<List<Vector3>> corners)
        {
            var back = Quaternion.Euler(0f, -state.Axis, 0f);
            float near = centers.Min(c => Dist2D(c, state.Center)) + 0.3f;
            var points = Enumerable.Range(0, centers.Count).Where(i => Dist2D(centers[i], state.Center) < near).SelectMany(i => corners[i])
                .Select(p => back * (p - state.Center)).Select(p => new Vector2(p.x, p.z)).OrderBy(p => Mathf.Round(p.x * 20f)).ThenBy(p => p.y).ToList();
            var hull = new List<Vector2>();
            for (int side = 0; side < 2; side++)
            {
                int from = hull.Count;
                foreach (var p in points)
                {
                    while (hull.Count >= from + 2 && Cross(hull[hull.Count - 1] - hull[hull.Count - 2], p - hull[hull.Count - 1]) < 0.3f) hull.RemoveAt(hull.Count - 1);
                    hull.Add(p);
                }
                hull.RemoveAt(hull.Count - 1);
                points.Reverse();
            }
            return hull.SelectMany(p => new[] { p.x, p.y }).ToList();
        }

        private static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;

        private static float Dist2D(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        // ---------- placing: auto-upgrade and symmetric copies ----------

        private void OnEntityBuilt(Planner planner, GameObject go)
        {
            var player = planner != null ? planner.GetOwnerPlayer() : null;
            if (!HasBuffs(player)) return;
            var built = go != null ? go.ToBaseEntity() : null;
            if (built is Door && StateOf(player).AutoLock) NextTick(() => AutoLockDoor(player, built));
            var block = built as BuildingBlock;
            if (block == null)
            {
                var st = StateOf(player);
                if (built is Workbench) NextTick(() => FillWorkbench(built as Workbench));
                if (built != null && st.AutoPower) NextTick(() => AutoPower(player, built));
                if (built is Elevator && st.AutoPower) NextTick(() => CallButton(player, (Elevator)built));
                if (built != null && st.ActiveOrder > 1) NextTick(() => CopyDeployable(player, built, st));
                return;
            }
            // a wall in front of a lift shaft: the call button comes out of it again (after the symmetric copies)
            if (_elevators.Count > 0) timer.Once(0.2f, () => { foreach (var e in _elevators.ToList()) MoveButton(e); });
            ulong ownerId = player.userID;
            var state = StateOf(player);
            var chosen = ChosenGrade(state);
            int order = state.ActiveOrder;
            Vector3 center = state.Center;
            float axis = state.Axis;
            if (state.AutoParts.Count > 0) timer.Once(0.15f, () => AutoPart(planner, player, block));      // after the symmetric copies of the wall
            if (chosen == null && order == 0) return;

            NextTick(() =>
            {
                if (block == null || block.IsDestroyed) return;
                // skip grades/skins this block has no variant for (the game would refuse that upgrade too)
                if (chosen != null && block.blockDefinition != null && block.blockDefinition.GetGrade(chosen.Grade, chosen.Skin) != null)
                {
                    uint wanted = ResolveColour(player, block, state, chosen.Skin);
                    // 0 lets the game roll one; that roll then becomes the locked colour for this player
                    ChangeGrade(block, chosen.Grade, chosen.Skin, wanted > 0 ? (uint?)wanted : null);
                    block.SetHealthToMax();
                    block.SendNetworkUpdate();
                    if (ColourOf(block) > 0 && state.ContainerColour != ColourOf(block))
                    {
                        state.ContainerColour = ColourOf(block);
                        SaveBuildStates();
                    }
                }
                // copies take the exact colour of the player's piece
                uint colour = ColourOf(block);
                var reserved = new List<Vector3> { WorldCenter(block) };
                foreach (var move in Moves(order, axis)) SpawnCopy(block, center, move, ownerId, colour, reserved);
            });
        }

        // Container skins get a colour index; 0 means "random" and the game rolls a new one per block.
        // Order: colour chosen in the game's settings, else the colour most of this building already has, else the locked one.
        private static uint ResolveColour(BasePlayer player, BuildingBlock block, BuildState state, ulong skin)
        {
            if (state.ContainerColour > 0) return state.ContainerColour; // picked in the menu or locked earlier
            uint fromSettings = PlayerColour(player);
            if (fromSettings > 0) return fromSettings;
            var building = block.GetBuilding();
            if (building != null)
            {
                var counts = new Dictionary<uint, int>();
                foreach (var b in building.buildingBlocks)
                {
                    if (b == null || b == block || b.IsDestroyed || b.skinID != skin || ColourOf(b) == 0) continue;
                    int n;
                    counts.TryGetValue(ColourOf(b), out n);
                    counts[ColourOf(b)] = n + 1;
                }
                uint best = 0;
                int bestCount = 0;
                foreach (var pair in counts) if (pair.Value > bestCount) { best = pair.Key; bestCount = pair.Value; }
                if (best > 0) return best;
            }
            return state.ContainerColour;
        }

        // English name; /farbe stays as the German alias
        [ChatCommand("color")]
        private void CmdColor(BasePlayer player, string command, string[] args) => CmdFarbe(player, command, args);

        [ChatCommand("farbe")]
        private void CmdFarbe(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            var nearby = new List<BuildingBlock>();
            Vis.Entities(player.transform.position, CenterSearchRadius, nearby, LayerMask.GetMask("Construction"));
            BuildingBlock anchor = null;
            foreach (var b in nearby) if (anchor == null || Dist2D(b.transform.position, player.transform.position) < Dist2D(anchor.transform.position, player.transform.position)) anchor = b;
            var building = anchor != null ? anchor.GetBuilding() : null;
            if (building == null)
            {
                SendReply(player, "Stand on your base.");
                return;
            }
            var state = StateOf(player);
            var chosen = ChosenGrade(state);
            uint colour = ResolveColour(player, anchor, state, chosen != null && chosen.Skin != 0 ? chosen.Skin : anchor.skinID);
            if (colour == 0)
            {
                SendReply(player, "No container color found. Build or spray a container piece first.");
                return;
            }
            int changed = 0;
            foreach (var b in building.buildingBlocks)
            {
                if (b == null || b.IsDestroyed || ColourOf(b) == 0 || ColourOf(b) == colour) continue;
                SetColour(b, colour);
                b.SendNetworkUpdate();
                changed++;
            }
            state.ContainerColour = colour;
            SaveBuildStates();
            SendReply(player, changed + " container pieces set to one color.");
        }

        private void SpawnCopy(BuildingBlock source, Vector3 center, Move move, ulong ownerId, uint colour, List<Vector3> reserved)
        {
            Vector3 copyCenter = SlotOf(source, center, move);
            if (SlotTaken(copyCenter, reserved)) return;

            var copy = GameManager.server.CreateEntity(source.PrefabName, PlaceOf(source, center, move), TurnOf(source, move), true) as BuildingBlock;
            if (copy == null) return;
            copy.OwnerID = ownerId;
            copy.Spawn();
            if (!JoinBuilding(copy))
            {
                copy.Kill();
                var owner = BasePlayer.FindByID(ownerId);
                if (owner != null) SendReply(owner, "Symmetry: one copy left out, it would connect two buildings that each have a tool cupboard.");
                return;
            }
            ChangeGrade(copy, source.grade, source.skinID, colour);
            copy.SetHealthToMax();
            copy.SendNetworkUpdate();
            reserved.Add(copyCenter);
        }

        // A copy belongs to what it touches, not to the building of the original: arms of a base that do not touch stay separate
        // buildings, each with its own cupboard. Only works once spawned. False: it would connect two buildings with cupboards,
        // which the game does not allow either.
        private static bool JoinBuilding(BuildingBlock block)
        {
            var touching = new Dictionary<uint, BuildingBlock>();
            foreach (var link in block.GetEntityLinks())
                foreach (var other in link.connections)
                {
                    var near = other.owner as BuildingBlock;
                    if (near != null && near != block && near.buildingID != 0) touching[near.buildingID] = near;
                }
            if (touching.Values.Count(b => b.GetBuilding() != null && b.GetBuilding().HasBuildingPrivileges()) > 1) return false;
            if (touching.Count == 0) block.AttachToBuilding(BuildingManager.server.NewBuildingID());
            else block.AttachToBuilding(touching.Values.First());
            BuildingManager.server.CheckMerge(block);
            return true;
        }

        // one of every upgrade the game has and this bench takes; returns the ones it refused
        private static List<string> FillWorkbench(Workbench bench)
        {
            var refused = new List<string>();
            if (bench == null || bench.IsDestroyed || bench.inventory == null) return refused;
            foreach (var def in ItemManager.itemList)
            {
                if (def.GetComponent<ItemModWorkbenchUpgrade>() == null || bench.inventory.GetAmount(def.itemid, false) > 0) continue;
                var item = ItemManager.Create(def);
                if (item.MoveToContainer(bench.inventory)) continue;
                refused.Add(def.shortname);
                item.Remove();
            }
            bench.SendNetworkUpdate();
            return refused;
        }

        // RCON: every kind of workbench in the air, filled twice
        [ConsoleCommand("workbench.test")]
        private void CcWorkbenchTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            int all = ItemManager.itemList.Count(d => d.GetComponent<ItemModWorkbenchUpgrade>() != null);
            foreach (var name in new[] { "workbench1", "workbench2", "workbench3", "iotable" })
            {
                var def = ItemManager.FindItemDefinition(name);
                var bench = GameManager.server.CreateEntity(def.GetComponent<ItemModDeployable>().entityPrefab.resourcePath, new Vector3(0f, 760f, -460f)) as Workbench;
                if (bench == null) { Puts("workbench.test: " + name + " is no workbench"); continue; }
                bench.enableSaving = false;
                bench.Spawn();
                var refused = FillWorkbench(bench);
                int count = bench.inventory.itemList.Count;
                FillWorkbench(bench);
                bool good = count + refused.Count == all && bench.inventory.itemList.Count == count && bench.InstalledUpgradeCount == count;
                Puts("workbench.test: " + (good && refused.Count == 0 ? "PASS " : good ? "PARTLY " : "FAIL ") + name + ": " + count + " of " + all + " upgrades, active " + bench.InstalledUpgradeCount + (refused.Count > 0 ? ", refused: " + string.Join(", ", refused) : ""));
                bench.inventory.Clear();
                bench.Kill();
            }
        }

        // RCON: copies that touch nothing are their own building, touching ones join, and two buildings with cupboards are never connected
        [ConsoleCommand("symmetry.test")]
        private void CcSymmetryTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            var at = new Vector3(0f, 760f, -400f);
            const ulong id = 1UL;
            System.Func<List<BuildingBlock>> all = () => BaseNetworkable.serverEntities.OfType<BuildingBlock>().Where(b => !b.IsDestroyed && b.OwnerID == id && Vector3.Distance(b.transform.position, at) < 60f).ToList();
            System.Func<float, BuildingBlock> found = x =>
            {
                var b = (BuildingBlock)GameManager.server.CreateEntity("assets/prefabs/building core/foundation/foundation.prefab", at + Vector3.right * x);
                b.OwnerID = id;
                b.grounded = true;
                b.enableSaving = false;
                b.Spawn();
                if (!JoinBuilding(b)) { b.Kill(); return null; }
                return b;
            };
            System.Action clear = () => { foreach (var e in BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => e.OwnerID == id && IsHighWall(e)).ToList()) e.Kill(); };
            var cupboards = new List<BaseEntity>();
            System.Action<BuildingBlock> cupboard = b =>
            {
                var tc = (BuildingPrivlidge)GameManager.server.CreateEntity("assets/prefabs/deployable/tool cupboard/cupboard.tool.deployed.prefab", b.transform.position);
                tc.OwnerID = id;
                tc.enableSaving = false;
                tc.Spawn();
                tc.AttachToBuilding(b);
                cupboards.Add(tc);
            };
            try
            {
                var source = found(15f);
                for (int k = 1; k < 3; k++) SpawnCopy(source, at, Turned(120f * k), id, 0, new List<Vector3>());
                if (all().Count != 3 || all().Select(b => b.buildingID).Distinct().Count() != 3) problems.Add("3 arms: " + all().Count + " parts in " + all().Select(b => b.buildingID).Distinct().Count() + " buildings");
                var state = new BuildState { HasCenter = true, Center = at, Enabled = true };
                state.Orders.Add(3);
                int roofs, twins;
                int walls = HoneycombAll(source, FloorAbove["foundation"], id, state, out roofs, out twins);
                if (walls != 12 || roofs != 3 || twins != 2 || all().GroupBy(b => b.buildingID).Count() != 3 || all().GroupBy(b => b.buildingID).Any(g => g.Count() != 6))
                    problems.Add("honeycomb: " + walls + " walls, " + roofs + " ceilings, " + twins + " twins, buildings " + string.Join(" ", all().GroupBy(b => b.buildingID).Select(g => g.Count())));
                foreach (var b in all()) if (!IsFoundation(b)) b.Kill();
                // grade hammer: up and down with the twins, in the menu's skin, else in the one of the building
                if (_grades.Count == 0) LoadGradeOptions();
                state.ContainerColour = 1;
                var stone = _skins[BuildingGrade.Enum.Stone].Last();
                var metal = _skins[BuildingGrade.Enum.Metal].Last();
                var mate = found(18f);
                ChangeGrade(mate, BuildingGrade.Enum.Stone, stone.Skin, null);
                state.Skins[(int)BuildingGrade.Enum.Metal] = metal.Skin;
                System.Func<string> look = () => (int)source.grade + "/" + source.skinID;
                var seen = new List<string>();
                int count = 0;
                foreach (int step in new[] { 1, 1, 1, 1, 1, -1, -1, -1, -1, -1 }) { count += StepGrade(null, source, step, state).Count; seen.Add(look()); }
                string want = "1/0 2/" + stone.Skin + " 3/" + metal.Skin + " 4/0 4/0 3/" + metal.Skin + " 2/" + stone.Skin + " 1/0 0/0 0/0";
                if (string.Join(" ", seen) != want || count != 24) problems.Add("grade hammer: " + string.Join(" ", seen) + " instead of " + want + ", " + count + " changes");
                mate.Kill();
                var next = found(18f);
                for (int k = 1; k < 3; k++) SpawnCopy(next, at, Turned(120f * k), id, 0, new List<Vector3>());
                if (all().Count != 6 || all().GroupBy(b => b.buildingID).Any(g => g.Count() != 2) || next.buildingID != source.buildingID) problems.Add("grown arms: " + string.Join(" ", all().GroupBy(b => b.buildingID).Select(g => g.Count())) + " instead of 2 2 2");
                var left = found(30f);
                cupboard(next);
                cupboard(left);
                found(21f);
                found(24f);
                if (found(27f) != null || left.buildingID == next.buildingID) problems.Add("two buildings with cupboards were connected");

                // high walls around a long base (2x and mirrored, 4x is chosen but wrong): four of them, all found again, none twice
                foreach (var b in all()) b.Kill();
                foreach (float x in new[] { -9f, -6f, 6f, 9f })
                    foreach (float z in new[] { -1.5f, 1.5f })
                    {
                        var b = (BuildingBlock)GameManager.server.CreateEntity(FoundationPrefab, at + new Vector3(x, 0f, z));
                        b.OwnerID = id;
                        b.grounded = true;
                        b.enableSaving = false;
                        b.Spawn();
                    }
                state.Orders = new List<int> { 2, 4 };
                state.Order = 1;
                state.AutoLock = false;
                foreach (var name in new[] { "wall.external.high.stone", "wall.external.high", "gates.external.high.stone" })
                {
                    var wall = GameManager.server.CreateEntity(ItemManager.FindItemDefinition(name).GetComponent<ItemModDeployable>().entityPrefab.resourcePath, at + new Vector3(10f, 0f, 14f), Quaternion.Euler(0f, 30f, 0f));
                    wall.OwnerID = id;
                    wall.enableSaving = false;
                    wall.Spawn();
                    Physics.SyncTransforms();
                    CopyDeployable(null, wall, state);
                    Physics.SyncTransforms();
                    CopyDeployable(null, wall, state);
                    Physics.SyncTransforms();
                    var ring = DeployableTwins(wall, state);
                    ring.Add(wall);
                    int standing = BaseNetworkable.serverEntities.OfType<BaseEntity>().Count(e => !e.IsDestroyed && e.prefabID == wall.prefabID && e.OwnerID == id);
                    string places = string.Join(" ", ring.Select(e => { var v = e.transform.position - at; return Mathf.RoundToInt(v.x) + "/" + Mathf.RoundToInt(v.z) + "@" + Mathf.RoundToInt(e.transform.eulerAngles.y); }).OrderBy(x => x, System.StringComparer.Ordinal));
                    if (standing != 4 || places != "-10/-14@210 -10/14@330 10/-14@150 10/14@30") problems.Add(name + ": " + standing + " standing, found " + places);
                    clear();
                }
            }
            catch (System.Exception e) { problems.Add(e.ToString()); }
            finally
            {
                MirrorTest(problems);
                foreach (var e in cupboards) if (!e.IsDestroyed) e.Kill();
                foreach (var b in all()) b.Kill();
                clear();
            }
            Puts("symmetry.test: " + (problems.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", problems)));
        }

        // Every kind of part around two triangles, a square and a single triangle, in every mode: each copy stands on its mirrored or
        // turned spot, front and soft side too, is found again as a twin, and is not doubled on an axis.
        private void MirrorTest(List<string> problems)
        {
            const ulong id = 2UL;
            var at = new Vector3(300f, 760f, -400f);
            const string core = "assets/prefabs/building core/";
            System.Func<List<BaseEntity>> all = () => BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => !e.IsDestroyed && e.OwnerID == id && Vector3.Distance(e.transform.position, at) < 60f).ToList();
            System.Func<string, Vector3, float, BaseEntity> make = (path, spot, yaw) =>
            {
                var e = GameManager.server.CreateEntity(path, spot, Quaternion.Euler(0f, yaw, 0f));
                if (e == null) return null;
                e.OwnerID = id;
                e.enableSaving = false;
                if (e is BuildingBlock) ((BuildingBlock)e).grounded = true;
                e.Spawn();
                (e as DecayEntity)?.AttachToBuilding(BuildingManager.server.NewBuildingID());
                return e;
            };
            // points of a part that, as a set, are the same mirrored; the first ones say where its front or its hard side is
            var front = new[] { new Vector3(1f, 0f, 1f), new Vector3(-1f, 0f, 1f) };
            var hard = new[] { new Vector3(1f, 0f, 1f), new Vector3(1f, 0f, -1f) };
            var hinge = new[] { new Vector3(0f, 0f, 1f) };
            var triangle = new[] { new Vector3(-1.5f, 0f, 0f), new Vector3(1.5f, 0f, 0f), new Vector3(0f, 0f, 2.598f) };
            var kinds = new Dictionary<string, Vector3[]>
            {
                { core + "foundation/foundation.prefab", front }, { core + "foundation.triangle/foundation.triangle.prefab", triangle }, { core + "wall/wall.prefab", hard },
                { core + "wall.doorway/wall.doorway.prefab", hard }, { core + "wall.window/wall.window.prefab", hard }, { core + "roof/roof.prefab", front }, { core + "roof.triangle/roof.triangle.prefab", front },
                { core + "ramp/ramp.prefab", front }, { core + "foundation.steps/foundation.steps.prefab", front }, { core + "stairs.l/block.stair.lshape.prefab", front },
                { PartPrefab("box.wooden.large"), front }, { PartPrefab("door.hinged.metal"), hinge }, { PartPrefab("wall.frame.garagedoor"), hard }
            };
            const float turned = 37f;
            var modes = new Dictionary<string, string> { { "rhombus", "101 102 104 2" }, { "square", "101 102 104 2 4" }, { "triangle", "101 3" } };
            try
            {
                foreach (var shape in modes)
                {
                    var middle = new List<BaseEntity>();
                    if (shape.Key == "square") middle.Add(make(FoundationPrefab, at, turned));
                    else middle.Add(make(core + "foundation.triangle/foundation.triangle.prefab", at, turned));
                    if (shape.Key == "rhombus") middle.Add(make(core + "foundation.triangle/foundation.triangle.prefab", at, turned + 180f));
                    var foundations = middle.Cast<BuildingBlock>().ToList();
                    var state = new BuildState { AutoLock = false, AutoPower = false };
                    var center = foundations.Select(FoundationCenter).Aggregate(Vector3.zero, (a, b) => a + b) / foundations.Count;
                    FindCenter(state, foundations, new List<Vector3> { center }, at.y, turned + 5f);
                    string got = string.Join(" ", state.Orders.Select(n => n.ToString()).ToArray());
                    float askew = Mathf.Abs(Mathf.DeltaAngle(state.Axis, turned));
                    int outline = shape.Key == "triangle" ? 6 : 8;
                    if (got != shape.Value || askew > 0.1f || state.Shape.Count != outline) problems.Add(shape.Key + ": modes " + got + ", axis " + askew.ToString("0.0") + " off, outline " + state.Shape.Count);
                    for (state.Order = 0; state.Order < state.Orders.Count; state.Order++)
                    {
                        // the expected spots, by plain arithmetic: distance along and across the axis
                        int mode = state.ActiveOrder;
                        Vector3 along = Quaternion.Euler(0f, turned, 0f) * Vector3.forward, across = Quaternion.Euler(0f, turned, 0f) * Vector3.right;
                        var want = new List<System.Func<Vector3, Vector3>>();
                        System.Func<float, float, System.Func<Vector3, Vector3>> flip = (x, z) => p => { var d = p - state.Center; return state.Center + Vector3.up * d.y + across * Vector3.Dot(d, across) * x + along * Vector3.Dot(d, along) * z; };
                        if (mode == MirrorA || mode == Quad) want.Add(flip(-1f, 1f));
                        if (mode == MirrorB || mode == Quad) want.Add(flip(1f, -1f));
                        if (mode == Quad || mode == 2) want.Add(flip(-1f, -1f));
                        if (mode == 3 || mode == 4) for (int k = 1; k < mode; k++) { var turn = Quaternion.Euler(0f, 360f * k / mode, 0f); want.Add(p => state.Center + turn * (p - state.Center)); }

                        foreach (var kind in kinds)
                        {
                            string name = shape.Key + " " + ModeName(mode) + (mode == MirrorB ? " across " : " ") + kind.Key.Substring(kind.Key.LastIndexOf('/') + 1).Replace(".prefab", "");
                            var source = make(kind.Key, state.Center + new Vector3(12f, 0f, 3f), 25f);
                            if (source == null) { problems.Add(name + " missing"); continue; }
                            Physics.SyncTransforms();
                            Copy(source, state);
                            Physics.SyncTransforms();
                            Copy(source, state);        // the second time everything is taken
                            Physics.SyncTransforms();
                            var copies = all().Where(e => e != source && e.prefabID == source.prefabID && !middle.Contains(e)).ToList();
                            int right = want.Count(to => copies.Count(c => kind.Value.All(p => kind.Value.Any(q => Vector3.Distance(c.transform.TransformPoint(q), to(source.transform.TransformPoint(p))) < 0.03f))) == 1);
                            int twins = source is BuildingBlock ? SymmetricTwins((BuildingBlock)source, state).Count : DeployableTwins(source, state).Count;
                            if (copies.Count != want.Count || right != want.Count || twins != want.Count) problems.Add(name + ": " + copies.Count + " copies, " + right + " right, " + twins + " twins of " + want.Count);
                            foreach (var e in copies) e.Kill();
                            source.Kill();
                        }

                        // on the axis: a foundation, a wall across it and a wall along it
                        if (mode != MirrorA && mode != Quad) continue;
                        foreach (var part in new[] { new { Path = FoundationPrefab, Yaw = 0f }, new { Path = WallPrefab, Yaw = 90f }, new { Path = WallPrefab, Yaw = 0f } })
                        {
                            var source = make(part.Path, state.Center + along * 9f, turned + part.Yaw);
                            Physics.SyncTransforms();
                            Copy(source, state);
                            int copies = all().Count(e => e != source && e.prefabID == source.prefabID && !middle.Contains(e));
                            if (copies != (mode == Quad ? 1 : 0)) problems.Add(shape.Key + " " + ModeName(mode) + ": " + source.ShortPrefabName + " on the axis has " + copies + " copies");
                            foreach (var e in all()) if (!middle.Contains(e)) e.Kill();
                        }
                    }
                    foreach (var e in middle) e.Kill();
                }
            }
            catch (System.Exception e) { problems.Add(e.ToString()); }
            finally { foreach (var e in all()) e.Kill(); }
        }

        private void Copy(BaseEntity source, BuildState state)
        {
            var block = source as BuildingBlock;
            if (block == null) { CopyDeployable(null, source, state); return; }
            var reserved = new List<Vector3> { WorldCenter(block) };
            foreach (var move in Moves(state)) SpawnCopy(block, state.Center, move, block.OwnerID, 0, reserved);
        }

        // deployables (doors, boxes, furnaces, ...) copied around the symmetry centre like blocks; parented ones (on vehicles etc.)
        // are left alone, a tool cupboard is only copied into buildings that have none
        private void CopyDeployable(BasePlayer player, BaseEntity source, BuildState state)
        {
            if (source == null || source.IsDestroyed) return;
            foreach (var spot in Spots(source, state))
            {
                if (SameAt(source, spot.Key).Count > 0) continue;
                var copy = GameManager.server.CreateEntity(source.PrefabName, spot.Key, spot.Value, true);
                if (copy == null) continue;
                copy.OwnerID = source.OwnerID;
                copy.enableSaving = source.enableSaving;
                copy.skinID = source.skinID;
                copy.Spawn();
                var decay = copy as DecayEntity;
                if (decay != null) decay.AttachToBuilding(null);
                var cupboard = copy as BuildingPrivlidge;
                if (cupboard != null)
                {
                    var building = cupboard.GetBuilding();
                    if (building == null || building.buildingPrivileges.Count > 1) { copy.Kill(); continue; }
                    foreach (var id in ((BuildingPrivlidge)source).authorizedPlayers) cupboard.authorizedPlayers.Add(id);
                    cupboard.SendNetworkUpdate();
                }
                FillWorkbench(copy as Workbench);
                if (copy is Door && state.AutoLock) AutoLockDoor(player, copy);
                if (copy is Elevator) ((Elevator)copy).OnDeployed(null, null, null);    // finds the floor below and gets the lift
                if (state.AutoPower) AutoPower(player, copy);
                if (copy is Elevator && ButtonOf((Elevator)source) != null)
                {
                    var side = source.transform.InverseTransformDirection(ButtonSide((Elevator)source));
                    if (spot.Mirror) side.x = -side.x;
                    CallButton(player, (Elevator)copy, spot.Value * side);
                }
                if (player != null) BaseManager?.Call("TrackCopy", player, copy);
            }
        }

        // centre of the block's volume; unlike the pivot it is the same for every rotation of a piece on the axis
        private static Vector3 WorldCenter(BaseEntity entity)
        {
            return entity.transform.TransformPoint(entity.bounds.center);
        }

        // A slot is taken when any building block already fills that spot, whatever its type:
        // a wall is blocked by a half wall in the same frame, a centre triangle by itself rotated.
        private static bool SlotTaken(Vector3 slotCenter, List<Vector3> reserved)
        {
            foreach (var other in reserved)
                if (SameSlot(other, slotCenter)) return true;
            var found = new List<BuildingBlock>();
            Vis.Entities(slotCenter, 2f, found, LayerMask.GetMask("Construction"));
            foreach (var block in found)
                if (block != null && !block.IsDestroyed && SameSlot(WorldCenter(block), slotCenter)) return true;
            return false;
        }

        // same footprint centre (within 0.5 m) and height band: a half or low wall blocks a wall (0.75-1 m apart),
        // but a floor and the roof on the same wall tops (about 1.5 m apart) or a floor above stay separate
        private static bool SameSlot(Vector3 a, Vector3 b)
        {
            return Dist2D(a, b) < 0.5f && Mathf.Abs(a.y - b.y) < 1.2f;
        }

        // RCON-only check of the foundation geometry the symmetry relies on
        [ConsoleCommand("acc.inspect")]
        private void ConInspect(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            foreach (var path in new[] { FoundationPrefab, "assets/prefabs/building core/foundation.triangle/foundation.triangle.prefab" })
            {
                var c = PrefabAttribute.server.Find<Construction>(StringPool.Get(path));
                if (c == null) { arg.ReplyWith(path + ": not found"); return; }
                Vector3 sum = Vector3.zero;
                var sb = new StringBuilder(path + " sockets=" + c.allSockets.Length);
                foreach (var s in c.allSockets) { sum += s.position; sb.Append("\n  " + s.socketName + " " + s.position); }
                sb.Append("\n  mean " + (sum / c.allSockets.Length));
                Puts(sb.ToString());
            }
            arg.ReplyWith("inspect written to log; grades: " + _grades.Count);
        }

        // ---------- building perks ----------

        private object OnPayForPlacement(BasePlayer player, Planner planner, Construction construction)
        {
            return HasBuffs(player) ? (object)true : null;
        }

        private object CanAffordUpgrade(BasePlayer player, BuildingBlock block, BuildingGrade.Enum grade)
        {
            return HasBuffs(player) ? (object)true : null;
        }

        private object OnPayForUpgrade(BasePlayer player, BuildingBlock block, ConstructionGrade gradeTarget)
        {
            return HasBuffs(player) ? (object)true : null;
        }
    }
}