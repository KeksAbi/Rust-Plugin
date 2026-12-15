using System.Collections.Generic;
using System.Linq;
using Oxide.Core;
using Oxide.Game.Rust.Cui;
using UnityEngine;
using Random = UnityEngine.Random;

namespace Oxide.Plugins
{
    [Info("Lobby Targets", "Alex", "1.0.0")]
    [Description("Aim training in the lobby: armoured targets that never die and camouflaged runners that do")]
    public class LobbyTargets : RustPlugin
    {
        // ---------- knobs ----------

        private const int RunnersPerSector = 5;
        private const float MinRange = 26f, MaxRange = 78f;     // runners stay between platform and ridge
        private const float StepTime = 0.1f;
        private const float RespawnDelay = 3f;
        private const float CorpseTime = 4f;
        private const float WakeRange = 150f;                   // nobody this close: the runners rest
        private const float ImmortalHealth = 100000f;
        private const string PlayerPrefab = "assets/prefabs/player/player.prefab";
        private const string HitUi = "LobbyTargets.Hit";

        // ---------- outfits: item or item:skin ----------

        private class Outfit
        {
            public string Name, Items;
            public Outfit(string name, string items) { Name = name; Items = items; }
        }

        private static readonly Outfit
            ForestMetal = new Outfit("Forest Raiders Metall", "metal.facemask:2551475709 metal.plate.torso:2551474093 roadsign.kilt:2570237224 roadsign.gloves:2575539874 hoodie:2563940111 pants:2563935722 shoes.boots:2575506021"),
            ForestRoad = new Outfit("Forest Raiders Roadsign", "coffeecan.helmet:2570227850 roadsign.jacket:2570233552 roadsign.kilt:2570237224 roadsign.gloves:2575539874 hoodie:2563940111 pants:2563935722 shoes.boots:2575506021"),
            ForestCamo = new Outfit("Elite Forest Camo", "coffeecan.helmet:2570227850 metal.plate.torso:794169855 hoodie:2131784896 pants:2131787171 shoes.boots:2575506021"),
            Ghillie = new Outfit("Ghillie", "coffeecan.helmet:2570227850 jacket:3023836945 pants:2131787171 roadsign.gloves:2575539874 shoes.boots:2575506021"),
            WhiteMetal = new Outfit("Whiteout Metall", "metal.facemask:2432948498 metal.plate.torso:2432947351 roadsign.kilt:2469019097 roadsign.gloves:2469031994 hoodie:2416648557 pants:2416647256 shoes.boots:2752873720"),
            WhiteRoad = new Outfit("Whiteout Roadsign", "coffeecan.helmet:2503956851 roadsign.jacket:2503955663 roadsign.kilt:2469019097 roadsign.gloves:2469031994 hoodie:2416648557 pants:2416647256 shoes.boots:2752873720"),
            SnowWarrior = new Outfit("Snow Warrior", "coffeecan.helmet:2503956851 hoodie:2138199381 pants:2138201022 shoes.boots:1100926907"),
            ArcticWolf = new Outfit("Arctic Wolf", "metal.facemask:2432948498 hoodie:1100931254 pants:1100930207 burlap.gloves:1100928373 shoes.boots:1100926907"),
            DesertMetal = new Outfit("Desert Raiders Metall", "metal.facemask:2475428991 metal.plate.torso:2475407123 roadsign.kilt:2496523983 roadsign.gloves:2510097681 hoodie:2503910428 pants:2503903214 shoes.boots:2510093391"),
            DesertRoad = new Outfit("Desert Raiders Roadsign", "coffeecan.helmet:2496517898 roadsign.jacket:2496520042 roadsign.kilt:2496523983 roadsign.gloves:2510097681 hoodie:2503910428 pants:2503903214 shoes.boots:2510093391"),
            DesertBeast = new Outfit("Desert Beast", "metal.facemask:3116010495 metal.plate.torso:3116009206 hoodie:3144139260 pants:3144138363 shoes.boots:2510093391"),
            DesertPatrol = new Outfit("Desert Patrol", "coffeecan.helmet:938020581 roadsign.jacket:934926427 roadsign.kilt:934937654 hoodie:889718910 pants:889714798 shoes.boots:2510093391"),
            NavalMetal = new Outfit("Naval Camo Metall", "metal.facemask:3686303538 metal.plate.torso:3686301009 roadsign.kilt:3672608559 roadsign.gloves:3706512087 hoodie:3616396073 pants:3616396704 shoes.boots:3706510652"),
            NavalRoad = new Outfit("Naval Camo Roadsign", "coffeecan.helmet:3672554246 roadsign.jacket:3672557338 roadsign.kilt:3672608559 roadsign.gloves:3706512087 hoodie:3616396073 pants:3616396704 shoes.boots:3706510652"),
            Hazmat = new Outfit("Hazmat", "hazmatsuit");

        // by sector: 0 north forest, 1 east desert, 2 south jungle, 3 west snow (same order as MapForge.LobbySector);
        // every sector always has at least one Hazmat runner, see SpawnRunner
        private static readonly Outfit[][] RunnerOutfits =
        {
            new[] { ForestMetal, ForestRoad, ForestCamo, Ghillie, Hazmat },
            new[] { DesertMetal, DesertRoad, DesertBeast, DesertPatrol, Hazmat },
            new[] { ForestRoad, Ghillie, NavalRoad, ForestCamo, Hazmat },
            new[] { WhiteMetal, WhiteRoad, SnowWarrior, ArcticWolf, Hazmat },
        };

        // the standing targets, in the order LobbyWorld lists them: every armour tier, then the camo sets
        private static readonly Outfit[] DummyOutfits =
        {
            new Outfit("Ohne Rüstung", "pants shoes.boots"),
            new Outfit("Holz", "wood.armor.helmet wood.armor.jacket wood.armor.pants hoodie shoes.boots"),
            new Outfit("Roadsign", "coffeecan.helmet roadsign.jacket roadsign.kilt roadsign.gloves hoodie pants shoes.boots"),
            new Outfit("Metall", "metal.facemask metal.plate.torso roadsign.kilt tactical.gloves hoodie pants shoes.boots"),
            new Outfit("Hazmat", "hazmatsuit"),
            new Outfit("Heavy Plate", "heavy.plate.helmet heavy.plate.jacket heavy.plate.pants"),
            DesertMetal, ForestMetal, DesertRoad, ForestRoad, DesertBeast, ForestCamo,
            WhiteMetal, NavalMetal, WhiteRoad, NavalRoad, SnowWarrior, Ghillie,
        };

        private static readonly string[] Guns = { "rifle.ak", "rifle.lr300", "smg.mp5", "rifle.bolt", "smg.thompson", "rifle.semiauto" };

        // ---------- state ----------

        private class WorldFile { public float[] LobbyCenter; public List<float[]> Dummies; }

        private class Target
        {
            public BasePlayer Body;
            public bool Runner;
            public int Sector;
            public Vector3 Dir;
            public float Speed, Until;
            public bool Strafe, Pending;      // Pending: a hit waits for its damage number
            public float HealthBefore;
            public BasePlayer Shooter;
            public bool Head;
        }

        private readonly Dictionary<BasePlayer, Target> _targets = new Dictionary<BasePlayer, Target>();
        private Vector3 _center;
        private bool _ready;
        private uint _nextId = 1000;
        private int _ground, _blocking;
        private float _testUntil;      // lobbytargets.test lets the runners run without a player

        // ---------- lifecycle ----------

        private void OnServerInitialized()
        {
            _ground = LayerMask.GetMask("Terrain", "World", "Construction");
            _blocking = LayerMask.GetMask("World", "Construction", "Deployed", "Tree", "Default");
            SpawnAll();
            timer.Every(StepTime, Step);
        }

        private void OnLobbyWorldBuilt() => SpawnAll();

        private void Unload()
        {
            KillAll();
            foreach (var p in BasePlayer.activePlayerList) CuiHelper.DestroyUi(p, HitUi);
        }

        private void KillAll()
        {
            foreach (var body in _targets.Keys.ToList()) if (body != null && !body.IsDestroyed) body.Kill();
            _targets.Clear();
        }

        private void SpawnAll()
        {
            KillAll();
            _ready = false;
            var world = Interface.Oxide.DataFileSystem.ReadObject<WorldFile>("LobbyWorld_Arenas");
            if (world == null || world.LobbyCenter == null || world.Dummies == null) { Puts("No lobby yet: run lobbyworld.build."); return; }
            _center = new Vector3(world.LobbyCenter[0], world.LobbyCenter[1], world.LobbyCenter[2]);
            for (int i = 0; i < world.Dummies.Count; i++)
            {
                var d = world.Dummies[i];
                SpawnBody(new Vector3(d[0], d[1] - 0.1f, d[2]), d[3], DummyOutfits[i % DummyOutfits.Length], false, 0);
            }
            for (int s = 0; s < RunnerOutfits.Length; s++)
            for (int n = 0; n < RunnersPerSector; n++) SpawnRunner(s);
            _ready = true;
            Puts(_targets.Count(t => !t.Value.Runner) + " standing targets, " + _targets.Count(t => t.Value.Runner) + " runners.");
        }

        private void SpawnRunner(int sector)
        {
            for (int tries = 0; tries < 60; tries++)
            {
                float angle = (sector * 90f + Random.Range(-38f, 38f)) * Mathf.Deg2Rad, r = Random.Range(MinRange, MaxRange);
                Vector3 pos;
                if (!Ground(_center + new Vector3(Mathf.Sin(angle) * r, 0f, Mathf.Cos(angle) * r), 40f, out pos) || Physics.CheckCapsule(pos + Vector3.up * 0.7f, pos + Vector3.up * 1.6f, 0.5f, _blocking)) continue;
                bool hazmatAlive = _targets.Values.Any(t => t.Runner && t.Sector == sector && t.Body != null && !t.Body.IsDead() && t.Body.displayName == Hazmat.Name);
                var outfit = hazmatAlive ? RunnerOutfits[sector][Random.Range(0, RunnerOutfits[sector].Length)] : Hazmat;
                SpawnBody(pos, Random.Range(0f, 360f), outfit, true, sector);
                return;
            }
        }

        private void SpawnBody(Vector3 pos, float yaw, Outfit outfit, bool runner, int sector)
        {
            var body = GameManager.server.CreateEntity(PlayerPrefab, pos, Quaternion.identity) as BasePlayer;
            if (body == null) return;
            body.enableSaving = false;
            body.userID = ++_nextId;                 // below 10,000,000 the game treats it as a bot
            body.UserIDString = _nextId.ToString();
            body.displayName = outfit.Name;
            body.viewAngles = new Vector3(0f, yaw, 0f);
            body.Spawn();
            body.inventory.Strip();
            foreach (var entry in outfit.Items.Split(' '))
            {
                var parts = entry.Split(':');
                var item = ItemManager.CreateByName(parts[0], 1, parts.Length > 1 ? ulong.Parse(parts[1]) : 0UL);
                if (item != null && !item.MoveToContainer(body.inventory.containerWear)) item.Remove();
            }
            if (runner)
            {
                var gun = ItemManager.CreateByName(Guns[Random.Range(0, Guns.Length)], 1);
                if (gun != null && gun.MoveToContainer(body.inventory.containerBelt, 0)) body.UpdateActiveItem(gun.uid);
            }
            body.UpdateProtectionFromClothing();
            float health = runner ? 100f : ImmortalHealth;
            body.InitializeHealth(health, health);
            body.modelState.onground = true;
            body.SendNetworkUpdateImmediate();
            _targets[body] = new Target { Body = body, Runner = runner, Sector = sector };
        }

        // ---------- running ----------

        private bool Ground(Vector3 at, float reach, out Vector3 pos)
        {
            RaycastHit hit;
            bool ok = Physics.Raycast(at + Vector3.up * reach, Vector3.down, out hit, reach * 2f, _ground, QueryTriggerInteraction.Ignore) && hit.normal.y > 0.65f;
            pos = hit.point;
            return ok;
        }

        private void Step()
        {
            float now = Time.realtimeSinceStartup;
            if (!_ready || (now > _testUntil && !BasePlayer.activePlayerList.Any(p => Vector3.Distance(p.transform.position, _center) < WakeRange))) return;
            foreach (var t in _targets.Values)
            {
                if (!t.Runner || t.Body == null || t.Body.IsDestroyed || t.Body.IsDead()) continue;
                if (now >= t.Until) Decide(t, now);
                if (t.Speed <= 0f) continue;
                Vector3 pos = t.Body.transform.position, next;
                if (!Allowed(t, pos + t.Dir * t.Speed * StepTime) || Physics.SphereCast(pos + Vector3.up, 0.35f, t.Dir, out _, 1f, _blocking, QueryTriggerInteraction.Ignore) ||
                    !Ground(pos + t.Dir * t.Speed * StepTime, 1.6f, out next) || Mathf.Abs(next.y - pos.y) > 1f)
                {
                    if (t.Strafe) t.Dir = -t.Dir; else Decide(t, now, true);
                    continue;
                }
                // strafers face the platform, everyone else looks where they run
                var look = t.Strafe ? _center - next : t.Dir;
                t.Body.viewAngles = new Vector3(0f, Mathf.Atan2(look.x, look.z) * Mathf.Rad2Deg, 0f);
                t.Body.MovePosition(next);
            }
        }

        private bool Allowed(Target t, Vector3 pos)
        {
            float dx = pos.x - _center.x, dz = pos.z - _center.z, r = Mathf.Sqrt(dx * dx + dz * dz);
            if (r < MinRange || r > MaxRange) return false;
            return Mathf.Abs(Mathf.DeltaAngle(Mathf.Atan2(dx, dz) * Mathf.Rad2Deg, t.Sector * 90f)) < 44f;
        }

        private void Decide(Target t, float now, bool blocked = false)
        {
            float roll = Random.value;
            t.Strafe = false;
            bool duck = false;
            if (roll < 0.12f && !blocked) { t.Speed = 0f; duck = Random.value < 0.5f; t.Until = now + Random.Range(0.5f, 1.8f); }
            else if (roll < 0.4f)
            {
                // left-right strafing across the shooter's view
                var side = Vector3.Cross(Vector3.up, t.Body.transform.position - _center);
                side.y = 0f;
                t.Dir = side.normalized * (Random.value < 0.5f ? 1f : -1f);
                t.Strafe = true;
                t.Speed = 2.8f;
                t.Until = now + Random.Range(0.4f, 1.2f);
            }
            else
            {
                // run to a random spot of the own sector
                float angle = (t.Sector * 90f + Random.Range(-40f, 40f)) * Mathf.Deg2Rad, r = Random.Range(MinRange + 2f, MaxRange - 2f);
                var to = _center + new Vector3(Mathf.Sin(angle) * r, 0f, Mathf.Cos(angle) * r) - t.Body.transform.position;
                to.y = 0f;
                t.Dir = to.sqrMagnitude > 1f ? to.normalized : Vector3.forward;
                t.Speed = Random.value < 0.75f ? 5.5f : 2.8f;
                t.Until = now + Mathf.Min(to.magnitude / t.Speed, Random.Range(1.5f, 5f));
            }
            var state = t.Body.modelState;
            state.ducked = duck;
            state.sprinting = t.Speed > 3f;
            state.onground = true;
            t.Body.SendModelState(false);
        }

        // ---------- damage ----------

        private object OnEntityTakeDamage(BasePlayer body, HitInfo info)
        {
            Target t;
            if (body == null || !_targets.TryGetValue(body, out t)) return null;
            var shooter = info?.InitiatorPlayer;
            if (shooter == null || shooter.IsBot) return true;       // only players hurt targets: no falls, no fire
            if (!t.Pending)
            {
                t.Pending = true;
                t.HealthBefore = body.health;
                t.Head = false;
                NextTick(() => Resolve(t));
            }
            t.Shooter = shooter;
            t.Head |= info.isHeadshot;
            return null;
        }

        // after the game has applied armour: show the real damage, make standing targets whole again
        private void Resolve(Target t)
        {
            t.Pending = false;
            bool dead = t.Body == null || t.Body.IsDestroyed || t.Body.IsDead();
            float damage = t.HealthBefore - (dead ? 0f : t.Body.health);
            ShowHit(t.Shooter, damage, t.Head, dead);
            if (dead || t.Runner) return;
            t.Body.health = ImmortalHealth;
            t.Body.metabolism.bleeding.SetValue(0f);
            foreach (var item in t.Body.inventory.containerWear.itemList) if (item.hasCondition) item.condition = item.maxCondition;
        }

        private object CanBeWounded(BasePlayer body, HitInfo info) => body != null && _targets.ContainsKey(body) ? (object)false : null;

        private object CanLootPlayer(BasePlayer body, BasePlayer looter) => body != null && _targets.ContainsKey(body) ? (object)false : null;

        private void OnPlayerDeath(BasePlayer body, HitInfo info)
        {
            Target t;
            if (body == null || !_targets.TryGetValue(body, out t)) return;
            _targets.Remove(body);
            body.inventory.containerBelt.Clear();       // the gun would drop
            timer.Once(0.5f, () => { if (body != null && !body.IsDestroyed) body.Kill(); });
            timer.Once(RespawnDelay, () => { if (_ready) SpawnRunner(t.Sector); });
        }

        private void OnEntitySpawned(PlayerCorpse corpse)
        {
            NextTick(() =>
            {
                if (corpse == null || corpse.IsDestroyed || corpse.playerSteamID == 0 || corpse.playerSteamID >= 10000000) return;
                timer.Once(CorpseTime, () => { if (corpse != null && !corpse.IsDestroyed) corpse.Kill(); });
            });
        }

        private object CanLootEntity(BasePlayer player, LootableCorpse corpse) => corpse != null && corpse.playerSteamID != 0 && corpse.playerSteamID < 10000000 ? (object)false : null;

        // ---------- hit number next to the crosshair ----------

        private readonly Dictionary<ulong, int> _hitShown = new Dictionary<ulong, int>();

        private void ShowHit(BasePlayer player, float damage, bool head, bool kill)
        {
            if (player == null || !player.IsConnected) return;
            int serial;
            _hitShown.TryGetValue(player.userID, out serial);
            _hitShown[player.userID] = ++serial;
            CuiHelper.DestroyUi(player, HitUi);
            string text = Mathf.RoundToInt(damage) + (head ? "  KOPF" : "") + (kill ? "  KILL" : "");
            var ui = new CuiElementContainer();
            ui.Add(new CuiLabel
            {
                Text = { Text = text, FontSize = 20, Font = "robotocondensed-bold.ttf", Align = TextAnchor.MiddleLeft, Color = kill ? "1 0.48 0.1 1" : head ? "1 0.85 0.3 1" : "1 1 1 0.95" },
                RectTransform = { AnchorMin = "0.52 0.51", AnchorMax = "0.7 0.56" },
            }, "Hud", HitUi);
            CuiHelper.AddUi(player, ui);
            timer.Once(0.9f, () => { int now; if (player != null && _hitShown.TryGetValue(player.userID, out now) && now == serial) CuiHelper.DestroyUi(player, HitUi); });
        }

        // RCON self-check: everybody stands on ground, wears the whole outfit and has armour values; run it twice to see the runners move
        [ConsoleCommand("lobbytargets.check")]
        private void CmdCheck(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            foreach (var o in RunnerOutfits.SelectMany(x => x).Concat(DummyOutfits).Distinct())
                foreach (var entry in o.Items.Split(' ')) if (ItemManager.FindItemDefinition(entry.Split(':')[0]) == null) Puts("unknown item " + entry + " in " + o.Name);
            foreach (var t in _targets.Values)
                Puts((t.Runner ? "runner " + t.Sector : "target  ") + " " + t.Body.displayName + " at " + t.Body.transform.position.ToString("F1") + " hp " + t.Body.health + " wear " + t.Body.inventory.containerWear.itemList.Count +
                     " bullet protection " + t.Body.baseProtection.Get(Rust.DamageType.Bullet).ToString("0.00") + " range " + Vector3.Distance(t.Body.transform.position, _center).ToString("0"));
        }

        // RCON: one AK body hit on every standing target and one kill on a runner, to see armour, immortality and respawn work
        [ConsoleCommand("lobbytargets.test")]
        private void CmdTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            foreach (var t in _targets.Values.Where(x => !x.Runner).ToList())
            {
                float before = t.Body.health;
                var hit = new HitInfo(null, t.Body, Rust.DamageType.Bullet, 50f, t.Body.transform.position + Vector3.up) { HitBone = StringPool.Get("spine3") };
                t.Body.ScaleDamage(hit);
                Puts(t.Body.displayName + ": 50 bullet damage becomes " + hit.damageTypes.Total().ToString("0.0") + ", health " + before);
            }
            _testUntil = Time.realtimeSinceStartup + 10f;
            var start = _targets.Values.Where(x => x.Runner).ToDictionary(x => x, x => x.Body.transform.position);
            var far = new Dictionary<Target, float>();
            timer.Repeat(0.5f, 19, () => { foreach (var s in start) if (s.Key.Body != null && !s.Key.Body.IsDestroyed) { float m, now = Vector3.Distance(s.Value, s.Key.Body.transform.position); far.TryGetValue(s.Key, out m); far[s.Key] = Mathf.Max(m, now); } });
            timer.Once(10.5f, () => Puts("runners moved, farthest from start in 10 s: " + string.Join(" ", far.Values.Select(v => v.ToString("0")))));
            var runner = _targets.Values.FirstOrDefault(x => x.Runner);
            if (runner != null) { int count = _targets.Count; runner.Body.Die(); timer.Once(RespawnDelay + 1f, () => Puts("runner killed and replaced: " + (_targets.Count == count) + ", old body gone " + (runner.Body == null || runner.Body.IsDestroyed))); }
        }
    }
}
