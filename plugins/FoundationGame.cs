using System;
using System.Collections.Generic;
using System.Linq;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("FoundationGame", "Alex", "1.0.0")]
    [Description("/tfound save hands in the foundations on your plot, /tfound rand gives everybody of your team who handed some in two of them by chance")]
    public class FoundationGame : RustPlugin
    {
        [PluginReference] private Plugin Lobby, BaseManager;

        private const int Each = 2, MaxParts = 150, MaxSaves = 10;       // what everybody gets; of one save; of one player
        private const float MaxSize = 70f, Gap = 6f;                     // four of these fit onto a plot of 160 m

        private class Part { public string Prefab; public Vector3 Pos; public Quaternion Rot; public BuildingGrade.Enum Grade; public uint Building; }

        private class Shape
        {
            public ulong Owner;
            public List<Part> Parts;        // seen from the middle of the shape, the height from the plot
            public float Size;
            public bool Drawn;              // was in a draw already: the next save starts a new round
        }

        // ponytail: only in memory, a reload of the plugin or a restart ends the round
        private readonly List<Shape> _shapes = new List<Shape>();

        [ChatCommand("tfound")]
        private void CmdFound(BasePlayer player, string command, string[] args)
        {
            string what = args.Length == 1 ? args[0].ToLowerInvariant() : "";
            string text = what == "save" ? Save(player) : what == "rand" ? Rand(player) : null;
            SendReply(player, text ?? "<color=#ffb040>Foundation game</color>, for you and your team:\n/tfound save = hands in what you have built and empties your plot, as often as you like\n" +
                "/tfound rand = everybody who handed something in gets " + Each + " of all of them by chance on his plot. Build something out of them!\n" + Count(player));
        }

        // his team, or he alone
        private static bool Plays(BasePlayer player, ulong id) => id == player.userID || player.Team != null && player.Team.members.Contains(id);

        private string Count(BasePlayer player)
        {
            var round = _shapes.Where(s => !s.Drawn && Plays(player, s.Owner)).ToList();
            return "Handed in: " + (round.Count == 0 ? "nothing yet" : string.Join(", ", round.GroupBy(s => s.Owner).Select(g => NameOf(g.Key) + " " + g.Count()).ToArray())) +
                (player.Team == null ? ". You are in no team: invite your friend, else you play alone." : ".");
        }

        private static string NameOf(ulong id) => BasePlayer.FindAwakeOrSleeping(id.ToString())?.displayName ?? "somebody who left";

        // his plot, or why not
        private object[] PlotOf(BasePlayer player, out string why)
        {
            var plot = Lobby?.Call("PlotInfo", player) as object[];
            why = plot == null ? "not on a build plot" : !(bool)plot[3] ? "not allowed to change this plot" : !((string)plot[0]).StartsWith("build_") ? "not on a flat plot" : null;
            return why == null ? plot : null;
        }

        private static List<BuildingBlock> BlocksOn(Vector3 center, float half) => BaseNetworkable.serverEntities.OfType<BuildingBlock>().Where(b => !b.IsDestroyed && b.OwnerID != 0 &&
            Mathf.Abs(b.transform.position.x - center.x) <= half && Mathf.Abs(b.transform.position.z - center.z) <= half && Mathf.Abs(b.transform.position.y - center.y) < 200f).ToList();

        private static bool IsFoundation(BuildingBlock b) => b.ShortPrefabName.StartsWith("foundation") && !b.ShortPrefabName.Contains("steps");

        private string Save(BasePlayer player)
        {
            string why;
            var plot = PlotOf(player, out why);
            if (plot == null) return "You are " + why + ".";
            var center = (Vector3)plot[1];
            var blocks = BlocksOn(center, (float)plot[2]);
            if (!blocks.Any(IsFoundation)) return "Place some foundations first.";
            if (blocks.Count > MaxParts) return blocks.Count + " parts are too many, " + MaxParts + " at most.";
            var shape = Read(blocks, center);
            if (shape.Size > MaxSize) return "Too big: " + Mathf.CeilToInt(shape.Size) + " m, " + MaxSize + " m at most.";
            if (_shapes.Count(s => !s.Drawn && s.Owner == player.userID) >= MaxSaves) return "You have handed in " + MaxSaves + " already, that is the most.";
            var gone = BaseManager?.Call("PlotClear", player, center, (float)plot[2]);
            if (!(gone is int) || (int)gone < 0) return "Nothing was saved: the plot could not be emptied.";
            shape.Owner = player.userID;
            _shapes.RemoveAll(s => s.Drawn && Plays(player, s.Owner));
            _shapes.Add(shape);
            return "<color=#40ff40>Handed in</color>, your plot is empty for the next one (/undo brings it back). " + Count(player);
        }

        private static Shape Read(List<BuildingBlock> blocks, Vector3 center)
        {
            var feet = blocks.Select(b => b.WorldSpaceBounds().ToBounds()).ToList();
            float x0 = feet.Min(b => b.min.x), x1 = feet.Max(b => b.max.x), z0 = feet.Min(b => b.min.z), z1 = feet.Max(b => b.max.z);
            var middle = new Vector3((x0 + x1) / 2f, center.y, (z0 + z1) / 2f);
            return new Shape
            {
                Size = Mathf.Max(x1 - x0, z1 - z0),
                // no skins: who gets it may not own them
                Parts = blocks.OrderBy(b => b.transform.position.y).Select(b => new Part { Prefab = b.PrefabName, Pos = b.transform.position - middle, Rot = b.transform.rotation, Grade = b.grade, Building = b.buildingID }).ToList(),
            };
        }

        private string Rand(BasePlayer player)
        {
            var pool = _shapes.Where(s => Plays(player, s.Owner)).ToList();
            if (pool.Count < Each) return "At least " + Each + " have to be handed in. " + Count(player);
            var players = pool.Select(s => s.Owner).Distinct().Select(BasePlayer.FindByID).Where(p => p != null && p.IsConnected).ToList();
            if (!players.Contains(player)) return "Hand something in first: /tfound save.";
            // all or nobody
            var plots = new Dictionary<BasePlayer, object[]>();
            foreach (var p in players)
            {
                string why;
                var plot = PlotOf(p, out why);
                if (plot != null && BlocksOn((Vector3)plot[1], (float)plot[2]).Count > 0) why = "on a plot that is not empty, /clear first";
                if (why != null) return "Not yet: " + p.displayName + " is " + why + ".";
                plots[p] = plot;
            }
            float cell = pool.Max(s => s.Size) + Gap;
            var groups = players.GroupBy(p => (string)plots[p][0]).ToList();       // two may share a plot
            foreach (var g in groups)
                if (Spots(g.Count() * Each, cell, (float)plots[g.First()][2]) == null) return "Not enough room for " + g.Count() + " players on one plot.";

            var hands = Deal(pool, players.Count, n => UnityEngine.Random.Range(0, n));
            foreach (var g in groups)
            {
                var plot = plots[g.First()];
                var spots = Spots(g.Count() * Each, cell, (float)plot[2]);
                int at = 0;
                foreach (var p in g)
                    foreach (var shape in hands[players.IndexOf(p)]) Put(shape, (Vector3)plot[1] + spots[at++], p.userID);
            }
            foreach (var s in pool) s.Drawn = true;
            for (int i = 0; i < players.Count; i++)
                SendReply(players[i], "<color=#40ff40>Drawn!</color> Yours are from " + string.Join(" and ", hands[i].Select(s => s.Owner == players[i].userID ? "yourself" : NameOf(s.Owner)).ToArray()) + ". Build something out of them!");
            return "Again with the same ones: /clear on every plot, then /tfound rand. The next /tfound save starts a new round.";
        }

        // Everybody gets two different ones; one comes a second time only when all are given out
        private static List<List<Shape>> Deal(List<Shape> pool, int players, Func<int, int> random)
        {
            var deck = new List<Shape>();
            var hands = Enumerable.Range(0, players).Select(i => new List<Shape>()).ToList();
            for (int round = 0; round < Each; round++)
                foreach (var hand in hands)
                {
                    var free = deck.Where(s => !hand.Contains(s)).ToList();
                    if (free.Count == 0) { deck.AddRange(pool); free = deck.Where(s => !hand.Contains(s)).ToList(); }
                    var one = free[random(free.Count)];
                    deck.Remove(one);
                    hand.Add(one);
                }
            return hands;
        }

        // rows around the middle of the plot; null = too many
        private static List<Vector3> Spots(int count, float cell, float half)
        {
            int columns = Math.Min(count, Mathf.FloorToInt((2f * half + Gap) / cell));
            if (columns == 0) return null;
            int rows = (count + columns - 1) / columns;
            if (rows * cell > 2f * half + Gap) return null;
            return Enumerable.Range(0, count).Select(i => new Vector3((i % columns - (columns - 1) / 2f) * cell, 0f, (i / columns - (rows - 1) / 2f) * cell)).ToList();
        }

        private static List<BaseEntity> Put(Shape shape, Vector3 at, ulong owner)
        {
            var buildings = new Dictionary<uint, BuildingBlock>();
            var made = new List<BaseEntity>();
            foreach (var part in shape.Parts)
            {
                var block = GameManager.server.CreateEntity(part.Prefab, at + part.Pos, part.Rot) as BuildingBlock;
                if (block == null) continue;
                block.OwnerID = owner;
                block.grounded = true;          // as in a loaded base: it stands the way it was
                block.Spawn();
                BuildingBlock first;
                if (buildings.TryGetValue(part.Building, out first)) block.AttachToBuilding(first);
                else { block.AttachToBuilding(BuildingManager.server.NewBuildingID()); buildings[part.Building] = block; }
                block.ChangeGradeAndSkin(part.Grade, 0, false, true);
                block.SetHealthToMax();
                made.Add(block);
            }
            return made;
        }

        // ---- RCON tfound.test: the draw, the places, and a shape that is read, placed again and read once more, high up in the air ----

        [ConsoleCommand("tfound.test")]
        private void CcTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var bad = new List<string>();
            var made = new List<BaseEntity>();
            try
            {
                bad.AddRange(TestDraw());
                var at = new Vector3(0f, 760f, -1700f);
                var source = new Shape { Parts = new List<Part>() };
                for (int i = 0; i < 3; i++) source.Parts.Add(new Part { Prefab = "assets/prefabs/building core/foundation/foundation.prefab", Pos = new Vector3(3f * i, 0.5f, 0f), Rot = Quaternion.identity, Grade = i == 0 ? BuildingGrade.Enum.Stone : BuildingGrade.Enum.Twigs, Building = i == 2 ? 2u : 1u });
                made.AddRange(Put(source, at, 996));
                Physics.SyncTransforms();
                var shape = Read(BlocksOn(at, 20f), at);
                if (shape.Parts.Count != 3 || Mathf.Abs(shape.Size - 9f) > 0.5f) bad.Add("read " + shape.Parts.Count + " parts, " + shape.Size + " m");
                var there = at + new Vector3(60f, 0f, 0f);
                made.AddRange(Put(shape, there, 996));
                Physics.SyncTransforms();
                var blocks = BlocksOn(there, 20f);
                var again = Read(blocks, there);
                if (again.Parts.Count != 3 || !shape.Parts.All(p => again.Parts.Any(q => Vector3.Distance(p.Pos, q.Pos) < 0.02f && p.Grade == q.Grade))) bad.Add("the placed one is another one");
                if (blocks.Select(b => b.buildingID).Distinct().Count() != 2) bad.Add("separate buildings became " + blocks.Select(b => b.buildingID).Distinct().Count());
            }
            catch (Exception e) { bad.Add(e.ToString()); }
            finally { foreach (var e in made) if (e != null && !e.IsDestroyed) e.Kill(); }
            Puts("tfound.test: " + (bad.Count == 0 ? "PASS" : "FAIL " + string.Join("; ", bad.ToArray())));
        }

        private static List<string> TestDraw()
        {
            var bad = new List<string>();
            var random = new System.Random(1);
            for (int size = Each; size <= 7; size++)
                for (int players = 1; players <= 5; players++)
                    for (int turn = 0; turn < 50; turn++)
                    {
                        var pool = Enumerable.Range(0, size).Select(i => new Shape()).ToList();
                        var hands = Deal(pool, players, n => random.Next(n));
                        if (hands.Count != players || hands.Any(h => h.Count != Each || h.Distinct().Count() != Each)) { bad.Add("draw: " + players + " players, " + size + " shapes"); break; }
                        if (size >= players * Each && hands.SelectMany(h => h).Distinct().Count() != players * Each) { bad.Add("draw: one twice although enough are there"); break; }
                    }
            foreach (int count in new[] { 2, 4 })
            {
                var spots = Spots(count, MaxSize + Gap, 80f);
                if (spots == null || spots.Count != count || spots.Any(s => Mathf.Abs(s.x) + MaxSize / 2f > 80f || Mathf.Abs(s.z) + MaxSize / 2f > 80f)) { bad.Add("places: " + count + " do not fit"); continue; }
                for (int i = 0; i < count; i++) for (int k = 0; k < i; k++) if (Mathf.Max(Mathf.Abs(spots[i].x - spots[k].x), Mathf.Abs(spots[i].z - spots[k].z)) < MaxSize) bad.Add("places: two on top of each other");
            }
            if (Spots(6, MaxSize + Gap, 80f) != null) bad.Add("places: six big ones fit");
            return bad;
        }
    }
}
