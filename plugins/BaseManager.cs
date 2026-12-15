using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Oxide.Core;
using Oxide.Game.Rust.Cui;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Base Manager", "Alex", "2.0.0")]
    [Description("Save whole bases in phases (tracked build order), load them anywhere with a preview and an animated build, raid cost calculator")]
    public class BaseManager : RustPlugin
    {
        // Container skin colours exist only on staging (and future builds), not on main: reach them by
        // reflection so one plugin file compiles and runs on both server branches.
        private static readonly System.Reflection.PropertyInfo ColourProp = typeof(BuildingBlock).GetProperty("customColour");
        private static readonly System.Reflection.MethodInfo SetColourMethod = typeof(BuildingBlock).GetMethod("SetCustomColour", new[] { typeof(uint) });
        private static readonly System.Reflection.MethodInfo PlayerColourMethod = typeof(BuildingBlock).GetMethod("GetShippingContainerBlockColourForPlayer");
        private static readonly System.Reflection.MethodInfo GradeColourMethod = typeof(BuildingBlock).GetMethod("ChangeGradeAndSkin",
            new[] { typeof(BuildingGrade.Enum), typeof(ulong), typeof(bool), typeof(bool), typeof(uint?) });

        private static uint ColourOf(BuildingBlock block) => ColourProp != null ? (uint)ColourProp.GetValue(block) : 0u;

        private static void SetColour(BuildingBlock block, uint colour)
        {
            if (SetColourMethod != null) SetColourMethod.Invoke(block, new object[] { colour });
        }

        private static uint PlayerColour(BasePlayer player) => PlayerColourMethod != null ? (uint)PlayerColourMethod.Invoke(null, new object[] { player }) : 0u;

        private static void ChangeGrade(BuildingBlock block, BuildingGrade.Enum grade, ulong skin, uint? colour)
        {
            if (GradeColourMethod != null) GradeColourMethod.Invoke(block, new object[] { grade, skin, false, true, colour });
            else block.ChangeGradeAndSkin(grade, skin, false, true);
        }
        // ---------- tuning knobs ----------

        private const int MaxBases = 10;
        private const float AimRange = 80f;
        private const float StandOut = 0.75f;         // lowest foundation top above the aimed point
        private const float RaiseStep = 0.25f;
        private const float RaiseMax = 6f;
        private const float NudgeMove = 0.5f;
        private const float NudgeMax = 30f;
        private const int DefaultMode = 2;
        private const float PreviewInterval = 0.5f;
        private const float StillRedraw = 2f;
        private const int MaxReasonLabels = 12;
        private const float SelectionInterval = 1f;
        private const string ToolItem = "rock";       // the held item; not hammer/planner, those have their own binds
        private const string ToolPrefix = "Base: ";
        private const string PhaseTag = " | Phase ";
        private const string ModeTag = " | Modus ";
        private const int SnapDefault = 60;           // snap search radius in metres
        private const int SnapMax = 300;
        private const int FillLines = 3;
        private const float NoBuildRange = 60f;
        private const float JobTick = 0.1f;           // the animated build runs in steps of this many seconds
        private const float DefaultSpeed = 8f;        // building parts per second
        private const float MaxSpeed = 200f;
        private const float FreshTime = 1.5f;         // fake materials: a new part stays green this long
        private const float AskTimeout = 30f;         // "overwrite earlier phases?" counts as no after this
        private const ulong ContainerSkin = 10221;    // shipping container metal skin, it takes colours
        private const uint ColourNew = 2, ColourPhase = 13, ColourUp = 1, ColourWarn = 11, ColourOld = 0; // palette: green, yellow, blue, red; 0 = plain grey sheet metal
        private const float MatchDistance = 0.2f;     // a world entity is the saved one when it stands this close

        private int _groundMask;
        private int _constructionMask;
        private int _noBuildMask;
        private readonly Collider[] _noBuildBuffer = new Collider[8]; // ponytail: only the first 8 zones near the aim are drawn

        private Dictionary<ulong, List<BaseSave>> _bases = new Dictionary<ulong, List<BaseSave>>();
        private Dictionary<string, string> _photos = new Dictionary<string, string>(); // "owner|base|phase" -> jpg as base64
        private readonly Dictionary<ulong, Session> _sessions = new Dictionary<ulong, Session>();
        private readonly Dictionary<ulong, PreviewState> _previews = new Dictionary<ulong, PreviewState>();
        private readonly Dictionary<ulong, Job> _jobs = new Dictionary<ulong, Job>();
        private readonly Dictionary<ulong, UiState> _ui = new Dictionary<ulong, UiState>();
        private readonly Dictionary<string, Footprint> _footCache = new Dictionary<string, Footprint>();
        private readonly Dictionary<uint, ItemDefinition> _deployItem = new Dictionary<uint, ItemDefinition>(); // prefab id -> item that places it
        private bool _quiet;                          // our own spawns and kills are not tracked

        // ---------- saved data ----------

        // one saved entity; position and rotation are in the base frame (anchor at the base, yaw of the anchor)
        private class Ent
        {
            public int Id;
            public string Prefab;
            public float X, Y, Z, RX, RY, RZ;
            public ulong Skin;
            public int Group;                         // parts of one original building share a group
            public int Parent = -1;                   // ent id of the parent (lock on a door, ...)
            public string Bone;
            public float Top;                         // foundations: top above the pivot
            public List<float> Corners;               // foundations: x,z corner pairs in piece space
            public float SoftX, SoftZ;                // walls: soft side direction in the base frame
        }

        // timeline: T 0 = built (G = grade), 1 = grade changed to G, 2 = removed
        private class Ev
        {
            public int E, T, G;
            public ulong S;                           // grade skin
            public uint C;                            // container colour
        }

        private class Wire
        {
            public int From, Out, To, In, Colour;
            public List<float> Points = new List<float>();
        }

        private class Phase
        {
            public string Name;
            public int End;                           // this phase is the events up to End
            public string Saved;
            public List<Wire> Wires = new List<Wire>();
            public Dictionary<string, int> Cost = new Dictionary<string, int>();
            public Dictionary<string, int> Upkeep = new Dictionary<string, int>();
            public int Tcs, Blocks, Deployables;
        }

        private class BaseSave
        {
            public string Name;
            public string Desc = "";
            public bool Finished, PowerOn, CropsGrown;
            public bool Timeline = true;              // false: no tracked order (old footprints), built bottom to top
            public int NextId;
            public bool HasAnchor;                    // where the base stands in this world (for later phases)
            public float AX, AY, AZ, AYaw;
            public bool HasArea;                      // saved by area: the box in the base frame, reused by later saves
            public float AreaX0, AreaY0, AreaZ0, AreaX1, AreaY1, AreaZ1;
            public List<Ent> Ents = new List<Ent>();
            public List<Ev> Events = new List<Ev>();
            public List<Phase> Phases = new List<Phase>();
        }

        // ---------- runtime ----------

        // a player's live base: tracking what he builds, the selected area, a pending yes/no question
        private class Session
        {
            public BaseSave Base;
            public bool Tracking;
            public bool HasAnchor;
            public Vector3 O;
            public float Yaw;
            public Dictionary<ulong, int> Map = new Dictionary<ulong, int>();   // net id -> ent id
            public List<Ev> Pending = new List<Ev>();                           // tracked since the last saved phase
            public Dictionary<ulong, int> Groups = new Dictionary<ulong, int>(); // building id -> group
            public bool Selecting;
            public Vector3? P1, P2;
            public float AreaUp = 4f, AreaDown = 2f;
            public Ask Ask;
        }

        private class Ask
        {
            public List<Ev> Events;
            public string Label;
            public bool Finish;
            public HashSet<int> Earlier;
            public List<BaseEntity> World;
            public Timer Timeout;
        }

        // ---------- setup ----------

        private void Init()
        {
            _groundMask = LayerMask.GetMask("Terrain", "World");
            _constructionMask = LayerMask.GetMask("Construction");
            _noBuildMask = Rust.Layers.Mask.Prevent_Building;
            try { _bases = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, List<BaseSave>>>(Name); }
            catch (Exception e) { PrintWarning("Could not read bases, starting empty: " + e.Message); }
            if (_bases == null) _bases = new Dictionary<ulong, List<BaseSave>>();
            try { _photos = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, string>>(Name + "_photos"); }
            catch (Exception e) { PrintWarning("Could not read photos: " + e.Message); }
            if (_photos == null) _photos = new Dictionary<string, string>();
            if (_bases.Count == 0) MigrateFootprints();
        }

        private void OnServerInitialized()
        {
            foreach (var def in ItemManager.itemList)
            {
                var mod = def.GetComponent<ItemModDeployable>();
                if (mod != null && mod.entityPrefab != null && mod.entityPrefab.isValid) _deployItem[mod.entityPrefab.resourceID] = def;
            }
            timer.Every(PreviewInterval, PreviewTick);
            timer.Every(SelectionInterval, SelectionTick);
            timer.Every(JobTick, JobTickAll);
            timer.Every(5f, KeepAlive);
        }

        private void Unload()
        {
            SaveData();
            foreach (var job in _jobs.Values) { job.XRay = false; XRay(job); }
            foreach (var player in BasePlayer.activePlayerList)
            {
                CuiHelper.DestroyUi(player, HudUi);
                CuiHelper.DestroyUi(player, MenuUi);
                CuiHelper.DestroyUi(player, BuildUi);
                CuiHelper.DestroyUi(player, AreaUi);
                CuiHelper.DestroyUi(player, AskUi);
                CuiHelper.DestroyUi(player, MainUi);
            }
        }

        private void SaveData()
        {
            Interface.Oxide.DataFileSystem.WriteObject(Name, _bases);
        }

        private void SavePhotos() => Interface.Oxide.DataFileSystem.WriteObject(Name + "_photos", _photos);

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            Job job;
            if (_jobs.TryGetValue(player.userID, out job)) { job.XRay = false; XRay(job); } // nothing stays left out
            _previews.Remove(player.userID);
            _ui.Remove(player.userID);
        }

        // old FootprintTester saves become bases with one phase (foundations and TCs, no tracked order)
        private void MigrateFootprints()
        {
            Dictionary<ulong, List<Footprint>> old = null;
            try
            {
                if (!Interface.Oxide.DataFileSystem.ExistsDatafile("FootprintTester")) return;
                old = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, List<Footprint>>>("FootprintTester");
            }
            catch (Exception e) { PrintWarning("Could not read old footprints: " + e.Message); }
            if (old == null) return;
            int count = 0;
            foreach (var pair in old)
            {
                var list = new List<BaseSave>();
                foreach (var fp in pair.Value)
                {
                    if (list.Count >= MaxBases) break;
                    var b = new BaseSave { Name = fp.Name, Timeline = false, Desc = "aus Footprint Tester übernommen" };
                    foreach (var p in fp.Foundations)
                    {
                        var e = new Ent { Id = b.NextId++, Prefab = p.Prefab, X = p.X, Y = p.Y, Z = p.Z, RY = p.Yaw, Skin = p.Skin, Group = p.Group, Top = p.Top, Corners = new List<float>(p.Corners) };
                        b.Ents.Add(e);
                        b.Events.Add(new Ev { E = e.Id, T = 0, G = p.Grade });
                    }
                    foreach (var tc in fp.Cupboards)
                    {
                        if (tc.Support < 0 || tc.Support >= fp.Foundations.Count) continue;
                        var s = fp.Foundations[tc.Support];
                        var e = new Ent { Id = b.NextId++, Prefab = tc.Prefab, X = s.X + tc.X, Y = s.Y + tc.Y, Z = s.Z + tc.Z, RY = tc.Yaw, Skin = tc.Skin, Group = tc.Group };
                        b.Ents.Add(e);
                        b.Events.Add(new Ev { E = e.Id, T = 0, G = -1 });
                    }
                    b.Phases.Add(new Phase { Name = "Footprint", End = b.Events.Count, Saved = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), Blocks = fp.Foundations.Count, Tcs = fp.Cupboards.Count });
                    list.Add(b);
                    count++;
                }
                _bases[pair.Key] = list;
            }
            SaveData();
            Puts("Migrated " + count + " footprints from FootprintTester.");
        }

        private List<BaseSave> BasesOf(BasePlayer player)
        {
            List<BaseSave> list;
            if (!_bases.TryGetValue(player.userID, out list)) _bases[player.userID] = list = new List<BaseSave>();
            return list;
        }

        private BaseSave FindBase(BasePlayer player, string name)
        {
            if (name == null) return null;
            foreach (var b in BasesOf(player))
                if (string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)) return b;
            return null;
        }

        private static bool ValidName(string name)
        {
            return name != null && System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z0-9_-]{1,24}$");
        }

        private Session SessionOf(BasePlayer player)
        {
            Session s;
            return _sessions.TryGetValue(player.userID, out s) ? s : null;
        }

        // a session for this base: the running one, or a new one at the base's last known place
        private Session OpenSession(BasePlayer player, BaseSave b)
        {
            var s = SessionOf(player);
            if (s != null && s.Base == b) return s;
            s = new Session { Base = b };
            if (b.HasAnchor) { s.HasAnchor = true; s.O = new Vector3(b.AX, b.AY, b.AZ); s.Yaw = b.AYaw; }
            _sessions[player.userID] = s;
            return s;
        }

        // ---------- commands ----------

        // /build ... = /base ...
        [ChatCommand("build")]
        private void CmdBuild(BasePlayer player, string command, string[] args) => CmdBase(player, command, args);

        [ChatCommand("base")]
        private void CmdBase(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (!player.IsAdmin) { SendReply(player, "Nur für Admins."); return; }
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            string a1 = args.Length > 1 ? args[1] : null;
            string rest = args.Length > 1 ? string.Join(" ", args, 1, args.Length - 1) : null;
            switch (sub)
            {
                case "": case "menu": OpenMain(player, null); break;
                case "start": StartTracking(player, a1); break;
                case "stop": StopTracking(player); break;
                case "save": SaveCommand(player, args); break;
                case "finish": SaveCommand(player, new[] { "save", "finish" }); break;
                case "area": StartArea(player, a1, args.Length > 2 ? args[2] : null); break;
                case "pos1": SetAreaPos(player, 1); break;
                case "pos2": SetAreaPos(player, 2); break;
                case "yes": case "ja": Answer(player, true); break;
                case "no": case "nein": Answer(player, false); break;
                case "load": Load(player, a1, args.Length > 2 ? args[2] : null, args.Length > 3 ? args[3] : null); break;
                case "nextphase": case "next": StepPhase(player, 1); break;
                case "redo": case "neu": RedoPhase(player); break;
                case "previousphase": case "prev": StepPhase(player, -1); break;
                case "complete": CompleteBuild(player); break;
                case "speed": SetSpeed(player, a1); break;
                case "fake": SetFake(player, true); break;
                case "real": SetFake(player, false); break;
                case "delete": Delete(player, a1); break;
                case "list": ListBases(player); break;
                case "snap": SnapBuild(player, a1); break;
                case "tol": SetTolerance(player, a1); break;
                case "lock": ToggleLock(player); break;
                case "desc": SetDesc(player, rest); break;
                default: Usage(player); break;
            }
        }

        private void Usage(BasePlayer player)
        {
            SendReply(player,
                "<color=#ffb400>Base Manager</color>  (/base = Menü)\n" +
                "Eine Base besteht aus Phasen. " + PhaseHelp + "\n" +
                "<color=#ffd966>/base start Name</color>  ab jetzt mitschreiben, was du baust, upgradest und abreißt\n" +
                "<color=#ffd966>/base save [Name] [Phase]</color>  laufende Phase abschließen, die nächste startet\n" +
                "<color=#ffd966>/base save finish</color>  letzte Phase, Base fertig  ·  <color=#ffd966>/base stop</color>  nicht mehr mitschreiben\n" +
                "<color=#ffd966>/base area [Name] [new]</color>  Bereich: beim ersten Mal 2 Ecken (wo du stehst), danach wird er wiederverwendet\n" +
                "<color=#ffd966>/base load Name [Phase] [1|2|3]</color>  Werkzeug: Vorschau, Linksklick = bauen\n" +
                "<color=#ffd966>/base nextphase | previousphase | complete</color>  beim Bauen: Phase vor/zurück, alles fertig\n" +
                "<color=#ffd966>/base speed 1-" + MaxSpeed + "</color>  Teile pro Sekunde  ·  <color=#ffd966>/base fake | real</color>  Farb-Modus oder echte Materialien\n" +
                "<color=#ffd966>/base delete Name</color>  ·  <color=#ffd966>/base list</color>  ·  max. " + MaxBases + " Basen\n" +
                "<color=#ffd966>/base snap [Meter] | lock | tol 0-100</color>  Vorschau: Snap-Menü (Platz suchen), festhalten, im Boden erlaubt");
        }

        private void ListBases(BasePlayer player)
        {
            var list = BasesOf(player);
            if (list.Count == 0) { SendReply(player, "Noch keine Basen. /base start Name"); return; }
            var sb = new StringBuilder("<color=#ffb400>Deine Basen</color> (" + list.Count + "/" + MaxBases + ")");
            foreach (var b in list)
                sb.Append("\n<color=#ffd966>" + b.Name + "</color>  " + b.Phases.Count + " Phasen" + (b.Finished ? ", fertig" : "") +
                    (b.Phases.Count > 0 ? ", " + b.Phases[b.Phases.Count - 1].Blocks + " Bauteile" : ""));
            SendReply(player, sb.ToString());
        }

        private void Delete(BasePlayer player, string name)
        {
            var b = FindBase(player, name);
            if (b == null) { SendReply(player, "Keine Base '" + name + "'. /base list"); return; }
            BasesOf(player).Remove(b);
            var s = SessionOf(player);
            if (s != null && s.Base == b) _sessions.Remove(player.userID);
            foreach (var key in _photos.Keys.Where(k => k.StartsWith(player.userID + "|" + b.Name + "|")).ToList()) _photos.Remove(key);
            InvalidateCaches(b);
            SaveData();
            SavePhotos();
            SendReply(player, "Base '" + b.Name + "' gelöscht.");
        }

        private void SetDesc(BasePlayer player, string text)
        {
            var b = SelectedBase(player);
            if (b == null) { SendReply(player, "Erst im Menü (/base) eine Base wählen."); return; }
            b.Desc = (text ?? "").Trim();
            if (b.Desc.Length > 200) b.Desc = b.Desc.Substring(0, 200);
            SaveData();
            SendReply(player, "Beschreibung gespeichert.");
        }

        // ---------- base frame and timeline ----------

        private static Quaternion YawQ(float yaw) => Quaternion.Euler(0f, yaw, 0f);
        private static Vector3 LocalOf(Session s, Vector3 world) => YawQ(-s.Yaw) * (world - s.O);

        private static void SetPose(Ent ent, Vector3 pos, Quaternion rot)
        {
            ent.X = pos.x; ent.Y = pos.y; ent.Z = pos.z;
            var r = rot.eulerAngles;
            ent.RX = r.x; ent.RY = r.y; ent.RZ = r.z;
        }

        // world pose of a saved entity in a base standing at o with yaw; children follow their parent
        private static Vector3 EntWorld(Vector3 o, float yaw, Ent ent, Dictionary<int, Ent> byEnt, out Quaternion rot)
        {
            var pos = new Vector3(ent.X, ent.Y, ent.Z);
            var local = Quaternion.Euler(ent.RX, ent.RY, ent.RZ);
            Ent parent;
            if (ent.Parent >= 0 && byEnt.TryGetValue(ent.Parent, out parent))
            {
                Quaternion pr;
                var pp = EntWorld(o, yaw, parent, byEnt, out pr);
                rot = pr * local;
                return pp + pr * pos;
            }
            rot = YawQ(yaw) * local;
            return o + YawQ(yaw) * pos;
        }

        private class State
        {
            public int Grade = -1;
            public ulong Skin;
            public uint Colour;
            public bool Built;
        }

        private static Dictionary<int, State> Replay(BaseSave b, int end)
        {
            var st = new Dictionary<int, State>();
            for (int i = 0; i < end && i < b.Events.Count; i++) Apply(st, b.Events[i]);
            return st;
        }

        private static void Apply(Dictionary<int, State> st, Ev ev)
        {
            State s;
            if (!st.TryGetValue(ev.E, out s)) st[ev.E] = s = new State();
            if (ev.T == 2) { s.Built = false; return; }
            if (ev.T == 0) s.Built = true;
            s.Grade = ev.G;
            s.Skin = ev.S;
            s.Colour = ev.C;
        }

        private static int PhaseStart(BaseSave b, int k) => k <= 0 ? 0 : b.Phases[Mathf.Min(k, b.Phases.Count) - 1].End;

        private static Ev EventFor(int id, BaseEntity e, int type)
        {
            var block = e as BuildingBlock;
            return block != null
                ? new Ev { E = id, T = type, G = (int)block.grade, S = block.skinID, C = ColourOf(block) }
                : new Ev { E = id, T = type, G = -1 };
        }

        // what a base is made of: building parts, crops, locks and everything a player can place with an item
        private bool Savable(BaseEntity e)
        {
            if (e == null || e.IsDestroyed || e.net == null) return false;
            if (e is BasePlayer || e is BaseCorpse || e is DroppedItem || e is DroppedItemContainer || e is LootContainer || e is BaseVehicle || e is BaseNpc) return false;
            if (e is BuildingBlock || e is GrowableEntity || e is BaseLock) return true;
            return _deployItem.ContainsKey(e.prefabID);
        }

        private static void SetAnchor(Session s, BaseEntity e)
        {
            s.O = e.transform.position;
            s.Yaw = e.transform.eulerAngles.y;
            s.HasAnchor = true;
        }

        private static void StoreAnchor(Session s)
        {
            if (!s.HasAnchor) return;
            var b = s.Base;
            b.HasAnchor = true;
            b.AX = s.O.x; b.AY = s.O.y; b.AZ = s.O.z; b.AYaw = s.Yaw;
        }

        // parts of one building share a group so a load attaches them to one building again
        private static int GroupOf(Session s, BaseEntity e)
        {
            var d = e as DecayEntity;
            if (d == null || d.buildingID == 0) return -1;
            ulong key = (ulong)d.buildingID;
            int g;
            if (s.Groups.TryGetValue(key, out g)) return g;
            g = 0;
            foreach (var ent in s.Base.Ents) g = Mathf.Max(g, ent.Group + 1);
            foreach (var known in s.Groups.Values) g = Mathf.Max(g, known + 1);
            s.Groups[key] = g;
            return g;
        }

        private Ent MakeEnt(Session s, BaseEntity e)
        {
            var ent = new Ent { Id = s.Base.NextId++, Prefab = e.PrefabName, Skin = e.skinID, Group = GroupOf(s, e) };
            var parent = e.GetParentEntity();
            int pid;
            if (parent != null && parent.net != null && s.Map.TryGetValue(parent.net.ID.Value, out pid))
            {
                ent.Parent = pid;
                ent.Bone = e.parentBone != 0 ? StringPool.Get(e.parentBone) : null;
                SetPose(ent, e.transform.localPosition, e.transform.localRotation);
            }
            else SetPose(ent, LocalOf(s, e.transform.position), YawQ(-s.Yaw) * e.transform.rotation);
            var block = e as BuildingBlock;
            if (block != null && IsFoundation(block))
            {
                ent.Top = block.bounds.max.y;
                ent.Corners = new List<float>();
                foreach (var c in FoundationCorners(block))
                {
                    Vector3 l = block.transform.InverseTransformPoint(c);
                    ent.Corners.Add(l.x);
                    ent.Corners.Add(l.z);
                }
            }
            if (block != null && block.ShortPrefabName.StartsWith("wall"))
            {
                // the soft side of a wall faces its local -x
                Vector3 soft = YawQ(-s.Yaw) * (block.transform.rotation * Vector3.left);
                ent.SoftX = soft.x;
                ent.SoftZ = soft.z;
            }
            s.Base.Ents.Add(ent);
            s.Map[e.net.ID.Value] = ent.Id;
            return ent;
        }

        // ---------- tracking: /base start ----------

        private void StartTracking(BasePlayer player, string name)
        {
            var b = name != null ? FindBase(player, name) : SessionOf(player)?.Base;
            if (b == null)
            {
                if (name == null) { SendReply(player, "Benutzung: /base start Name"); return; }
                b = NewBase(player, name);
                if (b == null) return;
            }
            var running = SessionOf(player);
            if (b.Phases.Count > 0 && !(running != null && running.Base == b && running.HasAnchor && Standing(running)))
            {
                // a saved base: continue on a built copy of it (loaded or built anywhere), never start over
                var copy = FindCopy(player, b);
                if (copy == null) { SendReply(player, "Keine passende Kopie von '" + b.Name + "' in der Nähe gefunden. Lade sie erst mit /base load " + b.Name + "."); return; }
                b.Finished = false;
                var rs = OpenSession(player, b);
                rs.O = copy.O; rs.Yaw = copy.Yaw; rs.HasAnchor = true;
                rs.Map.Clear(); foreach (var pair in copy.Map) rs.Map[pair.Key] = pair.Value;
                rs.Groups.Clear(); foreach (var pair in copy.Groups) rs.Groups[pair.Key] = pair.Value;
                rs.Pending.Clear();
                rs.Tracking = true;
                StoreAnchor(rs);
                SaveData();
                SendReply(player, "Weiterbauen an '" + b.Name + "' (Phase " + (b.Phases.Count + 1) + "): " + copy.Matched + "/" + copy.Total + " Teile erkannt, " +
                    Mathf.RoundToInt(Vector3.Distance(player.transform.position, copy.O)) + " m entfernt.\n" + PhaseHelp);
                return;
            }
            if (b.Finished) { SendReply(player, "'" + b.Name + "' ist fertig (/base save finish), es kommen keine Phasen mehr dazu."); return; }
            var s = OpenSession(player, b);
            s.Tracking = true;
            SendReply(player, "Schreibe mit für '" + b.Name + "': Phase " + (b.Phases.Count + 1) + " läuft (bauen, upgraden, abreißen).\n" + PhaseHelp);
        }

        private class Copy
        {
            public Vector3 O;
            public float Yaw;
            public int Matched, Total;
            public Dictionary<ulong, int> Map = new Dictionary<ulong, int>();
            public Dictionary<ulong, int> Groups = new Dictionary<ulong, int>();
        }

        private const float CopyRange = 150f;        // metres around the player searched for a built copy
        private const float CopyShare = 0.6f;
        private const float CopyMatch = 0.6f;        // metres: loaded copies may be off a little (levels, rounding)        // share of the saved parts that must stand where expected

        // A built copy of base b near the player: every live foundation like the saved first one is tried as that
        // foundation (its position and yaw give the base frame), the saved end state is laid over it and the parts
        // standing there are counted. Copies with at least CopyShare matched qualify; the nearest one wins.
        private Copy FindCopy(BasePlayer player, BaseSave b)
        {
            var st = Replay(b, b.Events.Count);
            var byEnt = b.Ents.ToDictionary(x => x.Id);
            var parts = b.Ents.Where(e => { State x; return e.Parent < 0 && st.TryGetValue(e.Id, out x) && x.Built; }).ToList();
            if (parts.Count == 0) return null;
            var r = parts.FirstOrDefault(e => e.Corners != null && e.Corners.Count >= 6) ?? parts[0];
            Vector3 me = player.transform.position;
            var live = new Dictionary<string, List<BaseEntity>>();
            foreach (var n in BaseNetworkable.serverEntities)
            {
                var e = n as BaseEntity;
                if (!Savable(e) || e.GetParentEntity() != null || (e.transform.position - me).sqrMagnitude > CopyRange * CopyRange) continue;
                List<BaseEntity> list;
                if (!live.TryGetValue(e.PrefabName, out list)) live[e.PrefabName] = list = new List<BaseEntity>();
                list.Add(e);
            }
            List<BaseEntity> starts;
            if (!live.TryGetValue(r.Prefab, out starts)) return null;
            Copy best = null;
            float bestDist = float.MaxValue;
            foreach (var c in starts)
            {
                float yaw = c.transform.eulerAngles.y - r.RY;
                var copy = new Copy { Yaw = yaw, O = c.transform.position - YawQ(yaw) * new Vector3(r.X, r.Y, r.Z), Total = parts.Count };
                var used = new HashSet<BaseEntity>();
                foreach (var e in parts)
                {
                    List<BaseEntity> same;
                    if (!live.TryGetValue(e.Prefab, out same)) continue;
                    Quaternion rot;
                    Vector3 w = EntWorld(copy.O, yaw, e, byEnt, out rot);
                    foreach (var x in same)
                    {
                        if (used.Contains(x) || (x.transform.position - w).sqrMagnitude > CopyMatch * CopyMatch) continue;
                        used.Add(x);
                        copy.Map[x.net.ID.Value] = e.Id;
                        var d = x as DecayEntity;
                        if (d != null && d.buildingID != 0) copy.Groups[(ulong)d.buildingID] = e.Group;
                        copy.Matched++;
                        break;
                    }
                }
                if (copy.Matched < CopyShare * parts.Count) continue;
                float dist = (c.transform.position - me).magnitude;
                if (dist < bestDist) { best = copy; bestDist = dist; }
            }
            return best;
        }

        private const string PhaseHelp = "<color=#ffd966>/base save</color> schließt die laufende Phase ab und startet die nächste; <color=#ffd966>/base save finish</color> = letzte Phase, Base fertig.";

        private BaseSave NewBase(BasePlayer player, string name)
        {
            if (!ValidName(name)) { SendReply(player, "Name: 1-24 Zeichen, nur Buchstaben, Zahlen, _ und -."); return null; }
            var list = BasesOf(player);
            if (list.Count >= MaxBases) { SendReply(player, "Schon " + MaxBases + " Basen gespeichert. Erst eine löschen (/base delete Name)."); return null; }
            var b = new BaseSave { Name = name };
            list.Add(b);
            return b;
        }

        private void StopTracking(BasePlayer player)
        {
            var s = SessionOf(player);
            if (s == null || !s.Tracking) { SendReply(player, "Es wird gerade nichts mitgeschrieben."); return; }
            s.Tracking = false;
            SendReply(player, "Mitschreiben gestoppt" + (s.Pending.Count > 0 ? ", " + s.Pending.Count + " Änderungen warten noch auf /base save." : "."));
        }

        private void OnEntityBuilt(Planner planner, GameObject go)
        {
            if (_quiet || planner == null || go == null) return;
            var player = planner.GetOwnerPlayer();
            var e = go.ToBaseEntity();
            if (player == null || e == null || !IsTracking(player)) return;
            timer.Once(TrackDelay, () => TrackBuilt(player, e));
        }

        private void OnItemDeployed(Deployer deployer, BaseEntity entity, BaseEntity slotEntity)
        {
            if (_quiet || deployer == null) return;
            var player = deployer.GetOwnerPlayer();
            if (player == null || !IsTracking(player)) return;
            timer.Once(TrackDelay, () => { TrackBuilt(player, entity); TrackBuilt(player, slotEntity); });
        }

        // Tracking waits a moment so other plugins' next-tick work is done first: auto grade, symmetric
        // copies, auto locks (they fire no hooks). Those then go into the timeline right after the original.
        private const float TrackDelay = 0.25f;

        // a part built and removed within a phase stays in the timeline when something built meanwhile is this close
        // (metres, base frame); generous on purpose: building reach and sockets, better one helper too many
        private const double HelperReach = 6.0;

        private bool IsTracking(BasePlayer player)
        {
            var s = SessionOf(player);
            return s != null && s.Tracking;
        }

        private void TrackBuilt(BasePlayer player, BaseEntity e)
        {
            var s = player != null ? SessionOf(player) : null;
            if (s == null || !s.Tracking || !Savable(e) || s.Map.ContainsKey(e.net.ID.Value)) return;
            if (!s.HasAnchor) SetAnchor(s, e);
            var ent = MakeEnt(s, e);
            s.Pending.Add(EventFor(ent.Id, e, 0));
            // made by plugins right after this part (symmetric copies, auto locks): newer net ids, not tracked yet
            var copies = new HashSet<BaseEntity>();
            AddChildren(e, copies);
            var building = (e as DecayEntity)?.GetBuilding();
            if (building != null)
            {
                foreach (var x in building.buildingBlocks) if (Savable(x)) copies.Add(x);
                foreach (var x in building.decayEntities) if (Savable(x)) copies.Add(x);
            }
            foreach (var x in copies.ToList()) AddChildren(x, copies);
            ulong after = e.net.ID.Value;
            foreach (var x in copies.Where(x => x.net.ID.Value > after && !s.Map.ContainsKey(x.net.ID.Value)).OrderBy(x => x.GetParentEntity() != null ? 1 : 0).ThenBy(x => x.net.ID.Value))
            {
                var copy = MakeEnt(s, x);
                s.Pending.Add(EventFor(copy.Id, x, 0));
            }
        }

        // no grade argument: Carbon unboxes it, and a plugin calling this hook with a null grade threw in the dispatcher
        private void OnStructureUpgrade(BuildingBlock block, BasePlayer player)
        {
            if (_quiet || block == null || block.net == null || player == null) return;
            var s = SessionOf(player);
            if (s == null || !s.Tracking) return;
            ulong nid = block.net.ID.Value;
            timer.Once(TrackDelay, () =>
            {
                int id;
                if (block == null || block.IsDestroyed || !s.Map.TryGetValue(nid, out id) || !s.Tracking) return;
                // this block first, then symmetric twins upgraded by another plugin (no hook): every tracked block
                // of this building whose look differs from what the timeline says
                var st = Replay(s.Base, s.Base.Events.Count);
                foreach (var ev in s.Pending) Apply(st, ev);
                var building = block.GetBuilding();
                var blocks = new List<BuildingBlock> { block };
                if (building != null) blocks.AddRange(building.buildingBlocks.Where(x => x != block).OrderBy(x => x.net != null ? x.net.ID.Value : 0));
                foreach (var x in blocks)
                {
                    int xid;
                    State known;
                    if (x == null || x.IsDestroyed || x.net == null || !s.Map.TryGetValue(x.net.ID.Value, out xid) || !st.TryGetValue(xid, out known) || !known.Built) continue;
                    if ((int)x.grade != known.Grade || x.skinID != known.Skin || ColourOf(x) != known.Colour) s.Pending.Add(EventFor(xid, x, 1));
                }
            });
        }

        // AdminChatCommands' /clear wipes what was built, so the running recording (and its area) goes too;
        // "except" only picks foundations and "cancel" drops that pick, neither clears anything
        private void OnPlayerCommand(BasePlayer player, string command, string[] args)
        {
            if (player == null || command == null || !command.Equals("clear", StringComparison.OrdinalIgnoreCase)) return;
            string sub = args != null && args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (sub == "except" || sub == "cancel") return;
            var s = SessionOf(player);
            if (s == null || !s.Tracking && !s.Selecting && s.Pending.Count == 0) return;
            var b = s.Base;
            int dropped = s.Pending.Count;
            if (s.Ask != null) { s.Ask.Timeout?.Destroy(); CuiHelper.DestroyUi(player, AskUi); }
            CuiHelper.DestroyUi(player, AreaUi);
            _sessions.Remove(player.userID);
            if (b.Phases.Count == 0)
            {
                BasesOf(player).Remove(b);
                SendReply(player, "/clear: Aufnahme von '" + b.Name + "' abgebrochen und verworfen (noch keine Phase gespeichert).");
            }
            else SendReply(player, "/clear: Aufnahme von '" + b.Name + "' abgebrochen, " + dropped + " ungespeicherte Änderungen verworfen. Gespeicherte Phasen bleiben.");
            SaveData();
        }

        private void OnEntityKill(BaseNetworkable entity)
        {
            if (_quiet || entity == null || entity.net == null || _sessions.Count == 0) return;
            ulong nid = entity.net.ID.Value;
            foreach (var s in _sessions.Values)
            {
                int id;
                if (!s.Map.TryGetValue(nid, out id)) continue;
                s.Map.Remove(nid);
                if (s.Tracking) s.Pending.Add(new Ev { E = id, T = 2, G = -1 });
            }
        }

        // ---------- area: two corners with the hammer ----------

        private const string AreaUi = "base.area";
        private const string AskUi = "base.ask";

        private static bool IsNewWord(string word) => word != null && (word.Equals("new", StringComparison.OrdinalIgnoreCase) || word.Equals("neu", StringComparison.OrdinalIgnoreCase));

        // /base area [Name] [new]: corners only for the first area save (or "new"); later phases reuse the stored box
        private void StartArea(BasePlayer player, string a1, string a2 = null)
        {
            bool fresh = IsNewWord(a1) || IsNewWord(a2);
            string name = IsNewWord(a1) ? null : a1;
            var b = name != null ? FindBase(player, name) : SessionOf(player)?.Base ?? SelectedBase(player);
            if (b == null)
            {
                if (name == null) { SendReply(player, "Benutzung: /base area Name (neue oder gespeicherte Base)"); return; }
                b = NewBase(player, name);
                if (b == null) return;
            }
            var s = OpenSession(player, b);
            if (!fresh && b.Phases.Count > 0 && s.HasAnchor)
            {
                s.Selecting = false;
                CuiHelper.DestroyUi(player, AreaUi);
                if (!b.HasArea) { StoreArea(s); SaveData(); }   // saved before areas were stored: the box around the saved parts
                SendReply(player, "'" + b.Name + "' hat schon einen Bereich, der beim Speichern benutzt wird. Speichern: /base save. Neuen Bereich wählen: /base area " + b.Name + " new.");
                return;
            }
            s.Selecting = true;
            s.P1 = s.P2 = null;
            ShowAreaMenu(player, s);
            SendReply(player, "Bereich für '" + b.Name + "': zu Ecke 1 gehen und \"Ecke 1 = hier\" drücken (oder /base pos1), dann zu Ecke 2 (/base pos2). Ein Hammer-Schlag setzt auch eine Ecke. Dann im Menü speichern.");
        }

        // the corner is where the player stands: the menu's cursor locks the view, so aiming is not possible
        private void SetAreaPos(BasePlayer player, int which)
        {
            var s = SessionOf(player);
            if (s == null || !s.Selecting) { SendReply(player, "Erst /base area Name."); return; }
            if (which == 1) s.P1 = player.transform.position; else s.P2 = player.transform.position;
            ShowAreaMenu(player, s);
        }

        // where a save looks: the box being selected, else the base's stored box (base frame, follows the anchor)
        private class Area
        {
            public Vector3 Centre;
            public float Radius;
            public Func<Vector3, bool> Inside;
            public bool Stored;
        }

        private static Area AreaOf(Session s)
        {
            if (s.Selecting && s.P1 != null)
            {
                var box = AreaBox(s);
                return new Area { Centre = box.center, Radius = box.extents.magnitude, Inside = box.Contains };
            }
            var b = s.Base;
            if (!b.HasArea || !s.HasAnchor) return null;
            var local = new Bounds();
            local.SetMinMax(new Vector3(b.AreaX0, b.AreaY0, b.AreaZ0), new Vector3(b.AreaX1, b.AreaY1, b.AreaZ1));
            Vector3 o = s.O;
            float yaw = s.Yaw;
            return new Area { Centre = o + YawQ(yaw) * local.center, Radius = local.extents.magnitude, Inside = p => local.Contains(YawQ(-yaw) * (p - o)), Stored = true };
        }

        // the stored box: the selection (or the old box) grown to hold every saved part, in the base frame
        private static void StoreArea(Session s)
        {
            if (!s.HasAnchor) return;
            var b = s.Base;
            bool any = false;
            var box = new Bounds();
            Action<Vector3> grow = p => { if (any) box.Encapsulate(p); else { box = new Bounds(p, Vector3.zero); any = true; } };
            if (s.Selecting && s.P1 != null)
            {
                var w = AreaBox(s);
                for (int k = 0; k < 8; k++)
                    grow(LocalOf(s, new Vector3((k & 1) == 0 ? w.min.x : w.max.x, (k & 2) == 0 ? w.min.y : w.max.y, (k & 4) == 0 ? w.min.z : w.max.z)));
            }
            else if (b.HasArea)
            {
                grow(new Vector3(b.AreaX0, b.AreaY0, b.AreaZ0));
                grow(new Vector3(b.AreaX1, b.AreaY1, b.AreaZ1));
            }
            var st = Replay(b, b.Events.Count);
            var byEnt = b.Ents.ToDictionary(x => x.Id);
            foreach (var ent in b.Ents)
            {
                State x;
                if (!st.TryGetValue(ent.Id, out x) || !x.Built) continue;
                Quaternion rot;
                Vector3 p = EntWorld(Vector3.zero, 0f, ent, byEnt, out rot);
                grow(p - new Vector3(1.6f, 1f, 1.6f));
                grow(p + new Vector3(1.6f, 4f, 1.6f));
            }
            if (!any) return;
            b.HasArea = true;
            b.AreaX0 = box.min.x; b.AreaY0 = box.min.y; b.AreaZ0 = box.min.z;
            b.AreaX1 = box.max.x; b.AreaY1 = box.max.y; b.AreaZ1 = box.max.z;
        }

        private object OnHammerHit(BasePlayer player, HitInfo info)
        {
            var s = player != null ? SessionOf(player) : null;
            if (s == null || !s.Selecting || info == null) return null;
            Vector3 point = info.HitPositionWorld;
            if (s.P1 == null || s.P2 != null) { s.P1 = point; s.P2 = null; }
            else s.P2 = point;
            ShowAreaMenu(player, s);
            return null;
        }

        private static Bounds AreaBox(Session s)
        {
            Vector3 a = s.P1.Value, c = s.P2 ?? s.P1.Value;
            var box = new Bounds();
            box.SetMinMax(Vector3.Min(a, c) - new Vector3(1.6f, s.AreaDown, 1.6f), Vector3.Max(a, c) + new Vector3(1.6f, s.AreaUp, 1.6f));
            return box;
        }

        private void SelectionTick()
        {
            foreach (var pair in _sessions)
            {
                var s = pair.Value;
                if (!s.Selecting || s.P1 == null) continue;
                var player = BasePlayer.FindByID(pair.Key);
                if (player == null || !player.IsConnected) continue;
                float d = SelectionInterval + 0.1f;
                var box = AreaBox(s);
                Vector3 min = box.min, max = box.max;
                var c = new Vector3[8];
                for (int k = 0; k < 8; k++) c[k] = new Vector3((k & 1) == 0 ? min.x : max.x, (k & 2) == 0 ? min.y : max.y, (k & 4) == 0 ? min.z : max.z);
                for (int k = 0; k < 8; k++)
                    for (int bit = 1; bit < 8; bit <<= 1)
                        if ((k & bit) == 0)
                        {
                            Line(player, d, Cyan, c[k], c[k | bit]);
                            Line(player, d, Cyan, c[k] + Vector3.up * 0.04f, c[k | bit] + Vector3.up * 0.04f);
                        }
                Sphere(player, d, Green, s.P1.Value, 0.4f);
                if (s.P2 != null) Sphere(player, d, Yellow, s.P2.Value, 0.4f);
                // text keeps its colour at any distance: corner labels and the box's top corners stay visible far away
                player.SendConsoleCommand("ddraw.text", d, Green, s.P1.Value + Vector3.up * 0.8f, "<size=14><b>Ecke 1</b></size>");
                if (s.P2 != null) player.SendConsoleCommand("ddraw.text", d, Yellow, s.P2.Value + Vector3.up * 0.8f, "<size=14><b>Ecke 2</b></size>");
                for (int k = 2; k < 8; k++)
                    if ((k & 2) != 0) player.SendConsoleCommand("ddraw.text", d, Cyan, c[k], "<size=20><b>+</b></size>");
                player.SendConsoleCommand("ddraw.text", d, Cyan, box.center + Vector3.up * (box.extents.y + 0.5f), "<size=16>" + s.Base.Name + " · Phase " + (s.Base.Phases.Count + 1) + "</size>");
            }
        }

        private void ShowAreaMenu(BasePlayer player, Session s)
        {
            CuiHelper.DestroyUi(player, AreaUi);
            if (!s.Selecting) return;
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0.07 0.08 0.1 0.94" }, RectTransform = { AnchorMin = "0.78 0.3", AnchorMax = "0.98 0.66" } }, "Overlay", AreaUi);   // no cursor: look and hammer freely, Tab for the buttons
            UiText(ui, AreaUi, "<b>Bereich: " + s.Base.Name + "</b>  (Phase " + (s.Base.Phases.Count + 1) + ")", 14, 0.04f, 0.88f, 0.96f, 0.98f);
            UiText(ui, AreaUi, "Ecke 1 " + (s.P1 != null ? "<color=#40ff40>gesetzt</color>" : "fehlt") + "   Ecke 2 " + (s.P2 != null ? "<color=#ffee20>gesetzt</color>" : "fehlt") +
                "\nHinlaufen und drücken = Ecke dort, wo du stehst\n<color=#ffd966>Tab = Maus für die Knöpfe</color>", 11, 0.04f, 0.74f, 0.96f, 0.88f);
            UiButton(ui, AreaUi, "Ecke 1 = hier", "base.ui area pos1", Grey, 0.04f, 0.63f, 0.49f, 0.72f);
            UiButton(ui, AreaUi, "Ecke 2 = hier", "base.ui area pos2", Grey, 0.51f, 0.63f, 0.96f, 0.72f);
            UiText(ui, AreaUi, "oben +" + s.AreaUp.ToString("0.0") + " m", 11, 0.04f, 0.52f, 0.4f, 0.61f);
            UiButton(ui, AreaUi, "+", "base.ui area up 1.5", Grey, 0.42f, 0.52f, 0.68f, 0.61f);
            UiButton(ui, AreaUi, "-", "base.ui area up -1.5", Grey, 0.7f, 0.52f, 0.96f, 0.61f);
            UiText(ui, AreaUi, "unten -" + s.AreaDown.ToString("0.0") + " m", 11, 0.04f, 0.41f, 0.4f, 0.5f);
            UiButton(ui, AreaUi, "+", "base.ui area down 1.5", Grey, 0.42f, 0.41f, 0.68f, 0.5f);
            UiButton(ui, AreaUi, "-", "base.ui area down -1.5", Grey, 0.7f, 0.41f, 0.96f, 0.5f);
            UiButton(ui, AreaUi, "Nur Bereich festlegen", "base.ui area keep", "0.2 0.45 0.6 1", 0.04f, 0.27f, 0.49f, 0.37f);
            UiButton(ui, AreaUi, "Als Phase " + (s.Base.Phases.Count + 1) + " speichern", "base.ui area save", "0.25 0.55 0.2 1", 0.51f, 0.27f, 0.96f, 0.37f, 10);
            UiButton(ui, AreaUi, "Als Finish speichern", "base.ui area finish", "0.2 0.45 0.6 1", 0.04f, 0.15f, 0.96f, 0.25f);
            UiButton(ui, AreaUi, "Abbrechen", "base.ui area cancel", "0.5 0.2 0.2 1", 0.04f, 0.03f, 0.96f, 0.13f);
            CuiHelper.AddUi(player, ui);
        }

        private void AreaAction(BasePlayer player, string action, float value)
        {
            var s = SessionOf(player);
            if (s == null || !s.Selecting) { CuiHelper.DestroyUi(player, AreaUi); return; }
            switch (action)
            {
                case "pos1": SetAreaPos(player, 1); return;
                case "pos2": SetAreaPos(player, 2); return;
                case "up": s.AreaUp = Mathf.Clamp(s.AreaUp + value, 0.5f, 60f); break;
                case "down": s.AreaDown = Mathf.Clamp(s.AreaDown + value, 0f, 30f); break;
                case "save":
                case "finish":
                    if (s.P1 == null) { SendReply(player, "Erst Ecke 1 setzen."); return; }
                    SavePhase(player, s, null, action == "finish");
                    return;
                case "keep":
                    // only the area: stored in the base frame when the base has its anchor, else kept for the next save
                    if (s.P1 == null) { SendReply(player, "Erst Ecke 1 setzen."); return; }
                    CuiHelper.DestroyUi(player, AreaUi);
                    if (s.HasAnchor)
                    {
                        StoreArea(s);
                        s.Selecting = false;
                        SaveData();
                        SendReply(player, "Bereich von '" + s.Base.Name + "' festgelegt. Gespeichert wird erst mit /base save.");
                    }
                    else SendReply(player, "Bereich gemerkt, er gilt beim ersten /base save von '" + s.Base.Name + "'.");
                    return;
                case "cancel":
                    s.Selecting = false;
                    break;
            }
            ShowAreaMenu(player, s);
        }

        // ---------- save a phase ----------

        // /base save [Name] [Phase label...] [finish]
        private void SaveCommand(BasePlayer player, string[] args)
        {
            var words = new List<string>(args.Skip(1));
            bool finish = false;
            if (words.Count > 0)
            {
                string last = words[words.Count - 1].ToLowerInvariant();
                if (last == "finish" || last == "fertig" || last == "final") { finish = true; words.RemoveAt(words.Count - 1); }
            }
            var s = SessionOf(player);
            BaseSave b = null;
            if (words.Count > 0) b = FindBase(player, words[0]);
            if (b != null) words.RemoveAt(0);
            else if (s == null)
            {
                if (words.Count == 0) { SendReply(player, "Benutzung: /base save Name [Phase] [finish]  (oder erst /base start Name)"); return; }
                b = NewBase(player, words[0]);
                if (b == null) return;
                words.RemoveAt(0);
            }
            else b = s.Base;
            s = OpenSession(player, b);
            string label = words.Count > 0 ? string.Join(" ", words.ToArray()) : null;
            SavePhase(player, s, label, finish);
        }

        private static int Depth(BaseEntity e)
        {
            int d = 0;
            for (var p = e.GetParentEntity(); p != null && d < 8; p = p.GetParentEntity()) d++;
            return d;
        }

        // the live entities that make up the session's base: saved ones, everything in their buildings,
        // everything inside the area box, and their children; parents first, then bottom to top
        private List<BaseEntity> Snapshot(BasePlayer player, Session s, Area area)
        {
            var set = new HashSet<BaseEntity>();
            var buildings = new HashSet<ulong>();
            foreach (var nid in s.Map.Keys.ToList())
            {
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(nid)) as BaseEntity;
                if (!Savable(e)) continue;
                set.Add(e);
                var d = e as DecayEntity;
                if (d != null && d.buildingID != 0) buildings.Add((ulong)d.buildingID);
            }
            if (area != null)
            {
                var found = new List<BaseEntity>();
                Vis.Entities(area.Centre, area.Radius, found);
                foreach (var e in found)
                {
                    if (!Savable(e) || !area.Inside(e.transform.position)) continue;
                    set.Add(e);
                    // a stored box: the base may have grown past it, its buildings come along
                    var d = e as DecayEntity;
                    if (area.Stored && d != null && d.buildingID != 0) buildings.Add((ulong)d.buildingID);
                }
            }
            else if (buildings.Count == 0)
            {
                // nothing tracked yet: the building the player looks at
                RaycastHit hit;
                if (Physics.Raycast(player.eyes.HeadRay(), out hit, 40f, _constructionMask, QueryTriggerInteraction.Ignore))
                {
                    var aimed = hit.GetEntity() as DecayEntity;
                    if (aimed != null && aimed.buildingID != 0) buildings.Add((ulong)aimed.buildingID);
                }
            }
            foreach (ulong id in buildings)
            {
                var building = BuildingManager.server.GetBuilding((uint)id);
                if (building == null) continue;
                foreach (var e in building.buildingBlocks) if (Savable(e)) set.Add(e);
                foreach (var e in building.decayEntities) if (Savable(e)) set.Add(e);
            }
            foreach (var e in set.ToList()) AddChildren(e, set);
            return set.OrderBy(Depth).ThenBy(e => Mathf.Floor(e.transform.position.y / 1.5f))
                .ThenBy(e => e is BuildingBlock && IsFoundation((BuildingBlock)e) ? 0 : 1).ThenBy(e => e.transform.position.y).ToList();
        }

        private void AddChildren(BaseEntity e, HashSet<BaseEntity> set)
        {
            foreach (var child in e.children)
                if (Savable(child) && set.Add(child)) AddChildren(child, set);
        }

        private enum Saved { Failed, NoChanges, Done, Asked }

        // the area (selected now, or stored with the base) limits what is looked at; quiet: no reply when nothing changed
        private Saved SavePhase(BasePlayer player, Session s, string label, bool finish, bool quiet = false)
        {
            var b = s.Base;
            if (s.Ask != null) { SendReply(player, "Erst die offene Frage beantworten: /base yes oder /base no."); return Saved.Asked; }
            if (b.Finished) { SendReply(player, "'" + b.Name + "' ist schon fertig gespeichert (finish), es kommen keine Phasen mehr dazu."); return Saved.Failed; }
            var preview = JobOf(player);
            if (preview != null && preview.Restore && preview.Base == b) { SendReply(player, "Erst die Vorschau beenden: im Bau-Menü \"Zurück: Base wie vorher\"."); return Saved.Failed; }
            var area = AreaOf(s);
            bool selection = area != null && !area.Stored;
            var world = Snapshot(player, s, area);
            if (world.Count == 0 && s.Pending.Count == 0)
            {
                SendReply(player, "Nichts gefunden. Erst /base start Name und bauen, auf die Base schauen oder /base area Name.");
                return Saved.Failed;
            }
            if (!s.HasAnchor)
            {
                var first = world.FirstOrDefault(e => e is BuildingBlock && IsFoundation((BuildingBlock)e)) ?? world[0];
                SetAnchor(s, first);
            }
            var byEnt = b.Ents.ToDictionary(x => x.Id);
            int committed = b.Events.Count;
            var startState = Replay(b, committed);
            var st = Replay(b, committed);
            var events = new List<Ev>();
            foreach (var ev in s.Pending) { events.Add(ev); Apply(st, ev); }

            var claimed = new HashSet<int>(s.Map.Values);
            var seen = new HashSet<int>();
            int matchedOld = 0;
            var fresh = new List<BaseEntity>();
            foreach (var e in world)
            {
                int id;
                bool mapped = s.Map.TryGetValue(e.net.ID.Value, out id) && byEnt.ContainsKey(id);
                if (!mapped) id = Match(s, e, st, claimed, byEnt);
                if (id < 0) { fresh.Add(e); continue; }
                if (byEnt[id].Prefab != e.PrefabName || !SamePlace(s, byEnt[id], e, byEnt, MatchDistance * 2f))
                {
                    // moved or swapped: the old part is gone, this is a new one
                    s.Map.Remove(e.net.ID.Value);
                    fresh.Add(e);
                    continue;
                }
                s.Map[e.net.ID.Value] = id;
                claimed.Add(id);
                seen.Add(id);
                State before;
                if (startState.TryGetValue(id, out before) && before.Built) matchedOld++;
                State x;
                st.TryGetValue(id, out x);
                if (x == null || !x.Built) { var ev = EventFor(id, e, 0); events.Add(ev); Apply(st, ev); continue; }
                var block = e as BuildingBlock;
                if (block != null && ((int)block.grade != x.Grade || block.skinID != x.Skin || ColourOf(block) != x.Colour))
                {
                    var ev = EventFor(id, e, 1);
                    events.Add(ev);
                    Apply(st, ev);
                }
            }

            if (startState.Any(p => p.Value.Built) && matchedOld == 0 && !selection)
            {
                SendReply(player, "'" + b.Name + "' steht hier nicht. Lade die Base (/base load " + b.Name + ") und bau dort weiter, oder wähl einen neuen Bereich (/base area " + b.Name + " new).");
                return Saved.Failed;
            }

            // untracked parts: net ids grow with spawn order, so that is the closest guess of the build order
            foreach (var e in fresh.OrderBy(e => e.net.ID.Value)) // a child always spawns after its parent
            {
                var ent = MakeEnt(s, e);
                byEnt[ent.Id] = ent;
                seen.Add(ent.Id);
                var ev = EventFor(ent.Id, e, 0);
                events.Add(ev);
                Apply(st, ev);
            }

            // parts that are no longer there (only inside the box when an area is used)
            foreach (var pair in st.ToList())
            {
                if (!pair.Value.Built || seen.Contains(pair.Key)) continue;
                Ent ent;
                if (!byEnt.TryGetValue(pair.Key, out ent)) continue;
                Quaternion rot;
                if (area != null && !area.Inside(EntWorld(s.O, s.Yaw, ent, byEnt, out rot))) continue;
                var ev = new Ev { E = pair.Key, T = 2, G = -1 };
                events.Add(ev);
                Apply(st, ev);
            }

            // built and removed again within this phase: dropped, unless it was a helper that later parts needed
            // (build-out for an external, gap tricks); those keep their place in the order, removal included
            var temp = new HashSet<int>(events.Select(ev => ev.E).Where(id =>
            {
                State before, after;
                return !(startState.TryGetValue(id, out before) && before.Built) && !(st.TryGetValue(id, out after) && after.Built);
            }));
            if (temp.Count > 0)
            {
                var pos = new Dictionary<int, double[]>();
                foreach (var ev in events)
                {
                    Ent ent;
                    if (pos.ContainsKey(ev.E) || !byEnt.TryGetValue(ev.E, out ent)) continue;
                    Quaternion r;
                    var at = EntWorld(Vector3.zero, 0f, ent, byEnt, out r);
                    pos[ev.E] = new double[] { at.x, at.y, at.z };
                }
                var helpers = Timeline.NeededHelpers(events.Select(ev => ev.E).ToList(), events.Select(ev => ev.T).ToList(), pos, temp, HelperReach);
                events.RemoveAll(ev => temp.Contains(ev.E) && !helpers.Contains(ev.E));
            }

            if (events.Count == 0 && !finish)
            {
                if (!quiet) SendReply(player, "Keine Änderungen seit der letzten Phase (Phase " + (b.Phases.Count + 1) + " läuft noch).");
                return Saved.NoChanges;
            }
            if (string.IsNullOrEmpty(label)) label = finish ? "Final" : "Phase " + (b.Phases.Count + 1);

            // removals of parts that earlier phases built: ask whether to rewrite those phases
            var earlier = new HashSet<int>(events.Where(ev => ev.T == 2).Select(ev => ev.E)
                .Where(id => { State x; return startState.TryGetValue(id, out x) && x.Built; }));
            if (earlier.Count > 0)
            {
                var ask = new Ask { Events = events, Label = label, Finish = finish, Earlier = earlier, World = world };
                s.Ask = ask;
                ulong uid = player.userID;
                ask.Timeout = timer.Once(AskTimeout, () =>
                {
                    if (s.Ask != ask) return;
                    var p = BasePlayer.FindByID(uid);
                    if (p != null) Answer(p, false);
                    else s.Ask = null;
                });
                ShowAsk(player, earlier.Count);
                SendReply(player, "<color=#ff4030>Warnung:</color> " + earlier.Count + " Teile aus früheren Phasen wurden abgerissen. Frühere Phasen jetzt überschreiben? /base yes oder /base no (Standard nein, nach " + AskTimeout + " s).");
                return Saved.Asked;
            }
            Commit(player, s, events, label, finish, null, world);
            return Saved.Done;
        }

        private int Match(Session s, BaseEntity e, Dictionary<int, State> st, HashSet<int> claimed, Dictionary<int, Ent> byEnt)
        {
            if (!s.HasAnchor) return -1;
            foreach (var ent in s.Base.Ents)
            {
                if (claimed.Contains(ent.Id) || ent.Prefab != e.PrefabName) continue;
                State x;
                if (!st.TryGetValue(ent.Id, out x) || !x.Built) continue;
                if (SamePlace(s, ent, e, byEnt, MatchDistance)) return ent.Id;
            }
            return -1;
        }

        // children (locks, ...) are compared to their parent: bone offsets make world positions unreliable
        private static bool SamePlace(Session s, Ent ent, BaseEntity e, Dictionary<int, Ent> byEnt, float limit)
        {
            if (ent.Parent >= 0)
            {
                var parent = e.GetParentEntity();
                int pid;
                return parent != null && parent.net != null && s.Map.TryGetValue(parent.net.ID.Value, out pid) && pid == ent.Parent &&
                    Vector3.Distance(e.transform.localPosition, new Vector3(ent.X, ent.Y, ent.Z)) < limit;
            }
            Quaternion rot;
            return Vector3.Distance(EntWorld(s.O, s.Yaw, ent, byEnt, out rot), e.transform.position) < limit;
        }

        private void ShowAsk(BasePlayer player, int count)
        {
            CuiHelper.DestroyUi(player, AskUi);
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0.25 0.05 0.04 0.96" }, RectTransform = { AnchorMin = "0.35 0.42", AnchorMax = "0.65 0.6" }, CursorEnabled = true }, "Overlay", AskUi);
            UiText(ui, AskUi, "<b>Warnung</b>\nÄnderungen an früheren Phasen erkannt (" + count + " Teile abgerissen).\nFrühere Phasen jetzt überschreiben?", 13, 0.04f, 0.38f, 0.96f, 0.96f, TextAnchor.MiddleCenter);
            UiButton(ui, AskUi, "Ja, überschreiben", "base.ui ask yes", "0.55 0.2 0.15 1", 0.04f, 0.06f, 0.48f, 0.32f);
            UiButton(ui, AskUi, "Nein (Standard)", "base.ui ask no", "0.25 0.55 0.2 1", 0.52f, 0.06f, 0.96f, 0.32f);
            CuiHelper.AddUi(player, ui);
        }

        // yes: the removed parts vanish from the earlier phases too; no: they stay there and this phase removes them
        private void Answer(BasePlayer player, bool yes)
        {
            CuiHelper.DestroyUi(player, AskUi);
            var s = SessionOf(player);
            if (s == null || s.Ask == null) { SendReply(player, "Keine offene Frage."); return; }
            var ask = s.Ask;
            s.Ask = null;
            ask.Timeout?.Destroy();
            Commit(player, s, ask.Events, ask.Label, ask.Finish, yes ? ask.Earlier : null, ask.World);
        }

        private void Commit(BasePlayer player, Session s, List<Ev> events, string label, bool finish, HashSet<int> purge, List<BaseEntity> world)
        {
            var b = s.Base;
            if (purge != null && purge.Count > 0)
            {
                var prefix = new int[b.Events.Count + 1];
                var keep = new List<Ev>();
                for (int i = 0; i < b.Events.Count; i++)
                {
                    prefix[i] = keep.Count;
                    if (!purge.Contains(b.Events[i].E)) keep.Add(b.Events[i]);
                }
                prefix[b.Events.Count] = keep.Count;
                foreach (var p in b.Phases)
                {
                    p.End = prefix[Mathf.Clamp(p.End, 0, b.Events.Count)];
                    p.Wires.RemoveAll(w => purge.Contains(w.From) || purge.Contains(w.To));
                }
                b.Events = keep;
                events = events.Where(ev => !purge.Contains(ev.E)).ToList();
                b.Ents.RemoveAll(e => purge.Contains(e.Id));
                foreach (var key in s.Map.Where(pair => purge.Contains(pair.Value)).Select(pair => pair.Key).ToList()) s.Map.Remove(key);
            }
            int added = events.Count(ev => ev.T == 0), graded = events.Count(ev => ev.T == 1), removed = events.Count(ev => ev.T == 2);
            b.Events.AddRange(events);
            var used = new HashSet<int>(b.Events.Select(ev => ev.E));
            b.Ents.RemoveAll(e => !used.Contains(e.Id));
            var phase = new Phase { Name = label, End = b.Events.Count, Saved = DateTime.Now.ToString("yyyy-MM-dd HH:mm") };
            b.Phases.Add(phase);
            FillStats(b, phase, world);
            CaptureWires(s, phase, world);
            if (finish) { b.Finished = true; s.Tracking = false; }
            s.Pending.Clear();
            if (s.Selecting && s.P1 != null || b.HasArea) StoreArea(s);
            s.Selecting = false;
            CuiHelper.DestroyUi(player, AreaUi);
            StoreAnchor(s);
            InvalidateCaches(b);
            SaveData();
            string next = finish ? "Base fertig, Mitschreiben beendet."
                : s.Tracking ? "Jetzt läuft Phase " + (b.Phases.Count + 1) + " (wird mitgeschrieben)."
                : "Nächste Phase: " + (b.Phases.Count + 1) + ". Weiterbauen, dann /base save.";
            SendReply(player, "<color=#40ff40>" + b.Name + ": '" + label + "' gespeichert</color> (Phase " + b.Phases.Count + (finish ? ", fertig" : "") + "): " +
                added + " neu, " + graded + " Upgrades, " + removed + " abgerissen" + (purge != null ? ", frühere Phasen überschrieben" : "") +
                ". Stand: " + phase.Blocks + " Bauteile, " + phase.Deployables + " Deployables, " + phase.Tcs + " TCs.\n" + next + (finish ? "" : "\n" + PhaseHelp));
        }

        private void FillStats(BaseSave b, Phase p, List<BaseEntity> world)
        {
            var st = Replay(b, p.End);
            var byEnt = b.Ents.ToDictionary(x => x.Id);
            foreach (var pair in st)
            {
                Ent ent;
                if (!pair.Value.Built || !byEnt.TryGetValue(pair.Key, out ent)) continue;
                uint pid = StringPool.Get(ent.Prefab);
                // deployables have a Construction too; building parts live under "building core"
                var con = ent.Prefab.Contains("/building core/") ? PrefabAttribute.server.Find<Construction>(pid) : null;
                if (con != null)
                {
                    p.Blocks++;
                    var twig = con.GetGrade(BuildingGrade.Enum.Twigs, 0);
                    if (twig != null) AddCost(p.Cost, twig.CostToBuild());
                    if (pair.Value.Grade > 0)
                    {
                        var grade = con.GetGrade((BuildingGrade.Enum)pair.Value.Grade, pair.Value.Skin);
                        if (grade != null) AddCost(p.Cost, grade.CostToBuild());
                    }
                    continue;
                }
                if (ent.Prefab.Contains("cupboard.tool")) p.Tcs++;
                ItemDefinition def;
                if (!_deployItem.TryGetValue(pid, out def)) continue;
                p.Deployables++;
                var bp = ItemManager.FindBlueprint(def);
                if (bp != null) AddCost(p.Cost, bp.ingredients);
            }
            if (world == null) return;
            foreach (var e in world)
            {
                var tc = e as BuildingPrivlidge;
                if (tc == null || tc.IsDestroyed) continue;
                var list = new List<ItemAmount>();
                tc.CalculateUpkeepCostAmounts(list);
                var building = tc.GetBuilding();
                if (list.Count == 0 && building != null)
                {
                    // the server's cached upkeep is still empty right after building: add it up per part
                    float parts = tc.CalculateUpkeepCostFraction(false), doors = tc.CalculateUpkeepCostFraction(true);
                    foreach (var d in building.decayEntities) d.CalculateUpkeepCostAmounts(list, tc.GetEntityUpkeepMultiplier(d, parts, doors));
                }
                AddCost(p.Upkeep, list);
            }
        }

        private static void AddCost(Dictionary<string, int> into, IEnumerable<ItemAmount> list)
        {
            if (list == null) return;
            foreach (var a in list)
            {
                if (a == null || a.itemDef == null) continue;
                int had;
                into.TryGetValue(a.itemDef.shortname, out had);
                into[a.itemDef.shortname] = had + Mathf.RoundToInt(a.amount);
            }
        }

        // the wires between saved parts as they are now; the build replays them at the end of the phase
        private void CaptureWires(Session s, Phase p, List<BaseEntity> world)
        {
            if (world == null) return;
            foreach (var e in world)
            {
                var io = e as IOEntity;
                int from;
                if (io == null || io.outputs == null || !s.Map.TryGetValue(io.net.ID.Value, out from)) continue;
                for (int i = 0; i < io.outputs.Length; i++)
                {
                    var slot = io.outputs[i];
                    var target = slot.connectedTo.Get(true);
                    int to;
                    if (target == null || target.net == null || !s.Map.TryGetValue(target.net.ID.Value, out to)) continue;
                    var w = new Wire { From = from, Out = i, To = to, In = slot.connectedToSlot, Colour = (int)slot.wireColour };
                    if (slot.linePoints != null)
                        foreach (var pt in slot.linePoints) { w.Points.Add(pt.x); w.Points.Add(pt.y); w.Points.Add(pt.z); }
                    p.Wires.Add(w);
                }
            }
        }

        // ---------- small UI helpers ----------

        private static void UiText(CuiElementContainer ui, string parent, string text, int size, float x0, float y0, float x1, float y1, TextAnchor align = TextAnchor.MiddleLeft)
        {
            ui.Add(new CuiLabel
            {
                Text = { Text = text, FontSize = size, Align = align, Color = "0.92 0.92 0.92 1" },
                RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) }
            }, parent);
        }

        private static void UiButton(CuiElementContainer ui, string parent, string text, string command, string colour, float x0, float y0, float x1, float y1, int size = 12)
        {
            ui.Add(new CuiButton
            {
                Button = { Command = command, Color = colour },
                Text = { Text = text, FontSize = size, Align = TextAnchor.MiddleCenter, Color = "0.95 0.95 0.95 1" },
                RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) }
            }, parent);
        }

        // ---------- load: the tool with preview ----------

        private void Load(BasePlayer player, string name, string phaseText, string modeText)
        {
            if (string.IsNullOrEmpty(name)) { ListBases(player); return; }
            var b = FindBase(player, name);
            if (b == null) { SendReply(player, "Keine Base '" + name + "'. /base list"); return; }
            if (b.Phases.Count == 0) { SendReply(player, "'" + b.Name + "' hat noch keine gespeicherte Phase."); return; }
            int phase = 1;
            if (phaseText != null)
            {
                string p = phaseText.ToLowerInvariant();
                if (p == "final" || p == "finish" || p == "last" || p == "fertig") phase = b.Phases.Count;
                else if (!int.TryParse(phaseText, out phase) || phase < 1 || phase > b.Phases.Count)
                {
                    SendReply(player, "Phase 1-" + b.Phases.Count + " oder final.");
                    return;
                }
            }
            int mode = DefaultMode;
            if (modeText != null && (!int.TryParse(modeText, out mode) || mode < 1 || mode > 3))
            {
                SendReply(player, "Modus 1, 2 oder 3 (1 = ignoriert Terrain, 2 = passt Höhe an, 3 = nur eben).");
                return;
            }
            // at the base (the one being recorded, or any built copy near the player): swap the phase in place;
            // away from it: the placement tool
            var s = SessionOf(player);
            if (s != null && s.Base == b && s.HasAnchor && Standing(s) && Dist2D(player.transform.position, s.O) <= CopyRange) { PreviewInPlace(player, s, phase); return; }
            var copy = FindCopy(player, b);
            if (copy != null)
            {
                s = OpenSession(player, b);
                s.O = copy.O; s.Yaw = copy.Yaw; s.HasAnchor = true;
                s.Map.Clear(); foreach (var pair in copy.Map) s.Map[pair.Key] = pair.Value;
                s.Groups.Clear(); foreach (var pair in copy.Groups) s.Groups[pair.Key] = pair.Value;
                s.Pending.Clear();
                s.Tracking = false;
                PreviewInPlace(player, s, phase);
                return;
            }
            if (FootprintOf(player, b, phase) == null) { SendReply(player, "Phase " + phase + " von '" + b.Name + "' hat keine Foundation."); return; }
            var item = ItemManager.CreateByName(ToolItem, 1);
            if (item == null) { SendReply(player, "Werkzeug-Item '" + ToolItem + "' fehlt im Spiel."); return; }
            item.name = ToolPrefix + b.Name + PhaseTag + phase + ModeTag + mode;
            item.MarkDirty();
            player.GiveItem(item);
            Unlock(PreviewOf(player));                // an old locked hologram would hide the new footprint
            CuiHelper.DestroyUi(player, MainUi);
            SendReply(player, "Werkzeug '" + b.Name + "' Phase " + phase + " in deinem Inventar. In der Hand: Vorschau, Linksklick = bauen, Mausrad-Klick = Menü.");
        }

        // the tool's name: "Base: Name | Phase 2 | Modus 3"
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
            int phase = 1;
            tag = rest.LastIndexOf(PhaseTag);
            if (tag >= 0)
            {
                int.TryParse(rest.Substring(tag + PhaseTag.Length), out phase);
                rest = rest.Substring(0, tag);
            }
            var b = FindBase(player, rest);
            if (b == null || b.Phases.Count == 0) return null;
            var fp = FootprintOf(player, b, Mathf.Clamp(phase, 1, b.Phases.Count));
            return fp;
        }

        // the foundations standing at the end of a phase, centred, as the preview's footprint
        private Footprint FootprintOf(BasePlayer player, BaseSave b, int phase)
        {
            string key = player.userID + "|" + b.Name + "|" + phase;
            Footprint fp;
            if (_footCache.TryGetValue(key, out fp)) return fp;
            var st = Replay(b, b.Phases[phase - 1].End);
            var found = new List<Ent>();
            bool other = false;
            foreach (var e in b.Ents)
            {
                State x;
                if (!st.TryGetValue(e.Id, out x) || !x.Built) continue;
                if (e.Parent < 0 && e.Corners != null && e.Corners.Count >= 6) found.Add(e);
                else if (!e.Prefab.Contains("cupboard.tool")) other = true;
            }
            if (found.Count == 0) return null;
            // a foundation carries something when a part stands on it: walls on its edges, floors, deployables
            var standing = new List<Ent>();
            foreach (var e in b.Ents)
            {
                State x;
                if (e.Parent < 0 && !found.Contains(e) && st.TryGetValue(e.Id, out x) && x.Built) standing.Add(e);
            }
            float cx = found.Average(e => e.X), cz = found.Average(e => e.Z), minY = found.Min(e => e.Y);
            fp = new Footprint { Name = b.Name + PhaseTag + phase, Base = b, Phase = phase, Rigid = other };
            foreach (var e in found)
                fp.Foundations.Add(new Piece
                {
                    Prefab = e.Prefab, X = e.X - cx, Y = e.Y - minY, Z = e.Z - cz, Yaw = e.RY, Grade = st[e.Id].Grade, Skin = st[e.Id].Skin,
                    Top = e.Top, Corners = e.Corners, Group = e.Group, Ent = e.Id,
                    Sink = !standing.Any(o => new Vector2(o.X - e.X, o.Z - e.Z).magnitude <= 1.8f && o.Y >= e.Y + e.Top - 0.5f && o.Y <= e.Y + e.Top + 3.5f)
                });
            _footCache[key] = fp;
            return fp;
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
            Unlock(state);
            state.SnapMenuOpen = state.MenuOpen = false;
            CuiHelper.DestroyUi(player, MenuUi);
            if (state.Clear) ClearObstacles(player, plan);
            StartJob(player, fp, plan);
        }

        // ---------- the animated build ----------

        private const string BuildUi = "base.build";

        private class Job
        {
            public BasePlayer Player;
            public BaseSave Base;
            public Session S;
            public Vector3 O;
            public float Yaw;
            public Dictionary<int, Ent> ByEnt;
            public List<KeyValuePair<Vector3, Vector3>> Feet = new List<KeyValuePair<Vector3, Vector3>>(); // foundation (base frame) -> shift from the plan
            public Dictionary<int, Vector3> Shift = new Dictionary<int, Vector3>();
            public int[] Order;                       // event indexes in build order
            public int[] EventPhase;                  // phase of each event
            public int Cursor, Target, PhaseIndex, Wired;
            public float Speed = DefaultSpeed, Budget, NextUi;
            public bool Fake, Paused, Closed;
            public bool Restore, WasTracking;         // preview on the standing base: "zurück" rebuilds its saved state
            public Dictionary<int, BaseEntity> Live = new Dictionary<int, BaseEntity>();
            public Dictionary<int, DecayEntity> Roots = new Dictionary<int, DecayEntity>();
            public Dictionary<int, float> Fresh = new Dictionary<int, float>();
            public Dictionary<int, int> PhaseOf = new Dictionary<int, int>();
            public Dictionary<int, int> UpPhase = new Dictionary<int, int>();   // part -> phase of its last upgrade
            public HashSet<int> UpFailed = new HashSet<int>();                  // that upgrade goes down a grade (cannot be done in Rust)
            public Dictionary<int, State> St = new Dictionary<int, State>();
            public bool XRay = true;                  // Roof X-Ray: roofs and the top floors are left out while on
            public HashSet<int> Hidden = new HashSet<int>(); // parts left out or removed by X-Ray (they belong to the build)
            public HashSet<int> XRaySet;              // roofs and top floors of the state at XRayTarget
            public int XRayTarget = -1;
            public float NextXRay;
        }

        private const float XRayInterval = 0.5f;

        // roofs and the floors on the highest floor level of the build as it stands at the end of the shown phase
        private static HashSet<int> XRayParts(Job job)
        {
            if (job.XRaySet != null && job.XRayTarget == job.Target) return job.XRaySet;
            var st = Replay(job.Base, job.Target);
            var cand = new List<Ent>();
            float top = float.MinValue;
            foreach (var ent in job.ByEnt.Values)
            {
                State x;
                if (ent.Parent >= 0 || !ent.Prefab.Contains("/building core/") || !st.TryGetValue(ent.Id, out x) || !x.Built) continue;
                string name = System.IO.Path.GetFileNameWithoutExtension(ent.Prefab);
                if (name.StartsWith("floor")) { top = Mathf.Max(top, ent.Y); cand.Add(ent); }
                else if (name.StartsWith("roof")) cand.Add(ent);
            }
            job.XRaySet = new HashSet<int>(cand.Where(e => !System.IO.Path.GetFileNameWithoutExtension(e.Prefab).StartsWith("floor") || e.Y >= top - 0.5f).Select(e => e.Id));
            job.XRayTarget = job.Target;
            return job.XRaySet;
        }

        // Roof X-Ray: while on, roofs and the top floors of the build really are not there (removed on the server,
        // the animation leaves them out), so you can watch the inside being built. Off, closed, restored,
        // disconnected or unloaded: every left-out part is placed again, lowest first, with its recorded grade.
        private void XRay(Job job)
        {
            var player = job.Player;
            bool on = job.XRay && !job.Closed && player != null && player.IsConnected;
            var want = on ? XRayParts(job) : new HashSet<int>();
            _quiet = true;
            try
            {
                foreach (int id in want)
                {
                    BaseEntity live;
                    if (!job.Live.TryGetValue(id, out live)) continue;
                    if (live != null && !live.IsDestroyed)
                    {
                        if (live.net != null) job.S.Map.Remove(live.net.ID.Value);
                        live.Kill();
                    }
                    job.Live.Remove(id);
                    job.Hidden.Add(id);
                }
                var back = job.Hidden.Where(id => !want.Contains(id)).ToList();
                if (back.Count == 0) return;
                foreach (int id in back) job.Hidden.Remove(id);
                // every recorded part that is missing comes back, not only the left-out ones: things standing on a
                // removed floor (boxes, turrets) fell with it. Parents first, lowest first.
                var place = job.ByEnt.Values.Where(e => !job.Hidden.Contains(e.Id)).OrderBy(e => e.Parent >= 0 ? 1 : 0).ThenBy(e => e.Y).ToList();
                foreach (var ent in place)
                {
                    State x;
                    BaseEntity live;
                    if (!job.St.TryGetValue(ent.Id, out x) || !x.Built) continue;
                    if (job.Live.TryGetValue(ent.Id, out live) && live != null && !live.IsDestroyed) continue;
                    Spawn(job, ent, null);
                }
            }
            catch (Exception e) { PrintWarning("Roof X-Ray failed: " + e.Message); }
            finally { _quiet = false; }
        }

        private void StartJob(BasePlayer player, Footprint fp, Plan plan)
        {
            var b = fp.Base;
            var byEnt = b.Ents.ToDictionary(x => x.Id);
            // base frame from the first foundation: its plan rotation is the view yaw plus its own yaw
            var p0 = fp.Foundations[0];
            Ent e0 = byEnt[p0.Ent];
            float yaw = plan.Rotations[0].eulerAngles.y - p0.Yaw;
            Vector3 o = plan.Positions[0] - YawQ(yaw) * new Vector3(e0.X, e0.Y, e0.Z);
            var job = BeginJob(player, b, o, yaw, fp.Phase - 1);
            SpawnSupports(player, fp, plan);
            for (int i = 0; i < fp.Foundations.Count; i++)
            {
                Ent e = byEnt[fp.Foundations[i].Ent];
                Quaternion r;
                Vector3 shift = plan.Positions[i] - EntWorld(o, yaw, e, byEnt, out r);
                job.Feet.Add(new KeyValuePair<Vector3, Vector3>(new Vector3(e.X, e.Y, e.Z), shift));
                if (plan.Sandwich != null && plan.Sandwich[i]) shift += Vector3.down * HalfWall;
                job.Shift[e.Id] = shift;
            }
            RunJob(player, job);
        }

        private const float HalfWall = 1.5f;

        // a foundation's corners in the world, in order around it
        private static List<Vector3> WorldCorners(Piece p, Vector3 pivot, Quaternion q)
        {
            var list = new List<Vector3>();
            for (int c = 0; c + 1 < p.Corners.Count; c += 2) list.Add(pivot + q * new Vector3(p.Corners[c], 0f, p.Corners[c + 1]));
            if (list.Count == 0) return list;
            Vector3 mid = Vector3.zero;
            foreach (var v in list) mid += v;
            mid /= list.Count;
            list.Sort((a, b) => Mathf.Atan2(a.z - mid.z, a.x - mid.x).CompareTo(Mathf.Atan2(b.z - mid.z, b.x - mid.x)));
            return list;
        }

        // Sandwich instead of a stack where it is enough: the foundation goes one half wall lower (onto the
        // ground), half walls stand on its edges and a floor on them carries the base at its level. Only where
        // every edge can take a half wall: an edge shared with a neighbour that stays at base level (its body is
        // in the way) or with terrain above the half wall's foot rules it out. Stacked foundations are never a
        // sandwich. A sandwich counts as underground (Unterbau) in the buried share.
        private void PickSandwiches(Footprint fp, Plan plan, bool allowed)
        {
            int count = fp.Foundations.Count;
            plan.Sandwich = new bool[count];
            if (!allowed) return;
            var corners = new List<Vector3>[count];
            for (int i = 0; i < count; i++)
            {
                corners[i] = WorldCorners(fp.Foundations[i], plan.Positions[i], plan.Rotations[i]);
                if (plan.Bad[i] || plan.Supports[i] == 0 || corners[i].Count < 3) continue;
                float lowTop = plan.Positions[i].y + fp.Foundations[i].Top - HalfWall;
                var ground = new List<float>();
                foreach (var c in corners[i]) ground.Add(GroundAt(c));
                ground.Add(GroundAt(plan.Positions[i]));
                plan.Sandwich[i] = FootLevels.FloatExcess(ground.ToArray(), lowTop) <= 0f && FootLevels.Buried(ground.ToArray(), lowTop) < 0.999f; // on the ground, not in it
            }
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int i = 0; i < count; i++)
                {
                    if (!plan.Sandwich[i]) continue;
                    float foot = plan.Positions[i].y + fp.Foundations[i].Top - HalfWall;
                    var cs = corners[i];
                    for (int e = 0; e < cs.Count && plan.Sandwich[i]; e++)
                    {
                        Vector3 a = cs[e], b = cs[(e + 1) % cs.Count];
                        int neighbour = -1;
                        for (int j = 0; j < count && neighbour < 0; j++)
                        {
                            if (j == i) continue;
                            bool hasA = false, hasB = false;
                            foreach (var c in corners[j]) { if (Dist2D(c, a) < 0.3f) hasA = true; if (Dist2D(c, b) < 0.3f) hasB = true; }
                            if (hasA && hasB) neighbour = j;
                        }
                        bool blocked = neighbour >= 0 ? !plan.Sandwich[neighbour]
                            : Mathf.Max(GroundAt(a), GroundAt(b), GroundAt((a + b) * 0.5f)) > foot + 0.3f;
                        if (blocked) { plan.Sandwich[i] = false; changed = true; }
                    }
                }
            }
            for (int i = 0; i < count; i++)
                if (plan.Sandwich[i]) { plan.Supports[i] = 0; plan.BuriedShare += 1f / count; }
        }

        // half walls on every edge of the sandwiched foundations (one per shared edge) and a floor on top at base level
        private void SpawnSandwiches(BasePlayer player, Footprint fp, Plan plan, ref uint building)
        {
            var done = new List<Vector3>();
            for (int i = 0; i < fp.Foundations.Count; i++)
            {
                if (plan.Sandwich == null || !plan.Sandwich[i]) continue;
                var p = fp.Foundations[i];
                float top = plan.Positions[i].y + p.Top;
                var cs = WorldCorners(p, plan.Positions[i], plan.Rotations[i]);
                for (int e = 0; e < cs.Count; e++)
                {
                    Vector3 a = cs[e], b = cs[(e + 1) % cs.Count], mid = (a + b) * 0.5f;
                    if (done.Any(d => Dist2D(d, mid) < 0.3f)) continue;
                    done.Add(mid);
                    SpawnPart(player, "assets/prefabs/building core/wall.half/wall.half.prefab", new Vector3(mid.x, top - HalfWall, mid.z),
                        Quaternion.LookRotation(new Vector3(b.x - a.x, 0f, b.z - a.z)), p, ref building);
                }
                string floor = p.Prefab.Contains("triangle") ? "floor.triangle" : "floor";
                SpawnPart(player, "assets/prefabs/building core/" + floor + "/" + floor + ".prefab", new Vector3(plan.Positions[i].x, top, plan.Positions[i].z), plan.Rotations[i], p, ref building);
            }
        }

        private void SpawnPart(BasePlayer player, string prefab, Vector3 pos, Quaternion rot, Piece like, ref uint building)
        {
            var block = GameManager.server.CreateEntity(prefab, pos, rot) as BuildingBlock;
            if (block == null) return;
            block.OwnerID = player.userID;
            block.grounded = true;
            block.Spawn();
            if (building == 0) building = BuildingManager.server.NewBuildingID();
            block.AttachToBuilding(building);
            ChangeGrade(block, (BuildingGrade.Enum)Mathf.Clamp(like.Grade, 0, 4), like.Skin, null);
            block.SetHealthToMax();
        }

        // stacked foundations under the ones that stand high above low ground; not part of the saved base
        private void SpawnSupports(BasePlayer player, Footprint fp, Plan plan)
        {
            if (plan.Supports == null) return;
            uint building = 0;
            _quiet = true;
            try
            {
                for (int i = 0; i < fp.Foundations.Count; i++)
                    for (int k = 1; k <= plan.Supports[i]; k++)
                    {
                        var p = fp.Foundations[i];
                        var block = GameManager.server.CreateEntity(p.Prefab, plan.Positions[i] - Vector3.up * (k * FootLevels.SupportStep), plan.Rotations[i]) as BuildingBlock;
                        if (block == null) continue;
                        block.OwnerID = player.userID;
                        block.grounded = true;
                        block.Spawn();
                        if (building == 0) building = BuildingManager.server.NewBuildingID();
                        block.AttachToBuilding(building);
                        ChangeGrade(block, (BuildingGrade.Enum)Mathf.Clamp(p.Grade, 0, 4), p.Skin, null);
                        block.SetHealthToMax();
                    }
                SpawnSandwiches(player, fp, plan, ref building);
            }
            catch (Exception e) { PrintWarning("Unterbau failed: " + e.Message); }
            finally { _quiet = false; }
        }

        // a build of base b standing at o with yaw; the session follows it (anchor, net ids)
        private Job BeginJob(BasePlayer player, BaseSave b, Vector3 o, float yaw, int phaseIndex)
        {
            var byEnt = b.Ents.ToDictionary(x => x.Id);
            var job = new Job { Player = player, Base = b, O = o, Yaw = yaw, ByEnt = byEnt, PhaseIndex = phaseIndex };
            job.EventPhase = new int[b.Events.Count];
            for (int i = 0, k = 0; i < b.Events.Count; i++)
            {
                while (k < b.Phases.Count - 1 && i >= b.Phases[k].End) k++;
                job.EventPhase[i] = k;
            }
            job.Order = Enumerable.Range(0, b.Events.Count).ToArray();
            if (!b.Timeline)
            {
                // no tracked order (old saves): bottom to top within each phase, parents last
                for (int k = 0; k < b.Phases.Count; k++)
                {
                    int start = PhaseStart(b, k), end = b.Phases[k].End;
                    var part = job.Order.Skip(start).Take(end - start).OrderBy(i => byEnt.ContainsKey(b.Events[i].E) && byEnt[b.Events[i].E].Parent >= 0 ? 1 : 0)
                        .ThenBy(i => byEnt.ContainsKey(b.Events[i].E) ? byEnt[b.Events[i].E].Y : 0f).ToArray();
                    Array.Copy(part, 0, job.Order, start, part.Length);
                }
            }
            Job old;
            if (_jobs.TryGetValue(player.userID, out old)) { old.Closed = true; XRay(old); }
            _jobs[player.userID] = job;

            var s = OpenSession(player, b);
            s.O = o;
            s.Yaw = yaw;
            s.HasAnchor = true;
            s.Map.Clear();
            s.Groups.Clear();
            s.Pending.Clear();
            job.S = s;
            StoreAnchor(s);
            SaveData();
            return job;
        }

        // earlier phases appear at once, the loaded one is built part by part
        private void RunJob(BasePlayer player, Job job)
        {
            var b = job.Base;
            job.Target = PhaseStart(b, job.PhaseIndex);
            while (job.Cursor < job.Target) Step(job, true);
            job.Target = b.Phases[job.PhaseIndex].End;
            ShowBuildUi(player, job);
            SendReply(player, "Baue '" + b.Name + "' Phase " + (job.PhaseIndex + 1) + "/" + b.Phases.Count + " (" + b.Phases[job.PhaseIndex].Name + "), " + F(job.Speed) + " Teile/s." +
                (job.Restore ? "\nVorschau auf deiner Base: Phasen vor/zurück im Menü, \"Zurück\" stellt die Base wieder her und das Mitschreiben geht weiter." : ""));
        }

        // is the session's base standing in this world (any saved part alive)?
        private static bool Standing(Session s)
        {
            foreach (var nid in s.Map.Keys)
            {
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(nid)) as BaseEntity;
                if (e != null && !e.IsDestroyed) return true;
            }
            return false;
        }

        // load a phase on the base the player is building: save the running phase first, then replace the base
        // by the preview at the same place; "zurück" (RestoreBase) rebuilds the latest saved state
        private void PreviewInPlace(BasePlayer player, Session s, int phase)
        {
            var b = s.Base;
            var earlier = JobOf(player);
            if (earlier != null) { earlier.XRay = false; XRay(earlier); }
            if (!b.Finished && s.Tracking)
            {
                var saved = SavePhase(player, s, null, false, true);
                if (saved == Saved.Asked) { SendReply(player, "Erst die Frage beantworten, dann die Phase nochmal laden."); return; }
                if (saved == Saved.Failed) return;
            }
            var live = new Dictionary<int, BaseEntity>();
            foreach (var pair in s.Map)
            {
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(pair.Key)) as BaseEntity;
                if (e != null && !e.IsDestroyed) live[pair.Value] = e;
            }
            bool wasTracking = s.Tracking;
            s.Tracking = false;
            CuiHelper.DestroyUi(player, MainUi);
            var job = BeginJob(player, b, s.O, s.Yaw, Mathf.Clamp(phase, 1, b.Phases.Count) - 1);
            job.Restore = true;
            job.WasTracking = wasTracking;
            foreach (var pair in live) job.Live[pair.Key] = pair.Value;
            KillAll(job);
            RunJob(player, job);
        }

        private void RestoreBase(BasePlayer player, Job job)
        {
            var b = job.Base;
            job.XRay = false;                         // the restored base is complete
            job.Fake = false;                         // fake mode really changes grades: the restored base needs the real ones
            KillAll(job);
            job.PhaseIndex = b.Phases.Count - 1;
            job.Target = b.Phases[job.PhaseIndex].End;
            while (job.Cursor < job.Target) Step(job, true);
            job.Restore = false;
            job.Closed = true;
            XRay(job);
            _jobs.Remove(player.userID);
            CuiHelper.DestroyUi(player, BuildUi);
            job.S.Tracking = job.WasTracking;
            SendReply(player, "'" + b.Name + "' wiederhergestellt (Stand Phase " + b.Phases.Count + ")." +
                (b.Finished ? "" : job.S.Tracking ? " Mitschreiben läuft weiter, Phase " + (b.Phases.Count + 1) + "." : " Weiterbauen, dann /base save (Phase " + (b.Phases.Count + 1) + ")."));
        }

        // shift of a part: foundations follow their plan spot, other parts the nearest foundation (same in rigid modes)
        private static Vector3 ShiftOf(Job job, Ent ent)
        {
            Vector3 shift;
            if (job.Shift.TryGetValue(ent.Id, out shift)) return shift;
            float best = float.MaxValue;
            shift = Vector3.zero;
            foreach (var foot in job.Feet)
            {
                float dx = foot.Key.x - ent.X, dz = foot.Key.z - ent.Z;
                float d = dx * dx + dz * dz;
                if (d < best) { best = d; shift = foot.Value; }
            }
            job.Shift[ent.Id] = shift;
            return shift;
        }

        private void Step(Job job, bool instant)
        {
            var b = job.Base;
            int index = job.Order[job.Cursor++];
            var ev = b.Events[index];
            Ent ent;
            if (job.ByEnt.TryGetValue(ev.E, out ent))
            {
                State before;
                int oldGrade = job.St.TryGetValue(ev.E, out before) && before.Built ? before.Grade : int.MaxValue;
                Apply(job.St, ev);
                if (ev.T == 1 && oldGrade != int.MaxValue)
                {
                    job.UpPhase[ev.E] = job.EventPhase[index];
                    if (ev.G < oldGrade) job.UpFailed.Add(ev.E); else job.UpFailed.Remove(ev.E);
                }
                _quiet = true;
                try
                {
                    BaseEntity live;
                    job.Live.TryGetValue(ev.E, out live);
                    if (live != null && live.IsDestroyed) { job.Live.Remove(ev.E); live = null; }
                    if (ev.T == 2)
                    {
                        if (live != null)
                        {
                            if (live.net != null) job.S.Map.Remove(live.net.ID.Value);
                            live.Kill();
                        }
                        job.Live.Remove(ev.E);
                        job.Hidden.Remove(ev.E);
                    }
                    else
                    {
                        job.PhaseOf[ev.E] = job.EventPhase[index];
                        if (!instant) job.Fresh[ev.E] = Time.realtimeSinceStartup;
                        if (live == null && ev.T == 0)
                        {
                            if (job.XRay && !job.Closed && XRayParts(job).Contains(ev.E)) job.Hidden.Add(ev.E);
                            else Spawn(job, ent, ev);
                        }
                        else if (live is BuildingBlock) Paint(job, (BuildingBlock)live, ev.E);
                    }
                }
                catch (Exception e) { PrintWarning("Build step failed for " + ent.Prefab + ": " + e.Message); }
                finally { _quiet = false; }
            }
            while (job.Wired < b.Phases.Count && job.Cursor >= b.Phases[job.Wired].End)
                ApplyWires(job, b.Phases[job.Wired++]);
        }

        private void Spawn(Job job, Ent ent, Ev ev)
        {
            BaseEntity parent = null;
            if (ent.Parent >= 0 && (!job.Live.TryGetValue(ent.Parent, out parent) || parent == null || parent.IsDestroyed)) return;
            Vector3 pos;
            Quaternion rot;
            if (parent != null) { pos = new Vector3(ent.X, ent.Y, ent.Z); rot = Quaternion.Euler(ent.RX, ent.RY, ent.RZ); }
            else pos = EntWorld(job.O, job.Yaw, ent, job.ByEnt, out rot) + ShiftOf(job, ent);
            var e = GameManager.server.CreateEntity(ent.Prefab, parent != null ? Vector3.zero : pos, parent != null ? Quaternion.identity : rot, true);
            if (e == null) return;
            e.OwnerID = job.Player.userID;
            var block = e as BuildingBlock;
            if (block == null && ent.Skin != 0) e.skinID = ent.Skin;
            if (parent != null)
            {
                if (!string.IsNullOrEmpty(ent.Bone)) e.SetParent(parent, ent.Bone);
                else e.SetParent(parent);
                e.transform.localPosition = pos;
                e.transform.localRotation = rot;
            }
            // loaded parts never collapse, doors included (a door off its socket by a hair would fall)
            var stab = e as StabilityEntity;
            if (stab != null) stab.grounded = true;
            e.Spawn();
            if (parent != null && e is BaseLock) parent.SetSlot(BaseEntity.Slot.Lock, e);
            var decay = e as DecayEntity;
            if (decay != null && ent.Group >= 0)
            {
                DecayEntity root;
                if (!job.Roots.TryGetValue(ent.Group, out root) || root == null || root.IsDestroyed)
                {
                    // the root was removed (later phase, or stepped back): any live block of the group keeps the building
                    root = null;
                    foreach (var pair in job.Live)
                    {
                        var other = pair.Value as BuildingBlock;
                        Ent oe;
                        if (other != null && !other.IsDestroyed && other.buildingID != 0 && job.ByEnt.TryGetValue(pair.Key, out oe) && oe.Group == ent.Group) { root = other; break; }
                    }
                    if (root != null) job.Roots[ent.Group] = root;
                }
                if (root != null) decay.AttachToBuilding(root);
                else if (block != null)
                {
                    // a spawned block has no building yet: give the group's first block a new one
                    decay.AttachToBuilding(BuildingManager.server.NewBuildingID());
                    job.Roots[ent.Group] = decay;
                }
            }
            // doors and other deployables without a saved group join the nearest building
            if (decay != null && decay.buildingID == 0) decay.AttachToBuilding(null);
            if (decay != null && decay.buildingID != 0 && ent.Group >= 0) job.S.Groups[(ulong)decay.buildingID] = ent.Group;
            if (block != null) Paint(job, block, ent.Id);
            var crop = e as GrowableEntity;
            if (crop != null && job.Base.CropsGrown) NextTick(() => Ripen(crop));
            job.Live[ent.Id] = e;
            job.S.Map[e.net.ID.Value] = ent.Id;
        }

        // grade and look of a part: its tracked grade, or the coloured container metal in fake mode
        private void Paint(Job job, BuildingBlock block, int id)
        {
            State x;
            if (!job.St.TryGetValue(id, out x)) return;
            if (job.Fake)
            {
                uint colour = FakeColour(job, id, Time.realtimeSinceStartup);
                if (colour == ColourOld) ChangeGrade(block, BuildingGrade.Enum.Metal, 0, null);
                else if (block.grade == BuildingGrade.Enum.Metal && block.skinID == ContainerSkin) SetColour(block, colour);
                else ChangeGrade(block, BuildingGrade.Enum.Metal, ContainerSkin, (uint?)colour);
            }
            else
            {
                var grade = x.Grade < 0 ? BuildingGrade.Enum.Twigs : (BuildingGrade.Enum)x.Grade;
                ChangeGrade(block, grade, x.Skin, x.Colour > 0 ? (uint?)x.Colour : null);
            }
            block.SetHealthToMax();
            block.SendNetworkUpdate();
        }

        // green while just built, red for an upgrade of this phase that cannot be done (not a step up), blue for
        // one that can, yellow for parts built in this phase, grey (plain sheet metal) for the rest
        private static uint FakeColour(Job job, int id, float now)
        {
            float t;
            if (job.Fresh.TryGetValue(id, out t) && now - t < FreshTime) return ColourNew;
            int phase;
            if (job.UpPhase.TryGetValue(id, out phase) && phase == job.PhaseIndex) return job.UpFailed.Contains(id) ? ColourWarn : ColourUp;
            return job.PhaseOf.TryGetValue(id, out phase) && phase == job.PhaseIndex ? ColourPhase : ColourOld;
        }

        private void RepaintAll(Job job)
        {
            foreach (var pair in job.Live.ToList())
            {
                var block = pair.Value as BuildingBlock;
                if (block != null && !block.IsDestroyed) Paint(job, block, pair.Key);
            }
        }

        private void ApplyWires(Job job, Phase p)
        {
            foreach (var w in p.Wires)
            {
                BaseEntity a, c;
                if (!job.Live.TryGetValue(w.From, out a) || !job.Live.TryGetValue(w.To, out c)) continue;
                var from = a as IOEntity;
                var to = c as IOEntity;
                if (from == null || to == null || from.IsDestroyed || to.IsDestroyed || w.Out >= from.outputs.Length || w.In >= to.inputs.Length) continue;
                var output = from.outputs[w.Out];
                var input = to.inputs[w.In];
                var points = new Vector3[w.Points.Count / 3];
                for (int i = 0; i < points.Length; i++) points[i] = new Vector3(w.Points[3 * i], w.Points[3 * i + 1], w.Points[3 * i + 2]);
                output.connectedTo.Set(to);
                output.connectedToSlot = w.In;
                output.wireColour = (WireTool.WireColour)w.Colour;
                output.linePoints = points;
                output.slackLevels = new float[points.Length];
                input.connectedTo.Set(from);
                input.connectedToSlot = w.Out;
                input.wireColour = (WireTool.WireColour)w.Colour;
                from.MarkDirtyForceUpdateOutputs();
                from.SendNetworkUpdate();
                to.SendNetworkUpdate();
            }
        }

        private void JobTickAll()
        {
            if (_jobs.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            foreach (var job in _jobs.Values.ToList())
            {
                if (now >= job.NextXRay || job.Closed && job.Hidden.Count > 0) { job.NextXRay = now + XRayInterval; XRay(job); }
                if (job.Closed || job.Player == null || !job.Player.IsConnected) continue;
                if (job.Fake && job.Fresh.Count > 0)
                {
                    foreach (var pair in job.Fresh.ToList())
                    {
                        if (now - pair.Value < FreshTime) continue;
                        job.Fresh.Remove(pair.Key);
                        BaseEntity live;
                        if (job.Live.TryGetValue(pair.Key, out live) && live is BuildingBlock && !live.IsDestroyed) Paint(job, (BuildingBlock)live, pair.Key);
                    }
                }
                else if (!job.Fake) job.Fresh.Clear();
                if (job.Paused || job.Cursor >= job.Target) continue;
                job.Budget += job.Speed * JobTick;
                while (job.Budget >= 1f && job.Cursor < job.Target)
                {
                    job.Budget -= 1f;
                    Step(job, false);
                }
                if (job.Cursor >= job.Target)
                {
                    job.Budget = 0f;
                    if (job.PhaseIndex + 1 >= job.Base.Phases.Count && job.XRay) { job.XRay = false; XRay(job); } // the build is done: whole base
                    ShowBuildUi(job.Player, job);
                    SendReply(job.Player, "Phase " + (job.PhaseIndex + 1) + " fertig gebaut." + (job.PhaseIndex + 1 < job.Base.Phases.Count ? " Menü: nächste Phase." : " Das war die letzte Phase."));
                }
                else if (now >= job.NextUi)
                {
                    job.NextUi = now + 0.5f;
                    ShowBuildUi(job.Player, job);
                }
            }
        }

        private Job JobOf(BasePlayer player)
        {
            Job job;
            return _jobs.TryGetValue(player.userID, out job) ? job : null;
        }

        // +1: finish this phase at once and build the next; -1: show the base as it was at the end of the previous phase
        private void StepPhase(BasePlayer player, int dir)
        {
            var job = JobOf(player);
            if (job == null) { SendReply(player, "Erst eine Base laden und bauen (/base load Name)."); return; }
            var b = job.Base;
            job.Closed = false;
            if (dir > 0)
            {
                while (job.Cursor < job.Target) Step(job, true);
                if (job.PhaseIndex + 1 >= b.Phases.Count) SendReply(player, "Das ist schon die letzte Phase.");
                else
                {
                    job.PhaseIndex++;
                    job.Target = b.Phases[job.PhaseIndex].End;
                    job.Paused = false;
                    if (job.Fake) RepaintAll(job);
                }
            }
            else
            {
                if (job.PhaseIndex == 0) { SendReply(player, "Das ist schon Phase 1."); ShowBuildUi(player, job); return; }
                KillAll(job);
                job.PhaseIndex--;
                job.Target = b.Phases[job.PhaseIndex].End;
                while (job.Cursor < job.Target) Step(job, true);
                if (job.Fake) RepaintAll(job);
            }
            ShowBuildUi(player, job);
        }

        // the loaded phase again from its start: earlier phases appear at once, this one is built part by part
        private void RedoPhase(BasePlayer player)
        {
            var job = JobOf(player);
            if (job == null) { SendReply(player, "Erst eine Base laden und bauen (/base load Name)."); return; }
            job.Closed = false;
            KillAll(job);
            job.Target = PhaseStart(job.Base, job.PhaseIndex);
            while (job.Cursor < job.Target) Step(job, true);
            job.Target = job.Base.Phases[job.PhaseIndex].End;
            job.Paused = false;
            if (job.Fake) RepaintAll(job);
            ShowBuildUi(player, job);
        }

        private void KillAll(Job job)
        {
            _quiet = true;
            try
            {
                foreach (var e in job.Live.Values)
                    if (e != null && !e.IsDestroyed) e.Kill();
            }
            finally { _quiet = false; }
            job.Live.Clear();
            job.Hidden.Clear();
            job.Roots.Clear();
            job.Fresh.Clear();
            job.PhaseOf.Clear();
            job.UpPhase.Clear();
            job.UpFailed.Clear();
            job.St.Clear();
            job.S.Map.Clear();
            job.S.Groups.Clear();
            job.Cursor = 0;
            job.Wired = 0;
            job.Budget = 0f;
        }

        private void CompleteBuild(BasePlayer player)
        {
            var job = JobOf(player);
            if (job == null) { SendReply(player, "Erst eine Base laden und bauen (/base load Name)."); return; }
            job.Closed = false;
            job.PhaseIndex = job.Base.Phases.Count - 1;
            job.Target = job.Base.Phases[job.PhaseIndex].End;
            while (job.Cursor < job.Target) Step(job, true);
            if (job.XRay) { job.XRay = false; XRay(job); } // the build is done: whole base
            if (job.Fake) RepaintAll(job);
            ShowBuildUi(player, job);
            SendReply(player, "'" + job.Base.Name + "' ganz gebaut (" + job.Base.Phases.Count + " Phasen).");
        }

        private void SetSpeed(BasePlayer player, string text)
        {
            float speed;
            if (text == null || !float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out speed) || speed < 1f || speed > MaxSpeed)
            {
                SendReply(player, "Benutzung: /base speed 1-" + MaxSpeed + " (Teile pro Sekunde)");
                return;
            }
            var job = JobOf(player);
            if (job == null) { SendReply(player, "Erst eine Base laden und bauen."); return; }
            job.Speed = speed;
            ShowBuildUi(player, job);
        }

        private void SetFake(BasePlayer player, bool fake)
        {
            var job = JobOf(player);
            if (job == null) { SendReply(player, "Erst eine Base laden und bauen."); return; }
            job.Fake = fake;
            RepaintAll(job);
            ShowBuildUi(player, job);
        }

        private void ShowBuildUi(BasePlayer player, Job job)
        {
            CuiHelper.DestroyUi(player, BuildUi);
            if (job.Closed) return;
            var b = job.Base;
            int start = PhaseStart(b, job.PhaseIndex), end = b.Phases[job.PhaseIndex].End;
            int done = Mathf.Clamp(job.Cursor - start, 0, end - start);
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0.07 0.08 0.1 0.92" }, RectTransform = { AnchorMin = "0.8 0.18", AnchorMax = "0.99 0.75" } }, "Overlay", BuildUi);   // no cursor: Tab for the buttons
            UiText(ui, BuildUi, "<b>" + b.Name + "</b>  <size=10><color=#ffd966>Tab = Maus für die Knöpfe</color></size>", 15, 0.05f, 0.92f, 0.95f, 0.98f);
            UiText(ui, BuildUi, "Phase " + (job.PhaseIndex + 1) + "/" + b.Phases.Count + ": " + b.Phases[job.PhaseIndex].Name +
                "\n" + done + " / " + (end - start) + " Schritte" + (job.Cursor >= job.Target ? "  <color=#40ff40>fertig</color>" : job.Paused ? "  <color=#ffee20>Pause</color>" : ""), 11, 0.05f, 0.83f, 0.6f, 0.91f);
            UiButton(ui, BuildUi, "Roof X-Ray: " + (job.XRay ? "AN" : "aus"), "base.ui build xray", job.XRay ? "0.2 0.5 0.65 1" : Grey, 0.62f, 0.84f, 0.95f, 0.9f, 10);
            UiText(ui, BuildUi, "Tempo " + F(job.Speed) + "/s", 11, 0.05f, 0.76f, 0.42f, 0.82f);
            UiButton(ui, BuildUi, "-", "base.ui build slower", Grey, 0.44f, 0.76f, 0.68f, 0.82f);
            UiButton(ui, BuildUi, "+", "base.ui build faster", Grey, 0.71f, 0.76f, 0.95f, 0.82f);
            UiButton(ui, BuildUi, "Echt", "base.ui build real", job.Fake ? Grey : "0.25 0.55 0.2 1", 0.05f, 0.69f, 0.49f, 0.75f);
            UiButton(ui, BuildUi, "Farben", "base.ui build fake", job.Fake ? "0.25 0.55 0.2 1" : Grey, 0.51f, 0.69f, 0.95f, 0.75f);
            if (job.Fake) UiText(ui, BuildUi, "<color=#73B659>grün</color> neu  <color=#D6A938>gelb</color> diese Phase  <color=#608EBD>blau</color> aufgewertet  <color=#C04040>rot</color> nicht aufwertbar  <color=#A0A0A0>grau</color> davor", 10, 0.05f, 0.64f, 0.95f, 0.69f);
            UiButton(ui, BuildUi, "Nächste Phase", "base.ui build next", "0.2 0.45 0.6 1", 0.05f, 0.57f, 0.95f, 0.63f);
            UiButton(ui, BuildUi, "Vorherige Phase", "base.ui build prev", Grey, 0.05f, 0.5f, 0.95f, 0.56f);
            UiButton(ui, BuildUi, "Phase " + (job.PhaseIndex + 1) + " neu laden", "base.ui build redo", Grey, 0.05f, 0.43f, 0.95f, 0.49f);
            UiButton(ui, BuildUi, "Alles fertig bauen", "base.ui build all", "0.25 0.55 0.2 1", 0.05f, 0.36f, 0.95f, 0.42f);
            UiButton(ui, BuildUi, job.Paused ? "Weiter" : "Pause", "base.ui build pause", Grey, 0.05f, 0.29f, 0.95f, 0.35f);
            UiButton(ui, BuildUi, "Strom an: " + (b.PowerOn ? "AN" : "aus"), "base.ui build power", b.PowerOn ? "0.25 0.55 0.2 1" : Grey, 0.05f, 0.2f, 0.49f, 0.27f, 10);
            UiButton(ui, BuildUi, "Pflanzen reif: " + (b.CropsGrown ? "AN" : "aus"), "base.ui build crops", b.CropsGrown ? "0.25 0.55 0.2 1" : Grey, 0.51f, 0.2f, 0.95f, 0.27f, 10);
            if (job.Restore) UiButton(ui, BuildUi, "Zurück: Base wie vorher", "base.ui build restore", "0.5 0.2 0.2 1", 0.05f, 0.02f, 0.95f, 0.1f);
            else UiButton(ui, BuildUi, "So lassen (schließen)", "base.ui build close", "0.5 0.2 0.2 1", 0.05f, 0.02f, 0.95f, 0.1f);
            CuiHelper.AddUi(player, ui);
        }

        private void BuildAction(BasePlayer player, string action)
        {
            var job = JobOf(player);
            if (job == null) { CuiHelper.DestroyUi(player, BuildUi); return; }
            switch (action)
            {
                case "slower": job.Speed = Mathf.Max(1f, Mathf.Round(job.Speed / 2f)); break;
                case "faster": job.Speed = Mathf.Min(MaxSpeed, job.Speed * 2f); break;
                case "real": SetFake(player, false); return;
                case "fake": SetFake(player, true); return;
                case "next": StepPhase(player, 1); return;
                case "prev": StepPhase(player, -1); return;
                case "redo": RedoPhase(player); return;
                case "power": job.Base.PowerOn = !job.Base.PowerOn; SaveData(); break;
                case "crops": job.Base.CropsGrown = !job.Base.CropsGrown; SaveData(); break;
                case "all": CompleteBuild(player); return;
                case "pause": job.Paused = !job.Paused; break;
                case "xray": job.XRay = !job.XRay; XRay(job); break;
                case "restore": if (job.Restore) RestoreBase(player, job); return;
                case "close":
                    if (job.Restore) { RestoreBase(player, job); return; }
                    job.Closed = true;
                    job.Paused = true;
                    XRay(job);
                    CuiHelper.DestroyUi(player, BuildUi);
                    return;
            }
            ShowBuildUi(player, job);
        }

        // power on and ripe crops for the bases that want it
        private void KeepAlive()
        {
            foreach (var job in _jobs.Values)
            {
                var b = job.Base;
                if (!b.PowerOn && !b.CropsGrown) continue;
                foreach (var e in job.Live.Values)
                {
                    if (e == null || e.IsDestroyed) continue;
                    if (b.PowerOn) Power(e);
                    if (b.CropsGrown && e is GrowableEntity) Ripen((GrowableEntity)e);
                }
            }
        }

        private static void Power(BaseEntity e)
        {
            var battery = e as ElectricBattery;
            if (battery != null) { battery.rustWattSeconds = battery.maxCapactiySeconds; return; }
            var io = e as IOEntity;
            if (io == null || io.inputs == null || io.inputs.Length == 0 || io.ConsumptionAmount() <= 0) return;
            foreach (var slot in io.inputs) if (slot.connectedTo.Get(true) != null) return;
            if (!io.IsPowered()) io.UpdateHasPower(io.ConsumptionAmount() + 1, 0);
        }

        private static void Ripen(GrowableEntity crop)
        {
            if (crop == null || crop.IsDestroyed || crop.State == PlantProperties.State.Ripe) return;
            crop.ChangeState(PlantProperties.State.Ripe, false);
        }

        // ---------- main menu: /base ----------

        private const string MainUi = "base.main";

        private class UiState
        {
            public string Base;
            public int Phase = -1;                    // index; -1 = last
            public bool ToolChosen;
            public BaseRaid.Tool Tool;
            public BaseRaid.Result Raid;
            public string RaidPhases;                 // sulfur of every phase with the same tool
            public bool ConfirmDelete;
            public int PhaseDelete;                   // 0 off, 1 choosing the phase, 2 asking yes/no
        }

        private readonly Dictionary<string, uint> _images = new Dictionary<string, uint>();   // image key -> FileStorage crc
        private readonly Dictionary<ulong, string> _photoFor = new Dictionary<ulong, string>(); // player -> photo key waiting for a picture

        private UiState UiOf(BasePlayer player)
        {
            UiState ui;
            if (!_ui.TryGetValue(player.userID, out ui)) _ui[player.userID] = ui = new UiState();
            return ui;
        }

        private BaseSave SelectedBase(BasePlayer player)
        {
            UiState ui;
            return _ui.TryGetValue(player.userID, out ui) ? FindBase(player, ui.Base) : null;
        }

        private void InvalidateCaches(BaseSave b)
        {
            string part = "|" + b.Name + "|";
            foreach (var key in _footCache.Keys.Where(k => k.Contains(part)).ToList()) _footCache.Remove(key);
            foreach (var key in _images.Keys.Where(k => k.Contains(part)).ToList()) _images.Remove(key);
            foreach (var ui in _ui.Values)
                if (ui.Base == b.Name) { ui.Raid = null; ui.RaidPhases = null; }
        }

        private void OpenMain(BasePlayer player, string name)
        {
            var ui = UiOf(player);
            if (name != null) ui.Base = name;
            if (FindBase(player, ui.Base) == null) ui.Base = BasesOf(player).Select(b => b.Name).FirstOrDefault();
            DrawMain(player);
        }

        private int PhaseIndexOf(UiState ui, BaseSave b) => b.Phases.Count == 0 ? -1 : ui.Phase < 0 || ui.Phase >= b.Phases.Count ? b.Phases.Count - 1 : ui.Phase;

        // default raid tool: satchels for the first phase, rockets later
        private static BaseRaid.Tool ToolFor(UiState ui, int phase) => ui.ToolChosen ? ui.Tool : phase == 0 ? BaseRaid.Tool.Satchel : BaseRaid.Tool.Rocket;

        // colours as in BaseRaid's plan picture (wall lines per grade, raid path, TC, doors and windows)
        private const string PlanLegend = "<color=#AA8C5A>Stroh</color> <color=#966937>Holz</color> <color=#6E6E6E>Stein</color> <color=#37373C>Metall</color> <color=#374B78>HQM</color>  " +
            "<color=#E10000><b>rot 1,2,3 = Raid-Weg</b></color>  <color=#00A050><b>● TC</b></color>  <color=#FF8C00>orange = Türen/Fenster</color>";

        private static readonly string[] ToolNames = { "Raketen", "C4", "Satchel", "Explo-Muni", "Günstigste" };

        private void DrawMain(BasePlayer player)
        {
            CuiHelper.DestroyUi(player, MainUi);
            var ui = UiOf(player);
            var list = BasesOf(player);
            var c = new CuiElementContainer();
            c.Add(new CuiPanel { Image = { Color = "0.06 0.07 0.09 0.97" }, RectTransform = { AnchorMin = "0.08 0.08", AnchorMax = "0.92 0.92" }, CursorEnabled = true }, "Overlay", MainUi);
            UiText(c, MainUi, "<b>Base Manager</b>  " + list.Count + "/" + MaxBases + " Basen", 16, 0.015f, 0.94f, 0.5f, 0.99f);
            UiButton(c, MainUi, "Schließen", "base.ui main close", "0.5 0.2 0.2 1", 0.88f, 0.945f, 0.99f, 0.99f);

            // left: the bases (still being built ones say so)
            for (int i = 0; i < list.Count; i++)
            {
                float y1 = 0.92f - i * 0.075f;
                var b = list[i];
                UiButton(c, MainUi, b.Name + (b.Finished ? "" : "\n<size=10>wird noch gebaut</size>"), "base.ui main select " + b.Name,
                    b.Name == ui.Base ? "0.2 0.45 0.6 1" : Grey, 0.015f, y1 - 0.068f, 0.2f, y1, 12);
            }
            UiText(c, MainUi, "Neue Base: /base start Name\nund dann bauen", 10, 0.015f, 0.01f, 0.2f, 0.08f);

            var sel = FindBase(player, ui.Base);
            if (sel == null)
            {
                UiText(c, MainUi, "Noch keine Base gespeichert.\n\n/base start Name  dann bauen.\n" + PhaseHelp, 14, 0.23f, 0.4f, 0.9f, 0.8f);
                CuiHelper.AddUi(player, c);
                return;
            }
            int k = sel.Phases.Count - 1;             // the base as it is now: its last saved phase

            // middle: name, description, photo, cost
            UiText(c, MainUi, "<b>" + sel.Name + "</b>" + (sel.Finished ? "" : "  <size=11><color=#ffd966>wird noch gebaut</color></size>"), 18, 0.23f, 0.87f, 0.6f, 0.93f);
            c.Add(new CuiPanel { Image = { Color = "0.14 0.15 0.18 1" }, RectTransform = { AnchorMin = "0.23 0.81", AnchorMax = "0.6 0.86" } }, MainUi);
            c.Add(new CuiElement
            {
                Parent = MainUi,
                Components =
                {
                    new CuiInputFieldComponent { Text = sel.Desc ?? "", FontSize = 12, Align = TextAnchor.MiddleLeft, Color = "0.95 0.95 0.95 1", CharsLimit = 200, Command = "base.ui desc" },
                    new CuiRectTransformComponent { AnchorMin = "0.235 0.81", AnchorMax = "0.595 0.86" }
                }
            });
            UiText(c, MainUi, "<size=9>Beschreibung (Enter speichert)</size>", 9, 0.23f, 0.86f, 0.6f, 0.875f);

            // the newest photo of any phase
            string photo = null, photoKey = null;
            for (int i = k; i >= 0 && photo == null; i--)
            {
                photoKey = player.userID + "|" + sel.Name + "|" + i;
                if (!_photos.TryGetValue(photoKey, out photo)) photo = null;
            }
            uint photoCrc = photo != null ? ImageCrc("photo" + photoKey, () => Convert.FromBase64String(photo)) : 0;
            if (photoCrc != 0) c.Add(new CuiElement { Parent = MainUi, Components = { new CuiRawImageComponent { Png = photoCrc.ToString() }, new CuiRectTransformComponent { AnchorMin = "0.23 0.49", AnchorMax = "0.6 0.795" } } });
            else UiText(c, MainUi, "Kein Foto." + (sel.Finished ? "" : "\n\"Foto machen\" unten gibt dir eine Kamera."), 11, 0.23f, 0.49f, 0.6f, 0.795f, TextAnchor.MiddleCenter);

            if (k >= 0)
            {
                var p = sel.Phases[k];
                var sb = new StringBuilder();
                sb.Append("<color=#ffd966>Baukosten:</color> " + Amounts(p.Cost, 8) + "\n");
                sb.Append("<color=#ffd966>Upkeep pro Tag:</color> " + (p.Upkeep.Count > 0 ? Amounts(p.Upkeep, 6) : "–") + "\n");
                sb.Append("<size=10>" + p.Blocks + " Bauteile, " + p.Deployables + " Sachen drin, " + p.Tcs + " TC" + "</size>");
                UiText(c, MainUi, sb.ToString(), 11, 0.23f, 0.3f, 0.6f, 0.475f, TextAnchor.UpperLeft);
            }

            // still being built: the build-time controls, in plain words
            if (!sel.Finished)
            {
                c.Add(new CuiPanel { Image = { Color = "0.14 0.15 0.18 1" }, RectTransform = { AnchorMin = "0.23 0.08", AnchorMax = "0.6 0.29" } }, MainUi);
                UiText(c, MainUi, "<b>Base im Bau</b>  " + (sel.Phases.Count == 0 ? "noch nichts gespeichert" : sel.Phases.Count + (sel.Phases.Count == 1 ? " Bauabschnitt" : " Bauabschnitte") + " gespeichert") +
                    "\n<size=10>Bauen, dann /base save = Bauabschnitt speichern. /base save finish = Base fertig.</size>", 11, 0.24f, 0.19f, 0.59f, 0.285f, TextAnchor.UpperLeft);
                UiButton(c, MainUi, "Weiter mitschreiben", "base.ui main track", "0.25 0.55 0.2 1", 0.24f, 0.095f, 0.355f, 0.17f, 11);
                UiButton(c, MainUi, "Foto machen", "base.ui main photo", Grey, 0.36f, 0.095f, 0.475f, 0.17f, 11);
                UiButton(c, MainUi, "Bereich wählen", "base.ui main area", Grey, 0.48f, 0.095f, 0.59f, 0.17f, 11);
            }

            int dk = PhaseIndexOf(ui, sel);
            if (ui.PhaseDelete == 1 && dk >= 0)
            {
                UiButton(c, MainUi, "<", "base.ui main phaseprev", Grey, 0.23f, 0.01f, 0.26f, 0.06f);
                UiText(c, MainUi, "Phase " + (dk + 1) + "/" + sel.Phases.Count + (string.IsNullOrEmpty(sel.Phases[dk].Name) ? "" : ": " + sel.Phases[dk].Name), 11, 0.27f, 0.01f, 0.47f, 0.06f, TextAnchor.MiddleCenter);
                UiButton(c, MainUi, ">", "base.ui main phasenext", Grey, 0.48f, 0.01f, 0.51f, 0.06f);
                UiButton(c, MainUi, "Phase " + (dk + 1) + " löschen", "base.ui main phasedelask", "0.45 0.18 0.15 1", 0.52f, 0.01f, 0.66f, 0.06f, 11);
                UiButton(c, MainUi, "Abbrechen", "base.ui main phasedelno", Grey, 0.67f, 0.01f, 0.79f, 0.06f, 11);
            }
            else if (ui.PhaseDelete == 2 && dk >= 0)
            {
                UiText(c, MainUi, "Wirklich Phase " + (dk + 1) + " löschen? Was in ihr gebaut wurde, verschwindet aus der Base.", 10, 0.23f, 0.01f, 0.55f, 0.06f);
                UiButton(c, MainUi, "Ja, löschen", "base.ui main phasedelyes", "0.7 0.15 0.1 1", 0.56f, 0.01f, 0.67f, 0.06f, 11);
                UiButton(c, MainUi, "Nein", "base.ui main phasedelno", Grey, 0.68f, 0.01f, 0.79f, 0.06f, 11);
            }
            else
            {
                if (ui.ConfirmDelete)
                {
                    UiButton(c, MainUi, "Wirklich löschen?", "base.ui main deleteyes", "0.7 0.15 0.1 1", 0.23f, 0.01f, 0.41f, 0.06f);
                    UiButton(c, MainUi, "Nein", "base.ui main deleteno", Grey, 0.42f, 0.01f, 0.6f, 0.06f);
                }
                else UiButton(c, MainUi, "Base löschen", "base.ui main delete", "0.45 0.18 0.15 1", 0.23f, 0.01f, 0.41f, 0.06f);
                if (!ui.ConfirmDelete && dk >= 0) UiButton(c, MainUi, "Phase löschen ...", "base.ui main phasedel", "0.4 0.25 0.15 1", 0.42f, 0.01f, 0.6f, 0.06f);
            }

            // bottom right: load (phases are picked afterwards in the build menu)
            if (k >= 0) UiButton(c, MainUi, "Base laden", "base.ui main load", "0.25 0.55 0.2 1", 0.8f, 0.01f, 0.99f, 0.07f, 14);

            // right: floor plan and raid
            if (k >= 0)
            {
                var tool = ToolFor(ui, k);
                var highlight = ui.Raid != null && ui.Raid.Ok ? ui.Raid.Steps.Select(s => s.Part).ToList() : new List<int>();
                string planKey = player.userID + "|" + sel.Name + "|" + k + "|" + (ui.Raid != null ? (int)tool : -1);
                uint plan = ImageCrc(planKey, () => BaseRaid.PlanPng(RaidParts(sel, k), highlight));
                c.Add(new CuiPanel { Image = { Color = "0.12 0.13 0.15 1" }, RectTransform = { AnchorMin = "0.62 0.45", AnchorMax = "0.99 0.93" } }, MainUi);
                if (plan != 0) c.Add(new CuiElement { Parent = MainUi, Components = { new CuiRawImageComponent { Png = plan.ToString() }, new CuiRectTransformComponent { AnchorMin = "0.625 0.485", AnchorMax = "0.985 0.925" } } });
                c.Add(new CuiPanel { Image = { Color = "1 1 1 1" }, RectTransform = { AnchorMin = "0.625 0.452", AnchorMax = "0.985 0.482" } }, MainUi);
                UiText(c, MainUi, PlanLegend, 10, 0.63f, 0.452f, 0.985f, 0.482f);

                UiText(c, MainUi, "<b>Raid bis zum TC</b>  <size=10>Grundriss, Weg über alle Etagen (E2 = Etage 2)</size>", 13, 0.62f, 0.39f, 0.99f, 0.44f);
                for (int t = 0; t < ToolNames.Length; t++)
                    UiButton(c, MainUi, ToolNames[t], "base.ui main tool " + t, (int)tool == t ? "0.6 0.35 0.1 1" : Grey, 0.62f + t * 0.074f, 0.335f, 0.69f + t * 0.074f, 0.385f, 11);
                UiButton(c, MainUi, "Raid berechnen", "base.ui main raid", "0.6 0.25 0.1 1", 0.62f, 0.275f, 0.99f, 0.325f);
                UiText(c, MainUi, RaidText(ui), 11, 0.62f, 0.08f, 0.99f, 0.27f, TextAnchor.UpperLeft);
            }
            CuiHelper.AddUi(player, c);
        }

        // a png/jpg in the server's file storage, sent to clients by crc; made once per key
        private uint ImageCrc(string key, Func<byte[]> make)
        {
            uint crc;
            if (_images.TryGetValue(key, out crc)) return crc;
            byte[] bytes = null;
            try { bytes = make(); }
            catch (Exception e) { PrintWarning("Image " + key + " failed: " + e.Message); }
            crc = bytes == null || bytes.Length == 0 ? 0 : FileStorage.server.StoreByCrc(CommunityEntity.ServerInstance.net.ID, FileStorage.Type.png, bytes);
            _images[key] = crc;
            return crc;
        }

        private static string Amounts(Dictionary<string, int> amounts, int max)
        {
            if (amounts == null || amounts.Count == 0) return "–";
            var parts = amounts.OrderByDescending(a => a.Value).Take(max).Select(a =>
            {
                var def = ItemManager.FindItemDefinition(a.Key);
                return a.Value.ToString("N0") + " " + (def != null ? def.displayName.english : a.Key);
            });
            return string.Join(", ", parts.ToArray()) + (amounts.Count > max ? ", …" : "");
        }

        private static readonly Dictionary<string, string> UseNames = new Dictionary<string, string>
        {
            { "rocket", "Raketen" }, { "c4", "C4" }, { "satchel", "Satchel" }, { "explo", "Explo-Muni" }, { "melee", "Nahkampf-Hits" }
        };

        private static string UseText(Dictionary<string, int> use)
        {
            return string.Join(" + ", use.Where(u => u.Value > 0).Select(u => u.Value + " " + (UseNames.ContainsKey(u.Key) ? UseNames[u.Key] : u.Key)).ToArray());
        }

        private static string RaidText(UiState ui)
        {
            var r = ui.Raid;
            if (r == null) return "Werkzeug wählen und \"Raid berechnen\". Standard: Phase 1 Satchel, danach Raketen.";
            if (!r.Ok) return "<color=#ff4030>" + r.Error + "</color>";
            var sb = new StringBuilder("<color=#ffd966>Gesamt: " + UseText(r.Total) + " = " + r.Sulfur.ToString("N0") + " Schwefel</color>\n");
            int shown = 0;
            foreach (var s in r.Steps)
            {
                if (shown++ >= 9) { sb.Append("… " + (r.Steps.Count - 9) + " weitere\n"); break; }
                sb.Append(shown + ". " + s.Label + "\n");
            }
            if (ui.RaidPhases != null) sb.Append("<size=10>" + ui.RaidPhases + "</size>");
            return sb.ToString();
        }

        // the saved parts of a phase as raid parts, in the base frame (walls: bottom end points, floors: corners)
        private List<BaseRaid.Part> RaidParts(BaseSave b, int phase)
        {
            var st = Replay(b, b.Phases[phase].End);
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            var parts = new List<BaseRaid.Part>();
            foreach (var e in b.Ents)
            {
                State x;
                if (!st.TryGetValue(e.Id, out x) || !x.Built) continue;
                Quaternion rot;
                Vector3 pos = EntWorld(Vector3.zero, 0f, e, byEnt, out rot);
                string shortName = System.IO.Path.GetFileNameWithoutExtension(e.Prefab);
                var p = new BaseRaid.Part { Short = shortName, Grade = x.Grade, X = pos.x, Y = pos.y, Z = pos.z };
                var corners = FloorCorners(shortName);
                if (corners != null)
                {
                    p.Poly = new double[corners.Length];
                    for (int i = 0; i < corners.Length; i += 2)
                    {
                        Vector3 w = pos + rot * new Vector3(corners[i], 0f, corners[i + 1]);
                        p.Poly[i] = w.x;
                        p.Poly[i + 1] = w.z;
                    }
                }
                else if (shortName.StartsWith("wall"))
                {
                    Vector3 a = pos + rot * new Vector3(0f, 0f, 1.5f), z = pos - rot * new Vector3(0f, 0f, 1.5f);
                    p.Ax = a.x; p.Az = a.z; p.Bx = z.x; p.Bz = z.z;
                    p.SoftX = e.SoftX; p.SoftZ = e.SoftZ;
                }
                parts.Add(p);
            }
            return parts;
        }

        // corner x,z pairs in piece space (probed on the server)
        private static float[] FloorCorners(string shortName)
        {
            switch (shortName)
            {
                case "foundation": case "floor": case "floor.frame": case "roof":
                    return new[] { -1.5f, -1.5f, 1.5f, -1.5f, 1.5f, 1.5f, -1.5f, 1.5f };
                case "foundation.triangle": case "floor.triangle": case "floor.triangle.frame":
                    return new[] { -1.5f, 0f, 1.5f, 0f, 0f, 2.598f };
                case "roof.triangle":
                    return new[] { -1.5f, -0.866f, 1.5f, -0.866f, 0f, 1.732f };
            }
            return null;
        }

        private void CalculateRaid(BasePlayer player)
        {
            var ui = UiOf(player);
            var b = FindBase(player, ui.Base);
            if (b == null || b.Phases.Count == 0) return;
            int k = PhaseIndexOf(ui, b);
            ui.Raid = BaseRaid.Solve(RaidParts(b, k), ToolFor(ui, k));
            var line = new List<string>();
            for (int i = 0; i < b.Phases.Count; i++)
            {
                var r = i == k ? ui.Raid : BaseRaid.Solve(RaidParts(b, i), ToolFor(ui, i));
                line.Add("Ph" + (i + 1) + ": " + (r.Ok ? r.Sulfur.ToString("N0") + " S" : "–"));
            }
            ui.RaidPhases = "Pro Phase (Schwefel): " + string.Join("  ", line.ToArray());
            foreach (var key in _images.Keys.Where(key => key.StartsWith(player.userID + "|" + b.Name + "|" + k + "|")).ToList()) _images.Remove(key);
        }

        [ConsoleCommand("base.ui")]
        private void CcUi(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null || !player.IsAdmin) return;
            string group = arg.GetString(0, "").ToLowerInvariant();
            string action = arg.GetString(1, "").ToLowerInvariant();
            switch (group)
            {
                case "area": AreaAction(player, action, ArgFloat(arg, 2)); break;
                case "ask": Answer(player, action == "yes"); break;
                case "build": BuildAction(player, action); break;
                case "desc":
                    SetDesc(player, arg.Args != null && arg.Args.Length > 1 ? string.Join(" ", arg.Args, 1, arg.Args.Length - 1) : "");
                    DrawMain(player);
                    break;
                case "main": MainAction(player, action, arg); break;
            }
        }

        // Delete phase k: its events go, and so does everything about parts first built in it (later upgrades or
        // removals of them); later phases move up. Parts from earlier phases that it upgraded or removed keep
        // their earlier state.
        private void DeletePhase(BasePlayer player, BaseSave b, int k)
        {
            if (k < 0 || k >= b.Phases.Count) return;
            var job = JobOf(player);
            if (job != null && !job.Closed && job.Base == b) { SendReply(player, "Erst das Bauen von '" + b.Name + "' beenden (Bau-Menü schließen), dann Phase löschen."); return; }
            int start = PhaseStart(b, k), end = b.Phases[k].End;
            var before = new HashSet<int>(b.Events.Take(start).Select(ev => ev.E));
            var gone = new HashSet<int>(b.Events.Skip(start).Take(end - start).Select(ev => ev.E).Where(e => !before.Contains(e)));
            var kept = new List<Ev>();
            var keptBefore = new int[b.Events.Count + 1];
            for (int i = 0; i < b.Events.Count; i++)
            {
                keptBefore[i] = kept.Count;
                var ev = b.Events[i];
                if (i >= start && i < end || gone.Contains(ev.E)) continue;
                kept.Add(ev);
            }
            keptBefore[b.Events.Count] = kept.Count;
            foreach (var ph in b.Phases) ph.End = keptBefore[ph.End];
            b.Phases.RemoveAt(k);
            foreach (var ph in b.Phases) ph.Wires.RemoveAll(w => gone.Contains(w.From) || gone.Contains(w.To));
            b.Events = kept;
            var used = new HashSet<int>(kept.Select(ev => ev.E));
            b.Ents.RemoveAll(e => !used.Contains(e.Id));
            if (k == b.Phases.Count) b.Finished = false;     // the last phase went: the base can grow again
            // photos are keyed by phase index: later ones move down
            string prefix = player.userID + "|" + b.Name + "|";
            _photos.Remove(prefix + k);
            for (int i = k + 1; i <= b.Phases.Count; i++)
            {
                string photo;
                if (_photos.TryGetValue(prefix + i, out photo)) { _photos[prefix + (i - 1)] = photo; _photos.Remove(prefix + i); }
            }
            foreach (var key in _images.Keys.Where(x => x.Contains(prefix)).ToList()) _images.Remove(key);
            InvalidateCaches(b);
            SaveData();
            SavePhotos();
            SendReply(player, "Phase " + (k + 1) + " von '" + b.Name + "' gelöscht" + (gone.Count > 0 ? " (" + gone.Count + " Teile aus ihr entfernt)" : "") + ". Jetzt " + b.Phases.Count + " Phasen.");
        }

        private void MainAction(BasePlayer player, string action, ConsoleSystem.Arg arg)
        {
            var ui = UiOf(player);
            var b = FindBase(player, ui.Base);
            if (action != "close" && action != "select") ui.ConfirmDelete = action == "delete";
            switch (action)
            {
                case "close": CuiHelper.DestroyUi(player, MainUi); return;
                case "select":
                    ui.Base = arg.GetString(2, "");
                    ui.Phase = -1;
                    ui.Raid = null;
                    ui.RaidPhases = null;
                    ui.ToolChosen = false;
                    ui.ConfirmDelete = false;
                    ui.PhaseDelete = 0;
                    break;
                case "phase":
                    ui.Phase = arg.GetInt(2, -1);
                    ui.Raid = null;
                    ui.RaidPhases = null;
                    break;
                case "phasedel": ui.PhaseDelete = 1; break;
                case "phaseprev":
                case "phasenext":
                    if (b == null || b.Phases.Count == 0) break;
                    ui.Phase = Mathf.Clamp(PhaseIndexOf(ui, b) + (action == "phasenext" ? 1 : -1), 0, b.Phases.Count - 1);
                    ui.Raid = null;
                    ui.RaidPhases = null;
                    break;
                case "phasedelask": if (ui.PhaseDelete == 1) ui.PhaseDelete = 2; break;
                case "phasedelno": ui.PhaseDelete = 0; break;
                case "phasedelyes":
                    if (ui.PhaseDelete == 2 && b != null && b.Phases.Count > 0) DeletePhase(player, b, PhaseIndexOf(ui, b));
                    ui.PhaseDelete = 0;
                    ui.Phase = -1;
                    ui.Raid = null;
                    ui.RaidPhases = null;
                    break;
                case "tool":
                    ui.Tool = (BaseRaid.Tool)Mathf.Clamp(arg.GetInt(2, 0), 0, ToolNames.Length - 1);
                    ui.ToolChosen = true;
                    if (ui.Raid != null) CalculateRaid(player);
                    break;
                case "raid": CalculateRaid(player); break;
                case "load":
                    if (b == null || b.Phases.Count == 0) break;
                    Load(player, b.Name, "1", null);   // phase 1; the build menu steps through the rest
                    return;
                case "area":
                    if (b == null) break;
                    CuiHelper.DestroyUi(player, MainUi);
                    StartArea(player, b.Name);
                    return;
                case "track":
                    if (b == null) break;
                    CuiHelper.DestroyUi(player, MainUi);
                    StartTracking(player, b.Name);
                    return;
                case "photo":
                    if (b == null || b.Phases.Count == 0) break;
                    _photoFor[player.userID] = player.userID + "|" + b.Name + "|" + PhaseIndexOf(ui, b);
                    var camera = ItemManager.CreateByName("tool.instant_camera", 1);
                    if (camera != null) player.GiveItem(camera);
                    CuiHelper.DestroyUi(player, MainUi);
                    SendReply(player, "Kamera im Inventar: das nächste Foto wird das Bild von '" + b.Name + "' Phase " + (PhaseIndexOf(ui, b) + 1) + ".");
                    return;
                case "deleteyes":
                    if (b != null) Delete(player, b.Name);
                    ui.Base = null;
                    OpenMain(player, null);
                    return;
            }
            DrawMain(player);
        }

        private void OnPhotoCaptured(PhotoEntity photo, Item item, BasePlayer player, byte[] imageData)
        {
            string key;
            if (player == null || imageData == null || !_photoFor.TryGetValue(player.userID, out key)) return;
            _photoFor.Remove(player.userID);
            _photos[key] = Convert.ToBase64String(imageData);
            _images.Remove("photo" + key);
            SavePhotos();
            SendReply(player, "Foto gespeichert. /base zeigt es.");
        }

        // ---------- preview (from FootprintTester) ----------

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
            public int Ent = -1;                      // BaseManager: the saved entity behind this foundation
            public bool Sink;                         // carries nothing in the saved base: may go into the ground
        }

        private class Footprint
        {
            public string Name;
            public List<Piece> Foundations = new List<Piece>();
            public List<Piece> Cupboards = new List<Piece>();
            [Newtonsoft.Json.JsonIgnore] public BaseSave Base;
            [Newtonsoft.Json.JsonIgnore] public int Phase;
            [Newtonsoft.Json.JsonIgnore] public bool Rigid;   // has parts on top: must not be split into levels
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
            public bool Clear = true;                 // remove trees, nodes, piles and loot in the way when building
            public bool Snapping;                     // a snap search is running
            public bool Sandwich = true;              // sandwiches allowed (preview and snap)
            public bool SnapStable = true;            // snap: only spots where nothing is red
            public bool SnapRaise = true;             // snap: stacked foundations allowed
            public bool SnapMenuOpen;
            public bool MenuOpen;                     // tool or snap menu on screen (a click on it is no placing click)
            public Footprint MenuFp;                  // the base the menu was opened for: its buttons work on it
            public int MenuMode = DefaultMode;        // even when the wheel has moved the tool out of the hand
            public string SnapProgress;
            public List<SnapHit> SnapHits;            // best spots of the last search
            public int SnapPick;
            public Footprint SnapFp;
            public Vector3 SnapOrigin;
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
            else if (!PreviewOf(player).MenuOpen) Place(player, fp, mode, PreviewOf(player)); // a click on the open menu does not build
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
                string key = string.Format("{0}|{1}|{2:0}|{3:0}|{4:0}|{5:0}|{6}|{7}|{8}|{9}|{10}|{11}", fp.Name, mode, aim.x * 2f, aim.y * 2f, aim.z * 2f,
                    rotation.eulerAngles.y / 3f, state.Turn, state.Right, state.Forward, state.Raise, state.Tolerance, state.Clear);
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
                    (plan.BadCount > 0 ? plan.BadCount + " rot: " + ReasonSummary(plan) : "alles passt") + ObstacleText(plan) +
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
            public int TooDeep;                        // foundations over the underground limit (each on its own)
            public int[] Levels;                       // per foundation: half-wall steps up or down
            public Vector3 Ring;                        // the aimed point with the nudges
            public Vector3 Centre;
            public FootLevels.Status Status;
            public string Reason;
            public List<BaseEntity> Obstacles = new List<BaseEntity>(); // removable things in the way (cleared on build)
            public int[] Supports;                     // per foundation: stacked foundations underneath (low ground)
            public bool[] Sunk;                        // per foundation: deeper in the ground than the tolerance, allowed
            public int Near;                           // foundations within NoBuildWarn of a no-build zone or road
            public float BuriedShare;                  // average share of the foundation tops under the ground
            public bool[] Sandwich;                    // per foundation: lowered by a half wall, half walls + floor on top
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
            if (!BaseAim(player, state, out aim, out rotation) && snap == null) return null;
            if (snap != null) rotation = snap.Rotation;
            float raise = state.Raise;
            int count = fp.Foundations.Count;
            var levels = new int[count];
            var plan = new Plan { Ring = aim, Bad = new bool[count], Why = new string[count], Levels = levels, Supports = new int[count], Sunk = new bool[count] };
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
            else if (mode == 3 || fp.Rigid)
            {
                // one height for the whole base (walls on foundations must not be pulled apart); low ground is
                // filled with stacked foundations below, so mode 2 still raises where the terrain drops
                height = FootLevels.BaseHeight(grounds, tops, tolerance, new bool[fp.Foundations.Count]); // no foundation may sink past the limit
                plan.Status = FootLevels.Status.Flat;
            }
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
                // too high: stacked foundations underneath; too low: fine for one that carries nothing
                plan.Supports[i] = FootLevels.Supports(grounds[i], top);
                // each foundation on its own: over the limit is red, also one that carries nothing (shown as "versenkt")
                bool deep = buried > tolerance + 0.0001f, full = buried >= 0.999f;
                plan.Sunk[i] = deep && p.Sink && !full;
                plan.BuriedShare += buried / count;
                string why = deep ? (full ? "ganz im Boden" : (p.Sink ? "versenkt " : "zu tief ") + Mathf.RoundToInt(buried * 100f) + "%") : null; // sunk past the limit is not OK either
                if (why != null) plan.TooDeep++;
                string blocker = NoBuild(player, pivot, q, p, 0f);
                if (blocker == null && mode != 1 && snap == null && Occupied(pivot + Vector3.up * (p.Top - 0.5f))) blocker = "schon bebaut";
                if (blocker == null && NoBuild(player, pivot, q, p, NoBuildWarn) != null) plan.Near++;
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
            PickSandwiches(fp, plan, state.Sandwich);
            if (plan.Status == FootLevels.Status.Blocked) plan.Reason = BlockerSummary(plan);
            if (state.Clear) FindObstacles(fp, plan);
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

        // trees, nodes, piles and loot are not ground: they get cleared away when the base is built
        private float GroundAt(Vector3 point)
        {
            RaycastHit hit;
            var start = new Vector3(point.x, point.y + 50f, point.z);
            if (!Physics.Raycast(start, Vector3.down, out hit, 150f, _groundMask, QueryTriggerInteraction.Ignore)) return TerrainMeta.HeightMap.GetHeight(point);
            if (!Removable(hit.GetEntity())) return hit.point.y;
            float best = float.MinValue;
            foreach (var h in Physics.RaycastAll(start, Vector3.down, 150f, _groundMask, QueryTriggerInteraction.Ignore))
                if (h.point.y > best && !Removable(h.GetEntity())) best = h.point.y;
            return best > float.MinValue ? best : TerrainMeta.HeightMap.GetHeight(point);
        }

        // what a player could farm or break away anyway: trees, ore nodes, wood piles and other resources,
        // collectibles, junk piles and loot barrels/crates. Never anything a player owns or built; real
        // blockers (roads, no-build zones, buildings, map props) are not entities of these kinds.
        private static bool Removable(BaseEntity e)
        {
            if (e == null || e.IsDestroyed || e.OwnerID != 0 || e.GetParentEntity() != null) return false;
            if (e is HackableLockedCrate || e is SupplyDrop) return false;
            return e is ResourceEntity || e is CollectibleEntity || e is JunkPile || e is LootContainer;
        }

        // removable things standing in a foundation's column (a bit wider than the foundation, ground to well above)
        private void FindObstacles(Footprint fp, Plan plan)
        {
            var found = new List<BaseEntity>();
            var seen = new HashSet<BaseEntity>();
            for (int i = 0; i < fp.Foundations.Count; i++)
            {
                var p = fp.Foundations[i];
                Vector3 top = plan.Positions[i] + Vector3.up * p.Top;
                float reach = 0f;
                for (int c = 0; c + 1 < p.Corners.Count; c += 2) reach = Mathf.Max(reach, new Vector2(p.Corners[c], p.Corners[c + 1]).magnitude);
                reach += ObstacleMargin;
                found.Clear();
                Vis.Entities(top, reach + 6f, found);
                foreach (var e in found)
                {
                    if (!Removable(e) || seen.Contains(e)) continue;
                    Vector3 at = e.transform.position;
                    if (Dist2D(at, top) > reach || at.y < top.y - 8f || at.y > top.y + 12f) continue;
                    seen.Add(e);
                    plan.Obstacles.Add(e);
                }
            }
        }

        private const float ObstacleMargin = 0.6f;

        private static void ClearObstacles(BasePlayer player, Plan plan)
        {
            int n = 0;
            foreach (var e in plan.Obstacles)
                if (Removable(e)) { e.Kill(); n++; }
            plan.Obstacles.Clear();
            if (n > 0) player.ChatMessage(n + " Hindernisse weggeräumt (Bäume, Nodes, Haufen, Loot).");
        }

        private bool Occupied(Vector3 point)
        {
            var found = new List<BuildingBlock>();
            Vis.Entities(point, 1.2f, found, _constructionMask);
            foreach (var b in found) if (b != null && !b.IsDestroyed) return true;
            return false;
        }

        // The game's own placement rules for one foundation, grown by margin (early warning):
        // no-build volumes over the whole foundation box (monuments, ...), roads and rails like
        // Construction.TestPlacingCloseToRoad (centre and corners, radius shrinks with height over the
        // terrain), and someone else's cupboard. Colliders of removable things (trees, nodes) never count.
        private string NoBuild(BasePlayer player, Vector3 pivot, Quaternion q, Piece p, float margin)
        {
            float half = 0f;
            for (int c = 0; c + 1 < p.Corners.Count; c += 2) half = Mathf.Max(half, Mathf.Abs(p.Corners[c]), Mathf.Abs(p.Corners[c + 1]));
            Vector3 centre = pivot + q * new Vector3(0f, p.Top - 1.5f, 0f);
            int hits = Physics.OverlapBoxNonAlloc(centre, new Vector3(half + margin, 1.5f + margin, half + margin), _noBuildBuffer, q, _noBuildMask, QueryTriggerInteraction.Collide);
            for (int h = 0; h < hits; h++)
                if (!Removable(_noBuildBuffer[h].gameObject.ToBaseEntity())) return "No-Build-Zone";
            var topo = TerrainMeta.TopologyMap;
            float over = Mathf.Abs(TerrainMeta.HeightMap.GetHeight(pivot) - (pivot.y + p.Top));
            if (topo != null && over < 9f)
            {
                float radius = Mathf.Lerp(3f, 0f, over / 9f) + margin;
                int mask = topo.GetTopology(pivot, radius);
                for (int c = 0; c + 1 < p.Corners.Count; c += 2) mask |= topo.GetTopology(pivot + q * new Vector3(p.Corners[c], 0f, p.Corners[c + 1]), radius);
                if ((mask & (TerrainTopology.ROAD | TerrainTopology.RAIL)) != 0) return "Straße";
            }
            if (margin == 0f && player != null && player.IsBuildingBlocked(pivot, q, new Bounds(new Vector3(0f, p.Top - 1.5f, 0f), new Vector3(2f * half, 3f, 2f * half)))) return "fremder TC";
            return null;
        }

        private const float NoBuildWarn = 4f;          // metres: warn this early before a foundation reaches a no-build zone or road

        // ---------- snap: menu with the search conditions, search outward from the player, best 3 spots ----------

        private class Snap
        {
            public Vector3 Point;
            public float Height;
            public Quaternion Rotation;
        }

        private class SnapHit
        {
            public Snap Snap;
            public Plan Plan;
            public bool Ok;                           // meets every condition of the menu
            public float Score;                       // lower is better
        }

        private const float SnapStep = 3f;            // spot spacing: one foundation
        private const int SnapTurns = 12;             // rotations tried per spot (every 30 degrees)
        private const int SnapVerify = 4;             // best spots of each ring checked with a full plan
        private const int SnapBatch = 40;             // spot-rotations checked per frame
        private const float SnapApart = 6f;           // the 3 results lie at least this far apart

        // /base snap [metres] and the tool menu: open the snap menu
        private void SnapBuild(BasePlayer player, string text)
        {
            var state = PreviewOf(player);
            if (text != null)
            {
                int radius;
                if (!int.TryParse(text, out radius) || radius < 10 || radius > SnapMax)
                {
                    SendReply(player, "Benutzung: /base snap [10-" + SnapMax + "] (Suchradius in Metern, Standard " + SnapDefault + ")");
                    return;
                }
                state.SnapRadius = radius;
            }
            int mode;
            var fp = HeldFootprint(player, out mode) ?? state.LockedFp;
            if (fp == null) { SendReply(player, "Halt erst das Base-Werkzeug in der Hand (/base load Name)."); return; }
            ShowSnapMenu(player, fp, state);
        }

        private static string JaNein(bool v) => v ? "ja" : "nein";

        private void ShowSnapMenu(BasePlayer player, Footprint fp, PreviewState s)
        {
            s.SnapMenuOpen = s.MenuOpen = true;
            s.MenuFp = fp;
            CuiHelper.DestroyUi(player, MenuUi);
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0.07 0.08 0.1 0.94" }, RectTransform = { AnchorMin = "0.58 0.1", AnchorMax = "0.98 0.9" }, CursorEnabled = true }, "Overlay", MenuUi);
            MenuText(ui, "<b>Snap-Suche: " + fp.Name + "</b>", 15, 0.03f, 0.94f, 0.97f, 0.99f);
            MenuText(ui, "<color=#a8b0b8>Sucht ab deinem Standort nach außen und probiert jede Drehung (alle 30°). Stell ein, was der Platz erfüllen muss:</color>", 10, 0.03f, 0.88f, 0.97f, 0.94f);
            SnapRow(ui, 0, "Im Boden: höchstens " + Mathf.RoundToInt(s.Tolerance * 100f) + " %",
                "Wie viel der Foundation-Flächen im Schnitt in der Erde stecken darf. Mehr = die Base darf tiefer in einen Hang.", "base.tool snapset tol -0.05", "base.tool snapset tol 0.05");
            SnapRow(ui, 1, "Stabilität am Ende: " + (s.SnapStable ? "muss halten" : "egal"),
                "Muss halten = nur Plätze, an denen kein Teil rot ist (nichts zu tief im Boden, nichts blockiert).", "base.tool snapset stable", null);
            SnapRow(ui, 2, "Sandwich erlaubt: " + JaNein(s.Sandwich),
                "Foundation eine halbe Wand tiefer, Halbwände an den Kanten, Decke oben drauf (orange). Zählt als im Boden.", "base.tool snapset sandwich", null);
            SnapRow(ui, 3, "Unterbau (hochbauen) erlaubt: " + JaNein(s.SnapRaise),
                "Gestapelte Foundations unter Teilen, die über tiefem Boden stehen (blau).", "base.tool snapset raise", null);
            SnapRow(ui, 4, "Suchradius: " + s.SnapRadius + " m",
                "So weit um dich herum wird gesucht. Größer = mehr Plätze, dauert länger.", "base.tool snapset radius -10", "base.tool snapset radius 10");
            MenuButton(ui, s.Snapping ? "Suche läuft ..." : "Suche starten", "base.tool snapgo", "0.2 0.45 0.6 1", 0.03f, 0.25f, 0.4f, 0.31f);
            MenuText(ui, s.SnapProgress ?? "", 11, 0.42f, 0.25f, 0.97f, 0.31f);
            var hits = s.SnapHits;
            if (hits == null || hits.Count == 0)
                MenuText(ui, "<color=#a8b0b8>Die besten 3 Plätze erscheinen hier. Mit < und > durchschalten, die Vorschau in der Welt zeigt den gewählten.</color>", 10, 0.03f, 0.13f, 0.97f, 0.23f);
            else
                for (int i = 0; i < hits.Count; i++)
                {
                    var h = hits[i];
                    var plan = h.Plan;
                    string line = (i == s.SnapPick ? "<b>» " : "   ") + (i + 1) + ") " + Dist2D(h.Snap.Point, s.SnapOrigin).ToString("0") + " m, im Boden " + Mathf.RoundToInt(plan.BuriedShare * 100f) + " %, " +
                        plan.Supports.Count(k => k > 0) + " hochgebaut, " + plan.Sandwich.Count(x => x) + " Sandwich, Stabilität " + (plan.BadCount == 0 ? "OK" : "NICHT OK") +
                        (plan.TooDeep > 0 ? ", " + plan.TooDeep + " zu tief" : "") + (h.Ok ? "" : " (erfüllt nicht alles)") + (i == s.SnapPick ? "</b>" : "");
                    MenuText(ui, "<color=" + (h.Ok ? "#70ff70" : "#ffa040") + ">" + line + "</color>", 11, 0.03f, 0.19f - i * 0.04f, 0.97f, 0.23f - i * 0.04f);
                }
            MenuButton(ui, "<", "base.tool snappick -1", Grey, 0.03f, 0.02f, 0.15f, 0.09f);
            MenuButton(ui, ">", "base.tool snappick 1", Grey, 0.17f, 0.02f, 0.29f, 0.09f);
            MenuButton(ui, "Hier bauen", "base.tool build", "0.25 0.55 0.2 1", 0.31f, 0.02f, 0.64f, 0.09f);
            MenuButton(ui, "Schließen", "base.tool close", "0.5 0.2 0.2 1", 0.66f, 0.02f, 0.97f, 0.09f);
            CuiHelper.AddUi(player, ui);
        }

        // one condition: name and value, -/+ or a toggle, one short explanation under it
        private static void SnapRow(CuiElementContainer ui, int row, string label, string help, string minusOrToggle, string plus)
        {
            float top = 0.86f - row * 0.11f;
            MenuText(ui, label, 13, 0.03f, top - 0.05f, 0.62f, top);
            if (plus == null) MenuButton(ui, "umschalten", minusOrToggle, Grey, 0.64f, top - 0.05f, 0.97f, top);
            else
            {
                MenuButton(ui, "-", minusOrToggle, Grey, 0.64f, top - 0.05f, 0.8f, top);
                MenuButton(ui, "+", plus, Grey, 0.81f, top - 0.05f, 0.97f, top);
            }
            MenuText(ui, "<color=#a8b0b8>" + help + "</color>", 10, 0.03f, top - 0.1f, 0.97f, top - 0.05f);
        }

        private void StartSnap(BasePlayer player, PreviewState state)
        {
            int mode;
            var fp = HeldFootprint(player, out mode);
            if (fp == null) { SendReply(player, "Halt das Base-Werkzeug in der Hand, dann \"Suche starten\"."); return; }
            if (state.Snapping) { SendReply(player, "Snap sucht noch ..."); return; }
            Unlock(state);
            state.Snapping = true;
            state.SnapHits = null;
            state.SnapFp = fp;
            state.SnapOrigin = player.transform.position;
            state.SnapProgress = "Suche läuft ...";
            ShowSnapMenu(player, fp, state);
            ServerMgr.Instance.StartCoroutine(SnapRun(player, fp, mode, state));
        }

        private System.Collections.IEnumerator SnapRun(BasePlayer player, Footprint fp, int mode, PreviewState state)
        {
            var search = SnapSearch(player, fp, mode, state);
            while (true)
            {
                bool more;
                try { more = search.MoveNext(); }
                catch (Exception e) { PrintWarning("Snap failed: " + e.Message); more = false; }
                if (!more) break;
                yield return search.Current;
            }
            state.Snapping = false;
            if (player == null || player.IsDestroyed) yield break;
            var hits = state.SnapHits;
            if (hits == null || hits.Count == 0)
            {
                state.SnapProgress = "Kein Platz an Land gefunden (Wasser, No-Build-Zonen).";
                SendReply(player, "Snap: " + state.SnapProgress);
            }
            else
            {
                state.SnapPick = 0;
                ShowSnapHit(player, state);
                int ok = hits.Count(h => h.Ok);
                state.SnapProgress = state.SnapProgress + ", " + ok + " von " + hits.Count + " erfüllen alles";
                SendReply(player, "Snap: " + hits.Count + " Plätze gefunden, " + ok + " erfüllen alles. Die Vorschau zeigt Platz 1; im Menü mit < > wechseln, \"Hier bauen\" baut.");
            }
            if (state.SnapMenuOpen) ShowSnapMenu(player, fp, state);
        }

        // Rings outward from the player, one foundation apart. Each spot is scored with every rotation on the
        // heightmap (fast); at the end of a ring its best SnapVerify spots get a full plan and are checked against
        // the conditions. Stops once 3 spots meet them all, or at the radius.
        // ponytail: 12 rotations and 4 full checks per ring; more of either if good spots get missed
        private System.Collections.IEnumerator SnapSearch(BasePlayer player, Footprint fp, int mode, PreviewState state)
        {
            Vector3 origin = state.SnapOrigin;
            int count = fp.Foundations.Count;
            var grounds = new float[count][];
            var tops = new float[count];
            var spots = new List<Vector3> { origin };
            var ringEnd = new List<int> { 1 };
            for (float r = SnapStep; r <= state.SnapRadius + 0.01f; r += SnapStep)
            {
                int n = Mathf.Max(6, Mathf.RoundToInt(2f * Mathf.PI * r / SnapStep));
                for (int k = 0; k < n; k++)
                {
                    float angle = k * 2f * Mathf.PI / n;
                    spots.Add(origin + new Vector3(Mathf.Cos(angle) * r, 0f, Mathf.Sin(angle) * r));
                }
                ringEnd.Add(spots.Count);
            }
            var hits = new List<SnapHit>();
            var ring = new List<KeyValuePair<float, Snap>>();
            int work = 0, shown = 0, told = 0, ringIndex = 0;
            for (int s = 0; s < spots.Count; s++)
            {
                if (player == null || player.IsDestroyed) yield break;
                var point = spots[s];
                point.y = TerrainMeta.HeightMap.GetHeight(point);
                if (!Physics.CheckSphere(point + Vector3.up, 1.5f, _noBuildMask, QueryTriggerInteraction.Collide))
                    for (int turn = 0; turn < SnapTurns; turn++)
                    {
                        var q = Quaternion.Euler(0f, turn * 360f / SnapTurns, 0f);
                        if (SampleGround(fp, point, q, 0f, true, grounds, tops) == 0)
                        {
                            float height;
                            float score = SnapScore(grounds, tops, state.Tolerance, state.SnapLimit, Dist2D(point, origin), out height);
                            ring.Add(new KeyValuePair<float, Snap>(score, new Snap { Point = point, Height = height, Rotation = q }));
                        }
                        if (++work % SnapBatch == 0) yield return null;
                    }
                int done = s + 1;
                state.SnapProgress = done + "/" + spots.Count + " Plätze geprüft";
                if (done * 20 >= spots.Count * (shown + 1))
                {
                    shown = done * 20 / spots.Count;
                    if (state.SnapMenuOpen) ShowSnapMenu(player, fp, state);
                    else if (done * 4 >= spots.Count * (told + 1)) { told = done * 4 / spots.Count; player.ChatMessage("Snap: " + state.SnapProgress + " ..."); }
                }
                if (done < ringEnd[ringIndex]) continue;
                ringIndex++;
                ring.Sort((x, y) => x.Key.CompareTo(y.Key));
                for (int k = 0; k < ring.Count && k < SnapVerify; k++)
                {
                    var hit = CheckSpot(player, fp, mode, state, ring[k].Value, origin, grounds, tops);
                    if (hit != null) hits.Add(hit);
                    yield return null;
                }
                ring.Clear();
                if (BestSpots(hits).Count(h => h.Ok) >= 3) break;
            }
            state.SnapHits = BestSpots(hits);
        }

        // heightmap score of a spot, lower is better: misfits first, then more underground in total than the
        // tolerance, raised foundations (stacks), the underground share, wall showing above the ground, distance
        private static float SnapScore(float[][] grounds, float[] tops, float tolerance, float limit, float fromAim, out float height)
        {
            int bad;
            float cost;
            height = FootLevels.SnapHeight(grounds, tops, tolerance, limit, out bad, out cost);
            float buried = 0f;
            int raised = 0;
            for (int i = 0; i < tops.Length; i++)
            {
                float top = tops[i] + height;
                buried += FootLevels.Buried(grounds[i], top) / tops.Length;
                if (FootLevels.Supports(grounds[i], top) > 0) raised++;
            }
            return bad * 1000000f + (buried > tolerance + 0.0001f ? 500000f : 0f) + raised * 20000f + buried * 10000f + cost * 1000f + fromAim;
        }

        // a full plan at the spot, checked against the menu's conditions
        private SnapHit CheckSpot(BasePlayer player, Footprint fp, int mode, PreviewState state, Snap snap, Vector3 origin, float[][] grounds, float[] tops)
        {
            SampleGround(fp, snap.Point, snap.Rotation, 0f, false, grounds, tops);
            SnapScore(grounds, tops, state.Tolerance, state.SnapLimit, 0f, out snap.Height);
            var plan = MakePlan(player, fp, mode, state, snap);
            if (plan == null) return null;
            int raised = plan.Supports.Count(k => k > 0), sandwiches = plan.Sandwich.Count(x => x);
            bool ok = plan.BuriedShare <= state.Tolerance + 0.0001f && plan.TooDeep == 0 && (!state.SnapStable || plan.BadCount == 0) && (state.SnapRaise || raised == 0);
            float score = plan.BadCount * 1000f + plan.BuriedShare * 100f + raised * 5f + sandwiches * 2f + Dist2D(snap.Point, origin) * 0.1f;
            return new SnapHit { Snap = snap, Plan = plan, Ok = ok, Score = score };
        }

        // the best 3: spots meeting every condition first, then by score; at least SnapApart from each other
        private static List<SnapHit> BestSpots(List<SnapHit> hits)
        {
            var best = new List<SnapHit>();
            foreach (var h in hits.OrderBy(h => h.Ok ? 0 : 1).ThenBy(h => h.Score))
            {
                if (best.Any(b => Dist2D(b.Snap.Point, h.Snap.Point) < SnapApart)) continue;
                best.Add(h);
                if (best.Count == 3) break;
            }
            return best;
        }

        private void PickSnap(BasePlayer player, PreviewState s, int delta)
        {
            var hits = s.SnapHits;
            if (hits == null || hits.Count == 0 || s.SnapFp == null) return;
            s.SnapPick = ((s.SnapPick + delta) % hits.Count + hits.Count) % hits.Count;
            ShowSnapHit(player, s);
            ShowSnapMenu(player, s.SnapFp, s);
        }

        // the chosen spot as the locked preview, with a line from where the search started
        private static void ShowSnapHit(BasePlayer player, PreviewState s)
        {
            var h = s.SnapHits[s.SnapPick];
            Lock(s, s.SnapFp, h.Plan);
            Line(player, 6f, Cyan, s.SnapOrigin + Vector3.up * 0.3f, h.Snap.Point + Vector3.up * 0.3f);
            Sphere(player, 6f, Cyan, h.Snap.Point + Vector3.up * 0.3f, 0.6f);
        }

        private void SetTolerance(BasePlayer player, string text)
        {
            float percent;
            if (!float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out percent) || percent < 0f || percent > 100f)
            {
                SendReply(player, "Benutzung: /base tol 0-100 (wie viel % der Oberfläche einer Foundation im Boden sein darf)");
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

        private const string MenuUi = "base.tool";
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

        // /base lock and the menu button: lock the current preview where it is, or release a locked one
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
            if (fp == null) { SendReply(player, "Halt erst das Base-Werkzeug in der Hand (/base load Name)."); return; }
            var plan = MakePlan(player, fp, mode, state, null);
            if (plan == null) { SendReply(player, "Schau auf den Boden (max. " + AimRange + " m)."); return; }
            Lock(state, fp, plan);
            SendReply(player, "Gesperrt: die Vorschau bleibt hier, auch ohne Werkzeug. Linksklick mit Werkzeug oder Menü \"Bauen\" baut, /base lock löst.");
        }

        private static void DrawLocked(BasePlayer player, PreviewState state, float duration)
        {
            var plan = state.Locked;
            DrawPlan(player, state.LockedFp, plan, duration);
            ShowHud(player, state, "<b>" + state.LockedFp.Name + "</b>  <color=#4de6ff>GESPERRT</color>  im Boden max. " + Mathf.RoundToInt(state.Tolerance * 100f) + "%\n" +
                (plan.BadCount > 0 ? plan.BadCount + " rot: " + ReasonSummary(plan) : "alles passt") + ObstacleText(plan) +
                "\nLinksklick mit Werkzeug / Menü Bauen = bauen,  /base lock = lösen\n" + Legend);
        }

        private const string HudUi = "BaseHud";
        private const string Legend = "<color=#40ff40>grün</color> Grundebene  <color=#ffee20>gelb</color> 1 Stufe  <color=#40a0ff>blau</color> hochgebaut (Unterbau) / 2+ Stufen  <color=#ff8000>orange</color> Sandwich  <color=#ff3020>rot</color> Problem  <color=#ffee20>gelber Ring</color> wird weggeräumt";

        private static string ObstacleText(Plan plan)
        {
            int raised = plan.Supports != null ? plan.Supports.Count(k => k > 0) : 0;
            int sandwiches = plan.Sandwich != null ? plan.Sandwich.Count(x => x) : 0;
            return (raised > 0 ? ",  <color=#40a0ff>" + raised + " hochgebaut</color>" : "") +
                (sandwiches > 0 ? ",  <color=#ff8000>" + sandwiches + " Sandwich</color>" : "") +
                (plan.Obstacles.Count > 0 ? ",  <color=#ffee20>" + plan.Obstacles.Count + " Hindernisse werden weggeräumt</color>" : "") +
                (plan.Near > 0 ? "\n<color=#ff8000>Achtung: " + plan.Near + " Foundations unter " + NoBuildWarn + " m an No-Build-Zone/Straße</color>" : "");
        }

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
            s.SnapMenuOpen = false;
            s.MenuOpen = true;
            s.MenuFp = fp;
            s.MenuMode = mode;
            CuiHelper.DestroyUi(player, MenuUi);
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0.07 0.08 0.1 0.94" }, RectTransform = { AnchorMin = "0.74 0.2", AnchorMax = "0.98 0.72" }, CursorEnabled = true }, "Overlay", MenuUi);
            MenuText(ui, "<b>Base: " + fp.Name + "</b>", 15, 0.03f, 0.9f, 0.97f, 0.98f);
            MenuText(ui, string.Format("Drehung {0:0}°  seitlich {1:0.0} m  vor {2:0.0} m  Höhe {3:0.00} m", s.Turn, s.Right, s.Forward, s.Raise), 11, 0.03f, 0.83f, 0.97f, 0.9f);

            MenuText(ui, "Modus", 12, 0.03f, 0.75f, 0.25f, 0.81f);
            for (int m = 1; m <= 3; m++)
                MenuButton(ui, m.ToString(), "base.tool mode " + m, m == mode ? "0.25 0.55 0.2 1" : Grey, 0.27f + (m - 1) * 0.24f, 0.75f, 0.49f + (m - 1) * 0.24f, 0.81f);

            MenuText(ui, "Drehen", 12, 0.03f, 0.67f, 0.25f, 0.73f);
            MenuButton(ui, "-45°", "base.tool turn -45", Grey, 0.27f, 0.67f, 0.44f, 0.73f);
            MenuButton(ui, "-5°", "base.tool turn -5", Grey, 0.45f, 0.67f, 0.62f, 0.73f);
            MenuButton(ui, "+5°", "base.tool turn 5", Grey, 0.63f, 0.67f, 0.8f, 0.73f);
            MenuButton(ui, "+45°", "base.tool turn 45", Grey, 0.81f, 0.67f, 0.97f, 0.73f);

            MenuText(ui, "Schieben", 12, 0.03f, 0.52f, 0.25f, 0.65f);
            MenuButton(ui, "vor", "base.tool move 0 " + F(NudgeMove), Grey, 0.45f, 0.59f, 0.79f, 0.65f);
            MenuButton(ui, "links", "base.tool move " + F(-NudgeMove) + " 0", Grey, 0.27f, 0.52f, 0.44f, 0.58f);
            MenuButton(ui, "zurück", "base.tool move 0 " + F(-NudgeMove), Grey, 0.45f, 0.52f, 0.79f, 0.58f);
            MenuButton(ui, "rechts", "base.tool move " + F(NudgeMove) + " 0", Grey, 0.8f, 0.52f, 0.97f, 0.58f);

            MenuText(ui, "Höhe", 12, 0.03f, 0.44f, 0.25f, 0.5f);
            MenuButton(ui, "höher", "base.tool height " + F(RaiseStep), Grey, 0.27f, 0.44f, 0.61f, 0.5f);
            MenuButton(ui, "tiefer", "base.tool height " + F(-RaiseStep), Grey, 0.63f, 0.44f, 0.97f, 0.5f);

            MenuText(ui, "Im Boden " + Mathf.RoundToInt(s.Tolerance * 100f) + "%", 12, 0.03f, 0.36f, 0.25f, 0.42f);
            MenuButton(ui, "-10%", "base.tool tol -0.1", Grey, 0.27f, 0.36f, 0.61f, 0.42f);
            MenuButton(ui, "+10%", "base.tool tol 0.1", Grey, 0.63f, 0.36f, 0.97f, 0.42f);

            MenuButton(ui, "Snap-Suche: besten Platz finden ...", "base.tool snap", "0.2 0.45 0.6 1", 0.03f, 0.25f, 0.97f, 0.32f);
            MenuButton(ui, s.Locked != null ? "Gesperrt bauen" : "Hier bauen", "base.tool build", "0.25 0.55 0.2 1", 0.03f, 0.14f, 0.49f, 0.22f);
            MenuButton(ui, s.Locked != null ? "Lock: AN (lösen)" : "Lock: aus", "base.tool lock", s.Locked != null ? "0.2 0.5 0.65 1" : Grey, 0.51f, 0.14f, 0.97f, 0.22f);
            MenuButton(ui, "Zurücksetzen", "base.tool reset", Grey, 0.03f, 0.03f, 0.32f, 0.11f);
            MenuButton(ui, "Hindernisse entfernen: " + (s.Clear ? "AN" : "aus"), "base.tool clear", s.Clear ? "0.6 0.35 0.05 1" : Grey, 0.34f, 0.03f, 0.71f, 0.11f);
            MenuButton(ui, "Schließen", "base.tool close", "0.5 0.2 0.2 1", 0.73f, 0.03f, 0.97f, 0.11f);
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

        [ConsoleCommand("base.tool")]
        private void CcMenu(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null || !player.IsAdmin) return;
            int mode;
            var fp = HeldFootprint(player, out mode);
            bool held = fp != null;
            var s = PreviewOf(player);
            // the menu keeps working on its base when the tool left the hand (a mouse wheel turn while clicking it)
            if (fp == null) { fp = s.LockedFp ?? s.MenuFp; mode = s.MenuMode; }
            string action = arg.GetString(0, "close").ToLowerInvariant();
            if (fp == null || action == "close") { s.SnapMenuOpen = s.MenuOpen = false; CuiHelper.DestroyUi(player, MenuUi); return; }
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
                case "reset": s.Raise = s.Turn = s.Right = s.Forward = 0f; break;
                case "clear":
                    s.Clear = !s.Clear;
                    if (s.Locked != null) { s.Locked.Obstacles.Clear(); if (s.Clear) FindObstacles(s.LockedFp, s.Locked); }
                    break;
                case "build": s.SnapMenuOpen = s.MenuOpen = false; CuiHelper.DestroyUi(player, MenuUi); Place(player, fp, mode, s); return;
                case "snap": SnapBuild(player, null); return;
                case "snapgo": StartSnap(player, s); return;
                case "snappick": PickSnap(player, s, arg.GetInt(1, 1)); return;
                case "snapset":
                    switch (arg.GetString(1, ""))
                    {
                        case "tol": s.Tolerance = Mathf.Clamp01(Mathf.Round((s.Tolerance + ArgFloat(arg, 2)) * 100f) / 100f); break;
                        case "stable": s.SnapStable = !s.SnapStable; break;
                        case "sandwich": s.Sandwich = !s.Sandwich; break;
                        case "raise": s.SnapRaise = !s.SnapRaise; break;
                        case "radius": s.SnapRadius = Mathf.Clamp(s.SnapRadius + arg.GetInt(2, 0), 10, SnapMax); break;
                    }
                    s.LastKey = null;
                    ShowSnapMenu(player, fp, s);
                    return;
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
                int under = plan.Supports != null ? plan.Supports[i] : 0;
                bool sandwich = plan.Sandwich != null && plan.Sandwich[i];
                Color colour = plan.Bad[i] ? Red : sandwich ? Orange : under > 0 ? Blue : off == 0 ? Green : off == 1 ? Yellow : Blue;
                int glow = plan.Bad[i] ? 2 : under > 0 || off == 1 ? 1 : 0;
                DrawFoundation(player, plan.Positions[i], plan.Rotations[i], p.Corners, p.Top, colour, duration, glow);
                // lines turn black at distance on the client, text keeps its colour: a coloured marker on every
                // foundation (level step or "OK"), red ones get their reason instead
                int step = plan.Levels[i] - main;
                string mark = plan.Bad[i] ? (labels++ < MaxReasonLabels ? plan.Why[i] : "X")
                    : sandwich ? "Sandwich (Unterbau)" : under > 0 ? "+" + under + " Unterbau" : plan.Sunk != null && plan.Sunk[i] ? "versenkt" : step == 0 ? "OK" : (step > 0 ? "+" : "") + step;
                player.SendConsoleCommand("ddraw.text", duration, colour, plan.Positions[i] + Vector3.up * (p.Top + 0.3f), "<size=18><b>" + mark + "</b></size>");
            }
            foreach (var e in plan.Obstacles)
            {
                if (e == null || e.IsDestroyed) continue;
                // a plain yellow ring on the ground around it: it will be cleared, no text
                Vector3 at = e.transform.position + Vector3.up * 0.3f;
                for (int k = 0; k < 12; k++)
                    Line(player, duration, Yellow, at + Quaternion.Euler(0f, k * 30f, 0f) * Vector3.forward * 1.2f, at + Quaternion.Euler(0f, (k + 1) * 30f, 0f) * Vector3.forward * 1.2f);
            }
        }

        private static void Line(BasePlayer player, float duration, Color colour, Vector3 a, Vector3 b)
        {
            player.SendConsoleCommand("ddraw.line", duration, Glow(colour), a, b);
        }

        // ddraw lines and spheres are shaded by the world's fog and light, so plain colours fade to black a few metres away
        // (ddraw text is drawn as overlay and keeps its colour). Over-bright HDR values stay coloured after that darkening.
        // ponytail: factor picked without a client test; raise it if the box still darkens far away.
        private const float GlowFactor = 6f;
        private static Color Glow(Color c) => new Color(c.r * GlowFactor, c.g * GlowFactor, c.b * GlowFactor, 1f);

        private static void Sphere(BasePlayer player, float duration, Color colour, Vector3 at, float radius)
        {
            player.SendConsoleCommand("ddraw.sphere", duration, Glow(colour), at, radius);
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

            // A rigid base on one height: no foundation that carries something (walls, floors, deployables on it)
            // goes deeper into the ground than the tolerance; foundations that carry nothing may sink. Low ground
            // under the rest is filled with stacked foundations, so nothing is ever rejected as floating.
            public static float BaseHeight(float[][] grounds, float[] tops, float tolerance, bool[] sinkable)
            {
                float h = float.MinValue;
                for (int i = 0; i < tops.Length; i++)
                    if (!sinkable[i]) h = System.Math.Max(h, LowestTop(grounds[i], tolerance) - tops[i]);
                if (h > float.MinValue) return h;
                int bad;
                float cost;
                return CommonHeight(grounds, tops, tolerance, out bad, out cost);
            }

            public const float SupportStep = 2.5f;     // stacked foundations under a high one overlap a bit

            // foundations to stack under one whose top is at top (0 = it reaches the ground itself)
            public static int Supports(float[] ground, float top)
            {
                float excess = FloatExcess(ground, top);
                return excess > 0f ? (int)System.Math.Ceiling(excess / SupportStep - 0.0001f) : 0;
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

    // <baseraid> pure raid-path logic + plan PNG, no game types (only System, System.Collections.Generic,
    // fully qualified System.IO / System.IO.Compression). Paste nested inside the plugin class.
    // tools/test-baseraid.ps1 wraps this file in a class and compiles it on its own.
    public static class BaseRaid
    {
        public class Part
        {
            public string Short;      // short prefab name
            public int Grade = -1;    // building blocks: 0 twig, 1 wood, 2 stone, 3 metal, 4 armored; else -1
            public double X, Y, Z;    // world pivot. Floor-likes: Y = walking surface. Wall-likes: Y = wall bottom
            public double[] Poly;     // floor-likes: corner x,z pairs
            public double Ax, Az, Bx, Bz; // wall-likes: bottom end points (x,z)
            public double SoftX, SoftZ;   // walls: unit vector to the soft side, 0,0 = unknown
        }
        public enum Tool { Rocket, C4, Satchel, ExploAmmo, Cheapest }
        public class Step { public int Part; public string Label; public Dictionary<string, int> Use = new Dictionary<string, int>(); public int Sulfur; }
        public class Result { public bool Ok; public string Error; public int Sulfur; public Dictionary<string, int> Total = new Dictionary<string, int>(); public List<Step> Steps = new List<Step>(); }

        // ---- explosive data: index 0 rocket, 1 C4, 2 satchel, 3 explosive 5.56 ----
        static readonly string[] Keys = { "rocket", "c4", "satchel", "explo" };
        static readonly int[] SulfurPer = { 1400, 2200, 480, 25 };
        static readonly string[] One = { "Rakete", "C4", "Satchel", "Explo-Muni" };
        static readonly string[] Many = { "Raketen", "C4", "Satchels", "Explo-Muni" };

        // hits needed per building grade (walls, floors, foundations of one grade share numbers)
        static readonly int[][] GradeHits =
        {
            new[] { 1, 1, 1, 5 },       // twig
            new[] { 2, 1, 3, 49 },      // wood
            new[] { 4, 2, 10, 185 },    // stone
            new[] { 8, 4, 23, 400 },    // sheet metal
            new[] { 15, 8, 46, 799 },   // armored
        };
        static readonly int[] WoodDoor = { 1, 1, 2, 19 }, SheetDoor = { 2, 1, 4, 63 }, Garage = { 3, 2, 9, 150 }, ArmorDoor = { 4, 2, 12, 200 };

        // inserts: hits and German name. Doors/garage/hatch from the brief; window/frame inserts are estimates (rustlabs unreachable)
        static readonly Dictionary<string, KeyValuePair<string, int[]>> Inserts = new Dictionary<string, KeyValuePair<string, int[]>>
        {
            { "door.hinged.wood", P("Holztür", WoodDoor) },
            { "door.hinged.metal", P("Blechtür", SheetDoor) },
            { "door.hinged.toptier", P("Panzertür", ArmorDoor) },
            { "door.double.hinged.wood", P("Holz-Doppeltür", WoodDoor) },
            { "door.double.hinged.metal", P("Blech-Doppeltür", SheetDoor) },
            { "door.double.hinged.toptier", P("Panzer-Doppeltür", ArmorDoor) },
            { "wall.frame.garagedoor", P("Garagentor", Garage) },
            { "floor.ladder.hatch", P("Leiterluke", SheetDoor) },
            { "floor.triangle.ladder.hatch", P("Leiterluke", SheetDoor) },
            { "floor.grill", P("Bodengitter", SheetDoor) },
            { "floor.triangle.grill", P("Bodengitter", SheetDoor) },
            { "wall.window.bars.wood", P("Holzgitter", WoodDoor) },
            { "wall.window.bars.metal", P("Metallgitter", SheetDoor) },
            { "wall.window.bars.toptier", P("Verstärktes Fenster", SheetDoor) },
            { "wall.window.glass.reinforced", P("Glasfenster", SheetDoor) },
            { "shutter.wood.a", P("Fensterladen", WoodDoor) },
            { "shutter.metal.embrasure.a", P("Schießscharte", SheetDoor) },
            { "shutter.metal.embrasure.b", P("Schießscharte", SheetDoor) },
            { "wall.frame.shopfront", P("Ladenfront", WoodDoor) },
            { "wall.frame.shopfront.metal", P("Metall-Ladenfront", Garage) },
            { "wall.frame.cell", P("Zellenwand", SheetDoor) },
            { "wall.frame.cell.gate", P("Zellentür", SheetDoor) },
            { "wall.frame.fence", P("Maschendrahtzaun", SheetDoor) },
            { "wall.frame.fence.gate", P("Maschendrahttor", SheetDoor) },
            { "wall.frame.netting", P("Netz", GradeHits[0]) },
        };
        static KeyValuePair<string, int[]> P(string n, int[] h) { return new KeyValuePair<string, int[]>(n, h); }

        static readonly HashSet<string> FloorKinds = new HashSet<string> { "foundation", "foundation.triangle", "floor", "floor.triangle", "floor.frame", "floor.triangle.frame", "roof", "roof.triangle" };
        static readonly HashSet<string> WallKinds = new HashSet<string> { "wall", "wall.half", "wall.low", "wall.doorway", "wall.window", "wall.frame" };
        static readonly string[] GradeName = { "Zweig", "Holz", "Stein", "Metall", "Panzer" };

        static bool IsFrame(string s) { return s == "floor.frame" || s == "floor.triangle.frame"; }
        static bool IsOpening(string s) { return s == "wall.doorway" || s == "wall.window" || s == "wall.frame"; }

        // which host an insert snaps to: a wall kind, "floor" for floor frames, null = not an insert
        static string Host(string s)
        {
            if (s.StartsWith("door.hinged.")) return "wall.doorway";
            if (s.StartsWith("door.double.hinged.") || s.StartsWith("wall.frame.")) return "wall.frame";
            if (s.StartsWith("wall.window.") || s.StartsWith("shutter.")) return "wall.window";
            if (s.Contains("ladder.hatch") || s.StartsWith("floor.grill") || s.StartsWith("floor.triangle.grill")) return "floor";
            return null;
        }

        static int G(Part p) { return Math.Max(0, Math.Min(4, p.Grade)); }

        static int[] Hits(Part p)
        {
            if (FloorKinds.Contains(p.Short) || WallKinds.Contains(p.Short)) return GradeHits[G(p)];
            KeyValuePair<string, int[]> e;
            if (Inserts.TryGetValue(p.Short, out e)) return e.Value;
            if (p.Short.Contains("toptier")) return ArmorDoor;
            if (p.Short.Contains("wood")) return WoodDoor;
            return SheetDoor;
        }

        static string Name(Part p)
        {
            KeyValuePair<string, int[]> e;
            if (Inserts.TryGetValue(p.Short, out e)) return e.Key;
            string k;
            switch (p.Short)
            {
                case "wall": case "wall.half": case "wall.low": k = "wand"; break;
                case "wall.doorway": k = "türrahmen"; break;
                case "wall.window": k = "fensterwand"; break;
                case "wall.frame": k = "wandrahmen"; break;
                case "foundation": case "foundation.triangle": k = "fundament"; break;
                case "floor": case "floor.triangle": k = "boden"; break;
                case "floor.frame": case "floor.triangle.frame": k = "bodenrahmen"; break;
                case "roof": case "roof.triangle": k = "dach"; break;
                default: return p.Short;
            }
            return GradeName[G(p)] + k;
        }

        // cheapest way to destroy one barrier with the allowed tools
        static Step Hit(IList<Part> parts, int idx, Tool tool, bool melee)
        {
            Part p = parts[idx];
            var s = new Step { Part = idx };
            if (melee && tool == Tool.Cheapest)
            {
                s.Use["melee"] = 1;
                s.Label = Name(p) + ": Nahkampf (Softside)";
                return s;
            }
            int[] n = Hits(p);
            int[] best = new int[4];
            if (tool != Tool.Cheapest) best[(int)tool] = n[(int)tool];
            else
            {
                // each hit is a 1/count share of the barrier; try every rocket/C4/satchel combo, fill the rest with explo
                int bestCost = int.MaxValue;
                for (int r = 0; r <= n[0]; r++)
                    for (int c = 0; c <= n[1]; c++)
                        for (int sa = 0; sa <= n[2]; sa++)
                        {
                            double share = (double)r / n[0] + (double)c / n[1] + (double)sa / n[2];
                            int e = share >= 1 - 1e-9 ? 0 : (int)Math.Ceiling((1 - share) * n[3] - 1e-9);
                            int cost = r * SulfurPer[0] + c * SulfurPer[1] + sa * SulfurPer[2] + e * SulfurPer[3];
                            if (cost < bestCost) { bestCost = cost; best = new[] { r, c, sa, e }; }
                        }
            }
            var text = new List<string>();
            for (int t = 0; t < 4; t++)
            {
                if (best[t] == 0) continue;
                s.Use[Keys[t]] = best[t];
                s.Sulfur += best[t] * SulfurPer[t];
                text.Add(best[t] + " " + (best[t] == 1 ? One[t] : Many[t]));
            }
            s.Label = Name(p) + ": " + string.Join(" + ", text.ToArray());
            return s;
        }

        // ---- geometry model shared by Solve and PlanPng ----
        class Edge { public double Ax, Az, Bx, Bz, Y; public int L = -1, R = -1; public List<int> Walls = new List<int>(); }
        class Model
        {
            public List<int> Cells = new List<int>();          // cell -> floor-like part index
            public List<double[]> Center = new List<double[]>(); // cell -> centroid x,z
            public List<List<int>> CellEdges = new List<List<int>>();
            public List<Edge> Edges = new List<Edge>();
            public Dictionary<long, List<int>> Grid = new Dictionary<long, List<int>>();
            public Dictionary<int, List<int>> Ins = new Dictionary<int, List<int>>(); // host part -> insert parts
            public Dictionary<int, int> WallEdge = new Dictionary<int, int>();
            public List<int> Tcs = new List<int>();
        }

        const double Tol = 0.25, Level = 3.0;

        static long Key(long x, long y, long z) { return (x + 100000) * 4000000000L + (y + 1000) * 2000000 + (z + 100000); }

        static bool Near(double ax, double az, double bx, double bz) { return Math.Abs(ax - bx) < Tol && Math.Abs(az - bz) < Tol; }

        static int FindEdge(Model m, double y, double ax, double az, double bx, double bz)
        {
            long gx = (long)Math.Round((ax + bx) / 2), gy = (long)Math.Round(y / Level), gz = (long)Math.Round((az + bz) / 2);
            for (long dx = -1; dx <= 1; dx++)
                for (long dy = -1; dy <= 1; dy++)
                    for (long dz = -1; dz <= 1; dz++)
                    {
                        List<int> list;
                        if (!m.Grid.TryGetValue(Key(gx + dx, gy + dy, gz + dz), out list)) continue;
                        foreach (int i in list)
                        {
                            Edge e = m.Edges[i];
                            if (Math.Abs(e.Y - y) > 0.3) continue;
                            if ((Near(e.Ax, e.Az, ax, az) && Near(e.Bx, e.Bz, bx, bz)) || (Near(e.Ax, e.Az, bx, bz) && Near(e.Bx, e.Bz, ax, az))) return i;
                        }
                    }
            return -1;
        }

        // which side of the edge line a point is on (sign only)
        static double Side(Edge e, double[] p) { return Math.Sign((e.Bx - e.Ax) * (p[1] - e.Az) - (e.Bz - e.Az) * (p[0] - e.Ax)); }

        // all edges on the line a-b with a height in ylo..yhi, closest to ylo first
        static List<int> FindEdges(Model m, double ylo, double yhi, double ax, double az, double bx, double bz)
        {
            var found = new List<int>();
            long gx = (long)Math.Round((ax + bx) / 2), gz = (long)Math.Round((az + bz) / 2);
            for (long gy = (long)Math.Floor(ylo / Level) - 1; gy <= (long)Math.Ceiling(yhi / Level) + 1; gy++)
                for (long dx = -1; dx <= 1; dx++)
                    for (long dz = -1; dz <= 1; dz++)
                    {
                        List<int> list;
                        if (!m.Grid.TryGetValue(Key(gx + dx, gy, gz + dz), out list)) continue;
                        foreach (int i in list)
                        {
                            Edge e = m.Edges[i];
                            if (e.Y < ylo || e.Y > yhi || found.Contains(i)) continue;
                            if ((Near(e.Ax, e.Az, ax, az) && Near(e.Bx, e.Bz, bx, bz)) || (Near(e.Ax, e.Az, bx, bz) && Near(e.Bx, e.Bz, ax, az))) found.Add(i);
                        }
                    }
            found.Sort((x, y) => m.Edges[x].Y.CompareTo(m.Edges[y].Y));
            return found;
        }

        static Model Build(IList<Part> parts)
        {
            var m = new Model();
            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p.Short == null) continue;
                if (p.Short.StartsWith("cupboard.tool")) m.Tcs.Add(i);
                if (!FloorKinds.Contains(p.Short) || p.Poly == null || p.Poly.Length < 6) continue;
                int c = m.Cells.Count, k = p.Poly.Length / 2;
                double cx = 0, cz = 0;
                for (int j = 0; j < k; j++) { cx += p.Poly[2 * j] / k; cz += p.Poly[2 * j + 1] / k; }
                m.Cells.Add(i);
                m.Center.Add(new[] { cx, cz });
                var mine = new List<int>();
                for (int j = 0; j < k; j++)
                {
                    double ax = p.Poly[2 * j], az = p.Poly[2 * j + 1], bx = p.Poly[(2 * j + 2) % (2 * k)], bz = p.Poly[(2 * j + 3) % (2 * k)];
                    int e = FindEdge(m, p.Y, ax, az, bx, bz);
                    if (e < 0)
                    {
                        e = m.Edges.Count;
                        m.Edges.Add(new Edge { Ax = ax, Az = az, Bx = bx, Bz = bz, Y = p.Y, L = c });
                        long key = Key((long)Math.Round((ax + bx) / 2), (long)Math.Round(p.Y / Level), (long)Math.Round((az + bz) / 2));
                        List<int> list;
                        if (!m.Grid.TryGetValue(key, out list)) m.Grid[key] = list = new List<int>();
                        list.Add(e);
                    }
                    else if (m.Edges[e].R < 0 && m.Edges[e].L != c) m.Edges[e].R = c;
                    mine.Add(e);
                }
                m.CellEdges.Add(mine);
            }
            // a wall blocks every floor edge on its line from its bottom up to 2 m higher (half-height floors too)
            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p.Short == null || !WallKinds.Contains(p.Short)) continue;
                var found = FindEdges(m, p.Y - 0.3, p.Y + 2.0, p.Ax, p.Az, p.Bx, p.Bz);
                if (found.Count == 0) continue; // wall with no floor next to it: not part of any cell
                foreach (int e in found) m.Edges[e].Walls.Add(i);
                m.WallEdge[i] = found[0];
            }
            // open edges of floors at different heights on the same line (a half step) lead into each other, not outside
            for (int a = 0; a < m.Edges.Count; a++)
            {
                Edge ea = m.Edges[a];
                if (ea.R >= 0) continue;
                foreach (int b in FindEdges(m, ea.Y - 1.6, ea.Y + 1.6, ea.Ax, ea.Az, ea.Bx, ea.Bz))
                {
                    Edge eb = m.Edges[b];
                    if (b == a || eb.R >= 0 || eb.L == ea.L) continue;
                    if (Side(ea, m.Center[ea.L]) * Side(ea, m.Center[eb.L]) >= 0) continue; // stacked, not side by side
                    ea.R = eb.L; eb.R = ea.L;
                    foreach (int w in eb.Walls) if (!ea.Walls.Contains(w)) ea.Walls.Add(w);
                    eb.Walls = new List<int>(ea.Walls);
                    break;
                }
            }
            // inserts snap to the nearest matching host on the same level (< 1.6 m)
            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                string host = p.Short == null ? null : Host(p.Short);
                if (host == null) continue;
                int best = -1;
                double bestD = 1.6;
                if (host == "floor")
                {
                    foreach (int c in m.Cells)
                    {
                        Part f = parts[c];
                        if (!IsFrame(f.Short) || Math.Abs(f.Y - p.Y) > 0.5) continue;
                        double d = Math.Min(Dist(f.X, f.Z, p.X, p.Z), Dist(Centroid(f, 0), Centroid(f, 1), p.X, p.Z));
                        if (d < bestD) { bestD = d; best = c; }
                    }
                }
                else
                {
                    foreach (int w in m.WallEdge.Keys)
                    {
                        Part f = parts[w];
                        double dy = p.Y - f.Y;
                        if (f.Short != host || dy < -0.5 || dy > 2.5) continue;
                        double d = Dist((f.Ax + f.Bx) / 2, (f.Az + f.Bz) / 2, p.X, p.Z);
                        if (d < bestD) { bestD = d; best = w; }
                    }
                }
                if (best < 0) continue;
                List<int> list;
                if (!m.Ins.TryGetValue(best, out list)) m.Ins[best] = list = new List<int>();
                list.Add(i);
            }
            return m;
        }

        static double Dist(double ax, double az, double bx, double bz) { return Math.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz)); }

        static double Centroid(Part p, int axis)
        {
            double s = 0;
            int k = p.Poly.Length / 2;
            for (int j = 0; j < k; j++) s += p.Poly[2 * j + axis];
            return s / k;
        }

        static bool Inside(double[] poly, double x, double z)
        {
            bool inside = false;
            int k = poly.Length / 2;
            for (int i = 0, j = k - 1; i < k; j = i++)
            {
                double xi = poly[2 * i], zi = poly[2 * i + 1], xj = poly[2 * j], zj = poly[2 * j + 1];
                if ((zi > z) != (zj > z) && x < (xj - xi) * (z - zi) / (zj - zi) + xi) inside = !inside;
            }
            return inside;
        }

        // ---- solver ----
        class Link { public int To, Edge = -1, Floor = -1; public bool Up; public double Px, Pz; }

        public static Result Solve(IList<Part> parts, Tool tool)
        {
            var res = new Result();
            Model m = Build(parts);
            int n = m.Cells.Count;

            // target cells: the cell holding a TC pivot
            var target = new bool[n + 1];
            bool anyTc = false;
            foreach (int t in m.Tcs)
            {
                Part tc = parts[t];
                for (int c = 0; c < n; c++)
                {
                    Part f = parts[m.Cells[c]];
                    if (tc.Y >= f.Y - 0.3 && tc.Y <= f.Y + 2.5 && Inside(f.Poly, tc.X, tc.Z)) { target[c + 1] = true; anyTc = true; break; }
                }
            }
            if (!anyTc) { res.Error = "Kein TC"; return res; }

            // node 0 = outside, node c+1 = cell c
            var adj = new List<Link>[n + 1];
            for (int i = 0; i <= n; i++) adj[i] = new List<Link>();
            for (int c = 0; c < n; c++)
            {
                double cx = m.Center[c][0], cz = m.Center[c][1];
                foreach (int ei in m.CellEdges[c])
                {
                    Edge e = m.Edges[ei];
                    int other = e.L == c ? e.R : e.L;
                    adj[c + 1].Add(new Link { To = other + 1, Edge = ei, Px = cx, Pz = cz });
                    if (other < 0) // attacker stands outside: mirror the cell centre across the edge
                        adj[0].Add(new Link { To = c + 1, Edge = ei, Px = e.Ax + e.Bx - cx, Pz = e.Az + e.Bz - cz });
                }
                // the ceiling: lowest floor-like piece over this cell, 0.5 to 4.6 m up (a half wall stack is 4.5 m), any shape
                // ponytail: O(cells^2) scan, fine for a few thousand cells; use the edge grid if bases get bigger
                Part f = parts[m.Cells[c]];
                int above = -1;
                for (int u = 0; u < n; u++)
                {
                    Part g = parts[m.Cells[u]];
                    double dy = g.Y - f.Y;
                    if (dy < 0.5 || dy > 4.6 || (above >= 0 && g.Y >= parts[m.Cells[above]].Y)) continue;
                    if (Inside(g.Poly, cx, cz) || Inside(f.Poly, m.Center[u][0], m.Center[u][1])) above = u;
                }
                if (above < 0) { adj[c + 1].Add(new Link { To = 0 }); adj[0].Add(new Link { To = c + 1 }); } // open roof
                else if (!parts[m.Cells[above]].Short.StartsWith("foundation"))
                {
                    adj[c + 1].Add(new Link { To = above + 1, Floor = m.Cells[above], Up = true });
                    adj[above + 1].Add(new Link { To = c + 1, Floor = m.Cells[above] });
                }
            }

            // Dijkstra on sulfur from outside to any TC cell
            var dist = new long[n + 1];
            var prev = new int[n + 1];
            var how = new List<Step>[n + 1];
            for (int i = 0; i <= n; i++) { dist[i] = long.MaxValue; prev[i] = -1; }
            dist[0] = 0;
            var queue = new SortedSet<long> { 0 };
            int goal = -1;
            while (queue.Count > 0)
            {
                long top = queue.Min;
                queue.Remove(top);
                int u = (int)(top & 0xFFFFF);
                if ((top >> 20) != dist[u]) continue;
                if (target[u]) { goal = u; break; }
                foreach (Link l in adj[u])
                {
                    var steps = Cross(parts, m, l, tool);
                    long d = dist[u];
                    foreach (Step s in steps) d += s.Sulfur;
                    if (d >= dist[l.To]) continue;
                    dist[l.To] = d;
                    prev[l.To] = u;
                    how[l.To] = steps;
                    queue.Add((d << 20) + l.To);
                }
            }
            if (goal < 0) { res.Error = "Kein Weg zum TC"; return res; }

            var path = new List<List<Step>>();
            for (int v = goal; v != 0; v = prev[v]) path.Add(how[v]);
            path.Reverse();
            foreach (var list in path)
                foreach (Step s in list)
                {
                    res.Steps.Add(s);
                    res.Sulfur += s.Sulfur;
                    foreach (var kv in s.Use)
                    {
                        int have;
                        res.Total.TryGetValue(kv.Key, out have);
                        res.Total[kv.Key] = have + kv.Value;
                    }
                }
            // floor of every step for the step list (inserts count on their wall or floor frame)
            var levels = Levels(parts, m);
            foreach (Step s in res.Steps) s.Label = "E" + (LevelOf(levels, parts[HostOf(m, s.Part)].Y) + 1) + " " + s.Label;
            res.Ok = true;
            return res;
        }

        static int Sum(List<Step> steps) { int s = 0; foreach (Step x in steps) s += x.Sulfur; return s; }

        // what must be destroyed to take one link
        static List<Step> Cross(IList<Part> parts, Model m, Link l, Tool tool)
        {
            var steps = new List<Step>();
            if (l.Edge >= 0)
            {
                Edge e = m.Edges[l.Edge];
                foreach (int w in e.Walls)
                {
                    Part p = parts[w];
                    if (p.Short == "wall.half" || p.Short == "wall.low") continue; // climbable
                    double mx = (p.Ax + p.Bx) / 2, mz = (p.Az + p.Bz) / 2;
                    bool soft = (l.Px - mx) * p.SoftX + (l.Pz - mz) * p.SoftZ > 1e-6;
                    steps.AddRange(Pass(parts, m, w, tool, p.Grade == 1 && soft, IsOpening(p.Short)));
                }
            }
            else if (l.Floor >= 0)
            {
                Part f = parts[l.Floor];
                steps.AddRange(Pass(parts, m, l.Floor, tool, l.Up && f.Grade == 1, IsFrame(f.Short)));
            }
            return steps;
        }

        // an opening is free when empty, else the cheaper of its inserts or the host itself
        static List<Step> Pass(IList<Part> parts, Model m, int host, Tool tool, bool melee, bool opening)
        {
            var self = new List<Step> { Hit(parts, host, tool, melee) };
            if (!opening) return self;
            var through = new List<Step>();
            List<int> ins;
            if (m.Ins.TryGetValue(host, out ins))
                foreach (int i in ins) through.Add(Hit(parts, i, tool, false));
            return Sum(through) <= self[0].Sulfur ? through : self;
        }

        // ---- plan PNG ----
        static readonly byte[][] Fill = { C(236, 222, 200), C(232, 214, 186), C(220, 220, 220), C(185, 185, 190), C(180, 192, 212) };
        static readonly byte[][] Line = { C(170, 140, 90), C(150, 105, 55), C(110, 110, 110), C(55, 55, 60), C(55, 75, 120) };
        static readonly byte[] InsertCol = C(255, 140, 0), Hi = C(225, 0, 0), HiFill = C(255, 175, 175), FloorBox = C(90, 90, 95), Tc = C(0, 160, 80), Ink = C(255, 255, 255), Border = C(200, 200, 200), Bg = C(255, 255, 255), CellLine = C(160, 160, 160);
        static byte[] C(int r, int g, int b) { return new[] { (byte)r, (byte)g, (byte)b }; }

        // Canvas of the plan picture. The UI box has about this aspect on a 16:9 screen, so the base keeps
        // its true proportions instead of being stretched.
        public const int PlanW = 960, PlanH = 660;

        // floor heights, lowest first: heights less than 2 m apart count as one floor (half-height steps join the floor below)
        static List<double> Levels(IList<Part> parts, Model m)
        {
            var ys = new List<double>();
            foreach (int c in m.Cells) ys.Add(parts[c].Y);
            ys.Sort();
            var levels = new List<double>();
            foreach (double y in ys) if (levels.Count == 0 || y - levels[levels.Count - 1] > 2.0) levels.Add(y);
            if (levels.Count == 0) levels.Add(0);
            return levels;
        }

        static int LevelOf(List<double> levels, double y)
        {
            int best = 0;
            for (int i = 0; i < levels.Count; i++) if (levels[i] <= y + 0.5) best = i;
            return best;
        }

        // the part an insert (door, window, hatch) sits in; the part itself otherwise
        static int HostOf(Model m, int part)
        {
            foreach (var kv in m.Ins) if (kv.Value.Contains(part)) return kv.Key;
            return part;
        }

        // The foundation footprint (ground floor with its walls, doors and windows), seen from above, with the
        // whole raid path on top: steps on upper floors are drawn where they are in x/z; the step list names their floor.
        public static byte[] PlanPng(IList<Part> parts, IList<int> highlight)
        {
            Model m = Build(parts);
            var steps = highlight ?? new int[0];
            var levels = Levels(parts, m);

            // frame: the footprint plus every raid step (upper floors may stick out)
            double minX = double.MaxValue, maxX = double.MinValue, minZ = double.MaxValue, maxZ = double.MinValue;
            Action<double, double> grow = (x, z) => { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z); };
            foreach (int c in m.Cells)
                if (LevelOf(levels, parts[c].Y) == 0)
                    for (int j = 0; j < parts[c].Poly.Length; j += 2) grow(parts[c].Poly[j], parts[c].Poly[j + 1]);
            foreach (int part in steps)
            {
                Part host = parts[HostOf(m, part)];
                if (host.Poly != null) for (int j = 0; j < host.Poly.Length; j += 2) grow(host.Poly[j], host.Poly[j + 1]);
                else { grow(host.Ax, host.Az); grow(host.Bx, host.Bz); }
            }
            if (minX > maxX) { minX = minZ = -1; maxX = maxZ = 1; }

            const double margin = 1.5;
            double spanX = maxX - minX + 2 * margin, spanZ = maxZ - minZ + 2 * margin;
            double s = Math.Min(PlanW / spanX, PlanH / spanZ);
            double ox = (PlanW - spanX * s) / 2, oy = (PlanH - spanZ * s) / 2;
            Func<double, double> px = x => ox + (x - minX + margin) * s;
            Func<double, double> py = z => oy + (maxZ + margin - z) * s;
            int w = PlanW, h = PlanH;
            var img = new byte[w * h * 3];
            for (int i = 0; i < img.Length; i += 3) { img[i] = Bg[0]; img[i + 1] = Bg[1]; img[i + 2] = Bg[2]; }
            double wallTh = Math.Max(3, 0.35 * s);
            Func<Part, double[]> poly = f =>
            {
                var pts = new double[f.Poly.Length];
                for (int j = 0; j < pts.Length; j += 2) { pts[j] = px(f.Poly[j]); pts[j + 1] = py(f.Poly[j + 1]); }
                return pts;
            };
            Action<Part, double, byte[]> mark = (host, th, col) =>
            {
                foreach (double[] g in InsertMark(host)) Seg(img, w, h, px(g[0]), py(g[1]), px(g[2]), py(g[3]), th, col);
            };

            // ground floor: cells, walls, doors and windows
            foreach (int c in m.Cells)
            {
                Part f = parts[c];
                if (LevelOf(levels, f.Y) != 0) continue;
                var pts = poly(f);
                FillPoly(img, w, h, pts, IsFrame(f.Short) ? Bg : Fill[G(f)]);
                for (int j = 0; j < pts.Length; j += 2)
                    Seg(img, w, h, pts[j], pts[j + 1], pts[(j + 2) % pts.Length], pts[(j + 3) % pts.Length], 1, CellLine);
            }
            foreach (int wi in m.WallEdge.Keys)
            {
                Part p = parts[wi];
                if (LevelOf(levels, p.Y) != 0) continue;
                double th = p.Short == "wall.half" || p.Short == "wall.low" ? wallTh * 0.5 : wallTh;
                Seg(img, w, h, px(p.Ax), py(p.Az), px(p.Bx), py(p.Bz), th, Line[G(p)]);
            }
            foreach (int hostIdx in m.Ins.Keys)
                if (LevelOf(levels, parts[hostIdx].Y) == 0) mark(parts[hostIdx], wallTh * 1.5, InsertCol);

            // raid path on any floor: the hit pieces in red, a thick red line from step to step and on to the TC
            var path = new List<double[]>();
            foreach (int part in steps)
            {
                int hostIdx = HostOf(m, part);
                Part host = parts[hostIdx];
                bool insert = hostIdx != part;
                if (host.Poly != null && host.Poly.Length >= 6)
                {
                    if (insert) mark(host, wallTh * 1.6, Hi);
                    else
                    {
                        var pts = poly(host);
                        for (int j = 0; j < pts.Length; j += 2)
                            Seg(img, w, h, pts[j], pts[j + 1], pts[(j + 2) % pts.Length], pts[(j + 3) % pts.Length], wallTh, Hi);
                    }
                    path.Add(new[] { px(Centroid(host, 0)), py(Centroid(host, 1)) });
                }
                else
                {
                    if (insert) mark(host, wallTh * 1.6, Hi);
                    else Seg(img, w, h, px(host.Ax), py(host.Az), px(host.Bx), py(host.Bz), wallTh * 1.6, Hi);
                    path.Add(new[] { px((host.Ax + host.Bx) / 2), py((host.Az + host.Bz) / 2) });
                }
            }
            int numbered = path.Count;
            if (path.Count > 0 && m.Tcs.Count > 0) path.Add(new[] { px(parts[m.Tcs[0]].X), py(parts[m.Tcs[0]].Z) });
            double pathTh = Math.Max(6, 0.3 * s);
            for (int i = 1; i < path.Count; i++) Seg(img, w, h, path[i - 1][0], path[i - 1][1], path[i][0], path[i][1], pathTh, Hi);

            // TC: big green dot with a white ring
            foreach (int t in m.Tcs)
            {
                double r = Math.Max(12, 0.5 * s), x = px(parts[t].X), y = py(parts[t].Z);
                Seg(img, w, h, x, y, x, y, 2 * r + 8, Ink);
                Seg(img, w, h, x, y, x, y, 2 * r, Tc);
            }

            // step numbers in raid order: white on red with a white ring. Steps stacked on one spot
            // (a roof over several floors) are moved apart so every number stays readable.
            int k = Math.Max(5, Math.Min(7, (int)Math.Round(s / 8)));
            var used = new List<double[]>();
            for (int i = 0; i < numbered; i++)
            {
                double x = path[i][0], y = path[i][1];
                for (int tries = 0; tries < 20; tries++)
                {
                    bool clash = false;
                    foreach (double[] u in used) if (Math.Abs(u[0] - x) < 6 * k && Math.Abs(u[1] - y) < 8 * k) clash = true;
                    if (!clash) break;
                    y += 8 * k;
                }
                used.Add(new[] { x, y });
                Number(img, w, h, i + 1, (int)x, (int)y, k, Hi);
            }
            return Png(img, w, h);
        }

        // where a door/window/hatch is drawn (x,z segments): middle half of its wall, or a cross on its floor frame
        static List<double[]> InsertMark(Part host)
        {
            var list = new List<double[]>();
            if (host.Poly != null && host.Poly.Length >= 6)
            {
                double cx = Centroid(host, 0), cz = Centroid(host, 1), r = 0.6;
                list.Add(new[] { cx - r, cz, cx + r, cz });
                list.Add(new[] { cx, cz - r, cx, cz + r });
            }
            else
                list.Add(new[] { host.Ax + (host.Bx - host.Ax) * 0.25, host.Az + (host.Bz - host.Az) * 0.25, host.Ax + (host.Bx - host.Ax) * 0.75, host.Az + (host.Bz - host.Az) * 0.75 });
            return list;
        }

        // 3x5 bitmap digits, one row per string, '#' = ink
        static readonly string[] Digits =
        {
            "####.##.##.####", "..#..#..#..#..#", "###..#####..###", "###..####..####", "#.##.####..#..#",
            "####..###..####", "####..####.####", "###..#..#..#..#", "####.#####.####", "####.####..####"
        };

        // a number centred on x,y: box in the given colour with a white ring, white digits, k pixels per font pixel
        static void Number(byte[] img, int w, int h, int value, int x, int y, int k, byte[] box)
        {
            string text = value.ToString();
            int tw = text.Length * 4 * k - k, th = 5 * k, x0 = x - tw / 2, y0 = y - th / 2, ring = Math.Max(2, k / 2);
            for (int yy = y0 - k - ring; yy < y0 + th + k + ring; yy++)
                for (int xx = x0 - k - ring; xx < x0 + tw + k + ring; xx++)
                    if (xx >= 0 && yy >= 0 && xx < w && yy < h)
                        Set(img, w, xx, yy, yy < y0 - k || yy >= y0 + th + k || xx < x0 - k || xx >= x0 + tw + k ? Ink : box);
            for (int c = 0; c < text.Length; c++)
            {
                string d = Digits[text[c] - '0'];
                for (int i = 0; i < 15; i++)
                {
                    if (d[i] != '#') continue;
                    int bx = x0 + c * 4 * k + (i % 3) * k, by = y0 + (i / 3) * k;
                    for (int yy = by; yy < by + k; yy++)
                        for (int xx = bx; xx < bx + k; xx++)
                            if (xx >= 0 && yy >= 0 && xx < w && yy < h) Set(img, w, xx, yy, Ink);
                }
            }
        }

        static void Set(byte[] img, int w, int x, int y, byte[] c) { int i = (y * w + x) * 3; img[i] = c[0]; img[i + 1] = c[1]; img[i + 2] = c[2]; }

        static void FillPoly(byte[] img, int w, int h, double[] pts, byte[] col)
        {
            double x0 = double.MaxValue, x1 = double.MinValue, y0 = double.MaxValue, y1 = double.MinValue;
            for (int j = 0; j < pts.Length; j += 2) { x0 = Math.Min(x0, pts[j]); x1 = Math.Max(x1, pts[j]); y0 = Math.Min(y0, pts[j + 1]); y1 = Math.Max(y1, pts[j + 1]); }
            for (int y = Math.Max(0, (int)y0); y <= Math.Min(h - 1, (int)y1); y++)
                for (int x = Math.Max(0, (int)x0); x <= Math.Min(w - 1, (int)x1); x++)
                    if (Inside(pts, x + 0.5, y + 0.5)) Set(img, w, x, y, col);
        }

        // thick segment (a zero-length one is a dot)
        static void Seg(byte[] img, int w, int h, double ax, double ay, double bx, double by, double th, byte[] col)
        {
            double r = th / 2, dx = bx - ax, dy = by - ay, len2 = dx * dx + dy * dy;
            for (int y = Math.Max(0, (int)(Math.Min(ay, by) - r)); y <= Math.Min(h - 1, (int)(Math.Max(ay, by) + r)); y++)
                for (int x = Math.Max(0, (int)(Math.Min(ax, bx) - r)); x <= Math.Min(w - 1, (int)(Math.Max(ax, bx) + r)); x++)
                {
                    double t = len2 > 0 ? Math.Max(0, Math.Min(1, ((x + 0.5 - ax) * dx + (y + 0.5 - ay) * dy) / len2)) : 0;
                    double ex = x + 0.5 - (ax + t * dx), ey = y + 0.5 - (ay + t * dy);
                    if (ex * ex + ey * ey <= r * r) Set(img, w, x, y, col);
                }
        }

        // minimal PNG: 8-bit RGB, filter 0 rows, zlib stream = header + raw deflate + adler32
        static byte[] Png(byte[] rgb, int w, int h)
        {
            var raw = new byte[(w * 3 + 1) * h];
            for (int y = 0; y < h; y++) Buffer.BlockCopy(rgb, y * w * 3, raw, y * (w * 3 + 1) + 1, w * 3);
            uint a = 1, b = 0;
            foreach (byte x in raw) { a = (a + x) % 65521; b = (b + a) % 65521; }
            var z = new System.IO.MemoryStream();
            z.WriteByte(0x78); z.WriteByte(0x01);
            using (var d = new System.IO.Compression.DeflateStream(z, System.IO.Compression.CompressionMode.Compress, true)) d.Write(raw, 0, raw.Length);
            uint adler = (b << 16) | a;
            z.WriteByte((byte)(adler >> 24)); z.WriteByte((byte)(adler >> 16)); z.WriteByte((byte)(adler >> 8)); z.WriteByte((byte)adler);

            var png = new System.IO.MemoryStream();
            png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
            var ihdr = new byte[13];
            BE(ihdr, 0, (uint)w); BE(ihdr, 4, (uint)h);
            ihdr[8] = 8; ihdr[9] = 2; // 8 bit, RGB
            Chunk(png, "IHDR", ihdr);
            Chunk(png, "IDAT", z.ToArray());
            Chunk(png, "IEND", new byte[0]);
            return png.ToArray();
        }

        static void BE(byte[] buf, int at, uint v) { buf[at] = (byte)(v >> 24); buf[at + 1] = (byte)(v >> 16); buf[at + 2] = (byte)(v >> 8); buf[at + 3] = (byte)v; }

        static uint[] crcTable;
        static void Chunk(System.IO.Stream s, string type, byte[] data)
        {
            if (crcTable == null)
            {
                crcTable = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                    crcTable[n] = c;
                }
            }
            var head = new byte[8];
            BE(head, 0, (uint)data.Length);
            for (int i = 0; i < 4; i++) head[4 + i] = (byte)type[i];
            uint crc = 0xFFFFFFFF;
            for (int i = 4; i < 8; i++) crc = crcTable[(crc ^ head[i]) & 0xFF] ^ (crc >> 8);
            foreach (byte x in data) crc = crcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
            var tail = new byte[4];
            BE(tail, 0, crc ^ 0xFFFFFFFF);
            s.Write(head, 0, 8); s.Write(data, 0, data.Length); s.Write(tail, 0, 4);
        }
    }
    // Parts built and removed again inside one phase: helpers (build-out for a far external, gap tricks, ...).
    // A helper stays in the timeline when a part built while it stood is within reach of it (socket, standing on
    // it, or built from it) and that part stays itself: a kept part, or another needed helper (chains count
    // through each other). Everything else is dropped. When in doubt a helper is kept: reach is generous.
    public static class Timeline
    {
        // ids/types: the phase's events in order (type 0 built, 1 graded, 2 removed); pos: base-frame position per id;
        // temp: ids built and gone again within the phase. Returns the temp ids to keep.
        public static HashSet<int> NeededHelpers(IList<int> ids, IList<int> types, Dictionary<int, double[]> pos, HashSet<int> temp, double reach)
        {
            var first = new Dictionary<int, int>();
            var gone = new Dictionary<int, int>();
            for (int i = 0; i < ids.Count; i++)
            {
                if (!temp.Contains(ids[i])) continue;
                if (types[i] == 0 && !first.ContainsKey(ids[i])) first[ids[i]] = i;
                if (types[i] == 2) gone[ids[i]] = i;
            }
            var needed = new HashSet<int>();
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (int h in temp)
                {
                    int from, to;
                    if (needed.Contains(h) || !first.TryGetValue(h, out from) || !gone.TryGetValue(h, out to) || !pos.ContainsKey(h)) continue;
                    for (int i = from + 1; i < to; i++)
                    {
                        int x = ids[i];
                        if (types[i] != 0 || x == h || !pos.ContainsKey(x)) continue;
                        if (temp.Contains(x) && !needed.Contains(x)) continue;
                        double[] a = pos[h], b = pos[x];
                        double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
                        if (dx * dx + dy * dy + dz * dz > reach * reach) continue;
                        needed.Add(h);
                        changed = true;
                        break;
                    }
                }
            }
            return needed;
        }
    }
    // </baseraid>
    }
}
