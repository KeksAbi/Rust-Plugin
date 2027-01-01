using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Oxide.Core;
using Oxide.Core.Libraries;

namespace Oxide.Plugins
{
    [Info("Ver", "Alex", "1.2.0")]
    [Description("/git compares the plugins of this server with GitHub, /git update [feature] copies them from there, /git back undoes that")]
    public class Ver : RustPlugin
    {
        private const string Repo = "KeksAbi/Rust-Plugin";
        private static readonly Dictionary<string, string> Headers = new Dictionary<string, string> { { "User-Agent", "rust-server-plugin" } };

        private class State { public string Commit, Date; public Dictionary<string, string> Files = new Dictionary<string, string>(); }   // main: file name -> git hash

        // One feature = one branch feature/<name>. Its Files are only what it changed since Base, the main it was cut from; null = it removes the file.
        private class Feature
        {
            public string Name, Commit, Base, Author;
            public bool Done;           // all of it is in main
            public Dictionary<string, string> Files = new Dictionary<string, string>();
            public Handoff Hand;
        }

        // handoffs/<name>.json, written by tools/handoff.ps1: valid for exactly this main and these plugin files
        private class Handoff
        {
            public string Feature, Author, Main;
            public Dictionary<string, string> Files = new Dictionary<string, string>();
            public List<Other> With = new List<Other>();
        }
        private class Other { public string Feature; public bool Contains; public Dictionary<string, string> Files = new Dictionary<string, string>(); }

        // what this server runs: a commit of main and features on top, the last one wins
        private class Installed : State { public List<Feature> Features = new List<Feature>(); }

        private class Link { public bool Newer; public List<string> Changed = new List<string>(); }       // the main of a feature seen from the main of the server
        private class Clash { public string Who; public List<string> Files; public bool Same; }
        private class Plan
        {
            public string No;                                   // not possible at all, and why
            public bool Up;                                     // main moves too
            public Feature Want;
            public Installed After, Take;                       // everything together; without those it collides with (/git 2)
            public List<Clash> Clashes = new List<Clash>();
            public List<string> Notes = new List<string>();
        }

        private State _state;
        private Dictionary<string, string> _heads = new Dictionary<string, string>();       // open features: name -> commit
        private readonly Dictionary<string, Feature> _features = new Dictionary<string, Feature>();     // commit|main; a commit never changes, so neither does the answer
        private readonly Dictionary<string, Link> _links = new Dictionary<string, Link>();              // base|main of the server
        private readonly Queue<DateTime> _calls = new Queue<DateTime>();
        private Installed _now;
        private Plan _offer;
        private DateTime _asked, _offered;
        private bool _busy;

        private string _root;                       // only ver.test: another folder and a GitHub made up
        private Func<string, string> _fake;
        private string Folder => _root ?? Interface.Oxide.PluginDirectory;
        private string DataFolder => _root ?? Interface.Oxide.DataDirectory;
        private string Backups => Path.Combine(DataFolder, "Ver_Backup");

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

        private int Differs(State state) { var has = Disk(); return Target(state, _now).Count(f => !has(f.Key, f.Value)); }

        private string Short(State state, BasePlayer player)
        {
            int n = Differs(state);
            string on = " (" + state.Commit.Substring(0, 7) + ", " + state.Date + (_now != null && _now.Features.Count > 0 ? ", with " + string.Join(", ", _now.Features.Select(f => f.Name).ToArray()) : "") + ")";
            return n == 0 ? "<color=#40ff40>Plugins up to date</color>" + on
                : "<color=#ffb040>" + n + (n == 1 ? " plugin is" : " plugins are") + " not the same as on GitHub</color>" + on + ". /git shows which" + (player != null && May(player.userID) ? ", /git update copies them." : ".");
        }

        [ChatCommand("git")]
        private void CmdVer(BasePlayer player, string command, string[] args) =>
            Run(args, player.userID, text => { if (player != null && player.IsConnected) SendReply(player, text); });

        // RCON or server window: the same words without the slash
        [ConsoleCommand("git")]
        private void CcVer(ConsoleSystem.Arg arg)
        {
            if (arg.Connection == null) Run(arg.FullString.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), 0, text => Puts(Regex.Replace(text, "</?color.*?>", "")));
        }

        // Updating runs code from the internet on this machine: only the owner from users.cfg (not those who got admin from
        // /admin give) and whoever he put on the list. The list stays on the server, data/Ver_List.json: id -> name
        private Dictionary<ulong, string> _list = new Dictionary<ulong, string>();

        private void Init()
        {
            _list = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, string>>("Ver_List") ?? new Dictionary<ulong, string>();
            try { if (File.Exists(StateFile)) _now = JsonConvert.DeserializeObject<Installed>(File.ReadAllText(StateFile)); }
            catch (Exception e) { PrintWarning("ver: Ver_State.json is not readable, /git update makes a new one: " + e.Message); }
        }

        private bool May(ulong id) => id == 0 || IsHead(id) || _list.ContainsKey(id);      // 0 = RCON

        private void List(string what, string who, Action<string> say)
        {
            if (what == "list") { say("May update: the owner of the server" + string.Concat(_list.Values.Select(n => ", " + n).ToArray())); return; }
            if (who == "") { say("/git " + what + " <name or SteamID64>"); return; }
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
            say(hits[0].Value + (what == "add" ? " may use /git update now." : " may not update any more."));
        }

        private static bool IsHead(ulong id) => ServerUsers.Is(id, ServerUsers.UserGroup.Owner) && !(ServerUsers.Get(id).notes ?? "").StartsWith("giveadmin by");

        private void Run(string[] args, ulong by, Action<string> say, bool shared = false)
        {
            string what = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            bool head = May(by), all = what == "all";
            if (all) what = "";
            if (what == "add" || what == "remove" || what == "list")
            {
                if (what != "list" && by != 0 && !IsHead(by)) { say("Only the owner of the server changes the list."); return; }
                List(what, string.Join(" ", args.Skip(1).ToArray()).Trim(), say);
                return;
            }
            if (what != "" && what != "update" && what != "back" && what != "push" && what != "auto" && what != "confirm" && what != "1" && what != "2")
            {
                say("/git = compare with GitHub and show the open features, /git all = the same with every detail, /git update = bring bases, modules, map data and the plugins of main from there, /git update <feature> = one feature, /git push = send your bases and modules and the map data there, /git update force or /git push force = also what both sides changed, /git auto = bases and modules by themselves on or off, /git back = undo the last update, /git list, /git add <name>, /git remove <name> = who may update");
                return;
            }
            // his own bases and modules are everybody's business
            bool own = what == "push" || what == "update" && (args.Length == 1 || args[1].ToLowerInvariant() == "force");
            if (what != "" && !head && !(own && !shared)) { say("You are not on the list. The owner of the server can add you: /git add <name>"); return; }
            if (what == "auto") { say(Sync?.Call("SyncAuto") as string ?? "Sync.cs is missing on this server, /git update brings it."); return; }
            if (own && !shared) { Share(what == "push", args.Length > 1 && args[1].ToLowerInvariant() == "force", by, say); return; }
            if (_busy) { say("Already working on it, a moment ..."); return; }
            try
            {
                if (what == "back") Back(say);
                else if (what == "") Ask(head ? 1f : 9f, say, state => Load(state, _heads.Keys, say, () => Show(state, head, all, say)));
                else if (what != "update") Choose(what, say);
                else
                {
                    _offer = null;
                    string name = args.Length > 1 ? Regex.Replace(args[1].ToLowerInvariant(), "^feature/", "") : null;
                    if (name == "main") name = null;
                    Ask(0f, say, state =>
                    {
                        name = name == null ? null : _heads.Keys.FirstOrDefault(n => n.ToLowerInvariant() == name) ?? "";
                        if (name == "") { say("There is no feature '" + Clean(args[1]) + "' on GitHub. " + (_heads.Count == 0 ? "None is open." : "Open: " + string.Join(", ", _heads.Keys.ToArray()))); return; }
                        Load(state, name == null ? new string[0] : new[] { name }, say, () => Propose(state, name == null ? null : Head(name, state), say));
                    });
                }
            }
            catch (Exception e) { _busy = false; PrintWarning("ver: " + e); say("That did not work, see the log of the server."); }
        }

        // Bases, modules and map data: Sync.cs. An update brings them first, the plugins after that restart everything
        [PluginReference] private Oxide.Core.Plugins.Plugin Sync;

        private object SyncMay(ulong id) => May(id);

        private void Share(bool push, bool force, ulong by, Action<string> say)
        {
            Action plugins = () => Run(new[] { "update" }, by, say, true);
            if (_busy) { say("Already working on it, a moment ..."); return; }
            if (Sync == null || _fake != null) { if (push) say("Sync.cs is missing on this server, /git update brings it."); else plugins(); return; }
            Action<bool> done = ok =>
            {
                _busy = false;
                if (push || !ok || !May(by)) return;      // the plugins only for those on the list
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

        // short: what differs and one group per answer; all: author, versions, handoff and the files that collide
        private void Show(State state, bool head, bool all, Action<string> say)
        {
            const string green = "<color=#40ff40>", orange = "<color=#ffb040>", grey = "<color=#a0a0a0>", end = "</color>";
            var has = Disk();
            var target = Target(state, _now);
            var old = target.Where(f => has(f.Key, null) == false && !has(f.Key, f.Value)).Select(f => f.Key).ToList();
            var missing = target.Where(f => has(f.Key, null) && !has(f.Key, f.Value)).Select(f => f.Key).ToList();
            string text = old.Count + missing.Count == 0 ? green + "Everything is up to date" + end : orange + "Not the same as on GitHub" + end +
                (old.Count > 0 ? "\nDifferent: " + Names(old) : "") + (missing.Count > 0 ? "\nMissing: " + Names(missing) : "") +
                (head ? "\n" + grey + "/git update gets them, the plugins restart" + end : "");
            if (_now == null) text += "\nVersion of this server unknown" + (head ? ", /git update makes it known" : "");
            else if (_now.Commit != state.Commit) text += "\nGitHub has a newer main: " + state.Date;
            if (all) text += "\n" + grey + "GitHub:" + end + " " + Main(state) + ", " + state.Date + (_now == null ? "" : "\n" + grey + "This server:" + end + " " + Main(_now) + string.Concat(_now.Features.Select(f => " + " + Label(f)).ToArray()));

            var groups = new[] { green + "Installed", green + "Fits", orange + "Collides", orange + "Needs /git update first", grey + "Changes no plugin" }.Select(t => new { Title = t + end, Lines = new List<string>() }).ToArray();
            foreach (var f in _heads.Keys.OrderBy(n => n).Select(n => Head(n, state)).Where(f => f != null && !In(f, state)))
            {
                var plan = Decide(_now, state, f, LinkOf(f, state), g => In(g, state), has);
                int group = _now != null && _now.Features.Any(g => g.Commit == f.Commit) ? 0 : f.Files.Count == 0 ? 4 : plan.No != null ? 3 : plan.Clashes.Count > 0 ? 2 : 1;
                string line = f.Name;
                if (all)
                {
                    line += grey + " (" + f.Commit.Substring(0, 7) + ") by " + f.Author + ", for " + f.Base.Substring(0, 7) + (_now != null && f.Base == _now.Commit ? " (this server)" : f.Base == state.Commit ? " (newest main)" : "") +
                        ", " + (Signed(f) ? "handoff signed" : f.Hand != null ? "handoff outdated" : "no handoff") + end;
                    if (group == 1 && plan.Up) line += "\n   brings the newer main along";
                    if (group == 2) line += string.Concat(plan.Clashes.Select(c => "\n   " + Words(c, f)).ToArray());
                    if (group == 3) line += "\n   " + plan.No;
                }
                else if (group == 2) line += grey + " with " + string.Join(", ", plan.Clashes.Select(c => c.Who == null ? "the newer main" : c.Who == "" ? "changes by hand" : c.Who).ToArray()) + end;
                groups[group].Lines.Add(line);
            }
            // names alone share a line, everything with an explanation gets its own
            for (int i = 0; i < groups.Length; i++)
                if (groups[i].Lines.Count > 0)
                    text += "\n\n" + groups[i].Title + (all || i == 2 ? string.Concat(groups[i].Lines.Select(l => "\n- " + l).ToArray()) : ": " + string.Join(", ", groups[i].Lines.ToArray()));
            if (groups.Any(g => g.Lines.Count > 0)) text += "\n\n" + grey + (head ? "/git update <name> takes one" + (all ? "" : ", ") : "") + (all ? "" : "/git all shows details") + end;
            say(text);
        }

        private void Propose(State state, Feature want, Action<string> say)
        {
            if (want != null && In(want, state)) { say(want.Name + " is part of main already, /git update brings it."); return; }
            if (want != null && want.Files.Count == 0) { say(want.Name + " changes no plugin, there is nothing to copy."); return; }
            var plan = Decide(_now, state, want, want == null ? null : LinkOf(want, state), g => In(g, state), Disk());
            if (plan.No != null) { say(plan.No); return; }
            if (plan.Clashes.Count == 0) { Apply(plan, plan.After, say); return; }
            _offer = plan;
            _offered = DateTime.UtcNow;
            string name = want == null ? "main" : want.Name;
            var off = plan.After.Features.Where(g => !plan.Take.Features.Contains(g)).Select(g => g.Name).ToArray();
            bool both = plan.Clashes.All(c => !c.Same);
            string text = "<color=#ff5040>Warning, no merge handoff.</color> Nothing was copied." + string.Concat(plan.Clashes.Select(c => "\n- " + Words(c, want)).ToArray()) + string.Concat(plan.Notes.Select(n => "\n" + n).ToArray()) +
                (want != null && want.Hand != null && !Signed(want) ? "\nThe handoff of " + name + " is outdated, it was changed or merged after signing." : "");
            text += both ? "\n/git confirm = take both. They are different files, but nobody checked them together."
                : "\nBoth is not possible: a plugin is copied as a whole file, so one deletes the work of the other. For both an AI has to merge them and sign the handoff (AI_PLEASE_READ_THIS.md on GitHub).";
            text += "\n/git 1 = everything stays as it is now";
            if (!both || off.Length > 0) text += "\n/git 2 = " + name + (off.Length > 0 ? ", and " + string.Join(", ", off) + " comes off" : ", what the server has in these files is lost");
            say(text);
        }

        private void Choose(string what, Action<string> say)
        {
            var plan = _offer;
            if (plan == null || (DateTime.UtcNow - _offered).TotalMinutes > 10) { say("There is nothing to choose. First /git update or /git update <feature>."); return; }
            if (what == "confirm" && plan.Clashes.Any(c => c.Same)) { say("Both is not possible, they changed the same file. /git 1 or /git 2, or merge them and sign the handoff."); return; }
            _offer = null;
            if (what == "1") say("Everything stays as it is, nothing was changed.");
            else Apply(plan, what == "2" ? plan.Take : plan.After, say);
        }

        // ---- What goes together. No network and no files in here, ver.test plays it through. ----

        // has(file, hash): is this the content on the server now; hash null = the file is not there
        private static Plan Decide(Installed now, State main, Feature want, Link link, Func<Feature, bool> done, Func<string, string, bool> has)
        {
            var plan = new Plan { Want = want, Up = want == null || link != null && link.Newer };
            if (now == null && want != null) { plan.No = "the version of this server is unknown (plugins copied by hand?), first /git update"; return plan; }
            if (want != null && link == null) { plan.No = "GitHub does not know how its version compares to this server, first /git update"; return plan; }
            if (want != null && link.Newer && want.Base != main.Commit) { plan.No = "made for a newer version than this server has, first /git update"; return plan; }
            State from = plan.Up ? main : now;
            Func<Installed> start = () => new Installed { Commit = from.Commit, Date = from.Date, Files = from.Files };
            plan.After = start();
            plan.Take = start();
            // what main changed under the installed features
            var moved = plan.Up && now != null ? now.Files.Keys.Union(main.Files.Keys).Where(f => Get(now.Files, f) != Get(main.Files, f)).ToList() : new List<string>();
            foreach (var g in now == null ? new List<Feature>() : now.Features)
            {
                if (want != null && g.Name == want.Name) continue;
                if (plan.Up && done(g)) { plan.Notes.Add(g.Name + " is part of main now."); continue; }
                var signed = want != null && Signed(want) ? want.Hand.With.FirstOrDefault(o => o != null && o.Feature == g.Name) : null;
                bool covers = signed != null && Equal(signed.Files, g.Files);
                if (covers && signed.Contains) { plan.Notes.Add(g.Name + " is part of " + want.Name + "."); continue; }
                if (signed != null && !covers) plan.Notes.Add("The handoff of " + want.Name + " is for another state of " + g.Name + ". Maybe /git update " + g.Name + " first helps.");
                var same = g.Files.Where(f => moved.Contains(f.Key) && Get(main.Files, f.Key) != f.Value || want != null && want.Files.ContainsKey(f.Key) && want.Files[f.Key] != f.Value).Select(f => f.Key).ToList();
                plan.After.Features.Add(g);
                if (same.Count > 0) plan.Clashes.Add(new Clash { Who = g.Name, Files = same, Same = true });
                else if (moved.Count > 0 && !covers) plan.Clashes.Add(new Clash { Who = g.Name, Files = moved });
                else plan.Take.Features.Add(g);
            }
            if (want == null) return plan;
            plan.After.Features.Add(want);
            plan.Take.Features.Add(want);
            if (!plan.Up && link.Changed.Count > 0)
            {
                var same = want.Files.Where(f => link.Changed.Contains(f.Key) && Get(now.Files, f.Key) != f.Value).Select(f => f.Key).ToList();
                plan.Clashes.Add(new Clash { Files = same.Count > 0 ? same : link.Changed, Same = same.Count > 0 });
            }
            var runs = Compose(now);
            var hand = want.Files.Where(f => !has(f.Key, f.Value) && !has(f.Key, runs.ContainsKey(f.Key) ? runs[f.Key][0] : null)).Select(f => f.Key).ToList();
            if (hand.Count > 0) plan.Clashes.Add(new Clash { Who = "", Files = hand, Same = true });
            return plan;
        }

        private static string Words(Clash clash, Feature want)
        {
            string files = Names(clash.Files), name = want == null ? "main" : want.Name;
            if (clash.Who == "") return files + " was changed by hand on this server, " + name + " changes it too";
            if (clash.Who == null) return name + " was made for an older version, since then main changed " + files + (clash.Same ? ", and so does " + name : "");
            return clash.Same ? name + " and " + clash.Who + " both changed " + files : clash.Who + " was made for an older version, the newer main changes " + files;
        }

        private static bool Signed(Feature f) => f.Hand != null && f.Hand.Feature == f.Name && f.Hand.Main == f.Base && Equal(f.Hand.Files, f.Files);
        private static bool Equal(Dictionary<string, string> a, Dictionary<string, string> b) => a.Count == b.Count && a.All(f => b.ContainsKey(f.Key) && b[f.Key] == f.Value);
        private static string Get(Dictionary<string, string> files, string file) { string hash; return files.TryGetValue(file, out hash) ? hash : null; }
        private static string Main(State state) => "main " + state.Commit.Substring(0, 7);
        private static string Label(Feature f) => f.Name + " (" + f.Commit.Substring(0, 7) + ")";
        private static string Clean(string text) => Regex.Replace(text ?? "", @"[<>\r\n]", "");

        // everything of this feature is in main, also when it was squashed
        private bool In(Feature f, State main)
        {
            Feature known;
            return _features.TryGetValue(f.Commit + "|" + main.Commit, out known) && known.Done || f.Files.Count > 0 && f.Files.All(x => Get(main.Files, x.Key) == x.Value);
        }

        // file -> git hash and the commit it is downloaded from
        private static Dictionary<string, string[]> Compose(Installed now)
        {
            var all = now.Files.ToDictionary(f => f.Key, f => new[] { f.Value, now.Commit });
            foreach (var feature in now.Features)
                foreach (var f in feature.Files) if (f.Value == null) all.Remove(f.Key); else all[f.Key] = new[] { f.Value, feature.Commit };
            return all;
        }

        // what should be here: the newest main, and the installed features where main did not change the file since
        private static Dictionary<string, string> Target(State main, Installed now)
        {
            var all = new Dictionary<string, string>(main.Files);
            if (now != null) foreach (var f in Compose(now).Where(f => f.Value[1] != now.Commit && Get(now.Files, f.Key) == Get(main.Files, f.Key))) all[f.Key] = f.Value[0];
            if (now != null) foreach (var f in now.Features.SelectMany(f => f.Files).Where(f => f.Value == null)) all.Remove(f.Key);
            return all;
        }

        // The file of the state is missing after the update from an older Ver.cs, and wrong after somebody copied plugins by hand: the plugins themselves count
        private static Installed Know(Installed now, State main, Func<string, string, bool> has)
        {
            bool all = main.Files.All(f => has(f.Key, f.Value));
            if (!all && (now == null || !Equal(now.Files, main.Files))) return now;
            if (now != null && !all) return new Installed { Commit = main.Commit, Date = main.Date, Files = main.Files, Features = now.Features };
            return new Installed { Commit = main.Commit, Date = main.Date, Files = main.Files, Features = now == null ? new List<Feature>() : now.Features.Where(g => g.Files.Any(f => Get(main.Files, f.Key) != f.Value) && g.Files.All(f => has(f.Key, f.Value))).ToList() };
        }

        // ---- GitHub ----

        private static string Names(IEnumerable<string> files) => string.Join(", ", files.OrderBy(f => f).Select(f => Path.GetFileNameWithoutExtension(f)).ToArray());

        private const string Api = "https://api.github.com/repos/" + Repo, Raw = "https://raw.githubusercontent.com/" + Repo + "/";

        // The newest commit of every branch in one question; the plugins of main only when it moved. GitHub allows 60 questions an hour, so an answer is used again for some minutes
        private void Ask(float minutes, Action<string> say, Action<State> then)
        {
            Action<State> known = state =>
            {
                _busy = false;
                var now = Know(_now, state, Disk());
                if (now != _now && (_now == null || now.Commit != _now.Commit || now.Features.Count != _now.Features.Count)) Save(now);
                then(state);
            };
            if (_state != null && (DateTime.UtcNow - _asked).TotalMinutes < minutes) { known(_state); return; }
            _busy = true;
            Get(Api + "/git/matching-refs/heads/", say, refs =>
            {
                var heads = JArray.Parse(refs).ToDictionary(r => ((string)r["ref"]).Substring("refs/heads/".Length), r => (string)r["object"]["sha"]);
                string sha = heads["main"];
                _heads = heads.Where(h => Regex.IsMatch(h.Key, @"^feature/[\w-][\w.-]*$")).ToDictionary(h => h.Key.Substring(8), h => h.Value);
                _asked = DateTime.UtcNow;
                if (_state != null && _state.Commit == sha) { known(_state); return; }
                Get(Api + "/commits/" + sha, say, commit =>
                {
                    var state = new State { Commit = sha, Date = JObject.Parse(commit)["commit"]["committer"]["date"].ToObject<DateTime>().ToLocalTime().ToString("yyyy-MM-dd HH:mm") };
                    Get(Api + "/git/trees/" + sha + ":plugins", say, tree =>
                    {
                        foreach (var file in JObject.Parse(tree)["tree"])
                            if (Regex.IsMatch((string)file["path"], @"^\w+\.cs$")) state.Files[(string)file["path"]] = (string)file["sha"];
                        _state = state;
                        known(state);
                    });
                });
            });
        }

        private Feature Head(string name, State main) { Feature f; string sha; return _heads.TryGetValue(name, out sha) && _features.TryGetValue(sha + "|" + main.Commit, out f) ? f : null; }

        private Link LinkOf(Feature f, State main)
        {
            Link link = null;
            if (_now == null) return null;
            if (f.Base == _now.Commit) return new Link();
            if (f.Base == main.Commit) return new Link { Newer = true };
            _links.TryGetValue(f.Base + "|" + _now.Commit, out link);
            return link;
        }

        // these features and the installed ones: what they changed, their handoff, and what main changed since; everything only once
        private void Load(State main, IEnumerable<string> names, Action<string> say, Action then)
        {
            var want = names.Concat(_now == null ? new string[0] : _now.Features.Select(f => f.Name).ToArray()).Where(n => _heads.ContainsKey(n)).Distinct().GroupBy(n => _heads[n]).ToDictionary(g => g.Key, g => g.First());
            if (_now != null) foreach (var f in _now.Features) want[f.Commit] = f.Name;
            var todo = want.Where(w => !_features.ContainsKey(w.Key + "|" + main.Commit)).ToList();
            if (_features.Count > 500) { _features.Clear(); todo = want.ToList(); }
            Action<int> next = null, link = null;
            _busy = true;
            next = i =>
            {
                if (i == todo.Count) { link(0); return; }
                string sha = todo[i].Key, name = todo[i].Value;
                Get(Api + "/compare/" + main.Commit + "..." + sha, say, body =>
                {
                    var c = JObject.Parse(body);
                    var f = new Feature { Name = name, Commit = sha, Base = (string)c["merge_base_commit"]["sha"], Done = (int)c["ahead_by"] == 0, Files = Changed(c) };
                    var last = c["commits"].LastOrDefault();
                    f.Author = last == null ? "?" : Clean((string)last["commit"]["author"]["name"]);
                    Get(Raw + sha + "/handoffs/" + name + ".json", say, hand =>
                    {
                        try
                        {
                            f.Hand = JsonConvert.DeserializeObject<Handoff>(hand.TrimStart('\uFEFF'));
                            if (f.Hand.Files == null || f.Hand.With == null || f.Hand.With.Any(o => o == null || o.Files == null)) f.Hand = new Handoff();
                            if (!string.IsNullOrEmpty(f.Hand.Author)) f.Author = Clean(f.Hand.Author);
                        }
                        catch (Exception e) { f.Hand = new Handoff(); PrintWarning("ver: handoff of " + name + " is not readable: " + e.Message); }
                        _features[sha + "|" + main.Commit] = f;
                        next(i + 1);
                    }, () => { _features[sha + "|" + main.Commit] = f; next(i + 1); });
                }, () => next(i + 1));      // an installed commit that is gone from GitHub
            };
            link = i =>
            {
                var bases = _now == null ? new List<string>() : want.Keys.Select(k => { Feature f; return _features.TryGetValue(k + "|" + main.Commit, out f) && !f.Done ? f.Base : null; })
                    .Where(b => b != null && b != _now.Commit && b != main.Commit && !_links.ContainsKey(b + "|" + _now.Commit)).Distinct().ToList();
                if (bases.Count == 0 || i > want.Count) { _busy = false; then(); return; }
                string key = bases[0] + "|" + _now.Commit;
                Get(Api + "/compare/" + bases[0] + "..." + _now.Commit, say, body =>
                {
                    var c = JObject.Parse(body);
                    _links[key] = new Link { Newer = (string)c["status"] == "behind", Changed = Changed(c).Keys.ToList() };
                    link(i + 1);
                }, () => { _links[key] = null; link(i + 1); });
            };
            next(0);
        }

        // the plugins of a comparison: file -> new git hash, null = removed
        private static Dictionary<string, string> Changed(JObject compare)
        {
            var files = new Dictionary<string, string>();
            foreach (var file in compare["files"] ?? new JArray())
                foreach (var side in new[] { new[] { (string)file["previous_filename"], null }, new[] { (string)file["filename"], (string)file["status"] == "removed" ? null : (string)file["sha"] } })
                    if (side[0] != null && Regex.IsMatch(side[0], @"^plugins/\w+\.cs$")) files[side[0].Substring(8)] = side[1];
            return files;
        }

        // ---- Files ----

        // Everything is downloaded and checked first, then written: half an update is worse than none.
        // main writes whatever is different, a feature only its own files and those of a feature that comes off
        private void Apply(Plan plan, Installed after, Action<string> say)
        {
            var has = Disk();
            Dictionary<string, string[]> before = _now == null ? new Dictionary<string, string[]>() : Compose(_now), target = Compose(after);
            var files = target.Where(f => !has(f.Key, f.Value[0]) && (plan.Up || plan.Want.Files.ContainsKey(f.Key) || !before.ContainsKey(f.Key) || before[f.Key][0] != f.Value[0])).Select(f => f.Key).ToList();
            var gone = before.Where(f => !target.ContainsKey(f.Key) && !has(f.Key, null) && has(f.Key, f.Value[0])).Select(f => f.Key).ToList();
            string notes = string.Concat(plan.Notes.Where(n => n.Contains(" is part of ")).Select(n => " " + n).ToArray());
            string name = Main(after) + string.Concat(after.Features.Select(f => " + " + Label(f)).ToArray());
            if (files.Count + gone.Count == 0) { Save(after); say("<color=#40ff40>Everything is up to date</color>, " + target.Count + " plugins. This server: " + name + "." + notes); return; }
            _busy = true;
            if (files.Count > 0) say("Downloading " + files.Count + (files.Count == 1 ? " plugin ..." : " plugins ..."));
            var got = new Dictionary<string, byte[]>();
            Action<int> next = null;
            next = i =>
            {
                if (i < files.Count)
                {
                    string file = files[i];
                    Get(Raw + target[file][1] + "/plugins/" + file, say, body =>
                    {
                        var data = new[] { Encoding.UTF8.GetBytes(body), new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(body)).ToArray() }.FirstOrDefault(d => Same(d, target[file][0]));
                        if (data == null) { _busy = false; say(file + " arrived damaged, nothing was changed. Try again."); return; }
                        got[file] = data;
                        next(i + 1);
                    });
                    return;
                }
                _busy = false;
                foreach (var file in gone) got[file] = null;
                string backup = Path.Combine(Backups, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fffffff"));
                Directory.CreateDirectory(backup);
                foreach (var file in got.Keys) if (File.Exists(Path.Combine(Folder, file))) File.Copy(Path.Combine(Folder, file), Path.Combine(backup, file));
                File.WriteAllText(Path.Combine(backup, "state.json"), JsonConvert.SerializeObject(new Undo { Now = _now, Added = files.Where(f => has(f, null)).ToDictionary(f => f, f => target[f][0]) }));
                if (!Put(got, after, say)) { Directory.Move(backup, backup + "_used"); return; }
                say("<color=#40ff40>Updated</color>, this server runs " + name + " now. Changed: " + Names(files) + (gone.Count > 0 ? (files.Count > 0 ? "; " : "") + "removed: " + Names(gone) : "") + "." + notes + " They restart now, this takes up to a minute. /git back undoes it.");
            };
            next(0);
        }

        private class Undo { public Installed Now; public Dictionary<string, string> Added = new Dictionary<string, string>(); }

        private void Back(Action<string> say)
        {
            _offer = null;
            var last = Directory.Exists(Backups) ? Directory.GetDirectories(Backups).Where(d => !d.EndsWith("_used")).OrderBy(d => d, StringComparer.Ordinal).LastOrDefault() : null;
            if (last == null) { say("There is no update to undo."); return; }
            var files = Directory.GetFiles(last, "*.cs").ToDictionary(f => Path.GetFileName(f), f => File.ReadAllBytes(f));
            string state = Path.Combine(last, "state.json");
            var undo = File.Exists(state) ? JsonConvert.DeserializeObject<Undo>(File.ReadAllText(state)) : new Undo();     // a backup of an older Ver.cs has no state
            var has = Disk();
            var added = undo.Added.Where(f => has(f.Key, f.Value)).Select(f => f.Key).ToList();
            foreach (var file in added) files[file] = null;
            if (!Put(files, undo.Now, say)) return;
            Directory.Move(last, last + "_used");
            var names = Names(files.Where(f => f.Value != null).Select(f => f.Key));
            say("The plugins from before the update of " + Path.GetFileName(last).Substring(0, 19) + " are back" + (names != "" ? ": " + names : "") + "." + (added.Count > 0 ? " Removed again: " + Names(added) + "." : "") +
                (undo.Now != null ? " This server: " + Main(undo.Now) + string.Concat(undo.Now.Features.Select(f => " + " + Label(f)).ToArray()) + "." : ""));
        }

        // The state first, because this plugin restarts itself; then what the others need, this plugin last. null = delete. Everything or nothing.
        private bool Put(Dictionary<string, byte[]> files, Installed after, Action<string> say)
        {
            var was = _now;
            var old = files.Keys.ToDictionary(f => f, f => File.Exists(Path.Combine(Folder, f)) ? File.ReadAllBytes(Path.Combine(Folder, f)) : null);
            try
            {
                Save(after);
                foreach (var file in files.OrderBy(f => f.Key == "UiAssets.cs" ? 0 : f.Key == "UiKit.cs" ? 1 : f.Key == "Ver.cs" ? 3 : 2)) Set(file.Key, file.Value);
                return true;
            }
            catch (Exception e)
            {
                PrintWarning("ver: " + e);
                foreach (var file in old) try { Set(file.Key, file.Value); } catch (Exception x) { PrintWarning("ver: " + file.Key + ": " + x.Message); }
                Save(was);
                say("The files could not be written, the old ones are back. See the log of the server.");
                return false;
            }
        }

        private void Set(string file, byte[] data)
        {
            string path = Path.Combine(Folder, file);
            if (data != null) File.WriteAllBytes(path, data); else if (File.Exists(path)) File.Delete(path);
        }

        private string StateFile => Path.Combine(DataFolder, "Ver_State.json");

        private void Save(Installed now)
        {
            _now = now;
            if (now == null) { File.Delete(StateFile); return; }
            File.WriteAllText(StateFile + ".new", JsonConvert.SerializeObject(now, Formatting.Indented));
            File.Delete(StateFile);
            File.Move(StateFile + ".new", StateFile);
        }

        // reads each plugin once
        private Func<string, string, bool> Disk()
        {
            var seen = new Dictionary<string, string[]>();
            string folder = Folder;
            return (file, hash) =>
            {
                string[] on;
                if (!seen.TryGetValue(file, out on))
                {
                    byte[] data = File.Exists(Path.Combine(folder, file)) ? File.ReadAllBytes(Path.Combine(folder, file)) : null;
                    seen[file] = on = data == null ? new string[0] : new[] { Hash(data), Hash(Unix(data)) };
                }
                return hash == null ? on.Length == 0 : on.Contains(hash);
            };
        }

        private void Get(string url, Action<string> say, Action<string> then, Action missing = null)
        {
            if (url.StartsWith(Api))
            {
                while (_calls.Count > 0 && (DateTime.UtcNow - _calls.Peek()).TotalHours >= 1) _calls.Dequeue();
                if (_calls.Count >= 55 && _fake == null) { _busy = false; say("GitHub answers 60 questions an hour, try again in " + Math.Ceiling(60 - (DateTime.UtcNow - _calls.Peek()).TotalMinutes) + " minutes. Nothing was changed."); return; }
                if (_fake == null) _calls.Enqueue(DateTime.UtcNow);
            }
            Action<int, string> answer = (code, body) =>
            {
                try
                {
                    if (code == 200 && !string.IsNullOrEmpty(body)) { then(body); return; }
                    if (code == 404 && missing != null) { missing(); return; }
                    say(code == 403 || code == 429 ? "GitHub wants a break, try again in an hour. Nothing was changed." : "GitHub does not answer (" + code + "). Nothing was changed.");
                }
                catch (Exception e) { PrintWarning("ver: " + e); say("That did not work, see the log of the server."); }
                _busy = false;
            };
            if (_fake != null) { string body = _fake(url); answer(body == null ? 404 : 200, body); return; }
            webrequest.Enqueue(url, null, answer, this, RequestMethod.GET, Headers, 30f);
        }

        // RCON: who may do what, and updates against a GitHub made up in a folder of its own; everything is as before afterwards
        [ConsoleCommand("ver.test")]
        private void CcTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            const ulong friend = 76561199999999003UL, given = 76561199999999002UL;
            var before = new Dictionary<ulong, string>(_list);
            var sync = Sync;
            Sync = null;        // it would really send
            var bad = new List<string>();
            string said = "";
            Action<ulong, string, string> want = (by, words, part) => { said = ""; Run(words.Split(' '), by, t => said += t); if (!said.Contains(part)) bad.Add(words + ": " + said); };
            try
            {
                ServerUsers.Set(given, ServerUsers.UserGroup.Owner, "TestGiven", "giveadmin by TestOwner", -1L);
                want(friend, "update", "not on the list");
                want(given, "update", "not on the list");
                want(friend, "push", "Sync.cs");
                want(given, "push force", "Sync.cs");
                want(friend, "update some-feature", "not on the list");
                want(friend, "auto", "not on the list");
                want(friend, "add " + friend, "Only the owner");
                want(0, "add " + friend, "may use");
                if (!May(friend)) bad.Add("friend may not after add");
                want(friend, "add " + given, "Only the owner");
                want(0, "remove " + friend, "not update any more");
                if (May(friend)) bad.Add("friend still may after remove");
            }
            finally { Sync = sync; ServerUsers.Remove(given); _list = before; Interface.Oxide.DataFileSystem.WriteObject("Ver_List", _list); }
            Play(bad);
            Puts("ver.test: " + (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad.ToArray())));
        }

        // main is a row of versions, a feature stands on one of them; a plugin is just a word here
        private void Play(List<string> bad)
        {
            if (_busy) { bad.Add("busy, run it again"); return; }
            var mains = new List<Dictionary<string, string>> { new Dictionary<string, string> { { "A.cs", "a1" }, { "B.cs", "b1" }, { "C.cs", "c1" } } };
            var made = new Dictionary<string, KeyValuePair<int, Dictionary<string, string>>>();     // feature -> its main and all its plugins
            var hands = new Dictionary<string, string>();
            var merged = new HashSet<string>();
            string broken = null, said = "";
            Func<string, string> blob = text => text == null ? null : Hash(Encoding.UTF8.GetBytes(text)), id = name => Hash(Encoding.UTF8.GetBytes("commit " + name));
            Func<Dictionary<string, string>, Dictionary<string, string>, Dictionary<string, string>> diff = (a, b) => a.Keys.Union(b.Keys).Where(f => Get(a, f) != Get(b, f)).ToDictionary(f => f, f => blob(Get(b, f)));
            Func<string, Dictionary<string, string>> tree = sha => { int m = Enumerable.Range(0, mains.Count).FirstOrDefault(i => id("main" + i) == sha); var f = made.FirstOrDefault(x => id(x.Key) == sha); return f.Key != null ? f.Value.Value : mains[m]; };
            Action<string, int, string> feature = (name, on, change) =>
            {
                var files = new Dictionary<string, string>(mains[on]);
                foreach (var c in change.Split(' ')) if (c.EndsWith("=")) files.Remove(c[0] + ".cs"); else files[c[0] + ".cs"] = c.Substring(2);
                made[name] = new KeyValuePair<int, Dictionary<string, string>>(on, files);
            };
            Func<string, Dictionary<string, string>> own = name => diff(mains[made[name].Key], made[name].Value);
            Action<string, string, bool> sign = (name, with, contains) => hands[name] = JsonConvert.SerializeObject(new Handoff
            {
                Feature = name, Author = "<b>Tester", Main = id("main" + made[name].Key), Files = own(name),
                With = with.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(w => new Other { Feature = w, Contains = contains, Files = own(w) }).ToList()
            });
            var state = _state; var heads = _heads; var now = _now; var offer = _offer; var told = _asked;
            _root = Path.Combine(Interface.Oxide.DataDirectory, "Ver_Test");
            _fake = url =>
            {
                if (url.EndsWith("/matching-refs/heads/")) return JsonConvert.SerializeObject(new[] { "main" }.Concat(made.Keys).Select(n => new { @ref = "refs/heads/" + (n == "main" ? n : "feature/" + n), @object = new { sha = id(n == "main" ? "main" + (mains.Count - 1) : n) } }));
                if (url.Contains("/commits/")) return "{\"commit\":{\"committer\":{\"date\":\"2026-01-01T00:00:00Z\"}}}";
                if (url.Contains("/git/trees/")) return JsonConvert.SerializeObject(new { tree = tree(Regex.Match(url, "trees/(\\w+)").Groups[1].Value).Select(f => new { path = f.Key, sha = blob(f.Value) }) });
                var ends = Regex.Match(url, @"/compare/(\w+)\.\.\.(\w+)");
                if (ends.Success)
                {
                    string a = ends.Groups[1].Value, b = ends.Groups[2].Value;
                    var f = made.FirstOrDefault(x => id(x.Key) == b);
                    int ia = Enumerable.Range(0, mains.Count).First(i => id("main" + i) == a), ib = f.Key != null ? f.Value.Key : Enumerable.Range(0, mains.Count).First(i => id("main" + i) == b), on = Math.Min(ia, ib);
                    bool done = f.Key != null && merged.Contains(f.Key);
                    return JsonConvert.SerializeObject(new
                    {
                        status = f.Key != null ? "diverged" : ib < ia ? "behind" : "ahead", ahead_by = done || f.Key == null && ib <= ia ? 0 : 1, merge_base_commit = new { sha = done ? b : id("main" + on) },
                        commits = new[] { new { commit = new { author = new { name = "Tester" } } } },
                        files = done ? new Dictionary<string, string>().Select(x => new { filename = "", status = "", sha = "" }) : diff(mains[on], tree(b)).Select(x => new { filename = "plugins/" + x.Key, status = x.Value == null ? "removed" : "modified", sha = x.Value ?? "" })
                    });
                }
                var raw = Regex.Match(url, @"/(\w{40})/(plugins|handoffs)/([\w-]+\.\w+)$");
                string text;
                if (raw.Groups[2].Value == "handoffs") return hands.TryGetValue(raw.Groups[3].Value.Replace(".json", ""), out text) ? text : null;
                return raw.Groups[3].Value == broken ? "damaged" : Get(tree(raw.Groups[1].Value), raw.Groups[3].Value);
            };
            // words, a part of the answer, and what lies on the server afterwards
            Action<string, string, string> want = (words, part, disk) =>
            {
                said = "";
                Run(words.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), 0, t => said += t + "\n");
                string on = string.Join(" ", Directory.GetFiles(_root, "*.cs").OrderBy(f => f, StringComparer.Ordinal).Select(f => File.ReadAllText(f)).ToArray());
                if (!said.Contains(part) || on != disk || _busy) bad.Add("ver " + words + ": wanted '" + part + "' and " + disk + ", got " + on + ", " + said);
            };
            Action<string> runs = names => { string on = _now == null ? "?" : string.Join(" ", _now.Features.Select(f => f.Name).ToArray()); if (on != names) bad.Add("runs " + on + ", wanted " + names); };
            try
            {
                if (Directory.Exists(_root)) Directory.Delete(_root, true);
                Directory.CreateDirectory(_root);
                _state = null; _now = null; _heads = new Dictionary<string, string>(); _features.Clear(); _links.Clear();
                Action<string, string> put = (file, text) => File.WriteAllText(Path.Combine(_root, file + ".cs"), text);
                put("A", "a0"); put("B", "b1"); put("C", "c1");
                feature("one", 0, "A=a-one");
                feature("two", 0, "B=b-two");
                feature("three", 0, "A=a-three");
                feature("new", 0, "D=d-new");
                feature("both", 0, "A=a-both");
                want("update one", "version of this server is unknown", "a0 b1 c1");
                want("update nothing", "no feature 'nothing'", "a0 b1 c1");
                want("update", "Updated", "a1 b1 c1");                              // main as always
                _now = null;
                want("update", "up to date", "a1 b1 c1");                           // came here with an older Ver.cs: no state, but the files are those of main
                broken = "A.cs";
                want("update one", "arrived damaged", "a1 b1 c1"); runs("");
                broken = null;
                want("update one", "Updated", "a-one b1 c1");                       // nothing collides
                want("update Feature/Two", "Updated", "a-one b-two c1"); runs("one two");
                want("update", "up to date", "a-one b-two c1"); runs("one two");    // main takes nothing away
                want("", "Everything is up to date", "a-one b-two c1");
                want("update three", "Warning, no merge handoff", "a-one b-two c1");    // the same file twice
                want("", "- three<color=#a0a0a0> with one</color>", "a-one b-two c1");
                want("", "Installed</color>: one, two", "a-one b-two c1");
                want("", "Fits</color>: new", "a-one b-two c1");
                want("all", "three and one both changed A", "a-one b-two c1");
                want("confirm", "Both is not possible", "a-one b-two c1");
                want("1", "nothing was changed", "a-one b-two c1");
                want("2", "nothing to choose", "a-one b-two c1");
                want("update three", "one comes off", "a-one b-two c1");
                want("2", "Updated", "a-three b-two c1"); runs("two three");
                want("back", "are back", "a-one b-two c1"); runs("one two");
                want("update both", "Warning, no merge handoff", "a-one b-two c1");     // merged, but nobody signed
                sign("both", "one", false); hands["both"] = hands["both"].Replace(id("main0"), id("main9")); _features.Clear();
                want("update both", "Warning, no merge handoff", "a-one b-two c1");     // signed for another main
                want("all", "handoff outdated", "a-one b-two c1");
                sign("both", "one", true); _features.Clear();
                want("all", "both<color=#a0a0a0> (" + id("both").Substring(0, 7) + ") by bTester, for " + id("main0").Substring(0, 7) + " (this server), handoff signed", "a-one b-two c1");
                want("", "Fits</color>: both", "a-one b-two c1");
                want("update both", "one is part of both", "a-both b-two c1"); runs("two both");
                want("back", "are back", "a-one b-two c1"); runs("one two");
                put("A", "by hand");
                want("update three", "changed by hand", "by hand b-two c1");
                put("A", "a-one");

                mains.Add(new Dictionary<string, string>(mains[0])); mains[1]["C.cs"] = "c2";       // a newer main, another file
                want("update", "/git confirm", "a-one b-two c1");
                want("confirm", "Updated", "a-one b-two c2"); runs("one two");
                want("update new", "made for an older version", "a-one b-two c2");
                want("confirm", "Updated", "a-one b-two c2 d-new"); runs("one two new");
                want("back", "Removed again: D", "a-one b-two c2"); runs("one two");
                feature("less", 1, "C=");
                want("update less", "removed: C", "a-one b-two"); runs("one two less");
                want("", "up to date", "a-one b-two");
                want("back", "are back", "a-one b-two c2"); runs("one two");

                mains.Add(new Dictionary<string, string>(mains[1])); mains[2]["A.cs"] = "a3";       // a newer main, the same file as feature one
                want("update", "main and one both changed A", "a-one b-two c2");
                want("confirm", "Both is not possible", "a-one b-two c2");
                want("2", "Updated", "a3 b1 c2"); runs("");
                want("back", "are back", "a-one b-two c2"); runs("one two");
                feature("next", 2, "A=a-next");
                sign("next", "one", true); hands["next"] = hands["next"].Replace("\"With\":[", "\"With\":[" + JsonConvert.SerializeObject(new Other { Feature = "two", Files = own("two") }) + ",");
                want("update next", "Updated", "a-next b-two c2"); runs("two next");                // made for the newest main: brings it along

                mains.Add(new Dictionary<string, string>(mains[2])); mains[3]["A.cs"] = "a-next+"; mains[3]["B.cs"] = "b-two";      // merged: next with a change on top, two squashed
                merged.Add("next");
                want("update", "next is part of main now", "a-next+ b-two c2"); runs("");
                want("update two", "part of main already", "a-next+ b-two c2");
                want("update three", "main changed A", "a-next+ b-two c2");
            }
            catch (Exception e) { bad.Add(e.ToString()); }
            finally
            {
                try { Directory.Delete(_root, true); } catch { }
                _root = null; _fake = null; _busy = false; _features.Clear(); _links.Clear();
                _state = state; _heads = heads; _now = now; _offer = offer; _asked = told;
            }
        }

        // RCON: the lines players see by themselves
        [ConsoleCommand("ver.auto")]
        private void CcAuto(ConsoleSystem.Arg arg)
        {
            if (arg.Connection == null) Ask(9f, text => Puts(text), state => Puts(Short(state, null)));
        }

        // the hash git gives a file; Windows line ends count as the same file
        private static bool Same(byte[] data, string hash) => Hash(data) == hash || Hash(Unix(data)) == hash;
        private static byte[] Unix(byte[] data) => data.Where((b, i) => b != 13 || i + 1 >= data.Length || data[i + 1] != 10).ToArray();

        private static string Hash(byte[] data)
        {
            using (var sha = SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.ASCII.GetBytes("blob " + data.Length + "\0").Concat(data).ToArray())).Replace("-", "").ToLowerInvariant();
        }
    }
}
