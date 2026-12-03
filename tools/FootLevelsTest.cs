// Checks the footprint level logic (BaseManager.FootLevels) without a game server.
// Run: powershell -File tools/test-footlevels.ps1
using System;

public static class FootLevelsTest
{
    static int failures;

    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + what);
        if (!ok) failures++;
    }

    // four corners and the centre at one height
    static float[] Flat(float h) { return new[] { h, h, h, h, h }; }

    const float Top = 0.75f; // matches BaseManager.StandOut on flat ground

    static bool Near(float a, float b) { return Math.Abs(a - b) < 0.001f; }

    public static int Main()
    {
        int[] levels;
        float h;
        Host.FootLevels.Status s;
        const float C = Host.FootLevels.Clearance;

        levels = new int[2];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(0f) }, new[] { Top, Top }, 2, 0.2f, levels, out h);
        Check(s == Host.FootLevels.Status.Flat && Near(Top + h, C), "flat ground: tops sit right on the ground");

        // a 1.5 m slope: both on one height, as low as the higher ground allows
        levels = new int[2];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(1.5f) }, new[] { Top, Top }, 2, 0.2f, levels, out h);
        Check(s == Host.FootLevels.Status.Flat && levels[0] == 0 && levels[1] == 0 && Near(Top + h, 1.5f + C), "small slope: one height, lowest that fits");

        // 3 m slope: the 0 m foundation would float at 3 m, so the common height is 1.5 m and only the 3 m one steps up
        levels = new int[3];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(1.5f), Flat(3f) }, new[] { Top, Top, Top }, 2, 0.2f, levels, out h);
        Check(s == Host.FootLevels.Status.OneStep && levels[0] == 0 && levels[1] == 0 && levels[2] == 1 && Near(Top + h, 1.5f + C),
            "big slope: only the misfit steps up");

        levels = new int[1];
        s = Host.FootLevels.Pick(new[] { Flat(-3f) }, new[] { Top }, 2, 0.2f, levels, out h);
        Check(s == Host.FootLevels.Status.Flat && Near(Top + h, -3f + C), "foundation above a hollow goes down to the ground");

        levels = new int[3];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(1.5f), Flat(3f) }, new[] { Top, Top, Top }, 3, 0.2f, levels, out h);
        Check(s == Host.FootLevels.Status.Flat && levels[2] == 0 && !Host.FootLevels.Fits(Flat(3f), Top + h, 0.2f),
            "mode 3 on a big slope: one height, misfit stays");

        // tolerance lets the top go lower: 1 of 5 points (20%) may stick out above it
        var bump = new[] { 0f, 0f, 0f, 0f, 0.6f };
        levels = new int[1];
        Host.FootLevels.Pick(new[] { bump }, new[] { Top }, 2, 0.2f, levels, out h);
        Check(Near(Top + h, C), "20% tolerance ignores one high point");
        Host.FootLevels.Pick(new[] { bump }, new[] { Top }, 2, 0f, levels, out h);
        Check(Near(Top + h, 0.6f + C), "0% tolerance sits above the highest point");

        levels = new int[1];
        var cliff = new[] { 0f, 0f, 6f, 6f, 3f };
        Host.FootLevels.Pick(new[] { cliff }, new[] { Top }, 2, 0.2f, levels, out h);
        Check(!Host.FootLevels.Fits(cliff, Top + h + levels[0] * Host.FootLevels.Step, 0.2f), "cliff under one foundation does not fit (red)");

        var half = new[] { 1f, 1f, 0f, 0f };
        Check(Host.FootLevels.Buried(half, Top) == 0.5f, "half the surface under ground = 50% buried");
        Check(Host.FootLevels.Fits(half, Top, 0.5f) && !Host.FootLevels.Fits(half, Top, 0.2f), "tolerance decides a half-buried foundation");

        int bad, badLow; float cost, costLow;
        Host.FootLevels.CommonHeight(new[] { Flat(0f), Flat(0.1f) }, new[] { Top, Top }, 0.2f, out bad, out cost);
        Host.FootLevels.CommonHeight(new[] { Flat(0f), Flat(1f) }, new[] { Top, Top }, 0.2f, out badLow, out costLow);
        Check(bad == 0 && badLow == 0 && cost < costLow, "common height: flatter spot shows less wall");

        // 6 m apart: no height fits both, but one is still picked (snap always finds something on land)
        Host.FootLevels.CommonHeight(new[] { Flat(0f), Flat(6f) }, new[] { Top, Top }, 0.2f, out bad, out cost);
        Check(bad > 0 && bad < int.MaxValue, "common height: always picks one");

        // snap limit: one foundation 60% under a 3 m rock; 50% limit lifts everything over it, 70% keeps it low
        var rock = new[] { 0f, 0f, 3f, 3f, 3f };
        var four = new[] { Flat(0f), Flat(0f), Flat(0f), rock };
        var fourTops = new[] { Top, Top, Top, Top };
        h = Host.FootLevels.SnapHeight(four, fourTops, 0.2f, 0.5f, out bad, out cost);
        Check(Near(Top + h, 3f + C) && bad > 0, "snap limit 50% lifts over a 60% buried foundation");
        h = Host.FootLevels.SnapHeight(four, fourTops, 0.2f, 0.7f, out bad, out cost);
        Check(Near(Top + h, C) && bad == 1, "snap limit 70% keeps the low height");

        // rigid base: carriers stay out of the ground, low ground gets stacked foundations, carriers-free may sink
        var slope = new[] { Flat(0f), Flat(-6f) };
        var two = new[] { Top, Top };
        h = Host.FootLevels.BaseHeight(slope, two, 0.2f, new[] { false, false });
        Check(Near(Top + h, C), "base height: highest carrier just above its ground");
        Check(Host.FootLevels.Supports(slope[1], Top + h) == 2, "6 m low ground: 2 stacked foundations, never floating");
        Check(Host.FootLevels.Supports(slope[0], Top + h) == 0, "foundation on its ground: no stack");
        h = Host.FootLevels.BaseHeight(slope, two, 0.2f, new[] { true, false });
        Check(Near(Top + h, -6f + C), "carrier-free foundation may sink: base sits on the low carrier");

        Console.WriteLine(failures == 0 ? "all passed" : failures + " failed");
        return failures == 0 ? 0 : 1;
    }
}
