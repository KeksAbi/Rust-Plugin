// Checks the footprint level logic (FootprintTester.FootLevels) without a game server.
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

    const float Top = 0.75f; // matches FootprintTester.StandOut on flat ground

    public static int Main()
    {
        int[] levels;
        Host.FootLevels.Status s;

        levels = new int[2];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(0f) }, new[] { Top, Top }, 2, 0.2f, levels);
        Check(s == Host.FootLevels.Status.Flat && levels[0] == 0 && levels[1] == 0, "flat ground is green at level 0");

        // a 1.5 m slope under two foundations: both go on one level instead of one stepping up
        levels = new int[2];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(1.5f) }, new[] { Top, Top }, 2, 0.2f, levels);
        Check(s == Host.FootLevels.Status.Flat && levels[0] == 1 && levels[1] == 1, "small slope: one common level, no step");

        // 3 m slope: common level 1, only the foundation that cannot fit there steps up
        levels = new int[3];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(1.5f), Flat(3f) }, new[] { Top, Top, Top }, 2, 0.2f, levels);
        Check(s == Host.FootLevels.Status.OneStep && levels[0] == 1 && levels[1] == 1 && levels[2] == 2, "big slope: only the misfit steps up");

        levels = new int[1];
        s = Host.FootLevels.Pick(new[] { Flat(-3f) }, new[] { Top }, 2, 0.2f, levels);
        Check(s == Host.FootLevels.Status.Flat && levels[0] < 0, "floating foundation steps down");

        // mode 3 keeps one level; the foundation that does not fit stays there (shown red, still built)
        levels = new int[3];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(1.5f), Flat(3f) }, new[] { Top, Top, Top }, 3, 0.2f, levels);
        Check(s == Host.FootLevels.Status.Flat && levels[2] == levels[0] && !Host.FootLevels.Fits(Flat(3f), Top + levels[2] * Host.FootLevels.Step, 0.2f),
            "mode 3 on a big slope: one level, misfit stays");

        levels = new int[2];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(0.2f) }, new[] { Top, Top }, 3, 0.2f, levels);
        Check(s == Host.FootLevels.Status.Flat && levels[0] == 0, "mode 3 on nearly flat ground stays at the aim");

        levels = new int[1];
        var cliff = new[] { 0f, 0f, 6f, 6f, 3f };
        Host.FootLevels.Pick(new[] { cliff }, new[] { Top }, 2, 0.2f, levels);
        Check(!Host.FootLevels.Fits(cliff, Top + levels[0] * Host.FootLevels.Step, 0.2f), "cliff under one foundation does not fit (red)");

        Check(Host.FootLevels.Fits(Flat(0f), Top, 0.2f), "default stand-out fits on flat ground");
        // half the top surface under the ground: fits at 50% tolerance, not at 20%
        var half = new[] { 1f, 1f, 0f, 0f };
        Check(Host.FootLevels.Buried(half, Top) == 0.5f, "half the surface under ground = 50% buried");
        Check(Host.FootLevels.Fits(half, Top, 0.5f) && !Host.FootLevels.Fits(half, Top, 0.2f), "tolerance decides a half-buried foundation");

        int bad; float cost;
        int level = Host.FootLevels.CommonLevel(new[] { Flat(0f), Flat(0.1f) }, new[] { Top, Top }, 0.2f, out bad, out cost);
        Check(bad == 0 && level == 0, "common level: flat spot fits on level 0");

        Host.FootLevels.CommonLevel(new[] { Flat(0f), Flat(1.5f), Flat(3f) }, new[] { Top, Top, Top }, 0.2f, out bad, out cost);
        int badLow; float costLow;
        Host.FootLevels.CommonLevel(new[] { Flat(0f), Flat(0.5f), Flat(1f) }, new[] { Top, Top, Top }, 0.2f, out badLow, out costLow);
        Check(bad > 0 && badLow < bad, "common level: gentler slope has fewer misfits");

        // 6 m apart: no level fits both, but a level is still picked (snap always finds something on land)
        Host.FootLevels.CommonLevel(new[] { Flat(0f), Flat(6f) }, new[] { Top, Top }, 0.2f, out bad, out cost);
        Check(bad > 0 && bad < int.MaxValue, "common level: always picks a level");

        Console.WriteLine(failures == 0 ? "all passed" : failures + " failed");
        return failures == 0 ? 0 : 1;
    }
}
