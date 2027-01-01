// Requires: UiKit
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Base Manager", "Alex", "2.4.0")]
    [Description("Save whole bases in phases (tracked build order), load them anywhere with a preview and an animated build, raid cost calculator")]
    public class BaseManager : RustPlugin
    {
        private static uint ColourOf(BuildingBlock block) => block.colorId;

        private static void SetColour(BuildingBlock block, uint colour) => block.SetColorId(colour);

        private static void ChangeGrade(BuildingBlock block, BuildingGrade.Enum grade, ulong skin, uint? colour)
        {
            block.playerColorIdToApply = colour ?? 0;       // the new look may come a moment later and asks for this one
            block.ChangeGradeAndSkin(grade, skin, false, true);
            if (colour > 0) block.SetColorId(colour.Value);
        }

        // ---------- tuning knobs ----------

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
        private const string ModeTag = " | Mode ", LegacyModeTag = " | Modus ";
        private const int SnapDefault = 60;           // snap search radius in metres
        private const int SnapMax = 300;
        private const int FillLines = 3;
        private const float NoBuildRange = 60f;
        private const float JobTick = 0.1f;           // the animated build runs in steps of this many seconds
        private const float DefaultSpeed = 8f;        // building parts per second
        private const float RaidSpeed = 50f;          // in a raid room the base has to stand before the raid
        private const float TcRange = 16f;            // the game's building privilege: metres from any block of the building
        private const float MaxSpeed = 200f;
        private const float FreshTime = 1.5f;         // fake materials: a new part stays green this long
        private const float AskTimeout = 30f;         // "overwrite earlier phases?" counts as no after this
        private const ulong ContainerSkin = 10221;    // shipping container metal skin, it takes colours
        private const uint ColourNew = 2, ColourPhase = 13, ColourUp = 1, ColourWarn = 11, ColourOld = 0; // palette: green, yellow, blue, red; 0 = plain grey sheet metal
        private const float MatchDistance = 0.2f;     // a world entity is the saved one when it stands this close

        [PluginReference] private Plugin Lobby, RaidSim, AdminChatCommands, SkyControl, BuildKeys, PlotTools, Sync, Footprints;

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
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public List<Stored> Items; // containers: what is in it, null = never recorded
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool On;       // switches, modes, see IsSet
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public int Num;       // number typed into an electric part, see NumberOf
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Text;         // name of a bed, turret, camera, shop or phone
        }

        // one item in a container; short names and no empty fields, a base has hundreds of them
        private class Stored
        {
            public string N;                          // short name
            public int A = 1;                         // amount
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public int P, Ammo, Data, Bp, Cap, Cell, Turn; // slot; loaded rounds + 1; instance data; blueprint; slots inside; weapon rack cell + 1 and rotation
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public ulong S;       // skin
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public float C, M;    // condition, max. condition
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Name, Text, AmmoType;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public List<Stored> In;     // attachments, backpack, liquid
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
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Open; // written by the autosave, still running: the next save replaces it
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
            public bool Quick;                        // made by /build quicksave: the next one of the same name replaces it
            public int NextId;
            public bool HasAnchor;                    // where the base stands in this world (for later phases)
            public float AX, AY, AZ, AYaw;
            public bool HasArea;                      // saved by area: the box in the base frame, reused by later saves
            public float AreaX0, AreaY0, AreaZ0, AreaX1, AreaY1, AreaZ1;
            public List<Ent> Ents = new List<Ent>();
            public List<Ev> Events = new List<Ev>();
            public List<Phase> Phases = new List<Phase>();
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public BaseSave Before; // the design is being edited: the base as it was
            public List<string> Tags = new List<string>();
            public bool Public;                       // in the base browser
            public string Author;
            public string From;                       // a copy from the browser: "owner|name" of the original
            public int Loads;                         // how often others loaded it
            public string On;                         // the island it was saved on ("build_..." flat, "godrock_..."), null = somewhere else
            public float RX, RY, RZ, RYaw;            // the anchor seen from the middle of that island
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public float PX, PY, PZ;      // before that: the middle of the island, see Init
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Auto;             // a copy the server made by itself: only the newest few are kept
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public HashSet<int> LeftOut;        // parts the last load did not put up (somebody else's plot): missing, not torn down
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public bool Waiting;          // a saved plot that is not standing completely yet: a half built island never replaces it
            public bool Empty;                        // a saved plot: its owner left an empty island, nothing comes back by itself
            public BaseSave Shallow() => (BaseSave)MemberwiseClone();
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
            public bool Backup;                                                 // only read: joins no list, writes no file
            public bool Held;                                                   // a teammate shows a preview in the same base
            public bool Paused;                                                 // stopped by hand: nothing starts by itself
            public string Label;                                                // name for the running phase
            public float Removed = -1000f;                                      // when a part was last taken away
            public HashSet<ulong> Old;                                          // net ids of what stood on the plot when the recording began: another base, never taken in by itself
            public bool OldAuto, OldTold;                                       // began by itself with a first part: what that one is built onto is no other base; he knows that parts are left out
            public float ScanOld = -1000f;                                      // when a scan found nothing but old parts: the next one takes them
            public HashSet<BaseEntity> Only;                                    // quick save: exactly these parts, contents included
        }

        private class Ask
        {
            public List<Ev> Events;
            public string Label;
            public bool Finish;
            public HashSet<int> Earlier;
            public List<BaseEntity> World;
            public Timer Timeout;
            public bool Shown;                        // he looks at the marked parts, the question waits
            public HashSet<int> Wanted = new HashSet<int>();      // of Earlier: judged one by one as part of the build, the rest are mistakes
        }

        // ---------- setup ----------

        private void Init()
        {
            _harmony = new Harmony("BaseManager.settle");
            _harmony.Patch(AccessTools.Method(typeof(GroundWatch), "OnPhysicsNeighbourChanged"), prefix: new HarmonyMethod(typeof(BaseManager), nameof(GroundPrefix)));
            _harmony.Patch(AccessTools.Method(typeof(Elevator), "OnPhysicsNeighbourChanged"), prefix: new HarmonyMethod(typeof(BaseManager), nameof(ElevatorPrefix)));
            Unsubscribe(nameof(CanNetworkTo));       // asked for every entity and player: only while /showtc is on
            _groundMask = LayerMask.GetMask("Terrain", "World");
            _constructionMask = LayerMask.GetMask("Construction");
            _noBuildMask = Rust.Layers.Mask.Prevent_Building;
            _bases = ReadSafe<Dictionary<ulong, List<BaseSave>>>(Name) ?? new Dictionary<ulong, List<BaseSave>>();
            _undo = ReadSafe<Dictionary<ulong, UndoList>>(UndoFile) ?? new Dictionary<ulong, UndoList>();
            foreach (var u in _undo.Values)
            {
                GiveIds(u);
                u.List.RemoveAll(x => x.Id < DateTime.UtcNow.AddDays(-3).Ticks);     // the file must not grow with everybody who ever built here
            }
            foreach (ulong id in _undo.Where(p => p.Value.List.Count == 0).Select(p => p.Key).ToList()) _undo.Remove(id);
            _backups = ReadSafe<Dictionary<ulong, List<BaseSave>>>(BackupFile) ?? new Dictionary<ulong, List<BaseSave>>();
            _modules = ReadSafe<Dictionary<ulong, List<Module>>>(ModuleFile) ?? _modules;
            try { _photos = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, string>>(Name + "_photos"); }
            catch (Exception e) { PrintWarning("Could not read photos: " + e.Message); }
            if (_photos == null) _photos = new Dictionary<string, string>();
            _votes = ReadSafe<Dictionary<string, Dictionary<ulong, int>>>(VoteFile) ?? _votes;
            if (_bases.Count == 0) MigrateFootprints();
            try { _noAutosave = Interface.Oxide.DataFileSystem.ReadObject<HashSet<ulong>>(Name + "_noautosave") ?? _noAutosave; }
            catch (Exception e) { PrintWarning("Could not read the autosave settings: " + e.Message); }
            foreach (var b in _bases.Values.SelectMany(x => x).Where(x => x.PX != 0f || x.PZ != 0f))
            {
                Relate(b, b.Name == AutoName ? "build_" : b.Name.Substring(b.Name.IndexOf('-') + 1), new Vector3(b.PX, b.PY, b.PZ));
                b.PX = b.PY = b.PZ = 0f;
            }
        }

        // remembers where on its island a base stands
        private static void Relate(BaseSave b, string on, Vector3 center)
        {
            b.On = on;
            b.RX = b.AX - center.x; b.RY = b.AY - center.y; b.RZ = b.AZ - center.z;
            b.RYaw = b.AYaw;
        }

        private bool RelateToPlot(BasePlayer player, BaseSave b, Vector3 at)
        {
            var plot = Lobby?.Call("PlotInfo", player) as object[];
            if (plot == null || !OnPlot(at, (Vector3)plot[1], (float)plot[2])) return false;
            Relate(b, (string)plot[0], (Vector3)plot[1]);
            return true;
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
            timer.Every(0.5f, ZoneTick);
            timer.Every(AutosaveEvery, Autosave);
            foreach (object kept in new object[] { _bases, _undo, _backups }) WriteText(System.IO.TextWriter.Null, kept);     // the texts are made now and not at the first save while somebody plays
            foreach (var list in _bases.Values) HeadsOf(list);       // the same: later only a changed save is compared again
            timer.Every(1f, BuildHudTick);
            timer.Every(ModuleTick, ModuleTickAll);
            // loaded before cupboards got their owner: nobody could build there
            var closed = BaseNetworkable.serverEntities.OfType<BuildingPrivlidge>().Where(tc => tc.OwnerID != 0 && tc.authorizedPlayers.Count == 0).ToList();
            foreach (var tc in closed) Authorise(tc, new HashSet<ulong> { tc.OwnerID }, null);
            if (closed.Count > 0) Puts("authorized the owner on " + closed.Count + " tool cupboards");
        }

        // The game takes a box away when it does not belong to the same building as the floor under it, an elevator when the one below
        // is missing. While a base is put up its parts are still separate buildings that merge later. Those checks wait until it stands.
        private const float SettleTime = 3f;
        private static readonly List<Job> _settling = new List<Job>();
        private Harmony _harmony;

        private static bool Settled(BaseEntity e)
        {
            if (_settling.Count == 0 || e == null || e.net == null) return true;
            _settling.RemoveAll(j => Time.realtimeSinceStartup > j.SafeUntil);
            return !_settling.Any(j => j.S.Map.ContainsKey(e.net.ID.Value));
        }

        private static bool GroundPrefix(GroundWatch __instance) => _settling.Count == 0 || Settled(__instance.GetComponent<BaseEntity>());
        private static bool ElevatorPrefix(Elevator __instance) => Settled(__instance);

        private void Unload()
        {
            _harmony?.UnpatchAll(_harmony.Id);
            _settling.Clear();
            WriteSafe(UndoFile, _undo);
            // real look and roofs first, or the recording below counts as unfinished and false grades stay in the world
            foreach (var job in _jobs.Values.ToList())
            {
                if (job.Room != 0 && !job.Closed && !job.Restore) { FinishJob(job); continue; }
                job.XRay = false;
                XRay(job);
                RealLook(job);
                if (job.AtOnce) job.Closed = true;    // BuildNow ends; what it was putting up stays the valid save (Waiting)
            }
            foreach (var id in _showTc.Keys.ToList()) EndZones(id);
            foreach (var player in BasePlayer.activePlayerList)
            {
                var preview = JobOf(player);
                if (preview != null && preview.Restore && !Interface.Oxide.IsShuttingDown) RestoreBase(player, preview);
                SaveRunning(player, SessionOf(player));   // the recording lives in memory only
            }
            _dirty = true;
            Flush();
            _dirty = false;                           // nothing may write over what the next one reads
            foreach (var player in BasePlayer.activePlayerList)
            {
                HideBuildHud(player);
                UiKit.Hide(player, HudUi);
                UiKit.Hide(player, ModuleUi);
                UiKit.Hide(player, ModuleLockUi);
                UiKit.Hide(player, MenuUi);
                UiKit.Hide(player, BuildUi);
                UiKit.Hide(player, AreaUi);
                UiKit.Hide(player, AskUi);
                CloseMain(player);
            }
        }

        private bool _dirty, _queued;                 // the bases have changed since they were written; a write comes on the next tick

        // written once on the next tick, however often it is called: the file has several MB
        private void SaveData()
        {
            _dirty = true;
            if (_queued) return;
            _queued = true;
            NextTick(() => { _queued = false; Flush(); });
        }

        // Now. Whoever takes away what stands in the world calls this first and goes on only with true: the copy is on the disk
        private bool Flush()
        {
            if (!_dirty) return true;
            if (!WriteSafe(Name, _bases)) return false;
            _dirty = false;
            KeepHistory();
            return true;
        }

        // ---------- files that survive a crash: written beside the old one, swapped in when complete, the one before stays as .bak ----------

        private static string FileOf(string name) => System.IO.Path.Combine(Interface.Oxide.DataDirectory, name + ".json");

        private bool WriteSafe<T>(string name, T data)
        {
            string file = FileOf(name), fresh = FileOf(name + "_new");
            try
            {
                using (var stream = new System.IO.StreamWriter(fresh, false, new System.Text.UTF8Encoding(false), 1 << 16)) WriteText(stream, data);
                if (System.IO.File.Exists(file)) System.IO.File.Replace(fresh, file, file + ".bak");
                else System.IO.File.Move(fresh, file);
                return true;
            }
            catch (Exception e) { PrintWarning("Safe write of " + name + " failed, writing directly: " + e.Message); }
            try { Interface.Oxide.DataFileSystem.WriteObject(name, data); return true; }
            catch (Exception e) { PrintWarning("Could not write " + name + ": " + e.Message); return false; }
        }

        // The files hold several MB and mostly one base has changed: the text of every other one is kept. All of them anew took over half a second each time.
        private class BaseText : JsonConverter
        {
            public override bool CanConvert(Type type) => type == typeof(BaseSave);
            public override bool CanRead => false;
            public override object ReadJson(JsonReader reader, Type type, object old, JsonSerializer serializer) { throw new NotSupportedException(); }
            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => writer.WriteRawValue(TextOf(_texts, (BaseSave)value, b => JsonConvert.SerializeObject(b)));
        }

        private static void WriteText(System.IO.TextWriter to, object data)
        {
            var writer = new JsonSerializer();
            writer.Converters.Add(new BaseText());
            writer.Serialize(to, data);
        }

        private class Text { public ulong Stamp; public string Json; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BaseSave, Text> _texts = new System.Runtime.CompilerServices.ConditionalWeakTable<BaseSave, Text>(),
            _shared = new System.Runtime.CompilerServices.ConditionalWeakTable<BaseSave, Text>();      // as the file has it; as SyncExport gives it away

        private static string TextOf(System.Runtime.CompilerServices.ConditionalWeakTable<BaseSave, Text> texts, BaseSave b, Func<BaseSave, string> make)
        {
            var t = texts.GetOrCreateValue(b);
            ulong stamp = StampOf(b);
            if (t.Json == null || t.Stamp != stamp) { t.Json = make(b); t.Stamp = stamp; }
            return t.Json;
        }

        // Changes with everything a base holds. A new field goes in here too, base.stamptest finds forgotten ones
        private static ulong StampOf(BaseSave b)
        {
            ulong h = 14695981039346656037UL;
            Mix(ref h, b.Name); Mix(ref h, b.Desc); Mix(ref h, b.Author); Mix(ref h, b.From); Mix(ref h, b.On);
            Mix(ref h, (b.Finished ? 1 : 0) | (b.PowerOn ? 2 : 0) | (b.CropsGrown ? 4 : 0) | (b.Timeline ? 8 : 0) | (b.Quick ? 16 : 0) | (b.HasAnchor ? 32 : 0) | (b.HasArea ? 64 : 0) |
                (b.Public ? 128 : 0) | (b.Auto ? 256 : 0) | (b.Waiting ? 512 : 0) | (b.Empty ? 1024 : 0));
            Mix(ref h, b.NextId); Mix(ref h, b.Loads);
            Mix(ref h, b.AX); Mix(ref h, b.AY); Mix(ref h, b.AZ); Mix(ref h, b.AYaw);
            Mix(ref h, b.AreaX0); Mix(ref h, b.AreaY0); Mix(ref h, b.AreaZ0); Mix(ref h, b.AreaX1); Mix(ref h, b.AreaY1); Mix(ref h, b.AreaZ1);
            Mix(ref h, b.RX); Mix(ref h, b.RY); Mix(ref h, b.RZ); Mix(ref h, b.RYaw); Mix(ref h, b.PX); Mix(ref h, b.PY); Mix(ref h, b.PZ);
            Mix(ref h, b.Ents?.Count ?? -1);
            if (b.Ents != null)
                foreach (var e in b.Ents)
                {
                    Mix(ref h, e.Id); Mix(ref h, e.Prefab); Mix(ref h, e.X); Mix(ref h, e.Y); Mix(ref h, e.Z); Mix(ref h, e.RX); Mix(ref h, e.RY); Mix(ref h, e.RZ);
                    Mix(ref h, (long)e.Skin); Mix(ref h, e.Group); Mix(ref h, e.Parent); Mix(ref h, e.Bone); Mix(ref h, e.Top); Mix(ref h, e.Corners);
                    Mix(ref h, e.SoftX); Mix(ref h, e.SoftZ); Mix(ref h, e.On ? 1 : 0); Mix(ref h, e.Num); Mix(ref h, e.Text); Mix(ref h, e.Items);
                }
            Mix(ref h, b.Events?.Count ?? -1);
            if (b.Events != null) foreach (var e in b.Events) { Mix(ref h, e.E); Mix(ref h, e.T); Mix(ref h, e.G); Mix(ref h, (long)e.S); Mix(ref h, e.C); }
            Mix(ref h, b.Phases?.Count ?? -1);
            if (b.Phases != null)
                foreach (var p in b.Phases)
                {
                    Mix(ref h, p.Name); Mix(ref h, p.End); Mix(ref h, p.Saved); Mix(ref h, p.Open ? 1 : 0); Mix(ref h, p.Tcs); Mix(ref h, p.Blocks); Mix(ref h, p.Deployables);
                    Mix(ref h, p.Cost); Mix(ref h, p.Upkeep);
                    Mix(ref h, p.Wires?.Count ?? -1);
                    if (p.Wires != null) foreach (var w in p.Wires) { Mix(ref h, w.From); Mix(ref h, w.Out); Mix(ref h, w.To); Mix(ref h, w.In); Mix(ref h, w.Colour); Mix(ref h, w.Points); }
                }
            Mix(ref h, b.Tags?.Count ?? -1);
            if (b.Tags != null) foreach (var tag in b.Tags) Mix(ref h, tag);
            Mix(ref h, b.LeftOut?.Count ?? -1);
            if (b.LeftOut != null) foreach (int id in b.LeftOut) Mix(ref h, id);
            if (b.Before != null) Mix(ref h, (long)StampOf(b.Before));
            return h;
        }

        private static void Mix(ref ulong h, long x) { h = (h ^ (ulong)x) * 1099511628211UL; h ^= h >> 29; }
        private static void Mix(ref ulong h, float x) => Mix(ref h, (long)x.GetHashCode() + 7);
        private static void Mix(ref ulong h, string x) => Mix(ref h, x == null ? -3L : (long)x.GetHashCode() * 31 + x.Length);
        private static void Mix(ref ulong h, List<float> x) { Mix(ref h, x?.Count ?? -1); if (x != null) foreach (float f in x) Mix(ref h, f); }
        private static void Mix(ref ulong h, Dictionary<string, int> x) { Mix(ref h, x?.Count ?? -1); if (x != null) foreach (var p in x) { Mix(ref h, p.Key); Mix(ref h, p.Value); } }
        private static void Mix(ref ulong h, List<Stored> x)
        {
            Mix(ref h, x?.Count ?? -1);
            if (x == null) return;
            foreach (var i in x)
            {
                Mix(ref h, i.N); Mix(ref h, i.A); Mix(ref h, i.P); Mix(ref h, i.Ammo); Mix(ref h, i.Data); Mix(ref h, i.Bp); Mix(ref h, i.Cap); Mix(ref h, i.Cell); Mix(ref h, i.Turn);
                Mix(ref h, (long)i.S); Mix(ref h, i.C); Mix(ref h, i.M); Mix(ref h, i.Name); Mix(ref h, i.Text); Mix(ref h, i.AmmoType); Mix(ref h, i.In);
            }
        }

        // RCON: every field of a save, changed one after the other, must change the stamp, else its change would not reach the disk
        [ConsoleCommand("base.stamptest")]
        private void StampTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var bad = new List<string>();
            var b = new BaseSave { Name = "a", LeftOut = new HashSet<int> { 1 }, Before = new BaseSave() };
            b.Ents.Add(new Ent { Corners = new List<float> { 1f }, Items = new List<Stored> { new Stored { In = new List<Stored> { new Stored() } } } });
            b.Events.Add(new Ev());
            b.Phases.Add(new Phase { Wires = new List<Wire> { new Wire { Points = new List<float> { 1f } } }, Cost = new Dictionary<string, int> { { "wood", 1 } } });
            int fields = 0;
            foreach (object o in new object[] { b, b.Ents[0], b.Ents[0].Items[0], b.Ents[0].Items[0].In[0], b.Events[0], b.Phases[0], b.Phases[0].Wires[0], b.Before })
                foreach (var field in o.GetType().GetFields())
                {
                    object old = field.GetValue(o), other = old is bool ? !(bool)old : old is int ? (int)old + 1 : old is uint ? (uint)old + 1u : old is ulong ? (object)((ulong)old + 1UL) : old is float ? (float)old + 0.001f :
                        field.FieldType == typeof(string) ? (object)(old + "x") : null;
                    ulong stamp = StampOf(b);
                    if (other == null && old == null) other = Activator.CreateInstance(field.FieldType);
                    field.SetValue(o, other);
                    if (StampOf(b) == stamp) bad.Add(o.GetType().Name + "." + field.Name);
                    field.SetValue(o, old);
                    if (StampOf(b) != stamp) bad.Add(o.GetType().Name + "." + field.Name + " back");
                    fields++;
                }
            // what is written is what the plain way writes, also after a change
            var all = new Dictionary<ulong, List<BaseSave>> { { 1, new List<BaseSave> { b, new BaseSave { Name = "b" } } } };
            for (int i = 0; i < 2; i++, b.Ents[0].Items[0].A = 7)
                if (JsonConvert.SerializeObject(all, Formatting.None, new BaseText()) != JsonConvert.SerializeObject(all)) bad.Add("text " + i);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string real = JsonConvert.SerializeObject(_bases, Formatting.None, new BaseText());
            double first = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            string again = JsonConvert.SerializeObject(_bases, Formatting.None, new BaseText());
            double second = watch.Elapsed.TotalMilliseconds;
            if (real != again || real != JsonConvert.SerializeObject(_bases)) bad.Add("the real bases are written in another way");
            Puts("stamptest: " + (bad.Count == 0 ? "PASS " : "FAIL " + string.Join(", ", bad.ToArray()) + " ") + fields + " fields, " + real.Length / 1024 + " KB, first " + first.ToString("0") + " ms, again " + second.ToString("0") + " ms");
        }

        // a broken file is put aside and the one before it is used, so nothing gets overwritten with an empty list
        private T ReadSafe<T>(string name) where T : class
        {
            string file = FileOf(name);
            foreach (var path in new[] { file, file + ".bak" })
            {
                if (!System.IO.File.Exists(path)) continue;
                try
                {
                    var data = JsonConvert.DeserializeObject<T>(System.IO.File.ReadAllText(path));
                    if (data != null)
                    {
                        if (path != file) PrintWarning(name + ": the file was missing or broken, using the one saved before it.");
                        return data;
                    }
                }
                catch (Exception e) { PrintWarning("Could not read " + path + ": " + e.Message); }
                try { System.IO.File.Copy(path, path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true); }
                catch (Exception e) { PrintWarning("Could not put the broken file aside: " + e.Message); }
            }
            return null;
        }

        // one copy of all bases per hour with changes, the last 24: also against deleting the wrong one
        private void KeepHistory()
        {
            try
            {
                string dir = System.IO.Path.Combine(Interface.Oxide.DataDirectory, Name + "_History"), copy = System.IO.Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd_HH") + ".json");
                if (System.IO.File.Exists(copy)) return;
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.Copy(FileOf(Name), copy);
                foreach (var old in System.IO.Directory.GetFiles(dir, "*.json").OrderByDescending(f => f).Skip(24)) System.IO.File.Delete(old);
            }
            catch (Exception e) { PrintWarning("Could not keep a copy of the bases: " + e.Message); }
        }

        // ---------- backups: everything that stands on a build island, whoever built it, recorded or not ----------

        private const string BackupFile = "BaseManager_backups";
        private const string Building = "while building";
        private const int BackupsKept = 8;
        private Dictionary<ulong, List<BaseSave>> _backups = new Dictionary<ulong, List<BaseSave>>();
        private readonly Dictionary<ulong, ulong> _backedUp = new Dictionary<ulong, ulong>();   // player -> what his last backup looked like
        private int _backupRound;

        private bool BackupIsland(BasePlayer player, string reason)
        {
            var plot = Lobby?.Call("BuildPlot", player);
            return plot is Vector4 && Backup(player, (Vector4)plot, reason);
        }

        private bool Backup(BasePlayer player, Vector4 plot, string reason)
        {
            try
            {
                var running = SessionOf(player);
                if (running != null && (running.Selecting || running.Held)) return false;
                ulong look, last;
                var parts = PartsOn(plot, out look);
                if (!parts.Any(e => IsFoundation(e as BuildingBlock)) || _backedUp.TryGetValue(player.userID, out last) && last == look) return false;
                if (Halfway(plot, parts)) return false;
                var b = new BaseSave { Name = "backup-" + DateTime.Now.ToString("MMdd-HHmm"), Quick = true, Desc = reason };
                if (SavePhase(player, new Session { Base = b, Only = parts, Backup = true }, "Backup", true, true, true) != Saved.Done) return false;
                b.Phases[0].Open = false;
                List<BaseSave> list;
                if (!_backups.TryGetValue(player.userID, out list)) _backups[player.userID] = list = new List<BaseSave>();
                // while building the newest one is replaced until half an hour lies between two: eight then reach back for hours
                DateTime before;
                if (list.Count > 1 && reason == Building && list[0].Desc == Building && DateTime.TryParse(list[1].Phases[0].Saved, out before) && (DateTime.Now - before).TotalMinutes < 30) list.RemoveAt(0);
                list.Insert(0, b);
                if (list.Count > BackupsKept) list.RemoveRange(BackupsKept, list.Count - BackupsKept);
                _backedUp[player.userID] = look;
                WriteSafe(BackupFile, _backups);
                return true;
            }
            catch (Exception e) { PrintWarning("Backup failed: " + e); return false; }
        }

        // ---------- /undo and /redo: the last eight states of the island a player builds on, and up to eight that a step of AdminChatCommands names ----------

        private const string UndoFile = "BaseManager_undo";
        private class UndoState { public BaseSave Save; public Dictionary<int, ulong> Owners = new Dictionary<int, ulong>(); public float X, Z; public string Why, Time; public long Id, Used; public bool Pinned; }     // Used: when a step named it last
        private class UndoList
        {
            public List<UndoState> List = new List<UndoState>();                 // newest first
            [JsonIgnore] public int At = -1;                           // this one stands here now, as long as the island looks like Look
            [JsonIgnore] public ulong Look;
            [JsonIgnore] public long Mark;                             // id of the state the last UndoPoint gave, 0 = none
            [JsonIgnore] public bool Cleared;                          // newer than the newest: the empty island
        }
        private Dictionary<ulong, UndoList> _undo = new Dictionary<ulong, UndoList>();

        // what stands on an island, and what was built beyond its edge but belongs to it. Everything that saves, moves or empties an island asks here
        private List<BaseEntity> IslandParts(Vector4 plot, Func<BaseEntity, bool> wanted)
        {
            var outside = _testOutside ?? Lobby?.Call("OutsideParts", plot) as HashSet<BaseEntity>;       // without what hangs on them
            var found = new List<BaseEntity>();
            foreach (var n in BaseNetworkable.serverEntities)
            {
                var e = n as BaseEntity;
                if (e == null || !wanted(e)) continue;
                bool here = OnPlot(e.transform.position, plot, plot.w);
                if (!here && outside != null) for (var x = e; x != null && !here; x = x.GetParentEntity()) here = outside.Contains(x);
                if (here) found.Add(e);
            }
            return found;
        }

        // everything of players on the plot, and a number that changes with any part, grade, skin, place or item
        private HashSet<BaseEntity> PartsOn(Vector4 plot, out ulong look)
        {
            var parts = new HashSet<BaseEntity>();
            look = 0;
            foreach (var e in IslandParts(plot, x => x.OwnerID != 0 && Savable(x)))
            {
                parts.Add(e);
                var block = e as BuildingBlock;
                ulong one = (e.net.ID.Value * 31 + (block != null ? (ulong)block.grade * 7 + block.skinID : 0)) * 31 + (uint)e.transform.localPosition.GetHashCode();
                var box = InventoryOf(e);
                if (box != null) foreach (var item in box.itemList) one = one * 31 + (ulong)(item.info.itemid + item.amount * 17 + item.position);
                look += one * 2654435761UL;
            }
            return parts;
        }

        // a preview, an unfinished load or an open question: what stands there is not the base
        private bool Unsettled(BasePlayer player, HashSet<BaseEntity> parts)
        {
            var s = SessionOf(player);
            return s != null && (s.Selecting || s.Held || s.Ask != null) || Partial(player, s) || Halfway(null, parts);
        }

        // a preview, phase colours, hidden roofs or a load that is not done
        private static bool Halfway(Job j) => j.Restore || j.Fake || j.Hidden.Count > 0 || !j.Closed && j.Cursor < j.Target;
        private bool Halfway(Vector4? plot, HashSet<BaseEntity> parts) => _jobs.Values.Any(j => Halfway(j) && (plot.HasValue && OnPlot(j.O, plot.Value, plot.Value.w) || j.Live.Values.Any(parts.Contains)));

        private long _lastUndoId;
        private long NextUndoId() => _lastUndoId = Math.Max(_lastUndoId + 1, DateTime.UtcNow.Ticks);

        // states from before they had ids: newest first in the list, so the last one gets the lowest
        private void GiveIds(UndoList u)
        {
            foreach (var x in Enumerable.Reverse(u.List)) if (x.Id == 0) x.Id = NextUndoId();
        }

        // the empty island is a state too, but nothing has to be kept for it. Far below any id made from the time
        private static long EmptyId(Vector4 plot) => (Mathf.RoundToInt(plot.x) + 100000L) * 1000000L + Mathf.RoundToInt(plot.z) + 100000L;
        private static bool Here(UndoState x, Vector4 plot) => Mathf.Abs(x.X - plot.x) <= 1f && Mathf.Abs(x.Z - plot.z) <= 1f;

        // true: what stands here now can be brought back with /undo
        private bool UndoPoint(BasePlayer player, string why)
        {
            var plot = RoomOf(player.userID) == 0 ? Lobby?.Call("BuildPlot", player) as Vector4? : null;
            return plot.HasValue && UndoPoint(player, plot.Value, why, why != "autosave");
        }

        // the state the last UndoPoint gave, for IslandGoTo. Autosaves do not push it out
        private long UndoMark(BasePlayer player)
        {
            UndoList u;
            return _undo.TryGetValue(player.userID, out u) ? u.Mark : 0;
        }

        private bool UndoPoint(BasePlayer player, Vector4 plot, string why, bool pin = false)
        {
            try
            {
                ulong look;
                var parts = PartsOn(plot, out look);
                UndoList u;
                if (!_undo.TryGetValue(player.userID, out u)) _undo[player.userID] = u = new UndoList();
                u.Mark = 0;
                if (u.List.RemoveAll(x => !Here(x, plot)) > 0) { u.At = -1; u.Cleared = false; }     // another island
                if (Unsettled(player, parts)) return false;
                if (parts.Count == 0)
                {
                    if (pin) u.Mark = EmptyId(plot);
                    return pin;
                }
                if (u.At < 0 || u.Look != look)
                {
                    var s = new Session { Base = new BaseSave { Name = "undo", Quick = true }, Only = parts, Backup = true };
                    if (SavePhase(player, s, "Undo", true, true, true) != Saved.Done) return false;
                    s.Base.Phases[0].Open = false;
                    var snap = new UndoState { Save = s.Base, X = plot.x, Z = plot.z, Why = why, Time = DateTime.Now.ToString("HH:mm"), Id = NextUndoId() };
                    foreach (var e in parts) { int id; if (s.Map.TryGetValue(e.net.ID.Value, out id)) snap.Owners[id] = e.OwnerID; }
                    // built on after an undo: the newer states are history, except those a step still names
                    var newer = u.At > 0 ? u.List.Take(u.At).Where(x => !x.Pinned).ToList() : new List<UndoState>();
                    u.List.RemoveAll(newer.Contains);
                    u.List.Insert(0, snap);
                    u.At = 0;
                    u.Look = look;
                    u.Cleared = false;
                }
                if (pin)
                {
                    u.List[u.At].Pinned = true;
                    u.List[u.At].Used = NextUndoId();
                    u.Mark = u.List[u.At].Id;
                }
                var stands = u.List[u.At];
                foreach (var kind in u.List.Where(x => x != stands).OrderByDescending(x => Math.Max(x.Id, x.Used)).ToLookup(x => x.Pinned))
                    foreach (var old in kind.Skip((kind.Key ? BackupsKept + 1 : BackupsKept) - (kind.Key == stands.Pinned ? 1 : 0))) u.List.Remove(old);      // pinned: one more, going back pins what stands
                u.At = u.List.IndexOf(stands);
                return true;
            }
            catch (Exception e) { PrintWarning("Undo point failed: " + e); return false; }
        }

        // the island whose states he may bring back; else no says why
        private Vector4? UndoPlot(BasePlayer player, out string no)
        {
            no = null;
            var plot = CanUse(player) && RoomOf(player.userID) == 0 ? Lobby?.Call("BuildPlot", player) as Vector4? : null;
            if (!plot.HasValue) no = "Nothing to undo or redo here: the states are kept on your build island.";
            else if ((Lobby.Call("PlotInfo", player) as object[])?[3] is false) no = "Not done: only who may change this island can bring back its states.";
            return no == null ? plot : null;
        }

        // AdminChatCommands: /undo and /redo, once its own steps are used up. One state back or forward, and what to tell him; refusals start with "Not"
        private string IslandUndo(BasePlayer player, bool back)
        {
            string no;
            var plot = UndoPlot(player, out no);
            if (!plot.HasValue) return no;
            var s = SessionOf(player);
            bool recorded = s != null && s.Tracking;
            string text = UndoStep(player, plot.Value, back);
            if ((recorded || back) && SessionOf(player) == null && !text.StartsWith("Not")) ScanIsland(player);
            return text;
        }

        // AdminChatCommands: back to exactly this state (UndoMark). Returns what to tell him and the id of the state that stood here
        // until now, for the way back; 0 = refused or not kept any more, nothing was changed
        private object[] IslandGoTo(BasePlayer player, long id)
        {
            string text;
            long left = 0;
            var plot = UndoPlot(player, out text);
            if (plot.HasValue) text = GoTo(player, plot.Value, id, out left);
            if (left != 0 && SessionOf(player) == null) ScanIsland(player);
            return new object[] { text, left };
        }

        private const string NotWritten = "Not done: the bases could not be written to the disk, so nothing was changed.";

        private string GoTo(BasePlayer player, Vector4 plot, long id, out long left)
        {
            left = 0;
            ulong look;
            var parts = PartsOn(plot, out look);
            if (Unsettled(player, parts)) return "Not now: end the preview, the load or the open question first.";
            UndoList u;
            var snap = _undo.TryGetValue(player.userID, out u) ? u.List.Find(x => x.Id == id && Here(x, plot)) : null;
            if (snap == null && id != EmptyId(plot)) return "Nothing to bring back: that state of your island is not kept any more.";
            if (!UndoPoint(player, plot, "before /undo", true)) return "Not done: what stands here now could not be saved.";
            u = _undo[player.userID];
            left = u.Mark;
            int missing = Swap(player, plot, parts, u, snap);
            if (missing < 0) { left = 0; return NotWritten; }
            u.Cleared = parts.Count == 0 && u.At == 0;
            if (snap == null) return "Your island is empty again.";
            snap.Pinned = false;                      // its step is used up. The next one names it again if it still stands then
            return "Your island as it was at " + snap.Time + " (" + snap.Why + "): " + snap.Save.Phases[0].Blocks + " parts" + (missing > 0 ? ", " + missing + " could not be built" : "");
        }

        private string UndoStep(BasePlayer player, Vector4 plot, bool back)
        {
            ulong look;
            var parts = PartsOn(plot, out look);
            if (Unsettled(player, parts)) return "Not now: end the preview, the load or the open question first.";
            bool saved = parts.Count > 0 && (back ? UndoPoint(player, plot, "before /undo") : true);
            UndoList u;
            if (!_undo.TryGetValue(player.userID, out u) || u.List.Count == 0 || !Here(u.List[0], plot))
                return "Nothing to " + (back ? "undo" : "redo") + " on this island yet. A state is kept every 2 minutes and before /clear.";
            int to;
            if (back)
            {
                if (!saved && parts.Any(e => IsFoundation(e as BuildingBlock))) return "Not done: what stands here now could not be saved.";
                to = saved ? u.At + 1 : Mathf.Max(u.At, 0);
                if (to >= u.List.Count) return "Nothing older is kept (" + u.List.Count + (u.List.Count == 1 ? " state)." : " states).");
                if (!saved) u.Cleared = to == 0;
            }
            else
            {
                if (parts.Count == 0 || u.At < 0 || u.Look != look || u.At == 0 && !u.Cleared) return "Nothing to redo.";
                to = u.At - 1;
            }
            var snap = to < 0 ? null : u.List[to];
            int missing = Swap(player, plot, parts, u, snap);
            if (missing < 0) return NotWritten;
            if (snap == null) return "Cleared again. /undo brings it back.";
            return "<color=#40ff40>State " + (to + 1) + " of " + u.List.Count + "</color> (" + snap.Time + ", " + snap.Why + "): " + snap.Save.Phases[0].Blocks + " parts" + (missing > 0 ? ", " + missing + " could not be built" : "") +
                "\n" + (to + 1 < u.List.Count ? "/undo = older" : "This is the oldest") + (to > 0 || u.Cleared ? "  ·  /redo = newer" : "");
        }

        // takes away what stands on the island and builds this state, null = the empty island; how many parts are missing, -1 = nothing was changed
        private int Swap(BasePlayer player, Vector4 plot, HashSet<BaseEntity> parts, UndoList u, UndoState snap)
        {
            // the recording goes on with what is built now, see ScanIsland; what it has so far is saved first
            var s = SessionOf(player);
            if (s != null && s.Tracking) SaveRunning(player, s);
            if (!Flush()) return -1;
            _sessions.Remove(player.userID);
            Job old;
            if (_jobs.TryGetValue(player.userID, out old)) { old.XRay = false; old.Closed = true; _jobs.Remove(player.userID); UiKit.Hide(player, BuildUi); }
            _quiet = true;
            try { foreach (var e in parts) if (e != null && !e.IsDestroyed) Vanish(e); }
            finally { _quiet = false; }
            if (snap == null) { u.At = Mathf.Max(u.At, 0); u.Look = 0; return 0; }
            int missing = Rebuild(player, snap);
            ulong look;
            PartsOn(plot, out look);
            u.At = u.List.IndexOf(snap);
            u.Look = _backedUp[player.userID] = look;
            // power and ammo arrive a moment later, that is no change by the player
            timer.Once(1f, () => { ulong now; if (player != null && u.At >= 0 && u.At < u.List.Count && u.List[u.At] == snap) { PartsOn(plot, out now); if (u.Look == look) u.Look = _backedUp[player.userID] = now; } });
            return missing;
        }

        // at once and exactly where it stood; how many parts are missing
        private int Rebuild(BasePlayer player, UndoState snap)
        {
            var b = snap.Save;
            var job = new Job { Player = player, Owner = player.userID, Base = b, O = new Vector3(b.AX, b.AY, b.AZ), Yaw = b.AYaw, ByEnt = b.Ents.ToDictionary(e => e.Id), S = new Session { Base = b }, XRay = false, Island = Builds(player), Team = TeamOf(player.userID), Code = UnityEngine.Random.Range(1000, 10000).ToString() };
            _quiet = true;
            try
            {
                foreach (var ev in b.Events)
                {
                    Ent ent;
                    if (!job.ByEnt.TryGetValue(ev.E, out ent)) continue;
                    try { Apply(job.St, ev); if (ev.T == 0) Spawn(job, ent, ev); }
                    catch (Exception e) { PrintWarning("Undo: " + ent.Prefab + ": " + e.Message); }
                }
                Physics.SyncTransforms();
                RegroupJob(job);
                Reg reg;
                ulong owner;
                foreach (var pair in job.Live)
                {
                    if (pair.Value == null || pair.Value.IsDestroyed) continue;
                    if (snap.Owners.TryGetValue(pair.Key, out owner)) pair.Value.OwnerID = owner;
                    if (_reg.TryGetValue(pair.Value.net.ID.Value, out reg)) reg.Base = null;
                }
                foreach (var phase in b.Phases) ApplyWires(job, phase);
                if (player.IsConnected) { PowerJob(job); AdminChatCommands?.Call("PowerAgain", player); }
            }
            finally { _quiet = false; }
            TellLeft(job);
            return b.Ents.Count - job.Live.Values.Count(e => e != null && !e.IsDestroyed);
        }

        private void OnServerSave()
        {
            Flush();
            WriteSafe(UndoFile, _undo);
        }

        // /base backup: list; /base backup now; /base backup 1: that one joins the list of bases and can be loaded
        private void BackupCommand(BasePlayer player, string arg)
        {
            if (arg == "now") { SendReply(player, BackupIsland(player, "by hand") ? "Backup made." : "Nothing new to back up here (or a preview or load is running)."); return; }
            List<BaseSave> list;
            _backups.TryGetValue(player.userID, out list);
            int k;
            if (int.TryParse(arg, out k) && list != null && k >= 1 && k <= list.Count)
            {
                var copy = JsonConvert.DeserializeObject<BaseSave>(JsonConvert.SerializeObject(list[k - 1]));
                string name = copy.Name;
                for (int n = 2; FindBase(player, copy.Name) != null; n++) copy.Name = name + "-" + n;
                BasesOf(player).Add(copy);
                SaveData();
                SendReply(player, "<color=#40ff40>'" + copy.Name + "' is back in your bases.</color> Place it with /load " + copy.Name);
                return;
            }
            if (list == null || list.Count == 0) { SendReply(player, "No backups yet. They are made on build islands: every few minutes with changes, when you leave or lose the connection, and before /clear."); return; }
            var text = "<color=#ffcc00>Backups of your islands</color> (newest first)";
            for (int i = 0; i < list.Count; i++) text += "\n" + (i + 1) + "  " + list[i].Phases[0].Saved + "  " + list[i].Phases[0].Blocks + " parts, " + list[i].Phases[0].Deployables + " items  (" + list[i].Desc + ")";
            SendReply(player, text + "\n<color=#ffd966>/base backup 1</color> puts number 1 into your bases  ·  <color=#ffd966>/base backup now</color>");
        }

        private void SavePhotos() => Interface.Oxide.DataFileSystem.WriteObject(Name + "_photos", _photos);

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            HideBuildHud(player);
            Job job;
            if (_jobs.TryGetValue(player.userID, out job) && job.Room == 0) { job.XRay = false; XRay(job); } // nothing stays left out; raid rooms: JobTickAll
            _previews.Remove(player.userID);
            _moduleStates.Remove(player.userID);
            _ui.Remove(player.userID);
            _drafts.Remove(player.userID);
            _browse.Remove(player.userID);
            EndZones(player.userID);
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
                    var b = new BaseSave { Name = fp.Name, Timeline = false, Desc = "imported from Footprint Tester" };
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

        // the text of an input field. Args are StringViews: string.Join(" ", arg.Args, 2, n) gives "Facepunch.StringView[] 2 1"
        private static string Typed(ConsoleSystem.Arg arg, int from)
        {
            return arg.Args == null ? "" : string.Join(" ", Enumerable.Range(from, Mathf.Max(0, arg.Args.Length - from)).Select(i => arg.GetString(i, "")).ToArray()).Trim();
        }

        // what somebody typed as a name: umlauts written out, everything else that does not fit becomes _
        private static string CleanName(string name)
        {
            name = (name ?? "").Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("Ä", "Ae").Replace("Ö", "Oe").Replace("Ü", "Ue").Replace("ß", "ss");
            name = System.Text.RegularExpressions.Regex.Replace(name, "[^A-Za-z0-9-]+", "_").Trim('_');
            return name.Length > 24 ? name.Substring(0, 24).TrimEnd('_') : name;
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
            SaveRunning(player, s);                   // another base takes over: what was recorded so far is kept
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
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (sub != "browser" && !CanUse(player)) { SendReply(player, "Only in a build room, or in a raid room before the raid starts."); return; }
            string a1 = args.Length > 1 ? args[1] : null;
            string rest = args.Length > 1 ? string.Join(" ", args, 1, args.Length - 1) : null;
            switch (sub)
            {
                case "": case "menu": OpenMain(player, null); break;
                case "help": Usage(player); break;
                case "phases": OpenPhases(player); break;
                case "checklist": OpenChecklist(player); break;
                case "settings": OpenBuildSettings(player); break;
                case "new": NewDraft(player); break;
                case "name": Rename(player, SessionOf(player)?.Base, rest); break;
                case "auto": ToggleAutosave(player); break;
                case "scan": ScanIsland(player); break;
                case "backup": case "backups": BackupCommand(player, a1); break;
                case "back": BuildAction(player, "restore"); break;
                case "refill": RefillOwn(player); break;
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
                case "browser": DrawBrowser(player); break;
                case "snap": SnapBuild(player, a1); break;
                case "tol": SetTolerance(player, a1); break;
                case "lock": ToggleLock(player); break;
                case "desc": SetDesc(player, rest); break;
                case "edit": StartEdit(player, a1 != null ? FindBase(player, a1) : SessionOf(player)?.Base); break;
                case "discard": DiscardEdit(player, SessionOf(player)?.Base); break;
                case "quicksave": case "qs": QuickSaveCommand(player, a1); break;
                case "register": RegisterCommand(player); break;
                case "share": Share(player, a1); break;
                case "get": Get(player, a1, args.Length > 2 && args[2].ToLowerInvariant() == "replace"); break;
                default: Usage(player); break;
            }
        }

        // /phase = the phases of the base being built here: menu, save, preview, back
        [ChatCommand("phase")]
        private void CmdPhase(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (!CanUse(player)) { SendReply(player, "Only in a build room, or in a raid room before the raid starts."); return; }
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "", a1 = args.Length > 1 ? args[1] : null;
            var b = SessionOf(player)?.Base;
            int k;
            if (sub == "") OpenPhases(player);
            else if (sub == "preview" || sub == "show" || int.TryParse(sub, out k))
            {
                if (b == null || !BasesOf(player).Contains(b)) SendReply(player, "No saved phase here yet. /phase save");
                else Load(player, b.Name, sub == "preview" || sub == "show" ? a1 : sub, null);
            }
            else if (sub == "delete")
            {
                if (b != null && int.TryParse(a1, out k) && k >= 0 && k < b.Phases.Count) DeletePhase(player, b, k);
                else SendReply(player, "Usage: /phase delete Number");
            }
            else CmdBase(player, command, args);
        }

        [ChatCommand("load")]
        private void CmdLoad(BasePlayer player, string command, string[] args) => CmdBase(player, command, new[] { "load" }.Concat(args).ToArray());

        private void Usage(BasePlayer player)
        {
            SendReply(player,
                "<color=#ffb400>Base Manager</color>  (/base = menu)\n" +
                "<color=#ffd966>/base settings</color>  choose what the build island HUD shows\n" +
                "A base is made of phases. " + PhaseHelp + "\n" +
                "<color=#ffd966>/phase</color>  menu of the phases (also a tab of the middle mouse menu)  ·  <color=#ffd966>/phase save [Name]</color>  ·  <color=#ffd966>/phase 0</color>  preview phase 0  ·  <color=#ffd966>/phase back</color>  your base again\n" +
                "<color=#ffd966>/base new</color>  start another base  ·  <color=#ffd966>/base name Name</color>  rename  ·  <color=#ffd966>/base edit Name</color>  change a saved base (/base save or /base discard)  ·  <color=#ffd966>/base auto</color>  autosave on/off  ·  <color=#ffd966>/base scan</color>  everything on this island into the running phase\n" +
                "<color=#ffd966>/base quicksave [Name]</color>  save the whole base of this tool cupboard at once, with everything in its boxes\n" +
                "<color=#ffd966>/base register</color>  remember what is in every container here  ·  <color=#ffd966>/refill</color>  fill them again\n" +
                "<color=#ffd966>/base start Name</color>  from now on, record what you build, upgrade and tear down\n" +
                "<color=#ffd966>/base save [Name] [Phase]</color>  finish the running phase, the next one starts\n" +
                "<color=#ffd966>/base save finish</color>  last phase, base done  ·  <color=#ffd966>/base stop</color>  stop recording\n" +
                "<color=#ffd966>/base area [Name] [new]</color>  area: the first time 2 corners (where you stand), then it is reused\n" +
                "<color=#ffd966>/load Name [Phase]</color>  on your island at once, what stands there is kept as '" + LoadName + "'  ·  <color=#ffd966>/load Name final 2</color>  with the tool: preview, left click = build (1, 2 or 3 = height mode)\n" +
                "<color=#ffd966>/base nextphase | previousphase | complete</color>  while building: phase forward/back, finish all\n" +
                "<color=#ffd966>/base speed 1-" + MaxSpeed + "</color>  parts per second  ·  <color=#ffd966>/base fake | real</color>  color mode or real materials\n" +
                "<color=#ffd966>/base delete Name</color>  ·  <color=#ffd966>/base list</color>\n" +
                "<color=#ffd966>/base share Name</color>  ready for GitHub  ·  <color=#ffd966>/base get [Name]</color>  bases on GitHub: list, or take one\n" +
                "<color=#ffd966>/base browser</color>  bases and modules others on this server have published\n" +
                "<color=#ffd966>/base snap [metres] | lock | tol 0-100</color>  preview: snap menu (find a spot), lock, allowed underground");
        }

        private void ListBases(BasePlayer player)
        {
            var list = BasesOf(player);
            if (list.Count == 0) { SendReply(player, "No bases yet. /base start Name"); return; }
            var heads = HeadsOf(list);
            var sb = new StringBuilder("<color=#ffb400>Your bases</color> (" + list.Count(b => heads[b] == b) + ")");
            foreach (var b in list.Where(b => heads[b] == b))
            {
                sb.Append("\n<color=#ffd966>" + b.Name + "</color>  " + b.Phases.Count + " phases" + (b.Finished ? ", done" : "") +
                    (b.Phases.Count > 0 ? ", " + b.Phases[b.Phases.Count - 1].Blocks + " parts" : ""));
                var others = list.Where(x => x != b && heads[x] == b).Select(x => x.Name).ToArray();
                if (others.Length > 0) sb.Append("  ·  versions: " + string.Join(", ", others));
            }
            SendReply(player, sb.ToString());
        }

        private void Delete(BasePlayer player, string name)
        {
            var b = FindBase(player, name);
            if (b == null) { SendReply(player, "No base '" + name + "'. /base list"); return; }
            BasesOf(player).Remove(b);
            Forget(player, b);
            DropVotes(player.userID + "|" + b.Name);
            InvalidateCaches(b);
            SaveData();
            SendReply(player, "Base '" + b.Name + "' deleted.");
        }

        // ---------- the same base on several servers, through the repository ----------

        private const string ShareFolder = "BaseManager_Shared/";
        private const string ShareApi = "https://api.github.com/repos/KeksAbi/Rust-Plugin/contents/bases";
        private static readonly Dictionary<string, string> ShareHeaders = new Dictionary<string, string> { { "User-Agent", "Rust-BaseManager" }, { "Accept", "application/vnd.github+json" } };

        private class SharedFile { public string name, git_url; }
        private class SharedBlob { public string content; }

        private static BaseSave Clone(BaseSave b) => JsonConvert.DeserializeObject<BaseSave>(JsonConvert.SerializeObject(b));

        // a copy without its place in this world
        private static BaseSave Portable(BaseSave b) => Strip(Clone(b));

        private static BaseSave Strip(BaseSave copy)
        {
            copy.Before = null;
            copy.From = copy.Author = null;           // whose it is stays on this server
            copy.Public = false;
            copy.Loads = 0;
            copy.HasAnchor = false;
            copy.AX = copy.AY = copy.AZ = copy.AYaw = 0f;
            return copy;
        }

        // writes the base into its own file; tools/sync-bases.ps1 brings that to GitHub
        private void Share(BasePlayer player, string name)
        {
            var b = FindBase(player, name);
            if (b == null) { SendReply(player, "No base '" + name + "'. /base list"); return; }
            if (b.Phases.Count == 0) { SendReply(player, "'" + b.Name + "' has no saved phase yet. /base save first."); return; }
            Interface.Oxide.DataFileSystem.WriteObject(ShareFolder + b.Name, Portable(b));
            SendReply(player, "'" + b.Name + "' is ready. Run tools/sync-bases.ps1 on the server PC, then /base get " + b.Name + " on any server.");
        }

        // RCON: every saved base of everybody, for tools/sync-bases.ps1
        [ConsoleCommand("base.shareall")]
        private void CcShareAll(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var done = new List<string>();
            var skipped = new List<string>();
            foreach (var b in _bases.Values.SelectMany(l => l))
            {
                if (b.Phases.Count == 0 || done.Contains(b.Name, StringComparer.OrdinalIgnoreCase)) { skipped.Add(b.Name); continue; }
                Interface.Oxide.DataFileSystem.WriteObject(ShareFolder + b.Name, Portable(b));
                done.Add(b.Name);
            }
            Puts("base.shareall: " + done.Count + " ready: " + string.Join(", ", done.ToArray()) + (skipped.Count > 0 ? "; skipped (no saved phase or name taken): " + string.Join(", ", skipped.ToArray()) : ""));
        }

        private void Get(BasePlayer player, string name, bool replace)
        {
            webrequest.Enqueue(ShareApi, null, (code, body) =>
            {
                if (player == null || !player.IsConnected) return;
                if (code == 404) { SendReply(player, "No shared bases on GitHub yet."); return; }
                List<SharedFile> files = null;
                if (code == 200) try { files = JsonConvert.DeserializeObject<List<SharedFile>>(body); } catch (JsonException) { }
                if (files == null) { SendReply(player, "GitHub did not answer (" + code + "). Try again later."); return; }
                files.RemoveAll(f => f.name == null || !f.name.EndsWith(".json"));
                if (name == null)
                {
                    SendReply(player, "<color=#ffb400>Shared bases</color> (" + files.Count + ")  /base get Name  ·  /base get all\n" + string.Join(", ", files.Select(f => f.name.Substring(0, f.name.Length - 5)).ToArray()));
                    return;
                }
                var file = files.FirstOrDefault(f => string.Equals(f.name, name + ".json", StringComparison.OrdinalIgnoreCase));
                if (name.ToLowerInvariant() == "all") { foreach (var f in files) Fetch(player, f, replace); return; }
                if (file == null) { SendReply(player, "No shared base '" + name + "'. /base get lists them."); return; }
                Fetch(player, file, replace);
            }, this, Oxide.Core.Libraries.RequestMethod.GET, ShareHeaders, 30f);
        }

        private void Fetch(BasePlayer player, SharedFile file, bool replace)
        {
            webrequest.Enqueue(file.git_url, null, (code, body) =>
            {
                if (player == null || !player.IsConnected) return;
                BaseSave b = null;
                if (code == 200)
                    try { b = JsonConvert.DeserializeObject<BaseSave>(Encoding.UTF8.GetString(Convert.FromBase64String(JsonConvert.DeserializeObject<SharedBlob>(body).content))); }
                    catch (Exception e) { PrintWarning("shared base " + file.name + ": " + e.Message); }
                SendReply(player, Take(player, b, replace));
            }, this, Oxide.Core.Libraries.RequestMethod.GET, ShareHeaders, 60f);
        }

        private string Take(BasePlayer player, BaseSave b, bool replace)
        {
            if (!Readable(b)) return "This shared base cannot be read.";
            b = Portable(b);
            var own = FindBase(player, b.Name);
            if (own != null)
            {
                if (JsonConvert.SerializeObject(Portable(own)) == JsonConvert.SerializeObject(b)) return "You already have '" + b.Name + "', nothing changed.";
                if (!replace) return "Your '" + own.Name + "' is different. /base get " + b.Name + " replace overwrites it.";
                BasesOf(player).Remove(own);
                Forget(player, own);
                InvalidateCaches(own);
            }
            BasesOf(player).Add(b);
            InvalidateCaches(b);
            SaveData();
            return "Got '" + b.Name + "' (" + b.Phases.Count + " phases). /base load " + b.Name;
        }

        // ---------- for Sync (/ver push, /ver update): what a player has saved, as files of the repository ----------

        // he saved something himself: Sync waits some seconds, then looks what is new
        private void SyncChanged(BasePlayer player) => Sync?.Call("SyncChanged", player);

        private Dictionary<string, string> SyncExport(BasePlayer player)
        {
            var files = new Dictionary<string, string>();
            // not what the server saved by itself, and not what he took from others: that is theirs to publish
            foreach (var b in BasesOf(player))
                if (b.Phases.Count > 0 && !b.Auto && !IsSlot(b.Name) && b.From == null && ValidName(b.Name)) files["bases/" + b.Name + ".json"] = TextOf(_shared, b, x => JsonConvert.SerializeObject(Strip(x.Shallow()), Formatting.Indented));
            foreach (var m in ModulesOf(player.userID))
                if (m.Save.Phases.Count > 0 && m.Save.From == null && ValidName(m.Save.Name)) files["modules/" + m.Save.Name + ".json"] = JsonConvert.SerializeObject(new Module { Kind = m.Kind, Save = Strip(m.Save.Shallow()) }, Formatting.Indented);
            return files;
        }

        // null = he has it now, else why not
        private string SyncImport(BasePlayer player, string path, string json, bool replace)
        {
            bool module = path.StartsWith("modules/");
            Module m = null;
            BaseSave b = null;
            try
            {
                if (module) { m = JsonConvert.DeserializeObject<Module>(json); b = m?.Save; }
                else b = JsonConvert.DeserializeObject<BaseSave>(json);
            }
            catch (JsonException) { }
            if (!Readable(b) || path != (module ? "modules/" : "bases/") + b.Name + ".json") return "cannot be read";
            if (!module)
            {
                var own = FindBase(player, b.Name);
                if (own != null && SessionOf(player)?.Base == own) return "is being recorded right now";
                string text = Take(player, b, replace);
                return text.StartsWith("Got ") || text.StartsWith("You already") ? null : "is different here";
            }
            var list = ModulesOf(player.userID);
            var old = list.FirstOrDefault(x => x.Save.Name == b.Name);
            if (!ModuleKinds.Any(k => k[0] == m.Kind)) m.Kind = "other";
            if (old == null) { AddModule(player.userID, new Module { Kind = m.Kind, Save = Portable(b) }); return null; }
            if (!replace) return old.Kind == m.Kind && JsonConvert.SerializeObject(Portable(old.Save)) == JsonConvert.SerializeObject(Portable(b)) ? null : "is different here";
            InvalidateCaches(old.Save);
            bool on = old.Save.Public;
            string author = old.Save.Author;
            old.Kind = m.Kind;
            old.Save = Portable(b);
            old.Save.Public = on;
            old.Save.Author = author;
            old.Save.Tags = KindTags(old);
            WriteSafe(ModuleFile, _modules);
            return null;
        }

        // another one of this name comes from GitHub: his own gets a free name and stays as it is. true = done, else why not
        private object SyncRename(BasePlayer player, string path, string to)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(path);
            if (!ValidName(to)) return "cannot be renamed";
            if (!path.StartsWith("modules/"))
            {
                var b = FindBase(player, name);
                if (b == null || FindBase(player, to) != null) return "cannot be renamed";
                if (SessionOf(player)?.Base == b) return "is being recorded right now";
                Rename(player, b, to);
                if (b.Name == to) return true;
                return "cannot be renamed";
            }
            var list = ModulesOf(player.userID);
            var m = list.FirstOrDefault(x => x.Save.Name == name);
            if (m == null || list.Any(x => x.Save.Name == to)) return "cannot be renamed";
            m.Save.Name = to;
            InvalidateCaches(m.Save);
            WriteSafe(ModuleFile, _modules);
            return true;
        }

        // every server counts for itself: a "build1" of his from another server is a different base
        private bool Used(BasePlayer player, string name) => FindBase(player, name) != null || true.Equals(Sync?.Call("SyncUsed", (ulong)player.userID, "bases/" + name + ".json"));

        private static bool Readable(BaseSave b) => b != null && ValidName(b.Name) && b.Ents != null && b.Events != null && b.Phases != null && b.Phases.Count > 0;

        // what hangs on a saved base that is gone: its recording and its photos
        private void Forget(BasePlayer player, BaseSave b)
        {
            var s = SessionOf(player);
            if (s != null && s.Base == b) _sessions.Remove(player.userID);
            var photos = _photos.Keys.Where(k => k.StartsWith(player.userID + "|" + b.Name + "|")).ToList();
            foreach (var key in photos) _photos.Remove(key);
            if (photos.Count > 0) SavePhotos();
        }

        private void SetDesc(BasePlayer player, string text)
        {
            var b = SelectedBase(player);
            if (b == null) { SendReply(player, "Pick a base in the menu (/base) first."); return; }
            b.Desc = (text ?? "").Trim();
            b.Auto = false;
            if (b.Desc.Length > 200) b.Desc = b.Desc.Substring(0, 200);
            SaveData();
            SendReply(player, "Description saved.");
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

        // what is in the standing containers (and names, switches, numbers) into the save; true = something is new.
        // missing: only what the save has no contents for, a finished base keeps what it was finished with
        private static bool ReadContents(Session s, bool missing = false)
        {
            var byEnt = s.Base.Ents.ToDictionary(x => x.Id);
            bool changed = false;
            foreach (var pair in s.Map)
            {
                Ent ent;
                if (!byEnt.TryGetValue(pair.Value, out ent) || missing && ent.Items != null && ent.Items.Count > 0) continue;
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(pair.Key)) as BaseEntity;
                if (e == null || e.IsDestroyed || !(e is IOEntity || e is SleepingBag) && InventoryOf(e) == null) continue;
                string before = JsonConvert.SerializeObject(ent.Items) + ent.On + ent.Num + ent.Text;
                ReadContent(ent, e);
                changed |= before != JsonConvert.SerializeObject(ent.Items) + ent.On + ent.Num + ent.Text;
            }
            return changed;
        }

        private static void ReadContent(Ent ent, BaseEntity e)
        {
            ent.Items = ReadAll(e);
            ent.On = IsSet(e);
            ent.Num = NumberOf(e);
            string text = TextOf(e);
            if (!string.IsNullOrEmpty(text)) ent.Text = text;      // a second copy of a turret has no name while the first one stands: the save keeps it
        }

        private static bool IsSet(BaseEntity e)
        {
            if (e is AutoTurret) return ((AutoTurret)e).PeacekeeperMode();
            if (e is SamSite) return ((SamSite)e).IsInDefenderMode();
            if (e is PowerCounter) return e.HasFlag(BaseEntity.Flags.Reserved2);       // shows the power, does not count
            return (e is ElectricSwitch || e is SmartSwitch) && e.IsOn();
        }

        // 0 = nothing to set
        private static int NumberOf(BaseEntity e)
        {
            if (e is ElectricalBranch) return ((ElectricalBranch)e).branchAmount;
            if (e is CustomTimerSwitch) return Mathf.RoundToInt(((CustomTimerSwitch)e).timerLength * 10f);
            if (e is RFBroadcaster) return ((RFBroadcaster)e).frequency;
            if (e is RFReceiver) return ((RFReceiver)e).frequency;
            if (e is SeismicSensor) return ((SeismicSensor)e).range;
            if (e is PowerCounter) return ((PowerCounter)e).targetCounterNumber + 1000 * ((PowerCounter)e).resetTargetNumber;      // both up to 999
            if (e is HBHFSensor) return ((HBHFSensor)e).range * 4 + (e.HasFlag(BaseEntity.Flags.Reserved2) ? 1 : 0) + (e.HasFlag(BaseEntity.Flags.Reserved3) ? 2 : 0);
            return 0;
        }

        private static string TextOf(BaseEntity e)
        {
            if (e is SleepingBag) return ((SleepingBag)e).niceName;
            if (e is VendingMachine) return ((VendingMachine)e).shopName;
            if (e is Telephone) return ((Telephone)e).Controller.PhoneName;
            return (e as IRemoteControllable)?.GetIdentifier();
        }

        // names, modes and numbers of a part that was just put up; a bed has its name already
        private static void Restore(Ent ent, BaseEntity e)
        {
            if (ent.On)
            {
                if (e is ElectricSwitch) ((ElectricSwitch)e).SetSwitch(true);
                else if (e is SmartSwitch) ((SmartSwitch)e).SetSwitch(true);
                else if (e is AutoTurret) ((AutoTurret)e).SetPeacekeepermode(true);
                else if (e is SamSite) { var sam = (SamSite)e; sam.SetFlag(sam.Flag_ManuallySetMode, true); sam.SetFlag(sam.Flag_TargetMode, true); }
                else if (e is PowerCounter) e.SetFlag(BaseEntity.Flags.Reserved2, true);
            }
            if (ent.Num > 0)
            {
                if (e is ElectricalBranch) ((ElectricalBranch)e).branchAmount = ent.Num;
                else if (e is CustomTimerSwitch) ((CustomTimerSwitch)e).timerLength = ent.Num / 10f;
                else if (e is RFBroadcaster) ((RFBroadcaster)e).SetFrequency(ent.Num);
                else if (e is RFReceiver) ((RFReceiver)e).SetFrequency(ent.Num);
                else if (e is SeismicSensor) ((SeismicSensor)e).SetRange(ent.Num);
                else if (e is PowerCounter) { ((PowerCounter)e).targetCounterNumber = ent.Num % 1000; ((PowerCounter)e).resetTargetNumber = ent.Num / 1000; }
                else if (e is HBHFSensor)
                {
                    e.SetFlag(BaseEntity.Flags.Reserved2, (ent.Num & 1) != 0);
                    e.SetFlag(BaseEntity.Flags.Reserved3, (ent.Num & 2) != 0);
                    ((HBHFSensor)e).SetRange(ent.Num / 4);
                }
            }
            if (!string.IsNullOrEmpty(ent.Text))
            {
                if (e is VendingMachine) { ((VendingMachine)e).shopName = ent.Text; ((VendingMachine)e).UpdateMapMarker(); }
                else if (e is Telephone) ((Telephone)e).Controller.UpdatePhoneName(ent.Text);
                else (e as IRemoteControllable)?.UpdateIdentifier(ent.Text);    // refused by the game while another one has it
            }
            if (ent.On || ent.Num > 0 || !string.IsNullOrEmpty(ent.Text)) e.SendNetworkUpdate();
        }

        // ---------- tracking: /base start ----------

        private void StartTracking(BasePlayer player, string name)
        {
            var b = name != null ? FindBase(player, name) : SessionOf(player)?.Base;
            if (b == null)
            {
                if (name == null) { SendReply(player, "Usage: /base start Name"); return; }
                var draft = SessionOf(player);
                if (draft != null && draft.Tracking && !BasesOf(player).Contains(draft.Base))
                {
                    if (draft.Map.Count == 0) MarkOld(player, draft);
                    Rename(player, draft.Base, name); // the recording that started by itself gets its name
                    return;
                }
                b = NewBase(player, name);
                if (b == null) return;
            }
            var preview = JobOf(player);
            if (preview != null && preview.Restore && preview.Base == b) { SendReply(player, "End the preview first: /phase back."); return; }
            var running = SessionOf(player);
            if (b.Phases.Count > 0 && !(running != null && running.Base == b && running.HasAnchor && Standing(running)))
            {
                // a saved base: continue on a built copy of it (loaded or built anywhere), never start over
                var copy = Continue(player, b);
                if (copy == null) SendReply(player, "No matching copy of '" + b.Name + "' found nearby. Load it first with /load " + b.Name + ".");
                else SendReply(player, "Continue building '" + b.Name + "' (phase " + Running(b) + "): " + copy.Matched + "/" + copy.Total + " parts matched, " +
                    Mathf.RoundToInt(Vector3.Distance(player.transform.position, copy.O)) + " m away.\n" + PhaseHelp);
                return;
            }
            var s = OpenSession(player, b);
            if (Partial(player, s)) { SendReply(player, PartialText); return; }
            b.Finished = b.Quick = false;             // it grows again; a quick save of the same name no longer replaces it
            if (b.Phases.Count == 0 && s.Map.Count == 0) MarkOld(player, s);
            s.Tracking = true;
            s.Paused = false;
            SendReply(player, "Recording '" + b.Name + "': phase " + Running(b) + " is running (build, upgrade, tear down).\n" + PhaseHelp);
        }

        // recording goes on at a built copy of b near the player; null = there is none
        private Copy Continue(BasePlayer player, BaseSave b, ulong before = ulong.MaxValue)
        {
            var copy = FindCopy(player, b);
            if (copy == null) return null;
            b.Finished = b.Quick = false;
            var s = OpenSession(player, b);
            s.O = copy.O; s.Yaw = copy.Yaw; s.HasAnchor = true;
            s.Map.Clear(); foreach (var pair in copy.Map) s.Map[pair.Key] = pair.Value;
            s.Groups.Clear(); foreach (var pair in copy.Groups) s.Groups[pair.Key] = pair.Value;
            s.Pending.Clear();
            MarkOld(player, s, before);
            s.Tracking = true;
            s.Paused = false;
            StoreAnchor(s);
            SaveData();
            return copy;
        }

        // ---------- another base on the same plot ----------

        private Vector4? _testPlot;                   // only during base.oldtest

        // everything that stands now and is not of this base; before = net id of the part that is being built this moment
        private void MarkOld(BasePlayer player, Session s, ulong before = ulong.MaxValue, bool auto = false)
        {
            var plot = _testPlot ?? Lobby?.Call("BuildPlot", player) as Vector4?;
            s.OldAuto = auto;
            s.OldTold = false;
            s.ScanOld = -1000f;
            s.Old = plot == null ? null : new HashSet<ulong>(IslandParts(plot.Value, e => e.OwnerID != 0 && Savable(e) && e.net.ID.Value < before && !s.Map.ContainsKey(e.net.ID.Value) &&
                !(e is DecayEntity && s.Groups.ContainsKey(((DecayEntity)e).buildingID))).Select(e => e.net.ID.Value));
        }

        private static bool IsOld(Session s, BaseEntity e) => s.Old != null && e != null && e.net != null && s.Old.Contains(e.net.ID.Value) && !s.Map.ContainsKey(e.net.ID.Value);

        // Built onto the other base, so it belongs to that one: a lock on its door, a box or a wall in it. A foundation always
        // belongs to the new base, also when it touches the old one.
        private static bool OntoOld(Session s, BaseEntity e)
        {
            if (s.Old == null || s.Old.Count == 0) return false;
            var root = e;
            while (root.GetParentEntity() != null) root = root.GetParentEntity();
            var building = (root as DecayEntity)?.GetBuilding();
            if (s.OldAuto)
            {
                s.OldAuto = false;
                s.Old.Remove(root.net.ID.Value);
                if (building != null) foreach (var x in building.decayEntities) if (x != null && x.net != null) s.Old.Remove(x.net.ID.Value);
                return false;
            }
            if (IsOld(s, root)) return true;
            if (root != e || building == null || e is BuildingBlock && IsFoundation((BuildingBlock)e)) return false;
            return building.decayEntities.Any(x => IsOld(s, x)) && !building.decayEntities.Any(x => x != null && x.net != null && s.Map.ContainsKey(x.net.ID.Value));
        }

        // ---------- build islands: recording and saving by themselves ----------

        private const float AutosaveEvery = 120f;     // seconds
        private const string PartialText = "Only the first phases of this base stand here. Build all of them (/base complete) to go on with it, or start another base (/base new).";
        private HashSet<ulong> _noAutosave = new HashSet<ulong>();
        private readonly HashSet<ulong> _greeted = new HashSet<ulong>();

        // number of the phase being recorded; phases count from 0
        private static int Running(BaseSave b) => b.Phases.Count - (IsOpen(b) ? 1 : 0);
        private static bool IsOpen(BaseSave b) => b.Phases.Count > 0 && b.Phases[b.Phases.Count - 1].Open;

        private static string PhaseText(BaseSave b, int k)
        {
            string name = b.Phases[k].Name;
            return "Phase " + k + (string.IsNullOrEmpty(name) || System.Text.RegularExpressions.Regex.IsMatch(name, @"^Phase \d+$") ? "" : ": " + name);
        }

        private bool OnIsland(BasePlayer player) => Lobby?.Call("InBuildRoom", player) is true;

        // a loaded base whose later phases are not built yet (or that is painted): saving it would count them as demolished
        private bool Partial(BasePlayer player, Session s)
        {
            var job = JobOf(player);
            return job != null && s != null && job.S == s && (job.Fake || job.Hidden.Count > 0 || job.Cursor < job.Base.Events.Count) && (!job.Closed || Standing(s));
        }

        // On a build island recording needs no command: the first part (or opening the menu) goes on with the player's base
        // that stands here, else starts a new one. That one enters the list of bases with its first save.
        private void AutoTrack(BasePlayer player, BaseEntity first = null)
        {
            if (!OnIsland(player)) return;
            var s = SessionOf(player);
            var job = JobOf(player);
            if (job != null && job.Restore || s != null && s.Held || Partial(player, s)) return;
            Vector3 me = player.transform.position;
            if (s != null)
            {
                if (s.Paused || s.Selecting || s.Tracking && !s.HasAnchor) return;
                bool near = s.HasAnchor && Dist2D(me, s.O) <= CopyRange;
                if (near && (s.Tracking || Standing(s)))
                {
                    if (!s.Base.Finished) s.Tracking = true;
                    else if (first != null && (job == null || job.Closed)) Rework(player, s, first);
                    return;
                }
            }
            ulong before = first?.net?.ID.Value ?? ulong.MaxValue;
            // two of them on one plot: the one he worked on last
            foreach (var b in BasesOf(player).Where(b => !b.Finished && b.HasAnchor && b.Phases.Count > 0 && Dist2D(me, new Vector3(b.AX, 0f, b.AZ)) <= CopyRange).Reverse().OrderByDescending(SavedAt, StringComparer.Ordinal).ToList())
                if (Continue(player, b, before) != null)
                {
                    UiKit.Toast(player, "Recording phase " + Running(b) + " of '" + b.Name + "'", "circle-check", UiKit.Success);
                    return;
                }
            NewDraft(player, before, true);
        }

        // A finished base is changed: it stays as it was saved. All of it that stands goes into a new recording, HeadsOf lists that
        // one as a version of the base
        private void Rework(BasePlayer player, Session s, BaseEntity first)
        {
            var standing = s.Map.Keys.Select(id => BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity).Where(e => Savable(e)).ToList();
            NewDraft(player, standing.Contains(first) ? ulong.MaxValue : first.net.ID.Value, false, s.Base.Name);
            var draft = SessionOf(player);
            if (draft == s) return;
            if (draft.Old != null)
            {
                draft.Old.ExceptWith(standing.Select(e => e.net.ID.Value));
                foreach (var building in standing.OfType<DecayEntity>().Select(e => e.GetBuilding()).Where(x => x != null).Distinct())
                    draft.Old.ExceptWith(building.decayEntities.Where(e => e != null && e.net != null).Select(e => e.net.ID.Value));
            }
            Record(draft, standing);
        }

        // everything that stands on the island and is not recorded yet joins the running phase: parts from before the recording,
        // from teammates, or on the island of a teammate
        private void ScanIsland(BasePlayer player)
        {
            var plot = Lobby?.Call("BuildPlot", player);
            if (!(plot is Vector4)) { SendReply(player, "Scan works on a build island. Elsewhere: /base quicksave or /base area."); return; }
            AutoTrack(player);
            var s = SessionOf(player);
            var job = JobOf(player);
            if (job != null && job.Restore || s != null && s.Held) { SendReply(player, "End the preview first: /phase back."); return; }
            if (s != null && s.Base.Finished) { SendReply(player, "'" + s.Base.Name + "' is finished. Switch recording on again or start a new base."); return; }
            if (Partial(player, s)) { SendReply(player, PartialText); return; }
            if (s == null) { SendReply(player, "Switch recording on first."); return; }
            int left, added = Scan(s, IslandParts((Vector4)plot, e => e.OwnerID != 0 && Savable(e)), out left);
            if (left > 0) UiKit.Toast(player, (added > 0 ? added + " parts added, " : "") + left + " parts of the base from before are left out" + (added > 0 ? "" : ". Scan again to take them in too"), "info");
            else UiKit.Toast(player, added == 0 ? "Everything here is already recorded" : added + (added == 1 ? " part" : " parts") + " added to phase " + Running(s.Base) + " of '" + s.Base.Name + "'", "circle-check", UiKit.Success);
        }

        // without the other base on this plot, unless nothing else is there to take: then the second scan in a row takes it
        private int Scan(Session s, List<BaseEntity> parts, out int left)
        {
            if (s.Map.Count == 0 && s.Pending.Count == 0 || Time.realtimeSinceStartup - s.ScanOld < 30f) s.Old = null;
            left = parts.RemoveAll(e => IsOld(s, e));
            int added = Record(s, parts);
            s.ScanOld = added == 0 && left > 0 ? Time.realtimeSinceStartup : -1000f;
            return added;
        }

        // takes standing parts into the running phase, in the order they were built; parts the base already has are only recognised
        private int Record(Session s, List<BaseEntity> found)
        {
            var order = found.Where(e => !s.Map.ContainsKey(e.net.ID.Value)).OrderBy(e => e.net.ID.Value).ToList(); // a child comes after its parent
            if (order.Count == 0) return 0;
            if (!s.HasAnchor) SetAnchor(s, order.FirstOrDefault(e => e is BuildingBlock && IsFoundation((BuildingBlock)e)) ?? order[0]);
            var st = Replay(s.Base, s.Base.Events.Count);
            foreach (var ev in s.Pending) Apply(st, ev);
            var byEnt = s.Base.Ents.ToDictionary(x => x.Id);
            var claimed = new HashSet<int>(s.Map.Values);
            int added = 0;
            foreach (var e in order)
            {
                int id = Match(s, e, st, claimed, byEnt);
                if (id >= 0) { s.Map[e.net.ID.Value] = id; claimed.Add(id); continue; }
                s.Pending.Add(EventFor(MakeEnt(s, e).Id, e, 0));
                added++;
            }
            return added;
        }

        private void NewDraft(BasePlayer player, ulong before = ulong.MaxValue, bool auto = false, string of = null)
        {
            var job = JobOf(player);
            if (job != null && job.Restore) { SendReply(player, "End the preview first: /phase back."); return; }
            int n = 1;
            while (Used(player, "build" + n)) n++;
            var s = OpenSession(player, new BaseSave { Name = "build" + n });
            MarkOld(player, s, before, auto);
            s.Tracking = true;
            UiKit.Toast(player, of != null ? "'" + of + "' stays as saved, your changes are a new version: '" + s.Base.Name + "'" : "Recording phase 0 of a new base. Middle mouse, then Phases", "circle-check", UiKit.Success);
        }

        private void Rename(BasePlayer player, BaseSave b, string name)
        {
            if (b == null) { SendReply(player, "No base is being built here."); return; }
            name = CleanName(name);
            if (b.Name == name) return;
            // a toast: the chat is behind the menu
            if (!ValidName(name)) { UiKit.Toast(player, "Type a name with letters or numbers", "triangle-alert", UiKit.Warn); return; }
            var other = FindBase(player, name);
            if (other != null && other != b) { UiKit.Toast(player, "You already have a base '" + other.Name + "'", "triangle-alert", UiKit.Warn); return; }
            InvalidateCaches(b);
            string old = player.userID + "|" + b.Name + "|";
            foreach (var key in _photos.Keys.Where(k => k.StartsWith(old)).ToList())
            {
                _photos[player.userID + "|" + name + "|" + key.Substring(old.Length)] = _photos[key];
                _photos.Remove(key);
            }
            string waiting;
            if (_photoFor.TryGetValue(player.userID, out waiting) && waiting.StartsWith(old)) _photoFor[player.userID] = player.userID + "|" + name + "|" + waiting.Substring(old.Length);
            var ui = UiOf(player);
            if (ui.Base == b.Name) ui.Base = name;
            Unlock(PreviewOf(player));
            bool copy = IsSlot(b.Name) && name.StartsWith(EarlierName);      // PlotTools puts a slot aside
            MoveVotes(player.userID, b.Name, name);
            b.Name = name;
            b.Auto = false;                           // a name from the player: it is his now
            if (copy) KeepNewest(player, b);
            SaveData();
            SavePhotos();
            UiKit.Toast(player, "The base is now called '" + name + "'", "circle-check", UiKit.Success);
        }

        private void ToggleAutosave(BasePlayer player)
        {
            if (!_noAutosave.Remove(player.userID)) _noAutosave.Add(player.userID);
            Interface.Oxide.DataFileSystem.WriteObject(Name + "_noautosave", _noAutosave);
            UiKit.Toast(player, _noAutosave.Contains(player.userID) ? "Autosave off: the phase is only saved by you, and when you leave" : "Autosave on: every 2 minutes and when you leave");
        }

        private void Autosave()
        {
            bool backup = ++_backupRound % 3 == 0;
            float wait = 0f;
            foreach (var player in BasePlayer.activePlayerList.ToList()) timer.Once(wait += 0.2f, () => { if (player != null && player.IsConnected) Autosave(player, backup); });     // each one reads a whole island: not all in one frame
        }

        private void Autosave(BasePlayer player, bool backup)
        {
            UndoPoint(player, "autosave");
            if (backup) BackupIsland(player, Building);
            var s = SessionOf(player);
            // right after tearing something down it is probably about to be replaced: wait, then both count as one change
            if (s == null || !s.Tracking && !s.Base.Finished || _noAutosave.Contains(player.userID) || Time.realtimeSinceStartup - s.Removed < 100f) return;
            if (SaveRunning(player, s)) UiKit.Toast(player, "Autosaved: phase " + Running(s.Base) + " of '" + s.Base.Name + "'", "circle-check", UiKit.Success);
        }

        // the running phase into the file without ending it: an open phase, which the next save takes back and replaces
        private bool SaveRunning(BasePlayer player, Session s)
        {
            if (player == null || s == null || s.Selecting || s.Held || s.Ask != null || Partial(player, s) || !Standing(s)) return false;
            if (s.Pending.Count == 0 || s.Base.Finished)
            {
                var job = JobOf(player);
                if ((job == null || !job.Restore) && ReadContents(s, s.Base.Finished)) SaveData();   // only boxes were filled
                return false;
            }
            try { return SavePhase(player, s, null, false, true, true) == Saved.Done; }
            catch (Exception e) { PrintWarning("Autosave failed: " + e); return false; }
        }

        // called by the Lobby
        private void BuildEntered(BasePlayer player)
        {
            var s = SessionOf(player);
            if (s != null) s.Paused = false;
            string[] wish;
            if (_onArrival.TryGetValue(player.userID, out wish))
            {
                _onArrival.Remove(player.userID);
                timer.Once(1.5f, () =>                // his inventory comes back first
                {
                    if (player == null || !player.IsConnected || !CanUse(player)) return;
                    if (wish[0] == "edit") StartEdit(player, FindBase(player, wish[1]));
                    else Load(player, wish[1], null, wish[0] == "place" ? DefaultMode.ToString() : null);
                });
            }
            if (!_greeted.Add(player.userID)) return;
            SendReply(player, "<color=#ffb400>Build island</color>  Everything you build is recorded, starting with phase 0.\n" +
                "<color=#ffd966>Middle mouse</color>  tools, phases and bases  ·  <color=#ffd966>/phase</color>  phases: save, preview\n" +
                "<color=#ffd966>/phase save [Name]</color>  ends the running phase  ·  <color=#ffd966>/phase 0</color>  preview  ·  <color=#ffd966>/phase back</color>  your base again\n" +
                "<color=#ffd966>/load Name</color>  ·  <color=#ffd966>/base register</color> and <color=#ffd966>/refill</color>  boxes  ·  <color=#ffd966>/base help</color>  everything");
        }

        // called by the Lobby before the player leaves his build island
        private void BuildLeft(BasePlayer player)
        {
            HideBuildHud(player);
            var job = JobOf(player);
            bool coming = job != null && job.AtOnce && IsSlot(job.Base.Name);        // half of his last save: that one stays the valid one, see PlotStore
            if (job != null && (!job.Closed || Halfway(job)) && !coming) { if (job.Restore) RestoreBase(player, job); else FinishJob(job); }
            BackupIsland(player, player.IsConnected ? "left the island" : "connection lost");
            var s = SessionOf(player);
            if (s == null) return;
            if (s.Ask != null) Answer(player, false);
            SaveRunning(player, s);                   // also with the autosave off: the island may be emptied now
            s.Tracking = false;
        }

        // /refill outside a raid: the boxes of the base he stands in, as registered
        private void RefillOwn(BasePlayer player)
        {
            if (RoomOf(player.userID) != 0) { RaidSim?.Call("CmdRefill", player, "refill", new string[0]); return; }
            var tc = TcFor(player);
            if (tc == null) return;
            int filled = BaseRefill(tc.transform.position, 200f, new HashSet<ulong> { tc.net.ID.Value });
            SendReply(player, filled > 0 ? filled + " boxes and lockers refilled." : "Nothing registered here yet. Fill the boxes, then /base register.");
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
            var mates = Lobby?.Call("BuildMates", (ulong)player.userID) as HashSet<ulong>;
            var live = new Dictionary<string, List<BaseEntity>>();
            foreach (var n in BaseNetworkable.serverEntities)
            {
                var e = n as BaseEntity;
                if (!Savable(e) || e.GetParentEntity() != null || (e.transform.position - me).sqrMagnitude > CopyRange * CopyRange) continue;
                if (!player.IsAdmin && e.OwnerID != player.userID && (mates == null || !mates.Contains(e.OwnerID))) continue; // a load replaces the copy: never someone else's base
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

        // ---------- change the design of a saved base ----------

        private readonly Dictionary<ulong, BaseSave> _editNext = new Dictionary<ulong, BaseSave>();   // player -> base to edit once it is placed

        // The last phase is opened again, as if only the autosave had written it: what is built and torn down goes into it, and
        // the next save closes it. Before keeps the base as it was, for "discard".
        private void StartEdit(BasePlayer player, BaseSave b)
        {
            if (b == null || b.Phases.Count == 0) { SendReply(player, "Usage: /base edit Name, for a base with a saved phase."); return; }
            if (RoomOf(player.userID) != 0) { SendReply(player, "Not in a raid room. Edit bases on your build island."); return; }
            var job = JobOf(player);
            var s = SessionOf(player);
            CloseMain(player);
            if (job != null && job.Restore || s != null && s.Held) { SendReply(player, "End the preview first: /phase back."); return; }
            bool here = s != null && s.Base == b && s.HasAnchor && Standing(s) && Dist2D(player.transform.position, s.O) <= CopyRange;
            if (here && Partial(player, s)) CompleteBuild(player);
            if (here) SaveRunning(player, s);
            var before = b.Before ?? Clone(b);
            if (!here && Continue(player, b) == null)
            {
                Load(player, b.Name, "final", null);
                var coming = JobOf(player);
                bool now = coming != null && coming.AtOnce, tool = !now && player.inventory.containerMain.itemList.Concat(player.inventory.containerBelt.itemList).Any(IsTool);
                if (tool || now) _editNext[player.userID] = b;
                if (tool) SendReply(player, "'" + b.Name + "' does not stand here. Place it with the tool, then you can change it.");
                return;
            }
            Edit(player, SessionOf(player), before);
        }

        private void Edit(BasePlayer player, Session s, BaseSave before)
        {
            var b = s.Base;
            var job = JobOf(player);
            if (job != null && job.S == s)
            {
                job.XRay = false;
                XRay(job);
                RealLook(job);
                job.Closed = true;
                UiKit.Hide(player, BuildUi);
            }
            b.Before = before;
            b.Finished = b.Quick = b.Auto = false;
            b.From = null;                            // his own work now: the browser does not write over it
            b.Phases[b.Phases.Count - 1].Open = true;
            s.Tracking = true;
            s.Paused = false;
            SaveData();
            UiKit.Toast(player, "Editing '" + b.Name + "'", "circle-check", UiKit.Success);
            SendReply(player, "<color=#ffb400>Editing '" + b.Name + "'</color>  Build, upgrade and tear down.\n<color=#ffd966>/base save</color>  keeps the changes  ·  <color=#ffd966>/base discard</color>  the base as it was. Both are in the menu too (/base).");
        }

        private void SaveEdit(BasePlayer player, BaseSave b)
        {
            if (b == null || b.Before == null) return;
            CloseMain(player);                        // the answer is in the chat
            var s = SessionOf(player);
            if ((s == null || s.Base != b || !Standing(s)) && Continue(player, b) == null) { SendReply(player, "'" + b.Name + "' does not stand here. Go to it, or discard the changes."); return; }
            SavePhase(player, SessionOf(player), null, false);
        }

        // the saved base as it was before the edit; the one that stands here is built like that again
        private void DiscardEdit(BasePlayer player, BaseSave b)
        {
            var old = b?.Before;
            if (old == null) { SendReply(player, "No base is being edited."); return; }
            var s = SessionOf(player);
            var job = JobOf(player);
            if (RoomOf(player.userID) != 0 || job != null && job.Restore || s != null && (s.Held || s.Base == b && Partial(player, s))) { SendReply(player, "Not now: end the preview, the build or the raid first."); return; }
            if (s == null || s.Base != b || !Standing(s)) s = Continue(player, b) != null ? SessionOf(player) : null;
            old.Name = b.Name;
            old.Desc = b.Desc;
            var list = BasesOf(player);
            int at = list.IndexOf(b);
            if (at < 0) return;
            if (s != null) BackupIsland(player, "before discarding changes");
            if (s != null && s.Ask != null) { s.Ask.Timeout?.Destroy(); UiKit.Hide(player, AskUi); }
            list[at] = old;
            if (SessionOf(player)?.Base == b) _sessions.Remove(player.userID);
            InvalidateCaches(b);
            if (s != null)
            {
                _quiet = true;
                try { foreach (var e in Snapshot(player, s, null)) if (!e.IsDestroyed) e.Kill(); }
                finally { _quiet = false; }
                job = BeginJob(player, old, s.O, s.Yaw, old.Phases.Count - 1);
                job.XRay = false;
                job.Target = old.Phases[old.Phases.Count - 1].End;
                while (job.Cursor < job.Target) Step(job, true);
                RegroupJob(job);
                job.Closed = true;
                job.S.Tracking = !old.Finished;
            }
            SaveData();
            UiKit.Toast(player, "'" + old.Name + "' is as it was before", "circle-check", UiKit.Success);
        }

        private const string PhaseHelp = "<color=#ffd966>/base save</color> finishes the running phase and starts the next one; <color=#ffd966>/base save finish</color> = last phase, base done.";

        private BaseSave NewBase(BasePlayer player, string name)
        {
            name = CleanName(name);
            if (!ValidName(name)) { SendReply(player, "Type a name with letters or numbers."); return null; }
            var list = BasesOf(player);
            var b = new BaseSave { Name = name };
            list.Add(b);
            return b;
        }

        private void StopTracking(BasePlayer player)
        {
            var s = SessionOf(player);
            if (s == null || !s.Tracking) { SendReply(player, "Nothing is being recorded right now."); return; }
            s.Tracking = false;
            s.Paused = true;
            SendReply(player, "Recording stopped" + (s.Pending.Count > 0 ? ", " + s.Pending.Count + " changes are still waiting for /base save." : "."));
        }

        private void OnEntityBuilt(Planner planner, GameObject go)
        {
            if (_quiet || planner == null || go == null) return;
            var player = planner.GetOwnerPlayer();
            var e = go.ToBaseEntity();
            if (player == null || e == null) return;
            AutoTrack(player, e);
            if (!IsTracking(player)) return;
            timer.Once(TrackDelay, () => TrackBuilt(player, e));
        }

        private void OnItemDeployed(Deployer deployer, BaseEntity entity, BaseEntity slotEntity)
        {
            if (_quiet || deployer == null) return;
            var player = deployer.GetOwnerPlayer();
            if (player == null) return;
            AutoTrack(player, entity);
            if (!IsTracking(player)) return;
            timer.Once(TrackDelay, () => { TrackBuilt(player, entity); TrackBuilt(player, slotEntity); });
        }

        // Tracking waits a moment so other plugins' next-tick work is done first: auto grade, symmetric
        // copies, auto locks (they fire no hooks). Those then go into the timeline right after the original.
        private const float TrackDelay = 0.25f;


        private bool IsTracking(BasePlayer player)
        {
            var s = SessionOf(player);
            return s != null && s.Tracking;
        }

        private void TrackBuilt(BasePlayer player, BaseEntity e)
        {
            var s = player != null ? SessionOf(player) : null;
            if (s == null || !s.Tracking || !Savable(e) || s.Map.ContainsKey(e.net.ID.Value)) return;
            if (OntoOld(s, e))
            {
                s.Old.Add(e.net.ID.Value);
                if (!s.OldTold) UiKit.Toast(player, "Built onto the base from before: not recorded in '" + s.Base.Name + "'", "info");
                s.OldTold = true;
                return;
            }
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

        // AdminChatCommands: a symmetric copy of a deployable, which may stand in another building than the original
        private void TrackCopy(BasePlayer player, BaseEntity copy)
        {
            if (!_quiet && IsTracking(player)) timer.Once(TrackDelay, () => TrackBuilt(player, copy));
        }

        // no grade argument: Carbon unboxes it, and a plugin calling this hook with a null grade threw in the dispatcher
        private readonly HashSet<ulong> _upgraded = new HashSet<ulong>();     // player and building: those that are looked at in a moment: a whole base upgraded at once calls this for every block

        private void OnStructureUpgrade(BuildingBlock block, BasePlayer player)
        {
            if (_quiet || block == null || block.net == null || player == null) return;
            var s = SessionOf(player);
            if (s != null && s.Base.Finished && s.Map.ContainsKey(block.net.ID.Value)) { AutoTrack(player, block); s = SessionOf(player); }
            if (s == null || !s.Tracking) return;
            ulong nid = block.net.ID.Value, look = (player.userID << 32) + block.buildingID;
            if (block.buildingID != 0 && s.Map.ContainsKey(nid) && !_upgraded.Add(look)) return;
            timer.Once(TrackDelay, () =>
            {
                _upgraded.Remove(look);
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

        // AdminChatCommands' /clear wiped what was built, so the running recording (and its area) goes too
        private void OnBuildingsCleared(BasePlayer player)
        {
            if (player == null) return;
            var s = SessionOf(player);
            if (s == null || !s.Tracking && !s.Selecting && s.Pending.Count == 0) return;
            var b = s.Base;
            int dropped = s.Pending.Count;
            if (s.Ask != null) { s.Ask.Timeout?.Destroy(); UiKit.Hide(player, AskUi); }
            UiKit.Hide(player, AreaUi);
            _sessions.Remove(player.userID);
            if (b.Phases.Count == 0)
            {
                BasesOf(player).Remove(b);
                SendReply(player, "/clear: recording of '" + b.Name + "' cancelled and discarded (no phase saved yet).");
            }
            else SendReply(player, "/clear: recording of '" + b.Name + "' cancelled, " + dropped + " unsaved changes discarded. Saved phases stay.");
            SaveData();
        }

        // Blown up: from now on the building stands on its real supports and falls without them. The recording ends with
        // what stood before, else the next autosave would take the hole into the base.
        private void OnEntityDeath(BaseCombatEntity entity, HitInfo info)
        {
            if (entity == null || entity.net == null || entity.OwnerID == 0 || info == null || !info.damageTypes.Has(Rust.DamageType.Explosion)) return;
            if (!_quiet)
                foreach (var pair in _sessions.ToList())
                {
                    var s = pair.Value;
                    if (!s.Tracking || !s.Map.ContainsKey(entity.net.ID.Value)) continue;
                    var player = BasePlayer.FindByID(pair.Key);
                    if (player != null) SaveRunning(player, s);
                    s.Tracking = false;
                    s.Paused = true;
                    if (player != null) SendReply(player, "<color=#ff8040>Explosion: recording of '" + s.Base.Name + "' is off,</color> the saved base stays whole. Middle mouse, Phases: switch it on again or reload the phase.");
                }
            var building = (entity as DecayEntity)?.GetBuilding();
            if (building == null) return;
            var parts = building.decayEntities.OfType<StabilityEntity>().Where(p => p != null && !p.IsDestroyed && p.OwnerID != 0).ToList();
            if (parts.Any(p => p.grounded && !_held.Contains(p) && !IsFoundation(p as BuildingBlock) && !GroundedPrefab(p))) Settle(parts, true);
        }

        private void OnEntityKill(BaseNetworkable entity)
        {
            if (_quiet || entity == null || entity.net == null) return;
            LetGo(entity as StabilityEntity);
            if (_sessions.Count == 0) return;
            ulong nid = entity.net.ID.Value;
            foreach (var s in _sessions.Values)
            {
                int id;
                if (!s.Map.TryGetValue(nid, out id)) continue;
                s.Map.Remove(nid);
                if (s.Tracking) { s.Pending.Add(new Ev { E = id, T = 2, G = -1 }); s.Removed = Time.realtimeSinceStartup; }
            }
        }

        // ---------- loaded parts stand by themselves until somebody takes the base apart ----------

        // The first part that is removed by hand gives its building the game's normal stability. Parts that have no support
        // although everything still stands (a door off its socket, the layers of a sandwich) keep standing.
        private void LetGo(StabilityEntity removed)
        {
            if (removed == null || removed.buildingID == 0) return;
            var building = BuildingManager.server.GetBuilding(removed.buildingID);
            if (building == null) return;
            var parts = building.decayEntities.OfType<StabilityEntity>().Where(e => e != null && e != removed && !e.IsDestroyed).ToList();
            var held = parts.Where(e => e.grounded && !GroundedPrefab(e)).ToList();
            bool ground = parts.Any(GroundedPrefab);
            if (held.Count == 0 || ground && held.All(_held.Contains)) return;       // let go already, these are the ones that keep standing
            foreach (var job in _jobs.Values) if (!job.Closed && job.Cursor < job.Target && job.Live.ContainsValue(removed)) return;     // still being built
            bool floats = !ground && !held.Any(e => Physics.OverlapSphere(e.transform.position, 0.5f, LayerMask.GetMask("Construction"))
                .Any(c => { var other = c.gameObject.ToBaseEntity() as StabilityEntity; return other != null && other.buildingID != removed.buildingID; }));
            foreach (var e in held)
            {
                e.grounded = false;
                _held.Remove(e);
                e.RefreshEntityLinks();
                e.InitializeSupports();
            }
            // the distances to the ground first, the support is worth nothing without them
            var loose = parts.Where(e => !e.grounded).ToList();
            foreach (var e in loose) e.cachedDistanceFromGround = int.MaxValue;
            for (int i = 0; i < 30; i++)
            {
                bool changed = false;
                foreach (var e in loose)
                {
                    int d = e.DistanceFromGround();
                    if (d != e.cachedDistanceFromGround) { e.cachedDistanceFromGround = d; changed = true; }
                }
                if (!changed) break;
            }
            StabilityEntity by;
            foreach (var e in loose) e.cachedStability = e.SupportValue(out by);
            if (!floats)
                foreach (var e in held.Where(x => x.cachedStability < ConVar.Stability.collapse)) { e.grounded = true; _held.Add(e); e.cachedStability = 1f; e.cachedDistanceFromGround = 1; }
            NextTick(() => { foreach (var e in loose) if (e != null && !e.IsDestroyed && !e.grounded) { e.UpdateStability(); e.SendNetworkUpdate(); } });
        }

        // the first saved base in the sky: one part removed = the rest stands, all foundations removed = everything falls
        [ConsoleCommand("base.stabilitytest")]
        private void CmdStabilityTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var b = _bases.Values.SelectMany(x => x).FirstOrDefault(x => x.Ents.Count > 20);
            if (b == null) { Puts("stability: no saved base to test with"); return; }
            var st = Replay(b, b.Events.Count);
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            var ids = new Dictionary<int, uint>();
            var parts = new List<StabilityEntity>();
            _quiet = true;
            try
            {
                foreach (var ent in b.Ents)
                {
                    State x;
                    if (ent.Parent >= 0 || !ent.Prefab.Contains("/building core/") || !st.TryGetValue(ent.Id, out x) || !x.Built) continue;
                    Quaternion rot;
                    var pos = EntWorld(new Vector3(0f, 600f, 0f), 0f, ent, byEnt, out rot);
                    var e = GameManager.server.CreateEntity(ent.Prefab, pos, rot) as StabilityEntity;
                    if (e == null) continue;
                    e.enableSaving = false;
                    e.grounded = true;
                    e.Spawn();
                    uint id;
                    if (!ids.TryGetValue(ent.Group, out id)) ids[ent.Group] = id = BuildingManager.server.NewBuildingID();
                    e.AttachToBuilding(id);
                    parts.Add(e);
                }
            }
            finally { _quiet = false; }
            System.Func<List<StabilityEntity>> alive = () => parts.Where(e => e != null && !e.IsDestroyed).ToList();
            int all = parts.Count, feet = parts.Count(GroundedPrefab);
            timer.Once(2f, () =>
            {
                // one window or wall of every building
                foreach (var group in alive().GroupBy(e => e.buildingID).ToList()) group.Where(e => e.ShortPrefabName.StartsWith("wall.window") || e.ShortPrefabName == "wall.low" || e.ShortPrefabName == "wall.doorway").FirstOrDefault()?.Kill();
                int after = alive().Count, still = alive().Count(e => e.grounded && !GroundedPrefab(e));
                timer.Once(15f, () =>
                {
                    int stand = alive().Count;
                    foreach (var e in alive().Where(GroundedPrefab).ToList()) e.Kill();
                    timer.Once(25f, () =>
                    {
                        var rest = alive();
                        Puts("stability: " + b.Name + " with " + all + " parts, " + feet + " foundations. One part per building removed: " + after + " left, 15 s later " + stand + " (held because unsupported: " + still +
                             "). Foundations removed: " + rest.Count + " still float " + string.Join(" ", rest.GroupBy(e => e.ShortPrefabName).Select(g => g.Key + "*" + g.Count())));
                        Puts("stability: " + (stand >= after * 0.95f && rest.Count == 0 ? "PASS" : "FAIL"));
                        _quiet = true;
                        try { foreach (var e in rest) e.Kill(); } finally { _quiet = false; }
                    });
                });
            });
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
                if (name == null) { SendReply(player, "Usage: /base area Name (new or saved base)"); return; }
                b = NewBase(player, name);
                if (b == null) return;
            }
            var s = OpenSession(player, b);
            if (!fresh && b.Phases.Count > 0 && s.HasAnchor)
            {
                s.Selecting = false;
                UiKit.Hide(player, AreaUi);
                if (!b.HasArea) { StoreArea(s); SaveData(); }   // saved before areas were stored: the box around the saved parts
                SendReply(player, "'" + b.Name + "' already has an area that is used when saving. Save: /base save. Pick a new area: /base area " + b.Name + " new.");
                return;
            }
            s.Selecting = true;
            s.P1 = s.P2 = null;
            ShowAreaMenu(player, s);
            SendReply(player, "Area for '" + b.Name + "': go to corner 1 and press \"Corner 1 = here\" (or /base pos1), then go to corner 2 (/base pos2). A hammer hit also sets a corner. Then save in the menu.");
        }

        // the corner is where the player stands: the menu's cursor locks the view, so aiming is not possible
        private void SetAreaPos(BasePlayer player, int which)
        {
            var s = SessionOf(player);
            if (s == null || !s.Selecting) { SendReply(player, "Run /base area Name first."); return; }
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
            if (player != null && info != null && _showTc.Count > 0) SelectZone(player, info.HitEntity as BuildingPrivlidge);
            var s = player != null ? SessionOf(player) : null;
            if (s == null || !s.Selecting || info == null) return null;
            Vector3 point = info.HitPositionWorld;
            if (s.P1 == null || s.P2 != null) { s.P1 = point; s.P2 = null; }
            else s.P2 = point;
            ShowAreaMenu(player, s);
            return null;
        }

        // AdminChatCommands: then the hammer does not paint
        private bool MarksArea(BasePlayer player) => SessionOf(player)?.Selecting == true;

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
                AsAdmin(player, () => DrawArea(player, s));
            }
        }

        private static void DrawArea(BasePlayer player, Session s)
        {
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
            player.SendConsoleCommand("ddraw.text", d, Green, s.P1.Value + Vector3.up * 0.8f, "<size=14><b>Corner 1</b></size>");
            if (s.P2 != null) player.SendConsoleCommand("ddraw.text", d, Yellow, s.P2.Value + Vector3.up * 0.8f, "<size=14><b>Corner 2</b></size>");
            for (int k = 2; k < 8; k++)
                if ((k & 2) != 0) player.SendConsoleCommand("ddraw.text", d, Cyan, c[k], "<size=20><b>+</b></size>");
            player.SendConsoleCommand("ddraw.text", d, Cyan, box.center + Vector3.up * (box.extents.y + 0.5f), "<size=16>" + s.Base.Name + " · Phase " + Running(s.Base) + "</size>");
        }

        private void ShowAreaMenu(BasePlayer player, Session s)
        {
            if (!s.Selecting) { UiKit.Hide(player, AreaUi); return; }
            // no cursor: look and hammer freely, Tab for the buttons
            UiKit.Panel(player, AreaUi, "Overlay", 1f, 0.5f, -12, 0, 272, 344, false, ui =>
            {
                string r = ui.Root;
                PanelHead(ui, s.Base.Name, "Area for phase " + Running(s.Base) + ". Hold Tab for the mouse.");
                Corner(ui, 16, "Corner 1", s.P1 != null, "base.ui area pos1");
                Corner(ui, 140, "Corner 2", s.P2 != null, "base.ui area pos2");
                ui.Text(r, 16, 126, 240, 16, "The corner is where you stand.", 11, ui.T.Faint);
                ui.Stepper(r, 16, 148, 240, "Up", s.AreaUp.ToString("0.0") + " m", "base.ui area up -1.5", "base.ui area up 1.5");
                ui.Stepper(r, 16, 182, 240, "Down", s.AreaDown.ToString("0.0") + " m", "base.ui area down -1.5", "base.ui area down 1.5");
                ui.Primary(r, 16, 222, 240, 32, "Save as phase " + Running(s.Base), "base.ui area save", UiKit.Build, null, 13);
                ui.Secondary(r, 16, 260, 117, 32, "Save and finish", "base.ui area finish", null, 12);
                ui.Secondary(r, 139, 260, 117, 32, "Area only", "base.ui area keep", null, 12);
                ui.Danger(r, 16, 298, 240, 32, "Cancel", "base.ui area cancel");
            });
        }

        private static void PanelHead(UiKit.Ui ui, string title, string text)
        {
            ui.Text(ui.Root, 16, 12, 240, 24, title, 16, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            ui.Text(ui.Root, 16, 35, 250, 18, text, 12, ui.T.Muted);
        }

        private static void Corner(UiKit.Ui ui, float x, string name, bool set, string command)
        {
            string tap = ui.Tap(ui.Root, x, 62, 116, 58, command, ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 12);
            ui.Text(tap, 12, 9, 80, 20, name, 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(tap, 12, 29, 80, 18, set ? "Set" : "Not set", 12, set ? UiKit.Success : ui.T.Muted);
            ui.Icon(tap, set ? "circle-check" : "plus", 90, 21, 15, set ? UiKit.Success : ui.T.Muted);
        }

        private void AreaAction(BasePlayer player, string action, float value)
        {
            var s = SessionOf(player);
            if (s == null || !s.Selecting) { UiKit.Hide(player, AreaUi); return; }
            switch (action)
            {
                case "pos1": SetAreaPos(player, 1); return;
                case "pos2": SetAreaPos(player, 2); return;
                case "up": s.AreaUp = Mathf.Clamp(s.AreaUp + value, 0.5f, 60f); break;
                case "down": s.AreaDown = Mathf.Clamp(s.AreaDown + value, 0f, 30f); break;
                case "save":
                case "finish":
                    if (s.P1 == null) { SendReply(player, "Set corner 1 first."); return; }
                    SavePhase(player, s, null, action == "finish");
                    return;
                case "keep":
                    // only the area: stored in the base frame when the base has its anchor, else kept for the next save
                    if (s.P1 == null) { SendReply(player, "Set corner 1 first."); return; }
                    UiKit.Hide(player, AreaUi);
                    if (s.HasAnchor)
                    {
                        StoreArea(s);
                        s.Selecting = false;
                        SaveData();
                        SendReply(player, "Area of '" + s.Base.Name + "' set. Nothing is saved until /base save.");
                    }
                    else SendReply(player, "Area remembered, it applies to the first /base save of '" + s.Base.Name + "'.");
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
            // first save by hand of a new base: the first word is its name. The autosave may have stored it as "build5" already
            if (b == null && s != null && words.Count > 0 && ValidName(CleanName(words[0])) &&
                (!BasesOf(player).Contains(s.Base) || System.Text.RegularExpressions.Regex.IsMatch(s.Base.Name, "^build[0-9]+$") && s.Base.Phases.All(p => p.Open)))
            {
                Rename(player, s.Base, words[0]);
                words.RemoveAt(0);
            }
            if (b != null) words.RemoveAt(0);
            else if (s == null)
            {
                if (words.Count == 0) { SendReply(player, "Usage: /base save Name [Phase] [finish]  (or /base start Name first)"); return; }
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
            bool looked = false;
            foreach (var nid in s.Map.Keys.ToList())
            {
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(nid)) as BaseEntity;
                if (!Savable(e)) continue;
                set.Add(e);
                var d = e as DecayEntity;
                if (d != null && d.buildingID != 0) buildings.Add((ulong)d.buildingID);
            }
            if (s.Only != null) set.UnionWith(s.Only);
            else if (area != null)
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
            else if (buildings.Count == 0 && (s.Old == null || s.Pending.Count == 0))
            {
                looked = true;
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
            if (!looked && s.Only == null && (area == null || area.Stored)) set.RemoveWhere(e => IsOld(s, e));      // the new base touches the old one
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
        // auto: the phase stays open, nothing is asked and nothing said
        private Saved SavePhase(BasePlayer player, Session s, string label, bool finish, bool quiet = false, bool auto = false)
        {
            // what the autosave wrote of this phase counts as recorded again
            var b = s.Base;
            Phase open = null;
            List<Ev> back = null;
            if (IsOpen(b) && s.Ask == null)
            {
                open = b.Phases[b.Phases.Count - 1];
                int start = PhaseStart(b, b.Phases.Count - 1);
                back = b.Events.GetRange(start, b.Events.Count - start);
                b.Events.RemoveRange(start, back.Count);
                b.Phases.Remove(open);
                s.Pending.InsertRange(0, back);
                if (s.Label == null) s.Label = open.Name;
            }
            var result = Saved.Failed;
            if (!auto && !IsSlot(b.Name)) SyncChanged(player);      // the island saves itself every few minutes, that is nothing for GitHub
            try { result = SaveNow(player, s, label ?? s.Label, finish, quiet, auto); }
            finally
            {
                if (open != null && (result == Saved.Failed || result == Saved.NoChanges))
                {
                    s.Pending.RemoveRange(0, back.Count);
                    b.Events.AddRange(back);
                    b.Phases.Add(open);
                }
            }
            return result;
        }

        private Saved SaveNow(BasePlayer player, Session s, string label, bool finish, bool quiet, bool auto)
        {
            var b = s.Base;
            if (s.Ask != null) { SendReply(player, "Answer the open question first: /base yes or /base no."); return Saved.Asked; }
            if (b.Finished && !auto && Standing(s) && JobOf(player)?.Restore != true && ReadContents(s))
            {
                SaveData();
                SendReply(player, "<color=#40ff40>Contents of '" + b.Name + "' saved</color>" + StoredText(b) + ".");
                return Saved.NoChanges;
            }
            if (b.Finished) { SendReply(player, "'" + b.Name + "' is already saved as finished (finish), no more phases can be added."); return Saved.Failed; }
            var preview = JobOf(player);
            if (preview != null && preview.Restore && preview.Base == b) { SendReply(player, "End the preview first: use \"Back: base as before\" in the build menu."); return Saved.Failed; }
            if (s.Held) { if (!auto) SendReply(player, "A teammate is showing a preview of this base. Save when it is over."); return Saved.Failed; }
            if (Partial(player, s)) { SendReply(player, PartialText); return Saved.Failed; }
            var area = AreaOf(s);
            bool selection = area != null && !area.Stored;
            var world = Snapshot(player, s, area);
            if (world.Count == 0 && s.Pending.Count == 0)
            {
                SendReply(player, "Nothing found. First /base start Name and build, look at the base, or /base area Name.");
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
                // buildings split and join: an external keeps to itself once the way out to it is gone
                int group = GroupOf(s, e);
                if (group >= 0) byEnt[id].Group = group;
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
                SendReply(player, "'" + b.Name + "' is not standing here. Load the base (/base load " + b.Name + ") and keep building there, or pick a new area (/base area " + b.Name + " new).");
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

            // parts that are no longer there (only inside the box when an area is used). What was left out of a load because the spot
            // is on somebody else's plot now was not torn down, it stays in the base
            bool island = Builds(player);
            b.LeftOut?.ExceptWith(seen);              // he has built it himself
            foreach (var pair in st.ToList())
            {
                if (!pair.Value.Built || seen.Contains(pair.Key)) continue;
                Ent ent;
                if (!byEnt.TryGetValue(pair.Key, out ent)) continue;
                if (b.LeftOut != null && b.LeftOut.Contains(pair.Key)) continue;
                Quaternion rot;
                var spot = EntWorld(s.O, s.Yaw, ent, byEnt, out rot);
                if (area != null && !area.Inside(spot)) continue;
                if (island && Foreign(player.userID, spot)) { (b.LeftOut ?? (b.LeftOut = new HashSet<int>())).Add(pair.Key); continue; }
                var ev = new Ev { E = pair.Key, T = 2, G = -1 };
                events.Add(ev);
                Apply(st, ev);
            }

            events = MergeRebuilt(s, events, byEnt, Replay(b, committed));
            st = Replay(b, committed);
            foreach (var ev in events) Apply(st, ev);

            // built and removed again within this phase: a mistake or a test, dropped. Only the way out to a part that touches
            // nothing else (external, gap) keeps its place in the order, removal included
            var temp = new HashSet<int>(events.Select(ev => ev.E).Where(id =>
            {
                State before, after;
                return !(startState.TryGetValue(id, out before) && before.Built) && !(st.TryGetValue(id, out after) && after.Built);
            }));
            if (temp.Count > 0)
            {
                var helpers = Timeline.NeededHelpers(events.Select(ev => ev.E).ToList(), events.Select(ev => ev.T).ToList(), temp,
                    new HashSet<int>(startState.Where(p => p.Value.Built).Select(p => p.Key)), Touching(byEnt));
                events.RemoveAll(ev => temp.Contains(ev.E) && !helpers.Contains(ev.E));
            }

            if (events.Count == 0 && !finish)
            {
                bool filled = ReadContents(s);
                if (filled) SaveData();
                if (!quiet) SendReply(player, filled ? "<color=#40ff40>Contents saved</color>" + StoredText(b) + ". No parts changed since the last phase." : "No changes since the last phase (phase " + b.Phases.Count + " still running).");
                return Saved.NoChanges;
            }
            if (string.IsNullOrEmpty(label)) label = finish ? "Final" : "";

            // removals of parts that earlier phases built: ask whether to rewrite those phases
            var earlier = new HashSet<int>(events.Where(ev => ev.T == 2).Select(ev => ev.E)
                .Where(id => { State x; return startState.TryGetValue(id, out x) && x.Built; }));
            if (earlier.Count > 0 && !auto)
            {
                var ask = new Ask { Events = events, Label = label, Finish = finish, Earlier = earlier, World = world };
                s.Ask = ask;
                WaitForAnswer(player.userID, s, AskTimeout);
                ShowAsk(player, earlier.Count);
                SendReply(player, "<color=#ff4030>Warning:</color> " + earlier.Count + " parts from earlier phases were demolished. Were they a mistake? /base yes takes them out of the earlier phases too, /base no shows them there and removes them in this phase (default no, after " + AskTimeout + " s).");
                return Saved.Asked;
            }
            Commit(player, s, events, label, finish, null, world, auto);
            return Saved.Done;
        }

        // Taken away and put back at the same place (testing a bunker, opening a wall for a moment): one part that stood there all
        // the time. Rebuilt in a lower grade it only counts as changed when it stays that way.
        private static List<Ev> MergeRebuilt(Session s, List<Ev> events, Dictionary<int, Ent> byEnt, Dictionary<int, State> st)
        {
            var result = new List<Ev>();
            var gone = new Dictionary<int, int>();    // removed part -> where its removal is in result
            var same = new Dictionary<int, int>();    // rebuilt part -> the part it was before
            var low = new Dictionary<int, Ev>();      // rebuilt part -> its look while it is worse than before
            foreach (var old in events)
            {
                int to;
                var ev = same.TryGetValue(old.E, out to) ? new Ev { E = to, T = old.T, G = old.G, S = old.S, C = old.C } : old;
                Ent ent;
                State now;
                st.TryGetValue(ev.E, out now);
                if (ev.T == 0 && byEnt.TryGetValue(ev.E, out ent) && (now == null || !now.Built))
                {
                    if (ent.Parent >= 0 && same.TryGetValue(ent.Parent, out to)) ent.Parent = to;
                    var twins = gone.Keys.Where(id => SamePart(byEnt, id, ent)).ToList();
                    if (twins.Count > 0)
                    {
                        int twin = twins[0];
                        result[gone[twin]] = null;
                        gone.Remove(twin);
                        if (twin != ent.Id)
                        {
                            same[ent.Id] = twin;
                            byEnt[twin].Skin = ent.Skin;
                            byEnt[twin].Group = ent.Group;
                        }
                        now = st[twin];
                        now.Built = true;
                        ev = new Ev { E = twin, T = 1, G = ev.G, S = ev.S, C = ev.C };
                        low[twin] = ev;
                    }
                }
                if (ev.T == 1 && low.ContainsKey(ev.E))
                {
                    if (ev.G < now.Grade) { low[ev.E] = ev; continue; }
                    low.Remove(ev.E);
                    if (ev.G == now.Grade && ev.S == now.Skin && ev.C == now.Colour) continue;
                }
                Apply(st, ev);
                if (ev.T == 2) { gone[ev.E] = result.Count; low.Remove(ev.E); }
                result.Add(ev);
            }
            result.RemoveAll(ev => ev == null);
            result.AddRange(low.Values);
            if (same.Count == 0) return result;
            foreach (var pair in s.Map.Where(p => same.ContainsKey(p.Value)).ToList()) s.Map[pair.Key] = same[pair.Value];
            foreach (var ent in s.Base.Ents) { int to; if (same.TryGetValue(ent.Parent, out to)) ent.Parent = to; }
            s.Base.Ents.RemoveAll(e => same.ContainsKey(e.Id));
            foreach (int id in same.Keys) byEnt.Remove(id);
            return result;
        }

        private static bool SamePart(Dictionary<int, Ent> byEnt, int id, Ent b)
        {
            Ent a;
            return byEnt.TryGetValue(id, out a) && a.Prefab == b.Prefab && a.Parent == b.Parent &&
                (new Vector3(a.X, a.Y, a.Z) - new Vector3(b.X, b.Y, b.Z)).sqrMagnitude < MatchDistance * MatchDistance &&
                Quaternion.Angle(Quaternion.Euler(a.RX, a.RY, a.RZ), Quaternion.Euler(b.RX, b.RY, b.RZ)) < 5f;
        }

        private const float PartReach = 3.4f;         // metres between the pivots of building parts that can hold each other

        // can building part a have been put onto part b? Foundations share an edge, everything else is close enough
        private static Func<int, int, bool> Touching(Dictionary<int, Ent> byEnt)
        {
            var corners = new Dictionary<int, List<Vector3>>();
            Func<Ent, List<Vector3>> of = ent =>
            {
                List<Vector3> list;
                if (corners.TryGetValue(ent.Id, out list)) return list;
                Quaternion rot;
                Vector3 pos = EntWorld(Vector3.zero, 0f, ent, byEnt, out rot);
                list = new List<Vector3> { pos };
                if (ent.Corners != null) for (int i = 0; i + 1 < ent.Corners.Count; i += 2) list.Add(pos + rot * new Vector3(ent.Corners[i], 0f, ent.Corners[i + 1]));
                return corners[ent.Id] = list;
            };
            return (a, b) =>
            {
                Ent x, y;
                if (!byEnt.TryGetValue(a, out x) || !byEnt.TryGetValue(b, out y) || !x.Prefab.Contains("/building core/") || !y.Prefab.Contains("/building core/")) return false;
                List<Vector3> p = of(x), q = of(y);
                if (x.Corners == null) return (p[0] - q[0]).sqrMagnitude <= PartReach * PartReach;
                return y.Corners != null && p.Skip(1).Count(c => q.Skip(1).Any(d => Dist2D(c, d) < 0.15f)) >= 2;
            };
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

        private void WaitForAnswer(ulong uid, Session s, float seconds)
        {
            var ask = s.Ask;
            ask.Timeout?.Destroy();
            ask.Timeout = timer.Once(seconds, () =>
            {
                if (s.Ask != ask) return;
                var p = BasePlayer.FindByID(uid);
                if (p != null) Answer(p, false);
                else s.Ask = null;
            });
        }

        // The question makes way for the parts it is about: red where they stood, with their name, seen through walls. E brings it back
        private void ShowMistakes(BasePlayer player)
        {
            var s = SessionOf(player);
            var ask = s?.Ask;
            if (ask == null || ask.Shown) return;
            ask.Shown = true;
            WaitForAnswer(player.userID, s, AskTimeout * 4f);
            UiKit.Hide(player, AskUi);
            ShowAskHint(player, ask);
            MarkMistakes(player, s, ask, 0);
        }

        private static void ShowAskHint(BasePlayer player, Ask ask) =>
            UiKit.Panel(player, AskUi, "Hud", 0.5f, 1f, 0, -88, 420, 46, false, ui => AskHint(ui, ask.Earlier.Count - ask.Wanted.Count, ask.Wanted.Count));

        private static void AskHint(UiKit.Ui ui, int mistakes, int wanted) =>
            ui.Text(ui.Root, 8, 3, 404, 40, "<color=#FF5050>RED</color> mistake: " + mistakes + "   <color=#40FF40>GREEN</color> wanted: " + wanted + "\n<b>Look at a part + E</b> switches it   <b>R</b> done", 13, ui.T.Text, TextAnchor.MiddleCenter);

        // the gone part he looks at, -1 = none
        private static int AimedMistake(Session s, Ask ask, Vector3 eyes, Vector3 forward)
        {
            var byEnt = s.Base.Ents.ToDictionary(e => e.Id);
            int found = -1;
            float best = 9f;                          // degrees beside the middle of the part
            foreach (int id in ask.Earlier)
            {
                Ent ent;
                Quaternion rot;
                if (!byEnt.TryGetValue(id, out ent)) continue;
                var to = MiddleOf(s, ent, byEnt) - eyes;
                float off = Vector3.Angle(forward, to);
                if (to.magnitude > 60f || off >= best) continue;
                best = off;
                found = id;
            }
            return found;
        }

        private static Vector3 MiddleOf(Session s, Ent ent, Dictionary<int, Ent> byEnt)
        {
            Quaternion rot;
            var at = EntWorld(s.O, s.Yaw, ent, byEnt, out rot);
            var bounds = GameManager.server.FindPrefab(ent.Prefab)?.GetComponent<BaseEntity>()?.bounds;
            return bounds.HasValue ? at + rot * bounds.Value.center : at;
        }

        // what hangs on a mistake is one too, and what a wanted part hangs on is wanted
        private static void SwitchMistake(Session s, Ask ask, int id)
        {
            var byEnt = s.Base.Ents.ToDictionary(e => e.Id);
            bool wanted = !ask.Wanted.Contains(id);
            Ent ent;
            if (wanted)
                for (int x = id; x >= 0 && byEnt.TryGetValue(x, out ent); x = ent.Parent) { if (ask.Earlier.Contains(x)) ask.Wanted.Add(x); }
            else
                ask.Wanted.RemoveWhere(w =>
                {
                    for (int x = w; x >= 0 && byEnt.TryGetValue(x, out ent); x = ent.Parent) if (x == id) return true;
                    return false;
                });
        }

        // again every second until he answers or goes back
        private void MarkMistakes(BasePlayer player, Session s, Ask ask, int tick)
        {
            if (player == null || !player.IsConnected || s.Ask != ask || !ask.Shown) return;
            int aimed = AimedMistake(s, ask, player.eyes.position, player.eyes.HeadForward());
            AsAdmin(player, () =>
            {
                if (tick % 4 == 0) DrawModule(player, s.Base, MistakeSpot(s, ask), 1.1f);
                var byEnt = s.Base.Ents.ToDictionary(e => e.Id);
                foreach (int id in tick % 4 == 0 ? ask.Earlier.Take(40).Union(new[] { aimed }) : new[] { aimed })
                {
                    Ent ent;
                    if (!byEnt.TryGetValue(id, out ent)) continue;
                    var at = MiddleOf(s, ent, byEnt);
                    string name = ShortOf(ent.Prefab).Replace('.', ' ').Replace('_', ' ');
                    var colour = ask.Wanted.Contains(id) ? Green : Red;
                    if (tick % 4 == 0) player.SendConsoleCommand("ddraw.text", 1.1f, colour, at, "<size=16><b>" + name + "</b></size>");
                    if (id == aimed) player.SendConsoleCommand("ddraw.text", 0.3f, colour, at + Vector3.up * 0.35f, "<size=22><b>[E] " + (ask.Wanted.Contains(id) ? "wanted" : "mistake") + "</b></size>");
                }
            });
            timer.Once(0.25f, () => MarkMistakes(player, s, ask, tick + 1));
        }

        private static Spot MistakeSpot(Session s, Ask ask) =>
            new Spot { O = s.O, Yaw = s.Yaw, Bad = new HashSet<int>(ask.Earlier.Except(ask.Wanted)), Keep = ask.Wanted, Skip = new HashSet<int>(s.Base.Ents.Select(e => e.Id).Where(id => !ask.Earlier.Contains(id))) };

        private void ShowAsk(BasePlayer player, int count, int wanted = 0)
        {
            UiKit.Panel(player, AskUi, "Overlay", 0.5f, 0.5f, 0, 0, 420, wanted > 0 ? 276 : 232, true, ui =>
            {
                ui.Icon(ui.Root, "triangle-alert", 198, 20, 24, UiKit.Warn);
                ui.Text(ui.Root, 20, 50, 380, 26, "Were these parts a mistake?", 19, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Display);
                ui.Text(ui.Root, 30, 78, 360, 40, count + (count == 1 ? " part" : " parts") + " from earlier phases " + (count == 1 ? "is" : "are") + " gone. Yes: never shown again.\nNo: earlier phases show them, this one removes them.", 13, ui.T.Muted, TextAnchor.MiddleCenter);
                ui.Danger(ui.Root, 20, 136, 184, 36, count == 1 ? "Yes, a mistake" : "Yes, all mistakes", "base.ui ask yes");
                ui.Primary(ui.Root, 216, 136, 184, 36, count == 1 ? "No, part of the build" : "No, all wanted", "base.ui ask no", UiKit.Build, null, 13);
                if (wanted > 0) ui.Primary(ui.Root, 20, 180, 380, 36, "Save my choice: " + (count - wanted) + (count - wanted == 1 ? " mistake, " : " mistakes, ") + wanted + " wanted", "base.ui ask picked", UiKit.Success, "check", 13);
                ui.Secondary(ui.Root, 20, wanted > 0 ? 224 : 180, 380, 36, count == 1 ? "Show me the part first" : "Show me, I decide for each part", "base.ui ask show", "search", 13);
            });
        }

        // yes: the removed parts vanish from the earlier phases too; no: they stay there and this phase removes them
        private void Answer(BasePlayer player, bool yes, bool picked = false)
        {
            UiKit.Hide(player, AskUi);
            var s = SessionOf(player);
            if (s == null || s.Ask == null) { SendReply(player, "No open question."); return; }
            var ask = s.Ask;
            s.Ask = null;
            ask.Timeout?.Destroy();
            Commit(player, s, ask.Events, ask.Label, ask.Finish, picked && ask.Wanted.Count < ask.Earlier.Count ? new HashSet<int>(ask.Earlier.Except(ask.Wanted)) : yes ? ask.Earlier : null, ask.World);
        }

        private void Commit(BasePlayer player, Session s, List<Ev> events, string label, bool finish, HashSet<int> purge, List<BaseEntity> world, bool auto = false)
        {
            var b = s.Base;
            if (b.Before != null && !auto)
            {
                // the changes are in the last phase now; a finished base is finished again
                finish |= b.Before.Finished;
                b.Quick = b.Before.Quick;
                b.Before = null;
            }
            if (!s.Backup && !BasesOf(player).Contains(b))
            {
                string name = b.Name;
                for (int n = 2; FindBase(player, b.Name) != null; n++) b.Name = name + "-" + n;
                BasesOf(player).Add(b);
            }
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
            ReadContents(s);
            var phase = new Phase { Name = label, End = b.Events.Count, Saved = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), Open = auto };
            b.Phases.Add(phase);
            s.Label = auto ? s.Label : null;
            FillStats(b, phase, world);
            CaptureWires(s, phase, world);
            if (finish) { b.Finished = true; s.Tracking = false; }
            s.Pending.Clear();
            if (s.Backup) { StoreAnchor(s); InvalidateCaches(b); return; }
            if (s.Selecting && s.P1 != null || b.HasArea) StoreArea(s);
            s.Selecting = false;
            UiKit.Hide(player, AreaUi);
            StoreAnchor(s);
            if (!RelateToPlot(player, b, s.O)) b.On = null;
            InvalidateCaches(b);
            SaveData();
            if (auto || s.Only != null) return;       // the quick save has its own answer
            string next = finish ? "Base finished, recording ended."
                : s.Tracking ? "Now running: phase " + b.Phases.Count + " (being recorded)."
                : "Next phase: " + b.Phases.Count + ". Keep building, then /base save.";
            SendReply(player, "<color=#40ff40>" + b.Name + ": " + PhaseText(b, b.Phases.Count - 1) + " saved</color>" + (finish ? " (done)" : "") + ": " +
                added + " new, " + graded + " Upgrades, " + removed + " demolished" + (purge != null ? ", earlier phases overwritten" : "") +
                ". State: " + phase.Blocks + " parts, " + phase.Deployables + " Deployables, " + phase.Tcs + " TCs.\n" + VersionText(player, b) + next + (finish ? "" : "\n" + PhaseHelp));
        }

        private void FillStats(BaseSave b, Phase p, List<BaseEntity> world)
        {
            var st = Replay(b, p.End);
            var byEnt = b.Ents.ToDictionary(x => x.Id);
            var cost = new Dictionary<string, float>();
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
                    AddBlock(cost, con, pair.Value.Grade, pair.Value.Skin);
                    continue;
                }
                if (ent.Prefab.Contains("cupboard.tool")) p.Tcs++;
                ItemDefinition def;
                if (!_deployItem.TryGetValue(pid, out def)) continue;
                p.Deployables++;
                AddRecipe(cost, def, 1f);
            }
            foreach (var pair in cost) p.Cost[pair.Key] = Mathf.CeilToInt(pair.Value - 0.01f);
            if (world != null) p.Upkeep = UpkeepOf(world);
        }

        // per day
        private static List<ItemAmount> UpkeepOfTc(BuildingPrivlidge tc)
        {
            var list = new List<ItemAmount>();
            tc.CalculateUpkeepCostAmounts(list);
            var building = tc.GetBuilding();
            if (list.Count == 0 && building != null)
            {
                // the server's cached upkeep is still empty right after building: add it up per part
                float parts = tc.CalculateUpkeepCostFraction(false), doors = tc.CalculateUpkeepCostFraction(true);
                foreach (var d in building.decayEntities) d.CalculateUpkeepCostAmounts(list, tc.GetEntityUpkeepMultiplier(d, parts, doors));
            }
            return list;
        }

        // twig first, then the upgrade
        private static void AddBlock(Dictionary<string, float> into, Construction con, int grade, ulong skin)
        {
            var twig = con.GetGrade(BuildingGrade.Enum.Twigs, 0);
            var up = grade > 0 ? con.GetGrade((BuildingGrade.Enum)grade, skin) : null;
            foreach (var g in new[] { twig, up }) if (g != null) foreach (var a in g.CostToBuild()) AddTo(into, a.itemDef.shortname, a.amount);
        }

        // what one item costs to craft (external walls come in threes); placeable ingredients like the ladder of a hatch count as their own ingredients
        private static void AddRecipe(Dictionary<string, float> into, ItemDefinition def, float times)
        {
            var bp = ItemManager.FindBlueprint(def);
            if (bp == null) return;
            foreach (var a in bp.ingredients)
            {
                float amount = a.amount * times / Mathf.Max(1, bp.amountToCreate);
                if (a.itemDef.GetComponent<ItemModDeployable>() != null && ItemManager.FindBlueprint(a.itemDef) != null) AddRecipe(into, a.itemDef, amount);
                else AddTo(into, a.itemDef.shortname, amount);
            }
        }

        private static void AddTo(Dictionary<string, float> into, string key, float amount)
        {
            float had;
            into.TryGetValue(key, out had);
            into[key] = had + amount;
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

        // ---------- load: the tool with preview ----------

        private void Load(BasePlayer player, string name, string phaseText, string modeText)
        {
            if (string.IsNullOrEmpty(name)) { ListBases(player); return; }
            _editNext.Remove(player.userID);
            var b = FindBase(player, name);
            if (b == null) { SendReply(player, "No base '" + name + "'. /base list"); return; }
            if (b.Phases.Count == 0) { SendReply(player, "'" + b.Name + "' has no saved phase yet."); return; }
            // a raid needs the whole base; everywhere else the build starts with the first phase
            bool raid = RoomOf(player.userID) != 0;
            int phase = raid ? b.Phases.Count : 1;
            if (phaseText != null)
            {
                string p = phaseText.ToLowerInvariant();
                if (p == "final" || p == "finish" || p == "last" || p == "fertig") phase = b.Phases.Count;
                else if (!int.TryParse(phaseText, out phase) || ++phase < 1 || phase > b.Phases.Count)
                {
                    SendReply(player, "Phase 0-" + (b.Phases.Count - 1) + " or final.");
                    return;
                }
            }
            int mode = DefaultMode;
            if (modeText != null && (!int.TryParse(modeText, out mode) || mode < 1 || mode > 3))
            {
                SendReply(player, "Mode 1, 2 or 3 (1 = ignores terrain, 2 = adjusts height, 3 = flat only).");
                return;
            }
            // No phase named: the whole base, on the own island at once, elsewhere with the placement tool. One phase of a base that
            // stands here (the one being recorded, or any built copy near the player): swapped in place. A mode named: always the tool.
            // raid room: always the tool, a second copy of a base (or the same base of a teammate) must never be replaced
            var plot = raid || modeText != null ? null : Lobby?.Call("PlotInfo", player) as object[];
            var s = SessionOf(player);
            bool place = raid || phaseText == null || modeText != null || plot != null && b.Phases.Count == 1;
            if (place && s != null && s.Base == b) SaveRunning(player, s);      // the new copy is recorded from then on
            if (!place && s != null && s.Base == b && s.HasAnchor && Standing(s) && Dist2D(player.transform.position, s.O) <= CopyRange) { PreviewInPlace(player, s, phase); return; }
            var copy = place ? null : FindCopy(player, b);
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
            if (plot != null && LoadOnPlot(player, b, phaseText == null ? b.Phases.Count : phase, plot)) return;
            if (FootprintOf(player, b, phase) == null) { SendReply(player, "Phase " + (phase - 1) + " of '" + b.Name + "' has no foundation."); return; }
            var item = ItemManager.CreateByName(ToolItem, 1);
            if (item == null) { SendReply(player, "Tool item '" + ToolItem + "' is missing in the game."); return; }
            item.name = ToolPrefix + b.Name + PhaseTag + (phase - 1) + ModeTag + mode;
            item.MarkDirty();
            foreach (var old in player.inventory.containerMain.itemList.Concat(player.inventory.containerBelt.itemList).Where(IsTool).ToList()) { old.RemoveFromContainer(); old.Remove(); }
            if (!item.MoveToContainer(player.inventory.containerBelt)) player.GiveItem(item);
            Unlock(PreviewOf(player));                // an old locked hologram would hide the new footprint
            CloseMain(player);
            SendReply(player, "Tool '" + b.Name + "' phase " + (phase - 1) + " in your inventory. In hand: preview, left click = build, middle click = menu.");
        }

        private static bool HoldsTool(BasePlayer player)
        {
            var item = player != null ? player.GetActiveItem() : null;
            return item != null && IsTool(item);
        }

        private static bool IsTool(Item item) => item.info.shortname == ToolItem && item.name != null && item.name.StartsWith(ToolPrefix);

        // the tool's name: "Base: Name | Phase 2 | Modus 3"
        private Footprint HeldFootprint(BasePlayer player, out int mode)
        {
            mode = DefaultMode;
            if (!HoldsTool(player)) return null;
            string rest = player.GetActiveItem().name.Substring(ToolPrefix.Length);
            int tag = rest.LastIndexOf(ModeTag), tagLen = ModeTag.Length; if (tag < 0) { tag = rest.LastIndexOf(LegacyModeTag); tagLen = LegacyModeTag.Length; }
            if (tag >= 0)
            {
                int.TryParse(rest.Substring(tag + tagLen), out mode);
                rest = rest.Substring(0, tag);
            }
            if (mode < 1 || mode > 3) mode = DefaultMode;
            int phase = 1;
            tag = rest.LastIndexOf(PhaseTag);
            if (tag >= 0)
            {
                if (int.TryParse(rest.Substring(tag + PhaseTag.Length), out phase)) phase++; // the name counts from 0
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
            fp = new Footprint { Name = b.Name + PhaseTag + (phase - 1), Base = b, Phase = phase, Rigid = other };
            foreach (var e in found)
                fp.Foundations.Add(new Piece
                {
                    Prefab = e.Prefab, X = e.X - cx, Y = e.Y - minY, Z = e.Z - cz, Yaw = e.RY, Grade = st[e.Id].Grade, Skin = st[e.Id].Skin,
                    Top = e.Top, Corners = e.Corners, Group = e.Group, Ent = e.Id,
                    Sink = !standing.Any(o => new Vector2(o.X - e.X, o.Z - e.Z).magnitude <= 1.8f && o.Y >= e.Y + e.Top - 0.5f && o.Y <= e.Y + e.Top + 3.5f)
                });
            AddSolids(fp, b, st);
            _footCache[key] = fp;
            return fp;
        }

        // every building part the base has in this phase or at its end, hung on its nearest foundation: the TC range
        // of a base comes from all its blocks, not only from its foundations
        private static void AddSolids(Footprint fp, BaseSave b, Dictionary<int, State> now)
        {
            var end = Replay(b, b.Events.Count);
            var parts = b.Ents.Where(e => { State x; return e.Parent < 0 && (now.TryGetValue(e.Id, out x) && x.Built || end.TryGetValue(e.Id, out x) && x.Built); }).ToList();
            var withTc = new HashSet<int>(parts.Where(e => e.Prefab.Contains("cupboard.tool")).Select(e => e.Group));
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            foreach (var e in parts)
            {
                Bounds box;
                bool block = BlockBounds(e.Prefab, out box);
                if (!block && (e.Prefab.Contains("/building core/") || e.Prefab.Contains("external") || e.Prefab.Contains("barricade"))) continue;
                int foot = 0;
                float best = float.MaxValue;
                for (int i = 0; i < fp.Foundations.Count; i++)
                {
                    var f = byEnt[fp.Foundations[i].Ent];
                    float d = f == e ? -1f : new Vector2(f.X - e.X, f.Z - e.Z).sqrMagnitude;
                    if (d < best) { best = d; foot = i; }
                }
                var on = byEnt[fp.Foundations[foot].Ent];
                if (!block)
                {
                    if (best < GapReach * GapReach && e.Y < on.Y + on.Top - 0.05f) fp.OnGround.Add(new KeyValuePair<int, Vector3>(foot, new Vector3(e.X - on.X, e.Y - on.Y, e.Z - on.Z)));
                    continue;
                }
                var s = new Solid { Foot = foot, Off = new Vector3(e.X - on.X, e.Y - on.Y, e.Z - on.Z), Rot = Quaternion.Euler(e.RX, e.RY, e.RZ), Box = box, Tc = withTc.Contains(e.Group) };
                fp.Solids.Add(s);
                fp.Reach = Mathf.Max(fp.Reach, new Vector2(e.X - byEnt[fp.Foundations[0].Ent].X, e.Z - byEnt[fp.Foundations[0].Ent].Z).magnitude + box.extents.magnitude + box.center.magnitude);
            }
        }

        private const float GapReach = 3.5f;          // metres from a foundation: still inside the base, not somewhere in front of it

        private static readonly Dictionary<string, Bounds?> BoundsOf = new Dictionary<string, Bounds?>();

        // the box of a building block as its prefab has it, the same the game measures building privilege with
        private static bool BlockBounds(string prefab, out Bounds box)
        {
            Bounds? known;
            if (!BoundsOf.TryGetValue(prefab, out known))
            {
                var go = prefab.Contains("/building core/") ? GameManager.server.FindPrefab(prefab) : null;
                var block = go != null ? go.GetComponent<BuildingBlock>() : null;
                BoundsOf[prefab] = known = block != null ? (Bounds?)block.bounds : null;
            }
            box = known ?? new Bounds();
            return known != null;
        }

        private void Place(BasePlayer player, Footprint fp, int mode, PreviewState state)
        {
            bool locked = state.Locked != null;
            if (locked) fp = state.LockedFp;
            var plan = locked ? state.Locked : MakePlan(player, fp, mode, state, null);
            if (plan == null) { SendReply(player, "Look at the ground (max. " + AimRange + " m)."); return; }
            if (locked) RoomRules(player, fp, plan);  // it may be minutes old, others have built since
            if (Refused(plan) != null)
            {
                AsAdmin(player, () => DrawPlan(player, fp, plan, 6f));
                SendReply(player, "Can't build here: " + Refused(plan) + ". The red foundations show where.");
                return;
            }
            Unlock(state);
            state.SnapMenuOpen = state.MenuOpen = false;
            UiKit.Hide(player, MenuUi);
            long mark = UndoPoint(player, "before placing '" + fp.Base.Name + "'") ? UndoMark(player) : 0;
            if (state.Clear) ClearObstacles(player, plan);
            StartJob(player, fp, plan, mark);
        }

        // ---------- the animated build ----------

        private const string BuildUi = "base.build";

        private class Job
        {
            public readonly Dictionary<int, KeyValuePair<List<Stored>, Reg>> Kept = new Dictionary<int, KeyValuePair<List<Stored>, Reg>>(); // preview: contents and registration of the boxes
            public readonly Dictionary<int, ulong> Owners = new Dictionary<int, ulong>();   // preview: who built the part
            public readonly List<KeyValuePair<Session, Dictionary<int, int>>> Others = new List<KeyValuePair<Session, Dictionary<int, int>>>(); // preview: recordings of teammates, our part -> theirs
            public BasePlayer Player;
            public ulong Owner;
            public int Room;                          // raid room it was started in, 0 = none
            public HashSet<ulong> Team;               // authorised on TCs, turrets and code locks
            public string Code;                       // of every code lock
            public List<Box> Planned;                 // raid room: what it will place, counts as built for everyone else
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
            public float SafeUntil;                   // the game's ground checks leave its parts alone until then
            public float Speed = DefaultSpeed, Budget, NextUi;
            public bool Fake, Paused, Closed;
            public bool AtOnce;                       // BuildNow is putting it up
            public bool Island;                       // on a build island: nothing is put on the plots of others
            public int Told;                                                    // so many missing parts he knows about
            public HashSet<int> Left = new HashSet<int>();                      // parts left out because of that
            public long Mark;                         // the island before it was placed, for /undo as soon as it stands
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
                // a turret or battery that was away has lost its wires
                if (job.Wired > 0) ApplyWires(job, job.Base.Phases[job.Wired - 1]);
            }
            catch (Exception e) { PrintWarning("Roof X-Ray failed: " + e.Message); }
            finally { _quiet = false; }
        }

        private void StartJob(BasePlayer player, Footprint fp, Plan plan, long mark = 0)
        {
            var b = fp.Base;
            var byEnt = b.Ents.ToDictionary(x => x.Id);
            // base frame from the first foundation: its plan rotation is the view yaw plus its own yaw
            var p0 = fp.Foundations[0];
            Ent e0 = byEnt[p0.Ent];
            float yaw = plan.Rotations[0].eulerAngles.y - p0.Yaw;
            Vector3 o = plan.Positions[0] - YawQ(yaw) * new Vector3(e0.X, e0.Y, e0.Z);
            var job = BeginJob(player, b, o, yaw, fp.Phase - 1);
            job.Mark = mark;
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
            if (job.Room != 0) job.Planned = BoxesOf(fp, plan.Positions, yaw);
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
            catch (Exception e) { PrintWarning("Support foundations failed: " + e.Message); }
            finally { _quiet = false; }
        }

        // a build of base b standing at o with yaw; the session follows it (anchor, net ids)
        private Job BeginJob(BasePlayer player, BaseSave b, Vector3 o, float yaw, int phaseIndex)
        {
            var byEnt = b.Ents.ToDictionary(x => x.Id);
            var job = new Job { Player = player, Owner = player.userID, Base = b, O = o, Yaw = yaw, ByEnt = byEnt, PhaseIndex = phaseIndex };
            job.Room = RoomOf(job.Owner);
            job.Island = Builds(player);
            job.Team = TeamOf(job.Owner);
            job.Code = UnityEngine.Random.Range(1000, 10000).ToString();
            if (job.Room != 0) job.Speed = RaidSpeed;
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
            // raid room: main base and FOB one after the other, the first one must not stay half built
            if (_jobs.TryGetValue(player.userID, out old)) { if (old.Room != 0 && !old.Closed) FinishJob(old); else { old.Closed = true; XRay(old); } }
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
            RelateToPlot(player, b, o);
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
            if (EditNow(player, job)) return;
            ShowBuildUi(player, job);
            if (player.IsConnected) SendReply(player, "Building '" + b.Name + "', " + PhaseText(b, job.PhaseIndex) + " (last: " + (b.Phases.Count - 1) + "), " + F(job.Speed) + " parts/s." +
                (b.Ents.Any(e => e.Prefab.Contains("/locks/")) ? " Code of all locks: " + job.Code + "." : "") +
                (job.Restore ? "\nPreview on your base: step through phases in the menu, \"Back\" (/phase back) restores the base and recording continues." : ""));
        }

        // placed to be changed (StartEdit)?
        private bool EditNow(BasePlayer player, Job job)
        {
            BaseSave edit;
            if (job.Restore || job.Room != 0 || !_editNext.TryGetValue(player.userID, out edit) || edit != job.Base) return false;
            _editNext.Remove(player.userID);
            CompleteBuild(player);
            Edit(player, job.S, edit.Before ?? Clone(edit));
            return true;
        }

        // what is left of a build at once, with its real look and nothing left out; the job is over
        private void FinishJob(Job job)
        {
            RealLook(job);
            job.XRay = false;
            while (!job.Closed && job.Cursor < job.Target) Step(job, true);      // closed: it stays as he left it
            XRay(job);
            EndJob(job);
        }

        // ---------- the whole build of an island up, down or to its middle, as it stands: /raise and the tools of PlotTools ----------

        private readonly Dictionary<ulong, float> _raised = new Dictionary<ulong, float>();   // time of the last backup before a move
        private const float FoundationReach = 2.9f;   // the game connects new foundations while the ground is at most 3 m under their top

        [ChatCommand("raise")]
        private void CmdRaise(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            var plot = Lobby?.Call("PlotInfo", player) as object[];
            if (plot == null) { SendReply(player, "/raise works on a build island."); return; }
            if (!(bool)plot[3]) { SendReply(player, "Only the owner of this island and his team can do that."); return; }
            var p = IslandAt((Vector3)plot[1], (float)plot[2]);
            var parts = IslandParts(p, Raisable);
            float up, down;
            if (!RaiseRange(parts.Select(e => e as BuildingBlock).Where(IsFoundation), at => TerrainMeta.HeightMap.GetHeight(at), out up, out down)) { SendReply(player, "No foundation here."); return; }
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string range = "Possible from here: " + up.ToString("0.##", inv) + " m up, " + down.ToString("0.##", inv) + " m down.";
            float dy = 0f;
            string word = args.Length == 1 ? args[0].ToLowerInvariant().Replace(',', '.') : "";
            if (word == "max") dy = up;
            else if (word == "min") dy = -down;
            else if (!float.TryParse(word, System.Globalization.NumberStyles.Float, inv, out dy) || float.IsNaN(dy) || dy == 0f)
            {
                SendReply(player, "<color=#ffd966>/raise 0.1</color>  the whole base 10 cm up, any number from 0.01  ·  <color=#ffd966>/raise -0.1</color>  down  ·  <color=#ffd966>/raise max</color>\n" + range);
                return;
            }
            float wanted = dy;
            dy = Mathf.Clamp(dy, -down, up);
            if (Mathf.Abs(dy) < 0.01f) { SendReply(player, (wanted > 0f ? "It cannot go higher: new foundations would no longer reach the ground. " : "It cannot go lower: the ground would come through the foundations. ") + range); return; }
            string no = PlotMove(player, p, parts, Vector3.up * dy, "before /raise");
            if (no != null) { SendReply(player, no != "" ? no : "A preview or a load is still running here. End it first (/phase back, or \"Build all\" and \"Real look\" in the build menu)."); return; }
            SendReply(player, "<color=#40ff40>Base moved " + Mathf.Abs(dy).ToString("0.##", inv) + " m " + (dy > 0f ? "up" : "down") + "</color>, " + parts.Count + " parts" + (Mathf.Abs(wanted - dy) > 0.01f ? " (as far as it goes)" : "") + ". Back: /undo or /raise " + (-dy).ToString("0.##", inv));
        }

        private static bool Raisable(BaseEntity e) => !e.IsDestroyed && e.net != null && e.GetParentEntity() == null && !(e is BasePlayer) && !(e is BaseVehicle) && !(e is PlayerBoat) && !(e is BoatBuildingBlock) && (e.OwnerID != 0 || e is DecayEntity && ((DecayEntity)e).buildingID != 0);

        // how far all of them can go up (every corner still reaches the ground) and down (no top under the ground)
        private static bool RaiseRange(IEnumerable<BuildingBlock> foundations, Func<Vector3, float> ground, out float up, out float down)
        {
            up = down = float.MaxValue;
            foreach (var f in foundations)
            {
                var spots = f.ShortPrefabName.Contains("triangle") ? new[] { new Vector3(-1.5f, 0f, 0f), new Vector3(1.5f, 0f, 0f), new Vector3(0f, 0f, 2.6f) }
                    : new[] { new Vector3(-1.5f, 0f, -1.5f), new Vector3(1.5f, 0f, -1.5f), new Vector3(-1.5f, 0f, 1.5f), new Vector3(1.5f, 0f, 1.5f) };
                foreach (var spot in spots)
                {
                    var at = f.transform.TransformPoint(spot);
                    float above = at.y - ground(at);
                    up = Mathf.Min(up, FoundationReach - above);
                    down = Mathf.Min(down, above - 0.05f);
                }
            }
            if (up == float.MaxValue) return false;
            up = Mathf.Max(0f, up);
            down = Mathf.Max(0f, down);
            return true;
        }

        // Moves the build as it stands, with an undo state first. null = done, "" = a preview or a load is running there, else why not
        private string PlotMove(BasePlayer player, Vector4 plot, List<BaseEntity> parts, Vector3 shift, string why)
        {
            var set = new HashSet<BaseEntity>(parts);
            if (Halfway(plot, set)) return "";
            bool undo = UndoPoint(player, plot, why, true);
            long mark = UndoMark(player);
            // small steps one after the other share one backup, or they would push the older ones out
            float last;
            if (!_raised.TryGetValue(player.userID, out last) || Time.realtimeSinceStartup - last > 600f)
            {
                Backup(player, plot, why);
                _raised[player.userID] = Time.realtimeSinceStartup;
            }
            // what would end up on the plot of somebody else goes, and stays in a save
            var foreign = shift.x == 0f && shift.z == 0f ? new List<BaseEntity>() : parts.Where(e => Foreign(player.userID, e.transform.position + shift)).ToList();
            if (foreign.Count > 0)
            {
                var whole = StoreAs(player, PlotParts(plot, plot.w), FreeName(player, MoveName));
                if (whole == null) return "It could not be saved, so nothing was moved.";
                whole.Desc = "Safety copy from before a move";
                string kept = KeepCopy(player, whole, MoveName);
                if (!Flush()) return "It could not be saved, so nothing was moved.";
                Wipe(foreign);
                parts.RemoveAll(foreign.Contains);
                SendReply(player, "<color=#ff8040>" + foreign.Count + (foreign.Count == 1 ? " part was" : " parts were") + " left out:</color> on a plot of somebody else. '" + kept + "' in your bases still has them.");
            }
            // who stands in the build goes along, or he is in the floor or falls
            var riders = new List<BasePlayer>();
            foreach (var other in BasePlayer.activePlayerList)
            {
                if (OnPlot(other.transform.position, plot, plot.w)) EndZones(other.userID);      // hidden parts come back first
                RaycastHit hit;
                if (other.IsFlying || other.isMounted || other.IsDead()) continue;
                if (shift.y > 0f && OnPlot(other.transform.position, plot, plot.w) || Physics.Raycast(other.transform.position + Vector3.up * 0.3f, Vector3.down, out hit, 1f, _constructionMask) && set.Contains(hit.GetEntity())) riders.Add(other);
            }
            Raise(parts, shift);
            foreach (var other in riders) other.Teleport(other.transform.position + shift + Vector3.up * 0.05f);
            SaveData();
            if (undo && player.IsConnected) AdminChatCommands?.Call("IslandStep", player, mark);
            return null;
        }

        // What hangs on a part (locks, lights) goes with it. Games do not move standing building parts on their own, so everybody near
        // gets them anew. The recordings move along: for them nothing has changed.
        private void Raise(List<BaseEntity> parts, Vector3 shift)
        {
            var ids = new HashSet<ulong>(parts.Select(e => e.net.ID.Value));
            foreach (var e in parts) e.transform.position += shift;
            Physics.SyncTransforms();
            foreach (var e in parts)
            {
                var block = e as BuildingBlock;
                if (block != null) BuildingManager.server.RefreshBuildingBlock(block);
                e.InvalidateNetworkCache();
                if (shift.x == 0f && shift.z == 0f) continue;
                BaseEntity.Query.Server.Move(e);
                e.UpdateNetworkGroup();               // the map is sent to the players in squares
            }
            foreach (var s in _sessions.Values.Where(x => x.HasAnchor && x.Map.Keys.Any(ids.Contains)).ToList())
            {
                s.O += shift;
                StoreAnchor(s);
                s.Base.RX += shift.x; s.Base.RY += shift.y; s.Base.RZ += shift.z;
            }
            foreach (var job in _jobs.Values) if (job.Live.Values.Any(e => e != null && e.net != null && ids.Contains(e.net.ID.Value))) job.O += shift;
            _zones.Clear();
            foreach (var player in BasePlayer.activePlayerList)
            {
                var connection = player.net != null ? player.net.connection : null;
                if (connection == null || !player.IsConnected) continue;
                foreach (var e in parts)
                {
                    if (!player.net.subscriber.IsSubscribed(e.net.group)) continue;
                    var tree = new List<BaseEntity>();
                    AddTree(e, new HashSet<ulong>(), tree);
                    foreach (var one in tree) one.DestroyOnClient(connection);
                    e.SendAsSnapshotWithChildren(player, false);
                }
            }
        }

        // RCON: a small base with cupboard, box and lock in the air goes up; places, links, zone and recording must fit afterwards
        [ConsoleCommand("base.raisetest")]
        private void CcRaiseTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || _testing) return;
            _testing = true;
            ClearTest();
            _bases[TestId] = new List<BaseSave>();
            var problems = new List<string>();
            try
            {
                var at = new Vector3(0f, 700f, 400f);
                var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at + Vector3.up * 30f) as BasePlayer;
                bot.enableSaving = false;
                bot.userID = TestId;
                bot.UserIDString = TestId.ToString();
                bot.Spawn();
                var parts = new List<BaseEntity>();
                var s = OpenSession(bot, new BaseSave { Name = "raisetest" });
                s.Tracking = true;
                Action<string, float, float> build = (name, x, yaw) =>
                {
                    var b = (BuildingBlock)GameManager.server.CreateEntity("assets/prefabs/building core/" + name + ".prefab", at + Vector3.right * x, YawQ(yaw));
                    b.OwnerID = TestId;
                    b.grounded = true;
                    b.Spawn();
                    if (parts.Count == 0) b.AttachToBuilding(BuildingManager.server.NewBuildingID()); else b.AttachToBuilding((DecayEntity)parts[0]);
                    parts.Add(b);
                    TrackBuilt(bot, b);
                };
                Func<string, float, BaseEntity> put = (item, x) =>
                {
                    var e = GameManager.server.CreateEntity(DeployPrefab(item), at + new Vector3(x, 0.05f, 0f));
                    e.OwnerID = TestId;
                    e.Spawn();
                    ((DecayEntity)e).AttachToBuilding((DecayEntity)parts[0]);
                    parts.Add(e);
                    TrackBuilt(bot, e);
                    return e;
                };
                build("foundation/foundation", 0f, 0f);
                build("foundation/foundation", 3f, 0f);
                build("wall/wall", 4.5f, 0f);
                put("cupboard.tool", 0f);
                var box = (StorageContainer)put("box.wooden.large", 3f);
                Put(ItemManager.CreateByName("wood", 555), box.inventory, 2);
                var padlock = GameManager.server.CreateEntity(DeployPrefab("lock.code"));
                padlock.OwnerID = TestId;
                padlock.SetParent(box, box.GetSlotAnchorName(BaseEntity.Slot.Lock));
                padlock.Spawn();
                box.SetSlot(BaseEntity.Slot.Lock, padlock);
                TrackBuilt(bot, padlock);
                if (SavePhase(bot, s, "a", false, true) != Saved.Done) problems.Add("could not save the first phase");
                Func<int> links = () => { int n = 0; foreach (var b in parts.OfType<BuildingBlock>()) foreach (var l in b.GetEntityLinks()) n += l.connections.Length; return n; };
                Func<float, bool> blocked = y => bot.GetBuildingPrivilege(new OBB(at + Vector3.up * y, Quaternion.identity, new Bounds(Vector3.zero, Vector3.one * 0.02f)), false, 0f, null, false) != null;
                Physics.SyncTransforms();
                float high = 0f;
                while (high < 40f && blocked(high)) high += 0.25f;
                int linked = links();
                uint building = ((DecayEntity)parts[0]).buildingID;
                var was = parts.Concat(new[] { padlock }).ToDictionary(e => e, e => e.transform.position);
                Raise(parts, Vector3.up * 1.5f);
                if (was.Any(x => x.Key.IsDestroyed || Vector3.Distance(x.Key.transform.position, x.Value + Vector3.up * 1.5f) > 0.01f)) problems.Add("not everything went up by the same");
                if (links() != linked || linked == 0 || parts.OfType<DecayEntity>().Any(e => e.buildingID != building)) problems.Add("links " + linked + " -> " + links() + " or buildings changed");
                if (box.inventory.GetAmount(-151838493, false) != 555) problems.Add("the box lost its content");
                if (!blocked(high + 1f) || blocked(high + 1.75f)) problems.Add("the building blocked zone did not go along (ended at " + high + ")");
                var again = SavePhase(bot, s, "b", false, true);
                if (again != Saved.NoChanges) problems.Add("the recording sees changes: " + again);
                was = parts.Concat(new[] { padlock }).ToDictionary(e => e, e => e.transform.position);
                Raise(parts, Vector3.up * 0.01f);
                if (was.Any(x => Mathf.Abs(x.Key.transform.position.y - x.Value.y - 0.01f) > 0.001f)) problems.Add("a step of 1 cm is not exact");
                Raise(parts, Vector3.up * -0.01f);
                was = parts.Concat(new[] { padlock }).ToDictionary(e => e, e => e.transform.position);
                Raise(parts, new Vector3(20f, 0f, -7f));
                if (was.Any(x => Vector3.Distance(x.Key.transform.position, x.Value + new Vector3(20f, 0f, -7f)) > 0.01f) || links() != linked || SavePhase(bot, s, "c", false, true) != Saved.NoChanges) problems.Add("a move to the side: places, links or the recording are off");
                Raise(parts, new Vector3(-20f, 0f, 7f));
                var tally = Count(parts.Concat(new[] { padlock }));
                int doors;
                if (tally.Parts != 3 || tally.Count.Count != 3 || !tally.Count.TryGetValue("lock.code", out doors) || doors != 1 || !tally.Count.ContainsKey("cupboard.tool") || !tally.Count.ContainsKey("box.wooden.large")) problems.Add("checklist counts " + tally.Parts + " parts, " + string.Join(", ", tally.Count.Select(x => x.Value + " " + x.Key)));
                if (tally.Deploy["wood"] != 1250f || tally.Deploy["metal.fragments"] != 150f || tally.Build.Count == 0 || tally.Upkeep.Count == 0) problems.Add("checklist cost " + string.Join(", ", tally.Deploy.Select(x => x.Value + " " + x.Key)) + ", upkeep " + tally.Upkeep.Count);
                var three = new Dictionary<string, float>();
                AddRecipe(three, ItemManager.FindItemDefinition("wall.external.high.stone"), 3f);
                if (Mathf.Abs(three["stones"] - 4000f) > 0.1f) problems.Add("three external walls cost " + three["stones"]);
                float up, down;
                RaiseRange(parts.Select(e => e as BuildingBlock).Where(IsFoundation), p => at.y + 1.5f - 0.94f, out up, out down);
                if (Mathf.Abs(up - 1.96f) > 0.01f || Mathf.Abs(down - 0.89f) > 0.01f) problems.Add("range " + up + " up, " + down + " down");
            }
            catch (Exception e) { problems.Add(e.ToString()); }
            finally
            {
                ClearTest();
                _bases.Remove(TestId);
                _sessions.Remove(TestId);
                SaveData();
                _testing = false;
            }
            Puts("raisetest: " + (problems.Count == 0 ? "PASS" : "FAIL\n  " + string.Join("\n  ", problems)));
        }

        // ---------- buildings by what really touches ----------

        // The game keeps a building together until a part of it is removed, even when parts of it do not touch (glued by older
        // symmetry copies or saves). Every group of linked blocks becomes a building of its own, the biggest keeps the number.
        private static int Regroup(BuildingManager.Building building)
        {
            if (building == null || building.buildingBlocks == null || building.buildingBlocks.Count < 2) return 1;
            var left = new HashSet<BuildingBlock>(building.buildingBlocks.Where(b => b != null && !b.IsDestroyed));
            var groups = new List<List<BuildingBlock>>();
            while (left.Count > 0)
            {
                var group = new List<BuildingBlock> { left.First() };
                left.Remove(group[0]);
                for (int i = 0; i < group.Count; i++)
                    foreach (var link in group[i].GetEntityLinks())
                        foreach (var other in link.connections)
                        {
                            var next = other.owner as BuildingBlock;
                            if (next != null && left.Remove(next)) group.Add(next);
                        }
                groups.Add(group);
            }
            if (groups.Count < 2) return 1;
            var things = building.decayEntities.Where(e => e != null && !e.IsDestroyed && !(e is BuildingBlock)).ToList();
            foreach (var group in groups.OrderByDescending(g => g.Count).Skip(1))
            {
                uint id = BuildingManager.server.NewBuildingID();
                foreach (var block in group) block.AttachToBuilding(id);
            }
            // doors, boxes and cupboards follow the block they stand at
            foreach (var e in things)
            {
                uint was = e.buildingID;
                e.AttachToBuilding(null);
                if (e.buildingID == 0) e.AttachToBuilding(was);
            }
            return groups.Count;
        }

        // called by AdminChatCommands (/merge)
        private string RegroupAround(Vector3 at, float radius)
        {
            var found = BuildingManager.server.buildingDictionary.Values.Where(b => b.buildingBlocks != null && b.buildingBlocks.Any(x => x != null && x.OwnerID != 0 && Dist2D(x.transform.position, at) <= radius)).ToList();
            int glued = 0, now = 0;
            foreach (var b in found)
            {
                int n = Regroup(b);
                now += n;
                if (n > 1) glued++;
            }
            return found.Count == 0 ? "No building here." : glued == 0 ? "All right already: " + now + " building(s), each really connected." : glued + " wrongly joined building(s) separated, now " + now + ". Each one needs its own tool cupboard.";
        }

        private void RegroupJob(Job job)
        {
            if (job.Hidden.Count > 0) return;
            foreach (var b in job.Live.Values.OfType<BuildingBlock>().Where(e => e != null && !e.IsDestroyed && e.buildingID != 0).Select(e => e.GetBuilding()).Distinct().ToList()) Regroup(b);
        }

        // RCON: base.regroup SteamId: around that player, after a backup of his island
        [ConsoleCommand("base.regroup")]
        private void CcRegroup(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var player = BasePlayer.FindByID(arg.GetULong(0));
            if (player == null) { Puts("regroup: player not here"); return; }
            Puts("regroup: backup " + BackupIsland(player, "before sorting buildings") + ", " + RegroupAround(player.transform.position, ZoneView));
        }

        private void EndJob(Job job)
        {
            RealLook(job);
            RegroupJob(job);
            job.Closed = true;
            Job now;
            if (_jobs.TryGetValue(job.Owner, out now) && now == job) _jobs.Remove(job.Owner);
            if (job.Player == null) return;
            UiKit.Hide(job.Player, BuildUi);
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
                var saved = SavePhase(player, s, null, false, true, true);   // the phase goes on after the preview
                if (saved == Saved.Asked) { SendReply(player, "Answer the question first, then load the phase again."); return; }
                if (saved == Saved.Failed) return;
            }
            else if (ReadContents(s, true)) SaveData();
            if (!Flush()) { SendReply(player, NotWritten); return; }
            if (b.Phases.Count == 0) { SendReply(player, "Nothing is saved yet."); return; }
            RunJob(player, TakeDown(player, s, LiveOf(s), Mathf.Clamp(phase, 1, b.Phases.Count) - 1));
        }

        private static Dictionary<int, BaseEntity> LiveOf(Session s)
        {
            var live = new Dictionary<int, BaseEntity>();
            foreach (var pair in s.Map)
            {
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(pair.Key)) as BaseEntity;
                if (e != null && !e.IsDestroyed) live[pair.Value] = e;
            }
            return live;
        }

        // the base goes, what RestoreBase needs to put it back is kept in the job
        private Job TakeDown(BasePlayer player, Session s, Dictionary<int, BaseEntity> live, int phaseIndex)
        {
            bool wasTracking = s.Tracking;
            s.Tracking = false;
            CloseMain(player);
            var job = BeginJob(player, s.Base, s.O, s.Yaw, phaseIndex);
            job.Restore = true;
            job.WasTracking = wasTracking;
            foreach (var pair in live) job.Live[pair.Key] = pair.Value;
            foreach (var pair in live)
            {
                job.Owners[pair.Key] = pair.Value.OwnerID;
                if (InventoryOf(pair.Value) == null) continue;
                Reg reg;
                _reg.TryGetValue(pair.Value.net.ID.Value, out reg);
                job.Kept[pair.Key] = new KeyValuePair<List<Stored>, Reg>(ReadAll(pair.Value), reg);
            }
            // teammates who record the same building: their parts get new net ids when the base comes back
            foreach (var other in _sessions.Values.Where(x => x != s && !x.Held))
            {
                var parts = new Dictionary<int, int>();
                int id;
                foreach (var pair in live) if (other.Map.TryGetValue(pair.Value.net.ID.Value, out id)) parts[pair.Key] = id;
                if (parts.Count == 0) continue;
                other.Held = true;
                job.Others.Add(new KeyValuePair<Session, Dictionary<int, int>>(other, parts));
            }
            KillAll(job);
            return job;
        }

        // the phase he can go back to the end of: the one before the running phase, or one more when nothing was changed since then
        private static int PhaseBefore(Session s)
        {
            var b = s.Base;
            bool changed = s.Pending.Count > 0 || IsOpen(b) && b.Events.Count > PhaseStart(b, b.Phases.Count - 1);
            return Running(b) - (changed ? 1 : 2);
        }

        // Everything after phase k is dropped, in the save and in the world: the base stands as it was when phase k was saved
        private bool BackToPhase(BasePlayer player, Session s, int k)
        {
            Action<string> no = text => UiKit.Toast(player, text, "triangle-alert", UiKit.Warn);
            var b = s?.Base;
            if (b == null || k < 0 || k >= Running(b)) return false;
            if (b.Finished || b.Before != null) { no(b.Finished ? "This base is finished" : "Use Discard for a base you are editing"); return false; }
            if (RoomOf(player.userID) != 0 || JobOf(player)?.Restore == true || s.Held || s.Ask != null || Partial(player, s)) { no("Not now: end the preview, the load or the open question first"); return false; }
            if (!Standing(s)) { no("This base does not stand here"); return false; }
            var saved = SavePhase(player, s, null, false, true, true);       // so that what was just built is known, and goes too
            if (saved != Saved.Done && saved != Saved.NoChanges) return false;
            var plot = Lobby?.Call("BuildPlot", player) as Vector4?;
            bool undo = plot.HasValue && UndoPoint(player, plot.Value, "before going back to phase " + k, true);
            long mark = UndoMark(player);
            BackupIsland(player, "before going back to phase " + k);
            var job = JobOf(player);
            if (job != null) EndJob(job);
            var live = LiveOf(s);
            while (b.Phases.Count > k + 1) DeletePhase(player, b, b.Phases.Count - 1);
            s.Label = null;
            if (!Flush()) { no(NotWritten); return false; }
            RestoreBase(player, TakeDown(player, s, live, k));
            if (undo && player.IsConnected) AdminChatCommands?.Call("IslandStep", player, mark);
            UiKit.Toast(player, "Back at the end of phase " + k, "circle-check", UiKit.Success);
            return true;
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
            RegroupJob(job);
            foreach (var pair in job.Owners) { BaseEntity e; if (job.Live.TryGetValue(pair.Key, out e) && e != null) e.OwnerID = pair.Value; }
            foreach (var pair in job.Kept)
            {
                BaseEntity box;
                if (!job.Live.TryGetValue(pair.Key, out box) || box == null || box.IsDestroyed) continue;
                Fill(box, pair.Value.Key);            // what was in it before the preview
                if (pair.Value.Value != null) _reg[box.net.ID.Value] = pair.Value.Value;
            }
            foreach (var other in job.Others)
            {
                other.Key.Held = false;
                foreach (var pair in other.Value)
                {
                    BaseEntity part;
                    if (job.Live.TryGetValue(pair.Key, out part) && part != null && !part.IsDestroyed) other.Key.Map[part.net.ID.Value] = pair.Value;
                }
            }
            _jobs.Remove(player.userID);
            UiKit.Hide(player, BuildUi);
            job.S.Tracking = job.WasTracking;
            SendReply(player, "'" + b.Name + "' restored." +
                (b.Finished ? "" : job.S.Tracking ? " Recording continues, phase " + Running(b) + "." : " Keep building, then /base save (phase " + Running(b) + ")."));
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
            job.SafeUntil = Time.realtimeSinceStartup + SettleTime;
            if (!_settling.Contains(job)) _settling.Add(job);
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
            if (job.Cursor != job.Target) return;
            if (job.Room == 0)
            {
                var never = job.St.Where(p => p.Value.Built && job.ByEnt.ContainsKey(p.Key) && !job.Live.ContainsKey(p.Key) && !job.Hidden.Contains(p.Key)).Select(p => p.Key).ToList();
                if (never.Count > 0 || b.LeftOut != null) SaveData();
                b.LeftOut = never.Count > 0 ? new HashSet<int>(never) : null;
            }
            PowerJob(job);
            if (job.Room == 0 && job.Player != null && job.Player.IsConnected) AdminChatCommands?.Call("PowerAgain", job.Player);
            if (job.AtOnce) { }                       // BuildNow tells it when all is done
            else if (job.Room != 0 || job.Hidden.Count > 0) TellLeft(job);
            else if (job.Told != MissingOf(job).Count) job.Told = Missing(job.Player, job);
            if (job.Mark == 0 || job.Cursor < b.Phases[job.PhaseIndex].End) return;
            if (job.Player != null && job.Player.IsConnected) AdminChatCommands?.Call("IslandStep", job.Player, job.Mark);
            job.Mark = 0;
        }

        // is this spot on a plot somebody else has?
        private bool Foreign(ulong id, Vector3 at) => _testForeign != null && id == TestId ? _testForeign(at) : Lobby?.Call("ForeignPlot", id, at) is string;
        private bool Builds(BasePlayer player) => _testForeign != null && player.userID == TestId || Lobby?.Call("BuildPlot", player) is Vector4;

        private void TellLeft(Job job)
        {
            if (job.Left.Count > 0 && job.Player != null && job.Player.IsConnected) SendReply(job.Player, "<color=#ff8040>" + job.Left.Count + (job.Left.Count == 1 ? " part was" : " parts were") + " left out:</color> on a plot of somebody else. The save of '" + job.Base.Name + "' still has them.");
        }

        private void Spawn(Job job, Ent ent, Ev ev)
        {
            BaseEntity parent = null;
            if (ent.Parent >= 0 && (!job.Live.TryGetValue(ent.Parent, out parent) || parent == null || parent.IsDestroyed)) return;
            Vector3 pos;
            Quaternion rot;
            if (parent != null) { pos = new Vector3(ent.X, ent.Y, ent.Z); rot = Quaternion.Euler(ent.RX, ent.RY, ent.RZ); }
            else pos = EntWorld(job.O, job.Yaw, ent, job.ByEnt, out rot) + ShiftOf(job, ent);
            job.Left.Remove(ent.Id);
            if (job.Island && parent == null && Foreign(job.Owner, pos)) { job.Left.Add(ent.Id); return; }
            string prefab = ent.Prefab;
            ItemDefinition lockItem;
            // a key lock only knows its owner: in a raid room the whole team has to get in
            if (job.Room != 0 && _deployItem.TryGetValue(StringPool.Get(prefab), out lockItem) && lockItem.shortname == "lock.key") prefab = DeployPrefab("lock.code") ?? prefab;
            var e = GameManager.server.CreateEntity(prefab, parent != null ? Vector3.zero : pos, parent != null ? Quaternion.identity : rot, true);
            if (e == null) return;
            e.OwnerID = job.Owner;
            var bag = e as SleepingBag;
            if (bag != null)
            {
                bag.deployerUserID = job.Owner;       // read in Spawn
                if (!string.IsNullOrEmpty(ent.Text)) bag.niceName = ent.Text;
            }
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
            if (e is Elevator) ((Elevator)e).OnDeployed(null, null, null);      // finds the floor below and gets the lift
            if (parent is Elevator)
            {
                UnityEngine.Object.Destroy(e.GetComponent<DestroyOnGroundMissing>());
                UnityEngine.Object.Destroy(e.GetComponent<GroundWatch>());
            }
            if (decay != null && decay.buildingID != 0 && ent.Group >= 0) job.S.Groups[(ulong)decay.buildingID] = ent.Group;
            if (block != null) Paint(job, block, ent.Id);
            var crop = e as GrowableEntity;
            if (crop != null && job.Base.CropsGrown) NextTick(() => Ripen(crop));
            Authorise(e, job.Team, job.Code);
            Restore(ent, e);
            if (InventoryOf(e) != null)
            {
                if (ent.Items != null) Fill(e, ent.Items);
                _reg[e.net.ID.Value] = new Reg { Items = ent.Items, Base = job.Base, Ent = ent.Id };
            }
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

        // the phase colours are real grades: they have to go before anything is saved
        private void RealLook(Job job)
        {
            if (!job.Fake) return;
            job.Fake = false;
            RepaintAll(job);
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
                if (job.Room != 0 && now >= job.NextXRay && RoomOf(job.Owner) != job.Room)
                {
                    // the builder left: his team keeps the whole base; a closed room has cleared its plot, put nothing there
                    if (InfoOf(job.Room) != null && !job.Closed) FinishJob(job);
                    else EndJob(job);
                    continue;
                }
                if (job.Room != 0 && now >= job.NextXRay)
                {
                    var team = TeamOf(job.Owner);
                    if (!team.SetEquals(job.Team))
                    {
                        job.Team = team;              // someone joined or changed sides after the base was placed
                        foreach (var e in job.Live.Values) if (e != null && !e.IsDestroyed) Authorise(e, team, null);
                        Interface.CallHook("OnRaidTeamChanged", job.Room);     // the team chosen for the base counts more
                    }
                }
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
                    RegroupJob(job);
                    if (job.Room != 0) Interface.CallHook("OnRaidBaseBuilt", job.Room);     // RaidSim hands it to its team
                    ShowBuildUi(job.Player, job);
                    SendReply(job.Player, "Phase " + job.PhaseIndex + " finished building." + (job.PhaseIndex + 1 < job.Base.Phases.Count ? " Menu: next phase." : " That was the last phase."));
                }
                else if (now >= job.NextUi)
                {
                    job.NextUi = now + 0.5f;
                    PatchBuildUi(job.Player, job);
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
            if (job == null) { SendReply(player, "Load and build a base first (/base load Name)."); return; }
            var b = job.Base;
            job.Closed = false;
            if (dir > 0)
            {
                while (job.Cursor < job.Target) Step(job, true);
                if (job.PhaseIndex + 1 >= b.Phases.Count) SendReply(player, "This is already the last phase.");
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
                if (job.PhaseIndex == 0) { SendReply(player, "This is already phase 0."); ShowBuildUi(player, job); return; }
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
            if (job == null) { SendReply(player, "Load and build a base first (/base load Name)."); return; }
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
            job.Left.Clear();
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
            if (job == null) { SendReply(player, "Load and build a base first (/base load Name)."); return; }
            job.Closed = false;
            job.PhaseIndex = job.Base.Phases.Count - 1;
            job.Target = job.Base.Phases[job.PhaseIndex].End;
            while (job.Cursor < job.Target) Step(job, true);
            if (job.XRay) { job.XRay = false; XRay(job); } // the build is done: whole base
            if (job.Fake) RepaintAll(job);
            ShowBuildUi(player, job);
            SendReply(player, "'" + job.Base.Name + "' fully built (" + job.Base.Phases.Count + " phases).");
        }

        private void SetSpeed(BasePlayer player, string text)
        {
            float speed;
            if (text == null || !float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out speed) || speed < 1f || speed > MaxSpeed)
            {
                SendReply(player, "Usage: /base speed 1-" + MaxSpeed + " (parts per second)");
                return;
            }
            var job = JobOf(player);
            if (job == null) { SendReply(player, "Load and build a base first."); return; }
            job.Speed = speed;
            ShowBuildUi(player, job);
        }

        private void SetFake(BasePlayer player, bool fake)
        {
            var job = JobOf(player);
            if (job == null) { SendReply(player, "Load and build a base first."); return; }
            job.Fake = fake;
            RepaintAll(job);
            ShowBuildUi(player, job);
        }

        private void ShowBuildUi(BasePlayer player, Job job)
        {
            if (job.Closed) { UiKit.Hide(player, BuildUi); return; }
            // no cursor: Tab for the buttons
            UiKit.Panel(player, BuildUi, "Overlay", 1f, 0.5f, -12, 0, 272, 450, false, ui => DrawBuildUi(ui, job));
        }

        // while the base grows only the steps and the bar change, so the buttons stay clickable
        private void PatchBuildUi(BasePlayer player, Job job) => UiKit.Patch(player, BuildUi, ui => DrawProgress(ui, job, true));

        private static void DrawProgress(UiKit.Ui ui, Job job, bool update)
        {
            int start = PhaseStart(job.Base, job.PhaseIndex), all = job.Base.Phases[job.PhaseIndex].End - start, done = Mathf.Clamp(job.Cursor - start, 0, all);
            bool ready = job.Cursor >= job.Target;
            ui.Bar(ui.Root, 16, 62, 240, all == 0 ? 1f : done / (float)all, ready ? UiKit.Success : UiKit.Build, ui.Root + ".bar", update);
            ui.Text(ui.Root, 16, 74, 240, 18, ready ? "Done, " + all + " steps" : done + " of " + all + " steps" + (job.Paused ? ", paused" : ""), 12, ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Body, ui.Root + ".steps", 0f, update);
        }

        private static void DrawBuildUi(UiKit.Ui ui, Job job)
        {
            var b = job.Base;
            string r = ui.Root;
            PanelHead(ui, b.Name, PhaseText(b, job.PhaseIndex) + "  ·  last: " + (b.Phases.Count - 1));
            DrawProgress(ui, job, false);

            ui.Primary(r, 16, 100, 240, 34, "Next phase", job.PhaseIndex + 1 < b.Phases.Count ? "base.ui build next" : null, UiKit.Build, null, 13);
            ui.Secondary(r, 16, 140, 117, 30, "Previous", job.PhaseIndex > 0 ? "base.ui build prev" : null, null, 12);
            ui.Secondary(r, 139, 140, 117, 30, "Rebuild phase", "base.ui build redo", null, 12);
            ui.Secondary(r, 16, 176, 117, 30, job.Paused ? "Resume" : "Pause", "base.ui build pause", null, 12);
            ui.Secondary(r, 139, 176, 117, 30, "Build all", "base.ui build all", null, 12);

            ui.Stepper(r, 16, 216, 240, "Speed", F(job.Speed) + "/s", "base.ui build slower", "base.ui build faster");
            ui.Segments(r, 16, 252, 240, 30, new[] { new[] { "real", "Real look" }, new[] { "fake", "Phase colors" } }, job.Fake ? "fake" : "real", "base.ui build", 12);
            if (job.Fake) ui.Text(r, 16, 284, 244, 30, "<color=#73B659>New</color>  <color=#D6A938>this phase</color>  <color=#7DB0E8>upgraded</color>\n<color=#FF6961>cannot be upgraded</color>  <color=#B0B0B0>before</color>", 11, ui.T.Muted);
            else ui.Text(r, 16, 284, 244, 30, "Hold Tab for the mouse.", 11, ui.T.Faint);

            Option(ui, 318, "Hide roofs while building", job.XRay, "base.ui build xray");
            if (job.Room == 0) Option(ui, 348, "Power on", b.PowerOn, "base.ui build power");
            Option(ui, job.Room == 0 ? 378 : 348, "Crops ripe", b.CropsGrown, "base.ui build crops");
            if (job.Restore) ui.Danger(r, 16, 410, 240, 30, "Back to the finished base", "base.ui build restore");
            else ui.Danger(r, 16, 410, 240, 30, "Close and leave as is", "base.ui build close");
        }

        private static void Option(UiKit.Ui ui, float y, string text, bool on, string command)
        {
            ui.Text(ui.Root, 16, y, 190, 26, text, 13, ui.T.Text);
            ui.Toggle(ui.Root, 212, y, on, command);
        }

        private void BuildAction(BasePlayer player, string action)
        {
            var job = JobOf(player);
            if (job == null) { UiKit.Hide(player, BuildUi); return; }
            switch (action)
            {
                case "slower": job.Speed = Mathf.Max(1f, Mathf.Round(job.Speed / 2f)); break;
                case "faster": job.Speed = Mathf.Min(MaxSpeed, job.Speed * 2f); break;
                case "real": SetFake(player, false); return;
                case "fake": SetFake(player, true); return;
                case "next": StepPhase(player, 1); return;
                case "prev": StepPhase(player, -1); return;
                case "redo": RedoPhase(player); return;
                case "power": job.Base.PowerOn = !job.Base.PowerOn; PowerJob(job); SaveData(); break;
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
                    RealLook(job);
                    UiKit.Hide(player, BuildUi);
                    AutoTrack(player);                // the whole base stands: building goes on as its next phase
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
                PowerJob(job);
                if (!b.CropsGrown) continue;
                foreach (var e in job.Live.Values) if (e is GrowableEntity) Ripen((GrowableEntity)e);
            }
        }

        private void PowerJob(Job job)
        {
            if (job.Room != 0) return;                // a raid runs on real wires only
            var parts = job.Live.Values.Where(e => !e.IsDestroyed && (e is IOEntity || e is GunTrap || e.children.Any(x => x is IOEntity))).ToList();
            if (parts.Count == 0) return;
            if (job.Base.PowerOn) foreach (var e in parts) Power(e);
            AdminChatCommands?.Call("PowerLoaded", job.Player, parts);
        }

        private static void Power(BaseEntity e)
        {
            var battery = e as ElectricBattery;
            if (battery != null) { battery.rustWattSeconds = battery.maxCapactiySeconds; return; }
            var io = e as IOEntity;
            if (io == null) foreach (var socket in e.children.OfType<IOEntity>().ToList()) Power(socket);    // computer station, electric furnace
            if (io == null || io.inputs == null || io.inputs.Length == 0 || io is DoorManipulator || io.IsPowered()) return;
            if (io is Elevator) { if (io.inputs[2].connectedTo.Get(true) == null) io.UpdateFromInput(10, 2); return; }     // 0 and 1 call the lift
            foreach (var slot in io.inputs) if (slot.connectedTo.Get(true) != null) return;
            io.UpdateFromInput(Mathf.Max(io.ConsumptionAmount(), 1) + 10, 0);   // UpdateHasPower only sets the light: turrets stay off
        }

        private static void Ripen(GrowableEntity crop)
        {
            if (crop == null || crop.IsDestroyed || crop.State == PlantProperties.State.Ripe) return;
            crop.ChangeState(PlantProperties.State.Ripe, false);
        }

        // ---------- who may build, and for whom (rooms of the Lobby) ----------

        private bool CanUse(BasePlayer player) => player.IsAdmin || Lobby?.Call("CanUseBases", player) is bool ok && ok;
        private int RoomOf(ulong id) => Lobby?.Call("RaidRoomOf", id) is int room ? room : 0;
        private Dictionary<string, object> InfoOf(int room) => room == 0 ? null : Lobby?.Call("RaidInfo", room) as Dictionary<string, object>;

        // everyone a base of this player opens for: his team in a raid room, else only himself
        private HashSet<ulong> TeamOf(ulong id)
        {
            var team = new HashSet<ulong> { id };
            var mates = Lobby?.Call("BuildMates", id) as HashSet<ulong>;
            if (mates != null) team.UnionWith(mates); // a build island is shared
            object value = null;
            InfoOf(RoomOf(id))?.TryGetValue("team", out value);
            var teams = value as Dictionary<ulong, int>;
            int mine;
            if (teams != null && teams.TryGetValue(id, out mine)) team.UnionWith(teams.Where(p => p.Value == mine).Select(p => p.Key));
            return team;
        }

        // the client draws ddraw only for admins and developers: everyone else is an admin for the moment his lines are sent.
        // On build islands everybody is a developer (Lobby.Fly), and switching admin there would throw him out of noclip.
        private static void AsAdmin(BasePlayer player, Action draw)
        {
            if (player.IsAdmin || player.IsDeveloper) { draw(); return; }
            player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);
            player.SendNetworkUpdateImmediate();
            try { draw(); }
            finally
            {
                player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, false);
                player.SendNetworkUpdateImmediate();
            }
        }

        // code null: a lock keeps its code and stays open if it was
        private static void Authorise(BaseEntity e, HashSet<ulong> team, string code)
        {
            var tc = e as BuildingPrivlidge;
            if (tc != null)
            {
                tc.authorizedPlayers.Clear();
                tc.authorizedPlayers.UnionWith(team);
                tc.UpdateMaxAuthCapacity();
                tc.SendNetworkUpdate();
                return;
            }
            var turret = e as AutoTurret;
            if (turret != null)
            {
                turret.authorizedPlayers.Clear();
                turret.authorizedPlayers.UnionWith(team);
                turret.SendNetworkUpdate();
                return;
            }
            var codeLock = e as CodeLock;
            if (codeLock == null) return;
            codeLock.whitelistPlayers.Clear();
            codeLock.whitelistPlayers.AddRange(team);
            if (code != null)
            {
                codeLock.code = code;
                codeLock.hasCode = true;
                codeLock.SetFlag(BaseEntity.Flags.Locked, true);
            }
            codeLock.SendNetworkUpdate();
        }

        private static string DeployPrefab(string item)
        {
            var def = ItemManager.FindItemDefinition(item);
            var mod = def != null ? def.GetComponent<ItemModDeployable>() : null;
            return mod != null && mod.entityPrefab != null && mod.entityPrefab.isValid ? mod.entityPrefab.resourcePath : null;
        }

        // ---------- contents of containers ----------

        private static ItemContainer InventoryOf(BaseEntity e) => (e as IItemContainerEntity)?.inventory;

        private static List<Stored> ReadAll(BaseEntity e)
        {
            var inventory = InventoryOf(e);
            if (inventory == null) return null;
            var list = new List<Stored>();
            var rack = e as WeaponRack;
            foreach (var item in inventory.itemList)
            {
                var s = Read(item);
                var slot = rack != null ? rack.gridSlots.FirstOrDefault(x => x.Used && x.InventoryIndex == item.position) : null;
                if (slot != null) { s.Cell = slot.GridSlotIndex + 1; s.Turn = slot.Rotation; }
                list.Add(s);
            }
            return list;
        }

        private static Stored Read(Item item)
        {
            var s = new Stored { N = item.info.shortname, P = item.position, A = item.amount, S = item.skin, Name = item.name, Text = item.text };
            if (item.hasCondition) { s.C = item.condition; s.M = item.maxCondition; }
            if (item.instanceData != null) { s.Data = item.instanceData.dataInt; s.Bp = item.instanceData.blueprintTarget; }
            var held = item.GetHeldEntity();
            var gun = held as BaseProjectile;
            if (gun != null && gun.primaryMagazine != null && gun.primaryMagazine.ammoType != null)
            {
                s.AmmoType = gun.primaryMagazine.ammoType.shortname;
                s.Ammo = gun.primaryMagazine.contents + 1;
            }
            else if (held is FlameThrower) s.Ammo = ((FlameThrower)held).ammo + 1;
            else if (held is Chainsaw) s.Ammo = ((Chainsaw)held).ammo + 1;
            if (item.contents != null)
            {
                s.Cap = item.contents.capacity;
                s.In = item.contents.itemList.Select(Read).ToList();
            }
            return s;
        }

        private static Item Make(Stored s)
        {
            var def = ItemManager.FindItemDefinition(s.N);
            var item = def != null ? ItemManager.Create(def, Mathf.Max(1, s.A), s.S) : null; // null: the item is gone from the game
            if (item == null) return null;
            item.name = s.Name;
            item.text = s.Text;
            if (s.M > 0f) { item.maxCondition = s.M; item.condition = s.C; }
            if (s.Data != 0 || s.Bp != 0)
            {
                item.blueprintTarget = s.Bp;          // makes the instance data when there is none
                item.instanceData.dataInt = s.Data;
            }
            var held = item.GetHeldEntity();
            var gun = held as BaseProjectile;
            if (gun != null && s.AmmoType != null && gun.primaryMagazine != null)
            {
                var ammo = ItemManager.FindItemDefinition(s.AmmoType);
                if (ammo != null) gun.primaryMagazine.ammoType = ammo;
                gun.primaryMagazine.contents = s.Ammo - 1;
                // an extended magazine counts its size again a moment after it is attached
                gun.primaryMagazine.capacity = Mathf.Max(gun.primaryMagazine.capacity, gun.primaryMagazine.contents);
                gun.SendNetworkUpdate();
            }
            else if (s.Ammo > 0 && held is FlameThrower) ((FlameThrower)held).ammo = s.Ammo - 1;
            else if (s.Ammo > 0 && held is Chainsaw) ((Chainsaw)held).ammo = s.Ammo - 1;
            if (s.In != null)
            {
                if (item.contents == null)
                {
                    item.contents = new ItemContainer();
                    item.contents.ServerInitialize(item, Mathf.Max(1, s.Cap));
                    item.contents.GiveUID();
                }
                Clear(item.contents);
                foreach (var inner in s.In) Put(Make(inner), item.contents, inner.P);
            }
            return item;
        }

        // straight into its slot: the container's filters and stack sizes do not matter, it was in there before
        private static void Put(Item item, ItemContainer to, int slot)
        {
            if (item == null) return;
            item.position = slot;
            item.SetParent(to);
        }

        private static void Clear(ItemContainer inventory)
        {
            foreach (var item in inventory.itemList.ToList())
            {
                item.RemoveFromContainer();           // Remove alone keeps the slot taken until the end of the frame
                item.Remove();
            }
        }

        private static void Fill(BaseEntity e, List<Stored> items)
        {
            var inventory = InventoryOf(e);
            var rack = e as WeaponRack;
            if (rack != null) foreach (var slot in rack.gridSlots) rack.ClearSlot(slot);
            Clear(inventory);
            foreach (var s in items)
            {
                var item = Make(s);
                Put(item, inventory, s.P);
                // a gun hangs on the rack only with its place on the wall
                if (rack == null || item == null || s.Cell == 0 || item.position < 0 || item.position >= rack.gridSlots.Length) continue;
                rack.SetSlotItem(rack.gridSlots[item.position], item, s.Cell - 1, s.Turn);
                rack.SetupSlot(rack.gridSlots[item.position]);
            }
            if (rack != null) rack.SendNetworkUpdate();
        }

        private static string StoredText(BaseSave b)
        {
            int stacks = b.Ents.Sum(e => e.Items != null ? e.Items.Count : 0);
            return stacks > 0 ? ", " + stacks + " stacks of items" : "";
        }

        // ---------- register and refill ----------

        // a container in the world: what belongs in it, and the saved part it came from
        private class Reg
        {
            public ulong Tc;                          // net id, it still counts for a refill when the TC is gone
            public List<Stored> Items;                // null = not registered (loaded from a save without contents)
            public BaseSave Base;
            public int Ent;
        }

        private readonly Dictionary<ulong, Reg> _reg = new Dictionary<ulong, Reg>(); // net id -> container

        private static BuildingPrivlidge TcOf(BaseEntity e)
        {
            var building = (e as DecayEntity)?.GetBuilding();
            var tc = building != null ? building.GetDominatingBuildingPrivilege() : null;
            return tc != null ? tc : e.GetBuildingPrivilege(e.WorldSpaceBounds());
        }

        private static ulong TcIdOf(BaseEntity e)
        {
            var tc = TcOf(e);
            return tc != null && tc.net != null ? tc.net.ID.Value : 0;
        }

        // the TC in whose range he stands, else the one of the building he looks at; null (with an answer) when there is none for him
        private BuildingPrivlidge TcFor(BasePlayer player)
        {
            var tc = player.GetBuildingPrivilege(player.WorldSpaceBounds());
            RaycastHit hit;
            if (tc == null && Physics.Raycast(player.eyes.HeadRay(), out hit, 40f, _constructionMask, QueryTriggerInteraction.Ignore))
                tc = (hit.GetEntity() as DecayEntity)?.GetBuilding()?.GetDominatingBuildingPrivilege();
            if (tc == null || tc.GetBuilding() == null) { SendReply(player, "No base here. Stand in the range of its tool cupboard or look at it."); return null; }
            if (!player.IsAdmin && !tc.authorizedPlayers.Contains(player.userID)) { SendReply(player, "You are not authorized on this tool cupboard."); return null; }
            return tc;
        }

        private static HashSet<ulong> PeopleOf(BuildingPrivlidge tc)
        {
            var people = new HashSet<ulong>();
            if (tc == null) return people;
            people.UnionWith(tc.authorizedPlayers);
            people.Add(tc.OwnerID);
            people.Remove(0);
            return people;
        }

        // The whole base of a TC: its building; buildings with their own TC whose range touches its range (or the range of one
        // already found) and share an authorised player or owner: the externals, which have to stand outside the main range;
        // buildings of these people without a TC just as far away; and what they placed within the range: high walls, outside
        // turrets, loose parts.
        // ponytail: two bases of one owner closer than 32 m count as one; a pick list if that ever gets in the way
        private HashSet<BaseEntity> WholeBase(BuildingPrivlidge tc)
        {
            var set = new HashSet<BaseEntity>();
            var first = tc.GetBuilding();
            if (first == null) return set;
            var people = PeopleOf(tc);
            var linked = new List<BuildingManager.Building> { first };
            var open = BuildingManager.server.buildingDictionary.Values.Where(b => b != first && people.Overlaps(PeopleOf(b.GetDominatingBuildingPrivilege())))
                .ToDictionary(b => b, b => BoxesOf(b, true));
            var boxes = new List<Box>();
            for (int i = 0; i < linked.Count; i++)
            {
                var mine = BoxesOf(linked[i], true);
                boxes.AddRange(mine);
                foreach (var pair in open.ToList())
                    if (pair.Value.Any(x => mine.Any(y => InRange(x, y, 2f * TcRange)))) { linked.Add(pair.Key); open.Remove(pair.Key); }
            }
            foreach (var building in linked)
            {
                foreach (var e in building.buildingBlocks) if (Savable(e)) set.Add(e);
                foreach (var e in building.decayEntities) if (Savable(e)) set.Add(e);
            }
            var feet = set.Where(e => IsFoundation(e as BuildingBlock)).Select(e => e.transform.position).ToList();
            foreach (var n in BaseNetworkable.serverEntities)
            {
                var e = n as BaseEntity;
                if (e == null || !people.Contains(e.OwnerID) || set.Contains(e) || e.GetParentEntity() != null || !Savable(e)) continue;
                var building = (e as DecayEntity)?.GetBuilding();
                if (building != null && building.GetDominatingBuildingPrivilege() != null) continue;
                Vector3 at = e.transform.position;
                float reach = building != null && building.HasBuildingBlocks() ? 2f * TcRange : TcRange;
                if (!boxes.Any(b => (b.At.position - at).sqrMagnitude <= reach * reach)) continue;
                // a load stacks its own supports under the base again
                if (IsFoundation(e as BuildingBlock) && feet.Any(f => f.y > at.y && Dist2D(f, at) < 0.3f)) continue;
                set.Add(e);
            }
            return set;
        }

        // remembers what is in these containers now; saves = also in the base they belong to, if it is one of these
        private int Register(List<BaseEntity> containers, List<BaseSave> saves, HashSet<BaseSave> stored)
        {
            foreach (var e in containers)
            {
                Reg reg;
                if (!_reg.TryGetValue(e.net.ID.Value, out reg)) _reg[e.net.ID.Value] = reg = new Reg();
                reg.Items = ReadAll(e);
                reg.Tc = TcIdOf(e);
                if (saves == null || reg.Base == null || !saves.Contains(reg.Base)) continue;
                var ent = reg.Base.Ents.FirstOrDefault(x => x.Id == reg.Ent);
                if (ent == null) continue;
                ent.Items = reg.Items;
                stored.Add(reg.Base);
            }
            return containers.Count;
        }

        private List<BaseEntity> ContainersOf(HashSet<BaseEntity> parts)
        {
            foreach (var e in parts.ToList()) AddChildren(e, parts);
            return parts.Where(e => InventoryOf(e) != null).ToList();
        }

        // RaidSim: the containers of this TC's building. Only remembered, never written into the save: a raid must not change it
        private int BaseRegister(BuildingPrivlidge tc)
        {
            if (tc == null || tc.IsDestroyed || tc.net == null) return 0;
            ulong id = tc.net.ID.Value;
            return Register(ContainersOf(WholeBase(tc)).Where(e => TcIdOf(e) == id).ToList(), null, null);
        }

        // Exactly what was registered, nothing more: emptied first. Destroyed containers stay gone.
        private int BaseRefill(Vector3 center, float half, HashSet<ulong> tcIds)
        {
            int filled = 0;
            foreach (var pair in _reg.ToList())
            {
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(pair.Key)) as BaseEntity;
                if (e == null || e.IsDestroyed) { _reg.Remove(pair.Key); continue; }
                if (pair.Value.Items == null || !OnPlot(e.transform.position, center, half)) continue;
                if (tcIds != null && !tcIds.Contains(pair.Value.Tc) && !tcIds.Contains(TcIdOf(e))) continue;
                Fill(e, pair.Value.Items);
                filled++;
            }
            return filled;
        }

        private static bool OnPlot(Vector3 p, Vector3 center, float half) => Mathf.Abs(p.x - center.x) <= half + 3f && Mathf.Abs(p.z - center.z) <= half + 3f;

        private void RegisterCommand(BasePlayer player)
        {
            var tc = TcFor(player);
            if (tc == null) return;
            var found = ContainersOf(WholeBase(tc));
            LinkToSave(player, found);
            var stored = new HashSet<BaseSave>();
            Register(found, BasesOf(player), stored);
            int stacks = found.Sum(e => InventoryOf(e).itemList.Count), boxes = found.Count(e => e is BoxStorage), lockers = found.Count(e => e is Locker), turrets = found.Count(e => e is AutoTurret);
            string text = "<color=#40ff40>Registered:</color> " + boxes + " boxes, " + lockers + " lockers, " + turrets + " turrets and " + (found.Count - boxes - lockers - turrets) + " other containers with " + stacks + " stacks of items.";
            if (stored.Count == 0) text += "\nThis base is not saved. /build quicksave Name keeps it for later.";
            else
            {
                SaveData();
                int left = found.Count(e => !stored.Contains(_reg[e.net.ID.Value].Base));
                text += "\nAlso stored in '" + string.Join("', '", stored.Select(b => b.Name).ToArray()) + "', every load places it filled." +
                    (left > 0 ? " " + left + " containers are not part of that save (built later)." : "");
            }
            SendReply(player, text);
        }

        // which saved parts these containers are, when no load placed them: from the running recording, else a saved
        // base of this player that stands here
        private void LinkToSave(BasePlayer player, List<BaseEntity> found)
        {
            var saves = BasesOf(player);
            if (found.Count == 0 || found.Any(e => { Reg reg; return _reg.TryGetValue(e.net.ID.Value, out reg) && reg.Base != null && saves.Contains(reg.Base); })) return;
            var s = SessionOf(player);
            var b = s != null ? s.Base : null;
            var map = s != null ? s.Map : null;
            if (map == null || !found.Any(e => map.ContainsKey(e.net.ID.Value)))
            {
                Vector3 at = found[0].transform.position;
                Copy best = null;
                foreach (var save in saves.Where(x => x.HasAnchor && Dist2D(new Vector3(x.AX, 0f, x.AZ), at) < 100f))
                {
                    var copy = FindCopy(player, save);
                    if (copy == null || best != null && copy.Matched <= best.Matched || !found.Any(e => copy.Map.ContainsKey(e.net.ID.Value))) continue;
                    best = copy;
                    b = save;
                }
                map = best != null ? best.Map : null;
            }
            if (map == null) return;
            foreach (var e in found)
            {
                int id;
                if (map.TryGetValue(e.net.ID.Value, out id)) _reg[e.net.ID.Value] = new Reg { Base = b, Ent = id };
            }
        }

        // ---------- quick save ----------

        private void QuickSaveCommand(BasePlayer player, string name)
        {
            var tc = TcFor(player);
            if (tc == null) return;
            if (name == null)
            {
                int n = 1;
                while (Used(player, "quick" + n)) n++;
                name = "quick" + n;
            }
            name = CleanName(name);
            if (!ValidName(name)) { SendReply(player, "Type a name with letters or numbers."); return; }
            var old = FindBase(player, name);
            if (old != null && !old.Quick) { SendReply(player, "'" + old.Name + "' is a base saved in phases and stays as it is. Pick another name."); return; }
            var b = QuickSave(player, WholeBase(tc), name);
            if (b == null) return;
            var p = b.Phases[0];
            SendReply(player, "<color=#40ff40>'" + b.Name + "' saved</color>" + (old != null ? " (replaced)" : "") + ": " + p.Blocks + " parts, " + p.Deployables + " deployables, " + p.Tcs + " TC" + StoredText(b) +
                ".\nLoad it with /base load " + b.Name + " or in the menu (/base).");
        }

        // these parts as a finished one-phase base; null = nothing changed, the old save of that name included
        private BaseSave QuickSave(BasePlayer player, HashSet<BaseEntity> parts, string name, bool floating = false)
        {
            if (!floating && !parts.Any(e => IsFoundation(e as BuildingBlock))) { SendReply(player, "This building has no foundation, it could not be placed again."); return null; }
            if (_jobs.Values.Any(j => (j.Fake || j.Hidden.Count > 0 || !j.Closed && j.Cursor < j.Target) && j.Live.Values.Any(parts.Contains)))
            {
                SendReply(player, "This base is still being built (or shows phase colors or hides its roofs). Use \"Build all\" and \"Real look\" in the build menu first.");
                return null;
            }
            var list = BasesOf(player);
            var old = FindBase(player, name);
            var b = new BaseSave { Name = old != null ? old.Name : name, Quick = true, Desc = old != null ? old.Desc : "", Author = player.displayName, Tags = old != null ? old.Tags : new List<string>(), Public = old != null && old.Public, Loads = old != null ? old.Loads : 0 };
            var s = new Session { Base = b, Only = parts };
            int at = old != null ? list.IndexOf(old) : list.Count;
            if (old != null) list[at] = b; else list.Add(b);
            var result = Saved.Failed;
            try { result = SavePhase(player, s, "Quick save", true); }
            catch (Exception e)
            {
                PrintWarning("Quick save failed: " + e);
                SendReply(player, "The quick save failed, nothing was changed.");
            }
            if (result != Saved.Done)
            {
                if (old != null) list[at] = old; else list.RemoveAt(at);
                return null;
            }
            if (old != null)
            {
                Forget(player, old);
                Unlock(PreviewOf(player));            // a kept preview still shows the old one
            }
            // the standing base is registered with it, so /refill works right away
            var byEnt = b.Ents.ToDictionary(x => x.Id);
            foreach (var pair in s.Map)
            {
                Ent ent;
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(pair.Key)) as BaseEntity;
                if (e != null && byEnt.TryGetValue(pair.Value, out ent) && ent.Items != null) _reg[pair.Key] = new Reg { Items = ent.Items, Base = b, Ent = ent.Id, Tc = TcIdOf(e) };
            }
            return b;
        }

        // ---------- raid rooms: TC ranges and plot rules ----------

        private const string RangeText = "TC range of another base";

        private static Box MakeBox(Vector3 pos, Quaternion rot, Bounds bounds, bool tc) => new Box { At = new OBB(pos, rot, bounds), Size = bounds.extents.magnitude, Tc = tc };

        private static List<Box> BoxesOf(BuildingManager.Building building, bool tc)
        {
            var list = new List<Box>();
            foreach (var b in building.buildingBlocks)
                if (b != null && !b.IsDestroyed) list.Add(MakeBox(b.transform.position, b.transform.rotation, b.bounds, tc));
            return list;
        }

        // ponytail: a sandwiched foundation counts at base level, not half a wall lower; that changes nothing at 16 m
        private static Box BoxOf(Solid s, List<Vector3> feet, Quaternion turn) => MakeBox(feet[s.Foot] + turn * s.Off, turn * s.Rot, s.Box, s.Tc);

        private static List<Box> BoxesOf(Footprint fp, List<Vector3> feet, float yaw)
        {
            var turn = YawQ(yaw);
            return fp.Solids.Select(s => BoxOf(s, feet, turn)).ToList();
        }

        // the game's rule (BaseEntity.GetBuildingPrivilege): box to box, not centre to centre
        private static bool InRange(Box a, Box b, float range = TcRange)
        {
            float d = (a.At.position - b.At.position).sqrMagnitude, far = range + a.Size + b.Size;
            return d <= range * range || d <= far * far && a.At.Distance(b.At) <= range;
        }

        // every building part in the world within radius of a spot that could matter for a TC range there, and what
        // running builds will still place: two teams placing at the same moment must not end up inside each other
        private List<Box> WorldBoxes(Vector3 centre, float radius)
        {
            var list = new List<Box>();
            float far = radius + TcRange + 6f;
            foreach (var building in BuildingManager.server.buildingDictionary.Values)
            {
                bool? tc = null;
                foreach (var b in building.buildingBlocks)
                {
                    if (b == null || b.IsDestroyed || Dist2D(b.transform.position, centre) > far) continue;
                    if (tc == null) tc = building.GetDominatingBuildingPrivilege() != null;
                    list.Add(MakeBox(b.transform.position, b.transform.rotation, b.bounds, tc.Value));
                }
            }
            foreach (var job in _jobs.Values)
                if (job.Planned != null && !job.Closed && (job.Cursor < job.Target || job.Live.Values.Any(e => e != null && !e.IsDestroyed)))
                    list.AddRange(job.Planned.Where(b => Dist2D(b.At.position, centre) <= far));
            return list;
        }

        // Both ways at once: the new base in a TC range that is there, and what is there in the range the new base's
        // TCs will have. hits = the foundations under the parts in question; null = only yes or no.
        private static bool Clash(Footprint fp, List<Vector3> feet, float yaw, List<Box> world, bool[] hits)
        {
            bool any = false;
            var turn = YawQ(yaw);
            foreach (var s in fp.Solids)
            {
                if (hits != null && hits[s.Foot]) continue;
                var box = BoxOf(s, feet, turn);
                foreach (var w in world)
                {
                    if (!s.Tc && !w.Tc || !InRange(box, w)) continue;
                    any = true;
                    if (hits == null) return true;
                    hits[s.Foot] = true;
                    break;
                }
            }
            return any;
        }

        // what no mode may ignore: the Lobby's plot rules, and in raid rooms the TC ranges, whoever owns them
        private void RoomRules(BasePlayer player, Footprint fp, Plan plan)
        {
            int n = fp.Foundations.Count;
            if (n == 0) return;
            if (plan.Room != null)
                for (int i = 0; i < n; i++) if (plan.Why[i] == plan.Room) plan.Why[i] = null; // from the last check
            var hits = new bool[n];
            plan.Room = Lobby?.Call("BasePlaceError", player, plan.Positions) as string;
            float yaw = plan.Rotations[0].eulerAngles.y - fp.Foundations[0].Yaw;
            if (plan.Room != null) for (int i = 0; i < n; i++) hits[i] = true;
            else if (RoomOf(player.userID) != 0 && Clash(fp, plan.Positions, yaw, WorldBoxes(plan.Positions[0], fp.Reach), hits)) plan.Room = RangeText;
            for (int i = 0; i < n; i++)
            {
                if (hits[i]) plan.Why[i] = plan.Room;
                plan.Bad[i] = plan.Why[i] != null;
            }
            plan.BadCount = plan.Why.Count(w => w != null);
        }

        private bool RoomFits(BasePlayer player, Footprint fp, Snap snap, List<Box> world)
        {
            var feet = fp.Foundations.Select(p => PivotAt(snap.Point, snap.Rotation, p, snap.Height, 0)).ToList();
            return !(Lobby?.Call("BasePlaceError", player, feet) is string) && !Clash(fp, feet, snap.Rotation.eulerAngles.y, world, null);
        }

        // ---------- save window: title, tags, description, and who may see it ----------

        private const int MaxTags = 8;
        private static readonly string[] UsualTags = { "solo", "duo", "trio", "4man", "6man", "8man", "bunker", "cheap", "starter", "boat" },
            GatherTags = { "2x", "3x", "5x", "10x" };                // the server it is meant for: how much more a hit gives there

        private class Draft
        {
            public string Edit;                       // an existing base is changed; null = the standing one becomes a new save
            public string Title = "", Desc = "";
            public List<string> Tags = new List<string>();
            public bool Public;
            public string Error;
            public bool Picking;                      // the list of saves to override is open
            public string Pick;                       // clicked once there
            public int Page;
        }

        private readonly Dictionary<ulong, Draft> _drafts = new Dictionary<ulong, Draft>();

        // a title may be typed as people write it; the name behind it goes into commands, so it has no spaces
        private static string NameOf(string title)
        {
            string name = System.Text.RegularExpressions.Regex.Replace((title ?? "").Trim(), @"\s+", "-");
            name = System.Text.RegularExpressions.Regex.Replace(name, "[^A-Za-z0-9_-]", "");
            return name.Length > 24 ? name.Substring(0, 24) : name;
        }

        private static string TagOf(string text)
        {
            string tag = NameOf(text).ToLowerInvariant();
            return tag.Length > 12 ? tag.Substring(0, 12) : tag;
        }

        private void OpenSave(BasePlayer player, BaseSave b)
        {
            _drafts[player.userID] = b == null ? new Draft() : new Draft { Edit = b.Name, Title = b.Name, Desc = b.Desc ?? "", Tags = b.Tags.ToList(), Public = b.Public };
            DrawSave(player);
        }

        private void DrawSave(BasePlayer player)
        {
            Draft d;
            if (!_drafts.TryGetValue(player.userID, out d)) return;
            UiOf(player).Window = true;
            UiKit.ShowBuild(player, BasesPage, !CanUse(player), false, ui => { if (d.Picking) DrawPickPage(ui, d, Overridable(player)); else DrawSavePage(ui, d); });
        }

        // the own saves, newest first; what the server writes by itself is replaced by itself
        private List<BaseSave> Overridable(BasePlayer player) => HeadsOf(BasesOf(player)).Where(p => p.Key == p.Value).Select(p => p.Key).Where(b => !IsSlot(b.Name) && !b.Auto && b.Name != LoadName)
            .OrderByDescending(b => b.Phases.Count > 0 ? b.Phases[b.Phases.Count - 1].Saved : "").ToList();

        private static void DrawPickPage(UiKit.Ui ui, Draft d, List<BaseSave> saves)
        {
            int pages = Mathf.Max(1, (saves.Count + BrowserPageSize - 1) / BrowserPageSize);
            d.Page = Mathf.Clamp(d.Page, 0, pages - 1);
            ui.Header("Override a save", "What stands on your island replaces the save you click. Its title stays.");
            ui.Secondary(ui.Root, 838, 18, 134, 36, "Back", "base.ui save back", "chevron-left");
            const float cw = 306f, ch = 116f;
            for (int i = 0; i < BrowserPageSize && d.Page * BrowserPageSize + i < saves.Count; i++)
            {
                var b = saves[d.Page * BrowserPageSize + i];
                var p = b.Phases.Count > 0 ? b.Phases[b.Phases.Count - 1] : null;
                float x = 28 + i % 3 * (cw + 13f), y = 86 + i / 3 * (ch + 10f);
                bool picked = b.Quick && d.Pick == b.Name;
                string card = !b.Quick ? ui.Panel(ui.Root, x, y, cw, ch, ui.T.Quiet, 14)
                    : picked ? ui.Tap(ui.Root, x, y, cw, ch, "base.ui save pick " + b.Name, UiKit.Alpha(UiKit.Pvp, 0.42f), UiKit.Alpha(UiKit.Pvp, 0.54f), UiKit.Alpha(UiKit.Pvp, 0.64f), 14)
                    : ui.CardTap(ui.Root, x, y, cw, ch, "base.ui save pick " + b.Name, 14);
                ui.Text(card, 14, 8, cw - 28, 22, b.Name, 15, b.Quick ? ui.T.Text : ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(card, 14, 29, cw - 28, 18, p == null ? "Nothing saved yet" : p.Blocks + " parts, " + p.Saved, 12, ui.T.Muted);
                if (picked)
                {
                    ui.Icon(card, "triangle-alert", 14, 74, 18, ui.T.Text);
                    ui.Text(card, 40, 70, cw - 54, 26, "Click again to override", 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    continue;
                }
                if (!b.Quick) { ui.Text(card, 14, 70, cw - 28, 26, "Recorded in phases, cannot be overridden", 12, ui.T.Muted); continue; }
                float cx = 14f;
                foreach (var c in p.Cost.OrderByDescending(c => c.Value).Take(4))
                {
                    ui.Item(card, c.Key, cx, 58, 15);
                    ui.Text(card, cx + 19, 57, 52, 18, c.Value < 10000 ? c.Value.ToString() : c.Value / 1000 + "k", 12, ui.T.Text);
                    cx += 70f;
                }
                float tx = 14f;
                foreach (var tag in b.Tags.Take(4))
                {
                    if (tx + UiKit.Ui.Width(tag, 11) * 0.88f + 20f > cw - 10f) break;
                    tx += ui.Badge(card, tx, 84, tag, UiKit.Build) + 5f;
                }
            }
            if (d.Error != null) ui.Text(ui.Root, 28, 472, 620, 34, d.Error, 13, UiKit.Ink(UiKit.Pvp));
            if (pages == 1) return;
            ui.Secondary(ui.Root, 808, 472, 40, 34, null, d.Page > 0 ? "base.ui save page " + (d.Page - 1) : null, "chevron-left");
            ui.Text(ui.Root, 848, 472, 84, 34, d.Page + 1 + " / " + pages, 13, ui.T.Muted, TextAnchor.MiddleCenter);
            ui.Secondary(ui.Root, 932, 472, 40, 34, null, d.Page < pages - 1 ? "base.ui save page " + (d.Page + 1) : null, "chevron-right");
        }

        private static void DrawSavePage(UiKit.Ui ui, Draft d)
        {
            ui.Header(d.Edit == null ? "Save build" : "Edit save", d.Edit == null ? "Everything on your island, with what is in the boxes." : "Title, tags, description and who can load it.");
            string card = ui.Card(ui.Root, 200, 76, 600, 438);
            ui.Text(card, 24, 14, 300, 20, "Title", 13, ui.T.Muted);
            ui.Field(card, 24, 36, 552, 34, d.Title, "base.ui save title", 24);
            ui.Text(card, 24, 80, 300, 20, "Tags, up to " + MaxTags + ". Type one and press Enter", 13, ui.T.Muted);
            for (int i = 0; i < MaxTags; i++)
            {
                float x = 24 + i % 4 * 140, y = 102 + i / 4 * 36;
                if (i < d.Tags.Count)
                {
                    string chip = ui.Tap(card, x, y, 132, 30, "base.ui save untag " + d.Tags[i], UiKit.Alpha(UiKit.Build, 0.55f), UiKit.Alpha(UiKit.Build, 0.7f), UiKit.Alpha(UiKit.Build, 0.4f), 10);
                    ui.Text(chip, 12, 0, 92, 30, d.Tags[i], 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Icon(chip, "x", 110, 9, 12, ui.T.Text);
                }
                else if (i == d.Tags.Count) ui.Field(card, x, y, 132, 30, "", "base.ui save tag", 12);
                else ui.Panel(card, x, y, 132, 30, ui.T.Quiet, 10);
            }
            float tx = 24f, ty = 178f;
            foreach (var tag in UsualTags.Concat(GatherTags).Where(t => !d.Tags.Contains(t)))
            {
                float w = UiKit.Ui.Width(tag, 12) + 20f;
                if (tx + w > 576f) { if (ty > 178f) break; tx = 24f; ty = 206f; }
                ui.Secondary(card, tx, ty, w, 24, tag, d.Tags.Count < MaxTags ? "base.ui save chip " + tag : null, null, 12);
                tx += w + 6f;
            }
            ui.Text(card, 24, 238, 300, 20, "Description (optional)", 13, ui.T.Muted);
            ui.Field(card, 24, 260, 552, 34, d.Desc, "base.ui save desc", 200);
            ui.Text(card, 24, 306, 480, 24, "Published", 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(card, 24, 328, 480, 20, "Everybody on this server finds it in the base browser and can load it.", 12, ui.T.Muted);
            ui.Toggle(card, 532, 312, d.Public, "base.ui save public");
            if (d.Error != null) ui.Text(card, 24, 353, 552, 22, d.Error, 13, UiKit.Ink(UiKit.Pvp), TextAnchor.MiddleCenter);
            ui.Secondary(card, 24, 380, 176, 38, "Cancel", "base.ui open");
            if (d.Edit != null) { ui.Primary(card, 212, 380, 364, 38, "Save changes", "base.ui save apply", UiKit.Build, "check"); return; }
            ui.Secondary(card, 212, 380, 176, 38, "Override", "base.ui save override");
            ui.Primary(card, 400, 380, 176, 38, "Create", "base.ui save create", UiKit.Build, "plus");
        }



        private void SaveAction(BasePlayer player, string action, ConsoleSystem.Arg arg)
        {
            if (action == "open") { OpenSave(player, null); return; }
            if (action == "edit") { var sel = FindBase(player, UiOf(player).Base); if (sel != null) OpenSave(player, sel); return; }
            Draft d;
            if (!_drafts.TryGetValue(player.userID, out d))
            {
                // a field sends its text when the window closes; anything else comes from a window from before a plugin reload
                if (action != "title" && action != "desc" && action != "tag") OpenSave(player, null);
                return;
            }
            d.Error = null;
            switch (action)
            {
                // A field sends its text when somebody clicks elsewhere. Drawing the page anew right then would take away the
                // button under the mouse, and the click on Create would be lost.
                case "title": d.Title = NameOf(Typed(arg, 2)); return;
                case "desc": d.Desc = Typed(arg, 2); if (d.Desc.Length > 200) d.Desc = d.Desc.Substring(0, 200); return;
                case "tag": case "chip":
                    string tag = TagOf(Typed(arg, 2));
                    if (tag.Length > 0 && d.Tags.Count < MaxTags && !d.Tags.Contains(tag)) d.Tags.Add(tag);
                    if (action == "chip") break;
                    timer.Once(0.4f, () => { Draft now; if (player != null && player.IsConnected && UiKit.PageOf(player) == BasesPage && _drafts.TryGetValue(player.userID, out now) && now == d) DrawSave(player); });
                    return;
                case "untag": d.Tags.Remove(arg.GetString(2)); break;
                case "public": d.Public = !d.Public; break;
                case "create":
                    if (StoreDraft(player, d, null)) return;
                    break;
                case "override":
                    if (Overridable(player).Count == 0) d.Error = "You have no save yet. Use Create.";
                    else { d.Picking = true; d.Pick = null; d.Page = 0; }
                    break;
                case "back": d.Picking = false; break;
                case "page": d.Page = arg.GetInt(2); d.Pick = null; break;
                case "pick":
                    var chosen = d.Picking ? Overridable(player).FirstOrDefault(x => x.Quick && x.Name == arg.GetString(2)) : null;
                    if (chosen == null) break;
                    if (d.Pick != chosen.Name) { d.Pick = chosen.Name; break; }        // it is gone for good: the second click does it
                    d.Pick = null;
                    if (StoreDraft(player, d, chosen)) return;
                    break;
                case "apply":
                    if (ApplyDraft(player, d)) return;
                    break;
            }
            DrawSave(player);
        }

        // over = this save is replaced and keeps its title, null = a new one
        private bool StoreDraft(BasePlayer player, Draft d, BaseSave over)
        {

            string name = over != null ? over.Name : NameOf(d.Title);
            if (over == null && !ValidName(name)) { d.Error = "Give it a title first."; return false; }
            if (over == null && FindBase(player, name) != null) { d.Error = "You already have a base with this title. Use Override or another title."; return false; }
            HashSet<BaseEntity> parts;
            var plot = Lobby?.Call("PlotInfo", player) as object[];
            if (plot != null) parts = PlotParts((Vector3)plot[1], (float)plot[2]);
            else
            {
                var tc = TcFor(player);
                if (tc == null) { d.Error = "No base here. Stand next to its tool cupboard."; return false; }
                parts = WholeBase(tc);
            }
            var b = QuickSave(player, parts, name);
            if (b == null) { d.Error = "Nothing was saved: there is no foundation here, or a base is still being built."; return false; }
            if (over != null)        // what was not filled in stays as it was
            {
                if (d.Desc == "") d.Desc = over.Desc ?? "";
                if (d.Tags.Count == 0) d.Tags = over.Tags.ToList();
                d.Public |= over.Public;
            }
            Describe(player, b, d);
            UiOf(player).Base = b.Name;
            OpenMain(player, b.Name);
            UiKit.Toast(player, "'" + b.Name + "' " + (over != null ? "overridden" : "saved") + (b.Public ? " and published" : "") + ": " + b.Phases[0].Blocks + " parts.", "circle-check", UiKit.Success);
            return true;
        }

        private bool ApplyDraft(BasePlayer player, Draft d)
        {
            var b = FindBase(player, d.Edit);
            string name = NameOf(d.Title);
            if (b == null) { d.Error = "This base is gone."; return false; }
            if (!ValidName(name)) { d.Error = "Give it a title first."; return false; }
            var other = FindBase(player, name);
            if (other != null && other != b) { d.Error = "You already have a base with this title."; return false; }
            if (d.Public && b.Phases.Count == 0) { d.Error = "Save a phase first, then publish it."; return false; }
            if (b.Name != name) Rename(player, b, name);
            Describe(player, b, d);
            OpenMain(player, b.Name);
            UiKit.Toast(player, b.Public ? "Saved, everybody can load it." : "Saved, only you can load it.", "circle-check", UiKit.Success);
            return true;
        }

        private void Describe(BasePlayer player, BaseSave b, Draft d)
        {
            b.Desc = d.Desc;
            b.Tags = d.Tags.ToList();
            b.Public = d.Public;
            b.Auto = false;
            b.Author = player.displayName;
            SaveData();
            SyncChanged(player);
        }

        // ---------- base browser: what others published ----------

        private class Browse
        {
            public string Query = "", Show;           // Show: "bases" or "modules" only
            public List<string> Tags = new List<string>();   // it has to have all of them
            public int Page, Min;                     // Min: this average rating or better, 0 = all
            public bool Best;                         // best rated first instead of most loaded
            public string Open;                       // Key of the one whose details are shown
        }

        private class Shared
        {
            public ulong Owner;
            public BaseSave Base;
            public Module Module;                     // null = a whole base
            public Dictionary<ulong, int> Votes = NoVotes;
            public string Id => Module != null ? ModuleId(Module) : Base.Name;
            public string Key => Owner + "|" + Id;
        }

        // Votes have a file of their own: bases go to the public repository, who voted must not
        private const string VoteFile = "BaseManager_votes";
        private const int MaxStars = 10;
        private static readonly Dictionary<ulong, int> NoVotes = new Dictionary<ulong, int>();
        private Dictionary<string, Dictionary<ulong, int>> _votes = new Dictionary<string, Dictionary<ulong, int>>();      // Shared.Key -> voter -> stars

        // the code never changes, the name does; no base can have a dot in its name
        private static string ModuleId(Module m) => "module." + m.Code;

        // as it is shown, so "8 or better" fits what one reads
        private static double Average(Dictionary<ulong, int> votes) => votes.Count == 0 ? 0 : Math.Round(votes.Values.Average(), 1);

        // Counts as if five more people had given the middle: one 10 does not beat twenty times 9. Nobody voted = last
        private static double Score(Dictionary<ulong, int> votes) => votes.Count == 0 ? 0 : (votes.Values.Sum() + 5 * 5.5) / (votes.Count + 5);

        // null = counted, else why not. A second vote of the same player replaces his first
        private string Vote(ulong voter, Shared hit, int stars)
        {
            if (hit == null) return "This is not published any more.";
            if (hit.Owner == voter) return "You cannot rate your own work.";
            if (stars < 1 || stars > MaxStars) return "Rate it from 1 to " + MaxStars + ".";
            Dictionary<ulong, int> votes;
            if (!_votes.TryGetValue(hit.Key, out votes)) _votes[hit.Key] = votes = new Dictionary<ulong, int>();
            int before;
            if (votes.TryGetValue(voter, out before) && before == stars) return null;
            votes[voter] = stars;
            WriteSafe(VoteFile, _votes);
            return null;
        }

        private void DropVotes(string key) { if (_votes.Remove(key)) WriteSafe(VoteFile, _votes); }

        private void MoveVotes(ulong owner, string from, string to)
        {
            Dictionary<ulong, int> votes;
            if (!_votes.TryGetValue(owner + "|" + from, out votes)) return;
            _votes.Remove(owner + "|" + from);
            _votes[owner + "|" + to] = votes;
            WriteSafe(VoteFile, _votes);
        }

        private readonly Dictionary<ulong, Browse> _browse = new Dictionary<ulong, Browse>();
        private const int BrowserPageSize = 9;

        private List<Shared> Published() => _bases.SelectMany(p => p.Value.Where(b => b.Public && b.Phases.Count > 0).Select(b => new Shared { Owner = p.Key, Base = b }))
            .Concat(_modules.SelectMany(p => p.Value.Where(m => m.Save.Public && m.Save.Phases.Count > 0).Select(m => new Shared { Owner = p.Key, Base = m.Save, Module = m })))
            .Select(x => { Dictionary<ulong, int> votes; if (_votes.TryGetValue(x.Key, out votes)) x.Votes = votes; return x; })
            .OrderByDescending(x => x.Base.Loads).ThenByDescending(x => x.Base.Phases[x.Base.Phases.Count - 1].Saved).ToList();

        // every word has to be in the title or in a tag
        private static bool Matches(BaseSave b, string query, string tag)
        {
            if (tag != null && !b.Tags.Contains(tag)) return false;
            foreach (var word in (query ?? "").ToLowerInvariant().Split(new[] { ' ', ',', '#' }, StringSplitOptions.RemoveEmptyEntries))
                if (!b.Name.ToLowerInvariant().Contains(word) && !b.Tags.Any(t => t.Contains(word))) return false;
            return true;
        }

        // what the search, the tags and the rating leave over, in the chosen order
        private static List<Shared> Find(List<Shared> all, Browse s)
        {
            var found = all.Where(x => Matches(x.Base, s.Query, null) && s.Tags.All(x.Base.Tags.Contains) && Average(x.Votes) >= s.Min);
            return (s.Best ? found.OrderByDescending(x => Score(x.Votes)) : found).ToList();
        }

        private void DrawBrowser(BasePlayer player)
        {
            Browse s;
            if (!_browse.TryGetValue(player.userID, out s)) _browse[player.userID] = s = new Browse();
            _drafts.Remove(player.userID);
            UiOf(player).Window = true;
            UiKit.ShowBuild(player, BasesPage, !CanUse(player), false, ui =>
            {
                var all = Published();
                var open = s.Open == null ? null : all.FirstOrDefault(x => x.Key == s.Open);
                if (open != null) DrawSharedPage(ui, open, player.userID); else DrawBrowserPage(ui, all, s, player.userID);
            });
        }

        // one of them: everything about it, and the stars to rate it
        private static void DrawSharedPage(UiKit.Ui ui, Shared hit, ulong me)
        {
            var b = hit.Base;
            var p = b.Phases[b.Phases.Count - 1];
            ui.Header(b.Name, (hit.Module != null ? "Module: " + KindName(hit.Module.Kind) + ", by " : "by ") + UiKit.Plain(b.Author ?? "somebody") + ", " + (hit.Module != null ? PartsOf(b) : p.Blocks) + " parts, loaded " + b.Loads + (b.Loads == 1 ? " time" : " times"));
            ui.Secondary(ui.Root, 838, 18, 134, 36, "Back", "base.ui browse back", "chevron-left");
            string card = ui.Card(ui.Root, 200, 76, 600, 400);
            ui.Text(card, 24, 14, 300, 20, "Description", 13, ui.T.Muted);
            ui.Text(card, 24, 36, 552, 54, string.IsNullOrEmpty(b.Desc) ? "-" : UiKit.Plain(b.Desc), 13, ui.T.Text, TextAnchor.UpperLeft);
            float cx = 24f;
            foreach (var c in p.Cost.OrderByDescending(c => c.Value).Take(7))
            {
                ui.Item(card, c.Key, cx, 99, 17);
                ui.Text(card, cx + 21, 98, 54, 18, c.Value < 10000 ? c.Value.ToString() : c.Value / 1000 + "k", 13, ui.T.Text);
                cx += 78f;
            }
            float tx = 24f, ty = 128f;
            foreach (var tag in b.Tags)
            {
                if (tx + UiKit.Ui.Width(tag, 11) * 0.88f + 20f > 576f) { tx = 24f; ty += 25f; }
                tx += ui.Badge(card, tx, ty, tag, UiKit.Build) + 5f;
            }
            int mine;
            hit.Votes.TryGetValue(me, out mine);
            ui.Text(card, 24, 188, 120, 24, "Rating", 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(card, 276, 188, 300, 24, hit.Votes.Count == 0 ? "No votes yet" : Stars(hit.Votes) + " of " + MaxStars + (hit.Votes.Count == 1 ? ", 1 vote" : ", " + hit.Votes.Count + " votes"), 15, ui.T.Text, TextAnchor.MiddleRight, UiKit.Display);
            for (int i = 1; i <= MaxStars; i++)
            {
                float x = 24f + (i - 1) * 55.5f;
                string star = hit.Owner == me ? ui.Panel(card, x, 220, 52, 52, ui.T.Quiet, 10) : ui.Tap(card, x, 220, 52, 52, "base.ui browse rate " + hit.Owner + " " + hit.Id + " " + i, ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 10);
                ui.Text(star, 0, 3, 52, 28, "★", 20, i <= mine ? UiKit.Warn : ui.T.Faint, TextAnchor.MiddleCenter, UiKit.Display);
                ui.Text(star, 0, 31, 52, 16, i.ToString(), 12, i <= mine ? ui.T.Text : ui.T.Muted, TextAnchor.MiddleCenter, UiKit.Strong);
            }
            ui.Text(card, 24, 282, 552, 22, hit.Owner == me ? "This is yours: only others can rate it." : mine > 0 ? "Your rating: " + mine + ". Click another star to change it." : "Click a star to rate it.", 13, ui.T.Muted);
            if (hit.Module != null) ui.Primary(card, 400, 340, 176, 38, "Add", "base.ui browse add " + hit.Module.Code, UiKit.Build, "plus");
            else ui.Primary(card, 400, 340, 176, 38, "Load", "base.ui browse load " + hit.Owner + " " + b.Name, UiKit.Build, "download");
        }

        // the title font is the one that has a star
        private static string Stars(Dictionary<ulong, int> votes) => "★ " + Average(votes).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

        private void DrawBrowserPage(UiKit.Ui ui, List<Shared> all, Browse s, ulong me = 0)
        {
            int modules = all.Count(x => x.Module != null), bases = all.Count - modules;
            if (s.Show != null) all = all.Where(x => x.Module != null == (s.Show == "modules")).ToList();
            var found = Find(all, s);
            ui.Header(s.Show == "modules" ? "Module browser" : "Base browser", bases + (bases == 1 ? " base, " : " bases, ") + modules + (modules == 1 ? " module" : " modules") + (found.Count != all.Count ? ", " + found.Count + " found" : ""));
            if (s.Show == "modules") ui.Secondary(ui.Root, 300, 18, 134, 36, "My modules", "base.ui tab " + ModulesPage, "chevron-left");
            else ui.Secondary(ui.Root, 300, 18, 134, 36, "My builds", "base.ui open", "chevron-left");
            ui.Field(ui.Root, 612, 18, 320, 36, s.Query, "base.ui browse find", 40);
            ui.Text(ui.Root, 440, 18, 160, 36, "Search title or tag", 13, ui.T.Muted, TextAnchor.MiddleRight);
            ui.Secondary(ui.Root, 936, 18, 36, 36, null, "base.ui browse reset", "x", 13);

            // the gather rates, then the tags people really use, most used first
            float x0 = 28f;
            foreach (var show in new[] { "All", "Bases", "Modules" })
            {
                float w = UiKit.Ui.Width(show, 12) + 24f;
                string key = show == "All" ? null : show.ToLowerInvariant();
                if (key == s.Show) ui.Primary(ui.Root, x0, 72, w, 26, show, "base.ui browse show " + key, UiKit.Build, null, 12);
                else ui.Secondary(ui.Root, x0, 72, w, 26, show, "base.ui browse show " + key, null, 12);
                x0 += w + 6f;
            }
            x0 += 18f;
            foreach (var tag in (s.Show == "modules" ? new string[0] : GatherTags).Concat(all.SelectMany(x => x.Base.Tags).Where(t => !GatherTags.Contains(t)).GroupBy(t => t).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key)))
            {
                float w = UiKit.Ui.Width(tag, 12) + 24f;
                if (x0 + w > 972f) break;
                if (s.Tags.Contains(tag)) ui.Primary(ui.Root, x0, 72, w, 26, tag, "base.ui browse tag " + tag, UiKit.Build, null, 12);
                else ui.Secondary(ui.Root, x0, 72, w, 26, tag, "base.ui browse tag " + tag, null, 12);
                x0 += w + 6f;
            }

            int pages = Mathf.Max(1, (found.Count + BrowserPageSize - 1) / BrowserPageSize);
            s.Page = Mathf.Clamp(s.Page, 0, pages - 1);
            if (found.Count == 0)
            {
                string empty = ui.Card(ui.Root, 28, 110, 944, 366);
                ui.Icon(empty, "search", 455, 110, 34, ui.T.Faint);
                ui.Text(empty, 0, 160, 944, 30, all.Count == 0 ? "Nothing published yet" : "Nothing found", 20, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Display);
                ui.Text(empty, 0, 194, 944, 24, all.Count == 0 ? "Save a build or a module and publish it, then it shows up here." : "Try another word, tag or rating.", 13, ui.T.Muted, TextAnchor.MiddleCenter);
            }
            const float cw = 306f, ch = 116f;
            for (int i = 0; i < BrowserPageSize && s.Page * BrowserPageSize + i < found.Count; i++)
            {
                var hit = found[s.Page * BrowserPageSize + i];
                var b = hit.Base;
                var p = b.Phases[b.Phases.Count - 1];
                string box = ui.Box(ui.Root, 28 + i % 3 * (cw + 13f), 110 + i / 3 * (ch + 10f), cw, ch, ui.Step(i / 3));
                string card = ui.CardTap(box, 0, 0, cw, ch, "base.ui browse details " + hit.Owner + " " + hit.Id, 14);
                ui.Text(card, 14, 8, 196, 22, b.Name, 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(card, 14, 28, 196, 18, "by " + UiKit.Plain(b.Author ?? "somebody") + ", " + (hit.Module != null ? PartsOf(b) : p.Blocks) + " parts", 12, ui.T.Muted);
                if (hit.Module != null) ui.Text(card, 14, 46, 180, 18, "Module: " + KindName(hit.Module.Kind), 12, ui.T.Accent);
                else ui.Text(card, 14, 46, 180, 18, b.Desc.Length > 30 ? UiKit.Plain(b.Desc.Substring(0, 29)) + "…" : UiKit.Plain(b.Desc), 12, ui.T.Muted);
                int mine;
                hit.Votes.TryGetValue(me, out mine);
                if (hit.Votes.Count > 0) ui.Text(card, 194, 46, 100, 18, Stars(hit.Votes) + " (" + hit.Votes.Count + ")", 12, UiKit.Warn, TextAnchor.MiddleRight, UiKit.Display);
                else if (hit.Owner != me) ui.Text(card, 194, 46, 100, 18, "★ Rate", 12, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Display);
                if (mine > 0) ui.Text(card, 234, 88, 60, 20, "You: " + mine, 12, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);
                float cx = 14f;
                foreach (var c in p.Cost.OrderByDescending(c => c.Value).Take(4))
                {
                    ui.Item(card, c.Key, cx, 67, 15);
                    ui.Text(card, cx + 19, 66, 52, 18, c.Value < 10000 ? c.Value.ToString() : c.Value / 1000 + "k", 12, ui.T.Text);
                    cx += 70f;
                }
                float tx = 14f;
                foreach (var tag in b.Tags.OrderByDescending(GatherTags.Contains).Take(4))
                {
                    if (tx + UiKit.Ui.Width(tag, 11) * 0.88f + 20f > cw - (mine > 0 ? 64f : 10f)) break;
                    tx += ui.Badge(card, tx, 88, tag, UiKit.Build) + 5f;
                }
                if (hit.Module != null) ui.Primary(card, cw - 86, 12, 74, 30, "Add", "base.ui browse add " + hit.Module.Code, UiKit.Build, null, 13);
                else ui.Primary(card, cw - 86, 12, 74, 30, "Load", "base.ui browse load " + hit.Owner + " " + b.Name, UiKit.Build, null, 13);
            }
            ui.Segments(ui.Root, 28, 488, 230, 30, new[] { new[] { "loads", "Most loaded" }, new[] { "best", "Best rated" } }, s.Best ? "best" : "loads", "base.ui browse sort", 12);
            ui.Text(ui.Root, 600, 488, 96, 30, "Rating", 13, ui.T.Muted, TextAnchor.MiddleRight);
            ui.Segments(ui.Root, 706, 488, 266, 30, new[] { "0", "5", "6", "7", "8", "9" }.Select(n => new[] { n, n == "0" ? "All" : n + "+" }).ToList(), s.Min.ToString(), "base.ui browse min", 12);
            if (pages < 2) return;
            ui.Secondary(ui.Root, 420, 488, 32, 30, null, s.Page > 0 ? "base.ui browse prev" : null, "chevron-left", 13);
            ui.Text(ui.Root, 452, 488, 96, 30, s.Page + 1 + " / " + pages, 13, ui.T.Muted, TextAnchor.MiddleCenter);
            ui.Secondary(ui.Root, 548, 488, 32, 30, null, s.Page < pages - 1 ? "base.ui browse next" : null, "chevron-right", 13);
        }

        private void BrowseAction(BasePlayer player, string action, ConsoleSystem.Arg arg)
        {
            Browse s;
            if (!_browse.TryGetValue(player.userID, out s)) _browse[player.userID] = s = new Browse();
            if (action != "find" && action != "rate") s.Open = null;       // a field sends its text late, when the details are open already
            switch (action)
            {
                case "find":
                    string typed = Typed(arg, 2);
                    if (typed == s.Query) return;     // clicked elsewhere: a redraw would take the button away under the mouse
                    s.Query = typed; s.Page = 0;
                    break;
                case "tag":
                    string tag = arg.GetString(2);
                    if (!s.Tags.Remove(tag) && (GatherTags.Contains(tag) || Published().Any(x => x.Base.Tags.Contains(tag)))) s.Tags.Add(tag);
                    s.Page = 0;
                    break;
                case "sort": s.Best = arg.GetString(2) == "best"; s.Page = 0; break;
                case "min": s.Min = Mathf.Clamp(arg.GetInt(2), 0, MaxStars); s.Page = 0; break;
                case "details": s.Open = arg.GetString(2) + "|" + arg.GetString(3); break;
                case "rate":
                    string key = arg.GetString(2) + "|" + arg.GetString(3), error = Vote(player.userID, Published().FirstOrDefault(x => x.Key == key), arg.GetInt(4));
                    if (error != null) UiKit.Toast(player, error, "triangle-alert", UiKit.Warn);
                    break;
                case "show":
                    s.Show = arg.GetString(2) == "bases" || arg.GetString(2) == "modules" ? arg.GetString(2) : null;
                    s.Tags.Clear(); s.Page = 0;
                    break;
                case "add":
                {
                    var shared = Published().FirstOrDefault(x => x.Module != null && x.Module.Code == arg.GetString(2));
                    if (shared == null) { UiKit.Toast(player, "This module is not published any more.", "triangle-alert", UiKit.Warn); break; }
                    if (shared.Owner != player.userID && !SteamReady(player)) return;
                    var state = ModuleStateOf(player);
                    state.Code = TakeModule(player, shared.Owner, shared.Module).Code;
                    state.Filter = "all";
                    if (CanModule(player)) OpenModules(player); else DrawBrowser(player);
                    UiKit.Toast(player, "'" + shared.Base.Name + "' is in your modules", "circle-check", UiKit.Success);
                    return;
                }
                case "reset": s.Query = ""; s.Tags.Clear(); s.Min = 0; s.Page = 0; break;
                case "prev": s.Page--; break;
                case "next": s.Page++; break;
                case "load":
                    ulong owner;
                    if (!ulong.TryParse(arg.GetString(2), out owner)) return;
                    var hit = Published().FirstOrDefault(x => x.Module == null && x.Owner == owner && x.Base.Name == arg.GetString(3));
                    if (hit == null) { UiKit.Toast(player, "This base is not published any more.", "triangle-alert", UiKit.Warn); break; }
                    LoadShared(player, hit);
                    return;
            }
            DrawBrowser(player);
        }

        private static bool SteamReady(BasePlayer player)
        {
            if (player.blueprints.steamInventory.IsLoaded) return true;
            UiKit.Toast(player, "Steam has not sent your inventory yet, try again in a moment.", "info", UiKit.Warn);
            return false;
        }

        // his own copy of somebody's module, once; skins and DLC items as in CopyFor
        private Module TakeModule(BasePlayer player, ulong owner, Module m)
        {
            if (owner == player.userID) return m;
            string from = owner + "|" + m.Code;
            var mine = ModulesOf(player.userID).FirstOrDefault(x => x.Save.From == from);
            if (mine != null) return mine;
            mine = new Module { Kind = m.Kind, Save = Portable(m.Save) };
            mine.Save.From = from;
            mine.Save.Author = m.Save.Author;
            OwnOnly(mine.Save, id => OwnsSkin(player, id), def => def.steamDlc == null || def.steamDlc.HasLicense(player));
            m.Save.Loads++;
            AddModule(player.userID, mine);
            return mine;
        }

        private void LoadShared(BasePlayer player, Shared hit)
        {
            if (hit.Owner != player.userID)
            {
                if (!SteamReady(player)) return;
                hit.Base.Loads++;
            }
            var b = hit.Owner == player.userID ? hit.Base : CopyFor(player, hit);
            UiOf(player).Base = b.Name;
            if (CanUse(player)) Load(player, b.Name, null, null); else GoBuild(player, "load");
        }

        // Your own copy: the original may be changed or deleted by its author. Skins and DLC items you do not own on Steam
        // become the normal ones, the game's rules allow nothing else.
        private BaseSave CopyFor(BasePlayer player, Shared hit)
        {
            string from = hit.Owner + "|" + hit.Base.Name;
            var copy = Portable(hit.Base);
            var list = BasesOf(player);
            var old = list.FirstOrDefault(b => b.From == from);
            copy.From = from;
            copy.Author = hit.Base.Author;
            copy.HasArea = false;
            copy.Finished = true;
            foreach (var p in copy.Phases) p.Open = false;
            copy.Name = old != null ? old.Name : hit.Base.Name;
            for (int n = 2; old == null && FindBase(player, copy.Name) != null; n++) copy.Name = (hit.Base.Name.Length > 20 ? hit.Base.Name.Substring(0, 20) : hit.Base.Name) + "-" + n;
            OwnOnly(copy, id => OwnsSkin(player, id), def => def.steamDlc == null || def.steamDlc.HasLicense(player));
            if (old != null) { Forget(player, old); InvalidateCaches(old); Unlock(PreviewOf(player)); list[list.IndexOf(old)] = copy; }
            else list.Add(copy);
            SaveData();
            return copy;
        }

        // parts and items carry the workshop number of a skin, what somebody owns is a Steam item with another number
        private static Dictionary<ulong, int> _steamItem;

        private static Dictionary<ulong, int> SteamItems()
        {
            if (_steamItem != null) return _steamItem;
            var map = new Dictionary<ulong, int>();
            bool complete = false;
            foreach (var def in ItemManager.itemList)
            {
                foreach (var s in def.skins) map[(ulong)s.id] = s.id;
                if (def.skins2 == null) continue;       // Steam sends this list a while after the start
                foreach (var s in def.skins2) if (s.WorkshopDownload != 0) { map[s.WorkshopDownload] = s.DefinitionId; complete = true; }
            }
            if (complete) _steamItem = map;
            return map;
        }

        // the same check as in Skins; what cannot be looked up counts as not owned
        private static bool OwnsSkin(BasePlayer player, ulong skin)
        {
            int id;
            if (!SteamItems().TryGetValue(skin, out id))
            {
                if (skin > int.MaxValue) return false;
                id = (int)skin;
            }
            var steam = player.blueprints.steamInventory;
            return player.AllSkinsUnlocked ? steam.Items != null && steam.Items.Any(i => i.DefinitionId == id) : player.blueprints.CheckSkinOwnership(id, player);
        }

        private void OwnOnly(BaseSave b, Func<ulong, bool> owns, Func<ItemDefinition, bool> licensed)
        {
            var known = new Dictionary<ulong, bool>();
            Func<ulong, ulong> skin = id =>
            {
                bool ok;
                if (id == 0) return 0;
                if (!known.TryGetValue(id, out ok)) known[id] = ok = owns(id);
                return ok ? id : 0;
            };
            var gone = new HashSet<int>();
            foreach (var e in b.Ents)
            {
                e.Skin = skin(e.Skin);
                ItemDefinition def;
                if (_deployItem.TryGetValue(StringPool.Get(e.Prefab), out def))
                {
                    // a door that is a skin of its own becomes the door it replaces
                    if (def.isRedirectOf != null && (def.steamItem != null && skin((ulong)def.steamItem.id) == 0 || !licensed(def))) e.Prefab = DeployPrefab(def.isRedirectOf.shortname) ?? e.Prefab;
                    else if (def.isRedirectOf == null && !licensed(def)) gone.Add(e.Id);
                }
                if (e.Items != null) OwnItems(e.Items, skin, licensed);
            }
            foreach (var e in b.Ents) if (e.Parent >= 0 && gone.Contains(e.Parent)) gone.Add(e.Id);
            foreach (var ev in b.Events) ev.S = skin(ev.S);
            if (gone.Count == 0) return;
            var before = new int[b.Events.Count + 1];
            var kept = new List<Ev>();
            for (int i = 0; i < b.Events.Count; i++)
            {
                before[i] = kept.Count;
                if (!gone.Contains(b.Events[i].E)) kept.Add(b.Events[i]);
            }
            before[b.Events.Count] = kept.Count;
            foreach (var p in b.Phases) { p.End = before[p.End]; p.Wires.RemoveAll(w => gone.Contains(w.From) || gone.Contains(w.To)); }
            b.Events = kept;
            b.Ents.RemoveAll(e => gone.Contains(e.Id));
        }

        private static void OwnItems(List<Stored> items, Func<ulong, ulong> skin, Func<ItemDefinition, bool> licensed)
        {
            foreach (var i in items)
            {
                i.S = skin(i.S);
                var def = ItemManager.FindItemDefinition(i.N);
                if (def?.isRedirectOf != null && (def.steamItem != null && skin((ulong)def.steamItem.id) == 0 || !licensed(def))) i.N = def.isRedirectOf.shortname;
                if (i.In != null) OwnItems(i.In, skin, licensed);
            }
            items.RemoveAll(i => { var def = ItemManager.FindItemDefinition(i.N); return def == null || def.isRedirectOf == null && !licensed(def); });
        }

        // ---------- for PlotTools: everything on a build island ----------

        private static Vector4 IslandAt(Vector3 center, float half) => new Vector4(center.x, center.y, center.z, half);

        // without what hangs on them
        private HashSet<BaseEntity> PlotParts(Vector3 center, float half) => new HashSet<BaseEntity>(IslandParts(IslandAt(center, half), e => Savable(e) && e.GetParentEntity() == null));

        private void PlotMenu(BasePlayer player) { if (CanUse(player)) OpenMain(player, null); }
        private void PlotSaveWindow(BasePlayer player) { if (CanUse(player)) OpenSave(player, null); }

        // Saves the island under a name that is always replaced: 1 = saved, 0 = the island is empty, 2 = the last save is still
        // being put up there, so it stays the valid one, -1 = it did not work and nothing may be cleared
        private int PlotStore(BasePlayer player, string name, Vector3 center, float half)
        {
            _stored[player.userID] = Time.frameCount;
            var parts = PlotParts(center, half);
            foreach (var job in _jobs.Values.Where(Halfway).ToList())
            {
                if (!OnPlot(job.O, center, half) && !job.Live.Values.Any(parts.Contains)) continue;
                if (job.Owner == player.userID && job.AtOnce && (job.Base.Name == name || IsSlot(job.Base.Name))) return 2;
                var at = Lobby?.Call("BuildPlot", job.Player);
                if (!job.Closed && at is Vector4 && Dist2D((Vector4)at, center) < 1f || job.Restore && job.Player == null) { _stored.Remove(player.userID); return -1; }      // he is still at it: a preview is not the build
                if (job.Restore) RestoreBase(job.Player, job); else FinishJob(job);
                parts = PlotParts(center, half);
            }
            var old = FindBase(player, name);
            bool waiting = old != null && old.Waiting && old.Quick;       // the restore was cut off by a crash or a reload, or he came to build something else
            if (parts.Count == 0)
            {
                if (waiting) return 2;
                if (old != null && !old.Empty) { old.Empty = true; SaveData(); }
                return 0;
            }
            if (waiting)
            {
                old.Waiting = false;
                old.Desc = "Your build from " + SavedAt(old);
                string kept = KeepCopy(player, old, WholeName);
                if (player.IsConnected) SendReply(player, "Your build from before is kept as '" + kept + "' in your bases.");
            }
            var b = StoreAs(player, parts, name);
            if (b == null) { _stored.Remove(player.userID); return -1; }
            b.Desc = "Saved by itself";
            Relate(b, name.StartsWith(AutoName + "-") ? name.Substring(AutoName.Length + 1) : "build_", center);
            SaveData();
            if (!Flush()) { _stored.Remove(player.userID); return -1; }
            return 1;
        }

        private readonly Dictionary<ulong, int> _stored = new Dictionary<ulong, int>();        // player -> frame of the last PlotStore

        private static bool IsSlot(string name) => name == AutoName || name.StartsWith(AutoName + "-");

        // these parts under a name the server uses. A base of the player that took it (he edited that save) gets another one
        private BaseSave StoreAs(BasePlayer player, HashSet<BaseEntity> parts, string name)
        {
            var old = FindBase(player, name);
            if (old != null && !old.Quick) Rename(player, old, FreeName(player, name));
            return QuickSave(player, parts, name, true);
        }

        private string FreeName(BasePlayer player, string name)
        {
            if (FindBase(player, name) == null) return name;
            if (name.Length > 20) name = name.Substring(0, 20);
            int n = 2;
            while (FindBase(player, name + "-" + n) != null) n++;
            return name + "-" + n;
        }

        private const string WholeName = "whole-build", FoundName = "found-build", EarlierName = "earlier-build";
        private long _restoreMs = 12;

        // puts that save onto an island, at the same place as on the one it comes from; a few milliseconds of work per frame
        private bool PlotRestore(BasePlayer player, string name, Vector3 center, float half)
        {
            var b = FindBase(player, name);
            if (b != null && (b.Empty || !b.Quick || b.Phases.Count == 0 || b.On == null)) b = null;
            if (b != null) b.Waiting = true;          // written with BeginJob or below, taken back when all of it stands
            // an island is given away empty. Should something stand there all the same, it is kept
            var found = PlotParts(center, half);
            if (found.Count > 0)
            {
                var copy = StoreAs(player, found, FreeName(player, FoundName));
                if (copy == null) { SaveData(); return false; }
                copy.Desc = "Stood on the island when you got it";
                SendReply(player, "Something still stood on this island. It is kept as '" + KeepCopy(player, copy, FoundName) + "' in your bases.");
            }
            if (ClearIsland(player, IslandAt(center, half)) < 0 || b == null) return false;
            if (_onArrival.ContainsKey(player.userID))
            {
                SaveData();
                SendReply(player, "Your last build stays in your bases as '" + b.Name + "'.");       // he has chosen another one in the menu
                return false;
            }
            var job = BeginJob(player, b, center + new Vector3(b.RX, b.RY, b.RZ), b.RYaw, b.Phases.Count - 1);
            BuildNow(job, () =>
            {
                EndJob(job);
                b.Waiting = false;
                if (SessionOf(player)?.Base == b) _sessions.Remove(player.userID);
                // the base he was recording stands here again: AutoTrack goes on with it at the next part
                foreach (var own in BasesOf(player).Where(x => !x.Finished && !x.Quick && x.HasAnchor && x.On != null && (x.On == b.On || b.On.StartsWith("build_") && x.On.StartsWith("build_"))))
                {
                    own.AX = center.x + own.RX; own.AY = center.y + own.RY; own.AZ = center.z + own.RZ;
                }
                int missing = KeepWhole(player, job);
                SaveData();
                if (player != null && player.IsConnected) UiKit.Toast(player, "Your build is back" + (missing > 0 ? ", " + missing + " parts are missing." : ": " + b.Phases[b.Phases.Count - 1].Blocks + " parts."), missing > 0 ? "triangle-alert" : "circle-check", missing > 0 ? UiKit.Warn : UiKit.Success);
            });
            return true;
        }

        // parts that should stand after this load and do not: left out, or the game did not make them
        private static List<int> MissingOf(Job job)
        {
            BaseEntity e;
            return job.St.Where(p => p.Value.Built && job.ByEnt.ContainsKey(p.Key) && !(job.Live.TryGetValue(p.Key, out e) && e != null && !e.IsDestroyed)).Select(p => p.Key).ToList();
        }

        // Says which parts are missing, where and why, and marks the places for a minute
        private int Missing(BasePlayer player, Job job)
        {
            var ids = MissingOf(job);
            if (ids.Count == 0 || player == null || !player.IsConnected) return ids.Count;
            const int shown = 8;
            SendReply(player, "<color=#ff8040>" + ids.Count + (ids.Count == 1 ? " part of '" : " parts of '") + job.Base.Name + "' could not be put up:</color>\n" +
                string.Join("\n", ids.Take(shown).Select(id => "- " + MissingText(job, id))) + (ids.Count > shown ? "\n- and " + (ids.Count - shown) + " more" : "") + "\nThe places are marked in red for a minute.");
            MarkMissing(player, job, ids.Take(40).ToList(), 12);
            return ids.Count;
        }

        // drawn again every 5 seconds: right after a load he may still be on his way there
        private void MarkMissing(BasePlayer player, Job job, List<int> ids, int left)
        {
            if (left == 0 || player == null || !player.IsConnected) return;
            AsAdmin(player, () => { foreach (int id in ids) player.SendConsoleCommand("ddraw.text", 5.1f, Red, MissingSpot(job, job.ByEnt[id]) + Vector3.up * 0.3f, "<size=16><b>" + PartName(job.ByEnt[id].Prefab) + "</b></size>"); });
            timer.Once(5f, () => MarkMissing(player, job, ids, left - 1));
        }

        private static Vector3 MissingSpot(Job job, Ent ent)
        {
            Ent up;
            while (ent.Parent >= 0 && job.ByEnt.TryGetValue(ent.Parent, out up)) ent = up;       // a lock: the door it belongs on
            Quaternion rot;
            return EntWorld(job.O, job.Yaw, ent, job.ByEnt, out rot) + ShiftOf(job, ent);
        }

        // "Large Wood Box, 4 m north-east of the tool cupboard, 3 m higher (somebody else's plot)"
        private string MissingText(Job job, int id)
        {
            var ent = job.ByEnt[id];
            var at = MissingSpot(job, ent);
            BaseEntity e, parent = null;
            Ent up;
            // seen from the nearest cupboard, else from the middle of the base
            var standing = job.Live.Values.Where(x => x != null && !x.IsDestroyed).ToList();
            var from = standing.Where(x => x is BuildingPrivlidge).OrderBy(x => (x.transform.position - at).sqrMagnitude).FirstOrDefault();
            var mid = from != null ? from.transform.position : standing.Count == 0 ? job.O : new Vector3(standing.Average(x => x.transform.position.x), standing.Min(x => x.transform.position.y), standing.Average(x => x.transform.position.z));
            string of = from != null ? "the tool cupboard" : "the middle of the base";
            float far = Dist2D(at, mid), high = at.y - mid.y;
            string where = far < 0.75f ? "at " + of : Mathf.RoundToInt(far) + " m " + Compass(at - mid) + " of " + of;
            if (Mathf.Abs(high) >= 1f) where += ", " + Mathf.RoundToInt(Mathf.Abs(high)) + " m " + (high > 0f ? "higher" : "lower");
            string why = job.Left.Contains(id) ? "somebody else's plot"
                : ent.Parent >= 0 && job.ByEnt.TryGetValue(ent.Parent, out up) && !(job.Live.TryGetValue(ent.Parent, out parent) && parent != null && !parent.IsDestroyed) ? "the " + PartName(up.Prefab) + " it belongs on is missing"
                : StringPool.Get(ent.Prefab) == 0 ? "this version of the game does not have it"
                : job.Live.TryGetValue(id, out e) ? "it was put up and fell or broke right away" : "the game did not make it";
            return "<color=#ffd966>" + PartName(ent.Prefab) + "</color>, " + where + " (" + why + ")";
        }

        private static readonly string[] Compasses = { "north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west" };
        private static string Compass(Vector3 v) => Compasses[Mathf.RoundToInt(Mathf.Repeat(Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg, 360f) / 45f) % 8];

        private string PartName(string prefab)
        {
            ItemDefinition def;
            return _deployItem.TryGetValue(StringPool.Get(prefab), out def) ? def.displayName.english : ShortOf(prefab).Replace('.', ' ').Replace('_', ' ');
        }

        // the next save of the island is made without them, so the whole build gets a name of its own
        private int KeepWhole(BasePlayer player, Job job)
        {
            int missing = Missing(player, job);
            if (missing == 0) return 0;
            var whole = Clone(job.Base);
            whole.Name = FreeName(player, WholeName);
            whole.Desc = "As it was before some parts did not come up on the new island";
            whole.LeftOut = null;
            BasesOf(player).Add(whole);
            string name = KeepCopy(player, whole, WholeName);
            if (player.IsConnected) SendReply(player, "The whole build is kept as '" + name + "' in your bases.");
            return missing;
        }

        private const int CopiesKept = 5;

        // A copy the server makes by itself. When a base of the player already has all of it that one is enough, else the copy
        // stays under this name, or this name with a number. Returns the name to tell him
        private string KeepCopy(BasePlayer player, BaseSave b, string name)
        {
            var list = BasesOf(player);
            int blocks = b.Phases[b.Phases.Count - 1].Blocks;
            // slots and "before-load" are replaced by themselves, an open base changes: they do not count
            var same = list.Find(x => x != b && x.Finished && x.Before == null && !IsSlot(x.Name) && x.Name != LoadName && x.Phases.Count > 0 && x.Phases[x.Phases.Count - 1].Blocks == blocks && SameBuild(x, b));
            if (same != null)
            {
                InvalidateCaches(b);
                Forget(player, b);
                list.Remove(b);
                if (same.Auto) KeepNewest(player, same);
                SaveData();
                return same.Name;
            }
            if (!b.Name.StartsWith(name)) Rename(player, b, FreeName(player, name));
            KeepNewest(player, b);
            return b.Name;
        }

        private void KeepNewest(BasePlayer player, BaseSave b)
        {
            var list = BasesOf(player);
            b.Auto = true;
            list.Remove(b);
            list.Add(b);
            string[] wish;
            _onArrival.TryGetValue(player.userID, out wish);
            var old = list.Where(x => x.Auto).Reverse().Skip(CopiesKept).Where(x => !x.Waiting && (wish == null || wish[1] != x.Name) && !_jobs.Values.Any(j => j.Base == x) && !_sessions.Values.Any(s => s.Base == x)).ToList();
            foreach (var x in old) { InvalidateCaches(x); Forget(player, x); list.Remove(x); }
            SaveData();
        }

        // equal = the same parts at the same places with the same things in them and the same wires, wherever it stands and however it is turned
        private static bool SameBuild(BaseSave a, BaseSave b)
        {
            Shape x = LookOf(a), y = LookOf(b);
            return x.N == y.N && (x.N == 0 || Fit(x, y, 1f) == x.N);
        }

        // every part twice: where it stands and a point in front of it, so that a turned wall is another one
        private static Shape LookOf(BaseSave b)
        {
            var st = Replay(b, b.Events.Count);
            State x;
            var built = b.Ents.Where(e => st.TryGetValue(e.Id, out x) && x.Built).ToList();
            var children = built.Where(e => e.Parent >= 0).ToLookup(e => e.Parent);
            var wires = new Dictionary<int, string>();
            Action<int, string> end = (id, text) => { string was; wires.TryGetValue(id, out was); wires[id] = was + " " + text; };
            foreach (var w in b.Phases.SelectMany(p => p.Wires).OrderBy(w => w.Out).ThenBy(w => w.In)) { end(w.From, "o" + w.Out + "-" + w.In); end(w.To, "i" + w.In + "-" + w.Out); }
            Func<Ent, string> look = null;
            look = e =>
            {
                string wire;
                wires.TryGetValue(e.Id, out wire);
                return e.Prefab + " " + st[e.Id].Grade + " " + st[e.Id].Skin + " " + st[e.Id].Colour + " " + e.Skin + " " + e.On + " " + e.Num + " " + e.Text + wire + " " + JsonConvert.SerializeObject(e.Items) +
                    string.Join("", children[e.Id].Select(c => "\n" + c.Bone + " " + Mathf.RoundToInt(c.X * 10f) + " " + Mathf.RoundToInt(c.Y * 10f) + " " + Mathf.RoundToInt(c.Z * 10f) + " " + Mathf.RoundToInt(c.RX) + " " + Mathf.RoundToInt(c.RY) + " " + Mathf.RoundToInt(c.RZ) + " " + look(c)).OrderBy(l => l, StringComparer.Ordinal).ToArray());
            };
            var shape = new Shape();
            foreach (var e in built.Where(e => e.Parent < 0))
            {
                string text = look(e);
                var front = new Vector3(e.X, e.Y, e.Z) + Quaternion.Euler(e.RX, e.RY, e.RZ) * new Vector3(0.7f, 0.9f, 1.1f);
                shape.Add(text, e.X, e.Y, e.Z, e.RY);
                shape.Add("front " + text, front.x, front.y, front.z, e.RY);
            }
            shape.Fill(0.2f, 0.06f);
            return shape;
        }

        // ---------- one building, several saves ----------

        private const float VersionShare = 0.6f;      // of the smaller and of the larger save: that many parts are the same
        private const int VersionParts = 5;           // less than that looks like every other start of a base

        // names the server gives; everything else is a name from the player and a base of its own
        private static readonly System.Text.RegularExpressions.Regex _autoName = new System.Text.RegularExpressions.Regex("^(autosave(-.+)?|(whole-build|earlier-build|found-build|before-load|before-recenter)(-[0-9]+)?|build[0-9]+)$");
        private static bool IsAutoName(string name) => name != null && _autoName.IsMatch(name);

        // the parts of a save that stand at its end, ready to be laid over another save
        private class Shape
        {
            private static readonly Dictionary<string, int> _names = new Dictionary<string, int>();
            private static int _ids;

            public ulong Key;
            public int Id, N;                         // Id: another one after every change
            public List<int> P = new List<int>();
            public List<float> X = new List<float>(), Y = new List<float>(), Z = new List<float>(), R = new List<float>();
            public Dictionary<int, List<int>> Of = new Dictionary<int, List<int>>();       // kind of part -> its numbers
            public Dictionary<int, float> Shares = new Dictionary<int, float>();           // Id of another shape -> how much is the same
            private HashSet<long> _cells;
            private float _size;

            public void Clear()
            {
                Id = ++_ids;
                N = 0;
                P.Clear(); X.Clear(); Y.Clear(); Z.Clear(); R.Clear(); Of.Clear(); Shares.Clear();
                _cells = null;
            }

            public void Add(string name, float x, float y, float z, float turn)
            {
                int p;
                if (!_names.TryGetValue(name, out p)) _names[name] = p = _names.Count + 1;
                P.Add(p); X.Add(x); Y.Add(y); Z.Add(z); R.Add(turn);
                List<int> same;
                if (!Of.TryGetValue(p, out same)) Of[p] = same = new List<int>();
                same.Add(N++);
            }

            // a part counts for every cell it is nearer to than "near", so one look is enough to find it. Whole and half metres are in the middle of a cell
            public void Fill(float size = 0.5f, float near = 0.15f)
            {
                if (_cells != null) return;
                _size = size;
                _cells = new HashSet<long>(N * 4);
                for (int i = 0; i < N; i++)
                {
                    int x1 = Cell(X[i] + near), y1 = Cell(Y[i] + near), z1 = Cell(Z[i] + near);
                    for (int x = Cell(X[i] - near); x <= x1; x++) for (int y = Cell(Y[i] - near); y <= y1; y++) for (int z = Cell(Z[i] - near); z <= z1; z++) _cells.Add(Pack(P[i], x, y, z));
                }
            }

            private int Cell(float v) => (int)Math.Floor(v / _size + 0.5f);
            private static long Pack(int p, int x, int y, int z) => ((long)p << 42) ^ ((long)(x & 0x3FFF) << 28) ^ ((long)(y & 0x3FFF) << 14) ^ (long)(z & 0x3FFF);
            public bool Has(int p, float x, float y, float z) => _cells.Contains(Pack(p, Cell(x), Cell(y), Cell(z)));
        }

        // How many parts of a stand in b too, when one part is laid over the same kind of part there; 0 = less than share of the larger one.
        // The rarest kinds first: a base has one tool cupboard but hundreds of walls.
        // ponytail: 120 placements at most, a pair of bases without any rare part could be missed
        private static int Fit(Shape a, Shape b, float share)
        {
            int most = Math.Max(a.N, b.N), need = (int)Math.Ceiling(most * share - 0.001f), common = 0, best = 0, tries = 120;
            if (a.N == 0 || Math.Min(a.N, b.N) < need) return 0;
            foreach (var kind in a.Of) { List<int> same; if (b.Of.TryGetValue(kind.Key, out same)) common += Math.Min(kind.Value.Count, same.Count); }
            if (common < need) return 0;
            b.Fill();
            foreach (var kind in a.Of.Where(k => b.Of.ContainsKey(k.Key)).OrderBy(k => b.Of[k.Key].Count))
            {
                int refs = Math.Min(4, kind.Value.Count);
                for (int r = 0; r < refs; r++)
                    foreach (int j in b.Of[kind.Key])
                    {
                        if (tries-- == 0) return best;
                        int n = Laid(a, b, kind.Value[r * kind.Value.Count / refs], j, need);
                        if (n == 0) continue;
                        best = n;
                        need = n + 1;
                        if (best >= most * 0.97f) return best;
                    }
            }
            return best;
        }

        // part i of a on part j of b: how many others lie on each other, 0 = less than need
        private static int Laid(Shape a, Shape b, int i, int j, int need)
        {
            double turn = (b.R[j] - a.R[i]) * Math.PI / 180.0;
            float sin = (float)Math.Sin(turn), cos = (float)Math.Cos(turn);
            float ox = b.X[j] - a.X[i] * cos - a.Z[i] * sin, oy = b.Y[j] - a.Y[i], oz = b.Z[j] + a.X[i] * sin - a.Z[i] * cos;
            int missed = 0, spare = a.N - need;
            for (int n = 0; n < a.N; n++)
            {
                int k = (int)(n * 7919L % a.N);       // from all over the base: a wrong placement is noticed after a few parts
                if (a.N % 7919 == 0) k = n;
                if (!b.Has(a.P[k], ox + a.X[k] * cos + a.Z[k] * sin, oy + a.Y[k], oz - a.X[k] * sin + a.Z[k] * cos) && (++missed > spare || n < 8 && missed > 6 || n < 32 && missed > 19)) return 0;
            }
            return a.N - missed;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BaseSave, Shape> _outlines = new System.Runtime.CompilerServices.ConditionalWeakTable<BaseSave, Shape>();

        private static Shape ShapeOf(BaseSave b)
        {
            var shape = _outlines.GetOrCreateValue(b);
            // a part never moves and every new one has a new number, so what was built and removed tells everything (StampOf reads far more)
            ulong key = 14695981039346656037UL;
            Mix(ref key, b.NextId); Mix(ref key, b.Ents.Count);
            foreach (var ev in b.Events) Mix(ref key, (long)ev.E * 4 + ev.T);
            if (shape.Id != 0 && shape.Key == key) return shape;
            shape.Clear();
            shape.Key = key;
            var built = new HashSet<int>();
            foreach (var ev in b.Events) if (ev.T == 0) built.Add(ev.E); else if (ev.T == 2) built.Remove(ev.E);
            foreach (var e in b.Ents) if (e.Parent < 0 && built.Contains(e.Id)) shape.Add(e.Prefab, e.X, e.Y, e.Z, e.RY);
            return shape;
        }

        private static float ShareOf(Shape x, Shape y)
        {
            float share;
            if (!x.Shares.TryGetValue(y.Id, out share)) x.Shares[y.Id] = share = x.N < VersionParts || y.N < VersionParts ? 0f : Fit(x, y, VersionShare) / (float)Math.Max(x.N, y.N);
            return share;
        }

        // Every save -> the main save of its building, which may be itself. Only saves with a name from the server go under another
        // one: the base of the player that is most like it, else the newest of those that are alike. Looked at when a list opens
        private static Dictionary<BaseSave, BaseSave> HeadsOf(List<BaseSave> list)
        {
            var heads = new Dictionary<BaseSave, BaseSave>();
            var named = list.Where(b => !IsAutoName(b.Name)).ToList();
            var alone = new List<BaseSave>();
            var shapes = list.ToDictionary(b => b, ShapeOf);
            foreach (var b in named) heads[b] = b;
            foreach (var b in list.Where(b => IsAutoName(b.Name)).OrderByDescending(SavedAt, StringComparer.Ordinal))
            {
                BaseSave head = null;
                float most = 0f;
                foreach (var x in named)
                {
                    float share = ShareOf(shapes[b], shapes[x]);
                    if (share > most) { most = share; head = x; }
                }
                if (head == null) head = alone.Find(x => ShareOf(shapes[b], shapes[x]) > 0f);
                if (head == null) alone.Add(b);
                heads[b] = head ?? b;
            }
            return heads;
        }

        // all saves of the building this one belongs to: the main one, then the newest first
        private static List<BaseSave> FamilyOf(Dictionary<BaseSave, BaseSave> heads, BaseSave b)
        {
            var head = heads[b];
            return heads.Where(p => p.Value == head).Select(p => p.Key).OrderBy(x => x == head ? 0 : 1).ThenByDescending(SavedAt, StringComparer.Ordinal).ToList();
        }

        private static string VersionKind(BaseSave b)
        {
            if (b.Name == AutoName) return "Saved by itself when you left the island";
            if (IsSlot(b.Name)) return "Saved by itself when you left " + b.Name.Substring(AutoName.Length + 1).Replace("build_", "").Replace("godrock_", "").Replace('_', ' ');
            if (b.Name.StartsWith(WholeName)) return "Kept whole, some parts did not come up";
            if (b.Name.StartsWith(FoundName)) return "Stood on the island when you got it";
            if (b.Name.StartsWith(EarlierName)) return "How it was before";
            if (b.Name.StartsWith(LoadName)) return "What stood here before the last load";
            if (b.Name.StartsWith(MoveName)) return "Before it was moved to the middle";
            return IsOpen(b) ? "Reworked, still being recorded" : "Reworked";
        }

        // for the answer after a save: he has not made a base of its own
        private string VersionText(BasePlayer player, BaseSave b)
        {
            BaseSave head;
            if (!IsAutoName(b.Name) || !HeadsOf(BasesOf(player)).TryGetValue(b, out head) || head == b) return "";
            return "'" + b.Name + "' is a new version of '" + head.Name + "', which stays as it was. As a base of its own: /base name Name\n";
        }

        // This version gets the name of its base, the save that had it stays as "earlier-build". What the server writes over by
        // itself is copied and not renamed: the island comes back from it
        private void MakeMain(BasePlayer player, BaseSave b)
        {
            if (b == null) return;
            var list = BasesOf(player);
            var head = HeadsOf(list)[b];
            if (head == b || IsAutoName(head.Name)) return;
            if (head.Before != null || b.Before != null) { UiKit.Toast(player, "Save or discard the changes first", "triangle-alert", UiKit.Warn); return; }
            string name = head.Name;
            Rename(player, head, FreeName(player, EarlierName));
            if (IsSlot(b.Name) || b.Name.StartsWith(LoadName) || b.Waiting)
            {
                b = Clone(b);
                b.Name = name;
                b.Waiting = b.Empty = b.Auto = false;
                b.LeftOut = null;
                list.Add(b);
            }
            else Rename(player, b, name);
            b.Desc = head.Desc;
            b.Tags = head.Tags.ToList();
            b.Public = head.Public;
            head.Public = false;
            MoveVotes(player.userID, head.Name, name);
            UiOf(player).Base = name;
            SaveData();
            UiKit.Toast(player, "'" + name + "' is this version now, the one before is '" + head.Name + "'", "circle-check", UiKit.Success);
        }

        // the whole build without the animation, a few milliseconds of work per frame
        private void BuildNow(Job job, Action done)
        {
            job.XRay = false;
            job.AtOnce = job.Paused = true;          // the ticker with its menu and messages leaves this one alone
            job.Target = job.Base.Phases[job.PhaseIndex].End;
            if (!job.Base.Finished) job.Base.LeftOut = new HashSet<int>(job.ByEnt.Keys);      // cut off by a crash: what is missing was not torn down. Step sets it right at the end
            Action next = null;
            next = () =>
            {
                if (job.Closed) return;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (job.Cursor < job.Target && watch.ElapsedMilliseconds < _restoreMs) Step(job, true);
                if (job.Cursor < job.Target) { NextTick(next); return; }
                job.AtOnce = false;
                done();
            };
            NextTick(next);
        }

        private const string LoadName = "before-load";
        private readonly Dictionary<ulong, long> _loaded = new Dictionary<ulong, long>();      // what stood there right after a load

        private static long Sign(HashSet<BaseEntity> parts)
        {
            long sum = parts.Count;
            foreach (var e in parts) { var block = e as BuildingBlock; sum += (long)e.net.ID.Value * 31 + (block != null ? (int)block.grade * 7 + ColourOf(block) : 0) + (long)e.skinID + e.transform.localPosition.GetHashCode(); }
            return sum;
        }

        // On the own island a base comes up at once, the way it was saved: at the same place when it was saved on such an island,
        // else in the middle. false = the placement tool has to do it: next to a rock it was not built for, or as a guest.
        // What stands there is replaced and kept as "before-load", unless it is just the last load without a change.
        private bool LoadOnPlot(BasePlayer player, BaseSave b, int phase, object[] plot)
        {
            string on = (string)plot[0];
            var center = (Vector3)plot[1];
            float half = (float)plot[2], yaw = b.RYaw;
            bool flat = on.StartsWith("build_");
            if (!(bool)plot[3] || !flat && b.On != on) return false;
            var at = center + new Vector3(b.RX, b.RY, b.RZ);
            if (flat && (b.On == null || !b.On.StartsWith("build_")))
            {
                var st = Replay(b, b.Phases[phase - 1].End);
                var feet = b.Ents.Where(e => { State x; return e.Parent < 0 && e.Corners != null && e.Corners.Count >= 6 && st.TryGetValue(e.Id, out x) && x.Built; }).ToList();
                if (feet.Count == 0) return false;
                at = center + new Vector3(-(feet.Min(e => e.X) + feet.Max(e => e.X)) / 2f, 0.5f - feet.Min(e => e.Y), -(feet.Min(e => e.Z) + feet.Max(e => e.Z)) / 2f);
                yaw = 0f;
            }
            var island = IslandAt(center, half);
            var parts = PlotParts(center, half);
            if (Halfway(island, parts)) { UiKit.Toast(player, "Not now: a preview or a load is running here", "info", UiKit.Warn); return true; }
            string kept = null;
            bool undo = UndoPoint(player, island, "before loading '" + b.Name + "'", true);
            long mark = UndoMark(player);
            if (parts.Count > 0)
            {
                long was;
                if (!_loaded.TryGetValue(player.userID, out was) || was != Sign(parts))
                {
                    var copy = b.Name == LoadName ? StoreAs(player, parts, FreeName(player, LoadName)) : StoreAs(player, parts, LoadName);
                    if (copy == null) { UiKit.Toast(player, "Your build could not be saved, so nothing was changed.", "triangle-alert", UiKit.Warn); return true; }
                    copy.Desc = "Safety copy of what stood here before the last load";
                    kept = copy.Name;
                }
                Release(player, island);
                if (!Flush()) { UiKit.Toast(player, "Your build could not be saved, so nothing was changed.", "triangle-alert", UiKit.Warn); return true; }
                Wipe(parts);
            }
            UiKit.Close(player);
            var job = BeginJob(player, b, at, yaw, phase - 1);
            BuildNow(job, () =>
            {
                _loaded[player.userID] = Sign(PlotParts(center, half));
                int missing = IsSlot(b.Name) ? KeepWhole(player, job) : Missing(player, job);       // a slot is written over with what stands here
                if (undo && player.IsConnected) AdminChatCommands?.Call("IslandStep", player, mark);
                if (EditNow(player, job)) return;
                if (b.Phases.Count > 1 && player.IsConnected) { job.Paused = false; ShowBuildUi(player, job); }      // steps through the phases
                else EndJob(job);
                if (player.IsConnected) UiKit.Toast(player, "'" + b.Name + "' loaded." + (missing > 0 ? " " + missing + " parts are missing." : "") + (kept != null ? " Your last build is kept as '" + kept + "'." : ""), "circle-check", UiKit.Success);
            });
            return true;
        }

        private void ForgetTester(ulong id)
        {
            _sessions.Remove(id);
            _undo.Remove(id);
            _drafts.Remove(id);
            _loaded.Remove(id);
            if (_backups.Remove(id)) WriteSafe(BackupFile, _backups);
            if (_bases.Remove(id)) SaveData();
        }

        private const string AutoName = "autosave", MoveName = "before-recenter";

        // the upkeep per day of all these tool cupboards together
        private Dictionary<string, int> UpkeepOf(List<BaseEntity> cupboards)
        {
            var total = new Dictionary<string, int>();
            foreach (var tc in cupboards.OfType<BuildingPrivlidge>()) if (!tc.IsDestroyed) AddCost(total, UpkeepOfTc(tc));
            return total;
        }

        // Moves the whole build so that its foundations lie around the middle of the island. null = done, else why not
        private string PlotRecenter(BasePlayer player, Vector3 center, float half)
        {
            var parts = IslandParts(IslandAt(center, half), Raisable);
            var feet = parts.Where(e => IsFoundation(e as BuildingBlock)).Select(e => e.transform.position).ToList();
            if (feet.Count == 0) return "There is no foundation on your island.";
            var middle = new Vector3((feet.Min(f => f.x) + feet.Max(f => f.x)) / 2f, 0f, (feet.Min(f => f.z) + feet.Max(f => f.z)) / 2f);
            var shift = new Vector3(center.x - middle.x, 0f, center.z - middle.z);
            if (shift.magnitude < 0.5f) return "It already stands in the middle.";
            string no = PlotMove(player, IslandAt(center, half), parts, shift, "before moving it to the middle");
            return no == "" ? "A preview or a load is running here, end it first." : no;
        }

        // Moves the whole build up or down. null = done, "" = something is being built there right now, else why not
        private string PlotLift(BasePlayer player, Vector3 center, float half, float by)
        {
            var parts = IslandParts(IslandAt(center, half), Raisable);
            var feet = parts.Where(e => IsFoundation(e as BuildingBlock)).Select(e => e.transform.position.y - center.y).ToList();
            if (feet.Count == 0) return Halfway(IslandAt(center, half), new HashSet<BaseEntity>()) ? "" : "There is no foundation on your island.";
            float low = feet.Min(), to = Mathf.Clamp(low + by, Mathf.Min(low, -3f), Mathf.Max(low, 20f));
            if (Mathf.Abs(to - low) < 0.01f) return by > 0f ? "It cannot go any higher." : "It cannot go any lower.";
            return PlotMove(player, IslandAt(center, half), parts, Vector3.up * (to - low), "before changing the height");
        }

        // Everything players put on the island, boats, cars and dropped things included; returns how many. By hand it can be undone;
        // right after PlotStore (the player leaves) or without a player it is saved or nobody's. -1 = it could not be saved, nothing was removed
        private int PlotClear(BasePlayer player, Vector3 center, float half)
        {
            var plot = IslandAt(center, half);
            int frame;
            if (player == null || _stored.TryGetValue(player.userID, out frame) && frame == Time.frameCount) return ClearIsland(player, plot);
            var parts = PlotParts(center, half);
            bool undo = UndoPoint(player, plot, "before clearing", true);
            long mark = UndoMark(player);
            if (parts.Count > 0 && (Halfway(plot, parts) || !undo && StoreAs(player, parts, LoadName) == null))
            {
                UiKit.Toast(player, "Nothing was removed: end the preview or the load first", "triangle-alert", UiKit.Warn);
                return -1;
            }
            int removed = ClearIsland(player, plot);
            if (undo && removed > 0 && player.IsConnected) AdminChatCommands?.Call("IslandStep", player, mark);
            return removed;
        }

        private int ClearIsland(BasePlayer player, Vector4 plot)
        {
            Release(player, plot);
            if (!Flush())
            {
                if (player != null && player.IsConnected) UiKit.Toast(player, "Nothing was removed: the bases could not be written to the disk", "triangle-alert", UiKit.Warn);
                return -1;
            }
            Func<BaseEntity, bool> boat = e => e is PlayerBoat || e is BoatBuildingBlock;
            Func<BaseEntity, bool> ours = e => !e.IsDestroyed && !(e is BasePlayer) && !(e is ResourceEntity) && !(e is BoatBuildingStation && ((BoatBuildingStation)e).IsStatic) && e.GetParentEntity() == null &&
                (e.OwnerID != 0 || e is BaseVehicle || e is DroppedItem || e is DroppedItemContainer || e is BaseCorpse || Savable(e));
            var doomed = new HashSet<BaseEntity>(IslandParts(plot, ours));
            foreach (var n in BaseNetworkable.serverEntities)          // what floats at the boat station
            {
                var e = n as BaseEntity;
                if (e == null || !boat(e) && (e.OwnerID == 0 || Savable(e)) || !ours(e)) continue;      // building parts there may belong to the next island, ours are in already
                var at = e.transform.position;
                if (at.x > plot.x && at.x < plot.x + plot.w + 60f && Mathf.Abs(at.z - plot.z) < 25f) doomed.Add(e);
            }
            Wipe(doomed);
            return doomed.Count;
        }

        // Before an island is emptied: its previews and loads end, and what the recordings have goes into their bases. They go on
        // when the base stands again (AutoTrack)
        private void Release(BasePlayer own, Vector4 plot)
        {
            var parts = PlotParts(plot, plot.w);
            foreach (var job in _jobs.Values.Where(j => OnPlot(j.O, plot, plot.w) || j.Live.Values.Any(parts.Contains)).ToList())
            {
                if (job.Restore && job.Player != null) { RestoreBase(job.Player, job); parts = PlotParts(plot, plot.w); }
                else { job.Hidden.Clear(); EndJob(job); }
            }
            var ids = new HashSet<ulong>(parts.Select(e => e.net.ID.Value));
            foreach (var pair in _sessions.ToList())
            {
                var s = pair.Value;
                if (!(s.HasAnchor && OnPlot(s.O, plot, plot.w)) && !s.Map.Keys.Any(ids.Contains)) continue;
                var player = own != null && own.userID == pair.Key ? own : BasePlayer.FindByID(pair.Key) ?? BasePlayer.FindSleeping(pair.Key);
                if (player != null)
                {
                    if (s.Ask != null) Answer(player, false);
                    SaveRunning(player, s);
                    UiKit.Hide(player, AreaUi);
                }
                _sessions.Remove(pair.Key);
            }
        }

        private void Wipe(IEnumerable<BaseEntity> parts)
        {
            _quiet = true;
            try { foreach (var e in parts.ToList()) if (e != null && !e.IsDestroyed) Vanish(e); }
            finally { _quiet = false; }
        }

        // RCON self-check without a world: titles, tags, search and the skin rule
        [ConsoleCommand("base.browsertest")]
        private void CmdBrowserTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            Action<bool, string> check = (ok, text) => { if (!ok) problems.Add(text); };
            check(NameOf(" 6 man  Bunker! ") == "6-man-Bunker", "title: " + NameOf(" 6 man  Bunker! "));
            check(NameOf(new string('a', 40)).Length == 24 && !ValidName(NameOf("!!!")), "title length or empty title");
            check(TagOf("Big Bunker") == "big-bunker" && TagOf("#Solo") == "solo", "tag: " + TagOf("#Solo"));
            check(Typed(new ConsoleSystem.Arg(ConsoleSystem.Option.Server, "base.ui save title Big Bunker 2"), 2) == "Big Bunker 2" && Typed(new ConsoleSystem.Arg(ConsoleSystem.Option.Server, "base.ui save tag solo"), 2) == "solo", "typed text arrives as " + Typed(new ConsoleSystem.Arg(ConsoleSystem.Option.Server, "base.ui save title Big Bunker 2"), 2));
            var b = new BaseSave { Name = "6man-Bunker", Tags = { "trio", "cheap" } };
            check(Matches(b, "", null) && Matches(b, "BUNK", null) && Matches(b, "tri 6man", null) && Matches(b, "#cheap", null), "search misses a title or tag");
            check(!Matches(b, "bunker duo", null) && !Matches(b, "", "duo") && Matches(b, "6man", "trio"), "search finds too much");

            var chair = _deployItem.Values.FirstOrDefault(d => d.steamDlc != null && d.isRedirectOf == null);
            var door = _deployItem.Values.FirstOrDefault(d => d.isRedirectOf != null && d.steamItem != null);
            b.Ents.Add(new Ent { Id = 1, Prefab = "assets/prefabs/building core/wall/wall.prefab" });
            b.Ents.Add(new Ent { Id = 2, Prefab = chair != null ? DeployPrefab(chair.shortname) : "", Skin = 5 });
            b.Ents.Add(new Ent { Id = 3, Prefab = door != null ? DeployPrefab(door.shortname) : "", Skin = 7 });
            b.Events.AddRange(new[] { new Ev { E = 1 }, new Ev { E = 2 }, new Ev { E = 3 }, new Ev { E = 1, T = 1, G = 3, S = 10220 } });
            b.Phases.Add(new Phase { Name = "a", End = 2 });
            b.Phases.Add(new Phase { Name = "b", End = 4 });
            b.From = "1|x"; b.Author = "x"; b.Public = true;
            var mine = Portable(b);
            check(mine.From == null && mine.Author == null && !mine.Public && mine.Tags.Count == 2, "a shared file names its owner, or lost its tags");
            OwnOnly(mine, id => true, def => true);
            check(mine.Ents.Count == 3 && mine.Ents[2].Skin == 7 && mine.Events[3].S == 10220, "an owner lost something");
            OwnOnly(b, id => false, def => def.steamDlc == null);
            check(b.Events.Last().S == 0 && b.Ents.All(e => e.Skin == 0), "a skin nobody owns is left");
            if (chair != null) check(b.Ents.Count == 2 && b.Phases[0].End == 1 && b.Phases[1].End == 3, "the DLC item is left or the phases are off: " + b.Phases[0].End + " " + b.Phases[1].End);
            if (door != null) check(b.Ents.Last().Prefab == DeployPrefab(door.isRedirectOf.shortname), "the skin door stayed: " + b.Ents.Last().Prefab);
            // the real question, asked for somebody who owns nothing: only what the game gives to everybody may stay
            var poor = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", Vector3.up * 500f) as BasePlayer;
            poor.enableSaving = false;
            poor.userID = TestId;
            poor.UserIDString = TestId.ToString();
            poor.Spawn();
            var items = SteamItems();
            int big = items.Keys.Count(v => v > int.MaxValue), kept = items.Count(x => OwnsSkin(poor, x.Key)), free = items.Count(x => ItemSkinDirectory.FindByInventoryDefinitionId(x.Value).invItem?.HasUnlocked(poor) ?? false);
            check(big > 0, "no workshop skin above the int range to test with");
            check(kept == free && kept < items.Count / 10, "a stranger keeps " + kept + " of " + items.Count + " skins, free for all are " + free);
            check(!OwnsSkin(poor, 99999999999UL), "an unknown skin counts as owned");
            // ratings, on two bases of a tester
            _bases.Remove(TestId);
            foreach (string key in _votes.Keys.Where(k => k.StartsWith(TestId + "|")).ToList()) _votes.Remove(key);
            Func<string, string, BaseSave> publish = (name, tag) =>
            {
                var one = new BaseSave { Name = name, Public = true, Tags = { "solo", tag } };
                one.Phases.Add(new Phase { Name = "a", Saved = "" });
                BasesOf(poor).Add(one);
                return one;
            };
            BaseSave liked = publish("rate-liked", "2x"), lucky = publish("rate-lucky", "10x");
            publish("rate-none", "2x").Loads = 9;
            Func<List<Shared>> his = () => Published().Where(x => x.Owner == TestId).ToList();
            Func<string, Shared> hit = name => his().FirstOrDefault(x => x.Base.Name == name);
            Func<Browse, string> find = s => string.Join(" ", Find(his(), s).Select(x => x.Base.Name).ToArray());
            const ulong Voter = 4242424242;
            check(Vote(Voter, hit("rate-liked"), 3) == null && Vote(Voter, hit("rate-liked"), 9) == null && hit("rate-liked").Votes.Count == 1 && hit("rate-liked").Votes[Voter] == 9, "rating: a second vote does not replace the first");
            check(Vote(Voter + 1, hit("rate-liked"), 8) == null && Average(hit("rate-liked").Votes) == 8.5 && Stars(hit("rate-liked").Votes) == "★ 8.5", "rating: average " + Average(hit("rate-liked").Votes));
            check(Vote(Voter, hit("rate-liked"), 0) != null && Vote(Voter, hit("rate-liked"), 11) != null && Vote(TestId, hit("rate-liked"), 10) != null && Vote(Voter, null, 5) != null && hit("rate-liked").Votes.Count == 2, "rating: took 0, 11, his own base or one that is not there");
            for (ulong i = 2; i < 6; i++) Vote(Voter + i, hit("rate-liked"), 9);
            Vote(Voter, hit("rate-lucky"), 10);
            check(find(new Browse { Best = true }) == "rate-liked rate-lucky rate-none", "rating: best first gives " + find(new Browse { Best = true }));
            check(find(new Browse()).StartsWith("rate-none "), "rating: most loaded first gives " + find(new Browse()));
            check(find(new Browse { Min = 9 }) == "rate-lucky" && find(new Browse { Min = 8, Best = true }) == "rate-liked rate-lucky", "rating: 9 or better gives " + find(new Browse { Min = 9 }));
            check(find(new Browse { Tags = { "2x", "solo" }, Min = 5 }) == "rate-liked" && find(new Browse { Tags = { "2x", "10x" } }) == "" && find(new Browse { Tags = { "10x" }, Query = "lucky" }) == "rate-lucky", "rating: tags and rating together");
            check(!SyncExport(poor).Values.Any(v => v.Contains(Voter.ToString())), "rating: a voter is in a file for GitHub");
            Rename(poor, liked, "rate-renamed");
            check(liked.Name == "rate-renamed" && hit("rate-renamed").Votes.Count == 6 && !_votes.ContainsKey(TestId + "|rate-liked"), "rating: lost by a new name");
            var stored = ReadSafe<Dictionary<string, Dictionary<ulong, int>>>(VoteFile);
            check(stored != null && stored.ContainsKey(TestId + "|rate-renamed") && stored[TestId + "|rate-renamed"].Count == 6, "rating: not in the file");
            lucky.Public = false;
            check(hit("rate-lucky") == null, "rating: a private base can be rated");
            lucky.Public = true;
            check(hit("rate-lucky").Votes.Count == 1, "rating: gone after publishing again");
            Delete(poor, "rate-renamed");
            Delete(poor, "rate-lucky");
            check(!_votes.Keys.Any(k => k.StartsWith(TestId + "|")), "rating: votes of a deleted base stay");
            _bases.Remove(TestId);
            _ui.Remove(TestId);
            SaveData();
            poor.Kill();
            Puts("browser: " + items.Count + " skins known (" + big + " workshop), " + kept + " free for all; " + _bases.Sum(x => x.Value.Count) + " saves, " + Published().Count + " published, DLC item " + (chair?.shortname ?? "none") + ", skin door " + (door?.shortname ?? "none") + ". " +
                (problems.Count == 0 ? "PASS" : problems.Count + " problems\n  " + string.Join("\n  ", problems.ToArray())));
        }

        // ---------- the raid starts ----------

        // RaidSim: every build on the plot is done at once, with real materials and nothing left out, and can fall from now on
        private void BasesReady(Vector3 center, float half)
        {
            foreach (var job in _jobs.Values.Where(j => OnPlot(j.O, center, half)).ToList())
            {
                if (job.Restore && job.Player != null) RestoreBase(job.Player, job);
                else if (job.Closed) { XRay(job); EndJob(job); }
                else FinishJob(job);
            }
            foreach (var s in _sessions.Values) if (s.HasAnchor && OnPlot(s.O, center, half)) s.Tracking = false; // a raid is no recording
            var parts = new List<StabilityEntity>();
            var teams = new Dictionary<ulong, HashSet<ulong>>();
            foreach (var n in BaseNetworkable.serverEntities)
            {
                var e = n as BaseEntity;
                if (e == null || e.IsDestroyed || e.net == null || !OnPlot(e.transform.position, center, half)) continue;
                if (e is StabilityEntity) parts.Add((StabilityEntity)e);
                Reg reg;
                if (_reg.TryGetValue(e.net.ID.Value, out reg)) reg.Tc = TcIdOf(e);
                if (!(e is BuildingPrivlidge) && !(e is AutoTurret) && !(e is CodeLock)) continue;
                // the teams as they are now: someone may have joined or changed sides since the base was placed
                ulong owner = RoomOf(e.OwnerID) != 0 ? e.OwnerID : PeopleOf(TcOf(e)).FirstOrDefault(id => RoomOf(id) != 0);
                if (owner == 0) continue;
                HashSet<ulong> team;
                if (!teams.TryGetValue(owner, out team)) teams[owner] = team = TeamOf(owner);
                Authorise(e, team, null);
            }
            Settle(parts);
        }

        // Loaded parts stand on "grounded" and never fall. Here they get their real supports: the stability is worked
        // out completely before the server looks at it, and what would not hold (a door a hair off its socket) stays
        // grounded, the lowest part of a building first because that may carry the rest.
        // fall: when much of it hangs in the air the building was damaged before, then that comes down. Returns the share that hung.
        private static float Settle(List<StabilityEntity> parts, bool fall = false)
        {
            float hung = 0f;
            foreach (var p in parts) p.grounded = GroundedPrefab(p) || IsFoundation(p as BuildingBlock);
            foreach (var p in parts) p.InitializeSupports();
            foreach (var p in parts)
            {
                p.cachedStability = p.grounded ? 1f : 0f;
                p.cachedDistanceFromGround = p.grounded ? 1 : int.MaxValue;
            }
            var order = parts.OrderBy(p => p.transform.position.y).ToList();
            for (int round = 0; round < 20; round++)
            {
                bool moving = true;
                for (int pass = 0; moving && pass < 40; pass++)
                {
                    moving = false;
                    foreach (var p in order)
                    {
                        if (p.grounded) continue;
                        StabilityEntity by;
                        int distance = p.DistanceFromGround();
                        float value = p.SupportValue(out by);
                        if (distance == p.cachedDistanceFromGround && Mathf.Abs(value - p.cachedStability) < 0.0005f) continue;
                        p.cachedDistanceFromGround = distance;
                        p.cachedStability = value;
                        moving = true;
                    }
                }
                var weak = order.Where(p => !p.grounded && p.cachedStability < ConVar.Stability.collapse + 0.01f).ToList();
                if (weak.Count == 0) break;
                if (round == 0) hung = weak.Count / (float)parts.Count;
                if (fall && hung > MaxHung) { foreach (var p in weak) p.UpdateStability(); break; }
                foreach (var building in weak.GroupBy(p => p.buildingID))
                {
                    float low = building.Min(p => p.transform.position.y) + 0.5f;
                    foreach (var p in building)
                    {
                        if (round < 19 && p.transform.position.y > low) continue;
                        p.grounded = true;
                        _held.Add(p);
                        p.cachedStability = 1f;
                        p.cachedDistanceFromGround = 1;
                    }
                }
            }
            foreach (var p in parts) { p.stabilityStrikes = 0; p.SendNetworkUpdate(); }
            return hung;
        }

        private const float MaxHung = 0.25f;
        private static readonly HashSet<StabilityEntity> _held = new HashSet<StabilityEntity>();      // stay grounded on purpose
        private static readonly Dictionary<uint, bool> _groundedPrefab = new Dictionary<uint, bool>();

        private static bool GroundedPrefab(StabilityEntity p)
        {
            bool grounded;
            if (_groundedPrefab.TryGetValue(p.prefabID, out grounded)) return grounded;
            var prefab = GameManager.server.FindPrefab(p.PrefabName);
            var part = prefab != null ? prefab.GetComponent<StabilityEntity>() : null;
            return _groundedPrefab[p.prefabID] = part == null || part.grounded;
        }

        // RCON: a loaded tower in the air stands until its foundation is blown up, one that hangs already comes down with the next
        // hit. Then a dry run over every building that stands: how much of it would hang.
        [ConsoleCommand("base.falltest")]
        private void CcFallTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            Func<float, List<StabilityEntity>> tower = x =>
            {
                var list = new List<StabilityEntity>();
                Action<string, float, float> put = (name, side, y) =>
                {
                    var b = (BuildingBlock)GameManager.server.CreateEntity("assets/prefabs/building core/" + name + ".prefab", new Vector3(x + side, 700f + y, 800f));
                    b.enableSaving = false;
                    b.OwnerID = TestId;
                    b.grounded = true;
                    b.Spawn();
                    if (list.Count == 0) b.AttachToBuilding(BuildingManager.server.NewBuildingID()); else b.AttachToBuilding(list[0]);
                    list.Add(b);
                };
                put("foundation/foundation", 0f, 0f);
                for (int i = 0; i < 4; i++) { put("wall/wall", 1.5f, i * 3f); put("floor/floor", 0f, i * 3f + 3f); }
                return list;
            };
            Action<StabilityEntity> blow = p => p.Die(new HitInfo(null, p, Rust.DamageType.Explosion, 99999f));
            var whole = tower(0f);
            var hanging = tower(60f);
            Physics.SyncTransforms();
            timer.Once(1f, () =>
            {
                _quiet = true;                  // or LetGo lets the rest fall
                try { hanging[0].Kill(); }      // as before this fix: the foundation is gone, the rest stands on "grounded"
                finally { _quiet = false; }
                blow(whole[8]);                 // the top floor: the rest has to stay
            });
            timer.Once(4f, () =>
            {
                int left = whole.Count(p => p != null && !p.IsDestroyed), air = hanging.Count(p => p != null && !p.IsDestroyed);
                if (left != 8) problems.Add("without its top floor " + left + " of 8 parts stand");
                if (air != 8) problems.Add("the hanging tower was " + air + " parts before the hit");
                blow(whole[0]);
                blow(hanging[8]);
            });
            timer.Once(12f, () =>
            {
                int left = whole.Count(p => p != null && !p.IsDestroyed), air = hanging.Count(p => p != null && !p.IsDestroyed);
                if (left + air > 0) problems.Add("still in the air: " + left + " and " + air);
                foreach (var p in whole.Concat(hanging)) if (p != null && !p.IsDestroyed) p.Kill();
                var info = new List<string>();
                foreach (var building in BuildingManager.server.buildingDictionary.Values.ToList())
                {
                    var parts = building.decayEntities.OfType<StabilityEntity>().Where(p => p != null && !p.IsDestroyed && p.OwnerID != 0).ToList();
                    if (parts.Count < 20) continue;
                    var was = parts.Select(p => new { p, p.grounded, p.cachedStability, p.cachedDistanceFromGround, held = _held.Contains(p) }).ToList();
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    float hung = Settle(parts);
                    info.Add(parts.Count + " parts at " + parts[0].transform.position.ToString("0") + ": " + (hung * 100f).ToString("0.0") + "% hang, " + watch.ElapsedMilliseconds + " ms");
                    foreach (var w in was)
                    {
                        w.p.grounded = w.grounded;
                        w.p.cachedStability = w.cachedStability;
                        w.p.cachedDistanceFromGround = w.cachedDistanceFromGround;
                        if (!w.held) _held.Remove(w.p);
                    }
                }
                Puts("falltest: " + (problems.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", problems)) + " | " + string.Join(" | ", info));
            });
        }

        // ---------- the phases of the base being built: tab of the building tools, /phase ----------

        private const string PhasesPage = "phases";

        private void OpenPhases(BasePlayer player)
        {
            AutoTrack(player);
            var ui = UiOf(player);
            ui.PhaseDelete = 0;
            ui.ConfirmDelete = false;
            DrawPhasesPage(player);
        }

        private void DrawPhasesPage(BasePlayer player) =>
            UiKit.ShowBuild(player, PhasesPage, !CanUse(player), false, ui => DrawPhases(ui, SessionOf(player), JobOf(player), UiOf(player), !_noAutosave.Contains(player.userID)));

        private static void DrawPhases(UiKit.Ui ui, Session s, Job job, UiState state, bool auto)
        {
            var b = s?.Base;
            bool preview = job != null && job.Restore, on = s != null && s.Tracking;
            int running = b == null ? 0 : Running(b);
            ui.Header("Phases", b == null ? "No base is being recorded" : b.Name + (b.Finished ? ", finished" : ", phase " + running + (on ? " is being recorded" : " is on hold")), UiKit.Navigation.Length > 0 ? "lobby.ui tab build" : null);

            string card = ui.Card(ui.Root, 28, 76, 464, 438);
            ui.Panel(card, 20, 22, 10, 10, on ? UiKit.Pvp : UiKit.Alpha(UiKit.White, 0.3f), 5);
            ui.Text(card, 40, 13, 330, 28, preview ? "Preview of phase " + job.PhaseIndex : b != null && b.Finished ? "Finished" : on ? "Recording phase " + running : "Recording is off", 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            ui.Toggle(card, 400, 14, on, preview ? null : "base.ui phase record");
            int built = 0, better = 0, removed = 0;
            if (b != null)
                foreach (var ev in (IsOpen(b) ? b.Events.Skip(PhaseStart(b, running)) : Enumerable.Empty<Ev>()).Concat(s.Pending)) { if (ev.T == 0) built++; else if (ev.T == 1) better++; else removed++; }
            ui.Text(card, 40, 39, 400, 18, built + " built  ·  " + better + " upgraded  ·  " + removed + " removed in this phase" + (s?.Old != null && s.Old.Count > 0 ? "  ·  base from before left out" : ""), 12, ui.T.Muted);

            ui.Text(card, 20, 72, 90, 30, "Base", 13, ui.T.Muted);
            ui.Text(card, 20, 108, 90, 18, "Phase name", 13, ui.T.Muted);
            ui.Text(card, 20, 125, 90, 14, "optional", 11, ui.T.Faint);      // not in the field: it would stay there while he types
            if (b != null)
            {
                ui.Field(card, 114, 72, 330, 30, b.Name, "base.ui phase name", 24);
                string label = s.Label ?? (IsOpen(b) ? b.Phases[running].Name : null) ?? "";
                ui.Field(card, 114, 110, 330, 30, label, "base.ui phase label", 40);
            }
            bool can = b != null && !b.Finished && !preview;
            ui.Primary(card, 20, 154, 268, 40, b != null && b.Finished ? "Finished" : "Save phase " + running, can ? "base.ui phase save" : null, ui.T.Accent, "check", 15);
            ui.Secondary(card, 296, 154, 148, 40, "Save and finish", can ? "base.ui phase finish" : null);

            ui.Text(card, 20, 206, 300, 20, "Autosave", 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(card, 20, 225, 360, 18, "Every 2 minutes and when you leave, the phase goes on", 12, ui.T.Muted);
            ui.Toggle(card, 400, 212, auto, "base.ui phase auto");
            ui.Panel(card, 20, 254, 424, 1, ui.T.Line);

            var all = new[]
            {
                new[] { "Scan island", "scan" }, new[] { "New base", "new" }, new[] { "Quick save", "quicksave" },
                new[] { "Register boxes", "register" }, new[] { "Refill boxes", "refill" }, new[] { "Backups", "backup" },
                new[] { "Load a base", "load" }, new[] { "Share base", "share" }, new[] { "Commands", "help" },
            };
            for (int i = 0; i < all.Length; i++) ui.Secondary(card, 20 + i % 3 * 144, 264 + i / 3 * 36, 136, 31, all[i][0], preview && all[i][1] != "help" ? null : "base.ui phase " + all[i][1]);
            ui.Text(card, 20, 376, 424, 54, "Scan: everything standing here joins this phase, also from teammates.\nTorn down again: not shown, except the way out to an external.\nPut back in the same place: shown as if it had always stood there.", 12, ui.T.Faint, TextAnchor.UpperLeft);

            string right = ui.Card(ui.Root, 508, 76, 464, 438);
            int count = b == null ? 0 : b.Phases.Count;
            ui.Text(right, 20, 13, 300, 28, "Saved phases", 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            if (count == 0) ui.Text(right, 60, 170, 344, 60, "Nothing saved yet.\nBuild, then save phase 0.", 14, ui.T.Muted, TextAnchor.MiddleCenter);
            if (preview) ui.Primary(right, 20, 386, 424, 38, "Back to my base", "base.ui phase back", UiKit.Success, "rotate-ccw", 14);
            else if (state.PhaseDelete == 4 && can)
            {
                ui.Text(right, 20, 386, 236, 38, "Everything built after phase " + state.Phase + " goes. /undo brings it back.", 12, ui.T.Text);
                ui.Primary(right, 262, 388, 96, 34, "Go back", "base.ui phase resetyes " + state.Phase, UiKit.Pvp, null, 13);
                ui.Secondary(right, 364, 388, 80, 34, "No", "base.ui phase resetno", null, 13);
            }
            else if (count > 0)
            {
                int last = can ? PhaseBefore(s) : -1;
                ui.Danger(right, 20, 386, 424, 38, last < 0 ? "Back to the last phase" : "Back to the end of phase " + last, last < 0 ? null : "base.ui phase resetask", "rotate-ccw", 13);
            }
            if (count == 0) return;
            string list = ui.Scroll(524, 122, 440, 332, count * 52 - 6);
            for (int k = 0; k < count; k++)
            {
                var p = b.Phases[k];
                bool shown = preview && job.PhaseIndex == k;
                string row = ui.Panel(list, 0, k * 52, 424, 46, shown ? UiKit.Alpha(ui.T.Accent, 0.55f) : ui.T.Fill, 12);
                ui.Text(row, 14, 5, 230, 20, PhaseText(b, k), 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(row, 14, 24, 230, 16, p.Blocks + " parts, " + p.Deployables + " items" + (p.Open ? "  ·  running, autosaved" : ""), 11, shown ? ui.T.Text : ui.T.Muted);
                if (state.PhaseDelete == 2 && state.Phase == k)
                {
                    ui.Primary(row, 250, 8, 88, 30, "Delete", "base.ui phase delyes", UiKit.Pvp, null, 12);
                    ui.Secondary(row, 346, 8, 68, 30, "No", "base.ui phase delno", null, 12);
                    continue;
                }
                ui.Secondary(row, 274, 8, 100, 30, "Preview", "base.ui phase preview " + k, "scan-eye", 12);
                ui.Danger(row, 382, 8, 32, 30, null, preview ? null : "base.ui phase delask " + k, "trash-2", 12);
            }
        }

        private void PhaseAction(BasePlayer player, string action, ConsoleSystem.Arg arg)
        {
            var ui = UiOf(player);
            var s = SessionOf(player);
            var b = s?.Base;
            string text = Typed(arg, 2);
            int k = arg.GetInt(2, -1);
            if (action != "delyes") ui.PhaseDelete = 0;
            switch (action)
            {
                // no redraw: the click that ended the typing may be on a button
                case "name": if (b != null && CleanName(text) != "") Rename(player, b, text); return;
                case "label": if (s != null) s.Label = text; return;
                case "record":
                    if (s == null) NewDraft(player);
                    else if (s.Tracking) StopTracking(player);
                    else StartTracking(player, BasesOf(player).Contains(b) ? b.Name : null);
                    break;
                case "save":
                case "finish":
                    if (s == null) break;
                    if (SavePhase(player, s, null, action == "finish") == Saved.Asked) { CloseMain(player); return; }
                    break;
                case "auto": ToggleAutosave(player); break;
                case "scan": ScanIsland(player); break;
                case "load": OpenMain(player, b?.Name); return;
                case "share": if (b != null) Share(player, b.Name); break;
                case "new": NewDraft(player); break;
                case "quicksave": QuickSaveCommand(player, null); break;
                case "backup": CloseMain(player); BackupIsland(player, "by hand"); BackupCommand(player, null); return;
                case "register": RegisterCommand(player); break;
                case "refill": RefillOwn(player); break;
                case "help": CloseMain(player); Usage(player); return;
                case "area": CloseMain(player); StartArea(player, "new"); return;
                case "preview": if (b != null && k >= 0 && k < b.Phases.Count) Load(player, b.Name, k.ToString(), null); return;
                case "back": CloseMain(player); BuildAction(player, "restore"); return;
                case "delask": ui.PhaseDelete = 2; ui.Phase = k; break;
                case "resetask": if (s != null && b != null) { ui.PhaseDelete = 4; ui.Phase = PhaseBefore(s); } break;
                case "resetyes": if (BackToPhase(player, s, k)) return; break;
                case "delyes":
                    if (ui.PhaseDelete == 2 && b != null) DeletePhase(player, b, ui.Phase);
                    ui.PhaseDelete = 0;
                    ui.Phase = -1;
                    break;
            }
            DrawPhasesPage(player);
        }

        // ---------- build island HUD: one live model per occupied plot ----------

        private const string BuildHudUi = "BaseManager.BuildCosts", BuildSettingsPage = "base.settings";
        private static readonly string[] HudMaterials = { "wood", "stones", "metal.fragments", "metal.refined" };
        private static readonly string[] HudLabels = { "Wood", "Stone", "Metal", "HQM" };

        private class PlotHud
        {
            public readonly HashSet<BaseEntity> Entities = new HashSet<BaseEntity>();
            public HashSet<BaseEntity> Outside;       // parts beyond the edge that belong to the island, looked for with every rescan
            public readonly List<BasePlayer> Viewers = new List<BasePlayer>();
            public Tally Costs;
            public int Cupboards, Signature, Revision, PendingRevision;
            public float RecheckUpkeep;
            public string Raid;
            public System.Threading.Tasks.Task<BaseRaid.Result> Pending;
        }

        private readonly Dictionary<Vector4, PlotHud> _plotHuds = new Dictionary<Vector4, PlotHud>();
        private readonly Dictionary<ulong, string> _hudShown = new Dictionary<ulong, string>();
        private readonly List<BaseEntity> _hudSpawns = new List<BaseEntity>();
        private float _hudRescan;

        // Also catches copies, pastes and automatic deployables. Wait for OwnerID and parenting to settle.
        private void OnEntitySpawned(BaseNetworkable entity)
        {
            if (_plotHuds.Count == 0) return;
            var e = entity as BaseEntity;
            if (e != null && (e is BuildingBlock || e is BaseLock || e is GrowableEntity || _deployItem.ContainsKey(e.prefabID)))
                _hudSpawns.Add(e);
        }

        private void HideBuildHud(BasePlayer player)
        {
            if (_hudShown.Remove(player.userID)) UiKit.Hide(player, BuildHudUi);
        }

        private static bool HasBuildRows(UiKit.Prefs p) =>
            !p.NoBuildCost || !p.NoBuildUpkeep || !p.NoBuildRaid || !p.NoBuildCounts;

        private void IndexHudEntity(BaseEntity e)
        {
            if (e == null || e.IsDestroyed || e.OwnerID == 0 || !Savable(e)) return;
            Vector3 at = e.transform.position;
            foreach (var pair in _plotHuds)
                if (OnPlot(at, pair.Key, pair.Key.w)) pair.Value.Entities.Add(e);
        }

        private void BuildHudTick()
        {
            foreach (var model in _plotHuds.Values) model.Viewers.Clear();
            float now = Time.realtimeSinceStartup;
            bool rescan = now >= _hudRescan;
            foreach (var player in BasePlayer.activePlayerList)
            {
                if (player == null) continue;
                PreviewState preview;
                object plot = Lobby?.Call("BuildPlot", player);
                if (!(plot is Vector4) || player.IsSleeping() || player.IsDead() ||
                    JobOf(player)?.Closed == false || (_previews.TryGetValue(player.userID, out preview) && (preview.HudText != null || preview.MenuOpen || preview.Locked != null)) ||
                    SessionOf(player)?.Selecting == true)
                {
                    HideBuildHud(player);
                    continue;
                }
                var prefs = UiKit.PrefsOf(player);
                if (prefs.NoBuildHud || prefs.CostPanel || prefs.NoOverlay || !HasBuildRows(prefs)) { HideBuildHud(player); continue; }
                var key = (Vector4)plot;
                PlotHud model;
                if (!_plotHuds.TryGetValue(key, out model))
                {
                    _plotHuds[key] = model = new PlotHud();
                    rescan = true;
                }
                model.Viewers.Add(player);
                if (UiKit.PageOf(player) != null) HideBuildHud(player);
            }
            foreach (var key in _plotHuds.Keys.ToList())
                if (_plotHuds[key].Viewers.Count == 0) _plotHuds.Remove(key);
            if (_plotHuds.Count == 0) { _hudSpawns.Clear(); return; }

            // One shared reconciliation for missed hooks and admin moves, never a world scan per viewer.
            if (rescan)
            {
                _hudRescan = now + 15f;
                foreach (var pair in _plotHuds)
                {
                    pair.Value.Entities.Clear();
                    pair.Value.Outside = Lobby?.Call("OutsideParts", pair.Key) as HashSet<BaseEntity>;
                    if (pair.Value.Outside != null) pair.Value.Entities.UnionWith(pair.Value.Outside);
                }
                foreach (var n in BaseNetworkable.serverEntities) IndexHudEntity(n as BaseEntity);
            }
            else foreach (var e in _hudSpawns) IndexHudEntity(e);
            _hudSpawns.Clear();
            foreach (var pair in _plotHuds)
            {
                var model = pair.Value;
                RefreshPlotHud(pair.Key, model, rescan);
                foreach (var player in model.Viewers)
                {
                    if (UiKit.PageOf(player) != null) continue;
                    var p = UiKit.PrefsOf(player);
                    string signature = HudSignature(model, p), last;
                    if (_hudShown.TryGetValue(player.userID, out last) && signature == last) continue;
                    DrawBuildHud(player, p, model);
                    _hudShown[player.userID] = signature;
                }
            }
        }

        private void RefreshPlotHud(Vector4 plot, PlotHud model, bool rescan)
        {
            model.Entities.RemoveWhere(e => e == null || e.IsDestroyed || e.net == null || e.OwnerID == 0 ||
                !OnPlot(e.transform.position, plot, plot.w) && (model.Outside == null || !model.Outside.Contains(e)));
            int hash = 17;
            unchecked
            {
                foreach (var e in model.Entities)
                {
                    var block = e as BuildingBlock;
                    hash = hash * 31 + e.net.ID.Value.GetHashCode();
                    hash = hash * 31 + e.transform.position.GetHashCode();
                    hash = hash * 31 + e.transform.rotation.GetHashCode();
                    if (block != null) hash = hash * 31 + (int)block.grade;
                }
            }
            if (model.Costs == null || hash != model.Signature)
            {
                model.Signature = hash;
                model.Revision++;
                model.Raid = null;
                // Rust's cupboard cache can trail a grade change or demolition.
                model.RecheckUpkeep = Time.realtimeSinceStartup + 3f;
                rescan = true;
            }
            if (model.RecheckUpkeep > 0 && Time.realtimeSinceStartup >= model.RecheckUpkeep)
            {
                model.RecheckUpkeep = 0;
                rescan = true;
            }
            if (rescan)
            {
                model.Costs = Count(model.Entities);
                model.Cupboards = model.Entities.Count(e => e is BuildingPrivlidge);
            }

            // Only detached numbers and strings reach the worker. Discard outdated results after edits.
            if (model.Pending != null && model.Pending.IsCompleted)
            {
                var task = model.Pending;
                model.Pending = null;
                if (task.IsFaulted) PrintWarning("Build HUD raid estimate: " + task.Exception.GetBaseException().Message);
                if (model.PendingRevision == model.Revision)
                    model.Raid = task.IsFaulted || task.IsCanceled ? "Unavailable" : HudRaidText(task.Result);
            }
            if (model.Cupboards == 0) { model.Raid = "No TC"; return; }
            if (model.Raid != null || model.Pending != null || !model.Viewers.Any(v => !UiKit.PrefsOf(v).NoBuildRaid)) return;
            var parts = new List<BaseRaid.Part>();
            foreach (var e in model.Entities)
            {
                var block = e as BuildingBlock;
                var rot = e.transform.rotation;
                var soft = rot * Vector3.left;
                parts.Add(RaidPart(e is BuildingPrivlidge ? "cupboard.tool" : e.ShortPrefabName,
                    block == null ? -1 : (int)block.grade, e.transform.position - (Vector3)plot, rot, soft.x, soft.z));
            }
            model.PendingRevision = model.Revision;
            model.Pending = System.Threading.Tasks.Task.Run(() => BaseRaid.Solve(parts, BaseRaid.Tool.Rocket));
        }

        private static string HudRaidText(BaseRaid.Result result)
        {
            if (!result.Ok) return result.Error == "No TC" ? "TC off foundation" : "No route";
            int rockets;
            if (!result.Total.TryGetValue("rocket", out rockets) || rockets == 0) return "Open route";
            return rockets + (rockets == 1 ? " rocket" : " rockets") + "  ·  " + HudNumber(result.Sulfur) + " sulfur";
        }

        private static string HudNumber(int value) => value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

        private static int HudAmount(Dictionary<string, float> values, string key)
        {
            float amount;
            return values.TryGetValue(key, out amount) ? Mathf.CeilToInt(amount - 0.01f) : 0;
        }

        private static string HudSignature(PlotHud model, UiKit.Prefs p)
        {
            var s = new StringBuilder();
            if (!p.NoBuildUpkeep) s.Append(model.Cupboards > 0 ? "+" : "-");
            if (!p.NoBuildCounts) s.Append("n").Append(model.Costs.Parts).Append('/').Append(model.Cupboards);
            foreach (string key in HudMaterials)
            {
                if (!p.NoBuildCost) s.Append("b").Append(HudAmount(model.Costs.Build, key));
                if (!p.NoBuildUpkeep) s.Append("u").Append(HudAmount(model.Costs.Upkeep, key));
            }
            if (!p.NoBuildRaid) s.Append("r").Append(model.Raid);
            return s.ToString();
        }

        private static void DrawBuildHud(BasePlayer player, UiKit.Prefs p, PlotHud model)
        {
            bool materials = !p.NoBuildCost || !p.NoBuildUpkeep;
            const int width = 254;
            int height = 16 + (p.NoBuildCounts ? 0 : 26) + (materials ? 114 : 0) + (p.NoBuildRaid ? 0 : 30);
            UiKit.Panel(player, BuildHudUi, "Hud", 1f, 1f, -8, -8, width, height, false, ui =>
            {
                string root = ui.Root;
                int y = 8;
                if (!p.NoBuildCounts)
                {
                    ui.Icon(root, "hammer", 14, y + 3, 16, ui.T.Text);
                    ui.Text(root, 36, y, 92, 22, "Build", 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(root, 104, y, 136, 22, HudNumber(model.Costs.Parts) + " parts  ·  " + model.Cupboards +
                        (model.Cupboards == 1 ? " TC" : " TCs"), 12, ui.T.Muted, TextAnchor.MiddleRight);
                    y += 26;
                }
                if (materials)
                {
                    int costX = p.NoBuildUpkeep ? 164 : 86;
                    ui.Text(root, 14, y, 78, 20, "Resource", 11, ui.T.Muted);
                    if (!p.NoBuildCost) ui.Text(root, costX, y, 76, 20, "Build cost", 11, ui.T.Muted, TextAnchor.MiddleRight);
                    if (!p.NoBuildUpkeep) ui.Text(root, 164, y, 76, 20, "Upkeep / 24h", 11, ui.T.Muted, TextAnchor.MiddleRight);
                    y += 22;
                    for (int i = 0; i < HudMaterials.Length; i++, y += 23)
                    {
                        string key = HudMaterials[i];
                        ui.Item(root, key, 13, y + 2, 19);
                        ui.Text(root, 37, y, 49, 23, HudLabels[i], 12, ui.T.Text);
                        if (!p.NoBuildCost) ui.Text(root, costX, y, 76, 23, HudNumber(HudAmount(model.Costs.Build, key)),
                            13, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
                        if (!p.NoBuildUpkeep) ui.Text(root, 164, y, 76, 23, model.Cupboards == 0 ? "—" :
                            HudNumber(HudAmount(model.Costs.Upkeep, key)), 13, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
                    }
                }
                if (!p.NoBuildRaid)
                {
                    if (y > 8) ui.Panel(root, 14, y + 3, width - 28, 1, ui.T.Line);
                    ui.Icon(root, "shield", 14, y + 10, 15, UiKit.Warn);
                    ui.Text(root, 35, y + 6, 60, 23, "Raid to TC", 11, ui.T.Muted);
                    ui.Text(root, 95, y + 6, 145, 23, model.Raid ?? "Calculating…", 12, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
                }
            });
        }

        private void OpenBuildSettings(BasePlayer player)
        {
            HideBuildHud(player);
            var p = UiKit.PrefsOf(player);
            UiKit.ShowBuild(player, BuildSettingsPage, !CanUse(player), false, ui =>
            {
                ui.Header("Build settings", "Saved for you on this server.", UiKit.Navigation.Length > 0 ? "lobby.ui tab build" : null);
                var rows = new[]
                {
                    new { Key = "visible", Icon = "gauge", Title = "Build HUD", Note = "Show your island totals in the top right while building.", On = !p.NoBuildHud },
                    new { Key = "counts", Icon = "layers", Title = "Parts and tool cupboards", Note = "Count building blocks and TCs across the island.", On = !p.NoBuildCounts },
                    new { Key = "cost", Icon = "hammer", Title = "Build cost", Note = "Materials for building blocks, including twig. See Checklist for deployables.", On = !p.NoBuildCost },
                    new { Key = "upkeep", Icon = "box", Title = "Upkeep per day", Note = "Add up 24 hours of upkeep across all tool cupboards.", On = !p.NoBuildUpkeep },
                    new { Key = "raid", Icon = "shield", Title = "Raid to TC", Note = "Estimate rockets and sulfur for the cheapest route to any TC, including externals.", On = !p.NoBuildRaid },
                    new { Key = "panel", Icon = "gauge", Title = "Cost panel with raid counter instead of this HUD", Note = "Costs, upkeep and what the raid on your island has used so far.", On = p.CostPanel },
                    new { Key = "overlay", Icon = "x", Title = "No overlays at all", Note = "Hides this HUD, the cost panel and the HUD of the lobby.", On = p.NoOverlay }
                };
                const int high = 58;
                string card = ui.Card(ui.Root, 28, 76, 944, rows.Length * high);
                for (int i = 0; i < rows.Length; i++)
                {
                    var r = rows[i];
                    int y = i * high;
                    if (i > 0) ui.Panel(card, 76, y, 844, 1, ui.T.Line);
                    string tile = ui.Panel(card, 24, y + 11, 36, 36, ui.T.Fill, 10);
                    ui.Icon(tile, r.Icon, 9, 9, 18, ui.T.Text);
                    ui.Text(card, 76, y + 7, 770, 24, r.Title, 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(card, 76, y + 29, 770, 22, r.Note, 13, ui.T.Muted);
                    ui.Toggle(card, 876, y + 16, r.On, "base.ui hud " + r.Key);
                }
                if (!p.NoBuildHud && !HasBuildRows(p))
                    ui.Text(ui.Root, 36, 490, 650, 28, "Select a row above to show the HUD.", 13, UiKit.Warn);
                ui.Secondary(ui.Root, 806, 18, 166, 36, "Restore defaults", "base.ui hud reset", "rotate-ccw");
            });
        }

        private void ChangeBuildSetting(BasePlayer player, string key)
        {
            if (UiKit.PageOf(player) != BuildSettingsPage) return;
            var p = UiKit.PrefsOf(player);
            switch (key)
            {
                case "visible": p.NoBuildHud = !p.NoBuildHud; break;
                case "counts": p.NoBuildCounts = !p.NoBuildCounts; break;
                case "cost": p.NoBuildCost = !p.NoBuildCost; break;
                case "upkeep": p.NoBuildUpkeep = !p.NoBuildUpkeep; break;
                case "raid": p.NoBuildRaid = !p.NoBuildRaid; break;
                case "panel": p.CostPanel = !p.CostPanel; break;
                case "overlay": p.NoOverlay = !p.NoOverlay; break;
                case "reset": p.CostPanel = p.NoOverlay = p.NoBuildHud = p.NoBuildCounts = p.NoBuildCost = p.NoBuildUpkeep = p.NoBuildRaid = false; break;
                default: return;
            }
            UiKit.SavePrefs();
            PlotTools?.Call("RefreshPanel", player);
            Lobby?.Call("RefreshHud", player);
            OpenBuildSettings(player);
        }

        // ---------- checklist: what stands here, what it costs, what is missing ----------

        private class Tally
        {
            public int Parts;
            public Dictionary<string, float> Build = new Dictionary<string, float>(), Deploy = new Dictionary<string, float>(), Upkeep = new Dictionary<string, float>();
            public Dictionary<string, int> Count = new Dictionary<string, int>();     // item -> how many; skins count as the normal item
        }

        // always listed, a missing one with a red 0; everything else only when it is there
        private static readonly string[][] Important =
        {
            new[] { "cupboard.tool", "Tool cupboard" }, new[] { "autoturret", "Auto turret" }, new[] { "samsite", "SAM site" },
            new[] { "workbench2", "Workbench 2" }, new[] { "workbench3", "Workbench 3" }, new[] { "guntrap", "Shotgun trap" },
            new[] { "box.wooden.large", "Large box" }, new[] { "locker", "Locker" }, new[] { "flameturret", "Flame turret" },
            new[] { "bed", "Bed" }, new[] { "sleepingbag", "Sleeping bag" }, new[] { "vending.machine", "Vending machine" },
            new[] { "furnace", "Furnace" }, new[] { "electric.furnace", "Electric furnace" }, new[] { "furnace.large", "Large furnace" },
            new[] { "small.oil.refinery", "Oil refinery" }, new[] { "box.repair.bench", "Repair bench" }, new[] { "research.table", "Research table" },
            new[] { "mixingtable", "Mixing table" }, new[] { "electric.battery.rechargable.large", "Large battery" }, new[] { "generator.wind.scrap", "Wind turbine" },
            new[] { "wall.frame.garagedoor", "Garage door" }, new[] { "door.hinged.toptier", "Armored door" }, new[] { "lock.code", "Code lock" },
        };

        private Tally Count(IEnumerable<BaseEntity> parts)
        {
            var t = new Tally();
            foreach (var e in parts)
            {
                var block = e as BuildingBlock;
                if (block != null)
                {
                    t.Parts++;
                    if (block.blockDefinition != null) AddBlock(t.Build, block.blockDefinition, (int)block.grade, block.skinID);
                    continue;
                }
                if (e is BuildingPrivlidge) foreach (var a in UpkeepOfTc((BuildingPrivlidge)e)) if (a != null && a.itemDef != null) AddTo(t.Upkeep, a.itemDef.shortname, a.amount);
                ItemDefinition def;
                if (!_deployItem.TryGetValue(e.prefabID, out def)) continue;
                AddRecipe(t.Deploy, def, 1f);
                string key = (def.isRedirectOf ?? def).shortname;
                int had;
                t.Count.TryGetValue(key, out had);
                t.Count[key] = had + 1;
            }
            return t;
        }

        private const float ChecklistRadius = 60f;    // metres, away from the build islands

        // on a build island everything on it, elsewhere what the team owns around the player
        private void OpenChecklist(BasePlayer player)
        {
            var plot = Lobby?.Call("BuildPlot", player);
            bool island = plot is Vector4;
            var team = TeamOf(player.userID);
            var here = player.transform.position;
            var parts = island ? IslandParts((Vector4)plot, e => e.OwnerID != 0 && Savable(e))
                : BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => e.OwnerID != 0 && team.Contains(e.OwnerID) && Vector3.Distance(e.transform.position, here) <= ChecklistRadius && Savable(e)).ToList();
            var tally = Count(parts);
            UiKit.ShowBuild(player, "checklist", !CanUse(player), false, ui => DrawChecklist(ui, tally, island ? "Everything on this build island" : "Everything of your team within " + ChecklistRadius + " m"));
        }

        private static void DrawChecklist(UiKit.Ui ui, Tally t, string where)
        {
            ui.Header("Checklist", where, UiKit.Navigation.Length > 0 ? "lobby.ui tab build" : null);
            string card = ui.Card(ui.Root, 28, 76, 336, 438);
            float y = 12f;
            Costs(ui, card, ref y, "Build cost", t.Parts + " parts", t.Build, 6);
            Costs(ui, card, ref y, "Upkeep per day", null, t.Upkeep, 6);
            Costs(ui, card, ref y, "Deployables", "metal, components, rest", t.Deploy, 21);

            string right = ui.Card(ui.Root, 380, 76, 592, 438);
            ui.Text(right, 20, 13, 200, 28, "Deployables", 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            int missing = Important.Count(i => !t.Count.ContainsKey(i[0]));
            ui.Text(right, 272, 13, 300, 28, t.Count.Values.Sum() + " placed  ·  " + (missing == 0 ? "nothing missing" : missing + " important ones missing"), 12, ui.T.Muted, TextAnchor.MiddleRight);
            var known = new HashSet<string>(Important.Select(i => i[0]));
            var rows = Important.ToList();
            rows.AddRange(t.Count.Where(c => !known.Contains(c.Key)).OrderByDescending(c => c.Value).Select(c => new[] { c.Key, ItemManager.FindItemDefinition(c.Key)?.displayName.english ?? c.Key }));
            const float w = 181f, h = 40f;
            string list = ui.Scroll(396, 122, 568, 380, (rows.Count + 2) / 3 * h - 5f);
            for (int i = 0; i < rows.Count; i++)
            {
                int count;
                t.Count.TryGetValue(rows[i][0], out count);
                string row = ui.Panel(list, i % 3 * (w + 5f), i / 3 * h, w, h - 5f, ui.T.Fill, 10), name = rows[i][1];
                if (UiKit.Ui.Width(name, 12) > 100f)
                {
                    while (UiKit.Ui.Width(name, 12) > 84f) name = name.Substring(0, name.Length - 1);
                    name = name.TrimEnd() + "…";
                }
                ui.Item(row, rows[i][0], 6, 5, 25);
                ui.Text(row, 36, 0, 108, h - 5f, name, 12, count > 0 ? ui.T.Text : ui.T.Muted);
                ui.Text(row, 137, 0, 34, h - 5f, count.ToString(), 15, count > 0 ? ui.T.Text : UiKit.Pvp, TextAnchor.MiddleRight, UiKit.Strong);
            }
        }

        // a title and one icon with its amount per material, three in a row
        private static void Costs(UiKit.Ui ui, string card, ref float y, string title, string note, Dictionary<string, float> cost, int max)
        {
            ui.Text(card, 18, y, 180, 22, title, 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            if (note != null) ui.Text(card, 158, y, 160, 22, note, 11, ui.T.Muted, TextAnchor.MiddleRight);
            y += 25f;
            Func<string, int> rank = key => key.StartsWith("metal.") ? 0 : ItemManager.FindItemDefinition(key)?.category == ItemCategory.Component ? 1 : 2;
            var list = cost.Where(c => c.Value > 0.01f).OrderBy(c => max > 6 ? rank(c.Key) : 0).ThenByDescending(c => c.Value).ToList();
            if (list.Count == 0) ui.Text(card, 18, y, 300, 24, "None", 13, ui.T.Muted);
            for (int i = 0; i < Mathf.Min(list.Count, max); i++)
            {
                float x = 18f + i % 3 * 102f, at = y + i / 3 * 30f;
                if (i == max - 1 && list.Count > max) { ui.Text(card, x, at, 98, 26, "+" + (list.Count - i) + " more", 12, ui.T.Muted); break; }
                ui.Item(card, list[i].Key, x, at + 1, 24);
                ui.Text(card, x + 29, at, 72, 26, Mathf.CeilToInt(list[i].Value - 0.01f).ToString("N0", System.Globalization.CultureInfo.InvariantCulture), 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            }
            y += Mathf.Max(1, (Mathf.Min(list.Count, max) + 2) / 3) * 30f + 10f;
        }

        // ---------- main menu: /base ----------

        private const string BasesPage = "bases";

        private class UiState
        {
            public string Base;
            public int Phase = -1;                    // index; -1 = last
            public bool ToolChosen;
            public BaseRaid.Tool Tool;
            public BaseRaid.Result Raid;
            public string RaidPhases;                 // sulfur of every phase with the same tool
            public bool ConfirmDelete;
            public int PhaseDelete;                   // 0 off, 1 choosing the phase, 2 asking yes/no, 3 discard?, 4 back to phase?
            public bool Window;                       // the save window or the base browser is open instead
            public bool More;                         // the details of the chosen base instead of the pictures of all
            public bool Versions;                     // in the details: the versions of the base instead of the raid costs
            public string VersionDelete;              // the version that is asked about
            public string Filter = "all", Search = "";
            public int Sort;                          // index into Sorts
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
            if (FindBase(player, ui.Base) == null)
            {
                var heads = HeadsOf(BasesOf(player));
                ui.Base = heads.OrderByDescending(p => SavedAt(p.Key), StringComparer.Ordinal).Select(p => p.Value.Name).FirstOrDefault();
            }
            DrawMain(player);
        }

        private int PhaseIndexOf(UiState ui, BaseSave b) => b.Phases.Count == 0 ? -1 : ui.Phase < 0 || ui.Phase >= b.Phases.Count ? b.Phases.Count - 1 : ui.Phase;

        // default raid tool: satchels for the first phase, rockets later
        private static BaseRaid.Tool ToolFor(UiState ui, int phase) => ui.ToolChosen ? ui.Tool : phase == 0 ? BaseRaid.Tool.Satchel : BaseRaid.Tool.Rocket;

        // colours as in BaseRaid's plan picture (wall lines per grade, raid path, TC, doors and windows)
        private const string PlanLegend = "<color=#AA8C5A>Twig</color> <color=#966937>Wood</color> <color=#6E6E6E>Stone</color> <color=#37373C>Metal</color> <color=#374B78>HQM</color>  " +
            "<color=#E10000><b>red 1,2,3 = raid path</b></color>  <color=#00A050><b>● TC</b></color>  <color=#FF8C00>orange = doors/windows</color>";

        private static readonly string[] ToolNames = { "Rockets", "C4", "Satchel", "Explo ammo", "Cheapest" };

        private void DrawMain(BasePlayer player)
        {
            _drafts.Remove(player.userID);
            UiOf(player).Window = false;
            ShowBases(player, BasesOf(player), UiOf(player), !CanUse(player));
        }

        private void ShowBases(BasePlayer player, List<BaseSave> list, UiState state, bool alone)
        {
            bool details = state.More && list.Any(b => b.Name == state.Base);
            UiKit.ShowBuild(player, BasesPage, alone, !details, ui => { if (details) DrawDetails(ui, player, list, state); else DrawBuilds(ui, player, list, state, alone); });
        }

        private static void CloseMain(BasePlayer player)
        {
            string page = UiKit.PageOf(player);
            if (page == BasesPage || page == PhasesPage || page == BuildSettingsPage || page == ModulesPage || page == "checklist") UiKit.Close(player);
        }

        private void DrawDetails(UiKit.Ui ui, BasePlayer player, List<BaseSave> list, UiState state)
        {
            var sel = list.First(b => b.Name == state.Base);
            var heads = HeadsOf(list);
            var family = FamilyOf(heads, sel);
            bool versions = state.Versions && family.Count > 1;
            if (family.Count > 1) ui.Secondary(ui.Root, 406, 18, 134, 36, versions ? "Raid costs" : family.Count + " versions", "base.ui main versions", versions ? "flag" : "folder-open", 13);
            ui.Header(sel.Name, "Photo, phases, costs and raid calculator");
            ui.Secondary(ui.Root, 690, 18, 134, 36, "All builds", "base.ui main more", "chevron-left");
            ui.Secondary(ui.Root, 548, 18, 134, 36, sel.Public ? "Published" : "Edit, publish", "base.ui save edit", "users", 13);
            int k = sel.Phases.Count - 1;             // the base as it is now: its last saved phase
            if (k >= 0) ui.Primary(ui.Root, 832, 18, 140, 36, "Place base", "base.ui main place", ui.T.Accent, "download", 13);

            if (versions)
            {
                DrawVersions(ui, family, sel, state);
                DrawBaseCard(ui, ui.Card(ui.Root, 606, 76, 366, 438), player, sel, state, k);
                return;
            }

            // left: the bases
            list = list.Where(b => heads[b] == b).ToList();
            // no card behind it: the scroll list lies beside the page and a redraw would cover it
            string bases = ui.Scroll(28, 76, 200, 438, list.Count * 48 - 6);
            for (int i = 0; i < list.Count; i++)
            {
                var b = list[i];
                bool on = b == family[0];
                string row = on ? ui.Panel(bases, 0, i * 48, 190, 42, ui.T.Accent, 12) : ui.Tap(bases, 0, i * 48, 190, 42, "base.ui main select " + b.Name, ui.T.Card, ui.T.FillHover, ui.T.FillPressed, 12);
                ui.Text(row, 12, 4, 170, 19, b.Name, 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                string about = (b.Before != null ? "Being edited" : b.Quick ? "Quick save" : b.Finished ? "Finished" : "In progress") + (b.Phases.Count > 0 ? ", " + b.Phases[b.Phases.Count - 1].Blocks + " parts" : "");
                ui.Text(row, 12, 21, 170, 16, about, 11, on ? ui.T.Text : ui.T.Muted);
            }

            DrawBaseCard(ui, ui.Card(ui.Root, 236, 76, 366, 438), player, sel, state, k);
            DrawRaidCard(ui, ui.Card(ui.Root, 614, 76, 358, 438), player, sel, state, k);
        }

        // the saves of one building, the main one first
        private static void DrawVersions(UiKit.Ui ui, List<BaseSave> family, BaseSave sel, UiState state)
        {
            string list = ui.Scroll(28, 76, 560, 438, family.Count * 72 - 6);
            bool named = !IsAutoName(family[0].Name);
            for (int i = 0; i < family.Count; i++)
            {
                var b = family[i];
                string row = b == sel ? ui.Panel(list, 0, i * 72, 550, 66, ui.T.CardHover, 12) : ui.Tap(list, 0, i * 72, 550, 66, "base.ui main select " + b.Name, ui.T.Card, ui.T.CardHover, ui.T.CardPressed, 12);
                ui.Text(row, 12, 5, 316, 20, b.Name, 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(row, 12, 25, 316, 17, i == 0 ? "The main one" : VersionKind(b), 12, i == 0 ? ui.T.Accent : ui.T.Text);
                ui.Text(row, 12, 43, 316, 16, DateText(b) + "  ·  " + PartsOf(b).ToString("N0") + " parts", 11, ui.T.Muted);
                if (state.VersionDelete == b.Name)
                {
                    ui.Text(row, 332, 18, 84, 30, "Delete it?", 12, ui.T.Text);
                    ui.Primary(row, 416, 18, 62, 30, "Delete", "base.ui main vdelyes " + b.Name, UiKit.Pvp, null, 12);
                    ui.Secondary(row, 484, 18, 54, 30, "Keep", "base.ui main vdelno", null, 12);
                    continue;
                }
                ui.Primary(row, 336, 18, 62, 30, "Load", "base.ui main vload " + b.Name, ui.T.Accent, null, 12);
                if (i > 0 && named) ui.Secondary(row, 404, 18, 92, 30, "Make main", "base.ui main vmain " + b.Name, null, 12);
                ui.Danger(row, 502, 18, 36, 30, null, "base.ui main vdel " + b.Name, "trash-2", 12);
            }
        }

        // ---------- the page: a picture of every base, the chosen one with its costs on the right ----------

        private static readonly string[] Sorts = { "NEWEST", "BIGGEST", "NAME" };
        private static readonly string[][] Filters = { new[] { "all", "MY BUILDS" }, new[] { "done", "FINISHED" }, new[] { "open", "IN PROGRESS" }, new[] { "quick", "QUICK SAVES" } };
        private const float ViewShare = 1.25f;        // width to height of the pictures

        private static string SavedAt(BaseSave b) => b.Phases.Count > 0 ? b.Phases[b.Phases.Count - 1].Saved ?? "" : "";
        private static int PartsOf(BaseSave b) => b.Phases.Count > 0 ? b.Phases[b.Phases.Count - 1].Blocks + b.Phases[b.Phases.Count - 1].Deployables : 0;

        private static string DateText(BaseSave b)
        {
            DateTime at;
            return DateTime.TryParse(SavedAt(b), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out at) ? at.ToString("MMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture) : "Not saved yet";
        }

        private static string Short(int n)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return n >= 1000000 ? (n / 1000000f).ToString("0.#", inv) + "M" : n >= 100000 ? (n / 1000f).ToString("0", inv) + "k" : n >= 1000 ? (n / 1000f).ToString("0.#", inv) + "k" : n.ToString(inv);
        }

        private void DrawBuilds(UiKit.Ui ui, BasePlayer player, List<BaseSave> all, UiState state, bool alone)
        {
            string bar = ui.Panel(ui.Root, 0, 0, UiKit.BoardW, 40, ui.T.Window);
            ui.Outline(bar, 0, 0, UiKit.BoardW, 40, ui.T.Edge, 0);
            float at = 7f;
            foreach (var filter in Filters)
            {
                bool on = state.Filter == filter[0];
                float w = UiKit.Ui.Width(filter[1], 13) * 0.86f + 22f;
                string t = on ? ui.Panel(bar, at, 6, w, 28, UiKit.White) : ui.Tap(bar, at, 6, w, 28, "base.ui main filter " + filter[0], ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 0);
                ui.Text(t, 0, 0, w, 28, filter[1], 13, on ? UiKit.Hex("#111113") : ui.T.Muted, TextAnchor.MiddleCenter, UiKit.Strong);
                at += w + 4f;
            }
            ui.Icon(bar, "search", 386, 12, 16, ui.T.Muted);
            ui.Field(bar, 408, 6, 126, 28, state.Search, "base.ui main search", 24);
            ui.Secondary(bar, 540, 6, 100, 28, Sorts[state.Sort], "base.ui main sort", "chevron-down", 12);
            ui.Secondary(bar, 728, 6, 146, 28, "BASE BROWSER", "base.ui browse open", "users", 13);
            if (!alone) ui.Secondary(bar, 880, 6, 146, 28, "SAVE BUILD", "base.ui save open", "download", 13);
            if (!alone) ui.Secondary(bar, 1033, 6, 160, 28, "CREATE NEW BUILD", "base.ui act new", "plus", 13);

            // one entry for each building: it shows its main save and is found by the name of every version
            var heads = HeadsOf(all);
            Func<BaseSave, bool> fits = b => state.Filter == "all" || (state.Filter == "quick" ? b.Quick : state.Filter == "done" ? b.Finished && !b.Quick : !b.Finished && !b.Quick);
            var shown = heads.GroupBy(p => p.Value, p => p.Key).Where(g => g.Any(b => (b == g.Key || !b.Quick) && fits(b)) &&
                (state.Search == "" || g.Any(b => b.Name.IndexOf(state.Search, StringComparison.OrdinalIgnoreCase) >= 0))).ToList();
            var list = (state.Sort == 0 ? shown.OrderByDescending(g => g.Max(b => SavedAt(b)), StringComparer.Ordinal) : state.Sort == 1 ? shown.OrderByDescending(g => PartsOf(g.Key)) : shown.OrderBy(g => g.Key.Name, StringComparer.OrdinalIgnoreCase)).Select(g => g.Key).ToList();
            ui.Text(bar, 642, 6, 78, 28, list.Count == 1 ? "1 build" : list.Count + " builds", 13, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);

            if (list.Count == 0)
            {
                string empty = ui.Tile(ui.Root, 0, 48, UiKit.BoardW, UiKit.BoardPage - 48, "");
                ui.Icon(empty, "folder-open", 578, 150, 44, ui.T.Faint);
                ui.Text(empty, 0, 206, UiKit.BoardW, 32, all.Count == 0 ? "NO BUILD SAVED YET" : "NOTHING FOUND", 22, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
                if (all.Count == 0) ui.Text(empty, 300, 242, 600, 60, "Save build: everything on your island at once, with what is in the boxes.\nCreate new build: records a new one phase by phase while you build.\nBase browser: take a base that somebody else has published.", 14, ui.T.Muted, TextAnchor.UpperCenter);
                return;
            }

            var sel = all.FirstOrDefault(b => b.Name == state.Base);
            const float w4 = 212f, pic = w4 / ViewShare, h = pic + 48f;
            string grid = ui.Scroll(0, 48, 882, UiKit.BoardPage - 48, (list.Count + 3) / 4 * (h + 8f) - 8f);
            for (int i = 0; i < list.Count; i++)
            {
                var b = list[i];
                bool on = sel != null && heads[sel] == b;
                string card = ui.Tap(grid, i % 4 * (w4 + 8f), i / 4 * (h + 8f), w4, h, "base.ui main select " + b.Name, ui.T.Quiet, ui.T.CardHover, ui.T.CardPressed, 0);
                Picture(ui, card, player, b, w4);
                ui.Text(card, 10, pic + 5, 134, 20, b.Name, 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(card, 140, pic + 5, 62, 20, PartsOf(b).ToString("N0"), 14, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
                ui.Text(card, 10, pic + 24, 134, 16, b.Before != null ? "Being edited" : DateText(b), 11, b.Before != null ? ui.T.Accent : ui.T.Muted);
                ui.Text(card, 140, pic + 24, 62, 16, "entities", 11, ui.T.Muted, TextAnchor.MiddleRight);
                ui.Outline(card, 0, 0, w4, h, on ? ui.T.Accent : ui.T.Edge, 0, on ? 2 : 1);
            }
            if (sel != null) DrawBuild(ui, player, sel, state, FamilyOf(heads, sel));
        }

        private void DrawBuild(UiKit.Ui ui, BasePlayer player, BaseSave b, UiState state, List<BaseSave> family)
        {
            const float w = 310f, pic = w / ViewShare;
            int k = b.Phases.Count - 1;
            string card = ui.Panel(ui.Root, UiKit.BoardW - w, 48, w, UiKit.BoardPage - 48, ui.T.Window);
            Picture(ui, card, player, b, w, 28);
            ui.Text(ui.Panel(card, 0, 0, 212, 28, ui.T.Accent), 10, 0, 198, 28, b.Name, 15, UiKit.Hex("#160A02"), TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(card, 214, 0, 88, 28, PartsOf(b).ToString("N0") + " entities", 12, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
            float y = 28 + pic;
            ui.Danger(card, w - 38, y - 36, 28, 28, null, "base.ui main delete", "trash-2", 12);

            ui.Text(card, 12, y + 5, 200, 20, string.IsNullOrEmpty(b.Desc) ? (b.Quick ? "Quick save" : b.Finished ? "Finished" : "In progress") + ", " + b.Phases.Count + (b.Phases.Count == 1 ? " phase" : " phases") : b.Desc.Length > 34 ? b.Desc.Substring(0, 33) + "…" : b.Desc, 12, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(card, w - 102, y + 5, 90, 20, DateText(b), 11, ui.T.Muted, TextAnchor.MiddleRight);
            ui.Panel(card, 12, y + 28, w - 24, 1, ui.T.Line);
            if (k >= 0)
            {
                var p = b.Phases[k];
                var items = new List<string> { "wood", "stones", "metal.fragments", "metal.refined" };
                items.AddRange(p.Cost.Where(c => !items.Contains(c.Key)).OrderByDescending(c => c.Value).Take(1).Select(c => c.Key));
                ui.Text(card, 12, y + 54, 50, 18, "Build", 12, ui.T.Muted);
                ui.Text(card, 12, y + 72, 50, 18, "Upkeep", 12, ui.T.Muted);
                for (int i = 0; i < items.Count; i++)
                {
                    float x = 58 + i * 49f;
                    int cost, upkeep;
                    p.Cost.TryGetValue(items[i], out cost);
                    p.Upkeep.TryGetValue(items[i], out upkeep);
                    ui.Item(card, items[i], x + 23, y + 32, 22);
                    ui.Text(card, x, y + 54, 46, 18, Short(cost), 13, cost > 0 ? ui.T.Text : ui.T.Faint, TextAnchor.MiddleRight, UiKit.Strong);
                    ui.Text(card, x, y + 72, 46, 18, Short(upkeep), 13, upkeep > 0 ? ui.T.Text : ui.T.Faint, TextAnchor.MiddleRight, UiKit.Strong);
                }
            }
            else ui.Text(card, 12, y + 34, w - 24, 50, "Nothing saved yet. Build, then save the phase.", 13, ui.T.Muted);

            y += 97;
            ui.Outline(card, 0, 0, w, UiKit.BoardPage - 48, ui.T.Edge, 0);
            if (state.ConfirmDelete)
            {
                ui.Text(card, 12, y, w - 24, 38, "Delete \"" + b.Name + "\" for good?", 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Primary(card, 12, y + 44, 140, 32, "DELETE", "base.ui main deleteyes", UiKit.Pvp);
                ui.Secondary(card, 158, y + 44, 140, 32, "KEEP", "base.ui main deleteno");
                return;
            }
            ui.Primary(card, 12, y, w - 24, 38, "LOAD BUILD", k >= 0 ? "base.ui main load" : null, ui.T.Accent, null, 17);
            if (b.Before != null) ui.Secondary(card, 12, y + 44, 140, 30, "SAVE CHANGES", "base.ui main editsave");
            else ui.Secondary(card, 12, y + 44, 140, 30, "EDIT", k >= 0 ? "base.ui main edit" : null, "hammer");
            ui.Secondary(card, 158, y + 44, 140, 30, "DETAILS", "base.ui main more", "search");
            ui.Secondary(card, 12, y + 80, 76, 30, "PHOTO", k >= 0 ? "base.ui main photo" : null, null, 12);
            ui.Secondary(card, 94, y + 80, 76, 30, "SHARE", k >= 0 ? "base.ui main share" : null, null, 12);
            ui.Secondary(card, 176, y + 80, 122, 30, b.Public ? "PUBLISHED" : "PUBLISH", "base.ui save edit", "users", 12);
            if (family.Count > 1) ui.Secondary(card, 12, y + 116, w - 24, 26, b == family[0] ? family.Count + " VERSIONS" : "VERSION OF " + family[0].Name, "base.ui main versions", null, 12);
        }

        // his own photo of the base, else a picture made from its parts
        private void Picture(UiKit.Ui ui, string card, BasePlayer player, BaseSave b, float w, float y = 0f)
        {
            float h = w / ViewShare;
            string key = PhotoKey(player, b);
            uint crc = key != null ? ImageCrc("photo" + key, () => Convert.FromBase64String(_photos[key])) : 0;
            if (crc != 0) { ui.Panel(card, 0, y, w, h, ui.T.Quiet); ui.Photo(card, crc, 0, y + (h - w * 9f / 16f) / 2f, w, w * 9f / 16f, 0); return; }
            crc = ViewCrc(player, b);
            if (crc != 0) ui.Photo(card, crc, 0, y, w, h, 0);
            else ui.Icon(ui.Panel(card, 0, y, w, h, ui.T.Card), "box", w / 2f - 14, h / 2f - 14, 28, ui.T.Faint);
        }

        // ---------- pictures of bases, made one after the other beside the game loop ----------

        private class ViewJob { public string Key; public ulong Player; public BaseSave Base; public byte[] Png; public volatile bool Done; }
        private readonly List<ViewJob> _views = new List<ViewJob>();

        private static string ViewKey(BasePlayer player, BaseSave b) => player.userID + "|" + b.Name + "|view|" + b.Events.Count + "|" + SavedAt(b);

        private uint ViewCrc(BasePlayer player, BaseSave b)
        {
            if (b.Phases.Count == 0) return 0;
            string key = ViewKey(player, b);
            uint crc;
            if (_images.TryGetValue(key, out crc)) return crc;
            if (_views.Any(v => v.Key == key)) return 0;
            _views.Add(new ViewJob { Key = key, Player = player.userID, Base = b });
            if (_views.Count == 1) StartView();
            return 0;
        }

        private void StartView()
        {
            var job = _views[0];
            List<BaseView.Solid> solids;
            try { solids = SolidsOf(job.Base); }                       // shapes come from the game: main thread
            catch (Exception e) { PrintWarning("Picture of " + job.Base.Name + ": " + e.Message); solids = new List<BaseView.Solid>(); }
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try { if (solids.Count > 0) job.Png = BaseView.Draw(solids, 424, Mathf.RoundToInt(424 / ViewShare)); }
                catch (Exception) { job.Png = null; }                 // stored as "none" below, the page shows the placeholder
                job.Done = true;
            });
            WaitView(job);
        }

        private void WaitView(ViewJob job) => timer.Once(0.05f, () =>
        {
            if (!job.Done) { WaitView(job); return; }
            _images[job.Key] = job.Png != null ? UiKit.Store(job.Png) : 0;
            _views.Remove(job);
            var player = BasePlayer.FindByID(job.Player);
            if (player != null && UiKit.PageOf(player) == BasesPage && !UiOf(player).More && !UiOf(player).Window && (_views.Count == 0 || _views.Count % 4 == 0)) DrawMain(player);
            if (player != null && UiKit.PageOf(player) == ModulesPage && _views.Count % 4 == 0) OpenModules(player);
            if (_views.Count > 0) StartView();
        });

        private readonly Dictionary<string, Vector3[]> _shapes = new Dictionary<string, Vector3[]>();     // prefab and grade -> triangles

        private List<BaseView.Solid> SolidsOf(BaseSave b)
        {
            var st = Replay(b, b.Phases[b.Phases.Count - 1].End);
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            var solids = new List<BaseView.Solid>();
            foreach (var e in b.Ents)
            {
                State x;
                if (!st.TryGetValue(e.Id, out x) || !x.Built) continue;
                bool block = e.Prefab.Contains("/building core/");
                Vector3[] shape;
                string key = e.Prefab + (block ? x.Grade.ToString() : "");
                if (!_shapes.TryGetValue(key, out shape)) _shapes[key] = shape = ShapeOf(e.Prefab, block, x.Grade);
                if (shape.Length == 0) continue;
                Quaternion rot;
                var pos = EntWorld(Vector3.zero, 0f, e, byEnt, out rot);
                solids.Add(new BaseView.Solid { Shape = shape, Pos = pos, Rot = rot, Grade = block ? x.Grade : -1, Foundation = block && e.Prefab.Contains("/foundation") });
            }
            return solids;
        }

        // the collision shape of a part as the game has it. Walls and roofs pick their model by their neighbours: here always the plain one.
        private static Vector3[] ShapeOf(string prefab, bool block, int grade)
        {
            GameObject go = null;
            if (block)
            {
                var con = PrefabAttribute.server.Find<Construction>(StringPool.Get(prefab));
                var skin = con?.GetGrade((BuildingGrade.Enum)grade, 0);
                if (skin == null || string.IsNullOrEmpty(skin.skinObject.resourcePath)) return new Vector3[0];
                go = GameManager.server.FindPrefab(skin.skinObject.resourcePath);
                var shape = Triangles(go);
                if (shape.Length > 0) return shape;
                var models = PrefabAttribute.server.FindAll<ConditionalModel>(StringPool.Get(skin.skinObject.resourcePath)) ?? new ConditionalModel[0];
                foreach (var word in new[] { ".full.prefab", ".up.prefab", ".prefab" })
                    foreach (var model in models)
                        if (model.prefab.resourcePath.EndsWith(word) && (shape = Triangles(GameManager.server.FindPrefab(model.prefab.resourcePath))).Length > 0) return shape;
                return shape;
            }
            return Triangles(GameManager.server.FindPrefab(prefab));
        }

        private static readonly int[] BoxSides = { 0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3 };

        private static Vector3[] Triangles(GameObject go)
        {
            var list = new List<Vector3>();
            if (go == null) return list.ToArray();
            var home = go.transform.worldToLocalMatrix;
            foreach (var c in go.GetComponentsInChildren<Collider>(true))
            {
                if (c.isTrigger || c.gameObject.layer != 0 && c.gameObject.layer != 8 && c.gameObject.layer != 21) continue;     // default, deployed, construction
                var m = home * c.transform.localToWorldMatrix;
                var mesh = (c as MeshCollider)?.sharedMesh;
                Bounds box;
                if (mesh != null)
                {
                    if (mesh.name.Contains("soft")) continue;
                    if (mesh.isReadable && mesh.vertexCount < 1500)
                    {
                        var v = mesh.vertices;
                        foreach (int i in mesh.triangles) list.Add(m.MultiplyPoint3x4(v[i]));
                        continue;
                    }
                    box = mesh.bounds;
                }
                else if (c is BoxCollider) box = new Bounds(((BoxCollider)c).center, ((BoxCollider)c).size);
                else continue;
                foreach (int i in BoxSides) list.Add(m.MultiplyPoint3x4(box.center + Vector3.Scale(box.extents, new Vector3((i & 4) != 0 ? 1 : -1, (i & 2) != 0 ? 1 : -1, (i & 1) != 0 ? 1 : -1))));
            }
            return list.ToArray();
        }

        // RCON: how long the pictures of all saved bases take, the files land in data/BaseManager_Views
        [ConsoleCommand("base.viewtest")]
        private void CmdViewTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            string dir = System.IO.Path.Combine(Interface.Oxide.DataDirectory, "BaseManager_Views");
            System.IO.Directory.CreateDirectory(dir);
            int n = 0, bad = 0;
            foreach (var b in _bases.Values.SelectMany(x => x).Where(x => x.Phases.Count > 0))
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var solids = SolidsOf(b);
                long read = watch.ElapsedMilliseconds;
                var png = BaseView.Draw(solids, 424, Mathf.RoundToInt(424 / ViewShare));
                if (png == null || solids.Count == 0) bad++;
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, ++n + ".png"), png ?? new byte[0]);
                Puts("viewtest " + n + " " + b.Name + ": " + solids.Count + " parts, game loop " + read + " ms, drawing " + (watch.ElapsedMilliseconds - read) + " ms, " + (png?.Length ?? 0) / 1024 + " KB");
            }
            Puts("viewtest: " + (n > 0 && bad == 0 ? "PASS" : "FAIL") + " " + n + " bases, " + bad + " without a picture");
        }

        // the newest photo of the base, the one the menu shows; null = none
        private string PhotoKey(BasePlayer player, BaseSave b)
        {
            for (int i = b.Phases.Count - 1; i >= 0; i--)
            {
                string key = player.userID + "|" + b.Name + "|" + i;
                if (_photos.ContainsKey(key)) return key;
            }
            return null;
        }

        // photo, name, description, cost, editing, recording and deleting
        private void DrawBaseCard(UiKit.Ui ui, string card, BasePlayer player, BaseSave sel, UiState state, int k)
        {
            string photo = null, photoKey = PhotoKey(player, sel);
            if (photoKey != null) photo = _photos[photoKey];
            uint photoCrc = photo != null ? ImageCrc("photo" + photoKey, () => Convert.FromBase64String(photo)) : 0;
            if (photoCrc != 0) ui.Photo(card, photoCrc, 12, 12, 342, 170, 12);
            else
            {
                string none = ui.Panel(card, 12, 12, 342, 170, ui.T.Fill, 12);
                ui.Icon(none, "camera", 158, 56, 26, ui.T.Faint);
                ui.Text(none, 0, 90, 342, 20, sel.Finished ? "No photo" : "No photo yet", 13, ui.T.Muted, TextAnchor.MiddleCenter);
            }

            if (photo != null) ui.Danger(card, 216, 146, 30, 28, null, "base.ui main photodel", "trash-2", 12);
            ui.Primary(card, 252, 146, 94, 28, photo != null ? "New photo" : "Take photo", k >= 0 ? "base.ui main photo" : null, ui.T.Accent, null, 12);

            ui.Field(card, 12, 188, 262, 30, sel.Name, "base.ui main name", 24);
            ui.Text(card, 278, 191, 70, 24, sel.Phases.Count + (sel.Phases.Count == 1 ? " phase" : " phases"), 13, ui.T.Muted, TextAnchor.MiddleRight);
            ui.Field(card, 12, 222, 342, 30, sel.Desc ?? "", "base.ui desc", 200);
            if (string.IsNullOrEmpty(sel.Desc)) ui.Text(card, 24, 222, 300, 30, "Add a description, Enter saves", 13, ui.T.Faint);

            if (k >= 0)
            {
                var p = sel.Phases[k];
                Fact(ui, card, 260, "Build cost", Amounts(p.Cost, 4));
                Fact(ui, card, 294, "Upkeep per day", p.Upkeep.Count > 0 ? Amounts(p.Upkeep, 5) : "None");
                Fact(ui, card, 328, "Contents", p.Blocks + " parts, " + p.Deployables + " deployables, " + p.Tcs + " TC" + StoredText(sel));
            }
            else ui.Text(card, 18, 264, 330, 60, "Nothing saved yet. Build, then type /base save in the chat.", 13, ui.T.Muted);

            if (sel.Before != null && state.PhaseDelete == 3)
            {
                ui.Text(card, 18, 360, 170, 30, "Undo all changes of this edit?", 12, ui.T.Text);
                ui.Primary(card, 190, 360, 88, 30, "Discard", "base.ui main editdrop", UiKit.Pvp, null, 12);
                ui.Secondary(card, 284, 360, 70, 30, "No", "base.ui main phasedelno", null, 12);
            }
            else if (sel.Before != null)
            {
                ui.Primary(card, 12, 360, 118, 30, "Save changes", "base.ui main editsave", UiKit.Success, null, 12);
                ui.Secondary(card, 136, 360, 118, 30, "Continue editing", "base.ui main edit", null, 12);
                ui.Danger(card, 260, 360, 94, 30, "Discard", "base.ui main editask", null, 12);
            }
            else
            {
                ui.Primary(card, 12, 360, 118, 30, "Edit design", k >= 0 ? "base.ui main edit" : null, ui.T.Accent, null, 12);
                ui.Secondary(card, 136, 360, 78, 30, "Record", "base.ui main track", null, 12);
                ui.Secondary(card, 220, 360, 64, 30, "Area", "base.ui main area", null, 12);
                ui.Secondary(card, 290, 360, 64, 30, "Share", k >= 0 ? "base.ui main share" : null, null, 12);
            }

            int dk = PhaseIndexOf(state, sel);
            if (state.PhaseDelete == 1 && dk >= 0)
            {
                ui.Secondary(card, 12, 398, 28, 28, null, "base.ui main phaseprev", "chevron-left", 12);
                ui.Text(card, 42, 398, 76, 28, "Phase " + dk + " of 0-" + (sel.Phases.Count - 1), 12, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
                ui.Secondary(card, 120, 398, 28, 28, null, "base.ui main phasenext", "chevron-right", 12);
                ui.Danger(card, 160, 397, 100, 30, "Delete", "base.ui main phasedelask", null, 12);
                ui.Secondary(card, 266, 397, 88, 30, "Cancel", "base.ui main phasedelno", null, 12);
            }
            else if (state.PhaseDelete == 2 && dk >= 0)
            {
                ui.Text(card, 18, 397, 170, 30, "Delete phase " + dk + " and what was built in it?", 12, ui.T.Text);
                ui.Primary(card, 190, 397, 88, 30, "Delete", "base.ui main phasedelyes", UiKit.Pvp, null, 12);
                ui.Secondary(card, 284, 397, 70, 30, "No", "base.ui main phasedelno", null, 12);
            }
            else if (state.ConfirmDelete)
            {
                ui.Text(card, 18, 397, 170, 30, "Delete this base for good?", 12, ui.T.Text);
                ui.Primary(card, 190, 397, 88, 30, "Delete", "base.ui main deleteyes", UiKit.Pvp, null, 12);
                ui.Secondary(card, 284, 397, 70, 30, "No", "base.ui main deleteno", null, 12);
            }
            else
            {
                ui.Danger(card, 12, 397, 168, 30, "Delete base", "base.ui main delete", null, 12);
                if (dk >= 0) ui.Danger(card, 186, 397, 168, 30, "Delete a phase", "base.ui main phasedel", null, 12);
            }
        }

        private static void Fact(UiKit.Ui ui, string card, float y, string name, string value)
        {
            ui.Text(card, 18, y, 90, 30, name, 12, ui.T.Muted);
            ui.Text(card, 112, y, 238, 30, value, 12, ui.T.Text);
        }

        // floor plan and what a raid to the TC costs
        private void DrawRaidCard(UiKit.Ui ui, string card, BasePlayer player, BaseSave sel, UiState state, int k)
        {
            if (k < 0) { ui.Text(card, 30, 190, 298, 50, "The floor plan and the raid costs appear after the first saved phase.", 13, ui.T.Muted, TextAnchor.MiddleCenter); return; }
            var tool = ToolFor(state, k);
            var highlight = state.Raid != null && state.Raid.Ok ? state.Raid.Steps.Select(s => s.Part).ToList() : new List<int>();
            uint plan = ImageCrc(player.userID + "|" + sel.Name + "|" + k + "|" + (state.Raid != null ? (int)tool : -1), () => BaseRaid.PlanPng(RaidParts(sel, k), highlight));
            ui.Panel(card, 12, 12, 334, 206, UiKit.White, 12);
            if (plan != 0) ui.Photo(card, plan, 18, 16, 322, 172, 8);
            ui.Text(card, 20, 190, 318, 26, PlanLegend, 9, "0.3 0.3 0.32 1", TextAnchor.MiddleCenter);

            ui.Text(card, 18, 226, 320, 22, "Raid to the tool cupboard", 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Segments(card, 12, 252, 334, 28, ToolNames.Select((name, i) => new[] { i.ToString(), name }).ToList(), ((int)tool).ToString(), "base.ui main tool", 11);
            ui.Primary(card, 12, 288, 334, 32, "Calculate raid", "base.ui main raid", UiKit.Pvp, "flag", 13);
            ui.Text(card, 18, 326, 326, 108, RaidText(state), 10, ui.T.Muted, TextAnchor.UpperLeft);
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
            { "rocket", "Rockets" }, { "c4", "C4" }, { "satchel", "Satchel" }, { "explo", "Explo ammo" }, { "melee", "Melee hits" }
        };

        private static string UseText(Dictionary<string, int> use)
        {
            return string.Join(" + ", use.Where(u => u.Value > 0).Select(u => u.Value + " " + (UseNames.ContainsKey(u.Key) ? UseNames[u.Key] : u.Key)).ToArray());
        }

        private static string RaidText(UiState ui)
        {
            var r = ui.Raid;
            if (r == null) return "Shows the cheapest way in, step by step.";
            if (!r.Ok) return "<color=#ff9baf>" + r.Error + "</color>";
            var sb = new StringBuilder("<size=12><b>" + UseText(r.Total) + ", " + r.Sulfur.ToString("N0") + " sulfur</b></size>\n");
            int shown = 0;
            foreach (var s in r.Steps)
            {
                if (shown++ >= 6) { sb.Append("and " + (r.Steps.Count - 6) + " more\n"); break; }
                sb.Append(shown + ". " + s.Label + "\n");
            }
            if (ui.RaidPhases != null) sb.Append(ui.RaidPhases);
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
                parts.Add(RaidPart(shortName, x.Grade, pos, rot, e.SoftX, e.SoftZ));
            }
            return parts;
        }

        // Saved phases and the live HUD must use identical wall and floor geometry.
        private static BaseRaid.Part RaidPart(string shortName, int grade, Vector3 pos, Quaternion rot, float softX, float softZ)
        {
            var p = new BaseRaid.Part { Short = shortName, Grade = grade, X = pos.x, Y = pos.y, Z = pos.z };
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
                p.SoftX = softX; p.SoftZ = softZ;
            }
            return p;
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
                line.Add("Ph" + i + ": " + (r.Ok ? r.Sulfur.ToString("N0") + " S" : "–"));
            }
            ui.RaidPhases = "Per phase (sulfur): " + string.Join("  ", line.ToArray());
            foreach (var key in _images.Keys.Where(key => key.StartsWith(player.userID + "|" + b.Name + "|" + k + "|")).ToList()) _images.Remove(key);
        }

        private static readonly HashSet<string> NeedsIsland = new HashSet<string> { "load", "place", "edit", "area", "track", "photo", "editsave", "editdrop" };
        private readonly Dictionary<ulong, string[]> _onArrival = new Dictionary<ulong, string[]>();    // player -> action, base

        // from the main menu: to a build island first, there the base comes up, or he gets the tool or the base to edit
        private void GoBuild(BasePlayer player, string action)
        {
            var b = FindBase(player, UiOf(player).Base);
            if (b == null || b.Phases.Count == 0) return;
            if (action == "load" || action == "place" || action == "edit") _onArrival[player.userID] = new[] { action, b.Name };
            if (_onArrival.ContainsKey(player.userID) && Lobby?.Call("BuildFromMenu", player) is bool went && went) { UiKit.Close(player); return; }
            _onArrival.Remove(player.userID);
            UiKit.Toast(player, "Go to a build island first", "triangle-alert", UiKit.Warn);
        }

        [ConsoleCommand("base.ui")]
        private void CcUi(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null) return;
            string group = arg.GetString(0, "").ToLowerInvariant();
            string action = arg.GetString(1, "").ToLowerInvariant();
            if (group == "main" && action == "vload") { UiOf(player).Base = arg.GetString(2, ""); action = "load"; }      // a version loads like any base
            // the list of bases opens everywhere, from the main menu too; the rest needs a place to build
            if (!CanUse(player))
            {
                if (group != "open" && group != "main" && group != "desc" && group != "save" && group != "browse") return;
                if (group == "main" && NeedsIsland.Contains(action)) { GoBuild(player, action); return; }
                if (group == "save" && (action == "open" || action == "create" || action == "override" || action == "pick")) { UiKit.Toast(player, "Go to your build island first", "triangle-alert", UiKit.Warn); return; }
            }
            switch (group)
            {
                case "open": OpenMain(player, null); break;
                case "hud": ChangeBuildSetting(player, action); break;
                case "tab":
                    if (action == BuildSettingsPage) OpenBuildSettings(player);
                    else if (action == "phases") OpenPhases(player);
                    else if (action == "checklist") OpenChecklist(player);
                    else if (action == "tools") AdminChatCommands?.Call("ShowMenu", player);
                    else if (action == "plot") AdminChatCommands?.Call("OpenPlot", player);
                    else if (action == ModulesPage) OpenModules(player);
                    else if (action == "biomes") Lobby?.Call("OpenBiomes", player);
                    else if (action == "environment") SkyControl?.Call("OpenSky", player);
                    else if (action == "keybinds") BuildKeys?.Call("OpenKeys", player);
                    else if (action == "footprints") Footprints?.Call("OpenFootprints", player);
                    else OpenMain(player, SessionOf(player)?.Base.Name);
                    break;
                case "phase": PhaseAction(player, action, arg); break;
                case "act": CmdBase(player, "base", new[] { action }); break;
                case "area": AreaAction(player, action, ArgFloat(arg, 2)); break;
                case "ask": if (action == "show") ShowMistakes(player); else Answer(player, action == "yes", action == "picked"); break;
                case "build": BuildAction(player, action); break;
                case "desc":
                    SetDesc(player, Typed(arg, 1));
                    DrawMain(player);
                    break;
                case "main": MainAction(player, action, arg); break;
                case "module": ModuleAction(player, action, arg); break;
                case "save": SaveAction(player, action, arg); break;
                case "browse": BrowseAction(player, action, arg); break;
            }
        }

        // Delete phase k: its events go, and so does everything about parts first built in it (later upgrades or
        // removals of them); later phases move up. Parts from earlier phases that it upgraded or removed keep
        // their earlier state.
        private void DeletePhase(BasePlayer player, BaseSave b, int k)
        {
            if (k < 0 || k >= b.Phases.Count) return;
            var job = JobOf(player);
            if (job != null && !job.Closed && job.Base == b) { SendReply(player, "First stop building '" + b.Name + "' (close the build menu), then delete the phase."); return; }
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
            // parts recorded since the last save stay known; the ones of the deleted phase that still stand count as new again
            var live = SessionOf(player);
            if (live != null && live.Base == b)
            {
                live.Pending.RemoveAll(ev => gone.Contains(ev.E));
                foreach (var pair in live.Map.Where(p => gone.Contains(p.Value)).ToList()) live.Map.Remove(pair.Key);
            }
            else live = null;
            var used = new HashSet<int>(kept.Concat(live != null ? live.Pending : new List<Ev>()).Select(ev => ev.E));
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
            SendReply(player, "Phase " + k + " of '" + b.Name + "' deleted" + (gone.Count > 0 ? " (" + gone.Count + " parts removed from it)" : "") + ". Now " + b.Phases.Count + " phases.");
        }

        private void MainAction(BasePlayer player, string action, ConsoleSystem.Arg arg)
        {
            var ui = UiOf(player);
            var b = FindBase(player, ui.Base);
            if (action != "close" && action != "select") ui.ConfirmDelete = action == "delete";
            string asked = ui.VersionDelete;
            ui.VersionDelete = action == "vdel" ? arg.GetString(2, "") : null;
            switch (action)
            {
                case "close": CloseMain(player); return;
                case "select":
                    ui.Base = arg.GetString(2, "");
                    ui.Phase = -1;
                    ui.Raid = null;
                    ui.RaidPhases = null;
                    ui.ToolChosen = false;
                    ui.ConfirmDelete = false;
                    ui.PhaseDelete = 0;
                    break;
                case "more": ui.More = !ui.More; ui.Versions = false; ui.PhaseDelete = 0; break;
                case "versions": ui.Versions = !ui.More || !ui.Versions; ui.More = true; break;
                case "vmain": MakeMain(player, FindBase(player, arg.GetString(2, ""))); break;
                case "vdelyes":
                    if (asked == null || asked != arg.GetString(2, "")) break;
                    var rest = b == null ? null : FamilyOf(HeadsOf(BasesOf(player)), b).FirstOrDefault(x => x.Name != asked);
                    Delete(player, asked);
                    if (ui.Base == asked) ui.Base = rest?.Name;       // the page stays at this building
                    OpenMain(player, null);
                    return;
                case "filter": ui.Filter = arg.GetString(2, "all"); break;
                case "sort": ui.Sort = (ui.Sort + 1) % Sorts.Length; break;
                case "search":
                    string typed = Typed(arg, 2).Trim();
                    if (typed == ui.Search) return;
                    ui.Search = typed;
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
                    Load(player, b.Name, null, null);  // the build menu steps through the phases
                    return;
                case "place":
                    if (b == null || b.Phases.Count == 0) break;
                    Load(player, b.Name, null, DefaultMode.ToString());
                    return;
                case "area":
                    if (b == null) break;
                    CloseMain(player);
                    StartArea(player, b.Name);
                    return;
                case "track":
                    if (b == null) break;
                    CloseMain(player);
                    StartTracking(player, b.Name);
                    return;
                case "share": if (b != null) Share(player, b.Name); break;
                case "photo":
                    if (b == null || b.Phases.Count == 0) break;
                    _photoFor[player.userID] = player.userID + "|" + b.Name + "|" + (b.Phases.Count - 1);
                    var camera = ItemManager.CreateByName("tool.instant_camera", 1);
                    if (camera != null) player.GiveItem(camera);
                    CloseMain(player);
                    SendReply(player, "Camera in inventory: the next photo becomes the picture of '" + b.Name + "'.");
                    return;
                case "photodel":
                    string shown = b != null ? PhotoKey(player, b) : null;
                    if (shown == null) break;
                    _photos.Remove(shown);
                    _images.Remove("photo" + shown);
                    SavePhotos();
                    break;
                case "name":
                    string wanted = Typed(arg, 2);
                    if (b == null || CleanName(wanted) == "" || CleanName(wanted) == b.Name) return;    // nothing typed: no redraw, the click may be on a button
                    Rename(player, b, wanted);
                    break;
                case "edit": StartEdit(player, b); return;
                case "editsave": SaveEdit(player, b); return;
                case "editask": ui.PhaseDelete = 3; break;
                case "editdrop":
                    if (ui.PhaseDelete != 3) break;
                    ui.PhaseDelete = 0;
                    CloseMain(player);
                    DiscardEdit(player, b);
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
            SendReply(player, "Photo saved. /base shows it.");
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

        // a building part of the base, placed relative to its foundation (base frame)
        private class Solid
        {
            public int Foot;
            public Vector3 Off;
            public Quaternion Rot;
            public Bounds Box;
            public bool Tc;                           // its building has a tool cupboard
        }

        // a building part in the world, or one a running build will still place
        private class Box
        {
            public OBB At;
            public float Size;
            public bool Tc;
        }

        private class Footprint
        {
            public string Name;
            public List<Piece> Foundations = new List<Piece>();
            public List<Piece> Cupboards = new List<Piece>();
            [Newtonsoft.Json.JsonIgnore] public BaseSave Base;
            [Newtonsoft.Json.JsonIgnore] public int Phase;
            [Newtonsoft.Json.JsonIgnore] public bool Rigid;   // has parts on top: must not be split into levels
            [Newtonsoft.Json.JsonIgnore] public List<Solid> Solids = new List<Solid>();
            [Newtonsoft.Json.JsonIgnore] public List<KeyValuePair<int, Vector3>> OnGround = new List<KeyValuePair<int, Vector3>>(); // things in a gap of the base that stand on the ground: nearest foundation, offset from it
            [Newtonsoft.Json.JsonIgnore] public float Reach;  // from the first foundation to the farthest part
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
            if (input == null) return;
            if (input.WasJustPressed(BUTTON.USE) || input.WasJustPressed(BUTTON.RELOAD))
            {
                var s = SessionOf(player);
                var ask = s?.Ask;
                if (ask != null && ask.Shown)
                {
                    if (input.WasJustPressed(BUTTON.RELOAD))
                    {
                        ask.Shown = false;
                        WaitForAnswer(player.userID, s, AskTimeout);
                        UiKit.Hide(player, AskUi);
                        ShowAsk(player, ask.Earlier.Count, ask.Wanted.Count);
                        return;
                    }
                    int id = AimedMistake(s, ask, player.eyes.position, player.eyes.HeadForward());
                    if (id < 0) return;
                    SwitchMistake(s, ask, id);
                    WaitForAnswer(player.userID, s, AskTimeout * 4f);
                    ShowAskHint(player, ask);
                    return;
                }
            }
            if (ModuleInput(player, input)) return;
            bool fire = input.WasJustPressed(BUTTON.FIRE_PRIMARY);
            bool middle = input.WasJustPressed(BUTTON.FIRE_THIRD);
            if (!fire && !middle) return;
            int mode;
            var fp = HeldFootprint(player, out mode);
            if (fp == null || !CanUse(player)) return;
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
                if (player == null) continue;
                PreviewState known;
                _previews.TryGetValue(player.userID, out known);
                if (known == null && !HoldsTool(player)) continue; // cheap for everyone who builds nothing
                if (!CanUse(player))
                {
                    // the raid started or he left the room: no preview stays
                    if (known != null) { Unlock(known); ShowHud(player, known, null); UiKit.Hide(player, MenuUi); _previews.Remove(player.userID); }
                    continue;
                }
                if (known != null && known.Locked != null)
                {
                    if (now < known.NextDraw) continue;
                    known.NextDraw = now + StillRedraw;
                    AsAdmin(player, () => DrawLocked(player, known, StillRedraw + 0.1f));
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
                AsAdmin(player, () => { DrawPlan(player, fp, plan, duration); DrawNoBuild(player, plan.Ring, duration); });
                string refused = Refused(plan);
                ShowHud(player, state, "<b>" + fp.Name + "</b>  Mode " + mode + "  underground max. " + Mathf.RoundToInt(state.Tolerance * 100f) + "%  (middle click = menu)\n" +
                    (refused != null ? "<color=#ff4030>cannot build: " + refused + "</color>\n" : "") +
                    (plan.BadCount > 0 ? plan.BadCount + " red: " + ReasonSummary(plan) : "all fits") + ObstacleText(plan) +
                    "\n" + Legend);
            }
        }

        // "2x No-Build-Zone, 3x zu tief im Boden" from the per-foundation reasons
        private static string ReasonSummary(Plan plan)
        {
            var counts = new Dictionary<string, int>();
            foreach (var why in plan.Why)
            {
                if (why == null) continue;
                string kind = why.StartsWith("too deep") ? "too deep underground" : why;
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
            public string Room;                        // hard refusal in every mode: plot rules or another base's TC range
        }

        private static string Refused(Plan plan) => plan.Room ?? (plan.Status == FootLevels.Status.Blocked ? plan.Reason : null);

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
            var tcOf = RoomOf(player.userID) == 0 ? player : null; // raid rooms check TC ranges themselves (RoomRules)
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
            // a refinery that stood on the ground between the foundations must not end up in it
            if (snap != null || mode != 1)
                foreach (var thing in fp.OnGround)
                {
                    var at = PivotAt(aim, rotation, fp.Foundations[thing.Key], height, levels[thing.Key]) + rotation * thing.Value;
                    height += Mathf.Max(0f, GroundAt(at) - at.y);
                }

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
                string why = deep ? (full ? "fully underground" : (p.Sink ? "sunk " : "too deep ") + Mathf.RoundToInt(buried * 100f) + "%") : null; // sunk past the limit is not OK either
                if (why != null) plan.TooDeep++;
                string blocker = NoBuild(tcOf, pivot, q, p, 0f);
                if (blocker == null && mode != 1 && snap == null && Occupied(pivot + Vector3.up * (p.Top - 0.5f))) blocker = "already built";
                if (blocker == null && NoBuild(tcOf, pivot, q, p, NoBuildWarn) != null) plan.Near++;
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
            RoomRules(player, fp, plan);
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
            if (n > 0) player.ChatMessage(n + " obstacles cleared (trees, nodes, piles, loot).");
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
                if (!Removable(_noBuildBuffer[h].gameObject.ToBaseEntity())) return "no-build zone";
            var topo = TerrainMeta.TopologyMap;
            float over = Mathf.Abs(TerrainMeta.HeightMap.GetHeight(pivot) - (pivot.y + p.Top));
            if (topo != null && over < 9f)
            {
                float radius = Mathf.Lerp(3f, 0f, over / 9f) + margin;
                int mask = topo.GetTopology(pivot, radius);
                for (int c = 0; c + 1 < p.Corners.Count; c += 2) mask |= topo.GetTopology(pivot + q * new Vector3(p.Corners[c], 0f, p.Corners[c + 1]), radius);
                if ((mask & (TerrainTopology.ROAD | TerrainTopology.RAIL)) != 0) return "road";
            }
            if (margin == 0f && player != null && player.IsBuildingBlocked(pivot, q, new Bounds(new Vector3(0f, p.Top - 1.5f, 0f), new Vector3(2f * half, 3f, 2f * half)))) return "foreign TC";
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
                    SendReply(player, "Usage: /base snap [10-" + SnapMax + "] (search radius in metres, default " + SnapDefault + ")");
                    return;
                }
                state.SnapRadius = radius;
            }
            int mode;
            var fp = HeldFootprint(player, out mode) ?? state.LockedFp;
            if (fp == null) { SendReply(player, "Hold the base tool in your hand first (/base load Name)."); return; }
            ShowSnapMenu(player, fp, state);
        }

        private void ShowSnapMenu(BasePlayer player, Footprint fp, PreviewState s)
        {
            s.SnapMenuOpen = s.MenuOpen = true;
            s.MenuFp = fp;
            UiKit.Panel(player, MenuUi, "Overlay", 1f, 0.5f, -12, 0, 380, 560, true, ui => DrawSnapMenu(ui, fp, s));
        }

        private static void DrawSnapMenu(UiKit.Ui ui, Footprint fp, PreviewState s)
        {
            string r = ui.Root;
            PanelHead(ui, "Find a spot", fp.Name + ", searched around you in every direction");
            ui.Secondary(r, 336, 14, 30, 30, null, "base.tool close", "x", 13);
            SnapRow(ui, 0, "Underground at most", "How deep the base may sit in a slope", Mathf.RoundToInt(s.Tolerance * 100f) + " %", "base.tool snapset tol -0.05", "base.tool snapset tol 0.05");
            SnapRow(ui, 1, "Search radius", "Larger finds more and takes longer", s.SnapRadius + " m", "base.tool snapset radius -10", "base.tool snapset radius 10");
            SnapToggle(ui, 2, "Only stable spots", "No red foundation anywhere", s.SnapStable, "base.tool snapset stable");
            SnapToggle(ui, 3, "Allow sandwiches", "Foundation half a wall lower, floor on top", s.Sandwich, "base.tool snapset sandwich");
            SnapToggle(ui, 4, "Allow supports", "Stacked foundations over low ground", s.SnapRaise, "base.tool snapset raise");
            ui.Primary(r, 16, 298, 348, 34, s.Snapping ? "Searching" : "Start search", s.Snapping ? null : "base.tool snapgo", UiKit.Build, "search", 13);
            ui.Text(r, 16, 336, 348, 18, s.SnapProgress ?? "", 11, ui.T.Muted, TextAnchor.MiddleCenter);

            var hits = s.SnapHits;
            if (hits == null || hits.Count == 0) ui.Text(r, 40, 372, 300, 60, "The three best spots appear here.\nThe preview in the world shows the one you pick.", 12, ui.T.Faint, TextAnchor.MiddleCenter);
            else
                for (int i = 0; i < hits.Count; i++)
                {
                    var plan = hits[i].Plan;
                    bool on = i == s.SnapPick;
                    float y = 360 + i * 46;
                    string row = ui.Panel(r, 16, y, 348, 42, on ? UiKit.Alpha(UiKit.Build, 0.55f) : ui.T.Card, 12);
                    ui.Text(row, 12, 4, 330, 18, Dist2D(hits[i].Snap.Point, s.SnapOrigin).ToString("0") + " m away, " + (plan.BadCount == 0 ? "stable" : "not stable") + (hits[i].Ok ? "" : ", does not meet everything"), 13, hits[i].Ok ? ui.T.Text : UiKit.Warn, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(row, 12, 21, 330, 16, Mathf.RoundToInt(plan.BuriedShare * 100f) + " % underground, " + plan.Supports.Count(k => k > 0) + " stacked, " + plan.Sandwich.Count(x => x) + " sandwich" + (plan.TooDeep > 0 ? ", " + plan.TooDeep + " too deep" : ""), 11, ui.T.Muted);
                }
            bool many = hits != null && hits.Count > 1;
            ui.Secondary(r, 16, 510, 36, 36, null, many ? "base.tool snappick -1" : null, "chevron-left", 14);
            ui.Secondary(r, 58, 510, 36, 36, null, many ? "base.tool snappick 1" : null, "chevron-right", 14);
            ui.Primary(r, 104, 510, 260, 36, "Build here", "base.tool build", UiKit.Success, "hammer");
        }

        // one condition: name, a short explanation and its value or switch
        private static void SnapRow(UiKit.Ui ui, int row, string label, string help, string value, string minus, string plus)
        {
            ui.Stepper(ui.Root, 16, 64 + row * 46, 348, label, value, minus, plus);
            ui.Text(ui.Root, 16, 88 + row * 46, 230, 16, help, 11, ui.T.Faint);
        }

        private static void SnapToggle(UiKit.Ui ui, int row, string label, string help, bool on, string command)
        {
            ui.Text(ui.Root, 16, 64 + row * 46, 280, 28, label, 13, ui.T.Text);
            ui.Toggle(ui.Root, 320, 68 + row * 46, on, command);
            ui.Text(ui.Root, 16, 88 + row * 46, 290, 16, help, 11, ui.T.Faint);
        }

        private void StartSnap(BasePlayer player, PreviewState state)
        {
            int mode;
            var fp = HeldFootprint(player, out mode);
            if (fp == null) { SendReply(player, "Hold the base tool in your hand, then \"Start search\"."); return; }
            if (state.Snapping) { SendReply(player, "Snap is still searching ..."); return; }
            Unlock(state);
            state.Snapping = true;
            state.SnapHits = null;
            state.SnapFp = fp;
            state.SnapOrigin = player.transform.position;
            state.SnapProgress = "Searching ...";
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
                state.SnapProgress = "No spot found on land (water, no-build zones).";
                SendReply(player, "Snap: " + state.SnapProgress);
            }
            else
            {
                state.SnapPick = 0;
                ShowSnapHit(player, state);
                int ok = hits.Count(h => h.Ok);
                state.SnapProgress = state.SnapProgress + ", " + ok + " of " + hits.Count + " meet everything";
                SendReply(player, "Snap: " + hits.Count + " spots found, " + ok + " meet everything. The preview shows spot 1; switch with < > in the menu, \"Build here\" builds.");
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
                state.SnapProgress = done + "/" + spots.Count + " spots checked";
                if (done * 20 >= spots.Count * (shown + 1))
                {
                    shown = done * 20 / spots.Count;
                    if (state.SnapMenuOpen) ShowSnapMenu(player, fp, state);
                    else if (done * 4 >= spots.Count * (told + 1)) { told = done * 4 / spots.Count; player.ChatMessage("Snap: " + state.SnapProgress + " ..."); }
                }
                if (done < ringEnd[ringIndex]) continue;
                ringIndex++;
                ring.Sort((x, y) => x.Key.CompareTo(y.Key));
                // raid rooms: spots outside the plot or in a TC range do not use up the few full checks
                bool ruled = RoomOf(player.userID) != 0;
                var world = ruled ? WorldBoxes(origin, state.SnapRadius + fp.Reach) : null;
                for (int k = 0, full = 0; k < ring.Count && full < SnapVerify; k++)
                {
                    if (ruled && !RoomFits(player, fp, ring[k].Value, world))
                    {
                        if (++work % SnapBatch == 0) yield return null;
                        continue;
                    }
                    full++;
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
            if (plan == null || plan.Room != null) return null;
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
            AsAdmin(player, () =>
            {
                Line(player, 6f, Cyan, s.SnapOrigin + Vector3.up * 0.3f, h.Snap.Point + Vector3.up * 0.3f);
                Sphere(player, 6f, Cyan, h.Snap.Point + Vector3.up * 0.3f, 0.6f);
            });
        }

        private void SetTolerance(BasePlayer player, string text)
        {
            float percent;
            if (!float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out percent) || percent < 0f || percent > 100f)
            {
                SendReply(player, "Usage: /base tol 0-100 (how many % of a foundation's surface may be underground)");
                return;
            }
            var state = PreviewOf(player);
            state.Tolerance = percent / 100f;
            state.LastKey = null;
            SendReply(player, "Up to " + percent.ToString("0") + "% of a foundation's surface may be underground, more turns red.");
        }

        // "3x already built, 1x no-build zone": only the kinds that stop a build, not the ones about the ground
        private static string BlockerSummary(Plan plan)
        {
            return string.Join(", ", plan.Why.Where(w => w == "already built" || w == "no-build zone" || w == "road" || w == "foreign TC").GroupBy(w => w).Select(g => g.Count() + "x " + g.Key).ToArray());
        }

        // ---------- menu: middle mouse with the tool ----------

        private const string MenuUi = "base.tool";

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
                SendReply(player, "Unlocked, the preview follows your view again.");
                return;
            }
            int mode;
            var fp = HeldFootprint(player, out mode);
            if (fp == null) { SendReply(player, "Hold the base tool in your hand first (/base load Name)."); return; }
            var plan = MakePlan(player, fp, mode, state, null);
            if (plan == null) { SendReply(player, "Look at the ground (max. " + AimRange + " m)."); return; }
            Lock(state, fp, plan);
            SendReply(player, "Locked: the preview stays here, even without the tool. Left click with the tool or menu \"Build\" builds, /base lock unlocks.");
        }

        private void DrawLocked(BasePlayer player, PreviewState state, float duration)
        {
            var plan = state.Locked;
            RoomRules(player, state.LockedFp, plan);  // a base built nearby meanwhile turns it red
            DrawPlan(player, state.LockedFp, plan, duration);
            ShowHud(player, state, "<b>" + state.LockedFp.Name + "</b>  <color=#4de6ff>LOCKED</color>  underground max. " + Mathf.RoundToInt(state.Tolerance * 100f) + "%\n" +
                (Refused(plan) != null ? "<color=#ff4030>cannot build: " + Refused(plan) + "</color>\n" : "") +
                (plan.BadCount > 0 ? plan.BadCount + " red: " + ReasonSummary(plan) : "all fits") + ObstacleText(plan) +
                "\nLeft click with tool / menu Build = build,  /base lock = unlock\n" + Legend);
        }

        private const string HudUi = "BaseHud";
        private const string Legend = "<color=#40ff40>green</color> base level  <color=#ffee20>yellow</color> 1 step  <color=#40a0ff>blue</color> stacked (support) / 2+ steps  <color=#ff8000>orange</color> sandwich  <color=#ff3020>red</color> problem  <color=#ffee20>yellow ring</color> will be cleared";

        private static string ObstacleText(Plan plan)
        {
            int raised = plan.Supports != null ? plan.Supports.Count(k => k > 0) : 0;
            int sandwiches = plan.Sandwich != null ? plan.Sandwich.Count(x => x) : 0;
            return (raised > 0 ? ",  <color=#40a0ff>" + raised + " stacked</color>" : "") +
                (sandwiches > 0 ? ",  <color=#ff8000>" + sandwiches + " Sandwich</color>" : "") +
                (plan.Obstacles.Count > 0 ? ",  <color=#ffee20>" + plan.Obstacles.Count + " obstacles will be cleared</color>" : "") +
                (plan.Near > 0 ? "\n<color=#ff8000>Warning: " + plan.Near + " foundations less than " + NoBuildWarn + " m from a no-build zone/road</color>" : "");
        }

        // status box at the top of the screen instead of text over the building (ddraw text piles up on redraws);
        // only sent again when the text changes, null hides it
        private static void ShowHud(BasePlayer player, PreviewState state, string text)
        {
            if (text == state.HudText) return;
            state.HudText = text;
            if (text == null) { UiKit.Hide(player, HudUi); return; }
            UiKit.Panel(player, HudUi, "Hud", 0.5f, 1f, 0, -88, 600, 92, false, ui => ui.Text(ui.Root, 14, 6, 572, 80, text, 12, ui.T.Text, TextAnchor.MiddleCenter));
        }

        private void ShowMenu(BasePlayer player, Footprint fp, int mode)
        {
            var s = PreviewOf(player);
            s.SnapMenuOpen = false;
            s.MenuOpen = true;
            s.MenuFp = fp;
            s.MenuMode = mode;
            UiKit.Panel(player, MenuUi, "Overlay", 1f, 0.5f, -12, 0, 300, 474, true, ui => DrawToolMenu(ui, fp, mode, s));
        }

        private static void DrawToolMenu(UiKit.Ui ui, Footprint fp, int mode, PreviewState s)
        {
            string r = ui.Root;
            PanelHead(ui, fp.Name, string.Format("{0:0}° turned, {1:0.0} m right, {2:0.0} m forward", s.Turn, s.Right, s.Forward));
            ui.Secondary(r, 256, 14, 30, 30, null, "base.tool close", "x", 13);
            ui.Text(r, 16, 64, 80, 30, "Mode", 13, ui.T.Muted);
            ui.Segments(r, 92, 64, 192, 30, new[] { new[] { "1", "1" }, new[] { "2", "2" }, new[] { "3", "3" } }, mode.ToString(), "base.tool mode");

            ui.Text(r, 16, 104, 80, 30, "Turn", 13, ui.T.Muted);
            string[] turns = { "-45", "-5", "5", "45" };
            for (int i = 0; i < 4; i++) ui.Secondary(r, 92 + i * 49, 104, 45, 30, (i > 1 ? "+" : "") + turns[i] + "°", "base.tool turn " + turns[i], null, 12);

            ui.Text(r, 16, 162, 80, 30, "Move", 13, ui.T.Muted);
            ui.Secondary(r, 170, 144, 36, 32, null, "base.tool move 0 " + F(NudgeMove), "chevron-up", 14);
            ui.Secondary(r, 130, 180, 36, 32, null, "base.tool move " + F(-NudgeMove) + " 0", "chevron-left", 14);
            ui.Secondary(r, 170, 180, 36, 32, null, "base.tool move 0 " + F(-NudgeMove), "chevron-down", 14);
            ui.Secondary(r, 210, 180, 36, 32, null, "base.tool move " + F(NudgeMove) + " 0", "chevron-right", 14);

            ui.Stepper(r, 16, 224, 268, "Height", s.Raise.ToString("0.00") + " m", "base.tool height " + F(-RaiseStep), "base.tool height " + F(RaiseStep));
            ui.Stepper(r, 16, 258, 268, "Underground", Mathf.RoundToInt(s.Tolerance * 100f) + " %", "base.tool tol -0.1", "base.tool tol 0.1");
            ui.Text(r, 16, 292, 220, 26, "Clear obstacles", 13, ui.T.Text);
            ui.Toggle(r, 240, 292, s.Clear, "base.tool clear");
            ui.Text(r, 16, 324, 220, 26, "Keep the preview in place", 13, ui.T.Text);
            ui.Toggle(r, 240, 324, s.Locked != null, "base.tool lock");

            ui.Secondary(r, 16, 364, 170, 34, "Find a spot", "base.tool snap", "search");
            ui.Secondary(r, 194, 364, 90, 34, "Reset", "base.tool reset");
            ui.Primary(r, 16, 410, 268, 44, s.Locked != null ? "Build at the kept place" : "Build here", "base.tool build", UiKit.Success, "hammer", 15);
        }

        private static string F(float v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        private static float ArgFloat(ConsoleSystem.Arg arg, int index)
        {
            float v;
            return float.TryParse(arg.GetString(index, "0"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) ? v : 0f;
        }

        // ---------- modules: a room built on its own, saved without a tool cupboard and set into any base ----------

        private const string ModulesPage = "modules", ModuleFile = "BaseManager_Modules", ModuleUi = "base.module", ModulePrefix = "Module: ";
        private const int ModuleMax = 400;            // parts
        private const float ModuleReach = 30f, ModuleTick = 0.25f;

        private class Module { public string Code; public string Kind = "other"; public BaseSave Save; }

        private class ModuleState
        {
            public string Filter = "all", Code;       // the open tab, the chosen module
            public bool ConfirmDelete, Capture;       // Capture: the next left click saves what he looks at
            public bool Beside;                       // next to the edge he looks at instead of on the tile
            public int Turn, Tile;
            public float? Want;                       // he has turned it himself: only this direction, null = the one that fits best
            public bool Locked;                       // stays where At is, moved only by the buttons
            public float Step;                        // 0 = from one place that fits to the next
            public Vector3 From;                      // where it was locked
            public string Key, Hud;                   // what the preview was made for, what the line on the screen says
            public float NextDraw;
            public Spot At;
            public List<BaseEntity> Last;             // what the last placing made
        }

        // where a module would go, and what of it
        private class Spot
        {
            public Vector3 O;
            public float Yaw;
            public BuildingBlock On;                  // its building takes the module in, null = stands alone
            public HashSet<int> Skip = new HashSet<int>();                          // already there
            public Dictionary<int, string> Swap = new Dictionary<int, string>();    // foundation without ground -> floor
            public HashSet<int> Bad = new HashSet<int>(), Keep = new HashSet<int>();       // Keep: green, also what hangs on another part
            public string Why, How;
            public int Out;                           // so many things in the way are left out
        }

        private static readonly string[][] ModuleKinds =
        {
            new[] { "all", "ALL" }, new[] { "tc", "TC" }, new[] { "loot", "LOOT ROOM" }, new[] { "bunker", "BUNKER" }, new[] { "shell", "SHELL" }, new[] { "external", "EXTERNAL" }, new[] { "other", "OTHER" }
        };

        private Dictionary<ulong, List<Module>> _modules = new Dictionary<ulong, List<Module>>();
        private readonly Dictionary<ulong, ModuleState> _moduleStates = new Dictionary<ulong, ModuleState>();

        private List<Module> ModulesOf(ulong id)
        {
            List<Module> list;
            if (!_modules.TryGetValue(id, out list)) _modules[id] = list = new List<Module>();
            return list;
        }

        private ModuleState ModuleStateOf(BasePlayer player)
        {
            ModuleState s;
            if (!_moduleStates.TryGetValue(player.userID, out s)) _moduleStates[player.userID] = s = new ModuleState();
            return s;
        }

        private bool CanModule(BasePlayer player) => CanUse(player) && RoomOf(player.userID) == 0;

        private void OpenModules(BasePlayer player)
        {
            if (!CanModule(player)) { UiKit.Toast(player, "Modules work on build islands", "triangle-alert", UiKit.Warn); return; }
            ShowModules(player, ModulesOf(player.userID), ModuleStateOf(player));
        }

        private void ShowModules(BasePlayer player, List<Module> list, ModuleState s) =>
            UiKit.ShowBuild(player, ModulesPage, false, true, ui => DrawModules(ui, player, list, s));

        private void DrawModules(UiKit.Ui ui, BasePlayer player, List<Module> all, ModuleState s)
        {
            string bar = ui.Panel(ui.Root, 0, 0, UiKit.BoardW, 40, ui.T.Window);
            ui.Outline(bar, 0, 0, UiKit.BoardW, 40, ui.T.Edge, 0);
            float at = 7f;
            foreach (var kind in ModuleKinds)
            {
                bool on = s.Filter == kind[0];
                float w = UiKit.Ui.Width(kind[1], 13) * 0.86f + 22f;
                string t = on ? ui.Panel(bar, at, 6, w, 28, UiKit.White) : ui.Tap(bar, at, 6, w, 28, "base.ui module filter " + kind[0], ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 0);
                ui.Text(t, 0, 0, w, 28, kind[1], 13, on ? UiKit.Hex("#111113") : ui.T.Muted, TextAnchor.MiddleCenter, UiKit.Strong);
                at += w + 4f;
            }
            ui.Secondary(bar, 556, 6, 146, 28, "MODULE BROWSER", "base.ui browse show modules", "users", 13);
            ui.Text(bar, 706, 6, 134, 28, "ADD WITH A CODE", 13, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);
            ui.Field(bar, 850, 6, 170, 28, "", "base.ui module code", 8);
            ui.Secondary(bar, 1033, 6, 160, 28, "CREATE MODULE", "base.ui module create", "plus", 13);

            var list = all.Where(m => s.Filter == "all" || m.Kind == s.Filter).OrderByDescending(m => SavedAt(m.Save), StringComparer.Ordinal).ToList();
            if (list.Count == 0)
            {
                ui.Text(ui.Root, 0, 216, 880, 32, all.Count == 0 ? "NO MODULES YET" : "NONE OF THIS KIND", 22, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
                ui.Text(ui.Root, 0, 250, 880, 24, "Build a room once, save it with Create module, and place it in any base you make.", 14, ui.T.Text, TextAnchor.MiddleCenter);
            }
            else
            {
                const float w4 = 212f, pic = w4 / ViewShare, h = pic + 48f;
                string grid = ui.Scroll(0, 48, 882, UiKit.BoardPage - 48, (list.Count + 3) / 4 * (h + 8f) - 8f);
                for (int i = 0; i < list.Count; i++)
                {
                    var m = list[i];
                    bool on = m.Code == s.Code;
                    string tile = ui.Tap(grid, i % 4 * (w4 + 8f), i / 4 * (h + 8f), w4, h, "base.ui module select " + m.Code, ui.T.Quiet, ui.T.CardHover, ui.T.CardPressed, 0);
                    ModulePicture(ui, tile, player, m.Save, w4, 0);
                    ui.Text(tile, 10, pic + 5, 134, 20, m.Save.Name, 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(tile, 140, pic + 5, 62, 20, PartsOf(m.Save).ToString("N0"), 14, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
                    ui.Text(tile, 10, pic + 24, 134, 16, KindName(m.Kind), 11, ui.T.Muted);
                    ui.Text(tile, 140, pic + 24, 62, 16, "entities", 11, ui.T.Muted, TextAnchor.MiddleRight);
                    ui.Outline(tile, 0, 0, w4, h, on ? ui.T.Accent : ui.T.Edge, 0, on ? 2 : 1);
                }
            }

            const float w0 = 310f;
            var sel = all.FirstOrDefault(m => m.Code == s.Code);
            if (sel == null)
            {
                string how = ui.Strip(ui.Root, UiKit.BoardW - w0, 48, w0, 268, "How it works");
                string[][] steps =
                {
                    new[] { "Build the part on its own", "On foundations, no tool cupboard needed." },
                    new[] { "Click Create module", "Look at the part and left click. Boxes keep what is in them." },
                    new[] { "Place it anywhere", "On a foundation or floor, beside one, or free on the ground." },
                    new[] { "Turn it until it fits", "R turns, E holds it so you can move it tile by tile." }
                };
                for (int i = 0; i < steps.Length; i++)
                {
                    ui.Text(how, 12, 36 + i * 56, 18, 20, (i + 1).ToString(), 15, ui.T.Accent, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(how, 34, 36 + i * 56, w0 - 44, 20, steps[i][0], 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                    ui.Text(how, 34, 56 + i * 56, w0 - 44, 30, steps[i][1], 12, ui.T.Muted, TextAnchor.UpperLeft);
                }
                if (s.Last != null) ui.Danger(ui.Root, UiKit.BoardW - w0, 324, w0, 32, "UNDO LAST PLACEMENT", "base.ui module undo", "rotate-ccw");
                return;
            }

            float ph = w0 / ViewShare, y = 28 + ph;
            string card = ui.Panel(ui.Root, UiKit.BoardW - w0, 48, w0, UiKit.BoardPage - 48, ui.T.Window);
            ModulePicture(ui, card, player, sel.Save, w0, 28);
            ui.Text(ui.Panel(card, 0, 0, 212, 28, ui.T.Accent), 10, 0, 198, 28, sel.Save.Name, 15, UiKit.Hex("#160A02"), TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(card, 214, 0, 88, 28, PartsOf(sel.Save).ToString("N0") + " entities", 12, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
            ui.Danger(card, w0 - 38, y - 36, 28, 28, null, "base.ui module delete", "trash-2", 12);
            ui.Field(card, 12, y + 8, 180, 28, sel.Save.Name, "base.ui module rename", 24);
            ui.Text(card, 198, y + 8, 100, 28, "Code <color=#FF6B12>" + sel.Code + "</color>", 13, ui.T.Muted, TextAnchor.MiddleRight, UiKit.Strong);
            for (int i = 1; i < ModuleKinds.Length; i++)
            {
                string cell = ui.Pick(card, 12 + (i - 1) % 3 * 96f, y + 44 + (i - 1) / 3 * 28, 93, 25, sel.Kind == ModuleKinds[i][0], "base.ui module kind " + ModuleKinds[i][0]);
                ui.Text(cell, 0, 0, 93, 25, ModuleKinds[i][1], 11, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            }
            y += 106;
            ui.Outline(card, 0, 0, w0, UiKit.BoardPage - 48, ui.T.Edge, 0);
            if (s.ConfirmDelete)
            {
                ui.Text(card, 12, y, w0 - 24, 24, "Delete \"" + sel.Save.Name + "\" for good?", 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Primary(card, 12, y + 30, 140, 32, "DELETE", "base.ui module deleteyes", UiKit.Pvp);
                ui.Secondary(card, 158, y + 30, 140, 32, "KEEP", "base.ui module deleteno");
                return;
            }
            ui.Primary(card, 12, y, w0 - 24, 38, "PLACE MODULE", "base.ui module place", ui.T.Accent, null, 17);
            ui.Secondary(card, 12, y + 44, w0 - 24, 28, "UNDO LAST PLACEMENT", s.Last != null ? "base.ui module undo" : null, "rotate-ccw", 12);
            if (sel.Save.From != null) ui.Text(card, 12, y + 78, w0 - 24, 28, "By " + UiKit.Plain(sel.Save.Author ?? "somebody"), 12, ui.T.Muted, TextAnchor.MiddleCenter);
            else ui.Secondary(card, 12, y + 78, w0 - 24, 28, sel.Save.Public ? "PUBLISHED, TAKE IT BACK" : "PUBLISH IN THE MODULE BROWSER", "base.ui module publish", "users", 12);
        }

        // no photos here: those belong to bases, by name
        private void ModulePicture(UiKit.Ui ui, string card, BasePlayer player, BaseSave b, float w, float y)
        {
            float h = w / ViewShare;
            uint crc = ViewCrc(player, b);
            if (crc != 0) ui.Photo(card, crc, 0, y, w, h, 0);
            else ui.Icon(ui.Panel(card, 0, y, w, h, ui.T.Card), "box", w / 2f - 14, h / 2f - 14, 28, ui.T.Faint);
        }

        private static string KindName(string kind) => kind == "tc" ? "TC" : ModuleKinds.Where(k => k[0] == kind).Select(k => k[1].Substring(0, 1) + k[1].Substring(1).ToLowerInvariant()).FirstOrDefault() ?? "Other";

        private void ModuleAction(BasePlayer player, string action, ConsoleSystem.Arg arg)
        {
            if (!CanModule(player)) return;
            var s = ModuleStateOf(player);
            var list = ModulesOf(player.userID);
            var m = list.FirstOrDefault(x => x.Code == s.Code);
            s.ConfirmDelete = action == "delete";
            switch (action)
            {
                case "filter": s.Filter = arg.GetString(2, "all"); break;
                case "select": s.Code = s.Code == arg.GetString(2, "") ? null : arg.GetString(2, ""); break;
                case "kind": if (m != null && ModuleKinds.Any(k => k[0] == arg.GetString(2, ""))) { m.Kind = arg.GetString(2, ""); m.Save.Tags = KindTags(m); WriteSafe(ModuleFile, _modules); SyncChanged(player); } break;
                case "publish":
                    if (m == null || m.Save.From != null) return;
                    Publish(player, m, !m.Save.Public);
                    UiKit.Toast(player, m.Save.Public ? "Published, everybody finds it in the module browser" : "Only you have it now", "circle-check", UiKit.Success);
                    break;
                case "rename":
                {
                    string name = CleanName(Typed(arg, 2));
                    if (m == null || name == m.Save.Name) return;
                    if (!ValidName(name) || list.Any(x => x.Save.Name == name)) { UiKit.Toast(player, "Type another name", "triangle-alert", UiKit.Warn); break; }
                    m.Save.Name = name;
                    InvalidateCaches(m.Save);
                    WriteSafe(ModuleFile, _modules);
                    SyncChanged(player);
                    break;
                }
                case "code":
                {
                    string code = Typed(arg, 2).Trim().ToUpperInvariant();
                    if (code == "") return;
                    ulong owner = _modules.FirstOrDefault(p => p.Value.Any(x => x.Code == code)).Key;
                    var found = owner == 0 ? null : ModulesOf(owner).First(x => x.Code == code);
                    if (found == null) { UiKit.Toast(player, "No module with this code on the server", "triangle-alert", UiKit.Warn); break; }
                    if (owner != player.userID && !SteamReady(player)) return;
                    s.Code = TakeModule(player, owner, found).Code;
                    break;
                }
                case "create":
                    s.Capture = true;
                    UiKit.Close(player);
                    ModuleHud(player, s, "<b>Create module</b>   Look at the part you built and <b>LEFT CLICK</b>.   RIGHT CLICK stops.");
                    return;
                case "place":
                    if (m != null) GiveModule(player, m, s);
                    return;
                case "undo": UndoModule(player, s); break;
                case "deleteyes":
                    if (m != null) { list.Remove(m); DropVotes(player.userID + "|" + ModuleId(m)); InvalidateCaches(m.Save); WriteSafe(ModuleFile, _modules); }
                    s.Code = null;
                    break;
            }
            OpenModules(player);
        }

        private static List<string> KindTags(Module m) => new List<string> { TagOf(KindName(m.Kind)) };

        private void Publish(BasePlayer player, Module m, bool on)
        {
            m.Save.Public = on;
            m.Save.Author = player.displayName;
            m.Save.Tags = KindTags(m);
            WriteSafe(ModuleFile, _modules);
        }

        private void AddModule(ulong owner, Module m)
        {
            do
            {
                m.Code = "";
                while (m.Code.Length < 5) m.Code += "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"[UnityEngine.Random.Range(0, 32)];
            } while (_modules.Values.Any(l => l.Any(x => x.Code == m.Code)));
            var list = ModulesOf(owner);
            string name = m.Save.Name;
            for (int n = 2; list.Any(x => x.Save.Name == m.Save.Name); n++) m.Save.Name = name + "-" + n;
            list.Add(m);
            WriteSafe(ModuleFile, _modules);
        }

        // ---------- saving one ----------

        private void CaptureModule(BasePlayer player, ModuleState s)
        {
            RaycastHit hit;
            var aimed = Physics.Raycast(player.eyes.HeadRay(), out hit, ModuleReach, LayerMask.GetMask("Construction", "Deployed"), QueryTriggerInteraction.Ignore) ? hit.GetEntity() as DecayEntity : null;
            var building = aimed?.GetBuilding();
            if (building == null || !building.HasBuildingBlocks()) { UiKit.Toast(player, "Look at a building part", "triangle-alert", UiKit.Warn); return; }
            string error;
            var m = MakeModule(player, building, TeamOf(player.userID), out error);
            if (m == null) { UiKit.Toast(player, error, "triangle-alert", UiKit.Warn); return; }
            s.Capture = false;
            ModuleHud(player, s, null);
            AddModule(player.userID, m);
            SyncChanged(player);
            s.Code = m.Code;
            s.Filter = "all";
            OpenModules(player);
            UiKit.Toast(player, "Module saved: " + PartsOf(m.Save) + " parts", "circle-check", UiKit.Success);
        }

        private Module MakeModule(BasePlayer player, BuildingManager.Building building, HashSet<ulong> owners, out string error)
        {
            error = null;
            var parts = new HashSet<BaseEntity>();
            foreach (var e in building.buildingBlocks) if (Savable(e)) parts.Add(e);
            foreach (var e in building.decayEntities) if (Savable(e)) parts.Add(e);
            if (parts.Count > ModuleMax) { error = "More than " + ModuleMax + " parts. Build the module on its own, apart from the base"; return null; }
            var feet = parts.Where(e => IsFoundation(e as BuildingBlock)).ToList();
            if (feet.Count == 0) { error = "A module needs at least one foundation"; return null; }
            // what belongs to no building: high walls, barricades, a refinery
            var near = new List<BaseEntity>();
            foreach (var foot in feet)
            {
                near.Clear();
                Vis.Entities(foot.transform.position, 4.5f, near);
                foreach (var e in near)
                {
                    if (parts.Contains(e) || !owners.Contains(e.OwnerID) || e.GetParentEntity() != null || !Savable(e)) continue;
                    var other = (e as DecayEntity)?.GetBuilding();
                    if (other == null || !other.HasBuildingBlocks()) parts.Add(e);
                }
            }
            var b = new BaseSave { Name = "module", Quick = true };
            try
            {
                if (SavePhase(player, new Session { Base = b, Only = parts, Backup = true }, "Module", true, true, true) != Saved.Done) { error = "Nothing was saved"; return null; }
            }
            catch (Exception e) { PrintWarning("Module not saved: " + e); error = "Nothing was saved"; return null; }
            b.Phases[0].Open = false;
            int boxes = parts.Count(e => e is BoxStorage || e is Locker);
            string kind = parts.Any(e => e is BuildingPrivlidge) ? "tc" : boxes >= 2 ? "loot" : parts.All(e => e is BuildingBlock || e is Door || e is BaseLock) ? "shell" : "other";
            return new Module { Kind = kind, Save = b };
        }

        // ---------- where it goes ----------

        private void GiveModule(BasePlayer player, Module m, ModuleState s)
        {
            var item = ItemManager.CreateByName(ToolItem, 1);
            if (item == null) return;
            item.name = ModulePrefix + m.Save.Name + "  " + m.Code;
            item.MarkDirty();
            foreach (var old in player.inventory.containerMain.itemList.Concat(player.inventory.containerBelt.itemList).Where(IsModuleTool).ToList()) { old.RemoveFromContainer(); old.Remove(); }
            if (!item.MoveToContainer(player.inventory.containerBelt)) player.GiveItem(item);
            s.Capture = false;
            s.Turn = s.Tile = 0;
            s.Beside = false;
            s.Want = null;
            ModuleUnlock(player, s);
            s.Key = null;
            UiKit.Close(player);
            SendReply(player, "Module '" + m.Save.Name + "' is in your hotbar. Take it in your hand and look at a foundation, a floor or the ground.");
        }

        private static bool IsModuleTool(Item item) => item != null && item.info.shortname == ToolItem && item.name != null && item.name.StartsWith(ModulePrefix);

        private Module HeldModule(BasePlayer player)
        {
            var item = player.GetActiveItem();
            if (!IsModuleTool(item)) return null;
            string code = item.name.Substring(item.name.LastIndexOf(' ') + 1);
            return ModulesOf(player.userID).FirstOrDefault(m => m.Code == code);
        }

        // true: the click belongs to a module
        private bool ModuleInput(BasePlayer player, InputState input)
        {
            ModuleState s;
            _moduleStates.TryGetValue(player.userID, out s);
            bool left = input.WasJustPressed(BUTTON.FIRE_PRIMARY), right = input.WasJustPressed(BUTTON.FIRE_SECONDARY);
            if (s != null && s.Capture)
            {
                if (!left && !right || UiKit.PageOf(player) != null) return false;
                if (left && CanModule(player)) CaptureModule(player, s);
                else { s.Capture = false; ModuleHud(player, s, null); }
                return true;
            }
            bool turn = input.WasJustPressed(BUTTON.RELOAD), next = input.WasJustPressed(BUTTON.USE), middle = input.WasJustPressed(BUTTON.FIRE_THIRD);
            if (!left && !right && !turn && !next && !middle || !IsModuleTool(player.GetActiveItem())) return false;
            var m = HeldModule(player);
            if (m == null || !CanModule(player) || UiKit.PageOf(player) != null) return true;
            s = ModuleStateOf(player);
            if (middle) { OpenModules(player); return true; }
            if (left) { PlaceModule(player, m, s); return true; }
            if (next) { ModuleLock(player); return true; }
            if (s.Locked)
            {
                if (turn) TurnModule(player, m, s, 1);
                return true;
            }
            if (right) { s.Beside = !s.Beside; s.Turn = 0; s.Want = null; }
            else if (input.IsDown(BUTTON.SPRINT)) s.Tile++;
            else if (s.At != null && s.At.How == "BESIDE") s.Want = s.At.Yaw + 90f;
            else s.Turn++;
            s.Key = null;
            return true;
        }

        private void ModuleTickAll()
        {
            float now = Time.realtimeSinceStartup;
            foreach (var player in BasePlayer.activePlayerList)
            {
                if (player == null) continue;
                bool held = IsModuleTool(player.GetActiveItem());
                ModuleState s;
                _moduleStates.TryGetValue(player.userID, out s);
                if (s == null && !held) continue;
                if (s != null && s.Capture) { if (!CanModule(player)) { s.Capture = false; ModuleHud(player, s, null); } continue; }
                var m = held && CanModule(player) ? HeldModule(player) : null;
                if (m == null && s != null && s.Locked) ModuleUnlock(player, s);
                if (m == null) { if (s != null && s.Hud != null) ModuleHud(player, s, null); continue; }
                if (s == null) s = ModuleStateOf(player);
                if (s.Locked)
                {
                    if (Vector3.Distance(player.transform.position, s.At.O) > 60f) { ModuleUnlock(player, s); continue; }
                    if (now < s.NextDraw) continue;
                    s.NextDraw = now + 1f;
                    AsAdmin(player, () => DrawModule(player, m.Save, s.At, 1.2f));
                    continue;
                }
                RaycastHit hit;
                if (!Physics.Raycast(player.eyes.HeadRay(), out hit, ModuleReach, _groundMask | _constructionMask, QueryTriggerInteraction.Ignore))
                {
                    s.At = null; s.Key = null;
                    ModuleHud(player, s, "<b>" + m.Save.Name + "</b>   Look at a foundation, a floor or the ground");
                    continue;
                }
                var target = TargetTile(hit);
                string key = m.Code + "|" + (target != null ? target.net.ID.Value : 0) + "|" + Mathf.RoundToInt(hit.point.x * 3f) + "|" + Mathf.RoundToInt(hit.point.z * 3f) + "|" + Mathf.RoundToInt(hit.point.y * 3f) + "|" +
                    Mathf.RoundToInt(Yaw(player) / 4f) + "|" + s.Turn + "|" + s.Want + "|" + s.Tile + "|" + s.Beside;
                bool moved = key != s.Key;
                if (!moved && now < s.NextDraw) continue;
                s.Key = key;
                s.At = SpotFor(player, m.Save, s, hit, target);
                // moving: short lines; standing still: once a second, others build too
                s.NextDraw = now + (moved ? ModuleTick : 1f);
                AsAdmin(player, () => DrawModule(player, m.Save, s.At, moved ? ModuleTick * 2f : 1.2f));
                ModuleHud(player, s, "<b>" + m.Save.Name + "</b>   " + ModeText(s.At) + "\nLEFT CLICK place  ·  R turn  ·  E lock and move" + (s.At.How == "ON" ? "  ·  SHIFT + R other tile" : "") + "  ·  RIGHT CLICK " +
                    (s.Beside ? "snap" : hit.GetEntity() is BuildingBlock ? "beside" : "free") + "  ·  MIDDLE menu");
            }
        }

        private static string ModeText(Spot at) => "<color=#50e060>" + at.How + "</color>" + (at.Why != null ? "   <color=#ff5040>" + at.Why + "</color>" : at.Out > 0 ? "   <color=#ffb040>without " + at.Out + (at.Out == 1 ? " thing" : " things") + " in the way</color>" : "");

        // ---------- the preview held in its place, and moved from there ----------

        private const string ModuleLockUi = "base.module.lock";
        private static readonly float[] NudgeSteps = { 0f, 0.01f, 0.05f, 0.25f };

        // E or the button: holds the preview or lets it go. false = he has no module in his hand
        private bool ModuleLock(BasePlayer player)
        {
            var m = HeldModule(player);
            if (m == null || !CanModule(player) || UiKit.PageOf(player) != null) return false;
            var s = ModuleStateOf(player);
            if (s.Locked) { ModuleUnlock(player, s); return true; }
            if (s.At == null) { UiKit.Toast(player, "Look at a foundation, a floor or the ground"); return true; }
            s.Locked = true;
            s.From = s.At.O;
            MoveModule(player, m, s, Vector3.zero, 0f);
            return true;
        }

        private void ModuleUnlock(BasePlayer player, ModuleState s)
        {
            if (!s.Locked) return;
            s.Locked = false;
            s.At = null; s.Key = null;
            UiKit.Hide(player, ModuleLockUi);
        }

        private void MoveModule(BasePlayer player, Module m, ModuleState s, Vector3 by, float turn)
        {
            var old = s.At;
            var to = new Spot { O = old.O + by, Yaw = old.Yaw + turn, On = old.On != null && !old.On.IsDestroyed ? old.On : null, How = "LOCKED" };
            if (turn != 0f)
            {
                var mid = HeartOf(m.Save);           // around the foundation in its middle
                to.O += YawQ(old.Yaw) * mid - YawQ(to.Yaw) * mid;
            }
            ShowLocked(player, m, s, to);
        }

        // to the next place in this direction where it fits to the base, one square on if there is none
        private void StepModule(BasePlayer player, Module m, ModuleState s, Vector3 way)
        {
            var from = s.At.O;
            Spot best = null;
            float least = 99f;
            foreach (var x in Snaps(m.Save, TilesNear(from + YawQ(s.At.Yaw) * HeartOf(m.Save), RadiusOf(m.Save) + 9f), Vector3.zero, s.At.Yaw))
            {
                var by = x.O - from;
                float along = by.x * way.x + by.z * way.z, side = Mathf.Abs(by.x * way.z - by.z * way.x);
                if (Mathf.Abs(Mathf.DeltaAngle(x.Yaw, s.At.Yaw)) > 1f || along < 0.3f || along > 4.6f || side > along * 0.6f + 0.05f || along + 2f * side >= least) continue;
                least = along + 2f * side;
                best = x;
            }
            if (best == null) { MoveModule(player, m, s, way * 3f, 0f); return; }
            best.O.y = from.y;                        // the height stays, Up and Down change it
            best.How = "LOCKED";
            ShowLocked(player, m, s, best);
        }

        // by a quarter, and back onto the base if it fits there. With nothing near by 30 degrees
        private void TurnModule(BasePlayer player, Module m, ModuleState s, int n)
        {
            bool fine = s.Step > 0f;
            var heart = s.At.O + YawQ(s.At.Yaw) * HeartOf(m.Save);
            var near = TilesNear(heart, RadiusOf(m.Save) + 4f);
            float want = s.At.Yaw + n * (fine ? 5f : near.Count > 0 ? 90f : 30f);
            var snap = fine ? null : Snaps(m.Save, near, heart, want).FirstOrDefault(x => Mathf.Abs(Mathf.DeltaAngle(x.Yaw, want)) < 1f && Dist2D(x.O + YawQ(x.Yaw) * HeartOf(m.Save), heart) < 2.5f);
            if (snap == null) { MoveModule(player, m, s, Vector3.zero, want - s.At.Yaw); return; }
            snap.O.y = s.At.O.y;
            snap.How = "LOCKED";
            ShowLocked(player, m, s, snap);
        }

        private void ShowLocked(BasePlayer player, Module m, ModuleState s, Spot to)
        {
            CheckSpot(player, m.Save, to);
            s.At = to;
            s.NextDraw = Time.realtimeSinceStartup + 0.3f;
            AsAdmin(player, () => DrawModule(player, m.Save, to, 0.4f));
            ModuleHud(player, s, null);
            UiKit.Panel(player, ModuleLockUi, "Overlay", 0.5f, 0f, 0f, 150f, 560f, 128f, true, ui => DrawNudge(ui, m.Save.Name, s), true);
        }

        // the middle of the foundation that lies most in the middle
        private static Vector3 HeartOf(BaseSave b)
        {
            var feet = FeetOf(b);
            if (feet.Count == 0) return Vector3.zero;
            Quaternion rot;
            var pos = EntWorld(Vector3.zero, 0f, feet[0], b.Ents.ToDictionary(e => e.Id), out rot);
            return CentreOf(ShortOf(feet[0].Prefab), pos, rot);
        }

        private static float RadiusOf(BaseSave b)
        {
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            var heart = HeartOf(b);
            Quaternion rot;
            return FeetOf(b).Select(e => Dist2D(EntWorld(Vector3.zero, 0f, e, byEnt, out rot), heart)).DefaultIfEmpty(0f).Max() + 1.5f;
        }

        private static Vector3 MiddleOf(BaseSave b)
        {
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            Quaternion rot;
            var feet = b.Ents.Where(e => e.Parent < 0 && ShortOf(e.Prefab).StartsWith("foundation") && IsTile(ShortOf(e.Prefab))).ToList();
            var sum = Vector3.zero;
            foreach (var e in feet) { var pos = EntWorld(Vector3.zero, 0f, e, byEnt, out rot); sum += CentreOf(ShortOf(e.Prefab), pos, rot); }
            return feet.Count == 0 ? sum : sum / feet.Count;
        }

        private static void DrawNudge(UiKit.Ui ui, string name, ModuleState s)
        {
            var moved = s.At.O - s.From;
            ui.Text(ui.Root, 12, 6, 536, 22, "<b>" + name + "</b>   " + ModeText(s.At) + "   moved " + (moved.magnitude * 100f).ToString("0") + " cm", 13, ui.T.Text);
            var ways = new[] { "Forward", "Back", "Left", "Right", "Up", "Down" };
            for (int i = 0; i < ways.Length; i++) ui.Secondary(ui.Root, 12 + i * 68, 34, 64, 36, ways[i], "module.nudge " + ways[i].ToLowerInvariant());
            ui.Secondary(ui.Root, 424, 34, 60, 36, "Turn left", "module.nudge turn -1");
            ui.Secondary(ui.Root, 488, 34, 60, 36, "Turn (R)", "module.nudge turn 1");
            for (int i = 0; i < NudgeSteps.Length; i++)
            {
                string text = NudgeSteps[i] == 0f ? "1 tile" : Mathf.RoundToInt(NudgeSteps[i] * 100f) + " cm", command = "module.nudge step " + i;
                if (s.Step == NudgeSteps[i]) ui.Primary(ui.Root, 12 + i * 68, 80, 64, 36, text, command, UiKit.Build, null, 13);
                else ui.Secondary(ui.Root, 12 + i * 68, 80, 64, 36, text, command);
            }
            ui.Secondary(ui.Root, 284, 80, 64, 36, "Reset", "module.nudge reset");
            ui.Secondary(ui.Root, 352, 80, 92, 36, "Unlock (E)", "module.nudge unlock");
            ui.Primary(ui.Root, 448, 80, 100, 36, "Place", "module.nudge place", UiKit.Build);
        }

        // forward is where he looks, along the foundation it was locked to
        [ConsoleCommand("module.nudge")]
        private void CcModuleNudge(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            var m = player == null || !CanModule(player) ? null : HeldModule(player);
            if (m == null) return;
            var s = ModuleStateOf(player);
            if (!s.Locked) return;
            string what = arg.GetString(0);
            int n = arg.GetInt(1);
            bool tile = s.Step == 0f && what != "up" && what != "down";
            float grid = s.At.On != null && !s.At.On.IsDestroyed ? s.At.On.transform.eulerAngles.y : s.At.Yaw;
            var ahead = YawQ(grid + Mathf.Round(Mathf.DeltaAngle(grid, Yaw(player)) / 90f) * 90f);
            var by = Vector3.zero;
            switch (what)
            {
                case "forward": by = ahead * Vector3.forward; break;
                case "back": by = ahead * Vector3.back; break;
                case "left": by = ahead * Vector3.left; break;
                case "right": by = ahead * Vector3.right; break;
                case "up": by = Vector3.up; break;
                case "down": by = Vector3.down; break;
                case "turn": TurnModule(player, m, s, n < 0 ? -1 : 1); return;
                case "step": s.Step = NudgeSteps[Mathf.Clamp(n, 0, NudgeSteps.Length - 1)]; break;
                case "reset": MoveModule(player, m, s, s.From - s.At.O, 0f); return;
                case "unlock": ModuleUnlock(player, s); return;
                case "place": PlaceModule(player, m, s); return;
                default: return;
            }
            if (tile && by != Vector3.zero) StepModule(player, m, s, by);
            else MoveModule(player, m, s, by * (s.Step == 0f ? 3f : s.Step), 0f);       // a storey is 3 m
        }

        private static void ModuleHud(BasePlayer player, ModuleState s, string text)
        {
            if (s.Hud == text) return;
            s.Hud = text;
            if (text == null) UiKit.Hide(player, ModuleUi);
            else UiKit.Panel(player, ModuleUi, "Hud", 0.5f, 0f, 0, 168, 640, 46, false, ui =>
            {
                var lines = text.Split('\n');         // a text of its own for each: the game shows \n as two letters here
                for (int i = 0; i < lines.Length; i++) ui.Text(ui.Root, 8, lines.Length == 1 ? 13 : 3 + i * 20, 624, 20, lines[i], 12, ui.T.Text, TextAnchor.MiddleCenter);
            }, true);
        }

        private static bool IsTile(string shortName) => shortName == "foundation" || shortName == "foundation.triangle" || shortName == "floor" || shortName == "floor.triangle";
        private static string ShortOf(string prefab) => System.IO.Path.GetFileNameWithoutExtension(prefab);

        // the foundation or floor he means: the one he looks at, below the wall he looks at, or beside the ground he looks at
        private BuildingBlock TargetTile(RaycastHit hit)
        {
            var block = hit.GetEntity() as BuildingBlock;
            if (block != null && IsTile(block.ShortPrefabName)) return block;
            var near = new List<BuildingBlock>();
            float least = block != null ? 2.6f : 3.2f;
            Vis.Entities(hit.point, 5f, near, _constructionMask);
            BuildingBlock best = null;
            foreach (var b in near)
            {
                if (b == null || b.IsDestroyed || !IsTile(b.ShortPrefabName)) continue;
                float up = hit.point.y - b.transform.position.y;
                if (block != null ? up < -0.3f || up > 3.2f : Mathf.Abs(up) > 3f) continue;
                float d = Dist2D(CentreOf(b.ShortPrefabName, b.transform.position, b.transform.rotation), hit.point) + (block != null ? 0f : Mathf.Abs(up) * 0.2f);
                if (d < least) { least = d; best = b; }
            }
            return best;
        }

        // on a building: on the tile or beside it. On the ground next to one: beside it or free
        private Spot SpotFor(BasePlayer player, BaseSave b, ModuleState s, RaycastHit hit, BuildingBlock target)
        {
            bool ground = !(hit.GetEntity() is BuildingBlock);
            Spot spot = null;
            if (ground ? !s.Beside : s.Beside && target != null)
            {
                // to the edges of the base, as close as it gets to where he looks
                var aim = hit.point;
                List<BuildingBlock> tiles;
                if (ground) tiles = TilesNear(aim, RadiusOf(b) + SnapReach + 3f).Where(x => Mathf.Abs(x.transform.position.y - aim.y) < 3f).ToList();
                else { aim = NextTo(target, aim); tiles = TilesNear(aim, 9f).Where(x => Mathf.Abs(x.transform.position.y - target.transform.position.y) < 0.5f).ToList(); }
                spot = BestSnap(player, b, tiles, aim, s.Want, ground ? SnapReach : 99f);
            }
            if (spot != null) return spot;
            spot = FindSpot(b, ground || s.Beside ? null : target, hit.point, Yaw(player), s.Turn, s.Tile);
            CheckSpot(player, b, spot);
            return spot;
        }

        // ---------- snapping: an outer edge of the module against a free edge of the base ----------

        private const float SnapReach = 6f;           // so far from where he looks the module may jump to the base, beyond that it stands free

        private List<BuildingBlock> TilesNear(Vector3 at, float radius)
        {
            var near = new List<BuildingBlock>();
            Vis.Entities(at, radius, near, _constructionMask);
            return near.Where(x => x != null && !x.IsDestroyed && IsTile(x.ShortPrefabName)).Distinct().ToList();
        }

        // the middle of the place beside this tile, at the edge he looks at
        private static Vector3 NextTo(BuildingBlock tile, Vector3 aim)
        {
            var edge = EdgesOf(tile.ShortPrefabName, tile.transform.position, tile.transform.rotation).OrderBy(x => Dist2D(x.Mid, aim)).First();
            return edge.Mid + edge.Out * 1.5f;
        }

        private Spot BestSnap(BasePlayer player, BaseSave b, List<BuildingBlock> tiles, Vector3 aim, float? want, float reach)
        {
            var heart = HeartOf(b);
            Spot first = null;
            foreach (var x in Snaps(b, tiles, aim, want).TakeWhile(x => Dist2D(x.O + YawQ(x.Yaw) * heart, aim) <= reach + 4f).Where(x => Dist2D(x.O + YawQ(x.Yaw) * heart, aim) <= reach).Take(6))
            {
                CheckSpot(player, b, x);
                if (x.Why == null) return x;
                if (first == null) first = x;
            }
            return first;
        }

        // Every way to join the module to these tiles, the best first: the foundation in its middle close to aim, reaching away
        // from the base. want = only this direction, or the nearest to it that there is
        private static List<Spot> Snaps(BaseSave b, List<BuildingBlock> tiles, Vector3 aim, float? want)
        {
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            Quaternion rot;
            var centres = new List<Vector3>();
            var mine = new List<Edge>();
            float? grid = null;                       // how the squares of the module lie
            foreach (var e in FeetOf(b))
            {
                var pos = EntWorld(Vector3.zero, 0f, e, byEnt, out rot);
                if (grid == null && ShortOf(e.Prefab) == "foundation") grid = rot.eulerAngles.y;
                centres.Add(CentreOf(ShortOf(e.Prefab), pos, rot));
                mine.AddRange(EdgesOf(ShortOf(e.Prefab), pos, rot));
            }
            var list = new List<KeyValuePair<float, Spot>>();
            if (centres.Count == 0) return new List<Spot>();
            mine = mine.Where(x => mine.Count(y => (x.Mid - y.Mid).sqrMagnitude < 0.04f) == 1).ToList();
            var parts = b.Ents.Where(e => e.Parent < 0).Select(e => EntWorld(Vector3.zero, 0f, e, byEnt, out rot)).ToList();
            var middle = parts.Aggregate(Vector3.zero, (a, p) => a + p) / parts.Count;
            var there = tiles.Select(x => CentreOf(x.ShortPrefabName, x.transform.position, x.transform.rotation)).ToList();
            var edges = tiles.SelectMany(x => EdgesOf(x.ShortPrefabName, x.transform.position, x.transform.rotation).Select(y => new KeyValuePair<BuildingBlock, Edge>(x, y))).ToList();
            foreach (var x in edges)
            {
                var edge = x.Value;
                if (edges.Count(y => (y.Value.Mid - edge.Mid).sqrMagnitude < 0.04f) > 1) continue;
                foreach (var own in mine)
                {
                    float yaw = Heading(-edge.Out) - Heading(own.Out);
                    float off = want == null ? 0f : Mathf.Abs(Mathf.DeltaAngle(yaw, want.Value));
                    if (off > 46f) continue;
                    // squares lie straight to the squares of the base, over a triangle they would come out slanting
                    if (want == null && grid != null && !x.Key.ShortPrefabName.Contains("triangle") && Mathf.Abs(Mathf.DeltaAngle(0f, 4f * (yaw + grid.Value - x.Key.transform.eulerAngles.y))) > 8f) off = 1f;
                    var turn = YawQ(yaw);
                    var o = edge.Mid - turn * own.Mid;
                    float cost = Dist2D(o + turn * centres[0], aim) + (off < 1f ? 0f : 5f + off * 0.1f) - 0.1f * Vector3.Dot(turn * (middle - own.Mid), edge.Out);
                    list.Add(new KeyValuePair<float, Spot>(cost, new Spot { O = new Vector3(o.x, x.Key.transform.position.y - (own.Mid.y), o.z), Yaw = yaw, On = x.Key, How = "BESIDE" }));
                }
            }
            // a tile of the module half inside one of the base does not fit; exactly on it is a shared one
            return list.OrderBy(p => p.Key).Select(p => p.Value).Where(s => !centres.Any(c =>
            {
                var at = s.O + YawQ(s.Yaw) * c;
                return there.Any(t => Mathf.Abs(t.y - at.y) < 1f && Dist2D(t, at) > 0.2f && Dist2D(t, at) < 1.4f);
            })).ToList();
        }

        private static List<Vector3> CornersAt(string shortName, Vector3 pos, Quaternion rot)
        {
            var flat = FloorCorners(shortName);
            var list = new List<Vector3>();
            for (int i = 0; flat != null && i < flat.Length; i += 2) list.Add(pos + rot * new Vector3(flat[i], 0f, flat[i + 1]));
            return list;
        }

        private static Vector3 CentreOf(string shortName, Vector3 pos, Quaternion rot)
        {
            var c = CornersAt(shortName, pos, rot);
            return c.Count == 0 ? pos : c.Aggregate(Vector3.zero, (a, b) => a + b) / c.Count;
        }

        private struct Edge { public Vector3 Mid, Out; }

        private static IEnumerable<Edge> EdgesOf(string shortName, Vector3 pos, Quaternion rot)
        {
            var c = CornersAt(shortName, pos, rot);
            var centre = CentreOf(shortName, pos, rot);
            for (int i = 0; i < c.Count; i++)
            {
                var mid = (c[i] + c[(i + 1) % c.Count]) / 2f;
                yield return new Edge { Mid = mid, Out = new Vector3(mid.x - centre.x, 0f, mid.z - centre.z).normalized };
            }
        }

        private static float Heading(Vector3 v) => Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg;
        private static int Wrap(int i, int n) => (i % n + n) % n;

        // the foundations of a module, the one in its middle first
        private static List<Ent> FeetOf(BaseSave b)
        {
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            var mid = MiddleOf(b);
            Quaternion rot;
            return b.Ents.Where(e => e.Parent < 0 && ShortOf(e.Prefab).StartsWith("foundation") && IsTile(ShortOf(e.Prefab)))
                .OrderBy(e => { var pos = EntWorld(Vector3.zero, 0f, e, byEnt, out rot); return Mathf.Round(Dist2D(CentreOf(ShortOf(e.Prefab), pos, rot), mid) * 10f); }).ToList();
        }

        private static Spot FindSpot(BaseSave b, BuildingBlock target, Vector3 aim, float view, int turn, int tile)
        {
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            Quaternion rot;
            var feet = b.Ents.Where(e => e.Parent < 0 && ShortOf(e.Prefab).StartsWith("foundation") && IsTile(ShortOf(e.Prefab))).ToList();
            var spot = new Spot { On = target };
            if (target != null)
            {
                string shape = target.ShortPrefabName;
                Vector3 at = target.transform.position;
                bool tri = shape.Contains("triangle");
                var same = feet.Where(e => ShortOf(e.Prefab).Contains("triangle") == tri).ToList();
                if (same.Count > 0)
                {
                    // one tile of the module comes to lie on the target, turned by a quarter or a third
                    var e = same[Wrap(tile, same.Count)];
                    string own = ShortOf(e.Prefab);
                    int sides = tri ? 3 : 4;
                    var pos = EntWorld(Vector3.zero, 0f, e, byEnt, out rot);
                    float want = target.transform.eulerAngles.y + Wrap(turn, sides) * 360f / sides;
                    spot.Yaw = want - rot.eulerAngles.y;
                    spot.O = CentreOf(shape, at, target.transform.rotation) - YawQ(spot.Yaw) * CentreOf(own, pos, rot);
                    spot.O.y = at.y - pos.y;
                    spot.How = "ON";
                    return spot;
                }
            }
            spot.On = null;
            spot.How = "FREE";
            spot.Yaw = Mathf.Round(view / 5f) * 5f + turn * 30f;
            var middle = Vector3.zero;
            foreach (var e in feet) middle += CentreOf(ShortOf(e.Prefab), EntWorld(Vector3.zero, 0f, e, byEnt, out rot), rot) / feet.Count;
            spot.O = aim - YawQ(spot.Yaw) * middle;
            spot.O.y = aim.y;
            return spot;
        }

        // what is there already, what has no ground, what is in the way
        private void CheckSpot(BasePlayer player, BaseSave b, Spot spot)
        {
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            var roots = b.Ents.Where(e => e.Parent < 0).ToList();
            var pose = new Dictionary<int, KeyValuePair<Vector3, Quaternion>>();
            Quaternion rot;
            Action measure = () => { foreach (var e in roots) { var p = EntWorld(spot.O, spot.Yaw, e, byEnt, out rot); pose[e.Id] = new KeyValuePair<Vector3, Quaternion>(p, rot); } };
            measure();
            if (spot.How == "FREE")
            {
                // as low as it can stand without ground on top of a foundation
                float lift = float.MinValue;
                foreach (var e in roots.Where(e => IsTile(ShortOf(e.Prefab)) && ShortOf(e.Prefab).StartsWith("foundation")))
                    foreach (var c in CornersAt(ShortOf(e.Prefab), pose[e.Id].Key, pose[e.Id].Value)) lift = Mathf.Max(lift, GroundAt(c) + 0.1f - c.y);
                if (lift > float.MinValue) { spot.O.y += lift; measure(); }
            }
            Action<Ent, string> bad = (e, why) => { spot.Bad.Add(e.Id); if (spot.Why == null) spot.Why = why; };

            var centre = pose.Values.Aggregate(Vector3.zero, (a, p) => a + p.Key) / Mathf.Max(1, pose.Count);
            var near = new List<BuildingBlock>();
            Vis.Entities(centre, pose.Values.Max(p => Vector3.Distance(p.Key, centre)) + 4f, near, _constructionMask);
            near.RemoveAll(x => x == null || x.IsDestroyed);
            string outside = Lobby?.Call("BasePlaceError", player, pose.Values.Select(p => p.Key).ToList()) as string;
            if (outside != null) spot.Why = outside;
            bool hasTc = spot.On != null && spot.On.GetBuilding()?.GetDominatingBuildingPrivilege() != null;
            var filled = new List<KeyValuePair<Vector3, bool>>();       // shared walls and frames, and whether they are the same part as in the module
            var shared = new HashSet<BaseEntity>();       // stands there as in the module: what touches it in the module may touch it here
            foreach (var e in roots)
            {
                string name = ShortOf(e.Prefab);
                bool block = e.Prefab.Contains("/building core/");
                Vector3 at = pose[e.Id].Key;
                if (hasTc && e.Prefab.Contains("cupboard.tool")) { spot.Skip.Add(e.Id); continue; }
                if (!block) continue;
                bool floor = FloorCorners(name) != null, wall = name.StartsWith("wall");
                var mid = floor ? CentreOf(name, at, pose[e.Id].Value) : at;
                var there = !floor && !wall ? null : near.FirstOrDefault(x => floor
                    ? FloorCorners(x.ShortPrefabName) != null && (CentreOf(x.ShortPrefabName, x.transform.position, x.transform.rotation) - mid).sqrMagnitude < 0.09f
                    : x.ShortPrefabName.StartsWith("wall") && (x.transform.position - at).sqrMagnitude < 0.09f && Mathf.Abs(Mathf.DeltaAngle(0f, 2f * (x.transform.eulerAngles.y - pose[e.Id].Value.eulerAngles.y))) < 20f);
                if (there != null)
                {
                    spot.Skip.Add(e.Id);
                    if (floor || there.ShortPrefabName == name) shared.Add(there);
                    if (wall || name.Contains("frame")) filled.Add(new KeyValuePair<Vector3, bool>(mid, there.ShortPrefabName == name));
                    continue;
                }
                if (!name.StartsWith("foundation") || !IsTile(name)) continue;
                var ground = CornersAt(name, at, pose[e.Id].Value).Concat(new[] { mid }).Select(GroundAt).ToArray();
                float top = at.y + e.Top;
                if (FootLevels.Supports(ground, top) > 0)
                {
                    if (spot.On == null) bad(e, "No ground under it");
                    else spot.Swap[e.Id] = e.Prefab.Replace("foundation.triangle", "floor.triangle").Replace("foundation", "floor");
                }
                else if (FootLevels.Buried(ground, top) > 0.5f) bad(e, "In the ground");
            }
            foreach (var e in roots)
            {
                if (spot.Skip.Contains(e.Id)) continue;
                string prefab;
                if (!spot.Swap.TryGetValue(e.Id, out prefab)) prefab = e.Prefab;
                string name = ShortOf(prefab);
                Vector3 at = pose[e.Id].Key;
                bool hit = InTheWay(prefab, at, pose[e.Id].Value, shared);
                if (!prefab.Contains("/building core/") && (name.Contains("door") || name.Contains("window") || name.Contains("shutter") || name.Contains("frame") || name.Contains("hatch") || name.Contains("grill")))
                {
                    // the part for a doorway that is already there: only into the same kind of doorway, and only an empty one
                    var hole = filled.Where(f => Dist2D(f.Key, at) < 1f && Mathf.Abs(f.Key.y - at.y) < 1.6f).ToList();
                    if (hole.Count > 0) { if (hit || !hole.Any(f => f.Value)) spot.Skip.Add(e.Id); continue; }
                }
                if (!hit) continue;
                if (prefab.Contains("/building core/")) bad(e, "Something is in the way");
                else { spot.Skip.Add(e.Id); spot.Out++; }        // the rest of the module still goes there
            }
            if (spot.Why == null && roots.All(e => spot.Skip.Contains(e.Id))) spot.Why = "All of it stands here already";
        }

        // a box a bit smaller than the part: what only touches is not in the way
        private bool InTheWay(string prefab, Vector3 pos, Quaternion rot, HashSet<BaseEntity> shared)
        {
            var ent = GameManager.server.FindPrefab(prefab)?.GetComponent<BaseEntity>();
            if (ent == null) return false;
            var size = ent.bounds.extents;
            bool block = ent is BuildingBlock;
            for (int i = 0; i < 3; i++) size[i] = Mathf.Max(0.03f, block ? size[i] - 0.35f : size[i] * 0.6f);
            var middle = ent.bounds.center;
            if (block && FloorCorners(ent.ShortPrefabName) != null && ent.ShortPrefabName.Contains("triangle"))
            {
                // the box around a triangle reaches into its neighbours: a smaller one in its middle
                middle.x = 0f; middle.z = 0.866f;
                size.x = size.z = 0.55f;
            }
            foreach (var c in Physics.OverlapBox(pos + rot * middle, size, rot, LayerMask.GetMask("Construction", "Deployed"), QueryTriggerInteraction.Ignore))
            {
                var e = c.ToBaseEntity();
                if (e != null && !e.IsDestroyed && !shared.Contains(e)) return true;
            }
            return false;
        }

        private static void DrawModule(BasePlayer player, BaseSave b, Spot spot, float duration)
        {
            var byEnt = b.Ents.ToDictionary(e => e.Id);
            var drawn = new HashSet<Vector3Int>();
            int left = 240;                           // lines, each is a message to the client
            foreach (var e in b.Ents.OrderBy(e => spot.Bad.Contains(e.Id) ? 0 : e.Prefab.Contains("/building core/") ? 1 : 2))
            {
                if (e.Parent >= 0 && !spot.Bad.Contains(e.Id) && !spot.Keep.Contains(e.Id) || spot.Skip.Contains(e.Id)) continue;
                Quaternion rot;
                var pos = EntWorld(spot.O, spot.Yaw, e, byEnt, out rot);
                string name = ShortOf(e.Prefab);
                var c = CornersAt(name, pos, rot);
                if (c.Count == 0 && name.StartsWith("wall") && e.Prefab.Contains("/building core/"))
                {
                    float h = name.Contains("half") ? 1.5f : name.Contains("low") || name.Contains("third") ? 1f : 3f;
                    foreach (var v in new[] { new Vector3(0, 0, -1.5f), new Vector3(0, 0, 1.5f), new Vector3(0, h, 1.5f), new Vector3(0, h, -1.5f) }) c.Add(pos + rot * v);
                }
                else if (c.Count == 0)
                {
                    var ent = GameManager.server.FindPrefab(e.Prefab)?.GetComponent<BaseEntity>();
                    if (ent == null) continue;
                    Vector3 m = ent.bounds.center, x = ent.bounds.extents;
                    foreach (var v in new[] { new Vector3(-x.x, -x.y, -x.z), new Vector3(x.x, -x.y, -x.z), new Vector3(x.x, x.y, x.z), new Vector3(-x.x, x.y, x.z) }) c.Add(pos + rot * (m + v));
                }
                bool red = spot.Bad.Contains(e.Id) || spot.Why != null && spot.Bad.Count == 0, green = spot.Keep.Contains(e.Id) || e.Prefab.Contains("/building core/");
                for (int i = 0; i < c.Count && left > 0; i++)
                {
                    Vector3 p = c[i], q = c[(i + 1) % c.Count];
                    if (!drawn.Add(Vector3Int.RoundToInt((p + q) * 10f))) continue;
                    Line(player, duration, red ? Red : green ? Green : Cyan, p + Vector3.up * 0.05f, q + Vector3.up * 0.05f);
                    left--;
                }
            }
        }

        // ---------- placing ----------

        private void PlaceModule(BasePlayer player, Module m, ModuleState s)
        {
            RaycastHit hit;
            Spot spot;
            if (s.Locked) { MoveModule(player, m, s, Vector3.zero, 0f); spot = s.At; }       // looks again: something may stand there by now
            else if (Physics.Raycast(player.eyes.HeadRay(), out hit, ModuleReach, _groundMask | _constructionMask, QueryTriggerInteraction.Ignore)) spot = SpotFor(player, m.Save, s, hit, TargetTile(hit));
            else { UiKit.Toast(player, "Look at a foundation, a floor or the ground"); return; }
            string error = spot.Why;
            long mark = error == null && UndoPoint(player, "before the module '" + m.Save.Name + "'") ? UndoMark(player) : 0;
            var made = error == null ? BuildModule(player, m.Save, spot, out error) : null;
            s.Key = null;
            if (made == null) { UiKit.Toast(player, error, "triangle-alert", UiKit.Warn); return; }
            s.Last = made;
            ModuleUnlock(player, s);
            AutoTrack(player);                        // a running recording takes the new parts in
            if (IsTracking(player)) foreach (var e in made) TrackBuilt(player, e);
            if (mark != 0) AdminChatCommands?.Call("IslandStep", player, mark);
            UiKit.Toast(player, m.Save.Name + " placed", "circle-check", UiKit.Success);
        }

        private void UndoModule(BasePlayer player, ModuleState s)
        {
            if (s.Last == null) return;
            int n = 0;
            for (int i = s.Last.Count - 1; i >= 0; i--) if (s.Last[i] != null && !s.Last[i].IsDestroyed) { Vanish(s.Last[i]); n++; }
            s.Last = null;
            UiKit.Toast(player, n + " parts removed", "rotate-ccw");
        }

        private static void Vanish(BaseEntity e)
        {
            InventoryOf(e)?.Clear();                  // nothing drops
            e.Kill();
        }

        // null = nothing was left standing, error says why
        private List<BaseEntity> BuildModule(BasePlayer player, BaseSave b, Spot spot, out string error)
        {
            error = null;
            var byEnt = b.Ents.ToDictionary(e => e.Id, e =>
            {
                string prefab;
                if (!spot.Swap.TryGetValue(e.Id, out prefab)) return e;
                return new Ent { Id = e.Id, Prefab = prefab, X = e.X, Y = e.Y, Z = e.Z, RX = e.RX, RY = e.RY, RZ = e.RZ, Skin = e.Skin, Group = e.Group };
            });
            var job = new Job { Player = player, Owner = player.userID, Base = b, O = spot.O, Yaw = spot.Yaw, ByEnt = byEnt, S = new Session { Base = b }, XRay = false, Island = Builds(player), Team = TeamOf(player.userID), Code = UnityEngine.Random.Range(1000, 10000).ToString() };
            if (spot.On != null) foreach (int group in b.Ents.Select(e => e.Group).Where(g => g >= 0).Distinct()) job.Roots[group] = spot.On;
            _quiet = true;
            try
            {
                foreach (var ev in b.Events)
                {
                    Ent ent;
                    if (!byEnt.TryGetValue(ev.E, out ent) || spot.Skip.Contains(ev.E)) continue;
                    Apply(job.St, ev);
                    if (ev.T == 0) Spawn(job, ent, ev);
                }
                var made = job.Live.OrderBy(p => p.Key).Select(p => p.Value).ToList();
                Physics.SyncTransforms();
                int loose = Loose(made.OfType<StabilityEntity>().Where(e => e.GetParentEntity() == null).ToList());
                if (loose > 0 || made.Count == 0)
                {
                    for (int i = made.Count - 1; i >= 0; i--) if (made[i] != null && !made[i].IsDestroyed) { _reg.Remove(made[i].net.ID.Value); Vanish(made[i]); }
                    error = made.Count == 0 ? "Nothing could be placed" : loose + (loose == 1 ? " part would" : " parts would") + " fall down here, no stability";
                    return null;
                }
                // from here on they are like built by hand: their boxes belong to no save
                Reg reg;
                foreach (var e in made) if (_reg.TryGetValue(e.net.ID.Value, out reg)) reg.Base = null;
                foreach (var phase in b.Phases) ApplyWires(job, phase);
                if (player.IsConnected) PowerJob(job);
                TellLeft(job);
                return made;
            }
            catch (Exception e)
            {
                PrintWarning("Module not placed: " + e);
                foreach (var x in job.Live.Values.ToList()) if (x != null && !x.IsDestroyed) Vanish(x);
                error = "It could not be placed";
                return null;
            }
            finally { _quiet = false; }
        }

        // The game's own stability for parts that were just made (Spawn marks them all as standing on the ground): how many
        // blocks would fall. The values rise from nothing until nothing changes. A door a hair off its socket is held, as in Settle.
        private static int Loose(List<StabilityEntity> parts)
        {
            if (!ConVar.Server.stability) return 0;
            parts = parts.OrderBy(p => p.transform.position.y).ToList();
            foreach (var p in parts)
            {
                p.grounded = GroundedPrefab(p) || IsFoundation(p as BuildingBlock);
                p.cachedStability = p.grounded ? 1f : 0f;
                p.cachedDistanceFromGround = p.grounded ? 1 : int.MaxValue;
            }
            foreach (var p in parts) p.InitializeSupports();
            // what stands on the ground there may be so new that the game has no value for it yet
            foreach (var building in parts.Select(p => p.GetBuilding()).Where(x => x != null).Distinct().ToList())
                foreach (var e in building.decayEntities)
                {
                    var p = e as StabilityEntity;
                    if (p != null && p.grounded && p.cachedStability < 1f) { p.cachedStability = 1f; p.cachedDistanceFromGround = 1; }
                }
            bool moving = true;
            for (int pass = 0; moving && pass < 60; pass++)
            {
                moving = false;
                foreach (var p in parts)
                {
                    if (p.grounded) continue;
                    StabilityEntity by;
                    int distance = p.DistanceFromGround();
                    float value = p.SupportValue(out by);
                    if (distance == p.cachedDistanceFromGround && Mathf.Abs(value - p.cachedStability) < 0.0005f) continue;
                    p.cachedDistanceFromGround = distance;
                    p.cachedStability = value;
                    moving = true;
                }
            }
            int loose = 0;
            foreach (var p in parts)
            {
                if (!p.grounded && p.cachedStability < ConVar.Stability.collapse + 0.01f)
                {
                    if (p is BuildingBlock) { loose++; continue; }
                    p.grounded = true;
                    p.cachedStability = 1f;
                    p.cachedDistanceFromGround = 1;
                    _held.Add(p);
                }
                p.stabilityStrikes = 0;
                p.SendNetworkUpdate();
            }
            return loose;
        }

        // RCON: saves a small room and sets it on, beside and on top of others, high up where nobody is; everything is removed again
        [ConsoleCommand("module.test")]
        private void CcModuleTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var bad = new List<string>();
            int passed = 0;
            var all = new List<BaseEntity>();
            var gone = new HashSet<BaseEntity>();     // removed by the test itself
            string reason = null;
            Action<bool, string> check = (ok, what) => { if (ok) passed++; else bad.Add(what); };
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", new Vector3(0f, 895f, -60f)) as BasePlayer;
            if (bot == null) return;
            bot.enableSaving = false;
            bot.userID = 997;
            bot.UserIDString = "997";
            bot.displayName = "Module test";
            bot.Spawn();
            bot.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);
            const string core = "assets/prefabs/building core/";
            Func<string, Vector3, float, uint, BuildingBlock> put = (name, at, yaw, building) =>
            {
                var e = GameManager.server.CreateEntity(core + name + "/" + name + ".prefab", at, YawQ(yaw)) as BuildingBlock;
                e.enableSaving = false;
                e.OwnerID = bot.userID;
                e.grounded = true;
                e.Spawn();
                e.AttachToBuilding(building);
                ChangeGrade(e, BuildingGrade.Enum.Stone, 0, null);
                all.Add(e);
                return e;
            };
            // a square room: three walls, a doorway with a door, a roof, a box with 777 wood
            Func<Vector3, bool, Module> room = (at, tri) =>
            {
                uint id = BuildingManager.server.NewBuildingID();
                string kind = tri ? "foundation.triangle" : "foundation";
                var foot = put(kind, at, 20f, id);
                int side = 0;
                foreach (var edge in EdgesOf(kind, foot.transform.position, foot.transform.rotation).ToList())
                {
                    var frame = put(side == 0 ? "wall.doorway" : "wall", edge.Mid, Heading(edge.Out) - 90f, id);
                    if (side++ == 0)
                    {
                        var door = GameManager.server.CreateEntity("assets/prefabs/building/door.hinged/door.hinged.metal.prefab", frame.transform.position, frame.transform.rotation) as Door;
                        if (door != null) { door.enableSaving = false; door.OwnerID = bot.userID; door.grounded = true; door.Spawn(); door.AttachToBuilding(id); all.Add(door); }
                    }
                }
                put(tri ? "floor.triangle" : "floor", at + Vector3.up * 3f, 20f, id);
                if (!tri)
                {
                    var box = GameManager.server.CreateEntity("assets/prefabs/deployable/woodenbox/woodbox_deployed.prefab", at, YawQ(20f)) as StorageContainer;
                    box.enableSaving = false;
                    box.OwnerID = bot.userID;
                    box.Spawn();
                    box.AttachToBuilding(id);
                    box.inventory.AddItem(ItemManager.FindItemDefinition("wood"), 777);
                    all.Add(box);
                }
                Physics.SyncTransforms();
                string why;
                var m = MakeModule(bot, foot.GetBuilding(), new HashSet<ulong> { bot.userID }, out why);
                check(m != null, "capture: " + why);
                return m;
            };
            Func<Module, BuildingBlock, Vector3, bool, int, List<BaseEntity>> place = (m, on, aim, beside, turn) =>
            {
                Physics.SyncTransforms();
                var spot = beside ? BestSnap(bot, m.Save, TilesNear(aim, 9f).Where(x => Mathf.Abs(x.transform.position.y - on.transform.position.y) < 0.5f).ToList(), NextTo(on, aim), null, 99f) : FindSpot(m.Save, on, aim, 0f, turn, 0);
                if (spot == null) { reason = "no place"; return null; }
                CheckSpot(bot, m.Save, spot);
                string why = spot.Why;
                var made = why == null ? BuildModule(bot, m.Save, spot, out why) : null;
                if (made != null) foreach (var e in made) { e.enableSaving = false; all.Add(e); }
                else reason = why;
                Physics.SyncTransforms();
                return made;
            };
            Func<BuildingBlock, bool> doubled = on =>
            {
                var blocks = on.GetBuilding().buildingBlocks.Where(x => x != null && !x.IsDestroyed).ToList();
                return blocks.Any(x => blocks.Any(y => x != y && x.ShortPrefabName.StartsWith("wall") && y.ShortPrefabName.StartsWith("wall") && (x.transform.position - y.transform.position).sqrMagnitude < 0.09f));
            };
            try
            {
                var square = room(new Vector3(0f, 900f, 0f), false);
                var three = room(new Vector3(20f, 900f, 0f), true);
                if (square != null && three != null)
                {
                    check(square.Save.Ents.Any(e => e.Items != null && e.Items.Count > 0), "contents not saved");
                    for (int turn = 0; turn < 4; turn++)
                    {
                        var on = put("foundation", new Vector3(turn * 12f, 900f, 30f), 65f, BuildingManager.server.NewBuildingID());
                        var made = place(square, on, on.transform.position, false, turn);
                        check(made != null && made.OfType<BuildingBlock>().Count() == 5, "on, turn " + turn + ": " + (made == null ? reason : made.OfType<BuildingBlock>().Count() + " blocks"));
                        if (made == null) continue;
                        check(made.OfType<DecayEntity>().All(e => e.buildingID == on.buildingID), "on, turn " + turn + ": not in the building");
                        check(made.OfType<Door>().Count() == 1, "on, turn " + turn + ": door missing");
                        check(made.OfType<StorageContainer>().Any(x => x.inventory.GetAmount(ItemManager.FindItemDefinition("wood").itemid, false) == 777), "on, turn " + turn + ": box empty");
                        check(!ConVar.Server.stability || made.OfType<BuildingBlock>().All(x => !x.grounded && x.cachedStability > 0.1f), "on, turn " + turn + ": no real stability");
                        if (turn == 0)
                        {
                            // next to it there is no ground up here: refused. One on the roof, one beside that with a shared wall, one that is already there
                            var aim = EdgesOf("foundation", on.transform.position, on.transform.rotation).First().Mid;
                            check(!ConVar.Server.stability || place(square, on, aim, true, 0) == null && reason.Contains("fall"), "beside without ground: accepted");
                            var roof = made.OfType<BuildingBlock>().First(x => x.ShortPrefabName == "floor");
                            var top = place(square, roof, roof.transform.position, false, 1);
                            check(top != null && top.OfType<BuildingBlock>().Count() == 5, "on the roof: " + reason);
                            aim = EdgesOf("floor", roof.transform.position, roof.transform.rotation).First().Mid;
                            var next = place(square, roof, aim, true, 0);
                            check(next != null && next.OfType<BuildingBlock>().Count() == 5, "beside the roof: " + (next == null ? reason : next.OfType<BuildingBlock>().Count() + " blocks"));
                            check(!doubled(on), "beside the roof: shared wall doubled");
                            check(place(square, on, on.transform.position, false, 0) == null, "twice in the same place");
                        }
                    }
                    var tri = put("foundation.triangle", new Vector3(60f, 900f, 30f), 10f, BuildingManager.server.NewBuildingID());
                    for (int turn = 0; turn < 3; turn++)
                    {
                        var made = place(three, tri, tri.transform.position, false, turn);
                        check(made != null && made.OfType<BuildingBlock>().Count() == 4, "triangle, turn " + turn + ": " + (made == null ? reason : "blocks missing"));
                        if (made != null) for (int i = made.Count - 1; i >= 0; i--) { gone.Add(made[i]); Vanish(made[i]); }
                    }
                    {
                        // a triangle room beside a triangle roof: they touch along one edge, neither is in the way of the other
                        var low = place(three, tri, tri.transform.position, false, 0);
                        var roof = low?.OfType<BuildingBlock>().First(x => x.ShortPrefabName == "floor.triangle");
                        var next = roof == null ? null : place(three, roof, roof.transform.position, false, 0);
                        check(next != null, "triangle on the roof: " + reason);
                        foreach (var edge in roof == null ? new List<Edge>() : EdgesOf("floor.triangle", roof.transform.position, roof.transform.rotation).ToList())
                        {
                            next = place(three, roof, edge.Mid, true, 0);
                            check(next != null && next.OfType<BuildingBlock>().Count() == 4 && !doubled(tri), "triangle beside: " + (next == null ? reason : next.OfType<BuildingBlock>().Count() + " blocks"));
                        }
                    }
                    // on real, flat ground: free, then beside it on every side
                    Vector3? flat = null;
                    for (int i = 0; i < 4000 && flat == null; i++)
                    {
                        var p = TerrainMeta.Position + new Vector3(UnityEngine.Random.value * TerrainMeta.Size.x, 0f, UnityEngine.Random.value * TerrainMeta.Size.z);
                        var h = new[] { new Vector3(0f, 0f, 0f), new Vector3(7f, 0f, 0f), new Vector3(-7f, 0f, 0f), new Vector3(0f, 0f, 7f), new Vector3(0f, 0f, -7f), new Vector3(5f, 0f, 5f), new Vector3(-5f, 0f, -5f) }.Select(o => GroundAt(p + o)).ToArray();
                        if (h.Min() < TerrainMeta.WaterMap.GetHeight(p) + 1f || h.Max() - h.Min() > 0.15f || Physics.CheckSphere(new Vector3(p.x, h[0] + 9f, p.z), 8.5f, _constructionMask | LayerMask.GetMask("World", "Deployed"))) continue;
                        flat = new Vector3(p.x, h[0], p.z);
                    }
                    check(flat != null, "no flat ground found");
                    if (flat != null)
                    {
                        var made = place(square, null, flat.Value, false, 1);
                        check(made != null && made.OfType<BuildingBlock>().Count() == 6, "free: " + (made == null ? reason : "blocks missing"));
                        var foot = made?.OfType<BuildingBlock>().FirstOrDefault(x => x.ShortPrefabName == "foundation");
                        if (foot != null)
                            foreach (var edge in EdgesOf("foundation", foot.transform.position, foot.transform.rotation).ToList())
                            {
                                var next = place(square, foot, edge.Mid, true, 2);
                                check(next != null && next.OfType<BuildingBlock>().Count() == 5 && next.OfType<BuildingBlock>().Any(x => x.ShortPrefabName == "foundation") && !doubled(foot), "beside on the ground: " + (next == null ? reason : next.OfType<BuildingBlock>().Count() + " blocks"));
                            }
                    }
                    // the way a player does it: aim, click, tool in hand, R, E, right and left click, undo
                    {
                        var home = put("foundation", new Vector3(0f, 900f, 70f), 0f, BuildingManager.server.NewBuildingID());
                        room(new Vector3(12f, 900f, 70f), false);
                        var box = all.OfType<StorageContainer>().Last();
                        var kept = new Reg();
                        _reg[box.net.ID.Value] = kept;          // it belongs to a base that is being recorded
                        Action<Vector3, Vector3> look = (from, to) =>
                        {
                            bot.transform.position = from - bot.eyes.offset;
                            bot.eyes.bodyRotation = Quaternion.LookRotation(to - from);
                            Physics.SyncTransforms();
                        };
                        Func<BUTTON, bool> press = button => { var input = new InputState(); input.current.buttons = (int)button; return ModuleInput(bot, input); };
                        var s = ModuleStateOf(bot);
                        s.Capture = true;
                        look(new Vector3(12f, 906f, 64f), new Vector3(12f, 903f, 70f));
                        check(press(BUTTON.FIRE_PRIMARY) && ModulesOf(997).Count == 1, "click: not saved");
                        Reg now;
                        check(_reg.TryGetValue(box.net.ID.Value, out now) && now == kept, "click: took the box out of its base");
                        _reg.Remove(box.net.ID.Value);
                        var m = ModulesOf(997).FirstOrDefault();
                        if (m != null)
                        {
                            UiKit.Close(bot);
                            Func<Shared> shown = () => Published().FirstOrDefault(x => x.Module == m);
                            check(shown() == null, "browser: shows a private module");
                            Publish(bot, m, true);
                            check(shown() != null && Matches(m.Save, m.Save.Name, KindTags(m)[0]), "browser: a published module is missing");
                            var copy = TakeModule(bot, 1UL, m);
                            check(copy != m && copy.Code != m.Code && !copy.Save.Public && copy.Save.Author == bot.displayName && PartsOf(copy.Save) == PartsOf(m.Save), "browser: the copy is wrong");
                            check(TakeModule(bot, 1UL, m) == copy && m.Save.Loads == 1 && TakeModule(bot, bot.userID, m) == m, "browser: copied twice");
                            check(!SyncExport(bot).ContainsKey("modules/" + copy.Save.Name + ".json"), "sync: gives away what is not his");
                            ModulesOf(997).Remove(copy);
                            string path = "modules/" + m.Save.Name + ".json", sent;
                            SyncExport(bot).TryGetValue(path, out sent);
                            check(sent != null && !sent.Contains(bot.displayName), "sync: module missing or with its author");
                            check(sent != null && SyncImport(bot, path, sent, false) == null && ModulesOf(997).Count == 1, "sync: the same module again");
                            string other = sent?.Replace("\"Kind\": \"" + m.Kind + "\"", "\"Kind\": \"external\"");
                            check(SyncImport(bot, path, other, false) != null && SyncImport(bot, path, other, true) == null && m.Kind == "external" && ModulesOf(997).Count == 1, "sync: replacing");
                            check(SyncImport(bot, "modules/x.json", sent, true) != null && SyncImport(bot, path, "{", true) != null, "sync: took nonsense");
                            string basePath = "bases/" + m.Save.Name + ".json", asBase = JsonConvert.SerializeObject(Portable(m.Save));
                            check(SyncImport(bot, basePath, asBase, false) == null && SyncExport(bot).ContainsKey(basePath), "sync: base not taken");
                            check(SyncImport(bot, basePath, asBase.Replace("\"Desc\":\"\"", "\"Desc\":\"x\""), false) != null, "sync: wrote over a base");
                            string free = "bases/sync-free.json";
                            check(true.Equals(SyncRename(bot, basePath, "sync-free")) && SyncExport(bot).ContainsKey(free) && !SyncExport(bot).ContainsKey(basePath) && SyncRename(bot, basePath, "x") is string, "sync: base not renamed");
                            check(SyncImport(bot, basePath, asBase, false) == null && SyncRename(bot, basePath, "sync-free") is string, "sync: both bases, or two of one name");
                            string was = m.Save.Name;
                            check(true.Equals(SyncRename(bot, path, "sync-free")) && m.Save.Name == "sync-free" && true.Equals(SyncRename(bot, "modules/sync-free.json", was)) && m.Save.Name == was, "sync: module not renamed");
                            if (_bases.Remove(997)) SaveData();
                            Publish(bot, m, false);
                            check(shown() == null, "browser: still shown");
                            GiveModule(bot, m, s);
                            var item = bot.inventory.containerBelt.itemList.FirstOrDefault(IsModuleTool);
                            if (item != null) bot.UpdateActiveItem(item.uid);
                            check(HeldModule(bot) == m, "tool: not found by its name");
                            look(new Vector3(0f, 904f, 66f), home.transform.position);
                            check(press(BUTTON.RELOAD) && s.Turn == 1, "R does not turn");
                            check(press(BUTTON.FIRE_SECONDARY) && s.Beside && press(BUTTON.FIRE_SECONDARY) && !s.Beside, "right click does not switch");
                            s.Turn = 0;
                            // the ground 5 m in front of the foundation: the module becomes the next tile there, square to it
                            var ahead = home.transform.position + Vector3.forward * 5f;
                            var next = BestSnap(bot, m.Save, new List<BuildingBlock> { home }, ahead, null, SnapReach);
                            Func<Spot, Vector3> heart = x => x.O + YawQ(x.Yaw) * HeartOf(m.Save);
                            check(next != null && next.Out == 0 && Dist2D(heart(next), home.transform.position + Vector3.forward * 3f) < 0.05f, "in front: " + (next == null ? "nothing" : (heart(next) - home.transform.position) + " " + next.Why + " out " + next.Out));
                            check(BestSnap(bot, m.Save, new List<BuildingBlock> { home }, ahead + Vector3.forward * 9f, null, SnapReach) == null, "snaps from far away");
                            if (next != null)
                            {
                                float yaw = next.Yaw;
                                next = BestSnap(bot, m.Save, new List<BuildingBlock> { home }, ahead, yaw + 90f, SnapReach);
                                check(next != null && Mathf.Abs(Mathf.DeltaAngle(next.Yaw, yaw + 90f)) < 0.5f && Dist2D(heart(next), home.transform.position + Vector3.forward * 3f) < 0.05f, "turned in front");
                                // held, then from place to place: right, back beside the foundation, a turn stays on the spot
                                s.At = next;
                                check(ModuleLock(bot) && s.Locked, "E does not lock");
                                StepModule(bot, m, s, Vector3.right);
                                check(Dist2D(heart(s.At), home.transform.position + new Vector3(3f, 0f, 3f)) < 0.05f, "right: " + (heart(s.At) - home.transform.position));
                                StepModule(bot, m, s, Vector3.back);
                                check(Dist2D(heart(s.At), home.transform.position + Vector3.right * 3f) < 0.05f, "back: " + (heart(s.At) - home.transform.position));
                                TurnModule(bot, m, s, 1);
                                check(Dist2D(heart(s.At), home.transform.position + Vector3.right * 3f) < 0.05f && Mathf.Abs(Mathf.DeltaAngle(s.At.Yaw, yaw + 180f)) < 0.5f, "turned to " + (heart(s.At) - home.transform.position));
                                float high = s.At.O.y;
                                MoveModule(bot, m, s, Vector3.up * 0.05f, 0f);
                                check(Mathf.Abs(s.At.O.y - high - 0.05f) < 0.001f, "up");
                                check(ModuleLock(bot) && !s.Locked, "E does not unlock");
                            }
                            check(press(BUTTON.FIRE_PRIMARY) && s.Last != null && s.Last.OfType<BuildingBlock>().Count() == 5, "left click does not place");
                            if (s.Last != null)
                            {
                                foreach (var e in s.Last) { e.enableSaving = false; all.Add(e); gone.Add(e); }
                                UndoModule(bot, s);
                                check(gone.All(e => e == null || e.IsDestroyed) && !home.IsDestroyed, "undo");
                            }
                        }
                    }
                    // stability itself: a room whose foundation became a floor with nothing around it
                    var lost = FindSpot(square.Save, null, new Vector3(90f, 930f, 30f), 0f, 0, 0);
                    foreach (var e in square.Save.Ents.Where(e => ShortOf(e.Prefab) == "foundation")) lost.Swap[e.Id] = core + "floor/floor.prefab";
                    string fell;
                    var hanging = BuildModule(bot, square.Save, lost, out fell);
                    if (hanging != null) all.AddRange(hanging);
                    check(!ConVar.Server.stability || hanging == null && fell != null && fell.Contains("fall"), "a floating room was accepted: " + fell);
                }
            }
            catch (Exception e) { bad.Add(e.ToString()); }
            timer.Once(6f, () =>
            {
                // the game had time to let something fall
                int fallen = 0;
                foreach (var e in all) if (e is BuildingBlock && e.IsDestroyed && !gone.Contains(e)) fallen++;
                for (int i = all.Count - 1; i >= 0; i--) if (all[i] != null && !all[i].IsDestroyed) Vanish(all[i]);
                if (!bot.IsDestroyed) bot.Kill();
                _moduleStates.Remove(997);
                if (_modules.Remove(997)) WriteSafe(ModuleFile, _modules);
                if (fallen > 0) bad.Add(fallen + " parts fell down");
                Puts("module.test: " + (bad.Count == 0 ? "PASS " + passed : "FAIL " + string.Join("; ", bad.ToArray())));
            });
        }

        // offline pictures of the base menus: RCON "uikit.preview"; a copy of some BaseManager.json as UiKit_SampleBases.json gives them content
        private void OnUiPreview(BasePlayer bot, Action<string> snap)
        {
            var state = new UiState();
            ShowBases(bot, new List<BaseSave>(), state, false);
            snap("bases-empty");
            var tally = new Tally { Parts = 684 };
            UiKit.ShowBuild(bot, "checklist", false, false, ui => DrawChecklist(ui, tally, "Everything on this build island"));
            snap("checklist-empty");
            foreach (var x in new[] { "wood", "stones", "metal.fragments", "metal.refined" }) tally.Upkeep[x] = (tally.Build[x] = 123456f) / 9f;
            int made = 0;
            foreach (var def in _deployItem.Values.Where(d => d.isRedirectOf == null && ItemManager.FindBlueprint(d) != null).OrderBy(d => d.shortname))
                if (++made % 4 == 0) { tally.Count[def.shortname] = made; AddRecipe(tally.Deploy, def, made); }
            UiKit.ShowBuild(bot, "checklist", false, false, ui => DrawChecklist(ui, tally, "Everything on this build island"));
            snap("checklist");
            var sampleHud = new PlotHud { Costs = tally, Cupboards = 2, Raid = "12 rockets  ·  16,800 sulfur" };
            DrawBuildHud(bot, new UiKit.Prefs(), sampleHud);
            snap("hud-build");
            UiKit.Hide(bot, BuildHudUi);
            OpenBuildSettings(bot);
            snap("build-settings");
            ShowModules(bot, new List<Module>(), new ModuleState());
            snap("modules-empty");
            ModuleHud(bot, new ModuleState(), "<b>lootroom</b>   <color=#50e060>ON</color>\nLEFT CLICK place  ·  R turn  ·  E other tile  ·  RIGHT CLICK on / beside / free  ·  MIDDLE menu");
            snap("hud-module");
            UiKit.Hide(bot, ModuleUi);
            var nudged = new ModuleState { At = new Spot { How = "LOCKED", O = Vector3.up * 0.15f } };
            UiKit.Panel(bot, ModuleLockUi, "Overlay", 0.5f, 0f, 0f, 150f, 560f, 128f, true, ui => DrawNudge(ui, "lootroom", nudged), true);
            snap("hud-module-lock");
            UiKit.Hide(bot, ModuleLockUi);
            var small = new BaseSave { Name = "build1" };
            for (int i = 0; i < 9; i++) small.Phases.Add(new Phase { Name = "", Blocks = 20 * i });
            var smallRun = new Session { Base = small, Tracking = true };
            smallRun.Pending.Add(new Ev());
            Action<int, int, string> page = (ask, k, name) => { UiKit.ShowBuild(bot, PhasesPage, false, false, ui => DrawPhases(ui, smallRun, null, new UiState { PhaseDelete = ask, Phase = k }, true)); snap(name); };
            page(0, 0, "phases-list");
            page(2, 1, "phases-delete");              // drawn over the one before: the list has to stay visible
            page(4, 8, "phases-back");
            ShowAsk(bot, 1);
            snap("ask-mistake");
            UiKit.Hide(bot, AskUi);
            UiKit.Panel(bot, AskUi, "Hud", 0.5f, 1f, 0, -88, 420, 46, false, ui => AskHint(ui, 2, 1));
            snap("ask-mistake-shown");
            UiKit.Hide(bot, AskUi);
            ShowAsk(bot, 3, 1);
            snap("ask-mistake-picked");
            UiKit.Hide(bot, AskUi);
            var draft = new Draft();
            UiKit.ShowBuild(bot, BasesPage, false, false, ui => DrawSavePage(ui, draft));
            snap("bases-save-new");
            var mine = new List<BaseSave>();
            foreach (var x in new[] { "2x2-Shield solo,cheap", "Trio-Widegap trio,bunker", "Old-Recording", "Boat-Base boat,duo", "6man-Bunker 6man", "Tiny-2x1 solo", "Test-1", "Test-2", "Test-3", "Test-4" })
            {
                var one = new BaseSave { Name = x.Split(' ')[0], Quick = x != "Old-Recording", Tags = x.Contains(" ") ? x.Split(' ')[1].Split(',').ToList() : new List<string>() };
                one.Phases.Add(new Phase { Name = "a", Blocks = 180 + 40 * mine.Count, Saved = "2026-12-21 17:34", Cost = new Dictionary<string, int> { { "stones", 42000 }, { "metal.fragments", 18500 }, { "metal.refined", 640 } } });
                mine.Add(one);
            }
            draft = new Draft { Picking = true, Pick = "Trio-Widegap" };
            UiKit.ShowBuild(bot, BasesPage, false, false, ui => DrawPickPage(ui, draft, mine));
            snap("bases-save-pick");
            draft = new Draft { Edit = "6man-Bunker", Title = "6man-Bunker", Desc = "Two entrances, shooting floor on top", Tags = { "6man", "bunker", "open-core" }, Public = true, Error = "You already have a base with this title." };
            UiKit.ShowBuild(bot, BasesPage, false, false, ui => DrawSavePage(ui, draft));
            snap("bases-save-edit");
            UiKit.ShowBuild(bot, BasesPage, false, false, ui => DrawBrowserPage(ui, new List<Shared>(), new Browse()));
            snap("bases-browser-empty");
            var shared = new List<Shared>();
            foreach (var x in new[] { "6man-Bunker 6man,bunker,open-core", "Solo-Starter solo,cheap,starter", "Trio-Widegap trio,bunker", "Boat-Base boat,duo", "Quad-Honeycomb 4man,expensive,wide-gap,bunker,roof", "Tiny-2x1 solo" })
            {
                var one = new BaseSave { Name = x.Split(' ')[0], Author = "Builder " + shared.Count, Desc = "Two entrances, shooting floor on top, honeycomb all around", Public = true, Tags = x.Split(' ')[1].Split(',').ToList() };
                one.Phases.Add(new Phase { Name = "a", Blocks = 180 + 40 * shared.Count, Cost = new Dictionary<string, int> { { "stones", 42000 }, { "metal.fragments", 18500 }, { "metal.refined", 640 } } });
                shared.Add(new Shared { Owner = 1, Base = one, Votes = Enumerable.Range(0, shared.Count * 3).ToDictionary(i => (ulong)i, i => 6 + i % 5) });
            }
            foreach (var kind in new[] { "loot", "bunker" })
            {
                var one = new Module { Code = "AB2C3", Kind = kind, Save = new BaseSave { Name = kind + "-1", Author = "Builder 7", Public = true } };
                one.Save.Tags = KindTags(one);
                one.Save.Phases.Add(new Phase { Name = "a", Blocks = 40, Deployables = 12, Cost = new Dictionary<string, int> { { "stones", 4200 }, { "metal.fragments", 1850 } } });
                shared.Insert(1, new Shared { Owner = 1, Base = one.Save, Module = one });
            }
            UiKit.ShowBuild(bot, BasesPage, false, false, ui => DrawBrowserPage(ui, shared, new Browse { Tags = { "bunker" } }));
            snap("bases-browser-tag");
            UiKit.ShowBuild(bot, BasesPage, false, false, ui => DrawBrowserPage(ui, shared, new Browse { Show = "modules" }));
            snap("bases-browser-modules");
            UiKit.ShowBuild(bot, BasesPage, false, false, ui => DrawBrowserPage(ui, shared, new Browse(), 2));
            snap("bases-browser");
            UiKit.ShowBuild(bot, BasesPage, false, false, ui => DrawSharedPage(ui, shared.Last(), 2));
            snap("bases-browser-rating");
            var own = shared.Where(x => x.Module != null).Select(x => x.Module).ToList();
            ShowModules(bot, own, new ModuleState { Code = own[0].Code });
            snap("modules-published");
            var sample = (Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, List<BaseSave>>>("UiKit_SampleBases") ?? new Dictionary<ulong, List<BaseSave>>()).Values.FirstOrDefault(l => l.Any(b => b.Phases.Count > 0));
            if (sample == null) return;
            var big = sample.OrderByDescending(b => b.Phases.Count).First();
            foreach (var b in sample.Where(b => b.Phases.Count > 0)) _images[ViewKey(bot, b)] = UiKit.Store(BaseView.Draw(SolidsOf(b), 424, Mathf.RoundToInt(424 / ViewShare)));
            var parts = sample.Where(b => b.Phases.Count > 0).OrderBy(b => b.Ents.Count).Take(3).Select((b, i) => new Module { Code = "AB2C" + (i + 3), Kind = i == 0 ? "loot" : "bunker", Save = b }).ToList();
            if (parts.Count == 0) return;
            ShowModules(bot, parts, new ModuleState { Code = parts[0].Code });
            snap("modules");
            Action<string> bases = name => { ShowBases(bot, sample, state, false); snap(name); };
            state.Base = big.Name;
            bases("bases");
            state.More = true;
            bases("bases-details");
            state.Raid = BaseRaid.Solve(RaidParts(big, big.Phases.Count - 1), BaseRaid.Tool.Rocket);
            state.RaidPhases = "Sulfur per phase: 1: 12,000  2: 24,000";
            state.ConfirmDelete = true;
            state.More = false;
            bases("bases-delete");
            state.More = true;
            bases("bases-raid");
            state.ConfirmDelete = false;
            state.PhaseDelete = 1;
            bases("bases-phase");
            state.PhaseDelete = 0;
            var twin = Clone(big);
            twin.Name = "whole-build";
            sample.Add(twin);
            state.Versions = true;
            bases("bases-versions");
            state.Versions = false;
            sample.Remove(twin);
            big.Before = new BaseSave();
            bases("bases-edit");
            state.PhaseDelete = 3;
            bases("bases-discard");
            big.Before = null;

            var rec = new Session { Base = big, Tracking = true };
            UiKit.ShowBuild(bot, PhasesPage, false, false, ui => DrawPhases(ui, rec, null, new UiState { PhaseDelete = 2, Phase = 1 }, true));
            snap("phases");
            UiKit.ShowBuild(bot, PhasesPage, false, false, ui => DrawPhases(ui, rec, new Job { Base = big, Restore = true, PhaseIndex = 0 }, new UiState(), false));
            snap("phases-preview");
            UiKit.ShowBuild(bot, PhasesPage, false, false, ui => DrawPhases(ui, new Session { Base = new BaseSave { Name = "build1" }, Tracking = true }, null, new UiState(), true));
            snap("phases-new");

            var job = new Job { Base = big, PhaseIndex = 0, Cursor = big.Phases[0].End / 2, Target = big.Phases[0].End };
            foreach (bool fake in new[] { false, true })
            {
                job.Fake = fake;
                UiKit.Panel(bot, BuildUi, "Overlay", 1f, 0.5f, -12, 0, 272, 450, false, ui => DrawBuildUi(ui, job));
                PatchBuildUi(bot, job);
                snap("bases-build" + (fake ? "-colors" : ""));
            }
            ShowAreaMenu(bot, new Session { Base = big, Selecting = true, P1 = Vector3.zero });
            snap("bases-area");
            ShowAsk(bot, 12);
            snap("bases-ask");
            var fp = new Footprint { Name = big.Name };
            var preview = new PreviewState();
            UiKit.Panel(bot, MenuUi, "Overlay", 1f, 0.5f, -12, 0, 300, 474, true, ui => DrawToolMenu(ui, fp, 2, preview));
            ShowHud(bot, preview, "<b>" + big.Name + "</b>  underground max. 50%\nall fits\nLeft click with tool / menu Build = build,  /base lock = unlock\n" + Legend);
            snap("bases-tool");
            UiKit.Panel(bot, MenuUi, "Overlay", 1f, 0.5f, -12, 0, 380, 560, true, ui => DrawSnapMenu(ui, fp, preview));
            snap("bases-spot");
        }

        [ConsoleCommand("base.tool")]
        private void CcMenu(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null || !CanUse(player)) return;
            int mode;
            var fp = HeldFootprint(player, out mode);
            bool held = fp != null;
            var s = PreviewOf(player);
            // the menu keeps working on its base when the tool left the hand (a mouse wheel turn while clicking it)
            if (fp == null) { fp = s.LockedFp ?? s.MenuFp; mode = s.MenuMode; }
            string action = arg.GetString(0, "close").ToLowerInvariant();
            if (fp == null || action == "close") { s.SnapMenuOpen = s.MenuOpen = false; UiKit.Hide(player, MenuUi); return; }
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
                case "build": s.SnapMenuOpen = s.MenuOpen = false; UiKit.Hide(player, MenuUi); Place(player, fp, mode, s); return;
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

        // ---------- self-check: RCON "base.contenttest" ----------

        private const ulong TestId = 9200;
        private bool _testing;
        private HashSet<BaseEntity> _testOutside;     // stand in for the Lobby's OutsideParts and ForeignPlot
        private Func<Vector3, bool> _testForeign;

        [ConsoleCommand("base.contenttest")]
        private void CcContentTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            if (_testing) { Puts("contenttest: already running"); return; }
            _testing = true;
            ClearTest();                              // left over when a reload cut the last run short
            _bases[TestId] = new List<BaseSave>();
            var problems = new List<string>();
            // high in the air, where nothing stands: the check must not depend on the map
            var at = new Vector3(0f, 600f, 0f);
            var near = new List<BaseEntity>();
            for (; at.y < 1000f; at.y += 50f)
            {
                near.Clear();
                Vis.Entities(at + new Vector3(0f, 0f, 50f), 90f, near);
                if (near.Count == 0) break;
            }
            var there = at + new Vector3(0f, 0f, 100f);
            BasePlayer bot = null;
            var old = new List<BaseEntity>();
            Dictionary<string, string> want = null;
            BaseSave saved = null;
            Job job = null;
            string info = ""; int plotParts = 0; BaseEntity drop = null;
            Action<bool, string> check = (ok, text) => { if (!ok) problems.Add(text); };
            Action<string> compare = when =>
            {
                var have = job.Live.Values.Where(e => e != null && !e.IsDestroyed && InventoryOf(e) != null).ToDictionary(e => e.ShortPrefabName, TestText);
                foreach (var pair in want)
                {
                    string text;
                    if (!have.TryGetValue(pair.Key, out text)) problems.Add(when + ": no " + pair.Key);
                    else if (text != pair.Value) problems.Add(when + ": " + pair.Key + " is not the same\n    want " + pair.Value + "\n    have " + text);
                }
            };
            var named = new Dictionary<string, Ent>
            {
                { "bed", new Ent { Text = "Roof bed" } }, { "sleepingbag", new Ent { Text = "Honeycomb" } }, { "vending.machine", new Ent { Text = "Test shop" } }, { "telephone", new Ent { Text = "Front door" } },
                { "cctv.camera", new Ent { Text = "CONTENTTESTCAM" } }, { "autoturret", new Ent { Text = "CONTENTTESTGUN", On = true } }, { "samsite", new Ent { On = true } }, { "electric.timer", new Ent { Num = 125 } },
                { "electric.counter", new Ent { On = true, Num = 7042 } }, { "electric.rf.broadcaster", new Ent { Num = 4321 } }, { "electric.rf.receiver", new Ent { Num = 4321 } },
                { "electric.seismicsensor", new Ent { Num = 7 } }, { "electric.hbhfsensor", new Ent { Num = 4 * 5 + 2 } }, { "electrical.branch", new Ent { Num = 33 } }, { "electric.switch", new Ent { On = true } },
            };
            // names, modes and numbers through file and load, one part of each kind
            Action settings = () =>
            {
                var s = new Session { Base = new BaseSave() };
                foreach (var pair in named)
                {
                    Func<Ent, BaseEntity> put = ent =>
                    {
                        var target = new Job { Owner = TestId, Team = new HashSet<ulong> { TestId }, Base = s.Base, O = at + new Vector3(0f, 30f, 0f), ByEnt = new Dictionary<int, Ent> { { ent.Id, ent } }, S = new Session { Base = s.Base } };
                        Spawn(target, ent, null);
                        BaseEntity made;
                        return target.Live.TryGetValue(ent.Id, out made) ? made : null;
                    };
                    pair.Value.Prefab = DeployPrefab(pair.Key);
                    pair.Value.Group = -1;
                    var e = pair.Value.Prefab == null ? null : put(new Ent { Id = 1, Prefab = pair.Value.Prefab, Group = -1 });
                    if (e == null) { problems.Add("settings: no " + pair.Key); continue; }
                    Restore(pair.Value, e);
                    if (e is SleepingBag) ((SleepingBag)e).niceName = pair.Value.Text;      // as the game does it when he types a name
                    s.Base.Ents.Clear(); s.Map.Clear();
                    s.Base.Ents.Add(new Ent { Id = 1, Prefab = pair.Value.Prefab, Group = -1 });
                    s.Map[e.net.ID.Value] = 1;
                    check(ReadContents(s) && !ReadContents(s), "settings: a change of " + pair.Key + " alone is not saved, or saved again and again");
                    e.Kill();
                    e = put(Clone(s.Base).Ents[0]);
                    if (e == null) { problems.Add("settings: " + pair.Key + " not loaded"); continue; }
                    check(IsSet(e) == pair.Value.On && NumberOf(e) == pair.Value.Num && (pair.Value.Text == null || TextOf(e) == pair.Value.Text), "settings: " + pair.Key + " came back as " + IsSet(e) + " " + NumberOf(e) + " " + TextOf(e));
                    var bag = e as SleepingBag;
                    if (bag != null) check(SleepingBag.FindForPlayer(TestId, true).Contains(bag), "settings: nobody can respawn at the loaded " + pair.Key);
                    e.Kill();
                }
            };
            Action[] steps =
            {
                () =>
                {
                    bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at + new Vector3(0f, 1f, 30f)) as BasePlayer;
                    bot.enableSaving = false;
                    bot.userID = TestId;
                    bot.UserIDString = TestId.ToString();
                    bot.Spawn();
                    settings();
                    old = TestBase(bot, at);
                },
                () =>
                {
                    want = old.Where(e => InventoryOf(e) != null).ToDictionary(e => e.ShortPrefabName, TestText);
                    check(want.Count == 4, "expected 4 containers with contents, got " + want.Count);
                    // externals 25 m away, with and without a cupboard, belong to the base; another base 45 m away does not
                    var tc = old.OfType<BuildingPrivlidge>().First();
                    var outside = new List<BaseEntity>();
                    foreach (float x in new[] { -25f, 28f, -70f })
                    {
                        uint building = 0;
                        var spot = at + new Vector3(x, 0f, 0f);
                        SpawnPart(bot, "assets/prefabs/building core/foundation/foundation.prefab", spot, Quaternion.identity, new Piece { Grade = 2 }, ref building); BaseEntity foot = BuildingManager.server.GetBuilding(building).buildingBlocks[0];
                        outside.Add(foot);
                        if (x == 28f) { check(WholeBase(tc).Contains(foot), "an external without a cupboard is not saved"); continue; }
                        var own = GameManager.server.CreateEntity(DeployPrefab("cupboard.tool"), spot) as BuildingPrivlidge;
                        own.OwnerID = TestId;
                        own.Spawn();
                        own.AttachToBuilding(building);
                        outside.Add(own);
                        check(WholeBase(tc).Contains(own) == (x == -25f), "external cupboard at " + x + " m: wrong whether it is saved");
                    }
                    foreach (var e in outside) e.Kill();
                    saved = QuickSave(bot, WholeBase(tc), "contenttest");
                    if (saved == null) throw new Exception("quick save refused");
                    check(saved.Finished && saved.Quick && saved.Phases.Count == 1, "the quick save is not a finished one-phase base");
                    check(saved.Ents.Count == old.Count, "saved " + saved.Ents.Count + " of " + old.Count + " parts");
                    check(saved.Phases[0].Wires.Count == 2, "saved " + saved.Phases[0].Wires.Count + " wires instead of 2");
                    // the file has to give back the same
                    var copy = JsonConvert.DeserializeObject<BaseSave>(JsonConvert.SerializeObject(saved));
                    BasesOf(bot)[0] = copy;
                    InvalidateCaches(copy);
                    var fp = FootprintOf(bot, copy, 1);
                    var plan = new Plan { Supports = new int[fp.Foundations.Count] };
                    foreach (var p in fp.Foundations)
                    {
                        plan.Positions.Add(there + YawQ(90f) * new Vector3(p.X, p.Y, p.Z));
                        plan.Rotations.Add(YawQ(90f + p.Yaw));
                    }
                    StartJob(bot, fp, plan);
                    job = JobOf(bot);
                    FinishJob(job);
                    check(job.Live.Count == old.Count, "loaded " + job.Live.Count + " of " + old.Count + " parts");
                },
                () =>
                {
                    compare("after the load");
                    check(job.Live.Values.OfType<SleepingBag>().Any(x => x.niceName == "Second floor" && x.deployerUserID == TestId), "the sleeping bag lost its name or owner in the load");
                    foreach (var e in job.Live.Values)
                    {
                        if (e is BuildingPrivlidge) check(((BuildingPrivlidge)e).authorizedPlayers.SetEquals(new[] { TestId }), "the TC does not know its owner");
                        var turret = e as AutoTurret;
                        if (turret != null)
                        {
                            check(turret.authorizedPlayers.SetEquals(new[] { TestId }), "the turret does not know its owner");
                            check(turret.GetAttachedWeapon() != null, "the turret has no gun");
                            check(turret.inputs[0].connectedTo.Get(true) is ElectricBattery, "the turret has no wire to the battery");
                        }
                        if (e is PressButton) check(e.GetParentEntity() is Elevator && ((PressButton)e).outputs[0].connectedTo.Get(true) == e.GetParentEntity(), "the lift button hangs or leads elsewhere");
                        if (e is Elevator) check(e.children.OfType<PressButton>().Count() == 1 && ((Elevator)e).IsTop && BaseNetworkable.serverEntities.OfType<ElevatorLift>().Any(l => Dist2D(l.transform.position, e.transform.position) < 0.5f), "the lift came without button or cabin");
                        if (e is CodeLock) check(e.IsLocked() && ((CodeLock)e).whitelistPlayers.Contains(TestId), "the code lock is open or does not know its owner");
                        if (InventoryOf(e) != null) Clear(InventoryOf(e));
                    }
                    ulong tc = job.Live.Values.OfType<BuildingPrivlidge>().First().net.ID.Value;
                    int other = BaseRefill(there, 20f, new HashSet<ulong> { 1 }), own = BaseRefill(there, 20f, new HashSet<ulong> { tc });
                    check(other == 0, "a refill for a foreign TC filled " + other);
                    check(own == 4, "the refill filled " + own + " instead of 4 containers");
                },
                () =>
                {
                    compare("after the refill");
                    check(BaseRegister(job.Live.Values.OfType<BuildingPrivlidge>().First()) == 4, "register did not count 4 containers");
                    BasesReady(there, 20f);
                },
                () => { },
                () => { },
                () =>
                {
                    int gone = job.Live.Values.Count(e => e == null || e.IsDestroyed);
                    check(gone == 0, gone + " parts fell after BasesReady");
                    var stab = job.Live.Values.OfType<StabilityEntity>().Where(e => !e.IsDestroyed).ToList();
                    int loose = stab.Count(e => !e.grounded);
                    check(loose >= 10, "only " + loose + " of " + stab.Count + " parts can fall");
                    info = loose + " of " + stab.Count + " parts can fall" + (ConVar.Server.stability ? "" : " (server.stability is off, nothing falls)") + ", " + TestRange(bot, at, check);
                },
                // the plot tools: auto save, move to the middle, clear. The island is 30 m around a point next to the base
                () =>
                {
                    var middle = there + new Vector3(9f, 0f, -7f);
                    plotParts = PlotParts(middle, 30f).Count;
                    check(plotParts > 10, "the plot has only " + plotParts + " parts");
                    check(PlotStore(bot, AutoName, middle, 30f) == 1 && FindBase(bot, AutoName) != null && PlotStore(bot, AutoName, middle, 30f) == 1 && BasesOf(bot).Count(x => x.Name == AutoName) == 1, "auto save");
                    // the save window as somebody uses it: type a title, click a tag, click Create
                    var tc = PlotParts(middle, 30f).OfType<BuildingPrivlidge>().First();
                    tc.authorizedPlayers.Add(bot.userID);
                    bot.Teleport(tc.transform.position + tc.transform.forward * 1.5f);
                    Physics.SyncTransforms();
                    Func<string, ConsoleSystem.Arg> typed = text => new ConsoleSystem.Arg(ConsoleSystem.Option.Server, "base.ui save " + text);
                    OpenSave(bot, null);
                    SaveAction(bot, "title", typed("title Big Bunker 2"));
                    SaveAction(bot, "chip", typed("chip solo"));
                    SaveAction(bot, "create", typed("create"));
                    var made = FindBase(bot, "Big-Bunker-2");
                    check(made != null && string.Join(",", made.Tags) == "solo", "the save window made " + string.Join(" ", BasesOf(bot).Select(x => x.Name + "[" + string.Join(",", x.Tags) + "]")) + ", error " + (_drafts.ContainsKey(bot.userID) ? _drafts[bot.userID].Error : "none"));
                    // override: a list to click, the second click does it, title and tags stay
                    int saves = BasesOf(bot).Count;
                    OpenSave(bot, null);
                    SaveAction(bot, "override", typed("override"));
                    check(Overridable(bot).Any(x => x.Name == "Big-Bunker-2") && Overridable(bot).All(x => x.Name != AutoName), "the list to override: " + string.Join(" ", Overridable(bot).Select(x => x.Name)));
                    SaveAction(bot, "pick", typed("pick Big-Bunker-2"));
                    check(made != null && FindBase(bot, "Big-Bunker-2") == made, "one click already overrides");
                    SaveAction(bot, "pick", typed("pick Big-Bunker-2"));
                    var again = FindBase(bot, "Big-Bunker-2");
                    check(again != null && again != made && BasesOf(bot).Count == saves && string.Join(",", again.Tags) == "solo", "override left " + BasesOf(bot).Count + " of " + saves + " saves, error " + (_drafts.ContainsKey(bot.userID) ? _drafts[bot.userID].Error : "none"));
                    made = again;
                    _drafts.Remove(bot.userID);
                    if (made != null) BasesOf(bot).Remove(made);
                    drop = ItemManager.CreateByName("wood", 5).Drop(middle + new Vector3(20f, 1f, 20f), Vector3.zero) as BaseEntity;
                    string why = PlotRecenter(bot, middle, 30f);
                    check(why == null, "recenter refused: " + why);
                    check(drop != null && !drop.IsDestroyed, "recenter took away something it has not saved");
                },
                () =>
                {
                    var middle = there + new Vector3(9f, 0f, -7f);
                    var now = PlotParts(middle, 30f);
                    check(now.Count == plotParts, "recenter left " + now.Count + " of " + plotParts + " parts");
                    var feet = now.Where(e => IsFoundation(e as BuildingBlock)).Select(e => e.transform.position).ToList();
                    check(feet.Count > 0 && Mathf.Abs(feet.Min(x => x.x) + feet.Max(x => x.x) - 2f * middle.x) < 0.2f && Mathf.Abs(feet.Min(x => x.z) + feet.Max(x => x.z) - 2f * middle.z) < 0.2f, "the base is not in the middle");
                    check(now.Count(e => InventoryOf(e) != null && InventoryOf(e).itemList.Count > 0) == 4, "boxes lost their contents");
                    var turret = now.OfType<AutoTurret>().FirstOrDefault();
                    check(turret != null && turret.inputs[0].connectedTo.Get(true) is ElectricBattery, "the moved turret has no wire");
                    check(PlotRecenter(bot, middle, 30f) == "It already stands in the middle.", "it would move again");
                    int gone = PlotClear(bot, middle, 30f);
                    check(gone >= plotParts && PlotParts(middle, 30f).Count == 0, "clear removed " + gone + " and left " + PlotParts(middle, 30f).Count);
                    // onto an island he leaves before anything stands there, then onto another one; the old place was 9 m beside the middle
                    _restoreMs = 0;
                    check(PlotRestore(bot, AutoName, middle + new Vector3(0f, 90f, 0f), 30f) && PlotStore(bot, AutoName, middle + new Vector3(0f, 90f, 0f), 30f) == 2, "leaving early loses the save");
                    PlotClear(bot, middle + new Vector3(0f, 90f, 0f), 30f);
                    _restoreMs = 12;
                    check(PlotRestore(bot, AutoName, middle + new Vector3(0f, 20f, 0f), 30f), "nothing to put back");
                    check(PlotStore(bot, AutoName, middle + new Vector3(0f, 20f, 0f), 30f) >= 1, "a save while it is put back");
                    check(old.All(e => e != null && !e.IsDestroyed), "clear reached the neighbour");
                    if (drop != null && !drop.IsDestroyed) drop.Kill();      // it has fallen out of the plot by now
                },
                () =>
                {
                    var middle = there + new Vector3(9f, 20f, -7f);
                    var now = PlotParts(middle, 30f);
                    check(now.Count == plotParts, "put back " + now.Count + " of " + plotParts + " parts");
                    var feet = now.Where(e => IsFoundation(e as BuildingBlock)).Select(e => e.transform.position - middle).ToList();
                    var was = old.Where(e => IsFoundation(e as BuildingBlock)).Select(e => e.transform.position - at).ToList();
                    check(feet.Count == was.Count && feet.Count > 0 && Mathf.Abs(feet.Average(x => x.y) - (was.Average(x => x.y))) < 0.5f && feet.Average(x => x.x) < -5f, "it stands somewhere else than before");
                    // loading on the island: same place, what stood there is kept
                    check(now.OfType<AutoTurret>().First().inputs[0].connectedTo.Get(true) is ElectricBattery, "the turret put back has no wire");
                    check(now.OfType<SleepingBag>().Any(x => x.niceName == "Second floor"), "the sleeping bag put back has no name");
                    check(LoadOnPlot(bot, FindBase(bot, AutoName), 1, new object[] { "build_test", middle, 30f, true }), "load refused");
                    check(FindBase(bot, LoadName)?.Phases[0].Blocks == FindBase(bot, AutoName).Phases[0].Blocks, "nothing kept before the load");
                    check(!LoadOnPlot(bot, FindBase(bot, AutoName), 1, new object[] { "godrock_x", middle, 30f, true }) && !LoadOnPlot(bot, FindBase(bot, AutoName), 1, new object[] { "build_test", middle, 30f, false }), "it loads next to a strange rock or for a guest");
                },
                () =>
                {
                    var middle = there + new Vector3(9f, 20f, -7f);
                    var now = PlotParts(middle, 30f);
                    var feet = now.Where(e => IsFoundation(e as BuildingBlock)).Select(e => e.transform.position - middle).ToList();
                    check(now.Count == plotParts && feet.Average(x => x.x) < -5f, "loaded " + now.Count + " of " + plotParts + " parts, middle " + feet.Average(x => x.x));
                    // one that was not saved on an island: in the middle; the unchanged last load needs no safety copy
                    BasesOf(bot).Remove(FindBase(bot, LoadName));
                    var far = FindBase(bot, AutoName);
                    far.On = null;
                    check(LoadOnPlot(bot, far, 1, new object[] { "build_test", middle, 30f, true }) && FindBase(bot, LoadName) == null, "a second load keeps the first one");
                },
                () =>
                {
                    var middle = there + new Vector3(9f, 20f, -7f);
                    var now = PlotParts(middle, 30f);
                    var feet = now.Where(e => IsFoundation(e as BuildingBlock)).Select(e => e.transform.position - middle).ToList();
                    check(now.Count == plotParts && Mathf.Abs(feet.Min(x => x.x) + feet.Max(x => x.x)) < 0.2f && Mathf.Abs(feet.Min(x => x.z) + feet.Max(x => x.z)) < 0.2f && Mathf.Abs(feet.Min(x => x.y) - 0.5f) < 0.1f, "a base from elsewhere: " + now.Count + " parts, middle " + feet.Min(x => x.x) + " " + feet.Max(x => x.x) + ", height " + feet.Min(x => x.y));
                    string why = PlotLift(bot, middle, 30f, 1.1f);
                    check(why == null, "lift refused: " + why);
                },
                () =>
                {
                    var middle = there + new Vector3(9f, 20f, -7f);
                    var now = PlotParts(middle, 30f);
                    var feet = now.Where(e => IsFoundation(e as BuildingBlock)).Select(e => e.transform.position - middle).ToList();
                    check(now.Count == plotParts && Mathf.Abs(feet.Min(x => x.y) - 1.6f) < 0.1f && Mathf.Abs(feet.Min(x => x.x) + feet.Max(x => x.x)) < 0.2f, "lifted: " + now.Count + " of " + plotParts + " parts, height " + feet.Min(x => x.y));
                    check(now.OfType<AutoTurret>().First().inputs[0].connectedTo.Get(true) is ElectricBattery && now.Count(e => InventoryOf(e) != null && InventoryOf(e).itemList.Count > 0) == 4, "the lift lost a wire or what was in the boxes");
                    string undone = UndoStep(bot, IslandAt(middle, 30f), true);
                    now = PlotParts(middle, 30f);
                    check(now.Count == plotParts && Mathf.Abs(now.Where(e => IsFoundation(e as BuildingBlock)).Min(e => e.transform.position.y) - middle.y - 0.5f) < 0.1f, "/undo after the lift: " + undone);
                    PlotClear(bot, middle, 30f);
                    check(PlotStore(bot, AutoName, middle, 30f) == 0 && !PlotRestore(bot, AutoName, middle, 30f), "an empty island brings the old build back");
                    // a wall alone, without any foundation
                    var wall = GameManager.server.CreateEntity("assets/prefabs/building core/wall/wall.prefab", middle) as BuildingBlock;
                    wall.grounded = true; wall.OwnerID = TestId; wall.Spawn(); wall.AttachToBuilding(BuildingManager.server.NewBuildingID());
                    check(PlotStore(bot, AutoName, middle, 30f) == 1, "a build without foundation is not saved");
                    PlotClear(bot, middle, 30f);
                    // two walls, one of them beyond the edge: both are saved and removed. Where the second one stood is somebody else's plot now
                    var walls = new[] { 0f, 50f }.Select(x => (BuildingBlock)GameManager.server.CreateEntity("assets/prefabs/building core/wall/wall.prefab", middle + new Vector3(x, 0f, 0f))).ToList();
                    foreach (var w in walls) { w.grounded = true; w.OwnerID = TestId; w.Spawn(); w.AttachToBuilding(BuildingManager.server.NewBuildingID()); }
                    ulong look;
                    check(PlotParts(middle, 30f).Count == 1, "a wall 50 m away counts without the Lobby saying so");
                    _testOutside = new HashSet<BaseEntity> { walls[1] };
                    check(PlotParts(middle, 30f).Count == 2 && PartsOn(IslandAt(middle, 30f), out look).Count == 2, "the part beyond the edge is missing");
                    check(PlotStore(bot, AutoName, middle, 30f) == 1 && FindBase(bot, AutoName).Phases[0].Blocks == 2, "the part beyond the edge is not saved");
                    check(PlotClear(bot, middle, 30f) == 2 && walls.All(w => w.IsDestroyed), "the part beyond the edge stays behind");
                    _testOutside = null;
                    _testForeign = p => p.x > middle.x + 40f;
                    check(PlotRestore(bot, AutoName, middle, 30f), "the two walls are not put back");
                },
                () =>
                {
                    var middle = there + new Vector3(9f, 20f, -7f);
                    var whole = FindBase(bot, WholeName);
                    int walls = PlotParts(middle, 60f).Count;
                    check(walls == 1 && whole != null && whole.Phases[0].Blocks == 2, walls + " walls instead of 1 beside a foreign plot, the whole build " + (whole == null ? "is lost" : "has " + whole.Phases[0].Blocks));
                    // a crash in the middle of a restore: the half build gets the slot, the full save another name
                    var full = FindBase(bot, AutoName);
                    check(!full.Waiting, "a finished restore still counts as running");
                    full.Waiting = true;
                    check(PlotStore(bot, AutoName, middle, 30f) == 1 && FindBase(bot, WholeName) == whole && whole.Phases[0].Blocks == 2 && FindBase(bot, WholeName + "-2") == null && FindBase(bot, AutoName).Phases[0].Blocks == 1, "a half built island replaced the full save, or the same build is kept twice");
                    check(!_dirty, "the save of an island is not on the disk when it returns");
                    SaveData();
                    check(_dirty && Flush() && !_dirty, "a save waiting for the next tick is not written");
                    PlotClear(bot, middle, 30f);

                    // copies made by the server: the newest five, never one that is waiting or that he named
                    var slot = FindBase(bot, AutoName);
                    var list = BasesOf(bot);
                    Func<string, int, BaseSave> copy = (name, num) => { var c = Clone(slot); c.Name = name; c.Ents[0].Num = num; list.Add(c); return c; };
                    var mine = copy(WholeName + "-mine", 90);
                    whole.Waiting = true;
                    for (int i = 1; i <= 8; i++) KeepCopy(bot, copy(FreeName(bot, FoundName), i), FoundName);
                    check(list.Count(x => x.Auto && !x.Waiting) == CopiesKept && list.Contains(whole) && list.Contains(mine) && list.Last().Ents[0].Num == 8, "copies kept: " + string.Join(" ", list.Select(x => x.Name)));
                    check(KeepCopy(bot, copy(FreeName(bot, FoundName), 90), FoundName) == mine.Name, "a build he already has is kept again");
                    whole.Waiting = false;

                    // phase colours, then "Close and leave as is", or leaving the island with a closed build that still shows them
                    var job2 = BeginJob(bot, slot, middle + new Vector3(slot.RX, slot.RY, slot.RZ), slot.RYaw, 0);
                    job2.Target = slot.Phases[0].End;
                    while (job2.Cursor < job2.Target) Step(job2, true);
                    var painted = job2.Live.Values.OfType<BuildingBlock>().First();
                    var real = painted.grade;
                    SetFake(bot, true);
                    check(Halfway(job2) && painted.grade != real, "the phase colours do not show");
                    BuildAction(bot, "close");
                    check(!Halfway(job2) && painted.grade == real, "closed with phase colours: the island cannot be saved");
                    job2.Fake = true;
                    RepaintAll(job2);
                    BuildLeft(bot);
                    check(!Halfway(job2) && painted.grade == real, "left with phase colours: false grades stay");
                    PlotClear(bot, middle, 30f);

                    // a part the game does not know: the restore says so and the whole build is kept
                    slot = FindBase(bot, AutoName);
                    slot.Ents.Add(new Ent { Id = slot.NextId, Prefab = "assets/prefabs/none.prefab" });
                    slot.Events.Add(new Ev { E = slot.NextId++, G = -1 });
                    slot.Phases[0].End++;
                    _testForeign = null;
                    check(PlotRestore(bot, AutoName, middle, 30f), "no restore with an unknown part");
                },
                () =>
                {
                    var middle = there + new Vector3(9f, 20f, -7f);
                    var slot = FindBase(bot, AutoName);
                    check(!slot.Waiting && slot.LeftOut != null && slot.LeftOut.Count == 1 && BasesOf(bot).Last().Name.StartsWith(WholeName) && BasesOf(bot).Last().Events.Count == slot.Events.Count, "an incomplete restore counts as complete");
                    PlotClear(bot, middle, 30f);
                },
            };
            Action<int> run = null;
            run = n =>
            {
                try
                {
                    if (n < steps.Length) { steps[n](); timer.Once(2f, () => run(n + 1)); return; }
                }
                catch (Exception e) { problems.Add("step " + n + ": " + e); }
                _quiet = true;
                try
                {
                    Job left;
                    if (_jobs.TryGetValue(TestId, out left)) EndJob(left);
                    ClearTest();
                    if (bot != null && !bot.IsDestroyed) bot.Kill();
                    foreach (var id in _reg.Keys.Where(id => BaseNetworkable.serverEntities.Find(new NetworkableId(id)) == null).ToList()) _reg.Remove(id);
                    if (saved != null) InvalidateCaches(saved);
                }
                catch (Exception e) { problems.Add("clean up: " + e); }
                finally { _quiet = _testing = false; }
                _testOutside = null;
                _testForeign = null;
                ForgetTester(TestId);
                _previews.Remove(TestId);
                Puts("contenttest: " + (problems.Count == 0 ? "PASS, " + info : "FAIL\n  " + string.Join("\n  ", problems.ToArray())));
            };
            run(0);
        }

        // ---------- /showtc: outline of the building blocked zone of every tool cupboard ----------

        private const float ZoneView = 120f, ZoneRedraw = 3f;
        private const int ZoneMax = 8;                                     // nearest cupboards drawn at once
        // the colours the game has; green last: it is little more than a line where it meets the ground. Two of a colour for a
        // fuller look, and the plain dome because the coloured ones fade out from close up, inside and against the distance
        private const string Spheres = "assets/bundled/prefabs/modding/events/twitch/br_sphere", Dome = "assets/prefabs/visualization/sphere.prefab";
        private static readonly string[] ZoneSpheres = { "_red", "", "_purple", "_green" };
        private static readonly Color[] ZoneColours = { new Color(1f, 0.25f, 0.2f), new Color(0.3f, 0.7f, 1f), new Color(0.8f, 0.35f, 1f), new Color(0.2f, 1f, 0.2f) };

        private class Zone
        {
            public ulong Key;                                              // changes with every part built or removed
            public int Colour, Parts;
            public List<Vector3> Ring;                                     // the exact border, on the ground
            public Vector3 Centre;                                         // the sphere around all of it
            public float Radius;
        }

        private class ZoneViewer
        {
            public float Next;                                             // redraw
            public ulong Tc;                                               // selected with the hammer, 0 = all
            public List<BaseEntity> Around;                                // what stood here when it was selected; newer parts always stay visible
            public HashSet<ulong> Hidden = new HashSet<ulong>();           // replaced, never changed: the game reads it from other threads too
            public Dictionary<ulong, List<SphereEntity>> Spheres = new Dictionary<ulong, List<SphereEntity>>();
        }

        private readonly Dictionary<ulong, ZoneViewer> _showTc = new Dictionary<ulong, ZoneViewer>();
        private readonly Dictionary<ulong, Zone> _zones = new Dictionary<ulong, Zone>();    // tool cupboard (net id) -> its zone
        private readonly Dictionary<ulong, ulong> _sphereOf = new Dictionary<ulong, ulong>();   // sphere (net id) -> who sees it

        // answers go to the chat, and on top of the build menu while that covers the chat
        private new void SendReply(BasePlayer player, string text)
        {
            base.SendReply(player, text);
            UiKit.Told(player, text);
        }

        // the switches of the tools page: zones shown, autosave on
        private bool[] MenuState(BasePlayer player) => new[] { _showTc.ContainsKey(player.userID), !_noAutosave.Contains(player.userID) };

        [ChatCommand("showtc")]
        private void CmdShowTc(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (_showTc.ContainsKey(player.userID)) { EndZones(player.userID); SendReply(player, "Tool cupboard zones hidden, everything visible again."); return; }
            if (!CanUse(player)) { SendReply(player, "Only in a build room, or in a raid room before the raid starts."); return; }
            BeginZones(player.userID);
            SendReply(player, "A sphere around the building blocked zone of each tool cupboard; the dots on the ground are its exact border.\n<color=#ffd966>Hit a tool cupboard with the hammer</color>: only the building connected to it stays visible. Hit it again: all. /showtc ends it.");
        }

        private void BeginZones(ulong id)
        {
            if (_showTc.Count == 0) Subscribe(nameof(CanNetworkTo));
            _showTc[id] = new ZoneViewer();
        }

        private void EndZones(ulong id)
        {
            ZoneViewer view;
            if (!_showTc.TryGetValue(id, out view)) return;
            KeepSpheres(view, null);
            HideParts(BasePlayer.FindByID(id), view, new List<BaseEntity>());
            _showTc.Remove(id);
            if (_showTc.Count == 0) Unsubscribe(nameof(CanNetworkTo));
        }

        // Hidden parts stay on the server as they are, only this player's game does not get them. Spheres are only for who asked for them.
        private object CanNetworkTo(BaseNetworkable entity, BasePlayer player)
        {
            if (entity == null || entity.net == null || player == null) return null;
            ulong id = entity.net.ID.Value, owner;
            if (entity is SphereEntity) return _sphereOf.TryGetValue(id, out owner) && owner != player.userID ? (object)false : null;
            ZoneViewer view;
            return _showTc.TryGetValue(player.userID, out view) && view.Hidden.Contains(id) ? (object)false : null;
        }

        // for tools that aim on the server (R with the hammer): nobody may remove what he cannot see
        private bool HiddenFor(BasePlayer player, BaseEntity entity)
        {
            ZoneViewer view;
            return entity != null && entity.net != null && _showTc.TryGetValue(player.userID, out view) && view.Hidden.Contains(entity.net.ID.Value);
        }

        private void SelectZone(BasePlayer player, BuildingPrivlidge tc)
        {
            ZoneViewer view;
            if (tc == null || tc.net == null || !_showTc.TryGetValue(player.userID, out view)) return;
            view.Next = 0f;
            if (view.Tc == tc.net.ID.Value)
            {
                view.Tc = 0;
                HideParts(player, view, new List<BaseEntity>());
                SendReply(player, "Everything visible again.");
                return;
            }
            view.Tc = tc.net.ID.Value;
            view.Around = PartsAround(tc.transform.position);
            var others = Others(tc, view.Around);
            HideParts(player, view, others);
            SendReply(player, "Only what is connected to this tool cupboard: " + (view.Around.Count - others.Count) + " parts. " + others.Count + " others are hidden for you, nothing was removed. Hit it again for all.");
        }

        private static List<BaseEntity> PartsAround(Vector3 at)
        {
            var list = new List<BaseEntity>();
            foreach (var n in BaseNetworkable.serverEntities)
            {
                var e = n as BaseEntity;
                if (e != null && e.OwnerID != 0 && !(e is BasePlayer) && e.GetParentEntity() == null && Dist2D(e.transform.position, at) <= ZoneView) list.Add(e);
            }
            return list;
        }

        // what belongs to another building than this tool cupboard, or to none
        private static List<BaseEntity> Others(BuildingPrivlidge tc, List<BaseEntity> around)
        {
            return around.Where(e => e != null && !e.IsDestroyed && e.net != null && !(e is DecayEntity && ((DecayEntity)e).buildingID == tc.buildingID)).ToList();
        }

        // exactly these parts (with their locks and lights) are missing on the player's screen, all others come back
        private void HideParts(BasePlayer player, ZoneViewer view, List<BaseEntity> parts)
        {
            var want = new HashSet<ulong>();
            var gone = new List<BaseEntity>();                             // children before their parents
            foreach (var e in parts) AddTree(e, want, gone);
            var before = view.Hidden;
            if (want.SetEquals(before)) return;
            view.Hidden = want;
            var connection = player != null && player.net != null ? player.net.connection : null;
            if (connection == null || !player.IsConnected) return;
            foreach (var e in gone) if (!before.Contains(e.net.ID.Value)) e.DestroyOnClient(connection);
            foreach (var id in before)
            {
                if (want.Contains(id)) continue;
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity;
                if (e == null || e.IsDestroyed || e.GetParentEntity() != null || !player.net.subscriber.IsSubscribed(e.net.group)) continue;
                e.SendAsSnapshotWithChildren(player, false);
            }
        }

        private static void AddTree(BaseEntity e, HashSet<ulong> ids, List<BaseEntity> order)
        {
            if (e == null || e.IsDestroyed || e.net == null || e is BasePlayer) return;
            foreach (var child in e.children) AddTree(child, ids, order);
            if (ids.Add(e.net.ID.Value)) order.Add(e);
        }

        // one sphere per zone (null: none); a new one when the zone has grown
        private void KeepSpheres(ZoneViewer view, List<BuildingPrivlidge> near, ulong owner = 0)
        {
            foreach (var pair in view.Spheres.ToList())
            {
                Zone zone;
                var ball = pair.Value.FirstOrDefault();
                if (ball != null && !ball.IsDestroyed && near != null && near.Any(t => t.net.ID.Value == pair.Key) && _zones.TryGetValue(pair.Key, out zone)
                    && Mathf.Abs(ball.currentRadius - zone.Radius * 2f) < 0.05f && Vector3.Distance(ball.transform.position, zone.Centre) < 0.05f) continue;
                foreach (var one in pair.Value) if (one != null && !one.IsDestroyed) { _sphereOf.Remove(one.net.ID.Value); one.Kill(); }
                view.Spheres.Remove(pair.Key);
            }
            if (near == null) return;
            foreach (var tc in near)
            {
                var zone = _zones[tc.net.ID.Value];
                if (zone.Radius <= 0f || view.Spheres.ContainsKey(tc.net.ID.Value)) continue;
                var coloured = Spheres + ZoneSpheres[zone.Colour] + ".prefab";
                var balls = view.Spheres[tc.net.ID.Value] = new List<SphereEntity>();
                foreach (var prefab in new[] { coloured, coloured, Dome })
                {
                    var ball = GameManager.server.CreateEntity(prefab, zone.Centre) as SphereEntity;
                    if (ball == null) continue;
                    ball.enableSaving = false;
                    ball.currentRadius = ball.lerpRadius = zone.Radius * 2f;   // the game's "radius" is the width
                    ball.limitNetworking = true;                               // nobody gets it before it has its owner
                    ball.Spawn();
                    _sphereOf[ball.net.ID.Value] = owner;
                    ball.limitNetworking = false;
                    balls.Add(ball);
                }
            }
        }

        // the smallest easy sphere around everything the building blocks: from its middle to the farthest corner, plus TcRange
        private static float Around(List<OBB> boxes, out Vector3 centre)
        {
            centre = Vector3.zero;
            if (boxes.Count == 0) return 0f;
            var corners = new List<Vector3>();
            foreach (var b in boxes)
                for (int i = 0; i < 8; i++)
                    corners.Add(b.position + b.right * ((i & 1) == 0 ? b.extents.x : -b.extents.x) + b.up * ((i & 2) == 0 ? b.extents.y : -b.extents.y) + b.forward * ((i & 4) == 0 ? b.extents.z : -b.extents.z));
            var bounds = new Bounds(corners[0], Vector3.zero);
            foreach (var p in corners) bounds.Encapsulate(p);
            var middle = centre = bounds.center;
            return corners.Max(p => Vector3.Distance(p, middle)) + TcRange;
        }

        private void ZoneTick()
        {
            if (_showTc.Count == 0) { _zones.Clear(); return; }
            foreach (var id in _showTc.Keys.ToList())
            {
                var player = BasePlayer.FindByID(id);
                if (player == null || !CanUse(player)) { EndZones(id); continue; }
                bool changed = false;
                var near = new List<BuildingPrivlidge>();
                foreach (var building in BuildingManager.server.buildingDictionary.Values)
                {
                    var tc = building.buildingPrivileges != null && building.buildingPrivileges.Count > 0 ? building.GetDominatingBuildingPrivilege() : null;
                    if (tc != null && tc.net != null && Dist2D(tc.transform.position, player.transform.position) <= ZoneView) near.Add(tc);
                }
                if (near.Count > ZoneMax) near = near.OrderBy(t => Dist2D(t.transform.position, player.transform.position)).Take(ZoneMax).ToList();
                var view = _showTc[id];
                if (view.Tc != 0)
                {
                    var one = near.Where(t => t.net.ID.Value == view.Tc).ToList();
                    if (one.Count > 0) { near = one; HideParts(player, view, Others(one[0], view.Around)); }     // a wall gone can split the building
                    else if (!(BaseNetworkable.serverEntities.Find(new NetworkableId(view.Tc)) is BuildingPrivlidge)) { view.Tc = 0; HideParts(player, view, new List<BaseEntity>()); }   // it is gone: all again
                    else continue;                                         // too far away
                }
                foreach (var tc in near)
                {
                    var blocks = tc.GetBuilding().buildingBlocks;
                    ulong key = 0;
                    foreach (var b in blocks) if (b != null && b.net != null) key += b.net.ID.Value * 2654435761UL + 1;
                    Zone zone;
                    if (!_zones.TryGetValue(tc.net.ID.Value, out zone))
                    {
                        int free = Enumerable.Range(0, ZoneColours.Length).OrderBy(i => near.Count(t => _zones.ContainsKey(t.net.ID.Value) && _zones[t.net.ID.Value].Colour == i)).First();
                        _zones[tc.net.ID.Value] = zone = new Zone { Colour = free };
                    }
                    if (zone.Ring == null || zone.Key != key)
                    {
                        zone.Key = key;
                        zone.Parts = blocks.Count;
                        var boxes = blocks.Where(b => b != null && !b.IsDestroyed).Select(b => b.WorldSpaceBounds()).ToList();
                        zone.Ring = boxes.Count == 0 ? new List<Vector3>() : Dots(Outline(boxes, boxes.Min(b => b.position.y - b.extents.y)), 2f).Select(OnGround).ToList();
                        zone.Radius = Around(boxes, out zone.Centre);
                        changed = true;
                    }
                }
                KeepSpheres(view, view.Tc == 0 ? near : null, id);
                if (near.Count == 0 || !changed && Time.realtimeSinceStartup < view.Next) continue;
                view.Next = Time.realtimeSinceStartup + ZoneRedraw - 0.1f;
                AsAdmin(player, () => { foreach (var tc in near) DrawZone(player, tc, _zones[tc.net.ID.Value], view.Tc != 0, ZoneRedraw + 0.1f); });
            }
        }

        // text keeps its real colour in ddraw, lines turn black in the light of the world
        private static void DrawZone(BasePlayer player, BuildingPrivlidge tc, Zone zone, bool alone, float duration)
        {
            var colour = ZoneColours[zone.Colour];
            Action<Vector3, string> text = (at, what) => player.SendConsoleCommand("ddraw.text", duration, colour, at, what);
            if (!alone) foreach (var p in zone.Ring) text(p, "<size=22><b>•</b></size>");
            text(tc.transform.position + Vector3.up * 1.6f, "<size=18><b>TC</b></size>\n<size=13>" + zone.Parts + " parts</size>");
        }

        private Vector3 OnGround(Vector3 p) => new Vector3(p.x, GroundAt(p) + 0.4f, p.z);

        private static List<Vector3> Dots(List<KeyValuePair<Vector3, Vector3>> lines, float spacing)
        {
            var dots = new List<Vector3>();
            foreach (var line in lines)
            {
                int n = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(line.Key, line.Value) / 0.7f));
                for (int i = 0; i < n; i++)
                {
                    var p = Vector3.Lerp(line.Key, line.Value, (float)i / n);
                    if (dots.All(d => (d - p).sqrMagnitude >= spacing * spacing)) dots.Add(p);
                }
            }
            return dots;
        }

        // The game blocks everything within TcRange of any part of the building (box to box). At one height that is a rectangle
        // with round corners around each part; only the pieces outside of all others make the outline.
        private static List<KeyValuePair<Vector3, Vector3>> Outline(List<OBB> boxes, float level)
        {
            var lines = new List<KeyValuePair<Vector3, Vector3>>();
            var parts = new Dictionary<string, KeyValuePair<OBB, float>>();   // one per footprint: walls on several floors count once
            foreach (var b in boxes)
            {
                float up = Mathf.Max(0f, b.position.y - b.extents.y - level - 1f, level - b.position.y - b.extents.y);   // 1 m: what gets built has a height too
                float reach = TcRange * TcRange - up * up;
                if (reach <= 0f) continue;
                string at = b.position.x.ToString("F1") + "/" + b.position.z.ToString("F1") + "/" + b.forward.x.ToString("F1") + "/" + b.forward.z.ToString("F1") + "/" + b.extents.x.ToString("F1") + "/" + b.extents.z.ToString("F1");
                KeyValuePair<OBB, float> known;
                if (!parts.TryGetValue(at, out known) || known.Value < Mathf.Sqrt(reach)) parts[at] = new KeyValuePair<OBB, float>(b, Mathf.Sqrt(reach));
            }
            if (parts.Count == 0) return lines;
            // outer parts first: they cover most pieces, so the search below ends early
            var centre = new Vector3(boxes.Average(b => b.position.x), 0f, boxes.Average(b => b.position.z));
            var all = parts.Values.OrderByDescending(p => Dist2D(p.Key.position, centre)).ToList();
            var flat = all.Select(p => new[] { p.Key.position.x, p.Key.position.z, p.Key.right.x, p.Key.right.z, p.Key.extents.x, p.Key.forward.x, p.Key.forward.z, p.Key.extents.z, (p.Value - 0.15f) * (p.Value - 0.15f) }).ToArray();
            const int arc = 8;
            int cover = 0;                                                    // the part that covered the last piece mostly covers the next one too
            for (int k = 0; k < all.Count; k++)
            {
                var box = all[k].Key;
                var ring = new List<Vector3>();
                for (int corner = 0; corner < 4; corner++)
                {
                    Vector3 c = box.position + box.right * (corner == 0 || corner == 3 ? box.extents.x : -box.extents.x) + box.forward * (corner < 2 ? box.extents.z : -box.extents.z);
                    for (int i = 0; i <= arc; i++)
                    {
                        float a = (corner + (float)i / arc) * Mathf.PI / 2f;
                        ring.Add(c + (box.right * Mathf.Cos(a) + box.forward * Mathf.Sin(a)) * all[k].Value);
                    }
                }
                for (int i = 0; i < ring.Count; i++)
                {
                    Vector3 a = ring[i], z = ring[(i + 1) % ring.Count], mid = (a + z) / 2f;
                    bool inside = cover != k && Covers(flat[cover], mid.x, mid.z);
                    for (int o = 0; o < flat.Length && !inside; o++)
                        if (o != k && Covers(flat[o], mid.x, mid.z)) { inside = true; cover = o; }
                    a.y = z.y = level;
                    if (!inside) lines.Add(new KeyValuePair<Vector3, Vector3>(a, z));
                }
            }
            return lines;
        }

        // FlatDistance in plain numbers: position, right and half width, forward and half depth, reach squared
        private static bool Covers(float[] f, float x, float z)
        {
            x -= f[0];
            z -= f[1];
            float a = Math.Abs(x * f[2] + z * f[3]) - f[4], b = Math.Abs(x * f[5] + z * f[6]) - f[7];
            if (a < 0f) a = 0f;
            if (b < 0f) b = 0f;
            return a * a + b * b < f[8];
        }

        private static float FlatDistance(OBB box, Vector3 p)
        {
            Vector3 d = p - box.position;
            d.y = 0f;
            float x = Mathf.Max(0f, Mathf.Abs(Vector3.Dot(d, box.right)) - box.extents.x), z = Mathf.Max(0f, Mathf.Abs(Vector3.Dot(d, box.forward)) - box.extents.z);
            return Mathf.Sqrt(x * x + z * z);
        }

        // RCON: asks the game on both sides of every line whether that spot is blocked, before and after the base grows
        [ConsoleCommand("base.zonetest")]
        private void CcZoneTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || _testing) return;
            _testing = _quiet = true;
            ClearTest();
            var problems = new List<string>();
            string info = "";
            try
            {
                var at = new Vector3(0f, 700f, 400f);
                var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at + Vector3.up * 5f) as BasePlayer;
                bot.enableSaving = false;
                bot.userID = TestId;
                bot.UserIDString = TestId.ToString();
                bot.Spawn();
                BuildingBlock root = null;
                Action<string, float, float, float, float> build = (name, x, y, z, yaw) =>
                {
                    var e = (BuildingBlock)GameManager.server.CreateEntity("assets/prefabs/building core/" + name + ".prefab", at + new Vector3(x, y, z), YawQ(yaw));
                    e.OwnerID = TestId;
                    e.grounded = true;
                    e.Spawn();
                    if (root == null) { root = e; e.AttachToBuilding(BuildingManager.server.NewBuildingID()); } else e.AttachToBuilding(root);
                };
                Func<Vector3, bool> blocked = p => bot.GetBuildingPrivilege(new OBB(p, Quaternion.identity, new Bounds(Vector3.zero, Vector3.one * 0.02f)), false, 0f, null, false) != null;
                Action<string> compare = name =>
                {
                    Physics.SyncTransforms();
                    var boxes = root.GetBuilding().buildingBlocks.Select(b => b.WorldSpaceBounds()).ToList();
                    float low = boxes.Min(b => b.position.y - b.extents.y), high = boxes.Max(b => b.position.y + b.extents.y);
                    var lines = Outline(boxes, low);
                    int wrong = 0;
                    foreach (var line in lines)
                    {
                        Vector3 mid = (line.Key + line.Value) / 2f + Vector3.up * 0.5f;
                        var near = boxes.OrderBy(b => FlatDistance(b, mid)).First();
                        Vector3 outward = mid - near.ClosestPoint(mid);
                        outward.y = 0f;
                        outward.Normalize();
                        Vector3 beyond = mid + outward * 0.5f;   // in an inner corner the next part may reach there
                        if (!blocked(mid - outward * 0.5f) || blocked(beyond) != boxes.Any(b => FlatDistance(b, beyond) <= TcRange)) wrong++;
                    }
                    // the sphere: nothing outside of it is blocked, and it is no bigger than it has to be
                    Vector3 centre;
                    float radius = Around(boxes, out centre), gap = float.MaxValue;
                    for (int i = 0; i < 200; i++)
                    {
                        var way = UnityEngine.Random.onUnitSphere;
                        if (blocked(centre + way * (radius + 0.3f))) wrong++;
                        gap = Mathf.Min(gap, radius - boxes.Max(b => Vector3.Dot(b.ClosestPoint(centre + way * 1000f) - centre, way)) - TcRange);
                    }
                    if (gap > 1.5f) problems.Add(name + ": the sphere is " + gap.ToString("F1") + " m too big");
                    if (wrong > 0 || lines.Count == 0) problems.Add(name + ": " + wrong + " of " + lines.Count + " lines are not where the game blocks");
                    info += (info == "" ? "" : ", ") + name + " " + lines.Count + " lines, " + lines.Sum(l => Vector3.Distance(l.Key, l.Value)).ToString("F0") + " m, " + lines.Max(l => l.Key.x - at.x).ToString("F1") + " m to the side";
                };
                build("foundation/foundation", 0f, 0f, 0f, 0f);
                var tc = (BuildingPrivlidge)GameManager.server.CreateEntity(DeployPrefab("cupboard.tool"), at, Quaternion.identity);
                tc.OwnerID = TestId;
                tc.Spawn();
                tc.AttachToBuilding(root);
                compare("one foundation");
                for (int i = 1; i <= 6; i++) build("foundation/foundation", 3f * i, 0f, 0f, 0f);
                compare("arm of 7");
                for (int i = 1; i <= 8; i++) build("foundation/foundation", 18f, 0f, 3f * i, 0f);
                build("wall/wall", 18f, 0f, 25.5f, 270f);
                build("foundation/foundation", -4f, 0f, 1f, 30f);
                compare("corner, wall and a turned one");
                // backup of all of it, also parts without a cupboard and what is in the boxes
                var chest = (StorageContainer)GameManager.server.CreateEntity(DeployPrefab("box.wooden.large"), at + Vector3.up * 0.1f, Quaternion.identity);
                chest.OwnerID = TestId;
                chest.Spawn();
                Put(ItemManager.CreateByName("wood", 555), chest.inventory, 2);
                var plot = new Vector4(at.x, at.y, at.z, 80f);
                int parts = root.GetBuilding().buildingBlocks.Count, bases = BasesOf(bot).Count;
                if (!Backup(bot, plot, "test") || Backup(bot, plot, "test")) problems.Add("backup: not made, or made twice without a change");
                else
                {
                    var saved = _backups[TestId][0];
                    if (saved.Phases[0].Blocks != parts || !saved.Ents.Any(e => e.Items != null && e.Items.Any(i => i.N == "wood" && i.A == 555)) || BasesOf(bot).Count != bases) problems.Add("backup: " + saved.Phases[0].Blocks + " of " + parts + " parts, items or list wrong");
                    BackupCommand(bot, "1");
                    if (BasesOf(bot).Count != bases + 1) problems.Add("backup: does not come back into the list");
                }
                // undo and redo on the same plot
                {
                    ulong look;
                    System.Action<string, string, int> step = (what, part, blocks) =>
                    {
                        string said = UndoStep(bot, plot, what == "undo");
                        int now = PartsOn(plot, out look).Count(e => e is BuildingBlock);
                        if (!said.Contains(part) || now != blocks) problems.Add(what + ": " + now + " blocks instead of " + blocks + ", said: " + said);
                    };
                    _undo.Remove(TestId);
                    if (!UndoPoint(bot, plot, "test")) problems.Add("undo: no state kept");
                    int whole = PartsOn(plot, out look).Count(e => e is BuildingBlock), all0 = PartsOn(plot, out look).Count;
                    step("redo", "Nothing", whole);
                    foreach (var e in PartsOn(plot, out look)) if (!e.IsDestroyed) Vanish(e);           // like /clear
                    step("undo", "State 1 of 1", whole);
                    var back = PartsOn(plot, out look);
                    if (back.Count != all0 || !back.OfType<StorageContainer>().Any(x => x.inventory.GetAmount(ItemManager.FindItemDefinition("wood").itemid, false) == 555) || back.Any(e => e.OwnerID != TestId))
                        problems.Add("undo: " + back.Count + " things instead of " + all0 + ", or box or owner wrong");
                    step("redo", "Cleared", 0);
                    step("undo", "State 1 of 1", whole);
                    var gone = PartsOn(plot, out look).OfType<BuildingBlock>().First(e => e.ShortPrefabName == "wall");
                    gone.Kill();
                    step("undo", "State 2 of 2", whole);
                    step("undo", "Nothing older", whole);
                    step("redo", "State 1 of 2", whole - 1);
                    step("redo", "Nothing", whole - 1);
                    step("undo", "State 2 of 2", whole);
                    PartsOn(plot, out look).OfType<BuildingBlock>().First(e => e.ShortPrefabName == "wall").Kill();
                    PartsOn(plot, out look).OfType<BuildingBlock>().Last(e => e.ShortPrefabName == "foundation").Kill();
                    step("redo", "Nothing", whole - 2);
                    step("undo", "State 2 of 2", whole);
                    for (int i = 0; i < 9; i++) { PartsOn(plot, out look).OfType<BuildingBlock>().First(e => e.ShortPrefabName == "foundation").SetGrade((BuildingGrade.Enum)(1 + i % 4)); UndoPoint(bot, plot, "test " + i); }
                    if (_undo[TestId].List.Count != BackupsKept) problems.Add("undo: " + _undo[TestId].List.Count + " states kept");
                    // a step names its state: autosaves in between do not push it out, and the way back is exact too
                    Func<string> island = () => string.Join("|", PartsOn(plot, out look).Select(e => e.ShortPrefabName + e.transform.position.ToString("F1") + (e as BuildingBlock)?.grade + InventoryOf(e)?.itemList.Sum(x => x.amount)).OrderBy(x => x));
                    string was = island();
                    long left, again;
                    if (!UndoPoint(bot, plot, "a step", true)) problems.Add("goto: no state kept");
                    long mark = UndoMark(bot);
                    PartsOn(plot, out look).OfType<BuildingBlock>().First(e => e.ShortPrefabName == "wall").Kill();
                    for (int i = 0; i < 10; i++) { PartsOn(plot, out look).OfType<BuildingBlock>().First(e => e.ShortPrefabName == "foundation").SetGrade((BuildingGrade.Enum)(1 + i % 4)); UndoPoint(bot, plot, "autosave"); }
                    string changed = island(), told = GoTo(bot, plot, mark, out left);
                    if (mark == 0 || left == 0 || changed == was || island() != was) problems.Add("goto: not the state before the step, said: " + told);
                    told = GoTo(bot, plot, left, out again);
                    if (again != mark || island() != changed) problems.Add("goto: the way back is not exact, said: " + told);
                    told = GoTo(bot, plot, EmptyId(plot), out left);
                    if (left == 0 || island() != "") problems.Add("goto: the island is not empty, said: " + told);
                    told = GoTo(bot, plot, again, out left);
                    if (left != EmptyId(plot) || island() != was) problems.Add("goto: from the empty island, said: " + told);
                    GoTo(bot, plot, 1, out left);
                    if (left != 0 || island() != was) problems.Add("goto: an unknown state changed something");
                    // steps one after the other: as many as are pinned, all the way back with a change after each
                    var marks = new List<long>();
                    var looks = new List<string>();
                    for (int i = 0; i < BackupsKept; i++)
                    {
                        looks.Add(island());
                        UndoPoint(bot, plot, "a step", true);
                        marks.Add(UndoMark(bot));
                        PartsOn(plot, out look).OfType<BuildingBlock>().First(e => e.ShortPrefabName == "foundation").Kill();
                    }
                    for (int i = BackupsKept - 1; i >= 0; i--)
                    {
                        told = GoTo(bot, plot, marks[i], out left);
                        if (left == 0 || island() != looks[i]) problems.Add("goto: step " + i + " back, said: " + told);
                    }
                    var bare = new UndoList { List = Enumerable.Range(0, 3).Select(i => new UndoState()).ToList() };
                    GiveIds(bare);
                    if (bare.List[0].Id <= bare.List[1].Id || bare.List[1].Id <= bare.List[2].Id || bare.List[2].Id == 0) problems.Add("goto: the newest state of an old file does not get the highest id");
                    if (_undo[TestId].List.Count > 2 * BackupsKept + 1) problems.Add("goto: " + _undo[TestId].List.Count + " states kept");
                    _undo.Remove(TestId);
                    root = PartsOn(plot, out look).OfType<BuildingBlock>().First(e => e.ShortPrefabName == "foundation");
                    tc = PartsOn(plot, out look).OfType<BuildingPrivlidge>().First();
                }
                // a file cut off by a crash: the one before it is used, the broken one is kept
                const string file = "BaseManager_filetest";
                WriteSafe(file, new List<int> { 1 });
                WriteSafe(file, new List<int> { 1, 2 });
                WriteSafe(file, new List<int> { 1, 2, 3 });
                var good = ReadSafe<List<int>>(file);
                System.IO.File.WriteAllText(FileOf(file), "[1,2");
                var before = ReadSafe<List<int>>(file);
                if (good == null || good.Count != 3 || before == null || before.Count != 2) problems.Add("a broken file is not replaced by the one before it");
                foreach (var f in System.IO.Directory.GetFiles(Interface.Oxide.DataDirectory, file + "*")) System.IO.File.Delete(f);

                var watch = System.Diagnostics.Stopwatch.StartNew();
                for (int x = 0; x < 20; x++) for (int z = 0; z < 20; z++) build("foundation/foundation", 40f + 3f * x, 0f, 3f * z, 0f);
                watch.Restart();
                Vector3 middle;
                var all = root.GetBuilding().buildingBlocks.Select(b => b.WorldSpaceBounds()).ToList();
                float size = Around(all, out middle);
                int n = Dots(Outline(all, all.Min(b => b.position.y - b.extents.y)), 2f).Count;
                info += ", " + all.Count + " parts: " + n + " dots, sphere " + size.ToString("F0") + " m in " + watch.ElapsedMilliseconds + " ms";

                // two parts that do not touch, glued to one building: separated, the cupboard stays with its own part
                var glued = root;
                root = null;
                build("foundation/foundation", 0f, 0f, 90f, 0f);
                build("foundation/foundation", 3f, 0f, 90f, 0f);
                build("foundation/foundation", 12f, 0f, 90f, 0f);
                var first = root;
                var far = root.GetBuilding().buildingBlocks.OrderByDescending(b => b.transform.position.x).First();
                var own = (BuildingPrivlidge)GameManager.server.CreateEntity(DeployPrefab("cupboard.tool"), at + new Vector3(12f, 0f, 90f), Quaternion.identity);
                own.OwnerID = TestId;
                own.Spawn();
                own.AttachToBuilding(root);
                int split = Regroup(root.GetBuilding());
                if (split != 2 || first.buildingID == far.buildingID || own.buildingID != far.buildingID || first.GetBuilding().buildingBlocks.Count != 2) problems.Add("regroup: " + split + " groups, cupboard at " + own.buildingID + " instead of " + far.buildingID);
                if (Regroup(first.GetBuilding()) != 1) problems.Add("regroup: separates what is connected");
                foreach (var e in new BaseEntity[] { own, far }.Concat(first.GetBuilding().buildingBlocks.ToList())) e.Kill();
                root = glued;

                // selecting a cupboard: only the other building disappears, only for this player, and it comes back
                var mine = root;
                root = null;
                build("foundation/foundation", 0f, 0f, 60f, 0f);
                build("wall/wall", 0f, 0f, 61.5f, 270f);
                var other = root;
                root = mine;
                BeginZones(TestId);
                Func<BaseEntity, bool> sees = e => CanNetworkTo(e, bot) == null;   // the bot has no connection the game could be asked about
                watch.Restart();
                SelectZone(bot, tc);
                info += ", select " + watch.ElapsedMilliseconds + " ms";
                if (sees(other) || !HiddenFor(bot, other) || !sees(mine) || !sees(tc)) problems.Add("select: the wrong building is hidden");
                int away = _showTc[TestId].Hidden.Count;
                if (away != 3) problems.Add("select: " + away + " parts hidden instead of 3 (2 of the other building, 1 box without one)");
                if (other.IsDestroyed || !other.isSpawned) problems.Add("select: the hidden part is gone from the server");
                build("foundation/foundation", 0f, 0f, -30f, 0f);
                HideParts(bot, _showTc[TestId], Others(tc, _showTc[TestId].Around));
                SelectZone(bot, tc);
                if (!sees(other) || HiddenFor(bot, other)) problems.Add("select: does not come back");
                _zones[tc.net.ID.Value] = new Zone { Colour = 1, Centre = at, Radius = 20f };
                KeepSpheres(_showTc[TestId], new List<BuildingPrivlidge> { tc }, TestId);
                var balls = _showTc[TestId].Spheres.Values.First().ToList();
                var ball = balls.FirstOrDefault();
                if (balls.Count != 3 || !sees(ball) || BasePlayer.activePlayerList.Any(p => balls.Any(x => x.ShouldNetworkTo(p)))) problems.Add("sphere: missing, or others see it");
                EndZones(TestId);
                if (balls.Any(x => !x.IsDestroyed) || _sphereOf.Count > 0 && _showTc.Count == 0) problems.Add("sphere: stays behind");
            }
            catch (Exception e) { problems.Add(e.ToString()); }
            finally
            {
                EndZones(TestId);
                ClearTest();
                _bases.Remove(TestId);
                _backups.Remove(TestId);
                _backedUp.Remove(TestId);
                SaveData();
                WriteSafe(BackupFile, _backups);
                _testing = _quiet = false;
            }
            Puts("zonetest: " + (problems.Count == 0 ? "PASS, " : "FAIL\n  " + string.Join("\n  ", problems) + "\n  ") + info);
        }

        // ---------- self-check of the phases: RCON "base.phasetest" ----------

        // a bot builds out to an external and back, makes a mistake, tests a bunker, swaps a foundation; every phase must show
        // what belongs there and nothing else
        [ConsoleCommand("base.phasetest")]
        private void CcPhaseTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || _testing) return;
            _testing = true;
            ClearTest();
            _bases[TestId] = new List<BaseSave>();
            var problems = new List<string>();
            Action<bool, string> check = (ok, text) => { if (!ok) problems.Add(text); };
            const string core = "assets/prefabs/building core/", square = core + "foundation/foundation.prefab", triangle = core + "foundation.triangle/foundation.triangle.prefab", wall = core + "wall/wall.prefab";
            var at = new Vector3(0f, 700f, 200f);
            BasePlayer bot = null;
            try
            {
                bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at + Vector3.up * 5f) as BasePlayer;
                bot.enableSaving = false;
                bot.userID = TestId;
                bot.UserIDString = TestId.ToString();
                bot.Spawn();
                BaseEntity root = null;
                Func<string, float, float, float, float, int, BaseEntity> build = (prefab, x, y, z, yaw, grade) =>
                {
                    var e = GameManager.server.CreateEntity(prefab, at + new Vector3(x, y, z), YawQ(yaw));
                    e.OwnerID = TestId;
                    ((StabilityEntity)e).grounded = true;
                    e.Spawn();
                    var block = (BuildingBlock)e;
                    block.ChangeGradeAndSkin((BuildingGrade.Enum)grade, 0, false, true);
                    if (root == null) { root = e; block.AttachToBuilding(BuildingManager.server.NewBuildingID()); } else block.AttachToBuilding((DecayEntity)root);
                    TrackBuilt(bot, e);
                    return e;
                };
                Action<BaseEntity> kill = e => e.Kill();
                var b = new BaseSave { Name = "phasetest" };
                var s = OpenSession(bot, b);
                s.Tracking = true;
                Func<int, List<Ent>> shown = k =>
                {
                    var st = Replay(b, b.Phases[k].End);
                    return b.Ents.Where(e => st.ContainsKey(e.Id) && st[e.Id].Built).ToList();
                };
                Func<BaseEntity, Vector3> local = e => LocalOf(s, e.transform.position);
                Func<List<Ent>, string, Vector3, int> count = (list, prefab, p) => list.Count(e => e.Prefab == prefab && (new Vector3(e.X, e.Y, e.Z) - p).sqrMagnitude < 0.01f);

                // phase 0: base, way out, external, back again
                build(square, 0f, 0f, 0f, 0f, 2);
                build(square, 3f, 0f, 0f, 0f, 2);
                var bunker = build(wall, -1.5f, 0f, 0f, 0f, 2);
                check(!BasesOf(bot).Contains(b), "an unsaved recording is in the list");
                var way = new[] { build(square, 6f, 0f, 0f, 0f, 0), build(square, 9f, 0f, 0f, 0f, 0), build(square, 12f, 0f, 0f, 0f, 0) };
                var arm = build(square, 9f, 0f, 3f, 0f, 0);
                var external = build(square, 15f, 0f, 0f, 0f, 2);
                Vector3 wayAt = local(way[1]), armAt = local(arm), externalAt = local(external), bunkerAt = local(bunker);
                check(SaveRunning(bot, s) && b.Phases.Count == 1 && b.Phases[0].Open, "the autosave did not write an open phase");
                kill(arm);
                foreach (var e in way) kill(e);
                external.GetComponent<DecayEntity>().AttachToBuilding(BuildingManager.server.NewBuildingID()); // the game splits it off a moment later
                var wrong = build(wall, 3f, 0f, -1.5f, 270f, 2);
                Vector3 wrongAt = local(wrong);
                build(wall, 0f, 0f, -1.5f, 270f, 2);
                kill(wrong);
                kill(bunker);                         // open the bunker, close it again in twig, upgrade
                bunker = build(wall, -1.5f, 0f, 0f, 0f, 0);
                ((BuildingBlock)bunker).ChangeGradeAndSkin(BuildingGrade.Enum.Stone, 0, false, true);
                var later = build(square, 0f, 0f, -3f, 0f, 2);
                Vector3 laterAt = local(later);
                check(SavePhase(bot, s, null, false) == Saved.Done && b.Phases.Count == 1 && !b.Phases[0].Open, "saving did not replace the autosave");
                var now = shown(0);
                check(now.Count == 6, "phase 0 shows " + now.Count + " parts instead of 6");
                check(count(now, square, externalAt) == 1, "the external is missing");
                check(count(b.Ents, square, wayAt) == 1 && count(now, square, wayAt) == 0, "the way out is not shown while building, or it stays");
                check(count(b.Ents, square, armAt) == 0, "a part beside the way out is shown");
                check(count(b.Ents, wall, wrongAt) == 0, "the wrong wall is shown");
                check(count(b.Ents, wall, bunkerAt) == 1 && b.Events.Count(ev => ev.E == s.Map[bunker.net.ID.Value]) == 1, "the bunker wall is not one part that always stood there");
                check(Replay(b, b.Events.Count)[s.Map[bunker.net.ID.Value]].Grade == 2, "the bunker wall has the wrong grade");
                check(b.Ents.First(e => e.Id == s.Map[external.net.ID.Value]).Group != b.Ents.First(e => e.Id == s.Map[bunker.net.ID.Value]).Group, "external and main base are one building");

                // phase 1: bunker tested again, a foundation of phase 0 swapped for a triangle: part of the build
                kill(bunker);
                bunker = build(wall, -1.5f, 0f, 0f, 0f, 2);
                check(SavePhase(bot, s, null, false) == Saved.NoChanges, "taking away and putting back counts as a change");
                kill(later);
                var tri = build(triangle, 0f, 0f, -1.5f, 180f, 2);
                Vector3 triAt = local(tri);
                check(SavePhase(bot, s, "Swap", false) == Saved.Asked, "no question about the removed foundation");
                Answer(bot, false);
                check(b.Phases.Count == 2, "phase 1 was not saved");
                check(count(shown(0), square, laterAt) == 1 && count(shown(0), triangle, triAt) == 0, "phase 0 does not show the old foundation");
                check(count(shown(1), square, laterAt) == 0 && count(shown(1), triangle, triAt) == 1, "phase 1 does not show the new foundation");

                // phase 2: the triangle was a mistake after all
                kill(tri);
                build(wall, 4.5f, 0f, 0f, 180f, 2);
                check(SavePhase(bot, s, null, false) == Saved.Asked, "no question about the removed triangle");
                Answer(bot, true);
                check(b.Phases.Count == 3 && count(b.Ents, triangle, triAt) == 0, "the mistake is still shown in an earlier phase");

                // the previews put exactly that into the world, and the base comes back
                Func<List<string>> world = () => BaseNetworkable.serverEntities.OfType<BuildingBlock>().Where(e => e.OwnerID == TestId && !e.IsDestroyed).Select(e => e.ShortPrefabName + e.grade + (e.transform.position - at).ToString("0.0")).OrderBy(x => x).ToList();
                var before = world();
                for (int k = 0; k < 3; k++)
                {
                    PreviewInPlace(bot, s, k + 1);
                    var job = JobOf(bot);
                    job.XRay = false;
                    bool out0 = false;
                    while (job.Cursor < job.Target)
                    {
                        Step(job, true);
                        if (job.Live.Values.Any(e => e != null && !e.IsDestroyed && (LocalOf(s, e.transform.position) - externalAt).sqrMagnitude < 0.01f) && job.Live.Values.Any(e => e != null && !e.IsDestroyed && (LocalOf(s, e.transform.position) - wayAt).sqrMagnitude < 0.01f)) out0 = true;
                    }
                    XRay(job);
                    check(k > 0 || out0, "the preview does not show the way out to the external");
                    check(world().Count == shown(k).Count, "the preview of phase " + k + " has " + world().Count + " parts instead of " + shown(k).Count);
                    RestoreBase(bot, job);
                    check(world().SequenceEqual(before), "after the preview of phase " + k + " the base is not the same");
                    check(s.Tracking, "recording does not go on after the preview");
                }

                // a teammate records the same building: scan takes all of it once, and a preview by the first one does not break it
                var mate = new Session { Base = new BaseSave { Name = "mate" }, Tracking = true };
                _sessions[TestId + 1] = mate;
                var parts = BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => e.OwnerID == TestId && Savable(e)).ToList();
                check(Record(mate, parts) == parts.Count && Record(mate, parts) == 0, "the scan does not take every part exactly once");
                var chest = GameManager.server.CreateEntity(DeployPrefab("box.wooden.large"), at, Quaternion.identity);
                chest.OwnerID = TestId;
                chest.Spawn();
                TrackBuilt(bot, chest);
                Put(ItemManager.CreateByName("wood", 777), InventoryOf(chest), 3);
                PreviewInPlace(bot, s, 1);
                check(mate.Held, "the teammate's recording is not held during the preview");
                RestoreBase(bot, JobOf(bot));
                check(!mate.Held && mate.Pending.Count == parts.Count && mate.Map.Keys.Count(id => BaseNetworkable.serverEntities.Find(new NetworkableId(id)) != null) == parts.Count, "the teammate's recording is broken after the preview");
                var again = BaseNetworkable.serverEntities.OfType<BoxStorage>().FirstOrDefault(e => e.OwnerID == TestId && !e.IsDestroyed);
                check(again != null && again.inventory.GetAmount(ItemManager.FindItemDefinition("wood").itemid) == 777, "the box is empty after the preview");
                check(SavePhase(bot, s, null, false) == Saved.Done, "the box was not saved");
                Func<Ent> kept = () => b.Ents.First(e => e.Items != null);
                check(kept().Items.Count == 1 && kept().Items[0].A == 777, "the phase was saved without what is in the box");
                Put(ItemManager.CreateByName("stones", 333), InventoryOf(again), 4);
                check(SavePhase(bot, s, null, false) == Saved.NoChanges && kept().Items.Count == 2, "a box filled after the save is not saved");
                Put(ItemManager.CreateByName("cloth", 55), InventoryOf(again), 5);
                SaveRunning(bot, s);
                check(kept().Items.Count == 3, "the autosave does not take what is in the box");
                PreviewInPlace(bot, s, b.Phases.Count);
                FinishJob(JobOf(bot));
                var ghost = BaseNetworkable.serverEntities.OfType<BoxStorage>().FirstOrDefault(e => e.OwnerID == TestId && !e.IsDestroyed);
                check(ghost != null && ghost.inventory.itemList.Count == 3, "the preview shows an empty box");
                if (JobOf(bot) != null) RestoreBase(bot, JobOf(bot));
                _sessions.Remove(TestId + 1);

                // found again after a restart, and saving then changes nothing
                _sessions.Remove(TestId);
                var copy = Continue(bot, b);
                s = SessionOf(bot);
                check(copy != null && copy.Matched == copy.Total && s.Tracking, "the standing base is not found again: " + (copy == null ? "none" : copy.Matched + "/" + copy.Total));
                check(SavePhase(bot, s, null, false) == Saved.NoChanges, "saving after a restart finds changes");

                // built on and torn down, autosaved, then back to the end of the last phase
                int phases = b.Phases.Count, last = phases - 1;
                var stood = world();
                check(PhaseBefore(s) == last - 1, "nothing changed: back goes to phase " + PhaseBefore(s));
                root = BaseNetworkable.serverEntities.OfType<BuildingBlock>().First(e => e.OwnerID == TestId && !e.IsDestroyed);
                build(square, 0f, 0f, 6f, 0f, 2);
                SaveRunning(bot, s);
                kill(BaseNetworkable.serverEntities.OfType<BuildingBlock>().First(e => e.OwnerID == TestId && !e.IsDestroyed && e != root && s.Map.ContainsKey(e.net.ID.Value)));
                build(square, 3f, 0f, 6f, 0f, 2);
                check(PhaseBefore(s) == last, "changed: back goes to phase " + PhaseBefore(s));
                check(BackToPhase(bot, s, last), "back to the last phase was refused");
                s = SessionOf(bot);
                check(world().SequenceEqual(stood) && b.Phases.Count == phases && !IsOpen(b) && s.Tracking, "back to the last phase: " + world().Count + " parts instead of " + stood.Count + ", " + b.Phases.Count + " phases, recording " + s.Tracking);
                check(SavePhase(bot, s, null, false) == Saved.NoChanges, "saving after going back finds changes");

                // two parts of earlier phases gone: one was a mistake, the other one belongs to the build
                root = BaseNetworkable.serverEntities.OfType<BuildingBlock>().First(e => e.OwnerID == TestId && !e.IsDestroyed);
                var pair2 = new[] { build(square, 0f, 0f, 9f, 0f, 2), build(square, 6f, 0f, 9f, 0f, 2) };
                check(SavePhase(bot, s, null, false) == Saved.Done, "the two parts were not saved");
                var ids = pair2.Select(e => s.Map[e.net.ID.Value]).ToArray();
                int with = b.Phases.Count - 1;
                foreach (var e in pair2) kill(e);
                check(SavePhase(bot, s, null, false) == Saved.Asked && s.Ask.Earlier.SetEquals(ids), "no question about the two parts");
                var eye = at + new Vector3(3f, 4f, 0f);
                check(AimedMistake(s, s.Ask, eye, (MiddleOf(s, b.Ents.First(e => e.Id == ids[1]), b.Ents.ToDictionary(e => e.Id)) - eye).normalized) == ids[1] && AimedMistake(s, s.Ask, eye, Vector3.back) == -1, "looking at a gone part finds another one");
                SwitchMistake(s, s.Ask, ids[1]);
                Answer(bot, false, true);
                var showed = shown(with);
                check(b.Phases.Count == with + 2 && showed.All(e => e.Id != ids[0]) && showed.Any(e => e.Id == ids[1]) && shown(with + 1).All(e => e.Id != ids[1]), "one mistake, one wanted: the phases show something else");
            }
            catch (Exception e) { problems.Add(e.ToString()); }
            _quiet = true;
            try
            {
                Job left;
                if (_jobs.TryGetValue(TestId, out left)) EndJob(left);
                ClearTest();
                if (bot != null && !bot.IsDestroyed) bot.Kill();
            }
            catch (Exception e) { problems.Add("clean up: " + e); }
            finally { _quiet = _testing = false; }
            _bases.Remove(TestId);
            _sessions.Remove(TestId);
            _ui.Remove(TestId);
            SaveData();
            Puts("phasetest: " + (problems.Count == 0 ? "PASS" : "FAIL\n  " + string.Join("\n  ", problems.ToArray())));
        }

        // a made-up building of about this many parts in the frame of its first foundation, turned and moved
        private static BaseSave MadeUp(string name, int parts, int seed, float yaw = 0f, float x = 0f, float z = 0f)
        {
            var b = new BaseSave { Name = name, Finished = true };
            var dice = new System.Random(seed);
            float sin = Mathf.Sin(yaw * Mathf.Deg2Rad), cos = Mathf.Cos(yaw * Mathf.Deg2Rad);
            Action<string, float, float, float, float> add = (prefab, px, py, pz, turn) =>
            {
                b.Ents.Add(new Ent { Id = b.NextId, Prefab = prefab, X = x + px * cos + pz * sin, Y = py, Z = z - px * sin + pz * cos, RY = Mathf.Repeat(turn + yaw, 360f) });
                b.Events.Add(new Ev { E = b.NextId++, T = 0, G = 2 });
            };
            add("cupboard", 1f, 0.1f, 0.7f, 90f);
            for (int i = 0; b.NextId < parts; i++)
            {
                int wide = 5 + seed % 5;
                float px = i % wide * 3f, pz = i / wide % 8 * 3f, py = i / (wide * 8) * 3f;
                add(i < wide * 8 ? "foundation" : dice.Next(3) > 0 ? "floor" : "floor.frame", px, py, pz, 0f);
                for (int side = 0; side < 4; side++) if (dice.Next(3) > 0) add(dice.Next(4) == 0 ? "doorway" : "wall", px + (side == 0 ? 1.5f : side == 2 ? -1.5f : 0f), py, pz + (side == 1 ? 1.5f : side == 3 ? -1.5f : 0f), side * 90f);
                if (dice.Next(3) == 0) add("box" + dice.Next(5), px + (float)dice.NextDouble(), py + 0.1f, pz + (float)dice.NextDouble(), dice.Next(360));
            }
            b.Phases.Add(new Phase { End = b.Events.Count, Blocks = b.NextId, Saved = "2026-01-01 10:00" });
            return b;
        }

        // RCON: the saves of one building are one entry in the list, a finished base that is changed stays as it was
        [ConsoleCommand("base.versiontest")]
        private void CcVersionTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || _testing) return;
            _testing = true;
            ClearTest();
            var problems = new List<string>();
            Action<bool, string> check = (ok, text) => { if (!ok) problems.Add(text); };
            var at = new Vector3(0f, 700f, 700f);
            BasePlayer bot = null;
            string times = "";
            try
            {
                // the last parts removed, as many new ones somewhere else
                Func<BaseSave, float, BaseSave> changed = (b, share) =>
                {
                    int n = (int)(b.Ents.Count * share);
                    for (int i = 0; i < n; i++)
                    {
                        b.Events.Add(new Ev { E = b.Ents[b.Ents.Count - 1 - i * 2].Id, T = 2 });
                        b.Ents.Add(new Ent { Id = b.NextId, Prefab = "wall", X = 200f + i * 3f });
                        b.Events.Add(new Ev { E = b.NextId++, T = 0 });
                    }
                    b.Phases[0].End = b.Events.Count;
                    return b;
                };
                Func<BaseSave, string, BaseSave> saved = (b, when) => { b.Phases[0].Saved = when; return b; };
                Func<List<BaseSave>, string> entries = x => { var heads = HeadsOf(x); return string.Join(" ", x.Select(b => b.Name + ">" + heads[b].Name).ToArray()); };

                var list = new List<BaseSave> { MadeUp("schnee", 400, 1), MadeUp("whole-build", 400, 1, 90f, 5f, 3f), MadeUp("autosave-build_schnee", 390, 1, 33f, -7.3f, 2.1f), changed(MadeUp("build6", 400, 1, 210f, 1.7f, 9f), 0.25f),
                    MadeUp("wueste", 400, 2), MadeUp("schnee2", 400, 1), MadeUp("build7", 400, 3), changed(MadeUp("build8", 400, 1, 12f), 0.45f), new BaseSave { Name = "empty" }, new BaseSave { Name = "build9" } };
                string got = entries(list);
                check(got == "schnee>schnee whole-build>schnee autosave-build_schnee>schnee build6>schnee wueste>wueste schnee2>schnee2 build7>build7 build8>build8 empty>empty build9>build9", "wrong entries: " + got);
                check(FamilyOf(HeadsOf(list), list[3]).Count == 4 && FamilyOf(HeadsOf(list), list[3])[0] == list[0], "the versions of a base are not found from one of them");
                list = new List<BaseSave> { saved(MadeUp("build1", 100, 4), "2026-01-01 10:00"), saved(MadeUp("autosave", 100, 4, 45f), "2026-01-03 10:00"), saved(MadeUp("found-build-2", 100, 4, 80f), "2026-01-02 10:00") };
                check(entries(list) == "build1>autosave autosave>autosave found-build-2>autosave", "without a name from the player: " + entries(list));
                foreach (var ev in list[1].Events.ToList()) list[1].Events.Add(new Ev { E = ev.E, T = 2 });
                check(entries(list) == "build1>found-build-2 autosave>autosave found-build-2>found-build-2", "a changed save is not looked at again: " + entries(list));
                check(IsAutoName("build12") && IsAutoName("before-load") && !IsAutoName("building") && !IsAutoName("build6b") && !IsAutoName("whole-build-mine"), "names of the server and of the player are mixed up");

                // the same build again
                var one = MadeUp("a", 300, 5);
                var copy = MadeUp("b", 300, 5, 137f, 4.4f, -8.2f);
                check(SameBuild(one, copy), "a turned copy is not the same build");
                copy.Ents[9].Items = new List<Stored> { new Stored { N = "wood" } };
                check(!SameBuild(one, copy), "other contents count as the same build");
                copy.Ents[9].Items = null;
                copy.Events[20].G = 3;
                check(!SameBuild(one, copy), "another grade counts as the same build");
                copy.Events[20].G = 2;
                copy.Ents[copy.Ents.FindIndex(e => e.Prefab == "wall")].RY += 180f;
                check(!SameBuild(one, copy), "a turned wall counts as the same build");

                // 40 saves of 1000 parts, half of them named by the server
                list = Enumerable.Range(0, 40).Select(i => MadeUp(i % 2 == 0 ? "base" + i : "build" + i, 1000, i / 4, i * 17f, i, -i)).ToList();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                int count = HeadsOf(list).Count(p => p.Key == p.Value);
                double first = watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                HeadsOf(list);
                double again = watch.Elapsed.TotalMilliseconds;
                changed(list[7], 0.02f);
                changed(list[8], 0.02f);
                watch.Restart();
                HeadsOf(list);
                double two = watch.Elapsed.TotalMilliseconds;
                times = " 40 bases: at the start " + first.ToString("0.0") + " ms, list opened " + again.ToString("0.0") + " ms, after two changes " + two.ToString("0.0") + " ms";
                check(count == 20, count + " entries for 40 saves instead of 20");
                check(again < 10 && two < 40, "too slow");           // the first look is done when the plugin starts

                // another version becomes the main one: names change, no save is lost
                bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at + Vector3.up * 5f) as BasePlayer;
                bot.enableSaving = false;
                bot.userID = TestId;
                bot.UserIDString = TestId.ToString();
                bot.Spawn();
                BaseSave main = MadeUp("main", 100, 6), rework = MadeUp("build3", 100, 6, 20f), slot = MadeUp("autosave", 100, 6, 50f);
                slot.Quick = true;
                _bases[TestId] = list = new List<BaseSave> { main, rework, slot };
                _votes[TestId + "|main"] = new Dictionary<ulong, int> { { 1, 7 } };
                MakeMain(bot, rework);
                check(_votes.ContainsKey(TestId + "|main") && !_votes.ContainsKey(TestId + "|earlier-build"), "make main: the votes stay with the old version");
                DropVotes(TestId + "|main");
                check(rework.Name == "main" && main.Name == "earlier-build" && list.Count == 3, "make main: " + entries(list));
                MakeMain(bot, slot);
                check(slot.Name == "autosave" && list.Count == 4 && list[3].Name == "main" && rework.Name == "earlier-build-2" && HeadsOf(list).Values.Distinct().Count() == 1, "make main of an autosave: " + entries(list));

                // a finished base that stands is built on: it stays, the new recording has all of it
                _bases[TestId] = new List<BaseSave>();
                _testPlot = new Vector4(at.x, at.y, at.z, 30f);
                Func<float, BaseEntity, BaseEntity> put = (px, onto) =>
                {
                    var e = GameManager.server.CreateEntity("assets/prefabs/building core/foundation/foundation.prefab", at + new Vector3(px, 0f, 0f));
                    e.OwnerID = TestId;
                    ((StabilityEntity)e).grounded = true;
                    e.Spawn();
                    if (onto == null) ((DecayEntity)e).AttachToBuilding(BuildingManager.server.NewBuildingID()); else ((DecayEntity)e).AttachToBuilding((DecayEntity)onto);
                    return e;
                };
                Func<BaseSave, int> standing = b => Replay(b, b.Events.Count).Count(p => p.Value.Built);
                NewDraft(bot);
                BaseEntity start = null;
                for (int i = 0; i < 6; i++) { var e = put(i * 3f, start); start = start ?? e; TrackBuilt(bot, e); }
                TrackBuilt(bot, put(-9f, null));      // stands apart
                Rename(bot, SessionOf(bot).Base, "fertig");
                check(SavePhase(bot, SessionOf(bot), "all", true, true) == Saved.Done, "the base is not saved");
                var done = SessionOf(bot).Base;
                ulong stamp = StampOf(done);
                var more = put(18f, start);
                Rework(bot, SessionOf(bot), more);
                TrackBuilt(bot, more);
                var draft = SessionOf(bot);
                check(SavePhase(bot, draft, null, false, true) == Saved.Done && draft.Base != done && standing(draft.Base) == 8, "the changed base has " + standing(draft.Base) + " parts instead of 8");
                check(StampOf(done) == stamp && done.Finished && standing(done) == 7, "the finished base was changed");
                check(HeadsOf(BasesOf(bot))[draft.Base] == done && VersionText(bot, draft.Base) != "", "the changed base is not a version of the finished one");
            }
            catch (Exception e) { problems.Add(e.ToString()); }
            finally
            {
                _testPlot = null;
                _sessions.Remove(TestId);
                _ui.Remove(TestId);
                ClearTestParts();
                if (bot != null && !bot.IsDestroyed) bot.Kill();
                _bases.Remove(TestId);
                SaveData();
                _testing = false;
            }
            Puts("base.versiontest: " + (problems.Count == 0 ? "PASS" : "FAIL\n" + string.Join("\n", problems)) + times);
        }

        // RCON: a new base is recorded while another one stands on the plot
        [ConsoleCommand("base.oldtest")]
        private void CcOldTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || _testing) return;
            _testing = true;
            ClearTest();
            _bases[TestId] = new List<BaseSave>();
            var problems = new List<string>();
            Action<bool, string> check = (ok, text) => { if (!ok) problems.Add(text); };
            var at = new Vector3(0f, 700f, 700f);
            BasePlayer bot = null;
            try
            {
                bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at + Vector3.up * 5f) as BasePlayer;
                bot.enableSaving = false;
                bot.userID = TestId;
                bot.UserIDString = TestId.ToString();
                bot.Spawn();
                _testPlot = new Vector4(at.x, at.y, at.z, 30f);
                const string foot = "foundation/foundation", wall = "wall/wall";
                Func<string, float, float, BaseEntity, BaseEntity> put = (name, x, z, onto) =>
                {
                    bool block = name.Contains("/");
                    var e = GameManager.server.CreateEntity(block ? "assets/prefabs/building core/" + name + ".prefab" : DeployPrefab(name), at + new Vector3(x, block ? 0f : 0.1f, z));
                    e.OwnerID = TestId;
                    if (e is StabilityEntity) ((StabilityEntity)e).grounded = true;
                    e.Spawn();
                    if (onto == null) ((DecayEntity)e).AttachToBuilding(BuildingManager.server.NewBuildingID()); else ((DecayEntity)e).AttachToBuilding((DecayEntity)onto);
                    return e;
                };
                Func<string, float, float, BaseEntity, BaseEntity> build = (name, x, z, onto) => { var e = put(name, x, z, onto); TrackBuilt(bot, e); return e; };
                Func<BaseSave, int> parts = x => Replay(x, x.Events.Count).Count(p => p.Value.Built);
                Func<List<BaseEntity>> all = () => IslandParts(_testPlot.Value, e => e.OwnerID == TestId && Savable(e));

                // the old one, recorded and saved
                NewDraft(bot);
                var a = build(foot, 0f, 0f, null);
                build(foot, 3f, 0f, a);
                build(wall, 1.5f, 0f, a);
                SavePhase(bot, SessionOf(bot), "old", false, true);
                var oldBase = SessionOf(bot).Base;
                check(parts(oldBase) == 3, "the first base has " + parts(oldBase) + " parts");

                // a new one beside it: a box and a wall in the old one are not part of it, a foundation that touches it is
                NewDraft(bot);
                var s = SessionOf(bot);
                check(s.Base != oldBase && s.Old?.Count == 3, "start: " + s.Old?.Count + " old parts instead of 3");
                build("box.wooden.large", 0f, 0f, a);
                check(s.Map.Count == 0, "a box in the old base is recorded");
                var n = build(foot, 15f, 0f, null);
                build(wall, 15f, 1.5f, n);
                build(wall, 0f, 1.5f, a);
                check(s.Map.Count == 2, s.Map.Count + " parts recorded instead of 2");
                build(foot, 6f, 0f, a);
                check(SavePhase(bot, s, "new", false, true) == Saved.Done && parts(s.Base) == 3, "phase 0 of the new base has " + parts(s.Base) + " parts instead of 3");
                check(parts(oldBase) == 3, "the old base changed");

                // scan: what stands without a record joins, the old one only when asked twice
                put(foot, 15f, 9f, null);
                int left;
                check(Scan(s, all(), out left) == 1 && left == 5, "scan takes the old base, or not the new part: " + left + " left out");
                check(Scan(s, all(), out left) == 0 && left == 5, "the next scan takes the old base");
                check(Scan(s, all(), out left) == 5 && left == 0, "the second scan in a row does not take the old base");

                // everything of the new one torn down while he looks at the old one: that one is not saved in its place
                NewDraft(bot);
                s = SessionOf(bot);
                var lone = build(foot, -15f, 0f, null);
                s.Map.Remove(lone.net.ID.Value);
                lone.Kill();
                check(Snapshot(bot, s, null).Count == 0, "the old base is taken when nothing of the new one stands");

                // which part is missing, where and why
                var lost = new Job { Player = bot, Owner = TestId, Base = new BaseSave { Name = "lost" }, O = at, ByEnt = new Dictionary<int, Ent>(), S = new Session() };
                lost.ByEnt[0] = new Ent { Id = 0, Parent = -1, Prefab = DeployPrefab("cupboard.tool") };
                lost.ByEnt[1] = new Ent { Id = 1, Parent = -1, Prefab = DeployPrefab("box.wooden.large"), X = 3f, Y = 3f, Z = 3f };
                lost.ByEnt[2] = new Ent { Id = 2, Parent = 1, Prefab = DeployPrefab("lock.code") };
                for (int i = 0; i < 3; i++) lost.St[i] = new State { Built = true };
                lost.Live[0] = put("cupboard.tool", 0f, 0f, null);
                string first = MissingText(lost, 1), second = MissingText(lost, 2);
                check(MissingOf(lost).Count == 2 && first.Contains("Large Wood Box</color>, 4 m north-east of the tool cupboard, 3 m higher"), "missing part: " + first);
                check(second.Contains("Code Lock") && second.Contains("the Large Wood Box it belongs on is missing"), "missing lock: " + second);

                // begun by itself with a box in a base nobody recorded: that base is meant
                foreach (var e in all()) e.Kill();
                _sessions.Remove(TestId);
                a = put(foot, 0f, 0f, null);
                put(foot, 3f, 0f, a);
                put(foot, 15f, 0f, null);
                var box = put("box.wooden.large", 0f, 0f, a);
                NewDraft(bot, box.net.ID.Value, true);
                s = SessionOf(bot);
                check(s.Old?.Count == 3, "begun by itself: " + s.Old?.Count + " old parts instead of 3");
                TrackBuilt(bot, box);
                check(SavePhase(bot, s, "auto", false, true) == Saved.Done && parts(s.Base) == 3, "begun by itself: " + parts(s.Base) + " parts instead of 3");
            }
            catch (Exception e) { problems.Add(e.ToString()); }
            finally
            {
                _testPlot = null;
                _sessions.Remove(TestId);
                ClearTestParts();
                if (bot != null && !bot.IsDestroyed) bot.Kill();
                _bases.Remove(TestId);
                SaveData();
                _testing = false;
            }
            Puts("base.oldtest: " + (problems.Count == 0 ? "PASS" : "FAIL\n" + string.Join("\n", problems)));
        }

        // RCON: change a saved base and keep or discard it, name and photo along with it, and power for what is loaded
        [ConsoleCommand("base.edittest")]
        private void CcEditTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || _testing) return;
            _testing = true;
            ClearTest();
            _bases[TestId] = new List<BaseSave>();
            var problems = new List<string>();
            Action<bool, string> check = (ok, text) => { if (!ok) problems.Add(text); };
            // base.edittest my big base
            if (arg.HasArgs(1)) check(Typed(arg, 0) == "my big base" && Typed(arg, 1) == "big base" && Typed(arg, 5) == "", "typed text arrives as '" + Typed(arg, 0) + "'");
            var at = new Vector3(0f, 700f, 700f);
            BasePlayer bot = null;
            try
            {
                bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at + Vector3.up * 5f) as BasePlayer;
                bot.enableSaving = false;
                bot.userID = TestId;
                bot.UserIDString = TestId.ToString();
                bot.Spawn();
                BaseEntity root = null;
                Func<string, float, float, BaseEntity> build = (name, x, z) =>
                {
                    var e = GameManager.server.CreateEntity(name.Contains("/") ? "assets/prefabs/building core/" + name + ".prefab" : DeployPrefab(name), at + new Vector3(x, name.Contains("/") ? 0f : 0.05f, z));
                    e.OwnerID = TestId;
                    if (e is StabilityEntity) ((StabilityEntity)e).grounded = true;
                    e.Spawn();
                    if (e is BuildingBlock) ((BuildingBlock)e).ChangeGradeAndSkin(BuildingGrade.Enum.Stone, 0, false, true);
                    if (root == null) { root = e; ((DecayEntity)e).AttachToBuilding(BuildingManager.server.NewBuildingID()); } else ((DecayEntity)e).AttachToBuilding((DecayEntity)root);
                    TrackBuilt(bot, e);
                    return e;
                };
                Func<int> standing = () => BaseNetworkable.serverEntities.OfType<BaseEntity>().Count(e => e.OwnerID == TestId && !e.IsDestroyed && Savable(e));
                Func<BaseSave, int> parts = x => Replay(x, x.Events.Count).Count(p => p.Value.Built);
                const string foot = "foundation/foundation";
                var b = new BaseSave { Name = "build1" };
                var s = OpenSession(bot, b);
                s.Tracking = true;
                build(foot, 0f, 0f);
                build(foot, 3f, 0f);
                var early = build(foot, 6f, 0f);
                SavePhase(bot, s, null, false, true, true);
                check(IsOpen(b) && BasesOf(bot).Contains(b), "the autosave did not store the running phase");
                SaveCommand(bot, new[] { "save", "edittest", "a" });
                check(b.Name == "edittest" && b.Phases.Count == 1 && b.Phases[0].Name == "a" && !IsOpen(b), "/base save Name after an autosave: base '" + b.Name + "', phase '" + b.Phases[0].Name + "'");
                build(foot, 0f, 3f);
                var turret = build("autoturret", 0f, 0f);
                build("electric.battery.rechargable.small", 3f, 0f);
                check(SavePhase(bot, s, "b", true) == Saved.Done && b.Finished && parts(b) == 6, "phase 1 not saved");
                // "Place base" gives the stone, also where the base stands, and only one
                int stood = standing();
                Load(bot, "edittest", null, null);
                Load(bot, "edittest", null, null);
                check(JobOf(bot) == null && standing() == stood, "placing the base touched the one that stands here");
                check(bot.inventory.containerMain.itemList.Concat(bot.inventory.containerBelt.itemList).Count(IsTool) == 1, "not exactly one stone in the inventory");
                string was = JsonConvert.SerializeObject(b);

                // changed, autosaved, thrown away: file and world as before
                StartEdit(bot, b);
                check(b.Before != null && IsOpen(b) && s.Tracking, "the edit did not start");
                build("wall/wall", 1.5f, 0f);
                turret.Kill();
                check(SaveRunning(bot, s), "no autosave during the edit");
                DiscardEdit(bot, b);
                b = BasesOf(bot).Single();
                check(JsonConvert.SerializeObject(b) == was, "discard: the saved base is not as before");
                check(standing() == 6, "discard: " + standing() + " parts stand instead of 6");

                // changed and kept: same phases, finished again, a part of phase 0 gone there too
                StartEdit(bot, b);
                s = SessionOf(bot);
                root = BaseNetworkable.serverEntities.OfType<BuildingBlock>().First(e => e.OwnerID == TestId && !e.IsDestroyed);
                build("wall/wall", 1.5f, 0f);
                BaseNetworkable.serverEntities.OfType<BuildingBlock>().First(e => e.OwnerID == TestId && !e.IsDestroyed && Vector3.Distance(e.transform.position, at + Vector3.right * 6f) < 0.1f).Kill();
                SaveEdit(bot, b);
                check(s.Ask != null, "no question about the part of phase 0");
                ShowMistakes(bot);
                var red = MistakeSpot(s, s.Ask);
                check(s.Ask.Shown && red.Bad.Count == 1 && !red.Skip.Overlaps(red.Bad) && red.Skip.Count == b.Ents.Count - 1, "show: marks something else");
                var back = new InputState();
                back.current.buttons = (int)BUTTON.RELOAD;
                OnPlayerInput(bot, back);
                check(s.Ask != null && !s.Ask.Shown, "show: R does not bring the question back");
                Answer(bot, true);
                check(b.Before == null && b.Finished && b.Phases.Count == 2 && !IsOpen(b) && b.Phases[1].Name == "b", "save: phases or state changed");
                check(parts(b) == 6 && Replay(b, b.Phases[0].End).Count(p => p.Value.Built) == 2, "save: " + parts(b) + " parts in the base");

                // a refinery on the ground in a gap lifts the base until it stands on the ground of the new place
                var gap = Clone(b);
                var first = gap.Ents.First(e => e.Corners != null);
                gap.Ents.Add(new Ent { Id = gap.NextId, Prefab = DeployPrefab("small.oil.refinery"), X = first.X, Y = first.Y + first.Top - 0.94f, Z = first.Z - 3f });
                gap.Events.Add(new Ev { E = gap.NextId, G = -1 });
                gap.Name = "gap";
                gap.Phases[1].End++;
                var place = FootprintOf(bot, gap, 2);
                check(place.OnGround.Count == 1, "the refinery on the ground is not recognised");
                var spot = new Vector3(0f, 0f, 0f);
                spot.y = GroundAt(spot);
                foreach (float turn in new[] { 0f, 70f })
                {
                    var q = Quaternion.Euler(0f, turn, 0f);
                    var plan = MakePlan(bot, place, 2, new PreviewState(), new Snap { Point = spot, Rotation = q, Height = -3f });
                    var stands = plan.Positions[place.OnGround[0].Key] + q * place.OnGround[0].Value;
                    check(Mathf.Abs(stands.y - GroundAt(stands)) < 0.02f, "the refinery stands " + (stands.y - GroundAt(stands)) + " m over the ground");
                }
                InvalidateCaches(gap);

                // name and photo
                _photos[TestId + "|edittest|1"] = "eA==";
                _photoFor[TestId] = TestId + "|edittest|1";
                Rename(bot, b, " \"m\u00fcde Base!\" + Turm 2.0 \u2013 viel zu lang");
                check(b.Name == "muede_Base_Turm_2_0_viel", "a name with special characters became '" + b.Name + "'");
                Rename(bot, b, "megasupafob\u200B");
                check(b.Name == "megasupafob", "an invisible character spoiled the name: '" + b.Name + "'");
                Rename(bot, b, "my base");
                check(b.Name == "my_base" && PhotoKey(bot, b) == TestId + "|my_base|1" && _photoFor[TestId] == TestId + "|my_base|1", "the photo did not follow the new name");

                // built anew somewhere else for an edit; everything in it has power
                ClearTestParts();
                bot.transform.position += Vector3.forward * 200f;
                b.PowerOn = true;
                StartEdit(bot, b);
                check(_editNext.ContainsKey(TestId) && b.Before == null, "a base that does not stand is not waiting for its place");
                RunJob(bot, BeginJob(bot, b, at + Vector3.forward * 200f, 0f, 1));
                check(b.Before != null && SessionOf(bot).Tracking && standing() == 6 && !_editNext.ContainsKey(TestId), "placing it did not start the edit");
                var gun = BaseNetworkable.serverEntities.OfType<AutoTurret>().First(e => e.OwnerID == TestId && !e.IsDestroyed);
                check(gun.IsPowered(), "power on: the loaded turret has no power");
                AdminChatCommands?.Call("SetLobbyBuffs", TestId, true);
                b.PowerOn = false;
                PowerJob(JobOf(bot));
                check(gun.inventory.GetSlot(0) != null, "auto power: the loaded turret has no gun");
                timer.Once(3f, () =>
                {
                    if (gun == null || gun.IsDestroyed || !gun.IsOnline()) problems.Add("the loaded turret is not running");
                    EndEditTest(bot, problems);
                });
            }
            catch (Exception e) { problems.Add(e.ToString()); EndEditTest(bot, problems); }
        }

        private void ClearTestParts()
        {
            _quiet = true;
            try { foreach (var e in BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => e.OwnerID == TestId).ToList()) if (!e.IsDestroyed) e.Kill(); }
            finally { _quiet = false; }
        }

        private void EndEditTest(BasePlayer bot, List<string> problems)
        {
            AdminChatCommands?.Call("SetLobbyBuffs", TestId, null);
            _jobs.Remove(TestId);
            ClearTestParts();
            if (bot != null && !bot.IsDestroyed) bot.Kill();
            foreach (var key in _photos.Keys.Where(k => k.StartsWith(TestId + "|")).ToList()) _photos.Remove(key);
            _photoFor.Remove(TestId);
            _editNext.Remove(TestId);
            _bases.Remove(TestId);
            _sessions.Remove(TestId);
            _ui.Remove(TestId);
            SaveData();
            SavePhotos();
            _testing = false;
            Puts("edittest: " + (problems.Count == 0 ? "PASS" : "FAIL\n  " + string.Join("\n  ", problems)));
        }

        private static void ClearTest()
        {
            foreach (var e in BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => e.OwnerID == TestId || e is BasePlayer && ((BasePlayer)e).userID == TestId).ToList()) if (!e.IsDestroyed) e.Kill();
        }

        // a 2 x 2 stone box with everything the self-check looks at; returns all of its parts
        private List<BaseEntity> TestBase(BasePlayer bot, Vector3 at)
        {
            const string core = "assets/prefabs/building core/";
            uint building = 0;
            var stone = new Piece { Grade = 2 };
            for (int x = 0; x < 2; x++)
                for (int z = 0; z < 2; z++) SpawnPart(bot, core + "foundation/foundation.prefab", at + new Vector3(3f * x, 0f, 3f * z), Quaternion.identity, stone, ref building);
            for (int k = 0; k < 2; k++)
            {
                SpawnPart(bot, core + "wall/wall.prefab", at + new Vector3(-1.5f, 0f, 3f * k), Quaternion.identity, stone, ref building);
                SpawnPart(bot, core + "wall/wall.prefab", at + new Vector3(4.5f, 0f, 3f * k), YawQ(180f), stone, ref building);
                SpawnPart(bot, core + "wall/wall.prefab", at + new Vector3(3f * k, 0f, -1.5f), YawQ(270f), stone, ref building);
                SpawnPart(bot, core + "wall/wall.prefab", at + new Vector3(3f * k, 0f, 4.5f), YawQ(90f), stone, ref building);
            }
            for (int x = 0; x < 2; x++)
                for (int z = 0; z < 2; z++) SpawnPart(bot, core + "floor/floor.prefab", at + new Vector3(3f * x, 3f, 3f * z), Quaternion.identity, stone, ref building);
            Func<string, float, float, float, BaseEntity> place = (item, x, y, z) =>
            {
                var e = GameManager.server.CreateEntity(DeployPrefab(item), at + new Vector3(x, y, z), Quaternion.identity);
                if (e == null) throw new Exception("no prefab for " + item);
                e.OwnerID = TestId;
                e.Spawn();
                ((DecayEntity)e).AttachToBuilding(building);
                Authorise(e, new HashSet<ulong> { TestId }, null);
                return e;
            };
            Func<ItemContainer, string, int, int, Item> add = (to, name, amount, slot) =>
            {
                var item = ItemManager.CreateByName(name, amount);
                if (item == null || to == null) throw new Exception("no item or no container for " + name);
                Put(item, to, slot);
                return item;
            };
            add(InventoryOf(place("cupboard.tool", 0f, 0f, 0f)), "stones", 5000, 2);
            var box = place("box.wooden.large", 3f, 0f, 0f);
            var inside = InventoryOf(box);
            var rifle = add(inside, "rifle.ak", 1, 3);
            rifle.name = "Old Faithful";
            rifle.maxCondition *= 0.8f;
            rifle.condition = rifle.maxCondition * 0.5f;
            add(rifle.contents, "weapon.mod.holosight", 1, 0);
            var mag = ((BaseProjectile)rifle.GetHeldEntity()).primaryMagazine;
            mag.ammoType = ItemManager.FindItemDefinition("ammo.rifle.explosive");
            mag.contents = 17;
            add(inside, "syringe.medical", 5, 7);
            add(inside, "wood", 1000, 30);
            add(inside, "blueprintbase", 1, 12).blueprintTarget = rifle.info.itemid;
            add(add(inside, "largebackpack", 1, 20).contents, "ammo.rifle", 100, 4);
            add(add(inside, "waterjug", 1, 21).contents, "water", 500, 0);
            var codeLock = GameManager.server.CreateEntity(DeployPrefab("lock.code"));
            codeLock.OwnerID = TestId;
            codeLock.SetParent(box, box.GetSlotAnchorName(BaseEntity.Slot.Lock));
            codeLock.Spawn();
            box.SetSlot(BaseEntity.Slot.Lock, codeLock);
            var locker = InventoryOf(place("locker", 0f, 0f, 3f));
            add(locker, "metal.facemask", 1, 0);
            add(locker, "rifle.bolt", 1, 8);
            var battery = (ElectricBattery)place("electric.battery.rechargable.medium", 3f, 0f, 3f);
            battery.rustWattSeconds = battery.maxCapactiySeconds;
            var turret = place("autoturret", 0f, 3f, 0f);
            add(InventoryOf(turret), "smg.mp5", 1, 0);
            add(InventoryOf(turret), "ammo.pistol", 200, 1);
            ((SleepingBag)place("sleepingbag", 0f, 0f, 1.5f)).niceName = "Second floor";
            SpawnPart(bot, core + "foundation/foundation.prefab", at + new Vector3(6f, 0f, 0f), Quaternion.identity, stone, ref building);
            var lift = (Elevator)place("elevator", 6f, 0f, 0f);
            lift.OnDeployed(null, null, null);
            AdminChatCommands?.Call("CallButton", null, lift, Vector3.right);
            var wires = new Job();
            wires.Live[0] = battery;
            wires.Live[1] = turret;
            ApplyWires(wires, new Phase { Wires = new List<Wire> { new Wire { From = 0, To = 1, Points = new List<float> { 0f, 0f, 0f, 0f, 0f, 0f } } } });
            return BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => e.OwnerID == TestId && Savable(e)).ToList();
        }

        // contents as text; a turret moves rounds between its gun and the stacks by itself, only their sum counts
        private static string TestText(BaseEntity e)
        {
            var items = ReadAll(e);
            if (!(e is AutoTurret)) return JsonConvert.SerializeObject(items.OrderBy(i => i.P));
            return string.Join(" ", items.Where(i => !i.N.StartsWith("ammo.")).Select(i => i.N).ToArray()) + ", rounds " + items.Sum(i => i.N.StartsWith("ammo.") ? i.A : Mathf.Max(0, i.Ammo - 1));
        }

        // slides the test base away from itself: the first spot our rule allows must be the first one the game allows
        private string TestRange(BasePlayer bot, Vector3 at, Action<bool, string> check)
        {
            var fp = FootprintOf(bot, FindBase(bot, "contenttest"), 1);
            var world = WorldBoxes(at, 60f);
            Func<float, List<Vector3>> feet = d => fp.Foundations.Select(p => at + new Vector3(1.5f + d + p.X, p.Y, 1.5f + p.Z)).ToList();
            Func<float, bool> game = d => BoxesOf(fp, feet(d), 0f).Any(b => bot.GetBuildingPrivilege(b.At) != null);
            float free = 1f;
            while (free < 80f && Clash(fp, feet(free), 0f, world, null)) free += 0.05f;
            check(free > 5f && free < 80f, "TC range: first free spot at " + free + " m");
            check(game(free - 0.3f), "TC range: the game allows " + (free - 0.3f) + " m, we only " + free);
            check(!game(free + 0.05f), "TC range: we allow " + free + " m, the game does not");
            return "bases fit from " + free.ToString("0.00") + " m apart";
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
                    : sandwich ? "Sandwich (support)" : under > 0 ? "+" + under + " support" : plan.Sunk != null && plan.Sunk[i] ? "sunk" : step == 0 ? "OK" : (step > 0 ? "+" : "") + step;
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
    // A picture of a base from its parts: seen from above at an angle, on a ground with a 3 m grid. No game calls, runs on any thread.
    internal static class BaseView
    {
        public class Solid
        {
            public Vector3[] Shape;                  // three corners per triangle, around the origin of the part
            public Vector3 Pos;
            public Quaternion Rot;
            public int Grade;                        // -1 = a deployable
            public bool Foundation;
        }

        private static readonly Vector3[] Colors =     // deployable, twig, wood, stone, metal, HQM
            { new Vector3(112, 108, 100), new Vector3(178, 150, 100), new Vector3(150, 106, 64), new Vector3(150, 147, 140), new Vector3(166, 106, 70), new Vector3(98, 112, 130) };

        public static byte[] Draw(List<Solid> solids, int width, int height)
        {
            const int S = 2;                         // drawn twice as big, then averaged: smooth edges
            int w = width * S, h = height * S;
            var turn = Quaternion.Euler(-32f, 0f, 0f) * Quaternion.Euler(0f, 38f, 0f);     // world -> camera: x right, y up, z away
            var light = new Vector3(-0.5f, 0.68f, -0.54f).normalized;                          // from the upper left behind the viewer
            float ground = float.MaxValue;
            foreach (var s in solids) if (s.Foundation) ground = Mathf.Min(ground, s.Pos.y);
            if (ground == float.MaxValue) foreach (var s in solids) ground = Mathf.Min(ground, s.Pos.y);
            ground -= 0.5f;

            // a forgotten part far away does not make the base tiny: the frame is around what stands close together
            Func<Func<Solid, float>, float> median = of => { var v = solids.Select(of).OrderBy(x => x).ToList(); return v[v.Count / 2]; };
            var middle = new Vector3(median(s => s.Pos.x), 0f, median(s => s.Pos.z));
            Func<Solid, float> away = s => new Vector2(s.Pos.x - middle.x, s.Pos.z - middle.z).magnitude;
            var far = solids.Select(away).OrderBy(x => x).ToList();
            float reach = far[far.Count * 9 / 10] * 2f + 9f;

            // every corner in camera space, and the frame around them
            var points = new Vector3[solids.Count][];
            Vector2 min = Vector2.one * float.MaxValue, max = Vector2.one * float.MinValue;
            for (int i = 0; i < solids.Count; i++)
            {
                var s = solids[i];
                var p = points[i] = new Vector3[s.Shape.Length];
                bool near = away(s) <= reach;
                for (int j = 0; j < p.Length; j++)
                {
                    var at = s.Pos + s.Rot * s.Shape[j];
                    p[j] = turn * at;
                    if (at.y < ground) at.y = ground;        // foundations reach far into the ground: not part of the frame
                    if (!near) continue;
                    var seen = turn * at;
                    min = Vector2.Min(min, seen);
                    max = Vector2.Max(max, seen);
                }
            }
            float scale = Mathf.Min(w * 0.9f / Mathf.Max(max.x - min.x, 3f), h * 0.88f / Mathf.Max(max.y - min.y, 3f));
            float ox = w / 2f - (min.x + max.x) / 2f * scale, oy = h / 2f + (min.y + max.y) / 2f * scale;

            // the ground: its depth hides what is below it
            var depth = new float[w * h];
            var color = new Vector3[w * h];
            var id = new int[w * h];
            Vector3 up = turn * Vector3.up, ax = turn * Vector3.right, az = turn * Vector3.forward;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float cx = (x + 0.5f - ox) / scale, cy = (oy - y - 0.5f) / scale, z = (ground - up.x * cx - up.y * cy) / up.z;
                    var c = new Vector3(cx, cy, z);
                    float gx = Mathf.Abs(Mathf.Repeat(Vector3.Dot(c, ax) + 1.5f, 3f) - 1.5f), gz = Mathf.Abs(Mathf.Repeat(Vector3.Dot(c, az) + 1.5f, 3f) - 1.5f);
                    float line = Mathf.Clamp01(1.6f - Mathf.Min(gx, gz) * scale * 0.7f);
                    depth[y * w + x] = z;
                    color[y * w + x] = Vector3.one * (26f + 26f * line);
                }

            for (int i = 0; i < solids.Count; i++)
            {
                var p = points[i];
                var paint = Colors[Mathf.Clamp(solids[i].Grade + 1, 0, 5)];
                for (int t = 0; t + 2 < p.Length; t += 3)
                {
                    Vector3 a = p[t], b = p[t + 1], c = p[t + 2], n = Vector3.Cross(b - a, c - a).normalized;
                    if (n.z > 0f) n = -n;
                    float x0 = a.x * scale + ox, y0 = oy - a.y * scale, x1 = b.x * scale + ox, y1 = oy - b.y * scale, x2 = c.x * scale + ox, y2 = oy - c.y * scale;
                    float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
                    if (Mathf.Abs(area) < 0.01f) continue;
                    var shade = paint * (0.44f + 0.68f * Mathf.Max(0f, Vector3.Dot(n, light)));
                    int left = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(x0, Mathf.Min(x1, x2)))), right = Mathf.Min(w - 1, Mathf.CeilToInt(Mathf.Max(x0, Mathf.Max(x1, x2))));
                    int top = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(y0, Mathf.Min(y1, y2)))), bottom = Mathf.Min(h - 1, Mathf.CeilToInt(Mathf.Max(y0, Mathf.Max(y1, y2))));
                    for (int y = top; y <= bottom; y++)
                        for (int x = left; x <= right; x++)
                        {
                            float px = x + 0.5f, py = y + 0.5f;
                            float wb = ((px - x0) * (y2 - y0) - (x2 - x0) * (py - y0)) / area, wc = ((x1 - x0) * (py - y0) - (px - x0) * (y1 - y0)) / area;
                            if (wb < 0f || wc < 0f || wb + wc > 1f) continue;
                            float z = a.z + wb * (b.z - a.z) + wc * (c.z - a.z);
                            int at = y * w + x;
                            if (z >= depth[at]) continue;
                            depth[at] = z;
                            color[at] = shade;
                            id[at] = i + 1;
                        }
                }
            }

            // a darker line where one part ends and the next begins
            var rgb = new byte[width * height * 3];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    var sum = Vector3.zero;
                    for (int k = 0; k < S * S; k++)
                    {
                        int at = (y * S + k / S) * w + x * S + k % S;
                        bool edge = id[at] != 0 && (at + 1 < id.Length && id[at + 1] != id[at] || at + w < id.Length && id[at + w] != id[at]);
                        sum += color[at] * (edge ? 0.62f : 1f);
                    }
                    for (int k = 0; k < 3; k++) rgb[(y * width + x) * 3 + k] = (byte)Mathf.Clamp(sum[k] / (S * S), 0f, 255f);
                }
            return BaseRaid.Png(rgb, width, height);
        }
    }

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
        static readonly string[] One = { "Rocket", "C4", "Satchel", "Explo ammo" };
        static readonly string[] Many = { "Rockets", "C4", "Satchels", "Explo ammo" };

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
            { "door.hinged.wood", P("Wooden door", WoodDoor) },
            { "door.hinged.metal", P("Sheet metal door", SheetDoor) },
            { "door.hinged.toptier", P("Armored door", ArmorDoor) },
            { "door.double.hinged.wood", P("Wooden double door", WoodDoor) },
            { "door.double.hinged.metal", P("Sheet metal double door", SheetDoor) },
            { "door.double.hinged.toptier", P("Armored double door", ArmorDoor) },
            { "wall.frame.garagedoor", P("Garage door", Garage) },
            { "floor.ladder.hatch", P("Ladder hatch", SheetDoor) },
            { "floor.triangle.ladder.hatch", P("Ladder hatch", SheetDoor) },
            { "floor.grill", P("Floor grill", SheetDoor) },
            { "floor.triangle.grill", P("Floor grill", SheetDoor) },
            { "wall.window.bars.wood", P("Wooden window bars", WoodDoor) },
            { "wall.window.bars.metal", P("Metal window bars", SheetDoor) },
            { "wall.window.bars.toptier", P("Reinforced window bars", SheetDoor) },
            { "wall.window.glass.reinforced", P("Strengthened glass window", SheetDoor) },
            { "shutter.wood.a", P("Shutters", WoodDoor) },
            { "shutter.metal.embrasure.a", P("Embrasure", SheetDoor) },
            { "shutter.metal.embrasure.b", P("Embrasure", SheetDoor) },
            { "wall.frame.shopfront", P("Shop front", WoodDoor) },
            { "wall.frame.shopfront.metal", P("Metal shop front", Garage) },
            { "wall.frame.cell", P("Cell wall", SheetDoor) },
            { "wall.frame.cell.gate", P("Cell door", SheetDoor) },
            { "wall.frame.fence", P("Chainlink fence", SheetDoor) },
            { "wall.frame.fence.gate", P("Chainlink gate", SheetDoor) },
            { "wall.frame.netting", P("Netting", GradeHits[0]) },
        };
        static KeyValuePair<string, int[]> P(string n, int[] h) { return new KeyValuePair<string, int[]>(n, h); }

        static readonly HashSet<string> FloorKinds = new HashSet<string> { "foundation", "foundation.triangle", "floor", "floor.triangle", "floor.frame", "floor.triangle.frame", "roof", "roof.triangle" };
        static readonly HashSet<string> WallKinds = new HashSet<string> { "wall", "wall.half", "wall.low", "wall.doorway", "wall.window", "wall.frame" };
        static readonly string[] GradeName = { "Twig ", "Wood ", "Stone ", "Metal ", "Armored " };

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
                case "wall": case "wall.half": case "wall.low": k = "wall"; break;
                case "wall.doorway": k = "doorway"; break;
                case "wall.window": k = "window wall"; break;
                case "wall.frame": k = "wall frame"; break;
                case "foundation": case "foundation.triangle": k = "foundation"; break;
                case "floor": case "floor.triangle": k = "floor"; break;
                case "floor.frame": case "floor.triangle.frame": k = "floor frame"; break;
                case "roof": case "roof.triangle": k = "roof"; break;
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
                s.Label = Name(p) + ": melee (soft side)";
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
            if (!anyTc) { res.Error = "No TC"; return res; }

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
            if (goal < 0) { res.Error = "No path to the TC"; return res; }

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
            foreach (Step s in res.Steps) s.Label = "F" + (LevelOf(levels, parts[HostOf(m, s.Part)].Y) + 1) + " " + s.Label;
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
        internal static byte[] Png(byte[] rgb, int w, int h)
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
    // Parts built and removed again inside one phase are mistakes or tests and vanish from the timeline. The exception are helpers:
    // when a part that stays touched nothing that stays when it was built (an external, a gap), the shortest chain of
    // removed parts from it to one that stays was the way out there.
    public static class Timeline
    {
        // ids/types: the phase's events in order (type 0 built, 1 graded, 2 removed); temp: ids built and gone again within the
        // phase; standing: ids there before it; touches(a, b): a can have been put onto b. Returns the temp ids to keep.
        public static HashSet<int> NeededHelpers(IList<int> ids, IList<int> types, HashSet<int> temp, HashSet<int> standing, Func<int, int, bool> touches)
        {
            var up = new HashSet<int>(standing);
            var needed = new HashSet<int>();
            for (int i = 0; i < ids.Count; i++)
            {
                if (types[i] == 2) up.Remove(ids[i]);
                if (types[i] != 0) continue;
                if (!temp.Contains(ids[i])) WayOut(ids[i], up, temp, touches, needed);
                up.Add(ids[i]);
            }
            return needed;
        }

        static void WayOut(int part, HashSet<int> up, HashSet<int> temp, Func<int, int, bool> touches, HashSet<int> needed)
        {
            var from = new Dictionary<int, int>();
            from[part] = part;
            var queue = new Queue<int>();
            queue.Enqueue(part);
            while (queue.Count > 0)
            {
                int at = queue.Dequeue();
                foreach (int x in up)
                {
                    if (temp.Contains(x) || x == part || !touches(at, x)) continue;
                    for (; at != part; at = from[at]) needed.Add(at);
                    return;
                }
                foreach (int x in up)
                {
                    if (!temp.Contains(x) || from.ContainsKey(x) || !touches(at, x)) continue;
                    from[x] = at;
                    queue.Enqueue(x);
                }
            }
        }
    }
    // </baseraid>
    }
}
