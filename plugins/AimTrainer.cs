using System;
using System.Collections.Generic;
using System.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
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
        private const float RunSpeed = 6f;              // how fast a body can run away from where you aimed while the bullet or arrow flies
        private const float ViewDelay = 0.1f;           // clients draw other bodies this much late, on top of the ping
        private const float TrailTime = 3f;             // how long body positions are remembered
        private const float HitSlack = 0.3f;            // a hit report may come this long after the bullet's flight time
        private const float Bin = 0.05f;                // heatmap cell in metres
        private const float HeatRedraw = 1f;            // the heatmap costs ~13 ms to draw, so at most once per second
        private const float DuckStretch = 1.45f;        // ponytail: a crouched body is stretched to standing height by one factor, per-bone mapping if it looks off
        private const int CalibSprays = 3, CalibMinShots = 10;
        private const float EstimateScale = 0.2f;       // recoil units to degrees until /aim kalib measured the weapon
        private const string Root = "AimTrainer", TextUi = "AimTrainer.Text", ToggleUi = "AimTrainer.Toggle";

        // panel on screen, above the vitals at the bottom right (75 % of the first size); text shrinks with it
        private const string PanelMin = "0.83 0.15", PanelMax = "0.995 0.69";
        private const float TextScale = 0.75f;
        // the expand / collapse button: above the panel's top right corner, or alone above the vitals when collapsed
        private const string ToggleOpenMin = "0.935 0.692", ToggleOpenMax = "0.995 0.714", ToggleShutMin = "0.915 0.152", ToggleShutMax = "0.995 0.176";

        // image slots: body, bullets, mouse (sizes keep the aspect of their place in the panel)
        private const int BodyW = 240, BodyH = 500, BoxW = 200, BoxH = 190;
        private const float PxPerM = 240f, FeetY = 490f;
        private static readonly string[] SlotMin = { "0.02 0.365", "0.02 0.07", "0.51 0.07" };
        private static readonly string[] SlotMax = { "0.47 0.865", "0.49 0.295", "0.98 0.295" };

        private static readonly string[] ZoneNames = { "Head", "Chest", "Stomach", "Arms / legs", "Missed" };
        private static readonly string[] ZoneColors = { "1 0.82 0.3 1", "1 0.48 0.1 1", "1 0.62 0.3 1", "0.79 0.72 0.64 1", "0.42 0.45 0.5 1" };
        private static readonly Color32[] Ramp = { new Color32(58, 91, 217, 255), new Color32(34, 163, 154, 255), new Color32(227, 197, 58, 255), new Color32(255, 122, 26, 255), new Color32(255, 45, 45, 255) };
        private static readonly string[] RampCui = { "0.23 0.36 0.85 1", "0.13 0.64 0.6 1", "0.89 0.77 0.23 1", "1 0.48 0.1 1", "1 0.18 0.18 1" };
        private static readonly float[] Steps = { 0.01f, 0.02f, 0.04f, 0.07f };
        private static readonly string[] Legend = { "under 1 %", "1 – 2 %", "2 – 4 %", "4 – 7 %", "over 7 %" };

        private const string Bg = "0.11 0.11 0.118 0.97", Card = "0.18 0.18 0.19 1", Accent = "0 0.478 1 1", Text = "1 1 1 1", Muted = "0.72 0.74 0.78 1";

        // ---------- state ----------

        private class Shot { public float Time, X, Y; public int Zone; }

        // every bullet or arrow in the air; Near: the bodies it may be meant for (empty: only a hit counts)
        private class Flying { public Shot Shot; public List<BasePlayer> Near; public Vector3 Origin, Dir; public float Speed, Gravity, Fired, Lag, Due; }

        private struct Step { public float At; public Vector3 Feet; }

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
            public bool Here;               // in the lobby: the trainer only counts and shows there
            public bool Off, Visible, Collapsed;
            public ulong GunUid;
            public int ToggleShown = -1;    // -1 none, 0 drawn for the open panel, 1 drawn collapsed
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
        [PluginReference] private Plugin Lobby, LobbyTargets;
        private readonly Dictionary<BasePlayer, List<Step>> _trails = new Dictionary<BasePlayer, List<Step>>();   // where every body was lately

        // ---------- lifecycle ----------

        private void OnServerInitialized()
        {
            _patterns = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, List<float[]>>>("AimTrainer_Patterns") ?? new Dictionary<string, List<float[]>>();
            timer.Every(Refresh, Tick);
            timer.Every(0.1f, Trail);
        }

        private void Unload()
        {
            foreach (var p in BasePlayer.activePlayerList) { CuiHelper.DestroyUi(p, Root); CuiHelper.DestroyUi(p, ToggleUi); }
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
            return id > 76561197960265728UL;      // first real Steam account; IsSteamId() is ambiguous on the live version
        }

        // ---------- weapon change ----------

        private void OnActiveItemChanged(BasePlayer player, Item oldItem, Item newItem)
        {
            if (!Human(player) || newItem == null || !(newItem.GetHeldEntity() is BaseProjectile)) return;
            var st = StateOf(player);
            // another gun, even of the same kind, starts a fresh 5 minutes
            if (st.Weapon != newItem.info.shortname || st.GunUid != newItem.uid.Value) Reset(player, st, newItem.info.shortname);
            st.GunUid = newItem.uid.Value;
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
            if (st.Off || !st.Here) return;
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
                float longest;
                var near = Near(player, p.startPos, dir, speed, gravity, out longest);
                // kept without a body nearby too: a led arrow flies at empty air and still hits
                st.InAir[p.projectileID] = new Flying { Shot = new Shot { Time = now }, Near = near, Origin = p.startPos, Dir = dir, Speed = speed, Gravity = gravity, Fired = now, Lag = LagOf(player),
                    Due = now + (near.Count > 0 ? longest + HitSlack : 5f) };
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
            // the real hit point, against where the shooter saw the body at that moment: it has run on since
            Place(victim, FeetAt(victim, Time.realtimeSinceStartup - f.Lag), f.Origin, info.HitPositionWorld, out f.Shot.X, out f.Shot.Y);
            f.Shot.X = Mathf.Clamp(f.Shot.X, -0.5f, 0.5f);      // a hit is on the body, whatever is left of the delay
            f.Shot.Zone = ZoneOf(info, f.Shot.Y);
            st.Shots.Add(f.Shot);
            st.ShotsVersion++;
        }

        // misses: where the bullet crossed the plane of the body it came closest to, with drop, against where that body stood at that moment
        private void Land(State st, Flying f)
        {
            float best = float.MaxValue;
            foreach (var body in f.Near)
            {
                if (body == null || body.IsDestroyed || body.IsDead()) continue;
                float x, y;
                if (!Cross(f, body, out x, out y)) continue;
                float off = Mathf.Abs(x) + Mathf.Abs(y - 1f);
                if (off >= best || Mathf.Abs(x) > 1.5f || y < -0.5f || y > 2.6f) continue;   // not about this body
                best = off;
                f.Shot.X = x;
                f.Shot.Y = y;
            }
            if (best == float.MaxValue) return;
            f.Shot.Zone = 4;
            st.Shots.Add(f.Shot);
            st.ShotsVersion++;
        }

        // ponytail: no air drag, so very long bow shots land a little lower than shown
        private bool Cross(Flying f, BasePlayer body, out float x, out float y)
        {
            x = y = 0f;
            float flight = Vector3.Distance(f.Origin, FeetAt(body, f.Fired)) / f.Speed;
            Vector3 feet = Vector3.zero, point = Vector3.zero;
            for (int i = 0; i < 2; i++)     // the body moves during the flight: the second pass uses the better flight time
            {
                feet = FeetAt(body, f.Fired + flight - f.Lag);
                var fwd = feet - f.Origin;
                fwd.y = 0f;
                if (fwd.sqrMagnitude < 0.01f) return false;
                fwd.Normalize();
                float along = Vector3.Dot(f.Dir, fwd);
                if (along < 0.05f) return false;
                float t = Vector3.Dot(feet - f.Origin, fwd) / along;
                flight = t / f.Speed;
                point = f.Origin + f.Dir * t + Vector3.down * (0.5f * 9.81f * f.Gravity * flight * flight);
            }
            Place(body, feet, f.Origin, point, out x, out y);
            return true;
        }

        private static float LagOf(BasePlayer player)
        {
            if (player == null || player.net?.connection == null) return 0f;
            return ViewDelay + Network.Net.sv.GetAveragePing(player.net.connection) / 1000f;
        }

        // ---------- where bodies were ----------

        private void Trail()
        {
            if (!_states.Values.Any(s => s.Here && !s.Off)) { _trails.Clear(); return; }
            float now = Time.realtimeSinceStartup;
            foreach (var p in BasePlayer.activePlayerList) Remember(p, now);
            foreach (var p in BasePlayer.bots) Remember(p, now);
            foreach (var gone in _trails.Keys.Where(p => p == null || p.IsDestroyed || p.IsDead()).ToList()) _trails.Remove(gone);
        }

        private void Remember(BasePlayer body, float now)
        {
            if (body == null || body.IsDestroyed || body.IsDead()) return;
            List<Step> trail;
            if (!_trails.TryGetValue(body, out trail)) _trails[body] = trail = new List<Step>();
            trail.Add(new Step { At = now, Feet = body.transform.position });
            if (now - trail[0].At > TrailTime) trail.RemoveAt(0);
        }

        private Vector3 FeetAt(BasePlayer body, float time)
        {
            List<Step> trail;
            if (!_trails.TryGetValue(body, out trail) || trail.Count == 0 || time >= trail[trail.Count - 1].At) return body.transform.position;
            for (int i = trail.Count - 2; i >= 0; i--)
                if (trail[i].At <= time) return Vector3.Lerp(trail[i].Feet, trail[i + 1].Feet, (time - trail[i].At) / (trail[i + 1].At - trail[i].At));
            return trail[0].Feet;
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

        // the bodies a shot may be meant for: close to its line, plus how far they can run and how far it drops on the way there
        private List<BasePlayer> Near(BasePlayer shooter, Vector3 origin, Vector3 dir, float speed, float gravity, out float longest)
        {
            longest = 0f;
            var near = new List<BasePlayer>();
            foreach (var body in _trails.Keys)
            {
                if (body == null || body == shooter || body.IsDestroyed || body.IsDead()) continue;
                var to = body.transform.position + Vector3.up - origin;
                float along = Vector3.Dot(to, dir);
                if (along <= 0f || along > MaxRange) continue;
                float flight = to.magnitude / speed;
                if (Vector3.Cross(dir, to).magnitude > TargetRadius + RunSpeed * flight + 0.5f * 9.81f * gravity * flight * flight) continue;
                if (shooter != null && LobbyTargets?.Call("SeesBody", shooter, body) is false) continue;      // train solo: somebody else's target
                near.Add(body);
                longest = Mathf.Max(longest, flight);
            }
            return near;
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
            if (--st.CalibLeft > 0) { SendReply(player, "Calibration: spray " + st.CalibRuns.Count + " of " + CalibSprays + " measured, " + st.CalibLeft + " to go. Keep the mouse still again."); return; }
            int len = st.CalibRuns.Min(r => r.Count);
            var mean = new List<float[]>();
            for (int i = 0; i < len; i++) mean.Add(new[] { st.CalibRuns.Average(r => r[i].x), st.CalibRuns.Average(r => r[i].y) });
            string key = st.Weapon + (spray.Ads ? "|ads" : "|hip");
            _patterns[key] = mean;
            Interface.Oxide.DataFileSystem.WriteObject("AimTrainer_Patterns", _patterns);
            st.CalibRuns = null;
            SendReply(player, "Calibration done: " + key + ", averaged over " + len + " shots. The ideal in the panel is measured now.");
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
            // GetRecoil: the newRecoilOverride when the gun has one, else its own numbers
            var r = gun != null && gun.recoilProperties != null ? gun.recoilProperties.GetRecoil() : null;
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

                st.Here = Lobby != null && Lobby.Call("IsInLobby", player) is bool && (bool)Lobby.Call("IsInLobby", player);
                landed.Clear();
                foreach (var f in st.InAir) if (now >= f.Value.Due) landed.Add(f.Key);
                foreach (int id in landed) { Land(st, st.InAir[id]); st.InAir.Remove(id); }

                int before = st.Shots.Count;
                st.Shots.RemoveAll(s => now - s.Time > Window);
                if (st.Shots.Count != before) st.ShotsVersion++;
                if (st.Spray != null && now - st.Spray.Last > SprayGap) EndSpray(player, st);

                var item = player.GetActiveItem();
                bool show = st.Here && !st.Off && st.Shots.Count > 0 && item != null && item.info.shortname == st.Weapon;
                if (!show) { Hide(player, st); ShowToggle(player, st, -1); continue; }
                ShowToggle(player, st, st.Collapsed ? 1 : 0);
                if (st.Collapsed) { Hide(player, st); continue; }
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

        // the button needs the mouse cursor (inventory or chat open); or bind a key: bind k aimtrainer.toggle
        private static void ShowToggle(BasePlayer player, State st, int mode)
        {
            if (st.ToggleShown == mode) return;
            st.ToggleShown = mode;
            CuiHelper.DestroyUi(player, ToggleUi);
            if (mode < 0) return;
            var ui = new CuiElementContainer();
            ui.Add(new CuiButton
            {
                Button = { Command = "aimtrainer.toggle", Color = mode == 0 ? Card : Bg },
                Text = { Text = mode == 0 ? "▼ hide" : "AIM ▲", FontSize = 10, Font = "robotocondensed-bold.ttf", Align = TextAnchor.MiddleCenter, Color = Text },
                RectTransform = { AnchorMin = mode == 0 ? ToggleOpenMin : ToggleShutMin, AnchorMax = mode == 0 ? ToggleOpenMax : ToggleShutMax },
            }, "Overlay", ToggleUi);     // above the inventory: "Hud" is blurred while it is open
            CuiHelper.AddUi(player, ui);
        }

        [ConsoleCommand("aimtrainer.toggle")]
        private void CmdToggle(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            State st;
            if (player == null || !_states.TryGetValue(player.userID, out st)) return;
            st.Collapsed = !st.Collapsed;
            st.ToggleShown = -1;
        }

        private void Draw(BasePlayer player, State st)
        {
            if (!st.Visible)
            {
                st.Visible = true;
                CuiHelper.DestroyUi(player, Root);
                var ui = new CuiElementContainer();
                ui.Add(new CuiPanel { Image = { Color = Bg }, RectTransform = { AnchorMin = PanelMin, AnchorMax = PanelMax } }, "Overlay", Root);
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
                ShowImage(player, st, 1, BulletsPng(path, count, measured));
                ShowImage(player, st, 2, MousePng(path, take, sp, measured, out control, out hint));
            }
            else MouseScore(path, sp, out control, out hint);
            // the server's recoil numbers only give a random sideways kick, so without /aim kalib there is no real curve to show
            if (!measured) { control = -1f; hint = "Ideal path after /aim calib"; }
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
            string side = mx < -0.05f ? "left" : mx > 0.05f ? "right" : "centre";
            string height = my > 1.45f ? "head" : my > 1.1f ? "chest" : "low";
            var def = ItemManager.FindItemDefinition(st.Weapon);

            CuiHelper.DestroyUi(player, TextUi);
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = "0 0 0 0" }, RectTransform = { AnchorMin = "0 0", AnchorMax = "1 1" } }, Root, TextUi);
            Label(ui, "Aim trainer · " + (def != null ? def.displayName.english : st.Weapon), 14, Text, 0.03f, 0.955f, 0.7f, 0.99f, TextAnchor.MiddleLeft);
            Label(ui, "last 5 min · " + (total >= HeatFrom ? "heatmap" : "single shots"), 10, Muted, 0.55f, 0.955f, 0.97f, 0.99f, TextAnchor.MiddleRight);

            string[] heads = { "Shots", "Hits", "Head", "Average" };
            string[] values = { total.ToString(), pct(total - zones[4]), pct(zones[0]), side + ", " + height };
            for (int i = 0; i < 4; i++)
            {
                float x0 = 0.015f + i * 0.2425f, x1 = x0 + 0.2325f;
                Panel(ui, TextUi, Card, x0, 0.885f, x1, 0.945f);
                Label(ui, heads[i], 9, Muted, x0 + 0.015f, 0.92f, x1, 0.943f, TextAnchor.MiddleLeft);
                Label(ui, values[i], i == 3 ? 11 : 15, i == 2 ? "1 0.82 0.3 1" : Text, x0 + 0.015f, 0.887f, x1, 0.922f, TextAnchor.MiddleLeft);
            }

            Label(ui, "Zones", 9, Muted, 0.5f, 0.84f, 0.97f, 0.865f, TextAnchor.MiddleLeft);
            for (int i = 0; i < 5; i++)
            {
                float top = 0.835f - i * 0.05f;
                Label(ui, ZoneNames[i], 11, Text, 0.5f, top - 0.03f, 0.8f, top, TextAnchor.MiddleLeft);
                Label(ui, pct(zones[i]), 11, Text, 0.75f, top - 0.03f, 0.97f, top, TextAnchor.MiddleRight);
                Panel(ui, TextUi, "0.17 0.18 0.21 1", 0.5f, top - 0.042f, 0.97f, top - 0.034f);
                if (total > 0 && zones[i] > 0) Panel(ui, TextUi, ZoneColors[i], 0.5f, top - 0.042f, 0.5f + 0.47f * zones[i] / total, top - 0.034f);
            }
            Label(ui, "<color=#46c8ff>Blue cross</color> = centre of all shots", 9, Muted, 0.5f, 0.555f, 0.97f, 0.575f, TextAnchor.MiddleLeft);
            if (total >= HeatFrom)
            {
                Label(ui, "Share per field", 9, Muted, 0.5f, 0.53f, 0.97f, 0.55f, TextAnchor.MiddleLeft);
                for (int i = 0; i < 5; i++)
                {
                    float top = 0.525f - i * 0.03f;
                    Panel(ui, TextUi, RampCui[i], 0.5f, top - 0.02f, 0.535f, top - 0.006f);
                    Label(ui, Legend[i], 10, Text, 0.55f, top - 0.026f, 0.97f, top, TextAnchor.MiddleLeft);
                }
            }
            else Label(ui, "Red = last 10 shots. From " + HeatFrom + " shots on it becomes a heatmap.", 10, Muted, 0.5f, 0.38f, 0.97f, 0.55f, TextAnchor.UpperLeft);

            Label(ui, "Spray · bullets", 9, Muted, 0.03f, 0.3f, 0.35f, 0.335f, TextAnchor.MiddleLeft);
            Label(ui, count + " shots", 9, Muted, 0.25f, 0.3f, 0.48f, 0.335f, TextAnchor.MiddleRight);
            Label(ui, measured ? "Ideal measured" : "No ideal yet · /aim calib measures it", 8, Muted, 0.03f, 0.025f, 0.48f, 0.065f, TextAnchor.MiddleLeft);
            Label(ui, "Mouse · ideal / <color=#ffffffaa>you</color>", 9, Muted, 0.52f, 0.3f, 0.8f, 0.335f, TextAnchor.MiddleLeft);
            if (control >= 0f) Label(ui, Mathf.RoundToInt(control) + "% control", 10, Text, 0.7f, 0.3f, 0.97f, 0.335f, TextAnchor.MiddleRight);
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
                Text = { Text = text, FontSize = Mathf.Max(6, Mathf.RoundToInt(size * TextScale)), Font = "robotocondensed-bold.ttf", Align = align, Color = color },
                RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) },
            }, TextUi);
        }

        private static string F(float v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

        // ---------- pictures ----------

        private static readonly Color32 Ground = new Color32(16, 18, 23, 255), Flesh = new Color32(42, 46, 54, 255), Grid = new Color32(44, 48, 56, 255);

        // Body outline "body-shape" by freesvg.org, CC0 1.0 (https://freesvg.org/male-body-silhouette-vector-graphics),
        // scaled to 240x500: feet at FeetY, 240 px per metre, head centre at 1.62 m.
        private const string BodyArt = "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";
        private static Color32[] _bodyArt;

        private static Canvas BodyBackground()
        {
            if (_bodyArt == null)
            {
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (tex.LoadImage(Convert.FromBase64String(BodyArt)) && tex.width == BodyW && tex.height == BodyH) _bodyArt = tex.GetPixels32();
                UnityEngine.Object.Destroy(tex);
                if (_bodyArt == null) _bodyArt = new Color32[0];
            }
            if (_bodyArt.Length == BodyW * BodyH) return new Canvas(BodyW, BodyH, _bodyArt);
            // picture failed to load: plain blocks
            var c = new Canvas(BodyW, BodyH, Ground);
            Func<float, float> X = x => BodyW / 2f + x * PxPerM;
            Func<float, float> Y = y => FeetY - y * PxPerM;
            c.Disc(X(0f), Y(1.62f), 0.12f * PxPerM, Flesh);
            c.Rect(X(-0.2f), Y(1.48f), X(0.2f), Y(0.92f), Flesh);
            c.Rect(X(-0.18f), Y(0.92f), X(0.18f), Y(0f), Flesh);
            return c;
        }

        private static byte[] BodyPng(State st)
        {
            var c = BodyBackground();
            Func<float, float> X = x => BodyW / 2f + x * PxPerM;
            Func<float, float> Y = y => FeetY - y * PxPerM;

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
                var cyan = new Color32(70, 200, 255, 240);     // the mean of all shots, not the last one
                c.Rect(mx - 12f, my - 1f, mx + 12f, my + 1f, cyan);
                c.Rect(mx - 1f, my - 12f, mx + 1f, my + 12f, cyan);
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

        private static byte[] BulletsPng(Vector2[] path, int count, bool measured)
        {
            var c = new Canvas(BoxW, BoxH, Ground);
            c.Rect(BoxW / 2f, 0, BoxW / 2f + 1, BoxH, Grid);
            float midX, k = Fit(path, count, out midX);
            for (int i = 0; measured && i < count && i < path.Length; i++)
                c.Disc(BoxW / 2f + (path[i].x - midX) * k, BoxH - 15f - path[i].y * k, 3.5f, Heat(i, count));
            return c.Png();
        }

        private static byte[] MousePng(Vector2[] path, float take, Spray spray, bool measured, out float control, out string hint)
        {
            int count = Mathf.Min(spray != null ? spray.ShotNet.Count : path.Length - 1, path.Length - 1);
            var c = new Canvas(BoxW, BoxH, Ground);
            c.Rect(BoxW / 2f, 0, BoxW / 2f + 1, BoxH, Grid);
            float midX, k = Fit(path, count, out midX);
            Func<Vector2, Vector2> P = v => new Vector2(BoxW / 2f + (v.x + midX) * k, 15f - v.y * k);
            // the mouse move that cancels the recoil: the path mirrored
            for (int i = 1; measured && i <= count; i++) c.Polyline(new List<Vector2> { P(-path[i - 1]), P(-path[i]) }, 3f, Heat(i, count + 1));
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
            hint = "Spray at a target to see your mouse here.";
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
            if (dy > tol) parts.Add("pull down more");
            else if (dy < -tol) parts.Add("pull down less");
            if (dx > tol) parts.Add("drifts right");
            else if (dx < -tol) parts.Add("drifts left");
            if (parts.Count == 0) { hint = "Clean pull-down."; return; }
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

            // a copy of a picture in Unity's row order (bottom row first)
            public Canvas(int w, int h, Color32[] px)
            {
                _w = w;
                _h = h;
                _px = (Color32[])px.Clone();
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
                    SendReply(player, "Aim trainer off. On again: /aim on");
                    return;
                case "on":
                    st.Off = false;
                    SendReply(player, "Aim trainer on: shoot at a target, the panel appears at the bottom right.");
                    return;
                case "reset":
                    Reset(player, st, st.Weapon);
                    SendReply(player, "Aim trainer: shots of this weapon cleared.");
                    return;
                case "kalib":
                case "calib":
                    st.CalibLeft = CalibSprays;
                    st.CalibRuns = new List<List<Vector2>>();
                    SendReply(player, "Calibration: aim at a wall and spray " + CalibSprays + "x at least " + CalibMinShots + " shots without moving the mouse. Aiming (ADS) and hip fire are saved separately.");
                    return;
                default:
                    SendReply(player, "/aim on|off, /aim reset (clear shots), /aim calib (measure the recoil of the weapon). The panel shows the last 5 minutes of the weapon in your hand.");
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
                        float longest, now = Time.realtimeSinceStartup;
                        _trails[body] = new List<Step> { new Step { At = now - 1f, Feet = at }, new Step { At = now, Feet = at } };
                        var near = Near(null, eye, dir, 375f, 1f, out longest);
                        var st = new State();
                        Land(st, new Flying { Shot = new Shot(), Near = near, Origin = eye, Dir = dir, Speed = 375f, Gravity = 1f, Fired = now - 0.4f });
                        lines.Add("aim " + aim + ": target " + (near.Contains(body) ? "found" : "none") +
                            ", miss lands at " + (st.Shots.Count > 0 ? st.Shots[0].X.ToString("0.00") + ", " + st.Shots[0].Y.ToString("0.00") + " (drop " + (aim.y - st.Shots[0].Y).ToString("0.000") + ")" : "kept out"));
                    }
                    {
                        // bow: the body runs right at 5 m/s, the arrow (50 m/s, 40 m) is led onto its chest 4 m ahead of where it stood at the shot
                        float longest, now = Time.realtimeSinceStartup, fired = now - 1f;
                        _trails[body] = new List<Step> { new Step { At = fired, Feet = at + Vector3.left * 5f }, new Step { At = now, Feet = at } };
                        var chest = at + Vector3.left * 5f + Vector3.right * 4f + Vector3.up * 1.25f;
                        float flight = 40f / 50f;
                        var dir = (chest + Vector3.up * (0.5f * 9.81f * flight * flight) - eye).normalized;
                        var near = Near(null, eye, dir, 50f, 1f, out longest);
                        var st = new State();
                        Land(st, new Flying { Shot = new Shot(), Near = near, Origin = eye, Dir = dir, Speed = 50f, Gravity = 1f, Fired = fired });
                        bool ok = st.Shots.Count == 1 && Mathf.Abs(st.Shots[0].X) < 0.15f && Mathf.Abs(st.Shots[0].Y - 1.25f) < 0.15f;
                        lines.Add((ok ? "PASS" : "FAIL") + " led arrow lands at " + (st.Shots.Count > 0 ? st.Shots[0].X.ToString("0.00") + ", " + st.Shots[0].Y.ToString("0.00") : "nothing") + " (expected about 0, 1.25)");
                        _trails.Remove(body);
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
                    var bullets = BulletsPng(path, 30, true);
                    float control;
                    string hint;
                    var mouse = MousePng(path, take, spray, true, out control, out hint);
                    float sprayMs = (float)watch.Elapsed.TotalMilliseconds;
                    uint crc = FileStorage.server.StoreByCrc(CommunityEntity.ServerInstance.net.ID, FileStorage.Type.png, heat);
                    bool served = FileStorage.server.Get(CommunityEntity.ServerInstance.net.ID, crc, crc) != null;     // how the client asks for it
                    FileStorage.server.Remove(CommunityEntity.ServerInstance.net.ID, crc);
                    lines.Add("png heat " + heat.Length + " B in " + heatMs.ToString("0.0") + " ms, dots " + dots.Length + " B, bullets " + bullets.Length + " B, mouse " + mouse.Length + " B, both " + sprayMs.ToString("0.0") + " ms, stored crc " + crc);
                    lines.Add("ak path (measured " + measured + "): " + string.Join(" ", path.Where((p, i) => i % 5 == 0).Select(p => p.x.ToString("0.0") + "/" + p.y.ToString("0.0"))));
                    lines.Add("body art " + (_bodyArt != null && _bodyArt.Length == BodyW * BodyH ? "loaded" : "MISSING"));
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
