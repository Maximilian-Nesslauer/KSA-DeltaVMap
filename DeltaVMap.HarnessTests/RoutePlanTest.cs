using DeltaVMap.Dv;
using DeltaVMap.Mission;
using DeltaVMap.Model;
using DeltaVMap.Route;
using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace DeltaVMap.HarnessTests;

// The breakdown of a route and the Mission Planner line under it come from one walk of the planner:
// the burns shown, with the margin from the game settings, add up to the line, in both directions and
// with every aerobrake the player ticked. A trip that the quick plan of the planner also makes gives
// the quick plan's figure, and without a craft the breakdown shows the map's own figures.
public sealed class RoutePlanTest : IHarnessTest
{
    private const string Tag = "[dvmap-route-plan]";
    private const string SaveId = "Gemini7";
    private const double VesselAltitude = 500_000.0;

    public string Name => "dvmap-route-plan";

    public int Run(HeadlessSession session)
    {
        CelestialSystem system = session.System;
        SystemGraph? graph = SystemGraph.Build(system);
        if (graph?.Find("Earth") is not { } earth || graph.Find("Luna") is null || graph.Find("Phobos") is null
            || DefaultVehicleSaves.FindSave(SaveId) is not { } save)
        {
            HarnessLog.Line($"{Tag} SKIP: needs Earth, Luna, Phobos and the default vehicle '{SaveId}'.");
            return 0;
        }

        HashSet<string> preexisting = TestSupport.CollectVehicleIds(system);
        bool ok = true;
        try
        {
            Orbit orbit = VehicleSpawner.CircularCci(earth.Body, earth.Body.MeanRadius + VesselAltitude, Universe.GetElapsedTime());
            Program.ControlledVehicle = VehicleSpawner.SpawnFromSaveData(save.VehicleSaveData, system, earth.Body,
                "DvMapRoutePlanTest", orbit, SpawnOptions.Default with { FillTanks = true });
            PartTree.FlushDirtyDerived();
            StockEstimate.Reset();
            StagedDv.Reset();

            var oneWay = new RouteOptions();
            var back = new RouteOptions { ShowReturnTrip = true };
            var braked = new RouteOptions { ShowReturnTrip = true, Aerobraking = true, AerobrakingReturn = true };

            ok &= CheckRoute(graph, earth, "Earth", StateKind.Surface, "Luna", StateKind.Surface, oneWay, quickPlan: true);
            ok &= CheckRoute(graph, earth, "Earth", StateKind.Surface, "Luna", StateKind.LowOrbit, oneWay, quickPlan: true);
            ok &= CheckRoute(graph, earth, "Earth", StateKind.Surface, "Luna", StateKind.Surface, back);
            ok &= CheckRoute(graph, earth, "Earth", StateKind.Surface, "Luna", StateKind.Surface, braked);
            ok &= CheckRoute(graph, earth, "Earth", StateKind.LowOrbit, "Mars", StateKind.Surface, braked);
            ok &= CheckRoute(graph, earth, "Earth", StateKind.LowOrbit, "Phobos", StateKind.LowOrbit, braked);
            ok &= CheckRoute(graph, earth, "Earth", StateKind.LowOrbit, "Mars", StateKind.Intercept, oneWay, quickPlan: true);
            ok &= CheckRoute(graph, earth, "Luna", StateKind.Surface, "Mars", StateKind.Surface, back);
            ok &= CheckRoute(graph, earth, "Earth", StateKind.Surface, "Earth", StateKind.LowOrbit, oneWay, quickPlan: true);
            ok &= CheckRoute(graph, earth, "Earth", StateKind.YouAreHere, "Luna", StateKind.LowOrbit, back);

            // Neither a landing from a high orbit into air nor an orbit the planner does not know is
            // followed step by step.
            RouteSummary down = Route(graph, earth, "Earth", StateKind.YouAreHere, "Earth", StateKind.Surface, oneWay)!;
            ok &= Check("a landing in air from the vessel's orbit keeps the map's figures", down.Steps == null && down.Segments.Count == 2);
            RouteSummary stationary = Route(graph, earth, "Earth", StateKind.LowOrbit, "Earth", StateKind.Stationary, oneWay)!;
            ok &= Check("a stationary orbit keeps the map's figures", stationary.Steps == null);
        }
        catch (Exception ex)
        {
            HarnessLog.Line($"{Tag} FAIL: {ex}");
            ok = false;
        }
        finally
        {
            Program.ControlledVehicle = null;
            StockEstimate.Reset();
            StagedDv.Reset();
            TestSupport.DespawnNewVehicles(system, preexisting);
        }
        HarnessLog.Line($"{Tag} {TestSupport.Verdict(ok)}");
        return ok ? 0 : 1;
    }

    private static RouteSummary? Route(SystemGraph graph, PhysicalNode earth, string fromId, StateKind fromKind,
        string toId, StateKind toKind, RouteOptions options)
    {
        PhysicalNode root = graph.Find(fromId)!;
        ClassifiedState? vessel = ReferenceEquals(root, earth)
            ? new ClassifiedState(StateKind.YouAreHere, earth.Body.MeanRadius + VesselAltitude)
            : null;
        VisualTree tree = VisualTree.Build(graph, new DvCache(), root, vessel, new BuildOptions(fullLadder: true, showMinorBodies: true, showComets: true));
        StateNode? origin = fromKind == StateKind.YouAreHere ? tree.YouAreHere : tree.FindBodyNode(fromId, fromKind);
        return origin != null && tree.FindBodyNode(toId, toKind) is { } target && RouteFinder.FindPath(origin, target) is { } path
            ? RouteAccumulator.Accumulate(path, graph, options, RouteContext.None)
            : null;
    }

    private static bool CheckRoute(SystemGraph graph, PhysicalNode earth, string fromId, StateKind fromKind,
        string toId, StateKind toKind, RouteOptions options, bool quickPlan = false)
    {
        string what = $"{fromId} {fromKind} to {toId} {toKind}{(options.ShowReturnTrip ? " and back" : "")}{(options.Aerobraking ? ", aerobraked" : "")}";
        if (Route(graph, earth, fromId, fromKind, toId, toKind, options) is not { Steps: not null } summary)
            return Check($"{what}: the route has steps", false);

        EstimateStart start = fromKind switch
        {
            StateKind.Surface => EstimateStart.Surface,
            StateKind.YouAreHere => EstimateStart.Vessel,
            _ => EstimateStart.Orbit,
        };
        RouteArrival arrival = toKind switch
        {
            StateKind.Surface => RouteArrival.Land,
            StateKind.Intercept => RouteArrival.Flyby,
            _ => RouteArrival.Orbit,
        };
        var route = new EstimateRoute(summary.Origin.Body, start, summary.Origin.RadiusFromBody, summary.Target.Body,
            arrival, options.ShowReturnTrip, double.NaN, summary.Steps);
        StockEstimate.Reset();
        StockEstimateFigure? figure = StockEstimate.Get(in route);
        if (figure is not { Steps: not null } value)
            return Check($"{what}: the planner prices every step", false);

        var rows = new List<RouteRow>();
        (double outbound, double back) = RouteRows.Build(summary, in figure, rows);
        double margin = VehicleMissionStock.GetMarginScale(GameSettings.Current.Simulation.VehicleMissionDeltaVMargin);
        HarnessLog.Line(FormattableString.Invariant(
            $"{Tag} {what}: out {outbound:F1} back {back:F1} m/s, map {summary.OutboundDv:F1} and {summary.ReturnDv:F1}, planner {value.Needed:F1} short {value.Short:F1}"));
        foreach (RouteRow row in rows)
            HarnessLog.Line(FormattableString.Invariant($"{Tag}   {row.Label}: {row.Dv:F1}{(row.Aerobraked ? " aerobraked" : "")} [{row.Tooltip.Replace("\n", " ")}]"));

        // The capture into an ellipse at a flyby is a burn of the map that the planner does not make.
        double extra = 0.0;
        double planned = 0.0;
        for (int i = 0; i < summary.Segments.Count; i++)
        {
            if (summary.Segments[i].Step < 0 && !summary.Segments[i].LeavesStartOrbit)
                extra += summary.Segments[i].Dv;
        }
        foreach (StepFigure step in value.Steps!)
            planned += double.IsFinite(step.Dv) ? step.Dv : 0.0;
        bool enginesLast = Array.TrueForAll(value.Steps, s => double.IsFinite(s.Dv));

        bool ok = true;
        if (enginesLast)
            ok &= Check($"{what}: the rows add up to the planner's figure", Near(outbound + back - extra, value.Needed / margin));
        else
            ok &= Check($"{what}: a step without engines shows the map's figure", outbound + back - extra > planned);
        ok &= Check($"{what}: the first burn names its stage", rows[0].Tooltip.StartsWith("Flown by stage", StringComparison.Ordinal));
        bool named = true;
        for (int i = 0; i < rows.Count; i++)
            named &= rows[i].Aerobraked || rows[i].Tooltip.Contains("stage", StringComparison.Ordinal) || !(rows[i].Dv > 0.0) || rows[i].Label.EndsWith("(ellipse)", StringComparison.Ordinal);
        ok &= Check($"{what}: every burn names its stage or that none is left", named);

        // The transfers do not depend on the craft, so they stay the map's own.
        bool same = true;
        if (fromKind != StateKind.YouAreHere)
        {
            for (int i = 0; i < rows.Count; i++)
                same &= summary.Segments[i].Kind == SegmentKind.Ascent || Near(rows[i].Dv, summary.Segments[i].Dv);
        }
        ok &= Check($"{what}: the transfer burns equal the map's", same);

        if (quickPlan)
        {
            var plain = route with { Steps = null };
            StockEstimate.Reset();
            double quick = StockEstimate.Get(in plain)?.Needed ?? double.NaN;
            ok &= Check(FormattableString.Invariant($"{what}: the figure is the quick plan's ({value.Needed:F1} vs {quick:F1} m/s)"), Near(value.Needed, quick));
        }

        StockEstimateFigure? none = null;
        (double mapOut, double mapBack) = RouteRows.Build(summary, in none, rows);
        ok &= Check($"{what}: without a craft the map's own figures show",
            Near(mapOut, summary.OutboundDv) && Near(mapBack, summary.ReturnDv) && rows.Count == summary.Segments.Count);
        return ok;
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
