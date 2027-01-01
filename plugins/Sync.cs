using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;

namespace Oxide.Plugins
{
    [Info("Sync", "Alex", "1.0.0")]
    [Description("/git push brings own bases, modules and the map data to GitHub, /git update brings them here (called by Ver.cs); bases and modules also by themselves, /git auto switches that")]
    public class Sync : RustPlugin
    {
        [PluginReference] private Plugin BaseManager, Ver;

        private const string Repo = "KeksAbi/Rust-Plugin", Main = "refs/heads/main";
        private static readonly string[] DataFiles = { "LobbyWorld_Arenas.json", "MapForge_Plots.json" };

        // one server as seen by one player: everything the test replaces
        private class Side
        {
            public ulong Id;
            public Lazy<string> Folder;         // on GitHub his bases are in bases/<Folder>/; null = right in bases/, only the test
            public Func<string> Head;           // the newest commit right now
            public bool Personal;               // bases and modules too
            public string Url, Clone, Backup, Data, Map, MapFile;
            public Dictionary<string, string[]> Known = new Dictionary<string, string[]>();    // item -> hash of the content here and git hash on GitHub at the last sync
            public Func<Dictionary<string, string>> Export = () => new Dictionary<string, string>();
            public Func<string, string, bool, string> Import;
            public Func<string, string, string> Rename;                 // path, new name; null = done, else why not
            public Func<string, Dictionary<string, string>> Tree;       // commit -> path -> git hash
            public Func<string, string, byte[]> Fetch;                  // commit, path
            public Action Race;                 // only the test: somebody else is faster
        }

        private class Plan
        {
            public Dictionary<string, byte[]> Send = new Dictionary<string, byte[]>(), Take = new Dictionary<string, byte[]>();
            public Dictionary<string, string> Tree;
            public Dictionary<string, string> Free = new Dictionary<string, string>();      // taken although another one of this name is here: that one gets this name
            public List<string> Clash = new List<string>(), Other = new List<string>(), Done = new List<string>(), Notes = new List<string>();     // Other: waits for the other direction
            public Dictionary<string, string> State = new Dictionary<string, string>();     // of the clashes: both hashes
            public bool Again;      // something could not be taken right now
        }

        private class Problem : Exception { public Problem(string text) : base(text) { } }      // its text is for the player

        private bool _busy;
        private Action<bool> _done;
        private static volatile bool _gone;
        private static volatile Process _process;

        private void Init()
        {
            _gone = false;
            _on = Interface.Oxide.DataFileSystem.ExistsDatafile("Sync_Auto") ? Interface.Oxide.DataFileSystem.ReadObject<bool>("Sync_Auto") : AutoDefault;
        }

        private void OnServerInitialized() => timer.Once(20f, () => { foreach (var player in BasePlayer.activePlayerList) Look(player.userID, Newest); });

        // his bases from the other servers, a moment after he came in
        private void OnPlayerConnected(BasePlayer player)
        {
            ulong id = player.userID;
            timer.Once(12f, () => { _seen.Remove(id); if (BasePlayer.FindByID(id) != null) Look(id, Newest); });
        }

        private void Unload()
        {
            _gone = true;
            Kill(_process);
            _done?.Invoke(false);
        }

        // ---- called by Ver.cs, which has checked who may; done(false) = the plugin was unloaded meanwhile ----

        private object SyncPush(ulong id, bool force, Action<string> say, Action<bool> done) => Go(id, null, force, say, done);

        private object SyncUpdate(ulong id, string commit, bool force, Action<string> say, Action<bool> done) => Go(id, commit, force, say, done);

        private object Go(ulong id, string commit, bool force, Action<string> say, Action<bool> done)
        {
            if (commit != null && !IsHash(commit)) return null;
            if (_busy)
            {
                if (!_quiet || _next != null) return null;
                // only the automatic part is at work: right after it
                _done = done;
                _next = () => { if (Go(id, commit, force, say, done) == null) done(true); };
                return true;
            }
            var side = _fake ?? Here(id);
            if (_fake == null && !Trusted(id)) side.Map = side.MapFile = null;      // everybody has his own bases, the map belongs to the owner
            say(commit == null ? "Comparing with GitHub and sending ..." : "Comparing bases, modules and map data ...");
            Start(side, commit, force, say, done);
            return true;
        }

        // done null = by itself
        private void Start(Side side, string commit, bool force, Action<string> say, Action<bool> done)
        {
            var local = Local(side);
            _busy = true;
            _quiet = done == null;
            _done = done;
            ServerMgr.Instance.StartCoroutine(Wait(Task.Run(() => commit == null ? Push(side, local, force) : Load(side, local, side.Head?.Invoke() ?? commit, force)), side, local, commit, force, say));
        }

        private IEnumerator Wait(Task<Plan> task, Side side, Dictionary<string, byte[]> local, string commit, bool force, Action<string> say)
        {
            while (!task.IsCompleted) yield return null;
            if (_gone) yield break;
            bool push = commit == null, quiet = _quiet;
            string wrong = null;
            try
            {
                var plan = task.GetAwaiter().GetResult();
                if (!push) Apply(side, local, plan, force);
                string text = quiet ? News(plan, push, side) : Words(plan, push, side);
                if (text != "") say(text);
                if (quiet && !push && !plan.Again) _seen[side.Id] = commit;
                if (quiet && !push && plan.Other.Any(IsOwn)) Changed(side.Id);       // never sent or changed only here
            }
            catch (Problem e) { wrong = "<color=#ff5040>" + e.Message + "</color>"; }
            catch (Exception e) { PrintWarning("sync: " + e); wrong = "Bases, modules and map data: that did not work, see the log of the server."; }
            // by itself: the same trouble is told once; looking for news comes again in 10 minutes and says nothing
            string told;
            if (wrong != null && (!quiet || push && (_fake != null || Trusted(side.Id)) && !(_failed.TryGetValue(side.Id, out told) && told == wrong))) say(quiet ? "Sending your bases to GitHub by itself: " + wrong : wrong);
            if (push) _failed[side.Id] = wrong;
            if (side != _fake) Interface.Oxide.DataFileSystem.WriteObject("Sync_State", side.Known);
            _busy = false;
            if (!quiet)
            {
                var done = _done;
                _done = null;
                done(true);         // also when this here failed: the plugins must come all the same
                if (!push && _fake == null) foreach (var player in BasePlayer.activePlayerList) if (player.userID != side.Id) _look.Enqueue(new KeyValuePair<ulong, string>(player.userID, commit));
            }
            var next = _next;
            _next = null;
            next?.Invoke();
            NextLook();
        }

        // ---- by itself: only bases and modules, of every player ----

        private const string Newest = "newest";

        private void Look(ulong id, string commit)
        {
            _look.Enqueue(new KeyValuePair<ulong, string>(id, commit));
            NextLook();
        }

        private void NextLook()
        {
            while (!_busy && _look.Count > 0) { var look = _look.Dequeue(); Auto(look.Key, look.Value); }
        }

        private bool Trusted(ulong id) => true.Equals(Ver?.Call("SyncMay", id));

        private const bool AutoDefault = true;
        private bool _on, _quiet;               // the switch; the running one was started by itself
        private float _delay = 20f;
        private Action _next;
        private Side _fake;                     // only sync.test: instead of the real server and GitHub, for everything
        private List<string> _heard;
        private static bool _importing;
        private readonly Dictionary<ulong, Timer> _waiting = new Dictionary<ulong, Timer>();
        private readonly Queue<KeyValuePair<ulong, string>> _look = new Queue<KeyValuePair<ulong, string>>();
        private readonly Dictionary<ulong, string> _seen = new Dictionary<ulong, string>(), _failed = new Dictionary<ulong, string>();      // player -> last commit he has; last trouble
        private readonly HashSet<string> _named = new HashSet<string>();        // what he was told already

        // from Ver.cs, /git auto
        private object SyncAuto()
        {
            _on = !_on;
            Interface.Oxide.DataFileSystem.WriteObject("Sync_Auto", _on);
            return _on ? "Automatic sync is on: the bases and modules of every player go to GitHub when he saves them, new ones from there come when he joins and every 10 minutes." : "Automatic sync is off. /git push and /git update still work.";
        }

        // from BaseManager: he saved something
        private void SyncChanged(BasePlayer player) { if (player != null) Changed(player.userID); }

        private void Changed(ulong id)
        {
            if (!_on || _importing) return;
            Timer old;
            if (_waiting.TryGetValue(id, out old)) old.Destroy();
            _waiting[id] = timer.Once(_delay, () =>
            {
                _waiting.Remove(id);
                if (_busy) Changed(id); else Auto(id, null);
            });
        }

        // from Ver.cs every 10 minutes: the newest commit
        private void SyncSeen(string commit)
        {
            if (!_on || !IsHash(commit)) return;
            _look.Clear();
            foreach (var player in BasePlayer.activePlayerList) _look.Enqueue(new KeyValuePair<ulong, string>(player.userID, commit));
            NextLook();
        }

        // commit null = to GitHub
        private void Auto(ulong id, string commit)
        {
            string seen;
            if (!_on || _busy || id == 0 || commit != null && _seen.TryGetValue(id, out seen) && seen == commit) return;
            var side = _fake ?? Here(id);
            if (!side.Personal) return;
            side.Map = side.MapFile = null;
            Start(side, commit, false, text => Tell(id, text), null);
        }

        private void Tell(ulong id, string text)
        {
            if (_heard != null) { _heard.Add(text); return; }
            var player = BasePlayer.FindByID(id);
            if (player != null && player.IsConnected) SendReply(player, text);
        }

        // one short line, the same trouble only once
        private string News(Plan plan, bool push, Side side)
        {
            var lines = new List<string>();
            if (plan.Done.Count > 0) lines.Add("<color=#40ff40>" + (push ? "On GitHub" : "From GitHub") + "</color>: " + Names(plan.Done));
            var clash = plan.Clash.Where(p => _named.Add(side.Id + "|" + p + "|" + plan.State[p] + (push ? "|push" : ""))).ToList();
            if (push && clash.RemoveAll(p => !plan.State[p].EndsWith("|") && !plan.State[p].StartsWith("|")) > 0)
            {
                _seen.Remove(side.Id);      // fetching keeps both
                _look.Enqueue(new KeyValuePair<ulong, string>(side.Id, Newest));
            }
            if (clash.Count > 0) lines.Add("<color=#ffb040>Different here and on GitHub, left alone</color>: " + Names(clash) + ". /git push force = yours, /git update force = the ones from GitHub");
            lines.AddRange(plan.Notes.Where(n => _named.Add(side.Id + "|" + n)));
            return string.Join("\n", lines.ToArray());
        }

        private static KeyValuePair<string, Dictionary<string, string>> _tree;     // the last answer: a commit never changes, and one question does for all players

        private Side Here(ulong id)
        {
            string data = Interface.Oxide.DataDirectory, url = ConVar.Server.levelurl ?? "";
            var player = id == 0 ? null : BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);     // he may leave right after saving
            Uri map;
            if (!Uri.TryCreate(url, UriKind.Absolute, out map)) map = null;
            string name = map == null ? "" : Path.GetFileNameWithoutExtension(map.LocalPath);
            var side = new Side
            {
                Id = id, Personal = player != null && BaseManager != null, Url = "https://github.com/" + Repo + ".git",
                Clone = Path.Combine(data, "Sync_Git"), Backup = Path.Combine(data, "Sync_Backup"), Data = data,
                Map = IsName(name) ? name : null, MapFile = IsName(name) && map.IsFile ? map.LocalPath : null,
                Known = (Interface.Oxide.DataFileSystem.ExistsDatafile("Sync_State") ? Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, string[]>>("Sync_State") : null) ?? new Dictionary<string, string[]>(),
            };
            side.Folder = _folders.GetOrAdd(id, x => new Lazy<string>(() => FolderOf(x)));
            side.Head = () =>
            {
                // the page git itself asks: not one of the 60 questions an hour
                var head = Regex.Match(Encoding.UTF8.GetString(Download("https://github.com/" + Repo + ".git/info/refs?service=git-upload-pack")), "([0-9a-f]{40}) " + Main + "\n");
                if (!head.Success) throw new Problem("GitHub does not answer. No base, module or map data was changed.");
                return head.Groups[1].Value;
            };
            side.Tree = commit =>
            {
                var last = _tree;
                if (last.Key == commit) return last.Value;
                var tree = JObject.Parse(Encoding.UTF8.GetString(Download("https://api.github.com/repos/" + Repo + "/git/trees/" + commit + "?recursive=1")));
                if ((bool)tree["truncated"]) throw new Problem("The list of files on GitHub is too long, nothing was changed.");
                var files = tree["tree"].Where(f => (string)f["type"] == "blob").ToDictionary(f => (string)f["path"], f => (string)f["sha"]);
                if (IsHash(commit)) _tree = new KeyValuePair<string, Dictionary<string, string>>(commit, files);
                return files;
            };
            side.Fetch = (commit, path) => Download("https://raw.githubusercontent.com/" + Repo + "/" + commit + "/" + Far(side, path));
            if (!side.Personal) return side;
            var own = BaseManager.Call("SyncExport", player) as Dictionary<string, string>;
            if (own == null) { side.Personal = false; return side; }        // an older BaseManager
            side.Export = () =>
            {
                var files = own ?? BaseManager?.Call("SyncExport", player) as Dictionary<string, string> ?? new Dictionary<string, string>();
                own = null;     // read just now, that does for the first time
                return files;
            };
            side.Import = (path, json, replace) => BaseManager == null || player == null || !player.IsConnected ? "you have left" : BaseManager.Call("SyncImport", player, path, json, replace) as string;
            side.Rename = (path, name) =>
            {
                if (BaseManager == null || player == null || !player.IsConnected) return "you have left";
                var done = BaseManager.Call("SyncRename", player, path, name);
                return true.Equals(done) ? null : done as string ?? "needs the newest BaseManager";
            };
            return side;
        }

        // from BaseManager, which looks for a name: has he something of this name on GitHub? Only what is known already, it must not wait
        private object SyncUsed(ulong id, string path)
        {
            Lazy<string> folder;
            var tree = _tree.Value;
            return tree != null && IsOwn(path) && _folders.TryGetValue(id, out folder) && folder.IsValueCreated && tree.ContainsKey(path.Insert(path.IndexOf('/') + 1, folder.Value + "/"));
        }

        // ---- what is here ----

        private static bool IsName(string name) => Regex.IsMatch(name ?? "", @"^[A-Za-z0-9_-]+\z");
        private static bool IsHash(string hash) => Regex.IsMatch(hash ?? "", @"^[0-9a-f]{40}\z");
        // autosave...: what stands on an island right now, every server has its own
        private static bool IsOwn(string path) => Regex.IsMatch(path, @"^(bases/(?!autosave[.-])|modules/)[A-Za-z0-9_-]+\.json\z");

        // Every player has a folder of his own on GitHub, two may both have a "build1". The repository is public, so its name is no SteamID64
        // and slow to compute: trying all SteamIDs takes years.
        private static readonly ConcurrentDictionary<ulong, Lazy<string>> _folders = new ConcurrentDictionary<ulong, Lazy<string>>();

        private static string FolderOf(ulong id)
        {
            using (var slow = new Rfc2898DeriveBytes(id.ToString(), Encoding.ASCII.GetBytes(Repo), 100000))
                return BitConverter.ToString(slow.GetBytes(10)).Replace("-", "").ToLowerInvariant();
        }

        // bases/x.json here is bases/<folder>/x.json there
        private static string Far(Side side, string path) => side.Folder != null && IsOwn(path) ? path.Insert(path.IndexOf('/') + 1, side.Folder.Value + "/") : path;

        // GitHub as this player sees it: his folder as if it was all there is
        private static Dictionary<string, string> Near(Side side, Dictionary<string, string> tree)
        {
            if (side.Folder == null) return tree;
            var near = new Dictionary<string, string>();
            string mine = "/" + side.Folder.Value + "/";
            foreach (var f in tree)
            {
                string path = f.Key.Replace(mine, "/");
                if (path != f.Key ? IsOwn(path) : !IsOwn(path)) near[path] = f.Value;
            }
            return near;
        }

        private const int MaxItems = 100, MaxSize = 5000000;        // of one player: anybody who joins can send

        private static string DataPath(Side side, string file) => "server-data/" + (side.Map == "lobby_v3" ? "" : side.Map + "/") + file;
        private static string MapPath(Side side) => side.MapFile == null ? null : "maps/" + side.Map + ".map";
        private static bool IsMine(Side side, string path) => side.Personal && IsOwn(path) || side.Map != null && (path == MapPath(side) || DataFiles.Any(f => path == DataPath(side, f)));
        private static string Key(Side side, string path) => IsOwn(path) ? side.Id + "|" + path : path;

        // everything but the map file, that one is big and read in the background
        private static Dictionary<string, byte[]> Local(Side side)
        {
            var all = side.Personal ? side.Export().ToDictionary(f => f.Key, f => Encoding.UTF8.GetBytes(f.Value)) : new Dictionary<string, byte[]>();
            if (side.Map != null)
                foreach (var file in DataFiles)
                    if (File.Exists(Path.Combine(side.Data, file))) all[DataPath(side, file)] = File.ReadAllBytes(Path.Combine(side.Data, file));
            return all;
        }

        private static string Hash(byte[] data)
        {
            using (var sha = SHA1.Create())
            {
                var head = Encoding.ASCII.GetBytes("blob " + data.Length + "\0");
                sha.TransformBlock(head, 0, head.Length, null, 0);
                sha.TransformFinalBlock(data, 0, data.Length);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        // the content without default values, order and whitespace: a plugin update with new fields is no change
        private static string Content(string path, byte[] data)
        {
            if (path.StartsWith("maps/")) return Hash(data);
            using (var reader = new JsonTextReader(new StreamReader(new MemoryStream(data))) { DateParseHandling = DateParseHandling.None })
                return Hash(Encoding.UTF8.GetBytes(Bare(JToken.ReadFrom(reader)).ToString(Formatting.None)));
        }

        private static JToken Bare(JToken t)
        {
            if (t is JArray) return new JArray(t.Children().Select(Bare));
            var o = t as JObject;
            return o == null ? t : new JObject(o.Properties().Select(p => new JProperty(p.Name, Bare(p.Value))).Where(p => !IsDefault(p.Value)).OrderBy(p => p.Name, StringComparer.Ordinal));
        }

        private static bool IsDefault(JToken t)
        {
            switch (t.Type)
            {
                case JTokenType.Null: return true;
                case JTokenType.Boolean: return !(bool)t;
                case JTokenType.Integer: case JTokenType.Float: return (double)t == 0;
                case JTokenType.String: return (string)t == "";
                default: return !t.HasValues;
            }
        }

        // ---- the comparison, the same for every item and both directions ----

        // here, there: hash now, null = does not exist; known: both at the last sync
        private static string Decide(string here, string there, string[] known)
        {
            if (here == null && there == null) return "";
            if (known == null) return here == null ? "take" : there == null ? "send" : "compare";
            bool changed = here != known[0], changedThere = there != known[1];
            if (!changed && !changedThere) return "";
            if (!changedThere) return here == null ? "" : "send";       // deleted here: it stays on GitHub and does not come back
            if (!changed) return there == null ? "" : "take";
            return here == null || there == null ? "clash" : "compare";
        }

        private static Plan Compare(Side side, Dictionary<string, byte[]> local, Dictionary<string, string> tree, Func<string, byte[]> fetch, bool push, bool force)
        {
            var plan = new Plan { Tree = tree };
            local = new Dictionary<string, byte[]>(local);
            if (side.MapFile != null && File.Exists(side.MapFile)) local[MapPath(side)] = File.ReadAllBytes(side.MapFile);
            foreach (var path in local.Keys.Union(tree.Keys.Where(p => IsMine(side, p))).OrderBy(p => p, StringComparer.Ordinal))
            {
                byte[] data, body = null;
                string there, here = null;
                string[] known;
                local.TryGetValue(path, out data);
                tree.TryGetValue(path, out there);
                side.Known.TryGetValue(Key(side, path), out known);
                if (!IsMine(side, path)) { plan.Notes.Add(path + " has a name that cannot be sent"); continue; }
                // names here do not know upper and lower case, GitHub does
                string twin = data == null ? local.Keys.FirstOrDefault(p => Twins(p, path)) : there == null ? tree.Keys.FirstOrDefault(p => Twins(p, path)) : null;
                if (twin != null) { if (data != null) plan.Notes.Add(path + " is called " + twin + " on GitHub, rename one of them"); continue; }
                try { if (data != null) here = Content(path, data); }
                catch (JsonException) { plan.Notes.Add(path + " cannot be read here"); continue; }

                if (push && data != null && IsOwn(path))
                {
                    if (data.Length > MaxSize) { plan.Notes.Add(path + " is too big for GitHub"); continue; }
                    if (there == null && tree.Keys.Count(IsOwn) + plan.Send.Keys.Count(p => IsOwn(p) && !tree.ContainsKey(p)) >= MaxItems) { plan.Notes.Add(path + " was not sent, " + MaxItems + " on GitHub are the most"); continue; }
                }

                string what = data != null && Hash(data) == there ? "same" : Decide(here, there, known);
                if (what == "compare")
                {
                    what = "clash";
                    if (!path.StartsWith("maps/"))
                        try { body = fetch(path); if (Content(path, body) == here) what = "same"; }
                        catch (JsonException) { }
                }
                if (what == "clash" && force) what = push ? (data == null ? "" : "send") : there == null ? "" : "take";
                // two different ones: the one here gets another name, so both stay
                if (what == "clash" && !push && data != null && there != null && IsOwn(path) && side.Rename != null)
                {
                    plan.Free[path] = FreeName(path, p => local.Keys.Concat(tree.Keys).Concat(plan.Free.Values).Contains(p, StringComparer.OrdinalIgnoreCase));
                    what = "take";
                }
                if (what == "same") side.Known[Key(side, path)] = new[] { here, there };
                else if (what == "clash") { plan.Clash.Add(path); plan.State[path] = here + "|" + there; }
                else if (what == "send" && push) plan.Send[path] = data;
                else if (what == "take" && !push) plan.Take[path] = body ?? fetch(path);
                else if (what != "") plan.Other.Add(path);
            }
            return plan;
        }

        // bases/build1.json -> bases/build1-2.json; a name has 24 characters at most
        private static string FreeName(string path, Func<string, bool> used)
        {
            string folder = path.Substring(0, path.IndexOf('/') + 1), name = Path.GetFileNameWithoutExtension(path), free;
            if (name.Length > 20) name = name.Substring(0, 20);
            int n = 2;
            while (used(free = folder + name + "-" + n + ".json")) n++;
            return free;
        }

        private static bool Twins(string a, string b) => a != b && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        // ---- from GitHub: only http, the PC may have no git ----

        // in the background; the map file is swapped here too
        private static Plan Load(Side side, Dictionary<string, byte[]> local, string commit, bool force)
        {
            var tree = Near(side, side.Tree(commit));
            var age = side.MapFile == null ? default(DateTime) : File.GetLastWriteTimeUtc(side.MapFile);
            var plan = Compare(side, local, tree, path =>
            {
                var body = side.Fetch(commit, path);
                if (Hash(body) != tree[path]) throw new Problem(path + " arrived damaged, no base, module or map data was changed. Try again.");
                return body;
            }, false, force);
            byte[] map;
            string mapPath = MapPath(side);
            if (_gone || mapPath == null || !plan.Take.TryGetValue(mapPath, out map)) return plan;
            plan.Take.Remove(mapPath);
            try
            {
                if (File.GetLastWriteTimeUtc(side.MapFile) != age) { plan.Notes.Add(mapPath + " was changed just now, left alone"); return plan; }
                Swap(side, side.MapFile, map);
                side.Known[mapPath] = new[] { Hash(map), tree[mapPath] };
                plan.Done.Add(mapPath);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { plan.Notes.Add(mapPath + " could not be replaced: " + e.Message); }
            return plan;
        }

        // on the main thread: the plugins get what was loaded
        private static void Apply(Side side, Dictionary<string, byte[]> local, Plan plan, bool force)
        {
            var now = Local(side);
            foreach (var item in plan.Take)
            {
                string path = item.Key, no = null, free;
                byte[] old, before;
                now.TryGetValue(path, out old);
                local.TryGetValue(path, out before);
                try
                {
                    string content = Content(path, item.Value);
                    if ((old == null) != (before == null) || old != null && !old.SequenceEqual(before)) no = "was changed just now, left alone";
                    else if (!IsOwn(path)) Swap(side, Path.Combine(side.Data, Path.GetFileName(path)), item.Value);
                    else if (plan.Free.TryGetValue(path, out free) && (no = side.Rename(path, Path.GetFileNameWithoutExtension(free))) != null) { }
                    else
                    {
                        if (free != null)
                        {
                            side.Known.Remove(Key(side, path));
                            plan.Notes.Add("Another " + Names(new[] { path }) + " was on GitHub. Both are here now, yours is called " + Path.GetFileNameWithoutExtension(free));
                            plan.Other.Add(free);
                            old = null;
                        }
                        if (old != null) Save(side, path.Replace('/', '_'), old);
                        _importing = true;      // no save of his: it must not go back to GitHub
                        try { no = side.Import(path, Encoding.UTF8.GetString(item.Value).TrimStart('\uFEFF'), old != null || force); }
                        finally { _importing = false; }
                    }
                    if (no == null) { side.Known[Key(side, path)] = new[] { content, plan.Tree[path] }; plan.Done.Add(path); }
                }
                catch (JsonException) { no = "cannot be read"; }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { no = "could not be replaced: " + e.Message; }
                if (no != null) { plan.Notes.Add(path + " " + no); plan.Again = true; }
            }
            // what the plugin made of it counts, it may write it in another way
            if (!plan.Done.Any(IsOwn)) return;
            now = Local(side);
            foreach (var path in plan.Done.Where(p => IsOwn(p) && now.ContainsKey(p))) side.Known[Key(side, path)][0] = Content(path, now[path]);
        }

        private static void Save(Side side, string name, byte[] data)
        {
            string folder = Path.Combine(side.Backup, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name), data);
        }

        private static void Swap(Side side, string file, byte[] data)
        {
            File.WriteAllBytes(file + ".new", data);
            if (!File.Exists(file)) { File.Move(file + ".new", file); return; }
            Save(side, Path.GetFileName(file), File.ReadAllBytes(file));
            File.Replace(file + ".new", file, null);
        }

        private class Web : WebClient
        {
            protected override WebRequest GetWebRequest(Uri uri)
            {
                var request = (HttpWebRequest)base.GetWebRequest(uri);
                request.UserAgent = "rust-server-plugin";
                request.Timeout = request.ReadWriteTimeout = 30000;
                return request;
            }
        }

        private static byte[] Download(string url)
        {
            if (_gone) throw new Problem("Stopped.");
            try { using (var web = new Web()) return web.DownloadData(url); }
            catch (WebException e)
            {
                int code = e.Response is HttpWebResponse ? (int)((HttpWebResponse)e.Response).StatusCode : 0;
                throw new Problem((code == 403 || code == 429 ? "GitHub wants a break, try again in an hour." : "GitHub does not answer (" + (code == 0 ? e.Status.ToString() : code.ToString()) + ").") + " No base, module or map data was changed.");
            }
        }

        // ---- to GitHub: git with the login of this PC, in a clone of its own without the contents of the files ----

        private static Plan Push(Side side, Dictionary<string, byte[]> local, bool force)
        {
            for (int attempt = 0; ; attempt++)
            {
                Refresh(side);
                string head = Line(side, "rev-parse " + Main);
                var tree = new Dictionary<string, string>();
                foreach (var line in Text(side, "ls-tree -r -z " + head).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
                    tree[line.Substring(line.IndexOf('\t') + 1)] = line.Split('\t')[0].Split(' ')[2];
                tree = Near(side, tree);
                var plan = Compare(side, local, tree, path => Git(side, "cat-file blob " + Checked(tree[path])), true, force);
                if (plan.Send.Count == 0) return plan;

                foreach (var file in new[] { "sync-index", "sync-index.lock" }) File.Delete(Path.Combine(side.Clone, file));
                Git(side, "read-tree " + head);
                var sent = new Dictionary<string, string>();
                foreach (var item in plan.Send) sent[item.Key] = Store(side, item.Value);
                Git(side, "update-index --add" + string.Concat(sent.Select(s => " --cacheinfo 100644," + s.Value + "," + Far(side, s.Key))));      // MaxItems keeps it short enough for a command line
                // --missing-ok: else git loads the contents of all files, both maps too
                string commit = Line(side, "commit-tree " + Line(side, "write-tree --missing-ok") + " -p " + head + " -m \"Shared from a server with /git push\"");
                side.Race?.Invoke();
                string said;
                if (Run(side, "push --porcelain origin " + commit + ":" + Main, 600, out said) == null)
                {
                    if (attempt == 0 && Regex.IsMatch(said, @"\[(remote )?rejected\]")) continue;      // somebody was faster: compare again, he may have changed the same
                    throw Explain(said);
                }
                foreach (var item in sent) side.Known[Key(side, item.Key)] = new[] { Content(item.Key, plan.Send[item.Key]), item.Value };
                plan.Done.AddRange(sent.Keys);
                return plan;
            }
        }

        private static void Refresh(Side side)
        {
            string said;
            if (Directory.Exists(side.Clone))
            {
                if (Run(side, "fetch -q --depth 1 origin +" + Main + ":" + Main, 120, out said) != null) return;
                Wipe(side.Clone);       // broken or locked after an abort: it holds nothing of its own
            }
            if (Run(side, "clone -q --bare --depth 1 --single-branch --branch main --filter=blob:none \"" + side.Url + "\" \"" + side.Clone + "\"", 120, out said) != null) return;
            Wipe(side.Clone);
            throw Explain(said);
        }

        private static string Checked(string hash) { if (!IsHash(hash)) throw new Exception("git: no hash: " + hash); return hash; }
        private static string Line(Side side, string args) => Checked(Text(side, args).Trim());
        private static string Text(Side side, string args) => Encoding.UTF8.GetString(Git(side, args));

        // Nothing goes to git through its input: on a server with a UTF-8 console Mono puts a byte order mark in front of it
        private static string Store(Side side, byte[] data)
        {
            string file = Path.Combine(side.Clone, "sync-item");
            File.WriteAllBytes(file, data);
            try { return Line(side, "hash-object -w --no-filters \"" + file + "\""); }
            finally { File.Delete(file); }
        }

        private static byte[] Git(Side side, string args)
        {
            string said;
            var data = Run(side, args, 120, out said);
            if (data == null) throw Explain(said);
            return data;
        }

        private static Exception Explain(string said)
        {
            Interface.Oxide.LogWarning("[Sync] git: " + said.Trim());
            if (Regex.IsMatch(said, "could not read|Authentication failed|terminal prompts|interactiv|Invalid username", RegexOptions.IgnoreCase))
                return new Problem("This PC has no login for GitHub. Push once by hand with git in any folder of the repository, git keeps the login. Nothing was sent.");
            if (said.Contains("denied") || said.Contains("403")) return new Problem("The GitHub login of this PC may not write to " + Repo + ". Nothing was sent.");
            if (said.Contains("Could not resolve") || said.Contains("unable to access") || said.Contains("timeout")) return new Problem("GitHub does not answer. Nothing was sent.");
            if (said.Contains("[rejected]")) return new Problem("Somebody else is sending right now, try again. Nothing was sent.");
            return new Problem("git did not work: " + Why(said) + ". Nothing was sent, the log of the server has more.");
        }

        // the line that says what went wrong, without the folders of the PC and short enough for the chat
        private static string Why(string said)
        {
            var lines = said.Split('\n').Select(l => l.Trim()).Where(l => l != "").ToList();
            string line = lines.LastOrDefault(l => Regex.IsMatch(l, "fatal:|error:|rejected", RegexOptions.IgnoreCase)) ?? lines.LastOrDefault() ?? "no answer";
            line = Regex.Replace(Regex.Replace(line, @"'?(https?://|[A-Za-z]:[\\/])[^\s']*'?", "..."), @"[<>\t]", " ").TrimEnd('.');
            return line.Length > 140 ? line.Substring(0, 140) + "..." : line;
        }

        // null = failed, then said is what git answered. Arguments: only hashes, own folders and fixed words
        private static byte[] Run(Side side, string args, int seconds, out string said)
        {
            if (_gone) throw new Problem("Stopped.");
            var info = new ProcessStartInfo("git", (args.StartsWith("clone ") ? "" : "--git-dir=\"" + side.Clone + "\" ") + "-c core.askPass= -c gc.auto=0 -c http.lowSpeedLimit=1000 -c http.lowSpeedTime=30 " + args)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var pair in new Dictionary<string, string>
            {
                { "GIT_TERMINAL_PROMPT", "0" }, { "GCM_INTERACTIVE", "never" }, { "LC_ALL", "C" }, { "GIT_INDEX_FILE", Path.Combine(side.Clone, "sync-index") },
                { "GIT_AUTHOR_NAME", "Rust server" }, { "GIT_AUTHOR_EMAIL", "server@localhost" }, { "GIT_COMMITTER_NAME", "Rust server" }, { "GIT_COMMITTER_EMAIL", "server@localhost" },
            }) info.EnvironmentVariables[pair.Key] = pair.Value;
            Process process;
            try { process = Process.Start(info); }
            catch (Win32Exception) { throw new Problem("git is not installed on this PC (git-scm.com), /git push needs it. Nothing was sent."); }
            _process = process;
            MemoryStream output = new MemoryStream(), errors = new MemoryStream();
            var readers = new[] { Task.Run(() => process.StandardOutput.BaseStream.CopyTo(output)), Task.Run(() => process.StandardError.BaseStream.CopyTo(errors)) };
            try { process.StandardInput.Close(); }
            catch (IOException) { }         // git has ended already, its exit code tells
            bool ended = process.WaitForExit(seconds * 1000);
            if (!ended) Kill(process);
            bool read = Task.WaitAll(readers, 10000);
            _process = null;
            if (!ended || !read) { said = "timeout: " + args.Split(' ')[0]; return null; }
            said = Encoding.UTF8.GetString(output.ToArray()) + Encoding.UTF8.GetString(errors.ToArray());
            int code = process.ExitCode;
            process.Dispose();
            return code == 0 ? output.ToArray() : null;
        }

        // git.exe is only a starter on Windows: its children too
        private static void Kill(Process process)
        {
            try
            {
                if (process == null || process.HasExited) return;
                using (var kill = Process.Start(new ProcessStartInfo("taskkill", "/T /F /PID " + process.Id) { UseShellExecute = false, CreateNoWindow = true })) kill.WaitForExit(5000);
            }
            catch (Exception e) when (e is InvalidOperationException || e is Win32Exception) { }
        }

        private static void Wipe(string folder)
        {
            if (!Directory.Exists(folder)) return;
            foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);      // git writes its files read-only
            Directory.Delete(folder, true);
        }

        // ---- the answer ----

        private static string Names(IEnumerable<string> paths) => string.Join(", ", paths.Select(p => Regex.Replace(p, @"\.json\z", "")).ToArray());

        private static string Words(Plan plan, bool push, Side side)
        {
            string text = plan.Done.Count > 0 ? "<color=#40ff40>" + (push ? "On GitHub now" : "Taken from GitHub") + "</color>: " + Names(plan.Done) + (push ? ". It comes to you on every server." : "")
                : plan.Clash.Count + plan.Notes.Count > 0 ? (push ? "Nothing was sent." : "Nothing was taken.") : push ? "Nothing new to send." : "Bases, modules and map data are up to date.";
            if (plan.Clash.Count > 0) text += "\n<color=#ffb040>Different here and on GitHub, left alone</color>: " + Names(plan.Clash) + "\n/git push force = yours to GitHub, /git update force = the ones from GitHub to you" + (push && plan.Clash.Any(IsOwn) ? ", /git update = keep both bases" : "");
            if (plan.Other.Count > 0) text += "\n" + (push ? "Newer on GitHub, /git update brings: " : "Changed only here, /git push sends: ") + Names(plan.Other);
            if (plan.Notes.Count > 0) text += "\n" + string.Join("\n", plan.Notes.ToArray());
            if (side.Id != 0 && !side.Personal) text += "\nBases and modules need the newest BaseManager.";
            if (!push && plan.Done.Any(p => !IsOwn(p))) text += "\n<color=#ffb040>New map data: restart the server, then once lobbyworld.build in its window.</color>";
            return text;
        }

        // ---- RCON sync.test: two servers and a GitHub in a temporary folder. "sync.test net" also reads (only reads) from the real one. ----

        [ConsoleCommand("sync.test")]
        private void CcTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || _busy) return;
            _busy = true;
            var real = arg.GetString(0) == "net" ? Here(0) : null;
            ServerMgr.Instance.StartCoroutine(TestWait(Task.Run(() => Test(real))));
        }

        private IEnumerator TestWait(Task<string> task)
        {
            while (!task.IsCompleted) yield return null;
            if (_gone) yield break;
            Puts("sync.test: " + (task.IsFaulted ? "FAIL " + task.Exception.GetBaseException() : task.Result));
            ServerMgr.Instance.StartCoroutine(AutoTest());
        }

        // the automatic part with its timers; _fake stands for every player and for GitHub meanwhile
        private IEnumerator AutoTest()
        {
            string root = Path.Combine(Path.GetTempPath(), "rust-sync-test-" + Guid.NewGuid().ToString("N")), other;
            var bad = new List<string>();
            Action<bool, string> check = (ok, what) => { if (!ok) bad.Add(what + " [" + string.Join(" / ", _heard.ToArray()) + "]"); _heard.Clear(); };
            Dictionary<string, string> mine = new Dictionary<string, string>(), his = new Dictionary<string, string>();
            const string fort = "bases/fort.json";
            bool on = _on;
            _look.Clear();
            Side hub = null, a = null, b = null;
            var setup = Task.Run(() => { hub = TestHub(root, out other); a = TestSide(hub, root, "a", 1, mine); b = TestSide(hub, root, "b", 2, his); });
            while (!setup.IsCompleted) yield return null;
            Func<string, string> onHub = path => { string said; var data = Run(hub, "cat-file blob " + Main + ":" + path, 60, out said); return data == null ? null : Encoding.UTF8.GetString(data); };
            var end = DateTime.UtcNow.AddSeconds(60);
            Func<bool> works = () => (_busy || _waiting.Count > 0) && DateTime.UtcNow < end;
            try
            {
                setup.GetAwaiter().GetResult();
                _heard = new List<string>();
                _fake = a;
                _on = true;
                _delay = 0.3f;
                _busy = false;
                File.WriteAllText(Path.Combine(a.Data, DataFiles[0]), "{\"Arenas\":[1]}");
                mine[fort] = "{\"V\":1}";
                Changed(1);
                Changed(1);
                check(_waiting.Count == 1, "two saves are not collected");
                while (works()) yield return null;
                check(_heard.Count == 1 && _heard[0].Contains("On GitHub") && onHub(fort) == mine[fort] && Text(hub, "ls-tree -r " + Main).Split('\n').Length == 3, "save goes up, without map data");
                Changed(1);
                while (works()) yield return null;
                check(_heard.Count == 0, "not quiet without news");

                _fake = b;
                var import = b.Import;
                b.Import = (path, json, replace) => { Changed(2); return import(path, json, replace); };
                Auto(2, Line(hub, "rev-parse " + Main));
                while (_busy && works()) yield return null;
                check(_heard.Count == 1 && _heard[0].Contains("From GitHub") && his.ContainsKey(fort) && _waiting.Count == 0, "comes down, import causes no push");
                Auto(2, Line(hub, "rev-parse " + Main));
                check(!_busy, "looks at the same commit twice");

                // typed while the automatic one works: right after it
                _fake = a;
                mine[fort] = "{\"V\":2}";
                bool? done = null;
                Auto(1, null);
                bool taken = Go(1, null, false, text => { }, ok => done = ok) != null, second = Go(1, null, false, text => { }, ok => { }) != null;
                while (works()) yield return null;
                check(taken && !second && done == true && onHub(fort) == mine[fort], "command during the automatic one");

                _fake = b;
                b.Head = () => Line(hub, "rev-parse " + Main);
                his[fort] = "{\"V\":3}";
                Changed(2);
                while (works()) yield return null;
                check(_heard.Count == 2 && _heard[0].Contains("Both are here") && his[fort].StartsWith("{\"V\":2") && onHub("bases/fort-2.json") == "{\"V\":3}" && onHub(fort) == mine[fort], "same name: keeps both");
                Changed(2);
                while (works()) yield return null;
                check(_heard.Count == 0, "same name: not quiet afterwards");

                string clone = b.Clone, url = b.Url;
                b.Clone += "2";
                b.Url += "-gone";
                for (int i = 0; i < 2; i++) { Changed(2); while (works()) yield return null; }
                check(_heard.Count == 1 && _heard[0].Contains("Nothing was sent"), "failure is told once");
                b.Clone = clone;
                b.Url = url;
                his["bases/hut.json"] = "{\"V\":1}";
                Changed(2);
                while (works()) yield return null;
                check(_heard.Count == 1 && onHub("bases/hut.json") != null, "next save after a failure");

                _on = false;
                Changed(1);
                Auto(1, null);
                check(_waiting.Count == 0 && !_busy, "switched off");
                if (DateTime.UtcNow >= end) bad.Add("too slow");
            }
            finally
            {
                _on = on;
                _delay = 20f;
                _heard = null;
                _fake = null;
                foreach (ulong id in new ulong[] { 1, 2 }) { _seen.Remove(id); _failed.Remove(id); _named.RemoveWhere(n => n.StartsWith(id + "|")); }
            }
            _busy = false;
            Wipe(root);
            Puts("sync.test auto: " + (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad.ToArray())));
        }

        // a GitHub: one commit with a file that is none of our business
        private static Side TestHub(string root, out string other)
        {
            Directory.CreateDirectory(root);
            var hub = new Side { Clone = Path.Combine(root, "hub.git") };
            Git(hub, "init -q --bare");
            foreach (var set in new[] { "uploadpack.allowFilter true", "uploadpack.allowAnySHA1InWant true" }) Git(hub, "config " + set);
            other = Store(hub, new byte[] { 65, 66 });
            Git(hub, "update-index --add --cacheinfo 100644," + other + ",keep.txt");
            string seed = Line(hub, "write-tree");
            Git(hub, "update-ref " + Main + " " + Line(hub, "commit-tree " + seed + " -m seed"));
            return hub;
        }

        private static Side TestSide(Side hub, string root, string name, ulong id, Dictionary<string, string> bases)
        {
            string folder = Path.Combine(root, name);
            Directory.CreateDirectory(folder);
            var side = new Side { Id = id, Personal = true, Url = "file:///" + hub.Clone.Replace('\\', '/'), Clone = Path.Combine(folder, "clone"), Backup = Path.Combine(folder, "backup"), Data = folder, Map = "test_map", MapFile = Path.Combine(folder, "test_map.map") };
            side.Export = () => new Dictionary<string, string>(bases);
            side.Import = (path, json, replace) => { if (bases.ContainsKey(path) && !replace) return "is different here"; bases[path] = json.Replace("}", ",\"New\":0}"); return null; };
            side.Rename = (path, name) => { string to = path.Substring(0, path.IndexOf('/') + 1) + name + ".json"; if (bases.ContainsKey(to)) return "cannot be renamed"; bases[to] = bases[path]; bases.Remove(path); return null; };
            side.Tree = commit => Text(hub, "ls-tree -r -z " + commit).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries).ToDictionary(l => l.Split('\t')[1], l => l.Split('\t')[0].Split(' ')[2]);
            side.Fetch = (commit, path) => Git(hub, "cat-file blob " + commit + ":" + Far(side, path));
            return side;
        }

        private static string Test(Side real)
        {
            string root = Path.Combine(Path.GetTempPath(), "rust-sync-test-" + Guid.NewGuid().ToString("N"));
            var bad = new List<string>();
            Action<bool, string> check = (ok, what) => { if (!ok) bad.Add(what); };
            var watch = Stopwatch.StartNew();
            try
            {
                string other;
                var hub = TestHub(root, out other);
                Func<string> head = () => Line(hub, "rev-parse " + Main);
                Func<string, string> onHub = path => { string said; var data = Run(hub, "cat-file blob " + Main + ":" + path, 60, out said); return data == null ? null : Encoding.UTF8.GetString(data); };

                Dictionary<string, string> mine = new Dictionary<string, string>(), his = new Dictionary<string, string>();
                Side a = TestSide(hub, root, "a", 1, mine), b = TestSide(hub, root, "b", 2, his);
                Func<Side, bool, Plan> push = (side, force) => Push(side, Local(side), force);
                Func<Side, bool, Plan> update = (side, force) => { var local = Local(side); var plan = Load(side, local, head(), force); Apply(side, local, plan, force); return plan; };
                const string fort = "bases/fort.json", gate = "modules/gate.json", tower = "bases/tower.json", arenas = "server-data/test_map/LobbyWorld_Arenas.json", map = "maps/test_map.map";
                Func<Side, string, string> file = (side, name) => File.Exists(Path.Combine(side.Data, name)) ? File.ReadAllText(Path.Combine(side.Data, name)) : null;

                // push, and again
                mine[fort] = "{\"V\":1}";
                mine[gate] = "{\"V\":1}";
                mine["bases/x y.json"] = "{\"V\":1}";
                File.WriteAllText(Path.Combine(a.Data, DataFiles[0]), "{\"Arenas\":[1]}");
                File.WriteAllBytes(a.MapFile, new byte[] { 0, 255, 13, 10, 200, 0 });
                var p = push(a, false);
                check(p.Done.Count == 4 && p.Notes.Count == 1 && onHub(fort) == "{\"V\":1}" && onHub("keep.txt") != null, "push: " + Words(p, true, a));
                string before = head();
                mine[fort] = "{ \"New\": false, \"V\": 1 }";
                check(push(a, false).Done.Count == 0 && head() == before, "default values count as a change");

                // the other server
                p = update(b, false);
                check(p.Done.Count == 4 && his.Count == 2 && file(b, DataFiles[0]) == "{\"Arenas\":[1]}" && File.ReadAllBytes(b.MapFile).SequenceEqual(File.ReadAllBytes(a.MapFile)), "update: " + Words(p, false, b));
                check(Words(p, false, b).Contains("restart") && update(b, false).Done.Count == 0 && push(b, false).Done.Count == 0, "update is not quiet the second time");
                foreach (var side in new[] { a, b }) check(!Text(side, "cat-file --batch-check --batch-all-objects").Contains(other), "the clone loads contents it does not need");

                // changed only there, only here
                mine[fort] = "{\"V\":2}";
                File.WriteAllText(Path.Combine(a.Data, DataFiles[0]), "{\"Arenas\":[2]}");
                File.WriteAllBytes(a.MapFile, new byte[] { 1, 2, 3 });
                push(a, false);
                check(push(b, false).Other.Count == 3 && onHub(fort) == "{\"V\":2}", "push over something newer");
                his[gate] = "{\"V\":5}";
                p = update(b, false);
                check(p.Done.Count == 3 && p.Other.Single() == gate && his[fort].StartsWith("{\"V\":2") && his[gate] == "{\"V\":5}" && file(b, DataFiles[0]) == "{\"Arenas\":[2]}" && File.ReadAllBytes(b.MapFile).Length == 3, "newer: " + Words(p, false, b));
                check(Directory.GetFiles(b.Backup, "*", SearchOption.AllDirectories).Length >= 3, "no backup");
                push(b, false);

                // both changed
                mine[fort] = "{\"V\":3}";
                push(a, false);
                his[fort] = "{\"V\":4}";
                check(push(b, false).Clash.Single() == fort && his[fort] == "{\"V\":4}" && onHub(fort) == "{\"V\":3}", "both changed: touched");
                check(push(b, true).Done.Single() == fort && onHub(fort) == "{\"V\":4}", "push force");
                mine[fort] = "{\"V\":6}";
                p = update(a, true);
                check(p.Done.Contains(fort) && mine[fort].StartsWith("{\"V\":4") && mine[gate].StartsWith("{\"V\":5"), "update force: " + Words(p, false, a));

                // no record: the same is recorded, something different is left alone; another player has his own record
                a.Known.Clear();
                check(update(a, false).Clash.Count == 0 && a.Known.Count == 4, "same without a record");
                a.Known.Clear();
                mine[fort] = "{\"V\":7}";
                check(push(a, false).Clash.Single() == fort, "different without a record");
                update(a, true);

                // deleted here
                mine.Remove(gate);
                check(update(a, false).Done.Count == 0 && push(a, false).Done.Count == 0 && !mine.ContainsKey(gate) && onHub(gate) != null, "deleted item");
                // upper and lower case
                his["bases/Fort.json"] = his[fort];
                his.Remove(fort);
                check(push(b, false).Notes.Count == 1 && onHub("bases/Fort.json") == null, "two names that differ only in case");
                his[fort] = his["bases/Fort.json"];
                his.Remove("bases/Fort.json");

                // somebody is faster: with something else, then with the same
                mine[tower] = "{\"V\":1}";
                his["bases/hut.json"] = "{\"V\":1}";
                a.Race = () => { a.Race = null; push(b, false); };
                check(push(a, false).Done.Single() == tower && onHub("bases/hut.json") != null && onHub(tower) != null, "race");
                mine[fort] = "{\"V\":8}";
                his[fort] = "{\"V\":9}";
                a.Race = () => { a.Race = null; push(b, false); };
                check(push(a, false).Clash.Single() == fort && onHub(fort) == "{\"V\":9}", "race over the same base");

                // damaged on the way, not readable here
                his[fort] = "{\"V\":10}";
                push(b, false);
                mine[fort] = "{\"V\":8}";
                var fetch = a.Fetch;
                a.Fetch = (commit, path) => new byte[] { 1 };
                try { update(a, true); bad.Add("damaged file taken"); } catch (Problem) { }
                check(mine[fort] == "{\"V\":8}", "damaged file changed something");
                a.Fetch = fetch;
                File.WriteAllText(Path.Combine(a.Data, DataFiles[0]), "{\"Are");
                check(push(a, false).Notes.Any(n => n.Contains("cannot be read")) && onHub(arenas) == "{\"Arenas\":[2]}" && onHub(map) != null, "broken map data sent");

                // two players, both have a base of this name: each has his own folder, and gets only that one on another server
                a.Folder = new Lazy<string>(() => "aaaa");
                b.Folder = new Lazy<string>(() => "bbbb");
                foreach (var side in new[] { a, b }) { side.Known.Clear(); File.Delete(Path.Combine(side.Data, DataFiles[0])); }
                mine.Clear();
                his.Clear();
                mine[fort] = "{\"V\":20}";
                his[fort] = "{\"V\":21}";
                his[gate] = "{\"V\":22}";
                string flat = onHub(fort);
                check(push(a, false).Done.Single() == fort && push(b, false).Done.Count == 2 && onHub("bases/aaaa/fort.json") == mine[fort] && onHub("bases/bbbb/fort.json") == his[fort] && onHub("modules/bbbb/gate.json") != null && onHub(fort) == flat, "own folders");
                mine.Clear();
                a.Known.Clear();
                a.Folder = b.Folder;
                p = update(a, false);
                check(mine.Count == 2 && mine[fort].StartsWith("{\"V\":21"), "his bases on another server: " + Words(p, false, a));
                // his base here has the name of another one there: both stay, the one here gets a new name and goes up too
                const string second = "bases/fort-2.json";
                mine[fort] = "{\"V\":30}";
                a.Known.Clear();
                p = update(a, false);
                check(p.Clash.Count == 0 && mine[fort].StartsWith("{\"V\":21") && mine[second] == "{\"V\":30}" && p.Other.Single() == second && mine.Count == 3, "same name: " + Words(p, false, a));
                check(push(a, false).Done.Single() == second && onHub("bases/bbbb/fort-2.json") == mine[second] && onHub("bases/bbbb/fort.json") == his[fort] && update(a, false).Done.Count == 0, "same name: not sent");
                check(FreeName("bases/abcdefghijklmnopqrstuvwx.json", x => x.EndsWith("-2.json")) == "bases/abcdefghijklmnopqrst-3.json", "free name");
                string why = Why("some progress\nfatal: unsafe repository ('C:/Users/me/x' is owned by <someone>)\nhint: more\n");
                check(why.StartsWith("fatal: unsafe") && !why.Contains("Users") && !why.Contains("<") && Why("") == "no answer" && Why(new string('x', 500)).Length < 150, "the reason: " + why);
                his["bases/big.json"] = "{\"V\":\"" + new string('x', MaxSize) + "\"}";
                check(push(b, false).Notes.Single().Contains("too big") && FolderOf(1) == "5c6427d98b5554be3295", "limits");

                string log = Text(hub, "log --format=%an%ae%cn%ce%s%b " + Main);
                check(log.Split('\n').Distinct().Count() == 3 && log.Contains("Rust serverserver@localhost"), "the commits tell something: " + log);

                if (real != null)
                {
                    real.Folder = null;
                    var tree = real.Tree("main");
                    foreach (var path in new[] { "bases/build4.json", "maps/lobby_v3.map" }) check(Hash(real.Fetch("main", path)) == tree[path], "real download of " + path);
                    check(IsHash(real.Head()), "the newest commit");
                }
            }
            finally { Wipe(root); }
            return (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad.ToArray())) + " (" + watch.Elapsed.TotalSeconds.ToString("0") + " s" + (real != null ? ", with the real download" : "") + ")";
        }
    }
}
