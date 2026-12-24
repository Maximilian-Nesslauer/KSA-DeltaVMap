using DeltaVMap.Dv;
using DeltaVMap.Model;
using DeltaVMap.Route;
using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace DeltaVMap.HarnessTests;

// Every route between the low orbits of two bodies of one star system costs what the stock Mission
// Planner's transfer costs, takes as long, and costs the same in both directions, also between
// moons of different planets. The map's own formula, the fallback, gives the same figures.
public sealed class StockRouteTest : IHarnessTest
{
    private const string Tag = "[dvmap-stock-route]";
    private const double DvTolerance = 1e-3;
    private const double TimeTolerance = 0.01;
    private const int MaxLoggedFailures = 10;

    private static readonly (string From, string To)[] LoggedRoutes =
    {
        ("Earth", "Luna"), ("Earth", "Mars"), ("Earth", "Phobos"), ("Phobos", "Earth"), ("Luna", "Mars"), ("Mars", "Luna"),
        ("Earth", "Europa"), ("Earth", "Titan"), ("Titan", "Earth"), ("Europa", "Titan"), ("Luna", "Phobos"), ("Deimos", "Sedna")
    };

    public string Name => "dvmap-stock-route";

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
            Dictionary<(string, string), double> stock = CheckRoutes(graph, "stock transfer", ref ok);
            DirectTransfer.UseStock = false;
            Dictionary<(string, string), double> own = CheckRoutes(graph, "own formula", ref ok);
            DirectTransfer.UseStock = true;
            ok &= Check("the own formula prices the same routes", own.Count == stock.Count);
            ok &= CheckAerobrakeStop(graph);
            ok &= CheckVesselOrbit(graph);
        }
        catch (Exception ex)
        {
            HarnessLog.Line($"{Tag} FAIL: {ex}");
            ok = false;
        }
        finally
        {
            DirectTransfer.UseStock = true;
        }
        HarnessLog.Line($"{Tag} {TestSupport.Verdict(ok)}");
        return ok ? 0 : 1;
    }

    private static Dictionary<(string, string), double> CheckRoutes(SystemGraph graph, string what, ref bool ok)
    {
        var routes = new Dictionary<(string, string), double>();
        var cache = new DvCache();
        int compared = 0;
        int acrossPlanets = 0;
        int withoutStock = 0;
        int failures = 0;
        double worst = 0.0;
        foreach (PhysicalNode from in graph.AllNodes)
        {
            if (from.IsHubOnly || !from.Ladder.CanHoldOrbit)
                continue;
            VisualTree tree = VisualTree.Build(graph, cache, from, null, BuildOptions.Default);
            StateNode? origin = tree.FindBodyNode(from.Id, StateKind.LowOrbit);
            foreach (PhysicalNode to in graph.AllNodes)
            {
                if (origin == null || ReferenceEquals(to, from) || to.IsHubOnly || !to.Ladder.CanHoldOrbit
                    || !ReferenceEquals(SystemGraph.SystemRootOf(from), SystemGraph.SystemRootOf(to)))
                    continue;
                if (tree.FindBodyNode(to.Id, StateKind.LowOrbit) is not { } target || RouteFinder.FindPath(origin, target) is not { } path)
                    continue;

                RouteSummary route = RouteAccumulator.Accumulate(path, graph, new RouteOptions { ShowReturnTrip = true }, RouteContext.None);
                routes[(from.Id, to.Id)] = route.OutboundDv;
                bool finite = double.IsFinite(route.OutboundDv) && route.OutboundDv >= 0.0;
                bool sameBack = Near(route.ReturnDv, route.OutboundDv, 1e-9);

                double expected = double.NaN;
                bool approximate = route.Segments.Exists(s => s.IsApproximate);
                if (!approximate)
                    expected = StockBurns(from, to);
                bool same = true;
                if (double.IsFinite(expected))
                {
                    compared++;
                    if (from.Parent != to.Parent && from.Parent != to && to.Parent != from)
                        acrossPlanets++;
                    worst = Math.Max(worst, Math.Abs(route.OutboundDv - expected) / Math.Max(1.0, expected));
                    same = Near(route.OutboundDv, expected, DvTolerance)
                        && Near(route.TransferTimeSeconds, StockSeconds(from.Body, to.Body), TimeTolerance);
                }
                else
                {
                    withoutStock++;
                }
                if ((!finite || !sameBack || !same) && failures++ < MaxLoggedFailures)
                {
                    HarnessLog.Line(FormattableString.Invariant(
                        $"{Tag} {from.Id} -> {to.Id}: map {route.OutboundDv:F1} m/s back {route.ReturnDv:F1}, stock {expected:F1}, time {route.TransferTimeSeconds:F0} s"));
                }
            }
        }

        int asymmetric = 0;
        foreach (((string from, string to), double dv) in routes)
        {
            if (routes.TryGetValue((to, from), out double back) && !Near(dv, back, 1e-9))
                asymmetric++;
        }
        foreach ((string from, string to) in LoggedRoutes)
        {
            if (routes.TryGetValue((from, to), out double dv))
                HarnessLog.Line(FormattableString.Invariant($"{Tag} {what}: {from} -> {to} {dv:F0} m/s"));
        }
        HarnessLog.Line(FormattableString.Invariant(
            $"{Tag} {what}: {routes.Count} routes, {compared} compared with stock ({acrossPlanets} across planets), worst difference {worst * 100.0:F4} %, {withoutStock} without a stock figure"));
        ok &= Check($"{what}: routes across planets were compared", acrossPlanets > 0);
        ok &= Check($"{what}: every route matches stock within 0.1 percent and is finite", failures == 0);
        ok &= Check($"{what}: every route costs the same in both directions", asymmetric == 0);
        return routes;
    }

    // Both burns of stock's transfer between the map's low orbits.
    private static double StockBurns(PhysicalNode from, PhysicalNode to)
    {
        double r1 = from.Ladder.LowOrbitRadius;
        double r2 = to.Ladder.LowOrbitRadius;
        VehicleMissionTransferEnergy energy = VehicleMissionDeltaV.ComputeTransfer(from.Body, r1, to.Body, r2);
        return Burn(from.Body.Mu, r1, energy.Departure) + Burn(to.Body.Mu, r2, energy.Arrival);
    }

    private static double Burn(double mu, double radius, double energy)
    {
        return Math.Abs(VehicleMissionDeltaV.SpeedAtRadius(mu, radius, energy) - VehicleMissionDeltaV.CircularSpeed(mu, radius));
    }

    private static double StockSeconds(IParentBody from, IParentBody to)
    {
        var plan = new VehicleMissionPlan
        {
            Destination = VehicleMissionDestination.Body,
            BodyId = to.Id,
            Arrival = VehicleMissionArrival.Orbit,
            Trip = VehicleMissionTrip.OneWay,
            Home = from.Id,
        };
        return VehicleMissionTiming.Compute(plan, from).Out.Seconds();
    }

    // An aerobrake at Mars on the way to Phobos is a stop, so the route flies there first.
    private static bool CheckAerobrakeStop(SystemGraph graph)
    {
        if (Route(graph, "Earth", "Phobos", new RouteOptions()) is not { } direct)
        {
            HarnessLog.Line($"{Tag} SKIP the aerobrake stop: no route from Earth to Phobos.");
            return true;
        }
        RouteSummary braked = Route(graph, "Earth", "Phobos", new RouteOptions { Aerobraking = true, ShowReturnTrip = true })!;
        HarnessLog.Line(FormattableString.Invariant(
            $"{Tag} Earth -> Phobos: direct {direct.OutboundDv:F0} m/s, with an aerobrake at {braked.AerobrakeBodyId} {braked.OutboundDv:F0} m/s, back {braked.ReturnDv:F0} m/s"));
        return Check("the direct route to Phobos has two burns and differs from the segments", direct.Segments.Count == 2 && direct.DiffersFromSegments)
            & Check("the aerobrake at Mars saves the capture there",
                braked.AerobrakeBodyId == "Mars" && braked.Segments.Count == 4 && braked.Segments[1].Aerobraked && braked.OutboundDv < direct.OutboundDv)
            & Check("the way back is the direct flight", Near(braked.ReturnDv, direct.OutboundDv, 1e-9))
            & Check("a route along one segment does not differ from it", Route(graph, "Earth", "Mars", new RouteOptions()) is { DiffersFromSegments: false });
    }

    private static RouteSummary? Route(SystemGraph graph, string fromId, string toId, RouteOptions options)
    {
        if (graph.Find(fromId) is not { } from || graph.Find(toId) is null)
            return null;
        VisualTree tree = VisualTree.Build(graph, new DvCache(), from, null, BuildOptions.Default);
        return tree.FindBodyNode(fromId, StateKind.LowOrbit) is { } origin && tree.FindBodyNode(toId, StateKind.LowOrbit) is { } target
            && RouteFinder.FindPath(origin, target) is { } path
            ? RouteAccumulator.Accumulate(path, graph, options, RouteContext.None)
            : null;
    }

    // A vessel in a higher orbit leaves from there, without going down to the low orbit first.
    private static bool CheckVesselOrbit(SystemGraph graph)
    {
        if (graph.HomeRoot is null || graph.Find("Earth") is not { } earth || graph.Find("Mars") is not { } mars)
        {
            HarnessLog.Line($"{Tag} SKIP the vessel orbit: no Earth or Mars.");
            return true;
        }
        double radius = 3.0 * earth.Ladder.LowOrbitRadius;
        VisualTree tree = VisualTree.Build(graph, new DvCache(), earth, new ClassifiedState(StateKind.YouAreHere, radius), BuildOptions.Default);
        RoutePath? path = RouteFinder.FindPath(tree.YouAreHere!, tree.FindBodyNode("Mars", StateKind.LowOrbit)!);
        RouteSummary route = RouteAccumulator.Accumulate(path!, graph, new RouteOptions(), RouteContext.None);
        VehicleMissionTransferEnergy energy = VehicleMissionDeltaV.ComputeTransfer(earth.Body, radius, mars.Body, mars.Ladder.LowOrbitRadius);
        double expected = Burn(earth.Body.Mu, radius, energy.Departure) + Burn(mars.Body.Mu, mars.Ladder.LowOrbitRadius, energy.Arrival);
        return Check(FormattableString.Invariant($"a vessel at three low orbit radii leaves from there ({route.OutboundDv:F1} vs {expected:F1} m/s)"),
            Near(route.OutboundDv, expected, 1e-9) && route.Segments.Count == 2);
    }

    private static bool Near(double a, double b, double tolerance)
    {
        return Math.Abs(a - b) <= tolerance * Math.Max(1.0, Math.Abs(b));
    }

    private static bool Check(string what, bool pass)
    {
        HarnessLog.Line($"{Tag} TEST {what} => {TestSupport.Verdict(pass)}");
        return pass;
    }
}
