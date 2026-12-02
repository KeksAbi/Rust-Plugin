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
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(0f) }, new[] { Top, Top }, 2, levels);
        Check(s == Host.FootLevels.Status.Flat && levels[0] == 0 && levels[1] == 0, "flat ground is green at level 0");

        levels = new int[2];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(1.5f) }, new[] { Top, Top }, 2, levels);
        Check(s == Host.FootLevels.Status.OneStep && levels[0] == 0 && levels[1] == 1, "one step up on a slope is yellow");

        levels = new int[3];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(1.5f), Flat(3f) }, new[] { Top, Top, Top }, 2, levels);
        Check(s == Host.FootLevels.Status.MultiStep && levels[2] == 2, "a whole wall of variation is blue");

        levels = new int[1];
        s = Host.FootLevels.Pick(new[] { Flat(-3f) }, new[] { Top }, 2, levels);
        Check(s == Host.FootLevels.Status.Flat && levels[0] < 0, "floating foundation steps down");

        levels = new int[3];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(1.5f), Flat(3f) }, new[] { Top, Top, Top }, 3, levels);
        Check(s == Host.FootLevels.Status.Blocked, "mode 3 on a slope is red");

        levels = new int[2];
        s = Host.FootLevels.Pick(new[] { Flat(0f), Flat(0.2f) }, new[] { Top, Top }, 3, levels);
        Check(s == Host.FootLevels.Status.Flat, "mode 3 on nearly flat ground is green");

        levels = new int[1];
        s = Host.FootLevels.Pick(new[] { new[] { 0f, 0f, 6f, 6f, 3f } }, new[] { Top }, 2, levels);
        Check(s == Host.FootLevels.Status.Blocked, "cliff under one foundation is red");

        Check(Host.FootLevels.Fits(Flat(0f), Top), "default stand-out fits on flat ground");
        Check(!Host.FootLevels.Fits(Flat(0f), 0.5f), "exactly half buried does not fit");

        Console.WriteLine(failures == 0 ? "all passed" : failures + " failed");
        return failures == 0 ? 0 : 1;
    }
}
