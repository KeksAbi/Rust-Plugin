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
        static readonly string[] One = { "Rakete", "C4", "Satchel", "Explo-Muni" };
        static readonly string[] Many = { "Raketen", "C4", "Satchels", "Explo-Muni" };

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
            { "door.hinged.wood", P("Holztür", WoodDoor) },
            { "door.hinged.metal", P("Blechtür", SheetDoor) },
            { "door.hinged.toptier", P("Panzertür", ArmorDoor) },
            { "door.double.hinged.wood", P("Holz-Doppeltür", WoodDoor) },
            { "door.double.hinged.metal", P("Blech-Doppeltür", SheetDoor) },
            { "door.double.hinged.toptier", P("Panzer-Doppeltür", ArmorDoor) },
            { "wall.frame.garagedoor", P("Garagentor", Garage) },
            { "floor.ladder.hatch", P("Leiterluke", SheetDoor) },
            { "floor.triangle.ladder.hatch", P("Leiterluke", SheetDoor) },
            { "floor.grill", P("Bodengitter", SheetDoor) },
            { "floor.triangle.grill", P("Bodengitter", SheetDoor) },
            { "wall.window.bars.wood", P("Holzgitter", WoodDoor) },
            { "wall.window.bars.metal", P("Metallgitter", SheetDoor) },
            { "wall.window.bars.toptier", P("Verstärktes Fenster", SheetDoor) },
            { "wall.window.glass.reinforced", P("Glasfenster", SheetDoor) },
            { "shutter.wood.a", P("Fensterladen", WoodDoor) },
            { "shutter.metal.embrasure.a", P("Schießscharte", SheetDoor) },
            { "shutter.metal.embrasure.b", P("Schießscharte", SheetDoor) },
            { "wall.frame.shopfront", P("Ladenfront", WoodDoor) },
            { "wall.frame.shopfront.metal", P("Metall-Ladenfront", Garage) },
            { "wall.frame.cell", P("Zellenwand", SheetDoor) },
            { "wall.frame.cell.gate", P("Zellentür", SheetDoor) },
            { "wall.frame.fence", P("Maschendrahtzaun", SheetDoor) },
            { "wall.frame.fence.gate", P("Maschendrahttor", SheetDoor) },
            { "wall.frame.netting", P("Netz", GradeHits[0]) },
        };
        static KeyValuePair<string, int[]> P(string n, int[] h) { return new KeyValuePair<string, int[]>(n, h); }

        static readonly HashSet<string> FloorKinds = new HashSet<string> { "foundation", "foundation.triangle", "floor", "floor.triangle", "floor.frame", "floor.triangle.frame", "roof", "roof.triangle" };
        static readonly HashSet<string> WallKinds = new HashSet<string> { "wall", "wall.half", "wall.low", "wall.doorway", "wall.window", "wall.frame" };
        static readonly string[] GradeName = { "Zweig", "Holz", "Stein", "Metall", "Panzer" };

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
                case "wall": case "wall.half": case "wall.low": k = "wand"; break;
                case "wall.doorway": k = "türrahmen"; break;
                case "wall.window": k = "fensterwand"; break;
                case "wall.frame": k = "wandrahmen"; break;
                case "foundation": case "foundation.triangle": k = "fundament"; break;
                case "floor": case "floor.triangle": k = "boden"; break;
                case "floor.frame": case "floor.triangle.frame": k = "bodenrahmen"; break;
                case "roof": case "roof.triangle": k = "dach"; break;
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
                s.Label = Name(p) + ": Nahkampf (Softside)";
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
            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p.Short == null || !WallKinds.Contains(p.Short)) continue;
                int e = FindEdge(m, p.Y, p.Ax, p.Az, p.Bx, p.Bz);
                if (e < 0) continue; // wall with no floor next to it: not part of any cell
                m.Edges[e].Walls.Add(i);
                m.WallEdge[i] = e;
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
            if (!anyTc) { res.Error = "Kein TC"; return res; }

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
                // the cell straight above (same shape, one wall height up)
                // ponytail: O(cells^2) scan, fine for a few thousand cells; use the edge grid if bases get bigger
                Part f = parts[m.Cells[c]];
                int above = -1;
                for (int u = 0; u < n; u++)
                {
                    Part g = parts[m.Cells[u]];
                    if (Math.Abs(g.Y - f.Y - Level) < 0.3 && g.Poly.Length == f.Poly.Length && Dist(m.Center[u][0], m.Center[u][1], cx, cz) < 0.3) { above = u; break; }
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
            if (goal < 0) { res.Error = "Kein Weg zum TC"; return res; }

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

        // Canvas of the plan picture. The UI box has about this aspect on a 16:9 screen, so floors keep
        // their true proportions instead of being stretched. At most PlanPerPage floors per picture.
        public const int PlanW = 960, PlanH = 660, PlanPerPage = 2;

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

        // floor of any part: inserts count on their host's floor
        static int PartLevel(IList<Part> parts, Model m, List<double> levels, int part)
        {
            foreach (var kv in m.Ins) if (kv.Value.Contains(part)) return LevelOf(levels, parts[kv.Key].Y);
            return LevelOf(levels, parts[part].Y);
        }

        // floors of the plan and the page (PlanPerPage floors each) with the first raid step, 0 without a path
        public static void PlanPages(IList<Part> parts, IList<int> highlight, out int floors, out int pathPage)
        {
            Model m = Build(parts);
            var levels = Levels(parts, m);
            floors = levels.Count;
            pathPage = 0;
            if (highlight != null && highlight.Count > 0) pathPage = PartLevel(parts, m, levels, highlight[0]) / PlanPerPage;
        }

        // one page of the plan: up to PlanPerPage floors side by side or stacked, all at the same true scale
        public static byte[] PlanPng(IList<Part> parts, IList<int> highlight, int page)
        {
            Model m = Build(parts);
            var hi = new HashSet<int>(highlight ?? new int[0]);
            var spot = new Dictionary<int, double[]>();   // part -> pixel spot for its step number
            var spotLevel = new Dictionary<int, int>();   // part -> floor of that spot

            var levels = Levels(parts, m);
            double minX = double.MaxValue, maxX = double.MinValue, minZ = double.MaxValue, maxZ = double.MinValue;
            foreach (int c in m.Cells)
                for (int j = 0; j < parts[c].Poly.Length; j += 2)
                {
                    minX = Math.Min(minX, parts[c].Poly[j]); maxX = Math.Max(maxX, parts[c].Poly[j]);
                    minZ = Math.Min(minZ, parts[c].Poly[j + 1]); maxZ = Math.Max(maxZ, parts[c].Poly[j + 1]);
                }
            if (m.Cells.Count == 0) { minX = minZ = -1; maxX = maxZ = 1; }

            int pages = (levels.Count + PlanPerPage - 1) / PlanPerPage;
            page = Math.Max(0, Math.Min(pages - 1, page));
            int first = page * PlanPerPage, shown = Math.Min(PlanPerPage, levels.Count - first);

            // grid with the biggest equal scale; laid out for a full page so every page has the same scale
            const double margin = 1.0;
            const int gap = 10, labelH = 48;
            int slots = Math.Min(PlanPerPage, levels.Count);
            double spanX = maxX - minX + 2 * margin, spanZ = maxZ - minZ + 2 * margin;
            int cols = 1;
            double s = 0;
            for (int cc = 1; cc <= slots; cc++)
            {
                int rr = (slots + cc - 1) / cc;
                double cw = (PlanW - (cc - 1) * gap) / (double)cc, ch = (PlanH - (rr - 1) * gap) / (double)rr - labelH;
                double sc = Math.Min(cw / spanX, ch / spanZ);
                if (sc > s) { s = sc; cols = cc; }
            }
            int rows = (slots + cols - 1) / cols;
            double cellW = (PlanW - (cols - 1) * gap) / (double)cols, cellH = (PlanH - (rows - 1) * gap) / (double)rows;
            int w = PlanW, h = PlanH;
            var img = new byte[w * h * 3];
            for (int i = 0; i < img.Length; i += 3) { img[i] = Bg[0]; img[i + 1] = Bg[1]; img[i + 2] = Bg[2]; }

            Func<int, bool> visible = lv => lv >= first && lv < first + shown;
            Func<int, double> ox = lv => ((lv - first) % cols) * (cellW + gap) + (cellW - spanX * s) / 2;
            Func<int, double> oy = lv => ((lv - first) / cols) * (cellH + gap) + labelH + (cellH - labelH - spanZ * s) / 2;
            Func<int, double, double> px = (lv, x) => ox(lv) + (x - minX + margin) * s;
            Func<int, double, double> py = (lv, z) => oy(lv) + (maxZ + margin - z) * s;
            double wallTh = Math.Max(3, 0.35 * s);

            // panel frames, floor number top left in a grey box
            for (int lv = first; lv < first + shown; lv++)
            {
                double x0 = ((lv - first) % cols) * (cellW + gap), y0 = ((lv - first) / cols) * (cellH + gap);
                Box(img, w, h, x0, y0, x0 + cellW - 1, y0 + cellH - 1, Border);
                Number(img, w, h, lv + 1, (int)x0 + 26, (int)y0 + 24, 6, FloorBox);
            }

            foreach (int c in m.Cells)
            {
                Part f = parts[c];
                int lv = LevelOf(levels, f.Y);
                if (!visible(lv)) continue;
                var pts = new double[f.Poly.Length];
                for (int j = 0; j < pts.Length; j += 2) { pts[j] = px(lv, f.Poly[j]); pts[j + 1] = py(lv, f.Poly[j + 1]); }
                FillPoly(img, w, h, pts, hi.Contains(c) ? HiFill : IsFrame(f.Short) ? Bg : Fill[G(f)]);
                spot[c] = new[] { px(lv, Centroid(f, 0)), py(lv, Centroid(f, 1)) };
                spotLevel[c] = lv;
                for (int j = 0; j < pts.Length; j += 2)
                    Seg(img, w, h, pts[j], pts[j + 1], pts[(j + 2) % pts.Length], pts[(j + 3) % pts.Length], 1, CellLine);
            }
            foreach (int wi in m.WallEdge.Keys)
            {
                Part p = parts[wi];
                int lv = LevelOf(levels, p.Y);
                if (!visible(lv)) continue;
                double th = p.Short == "wall.half" || p.Short == "wall.low" ? wallTh * 0.5 : wallTh;
                Seg(img, w, h, px(lv, p.Ax), py(lv, p.Az), px(lv, p.Bx), py(lv, p.Bz), hi.Contains(wi) ? th * 1.6 : th, hi.Contains(wi) ? Hi : Line[G(p)]);
                spot[wi] = new[] { (px(lv, p.Ax) + px(lv, p.Bx)) / 2, (py(lv, p.Az) + py(lv, p.Bz)) / 2 };
                spotLevel[wi] = lv;
            }
            foreach (var kv in m.Ins)
                foreach (int i in kv.Value)
                {
                    Part host = parts[kv.Key];
                    int lv = LevelOf(levels, host.Y);
                    if (!visible(lv)) continue;
                    byte[] col = hi.Contains(i) ? Hi : InsertCol;
                    if (FloorKinds.Contains(host.Short))
                    {
                        double cx = px(lv, Centroid(host, 0)), cz = py(lv, Centroid(host, 1)), r = 0.6 * s;
                        FillPoly(img, w, h, new[] { cx - r, cz - r, cx + r, cz - r, cx + r, cz + r, cx - r, cz + r }, col);
                        spot[i] = new[] { cx, cz };
                    }
                    else
                    {
                        // middle half of the wall line, thicker than the wall so it shows
                        double ax = host.Ax + (host.Bx - host.Ax) * 0.25, az = host.Az + (host.Bz - host.Az) * 0.25;
                        double bx = host.Ax + (host.Bx - host.Ax) * 0.75, bz = host.Az + (host.Bz - host.Az) * 0.75;
                        Seg(img, w, h, px(lv, ax), py(lv, az), px(lv, bx), py(lv, bz), wallTh * 1.5, col);
                        spot[i] = new[] { (px(lv, ax) + px(lv, bx)) / 2, (py(lv, az) + py(lv, bz)) / 2 };
                    }
                    spotLevel[i] = lv;
                }

            // raid path: thick red line between steps on the same floor, last step on to the TC
            var path = new List<double[]>();
            var pathLevel = new List<int>();
            foreach (int part in highlight ?? new int[0])
                if (spot.ContainsKey(part)) { path.Add(spot[part]); pathLevel.Add(spotLevel[part]); }
            foreach (int t in m.Tcs)
            {
                int lv = LevelOf(levels, parts[t].Y);
                if (path.Count > 0 && visible(lv) && hi.Count > 0) { path.Add(new[] { px(lv, parts[t].X), py(lv, parts[t].Z) }); pathLevel.Add(lv); }
                break;
            }
            double pathTh = Math.Max(6, 0.3 * s);
            for (int i = 1; i < path.Count; i++)
                if (pathLevel[i - 1] == pathLevel[i]) Seg(img, w, h, path[i - 1][0], path[i - 1][1], path[i][0], path[i][1], pathTh, Hi);

            // TC: big green dot with a white ring
            foreach (int t in m.Tcs)
            {
                Part p = parts[t];
                int lv = LevelOf(levels, p.Y);
                if (!visible(lv)) continue;
                double r = Math.Max(12, 0.5 * s), x = px(lv, p.X), y = py(lv, p.Z);
                Seg(img, w, h, x, y, x, y, 2 * r + 8, Ink);
                Seg(img, w, h, x, y, x, y, 2 * r, Tc);
            }

            // step numbers in raid order: white on red with a white ring
            int k = Math.Max(5, Math.Min(7, (int)Math.Round(s / 8))), n = 0;
            var numbered = new HashSet<int>();
            foreach (int part in highlight ?? new int[0])
            {
                n++;
                double[] at;
                if (!numbered.Add(part) || !spot.TryGetValue(part, out at)) continue;
                Number(img, w, h, n, (int)at[0], (int)at[1], k, Hi);
            }
            return Png(img, w, h);
        }

        static void Box(byte[] img, int w, int h, double x0, double y0, double x1, double y1, byte[] col)
        {
            Seg(img, w, h, x0, y0, x1, y0, 2, col); Seg(img, w, h, x1, y0, x1, y1, 2, col);
            Seg(img, w, h, x1, y1, x0, y1, 2, col); Seg(img, w, h, x0, y1, x0, y0, 2, col);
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
    // </baseraid>
