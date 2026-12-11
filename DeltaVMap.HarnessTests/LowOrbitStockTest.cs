using DeltaVMap.Dv;
using DeltaVMap.Model;
using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace DeltaVMap.HarnessTests;

// The map's low orbit is the Mission Planner's: for every body of the home system that can hold
// an orbit, the ladder's low orbit radius equals body.MeanRadius +
// VehicleMissionSteps.LowOrbitAltitude(body), the radius stock VehicleMissionDeltaV captures into.
// Two cases differ on purpose and are checked against their own rule: a body whose atmosphere top
// lies below its highest terrain keeps the terrain clearance (stock measures from
// GetNearSurfaceRadius, which ignores the terrain under an atmosphere), and a body whose SOI is
// tighter than the low orbit keeps the map's clamp inside the SOI. Each body also logs the
// altitude of the map's own rule next to the stock one.
public sealed class LowOrbitStockTest : IHarnessTest
{
    private const string Tag = "[dvmap-low-orbit]";

    public string Name => "dvmap-low-orbit";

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
            int same = 0;
            int guarded = 0;
            int clamped = 0;
            ok &= CheckBody(graph.HomeRoot, ref same, ref guarded, ref clamped);
            HarnessLog.Line($"{Tag} home system '{graph.HomeRoot.Id}': {same} bodies on the stock low orbit, {guarded} on the terrain guard, {clamped} clamped inside the SOI.");
            ok &= Check("the home system has bodies on the stock low orbit", same > 0);
        }
        catch (Exception ex)
        {
            HarnessLog.Line($"{Tag} FAIL: {ex}");
            ok = false;
        }

        HarnessLog.Line($"{Tag} {TestSupport.Verdict(ok)}");
        return ok ? 0 : 1;
    }

    private static bool CheckBody(PhysicalNode node, ref int same, ref int guarded, ref int clamped)
    {
        bool ok = true;
        BodyLadder ladder = node.Ladder;
        if (!node.IsHubOnly && ladder.CanHoldOrbit)
        {
            IParentBody body = node.Body;
            double stock = body.MeanRadius + VehicleMissionSteps.LowOrbitAltitude(body);
            double guard = body.MaxTerrainRadius + LowOrbitHeuristic.ClearanceMeters;
            double own = OrbitalStates.ComputeOwnLowOrbitRadius(body);
            double map = ladder.LowOrbitRadius;
            HarnessLog.Line(FormattableString.Invariant(
                $"{Tag} {node.Id}: low orbit altitude {Km(map, body)} km (stock {Km(stock, body)} km, own rule {Km(own, body)} km, highest terrain {Km(body.MaxTerrainRadius, body)} km)"));

            if (ladder.SoiRadius is { } soi && Math.Max(stock, guard) >= soi)
            {
                clamped++;
                ok &= Check($"{node.Id}: a low orbit above the SOI is clamped inside it", map < soi && map > body.MeanRadius);
            }
            else if (stock < guard)
            {
                guarded++;
                ok &= Check($"{node.Id}: an atmosphere top below the terrain keeps the terrain clearance", map == guard);
            }
            else
            {
                same++;
                ok &= Check($"{node.Id}: the low orbit equals the stock low orbit", map == stock);
            }
        }

        foreach (PhysicalNode child in node.Children)
            ok &= CheckBody(child, ref same, ref guarded, ref clamped);
        return ok;
    }

    private static string Km(double radius, IParentBody body)
    {
        return FormattableString.Invariant($"{(radius - body.MeanRadius) / 1000.0:F3}");
    }

    private static bool Check(string what, bool pass)
    {
        HarnessLog.Line($"{Tag} TEST {what} => {TestSupport.Verdict(pass)}");
        return pass;
    }
}
