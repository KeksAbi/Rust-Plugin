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
    [Info("Admin Chat Commands", "Alex", "1.19.1")]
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

        [PluginReference] private Plugin Lobby, PlotTools;

        private const float MarkerTeleportHeightOffset = 3f;
        private const float RaycastStartHeight = 1000f;
        private const float HammerRemoveRange = 30f;      // hammer + R removes, hammer + Ctrl+E honeycombs, this far
        private const string HarmonyId = "alex.adminchatcommands";

        private static AdminChatCommands _instance;
        private Harmony _harmony;
        private int _removeMask;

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
            foreach (var boost in UnityEngine.Object.FindObjectsOfType<VehicleSpeedBoost>()) UnityEngine.Object.Destroy(boost);
            foreach (var player in BasePlayer.activePlayerList) { CloseMenu(player); ClearStock(player); }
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
            // shortcut: after a reload of this plugin only builders on a plot get their rights back, add caves and raid rooms when it matters
            foreach (var player in BasePlayer.activePlayerList) { if (Lobby?.Call("BuildPlot", player) != null) _lobbyBuffs[player.userID] = true; ApplyMode(player); }
            timer.Every(KeepMarkInterval, KeepMarkTick);
            timer.Every(2f, () => { foreach (var player in BasePlayer.activePlayerList) { UpdateStock(player); KeepTools(player); } });      // also after a respawn or a stripped inventory
            LoadParts();
            // electrics placed with auto power before a reload keep it, and turrets their gun
            foreach (var e in BaseNetworkable.serverEntities.OfType<IOEntity>().ToList())
            {
                BuildState s;
                ulong owner = e.OwnerID != 0 ? e.OwnerID : e.GetParentEntity()?.OwnerID ?? 0;
                if (owner == 0 || !_build.TryGetValue(owner, out s)) continue;
                if (WantsPower(s, e)) _powered.Add(e.net.ID.Value);
                if (e is AutoTurret && s.TurretFill) _armed.Add(e.net.ID.Value);
            }
            foreach (var oven in BaseNetworkable.serverEntities.OfType<BaseOven>().Where(IsFurnace).ToList())
            {
                BuildState s;
                if (_build.TryGetValue(oven.OwnerID, out s) && s.AutoPower) oven.SetAlwaysOn(true);
            }
            timer.Every(PowerInterval, PowerTick);
        }

        private void OnPlayerConnected(BasePlayer player) { _creativeNow.Remove(player.userID); ApplyMode(player); }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            ulong id = player.userID;
            _godPlayers.Remove(id);
            _speed.Remove(id);
            _keep.Remove(id);
            _rambo.Remove(id);
            _undo.Remove(id);
            _redo.Remove(id);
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

        private void SetLobbyBuffs(ulong id, object state)
        {
            if (state is bool) _lobbyBuffs[id] = (bool)state;
            else _lobbyBuffs.Remove(id);
            var player = BasePlayer.FindByID(id);
            if (player == null) return;
            ApplyMode(player);
            if (state is bool && !(bool)state)
            {
                _godPlayers.Remove(id);
                _rambo.Remove(id);
                _speed.Remove(id);
            }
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
            string topic = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            // German topic names still work, English ones are shown
            topic = topic == "spieler" ? "player" : topic == "bauen" ? "build" : topic == "natur" ? "nature" : topic;
            topic = topic == "player" ? "admin" : topic;
            var group = topic == "" ? null : HelpGroups.FirstOrDefault(g => g.Key.StartsWith(topic) && (!g.Admin || HasRights(player)));
            _helpOpen[player.userID] = group != null ? group.Key : Lobby?.Call("BuildPlot", player) != null ? "build" : "lobby";
            ShowHelp(player);
        }

        // rights on the server's own list, also while the switch in the lobby is off
        private static bool HasRights(BasePlayer player)
        {
            var user = ServerUsers.Get(player.userID);
            return player.IsAdmin || user != null && (user.group == ServerUsers.UserGroup.Owner || user.group == ServerUsers.UserGroup.Moderator);
        }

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
            ui.Header("Commands", "Type them in the chat. Click a group to open it." + (rights && !adminOn ? " Admin commands need the Admin button on the Play page." : ""));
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
                new[] { "/help [group]", "this window" },
            } },
            new HelpGroup { Key = "training", Icon = "target", Title = "Aim training", Where = "in the lobby", Rows = new[]
            {
                new[] { "/aim on | off", "panel with your hits, accuracy and spray" },
                new[] { "/aim reset", "clear the shots of this weapon" },
                new[] { "/aim calib", "measure the recoil of the weapon in your hand" },
                new[] { "/reaction", "start or stop the reaction trainer" },
            } },
            new HelpGroup { Key = "build", Icon = "hammer", Title = "Your plot", Where = "in build rooms", Rows = new[]
            {
                new[] { "Middle mouse", "building tools: material, skin, color, symmetry, auto doors, power" },
                new[] { "/home", "back to your plot" },
                new[] { "/height", "move your whole build up or down" },
                new[] { "/menu", "building tools" },
                new[] { "X, F1", "fly, take any item" },
                new[] { "Hammer + R", "remove the piece in front of you" },
                new[] { "Hammer + Ctrl + E", "on a foundation or floor: walls around it and a floor on top" },
                new[] { "F with the plan", "next material" },
                new[] { "/undo, /redo", "take back what you placed or removed" },
                new[] { "/color", "all container pieces of this building in one color" },
                new[] { "/merge", "join your own pieces (40 m) into one building" },
                new[] { "/clear inventory", "empty your inventory" },
                new[] { "/clear buildings [radius]", "delete everything around you, on your own plot only; then /confirm" },
                new[] { "/clear buildings type [radius]", "only walls, floors, foundations, doors or deployables" },
                new[] { "/clear except", "hit foundations to keep, then /clear buildings or /clear cancel" },
                new[] { "/god, /heal", "god mode, full health and food" },
                new[] { "/speed 0.1-10", "vehicle speed, 1 = normal" },
                new[] { "/unlockall", "unlock all blueprints" },
            } },
            new HelpGroup { Key = "base", Icon = "folder-open", Title = "Save and load bases", Where = "in build rooms and before a raid", Rows = new[]
            {
                new[] { "/base", "your bases, phases, costs, raid calculator" },
                new[] { "/base browser", "bases other players have shared" },
                new[] { "/base quicksave [name]", "save the base you stand on right now" },
                new[] { "/base load name [phase]", "put it on your plot; elsewhere a tool with a preview, left click builds" },
                new[] { "/base next | prev | complete", "while building: next phase, previous one, all" },
                new[] { "/base start name", "record: build, upgrade, tear down" },
                new[] { "/base save [name]", "finish this phase, the next one starts" },
                new[] { "/base save finish", "finish the last phase, the base is done" },
                new[] { "/base stop", "stop recording" },
                new[] { "/base area", "pick an area with the hammer and save it as a phase" },
                new[] { "/base speed | fake | real", "parts per second, phase colors, real look" },
                new[] { "/base snap | lock | tol", "with the tool: best spot, freeze the preview, tolerance" },
                new[] { "/base desc text", "description of the base" },
                new[] { "/base list | delete name", "show all, delete one" },
            } },
            new HelpGroup { Key = "raid", Icon = "shield", Title = "Raid simulator", Where = "in raid rooms", Rows = new[]
            {
                new[] { "/raid", "page of the raid or its result" },
                new[] { "/raid side red | blue", "say whose base this is" },
                new[] { "/base register", "remember what is in the boxes" },
                new[] { "/refill", "fill boxes and lockers again" },
                new[] { "/mls", "12 MLRS rockets at the enemy base" },
                new[] { "/skip", "owner: start the raid now" },
                new[] { "/raid end", "owner: end the raid" },
            } },
            new HelpGroup { Key = "admin", Icon = "crown", Title = "Admin tools", Where = "admin switched on", Admin = true, Rows = new[]
            {
                new[] { "/creative", "your building rights on or off, off = play legit" },
                new[] { "/noclip", "fly on or off" },
                new[] { "Map marker", "teleports you there" },
                new[] { "/rambo [real | hv | pyro | off]", "every shot a rocket, endless explosives" },
                new[] { "/loadout save | load | delete name", "keep an inventory and put it on again" },
                new[] { "/loadout loadtoggle name", "keep the inventory exactly like it, again = off" },
                new[] { "/loadout list | clear", "show all, empty the inventory" },
                new[] { "/mlrs spawn [number]", "MLRS trucks side by side" },
                new[] { "/mlrs load | pos | start | stop", "rockets, target, fire; /mlrs shows all" },
            } },
            new HelpGroup { Key = "nature", Icon = "leaf", Title = "Nature", Where = "admin switched on", Admin = true, Rows = new[]
            {
                new[] { "/lorax what [1-500]", "nodes, trees, farm, animals or all grow faster" },
                new[] { "/lorax off | status | list", "normal, values, spawn groups" },
            } },
            new HelpGroup { Key = "server", Icon = "wrench", Title = "Server", Where = "admin switched on", Admin = true, Rows = new[]
            {
                new[] { "/time hh:mm", "time of day" },
                new[] { "/save", "save the server now" },
                new[] { "/giveadmin name", "make somebody an admin (name, link or ID)" },
                new[] { "/adminlist", "all admins" },
            } },
        };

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
            SendReply(player, nowLegit
                ? "Legit mode: creative and admin buffs OFF. Turn off noclip with /noclip first if needed."
                : "Creative mode: admin buffs ON.");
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

        // /clear except: foundations picked with the hammer survive the next /clear buildings, with everything on them
        private readonly Dictionary<ulong, HashSet<BuildingBlock>> _keep = new Dictionary<ulong, HashSet<BuildingBlock>>();

        private const float ConfirmTime = 30f;
        private class PendingClear { public List<DecayEntity> Doomed; public int Radius; public float Until; }
        private readonly Dictionary<ulong, PendingClear> _pending = new Dictionary<ulong, PendingClear>();

        private const string ClearUsage = "/clear inventory = empty your inventory\n" +
            "/clear buildings [type] [radius in foundations, 1-300, default 80], then /confirm\n" +
            "Type: walls, floors, foundations, doors, deployables (no type = everything)\n" +
            "/clear except = pick foundations to keep, then /clear buildings [radius] and /confirm; /clear cancel drops the pick";

        // /clear inventory at once; /clear buildings only counts, /confirm removes: building blocks plus everything attached (doors, TCs, boxes ...)
        [ChatCommand("clear")]
        private void CmdClear(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (sub == "inventory" || sub == "inv")
            {
                player.inventory.Strip();
                SendReply(player, "Inventory emptied.");
                return;
            }
            if (sub == "except")
            {
                _keep[player.userID] = new HashSet<BuildingBlock>();
                SendReply(player, "Hit the foundations you want to keep with the hammer (again = deselect). " +
                    "Then /clear buildings [radius] and /confirm delete everything else, /clear cancel aborts.");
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
            var doomed = new List<DecayEntity>();
            var plot = player.IsAdmin ? null : Lobby?.Call("BuildPlot", player) as object[];      // the next plots are within reach
            foreach (var networkable in BaseNetworkable.serverEntities)
            {
                var entity = networkable as DecayEntity;
                if (entity == null || entity.IsDestroyed || (!(entity is BuildingBlock) && entity.buildingID == 0)) continue;
                if (plot != null && !OnPlot(entity.transform.position, (Vector3)plot[1], (float)plot[2])) continue;
                if ((entity.transform.position - centre).sqrMagnitude > range * range) continue;
                if (keep != null && OnKeptFoundation(entity, keep)) continue;
                if (kind != null && !IsClearKind(entity, kind)) continue;
                doomed.Add(entity);
            }
            if (doomed.Count == 0) { SendReply(player, "Nothing to remove within " + radius + " foundations."); return; }
            _pending[player.userID] = new PendingClear { Doomed = doomed, Radius = radius, Until = Time.realtimeSinceStartup + ConfirmTime };
            SendReply(player, string.Format("{0} building parts and objects within {1} foundations ({2:0} m){3} would be removed. Type /confirm within {4:0} s.",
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
                SendReply(player, "Nothing to confirm. First /clear buildings.");
                return;
            }
            _pending.Remove(player.userID);
            _keep.Remove(player.userID);
            int removed = 0;
            foreach (var entity in p.Doomed)
            {
                if (entity == null || entity.IsDestroyed) continue;
                entity.Kill(BaseNetworkable.DestroyMode.None);
                removed++;
            }
            Interface.CallHook("OnBuildingsCleared", player);
            SendReply(player, string.Format("Removed {0} building parts and building objects within {1} foundations ({2:0} m).", removed, p.Radius, p.Radius * FoundationSize));
            Puts(string.Format("{0} cleared {1} entities in {2} m", player.displayName, removed, p.Radius * FoundationSize));
        }

        private static bool OnPlot(Vector3 p, Vector3 center, float half) => Mathf.Abs(p.x - center.x) <= half + 3f && Mathf.Abs(p.z - center.z) <= half + 3f;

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

        [ChatCommand("giveadmin")]
        private void CmdGiveAdmin(BasePlayer player, string command, string[] args)
        {
            if (!IsAllowed(player)) return;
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
            if (!IsAllowed(player)) return;
            var sb = new StringBuilder("<color=#ffb400>Admins</color>");
            int count = 0;
            foreach (var user in ServerUsers.GetAll(ServerUsers.UserGroup.Owner))
            {
                var p = BasePlayer.FindByID(user.steamid) ?? BasePlayer.FindSleeping(user.steamid);
                string name = p != null ? p.displayName : user.username;
                if (string.IsNullOrEmpty(name) || name == "unnamed") name = "unknown";
                sb.Append('\n').Append(name).Append(" - ").Append(user.steamid);
                if (p != null && p.IsConnected) sb.Append(" (online)");
                count++;
            }
            if (count == 0) sb.Append("\nnone");
            SendReply(player, sb.ToString());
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
                _lobbyBuffs[9200] = false;
                UpdateStock(bot);
                if (main.itemList.Count != 2 || main.capacity != MainSlots + 1 || bot.inventory.GetAmount(ItemManager.FindItemDefinition("wood").itemid) != 10) problems.Add("after creative " + main.itemList.Count + " items, " + main.capacity + " slots");
                Puts("craft stock: " + all + " things to craft out of " + Ingredients().Count + " ingredients");
            }
            catch (System.Exception e) { problems.Add(e.ToString()); }
            finally { _lobbyBuffs.Remove(9200); bot.inventory.Strip(); bot.Kill(); }
            Puts("craftstock: " + (problems.Count == 0 ? "PASS" : "FAIL\n  " + string.Join("\n  ", problems)));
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
            { "40mm", "ammo.grenadelauncher.he" }
        };
        private const float GrenadeSpeed = 25f;   // thrown grenades fly like a hard throw, rockets keep their own speed
        private readonly Dictionary<ulong, string> _rambo = new Dictionary<ulong, string>();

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
            if (args.Length > 1 || RocketPrefab(type) == null)
            {
                SendReply(player, "Usage: /rambo [real|hv|pyro|he|smoke|40mm|off] (no word = on/off)");
                return;
            }
            _rambo[id] = type;
            var item = player.GetActiveItem();
            var weapon = item != null ? item.GetHeldEntity() as BaseProjectile : null;
            RefillMagazine(weapon);
            SendReply(player, "Rambo " + type.ToUpperInvariant() + ": every shot is a rocket or grenade, infinite ammo. Switch: /rambo real|hv|pyro|he|smoke|40mm, off: /rambo off");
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

        private void OnActiveItemChanged(BasePlayer player, Item oldItem, Item newItem)
        {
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

        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (input == null) return;
            // hammer + Ctrl+E on a foundation or floor: walls on all its edges and a floor on top (a honeycomb cell)
            if (input.IsDown(BUTTON.DUCK) && input.WasJustPressed(BUTTON.USE) && HasBuffs(player))
            {
                var held = player.GetActiveItem();
                if (held != null && held.info.shortname == "hammer") { Honeycomb(player); return; }
            }
            bool reload = input.WasJustPressed(BUTTON.RELOAD);
            bool middle = input.WasJustPressed(BUTTON.FIRE_THIRD);
            if ((!reload && !middle) || !HasBuffs(player)) return;
            var item = player.GetActiveItem();
            string shortname = item != null ? item.info.shortname : null;

            // middle mouse with hammer or building plan opens the build menu, or closes it when it is open
            if (middle && (shortname == "hammer" || shortname == "building.planner"))
            {
                if (UiKit.PageOf(player) == ToolsPage) CloseMenu(player);
                else ShowMenu(player);
                return;
            }
            if (!reload || shortname != "hammer") return;

            RaycastHit hit;
            if (!Physics.Raycast(player.eyes.HeadRay(), out hit, HammerRemoveRange, _removeMask, QueryTriggerInteraction.Ignore)) return;
            var entity = hit.GetEntity();
            if (entity == null || entity.IsDestroyed || entity is BasePlayer) return;

            string name = entity.ShortPrefabName;
            // collect the symmetric twins before the original is gone
            var twins = entity is BuildingBlock ? SymmetricTwins((BuildingBlock)entity, StateOf(player)).Cast<BaseEntity>().ToList() : DeployableTwins(entity, StateOf(player));
            if (entity.GetParentEntity() == null) NewStep(player).Gone.AddRange(new[] { entity }.Concat(twins).Where(e => !e.IsDestroyed).SelectMany(WithFilling).Distinct().Select(SnapOf));
            entity.Kill(BaseNetworkable.DestroyMode.Gib);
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
        private const bool WallFlip = false;   // turns every wall 180 degrees, if their soft side ends up outside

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
            bool roof;
            int walls = HoneycombAt(block, floorPrefab, player.userID, out roof);
            SendReply(player, "Honeycomb: placed " + walls + (walls == 1 ? " wall" : " walls") + (roof ? " and a ceiling." : "."));
        }

        private static int HoneycombAt(BuildingBlock block, string floorPrefab, ulong ownerId, out bool roof)
        {
            uint colour = ColourOf(block);
            int walls = 0;
            foreach (var spot in WallSpots(block))
                if (!BlockNear(spot.Key, 0.6f, "wall") && Place(WallPrefab, spot.Key, spot.Value, block, ownerId, colour) != null) walls++;
            var top = block.transform.position + block.transform.up * 3f;
            roof = !BlockNear(top, 0.6f, "floor") && Place(floorPrefab, top, block.transform.rotation, block, ownerId, colour) != null;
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
                if (WallFlip) rot = Quaternion.AngleAxis(180f, Vector3.up) * rot;
                var pos = block.transform.position + block.transform.rotation * female.position - rot * male.position;
                spots.Add(new KeyValuePair<Vector3, Quaternion>(pos, rot));
            }
            return spots;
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
            block.AttachToBuilding(source);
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
                bool roof, roof2;
                int walls = HoneycombAt(found, FloorAbove[kind], 0, out roof);
                int again = HoneycombAt(found, FloorAbove[kind], 0, out roof2);
                var near = new List<BuildingBlock>();
                Vis.Entities(at + Vector3.up * 1.5f, 4f, near, LayerMask.GetMask("Construction"));
                var parts = near.Where(b => b != found).ToList();
                spawned.AddRange(parts.Cast<BaseEntity>());
                var lines = new List<string>();
                foreach (var w in parts.Where(b => b.ShortPrefabName == "wall"))
                {
                    var mid = w.transform.position + w.transform.up * 1.5f;   // wall middle, 1.5 m up
                    var flat = found.transform.InverseTransformPoint(w.transform.position);
                    lines.Add("wall at " + flat.ToString("F2") + " grade " + w.grade + ", up " + w.transform.up.ToString("F2") + ", forward " + w.transform.InverseTransformDirection(w.transform.forward).ToString("F2"));
                }
                var floor = parts.FirstOrDefault(b => b.ShortPrefabName.StartsWith("floor"));
                Puts(kind + ": " + walls + " walls, roof " + roof + "; again " + again + " walls, roof " + roof2 + "; floor " + (floor != null ? floor.ShortPrefabName + " at " + found.transform.InverseTransformPoint(floor.transform.position).ToString("F2") + " grade " + floor.grade : "none") + "\n  " + string.Join("\n  ", lines.ToArray()));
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
            });
        }

        private List<BuildingBlock> SymmetricTwins(BuildingBlock source, BuildState state)
        {
            var twins = new List<BuildingBlock>();
            int order = state.ActiveOrder;
            if (order == 0) return twins;
            Vector3 sourceCenter = WorldCenter(source);
            for (int k = 1; k < order; k++)
            {
                Vector3 slot = state.Center + Quaternion.Euler(0f, 360f * k / order, 0f) * (sourceCenter - state.Center);
                slot.y = sourceCenter.y;
                var found = new List<BuildingBlock>();
                Vis.Entities(slot, 2f, found, LayerMask.GetMask("Construction"));
                foreach (var block in found)
                    if (block != source && !block.IsDestroyed && block.prefabID == source.prefabID
                        && SameSlot(WorldCenter(block), slot) && !twins.Contains(block))
                        twins.Add(block);
            }
            return twins;
        }

        // deployables: same prefab at the rotated pivot
        private static List<BaseEntity> DeployableTwins(BaseEntity source, BuildState state)
        {
            var twins = new List<BaseEntity>();
            int order = state.ActiveOrder;
            if (order == 0 || source.GetParentEntity() != null) return twins;
            for (int k = 1; k < order; k++)
            {
                Vector3 spot = state.Center + Quaternion.Euler(0f, 360f * k / order, 0f) * (source.transform.position - state.Center);
                spot.y = source.transform.position.y;
                var found = new List<BaseEntity>();
                Vis.Entities(spot, 0.3f, found);
                foreach (var e in found)
                    if (e != source && !e.IsDestroyed && e.prefabID == source.prefabID && Vector3.Distance(e.transform.position, spot) < 0.3f && !twins.Contains(e))
                        twins.Add(e);
            }
            return twins;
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
            public int GradeType = -1;      // BuildingGrade.Enum as int, -1 = no auto-upgrade
            public ulong SkinId;
            public Dictionary<int, ulong> SkinOf = new Dictionary<int, ulong>();      // the skin every other material had last

            public void SwitchTo(int grade)
            {
                if (GradeType == grade) return;
                SkinOf[GradeType] = SkinId;
                SkinOf.TryGetValue(grade, out SkinId);
                GradeType = grade;
            }

            public bool HasCenter;
            public float CenterX, CenterY, CenterZ;
            public string CenterInfo = "";
            public List<int> Orders = new List<int>(); // symmetry orders the base around the center allows
            public int Order;               // index into Orders
            public bool Enabled;            // "Toggle Symmetry" keeps the centre but pauses copying
            public uint ContainerColour;    // locked container colour, 0 = not decided yet
            public bool BgradeOn = true;    // false = twig is picked; the last other material stays known
            public bool AutoLock = true;    // every door you place gets a code lock with your code
            public bool AutoPower = true;   // placed electrics get power; turrets a gun and ammo, SAM sites ammo
            public string LockCode = "";    // your code, made once; you and your team are on every lock
            // what goes by itself into a new doorway, frame or window; "" = nothing
            public bool AutoDoor, DoorsOpen, AutoHatch, AutoWindow, HatchLock = true;
            public string Door = "door.hinged.metal", DoubleDoor = "door.double.hinged.metal", Hatch = "floor.ladder.hatch", TriangleHatch = "floor.triangle.ladder.hatch", Window = "wall.window.bars.metal", Embrasure = "";
            public HashSet<string> PowerTypes = new HashSet<string>();      // these run without wires even while AutoPower (all of them) is off
            public bool TurretFill = true;  // new turrets get this gun and ammo
            public string TurretGun = "pistol.python";
            public bool RotateKey = true;   // F with the building plan in hand goes to the next material
            public bool KeepTools;          // building plan and hammer are always there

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
            var plot = Lobby?.Call("BuildPlot", player) as object[];
            return plot != null && plot.Length >= 7 && (ulong)plot[6] == player.userID &&
                OnPlot(player.transform.position, (Vector3)plot[1], (float)plot[2]) ? plot : null;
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
            if (plot == null) { SendReply(player, "Stand on your own build plot."); return; }
            var state = StateOf(player);
            ulong skin = 0;
            if (target != BuildingGrade.Enum.Twigs)
            {
                if (state.GradeType == (int)target) skin = state.SkinId;
                else state.SkinOf.TryGetValue((int)target, out skin);
            }
            uint colour = DetailOf(skin) == null ? 0u : (state.ContainerColour != 0 ? state.ContainerColour : PlayerColour(player, skin));
            ulong id = player.userID;
            if (!_grading.Add(id)) { UiKit.Toast(player, "Plot change already running.", "info"); return; }
            var center = (Vector3)plot[1];
            float half = (float)plot[2];
            string key = (string)plot[0];
            int changed = 0, skipped = 0, index = 0;
            var blocks = Nearby<BuildingBlock>(player).Where(b => !(b is BoatBuildingBlock) && !MatchesPlotGrade(b, target, skin, colour)).ToList();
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
                        if (b == null || b.IsDestroyed || MatchesPlotGrade(b, target, skin, colour) || !OnPlot(b.transform.position, center, half)) continue;
                        if (SetPlotMaterial(b, target, skin, colour)) changed++; else skipped++;
                    }
                    if (index < blocks.Count) { NextTick(step); pending = true; return; }
                    string result = changed + " blocks changed to " + target + (skipped > 0 ? ", " + skipped + " unsupported" : "") + ".";
                    SendReply(player, result);
                    UiKit.Toast(player, result, "hammer", UiKit.Build);
                }
                finally { if (!pending) _grading.Remove(id); }
            };
            step();
        }

        [ChatCommand("bgrade")]
        private void CmdBgrade(BasePlayer player, string command, string[] args)
        {
            if (args.Length > 0 && args[0].ToLowerInvariant() == "all") CmdPlotGrade(player, command, args.Skip(1).ToArray());
            else CmdMenu(player, command, args);
        }

        // ---------- building tools page (window and components come from UiKit) ----------

        private const string ToolsPage = "tools";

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

        private void ShowMenu(BasePlayer player)
        {
            if (_grades.Count == 0) LoadGradeOptions();
            var state = StateOf(player);
            SaveBuildStates(); // every menu change ends here, so this is the one save point
            UiKit.Show(player, ToolsPage, "play", ui => DrawTools(ui, player, state));
        }

        private void DrawTools(UiKit.Ui ui, BasePlayer player, BuildState state)
        {
            string page = TabOf(player.userID, "page");
            ui.Header("Building tools", page == "plot" ? "Your island and your own settings." : "Apply to everything you build from now on.", UiKit.Navigation.Length > 0 ? "lobby.ui tab build" : null);
            ui.Segments(ui.Root, 612, 20, 360, 32, ToolTabs, page, "menu.card page");
            if (page == "auto") { DrawAutoPage(ui, player.userID, state); return; }
            if (page == "power") { DrawPowerPage(ui, player.userID, state); return; }
            if (page == "plot") { DrawPlotPage(ui, player, state); return; }
            var gradeCard = ui.Card(ui.Root, 28, 76, 464, 356);
            DrawGradeCard(ui, gradeCard, state);
            if (OwnedBuildPlot(player) != null)
            {
                string apply = ui.Tap(gradeCard, 268, 16, 176, 36, "menu.plotgrade", UiKit.Alpha(UiKit.Build, 0.55f), ui.T.FillHover, ui.T.FillPressed, 10);
                ui.Text(apply, 0, 0, 176, 36, "Apply to entire plot", 13, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            }
            DrawSymmetryCard(ui, ui.Card(ui.Root, 508, 76, 464, 356), state);
            AutoCard(ui, 28, "lock", "Auto lock", state.LockCode.Length > 0 ? "New doors lock with code " + state.LockCode : "New doors get a code lock", state.AutoLock, "menu.autolock");
            AutoCard(ui, 508, "zap", "Auto power", "No wires needed, furnaces burn, turrets get ammo", state.AutoPower, "menu.autopower");
        }

        private static string GradeName(GradeOption option) => option.Skin == 0 && option.Name == "Default" ? "Default" : option.Name.Replace("Upgrade to ", "");

        private static void AutoCard(UiKit.Ui ui, float x, string icon, string title, string text, bool on, string command)
        {
            string card = ui.Card(ui.Root, x, 444, 464, 70);
            ui.Icon(card, icon, 22, 24, 22, on ? UiKit.Success : ui.T.Muted);
            ui.Text(card, 62, 14, 320, 22, title, 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(card, 62, 35, 330, 20, text, 13, ui.T.Muted);
            ui.Toggle(card, 400, 22, on, command);
        }

        private static void CardTitle(UiKit.Ui ui, string card, string title, string text, bool on, string command)
        {
            ui.Text(card, 20, 14, 300, 26, title, 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            ui.Text(card, 20, 38, 340, 18, text, 12, ui.T.Muted);
            ui.Toggle(card, 400, 22, on, command);
        }

        private void DrawGradeCard(UiKit.Ui ui, string card, BuildState state)
        {
            var selected = ChosenGrade(state);      // null = twig, parts stay as the game places them
            ui.Text(card, 20, 14, 330, 26, "Building grade", 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            ui.Text(card, 20, 38, 330, 18, "Parts are placed as " + (selected == null ? "Twig" : GradeName(_skins[selected.Grade][0])), 12, ui.T.Muted);

            // materials
            float tile = (424f + 10f) / (_grades.Count + 1) - 10f;
            for (int i = 0; i <= _grades.Count; i++)
            {
                var grade = i == 0 ? BuildingGrade.Enum.Twigs : _grades[i - 1];
                bool active = grade == (selected == null ? BuildingGrade.Enum.Twigs : selected.Grade);
                float x = 20 + i * (tile + 10f);
                string cell = active ? ui.Panel(card, x, 70, tile, 82, UiKit.Alpha(UiKit.Build, 0.55f), 14) : ui.Tap(card, x, 70, tile, 82, "menu.gradeset " + (int)grade, ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 14);
                string shortname;
                if (GradeIcons.TryGetValue(grade, out shortname)) ui.Item(cell, shortname, (tile - 46f) / 2f, 8, 46);
                ui.Text(cell, 0, 57, tile, 18, i == 0 ? "Twig" : GradeName(_skins[grade][0]), 12, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
                if (active) ui.Outline(cell, 0, 0, tile, 82, UiKit.Build, 14, 2);
            }

            // skins of the selected material
            ui.Text(card, 20, 162, 200, 22, "Skin", 13, ui.T.Muted);
            if (selected != null)
            {
                var skins = _skins[selected.Grade];
                for (int i = 0; i < skins.Count && i < 6; i++)
                {
                    float x = 20 + i % 3 * 143, y = 186 + i / 3 * 38;
                    string name = skins[i].Skin == 0 ? "Default" : GradeName(skins[i]);
                    if (skins[i].Skin == selected.Skin) ui.Primary(card, x, y, 138, 32, name, "menu.skinset " + skins[i].Skin, UiKit.Build, null, 12);
                    else ui.Secondary(card, x, y, 138, 32, name, "menu.skinset " + skins[i].Skin, null, 12);
                }
            }
            else ui.Text(card, 20, 186, 400, 32, "Twig has no skins.", 13, ui.T.Faint);

            // container colours, only for skins that have a palette
            var palette = PaletteFor(selected);
            ui.Text(card, 20, 270, 200, 22, "Color", 13, ui.T.Muted);
            if (palette == null || palette.Length == 0) { ui.Text(card, 20, 294, 400, 32, selected == null ? "Twig has no colors." : "This skin has no colors.", 13, ui.T.Faint); return; }
            float step = Mathf.Min(424f / palette.Length, 40f), size = Mathf.Min(step - 6f, 32f);
            for (int i = 0; i < palette.Length; i++)
            {
                uint index = (uint)(i + 1);
                float x = 20 + i * step;
                var c = palette[i];
                string color = F(c.r) + " " + F(c.g) + " " + F(c.b) + " 1";
                if (state.ContainerColour == index) ui.Outline(card, x - 3, 293, size + 6, size + 6, UiKit.Build, 10, 2);
                ui.Tap(card, x, 296, size, size, "menu.colour " + index, color, UiKit.Alpha(color, 0.8f), UiKit.Alpha(color, 0.6f), 8);
            }
        }

        private void DrawSymmetryCard(UiKit.Ui ui, string card, BuildState state)
        {
            int shown = state.HasCenter && state.Orders.Count > 0 ? state.Orders[Mathf.Clamp(state.Order, 0, state.Orders.Count - 1)] : 0;
            bool on = state.HasCenter && state.Enabled;
            CardTitle(ui, card, "Symmetry", !state.HasCenter ? "No center set yet" : on ? "Active, " + shown + "-sided" : "Paused, " + shown + "-sided", on, "menu.toggle");

            // preview with arrows to step through the symmetries this base allows
            string preview = ui.Panel(card, 70, 70, 324, 170, ui.T.Fill, 14);
            DrawSymmetryShape(ui, preview, shown, on);
            ui.Text(preview, 0, 0, 324, 170, shown == 0 ? "Not set" : shown + "-sided", 16, shown == 0 ? ui.T.Faint : ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            ui.Secondary(card, 20, 137, 36, 36, null, state.Orders.Count > 1 ? "menu.sym -1" : null, "chevron-left", 15);
            ui.Secondary(card, 408, 137, 36, 36, null, state.Orders.Count > 1 ? "menu.sym 1" : null, "chevron-right", 15);

            ui.Text(card, 20, 246, 424, 38, state.Pick != null ? "Hit the pattern foundations with the hammer, then finish here." : state.HasCenter ? state.CenterInfo : "Set symmetry, then hit the symmetric foundations with the hammer.", 12, ui.T.Muted, TextAnchor.MiddleCenter);
            ui.Primary(card, 20, 296, 186, 38, state.Pick != null ? "Finish pattern (" + state.Pick.Count + ")" : "Set symmetry", "menu.center", UiKit.Build, "hexagon");
            ui.Secondary(card, 214, 296, 120, 38, "Copy nearby", "menu.copysym", "download");
            ui.Danger(card, 342, 296, 102, 38, "Delete", state.HasCenter ? "menu.delete" : null, "trash-2");
        }

        // a regular outline, the edges that repeat are marked
        private static void DrawSymmetryShape(UiKit.Ui ui, string parent, int sides, bool active)
        {
            const float cx = 162f, cy = 85f, radius = 66f;
            var vertices = new List<Vector2>();
            if (sides == 2 || sides == 0 || sides == 4)
            {
                // 2-sided: wide rectangle; 4-sided and not set: square
                float hx = sides == 2 ? 100f : 58f, hy = sides == 2 ? 46f : 58f;
                vertices.AddRange(new[] { new Vector2(cx - hx, cy - hy), new Vector2(cx + hx, cy - hy), new Vector2(cx + hx, cy + hy), new Vector2(cx - hx, cy + hy) });
            }
            else
                for (int i = 0; i < sides; i++)
                {
                    float angle = (90f - 360f * i / sides) * Mathf.Deg2Rad;
                    vertices.Add(new Vector2(cx + radius * Mathf.Cos(angle), cy - radius * Mathf.Sin(angle) + (sides == 3 ? 14f : 0f)));
                }

            int every = sides > 0 ? vertices.Count / sides : int.MaxValue; // rectangle: every 2nd edge for 2-sided
            for (int e = 0; e < vertices.Count; e++)
            {
                Vector2 a = vertices[e], b = vertices[(e + 1) % vertices.Count];
                ui.Line(parent, a.x, a.y, b.x, b.y, 2f, sides == 0 ? ui.T.Line : ui.T.Faint);
                if (!active || e % every != 0) continue;
                Vector2 from = Vector2.Lerp(a, b, 0.08f), to = Vector2.Lerp(a, b, 0.5f);
                ui.Line(parent, from.x, from.y, to.x, to.y, 5f, UiKit.Ink(UiKit.Build));
            }
        }

        private void OnUiPreview(BasePlayer bot, System.Action<string> snap)
        {
            if (_grades.Count == 0) LoadGradeOptions();
            var state = new BuildState();
            System.Action<string> draw = name => { UiKit.Show(bot, ToolsPage, "play", ui => DrawTools(ui, bot, state)); snap(name); };
            draw("tools-empty");
            foreach (var g in new[] { "", "build", "server" }) { UiKit.Show(bot, "help", "help", ui => DrawHelp(ui, g, g != "build", false)); snap("help" + (g == "" ? "" : "-" + g)); }
            state.BgradeOn = true;
            state.GradeType = (int)BuildingGrade.Enum.Metal;
            foreach (var option in _skins[BuildingGrade.Enum.Metal]) if (PaletteFor(option) != null) state.SkinId = option.Skin;
            state.ContainerColour = 3;
            state.HasCenter = state.Enabled = state.AutoLock = true;
            state.CenterInfo = "Center between 8 foundations";
            state.Orders.AddRange(new[] { 2, 3, 4, 6 });
            for (int i = 0; i < 4; i++) { state.Order = i; draw("tools-symmetry" + state.Orders[i]); }
            state.AutoDoor = state.AutoWindow = true;
            foreach (var tab in ToolTabs.Skip(1)) { SetTab(bot.userID, "page", tab[0]); draw("tools-" + tab[0]); }
            foreach (var card in new[] { "door WallFrame", "hatch FloorFrameTriangle", "window Shutters", "page auto" }) SetTab(bot.userID, card.Split(' ')[0], card.Split(' ')[1]);
            draw("tools-auto2");
            foreach (var tab in new[] { "lights", "misc" }) { SetTab(bot.userID, "power", tab); SetTab(bot.userID, "gun", "misc"); SetTab(bot.userID, "page", "power"); draw("tools-power-" + tab); }
            _tabs.Remove(bot.userID);
        }

        // for the preview of PlotTools: the Plot page with its sample island
        private void PreviewPlotPage(BasePlayer bot)
        {
            SetTab(bot.userID, "page", "plot");
            UiKit.Show(bot, ToolsPage, "play", ui => DrawTools(ui, bot, new BuildState()));
            _tabs.Remove(bot.userID);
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

        [ConsoleCommand("menu.gradeset")]
        private void ConMenuGradeSet(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            int grade = arg.GetInt(0, -1);
            if (grade != (int)BuildingGrade.Enum.Twigs && !_skins.ContainsKey((BuildingGrade.Enum)grade)) return;
            state.BgradeOn = grade != (int)BuildingGrade.Enum.Twigs;
            if (state.BgradeOn) state.SwitchTo(grade);
            ShowMenu(player);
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
            foreach (var option in _skins[selected.Grade]) if (option.Skin == skin) state.SkinId = skin;
            ShowMenu(player);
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
            ShowMenu(player);
        }

        [ConsoleCommand("menu.sym")]
        private void ConMenuSym(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            if (state.HasCenter && state.Orders.Count > 0) state.Order = Cycle(state.Order, arg.GetInt(0, 1), 0, state.Orders.Count - 1);
            ShowMenu(player);
        }

        [ConsoleCommand("menu.toggle")]
        private void ConMenuToggle(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var state = StateOf(player);
            if (state.HasCenter) state.Enabled = !state.Enabled;
            else SendReply(player, "Press Set Symmetry first.");
            ShowMenu(player);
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
            ShowMenu(player);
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
            state.HasCenter = true;
            state.Enabled = true;
            var owner = BasePlayer.FindByID(fromId) ?? BasePlayer.FindSleeping(fromId);
            SendReply(player, "Symmetry copied from " + (owner != null ? owner.displayName : fromId.ToString()) + ": " + state.ActiveOrder + "-sided.");
            ShowMenu(player);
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
            ShowMenu(player);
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
            ShowMenu(player);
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
            ShowMenu(player);
        }

        // ---------- auto power: electrics run without wiring; turrets get the chosen gun and ammo, SAM sites ammo ----------
        // Nobody is on the turret list, not even you: like a shotgun trap, the turret spares whoever is
        // authorised on the TC of its building.

        private const float PowerInterval = 5f;
        private readonly HashSet<ulong> _powered = new HashSet<ulong>(), _armed = new HashSet<ulong>();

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

        private void AutoPower(BasePlayer player, BaseEntity e)
        {
            if (e != null && !e.IsDestroyed && IsFurnace(e) && StateOf(player).AutoPower) ((BaseOven)e).SetAlwaysOn(true);
            if (e == null || e.IsDestroyed) return;
            var io = e as IOEntity ?? e.children.OfType<IOEntity>().FirstOrDefault();
            if (io == null || io.IsDestroyed || io.net == null) return;
            var state = StateOf(player);
            var turret = io as AutoTurret;
            if (turret != null && state.TurretFill)
            {
                turret.authorizedPlayers.Clear();
                Arm(turret, state.TurretGun, false);
            }
            if (!state.AutoPower && !WantsPower(state, io)) return;
            if (io is SamSite) Refill(io);
            if (PowerName(io) != null) _powered.Add(io.net.ID.Value);
            PowerUp(io);
        }

        private void Arm(AutoTurret turret, string gun, bool replace)
        {
            _armed.Add(turret.net.ID.Value);
            var old = turret.inventory.GetSlot(0);
            if (old != null && replace)
                foreach (var item in turret.inventory.itemList.ToList()) { item.RemoveFromContainer(); item.Remove(); }
            if (old == null || replace)
            {
                var item = ItemManager.CreateByName(gun, 1);
                if (item != null && !item.MoveToContainer(turret.inventory, 0)) item.Remove();
                turret.UpdateAttachedWeapon();
            }
            Refill(turret);
        }

        // a choice on the power page counts for what already stands here too
        private void ApplyPower(BasePlayer player, BuildState s)
        {
            foreach (var oven in Nearby<BaseOven>(player))
                if (IsFurnace(oven) && oven.HasFlag(BaseOven.AlwaysOn) != s.AutoPower) oven.SetAlwaysOn(s.AutoPower);
            foreach (var io in Nearby<IOEntity>(player))
            {
                if (io.net == null || PowerName(io) == null) continue;
                if (WantsPower(s, io))
                {
                    _powered.Add(io.net.ID.Value);
                    if (io is SamSite) Refill(io);
                    PowerUp(io);
                }
                else if (_powered.Remove(io.net.ID.Value) && io.inputs.All(x => x.connectedTo.Get(true) == null)) io.UpdateFromInput(0, 0);
            }
        }

        // a loaded or moved base gets the power its builder has switched on
        private void PowerAgain(BasePlayer player)
        {
            var s = StateOf(player);
            if (s.AutoPower || s.PowerTypes.Count > 0) ApplyPower(player, s);
        }

        // called by RaidSim for a whole plot, whoever built there; only the power, no ammo. Off = what its builder has switched on himself stays
        private void PowerPlot(Vector3 center, float half, bool on)
        {
            System.Func<BaseEntity, bool> here = e => e != null && !e.IsDestroyed && Mathf.Abs(e.transform.position.x - center.x) <= half && Mathf.Abs(e.transform.position.z - center.z) <= half;
            BuildState s;
            foreach (var oven in BaseNetworkable.serverEntities.OfType<BaseOven>().Where(e => IsFurnace(e) && here(e)).ToList())
            {
                bool burn = on || _build.TryGetValue(oven.OwnerID, out s) && s.AutoPower;
                if (oven.HasFlag(BaseOven.AlwaysOn) != burn) oven.SetAlwaysOn(burn);
            }
            foreach (var io in BaseNetworkable.serverEntities.OfType<IOEntity>().Where(e => here(e) && e.net != null && PowerName(e) != null).ToList())
            {
                ulong owner = io.OwnerID != 0 ? io.OwnerID : io.GetParentEntity()?.OwnerID ?? 0;
                if (on || _build.TryGetValue(owner, out s) && WantsPower(s, io)) { _powered.Add(io.net.ID.Value); PowerUp(io); }
                else if (_powered.Remove(io.net.ID.Value) && io.inputs.All(x => x.connectedTo.Get(true) == null)) io.UpdateFromInput(0, 0);
            }
        }

        // full magazine and every free slot full of the right ammo
        private static void Refill(IOEntity io)
        {
            var turret = io as AutoTurret;
            var sam = io as SamSite;
            ItemContainer inv = turret != null ? turret.inventory : sam != null ? sam.inventory : null;
            ItemDefinition ammo = sam != null ? sam.ammoType : null;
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
            io.SendNetworkUpdate();
        }

        private static void PowerUp(IOEntity io)
        {
            if (io.inputs == null || io.inputs.Length == 0 || io.IsPowered()) return;
            foreach (var slot in io.inputs) if (slot.connectedTo.Get(true) != null) return;
            io.UpdateFromInput(Mathf.Max(io.ConsumptionAmount(), 1) + 10, 0);
        }

        // keeps them powered; with infinite ammo they are topped up again
        private void PowerTick()
        {
            foreach (ulong id in _powered.Union(_armed).ToList())
            {
                var io = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as IOEntity;
                if (io == null || io.IsDestroyed) { _powered.Remove(id); _armed.Remove(id); continue; }
                if (_powered.Contains(id)) PowerUp(io);
                if (!_armed.Contains(id) && !(io is SamSite)) continue;
                var owner = BasePlayer.FindAwakeOrSleepingByID(io.OwnerID);
                if (owner != null && InfiniteAmmo(owner)) Refill(io);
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

        private static readonly string[] FitKinds = { "Doorway", "WallFrame", "FloorFrame", "FloorFrameTriangle", "Window", "Shutters" };
        private readonly Dictionary<string, List<string>> _fits = new Dictionary<string, List<string>>();       // kind of socket -> items
        private readonly Dictionary<string, List<string>> _guns = new Dictionary<string, List<string>>();       // rifles, pistols, smg, misc -> items
        private readonly Dictionary<uint, string> _ioName = new Dictionary<uint, string>();                     // prefab -> item, for what the power page lists

        private static readonly Dictionary<string, string[]> PowerItems = new Dictionary<string, string[]>
        {
            { "traps", new[] { "autoturret", "industrial.autoturret", "samsite", "electric.teslacoil" } },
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
            PrefabAttribute.server.Find<Construction>(StringPool.Get(path))?.allSockets.OfType<ConstructionSocket>().FirstOrDefault(x => x.male && FitKinds.Contains(x.socketType.ToString()));

        private void LoadParts()
        {
            foreach (var kind in FitKinds) _fits[kind] = new List<string>();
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

        // ---------- auto doors, hatches and windows ----------

        private static bool FillsFrames(BuildState s) => s.AutoDoor || s.AutoHatch || s.AutoWindow;

        private void AutoFit(BasePlayer player, BuildingBlock block, BuildState s, Step step)
        {
            if (block == null || block.IsDestroyed) return;
            var items = new List<string>();
            switch (block.ShortPrefabName)
            {
                case "wall.doorway": if (s.AutoDoor) items.Add(s.Door); break;
                case "wall.frame": if (s.AutoDoor) items.Add(s.DoubleDoor); break;
                case "floor.frame": if (s.AutoHatch) items.Add(s.Hatch); break;
                case "floor.triangle.frame": if (s.AutoHatch) items.Add(s.TriangleHatch); break;
                case "wall.window": if (s.AutoWindow) { items.Add(s.Window); items.Add(s.Embrasure); } break;
            }
            foreach (var item in items)
            {
                var e = FitInto(block, item, player.userID);
                if (e == null) continue;
                step?.Live.Add(e.net.ID.Value);
                if (WantsLock(s, e)) AutoLockDoor(player, e);
                var door = e as Door;
                if (door != null && !(door is LadderHatch) && s.AutoDoor && s.DoorsOpen && !items.Contains(s.Embrasure)) door.SetOpen(true, true);
            }
        }

        private static bool WantsLock(BuildState s, BaseEntity e) => e is LadderHatch ? s.HatchLock : e is Door && s.AutoLock;

        // the item stands where the game would snap it: its own socket on the first matching one of the block
        private static BaseEntity FitInto(BuildingBlock block, string shortname, ulong owner)
        {
            string path = string.IsNullOrEmpty(shortname) ? null : EntityPath(shortname);
            var male = path != null ? MaleOf(path) : null;
            var female = male != null ? PrefabAttribute.server.Find<Construction>(block.prefabID)?.allSockets.OfType<ConstructionSocket>().FirstOrDefault(x => x.female && x.socketType == male.socketType) : null;
            if (female == null) return null;
            var rot = block.transform.rotation * female.rotation * Quaternion.Inverse(male.rotation);
            var pos = block.transform.position + block.transform.rotation * female.position - rot * male.position;
            var e = GameManager.server.CreateEntity(path, pos, rot, true);
            if (e == null) return null;
            e.OwnerID = owner;
            e.Spawn();
            (e as DecayEntity)?.AttachToBuilding(block);
            return e;
        }

        // the build island the player is on, without one 60 m around him
        private IEnumerable<T> Nearby<T>(BasePlayer player) where T : BaseEntity
        {
            var plot = Lobby?.Call("BuildPlot", player) as object[];
            var at = plot != null ? (Vector3)plot[1] : player.transform.position;
            float half = plot != null ? (float)plot[2] : 60f;
            return BaseNetworkable.serverEntities.OfType<T>().Where(e => e != null && !e.IsDestroyed && Mathf.Abs(e.transform.position.x - at.x) <= half + 3f && Mathf.Abs(e.transform.position.z - at.z) <= half + 3f).ToList();
        }

        // ---------- undo and redo: what you placed (with copies, doors and upgrades) and what hammer + R removed ----------

        private class Snap
        {
            public string Prefab;
            public Vector3 Pos;
            public Quaternion Rot;
            public int Grade = -1;          // -1 = not a building block
            public ulong Skin, Owner, Old;
            public uint Colour;
            public bool Locked;
        }

        private class Step
        {
            public readonly List<ulong> Live = new List<ulong>();     // undoing takes these away
            public readonly List<Snap> Gone = new List<Snap>();       // and puts these back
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
            var list = StepsOf(_undo, player.userID);
            var step = new Step();
            list.Add(step);
            if (list.Count > MaxSteps) list.RemoveAt(0);
            _redo.Remove(player.userID);
            return step;
        }

        private static Snap SnapOf(BaseEntity e)
        {
            var block = e as BuildingBlock;
            return new Snap
            {
                Prefab = e.PrefabName, Pos = e.transform.position, Rot = e.transform.rotation, Owner = e.OwnerID, Skin = e.skinID, Old = e.net.ID.Value,
                Grade = block != null ? (int)block.grade : -1, Colour = block != null ? ColourOf(block) : 0u, Locked = e.GetSlot(BaseEntity.Slot.Lock) != null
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

        private bool Flip(BasePlayer player, Dictionary<ulong, List<Step>> from, Dictionary<ulong, List<Step>> to)
        {
            var list = StepsOf(from, player.userID);
            while (list.Count > 0)
            {
                var step = list[list.Count - 1];
                list.RemoveAt(list.Count - 1);
                var back = new Step();
                var live = step.Live.Select(Alive).Where(e => e != null).Distinct().ToList();
                back.Gone.AddRange(live.Select(SnapOf));
                foreach (var e in live) if (!e.IsDestroyed) e.Kill();
                foreach (var snap in step.Gone.OrderBy(x => x.Grade < 0).ThenBy(x => x.Pos.y))
                {
                    var e = PutBack(player, snap);
                    if (e != null) back.Live.Add(e.net.ID.Value);
                }
                if (back.Live.Count + back.Gone.Count == 0) continue;       // nothing of it is left, take the one before
                StepsOf(to, player.userID).Add(back);
                return true;
            }
            return false;
        }

        private BaseEntity Alive(ulong id)
        {
            ulong next;
            while (_reborn.TryGetValue(id, out next)) id = next;
            var e = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity;
            return e != null && !e.IsDestroyed ? e : null;
        }

        private BaseEntity PutBack(BasePlayer player, Snap snap)
        {
            // looked at before it exists, or it would find itself
            var prefab = GameManager.server.FindPrefab(snap.Prefab)?.GetComponent<BaseEntity>();
            if (prefab == null || (prefab is BuildingBlock ? SlotTaken(snap.Pos + snap.Rot * prefab.bounds.center, new List<Vector3>()) : DeployableAt(prefab.prefabID, snap.Pos))) return null;
            var e = GameManager.server.CreateEntity(snap.Prefab, snap.Pos, snap.Rot, true);
            if (e == null) return null;
            var block = e as BuildingBlock;
            e.OwnerID = snap.Owner;
            if (block == null) e.skinID = snap.Skin;
            e.Spawn();
            _reborn[snap.Old] = e.net.ID.Value;
            var decay = e as DecayEntity;
            if (decay != null) decay.AttachToBuilding((DecayEntity)null);
            if (block != null)
            {
                if (block.buildingID == 0) block.AttachToBuilding(BuildingManager.server.NewBuildingID());
                ChangeGrade(block, (BuildingGrade.Enum)snap.Grade, snap.Skin, snap.Colour > 0 ? (uint?)snap.Colour : null);
                block.SetHealthToMax();
                block.SendNetworkUpdate();
            }
            var tc = e as BuildingPrivlidge;
            if (tc != null) { tc.authorizedPlayers.Add(player.userID); tc.SendNetworkUpdate(); }
            if (snap.Locked) AutoLockDoor(player, e);
            AutoPower(player, e);
            return e;
        }

        // ---------- F with the building plan: next material; plan and hammer always there ----------

        private object OnServerCommand(ConsoleSystem.Arg arg)
        {
            if (arg?.cmd == null || !arg.cmd.FullName.StartsWith("inventory.lighttoggle")) return null;
            var player = arg.Player();
            if (player == null || player.IsDead() || !HasBuffs(player) || player.GetActiveItem()?.info.shortname != "building.planner" || !StateOf(player).RotateKey) return null;
            NextGrade(StateOf(player));
            SaveBuildStates();
            var chosen = ChosenGrade(StateOf(player));
            UiKit.Toast(player, "Building with " + (chosen == null ? "twig" : GradeName(_skins[chosen.Grade][0]).ToLowerInvariant()), "hammer", UiKit.Build);
            return true;
        }

        private void NextGrade(BuildState s)
        {
            if (_grades.Count == 0) LoadGradeOptions();
            int i = s.BgradeOn && s.GradeType >= 0 ? _grades.IndexOf((BuildingGrade.Enum)s.GradeType) + 1 : 0;
            s.BgradeOn = i < _grades.Count;
            if (!s.BgradeOn) return;
            s.SwitchTo((int)_grades[i]);
        }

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

        // ---------- the pages Auto, Power and Plot of the building tools ----------

        private static readonly string[][] ToolTabs = { new[] { "build", "Build" }, new[] { "auto", "Auto" }, new[] { "power", "Power" }, new[] { "plot", "Plot" } };
        private readonly Dictionary<ulong, Dictionary<string, string>> _tabs = new Dictionary<ulong, Dictionary<string, string>>();      // which tab of which card is open

        private static readonly Dictionary<string, string[][]> CardTabs = new Dictionary<string, string[][]>
        {
            { "page", ToolTabs },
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

        private static string Picked(BuildState s, string kind)
        {
            switch (kind)
            {
                case "Doorway": return s.Door;
                case "WallFrame": return s.DoubleDoor;
                case "FloorFrame": return s.Hatch;
                case "FloorFrameTriangle": return s.TriangleHatch;
                case "Window": return s.Window;
                default: return s.Embrasure;
            }
        }

        // the same item again = none
        private void Pick(BuildState s, string kind, string item)
        {
            List<string> known;
            if (!_fits.TryGetValue(kind, out known) || !known.Contains(item)) return;
            if (Picked(s, kind) == item) item = "";
            switch (kind)
            {
                case "Doorway": s.Door = item; break;
                case "WallFrame": s.DoubleDoor = item; break;
                case "FloorFrame": s.Hatch = item; break;
                case "FloorFrameTriangle": s.TriangleHatch = item; break;
                case "Window": s.Window = item; break;
                case "Shutters": s.Embrasure = item; break;
            }
        }

        private static void Grid(UiKit.Ui ui, string card, float y, float w, int columns, List<string> items, System.Func<string, bool> on, string command)
        {
            const float gap = 8f;
            float cell = (w - 28f - (columns - 1) * gap) / columns;
            for (int i = 0; i < items.Count; i++)
            {
                float x = 14f + i % columns * (cell + gap), top = y + i / columns * (cell + gap);
                bool active = on(items[i]);
                string tile = ui.Tap(card, x, top, cell, cell, command + " " + items[i], active ? UiKit.Alpha(UiKit.Build, 0.55f) : ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 12);
                ui.Item(tile, items[i], cell * 0.12f, cell * 0.12f, cell * 0.76f);
                if (active) ui.Outline(tile, 0, 0, cell, cell, UiKit.Build, 12, 2);
            }
        }

        private static void Row(UiKit.Ui ui, string card, float y, float w, string text, bool on, string command)
        {
            ui.Text(card, 18, y, w - 90f, 26, text, 14, ui.T.Text);
            ui.Toggle(card, w - 62f, y, on, command);
        }

        private string ToolCard(UiKit.Ui ui, ulong id, float x, float w, string key, string title, bool? on)
        {
            string card = ui.Card(ui.Root, x, 76, w, 438);
            ui.Text(card, 18, 13, w - 90f, 28, title, 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            if (on != null) ui.Toggle(card, w - 62f, 14, on.Value, "menu.set " + key);
            ui.Segments(card, 14, 52, w - 28f, 30, CardTabs[key], TabOf(id, key), "menu.card " + key, 12);
            return card;
        }

        private void DrawAutoPage(UiKit.Ui ui, ulong id, BuildState s)
        {
            const float w = 304;
            string kind = TabOf(id, "door"), doors = ToolCard(ui, id, 28, w, "door", "Auto doors", s.AutoDoor);
            Grid(ui, doors, 94, w, 4, _fits[kind], x => Picked(s, kind) == x, "menu.pick " + kind);
            ui.Secondary(doors, 14, 264, 134, 34, "Open doors", "menu.doors open", "lock-open", 12);
            ui.Secondary(doors, 156, 264, 134, 34, "Close doors", "menu.doors close", "lock", 12);
            Row(ui, doors, 314, w, "Code lock", s.AutoLock, "menu.set autolock");
            Row(ui, doors, 350, w, "Placed open", s.DoorsOpen, "menu.set dooropen");
            ui.Text(doors, 18, 388, w - 36, 34, s.LockCode.Length > 0 ? "Your code is " + s.LockCode + ". You and your team need not type it." : "Your code is made with the first lock.", 12, ui.T.Muted);

            string frame = TabOf(id, "hatch"), hatch = ToolCard(ui, id, 348, w, "hatch", "Auto hatch", s.AutoHatch);
            Grid(ui, hatch, 94, w, 4, _fits[frame], x => Picked(s, frame) == x, "menu.pick " + frame);
            Row(ui, hatch, 314, w, "Code lock", s.HatchLock, "menu.set hatchlock");
            ui.Text(hatch, 18, 388, w - 36, 34, "Goes into every floor frame you place.", 12, ui.T.Muted);

            string hole = TabOf(id, "window"), window = ToolCard(ui, id, 668, w, "window", "Auto window", s.AutoWindow);
            Grid(ui, window, 94, w, 4, _fits[hole], x => Picked(s, hole) == x, "menu.pick " + hole);
            ui.Text(window, 18, 388, w - 36, 34, "Window and embrasure can be used together. Tap a picked one again to leave it out.", 12, ui.T.Muted);
        }

        private void DrawPowerPage(UiKit.Ui ui, ulong id, BuildState s)
        {
            const float w = 464;
            string tab = TabOf(id, "power"), power = ToolCard(ui, id, 28, w, "power", "Electricity", null);
            Grid(ui, power, 94, w, 7, PowerItems[tab].Where(x => ItemManager.FindItemDefinition(x) != null).ToList(), x => s.AutoPower || s.PowerTypes.Contains(x), "menu.powertype");
            ui.Text(power, 18, 336, w - 36, 34, "Blue ones run without wires, also the ones that already stand here.", 12, ui.T.Muted);
            Row(ui, power, 388, w, "Power all, furnaces burn too", s.AutoPower, "menu.set power");

            string kind = TabOf(id, "gun"), gun = ToolCard(ui, id, 508, w, "gun", "Turret autofill", s.TurretFill);
            Grid(ui, gun, 94, w, 7, _guns[kind], x => s.TurretGun == x, "menu.gun");
            ui.Text(gun, 18, 336, w - 36, 34, "New turrets get this weapon and its ammo.", 12, ui.T.Muted);
            ui.Primary(gun, 14, 384, w - 28, 38, "Fill all turrets", "menu.fillturrets", UiKit.Build, "crosshair");
        }

        private void DrawPlotPage(UiKit.Ui ui, BasePlayer player, BuildState s)
        {
            const float w = 464;
            var prefs = UiKit.PrefsOf(player);
            string card = ui.Card(ui.Root, 28, 76, w, 438);
            ui.Text(card, 18, 13, 300, 28, "Personal", 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            Row(ui, card, 56, w, "Noclip (X)", player.IsFlying, "menu.set noclip");
            Row(ui, card, 96, w, "God mode", _godPlayers.Contains(player.userID), "menu.set god");
            Row(ui, card, 136, w, "Build cost overlay", !prefs.NoCost, "menu.set cost");
            Row(ui, card, 176, w, "Disable overlay (hides everything from the server)", prefs.NoOverlay, "menu.set overlay");
            Row(ui, card, 216, w, "F with the building plan: next material", s.RotateKey, "menu.set rotate");
            Row(ui, card, 256, w, "Always carry building plan and hammer", s.KeepTools, "menu.set tools");
            int undo = StepsOf(_undo, player.userID).Count, redo = StepsOf(_redo, player.userID).Count;
            ui.Secondary(card, 14, 336, 214, 38, "Undo" + (undo > 0 ? " (" + undo + ")" : ""), undo > 0 ? "menu.undo" : null, "rotate-ccw");
            ui.Secondary(card, 236, 336, 214, 38, "Redo" + (redo > 0 ? " (" + redo + ")" : ""), redo > 0 ? "menu.redo" : null, "rotate-cw");
            ui.Danger(card, 14, 384, 436, 38, "Clear inventory", "menu.clearinventory", "trash-2");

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
            ShowMenu(player);
        }

        [ConsoleCommand("menu.pick")]
        private void ConMenuPick(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            Pick(StateOf(player), arg.GetString(0), arg.GetString(1));
            ShowMenu(player);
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
                case "door": s.AutoDoor = !s.AutoDoor; break;
                case "dooropen": s.DoorsOpen = !s.DoorsOpen; break;
                case "autolock": s.AutoLock = !s.AutoLock; break;
                case "hatch": s.AutoHatch = !s.AutoHatch; break;
                case "hatchlock": s.HatchLock = !s.HatchLock; break;
                case "window": s.AutoWindow = !s.AutoWindow; break;
                case "power":
                    s.AutoPower = !s.AutoPower;
                    s.PowerTypes.Clear();
                    ApplyPower(player, s);
                    break;
                case "gun": s.TurretFill = !s.TurretFill; break;
                case "rotate": s.RotateKey = !s.RotateKey; break;
                case "tools": s.KeepTools = !s.KeepTools; KeepTools(player); break;
                case "god": if (!_godPlayers.Add(player.userID)) _godPlayers.Remove(player.userID); break;
                case "noclip":
                    player.SendConsoleCommand("noclip");
                    timer.Once(0.4f, () => { if (player != null && UiKit.PageOf(player) == ToolsPage) ShowMenu(player); });     // the client has to tell the server first
                    return;
                case "cost": prefs.NoCost = !prefs.NoCost; UiKit.SavePrefs(); PlotTools?.Call("RefreshPanel", player); break;
                case "overlay": prefs.NoOverlay = !prefs.NoOverlay; UiKit.SavePrefs(); PlotTools?.Call("RefreshPanel", player); Lobby?.Call("RefreshHud", player); break;
                default: return;
            }
            ShowMenu(player);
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
            ShowMenu(player);
        }

        [ConsoleCommand("menu.gun")]
        private void ConMenuGun(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null || !_guns.Values.Any(x => x.Contains(arg.GetString(0)))) return;
            StateOf(player).TurretGun = arg.GetString(0);
            ShowMenu(player);
        }

        [ConsoleCommand("menu.fillturrets")]
        private void ConMenuFillTurrets(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            var turrets = Nearby<AutoTurret>(player).Where(t => !(t is NPCAutoTurret)).ToList();
            foreach (var t in turrets) Arm(t, StateOf(player).TurretGun, true);
            UiKit.Toast(player, turrets.Count == 0 ? "No turret here." : turrets.Count + (turrets.Count == 1 ? " turret" : " turrets") + " filled.", "crosshair", UiKit.Build);
        }

        [ConsoleCommand("menu.doors")]
        private void ConMenuDoors(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            bool open = arg.GetString(0) == "open";
            int n = 0;
            foreach (var door in Nearby<Door>(player)) if (door.IsOpen() != open) { door.SetOpen(open, true); n++; }
            UiKit.Toast(player, n + (n == 1 ? " door " : " doors ") + (open ? "opened." : "closed."), open ? "lock-open" : "lock", UiKit.Build);
        }

        [ConsoleCommand("menu.undo")]
        private void ConMenuUndo(ConsoleSystem.Arg arg) => UndoRedo(MenuPlayer(arg), _undo, _redo, "Undone.", "Nothing to undo.");

        [ConsoleCommand("menu.redo")]
        private void ConMenuRedo(ConsoleSystem.Arg arg) => UndoRedo(MenuPlayer(arg), _redo, _undo, "Done again.", "Nothing to redo.");

        [ChatCommand("undo")]
        private void CmdUndo(BasePlayer player, string command, string[] args) { if (IsBuffAllowed(player)) UndoRedo(player, _undo, _redo, "Undone.", "Nothing to undo."); }

        [ChatCommand("redo")]
        private void CmdRedo(BasePlayer player, string command, string[] args) { if (IsBuffAllowed(player)) UndoRedo(player, _redo, _undo, "Done again.", "Nothing to redo."); }

        private void UndoRedo(BasePlayer player, Dictionary<ulong, List<Step>> from, Dictionary<ulong, List<Step>> to, string done, string none)
        {
            if (player == null) return;
            UiKit.Toast(player, Flip(player, from, to) ? done : none, "rotate-ccw", UiKit.Build);
            if (UiKit.PageOf(player) == ToolsPage) ShowMenu(player);
        }

        [ConsoleCommand("menu.clearinventory")]
        private void ConMenuClearInventory(ConsoleSystem.Arg arg)
        {
            var player = MenuPlayer(arg);
            if (player == null) return;
            player.inventory.Strip();
            UpdateStock(player);
            GiveTools(player);
            UiKit.Toast(player, "Inventory cleared.", "trash-2", UiKit.Build);
        }

        // RCON self-check in the sky: every door, hatch and window part goes into its frame, then undo and redo; with a saved
        // base the places are compared with the ones the game itself chose there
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
                var frames = new Dictionary<string, string> { { "Doorway", "wall.doorway" }, { "WallFrame", "wall.frame" }, { "FloorFrame", "floor.frame" }, { "FloorFrameTriangle", "floor.triangle.frame" }, { "Window", "wall.window" }, { "Shutters", "wall.window" } };
                int n = 0;
                foreach (var pair in frames)
                {
                    if (_fits[pair.Key].Count == 0) problems.Add("no items for " + pair.Key);
                    foreach (var item in _fits[pair.Key])
                    {
                        var block = GameManager.server.CreateEntity("assets/prefabs/building core/" + pair.Value + "/" + pair.Value + ".prefab", new Vector3(n++ * 8f, 400f, 0f), Quaternion.Euler(0f, 37f, 0f), true) as BuildingBlock;
                        block.grounded = true; block.enableSaving = false; block.OwnerID = 9300;
                        block.Spawn();
                        block.AttachToBuilding(BuildingManager.server.NewBuildingID());
                        made.Add(block);
                        var e = FitInto(block, item, 9300) as StabilityEntity;
                        if (e == null) { problems.Add(item + " does not go into " + pair.Value); continue; }
                        e.EnableSaving(false);
                        made.Add(e);
                        e.RefreshEntityLinks(); e.InitializeSupports();
                        StabilityEntity by;
                        if (e.SupportValue(out by) <= 0f) problems.Add(item + " is not held by the " + pair.Value);
                        if (e.buildingID != block.buildingID) problems.Add(item + " belongs to another building");
                    }
                }
                foreach (var tab in _guns) if (tab.Value.Count == 0) problems.Add("no turret guns under " + tab.Key);

                // a step with a block and its door: away, back, away again
                var doorway = made.OfType<BuildingBlock>().First(b => b.ShortPrefabName == "wall.doorway");
                var step = NewStep(bot);
                foreach (var e in WithFilling(doorway)) step.Live.Add(e.net.ID.Value);
                int parts = step.Live.Count;
                if (parts != 2) problems.Add("the doorway step has " + parts + " parts, not 2");
                if (!Flip(bot, _undo, _redo) || !doorway.IsDestroyed) problems.Add("undo left the doorway");
                if (!Flip(bot, _redo, _undo)) problems.Add("redo did nothing");
                var again = StepsOf(_undo, 9300).Last().Live.Select(Alive).ToList();
                made.AddRange(again.Where(e => e != null));
                if (again.Count != parts || again.Any(e => e == null)) problems.Add("redo brought " + again.Count(e => e != null) + " of " + parts + " parts back: " + string.Join(" ", again.Select(e => e == null ? "gone" : e.ShortPrefabName)) + ", before " + doorway.ShortPrefabName + " grade " + doorway.grade);
                if (!Flip(bot, _undo, _redo) || again.Any(e => e != null && !e.IsDestroyed)) problems.Add("the second undo left something");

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
                    Arm(turret, gun, true);
                    if (turret.GetAttachedWeapon() == null || turret.inventory.GetSlot(0)?.info.shortname != gun) problems.Add("turret does not take " + gun);
                    else if (turret.inventory.itemList.Count < 2) problems.Add("no ammo for " + gun);
                }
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
                string tour = "";
                for (int i = 0; i <= _grades.Count; i++) { NextGrade(state); tour += " " + (state.BgradeOn ? ((BuildingGrade.Enum)state.GradeType).ToString() : "off"); }
                if (!tour.EndsWith("off") || tour.Split(' ').Distinct().Count() != _grades.Count + 2) problems.Add("F goes" + tour);
                state.SwitchTo((int)BuildingGrade.Enum.Metal);
                state.BgradeOn = true;
                state.SkinId = 10221;
                state.SwitchTo((int)BuildingGrade.Enum.Wood);
                if (state.SkinId != 0) problems.Add("wood takes over the skin of metal");
                for (int i = 0; i < 2; i++) NextGrade(state);
                if (state.GradeType != (int)BuildingGrade.Enum.Metal || state.SkinId != 10221) problems.Add("metal has forgotten its skin");
                foreach (var builder in BasePlayer.activePlayerList) if (Lobby?.Call("BuildPlot", builder) != null && !HasBuffs(builder)) problems.Add("a builder has lost the building rights");
                Puts("autofit: " + string.Join(", ", _fits.Select(p => p.Key + " " + p.Value.Count)) + "; guns " + string.Join(", ", _guns.Select(p => p.Key + " " + p.Value.Count)) + "; electrics " + _ioName.Count + "; F:" + tour);
            }
            catch (System.Exception e) { problems.Add("stopped: " + e); }
            finally
            {
                foreach (var e in made) if (e != null && !e.IsDestroyed) e.Kill();
                _lobbyBuffs.Remove(9300); _undo.Remove(9300); _redo.Remove(9300); _build.Remove(9300);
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

            int merged = MergeOwnBlocks(player, anchor);
            if (merged > 0) SendReply(player, merged + " detached pieces joined to your building.");

            var building = anchor.GetBuilding();
            var foundations = new List<BuildingBlock>();
            if (pick != null) foundations.AddRange(pick);
            else if (building != null) foreach (var block in building.buildingBlocks) if (IsFoundation(block)) foundations.Add(block);
            if (foundations.Count == 0) foundations.Add(anchor);
            var centers = new List<Vector3>(foundations.Count);
            var corners = new List<List<Vector3>>(foundations.Count);
            foreach (var f in foundations)
            {
                centers.Add(FoundationCenter(f));
                corners.Add(FoundationCorners(f));
            }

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

            // nearest candidate the base is actually symmetric around wins; this snaps small standing offsets
            foreach (var candidate in candidates)
            {
                var orders = ValidOrders(candidate, foundations, centers, corners);
                if (orders.Count == 0) continue;
                state.HasCenter = true;
                state.Enabled = true;
                // a base symmetric around a point has its foundation centroid exactly there; the socket candidate
                // may be off by up to the tolerance, which would shift every copy and leave roofs hanging
                Vector3 sum = Vector3.zero;
                foreach (var c in centers) sum += c;
                Vector3 exact = sum / centers.Count;
                Vector3 chosen = Dist2D(exact, candidate) < SymmetryTolerance ? exact : candidate;
                state.Center = new Vector3(chosen.x, anchor.transform.position.y, chosen.z);
                state.Orders = orders;
                state.Order = orders.Count - 1;
                break;
            }

            if (!state.HasCenter)
            {
                SendReply(player, pick != null ? "The selected foundations are not symmetric. Press Set symmetry and pick again."
                    : "The base is not symmetric around this point. Stand closer to the center.");
                return;
            }
            var names = new List<string>();
            foreach (var n in state.Orders) names.Add(n + "x");
            state.CenterInfo = string.Format("Center {0:0.0} / {1:0.0}\n{2} foundations, possible: {3}", state.Center.x, state.Center.z, foundations.Count, string.Join(", ", names.ToArray()));
            player.SendConsoleCommand("ddraw.sphere", 15f, Color.green, state.Center + Vector3.up * 0.3f, 0.35f);
            SendReply(player, "Center set. Symmetry: " + string.Join(", ", names.ToArray()));
        }

        private const float MergeRadius = 40f;

        // Copies made before v1.9 ended up as separate buildings, which blocks placing next to them
        // ("too close to foundation") and leaves them outside the TC. Re-attach the player's own pieces around the anchor.
        private static int MergeOwnBlocks(BasePlayer player, DecayEntity anchor)
        {
            ulong owner = player.userID;
            var nearby = new List<DecayEntity>();
            Vis.Entities(anchor.transform.position, MergeRadius, nearby, LayerMask.GetMask("Construction", "Deployed"));
            int merged = 0;
            foreach (var entity in nearby)
            {
                if (entity == null || entity.IsDestroyed || entity == anchor || entity.OwnerID != owner) continue;
                if (entity.buildingID == anchor.buildingID) continue;
                entity.AttachToBuilding(anchor);
                merged++;
            }
            return merged;
        }

        [ChatCommand("merge")]
        private void CmdMerge(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            var nearby = new List<BuildingBlock>();
            Vis.Entities(player.transform.position, CenterSearchRadius, nearby, LayerMask.GetMask("Construction"));
            BuildingBlock anchor = null;
            foreach (var block in nearby)
                if (IsFoundation(block) && (anchor == null || Dist2D(block.transform.position, player.transform.position) < Dist2D(anchor.transform.position, player.transform.position)))
                    anchor = block;
            if (anchor == null)
            {
                SendReply(player, "Stand on a foundation of your base.");
                return;
            }
            SendReply(player, MergeOwnBlocks(player, anchor) + " pieces joined to your building (" + MergeRadius + " m radius).");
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

        // n-fold symmetry holds when rotating every foundation by 360/n lands exactly on a foundation of the
        // same kind, corners included: a lone triangle turned by 60° keeps its centre but not its corners, so it only allows 3x
        private static List<int> ValidOrders(Vector3 center, List<BuildingBlock> foundations, List<Vector3> centers, List<List<Vector3>> corners)
        {
            var result = new List<int>();
            foreach (int n in SymmetryOrders)
            {
                var rotation = Quaternion.Euler(0f, 360f / n, 0f);
                bool symmetric = true;
                for (int i = 0; i < foundations.Count && symmetric; i++)
                {
                    Vector3 rotated = center + rotation * (centers[i] - center);
                    bool match = false;
                    for (int j = 0; j < foundations.Count && !match; j++)
                        match = foundations[j].prefabID == foundations[i].prefabID
                                && Dist2D(centers[j], rotated) < SymmetryTolerance
                                && Mathf.Abs(centers[j].y - centers[i].y) < 1f
                                && CornersMatch(corners[i], corners[j], center, rotation);
                    symmetric = match;
                }
                if (symmetric) result.Add(n);
            }
            return result;
        }

        private static bool CornersMatch(List<Vector3> source, List<Vector3> target, Vector3 center, Quaternion rotation)
        {
            foreach (var corner in source)
            {
                Vector3 rotated = center + rotation * (corner - center);
                bool hit = false;
                foreach (var t in target) if (Dist2D(rotated, t) < SymmetryTolerance) { hit = true; break; }
                if (!hit) return false;
            }
            return true;
        }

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
            if (built.net != null && built.GetParentEntity() == null) (step = NewStep(player)).Live.Add(built.net.ID.Value);       // a part of a boat moves away, that is never undone
            var block = built as BuildingBlock;
            if (block == null)
            {
                NextTick(() => AutoPower(player, built));
                if (state.ActiveOrder > 1) NextTick(() => CopyDeployable(player, built, state.Center, state.ActiveOrder, step));
                return;
            }
            ulong ownerId = player.userID;
            var chosen = ChosenGrade(state);
            int order = state.ActiveOrder;
            Vector3 center = state.Center;
            if (chosen == null && order == 0 && !FillsFrames(state)) return;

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
                AutoFit(player, block, state, step);
                for (int k = 1; k < order; k++)
                {
                    var copy = SpawnCopy(block, center, 360f * k / order, ownerId, colour, reserved);
                    if (copy == null) continue;
                    step?.Live.Add(copy.net.ID.Value);
                    AutoFit(player, copy, state, step);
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

        private static BuildingBlock SpawnCopy(BuildingBlock source, Vector3 center, float angle, ulong ownerId, uint colour, List<Vector3> reserved)
        {
            var rotation = Quaternion.Euler(0f, angle, 0f);
            Vector3 position = center + rotation * (source.transform.position - center);
            position.y = source.transform.position.y;
            Vector3 copyCenter = center + rotation * (WorldCenter(source) - center);
            copyCenter.y = WorldCenter(source).y;
            if (SlotTaken(copyCenter, reserved)) return null;

            var copy = GameManager.server.CreateEntity(source.PrefabName, position, rotation * source.transform.rotation, true) as BuildingBlock;
            if (copy == null) return null;
            copy.OwnerID = ownerId;
            copy.Spawn();
            // only works once spawned (it checks isServer); joins the source's building so the same TC covers it
            copy.AttachToBuilding(source);
            ChangeGrade(copy, source.grade, source.skinID, colour);
            copy.SetHealthToMax();
            copy.SendNetworkUpdate();
            reserved.Add(copyCenter);
            return copy;
        }

        // deployables (doors, boxes, furnaces, ...) rotated around the symmetry centre like blocks;
        // parented ones (on vehicles etc.) and tool cupboards (one per building) are left alone
        private void CopyDeployable(BasePlayer player, BaseEntity source, Vector3 center, int order, Step step)
        {
            if (source == null || source.IsDestroyed || source.GetParentEntity() != null || source is BuildingPrivlidge) return;
            var state = StateOf(player);
            for (int k = 1; k < order; k++)
            {
                var rotation = Quaternion.Euler(0f, 360f * k / order, 0f);
                Vector3 position = center + rotation * (source.transform.position - center);
                position.y = source.transform.position.y;
                if (DeployableAt(source.prefabID, position)) continue;
                var copy = GameManager.server.CreateEntity(source.PrefabName, position, rotation * source.transform.rotation, true);
                if (copy == null) continue;
                copy.OwnerID = player.userID;
                copy.skinID = source.skinID;
                copy.Spawn();
                var decay = copy as DecayEntity;
                if (decay != null) decay.AttachToBuilding(null);
                if (WantsLock(state, copy)) AutoLockDoor(player, copy);
                AutoPower(player, copy);
                step?.Live.Add(copy.net.ID.Value);
            }
        }

        private static bool DeployableAt(uint prefabID, Vector3 position)
        {
            var found = new List<BaseEntity>();
            Vis.Entities(position, 0.3f, found);
            foreach (var e in found)
                if (e != null && !e.IsDestroyed && e.prefabID == prefabID && Vector3.Distance(e.transform.position, position) < 0.3f) return true;
            return false;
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