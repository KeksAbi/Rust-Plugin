// Checks the raid path logic (BaseRaid) on small synthetic bases without a game server.
// Run: powershell -File tools/test-baseraid.ps1 [png path]
using System;
using System.Collections.Generic;
using R = Host.BaseRaid;

public static class BaseRaidTest
{
    static int failures;

    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + what);
        if (!ok) failures++;
    }

    // 3x3 m square floor-like centred on cx,cz with its top at y
    static R.Part Sq(string kind, int grade, double cx, double cz, double y)
    {
        return new R.Part { Short = kind, Grade = grade, X = cx, Y = y, Z = cz, Poly = new[] { cx - 1.5, cz - 1.5, cx + 1.5, cz - 1.5, cx + 1.5, cz + 1.5, cx - 1.5, cz + 1.5 } };
    }

    static R.Part Wall(string kind, int grade, double ax, double az, double bx, double bz, double y, double sx = 0, double sz = 0)
    {
        return new R.Part { Short = kind, Grade = grade, X = (ax + bx) / 2, Y = y, Z = (az + bz) / 2, Ax = ax, Az = az, Bx = bx, Bz = bz, SoftX = sx, SoftZ = sz };
    }

    static R.Part Thing(string kind, double x, double y, double z) { return new R.Part { Short = kind, X = x, Y = y, Z = z }; }

    // the four walls of the square at cx,cz: north, east, south, west; soft side outward when softOut
    static void Walls(List<R.Part> b, double cx, double cz, double y, int grade, string[] kinds, bool softOut = false)
    {
        double s = softOut ? 1 : -1;
        b.Add(Wall(kinds[0], grade, cx - 1.5, cz + 1.5, cx + 1.5, cz + 1.5, y, 0, s));
        b.Add(Wall(kinds[1], grade, cx + 1.5, cz - 1.5, cx + 1.5, cz + 1.5, y, s, 0));
        b.Add(Wall(kinds[2], grade, cx - 1.5, cz - 1.5, cx + 1.5, cz - 1.5, y, 0, -s));
        b.Add(Wall(kinds[3], grade, cx - 1.5, cz - 1.5, cx - 1.5, cz + 1.5, y, -s, 0));
    }

    static readonly string[] Plain = { "wall", "wall", "wall", "wall" };
    static readonly string[] DoorSouth = { "wall", "wall", "wall.doorway", "wall" };

    static int Use(R.Result r, string key) { int n; r.Total.TryGetValue(key, out n); return n; }

    // 1x1 stone room, sheet door on the south side, stone ceiling, TC inside
    static List<R.Part> OneByOne()
    {
        var b = new List<R.Part> { Sq("foundation", 2, 0, 0, 0), Sq("floor", 2, 0, 0, 3) };
        Walls(b, 0, 0, 0, 2, DoorSouth);
        b.Add(Thing("door.hinged.metal", 0, 0, -1.5));
        b.Add(Thing("cupboard.tool.deployed", 0, 0, 0));
        return b;
    }

    public static int Main(string[] args)
    {
        // 1) one room: rockets go through the door
        var b = OneByOne();
        var r = R.Solve(b, R.Tool.Rocket);
        Check(r.Ok && Use(r, "rocket") == 2 && r.Steps.Count == 1 && b[r.Steps[0].Part].Short == "door.hinged.metal", "1x1 stone: 2 rockets through the sheet door");
        Check(r.Sulfur == 2800, "1x1 stone: rocket sulfur 2800");
        var cheap = R.Solve(b, R.Tool.Cheapest);
        Check(cheap.Ok && cheap.Sulfur == 63 * 25 && Use(cheap, "explo") == 63, "1x1 stone cheapest: 63 explo ammo (1575 sulfur)");
        Console.WriteLine("     label: " + cheap.Steps[0].Label);
        var c4 = R.Solve(b, R.Tool.C4);
        Check(c4.Ok && Use(c4, "c4") == 1, "1x1 stone C4: 1 C4 on the door");

        // the door removed: empty doorway is free
        b.RemoveAll(p => p.Short == "door.hinged.metal");
        r = R.Solve(b, R.Tool.Rocket);
        Check(r.Ok && r.Sulfur == 0 && r.Steps.Count == 0, "empty doorway: free walk in");

        // 2) 2x1: door into room A, stone inner wall, TC in room B, metal outside walls and ceilings
        b = new List<R.Part> { Sq("foundation", 3, -1.5, 0, 0), Sq("foundation", 3, 1.5, 0, 0), Sq("floor", 3, -1.5, 0, 3), Sq("floor", 3, 1.5, 0, 3) };
        Walls(b, -1.5, 0, 0, 3, new[] { "wall", "wall", "wall.doorway", "wall" });
        b.RemoveAt(b.Count - 3); // drop room A's east wall, the inner wall goes there
        Walls(b, 1.5, 0, 0, 3, Plain);
        b.RemoveAt(b.Count - 1); // drop room B's west wall (same edge)
        b.Add(Wall("wall", 2, 0, -1.5, 0, 1.5, 0));
        b.Add(Thing("door.hinged.metal", -1.5, 0, -1.5));
        b.Add(Thing("cupboard.tool.deployed", 1.5, 0, 0));
        r = R.Solve(b, R.Tool.Rocket);
        Check(r.Ok && Use(r, "rocket") == 6 && r.Steps.Count == 2 && b[r.Steps[0].Part].Short == "door.hinged.metal" && b[r.Steps[1].Part].Grade == 2,
            "2x1: door (2) then stone inner wall (4) = 6 rockets, in path order");
        var plan = r.Steps.ConvertAll(s => s.Part);

        // 3) wood room: melee only from the soft side
        b = new List<R.Part> { Sq("foundation", 3, 0, 0, 0), Sq("floor", 3, 0, 0, 3) };
        Walls(b, 0, 0, 0, 1, Plain, softOut: true);
        b.Add(Thing("cupboard.tool.deployed", 0, 0, 0));
        r = R.Solve(b, R.Tool.Cheapest);
        Check(r.Ok && r.Sulfur == 0 && Use(r, "melee") == 1, "wood soft side out: cheapest melees one wall");
        r = R.Solve(b, R.Tool.Rocket);
        Check(r.Ok && Use(r, "rocket") == 2 && Use(r, "melee") == 0, "wood soft side out: rocket mode never melees");
        b = new List<R.Part> { Sq("foundation", 3, 0, 0, 0), Sq("floor", 3, 0, 0, 3) };
        Walls(b, 0, 0, 0, 1, Plain, softOut: false);
        b.Add(Thing("cupboard.tool.deployed", 0, 0, 0));
        r = R.Solve(b, R.Tool.Cheapest);
        Check(r.Ok && r.Sulfur > 0 && Use(r, "melee") == 0, "wood soft side in: no melee from outside (" + r.Sulfur + " sulfur)");

        // 4) no ceiling: in over the top for free
        b = new List<R.Part> { Sq("foundation", 2, 0, 0, 0) };
        Walls(b, 0, 0, 0, 2, Plain);
        b.Add(Thing("cupboard.tool.deployed", 0, 0, 0));
        r = R.Solve(b, R.Tool.Rocket);
        Check(r.Ok && r.Sulfur == 0 && r.Steps.Count == 0, "open roof: free from above");

        // 5) honeycomb: 3x3 grid, stone outer walls, metal core walls, metal ring ceilings, armored core ceiling
        b = new List<R.Part>();
        for (int i = -1; i <= 1; i++)
            for (int j = -1; j <= 1; j++)
            {
                bool core = i == 0 && j == 0;
                b.Add(Sq("foundation", 3, 3 * i, 3 * j, 0));
                b.Add(Sq("floor", core ? 4 : 3, 3 * i, 3 * j, 3));
            }
        Walls(b, 0, 0, 0, 3, Plain);
        for (int k = -1; k <= 1; k++)
        {
            b.Add(Wall("wall", 2, 3 * k - 1.5, 4.5, 3 * k + 1.5, 4.5, 0));
            b.Add(Wall("wall", 2, 3 * k - 1.5, -4.5, 3 * k + 1.5, -4.5, 0));
            b.Add(Wall("wall", 2, 4.5, 3 * k - 1.5, 4.5, 3 * k + 1.5, 0));
            b.Add(Wall("wall", 2, -4.5, 3 * k - 1.5, -4.5, 3 * k + 1.5, 0));
        }
        b.Add(Thing("cupboard.tool.deployed", 0.5, 0, 0.5));
        r = R.Solve(b, R.Tool.Rocket);
        Check(r.Ok && Use(r, "rocket") == 12 && r.Steps.Count == 2, "honeycomb: stone (4) + metal core (8) = 12 rockets");
        var honey = b;
        var honeyPath = r.Steps.ConvertAll(s => s.Part);

        // 6) triangle next to a square: shared edge found, TC in the triangle
        b = new List<R.Part> { Sq("foundation", 2, 0, 0, 0), Sq("floor", 2, 0, 0, 3) };
        Walls(b, 0, 0, 0, 2, new[] { "wall", "wall.doorway", "wall", "wall" });
        double tx = 1.5 + 3 * Math.Sqrt(3) / 2;
        b.Add(new R.Part { Short = "foundation.triangle", Grade = 2, X = 2.5, Z = 0, Y = 0, Poly = new[] { 1.5, -1.5, tx, 0, 1.5, 1.5 } });
        b.Add(new R.Part { Short = "floor.triangle", Grade = 2, X = 2.5, Z = 0, Y = 3, Poly = new[] { 1.5, -1.5, tx, 0, 1.5, 1.5 } });
        b.Add(Wall("wall", 2, 1.5, -1.5, tx, 0, 0));
        b.Add(Wall("wall", 2, tx, 0, 1.5, 1.5, 0));
        b.Add(Thing("door.hinged.wood", 1.5, 0, 0));
        b.Add(Thing("cupboard.tool.deployed", 2.2, 0, 0));
        var door = b.Count - 2;
        r = R.Solve(b, R.Tool.Rocket);
        // outside -> square: stone wall 4; then wood door 1 = 5; or triangle ceiling 4 directly
        Check(r.Ok && Use(r, "rocket") == 4, "triangle: down through its stone ceiling, 4 rockets");
        b[1].Grade = 3; b[7].Grade = 4; b[8].Grade = 4; b[9].Grade = 4; // metal square ceiling, armored triangle ceiling and walls
        r = R.Solve(b, R.Tool.Rocket);
        Check(r.Ok && Use(r, "rocket") == 5 && r.Steps[r.Steps.Count - 1].Part == door, "triangle: stone wall into square, then wood door (5 rockets)");

        // 7) no TC
        b = OneByOne();
        b.RemoveAll(p => p.Short.StartsWith("cupboard"));
        r = R.Solve(b, R.Tool.Cheapest);
        Check(!r.Ok && r.Error == "Kein TC", "no TC: error");

        // 8) mix: one stone wall alone, cheapest picks the cheapest integer mix
        var wallOnly = new List<R.Part> { Sq("foundation", 3, 0, 0, 0), Sq("floor", 4, 0, 0, 3) };
        Walls(wallOnly, 0, 0, 0, 2, Plain);
        wallOnly.Add(Thing("cupboard.tool.deployed", 0, 0, 0));
        r = R.Solve(wallOnly, R.Tool.Cheapest);
        Check(r.Ok && r.Sulfur == 4400 && Use(r, "c4") == 2, "stone wall cheapest: 2 C4 (4400) beats every mix");

        // PNG: two-level honeycomb plus the 2x1 path
        honey.Add(Sq("floor.frame", 3, 6, 0, 0));
        honey.Add(Thing("floor.ladder.hatch", 6, 0, 0));
        honey.Add(Wall("wall.doorway", 3, 4.5, -1.5, 4.5, 1.5, 3));
        honey.Add(Thing("door.hinged.toptier", 4.5, 3, 0));
        honey.Add(Wall("wall.window", 2, -4.5, -1.5, -4.5, 1.5, 3));
        honey.Add(Thing("wall.window.bars.metal", -4.5, 4, 0));
        byte[] png = R.PlanPng(honey, honeyPath, 0);
        Check(png.Length > 100 && png[1] == 'P' && png[2] == 'N' && png[3] == 'G', "PNG signature (" + png.Length + " bytes)");
        Check(png[18] * 256 + png[19] == R.PlanW && png[22] * 256 + png[23] == R.PlanH, "PNG has the fixed canvas size");
        if (args.Length > 0) System.IO.File.WriteAllBytes(args[0], png);
        Check(R.PlanPng(OneByOne(), plan, 9).Length > 100, "PNG with a page past the end stays sane");

        // tall tower: 3x3 stone, 5 floors + roof, a half-step floor, triangles on the north side, TC on floor 2
        var tower = new List<R.Part>();
        for (int f = 0; f < 6; f++)
            for (int x = -1; x <= 1; x++)
                for (int z = -1; z <= 1; z++)
                {
                    double y = f * 3;
                    tower.Add(Sq(f == 0 ? "foundation" : f == 5 ? "roof" : "floor", 2, x * 3, z * 3, y));
                    if (f < 5 && (x != 0 || z != 0)) Walls(tower, x * 3, z * 3, y, 2, Plain);
                }
        for (int x = -1; x <= 1; x++)
            tower.Add(new R.Part { Short = "foundation.triangle", Grade = 2, X = x * 3, Y = 0, Z = 4.5, Poly = new[] { x * 3 - 1.5, 4.5, x * 3 + 1.5, 4.5, x * 3.0, 4.5 + 2.598 } });
        tower.Add(Sq("floor", 1, 6, 0, 1.5));
        Walls(tower, 0, 0, 3, 3, DoorSouth);
        tower.Add(Thing("door.hinged.metal", 0, 3, -1.5));
        tower.Add(Thing("cupboard.tool.deployed", 0, 3, 0));
        r = R.Solve(tower, R.Tool.Rocket);
        var towerPath = r.Ok ? r.Steps.ConvertAll(s => s.Part) : new List<int>();
        int floors, pathPage;
        R.PlanPages(tower, towerPath, out floors, out pathPage);
        int pages = (floors + R.PlanPerPage - 1) / R.PlanPerPage;
        Check(floors == 6, "tower: 6 floors, the half-step floor joins the ground floor (" + floors + ")");
        Check(r.Ok && pathPage == 0, "tower: raid path starts on page 1 (" + r.Ok + ", " + pathPage + ")");
        for (int pg = 0; pg < pages && args.Length > 0; pg++)
            System.IO.File.WriteAllBytes(args[0].Replace(".png", "_tower" + pg + ".png"), R.PlanPng(tower, towerPath, pg));

        Console.WriteLine(failures == 0 ? "ALL PASS" : failures + " FAILED");
        return failures == 0 ? 0 : 1;
    }
}
