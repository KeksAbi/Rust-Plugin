using System;
using System.Collections.Generic;
using System.Linq;
using Oxide.Core;

namespace Oxide.Plugins
{
    [Info("Loadout", "Alex", "1.0.0")]
    [Description("/loadout: admins save their whole inventory (main, belt, wear) under a name and load it back with one command")]
    public class Loadout : RustPlugin
    {
        private const string DataFile = "Loadout";
        private static readonly string[] Reserved = { "save", "load", "loadtoggle", "clear", "delete", "list" };

        private class ItemData
        {
            public int ItemId;
            public int Amount;
            public ulong Skin;
            public float Condition;
            public float MaxCondition;
            public int Slot;
            public int BlueprintTarget;
            public int AmmoType;                 // weapon magazine ammo item id (0 = none)
            public int AmmoCount;
            public string Name, Text;            // the tools of BaseManager are known by their name
            public List<ItemData> Contents;      // attachments / mods inside the item
        }

        private class Container3
        {
            public List<ItemData> Main = new List<ItemData>();
            public List<ItemData> Belt = new List<ItemData>();
            public List<ItemData> Wear = new List<ItemData>();
        }

        private class PlayerLoadouts
        {
            public Dictionary<string, Container3> Sets = new Dictionary<string, Container3>();
        }

        private Dictionary<ulong, PlayerLoadouts> _data = new Dictionary<ulong, PlayerLoadouts>();

        private readonly Dictionary<ulong, string> _locked = new Dictionary<ulong, string>();      // /loadout loadtoggle: always exactly this loadout

        private void OnServerInitialized() => timer.Every(0.1f, KeepLocked);

        private void OnPlayerDisconnected(BasePlayer player) => _locked.Remove(player.userID);

        // ten times a second: what is missing or different comes back, what does not belong goes
        private void KeepLocked()
        {
            foreach (var pair in _locked.ToList())
            {
                var player = BasePlayer.FindByID(pair.Key);
                Container3 set = SetOf(pair.Key, pair.Value);
                if (player == null || set == null || !player.IsAdmin) { _locked.Remove(pair.Key); continue; }
                if (!player.IsDead() && !player.IsSleeping()) Keep(player, set);
            }
        }

        // only what is missing or different comes back and what does not belong goes; where things lie is up to
        // the player (quick swap). Stackables count by amount; other items must match type, ammo type and
        // attachments. Skin and skin item swaps (the Skins plugin) do not count as different.
        private void Keep(BasePlayer player, Container3 set)
        {
            var inv = player.inventory;
            var boxes = new[] { inv.containerMain, inv.containerBelt, inv.containerWear };
            var lists = new[] { set.Main.Where(d => d.Slot < 24).ToList(), set.Belt, set.Wear };
            var have = boxes.SelectMany(c => c.itemList).Where(i => i.amount > 0 && i.parent != null && Visible(player, i)).ToList();
            var single = have.Where(i => i.info.stackable <= 1).ToDictionary(i => i, i => Sig(Capture(i)));
            var pool = have.Where(i => i.info.stackable > 1).GroupBy(i => BaseId(i.info.itemid)).ToDictionary(g => g.Key, g => g.Sum(i => i.amount));
            var active = player.GetActiveItem();
            for (int c = 0; c < 3; c++)
                foreach (var d in lists[c])
                {
                    var def = ItemManager.FindItemDefinition(d.ItemId);
                    if (def == null) continue;
                    int missing = 1;
                    if (def.stackable > 1)
                    {
                        int got;
                        pool.TryGetValue(BaseId(d.ItemId), out got);
                        int taken = Math.Min(got, d.Amount);
                        pool[BaseId(d.ItemId)] = got - taken;
                        missing = d.Amount - taken;
                    }
                    else
                    {
                        string sig = Sig(d);
                        var match = single.FirstOrDefault(p => p.Value == sig).Key;
                        if (match != null) { single.Remove(match); Refresh(match, d, match == active); missing = 0; }
                    }
                    if (missing <= 0) continue;
                    var item = Build(d);
                    if (item == null) continue;
                    item.amount = missing;
                    if (!item.MoveToContainer(boxes[c], d.Slot) && !item.MoveToContainer(boxes[c]) && !inv.GiveItem(item)) item.Remove();
                }
            // left over: not in the loadout, different from it, or more of it than saved
            foreach (var item in single.Keys) { item.RemoveFromContainer(); item.Remove(); }
            foreach (var item in have.Where(i => i.info.stackable > 1))
            {
                int extra, id = BaseId(item.info.itemid);
                if (!pool.TryGetValue(id, out extra) || extra <= 0) continue;
                int cut = Math.Min(extra, item.amount);
                pool[id] = extra - cut;
                if (cut == item.amount) { item.RemoveFromContainer(); item.Remove(); } else item.UseItem(cut);
            }
        }

        private static int BaseId(int id)
        {
            var def = ItemManager.FindItemDefinition(id);
            return def != null && def.isRedirectOf != null ? def.isRedirectOf.itemid : id;
        }

        private static string Sig(ItemData d) => BaseId(d.ItemId) + "/" + d.AmmoType + "/" +
            (d.Contents == null ? "" : string.Join(",", d.Contents.Select(x => BaseId(x.ItemId)).OrderBy(x => x)));

        // a matching item: worn condition back up; the magazine too, except on the gun in hand (that one reloads)
        private static void Refresh(Item item, ItemData d, bool inHand)
        {
            if (item.hasCondition && item.condition < d.Condition) item.condition = d.Condition;
            var gun = item.GetHeldEntity() as BaseProjectile;
            if (inHand || gun == null || gun.primaryMagazine == null || gun.primaryMagazine.contents >= d.AmmoCount) return;
            gun.primaryMagazine.contents = d.AmmoCount;
            gun.SendNetworkUpdateImmediate();
        }

        // slots from 24 on are hidden from the player: ammo and build material of the Lobby plugin, never touched here
        private static bool Visible(BasePlayer player, Item item) => item.parent != player.inventory.containerMain || item.position < 24;

        private static void StripVisible(BasePlayer player)
        {
            var inv = player.inventory;
            foreach (var item in inv.containerMain.itemList.Concat(inv.containerBelt.itemList).Concat(inv.containerWear.itemList).Where(i => Visible(player, i)).ToList()) { item.RemoveFromContainer(); item.Remove(); }
        }

        private Container3 SetOf(ulong id, string name)
        {
            PlayerLoadouts mine;
            Container3 set;
            return _data.TryGetValue(id, out mine) && mine.Sets.TryGetValue(name, out set) ? set : null;
        }

        private void Init()
        {
            try { _data = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, PlayerLoadouts>>(DataFile) ?? new Dictionary<ulong, PlayerLoadouts>(); }
            catch (Exception) { _data = new Dictionary<ulong, PlayerLoadouts>(); }
        }

        private void SaveData() => Interface.Oxide.DataFileSystem.WriteObject(DataFile, _data);

        // ---------- command ----------

        [ChatCommand("loadout")]
        private void CmdLoadout(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (!player.IsAdmin) { SendReply(player, "<color=#ff5555>Admins only.</color>"); return; }

            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
            string name = args.Length > 1 ? args[1].ToLowerInvariant() : null;

            switch (sub)
            {
                case "list": List(player); return;
                case "clear":
                    StripVisible(player);
                    SendReply(player, "Inventory cleared.");
                    return;
                case "save":
                    if (name == null) { Usage(player); return; }
                    if (Reserved.Contains(name)) { SendReply(player, "<color=#ff5555>The name \"" + name + "\" is reserved.</color>"); return; }
                    Save(player, name);
                    return;
                case "delete":
                    if (name == null) { Usage(player); return; }
                    PlayerLoadouts mine;
                    if (_data.TryGetValue(player.userID, out mine) && mine.Sets.Remove(name))
                    {
                        SaveData();
                        SendReply(player, "Loadout \"" + name + "\" deleted.");
                    }
                    else SendReply(player, "<color=#ff5555>No loadout \"" + name + "\".</color>");
                    return;
                case "loadtoggle":
                    if (name == null || _locked.TryGetValue(player.userID, out string on) && on == name)
                    {
                        SendReply(player, _locked.Remove(player.userID) ? "Loadout lock off." : "Usage: /loadout loadtoggle <name>");
                        return;
                    }
                    if (SetOf(player.userID, name) == null) { SendReply(player, "<color=#ff5555>No loadout \"" + name + "\".</color>"); return; }
                    _locked[player.userID] = name;
                    Load(player, name);
                    SendReply(player, "Loadout lock on: your inventory stays \"" + name + "\". Again /loadout loadtoggle " + name + " to stop.");
                    return;
                case "load":
                    if (name == null) { Usage(player); return; }
                    Load(player, name);
                    return;
                default:
                    Load(player, sub);   // /loadout <name>
                    return;
            }
        }

        private void Usage(BasePlayer player) => SendReply(player,
            "/loadout save <name> | load <name> | <name> | loadtoggle <name> | clear | delete <name> | list");

        private void List(BasePlayer player)
        {
            PlayerLoadouts mine;
            string names = _data.TryGetValue(player.userID, out mine) && mine.Sets.Count > 0
                ? string.Join(", ", mine.Sets.Keys.OrderBy(k => k).ToArray()) : "(none)";
            SendReply(player, "<color=#ffcc00>Your loadouts:</color> " + names);
            Usage(player);
        }

        // ---------- save ----------

        private void Save(BasePlayer player, string name)
        {
            PlayerLoadouts mine;
            if (!_data.TryGetValue(player.userID, out mine)) _data[player.userID] = mine = new PlayerLoadouts();
            var set = Capture(player);
            mine.Sets[name] = set;   // overwrites an existing loadout of the same name
            SaveData();
            SendReply(player, "Loadout \"" + name + "\" saved (" + (set.Main.Count + set.Belt.Count + set.Wear.Count) + " items).");
        }

        private static Container3 Capture(BasePlayer player) => new Container3
        {
            Main = Capture(player.inventory.containerMain).Where(d => d.Slot < 24).ToList(),
            Belt = Capture(player.inventory.containerBelt),
            Wear = Capture(player.inventory.containerWear)
        };

        // ---------- for the Lobby plugin: everybody comes back to a build room with what they had there last ----------

        private const string BuildFile = "Loadout_Build";
        private Dictionary<ulong, Container3> _build;

        private Dictionary<ulong, Container3> Build()
        {
            if (_build != null) return _build;
            try { _build = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, Container3>>(BuildFile); }
            catch (Exception e) { PrintWarning("Could not read the build inventories, starting empty: " + e.Message); }
            return _build = _build ?? new Dictionary<ulong, Container3>();
        }

        // an empty inventory never replaces a saved one
        private void SaveBuild(BasePlayer player)
        {
            var set = Capture(player);
            if (set.Main.Count + set.Belt.Count + set.Wear.Count == 0) return;
            Build()[player.userID] = set;
            Interface.Oxide.DataFileSystem.WriteObject(BuildFile, _build);
        }

        private bool LoadBuild(BasePlayer player)
        {
            Container3 set;
            if (!Build().TryGetValue(player.userID, out set)) return false;
            Fill(player, set);
            return true;
        }

        private static List<ItemData> Capture(ItemContainer container)
        {
            var list = new List<ItemData>();
            if (container == null) return list;
            foreach (var item in container.itemList) list.Add(Capture(item));
            return list;
        }

        private static ItemData Capture(Item item)
        {
            var d = new ItemData
            {
                ItemId = item.info.itemid,
                Amount = item.amount,
                Skin = item.skin,
                Condition = item.condition,
                MaxCondition = item.maxCondition,
                Slot = item.position,
                BlueprintTarget = item.blueprintTarget,
                Name = item.name,
                Text = item.text
            };
            var gun = item.GetHeldEntity() as BaseProjectile;
            if (gun != null && gun.primaryMagazine != null && gun.primaryMagazine.ammoType != null)
            {
                d.AmmoType = gun.primaryMagazine.ammoType.itemid;
                d.AmmoCount = gun.primaryMagazine.contents;
            }
            if (item.contents != null && item.contents.itemList.Count > 0)
                d.Contents = item.contents.itemList.Select(Capture).ToList();
            return d;
        }

        // ---------- load ----------

        private void Load(BasePlayer player, string name)
        {
            PlayerLoadouts mine;
            Container3 set = null;
            if (!_data.TryGetValue(player.userID, out mine) || !mine.Sets.TryGetValue(name, out set))
            {
                SendReply(player, "<color=#ff5555>No loadout \"" + name + "\".</color>");
                return;
            }
            int skipped = Fill(player, set);
            SendReply(player, "Loadout \"" + name + "\" loaded." + (skipped > 0 ? " <color=#ff5555>" + skipped + " items could not be created.</color>" : ""));
        }

        private int Fill(BasePlayer player, Container3 set)
        {
            StripVisible(player);
            return Restore(set.Main.Where(d => d.Slot < 24).ToList(), player.inventory.containerMain, player)
                 + Restore(set.Belt, player.inventory.containerBelt, player)
                 + Restore(set.Wear, player.inventory.containerWear, player);
        }

        // Returns how many items could not be created.
        private int Restore(List<ItemData> list, ItemContainer container, BasePlayer player)
        {
            int failed = 0;
            foreach (var d in list)
            {
                var item = Build(d);
                if (item == null) { failed++; continue; }
                // Original slot first; if it is taken or invalid, any free spot in the container, then GiveItem as a last resort.
                if (!item.MoveToContainer(container, d.Slot) && !item.MoveToContainer(container) && !player.inventory.GiveItem(item))
                {
                    item.Remove();
                    failed++;
                }
            }
            return failed;
        }

        private Item Build(ItemData d)
        {
            var item = ItemManager.CreateByItemID(d.ItemId, d.Amount, d.Skin);
            if (item == null) return null;
            if (d.MaxCondition > 0f) item.maxCondition = d.MaxCondition;
            if (item.hasCondition) item.condition = d.Condition;
            if (d.BlueprintTarget != 0) item.blueprintTarget = d.BlueprintTarget;
            if (d.Name != null) item.name = d.Name;
            if (d.Text != null) item.text = d.Text;

            var gun = item.GetHeldEntity() as BaseProjectile;
            if (gun != null && d.AmmoType != 0)
            {
                var ammo = ItemManager.FindItemDefinition(d.AmmoType);
                if (ammo != null) { gun.primaryMagazine.ammoType = ammo; gun.primaryMagazine.contents = d.AmmoCount; }
            }
            if (d.Contents != null && item.contents != null)
            {
                foreach (var cd in d.Contents)
                {
                    var child = Build(cd);
                    if (child != null && !child.MoveToContainer(item.contents, cd.Slot) && !child.MoveToContainer(item.contents)) child.Remove();
                }
            }
            item.MarkDirty();
            return item;
        }
    }
}
