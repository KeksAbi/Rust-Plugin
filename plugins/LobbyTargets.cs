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
        private const int PeekersPerSector = 2;                 // bots that hide behind a cover and peek out of it
        private static readonly string[] CoverPrefabs = { "barricade.cover.wood", "barricade.stone", "wall.external.high.wood" };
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
            public bool BackForth;            // runner: a quick step back, then the same forward
            public bool Peek;                 // peeker: lives behind one cover
            public Vector3 Home, Side, Out;   // peeker: spot behind the cover, along the cover, away from the platform
            public int Phase;                 // peeker: 0 hidden, 1 out, 2 holding, 3 back, 4 jumping
            public Vector3 Goal;
            public float PhaseStart;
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
            SpawnPeekers();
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
                SpawnBody(pos, Random.Range(0f, 360f), PickOutfit(sector), true, sector);
                return;
            }
        }

        private Outfit PickOutfit(int sector)
        {
            bool hazmatAlive = _targets.Values.Any(t => t.Runner && t.Sector == sector && t.Body != null && !t.Body.IsDead() && t.Body.displayName == Hazmat.Name);
            return hazmatAlive ? RunnerOutfits[sector][Random.Range(0, RunnerOutfits[sector].Length)] : Hazmat;
        }

        // two bots per sector behind the covers LobbyWorld put around the platform
        private void SpawnPeekers()
        {
            var found = new List<BaseEntity>();
            Vis.Entities(_center, MaxRange + 10f, found);
            var covers = found.Where(e => e != null && !e.IsDestroyed && CoverPrefabs.Contains(e.ShortPrefabName)).Distinct().ToList();
            for (int s = 0; s < RunnerOutfits.Length; s++)
                foreach (var cover in covers.Where(c => InSector(c.transform.position, s)).OrderBy(c => Random.value).Take(PeekersPerSector).ToList())
                    SpawnPeeker(s, cover.transform.position);
        }

        private bool InSector(Vector3 pos, int sector)
        {
            float dx = pos.x - _center.x, dz = pos.z - _center.z;
            return Mathf.Abs(Mathf.DeltaAngle(Mathf.Atan2(dx, dz) * Mathf.Rad2Deg, sector * 90f)) < 44f;
        }

        private void SpawnPeeker(int sector, Vector3 cover)
        {
            var away = cover - _center;
            away.y = 0f;
            away.Normalize();
            Vector3 home;
            if (!Ground(cover + away * 1.2f, 6f, out home)) return;
            var t = SpawnBody(home, Mathf.Atan2(-away.x, -away.z) * Mathf.Rad2Deg, PickOutfit(sector), true, sector);
            if (t == null) return;
            t.Peek = true;
            t.Home = home;
            t.Out = away;
            t.Side = Vector3.Cross(Vector3.up, away).normalized;
            t.Until = Time.realtimeSinceStartup + Random.Range(0.5f, 3f);
        }

        private Target SpawnBody(Vector3 pos, float yaw, Outfit outfit, bool runner, int sector)
        {
            var body = GameManager.server.CreateEntity(PlayerPrefab, pos, Quaternion.identity) as BasePlayer;
            if (body == null) return null;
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
            var target = new Target { Body = body, Runner = runner, Sector = sector };
            _targets[body] = target;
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
            if (now > _testUntil && !BasePlayer.activePlayerList.Any(p => Vector3.Distance(p.transform.position, _center) < WakeRange))
            {
                foreach (var t in _targets.Values) if (t.Body != null && !t.Body.IsDestroyed && !t.Body.limitNetworking) t.Body.limitNetworking = true;
                return;
            }
            // whoever comes back gets the bots one by one: all of them with their skins in one go freezes the game
            // ponytail: for the first arrival only, the bots are already out while someone else is in the lobby
            var hidden = _targets.Values.FirstOrDefault(t => t.Body != null && !t.Body.IsDestroyed && t.Body.limitNetworking);
            if (hidden != null) hidden.Body.limitNetworking = false;
            foreach (var t in _targets.Values)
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
            timer.Once(RespawnDelay, () => { if (!_ready) return; if (t.Peek) SpawnPeeker(t.Sector, t.Home - t.Out * 1.2f); else SpawnRunner(t.Sector); });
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
                Puts((t.Peek ? "peeker " + t.Sector : t.Runner ? "runner " + t.Sector : "target  ") + " " + t.Body.displayName + " at " + t.Body.transform.position.ToString("F1") + " hp " + t.Body.health + " wear " + t.Body.inventory.containerWear.itemList.Count +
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
