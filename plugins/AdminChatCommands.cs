using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using Oxide.Core;
using Oxide.Game.Rust.Cui;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Admin Chat Commands", "Alex", "1.18.1")]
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
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(AccessTools.PropertyGetter(typeof(BasePlayer), "currentCraftLevel"),
                postfix: new HarmonyMethod(typeof(AdminChatCommands), nameof(CraftLevelPostfix)));

            // Steam rejects tickets with NetworkIdentityFailure when a friend joins over the
            // Tailscale IP instead of the public IP. Accept that one error for Tailscale peers only.
            _harmony.Patch(AccessTools.Method(typeof(Auth_Steam), "ValidateConnecting"),
                prefix: new HarmonyMethod(typeof(AdminChatCommands), nameof(SteamAuthPrefix)));
        }

        private static readonly System.Reflection.FieldInfo AuthWaitingList = AccessTools.Field(typeof(Auth_Steam), "waitingList");

        private static void SteamAuthPrefix(ulong steamid, ref AuthResponse response)
        {
            if (response != AuthResponse.NetworkIdentityFailure) return;
            var waiting = AuthWaitingList?.GetValue(null) as List<Network.Connection>;
            var connection = waiting?.Find(c => c.userid == steamid);
            if (connection == null || !IsTailscaleAddress(connection.ipaddress)) return;
            Debug.LogWarning($"[AdminChatCommands] Steam NetworkIdentityFailure for {steamid} from Tailscale {connection.ipaddress} - accepted");
            response = AuthResponse.OK;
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
            foreach (var player in BasePlayer.activePlayerList) CuiHelper.DestroyUi(player, MenuUi);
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
            foreach (var player in BasePlayer.activePlayerList) ApplyMode(player);
            timer.Every(KeepMarkInterval, KeepMarkTick);
            // turrets and SAM sites placed with auto power before a reload keep it
            foreach (var e in BaseNetworkable.serverEntities.OfType<IOEntity>().Where(x => x is AutoTurret || x is SamSite).ToList())
            {
                BuildState s;
                if (e.OwnerID != 0 && _build.TryGetValue(e.OwnerID, out s) && s.AutoPower) _powered.Add(e.net.ID.Value);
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
            _menuOpen.Remove(id);
            _rambo.Remove(id);
        }

        // Admins get creative mode unless they switched it off (the Lobby plugin turns it on for build rooms);
        // admins in creative also get all blueprints.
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
            if (creative && player.IsAdmin) player.blueprints.UnlockAll();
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
            SendReply(player, "Nur für Admins.");
            return false;
        }

        private bool IsBuffAllowed(BasePlayer player)
        {
            bool forced;
            if (player != null && _lobbyBuffs.TryGetValue(player.userID, out forced))
            {
                if (forced) return true;
                SendReply(player, "Hier nicht: Buffs gibt es nur in Bau-Räumen der Lobby.");
                return false;
            }
            if (!IsAllowed(player)) return false;
            if (HasBuffs(player)) return true;
            SendReply(player, "Du spielst legit. Mit /creative schaltest du die Admin-Buffs wieder an.");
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
            var names = new List<string>();
            var pick = new List<string[]>();
            foreach (var t in HelpTopics)
            {
                names.Add(t[0]);
                if (t[0].StartsWith(topic)) pick.Add(t);
            }
            if (pick.Count == 0)
            {
                SendReply(player, "Kein Thema '" + topic + "'. Themen: " + string.Join(", ", names.ToArray()));
                return;
            }
            if (topic == "")
            {
                string mode = HasBuffs(player) ? "<color=#7ed957>Creative AN</color>" : "<color=#ff6b6b>Legit</color>";
                SendReply(player, "<size=16><color=#ffb400>Admin-Befehle</color></size>   Modus: " + mode + "\n" +
                    "<color=#9a9a9a>Nur ein Thema: /help " + string.Join(" | ", names.ToArray()) + "</color>");
            }
            // one message per topic: one long chat message gets cut off by the client
            foreach (var t in pick) SendReply(player, HelpText(t));
            if (topic == "") SendReply(player, "<size=11><color=#9a9a9a>Im Creative automatisch: Insta-Craft, gratis Craften und Bauen, keine Workbench, unendlich Munition</color></size>");
        }

        // topic name, title, then command/text pairs
        private static readonly string[][] HelpTopics =
        {
            new[] { "spieler", "Spieler",
                "/creative", "Admin-Buffs an/aus (legit spielen)",
                "/noclip", "fliegen an/aus",
                "/god", "God Mode an/aus",
                "/heal", "Leben, Essen, Wasser voll",
                "/speed 0.1-10", "Fahrzeug-Tempo, 1 = normal",
                "/rambo [real|hv|pyro|off]", "jeder Schuss eine Rakete, Sprengstoff ohne Ende",
                "/unlockall", "alle Blueprints freischalten",
                "Map-Marker", "Teleport dorthin" },
            new[] { "bauen", "Bauen",
                "/menu", "Bau-Menü (oder Mausrad-Klick mit Hammer/Bauplan)",
                "Hammer + R", "Bauteil vor dir entfernen",
                "/farbe", "Container-Teile in einer Farbe",
                "/merge", "eigene Bauteile (40 m) zu einem Gebäude verbinden",
                "/clear [Radius]", "alles im Umkreis löschen (Standard 80 Foundations)",
                "/clear Art [Radius]", "nur walls, floors, foundations, doors oder deployables",
                "/clear except", "Foundations wählen, die bleiben, dann /clear confirm" },
            new[] { "base", "Basen speichern und laden (Base Manager)",
                "/base", "Menü: Basen, Phasen, Kosten, Raid-Rechner",
                "/base start Name", "mitschreiben: bauen, upgraden, abreißen",
                "/base save [Name]", "laufende Phase speichern, nächste startet",
                "/base save finish", "letzte Phase speichern, Base fertig",
                "/base area", "Bereich mit dem Hammer wählen, als Phase speichern",
                "/base load Name [Phase]", "Werkzeug mit Vorschau, Linksklick baut",
                "/base next | prev | complete", "beim Bauen: Phase vor, zurück, alles",
                "/base speed | fake | real", "Teile pro Sekunde, Farb-Modus, echte Materialien",
                "/base delete Name | list", "löschen, alle zeigen (max. 10)",
                "/base snap | lock | tol", "mit Werkzeug: besten Platz, Vorschau festhalten, Toleranz",
                "/base stop | desc Text", "nicht mehr mitschreiben, Beschreibung setzen",
                "Mausrad-Klick", "mit Werkzeug: Modus, drehen, schieben, Snap" },
            new[] { "natur", "Natur (Lorax)",
                "/lorax Was [1-500]", "nodes, trees, farm, animals oder all schneller",
                "/lorax off | status | list", "normal, Werte, Spawn-Gruppen" },
            new[] { "server", "Server",
                "/time hh:mm", "Uhrzeit setzen",
                "/save", "sofort speichern",
                "/giveadmin Name", "Admin vergeben (Name, Link oder ID)",
                "/adminlist", "alle Admins" },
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
            SendReply(player, nowLegit
                ? "Legit-Modus: Creative und Admin-Buffs AUS. Noclip ggf. mit /noclip vorher ausschalten."
                : "Creative-Modus: Admin-Buffs AN.");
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
            SendReply(player, on ? "God Mode AN" : "God Mode AUS");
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
            SendReply(player, "Geheilt.");
        }

        [ChatCommand("unlockall")]
        private void CmdUnlockAll(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            player.blueprints.UnlockAll();
            SendReply(player, "Alle Blueprints freigeschaltet.");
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
                SendReply(player, "Benutzung: /time [0:00 bis 24:00], z. B. /time 10:00");
                return;
            }
            float time = (hours % 24) + minutes / 60f;
            ConsoleSystem.Run(ConsoleSystem.Option.Server.Quiet(), "env.time", time.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SendReply(player, string.Format("Uhrzeit auf {0:00}:{1:00} gesetzt.", hours, minutes));
        }

        [ChatCommand("save")]
        private void CmdSave(BasePlayer player, string command, string[] args)
        {
            if (!IsAllowed(player)) return;
            ConsoleSystem.Run(ConsoleSystem.Option.Server, "server.save");
            SendReply(player, "Server gespeichert.");
            Puts(string.Format("{0} saved the server", player.displayName));
        }

        private const float FoundationSize = 3f;
        private const int DefaultClearRadius = 80;    // in foundations
        private const int MaxClearRadius = 300;

        private const float KeepMarkInterval = 2f;

        // /clear except: foundations picked with the hammer survive the next /clear confirm, with everything on them
        private readonly Dictionary<ulong, HashSet<BuildingBlock>> _keep = new Dictionary<ulong, HashSet<BuildingBlock>>();

        // removes every building around you: building blocks plus everything attached to a building (doors, TCs, boxes ...)
        [ChatCommand("clear")]
        private void CmdClear(BasePlayer player, string command, string[] args)
        {
            if (!IsBuffAllowed(player)) return;
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (sub == "except")
            {
                _keep[player.userID] = new HashSet<BuildingBlock>();
                SendReply(player, "Schlag mit dem Hammer auf die Foundations, die bleiben sollen (nochmal = abwählen). " +
                    "Dann /clear confirm [Radius] löscht alles andere, /clear cancel bricht ab.");
                return;
            }
            if (sub == "cancel")
            {
                SendReply(player, _keep.Remove(player.userID) ? "Auswahl verworfen." : "Keine Auswahl aktiv.");
                return;
            }
            HashSet<BuildingBlock> keep = null;
            if (sub == "confirm")
            {
                if (!_keep.TryGetValue(player.userID, out keep)) { SendReply(player, "Erst /clear except und Foundations mit dem Hammer wählen."); return; }
                keep.RemoveWhere(b => b == null || b.IsDestroyed);
                if (keep.Count == 0) { SendReply(player, "Keine Foundation gewählt. Schlag mit dem Hammer drauf oder /clear cancel."); return; }
                args = args.Length > 1 ? new[] { args[1] } : new string[0];
            }
            // optional kind first: only walls, floors, foundations, doors or deployables
            string kind = keep == null && args.Length > 0 ? ClearKind(args[0]) : null;
            if (kind != null) args = args.Length > 1 ? new[] { args[1] } : new string[0];
            int radius = DefaultClearRadius;
            if (args.Length > 1 || (args.Length == 1 && (!int.TryParse(args[0], out radius) || radius < 1 || radius > MaxClearRadius)))
            {
                SendReply(player, "Benutzung: /clear [Art] [Radius in Foundations, 1-" + MaxClearRadius + ", Standard " + DefaultClearRadius + "]\n" +
                    "Art: walls, floors, foundations, doors, deployables (ohne Art = alles)\n" +
                    "/clear except = Foundations wählen, die bleiben; /clear confirm [Radius] = alles andere löschen");
                return;
            }
            // Vis has a fixed collider buffer that a 240 m radius can overflow, so scan every entity by distance
            float range = radius * FoundationSize;
            Vector3 centre = player.transform.position;
            var doomed = new List<DecayEntity>();
            foreach (var networkable in BaseNetworkable.serverEntities)
            {
                var entity = networkable as DecayEntity;
                if (entity == null || entity.IsDestroyed || (!(entity is BuildingBlock) && entity.buildingID == 0)) continue;
                if ((entity.transform.position - centre).sqrMagnitude > range * range) continue;
                if (keep != null && OnKeptFoundation(entity, keep)) continue;
                if (kind != null && !IsClearKind(entity, kind)) continue;
                doomed.Add(entity);
            }
            if (keep != null) _keep.Remove(player.userID);
            int removed = 0;
            foreach (var entity in doomed)
            {
                if (entity == null || entity.IsDestroyed) continue;
                entity.Kill(BaseNetworkable.DestroyMode.None);
                removed++;
            }
            SendReply(player, string.Format("{0} Bauteile und Gebäude-Objekte im Umkreis von {1} Foundations ({2:0} m) entfernt.", removed, radius, radius * FoundationSize));
            Puts(string.Format("{0} cleared {1} entities in {2} m", player.displayName, removed, radius * FoundationSize));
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
                SendReply(player, (picked ? "Muster: " : "Abgewählt: ") + sym.Pick.Count + " Foundations. Fertig: /menu, MUSTER FERTIG.");
                DrawPick(player, sym.Pick, KeepMarkInterval + 0.1f);
                return true;
            }
            HashSet<BuildingBlock> keep;
            if (!_keep.TryGetValue(player.userID, out keep)) return null;
            var block = info.HitEntity as BuildingBlock;
            if (block == null || !block.ShortPrefabName.Contains("foundation")) return null;
            bool added = keep.Add(block);
            if (!added) keep.Remove(block);
            SendReply(player, (added ? "Bleibt: " : "Abgewählt: ") + keep.Count + " Foundations gewählt.");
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

        // client-side marks: a green box and a "BLEIBT" text (text keeps its colour at distance) on every kept foundation
        private static void DrawKeep(BasePlayer player, HashSet<BuildingBlock> keep, float duration)
        {
            var green = new Color(0.25f, 1f, 0.25f);
            foreach (var f in keep)
            {
                if (f == null || f.IsDestroyed) continue;
                Vector3 top = f.transform.position + Vector3.up * 0.2f;
                player.SendConsoleCommand("ddraw.box", duration, green, top, 2.6f);
                player.SendConsoleCommand("ddraw.text", duration, green, top + Vector3.up * 0.6f, "<size=16><b>BLEIBT</b></size>");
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
                player.SendConsoleCommand("ddraw.text", duration, blue, top + Vector3.up * 0.6f, "<size=16><b>MUSTER</b></size>");
            }
        }

        [ChatCommand("giveadmin")]
        private void CmdGiveAdmin(BasePlayer player, string command, string[] args)
        {
            if (!IsAllowed(player)) return;
            const string usage = "Benutzung: /giveadmin [Steam-Name aus dem Profil-Link, z. B. StumblyPenguin] oder [SteamID64]";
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

            SendReply(player, string.Format("Suche Steam-Profil '{0}'...", input));
            webrequest.Enqueue("https://steamcommunity.com/id/" + input + "/?xml=1", null, (code, body) =>
            {
                if (player == null || !player.IsConnected) return;
                var found = code == 200 && body != null
                    ? System.Text.RegularExpressions.Regex.Match(body, @"<steamID64>(\d{17})</steamID64>")
                    : System.Text.RegularExpressions.Match.Empty;
                ulong resolvedId;
                if (!found.Success || !IsSteamId64(found.Groups[1].Value, out resolvedId))
                {
                    SendReply(player, string.Format("Kein Steam-Profil mit dem Namen '{0}' gefunden.", input));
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
                SendReply(player, string.Format("{0} ist schon Admin.", targetId));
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
                SendReply(target, "Du bist jetzt Admin. Befehle: /help");
            }
            SendReply(player, string.Format("Admin vergeben: {0} ({1})", name, targetId));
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
                if (string.IsNullOrEmpty(name) || name == "unnamed") name = "unbekannt";
                sb.Append('\n').Append(name).Append(" - ").Append(user.steamid);
                if (p != null && p.IsConnected) sb.Append(" (online)");
                count++;
            }
            if (count == 0) sb.Append("\nkeine");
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
                SendReply(player, string.Format("Fahrzeug-Tempo: {0:0.##}x. Benutzung: /speed [0.1-10], /speed 1 = normal", SpeedOf(id)));
                return;
            }
            if (args.Length != 1 || !float.TryParse(args[0].Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)
                || value < MinSpeed || value > MaxSpeed)
            {
                SendReply(player, "Benutzung: /speed [0.1-10], z. B. /speed 2.5 (1 = normal)");
                return;
            }
            if (Mathf.Approximately(value, 1f)) _speed.Remove(id);
            else _speed[id] = value;
            var vehicle = player.GetMountedVehicle();
            if (vehicle != null) AttachSpeed(player, vehicle);
            SendReply(player, string.Format("Fahrzeug-Tempo {0:0.##}x{1}", value, vehicle != null ? "" : " (gilt ab dem nächsten Einsteigen)"));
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
                SendReply(player, string.Format("Teleportiert zu {0:0} / {1:0} / {2:0}", target.x, target.y, target.z));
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

        private readonly Dictionary<string, List<ItemDefinition>> _ammoByWeapon = new Dictionary<string, List<ItemDefinition>>();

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
                SendReply(player, "Rambo AUS.");
                return;
            }
            if (type == null) type = "real";
            if (args.Length > 1 || RocketPrefab(type) == null)
            {
                SendReply(player, "Benutzung: /rambo [real|hv|pyro|he|smoke|40mm|off] (ohne Wort = an/aus)");
                return;
            }
            _rambo[id] = type;
            var item = player.GetActiveItem();
            var weapon = item != null ? item.GetHeldEntity() as BaseProjectile : null;
            RefillMagazine(weapon);
            TopUpAmmo(player, weapon);
            SendReply(player, "Rambo " + type.ToUpperInvariant() + ": jeder Schuss ist eine Rakete oder Granate, unendlich Munition. Wechseln: /rambo real|hv|pyro|he|smoke|40mm, aus: /rambo off");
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
            TopUpAmmo(player, projectile);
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
            TopUpAmmo(player, weapon);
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
            TopUpAmmo(player, newItem.GetHeldEntity() as BaseProjectile);
        }

        // the hold-R ammo menu only lists ammo in the inventory, so keep one reload of every compatible type there
        private void TopUpAmmo(BasePlayer player, BaseProjectile weapon)
        {
            if (player == null || weapon == null || weapon.primaryMagazine == null) return;
            int wanted = Mathf.Max(weapon.primaryMagazine.capacity, 1);
            foreach (var ammo in CompatibleAmmo(weapon))
            {
                int missing = wanted - player.inventory.GetAmount(ammo, false);
                if (missing > 0) player.GiveItem(ItemManager.Create(ammo, missing));
            }
        }

        private List<ItemDefinition> CompatibleAmmo(BaseProjectile weapon)
        {
            List<ItemDefinition> list;
            if (_ammoByWeapon.TryGetValue(weapon.ShortPrefabName, out list)) return list;
            list = new List<ItemDefinition>();
            var types = weapon.primaryMagazine.definition.ammoTypes;
            foreach (var def in ItemManager.GetItemDefinitions())
            {
                var mod = def.GetComponent<ItemModProjectile>();
                if (mod != null && (mod.ammoType & types) != 0) list.Add(def);
            }
            _ammoByWeapon[weapon.ShortPrefabName] = list;
            return list;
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
                if (_menuOpen.Contains(player.userID)) CloseMenu(player);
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
            entity.Kill(BaseNetworkable.DestroyMode.Gib);
            foreach (var twin in twins) if (!twin.IsDestroyed) twin.Kill(BaseNetworkable.DestroyMode.Gib);
            SendReply(player, "Entfernt: " + name + (twins.Count > 0 ? " (+" + twins.Count + " symmetrisch)" : ""));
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
                SendReply(player, "Ctrl+E: auf eine Foundation oder einen Floor schauen.");
                return;
            }
            bool roof;
            int walls = HoneycombAt(block, floorPrefab, player.userID, out roof);
            SendReply(player, "Honeycomb: " + walls + " Wände" + (roof ? " und Decke" : "") + " gesetzt.");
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

        private const string MenuUi = "AdminChatCommands.Menu";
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
            public bool HasCenter;
            public float CenterX, CenterY, CenterZ;
            public string CenterInfo = "";
            public List<int> Orders = new List<int>(); // symmetry orders the base around the center allows
            public int Order;               // index into Orders
            public bool Enabled;            // "Toggle Symmetry" keeps the centre but pauses copying
            public uint ContainerColour;    // locked container colour, 0 = not decided yet
            public bool BgradeOn = true;    // BGRADE switch in the menu; keeps the chosen grade while off
            public bool AutoLock = true;    // every door you place gets a code lock with your code
            public bool AutoPower = true;   // placed electrics get power; turrets a gun and ammo, SAM sites ammo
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
        private void CmdBgrade(BasePlayer player, string command, string[] args) => CmdMenu(player, command, args);

        // ---------- menu look (dark cards, like the usual build servers) ----------

        private const string ColWindow = "0.07 0.08 0.12 0.98";
        private const string ColCard = "0.11 0.12 0.18 1";
        private const string ColTile = "0.16 0.17 0.25 1";
        private const string ColAccent = "0.33 0.44 0.75 1";
        private const string ColOn = "0.35 0.6 0.25 1";
        private const string ColOff = "0.25 0.25 0.3 1";
        private const string ColDanger = "0.45 0.15 0.15 1";
        private const string ColText = "0.92 0.92 0.95 1";
        private const string ColMuted = "0.6 0.62 0.7 1";

        private static readonly Dictionary<BuildingGrade.Enum, string> GradeIcons = new Dictionary<BuildingGrade.Enum, string>
        {
            { BuildingGrade.Enum.Wood, "wood" },
            { BuildingGrade.Enum.Stone, "stones" },
            { BuildingGrade.Enum.Metal, "metal.fragments" },
            { BuildingGrade.Enum.TopTier, "metal.refined" }
        };

        private static string F(float v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
        private static string Anchor(float x, float y) => F(x) + " " + F(y);

        private static void Panel(CuiElementContainer ui, string parent, string name, string color, float x0, float y0, float x1, float y1)
        {
            ui.Add(new CuiPanel { Image = { Color = color }, RectTransform = { AnchorMin = Anchor(x0, y0), AnchorMax = Anchor(x1, y1) } }, parent, name);
        }

        private static void Text(CuiElementContainer ui, string parent, string text, int size, string color, TextAnchor align, float x0, float y0, float x1, float y1)
        {
            ui.Add(new CuiLabel
            {
                Text = { Text = text, FontSize = size, Align = align, Color = color },
                RectTransform = { AnchorMin = Anchor(x0, y0), AnchorMax = Anchor(x1, y1) }
            }, parent);
        }

        private static void Button(CuiElementContainer ui, string parent, string text, string command, string color, float x0, float y0, float x1, float y1, int size = 13)
        {
            ui.Add(new CuiButton
            {
                Button = { Command = command, Color = color },
                Text = { Text = text, FontSize = size, Align = TextAnchor.MiddleCenter, Color = ColText },
                RectTransform = { AnchorMin = Anchor(x0, y0), AnchorMax = Anchor(x1, y1) }
            }, parent);
        }

        // green/grey switch like in the reference design
        private static void Toggle(CuiElementContainer ui, string parent, string command, bool on, float x0, float y0, float x1, float y1)
        {
            float knob = (x1 - x0) * 0.42f;
            Panel(ui, parent, null, on ? ColOn : ColOff, x0, y0, x1, y1);
            Panel(ui, parent, null, on ? "0.6 0.9 0.45 1" : "0.6 0.6 0.65 1", on ? x1 - knob - 0.006f : x0 + 0.006f, y0 + 0.012f, on ? x1 - 0.006f : x0 + knob + 0.006f, y1 - 0.012f);
            Button(ui, parent, "", command, "0 0 0 0", x0, y0, x1, y1);
        }

        private static string CardHeader(CuiElementContainer ui, string window, string name, string title, float x0, float x1)
        {
            string card = MenuUi + "." + name;
            Panel(ui, window, card, ColCard, x0, 0.04f, x1, 0.88f);
            Panel(ui, card, null, ColAccent, 0f, 0.995f, 1f, 1f);
            Panel(ui, card, null, ColAccent, 0.04f, 0.928f, 0.055f, 0.948f);
            Text(ui, card, title, 15, ColText, TextAnchor.MiddleLeft, 0.075f, 0.90f, 0.7f, 0.98f);
            Panel(ui, card, null, "1 1 1 0.08", 0.04f, 0.885f, 0.96f, 0.888f);
            return card;
        }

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
            CuiHelper.DestroyUi(player, MenuUi);
            _menuOpen.Add(player.userID);

            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0 0 0 0.45" }, RectTransform = { AnchorMin = "0 0", AnchorMax = "1 1" }, CursorEnabled = true }, "Overlay", MenuUi);
            const string window = MenuUi + ".Window";
            Panel(ui, MenuUi, window, ColWindow, 0.17f, 0.2f, 0.83f, 0.82f);
            Text(ui, window, "BAU-MENÜ", 20, ColText, TextAnchor.MiddleLeft, 0.025f, 0.91f, 0.5f, 0.99f);
            Panel(ui, window, null, ColAccent, 0f, 0.905f, 1f, 0.908f);
            Button(ui, window, "SCHLIESSEN  ✕", "menu.close", "0.13 0.14 0.2 1", 0.83f, 0.925f, 0.98f, 0.98f, 13);
            Text(ui, window, "AUTO-LOCK" + (state.LockCode.Length > 0 ? "  Code " + state.LockCode : ""), 12, ColText, TextAnchor.MiddleRight, 0.45f, 0.925f, 0.73f, 0.98f);
            Toggle(ui, window, "menu.autolock", state.AutoLock, 0.745f, 0.93f, 0.815f, 0.975f);
            Text(ui, window, "AUTO-STROM", 12, ColText, TextAnchor.MiddleRight, 0.2f, 0.925f, 0.355f, 0.98f);
            Toggle(ui, window, "menu.autopower", state.AutoPower, 0.365f, 0.93f, 0.435f, 0.975f);

            DrawBgradeCard(ui, window, state);
            DrawSymmetryCard(ui, window, state);
            CuiHelper.AddUi(player, ui);
        }

        private void DrawBgradeCard(CuiElementContainer ui, string window, BuildState state)
        {
            string card = CardHeader(ui, window, "Bgrade", "BGRADE", 0.02f, 0.49f);
            Toggle(ui, card, "menu.bgtoggle", state.BgradeOn, 0.80f, 0.915f, 0.95f, 0.965f);
            var selected = SelectedGrade(state);

            // material tiles
            Text(ui, card, "BAUSTUFE", 11, ColMuted, TextAnchor.MiddleLeft, 0.05f, 0.80f, 0.5f, 0.86f);
            Text(ui, card, selected != null ? _skins[selected.Grade][0].Name : "-", 12, ColText, TextAnchor.MiddleRight, 0.5f, 0.80f, 0.95f, 0.86f);
            float tileW = 0.9f / Mathf.Max(_grades.Count, 1);
            for (int i = 0; i < _grades.Count; i++)
            {
                var grade = _grades[i];
                bool active = selected != null && selected.Grade == grade;
                float x0 = 0.05f + i * tileW, x1 = x0 + tileW - 0.015f;
                Panel(ui, card, null, active ? ColAccent : ColTile, x0, 0.60f, x1, 0.79f);
                string tile = card + ".Grade" + i;
                Panel(ui, card, tile, ColTile, x0 + 0.006f, 0.61f, x1 - 0.006f, 0.78f);
                string shortname;
                var def = GradeIcons.TryGetValue(grade, out shortname) ? ItemManager.FindItemDefinition(shortname) : null;
                if (def != null)
                    ui.Add(new CuiElement
                    {
                        Parent = tile,
                        Components = { new CuiImageComponent { ItemId = def.itemid }, new CuiRectTransformComponent { AnchorMin = "0.15 0.12", AnchorMax = "0.85 0.88" } }
                    });
                else Text(ui, tile, grade.ToString(), 11, ColText, TextAnchor.MiddleCenter, 0f, 0f, 1f, 1f);
                Button(ui, card, "", "menu.gradeset " + (int)grade, "0 0 0 0", x0, 0.60f, x1, 0.79f);
            }

            // skins of the selected material
            Text(ui, card, "SKIN", 11, ColMuted, TextAnchor.MiddleLeft, 0.05f, 0.52f, 0.5f, 0.58f);
            if (selected != null)
            {
                var skins = _skins[selected.Grade];
                for (int i = 0; i < skins.Count && i < 6; i++)
                {
                    int col = i % 3, row = i / 3;
                    float x0 = 0.05f + col * 0.3f, y1 = 0.51f - row * 0.1f;
                    bool active = skins[i].Skin == selected.Skin;
                    Button(ui, card, skins[i].Skin == 0 ? "Standard" : skins[i].Name, "menu.skinset " + skins[i].Skin,
                        active ? ColAccent : ColTile, x0, y1 - 0.085f, x0 + 0.285f, y1, 11);
                }
            }
            else Text(ui, card, "Erst eine Baustufe wählen", 11, ColMuted, TextAnchor.MiddleLeft, 0.05f, 0.42f, 0.95f, 0.5f);

            // container colours, only for skins that have a palette
            var palette = PaletteFor(selected);
            Text(ui, card, "FARBE", 11, ColMuted, TextAnchor.MiddleLeft, 0.05f, 0.22f, 0.5f, 0.28f);
            if (palette != null && palette.Length > 0)
            {
                float sw = Mathf.Min(0.9f / palette.Length, 0.09f);
                for (int i = 0; i < palette.Length; i++)
                {
                    uint index = (uint)(i + 1);
                    float x0 = 0.05f + i * sw, x1 = x0 + sw - 0.01f;
                    var c = palette[i];
                    if (state.ContainerColour == index) Panel(ui, card, null, "1 1 1 1", x0 - 0.004f, 0.085f, x1 + 0.004f, 0.215f);
                    Panel(ui, card, null, F(c.r) + " " + F(c.g) + " " + F(c.b) + " 1", x0, 0.095f, x1, 0.205f);
                    Button(ui, card, "", "menu.colour " + index, "0 0 0 0", x0, 0.095f, x1, 0.205f);
                }
            }
            else Text(ui, card, "Dieser Skin hat keine Farben", 11, ColMuted, TextAnchor.MiddleLeft, 0.05f, 0.12f, 0.95f, 0.2f);
        }

        private void DrawSymmetryCard(CuiElementContainer ui, string window, BuildState state)
        {
            string card = CardHeader(ui, window, "Symmetry", "SYMMETRIE", 0.51f, 0.98f);
            Toggle(ui, card, "menu.toggle", state.HasCenter && state.Enabled, 0.80f, 0.915f, 0.95f, 0.965f);

            int shown = state.HasCenter && state.Orders.Count > 0 ? state.Orders[Mathf.Clamp(state.Order, 0, state.Orders.Count - 1)] : 0;
            Panel(ui, card, null, state.HasCenter ? ColOn : ColOff, 0.05f, 0.825f, 0.07f, 0.855f);
            Text(ui, card, state.HasCenter ? (state.Enabled ? "Aktiv" : "Pausiert") : "Nicht gesetzt", 13, ColText, TextAnchor.MiddleLeft, 0.09f, 0.81f, 0.95f, 0.87f);

            // preview with arrows to step through the symmetries this base allows
            const string preview = MenuUi + ".Preview";
            Panel(ui, card, preview, "0.08 0.09 0.13 1", 0.16f, 0.36f, 0.84f, 0.80f);
            DrawSymmetryShape(ui, preview, state.HasCenter ? shown : 0, state.HasCenter && state.Enabled, 1.6f);
            Text(ui, preview, !state.HasCenter ? "Symmetry Not Set" : "Normal " + shown + " Sided", 17, ColText, TextAnchor.MiddleCenter, 0f, 0f, 1f, 1f);
            Button(ui, card, "◀", "menu.sym -1", ColTile, 0.05f, 0.36f, 0.14f, 0.80f, 16);
            Button(ui, card, "▶", "menu.sym 1", ColTile, 0.86f, 0.36f, 0.95f, 0.80f, 16);

            Text(ui, card, state.Pick != null ? "Foundations des Musters mit dem Hammer wählen." : state.HasCenter ? state.CenterInfo : "SET SYMMETRY, dann die symmetrischen Foundations mit dem Hammer wählen.", 11, ColMuted, TextAnchor.MiddleCenter, 0.05f, 0.27f, 0.95f, 0.35f);
            Button(ui, card, state.Pick != null ? "MUSTER FERTIG (" + state.Pick.Count + ")" : "SET SYMMETRY", "menu.center", ColAccent, 0.05f, 0.15f, 0.49f, 0.25f, 13);
            Button(ui, card, "COPY SYMMETRY", "menu.copysym", ColTile, 0.51f, 0.15f, 0.95f, 0.25f, 13);
            Button(ui, card, "DELETE SYMMETRY", "menu.delete", ColDanger, 0.05f, 0.04f, 0.95f, 0.13f, 13);
        }

        // Draws a regular outline with dots (CUI has no rotated lines). aspect = preview width / height on screen.
        private static void DrawSymmetryShape(CuiElementContainer ui, string parent, int sides, bool active, float aspect)
        {
            var vertices = new List<Vector2>();
            if (sides == 2 || sides == 0 || sides == 4)
            {
                // 2-sided: wide rectangle; 4-sided and not set: square
                float hy = sides == 2 ? 0.30f : 0.36f;
                float hx = sides == 2 ? 0.40f : hy / aspect;
                vertices.Add(new Vector2(0.5f - hx, 0.5f + hy));
                vertices.Add(new Vector2(0.5f + hx, 0.5f + hy));
                vertices.Add(new Vector2(0.5f + hx, 0.5f - hy));
                vertices.Add(new Vector2(0.5f - hx, 0.5f - hy));
            }
            else
            {
                const float radius = 0.40f;
                for (int i = 0; i < sides; i++)
                {
                    float angle = (90f - 360f * i / sides) * Mathf.Deg2Rad;
                    vertices.Add(new Vector2(0.5f + radius * Mathf.Cos(angle) / aspect, 0.5f + radius * Mathf.Sin(angle) - (sides == 3 ? 0.08f : 0f)));
                }
            }

            int every = sides > 0 ? vertices.Count / sides : int.MaxValue; // rectangle: every 2nd edge for 2-sided
            const int steps = 22;
            const float dot = 0.008f;
            for (int e = 0; e < vertices.Count; e++)
            {
                Vector2 a = vertices[e], b = vertices[(e + 1) % vertices.Count];
                bool highlighted = active && e % every == 0;
                for (int s = 0; s <= steps; s++)
                {
                    float t = (float)s / steps;
                    bool blue = highlighted && t >= 0.08f && t <= 0.5f;
                    float w = blue ? dot * 2.2f : dot;
                    Vector2 p = Vector2.Lerp(a, b, t);
                    Panel(ui, parent, null, blue ? "0.25 0.5 1 1" : (sides == 0 ? "1 1 1 0.3" : "1 1 1 0.85"),
                        p.x - w / 2f, p.y - w * aspect / 2f, p.x + w / 2f, p.y + w * aspect / 2f);
                }
            }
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
            ShowMenu(player);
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
            else SendReply(player, "Erst Set Symmetry drücken.");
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
            if (from == null) { SendReply(player, "Keine Symmetrie in der Nähe (" + CopyRange + " m)."); return; }
            var state = StateOf(player);
            state.Pick = null;
            state.Center = from.Center;
            state.CenterInfo = from.CenterInfo;
            state.Orders = new List<int>(from.Orders);
            state.Order = Mathf.Clamp(from.Order, 0, from.Orders.Count - 1);
            state.HasCenter = true;
            state.Enabled = true;
            var owner = BasePlayer.FindByID(fromId) ?? BasePlayer.FindSleeping(fromId);
            SendReply(player, "Symmetrie übernommen von " + (owner != null ? owner.displayName : fromId.ToString()) + ": " + state.ActiveOrder + "-seitig.");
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
                SendReply(player, "Schlag mit dem Hammer auf die Foundations, die symmetrisch sind (nochmal = abwählen). " +
                    "Dann im Menü MUSTER FERTIG drücken. Ohne Auswahl zählt die ganze Base um dich herum.");
                return;
            }
            var pick = state.Pick;
            state.Pick = null;
            pick.RemoveWhere(f => f == null || f.IsDestroyed);
            SetCenter(player, state, pick.Count > 0 ? pick : null);
            ShowMenu(player);
        }

        [ConsoleCommand("menu.close")]
        private void ConMenuClose(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player != null) CloseMenu(player);
        }

        private readonly HashSet<ulong> _menuOpen = new HashSet<ulong>();

        private void CloseMenu(BasePlayer player)
        {
            _menuOpen.Remove(player.userID);
            CuiHelper.DestroyUi(player, MenuUi);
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
            ShowMenu(player);
        }

        // ---------- auto power: electrics run without wiring; turrets get a Python and ammo, SAM sites ammo ----------
        // Nobody is on the turret list, not even you: like a shotgun trap, the turret spares whoever is
        // authorised on the TC of its building.

        private const float PowerInterval = 5f;
        private const string TurretGun = "pistol.python";
        private readonly HashSet<ulong> _powered = new HashSet<ulong>();

        private void AutoPower(BasePlayer player, BaseEntity e)
        {
            var io = e as IOEntity;
            if (io == null || io.IsDestroyed || io.net == null) return;
            var turret = io as AutoTurret;
            if (turret != null)
            {
                turret.authorizedPlayers.Clear();
                if (turret.inventory.GetSlot(0) == null)
                {
                    var gun = ItemManager.CreateByName(TurretGun, 1);
                    if (gun != null && !gun.MoveToContainer(turret.inventory, 0)) gun.Remove();
                    turret.UpdateAttachedWeapon();
                }
            }
            if (turret != null || io is SamSite) _powered.Add(io.net.ID.Value);
            Refill(io);
            PowerUp(io);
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
            if (_powered.Count == 0) return;
            foreach (ulong id in _powered.ToList())
            {
                var io = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as IOEntity;
                if (io == null || io.IsDestroyed) { _powered.Remove(id); continue; }
                PowerUp(io);
                var owner = BasePlayer.FindAwakeOrSleepingByID(io.OwnerID);
                if (owner != null && InfiniteAmmo(owner)) Refill(io);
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
                SendReply(player, "Auto-Lock: dein Code ist " + state.LockCode + " (steht auch im Bau-Menü).");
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
                SendReply(player, "Keine Foundation in der Nähe gefunden.");
                return;
            }

            int merged = MergeOwnBlocks(player, anchor);
            if (merged > 0) SendReply(player, merged + " abgetrennte Bauteile mit deinem Gebäude verbunden.");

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
                SendReply(player, pick != null ? "Die gewählten Foundations sind nicht symmetrisch. SET SYMMETRY und neu wählen."
                    : "Um diesen Punkt ist die Base nicht symmetrisch. Stell dich näher ans Zentrum.");
                return;
            }
            var names = new List<string>();
            foreach (var n in state.Orders) names.Add(n + "x");
            state.CenterInfo = string.Format("Zentrum {0:0.0} / {1:0.0}\n{2} Foundations, möglich: {3}", state.Center.x, state.Center.z, foundations.Count, string.Join(", ", names.ToArray()));
            player.SendConsoleCommand("ddraw.sphere", 15f, Color.green, state.Center + Vector3.up * 0.3f, 0.35f);
            SendReply(player, "Zentrum gesetzt. Symmetrie: " + string.Join(", ", names.ToArray()));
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
                SendReply(player, "Stell dich auf eine Foundation deiner Base.");
                return;
            }
            SendReply(player, MergeOwnBlocks(player, anchor) + " Bauteile mit deinem Gebäude verbunden (" + MergeRadius + " m Umkreis).");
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
            if (built is Door && StateOf(player).AutoLock) NextTick(() => AutoLockDoor(player, built));
            var block = built as BuildingBlock;
            if (block == null)
            {
                var st = StateOf(player);
                if (built != null && st.AutoPower) NextTick(() => AutoPower(player, built));
                if (built != null && st.ActiveOrder > 1) NextTick(() => CopyDeployable(player, built, st.Center, st.ActiveOrder));
                return;
            }
            ulong ownerId = player.userID;
            var state = StateOf(player);
            var chosen = ChosenGrade(state);
            int order = state.ActiveOrder;
            Vector3 center = state.Center;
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
                for (int k = 1; k < order; k++) SpawnCopy(block, center, 360f * k / order, ownerId, colour, reserved);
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
                SendReply(player, "Stell dich auf deine Base.");
                return;
            }
            var state = StateOf(player);
            var chosen = ChosenGrade(state);
            uint colour = ResolveColour(player, anchor, state, chosen != null && chosen.Skin != 0 ? chosen.Skin : anchor.skinID);
            if (colour == 0)
            {
                SendReply(player, "Keine Container-Farbe gefunden. Bau oder sprüh erst ein Container-Teil.");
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
            SendReply(player, changed + " Container-Teile auf eine Farbe gebracht.");
        }

        private void SpawnCopy(BuildingBlock source, Vector3 center, float angle, ulong ownerId, uint colour, List<Vector3> reserved)
        {
            var rotation = Quaternion.Euler(0f, angle, 0f);
            Vector3 position = center + rotation * (source.transform.position - center);
            position.y = source.transform.position.y;
            Vector3 copyCenter = center + rotation * (WorldCenter(source) - center);
            copyCenter.y = WorldCenter(source).y;
            if (SlotTaken(copyCenter, reserved)) return;

            var copy = GameManager.server.CreateEntity(source.PrefabName, position, rotation * source.transform.rotation, true) as BuildingBlock;
            if (copy == null) return;
            copy.OwnerID = ownerId;
            copy.Spawn();
            // only works once spawned (it checks isServer); joins the source's building so the same TC covers it
            copy.AttachToBuilding(source);
            ChangeGrade(copy, source.grade, source.skinID, colour);
            copy.SetHealthToMax();
            copy.SendNetworkUpdate();
            reserved.Add(copyCenter);
        }

        // deployables (doors, boxes, furnaces, ...) rotated around the symmetry centre like blocks;
        // parented ones (on vehicles etc.) and tool cupboards (one per building) are left alone
        private void CopyDeployable(BasePlayer player, BaseEntity source, Vector3 center, int order)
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
                if (copy is Door && state.AutoLock) AutoLockDoor(player, copy);
                if (state.AutoPower) AutoPower(player, copy);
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