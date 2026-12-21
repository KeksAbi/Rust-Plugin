using System.Collections.Generic;
using System.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;
using Oxide.Game.Rust.Cui;
using UnityEngine;
using Random = UnityEngine.Random;

namespace Oxide.Plugins
{
    [Info("Reaction Trainer", "Alex", "1.0.0")]
    [Description("Reaction range: shoot a start sign, then 20 bots pop up one by one in random compartments")]
    public class ReactionTrainer : RustPlugin
    {
        [PluginReference] private Plugin Lobby, LobbyWorld;

        // ---------- knobs ----------

        private const int Bots = 20;
        private const float MinWait = 0.7f, MaxWait = 2f;     // pause before the next bot, random so nobody can time it
        private const float Countdown = 2f;
        private const int Keep = 10;                          // run averages kept per player and level
        private const int RecordHits = 15;                    // a run counts for the record from this many hits

        private class Level { public string Key, Name; public float Time; }

        private static readonly Level[] Levels =
        {
            new Level { Key = "leicht", Name = "EASY", Time = 3f },
            new Level { Key = "mittel", Name = "MEDIUM", Time = 1.5f },
            new Level { Key = "schwer", Name = "HARD", Time = 0.8f },
        };

        // ---------- room: floats in the air, so it fits every map; metres from the booth, which looks along +z ----------

        private const float Away = 170f, Up = 450f, SlotGap = 40f;   // beside the player, high up, one storey per running session
        private const float Cell = 3f, Front = 18f, Booth = 1.5f;    // compartments start at Front; the booth floor stands Booth higher
        private const int Columns = 5, Tiers = 2;
        private const float SideRoom = 0.7f, Nearest = -1.1f, Deepest = -0.5f;   // where a bot may stand in its compartment; deeper, the dividers hide it

        private const string FloorPrefab = "assets/prefabs/building core/floor/floor.prefab";
        private const string WallPrefab = "assets/prefabs/building core/wall/wall.prefab";
        private const string LowPrefab = "assets/prefabs/building core/wall.low/wall.low.prefab";
        private const string SignPrefab = "assets/prefabs/deployable/signs/sign.large.wood.prefab";
        private const string PlayerPrefab = "assets/prefabs/player/player.prefab";

        // sides of a cell like in LobbyWorld: 0 = -z, 1 = -x, 2 = +z, 3 = +x
        private static readonly Vector3[] SidePos = { new Vector3(0f, 0f, -1.5f), new Vector3(-1.5f, 0f, 0f), new Vector3(0f, 0f, 1.5f), new Vector3(1.5f, 0f, 0f) };
        private static readonly Quaternion WallMale = Quaternion.Euler(90f, 90f, 0f);

        private static readonly string[] Outfits =
        {
            "hazmatsuit", "metal.facemask metal.plate.torso roadsign.kilt hoodie pants shoes.boots", "coffeecan.helmet roadsign.jacket roadsign.kilt hoodie pants shoes.boots", "hoodie pants shoes.boots",
        };

        // ---------- state ----------

        private class Result { public bool Hit, Head; public float Time, First = -1f; }   // seconds, ping taken off; First: until the first shot

        private class Session
        {
            public BasePlayer Player;
            public int Slot;
            public Vector3 Origin, Back;                  // booth floor middle at height 0; where the player came from
            public bool Inside;
            public readonly List<BaseEntity> Parts = new List<BaseEntity>();
            public readonly Dictionary<BaseEntity, string> Signs = new Dictionary<BaseEntity, string>();
            public Level Level;
            public bool Running;
            public float Next;                            // the next bot appears at this time
            public BasePlayer Bot;
            public int Place = -1;
            public float Shown;                           // when the current bot appeared
            public float First = -1f;
            public int Shots;
            public readonly List<Result> Results = new List<Result>();
            public readonly Dictionary<int, float> Fired = new Dictionary<int, float>();   // projectile id, time of the shot
            public bool Record;
        }

        private class Best { public string Name; public float Average, Single; public int Runs; public List<float> Last = new List<float>(); }

        private readonly Dictionary<ulong, Session> _sessions = new Dictionary<ulong, Session>();
        private readonly HashSet<BaseEntity> _parts = new HashSet<BaseEntity>();
        private Dictionary<string, Dictionary<ulong, Best>> _best = new Dictionary<string, Dictionary<ulong, Best>>();   // level, player
        private uint _nextId = 5000000;                   // below 10,000,000 the game treats it as a bot

        private void Init()
        {
            _best = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<string, Dictionary<ulong, Best>>>("ReactionTrainer_Stats") ?? _best;
        }

        private void OnServerInitialized() => timer.Every(0.05f, Tick);

        private void Unload()
        {
            foreach (var s in _sessions.Values.ToList()) End(s, true);
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            Session s;
            if (_sessions.TryGetValue(player.userID, out s)) End(s, true);
        }

        // ---------- entering and leaving ----------

        [ChatCommand("reaction"), ChatCommand("reaktion")]
        private void CmdChat(BasePlayer player, string command, string[] args) => Toggle(player);

        [ConsoleCommand("reaction.ui")]
        private void CmdUi(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null) return;
            player.SendConsoleCommand("lobby.ui close");
            Toggle(player);
        }

        private static bool Yes(object answer) => answer is bool && (bool)answer;

        private void Toggle(BasePlayer player)
        {
            Session s;
            if (_sessions.TryGetValue(player.userID, out s)) { End(s, true); return; }
            if (player.IsDead() || player.IsSleeping()) return;
            if (Lobby == null || !Yes(Lobby.Call("IsInLobby", player))) { player.ChatMessage("<color=#ff7a1a>[Reaction]</color> Only from the lobby."); return; }

            int slot = 0;
            while (_sessions.Values.Any(x => x.Slot == slot)) slot++;
            var at = player.transform.position;
            var inland = new Vector3(-at.x, 0f, -at.z);
            inland = inland.sqrMagnitude > 1f ? inland.normalized : Vector3.right;
            s = new Session { Player = player, Slot = slot, Back = at, Origin = at + inland * Away + Vector3.up * (Up + slot * SlotGap) };
            _sessions[player.userID] = s;
            Build(s);
            // the room has to be on the client before the player stands in it
            timer.Once(1f, () =>
            {
                if (player == null || !player.IsConnected || !_sessions.ContainsValue(s)) return;
                if (!Yes(Lobby?.Call("IsInLobby", player)) || player.IsDead()) { End(s, false); return; }
                ToBooth(s);
                s.Inside = true;
                player.ChatMessage("<color=#ff7a1a>[Reaction]</color> Shoot EASY, MEDIUM or HARD to start. " + Bots + " bots come one by one. Shoot LOBBY or type /reaction to go back.");
                DrawHud(s);
            });
        }

        private bool InRange(ulong id) => _sessions.ContainsKey(id);      // Lobby: far from the lobby, but still training

        private static void ToBooth(Session s)
        {
            s.Player.EnsureDismounted();
            s.Player.Teleport(s.Origin + Vector3.up * (Booth + 0.1f));
            s.Player.viewAngles = Vector3.zero;
            s.Player.SendNetworkUpdateImmediate();
        }

        private void End(Session s, bool back)
        {
            foreach (var pair in _sessions.Where(x => x.Value == s).ToList()) _sessions.Remove(pair.Key);
            RemoveBot(s);
            if (s.Player != null && s.Player.IsConnected)
            {
                CuiHelper.DestroyUi(s.Player, Hud);
                if (back && s.Inside && !s.Player.IsDead()) { s.Player.Teleport(s.Back); s.Player.SendNetworkUpdateImmediate(); }
            }
            foreach (var part in s.Parts) { _parts.Remove(part); if (part != null && !part.IsDestroyed) part.Kill(); }
        }

        // ---------- building ----------

        private void Build(Session s)
        {
            var booth = s.Origin + Vector3.up * Booth;
            for (int x = -1; x <= 1; x++)
            {
                var at = booth + Vector3.right * x * Cell;
                Block(s, FloorPrefab, at, Quaternion.identity);
                Wall(s, LowPrefab, at, 2);
                Wall(s, WallPrefab, at, 0);
            }
            Wall(s, WallPrefab, booth + Vector3.left * Cell, 1);
            Wall(s, WallPrefab, booth + Vector3.right * Cell, 3);

            for (int tier = 0; tier <= Tiers; tier++)
            for (int c = 0; c < Columns; c++)
            {
                var at = CellAt(s, c, tier);
                Block(s, FloorPrefab, at, Quaternion.identity);     // the last tier is the roof
                if (tier == Tiers) continue;
                Wall(s, WallPrefab, at, 2);
                Wall(s, WallPrefab, at, 1);
                if (c == Columns - 1) Wall(s, WallPrefab, at, 3);
            }

            // the signs stand on the roof edge, above every line of fire
            var names = Levels.Select(l => l.Key).Concat(new[] { "lobby" }).ToArray();
            for (int i = 0; i < names.Length; i++)
            {
                var sign = GameManager.server.CreateEntity(SignPrefab, s.Origin + new Vector3((i - 1.5f) * 3.6f, Tiers * Cell + 0.3f, Front - 1.2f), Quaternion.LookRotation(Vector3.back), true) as Signage;
                if (sign == null) continue;
                sign.enableSaving = false;
                sign.Spawn();
                foreach (var g in sign.GetComponents<DestroyOnGroundMissing>()) Object.Destroy(g);
                foreach (var g in sign.GetComponents<GroundWatch>()) Object.Destroy(g);
                s.Parts.Add(sign);
                _parts.Add(sign);
                s.Signs[sign] = names[i];
                if (LobbyWorld != null) LobbyWorld.Call("PaintSign", sign, i < Levels.Length ? Levels[i].Name : "LOBBY", i < Levels.Length ? Levels[i].Time.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " SEC" : "BACK");
            }
        }

        private static Vector3 CellAt(Session s, int column, int tier) => s.Origin + new Vector3((column - (Columns - 1) / 2f) * Cell, tier * Cell, Front);

        private void Wall(Session s, string prefab, Vector3 cell, int side) =>
            Block(s, prefab, cell + SidePos[side], Quaternion.Euler(90f, side * 90f, 0f) * Quaternion.Inverse(WallMale));

        private void Block(Session s, string prefab, Vector3 pos, Quaternion rot)
        {
            var block = GameManager.server.CreateEntity(prefab, pos, rot, true) as BuildingBlock;
            if (block == null) return;
            block.enableSaving = false;
            block.grounded = true;          // nothing holds it up, it must not collapse
            block.Spawn();
            block.ChangeGradeAndSkin(BuildingGrade.Enum.Stone, 0, false, true);
            block.SetHealthToMax();
            s.Parts.Add(block);
            _parts.Add(block);
        }

        private object OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info) => entity != null && _parts.Contains(entity) ? (object)true : null;

        // ---------- the run ----------

        private void Tick()
        {
            if (_sessions.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            foreach (var s in _sessions.Values.ToList())
            {
                var p = s.Player;
                if (p == null || !p.IsConnected) { End(s, false); continue; }
                if (!s.Inside) continue;
                var d = p.transform.position - s.Origin;
                // somewhere else by now: joined a room, died, teleported
                if (p.IsDead() || Yes(Lobby?.Call("IsInRoom", p)) || new Vector2(d.x, d.z).magnitude > 60f) { End(s, false); continue; }
                if (d.y < -3f || d.y > 25f) ToBooth(s);
                if (!s.Running) continue;
                if (s.Bot != null)
                {
                    if (now - s.Shown > s.Level.Time + Ping(p)) Finish(s, new Result { First = s.First });
                }
                else if (now >= s.Next) ShowBot(s, now);
            }
        }

        private void StartRun(Session s, Level level)
        {
            RemoveBot(s);
            s.Level = level;
            s.Running = true;
            var held = s.Player.GetActiveItem();
            if (held != null && held.hasCondition) held.condition = held.maxCondition;     // the lobby only repairs near its spawn
            s.Record = false;
            s.Results.Clear();
            s.Fired.Clear();
            s.Shots = 0;
            s.Next = Time.realtimeSinceStartup + Countdown + Random.Range(0f, 1f);
            DrawHud(s);
        }

        private void ShowBot(Session s, float now)
        {
            int place;
            do place = Random.Range(0, Columns * Tiers); while (place == s.Place);      // never twice in the same compartment
            s.Place = place;
            s.Bot = SpawnBot(CellAt(s, place % Columns, place / Columns) + new Vector3(Random.Range(-SideRoom, SideRoom), 0.05f, Random.Range(Nearest, Deepest)), Random.value < 0.25f);
            s.Shown = now;
            s.First = -1f;
        }

        private BasePlayer SpawnBot(Vector3 pos, bool ducked)
        {
            var body = GameManager.server.CreateEntity(PlayerPrefab, pos, Quaternion.identity) as BasePlayer;
            if (body == null) return null;
            body.enableSaving = false;
            body.userID = ++_nextId;
            body.UserIDString = _nextId.ToString();
            body.displayName = "Ziel";
            body.viewAngles = new Vector3(0f, 180f, 0f);
            body.Spawn();
            body.inventory.Strip();
            foreach (var name in Outfits[Random.Range(0, Outfits.Length)].Split(' '))
            {
                var item = ItemManager.CreateByName(name, 1);
                if (item != null && !item.MoveToContainer(body.inventory.containerWear)) item.Remove();
            }
            body.InitializeHealth(100000f, 100000f);            // the hit marker comes from the damage, the plugin removes the body
            body.modelState.onground = true;
            body.modelState.ducked = ducked;
            body.SendNetworkUpdateImmediate();
            return body;
        }

        private static void RemoveBot(Session s)
        {
            if (s.Bot != null && !s.Bot.IsDestroyed) s.Bot.Kill();
            s.Bot = null;
        }

        private static float Ping(BasePlayer player) => player.net?.connection != null ? Network.Net.sv.GetAveragePing(player.net.connection) / 1000f : 0f;

        private void OnWeaponFired(BaseProjectile gun, BasePlayer player, ItemModProjectile mod, ProtoBuf.ProjectileShoot shoot)
        {
            Session s;
            if (player == null || !_sessions.TryGetValue(player.userID, out s) || !s.Inside) return;
            float now = Time.realtimeSinceStartup;
            if (s.Running)
            {
                s.Shots++;
                // a shot before the bot was even visible is no reaction to it
                float t = now - s.Shown - Ping(player);
                if (s.Bot != null && s.First < 0f && t > 0f) s.First = t;
            }
            if (s.Fired.Count > 400) s.Fired.Clear();
            if (shoot?.projectiles != null) foreach (var p in shoot.projectiles) s.Fired[p.projectileID] = now;
        }

        // every bullet that hits something
        private void OnPlayerAttack(BasePlayer attacker, HitInfo info)
        {
            Session s;
            if (attacker == null || info?.HitEntity == null || !_sessions.TryGetValue(attacker.userID, out s) || !s.Inside) return;
            string sign;
            if (s.Signs.TryGetValue(info.HitEntity, out sign))
            {
                if (s.Running) return;
                NextTick(() =>
                {
                    if (!_sessions.ContainsValue(s)) return;
                    if (sign == "lobby") End(s, true); else if (!s.Running) StartRun(s, Levels.First(l => l.Key == sign));
                });
                return;
            }
            if (!s.Running || s.Bot == null || info.HitEntity != s.Bot) return;
            // up to the shot, not the impact: the flight of the bullet is no reaction time
            float fired;
            if (!s.Fired.TryGetValue(info.ProjectileID, out fired)) fired = Time.realtimeSinceStartup;
            var bot = s.Bot;
            var result = new Result { Hit = true, Head = info.isHeadshot, Time = Mathf.Max(0f, fired - s.Shown - Ping(attacker)), First = s.First };
            NextTick(() => { if (s.Running && s.Bot == bot) Finish(s, result); });      // after the damage, so the hit marker shows
        }

        private void Finish(Session s, Result result)
        {
            RemoveBot(s);
            s.Results.Add(result);
            s.Next = Time.realtimeSinceStartup + Random.Range(MinWait, MaxWait);
            if (s.Results.Count >= Bots)
            {
                s.Running = false;
                Store(s);
            }
            DrawHud(s);
        }

        private static float Average(IEnumerable<Result> results)
        {
            var hits = results.Where(r => r.Hit).ToList();
            return hits.Count > 0 ? hits.Average(r => r.Time) : -1f;
        }

        private Best BestOf(string level, ulong id)
        {
            Dictionary<ulong, Best> all;
            Best best;
            return _best.TryGetValue(level, out all) && all.TryGetValue(id, out best) ? best : null;
        }

        private void Store(Session s)
        {
            float average = Average(s.Results);
            if (average < 0f) return;
            Dictionary<ulong, Best> all;
            if (!_best.TryGetValue(s.Level.Key, out all)) _best[s.Level.Key] = all = new Dictionary<ulong, Best>();
            var best = BestOf(s.Level.Key, s.Player.userID);
            if (best == null) all[s.Player.userID] = best = new Best();
            best.Name = s.Player.displayName;
            best.Runs++;
            best.Last.Add(average);
            if (best.Last.Count > Keep) best.Last.RemoveAt(0);
            float single = s.Results.Where(r => r.Hit).Min(r => r.Time);
            if (best.Single <= 0f || single < best.Single) best.Single = single;
            if (s.Results.Count(r => r.Hit) >= RecordHits && (best.Average <= 0f || average < best.Average)) { best.Average = average; s.Record = true; }
            Interface.Oxide.DataFileSystem.WriteObject("ReactionTrainer_Stats", _best);
        }

        // ---------- panel on the left ----------

        private const string Hud = "ReactionTrainer";
        private const string Bg = "0.06 0.07 0.09 0.9", Card = "0.12 0.13 0.16 0.96", Accent = "1 0.48 0.1 1", Text = "0.93 0.94 0.96 1", Muted = "0.6 0.63 0.68 1", Good = "0.35 0.8 0.45 1", Bad = "0.85 0.28 0.22 1";

        private static string F(float v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
        private static string Ms(float seconds) => seconds >= 0f ? Mathf.RoundToInt(seconds * 1000f) + " ms" : "-";

        private static void Panel(CuiElementContainer ui, string color, float x0, float y0, float x1, float y1) =>
            ui.Add(new CuiPanel { Image = { Color = color }, RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) } }, Hud);

        private static void Label(CuiElementContainer ui, string text, int size, string color, float x0, float y0, float x1, float y1, TextAnchor align = TextAnchor.MiddleLeft) =>
            ui.Add(new CuiLabel { Text = { Text = text, FontSize = size, Color = color, Align = align, Font = "robotocondensed-bold.ttf" }, RectTransform = { AnchorMin = F(x0) + " " + F(y0), AnchorMax = F(x1) + " " + F(y1) } }, Hud);

        private void DrawHud(Session s)
        {
            CuiHelper.DestroyUi(s.Player, Hud);
            CuiHelper.AddUi(s.Player, HudOf(s));
        }

        private CuiElementContainer HudOf(Session s)
        {
            var ui = new CuiElementContainer();
            ui.Add(new CuiPanel { Image = { Color = Bg }, RectTransform = { AnchorMin = "0.01 0.4", AnchorMax = "0.19 0.86" } }, "Hud", Hud);
            Panel(ui, Accent, 0f, 0.994f, 1f, 1f);
            Label(ui, "Reaction" + (s.Level != null ? " · " + s.Level.Name : ""), 14, Text, 0.05f, 0.91f, 0.7f, 0.985f);
            Label(ui, s.Level == null ? "" : s.Results.Count + " / " + Bots, 13, Muted, 0.6f, 0.91f, 0.95f, 0.985f, TextAnchor.MiddleRight);
            if (s.Level == null)
            {
                Label(ui, "Shoot a sign:\nEASY, MEDIUM or HARD.\n\nThen " + Bots + " bots come one by one\nin random compartments.", 12, Muted, 0.05f, 0.4f, 0.95f, 0.9f, TextAnchor.UpperLeft);
                return ui;
            }

            var hits = s.Results.Where(r => r.Hit).ToList();
            var last = s.Results.LastOrDefault();
            var first = s.Results.Where(r => r.First > 0f).ToList();
            float average = Average(s.Results);
            Label(ui, "Latest", 9, Muted, 0.05f, 0.865f, 0.5f, 0.905f);
            Label(ui, last == null ? "-" : last.Hit ? Ms(last.Time) : "MISSED", 20, last == null ? Text : last.Hit ? Good : Bad, 0.05f, 0.775f, 0.52f, 0.87f);
            Label(ui, "Average", 9, Muted, 0.53f, 0.865f, 0.97f, 0.905f);
            Label(ui, Ms(average), 20, Text, 0.53f, 0.775f, 0.97f, 0.87f);

            // one bar per bot: the shorter, the faster; red = missed
            Panel(ui, Card, 0.04f, 0.56f, 0.96f, 0.76f);
            for (int i = 0; i < s.Results.Count; i++)
            {
                var r = s.Results[i];
                float x0 = 0.05f + i * 0.045f, h = r.Hit ? Mathf.Clamp01(r.Time / s.Level.Time) : 1f;
                Panel(ui, r.Hit ? r.Head ? "1 0.82 0.3 1" : Good : Bad, x0, 0.57f, x0 + 0.036f, 0.57f + Mathf.Max(0.01f, 0.18f * h));
            }

            var best = BestOf(s.Level.Key, s.Player != null ? (ulong)s.Player.userID : 0UL);
            var rows = new List<string[]>
            {
                new[] { "Hits", hits.Count + " of " + s.Results.Count },
                new[] { "Headshots (yellow)", hits.Count > 0 ? Mathf.RoundToInt(hits.Count(r => r.Head) * 100f / hits.Count) + "%" : "-" },
                new[] { "Shots per hit", hits.Count > 0 ? (s.Shots / (float)hits.Count).ToString("0.0") : "-" },
                new[] { "Until the first shot", first.Count > 0 ? Ms(first.Average(r => r.First)) : "-" },
                new[] { "Fastest / slowest", hits.Count > 0 ? Mathf.RoundToInt(hits.Min(r => r.Time) * 1000f) + " / " + Ms(hits.Max(r => r.Time)) : "-" },
                new[] { "Your best average", best != null && best.Average > 0f ? Ms(best.Average) : "-" },
                new[] { "Last " + (best != null ? best.Last.Count : 0) + " runs", best != null && best.Last.Count > 0 ? Ms(best.Last.Average()) : "-" },
            };
            float y = 0.545f;
            foreach (var row in rows)
            {
                Label(ui, row[0], 11, Muted, 0.05f, y - 0.052f, 0.66f, y);
                Label(ui, row[1], 11, Text, 0.5f, y - 0.052f, 0.95f, y, TextAnchor.MiddleRight);
                y -= 0.052f;
            }
            if (s.Running) { Label(ui, "Ping is subtracted", 9, Muted, 0.05f, 0.01f, 0.95f, 0.06f); return ui; }

            if (s.Record) Label(ui, "New record!", 13, Accent, 0.05f, 0.125f, 0.95f, 0.18f);
            Dictionary<ulong, Best> all;
            if (_best.TryGetValue(s.Level.Key, out all))
                Label(ui, "Top: " + string.Join("  ", all.Values.Where(b => b.Average > 0f).OrderBy(b => b.Average).Take(3).Select((b, i) => (i + 1) + ". " + b.Name + " " + Mathf.RoundToInt(b.Average * 1000f))), 10, Text, 0.05f, 0.065f, 0.95f, 0.125f);
            Label(ui, "Again: shoot a sign", 10, Muted, 0.05f, 0.01f, 0.95f, 0.06f);
            return ui;
        }

        // ---------- self-check ----------

        // RCON: builds a room without a player; every compartment and sign must be in the line of fire, then the numbers of a fake run
        [ConsoleCommand("reaction.test")]
        private void CmdTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var s = new Session { Origin = new Vector3(0f, 900f, 0f), Level = Levels[1] };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Build(s);
            long buildMs = watch.ElapsedMilliseconds;
            var bodies = new List<BasePlayer>();
            for (int i = 0; i < Columns * Tiers; i++)
                foreach (float x in new[] { -SideRoom, SideRoom }) bodies.Add(SpawnBot(CellAt(s, i % Columns, i / Columns) + new Vector3(x, 0.05f, Deepest), i % 2 == 0));
            timer.Once(1f, () =>
            {
                try
                {
                    int mask = LayerMask.GetMask("Construction", "Deployed", "Player (Server)", "World", "Terrain", "Default");
                    var bad = new List<string>();
                    foreach (float stand in new[] { -3f, 0f, 3f })
                    {
                        var eye = s.Origin + new Vector3(stand, Booth + 1.5f, 0f);
                        foreach (var target in bodies.Cast<BaseEntity>().Concat(s.Signs.Keys))
                        {
                            var aim = target is BasePlayer ? target.transform.position + Vector3.up * 0.9f : target.WorldSpaceBounds().position;
                            RaycastHit hit;
                            var got = Physics.Raycast(eye, aim - eye, out hit, 60f, mask, QueryTriggerInteraction.Ignore) ? hit.collider.ToBaseEntity() : null;
                            if (got != target) bad.Add("from x " + stand + " to " + (target.transform.position - s.Origin).ToString("F1") + " hits " + (got != null ? got.ShortPrefabName : "nothing"));
                        }
                    }
                    RaycastHit floor;
                    bool stands = Physics.Raycast(s.Origin + Vector3.up * (Booth + 1f), Vector3.down, out floor, 2f, mask) && Mathf.Abs(floor.point.y - s.Origin.y - Booth) < 0.15f;
                    int alive = s.Parts.Count(p => p != null && !p.IsDestroyed), painted = s.Signs.Keys.Count(g => ((Signage)g).textureIDs[0] != 0);
                    for (int i = 0; i < Bots; i++) s.Results.Add(new Result { Hit = i % 4 != 0, Head = i % 2 == 0, Time = 0.4f + i * 0.01f, First = 0.3f });
                    float average = Average(s.Results), expected = 0.4f + 0.01f * Enumerable.Range(0, Bots).Where(i => i % 4 != 0).Sum() / (Bots * 0.75f);
                    string json = CuiHelper.ToJson(HudOf(s));
                    bool ok = bad.Count == 0 && stands && alive == s.Parts.Count && painted == s.Signs.Count && s.Signs.Count == 4 && Mathf.Abs(average - expected) < 0.0001f && json.Contains(Ms(expected));
                    Puts((ok ? "PASS" : "FAIL") + ": " + alive + " of " + s.Parts.Count + " parts stand (" + buildMs + " ms), " + painted + " signs painted, booth floor " + (stands ? "ok" : "missing at " + floor.point) + ", " + bodies.Count + " spots checked from 3 places, average " + average.ToString("0.000") + " (expected " + expected.ToString("0.000") + ")" +
                         (bad.Count > 0 ? "\n  " + string.Join("\n  ", bad.Take(12)) : ""));
                }
                finally
                {
                    foreach (var b in bodies) if (b != null && !b.IsDestroyed) b.Kill();
                    End(s, false);
                }
            });
        }
    }
}
