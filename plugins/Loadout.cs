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
        private static readonly string[] Reserved = { "save", "load", "clear", "delete", "list" };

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
            if (!player.IsAdmin) { SendReply(player, "<color=#ff5555>Nur für Admins.</color>"); return; }

            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
            string name = args.Length > 1 ? args[1].ToLowerInvariant() : null;

            switch (sub)
            {
                case "list": List(player); return;
                case "clear":
                    player.inventory.Strip();
                    SendReply(player, "Inventar geleert.");
                    return;
                case "save":
                    if (name == null) { Usage(player); return; }
                    if (Reserved.Contains(name)) { SendReply(player, "<color=#ff5555>Der Name \"" + name + "\" ist reserviert.</color>"); return; }
                    Save(player, name);
                    return;
                case "delete":
                    if (name == null) { Usage(player); return; }
                    PlayerLoadouts mine;
                    if (_data.TryGetValue(player.userID, out mine) && mine.Sets.Remove(name))
                    {
                        SaveData();
                        SendReply(player, "Loadout \"" + name + "\" gelöscht.");
                    }
                    else SendReply(player, "<color=#ff5555>Kein Loadout \"" + name + "\".</color>");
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
            "/loadout save <name> | load <name> | <name> | clear | delete <name> | list");

        private void List(BasePlayer player)
        {
            PlayerLoadouts mine;
            string names = _data.TryGetValue(player.userID, out mine) && mine.Sets.Count > 0
                ? string.Join(", ", mine.Sets.Keys.OrderBy(k => k).ToArray()) : "(keine)";
            SendReply(player, "<color=#ffcc00>Deine Loadouts:</color> " + names);
            Usage(player);
        }

        // ---------- save ----------

        private void Save(BasePlayer player, string name)
        {
            PlayerLoadouts mine;
            if (!_data.TryGetValue(player.userID, out mine)) _data[player.userID] = mine = new PlayerLoadouts();
            var set = new Container3
            {
                Main = Capture(player.inventory.containerMain),
                Belt = Capture(player.inventory.containerBelt),
                Wear = Capture(player.inventory.containerWear)
            };
            mine.Sets[name] = set;   // overwrites an existing loadout of the same name
            SaveData();
            SendReply(player, "Loadout \"" + name + "\" gespeichert (" + (set.Main.Count + set.Belt.Count + set.Wear.Count) + " Items).");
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
                BlueprintTarget = item.blueprintTarget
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
                SendReply(player, "<color=#ff5555>Kein Loadout \"" + name + "\".</color>");
                return;
            }
            player.inventory.Strip();
            int skipped = Restore(set.Main, player.inventory.containerMain, player)
                        + Restore(set.Belt, player.inventory.containerBelt, player)
                        + Restore(set.Wear, player.inventory.containerWear, player);
            SendReply(player, "Loadout \"" + name + "\" geladen." + (skipped > 0 ? " <color=#ff5555>" + skipped + " Items nicht erstellt.</color>" : ""));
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
