using System;
using CH4AcKO3.VehicleTurretStabilizer;

internal static class Program
{
    private static int failures;

    private static void Check(string name, bool actual, bool expected)
    {
        if (actual == expected) { Console.WriteLine("PASS " + name); return; }
        failures++;
        Console.WriteLine("FAIL " + name + " (expected " + expected + ")");
    }

    private static int Main()
    {
        // 250x250 map. Hull half-extent 3 cells (a large truck), padded exit spot ~5 cells inside.
        Check("exit job always defers", ExitRoutingPolicy.ShouldDefer(125, 125, 250, 250, 3f, true), true);
        Check("old rule: 1 cell from edge defers", ExitRoutingPolicy.ShouldDefer(1, 100, 250, 250, 0.5f, false), true);
        Check("padded exit cell (5 from edge) defers for big hull", ExitRoutingPolicy.ShouldDefer(5, 100, 250, 250, 3f, false), true);
        Check("padded exit cell far side defers", ExitRoutingPolicy.ShouldDefer(100, 250 - 6, 250, 250, 3f, false), true);
        Check("mid-map cell does not defer", ExitRoutingPolicy.ShouldDefer(100, 100, 250, 250, 3f, false), false);
        Check("small hull 3 cells from edge does not defer", ExitRoutingPolicy.ShouldDefer(4, 100, 250, 250, 0.5f, false), false);
        return failures == 0 ? 0 : 1;
    }
}
