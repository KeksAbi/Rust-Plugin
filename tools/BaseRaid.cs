    // <baseraid> pure raid-path logic + plan PNG, no game types (only System, System.Collections.Generic,
    // fully qualified System.IO / System.IO.Compression). Paste nested inside the plugin class.
    // tools/test-baseraid.ps1 wraps this file in a class and compiles it on its own.
    public static class BaseRaid
    {
        public class Part
        {
            public string Short;      // short prefab name
            public int Grade = -1;    // building blocks: 0 twig, 1 wood, 2 stone, 3 metal, 4 armored; else -1
            public double X, Y, Z;    // world pivot. Floor-likes: Y = walking surface. Wall-likes: Y = wall bottom
            public double[] Poly;     // floor-likes: corner x,z pairs
            public double Ax, Az, Bx, Bz; // wall-likes: bottom end points (x,z)
            public double SoftX, SoftZ;   // walls: unit vector to the soft side, 0,0 = unknown
        }
        public enum Tool { Rocket, C4, Satchel, ExploAmmo, Cheapest }
        public class Step { public int Part; public string Label; public Dictionary<string, int> Use = new Dictionary<string, int>(); public int Sulfur; }
        public class Result { public bool Ok; public string Error; public int Sulfur; public Dictionary<string, int> Total = new Dictionary<string, int>(); public List<Step> Steps = new List<Step>(); }

        // ---- explosive data: index 0 rocket, 1 C4, 2 satchel, 3 explosive 5.56 ----
        static readonly string[] Keys = { "rocket", "c4", "satchel", "explo" };
        static readonly int[] SulfurPer = { 1400, 2200, 480, 25 };
        static readonly string[] One = { "Rocket", "C4", "Satchel", "Explo ammo" };
        static readonly string[] Many = { "Rockets", "C4", "Satchels", "Explo ammo" };

        // hits needed per building grade (walls, floors, foundations of one grade share numbers)
        static readonly int[][] GradeHits =
        {
            new[] { 1, 1, 1, 5 },       // twig
            new[] { 2, 1, 3, 49 },      // wood
            new[] { 4, 2, 10, 185 },    // stone
            new[] { 8, 4, 23, 400 },    // sheet metal
            new[] { 15, 8, 46, 799 },   // armored
        };
        static readonly int[] WoodDoor = { 1, 1, 2, 19 }, SheetDoor = { 2, 1, 4, 63 }, Garage = { 3, 2, 9, 150 }, ArmorDoor = { 4, 2, 12, 200 };

        // inserts: hits and German name. Doors/garage/hatch from the brief; window/frame inserts are estimates (rustlabs unreachable)
        static readonly Dictionary<string, KeyValuePair<string, int[]>> Inserts = new Dictionary<string, KeyValuePair<string, int[]>>
        {
            { "door.hinged.wood", P("Wooden door", WoodDoor) },
            { "door.hinged.metal", P("Sheet metal door", SheetDoor) },
            { "door.hinged.toptier", P("Armored door", ArmorDoor) },
            { "door.double.hinged.wood", P("Wooden double door", WoodDoor) },
            { "door.double.hinged.metal", P("Sheet metal double door", SheetDoor) },
            { "door.double.hinged.toptier", P("Armored double door", ArmorDoor) },
            { "wall.frame.garagedoor", P("Garage door", Garage) },
            { "floor.ladder.hatch", P("Ladder hatch", SheetDoor) },
            { "floor.triangle.ladder.hatch", P("Ladder hatch", SheetDoor) },
            { "floor.grill", P("Floor grill", SheetDoor) },
            { "floor.triangle.grill", P("Floor grill", SheetDoor) },
            { "wall.window.bars.wood", P("Wooden window bars", WoodDoor) },
            { "wall.window.bars.metal", P("Metal window bars", SheetDoor) },
            { "wall.window.bars.toptier", P("Reinforced window bars", SheetDoor) },
            { "wall.window.glass.reinforced", P("Strengthened glass window", SheetDoor) },
            { "shutter.wood.a", P("Shutters", WoodDoor) },
            { "shutter.metal.embrasure.a", P("Embrasure", SheetDoor) },
            { "shutter.metal.embrasure.b", P("Embrasure", SheetDoor) },
            { "wall.frame.shopfront", P("Shop front", WoodDoor) },
            { "wall.frame.shopfront.metal", P("Metal shop front", Garage) },
            { "wall.frame.cell", P("Cell wall", SheetDoor) },
            { "wall.frame.cell.gate", P("Cell door", SheetDoor) },
            { "wall.frame.fence", P("Chainlink fence", SheetDoor) },
            { "wall.frame.fence.gate", P("Chainlink gate", SheetDoor) },
            { "wall.frame.netting", P("Netting", GradeHits[0]) },
        };
        static KeyValuePair<string, int[]> P(string n, int[] h) { return new KeyValuePair<string, int[]>(n, h); }

        static readonly HashSet<string> FloorKinds = new HashSet<string> { "foundation", "foundation.triangle", "floor", "floor.triangle", "floor.frame", "floor.triangle.frame", "roof", "roof.triangle" };
        static readonly HashSet<string> WallKinds = new HashSet<string> { "wall", "wall.half", "wall.low", "wall.doorway", "wall.window", "wall.frame" };
        static readonly string[] GradeName = { "Twig ", "Wood ", "Stone ", "Metal ", "Armored " };

        static bool IsFrame(string s) { return s == "floor.frame" || s == "floor.triangle.frame"; }
        static bool IsOpening(string s) { return s == "wall.doorway" || s == "wall.window" || s == "wall.frame"; }

        // which host an insert snaps to: a wall kind, "floor" for floor frames, null = not an insert
        static string Host(string s)
        {
            if (s.StartsWith("door.hinged.")) return "wall.doorway";
            if (s.StartsWith("door.double.hinged.") || s.StartsWith("wall.frame.")) return "wall.frame";
            if (s.StartsWith("wall.window.") || s.StartsWith("shutter.")) return "wall.window";
            if (s.Contains("ladder.hatch") || s.StartsWith("floor.grill") || s.StartsWith("floor.triangle.grill")) return "floor";
            return null;
        }

        static int G(Part p) { return Math.Max(0, Math.Min(4, p.Grade)); }

        static int[] Hits(Part p)
        {
            if (FloorKinds.Contains(p.Short) || WallKinds.Contains(p.Short)) return GradeHits[G(p)];
            KeyValuePair<string, int[]> e;
            if (Inserts.TryGetValue(p.Short, out e)) return e.Value;
            if (p.Short.Contains("toptier")) return ArmorDoor;
            if (p.Short.Contains("wood")) return WoodDoor;
            return SheetDoor;
        }

        static string Name(Part p)
        {
            KeyValuePair<string, int[]> e;
            if (Inserts.TryGetValue(p.Short, out e)) return e.Key;
            string k;
            switch (p.Short)
            {
                case "wall": case "wall.half": case "wall.low": k = "wall"; break;
                case "wall.doorway": k = "doorway"; break;
                case "wall.window": k = "window wall"; break;
                case "wall.frame": k = "wall frame"; break;
                case "foundation": case "foundation.triangle": k = "foundation"; break;
                case "floor": case "floor.triangle": k = "floor"; break;
                case "floor.frame": case "floor.triangle.frame": k = "floor frame"; break;
                case "roof": case "roof.triangle": k = "roof"; break;
                default: return p.Short;
            }
            return GradeName[G(p)] + k;
        }

        // cheapest way to destroy one barrier with the allowed tools
        static Step Hit(IList<Part> parts, int idx, Tool tool, bool melee)
        {
            Part p = parts[idx];
            var s = new Step { Part = idx };
            if (melee && tool == Tool.Cheapest)
            {
                s.Use["melee"] = 1;
                s.Label = Name(p) + ": melee (soft side)";
                return s;
            }
            int[] n = Hits(p);
            int[] best = new int[4];
            if (tool != Tool.Cheapest) best[(int)tool] = n[(int)tool];
            else
            {
                // each hit is a 1/count share of the barrier; try every rocket/C4/satchel combo, fill the rest with explo
                int bestCost = int.MaxValue;
                for (int r = 0; r <= n[0]; r++)
                    for (int c = 0; c <= n[1]; c++)
                        for (int sa = 0; sa <= n[2]; sa++)
                        {
                            double share = (double)r / n[0] + (double)c / n[1] + (double)sa / n[2];
                            int e = share >= 1 - 1e-9 ? 0 : (int)Math.Ceiling((1 - share) * n[3] - 1e-9);
                            int cost = r * SulfurPer[0] + c * SulfurPer[1] + sa * SulfurPer[2] + e * SulfurPer[3];
                            if (cost < bestCost) { bestCost = cost; best = new[] { r, c, sa, e }; }
                        }
            }
            var text = new List<string>();
            for (int t = 0; t < 4; t++)
            {
                if (best[t] == 0) continue;
                s.Use[Keys[t]] = best[t];
                s.Sulfur += best[t] * SulfurPer[t];
                text.Add(best[t] + " " + (best[t] == 1 ? One[t] : Many[t]));
            }
            s.Label = Name(p) + ": " + string.Join(" + ", text.ToArray());
            return s;
        }

        // ---- geometry model shared by Solve and PlanPng ----
        class Edge { public double Ax, Az, Bx, Bz, Y; public int L = -1, R = -1; public List<int> Walls = new List<int>(); }
        class Model
        {
            public List<int> Cells = new List<int>();          // cell -> floor-like part index
            public List<double[]> Center = new List<double[]>(); // cell -> centroid x,z
            public List<List<int>> CellEdges = new List<List<int>>();
            public List<Edge> Edges = new List<Edge>();
            public Dictionary<long, List<int>> Grid = new Dictionary<long, List<int>>();
            public Dictionary<int, List<int>> Ins = new Dictionary<int, List<int>>(); // host part -> insert parts
            public Dictionary<int, int> WallEdge = new Dictionary<int, int>();
            public List<int> Tcs = new List<int>();
        }

        const double Tol = 0.25, Level = 3.0;

        static long Key(long x, long y, long z) { return (x + 100000) * 4000000000L + (y + 1000) * 2000000 + (z + 100000); }

        static bool Near(double ax, double az, double bx, double bz) { return Math.Abs(ax - bx) < Tol && Math.Abs(az - bz) < Tol; }

        static int FindEdge(Model m, double y, double ax, double az, double bx, double bz)
        {
            long gx = (long)Math.Round((ax + bx) / 2), gy = (long)Math.Round(y / Level), gz = (long)Math.Round((az + bz) / 2);
            for (long dx = -1; dx <= 1; dx++)
                for (long dy = -1; dy <= 1; dy++)
                    for (long dz = -1; dz <= 1; dz++)
                    {
                        List<int> list;
                        if (!m.Grid.TryGetValue(Key(gx + dx, gy + dy, gz + dz), out list)) continue;
                        foreach (int i in list)
                        {
                            Edge e = m.Edges[i];
                            if (Math.Abs(e.Y - y) > 0.3) continue;
                            if ((Near(e.Ax, e.Az, ax, az) && Near(e.Bx, e.Bz, bx, bz)) || (Near(e.Ax, e.Az, bx, bz) && Near(e.Bx, e.Bz, ax, az))) return i;
                        }
                    }
            return -1;
        }

        // which side of the edge line a point is on (sign only)
        static double Side(Edge e, double[] p) { return Math.Sign((e.Bx - e.Ax) * (p[1] - e.Az) - (e.Bz - e.Az) * (p[0] - e.Ax)); }

        // all edges on the line a-b with a height in ylo..yhi, closest to ylo first
        static List<int> FindEdges(Model m, double ylo, double yhi, double ax, double az, double bx, double bz)
        {
            var found = new List<int>();
            long gx = (long)Math.Round((ax + bx) / 2), gz = (long)Math.Round((az + bz) / 2);
            for (long gy = (long)Math.Floor(ylo / Level) - 1; gy <= (long)Math.Ceiling(yhi / Level) + 1; gy++)
                for (long dx = -1; dx <= 1; dx++)
                    for (long dz = -1; dz <= 1; dz++)
                    {
                        List<int> list;
                        if (!m.Grid.TryGetValue(Key(gx + dx, gy, gz + dz), out list)) continue;
                        foreach (int i in list)
                        {
                            Edge e = m.Edges[i];
                            if (e.Y < ylo || e.Y > yhi || found.Contains(i)) continue;
                            if ((Near(e.Ax, e.Az, ax, az) && Near(e.Bx, e.Bz, bx, bz)) || (Near(e.Ax, e.Az, bx, bz) && Near(e.Bx, e.Bz, ax, az))) found.Add(i);
                        }
                    }
            found.Sort((x, y) => m.Edges[x].Y.CompareTo(m.Edges[y].Y));
            return found;
        }

        static Model Build(IList<Part> parts)
        {
            var m = new Model();
            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p.Short == null) continue;
                if (p.Short.StartsWith("cupboard.tool")) m.Tcs.Add(i);
                if (!FloorKinds.Contains(p.Short) || p.Poly == null || p.Poly.Length < 6) continue;
                int c = m.Cells.Count, k = p.Poly.Length / 2;
                double cx = 0, cz = 0;
                for (int j = 0; j < k; j++) { cx += p.Poly[2 * j] / k; cz += p.Poly[2 * j + 1] / k; }
                m.Cells.Add(i);
                m.Center.Add(new[] { cx, cz });
                var mine = new List<int>();
                for (int j = 0; j < k; j++)
                {
                    double ax = p.Poly[2 * j], az = p.Poly[2 * j + 1], bx = p.Poly[(2 * j + 2) % (2 * k)], bz = p.Poly[(2 * j + 3) % (2 * k)];
                    int e = FindEdge(m, p.Y, ax, az, bx, bz);
                    if (e < 0)
                    {
                        e = m.Edges.Count;
                        m.Edges.Add(new Edge { Ax = ax, Az = az, Bx = bx, Bz = bz, Y = p.Y, L = c });
                        long key = Key((long)Math.Round((ax + bx) / 2), (long)Math.Round(p.Y / Level), (long)Math.Round((az + bz) / 2));
                        List<int> list;
                        if (!m.Grid.TryGetValue(key, out list)) m.Grid[key] = list = new List<int>();
                        list.Add(e);
                    }
                    else if (m.Edges[e].R < 0 && m.Edges[e].L != c) m.Edges[e].R = c;
                    mine.Add(e);
                }
                m.CellEdges.Add(mine);
            }
            // a wall blocks every floor edge on its line from its bottom up to 2 m higher (half-height floors too)
            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p.Short == null || !WallKinds.Contains(p.Short)) continue;
                var found = FindEdges(m, p.Y - 0.3, p.Y + 2.0, p.Ax, p.Az, p.Bx, p.Bz);
                if (found.Count == 0) continue; // wall with no floor next to it: not part of any cell
                foreach (int e in found) m.Edges[e].Walls.Add(i);
                m.WallEdge[i] = found[0];
            }
            // open edges of floors at different heights on the same line (a half step) lead into each other, not outside
            for (int a = 0; a < m.Edges.Count; a++)
            {
                Edge ea = m.Edges[a];
                if (ea.R >= 0) continue;
                foreach (int b in FindEdges(m, ea.Y - 1.6, ea.Y + 1.6, ea.Ax, ea.Az, ea.Bx, ea.Bz))
                {
                    Edge eb = m.Edges[b];
                    if (b == a || eb.R >= 0 || eb.L == ea.L) continue;
                    if (Side(ea, m.Center[ea.L]) * Side(ea, m.Center[eb.L]) >= 0) continue; // stacked, not side by side
                    ea.R = eb.L; eb.R = ea.L;
                    foreach (int w in eb.Walls) if (!ea.Walls.Contains(w)) ea.Walls.Add(w);
                    eb.Walls = new List<int>(ea.Walls);
                    break;
                }
            }
            // inserts snap to the nearest matching host on the same level (< 1.6 m)
            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                string host = p.Short == null ? null : Host(p.Short);
                if (host == null) continue;
                int best = -1;
                double bestD = 1.6;
                if (host == "floor")
                {
                    foreach (int c in m.Cells)
                    {
                        Part f = parts[c];
                        if (!IsFrame(f.Short) || Math.Abs(f.Y - p.Y) > 0.5) continue;
                        double d = Math.Min(Dist(f.X, f.Z, p.X, p.Z), Dist(Centroid(f, 0), Centroid(f, 1), p.X, p.Z));
                        if (d < bestD) { bestD = d; best = c; }
                    }
                }
                else
                {
                    foreach (int w in m.WallEdge.Keys)
                    {
                        Part f = parts[w];
                        double dy = p.Y - f.Y;
                        if (f.Short != host || dy < -0.5 || dy > 2.5) continue;
                        double d = Dist((f.Ax + f.Bx) / 2, (f.Az + f.Bz) / 2, p.X, p.Z);
                        if (d < bestD) { bestD = d; best = w; }
                    }
                }
                if (best < 0) continue;
                List<int> list;
                if (!m.Ins.TryGetValue(best, out list)) m.Ins[best] = list = new List<int>();
                list.Add(i);
            }
            return m;
        }

        static double Dist(double ax, double az, double bx, double bz) { return Math.Sqrt((ax - bx) * (ax - bx) + (az - bz) * (az - bz)); }

        static double Centroid(Part p, int axis)
        {
            double s = 0;
            int k = p.Poly.Length / 2;
            for (int j = 0; j < k; j++) s += p.Poly[2 * j + axis];
            return s / k;
        }

        static bool Inside(double[] poly, double x, double z)
        {
            bool inside = false;
            int k = poly.Length / 2;
            for (int i = 0, j = k - 1; i < k; j = i++)
            {
                double xi = poly[2 * i], zi = poly[2 * i + 1], xj = poly[2 * j], zj = poly[2 * j + 1];
                if ((zi > z) != (zj > z) && x < (xj - xi) * (z - zi) / (zj - zi) + xi) inside = !inside;
            }
            return inside;
        }

        // ---- solver ----
        class Link { public int To, Edge = -1, Floor = -1; public bool Up; public double Px, Pz; }

        public static Result Solve(IList<Part> parts, Tool tool)
        {
            var res = new Result();
            Model m = Build(parts);
            int n = m.Cells.Count;

            // target cells: the cell holding a TC pivot
            var target = new bool[n + 1];
            bool anyTc = false;
            foreach (int t in m.Tcs)
            {
                Part tc = parts[t];
                for (int c = 0; c < n; c++)
                {
                    Part f = parts[m.Cells[c]];
                    if (tc.Y >= f.Y - 0.3 && tc.Y <= f.Y + 2.5 && Inside(f.Poly, tc.X, tc.Z)) { target[c + 1] = true; anyTc = true; break; }
                }
            }
            if (!anyTc) { res.Error = "No TC"; return res; }

            // node 0 = outside, node c+1 = cell c
            var adj = new List<Link>[n + 1];
            for (int i = 0; i <= n; i++) adj[i] = new List<Link>();
            for (int c = 0; c < n; c++)
            {
                double cx = m.Center[c][0], cz = m.Center[c][1];
                foreach (int ei in m.CellEdges[c])
                {
                    Edge e = m.Edges[ei];
                    int other = e.L == c ? e.R : e.L;
                    adj[c + 1].Add(new Link { To = other + 1, Edge = ei, Px = cx, Pz = cz });
                    if (other < 0) // attacker stands outside: mirror the cell centre across the edge
                        adj[0].Add(new Link { To = c + 1, Edge = ei, Px = e.Ax + e.Bx - cx, Pz = e.Az + e.Bz - cz });
                }
                // the ceiling: lowest floor-like piece over this cell, 0.5 to 4.6 m up (a half wall stack is 4.5 m), any shape
                // ponytail: O(cells^2) scan, fine for a few thousand cells; use the edge grid if bases get bigger
                Part f = parts[m.Cells[c]];
                int above = -1;
                for (int u = 0; u < n; u++)
                {
                    Part g = parts[m.Cells[u]];
                    double dy = g.Y - f.Y;
                    if (dy < 0.5 || dy > 4.6 || (above >= 0 && g.Y >= parts[m.Cells[above]].Y)) continue;
                    if (Inside(g.Poly, cx, cz) || Inside(f.Poly, m.Center[u][0], m.Center[u][1])) above = u;
                }
                if (above < 0) { adj[c + 1].Add(new Link { To = 0 }); adj[0].Add(new Link { To = c + 1 }); } // open roof
                else if (!parts[m.Cells[above]].Short.StartsWith("foundation"))
                {
                    adj[c + 1].Add(new Link { To = above + 1, Floor = m.Cells[above], Up = true });
                    adj[above + 1].Add(new Link { To = c + 1, Floor = m.Cells[above] });
                }
            }

            // Dijkstra on sulfur from outside to any TC cell
            var dist = new long[n + 1];
            var prev = new int[n + 1];
            var how = new List<Step>[n + 1];
            for (int i = 0; i <= n; i++) { dist[i] = long.MaxValue; prev[i] = -1; }
            dist[0] = 0;
            var queue = new SortedSet<long> { 0 };
            int goal = -1;
            while (queue.Count > 0)
            {
                long top = queue.Min;
                queue.Remove(top);
                int u = (int)(top & 0xFFFFF);
                if ((top >> 20) != dist[u]) continue;
                if (target[u]) { goal = u; break; }
                foreach (Link l in adj[u])
                {
                    var steps = Cross(parts, m, l, tool);
                    long d = dist[u];
                    foreach (Step s in steps) d += s.Sulfur;
                    if (d >= dist[l.To]) continue;
                    dist[l.To] = d;
                    prev[l.To] = u;
                    how[l.To] = steps;
                    queue.Add((d << 20) + l.To);
                }
            }
            if (goal < 0) { res.Error = "No path to the TC"; return res; }

            var path = new List<List<Step>>();
            for (int v = goal; v != 0; v = prev[v]) path.Add(how[v]);
            path.Reverse();
            foreach (var list in path)
                foreach (Step s in list)
                {
                    res.Steps.Add(s);
                    res.Sulfur += s.Sulfur;
                    foreach (var kv in s.Use)
                    {
                        int have;
                        res.Total.TryGetValue(kv.Key, out have);
                        res.Total[kv.Key] = have + kv.Value;
                    }
                }
            // floor of every step for the step list (inserts count on their wall or floor frame)
            var levels = Levels(parts, m);
            foreach (Step s in res.Steps) s.Label = "F" + (LevelOf(levels, parts[HostOf(m, s.Part)].Y) + 1) + " " + s.Label;
            res.Ok = true;
            return res;
        }

        static int Sum(List<Step> steps) { int s = 0; foreach (Step x in steps) s += x.Sulfur; return s; }

        // what must be destroyed to take one link
        static List<Step> Cross(IList<Part> parts, Model m, Link l, Tool tool)
        {
            var steps = new List<Step>();
            if (l.Edge >= 0)
            {
                Edge e = m.Edges[l.Edge];
                foreach (int w in e.Walls)
                {
                    Part p = parts[w];
                    if (p.Short == "wall.half" || p.Short == "wall.low") continue; // climbable
                    double mx = (p.Ax + p.Bx) / 2, mz = (p.Az + p.Bz) / 2;
                    bool soft = (l.Px - mx) * p.SoftX + (l.Pz - mz) * p.SoftZ > 1e-6;
                    steps.AddRange(Pass(parts, m, w, tool, p.Grade == 1 && soft, IsOpening(p.Short)));
                }
            }
            else if (l.Floor >= 0)
            {
                Part f = parts[l.Floor];
                steps.AddRange(Pass(parts, m, l.Floor, tool, l.Up && f.Grade == 1, IsFrame(f.Short)));
            }
            return steps;
        }

        // an opening is free when empty, else the cheaper of its inserts or the host itself
        static List<Step> Pass(IList<Part> parts, Model m, int host, Tool tool, bool melee, bool opening)
        {
            var self = new List<Step> { Hit(parts, host, tool, melee) };
            if (!opening) return self;
            var through = new List<Step>();
            List<int> ins;
            if (m.Ins.TryGetValue(host, out ins))
                foreach (int i in ins) through.Add(Hit(parts, i, tool, false));
            return Sum(through) <= self[0].Sulfur ? through : self;
        }

        // ---- plan PNG ----
        static readonly byte[][] Fill = { C(236, 222, 200), C(232, 214, 186), C(220, 220, 220), C(185, 185, 190), C(180, 192, 212) };
        static readonly byte[][] Line = { C(170, 140, 90), C(150, 105, 55), C(110, 110, 110), C(55, 55, 60), C(55, 75, 120) };
        static readonly byte[] InsertCol = C(255, 140, 0), Hi = C(225, 0, 0), HiFill = C(255, 175, 175), FloorBox = C(90, 90, 95), Tc = C(0, 160, 80), Ink = C(255, 255, 255), Border = C(200, 200, 200), Bg = C(255, 255, 255), CellLine = C(160, 160, 160);
        static byte[] C(int r, int g, int b) { return new[] { (byte)r, (byte)g, (byte)b }; }

        // Canvas of the plan picture. The UI box has about this aspect on a 16:9 screen, so the base keeps
        // its true proportions instead of being stretched.
        public const int PlanW = 960, PlanH = 660;

        // floor heights, lowest first: heights less than 2 m apart count as one floor (half-height steps join the floor below)
        static List<double> Levels(IList<Part> parts, Model m)
        {
            var ys = new List<double>();
            foreach (int c in m.Cells) ys.Add(parts[c].Y);
            ys.Sort();
            var levels = new List<double>();
            foreach (double y in ys) if (levels.Count == 0 || y - levels[levels.Count - 1] > 2.0) levels.Add(y);
            if (levels.Count == 0) levels.Add(0);
            return levels;
        }

        static int LevelOf(List<double> levels, double y)
        {
            int best = 0;
            for (int i = 0; i < levels.Count; i++) if (levels[i] <= y + 0.5) best = i;
            return best;
        }

        // the part an insert (door, window, hatch) sits in; the part itself otherwise
        static int HostOf(Model m, int part)
        {
            foreach (var kv in m.Ins) if (kv.Value.Contains(part)) return kv.Key;
            return part;
        }

        // The foundation footprint (ground floor with its walls, doors and windows), seen from above, with the
        // whole raid path on top: steps on upper floors are drawn where they are in x/z; the step list names their floor.
        public static byte[] PlanPng(IList<Part> parts, IList<int> highlight)
        {
            Model m = Build(parts);
            var steps = highlight ?? new int[0];
            var levels = Levels(parts, m);

            // frame: the footprint plus every raid step (upper floors may stick out)
            double minX = double.MaxValue, maxX = double.MinValue, minZ = double.MaxValue, maxZ = double.MinValue;
            Action<double, double> grow = (x, z) => { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z); };
            foreach (int c in m.Cells)
                if (LevelOf(levels, parts[c].Y) == 0)
                    for (int j = 0; j < parts[c].Poly.Length; j += 2) grow(parts[c].Poly[j], parts[c].Poly[j + 1]);
            foreach (int part in steps)
            {
                Part host = parts[HostOf(m, part)];
                if (host.Poly != null) for (int j = 0; j < host.Poly.Length; j += 2) grow(host.Poly[j], host.Poly[j + 1]);
                else { grow(host.Ax, host.Az); grow(host.Bx, host.Bz); }
            }
            if (minX > maxX) { minX = minZ = -1; maxX = maxZ = 1; }

            const double margin = 1.5;
            double spanX = maxX - minX + 2 * margin, spanZ = maxZ - minZ + 2 * margin;
            double s = Math.Min(PlanW / spanX, PlanH / spanZ);
            double ox = (PlanW - spanX * s) / 2, oy = (PlanH - spanZ * s) / 2;
            Func<double, double> px = x => ox + (x - minX + margin) * s;
            Func<double, double> py = z => oy + (maxZ + margin - z) * s;
            int w = PlanW, h = PlanH;
            var img = new byte[w * h * 3];
            for (int i = 0; i < img.Length; i += 3) { img[i] = Bg[0]; img[i + 1] = Bg[1]; img[i + 2] = Bg[2]; }
            double wallTh = Math.Max(3, 0.35 * s);
            Func<Part, double[]> poly = f =>
            {
                var pts = new double[f.Poly.Length];
                for (int j = 0; j < pts.Length; j += 2) { pts[j] = px(f.Poly[j]); pts[j + 1] = py(f.Poly[j + 1]); }
                return pts;
            };
            Action<Part, double, byte[]> mark = (host, th, col) =>
            {
                foreach (double[] g in InsertMark(host)) Seg(img, w, h, px(g[0]), py(g[1]), px(g[2]), py(g[3]), th, col);
            };

            // ground floor: cells, walls, doors and windows
            foreach (int c in m.Cells)
            {
                Part f = parts[c];
                if (LevelOf(levels, f.Y) != 0) continue;
                var pts = poly(f);
                FillPoly(img, w, h, pts, IsFrame(f.Short) ? Bg : Fill[G(f)]);
                for (int j = 0; j < pts.Length; j += 2)
                    Seg(img, w, h, pts[j], pts[j + 1], pts[(j + 2) % pts.Length], pts[(j + 3) % pts.Length], 1, CellLine);
            }
            foreach (int wi in m.WallEdge.Keys)
            {
                Part p = parts[wi];
                if (LevelOf(levels, p.Y) != 0) continue;
                double th = p.Short == "wall.half" || p.Short == "wall.low" ? wallTh * 0.5 : wallTh;
                Seg(img, w, h, px(p.Ax), py(p.Az), px(p.Bx), py(p.Bz), th, Line[G(p)]);
            }
            foreach (int hostIdx in m.Ins.Keys)
                if (LevelOf(levels, parts[hostIdx].Y) == 0) mark(parts[hostIdx], wallTh * 1.5, InsertCol);

            // raid path on any floor: the hit pieces in red, a thick red line from step to step and on to the TC
            var path = new List<double[]>();
            foreach (int part in steps)
            {
                int hostIdx = HostOf(m, part);
                Part host = parts[hostIdx];
                bool insert = hostIdx != part;
                if (host.Poly != null && host.Poly.Length >= 6)
                {
                    if (insert) mark(host, wallTh * 1.6, Hi);
                    else
                    {
                        var pts = poly(host);
                        for (int j = 0; j < pts.Length; j += 2)
                            Seg(img, w, h, pts[j], pts[j + 1], pts[(j + 2) % pts.Length], pts[(j + 3) % pts.Length], wallTh, Hi);
                    }
                    path.Add(new[] { px(Centroid(host, 0)), py(Centroid(host, 1)) });
                }
                else
                {
                    if (insert) mark(host, wallTh * 1.6, Hi);
                    else Seg(img, w, h, px(host.Ax), py(host.Az), px(host.Bx), py(host.Bz), wallTh * 1.6, Hi);
                    path.Add(new[] { px((host.Ax + host.Bx) / 2), py((host.Az + host.Bz) / 2) });
                }
            }
            int numbered = path.Count;
            if (path.Count > 0 && m.Tcs.Count > 0) path.Add(new[] { px(parts[m.Tcs[0]].X), py(parts[m.Tcs[0]].Z) });
            double pathTh = Math.Max(6, 0.3 * s);
            for (int i = 1; i < path.Count; i++) Seg(img, w, h, path[i - 1][0], path[i - 1][1], path[i][0], path[i][1], pathTh, Hi);

            // TC: big green dot with a white ring
            foreach (int t in m.Tcs)
            {
                double r = Math.Max(12, 0.5 * s), x = px(parts[t].X), y = py(parts[t].Z);
                Seg(img, w, h, x, y, x, y, 2 * r + 8, Ink);
                Seg(img, w, h, x, y, x, y, 2 * r, Tc);
            }

            // step numbers in raid order: white on red with a white ring. Steps stacked on one spot
            // (a roof over several floors) are moved apart so every number stays readable.
            int k = Math.Max(5, Math.Min(7, (int)Math.Round(s / 8)));
            var used = new List<double[]>();
            for (int i = 0; i < numbered; i++)
            {
                double x = path[i][0], y = path[i][1];
                for (int tries = 0; tries < 20; tries++)
                {
                    bool clash = false;
                    foreach (double[] u in used) if (Math.Abs(u[0] - x) < 6 * k && Math.Abs(u[1] - y) < 8 * k) clash = true;
                    if (!clash) break;
                    y += 8 * k;
                }
                used.Add(new[] { x, y });
                Number(img, w, h, i + 1, (int)x, (int)y, k, Hi);
            }
            return Png(img, w, h);
        }

        // where a door/window/hatch is drawn (x,z segments): middle half of its wall, or a cross on its floor frame
        static List<double[]> InsertMark(Part host)
        {
            var list = new List<double[]>();
            if (host.Poly != null && host.Poly.Length >= 6)
            {
                double cx = Centroid(host, 0), cz = Centroid(host, 1), r = 0.6;
                list.Add(new[] { cx - r, cz, cx + r, cz });
                list.Add(new[] { cx, cz - r, cx, cz + r });
            }
            else
                list.Add(new[] { host.Ax + (host.Bx - host.Ax) * 0.25, host.Az + (host.Bz - host.Az) * 0.25, host.Ax + (host.Bx - host.Ax) * 0.75, host.Az + (host.Bz - host.Az) * 0.75 });
            return list;
        }

        // 3x5 bitmap digits, one row per string, '#' = ink
        static readonly string[] Digits =
        {
            "####.##.##.####", "..#..#..#..#..#", "###..#####..###", "###..####..####", "#.##.####..#..#",
            "####..###..####", "####..####.####", "###..#..#..#..#", "####.#####.####", "####.####..####"
        };

        // a number centred on x,y: box in the given colour with a white ring, white digits, k pixels per font pixel
        static void Number(byte[] img, int w, int h, int value, int x, int y, int k, byte[] box)
        {
            string text = value.ToString();
            int tw = text.Length * 4 * k - k, th = 5 * k, x0 = x - tw / 2, y0 = y - th / 2, ring = Math.Max(2, k / 2);
            for (int yy = y0 - k - ring; yy < y0 + th + k + ring; yy++)
                for (int xx = x0 - k - ring; xx < x0 + tw + k + ring; xx++)
                    if (xx >= 0 && yy >= 0 && xx < w && yy < h)
                        Set(img, w, xx, yy, yy < y0 - k || yy >= y0 + th + k || xx < x0 - k || xx >= x0 + tw + k ? Ink : box);
            for (int c = 0; c < text.Length; c++)
            {
                string d = Digits[text[c] - '0'];
                for (int i = 0; i < 15; i++)
                {
                    if (d[i] != '#') continue;
                    int bx = x0 + c * 4 * k + (i % 3) * k, by = y0 + (i / 3) * k;
                    for (int yy = by; yy < by + k; yy++)
                        for (int xx = bx; xx < bx + k; xx++)
                            if (xx >= 0 && yy >= 0 && xx < w && yy < h) Set(img, w, xx, yy, Ink);
                }
            }
        }

        static void Set(byte[] img, int w, int x, int y, byte[] c) { int i = (y * w + x) * 3; img[i] = c[0]; img[i + 1] = c[1]; img[i + 2] = c[2]; }

        static void FillPoly(byte[] img, int w, int h, double[] pts, byte[] col)
        {
            double x0 = double.MaxValue, x1 = double.MinValue, y0 = double.MaxValue, y1 = double.MinValue;
            for (int j = 0; j < pts.Length; j += 2) { x0 = Math.Min(x0, pts[j]); x1 = Math.Max(x1, pts[j]); y0 = Math.Min(y0, pts[j + 1]); y1 = Math.Max(y1, pts[j + 1]); }
            for (int y = Math.Max(0, (int)y0); y <= Math.Min(h - 1, (int)y1); y++)
                for (int x = Math.Max(0, (int)x0); x <= Math.Min(w - 1, (int)x1); x++)
                    if (Inside(pts, x + 0.5, y + 0.5)) Set(img, w, x, y, col);
        }

        // thick segment (a zero-length one is a dot)
        static void Seg(byte[] img, int w, int h, double ax, double ay, double bx, double by, double th, byte[] col)
        {
            double r = th / 2, dx = bx - ax, dy = by - ay, len2 = dx * dx + dy * dy;
            for (int y = Math.Max(0, (int)(Math.Min(ay, by) - r)); y <= Math.Min(h - 1, (int)(Math.Max(ay, by) + r)); y++)
                for (int x = Math.Max(0, (int)(Math.Min(ax, bx) - r)); x <= Math.Min(w - 1, (int)(Math.Max(ax, bx) + r)); x++)
                {
                    double t = len2 > 0 ? Math.Max(0, Math.Min(1, ((x + 0.5 - ax) * dx + (y + 0.5 - ay) * dy) / len2)) : 0;
                    double ex = x + 0.5 - (ax + t * dx), ey = y + 0.5 - (ay + t * dy);
                    if (ex * ex + ey * ey <= r * r) Set(img, w, x, y, col);
                }
        }

        // minimal PNG: 8-bit RGB, filter 0 rows, zlib stream = header + raw deflate + adler32
        static byte[] Png(byte[] rgb, int w, int h)
        {
            var raw = new byte[(w * 3 + 1) * h];
            for (int y = 0; y < h; y++) Buffer.BlockCopy(rgb, y * w * 3, raw, y * (w * 3 + 1) + 1, w * 3);
            uint a = 1, b = 0;
            foreach (byte x in raw) { a = (a + x) % 65521; b = (b + a) % 65521; }
            var z = new System.IO.MemoryStream();
            z.WriteByte(0x78); z.WriteByte(0x01);
            using (var d = new System.IO.Compression.DeflateStream(z, System.IO.Compression.CompressionMode.Compress, true)) d.Write(raw, 0, raw.Length);
            uint adler = (b << 16) | a;
            z.WriteByte((byte)(adler >> 24)); z.WriteByte((byte)(adler >> 16)); z.WriteByte((byte)(adler >> 8)); z.WriteByte((byte)adler);

            var png = new System.IO.MemoryStream();
            png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
            var ihdr = new byte[13];
            BE(ihdr, 0, (uint)w); BE(ihdr, 4, (uint)h);
            ihdr[8] = 8; ihdr[9] = 2; // 8 bit, RGB
            Chunk(png, "IHDR", ihdr);
            Chunk(png, "IDAT", z.ToArray());
            Chunk(png, "IEND", new byte[0]);
            return png.ToArray();
        }

        static void BE(byte[] buf, int at, uint v) { buf[at] = (byte)(v >> 24); buf[at + 1] = (byte)(v >> 16); buf[at + 2] = (byte)(v >> 8); buf[at + 3] = (byte)v; }

        static uint[] crcTable;
        static void Chunk(System.IO.Stream s, string type, byte[] data)
        {
            if (crcTable == null)
            {
                crcTable = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                    crcTable[n] = c;
                }
            }
            var head = new byte[8];
            BE(head, 0, (uint)data.Length);
            for (int i = 0; i < 4; i++) head[4 + i] = (byte)type[i];
            uint crc = 0xFFFFFFFF;
            for (int i = 4; i < 8; i++) crc = crcTable[(crc ^ head[i]) & 0xFF] ^ (crc >> 8);
            foreach (byte x in data) crc = crcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
            var tail = new byte[4];
            BE(tail, 0, crc ^ 0xFFFFFFFF);
            s.Write(head, 0, 8); s.Write(data, 0, data.Length); s.Write(tail, 0, 4);
        }
    }
    // Parts built and removed again inside one phase: helpers (build-out for a far external, gap tricks, ...).
    // A helper stays in the timeline when a part built while it stood is within reach of it (socket, standing on
    // it, or built from it) and that part stays itself: a kept part, or another needed helper (chains count
    // through each other). Everything else is dropped. When in doubt a helper is kept: reach is generous.
    public static class Timeline
    {
        // ids/types: the phase's events in order (type 0 built, 1 graded, 2 removed); pos: base-frame position per id;
        // temp: ids built and gone again within the phase. Returns the temp ids to keep.
        public static HashSet<int> NeededHelpers(IList<int> ids, IList<int> types, Dictionary<int, double[]> pos, HashSet<int> temp, double reach)
        {
            var first = new Dictionary<int, int>();
            var gone = new Dictionary<int, int>();
            for (int i = 0; i < ids.Count; i++)
            {
                if (!temp.Contains(ids[i])) continue;
                if (types[i] == 0 && !first.ContainsKey(ids[i])) first[ids[i]] = i;
                if (types[i] == 2) gone[ids[i]] = i;
            }
            var needed = new HashSet<int>();
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (int h in temp)
                {
                    int from, to;
                    if (needed.Contains(h) || !first.TryGetValue(h, out from) || !gone.TryGetValue(h, out to) || !pos.ContainsKey(h)) continue;
                    for (int i = from + 1; i < to; i++)
                    {
                        int x = ids[i];
                        if (types[i] != 0 || x == h || !pos.ContainsKey(x)) continue;
                        if (temp.Contains(x) && !needed.Contains(x)) continue;
                        double[] a = pos[h], b = pos[x];
                        double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
                        if (dx * dx + dy * dy + dz * dz > reach * reach) continue;
                        needed.Add(h);
                        changed = true;
                        break;
                    }
                }
            }
            return needed;
        }
    }
    // </baseraid>
