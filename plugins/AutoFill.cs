// Requires: UiKit
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    // Fills only what a player places himself (OnEntityBuilt). Loaded bases, /undo and restores spawn their boxes without that
    // hook and bring their own contents, so they never get here. Symmetric copies come without it too and are looked up.
    [Info("AutoFill", "Alex", "1.0.0")]
    [Description("Boxes of the Storage Box Pack are full as you place them, lockers ask for a kit in the chat, /autofill manages it all")]
    public class AutoFill : RustPlugin
    {
        [PluginReference] private Plugin AdminChatCommands, Lobby, BaseManager, Loadout;

        private const string DataFile = "AutoFill", LoadoutFile = "Loadout", LowGrade = "lowgrade";
        private const float AnswerTime = 5f, HintEvery = 600f, CopyDelay = 0.1f;      // symmetric copies are there one tick after the original
        private const int LockerRow = 14, LockerWear = 8, LockerRows = 3, BackpackSlot = 7;     // per row 8 wear slots (last = backpack), then 6 belt slots
        private const int MaxPresets = 60;

        // ---------- what goes in by default ----------

        // One stack per slot in this order: item[:amount][=ammo][+attachment...][*slots], without an amount a full stack.
        // Taken from the base 2x2_tower where it has such a box. A large box has 8 rows of 6, a small one 3.
        private class Kind { public string Key, Name, Item; public int Slots = 48; public string Text; public List<Stack> Default; }

        private static readonly Kind[] Kinds =
        {
            new Kind { Key = "comps", Name = "Components", Item = "component.box.comps.large", Text = "metalpipe*4 metalblade*2 metalspring*3 sheetmetal*2 gears*4 roadsigns*3 semibody*3 riflebody*3 smgbody*2 techparts*2 sewingkit*3 rope*3 tarp*3 propanetank fuse targeting.computer:10 cctv.camera:10 fuse.highgrade*4 blueprintbook:30 blueprintpage:80 blueprintfragment:100" },
            new Kind { Key = "guns", Name = "Guns", Item = "component.box.guns.large", Text = "rifle.ak+laser+ext+holo*10 m16a2+holo+laser*4 lmg.m249+holo+laser*2 shotgun.m4+laser+holo*2 rifle.bolt+scope+laser*5 rifle.sks+holo+laser+gas*5 smg.mp5+holo+laser*8 smg.2*4 rifle.semiauto*2 rocket.launcher*3 homingmissile.launcher*3" },
            new Kind { Key = "ammo", Name = "Ammo", Item = "component.box.ammo.large", Text = "ammo.rifle*18 ammo.pistol*12 ammo.rifle.hv ammo.rifle.incendiary ammo.rifle.explosive ammo.pistol.hv*2 ammo.pistol.fire ammo.shotgun*2 ammo.shotgun.fire*2 ammo.shotgun.slug*2 ammo.rocket.hv*2 ammo.rocket.fire*2 ammo.grenadelauncher.he*2" },
            new Kind { Key = "explosives", Name = "Explosives", Item = "component.box.explosives.large", Text = "ammo.rocket.basic*18 explosive.timed*3 explosive.satchel*3 ammo.rifle.explosive*6 grenade.f1*6 explosives*3 grenade.beancan*3 ammo.grenadelauncher.he*3 grenade.smoke*3" },
            new Kind { Key = "armor", Name = "Armor", Item = "component.box.armor.large", Text = Seven("metal.facemask metal.plate.torso roadsign.kilt roadsign.gloves hoodie pants ") + "shoes.boots*6" },
            new Kind { Key = "clothing", Name = "Clothing", Item = "component.box.clothing.large", Text = "hazmatsuit*12 nightvisiongoggles*6 heavy.plate.helmet*3 heavy.plate.jacket*3 heavy.plate.pants*3 jacket*3 coffeecan.helmet*6 roadsign.kilt*6 mask.bandana*3 largebackpack*3" },
            new Kind { Key = "meds", Name = "Medical", Item = "component.box.meds.large", Text = "syringe.medical*24 largemedkit*6 medical.honey.bandage*6 bandage*6 antiradpills*6" },
            new Kind { Key = "food", Name = "Food", Item = "component.box.food.large", Text = "meat.pork.cooked*12 bearmeat.cooked*6 bread.loaf*6 pie.hunters*6 honey*6 healingtea.advanced*6 maxhealthtea.advanced*3 oretea.advanced*3" },
            new Kind { Key = "tools", Name = "Tools", Item = "component.box.tools.large", Text = "jackhammer*6 chainsaw*6 icepick.salvaged*6 axe.salvaged*6 pickaxe*6 hatchet*6 pickaxe*3 hatchet*3 hammer*2 hammer.salvaged tool.binoculars flashlight.held metal.detector" },
            new Kind { Key = "metal", Name = "Metal", Item = "component.box.metal.large", Text = "metal.fragments*36 metal.refined*12" },
            new Kind { Key = "ore", Name = "Ore", Item = "component.box.ore.large", Text = "sulfur.ore*24 metal.ore*18 hq.metal.ore*6" },
            new Kind { Key = "sulfur", Name = "Sulfur", Item = "component.box.sulfur.large", Text = "sulfur*36 gunpowder*12" },
            new Kind { Key = "charcoal", Name = "Charcoal", Item = "component.box.charcoal.large", Text = "charcoal*48" },
            new Kind { Key = "wood", Name = "Wood", Item = "component.box.wood.large", Text = "wood*48" },
            new Kind { Key = "stone", Name = "Stone", Item = "component.box.stone.large", Text = "stones*48" },
            new Kind { Key = "scrap", Name = "Scrap", Item = "component.box.scrap.large", Text = "scrap*24" },
            new Kind { Key = LowGrade, Name = "Low grade", Item = "box.wooden", Slots = 18, Text = "aiming.module.mlrs*3 crude.oil leather lowgradefuel ammo.rocket.mlrs*3 lowgradefuel*2 cloth ammo.rocket.mlrs*2 metal.fragments cloth leather bone.fragments" },
        };

        private static string Seven(string row) => string.Concat(Enumerable.Repeat(row, 7));

        private static readonly Dictionary<string, string> Mods = new Dictionary<string, string>
        {
            { "holo", "weapon.mod.holosight" }, { "laser", "weapon.mod.lasersight" }, { "ext", "weapon.mod.extendedmags" }, { "scope", "weapon.mod.small.scope" },
            { "boost", "weapon.mod.muzzleboost" }, { "gas", "weapon.mod.gascompressionovedrive" },
        };

        // Locker kits for everybody who has not saved one of that name with /easylocker: the ones of the server owner, without skins.
        private const string Armor = "jacket metal.facemask roadsign.kilt roadsign.gloves pants hoodie", Meds = " largemedkit syringe.medical syringe.medical ammo.rifle grenade.f1";
        private static readonly Dictionary<string, List<Stack>> KitDefaults = new Dictionary<string, List<Stack>>
        {
            { "ak", Kit(Armor, "rifle.ak+holo+laser+ext" + Meds) },
            { "m16", Kit(Armor, "m16a2+laser+holo+ext" + Meds) },
            { "m2", Kit(Armor, "lmg.m249+holo+laser+boost" + Meds) },
            { "benelli", Kit(Armor, "shotgun.m4=ammo.shotgun.fire+holo+laser+boost+ext heavy.plate.helmet heavy.plate.jacket heavy.plate.pants ammo.shotgun.fire:48 syringe.medical") },
            { "bolt", Kit(Armor, "hmlmg+holo+laser+boost rifle.bolt+laser+scope largemedkit syringe.medical ammo.rifle grenade.f1") },
            { "l96", Kit(Armor, "m16a2+holo+laser rifle.l96+scope+laser largemedkit syringe.medical ammo.rifle grenade.f1") },
            { "mp5", Kit("jacket coffeecan.helmet roadsign.kilt burlap.gloves pants hoodie", "smg.mp5+laser+holo+boost+ext largemedkit syringe.medical syringe.medical syringe.medical ammo.pistol") },
        };

        private static readonly Preset[] PresetDefaults =
        {
            Rows("AK", "ak", "ak", "ak"), Rows("AK2", "ak", "ak", "benelli"), Rows("AK3", "ak", "ak", "bolt"), Rows("AK4", "ak", "l96", "benelli"),
            Rows("AK6", "m2", "benelli", "ak"), Rows("M16", "l96", "m16", "m16"), Rows("M16.1", "m16", "m16", "m16"),
        };

        private static Preset Rows(string name, params string[] kits) => new Preset { Name = name, Rows = kits.Select(k => new Row { Kit = k }).ToList() };

        private static List<Stack> Kit(string wear, string belt)
        {
            var list = Parse(wear);
            foreach (var s in Parse(belt)) { s.P += LockerWear; list.Add(s); }
            return list;
        }

        private static List<Stack> Parse(string text)
        {
            var list = new List<Stack>();
            foreach (var word in text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var m = Regex.Match(word, @"^([^:=+*]+)(?::(\d+))?(?:=([^+*]+))?((?:\+\w+)*)(?:\*(\d+))?$");
                int count = m.Groups[5].Success ? int.Parse(m.Groups[5].Value) : 1;
                for (int i = 0; i < count; i++)
                {
                    int slot = 0;
                    list.Add(new Stack
                    {
                        N = m.Groups[1].Value, A = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0, P = list.Count, Ammo = m.Groups[3].Success ? m.Groups[3].Value : null,
                        In = m.Groups[4].Length == 0 ? null : m.Groups[4].Value.Substring(1).Split('+').Select(x => new Stack { N = Mods[x], A = 1, P = slot++ }).ToList(),
                    });
                }
            }
            return list;
        }

        // ---------- data ----------

        private class Stack
        {
            public string N;                                    // short name
            public int A;                                       // amount, 0 = full stack
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public int P;                 // slot
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate), DefaultValue(-1)] public int Load = -1;    // loaded rounds, -1 = full
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public ulong S;               // skin, only given to who owns it
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public float C, M;            // condition, max. condition, 0 = new
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Ammo;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public List<Stack> In;              // attachments, backpack

            public Stack Clone()
            {
                var copy = (Stack)MemberwiseClone();
                copy.In = AutoFill.Clone(In);
                return copy;
            }
        }

        private static List<Stack> Clone(List<Stack> list) => list?.Select(s => s.Clone()).ToList();

        // a row is a kit by its name (a kit saved again changes the row too), or items of its own
        private class Row
        {
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public string Kit;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)] public List<Stack> Items;
            public Row Clone() => new Row { Kit = Kit, Items = AutoFill.Clone(Items) };
        }

        private class Preset
        {
            public string Name;
            public List<Row> Rows = new List<Row>();
            public Preset Clone() => new Preset { Name = Name, Rows = Rows.Select(r => r.Clone()).ToList() };
        }

        // only what a player changed, everything else follows the defaults
        private class Mine
        {
            public HashSet<string> Off = new HashSet<string>();                 // "all", a kind, or "#" + preset
            public Dictionary<string, List<Stack>> Boxes = new Dictionary<string, List<Stack>>();
            public Dictionary<string, Preset> Presets = new Dictionary<string, Preset>();
            public HashSet<string> Gone = new HashSet<string>();                // deleted default presets
        }

        private Dictionary<ulong, Mine> _data = new Dictionary<ulong, Mine>();
        private static readonly Mine Nothing = new Mine();

        private Mine Read(ulong id) { Mine m; return _data.TryGetValue(id, out m) ? m : Nothing; }

        private Mine Write(ulong id)
        {
            Mine m;
            if (!_data.TryGetValue(id, out m)) _data[id] = m = new Mine();
            return m;
        }

        private void SaveData() => Interface.Oxide.DataFileSystem.WriteObject(DataFile, _data);

        // a file nobody can read is set aside, not overwritten; single broken entries are dropped
        private Dictionary<ulong, Mine> ReadData(string name)
        {
            string path = Path.Combine(Interface.Oxide.DataDirectory, name + ".json");
            Dictionary<ulong, Mine> data = null;
            try { if (File.Exists(path)) data = JsonConvert.DeserializeObject<Dictionary<ulong, Mine>>(File.ReadAllText(path)); }
            catch (Exception e)
            {
                PrintWarning("Could not read " + name + ".json, starting with the defaults (the old file is " + name + ".json.broken): " + e.Message);
                try { File.Copy(path, path + ".broken", true); } catch (Exception) { }
            }
            data = data ?? new Dictionary<ulong, Mine>();
            foreach (var id in data.Keys.ToList())
            {
                var m = data[id];
                if (m == null) { data.Remove(id); continue; }
                m.Off = m.Off ?? new HashSet<string>();
                m.Gone = m.Gone ?? new HashSet<string>();
                m.Boxes = (m.Boxes ?? new Dictionary<string, List<Stack>>()).Where(b => b.Value != null).ToDictionary(b => b.Key, b => Sound(b.Value));
                m.Presets = (m.Presets ?? new Dictionary<string, Preset>()).Where(p => p.Value?.Rows != null && !string.IsNullOrEmpty(p.Value.Name)).ToDictionary(p => p.Key, p => p.Value);
                foreach (var p in m.Presets.Values)
                {
                    for (int i = 0; i < p.Rows.Count; i++) { p.Rows[i] = p.Rows[i] ?? new Row(); if (p.Rows[i].Items != null) p.Rows[i].Items = Sound(p.Rows[i].Items); }
                    while (p.Rows.Count < LockerRows) p.Rows.Add(new Row());
                    if (p.Rows.Count > LockerRows) p.Rows.RemoveRange(LockerRows, p.Rows.Count - LockerRows);
                }
            }
            return data;
        }

        private static List<Stack> Sound(List<Stack> list)
        {
            list.RemoveAll(s => s == null || string.IsNullOrEmpty(s.N) || s.P < 0);
            foreach (var s in list) if (s.In != null) Sound(s.In);
            return list.GroupBy(s => s.P).Select(g => g.First()).ToList();
        }

        // ---------- kits: the player's own from Loadout first, then the ones above ----------

        // the part of Loadout's data file that matters here
        private class Saved { public int ItemId, Amount, Slot, AmmoType, AmmoCount; public ulong Skin; public float Condition, MaxCondition; public List<Saved> Contents; }
        private class SavedKit { public List<Saved> Belt, Wear; }
        private class SavedPlayer { public Dictionary<string, SavedKit> Lockers; }

        private Dictionary<ulong, SavedPlayer> _loadouts = new Dictionary<ulong, SavedPlayer>();
        private DateTime _loadoutsFrom;

        private Dictionary<string, SavedKit> SavedKits(ulong id)
        {
            string path = Path.Combine(Interface.Oxide.DataDirectory, LoadoutFile + ".json");
            try
            {
                var time = File.GetLastWriteTimeUtc(path);          // Loadout writes it with every change
                if (time != _loadoutsFrom && File.Exists(path))
                {
                    _loadouts = JsonConvert.DeserializeObject<Dictionary<ulong, SavedPlayer>>(File.ReadAllText(path)) ?? new Dictionary<ulong, SavedPlayer>();
                    _loadoutsFrom = time;
                }
            }
            catch (Exception e) { PrintWarning("Could not read the locker kits of Loadout: " + e.Message); }
            SavedPlayer p;
            return _loadouts.TryGetValue(id, out p) && p?.Lockers != null ? p.Lockers : new Dictionary<string, SavedKit>();
        }

        private static List<Stack> Convert(SavedKit kit) =>
            (kit.Wear ?? new List<Saved>()).Select(s => Convert(s, 0)).Concat((kit.Belt ?? new List<Saved>()).Select(s => Convert(s, LockerWear))).Where(s => s != null && s.P < LockerRow).ToList();

        private static Stack Convert(Saved s, int offset)
        {
            var def = s == null ? null : ItemManager.FindItemDefinition(s.ItemId);
            return def == null ? null : new Stack
            {
                N = def.shortname, A = s.Amount, P = s.Slot + offset, S = s.Skin, C = s.Condition, M = s.MaxCondition, Load = s.AmmoCount,
                Ammo = s.AmmoType == 0 ? null : ItemManager.FindItemDefinition(s.AmmoType)?.shortname,
                In = s.Contents?.Select(c => Convert(c, 0)).Where(c => c != null).ToList(),
            };
        }

        private static string Key(string name) => Regex.Replace(name ?? "", @"\s+", "").ToLowerInvariant();

        // the L96 is easily saved as "l98"
        private static string Alias(string kit) => kit == "l96" ? "l98" : kit == "l98" ? "l96" : null;

        private List<Stack> KitOf(ulong id, string name, out bool own)
        {
            own = true;
            var saved = SavedKits(id);
            foreach (var key in new[] { Key(name), Alias(Key(name)) })
                foreach (var pair in saved) if (key != null && pair.Value != null && Key(pair.Key) == key) return Convert(pair.Value);
            own = false;
            List<Stack> kit;
            return KitDefaults.TryGetValue(Key(name), out kit) || KitDefaults.TryGetValue(Alias(Key(name)) ?? "", out kit) ? kit : null;
        }

        private List<string> KitNames(ulong id)
        {
            var own = SavedKits(id).Keys.OrderBy(k => k).ToList();
            return own.Concat(KitDefaults.Keys.Where(k => !own.Any(o => Key(o) == k || Key(o) == Alias(k)))).ToList();
        }

        private List<Stack> RowItems(ulong id, Row row)
        {
            bool own;
            return row.Items ?? (row.Kit == null ? null : KitOf(id, row.Kit, out own)) ?? new List<Stack>();
        }

        // ---------- presets ----------

        private List<Preset> PresetsOf(ulong id)
        {
            var mine = Read(id);
            var list = new List<Preset>();
            foreach (var d in PresetDefaults)
            {
                Preset changed;
                if (!mine.Gone.Contains(Key(d.Name))) list.Add(mine.Presets.TryGetValue(Key(d.Name), out changed) ? changed : d);
            }
            list.AddRange(mine.Presets.Values.Where(p => PresetDefaults.All(d => Key(d.Name) != Key(p.Name))));
            return list;
        }

        private Preset PresetOf(ulong id, string key) => PresetsOf(id).FirstOrDefault(p => Key(p.Name) == key);

        private bool On(ulong id, string key) => !Read(id).Off.Contains(key);

        // a preset by its name, else one saved kit for all rows
        private Preset Named(ulong id, string text)
        {
            string key = Key(text);
            if (key == "") return null;
            var list = PresetsOf(id);
            var found = list.FirstOrDefault(p => Key(p.Name) == key) ?? (key == "ak1" ? list.FirstOrDefault(p => Key(p.Name) == "ak") : null);
            if (found != null) return On(id, "#" + Key(found.Name)) ? found : null;
            bool own;
            return KitOf(id, key, out own) == null ? null : Rows(text.Trim(), key, key, key);
        }

        private List<Stack> BoxItems(ulong id, Kind kind)
        {
            List<Stack> own;
            return Read(id).Boxes.TryGetValue(kind.Key, out own) ? own : kind.Default;
        }

        // ---------- putting items in ----------

        // like /easybox: building is free on a build island, while a raid is prepared and for admins with buffs, never in a match or a running raid
        private bool MayFill(BasePlayer player) =>
            player != null && (AdminChatCommands?.Call("HasBuffs", player) is true || Lobby?.Call("BuildPlot", player) is Vector4);

        private static readonly Dictionary<string, ItemDefinition> _defs = new Dictionary<string, ItemDefinition>();

        private static ItemDefinition Def(string name)
        {
            ItemDefinition def;
            if (_defs.TryGetValue(name, out def)) return def;
            return _defs[name] = ItemManager.FindItemDefinition(name);
        }

        // Facepunch's server rules: nothing a player has not bought. The game's own checks say yes to everything for admins, so these ask Steam.
        private static bool Owns(BasePlayer player, int id)
        {
            var steam = player.blueprints?.steamInventory;
            if (steam == null) return false;
            return player.AllSkinsUnlocked ? steam.Items != null && steam.Items.Any(i => i.DefinitionId == id) : player.blueprints.CheckSkinOwnership(id, player);
        }

        private static bool ForEverybody(ItemDefinition def) => def.isRedirectOf == null && def.steamItem == null && (def.steamDlc == null || def.steamDlc.bypassLicenseCheck);

        private static bool OwnsItem(BasePlayer player, ItemDefinition def)
        {
            if (def.isRedirectOf != null)
                foreach (var s in def.isRedirectOf.skins)
                    if ((s.invItem as ItemSkin)?.Redirect == def) return Owns(player, s.id);
            if (ForEverybody(def)) return true;
            if (def.steamItem != null) return Owns(player, def.steamItem.id);
            return def.steamDlc != null && PlatformService.Instance.IsValid && PlatformService.Instance.PlayerOwnsDownloadableContent(player.userID, def.steamDlc.dlcAppID);
        }

        private static bool OwnsSkin(BasePlayer player, ItemDefinition def, ulong skin)
        {
            foreach (var s in def.skins) if ((ulong)s.id == skin) return Owns(player, s.id);
            if (def.skins2 != null) foreach (var s in def.skins2) if (s.WorkshopDownload == skin) return Owns(player, s.DefinitionId);
            return false;
        }

        private static int Full(ItemDefinition def) => Mathf.Max(1, def.stackable);

        private static Item Make(BasePlayer player, Stack s)
        {
            var def = Def(s.N);
            if (def == null) return null;
            if (!OwnsItem(player, def))
            {
                def = def.isRedirectOf;                 // the plain one instead
                if (def == null || !OwnsItem(player, def)) return null;
            }
            var item = ItemManager.Create(def, s.A <= 0 ? Full(def) : Mathf.Min(s.A, Full(def)), s.S != 0 && OwnsSkin(player, def.isRedirectOf ?? def, s.S) ? s.S : 0UL);
            if (item == null) return null;
            if (s.M > 0f) { item.maxCondition = s.M; if (item.hasCondition) item.condition = s.C; }
            var gun = item.GetHeldEntity() as BaseProjectile;
            if (gun?.primaryMagazine != null)
            {
                var ammo = s.Ammo == null ? null : Def(s.Ammo);
                if (ammo != null) gun.primaryMagazine.ammoType = ammo;
                bool big = s.In != null && s.In.Any(m => m.N == "weapon.mod.extendedmags");
                gun.primaryMagazine.contents = s.Load >= 0 ? s.Load : Mathf.CeilToInt(gun.primaryMagazine.definition.builtInSize * (big ? 1.25f : 1f));
            }
            if (s.In != null && item.contents != null)
                foreach (var part in s.In)
                {
                    var child = Make(player, part);
                    if (child != null && !child.MoveToContainer(item.contents, part.P) && !child.MoveToContainer(item.contents)) child.Remove();
                }
            item.MarkDirty();
            return item;
        }

        // returns how many stacks are in; anywhere = into the next free slot when its own is taken
        private static int Fill(BasePlayer player, ItemContainer box, List<Stack> items, int offset = 0, bool anywhere = false)
        {
            int put = 0;
            foreach (var s in items)
            {
                int slot = s.P + offset;
                if (slot >= box.capacity || box.GetSlot(slot) != null)
                {
                    if (!anywhere) continue;
                    for (slot = 0; slot < box.capacity && box.GetSlot(slot) != null;) slot++;
                    if (slot == box.capacity) break;
                }
                var item = Make(player, s);
                if (item == null) continue;
                if (item.MoveToContainer(box, slot, false)) { put++; continue; }
                if (!item.IsBackpack()) { item.Remove(); continue; }
                item.position = slot;           // the game refuses a filled backpack by its volume
                item.SetParent(box);
                put++;
            }
            return put;
        }

        private int FillPreset(BasePlayer player, ItemContainer locker, Preset preset)
        {
            int put = 0;
            for (int i = 0; i < preset.Rows.Count; i++) put += Fill(player, locker, RowItems(player.userID, preset.Rows[i]), i * LockerRow);
            return put;
        }

        // ---------- a box or locker is placed ----------

        private class Question { public float Until; public List<StorageContainer> Lockers = new List<StorageContainer>(); }
        private class Fresh { public StorageContainer Box; public float Until; }

        private readonly Dictionary<uint, Kind> _kinds = new Dictionary<uint, Kind>();      // prefab -> box of the pack
        private readonly HashSet<uint> _small = new HashSet<uint>();                        // small wooden box and the items that are skins of it
        private readonly Dictionary<ulong, Question> _ask = new Dictionary<ulong, Question>();
        private readonly Dictionary<ulong, List<Fresh>> _fresh = new Dictionary<ulong, List<Fresh>>();
        private readonly Dictionary<ulong, float> _hinted = new Dictionary<ulong, float>();

        private static float Now => Time.realtimeSinceStartup;

        private static uint PrefabOf(ItemDefinition def)
        {
            string path = def?.GetComponent<ItemModDeployable>()?.entityPrefab?.resourcePath;
            return string.IsNullOrEmpty(path) ? 0u : StringPool.Get(path);
        }

        private void OnEntityBuilt(Planner planner, GameObject go)
        {
            var player = planner?.GetOwnerPlayer();
            var box = go?.ToBaseEntity() as StorageContainer;
            if (player != null && box != null) Placed(player, box);
        }

        private void Placed(BasePlayer player, StorageContainer box)
        {
            Kind kind;
            bool locker = box is Locker, small = _small.Contains(box.prefabID);
            if (!_kinds.TryGetValue(box.prefabID, out kind) && !locker && !small) return;
            _placers?.Add(player.userID);
            if (!On(player.userID, "all") || !On(player.userID, small ? LowGrade : kind?.Key ?? "lockers") || !MayFill(player)) return;
            float until = Now + AnswerTime;
            timer.Once(CopyDelay, () =>
            {
                if (player == null || player.IsDestroyed || !Empty(box)) return;
                var all = WithTwins(player, box);
                if (kind != null) FillBoxes(player, all, kind);
                else if (locker) Ask(player, all, until);
                else NewSmall(player, all, until);
            });
        }

        private static bool Empty(StorageContainer box) => box != null && !box.IsDestroyed && box.inventory != null && box.inventory.itemList.Count == 0;

        private List<StorageContainer> WithTwins(BasePlayer player, StorageContainer box)
        {
            var list = new List<StorageContainer> { box };
            var twins = AdminChatCommands?.Call("TwinsOf", player, box) as List<BaseEntity>;
            if (twins != null) list.AddRange(twins.OfType<StorageContainer>().Where(t => t != box && Empty(t)));
            return list;
        }

        private void FillBoxes(BasePlayer player, List<StorageContainer> boxes, Kind kind)
        {
            var items = BoxItems(player.userID, kind);
            int stacks = 0;
            foreach (var box in boxes) if (Empty(box)) stacks = Mathf.Max(stacks, Fill(player, box.inventory, items));
            if (stacks > 0) Toast(player, kind.Name + " box filled, " + stacks + " stacks" + (boxes.Count > 1 ? ", " + boxes.Count + " boxes" : "") + "  ·  /autofill");
        }

        // ---------- the spray can makes another box out of one: filled like a placed one ----------

        private void OnEntityReskinned(BaseEntity entity, ulong skin, BasePlayer player)
        {
            Kind kind;
            var box = entity as StorageContainer;
            if (player == null || box == null || !_kinds.TryGetValue(box.prefabID, out kind) || !On(player.userID, "all") || !On(player.userID, kind.Key) || !MayFill(player)) return;
            NextTick(() =>
            {
                if (player == null || player.IsDestroyed || box == null || box.IsDestroyed || box.inventory == null) return;
                if (Untouched(player.userID, box))
                    foreach (var item in box.inventory.itemList.ToList()) { item.RemoveFromContainer(); item.Remove(); }
                if (Empty(box)) FillBoxes(player, WithTwins(player, box), kind);
            });
        }

        // exactly what one of the kinds puts in, so nothing of the player's own is lost when it is replaced
        private bool Untouched(ulong id, StorageContainer box)
        {
            var items = box.inventory.itemList;
            return items.Count > 0 && Kinds.Any(k =>
            {
                var want = BoxItems(id, k);
                return want.Count == items.Count && want.All(s =>
                {
                    var item = box.inventory.GetSlot(s.P);
                    var def = Def(s.N);
                    return item != null && def != null && (item.info == def || item.info == def.isRedirectOf) && item.amount == (s.A <= 0 ? Full(item.info) : Mathf.Min(s.A, Full(item.info))) &&
                        (item.contents?.itemList.Count ?? 0) == (s.In?.Count ?? 0);
                });
            });
        }

        // ---------- the same contents for the hammer of /easybox (Loadout) ----------

        // "ammo", or "ammo box" for who has saved an "ammo" of his own
        private static Kind KitBy(string name) { string key = Key(name); return Kinds.FirstOrDefault(k => key == k.Key || key == Key(k.Name) || key == Key(k.Name) + "box"); }

        private string[] BoxKits() => Kinds.Select(k => k.Key).ToArray();
        private bool HasBoxKit(string name) => KitBy(name) != null;

        // null = no such box
        private string FillBoxKit(BasePlayer player, ItemContainer box, string name)
        {
            var kind = KitBy(name);
            if (kind == null) return null;
            var items = BoxItems(player.userID, kind);
            int put = Fill(player, box, items, 0, true);
            if (put == 0) return "<color=#ff5555>" + (box.itemList.Count >= box.capacity ? "Box is full." : "Nothing could be put in.") + "</color>";
            return kind.Name + ": " + put + " stacks put in." + (put < items.Count ? " <color=#ff5555>" + (items.Count - put) + " did not fit.</color>" : "");
        }

        private void Tell(BasePlayer player, string text) { _told?.Add(text); SendReply(player, text); }

        private static void Toast(BasePlayer player, string text, string icon = "box") { if (player.IsConnected) UiKit.Toast(player, text, icon, UiKit.Build); }

        // ---------- lockers: the next words in the chat name the kit ----------

        // lockers placed while the question is open get the same answer
        private void Ask(BasePlayer player, List<StorageContainer> lockers, float until)
        {
            Question q;
            if (!_ask.TryGetValue(player.userID, out q) || Now > q.Until) _ask[player.userID] = q = new Question();
            q.Until = until;
            q.Lockers.AddRange(lockers);
            var names = PresetsOf(player.userID).Where(p => On(player.userID, "#" + Key(p.Name))).Select(p => p.Name).ToList();
            var kits = KitNames(player.userID).Where(k => names.All(n => Key(n) != Key(k)));
            Tell(player, "<color=#ffcc00>Which kit should this locker be filled with?</color> (5 seconds)\n<color=#7ec8ff>" + string.Join("</color>, <color=#7ec8ff>", names) + "</color>" +
                "\n<color=#aaaaaa>or one kit in all rows: " + string.Join(", ", kits) + ". Just write the name, /autofill changes them.</color>");
            Toast(player, "Write a kit name in the chat (5 s): " + string.Join(", ", names.Take(8)), "lock-open");
        }

        private object OnPlayerChat(BasePlayer player, string message, ConVar.Chat.ChatChannel channel)
        {
            Question q;
            if (player == null || string.IsNullOrEmpty(message) || message.TrimStart().StartsWith("/") || !_ask.TryGetValue(player.userID, out q)) return null;
            if (Now > q.Until || !MayFill(player)) { _ask.Remove(player.userID); return null; }
            var preset = Named(player.userID, message);
            if (preset == null) return null;                // ordinary chat, the question stays open
            _ask.Remove(player.userID);
            int filled = 0, stacks = 0;
            foreach (var locker in q.Lockers)
            {
                if (!Empty(locker)) continue;
                stacks = Mathf.Max(stacks, FillPreset(player, locker.inventory, preset));
                filled++;
            }
            Tell(player, filled == 0 ? "The locker is not empty any more, nothing was put in." : "<color=#7ed957>" + (filled == 1 ? "Locker" : filled + " lockers") + " filled with " + preset.Name + "</color> (" + stacks + " items).");
            return true;
        }

        // ---------- small box + hammer = low grade box ----------

        private void NewSmall(BasePlayer player, List<StorageContainer> boxes, float until)
        {
            List<Fresh> list;
            if (!_fresh.TryGetValue(player.userID, out list)) _fresh[player.userID] = list = new List<Fresh>();
            list.RemoveAll(f => Now > f.Until);
            foreach (var box in boxes) list.Add(new Fresh { Box = box, Until = until });
            float last;
            if (_hinted.TryGetValue(player.userID, out last) && Now - last < HintEvery) return;
            _hinted[player.userID] = Now;
            Tell(player, "<color=#ffcc00>Tip:</color> hit a small box with the hammer within 5 seconds after placing it, and it becomes a low grade box (MLRS rockets, low grade, cloth, leather). /autofill changes what is in it.");
        }

        // looks only: the hit still belongs to every other plugin and to the game
        private void OnHammerHit(BasePlayer player, HitInfo info)
        {
            List<Fresh> list;
            if (player == null || info == null || !_fresh.TryGetValue(player.userID, out list)) return;
            if (!string.IsNullOrEmpty(player.GetActiveItem()?.name)) return;       // the named hammers of other plugins do something else
            var box = info.HitEntity as StorageContainer;
            list.RemoveAll(f => Now > f.Until || f.Box == null);
            if (list.Count == 0) { _fresh.Remove(player.userID); return; }
            if (box == null || !list.Any(f => f.Box == box) || !Empty(box) || !MayFill(player)) return;
            var all = WithTwins(player, box);
            list.RemoveAll(f => all.Contains(f.Box));
            FillBoxes(player, all, Kinds.First(k => k.Key == LowGrade));
        }

        // ---------- plugin life ----------

        private void Init()
        {
            foreach (var kind in Kinds) kind.Default = Parse(kind.Text);
            _data = ReadData(DataFile);
        }

        private void OnServerInitialized()
        {
            _defs.Clear();
            foreach (var kind in Kinds)
            {
                uint id = PrefabOf(Def(kind.Item));
                if (id == 0) PrintWarning("No box " + kind.Item + " in this version of the game.");
                else if (kind.Key != LowGrade) _kinds[id] = kind;
            }
            foreach (var def in ItemManager.itemList)
                if (def.shortname == "box.wooden" || def.isRedirectOf != null && def.isRedirectOf.shortname == "box.wooden") _small.Add(PrefabOf(def));
            _small.Remove(0u);
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            _ask.Remove(player.userID);
            _fresh.Remove(player.userID);
            _views.Remove(player.userID);
        }

        // ---------- menu: what a player is looking at ----------

        private class View
        {
            public string Tab = "boxes", Kind, Preset, Cat = "Weapon", Find = "", Ask;       // Ask = the question that waits for a yes
            public int Row = -1, Slot = -1, Page;
            public bool Kits, Moving;                                                        // Kits = choosing a kit for the row

            public void Leave() { Slot = -1; Page = 0; Find = ""; Ask = null; Moving = false; Kits = false; }
        }

        private readonly Dictionary<ulong, View> _views = new Dictionary<ulong, View>();

        private View ViewOf(BasePlayer player)
        {
            View v;
            if (!_views.TryGetValue(player.userID, out v)) _views[player.userID] = v = new View();
            return v;
        }

        private static Kind KindBy(string key) => Kinds.FirstOrDefault(k => k.Key == key);

        // the list on the page: a box, or one row of a preset
        private List<Stack> Shown(ulong id, View v)
        {
            if (v.Kind != null) return BoxItems(id, KindBy(v.Kind));
            var preset = v.Preset == null ? null : PresetOf(id, v.Preset);
            return preset == null || v.Row < 0 ? null : RowItems(id, preset.Rows[v.Row]);
        }

        // the same list as the player's own, to change it
        private List<Stack> Own(ulong id, View v)
        {
            if (v.Kind != null)
            {
                var boxes = Write(id).Boxes;
                if (!boxes.ContainsKey(v.Kind)) boxes[v.Kind] = Clone(KindBy(v.Kind).Default);
                return boxes[v.Kind];
            }
            var row = OwnPreset(id, v.Preset)?.Rows[v.Row];
            return row == null ? null : row.Items = row.Items ?? Clone(RowItems(id, row));
        }

        private Preset OwnPreset(ulong id, string key)
        {
            var found = PresetOf(id, key);
            if (found == null) return null;
            var mine = Write(id).Presets;
            Preset own;
            return mine.TryGetValue(key, out own) ? own : mine[key] = found.Clone();
        }

        private static int SlotsOf(View v) => v.Kind != null ? KindBy(v.Kind).Slots : LockerRow;

        // what the game lets into a slot: armor rows take armor, the backpack slot backpacks, the hotbar everything else
        private static bool Fits(View v, ItemDefinition def, int slot)
        {
            if (def == null || slot < 0 || slot >= SlotsOf(v)) return false;
            if (v.Kind != null) return true;
            bool backpack = def.GetComponent<ItemModBackpack>() != null;
            return slot == BackpackSlot ? backpack : !backpack && (slot >= LockerWear || def.category == ItemCategory.Attire);
        }

        private static int FreeSlot(View v, List<Stack> list, ItemDefinition def)
        {
            for (int i = 0; i < SlotsOf(v); i++) if (Fits(v, def, i) && list.All(s => s.P != i)) return i;
            return -1;
        }

        // ---------- menu: what the buttons do ----------

        [ChatCommand("autofill")]
        private void CmdAutoFill(BasePlayer player, string command, string[] args)
        {
            string word = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (word == "on" || word == "off")
            {
                Switch(player.userID, "all", word == "on");
                SaveData();
                Tell(player, "Autofill is " + word + " for you.");
                return;
            }
            _views.Remove(player.userID);
            Draw(player);
        }

        [ConsoleCommand("autofill.ui")]
        private void CmdUi(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null) return;
            if (arg.GetString(0) == "hammer")
            {
                var kind = KindBy(arg.GetString(1));
                if (kind == null) return;
                UiKit.Close(player);         // the hammer is for the world behind the menu
                Loadout?.Call("CmdEasyBox", player, "easybox", new[] { "get", kind.Name + " box" });
                return;
            }
            string said = Act(player, arg.GetString(0), string.Join(" ", Enumerable.Range(1, 8).Select(i => arg.GetString(i)).Where(w => !string.IsNullOrEmpty(w))));
            Draw(player);
            if (said != null) Toast(player, said, "info");
        }

        private void Switch(ulong id, string key, bool on) { if (on) Write(id).Off.Remove(key); else Write(id).Off.Add(key); }

        // one button; the answer is what the player should read, or null
        private string Act(BasePlayer player, string verb, string rest)
        {
            ulong id = player.userID;
            var v = ViewOf(player);
            // whatever is open can be gone: deleted, or renamed in another window
            if (v.Kind != null && KindBy(v.Kind) == null) v.Kind = null;
            if (v.Preset != null && PresetOf(id, v.Preset) == null) { v.Preset = null; v.Row = -1; }
            int n;
            if (!int.TryParse(rest, out n)) n = -1;
            if (verb != "yes") v.Ask = null;
            var list = Shown(id, v);
            string said = null;
            switch (verb)
            {
                case "open": _views[id] = new View(); return null;
                case "tab": _views[id] = new View { Tab = rest == "lockers" ? "lockers" : "boxes" }; return null;
                case "back":
                    v.Leave();
                    if (v.Row >= 0) v.Row = -1; else v.Kind = v.Preset = null;
                    return null;
                case "kind": v.Leave(); v.Preset = null; v.Row = -1; v.Kind = KindBy(rest)?.Key; return null;
                case "preset": v.Leave(); v.Kind = null; v.Row = -1; v.Preset = PresetOf(id, rest) == null ? null : rest; return null;
                case "row": case "kits":
                    if (v.Preset == null || n < 0 || n >= LockerRows) return null;
                    v.Leave(); v.Row = n; v.Kits = verb == "kits";
                    return null;
                case "slot":
                    if (list == null || n < 0 || n >= SlotsOf(v)) return null;
                    if (v.Moving && v.Slot != n) { v.Moving = false; said = Move(id, v, n); break; }
                    v.Moving = false;
                    v.Slot = n;
                    return null;
                case "move": v.Moving = !v.Moving && list != null && list.Any(s => s.P == v.Slot); return null;
                case "cat": v.Cat = Cats.Any(c => c[0] == rest) ? rest : v.Cat; v.Find = ""; v.Page = 0; return null;
                case "find":                       // the field also sends when it is left, unchanged
                    if (rest.Length > 30) rest = rest.Substring(0, 30);
                    if (rest != v.Find) v.Page = 0;
                    v.Find = rest;
                    return null;
                case "page": v.Page = Mathf.Clamp(n, 0, 99); return null;
                case "ask": v.Ask = rest; return null;
                case "no": return null;
                case "toggle":
                    if (rest != "all" && rest != "lockers" && KindBy(rest) == null && (!rest.StartsWith("#") || PresetOf(id, rest.Substring(1)) == null)) return null;
                    Switch(id, rest, !On(id, rest));
                    break;
                case "amount": case "less": case "more": case "full":
                {
                    var s = list?.FirstOrDefault(x => x.P == v.Slot);
                    var def = s == null ? null : Def(s.N);
                    if (def == null || verb == "amount" && n < 1) return null;
                    int full = Full(def), now = s.A <= 0 ? full : s.A, step = Mathf.Max(1, full / 10);
                    int next = Mathf.Clamp(verb == "full" ? full : verb == "amount" ? n : now + (verb == "more" ? step : -step), 1, full);
                    if (next == now) return null;
                    Own(id, v).First(x => x.P == v.Slot).A = next;
                    break;
                }
                case "remove":
                    if (list == null || list.All(s => s.P != v.Slot)) return null;
                    Own(id, v).RemoveAll(s => s.P == v.Slot);
                    break;
                case "again":
                {
                    var s = list?.FirstOrDefault(x => x.P == v.Slot);
                    int free = s == null ? -1 : FreeSlot(v, list, Def(s.N));
                    if (free < 0) return s == null ? null : "No free slot for it.";
                    var copy = s.Clone();
                    copy.P = free;
                    Own(id, v).Add(copy);
                    break;
                }
                case "put":
                {
                    var def = Def(rest);
                    if (list == null || def == null || !Offer.Contains(def)) return null;
                    bool chosen = v.Slot >= 0 && list.All(s => s.P != v.Slot);
                    if (chosen && !Fits(v, def, v.Slot)) chosen = false;
                    int slot = chosen ? v.Slot : FreeSlot(v, list, def);
                    if (slot < 0) return "No free slot for " + def.displayName.english + ". Remove something first.";
                    Own(id, v).Add(new Stack { N = def.shortname, P = slot });
                    v.Slot = slot;
                    break;
                }
                case "clear":
                    if (list == null) return null;
                    v.Ask = "clear";
                    return null;
                case "take":
                    if (list == null) return null;
                    said = Take(player, v);
                    break;
                case "pick":
                {
                    var names = KitNames(id);
                    if (v.Preset == null || v.Row < 0 || n < 0 || n >= names.Count) return null;
                    OwnPreset(id, v.Preset).Rows[v.Row] = new Row { Kit = names[n] };
                    v.Leave();
                    v.Row = -1;
                    break;
                }
                case "new": case "newlook": case "copy":
                {
                    if (Read(id).Presets.Count >= MaxPresets) return "You have " + MaxPresets + " presets already.";
                    var from = verb == "copy" ? PresetOf(id, v.Preset ?? "") : null;
                    if (verb == "copy" && from == null) return null;
                    var locker = verb == "newlook" ? Looked<Locker>(player) : null;
                    if (verb == "newlook" && locker == null) return "Look at a locker you may build at, then press it again.";
                    var made = from?.Clone() ?? Rows("", "ak", "ak", "ak");
                    if (locker != null) made.Rows = Enumerable.Range(0, LockerRows).Select(r => new Row { Items = Capture(locker.inventory, r * LockerRow, LockerRow) }).ToList();
                    string stem = from != null ? from.Name + "-" : "Kit";
                    int number = from != null ? 2 : 1;
                    while (Taken(id, stem + number)) number++;
                    made.Name = stem + number;
                    Write(id).Presets[Key(made.Name)] = made;
                    v.Leave(); v.Kind = null; v.Row = -1; v.Tab = "lockers"; v.Preset = Key(made.Name);
                    said = "\"" + made.Name + "\" made. Give it a name at the top.";
                    break;
                }
                case "rename":
                {
                    if (v.Preset == null) return null;
                    string name = Regex.Replace(rest, @"[^\w.+\-]", ""), key = Key(name);
                    if (key == "" || name.Length > 16) return "A name has 1 to 16 letters, digits, dots or dashes.";
                    if (key != v.Preset && Taken(id, key)) return "There is a preset \"" + name + "\" already.";
                    var preset = OwnPreset(id, v.Preset);
                    if (preset.Name == name) return null;
                    var mine = Write(id);
                    bool off = !On(id, "#" + v.Preset);
                    if (key != v.Preset)
                    {
                        Forget(id, v.Preset);
                        mine.Gone.Remove(key);
                        if (off) mine.Off.Add("#" + key);
                    }
                    preset.Name = name;
                    mine.Presets[key] = preset;
                    v.Preset = key;
                    said = "Now \"" + name + "\": write that in the chat.";
                    break;
                }
                case "restore":
                    Write(id).Gone.Clear();
                    said = "All standard presets are back.";
                    break;
                case "yes":
                {
                    string what = v.Ask;
                    v.Ask = null;
                    if (what == "delete" && v.Preset != null) { Forget(id, v.Preset); v.Preset = null; v.Row = -1; v.Leave(); said = "Preset deleted."; }
                    else if (what == "clear" && list != null) { Own(id, v).Clear(); v.Slot = -1; }
                    else if (what == "reset" && v.Kind != null) { Write(id).Boxes.Remove(v.Kind); v.Slot = -1; said = "Standard contents again."; }
                    else if (what == "reset" && v.Preset != null && v.Row >= 0) { said = ResetRow(id, v); v.Slot = -1; }
                    else if (what == "reset" && v.Preset != null && PresetDefaults.Any(d => Key(d.Name) == v.Preset)) { Write(id).Presets.Remove(v.Preset); said = "Standard preset again."; }
                    else return null;
                    break;
                }
                default: return null;
            }
            SaveData();
            return said;
        }

        private bool Taken(ulong id, string name) => PresetOf(id, Key(name)) != null;

        private void Forget(ulong id, string key)
        {
            var mine = Write(id);
            mine.Presets.Remove(key);
            mine.Off.Remove("#" + key);
            if (PresetDefaults.Any(d => Key(d.Name) == key)) mine.Gone.Add(key);
        }

        private string ResetRow(ulong id, View v)
        {
            var standard = PresetDefaults.FirstOrDefault(d => Key(d.Name) == v.Preset);
            var row = OwnPreset(id, v.Preset).Rows[v.Row];
            if (row.Kit == null && standard == null) return "This row never had a kit, choose one.";
            row.Items = null;
            if (row.Kit == null) row.Kit = standard.Rows[v.Row].Kit;
            return "Kit \"" + row.Kit + "\" again.";
        }

        // onto another item: they change places
        private string Move(ulong id, View v, int to)
        {
            var list = Own(id, v);
            var a = list.FirstOrDefault(s => s.P == v.Slot);
            var b = list.FirstOrDefault(s => s.P == to);
            if (a == null) return null;
            if (!Fits(v, Def(a.N), to) || b != null && !Fits(v, Def(b.N), a.P)) return "It does not fit there.";
            if (b != null) b.P = a.P;
            a.P = to;
            v.Slot = to;
            return null;
        }

        // the container in front of the player; only where he may fill, so nobody reads the boxes of an enemy in a raid
        private T Looked<T>(BasePlayer player) where T : StorageContainer
        {
            RaycastHit hit;
            if (!MayFill(player) || !Physics.Raycast(player.eyes.HeadRay(), out hit, 6f, LayerMask.GetMask("Deployed", "Construction", "Default"), QueryTriggerInteraction.Ignore)) return null;
            var box = hit.GetEntity() as T;
            return box == null || box.inventory == null ? null : box;
        }

        private string Take(BasePlayer player, View v)
        {
            StorageContainer box = v.Kind != null ? (StorageContainer)Looked<BoxStorage>(player) : Looked<Locker>(player);
            if (box == null) return v.Kind != null ? "Look at a box you may build at, then press it again." : "Look at a locker you may build at, then press it again.";
            var items = v.Kind != null ? Capture(box.inventory, 0, SlotsOf(v)) : Capture(box.inventory, v.Row * LockerRow, LockerRow);
            if (items.Count == 0) return v.Kind != null ? "This box is empty." : "Row " + (v.Row + 1) + " of this locker is empty.";
            var own = Own(player.userID, v);
            own.Clear();
            own.AddRange(items);
            v.Slot = -1;
            return items.Count + " stacks taken over.";
        }

        private static List<Stack> Capture(ItemContainer box, int from, int count) =>
            box.itemList.Where(i => i.position >= from && i.position < from + count && string.IsNullOrEmpty(i.name)).OrderBy(i => i.position).Select(i => Capture(i, from)).ToList();

        // skins come along, Make() checks who owns them
        private static Stack Capture(Item item, int from)
        {
            var s = new Stack { N = item.info.shortname, A = item.amount, P = item.position - from, S = item.skin };
            if (item.hasCondition && (item.condition < item.maxCondition || item.maxCondition < item.info.condition.max)) { s.C = item.condition; s.M = item.maxCondition; }
            var gun = item.GetHeldEntity() as BaseProjectile;
            if (gun?.primaryMagazine?.ammoType != null) { s.Ammo = gun.primaryMagazine.ammoType.shortname; s.Load = gun.primaryMagazine.contents; }
            if (item.contents != null && item.contents.itemList.Count > 0) s.In = item.contents.itemList.Select(i => Capture(i, 0)).ToList();
            return s;
        }

        // ---------- menu: the items to add ----------

        private static readonly string[][] Cats =
        {
            new[] { "Weapon", "Guns" }, new[] { "Ammunition", "Ammo" }, new[] { "Attire", "Armor" }, new[] { "Tool", "Tools" }, new[] { "Medical", "Meds" },
            new[] { "Food", "Food" }, new[] { "Component", "Comps" }, new[] { "Resources", "Res" }, new[] { "Other", "Other" },
        };

        private static readonly string[] NoPicture = { "vehicle.chassis", "vehicle.module", "batteringram.head.repair" };     // parts the game never hands out
        private static HashSet<ItemDefinition> _offer;
        // everything that needs no purchase; water and the like have no real stack
        private static HashSet<ItemDefinition> Offer => _offer ?? (_offer = new HashSet<ItemDefinition>(ItemManager.itemList.Where(d => !d.hidden && ForEverybody(d) && d.stackable < 100000 && !d.displayName.english.StartsWith("#") && !NoPicture.Contains(d.shortname))));

        private static List<ItemDefinition> Offered(View v)
        {
            Func<ItemDefinition, bool> want;
            if (v.Find != "") want = d => d.displayName.english.IndexOf(v.Find, StringComparison.OrdinalIgnoreCase) >= 0 || d.shortname.IndexOf(v.Find, StringComparison.OrdinalIgnoreCase) >= 0;
            else if (v.Cat == "Other") want = d => Cats.All(c => c[0] != d.category.ToString());
            else want = d => d.category.ToString() == v.Cat;
            return Offer.Where(want).OrderBy(d => d.shortname.StartsWith("weapon.mod") ? 1 : 0).ThenBy(d => d.displayName.english).ToList();
        }

        // ---------- menu: pages ----------

        private const float GridX = 28f, SlotSize = 50f, SlotGap = 6f, SideX = 388f, SideW = 584f;
        private const int PerPage = 21;

        private void Draw(BasePlayer player)
        {
            ulong id = player.userID;
            var v = ViewOf(player);
            var preset = v.Preset == null ? null : PresetOf(id, v.Preset);
            if (v.Kind != null) UiKit.Show(player, "autofill-" + v.Kind, "autofill", ui => DrawItems(ui, id, v, null));
            else if (preset == null && v.Tab == "lockers") UiKit.Show(player, "autofill-lockers", "autofill", ui => DrawPresets(ui, id));
            else if (preset == null) UiKit.Show(player, "autofill-boxes", "autofill", ui => DrawBoxes(ui, id));
            else if (v.Row < 0) UiKit.Show(player, "autofill-preset", "autofill", ui => DrawPreset(ui, id, v, preset));
            else if (v.Kits) UiKit.Show(player, "autofill-kits", "autofill", ui => DrawKits(ui, id, v, preset));
            else UiKit.Show(player, "autofill-row" + v.Row, "autofill", ui => DrawItems(ui, id, v, preset));
        }

        private void DrawTop(UiKit.Ui ui, ulong id, string tab, string text)
        {
            bool on = On(id, "all");
            ui.Header("Autofill", on ? text : "Switched off: nothing you place is filled.");
            ui.Segments(ui.Root, 620, 20, 220, 32, new[] { new[] { "boxes", "Boxes" }, new[] { "lockers", "Lockers" } }, tab, "autofill.ui tab");
            ui.Text(ui.Root, 856, 20, 62, 32, on ? "On" : "Off", 13, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
            ui.Toggle(ui.Root, 928, 23, on, "autofill.ui toggle all");
        }

        // the first different things, as small pictures
        private static void Minis(UiKit.Ui ui, string parent, IEnumerable<Stack> items, float x, float y, float size, int count)
        {
            int i = 0;
            foreach (var s in items.GroupBy(s => s.N).Select(g => g.First()).Take(count)) ui.Item(parent, s.N, x + i++ * (size + 5), y, size, s.S);
        }

        private void DrawBoxes(UiKit.Ui ui, ulong id)
        {
            const float w = 225, h = 106, gap = 14;
            DrawTop(ui, id, "boxes", "The boxes of the Storage Box Pack are full as soon as you place them. Click one to change it.");
            string list = ui.Scroll(28, 80, 960, 442, (Kinds.Length + 3) / 4 * (h + gap) - gap);
            for (int i = 0; i < Kinds.Length; i++)
            {
                var kind = Kinds[i];
                var items = BoxItems(id, kind);
                bool on = On(id, kind.Key) && On(id, "all"), own = Read(id).Boxes.ContainsKey(kind.Key);
                string card = ui.CardTap(list, i % 4 * (w + gap), i / 4 * (h + gap), w, h, "autofill.ui kind " + kind.Key);
                ui.Item(card, kind.Item, 12, 10, 46);
                ui.Text(card, 68, 12, 100, 20, kind.Name, 15, on ? ui.T.Text : ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(card, 68, 32, 150, 18, kind.Key == LowGrade ? "Small box + hammer" : items.Count + " stacks", 11, ui.T.Muted);
                Minis(ui, card, items, 12, 68, 28, own ? 4 : 6);
                if (own) ui.Badge(card, w - 58, 72, "Yours", UiKit.Build);
                ui.Toggle(card, w - 56, 12, On(id, kind.Key), "autofill.ui toggle " + kind.Key);
            }
        }

        private void DrawPresets(UiKit.Ui ui, ulong id)
        {
            const float w = 305, h = 142, gap = 14;
            var presets = PresetsOf(id);
            DrawTop(ui, id, "lockers", "Place a locker, then write one of these names in the chat within 5 seconds.");
            ui.Primary(ui.Root, 28, 76, 130, 34, "New preset", "autofill.ui new", UiKit.Build, "plus");
            ui.Secondary(ui.Root, 168, 76, 250, 34, "New from the locker I look at", "autofill.ui newlook", "scan-eye");
            if (Read(id).Gone.Count > 0) ui.Secondary(ui.Root, 428, 76, 200, 34, "Bring back standard", "autofill.ui restore", "rotate-ccw");
            ui.Text(ui.Root, 720, 76, 198, 34, "Ask when I place a locker", 13, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
            ui.Toggle(ui.Root, 928, 80, On(id, "lockers"), "autofill.ui toggle lockers");
            string list = ui.Scroll(28, 124, 960, 398, (presets.Count + 2) / 3 * (h + gap) - gap);
            for (int i = 0; i < presets.Count; i++)
            {
                var p = presets[i];
                string key = Key(p.Name);
                string card = ui.CardTap(list, i % 3 * (w + gap), i / 3 * (h + gap), w, h, "autofill.ui preset " + key);
                bool on = On(id, "#" + key);
                ui.Text(card, 14, 10, 200, 24, p.Name, 17, on ? ui.T.Text : ui.T.Muted, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Toggle(card, w - 58, 10, on, "autofill.ui toggle #" + key);
                for (int r = 0; r < LockerRows; r++)
                {
                    float y = 44 + r * 31;
                    ui.Text(card, 14, y, 74, 26, RowName(p.Rows[r]), 12, ui.T.Muted);
                    Minis(ui, card, RowItems(id, p.Rows[r]).Where(s => s.P >= LockerWear).OrderBy(s => s.P), 92, y, 26, 6);
                }
            }
        }

        private static string RowName(Row row) { string name = row.Items != null ? "Own items" : row.Kit ?? "Empty"; return name.Length > 11 ? name.Substring(0, 10) + "…" : name; }

        // top right of a page: a yes/no question instead of the buttons
        private static bool DrawAsk(UiKit.Ui ui, View v)
        {
            if (v.Ask == null) return false;
            string text = v.Ask == "delete" ? "Delete this preset?" : v.Ask == "clear" ? "Take everything out?" : "Back to the standard contents?";
            ui.Text(ui.Root, 560, 20, 236, 32, text, 13, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
            ui.Danger(ui.Root, 808, 20, 80, 32, "Yes", "autofill.ui yes");
            ui.Secondary(ui.Root, 896, 20, 76, 32, "No", "autofill.ui no");
            return true;
        }

        private void DrawPreset(UiKit.Ui ui, ulong id, View v, Preset preset)
        {
            bool standard = PresetDefaults.Any(d => Key(d.Name) == v.Preset), changed = Read(id).Presets.ContainsKey(v.Preset);
            ui.Header(preset.Name, "Write \"" + preset.Name + "\" in the chat after placing a locker.", "autofill.ui back");
            if (!DrawAsk(ui, v))
            {
                ui.Text(ui.Root, 470, 20, 60, 32, "Name", 13, ui.T.Muted, TextAnchor.MiddleRight);
                ui.Field(ui.Root, 540, 20, 170, 32, preset.Name, "autofill.ui rename", 16);
                ui.Secondary(ui.Root, 720, 20, 76, 32, "Copy", "autofill.ui copy");
                ui.Secondary(ui.Root, 804, 20, 76, 32, "Reset", standard && changed ? "autofill.ui ask reset" : null);
                ui.Danger(ui.Root, 888, 20, 84, 32, "Delete", "autofill.ui ask delete");
            }
            for (int r = 0; r < LockerRows; r++)
            {
                var row = preset.Rows[r];
                string card = ui.Card(ui.Root, 28, 80 + r * 148, 944, 136);
                bool own = false;
                bool known = row.Items != null || row.Kit != null && KitOf(id, row.Kit, out own) != null;
                ui.Text(card, 16, 10, 70, 28, "Row " + (r + 1), 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(card, 84, 10, 500, 28, row.Items != null ? "Own items" : row.Kit == null ? "Empty" : row.Kit + (!known ? "  ·  this kit is gone, choose another" : own ? "  ·  your /easylocker kit" : "  ·  standard kit"), 13, known ? ui.T.Muted : UiKit.Ink(UiKit.Warn));
                ui.Secondary(card, 700, 10, 112, 30, "Choose kit", "autofill.ui kits " + r);
                ui.Secondary(card, 820, 10, 108, 30, "Edit items", "autofill.ui row " + r);
                ui.Text(card, 16, 44, 200, 16, "Armor", 11, ui.T.Faint);
                ui.Text(card, 16 + 8 * 56 + 24, 44, 200, 16, "Hotbar", 11, ui.T.Faint);
                var items = RowItems(id, row);
                for (int i = 0; i < LockerRow; i++) DrawSlot(ui, card, 16 + i * 56 + (i >= LockerWear ? 24 : 0), 66, items.FirstOrDefault(s => s.P == i), null, false);
            }
        }

        private void DrawKits(UiKit.Ui ui, ulong id, View v, Preset preset)
        {
            const float w = 465, h = 92, gap = 14;
            var names = KitNames(id);
            ui.Header("Kit for row " + (v.Row + 1) + " of " + preset.Name, "Save your own with /easylocker save <name>: hotbar and armor you have on.", "autofill.ui back");
            string list = ui.Scroll(28, 80, 960, 442, (names.Count + 1) / 2 * (h + gap) - gap);
            for (int i = 0; i < names.Count; i++)
            {
                bool own;
                var kit = KitOf(id, names[i], out own) ?? new List<Stack>();
                string card = ui.CardTap(list, i % 2 * (w + gap), i / 2 * (h + gap), w, h, "autofill.ui pick " + i);
                bool on = preset.Rows[v.Row].Items == null && Key(preset.Rows[v.Row].Kit) == Key(names[i]);
                ui.Text(card, 14, 8, 300, 24, names[i], 15, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(card, w - 164, 8, 150, 24, on ? "Selected" : own ? "Your kit" : "Standard kit", 11, on ? UiKit.Ink(UiKit.Build) : ui.T.Muted, TextAnchor.MiddleRight);
                Minis(ui, card, kit.OrderBy(s => s.P >= LockerWear ? s.P - LockerWear : s.P + LockerRow), 14, 44, 32, 12);
                if (on) ui.Outline(card, 0, 0, w, h, UiKit.Build, 16, 2);
            }
        }

        private static void DrawSlot(UiKit.Ui ui, string parent, float x, float y, Stack s, string command, bool on)
        {
            string slot = command == null ? ui.Panel(parent, x, y, SlotSize, SlotSize, s == null ? ui.T.Quiet : ui.T.Fill, 10)
                : ui.Tap(parent, x, y, SlotSize, SlotSize, command, s == null ? ui.T.Quiet : ui.T.Fill, ui.T.FillHover, ui.T.FillPressed, 10);
            if (s != null)
            {
                ui.Item(slot, s.N, 6, 4, 38, s.S);
                var def = Def(s.N);
                int amount = s.A > 0 || def == null ? s.A : Full(def);
                if (amount > 1) ui.Text(slot, 2, 34, SlotSize - 6, 14, Short(amount), 10, UiKit.White, TextAnchor.MiddleRight, UiKit.Strong);
            }
            if (on) ui.Outline(slot, 0, 0, SlotSize, SlotSize, UiKit.Build, 10, 2);
        }

        private static string Short(int n) => n < 10000 ? "x" + n : "x" + n / 1000 + "k";

        // the items of a box or of one locker row: slots on the left, the chosen one and everything to add on the right
        private void DrawItems(UiKit.Ui ui, ulong id, View v, Preset preset)
        {
            var kind = v.Kind == null ? null : KindBy(v.Kind);
            var items = Shown(id, v);
            bool changed = kind != null ? Read(id).Boxes.ContainsKey(kind.Key) : preset.Rows[v.Row].Items != null;
            ui.Header(kind != null ? kind.Name + " box" : preset.Name + ", row " + (v.Row + 1),
                kind == null ? changed ? "Own items of this row" : "Items of the kit \"" + preset.Rows[v.Row].Kit + "\"; a change makes them your own" : kind.Key == LowGrade ? "Place a small box, hit it with the hammer within 5 seconds" : changed ? "Your own contents" : "Standard contents", "autofill.ui back");
            if (!DrawAsk(ui, v) && kind != null)
            {
                ui.Text(ui.Root, 720, 20, 198, 32, "Fill this box when placed", 13, ui.T.Text, TextAnchor.MiddleRight, UiKit.Strong);
                ui.Toggle(ui.Root, 928, 23, On(id, kind.Key), "autofill.ui toggle " + kind.Key);
            }

            const float step = SlotSize + SlotGap;
            if (kind == null)
            {
                ui.Text(ui.Root, GridX, 76, 300, 18, "Armor and clothing, the last one is the backpack", 11, ui.T.Muted);
                ui.Text(ui.Root, GridX, 222, 300, 18, "Hotbar", 11, ui.T.Muted);
            }
            for (int i = 0; i < SlotsOf(v); i++)
            {
                float x = GridX + (kind != null ? i % 6 : i < LockerWear ? i % 4 : i - LockerWear) * step;
                float y = kind != null ? 76 + i / 6 * step : i < LockerWear ? 98 + i / 4 * step : 244;
                DrawSlot(ui, ui.Root, x, y, items.FirstOrDefault(s => s.P == i), "autofill.ui slot " + i, i == v.Slot);
            }

            DrawChosen(ui, ui.Card(ui.Root, SideX, 76, SideW, 122), v, items);

            ui.Segments(ui.Root, SideX, 210, SideW, 30, Cats, v.Find == "" ? v.Cat : "", "autofill.ui cat", 12);
            var offer = Offered(v);
            int pages = Mathf.Max(1, (offer.Count + PerPage - 1) / PerPage), page = Mathf.Min(v.Page, pages - 1);
            ui.Icon(ui.Root, "search", SideX + 4, 257, 16, ui.T.Muted);
            ui.Field(ui.Root, SideX + 28, 249, 240, 32, v.Find, "autofill.ui find", 30);
            ui.Text(ui.Root, SideX + 276, 249, 190, 32, v.Find != "" ? offer.Count + " found" : "Search, then Enter", 12, ui.T.Muted);
            ui.Text(ui.Root, SideX + SideW - 150, 249, 70, 32, page + 1 + " / " + pages, 12, ui.T.Muted, TextAnchor.MiddleRight);
            ui.Secondary(ui.Root, SideX + SideW - 72, 249, 32, 32, null, page > 0 ? "autofill.ui page " + (page - 1) : null, "chevron-left");
            ui.Secondary(ui.Root, SideX + SideW - 32, 249, 32, 32, null, page < pages - 1 ? "autofill.ui page " + (page + 1) : null, "chevron-right");
            for (int i = 0; i < PerPage && page * PerPage + i < offer.Count; i++)
            {
                var def = offer[page * PerPage + i];
                string cell = ui.Tap(ui.Root, SideX + i % 7 * 84, 292 + i / 7 * 63, 80, 59, "autofill.ui put " + def.shortname, ui.T.Quiet, ui.T.FillHover, ui.T.FillPressed, 10);
                ui.Item(cell, def.shortname, 24, 2, 32);
                string name = def.displayName.english;
                ui.Text(cell, 2, 34, 76, 24, name.Length > 21 ? name.Substring(0, 20) + "…" : name, 9, ui.T.Muted, TextAnchor.MiddleCenter);
            }

            float wide = kind != null ? 196 : 268;
            ui.Primary(ui.Root, SideX, 488, wide, 34, kind != null ? "Take over the box I look at" : "Take over row " + (v.Row + 1) + " of the locker I look at", "autofill.ui take", UiKit.Build, null, kind != null ? 12 : 13);
            if (kind != null) ui.Secondary(ui.Root, SideX + 206, 488, 108, 34, "Get hammer", "autofill.ui hammer " + kind.Key, null, 12);
            ui.Secondary(ui.Root, SideX + (kind != null ? 324 : 278), 488, kind != null ? 104 : 140, 34, "Take all out", items.Count > 0 ? "autofill.ui clear" : null, null, 12);
            ui.Secondary(ui.Root, SideX + (kind != null ? 438 : 428), 488, kind != null ? 146 : 156, 34, kind != null ? "Standard contents" : "Back to the kit", changed ? "autofill.ui ask reset" : null, null, 12);
        }

        private void DrawChosen(UiKit.Ui ui, string card, View v, List<Stack> items)
        {
            var s = items.FirstOrDefault(x => x.P == v.Slot);
            var def = s == null ? null : Def(s.N);
            if (def == null)
            {
                ui.Text(card, 20, 28, 540, 28, v.Slot < 0 ? "Click a slot to change it" : "Slot " + (v.Slot + 1) + " is empty", 16, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Text(card, 20, 58, 540, 22, v.Slot < 0 ? "An item you click below goes into the next free slot." : "Click an item below to put a full stack here.", 13, ui.T.Muted);
                return;
            }
            ui.Item(ui.Panel(card, 16, 16, 90, 90, ui.T.Fill, 14), s.N, 11, 11, 68, s.S);
            int full = Full(def), amount = s.A <= 0 ? full : s.A;
            string parts = s.In == null || s.In.Count == 0 ? "" : string.Join(", ", s.In.Select(i => Def(i.N)?.displayName.english ?? i.N));
            string name = def.displayName.english;
            ui.Text(card, 122, 14, 330, 24, name.Length > 34 ? name.Substring(0, 33) + "…" : name, 16, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            string note = v.Moving ? "Now click the slot it should go to" : parts != "" ? "With " + parts : "Slot " + (v.Slot + 1) + (full > 1 ? ", a full stack is " + full : "");
            ui.Text(card, 122, 38, 330, 20, note.Length > 62 ? note.Substring(0, 61) + "…" : note, 12, v.Moving ? UiKit.Ink(UiKit.Warn) : ui.T.Muted);
            if (full > 1)
            {
                ui.Secondary(card, 122, 72, 32, 32, null, amount > 1 ? "autofill.ui less" : null, "minus");
                ui.Field(card, 160, 72, 76, 32, amount.ToString(), "autofill.ui amount", 6);
                ui.Secondary(card, 242, 72, 32, 32, null, amount < full ? "autofill.ui more" : null, "plus");
                ui.Secondary(card, 282, 72, 90, 32, "Full stack", amount < full ? "autofill.ui full" : null);
            }
            else ui.Text(card, 122, 72, 200, 32, "One per slot", 12, ui.T.Faint);
            ui.Secondary(card, 462, 12, 106, 30, v.Moving ? "Cancel" : "Move", "autofill.ui move", "move");
            ui.Secondary(card, 462, 46, 106, 30, "Double", "autofill.ui again", "plus");
            ui.Danger(card, 462, 80, 106, 30, "Remove", "autofill.ui remove", "trash-2");
        }

        private void OnUiPreview(BasePlayer bot, Action<string> snap)
        {
            Action<string, View> show = (name, v) => { _views[bot.userID] = v; Draw(bot); snap("autofill-" + name); };
            var mine = Write(bot.userID);
            mine.Boxes["ammo"] = Clone(KindBy("ammo").Default);
            mine.Off.Add("charcoal");
            show("boxes", new View());
            show("lockers", new View { Tab = "lockers" });
            show("box", new View { Kind = "comps", Slot = 4, Cat = "Component" });
            show("box-gun", new View { Kind = "guns", Slot = 0, Moving = true });
            show("box-ask", new View { Kind = "ammo", Slot = -1, Cat = "Ammunition", Ask = "reset" });
            show("box-lowgrade", new View { Kind = LowGrade, Slot = 1, Find = "fuel" });
            show("preset", new View { Tab = "lockers", Preset = "ak4" });
            show("preset-ask", new View { Tab = "lockers", Preset = "ak2", Ask = "delete" });
            show("preset-row", new View { Tab = "lockers", Preset = "ak2", Row = 2, Slot = 6, Cat = "Attire" });
            show("preset-kits", new View { Tab = "lockers", Preset = "ak2", Row = 1, Kits = true });
            UiKit.Close(bot);
            _data.Remove(bot.userID);
            _views.Remove(bot.userID);
        }

        // ---------- checks ----------

        private List<string> _told;                 // only during the test: what a player was told
        private List<ulong> _placers;               // only during the test: who placed a box or locker by hand

        // RCON: places every box, a locker and small boxes with a throwaway bot high in the air, answers in the chat, uses the
        // buttons of the menu, and at last loads a base (base.contenttest) to see that nothing there counts as placed
        [ConsoleCommand("autofill.test")]
        private void CmdTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            if (_told != null) { Puts("autofill.test: already running"); return; }
            const ulong id = 9313, loader = 9200;       // the second one is the bot of base.contenttest
            _told = new List<string>();
            _placers = new List<ulong>();
            var problems = new List<string>();
            var spawned = new List<BaseEntity>();
            Action<bool, string> check = (ok, text) => { if (!ok) problems.Add(text); };
            var at = new Vector3(0f, 860f, -200f);
            BasePlayer bot = null;
            int spots = 0;
            Func<string, Vector3, bool, StorageContainer> put = (item, pos, byHand) =>
            {
                var def = Def(item);
                var e = (StorageContainer)GameManager.server.CreateEntity(def.GetComponent<ItemModDeployable>().entityPrefab.resourcePath, pos);
                e.enableSaving = false;
                e.OwnerID = id;
                e.Spawn();
                spawned.Add(e);
                if (!byHand) return e;
                bot.inventory.Strip();
                var held = ItemManager.Create(def, 1);
                held.MoveToContainer(bot.inventory.containerBelt, 0);
                bot.UpdateActiveItem(held.uid);
                var planner = held.GetHeldEntity() as Planner;
                if (planner == null || planner.GetOwnerPlayer() != bot) check(false, item + " cannot be held to place it");
                else Interface.CallHook("OnEntityBuilt", planner, e.gameObject);
                return e;
            };
            Func<Vector3> next = () => at + new Vector3(spots % 12 * 4f, 0f, spots++ / 12 * 4f);
            Func<string, StorageContainer> place = item => put(item, next(), true);
            Func<StorageContainer, int> count = box => box.inventory.itemList.Count;
            Func<string, object> chat = text => OnPlayerChat(bot, text, ConVar.Chat.ChatChannel.Global);
            Func<StorageContainer, int, string> gun = (locker, row) => locker.inventory.GetSlot(row * LockerRow + LockerWear)?.info.shortname ?? "-";
            Action<StorageContainer> hit = box => Interface.CallHook("OnHammerHit", bot, new HitInfo { HitEntity = box });
            Action<string> hammer = name =>
            {
                bot.inventory.Strip();
                var item = ItemManager.CreateByName("hammer");
                item.name = name;
                item.MoveToContainer(bot.inventory.containerBelt, 0);
                bot.UpdateActiveItem(item.uid);
            };
            // every slot as wanted, with ammo and attachments
            Action<string, StorageContainer, List<Stack>> same = (what, box, want) =>
            {
                foreach (var s in want)
                {
                    var item = box.inventory.GetSlot(s.P);
                    if (item == null || item.info != Def(s.N) || item.amount != (s.A <= 0 ? Full(Def(s.N)) : s.A)) { check(false, what + " slot " + s.P + ": " + (item == null ? "empty" : item.amount + " " + item.info.shortname) + " instead of " + s.A + " " + s.N); continue; }
                    if ((s.In?.Count ?? 0) != (item.contents?.itemList.Count ?? 0)) check(false, what + " slot " + s.P + ": attachments of " + s.N + " are missing");
                    var weapon = item.GetHeldEntity() as BaseProjectile;
                    if (weapon != null && weapon.primaryMagazine.contents <= 0) check(false, what + " slot " + s.P + ": " + s.N + " is not loaded");
                    if (item.skin != 0) check(false, what + " slot " + s.P + ": a skin nobody bought");
                }
                check(count(box) == want.Count, what + ": " + count(box) + " stacks instead of " + want.Count);
            };
            Action<object> buffs = on => AdminChatCommands?.Call("SetLobbyBuffs", id, on);

            var boxes = new Dictionary<Kind, StorageContainer>();
            StorageContainer full = null, off = null, legit = null, changed = null, spawnedOnly = null, a = null, b = null, c = null, late = null, sprayed = null, again = null, kept = null;
            object symmetry = null;
            bool loaded = false;
            var twinsAt = new List<Vector3>();
            Action finish = () =>
            {
                _data.Remove(id);
                _views.Remove(id);
                _ask.Remove(id);
                _fresh.Remove(id);
                _hinted.Remove(id);
                SaveData();
                buffs(null);
                (Loadout?.GetType().GetField("_data", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(Loadout) as IDictionary)?.Remove(id);
                (AdminChatCommands?.GetType().GetField("_build", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(AdminChatCommands) as IDictionary)?.Remove(id);
                foreach (var spot in twinsAt) { var near = new List<BaseEntity>(); Vis.Entities(spot, 1f, near); spawned.AddRange(near.Where(e => e.OwnerID == id)); }
                foreach (var e in spawned.Distinct())
                {
                    if (e == null || e.IsDestroyed) continue;
                    (e as StorageContainer)?.inventory?.Clear();       // nothing drops
                    (e as BasePlayer)?.inventory.Strip();
                    e.Kill();
                }
                ItemManager.DoRemoves();
                _told = null;
                _placers = null;
                Puts("autofill.test: " + (problems.Count == 0 ? "PASS" : "FAIL\n" + string.Join("\n", problems)));
            };

            var steps = new List<KeyValuePair<float, Action>>();       // seconds to wait before, what to do
            Action<float, Action> then = (wait, what) => steps.Add(new KeyValuePair<float, Action>(wait, what));

            then(0f, () =>
            {
                // the tables themselves: every box of the pack is known, everything exists, fits and is free for everybody
                foreach (var def in ItemManager.itemList.Where(d => d.shortname.StartsWith("component.box."))) check(Kinds.Any(k => k.Item == def.shortname), def.shortname + " has no contents");
                check(_kinds.Count == Kinds.Length - 1, "only " + _kinds.Count + " kinds of boxes have a prefab of their own");
                Action<string, List<Stack>, int> table = null;
                table = (what, list, slots) =>
                {
                    check(list.Count > 0 && list.Count <= slots && list.Select(s => s.P).Distinct().Count() == list.Count, what + " has " + list.Count + " stacks for " + slots + " slots");
                    foreach (var s in list)
                    {
                        var def = Def(s.N);
                        if (def == null) { check(false, what + ": no item " + s.N); continue; }
                        check(ForEverybody(def), what + ": " + s.N + " has to be bought");
                        check(s.A <= def.stackable, what + ": " + s.A + " " + s.N + " is more than a stack");
                        check(s.Ammo == null || Def(s.Ammo) != null, what + ": no ammo " + s.Ammo);
                        if (s.In != null) table(what + " " + s.N, s.In, 6);
                    }
                };
                foreach (var kind in Kinds) table(kind.Name, kind.Default, kind.Slots);
                foreach (var kit in KitDefaults) table("kit " + kit.Key, kit.Value, LockerRow);
                foreach (var p in PresetDefaults) check(p.Rows.Count == LockerRows && p.Rows.All(r => KitDefaults.ContainsKey(r.Kit)), "preset " + p.Name + " names a kit that does not exist");
                foreach (var key in new[] { "comps", "explosives" }) check(KindBy(key).Default.All(s => !s.N.Contains("mlrs")), "MLRS parts in " + key);

                // a broken file is set aside, missing parts are filled in
                string test = Path.Combine(Interface.Oxide.DataDirectory, "AutoFill_Test.json");
                File.WriteAllText(test, "{ \"1\": { \"Off\": [");
                check(ReadData("AutoFill_Test").Count == 0 && File.Exists(test + ".broken"), "a broken file is not set aside");
                File.WriteAllText(test, "{ \"1\": null, \"2\": { \"Off\": null, \"Boxes\": { \"ammo\": [ null, { \"N\": \"wood\", \"A\": 5 } ], \"ore\": null }, \"Presets\": { \"x\": { \"Name\": \"x\", \"Rows\": [ null ] } } } }");
                var half = ReadData("AutoFill_Test");
                check(half.Count == 1 && half[2].Off != null && half[2].Boxes.Count == 1 && half[2].Boxes["ammo"].Count == 1 && half[2].Boxes["ammo"][0].Load == -1 && half[2].Presets["x"].Rows.Count == LockerRows, "a half empty file is not repaired");
                File.Delete(test);
                File.Delete(test + ".broken");

                bot = (BasePlayer)GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at + Vector3.forward * 60f);
                bot.enableSaving = false;
                bot.userID = id;
                bot.UserIDString = id.ToString();
                bot.Spawn();
                spawned.Add(bot);
                _data.Remove(id);
                buffs(true);
                check(MayFill(bot), "the bot has no build rights, is AdminChatCommands loaded?");
                foreach (var kind in Kinds) if (kind.Key != LowGrade) boxes[kind] = place(kind.Item);
                full = place("component.box.wood.large");
                ItemManager.CreateByName("stones", 5).MoveToContainer(full.inventory, 7);
                spawnedOnly = put("component.box.wood.large", next(), false);
            });
            then(1f, () =>
            {
                foreach (var pair in boxes) same(pair.Key.Name + " box", pair.Value, pair.Key.Default);
                check(count(full) == 1, "a box that is not empty was filled");
                check(count(spawnedOnly) == 0, "a box that nobody placed was filled");
                // switched off, without build rights (as in a raid or a match), own contents
                Act(bot, "toggle", "ammo");
                off = place("component.box.ammo.large");
                Act(bot, "kind", "scrap");
                Act(bot, "slot", "0");
                Act(bot, "amount", "77");
                changed = place("component.box.scrap.large");
                buffs(false);
                legit = place("component.box.wood.large");
            });
            then(1f, () =>
            {
                check(count(off) == 0, "a kind that is switched off was filled");
                check(count(legit) == 0, "a box was filled without build rights");
                buffs(true);
                check(changed.inventory.GetSlot(0)?.amount == 77 && changed.inventory.GetSlot(1)?.amount == Full(Def("scrap")), "own contents are not used");

                // the menu: amount, add, copy, move, remove, reset
                Func<List<Stack>> scrap = () => BoxItems(id, KindBy("scrap"));
                Act(bot, "amount", "999999");
                check(scrap()[0].A == Full(Def("scrap")), "more than a stack in one slot");
                Act(bot, "slot", "30");
                Act(bot, "put", "rope");
                check(scrap().Any(s => s.P == 30 && s.N == "rope"), "an item does not go into the chosen slot");
                Act(bot, "again", "");
                check(scrap().Any(s => s.P == 24 && s.N == "rope"), "a doubled item does not go into the next free slot");
                Act(bot, "move", "");
                Act(bot, "slot", "0");
                check(scrap().Any(s => s.P == 0 && s.N == "rope") && scrap().Any(s => s.P == 30 && s.N == "scrap"), "two items do not change places");
                Act(bot, "remove", "");
                check(scrap().All(s => s.P != 0), "remove leaves the item");
                Act(bot, "put", "component.box.wood.large");
                check(scrap().All(s => s.N != "component.box.wood.large"), "an item that has to be bought can be added");
                Act(bot, "ask", "reset");
                Act(bot, "yes", "");
                check(scrap() == KindBy("scrap").Default && KindBy("scrap").Default.Count == 24 && KindBy("scrap").Default[0].A == 0, "reset does not bring the standard back, or the standard itself was changed");

                // presets: new, name, copy, row of its own, delete, standard back
                Act(bot, "new", "");
                Act(bot, "rename", "My Raid!");
                check(PresetOf(id, "myraid") != null && PresetOf(id, "kit1") == null, "a new preset does not get its name");
                Act(bot, "rename", "ak2");
                check(PresetOf(id, "myraid") != null && PresetsOf(id).Count(p => Key(p.Name) == "ak2") == 1, "two presets with one name");
                Act(bot, "kits", "1");
                Act(bot, "pick", KitNames(id).IndexOf("mp5").ToString());
                check(PresetOf(id, "myraid").Rows[1].Kit == "mp5", "a kit cannot be chosen for a row");
                Act(bot, "row", "2");
                Act(bot, "slot", "13");
                Act(bot, "remove", "");
                check(PresetOf(id, "myraid").Rows[2].Items?.Count == KitDefaults["ak"].Count - 1 && KitDefaults["ak"].Any(s => s.P == 13), "a changed row changes the kit itself, or nothing");
                Act(bot, "slot", "6");
                Act(bot, "put", "wood");
                check(PresetOf(id, "myraid").Rows[2].Items.Any(s => s.P == 13 && s.N == "wood"), "wood goes into an armor slot, or nowhere");
                Act(bot, "back", "");
                Act(bot, "copy", "");
                check(PresetsOf(id).Any(p => p.Name == "MyRaid-2"), "copy makes no preset");
                Act(bot, "preset", "ak3");
                Act(bot, "ask", "delete");
                Act(bot, "yes", "");
                check(PresetOf(id, "ak3") == null, "a standard preset cannot be deleted");
                Act(bot, "restore", "");
                check(PresetOf(id, "ak3") != null, "a deleted standard preset does not come back");
                var again = JsonConvert.DeserializeObject<Mine>(JsonConvert.SerializeObject(_data[id]));
                check(again.Presets["myraid"].Rows[2].Items.Count == PresetOf(id, "myraid").Rows[2].Items.Count && again.Off.Contains("ammo"), "the file does not give back what was saved");

                a = place("locker");
                _told.Clear();
            });
            then(1f, () =>
            {
                check(_told.Any(t => t.Contains("Which kit") && t.Contains("AK2") && t.Contains("MyRaid")), "no question after placing a locker");
                Question q;
                check(_ask.TryGetValue(id, out q) && q.Until - Now > 3f && q.Until - Now < AnswerTime, "the time to answer is not " + AnswerTime + " s");
                check(chat("hello") == null && chat("/ak") == null && count(a) == 0, "ordinary chat or a command counts as an answer");
                check(chat(" ak 2 ") != null, "the answer is not taken out of the chat");
                check(gun(a, 0) == "rifle.ak" && gun(a, 1) == "rifle.ak" && gun(a, 2) == "shotgun.m4", "AK2 put in " + gun(a, 0) + ", " + gun(a, 1) + ", " + gun(a, 2));
                for (int r = 0; r < 3; r++) check(a.inventory.itemList.Count(i => i.position / LockerRow == r) == KitDefaults[r == 2 ? "benelli" : "ak"].Count, "row " + (r + 1) + " of the locker is not complete");
                check(a.inventory.GetSlot(LockerWear)?.contents?.itemList.Count == 3 && (a.inventory.GetSlot(LockerWear)?.GetHeldEntity() as BaseProjectile)?.primaryMagazine.contents > 30, "the AK has no attachments or no ammo");
                check(chat("AK2") == null, "a second answer is swallowed");
                b = place("locker");
            });
            then(0.5f, () => c = place("locker"));
            then(0.5f, () =>
            {
                check(chat("mp5") != null, "a single kit is no answer");
                check(gun(b, 0) == "smg.mp5" && gun(b, 2) == "smg.mp5" && gun(c, 1) == "smg.mp5", "a single kit does not fill all rows of both lockers");
                late = place("locker");
            });
            then(AnswerTime + 0.3f, () =>
            {
                check(chat("AK") == null && count(late) == 0, "an answer after " + AnswerTime + " s still counts");

                // small box: hint, hammer, too late, somebody else's hammer
                _told.Clear();
                _hinted.Remove(id);
                a = place("box.wooden");
            });
            then(0.5f, () =>
            {
                check(_told.Count(t => t.Contains("Tip")) == 1, "no hint after placing a small box");
                hammer(null);
                hit(a);
                same("Low grade box", a, KindBy(LowGrade).Default);
                b = place("box.wooden");
            });
            then(0.5f, () =>
            {
                check(_told.Count(t => t.Contains("Tip")) == 1, "the hint comes twice within " + HintEvery + " s");
                hammer("Easy Box: test");
                hit(b);
                check(count(b) == 0, "a named hammer of another plugin fills the box");
                foreach (var f in _fresh[id]) f.Until = Now - 0.1f;
                hammer(null);
                hit(b);
                check(count(b) == 0, "the hammer still works after " + AnswerTime + " s");
                _hinted[id] = Now - HintEvery - 1f;
                c = place("box.wooden");
            });
            then(0.5f, () =>
            {
                check(_told.Count(t => t.Contains("Tip")) == 2, "the hint does not come back after " + HintEvery + " s");
                check(count(c) == 0, "a small box is filled without the hammer");

                // the spray can: an empty box is filled, untouched contents are replaced, anything else stays
                _data.Remove(id);
                Func<StorageContainer, string, StorageContainer> spray = (box, item) =>
                {
                    var now = (StorageContainer)SprayCan.DoRedirectSwap(box, Def(item).GetComponent<ItemModDeployable>().entityPrefab.resourcePath, 0UL);
                    now.enableSaving = false;
                    UnityEngine.Object.DestroyImmediate(now.GetComponent<GroundWatch>());       // it hangs in the air, the swap makes the game look for ground
                    spawned.Add(now);
                    Interface.CallHook("OnEntityReskinned", now, 0UL, bot);
                    return now;
                };
                sprayed = spray(put("box.wooden.large", next(), false), "component.box.guns.large");
                again = spray(place("box.wooden.large"), "component.box.meds.large");
                kept = put("box.wooden.large", next(), false);
                ItemManager.CreateByName("stones", 5).MoveToContainer(kept.inventory, 7);
                kept = spray(kept, "component.box.wood.large");
                timer.Once(0.3f, () => { try { again = spray(again, "component.box.ore.large"); } catch (Exception e) { problems.Add("spray: " + e); } });

                // the hammer of /easybox knows the same boxes, also with something in the way and in a small box
                if (Loadout == null) check(false, "Loadout is not loaded, /easybox not tested");
                else
                {
                    bot.inventory.Strip();
                    Loadout.Call("CmdEasyBox", bot, "easybox", new[] { "get", "ammo", "box" });
                    var tool = bot.inventory.containerBelt.GetSlot(0);
                    check(tool?.name == "Easy Box: ammo box", "/easybox get ammo box gives " + (tool?.name ?? "nothing"));
                    if (tool != null) bot.UpdateActiveItem(tool.uid);
                    var plain = put("box.wooden.large", next(), false);
                    hit(plain);
                    same("/easybox ammo", plain, KindBy("ammo").Default);
                    var small = put("box.wooden", next(), false);
                    ItemManager.CreateByName("stones", 5).MoveToContainer(small.inventory, 0);
                    hit(small);
                    check(count(small) == small.inventory.capacity && small.inventory.GetSlot(0).info.shortname == "stones", "/easybox ammo in a small box: " + count(small) + " stacks");
                    check(KitBy("medical") == KindBy("meds") && KitBy("Low Grade") == KindBy(LowGrade) && KitBy("nothing") == null, "names of the box kits");
                }

                // symmetric copies: turned by 180 degrees around a centre
                symmetry = AdminChatCommands?.Call("StateOf", bot);
                var type = symmetry?.GetType();
                if (type?.GetField("Orders") == null) { check(false, "no symmetry in AdminChatCommands, not tested"); return; }
                var centre = at + new Vector3(20f, 0f, 40f);
                type.GetField("CenterX").SetValue(symmetry, centre.x);
                type.GetField("CenterY").SetValue(symmetry, centre.y);
                type.GetField("CenterZ").SetValue(symmetry, centre.z);
                type.GetField("HasCenter").SetValue(symmetry, true);
                type.GetField("Enabled").SetValue(symmetry, true);
                type.GetField("Order").SetValue(symmetry, 0);
                type.GetField("Orders").SetValue(symmetry, new List<int> { 2 });
                twinsAt.Add(centre + Vector3.left * 3f);
                twinsAt.Add(centre + new Vector3(-3f, 0f, -6f));
                a = put("component.box.meds.large", centre + Vector3.right * 3f, true);
                b = put("locker", centre + new Vector3(3f, 0f, 6f), true);
            });
            then(1f, () =>
            {
                same("Sprayed guns box", sprayed, KindBy("guns").Default);
                same("Box sprayed twice", again, KindBy("ore").Default);
                check(count(kept) == 1, "contents of the player are gone after the spray can");
                if (twinsAt.Count > 0)
                {
                    chat("AK");
                    foreach (var pair in new[] { new KeyValuePair<StorageContainer, Vector3>(a, twinsAt[0]), new KeyValuePair<StorageContainer, Vector3>(b, twinsAt[1]) })
                    {
                        var near = new List<StorageContainer>();
                        Vis.Entities(pair.Value, 1f, near);
                        var twin = near.FirstOrDefault(e => e != pair.Key && e.prefabID == pair.Key.prefabID);
                        check(twin != null, "no symmetric copy of " + pair.Key.ShortPrefabName);
                        if (twin != null) check(count(twin) > 0 && count(twin) == count(pair.Key), "the symmetric " + twin.ShortPrefabName + " has " + count(twin) + " stacks, the placed one " + count(pair.Key));
                    }
                }
                if (BaseManager == null) return;
                _placers.Clear();
                ConsoleSystem.Run(ConsoleSystem.Option.Server, "base.contenttest");
            });
            if (BaseManager != null)
            {
                for (int i = 0; i < 20; i++) then(0.5f, () => loaded |= BaseNetworkable.serverEntities.OfType<BoxStorage>().Any(e => e.OwnerID == loader));
                then(0f, () =>
                {
                    check(loaded, "base.contenttest loaded no box, so a base load is not tested");
                    check(!_placers.Contains(loader), "boxes of a loaded base count as placed");
                });
            }

            Action<int> run = null;
            run = i => timer.Once(Mathf.Max(0.01f, steps[i].Key), () =>
            {
                try { steps[i].Value(); }
                catch (Exception e) { problems.Add("step " + (i + 1) + ": " + e); i = steps.Count - 1; }      // the rest would only fail too
                if (i + 1 < steps.Count) run(i + 1); else finish();
            });
            run(0);
            Puts("autofill.test: takes about " + Mathf.CeilToInt(steps.Sum(s => s.Key)) + " s");
        }
    }
}
