// Requires: UiKit
using System.Collections.Generic;
using System.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("BuildKeys", "Alex", "1.0.0")]
    [Description("Keys for the build menu that work without a bind in F1, each player sets his own")]
    public class BuildKeys : RustPlugin
    {
        [PluginReference] private Plugin AdminChatCommands, BaseManager;

        private const string Page = "keybinds";

        // A server only hears some keys: buttons the game sends anyway, and the two default binds whose command goes to the server.
        private const string Middle = "MIDDLE MOUSE", F = "F", R = "R", E = "E", X = "X";
        private static readonly string[] Plain = { Middle, F, R, E, X };

        private class Act
        {
            public string Id, Group, Name, Text, Key, Run;     // Run: a console command of the menu, null = a method of AdminChatCommands
            public Act(string id, string group, string name, string text, string run, string key = null) { Id = id; Group = group; Name = name; Text = text; Run = run; Key = key; }
        }

        private static readonly string[][] Groups =
        {
            new[] { "menu", "Menu" }, new[] { "building", "Building" }, new[] { "auto", "Automatic" }, new[] { "player", "Player" }, new[] { "plot", "Plot" }, new[] { "weather", "Weather" }
        };

        private static Act Tab(string tab, string name) => new Act("tab." + tab, "menu", name, "Opens this page, and closes it again.", "base.ui tab " + tab);

        private static readonly Act[] Acts =
        {
            new Act("menu", "menu", "Open menu", "Opens the build menu, and closes it again. Middle mouse alone needs hammer or plan in hand.", null, Middle),
            Tab("bases", "Builds"), Tab("modules", "Modules"), Tab("biomes", "Biomes"), Tab("environment", "Environment"), Tab("phases", "Phases"), Tab("checklist", "Checklist"), Tab(Page, "Keybinds"),
            new Act("next", "building", "Next grade", "For the arrow key: bind rightarrow grade.next in F1, to copy in Build tools. Or set a key here.", null),
            new Act("last", "building", "Last grade", "For the arrow key: bind leftarrow grade.prev in F1, to copy in Build tools. Or set a key here.", null),
            new Act("skin", "building", "Next skin", "The next skin of the grade you build in.", null),
            new Act("remove", "building", "Remove with hammer", "Removes the part you look at, hammer in hand.", null, R),
            new Act("honeycomb", "building", "Honeycomb", "Hammer in hand, looking at a foundation or floor: walls around it and a floor on top.", null, "CTRL + " + E),
            new Act("symmetry", "building", "Symmetry", "Turns symmetry on and off.", "menu.toggle"),
            new Act("paint", "building", "Upgrade with hammer", "Off and on: left mouse held paints parts in your grade.", "menu.run bgrade hammer"),
            new Act("merge", "building", "Merge parts", "Joins buildings that touch.", "menu.run merge"),
            new Act("autolock", "auto", "Auto code lock", "Every door you place gets a code lock.", "menu.autolock"),
            new Act("autopower", "auto", "Electricity", "What you place has power.", "menu.autopower"),
            new Act("dopen", "auto", "Open doors", "Opens all your doors.", "menu.run doors open"),
            new Act("dclose", "auto", "Close doors", "Closes all your doors.", "menu.run doors close"),
            new Act("noclip", "player", "Noclip", "Flying on and off.", "menu.run noclip", X),
            new Act("god", "player", "God mode", "No damage.", "menu.run god"),
            new Act("heal", "player", "Heal", "Full health, food and water.", "menu.run heal"),
            new Act("save", "plot", "Quick save", "Saves the base you stand in.", "menu.run base quicksave"),
            new Act("backup", "plot", "Backup", "Keeps a copy of your island as it is now.", "menu.run base backup now"),
            new Act("undo", "plot", "Undo", "Takes back what you did last, up to 100 steps.", "menu.run undo"),
            new Act("redo", "plot", "Redo", "Forward again after an undo.", "menu.run redo"),
            new Act("ground", "plot", "Clear ground", "Takes away trees and rocks around you.", "menu.run clearground"),
            new Act("noon", "weather", "Noon", "Only for you.", "sky.ui time 12"),
            new Act("night", "weather", "Night", "Only for you.", "sky.ui time 0"),
            new Act("clear", "weather", "Clear sky", "Only for you.", "sky.ui preset clear"),
            new Act("skyreset", "weather", "Server weather", "Your own time and weather off.", "sky.ui reset all")
        };

        private Dictionary<ulong, Dictionary<string, string>> _keys;         // player -> action -> key, "" = none; only what differs from the default
        private readonly Dictionary<ulong, string> _group = new Dictionary<ulong, string>(), _waiting = new Dictionary<ulong, string>();

        private void Init()
        {
            _keys = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, Dictionary<string, string>>>(Name) ?? new Dictionary<ulong, Dictionary<string, string>>();
            UiKit.KeysOf = Hints;
        }

        private void Unload()
        {
            UiKit.KeysOf = null;
            foreach (var player in BasePlayer.activePlayerList) if (UiKit.PageOf(player) == Page) UiKit.Close(player);
        }

        private void Save() => Interface.Oxide.DataFileSystem.WriteObject(Name, _keys);

        private void OnPlayerDisconnected(BasePlayer player) { _waiting.Remove(player.userID); _group.Remove(player.userID); }

        private bool Builds(BasePlayer player) => player != null && !player.IsDead() && AdminChatCommands?.Call("HasBuffs", player) is true;

        private string KeyOf(ulong id, Act act)
        {
            Dictionary<string, string> own;
            string key;
            return _keys.TryGetValue(id, out own) && own.TryGetValue(act.Id, out key) ? key : act.Key ?? "";
        }

        private Act ActOf(ulong id, string key) => key == "" ? null : Acts.FirstOrDefault(a => KeyOf(id, a) == key);

        // one key, one action: the action that had it before has none now
        private void SetKey(ulong id, Act act, string key)
        {
            Dictionary<string, string> own;
            if (!_keys.TryGetValue(id, out own)) _keys[id] = own = new Dictionary<string, string>();
            var before = ActOf(id, key);
            if (before != null) own[before.Id] = "";
            own[act.Id] = key;
        }

        private string[][] Hints(BasePlayer player) =>
            new[] { "menu", "next", "last", "remove", "honeycomb", "noclip" }.Select(id => Acts.First(a => a.Id == id)).Where(a => KeyOf(player.userID, a) != "")
                .Select(a => new[] { KeyOf(player.userID, a), a.Name }).ToArray();

        // ---------- what a player presses ----------

        private static string With(InputState input, string key) =>
            input == null ? key : input.IsDown(BUTTON.DUCK) ? "CTRL + " + key : input.IsDown(BUTTON.SPRINT) ? "SHIFT + " + key : key;

        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (input == null) return;
            string key = input.WasJustPressed(BUTTON.FIRE_THIRD) ? Middle : input.WasJustPressed(BUTTON.RELOAD) ? R : input.WasJustPressed(BUTTON.USE) ? E : null;
            if (key != null && Builds(player)) Pressed(player, With(input, key), key);
        }

        // F and X reach the server as commands; true = the game does nothing more with it
        private object OnServerCommand(ConsoleSystem.Arg arg)
        {
            string name = arg?.cmd?.FullName;
            if (name != "inventory.lighttoggle" && name != "vehicle.swapseats") return null;
            var player = arg.Player();
            if (player == null || name == "vehicle.swapseats" && player.isMounted || !Builds(player)) return null;
            string key = name == "vehicle.swapseats" ? X : F;
            return Pressed(player, With(player.serverInput, key), key) ? (object)true : null;
        }

        private bool Pressed(BasePlayer player, string key, string plain)
        {
            ulong id = player.userID;
            string waiting;
            if (_waiting.TryGetValue(id, out waiting) && UiKit.PageOf(player) == Page)
            {
                if (key == E) { UiKit.Toast(player, "E alone opens doors and boxes. Hold CTRL or SHIFT with it", "info"); return true; }
                _waiting.Remove(id);
                SetKey(id, Acts.First(a => a.Id == waiting), key);
                Save();
                OpenKeys(player);
                UiKit.RefreshKeys(player);
                return true;
            }
            // a module in hand: F holds the preview in its place (BaseManager)
            if (plain == F && player.GetActiveItem()?.name?.StartsWith("Module: ") == true && BaseManager?.Call("ModuleLock", player) is true) return true;
            var act = ActOf(id, key);
            // running and crouching must not switch keys off: SHIFT + F with nothing on it is F
            if (act == null && key != plain && plain != E) { key = plain; act = ActOf(id, plain); }
            if (act == null) return false;
            string held = player.GetActiveItem()?.info.shortname;
            // with a module in hand middle mouse opens the modules (BaseManager)
            if (key == Middle && player.GetActiveItem()?.name?.StartsWith("Module: ") == true) return false;
            // R alone reloads and turns what you place, so it is only free with the hammer
            if (key == R && held != "hammer") return false;
            // the light on a gun or a torch stays on F
            if (key == F && held != null && held != "hammer" && held != "building.planner" && player.GetHeldEntity() is AttackEntity && act.Group == "building") return false;
            return Run(player, act, key, plain);
        }

        private bool Run(BasePlayer player, Act act, string key, string plain)
        {
            switch (act.Id)
            {
                case "menu": AdminChatCommands?.Call("KeyMenu", player, key == Middle); return true;
                case "remove": AdminChatCommands?.Call("KeyRemove", player); return true;
                case "honeycomb": AdminChatCommands?.Call("KeyHoneycomb", player); return true;
                case "skin": AdminChatCommands?.Call("KeySkin", player); return true;
                case "next":
                case "last":
                    bool flying = player.IsFlying;
                    if (!(AdminChatCommands?.Call("KeyGrade", player, act.Id == "next" ? 1 : -1) is true)) return false;
                    // many have noclip on F in their own binds too: the grade changes, flying stays as it was
                    if (plain == F) timer.Once(0.35f, () => { if (player != null && player.IsConnected && player.IsFlying != flying) player.SendConsoleCommand("noclip"); });
                    return true;
            }
            if (act.Id.StartsWith("tab.") && UiKit.PageOf(player) == act.Id.Substring(4)) { UiKit.Close(player); return true; }
            Send(player.net.connection, act.Run);
            return true;
        }

        private const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

        // the method of a plugin behind a console command (Carbon runs commands of a connection only from the network, so it is called here)
        private System.Reflection.MethodInfo Find(string name, out Plugin owner)
        {
            foreach (var plugin in plugins.GetAll())
                foreach (var method in plugin.GetType().GetMethods(Any))
                    foreach (ConsoleCommandAttribute a in method.GetCustomAttributes(typeof(ConsoleCommandAttribute), false))
                        if (a.Name == name) { owner = plugin; return method; }
            owner = null;
            return null;
        }

        // with the rights of the player, as if he had clicked the button
        private void Send(Network.Connection from, string command)
        {
            Plugin owner;
            var method = Find(command.Split(' ')[0], out owner);
            if (method != null) method.Invoke(method.IsStatic ? null : owner, new object[] { new ConsoleSystem.Arg(ConsoleSystem.Option.Server.FromConnection(from).Quiet(), command) });
        }

        private string _probed;

        [ConsoleCommand("keys.probe")]
        private void CmdProbe(ConsoleSystem.Arg arg) => _probed = arg.Player()?.UserIDString + " " + arg.GetString(0, "");

        // ---------- the page ----------

        private void OpenKeys(BasePlayer player)
        {
            if (UiKit.PageOf(player) != Page) _waiting.Remove(player.userID);
            UiKit.ShowBuild(player, Page, false, true, ui => Draw(ui, player.userID));
        }

        private void Draw(UiKit.Ui ui, ulong id)
        {
            string group, waiting;
            if (!_group.TryGetValue(id, out group)) group = "menu";
            _waiting.TryGetValue(id, out waiting);
            string bar = ui.Panel(ui.Root, 0, 0, UiKit.BoardW, 40, ui.T.Window);
            ui.Outline(bar, 0, 0, UiKit.BoardW, 40, ui.T.Edge, 0);
            float at = 7f;
            foreach (var g in Groups)
            {
                bool on = g[0] == group;
                string label = g[1].ToUpperInvariant();
                float w = UiKit.Ui.Width(label, 13) * 0.86f + 22f;
                string t = on ? ui.Panel(bar, at, 6, w, 28, UiKit.White) : ui.Tap(bar, at, 6, w, 28, "keys.ui group " + g[0], ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 0);
                ui.Text(t, 0, 0, w, 28, label, 13, on ? UiKit.Hex("#111113") : ui.T.Muted, TextAnchor.MiddleCenter, UiKit.Strong);
                at += w + 4f;
            }
            ui.Secondary(bar, 1033, 6, 160, 28, "RESET ALL KEYS", "keys.ui reset", null, 13);

            const float left = 790f, h = 520f, row = 58f;
            string list = ui.Panel(ui.Root, 0, 48, left, h, ui.T.Window);
            ui.Outline(list, 0, 0, left, h, ui.T.Edge, 0);
            int i = 0;
            foreach (var act in Acts.Where(a => a.Group == group))
            {
                string line = ui.Tap(list, 8, 8 + i++ * (row + 5f), left - 16, row, "keys.ui set " + act.Id, ui.T.Quiet, ui.T.CardHover, ui.T.CardPressed, 0);
                ui.Text(line, 14, 0, 200, row, act.Name, 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(line, 216, 0, 370, row, act.Text, 12, ui.T.Muted);
                KeyBox(ui, line, 600, 14, 164, 30, KeyOf(id, act), waiting == act.Id);
            }

            string side = ui.Panel(ui.Root, left + 8, 48, UiKit.BoardW - left - 8, h, ui.T.Window);
            ui.Outline(side, 0, 0, UiKit.BoardW - left - 8, h, ui.T.Edge, 0);
            ui.Text(side, 14, 8, 300, 28, "YOUR KEYS", 17, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            i = 0;
            foreach (var act in Acts.Where(a => KeyOf(id, a) != "").Take(11))
            {
                KeyBox(ui, side, 14, 42 + i * 32, 160, 27, KeyOf(id, act), false);
                ui.Text(side, 186, 42 + i++ * 32, 200, 27, act.Name, 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            }
            ui.Panel(side, 14, 402, 374, 1, ui.T.Line);
            ui.Text(side, 14, 408, 374, 24, waiting != null ? "Now press the key. Click the row again for no key." : "Click a row on the left, then press the key you want.", 14, waiting != null ? ui.T.Accent : ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(side, 14, 434, 374, 78, "A server hears these keys: F, X, R, E and middle mouse, alone or with CTRL or SHIFT.\nMoved one in Rust's options, like swap seats from X to T? Then it is T here too.", 12, ui.T.Muted, TextAnchor.UpperLeft);
        }

        private static void KeyBox(UiKit.Ui ui, string parent, float x, float y, float w, float h, string key, bool waiting)
        {
            string box = ui.Panel(parent, x, y, w, h, waiting ? ui.T.Accent : key != "" ? UiKit.Hex("#F0EDE6") : ui.T.Fill);
            ui.Text(box, 0, 0, w, h, waiting ? "PRESS A KEY" : key != "" ? key : "SET KEY", 13, waiting || key != "" ? UiKit.Hex("#111113") : ui.T.Muted, TextAnchor.MiddleCenter, UiKit.Strong);
        }

        [ConsoleCommand("keys.ui")]
        private void CmdUi(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (!Builds(player)) return;
            ulong id = player.userID;
            string what = arg.GetString(1, "");
            switch (arg.GetString(0, ""))
            {
                case "group":
                    if (Groups.Any(g => g[0] == what)) _group[id] = what;
                    _waiting.Remove(id);
                    break;
                case "reset": _keys.Remove(id); _waiting.Remove(id); Save(); break;
                case "set":
                    var act = Acts.FirstOrDefault(a => a.Id == what);
                    if (act == null) return;
                    string now;
                    if (_waiting.TryGetValue(id, out now) && now == what) { _waiting.Remove(id); SetKey(id, act, ""); Save(); }
                    else _waiting[id] = what;
                    break;
                default: return;
            }
            OpenKeys(player);
            UiKit.RefreshKeys(player);
        }

        // RCON: defaults, a key that moves to another action, none, reset
        [ConsoleCommand("keys.test")]
        private void CmdTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var bad = new List<string>();
            System.Action<string, string, string> want = (step, key, id) => { var a = ActOf(1, key); if ((a?.Id ?? "") != id) bad.Add(step + " " + key + " = " + (a?.Id ?? "none")); };
            if (Acts.Where(a => a.Key != null).GroupBy(a => a.Key).Any(g => g.Count() > 1) || Acts.GroupBy(a => a.Id).Any(g => g.Count() > 1)) bad.Add("double default");
            want("default", F, ""); want("default", "CTRL + F", ""); want("default", R, "remove"); want("default", X, "noclip"); want("default", Middle, "menu");
            SetKey(1, Acts.First(a => a.Id == "god"), F);
            want("moved", F, "god");
            SetKey(1, Acts.First(a => a.Id == "next"), F);
            want("moved on", F, "next");
            if (KeyOf(1, Acts.First(a => a.Id == "god")) != "") bad.Add("god kept F");
            SetKey(1, Acts.First(a => a.Id == "next"), "");
            want("none", F, "");
            _keys.Remove(1);
            want("reset", F, "");
            Plugin owner;
            foreach (var name in Acts.Where(a => a.Run != null).Select(a => a.Run.Split(' ')[0]).Distinct()) if (Find(name, out owner) == null) bad.Add("no command " + name);
            // a command sent for a player arrives as his
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", Vector3.up * 500f) as BasePlayer;
            bot.enableSaving = false;
            bot.userID = 998;
            bot.UserIDString = "998";
            bot.Spawn();
            _probed = null;
            Send(new Network.Connection { userid = 998, player = bot, connected = true }, "keys.probe yes");
            if (_probed != "998 yes") bad.Add("command arrived as " + (_probed ?? "nothing"));
            bot.Kill();
            Puts("keys.test: " + (bad.Count == 0 ? "PASS " + Acts.Length + " actions" : "FAIL " + string.Join(", ", bad.ToArray())));
        }

        private void OnUiPreview(BasePlayer bot, System.Action<string> snap)
        {
            OpenKeys(bot);
            snap("keybinds");
            _group[bot.userID] = "building";
            _waiting[bot.userID] = "skin";
            OpenKeys(bot);
            snap("keybinds-wait");
            _group.Remove(bot.userID);
            _waiting.Remove(bot.userID);
        }
    }
}
