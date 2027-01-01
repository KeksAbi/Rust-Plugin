// Requires: UiKit
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Footprints", "Alex", "1.0.0")]
    [Description("Footprint browser of the build menu: upload a footprint, others click it and see the whole bases built on it, with photos and descriptions")]
    public class Footprints : RustPlugin
    {
        [PluginReference] private Plugin Lobby;

        private const string PageName = "footprints", PhotoFolder = "Footprints_Photos/";
        private const int MaxPhotos = 6, MaxEach = 40, NameLength = 40, DescLength = 300, PerPage = 8, PerGallery = 6;
        private const int MaxBytes = 3000000;
        private const float Gap = 9f;                 // foundations this close belong to one base: a widegap is part of it, the base beside it is not
        private const int PlanW = 640, PlanH = 360;

        // a footprint (Parent null) or a variation of one
        private class Entry
        {
            public string Id, Parent, Author, Name = "", Desc = "", Created;
            public ulong Owner;
            public List<float[]> Plan = new List<float[]>();         // the foundations from above: x,z pairs, metres
            public List<string> Photos = new List<string>();         // files in PhotoFolder
        }

        private class State
        {
            public string Open, Query = "";           // the entry that is shown, null = the list
            public int Page, Gallery, Shot;
            public Entry Draft;                       // the form is open; its Id is null for something new
            public bool AskDelete;
        }

        private class Waiting { public string Entry; public ulong Camera; }

        private List<Entry> _entries = new List<Entry>();
        private readonly Dictionary<ulong, State> _states = new Dictionary<ulong, State>();
        private readonly Dictionary<ulong, Waiting> _waiting = new Dictionary<ulong, Waiting>();      // his next photo goes to this entry
        private readonly Dictionary<string, uint> _images = new Dictionary<string, uint>();
        private bool _testing;                        // the self-check writes nothing

        private void Init() => _entries = Interface.Oxide.DataFileSystem.ReadObject<List<Entry>>(Name) ?? _entries;

        private void Unload()
        {
            foreach (var player in BasePlayer.activePlayerList) if (UiKit.PageOf(player) == PageName) UiKit.Close(player);
        }

        private void OnPlayerDisconnected(BasePlayer player) { _states.Remove(player.userID); _waiting.Remove(player.userID); }

        private void Save() { if (!_testing) Interface.Oxide.DataFileSystem.WriteObject(Name, _entries); }

        private State StateOf(BasePlayer player)
        {
            State s;
            if (!_states.TryGetValue(player.userID, out s)) _states[player.userID] = s = new State();
            return s;
        }

        // ---------- who may do what ----------

        private Entry Get(string id) => id == null ? null : _entries.FirstOrDefault(e => e.Id == id);
        private IEnumerable<Entry> VariationsOf(Entry e) => _entries.Where(x => x.Parent == e.Id);
        private bool Tabs(BasePlayer player) => player.IsAdmin || Lobby?.Call("CanUseBases", player) is true;
        private Vector4? PlotOf(BasePlayer player) => Lobby?.Call("BuildPlot", player) as Vector4?;
        private bool MayUpload(BasePlayer player) => player.IsAdmin || PlotOf(player) != null;
        private static bool MayEdit(BasePlayer player, Entry e) => e.Owner == player.userID || player.IsAdmin;
        // a footprint keeps its gallery in order: its owner may take variations of others out of it
        private bool MayDelete(BasePlayer player, Entry e) => MayEdit(player, e) || Get(e.Parent)?.Owner == player.userID;

        private static void Warn(BasePlayer player, string text) => UiKit.Toast(player, text, "triangle-alert", UiKit.Warn);

        private static string Clean(string text, int length)
        {
            text = new string((text ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            return text.Length > length ? text.Substring(0, length).Trim() : text;
        }

        // ---------- the foundations of the base beside the player ----------

        private List<float[]> Scan(BasePlayer player)
        {
            var plot = PlotOf(player);
            return plot == null ? new List<float[]>() : Scan(plot.Value, player.transform.position);
        }

        private static List<float[]> Scan(Vector4 plot, Vector3 from)
        {
            var all = BaseNetworkable.serverEntities.OfType<BuildingBlock>().Where(b => !b.IsDestroyed && (b.ShortPrefabName == "foundation" || b.ShortPrefabName == "foundation.triangle") &&
                Mathf.Abs(b.transform.position.x - plot.x) <= plot.w && Mathf.Abs(b.transform.position.z - plot.z) <= plot.w).ToList();
            var found = new List<BuildingBlock>();
            if (all.Count == 0) return new List<float[]>();
            Func<Vector3, Vector3, float> flat = (a, b) => new Vector2(a.x - b.x, a.z - b.z).sqrMagnitude;
            var open = new Queue<BuildingBlock>();
            var first = all.OrderBy(b => flat(b.transform.position, from)).First();
            all.Remove(first);
            open.Enqueue(first);
            while (open.Count > 0)
            {
                var b = open.Dequeue();
                found.Add(b);
                foreach (var next in all.Where(x => flat(x.transform.position, b.transform.position) <= Gap * Gap).ToList()) { all.Remove(next); open.Enqueue(next); }
            }
            // seen along the first foundation, so the plan is not askew
            var turn = Quaternion.Inverse(Quaternion.Euler(0f, first.transform.eulerAngles.y, 0f));
            return found.Select(b =>
            {
                var corners = b.ShortPrefabName == "foundation"
                    ? new[] { new Vector3(-1.5f, 0f, -1.5f), new Vector3(1.5f, 0f, -1.5f), new Vector3(1.5f, 0f, 1.5f), new Vector3(-1.5f, 0f, 1.5f) }
                    : new[] { new Vector3(-1.5f, 0f, 0f), new Vector3(1.5f, 0f, 0f), new Vector3(0f, 0f, 2.598f) };
                return corners.Select(c => turn * (b.transform.TransformPoint(c) - first.transform.position)).SelectMany(p => new[] { Round(p.x), Round(p.z) }).ToArray();
            }).ToList();
        }

        private static float Round(float v) => Mathf.Round(v * 100f) / 100f;

        private static string Amount(int n, string what) => n + " " + what + (n == 1 ? "" : "s");
        private static string Parts(List<float[]> plan) => Amount(plan.Count(p => p.Length == 8), "square") + ", " + Amount(plan.Count(p => p.Length == 6), "triangle");

        private static byte[] PlanPng(List<float[]> plan)
        {
            var px = new Color32[PlanW * PlanH];
            Color32 ground = new Color32(24, 25, 29, 255), fill = new Color32(70, 98, 140, 255), line = new Color32(214, 226, 245, 255);
            for (int i = 0; i < px.Length; i++) px[i] = ground;
            float minX = plan.Min(p => p.Where((v, i) => i % 2 == 0).Min()), maxX = plan.Max(p => p.Where((v, i) => i % 2 == 0).Max());
            float minZ = plan.Min(p => p.Where((v, i) => i % 2 == 1).Min()), maxZ = plan.Max(p => p.Where((v, i) => i % 2 == 1).Max());
            float scale = Mathf.Min(Mathf.Min((PlanW - 50f) / (maxX - minX), (PlanH - 50f) / (maxZ - minZ)), 40f);
            float ox = PlanW / 2f - (minX + maxX) / 2f * scale, oz = PlanH / 2f - (minZ + maxZ) / 2f * scale;
            foreach (var p in plan)
            {
                int n = p.Length / 2;
                var c = Enumerable.Range(0, n).Select(i => new Vector2(ox + p[i * 2] * scale, oz + p[i * 2 + 1] * scale)).ToArray();
                int x0 = Mathf.Max(0, (int)c.Min(v => v.x) - 2), x1 = Mathf.Min(PlanW - 1, (int)c.Max(v => v.x) + 2), y0 = Mathf.Max(0, (int)c.Min(v => v.y) - 2), y1 = Mathf.Min(PlanH - 1, (int)c.Max(v => v.y) + 2);
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        // distance to the nearest edge, positive inside, whichever way round the corners run
                        float left = float.MaxValue, right = float.MaxValue;
                        for (int i = 0; i < n; i++)
                        {
                            Vector2 a = c[i], e = c[(i + 1) % n] - a;
                            float d = (e.x * (y + 0.5f - a.y) - e.y * (x + 0.5f - a.x)) / e.magnitude;
                            left = Mathf.Min(left, d);
                            right = Mathf.Min(right, -d);
                        }
                        float inside = Mathf.Max(left, right);
                        if (inside > 1f) { if (!Same(px[y * PlanW + x], line)) px[y * PlanW + x] = fill; }
                        else if (inside > -1f) px[y * PlanW + x] = line;
                    }
            }
            var texture = new Texture2D(PlanW, PlanH, TextureFormat.RGBA32, false);
            texture.SetPixels32(px);
            var png = texture.EncodeToPNG();
            UnityEngine.Object.Destroy(texture);
            return png;
        }

        private static bool Same(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b;

        // ---------- pictures ----------

        private uint Image(string key, Func<byte[]> make)
        {
            uint crc;
            if (_images.TryGetValue(key, out crc)) return crc;
            try { var bytes = make(); crc = bytes == null || bytes.Length == 0 ? 0 : UiKit.Store(bytes); }
            catch (Exception e) { PrintWarning("Picture " + key + ": " + e.Message); }
            return _images[key] = crc;
        }

        private uint PhotoCrc(string id) => Image("photo" + id, () => Convert.FromBase64String(Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, string>>(PhotoFolder + id)["jpg"]));
        private uint PlanCrc(Entry e) => e.Plan.Count == 0 ? 0 : Image("plan" + e.Id, () => PlanPng(e.Plan));
        private uint Cover(Entry e) => e.Photos.Count > 0 ? PhotoCrc(e.Photos[0]) : PlanCrc(e);

        private void TakePhoto(BasePlayer player, Entry e)
        {
            if (e.Photos.Count >= MaxPhotos) { Warn(player, "Only " + MaxPhotos + " photos each. Delete one first."); return; }
            var wait = new Waiting { Entry = e.Id };
            bool has = player.inventory.containerMain.itemList.Concat(player.inventory.containerBelt.itemList).Any(i => i.info.shortname == "tool.instant_camera");
            if (!has)
            {
                var camera = ItemManager.CreateByName("tool.instant_camera", 1);
                if (camera != null) { wait.Camera = camera.uid.Value; player.GiveItem(camera); }
            }
            _waiting[player.userID] = wait;
            UiKit.Close(player);
            SendReply(player, "Take the camera in your hand and fly back until the whole base is in the picture. Your next photo goes to '" + UiKit.Plain(e.Name) + "'. /footprints brings you back.");
        }

        // BaseManager listens too: whoever asked for a photo in both menus gets the same one in both
        private void OnPhotoCaptured(PhotoEntity photo, Item item, BasePlayer player, byte[] imageData)
        {
            Waiting wait;
            if (player == null || !_waiting.TryGetValue(player.userID, out wait)) return;
            _waiting.Remove(player.userID);
            var e = Get(wait.Entry);
            if (e == null || !MayEdit(player, e) || !AddPhoto(e, imageData)) { SendReply(player, "The photo could not be saved."); return; }
            timer.Once(1.5f, () =>
            {
                if (player == null || !player.IsConnected) return;
                player.inventory.containerMain.itemList.Concat(player.inventory.containerBelt.itemList).FirstOrDefault(i => i.uid.Value == wait.Camera)?.Remove();
                if (UiKit.PageOf(player) != null) return;
                var s = StateOf(player);
                s.Open = e.Id;
                s.Draft = null;
                s.Shot = e.Photos.Count - 1;
                Draw(player);
            });
        }

        private bool AddPhoto(Entry e, byte[] jpg)
        {
            if (jpg == null || jpg.Length == 0 || jpg.Length > MaxBytes || e.Photos.Count >= MaxPhotos) return false;
            string id = NewId();
            if (_testing) Image("photo" + id, () => jpg);
            else Interface.Oxide.DataFileSystem.WriteObject(PhotoFolder + id, new Dictionary<string, string> { { "jpg", Convert.ToBase64String(jpg) } });
            e.Photos.Add(id);
            Save();
            return true;
        }

        private void DropPhoto(string id)
        {
            uint crc;
            if (_images.TryGetValue("photo" + id, out crc) && crc != 0) FileStorage.server.Remove(CommunityEntity.ServerInstance.net.ID, crc);
            _images.Remove("photo" + id);
            if (_testing) return;
            string file = Path.Combine(Interface.Oxide.DataDirectory, PhotoFolder + id + ".json");
            if (File.Exists(file)) File.Delete(file);
        }

        private static string NewId() => Guid.NewGuid().ToString("N").Substring(0, 12);

        // ---------- adding, changing, deleting ----------

        // null = saved, else why not
        private string Store(BasePlayer player, Entry draft, out Entry saved)
        {
            saved = null;
            string name = Clean(draft.Name, NameLength);
            if (name == "") return "Give it a name first.";
            if (draft.Id != null)
            {
                var old = Get(draft.Id);
                if (old == null) return "It was deleted in the meantime.";
                if (!MayEdit(player, old)) return "Only its author can change it.";
                old.Name = name;
                old.Desc = Clean(draft.Desc, DescLength);
                saved = old;
            }
            else
            {
                if (!MayUpload(player)) return "Go to your build plot first.";
                if (draft.Parent != null && Get(draft.Parent)?.Parent != null || draft.Parent != null && Get(draft.Parent) == null) return "The footprint was deleted in the meantime.";
                if (_entries.Count(e => e.Owner == player.userID) >= MaxEach) return "You have " + MaxEach + " uploads. Delete one first.";
                saved = new Entry { Id = NewId(), Parent = draft.Parent, Owner = player.userID, Author = player.displayName, Name = name, Desc = Clean(draft.Desc, DescLength), Plan = draft.Plan, Created = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
                _entries.Add(saved);
            }
            Save();
            return null;
        }

        private bool Delete(BasePlayer player, Entry e)
        {
            if (!MayDelete(player, e)) return false;
            foreach (var gone in VariationsOf(e).Concat(new[] { e }).ToList())
            {
                foreach (var photo in gone.Photos) DropPhoto(photo);
                _images.Remove("plan" + gone.Id);
                _entries.Remove(gone);
            }
            Save();
            return true;
        }

        // ---------- commands ----------

        [ChatCommand("footprints")]
        private void CmdFootprints(BasePlayer player, string command, string[] args) => OpenFootprints(player);

        [ChatCommand("footprint")]
        private void CmdFootprint(BasePlayer player, string command, string[] args) => OpenFootprints(player);

        // the tab of the build menu
        private void OpenFootprints(BasePlayer player)
        {
            StateOf(player).AskDelete = false;
            Draw(player);
        }

        [ConsoleCommand("footprints.ui")]
        private void CmdUi(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null) return;
            var s = StateOf(player);
            var e = Get(s.Open);
            string action = arg.GetString(0);
            bool ask = s.AskDelete;
            // a field sends its text when the next button is pressed: no redraw, it would take that button away
            if (action == "name") { if (s.Draft != null) s.Draft.Name = Typed(arg); return; }
            if (action == "desc") { if (s.Draft != null) s.Draft.Desc = Typed(arg); return; }
            if (action == "find")
            {
                string typed = Typed(arg);
                if (typed == s.Query || s.Open != null || s.Draft != null) return;
                s.Query = typed;
                s.Page = 0;
                Draw(player);
                return;
            }
            s.AskDelete = false;
            switch (action)
            {
                case "list": s.Open = null; s.Draft = null; break;
                case "clear": s.Query = ""; s.Page = 0; break;
                case "page": s.Page += arg.GetInt(1); break;
                case "gallery": s.Gallery += arg.GetInt(1); break;
                case "open":
                    if (Get(arg.GetString(1)) == null) { Warn(player, "It was deleted in the meantime."); break; }
                    if (Get(arg.GetString(1)).Parent == null && e?.Parent != arg.GetString(1)) s.Gallery = 0;
                    s.Open = arg.GetString(1);
                    s.Draft = null;
                    s.Shot = 0;
                    break;
                case "shot": s.Shot = arg.GetInt(1); break;
                case "new":
                case "variation":
                    if (!MayUpload(player)) { Warn(player, "Go to your build plot first."); break; }
                    if (action == "variation" && (e == null || e.Parent != null)) break;
                    s.Draft = new Entry { Parent = action == "variation" ? e.Id : null, Plan = Scan(player) };
                    break;
                case "edit":
                    if (e != null && MayEdit(player, e)) s.Draft = new Entry { Id = e.Id, Parent = e.Parent, Name = e.Name, Desc = e.Desc, Plan = e.Plan };
                    break;
                case "cancel": s.Draft = null; break;
                case "save":
                case "savephoto":
                    if (s.Draft == null) break;
                    Entry saved;
                    string error = Store(player, s.Draft, out saved);
                    if (error != null) { Warn(player, error); break; }
                    s.Draft = null;
                    s.Open = saved.Id;
                    s.Shot = 0;
                    if (action == "savephoto") { TakePhoto(player, saved); return; }
                    break;
                case "photo":
                    if (e == null || !MayEdit(player, e)) break;
                    TakePhoto(player, e);
                    if (UiKit.PageOf(player) == null) return;
                    break;
                case "photodel":
                    if (e == null || !MayEdit(player, e) || s.Shot < 0 || s.Shot >= e.Photos.Count) break;
                    DropPhoto(e.Photos[s.Shot]);
                    e.Photos.RemoveAt(s.Shot);
                    s.Shot = 0;
                    Save();
                    break;
                case "delete": s.AskDelete = e != null && MayDelete(player, e); break;
                case "deleteyes":
                    if (!ask || e == null) break;
                    if (Delete(player, e)) s.Open = e.Parent;
                    break;
            }
            Draw(player);
        }

        private static string Typed(ConsoleSystem.Arg arg) => arg.Args == null ? "" : string.Join(" ", arg.Args.Skip(1).ToArray()).Trim();

        // ---------- pages ----------

        private void Draw(BasePlayer player)
        {
            var s = StateOf(player);
            var e = Get(s.Open);
            if (e == null) s.Open = null;
            UiKit.ShowBuild(player, PageName, !Tabs(player), true, ui =>
            {
                if (s.Draft != null) DrawForm(ui, s);
                else if (e == null) DrawList(ui, s, MayUpload(player));
                else if (e.Parent == null) DrawFootprint(ui, player, e, s);
                else DrawVariation(ui, player, e, s);
            });
        }

        private static string Bar(UiKit.Ui ui, string title, string note, string back)
        {
            string bar = ui.Panel(ui.Root, 0, 0, UiKit.BoardW, 44, ui.T.Window);
            ui.Outline(bar, 0, 0, UiKit.BoardW, 44, ui.T.Edge, 0);
            float x = 14f;
            if (back != null) { ui.Secondary(bar, 7, 7, 90, 30, "BACK", back, "chevron-left", 12); x = 110f; }
            string text = UiKit.Plain(title).ToUpperInvariant();
            ui.Text(bar, x, 0, 440, 44, text, 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            if (note != null) ui.Text(bar, x + Mathf.Min(440f, UiKit.Ui.Width(text, 18) * 0.92f + 14f), 0, 360, 44, note, 12, ui.T.Muted);
            return bar;
        }

        // a photo, else the plan, else an empty place for one
        private void Cover(UiKit.Ui ui, string parent, uint crc, float x, float y, float w, float h)
        {
            string box = ui.Panel(parent, x, y, w, h, ui.T.Fill);
            if (crc != 0) { ui.Photo(box, crc, 0, 0, w, h, 0); return; }
            ui.Icon(box, "camera", w / 2f - 14f, h / 2f - 20f, 28, ui.T.Faint);
            ui.Text(box, 0, h / 2f + 12f, w, 20, "No photo yet", 12, ui.T.Muted, TextAnchor.MiddleCenter);
        }

        private void Tile(UiKit.Ui ui, Entry e, float x, float y, float w, float h)
        {
            float photo = w * 9f / 16f;
            string card = ui.Tap(ui.Root, x, y, w, h, "footprints.ui open " + e.Id, ui.T.Window, ui.T.CardHover, ui.T.CardPressed, 0);
            Cover(ui, card, Cover(e), 0, 0, w, photo);
            ui.Text(card, 10, photo + 5, w - 20, 22, UiKit.Plain(e.Name), 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            int n = e.Parent == null ? VariationsOf(e).Count() : 0;
            ui.Text(card, 10, photo + 26, w - 20, 18, (e.Parent == null ? Amount(n, "variation") : e.Photos.Count > 1 ? e.Photos.Count + " photos" : e.Plan.Count > 0 ? Parts(e.Plan) : "Variation") + "  ·  by " + UiKit.Plain(e.Author ?? "somebody"), 12, e.Parent == null && n > 0 ? ui.T.Accent : ui.T.Muted);
            if (h - photo > 62f) ui.Text(card, 10, photo + 45, w - 20, h - photo - 50f, e.Desc == "" ? "-" : UiKit.Plain(e.Desc.Length > 76 ? e.Desc.Substring(0, 75).Trim() + "…" : e.Desc), 12, ui.T.Muted, TextAnchor.UpperLeft);
            ui.Outline(card, 0, 0, w, h, ui.T.Edge, 0);
        }

        private bool Matches(Entry e, string query)
        {
            var texts = VariationsOf(e).Concat(new[] { e }).Select(x => (x.Name + " " + x.Desc).ToLowerInvariant()).ToList();
            return query.ToLowerInvariant().Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).All(word => texts.Any(t => t.Contains(word)));
        }

        private static void Pager(UiKit.Ui ui, float x, float y, int page, int pages, string command)
        {
            if (pages < 2) return;
            ui.Secondary(ui.Root, x, y, 32, 28, null, page > 0 ? command + " -1" : null, "chevron-left", 13);
            ui.Text(ui.Root, x + 32, y, 76, 28, page + 1 + " / " + pages, 13, ui.T.Muted, TextAnchor.MiddleCenter);
            ui.Secondary(ui.Root, x + 108, y, 32, 28, null, page < pages - 1 ? command + " 1" : null, "chevron-right", 13);
        }

        private void DrawList(UiKit.Ui ui, State s, bool may)
        {
            var all = _entries.Where(e => e.Parent == null).ToList();
            var found = all.Where(e => Matches(e, s.Query)).OrderByDescending(e => VariationsOf(e).Count()).ThenBy(e => e.Name).ToList();
            string bar = Bar(ui, "Footprints", found.Count == all.Count ? all.Count + " uploaded, click one to see its variations" : found.Count + " of " + all.Count + " found", null);
            ui.Text(bar, 620, 0, 90, 44, "Search", 13, ui.T.Muted, TextAnchor.MiddleRight);
            ui.Field(bar, 720, 7, 240, 30, s.Query, "footprints.ui find", 40);
            ui.Secondary(bar, 964, 7, 30, 30, null, s.Query != "" ? "footprints.ui clear" : null, "x", 12);
            ui.Primary(bar, 1003, 7, 190, 30, "UPLOAD FOOTPRINT", may ? "footprints.ui new" : null, ui.T.Accent, "plus", 12);
            if (found.Count == 0)
            {
                string empty = ui.Panel(ui.Root, 0, 52, UiKit.BoardW, 516, ui.T.Window);
                ui.Outline(empty, 0, 0, UiKit.BoardW, 516, ui.T.Edge, 0);
                ui.Icon(empty, all.Count == 0 ? "layers" : "search", 583, 180, 34, ui.T.Faint);
                ui.Text(empty, 0, 226, UiKit.BoardW, 30, all.Count == 0 ? "No footprints yet" : "Nothing found", 20, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
                ui.Text(empty, 0, 260, UiKit.BoardW, 24, all.Count > 0 ? "Try another word." : may ? "Build one on your plot, a 2x2 for example, stand beside it and upload it." : "Go to your build plot to upload the first one.", 13, ui.T.Muted, TextAnchor.MiddleCenter);
                return;
            }
            int pages = (found.Count + PerPage - 1) / PerPage;
            s.Page = Mathf.Clamp(s.Page, 0, pages - 1);
            const float w = 294f, h = 241f;
            for (int i = 0; i < PerPage && s.Page * PerPage + i < found.Count; i++) Tile(ui, found[s.Page * PerPage + i], i % 4 * (w + 8f), 52f + i / 4 * (h + 8f), w, h - 4f);
            Pager(ui, 530, 540, s.Page, pages, "footprints.ui page");
        }

        private void DrawFootprint(UiKit.Ui ui, BasePlayer player, Entry e, State s)
        {
            var list = VariationsOf(e).ToList();
            string bar = Bar(ui, e.Name, Amount(list.Count, "variation"), "footprints.ui list");
            ui.Primary(bar, 1013, 7, 180, 30, "ADD VARIATION", MayUpload(player) ? "footprints.ui variation" : null, ui.T.Accent, "plus", 12);
            DrawInfo(ui, player, e, s, 0, 52, 380, 516, 214);

            if (list.Count == 0)
            {
                string empty = ui.Panel(ui.Root, 388, 52, 812, 516, ui.T.Window);
                ui.Outline(empty, 0, 0, 812, 516, ui.T.Edge, 0);
                ui.Icon(empty, "layers", 389, 180, 34, ui.T.Faint);
                ui.Text(empty, 0, 226, 812, 30, "No variations yet", 20, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
                ui.Text(empty, 0, 260, 812, 24, "Build a whole base on this footprint, with honeycomb for example, and add it.", 13, ui.T.Muted, TextAnchor.MiddleCenter);
                return;
            }
            int pages = (list.Count + PerGallery - 1) / PerGallery;
            s.Gallery = Mathf.Clamp(s.Gallery, 0, pages - 1);
            const float w = 265f, h = 237f;
            for (int i = 0; i < PerGallery && s.Gallery * PerGallery + i < list.Count; i++) Tile(ui, list[s.Gallery * PerGallery + i], 388f + i % 3 * (w + 8.5f), 52f + i / 3 * (h + 8f), w, h);
            Pager(ui, 724, 540, s.Gallery, pages, "footprints.ui gallery");
        }

        private void DrawVariation(UiKit.Ui ui, BasePlayer player, Entry e, State s)
        {
            var parent = Get(e.Parent);
            Bar(ui, e.Name, "Variation of " + UiKit.Plain(parent?.Name ?? "-"), "footprints.ui open " + e.Parent);
            // the photos, then the plan, all in one row to click through
            var shots = e.Photos.Select(PhotoCrc).ToList();
            if (e.Plan.Count > 0) shots.Add(PlanCrc(e));
            s.Shot = Mathf.Clamp(s.Shot, 0, Mathf.Max(0, shots.Count - 1));
            string left = ui.Panel(ui.Root, 0, 52, 812, 516, ui.T.Window);
            ui.Outline(left, 0, 0, 812, 516, ui.T.Edge, 0);
            const float w = 752f, h = 423f;
            Cover(ui, left, shots.Count > 0 ? shots[s.Shot] : 0, 30, 10, w, h);
            for (int i = 0; i < shots.Count; i++)
            {
                string small = ui.Pick(left, 30 + i * 108, 443, 102, 63, i == s.Shot, "footprints.ui shot " + i);
                if (shots[i] != 0) ui.Photo(small, shots[i], 3, 4, 96, 54, 0);
            }
            DrawInfo(ui, player, e, s, 820, 52, 380, 516, 0);
        }

        // name, description, author and what its author can do; cover = height of a picture on top, 0 = none
        private void DrawInfo(UiKit.Ui ui, BasePlayer player, Entry e, State s, float x, float y, float w, float h, float cover)
        {
            string card = ui.Panel(ui.Root, x, y, w, h, ui.T.Window);
            ui.Outline(card, 0, 0, w, h, ui.T.Edge, 0);
            float at = 12f;
            if (cover > 0f) { Cover(ui, card, Cover(e), 0, 0, w, cover); at = cover + 10f; }
            ui.Text(card, 14, at, w - 28, 26, UiKit.Plain(e.Name), 19, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(card, 14, at + 27, w - 28, 18, "by " + UiKit.Plain(e.Author ?? "somebody") + (e.Created != null ? ", " + e.Created : "") + (e.Plan.Count > 0 ? "  ·  " + Parts(e.Plan) : ""), 12, ui.T.Muted);
            ui.Text(card, 14, at + 54, w - 28, 150, e.Desc == "" ? "No description" : UiKit.Plain(e.Desc), 14, e.Desc == "" ? ui.T.Faint : ui.T.Text, TextAnchor.UpperLeft);
            bool edit = MayEdit(player, e);
            if (!edit && !MayDelete(player, e)) return;
            float half = (w - 36f) / 2f, low = h - 42f;
            if (s.AskDelete)
            {
                int n = VariationsOf(e).Count();
                ui.Text(card, 14, low - 30, w - 28, 24, n > 0 ? "Delete it with " + Amount(n, "variation") + "?" : "Delete it?", 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Primary(card, 14, low, half, 30, "DELETE", "footprints.ui deleteyes", UiKit.Pvp, "trash-2", 12);
                ui.Secondary(card, 22 + half, low, half, 30, "KEEP", "footprints.ui open " + e.Id, null, 12);
                return;
            }
            if (edit)
            {
                ui.Primary(card, 14, low - 36, half, 30, e.Photos.Count == 0 ? "TAKE PHOTO" : "ADD PHOTO", e.Photos.Count < MaxPhotos ? "footprints.ui photo" : null, ui.T.Accent, "camera", 12);
                ui.Secondary(card, 22 + half, low - 36, half, 30, "DELETE PHOTO", s.Shot < e.Photos.Count ? "footprints.ui photodel" : null, null, 12);
                ui.Secondary(card, 14, low, half, 30, "EDIT TEXT", "footprints.ui edit", null, 12);
            }
            ui.Danger(card, 22 + half, low, half, 30, "DELETE", "footprints.ui delete", "trash-2", 12);
        }

        private void DrawForm(UiKit.Ui ui, State s)
        {
            var d = s.Draft;
            var parent = Get(d.Parent);
            Bar(ui, d.Id != null ? "Edit " + d.Name : parent != null ? "New variation" : "New footprint", parent != null ? "of " + UiKit.Plain(parent.Name) : null, "footprints.ui cancel");
            string left = ui.Strip(ui.Root, 0, 52, 596, 516, "Foundations");
            uint crc = 0;
            if (d.Plan.Count > 0) crc = Image("plan" + (d.Id ?? "draft" + Checksum(d.Plan)), () => PlanPng(d.Plan));
            if (crc != 0) ui.Photo(left, crc, 10, 34, 576, 324, 0);
            else
            {
                string none = ui.Panel(left, 10, 34, 576, 324, ui.T.Fill);
                ui.Text(none, 0, 0, 576, 324, "No foundations found on your plot", 14, ui.T.Muted, TextAnchor.MiddleCenter);
            }
            ui.Text(left, 12, 368, 572, 22, Parts(d.Plan), 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            if (d.Id == null) ui.Text(left, 12, 394, 572, 60, "Taken from the base beside you on your plot. Parts more than " + (int)Gap + " m away count as another base. Wrong one? Go back, stand beside the right one and open this again.", 13, ui.T.Muted, TextAnchor.UpperLeft);

            string right = ui.Strip(ui.Root, 604, 52, 596, 516, "Text");
            ui.Text(right, 14, 36, 560, 20, "Name, up to " + NameLength + " letters", 13, ui.T.Muted);
            ui.Field(right, 14, 60, 568, 36, d.Name, "footprints.ui name", NameLength);
            ui.Text(right, 14, 112, 560, 20, "Description, up to " + DescLength + " letters", 13, ui.T.Muted);
            ui.Field(right, 14, 136, 568, 36, d.Desc, "footprints.ui desc", DescLength);
            ui.Text(right, 14, 182, 568, 40, parent != null || d.Parent != null ? "For example: The square is very useful for bunkers if a 3-square widegap is used." : "For example: 2x2, good start for two players.", 13, ui.T.Faint, TextAnchor.UpperLeft);
            if (d.Id == null)
            {
                ui.Primary(right, 14, 466, 340, 38, "SAVE AND TAKE PHOTO", "footprints.ui savephoto", ui.T.Accent, "camera", 13);
                ui.Secondary(right, 362, 466, 220, 38, "SAVE WITHOUT PHOTO", "footprints.ui save", null, 12);
            }
            else ui.Primary(right, 14, 466, 568, 38, "SAVE", "footprints.ui save", ui.T.Accent, "check", 13);
        }

        private static int Checksum(List<float[]> plan) { unchecked { int h = plan.Count; foreach (var p in plan) foreach (var v in p) h = h * 31 + v.GetHashCode(); return h; } }

        // ---------- checks ----------

        // offline pictures: RCON "uikit.preview"
        private void OnUiPreview(BasePlayer bot, Action<string> snap)
        {
            var kept = _entries;
            _testing = true;
            try
            {
                var two = Sample(bot, "2x2", "Good start for two players, easy to expand.", null, 2);
                _entries = new List<Entry> { two, Sample(bot, "Triangle core", "", null, 1), Sample(bot, "3x3", "Room for a big group.", null, 3) };
                _entries.Add(Sample(bot, "2x2 with full honeycomb", "The square is very useful for bunkers if a 3-square widegap is used.", two.Id, 4));
                _entries.Add(Sample(bot, "2x2 widegap", "Two rings.", two.Id, 6));
                var s = StateOf(bot);
                Action<string> draw = name => { Draw(bot); snap(name); };
                draw("footprints");
                s.Open = two.Id; draw("footprints-gallery");
                s.Open = _entries[3].Id; draw("footprints-variation");
                s.AskDelete = true; draw("footprints-delete");
                s.Draft = new Entry { Parent = two.Id, Name = "2x2 with honeycomb", Plan = two.Plan }; draw("footprints-form");
                _entries = new List<Entry>(); s.Draft = null; s.Open = null; draw("footprints-empty");
            }
            finally { _entries = kept; _testing = false; _states.Remove(bot.userID); }
        }

        private static Entry Sample(BasePlayer bot, string name, string desc, string parent, int size)
        {
            var e = new Entry { Id = NewId(), Parent = parent, Owner = bot.userID, Author = "Preview", Name = name, Desc = desc, Created = "2027-01-01" };
            for (int i = 0; i < size * size; i++) { float x = i % size * 3f, z = i / size * 3f; e.Plan.Add(new[] { x, z, x + 3f, z, x + 3f, z + 3f, x, z + 3f }); }
            e.Plan.Add(new[] { 0f, 0f, 3f, 0f, 1.5f, -2.598f });
            return e;
        }

        // RCON: uploading, variations, photos, who may change what, and the scan of real foundations. Nothing is written
        [ConsoleCommand("footprints.test")]
        private void CmdTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var bad = new List<string>();
            Action<bool, string> check = (ok, what) => { if (!ok) bad.Add(what); };
            var kept = _entries;
            var bots = new List<BasePlayer>();
            var blocks = new List<BuildingBlock>();
            _entries = new List<Entry>();
            _testing = true;
            try
            {
                for (ulong i = 0; i < 2; i++)
                {
                    var b = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", new Vector3(0f, 800f, 0f)) as BasePlayer;
                    b.enableSaving = false;
                    b.userID = 9300UL + i;
                    b.UserIDString = b.userID.ToString();
                    b.displayName = "Foot " + i;
                    b.Spawn();
                    bots.Add(b);
                }
                BasePlayer me = bots[0], other = bots[1];
                // without a plot nothing can be uploaded
                Entry two, full, no;
                check(Store(me, new Entry { Name = "2x2" }, out two) != null, "uploads without a plot");
                two = new Entry { Id = NewId(), Owner = me.userID, Name = "2x2" };
                full = new Entry { Id = NewId(), Owner = other.userID, Parent = two.Id, Name = "honeycomb", Desc = "useful for bunkers" };
                _entries.Add(two);
                _entries.Add(full);
                check(VariationsOf(two).Single() == full, "the variation is not in the gallery");
                check(Matches(two, "bunkers") && Matches(two, "2x2 honeycomb") && !Matches(two, "nothing"), "search");
                check(Store(other, new Entry { Id = two.Id, Name = "stolen" }, out no) != null && two.Name == "2x2", "a stranger renames it");
                check(Store(me, new Entry { Id = two.Id, Name = "  " }, out no) != null, "a name can be empty");
                check(Store(me, new Entry { Id = two.Id, Name = "2x2 core", Desc = new string('x', 999) }, out no) == null && two.Name == "2x2 core" && two.Desc.Length == DescLength, "editing");
                // photos: only the one that was asked for, up to the limit
                var png = PlanPng(Sample(me, "", "", null, 2).Plan);
                OnPhotoCaptured(null, null, me, png);
                check(two.Photos.Count == 0, "a photo nobody asked for is taken");
                _waiting[me.userID] = new Waiting { Entry = two.Id };
                OnPhotoCaptured(null, null, me, png);
                check(two.Photos.Count == 1 && Cover(two) != 0 && !_waiting.ContainsKey(me.userID), "the photo is not saved");
                _waiting[me.userID] = new Waiting { Entry = full.Id };
                OnPhotoCaptured(null, null, me, png);
                check(full.Photos.Count == 0, "a photo goes to the entry of somebody else");
                while (AddPhoto(two, png)) { }
                check(two.Photos.Count == MaxPhotos && !AddPhoto(full, new byte[0]), "photo limit");
                // a square with a triangle on it, one across a widegap, and another base
                var at = new Vector3(0f, 900f, 0f);
                var turn = Quaternion.Euler(0f, 30f, 0f);
                Action<string, Vector3> put = (name, spot) =>
                {
                    var b = GameManager.server.CreateEntity("assets/prefabs/building core/" + name + "/" + name + ".prefab", at + turn * spot, turn) as BuildingBlock;
                    b.enableSaving = false;
                    b.grounded = true;
                    b.Spawn();
                    blocks.Add(b);
                };
                put("foundation", Vector3.zero);
                put("foundation.triangle", new Vector3(0f, 0f, 1.5f));
                put("foundation", new Vector3(9f, 0f, 0f));
                put("foundation", new Vector3(30f, 0f, 0f));
                var plan = Scan(new Vector4(at.x, at.y, at.z, 50f), at);
                check(plan.Count(p => p.Length == 8) == 2 && plan.Count(p => p.Length == 6) == 1, "scan found " + Parts(plan));
                check(plan.Count > 0 && plan[0].All(v => Mathf.Abs(Mathf.Abs(v) - 1.5f) < 0.02f), "the plan is askew");
                check(plan.Where(p => p.Length == 6).All(p => Mathf.Abs(p[1] - 1.5f) < 0.02f && Mathf.Abs(p[5] - 4.1f) < 0.02f), "the triangle lies wrong");
                // deleting
                check(!Delete(other, two) && _entries.Count == 2, "a stranger deletes it");
                check(MayDelete(me, full) && !MayEdit(me, full), "the owner of a footprint cannot clear its gallery, or edits the text of others");
                check(Delete(me, two) && _entries.Count == 0, "the variations stay behind");
            }
            catch (Exception e) { bad.Add(e.ToString()); }
            finally
            {
                foreach (var b in blocks) if (!b.IsDestroyed) b.Kill();
                foreach (var b in bots) { _states.Remove(b.userID); _waiting.Remove(b.userID); if (!b.IsDestroyed) b.Kill(); }
                _entries = kept;
                _testing = false;
            }
            Puts("footprints.test: " + (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad.ToArray())));
        }
    }
}
