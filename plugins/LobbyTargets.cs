// Requires: UiKit
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Network;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;
using Random = UnityEngine.Random;

namespace Oxide.Plugins
{
    [Info("Lobby Targets", "Alex", "1.3.0")]
    [Description("Aim training in the lobby: armoured targets that never die and camouflaged runners that do")]
    public class LobbyTargets : RustPlugin
    {
        // ---------- knobs ----------

        private const int RunnersPerSector = 5;
        private const int PeekersPerSector = 2;                 // bots that hide behind a cover and peek out of it
        private static readonly string[] CoverPrefabs = { "barricade.cover.wood", "barricade.stone", "wall.external.high.wood" };
        private const float MinRange = 26f, MaxRange = 78f;     // runners stay between platform and ridge
        private const float StepTime = 0.1f;
        private const int SpawnsPerStep = 2;                    // a new solo set appears over about 2 seconds
        private const float RespawnDelay = 3f;
        private const float CorpseTime = 4f;
        private const float WakeRange = 150f;                   // nobody this close: the runners rest
        private const float ImmortalHealth = 100000f;
        private const string PlayerPrefab = "assets/prefabs/player/player.prefab";
        private const float StatsWindow = 300f;                // the panel counts the last 5 minutes
        private const float StatsRange = 110f;                 // and shows only in the lobby
        private const string StatsUi = "LobbyTargets.Stats";

        // ---------- outfits: item or item:skin ----------

        private class Outfit
        {
            public string Name, Items;
            public Outfit(string name, string items) { Name = name; Items = items; }
        }

        private static readonly Outfit
            ForestMetal = new Outfit("Forest Raiders Metal", "metal.facemask:2551475709 metal.plate.torso:2551474093 roadsign.kilt:2570237224 roadsign.gloves:2575539874 hoodie:2563940111 pants:2563935722 shoes.boots:2575506021"),
            ForestRoad = new Outfit("Forest Raiders Roadsign", "coffeecan.helmet:2570227850 roadsign.jacket:2570233552 roadsign.kilt:2570237224 roadsign.gloves:2575539874 hoodie:2563940111 pants:2563935722 shoes.boots:2575506021"),
            ForestCamo = new Outfit("Elite Forest Camo", "coffeecan.helmet:2570227850 metal.plate.torso:794169855 hoodie:2131784896 pants:2131787171 shoes.boots:2575506021"),
            Ghillie = new Outfit("Ghillie", "coffeecan.helmet:2570227850 jacket:3023836945 pants:2131787171 roadsign.gloves:2575539874 shoes.boots:2575506021"),
            WhiteMetal = new Outfit("Whiteout Metal", "metal.facemask:2432948498 metal.plate.torso:2432947351 roadsign.kilt:2469019097 roadsign.gloves:2469031994 hoodie:2416648557 pants:2416647256 shoes.boots:2752873720"),
            WhiteRoad = new Outfit("Whiteout Roadsign", "coffeecan.helmet:2503956851 roadsign.jacket:2503955663 roadsign.kilt:2469019097 roadsign.gloves:2469031994 hoodie:2416648557 pants:2416647256 shoes.boots:2752873720"),
            SnowWarrior = new Outfit("Snow Warrior", "coffeecan.helmet:2503956851 hoodie:2138199381 pants:2138201022 shoes.boots:1100926907"),
            ArcticWolf = new Outfit("Arctic Wolf", "metal.facemask:2432948498 hoodie:1100931254 pants:1100930207 burlap.gloves:1100928373 shoes.boots:1100926907"),
            DesertMetal = new Outfit("Desert Raiders Metal", "metal.facemask:2475428991 metal.plate.torso:2475407123 roadsign.kilt:2496523983 roadsign.gloves:2510097681 hoodie:2503910428 pants:2503903214 shoes.boots:2510093391"),
            DesertRoad = new Outfit("Desert Raiders Roadsign", "coffeecan.helmet:2496517898 roadsign.jacket:2496520042 roadsign.kilt:2496523983 roadsign.gloves:2510097681 hoodie:2503910428 pants:2503903214 shoes.boots:2510093391"),
            DesertBeast = new Outfit("Desert Beast", "metal.facemask:3116010495 metal.plate.torso:3116009206 hoodie:3144139260 pants:3144138363 shoes.boots:2510093391"),
            DesertPatrol = new Outfit("Desert Patrol", "coffeecan.helmet:938020581 roadsign.jacket:934926427 roadsign.kilt:934937654 hoodie:889718910 pants:889714798 shoes.boots:2510093391"),
            NavalMetal = new Outfit("Naval Camo Metal", "metal.facemask:3686303538 metal.plate.torso:3686301009 roadsign.kilt:3672608559 roadsign.gloves:3706512087 hoodie:3616396073 pants:3616396704 shoes.boots:3706510652"),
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
            new Outfit("No armor", "pants shoes.boots"),
            new Outfit("Wood", "wood.armor.helmet wood.armor.jacket wood.armor.pants hoodie shoes.boots"),
            new Outfit("Roadsign", "coffeecan.helmet roadsign.jacket roadsign.kilt roadsign.gloves hoodie pants shoes.boots"),
            new Outfit("Metal", "metal.facemask metal.plate.torso roadsign.kilt tactical.gloves hoodie pants shoes.boots"),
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
            public Instance In;
            public bool Runner;
            public int Sector;
            public Vector3 Dir;
            public float Speed, Until;
            public bool Strafe, Pending;      // Pending: hit, gets healed next frame
            public bool BackForth;            // runner: a quick step back, then the same forward
            public bool Peek;                 // peeker: lives behind one cover
            public Vector3 Home, Side, Out;   // peeker: spot behind the cover, along the cover, away from the platform
            public int Phase;                 // peeker: 0 hidden, 1 out, 2 holding, 3 back, 4 jumping
            public Vector3 Goal;
            public float PhaseStart;
        }

        // one full set of targets: the shared one (owner 0) and one for every solo player
        private class Instance
        {
            public ulong Owner;
            public readonly List<Target> Targets = new List<Target>();
            public readonly List<BaseEntity> Dead = new List<BaseEntity>();                 // bodies and corpses on their way out
            public readonly Queue<System.Action> Spawns = new Queue<System.Action>();       // still to come, a few per step
        }

        [PluginReference] private Plugin Lobby;

        private readonly Dictionary<ulong, Instance> _instances = new Dictionary<ulong, Instance>();
        private readonly Dictionary<BasePlayer, Target> _targets = new Dictionary<BasePlayer, Target>();   // of all instances
        private List<float[]> _spots = new List<float[]>();      // standing targets: x, y, z, yaw
        private List<BaseEntity> _covers = new List<BaseEntity>();
        private Vector3 _center;
        private bool _ready;
        private uint _nextId = 1000;
        private int _ground, _blocking;
        private float _testUntil;      // lobbytargets.test lets the runners run without a player

        // ---------- lifecycle ----------

        private void Init() => Unsubscribe(nameof(CanNetworkTo));     // runs for every entity sent to every player: only while somebody is solo

        private void OnServerInitialized()
        {
            _ground = LayerMask.GetMask("Terrain", "World", "Construction");
            _blocking = LayerMask.GetMask("World", "Construction", "Deployed", "Tree", "Default");
            SpawnAll();
            var solo = Lobby?.Call("SoloPlayers") as List<ulong>;      // this plugin was reloaded under them
            if (solo != null) foreach (var id in solo) { var p = BasePlayer.FindByID(id); if (p != null) SoloStart(p); }
            timer.Every(StepTime, Step);
            timer.Every(0.5f, StatsTick);
        }

        private void OnLobbyWorldBuilt() => SpawnAll();

        private void Unload()
        {
            foreach (var id in _solo.ToList()) SoloEnd(id);
            KillAll();
            foreach (var p in BasePlayer.activePlayerList) UiKit.Hide(p, StatsUi);
        }

        private void KillAll()
        {
            foreach (var owner in _instances.Keys.ToList()) KillInstance(owner);
        }

        private void KillInstance(ulong owner)
        {
            Instance inst;
            if (!_instances.TryGetValue(owner, out inst)) return;
            _instances.Remove(owner);
            foreach (var t in inst.Targets) { _targets.Remove(t.Body); inst.Dead.Add(t.Body); }
            foreach (var e in inst.Dead) if (e != null && !e.IsDestroyed) e.Kill();
            foreach (var id in _botOwner.Where(x => x.Value == owner).Select(x => x.Key).ToList()) _botOwner.Remove(id);
        }

        private void SpawnAll()
        {
            KillAll();
            _ready = false;
            var world = Interface.Oxide.DataFileSystem.ReadObject<WorldFile>("LobbyWorld_Arenas");
            if (world == null || world.LobbyCenter == null || world.Dummies == null) { Puts("No lobby yet: run lobbyworld.build."); return; }
            _center = new Vector3(world.LobbyCenter[0], world.LobbyCenter[1], world.LobbyCenter[2]);
            _spots = world.Dummies;
            var found = new List<BaseEntity>();
            Vis.Entities(_center, MaxRange + 10f, found);
            _covers = found.Where(e => e != null && !e.IsDestroyed && CoverPrefabs.Contains(e.ShortPrefabName)).Distinct().ToList();
            _ready = true;
            var shared = AddInstance(0);
            while (shared.Spawns.Count > 0) shared.Spawns.Dequeue()();
            foreach (var id in _solo) AddInstance(id);
            Puts(shared.Targets.Count(t => !t.Runner) + " standing targets, " + shared.Targets.Count(t => t.Runner) + " runners.");
        }

        private Instance AddInstance(ulong owner)
        {
            var inst = _instances[owner] = new Instance { Owner = owner };
            for (int i = 0; i < _spots.Count; i++)
            {
                var d = _spots[i];
                var outfit = DummyOutfits[i % DummyOutfits.Length];
                inst.Spawns.Enqueue(() => SpawnBody(inst, new Vector3(d[0], d[1] - 0.1f, d[2]), d[3], outfit, false, 0));
            }
            for (int s = 0; s < RunnerOutfits.Length; s++)
            {
                int sector = s;
                for (int n = 0; n < RunnersPerSector; n++) inst.Spawns.Enqueue(() => SpawnRunner(inst, sector));
                // two bots per sector behind the covers LobbyWorld put around the platform; the covers belong to everybody
                foreach (var cover in _covers.Where(c => c != null && !c.IsDestroyed && InSector(c.transform.position, sector)).OrderBy(c => Random.value).Take(PeekersPerSector))
                {
                    var at = cover.transform.position;
                    inst.Spawns.Enqueue(() => SpawnPeeker(inst, sector, at));
                }
            }
            return inst;
        }

        private void SpawnRunner(Instance inst, int sector)
        {
            for (int tries = 0; tries < 60; tries++)
            {
                float angle = (sector * 90f + Random.Range(-38f, 38f)) * Mathf.Deg2Rad, r = Random.Range(MinRange, MaxRange);
                Vector3 pos;
                if (!Ground(_center + new Vector3(Mathf.Sin(angle) * r, 0f, Mathf.Cos(angle) * r), 40f, out pos) || Physics.CheckCapsule(pos + Vector3.up * 0.7f, pos + Vector3.up * 1.6f, 0.5f, _blocking)) continue;
                SpawnBody(inst, pos, Random.Range(0f, 360f), PickOutfit(inst, sector), true, sector);
                return;
            }
        }

        private static Outfit PickOutfit(Instance inst, int sector)
        {
            bool hazmatAlive = inst.Targets.Any(t => t.Runner && t.Sector == sector && t.Body != null && !t.Body.IsDead() && t.Body.displayName == Hazmat.Name);
            return hazmatAlive ? RunnerOutfits[sector][Random.Range(0, RunnerOutfits[sector].Length)] : Hazmat;
        }

        private bool InSector(Vector3 pos, int sector)
        {
            float dx = pos.x - _center.x, dz = pos.z - _center.z;
            return Mathf.Abs(Mathf.DeltaAngle(Mathf.Atan2(dx, dz) * Mathf.Rad2Deg, sector * 90f)) < 44f;
        }

        private void SpawnPeeker(Instance inst, int sector, Vector3 cover)
        {
            var away = cover - _center;
            away.y = 0f;
            away.Normalize();
            Vector3 home;
            if (!Ground(cover + away * 1.2f, 6f, out home)) return;
            var t = SpawnBody(inst, home, Mathf.Atan2(-away.x, -away.z) * Mathf.Rad2Deg, PickOutfit(inst, sector), true, sector);
            if (t == null) return;
            t.Peek = true;
            t.Home = home;
            t.Out = away;
            t.Side = Vector3.Cross(Vector3.up, away).normalized;
            t.Until = Time.realtimeSinceStartup + Random.Range(0.5f, 3f);
        }

        private Target SpawnBody(Instance inst, Vector3 pos, float yaw, Outfit outfit, bool runner, int sector)
        {
            var body = GameManager.server.CreateEntity(PlayerPrefab, pos, Quaternion.identity) as BasePlayer;
            if (body == null) return null;
            body.enableSaving = false;
            body.userID = ++_nextId;                 // below 10,000,000 the game treats it as a bot
            body.UserIDString = _nextId.ToString();
            body.displayName = outfit.Name;
            body.viewAngles = new Vector3(0f, yaw, 0f);
            _botOwner[_nextId] = inst.Owner;         // before the spawn: that already sends it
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
            var target = new Target { Body = body, In = inst, Runner = runner, Sector = sector };
            _targets[body] = target;
            inst.Targets.Add(target);
            return target;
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
            if (!_ready) return;
            foreach (var inst in _instances.Values.ToList()) StepInstance(inst, now);
        }

        private void StepInstance(Instance inst, float now)
        {
            if (now > _testUntil && !BasePlayer.activePlayerList.Any(p => ViewOf(p) == inst.Owner && Vector3.Distance(p.transform.position, _center) < WakeRange))
            {
                foreach (var t in inst.Targets) if (t.Body != null && !t.Body.IsDestroyed && !t.Body.limitNetworking) t.Body.limitNetworking = true;
                return;
            }
            for (int i = 0; i < SpawnsPerStep && inst.Spawns.Count > 0; i++) inst.Spawns.Dequeue()();
            // whoever comes back gets the bots one by one: all of them with their skins in one go freezes the game
            // ponytail: for the first arrival only, the bots are already out while someone else is in the lobby
            var hidden = inst.Targets.FirstOrDefault(t => t.Body != null && !t.Body.IsDestroyed && t.Body.limitNetworking);
            if (hidden != null) hidden.Body.limitNetworking = false;
            foreach (var t in inst.Targets)
            {
                if (!t.Runner || t.Body == null || t.Body.IsDestroyed || t.Body.IsDead()) continue;
                if (t.Peek) { PeekStep(t, now); continue; }
                if (now >= t.Until && t.BackForth) { t.BackForth = false; t.Dir = -t.Dir; t.Until = now + Random.Range(0.25f, 0.4f); }
                else if (now >= t.Until) Decide(t, now);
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

        // a peeker hides behind its cover, then steps out to one side, jumps behind it or backs out diagonally,
        // and goes back into hiding; it always faces the platform
        private void PeekStep(Target t, float now)
        {
            var body = t.Body;
            var pos = body.transform.position;
            if (t.Phase == 4)
            {
                float f = (now - t.PhaseStart) / 0.6f;
                bool landed = f >= 1f;
                body.MovePosition(t.Home + Vector3.up * (landed ? 0f : 4.4f * f * (1f - f)));
                if (landed) Duck(t, now); else SetState(body, false, false);
                return;
            }
            if (t.Phase == 0 || t.Phase == 2)
            {
                if (now < t.Until) return;
                if (t.Phase == 2) { t.Phase = 3; t.Goal = t.Home; return; }
                float roll = Random.value;
                t.PhaseStart = now;
                if (roll < 0.5f) { t.Goal = t.Home + t.Side * (Random.value < 0.5f ? 2.2f : -2.2f); t.Speed = Random.Range(4f, 6f); t.Phase = 1; }
                else if (roll < 0.75f) { t.Phase = 4; SetState(body, false, false); }
                else { t.Goal = t.Home + (t.Side * (Random.value < 0.5f ? 1f : -1f) + t.Out).normalized * 2.4f; t.Speed = 6.5f; t.Phase = 1; }
                return;
            }
            // phases 1 and 3: walk to the goal, facing the platform
            var to = t.Goal - pos;
            to.y = 0f;
            float stepLen = t.Speed * StepTime;
            Vector3 next;
            if (to.magnitude <= stepLen || !Ground(pos + to.normalized * stepLen, 1.6f, out next))
            {
                Vector3 end;
                if (Ground(new Vector3(t.Goal.x, pos.y, t.Goal.z), 1.6f, out end)) body.MovePosition(end);
                if (t.Phase == 1) { t.Phase = 2; t.Until = now + Random.Range(0.25f, 0.9f); }
                else Duck(t, now);
                return;
            }
            var look = _center - next;
            body.viewAngles = new Vector3(0f, Mathf.Atan2(look.x, look.z) * Mathf.Rad2Deg, 0f);
            body.MovePosition(next);
        }

        private static void Duck(Target t, float now)
        {
            t.Phase = 0;
            t.Until = now + Random.Range(1.5f, 4f);
            SetState(t.Body, Random.value < 0.4f, true);
        }

        private static void SetState(BasePlayer body, bool ducked, bool onGround)
        {
            var state = body.modelState;
            state.ducked = ducked;
            state.sprinting = false;
            state.onground = onGround;
            body.SendModelState(false);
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
            t.BackForth = false;
            bool duck = false;
            if (roll < 0.12f && !blocked) { t.Speed = 0f; duck = Random.value < 0.5f; t.Until = now + Random.Range(0.5f, 1.8f); }
            else if (roll < 0.2f && !blocked)
            {
                // a fast step back, away from the platform, then straight forward again (Step turns it round)
                var back = t.Body.transform.position - _center;
                back.y = 0f;
                t.Dir = back.normalized;
                t.Strafe = true;            // keeps facing the platform while it moves
                t.BackForth = true;
                t.Speed = 5.5f;
                t.Until = now + Random.Range(0.25f, 0.4f);
            }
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
            if (ViewOf(shooter) != t.In.Owner) return true;          // splash, melee or a trap from outside his own set
            StatsOf(shooter).Hit(info.ProjectileID, info.isHeadshot);
            if (!t.Runner && !t.Pending)
            {
                t.Pending = true;
                NextTick(() => Restore(t));
            }
            return null;
        }

        // standing targets are whole again after every hit
        private void Restore(Target t)
        {
            t.Pending = false;
            if (t.Body == null || t.Body.IsDestroyed) return;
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
            t.In.Targets.Remove(t);
            t.In.Dead.RemoveAll(e => e == null || e.IsDestroyed);
            t.In.Dead.Add(body);
            body.inventory.containerBelt.Clear();       // the gun would drop
            ulong id = body.userID;
            timer.Once(0.5f, () => { if (body != null && !body.IsDestroyed) body.Kill(); });
            timer.Once(CorpseTime + 2f, () => _botOwner.Remove(id));       // the corpse needs it longer than the body
            timer.Once(RespawnDelay, () => { if (!Exists(t.In)) return; if (t.Peek) SpawnPeeker(t.In, t.Sector, t.Home - t.Out * 1.2f); else SpawnRunner(t.In, t.Sector); });
        }

        private bool Exists(Instance inst)
        {
            Instance now;
            return _instances.TryGetValue(inst.Owner, out now) && now == inst;
        }

        private void OnEntitySpawned(PlayerCorpse corpse)
        {
            ulong owner = 0;
            bool target = corpse != null && _botOwner.TryGetValue(corpse.playerSteamID, out owner);
            NextTick(() =>
            {
                if (corpse == null || corpse.IsDestroyed || corpse.playerSteamID == 0 || corpse.playerSteamID >= 10000000) return;
                Instance inst = null;
                if (target && !_instances.TryGetValue(owner, out inst)) { corpse.Kill(); return; }       // its set is gone already
                if (inst != null) inst.Dead.Add(corpse);
                timer.Once(CorpseTime, () => { if (corpse != null && !corpse.IsDestroyed) corpse.Kill(); });
            });
        }

        private object CanLootEntity(BasePlayer player, LootableCorpse corpse) => corpse != null && corpse.playerSteamID != 0 && corpse.playerSteamID < 10000000 ? (object)false : null;

        // ---------- solo: a private line ----------
        // Everything a player is or causes has an owner: 0 for the shared lobby, the player's id while he is solo. A viewer gets what
        // has no owner (the world) and what has the owner of his own view. No entity moves to a network group of its own: the game
        // derives the group from the position at every step, and platform and covers have to stay visible. Instead the two places
        // everything passes are filtered: CanNetworkTo (snapshots) and NetWrite.Send (positions, flags, RPCs, signals, sync vars,
        // voice, effects), both only while somebody is solo. So nothing has to be put back into a group afterwards.
        // Bodies of different sets do not block each other: neither the bullet nor the movement checks look at the layer of players.

        private const string SoloPatches = "alex.lobbytargets.solo";
        private Harmony _harmony;
        private static readonly HashSet<ulong> _solo = new HashSet<ulong>();
        private static readonly Dictionary<ulong, ulong> _botOwner = new Dictionary<ulong, ulong>();   // bot id, owner; corpses carry the id too
        private static readonly Dictionary<ulong, ulong> _loose = new Dictionary<ulong, ulong>();      // net id, solo player who dropped, lit or threw it
        private static ulong? _actor;       // whose message is being worked on: effects often do not say who caused them
        private static ulong? _effect;      // owner of the effect being sent
        private static int _filtered;       // for the self-check: does the game really call the patch
        [System.ThreadStatic] private static List<Connection> _allowed;

        private static ulong ViewOf(BasePlayer p) => p != null && _solo.Contains(p.userID) ? (ulong)p.userID : 0;

        // null: belongs to nobody, everybody gets it (world, and bots of other plugins)
        private static ulong? OwnerOf(BaseNetworkable e)
        {
            if (e == null || e is DecayEntity) return null;
            ulong owner;
            var p = e as BasePlayer;
            if (p != null)
            {
                if (p.IsBot) return _botOwner.TryGetValue(p.userID, out owner) ? owner : (ulong?)null;
                return p.IsNpc ? (ulong?)null : ViewOf(p);
            }
            var corpse = e as LootableCorpse;
            if (corpse != null) return OwnerOfId(corpse.playerSteamID);
            var bag = e as DroppedItemContainer;
            if (bag != null) return OwnerOfId(bag.playerSteamID);
            if (e is DroppedItem || e is FireBall || e is TimedExplosive)
            {
                if (e.net != null && _loose.TryGetValue(e.net.ID.Value, out owner)) return owner;
                return ViewOf(((BaseEntity)e).creatorEntity as BasePlayer);
            }
            return e.parentEntity.uid.IsValid ? OwnerOf(e.GetParentEntity()) : null;      // held weapons and what hangs on them
        }

        private static ulong? OwnerOfId(ulong id)
        {
            ulong owner;
            if (id == 0) return null;
            if (id < 10000000) return _botOwner.TryGetValue(id, out owner) ? owner : (ulong?)null;
            return _solo.Contains(id) ? id : 0;
        }

        private static bool May(BasePlayer viewer, ulong? owner) => owner == null || owner.Value == ViewOf(viewer);

        private object CanNetworkTo(BaseNetworkable entity, BasePlayer target) => target == null || May(target, OwnerOf(entity)) ? null : (object)false;

        // for AimTrainer: a miss is placed on the body next to the bullet, never on one the shooter does not have
        private bool SeesBody(BasePlayer viewer, BasePlayer body) => May(viewer, OwnerOf(body));

        private static void SendPrefix(NetWrite __instance, ref SendInfo info)
        {
            if (info.connections == null) return;
            ulong? owner;
            switch ((Message.Type)(__instance.PeekPacketID() - 140))
            {
                case Message.Type.Effect:
                    _filtered++;
                    owner = _effect;
                    break;
                // all of these start with the id of the entity; EntityDestroy is missing on purpose, it takes hidden things away
                case Message.Type.RPCMessage:
                case Message.Type.EntityPosition:
                case Message.Type.EntityFlags:
                case Message.Type.GroupChange:
                case Message.Type.SyncVar:
                case Message.Type.PackedSyncVar:
                case Message.Type.VoiceData:
                    var data = __instance.GetBuffer();
                    if (data.Length < 9) return;
                    owner = OwnerOf(BaseNetworkable.serverEntities.Find(new NetworkableId(System.BitConverter.ToUInt64(data.Buffer, 1))));
                    break;
                default: return;
            }
            if (owner == null) return;
            var allowed = _allowed ?? (_allowed = new List<Connection>());
            allowed.Clear();
            foreach (var c in info.connections) if (May(c.player as BasePlayer, owner)) allowed.Add(c);
            info.connections = allowed;       // Send copies it
        }

        private static ulong? OwnerOf(Effect effect)
        {
            if (effect.source != 0) return OwnerOfId(effect.source);
            return OwnerOf(BaseNetworkable.serverEntities.Find(effect.sourceEntity)) ?? OwnerOf(BaseNetworkable.serverEntities.Find(effect.entity)) ?? _actor;
        }

        private static void EffectPrefix(Effect effect) => _effect = OwnerOf(effect);
        private static void EffectFinalizer() => _effect = null;

        // impacts of explosive and burning ammo and whatever else the message of a player sets off
        private static void RpcPrefix(Message packet)
        {
            var p = packet.connection?.player as BasePlayer;
            _actor = p == null ? (ulong?)null : ViewOf(p);
        }

        private static void RpcFinalizer() => _actor = null;

        private static void ExplodePrefix(TimedExplosive __instance, out ulong? __state)
        {
            __state = _actor;
            _actor = OwnerOf(__instance);
        }

        private static void ExplodeFinalizer(ulong? __state) => _actor = __state;

        private static readonly System.Reflection.MethodInfo[] Patched =
        {
            AccessTools.Method(typeof(NetWrite), "Send", new[] { typeof(SendInfo) }),
            AccessTools.Method(typeof(EffectNetwork), "Send", new[] { typeof(Effect), typeof(EntityNetworkRange) }),
            AccessTools.Method(typeof(ServerMgr), "OnRPCMessage", new[] { typeof(Message) }),
            AccessTools.Method(typeof(TimedExplosive), "Explode", new[] { typeof(Vector3) }),
        };

        private static bool IsPatched(System.Reflection.MethodInfo m) => m != null && (Harmony.GetPatchInfo(m)?.Owners.Contains(SoloPatches) ?? false);

        private void Filter(bool on)
        {
            if (on == (_harmony != null)) return;
            if (!on)
            {
                _harmony.UnpatchAll(SoloPatches);
                _harmony = null;
                _actor = _effect = null;
                Unsubscribe(nameof(CanNetworkTo));
                return;
            }
            _harmony = new Harmony(SoloPatches);
            Subscribe(nameof(CanNetworkTo));
            _harmony.Patch(Patched[0], prefix: Own(nameof(SendPrefix)));
            _harmony.Patch(Patched[1], prefix: Own(nameof(EffectPrefix)), finalizer: Own(nameof(EffectFinalizer)));
            _harmony.Patch(Patched[2], prefix: Own(nameof(RpcPrefix)), finalizer: Own(nameof(RpcFinalizer)));
            _harmony.Patch(Patched[3], prefix: Own(nameof(ExplodePrefix)), finalizer: Own(nameof(ExplodeFinalizer)));
        }

        private static HarmonyMethod Own(string name) => new HarmonyMethod(typeof(LobbyTargets), name);

        // called by Lobby; null means it did not work
        private object SoloStart(BasePlayer player)
        {
            if (player == null) return null;
            if (_solo.Contains(player.userID)) return true;
            try { Filter(true); }
            catch (System.Exception e)
            {
                PrintError("solo is not possible, a game method changed: " + e);
                if (_solo.Count == 0) Filter(false);
                return null;
            }
            ChangeView(player, () => _solo.Add(player.userID));
            if (_ready) AddInstance(player.userID);
            return true;
        }

        private void SoloEnd(ulong id)
        {
            if (!_solo.Contains(id)) return;
            KillInstance(id);
            foreach (var x in _loose.Where(x => x.Value == id).ToList())
            {
                var e = BaseNetworkable.serverEntities.Find(new NetworkableId(x.Key));
                if (e != null && !e.IsDestroyed) e.Kill();
                _loose.Remove(x.Key);
            }
            var player = BasePlayer.FindByID(id);
            if (player != null) ChangeView(player, () => _solo.Remove(id));
            else _solo.Remove(id);
            if (_solo.Count == 0) Filter(false);
        }

        // changes who sees what and brings the clients up to date at once, for the player and for everybody around him
        private static void ChangeView(BasePlayer player, System.Action change)
        {
            var around = new Dictionary<BaseEntity, HashSet<Connection>>();
            if (player.net?.subscriber != null)
                foreach (var group in player.net.subscriber.subscribed)
                {
                    if (group.networkables == null || group.subscribers == null) continue;
                    foreach (var n in group.networkables)
                    {
                        var e = n.handler as BaseEntity;
                        if (e == null || e.IsDestroyed) continue;
                        var owner = OwnerOf(e);
                        if (owner != null) around[e] = new HashSet<Connection>(group.subscribers.Where(c => May(c.player as BasePlayer, owner)));
                    }
                }
            change();
            foreach (var x in around.OrderBy(x => x.Key.HasParent())) Update(x.Key, x.Value);      // bodies before what they hold
        }

        // had: who got the entity until now
        private static void Update(BaseEntity e, HashSet<Connection> had)
        {
            var owner = OwnerOf(e);
            var all = e.net?.group?.subscribers;
            if (all == null) return;
            e.OnNetworkSubscribersLeave(all.Where(c => had.Contains(c) && !May(c.player as BasePlayer, owner)).ToList());
            e.OnNetworkSubscribersEnter(all.Where(c => !had.Contains(c) && May(c.player as BasePlayer, owner)).ToList());
        }

        // what a solo player drops, throws or sets on fire is his; the spawn itself went to the others, so it is taken back here
        private void OnEntitySpawned(DroppedItem item) => Loose(item);
        private void OnEntitySpawned(FireBall fire) => Loose(fire);
        private void OnEntitySpawned(TimedExplosive bomb) => Loose(bomb);

        private static void Loose(BaseEntity e)
        {
            if (_actor == null || _actor.Value == 0 || e == null || e.net == null) return;
            var before = OwnerOf(e);
            var had = new HashSet<Connection>((e.net.group?.subscribers ?? new List<Connection>()).Where(c => May(c.player as BasePlayer, before)));
            _loose[e.net.ID.Value] = _actor.Value;
            Update(e, had);
        }

        // ---------- statistics of the last 5 minutes, top right ----------

        private class Shot { public float Time; public List<int> Ids; public bool Hit, Head; }

        private class Stats
        {
            public readonly Queue<Shot> Shots = new Queue<Shot>();
            private readonly Dictionary<int, Shot> _byProjectile = new Dictionary<int, Shot>();
            public string[] Shown;      // what the panel says now, null = no panel

            // one pull of the trigger is one shot, however many pellets it fires
            public void Fire(List<int> projectiles, float now)
            {
                var shot = new Shot { Time = now, Ids = projectiles };
                Shots.Enqueue(shot);
                foreach (var id in projectiles) _byProjectile[id] = shot;
            }

            public void Hit(int projectile, bool head)
            {
                Shot shot;
                if (!_byProjectile.TryGetValue(projectile, out shot)) return;
                shot.Hit = true;
                shot.Head |= head;
            }

            // shots, accuracy (hits per shot), headshots (share of the hits)
            public string[] Values(float now)
            {
                while (Shots.Count > 0 && now - Shots.Peek().Time > StatsWindow)
                {
                    var old = Shots.Dequeue();
                    Shot current;
                    foreach (var id in old.Ids) if (_byProjectile.TryGetValue(id, out current) && current == old) _byProjectile.Remove(id);
                }
                int hits = Shots.Count(s => s.Hit), heads = Shots.Count(s => s.Head);
                return new[] { Shots.Count.ToString(), Percent(hits, Shots.Count), Percent(heads, hits) };
            }

            private static string Percent(int part, int whole) => whole == 0 ? "-" : Mathf.RoundToInt(100f * part / whole) + "%";
        }

        private readonly Dictionary<ulong, Stats> _stats = new Dictionary<ulong, Stats>();

        private Stats StatsOf(BasePlayer player)
        {
            Stats stats;
            if (!_stats.TryGetValue(player.userID, out stats)) _stats[player.userID] = stats = new Stats();
            return stats;
        }

        private bool ShowsStats(BasePlayer player) => _ready && !player.IsSleeping() && Vector3.Distance(player.transform.position, _center) < StatsRange;

        private void OnWeaponFired(BaseProjectile weapon, BasePlayer player, ItemModProjectile mod, ProtoBuf.ProjectileShoot shoot)
        {
            if (player == null || shoot?.projectiles == null || !ShowsStats(player)) return;
            StatsOf(player).Fire(shoot.projectiles.Select(x => x.projectileID).ToList(), Time.realtimeSinceStartup);
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            SoloEnd(player.userID);
            _stats.Remove(player.userID);
        }

        private void StatsTick()
        {
            float now = Time.realtimeSinceStartup;
            foreach (var player in BasePlayer.activePlayerList)
            {
                var stats = StatsOf(player);
                if (!ShowsStats(player) || UiKit.PrefsOf(player).NoAimStats)
                {
                    if (stats.Shown != null) UiKit.Hide(player, StatsUi);
                    stats.Shown = null;
                    continue;
                }
                var values = stats.Values(now);
                if (stats.Shown != null && stats.Shown.SequenceEqual(values)) continue;
                DrawStats(player, values, stats.Shown);
                stats.Shown = values;
            }
        }

        private static readonly string[] StatNames = { "Shots", "Accuracy", "Headshots" };

        // three columns, 8 px from the corner; later only the changed numbers are sent and fade in, nothing else moves
        private static void DrawStats(BasePlayer player, string[] values, string[] shown)
        {
            const int column = 80, width = column * 3 + 12, height = 72;
            System.Action<UiKit.Ui, int, bool> number = (ui, i, change) =>
                ui.Text(ui.Root, 6 + i * column, 24, column, 26, values[i], 22, UiKit.White, TextAnchor.MiddleCenter, UiKit.Strong, ui.Root + ".value" + i, change ? 0.25f : 0f, change);
            if (shown == null)
                UiKit.Panel(player, StatsUi, "Hud", 1f, 1f, -8, -8, width, height, false, ui =>
                {
                    ui.Text(ui.Root, 0, 7, width, 16, "Last 5 minutes", 11, ui.T.Muted, TextAnchor.MiddleCenter);
                    for (int i = 0; i < StatNames.Length; i++)
                    {
                        number(ui, i, false);
                        ui.Text(ui.Root, 6 + i * column, 49, column, 16, StatNames[i], 11, ui.T.Muted, TextAnchor.MiddleCenter);
                        if (i > 0) ui.Panel(ui.Root, 6 + i * column, 30, 1, 30, ui.T.Line);
                    }
                });
            else
                UiKit.Patch(player, StatsUi, ui => { for (int i = 0; i < values.Length; i++) if (shown[i] != values[i]) number(ui, i, true); });
        }

        private void OnUiPreview(BasePlayer bot, System.Action<string> snap)
        {
            DrawStats(bot, new[] { "-", "-", "-" }, null);
            DrawStats(bot, new[] { "128", "64%", "31%" }, new[] { "-", "-", "-" });
            snap("hud-stats");
        }

        // RCON self-check: everybody stands on ground, wears the whole outfit and has armour values; run it twice to see the runners move
        [ConsoleCommand("lobbytargets.check")]
        private void CmdCheck(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            // 4 shots (one a shotgun with two pellets on target), 3 hit, 1 of them a headshot; the first shot is too old later on
            var s = new Stats();
            s.Fire(new List<int> { 1 }, 0f); s.Fire(new List<int> { 2, 3 }, 100f); s.Fire(new List<int> { 4 }, 100f); s.Fire(new List<int> { 5 }, 100f);
            s.Hit(1, false); s.Hit(2, false); s.Hit(3, false); s.Hit(4, true); s.Hit(99, true);
            string early = string.Join(" ", s.Values(200f)), late = string.Join(" ", s.Values(350f)), empty = string.Join(" ", s.Values(999f));
            Puts("stats " + (early == "4 75% 33%" && late == "3 67% 50%" && empty == "0 - -" ? "ok" : "WRONG: " + early + " | " + late + " | " + empty));
            foreach (var o in RunnerOutfits.SelectMany(x => x).Concat(DummyOutfits).Distinct())
                foreach (var entry in o.Items.Split(' ')) if (ItemManager.FindItemDefinition(entry.Split(':')[0]) == null) Puts("unknown item " + entry + " in " + o.Name);
            foreach (var t in _targets.Values)
                Puts((t.Peek ? "peeker " + t.Sector : t.Runner ? "runner " + t.Sector : "target  ") + " " + t.Body.displayName + " at " + t.Body.transform.position.ToString("F1") + " hp " + t.Body.health + " wear " + t.Body.inventory.containerWear.itemList.Count +
                     " bullet protection " + t.Body.baseProtection.Get(Rust.DamageType.Bullet).ToString("0.00") + " range " + Vector3.Distance(t.Body.transform.position, _center).ToString("0"));
        }

        // RCON: one AK body hit on every standing target and one kill on a runner, to see armour, immortality and respawn work
        [ConsoleCommand("lobbytargets.test")]
        private void CmdTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || !_instances.ContainsKey(0)) return;
            var shared = _instances[0].Targets;
            foreach (var t in shared.Where(x => !x.Runner).ToList())
            {
                float before = t.Body.health;
                var hit = new HitInfo(null, t.Body, Rust.DamageType.Bullet, 50f, t.Body.transform.position + Vector3.up) { HitBone = StringPool.Get("spine3") };
                t.Body.ScaleDamage(hit);
                Puts(t.Body.displayName + ": 50 bullet damage becomes " + hit.damageTypes.Total().ToString("0.0") + ", health " + before);
            }
            _testUntil = Time.realtimeSinceStartup + 10f;
            var start = shared.Where(x => x.Runner).ToDictionary(x => x, x => x.Body.transform.position);
            var far = new Dictionary<Target, float>();
            timer.Repeat(0.5f, 19, () => { foreach (var s in start) if (s.Key.Body != null && !s.Key.Body.IsDestroyed) { float m, now = Vector3.Distance(s.Value, s.Key.Body.transform.position); far.TryGetValue(s.Key, out m); far[s.Key] = Mathf.Max(m, now); } });
            timer.Once(10.5f, () => Puts("runners moved, farthest from start in 10 s: " + string.Join(" ", far.Values.Select(v => v.ToString("0")))));
            var runner = shared.FirstOrDefault(x => x.Runner);
            if (runner != null) { int count = shared.Count; runner.Body.Die(); timer.Once(RespawnDelay + 1f, () => Puts("runner killed and replaced: " + (shared.Count == count) + ", old body gone " + (runner.Body == null || runner.Body.IsDestroyed)));
                timer.Once(CorpseTime + 2f, () => Puts("loot left on the ground: " + BaseNetworkable.serverEntities.OfType<BaseEntity>().Count(e => (e is DroppedItem || e is DroppedItemContainer || e is PlayerCorpse) && Vector3.Distance(e.transform.position, _center) < 100f))); }
        }

        // RCON self-check of solo with three fake players: A and B solo, C in the shared lobby.
        // lobbytargets.solotest [x y z]: where to build the sets when there is no lobby
        [ConsoleCommand("lobbytargets.solotest")]
        private void CmdSoloTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            var people = new List<BasePlayer>();
            var bodies = new List<BasePlayer>();
            BaseEntity drop = null;
            bool bare = !_ready, others = _solo.Count > 0;
            var oldCenter = _center;
            var oldSpots = _spots;
            System.Action<bool, string> check = (ok, what) => { if (!ok) problems.Add(what); };
            try
            {
                if (bare)
                {
                    _center = arg.HasArgs(3) ? new Vector3(arg.GetFloat(0), arg.GetFloat(1), arg.GetFloat(2)) : new Vector3(0f, TerrainMeta.HeightMap.GetHeight(Vector3.zero), 0f);
                    _spots = Enumerable.Range(0, 5).Select(i => new[] { _center.x + i * 2f, _center.y, _center.z + 20f, 180f }).ToList();
                    _covers.Clear();
                    _ready = true;
                    var set = AddInstance(0);
                    while (set.Spawns.Count > 0) set.Spawns.Dequeue()();
                }
                for (ulong id = 20000001; id <= 20000003; id++)
                {
                    var p = GameManager.server.CreateEntity(PlayerPrefab, _center + Vector3.up * 3f, Quaternion.identity) as BasePlayer;
                    people.Add(p);
                    p.enableSaving = false;
                    p.userID = id;
                    p.UserIDString = id.ToString();
                    p.displayName = "ABC".Substring(people.Count - 1, 1);
                    p.Spawn();
                }
                BasePlayer a = people[0], b = people[1], c = people[2];

                var watch = System.Diagnostics.Stopwatch.StartNew();
                check(SoloStart(a) != null, "solo did not start");
                double start = watch.Elapsed.TotalMilliseconds, sum = 0, worst = 0;
                check(SoloStart(b) != null, "second solo did not start");
                if (problems.Count > 0) return;
                foreach (var p in new[] { a, b })
                {
                    var spawns = _instances[p.userID].Spawns;
                    while (spawns.Count > 0)
                    {
                        watch.Restart();
                        spawns.Dequeue()();
                        double ms = watch.Elapsed.TotalMilliseconds;
                        worst = System.Math.Max(worst, ms);
                        if (p == a) sum += ms;
                    }
                }
                Instance shared = _instances[0], setA = _instances[a.userID], setB = _instances[b.userID];
                var sets = new[] { shared, setA, setB };
                foreach (var set in sets)
                {
                    bodies.AddRange(set.Targets.Select(t => t.Body));
                    int standing = set.Targets.Count(t => !t.Runner);
                    check(standing == _spots.Count, "set " + set.Owner + " has " + standing + " of " + _spots.Count + " standing targets");
                    check(set.Targets.Any(t => t.Runner), "set " + set.Owner + " has no runners");
                }
                if (problems.Count > 0) return;

                // who gets what: every viewer against every body with its weapon and every player, through the hook the network asks
                foreach (var viewer in people)
                {
                    foreach (var set in sets)
                        foreach (var t in set.Targets)
                        {
                            bool own = set.Owner == (viewer == c ? 0 : (ulong)viewer.userID);
                            check((CanNetworkTo(t.Body, viewer) == null) == own, viewer.displayName + " and a target of set " + set.Owner);
                            foreach (var child in t.Body.children) check((CanNetworkTo(child, viewer) == null) == own, viewer.displayName + " and a weapon of set " + set.Owner);
                        }
                    foreach (var other in people) check((CanNetworkTo(other, viewer) == null) == (viewer == other), viewer.displayName + " and player " + other.displayName);
                }

                // the packet filter on real packets with made-up connections, never sent
                var lines = people.ToDictionary(p => p, p => new Connection { userid = p.userID, player = p });
                System.Func<Message.Type, BaseEntity, string> reaches = (type, e) =>
                {
                    var write = Net.sv.StartWrite();
                    write.PacketID(type);
                    if (e != null) write.EntityID(e.net.ID);
                    var info = new SendInfo(lines.Values.ToList());
                    SendPrefix(write, ref info);
                    write.RemoveReference();
                    return string.Concat(people.Where(p => info.connections.Contains(lines[p])).Select(p => p.displayName));
                };
                System.Action<string, string, string> expect = (what, got, want) => check(got == want, what + " reaches '" + got + "' instead of '" + want + "'");
                foreach (var type in new[] { Message.Type.RPCMessage, Message.Type.EntityPosition, Message.Type.EntityFlags, Message.Type.GroupChange, Message.Type.SyncVar, Message.Type.PackedSyncVar, Message.Type.VoiceData })
                {
                    expect(type + " of A", reaches(type, a), "A");
                    expect(type + " of C", reaches(type, c), "C");
                    expect(type + " of a target of B", reaches(type, setB.Targets[0].Body), "B");
                    expect(type + " of a shared target", reaches(type, shared.Targets[0].Body), "C");
                }
                expect("EntityDestroy of A", reaches(Message.Type.EntityDestroy, a), "ABC");

                const string sound = "assets/bundled/prefabs/fx/impacts/additive/fire.prefab";
                System.Func<Effect, string> heard = fx => { EffectPrefix(fx); var got = reaches(Message.Type.Effect, null); EffectFinalizer(); return got; };
                expect("a shot of A", heard(new Effect(sound, _center, Vector3.up, lines[a])), "A");
                expect("a shot of C", heard(new Effect(sound, _center, Vector3.up, lines[c])), "C");
                expect("an effect on a target of B", heard(new Effect(sound, setB.Targets[0].Body, 0, Vector3.zero, Vector3.up)), "B");
                expect("an effect of the world", heard(new Effect(sound, _center, Vector3.up)), "ABC");
                _actor = ViewOf(a);
                expect("an impact of A without a name", heard(new Effect(sound, _center, Vector3.up)), "A");
                drop = ItemManager.CreateByName("wood", 1).Drop(_center + Vector3.up * 3f, Vector3.zero);
                _actor = null;
                check(drop != null && OwnerOf(drop) == (ulong)a.userID, "what A drops is not his");

                // the patches are in and the game really runs through them: one effect to nobody
                foreach (var m in Patched) check(IsPatched(m), "not patched: " + m);
                int before = _filtered;
                EffectNetwork.Send(new Effect(sound, _center, Vector3.up) { targets = new List<Connection>() });
                check(_filtered == before + 1, "the game does not call the packet filter");

                // damage only inside the own set
                foreach (var shooter in people)
                    foreach (var set in sets)
                    {
                        var body = set.Targets[0].Body;
                        bool refused = Interface.CallHook("OnEntityTakeDamage", body, new HitInfo(shooter, body, Rust.DamageType.Bullet, 50f, body.transform.position + Vector3.up)) != null;
                        check(refused == (set.Owner != ViewOf(shooter)), shooter.displayName + " hits set " + set.Owner + ": " + (refused ? "refused" : "counted"));
                    }

                SoloEnd(a.userID);
                check(setA.Targets.All(t => t.Body == null || t.Body.IsDestroyed), "targets of A are left");
                check(drop == null || drop.IsDestroyed, "the dropped item of A is left");
                check(CanNetworkTo(a, c) == null && CanNetworkTo(c, a) == null && CanNetworkTo(shared.Targets[0].Body, a) == null, "A is not back in the shared lobby");
                check(CanNetworkTo(b, a) != null && setB.Targets.All(t => !t.Body.IsDestroyed), "the end of A changed B");
                Puts("solo start " + start.ToString("0.0") + " ms, then " + setA.Targets.Count + " bodies in " + sum.ToString("0.0") + " ms, slowest " + worst.ToString("0.0") + " ms, " + SpawnsPerStep + " per step");
            }
            catch (System.Exception e) { problems.Add(e.ToString()); }
            finally
            {
                _actor = _effect = null;
                foreach (var p in people)
                {
                    if (p == null) continue;
                    SoloEnd(p.userID);
                    _stats.Remove(p.userID);
                    if (!p.IsDestroyed) p.Kill();
                }
                if (drop != null && !drop.IsDestroyed) drop.Kill();
                if (bare) { KillInstance(0); _ready = false; _center = oldCenter; _spots = oldSpots; }
                check(_instances.Keys.All(id => id == 0 || _solo.Contains(id)), "a set is left");
                check(_botOwner.Values.Concat(_loose.Values).All(id => id == 0 || _solo.Contains(id)), "owners are left");
                check(bodies.All(x => x == null || x.IsDestroyed || _targets.ContainsKey(x)), "bodies are left");
                check(others || (_harmony == null && !Patched.Any(IsPatched)), "the patches are left");
                Puts("solotest: " + (problems.Count == 0 ? "PASS" : problems.Count + " problems\n  " + string.Join("\n  ", problems.Distinct().Take(30))));
            }
        }
    }
}
