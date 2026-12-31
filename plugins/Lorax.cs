using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using Oxide.Core;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Lorax", "Alex", "1.1.0")]
    [Description("/lorax speeds up ore nodes, trees, farming (crops and chickens) and wild animals")]
    public class Lorax : RustPlugin
    {
        private const float DefaultAmount = 50f;
        private const float MaxAmount = 500f;
        private const float MinExtraTick = 1f;        // extra spawn ticks never run more often than this (seconds)
        private const int MaxCropUpdates = 10;        // extra plant updates per crop per second at most
        private const string HarmonyName = "alex.lorax";

        private static readonly string[] Categories = { "nodes", "trees", "farm", "animals" };

        private static Lorax _instance;
        private Harmony _harmony;
        private Dictionary<string, float> _amounts = new Dictionary<string, float>();
        private readonly Dictionary<string, float> _sinceTick = new Dictionary<string, float>();
        private float _cropUpdates;                   // extra plant updates owed, carried between seconds

        // ---------- setup ----------

        private void Init()
        {
            _instance = this;
            try { _amounts = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, float>>(Name); }
            catch (System.Exception e) { PrintWarning("Could not read lorax settings: " + e.Message); }
            if (_amounts == null) _amounts = new Dictionary<string, float>();

            _harmony = new Harmony(HarmonyName);
            _harmony.Patch(AccessTools.Method(typeof(GrowableEntity), "UpdateState"),
                prefix: new HarmonyMethod(typeof(Lorax), nameof(UpdateStatePrefix)));
            _harmony.Patch(AccessTools.Method(typeof(FarmableAnimal), "TickHappiness"),
                prefix: new HarmonyMethod(typeof(Lorax), nameof(TickHappinessPrefix)),
                postfix: new HarmonyMethod(typeof(Lorax), nameof(TickHappinessPostfix)));
        }

        private void OnServerInitialized()
        {
            ApplyFarm();
            timer.Every(1f, ExtraSpawnTick);
            timer.Every(1f, CropTick);
        }

        private void Unload()
        {
            if (_harmony != null) _harmony.UnpatchAll(HarmonyName);
            SetCropGod(false);
            CategoryCache.Clear();
            _instance = null;
        }

        private void SaveData() => Interface.Oxide.DataFileSystem.WriteObject(Name, _amounts);

        private float AmountOf(string category)
        {
            float value;
            return _amounts.TryGetValue(category, out value) ? value : 1f;
        }

        private static bool Active(string category) => _instance != null && _instance.AmountOf(category) > 1f;

        // ---------- command ----------

        [ChatCommand("lorax")]
        private void CmdLorax(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            // on the server's list, also with /admin switched off
            if (!(ServerUsers.Is(player.userID, ServerUsers.UserGroup.Owner) || ServerUsers.Is(player.userID, ServerUsers.UserGroup.Moderator))) { SendReply(player, "Admins only."); return; }
            string what = args.Length > 0 ? args[0].ToLowerInvariant() : "";

            if (what == "" || what == "status") { SendReply(player, StatusText()); return; }
            if (what == "list") { SendReply(player, PopulationList()); return; }
            if (what == "off")
            {
                _amounts.Clear();
                SaveData();
                ApplyFarm();
                SendReply(player, "Lorax off: everything back to normal.");
                return;
            }

            bool all = what == "all";
            if (!all && System.Array.IndexOf(Categories, what) < 0)
            {
                SendReply(player, "Usage: /lorax [nodes|trees|farm|animals|all] (1-" + MaxAmount + ", default " + DefaultAmount + ")\n/lorax off, /lorax status, /lorax list");
                return;
            }
            float amount = DefaultAmount;
            if (args.Length > 1 && (!float.TryParse(args[1].Replace(',', '.'), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out amount) || amount < 1f || amount > MaxAmount))
            {
                SendReply(player, "Amount 1 to " + MaxAmount + ", e.g. /lorax trees 100 (1 = normal)");
                return;
            }

            foreach (var category in all ? Categories : new[] { what })
            {
                if (amount <= 1f) _amounts.Remove(category);
                else _amounts[category] = amount;
            }
            SaveData();
            ApplyFarm();
            SendReply(player, string.Format("Lorax {0}: {1:0.#}x\n{2}", all ? "everything" : what, amount, StatusText()));
        }

        private string StatusText()
        {
            var sb = new StringBuilder("<color=#7ed957>Lorax</color>");
            foreach (var category in Categories)
            {
                float amount = AmountOf(category);
                sb.Append("\n  " + category + ": " + (amount > 1f ? "<color=#ffd966>" + amount.ToString("0.#") + "x</color>" : "normal"));
            }
            return sb.ToString();
        }

        private string PopulationList()
        {
            var sb = new StringBuilder("<color=#7ed957>Spawn populations</color>");
            foreach (var pop in Populations())
                sb.Append("\n  " + pop.name + " -> " + (Category(pop) ?? "-"));
            return sb.ToString();
        }

        // ---------- apply ----------

        private static IEnumerable<SpawnPopulationBase> Populations()
        {
            var handler = SingletonComponent<SpawnHandler>.Instance;
            if (handler == null || handler.AllSpawnPopulations == null) yield break;
            foreach (var pop in handler.AllSpawnPopulations) if (pop != null) yield return pop;
        }

        private static readonly Dictionary<SpawnPopulationBase, string> CategoryCache = new Dictionary<SpawnPopulationBase, string>();

        // sorted by what the population really spawns (ore node, tree, animal); /lorax list shows the result
        private static string Category(SpawnPopulationBase pop)
        {
            string cached;
            if (CategoryCache.TryGetValue(pop, out cached)) return cached;
            string category = null;
            if (pop.Prefabs == null) pop.Initialize();
            if (pop.Prefabs != null)
                foreach (var prefab in pop.Prefabs)
                {
                    var spawnable = prefab != null ? prefab.Component : null;
                    if (spawnable == null) continue;
                    if (spawnable.GetComponent<OreResourceEntity>() != null) category = "nodes";
                    else if (spawnable.GetComponent<TreeEntity>() != null) category = "trees";
                    else if (spawnable.GetComponent<BaseNpc>() != null) category = "animals";
                    if (category != null) break;
                }
            CategoryCache[pop] = category;
            return category;
        }

        // The game spawns RoundToInt(missing x rate) per population tick, and with few players the rate is scaled
        // down, so a handful of missing nodes rounds to 0 and nothing comes back. Lorax refills everything that is
        // missing (up to MaxSpawnsPerTick at once), tick_populations / amount seconds apart.
        private void ExtraSpawnTick()
        {
            var handler = SingletonComponent<SpawnHandler>.Instance;
            if (handler == null || handler.population2distribution == null || !ConVar.Spawn.respawn_populations) return;
            foreach (var category in new[] { "nodes", "trees", "animals" })
            {
                float amount = AmountOf(category);
                if (amount <= 1f) { _sinceTick.Remove(category); continue; }
                float since;
                _sinceTick.TryGetValue(category, out since);
                since += 1f;
                if (since < Mathf.Max(MinExtraTick, ConVar.Spawn.tick_populations / amount)) { _sinceTick[category] = since; continue; }
                _sinceTick[category] = 0f;
                foreach (var pop in Populations())
                {
                    SpawnDistribution distribution;
                    if (Category(pop) != category || !handler.population2distribution.TryGetValue(pop, out distribution)) continue;
                    int missing = pop.GetTargetCount(distribution) - distribution.Count;
                    if (missing > 0) pop.Fill(handler, distribution, Mathf.Min(missing, Mathf.Max(handler.MaxSpawnsPerTick, 1)), false);
                }
            }
        }

        // A crop moves at most one stage per plant update (every server.planttick seconds), so a bigger tick scale
        // alone barely shows. Lorax runs extra updates instead: amount times as many in total.
        private void CropTick()
        {
            if (!Active("farm")) { _cropUpdates = 0f; return; }
            _cropUpdates += (AmountOf("farm") - 1f) / Mathf.Max(ConVar.Server.planttick, 1f);
            int runs = Mathf.Min((int)_cropUpdates, MaxCropUpdates);
            _cropUpdates = Mathf.Min(_cropUpdates - runs, MaxCropUpdates);
            if (runs <= 0) return;
            var crops = new List<GrowableEntity>();
            foreach (var entity in BaseNetworkable.serverEntities)
            {
                var crop = entity as GrowableEntity;
                if (crop != null && !crop.IsDestroyed && crop.State < PlantProperties.State.Ripe) crops.Add(crop);
            }
            foreach (var crop in crops)
                for (int k = 0; k < runs && !crop.IsDestroyed; k++) crop.RunUpdate();
        }

        private void ApplyFarm()
        {
            SetCropGod(Active("farm"));
        }

        // the game's own "god" plant flag: light, water, ground and temperature all count as 100%
        private static void SetCropGod(bool on)
        {
            foreach (var entity in BaseNetworkable.serverEntities)
            {
                var crop = entity as GrowableEntity;
                if (crop != null && !crop.IsDestroyed && crop.god != on) crop.SetGodQuality(on);
            }
        }

        private void OnEntitySpawned(GrowableEntity crop)
        {
            if (crop != null && Active("farm")) NextTick(() => { if (crop != null && !crop.IsDestroyed) crop.SetGodQuality(true); });
        }

        // ---------- patches ----------

        // ripe crops stay ripe instead of moving on to dying while farm is boosted
        private static bool UpdateStatePrefix(GrowableEntity __instance, ref PlantProperties.State __result)
        {
            if (!Active("farm") || __instance.State != PlantProperties.State.Ripe) return true;
            __result = PlantProperties.State.Ripe;
            return false;
        }

        // chickens: every need full and healthy, so egg chance is at its best
        private static void TickHappinessPrefix(FarmableAnimal __instance)
        {
            if (!Active("farm")) return;
            __instance.AnimalHunger = FarmableAnimal.MaxHappinessStat;
            __instance.AnimalThirst = FarmableAnimal.MaxHappinessStat;
            __instance.AnimalLove = FarmableAnimal.MaxHappinessStat;
            __instance.AnimalSunlight = FarmableAnimal.MaxHappinessStat;
            if (__instance.healthFraction < 1f) __instance.SetHealth(__instance.MaxHealth());
        }

        // and the wait for the next egg shrinks by the farm amount
        private static void TickHappinessPostfix(FarmableAnimal __instance)
        {
            if (!Active("farm")) return;
            float amount = _instance.AmountOf("farm");
            float left = __instance.nextEggProduction;
            float cap = __instance.MaximumMinutesBetweenProduction * 60f / amount;
            if (left > cap)
                __instance.nextEggProduction = UnityEngine.Random.Range(__instance.MinimumMinutesBetweenProduction, __instance.MaximumMinutesBetweenProduction) * 60f / amount;
        }
    }
}
