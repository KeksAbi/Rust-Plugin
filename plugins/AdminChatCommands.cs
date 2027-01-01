// Requires: UiKit
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Admin Chat Commands", "Alex", "1.26.0")]
    [Description("Admin tools: chat commands, marker teleport, instant free crafting, free building, no workbench, infinite ammo, hammer remove, creative toggle, admin management")]
    public class AdminChatCommands : RustPlugin
    {
        private static uint ColourOf(BuildingBlock block) => block.colorId;

        private static void SetColour(BuildingBlock block, uint colour) => block.SetColorId(colour);

        // the colour picked in the game's own settings, 0 = none
        private static uint PlayerColour(BasePlayer player, ulong skin)
        {
            var detail = DetailOf(skin);
            return detail != null ? detail.GetPreferredColorId(player) : 0u;
        }

        // colour null: the game rolls one when the skin has colours
        private static void ChangeGrade(BuildingBlock block, BuildingGrade.Enum grade, ulong skin, uint? colour)
        {
            var detail = DetailOf(skin);
            uint id = detail != null ? detail.GetStartingDetailColor(colour ?? 0) : 0;
            block.playerColorIdToApply = id;        // the new look may come a moment later and asks for this one
            block.ChangeGradeAndSkin(grade, skin, false, true);
            if (id > 0) block.SetColorId(id);
        }

        private const float MarkerTeleportHeightOffset = 3f;
        private const float RaycastStartHeight = 1000f;
        private const float HammerRemoveRange = 30f;      // hammer + R removes, hammer + Ctrl+E honeycombs, this far
        private const string HarmonyId = "alex.adminchatcommands";

        [PluginReference] private Plugin Lobby, BaseManager, Loadout, BuildKeys, SkyControl, PlotTools;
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
            _harmony.Patch(AccessTools.Method(typeof(GroundWatch), "OnPhysicsNeighbourChanged"),
                prefix: new HarmonyMethod(typeof(AdminChatCommands), nameof(PlotGroundPrefix)));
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
            foreach (var player in BasePlayer.activePlayerList) { CloseMenu(player); UiKit.Hide(player, GradeBarUi); ClearStock(player); }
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
            ConVar.Creative.alwaysOnEnabled = true;      // furnaces burn without fuel under "Power all"
            LoadGradeOptions();
            RestoreLobbyBuffs();
            foreach (var player in BasePlayer.activePlayerList) ApplyMode(player);
            timer.Every(KeepMarkInterval, KeepMarkTick);
            timer.Every(2f, () => { foreach (var player in BasePlayer.activePlayerList) { UpdateStock(player); KeepTools(player); } });      // also after a respawn or a stripped inventory
            LoadParts();
            // what was placed with auto power before a reload keeps it, and turrets their gun
            foreach (var e in BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(x => x is IOEntity || x is GunTrap || IsFurnace(x)).ToList())
            {
                BuildState s;
                ulong owner = OwnerOf(e);
                if (owner == 0 || e.net == null || (s = StateAt(owner, e)) == null) continue;
                if (e is AutoTurret && s.TurretFill) _armed.Add(e.net.ID.Value);
                if (IsFurnace(e)) { if (s.AutoPower) Burn((BaseOven)e, true); }
                else if (WantsPower(s, e)) _powered.Add(e.net.ID.Value);
                else if (s.AutoPower && e.OwnerID == 0) PowerUp((IOEntity)e);      // a socket below something that is no electric item itself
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
            _undo.Remove(id);
            _redo.Remove(id);
            _where.Remove(id);
            _falls.RemoveAll(f => f.Id == id);
            _tabs.Remove(id);
            _helpOpen.Remove(id);
            ClearStock(player);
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
            UpdateStock(player);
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
            Moved(player);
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
            SendReply(player, Listed(player.userID) ? "This needs /admin on." : "Admins only.");
            return false;
        }

        // for commands that give no power in a fight: the server's list counts, not the /admin switch
        private bool IsServerAdmin(BasePlayer player)
        {
            if (player != null && Listed(player.userID)) return true;
            if (player != null) SendReply(player, "Admins only.");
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
            string topic = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            // German topic names still work, English ones are shown
            topic = topic == "spieler" ? "player" : topic == "bauen" ? "build" : topic == "natur" ? "nature" : topic;
            topic = topic == "player" ? "admin" : topic;
            var group = topic == "" ? null : HelpGroups.FirstOrDefault(g => g.Key.StartsWith(topic) && (!g.Admin || HasRights(player)));
            _helpOpen[player.userID] = group != null ? group.Key : Lobby?.Call("BuildPlot", player) is Vector4 ? "build" : "lobby";
            ShowHelp(player);
        }

        // rights on the server's own list, also while the switch in the lobby is off
        private static bool HasRights(BasePlayer player) => Listed(player.userID);

        private readonly Dictionary<ulong, string> _helpOpen = new Dictionary<ulong, string>();      // the group that is folded out

        [ConsoleCommand("menu.help")]
        private void ConMenuHelp(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null) return;
            string key = arg.GetString(0), open;
            _helpOpen[player.userID] = _helpOpen.TryGetValue(player.userID, out open) && open == key ? "" : key;
            ShowHelp(player);
        }

        private void ShowHelp(BasePlayer player)
        {
            string open;
            _helpOpen.TryGetValue(player.userID, out open);
            UiKit.Show(player, "help", "help", ui => DrawHelp(ui, open, HasRights(player), player.IsAdmin));
        }

        private static List<HelpGroup> HelpFor(bool rights) => HelpGroups.Where(g => rights || !g.Admin).ToList();

        // one line per group, a click folds its commands out below it
        private static void DrawHelp(UiKit.Ui ui, string open, bool rights, bool adminOn)
        {
            const float head = 48f, gap = 6f, row = 28f, w = 930f, view = 432f;
            ui.Header("Commands", "Type them in the chat. Click a group to open it." + (rights && !adminOn ? " Noclip, god mode and buffs need /admin on." : ""));
            var groups = HelpFor(rights);
            int at = groups.FindIndex(g => g.Key == open);
            float body = at < 0 ? 0f : groups[at].Rows.Length * row + 14f, content = groups.Count * (head + gap) - gap + body;
            string list = ui.Scroll(28, 80, 944, view, content, at < 0 ? 0f : Mathf.Clamp(at * (head + gap), 0f, Mathf.Max(0f, content - view)));
            float y = 0f;
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (i == at) ui.Card(list, 0, y, w, head + body);
                string line = i == at ? ui.Tap(list, 0, y, w, head, "menu.help " + g.Key, UiKit.Clear, ui.T.Fill, ui.T.FillPressed, 16) : ui.CardTap(list, 0, y, w, head, "menu.help " + g.Key);
                ui.Icon(line, g.Icon, 18, 15, 18, g.Admin ? UiKit.Warn : ui.T.Text);
                ui.Text(line, 52, 0, 300, head, g.Title, 16, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(line, 560, 0, 316, head, g.Where, 13, ui.T.Muted, TextAnchor.MiddleRight);
                ui.Icon(line, i == at ? "chevron-up" : "chevron-down", w - 36, 16, 16, ui.T.Muted);
                y += head;
                for (int k = 0; i == at && k < g.Rows.Length; k++, y += row)
                {
                    ui.Text(list, 52, y, 290, row, g.Rows[k][0], 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(list, 346, y, 570, row, g.Rows[k][1], 14, ui.T.Muted);
                }
                y += gap + (i == at ? 14f : 0f);
            }
        }

        private class HelpGroup { public string Key, Icon, Title, Where; public bool Admin; public string[][] Rows; }

        // Admin = only who is on the server's admin list sees the group at all
        private static readonly HelpGroup[] HelpGroups =
        {
            new HelpGroup { Key = "lobby", Icon = "play", Title = "Lobby and matches", Where = "everywhere", Rows = new[]
            {
                new[] { "Middle mouse", "open the menu; in a room the page of the room" },
                new[] { "/lobby", "open the menu: build, PvP, raid" },
                new[] { "/room", "the room you are in: players, map, mode" },
                new[] { "/join number or code", "join a room" },
                new[] { "/leave", "back to the lobby" },
                new[] { "/top", "leaderboard" },
                new[] { "/skins", "pick the skins you own" },
                new[] { "/suit", "your whole team in burlap, santa hat and moustache" },
                new[] { "/footprints", "footprints with a gallery of whole bases, photos and descriptions" },
                new[] { "/tfound", "minigame on your plots: hand in foundations, draw two by chance" },
                new[] { "/help [group]", "this window" },
            } },
            new HelpGroup { Key = "training", Icon = "target", Title = "Aim training", Where = "in the lobby", Rows = new[]
            {
                new[] { "/aim on | off", "panel with your hits, accuracy and spray" },
                new[] { "/aim reset", "clear the shots of this weapon" },
                new[] { "/aim calib", "measure the recoil of the weapon in your hand" },
                new[] { "/reaction", "start or stop the reaction trainer" },
            } },
            new HelpGroup { Key = "build", Icon = "hammer", Title = "Building", Where = "in build rooms", Rows = new[]
            {
                new[] { "Middle mouse, /menu", "build menu: grade, skin, color, symmetry, auto doors, power" },
                new[] { "Arrow keys", "next and last grade; the two binds for F1 stand in the menu under Building grade" },
                new[] { "Hammer + R", "remove what you look at: parts, deployables, vehicles, items" },
                new[] { "Hammer + Ctrl + E", "on a foundation or floor: walls around it and a floor on top" },
                new[] { "/undo, /redo", "what you placed or removed, then older states of the island" },
                new[] { "/bgrade hammer", "off and on: hold left click = paint your grade and skin, Ctrl + right click = one down" },
                new[] { "/bgrade all 1-4 | skin [force]", "the parts within 100 m, force = better ones too" },
                new[] { "/bgradeall grade", "the entire plot you are on, up or down: twig, wood, stone, metal, hqm" },
                new[] { "/color", "all container pieces of this building in one color" },
                new[] { "/merge", "sort the parts within 40 m into buildings by what touches" },
                new[] { "/doors [close]", "open or close every door of your island" },
                new[] { "/autoturretgun [reset]", "auto turrets get the gun in your hand, with ammo; reset = Python" },
                new[] { "/showtc", "building blocked zones; hammer on a cupboard: only its building" },
                new[] { "/easylocker save | get name", "hotbar and armor as a kit, the hammer fills locker rows with it" },
                new[] { "/easylocker nextrow 1-3", "the next hit replaces this row" },
                new[] { "/easybox save | get name", "the hammer saves a box, then fills others; ready ones: ammo, guns, comps, meds ..." },
                new[] { "/easybox fill 1-6 stacks", "full stacks of this hotbar slot into boxes, 1000 = full" },
                new[] { "/easybox clearbox", "the hammer empties every box it hits" },
            } },
            new HelpGroup { Key = "plot", Icon = "move", Title = "Your plot and yourself", Where = "in build rooms", Rows = new[]
            {
                new[] { "/home", "back to your plot" },
                new[] { "/height", "window: move your whole build up or down" },
                new[] { "/raise 0.1 | -0.1 | max", "the same by typing" },
                new[] { "X, F1", "fly, take any item" },
                new[] { "/noclip, /god, /heal", "fly, no damage, full health and food" },
                new[] { "/flyspeed 1-100", "10 = normal, Shift is five times as fast" },
                new[] { "/spawn name | list | clear", "a vehicle in front of you, full tank; F1 works too" },
                new[] { "/speed 0.1-10", "vehicle speed, 1 = normal" },
                new[] { "/unlockall", "unlock all blueprints" },
                new[] { "/clear", "everything on your island, /undo brings it back" },
                new[] { "/clear buildings type [radius]", "only walls, floors, foundations, doors or deployables" },
                new[] { "/clear except", "hit foundations to keep, then /clear buildings or /clear cancel" },
                new[] { "/clear entities", "items, wrecks, crates and corpses away" },
                new[] { "/clearground", "only what lies on the ground" },
                new[] { "/clear inventory", "empty your inventory" },
                new[] { "/confirm", "answers /clear where no /undo is possible" },
            } },
            new HelpGroup { Key = "base", Icon = "folder-open", Title = "Save and load bases", Where = "in build rooms and before a raid", Rows = new[]
            {
                new[] { "/base", "your bases, phases, costs, raid calculator" },
                new[] { "/base browser", "bases and modules other players have shared" },
                new[] { "/base quicksave [name]", "save the base you stand on right now" },
                new[] { "/base load name [phase]", "put it on your plot; elsewhere a tool with a preview, left click builds" },
                new[] { "Middle mouse with that tool", "mode, rotate, move, snap" },
                new[] { "/base next | prev | complete", "while building: next phase, previous one, all" },
                new[] { "/base new | name | auto", "another base, rename it, autosave" },
                new[] { "/base backup [1 | now]", "copies of your island made by themselves, bring one back" },
                new[] { "/base register, /refill", "remember what is in the boxes, fill them again" },
                new[] { "/phase", "phases of the base here" },
                new[] { "/phase save [name] | 0 | back", "save the phase, preview phase 0, your base again" },
                new[] { "/base start name", "record: build, upgrade, tear down" },
                new[] { "/base save [name]", "finish this phase, the next one starts" },
                new[] { "/base save finish", "finish the last phase, the base is done" },
                new[] { "/base stop", "stop recording" },
                new[] { "/base area", "pick an area with the hammer and save it as a phase" },
                new[] { "/base speed | fake | real", "parts per second, phase colors, real look" },
                new[] { "/base snap | lock | tol", "with the tool: best spot, freeze the preview, tolerance" },
                new[] { "/base share name", "give a base to GitHub" },
                new[] { "/base get [name | all]", "list or take the ones there" },
                new[] { "/base settings", "what the build HUD shows" },
                new[] { "/base desc text", "description of the base" },
                new[] { "/base list | delete name", "show all, delete one" },
            } },
            new HelpGroup { Key = "raid", Icon = "shield", Title = "Raid simulator", Where = "in raid rooms", Rows = new[]
            {
                new[] { "/raid", "page of the raid or its result" },
                new[] { "/load name", "place a saved base, before the raid" },
                new[] { "/raid raid | def", "look at a tool cupboard: whose base it is" },
                new[] { "/raid tcs", "whose cupboard is which" },
                new[] { "/base register", "remember what is in the boxes" },
                new[] { "/refill", "fill boxes and lockers again" },
                new[] { "/mls", "12 MLRS rockets at the enemy base" },
                new[] { "/skip", "owner: start the raid now" },
                new[] { "/raid end", "owner: end the raid" },
            } },
            new HelpGroup { Key = "admin", Icon = "crown", Title = "Admin tools", Where = "admins", Admin = true, Rows = new[]
            {
                new[] { "/admin [on | off]", "noclip, god mode and buffs off and on, commands always work" },
                new[] { "/creative", "your building rights on or off, off = play legit" },
                new[] { "Map marker", "teleports you there" },
                new[] { "/rambo [real | hv | pyro | off]", "every shot a rocket, endless explosives; also he, smoke, 40mm" },
                new[] { "/rambo c4 [frequency]", "every shot a C4, with a frequency an RF C4" },
                new[] { "/summon bradley | chinook | patrol", "tanks and helicopters where you look; [number] [drive]" },
                new[] { "/loadout save | load | delete name", "keep an inventory and put it on again" },
                new[] { "/loadout loadtoggle name", "keep the inventory exactly like it, again = off" },
                new[] { "/loadout list | clear", "show all, empty the inventory" },
                new[] { "/mlrs spawn [number]", "MLRS trucks side by side" },
                new[] { "/mlrs load | pos | start | stop", "rockets, target, fire; /mlrs shows all" },
            } },
            new HelpGroup { Key = "nature", Icon = "leaf", Title = "Nature", Where = "admins", Admin = true, Rows = new[]
            {
                new[] { "/lorax what [1-500]", "nodes, trees, farm, animals or all grow faster" },
                new[] { "/lorax off | status | list", "normal, values, spawn groups" },
            } },
            new HelpGroup { Key = "server", Icon = "wrench", Title = "Server", Where = "admins", Admin = true, Rows = new[]
            {
                new[] { "/time hh:mm", "time of day" },
                new[] { "/save", "save the server now" },
                new[] { "/git", "compare the plugins with GitHub and update them" },
                new[] { "/admin list, /adminlist", "all admins" },
                new[] { "/admin give | remove name", "owners only: name, link or ID" },
                new[] { "/giveadmin name", "the same as /admin give" },
            } },
        };

        [ChatCommand("creative")]
        private void CmdCreative(BasePlayer player, string command, string[] args)
        {
            if (!IsServerAdmin(player)) return;
            ulong id = player.userID;
            bool nowLegit = _legitPlayers.Add(id);
            if (!nowLegit) _legitPlayers.Remove(id);
            SaveLegit();
            if (nowLegit) { _godPlayers.Remove(id); _speed.Remove(id); }
            ApplyMode(player);
            SkyControl?.Call("ApplySky", player);
            SendReply(player, nowLegit
                ? "Legit mode: creative and admin buffs OFF. Turn off noclip with /noclip first if needed."
                : player.IsAdmin ? "Creative mode: admin buffs ON." : "Creative mode: admin buffs are back with /admin on.");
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
            if (!IsServerAdmin(player)) return;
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
            if (!IsServerAdmin(player)) return;
            ConsoleSystem.Run(ConsoleSystem.Option.Server, "server.save");
            SendReply(player, "Server saved.");
            Puts(string.Format("{0} saved the server", player.displayName));
        }

        private const float FoundationSize = 3f;
        private const int DefaultClearRadius = 80;    // in foundations
        private const int MaxClearRadius = 300;

        private const float KeepMarkInterval = 2f;

        // /clear except: foundations picked with the hammer survive the next /clear buildings, with everything on them
        private readonly Dictionary<ulong, HashSet<BuildingBlock>> _keep = new Dictionary<ulong, HashSet<BuildingBlock>>();

        private const float ConfirmTime = 30f;
        private class PendingClear { public List<DecayEntity> Doomed; public int Radius; public float Until; public long Mark; }
        private readonly Dictionary<ulong, PendingClear> _pending = new Dictionary<ulong, PendingClear>();

        private const string ClearUsage = "/clear inventory = empty your inventory\n/clear entities = items on the ground, wrecks and crates of bradley, helicopter and chinook, corpses\n" +
            "/clear = delete all buildings of your build island at once, /undo brings them back\n" +
            "/clear buildings [type] [radius in foundations, 1-300] = the same for a part. Away from the islands there is no /undo: there it asks for /confirm\n" +
            "Type: walls, floors, foundations, doors, deployables (no type = everything)\n" +
            "/clear except = pick foundations to keep, then /clear buildings [radius]; /clear cancel drops the pick";

        // What belongs to the build island the player is on: in its square, or built beyond the edge (the Lobby plugin knows whose that is).
        // null = he is on none.
        private System.Func<BaseEntity, bool> OnIsland(BasePlayer player)
        {
            var plot = _testIsland ?? Lobby?.Call("BuildPlot", player) as Vector4?;
            if (!plot.HasValue) return null;
            var p = plot.Value;
            var outside = Lobby?.Call("OutsideParts", p) as HashSet<BaseEntity>;
            return e => OnPlot(e.transform.position, p, p.w) || outside != null && (outside.Contains(e) || outside.Contains(e.GetParentEntity()));
        }

        // everything of that kind on the build island the player is on, elsewhere his own things 60 m around him
        private List<T> Nearby<T>(BasePlayer player) where T : BaseEntity
        {
            var here = OnIsland(player) ?? new System.Func<BaseEntity, bool>(e => OwnerOf(e) == player.userID && OnPlot(e.transform.position, player.transform.position, 60f));
            return BaseNetworkable.serverEntities.OfType<T>().Where(e => e != null && !e.IsDestroyed && here(e)).ToList();
        }

        // a socket below a furnace or a lift button has no owner of its own
        private static ulong OwnerOf(BaseEntity e) => e.OwnerID != 0 ? e.OwnerID : e.GetParentEntity()?.OwnerID ?? 0;

        // an island somebody else has claimed, or a closed place: nothing is put there by itself. Only build rooms reach beyond their plot
        private bool Foreign(ulong id, Vector3 at)
        {
            var player = BasePlayer.FindByID(id);
            return player != null && Lobby?.Call("InBuildRoom", player) is true && Closed(id, at);
        }

        private bool Closed(ulong id, Vector3 at) => _testIsland.HasValue ? !OnPlot(at, _testIsland.Value, 150f) : Lobby?.Call("ForeignPlot", id, at) != null;

        private const string NotYours = "That belongs to somebody else.";

        // what hammer, keys and undo must leave alone; the Lobby knows whose it is
        private bool Theirs(BasePlayer player, BaseEntity e)
        {
            if (_testIsland.HasValue) return Closed(player.userID, e.transform.position);
            ulong id = player.userID;
            return id.IsSteamId() && Lobby?.Call("MayChange", id, e) is false;      // the bots of the self-checks are in no room
        }

        private List<T> Mine<T>(BasePlayer player, List<T> parts) where T : BaseEntity
        {
            if (player != null) parts.RemoveAll(e => Theirs(player, e));
            return parts;
        }

        // the owner of the island and his team, by the rule of the Lobby
        private bool RunsIsland(BasePlayer player) => !((Lobby?.Call("PlotInfo", player) as object[])?[3] is false);

        private bool MayClear(BasePlayer player)
        {
            if (RunsIsland(player)) return true;
            SendReply(player, "Only the owner of this island and his team can clear it.");
            return false;
        }

        // every door, garage door, hatch and shutter of the build island; elsewhere of the building the player looks at, else of the one he stands in
        [ChatCommand("doors")]
        private void CmdDoors(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            IEnumerable<Door> doors;
            if (OnIsland(player) != null) doors = Nearby<Door>(player);
            else
            {
                RaycastHit hit;
                var looked = Physics.Raycast(player.eyes.HeadRay(), out hit, 60f, _removeMask, QueryTriggerInteraction.Ignore) ? (hit.GetEntity() as DecayEntity)?.GetBuilding() : null;
                var building = looked ?? player.GetBuildingPrivilege()?.GetBuilding();
                if (building == null) { SendReply(player, "Look at a base or stand in it. /doors opens all its doors, /doors close closes them."); return; }
                doors = building.decayEntities.OfType<Door>();
            }
            bool open = args.Length == 0 || args[0].ToLowerInvariant() != "close";
            int n = SetDoors(doors, open);
            SendReply(player, n == 0 ? "No door to " + (open ? "open." : "close.") : n + (n == 1 ? " door " : " doors ") + (open ? "opened. /doors close closes them again." : "closed."));
        }

        private static int SetDoors(IEnumerable<Door> all, bool open)
        {
            var doors = all.Where(d => !d.IsDestroyed && d.IsOpen() != open).ToList();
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
                var doors = parts[0].GetBuilding().decayEntities.OfType<Door>();
                int opened = SetDoors(doors, true);
                bool open = parts.OfType<Door>().All(d => d.IsOpen());
                int closed = SetDoors(doors, false);
                bool shut = parts.OfType<Door>().All(d => !d.IsOpen());
                Puts("doors.test: " + (opened == 2 && open && closed == 2 && shut ? "PASS" : "FAIL opened " + opened + " " + open + ", closed " + closed + " " + shut));
            }
            finally { foreach (var e in parts) if (!e.IsDestroyed) e.Kill(); }
        }

        // what lies on the ground: the whole build island, elsewhere (raid preparation, admins) 100 m around the player
        [ChatCommand("clearground")]
        private void CmdClearGround(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player) || !MayClear(player)) return;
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

        private Vector4? _testIsland;        // the self-checks: everything within 150 m of its middle is theirs
        private long _testMark;
        private System.Func<long, object[]> _testGoTo;

        // RCON: what asks and what does not, with one foundation high up; the way back, whose parts are safe and what falls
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
                List<Step> undo = StepsOf(_undo, 996), redo = StepsOf(_redo, 996);
                if (undo.Count(s => s.Mark != 0) != 2) bad.Add(undo.Count(s => s.Mark != 0) + " of 2 clears on the undo list");

                // every step goes to its own state and leaves the way back; the oldest one is not kept any more
                long first = undo[0].Mark, went = 0;
                _testGoTo = m => { went = m; return new object[] { m == first ? "Nothing to bring back." : "Test.", m == first ? 0L : m + 1000 }; };
                foreach (var back in new[] { true, false, true, true })
                {
                    long mark = (back ? undo : redo).Last().Mark;
                    Flip(bot, back);
                    if (went != mark) bad.Add("went to state " + went + ", not " + mark);
                    if (mark != first && (back ? redo : undo).Last().Mark != mark + 1000) bad.Add("no way back from " + mark);
                }
                if (undo.Count != 0 || redo.Count != 1) bad.Add("a lost state left " + undo.Count + " and " + redo.Count + " steps");

                // undo and the hammer stay away from another island and from what somebody else put in the same place
                want("clear", "help", false);       // a new foundation
                var home = block.transform.position;
                block.OwnerID = 996;
                block.transform.position = home + Vector3.right * 200f;
                if (!Theirs(bot, block) || Mine(bot, new List<BuildingBlock> { block }).Count > 0) bad.Add("a part on another island is not safe");
                var foreign = NewStep(bot);
                foreign.Add(block);
                foreign.Gone.Add(new Snap { Prefab = FoundationPrefab, Pos = home + Vector3.right * 220f, Grade = 0, Owner = 996 });
                Flip(bot, true);
                if (block.IsDestroyed || StepsOf(_redo, 996).Count > 0) bad.Add("undo reaches another island");
                block.transform.position = home;
                Physics.SyncTransforms();
                if (Alive(new Part { Id = 1, Prefab = block.prefabID, Pos = home, Owner = 996 }) != block) bad.Add("a rebuilt part is not found");
                if (Alive(new Part { Id = 1, Prefab = block.prefabID, Pos = home, Owner = 997 }) != null) bad.Add("a part of somebody else is taken for mine");

                // the compiler does not see what the other plugins answer
                _testIsland = null;
                ulong id = 996;
                if (Lobby != null && !(Lobby.Call("MayChange", id, block) is bool)) bad.Add("Lobby does not answer MayChange");
                if (BaseManager != null && (!(BaseManager.Call("UndoMark", bot) is long) || (BaseManager.Call("IslandGoTo", bot, 1L) as object[])?.Length != 2)) bad.Add("BaseManager does not answer UndoMark or IslandGoTo");

                NewStep(bot);
                Moved(bot);
                if (StepsOf(_undo, 996).Count != 1) bad.Add("the steps are gone in the same room");
                if (Lobby != null)
                {
                    _where[996] = "elsewhere";
                    Moved(bot);
                    if (StepsOf(_undo, 996).Count != 0) bad.Add("the steps came along into another room");
                }

                // a box with wood falls with its foundation and comes back with it
                var box = GameManager.server.CreateEntity("assets/prefabs/deployable/large wood storage/box.wooden.large.prefab", home) as StorageContainer;
                box.enableSaving = false;
                box.OwnerID = 996;
                box.Spawn();
                ItemManager.CreateByName("wood", 777).MoveToContainer(box.inventory);
                Physics.SyncTransforms();
                TakeOut(bot, block, new List<BaseEntity>());
            }
            catch (System.Exception e) { bad.Add(e.ToString()); }
            _testIsland = null;
            timer.Once(2f, () =>
            {
                var made = new List<BaseEntity>();
                try
                {
                    var step = StepsOf(_undo, 996).LastOrDefault();
                    if (step == null || step.Gone.Count != 2) bad.Add((step != null ? step.Gone.Count : 0) + " of 2 parts in the step after the box fell");
                    else
                    {
                        _testIsland = new Vector4(at.x, at.y, at.z, 80f);
                        Flip(bot, true);
                        made = StepsOf(_redo, 996).SelectMany(s => s.Live).Select(Alive).Where(e => e != null).ToList();
                        if (made.Count != 2) bad.Add(made.Count + " of 2 parts came back");
                        if (!made.OfType<StorageContainer>().Any(x => x.inventory.GetAmount(-151838493, false) == 777)) bad.Add("the box came back without its wood");
                    }
                }
                catch (System.Exception e) { bad.Add(e.ToString()); }
                _testIsland = null;
                _falls.RemoveAll(f => f.Id == 996);
                foreach (var e in made) if (!e.IsDestroyed) e.Kill();
                if (block != null && !block.IsDestroyed) block.Kill();
                ClearGround(at, 40f);
                _pending.Remove(996); _undo.Remove(996); _redo.Remove(996); _where.Remove(996); _build.Remove(996);
                bot.Kill();
                Puts("clear.test: " + (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad.ToArray())));
            });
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
                var inv = player.inventory;      // the slots after these are hidden: ammo of the Lobby plugin and the craft stock
                foreach (var item in inv.containerMain.itemList.Where(i => i.position < MainSlots).Concat(inv.containerBelt.itemList).Concat(inv.containerWear.itemList).ToList()) { item.RemoveFromContainer(); item.Remove(); }
                if (OnIsland(player) != null) GiveTools(player); else KeepTools(player);
                SendReply(player, "Inventory emptied.");
                return;
            }
            if (sub == "entities" || sub == "entity") { CmdClearGround(player, "entities", args); return; }
            if (sub == "ground") { CmdClearGround(player, command, args); return; }
            if (sub != "cancel" && !MayClear(player)) return;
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
            var here = OnIsland(player);        // on a build island only what belongs to it, never the neighbour's base; in the raid preparation only the parts of his team
            bool all = here != null && args.Length == 0;
            var doomed = new List<DecayEntity>();
            foreach (var networkable in BaseNetworkable.serverEntities)
            {
                var entity = networkable as DecayEntity;
                if (entity == null || entity.IsDestroyed || (!(entity is BuildingBlock) && entity.buildingID == 0)) continue;
                if (here != null && !here(entity) || !all && (entity.transform.position - centre).sqrMagnitude > range * range) continue;
                if (keep != null && OnKeptFoundation(entity, keep)) continue;
                if (kind != null && !IsClearKind(entity, kind)) continue;
                if (here == null && Theirs(player, entity)) continue;
                doomed.Add(entity);
            }
            if (doomed.Count == 0) { SendReply(player, "Nothing to remove " + Within(all ? 0 : radius) + "."); return; }
            long mark = here != null ? Mark(player, "before /clear") : 0;
            _pending[player.userID] = new PendingClear { Doomed = doomed, Radius = all ? 0 : radius, Until = Time.realtimeSinceStartup + ConfirmTime, Mark = mark };
            if (mark != 0) { CmdConfirm(player, command, args); return; }
            SendReply(player, string.Format("{0} building parts and objects {1}{2} would be removed. No /undo here: type /confirm within {3:0} s.",
                doomed.Count, Within(all ? 0 : radius), keep != null ? ", without the kept foundations," : "", ConfirmTime));
        }

        private static string Within(int radius) => radius == 0 ? "on your island" : "within " + radius + " foundations (" + radius * FoundationSize + " m)";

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
            long mark = p.Mark != 0 ? p.Mark : Mark(player, "before /clear");       // /clear has kept the state already
            _falls.RemoveAll(f => f.Id == player.userID);
            BaseManager?.Call("BackupIsland", player, "before /clear");
            int removed = 0;
            foreach (var entity in p.Doomed)
            {
                if (entity == null || entity.IsDestroyed) continue;
                entity.Kill(BaseNetworkable.DestroyMode.None);
                removed++;
            }
            IslandStep(player, mark);
            Interface.CallHook("OnBuildingsCleared", player);
            SendReply(player, "Removed " + removed + " building parts and building objects " + Within(p.Radius) + "." + (mark != 0 ? " <color=#40ff40>/undo brings them back.</color>" : ""));
            Puts(player.displayName + " cleared " + removed + " entities " + Within(p.Radius));
        }

        private static bool OnPlot(Vector3 p, Vector3 center, float half) => Mathf.Abs(p.x - center.x) <= half && Mathf.Abs(p.z - center.z) <= half;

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
                SendReply(player, on ? "Admin is on." : "Admin is off: no noclip, god mode, admin view or buffs. Your commands keep working, /admin switches it on again.");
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
            if (admins[0] == player.userID) { SendReply(player, "You stay an owner, or nobody could give it back. /admin off lets you play like a normal player."); return; }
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
            if (!on) DropPowers(player.userID);
            var connection = player.net?.connection;
            if (connection != null) connection.authLevel = !on ? 0u : ServerUsers.Is(player.userID, ServerUsers.UserGroup.Owner) ? 2u : 1u;
            player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, on);
            player.SendNetworkUpdateImmediate();
            if (Lobby != null) Lobby.Call("SetAdmin", player, on);       // and what goes with it in the lobby
            else if (on) ApplyMode(player);
        }

        // also called by the Lobby plugin, whose menu has the same switch
        private void DropPowers(ulong id)
        {
            _godPlayers.Remove(id);
            _rambo.Remove(id);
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
            BasePlayer bot = null;
            try
            {
                ServerUsers.Set(a, ServerUsers.UserGroup.Owner, "TestOwner", "owner", -1L);
                ServerUsers.Set(b, ServerUsers.UserGroup.Owner, "TestGiven", "giveadmin by TestOwner", -1L);
                if (!IsHead(a) || IsHead(b)) problems.Add("the wrong one may give admin");
                if (!Listed(b) || Listed(b + 1) || IsHead(b + 1)) problems.Add("the wrong one is listed");
                if (FindAdmins("testgiv").Count != 1 || FindAdmins("testgiv")[0] != b || FindAdmins(a.ToString()).Count != 1) problems.Add("an admin is not found");

                bot = (BasePlayer)GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", Vector3.up * 500f);
                bot.enableSaving = false;
                bot.userID = b;
                bot.UserIDString = b.ToString();
                bot.displayName = "Admin test";
                bot.Spawn();
                var none = new string[0];
                // command: a command for admins works; power: noclip, god mode and rambo do
                System.Action<string, bool, bool> want = (who, command, power) =>
                {
                    CmdGod(bot, "god", none);
                    CmdRambo(bot, "rambo", none);
                    if (IsServerAdmin(bot) != command) problems.Add(who + (command ? " may use no command" : " may use a command"));
                    foreach (var p in new[] { "Loadout", "Summon", "MlrsBattery" })
                        if (plugins.Find(p) != null && !(plugins.Find(p).Call("MayUse", bot) is bool ok && ok == command)) problems.Add(who + ": wrong answer of " + p);
                    if (HasBuffs(bot) != power || IsBuffAllowed(bot) != power || _godPlayers.Contains(bot.userID) != power || _rambo.ContainsKey(bot.userID) != power) problems.Add(who + (power ? " has no powers" : " has powers"));
                };
                SwitchAdmin(bot, true);
                want("an admin", true, true);
                Call("DropPowers", (ulong)bot.userID);       // as the Lobby calls it
                if (_godPlayers.Contains(b) || _rambo.ContainsKey(b)) problems.Add("the switch of the Lobby leaves god mode or rambo on");
                CmdRambo(bot, "rambo", none);
                SwitchAdmin(bot, false);
                if (_godPlayers.Contains(b) || _rambo.ContainsKey(b)) problems.Add("god mode or rambo stays on");
                want("a switched-off admin", true, false);
                ServerUsers.Remove(b);
                want("a removed admin", false, false);
                bot.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);      // the list counts, not a flag that is left over
                if (IsServerAdmin(bot) || new[] { "Loadout", "Summon", "MlrsBattery" }.Any(p => plugins.Find(p)?.Call("MayUse", bot) is true)) problems.Add("a removed admin keeps commands");
                bot.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, false);
                bot.userID = b + 1;
                want("a normal player", false, false);
            }
            finally { ServerUsers.Remove(a); ServerUsers.Remove(b); DropPowers(b); DropPowers(b + 1); if (bot != null && !bot.IsDestroyed) bot.Kill(); }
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
            if (IsServerAdmin(player)) AdminList(player);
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

        // ---------- everything shows as craftable ----------

        // The client decides itself what it shows as craftable (crafting menu, quick craft): it counts the ingredients in the
        // inventory. So in creative every ingredient lies in slots after the 24 the client draws. Nothing is taken from them.
        private const int MainSlots = 24, StockAmount = 100000;
        private const string StockMark = "craft stock";
        private static List<ItemDefinition> _ingredients;

        private static List<ItemDefinition> Ingredients() => _ingredients ?? (_ingredients = ItemManager.itemList
            .Where(d => d.Blueprint != null && d.Blueprint.userCraftable).SelectMany(d => d.Blueprint.ingredients).Select(i => i.itemDef).Where(d => d != null).Distinct().ToList());

        private void UpdateStock(BasePlayer player)
        {
            if (player == null || player.inventory?.containerMain == null) return;
            if (HasBuffs(player) && !player.IsDead()) FillStock(player); else ClearStock(player);
        }

        private static void FillStock(BasePlayer player)
        {
            var main = player.inventory.containerMain;
            // what another plugin made out of the stock: it is no stock any more and would pile up
            foreach (var item in main.itemList.Where(i => i.position >= MainSlots && i.amount == StockAmount && i.text != StockMark).ToList()) { item.RemoveFromContainer(); item.Remove(); }
            var there = new HashSet<ItemDefinition>();
            foreach (var item in main.itemList)
                if (item.text == StockMark)
                {
                    there.Add(item.info);
                    if (item.amount < StockAmount / 2) { item.amount = StockAmount; item.MarkDirty(); }
                }
            if (there.Count == Ingredients().Count) return;
            int slot = MainSlots;       // the lobby keeps ammo in the first hidden slots
            foreach (var item in main.itemList) slot = Mathf.Max(slot, item.position + 1);
            foreach (var def in Ingredients())
            {
                if (there.Contains(def)) continue;
                var item = ItemManager.Create(def, 1);
                if (item == null) continue;
                item.amount = StockAmount;
                item.text = StockMark;
                item.position = slot++;
                main.capacity = Mathf.Max(main.capacity, slot);
                item.SetParent(main);
            }
            main.MarkDirty();
        }

        private static void ClearStock(BasePlayer player)
        {
            var main = player?.inventory?.containerMain;
            if (main == null) return;
            var stock = main.itemList.Where(i => i.text == StockMark).ToList();
            if (stock.Count == 0) return;
            foreach (var item in stock) { item.RemoveFromContainer(); item.Remove(); }
            int last = MainSlots;
            foreach (var item in main.itemList) last = Mathf.Max(last, item.position + 1);
            main.capacity = last;
            main.MarkDirty();
        }

        // before the body is made: nobody loots 100000 of everything
        private void OnPlayerDeath(BasePlayer player, HitInfo info) => ClearStock(player);

        [ConsoleCommand("craftstock.test")]
        private void CmdStockTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", Vector3.up * 600f) as BasePlayer;
            bot.enableSaving = false;
            bot.userID = 9200;
            bot.UserIDString = "9200";
            bot.Spawn();
            try
            {
                var main = bot.inventory.containerMain;
                bot.inventory.Strip();
                ItemManager.CreateByName("wood", 10).MoveToContainer(main, 5, false);
                var ammo = ItemManager.CreateByName("ammo.rifle", 1);       // like the lobby kit
                main.capacity = MainSlots + 1; ammo.position = MainSlots; ammo.SetParent(main);
                _lobbyBuffs[9200] = true;
                UpdateStock(bot); UpdateStock(bot);
                int all = 0;
                foreach (var def in ItemManager.itemList.Where(d => d.Blueprint != null && d.Blueprint.userCraftable))
                {
                    all++;
                    var missing = def.Blueprint.ingredients.Where(i => i.itemDef != null && bot.inventory.GetAmount(i.itemDef.itemid) < i.amount).Select(i => i.itemDef.shortname).ToList();
                    if (missing.Count > 0) problems.Add(def.shortname + " lacks " + string.Join(" ", missing));
                }
                if (main.itemList.Count != Ingredients().Count + 2) problems.Add(main.itemList.Count + " items for " + Ingredients().Count + " ingredients");
                if (main.itemList.GroupBy(i => i.position).Any(g => g.Count() > 1)) problems.Add("two items in one slot");
                if (main.itemList.Count(i => i.position < MainSlots) != 1) problems.Add("the stock is visible");
                int free = 0;
                for (int i = 0; i < main.capacity; i++) if (main.GetSlot(i) == null) free++;
                if (free != MainSlots - 1) problems.Add(free + " free slots instead of " + (MainSlots - 1));
                main.itemList.First(i => i.text == StockMark).amount = 3;
                UpdateStock(bot);
                if (main.itemList.Any(i => i.text == StockMark && i.amount < StockAmount / 2)) problems.Add("used up stock is not filled again");
                // another plugin turns one into another item (a chosen skin of the wooden spear did): it must not pile up
                int full = main.itemList.Count;
                for (int i = 0; i < 4; i++) { main.itemList.First(x => x.info.shortname == "spear.wooden" && x.position >= MainSlots).text = null; UpdateStock(bot); }
                if (main.itemList.Count != full) problems.Add("the stock grows: " + main.itemList.Count + " items instead of " + full);
                _lobbyBuffs[9200] = false;
                UpdateStock(bot);
                if (main.itemList.Count != 2 || main.capacity != MainSlots + 1 || bot.inventory.GetAmount(ItemManager.FindItemDefinition("wood").itemid) != 10) problems.Add("after creative " + main.itemList.Count + " items, " + main.capacity + " slots");
                // ten at once: all of them are done right away, not one after the other
                _lobbyBuffs[9200] = true;
                var ten = ItemManager.FindItemDefinition("box.wooden");
                bot.inventory.crafting.CraftItem(ten.Blueprint, bot, null, 10);
                foreach (var task in bot.inventory.crafting.queue.ToList()) CraftAll(bot, task);
                int made = bot.inventory.GetAmount(ten.itemid);
                if (made != 10 || bot.inventory.crafting.queue.Count > 0) problems.Add("10 boxes crafted at once: " + made + " done, " + bot.inventory.crafting.queue.Count + " still in the queue");
                Puts("craft stock: " + all + " things to craft out of " + Ingredients().Count + " ingredients");
            }
            catch (System.Exception e) { problems.Add(e.ToString()); }
            finally { _lobbyBuffs.Remove(9200); bot.inventory.Strip(); bot.Kill(); }
            Puts("craftstock: " + (problems.Count == 0 ? "PASS" : "FAIL\n  " + string.Join("\n  ", problems)));
        }

        // instant craft: an end time in the past finishes the task on the next crafter update
        private void OnItemCraft(ItemCraftTask task, BasePlayer player, Item fromTempBlueprint)
        {
            if (!HasBuffs(player)) return;
            task.endTime = 1f;
            NextTick(() => CraftAll(player, task));
        }

        // the game calls the hook for the first piece only, every further one gets its normal time again
        private void CraftAll(BasePlayer player, ItemCraftTask task)
        {
            if (player == null || player.IsDestroyed || !HasBuffs(player)) return;
            var crafter = player.inventory.crafting;
            for (int i = 0; i < 50 && crafter.queue.Contains(task); i++)
            {
                task.endTime = 1f;
                crafter.ServerUpdate(0f);
            }
            if (crafter.queue.Contains(task)) NextTick(() => CraftAll(player, task));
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
            if (LauncherAmmo(player, weapon) == null) { RefillMagazine(weapon); return; }
            // seen as empty for a moment, as after every real shot: client and server keep the same count
            weapon.SetAmmoCount(0);
            weapon.SendNetworkUpdateImmediate();
            weapon.Invoke(() => RefillMagazine(weapon), RocketEvery / 2f);
            HoldFire(player, weapon);
        }

        // ---------- rambo with a rocket launcher: a rocket every 0.2 s while the left mouse button is held ----------

        private const float RocketEvery = 0.2f;
        private readonly Dictionary<ulong, Timer> _holding = new Dictionary<ulong, Timer>();

        // the rocket of /rambo real, hv or pyro if this is a rocket launcher, otherwise null
        private ItemDefinition LauncherAmmo(BasePlayer player, BaseProjectile weapon)
        {
            string type, ammo;
            if (player == null || !(weapon is BaseLauncher) || !_rambo.TryGetValue(player.userID, out type) || !RocketAmmo.TryGetValue(type, out ammo) || !ammo.StartsWith("ammo.rocket")) return null;
            return weapon.GetItem()?.info.shortname.StartsWith("rocket.launcher") == true ? ItemManager.FindItemDefinition(ammo) : null;
        }

        private bool HoldsFire(BasePlayer player, BaseProjectile weapon) =>
            player != null && weapon != null && player.serverInput.IsDown(BUTTON.FIRE_PRIMARY) && player.CanInteract() && player.GetHeldEntity() == weapon
            && LauncherAmmo(player, weapon) != null && UiKit.PageOf(player) == null && !player.inventory.loot.IsLooting();

        // The first rocket of a click is the client's own, the server adds the next ones. Only while the game would refuse
        // the client's shot (attack cooldown) the first one comes from here too.
        private void HoldFire(BasePlayer player, BaseProjectile weapon)
        {
            ulong id = player.userID;
            if (_holding.ContainsKey(id)) return;
            _holding[id] = timer.Every(RocketEvery, () =>
            {
                if (HoldsFire(player, weapon)) { LaunchHeld(player, weapon); return; }
                _holding[id].Destroy();
                _holding.Remove(id);
            });
        }

        private void LaunchHeld(BasePlayer player, BaseProjectile weapon)
        {
            var direction = player.eyes.HeadForward();
            RaycastHit hit;
            float ahead = Physics.Raycast(player.eyes.position, direction, out hit, 1f, 1237003025) ? hit.distance - 0.1f : 1f;      // both as in SV_Launch of the game
            var rocket = FireRocket(player, RocketPrefab(_rambo[player.userID]), direction, ahead);
            if (rocket == null) return;
            weapon.SignalBroadcast(BaseEntity.Signal.Attack, string.Empty);
            weapon.StartAttackCooldown(weapon.ScaleRepeatDelay(weapon.repeatDelay));
            Interface.CallHook("OnRocketLaunched", player, rocket);         // ours empties the magazine, others count the rockets
        }

        // the client must not reload while the server does it
        private object OnWeaponReload(BaseProjectile weapon, BasePlayer player)
        {
            if (LauncherAmmo(player, weapon) == null) return null;
            RefillMagazine(weapon);
            return false;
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
        private static BaseEntity FireRocket(BasePlayer player, string prefab, Vector3 direction, float ahead = 1.5f)
        {
            if (prefab == null || player == null || player.IsDead()) return null;
            Vector3 start = player.eyes.position + direction * ahead;
            var rocket = GameManager.server.CreateEntity(prefab, start, Quaternion.LookRotation(direction), true);
            if (rocket == null) return null;
            rocket.creatorEntity = player;
            var explosive = rocket as TimedExplosive;
            if (explosive != null) explosive.SetCreator(player);
            var flight = rocket.GetComponent<ServerProjectile>();
            if (flight != null) flight.InitializeVelocity(direction * flight.speed);
            else rocket.SetVelocity(direction * GrenadeSpeed);
            rocket.Spawn();
            return rocket;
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
                bot.inventory.Strip();
                foreach (var e in made) if (e != null && !e.IsDestroyed) e.Kill();
                Puts("rambo.test: " + (problems.Count == 0 ? "PASS, C4 and RF C4 stick, explode and credit the shooter, a held launcher fires every 0.2 s" : "FAIL " + string.Join("; ", problems)));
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
                    LauncherTest(bot, problems, finish);
                });
            });
        }

        // a held button without a real client: 1.1 s with each rocket type, then a click whose first rocket is the client's
        private void LauncherTest(BasePlayer bot, List<string> problems, System.Action done)
        {
            ulong id = bot.userID;
            _rambo[id] = "real";
            var item = ItemManager.CreateByName("rocket.launcher");
            item.MoveToContainer(bot.inventory.containerBelt);
            bot.UpdateActiveItem(item.uid);
            var weapon = bot.GetHeldEntity() as BaseLauncher;
            if (weapon == null) { problems.Add("no launcher in hand"); done(); return; }
            var types = new Queue<string>(new[] { "real", "hv", "pyro" });
            System.Action<bool> press = on =>
            {
                bot.serverInput.current.buttons = on ? (int)BUTTON.FIRE_PRIMARY : 0;
                OnPlayerInput(bot, bot.serverInput);
            };
            System.Action next = null;
            next = () =>
            {
                bool click = types.Count == 0;
                string type = click ? "real" : types.Dequeue();
                _rambo[id] = type;
                RefillMagazine(weapon);
                bool cooling = type == "pyro";          // clicked again right after hv: the game refuses the client's shot, so the server's comes at once
                if (!cooling) weapon.ResetAttackCooldown();
                var shots = new List<float>();
                var seen = new HashSet<ulong>(BaseNetworkable.serverEntities.OfType<TimedExplosive>().Select(x => x.net.ID.Value));     // the C4 of the test before still lies there
                int last = weapon.primaryMagazine.contents, changes = 0;
                float start = Time.time;
                press(true);
                if (click) { weapon.StartAttackCooldown(1f); OnRocketLaunched(bot, null); press(true); }       // what the client's shot does
                Timer look = null;
                look = timer.Every(0.02f, () =>
                {
                    float now = Time.time - start;
                    if (weapon.primaryMagazine.contents != last) { last = weapon.primaryMagazine.contents; changes++; }
                    foreach (var rocket in BaseNetworkable.serverEntities.OfType<TimedExplosive>().Where(x => x.creatorEntity == bot && !x.IsDestroyed).ToList())     // no collider to search for
                    {
                        if (seen.Add(rocket.net.ID.Value)) { shots.Add(now); if (rocket.PrefabName != RocketPrefab(type)) problems.Add(type + ": fires " + rocket.ShortPrefabName); }
                        if (now > 1.5f) rocket.Kill();
                    }
                    if (now > 1.1f && bot.serverInput.IsDown(BUTTON.FIRE_PRIMARY)) press(false);
                    if (now < 1.8f) return;
                    look.Destroy();
                    string times = string.Join(" ", shots.Select(x => x.ToString("0.00")));
                    int magazine = 2 * (shots.Count + (click ? 1 : 0));
                    Puts("rambo.test launcher " + type + (click ? " after a click" : "") + ": rockets at " + times + ", magazine changed " + changes + " times, repeat delay " + weapon.repeatDelay);
                    if (shots.Count < 4 || shots.Count > 6 || shots[0] < 0.15f != cooling || shots.Last() > 1.2f) problems.Add(type + ": rockets at " + times);
                    for (int i = 1; i < shots.Count; i++) if (shots[i] - shots[i - 1] < 0.1f || shots[i] - shots[i - 1] > 0.3f) problems.Add(type + ": uneven, " + times);
                    if (Mathf.Abs(changes - magazine) > (click ? 1 : 0) || weapon.primaryMagazine.contents != 1) problems.Add(type + ": magazine changed " + changes + " times, now " + weapon.primaryMagazine.contents);
                    if (_holding.ContainsKey(id)) problems.Add(type + ": still firing after the release");
                    if (OnWeaponReload(weapon, bot) == null) problems.Add(type + ": the client may reload");
                    if (click) done(); else next();
                });
            };
            next();
        }

        private void OnActiveItemChanged(BasePlayer player, Item oldItem, Item newItem)
        {
            GradeBar(player, newItem);
            if (newItem == null || !InfiniteAmmo(player)) return;
            RefillMagazine(newItem.GetHeldEntity() as BaseProjectile);
        }

        private void RefillMagazine(BaseProjectile weapon)
        {
            if (weapon == null || weapon.primaryMagazine == null) return;
            weapon.primaryMagazine.ammoType = LauncherAmmo(weapon.GetOwnerPlayer(), weapon) ?? weapon.primaryMagazine.ammoType;     // the client's own shot is the chosen rocket too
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
            if (input.IsDown(BUTTON.FIRE_PRIMARY) && _rambo.ContainsKey(player.userID) && !_holding.ContainsKey(player.userID))
            {
                var launcher = player.GetHeldEntity() as BaseProjectile;
                if (HoldsFire(player, launcher))
                {
                    HoldFire(player, launcher);
                    if (launcher.HasAttackCooldown()) LaunchHeld(player, launcher);
                }
            }
            bool down = input.IsDown(BUTTON.DUCK) && input.WasJustPressed(BUTTON.FIRE_SECONDARY);      // alone it opens the wheel of the game
            if (down || input.IsDown(BUTTON.FIRE_PRIMARY))
            {
                // not while the hammer does something else: picking a pattern, kept foundations, the named ones of /easybox and /easylocker
                BuildState mine;
                var held = _build.TryGetValue(player.userID, out mine) && !mine.HammerOff && mine.Pick == null && !_keep.ContainsKey(player.userID) && HasBuffs(player) ? player.GetActiveItem() : null;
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
            if (plain && (!BuildsWith(player.GetActiveItem()) || StateOf(player).MiddleOff && !island)) return;
            if ((island || !plain) && UiKit.PageOf(player) != null) UiKit.Close(player);
            else if (UiKit.PageOf(player) == ToolsPage || UiKit.PageOf(player) == PlotPage) CloseMenu(player);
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

            if (Theirs(player, entity)) { SendReply(player, NotYours); return; }
            // collect the symmetric twins before the original is gone
            TakeOut(player, entity, Mine(player, entity is BuildingBlock ? SymmetricTwins((BuildingBlock)entity, StateOf(player)).Cast<BaseEntity>().ToList() : DeployableTwins(entity, StateOf(player))));
        }

        private void TakeOut(BasePlayer player, BaseEntity entity, List<BaseEntity> twins)
        {
            string name = entity.ShortPrefabName;
            if (entity is DecayEntity && entity.GetParentEntity() == null)
            {
                var step = NewStep(player);
                step.Gone.AddRange(new[] { entity }.Concat(twins).Where(e => !e.IsDestroyed).SelectMany(WithFilling).Distinct().Select(SnapOf));
                Watch(player, step);
            }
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
            if (Theirs(player, block)) { SendReply(player, NotYours); return; }
            int roofs, twins;
            var placed = new List<BuildingBlock>();
            int walls = HoneycombAll(block, floorPrefab, player.userID, StateOf(player), out roofs, out twins, placed);
            if (placed.Count > 0) { var step = NewStep(player); foreach (var b in placed) step.Add(b); }
            SendReply(player, "Honeycomb: placed " + walls + (walls == 1 ? " wall" : " walls") + (roofs == 0 ? "" : roofs == 1 ? " and a ceiling" : " and " + roofs + " ceilings") + (twins > 0 ? " (with " + twins + " symmetric)." : "."));
        }

        // the cell and, with symmetry on, its twins: each one is filled up for itself
        private int HoneycombAll(BuildingBlock block, string floorPrefab, ulong ownerId, BuildState state, out int roofs, out int twins, List<BuildingBlock> placed = null)
        {
            var cells = Mine(BasePlayer.FindByID(ownerId), SymmetricTwins(block, state));
            twins = cells.Count;
            cells.Insert(0, block);
            int walls = roofs = 0;
            foreach (var cell in cells)
            {
                bool roof;
                walls += HoneycombAt(cell, floorPrefab, ownerId, out roof, placed);
                if (roof) roofs++;
            }
            return walls;
        }

        private static int HoneycombAt(BuildingBlock block, string floorPrefab, ulong ownerId, out bool roof, List<BuildingBlock> placed = null)
        {
            uint colour = ColourOf(block);
            int walls = 0;
            foreach (var spot in WallSpots(block))
            {
                var wall = BlockNear(spot.Key, 0.6f, "wall") ? null : Place(WallPrefab, spot.Key, spot.Value, block, ownerId, colour);
                if (wall == null) continue;
                walls++;
                placed?.Add(wall);
            }
            var top = block.transform.position + block.transform.up * 3f;
            var above = FloorOver(block) ? null : Place(floorPrefab, top, block.transform.rotation, block, ownerId, colour);
            roof = above != null;
            if (roof) placed?.Add(above);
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
            var twins = Mine(player, SymmetricTwins(block, StateOf(player)));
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

        private static string ModeName(int mode) => mode == MirrorA || mode == MirrorB ? "SINGLE" : mode == Quad ? "QUAD" : mode + "-SIDED";

        private static string ModeList(List<int> modes) => string.Join(", ", modes.Select(n => n == MirrorA ? "single" : n == MirrorB ? "single across" : n == Quad ? "quad" : n + "-sided").ToArray());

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
            HasBuffs(player) && StateOf(player).ActiveOrder > 1 ? Mine(player, DeployableTwins(source, StateOf(player))) : null;

        // ---- a bed gets a name: the symmetric ones and those of teammates beside them too, N becomes S, SW becomes NE ----

        private void CanRenameBed(BasePlayer player, SleepingBag bed, string name)
        {
            if (player == null || bed == null || !HasBuffs(player) || StateOf(player).ActiveOrder < 2) return;
            NextTick(() =>          // the game has checked and shortened the name by then
            {
                if (bed == null || bed.IsDestroyed || player == null) return;
                var team = new HashSet<ulong>(player.Team?.members ?? new List<ulong>()) { player.userID, bed.deployerUserID };
                int named = NameTwins(bed, StateOf(player), team, beds => Mine(player, beds));
                if (named > 0) SendReply(player, "Symmetry: " + named + (named == 1 ? " more bed" : " more beds") + " named.");
            });
        }

        private const float BesideBed = 4f;       // a teammate's bed this close belongs to the same spot

        private static int NameTwins(SleepingBag bed, BuildState state, HashSet<ulong> team, System.Func<List<SleepingBag>, List<SleepingBag>> allowed)
        {
            Vector3 center = state.Center, from = bed.transform.position;
            var spots = Spots(bed, state).Select(s => s.Key).ToList();
            var names = new Dictionary<SleepingBag, string>();
            foreach (var spot in new[] { from }.Concat(spots))
            {
                string name = TurnName(bed.niceName, Bearing(spot - center) - Bearing(from - center));
                if (spot != from) foreach (var twin in SameAt(bed, spot).OfType<SleepingBag>()) names[twin] = name;
                var near = new List<SleepingBag>();
                Vis.Entities(spot, BesideBed, near);
                // of every teammate the nearest one; own beds beside it have their own names
                foreach (var his in near.Where(b => b != null && !b.IsDestroyed && b.isServer && b.deployerUserID != 0 && b.deployerUserID != bed.deployerUserID && Mathf.Abs(b.transform.position.y - spot.y) < 1.5f)
                    .Distinct().OrderBy(b => Vector3.Distance(b.transform.position, spot)).GroupBy(b => b.deployerUserID).Select(g => g.First()))
                    if (!names.ContainsKey(his)) names[his] = name;
            }
            names.Remove(bed);
            int named = 0;
            foreach (var b in allowed(names.Keys.Where(b => b.deployerUserID == 0 || team.Contains(b.deployerUserID)).ToList()))
            {
                if (b.niceName == names[b]) continue;
                b.niceName = names[b];
                b.SendNetworkUpdate();
                b.NotifyPlayer(b.deployerUserID);
                named++;
            }
            return named;
        }

        private static float Bearing(Vector3 v) => Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg;       // 0 = north, 90 = east

        private static readonly string[] Winds = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" }, LongWinds = { "north", "northeast", "east", "southeast", "south", "southwest", "west", "northwest" };

        // The last direction in the name, turned. Short ones count in capitals, or in any case as the last word ("compound n")
        private static string TurnName(string name, float degrees)
        {
            var found = System.Text.RegularExpressions.Regex.Matches(name ?? "", @"(?<![\w'’])(?:(north|south)[ -]?(east|west)|north|south|east|west|[ns][ew]?|[ew])(?![\w'’])", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                .Cast<System.Text.RegularExpressions.Match>().Where(m => m.Length > 2 || m.Value == m.Value.ToUpperInvariant() || m.Index + m.Length == name.TrimEnd().Length).LastOrDefault();
            if (found == null) return name;
            string word = found.Value, plain = word.Replace(" ", "").Replace("-", "");
            bool full = plain.Length > 2;
            int at = System.Array.FindIndex(full ? LongWinds : Winds, w => string.Equals(w, plain, System.StringComparison.OrdinalIgnoreCase));
            string turned = (full ? LongWinds : Winds)[(int)Mathf.Repeat(at + Mathf.Round(degrees / 45f), 8f)];
            if (word == word.ToUpperInvariant()) turned = turned.ToUpperInvariant();
            else if (word == word.ToLowerInvariant()) turned = turned.ToLowerInvariant();
            else turned = char.ToUpperInvariant(turned[0]) + turned.Substring(1);
            string all = name.Substring(0, found.Index) + turned + name.Substring(found.Index + word.Length);
            return all.Length > 24 ? all.Substring(0, 22) + ".." : all;       // as the game does
        }

        private void BedTest(List<string> problems)
        {
            foreach (var t in new[]
            {
                "Respawn Compound N|180|Respawn Compound S", "Base SW|180|Base NE", "N|90|E", "compound n|180|compound s", "NW 2|90|NE 2", "Tom's E|180|Tom's W", "North Gate|180|South Gate", "north-west|180|southeast",
                "Main|180|Main", "so far n|120|so far se", "S|-90|E", "N|240|SW", "s bed|180|s bed", "Respawn at Compound XX N|135|Respawn at Compound XX SE"
            })
            {
                var p = t.Split('|');
                string got = TurnName(p[0], float.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture)), want = p[2].Length > 24 ? p[2].Substring(0, 22) + ".." : p[2];
                if (got != want) problems.Add("bed name " + t + ": " + got);
            }
            const ulong me = 2UL, mate = 3UL, stranger = 4UL;
            var at = new Vector3(300f, 760f, -400f);
            var beds = new List<SleepingBag>();
            System.Func<Vector3, ulong, SleepingBag> put = (v, who) =>
            {
                var b = (SleepingBag)GameManager.server.CreateEntity(PartPrefab("bed"), at + v, Quaternion.identity);
                b.OwnerID = me;
                b.deployerUserID = who;
                b.enableSaving = false;
                b.Spawn();
                beds.Add(b);
                return b;
            };
            try
            {
                foreach (int mode in new[] { 2, 4, MirrorB })
                {
                    var state = new BuildState { AutoLock = false, AutoPower = false, HasCenter = true, Center = at, Enabled = true };
                    state.Orders.Add(mode);
                    var mine = put(new Vector3(-1f, 0f, 12f), me);
                    var his = put(new Vector3(1.5f, 0f, 12f), mate);
                    put(new Vector3(-3.5f, 0f, 12f), stranger).niceName = "his own";
                    put(new Vector3(-1f, 0f, 9.5f), me).niceName = "second";
                    Physics.SyncTransforms();
                    CopyDeployable(null, mine, state);
                    CopyDeployable(null, his, state);
                    Physics.SyncTransforms();
                    foreach (var b in SleepingBag.sleepingBags) if (b != null && !b.IsDestroyed && b.OwnerID == me && Vector3.Distance(b.transform.position, at) < 30f && !beds.Contains(b)) beds.Add(b);
                    mine.niceName = "Respawn Compound N";
                    int named = NameTwins(mine, state, new HashSet<ulong> { me, mate }, x => x);
                    string all = string.Join(", ", beds.Where(b => !b.IsDestroyed).Select(b => b.deployerUserID + b.niceName.Replace("Respawn Compound", "")).OrderBy(x => x, System.StringComparer.Ordinal).ToArray());
                    string wanted = mode == 4 ? "2 E, 2 N, 2 S, 2 W, 2second, 3 E, 3 N, 3 S, 3 W, 4his own" : "2 N, 2 S, 2second, 3 N, 3 S, 4his own";
                    if (all != wanted || named != (mode == 4 ? 7 : 3)) problems.Add("beds " + ModeName(mode) + ": " + named + " named, " + all);
                    foreach (var b in beds) if (!b.IsDestroyed) b.Kill();
                    beds.Clear();
                    Physics.SyncTransforms();
                }
            }
            catch (System.Exception e) { problems.Add("beds: " + e); }
            finally { foreach (var b in beds) if (b != null && !b.IsDestroyed) b.Kill(); }
        }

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
            [Newtonsoft.Json.JsonIgnore] public int Copying;        // 1, 2 = this line for F1 is marked
            public bool BarOff;             // no grade bar on the HUD
            public bool HammerOff;          // /bgrade hammer: the hammer does not paint. Else left mouse held paints the chosen grade, CTRL + right click one grade down
            public bool HasCenter;
            public float CenterX, CenterY, CenterZ;
            public string CenterInfo = "";
            public List<int> Orders = new List<int>(); // symmetry modes the base around the center allows
            public float Axis;              // yaw of the mirror axis of SINGLE and QUAD
            public List<float> Shape = new List<float>();   // outline of the foundations at the center, x/y pairs with the axis up, for the pictures
            public int Order;               // index into Orders
            public bool Enabled;            // "Toggle Symmetry" keeps the centre but pauses copying
            public uint ContainerColour;    // locked container colour, 0 = not decided yet
            public bool BgradeOn = true;    // false = twig is picked; the last other material stays known
            public bool AutoLock = true;    // every door you place gets a code lock with your code
            public bool AutoPower = true;   // placed electrics get power; turrets a gun and ammo, SAM sites and shotgun traps ammo
            public GunKind TurretGun;       // what auto turrets get, null = Python
            public bool MiddleOff;          // middle mouse with hammer or plan does not open this menu away from the islands (middle click splits stacks in peace)
            public Dictionary<string, string> AutoParts = new Dictionary<string, string>();   // frame, doorway, window, shutter -> item that is put in as soon as you build one
            public Dictionary<string, string> PartWas = new Dictionary<string, string>();     // the ones switched off, for switching on again
            public bool Triangles;          // triangle frames have their own entry in AutoParts (older files: one for both)
            [Newtonsoft.Json.JsonIgnore] public int AskGrade;                // "all parts to this grade": asked, not answered yet
            public string LockCode = "";    // your code, made once; you and your team are on every lock
            public bool DoorsOpen;          // doors put in by themselves stand open
            public bool? HatchLock;         // hatches get a lock; not in older files, there AutoLock was for both
            public HashSet<string> PowerTypes = new HashSet<string>();      // these run without wires even while AutoPower (all of them) is off
            public bool TurretFill = true;  // new turrets get the gun and ammo
            public bool KeepTools;          // building plan and hammer are always there
            [Newtonsoft.Json.JsonExtensionData] public Dictionary<string, Newtonsoft.Json.Linq.JToken> Old;      // fields of older versions, see Migrate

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

        private class GunKind
        {
            public string Name, Ammo; public ulong Skin; public List<string> Mods = new List<string>();
            public static implicit operator GunKind(string name) => new GunKind { Name = name };        // older files have only the name
        }

        private const string BuildDataFile = "AdminChatCommands_Build";

        private void LoadBuildStates()
        {
            try { _build = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, BuildState>>(BuildDataFile); }
            catch (System.Exception e) { PrintWarning("Could not read build data, starting empty: " + e.Message); }
            if (_build == null) _build = new Dictionary<ulong, BuildState>();
            foreach (var state in _build.Values) Migrate(state);
            try { _plots = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, PlotSettings>>(PlotDataFile); }
            catch (System.Exception e) { PrintWarning("Could not read the settings of the plots: " + e.Message); }
            if (_plots == null) _plots = new Dictionary<ulong, PlotSettings>();
            BuildState now;
            foreach (var pair in _plots) if (pair.Value.On != null && _build.TryGetValue(pair.Key, out now)) pair.Value.Of[pair.Value.On] = now;      // one and the same object again
        }

        // switch and item of an older version -> entry in AutoParts
        private static readonly string[][] OldParts =
        {
            new[] { "AutoDoor", "Door", "wall.doorway" }, new[] { "AutoDoor", "DoubleDoor", "wall.frame" }, new[] { "AutoHatch", "Hatch", "floor.frame" },
            new[] { "AutoHatch", "TriangleHatch", "floor.triangle.frame" }, new[] { "AutoWindow", "Window", "wall.window" }, new[] { "AutoWindow", "Embrasure", "shutter" }
        };

        private static void Migrate(BuildState s)
        {
            string item;
            if (s.AutoParts.TryGetValue("wall.window", out item) && item.StartsWith("shutter.")) { s.AutoParts.Remove("wall.window"); s.AutoParts["shutter"] = item; }
            if (!s.Triangles && s.AutoParts.TryGetValue("floor.frame", out item)) s.AutoParts["floor.triangle.frame"] = item.Replace("floor.", "floor.triangle.");
            s.Triangles = true;
            if (s.HatchLock == null) s.HatchLock = s.AutoLock;
            if (s.Old != null)
            {
                System.Func<string, string> old = name => { Newtonsoft.Json.Linq.JToken value; return s.Old.TryGetValue(name, out value) ? value.ToString() : ""; };
                foreach (var p in OldParts)
                    if (old(p[1]) != "" && !s.AutoParts.ContainsKey(p[2])) (old(p[0]) == "True" ? s.AutoParts : s.PartWas)[p[2]] = old(p[1]);
                Newtonsoft.Json.Linq.JToken skins;
                var skinOf = s.Old.TryGetValue("SkinOf", out skins) ? skins.ToObject<Dictionary<int, ulong>>() : null;
                if (skinOf != null) foreach (var pair in skinOf) if (pair.Key > 0 && !s.Skins.ContainsKey(pair.Key)) s.Skins[pair.Key] = pair.Value;
                s.Old = null;
            }
            if (s.SkinId != 0 && s.GradeType > 0) s.Skins[s.GradeType] = s.SkinId;
        }

        // RCON: files of both older versions load, nothing of them is lost
        [ConsoleCommand("migrate.test")]
        private void ConMigrateTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            System.Func<string, BuildState> load = json => { var s = Newtonsoft.Json.JsonConvert.DeserializeObject<BuildState>(json); Migrate(s); return Newtonsoft.Json.JsonConvert.DeserializeObject<BuildState>(Newtonsoft.Json.JsonConvert.SerializeObject(s)); };
            System.Func<BuildState, string> show = s => (s.TurretGun?.Name ?? "none") + " " + string.Join(",", s.AutoParts.OrderBy(p => p.Key, System.StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value)) + " was " + string.Join(",", s.PartWas.Keys) + " skins " + string.Join(",", s.Skins.Select(p => p.Key + "=" + p.Value)) + " hatch " + s.HatchLock;
            string a = show(load("{\"GradeType\":3,\"SkinId\":10221,\"SkinOf\":{\"-1\":0,\"2\":10220},\"AutoDoor\":true,\"AutoHatch\":false,\"AutoWindow\":true,\"Door\":\"door.hinged.wood\",\"DoubleDoor\":\"\",\"Hatch\":\"floor.grill\",\"Window\":\"wall.window.bars.wood\",\"Embrasure\":\"shutter.metal.embrasure.a\",\"TurretGun\":\"rifle.ak\",\"RotateKey\":true,\"AutoLock\":false,\"HatchLock\":true}"));
            string b = show(load("{\"GradeType\":2,\"SkinId\":0,\"Skins\":{\"2\":0},\"AutoParts\":{\"floor.frame\":\"floor.grill\",\"wall.window\":\"shutter.metal.embrasure.b\"},\"TurretGun\":{\"Name\":\"smg.mp5\",\"Ammo\":\"ammo.pistol\",\"Skin\":0,\"Mods\":[]},\"GunTab\":\"rifle\",\"AutoLock\":false}"));
            bool good = a == "rifle.ak shutter=shutter.metal.embrasure.a,wall.doorway=door.hinged.wood,wall.window=wall.window.bars.wood was floor.frame skins 2=10220,3=10221 hatch True"
                && b == "smg.mp5 floor.frame=floor.grill,floor.triangle.frame=floor.triangle.grill,shutter=shutter.metal.embrasure.b was  skins 2=0 hatch False";
            Puts("migrate.test: " + (good ? "PASS" : "FAIL\n" + a + "\n" + b));
        }

        private void SaveBuildStates()
        {
            Interface.Oxide.DataFileSystem.WriteObject(BuildDataFile, _build);
            Interface.Oxide.DataFileSystem.WriteObject(PlotDataFile, _plots);
        }

        // ---------- every plot has settings of its own: _build holds those of the plot he is on ----------

        private const string PlotDataFile = "AdminChatCommands_Plots";
        private class PlotSettings { public string On; public Dictionary<string, BuildState> Of = new Dictionary<string, BuildState>(); }       // On = the plot whose settings are in _build
        private Dictionary<ulong, PlotSettings> _plots = new Dictionary<ulong, PlotSettings>();

        // His settings on the plot of a teammate have the owner in their name: later the island may belong to somebody else
        private static string SettingsKey(string plot, ulong player, ulong owner) => owner == 0 || owner == player ? plot : plot + "@" + owner;

        // Lobby: he builds on this island from now on. A new one starts with the settings he had last, but without symmetry;
        // the plot of a teammate with a copy of what its owner has there, symmetry included
        private void PlotEntered(BasePlayer player, string plot, ulong owner = 0)
        {
            PlotSettings mine, his;
            BuildState host = null;
            string key = SettingsKey(plot, player.userID, owner);
            if (key != plot && _plots.TryGetValue(owner, out his)) his.Of.TryGetValue(plot, out host);
            if (!_plots.TryGetValue(player.userID, out mine)) _plots[player.userID] = mine = new PlotSettings();
            if (mine.On == key && mine.Of.ContainsKey(key)) return;
            var last = StateOf(player);
            last.Pick = null;
            BuildState next;
            if (!mine.Of.TryGetValue(key, out next)) mine.Of[key] = next = host != null ? HostCopy(host, last) : mine.On == null ? last : FreshCopy(last);     // the very first plot: settings from before plots had their own
            mine.On = key;
            _build[player.userID] = next;
            SaveBuildStates();
            Moved(player);
            Refresh(player);
            GradeBar(player, player.GetActiveItem());
        }

        private static BuildState CopyOf(BuildState from) => Newtonsoft.Json.JsonConvert.DeserializeObject<BuildState>(Newtonsoft.Json.JsonConvert.SerializeObject(from));

        // everything about building as the owner has it; his lock code, HUD and keys stay his, the guest keeps his own
        private static BuildState HostCopy(BuildState host, BuildState own)
        {
            var s = CopyOf(host);
            s.LockCode = own.LockCode;
            s.GradeKeys = own.GradeKeys;
            s.BarOff = own.BarOff;
            s.MiddleOff = own.MiddleOff;
            s.KeepTools = own.KeepTools;
            return s;
        }

        private static BuildState FreshCopy(BuildState from)
        {
            var s = CopyOf(from);
            s.HasCenter = s.Enabled = false;
            s.CenterX = s.CenterY = s.CenterZ = s.Axis = 0f;
            s.CenterInfo = "";
            s.Orders.Clear();
            s.Shape.Clear();
            s.Order = 0;
            return s;
        }

        // PlotTools: another base comes to this island. The settings he has now stay the pattern for the next plot
        private void ForgetPlot(ulong id, string key)
        {
            PlotSettings mine;
            if (_plots.TryGetValue(id, out mine)) mine.Of.Remove(key);
            foreach (var guest in _plots.Values) guest.Of.Remove(key + "@" + id);
        }

        // after a reload: the settings of the plot this part stands on, else those he has now
        private BuildState StateAt(ulong owner, BaseEntity e)
        {
            PlotSettings mine;
            BuildState s;
            string key = _plots.TryGetValue(owner, out mine) && mine.Of.Count > 1 ? PlotTools?.Call("IslandOf", e) as string : null;
            if (key != null) key = mine.Of.Keys.Where(k => k == key || k.StartsWith(key + "@")).OrderBy(k => k == mine.On ? 0 : 1).FirstOrDefault();
            return key != null && mine.Of.TryGetValue(key, out s) || _build.TryGetValue(owner, out s) ? s : null;
        }

        // RCON: every plot keeps its own settings, a new one starts with a copy without symmetry
        [ConsoleCommand("plotsettings.test")]
        private void ConPlotSettingsTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", new Vector3(0f, 720f, 0f)) as BasePlayer;
            bot.enableSaving = false;
            bot.userID = 9301UL;
            bot.UserIDString = "9301";
            bot.Spawn();
            var guest = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", new Vector3(3f, 720f, 0f)) as BasePlayer;
            guest.enableSaving = false;
            guest.userID = 9302UL;
            guest.UserIDString = "9302";
            guest.Spawn();
            try
            {
                var a = StateOf(bot);
                a.HasCenter = a.Enabled = true; a.Orders.Add(4); a.CenterX = 5f;
                a.GradeType = 2; a.LockCode = "1234"; a.AutoParts["wall.doorway"] = "door.hinged.metal";
                PlotEntered(bot, "one");
                if (StateOf(bot) != a || a.ActiveOrder != 4) problems.Add("the first plot loses the settings from before");
                PlotEntered(bot, "two");
                var b = StateOf(bot);
                if (b == a || b.GradeType != 2 || b.LockCode != "1234" || b.AutoParts.Count != 1) problems.Add("a new plot does not start with the settings he had");
                if (b.HasCenter || b.ActiveOrder != 0 || b.Orders.Count != 0) problems.Add("a new plot starts with symmetry");
                b.GradeType = 3; b.AutoParts.Clear();
                PlotEntered(bot, "one");
                if (StateOf(bot) != a || a.GradeType != 2 || a.ActiveOrder != 4 || a.AutoParts.Count != 1) problems.Add("the first plot does not keep its own settings");
                SaveBuildStates();
                LoadBuildStates();
                a = StateOf(bot);
                if (a.GradeType != 2 || _plots[9301].Of["one"] != a) problems.Add("the settings are not the same object after loading");
                PlotEntered(bot, "two");
                if (StateOf(bot).GradeType != 3) problems.Add("the second plot forgets its settings after loading");
                // a teammate comes along: first a copy of what the owner has there, symmetry too, then his own
                var own = StateOf(guest);
                own.GradeType = 1; own.LockCode = "9999";
                PlotEntered(guest, "home", 9302);
                PlotEntered(guest, "one", 9301);
                var copy = StateOf(guest);
                if (copy == a || copy.GradeType != 2 || copy.ActiveOrder != 4 || copy.CenterX != 5f || copy.AutoParts.Count != 1) problems.Add("a guest does not start with the settings of the owner");
                if (copy.LockCode != "9999") problems.Add("a guest gets the lock code of the owner");
                copy.GradeType = 4; copy.Enabled = false; copy.AutoParts.Clear();
                if (a.GradeType != 2 || a.ActiveOrder != 4 || a.AutoParts.Count != 1) problems.Add("a guest changes the settings of the owner");
                PlotEntered(guest, "home", 9302);
                if (StateOf(guest) != own || own.GradeType != 1 || own.HasCenter) problems.Add("back home a guest does not have his own settings");
                PlotEntered(guest, "one", 9301);
                if (StateOf(guest) != copy || copy.GradeType != 4 || copy.ActiveOrder != 0) problems.Add("the second visit does not bring back what the guest had there");
                PlotEntered(guest, "home", 9302);
                ForgetPlot(9301, "one");
                if (_plots[9302].Of.Count != 1) problems.Add("a guest keeps settings for a base that is gone");
                PlotEntered(bot, "one");
                if (StateOf(bot).GradeType != 3 || StateOf(bot).HasCenter) problems.Add("a plot with another base keeps old settings");
            }
            catch (System.Exception e) { problems.Add("stopped: " + e); }
            finally { foreach (var id in new[] { 9301UL, 9302UL }) { _build.Remove(id); _plots.Remove(id); _where.Remove(id); } SaveBuildStates(); bot.Kill(); guest.Kill(); }
            Puts("plotsettings.test: " + (problems.Count == 0 ? "PASS" : "FAIL\n" + string.Join("\n", problems)));
        }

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
            if (!_build.TryGetValue(id, out state)) _build[id] = state = new BuildState { Triangles = true, HatchLock = true };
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

        private readonly HashSet<ulong> _grading = new HashSet<ulong>();
        private static BuildingBlock _changingBlock;

        // Only suppress synchronous support checks near the collider being replaced.
        private static bool PlotGroundPrefix(GroundWatch __instance)
        {
            return _changingBlock == null || (__instance.transform.position - _changingBlock.transform.position).sqrMagnitude > 64f;
        }

        private static bool MatchesPlotGrade(BuildingBlock b, BuildingGrade.Enum target, ulong skin, uint colour)
        {
            return b.grade == target && b.skinID == skin && (colour == 0 || ColourOf(b) == colour);
        }

        private bool SetPlotMaterial(BuildingBlock block, BuildingGrade.Enum target, ulong skin, uint colour)
        {
            if (block == null || block.IsDestroyed || block is BoatBuildingBlock || block.GetParentEntity() != null ||
                block.blockDefinition == null || !block.blockDefinition.grades.Any(g => g != null && g.gradeBase != null && g.gradeBase.type == target && g.gradeBase.skin == skin)) return false;
            if (MatchesPlotGrade(block, target, skin, colour)) return true;
            bool materialChanged = block.grade != target;
            bool pipes = block.CheckForPipesOnModelChange, items = block.CheckForDeployablesOnModelChange;
            var previous = _changingBlock;
            try
            {
                _changingBlock = block;
                block.CheckForPipesOnModelChange = block.CheckForDeployablesOnModelChange = false;
                ChangeGrade(block, target, skin, colour == 0 ? (uint?)null : colour);
                if (materialChanged) block.SetHealthToMax();
                block.SendNetworkUpdate();
                return MatchesPlotGrade(block, target, skin, colour);
            }
            finally
            {
                _changingBlock = previous;
                if (block != null && !block.IsDestroyed)
                {
                    block.CheckForPipesOnModelChange = pipes;
                    block.CheckForDeployablesOnModelChange = items;
                }
            }
        }

        private object[] OwnedBuildPlot(BasePlayer player)
        {
            if (player == null || !player.IsConnected || !HasBuffs(player)) return null;
            var plot = Lobby?.Call("PlotInfo", player) as object[];
            return plot != null && plot[3] is true ? plot : null;
        }

        [ChatCommand("bgradeall")]
        private void CmdPlotGrade(BasePlayer player, string command, string[] args)
        {
            int g;
            switch (args.Length == 1 ? args[0].ToLowerInvariant() : "")
            {
                case "0": case "twig": case "twigs": case "zweige": g = 0; break;
                case "1": case "wood": case "holz": g = 1; break;
                case "2": case "stone": case "stein": g = 2; break;
                case "3": case "metal": case "metall": g = 3; break;
                case "4": case "hqm": case "armored": case "armoured": g = 4; break;
                default: SendReply(player, "/bgradeall twig | wood | stone | metal | hqm"); return;
            }
            ApplyPlotGrade(player, (BuildingGrade.Enum)g);
        }

        [ConsoleCommand("menu.plotgrade")]
        private void MenuPlotGrade(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var selected = ChosenGrade(StateOf(player));
            ApplyPlotGrade(player, selected == null ? BuildingGrade.Enum.Twigs : selected.Grade);
        }

        private void ApplyPlotGrade(BasePlayer player, BuildingGrade.Enum target)
        {
            var plot = OwnedBuildPlot(player);
            if (plot == null) { SendReply(player, "Only on a build plot of you or your team."); return; }
            var state = StateOf(player);
            ulong skin = 0;
            if (target != BuildingGrade.Enum.Twigs) state.Skins.TryGetValue((int)target, out skin);
            uint colour = DetailOf(skin) == null ? 0u : (state.ContainerColour != 0 ? state.ContainerColour : PlayerColour(player, skin));
            ulong id = player.userID;
            if (!_grading.Add(id)) { UiKit.Toast(player, "Plot change already running.", "info"); return; }
            var center = (Vector3)plot[1];
            string key = (string)plot[0];
            int changed = 0, skipped = 0, index = 0;
            var blocks = Nearby<BuildingBlock>(player).Where(b => !(b is BoatBuildingBlock) && !MatchesPlotGrade(b, target, skin, colour)).ToList();
            if (blocks.Count > 0) IslandStep(player, Mark(player, "before a new grade for the plot"));
            System.Action step = null;
            step = () =>
            {
                bool pending = false;
                try
                {
                    var now = OwnedBuildPlot(player);
                    if (now == null || (string)now[0] != key || (Vector3)now[1] != center) return;
                    int end = Mathf.Min(index + 48, blocks.Count);
                    while (index < end)
                    {
                        var b = blocks[index++];
                        if (b == null || b.IsDestroyed || MatchesPlotGrade(b, target, skin, colour)) continue;
                        if (SetPlotMaterial(b, target, skin, colour)) changed++; else skipped++;
                    }
                    if (index < blocks.Count) { NextTick(step); pending = true; return; }
                    string result = changed + " blocks changed to " + target + (skipped > 0 ? ", " + skipped + " unsupported" : "") + ".";
                    SendReply(player, result);
                    UiKit.Toast(player, result, "hammer", UiKit.Build);
                    foreach (var building in blocks.Where(b => b != null && !b.IsDestroyed).GroupBy(b => b.buildingID)) BaseManager?.Call("OnStructureUpgrade", building.First(), player);     // for the recording
                }
                finally { if (!pending) _grading.Remove(id); }
            };
            step();
        }

        [ChatCommand("bgrade")]
        private void CmdBgrade(BasePlayer player, string command, string[] args)
        {
            if (args.Length > 0 && args[0].ToLowerInvariant() == "all") GradeAll(player, args.Skip(1).ToList());
            else if (args.Length > 0 && args[0].ToLowerInvariant() == "hammer") ToggleGradeHammer(player);
            else CmdMenu(player, command, args);
        }

        // ---------- /bgrade hammer: left mouse held paints the chosen grade, CTRL + right click one grade down; on until switched off ----------

        private void ToggleGradeHammer(BasePlayer player)
        {
            if (!IsBuffAllowed(player)) return;
            var state = StateOf(player);
            state.HammerOff = !state.HammerOff;
            SaveBuildStates();
            SendReply(player, !state.HammerOff
                ? "<color=#40ff40>Grade hammer on.</color> <color=#ffd966>Hold left click</color> with your hammer and sweep over parts: they get exactly the grade and skin you picked. <color=#ffd966>Ctrl + right click</color> one grade down. Symmetry counts. Off: /bgrade hammer"
                : "Grade hammer off.");
        }

        private const float PaintInterval = 0.08f;

        private class Brush { public float Next, At; public ulong Last; public Step Step; public readonly HashSet<BuildingBlock> Done = new HashSet<BuildingBlock>(); }
        private readonly Dictionary<ulong, Brush> _brushes = new Dictionary<ulong, Brush>();

        private Brush BrushOf(ulong id)
        {
            Brush brush;
            if (!_brushes.TryGetValue(id, out brush)) _brushes[id] = brush = new Brush();
            return brush;
        }

        // One state of the island per sweep. Clicks that follow at once belong to it, as long as nothing else was done in between
        private void MarkSweep(BasePlayer player)
        {
            if (player == null) return;
            var brush = BrushOf(player.userID);
            bool same = Time.realtimeSinceStartup - brush.At < 3f && StepsOf(_undo, player.userID).LastOrDefault() == brush.Step;
            brush.At = Time.realtimeSinceStartup;
            if (same) return;
            IslandStep(player, Mark(player, "before painting"));
            brush.Step = StepsOf(_undo, player.userID).LastOrDefault();
        }

        // every tick while the left mouse is held; first = just pressed, only then it answers what does not work
        private void Paint(BasePlayer player, BuildState state, bool first)
        {
            var brush = BrushOf(player.userID);
            if (first) brush.Last = 0;
            else if (Time.realtimeSinceStartup < brush.Next) return;
            brush.Next = Time.realtimeSinceStartup + PaintInterval;
            RaycastHit hit;
            if (!Physics.Raycast(player.eyes.HeadRay(), out hit, HammerRemoveRange, _removeMask, QueryTriggerInteraction.Ignore)) return;
            var block = hit.GetEntity() as BuildingBlock;
            if (block == null || block.IsDestroyed || block.net == null || block.net.ID.Value == brush.Last) return;
            if (ChosenGrade(state) == null || BaseManager?.Call("MarksArea", player) is true) return;      // twig picked, or the hammer marks an area to save
            if (BaseManager?.Call("HiddenFor", player, block) is true) { if (first) UiKit.Toast(player, "A part hidden by /showtc is in the way", "triangle-alert", UiKit.Warn); return; }
            brush.Last = block.net.ID.Value;
            if (Theirs(player, block)) { if (first) UiKit.Toast(player, NotYours, "triangle-alert", UiKit.Warn); return; }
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
            foreach (var b in new[] { block }.Concat(Mine(player, SymmetricTwins(block, state))))
            {
                if (b.grade == chosen.Grade && b.skinID == skin && (colour == 0 || ColourOf(b) == 0 || ColourOf(b) == colour)) continue;
                if (changed.Count == 0) MarkSweep(player);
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
            if (BaseManager?.Call("HiddenFor", player, block) is true) { UiKit.Toast(player, "A part hidden by /showtc is in the way", "triangle-alert", UiKit.Warn); return; }
            if (Theirs(player, block)) { UiKit.Toast(player, NotYours, "triangle-alert", UiKit.Warn); return; }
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
            changed.AddRange(Mine(player, SymmetricTwins(block, state)));
            MarkSweep(player);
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

        // /bgrade all <1-4 | grade | skin> [force]: the parts of the build island around the player, elsewhere his own, in this look. Without force only what is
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
            var here = OnIsland(player);        // on a build island whoever built it
            foreach (var networkable in BaseNetworkable.serverEntities)
            {
                var block = networkable as BuildingBlock;
                if (block == null || block.IsDestroyed || (here != null ? !here(block) : block.OwnerID != player.userID) || (block.transform.position - player.transform.position).sqrMagnitude > GradeAllRadius * GradeAllRadius) continue;
                if (block.grade == option.Grade && block.skinID == option.Skin || block.blockDefinition == null || block.blockDefinition.GetGrade(option.Grade, option.Skin) == null) continue;
                if (Theirs(player, block)) continue;
                if (!force && block.grade > option.Grade) { higher++; continue; }
                blocks.Add(block);
            }
            string more = higher > 0 ? " " + higher + " better parts stay, add force to change them too." : "";
            if (blocks.Count == 0) { SendReply(player, "Nothing to change to " + GradeName(option) + "." + more); return; }
            SendReply(player, blocks.Count + " parts become " + GradeName(option) + "." + more);
            IslandStep(player, Mark(player, "before /bgrade all"));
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

        private const string ToolsPage = "tools", PlotPage = "plot";

        private static readonly Dictionary<BuildingGrade.Enum, string> GradeIcons = new Dictionary<BuildingGrade.Enum, string>
        {
            { BuildingGrade.Enum.Twigs, "building.planner" },
            { BuildingGrade.Enum.Wood, "wood" },
            { BuildingGrade.Enum.Stone, "stones" },
            { BuildingGrade.Enum.Metal, "metal.fragments" },
            { BuildingGrade.Enum.TopTier, "metal.refined" }
        };

        private static string F(float v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

        private readonly Dictionary<ulong, Color[]> _palettes = new Dictionary<ulong, Color[]>();

        private static readonly Dictionary<ulong, ConstructionSkin_CustomDetail> _details = new Dictionary<ulong, ConstructionSkin_CustomDetail>();

        // skins with colours, like the container, have this part on their prefab
        private static ConstructionSkin_CustomDetail DetailOf(ulong skin)
        {
            ConstructionSkin_CustomDetail detail;
            if (skin == 0 || _details.TryGetValue(skin, out detail)) return skin == 0 ? null : _details[skin];
            var grade = PrefabAttribute.server.Find<Construction>(StringPool.Get(FoundationPrefab))?.grades.FirstOrDefault(g => g != null && g.gradeBase != null && g.gradeBase.skin == skin && g.skinObject != null && !string.IsNullOrEmpty(g.skinObject.resourcePath));
            var prefab = grade != null ? GameManager.server.FindPrefab(grade.skinObject.resourcePath) : null;
            return _details[skin] = prefab != null ? prefab.GetComponent<ConstructionSkin_CustomDetail>() : null;
        }

        // colour id n is entry n - 1
        private Color[] PaletteFor(GradeOption option)
        {
            if (option == null || option.Skin == 0) return null;
            Color[] palette;
            if (_palettes.TryGetValue(option.Skin, out palette)) return palette;
            var colours = DetailOf(option.Skin)?.colorDataset;
            if (colours != null) palette = colours.colorDataEntries.Select(e => e.radialSelectMenuColor).ToArray();
            _palettes[option.Skin] = palette;
            return palette;
        }

        // the tiles; "Details" on some of them leads to the pages Auto and Power
        private void ShowMenu(BasePlayer player)
        {
            if (_grades.Count == 0) LoadGradeOptions();
            var state = StateOf(player);
            SaveBuildStates(); // every menu change ends here, so this is the one save point
            if (UiKit.PageOf(player) != ToolsPage) SetTab(player.userID, "page", "tiles");
            bool tiles = TabOf(player.userID, "page") == "tiles";
            UiKit.ShowBuild(player, ToolsPage, !BoardTabs(player), tiles, ui => { if (tiles) DrawTools(ui, player, state); else DrawToolPage(ui, player.userID, state); });
            GradeBar(player, player.GetActiveItem());
        }

        // the tab Plot, also called by BaseManager and PlotTools
        private void OpenPlot(BasePlayer player)
        {
            if (player == null || !IsBuffAllowed(player)) return;
            if (_grades.Count == 0) LoadGradeOptions();
            UiKit.ShowBuild(player, PlotPage, !BoardTabs(player), false, ui => DrawPlotPage(ui, player, StateOf(player)));
        }

        private bool BoardTabs(BasePlayer player) => BaseManager != null && (player.IsAdmin || Lobby?.Call("CanUseBases", player) is true);

        // draws the page again he is on, false: none of these is open
        private bool Redraw(BasePlayer player)
        {
            string page = UiKit.PageOf(player);
            if (page == ToolsPage) ShowMenu(player);
            else if (page == PlotPage) { SaveBuildStates(); OpenPlot(player); }
            else return false;
            return true;
        }

        // after a menu command: a key can send it too, then the page stays closed and a toast says what changed
        private void Refresh(BasePlayer player, string told = null)
        {
            if (Redraw(player)) return;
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
            ui.Secondary(doors, 10, 122, 64, 24, "Open all", "menu.run doors", null, 12);
            ui.Secondary(doors, 78, 122, 64, 24, "Close all", "menu.run doors close", null, 12);
            ui.Secondary(doors, 146, 122, 70, 24, "All doors", "menu.card page auto", null, 12);
            ui.Switch(doors, 10, 151, 206, state.LockCode.Length > 0 ? "Code lock  " + state.LockCode : "Code lock", state.AutoLock, "menu.autolock");
            string windows = AutoTile(ui, 1, 1, "Auto windows", state, new[] { "wall.window", "shutter" }, 56f,
                "wall.window.bars.wood", "wall.window.bars.metal", "wall.window.bars.toptier", "wall.window.glass.reinforced", "shutter.metal.embrasure.a", "shutter.metal.embrasure.b");
            ui.Secondary(windows, 10, 151, 206, 24, "All windows", "menu.card page auto", null, 12);
            string hatch = AutoTile(ui, 2, 1, "Auto hatch", state, new[] { "floor.frame", "floor.triangle.frame" }, 76f, "floor.ladder.hatch", "floor.grill");
            ui.Text(hatch, 10, 112, 206, 36, "Goes into every floor frame you build, square or triangle.", 12, ui.T.Muted, TextAnchor.UpperLeft);
            ui.Secondary(hatch, 10, 151, 206, 24, "All hatches", "menu.card page auto", null, 12);
            DrawPowerTile(ui, state);
            DrawTurretTile(ui, player.userID, state);
            DrawVehicleTile(ui, player.IsAdmin ? 1 : 2);
            DrawBoxTile(ui);
            if (player.IsAdmin) DrawRamboTile(ui, player);
        }

        private static string GradeName(GradeOption option) => option.Skin == 0 && option.Name == "Default" ? "Default" : option.Name.Replace("Upgrade to ", "");

        // a cell of a strip: { label, command } = button, with a third word "on"/"off" = switch
        private void DrawStrips(UiKit.Ui ui, BasePlayer player, BuildState state)
        {
            // everybody has a time of his own with SkyControl, without it only admins set the one of the server
            bool sky = SkyControl != null, time = sky || Listed(player.userID);
            float row = Mathf.Min((UiKit.BoardPage - (time ? 4 * 40f - 8f : 3 * 40f - 8f)) / (time ? 13f : 12f), 39f), y = 0f;
            var bases = BaseManager?.Call("MenuState", player) as bool[] ?? new bool[2];
            System.Func<bool, string> sw = on => on ? "on" : "off";

            var personal = new List<string[]>
            {
                new[] { "Noclip", "menu.run noclip", sw(player.IsFlying) }, new[] { "God mode", "menu.run god", sw(_godPlayers.Contains(player.userID)) },
                new[] { "Middle mouse", "menu.middle", sw(!state.MiddleOff) }, new[] { "Heal", "menu.run heal" },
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
            var selected = ChosenGrade(state);
            string card = ui.Tile(ui.Root, Col(0), Row(0), 2 * TileW + 8.6f, TileH, "Building grade", "You build in " + (selected == null ? "twig" : GradeName(_skins[selected.Grade][0])));
            int g = 0;
            foreach (var grade in GradeIcons)
            {
                if (grade.Key != BuildingGrade.Enum.Twigs && !_skins.ContainsKey(grade.Key)) continue;
                string cell = ui.Pick(card, 10 + g++ * 89, 30, 85, 53, (selected == null ? BuildingGrade.Enum.Twigs : selected.Grade) == grade.Key, "menu.gradeset " + (int)grade.Key);
                ui.Item(cell, grade.Value, 25, 1, 35);
                ui.Text(cell, 0, 36, 85, 16, GradeWords[(int)grade.Key], 11, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            }
            ui.Switch(card, 10, 156, 206, "Upgrade with hammer", !state.HammerOff, "menu.run bgrade hammer");
            ui.Switch(card, 244, 156, 206, "Show on HUD", !state.BarOff, "grade.hud");
            if (selected == null) return;
            var skins = _skins[selected.Grade];
            for (int i = 0; i < skins.Count && i < 6; i++)
            {
                string cell = ui.Pick(card, 10 + i % 3 * 148, 87 + i / 3 * 24, 144, 22, skins[i].Skin == selected.Skin, "menu.skinset " + skins[i].Skin);
                ui.Text(cell, 0, 0, 144, 22, skins[i].Skin == 0 ? "Default" : GradeName(skins[i]), 12, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            }
            // container colours, only for skins that have a palette
            var palette = PaletteFor(selected);
            if (palette == null || palette.Length == 0) return;
            DrawPalette(ui, card, 10, 135, 441, 18, palette, state.ContainerColour);
        }

        private static void DrawPalette(UiKit.Ui ui, string parent, float x, float y, float w, float h, Color[] palette, uint chosen)
        {
            float step = Mathf.Min(w / palette.Length, 40f);
            for (int i = 0; i < palette.Length; i++)
            {
                uint index = (uint)(i + 1);
                var c = palette[i];
                string color = F(c.r) + " " + F(c.g) + " " + F(c.b) + " 1";
                string cell = ui.Tap(parent, x + i * step, y, step - 4, h, "menu.colour " + index, color, UiKit.Alpha(color, 0.8f), UiKit.Alpha(color, 0.6f), 0);
                if (chosen == index) ui.Outline(cell, 0, 0, step - 4, h, UiKit.White, 0, 2);
            }
        }

        // a server cannot hear or bind the arrow keys: both lines for F1, to copy
        private static readonly string[] KeyBinds = { "bind leftarrow grade.prev", "bind rightarrow grade.next" };

        [ConsoleCommand("grade.copy")]
        private void ConGradeCopy(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            state.Copying = arg.GetInt(0, 0);
            GradeBar(player, player.GetActiveItem());
            state.Copying = 0;          // drawn again for something else it is a button again and does not take the keyboard
        }

        [ConsoleCommand("grade.hud")]
        private void ConGradeHud(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            state.BarOff = !state.BarOff;
            GradeBar(player, player.GetActiveItem());
            Refresh(player);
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
            GradeOption ask = state.AskGrade > 0 ? FindGrade(state.AskGrade.ToString()) : null;
            if (ask != null)
            {
                ui.Text(card, 10, 50, 206, 60, "All your parts within " + GradeAllRadius + " m become " + GradeName(ask) + ", better ones too?", 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Primary(card, 10, 145, 100, 28, "Change all", "menu.run bgrade all " + state.AskGrade + " force", ui.T.Accent, null, 13);
                ui.Secondary(card, 116, 145, 100, 28, "Cancel", "menu.askgrade 0");
                return;
            }
            ui.Text(card, 10, 34, 206, 18, "CHANGE ALL YOUR PARTS", 11, ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
            int i = 0;
            foreach (var grade in GradeIcons.Where(x => x.Key != BuildingGrade.Enum.Twigs))
            {
                string cell = ui.Pick(card, 10 + i * 52, 60, 50, 113, false, "menu.askgrade " + (int)grade.Key);
                ui.Item(cell, grade.Value, 4, 24, 42);
                ui.Text(cell, 0, 84, 50, 16, new[] { "WOOD", "STONE", "METAL", "HQM" }[i++], 11, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            }
        }

        private static void DrawPowerTile(UiKit.Ui ui, BuildState state)
        {
            string card = ui.Tile(ui.Root, Col(3), Row(1), TileW, TileH, "Electricity", null, "menu.autopower", state.AutoPower);
            int i = 0;
            foreach (var item in new[] { "autoturret", "samsite", "guntrap", "electric.teslacoil", "searchlight", "elevator" })
            {
                string cell = ui.Pick(card, 10 + i % 3 * 70, 32 + i / 3 * 52, 66, 48, state.AutoPower || state.PowerTypes.Contains(item), "menu.powertype " + item);
                ui.Item(cell, item, 13, 4, 40);
                i++;
            }
            ui.Text(card, 10, 137, 136, 40, state.AutoPower ? "All runs without wires, with ammo and lift buttons." : "Only what you pick runs without wires.", 11, ui.T.Muted);
            ui.Secondary(card, 146, 151, 70, 24, "Details", "menu.card page power", null, 12);
        }

        private void DrawTurretTile(UiKit.Ui ui, ulong id, BuildState state)
        {
            string card = ui.Tile(ui.Root, Col(0), Row(2), TileW, TileH, "Turret autofill", null, "menu.set gun", state.TurretFill), tab = TabOf(id, "gun");
            ui.Segments(card, 10, 32, 206, 24, CardTabs["gun"], tab, "menu.card gun", 11);
            var guns = _guns[tab];
            string mine = state.TurretGun?.Name ?? TurretGun;
            for (int i = 0; i < guns.Count && i < 8; i++)
                ui.Item(ui.Pick(card, 10 + i % 4 * 52, 60 + i / 4 * 44, 50, 41, guns[i] == mine, "menu.turretgun " + guns[i]), guns[i], 7, 2, 36);
            ui.Secondary(card, 10, 150, 132, 25, "Gun from my hotbar", "menu.turretgun mine", null, 12);
            ui.Secondary(card, 146, 150, 70, 25, "Details", "menu.card page power", null, 12);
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
        private string AutoTile(UiKit.Ui ui, int col, int row, string title, BuildState state, string[] hosts, float high, params string[] items)
        {
            bool on = hosts.Any(h => state.AutoParts.ContainsKey(h));
            string card = ui.Tile(ui.Root, Col(col), Row(row), TileW, TileH, title, null, "menu.auto " + (on ? "off " : "on ") + string.Join(" ", hosts), on);
            int columns = items.Length < 3 ? items.Length : 3;
            float w = (206f - (columns - 1) * 4f) / columns, size = Mathf.Min(high - 6f, w - 8f, 60f);
            for (int i = 0; i < items.Length; i++)
            {
                string host = HostOf(items[i]), chosen;
                bool mine = state.AutoParts.TryGetValue(host, out chosen) && chosen == items[i];
                ui.Item(ui.Pick(card, 10 + i % columns * (w + 4f), 32 + i / columns * (high + 3f), w, high, mine, "menu.auto pick " + items[i] + (host == "floor.frame" ? " " + items[i].Replace("floor.", "floor.triangle.") : "")), items[i], (w - size) / 2f, (high - size) / 2f, size);
            }
            return card;
        }

        // the entry in AutoParts an item belongs to, null: it fits nowhere
        private string HostOf(string item) => _fits.Where(f => f.Value.Contains(item)).Select(f => FitHosts[f.Key]).FirstOrDefault();

        private static readonly Dictionary<string, string> AutoDefault = new Dictionary<string, string>
            { { "wall.doorway", "door.hinged.metal" }, { "wall.frame", "wall.frame.garagedoor" }, { "wall.window", "wall.window.bars.metal" }, { "floor.frame", "floor.ladder.hatch" }, { "floor.triangle.frame", "floor.triangle.ladder.hatch" } };

        private static string[] Words(ConsoleSystem.Arg arg) => Enumerable.Range(0, arg.Args == null ? 0 : arg.Args.Length).Select(i => arg.GetString(i)).ToArray();

        // pick items (the chosen ones again = nothing any more), or on and off with the names of the hosts: on brings back what was there before
        [ConsoleCommand("menu.auto")]
        private void ConMenuAuto(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            AutoSwitch(StateOf(player), arg.GetString(0, ""), Words(arg).Skip(1).ToList());
            Refresh(player);
        }

        private void AutoSwitch(BuildState state, string what, List<string> words)
        {
            var parts = state.AutoParts;
            string now;
            if (what == "pick")
            {
                words.RemoveAll(w => HostOf(w) == null);
                bool none = words.All(w => parts.TryGetValue(HostOf(w), out now) && now == w);
                foreach (var word in words) if (none) parts.Remove(HostOf(word)); else parts[HostOf(word)] = word;
                return;
            }
            words.RemoveAll(w => !FitHosts.ContainsValue(w));
            if (what == "off")
            {
                foreach (var host in words) state.PartWas.Remove(host);
                foreach (var host in words) if (parts.TryGetValue(host, out now)) { state.PartWas[host] = now; parts.Remove(host); }
            }
            if (what != "on") return;
            var from = words.Any(state.PartWas.ContainsKey) ? state.PartWas : AutoDefault;
            foreach (var host in words) if (from.TryGetValue(host, out now)) parts[host] = now;
        }

        private static string PartPrefab(string item) => ItemManager.FindItemDefinition(item)?.GetComponent<ItemModDeployable>()?.entityPrefab?.resourcePath;

        // Where it sits in its frame, measured on saved bases: windows 1 m up, everything else at the origin of the part. The hatch
        // of a triangle frame sits in the middle of the triangle.
        private static BaseEntity PutIn(BuildingBlock host, string item, ulong owner)
        {
            bool triangle = host.ShortPrefabName == "floor.triangle.frame";
            string path = PartPrefab(item);
            if (path == null) return null;
            var at = triangle ? new Vector3(0f, 0f, 0.7f) : host.ShortPrefabName == "wall.window" ? Vector3.up : Vector3.zero;
            var e = GameManager.server.CreateEntity(path, host.transform.TransformPoint(at), host.transform.rotation * Quaternion.Euler(0f, triangle ? 90f : 0f, 0f));
            if (e == null) return null;
            e.OwnerID = owner;
            e.Spawn();
            (e as DecayEntity)?.AttachToBuilding(host.buildingID);
            return e;
        }

        private Step _joining;       // while the hook below runs: the part is undone together with its frame

        private void AutoPart(Planner planner, BasePlayer player, BuildingBlock host, Step step)
        {
            if (host == null || host.IsDestroyed || planner == null || !HasBuffs(player) || Foreign(player.userID, host.transform.position)) return;
            var state = StateOf(player);
            foreach (var key in host.ShortPrefabName == "wall.window" ? new[] { "wall.window", "shutter" } : new[] { host.ShortPrefabName })
            {
                string item;
                if (!state.AutoParts.TryGetValue(key, out item)) continue;
                var e = PutIn(host, item, player.userID);
                if (e == null) continue;
                var door = e as Door;
                if (door != null && state.DoorsOpen && !(door is LadderHatch) && !(key == "wall.window" && state.AutoParts.ContainsKey("shutter"))) door.SetOpen(true, true);
                // for every plugin it is placed by hand: code lock, symmetric copies, the recording of the base
                _joining = step;
                try { Interface.CallHook("OnEntityBuilt", planner, e.gameObject); }
                finally { _joining = null; }
            }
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
                "wall.window.bars.toptier", "wall.window.glass.reinforced", "shutter.metal.embrasure.a", "shutter.metal.embrasure.b", "floor.ladder.hatch", "floor.grill", "floor.triangle.ladder.hatch", "floor.triangle.grill" })
            {
                string host = HostOf(item);
                if (host == null) { bad.Add(item + " fits nowhere"); continue; }
                if (host == "shutter") host = "wall.window";
                var block = GameManager.server.CreateEntity("assets/prefabs/building core/" + host + "/" + host + ".prefab", at + Vector3.right * 6f * n++, Quaternion.Euler(0f, 37f, 0f)) as BuildingBlock;
                if (block == null) { bad.Add(host + " missing"); continue; }
                block.grounded = true;
                block.enableSaving = false;
                block.Spawn();
                block.AttachToBuilding(building);
                made.Add(block);
                var e = PutIn(block, item, 0);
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
            if (!BuildsWith(held) || !HasBuffs(player) || StateOf(player).BarOff) { _skinsOpen.Remove(player.userID); UiKit.Hide(player, GradeBarUi); return; }
            var state = StateOf(player);
            DrawGradeBar(player, state);
            if (NeedsKeyHint(player.userID, state)) base.SendReply(player, KeyHint);
        }

        private const string KeyHint = "<color=#FF6B12>Grade keys are not bound yet.</color> Press F1 and enter once (to copy: the bar at the bottom):\n<color=#ffd966>bind rightarrow grade.next</color>\n<color=#ffd966>bind leftarrow grade.prev</color>\nThen the arrow keys change the grade you build in.";
        private readonly HashSet<ulong> _keysHinted = new HashSet<ulong>();

        // the server cannot read binds: once per visit until one of the two commands has come from the player (the bar itself sends grade.set)
        private bool NeedsKeyHint(ulong id, BuildState state) => !state.GradeKeys && _keysHinted.Add(id);

        private void KeyStep(ConsoleSystem.Arg arg, int step)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            if (!state.GradeKeys)
            {
                state.GradeKeys = true;
                SaveBuildStates();
                GradeBar(player, player.GetActiveItem());
            }
            KeyGrade(player, step);
        }

        private void DrawGradeBar(BasePlayer player, BuildState state)
        {
            if (_grades.Count == 0) LoadGradeOptions();
            var chosen = ChosenGrade(state);
            int now = chosen == null ? 0 : (int)chosen.Grade;
            bool open = _skinsOpen.Contains(player.userID);
            var skins = open && chosen != null ? _skins[chosen.Grade] : new List<GradeOption>();
            var palette = open ? PaletteFor(chosen) : null;
            int columns = Mathf.Max(3, (skins.Count + 1) / 2), rows = open ? Mathf.Max(1, (skins.Count + columns - 1) / columns) : 0;
            // Right of the button "Skins" (Skins.cs), left of health and food; the skins open downwards, the buttons stay where the mouse is.
            // Not in "Hud": there the open inventory lies above it and takes the clicks.
            const float w = 258f, cell = 35.3f;
            bool binds = !open && !state.GradeKeys;          // until the arrow keys have been used once
            float h = 42f + rows * 20f + (palette != null ? 17f : 0f) + (open ? 3f : 0f) + (binds ? 48f : 0f), each = (w - 10f) / columns;
            UiKit.Panel(player, GradeBarUi, "Hud.Menu", 0.5f, 0f, 433, 105 - h, w, h, false, ui =>
            {
                ui.Text(ui.Root, 7, 1, 120, 17, "PLACING  <color=#FF6B12>" + GradeWords[now] + "</color>", 10, ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(ui.Root, 91, 1, 160, 17, "SKIN  <color=#FF6B12>" + (chosen == null || chosen.Skin == 0 ? "DEFAULT" : GradeName(chosen).ToUpperInvariant()) + "</color>", 10, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);
                // clickable while the mouse is free (inventory or chat open)
                for (int i = 0; i < GradeWords.Length; i++) BarCell(ui, 6 + i * cell, 18, cell - 1.6f, 20, GradeWords[i], "grade.set " + i, i == now);
                BarCell(ui, 6 + 5 * cell, 18, cell - 1.6f, 20, open ? "CLOSE" : "SKINS", "grade.skins", false);
                BarCell(ui, 6 + 6 * cell, 18, cell - 1.6f, 20, "MENU", "menu.open", false);
                if (open && skins.Count == 0) ui.Text(ui.Root, 7, 42, w - 14, 18, "Twig has no skins.", 10, ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
                for (int i = 0; i < skins.Count; i++)
                    BarCell(ui, 6 + i % columns * each, 42 + i / columns * 20, each - 2, 18, GradeName(skins[i]).ToUpperInvariant(), "menu.skinset " + skins[i].Skin, skins[i] == chosen);
                if (palette != null) DrawPalette(ui, ui.Root, 6, 42 + rows * 20 + 1, w - 10, 14, palette, state.ContainerColour);
                if (!binds) return;
                ui.Text(ui.Root, 7, 40, w - 14, 13, "ARROW KEYS FOR THE GRADE: COPY BOTH INTO F1", 9, ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
                for (int i = 0; i < 2; i++) ui.Copy(ui.Root, 6, 54 + i * 17, w - 12, 16, KeyBinds[i], "grade.copy " + (i + 1), state.Copying == i + 1);
            }, true);
        }

        private readonly HashSet<ulong> _skinsOpen = new HashSet<ulong>();

        [ConsoleCommand("grade.skins")]
        private void ConGradeSkins(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            ChangeGradeOf(player, s => { if (!_skinsOpen.Remove(player.userID)) _skinsOpen.Add(player.userID); });
        }

        private static void BarCell(UiKit.Ui ui, float x, float y, float w, float h, string text, string command, bool on)
        {
            string c = on ? ui.Panel(ui.Root, x, y, w, h, ui.T.Accent) : ui.Tap(ui.Root, x, y, w, h, command, ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 0);
            ui.Text(c, 0, 0, w, h, text, w < 50f || text.Length * 6f > w ? 9 : 10, on ? UiKit.Hex("#160A02") : ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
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
                case "undo": case "redo": UndoRedo(player, name == "undo"); return;
                case "raise": BaseManager?.Call("CmdRaise", player, name, args); break;
                case "showtc": BaseManager?.Call("CmdShowTc", player, name, args); break;
                case "base": BaseManager?.Call("CmdBase", player, name, args); break;
                default: return;
            }
            if (wait > 0f) timer.Once(wait, () => { if (player != null) Redraw(player); });
            else Redraw(player);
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

        [ConsoleCommand("menu.turretgun")]
        private void ConMenuTurretGun(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            string name = arg.GetString(0, "");
            // the menu opens with hammer or plan in the hand: the first gun of the hotbar counts, with its attachments
            var kind = name == "mine" ? player.inventory.containerBelt.itemList.OrderBy(i => i.position).Select(KindOf).FirstOrDefault(k => k != null)
                : _guns.Values.Any(x => x.Contains(name)) ? new GunKind { Name = name } : null;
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
            foreach (var g in new[] { "", "build", "server" }) { UiKit.Show(bot, "help", "help", ui => DrawHelp(ui, g, g != "build", false)); snap("help" + (g == "" ? "" : "-" + g)); }
            DrawGradeBar(bot, new BuildState { BgradeOn = false });
            snap("hud-grade-twig");
            DrawGradeBar(bot, new BuildState { GradeType = 2 });
            snap("hud-grade");
            _skinsOpen.Add(bot.userID);
            DrawGradeBar(bot, new BuildState { GradeType = 2, GradeKeys = true });
            snap("hud-grade-skins");
            DrawGradeBar(bot, new BuildState { GradeType = 3, SkinId = _skins[BuildingGrade.Enum.Metal].First(o => PaletteFor(o) != null).Skin, ContainerColour = 3 });
            snap("hud-grade-colours");
            _skinsOpen.Remove(bot.userID);
            state.BgradeOn = true;
            state.GradeType = (int)BuildingGrade.Enum.Metal;
            foreach (var option in _skins[BuildingGrade.Enum.Metal]) if (PaletteFor(option) != null) state.SkinId = option.Skin;
            state.ContainerColour = 3;
            state.HasCenter = state.Enabled = state.AutoLock = true;
            state.LockCode = "4821";
            state.CenterInfo = "8 foundations: single, single across, quad, 2-sided";
            state.Orders.AddRange(new[] { MirrorA, MirrorB, Quad, 2 });
            state.Shape.AddRange(new[] { 0f, 1.5f, 2.6f, 0f, 0f, -1.5f, -2.6f, 0f });
            state.Order = 2;
            state.AutoParts["wall.doorway"] = "door.hinged.metal";
            state.AutoParts["wall.window"] = "wall.window.bars.metal";
            state.AutoParts["shutter"] = "shutter.metal.embrasure.a";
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
            // the pages behind the tiles; each word: a card and its open tab
            System.Action<string, string> page = (name, tabs) =>
            {
                foreach (var tab in tabs.Split(' ')) SetTab(bot.userID, tab.Split('=')[0], tab.Split('=')[1]);
                UiKit.ShowBuild(bot, ToolsPage, false, false, ui => DrawToolPage(ui, bot.userID, state));
                snap(name);
            };
            page("tools-auto", "page=auto");
            page("tools-auto2", "door=WallFrame hatch=FloorFrameTriangle window=Shutters");
            page("tools-power", "page=power");
            state.AutoPower = false;
            state.PowerTypes.Add("ceilinglight");
            page("tools-power-lights", "power=lights gun=misc");
            page("tools-power-misc", "power=misc");
            _tabs.Remove(bot.userID);
        }

        // for the preview of PlotTools: the tab Plot with its sample island
        private void PreviewPlotPage(BasePlayer bot) => UiKit.ShowBuild(bot, PlotPage, false, false, ui => DrawPlotPage(ui, bot, new BuildState()));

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

        [ConsoleCommand("menu.gradeset")]
        private void ConMenuGradeSet(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            int grade = arg.GetInt(0, -1);
            if (grade != 0 && !_skins.ContainsKey((BuildingGrade.Enum)grade)) return;
            SetGrade(StateOf(player), grade);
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
            if (UiKit.PageOf(player) == ToolsPage || UiKit.PageOf(player) == PlotPage) UiKit.Close(player);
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
            StateOf(player).MiddleOff = !StateOf(player).MiddleOff;
            Refresh(player);
        }

        [ConsoleCommand("menu.autopower")]
        private void ConMenuAutoPower(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            state.AutoPower = !state.AutoPower;
            state.PowerTypes.Clear();
            ApplyPower(player, state);
            Refresh(player, "Electricity " + (state.AutoPower ? "on" : "off"));
        }

        // ---------- auto power: electrics run without wiring; turrets get the chosen gun and ammo, SAM sites and shotgun traps ammo ----------
        // Nobody is on the turret list, not even you: like a shotgun trap, the turret spares whoever is
        // authorised on the TC of its building.

        private const string TurretGun = "pistol.python";
        private const float PowerInterval = 5f;
        private readonly HashSet<ulong> _powered = new HashSet<ulong>(), _armed = new HashSet<ulong>();      // runs without wires; turret with a free gun

        private bool WantsPower(BuildState s, BaseEntity e)
        {
            string name = PowerName(e);
            return name != null && (s.AutoPower || s.PowerTypes.Contains(name));
        }

        // the item on the power page; electric furnace and water purifier take their power through a part of its own below them
        private string PowerName(BaseEntity e)
        {
            string name;
            if (_ioName.TryGetValue(e.prefabID, out name)) return name;
            var above = e.GetParentEntity();
            return above != null && _ioName.TryGetValue(above.prefabID, out name) ? name : null;
        }

        // the ones that need wood; the electric furnace is among the electrics
        private static bool IsFurnace(BaseEntity e) => e is BaseOven && e.ShortPrefabName.Contains("furnace") && !e.ShortPrefabName.Contains("electric");

        // without wood; a raid room with realistic electricity says no
        private static void Burn(BaseOven oven, bool on)
        {
            if (oven.HasFlag(BaseOven.AlwaysOn) != on && (!on || Interface.CallHook("OnAutoPower", oven) == null)) oven.SetAlwaysOn(on);
        }

        // what the player has switched on for a thing he has placed; without a player everything
        private void AutoPower(BasePlayer player, BaseEntity e)
        {
            if (e == null || e.IsDestroyed || e.net == null) return;
            var state = player != null ? StateOf(player) : new BuildState();
            if (IsFurnace(e)) { if (state.AutoPower) Burn((BaseOven)e, true); return; }
            var turret = e as AutoTurret;
            if (turret != null && state.TurretFill)
            {
                turret.authorizedPlayers.Clear();
                _armed.Add(turret.net.ID.Value);
                if (turret.inventory.GetSlot(0) == null) GiveGun(turret, state.TurretGun);
                Refill(turret);
                // the turret first unloads and reloads the new gun, which keeps one slot busy
                timer.Once(2f, () => { if (turret != null && !turret.IsDestroyed) Refill(turret); });
            }
            // computer station, electric furnace, shutter frame...: the power socket is a part of its own below it
            foreach (var part in e is IOEntity || e is GunTrap ? new List<BaseEntity> { e } : e.children.Where(x => x is IOEntity).ToList())
                if (state.AutoPower || WantsPower(state, part)) Supply(part);
        }

        private void Supply(BaseEntity e)
        {
            if (PowerName(e) != null) _powered.Add(e.net.ID.Value);
            if (e is SamSite || e is GunTrap) Refill(e);
            if (e is IOEntity) PowerUp((IOEntity)e);
        }

        // a choice on the power page counts for what already stands here too
        private void ApplyPower(BasePlayer player, BuildState s)
        {
            foreach (var oven in Nearby<BaseOven>(player)) if (IsFurnace(oven)) Burn(oven, s.AutoPower);
            foreach (var e in Nearby<BaseEntity>(player))
            {
                var io = e as IOEntity;
                if (io == null && !(e is GunTrap) || e.net == null || PowerName(e) == null) continue;
                if (WantsPower(s, e)) Supply(e);
                else if (_powered.Remove(e.net.ID.Value) && io != null && io.inputs.All(x => x.connectedTo.Get(true) == null)) io.UpdateFromInput(0, io is Elevator ? 2 : 0);
            }
        }

        // a loaded or moved base gets the power its builder has switched on
        private void PowerAgain(BasePlayer player)
        {
            var s = StateOf(player);
            if (s.AutoPower || s.PowerTypes.Count > 0) ApplyPower(player, s);
        }

        // called by BaseManager: the electrics of a loaded base count as placed by the one who loads it
        private void PowerLoaded(BasePlayer player, List<BaseEntity> parts)
        {
            if (!HasBuffs(player)) return;
            foreach (var e in parts) if (!(e is DoorManipulator) && e.net != null && !_powered.Contains(e.net.ID.Value) && !_armed.Contains(e.net.ID.Value)) AutoPower(player, e);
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
            int n = FillTurrets(player);
            string name = ItemManager.FindItemDefinition(kind?.Name ?? TurretGun).displayName.english;
            SendReply(player, "Auto turrets now get: <color=#ffd966>" + name + "</color>" + (kind?.Ammo != null ? " with " + ItemManager.FindItemDefinition(kind.Ammo).displayName.english : "") + ". " + n + (n == 1 ? " turret" : " turrets") + " here changed.");
        }

        private int FillTurrets(BasePlayer player)
        {
            var turrets = Nearby<AutoTurret>(player).Where(t => t.OwnerID != 0 && !(t is NPCAutoTurret)).ToList();
            foreach (var turret in turrets) SwapGun(turret, StateOf(player).TurretGun);
            return turrets.Count;
        }

        private static GunKind KindOf(Item item)
        {
            var weapon = item?.GetHeldEntity() as BaseProjectile;
            if (weapon == null || !weapon.usableByTurret) return null;
            return new GunKind { Name = item.info.shortname, Skin = item.skin, Ammo = weapon.primaryMagazine.ammoType?.shortname, Mods = item.contents != null ? item.contents.itemList.Select(x => x.info.shortname).ToList() : new List<string>() };
        }

        private void SwapGun(AutoTurret turret, GunKind kind)
        {
            _armed.Add(turret.net.ID.Value);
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
        private void OnEntityDeath(BaseCombatEntity entity, HitInfo info) { Fallen(entity); EmptyFilled(entity); }
        private void OnEntityKill(BaseNetworkable entity) { Fallen(entity); EmptyFilled(entity); }

        private void EmptyFilled(BaseNetworkable entity)
        {
            if (IsFilled(entity)) ((IItemContainerEntity)entity).inventory?.Clear();
        }

        private bool IsFilled(BaseNetworkable entity) => (entity is AutoTurret || entity is SamSite || entity is GunTrap) && entity.net != null && (entity is AutoTurret ? _armed : _powered).Contains(entity.net.ID.Value);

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
            foreach (ulong id in _powered.Union(_armed).ToList())
            {
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity;
                if (e == null || e.IsDestroyed) { _powered.Remove(id); _armed.Remove(id); continue; }
                if (e is IOEntity && _powered.Contains(id)) PowerUp((IOEntity)e);
                if (e is AutoTurret && !_armed.Contains(id)) continue;
                var owner = BasePlayer.FindAwakeOrSleepingByID(e.OwnerID);
                if (owner != null && InfiniteAmmo(owner)) Refill(e);
            }
        }

        private object CanBeTargeted(BaseCombatEntity target, MonoBehaviour behaviour)
        {
            var turret = behaviour as AutoTurret;
            var player = target as BasePlayer;
            if (turret == null || player == null || turret.net == null || !_armed.Contains(turret.net.ID.Value) && !_powered.Contains(turret.net.ID.Value)) return null;
            var tc = turret.GetBuildingPrivilege();
            return tc != null && tc.IsAuthed(player) ? (object)false : null;
        }

        // ---------- auto-lock: doors get a code lock with your code, and so does every code lock you place ----------

        private const string CodeLockPrefab = "assets/prefabs/locks/keypad/lock.code.prefab";

        private void OnItemDeployed(Deployer deployer, BaseEntity entity, BaseEntity slotEntity)
        {
            var player = deployer != null ? deployer.GetOwnerPlayer() : null;
            if (!HasBuffs(player)) return;
            var codeLock = slotEntity as CodeLock;
            if (codeLock != null && StateOf(player).AutoLock) NextTick(() => { if (codeLock != null && !codeLock.IsDestroyed) ApplyCode(player, codeLock); });
            else if (codeLock == null && WantsLock(StateOf(player), entity)) NextTick(() => AutoLockDoor(player, entity));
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

        // ---------- what fits where: doors, hatches, bars and shutters, electrics, turret guns (read from the game) ----------

        // kind of socket -> entry in AutoParts, which is the block it fits into (embrasures: the window, together with a window)
        private static readonly Dictionary<string, string> FitHosts = new Dictionary<string, string>
            { { "Doorway", "wall.doorway" }, { "WallFrame", "wall.frame" }, { "FloorFrame", "floor.frame" }, { "FloorFrameTriangle", "floor.triangle.frame" }, { "Window", "wall.window" }, { "Shutters", "shutter" } };
        private readonly Dictionary<string, List<string>> _fits = new Dictionary<string, List<string>>();       // kind of socket -> items
        private readonly Dictionary<string, List<string>> _guns = new Dictionary<string, List<string>>();       // rifles, pistols, smg, misc -> items
        private readonly Dictionary<uint, string> _ioName = new Dictionary<uint, string>();                     // prefab -> item, for what the power page lists

        private static readonly Dictionary<string, string[]> PowerItems = new Dictionary<string, string[]>
        {
            { "traps", new[] { "autoturret", "industrial.autoturret", "samsite", "guntrap", "electric.teslacoil" } },
            { "lights", new[] { "ceilinglight", "searchlight", "electric.simplelight", "electric.tablelight", "electric.flasherlight", "electric.sirenlight", "electric.fluorescentlight", "electric.fluorescentlight.ceiling", "electric.spotlight",
                "electric.spotlight.tripod", "electric.chandelier", "electric.bulbstringlights", "electric.fairylights", "industrial.wall.light", "industrial.wall.light.red", "industrial.wall.light.green", "industrial.wall.light.blue", "xmas.lightstring.advanced" } },
            { "farming", new[] { "electric.furnace", "industrial.electric.furnace", "electric.sprinkler", "waterpump", "powered.water.purifier", "electric.heater", "fridge", "minifridge", "hopper" } },
            { "misc", new[] { "elevator", "modularcarlift", "vending.machine", "electric.igniter", "cctv.camera", "ptz.cctv.camera", "electric.audioalarm", "smart.alarm", "storage.monitor", "electric.hbhfsensor", "electric.seismicsensor", "industrial.conveyor",
                "industrial.crafter", "boombox", "jukebox", "connected.speaker", "telephone", "strobelight", "laserlight", "soundlight", "discoball", "discofloor", "fogmachine", "snowmachine" } },
        };

        // things somebody has to own on Steam stay out: the menu must not hand them out
        private static bool ForEverybody(ItemDefinition def) => !def.hidden && def.isRedirectOf == null && def.steamDlc == null && def.steamItem == null;

        private static string EntityPath(string shortname)
        {
            var mod = ItemManager.FindItemDefinition(shortname)?.GetComponent<ItemModDeployable>();
            return mod != null && mod.entityPrefab != null && mod.entityPrefab.isValid ? mod.entityPrefab.resourcePath : null;
        }

        private static ConstructionSocket MaleOf(string path) =>
            PrefabAttribute.server.Find<Construction>(StringPool.Get(path))?.allSockets.OfType<ConstructionSocket>().FirstOrDefault(x => x.male && FitHosts.ContainsKey(x.socketType.ToString()));

        private void LoadParts()
        {
            foreach (var kind in FitHosts.Keys) _fits[kind] = new List<string>();
            foreach (var tab in new[] { "rifles", "pistols", "smg", "misc" }) _guns[tab] = new List<string>();
            foreach (var def in ItemManager.itemList)
            {
                if (!ForEverybody(def)) continue;
                string path = EntityPath(def.shortname);
                var male = path != null && !def.shortname.Contains(".boat.") ? MaleOf(path) : null;
                var part = male != null ? GameManager.server.FindPrefab(path)?.GetComponent<StabilityEntity>() : null;
                string kind = male?.socketType.ToString();
                if (part != null && (kind != "Doorway" && kind != "WallFrame" || part is Door)) _fits[kind].Add(def.shortname);
                var gun = def.GetComponent<ItemModEntity>()?.entityPrefab?.Get()?.GetComponent<BaseProjectile>();
                if (gun == null || !gun.usableByTurret) continue;
                string n = def.shortname;
                _guns[n.StartsWith("rifle.") || n == "m16a2" ? "rifles" : n.StartsWith("pistol.") || n.StartsWith("revolver") ? "pistols" : n.StartsWith("smg.") || n == "t1_smg" ? "smg" : "misc"].Add(n);
            }
            foreach (var name in PowerItems.Values.SelectMany(x => x))
            {
                string path = EntityPath(name);
                if (path != null) _ioName[StringPool.Get(path)] = name;
            }
        }

        private static bool WantsLock(BuildState s, BaseEntity e) => e is LadderHatch ? s.HatchLock != false : e is Door && s.AutoLock;

        // ---------- undo and redo: what you placed (with copies, doors and honeycomb) and what hammer + R removed; whole states of the island come from BaseManager ----------

        private class Snap
        {
            public string Prefab;
            public Vector3 Pos;
            public Quaternion Rot;
            public int Grade = -1;          // -1 = not a building block
            public ulong Skin, Owner, Old;
            public uint Colour;
            public bool Locked;
            public string Items;            // what was in it
            public List<ulong> Auth;        // who the tool cupboard knows
        }

        // the place too: when the whole island was rebuilt every number is new
        private struct Part { public ulong Id, Owner; public uint Prefab; public Vector3 Pos; }

        private class Step
        {
            public readonly List<Part> Live = new List<Part>();       // undoing takes these away
            public readonly List<Snap> Gone = new List<Snap>();       // and puts these back
            public long Mark;                                         // instead: BaseManager has the whole island under this number

            public void Add(BaseEntity e) => Live.Add(new Part { Id = e.net.ID.Value, Owner = e.OwnerID, Prefab = e.prefabID, Pos = e.transform.position });
        }

        private const int MaxSteps = 100;
        private readonly Dictionary<ulong, List<Step>> _undo = new Dictionary<ulong, List<Step>>(), _redo = new Dictionary<ulong, List<Step>>();
        private readonly Dictionary<ulong, ulong> _reborn = new Dictionary<ulong, ulong>();      // a part that was put back has a new number

        private static List<Step> StepsOf(Dictionary<ulong, List<Step>> all, ulong id)
        {
            List<Step> list;
            if (!all.TryGetValue(id, out list)) all[id] = list = new List<Step>();
            return list;
        }

        private Step NewStep(BasePlayer player)
        {
            Moved(player);
            var list = StepsOf(_undo, player.userID);
            var step = new Step();
            list.Add(step);
            if (list.Count > MaxSteps) list.RemoveAt(0);
            _redo.Remove(player.userID);
            return step;
        }

        private readonly Dictionary<ulong, string> _where = new Dictionary<ulong, string>();     // the room his steps are from

        // In another room the old steps are gone: the island may belong to somebody else by now. The Lobby also calls for the same room again
        private void Moved(BasePlayer player)
        {
            if (Lobby == null) return;
            ulong id = player.userID;
            string was, now = Lobby.Call("BuildPlot", player) + " " + Lobby.Call("RaidRoomOf", id);
            if (_where.TryGetValue(id, out was) && was == now) return;
            _where[id] = now;
            if (was == null) return;
            _undo.Remove(id);
            _redo.Remove(id);
            _pending.Remove(id);
            _keep.Remove(id);
            _falls.RemoveAll(f => f.Id == id);
        }

        // Before many parts change: BaseManager keeps the island as it is. The number is for IslandStep, 0 = no way back
        private long Mark(BasePlayer player, string why)
        {
            if (_testIsland.HasValue) return ++_testMark;
            return RunsIsland(player) && BaseManager?.Call("UndoPoint", player, why) is true ? BaseManager.Call("UndoMark", player) as long? ?? 0 : 0;
        }

        // called by BaseManager too: the next /undo brings this state of the whole island back
        private void IslandStep(BasePlayer player, long mark) { if (player != null && mark != 0 && RunsIsland(player)) NewStep(player).Mark = mark; }

        // what falls because of a step belongs to it, with everything that was in it
        private class Fall { public ulong Id; public Step Step; public float Until; }
        private readonly List<Fall> _falls = new List<Fall>();

        private void Watch(BasePlayer player, Step step) => _falls.Add(new Fall { Id = player.userID, Step = step, Until = Time.realtimeSinceStartup + 3f });

        private void Fallen(BaseNetworkable entity)
        {
            if (_falls.Count == 0) return;
            var e = entity as DecayEntity;
            if (e == null || e.net == null || e.OwnerID == 0 || e.HasParent()) return;
            _falls.RemoveAll(f => Time.realtimeSinceStartup > f.Until);
            var at = e.transform.position;
            for (int i = _falls.Count - 1; i >= 0; i--)
            {
                var gone = _falls[i].Step.Gone;
                if (gone.Any(s => s.Old == e.net.ID.Value)) return;
                if (!gone.Any(s => (s.Pos - at).sqrMagnitude < 36f)) continue;
                gone.Add(SnapOf(e));
                _falls[i].Until = Time.realtimeSinceStartup + 3f;
                return;
            }
        }

        // BaseManager reads and fills containers for its files. The methods are static, Call does not reach them
        private MethodInfo Stock(string name) => BaseManager?.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);

        private string ItemsOf(BaseEntity e)
        {
            var inventory = (e as IItemContainerEntity)?.inventory;
            if (inventory == null || inventory.itemList.Count == 0 || IsFilled(e)) return null;      // what was filled for free is filled anew
            var items = Stock("ReadAll")?.Invoke(null, new object[] { e });
            return items == null ? null : Newtonsoft.Json.JsonConvert.SerializeObject(items);
        }

        private void FillWith(BaseEntity e, string items)
        {
            var fill = items == null || (e as IItemContainerEntity)?.inventory == null ? null : Stock("Fill");
            if (fill == null) return;
            fill.Invoke(null, new[] { e, Newtonsoft.Json.JsonConvert.DeserializeObject(items, fill.GetParameters()[1].ParameterType) });
            (e as AutoTurret)?.UpdateAttachedWeapon();
        }

        private Snap SnapOf(BaseEntity e)
        {
            var block = e as BuildingBlock;
            return new Snap
            {
                Prefab = e.PrefabName, Pos = e.transform.position, Rot = e.transform.rotation, Owner = e.OwnerID, Skin = e.skinID, Old = e.net.ID.Value,
                Grade = block != null ? (int)block.grade : -1, Colour = block != null ? ColourOf(block) : 0u, Locked = e.GetSlot(BaseEntity.Slot.Lock) != null,
                Items = ItemsOf(e), Auth = (e as BuildingPrivlidge)?.authorizedPlayers.ToList()
            };
        }

        // the block itself and the door, hatch or bars in it, which fall with it
        private static List<BaseEntity> WithFilling(BaseEntity e)
        {
            var all = new List<BaseEntity> { e };
            if (!(e is BuildingBlock)) return all;
            var near = new List<StabilityEntity>();
            Vis.Entities(WorldCenter(e), 1f, near, LayerMask.GetMask("Construction", "Deployed"));
            all.AddRange(near.Where(x => x != null && !x.IsDestroyed && !(x is BuildingBlock) && Vector3.Distance(WorldCenter(x), WorldCenter(e)) < 0.8f).Distinct().Cast<BaseEntity>());
            return all;
        }

        // one step back, or forward again; the caller shows the page anew
        private void Flip(BasePlayer player, bool back)
        {
            List<Step> from = StepsOf(back ? _undo : _redo, player.userID), to = StepsOf(back ? _redo : _undo, player.userID);
            _falls.RemoveAll(f => f.Id == player.userID);
            while (from.Count > 0)
            {
                var step = from[from.Count - 1];
                if (step.Mark != 0) { FlipIsland(player, step.Mark, from, to); return; }
                from.RemoveAt(from.Count - 1);
                var other = new Step();
                var live = step.Live.Select(Alive).Where(e => e != null && !Theirs(player, e) && !Closed(player.userID, e.transform.position)).Distinct().ToList();
                other.Gone.AddRange(live.Select(SnapOf));
                Watch(player, other);
                foreach (var e in live) if (!e.IsDestroyed) e.Kill();
                foreach (var snap in step.Gone.OrderBy(x => x.Grade < 0).ThenBy(x => x.Pos.y))
                {
                    var e = PutBack(player, snap);
                    if (e != null) other.Add(e);
                }
                if (other.Live.Count + other.Gone.Count == 0) continue;       // nothing of it is left, take the one before
                to.Add(other);
                UiKit.Toast(player, back ? "Undone." : "Done again.", back ? "rotate-ccw" : "rotate-cw", UiKit.Build);
                return;
            }
            // nothing of my own left: the states BaseManager keeps. Its refusals start with "Not"
            long left = back ? Mark(player, "before /undo") : 0;
            string said = BaseManager?.Call("IslandUndo", player, back) as string ?? "Nothing to " + (back ? "undo." : "redo.");
            if (left != 0 && !said.StartsWith("Not")) to.Add(new Step { Mark = left });
            SendReply(player, said);
        }

        // The whole island as it was under this number; what stands now becomes the way back. "Not now" and "Not done" leave the step
        // for later, a state that is not kept any more takes its step along
        private void FlipIsland(BasePlayer player, long mark, List<Step> from, List<Step> to)
        {
            var went = _testIsland.HasValue ? _testGoTo(mark) : BaseManager?.Call("IslandGoTo", player, mark) as object[];
            string said = went != null ? (string)went[0] : "Not now: BaseManager is not loaded.";
            long left = went != null ? (long)went[1] : 0;
            if (left != 0 || !said.StartsWith("Not ")) from.RemoveAt(from.Count - 1);
            if (left != 0) to.Add(new Step { Mark = left });
            SendReply(player, said);
        }

        private BaseEntity Alive(Part part)
        {
            ulong id = part.Id, next;
            while (_reborn.TryGetValue(id, out next)) id = next;
            var e = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity;
            if (e != null && !e.IsDestroyed) return e;
            var found = new List<BaseEntity>();
            Vis.Entities(part.Pos, 4f, found);
            return found.FirstOrDefault(x => x != null && !x.IsDestroyed && x.prefabID == part.Prefab && x.OwnerID == part.Owner && Vector3.Distance(x.transform.position, part.Pos) < 0.05f);
        }

        private BaseEntity PutBack(BasePlayer player, Snap snap)
        {
            if (Closed(player.userID, snap.Pos)) return null;
            // looked at before it exists, or it would find itself
            var prefab = GameManager.server.FindPrefab(snap.Prefab)?.GetComponent<BaseEntity>();
            if (prefab == null || (prefab is BuildingBlock ? SlotTaken(snap.Pos + snap.Rot * prefab.bounds.center, new List<Vector3>()) : SameAt(prefab, snap.Pos).Count > 0)) return null;
            var e = GameManager.server.CreateEntity(snap.Prefab, snap.Pos, snap.Rot, true);
            if (e == null) return null;
            var block = e as BuildingBlock;
            e.OwnerID = snap.Owner;
            if (block == null) e.skinID = snap.Skin;
            e.Spawn();
            if (block == null) (e as DecayEntity)?.AttachToBuilding(null);
            else
            {
                if (!JoinBuilding(block)) { block.Kill(); return null; }
                ChangeGrade(block, (BuildingGrade.Enum)snap.Grade, snap.Skin, snap.Colour > 0 ? (uint?)snap.Colour : null);
                block.SetHealthToMax();
                block.SendNetworkUpdate();
            }
            _reborn[snap.Old] = e.net.ID.Value;
            var tc = e as BuildingPrivlidge;
            if (tc != null) { tc.authorizedPlayers.Add(player.userID); if (snap.Auth != null) tc.authorizedPlayers.UnionWith(snap.Auth); tc.SendNetworkUpdate(); }
            if (snap.Locked) AutoLockDoor(player, e);
            FillWorkbench(e as Workbench);
            if (e is Elevator) ((Elevator)e).OnDeployed(null, null, null);
            AutoPower(player, e);
            if (e is Elevator && WantsPower(StateOf(player), e)) CallButton(player, (Elevator)e);
            FillWith(e, snap.Items);
            BaseManager?.Call("TrackCopy", player, e);
            return e;
        }

        // ---------- plan and hammer always there ----------

        private void KeepTools(BasePlayer player)
        {
            if (player == null || player.IsDead() || player.IsSleeping() || !HasBuffs(player) || !StateOf(player).KeepTools) return;
            GiveTools(player);
        }

        // also called by Lobby: everybody starts building with these two
        private void GiveTools(BasePlayer player)
        {
            foreach (var name in new[] { "building.planner", "hammer" })
            {
                var def = ItemManager.FindItemDefinition(name);
                if (player.inventory.GetAmount(def.itemid) > 0) continue;
                var item = ItemManager.Create(def, 1);
                if (!item.MoveToContainer(player.inventory.containerBelt) && !item.MoveToContainer(player.inventory.containerMain)) item.Remove();
            }
        }

        // ---------- the pages Auto and Power behind the tiles, and the tab Plot ----------

        private readonly Dictionary<ulong, Dictionary<string, string>> _tabs = new Dictionary<ulong, Dictionary<string, string>>();      // which tab of which card is open

        private static readonly Dictionary<string, string[][]> CardTabs = new Dictionary<string, string[][]>
        {
            { "page", new[] { new[] { "tiles", "Tiles" }, new[] { "auto", "Auto" }, new[] { "power", "Power" } } },
            { "door", new[] { new[] { "Doorway", "Single" }, new[] { "WallFrame", "Double" } } },
            { "hatch", new[] { new[] { "FloorFrame", "Square" }, new[] { "FloorFrameTriangle", "Triangle" } } },
            { "window", new[] { new[] { "Window", "Window" }, new[] { "Shutters", "Embrasure" } } },
            { "power", new[] { new[] { "traps", "Traps" }, new[] { "lights", "Lights" }, new[] { "farming", "Farming" }, new[] { "misc", "Misc" } } },
            { "gun", new[] { new[] { "rifles", "Rifles" }, new[] { "pistols", "Pistols" }, new[] { "smg", "SMG" }, new[] { "misc", "Misc" } } },
        };

        private string TabOf(ulong id, string card)
        {
            Dictionary<string, string> mine;
            string tab;
            return _tabs.TryGetValue(id, out mine) && mine.TryGetValue(card, out tab) ? tab : CardTabs[card][0][0];
        }

        private void SetTab(ulong id, string card, string tab)
        {
            string[][] known;
            if (!CardTabs.TryGetValue(card, out known) || known.All(t => t[0] != tab)) return;
            Dictionary<string, string> mine;
            if (!_tabs.TryGetValue(id, out mine)) _tabs[id] = mine = new Dictionary<string, string>();
            mine[card] = tab;
        }

        private static void Grid(UiKit.Ui ui, string card, float y, float w, int columns, List<string> items, System.Func<string, bool> on, string command)
        {
            const float gap = 8f;
            float cell = (w - 28f - (columns - 1) * gap) / columns;
            for (int i = 0; i < items.Count; i++)
                ui.Item(ui.Pick(card, 14f + i % columns * (cell + gap), y + i / columns * (cell + gap), cell, cell, on(items[i]), command + " " + items[i]), items[i], cell * 0.12f, cell * 0.12f, cell * 0.76f);
        }

        private static void Row(UiKit.Ui ui, string card, float y, float w, string text, bool on, string command)
        {
            ui.Text(card, 18, y, w - 90f, 26, text, 14, ui.T.Text);
            ui.Toggle(card, w - 62f, y, on, command);
        }

        private string ToolCard(UiKit.Ui ui, ulong id, float x, float w, string key, string title, bool on, string command)
        {
            string card = ui.Card(ui.Root, x, 76, w, 438);
            ui.Text(card, 18, 13, w - 90f, 28, title, 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            ui.Toggle(card, w - 62f, 14, on, command);
            ui.Segments(card, 14, 52, w - 28f, 30, CardTabs[key], TabOf(id, key), "menu.card " + key, 12);
            return card;
        }

        private void DrawToolPage(UiKit.Ui ui, ulong id, BuildState s)
        {
            bool auto = TabOf(id, "page") == "auto";
            ui.Header(auto ? "Doors, hatches and windows" : "Electricity and turrets", auto ? "Put in as soon as you build the part they fit into." : "Runs without a wire, loaded by itself.");
            ui.Secondary(ui.Root, 672, 20, 144, 34, auto ? "Electricity" : "Doors, windows", auto ? "menu.card page power" : "menu.card page auto", auto ? "crosshair" : "lock-open", 12);
            ui.Secondary(ui.Root, 828, 20, 144, 34, "Back to the tools", "menu.card page tiles", "chevron-left", 12);
            if (auto) DrawAutoPage(ui, id, s);
            else DrawPowerPage(ui, id, s);
        }

        // one card: its two kinds of sockets are tabs, each with its own item; the switch is for both
        private string AutoCard(UiKit.Ui ui, ulong id, float x, float w, string key, string title, BuildState s)
        {
            string kind = TabOf(id, key), hosts = string.Join(" ", CardTabs[key].Select(t => FitHosts[t[0]])), item;
            bool on = CardTabs[key].Any(t => s.AutoParts.ContainsKey(FitHosts[t[0]]));
            string card = ToolCard(ui, id, x, w, key, title, on, "menu.auto " + (on ? "off " : "on ") + hosts);
            Grid(ui, card, 94, w, 4, _fits[kind], i => s.AutoParts.TryGetValue(FitHosts[kind], out item) && item == i, "menu.auto pick");
            return card;
        }

        private void DrawAutoPage(UiKit.Ui ui, ulong id, BuildState s)
        {
            const float w = 304;
            string doors = AutoCard(ui, id, 28, w, "door", "Auto doors", s);
            ui.Secondary(doors, 14, 264, 134, 34, "Open doors", "menu.run doors", "lock-open", 12);
            ui.Secondary(doors, 156, 264, 134, 34, "Close doors", "menu.run doors close", "lock", 12);
            Row(ui, doors, 314, w, "Code lock", s.AutoLock, "menu.autolock");
            Row(ui, doors, 350, w, "Placed open", s.DoorsOpen, "menu.set dooropen");
            ui.Text(doors, 18, 388, w - 36, 34, s.LockCode.Length > 0 ? "Your code is " + s.LockCode + ". You and your team need not type it." : "Your code is made with the first lock.", 12, ui.T.Muted);

            string hatch = AutoCard(ui, id, 348, w, "hatch", "Auto hatch", s);
            Row(ui, hatch, 314, w, "Code lock", s.HatchLock != false, "menu.set hatchlock");
            ui.Text(hatch, 18, 388, w - 36, 34, "Goes into every floor frame you place.", 12, ui.T.Muted);

            string window = AutoCard(ui, id, 668, w, "window", "Auto window", s);
            ui.Text(window, 18, 388, w - 36, 34, "Both kinds work together. Tap a picked one again = off.", 12, ui.T.Muted);
        }

        private void DrawPowerPage(UiKit.Ui ui, ulong id, BuildState s)
        {
            const float w = 464;
            string tab = TabOf(id, "power"), power = ToolCard(ui, id, 28, w, "power", "Electricity", s.AutoPower, "menu.autopower");
            Grid(ui, power, 94, w, 7, PowerItems[tab].Where(x => ItemManager.FindItemDefinition(x) != null).ToList(), x => s.AutoPower || s.PowerTypes.Contains(x), "menu.powertype");
            ui.Text(power, 18, 336, w - 36, 34, "Framed ones run without wires, also the ones that already stand here.", 12, ui.T.Muted);
            ui.Text(power, 18, 384, w - 36, 34, "The switch above is for all of them: furnaces burn without wood too, lifts get a call button.", 12, ui.T.Muted);

            string kind = TabOf(id, "gun"), mine = s.TurretGun?.Name ?? TurretGun, gun = ToolCard(ui, id, 508, w, "gun", "Turret autofill", s.TurretFill, "menu.set gun");
            Grid(ui, gun, 94, w, 7, _guns[kind], x => mine == x, "menu.turretgun");
            ui.Text(gun, 18, 336, w - 36, 34, "New turrets get this weapon and its ammo. Picking one changes the turrets here too.", 12, ui.T.Muted);
            ui.Secondary(gun, 14, 384, 214, 38, "Gun from my hotbar", "menu.turretgun mine", "crosshair");
            ui.Primary(gun, 236, 384, 214, 38, "Fill all turrets", "menu.fillturrets", ui.T.Accent, "download");
        }

        private void DrawPlotPage(UiKit.Ui ui, BasePlayer player, BuildState s)
        {
            const float w = 464;
            var prefs = UiKit.PrefsOf(player);
            ui.Header("Plot", "Your island and your own switches.");
            string card = ui.Card(ui.Root, 28, 76, w, 438);
            ui.Text(card, 18, 13, 300, 28, "Personal", 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            Row(ui, card, 52, w, "Noclip (X)", player.IsFlying, "menu.run noclip");
            Row(ui, card, 90, w, "God mode", _godPlayers.Contains(player.userID), "menu.run god");
            Row(ui, card, 128, w, "Cost panel instead of the build HUD", prefs.CostPanel, "menu.set cost");
            Row(ui, card, 166, w, "Disable overlay (hides everything from the server)", prefs.NoOverlay, "menu.set overlay");
            Row(ui, card, 204, w, "Always carry building plan and hammer", s.KeepTools, "menu.set tools");
            var look = ChosenGrade(s);
            ui.Secondary(card, 14, 288, 436, 38, "Apply to entire plot: " + (look == null ? "Twig" : GradeName(_skins[look.Grade][0]) + (look.Skin != 0 ? ", " + GradeName(look) : "")), "menu.plotgrade", "hammer");
            int undo = StepsOf(_undo, player.userID).Count, redo = StepsOf(_redo, player.userID).Count;
            ui.Secondary(card, 14, 336, 214, 38, "Undo" + (undo > 0 ? " (" + undo + ")" : ""), "menu.undo", "rotate-ccw");
            ui.Secondary(card, 236, 336, 214, 38, "Redo" + (redo > 0 ? " (" + redo + ")" : ""), "menu.redo", "rotate-cw");
            ui.Danger(card, 14, 384, 436, 38, "Clear inventory", "menu.run clear inventory", "trash-2");

            string right = ui.Card(ui.Root, 508, 76, w, 438);
            if (PlotTools == null || PlotTools.Call("DrawPlotCard", ui, right, player) == null)
            {
                ui.Text(right, 18, 13, 300, 28, "Plot", 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
                ui.Text(right, 18, 56, w - 36, 60, "Stand on a build island to use this.", 14, ui.T.Muted, TextAnchor.UpperLeft);
            }
        }

        [ConsoleCommand("menu.card")]
        private void ConMenuCard(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            SetTab(player.userID, arg.GetString(0), arg.GetString(1));
            Redraw(player);
        }

        // one switch of the menu
        [ConsoleCommand("menu.set")]
        private void ConMenuSet(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var s = StateOf(player);
            var prefs = UiKit.PrefsOf(player);
            switch (arg.GetString(0))
            {
                case "dooropen": s.DoorsOpen = !s.DoorsOpen; break;
                case "hatchlock": s.HatchLock = s.HatchLock == false; break;
                case "gun": s.TurretFill = !s.TurretFill; break;
                case "tools": s.KeepTools = !s.KeepTools; KeepTools(player); break;
                case "cost": prefs.CostPanel = !prefs.CostPanel; UiKit.SavePrefs(); PlotTools?.Call("RefreshPanel", player); break;
                case "overlay": prefs.NoOverlay = !prefs.NoOverlay; UiKit.SavePrefs(); PlotTools?.Call("RefreshPanel", player); Lobby?.Call("RefreshHud", player); break;
                default: return;
            }
            Refresh(player);
        }

        [ConsoleCommand("menu.powertype")]
        private void ConMenuPowerType(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            string name = arg.GetString(0);
            if (player == null || !_ioName.ContainsValue(name)) return;
            var s = StateOf(player);
            if (s.AutoPower)
            {
                s.AutoPower = false;            // all but this one
                s.PowerTypes = new HashSet<string>(_ioName.Values);
            }
            if (!s.PowerTypes.Remove(name)) s.PowerTypes.Add(name);
            ApplyPower(player, s);
            Refresh(player);
        }

        [ConsoleCommand("menu.fillturrets")]
        private void ConMenuFillTurrets(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            int n = FillTurrets(player);
            SendReply(player, n == 0 ? "No turret here." : n + (n == 1 ? " turret" : " turrets") + " filled.");
        }

        [ConsoleCommand("menu.undo")]
        private void ConMenuUndo(ConsoleSystem.Arg arg) => UndoRedo(MenuPlayer(arg), true);

        [ConsoleCommand("menu.redo")]
        private void ConMenuRedo(ConsoleSystem.Arg arg) => UndoRedo(MenuPlayer(arg), false);

        [ChatCommand("undo")]
        private void CmdUndo(BasePlayer player, string command, string[] args) { if (IsBuffAllowed(player)) UndoRedo(player, true); }

        [ChatCommand("redo")]
        private void CmdRedo(BasePlayer player, string command, string[] args) { if (IsBuffAllowed(player)) UndoRedo(player, false); }

        private void UndoRedo(BasePlayer player, bool back)
        {
            if (player == null) return;
            Flip(player, back);
            Redraw(player);
        }

        // RCON self-check in the sky: every door, hatch and window part goes into its frame and is held by it, then undo
        // and redo, furnaces, turret guns, colors, grades and help
        [ConsoleCommand("autofit.test")]
        private void CmdAutoFitTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            var made = new List<BaseEntity>();
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", new Vector3(30f, 420f, 0f), Quaternion.identity, true) as BasePlayer;
            bot.userID = 9300; bot.UserIDString = "9300"; bot.enableSaving = false; bot.Spawn();
            _lobbyBuffs[9300] = true;
            try
            {
                int n = 0;
                foreach (var pair in FitHosts)
                {
                    string frame = pair.Value == "shutter" ? "wall.window" : pair.Value;
                    if (_fits[pair.Key].Count == 0) problems.Add("no items for " + pair.Key);
                    foreach (var item in _fits[pair.Key])
                    {
                        var block = GameManager.server.CreateEntity("assets/prefabs/building core/" + frame + "/" + frame + ".prefab", new Vector3(n++ * 8f, 400f, 0f), Quaternion.Euler(0f, 37f, 0f), true) as BuildingBlock;
                        block.grounded = true; block.enableSaving = false; block.OwnerID = 9300;
                        block.Spawn();
                        block.AttachToBuilding(BuildingManager.server.NewBuildingID());
                        made.Add(block);
                        var e = PutIn(block, item, 9300) as StabilityEntity;
                        if (e == null) { problems.Add(item + " does not go into " + frame); continue; }
                        e.EnableSaving(false);
                        made.Add(e);
                        e.RefreshEntityLinks(); e.InitializeSupports();
                        StabilityEntity by;
                        if (e.SupportValue(out by) <= 0f) problems.Add(item + " is not held by the " + frame);
                        if (e.buildingID != block.buildingID) problems.Add(item + " belongs to another building");
                    }
                }
                foreach (var tab in _guns) if (tab.Value.Count == 0) problems.Add("no turret guns under " + tab.Key);

                // a step with a block and its door: away, back, away again
                var doorway = made.OfType<BuildingBlock>().First(b => b.ShortPrefabName == "wall.doorway");
                var step = NewStep(bot);
                foreach (var e in WithFilling(doorway)) step.Add(e);
                int parts = step.Live.Count;
                if (parts != 2) problems.Add("the doorway step has " + parts + " parts, not 2");
                var spot = doorway.transform.position;
                _testIsland = new Vector4(spot.x, spot.y, spot.z, 80f);
                Flip(bot, true);
                if (!doorway.IsDestroyed) problems.Add("undo left the doorway");
                Flip(bot, false);
                if (StepsOf(_undo, 9300).Count == 0) throw new System.Exception("redo did nothing");
                var again = StepsOf(_undo, 9300).Last().Live.Select(Alive).ToList();
                made.AddRange(again.Where(e => e != null));
                if (again.Count != parts || again.Any(e => e == null)) problems.Add("redo brought " + again.Count(e => e != null) + " of " + parts + " parts back: " + string.Join(" ", again.Select(e => e == null ? "gone" : e.ShortPrefabName)) + ", before " + doorway.ShortPrefabName + " grade " + doorway.grade);
                Flip(bot, true);
                if (again.Any(e => e != null && !e.IsDestroyed)) problems.Add("the second undo left something");
                _testIsland = null;

                foreach (var name in new[] { "electric.furnace", "industrial.electric.furnace" })
                {
                    var oven = GameManager.server.CreateEntity(EntityPath(name), new Vector3(60f + made.Count, 430f, 30f), Quaternion.identity, true) as BaseOven;
                    oven.enableSaving = false; oven.OwnerID = 9300; oven.Spawn(); made.Add(oven);
                    AutoPower(bot, oven);
                    oven.Cook(1f);
                    var io = oven.children.OfType<IOEntity>().First();
                    if (!oven.IsOn() || !_powered.Contains(io.net.ID.Value) || PowerName(io) != name) problems.Add(name + " does not burn");
                    _powered.Remove(io.net.ID.Value);
                }
                foreach (var name in new[] { "furnace", "furnace.large" })
                {
                    var oven = GameManager.server.CreateEntity(EntityPath(name), new Vector3(60f + made.Count, 430f, 20f), Quaternion.identity, true) as BaseOven;
                    oven.enableSaving = false; oven.OwnerID = 9300; oven.Spawn(); made.Add(oven);
                    foreach (var fuel in oven.inventory.itemList.ToList()) { fuel.RemoveFromContainer(); fuel.Remove(); }
                    AutoPower(bot, oven);
                    oven.Cook(1f);
                    if (!oven.IsOn()) problems.Add(name + " does not burn");
                    oven.SetAlwaysOn(false);
                    if (oven.IsOn()) problems.Add(name + " does not go out");
                }

                var turret = GameManager.server.CreateEntity(EntityPath("autoturret"), new Vector3(0f, 430f, 20f), Quaternion.identity, true) as AutoTurret;
                turret.enableSaving = false; turret.OwnerID = 9300; turret.Spawn(); made.Add(turret);
                foreach (var gun in _guns.Values.SelectMany(x => x))
                {
                    SwapGun(turret, gun);
                    if (turret.GetAttachedWeapon() == null || turret.inventory.GetSlot(0)?.info.shortname != gun) problems.Add("turret does not take " + gun);
                    else if (turret.inventory.itemList.Count < 2) problems.Add("no ammo for " + gun);
                }
                // one kind picked: only that one runs
                var some = new BuildState { AutoPower = false };
                some.PowerTypes.Add("samsite");
                if (WantsPower(some, turret)) problems.Add("an unpicked turret gets power");
                AutoSwitch(some, "on", new List<string> { "wall.doorway", "wall.frame" });
                AutoSwitch(some, "pick", new List<string> { "door.hinged.toptier" });
                AutoSwitch(some, "off", new List<string> { "wall.doorway", "wall.frame" });
                if (some.AutoParts.Count != 0) problems.Add("doors stay switched on");
                AutoSwitch(some, "on", new List<string> { "wall.doorway", "wall.frame" });
                if (some.AutoParts.Count != 2 || some.AutoParts["wall.doorway"] != "door.hinged.toptier") problems.Add("switching doors on again forgets the picked one");
                var container = _skins[BuildingGrade.Enum.Metal].FirstOrDefault(o => PaletteFor(o) != null);
                if (container == null) problems.Add("no metal skin has colors");
                else
                {
                    var wall = made.OfType<BuildingBlock>().First(b => !b.IsDestroyed && b.ShortPrefabName == "wall.frame");
                    int colours = PaletteFor(container).Length;
                    ChangeGrade(wall, BuildingGrade.Enum.Metal, container.Skin, (uint)colours);
                    if (wall.colorId != colours || wall.skinID != container.Skin) problems.Add("the picked color " + colours + " became " + wall.colorId);
                    ChangeGrade(wall, BuildingGrade.Enum.Stone, 0, 3);
                    if (wall.colorId != 0) problems.Add("stone kept a color");
                    Puts("autofit: " + container.Name + " has " + colours + " colors: " + string.Join(", ", DetailOf(container.Skin).colorDataset.colorDataEntries.Select(e => (e.colorNamePhrase != null ? e.colorNamePhrase.english : "?") + " " + ColorUtility.ToHtmlStringRGB(e.radialSelectMenuColor) + "/" + ColorUtility.ToHtmlStringRGB(e.materialColor))));
                }
                if (HelpFor(false).Any(g => g.Admin) || HelpFor(true).Count <= HelpFor(false).Count) problems.Add("the help shows admin commands to everybody");
                var state = new BuildState();
                SetGrade(state, (int)BuildingGrade.Enum.Metal);
                state.SkinId = state.Skins[(int)BuildingGrade.Enum.Metal] = 10221;
                SetGrade(state, (int)BuildingGrade.Enum.Wood);
                if (state.SkinId != 0) problems.Add("wood takes over the skin of metal");
                SetGrade(state, 0);
                if (ChosenGrade(state) != null) problems.Add("twig is not twig");
                SetGrade(state, (int)BuildingGrade.Enum.Metal);
                if (state.SkinId != 10221) problems.Add("metal has forgotten its skin");
                foreach (var builder in BasePlayer.activePlayerList) if (Lobby?.Call("BuildPlot", builder) is Vector4 && !HasBuffs(builder)) problems.Add("a builder has lost the building rights");
                Puts("autofit: " + string.Join(", ", _fits.Select(p => p.Key + " " + p.Value.Count)) + "; guns " + string.Join(", ", _guns.Select(p => p.Key + " " + p.Value.Count)) + "; electrics " + _ioName.Count);
            }
            catch (System.Exception e) { problems.Add("stopped: " + e); }
            finally
            {
                foreach (var e in made) if (e != null && !e.IsDestroyed) e.Kill();
                _testIsland = null;
                _falls.RemoveAll(f => f.Id == 9300);
                _lobbyBuffs.Remove(9300); _undo.Remove(9300); _redo.Remove(9300); _where.Remove(9300); _build.Remove(9300);
                bot.Kill();
            }
            Puts("autofit: " + (problems.Count == 0 ? "PASS" : problems.Count + " problems\n  " + string.Join("\n  ", problems.Distinct().Take(20))));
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
                var here = OnIsland(player);        // on a build island whoever built it
                Vis.Entities(anchor.transform.position, MergeRadius, own, LayerMask.GetMask("Construction"));
                foreach (var block in own) if (block != null && !block.IsDestroyed && (here != null ? here(block) : block.OwnerID == player.userID) && IsFoundation(block) && !foundations.Contains(block)) foundations.Add(block);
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
            if (built == null) return;
            var state = StateOf(player);
            if (WantsLock(state, built)) NextTick(() => AutoLockDoor(player, built));
            Step step = null;
            if (built.net != null && built.GetParentEntity() == null) (step = _joining ?? NewStep(player)).Add(built);       // a part of a boat moves away, that is never undone
            var block = built as BuildingBlock;
            if (block == null)
            {
                if (built is Workbench) NextTick(() => FillWorkbench(built as Workbench));
                NextTick(() => AutoPower(player, built));
                if (built is Elevator && WantsPower(state, built)) NextTick(() => CallButton(player, (Elevator)built));
                if (state.ActiveOrder > 1) NextTick(() => CopyDeployable(player, built, state, step));
                return;
            }
            // a wall in front of a lift shaft: the call button comes out of it again (after the symmetric copies)
            if (_elevators.Count > 0) timer.Once(0.2f, () => { foreach (var e in _elevators.ToList()) MoveButton(e); });
            ulong ownerId = player.userID;
            var chosen = ChosenGrade(state);
            int order = state.ActiveOrder;
            Vector3 center = state.Center;
            float axis = state.Axis;
            if (state.AutoParts.Count > 0) timer.Once(0.15f, () => AutoPart(planner, player, block, step));      // after the symmetric copies of the wall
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
                foreach (var move in Moves(order, axis))
                {
                    var copy = SpawnCopy(block, center, move, ownerId, colour, reserved);
                    if (copy != null) step?.Add(copy);
                }
            });
        }

        // Container skins get a colour index; 0 means "random" and the game rolls a new one per block.
        // Order: colour chosen in the game's settings, else the colour most of this building already has, else the locked one.
        private static uint ResolveColour(BasePlayer player, BuildingBlock block, BuildState state, ulong skin)
        {
            if (state.ContainerColour > 0) return state.ContainerColour; // picked in the menu or locked earlier
            uint fromSettings = PlayerColour(player, skin);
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
            var blocks = building.buildingBlocks.Where(b => b != null && !b.IsDestroyed && ColourOf(b) != 0 && ColourOf(b) != colour && !Theirs(player, b)).ToList();
            if (blocks.Count > 0) IslandStep(player, Mark(player, "before /color"));
            foreach (var b in blocks)
            {
                SetColour(b, colour);
                b.SendNetworkUpdate();
            }
            state.ContainerColour = colour;
            SaveBuildStates();
            SendReply(player, blocks.Count + " container pieces set to one color.");
        }

        private BuildingBlock SpawnCopy(BuildingBlock source, Vector3 center, Move move, ulong ownerId, uint colour, List<Vector3> reserved)
        {
            Vector3 copyCenter = SlotOf(source, center, move);
            if (SlotTaken(copyCenter, reserved) || InWall(source, copyCenter) && !InWall(source, WorldCenter(source)) || Foreign(ownerId, copyCenter)) return null;
            if (Refused(source, PlaceOf(source, center, move), TurnOf(source, move)))
            {
                TellRefused(BasePlayer.FindByID(ownerId));
                return null;
            }

            var copy = GameManager.server.CreateEntity(source.PrefabName, PlaceOf(source, center, move), TurnOf(source, move), true) as BuildingBlock;
            if (copy == null) return null;
            copy.OwnerID = ownerId;
            copy.Spawn();
            if (!JoinBuilding(copy))
            {
                copy.Kill();
                var owner = BasePlayer.FindByID(ownerId);
                if (owner != null) SendReply(owner, "Symmetry: one copy left out, it would connect two buildings that each have a tool cupboard.");
                return null;
            }
            ChangeGrade(copy, source.grade, source.skinID, colour);
            copy.SetHealthToMax();
            copy.SendNetworkUpdate();
            reserved.Add(copyCenter);
            return copy;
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
                BedTest(problems);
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
                // a real base with neighbours on all sides, two floors: nothing the game allows by hand is left out
                var heart = make(FoundationPrefab, at, 0f);
                var base4 = new BuildState { AutoLock = false, AutoPower = false, HasCenter = true, Center = at, Enabled = true };
                base4.Orders.Add(4);
                // a box whose copies would hang in the air: the game would take them away later, so there are none
                var lone = make(FoundationPrefab, at + new Vector3(12f, 0f, 0f), 0f);
                Physics.SyncTransforms();
                var box = make(PartPrefab("box.wooden.large"), at + new Vector3(12f, 0.1f, 0f), 0f);
                ((DecayEntity)box).AttachToBuilding(((DecayEntity)lone).buildingID);      // in another building than its floor it would not stand
                Physics.SyncTransforms();
                int alone = all().Count;
                if (!Stands(box)) problems.Add("a box on a foundation does not stand");
                Copy(box, base4);
                if (all().Count != alone) problems.Add("a box was copied to where nothing is under it");
                box.Kill();
                lone.Kill();
                foreach (var part in new[]
                {
                    new { Path = FoundationPrefab, At = new Vector3(3f, 0f, 0f), Yaw = 0f }, new { Path = FoundationPrefab, At = new Vector3(3f, 0f, 3f), Yaw = 0f }, new { Path = WallPrefab, At = new Vector3(4.5f, 0f, 0f), Yaw = 0f },
                    new { Path = core + "wall.doorway/wall.doorway.prefab", At = new Vector3(1.5f, 0f, 0f), Yaw = 0f }, new { Path = WallPrefab, At = new Vector3(4.5f, 0f, 3f), Yaw = 0f }, new { Path = WallPrefab, At = new Vector3(3f, 0f, 4.5f), Yaw = 270f },
                    new { Path = core + "floor/floor.prefab", At = new Vector3(3f, 3f, 0f), Yaw = 0f }, new { Path = core + "floor/floor.prefab", At = new Vector3(3f, 3f, 3f), Yaw = 0f }, new { Path = WallPrefab, At = new Vector3(4.5f, 3f, 0f), Yaw = 0f },
                    new { Path = core + "roof/roof.prefab", At = new Vector3(3f, 3f, 3f), Yaw = 0f }, new { Path = PartPrefab("box.wooden.large"), At = new Vector3(3f, 0.1f, 0f), Yaw = 0f }
                })
                {
                    int before = all().Count;
                    Copy(make(part.Path, at + part.At, part.Yaw), base4);
                    if (all().Count != before + 4) problems.Add("base 4-SIDED: " + (all().Count - before) + " of 4 " + part.Path.Substring(part.Path.LastIndexOf('/') + 1) + " at " + part.At);
                }
                foreach (var e in all()) e.Kill();
                // a frame stands where a copy would go: no wall in it, also half a wall higher or lower, but one on top of it
                foreach (float up in new[] { 0f, 1.5f, -1.5f, 3f })
                {
                    make(core + "wall.frame/wall.frame.prefab", at + new Vector3(-10.5f, 0f, 0f), 180f);
                    Physics.SyncTransforms();
                    Copy(make(WallPrefab, at + new Vector3(10.5f, up, 0f), 0f), base4);
                    int walls = all().Count(e => e.ShortPrefabName == "wall");
                    if (walls != (up == 3f ? 4 : 3)) problems.Add("a frame in the way, wall " + up + " m higher: " + walls + " walls");
                    foreach (var e in all()) e.Kill();
                }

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

                        // across a mirror axis but not symmetric to it: the copy would stick in the original
                        if (mode == MirrorA || mode == Quad)
                            foreach (var path in new[] { core + "foundation.triangle/foundation.triangle.prefab", FoundationPrefab })
                            {
                                var source = make(path, state.Center + along * 9f + across * 1f, turned + 20f);
                                Physics.SyncTransforms();
                                Copy(source, state);
                                int copies = all().Count(e => e != source && e.prefabID == source.prefabID && !middle.Contains(e));
                                if (copies != (mode == Quad ? 1 : 0)) problems.Add(shape.Key + " " + ModeName(mode) + ": " + source.ShortPrefabName + " in its own copy, " + copies + " copies");
                                foreach (var e in all()) if (!middle.Contains(e)) e.Kill();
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
        private void CopyDeployable(BasePlayer player, BaseEntity source, BuildState state, Step step = null)
        {
            if (source == null || source.IsDestroyed) return;
            foreach (var spot in Spots(source, state))
            {
                if (SameAt(source, spot.Key).Count > 0 || Foreign(source.OwnerID, spot.Key)) continue;
                if (source.GetParentEntity() == null && Refused(source, spot.Key, spot.Value)) { TellRefused(player); continue; }
                var copy = GameManager.server.CreateEntity(source.PrefabName, spot.Key, spot.Value, true);
                if (copy == null) continue;
                copy.OwnerID = source.OwnerID;
                copy.enableSaving = source.enableSaving;
                copy.skinID = source.skinID;
                if (copy is SleepingBag) ((SleepingBag)copy).deployerUserID = ((SleepingBag)source).deployerUserID;      // read in Spawn; else nobody can respawn there
                copy.Spawn();
                if (!Stands(copy) && Stands(source)) { copy.Kill(); TellRefused(player); continue; }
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
                if (WantsLock(state, copy)) AutoLockDoor(player, copy);
                if (source is Door && !(source is LadderHatch) && source.IsOpen()) ((Door)copy).SetOpen(true, true);       // put in open, see AutoPart
                if (copy is Elevator) ((Elevator)copy).OnDeployed(null, null, null);    // finds the floor below and gets the lift
                AutoPower(player, copy);
                step?.Add(copy);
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

        // Would the game refuse this part here if he placed it by hand? Its own two checks: no room, and too close to another part.
        // Without them a foundation could stick in another one; the game took the two for neighbours and left the side between them open.
        private static bool Refused(BaseEntity source, Vector3 at, Quaternion turn)
        {
            const int people = 1 << 17;               // somebody standing there is no reason
            Physics.SyncTransforms();                 // the copies made just now too
            var volumes = PrefabAttribute.server.FindAll<DeployVolume>(source.prefabID);
            // where even the original would not pass (freely placed by an admin) the check says nothing
            if (DeployVolume.Check(at, turn, volumes, ~people) &&
                !DeployVolume.Check(source.transform.position, source.transform.rotation, volumes, null, DeployVolume.TypeFilterMode.Ignore, source, ~people)) return true;
            var block = source as BuildingBlock;
            return block != null && BuildingProximity.Check(BasePlayer.FindByID(source.OwnerID), block.blockDefinition, at, turn);
        }

        // the game's own check, which would take the part away later: is there a floor under it, or a wall behind it?
        private static bool Stands(BaseEntity e)
        {
            if (e is Elevator) return ((Elevator)e).GetElevatorInDirection(Elevator.Direction.Down) != null || ((Elevator)e).HasFloorSocketConnection();
            var ground = e.GetComponent<GroundWatch>();
            return ground == null || ground.OnGround() && (!ground.needBuildingBlock || ground.HasBuildingBlock());
        }

        private void TellRefused(BasePlayer player)
        {
            if (player != null) SendReply(player, "Symmetry: one copy left out, the game does not allow that part there (in or too close to another one, or nothing to stand on).");
        }

        // A slot is taken when any building block already fills that spot, whatever its type:
        // a wall is blocked by a half wall in the same frame, a centre triangle by itself rotated.
        private static bool SlotTaken(Vector3 slotCenter, List<Vector3> reserved)
        {
            foreach (var other in reserved)
                if (SameSlot(other, slotCenter)) return true;
            var found = new List<BuildingBlock>();
            Physics.SyncTransforms();                 // what was put up in this frame too
            Vis.Entities(slotCenter, 2f, found, LayerMask.GetMask("Construction"));
            foreach (var block in found)
                if (block != null && !block.IsDestroyed && SameSlot(WorldCenter(block), slotCenter)) return true;
            return false;
        }

        // A wall half a wall higher or lower than the wall or frame that stands there: the centres are 1.5 m apart, yet they are in each other.
        // On top of each other (also on a half or low wall) they only touch.
        private static bool InWall(BuildingBlock part, Vector3 center)
        {
            if (!part.ShortPrefabName.StartsWith("wall")) return false;
            var found = new List<BuildingBlock>();
            Vis.Entities(center, 3f, found, LayerMask.GetMask("Construction"));
            return found.Any(b => b != part && !b.IsDestroyed && b.ShortPrefabName.StartsWith("wall") && Dist2D(WorldCenter(b), center) < 0.5f &&
                Mathf.Abs(WorldCenter(b).y - center.y) < (b.bounds.size.y + part.bounds.size.y) / 2f - 0.25f);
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