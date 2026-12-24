using DeltaVMap.Dv;
using DeltaVMap.Model;
using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace DeltaVMap.HarnessTests;

// The launch figure of every body is stock's launch cost at the ratios the reference craft states,
// a landing without usable air is stock's powered landing, and a landing in usable air is the map's
// reserve, which lies between stock's free landing and its powered one.
public sealed class ReferenceCraftTest : IHarnessTest
{
    private const string Tag = "[dvmap-reference-craft]";

    public string Name => "dvmap-reference-craft";

    public int Run(HeadlessSession session)
    {
        bool ok = true;
        try
        {
            SystemGraph? graph = SystemGraph.Build(session.System);
            if (graph == null)
            {
                HarnessLog.Line($"{Tag} FAIL: no graph for system '{session.System.Id}'.");
                return 1;
            }
            int bodies = 0;
            foreach (PhysicalNode node in graph.AllNodes)
            {
                BodyLadder ladder = node.Ladder;
                if (node.IsHubOnly || !ladder.HasSurface || !ladder.CanHoldOrbit || !(ladder.Mu > 0.0))
                    continue;
                bodies++;
                ok &= CheckBody(node.Id, ladder);
            }
            ok &= Check("at least one body was checked", bodies > 0);
        }
        catch (Exception ex)
        {
            HarnessLog.Line($"{Tag} FAIL: {ex}");
            ok = false;
        }
        HarnessLog.Line($"{Tag} {TestSupport.Verdict(ok)}");
        return ok ? 0 : 1;
    }

    private static bool CheckBody(string id, BodyLadder ladder)
    {
        IParentBody body = ladder.Body;
        double launch = Stock(ladder, landing: false);
        double landing = Stock(ladder, landing: true);
        AscentDv ascent = OrbitalStates.ComputeAscent(ladder);
        double descent = OrbitalStates.ComputeDescent(ladder);
        bool usable = OrbitalStates.IsUsable(body.GetPhysicalAtmosphere());
        HarnessLog.Line(FormattableString.Invariant(
            $"{Tag} {id}: launch {ascent.Effective:F0} m/s (vacuum {ascent.Vacuum:F0}), landing {descent:F0} m/s{(usable ? " in air" : "")}"));

        bool ok = Near(ascent.Effective, launch)
            && (usable ? descent > 0.0 && descent < landing : Near(descent, landing));
        return ok || Check(FormattableString.Invariant(
            $"{id}: launch {ascent.Effective:F1} and landing {descent:F1} m/s against stock {launch:F1} and {landing:F1}"), false);
    }

    // Stock's formula from the plain ratios, without the craft the map builds to call it.
    private static double Stock(BodyLadder ladder, bool landing)
    {
        IParentBody body = ladder.Body;
        double gravity = body.Mu / (body.MeanRadius * body.MeanRadius);
        double airColumn = !landing && VehicleMissionSteps.HasAir(body) && body.GetPhysicalAtmosphere() is { } air
            ? air.SeaLevelPressure / gravity
            : 0.0;
        return VehicleMissionDeltaV.ComputeLaunch(body.Mu, body.MeanRadius, ladder.LowOrbitRadius,
            body.GetAngularVelocity() * body.MeanRadius, ReferenceCraft.ThrustToWeight, ReferenceCraft.ExhaustSpeed,
            airColumn, ReferenceCraft.BallisticCoefficient).Total;
    }

    private static bool Near(double a, double b)
    {
        return Math.Abs(a - b) <= 1e-6 * Math.Max(1.0, Math.Abs(b));
    }

    private static bool Check(string what, bool pass)
    {
        HarnessLog.Line($"{Tag} TEST {what} => {TestSupport.Verdict(pass)}");
        return pass;
    }
}
