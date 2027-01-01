// Requires: UiKit
using System.Collections.Generic;
using System.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    // Facepunch's server rules forbid handing out skins a player has not bought (facepunch.com/legal/servers, 3c).
    // So this is a repair bench in a menu: every skin goes through Owns() when it is shown, picked and applied. Only /suit does not: it wears our own workshop skin.
    [Info("Skins", "Alex", "1.0.0")]
    [Description("/skins or the button in the inventory: pick one of your own skins per item, everything you get wears it from then on")]
    public class Skins : RustPlugin
    {
        [PluginReference] private Plugin Lobby;

        private const string DataFile = "Skins", ButtonUi = "skins.button";

        private class Skin
        {
            public int Id;                      // Steam inventory definition
            public string Name;
            public ulong Value;                 // what goes on the item
            public ItemDefinition Redirect;     // some skins are items of their own
        }

        private class Wardrobe { public object Items; public float Until; public Dictionary<int, bool> Known = new Dictionary<int, bool>(); }

        private class Tab { public string Key, Label; public ItemCategory[] Categories; }

        private static readonly Tab[] Tabs =
        {
            new Tab { Key = "weapons", Label = "Weapons", Categories = new[] { ItemCategory.Weapon } },
            new Tab { Key = "armor", Label = "Armor", Categories = new[] { ItemCategory.Attire } },
            new Tab { Key = "tools", Label = "Tools", Categories = new[] { ItemCategory.Tool } },
            new Tab { Key = "other", Label = "Other", Categories = new[] { ItemCategory.Construction, ItemCategory.Items, ItemCategory.Misc, ItemCategory.Traps, ItemCategory.Electrical, ItemCategory.Fun } },
        };

        // what people look for first, the rest follows by name
        private static readonly List<string> First = new List<string>
        {
            "rifle.ak", "rifle.lr300", "lmg.m249", "smg.mp5", "smg.thompson", "smg.2", "rifle.semiauto", "rifle.bolt", "pistol.python", "pistol.semiauto", "pistol.revolver", "shotgun.pump", "bow.hunting", "crossbow",
            "metal.facemask", "metal.plate.torso", "roadsign.kilt", "hoodie", "pants", "shoes.boots", "roadsign.jacket", "roadsign.gloves", "coffeecan.helmet", "burlap.gloves", "tshirt", "tshirt.long", "jacket", "mask.bandana", "hat.beenie", "hat.cap",
        };

        private Dictionary<ulong, Dictionary<string, int>> _choice = new Dictionary<ulong, Dictionary<string, int>>();   // player -> item -> skin id
        private readonly Dictionary<string, List<Skin>> _all = new Dictionary<string, List<Skin>>();                     // item -> every skin of it
        private readonly Dictionary<ulong, string> _tab = new Dictionary<ulong, string>(), _item = new Dictionary<ulong, string>();
        private readonly Dictionary<ulong, Wardrobe> _owned = new Dictionary<ulong, Wardrobe>();
        private readonly HashSet<ulong> _waiting = new HashSet<ulong>();      // got items before Steam told us what they own

        // ---------- plugin life ----------

        private void Init() => _choice = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, Dictionary<string, int>>>(DataFile) ?? _choice;

        private void OnServerInitialized()
        {
            foreach (var player in BasePlayer.activePlayerList) ShowButton(player);
            // sorting 6000 skins takes seconds: one item at a time, before anybody opens the menu
            var open = new Queue<ItemDefinition>(ItemManager.itemList.Where(i => i.isRedirectOf == null && !i.hidden));
            Timer warm = null;
            warm = timer.Every(0.1f, () =>
            {
                if (open.Count == 0) { warm?.Destroy(); return; }
                var def = open.Dequeue();
                SkinsOf(def);
                if (!_all.ContainsKey(def.shortname)) open.Enqueue(def);      // Steam is not ready yet
            });
            timer.Every(3f, () =>
            {
                foreach (var id in _waiting.ToList())
                {
                    var player = BasePlayer.FindByID(id);
                    if (player != null && !player.blueprints.steamInventory.IsLoaded) continue;
                    _waiting.Remove(id);
                    if (player != null) Dress(player);
                }
            });
        }

        private void Unload()
        {
            foreach (var player in BasePlayer.activePlayerList) UiKit.Hide(player, ButtonUi);
        }

        private void OnPlayerSleepEnded(BasePlayer player) => ShowButton(player);

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            _waiting.Remove(player.userID);
            _owned.Remove(player.userID);
        }

        private static bool Real(BasePlayer player) => player != null && player.userID > 76561197960265728UL;

        // only visible while the inventory is open: the client draws this layer with it
        private static void ShowButton(BasePlayer player)
        {
            if (!Real(player)) return;
            UiKit.Panel(player, ButtonUi, "Inventory", 0.5f, 0f, 250, 24, 96, 34, false, ui => ui.Primary(ui.Root, 0, 0, 96, 34, "Skins", "skins.ui open", UiKit.Build, "shirt", 14));
        }

        // ---------- which skins exist, which does a player own ----------

        private List<Skin> SkinsOf(ItemDefinition def)
        {
            List<Skin> list;
            if (_all.TryGetValue(def.shortname, out list)) return list;
            list = new List<Skin>();
            foreach (var s in def.skins)
            {
                var item = s.invItem as ItemSkin;
                string name = s.invItem != null && s.invItem.displayName != null && !string.IsNullOrEmpty(s.invItem.displayName.english) ? s.invItem.displayName.english : s.name;
                list.Add(new Skin { Id = s.id, Name = name, Value = item != null && item.Redirect != null ? 0UL : (ulong)s.id, Redirect = item?.Redirect });
            }
            var workshop = def.skins2;
            if (workshop != null)
                foreach (var s in workshop)
                    if (s.WorkshopDownload != 0 && list.All(x => x.Id != s.DefinitionId)) list.Add(new Skin { Id = s.DefinitionId, Name = s.Name, Value = s.WorkshopDownload });
            // Steam sends its catalogue a while after the start; until then the answer is not final
            if (workshop != null) _all[def.shortname] = list;
            return list;
        }

        // the answers are kept for a minute, or until Steam sends a new list
        private bool Owns(BasePlayer player, Skin skin)
        {
            var steam = player.blueprints.steamInventory;
            Wardrobe w;
            if (!_owned.TryGetValue(player.userID, out w) || w.Items != (object)steam.Items || Time.realtimeSinceStartup > w.Until)
                _owned[player.userID] = w = new Wardrobe { Items = steam.Items, Until = Time.realtimeSinceStartup + 60f };
            bool owns;
            if (w.Known.TryGetValue(skin.Id, out owns)) return owns;
            // the game's own check, except for admins and developers: it would unlock everything for them
            owns = player.AllSkinsUnlocked ? steam.Items != null && steam.Items.Any(i => i.DefinitionId == skin.Id) : player.blueprints.CheckSkinOwnership(skin.Id, player);
            return w.Known[skin.Id] = owns;
        }

        private List<Skin> Owned(BasePlayer player, ItemDefinition def) => SkinsOf(def).Where(s => Owns(player, s)).OrderBy(s => s.Name).ToList();

        private static ItemDefinition Base(ItemDefinition def) => def.isRedirectOf != null ? def.isRedirectOf : def;

        private int ChoiceOf(BasePlayer player, string item)
        {
            Dictionary<string, int> mine;
            int id;
            return _choice.TryGetValue(player.userID, out mine) && mine.TryGetValue(item, out id) ? id : 0;
        }

        // ---------- putting skins on ----------

        // everything that lands in the inventory passes here: kits, crafting, loot, pickups
        private void OnItemAddedToContainer(ItemContainer container, Item item)
        {
            var player = container.playerOwner;
            if (item != null && Real(player) && _choice.ContainsKey(player.userID)) Apply(player, item);
        }

        private const string CraftStock = "craft stock";        // AdminChatCommands.StockMark: the hidden ingredients of builders

        private void Apply(BasePlayer player, Item item)
        {
            if (_suited.Contains(item.uid.Value)) { WearSuit(item); return; }
            if (item.skin != 0 && SuitSkins.ContainsValue(item.skin)) return;        // the suit from a saved inventory
            var def = Base(item.info);
            int id = ChoiceOf(player, def.shortname);
            if (id == 0) return;
            var skin = SkinsOf(def).FirstOrDefault(s => s.Id == id);
            if (skin == null || !Owns(player, skin))
            {
                if (!player.blueprints.steamInventory.IsLoaded) _waiting.Add(player.userID);
                return;
            }
            Wear(item, skin.Redirect ?? def, skin.Value);
        }

        private void Wear(Item item, ItemDefinition target, ulong skin)
        {
            if (item.text == CraftStock) return;      // swapped it would miss in the stock, which put in a new one every 2 seconds
            if (item.info == target)
            {
                if (item.skin == skin) return;
                item.skin = skin;
                item.MarkDirty();
                var held = item.GetHeldEntity();
                if (held == null) return;
                held.skinID = skin;
                held.SendNetworkUpdate();
                return;
            }
            // another item: wait until whoever gave it has finished loading it
            NextTick(() => Swap(item, target, skin));
        }

        // the same item as another one, like the repair bench does it: condition, magazine, attachments and place stay
        private static Item Swap(Item item, ItemDefinition target, ulong skin)
        {
            var container = item.parent;
            if (container == null || item.info == target || item.amount <= 0) return null;
            int slot = item.position;
            var fresh = ItemManager.Create(target, item.amount, skin);
            if (fresh == null) return null;
            var plates = target.GetComponent<ItemModContainerArmorSlot>();
            if (plates != null && item.contents != null) plates.CreateAtCapacity(item.contents.capacity, fresh);
            if (item.contents != null && fresh.contents != null)
                foreach (var part in item.contents.itemList.ToList())
                {
                    int at = part.position;
                    part.RemoveFromContainer();
                    if (!part.MoveToContainer(fresh.contents, at, false) && !part.MoveToContainer(fresh.contents)) part.Remove();
                }
            fresh.maxCondition = item.maxCondition;
            fresh.condition = item.condition;
            var gun = item.GetHeldEntity() as BaseProjectile;
            var copy = fresh.GetHeldEntity() as BaseProjectile;
            if (gun != null && copy != null)
            {
                copy.primaryMagazine.capacity = gun.primaryMagazine.capacity;
                copy.primaryMagazine.ammoType = gun.primaryMagazine.ammoType;
                copy.primaryMagazine.contents = gun.primaryMagazine.contents;
                copy.SendNetworkUpdateImmediate();
            }
            var owner = container.playerOwner;
            item.RemoveFromContainer();
            item.Remove();
            if (!fresh.MoveToContainer(container, slot, false))
            {
                if (owner != null) owner.GiveItem(fresh);
                else fresh.Remove();
            }
            return fresh;
        }

        private static IEnumerable<Item> Carried(BasePlayer player)
        {
            var inv = player.inventory;
            foreach (var item in inv.containerBelt.itemList.Concat(inv.containerWear.itemList).Concat(inv.containerMain.itemList).ToList())
            {
                yield return item;
                if (item.info.shortname.Contains("backpack") && item.contents != null) foreach (var inside in item.contents.itemList.ToList()) yield return inside;
            }
        }

        private void Dress(BasePlayer player) { foreach (var item in Carried(player)) Apply(player, item); }

        private void Pick(BasePlayer player, ItemDefinition def, int id)
        {
            var skin = SkinsOf(def).FirstOrDefault(s => s.Id == id);
            if (id != 0 && (skin == null || !Owns(player, skin))) return;
            Dictionary<string, int> mine;
            if (!_choice.TryGetValue(player.userID, out mine)) _choice[player.userID] = mine = new Dictionary<string, int>();
            if (id == 0) mine.Remove(def.shortname); else mine[def.shortname] = id;
            Interface.Oxide.DataFileSystem.WriteObject(DataFile, _choice);
            foreach (var item in Carried(player)) if (Base(item.info) == def) Wear(item, skin?.Redirect ?? def, skin?.Value ?? 0UL);
        }

        // ---------- /suit: the whole team in burlap shirt and trousers, santa hat and moustache ----------

        // no two of them share a body slot
        private static readonly string[] Outfit = { "movembermoustache", "santahat", "burlap.shirt", "burlap.trousers" };
        // Our own suit from the workshop. Everybody may wear it: it is not for sale, so the rule about bought skins does not cover it.
        // Should Facepunch ever accept and sell it, these two have to go through Owns() like all others
        private static readonly Dictionary<string, ulong> SuitSkins = new Dictionary<string, ulong> { { "burlap.shirt", 3867675177 }, { "burlap.trousers", 3867675776 } };
        // clothes from /suit: the /skin choice stays off them. Forgotten on a reload, then the choice returns once the item is moved
        private readonly HashSet<ulong> _suited = new HashSet<ulong>();
        private const int MainSlots = 24;       // the slots after these are hidden: craft stock and ammo

        [ChatCommand("suit")]
        private void CmdSuit(BasePlayer player, string command, string[] args)
        {
            var team = player.Team != null ? player.Team.members.Select(BasePlayer.FindByID).Where(p => p != null).ToList() : new List<BasePlayer> { player };
            int dressed = 0;
            foreach (var p in team)
            {
                if (p.IsDead() || Lobby?.Call("InFight", p) is true) continue;      // nobody loses his armor in a match
                if (!Suit(p)) continue;
                dressed++;
                if (p != player) p.ChatMessage(UiKit.Plain(player.displayName) + " has put your team in suits. Your other clothes are in your inventory.");
            }
            SendReply(player, dressed == 0 ? "Not in a match or while dead." : dressed + " of " + team.Count + (team.Count == 1 ? " player" : " players") + " in a suit.");
        }

        // Lobby: the standard clothes on a build plot, only for who wears nothing of his own
        private void SuitUp(BasePlayer player)
        {
            if (player.inventory.containerWear.itemList.All(i => i.info.shortname.Contains("backpack"))) Suit(player);
        }

        private bool Suit(BasePlayer player)
        {
            var inv = player.inventory;
            foreach (var item in inv.containerWear.itemList.ToList())
            {
                if (Outfit.Contains(item.info.shortname) || item.info.shortname.Contains("backpack")) continue;       // a full backpack fits nowhere else
                int slot = Enumerable.Range(0, MainSlots).Where(i => inv.containerMain.GetSlot(i) == null).DefaultIfEmpty(-1).First();
                if (slot < 0 || !item.MoveToContainer(inv.containerMain, slot, false)) item.Drop(player.GetDropPosition(), player.GetDropVelocity());
            }
            bool all = true;
            foreach (var name in Outfit)
            {
                var def = ItemManager.FindItemDefinition(name);
                var item = inv.containerWear.itemList.FirstOrDefault(i => i.info == def) ?? (def == null ? null : ItemManager.Create(def, 1));
                if (item == null) { all = false; continue; }
                _suited.Add(item.uid.Value);        // before it moves: that is when the choice would go on
                if (item.parent == null && !item.MoveToContainer(inv.containerWear)) { _suited.Remove(item.uid.Value); item.Remove(); all = false; continue; }
                WearSuit(item);
            }
            return all;
        }

        private void WearSuit(Item item)
        {
            ulong id;
            SuitSkins.TryGetValue(item.info.shortname, out id);
            Wear(item, item.info, id);
        }

        // ---------- menu ----------

        [ChatCommand("skins")]
        private void CmdSkins(BasePlayer player, string command, string[] args) => Open(player);

        [ChatCommand("skin")]
        private void CmdSkin(BasePlayer player, string command, string[] args) => Open(player);

        [ConsoleCommand("skins.ui")]
        private void CmdUi(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null) return;
            switch (arg.GetString(0))
            {
                case "open": _item.Remove(player.userID); break;
                case "tab": _tab[player.userID] = arg.GetString(1); _item.Remove(player.userID); break;
                case "item": if (ItemManager.FindItemDefinition(arg.GetString(1)) != null) _item[player.userID] = arg.GetString(1); break;
                case "pick":
                    string name;
                    var def = _item.TryGetValue(player.userID, out name) ? ItemManager.FindItemDefinition(name) : null;
                    if (def != null) Pick(player, def, arg.GetInt(1));
                    break;
            }
            Open(player);
        }

        private void Open(BasePlayer player)
        {
            string name;
            var def = _item.TryGetValue(player.userID, out name) ? ItemManager.FindItemDefinition(name) : null;
            if (def != null) { var owned = Owned(player, def); UiKit.Show(player, "skins-" + name, "skins", ui => DrawItem(ui, player, def, owned)); return; }
            string key;
            if (!_tab.TryGetValue(player.userID, out key) || Tabs.All(t => t.Key != key)) key = Tabs[0].Key;
            var tab = Tabs.First(t => t.Key == key);
            var items = ItemManager.itemList.Where(i => tab.Categories.Contains(i.category) && i.isRedirectOf == null && !i.hidden && SkinsOf(i).Count > 0)
                .Select(i => new KeyValuePair<ItemDefinition, int>(i, SkinsOf(i).Count(s => Owns(player, s)))).ToList();
            UiKit.Show(player, "skins-tab-" + key, "skins", ui => DrawItems(ui, player, tab, items));
        }

        private const float CardW = 144f, CardH = 138f, Gap = 14f, View = 442f;

        private void DrawItems(UiKit.Ui ui, BasePlayer player, Tab tab, List<KeyValuePair<ItemDefinition, int>> items)
        {
            bool loaded = player.blueprints.steamInventory.IsLoaded;
            ui.Header("Skins", loaded ? "Pick an item, then one of your skins. It stays on everything you get." : "Steam has not sent your skins yet, try again in a moment.");
            ui.Segments(ui.Root, 592, 20, 380, 32, Tabs.Select(t => new[] { t.Key, t.Label }).ToList(), tab.Key, "skins.ui tab");
            // items with skins to choose from come first
            var sorted = items.OrderBy(i => i.Value > 0 ? 0 : 1).ThenBy(i => { int n = First.IndexOf(i.Key.shortname); return n < 0 ? 999 : n; }).ThenBy(i => i.Key.displayName.english).ToList();
            string list = ui.Scroll(28, 80, 960, View, (sorted.Count + 5) / 6 * (CardH + Gap) - Gap);
            for (int i = 0; i < sorted.Count; i++)
            {
                var def = sorted[i].Key;
                int owned = sorted[i].Value, id = ChoiceOf(player, def.shortname);
                var skin = id == 0 ? null : SkinsOf(def).FirstOrDefault(s => s.Id == id);
                Tile(ui, list, i, def, skin, def.displayName.english, owned > 0 ? owned + (owned == 1 ? " skin" : " skins") : "No skins", owned > 0, false, "skins.ui item " + def.shortname);
            }
        }

        private void DrawItem(UiKit.Ui ui, BasePlayer player, ItemDefinition def, List<Skin> owned)
        {
            int chosen = ChoiceOf(player, def.shortname);
            ui.Header(def.displayName.english, owned.Count > 0 ? "Saved: every " + def.displayName.english + " you get wears it, in matches too." : "You do not own a skin for this item. Skins come from the Rust item store or the Steam market.", "skins.ui open");
            string list = ui.Scroll(28, 80, 960, View, (owned.Count + 6) / 6 * (CardH + Gap) - Gap);
            Tile(ui, list, 0, def, null, "Default", "No skin", true, chosen == 0, "skins.ui pick 0");
            for (int i = 0; i < owned.Count; i++)
                Tile(ui, list, i + 1, def, owned[i], owned[i].Name, "", true, owned[i].Id == chosen, "skins.ui pick " + owned[i].Id);
        }

        private static void Tile(UiKit.Ui ui, string list, int i, ItemDefinition def, Skin skin, string name, string detail, bool active, bool on, string command)
        {
            string box = ui.Box(list, i % 6 * (CardW + Gap), i / 6 * (CardH + Gap), CardW, CardH, ui.Step(i / 2));
            string card = ui.CardTap(box, 0, 0, CardW, CardH, command);
            ui.Item(card, skin?.Redirect != null ? skin.Redirect.shortname : def.shortname, 34, 10, 76, skin?.Value ?? 0UL);
            ui.Text(card, 8, 90, CardW - 16, 20, name.Length > 22 ? name.Substring(0, 21) + "…" : name, 12, active ? ui.T.Text : ui.T.Muted, TextAnchor.MiddleCenter, UiKit.Strong);
            if (on) ui.Text(card, 8, 110, CardW - 16, 18, "Selected", 11, UiKit.Ink(UiKit.Build), TextAnchor.MiddleCenter, UiKit.Strong);
            else if (detail != "") ui.Text(card, 8, 110, CardW - 16, 18, detail, 11, active ? ui.T.Muted : ui.T.Faint, TextAnchor.MiddleCenter);
            if (on) ui.Outline(card, 0, 0, CardW, CardH, UiKit.Build, 16, 2);
        }

        // ---------- checks ----------

        private void OnUiPreview(BasePlayer bot, System.Action<string> snap)
        {
            Open(bot);
            snap("skins-items");
            var ak = ItemManager.FindItemDefinition("rifle.ak");
            var some = SkinsOf(ak).Take(15).ToList();
            if (some.Count > 2) _choice[bot.userID] = new Dictionary<string, int> { { "rifle.ak", some[2].Id } };
            UiKit.Show(bot, "skins-rifle.ak", "skins", ui => DrawItem(ui, bot, ak, some));
            snap("skins-ak");
            UiKit.Close(bot);
            _choice.Remove(bot.userID);
            _owned.Remove(bot.userID);
            _tab.Remove(bot.userID);
        }

        // RCON: how many skins the server knows, and does a swapped gun keep its ammo, attachment and condition?
        [ConsoleCommand("skins.check")]
        private void CmdCheck(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var problems = new List<string>();
            foreach (var tab in Tabs)
            {
                var items = ItemManager.itemList.Where(i => tab.Categories.Contains(i.category) && i.isRedirectOf == null && !i.hidden && SkinsOf(i).Count > 0).ToList();
                Puts(tab.Label + ": " + items.Count + " items, " + items.Sum(i => SkinsOf(i).Count) + " skins, " + items.Sum(i => SkinsOf(i).Count(s => s.Redirect != null)) + " of them items of their own");
                if (items.Count == 0) problems.Add("nothing in " + tab.Label);
            }
            Puts("catalogue took " + watch.ElapsedMilliseconds + " ms");
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", Vector3.up * 500f) as BasePlayer;
            if (bot == null) return;
            bot.enableSaving = false;
            bot.userID = 997;
            bot.UserIDString = "997";
            bot.Spawn();
            if (ItemManager.itemList.Any(i => SkinsOf(i).Any(s => !UnlockedForAll(s) && Owns(bot, s)))) problems.Add("a stranger without Steam items owns skins");
            foreach (var name in new[] { "rifle.ak", "metal.facemask" })
            {
                var def = ItemManager.FindItemDefinition(name);
                var normal = SkinsOf(def).FirstOrDefault(s => s.Redirect == null);
                var other = SkinsOf(def).FirstOrDefault(s => s.Redirect != null);
                var item = ItemManager.Create(def, 1);
                var gun = item.GetHeldEntity() as BaseProjectile;
                if (gun != null)
                {
                    gun.primaryMagazine.contents = 13;
                    var sight = ItemManager.CreateByName("weapon.mod.holosight", 1);
                    if (!sight.MoveToContainer(item.contents)) problems.Add("no sight on " + name);
                }
                item.condition = item.maxCondition * 0.5f;
                bot.inventory.Strip();
                item.MoveToContainer(bot.inventory.containerMain, 3);
                if (normal != null) { Wear(item, def, normal.Value); if (item.skin != normal.Value) problems.Add(name + " did not take its skin"); }
                if (other == null) { Puts(name + " has no skin that is an item of its own"); continue; }
                var fresh = Swap(item, other.Redirect, 0UL);
                var copy = fresh?.GetHeldEntity() as BaseProjectile;
                if (fresh == null || fresh.parent != bot.inventory.containerMain || fresh.position != 3) problems.Add(name + " lost its place");
                else if (Mathf.Abs(fresh.conditionNormalized - 0.5f) > 0.02f) problems.Add(name + " lost its condition");
                else if (gun != null && (copy == null || copy.primaryMagazine.contents != 13 || fresh.contents.itemList.Count != 1)) problems.Add(name + " lost ammo or sight");
                else Puts(name + " became " + fresh.info.shortname + " and kept everything");
                if (fresh != null) { var back = Swap(fresh, def, 0UL); if (back == null || back.info != def) problems.Add(name + " does not change back"); }
            }
            bot.inventory.Strip();
            var hoodie = ItemManager.CreateByName("hoodie", 1);
            hoodie.MoveToContainer(bot.inventory.containerWear);
            bool suited = Suit(bot) && Suit(bot);        // the second time nothing changes
            var worn = bot.inventory.containerWear.itemList.Select(i => i.info.shortname).OrderBy(x => x).ToList();
            if (!suited || !worn.SequenceEqual(Outfit.OrderBy(x => x))) problems.Add("/suit: wears " + string.Join(" ", worn));
            if (hoodie.parent != bot.inventory.containerMain) problems.Add("/suit loses the other clothes");
            // everybody wears our suit, and a /skin choice never gets on top
            foreach (var pair in SuitSkins)
            {
                var choice = SkinsOf(ItemManager.FindItemDefinition(pair.Key)).FirstOrDefault(s => s.Redirect == null);
                if (choice == null) { problems.Add("/suit: no skin to choose for " + pair.Key); continue; }
                _choice[997] = new Dictionary<string, int> { { pair.Key, choice.Id } };
                _owned[997] = new Wardrobe { Items = bot.blueprints.steamInventory.Items, Until = Time.realtimeSinceStartup + 60f, Known = { [choice.Id] = true } };
                bot.inventory.Strip();
                Suit(bot);
                Dress(bot);
                var item = bot.inventory.containerWear.itemList.FirstOrDefault(i => i.info.shortname == pair.Key);
                if (item == null || item.skin != pair.Value) problems.Add("/suit: " + pair.Key + " has skin " + item?.skin + " instead of " + pair.Value);
                else Puts("/suit: " + pair.Key + " wears " + item.skin);
            }
            // on a build plot: dressed when he wears nothing, own clothes stay
            bot.inventory.Strip();
            SuitUp(bot);
            if (bot.inventory.containerWear.itemList.Count != Outfit.Length) problems.Add("no suit on a build plot");
            bot.inventory.Strip();
            ItemManager.CreateByName("hoodie", 1).MoveToContainer(bot.inventory.containerWear);
            SuitUp(bot);
            if (bot.inventory.containerWear.itemList.Count != 1) problems.Add("the suit replaces own clothes on a build plot");
            _choice.Remove(997);
            _waiting.Remove(997);
            bot.inventory.Strip();
            bot.Kill();
            _owned.Remove(997);
            foreach (var player in BasePlayer.activePlayerList)
                Puts("player " + player.net.connection.authLevel + (player.AllSkinsUnlocked ? " (game unlocks all)" : "") + ": Steam inventory " + (player.blueprints.steamInventory.IsLoaded ? player.blueprints.steamInventory.Items.Length + " items" : "not loaded") + ", usable skins " + ItemManager.itemList.Where(i => i.isRedirectOf == null).Sum(i => SkinsOf(i).Count(s => Owns(player, s))));
            Puts("check: " + (problems.Count == 0 ? "no problems" : string.Join("; ", problems)));
        }

        private static bool UnlockedForAll(Skin skin)
        {
            var item = ItemSkinDirectory.FindByInventoryDefinitionId(skin.Id).invItem;
            var own = item as ItemSkin;
            return (own != null && own.UnlockedByDefault) || (item != null && item.DlcItem != null && item.DlcItem.bypassLicenseCheck);
        }
    }
}
