using System.Collections.Generic;
using System.Text;
using Oxide.Core;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Footprint Tester", "Alex", "1.2.0")]
    [Description("Save the foundation footprint of a base and test-place it anywhere with a preview")]
    public class FootprintTester : RustPlugin
    {
        // ---------- tuning knobs (guessed, tune on the server) ----------

        private const int MaxSaves = 5;
        private const float AimRange = 80f;
        private const float StandOut = 0.75f;         // lowest foundation top above the aimed point; must stay above BuriedLimit * VisibleHeight
        private const float RaiseStep = 0.25f;        // R + arrow up/down moves the preview by this much
        private const float RaiseMax = 6f;            // up or down
        private const float NudgeMove = 0.5f;         // arrow keys move the preview by this much (m)
        private const float NudgeTurn = 5f;           // or turn it by this much (degrees)
        private const float NudgeMax = 30f;
        private const int DefaultMode = 2;            // /footload Name without a mode
        private const string ModeTag = " | Modus ";
        private const float AreaMargin = 0.5f;        // tolerance around the pos1/pos2 rectangle
        private const float AreaHeight = 9f;          // foundations this far above/below pos1/pos2 still count
        private const float PreviewInterval = 0.15f;
        private const float SelectionInterval = 1f;
        private const string ToolItem = "rock";       // the held item; not hammer/planner, those have their own binds
        private const string ToolPrefix = "Footprint: ";
        private const int SnapDefault = 20;           // snap search radius in foundations
        private const int SnapMax = 100;
        private const int SnapRingSegments = 24;
        private const int NoBuildEvery = 4;           // no-build boxes are redrawn every 4th preview tick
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
            public float Raise, Turn, Right, Forward; // nudges from the arrow keys
            public int Tick;
            public int SnapRadius = SnapDefault;
            public bool SnapOn;
            public Snap Snap;
            public string SnapKey;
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

        private void Unload() => SaveData();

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
                case "snap": SetSnap(player, rest); break;
                case "keys": SendReply(player, KeysText); break;
                case "nudge": Nudge(player, rest); break;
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
                "<color=#ffd966>/foot snap [1-" + SnapMax + "|off]</color>  Snap an/aus: Vorschau springt sofort auf den besten Platz im Umkreis (Standard " + SnapDefault + ")\n" +
                "<color=#ffd966>/foot keys</color>  Pfeiltasten zum Feinjustieren einrichten\n" +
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
                var sel = pair.Value;
                foreach (var block in sel.Foundations)
                    if (block != null && !block.IsDestroyed && block != sel.Pos1 && block != sel.Pos2)
                        DrawBlock(player, block, new Color(0.3f, 0.8f, 1f), SelectionInterval + 0.1f);
                if (sel.Pos1 != null && !sel.Pos1.IsDestroyed) DrawBlock(player, sel.Pos1, new Color(1f, 0.6f, 0f), SelectionInterval + 0.1f);
                if (sel.Pos2 != null && !sel.Pos2.IsDestroyed) DrawBlock(player, sel.Pos2, new Color(1f, 0.6f, 0f), SelectionInterval + 0.1f);
            }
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
            SendReply(player, "Footprint-Werkzeug '" + fp.Name + "' Modus " + mode + " in deinem Inventar. Halt es in der Hand: Linksklick = bauen. Pfeiltasten einrichten: /foot keys");
        }

        private void Delete(BasePlayer player, string name)
        {
            if (string.IsNullOrEmpty(name)) { SendReply(player, "Benutzung: /footdelete Name"); return; }
            int removed = SavesOf(player).RemoveAll(f => string.Equals(f.Name, name, System.StringComparison.OrdinalIgnoreCase));
            SaveData();
            SendReply(player, removed > 0 ? "Footprint '" + name + "' gelöscht." : "Kein Footprint '" + name + "'.");
        }

        // ---------- held tool: preview, nudge, place ----------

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

        private const string KeysText =
            "<color=#ffb400>Pfeiltasten</color> einmal in der F1-Konsole eingeben:\n" +
            "bind leftarrow foot.nudge left\nbind rightarrow foot.nudge right\nbind uparrow foot.nudge up\nbind downarrow foot.nudge down\nbind backspace foot.nudge reset\n" +
            "Links/rechts = drehen, hoch/runter = vor/zurück. R gedrückt halten: links/rechts = seitlich, hoch/runter = Höhe. Rücktaste = zurücksetzen.";

        // arrow keys never reach the server, so they are bound on the client to this command
        [ConsoleCommand("foot.nudge")]
        private void CcNudge(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player != null && player.IsAdmin) Nudge(player, arg.GetString(0, ""));
        }

        private void Nudge(BasePlayer player, string direction)
        {
            var state = PreviewOf(player);
            bool r = player.serverInput != null && player.serverInput.IsDown(BUTTON.RELOAD);
            switch ((direction ?? "").ToLowerInvariant())
            {
                case "left": if (r) state.Right -= NudgeMove; else state.Turn -= NudgeTurn; break;
                case "right": if (r) state.Right += NudgeMove; else state.Turn += NudgeTurn; break;
                case "up": if (r) state.Raise += RaiseStep; else state.Forward += NudgeMove; break;
                case "down": if (r) state.Raise -= RaiseStep; else state.Forward -= NudgeMove; break;
                case "reset": state.Raise = state.Turn = state.Right = state.Forward = 0f; break;
                default: SendReply(player, KeysText); return;
            }
            state.Raise = Mathf.Clamp(state.Raise, -RaiseMax, RaiseMax);
            state.Right = Mathf.Clamp(state.Right, -NudgeMax, NudgeMax);
            state.Forward = Mathf.Clamp(state.Forward, -NudgeMax, NudgeMax);
            state.Turn = Mathf.Repeat(state.Turn + 180f, 360f) - 180f;
            state.SnapKey = null;
        }

        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (input == null || !player.IsAdmin || !input.WasJustPressed(BUTTON.FIRE_PRIMARY)) return;
            int mode;
            var fp = HeldFootprint(player, out mode);
            if (fp == null) return;
            var state = PreviewOf(player);
            Place(player, fp, mode, state, ActiveSnap(player, fp, state));
        }

        private void PreviewTick()
        {
            foreach (var player in BasePlayer.activePlayerList)
            {
                if (player == null || !player.IsAdmin) continue;
                int mode;
                var fp = HeldFootprint(player, out mode);
                if (fp == null) continue;
                var state = PreviewOf(player);
                var snap = ActiveSnap(player, fp, state);
                var plan = MakePlan(player, fp, mode, state, snap);
                if (plan == null) continue;
                float duration = PreviewInterval + 0.05f;

                // each foundation gets its own colour: the ones that cannot go there red, the rest show the height result
                bool anyBad = System.Array.IndexOf(plan.Bad, true) >= 0;
                Color good = plan.Status != FootLevels.Status.Blocked ? StatusColour(plan.Status) : anyBad ? Color.white : Color.red;
                Vector3 centre = Vector3.zero;
                for (int i = 0; i < fp.Foundations.Count; i++)
                {
                    var p = fp.Foundations[i];
                    DrawFoundation(player, plan.Positions[i], plan.Rotations[i], p.Corners, p.Top, plan.Bad[i] ? Color.red : LevelColour(plan, i, good), duration);
                    centre += plan.Positions[i] + Vector3.up * p.Top;
                }
                centre /= Mathf.Max(1, fp.Foundations.Count);
                string text = fp.Name + "  Modus " + mode + (state.SnapOn ? "  Snap " + state.SnapRadius : "") + "\n" +
                    (plan.Status == FootLevels.Status.Blocked ? "rot: " + plan.Reason : StatusText(plan.Status));
                player.SendConsoleCommand("ddraw.text", duration, plan.Status == FootLevels.Status.Blocked ? Color.red : good, centre + Vector3.up * 2.5f, text);

                if (state.SnapOn) DrawSnap(player, plan.Ring, state.SnapRadius * 3f, snap, duration);
                if (state.Tick++ % NoBuildEvery == 0) DrawNoBuild(player, plan.Ring, NoBuildEvery * PreviewInterval + 0.05f);
            }
        }

        private class Plan
        {
            public List<Vector3> Positions = new List<Vector3>();
            public List<Quaternion> Rotations = new List<Quaternion>();
            public List<Vector3> CupboardPositions = new List<Vector3>();
            public List<Quaternion> CupboardRotations = new List<Quaternion>();
            public bool[] Bad;                         // per foundation: cannot be built there
            public int[] Levels;                       // per foundation: half-wall steps up or down
            public Vector3 Ring;                       // the aimed point (with nudges), centre of the snap circle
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

        // ground under every foundation's corners and centre, plus each foundation's top at level 0;
        // fast = terrain heightmap only (snap search), otherwise raycasts that also see rocks and cliffs
        private void SampleGround(Footprint fp, Vector3 aim, Quaternion rotation, float raise, bool fast, float[][] grounds, float[] tops)
        {
            for (int i = 0; i < fp.Foundations.Count; i++)
            {
                var p = fp.Foundations[i];
                Vector3 pivot = PivotAt(aim, rotation, p, raise, 0);
                tops[i] = pivot.y + p.Top;
                var q = rotation * Quaternion.Euler(0f, p.Yaw, 0f);
                int corners = p.Corners.Count / 2;
                var samples = new float[corners + 1];
                Vector3 sum = Vector3.zero;
                for (int c = 0; c < corners; c++)
                {
                    Vector3 corner = pivot + q * new Vector3(p.Corners[2 * c], 0f, p.Corners[2 * c + 1]);
                    sum += corner;
                    samples[c] = fast ? TerrainMeta.HeightMap.GetHeight(corner) : GroundAt(corner);
                }
                Vector3 centre = corners > 0 ? sum / corners : pivot;
                samples[corners] = fast ? TerrainMeta.HeightMap.GetHeight(centre) : GroundAt(centre);
                grounds[i] = samples;
            }
        }

        private Plan MakePlan(BasePlayer player, Footprint fp, int mode, PreviewState state, Snap snap)
        {
            Vector3 aim;
            Quaternion rotation;
            if (!BaseAim(player, state, out aim, out rotation)) return null;
            float raise = state.Raise;
            int count = fp.Foundations.Count;
            var levels = new int[count];
            var plan = new Plan { Ring = aim, Bad = new bool[count], Levels = levels };
            if (snap != null) aim = snap.Point;

            if (snap != null)
            {
                // the snap chose one common level on the heightmap; check it again with raycasts (rocks, cliffs)
                for (int i = 0; i < count; i++) levels[i] = snap.Level;
                var grounds = new float[count][];
                var tops = new float[count];
                SampleGround(fp, aim, rotation, raise, false, grounds, tops);
                bool allFit = true;
                for (int i = 0; i < count; i++)
                {
                    float top = tops[i] + snap.Level * FootLevels.Step;
                    if (FootLevels.FloatExcess(grounds[i], top) > 0f) { plan.Bad[i] = true; plan.Status = FootLevels.Status.Blocked; plan.Reason = "würde in der Luft hängen"; }
                    if (!FootLevels.Fits(grounds[i], top)) allFit = false;
                }
                if (plan.Status != FootLevels.Status.Blocked) plan.Status = allFit ? FootLevels.Status.Flat : FootLevels.Status.Forced;
            }
            else if (mode == 1)
            {
                plan.Status = FootLevels.Status.Free;
            }
            else
            {
                var grounds = new float[count][];
                var tops = new float[count];
                SampleGround(fp, aim, rotation, raise, false, grounds, tops);
                plan.Status = FootLevels.Pick(grounds, tops, mode, levels);
                if (plan.Status == FootLevels.Status.Blocked)
                {
                    plan.Reason = mode == 3 ? "nicht alles auf einer Ebene möglich" : "Terrain zu steil oder zu tief";
                    // mark only the foundations that cannot fit; mode 2 shows the others at their own nearest level
                    for (int i = 0; i < count; i++)
                    {
                        levels[i] = 0;
                        plan.Bad[i] = true;
                        for (int k = 0; k <= FootLevels.MaxLevels && plan.Bad[i]; k++)
                            foreach (int level in new[] { k, -k })
                                if (mode == 2 || level == 0)
                                    if (FootLevels.Fits(grounds[i], tops[i] + level * FootLevels.Step)) { levels[i] = level; plan.Bad[i] = false; break; }
                    }
                }
            }

            for (int i = 0; i < count; i++)
            {
                var p = fp.Foundations[i];
                Vector3 pivot = PivotAt(aim, rotation, p, raise, levels[i]);
                var q = rotation * Quaternion.Euler(0f, p.Yaw, 0f);
                plan.Positions.Add(pivot);
                plan.Rotations.Add(q);
                // no-build zones are shown in every mode; modes 2 and 3 also refuse them and what is already built there
                string reason = InNoBuildZone(pivot, q, p) ? "No-Build-Zone" : null;
                if (reason == null && mode != 1 && Occupied(pivot + Vector3.up * (p.Top - 0.5f))) reason = "da steht schon etwas";
                if (reason != null)
                {
                    plan.Bad[i] = true;
                    if (mode != 1) { plan.Status = FootLevels.Status.Blocked; plan.Reason = reason; }
                }
            }
            if (state.SnapOn && snap == null)
            {
                plan.Status = FootLevels.Status.Blocked;
                plan.Reason = "kein Platz im Snap-Umkreis";
            }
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

        // ---------- snap: /foot snap turns it on, then the preview always sits on the best spot nearby ----------

        private class Snap
        {
            public Vector3 Point;
            public int Level;
            public bool AllFit;
        }

        // Ranking: first spots where every foundation fits on one common level (nearest to the aim wins),
        // otherwise the spot and common level with the least foundation buried in the ground.
        private Snap FindSnap(Footprint fp, Vector3 aim, Quaternion rotation, float raise, int radiusFoundations)
        {
            float radius = radiusFoundations * 3f;
            float step = Mathf.Max(FootLevels.Step, radius / SnapGrid);
            Snap best = null;
            float bestScore = float.MaxValue;
            Vector3 centre = aim;
            float searchRadius = radius;
            int count = fp.Foundations.Count;
            var grounds = new float[count][];
            var tops = new float[count];

            // coarse grid over the whole circle, then two finer passes around the best spot
            for (int pass = 0; pass < 3; pass++)
            {
                for (float dx = -searchRadius; dx <= searchRadius + 0.01f; dx += step)
                for (float dz = -searchRadius; dz <= searchRadius + 0.01f; dz += step)
                {
                    var point = new Vector3(centre.x + dx, 0f, centre.z + dz);
                    float fromAim = Dist2D(point, aim);
                    if (fromAim > radius) continue;
                    point.y = TerrainMeta.HeightMap.GetHeight(point);
                    if (TerrainMeta.WaterMap.GetHeight(point) > point.y + 0.5f) continue; // no spots under water
                    if (Physics.CheckSphere(point + Vector3.up, 1.5f, _noBuildMask, QueryTriggerInteraction.Collide)) continue; // no-build zone
                    SampleGround(fp, point, rotation, raise, true, grounds, tops);
                    bool allFit;
                    float cost;
                    int level = FootLevels.CommonLevel(grounds, tops, out allFit, out cost);
                    // a spot where everything fits always beats one that needs burying
                    if (!allFit && cost >= float.MaxValue) continue; // would float somewhere: not placeable
                    float score = (allFit ? 0f : 1000000f) + (allFit ? fromAim : cost * 1000f + fromAim);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = new Snap { Point = point, Level = level, AllFit = allFit };
                    }
                }
                if (best == null) break;
                centre = best.Point;
                searchRadius = step;
                step = Mathf.Max(0.5f, step / 3f);
            }
            return best;
        }

        // the search reruns only when aim, view, nudges or radius changed
        private Snap ActiveSnap(BasePlayer player, Footprint fp, PreviewState state)
        {
            if (!state.SnapOn) { state.Snap = null; state.SnapKey = null; return null; }
            Vector3 aim;
            Quaternion rotation;
            if (!BaseAim(player, state, out aim, out rotation)) return state.Snap;
            string key = string.Format("{0}|{1:0}|{2:0}|{3:0}|{4:0.00}|{5}", fp.Name, aim.x / 2f, aim.z / 2f, rotation.eulerAngles.y / 10f, state.Raise, state.SnapRadius);
            if (key == state.SnapKey) return state.Snap;
            state.SnapKey = key;
            state.Snap = FindSnap(fp, aim, rotation, state.Raise, state.SnapRadius);
            return state.Snap;
        }

        // /foot snap = on/off, /foot snap 30 = on with that radius, /foot snap off
        private void SetSnap(BasePlayer player, string text)
        {
            var state = PreviewOf(player);
            int radius;
            if (text == null) state.SnapOn = !state.SnapOn;
            else if (text.ToLowerInvariant() == "off") state.SnapOn = false;
            else if (text.ToLowerInvariant() == "on") state.SnapOn = true;
            else if (int.TryParse(text, out radius) && radius >= 1 && radius <= SnapMax) { state.SnapRadius = radius; state.SnapOn = true; }
            else
            {
                SendReply(player, "Benutzung: /foot snap [1-" + SnapMax + "|off] (Umkreis in Foundations, Standard " + SnapDefault + ")");
                return;
            }
            state.SnapKey = null;
            SendReply(player, state.SnapOn
                ? "Snap AN, Umkreis " + state.SnapRadius + " Foundations: die Vorschau springt sofort auf den besten Platz im Kreis. Aus: /foot snap off"
                : "Snap AUS.");
        }

        private void Place(BasePlayer player, Footprint fp, int mode, PreviewState state, Snap snap)
        {
            var plan = MakePlan(player, fp, mode, state, snap);
            if (plan == null) { SendReply(player, "Schau auf den Boden (max. " + AimRange + " m)."); return; }
            if (plan.Status == FootLevels.Status.Blocked) { SendReply(player, "Hier geht's nicht: " + plan.Reason + "."); return; }

            var roots = new Dictionary<int, BuildingBlock>();
            ulong owner = player.userID;
            int placed = 0;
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
                block.ChangeGradeAndSkin((BuildingGrade.Enum)p.Grade, p.Skin, false, true, (uint?)null);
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
            SendReply(player, string.Format("{0} Foundations gebaut ({1}).", placed, StatusText(plan.Status)));
        }

        // ---------- drawing ----------

        private static Color StatusColour(FootLevels.Status status)
        {
            switch (status)
            {
                case FootLevels.Status.Flat: return Color.green;
                case FootLevels.Status.OneStep: return Color.yellow;
                case FootLevels.Status.MultiStep: return new Color(0.2f, 0.5f, 1f);
                case FootLevels.Status.Blocked: return Color.red;
                case FootLevels.Status.Forced: return new Color(1f, 0.5f, 0f);
                default: return Color.white;
            }
        }

        private static string StatusText(FootLevels.Status status)
        {
            switch (status)
            {
                case FootLevels.Status.Flat: return "grün: alles auf einer Höhe";
                case FootLevels.Status.OneStep: return "gelb: eine Stufe Höhenunterschied";
                case FootLevels.Status.MultiStep: return "blau: mehrere Ebenen";
                case FootLevels.Status.Forced: return "orange: gesnappt, eine Ebene, so wenig wie möglich im Boden";
                default: return "Terrain ignoriert";
            }
        }

        // mode 2 with steps: each foundation shows its own step (green = lowest level, yellow = one up, blue = two or more)
        private static Color LevelColour(Plan plan, int i, Color fallback)
        {
            if (plan.Status != FootLevels.Status.OneStep && plan.Status != FootLevels.Status.MultiStep) return fallback;
            int min = int.MaxValue;
            foreach (int level in plan.Levels) min = Mathf.Min(min, level);
            int up = plan.Levels[i] - min;
            return up == 0 ? Color.green : up == 1 ? Color.yellow : new Color(0.2f, 0.5f, 1f);
        }

        private static void Line(BasePlayer player, float duration, Color colour, Vector3 a, Vector3 b)
        {
            player.SendConsoleCommand("ddraw.line", duration, colour, a, b);
        }

        // one foundation as a box: top edge, an inner edge for a filled look, and posts down the visible metre
        private static void DrawFoundation(BasePlayer player, Vector3 pivot, Quaternion rotation, IList<float> corners, float top, Color colour, float duration)
        {
            int n = corners.Count / 2;
            if (n < 2) return;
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
            for (int i = 0; i < n; i++)
            {
                Vector2 a = local[i], b = local[(i + 1) % n];
                Vector3 ta = pivot + rotation * new Vector3(a.x, y, a.y);
                Line(player, duration, colour, ta, pivot + rotation * new Vector3(b.x, y, b.y));
                Vector2 ia = Vector2.Lerp(a, mid, 0.12f), ib = Vector2.Lerp(b, mid, 0.12f);
                Line(player, duration, colour, pivot + rotation * new Vector3(ia.x, y, ia.y), pivot + rotation * new Vector3(ib.x, y, ib.y));
                Line(player, duration, colour, ta, pivot + rotation * new Vector3(a.x, y - FootLevels.VisibleHeight, a.y));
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
            DrawFoundation(player, block.transform.position, block.transform.rotation, corners, block.bounds.max.y, colour, duration);
        }

        // the snap circle on the ground, and a line plus ball to where the snap moved the footprint
        private static void DrawSnap(BasePlayer player, Vector3 centre, float radius, Snap snap, float duration)
        {
            var colour = snap != null ? new Color(0.3f, 0.9f, 1f) : Color.red;
            Vector3 previous = Vector3.zero;
            for (int k = 0; k <= SnapRingSegments; k++)
            {
                float angle = k * Mathf.PI * 2f / SnapRingSegments;
                var point = new Vector3(centre.x + Mathf.Cos(angle) * radius, 0f, centre.z + Mathf.Sin(angle) * radius);
                point.y = TerrainMeta.HeightMap.GetHeight(point) + 0.3f;
                if (k > 0) Line(player, duration, colour, previous, point);
                previous = point;
            }
            if (snap == null) return;
            Line(player, duration, colour, centre + Vector3.up * 0.3f, snap.Point + Vector3.up * 0.3f);
            player.SendConsoleCommand("ddraw.sphere", duration, colour, snap.Point + Vector3.up * 0.3f, 0.5f);
        }

        // no-build volumes near the aim as red boxes (the game itself never shows them)
        private void DrawNoBuild(BasePlayer player, Vector3 centre, float duration)
        {
            int hits = Physics.OverlapSphereNonAlloc(centre, NoBuildRange, _noBuildBuffer, _noBuildMask, QueryTriggerInteraction.Collide);
            var colour = new Color(1f, 0.15f, 0.15f);
            for (int h = 0; h < hits; h++)
            {
                var b = _noBuildBuffer[h].bounds;
                Vector3 min = b.min, max = b.max;
                var c = new Vector3[8];
                for (int k = 0; k < 8; k++) c[k] = new Vector3((k & 1) == 0 ? min.x : max.x, (k & 2) == 0 ? min.y : max.y, (k & 4) == 0 ? min.z : max.z);
                for (int k = 0; k < 8; k++)
                    for (int bit = 1; bit < 8; bit <<= 1)
                        if ((k & bit) == 0) Line(player, duration, colour, c[k], c[k | bit]);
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
            public const float VisibleHeight = 1f;     // part of a foundation that should stay above ground
            public const float BuriedLimit = 0.5f;     // 50% or more of that under ground = too low
            public const float MaxFloat = 2f;          // any corner more than this above ground = too high
            public const int MaxLevels = 8;
            public const float MaxBuriedSnap = 0.9f;   // snap may bury, but never a whole foundation (the game refuses that)

            // ground: terrain heights under the corners and centre; top: foundation top at level 0
            public static bool Fits(float[] ground, float top)
            {
                float bottom = top - VisibleHeight;
                float buried = 0f;
                foreach (float g in ground)
                {
                    float under = (g - bottom) / VisibleHeight;
                    buried += under < 0f ? 0f : (under > 1f ? 1f : under);
                    if (bottom - g > MaxFloat) return false;
                }
                return buried / ground.Length < BuriedLimit;
            }

            // mode 2: each foundation takes the fitting level nearest to 0; mode 3: one level for all or nothing
            public static Status Pick(float[][] grounds, float[] tops, int mode, int[] levels)
            {
                int n = tops.Length;
                if (n == 0) return Status.Blocked;
                var fits = new bool[n, 2 * MaxLevels + 1];
                for (int i = 0; i < n; i++)
                    for (int k = -MaxLevels; k <= MaxLevels; k++)
                        fits[i, k + MaxLevels] = Fits(grounds[i], tops[i] + k * Step);

                if (mode == 3)
                {
                    foreach (int k in Nearest())
                    {
                        bool all = true;
                        for (int i = 0; i < n && all; i++) all = fits[i, k + MaxLevels];
                        if (!all) continue;
                        for (int i = 0; i < n; i++) levels[i] = k;
                        return Status.Flat;
                    }
                    return Status.Blocked;
                }

                int min = int.MaxValue, max = int.MinValue;
                for (int i = 0; i < n; i++)
                {
                    bool found = false;
                    foreach (int k in Nearest())
                    {
                        if (!fits[i, k + MaxLevels]) continue;
                        levels[i] = k;
                        found = true;
                        break;
                    }
                    if (!found) return Status.Blocked;
                    if (levels[i] < min) min = levels[i];
                    if (levels[i] > max) max = levels[i];
                }
                int spread = max - min;
                return spread == 0 ? Status.Flat : spread == 1 ? Status.OneStep : Status.MultiStep;
            }

            // share of the visible part under ground (0..1) and metres floating past MaxFloat
            public static float Buried(float[] ground, float top)
            {
                float bottom = top - VisibleHeight, buried = 0f;
                foreach (float g in ground)
                {
                    float under = (g - bottom) / VisibleHeight;
                    buried += under < 0f ? 0f : (under > 1f ? 1f : under);
                }
                return buried / ground.Length;
            }

            public static float FloatExcess(float[] ground, float top)
            {
                float bottom = top - VisibleHeight, excess = 0f;
                foreach (float g in ground) excess = System.Math.Max(excess, bottom - g - MaxFloat);
                return excess;
            }

            // Snap: one level for every foundation. allFit = every foundation fits there; otherwise the level with
            // the least burying where nothing floats. No such level: cost stays float.MaxValue.
            public static int CommonLevel(float[][] grounds, float[] tops, out bool allFit, out float cost)
            {
                int bestLevel = 0;
                bool bestFit = false;
                float bestCost = float.MaxValue;
                foreach (int k in Nearest())
                {
                    bool fit = true, floats = false;
                    float c = 0f;
                    for (int i = 0; i < tops.Length; i++)
                    {
                        float top = tops[i] + k * Step;
                        if (!Fits(grounds[i], top)) fit = false;
                        float buried = Buried(grounds[i], top);
                        if (FloatExcess(grounds[i], top) > 0f || buried > MaxBuriedSnap) floats = true;
                        c += buried;
                    }
                    if (floats) continue; // placeable only: no foundation in the air or fully under ground
                    // a fitting level beats any non-fitting one; among fitting ones the nearest to the aim stays,
                    // among non-fitting ones the cheaper one wins
                    if ((fit && !bestFit) || (!fit && !bestFit && c < bestCost - 0.0001f))
                    {
                        bestLevel = k;
                        bestFit = fit;
                        bestCost = c;
                    }
                }
                allFit = bestFit;
                cost = bestCost;
                return bestLevel;
            }

            // 0, 1, -1, 2, -2, ...: prefer going up on a tie, like stepping up a slope
            private static IEnumerable<int> Nearest()
            {
                yield return 0;
                for (int k = 1; k <= MaxLevels; k++)
                {
                    yield return k;
                    yield return -k;
                }
            }
        }
        // </levels>
    }
}
