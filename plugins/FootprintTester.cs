using System.Collections.Generic;
using System.Text;
using Oxide.Core;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Footprint Tester", "Alex", "1.0.0")]
    [Description("Save the foundation footprint of a base and test-place it anywhere with a preview")]
    public class FootprintTester : RustPlugin
    {
        // ---------- tuning knobs (guessed, tune on the server) ----------

        private const int MaxSaves = 5;
        private const float AimRange = 80f;
        private const float StandOut = 0.75f;         // lowest foundation top above the aimed point; must stay above BuriedLimit * VisibleHeight
        private const float RaiseStep = 0.25f;        // R moves the preview up by this much
        private const float RaiseMax = 6f;            // past this R wraps back to 0
        private const float AreaMargin = 0.5f;        // tolerance around the pos1/pos2 rectangle
        private const float AreaHeight = 9f;          // foundations this far above/below pos1/pos2 still count
        private const float PreviewInterval = 0.3f;
        private const float SelectionInterval = 1f;
        private const string ToolItem = "rock";       // the held item; not hammer/planner, those have their own binds
        private const string ToolPrefix = "Footprint: ";

        private int _groundMask;
        private int _constructionMask;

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
            public int Mode;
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
            public float Raise;
            public int HeldTicks;
        }

        // ---------- setup ----------

        private void Init()
        {
            _groundMask = LayerMask.GetMask("Terrain", "World");
            _constructionMask = LayerMask.GetMask("Construction");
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
                case "confirm": Confirm(player, rest); break;
                case "cancel":
                    _selections.Remove(player.userID);
                    SendReply(player, "Footprint-Auswahl abgebrochen.");
                    break;
                case "load": Load(player, rest); break;
                case "delete": Delete(player, rest); break;
                default: Usage(player); break;
            }
        }

        [ChatCommand("footload")]
        private void CmdFootLoad(BasePlayer player, string command, string[] args)
        {
            if (player != null && player.IsAdmin) Load(player, args.Length > 0 ? args[0] : null);
        }

        [ChatCommand("footdelete")]
        private void CmdFootDelete(BasePlayer player, string command, string[] args)
        {
            if (player != null && player.IsAdmin) Delete(player, args.Length > 0 ? args[0] : null);
        }

        [ChatCommand("footconfirm")]
        private void CmdFootConfirm(BasePlayer player, string command, string[] args)
        {
            if (player != null && player.IsAdmin) Confirm(player, args.Length > 0 ? args[0] : null);
        }

        private void Usage(BasePlayer player)
        {
            SendReply(player,
                "<color=#ffb400>Footprint Tester</color>\n" +
                "<color=#ffd966>/foot save Name</color>  Auswahl starten, dann 2 Foundations mit dem Hammer schlagen\n" +
                "<color=#ffd966>/foot setpos1 | setpos2</color>  Ecke auf die Foundation setzen, auf die du schaust\n" +
                "<color=#ffd966>/foot confirm 1|2|3</color>  speichern: 1 = ignoriert Terrain, 2 = passt Höhe an, 3 = nur eben\n" +
                "<color=#ffd966>/footload [Name]</color>  Liste oder Werkzeug in die Hotbar (Linksklick = bauen, R = höher)\n" +
                "<color=#ffd966>/footdelete Name</color>  löschen (max. " + MaxSaves + " gespeichert)\n" +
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
            SendReply(player, string.Format("Bereich: {0} Foundations, {1} TCs. Speichern mit /foot confirm 1, 2 oder 3.", sel.Foundations.Count, sel.Cupboards.Count));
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

        private void Confirm(BasePlayer player, string modeText)
        {
            var sel = SelectionOf(player);
            if (sel == null) return;
            int mode;
            if (!int.TryParse(modeText, out mode) || mode < 1 || mode > 3)
            {
                SendReply(player, "Benutzung: /foot confirm 1|2|3 (1 = ignoriert Terrain, 2 = passt Höhe an, 3 = nur eben)");
                return;
            }
            sel.Foundations.RemoveAll(b => b == null || b.IsDestroyed);
            if (sel.Foundations.Count == 0) { SendReply(player, "Noch kein Bereich: markier 2 Foundations."); return; }

            var fp = BuildFootprint(sel, mode, Yaw(player));
            var saves = SavesOf(player);
            saves.RemoveAll(f => string.Equals(f.Name, fp.Name, System.StringComparison.OrdinalIgnoreCase));
            if (saves.Count >= MaxSaves) { SendReply(player, "Max. " + MaxSaves + " Footprints. Lösch erst einen."); return; }
            saves.Add(fp);
            SaveData();
            _selections.Remove(player.userID);
            SendReply(player, string.Format("Footprint '{0}' gespeichert (Modus {1}, {2} Foundations, {3} TCs). Laden mit /footload {0}",
                fp.Name, mode, fp.Foundations.Count, fp.Cupboards.Count));
        }

        // footprint space: origin at the foundations' centre (x/z) and the lowest pivot (y), forward = the saver's view
        private Footprint BuildFootprint(Selection sel, int mode, float yaw)
        {
            var fp = new Footprint { Name = sel.Name, Mode = mode };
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

        private void Load(BasePlayer player, string name)
        {
            var saves = SavesOf(player);
            if (string.IsNullOrEmpty(name))
            {
                if (saves.Count == 0) { SendReply(player, "Keine Footprints gespeichert. Start mit /foot save Name."); return; }
                var sb = new StringBuilder("<color=#ffb400>Deine Footprints</color> (" + saves.Count + "/" + MaxSaves + ")");
                foreach (var f in saves)
                    sb.Append("\n<color=#ffd966>" + f.Name + "</color>  Modus " + f.Mode + ", " + f.Foundations.Count + " Foundations, " + f.Cupboards.Count + " TCs");
                sb.Append("\nLaden: /footload Name");
                SendReply(player, sb.ToString());
                return;
            }
            var fp = FindSave(player, name);
            if (fp == null) { SendReply(player, "Kein Footprint '" + name + "'. Liste: /footload"); return; }
            var item = ItemManager.CreateByName(ToolItem, 1);
            if (item == null) { SendReply(player, "Werkzeug-Item '" + ToolItem + "' fehlt im Spiel."); return; }
            item.name = ToolPrefix + fp.Name;
            item.MarkDirty();
            player.GiveItem(item);
            SendReply(player, "Footprint-Werkzeug '" + fp.Name + "' (Modus " + fp.Mode + ") in deinem Inventar. Halt es in der Hand: Linksklick = bauen, R = höher.");
        }

        private void Delete(BasePlayer player, string name)
        {
            if (string.IsNullOrEmpty(name)) { SendReply(player, "Benutzung: /footdelete Name"); return; }
            int removed = SavesOf(player).RemoveAll(f => string.Equals(f.Name, name, System.StringComparison.OrdinalIgnoreCase));
            SaveData();
            SendReply(player, removed > 0 ? "Footprint '" + name + "' gelöscht." : "Kein Footprint '" + name + "'.");
        }

        // ---------- held tool: preview, raise, place ----------

        private Footprint HeldFootprint(BasePlayer player)
        {
            var item = player != null ? player.GetActiveItem() : null;
            if (item == null || item.info.shortname != ToolItem || item.name == null || !item.name.StartsWith(ToolPrefix)) return null;
            return FindSave(player, item.name.Substring(ToolPrefix.Length));
        }

        private PreviewState PreviewOf(BasePlayer player)
        {
            ulong id = player.userID;
            PreviewState state;
            if (!_previews.TryGetValue(id, out state)) _previews[id] = state = new PreviewState();
            return state;
        }

        private void Raise(PreviewState state)
        {
            state.Raise += RaiseStep;
            if (state.Raise > RaiseMax + 0.001f) state.Raise = 0f;
        }

        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (input == null || !player.IsAdmin) return;
            bool fire = input.WasJustPressed(BUTTON.FIRE_PRIMARY);
            bool reload = input.WasJustPressed(BUTTON.RELOAD);
            if (!fire && !reload) return;
            var fp = HeldFootprint(player);
            if (fp == null) return;
            var state = PreviewOf(player);
            if (reload)
            {
                Raise(state);
                state.HeldTicks = 0;
                return;
            }
            Place(player, fp, state.Raise);
        }

        private void PreviewTick()
        {
            foreach (var player in BasePlayer.activePlayerList)
            {
                if (player == null || !player.IsAdmin) continue;
                var fp = HeldFootprint(player);
                if (fp == null) continue;
                var state = PreviewOf(player);
                // holding R keeps sliding up; a tap is handled in OnPlayerInput
                if (player.serverInput != null && player.serverInput.IsDown(BUTTON.RELOAD))
                {
                    if (++state.HeldTicks >= 2) Raise(state);
                }
                else state.HeldTicks = 0;

                var plan = MakePlan(player, fp, state.Raise);
                if (plan == null) continue;
                Color colour = StatusColour(plan.Status);
                for (int i = 0; i < fp.Foundations.Count; i++)
                    DrawPiece(player, fp.Foundations[i], plan.Positions[i], plan.Rotations[i], colour, PreviewInterval + 0.05f);
            }
        }

        private class Plan
        {
            public List<Vector3> Positions = new List<Vector3>();
            public List<Quaternion> Rotations = new List<Quaternion>();
            public List<Vector3> CupboardPositions = new List<Vector3>();
            public List<Quaternion> CupboardRotations = new List<Quaternion>();
            public FootLevels.Status Status;
            public string Reason;
        }

        private Plan MakePlan(BasePlayer player, Footprint fp, float raise)
        {
            RaycastHit hit;
            if (!Physics.Raycast(player.eyes.HeadRay(), out hit, AimRange, _groundMask | _constructionMask, QueryTriggerInteraction.Ignore)) return null;
            float yaw = Yaw(player);
            var rotation = Quaternion.Euler(0f, yaw, 0f);
            var plan = new Plan();
            int count = fp.Foundations.Count;
            var levels = new int[count];

            if (fp.Mode == 1)
            {
                plan.Status = FootLevels.Status.Free;
            }
            else
            {
                var grounds = new float[count][];
                var tops = new float[count];
                for (int i = 0; i < count; i++)
                {
                    var p = fp.Foundations[i];
                    Vector3 pivot = PivotAt(hit.point, rotation, p, raise, 0);
                    tops[i] = pivot.y + p.Top;
                    var q = rotation * Quaternion.Euler(0f, p.Yaw, 0f);
                    var samples = new List<float>();
                    Vector3 sum = Vector3.zero;
                    for (int c = 0; c + 1 < p.Corners.Count; c += 2)
                    {
                        Vector3 corner = pivot + q * new Vector3(p.Corners[c], 0f, p.Corners[c + 1]);
                        sum += corner;
                        samples.Add(GroundAt(corner));
                    }
                    if (samples.Count > 0) samples.Add(GroundAt(sum / (samples.Count)));
                    else samples.Add(GroundAt(pivot));
                    grounds[i] = samples.ToArray();
                }
                plan.Status = FootLevels.Pick(grounds, tops, fp.Mode, levels);
                if (plan.Status == FootLevels.Status.Blocked) plan.Reason = fp.Mode == 3 ? "nicht alles auf einer Ebene möglich" : "Terrain zu steil oder zu tief";
            }

            for (int i = 0; i < count; i++)
            {
                var p = fp.Foundations[i];
                Vector3 pivot = PivotAt(hit.point, rotation, p, raise, levels[i]);
                var q = rotation * Quaternion.Euler(0f, p.Yaw, 0f);
                plan.Positions.Add(pivot);
                plan.Rotations.Add(q);
                // mode 2 and 3 also respect what is already built there
                if (fp.Mode != 1 && plan.Status != FootLevels.Status.Blocked && Occupied(pivot + Vector3.up * (p.Top - 0.5f)))
                {
                    plan.Status = FootLevels.Status.Blocked;
                    plan.Reason = "da steht schon etwas";
                }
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

        private void Place(BasePlayer player, Footprint fp, float raise)
        {
            var plan = MakePlan(player, fp, raise);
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
                default: return "Terrain ignoriert";
            }
        }

        private static void DrawPiece(BasePlayer player, Piece p, Vector3 pivot, Quaternion rotation, Color colour, float duration)
        {
            var points = new List<Vector3>();
            for (int c = 0; c + 1 < p.Corners.Count; c += 2)
                points.Add(pivot + rotation * new Vector3(p.Corners[c], p.Top + 0.1f, p.Corners[c + 1]));
            DrawOutline(player, points, colour, duration);
        }

        private static void DrawBlock(BasePlayer player, BuildingBlock block, Color colour, float duration)
        {
            var points = new List<Vector3>();
            float top = block.bounds.max.y + 0.1f;
            foreach (var corner in FoundationCorners(block))
            {
                Vector3 local = block.transform.InverseTransformPoint(corner);
                points.Add(block.transform.TransformPoint(new Vector3(local.x, top, local.z)));
            }
            DrawOutline(player, points, colour, duration);
        }

        // corners come from sockets in no fixed order, so sort them around their centre before joining them up
        private static void DrawOutline(BasePlayer player, List<Vector3> points, Color colour, float duration)
        {
            if (points.Count < 2) return;
            Vector3 centre = Vector3.zero;
            foreach (var p in points) centre += p;
            centre /= points.Count;
            points.Sort((a, b) => Mathf.Atan2(a.z - centre.z, a.x - centre.x).CompareTo(Mathf.Atan2(b.z - centre.z, b.x - centre.x)));
            for (int i = 0; i < points.Count; i++)
            {
                Vector3 a = points[i], b = points[(i + 1) % points.Count];
                player.SendConsoleCommand("ddraw.line", duration, colour, a, b);
                // a short inset line per edge gives the "slight colour" fill without hundreds of commands
                player.SendConsoleCommand("ddraw.line", duration, colour, Vector3.Lerp(a, centre, 0.15f), Vector3.Lerp(b, centre, 0.15f));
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
            public enum Status { Free, Flat, OneStep, MultiStep, Blocked }

            public const float Step = 1.5f;            // one level = half a wall, so 2 levels = a whole wall
            public const float VisibleHeight = 1f;     // part of a foundation that should stay above ground
            public const float BuriedLimit = 0.5f;     // 50% or more of that under ground = too low
            public const float MaxFloat = 2f;          // any corner more than this above ground = too high
            public const int MaxLevels = 8;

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
