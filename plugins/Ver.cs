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
    [Info("Ver", "Alex", "1.0.0")]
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

        private static string Short(State state, BasePlayer player)
        {
            int n = Differs(state);
            return n == 0 ? "<color=#40ff40>Plugins up to date</color> (" + state.Commit.Substring(0, 7) + ", " + state.Date + ")"
                : "<color=#ffb040>" + n + (n == 1 ? " plugin is" : " plugins are") + " not the same as on GitHub</color> (" + state.Commit.Substring(0, 7) + ", " + state.Date + "). /ver shows which" + (player != null && IsHead(player.userID) ? ", /ver update copies them." : ".");
        }

        [ChatCommand("ver")]
        private void CmdVer(BasePlayer player, string command, string[] args) =>
            Run(args.Length > 0 ? args[0].ToLowerInvariant() : "", IsHead(player.userID), text => { if (player != null && player.IsConnected) SendReply(player, text); });

        // RCON or server window: ver, ver update, ver back
        [ConsoleCommand("ver")]
        private void CcVer(ConsoleSystem.Arg arg)
        {
            if (arg.Connection == null) Run(arg.GetString(0, "").ToLowerInvariant(), true, text => Puts(Regex.Replace(text, "<.*?>", "")));
        }

        // Updating runs code from the internet on this machine: only the owner from users.cfg, not those who got admin from /admin give
        private static bool IsHead(ulong id) => ServerUsers.Is(id, ServerUsers.UserGroup.Owner) && !(ServerUsers.Get(id).notes ?? "").StartsWith("giveadmin by");

        private void Run(string what, bool head, Action<string> say)
        {
            if (what != "" && what != "update" && what != "back") { say("/ver = compare with GitHub, /ver update = copy the plugins from there, /ver back = undo the last update"); return; }
            if (what != "" && !head) { say("Only the owner of the server can do that."); return; }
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
