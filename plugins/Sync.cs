using System;
using System.Collections;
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
    [Description("/ver push brings own bases, modules and the map data to GitHub, /ver update brings them here (called by Ver.cs)")]
    public class Sync : RustPlugin
    {
        [PluginReference] private Plugin BaseManager;

        private const string Repo = "KeksAbi/Rust-Plugin", Main = "refs/heads/main";
        private static readonly string[] DataFiles = { "LobbyWorld_Arenas.json", "MapForge_Plots.json" };

        // one server as seen by one player: everything the test replaces
        private class Side
        {
            public ulong Id;
            public bool Personal;               // bases and modules too
            public string Url, Clone, Backup, Data, Map, MapFile;
            public Dictionary<string, string[]> Known = new Dictionary<string, string[]>();    // item -> hash of the content here and git hash on GitHub at the last sync
            public Func<Dictionary<string, string>> Export = () => new Dictionary<string, string>();
            public Func<string, string, bool, string> Import;
            public Func<string, Dictionary<string, string>> Tree;       // commit -> path -> git hash
            public Func<string, string, byte[]> Fetch;                  // commit, path
            public Action Race;                 // only the test: somebody else is faster
        }

        private class Plan
        {
            public Dictionary<string, byte[]> Send = new Dictionary<string, byte[]>(), Take = new Dictionary<string, byte[]>();
            public Dictionary<string, string> Tree;
            public List<string> Clash = new List<string>(), Other = new List<string>(), Done = new List<string>(), Notes = new List<string>();     // Other: waits for the other direction
        }

        private class Problem : Exception { public Problem(string text) : base(text) { } }      // its text is for the player

        private bool _busy;
        private Action<bool> _done;
        private static volatile bool _gone;
        private static volatile Process _process;

        private void Init() => _gone = false;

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
            if (_busy || commit != null && !IsHash(commit)) return null;
            var side = Here(id);
            var local = Local(side);
            _busy = true;
            _done = done;
            say(commit == null ? "Comparing with GitHub and sending ..." : "Comparing bases, modules and map data ...");
            ServerMgr.Instance.StartCoroutine(Wait(Task.Run(() => commit == null ? Push(side, local, force) : Load(side, local, commit, force)), side, local, commit == null, force, say));
            return true;
        }

        private IEnumerator Wait(Task<Plan> task, Side side, Dictionary<string, byte[]> local, bool push, bool force, Action<string> say)
        {
            while (!task.IsCompleted) yield return null;
            if (_gone) yield break;
            try
            {
                var plan = task.GetAwaiter().GetResult();
                if (!push) Apply(side, local, plan, force);
                say(Words(plan, push, side));
            }
            catch (Problem e) { say("<color=#ff5040>" + e.Message + "</color>"); }
            catch (Exception e) { PrintWarning("sync: " + e); say("Bases, modules and map data: that did not work, see the log of the server."); }
            Interface.Oxide.DataFileSystem.WriteObject("Sync_State", side.Known);
            _busy = false;
            var done = _done;
            _done = null;
            done(true);         // also when this here failed: the plugins must come all the same
        }

        private Side Here(ulong id)
        {
            string data = Interface.Oxide.DataDirectory, url = ConVar.Server.levelurl ?? "";
            var player = id == 0 ? null : BasePlayer.FindByID(id);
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
            side.Tree = commit =>
            {
                var tree = JObject.Parse(Encoding.UTF8.GetString(Download("https://api.github.com/repos/" + Repo + "/git/trees/" + commit + "?recursive=1")));
                if ((bool)tree["truncated"]) throw new Problem("The list of files on GitHub is too long, nothing was changed.");
                return tree["tree"].Where(f => (string)f["type"] == "blob").ToDictionary(f => (string)f["path"], f => (string)f["sha"]);
            };
            side.Fetch = (commit, path) => Download("https://raw.githubusercontent.com/" + Repo + "/" + commit + "/" + path);
            if (!side.Personal) return side;
            var own = BaseManager.Call("SyncExport", player) as Dictionary<string, string>;
            if (own == null) { side.Personal = false; return side; }        // an older BaseManager
            side.Export = () => BaseManager?.Call("SyncExport", player) as Dictionary<string, string> ?? new Dictionary<string, string>();
            side.Import = (path, json, replace) => BaseManager == null || player == null || !player.IsConnected ? "you have left" : BaseManager.Call("SyncImport", player, path, json, replace) as string;
            return side;
        }

        // ---- what is here ----

        private static bool IsName(string name) => Regex.IsMatch(name ?? "", @"^[A-Za-z0-9_-]+\z");
        private static bool IsHash(string hash) => Regex.IsMatch(hash ?? "", @"^[0-9a-f]{40}\z");
        private static bool IsOwn(string path) => Regex.IsMatch(path, @"^(bases|modules)/[A-Za-z0-9_-]+\.json\z");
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

                string what = data != null && Hash(data) == there ? "same" : Decide(here, there, known);
                if (what == "compare")
                {
                    what = "clash";
                    if (!path.StartsWith("maps/"))
                        try { body = fetch(path); if (Content(path, body) == here) what = "same"; }
                        catch (JsonException) { }
                }
                if (what == "clash" && force) what = push ? (data == null ? "" : "send") : there == null ? "" : "take";
                if (what == "same") side.Known[Key(side, path)] = new[] { here, there };
                else if (what == "clash") plan.Clash.Add(path);
                else if (what == "send" && push) plan.Send[path] = data;
                else if (what == "take" && !push) plan.Take[path] = body ?? fetch(path);
                else if (what != "") plan.Other.Add(path);
            }
            return plan;
        }

        private static bool Twins(string a, string b) => a != b && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        // ---- from GitHub: only http, the PC may have no git ----

        // in the background; the map file is swapped here too
        private static Plan Load(Side side, Dictionary<string, byte[]> local, string commit, bool force)
        {
            var tree = side.Tree(commit);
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
                string path = item.Key, no = null;
                byte[] old, before;
                now.TryGetValue(path, out old);
                local.TryGetValue(path, out before);
                try
                {
                    string content = Content(path, item.Value);
                    if ((old == null) != (before == null) || old != null && !old.SequenceEqual(before)) no = "was changed just now, left alone";
                    else if (!IsOwn(path)) Swap(side, Path.Combine(side.Data, Path.GetFileName(path)), item.Value);
                    else
                    {
                        if (old != null) Save(side, path.Replace('/', '_'), old);
                        no = side.Import(path, Encoding.UTF8.GetString(item.Value).TrimStart('\uFEFF'), old != null || force);
                    }
                    if (no == null) { side.Known[Key(side, path)] = new[] { content, plan.Tree[path] }; plan.Done.Add(path); }
                }
                catch (JsonException) { no = "cannot be read"; }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { no = "could not be replaced: " + e.Message; }
                if (no != null) plan.Notes.Add(path + " " + no);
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
                var plan = Compare(side, local, tree, path => Git(side, "cat-file blob " + Checked(tree[path])), true, force);
                if (plan.Send.Count == 0) return plan;

                foreach (var file in new[] { "sync-index", "sync-index.lock" }) File.Delete(Path.Combine(side.Clone, file));
                Git(side, "read-tree " + head);
                var sent = new Dictionary<string, string>();
                foreach (var item in plan.Send) sent[item.Key] = Checked(Encoding.ASCII.GetString(Git(side, "hash-object -w --stdin", item.Value)).Trim());
                Git(side, "update-index --add --index-info", Encoding.ASCII.GetBytes(string.Concat(sent.Select(s => "100644 " + s.Value + "\t" + s.Key + "\n"))));
                // --missing-ok: else git loads the contents of all files, both maps too
                string commit = Line(side, "commit-tree " + Line(side, "write-tree --missing-ok") + " -p " + head + " -m \"Shared from a server with /ver push\"");
                side.Race?.Invoke();
                string said;
                if (Run(side, "push --porcelain origin " + commit + ":" + Main, null, 600, out said) == null)
                {
                    if (attempt == 0 && said.Contains("[rejected]")) continue;      // somebody was faster: compare again, he may have changed the same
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
                if (Run(side, "fetch -q --depth 1 origin +" + Main + ":" + Main, null, 120, out said) != null) return;
                Wipe(side.Clone);       // broken or locked after an abort: it holds nothing of its own
            }
            if (Run(side, "clone -q --bare --depth 1 --single-branch --branch main --filter=blob:none \"" + side.Url + "\" \"" + side.Clone + "\"", null, 120, out said) != null) return;
            Wipe(side.Clone);
            throw Explain(said);
        }

        private static string Checked(string hash) { if (!IsHash(hash)) throw new Exception("git: no hash: " + hash); return hash; }
        private static string Line(Side side, string args) => Checked(Text(side, args).Trim());
        private static string Text(Side side, string args) => Encoding.UTF8.GetString(Git(side, args));

        private static byte[] Git(Side side, string args, byte[] input = null)
        {
            string said;
            var data = Run(side, args, input, 120, out said);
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
            return new Problem("git did not work, see the log of the server. Nothing was sent.");
        }

        // null = failed, then said is what git answered. Arguments: only hashes, own folders and fixed words
        private static byte[] Run(Side side, string args, byte[] input, int seconds, out string said)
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
            catch (Win32Exception) { throw new Problem("git is not installed on this PC (git-scm.com), /ver push needs it. Nothing was sent."); }
            _process = process;
            MemoryStream output = new MemoryStream(), errors = new MemoryStream();
            var readers = new[] { Task.Run(() => process.StandardOutput.BaseStream.CopyTo(output)), Task.Run(() => process.StandardError.BaseStream.CopyTo(errors)) };
            var writer = Task.Run(() =>
            {
                try { if (input != null) process.StandardInput.BaseStream.Write(input, 0, input.Length); process.StandardInput.Close(); }
                catch (IOException) { }     // git has ended already, its exit code tells
            });
            bool ended = process.WaitForExit(seconds * 1000);
            if (!ended) Kill(process);
            bool read = Task.WaitAll(readers, 10000) && writer.Wait(10000);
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
            string text = plan.Done.Count > 0 ? "<color=#40ff40>" + (push ? "On GitHub now" : "Taken from GitHub") + "</color>: " + Names(plan.Done) + (push ? ". The others get it with /ver update." : "")
                : plan.Clash.Count + plan.Notes.Count > 0 ? (push ? "Nothing was sent." : "Nothing was taken.") : push ? "Nothing new to send." : "Bases, modules and map data are up to date.";
            if (plan.Clash.Count > 0) text += "\n<color=#ffb040>Different here and on GitHub, left alone</color>: " + Names(plan.Clash) + "\n/ver push force = yours to GitHub, /ver update force = the ones from GitHub to you";
            if (plan.Other.Count > 0) text += "\n" + (push ? "Newer on GitHub, /ver update brings: " : "Changed only here, /ver push sends: ") + Names(plan.Other);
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
            _busy = false;
            Puts("sync.test: " + (task.IsFaulted ? "FAIL " + task.Exception.GetBaseException() : task.Result));
        }

        private static string Test(Side real)
        {
            string root = Path.Combine(Path.GetTempPath(), "rust-sync-test-" + Guid.NewGuid().ToString("N"));
            var bad = new List<string>();
            Action<bool, string> check = (ok, what) => { if (!ok) bad.Add(what); };
            var watch = Stopwatch.StartNew();
            try
            {
                // the GitHub: one commit with a file that is none of our business
                Directory.CreateDirectory(root);
                var hub = new Side { Clone = Path.Combine(root, "hub.git") };
                Git(hub, "init -q --bare");
                foreach (var set in new[] { "uploadpack.allowFilter true", "uploadpack.allowAnySHA1InWant true" }) Git(hub, "config " + set);
                string other = Checked(Encoding.ASCII.GetString(Git(hub, "hash-object -w --stdin", new byte[] { 65, 66 })).Trim());
                string seed = Checked(Encoding.ASCII.GetString(Git(hub, "mktree", Encoding.ASCII.GetBytes("100644 blob " + other + "\tkeep.txt\n"))).Trim());
                Git(hub, "update-ref " + Main + " " + Line(hub, "commit-tree " + seed + " -m seed"));
                Func<string> head = () => Line(hub, "rev-parse " + Main);
                Func<string, string> onHub = path => { string said; var data = Run(hub, "cat-file blob " + Main + ":" + path, null, 60, out said); return data == null ? null : Encoding.UTF8.GetString(data); };

                Func<string, ulong, Dictionary<string, string>, Side> server = (name, id, bases) =>
                {
                    string folder = Path.Combine(root, name);
                    Directory.CreateDirectory(folder);
                    var side = new Side { Id = id, Personal = true, Url = "file:///" + hub.Clone.Replace('\\', '/'), Clone = Path.Combine(folder, "clone"), Backup = Path.Combine(folder, "backup"), Data = folder, Map = "test_map", MapFile = Path.Combine(folder, "test_map.map") };
                    side.Export = () => new Dictionary<string, string>(bases);
                    side.Import = (path, json, replace) => { if (bases.ContainsKey(path) && !replace) return "is different here"; bases[path] = json.Replace("}", ",\"New\":0}"); return null; };
                    side.Tree = commit => Text(hub, "ls-tree -r -z " + commit).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries).ToDictionary(l => l.Split('\t')[1], l => l.Split('\t')[0].Split(' ')[2]);
                    side.Fetch = (commit, path) => Git(hub, "cat-file blob " + commit + ":" + path);
                    return side;
                };
                Dictionary<string, string> mine = new Dictionary<string, string>(), his = new Dictionary<string, string>();
                Side a = server("a", 1, mine), b = server("b", 2, his);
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
                check(push(b, false).Clash.Single() == fort && update(b, false).Clash.Single() == fort && his[fort] == "{\"V\":4}" && onHub(fort) == "{\"V\":3}", "both changed: touched");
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

                string log = Text(hub, "log --format=%an%ae%cn%ce%s%b " + Main);
                check(log.Split('\n').Distinct().Count() == 3 && log.Contains("Rust serverserver@localhost"), "the commits tell something: " + log);

                if (real != null)
                {
                    var tree = real.Tree("main");
                    foreach (var path in new[] { "bases/build4.json", "maps/lobby_v3.map" }) check(Hash(real.Fetch("main", path)) == tree[path], "real download of " + path);
                }
            }
            finally { Wipe(root); }
            return (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad.ToArray())) + " (" + watch.Elapsed.TotalSeconds.ToString("0") + " s" + (real != null ? ", with the real download" : "") + ")";
        }
    }
}
