using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Core.Plugins;

namespace Oxide.Plugins
{
    [Info("Loadout", "Alex", "1.0.0")]
    [Description("/loadout: admins save their whole inventory (main, belt, wear) under a name and load it back with one command")]
    public class Loadout : RustPlugin
    {
        private const string DataFile = "Loadout";
        [PluginReference] private Plugin AdminChatCommands, Lobby, AutoFill;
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
            public Dictionary<string, Container3> Lockers = new Dictionary<string, Container3>();       // /easylocker: belt and wear only
            public Dictionary<string, List<ItemData>> Boxes = new Dictionary<string, List<ItemData>>(); // /easybox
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
            var have = boxes.SelectMany(c => c.itemList).Where(i => i.amount > 0 && i.parent != null && Visible(player, i) && !IsTool(i.name)).ToList();   // the easy hammers stay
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

        // an admin of the server by its list, also with /admin switched off
        private static bool Listed(BasePlayer player) => ServerUsers.Is(player.userID, ServerUsers.UserGroup.Owner) || ServerUsers.Is(player.userID, ServerUsers.UserGroup.Moderator);

        // this gives power: with /admin switched off not in a match or raid
        private bool MayUse(BasePlayer player) => Listed(player) && (player.IsAdmin || Lobby?.Call("InFight", player) is false);

        [ChatCommand("loadout")]
        private void CmdLoadout(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (!Listed(player)) { SendReply(player, "<color=#ff5555>Admins only.</color>"); return; }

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
                    if (!player.IsAdmin) { SendReply(player, "<color=#ff5555>The lock needs /admin on.</color>"); return; }
                    if (SetOf(player.userID, name) == null) { SendReply(player, "<color=#ff5555>No loadout \"" + name + "\".</color>"); return; }
                    _locked[player.userID] = name;
                    Load(player, name);
                    SendReply(player, "Loadout lock on: your inventory stays \"" + name + "\". Again /loadout loadtoggle " + name + " to stop.");
                    return;
                case "load":
                    if (name == null) { Usage(player); return; }
                    if (!MayUse(player)) { SendReply(player, "Not in a match while /admin is off."); return; }
                    Load(player, name);
                    return;
                default:
                    if (!MayUse(player)) { SendReply(player, "Not in a match while /admin is off."); return; }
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
                ? string.Join(", ", mine.Sets.Keys.Where(k => k != BuildSet).OrderBy(k => k).ToArray()) : "(none)";
            SendReply(player, "<color=#ffcc00>Your loadouts:</color> " + names);
            Usage(player);
        }

        // ---------- easy locker, easy box: a named hammer fills what it hits ----------

        private const string LockerTool = "Easy Locker: ", BoxTool = "Easy Box: ", BoxSaveTool = "Save Easy Box: ", BoxClearTool = "Clear Easy Box", BoxFillTool = "Fill Easy Box: ";      // the last one with slot and stacks: "2 x 1000"
        private const int LockerRow = 14, LockerWear = 8;   // Locker.setSize and attireSize: per row 8 wear slots (last = backpack), then 6 belt slots

        private readonly Dictionary<ulong, int> _nextRow = new Dictionary<ulong, int>();     // /easylocker nextrow: row (from 0) that the next hit replaces

        [ChatCommand("easylocker")] private void CmdEasyLocker(BasePlayer player, string command, string[] args) => Easy(player, true, args);
        [ChatCommand("easybox")] private void CmdEasyBox(BasePlayer player, string command, string[] args) => Easy(player, false, args);

        [ChatCommand("easy")]
        private void CmdEasy(BasePlayer player, string command, string[] args)
        {
            string what = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            if (what == "locker" || what == "box") Easy(player, what == "locker", args.Skip(1).ToArray());
            else SendReply(player, "/easylocker save <name> | get <name> | nextrow <1-3>  -  /easybox save <name> | get <name>");
        }

        private void Easy(BasePlayer player, bool locker, string[] args)
        {
            if (player == null) return;
            if (!MayBuild(player)) { SendReply(player, "<color=#ff5555>Only on a build island, while a raid is prepared, or as an admin.</color>"); return; }
            PlayerLoadouts mine;
            if (!_data.TryGetValue(player.userID, out mine)) _data[player.userID] = mine = new PlayerLoadouts();
            string cmd = locker ? "/easylocker" : "/easybox", sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            string name = string.Join(" ", args.Skip(1)).ToLowerInvariant();
            if (locker && sub == "nextrow")
            {
                int row;
                if (name == "off") { _nextRow.Remove(player.userID); SendReply(player, "The hammer fills empty rows again."); return; }
                if (!int.TryParse(name, out row) || row < 1 || row > 3) { SendReply(player, "/easylocker nextrow <1-3>  the next hammer hit replaces this row (1 = first), what is in it is deleted. /easylocker nextrow off"); return; }
                _nextRow[player.userID] = row - 1;
                SendReply(player, "The next locker you hit gets the kit in row " + row + ", what is in that row is deleted. After that the hammer fills empty rows again.");
                return;
            }
            if (!locker && (sub == "clearbox" || sub == "clear"))
            {
                GiveTool(player, BoxClearTool, "Every box you hit is emptied, <color=#ff5555>what is in it is deleted</color>. Put the hammer away when you are done.");
                return;
            }
            if (!locker && sub == "fill")
            {
                int slot, stacks;
                if (args.Length != 3 || !int.TryParse(args[1], out slot) || !int.TryParse(args[2], out stacks) || slot < 1 || slot > 6 || stacks < 1)
                {
                    SendReply(player, "/easybox fill <slot 1-6> <stacks>  hammer: every box you hit gets that many full stacks of the item in this hotbar slot. 1000 = until the box is full.");
                    return;
                }
                string tool = BoxFillTool + slot + " x " + stacks;
                var old = player.inventory.containerBelt.itemList.Concat(player.inventory.containerMain.itemList).FirstOrDefault(i => i.name != null && i.name.StartsWith(BoxFillTool));
                if (old != null) { old.name = tool; old.MarkDirty(); }       // one hammer, new numbers
                GiveTool(player, tool, "Hit a box: up to " + stacks + " full stacks of what is in hotbar slot " + slot + " at that moment.");
                return;
            }
            bool known = locker ? mine.Lockers.ContainsKey(name) : mine.Boxes.ContainsKey(name);
            if (name == "" || sub != "save" && sub != "get" && sub != "delete")
            {
                var names = locker ? mine.Lockers.Keys.ToList() : mine.Boxes.Keys.ToList();
                SendReply(player, "<color=#ffcc00>" + (locker ? "Your locker kits: " : "Your boxes: ") + "</color>" + (names.Count > 0 ? string.Join(", ", names.OrderBy(n => n)) : "(none)") +
                    (!locker && AutoFill != null ? "\n<color=#ffcc00>Ready to use: </color>" + string.Join(", ", AutoFill.Call("BoxKits") as string[] ?? new string[0]) + "  <color=#aaaaaa>(/autofill changes them)</color>" : "") +
                    "\n" + cmd + " save <name>  " + (locker ? "your hotbar and armor as a kit" : "hammer: hit the box to save") +
                    "\n" + cmd + " get <name>  hammer: hit a " + (locker ? "locker, each hit fills one empty row, or a box" : "box to fill it") + (locker ? "\n" + cmd + " nextrow <1-3>  the next hit replaces this row" : "\n" + cmd + " fill <slot 1-6> <stacks>  hammer: full stacks of the item in this hotbar slot, 1000 = full box\n" + cmd + " clearbox  hammer: empties every box you hit") + "\n" + cmd + " delete <name>");
                return;
            }
            if (sub == "save" && !known && (name.Length > 30 || mine.Lockers.Count + mine.Boxes.Count >= 100)) { SendReply(player, "<color=#ff5555>Name too long, or already 100 saved.</color>"); return; }
            if (sub == "save" && !locker) { GiveTool(player, BoxSaveTool + name, "Hit the box you want to save as \"" + name + "\"."); return; }
            if (sub == "save")
            {
                var set = Capture(player);
                set.Main.Clear();
                set.Belt.RemoveAll(IsTool);
                if (set.Belt.Count + set.Wear.Count == 0) { SendReply(player, "<color=#ff5555>Hotbar and armor are empty.</color>"); return; }
                mine.Lockers[name] = set;
                SaveData();
                SendReply(player, "Locker kit \"" + name + "\" saved (" + (set.Belt.Count + set.Wear.Count) + " items). /easylocker get " + name + " gives the hammer.");
                return;
            }
            if (!known && !(sub == "get" && !locker && AutoFill?.Call("HasBoxKit", name) is true)) { SendReply(player, "<color=#ff5555>Nothing saved as \"" + name + "\".</color> " + cmd + " shows your list."); return; }
            if (sub == "get") { GiveTool(player, (locker ? LockerTool : BoxTool) + name, locker ? "Hit a locker: each hit fills one empty row with \"" + name + "\". In a box the kit takes the next free slots." : "Hit a box to put \"" + name + "\" into it."); return; }
            if (locker) mine.Lockers.Remove(name); else mine.Boxes.Remove(name);
            SaveData();
            SendReply(player, "\"" + name + "\" deleted.");
        }

        // the Lobby plugin takes admin away on build islands and gives build rights instead, to everybody there
        private bool MayBuild(BasePlayer player)
        {
            var buffs = AdminChatCommands?.Call("HasBuffs", player);
            return buffs is bool ? (bool)buffs : player.IsAdmin;
        }

        private static bool IsTool(ItemData d) => IsTool(d.Name);
        private static bool IsTool(string name) => name != null && (name.StartsWith(LockerTool) || name.StartsWith(BoxTool) || name.StartsWith(BoxSaveTool) || name.StartsWith(BoxFillTool) || name == BoxClearTool);

        private void GiveTool(BasePlayer player, string name, string text)
        {
            var inv = player.inventory;
            if (!inv.containerBelt.itemList.Concat(inv.containerMain.itemList).Any(i => i.name == name))
            {
                int belt = Free(inv.containerBelt, 6), main = Free(inv.containerMain, 24);   // never into the hidden slots from 24 on
                if (belt < 0 && main < 0) { SendReply(player, "<color=#ff5555>No free slot for the hammer.</color>"); return; }
                var hammer = ItemManager.CreateByName("hammer");
                hammer.name = name;
                if (!hammer.MoveToContainer(belt >= 0 ? inv.containerBelt : inv.containerMain, belt >= 0 ? belt : main, false)) { hammer.Remove(); return; }
            }
            SendReply(player, text);
        }

        private static int Free(ItemContainer c, int slots)
        {
            for (int i = 0; i < Math.Min(slots, c.capacity); i++) if (c.GetSlot(i) == null) return i;
            return -1;
        }

        private object OnHammerHit(BasePlayer player, HitInfo info)
        {
            var tool = player?.GetActiveItem();
            if (tool == null || info == null || !IsTool(tool.name) || !MayBuild(player)) return null;
            var hit = info.HitEntity as StorageContainer;
            bool save = tool.name.StartsWith(BoxSaveTool);
            var twins = save || hit == null ? null : AdminChatCommands?.Call("TwinsOf", player, hit) as List<BaseEntity>;
            int row;
            if (!(hit is Locker) || !tool.name.StartsWith(LockerTool) || !_nextRow.TryGetValue(player.userID, out row)) row = -1;
            else _nextRow.Remove(player.userID);
            string message = UseTool(player, tool, hit, row);
            if (twins != null && twins.Count > 0)
            {
                foreach (var twin in twins) UseTool(player, tool, twin as StorageContainer, row);
                message += " Same in " + twins.Count + " symmetric.";
            }
            SendReply(player, message);
            return true;
        }

        private string UseTool(BasePlayer player, Item tool, StorageContainer hit, int row = -1)
        {
            bool locker = tool.name.StartsWith(LockerTool), save = tool.name.StartsWith(BoxSaveTool);
            string name = tool.name.Substring((locker ? LockerTool : save ? BoxSaveTool : BoxTool).Length);
            if (hit == null || hit.inventory == null || (locker ? !(hit is Locker || hit is BoxStorage) : hit is Locker)) return locker ? "Hit a locker or a box with this hammer." : "Hit a box with this hammer.";
            if (tool.name == BoxClearTool)
            {
                if (!(hit is BoxStorage)) return "Hit a box with this hammer.";      // not a tool cupboard or a turret by mistake
                var items = hit.inventory.itemList.ToList();
                foreach (var item in items) { item.RemoveFromContainer(); item.Remove(); }
                return items.Count == 0 ? "This box is empty already." : "Box emptied, " + items.Count + " stacks deleted.";
            }
            if (tool.name.StartsWith(BoxFillTool)) return FillStacks(player, tool.name.Substring(BoxFillTool.Length), hit.inventory);
            PlayerLoadouts mine;
            if (!_data.TryGetValue(player.userID, out mine)) _data[player.userID] = mine = new PlayerLoadouts();
            if (save)
            {
                var items = Capture(hit.inventory);
                if (items.Count == 0) return "<color=#ff5555>This box is empty.</color>";
                mine.Boxes[name] = items;
                SaveData();
                tool.RemoveFromContainer();
                tool.Remove();
                return "Box \"" + name + "\" saved (" + items.Count + " stacks). /easybox get " + name + " gives the hammer to fill others.";
            }
            Container3 kit;
            List<ItemData> box;
            if (locker) return mine.Lockers.TryGetValue(name, out kit) ? (hit is Locker ? FillRow(hit.inventory, kit, name, row) : FillBoxKit(hit.inventory, kit, name)) : "<color=#ff5555>You have no locker kit \"" + name + "\".</color>";
            return mine.Boxes.TryGetValue(name, out box) ? FillBox(hit.inventory, box, name) : AutoFill?.Call("FillBoxKit", player, hit.inventory, name) as string ?? "<color=#ff5555>You have no box \"" + name + "\".</color>";
        }

        // into the first empty row, or into the given one instead of what is there
        private string FillRow(ItemContainer locker, Container3 kit, string name, int replace)
        {
            int rows = locker.capacity / LockerRow, row = 0;
            while (row < rows && Enumerable.Range(row * LockerRow, LockerRow).Any(i => locker.GetSlot(i) != null)) row++;
            if (replace >= 0) row = replace;
            if (row >= rows) return "<color=#ff5555>Locker is full.</color>";
            if (replace >= 0)
                foreach (var old in locker.itemList.Where(i => i.position / LockerRow == row).ToList()) { old.RemoveFromContainer(); old.Remove(); }
            int failed = 0;
            foreach (var d in kit.Wear) if (!PutInto(locker, d, row * LockerRow + d.Slot)) failed++;
            foreach (var d in kit.Belt) if (!PutInto(locker, d, row * LockerRow + LockerWear + d.Slot)) failed++;
            return "Kit \"" + name + "\" in row " + (row + 1) + " of " + rows + "." + (failed > 0 ? " <color=#ff5555>" + failed + " items did not fit.</color>" : "");
        }

        // a locker kit in a box: one item after the other into the free slots, hotbar first, no gaps
        private string FillBoxKit(ItemContainer box, Container3 kit, string name)
        {
            var items = kit.Belt.OrderBy(d => d.Slot).Concat(kit.Wear.OrderBy(d => d.Slot)).ToList();
            int put = 0, free;
            foreach (var d in items) if ((free = Free(box, box.capacity)) >= 0 && PutInto(box, d, free)) put++;
            if (put == 0) return "<color=#ff5555>Box is full.</color>";
            return "Kit \"" + name + "\" put in." + (put < items.Count ? " <color=#ff5555>" + (items.Count - put) + " of " + items.Count + " items did not fit.</color>" : "");
        }

        // what is in the box stays; the same slot as in the saved box if it is free, else the next free one
        private string FillBox(ItemContainer box, List<ItemData> items, string name)
        {
            int put = 0;
            foreach (var d in items)
            {
                int slot = d.Slot < box.capacity && box.GetSlot(d.Slot) == null ? d.Slot : Free(box, box.capacity);
                if (slot < 0) break;
                if (PutInto(box, d, slot)) put++;
            }
            if (put == 0) return "<color=#ff5555>" + (Free(box, box.capacity) < 0 ? "Box is full." : "This container does not take these items.") + "</color>";
            return "\"" + name + "\": " + put + " stacks put in." + (put < items.Count ? " <color=#ff5555>" + (items.Count - put) + " did not fit.</color>" : "");
        }

        private string FillStacks(BasePlayer player, string numbers, ItemContainer box)
        {
            var parts = numbers.Split('x');
            int slot, stacks;
            if (parts.Length != 2 || !int.TryParse(parts[0], out slot) || !int.TryParse(parts[1], out stacks)) return "/easybox fill <slot 1-6> <stacks>";
            var item = player.inventory.containerBelt.GetSlot(slot - 1);
            if (item == null || IsTool(item.name)) return "<color=#ff5555>Put the item into hotbar slot " + slot + " first.</color>";
            var one = Capture(item);
            one.Amount = Math.Max(1, box.maxStackSize > 0 ? Math.Min(item.info.stackable, box.maxStackSize) : item.info.stackable);
            int put = 0, free;
            while (put < stacks && (free = Free(box, box.capacity)) >= 0 && PutInto(box, one, free)) put++;
            bool full = Free(box, box.capacity) < 0;
            if (put == 0) return "<color=#ff5555>" + (full ? "Box is full." : "This container does not take this item.") + "</color>";
            return put + " x " + one.Amount + " " + item.info.displayName.english + " put in." + (full ? " Box is full." : "");
        }

        private bool PutInto(ItemContainer container, ItemData d, int slot)
        {
            var item = Build(d);
            if (item == null) return false;
            if (item.MoveToContainer(container, slot, false)) return true;
            if (!item.IsBackpack() || container.GetSlot(slot) != null) { item.Remove(); return false; }
            item.position = slot;                // the game refuses a filled backpack by its volume
            item.SetParent(container);
            return true;
        }

        // ---------- symmetry: what the player changes in a box or locker happens in its symmetric copies too ----------

        private class Looted
        {
            public BaseEntity Box;
            public List<BaseEntity> Twins;
            public string[] Before;                      // content per slot when it was opened
        }

        private readonly Dictionary<ulong, Looted> _looted = new Dictionary<ulong, Looted>();

        private static ItemContainer InventoryOf(BaseEntity e) => e == null || e.IsDestroyed || e is WeaponRack ? null : (e as IItemContainerEntity)?.inventory;

        private static string SlotText(ItemContainer c, int slot)
        {
            var item = c.GetSlot(slot);
            return item == null ? "" : JsonConvert.SerializeObject(Capture(item));
        }

        private static string[] Slots(ItemContainer c) => Enumerable.Range(0, c.capacity).Select(i => SlotText(c, i)).ToArray();

        private void OnLootEntity(BasePlayer player, BaseEntity entity)
        {
            if (player == null || InventoryOf(entity) == null) return;   // TwinsOf checks the rights
            var twins = AdminChatCommands?.Call("TwinsOf", player, entity) as List<BaseEntity>;
            if (twins != null && twins.Count > 0) _looted[player.userID] = new Looted { Box = entity, Twins = twins, Before = Slots(InventoryOf(entity)) };
        }

        private void OnPlayerLootEnd(PlayerLoot loot)
        {
            var player = loot != null ? loot.baseEntity : null;
            Looted l;
            if (player == null || !_looted.TryGetValue(player.userID, out l)) return;
            _looted.Remove(player.userID);
            int n = MirrorChanges(l);
            if (n > 0) SendReply(player, "Symmetry: same in " + n + (n == 1 ? " other." : " others."));
        }

        // only the slots that changed; a slot where a copy holds something else is left alone
        private int MirrorChanges(Looted l)
        {
            var box = InventoryOf(l.Box);
            if (box == null) return 0;
            var now = Slots(box);
            int touched = 0;
            foreach (var twin in l.Twins)
            {
                var to = InventoryOf(twin);
                if (to == null) continue;
                bool changed = false;
                for (int i = 0; i < now.Length && i < to.capacity; i++)
                {
                    if (now[i] == l.Before[i]) continue;
                    var old = to.GetSlot(i);
                    if (old != null && SlotText(to, i) != l.Before[i]) continue;
                    if (old != null) { old.RemoveFromContainer(); old.Remove(); }
                    if (now[i] != "") PutInto(to, Capture(box.GetSlot(i)), i);
                    changed = true;
                }
                if (changed) touched++;
            }
            return touched;
        }

        // RCON: saves a kit and a box with a throwaway bot and fills others with them
        [ConsoleCommand("loadout.easytest")]
        private void CmdEasyTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            const ulong id = 9312;
            var problems = new List<string>();
            Action<bool, string> check = (ok, text) => { if (!ok) problems.Add(text); };
            var spawned = new List<BaseEntity>();
            try
            {
                var at = new UnityEngine.Vector3(0f, 760f, -200f);
                Func<string, int, BaseEntity> spawn = (item, x) =>
                {
                    var e = GameManager.server.CreateEntity(ItemManager.FindItemDefinition(item).GetComponent<ItemModDeployable>().entityPrefab.resourcePath, at + UnityEngine.Vector3.right * x);
                    e.enableSaving = false;
                    e.Spawn();
                    spawned.Add(e);
                    return e;
                };
                var bot = (BasePlayer)GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at);
                bot.enableSaving = false;
                bot.userID = id;
                bot.UserIDString = id.ToString();
                bot.Spawn();
                spawned.Add(bot);
                bot.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);
                var inv = bot.inventory;
                inv.Strip();
                Action<string, int, ItemContainer, int> give = (item, amount, to, slot) => check(ItemManager.CreateByName(item, amount).MoveToContainer(to, slot), "test item " + item);
                Func<string, Item> tool = name => inv.containerBelt.itemList.Concat(inv.containerMain.itemList).FirstOrDefault(i => i.name == name);
                give("rifle.ak", 1, inv.containerBelt, 0);
                give("syringe.medical", 2, inv.containerBelt, 3);
                give("metal.facemask", 1, inv.containerWear, 0);
                give("hoodie", 1, inv.containerWear, 2);
                give("largebackpack", 1, inv.containerWear, 7);
                give("ammo.rifle", 50, inv.containerWear.GetSlot(7).contents, 1);
                Easy(bot, true, new[] { "save", "1" });
                Easy(bot, true, new[] { "get", "1" });
                Easy(bot, true, new[] { "save", "2" });   // with the hammer in the hotbar
                check(_data[id].Lockers["2"].Belt.Count == 2, "the hammer is part of the kit");
                var locker = (Locker)spawn("locker", 5);
                int rows = locker.inventory.capacity / LockerRow;
                var hammer = tool(LockerTool + "1");
                check(hammer != null && rows == 3, "no hammer, or " + rows + " rows");
                locker.inventory.AddItem(ItemManager.FindItemDefinition("bandage"), 1);   // one row is taken
                for (int i = 0; i < rows - 1; i++) { string said = UseTool(bot, hammer, locker); check(said.Contains("in row") && !said.Contains("not fit"), said); }
                check(UseTool(bot, hammer, locker).Contains("full"), "a full locker is not refused");
                check(locker.inventory.itemList.Count(i => i.info.shortname == "rifle.ak" && i.position % LockerRow == LockerWear) == rows - 1, "AK is not in the first hotbar slot");
                check(locker.inventory.itemList.Count(i => i.info.shortname == "syringe.medical" && i.amount == 2 && i.position % LockerRow == LockerWear + 3) == rows - 1, "syringes are not in slot 4");
                check(locker.inventory.itemList.Count(i => i.info.shortname == "largebackpack" && i.position % LockerRow == 7 && i.contents.GetSlot(1)?.amount == 50) == rows - 1, "backpack or its content is missing");

                // nextrow: one hit replaces exactly this row, the hit after that fills empty rows again
                Easy(bot, true, new[] { "nextrow", "4" });
                check(!_nextRow.ContainsKey(id), "row 4 is accepted");
                Easy(bot, true, new[] { "nextrow", "2" });
                give("wood", 77, locker.inventory, LockerRow + LockerWear + 5);
                var others = locker.inventory.itemList.Where(i => i.position / LockerRow != 1).ToList();
                bot.UpdateActiveItem(hammer.uid);
                OnHammerHit(bot, new HitInfo { HitEntity = locker });
                check(locker.inventory.GetSlot(LockerRow + LockerWear)?.info.shortname == "rifle.ak" && locker.inventory.GetSlot(LockerRow + LockerWear + 5) == null, "nextrow does not replace row 2");
                check(others.All(i => i.parent == locker.inventory) && locker.inventory.itemList.Count(i => i.position / LockerRow != 1) == others.Count, "nextrow touches the other rows");
                check(!_nextRow.ContainsKey(id), "nextrow stays after the hit");
                check(UseTool(bot, hammer, locker).Contains("full"), "after nextrow a full locker is not refused");

                // the same hammer on a box: the free slots one after the other, around what is there, the last kit as far as it fits
                var kitBox = (StorageContainer)spawn("box.wooden.large", 30);
                give("wood", 10, kitBox.inventory, 2);
                int space = kitBox.inventory.capacity - 1;
                for (int i = 0; i < space / 5; i++) { string said = UseTool(bot, hammer, kitBox); check(said.Contains("put in") && !said.Contains("not fit"), "box: " + said); }
                check(kitBox.inventory.itemList.Count == 1 + space / 5 * 5 && Free(kitBox.inventory, kitBox.inventory.capacity) == (space % 5 == 0 ? -1 : 1 + space / 5 * 5), "the kits leave gaps in the box");
                if (space % 5 > 0) check(UseTool(bot, hammer, kitBox).Contains("not fit"), "a kit that does not fit is not reported");
                check(UseTool(bot, hammer, kitBox).Contains("full") && kitBox.inventory.itemList.Count == space + 1, "the box is not filled up");
                check(kitBox.inventory.GetSlot(0)?.info.shortname == "rifle.ak" && kitBox.inventory.GetSlot(1)?.amount == 2 && kitBox.inventory.GetSlot(2)?.amount == 10 && kitBox.inventory.GetSlot(5)?.contents?.GetSlot(1)?.amount == 50 && kitBox.inventory.GetSlot(6)?.info.shortname == "rifle.ak", "wrong order in the box");

                var from = (StorageContainer)spawn("box.wooden.large", 10);
                give("ammo.rocket.basic", 3, from.inventory, 0);
                give("ammo.rocket.basic", 3, from.inventory, 20);
                Easy(bot, false, new[] { "save", "rockets" });
                check(UseTool(bot, tool(BoxSaveTool + "rockets"), locker).StartsWith("Hit a box"), "a locker is saved as a box");
                UseTool(bot, tool(BoxSaveTool + "rockets"), from);
                check(tool(BoxSaveTool + "rockets") == null, "the save hammer stays");
                Easy(bot, false, new[] { "get", "rockets" });
                var big = (StorageContainer)spawn("box.wooden.large", 15);
                var small = (StorageContainer)spawn("box.wooden", 20);
                give("wood", 10, big.inventory, 0);
                UseTool(bot, tool(BoxTool + "rockets"), big);
                UseTool(bot, tool(BoxTool + "rockets"), small);
                check(big.inventory.GetSlot(0).amount == 10 && big.inventory.GetSlot(1)?.amount == 3 && big.inventory.GetSlot(20)?.amount == 3, "the box is not filled as saved");
                check(small.inventory.itemList.Count == 2, "the small box has " + small.inventory.itemList.Count + " stacks");
                for (int i = 0; i < 20; i++) UseTool(bot, tool(BoxTool + "rockets"), small);
                check(UseTool(bot, tool(BoxTool + "rockets"), small).Contains("full"), "a full box is not refused");

                // fill: full stacks of a hotbar item, a given number or until the box is full
                inv.Strip();
                give("wood", 3, inv.containerBelt, 1);
                give("rifle.ak", 1, inv.containerBelt, 2);
                foreach (var bad in new[] { new[] { "fill", "7", "1" }, new[] { "fill", "0", "1" }, new[] { "fill", "2", "0" }, new[] { "fill", "2" } }) Easy(bot, false, bad);
                check(!inv.containerBelt.itemList.Any(i => IsTool(i.name)), "fill accepts wrong numbers");
                var store = (StorageContainer)spawn("box.wooden.large", 35);
                give("stones", 5, store.inventory, 0);
                int wood = ItemManager.FindItemDefinition("wood").stackable, room = store.inventory.capacity;
                Easy(bot, false, new[] { "fill", "2", "3" });
                UseTool(bot, tool(BoxFillTool + "2 x 3"), store);
                check(store.inventory.itemList.Count == 4 && store.inventory.itemList.Count(i => i.info.shortname == "wood" && i.amount == wood) == 3, "fill 3: " + store.inventory.itemList.Count + " stacks in the box");
                Easy(bot, false, new[] { "fill", "3", "1000" });
                check(inv.containerBelt.itemList.Count(i => IsTool(i.name)) == 1, "more than one fill hammer");
                UseTool(bot, tool(BoxFillTool + "3 x 1000"), store);
                check(store.inventory.itemList.Count == room && store.inventory.itemList.Count(i => i.info.shortname == "rifle.ak") == room - 4 && store.inventory.GetSlot(0).amount == 5, "fill 1000 does not fill the box");
                check(UseTool(bot, tool(BoxFillTool + "3 x 1000"), store).Contains("full") && inv.containerBelt.GetSlot(1)?.amount == 3, "a full box is not refused, or the hotbar changed");
                inv.containerBelt.GetSlot(2).Remove();
                inv.containerBelt.GetSlot(2)?.RemoveFromContainer();
                ItemManager.DoRemoves();
                check(UseTool(bot, tool(BoxFillTool + "3 x 1000"), big).Contains("Put the item"), "an empty hotbar slot is not reported");

                // clearbox: boxes only, and only the one that is hit
                Easy(bot, false, new[] { "clearbox" });
                int others2 = big.inventory.itemList.Count, inLocker = locker.inventory.itemList.Count;
                check(UseTool(bot, tool(BoxClearTool), store).Contains("emptied") && store.inventory.itemList.Count == 0, "clearbox leaves " + store.inventory.itemList.Count + " stacks");
                UseTool(bot, tool(BoxClearTool), locker);
                check(locker.inventory.itemList.Count == inLocker && big.inventory.itemList.Count == others2, "clearbox empties something else");
                var cupboard = (StorageContainer)spawn("cupboard.tool", 40);
                give("wood", 10, cupboard.inventory, 0);
                UseTool(bot, tool(BoxClearTool), cupboard);
                check(cupboard.inventory.itemList.Count == 1, "clearbox empties a tool cupboard");

                var twin = (StorageContainer)spawn("box.wooden.large", 25);
                give("stones", 5, twin.inventory, 2);
                give("wood", 7, twin.inventory, 20);
                give("ammo.rocket.basic", 3, twin.inventory, 0);
                var l = new Looted { Box = from, Twins = new List<BaseEntity> { twin }, Before = Slots(from.inventory) };
                foreach (var i in from.inventory.itemList.ToList()) { i.RemoveFromContainer(); i.Remove(); }   // slots 0 and 20 emptied
                give("scrap", 9, from.inventory, 1);
                give("scrap", 8, from.inventory, 2);
                check(MirrorChanges(l) == 1 && twin.inventory.GetSlot(0) == null && twin.inventory.GetSlot(1)?.amount == 9, "changes do not reach the symmetric box");
                check(twin.inventory.GetSlot(2)?.amount == 5 && twin.inventory.GetSlot(20)?.amount == 7, "the symmetric box loses its own items");
            }
            catch (Exception e) { problems.Add(e.ToString()); }
            finally
            {
                _data.Remove(id);
                SaveData();
                foreach (var e in spawned) if (e != null && !e.IsDestroyed)
                {
                    (e as StorageContainer)?.inventory?.Clear();   // nothing drops
                    (e as BasePlayer)?.inventory.Strip();
                    e.Kill();
                }
            }
            Puts("easytest: " + (problems.Count == 0 ? "PASS" : "FAIL\n" + string.Join("\n", problems)));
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
            Main = Capture(player.inventory.containerMain).Where(d => d.Slot < 24).ToList(),      // after that come hidden helpers: lobby ammo, craft stock
            Belt = Capture(player.inventory.containerBelt),
            Wear = Capture(player.inventory.containerWear)
        };

        // ---------- for the Lobby plugin: everybody comes back to a build room with what they had there last ----------

        private const string BuildFile = "Loadout_Build", BuildSet = "#build";      // BuildSet: an older version kept them between the loadouts
        private Dictionary<ulong, Container3> _build;

        private Dictionary<ulong, Container3> Build()
        {
            if (_build != null) return _build;
            try { _build = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, Container3>>(BuildFile); }
            catch (Exception e) { PrintWarning("Could not read the build inventories, starting empty: " + e.Message); }
            return _build = _build ?? new Dictionary<ulong, Container3>();
        }

        // for the self tests of the lobby
        private void ForgetTester(ulong id)
        {
            if (_data.Remove(id)) SaveData();
            if (Build().Remove(id)) Interface.Oxide.DataFileSystem.WriteObject(BuildFile, _build);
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
            PlayerLoadouts mine;
            if (!Build().TryGetValue(player.userID, out set) && !(_data.TryGetValue(player.userID, out mine) && mine.Sets.TryGetValue(BuildSet, out set))) return false;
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
