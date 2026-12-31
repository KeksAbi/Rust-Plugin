using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Oxide.Core;
using Oxide.Core.Libraries;

namespace Oxide.Plugins
{
    [Info("Ver", "Alex", "1.1.0")]
    [Description("/ver compares the plugins of this server with GitHub, /ver update copies them from there, /ver back undoes that")]
    public class Ver : RustPlugin
    {
        private const string Repo = "KeksAbi/Rust-Plugin";
        private static readonly Dictionary<string, string> Headers = new Dictionary<string, string> { { "User-Agent", "rust-server-plugin" } };

        private class State { public string Commit, Date; public Dictionary<string, string> Files = new Dictionary<string, string>(); }   // file name -> git hash

        private State _state;
        private DateTime _asked;
        private bool _busy;

        private static string Folder => Interface.Oxide.PluginDirectory;
        private static string Backups => Path.Combine(Interface.Oxide.DataDirectory, "Ver_Backup");

        // The state shows by itself: to everybody who joins, and once to all when something new is on GitHub.
        // It never updates by itself, that would restart the lobby in the middle of a match.
        private string _told;

        private void OnServerInitialized() => timer.Every(600f, () =>
        {
            if (_busy || BasePlayer.activePlayerList.Count == 0) return;
            Ask(9f, text => { }, state =>
            {
                Sync?.Call("SyncSeen", state.Commit);
                if (_told == state.Commit) return;
                bool first = _told == null;
                _told = state.Commit;
                if (!first && Differs(state) > 0) foreach (var player in BasePlayer.activePlayerList) SendReply(player, Short(state, player));
            });
        });

        private void OnPlayerConnected(BasePlayer player) => timer.Once(12f, () =>
        {
            if (_busy || player == null || !player.IsConnected) return;
            Ask(9f, text => { }, state => { if (_told == null) _told = state.Commit; if (player != null && player.IsConnected) SendReply(player, Short(state, player)); });
        });

        private static List<string> Old(State state) => state.Files.Where(f => File.Exists(Path.Combine(Folder, f.Key)) && !Same(File.ReadAllBytes(Path.Combine(Folder, f.Key)), f.Value)).Select(f => f.Key).ToList();
        private static List<string> Missing(State state) => state.Files.Keys.Where(f => !File.Exists(Path.Combine(Folder, f))).ToList();
        private static int Differs(State state) => Old(state).Count + Missing(state).Count;

        private string Short(State state, BasePlayer player)
        {
            int n = Differs(state);
            return n == 0 ? "<color=#40ff40>Plugins up to date</color> (" + state.Commit.Substring(0, 7) + ", " + state.Date + ")"
                : "<color=#ffb040>" + n + (n == 1 ? " plugin is" : " plugins are") + " not the same as on GitHub</color> (" + state.Commit.Substring(0, 7) + ", " + state.Date + "). /ver shows which" + (player != null && May(player.userID) ? ", /ver update copies them." : ".");
        }

        [ChatCommand("ver")]
        private void CmdVer(BasePlayer player, string command, string[] args) =>
            Run(args, player.userID, text => { if (player != null && player.IsConnected) SendReply(player, text); });

        // RCON or server window: the same words without the slash
        [ConsoleCommand("ver")]
        private void CcVer(ConsoleSystem.Arg arg)
        {
            if (arg.Connection == null) Run(arg.FullString.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), 0, text => Puts(Regex.Replace(text, "<.*?>", "")));
        }

        // Updating runs code from the internet on this machine: only the owner from users.cfg (not those who got admin from
        // /admin give) and whoever he put on the list. The list stays on the server, data/Ver_List.json: id -> name
        private Dictionary<ulong, string> _list = new Dictionary<ulong, string>();

        private void Init() => _list = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, string>>("Ver_List") ?? new Dictionary<ulong, string>();

        private bool May(ulong id) => id == 0 || IsHead(id) || _list.ContainsKey(id);      // 0 = RCON

        private void List(string what, string who, Action<string> say)
        {
            if (what == "list") { say("May update: the owner of the server" + string.Concat(_list.Values.Select(n => ", " + n).ToArray())); return; }
            if (who == "") { say("/ver " + what + " <name or SteamID64>"); return; }
            var found = what == "add"
                ? BasePlayer.allPlayerList.Where(p => p != null && p.userID.IsSteamId()).GroupBy(p => (ulong)p.userID).ToDictionary(g => g.Key, g => g.First().displayName)
                : new Dictionary<ulong, string>(_list);
            var hits = found.Where(p => p.Key.ToString() == who || string.Equals(p.Value, who, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0) hits = found.Where(p => p.Value.IndexOf(who, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            ulong id;
            if (hits.Count == 0 && what == "add" && ulong.TryParse(who, out id) && id.IsSteamId()) hits.Add(new KeyValuePair<ulong, string>(id, who));
            if (hits.Count != 1) { say(hits.Count == 0 ? "Nobody found with '" + who + "'. The name of somebody who was on this server, or the SteamID64." : "More than one fits: " + string.Join(", ", hits.Select(h => h.Value).ToArray())); return; }
            if (what == "add") _list[hits[0].Key] = hits[0].Value; else _list.Remove(hits[0].Key);
            Interface.Oxide.DataFileSystem.WriteObject("Ver_List", _list);
            say(hits[0].Value + (what == "add" ? " may use /ver update now." : " may not update any more."));
        }

        private static bool IsHead(ulong id) => ServerUsers.Is(id, ServerUsers.UserGroup.Owner) && !(ServerUsers.Get(id).notes ?? "").StartsWith("giveadmin by");

        private void Run(string[] args, ulong by, Action<string> say, bool shared = false)
        {
            string what = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            bool head = May(by);
            if (what == "add" || what == "remove" || what == "list")
            {
                if (what != "list" && by != 0 && !IsHead(by)) { say("Only the owner of the server changes the list."); return; }
                List(what, string.Join(" ", args.Skip(1).ToArray()).Trim(), say);
                return;
            }
            if (what != "" && what != "update" && what != "back" && what != "push" && what != "auto") { say("/ver = compare with GitHub, /ver update = bring bases, modules, map data and plugins from there, /ver push = send your bases and modules and the map data there, /ver update force or /ver push force = also what both sides changed, /ver auto = bases and modules by themselves on or off, /ver back = undo the last update, /ver list, /ver add <name>, /ver remove <name> = who may update"); return; }
            if (what != "" && !head) { say("You are not on the list. The owner of the server can add you: /ver add <name>"); return; }
            if (what == "auto") { say(Sync?.Call("SyncAuto") as string ?? "Sync.cs is missing on this server, /ver update brings it."); return; }
            if (what == "push" || what == "update" && !shared && (args.Length == 1 || args[1].ToLowerInvariant() == "force")) { Share(what == "push", args.Length > 1 && args[1].ToLowerInvariant() == "force", by, say); return; }
            if (_busy) { say("Already working on it, a moment ..."); return; }
            if (what == "back") { Back(say); return; }
            Ask(what == "update" ? 0f : 2f, say, state =>
            {
                List<string> old = Old(state), missing = Missing(state);
                string head1 = "GitHub: " + state.Commit.Substring(0, 7) + " from " + state.Date;
                if (old.Count + missing.Count == 0) { say("<color=#40ff40>Everything is up to date</color>, " + state.Files.Count + " plugins. " + head1); return; }
                if (what == "update") { Update(state, old.Concat(missing).ToList(), say); return; }
                say("<color=#ffb040>Not the same as on GitHub</color>. " + head1 +
                    (old.Count > 0 ? "\nDifferent: " + Names(old) : "") + (missing.Count > 0 ? "\nMissing: " + Names(missing) : "") +
                    (head ? "\n/ver update copies them from GitHub. The plugins restart, so not in the middle of a match." : ""));
            });
        }

        // Bases, modules and map data: Sync.cs. An update brings them first, the plugins after that restart everything
        [PluginReference] private Oxide.Core.Plugins.Plugin Sync;

        private object SyncMay(ulong id) => May(id);

        private void Share(bool push, bool force, ulong by, Action<string> say)
        {
            Action plugins = () => Run(new[] { "update" }, by, say, true);
            if (_busy) { say("Already working on it, a moment ..."); return; }
            if (Sync == null) { if (push) say("Sync.cs is missing on this server, /ver update brings it."); else plugins(); return; }
            Action<bool> done = ok =>
            {
                _busy = false;
                if (push || !ok) return;
                _asked = DateTime.UtcNow.AddSeconds(5);     // the same commit again, without asking GitHub again
                plugins();
            };
            Action<string> start = commit =>
            {
                _busy = true;
                if ((push ? Sync?.Call("SyncPush", by, force, say, done) : Sync?.Call("SyncUpdate", by, commit, force, say, done)) != null) return;
                say("Bases, modules and map data: not possible right now, see the log of the server.");
                done(true);
            };
            if (push) start(null); else Ask(0f, say, state => start(state.Commit));
        }

        private static string Names(IEnumerable<string> files) => string.Join(", ", files.OrderBy(f => f).Select(f => Path.GetFileNameWithoutExtension(f)).ToArray());

        // the newest commit and its plugins; GitHub allows 60 questions an hour, so an answer is used again for some minutes
        private void Ask(float minutes, Action<string> say, Action<State> then)
        {
            if (_state != null && (DateTime.UtcNow - _asked).TotalMinutes < minutes) { then(_state); return; }
            _busy = true;
            Get("https://api.github.com/repos/" + Repo + "/commits/main", say, commit =>
            {
                var c = JObject.Parse(commit);
                var state = new State { Commit = (string)c["sha"], Date = c["commit"]["committer"]["date"].ToObject<DateTime>().ToLocalTime().ToString("yyyy-MM-dd HH:mm") };
                Get("https://api.github.com/repos/" + Repo + "/git/trees/" + state.Commit + ":plugins", say, tree =>
                {
                    foreach (var file in JObject.Parse(tree)["tree"])
                        if (Regex.IsMatch((string)file["path"], @"^\w+\.cs$")) state.Files[(string)file["path"]] = (string)file["sha"];
                    _state = state;
                    _asked = DateTime.UtcNow;
                    _busy = false;
                    then(state);
                });
            });
        }

        // everything is downloaded and checked first, then written: half an update is worse than none
        private void Update(State state, List<string> files, Action<string> say)
        {
            _busy = true;
            say("Downloading " + files.Count + " plugins ...");
            var got = new Dictionary<string, byte[]>();
            Action<int> next = null;
            next = i =>
            {
                if (i < files.Count)
                {
                    string file = files[i];
                    Get("https://raw.githubusercontent.com/" + Repo + "/" + state.Commit + "/plugins/" + file, say, body =>
                    {
                        var data = new[] { Encoding.UTF8.GetBytes(body), new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(body)).ToArray() }.FirstOrDefault(d => Same(d, state.Files[file]));
                        if (data == null) { _busy = false; say(file + " arrived damaged, nothing was changed. Try again."); return; }
                        got[file] = data;
                        next(i + 1);
                    });
                    return;
                }
                string backup = Path.Combine(Backups, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
                Directory.CreateDirectory(backup);
                foreach (var file in got.Keys) if (File.Exists(Path.Combine(Folder, file))) File.Copy(Path.Combine(Folder, file), Path.Combine(backup, file));
                _busy = false;
                say("<color=#40ff40>Updated to " + state.Commit.Substring(0, 7) + "</color>: " + Names(got.Keys) + ". They restart now, this takes up to a minute. /ver back undoes it.");
                Write(got);
            };
            next(0);
        }

        private void Back(Action<string> say)
        {
            var last = Directory.Exists(Backups) ? Directory.GetDirectories(Backups).Where(d => !d.EndsWith("_used")).OrderBy(d => d).LastOrDefault() : null;
            if (last == null) { say("There is no update to undo."); return; }
            var files = Directory.GetFiles(last, "*.cs").ToDictionary(f => Path.GetFileName(f), f => File.ReadAllBytes(f));
            Directory.Move(last, last + "_used");
            say("The plugins from before the update of " + Path.GetFileName(last) + " are back: " + Names(files.Keys) + ". New ones from the update stay.");
            Write(files);
        }

        // what the others need comes first, this plugin last
        private static void Write(Dictionary<string, byte[]> files)
        {
            foreach (var file in files.OrderBy(f => f.Key == "UiAssets.cs" ? 0 : f.Key == "UiKit.cs" ? 1 : f.Key == "Ver.cs" ? 3 : 2)) File.WriteAllBytes(Path.Combine(Folder, file.Key), file.Value);
        }

        private void Get(string url, Action<string> say, Action<string> then)
        {
            webrequest.Enqueue(url, null, (code, body) =>
            {
                try
                {
                    if (code == 200 && !string.IsNullOrEmpty(body)) { then(body); return; }
                    say(code == 403 || code == 429 ? "GitHub wants a break, try again in an hour. Nothing was changed." : "GitHub does not answer (" + code + "). Nothing was changed.");
                }
                catch (Exception e) { PrintWarning("ver: " + e); say("That did not work, see the log of the server."); }
                _busy = false;
            }, this, RequestMethod.GET, Headers, 30f);
        }

        // RCON: who may do what; the list is as before afterwards
        [ConsoleCommand("ver.test")]
        private void CcTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            const ulong friend = 76561199999999003UL, given = 76561199999999002UL;
            var before = new Dictionary<ulong, string>(_list);
            var bad = new List<string>();
            string said = "";
            Action<ulong, string, string> want = (by, words, part) => { said = ""; Run(words.Split(' '), by, t => said += t); if (!said.Contains(part)) bad.Add(words + ": " + said); };
            try
            {
                ServerUsers.Set(given, ServerUsers.UserGroup.Owner, "TestGiven", "giveadmin by TestOwner", -1L);
                want(friend, "update", "not on the list");
                want(given, "update", "not on the list");
                want(friend, "push", "not on the list");
                want(given, "push force", "not on the list");
                want(friend, "auto", "not on the list");
                want(friend, "add " + friend, "Only the owner");
                want(0, "add " + friend, "may use");
                if (!May(friend)) bad.Add("friend may not after add");
                want(friend, "add " + given, "Only the owner");
                want(0, "remove " + friend, "not update any more");
                if (May(friend)) bad.Add("friend still may after remove");
            }
            finally { ServerUsers.Remove(given); _list = before; Interface.Oxide.DataFileSystem.WriteObject("Ver_List", _list); }
            Puts("ver.test: " + (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad.ToArray())));
        }

        // RCON: the lines players see by themselves
        [ConsoleCommand("ver.auto")]
        private void CcAuto(ConsoleSystem.Arg arg)
        {
            if (arg.Connection == null) Ask(9f, text => Puts(text), state => Puts(Short(state, null)));
        }

        // the hash git gives a file; Windows line ends count as the same file
        private static bool Same(byte[] data, string hash) => Hash(data) == hash || Hash(data.Where((b, i) => b != 13 || i + 1 >= data.Length || data[i + 1] != 10).ToArray()) == hash;

        private static string Hash(byte[] data)
        {
            using (var sha = SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.ASCII.GetBytes("blob " + data.Length + "\0").Concat(data).ToArray())).Replace("-", "").ToLowerInvariant();
        }
    }
}
