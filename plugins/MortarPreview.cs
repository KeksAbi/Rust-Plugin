using System;
using System.Collections.Generic;
using System.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("MortarPreview", "Alex", "1.0.0")]
    [Description("Shows whoever operates a mortar the flight path of the shell, the impact point and the area its random spread covers")]
    public class MortarPreview : RustPlugin
    {
        [PluginReference] private Plugin Lobby;

        private const string InRaids = "Works in raid rooms";
        private const string Blue = "assets/bundled/prefabs/modding/events/twitch/br_sphere.prefab", Red = "assets/bundled/prefabs/modding/events/twitch/br_sphere_red.prefab";
        private const float Tick = 0.15f;
        private const float Refresh = 1f;            // also without a new aim: the last shell may have opened a wall
        private const int PathDots = 20;
        private const int Layers = 2;                // the spheres are see-through, two in one place have more colour
        private static readonly Vector2[] Edge =     // the shell lands anywhere in a rectangle: x = to the side, y = near to far
        {
            new Vector2(-1, -1), new Vector2(0, -1), new Vector2(1, -1), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1), new Vector2(-1, 1), new Vector2(-1, 0)
        };

        private class View
        {
            public BasePlayer Player;
            public Mortar Gun;
            public List<SphereEntity[]> Balls = new List<SphereEntity[]>();     // path, impact, edge of the spread
            public Vector3 Pos, Dir;                 // the aim that is drawn
            public ItemDefinition Ammo;
            public float Next;
        }

        private struct Shot
        {
            public Vector3 End;                      // where the shell explodes
            public BaseEntity Hit;                   // null: ground, water or nothing
            public bool Landed;                      // false: the fuse ends in the air
            public float Time;
        }

        private readonly Dictionary<ulong, View> _views = new Dictionary<ulong, View>();
        private HashSet<ulong> _off = new HashSet<ulong>();
        private Timer _tick;
        private BasePlayer _bot;                     // mortar.test, has no connection

        // ---------- start and end ----------

        protected override void LoadDefaultConfig() => Config[InRaids] = true;

        private void Init()
        {
            Unsubscribe(nameof(CanNetworkTo));       // asked for every entity and player, so only while somebody aims
            _off = Interface.Oxide.DataFileSystem.ReadObject<HashSet<ulong>>(Name) ?? _off;
        }

        private void OnServerInitialized()
        {
            foreach (var player in BasePlayer.activePlayerList) Begin(player, player.GetMounted() as Mortar);
        }

        private void Unload()
        {
            foreach (var id in _views.Keys.ToList()) End(id);
        }

        private void OnEntityMounted(BaseMountable seat, BasePlayer player) => Begin(player, seat as Mortar);

        private void OnEntityDismounted(BaseMountable seat, BasePlayer player)
        {
            if (seat is Mortar && player != null) End(player.userID);
        }

        [ChatCommand("mortar")]
        private void CmdMortar(BasePlayer player, string command, string[] args)
        {
            bool on = _off.Contains(player.userID);
            Switch(player, on);
            SendReply(player, on ? "Mortar preview on: blue = flight path, big red = impact, small red = edge of the spread." : "Mortar preview off. /mortar turns it on again.");
        }

        private void Switch(BasePlayer player, bool on)
        {
            if (on) _off.Remove(player.userID); else _off.Add(player.userID);
            if (player != _bot) Interface.Oxide.DataFileSystem.WriteObject(Name, _off);
            if (on) Begin(player, player.GetMounted() as Mortar); else End(player.userID);
        }

        private void Begin(BasePlayer player, Mortar gun)
        {
            if (gun == null || player == null || _off.Contains(player.userID)) return;
            if (Config[InRaids] is bool raids && !raids && Lobby?.Call("IsRaidRoom", player) is bool inRaid && inRaid) return;
            End(player.userID);
            if (_views.Count == 0)
            {
                Subscribe(nameof(CanNetworkTo));
                _tick = timer.Every(Tick, UpdateAll);
            }
            _views[player.userID] = new View { Player = player, Gun = gun };
        }

        private void End(ulong id)
        {
            View view;
            if (!_views.TryGetValue(id, out view)) return;
            _views.Remove(id);
            foreach (var ball in view.Balls.SelectMany(b => b)) if (ball != null && !ball.IsDestroyed) ball.Kill();
            if (_views.Count > 0) return;
            _tick?.Destroy();
            Unsubscribe(nameof(CanNetworkTo));
        }

        // ---------- drawing ----------

        // ddraw lines need admin on the client. Spheres are ordinary entities, so everybody can see them, and here only their owner gets them.
        private object CanNetworkTo(BaseNetworkable entity, BasePlayer player)
        {
            var owner = (entity as SphereEntity)?.creatorEntity;
            return owner is BasePlayer && owner != player ? (object)false : null;
        }

        private void UpdateAll()
        {
            foreach (var pair in _views.ToList())
            {
                var p = pair.Value.Player;
                // the hook misses some ways out, for example a destroyed mortar
                if (p == null || p.IsDead() || !p.IsConnected && p != _bot || pair.Value.Gun == null || p.GetMounted() != pair.Value.Gun) End(pair.Key);
                else Draw(pair.Value);
            }
        }

        private void Draw(View view)
        {
            var from = view.Gun.FirePoint;
            var ammo = view.Gun.GetDisplayedAmmoType(view.Player);
            if (Time.realtimeSinceStartup < view.Next && ammo == view.Ammo && Vector3.Angle(from.forward, view.Dir) < 0.05f && Vector3.Distance(from.position, view.Pos) < 0.02f) return;
            view.Next = Time.realtimeSinceStartup + Refresh;
            view.Ammo = ammo;
            view.Dir = from.forward;
            view.Pos = from.position;

            var shell = ShellOf(view.Gun, ammo);
            if (shell == null) return;
            var path = new List<Vector3>();
            var shot = Fly(view.Gun, shell, view.Player, Vector2.zero, path);
            var spread = Spread(view.Gun);
            for (int i = 0; i < PathDots; i++)
            {
                float at = (i + 1f) / (PathDots + 1f) * (path.Count - 1);
                int a = (int)at;
                Put(view, i, Vector3.Lerp(path[a], path[Mathf.Min(a + 1, path.Count - 1)], at - a), Blue, 0.2f + 0.8f * i / PathDots);     // farther away, so bigger
            }
            Put(view, PathDots, shot.End, Red, 1.5f);
            for (int i = 0; i < Edge.Length; i++) Put(view, PathDots + 1 + i, Fly(view.Gun, shell, view.Player, Vector2.Scale(Edge[i], spread)).End, Red, 0.7f);
        }

        private static void Put(View view, int index, Vector3 at, string prefab, float width)
        {
            if (index < view.Balls.Count)
            {
                foreach (var ball in view.Balls[index])
                {
                    if (ball == null || ball.IsDestroyed || Vector3.Distance(ball.transform.position, at) < 0.02f) continue;
                    ball.transform.position = at;
                    ball.InvalidateNetworkCache();
                    ball.SendNetworkUpdate_Position();
                }
                return;
            }
            var balls = new SphereEntity[Layers];
            for (int i = 0; i < Layers; i++)
            {
                var ball = balls[i] = (SphereEntity)GameManager.server.CreateEntity(prefab, at);
                ball.enableSaving = false;
                ball.creatorEntity = view.Player;
                ball.globalBroadcast = true;                              // the impact can be farther away than entities are normally sent
                ball.shouldFilterSubscribers = true;                      // position updates ask CanNetworkTo as well
                ball.currentRadius = ball.lerpRadius = width;             // the game's "radius" is the width
                ball.Spawn();
            }
            view.Balls.Add(balls);
        }

        // ---------- ballistics ----------

        private static ServerProjectile ShellOf(Mortar gun, ItemDefinition ammo)
        {
            var mod = ammo == null ? null : ammo.GetComponent<ItemModProjectile>();
            return mod == null ? null : mod.GetOverrideProjectile(gun).Get()?.GetComponent<ServerProjectile>();
        }

        // Mortar.GetRandomFireOffset: at most this far to the side (x) and near or far (y)
        private static Vector2 Spread(Mortar gun)
        {
            float pitch = gun.GetPitch01(), most = gun.distanceRandomnessCurve.Evaluate(pitch);
            return new Vector2(Mathf.Abs(most * gun.distanceRandomnessXCurve.Evaluate(pitch)), Mathf.Abs(most * gun.distanceRandomnessZCurve.Evaluate(pitch)));
        }

        // The same steps as the game: Mortar.Fire, BaseMountable.FireProjectile, then ServerProjectile.DoMovement once per physics tick.
        // The order inside a tick matters (it moves along the old direction), a parabola formula would be off.
        private static Shot Fly(Mortar gun, ServerProjectile shell, BasePlayer shooter, Vector2 offset, List<Vector3> path = null)
        {
            Vector3 dir = gun.FirePoint.forward, pos = gun.FirePoint.position;
            RaycastHit near;
            pos += dir * (Physics.Raycast(pos, dir, out near, 0.25f, shell.mask) ? near.distance - 0.1f : 0.25f);
            float speed = gun.GetRequiredVelocity(offset.y);
            var v = shell.initialVelocity + dir * shell.speed;
            v += dir * Mathf.Max(0f, speed - Vector3.Dot(v, dir));

            // Mortar.ApplyLateralCurve: a push to the side
            var flat = new Vector3(dir.x, 0f, dir.z);
            float curve = speed * flat.magnitude > 0.001f ? gun.GetDesiredDistance() / (speed * flat.magnitude) : 0f;
            var push = curve > 0.001f ? Vector3.Cross(Vector3.up, flat.normalized) * (2f * offset.x / (curve * curve)) : Vector3.zero;

            var bomb = shell.GetComponent<TimedExplosive>();
            float dt = Time.fixedDeltaTime, fuse = bomb == null ? 30f : Mathf.Min(bomb.timerAmountMin, 30f);
            var shot = new Shot();
            var hits = Facepunch.Pool.Get<List<RaycastHit>>();
            dir = v.normalized;
            path?.Add(pos);
            while (!shot.Landed && shot.Time < fuse)
            {
                shot.Time += dt;
                v += Physics.gravity * (shell.gravityModifier * dt);
                if (curve > 0f) { v += push * dt; curve -= dt; }
                float step = v.magnitude * dt;
                hits.Clear();
                GamePhysics.TraceAll(new Ray(pos, v.normalized), shell.radius, hits, step + shell.scanRange, shell.mask, QueryTriggerInteraction.Ignore);
                foreach (var hit in hits)
                {
                    var entity = hit.GetEntity();
                    if (entity != null && entity == shooter || shell.IgnoreAI && shell.IsAnIgnoredAI(entity) || !shell.IsShootable(hit)) continue;
                    shot.Landed = true;
                    shot.Hit = entity;
                    step = Mathf.Max(0f, hit.distance - 0.1f);
                    break;
                }
                pos += dir * step;
                dir = v.normalized;
                path?.Add(pos);
            }
            Facepunch.Pool.FreeUnmanaged(ref hits);
            shot.End = pos;
            return shot;
        }

        // ---------- self-check ----------

        private class Landing : MonoBehaviour
        {
            public Action<Vector3> Done;
            private void OnDestroy() => Done?.Invoke(transform.position);
        }

        // RCON: a mortar on a platform far from everything, a bot fires real shells (without damage) at several aims.
        // Every shell must land where it was predicted: per aim one without the game's random offset, the others with the offset the game rolls.
        [ConsoleCommand("mortar.test")]
        private void CcMortarTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null || _bot != null) return;
            var keep = BaseNetworkable.serverEntities.OfType<BaseEntity>().Where(e => e.OwnerID != 0 || e is BasePlayer).Select(e => e.transform.position).ToList();
            Vector3 at = Vector3.zero;
            float room = 0f;
            for (int x = 1; x < 20; x++)
                for (int z = 1; z < 20; z++)
                {
                    var p = TerrainMeta.Position + new Vector3(TerrainMeta.Size.x * x / 20f, 0f, TerrainMeta.Size.z * z / 20f);
                    float d = keep.Count == 0 ? 9999f : keep.Min(k => Vector3Ex.Distance2D(k, p));
                    if (arg.GetString(0) == "sea" && TerrainMeta.HeightMap.GetHeight(p) > -5f) continue;
                    if (d > room) { room = d; at = p; }
                }
            at.y = WaterLevel.GetWaterOrTerrainSurface(at, false, false, null) + 5f;

            var bad = new List<string>();
            var info = "";
            var made = new List<BaseEntity>();
            var shells = new HashSet<TimedExplosive>();
            Mortar gun = null;
            int flying = 0, landed = 0;
            float worst = 0f, worstRandom = 0f;
            Func<string, Vector3, BaseEntity> put = (prefab, p) =>
            {
                var e = GameManager.server.CreateEntity(prefab, p);
                e.enableSaving = false;
                if (e is StabilityEntity) ((StabilityEntity)e).grounded = true;
                e.Spawn();
                made.Add(e);
                return e;
            };
            Func<int> balls = () => BaseNetworkable.serverEntities.OfType<SphereEntity>().Count(s => s.creatorEntity == _bot);
            Action finish = () =>
            {
                End(_bot.userID);
                if (balls() != 0) bad.Add("markers left over");
                _off.Remove(_bot.userID);
                foreach (var s in shells) if (s != null && !s.IsDestroyed) s.Kill();
                foreach (var e in made) if (e != null && !e.IsDestroyed) e.Kill();
                _bot = null;
                Puts("mortar.test: " + (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad)) + "; " + landed + " shells, worst deviation " + worst.ToString("0.00") + " m at the centre, " + worstRandom.ToString("0.00") + " m with the random offset known" + info);
            };
            Action<float, Action> later = (seconds, act) => timer.Once(seconds, () =>
            {
                if (_bot == null) return;
                try { act(); }
                catch (Exception ex) { bad.Add(ex.ToString()); finish(); }
            });

            for (int x = -2; x <= 2; x++) for (int z = -2; z <= 2; z++) put("assets/prefabs/building core/foundation/foundation.prefab", at + new Vector3(x * 3f, 0f, z * 3f));
            Physics.SyncTransforms();
            _bot = (BasePlayer)put("assets/prefabs/player/player.prefab", at + new Vector3(0f, 0.1f, -3f));
            _bot.userID = 992;
            var other = (BasePlayer)put("assets/prefabs/player/player.prefab", at + new Vector3(5f, 0.1f, -5f));
            var spawned = put("assets/prefabs/deployable/mortar/mortar.entity.prefab", at);
            gun = spawned as Mortar;
            if (gun == null) { bad.Add("mortar.entity.prefab is a " + spawned.GetType().Name + ", not a Mortar"); finish(); return; }
            if (room < gun.minMaxDistance.y + 50f) { bad.Add("no free place, " + room.ToString("0") + " m"); finish(); return; }
            info += "; range " + gun.minMaxDistance + " m, pitch " + gun.pitchClamp + ", at " + at + ", " + room.ToString("0") + " m from player things";
            Physics.SyncTransforms();

            Action<string, bool> fire = (name, centre) =>
            {
                var shell = ShellOf(gun, gun.magazine.ammoType);
                var spread = Spread(gun);
                var random = gun.distanceRandomnessCurve;
                if (centre) gun.distanceRandomnessCurve = AnimationCurve.Constant(0f, 1f, 0f);
                var dice = UnityEngine.Random.state;                       // Fire rolls the same offset again
                var offset = gun.GetRandomFireOffset();
                UnityEngine.Random.state = dice;
                var shot = Fly(gun, shell, _bot, offset);
                gun.Fire(_bot);
                gun.distanceRandomnessCurve = random;
                gun.SetHealth(gun.MaxHealth());                            // every shot wears it down
                if (Mathf.Abs(offset.x) > spread.x || Mathf.Abs(offset.y) > spread.y) bad.Add(name + ": offset " + offset + " is more than the spread " + spread);
                if (centre) info += "\n  " + name + ": " + Vector3Ex.Distance2D(shot.End, gun.transform.position).ToString("0") + " m, " + shot.Time.ToString("0.0") + " s, " + (!shot.Landed ? "in the air" : shot.Hit != null ? shot.Hit.ShortPrefabName : shot.End.y - TerrainMeta.HeightMap.GetHeight(shot.End) < 1f ? "ground" : "water or rock") + ", spread " + spread.x.ToString("0.0") + " x " + spread.y.ToString("0.0") + " m";
                var bomb = BaseNetworkable.serverEntities.OfType<TimedExplosive>().FirstOrDefault(e => e.creatorEntity == _bot && !shells.Contains(e));
                if (bomb == null) { bad.Add(name + ": no shell"); return; }
                shells.Add(bomb);
                bomb.damageTypes.Clear();
                flying++;
                bomb.gameObject.AddComponent<Landing>().Done = end =>
                {
                    flying--;
                    landed++;
                    float off = Vector3.Distance(end, shot.End);
                    if (centre) worst = Mathf.Max(worst, off); else worstRandom = Mathf.Max(worstRandom, off);
                    if (off > 0.5f) bad.Add(name + " offset " + offset + ": " + off.ToString("0.0") + " m off, at " + end + " instead of " + shot.End + " (" + shot.Hit + ")");
                };
            };
            Action<float, float> aim = (part, yaw) => gun.aimDir = Quaternion.Euler(Mathf.Lerp(gun.pitchClamp.x, gun.pitchClamp.y, part), yaw, 0f) * Vector3.forward;

            later(0.5f, () =>
            {
                gun.MountPlayer(_bot);
                if (!_views.ContainsKey(_bot.userID)) { bad.Add("mounting does not start the preview"); finish(); }
            });
            float when = 1f;
            for (int i = 0; i < 5; i++)
            {
                int n = i;
                later(when, () => { gun.AdminReload(n % 2); aim(n / 4f, n * 20f - 40f); });
                later(when + 1f, () =>
                {
                    if (_bot.GetMounted() != gun) { bad.Add("the bot fell off the mortar"); finish(); return; }
                    var name = "aim " + n + " (" + gun.magazine.ammoType.shortname + ")";
                    fire(name, true);
                    for (int k = 0; k < 5; k++) fire(name, false);
                });
                when += 1.2f;
            }
            later(when, () => { gun.AdminReload(0); aim(0.5f, 90f); });     // not where shells are still coming down: a roof goes up there
            later(when + 1f, () =>
            {
                // what the operator sees
                var view = _views[_bot.userID];
                var shell = ShellOf(gun, gun.GetDisplayedAmmoType(_bot));
                info += "\n  shell speed " + shell.speed + ", gravity " + shell.gravityModifier + ", drag " + shell.drag + " (the game never uses it), radius " + shell.radius + ", swim " + shell.swimScale + ", fuse " + shell.GetComponent<TimedExplosive>().timerAmountMin + " s";
                if (balls() != (PathDots + 1 + Edge.Length) * Layers) bad.Add(balls() + " markers");
                if (Vector3.Distance(view.Balls[PathDots][0].transform.position, Fly(gun, shell, _bot, Vector2.zero).End) > 0.3f) bad.Add("the impact marker is not at the impact");
                var mark = view.Balls[PathDots][0];
                if (CanNetworkTo(mark, other) as bool? != false || CanNetworkTo(mark, _bot) != null) bad.Add("wrong player sees the markers");
                if (view.Balls.Any(b => b[0].GetComponentsInChildren<Collider>().Any(c => !c.isTrigger && (shell.mask & 1 << c.gameObject.layer) != 0))) bad.Add("the markers stop shells");
                var watch = System.Diagnostics.Stopwatch.StartNew();
                for (int k = 0; k < 20; k++) { view.Next = 0f; Draw(view); }
                info += ", one update " + (watch.Elapsed.TotalMilliseconds / 20).ToString("0.00") + " ms";

                // a roof in the way
                var path = new List<Vector3>();
                var free = Fly(gun, shell, _bot, Vector2.zero, path);
                var over = path.Last(p => p.y > free.End.y + 8f);
                for (int x = -1; x <= 1; x++) for (int z = -1; z <= 1; z++) put("assets/prefabs/building core/floor/floor.prefab", over + new Vector3(x * 3f, 0f, z * 3f));
                Physics.SyncTransforms();
                if (!(Fly(gun, shell, _bot, Vector2.zero).Hit is BuildingBlock)) bad.Add("the roof is not noticed");
                fire("roof", true);

                Switch(_bot, false);
                if (balls() != 0 || _views.ContainsKey(_bot.userID)) bad.Add("/mortar does not remove the markers");
                Switch(_bot, true);
                UpdateAll();
                if (balls() == 0) bad.Add("/mortar does not bring the markers back");
                gun.DismountPlayer(_bot);
                if (balls() != 0) bad.Add("markers stay after getting off");
                gun.MountPlayer(_bot);
                UpdateAll();
                if (balls() == 0) bad.Add("no markers after getting on again");
            });
            float end = Time.realtimeSinceStartup + 50f;
            Action wait = null;
            wait = () =>
            {
                if (flying > 0 && Time.realtimeSinceStartup < end) { later(0.5f, wait); return; }
                if (flying > 0) bad.Add(flying + " shells never landed");
                _bot.DieInstantly();
                UpdateAll();
                var left = new List<BaseEntity>();
                Vis.Entities(at, 30f, left);
                made.AddRange(left.Where(e => e is BaseCorpse || e is DroppedItemContainer).Distinct());
                if (balls() != 0) bad.Add("markers stay after death");
                finish();
            };
            later(when + 1.5f, wait);
        }
    }
}
