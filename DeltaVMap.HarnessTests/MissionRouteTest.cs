using DeltaVMap.Dv;
using DeltaVMap.Mission;
using DeltaVMap.Model;
using DeltaVMap.Route;
using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace DeltaVMap.HarnessTests;

// Locks the mission default route against stock's plan steps and the map of the loaded system.
// For every body stock's mission picker lists, every arrival and both trips, the steps
// VehicleMissionSteps.WriteQuickPlan writes read back as that body with the arrival and the trip,
// and the mirrored trip home equals stock's VehicleMissionSteps.FindHomeTrip. A second stop added
// with VehicleMissionSteps.InsertDestination is the goal after the first stop is done, then the
// way home, then completion, with the progress stock's VehicleMissionProgress.RecordStep records.
// On the map the goal of each plan resolves to a node of that body, of the kind the goal asks for
// or of the documented fallback, the route to it from the home low orbit accumulates and ends on
// that node, and the route counts as the mission's. This runs at the core and at the full ladder
// detail, because a flyby has its intercept node only at full detail. Bodies without a node on the
// map are logged, not failed. The way home and the stock LOW ORBIT mission resolve to the home low
// orbit.
public sealed class MissionRouteTest : IHarnessTest
{
    private const string Tag = "[dvmap-mission-route]";

    public string Name => "dvmap-mission-route";

    public int Run(HeadlessSession session)
    {
        bool ok = true;
        try
        {
            CelestialSystem system = session.System;
            SystemGraph? graph = SystemGraph.Build(system);
            PhysicalNode? home = system.HomeBody != null ? graph?.Find(system.HomeBody.Id) : null;
            if (graph == null || home == null || system.HomeBody is not IParentBody homeBody)
            {
                HarnessLog.Line($"{Tag} FAIL: no graph or no home body for system '{system.Id}'.");
                return 1;
            }

            List<Astronomical> bodies = MissionCoreTest.PickerBodies(homeBody);
            ok &= CheckStepGoals(bodies, homeBody);
            foreach (bool fullLadder in new[] { false, true })
            {
                VisualTree tree = VisualTree.Build(graph, new DvCache(), home, egoState: null,
                    new BuildOptions(fullLadder, showMinorBodies: true, showComets: true));
                ok &= CheckHome(tree, home.Id, fullLadder);
                ok &= CheckBodies(tree, graph, bodies, home.Id, fullLadder);
            }
        }
        catch (Exception ex)
        {
            HarnessLog.Line($"{Tag} FAIL: {ex}");
            ok = false;
        }

        HarnessLog.Line($"{Tag} {TestSupport.Verdict(ok)}");
        return ok ? 0 : 1;
    }

    private static bool CheckHome(VisualTree tree, string homeId, bool fullLadder)
    {
        string detail = fullLadder ? "full" : "core";
        var arrived = new MissionSnapshot(MissionGoal.Body, "Elsewhere", RouteArrival.Land, Return: true,
            VehicleMissionPlan.DEFAULT_CRUISE_SPEED_C, Custom: false, Arrived: true);
        var lowOrbit = new MissionSnapshot(MissionGoal.LowOrbit, "", RouteArrival.Orbit, Return: true,
            VehicleMissionPlan.DEFAULT_CRUISE_SPEED_C, Custom: false, Arrived: false);
        var lowOrbitPlan = new VehicleMissionPlan { Destination = VehicleMissionDestination.LowOrbit, Trip = VehicleMissionTrip.Return };
        VehicleMissionSteps.WriteQuickPlan(lowOrbitPlan);
        MissionSnapshot? lowOrbitSteps = ReadPlan(lowOrbitPlan);
        bool ok = Check($"{detail}: the LOW ORBIT plan is read from its steps", lowOrbitSteps?.Steps is { Kind: StepGoalKind.LowOrbit });
        var missions = new List<(string, MissionSnapshot)> { ("the way home", arrived), ("the LOW ORBIT mission", lowOrbit) };
        if (lowOrbitSteps is { } read)
            missions.Add(("the LOW ORBIT plan steps", read));
        foreach ((string what, MissionSnapshot mission) in missions)
        {
            MissionRouteGoal? goal = MissionRoutes.DefaultRoute(mission, homeId);
            var resolved = goal is { } g ? MissionRouteResolver.Resolve(tree, in g) : null;
            ok &= Check($"{detail}: {what} resolves to {homeId}.LowOrbit",
                resolved is { } r && r.Node.Body.Id == homeId && r.Node.Kind == StateKind.LowOrbit && r.EndOnMap == RouteEnd.Orbit);
        }
        return ok;
    }

    private static bool CheckBodies(VisualTree tree, SystemGraph graph, List<Astronomical> bodies, string homeId, bool fullLadder)
    {
        string detail = fullLadder ? "full" : "core";
        StateNode? origin = tree.FindBodyNode(homeId, StateKind.LowOrbit);
        if (origin == null)
            return Check($"{detail}: the home low orbit exists", false);

        bool ok = true;
        int checkedRoutes = 0;
        int offMap = 0;
        var arrivals = new[] { RouteArrival.Flyby, RouteArrival.Orbit, RouteArrival.Land };
        foreach (Astronomical body in bodies)
        {
            foreach (RouteArrival arrival in arrivals)
            {
                MissionSnapshot? mission = ReadPlan(QuickPlan(body.Id, arrival, true));
                if (MissionRoutes.DefaultRoute(mission, homeId) is not { } goal)
                {
                    ok &= Check($"{detail}: a mission to {body.Id} ({arrival}) asks for a route", false);
                    continue;
                }

                var resolved = MissionRouteResolver.Resolve(tree, in goal);
                StateNode? expected = ExpectedNode(tree, body.Id, goal.End);
                if (resolved == null)
                {
                    if (expected != null)
                        ok &= Check($"{detail}: {body.Id} ({arrival}) resolves to {expected.Id}", false);
                    else
                        offMap++;
                    continue;
                }

                (StateNode node, RouteEnd endOnMap) = resolved.Value;
                bool sameNode = ReferenceEquals(node, expected) && node.Body.Id == body.Id
                    && endOnMap == MissionRouteResolver.EndOf(node.Kind);
                if (!sameNode)
                {
                    ok &= Check($"{detail}: {body.Id} ({arrival}) resolves to {expected?.Id ?? "nothing"}, got {node.Id}", false);
                    continue;
                }

                RoutePath? path = RouteFinder.FindPath(origin, node);
                if (path == null)
                {
                    ok &= Check($"{detail}: a path reaches {node.Id}", false);
                    continue;
                }
                var options = new RouteOptions
                {
                    LandAtDestination = goal.End == RouteEnd.Surface,
                    ShowReturnTrip = goal.Return,
                };
                RouteSummary summary = RouteAccumulator.Accumulate(path, graph, options, RouteContext.None);
                bool mine = ReferenceEquals(summary.Target, node)
                    && MissionRoutes.IsMissionRoute(goal, endOnMap, summary.Target.Body.Id,
                        MissionRouteResolver.EndOf(summary.Target.Kind), options.ShowReturnTrip);
                if (!mine)
                    ok &= Check($"{detail}: the route to {node.Id} counts as the mission to {body.Id} ({arrival})", false);
                checkedRoutes++;
            }
        }

        HarnessLog.Line($"{Tag} {detail}: {checkedRoutes} mission routes checked, {offMap} goals without a node on the map.");
        return ok & Check($"{detail}: at least one mission route was checked", checkedRoutes > 0);
    }

    // A quick plan from the system's home body with the steps stock writes for it.
    private static VehicleMissionPlan QuickPlan(string bodyId, RouteArrival arrival, bool ret)
    {
        var plan = new VehicleMissionPlan
        {
            Destination = VehicleMissionDestination.Body,
            BodyId = bodyId,
            Arrival = MissionReader.ToGame(arrival),
            Trip = ret ? VehicleMissionTrip.Return : VehicleMissionTrip.OneWay,
        };
        VehicleMissionSteps.WriteQuickPlan(plan);
        return plan;
    }

    private static PartTree? _readTree;

    // Reads plan through one craft of the test, as MissionReader reads a craft's plan.
    private static MissionSnapshot? ReadPlan(VehicleMissionPlan plan)
    {
        _readTree ??= new PartTree();
        _readTree.VehicleMission = plan;
        return MissionReader.Read(_readTree);
    }

    private static List<MissionStepView> Views(VehicleMissionPlan plan)
    {
        var views = new List<MissionStepView>(plan.Steps.Count);
        foreach (VehicleMissionStep step in plan.Steps)
            views.Add(new MissionStepView((MissionStepKind)(byte)step.Kind, step.Body, step.DoneAt.HasValue, step.Aerobrake));
        return views;
    }

    private static bool CheckStepGoals(List<Astronomical> bodies, IParentBody home)
    {
        bool ok = true;
        int plans = 0;
        var arrivals = new[] { RouteArrival.Flyby, RouteArrival.Orbit, RouteArrival.Land };
        foreach (Astronomical body in bodies)
        {
            foreach (RouteArrival arrival in arrivals)
            {
                foreach (bool ret in new[] { true, false })
                {
                    VehicleMissionPlan plan = QuickPlan(body.Id, arrival, ret);
                    string startId = VehicleMissionSteps.FindStartId(plan, home);
                    string returnId = VehicleMissionSteps.FindReturnId(plan, home);
                    int stock = VehicleMissionSteps.FindHomeTrip(plan.Steps, returnId, startId);
                    int ours = MissionSteps.FindHomeTrip(Views(plan), returnId, startId);
                    MissionRouteGoal? goal = MissionRoutes.DefaultRoute(ReadPlan(plan), home.Id);
                    var expected = new MissionRouteGoal(body.Id, EndOf(arrival), ret, false);
                    if (stock != ours || goal != expected)
                    {
                        ok &= Check($"the quick plan to {body.Id} ({arrival}, {(ret ? "return" : "one way")}) reads as {expected} with the trip home at {stock}, "
                            + $"got {goal?.ToString() ?? "none"} at {ours} from [{MissionCoreTest.Describe(plan)}]", false);
                    }
                    plans++;
                }
            }
        }
        HarnessLog.Line($"{Tag} {plans} quick plans read from their steps.");
        ok &= Check("at least one quick plan was read from its steps", plans > 0);
        return ok & CheckTwoStops(bodies, home);
    }

    // A second stop through stock's InsertDestination, then the progress stock's RecordStep
    // records for each arrival.
    private static bool CheckTwoStops(List<Astronomical> bodies, IParentBody home)
    {
        var picked = new List<(Astronomical Body, Destination Destination)>();
        foreach (Astronomical body in bodies)
        {
            if (body.BodyTemplate is { } template && DestinationRegistry.FindBody(template) is { } destination)
                picked.Add((body, destination));
            if (picked.Count == 2)
                break;
        }
        if (picked.Count < 2 || home is not Astronomical { BodyTemplate: { } homeTemplate }
            || DestinationRegistry.FindBody(homeTemplate) is not { } homeDestination)
        {
            HarnessLog.Line($"{Tag} SKIP two stops: fewer than two picker bodies or no home body in the destination registry.");
            return true;
        }
        (Astronomical first, Destination firstDestination) = picked[0];
        (Astronomical second, Destination secondDestination) = picked[1];

        VehicleMissionPlan plan = QuickPlan(first.Id, RouteArrival.Orbit, true);
        VehicleMissionSteps.InsertDestination(plan, home, second.Id, VehicleMissionArrival.Orbit);
        var tree = new PartTree { VehicleMission = plan };
        HarnessLog.Line($"{Tag} two stops: [{MissionCoreTest.Describe(plan)}]");

        bool ok = Check("an added stop keeps the first stop as the goal, one of two",
            MissionReader.Read(tree) is { Edited: true, Steps: { Kind: StepGoalKind.Stop, StopNumber: 1, StopCount: 2, Return: false } s1 }
            && s1.BodyId == first.Id);

        const DestinationSituations Orbiting = DestinationSituations.InSoi | DestinationSituations.Orbiting;
        Record(plan, ArrivalEventKind.Changed, homeDestination, Orbiting, 1);
        Record(plan, ArrivalEventKind.Arrived, firstDestination, DestinationSituations.InSoi, 2);
        ok &= Check("in the sphere of the first stop before the capture the first stop stays the goal",
            MissionReader.Read(tree)?.Steps is { Kind: StepGoalKind.Stop, StopNumber: 1 });
        Record(plan, ArrivalEventKind.Changed, firstDestination, Orbiting, 3);
        ok &= Check("after the capture at the first stop the second stop is the goal and returns",
            MissionReader.Read(tree)?.Steps is { Kind: StepGoalKind.Stop, StopNumber: 2, StopCount: 2, Return: true } s2 && s2.BodyId == second.Id);
        Record(plan, ArrivalEventKind.Arrived, secondDestination, DestinationSituations.InSoi, 4);
        Record(plan, ArrivalEventKind.Changed, secondDestination, Orbiting, 5);
        ok &= Check("after the capture at the second stop the way home is the goal",
            MissionRoutes.DefaultRoute(MissionReader.Read(tree), home.Id) == new MissionRouteGoal(home.Id, RouteEnd.Orbit, false, true));
        Record(plan, ArrivalEventKind.Arrived, homeDestination, Orbiting, 6);
        ok &= Check("back in orbit of the home body the way home stays the goal",
            MissionReader.Read(tree)?.Steps is { Kind: StepGoalKind.WayHome });
        Record(plan, ArrivalEventKind.Changed, homeDestination, DestinationSituations.InSoi | DestinationSituations.Landed, 7);
        MissionSnapshot? landed = MissionReader.Read(tree);
        ok &= Check("the landing at home completes the plan", landed is { Completed: true } && MissionRoutes.DefaultRoute(landed, home.Id) == null);
        if (!ok)
            HarnessLog.Line($"{Tag} two stops after the arrivals: [{MissionCoreTest.Describe(plan)}]");
        return ok;
    }

    private static void Record(VehicleMissionPlan plan, ArrivalEventKind kind, Destination destination, DestinationSituations situations, double time)
    {
        var arrival = new ArrivalEvent(kind, destination, situations, time);
        VehicleMissionProgress.RecordStep(plan, in arrival);
    }

    private static RouteEnd EndOf(RouteArrival arrival)
    {
        return arrival switch
        {
            RouteArrival.Land => RouteEnd.Surface,
            RouteArrival.Flyby => RouteEnd.Flyby,
            _ => RouteEnd.Orbit,
        };
    }

    // The documented order: a landing takes the surface, else the low orbit, else the intercept;
    // a flyby the intercept, else the low orbit; an orbit the low orbit, else the intercept.
    private static StateNode? ExpectedNode(VisualTree tree, string bodyId, RouteEnd end)
    {
        StateKind[] order = end switch
        {
            RouteEnd.Surface => new[] { StateKind.Surface, StateKind.LowOrbit, StateKind.Intercept },
            RouteEnd.Flyby => new[] { StateKind.Intercept, StateKind.LowOrbit },
            _ => new[] { StateKind.LowOrbit, StateKind.Intercept },
        };
        foreach (StateKind kind in order)
        {
            if (tree.FindBodyNode(bodyId, kind) is { } node)
                return node;
        }
        return null;
    }

    private static bool Check(string what, bool pass)
    {
        HarnessLog.Line($"{Tag} TEST {what} => {TestSupport.Verdict(pass)}");
        return pass;
    }
}
