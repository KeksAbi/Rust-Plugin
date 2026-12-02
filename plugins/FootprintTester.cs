using System.Collections.Generic;
using System.Text;
using Oxide.Core;
using Oxide.Game.Rust.Cui;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Footprint Tester", "Alex", "1.6.1")]
    [Description("Save the foundation footprint of a base and test-place it anywhere with a preview")]
    public class FootprintTester : RustPlugin
    {
        // ---------- tuning knobs (guessed, tune on the server) ----------

        private const int MaxSaves = 5;
        private const float AimRange = 80f;
        private const float StandOut = 0.75f;         // lowest foundation top above the aimed point
        private const float RaiseStep = 0.25f;        // menu höher/tiefer moves the preview by this much
        private const float RaiseMax = 6f;            // up or down
        private const float NudgeMove = 0.5f;         // menu vor/zurück/links/rechts moves the preview by this much (m)
        private const float NudgeMax = 30f;
        private const int DefaultMode = 2;            // /footload Name without a mode
        private const string ModeTag = " | Modus ";
        private const float AreaMargin = 0.5f;        // tolerance around the pos1/pos2 rectangle
        private const float AreaHeight = 9f;          // foundations this far above/below pos1/pos2 still count
        private const float PreviewInterval = 0.5f;   // a moving preview is recalculated at most this often
        private const float StillRedraw = 2f;         // a preview that did not move is only redrawn this often
        private const int MaxReasonLabels = 12;       // red foundations that get their own reason label
        private const float SelectionInterval = 1f;
        private const string ToolItem = "rock";       // the held item; not hammer/planner, those have their own binds
        private const string ToolPrefix = "Footprint: ";
        private const int SnapDefault = 20;           // snap search radius in foundations
        private const int SnapMax = 100;
        private const int FillLines = 3;              // a foundation is filled with FillLines - 1 lines
        private const float NoBuildRange = 60f;
        private const float SnapGrid = 12f;           // coarse snap grid has about 2 * 12 + 1 points per side

        private int _groundMask;
        private int _constructionMask;
        private int _noBuildMask;
        private readonly Collider[] _noBuildBuffer = new Collider[8]; // ponytail: only the first 8 zones near the aim are drawn

        private Dictionary<ulong, List<Footprint>> _saves = new Dictionary<ulong, List<Footprint>>();
        private readonly Dictionary<ulong, Selection> _selections = new Dictionary<ulong, Selection>();
        private readonly Dictionary<ulong, PreviewState> _previews = new Dictionary<ulong, PreviewState>();

        // ---------- data ----------

        private class Piece
        {
            public string Prefab;
            public float X, Y, Z;                     // pivot in footprint space; Y is above the lowest pivot
            public float Yaw;                         // relative to the footprint's forward
            public int Grade;
            public ulong Skin;
            public float Top;                         // top of the piece above its pivot (local bounds)
            public List<float> Corners = new List<float>(); // x,z pairs in piece-local space
            public int Group;                         // pieces of one original building share a group
            public int Support = -1;                  // cupboards: index of the foundation they stand on
        }

        private class Footprint
        {
            public string Name;
            public List<Piece> Foundations = new List<Piece>();
            public List<Piece> Cupboards = new List<Piece>();
        }

        private class Selection
        {
            public string Name;
            public BuildingBlock Pos1, Pos2;
            public List<BuildingBlock> Foundations = new List<BuildingBlock>();
            public List<BaseEntity> Cupboards = new List<BaseEntity>();
        }

        private class PreviewState
        {
            public float Raise, Turn, Right, Forward; // nudges from the menu
            public int SnapRadius = SnapDefault;
            public float SnapLimit = 0.5f;            // snap: no foundation more than this share of its top under ground
            public float Tolerance = FootLevels.DefaultTolerance; // share of a foundation's top that may be under ground
            public string LastKey;                    // aim, view and settings of the last calculated preview
            public Plan LastPlan;
            public float NextDraw;
            public Plan Locked;                       // locked hologram: stays put, also without the tool, until built or unlocked
            public Footprint LockedFp;
            public string HudText;                    // text in the on-screen box, redrawn only when it changes
        }

        // ---------- setup ----------

        private void Init()
        {
            _groundMask = LayerMask.GetMask("Terrain", "World");
            _constructionMask = LayerMask.GetMask("Construction");
            _noBuildMask = Rust.Layers.Mask.Prevent_Building;
            try { _saves = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, List<Footprint>>>(Name); }
            catch (System.Exception e) { PrintWarning("Could not read footprints, starting empty: " + e.Message); }
            if (_saves == null) _saves = new Dictionary<ulong, List<Footprint>>();
        }

        private void OnServerInitialized()
        {
            timer.Every(PreviewInterval, PreviewTick);
            timer.Every(SelectionInterval, SelectionTick);
        }

        private void Unload()
        {
            SaveData();
            foreach (var player in BasePlayer.activePlayerList) { CuiHelper.DestroyUi(player, HudUi); CuiHelper.DestroyUi(player, MenuUi); }
        }

        private void SaveData() => Interface.Oxide.DataFileSystem.WriteObject(Name, _saves);

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            ulong id = player.userID;
            _selections.Remove(id);
            _previews.Remove(id);
        }

        private List<Footprint> SavesOf(BasePlayer player)
        {
            ulong id = player.userID;
            List<Footprint> list;
            if (!_saves.TryGetValue(id, out list)) _saves[id] = list = new List<Footprint>();
            return list;
        }

        private Footprint FindSave(BasePlayer player, string name)
        {
            foreach (var fp in SavesOf(player))
                if (string.Equals(fp.Name, name, System.StringComparison.OrdinalIgnoreCase)) return fp;
            return null;
        }

        // ---------- commands ----------

        [ChatCommand("foot")]
        private void CmdFoot(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (!player.IsAdmin) { SendReply(player, "Nur für Admins."); return; }
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            var rest = args.Length > 1 ? args[1] : null;
            switch (sub)
            {
                case "save": StartSave(player, rest); break;
                case "setpos1": SetPos(player, 1); break;
                case "setpos2": SetPos(player, 2); break;
                case "confirm": Confirm(player); break;
                case "cancel":
                    _selections.Remove(player.userID);
                    SendReply(player, "Footprint-Auswahl abgebrochen.");
                    break;
                case "load": Load(player, rest, args.Length > 2 ? args[2] : null); break;
                case "delete": Delete(player, rest); break;
                case "snap": SnapBuild(player, rest); break;
                case "tol": SetTolerance(player, rest); break;
                case "lock": ToggleLock(player); break;
                default: Usage(player); break;
            }
        }

        [ChatCommand("footload")]
        private void CmdFootLoad(BasePlayer player, string command, string[] args)
        {
            if (player != null && player.IsAdmin) Load(player, args.Length > 0 ? args[0] : null, args.Length > 1 ? args[1] : null);
        }

        [ChatCommand("footdelete")]
        private void CmdFootDelete(BasePlayer player, string command, string[] args)
        {
            if (player != null && player.IsAdmin) Delete(player, args.Length > 0 ? args[0] : null);
        }

        [ChatCommand("footconfirm")]
        private void CmdFootConfirm(BasePlayer player, string command, string[] args)
        {
            if (player != null && player.IsAdmin) Confirm(player);
        }

        private void Usage(BasePlayer player)
        {
            SendReply(player,
                "<color=#ffb400>Footprint Tester</color>\n" +
                "<color=#ffd966>/foot save Name</color>  Auswahl starten, dann 2 Foundations mit dem Hammer schlagen\n" +
                "<color=#ffd966>/foot setpos1 | setpos2</color>  Ecke auf die Foundation setzen, auf die du schaust\n" +
                "<color=#ffd966>/foot confirm</color>  Auswahl speichern\n" +
                "<color=#ffd966>/footload [Name] [1|2|3]</color>  Liste oder Werkzeug (Linksklick = bauen)\n" +
                "    Modus: 1 = ignoriert Terrain, 2 = passt Höhe an (Standard), 3 = nur eben\n" +
                "<color=#ffd966>/footdelete Name</color>  löschen (max. " + MaxSaves + " gespeichert)\n" +
                "<color=#ffd966>/foot snap [1-" + SnapMax + "]</color>  mit Werkzeug: besten Platz im Umkreis suchen und sofort bauen (Standard " + SnapDefault + ")\n" +
                "<color=#ffd966>/foot lock</color>  Vorschau hier festhalten (auch ohne Werkzeug) oder wieder lösen\n" +
                "<color=#ffd966>/foot tol 0-100</color>  wie viel % der Oberfläche einer Foundation im Boden sein darf (Standard 20)\n" +
                "    Mausrad-Klick mit Werkzeug = Menü: Modus, drehen, schieben, Höhe, Snap\n" +
                "<color=#ffd966>/foot cancel</color>  Auswahl abbrechen");
        }

        private static bool ValidName(string name)
        {
            return name != null && System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z0-9_-]{1,24}$");
        }

        private void StartSave(BasePlayer player, string name)
        {
            if (!ValidName(name)) { SendReply(player, "Benutzung: /foot save Name (Buchstaben, Zahlen, _ oder -, max. 24)"); return; }
            if (FindSave(player, name) == null && SavesOf(player).Count >= MaxSaves)
            {
                SendReply(player, "Du hast schon " + MaxSaves + " Footprints. Lösch erst einen mit /footdelete Name.");
                return;
            }
            _selections[player.userID] = new Selection { Name = name };
            SendReply(player, "Footprint '" + name + "': schlag die erste Ecken-Foundation mit dem Hammer (nochmal schlagen = abwählen).");
        }

        private Selection SelectionOf(BasePlayer player)
        {
            Selection sel;
            if (_selections.TryGetValue(player.userID, out sel)) return sel;
            SendReply(player, "Erst /foot save Name.");
            return null;
        }

        // ---------- selection ----------

        // while selecting, the hammer only marks foundations: no repair, no upgrade menu damage
        private object OnHammerHit(BasePlayer player, HitInfo info)
        {
            if (player == null || info == null) return null;
            Selection sel;
            if (!_selections.TryGetValue(player.userID, out sel)) return null;
            var block = info.HitEntity as BuildingBlock;
            if (!IsFoundation(block)) return null;
            if (block == sel.Pos1) { sel.Pos1 = null; SendReply(player, "Ecke 1 abgewählt."); }
            else if (block == sel.Pos2) { sel.Pos2 = null; SendReply(player, "Ecke 2 abgewählt."); }
            else if (sel.Pos1 == null) { sel.Pos1 = block; SendReply(player, "Ecke 1 markiert."); }
            else { sel.Pos2 = block; SendReply(player, "Ecke 2 markiert."); }
            UpdateArea(player, sel);
            return true;
        }

        private void SetPos(BasePlayer player, int which)
        {
            var sel = SelectionOf(player);
            if (sel == null) return;
            RaycastHit hit;
            var block = Physics.Raycast(player.eyes.HeadRay(), out hit, 20f, _constructionMask, QueryTriggerInteraction.Ignore)
                ? hit.GetEntity() as BuildingBlock : null;
            if (!IsFoundation(block)) { SendReply(player, "Schau auf eine Foundation (max. 20 m)."); return; }
            if (which == 1) sel.Pos1 = block; else sel.Pos2 = block;
            SendReply(player, "Ecke " + which + " gesetzt.");
            UpdateArea(player, sel);
        }

        // all foundations (and cupboards) whose centre lies in the world-aligned rectangle between the two corners
        private void UpdateArea(BasePlayer player, Selection sel)
        {
            sel.Foundations.Clear();
            sel.Cupboards.Clear();
            if (sel.Pos1 == null || sel.Pos1.IsDestroyed || sel.Pos2 == null || sel.Pos2.IsDestroyed) return;
            Vector3 a = FoundationCenter(sel.Pos1), b = FoundationCenter(sel.Pos2);
            float minX = Mathf.Min(a.x, b.x) - AreaMargin, maxX = Mathf.Max(a.x, b.x) + AreaMargin;
            float minZ = Mathf.Min(a.z, b.z) - AreaMargin, maxZ = Mathf.Max(a.z, b.z) + AreaMargin;
            float minY = Mathf.Min(a.y, b.y) - AreaHeight, maxY = Mathf.Max(a.y, b.y) + AreaHeight;
            Vector3 mid = (a + b) / 2f;
            float radius = new Vector2(maxX - minX, maxZ - minZ).magnitude / 2f + 3f;

            var found = new List<BaseEntity>();
            Vis.Entities(mid, radius + AreaHeight, found, LayerMask.GetMask("Construction", "Deployed"));
            foreach (var entity in found)
            {
                if (entity == null || entity.IsDestroyed) continue;
                var block = entity as BuildingBlock;
                Vector3 c = block != null ? FoundationCenter(block) : entity.transform.position;
                if (c.x < minX || c.x > maxX || c.z < minZ || c.z > maxZ || c.y < minY || c.y > maxY) continue;
                if (block != null) { if (IsFoundation(block) && !sel.Foundations.Contains(block)) sel.Foundations.Add(block); }
                else if (entity.ShortPrefabName.StartsWith("cupboard.tool") && !sel.Cupboards.Contains(entity)) sel.Cupboards.Add(entity);
            }
            SendReply(player, string.Format("Bereich: {0} Foundations, {1} TCs. Speichern mit /foot confirm.", sel.Foundations.Count, sel.Cupboards.Count));
        }

        private void SelectionTick()
        {
            foreach (var pair in _selections)
            {
                var player = BasePlayer.FindByID(pair.Key);
                if (player == null || !player.IsConnected) continue;
                DrawSelection(player, pair.Value, SelectionInterval + 0.1f);
            }
        }

        // a sphere on every corner joined by thick orange edges, visible from far away; shared corners and edges
        // are drawn once, and the corners of the two picked foundations get bigger spheres
        private static void DrawSelection(BasePlayer player, Selection sel, float duration)
        {
            var corners = new Dictionary<Vector3Int, Vector3>();
            var big = new HashSet<Vector3Int>();
            var edges = new HashSet<string>();
            var blocks = new List<BuildingBlock>(sel.Foundations);
            if (sel.Pos1 != null && !blocks.Contains(sel.Pos1)) blocks.Add(sel.Pos1);
            if (sel.Pos2 != null && !blocks.Contains(sel.Pos2)) blocks.Add(sel.Pos2);
            foreach (var block in blocks)
            {
                if (block == null || block.IsDestroyed) continue;
                var pts = FoundationCorners(block);
                if (pts.Count < 3) continue;
                Vector3 mid = Vector3.zero;
                foreach (var p in pts) mid += p;
                mid /= pts.Count;
                pts.Sort((a, b) => Mathf.Atan2(a.z - mid.z, a.x - mid.x).CompareTo(Mathf.Atan2(b.z - mid.z, b.x - mid.x)));
                float y = block.transform.position.y + block.bounds.max.y + 0.1f;
                bool picked = block == sel.Pos1 || block == sel.Pos2;
                for (int i = 0; i < pts.Count; i++)
                {
                    Vector3 a = new Vector3(pts[i].x, y, pts[i].z);
                    Vector3 b = new Vector3(pts[(i + 1) % pts.Count].x, y, pts[(i + 1) % pts.Count].z);
                    Vector3Int ka = CornerKey(a), kb = CornerKey(b);
                    corners[ka] = a;
                    if (picked) big.Add(ka);
                    string edge = ka.GetHashCode() < kb.GetHashCode() ? ka + "|" + kb : kb + "|" + ka;
                    if (edges.Add(edge)) ThickLine(player, duration, Orange, a, b);
                }
            }
            foreach (var corner in corners)
                player.SendConsoleCommand("ddraw.sphere", duration, Orange, corner.Value, big.Contains(corner.Key) ? 0.45f : 0.25f);
        }

        // 10 cm grid, so neighbouring foundations share their corner keys
        private static Vector3Int CornerKey(Vector3 p) =>
            new Vector3Int(Mathf.RoundToInt(p.x * 10f), Mathf.RoundToInt(p.y * 10f), Mathf.RoundToInt(p.z * 10f));

        // ddraw lines are 1 px wide, so a thick edge is five parallel lines
        private static void ThickLine(BasePlayer player, float duration, Color colour, Vector3 a, Vector3 b)
        {
            Vector3 side = Vector3.Cross(b - a, Vector3.up).normalized * 0.04f, up = Vector3.up * 0.04f;
            Line(player, duration, colour, a, b);
            Line(player, duration, colour, a + side, b + side);
            Line(player, duration, colour, a - side, b - side);
            Line(player, duration, colour, a + up, b + up);
            Line(player, duration, colour, a - up, b - up);
        }

        // the placement mode is picked when loading (/footload Name 1|2|3), so saving needs none
        private void Confirm(BasePlayer player)
        {
            var sel = SelectionOf(player);
            if (sel == null) return;
            sel.Foundations.RemoveAll(b => b == null || b.IsDestroyed);
            if (sel.Foundations.Count == 0) { SendReply(player, "Noch kein Bereich: markier 2 Foundations."); return; }

            var fp = BuildFootprint(sel, Yaw(player));
            var saves = SavesOf(player);
            saves.RemoveAll(f => string.Equals(f.Name, fp.Name, System.StringComparison.OrdinalIgnoreCase));
            if (saves.Count >= MaxSaves) { SendReply(player, "Max. " + MaxSaves + " Footprints. Lösch erst einen."); return; }
            saves.Add(fp);
            SaveData();
            _selections.Remove(player.userID);
            SendReply(player, string.Format("Footprint '{0}' gespeichert ({1} Foundations, {2} TCs). Laden mit /footload {0} 1|2|3",
                fp.Name, fp.Foundations.Count, fp.Cupboards.Count));
        }

        // footprint space: origin at the foundations' centre (x/z) and the lowest pivot (y), forward = the saver's view
        private Footprint BuildFootprint(Selection sel, float yaw)
        {
            var fp = new Footprint { Name = sel.Name };
            Vector3 origin = Vector3.zero;
            float minY = float.MaxValue;
            foreach (var b in sel.Foundations)
            {
                origin += b.transform.position;
                minY = Mathf.Min(minY, b.transform.position.y);
            }
            origin /= sel.Foundations.Count;
            origin.y = minY;
            var inverse = Quaternion.Euler(0f, -yaw, 0f);
            var groups = new Dictionary<uint, int>();

            foreach (var b in sel.Foundations)
            {
                Vector3 local = inverse * (b.transform.position - origin);
                int group;
                uint buildingId = (uint)b.buildingID;
                if (!groups.TryGetValue(buildingId, out group)) groups[buildingId] = group = groups.Count;
                var piece = new Piece
                {
                    Prefab = b.PrefabName, X = local.x, Y = b.transform.position.y - minY, Z = local.z,
                    Yaw = b.transform.eulerAngles.y - yaw, Grade = (int)b.grade, Skin = b.skinID,
                    Top = b.bounds.max.y, Group = group
                };
                foreach (var corner in FoundationCorners(b))
                {
                    Vector3 c = b.transform.InverseTransformPoint(corner);
                    piece.Corners.Add(c.x);
                    piece.Corners.Add(c.z);
                }
                fp.Foundations.Add(piece);
            }

            foreach (var tc in sel.Cupboards)
            {
                if (tc == null || tc.IsDestroyed) continue;
                // the cupboard follows the foundation under it, so it moves along when that one changes level
                int support = -1;
                float best = float.MaxValue;
                for (int i = 0; i < sel.Foundations.Count; i++)
                {
                    var f = sel.Foundations[i];
                    float d = Dist2D(FoundationCenter(f), tc.transform.position);
                    if (f.transform.position.y <= tc.transform.position.y + 0.5f && d < best) { best = d; support = i; }
                }
                if (support < 0) continue;
                var baseBlock = sel.Foundations[support];
                Vector3 offset = inverse * (tc.transform.position - baseBlock.transform.position);
                fp.Cupboards.Add(new Piece
                {
                    Prefab = tc.PrefabName, X = offset.x, Y = offset.y, Z = offset.z,
                    Yaw = tc.transform.eulerAngles.y - yaw, Skin = tc.skinID,
                    Group = fp.Foundations[support].Group, Support = support
                });
            }
            return fp;
        }

        // ---------- load / delete ----------

        private void Load(BasePlayer player, string name, string modeText)
        {
            var saves = SavesOf(player);
            if (string.IsNullOrEmpty(name))
            {
                if (saves.Count == 0) { SendReply(player, "Keine Footprints gespeichert. Start mit /foot save Name."); return; }
                var sb = new StringBuilder("<color=#ffb400>Deine Footprints</color> (" + saves.Count + "/" + MaxSaves + ")");
                foreach (var f in saves)
                    sb.Append("\n<color=#ffd966>" + f.Name + "</color>  " + f.Foundations.Count + " Foundations, " + f.Cupboards.Count + " TCs");
                sb.Append("\nLaden: /footload Name 1|2|3 (1 = ignoriert Terrain, 2 = passt Höhe an, 3 = nur eben)");
                SendReply(player, sb.ToString());
                return;
            }
            int mode = DefaultMode;
            if (modeText != null && (!int.TryParse(modeText, out mode) || mode < 1 || mode > 3))
            {
                SendReply(player, "Modus 1, 2 oder 3: /footload Name 1|2|3 (1 = ignoriert Terrain, 2 = passt Höhe an, 3 = nur eben)");
                return;
            }
            var fp = FindSave(player, name);
            if (fp == null) { SendReply(player, "Kein Footprint '" + name + "'. Liste: /footload"); return; }
            var item = ItemManager.CreateByName(ToolItem, 1);
            if (item == null) { SendReply(player, "Werkzeug-Item '" + ToolItem + "' fehlt im Spiel."); return; }
            item.name = ToolPrefix + fp.Name + ModeTag + mode;
            item.MarkDirty();
            player.GiveItem(item);
            SendReply(player, "Footprint-Werkzeug '" + fp.Name + "' Modus " + mode + " in deinem Inventar. Halt es in der Hand: Linksklick = bauen, Mausrad-Klick = Menü (drehen, schieben, Höhe, Snap).");
        }

        private void Delete(BasePlayer player, string name)
        {
            if (string.IsNullOrEmpty(name)) { SendReply(player, "Benutzung: /footdelete Name"); return; }
            int removed = SavesOf(player).RemoveAll(f => string.Equals(f.Name, name, System.StringComparison.OrdinalIgnoreCase));
            SaveData();
            SendReply(player, removed > 0 ? "Footprint '" + name + "' gelöscht." : "Kein Footprint '" + name + "'.");
        }

        // ---------- held tool: preview, menu, place ----------

        // the tool's name carries the footprint and the mode it was loaded with: "Footprint: Name | Modus 2"
        private Footprint HeldFootprint(BasePlayer player, out int mode)
        {
            mode = DefaultMode;
            var item = player != null ? player.GetActiveItem() : null;
            if (item == null || item.info.shortname != ToolItem || item.name == null || !item.name.StartsWith(ToolPrefix)) return null;
            string rest = item.name.Substring(ToolPrefix.Length);
            int tag = rest.LastIndexOf(ModeTag);
            if (tag >= 0)
            {
                int.TryParse(rest.Substring(tag + ModeTag.Length), out mode);
                rest = rest.Substring(0, tag);
            }
            if (mode < 1 || mode > 3) mode = DefaultMode;
            return FindSave(player, rest);
        }

        private PreviewState PreviewOf(BasePlayer player)
        {
            ulong id = player.userID;
            PreviewState state;
            if (!_previews.TryGetValue(id, out state)) _previews[id] = state = new PreviewState();
            return state;
        }

        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (input == null || !player.IsAdmin) return;
            bool fire = input.WasJustPressed(BUTTON.FIRE_PRIMARY);
            bool middle = input.WasJustPressed(BUTTON.FIRE_THIRD);
            if (!fire && !middle) return;
            int mode;
            var fp = HeldFootprint(player, out mode);
            if (fp == null) return;
            if (middle) ShowMenu(player, fp, mode);
            else Place(player, fp, mode, PreviewOf(player));
        }

        // The plan is only recalculated when aim, view or a setting changed (at most every PreviewInterval);
        // a still preview is just redrawn every StillRedraw seconds. Keeps raycasts and draw commands low.
        private void PreviewTick()
        {
            float now = Time.realtimeSinceStartup;
            foreach (var player in BasePlayer.activePlayerList)
            {
                if (player == null || !player.IsAdmin) continue;
                PreviewState known;
                _previews.TryGetValue(player.userID, out known);
                if (known != null && known.Locked != null)
                {
                    if (now < known.NextDraw) continue;
                    known.NextDraw = now + StillRedraw;
                    DrawLocked(player, known, StillRedraw + 0.1f);
                    continue;
                }
                int mode;
                var fp = HeldFootprint(player, out mode);
                if (fp == null)
                {
                    if (known != null) ShowHud(player, known, null);
                    continue;
                }
                var state = PreviewOf(player);
                Vector3 aim;
                Quaternion rotation;
                if (!BaseAim(player, state, out aim, out rotation)) continue;
                string key = string.Format("{0}|{1}|{2:0}|{3:0}|{4:0}|{5:0}|{6}|{7}|{8}|{9}|{10}", fp.Name, mode, aim.x * 2f, aim.y * 2f, aim.z * 2f,
                    rotation.eulerAngles.y / 3f, state.Turn, state.Right, state.Forward, state.Raise, state.Tolerance);
                bool moved = key != state.LastKey || state.LastPlan == null;
                if (!moved && now < state.NextDraw) continue;
                if (moved)
                {
                    state.LastPlan = MakePlan(player, fp, mode, state, null);
                    state.LastKey = key;
                }
                var plan = state.LastPlan;
                if (plan == null) continue;
                // a moving preview gets short-lived lines, a still one lines that last until the next redraw
                float duration = (moved ? PreviewInterval : StillRedraw) + 0.1f;
                state.NextDraw = now + (moved ? PreviewInterval : StillRedraw);
                DrawPlan(player, fp, plan, duration);
                bool blocked = plan.Status == FootLevels.Status.Blocked;
                ShowHud(player, state, "<b>" + fp.Name + "</b>  Modus " + mode + "  im Boden max. " + Mathf.RoundToInt(state.Tolerance * 100f) + "%  (Mausrad-Klick = Menü)\n" +
                    (blocked ? "<color=#ff4030>geht nicht: " + plan.Reason + "</color>\n" : "") +
                    (plan.BadCount > 0 ? plan.BadCount + " rot: " + ReasonSummary(plan) : "alles passt") +
                    "\n" + Legend);
                DrawNoBuild(player, plan.Ring, duration);
            }
        }

        // "2x No-Build-Zone, 3x zu tief im Boden" from the per-foundation reasons
        private static string ReasonSummary(Plan plan)
        {
            var counts = new Dictionary<string, int>();
            foreach (var why in plan.Why)
            {
                if (why == null) continue;
                string kind = why.StartsWith("zu tief") ? "zu tief im Boden" : why;
                int c;
                counts.TryGetValue(kind, out c);
                counts[kind] = c + 1;
            }
            var parts = new List<string>();
            foreach (var pair in counts) parts.Add(pair.Value + "x " + pair.Key);
            return string.Join(", ", parts.ToArray());
        }

        private class Plan
        {
            public List<Vector3> Positions = new List<Vector3>();
            public List<Quaternion> Rotations = new List<Quaternion>();
            public List<Vector3> CupboardPositions = new List<Vector3>();
            public List<Quaternion> CupboardRotations = new List<Quaternion>();
            public bool[] Bad;                         // per foundation: does not fit the ground or cannot go there
            public string[] Why;                       // per foundation: why it is red, else null
            public int BadCount;
            public int[] Levels;                       // per foundation: half-wall steps up or down
            public Vector3 Ring;                        // the aimed point with the nudges
            public Vector3 Centre;
            public FootLevels.Status Status;
            public string Reason;
        }

        private bool AimPoint(BasePlayer player, out Vector3 point)
        {
            RaycastHit hit;
            bool ok = Physics.Raycast(player.eyes.HeadRay(), out hit, AimRange, _groundMask | _constructionMask, QueryTriggerInteraction.Ignore);
            point = ok ? hit.point : Vector3.zero;
            return ok;
        }

        // the aimed point moved by the nudges, and the footprint's rotation: the view plus the turn nudge
        private bool BaseAim(BasePlayer player, PreviewState state, out Vector3 aim, out Quaternion rotation)
        {
            rotation = Quaternion.Euler(0f, Yaw(player) + state.Turn, 0f);
            if (!AimPoint(player, out aim)) return false;
            if (state.Right != 0f || state.Forward != 0f)
            {
                aim += rotation * new Vector3(state.Right, 0f, state.Forward);
                aim.y = GroundAt(aim);
            }
            return true;
        }

        private static readonly float[] SampleRings = { 0.5f, 0.95f };

        // Ground heights spread over each foundation's top surface: the centre plus points halfway and almost at
        // every corner (9 for a square), so "buried" is the share of the surface under the ground. Each
        // foundation's top at level 0 goes to tops. fast = one raycast per foundation plus the heightmap (snap
        // search), otherwise raycasts everywhere. Returns how many foundations stand in water (> 0.5 m).
        private int SampleGround(Footprint fp, Vector3 aim, Quaternion rotation, float raise, bool fast, float[][] grounds, float[] tops)
        {
            int wet = 0;
            var samples = new List<float>();
            for (int i = 0; i < fp.Foundations.Count; i++)
            {
                var p = fp.Foundations[i];
                Vector3 pivot = PivotAt(aim, rotation, p, raise, 0);
                tops[i] = pivot.y + p.Top;
                var q = rotation * Quaternion.Euler(0f, p.Yaw, 0f);
                int corners = p.Corners.Count / 2;
                var cornerPoints = new Vector3[corners];
                Vector3 sum = Vector3.zero;
                for (int c = 0; c < corners; c++)
                {
                    cornerPoints[c] = pivot + q * new Vector3(p.Corners[2 * c], 0f, p.Corners[2 * c + 1]);
                    sum += cornerPoints[c];
                }
                Vector3 centre = corners > 0 ? sum / corners : pivot;
                samples.Clear();
                // fast: one raycast at the centre; when it hits a rock (above the terrain) the whole foundation
                // counts as standing on that rock, the other points come from the cheap heightmap
                float centreGround = GroundAt(centre);
                float rock = fast && centreGround > TerrainMeta.HeightMap.GetHeight(centre) + 0.3f ? centreGround : float.MinValue;
                samples.Add(centreGround);
                foreach (var corner in cornerPoints)
                    foreach (float t in SampleRings)
                    {
                        Vector3 at = Vector3.Lerp(centre, corner, t);
                        samples.Add(fast ? Mathf.Max(rock, TerrainMeta.HeightMap.GetHeight(at)) : GroundAt(at));
                    }
                grounds[i] = samples.ToArray();
                if (TerrainMeta.WaterMap.GetHeight(centre) > TerrainMeta.HeightMap.GetHeight(centre) + 0.5f) wet++;
            }
            return wet;
        }

        // Every foundation is judged on its own: red when it floats, when more of its top surface than the
        // tolerance is under the ground, or when it sits in a no-build zone. Terrain never stops a build; modes 2 and 3 only refuse
        // no-build zones and spots where something is already built.
        private Plan MakePlan(BasePlayer player, Footprint fp, int mode, PreviewState state, Snap snap)
        {
            Vector3 aim;
            Quaternion rotation;
            if (!BaseAim(player, state, out aim, out rotation)) return null;
            float raise = state.Raise;
            int count = fp.Foundations.Count;
            var levels = new int[count];
            var plan = new Plan { Ring = aim, Bad = new bool[count], Why = new string[count], Levels = levels };
            float tolerance = state.Tolerance;
            if (snap != null) aim = snap.Point;
            var grounds = new float[count][];
            var tops = new float[count];
            SampleGround(fp, aim, rotation, 0f, false, grounds, tops); // without the manual height: it goes on top of the auto height

            // height: metres the whole footprint moves so it sits as low as it can (mode 1 keeps the aim height);
            // the manual height from the menu comes on top of it
            float height = 0f;
            if (snap != null)
            {
                height = snap.Height;
                plan.Status = FootLevels.Status.Forced;
            }
            else if (mode == 1) plan.Status = FootLevels.Status.Free;
            else plan.Status = FootLevels.Pick(grounds, tops, mode, tolerance, levels, out height);

            Vector3 centre = Vector3.zero;
            for (int i = 0; i < count; i++)
            {
                var p = fp.Foundations[i];
                Vector3 pivot = PivotAt(aim, rotation, p, raise + height, levels[i]);
                var q = rotation * Quaternion.Euler(0f, p.Yaw, 0f);
                plan.Positions.Add(pivot);
                plan.Rotations.Add(q);
                centre += pivot + Vector3.up * p.Top;
                float top = tops[i] + raise + height + levels[i] * FootLevels.Step;
                float buried = FootLevels.Buried(grounds[i], top);
                string why = FootLevels.FloatExcess(grounds[i], top) > 0f ? "schwebt"
                    : buried > tolerance + 0.0001f ? "zu tief " + Mathf.RoundToInt(buried * 100f) + "%" : null;
                string blocker = InNoBuildZone(pivot, q, p) ? "No-Build-Zone" : null;
                if (blocker == null && mode != 1 && snap == null && Occupied(pivot + Vector3.up * (p.Top - 0.5f))) blocker = "schon bebaut";
                if (blocker != null)
                {
                    why = blocker;
                    if (mode != 1 && snap == null) plan.Status = FootLevels.Status.Blocked;
                }
                plan.Why[i] = why;
                plan.Bad[i] = why != null;
                if (plan.Bad[i]) plan.BadCount++;
            }
            plan.Centre = centre / Mathf.Max(1, count);
            if (plan.Status == FootLevels.Status.Blocked) plan.Reason = BlockerSummary(plan);
            foreach (var tc in fp.Cupboards)
            {
                plan.CupboardPositions.Add(plan.Positions[tc.Support] + rotation * new Vector3(tc.X, tc.Y, tc.Z));
                plan.CupboardRotations.Add(rotation * Quaternion.Euler(0f, tc.Yaw, 0f));
            }
            return plan;
        }

        // lowest foundation top sits StandOut above the aimed point; each level is half a wall
        private static Vector3 PivotAt(Vector3 aim, Quaternion rotation, Piece p, float raise, int level)
        {
            Vector3 flat = rotation * new Vector3(p.X, 0f, p.Z);
            float top = aim.y + StandOut + raise + p.Y + level * FootLevels.Step;
            return new Vector3(aim.x + flat.x, top - p.Top, aim.z + flat.z);
        }

        private float GroundAt(Vector3 point)
        {
            RaycastHit hit;
            var start = new Vector3(point.x, point.y + 50f, point.z);
            if (Physics.Raycast(start, Vector3.down, out hit, 150f, _groundMask, QueryTriggerInteraction.Ignore)) return hit.point.y;
            return TerrainMeta.HeightMap.GetHeight(point);
        }

        private bool Occupied(Vector3 point)
        {
            var found = new List<BuildingBlock>();
            Vis.Entities(point, 1.2f, found, _constructionMask);
            foreach (var b in found) if (b != null && !b.IsDestroyed) return true;
            return false;
        }

        // the game's no-build volumes (monuments, roads, ...)
        private bool InNoBuildZone(Vector3 pivot, Quaternion q, Piece p)
        {
            return Physics.CheckSphere(pivot + q * new Vector3(0f, p.Top - 0.5f, 0f), 1.4f, _noBuildMask, QueryTriggerInteraction.Collide);
        }

        // ---------- snap: one command, find the best spot nearby and build there at once ----------

        private class Snap
        {
            public Vector3 Point;
            public float Height;
        }

        // Ranking: fewest foundations that do not fit on one common height (floating counts most), then the
        // flattest spot (least wall showing above the ground), then the nearest to the aim. Every land spot outside no-build zones counts, so on land there is
        // always a result.
        private const int SnapVerify = 20;            // best heightmap spots that are checked again with raycasts

        // limit: no foundation may have more than this share of its top under the ground (the height is lifted
        // until that holds); spots with foundations in water are skipped. The grid search uses one raycast per
        // foundation (rocks) plus the heightmap; the best SnapVerify spots are scored again with full raycasts.
        private Snap FindSnap(Footprint fp, Vector3 aim, Quaternion rotation, int radiusFoundations, float tolerance, float limit)
        {
            float radius = radiusFoundations * 3f;
            float step = Mathf.Max(FootLevels.Step, radius / SnapGrid);
            Vector3 centre = aim;
            float searchRadius = radius;
            int count = fp.Foundations.Count;
            var grounds = new float[count][];
            var tops = new float[count];
            var found = new List<KeyValuePair<float, Vector3>>();

            // coarse grid over the whole circle, then two finer passes around the best spot
            for (int pass = 0; pass < 3; pass++)
            {
                float bestScore = float.MaxValue;
                Vector3 bestPoint = centre;
                for (float dx = -searchRadius; dx <= searchRadius + 0.01f; dx += step)
                for (float dz = -searchRadius; dz <= searchRadius + 0.01f; dz += step)
                {
                    var point = new Vector3(centre.x + dx, 0f, centre.z + dz);
                    float fromAim = Dist2D(point, aim);
                    if (fromAim > radius) continue;
                    point.y = TerrainMeta.HeightMap.GetHeight(point);
                    if (Physics.CheckSphere(point + Vector3.up, 1.5f, _noBuildMask, QueryTriggerInteraction.Collide)) continue;
                    if (SampleGround(fp, point, rotation, 0f, true, grounds, tops) > 0) continue; // foundations in water
                    int bad;
                    float cost;
                    FootLevels.SnapHeight(grounds, tops, tolerance, limit, out bad, out cost);
                    float score = bad * 1000000f + cost * 1000f + fromAim;
                    found.Add(new KeyValuePair<float, Vector3>(score, point));
                    if (score < bestScore) { bestScore = score; bestPoint = point; }
                }
                if (bestScore == float.MaxValue) break;
                centre = bestPoint;
                searchRadius = step;
                step = Mathf.Max(0.5f, step / 3f);
            }

            found.Sort((a, b) => a.Key.CompareTo(b.Key));
            Snap best = null;
            float bestReal = float.MaxValue;
            for (int k = 0; k < found.Count && k < SnapVerify; k++)
            {
                var point = found[k].Value;
                SampleGround(fp, point, rotation, 0f, false, grounds, tops);
                int bad;
                float cost;
                float height = FootLevels.SnapHeight(grounds, tops, tolerance, limit, out bad, out cost);
                float score = bad * 1000000f + cost * 1000f + Dist2D(point, aim);
                if (score < bestReal) { bestReal = score; best = new Snap { Point = point, Height = height }; }
            }
            return best;
        }

        // /foot snap [radius]: needs the tool in hand, searches around the aim and builds right away
        private void SnapBuild(BasePlayer player, string text)
        {
            var state = PreviewOf(player);
            int radius = state.SnapRadius;
            if (text != null && (!int.TryParse(text, out radius) || radius < 1 || radius > SnapMax))
            {
                SendReply(player, "Benutzung: /foot snap [1-" + SnapMax + "] (Umkreis in Foundations, Standard " + SnapDefault + ")");
                return;
            }
            state.SnapRadius = radius;
            int mode;
            var fp = HeldFootprint(player, out mode);
            if (fp == null) { SendReply(player, "Halt erst das Footprint-Werkzeug in der Hand (/footload Name)."); return; }
            Vector3 aim;
            Quaternion rotation;
            if (!BaseAim(player, state, out aim, out rotation)) { SendReply(player, "Schau auf den Boden (max. " + AimRange + " m)."); return; }
            var snap = FindSnap(fp, aim, rotation, radius, state.Tolerance, state.SnapLimit);
            if (snap == null) { SendReply(player, "Im Umkreis von " + radius + " Foundations gibt es keinen Platz an Land (ohne Wasser und No-Build-Zonen)."); return; }
            var plan = MakePlan(player, fp, mode, state, snap);
            if (plan == null) return;
            Line(player, 6f, Cyan, aim + Vector3.up * 0.3f, snap.Point + Vector3.up * 0.3f);
            player.SendConsoleCommand("ddraw.sphere", 6f, Cyan, snap.Point + Vector3.up * 0.3f, 0.6f);
            Lock(state, fp, plan);
            SendReply(player, "Gesnappt und gesperrt, " + Dist2D(aim, snap.Point).ToString("0") + " m vom Zielpunkt" +
                (plan.BadCount > 0 ? ". Rot: " + ReasonSummary(plan) : ", alles passt") +
                ". Linksklick mit Werkzeug oder Menü \"Bauen\" baut, Menü \"Lock\" oder /foot lock löst.");
        }

        private void Place(BasePlayer player, Footprint fp, int mode, PreviewState state)
        {
            bool locked = state.Locked != null;
            if (locked) fp = state.LockedFp;
            var plan = locked ? state.Locked : MakePlan(player, fp, mode, state, null);
            if (plan == null) { SendReply(player, "Schau auf den Boden (max. " + AimRange + " m)."); return; }
            if (plan.Status == FootLevels.Status.Blocked)
            {
                DrawPlan(player, fp, plan, 6f);
                SendReply(player, "Hier geht's nicht: " + plan.Reason + ". Die roten Foundations zeigen wo.");
                return;
            }
            int placed = Build(player, fp, plan);
            Unlock(state);
            SendReply(player, placed + " Foundations gebaut" + (plan.BadCount > 0 ? ". Rot: " + ReasonSummary(plan) + "." : "."));
        }

        private int Build(BasePlayer player, Footprint fp, Plan plan)
        {
            var roots = new Dictionary<int, BuildingBlock>();
            ulong owner = player.userID;
            int placed = 0;
            // one container colour for the whole footprint: the player's locked colour from AdminChatCommands,
            // else the first one the game rolls (which then gets locked there too)
            uint colour = ColourFor(player, 0);
            for (int i = 0; i < fp.Foundations.Count; i++)
            {
                var p = fp.Foundations[i];
                var block = GameManager.server.CreateEntity(p.Prefab, plan.Positions[i], plan.Rotations[i], true) as BuildingBlock;
                if (block == null) continue;
                block.OwnerID = owner;
                block.Spawn();
                BuildingBlock root;
                if (roots.TryGetValue(p.Group, out root)) block.AttachToBuilding(root);
                else roots[p.Group] = block;
                block.ChangeGradeAndSkin((BuildingGrade.Enum)p.Grade, p.Skin, false, true, colour > 0 ? (uint?)colour : null);
                if (colour == 0 && block.customColour > 0) colour = ColourFor(player, block.customColour);
                block.SetHealthToMax();
                block.SendNetworkUpdate();
                placed++;
            }
            for (int i = 0; i < fp.Cupboards.Count; i++)
            {
                var tc = GameManager.server.CreateEntity(fp.Cupboards[i].Prefab, plan.CupboardPositions[i], plan.CupboardRotations[i], true);
                if (tc == null) continue;
                tc.OwnerID = owner;
                tc.Spawn();
                BuildingBlock root;
                var decay = tc as DecayEntity;
                if (decay != null && roots.TryGetValue(fp.Cupboards[i].Group, out root)) decay.AttachToBuilding(root);
            }
            return placed;
        }

        [PluginReference] private Oxide.Core.Plugins.Plugin AdminChatCommands;

        private uint ColourFor(BasePlayer player, uint fallback)
        {
            object result = AdminChatCommands != null ? AdminChatCommands.Call("ContainerColourFor", player, fallback) : null;
            return result is uint ? (uint)result : fallback;
        }

        private void SetTolerance(BasePlayer player, string text)
        {
            float percent;
            if (!float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out percent) || percent < 0f || percent > 100f)
            {
                SendReply(player, "Benutzung: /foot tol 0-100 (wie viel % der Oberfläche einer Foundation im Boden sein darf)");
                return;
            }
            var state = PreviewOf(player);
            state.Tolerance = percent / 100f;
            state.LastKey = null;
            SendReply(player, "Bis " + percent.ToString("0") + "% der Oberfläche einer Foundation darf im Boden sein, mehr wird rot.");
        }

        // "3x schon bebaut, 1x No-Build-Zone": only the kinds that stop a build
        private static string BlockerSummary(Plan plan)
        {
            int built = 0, zone = 0;
            foreach (var why in plan.Why)
            {
                if (why == "schon bebaut") built++;
                else if (why == "No-Build-Zone") zone++;
            }
            var parts = new List<string>();
            if (built > 0) parts.Add(built + "x schon bebaut");
            if (zone > 0) parts.Add(zone + "x No-Build-Zone");
            return string.Join(", ", parts.ToArray());
        }

        // ---------- menu: middle mouse with the tool ----------

        private const string MenuUi = "foot.menu";
        private const string Grey = "0.25 0.27 0.3 1";

        private static void Lock(PreviewState state, Footprint fp, Plan plan)
        {
            state.Locked = plan;
            state.LockedFp = fp;
            state.NextDraw = 0f;
        }

        private static void Unlock(PreviewState state)
        {
            state.Locked = null;
            state.LockedFp = null;
            state.LastKey = null;
            state.NextDraw = 0f;
        }

        // /foot lock and the menu button: lock the current preview where it is, or release a locked one
        private void ToggleLock(BasePlayer player)
        {
            var state = PreviewOf(player);
            if (state.Locked != null)
            {
                Unlock(state);
                SendReply(player, "Gelöst, die Vorschau folgt wieder deinem Blick.");
                return;
            }
            int mode;
            var fp = HeldFootprint(player, out mode);
            if (fp == null) { SendReply(player, "Halt erst das Footprint-Werkzeug in der Hand (/footload Name)."); return; }
            var plan = MakePlan(player, fp, mode, state, null);
            if (plan == null) { SendReply(player, "Schau auf den Boden (max. " + AimRange + " m)."); return; }
            Lock(state, fp, plan);
            SendReply(player, "Gesperrt: die Vorschau bleibt hier, auch ohne Werkzeug. Linksklick mit Werkzeug oder Menü \"Bauen\" baut, /foot lock löst.");
        }

        private static void DrawLocked(BasePlayer player, PreviewState state, float duration)
        {
            var plan = state.Locked;
            DrawPlan(player, state.LockedFp, plan, duration);
            ShowHud(player, state, "<b>" + state.LockedFp.Name + "</b>  <color=#4de6ff>GESPERRT</color>  im Boden max. " + Mathf.RoundToInt(state.Tolerance * 100f) + "%\n" +
                (plan.BadCount > 0 ? plan.BadCount + " rot: " + ReasonSummary(plan) : "alles passt") +
                "\nLinksklick mit Werkzeug / Menü Bauen = bauen,  /foot lock = lösen\n" + Legend);
        }

        private const string HudUi = "FootprintHud";
        private const string Legend = "<color=#40ff40>grün</color> Grundebene  <color=#ffee20>gelb</color> 1 Stufe  <color=#40a0ff>blau</color> 2+ Stufen  <color=#ff3020>rot</color> Problem";

        // status box at the top of the screen instead of text over the building (ddraw text piles up on redraws);
        // only sent again when the text changes, null hides it
        private static void ShowHud(BasePlayer player, PreviewState state, string text)
        {
            if (text == state.HudText) return;
            state.HudText = text;
            CuiHelper.DestroyUi(player, HudUi);
            if (text == null) return;
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0.05 0.06 0.08 0.75" }, RectTransform = { AnchorMin = "0.3 0.84", AnchorMax = "0.7 0.95" } }, "Hud", HudUi);
            ui.Add(new CuiLabel
            {
                Text = { Text = text, FontSize = 13, Align = TextAnchor.MiddleCenter, Color = "0.95 0.95 0.95 1" },
                RectTransform = { AnchorMin = "0.01 0.02", AnchorMax = "0.99 0.98" }
            }, HudUi);
            CuiHelper.AddUi(player, ui);
        }

        private void ShowMenu(BasePlayer player, Footprint fp, int mode)
        {
            var s = PreviewOf(player);
            CuiHelper.DestroyUi(player, MenuUi);
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0.07 0.08 0.1 0.94" }, RectTransform = { AnchorMin = "0.74 0.2", AnchorMax = "0.98 0.72" }, CursorEnabled = true }, "Overlay", MenuUi);
            MenuText(ui, "<b>Footprint: " + fp.Name + "</b>", 15, 0.03f, 0.9f, 0.97f, 0.98f);
            MenuText(ui, string.Format("Drehung {0:0}°  seitlich {1:0.0} m  vor {2:0.0} m  Höhe {3:0.00} m", s.Turn, s.Right, s.Forward, s.Raise), 11, 0.03f, 0.83f, 0.97f, 0.9f);

            MenuText(ui, "Modus", 12, 0.03f, 0.75f, 0.25f, 0.81f);
            for (int m = 1; m <= 3; m++)
                MenuButton(ui, m.ToString(), "foot.menu mode " + m, m == mode ? "0.25 0.55 0.2 1" : Grey, 0.27f + (m - 1) * 0.24f, 0.75f, 0.49f + (m - 1) * 0.24f, 0.81f);

            MenuText(ui, "Drehen", 12, 0.03f, 0.67f, 0.25f, 0.73f);
            MenuButton(ui, "-45°", "foot.menu turn -45", Grey, 0.27f, 0.67f, 0.44f, 0.73f);
            MenuButton(ui, "-5°", "foot.menu turn -5", Grey, 0.45f, 0.67f, 0.62f, 0.73f);
            MenuButton(ui, "+5°", "foot.menu turn 5", Grey, 0.63f, 0.67f, 0.8f, 0.73f);
            MenuButton(ui, "+45°", "foot.menu turn 45", Grey, 0.81f, 0.67f, 0.97f, 0.73f);

            MenuText(ui, "Schieben", 12, 0.03f, 0.52f, 0.25f, 0.65f);
            MenuButton(ui, "vor", "foot.menu move 0 " + F(NudgeMove), Grey, 0.45f, 0.59f, 0.79f, 0.65f);
            MenuButton(ui, "links", "foot.menu move " + F(-NudgeMove) + " 0", Grey, 0.27f, 0.52f, 0.44f, 0.58f);
            MenuButton(ui, "zurück", "foot.menu move 0 " + F(-NudgeMove), Grey, 0.45f, 0.52f, 0.79f, 0.58f);
            MenuButton(ui, "rechts", "foot.menu move " + F(NudgeMove) + " 0", Grey, 0.8f, 0.52f, 0.97f, 0.58f);

            MenuText(ui, "Höhe", 12, 0.03f, 0.44f, 0.25f, 0.5f);
            MenuButton(ui, "höher", "foot.menu height " + F(RaiseStep), Grey, 0.27f, 0.44f, 0.61f, 0.5f);
            MenuButton(ui, "tiefer", "foot.menu height " + F(-RaiseStep), Grey, 0.63f, 0.44f, 0.97f, 0.5f);

            MenuText(ui, "Im Boden " + Mathf.RoundToInt(s.Tolerance * 100f) + "%", 12, 0.03f, 0.36f, 0.25f, 0.42f);
            MenuButton(ui, "-10%", "foot.menu tol -0.1", Grey, 0.27f, 0.36f, 0.61f, 0.42f);
            MenuButton(ui, "+10%", "foot.menu tol 0.1", Grey, 0.63f, 0.36f, 0.97f, 0.42f);

            MenuButton(ui, "Snap (Umkreis " + s.SnapRadius + ", max. " + Mathf.RoundToInt(s.SnapLimit * 100f) + "% im Boden)", "foot.menu snap", "0.2 0.45 0.6 1", 0.03f, 0.25f, 0.65f, 0.32f);
            MenuButton(ui, "-10%", "foot.menu snaplimit -0.1", Grey, 0.67f, 0.25f, 0.81f, 0.32f);
            MenuButton(ui, "+10%", "foot.menu snaplimit 0.1", Grey, 0.83f, 0.25f, 0.97f, 0.32f);
            MenuButton(ui, s.Locked != null ? "Gesperrt bauen" : "Hier bauen", "foot.menu build", "0.25 0.55 0.2 1", 0.03f, 0.14f, 0.49f, 0.22f);
            MenuButton(ui, s.Locked != null ? "Lock: AN (lösen)" : "Lock: aus", "foot.menu lock", s.Locked != null ? "0.2 0.5 0.65 1" : Grey, 0.51f, 0.14f, 0.97f, 0.22f);
            MenuButton(ui, "Zurücksetzen", "foot.menu reset", Grey, 0.03f, 0.03f, 0.49f, 0.11f);
            MenuButton(ui, "Schließen", "foot.menu close", "0.5 0.2 0.2 1", 0.51f, 0.03f, 0.97f, 0.11f);
            CuiHelper.AddUi(player, ui);
        }

        private static string F(float v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        private static float ArgFloat(ConsoleSystem.Arg arg, int index)
        {
            float v;
            return float.TryParse(arg.GetString(index, "0"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) ? v : 0f;
        }

        private static void MenuText(CuiElementContainer ui, string text, int size, float x0, float y0, float x1, float y1)
        {
            ui.Add(new CuiLabel
            {
                Text = { Text = text, FontSize = size, Align = TextAnchor.MiddleLeft, Color = "0.92 0.92 0.92 1" },
                RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) }
            }, MenuUi);
        }

        private static void MenuButton(CuiElementContainer ui, string text, string command, string colour, float x0, float y0, float x1, float y1)
        {
            ui.Add(new CuiButton
            {
                Button = { Command = command, Color = colour },
                Text = { Text = text, FontSize = 12, Align = TextAnchor.MiddleCenter, Color = "0.95 0.95 0.95 1" },
                RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) }
            }, MenuUi);
        }

        [ConsoleCommand("foot.menu")]
        private void CcMenu(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null || !player.IsAdmin) return;
            int mode;
            var fp = HeldFootprint(player, out mode);
            bool held = fp != null;
            var s = PreviewOf(player);
            if (fp == null) fp = s.LockedFp;
            string action = arg.GetString(0, "close").ToLowerInvariant();
            if (fp == null || action == "close") { CuiHelper.DestroyUi(player, MenuUi); return; }
            switch (action)
            {
                case "lock": ToggleLock(player); break;
                case "mode":
                    if (!held) break;
                    mode = Mathf.Clamp(arg.GetInt(1, DefaultMode), 1, 3);
                    var item = player.GetActiveItem();
                    item.name = ToolPrefix + fp.Name + ModeTag + mode;
                    item.MarkDirty();
                    break;
                case "turn": s.Turn = Mathf.Repeat(s.Turn + ArgFloat(arg, 1) + 180f, 360f) - 180f; break;
                case "move":
                    s.Right = Mathf.Clamp(s.Right + ArgFloat(arg, 1), -NudgeMax, NudgeMax);
                    s.Forward = Mathf.Clamp(s.Forward + ArgFloat(arg, 2), -NudgeMax, NudgeMax);
                    break;
                case "height": s.Raise = Mathf.Clamp(s.Raise + ArgFloat(arg, 1), -RaiseMax, RaiseMax); break;
                case "tol": s.Tolerance = Mathf.Clamp01(Mathf.Round((s.Tolerance + ArgFloat(arg, 1)) * 100f) / 100f); break;
                case "snaplimit": s.SnapLimit = Mathf.Clamp01(Mathf.Round((s.SnapLimit + ArgFloat(arg, 1)) * 100f) / 100f); break;
                case "reset": s.Raise = s.Turn = s.Right = s.Forward = 0f; break;
                case "build": CuiHelper.DestroyUi(player, MenuUi); Place(player, fp, mode, s); return;
                case "snap": CuiHelper.DestroyUi(player, MenuUi); SnapBuild(player, null); return;
            }
            ShowMenu(player, fp, mode);
        }

        // ---------- drawing ----------

        private static readonly Color Green = new Color(0.25f, 1f, 0.25f);
        private static readonly Color Yellow = new Color(1f, 0.93f, 0.12f);
        private static readonly Color Blue = new Color(0.25f, 0.62f, 1f);
        private static readonly Color Red = new Color(1f, 0.18f, 0.1f);
        private static readonly Color Cyan = new Color(0.3f, 0.9f, 1f);
        private static readonly Color Orange = new Color(1f, 0.5f, 0f);

        // red = does not fit or cannot go there; otherwise the foundation's step above the main level
        // (the level most foundations share), so green is always the big flat part
        private static void DrawPlan(BasePlayer player, Footprint fp, Plan plan, float duration)
        {
            var counts = new Dictionary<int, int>();
            int main = 0, best = -1;
            foreach (int level in plan.Levels)
            {
                int c;
                counts.TryGetValue(level, out c);
                counts[level] = ++c;
                if (c > best) { best = c; main = level; }
            }
            int labels = 0;
            for (int i = 0; i < fp.Foundations.Count; i++)
            {
                var p = fp.Foundations[i];
                int off = Mathf.Abs(plan.Levels[i] - main);
                Color colour = plan.Bad[i] ? Red : off == 0 ? Green : off == 1 ? Yellow : Blue;
                int glow = plan.Bad[i] ? 2 : off == 1 ? 1 : 0;
                DrawFoundation(player, plan.Positions[i], plan.Rotations[i], p.Corners, p.Top, colour, duration, glow);
                // lines turn black at distance on the client, text keeps its colour: a coloured marker on every
                // foundation (level step or "OK"), red ones get their reason instead
                int step = plan.Levels[i] - main;
                string mark = plan.Bad[i] ? (labels++ < MaxReasonLabels ? plan.Why[i] : "X") : step == 0 ? "OK" : (step > 0 ? "+" : "") + step;
                player.SendConsoleCommand("ddraw.text", duration, colour, plan.Positions[i] + Vector3.up * (p.Top + 0.3f), "<size=18><b>" + mark + "</b></size>");
            }
        }

        private static void Line(BasePlayer player, float duration, Color colour, Vector3 a, Vector3 b)
        {
            player.SendConsoleCommand("ddraw.line", duration, colour, a, b);
        }

        // One foundation: outline, fill lines across it, and glow rings around the outline (red 2, yellow 1).
        // ponytail: ddraw has no filled shapes, so the fill is a few parallel lines.
        private static void DrawFoundation(BasePlayer player, Vector3 pivot, Quaternion rotation, IList<float> corners, float top, Color colour, float duration, int glow)
        {
            int n = corners.Count / 2;
            if (n < 3) return;
            var local = new List<Vector2>(n);
            Vector2 mid = Vector2.zero;
            for (int c = 0; c < n; c++)
            {
                var v = new Vector2(corners[2 * c], corners[2 * c + 1]);
                local.Add(v);
                mid += v;
            }
            mid /= n;
            // corners come from sockets in no fixed order, so sort them around their centre before joining them up
            local.Sort((a, b) => Mathf.Atan2(a.y - mid.y, a.x - mid.x).CompareTo(Mathf.Atan2(b.y - mid.y, b.x - mid.x)));
            float y = top + 0.05f;
            System.Func<Vector2, float, Vector3> world = (v, h) => pivot + rotation * new Vector3(v.x, h, v.y);

            for (int i = 0; i < n; i++) Line(player, duration, colour, world(local[i], y), world(local[(i + 1) % n], y));
            // fill: lines from edge 0-1 to edge (n-1)-(n-2): the opposite side of a square, the other side of a triangle
            for (int f = 1; f < FillLines; f++)
            {
                float t = f / (float)FillLines;
                Line(player, duration, colour, world(Vector2.Lerp(local[0], local[1], t), y), world(Vector2.Lerp(local[n - 1], local[n - 2], t), y));
            }
            for (int g = 1; g <= glow; g++)
            {
                float grow = 0.15f * g;
                for (int i = 0; i < n; i++)
                {
                    Vector2 a = local[i] + (local[i] - mid).normalized * grow;
                    Vector2 b = local[(i + 1) % n] + (local[(i + 1) % n] - mid).normalized * grow;
                    Line(player, duration, colour, world(a, y + 0.08f * g), world(b, y + 0.08f * g));
                }
            }
        }

        private static void DrawBlock(BasePlayer player, BuildingBlock block, Color colour, float duration)
        {
            var corners = new List<float>();
            foreach (var corner in FoundationCorners(block))
            {
                Vector3 local = block.transform.InverseTransformPoint(corner);
                corners.Add(local.x);
                corners.Add(local.z);
            }
            DrawFoundation(player, block.transform.position, block.transform.rotation, corners, block.bounds.max.y, colour, duration, 0);
        }

        // no-build volumes near the aim as red boxes (the game itself never shows them)
        private void DrawNoBuild(BasePlayer player, Vector3 centre, float duration)
        {
            int hits = Physics.OverlapSphereNonAlloc(centre, NoBuildRange, _noBuildBuffer, _noBuildMask, QueryTriggerInteraction.Collide);
            for (int h = 0; h < hits; h++)
            {
                var b = _noBuildBuffer[h].bounds;
                Vector3 min = b.min, max = b.max;
                var c = new Vector3[8];
                for (int k = 0; k < 8; k++) c[k] = new Vector3((k & 1) == 0 ? min.x : max.x, (k & 2) == 0 ? min.y : max.y, (k & 4) == 0 ? min.z : max.z);
                for (int k = 0; k < 8; k++)
                    for (int bit = 1; bit < 8; bit <<= 1)
                        if ((k & bit) == 0) Line(player, duration, Red, c[k], c[k | bit]);
            }
        }

        // ---------- geometry helpers (same logic as AdminChatCommands) ----------

        private static float Yaw(BasePlayer player)
        {
            Vector3 forward = player.eyes.HeadRay().direction;
            forward.y = 0f;
            return forward.sqrMagnitude < 0.0001f ? 0f : Quaternion.LookRotation(forward).eulerAngles.y;
        }

        private static bool IsFoundation(BuildingBlock block)
        {
            return block != null && !block.IsDestroyed && block.ShortPrefabName.StartsWith("foundation") && !block.ShortPrefabName.Contains("steps");
        }

        private static Vector3 FoundationCenter(BuildingBlock block)
        {
            var corners = FoundationCorners(block);
            if (corners.Count == 0) return block.transform.position;
            Vector3 sum = Vector3.zero;
            foreach (var c in corners) sum += c;
            return sum / corners.Count;
        }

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

        private static float Dist2D(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x, dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        // <levels> pure level logic, no game types; tools/test-footlevels.ps1 compiles this block on its own
        public static class FootLevels
        {
            public enum Status { Free, Flat, OneStep, MultiStep, Blocked, Forced }

            public const float Step = 1.5f;            // one level = half a wall, so 2 levels = a whole wall
            public const float VisibleHeight = 1f;     // a foundation's top may stand this much above the ground anyway
            public const float MaxFloat = 2f;          // any point of the top more than VisibleHeight + MaxFloat up = floating
            public const int MaxLevels = 8;
            public const float DefaultTolerance = 0.2f; // share of the top surface that may be under the ground

            // ground: heights under points spread over the top surface; top: the foundation's top
            public static bool Fits(float[] ground, float top, float tolerance)
            {
                return FloatExcess(ground, top) <= 0f && Buried(ground, top) <= tolerance + 0.0001f;
            }

            public const float Clearance = 0.01f;      // the lowest height still keeps this gap to the tolerated ground

            // Goal: everything on one height, as low as it goes. Both modes start from the common height
            // (CommonHeight, returned in height). Mode 2 then steps only the foundations that do not fit there by
            // whole levels to their nearest fitting one; mode 3 keeps them on the common height (red, still built).
            public static Status Pick(float[][] grounds, float[] tops, int mode, float tolerance, int[] levels, out float height)
            {
                int n = tops.Length;
                height = 0f;
                if (n == 0) return Status.Blocked;
                int bad;
                float cost;
                height = CommonHeight(grounds, tops, tolerance, out bad, out cost);
                int min = 0, max = 0;
                for (int i = 0; i < n; i++)
                {
                    levels[i] = 0;
                    float top = tops[i] + height;
                    if (mode != 2 || Fits(grounds[i], top, tolerance)) continue;
                    for (int k = 1; k <= 2 * MaxLevels; k++)
                    {
                        if (Fits(grounds[i], top + k * Step, tolerance)) { levels[i] = k; break; }
                        if (Fits(grounds[i], top - k * Step, tolerance)) { levels[i] = -k; break; }
                    }
                    if (levels[i] < min) min = levels[i];
                    if (levels[i] > max) max = levels[i];
                }
                int spread = max - min;
                return spread == 0 ? Status.Flat : spread == 1 ? Status.OneStep : Status.MultiStep;
            }

            // lowest top at which no more of the surface than the tolerance is under the ground (+ Clearance);
            // a foundation never counts as fully tolerated, at least the highest point stays above
            public static float LowestTop(float[] ground, float tolerance)
            {
                if (ground.Length == 0) return 0f;
                var sorted = (float[])ground.Clone();
                System.Array.Sort(sorted);
                System.Array.Reverse(sorted);
                int allowed = System.Math.Min((int)(tolerance * ground.Length + 0.0001f), ground.Length - 1);
                return sorted[allowed] + Clearance;
            }

            // share of the top surface under the ground (0..1): sample points where the ground is above the top
            public static float Buried(float[] ground, float top)
            {
                if (ground.Length == 0) return 0f;
                int under = 0;
                foreach (float g in ground) if (g > top) under++;
                return under / (float)ground.Length;
            }

            // metres the highest point of the top stands above VisibleHeight + MaxFloat (0 = not floating)
            public static float FloatExcess(float[] ground, float top)
            {
                float excess = 0f;
                foreach (float g in ground) excess = System.Math.Max(excess, top - g - VisibleHeight - MaxFloat);
                return excess;
            }

            // One height for every foundation, as low as possible: every foundation's LowestTop is a candidate,
            // the one with the fewest misfits wins (floating 3, completely under the ground 2, over the tolerance
            // 1), ties go to the lowest. Returns the metres to add to tops. bad = that penalty sum (0 = all fit),
            // cost = how much wall shows above the ground there (snap prefers flat spots with it).
            public static float CommonHeight(float[][] grounds, float[] tops, float tolerance, out int bad, out float cost)
            {
                float best = 0f;
                bad = int.MaxValue;
                cost = float.MaxValue;
                for (int j = 0; j < tops.Length; j++)
                {
                    float h = LowestTop(grounds[j], tolerance) - tops[j];
                    float c;
                    int b = Evaluate(grounds, tops, h, tolerance, out c);
                    if (b < bad || (b == bad && h < best)) { best = h; bad = b; cost = c; }
                }
                return best;
            }

            // penalty sum at height h (floating 3, completely under the ground 2, over the tolerance 1) and how
            // much wall shows above the ground
            public static int Evaluate(float[][] grounds, float[] tops, float h, float tolerance, out float cost)
            {
                int b = 0;
                cost = 0f;
                for (int i = 0; i < tops.Length; i++)
                {
                    float top = tops[i] + h;
                    float buried = Buried(grounds[i], top);
                    foreach (float g in grounds[i]) cost += System.Math.Max(0f, top - g) / grounds[i].Length;
                    if (FloatExcess(grounds[i], top) > 0f) b += 3;
                    else if (buried >= 0.999f) b += 2;
                    else if (buried > tolerance + 0.0001f) b += 1;
                }
                return b;
            }

            // snap: the common height, lifted until no foundation has more than limit of its top under the ground
            public static float SnapHeight(float[][] grounds, float[] tops, float tolerance, float limit, out int bad, out float cost)
            {
                float h = CommonHeight(grounds, tops, tolerance, out bad, out cost);
                float lift = float.MinValue;
                for (int i = 0; i < tops.Length; i++) lift = System.Math.Max(lift, LowestTop(grounds[i], limit) - tops[i]);
                if (h < lift)
                {
                    h = lift;
                    bad = Evaluate(grounds, tops, h, tolerance, out cost);
                }
                return h;
            }

        }
        // </levels>
    }
}
