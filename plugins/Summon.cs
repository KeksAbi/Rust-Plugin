using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Summon", "Alex", "1.0.0")]
    [Description("/summon bradley|chinook|patrol [amount] [drive]: tanks and helicopters where you look, hostile or driven by yourself")]
    public class Summon : RustPlugin
    {
        [PluginReference] private Plugin Lobby;

        private const int MaxLive = 10;             // ponytail: per player, all kinds together; every hostile one searches targets all the time
        private const float LookRange = 500f;
        private const float BoardRange = 100f;      // the patrol helicopter waits in the air
        private const float PatrolHeight = 35f;
        private const float PatrolLeash = 120f;     // a hostile helicopter without a target stays this close to its place
        private const float SafeSeconds = 5f;       // after leaving: the wreck burns and falls
        private const int BulletMask = 1220225809;  // what the game's own tank and helicopter guns hit
        // turns freely (135 degrees to both sides), no item in the hands, camera key works, invisible
        private const string SeatPrefab = "assets/prefabs/vehicle/seats/submarineduodriverseat.prefab";

        private static readonly Dictionary<string, string> Prefabs = new Dictionary<string, string>
        {
            { "bradley", "assets/prefabs/npc/m2bradley/bradleyapc.prefab" },
            { "chinook", "assets/prefabs/npc/ch47/ch47.entity.prefab" },
            { "patrol", "assets/prefabs/npc/patrol helicopter/patrolhelicopter.prefab" }
        };

        private static Summon _instance;
        private static readonly int GroundMask = Rust.Layers.Mask.Terrain | Rust.Layers.Mask.World | Rust.Layers.Mask.Construction;
        private readonly List<Ride> _rides = new List<Ride>();
        private readonly Dictionary<ulong, float> _safe = new Dictionary<ulong, float>();

        private Harmony _harmony;

        private void Init()
        {
            _instance = this;
            // otherwise the game answers every press of Space with "dismount blocked", before OnPlayerWantsDismount
            _harmony = new Harmony("alex.summon");
            _harmony.Patch(AccessTools.Method(typeof(BaseMountable), nameof(BaseMountable.HasValidDismountPosition)), prefix: new HarmonyMethod(typeof(Summon), nameof(OwnExit)));
        }

        private static bool OwnExit(BaseMountable __instance, ref bool __result)
        {
            var r = _instance?.RideOf(__instance);
            if (r == null || r.Seat == null) return true;
            __result = true;
            return false;
        }

        private void Unload()
        {
            foreach (var r in _rides.ToList()) Remove(r);
            _harmony?.UnpatchAll("alex.summon");
            _instance = null;
        }

        // ---------- command ----------

        // an admin of the server by its list, also with /admin switched off
        private static bool Listed(BasePlayer player) => ServerUsers.Is(player.userID, ServerUsers.UserGroup.Owner) || ServerUsers.Is(player.userID, ServerUsers.UserGroup.Moderator);

        // this gives power: with /admin switched off not in a match or raid
        private bool MayUse(BasePlayer player) => Listed(player) && (player.IsAdmin || Lobby?.Call("InFight", player) is false);

        [ChatCommand("summon")]
        private void CmdSummon(BasePlayer player, string command, string[] args)
        {
            if (!MayUse(player)) { SendReply(player, Listed(player) ? "Not in a match while /admin is off." : "Admins only."); return; }
            string kind = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            var mine = _rides.Where(r => r.Owner == player.userID).ToList();
            if (kind == "clear" && args.Length == 1)
            {
                foreach (var r in mine) Remove(r);
                SendReply(player, mine.Count + " removed.");
                return;
            }
            int amount = 1;
            bool drive = false, ok = Prefabs.ContainsKey(kind);
            foreach (var a in args.Skip(1))
            {
                int n;
                if (a.ToLowerInvariant() == "drive") drive = true;
                else if (int.TryParse(a, out n) && n >= 1 && n <= MaxLive) amount = n;
                else ok = false;
            }
            if (!ok) { SendReply(player, "Usage: /summon bradley|chinook|patrol [1-" + MaxLive + "] [drive], /summon clear"); return; }
            if (mine.Count + amount > MaxLive) { SendReply(player, "You have " + mine.Count + " of " + MaxLive + " already. /summon clear removes them."); return; }

            var ray = player.eyes.HeadRay();
            RaycastHit hit;
            var point = Physics.Raycast(ray, out hit, LookRange, GroundMask | Rust.Layers.Mask.Water, QueryTriggerInteraction.Ignore) ? hit.point : ray.GetPoint(60f);
            var ahead = Quaternion.Euler(0f, player.eyes.rotation.eulerAngles.y, 0f) * Vector3.forward;
            float room = kind == "chinook" ? 15f : 8f;
            if (Vector3Ex.Distance2D(point, player.transform.position) < room) point = player.transform.position + ahead * room;       // not on his own head
            var made = Spawn(kind, player.userID, point, ahead, amount, drive);
            if (made.Count == 0) { SendReply(player, "The game cannot spawn this one."); return; }
            if (kind == "chinook") SendReply(player, made.Count + " chinook: E = get in, the game's own controls.");
            else if (!drive) SendReply(player, made.Count + " hostile " + kind + ". /summon clear removes them.");
            else SendReply(player, (kind == "bradley"
                ? "Bradley: W/S drive, A/D turn, the turret follows your view, left mouse = cannon, right mouse = machine gun."
                : "Patrol: W/S forward and back, A/D turn, Space/Ctrl up and down, left mouse = guns, right mouse = rockets where you look.")
                + " E = get out, E while looking at one = get in.");
            // the client has to know the vehicle before it can sit in it
            if (drive) timer.Once(0.5f, () => { if (player != null && player.IsConnected && made[0] != null) Board(made[0], player); });
        }

        private List<Ride> Spawn(string kind, ulong owner, Vector3 point, Vector3 ahead, int amount, bool drive)
        {
            var made = new List<Ride>();
            float gap = kind == "bradley" ? 10f : 35f;
            int columns = Mathf.CeilToInt(Mathf.Sqrt(amount));
            var side = Vector3.Cross(Vector3.up, ahead);
            for (int i = 0; i < amount; i++)
            {
                var at = point + side * ((i % columns - (columns - 1) / 2f) * gap) + ahead * (i / columns * gap);
                RaycastHit hit;
                var up = Vector3.up;
                if (Physics.Raycast(at + Vector3.up * (amount > 1 ? 30f : 1f), Vector3.down, out hit, 130f, GroundMask, QueryTriggerInteraction.Ignore)) { at.y = Mathf.Max(at.y - 100f, hit.point.y); up = hit.normal; }
                if (kind != "bradley") { up = Vector3.up; at.y = Mathf.Max(at.y, WaterSystem.OceanLevel) + (kind == "patrol" ? PatrolHeight : 0f); }
                var e = GameManager.server.CreateEntity(Prefabs[kind], at, Quaternion.LookRotation(Vector3.ProjectOnPlane(ahead, up), up)) as BaseCombatEntity;
                if (e == null) continue;
                if (kind != "patrol") e.transform.position += up * (0.4f - e.bounds.min.y);
                e.enableSaving = false;
                e.OwnerID = owner;
                var heliAi = e.GetComponent<PatrolHelicopterAI>();
                if (heliAi != null) { heliAi.hasInterestZone = true; heliAi.interestZoneOrigin = at; }      // otherwise the game sends it out to sea first
                e.Spawn();
                var ride = e.gameObject.AddComponent<Ride>();
                ride.Init(e, owner, drive && kind != "chinook");
                _rides.Add(ride);
                made.Add(ride);
            }
            return made;
        }

        private void Remove(Ride r)
        {
            _rides.Remove(r);
            if (r == null || r.Body == null || r.Body.IsDestroyed) return;
            Leave(r);
            var chinook = r.Body as BaseVehicle;
            if (chinook != null)
            {
                var inside = new List<BasePlayer>();
                chinook.GetMountedPlayers(inside);
                foreach (var p in inside) GetOut(r, p);
            }
            r.Body.Kill();
        }

        // ---------- getting in and out ----------

        private void Board(Ride r, BasePlayer player)
        {
            if (r.Seat == null || r.Driver != null || r.Body.IsDead() || player.IsDead() || player.IsWounded() || player.IsSleeping()) return;
            if (player.isMounted) return;
            r.Seat.MountPlayer(player);
            if (player.GetMounted() == r.Seat) r.Driver = player;
        }

        private void Leave(Ride r)
        {
            var player = r.Driver;
            r.Driver = null;
            if (player != null && player.GetMounted() == r.Seat) GetOut(r, player);
        }

        // The game kills who has no free place next to the seat, so the exit is ours: beside the vehicle, on the ground.
        private void GetOut(Ride r, BasePlayer player)
        {
            var seat = player.GetMounted();
            if (seat == null) return;
            seat.DismountPlayer(player, true);
            if (player.IsDead()) return;
            _safe[player.userID] = Time.time + SafeSeconds;
            var middle = r.Body.transform.position;
            var place = middle + Vector3.up * 4f;
            for (int i = 0; i < 8; i++)
            {
                RaycastHit hit;
                var from = middle + Quaternion.Euler(0f, r.Body.transform.eulerAngles.y + 90f + i * 45f, 0f) * Vector3.forward * 5.5f + Vector3.up * 2f;
                if (!Physics.Raycast(from, Vector3.down, out hit, 3000f, GroundMask, QueryTriggerInteraction.Ignore)) continue;
                place = hit.point + Vector3.up * 0.1f;
                place.y = Mathf.Max(place.y, WaterSystem.OceanLevel);
                if (!Physics.CheckCapsule(place + Vector3.up * 0.6f, place + Vector3.up * 1.3f, 0.5f, Rust.Layers.Solid, QueryTriggerInteraction.Ignore)) break;
            }
            player.Teleport(place);
        }

        private Ride RideOf(BaseNetworkable e) => e == null ? null : _rides.FirstOrDefault(r => r != null && (r.Body == e || r.Seat == e));

        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (_rides.Count == 0 || input == null || !input.WasJustPressed(BUTTON.USE)) return;
            var mine = RideOf(player.GetMounted());
            if (mine != null && mine.Seat != null) { Leave(mine); return; }
            if (player.isMounted || !MayUse(player)) return;
            var ray = player.eyes.HeadRay();
            RaycastHit hit;
            float best = Physics.Raycast(ray, out hit, BoardRange, GroundMask, QueryTriggerInteraction.Ignore) ? hit.distance : BoardRange;
            Ride found = null;
            foreach (var r in _rides)
                if (r != null && r.Seat != null && r.Body.WorldSpaceBounds().Trace(ray, out hit, best)) { best = hit.distance; found = r; }
            if (found != null) Board(found, player);
        }

        // Space: up in the helicopter, out of the tank
        private object OnPlayerWantsDismount(BasePlayer player, BaseMountable mountable)
        {
            var r = RideOf(mountable);
            if (r == null || r.Seat == null) return null;
            if (r.Body is BradleyAPC) Leave(r);
            return true;
        }

        // everything else that takes him out (leaving a room, a teleport): through our exit, not the game's
        private object CanDismountEntity(BasePlayer player, BaseMountable mountable)
        {
            var r = RideOf(mountable);
            if (r == null || r.Seat == null || r.Driver == null || player == null || player.IsDead()) return null;
            Leave(r);
            return false;
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            var r = RideOf(player.GetMounted());
            if (r != null && r.Seat != null) Leave(r);
            _safe.Remove(player.userID);
        }

        private void OnEntityDeath(BaseCombatEntity entity, HitInfo info) => OnEntityKill(entity);

        private void OnEntityKill(BaseNetworkable entity)
        {
            if (_rides.Count == 0) return;
            var r = RideOf(entity);
            if (r == null) return;
            Leave(r);
            if (entity == r.Body) _rides.Remove(r);
        }

        private object OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            if (_rides.Count == 0 && _safe.Count == 0) return null;
            var player = entity as BasePlayer;
            if (player == null) return entity is BaseMountable && _rides.Any(r => r != null && r.Seat == entity) ? (object)true : null;
            if (info?.damageTypes != null && info.damageTypes.Has(Rust.DamageType.Suicide)) return null;
            float until;
            if (_safe.TryGetValue(player.userID, out until))
            {
                if (Time.time < until) return true;
                _safe.Remove(player.userID);
            }
            var mount = player.GetMounted();
            return mount != null && _rides.Any(r => r != null && r.Seat == mount) ? (object)true : null;
        }

        // ---------- the vehicle ----------

        private class Ride : FacepunchBehaviour
        {
            public BaseCombatEntity Body;
            public BaseMountable Seat;      // only the ones to drive
            public BasePlayer Driver;
            public ulong Owner;

            private BradleyAPC _tank;
            private PatrolHelicopter _heli;
            private Vector3 _home, _velocity;
            private float _nextBig, _nextSmall, _turn;
            private bool _left;
            private readonly List<Vector3> _round = new List<Vector3>();

            public void Init(BaseCombatEntity body, ulong owner, bool drive)
            {
                Body = body;
                Owner = owner;
                _home = body.transform.position;
                _tank = body as BradleyAPC;
                _heli = body as PatrolHelicopter;
                if (_tank != null)
                {
                    _tank.ScientistSpawns?.Clear();     // its crew would stay behind
                    for (int i = 0; i < 8; i++)
                    {
                        var p = _home + Quaternion.Euler(0f, i * 45f, 0f) * body.transform.forward * 20f;
                        RaycastHit hit;
                        if (Physics.Raycast(p + Vector3.up * 20f, Vector3.down, out hit, 60f, GroundMask, QueryTriggerInteraction.Ignore)) p = hit.point;
                        _round.Add(p);
                    }
                }
                if (!drive) return;
                if (_tank != null)
                {
                    _tank.DoAI = false;
                    _tank.CancelInvoke(_tank.UpdateTargetList);
                    _tank.desiredAimVector = _tank.turretAimVector = _tank.desiredTopTurretAimVector = _tank.topTurretAimVector = body.transform.forward;
                }
                if (_heli != null) _heli.myAI.enabled = false;
                Seat = GameManager.server.CreateEntity(SeatPrefab) as BaseMountable;
                if (Seat == null) return;
                Seat.enableSaving = false;
                Seat.SetParent(body);
                // tank: behind the turret, eyes above it; helicopter: eyes in the cockpit
                Seat.transform.localPosition = _tank != null ? new Vector3(0f, 2.3f, -1.2f) : new Vector3(0f, 0.35f, 3.4f);
                Seat.transform.localRotation = Quaternion.identity;
                Seat.Spawn();
            }

            private bool Down(BUTTON b) => Driver != null && Driver.serverInput.IsDown(b);
            private float Axis(BUTTON plus, BUTTON minus) => (Down(plus) ? 1f : 0f) - (Down(minus) ? 1f : 0f);

            private void FixedUpdate()
            {
                if (Body == null || Body.IsDestroyed || Body.IsDead()) return;
                if (Driver != null && Driver.GetMounted() != Seat) Driver = null;
                if (_tank != null) { if (Seat != null) DriveTank(); else PatrolTank(); }
                if (_heli != null) { if (Seat != null) FireHeli(); else LeashHeli(); }
            }

            // Its own loop around the place where it was put: the game only gives paths to monuments and roads.
            private void PatrolTank()
            {
                if (_tank.HasPath()) return;
                _tank.currentPath = new List<Vector3>(_round);
                _tank.currentPathIndex = 0;
                _tank.pathLooping = true;
                _tank.finalDestination = _home + Vector3.up * 1000f;    // never there, so it never stops
            }

            // The game's own tank physics, fed by the keys instead of the AI. It brakes when it has no path.
            private void DriveTank()
            {
                _tank.targetList.Clear();
                _tank.mainGunTarget = null;
                _tank.throttle = Axis(BUTTON.FORWARD, BUTTON.BACKWARD);
                _tank.turning = Axis(BUTTON.RIGHT, BUTTON.LEFT);
                if (_tank.throttle == 0f && _tank.turning == 0f) _tank.ClearPath();
                else
                {
                    var far = Body.transform.position + Body.transform.forward * 1000f;
                    _tank.currentPath = _tank.currentPath ?? new List<Vector3>();
                    _tank.currentPath.Clear();
                    _tank.currentPath.Add(far);
                    _tank.currentPathIndex = 0;
                    _tank.pathLooping = false;
                    _tank.finalDestination = far;
                }
                if (Driver != null)
                {
                    var aim = Aim();
                    _tank.desiredAimVector = (aim - _tank.mainTurretEyePos.position).normalized;
                    _tank.desiredTopTurretAimVector = (aim - _tank.topTurretEyePos.position).normalized;
                    if (Down(BUTTON.FIRE_PRIMARY) && Time.time >= _nextBig)
                    {
                        _nextBig = Time.time + 1f;
                        var muzzle = _tank.CannonMuzzle;
                        Effect.server.Run(_tank.mainCannonMuzzleFlash.resourcePath, Body, StringPool.Get(muzzle.gameObject.name), Vector3.zero, Vector3.zero);
                        Rocket(_tank.mainCannonProjectile.resourcePath, muzzle.position, muzzle.forward);
                    }
                    if (Down(BUTTON.FIRE_SECONDARY) && Time.time >= _nextSmall)
                    {
                        _nextSmall = Time.time + 0.1f;
                        // half the game's rate of fire, double the damage
                        Body.ClientRPC(RpcTarget.NetworkGroup("CLIENT_FireGun"), true, Bullet(_tank.coaxMuzzle.position, aim, _tank.bulletDamage * 2f));
                    }
                }
                Body.SendNetworkUpdate();
            }

            private void FireHeli()
            {
                if (Driver == null || _heli.myAI.IsDead) return;
                bool guns = Down(BUTTON.FIRE_PRIMARY) && Time.time >= _nextSmall, rocket = Down(BUTTON.FIRE_SECONDARY) && Time.time >= _nextBig;
                if (!guns && !rocket) return;
                var aim = Aim();
                _left = !_left;
                if (guns)
                {
                    _nextSmall = Time.time + 0.06f;
                    Body.ClientRPC(RpcTarget.NetworkGroup("FireGun"), _left, Bullet((_left ? _heli.left_gun_muzzle : _heli.right_gun_muzzle).transform.position, aim, _heli.bulletDamage));
                }
                if (rocket)
                {
                    _nextBig = Time.time + 0.3f;
                    var tube = (_left ? _heli.rocket_tube_left : _heli.rocket_tube_right).transform;
                    Effect.server.Run(_heli.rocket_fire_effect.resourcePath, Body, StringPool.Get(_left ? "rocket_tube_left" : "rocket_tube_right"), Vector3.zero, Vector3.forward, null, true);
                    Rocket(_heli.myAI.rocketProjectile.resourcePath, tube.position + tube.forward, (aim - tube.position).normalized);
                }
            }

            private void LeashHeli()
            {
                var ai = _heli.myAI;
                if (ai._currentState != PatrolHelicopterAI.aiState.PATROL || ai._targetList.Count > 0 || Vector3Ex.Distance2D(ai.destination, _home) <= PatrolLeash) return;
                var off = Random.insideUnitCircle * PatrolLeash * 0.8f;
                ai.SetTargetDestination(_home + new Vector3(off.x, 0f, off.y), 10f, 30f);
            }

            // moved every frame like the game's AI moves it
            private void Update()
            {
                if (_heli == null || Seat == null || Body.IsDestroyed) return;
                var ai = _heli.myAI;
                if (ai.enabled) return;
                if (ai.IsDead)          // shot down: the game's own crash, without him
                {
                    _instance?.Leave(this);
                    ai.enabled = true;
                    return;
                }
                float dt = Time.deltaTime;
                var wanted = transform.forward * (Axis(BUTTON.FORWARD, BUTTON.BACKWARD) * ai.maxSpeed) + Vector3.up * (Axis(BUTTON.JUMP, BUTTON.DUCK) * 15f);
                _velocity = Vector3.Lerp(_velocity, wanted, dt * 1.5f);
                _turn = Mathf.Lerp(_turn, Axis(BUTTON.RIGHT, BUTTON.LEFT) * 70f, dt * 4f);
                // slides along walls and ground
                RaycastHit hit;
                var middle = transform.position + Vector3.up * 2.5f;
                for (int i = 0; i < 2; i++)
                    if (_velocity.sqrMagnitude > 0.01f && Physics.SphereCast(middle, 2.4f, _velocity, out hit, _velocity.magnitude * dt + 0.5f, GroundMask, QueryTriggerInteraction.Ignore)) _velocity = Vector3.ProjectOnPlane(_velocity, hit.normal);
                var next = transform.position + _velocity * dt;
                next.y = Mathf.Max(next.y, WaterSystem.OceanLevel + 1f);
                transform.SetPositionAndRotation(next, Quaternion.Euler(0f, transform.eulerAngles.y + _turn * dt, 0f));
                ai._lastMoveDir = _velocity.normalized;
                ai.moveSpeed = _velocity.magnitude;
                if (ai.anim != null) { ai.anim.UpdateAnimation(); ai.anim.UpdateLastPosition(); }
            }

            private bool Own(BaseEntity e) => e != null && (e == Body || e == Driver || e.GetParentEntity() == Body);

            private bool Hit(Vector3 from, Vector3 dir, float range, out RaycastHit best)
            {
                best = new RaycastHit();
                float near = float.MaxValue;
                foreach (var h in Physics.RaycastAll(from, dir, range, BulletMask, QueryTriggerInteraction.Ignore))
                    if (h.distance < near && !Own(h.GetEntity())) { near = h.distance; best = h; }
                return near < float.MaxValue;
            }

            private Vector3 Aim()
            {
                RaycastHit hit;
                var from = Driver.eyes.position;
                var dir = Driver.eyes.HeadForward();
                return Hit(from, dir, 500f, out hit) ? hit.point : from + dir * 500f;
            }

            private Vector3 Bullet(Vector3 muzzle, Vector3 aim, float damage)
            {
                RaycastHit hit;
                var dir = AimConeUtil.GetModifiedAimConeDirection(1.5f, (aim - muzzle).normalized);
                if (!Hit(muzzle, dir, 300f, out hit)) return muzzle + dir * 300f;
                var victim = hit.GetEntity() as BaseCombatEntity;
                if (victim == null) return hit.point;
                victim.OnAttacked(new HitInfo(Driver, victim, Rust.DamageType.Bullet, damage, hit.point) { WeaponPrefab = Body });
                if (victim is BasePlayer) Effect.server.ImpactEffect(new HitInfo { HitPositionWorld = hit.point, HitNormalWorld = -dir, HitMaterial = StringPool.Get("Flesh") });
                return hit.point;
            }

            private void Rocket(string prefab, Vector3 from, Vector3 dir)
            {
                var rocket = GameManager.server.CreateEntity(prefab, from, Quaternion.LookRotation(dir));
                if (rocket == null) return;
                rocket.enableSaving = false;
                rocket.OwnerID = Driver.userID;
                rocket.creatorEntity = Driver;
                (rocket as TimedExplosive)?.SetCreator(Driver);
                var flight = rocket.GetComponent<ServerProjectile>();
                if (flight != null) { flight.ignoreEntity = Body; flight.InitializeVelocity(dir * flight.speed); }
                rocket.Spawn();
            }
        }

        // ---------- self-check ----------

        // RCON: in the air far out: hostile ones and their spacing, then a driven tank on a platform and a driven helicopter with pressed keys
        [ConsoleCommand("summon.test")]
        private void CcSummonTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            const ulong id = 991;
            var problems = new List<string>();
            var info = "";
            var made = new List<BaseEntity>();
            var at = new Vector3(0f, 700f, -2000f);
            System.Func<string, Vector3, BaseEntity> put = (path, p) =>
            {
                var e = GameManager.server.CreateEntity(path, p);
                e.enableSaving = false;
                if (e is StabilityEntity) ((StabilityEntity)e).grounded = true;
                e.Spawn();
                made.Add(e);
                return e;
            };
            System.Action finish = () =>
            {
                foreach (var r in _rides.Where(r => r.Owner == id).ToList()) Remove(r);
                foreach (var e in made) if (e != null && !e.IsDestroyed) e.Kill();
                _safe.Remove(id);
                Puts("summon.test: " + (problems.Count == 0 ? "PASS" + info : "FAIL " + string.Join("; ", problems) + info));
            };
            System.Action<float, System.Action> later = (seconds, act) => timer.Once(seconds, () =>
            {
                try { act(); }
                catch (System.Exception ex) { problems.Add(ex.ToString()); finish(); }
            });

            foreach (var kind in Prefabs.Keys)
            {
                var group = Spawn(kind, id, at + Vector3.right * 300f, Vector3.forward, 4, false);
                if (group.Count != 4 || group.Any(r => r.Body.enableSaving)) problems.Add(kind + ": " + group.Count + " of 4, or saved");
                for (int a = 0; a < group.Count; a++) for (int b = a + 1; b < group.Count; b++)
                    if (group[a].Body.WorldSpaceBounds().Intersects(group[b].Body.WorldSpaceBounds())) problems.Add(kind + " overlap");
                if (kind == "chinook") foreach (var r in group) Remove(r);
            }
            BasePlayer bot = null;
            System.Action<BUTTON> press = b => bot.serverInput.current.buttons = (int)b;
            for (int x = -1; x <= 1; x++) for (int z = -2; z < 12; z++) put("assets/prefabs/building core/foundation/foundation.prefab", at + new Vector3(x * 3f, 0f, z * 3f));
            var wall = (BuildingBlock)put("assets/prefabs/building core/wall/wall.prefab", at + Vector3.forward * 33f);
            wall.transform.rotation = Quaternion.Euler(0f, 90f, 0f);
            wall.ChangeGradeAndSkin(BuildingGrade.Enum.TopTier, 0, false, true);
            wall.SetHealthToMax();
            Physics.SyncTransforms();

            var hostile = Spawn("bradley", id, at, Vector3.forward, 1, false)[0];
            var from = hostile.transform.position;
            Ride tank = null, heli = null;
            Vector3 start = Vector3.zero;
            float full = 0f;
            later(3f, () =>
            {
                float drove = Vector3Ex.Distance2D(hostile.transform.position, from);
                info += ", hostile tank " + drove.ToString("0.0") + " m";
                if (drove < 1f) problems.Add("the hostile tank stands still");
                foreach (var r in _rides.Where(r => r.Owner == id).ToList())
                {
                    var b = r.Body as BradleyAPC;
                    if (b != null && (!b.DoAI || !b.HasPath())) problems.Add("a hostile tank has no path or AI");
                    var h = r.Body as PatrolHelicopter;
                    if (h != null && (!h.myAI.enabled || Vector3Ex.Distance2D(h.myAI.destination, at + Vector3.right * 300f) > 250f)) problems.Add("the hostile helicopter flies away");
                    Remove(r);
                }
                bot = (BasePlayer)put("assets/prefabs/player/player.prefab", at + Vector3.up * 5f);     // only now: the hostile ones would shoot him
                bot.userID = id;
                bot.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);        // the Lobby lets nobody else break things outside a room
                tank = Spawn("bradley", id, at, Vector3.forward, 1, true)[0];
                Board(tank, bot);
                if (tank.Driver != bot || bot.GetMounted() != tank.Seat) { problems.Add("not in the tank"); finish(); return; }
                bot.eyes.NetworkUpdate(Quaternion.LookRotation(wall.transform.position + Vector3.up * 1.5f - bot.eyes.position));
                later(1.5f, () =>
                {
                    start = tank.transform.position;
                    full = wall.health;
                    press(BUTTON.FIRE_SECONDARY);
                });
                later(2.5f, () =>
                {
                    if (wall.health >= full || wall.lastAttacker != bot) problems.Add("machine gun: wall " + wall.health + " of " + full + ", attacker " + wall.lastAttacker);
                    full = wall.health;
                    press(BUTTON.FIRE_PRIMARY);
                });
                later(3.2f, () =>
                {
                    if (wall.health >= full && !wall.IsDestroyed) problems.Add("the cannon does not hit, tank at " + (tank.transform.position - at) + " tilt " + Vector3.Angle(tank.transform.up, Vector3.up).ToString("0") + ", barrel off by " + Vector3.Angle(((BradleyAPC)tank.Body).CannonMuzzle.forward, wall.transform.position + Vector3.up * 1.5f - ((BradleyAPC)tank.Body).CannonMuzzle.position).ToString("0.0") + ", shells " + BaseNetworkable.serverEntities.OfType<TimedExplosive>().Count(x => x.creatorEntity == bot));
                    press(BUTTON.FORWARD);
                });
                later(5f, () =>
                {
                    float moved = Vector3.Dot(tank.transform.position - start, Vector3.forward);
                    info += ", tank " + moved.ToString("0.0") + " m";
                    if (moved < 2f) problems.Add("the tank does not drive");
                    if ((tank.Body as BradleyAPC).DoAI || (tank.Body as BradleyAPC).targetList.Count > 0) problems.Add("tank AI is on");
                    float healthy = bot.health;
                    bot.Hurt(20f);
                    if (bot.health < healthy) problems.Add("the driver takes damage");
                    press(0);
                    tank.Seat.RPC_WantsDismount(new BaseEntity.RPCMessage { player = bot });
                    if (bot.isMounted || bot.IsDead()) problems.Add("Space does not leave the tank");
                    Board(tank, bot);
                    tank.Body.DieInstantly();
                    if (bot.isMounted || bot.IsDead() || _rides.Contains(tank)) problems.Add("the driver is stuck in the wreck");
                    // what is left of it
                    var junk = new List<BaseEntity>();
                    Vis.Entities(at, 60f, junk);
                    made.AddRange(junk.Where(e => e != null && (e is FireBall || e is LootContainer || e is ServerGib || e is MapMarker)));

                    heli = Spawn("patrol", id, at + Vector3.right * 100f, Vector3.forward, 1, true)[0];
                    Board(heli, bot);
                    if (heli.Driver != bot) { problems.Add("not in the helicopter"); finish(); return; }
                    start = heli.transform.position;
                    press(BUTTON.FORWARD | BUTTON.JUMP | BUTTON.FIRE_SECONDARY);
                    bot.eyes.NetworkUpdate(Quaternion.Euler(20f, 0f, 0f));
                    later(2f, () =>
                    {
                        var went = heli.transform.position - start;
                        info += ", helicopter " + went.z.ToString("0") + " m ahead and " + went.y.ToString("0") + " m up";
                        if (went.z < 10f || went.y < 3f) problems.Add("the helicopter does not fly");
                        if ((heli.Body as PatrolHelicopter).myAI.enabled) problems.Add("helicopter AI is on");
                        var rockets = BaseNetworkable.serverEntities.OfType<TimedExplosive>().Where(x => x.creatorEntity == bot).ToList();
                        info += ", " + rockets.Count + " rockets";
                        if (rockets.Count < 3) problems.Add("no rockets");
                        made.AddRange(rockets.Cast<BaseEntity>());
                        press(0);
                        bot.EnsureDismounted();
                        if (bot.isMounted || bot.IsDead() || heli.Driver != null) problems.Add("getting out of the helicopter");
                        Board(heli, bot);
                        heli.Seat.RPC_WantsDismount(new BaseEntity.RPCMessage { player = bot });
                        if (heli.Driver != bot) problems.Add("Space throws the pilot out");
                        heli.Body.health = 10f;
                        heli.Body.Hurt(20f);
                        later(0.3f, () =>
                        {
                            if (bot.isMounted || bot.IsDead() || !(heli.Body as PatrolHelicopter).myAI.enabled) problems.Add("shot down: the pilot is stuck or it does not fall");
                            Remove(heli);
                            heli = Spawn("patrol", id, at, Vector3.forward, 1, true)[0];
                            Board(heli, bot);
                            Remove(heli);
                            if (bot.isMounted || bot.IsDead()) problems.Add("clear leaves the pilot stuck");
                            finish();
                        });
                    });
                });
            });
        }
    }
}
