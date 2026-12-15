using System;
using System.Collections.Generic;
using System.Linq;
using Oxide.Core;
using Oxide.Game.Rust.Cui;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Aim Trainer", "Alex", "1.0.0")]
    [Description("Shot map on a body (dots, heatmap from many shots), the weapon's recoil path and your mouse path, per weapon over the last 5 minutes")]
    public class AimTrainer : RustPlugin
    {
        // ---------- knobs ----------

        private const float Window = 300f;              // shots older than this drop out
        private const float Refresh = 1f / 3f;          // panel redraw while something changed (3x per second)
        private const int HeatFrom = 61;                // from this many shots the body shows a heatmap instead of dots
        private const float SprayGap = 0.4f;            // no shot for this long ends a spray
        private const float TargetRadius = 1.0f;        // a bullet passing this close to a body counts for that body
        private const float MaxRange = 300f;
        private const float HitSlack = 0.3f;            // a hit report may come this long after the bullet's flight time
        private const float Bin = 0.05f;                // heatmap cell in metres
        private const float HeatRedraw = 1f;            // the heatmap costs ~13 ms to draw, so at most once per second
        private const float DuckStretch = 1.45f;        // ponytail: a crouched body is stretched to standing height by one factor, per-bone mapping if it looks off
        private const int CalibSprays = 3, CalibMinShots = 10;
        private const float EstimateScale = 0.2f;       // recoil units to degrees until /aim kalib measured the weapon
        private const string Root = "AimTrainer", TextUi = "AimTrainer.Text";

        // panel on screen, above the vitals at the bottom right
        private const string PanelMin = "0.775 0.15", PanelMax = "0.995 0.87";

        // image slots: body, bullets, mouse (sizes keep the aspect of their place in the panel)
        private const int BodyW = 240, BodyH = 500, BoxW = 200, BoxH = 190;
        private const float PxPerM = 240f, FeetY = 490f;
        private static readonly string[] SlotMin = { "0.02 0.365", "0.02 0.07", "0.51 0.07" };
        private static readonly string[] SlotMax = { "0.47 0.865", "0.49 0.295", "0.98 0.295" };

        private static readonly string[] ZoneNames = { "Kopf", "Brust", "Bauch", "Arme / Beine", "Daneben" };
        private static readonly string[] ZoneColors = { "1 0.82 0.3 1", "1 0.48 0.1 1", "1 0.62 0.3 1", "0.79 0.72 0.64 1", "0.42 0.45 0.5 1" };
        private static readonly Color32[] Ramp = { new Color32(58, 91, 217, 255), new Color32(34, 163, 154, 255), new Color32(227, 197, 58, 255), new Color32(255, 122, 26, 255), new Color32(255, 45, 45, 255) };
        private static readonly string[] RampCui = { "0.23 0.36 0.85 1", "0.13 0.64 0.6 1", "0.89 0.77 0.23 1", "1 0.48 0.1 1", "1 0.18 0.18 1" };
        private static readonly float[] Steps = { 0.01f, 0.02f, 0.04f, 0.07f };
        private static readonly string[] Legend = { "unter 1 %", "1 – 2 %", "2 – 4 %", "4 – 7 %", "über 7 %" };

        private const string Bg = "0.06 0.07 0.09 0.94", Card = "0.12 0.13 0.16 0.96", Accent = "1 0.48 0.1 1", Text = "0.93 0.94 0.96 1", Muted = "0.6 0.63 0.68 1";

        // ---------- state ----------

        private class Shot { public float Time, X, Y; public int Zone; }

        private class Flying { public Shot Shot; public BasePlayer Target; public Vector3 Origin, Dir, Feet0; public float Speed, Gravity, Fired, Arrive, Due; }

        private class Spray
        {
            public bool Ads;
            public float Last;
            public Vector2 Aim0;                                         // yaw, pitch at the first shot
            public readonly List<Vector2> Net = new List<Vector2>();     // aim since the first shot, x right, y up, degrees, one per input tick
            public readonly List<float> At = new List<float>();          // time of each Net sample
            public readonly List<Vector2> ShotNet = new List<Vector2>(); // aim at each shot
            public readonly List<float> ShotAt = new List<float>();      // time of each shot
        }

        private class State
        {
            public bool Off, Visible;
            public string Weapon;
            public readonly List<Shot> Shots = new List<Shot>();
            public readonly Dictionary<int, Flying> InAir = new Dictionary<int, Flying>();
            public Spray Spray, LastSpray;
            public int ShotsVersion, SprayVersion, DrawnShots = -1, DrawnSpray = -1, Serial;
            public float BodyAt;
            public int CalibLeft;
            public List<List<Vector2>> CalibRuns;
            public readonly string[] Live = new string[3];
            public readonly uint[] Crc = new uint[3];
        }

        private readonly Dictionary<ulong, State> _states = new Dictionary<ulong, State>();
        private Dictionary<string, List<float[]>> _patterns = new Dictionary<string, List<float[]>>();   // "rifle.ak|ads": measured aim per shot
        private readonly Dictionary<ItemModProjectile, float> _gravity = new Dictionary<ItemModProjectile, float>();
        private readonly RaycastHit[] _hits = new RaycastHit[32];
        private int _playerMask;

        // ---------- lifecycle ----------

        private void OnServerInitialized()
        {
            _playerMask = LayerMask.GetMask("Player (Server)");
            _patterns = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, List<float[]>>>("AimTrainer_Patterns") ?? new Dictionary<string, List<float[]>>();
            timer.Every(Refresh, Tick);
        }

        private void Unload()
        {
            foreach (var p in BasePlayer.activePlayerList) CuiHelper.DestroyUi(p, Root);
            foreach (var st in _states.Values) RemoveFiles(st);
        }

        private void OnPlayerDisconnected(BasePlayer player)
        {
            ulong id = player.userID;
            State st;
            if (_states.TryGetValue(id, out st)) { RemoveFiles(st); _states.Remove(id); }
        }

        private void RemoveFiles(State st)
        {
            for (int i = 0; i < 3; i++) { uint crc = st.Crc[i]; st.Crc[i] = 0; DropFile(crc); }
        }

        // a picture is stored under its own crc, the way the client asks for it; one still shown by anybody stays
        private void DropFile(uint crc)
        {
            if (crc == 0 || _states.Values.Any(s => s.Crc.Contains(crc))) return;
            FileStorage.server.Remove(CommunityEntity.ServerInstance.net.ID, crc);
        }

        private State StateOf(BasePlayer player)
        {
            ulong id = player.userID;
            State st;
            if (!_states.TryGetValue(id, out st)) _states[id] = st = new State();
            return st;
        }

        private static bool Human(BasePlayer p)
        {
            if (p == null || p.IsNpc || !p.IsConnected) return false;
            ulong id = p.userID;
            return id.IsSteamId();
        }

        // ---------- weapon change ----------

        private void OnActiveItemChanged(BasePlayer player, Item oldItem, Item newItem)
        {
            if (!Human(player) || newItem == null || !(newItem.GetHeldEntity() is BaseProjectile)) return;
            var st = StateOf(player);
            if (st.Weapon != newItem.info.shortname) Reset(player, st, newItem.info.shortname);
        }

        private void Reset(BasePlayer player, State st, string weapon)
        {
            st.Weapon = weapon;
            st.Shots.Clear();
            st.InAir.Clear();
            st.Spray = st.LastSpray = null;
            st.ShotsVersion++;
            st.SprayVersion++;
            Hide(player, st);
        }

        // ---------- shots ----------

        private void OnWeaponFired(BaseProjectile gun, BasePlayer player, ItemModProjectile mod, ProtoBuf.ProjectileShoot shoot)
        {
            if (gun == null || !Human(player)) return;
            var st = StateOf(player);
            if (st.Off) return;
            var item = gun.GetItem();
            if (item != null && st.Weapon != item.info.shortname) Reset(player, st, item.info.shortname);
            float now = Time.realtimeSinceStartup;

            // spray: a new one after a pause
            var aim = AimOf(player);
            if (st.Spray == null || now - st.Spray.Last > SprayGap)
            {
                EndSpray(player, st);
                st.Spray = new Spray { Aim0 = aim, Ads = player.modelState != null && player.modelState.aiming };
            }
            var spray = st.Spray;
            spray.Last = now;
            spray.ShotNet.Add(NetOf(spray, aim));
            spray.ShotAt.Add(now);
            spray.Net.Add(NetOf(spray, aim));
            spray.At.Add(now);
            st.SprayVersion++;

            if (shoot == null || shoot.projectiles == null) return;
            float gravity = GravityOf(mod);
            foreach (var p in shoot.projectiles)
            {
                float speed = p.startVel.magnitude;
                if (speed < 1f) continue;
                Vector3 dir = p.startVel / speed;
                float distance;
                var target = FindTarget(player, p.startPos, dir, out distance);
                if (target == null) continue;
                float arrive = now + distance / speed;
                st.InAir[p.projectileID] = new Flying { Shot = new Shot { Time = now }, Target = target, Origin = p.startPos, Dir = dir, Speed = speed, Gravity = gravity, Feet0 = target.transform.position, Fired = now, Arrive = arrive, Due = arrive + HitSlack };
            }
        }

        private void OnPlayerInput(BasePlayer player, InputState input)
        {
            if (player == null) return;
            ulong id = player.userID;
            State st;
            if (!_states.TryGetValue(id, out st)) return;
            var spray = st.Spray;
            if (spray == null || Time.realtimeSinceStartup - spray.Last > SprayGap || spray.Net.Count > 900) return;
            spray.Net.Add(NetOf(spray, AimOf(player)));
            spray.At.Add(Time.realtimeSinceStartup);
        }

        private void OnPlayerAttack(BasePlayer attacker, HitInfo info)
        {
            if (attacker == null || info == null) return;
            ulong id = attacker.userID;
            State st;
            Flying f;
            if (!_states.TryGetValue(id, out st) || !st.InAir.TryGetValue(info.ProjectileID, out f)) return;
            var victim = info.HitEntity as BasePlayer;
            if (victim == null || victim == attacker) return;          // walls and floors: the bullet is placed as a miss later
            st.InAir.Remove(info.ProjectileID);
            Place(victim, victim.transform.position, attacker.eyes.position, info.HitPositionWorld, out f.Shot.X, out f.Shot.Y);
            f.Shot.Zone = ZoneOf(info, f.Shot.Y);
            st.Shots.Add(f.Shot);
            st.ShotsVersion++;
        }

        // misses: where the bullet crossed the target's plane, with drop, against where the target stands when it arrives
        private static void Land(State st, Flying f, float now)
        {
            var body = f.Target;
            if (body == null || body.IsDestroyed || body.IsDead()) return;
            // runners move: where the body stood when the bullet arrived, between where it stood at the shot and now
            Vector3 feet = Vector3.Lerp(f.Feet0, body.transform.position, now > f.Fired ? Mathf.Clamp01((f.Arrive - f.Fired) / (now - f.Fired)) : 1f), fwd = feet - f.Origin;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.01f) return;
            fwd.Normalize();
            float along = Vector3.Dot(f.Dir, fwd);
            if (along < 0.05f) return;
            float t = Vector3.Dot(feet - f.Origin, fwd) / along;
            float flight = t / f.Speed;
            Vector3 point = f.Origin + f.Dir * t + Vector3.down * (0.5f * 9.81f * f.Gravity * flight * flight);
            Place(body, feet, f.Origin, point, out f.Shot.X, out f.Shot.Y);
            if (Mathf.Abs(f.Shot.X) > 1.5f || f.Shot.Y < -0.5f || f.Shot.Y > 2.6f) return;   // not about this target any more
            f.Shot.Zone = 4;
            st.Shots.Add(f.Shot);
            st.ShotsVersion++;
        }

        // x: right of the body as the shooter sees it, y: height above the feet, metres
        private static void Place(BasePlayer body, Vector3 feet, Vector3 eye, Vector3 point, out float x, out float y)
        {
            Vector3 fwd = feet - eye;
            fwd.y = 0f;
            fwd = fwd.sqrMagnitude > 0.0001f ? fwd.normalized : Vector3.forward;
            var right = Vector3.Cross(Vector3.up, fwd);
            var d = point - feet;
            x = Vector3.Dot(d, right);
            y = d.y;
            if (body.modelState != null && body.modelState.ducked) y *= DuckStretch;
        }

        private static int ZoneOf(HitInfo info, float y)
        {
            if (info.isHeadshot) return 0;
            string bone = StringPool.Get(info.HitBone) ?? "";
            if (bone.Contains("spine3") || bone.Contains("spine4") || bone.Contains("clavicle") || bone.Contains("neck")) return 1;
            if (bone.Contains("spine1") || bone.Contains("spine2") || bone.Contains("pelvis")) return 2;
            if (bone.Length > 0 && bone != "N/A") return 3;
            return y > 1.45f ? 0 : y > 1.1f ? 1 : y > 0.85f ? 2 : 3;
        }

        private BasePlayer FindTarget(BasePlayer shooter, Vector3 origin, Vector3 dir, out float distance)
        {
            distance = 0f;
            BasePlayer best = null;
            float bestOff = float.MaxValue;
            int n = Physics.SphereCastNonAlloc(origin, TargetRadius, dir, _hits, MaxRange, _playerMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                var body = _hits[i].collider != null ? _hits[i].collider.ToBaseEntity() as BasePlayer : null;
                if (body == null || body == shooter || body.IsDead()) continue;
                // the body whose middle the bullet passes closest, not the first one it grazes
                float off = Vector3.Cross(dir, body.transform.position + Vector3.up - origin).magnitude;
                if (off >= bestOff) continue;
                best = body;
                bestOff = off;
            }
            if (best != null) distance = Vector3.Distance(origin, best.transform.position);
            return best;
        }

        private float GravityOf(ItemModProjectile mod)
        {
            if (mod == null) return 1f;
            float g;
            if (_gravity.TryGetValue(mod, out g)) return g;
            var projectile = mod.projectileObject != null && mod.projectileObject.Get() != null ? mod.projectileObject.Get().GetComponent<Projectile>() : null;
            return _gravity[mod] = projectile != null ? projectile.gravityModifier : 1f;
        }

        private static Vector2 AimOf(BasePlayer player)
        {
            var a = player.serverInput != null && player.serverInput.current != null ? player.serverInput.current.aimAngles : player.eyes.rotation.eulerAngles;
            return new Vector2(a.y, a.x);
        }

        private static Vector2 NetOf(Spray spray, Vector2 aim) => new Vector2(Mathf.DeltaAngle(spray.Aim0.x, aim.x), -Mathf.DeltaAngle(spray.Aim0.y, aim.y));

        private void EndSpray(BasePlayer player, State st)
        {
            var spray = st.Spray;
            if (spray == null) return;
            st.Spray = null;
            if (spray.ShotNet.Count >= 2) st.LastSpray = spray;
            st.SprayVersion++;
            if (st.CalibLeft <= 0 || spray.ShotNet.Count < CalibMinShots) return;
            st.CalibRuns.Add(spray.ShotNet.ToList());
            if (--st.CalibLeft > 0) { SendReply(player, "Kalibrierung: Spray " + st.CalibRuns.Count + " von " + CalibSprays + " gemessen. Noch " + st.CalibLeft + ", Maus wieder ruhig halten."); return; }
            int len = st.CalibRuns.Min(r => r.Count);
            var mean = new List<float[]>();
            for (int i = 0; i < len; i++) mean.Add(new[] { st.CalibRuns.Average(r => r[i].x), st.CalibRuns.Average(r => r[i].y) });
            string key = st.Weapon + (spray.Ads ? "|ads" : "|hip");
            _patterns[key] = mean;
            Interface.Oxide.DataFileSystem.WriteObject("AimTrainer_Patterns", _patterns);
            st.CalibRuns = null;
            SendReply(player, "Kalibrierung fertig: " + key + ", " + len + " Schuss gemittelt. Das Soll im Panel ist jetzt gemessen.");
        }

        // ---------- recoil path ----------

        // aim offset in degrees (x right, y up) before shot n, for n = 0..count; measured when /aim kalib ran, else from the recoil numbers
        // take: how long one kick needs to reach the aim, for the mouse line between shots
        private Vector2[] RecoilPath(string weapon, bool ads, int count, out bool measured, out float take)
        {
            var path = new Vector2[count + 1];
            take = 0.1f;
            List<float[]> m = null;
            measured = weapon != null && _patterns.TryGetValue(weapon + (ads ? "|ads" : "|hip"), out m) && m.Count >= 2;
            if (measured)
            {
                for (int i = 0; i <= count; i++)
                {
                    if (i < m.Count) { path[i] = new Vector2(m[i][0], m[i][1]); continue; }
                    var last = new Vector2(m[m.Count - 1][0], m[m.Count - 1][1]);
                    var step = last - new Vector2(m[m.Count - 2][0], m[m.Count - 2][1]);
                    path[i] = last + step * (i - m.Count + 1);
                }
            }
            var def = weapon != null ? ItemManager.FindItemDefinition(weapon) : null;
            var held = def != null ? def.GetComponent<ItemModEntity>() : null;
            var gun = held != null && held.entityPrefab != null && held.entityPrefab.Get() != null ? held.entityPrefab.Get().GetComponent<BaseProjectile>() : null;
            var r = gun != null ? gun.recoilProperties : null;
            // a measured path is the aim at each shot, so it grows over one shot's time; an estimate over the kick's own time
            if (measured) { take = gun != null ? Mathf.Max(gun.repeatDelay, 0.05f) : 0.1f; return path; }
            if (r == null) return path;
            take = Mathf.Max((r.timeToTakeMin + r.timeToTakeMax) * 0.5f, 0.02f);
            float scale = EstimateScale * (ads ? r.ADSScale : 1f);
            for (int n = 1; n <= count; n++)
            {
                // ponytail: mean kick per shot; Rust rolls each kick between min and max, so single sprays scatter around this line
                float t = Mathf.Clamp01((n - 1) / (float)Mathf.Max(1, r.shotsUntilMax));
                float yaw = (r.recoilYawMin + r.recoilYawMax) * 0.5f, pitch = -(r.recoilPitchMin + r.recoilPitchMax) * 0.5f;
                if (r.curvesAsScalar) { yaw *= r.yawCurve.Evaluate(t); pitch *= r.pitchCurve.Evaluate(t); }
                else if (r.useCurves) { yaw = Mathf.Lerp(r.recoilYawMin, r.recoilYawMax, r.yawCurve.Evaluate(t)); pitch = -Mathf.Lerp(r.recoilPitchMin, r.recoilPitchMax, r.pitchCurve.Evaluate(t)); }
                path[n] = path[n - 1] + new Vector2(yaw, pitch) * scale;
            }
            return path;
        }

        // ---------- tick ----------

        private void Tick()
        {
            float now = Time.realtimeSinceStartup;
            var landed = new List<int>();
            foreach (var pair in _states)
            {
                var st = pair.Value;
                var player = BasePlayer.FindByID(pair.Key);
                if (player == null || !player.IsConnected) continue;

                landed.Clear();
                foreach (var f in st.InAir) if (now >= f.Value.Due) landed.Add(f.Key);
                foreach (int id in landed) { Land(st, st.InAir[id], now); st.InAir.Remove(id); }

                int before = st.Shots.Count;
                st.Shots.RemoveAll(s => now - s.Time > Window);
                if (st.Shots.Count != before) st.ShotsVersion++;
                if (st.Spray != null && now - st.Spray.Last > SprayGap) EndSpray(player, st);

                var item = player.GetActiveItem();
                bool show = !st.Off && st.Shots.Count > 0 && item != null && item.info.shortname == st.Weapon;
                if (!show) { Hide(player, st); continue; }
                Draw(player, st);
            }
        }

        // ---------- drawing ----------

        private void Hide(BasePlayer player, State st)
        {
            if (!st.Visible) return;
            st.Visible = false;
            st.DrawnShots = st.DrawnSpray = -1;
            st.BodyAt = 0f;
            for (int i = 0; i < 3; i++) st.Live[i] = null;
            RemoveFiles(st);
            if (player != null && player.IsConnected) CuiHelper.DestroyUi(player, Root);
        }

        private void Draw(BasePlayer player, State st)
        {
            if (!st.Visible)
            {
                st.Visible = true;
                CuiHelper.DestroyUi(player, Root);
                var ui = new CuiElementContainer();
                ui.Add(new CuiPanel { Image = { Color = Bg }, RectTransform = { AnchorMin = PanelMin, AnchorMax = PanelMax } }, "Hud", Root);
                Panel(ui, Root, Accent, 0f, 0.996f, 1f, 1f);
                Panel(ui, Root, Card, 0.015f, 0.355f, 0.985f, 0.875f);
                Panel(ui, Root, Card, 0.015f, 0.015f, 0.495f, 0.345f);
                Panel(ui, Root, Card, 0.505f, 0.015f, 0.985f, 0.345f);
                CuiHelper.AddUi(player, ui);
            }
            bool shots = st.DrawnShots != st.ShotsVersion, spray = st.DrawnSpray != st.SprayVersion;
            if (!shots && !spray) return;
            float now = Time.realtimeSinceStartup;
            if (shots && st.Shots.Count >= HeatFrom && now - st.BodyAt < HeatRedraw) shots = false;   // heatmap: next tick
            if (shots) { st.DrawnShots = st.ShotsVersion; st.BodyAt = now; ShowImage(player, st, 0, BodyPng(st)); }
            if (!spray && !shots && st.DrawnShots != st.ShotsVersion) return;

            var sp = st.Spray ?? st.LastSpray;
            bool ads = sp != null ? sp.Ads : player.modelState != null && player.modelState.aiming;
            var gun = player.GetHeldEntity() as BaseProjectile;
            int count = sp != null ? Mathf.Max(sp.ShotNet.Count, 2) : gun != null && gun.primaryMagazine != null ? Mathf.Max(gun.primaryMagazine.capacity, 2) : 30;
            bool measured;
            float take;
            var path = RecoilPath(st.Weapon, ads, count, out measured, out take);
            float control;
            string hint;
            if (spray)
            {
                st.DrawnSpray = st.SprayVersion;
                ShowImage(player, st, 1, BulletsPng(path, count));
                ShowImage(player, st, 2, MousePng(path, take, sp, out control, out hint));
            }
            else MouseScore(path, sp, out control, out hint);
            Texts(player, st, count, measured, control, hint);
        }

        private void ShowImage(BasePlayer player, State st, int slot, byte[] png)
        {
            uint crc = FileStorage.server.StoreByCrc(CommunityEntity.ServerInstance.net.ID, FileStorage.Type.png, png);
            uint oldCrc = st.Crc[slot];
            st.Crc[slot] = crc;
            string name = Root + ".img" + slot + "." + (++st.Serial);
            var ui = new CuiElementContainer();
            ui.Add(new CuiElement
            {
                Name = name,
                Parent = Root,
                Components = { new CuiRawImageComponent { Png = crc.ToString() }, new CuiRectTransformComponent { AnchorMin = SlotMin[slot], AnchorMax = SlotMax[slot] } },
            });
            CuiHelper.AddUi(player, ui);
            // the old picture stays until the new one has loaded, so nothing blinks
            string old = st.Live[slot];
            st.Live[slot] = name;
            if (old != null) timer.Once(0.6f, () => { if (player != null && player.IsConnected) CuiHelper.DestroyUi(player, old); });
            if (oldCrc != crc) timer.Once(5f, () => DropFile(oldCrc));
        }

        private void Texts(BasePlayer player, State st, int count, bool measured, float control, string hint)
        {
            int total = st.Shots.Count;
            var zones = new int[5];
            float mx = 0f, my = 0f;
            foreach (var s in st.Shots) { zones[s.Zone]++; mx += s.X; my += s.Y; }
            if (total > 0) { mx /= total; my /= total; }
            Func<int, string> pct = n => total > 0 ? Mathf.RoundToInt(n * 100f / total) + "%" : "-";
            string side = mx < -0.05f ? "links" : mx > 0.05f ? "rechts" : "mittig";
            string height = my > 1.45f ? "Kopfhöhe" : my > 1.1f ? "Brust" : "tief";
            var def = ItemManager.FindItemDefinition(st.Weapon);

            CuiHelper.DestroyUi(player, TextUi);
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0 0 0 0" }, RectTransform = { AnchorMin = "0 0", AnchorMax = "1 1" } }, Root, TextUi);
            Label(ui, "AIM-TRAINER  <color=#ff7a1a>·</color>  " + (def != null ? def.displayName.english.ToUpperInvariant() : st.Weapon), 14, Text, 0.03f, 0.955f, 0.7f, 0.99f, TextAnchor.MiddleLeft);
            Label(ui, "letzte 5 Min · " + (total >= HeatFrom ? "Heatmap" : "Einzelschüsse"), 10, Muted, 0.55f, 0.955f, 0.97f, 0.99f, TextAnchor.MiddleRight);

            string[] heads = { "SCHÜSSE", "TREFFER", "KOPF", "Ø LAGE" };
            string[] values = { total.ToString(), pct(total - zones[4]), pct(zones[0]), side + ", " + height };
            for (int i = 0; i < 4; i++)
            {
                float x0 = 0.015f + i * 0.2425f, x1 = x0 + 0.2325f;
                Panel(ui, TextUi, Card, x0, 0.885f, x1, 0.945f);
                Label(ui, heads[i], 9, Muted, x0 + 0.015f, 0.92f, x1, 0.943f, TextAnchor.MiddleLeft);
                Label(ui, values[i], i == 3 ? 11 : 15, i == 2 ? "1 0.82 0.3 1" : Text, x0 + 0.015f, 0.887f, x1, 0.922f, TextAnchor.MiddleLeft);
            }

            Label(ui, "ZONEN", 9, Muted, 0.5f, 0.84f, 0.97f, 0.865f, TextAnchor.MiddleLeft);
            for (int i = 0; i < 5; i++)
            {
                float top = 0.835f - i * 0.05f;
                Label(ui, ZoneNames[i], 11, Text, 0.5f, top - 0.03f, 0.8f, top, TextAnchor.MiddleLeft);
                Label(ui, pct(zones[i]), 11, Text, 0.75f, top - 0.03f, 0.97f, top, TextAnchor.MiddleRight);
                Panel(ui, TextUi, "0.17 0.18 0.21 1", 0.5f, top - 0.042f, 0.97f, top - 0.034f);
                if (total > 0 && zones[i] > 0) Panel(ui, TextUi, ZoneColors[i], 0.5f, top - 0.042f, 0.5f + 0.47f * zones[i] / total, top - 0.034f);
            }
            Label(ui, "Kreuz = Mitte aller Schüsse", 9, Muted, 0.5f, 0.555f, 0.97f, 0.575f, TextAnchor.MiddleLeft);
            if (total >= HeatFrom)
            {
                Label(ui, "ANTEIL PRO FELD", 9, Muted, 0.5f, 0.53f, 0.97f, 0.55f, TextAnchor.MiddleLeft);
                for (int i = 0; i < 5; i++)
                {
                    float top = 0.525f - i * 0.03f;
                    Panel(ui, TextUi, RampCui[i], 0.5f, top - 0.02f, 0.535f, top - 0.006f);
                    Label(ui, Legend[i], 10, Text, 0.55f, top - 0.026f, 0.97f, top, TextAnchor.MiddleLeft);
                }
            }
            else Label(ui, "Rot = letzte 10 Schüsse. Ab " + HeatFrom + " Schüssen wird es eine Heatmap.", 10, Muted, 0.5f, 0.38f, 0.97f, 0.55f, TextAnchor.UpperLeft);

            Label(ui, "SPRAY · KUGELN", 9, Muted, 0.03f, 0.3f, 0.35f, 0.335f, TextAnchor.MiddleLeft);
            Label(ui, count + " Schuss", 9, Muted, 0.25f, 0.3f, 0.48f, 0.335f, TextAnchor.MiddleRight);
            Label(ui, measured ? "Soll gemessen" : "Soll geschätzt · /aim kalib", 8, Muted, 0.03f, 0.025f, 0.48f, 0.065f, TextAnchor.MiddleLeft);
            Label(ui, "MAUS · SOLL / <color=#ffffffaa>DU</color>", 9, Muted, 0.52f, 0.3f, 0.8f, 0.335f, TextAnchor.MiddleLeft);
            if (control >= 0f) Label(ui, Mathf.RoundToInt(control) + "% Kontrolle", 10, Text, 0.7f, 0.3f, 0.97f, 0.335f, TextAnchor.MiddleRight);
            Label(ui, hint, 9, Muted, 0.52f, 0.025f, 0.97f, 0.065f, TextAnchor.MiddleLeft);
            CuiHelper.AddUi(player, ui);
        }

        private static void Panel(CuiElementContainer ui, string parent, string color, float x0, float y0, float x1, float y1)
        {
            ui.Add(new CuiPanel { Image = { Color = color }, RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) } }, parent);
        }

        private static void Label(CuiElementContainer ui, string text, int size, string color, float x0, float y0, float x1, float y1, TextAnchor align)
        {
            ui.Add(new CuiLabel
            {
                Text = { Text = text, FontSize = size, Font = "robotocondensed-bold.ttf", Align = align, Color = color },
                RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) },
            }, TextUi);
        }

        private static string F(float v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

        // ---------- pictures ----------

        private static readonly Color32 Ground = new Color32(16, 18, 23, 255), Flesh = new Color32(42, 46, 54, 255), Grid = new Color32(44, 48, 56, 255);

        private static byte[] BodyPng(State st)
        {
            var c = new Canvas(BodyW, BodyH, Ground);
            Func<float, float> X = x => BodyW / 2f + x * PxPerM;
            Func<float, float> Y = y => FeetY - y * PxPerM;
            // body, standing, facing the shooter
            c.Disc(X(0f), Y(1.62f), 0.12f * PxPerM, Flesh);
            c.Rect(X(-0.05f), Y(1.52f), X(0.05f), Y(1.46f), Flesh);
            c.Rect(X(-0.2f), Y(1.48f), X(0.2f), Y(0.92f), Flesh);
            c.Rect(X(-0.31f), Y(1.45f), X(-0.22f), Y(0.86f), Flesh);
            c.Rect(X(0.22f), Y(1.45f), X(0.31f), Y(0.86f), Flesh);
            c.Rect(X(-0.18f), Y(0.92f), X(-0.02f), Y(0f), Flesh);
            c.Rect(X(0.02f), Y(0.92f), X(0.18f), Y(0f), Flesh);

            int total = st.Shots.Count;
            if (total >= HeatFrom)
            {
                // shots counted on a fine grid, blurred, then read as "share of all shots per 5 cm cell" for the legend's colours
                const int G = 6;                                    // grid cell in pixels (2.5 cm)
                int gw = BodyW / G + 1, gh = BodyH / G + 1;
                var grid = new float[gw * gh];
                foreach (var s in st.Shots)
                {
                    int gx = Mathf.FloorToInt(X(s.X) / G), gy = Mathf.FloorToInt(Y(s.Y) / G);
                    if (gx >= 0 && gy >= 0 && gx < gw && gy < gh) grid[gy * gw + gx]++;
                }
                grid = Blur(grid, gw, gh);
                float perCell = (Bin * PxPerM / G) * (Bin * PxPerM / G) / total;   // grid cells per 5 cm cell, over all shots
                for (int y = 0; y < BodyH; y++)
                for (int x = 0; x < BodyW; x++)
                {
                    float fx = x / (float)G - 0.5f, fy = y / (float)G - 0.5f;
                    int x0 = Mathf.Clamp(Mathf.FloorToInt(fx), 0, gw - 2), y0 = Mathf.Clamp(Mathf.FloorToInt(fy), 0, gh - 2);
                    float tx = Mathf.Clamp01(fx - x0), ty = Mathf.Clamp01(fy - y0);
                    float v = Mathf.Lerp(Mathf.Lerp(grid[y0 * gw + x0], grid[y0 * gw + x0 + 1], tx), Mathf.Lerp(grid[(y0 + 1) * gw + x0], grid[(y0 + 1) * gw + x0 + 1], tx), ty);
                    float share = v * perCell;
                    if (share < Steps[0] * 0.25f) continue;
                    // band = legend row; inside a band the colour leans a little toward the next one
                    int band = 0;
                    while (band < 4 && share >= Steps[band]) band++;
                    float lower = band == 0 ? 0f : Steps[band - 1], upper = band < 4 ? Steps[band] : lower;
                    float frac = upper > lower ? Mathf.Clamp01((share - lower) / (upper - lower)) : 0f;
                    var col = band < 4 ? Color32.Lerp(Ramp[band], Ramp[band + 1], frac * 0.5f) : Ramp[4];
                    col.a = (byte)(band == 0 ? 50f + 110f * frac : Mathf.Min(170f + band * 15f, 235f));
                    c.Point(x, y, col);
                }
            }
            else
            {
                for (int i = 0; i < total; i++)
                {
                    var s = st.Shots[i];
                    bool recent = i >= total - 10;
                    c.Disc(X(s.X), Y(s.Y), 5f, new Color32(0, 0, 0, 200));
                    c.Disc(X(s.X), Y(s.Y), 4f, recent ? new Color32(255, 45, 45, 255) : new Color32(255, 157, 77, 230));
                }
            }
            if (total > 0)
            {
                float mx = X(st.Shots.Average(s => s.X)), my = Y(st.Shots.Average(s => s.Y));
                var white = new Color32(255, 255, 255, 230);
                c.Rect(mx - 12f, my - 1f, mx + 12f, my + 1f, white);
                c.Rect(mx - 1f, my - 12f, mx + 1f, my + 12f, white);
            }
            return c.Png();
        }

        // separable blur, about 3 cm wide, so single shots read as soft spots and dense areas merge
        private static float[] Blur(float[] src, int w, int h)
        {
            float[] k = { 0.06f, 0.24f, 0.4f, 0.24f, 0.06f };
            var tmp = new float[src.Length];
            var dst = new float[src.Length];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float sum = 0f;
                for (int i = -2; i <= 2; i++) { int xx = x + i; if (xx >= 0 && xx < w) sum += src[y * w + xx] * k[i + 2]; }
                tmp[y * w + x] = sum;
            }
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float sum = 0f;
                for (int i = -2; i <= 2; i++) { int yy = y + i; if (yy >= 0 && yy < h) sum += tmp[yy * w + x] * k[i + 2]; }
                dst[y * w + x] = sum;
            }
            return dst;
        }

        private static Color32 Heat(int i, int count)
        {
            float t = count > 1 ? i / (float)(count - 1) : 0f;
            return new Color32(255, (byte)(176 - t * 131), (byte)(58 - t * 13), 255);
        }

        // fits the recoil path into a box: returns the scale and the path's middle in degrees
        private static float Fit(Vector2[] path, int count, out float midX)
        {
            float minX = 0f, maxX = 0f, maxY = 0.5f;
            for (int i = 0; i <= count && i < path.Length; i++) { minX = Mathf.Min(minX, path[i].x); maxX = Mathf.Max(maxX, path[i].x); maxY = Mathf.Max(maxY, Mathf.Abs(path[i].y)); }
            midX = (minX + maxX) * 0.5f;
            return Mathf.Min((BoxW - 40f) / Mathf.Max(0.5f, maxX - minX), (BoxH - 30f) / maxY);
        }

        private static byte[] BulletsPng(Vector2[] path, int count)
        {
            var c = new Canvas(BoxW, BoxH, Ground);
            c.Rect(BoxW / 2f, 0, BoxW / 2f + 1, BoxH, Grid);
            float midX, k = Fit(path, count, out midX);
            for (int i = 0; i < count && i < path.Length; i++)
                c.Disc(BoxW / 2f + (path[i].x - midX) * k, BoxH - 15f - path[i].y * k, 3.5f, Heat(i, count));
            return c.Png();
        }

        private static byte[] MousePng(Vector2[] path, float take, Spray spray, out float control, out string hint)
        {
            int count = Mathf.Min(spray != null ? spray.ShotNet.Count : path.Length - 1, path.Length - 1);
            var c = new Canvas(BoxW, BoxH, Ground);
            c.Rect(BoxW / 2f, 0, BoxW / 2f + 1, BoxH, Grid);
            float midX, k = Fit(path, count, out midX);
            Func<Vector2, Vector2> P = v => new Vector2(BoxW / 2f + (v.x + midX) * k, 15f - v.y * k);
            // the mouse move that cancels the recoil: the path mirrored
            for (int i = 1; i <= count; i++) c.Polyline(new List<Vector2> { P(-path[i - 1]), P(-path[i]) }, 3f, Heat(i, count + 1));
            // your mouse on top, see-through, so both lines stay readable where they overlap
            if (spray != null && spray.Net.Count > 1)
            {
                var mine = new List<Vector2>();
                for (int i = 0; i < spray.Net.Count; i++) mine.Add(P(Mine(path, take, spray, i)));
                c.Polyline(mine, 3f, new Color32(255, 255, 255, 140));
            }
            MouseScore(path, spray, out control, out hint);
            return c.Png();
        }

        // your own mouse move: what the aim did minus what the recoil did; each kick grows over `take` seconds after its shot
        private static Vector2 Mine(Vector2[] path, float take, Spray spray, int i)
        {
            float t = spray.At[i];
            int j = spray.ShotAt.Count - 1;
            while (j > 0 && spray.ShotAt[j] > t) j--;
            j = Mathf.Min(j, path.Length - 2);
            float grow = Mathf.Clamp01((t - spray.ShotAt[j]) / take);
            return spray.Net[i] - Vector2.Lerp(path[j], path[j + 1], grow);
        }

        private static void MouseScore(Vector2[] path, Spray spray, out float control, out string hint)
        {
            control = -1f;
            hint = "Sprühe auf ein Ziel, dann erscheint deine Maus.";
            if (spray == null || spray.ShotNet.Count < 3) return;
            float span = 0.5f, dev = 0f, dx = 0f, dy = 0f;
            int n = spray.ShotNet.Count;
            for (int i = 0; i <= n && i < path.Length; i++) span = Mathf.Max(span, path[i].magnitude);
            for (int i = 0; i < n; i++)
            {
                var off = spray.ShotNet[i];     // aim at the shot: 0 means the recoil was fully cancelled
                dev += off.magnitude;
                if (i >= n / 2) { dx += off.x; dy += off.y; }
            }
            dev /= n;
            dx /= n - n / 2;
            dy /= n - n / 2;
            control = Mathf.Clamp(100f - dev / span * 100f, 0f, 100f);
            float tol = span * 0.08f;
            var parts = new List<string>();
            if (dy > tol) parts.Add("zu wenig runter");
            else if (dy < -tol) parts.Add("zu viel runter");
            if (dx > tol) parts.Add("driftet rechts");
            else if (dx < -tol) parts.Add("driftet links");
            if (parts.Count == 0) { hint = "Sauber gegengezogen."; return; }
            string text = string.Join(", ", parts) + ".";
            hint = char.ToUpper(text[0]) + text.Substring(1);
        }

        // small rasteriser: everything in pixels from the top left
        private class Canvas
        {
            private readonly int _w, _h;
            private readonly Color32[] _px;

            public Canvas(int w, int h, Color32 bg)
            {
                _w = w;
                _h = h;
                _px = new Color32[w * h];
                for (int i = 0; i < _px.Length; i++) _px[i] = bg;
            }

            public void Point(int x, int y, Color32 c) => Blend(x, y, c);

            private void Blend(int x, int y, Color32 c)
            {
                if (x < 0 || y < 0 || x >= _w || y >= _h) return;
                int i = (_h - 1 - y) * _w + x;
                var d = _px[i];
                int a = c.a;
                _px[i] = new Color32((byte)((c.r * a + d.r * (255 - a)) / 255), (byte)((c.g * a + d.g * (255 - a)) / 255), (byte)((c.b * a + d.b * (255 - a)) / 255), 255);
            }

            public void Rect(float x0, float y0, float x1, float y1, Color32 c)
            {
                int ax = Mathf.RoundToInt(Mathf.Min(x0, x1)), bx = Mathf.RoundToInt(Mathf.Max(x0, x1)), ay = Mathf.RoundToInt(Mathf.Min(y0, y1)), by = Mathf.RoundToInt(Mathf.Max(y0, y1));
                for (int y = Mathf.Max(ay, 0); y < Mathf.Min(by, _h); y++)
                for (int x = Mathf.Max(ax, 0); x < Mathf.Min(bx, _w); x++) Blend(x, y, c);
            }

            public void Disc(float cx, float cy, float r, Color32 c)
            {
                for (int y = Mathf.FloorToInt(cy - r); y <= Mathf.CeilToInt(cy + r); y++)
                for (int x = Mathf.FloorToInt(cx - r); x <= Mathf.CeilToInt(cx + r); x++)
                    if ((x + 0.5f - cx) * (x + 0.5f - cx) + (y + 0.5f - cy) * (y + 0.5f - cy) <= r * r) Blend(x, y, c);
            }

            // one pass over a mask, so joints of a see-through line do not darken
            public void Polyline(List<Vector2> pts, float width, Color32 c)
            {
                if (pts.Count < 2) return;
                var mask = new bool[_w * _h];
                float h = width * 0.5f;
                for (int s = 1; s < pts.Count; s++)
                {
                    Vector2 a = pts[s - 1], b = pts[s], ab = b - a;
                    float len2 = Mathf.Max(ab.sqrMagnitude, 0.0001f);
                    int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, b.x) - h)), x1 = Mathf.Min(_w - 1, Mathf.CeilToInt(Mathf.Max(a.x, b.x) + h));
                    int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, b.y) - h)), y1 = Mathf.Min(_h - 1, Mathf.CeilToInt(Mathf.Max(a.y, b.y) + h));
                    for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        var p = new Vector2(x + 0.5f, y + 0.5f);
                        float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / len2);
                        if ((a + ab * t - p).sqrMagnitude <= h * h) mask[y * _w + x] = true;
                    }
                }
                for (int y = 0; y < _h; y++)
                for (int x = 0; x < _w; x++) if (mask[y * _w + x]) Blend(x, y, c);
            }

            public byte[] Png()
            {
                var tex = new Texture2D(_w, _h, TextureFormat.RGBA32, false);
                tex.SetPixels32(_px);
                tex.Apply(false);
                var png = tex.EncodeToPNG();
                UnityEngine.Object.Destroy(tex);
                return png;
            }
        }

        // ---------- commands ----------

        [ChatCommand("aim")]
        private void CmdAim(BasePlayer player, string command, string[] args)
        {
            var st = StateOf(player);
            string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            switch (sub)
            {
                case "off":
                    st.Off = true;
                    Hide(player, st);
                    SendReply(player, "Aim-Trainer aus. Wieder an: /aim on");
                    return;
                case "on":
                    st.Off = false;
                    SendReply(player, "Aim-Trainer an: schieße auf ein Ziel, das Panel erscheint unten rechts.");
                    return;
                case "reset":
                    Reset(player, st, st.Weapon);
                    SendReply(player, "Aim-Trainer: Schüsse dieser Waffe gelöscht.");
                    return;
                case "kalib":
                case "calib":
                    st.CalibLeft = CalibSprays;
                    st.CalibRuns = new List<List<Vector2>>();
                    SendReply(player, "Kalibrierung: ziele auf eine Wand und sprühe " + CalibSprays + "x mindestens " + CalibMinShots + " Schuss, ohne die Maus zu bewegen. Mit Zielen (ADS) und aus der Hüfte wird getrennt gespeichert.");
                    return;
                default:
                    SendReply(player, "/aim on|off, /aim reset (Schüsse löschen), /aim kalib (Rückstoß der Waffe messen). Das Panel zeigt die letzten 5 Minuten der Waffe in der Hand.");
                    return;
            }
        }

        // RCON self-test without a client: a dummy body, three bullets at it (head, chest, a miss), 600 fake shots drawn as pictures.
        // "aimtrainer.test png" also writes the pictures to the data folder.
        [ConsoleCommand("aimtrainer.test")]
        private void CmdTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var at = new Vector3(0f, 0f, 0f);
            at.y = TerrainMeta.HeightMap != null ? Mathf.Max(TerrainMeta.HeightMap.GetHeight(at), 0f) : 0f;
            var body = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", at, Quaternion.identity) as BasePlayer;
            if (body == null) { Puts("test: no body"); return; }
            body.enableSaving = false;
            body.userID = 4242UL;
            body.UserIDString = "4242";
            body.Spawn();
            body.InitializeHealth(100000f, 100000f);
            bool files = arg.Args != null && arg.Args.Length > 0;
            timer.Once(0.5f, () =>
            {
                try
                {
                    Vector3 eye = at + new Vector3(0f, 1.5f, -40f);
                    var lines = new List<string>();
                    foreach (var aim in new[] { new Vector2(0f, 1.62f), new Vector2(0.05f, 1.25f), new Vector2(-0.7f, 1.3f) })
                    {
                        var point = at + new Vector3(aim.x, aim.y, 0f);
                        var dir = (point - eye).normalized;
                        float dist;
                        var found = FindTarget(null, eye, dir, out dist);
                        var st = new State();
                        float now = Time.realtimeSinceStartup;
                        var f = new Flying { Shot = new Shot(), Target = body, Origin = eye, Dir = dir, Speed = 375f, Gravity = 1f, Feet0 = at, Fired = now - 0.4f, Arrive = now - 0.3f };
                        Land(st, f, now);
                        lines.Add("aim " + aim + ": target " + (found == body ? "found" : found == null ? "none" : "other") + " at " + dist.ToString("0.0") +
                            " m, miss lands at " + (st.Shots.Count > 0 ? st.Shots[0].X.ToString("0.00") + ", " + st.Shots[0].Y.ToString("0.00") + " (drop " + (aim.y - st.Shots[0].Y).ToString("0.000") + ")" : "kept out"));
                    }
                    {
                        // a runner: 0.5 m further left at the shot, here now; the bullet arrived halfway, aimed at its chest at the shot
                        float now = Time.realtimeSinceStartup;
                        var feet0 = at + Vector3.left * 0.5f;
                        var dir = (feet0 + Vector3.up * 1.25f - eye).normalized;
                        var st = new State();
                        Land(st, new Flying { Shot = new Shot(), Target = body, Origin = eye, Dir = dir, Speed = 375f, Gravity = 1f, Feet0 = feet0, Fired = now - 0.2f, Arrive = now - 0.1f }, now);
                        lines.Add("runner: chest shot at the shot lands at " + (st.Shots.Count > 0 ? st.Shots[0].X.ToString("0.00") + ", " + st.Shots[0].Y.ToString("0.00") + " (expected about -0.25, 1.19)" : "kept out"));
                    }
                    var fake = new State { Weapon = "rifle.ak" };
                    var rnd = new System.Random(7);
                    Func<double> g = () => Math.Sqrt(-2 * Math.Log(rnd.NextDouble() + 1e-9)) * Math.Cos(2 * Math.PI * rnd.NextDouble());
                    for (int i = 0; i < 600; i++)
                    {
                        bool head = rnd.NextDouble() < 0.16;
                        fake.Shots.Add(new Shot { X = (float)(head ? -0.02 + g() * 0.04 : -0.03 + g() * 0.08), Y = (float)(head ? 1.62 + g() * 0.04 : 1.2 + g() * 0.16), Zone = head ? 0 : 1 });
                    }
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var heat = BodyPng(fake);
                    float heatMs = (float)watch.Elapsed.TotalMilliseconds;
                    fake.Shots.RemoveRange(40, 560);
                    var dots = BodyPng(fake);
                    bool measured;
                    float take;
                    var path = RecoilPath("rifle.ak", false, 30, out measured, out take);
                    var spray = new Spray();
                    // 4 input ticks per shot (0.133 s); the aim is the recoil grown so far minus a mouse that pulls 70 % of it away and drifts right
                    for (int i = 0; i < 30; i++)
                    for (int k = 0; k < 4; k++)
                    {
                        float t = i * 0.1333f + k * 0.0333f;
                        var recoil = Vector2.Lerp(path[i], path[i + 1], Mathf.Clamp01(k * 0.0333f / take));
                        var aimed = recoil - (path[i] * 0.7f) + new Vector2(i * 0.02f, 0f);
                        if (k == 0) { spray.ShotNet.Add(aimed); spray.ShotAt.Add(t); }
                        spray.Net.Add(aimed);
                        spray.At.Add(t);
                    }
                    float wobble = 0f;
                    for (int i = 2; i < spray.Net.Count; i++)
                    {
                        var m0 = Mine(path, take, spray, i - 2); var m1 = Mine(path, take, spray, i - 1); var m2 = Mine(path, take, spray, i);
                        wobble = Mathf.Max(wobble, ((m0 + m2) * 0.5f - m1).magnitude);
                    }
                    watch.Restart();
                    var bullets = BulletsPng(path, 30);
                    float control;
                    string hint;
                    var mouse = MousePng(path, take, spray, out control, out hint);
                    float sprayMs = (float)watch.Elapsed.TotalMilliseconds;
                    uint crc = FileStorage.server.StoreByCrc(CommunityEntity.ServerInstance.net.ID, FileStorage.Type.png, heat);
                    bool served = FileStorage.server.Get(CommunityEntity.ServerInstance.net.ID, crc, crc) != null;     // how the client asks for it
                    FileStorage.server.Remove(CommunityEntity.ServerInstance.net.ID, crc);
                    lines.Add("png heat " + heat.Length + " B in " + heatMs.ToString("0.0") + " ms, dots " + dots.Length + " B, bullets " + bullets.Length + " B, mouse " + mouse.Length + " B, both " + sprayMs.ToString("0.0") + " ms, stored crc " + crc);
                    lines.Add("ak path (measured " + measured + "): " + string.Join(" ", path.Where((p, i) => i % 5 == 0).Select(p => p.x.ToString("0.0") + "/" + p.y.ToString("0.0"))));
                    lines.Add("mouse score " + control.ToString("0") + "%, hint: " + hint + ", largest zigzag in your mouse line " + wobble.ToString("0.000") + " deg, picture found by crc " + served);
                    if (files)
                    {
                        string dir = Interface.Oxide.DataDirectory;
                        System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "aimtrainer_heat.png"), heat);
                        System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "aimtrainer_dots.png"), dots);
                        System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "aimtrainer_bullets.png"), bullets);
                        System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "aimtrainer_mouse.png"), mouse);
                        lines.Add("pictures written to " + dir);
                    }
                    Puts("self-test\n" + string.Join("\n", lines));
                }
                catch (Exception e) { Puts("self-test failed: " + e); }
                finally { if (body != null && !body.IsDestroyed) body.Kill(); }
            });
        }
    }
}
