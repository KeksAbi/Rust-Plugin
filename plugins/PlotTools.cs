// Requires: UiKit
using System;
using System.Collections.Generic;
using System.Linq;
using Network;
using Oxide.Core;
using Oxide.Core.Plugins;
using Rust;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("PlotTools", "Alex", "1.0.0")]
    [Description("Build islands: what your base costs, a raid counter, and the switches of the Plot page")]
    public class PlotTools : RustPlugin
    {
        [PluginReference] private Plugin Lobby, BaseManager, AdminChatCommands;

        private const string CostUi = "plot.cost", HeightUi = "plot.height";
        private const float RangeRedraw = 5f, SaveEvery = 300f;
        private static readonly string[] BusyPanels = { "base.build", "base.tool", "base.area", "base.ask" };       // BaseManager needs the corner

        // ---------- what is remembered ----------

        private class Opt { public bool Twig, Upkeep, Items, Explosives, NoAutoSave, Hidden, Floating; public List<string> Follow; public HashSet<string> Extra = new HashSet<string>(), Parked = new HashSet<string>(); public string Last; }     // Extra = flat islands he has beside his first one, each with a save of its own; Parked = those saved when he left; Last = where "autosave" stood
             // for the next island: the last three. Follow = the saves to look for there, null = "autosave"

        private class Data
        {
            public Dictionary<ulong, Opt> Players = new Dictionary<ulong, Opt>();
            public Dictionary<string, ulong> Hidden = new Dictionary<string, ulong>(), Floating = new Dictionary<string, ulong>();     // plots nobody else sees, plots without stability, and who wanted it
        }

        private Data _data = new Data();
        private void SaveData() => Interface.Oxide.DataFileSystem.WriteObject("PlotTools", _data);

        // only until the player leaves the plot
        private class Live
        {
            public bool Raid, Range;
            public int Page;
            public string Shown, Plot;                       // what the panel shows now, and the plot it belongs to
            public readonly Dictionary<string, int> Used = new Dictionary<string, int>();
            public float AskClear, NextRange, NextSave;
            public int SavedHash;
            public float Lift;                               // clicked, but the build has not moved yet
            public int LiftTurn;
            public string Height;                            // what the height window shows
        }

        private readonly Dictionary<ulong, Live> _live = new Dictionary<ulong, Live>();

        private Opt OptOf(BasePlayer p) { Opt o; if (!_data.Players.TryGetValue(p.userID, out o)) _data.Players[p.userID] = o = new Opt(); return o; }
        private Live LiveOf(BasePlayer p) { Live l; if (!_live.TryGetValue(p.userID, out l)) _live[p.userID] = l = new Live(); return l; }

        private class Plot
        {
            public string Key;
            public Vector3 Center;
            public float Half;
            public bool MayChange, Private, Own, Found;      // Found: an old base stood there already, it has a save of its own
        }

        // the island this player builds on, null = none
        private Plot PlotOf(BasePlayer player)
        {
            var p = Lobby?.Call("PlotInfo", player) as object[];
            return p == null ? null : new Plot { Key = (string)p[0], Center = (Vector3)p[1], Half = (float)p[2], MayChange = (bool)p[3], Private = (bool)p[4], Own = (ulong)p[6] == player.userID, Found = (bool)p[7] };
        }

        // ---------- islands and what stands on them ----------

        private const float Half = 80f, StationReach = 60f, StationSide = 25f;       // as in Lobby
        private Dictionary<string, Vector4> _islands = new Dictionary<string, Vector4>();
        private readonly Dictionary<string, HashSet<BaseEntity>> _parts = new Dictionary<string, HashSet<BaseEntity>>();
        private readonly Dictionary<uint, ItemDefinition> _itemOf = new Dictionary<uint, ItemDefinition>();          // prefab -> the item that places it, never a skin of it
        private readonly Dictionary<uint, string> _thrown = new Dictionary<uint, string>();                          // held weapon -> item: the last one of a stack has no item any more when the hook comes

        private string IslandAt(Vector3 p)
        {
            foreach (var i in _islands)
            {
                if (i.Value.w > 0f) continue;       // a raid runs there
                float x = p.x - i.Value.x, z = Mathf.Abs(p.z - i.Value.z);
                if (z <= Half + 5f && x >= -Half - 5f && x <= Half + 5f || i.Value.w == 0f && z < StationSide && x > 0f && x < Half + StationReach) return i.Key;
            }
            return null;
        }

        private const float BeyondEvery = 15f;
        private readonly Dictionary<BaseEntity, string> _beyond = new Dictionary<BaseEntity, string>();        // built beyond the edge: the island it belongs to
        private readonly Dictionary<string, float> _nextBeyond = new Dictionary<string, float>();

        private string IslandOf(BaseEntity e) { string key; return _beyond.Count > 0 && _beyond.TryGetValue(e, out key) ? key : IslandAt(e.transform.position); }

        // Only the lobby knows whose these parts are, and it has to look through the whole world for it
        private void ReadBeyond(Plot plot)
        {
            float next;
            if (_nextBeyond.TryGetValue(plot.Key, out next) && Time.realtimeSinceStartup < next) return;
            _nextBeyond[plot.Key] = Time.realtimeSinceStartup + BeyondEvery;
            var found = Lobby?.Call("OutsideParts", new Vector4(plot.Center.x, plot.Center.y, plot.Center.z, plot.Half)) as HashSet<BaseEntity>;
            if (found == null) return;
            var now = new HashSet<BaseEntity>(found.Concat(found.SelectMany(e => e.children)).Where(e => e != null && !e.IsDestroyed && Counts(e)));
            var gone = _beyond.Where(x => x.Key == null || x.Key.IsDestroyed || x.Value == plot.Key && !now.Contains(x.Key)).Select(x => x.Key).ToList();
            HashSet<BaseEntity> set;
            if (!_parts.TryGetValue(plot.Key, out set)) _parts[plot.Key] = set = new HashSet<BaseEntity>();
            if (gone.Count == 0 && now.All(e => { string key; return set.Contains(e) && _beyond.TryGetValue(e, out key) && key == plot.Key; })) return;
            Change(() =>
            {
                foreach (var e in gone) { if (_parts.TryGetValue(_beyond[e], out set)) set.Remove(e); _beyond.Remove(e); }
                foreach (var e in now) { _beyond[e] = plot.Key; _parts[plot.Key].Add(e); }
            });
            _counted.Remove(plot.Key);
        }

        private bool Counts(BaseEntity e) => e is BuildingBlock && !(e is BoatBuildingBlock) || e is BaseLock || _itemOf.ContainsKey(e.prefabID);

        private void Add(BaseEntity e)
        {
            if (e == null || e.IsDestroyed || !Counts(e) || e is BoatBuildingStation) return;
            string key = IslandAt(e.transform.position);
            Live l;
            // beyond the edge it is most likely for the plot its builder is on, ReadBeyond corrects that
            if (key == null && e.OwnerID != 0 && _live.TryGetValue(e.OwnerID, out l) && l.Plot != null) _beyond[e] = key = l.Plot;
            if (key == null) return;
            HashSet<BaseEntity> set;
            if (!_parts.TryGetValue(key, out set)) _parts[key] = set = new HashSet<BaseEntity>();
            set.Add(e);
        }

        private void OnEntitySpawned(BaseEntity e) => Add(e);

        // the lobby knows the islands only once its map is read, and a raid takes one away for a while
        private void ReadIslands()
        {
            var now = Lobby?.Call("BuildIslands") as Dictionary<string, Vector4>;
            if (now == null || now.Count == _islands.Count && now.All(x => { Vector4 old; return _islands.TryGetValue(x.Key, out old) && old == x.Value; })) return;
            Change(() => _islands = now);
            _parts.Clear();
            _beyond.Clear();
            _nextBeyond.Clear();
            foreach (var n in BaseNetworkable.serverEntities) Add(n as BaseEntity);
        }

        private void Init()
        {
            _data = Interface.Oxide.DataFileSystem.ReadObject<Data>("PlotTools") ?? _data;
            Unsubscribe(nameof(CanNetworkTo));              // these two run all the time: only while somebody uses them
            Unsubscribe(nameof(OnEntityStabilityCheck));
            Unsubscribe(nameof(OnEntitySpawned));
        }

        private void OnServerInitialized()
        {
            foreach (var def in ItemManager.itemList)
            {
                var mod = def.GetComponent<ItemModDeployable>();
                ItemDefinition had;
                if (mod?.entityPrefab != null && mod.entityPrefab.isValid && (!_itemOf.TryGetValue(mod.entityPrefab.resourceID, out had) || had.isRedirectOf != null)) _itemOf[mod.entityPrefab.resourceID] = def;
                var held = def.GetComponent<ItemModEntity>()?.entityPrefab?.Get()?.GetComponent<ThrownWeapon>();
                if (held != null && !_thrown.ContainsKey(held.prefabID)) _thrown[held.prefabID] = def.shortname;
            }
            Subscribe(nameof(OnEntitySpawned));
            Listen();
            Tick();
            timer.Every(1f, Tick);
        }

        private void Unload()
        {
            if (_data.Hidden.Count > 0 || _isolated.Count > 0) Change(() => { _islands = new Dictionary<string, Vector4>(); });
            foreach (var p in BasePlayer.activePlayerList) { UiKit.Hide(p, CostUi); UiKit.Hide(p, HeightUi); }
        }

        private void OnPlayerDisconnected(BasePlayer player)
        {
            _live.Remove(player.userID);
            _home.Remove(player.userID);
            _at.Remove(player.userID);
            if (_isolated.Remove(player.userID)) Listen();
        }

        private void Tick()
        {
            ReadIslands();
            _counted.Clear();
            foreach (var p in BasePlayer.activePlayerList.ToList())
            {
                var plot = PlotOf(p);
                var l = LiveOf(p);
                if (plot != null) ReadBeyond(plot);
                if (l.Plot != plot?.Key) Moved(p, l, plot);
                Follow(p, plot);
                RefreshPanel(p, plot);
                if (plot == null) continue;
                if (UiKit.IsShown(p, HeightUi)) ShowHeight(p, l, plot);
                if (l.Range && Time.realtimeSinceStartup >= l.NextRange) DrawRange(p, l, plot);
                if (!OptOf(p).NoAutoSave && plot.Own && Time.realtimeSinceStartup >= l.NextSave) AutoSave(p, l, plot);
            }
        }

        private void Moved(BasePlayer p, Live l, Plot plot)
        {
            l.Plot = plot?.Key;
            l.Raid = l.Range = false;
            l.Used.Clear();
            l.Page = 0;
            l.AskClear = l.Lift = 0f;
            l.LiftTurn++;
            UiKit.Hide(p, HeightUi);
            l.NextSave = Time.realtimeSinceStartup + SaveEvery;
            l.SavedHash = plot != null ? CountOf(plot.Key).Hash : 0;       // what stands already is not saved again
        }

        // ---------- called by Lobby: an island changes hands ----------

        // what is built on flat islands moves along to the next one; a godrock base fits only around its own rock, and an old base must not replace the save of another
        private static string SlotOf(Opt o, string key, bool found) => key.StartsWith("build_") && !found && !o.Extra.Contains(key) ? AutoName : AutoName + "-" + key;

        // Lobby: islands to which a build of his comes back when he picks them
        private string[] ParkedOn(BasePlayer p) => OptOf(p).Parked.ToArray();

        private const string AutoName = "autosave";

        // saved and empty: true. false = it could not be saved, so everything stays. been = he was there since it was found
        private bool PlotLeft(BasePlayer p, string key, Vector3 center, float half, bool found, bool been)
        {
            var o = OptOf(p);
            string slot = SlotOf(o, key, found);
            object saved = Store(p, slot, center, half);
            if (!(saved is int) || (int)saved < 0) return false;
            BaseManager.Call("PlotClear", p, center, half);
            if (o.Extra.Remove(key)) { if ((int)saved > 0 || (int)saved == 2) o.Parked.Add(key); }
            else if (key.StartsWith("build_"))
            {
                if (!found) o.Last = key;
                bool keep = Coming(p, o, (int)saved);
                if (!found) { if (!keep) o.Follow = null; }
                else if (been && !keep) o.Follow = new List<string> { slot };
                else if ((int)saved > 0 && !(o.Follow ?? (o.Follow = new List<string> { AutoName })).Contains(slot)) o.Follow.Add(slot);
            }
            if (found && (int)saved > 0 && p.IsConnected) p.ChatMessage("Your old build is saved as \"" + slot + "\", you find it in your bases.");
            o.Hidden = _data.Hidden.ContainsKey(key);
            o.Floating = _data.Floating.Remove(key);
            if (o.Hidden) Change(() => _data.Hidden.Remove(key));
            Listen();
            SaveData();
            return true;
        }

        // the build that follows him does not stand there yet, or not all of it: its save stays the valid one. saved = what PlotStore said
        private bool Coming(BasePlayer p, Opt o, int saved) => o.Follow != null && (saved == 2 || saved == 0 && o.Follow.Any(x => Waits(p, x)));

        // BaseManager has this save, but has not put all of it up
        private bool Waits(BasePlayer p, string slot) => Is(p, slot, "Waiting");

        private bool Is(BasePlayer p, string slot, string what)
        {
            object b = BaseManager?.Call("FindBase", p, slot);
            return b != null && b.GetType().GetField(what)?.GetValue(b) is true;
        }

        // What followed him came from another save: a complete build that is still in "autosave" is not on any island and gets a name of its own
        private object Store(BasePlayer p, string slot, Vector3 center, float half)
        {
            var o = OptOf(p);
            bool other = slot == AutoName && o.Follow != null && !o.Follow.Contains(AutoName);
            return other && !KeepEarlier(p, slot) ? -1 : BaseManager?.Call("PlotStore", p, slot, center, half);
        }

        // the build in this save is on no island and another one is about to use the name. false = it could not get out of the way
        private bool KeepEarlier(BasePlayer p, string slot)
        {
            object old = Is(p, slot, "Empty") ? null : BaseManager?.Call("FindBase", p, slot);
            if (old == null) return true;
            string name = BaseManager.Call("FreeName", p, "earlier-build") as string;
            BaseManager.Call("Rename", p, old, name);
            if (BaseManager.Call("FindBase", p, slot) != null) return false;
            if (p.IsConnected) p.ChatMessage("Your earlier build is kept as \"" + name + "\" in your bases.");
            return true;
        }

        // true = the island is his, and his last build is on its way if there is one
        private bool PlotTaken(BasePlayer p, string key, Vector3 center, float half, List<string> held)
        {
            if (BaseManager == null) return false;
            var o = OptOf(p);
            bool flat = key.StartsWith("build_"), parked = flat && o.Parked.Remove(key), extra = parked || flat && held.Any(k => k.StartsWith("build_") && !o.Extra.Contains(k));      // his "autosave" stands on another one
            if (extra && !parked && !KeepEarlier(p, AutoName + "-" + key)) return false;
            if (extra) o.Extra.Add(key); else o.Extra.Remove(key);
            if (held.Count > 0) { o.Floating = held.Any(_data.Floating.ContainsKey); o.Hidden = held.Any(_data.Hidden.ContainsKey); }
            // build settings that were made for another base on this island
            if (!parked && (extra || flat && o.Last != key)) AdminChatCommands?.Call("ForgetPlot", (ulong)p.userID, key);
            if (o.Floating) _data.Floating[key] = p.userID; else _data.Floating.Remove(key);
            if (o.Hidden || _data.Hidden.ContainsKey(key)) Change(() => { if (o.Hidden) _data.Hidden[key] = p.userID; else _data.Hidden.Remove(key); });
            Listen();
            SaveData();
            if (extra && !parked) return true;        // a new one, empty
            foreach (var slot in flat && !extra && o.Follow != null ? o.Follow.ToList() : new List<string> { SlotOf(o, key, false) })
                if (BaseManager?.Call("PlotRestore", p, slot, center, half) is true || Waits(p, slot)) break;       // false and waiting: he has chosen another base in the menu
            return true;
        }

        // for the self-check of Lobby
        private void ForgetTester(ulong id) { if (_data.Players.Remove(id)) SaveData(); }

        // ---------- counting ----------

        private class Count
        {
            public readonly Dictionary<string, int> Twig = new Dictionary<string, int>(), Blocks = new Dictionary<string, int>(), Items = new Dictionary<string, int>();
            public readonly List<BaseEntity> Cupboards = new List<BaseEntity>();
            public int Hash;
        }

        private readonly Dictionary<string, Count> _counted = new Dictionary<string, Count>();       // of this tick
        private readonly Dictionary<string, Dictionary<string, int>> _upkeep = new Dictionary<string, Dictionary<string, int>>();
        private readonly Dictionary<string, float> _upkeepAt = new Dictionary<string, float>();

        private Count CountOf(string key)
        {
            Count c;
            if (_counted.TryGetValue(key, out c)) return c;
            _counted[key] = c = new Count();
            HashSet<BaseEntity> set;
            if (!_parts.TryGetValue(key, out set)) return c;
            set.RemoveWhere(e => e == null || e.IsDestroyed);
            var blocks = new Dictionary<ValueTuple<Construction, BuildingGrade.Enum, ulong>, int>();
            foreach (var e in set)
            {
                int n;
                var block = e as BuildingBlock;
                if (block != null)
                {
                    var kind = new ValueTuple<Construction, BuildingGrade.Enum, ulong>(block.blockDefinition, block.grade, block.skinID);
                    blocks.TryGetValue(kind, out n);
                    blocks[kind] = n + 1;
                    continue;
                }
                if (e is BuildingPrivlidge) c.Cupboards.Add(e);
                ItemDefinition def;
                if (!_itemOf.TryGetValue(e.prefabID, out def)) continue;
                def = Plain(def);
                c.Items.TryGetValue(def.shortname, out n);
                c.Items[def.shortname] = n + 1;
            }
            foreach (var b in blocks)
            {
                if (b.Key.Item1 == null) continue;
                Price(c.Twig, b.Key.Item1.GetGrade(BuildingGrade.Enum.Twigs, 0), b.Value);
                if (b.Key.Item2 > BuildingGrade.Enum.Twigs) Price(c.Blocks, b.Key.Item1.GetGrade(b.Key.Item2, b.Key.Item3), b.Value);
            }
            c.Hash = Sign(c.Twig) * 31 * 31 + Sign(c.Blocks) * 31 + Sign(c.Items);
            return c;
        }

        // a skinned item counts as the plain one; shelves and barrels have only a hidden placeholder there, without picture or price
        private static ItemDefinition Plain(ItemDefinition def) => def.isRedirectOf != null && !def.isRedirectOf.hidden ? def.isRedirectOf : def;

        private static void Price(Dictionary<string, int> into, ConstructionGrade grade, int times)
        {
            var cost = grade?.CostToBuild();
            if (cost == null) return;
            foreach (var a in cost) if (a?.itemDef != null) Plus(into, a.itemDef.shortname, Mathf.RoundToInt(a.amount) * times);
        }

        private static void Plus(Dictionary<string, int> into, string item, int n) { int had; into.TryGetValue(item, out had); into[item] = had + n; }

        private static int Sign(Dictionary<string, int> d) { int h = d.Count; unchecked { foreach (var x in d) h += x.Key.GetHashCode() * (x.Value + 17); } return h; }

        private Dictionary<string, int> UpkeepOf(string key)
        {
            float at;
            if (_upkeepAt.TryGetValue(key, out at) && Time.realtimeSinceStartup < at + 3f) return _upkeep[key];
            _upkeepAt[key] = Time.realtimeSinceStartup;
            return _upkeep[key] = BaseManager?.Call("UpkeepOf", CountOf(key).Cupboards) as Dictionary<string, int> ?? new Dictionary<string, int>();
        }

        // what a base costs, the way the checkboxes say
        private static Dictionary<string, int> Cost(Count c, bool twig, bool items)
        {
            var total = new Dictionary<string, int>(c.Blocks);
            if (twig) foreach (var x in c.Twig) Plus(total, x.Key, x.Value);
            foreach (var x in c.Items)
            {
                var def = ItemManager.FindItemDefinition(x.Key);
                var bp = items && def != null ? ItemManager.FindBlueprint(def) : null;
                if (bp == null || bp.ingredients == null || bp.ingredients.Count == 0) { Plus(total, x.Key, x.Value); continue; }
                foreach (var a in bp.ingredients) Plus(total, a.itemDef.shortname, Mathf.CeilToInt(a.amount * x.Value / Mathf.Max(1, bp.amountToCreate)));
            }
            return total;
        }

        // explosives down to what you farm: gunpowder becomes sulfur and charcoal, pipes and cloth stay
        private static Dictionary<string, int> Raw(Dictionary<string, int> used)
        {
            var sum = new Dictionary<string, float>();
            foreach (var x in used) Take(sum, ItemManager.FindItemDefinition(x.Key), x.Value, 0);
            return sum.ToDictionary(x => x.Key, x => Mathf.CeilToInt(x.Value - 0.01f));
        }

        private static void Take(Dictionary<string, float> sum, ItemDefinition def, float amount, int depth)
        {
            if (def == null) return;
            var bp = def.category == ItemCategory.Component || def.shortname == "lowgradefuel" ? null : ItemManager.FindBlueprint(def);
            if (bp == null || !bp.userCraftable || bp.ingredients == null || bp.ingredients.Count == 0 || depth > 6)
            {
                float had;
                sum.TryGetValue(def.shortname, out had);
                sum[def.shortname] = had + amount;
                return;
            }
            foreach (var a in bp.ingredients) Take(sum, a.itemDef, a.amount * amount / Mathf.Max(1, bp.amountToCreate), depth + 1);
        }

        private static readonly string[] First = { "wood", "stones", "metal.fragments", "metal.refined", "sulfur", "charcoal" };

        private static List<KeyValuePair<string, int>> Sorted(Dictionary<string, int> cost) =>
            cost.Where(x => x.Value > 0).OrderBy(x => { int i = Array.IndexOf(First, x.Key); return i < 0 ? First.Length : i; }).ThenByDescending(x => x.Value).ThenBy(x => x.Key).ToList();

        // ---------- the panel at the top right ----------

        private const int Rows = 10;
        private const float PanelW = 236f, RowH = 23f;

        // also called by AdminChatCommands after a switch of the menu
        private void RefreshPanel(BasePlayer player) => RefreshPanel(player, PlotOf(player));

        private void RefreshPanel(BasePlayer player, Plot plot)
        {
            var l = LiveOf(player);
            var prefs = UiKit.PrefsOf(player);
            if (plot == null || _sample == null && (!prefs.CostPanel || prefs.NoOverlay || UiKit.PageOf(player) != null || BusyPanels.Any(x => UiKit.IsShown(player, x))))
            {
                if (l.Shown != null) UiKit.Hide(player, CostUi);
                l.Shown = null;
                return;
            }
            var o = OptOf(player);
            var rows = Sorted(l.Raid ? o.Explosives ? Raw(l.Used) : l.Used : o.Upkeep ? UpkeepOf(plot.Key) : Cost(CountOf(plot.Key), o.Twig, o.Items));
            int pages = Mathf.Max(1, (rows.Count + Rows - 1) / Rows);
            l.Page = Mathf.Clamp(l.Page, 0, pages - 1);
            string state = (l.Raid ? "r" : "c") + l.Page + "/" + pages + (o.Twig ? "t" : "") + (o.Upkeep ? "u" : "") + (o.Items ? "i" : "") + (o.Explosives ? "e" : "") + string.Join(",", rows.Select(x => x.Key + x.Value));
            if (state == l.Shown && UiKit.IsShown(player, CostUi)) return;
            l.Shown = state;
            var page = rows.Skip(l.Page * Rows).Take(Rows).ToList();
            string none = l.Raid ? "Nothing used yet" : o.Upkeep ? CountOf(plot.Key).Cupboards.Count == 0 ? "No tool cupboard yet" : "No upkeep" : "Nothing built yet";
            int checks = l.Raid ? 1 : 3;
            float h = 42f + Mathf.Max(1, page.Count) * RowH + 8f + checks * 24f + 8f + 30f + 10f;
            UiKit.Panel(player, CostUi, "Overlay", 1f, 1f, -14f, -14f, PanelW, h, false, ui => DrawPanel(ui, l, o, page, pages, none));
        }

        // offline pictures: RCON "uikit.preview"
        private Plot _sample;

        private static Dictionary<string, int> Amounts(string text) => text.Split(',').ToDictionary(x => x.Split(' ')[0], x => int.Parse(x.Split(' ')[1]));

        private void OnUiPreview(BasePlayer bot, Action<string> snap)
        {
            var sample = new Count();
            foreach (var x in Amounts("wood 18400,stones 96250,metal.fragments 41800,metal.refined 1240")) sample.Blocks[x.Key] = x.Value;
            foreach (var x in Amounts("door.double.hinged.toptier 9,wall.frame.garagedoor 14,furnace 8,autoturret 6,cupboard.tool 4,box.wooden.large 22,lock.code 31,workbench3 1")) sample.Items[x.Key] = x.Value;
            sample.Twig["wood"] = 12300;
            _sample = new Plot { Key = "preview", MayChange = true, Private = true, Own = true };
            _counted["preview"] = sample;
            var l = LiveOf(bot);
            var o = OptOf(bot);
            Action<string> draw = name => { l.Shown = null; RefreshPanel(bot, _sample); snap(name); };
            draw("plot-cost");
            l.Page = 1;
            draw("plot-cost-2");
            l.Page = 0;
            o.Twig = o.Items = true;
            draw("plot-cost-items");
            l.Raid = true;
            draw("plot-raid-empty");
            foreach (var x in Amounts("ammo.rocket.basic 12,explosive.timed 4,explosive.satchel 9,ammo.rifle.explosive 128")) l.Used[x.Key] = x.Value;
            draw("plot-raid");
            o.Explosives = true;
            draw("plot-raid-raw");
            UiKit.Hide(bot, CostUi);
            UiKit.Panel(bot, HeightUi, "Overlay", 0.5f, 0f, 0f, 130f, HeightW, 112f, true, ui => DrawHeight(ui, "+1.10 m"));
            snap("plot-height");
            UiKit.Hide(bot, HeightUi);
            AdminChatCommands?.Call("PreviewPlotPage", bot);
            snap("tools-plot2");
            _sample = null;
            _counted.Clear();
            _live.Remove(bot.userID);
            _data.Players.Remove(bot.userID);
        }

        private static void DrawPanel(UiKit.Ui ui, Live l, Opt o, List<KeyValuePair<string, int>> rows, int pages, string none)
        {
            ui.Secondary(ui.Root, 10, 9, 26, 24, null, l.Page > 0 ? "plot.cost prev" : null, "chevron-left", 12);
            ui.Text(ui.Root, 36, 9, PanelW - 72, 24, (l.Raid ? "Raid counter" : o.Upkeep ? "Upkeep per day" : "Resource cost") + (pages > 1 ? "  " + (l.Page + 1) + "/" + pages : ""), 15, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            ui.Secondary(ui.Root, PanelW - 36, 9, 26, 24, null, l.Page < pages - 1 ? "plot.cost next" : null, "chevron-right", 12);
            float y = 42f;
            if (rows.Count == 0) { ui.Text(ui.Root, 14, y, PanelW - 28, RowH, none, 13, ui.T.Muted, TextAnchor.MiddleCenter); y += RowH; }
            foreach (var r in rows)
            {
                var def = ItemManager.FindItemDefinition(r.Key);
                ui.Item(ui.Root, r.Key, 14, y + 2, 19);
                string name = UiKit.Plain(def != null ? def.displayName.english : r.Key);
                ui.Text(ui.Root, 41, y, 120, RowH, name.Length > 19 ? name.Substring(0, 18) + "…" : name, 12, ui.T.Muted);
                ui.Text(ui.Root, PanelW - 84, y, 70, RowH, r.Value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture), 14, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
                y += RowH;
            }
            ui.Panel(ui.Root, 12, y + 3, PanelW - 24, 1, ui.T.Line);
            y += 8f;
            if (l.Raid) Check(ui, ref y, "Breakdown explosives", o.Explosives, "plot.cost explosives");
            else
            {
                Check(ui, ref y, "Include twig costs", o.Twig, "plot.cost twig");
                Check(ui, ref y, "Show upkeep", o.Upkeep, "plot.cost upkeep");
                Check(ui, ref y, "Breakdown deployables", o.Items, "plot.cost items");
            }
            y += 8f;
            if (l.Raid) ui.Secondary(ui.Root, 10, y, PanelW - 20, 30, "Resource cost", "plot.cost mode", "box");
            else ui.Danger(ui.Root, 10, y, PanelW - 20, 30, "Raid counter", "plot.cost mode", "target");
        }

        private static void Check(UiKit.Ui ui, ref float y, string text, bool on, string command)
        {
            string row = ui.Tap(ui.Root, 8, y, PanelW - 16, 24, command, UiKit.Clear, ui.T.FillHover, ui.T.FillPressed, 8);
            string box = ui.Panel(row, 6, 4, 16, 16, on ? UiKit.Build : ui.T.Fill, 5);
            if (on) ui.Icon(box, "check", 2, 2, 12, UiKit.White);
            ui.Text(row, 31, 0, PanelW - 60, 24, text, 12, on ? ui.T.Text : ui.T.Muted);
            y += 24f;
        }

        [ConsoleCommand("plot.cost")]
        private void CmdCost(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            var plot = player == null ? null : PlotOf(player);
            if (plot == null) return;
            var l = LiveOf(player);
            var o = OptOf(player);
            switch (arg.GetString(0))
            {
                case "prev": l.Page--; break;
                case "next": l.Page++; break;
                case "twig": o.Twig = !o.Twig; SaveData(); break;
                case "upkeep": o.Upkeep = !o.Upkeep; l.Page = 0; SaveData(); break;
                case "items": o.Items = !o.Items; SaveData(); break;
                case "explosives": o.Explosives = !o.Explosives; SaveData(); break;
                case "mode": l.Raid = !l.Raid; l.Page = 0; l.Used.Clear(); break;
                default: return;
            }
            RefreshPanel(player, plot);
        }

        // ---------- raid counter: what this player fires and throws ----------

        private void Use(BasePlayer player, string item)
        {
            Live l;
            if (player == null || item == null || !_live.TryGetValue(player.userID, out l) || !l.Raid) return;
            Plus(l.Used, item, 1);
        }

        private void OnWeaponFired(BaseProjectile weapon, BasePlayer player, ItemModProjectile mod, ProtoBuf.ProjectileShoot shoot)
        {
            var ammo = weapon?.primaryMagazine?.ammoType;
            if (ammo != null && ammo.shortname.Contains("explosive")) Use(player, ammo.shortname);
        }

        private void OnRocketLaunched(BasePlayer player, BaseEntity rocket)
        {
            var ammo = (player?.GetHeldEntity() as BaseProjectile)?.primaryMagazine?.ammoType;
            if (ammo != null && !ammo.shortname.Contains("smoke")) Use(player, ammo.shortname);
        }

        private void OnExplosiveThrown(BasePlayer player, BaseEntity entity, ThrownWeapon weapon) => Thrown(player, entity, weapon);

        private void OnExplosiveDropped(BasePlayer player, BaseEntity entity, ThrownWeapon weapon) => Thrown(player, entity, weapon);

        private void Thrown(BasePlayer player, BaseEntity entity, ThrownWeapon weapon)
        {
            string item;
            var bomb = entity as TimedExplosive;
            // flares, smoke and supply signals do no damage
            if (weapon != null && bomb != null && bomb.damageTypes != null && bomb.damageTypes.Any(d => d.amount > 0f) && _thrown.TryGetValue(weapon.prefabID, out item)) Use(player, item);
        }

        // ---------- the plot half of the build menu ----------

        private object DrawPlotCard(UiKit.Ui ui, string card, BasePlayer player)
        {
            var plot = _sample ?? PlotOf(player);
            if (plot == null) return null;
            var l = LiveOf(player);
            string may = plot.MayChange ? "plot.set " : null;
            ui.Text(card, 18, 13, 300, 28, "Plot", 18, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Display);
            if (!plot.MayChange) ui.Text(card, 150, 13, 296, 28, "Only the owner and his team decide", 12, ui.T.Muted, TextAnchor.MiddleRight);
            Row(ui, card, 52, "Private plot", plot.Private ? "Nobody but you gets in. Off: your team may too" : "Your team may come in too, nobody else", plot.Private, plot.Own ? may : null, "private");
            Row(ui, card, 98, "Stability", "Off: nothing falls down", !_data.Floating.ContainsKey(plot.Key), may, "stability");
            Row(ui, card, 144, "TC range", "Lines around the area of your cupboards", l.Range, "plot.set ", "range");
            Row(ui, card, 190, "Isolate plot", "You see no other island, more FPS", _isolated.Contains(player.userID), "plot.set ", "isolate");
            Row(ui, card, 236, "Plot hider", "Nobody outside sees your island", _data.Hidden.ContainsKey(plot.Key), may, "hide");
            Row(ui, card, 282, "Auto save", "The copy for your next plot, every 5 minutes and when you leave", !OptOf(player).NoAutoSave, plot.Own ? may : null, "autosave");
            ui.Secondary(card, 14, 340, 214, 38, "Save plot", "plot.do save", "download");
            ui.Secondary(card, 236, 340, 214, 38, "Load plot", "plot.do load", "folder-open");
            ui.Secondary(card, 14, 386, 140, 38, "Recenter", plot.MayChange ? "plot.do recenter" : null, "move");
            ui.Secondary(card, 162, 386, 140, 38, "Height", plot.MayChange ? "plot.do height" : null, "chevron-up");
            bool ask = Time.realtimeSinceStartup < l.AskClear;
            ui.Danger(card, 310, 386, 140, 38, ask ? "Really clear?" : "Clear plot", plot.MayChange ? "plot.do clear" : null, ask ? "triangle-alert" : "trash-2");
            return true;
        }

        private static void Row(UiKit.Ui ui, string card, float y, string text, string hint, bool on, string command, string what)
        {
            ui.Text(card, 18, y, 360, 22, text, 14, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Text(card, 18, y + 20, 360, 18, hint, 12, ui.T.Muted);
            ui.Toggle(card, 402, y + 7, on, command == null ? null : command + what);
        }

        private void Redraw(BasePlayer player) { if (UiKit.PageOf(player) == "plot") AdminChatCommands?.Call("OpenPlot", player); }

        [ConsoleCommand("plot.set")]
        private void CmdSet(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            var plot = player == null ? null : PlotOf(player);
            if (plot == null) return;
            var l = LiveOf(player);
            string what = arg.GetString(0);
            if (!plot.MayChange && what != "range" && what != "isolate" || !plot.Own && (what == "private" || what == "autosave")) return;
            switch (what)
            {
                case "private": Lobby?.Call("SetPlotPrivate", player, !plot.Private); break;
                case "stability": SetStability(plot.Key, _data.Floating.ContainsKey(plot.Key), player.userID); break;
                case "range":
                    l.Range = !l.Range;
                    l.NextRange = 0f;
                    if (l.Range && CountOf(plot.Key).Cupboards.Count == 0) UiKit.Toast(player, "There is no tool cupboard on your island yet.", "info");
                    break;
                case "isolate":
                    Change(() => { if (!_isolated.Remove(player.userID)) _isolated.Add(player.userID); }, player);
                    break;
                case "hide":
                    Change(() => { if (!_data.Hidden.Remove(plot.Key)) _data.Hidden[plot.Key] = player.userID; });
                    SaveData();
                    break;
                case "autosave":
                    var o = OptOf(player);
                    o.NoAutoSave = !o.NoAutoSave;
                    l.NextSave = 0f;                // the first one right now
                    l.SavedHash = 0;
                    SaveData();
                    break;
                default: return;
            }
            Redraw(player);
        }

        [ConsoleCommand("plot.do")]
        private void CmdDo(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            var plot = player == null ? null : PlotOf(player);
            if (plot == null) return;
            if (BaseManager == null) { UiKit.Toast(player, "The base manager is not loaded.", "triangle-alert", UiKit.Warn); return; }
            var l = LiveOf(player);
            switch (arg.GetString(0))
            {
                case "save": BaseManager.Call("PlotSaveWindow", player); return;
                case "load": BaseManager.Call("PlotMenu", player); return;
                case "recenter":
                    if (!plot.MayChange) return;
                    string why = BaseManager.Call("PlotRecenter", player, plot.Center, plot.Half) as string;
                    if (why == null) l.SavedHash = 0;        // the auto save looks only at what stands there, not where
                    UiKit.Toast(player, why ?? "Your build moves to the middle.", why == null ? "circle-check" : "info", why == null ? UiKit.Success : UiKit.Warn);
                    break;
                case "height":
                    UiKit.Close(player);
                    CmdHeight(player);
                    return;
                case "clear":
                    if (!plot.MayChange) return;
                    if (Time.realtimeSinceStartup >= l.AskClear)
                    {
                        l.AskClear = Time.realtimeSinceStartup + 5f;
                        timer.Once(5.1f, () => { if (player != null && player.IsConnected && Time.realtimeSinceStartup >= l.AskClear) Redraw(player); });
                        break;
                    }
                    l.AskClear = 0f;
                    object n = BaseManager.Call("PlotClear", player, plot.Center, plot.Half);
                    if (n is int && (int)n >= 0) UiKit.Toast(player, (int)n + " things removed, your island is empty.", "circle-check", UiKit.Success);       // -1: it has said why not
                    break;
                default: return;
            }
            _counted.Clear();
            Redraw(player);
        }

        // ---------- height: the whole build up or down ----------

        private const float HeightW = 396f, LiftWait = 0.7f;

        [ChatCommand("height")]
        private void CmdHeight(BasePlayer player)
        {
            var plot = PlotOf(player);
            if (plot == null || !plot.MayChange) { UiKit.Toast(player, plot == null ? "Go to your plot first: /home" : "Only the owner of this plot and his team can do that.", "info", UiKit.Warn); return; }
            var l = LiveOf(player);
            l.Height = null;
            ShowHeight(player, l, plot);
        }

        [ChatCommand("hoehe")]
        private void CmdHoehe(BasePlayer player) => CmdHeight(player);

        [ConsoleCommand("plot.height")]
        private void CmdHeightButton(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null) return;
            if (arg.GetString(0) == "close") { UiKit.Hide(player, HeightUi); return; }
            var plot = PlotOf(player);
            if (plot == null || !plot.MayChange) return;
            var l = LiveOf(player);
            l.Lift = Mathf.Clamp(l.Lift + Mathf.Clamp(arg.GetFloat(0), -1f, 1f), -20f, 20f);
            int turn = ++l.LiftTurn;
            ShowHeight(player, l, plot);
            timer.Once(LiftWait, () => Lift(player, l, turn));       // several clicks are one move
        }

        private void Lift(BasePlayer player, Live l, int turn)
        {
            if (player == null || !player.IsConnected || turn != l.LiftTurn || Mathf.Abs(l.Lift) < 0.01f) return;
            var plot = PlotOf(player);
            if (plot == null || !plot.MayChange) { l.Lift = 0f; return; }
            string why = BaseManager == null ? "The base manager is not loaded." : BaseManager.Call("PlotLift", player, plot.Center, plot.Half, l.Lift) as string;
            if (why == "") { timer.Once(0.5f, () => Lift(player, l, turn)); return; }        // the last move is still under way
            l.Lift = 0f;
            l.SavedHash = 0;
            if (why != null) UiKit.Toast(player, why, "info", UiKit.Warn);
            if (UiKit.IsShown(player, HeightUi)) ShowHeight(player, l, plot);
        }

        // the lowest foundation above the ground of the island, with the clicks that are still waiting
        private void ShowHeight(BasePlayer player, Live l, Plot plot)
        {
            HashSet<BaseEntity> set;
            float low = float.MaxValue;
            if (_parts.TryGetValue(plot.Key, out set)) foreach (var e in set) if (e is BuildingBlock && !e.IsDestroyed && e.ShortPrefabName.StartsWith("foundation")) low = Mathf.Min(low, e.transform.position.y - plot.Center.y);
            string text = low == float.MaxValue ? "-" : (low + l.Lift).ToString("+0.00;-0.00;0.00", System.Globalization.CultureInfo.InvariantCulture) + " m";
            if (text == l.Height && UiKit.IsShown(player, HeightUi)) return;
            l.Height = text;
            UiKit.Panel(player, HeightUi, "Overlay", 0.5f, 0f, 0f, 130f, HeightW, 112f, true, ui => DrawHeight(ui, text));
        }

        private static void DrawHeight(UiKit.Ui ui, string text)
        {
            ui.Text(ui.Root, 18, 12, 300, 24, "Height of your build", 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            ui.Secondary(ui.Root, HeightW - 40, 11, 28, 26, null, "plot.height close", "x", 12);
            ui.Secondary(ui.Root, 14, 52, 60, 44, "-1 m", "plot.height -1");
            ui.Secondary(ui.Root, 80, 52, 60, 44, null, "plot.height -0.1", "minus", 16);
            ui.Text(ui.Root, 140, 52, HeightW - 280, 44, text, 18, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            ui.Secondary(ui.Root, HeightW - 140, 52, 60, 44, null, "plot.height 0.1", "plus", 16);
            ui.Secondary(ui.Root, HeightW - 74, 52, 60, 44, "+1 m", "plot.height 1");
        }

        private void AutoSave(BasePlayer player, Live l, Plot plot)
        {
            l.NextSave = Time.realtimeSinceStartup + SaveEvery;
            int hash = CountOf(plot.Key).Hash;
            if (hash == l.SavedHash) return;
            var o = OptOf(player);
            object done = Store(player, SlotOf(o, plot.Key, plot.Found), plot.Center, plot.Half);
            if (!(done is int) || (int)done < 0) return;
            l.SavedHash = hash;
            if (plot.Found || o.Extra.Contains(plot.Key) || o.Follow == null || !plot.Key.StartsWith("build_") || Coming(player, o, (int)done)) return;
            o.Follow = null;            // from now on "autosave" is what follows him
            SaveData();
        }

        // ---------- stability ----------

        private object OnEntityStabilityCheck(StabilityEntity e)
        {
            string key = e == null ? null : IslandOf(e);
            return key != null && _data.Floating.ContainsKey(key) ? (object)true : null;
        }

        private void SetStability(string key, bool on, ulong by)
        {
            if (on) _data.Floating.Remove(key); else _data.Floating[key] = by;
            SaveData();
            Listen();
            HashSet<BaseEntity> set;
            if (!on || !_parts.TryGetValue(key, out set)) return;
            foreach (var e in set.OfType<StabilityEntity>().ToList()) if (e != null && !e.IsDestroyed) e.UpdateStability();       // what nothing holds falls now
        }

        // ---------- isolate and hide ----------

        private readonly HashSet<ulong> _isolated = new HashSet<ulong>();
        private readonly Dictionary<ulong, string> _home = new Dictionary<ulong, string>(), _at = new Dictionary<ulong, string>();     // the plot a player builds on, the plot he is over

        private void Listen()
        {
            if (_data.Hidden.Count > 0 || _isolated.Count > 0) Subscribe(nameof(CanNetworkTo)); else Unsubscribe(nameof(CanNetworkTo));
            if (_data.Floating.Count > 0) Subscribe(nameof(OnEntityStabilityCheck)); else Unsubscribe(nameof(OnEntityStabilityCheck));
        }

        private object CanNetworkTo(BaseNetworkable entity, BasePlayer viewer) => Blind(viewer, entity) ? (object)false : null;

        private bool Blind(BasePlayer viewer, BaseNetworkable entity)
        {
            var e = entity as BaseEntity;
            if (viewer == null || e == null) return false;
            for (var up = e.GetParentEntity(); up != null; up = e.GetParentEntity()) e = up;
            if (e == viewer) return false;
            string home, at;
            _home.TryGetValue(viewer.userID, out home);
            var body = e as BasePlayer;
            if (body == null || !_at.TryGetValue(body.userID, out at)) at = IslandOf(e);
            if (at == null || at == home || !_data.Hidden.ContainsKey(at) && (home == null || !_isolated.Contains(viewer.userID))) return false;
            var station = e as BoatBuildingStation;
            return station == null || !station.IsStatic;        // belongs to the map
        }

        // who walks from island to island sees other things and is seen by others
        private void Follow(BasePlayer p, Plot plot)
        {
            string at = IslandAt(p.transform.position), home = plot?.Key ?? at, was;
            if (!_at.TryGetValue(p.userID, out was) || was != at) Change(() => _at[p.userID] = at, null, p);
            if (!_home.TryGetValue(p.userID, out was) || was != home) Change(() => _home[p.userID] = home, p);
        }

        // Changes who sees what and brings the clients up to date: one viewer (null = all), one moved player (null = everything around)
        private void Change(Action change, BasePlayer viewer = null, BasePlayer moved = null)
        {
            bool before = _data.Hidden.Count > 0 || _isolated.Count > 0;
            var viewers = viewer != null ? new List<BasePlayer> { viewer } : BasePlayer.activePlayerList.Where(x => x != moved).ToList();
            var blind = viewers.ToDictionary(v => v, v => before ? new HashSet<BaseEntity>(Around(v, moved).Where(e => Blind(v, e))) : new HashSet<BaseEntity>());
            change();
            if (!before && _data.Hidden.Count == 0 && _isolated.Count == 0) return;
            Listen();
            foreach (var v in viewers)
            {
                if (v.net?.connection == null) continue;
                var to = new List<Connection> { v.net.connection };
                foreach (var e in Around(v, moved).OrderBy(x => x.HasParent()).ToList())        // bodies before what they hold
                {
                    bool now = Blind(v, e), had = blind[v].Contains(e);
                    if (now && !had) e.OnNetworkSubscribersLeave(to);
                    else if (!now && had) e.OnNetworkSubscribersEnter(to);
                }
            }
        }

        private static IEnumerable<BaseEntity> Around(BasePlayer viewer, BasePlayer moved)
        {
            var groups = viewer.net?.subscriber?.subscribed;
            if (groups == null) yield break;
            foreach (var group in groups)
            {
                if (group.networkables == null || moved != null && moved.net?.group != group) continue;
                foreach (var n in group.networkables)
                {
                    var e = n.handler as BaseEntity;
                    if (e == null || e.IsDestroyed || moved != null && e != moved && !moved.children.Contains(e)) continue;
                    yield return e;
                }
            }
        }

        // ---------- TC range ----------

        private const float Reach = 16f;        // how far a cupboard protects beyond every part of its building

        private void DrawRange(BasePlayer player, Live l, Plot plot)
        {
            l.NextRange = Time.realtimeSinceStartup + RangeRedraw;
            var lines = new List<Vector3[]>();
            foreach (var tc in CountOf(plot.Key).Cupboards.OfType<BuildingPrivlidge>())
            {
                var building = tc.GetBuilding();
                if (building == null) continue;
                var spots = building.buildingBlocks.Where(b => b != null && !b.IsDestroyed).Select(b => new Vector2(Mathf.Round(b.transform.position.x * 2f) / 2f, Mathf.Round(b.transform.position.z * 2f) / 2f)).Distinct().ToList();
                lines.AddRange(Outline(spots, plot.Center.y + 0.4f));
            }
            if (lines.Count == 0) return;
            // like AsAdmin in BaseManager: only who is neither admin nor developer becomes an admin for the moment
            bool admin = player.IsAdmin || player.IsDeveloper;
            if (!admin) { player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true); player.SendNetworkUpdateImmediate(); }
            try { foreach (var a in lines.Take(400)) player.SendConsoleCommand("ddraw.line", RangeRedraw + 0.3f, new Color(0.6f, 2.4f, 1.2f), a[0], a[1]); }
            finally { if (!admin) { player.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, false); player.SendNetworkUpdateImmediate(); } }
        }

        // The edge of all circles together. shortcut: every part counts as a circle of 1.5 m, the game measures from its real box, so a corner is up to half a metre off
        private static List<Vector3[]> Outline(List<Vector2> spots, float y)
        {
            const int steps = 36;
            const float r = Reach + 1.5f;
            var lines = new List<Vector3[]>();
            foreach (var s in spots)
                for (int i = 0; i < steps; i++)
                {
                    float a = i * Mathf.PI * 2f / steps, b = (i + 1) * Mathf.PI * 2f / steps;
                    Vector2 p = s + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r, q = s + new Vector2(Mathf.Cos(b), Mathf.Sin(b)) * r, mid = (p + q) / 2f;
                    if (spots.Any(o => o != s && (o - mid).sqrMagnitude < (r - 0.1f) * (r - 0.1f))) continue;
                    lines.Add(new[] { new Vector3(p.x, y, p.y), new Vector3(q.x, y, q.y) });
                }
            return lines;
        }

        // ---------- self-check (RCON) ----------

        [ConsoleCommand("plot.test")]
        private void CmdTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            Action<bool, string> check = (ok, text) => { if (!ok) problems.Add(text); };
            ReadIslands();
            check(_islands.Count > 0, "the lobby names no build island");

            // explosives come down to farmed things
            var rocket = Raw(new Dictionary<string, int> { { "ammo.rocket.basic", 2 } });
            check(rocket.ContainsKey("sulfur") && rocket.ContainsKey("charcoal") && rocket.ContainsKey("metalpipe") && !rocket.ContainsKey("gunpowder") && !rocket.ContainsKey("explosives"), "rocket: " + Text(rocket));
            var c4 = Raw(new Dictionary<string, int> { { "explosive.timed", 1 } });
            check(c4.ContainsKey("sulfur") && c4.ContainsKey("techparts"), "C4: " + Text(c4));
            var satchel = Raw(new Dictionary<string, int> { { "explosive.satchel", 1 } });
            check(satchel.ContainsKey("sulfur") && satchel.ContainsKey("rope") && !satchel.ContainsKey("grenade.beancan"), "satchel: " + Text(satchel));
            foreach (var need in new[] { "explosive.timed", "explosive.satchel", "grenade.f1", "grenade.beancan" }) check(_thrown.ContainsValue(need), need + " is not counted when thrown");

            var blank = _itemOf.Values.Where(d => Plain(d).shortname.StartsWith("base.")).Select(d => d.shortname).ToList();
            check(_itemOf.Values.Any(d => d.isRedirectOf != null && d.isRedirectOf.shortname == "base.half.shelves") && blank.Count == 0, "no picture for " + string.Join(" ", blank));

            // a small base far above an island: what it costs, with and without the checkboxes
            if (_islands.Count > 0)
            {
                var at = _islands.First();
                var center = new Vector3(at.Value.x, at.Value.y + 45f, at.Value.z);
                _counted.Clear();
                var was = CountOf(at.Key);
                var built = new List<BaseEntity>();
                ulong floatedBy, hiddenBy;
                bool floating = _data.Floating.TryGetValue(at.Key, out floatedBy), hidden = _data.Hidden.TryGetValue(at.Key, out hiddenBy);
                _data.Floating[at.Key] = 1;
                Listen();
                try
                {
                    for (int i = 0; i < 2; i++)
                    {
                        var b = GameManager.server.CreateEntity("assets/prefabs/building core/foundation/foundation.prefab", center + Vector3.right * 3f * i) as BuildingBlock;
                        b.Spawn();
                        b.ChangeGradeAndSkin(i == 0 ? BuildingGrade.Enum.Twigs : BuildingGrade.Enum.Stone, 0);
                        built.Add(b);
                    }
                    foreach (var item in new[] { "furnace", "cupboard.tool" })
                    {
                        var path = ItemManager.FindItemDefinition(item).GetComponent<ItemModDeployable>().entityPrefab.resourcePath;
                        var e = GameManager.server.CreateEntity(path, center + Vector3.up * 0.2f + Vector3.forward * (item == "furnace" ? 1f : -1f));
                        e.Spawn();
                        built.Add(e);
                    }
                    _counted.Clear();
                    var c = CountOf(at.Key);
                    int wood = After(was.Twig, c.Twig, "wood"), stone = After(was.Blocks, c.Blocks, "stones");
                    check(wood > 0 && stone > 0 && After(was.Blocks, c.Blocks, "wood") == 0, "blocks: twig wood " + wood + ", stone " + stone);
                    check(After(was.Items, c.Items, "furnace") == 1 && c.Cupboards.Count == was.Cupboards.Count + 1 && c.Hash != was.Hash, "deployables: " + Text(c.Items));
                    check(After(Cost(was, true, false), Cost(c, true, false), "wood") == wood && After(Cost(was, false, false), Cost(c, false, false), "wood") == 0, "the twig checkbox");
                    check(After(Cost(was, false, true), Cost(c, false, true), "stones") > stone && !Cost(c, false, true).ContainsKey("furnace"), "the breakdown of deployables");
                    check(Sorted(new Dictionary<string, int> { { "furnace", 0 }, { "stones", 5 }, { "wood", 1 } }).Select(x => x.Key).SequenceEqual(new[] { "wood", "stones" }), "rows with 0 or the order");
                    check(OnEntityStabilityCheck((BuildingBlock)built[0]) != null, "stability is still checked on a floating plot");
                    check(BaseManager == null || BaseManager.Call("UpkeepOf", c.Cupboards) is Dictionary<string, int>, "no upkeep from BaseManager");

                    // the visibility rule, with made-up viewers
                    var a = new BasePlayer[2];
                    for (int i = 0; i < 2; i++) { a[i] = (BasePlayer)GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", center + Vector3.up * 3f); a[i].userID = 9000100UL + (ulong)i; a[i].Spawn(); built.Add(a[i]); }
                    _home[a[0].userID] = at.Key;
                    _home[a[1].userID] = "somewhere else";
                    _data.Hidden.Remove(at.Key);
                    check(!Blind(a[0], built[0]) && !Blind(a[1], built[0]), "somebody is blind without any switch");
                    _data.Hidden[at.Key] = a[0].userID;
                    check(!Blind(a[0], built[0]) && Blind(a[1], built[0]) && Blind(a[1], a[0]) && !Blind(a[1], a[1]), "the plot hider");
                    _data.Hidden.Remove(at.Key);
                    _isolated.Add(a[1].userID);
                    check(Blind(a[1], built[0]) && !Blind(a[0], built[0]), "isolate plot");
                    _isolated.Remove(a[1].userID);
                }
                catch (Exception e) { problems.Add(e.ToString()); }
                foreach (var e in built) { var p = e as BasePlayer; if (p != null) { _home.Remove(p.userID); _at.Remove(p.userID); } if (e != null && !e.IsDestroyed) e.Kill(); }
                if (floating) _data.Floating[at.Key] = floatedBy; else _data.Floating.Remove(at.Key);
                if (hidden) _data.Hidden[at.Key] = hiddenBy; else _data.Hidden.Remove(at.Key);
                SaveData();
                _counted.Clear();
                check(CountOf(at.Key).Hash == was.Hash, "removed parts are still counted");
                Listen();
            }
            var ring = Outline(new List<Vector2> { Vector2.zero, new Vector2(3f, 0f) }, 0f);
            check(ring.Count > 30 && ring.All(x => x[0].magnitude > Reach && x[0].magnitude < Reach + 6f), "TC range: " + ring.Count + " lines");
            Puts("plot tools: " + _islands.Count + " islands, " + _parts.Sum(x => x.Value.Count) + " parts, rocket x2 = " + Text(rocket) + ", C4 = " + Text(c4) + ", satchel = " + Text(satchel) + ". " +
                (problems.Count == 0 ? "PASS" : problems.Count + " problems\n  " + string.Join("\n  ", problems.ToArray())));
        }

        private static int After(Dictionary<string, int> before, Dictionary<string, int> now, string key) { int a, b; before.TryGetValue(key, out a); now.TryGetValue(key, out b); return b - a; }

        private static string Text(Dictionary<string, int> d) => string.Join(" ", d.Select(x => x.Key + ":" + x.Value));
    }
}
