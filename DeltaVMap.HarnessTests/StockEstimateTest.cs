using System.Reflection;
using DeltaVMap.Dv;
using DeltaVMap.Mission;
using HarmonyLib;
using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace DeltaVMap.HarnessTests;

// Locks the Mission Planner estimate against stock. Its figure must equal the planner window's own
// (VehicleMissionPlannerWindow.UpdateDeltaV, called through reflection on a Clone of the plan),
// which holds only while the mirrored inputs (FillStages, the pressure ratings, FindFrontalArea,
// the start latitude) still match the window's. The estimate must also equal
// VehicleMissionDeltaV.Compute on its own inputs, a route from the surface must give the quick
// plan's figure, and a flight read must wait for pending derived data. It logs, without a verdict,
// how far the pressure ratings move the figure, how far a route from the vessel's orbit lies from
// the plan's figure, and the map's surface-to-low-orbit cost next to stock's launch cost for the
// same craft.
public sealed class StockEstimateTest : IHarnessTest
{
    private const string Tag = "[dvmap-stock-estimate]";
    private const string DefaultSaveId = "Gemini7";
    private const double RelTolerance = 1e-6;

    public string Name => "dvmap-stock-estimate";

    public int Run(HeadlessSession session)
    {
        CelestialSystem system = session.System;
        if (system.HomeBody is not IParentBody home || home is not Astronomical homeBody)
        {
            HarnessLog.Line($"{Tag} FAIL: the loaded system has no home body.");
            return 1;
        }
        Astronomical? target = FindTarget(home);
        if (target == null)
        {
            HarnessLog.Line($"{Tag} FAIL: the home body has no moon or sibling to plan for.");
            return 1;
        }
        HarnessLog.Line($"{Tag} home '{homeBody.Id}', target '{target.Id}'");

        bool ok = true;
        var crafts = new List<(string Label, Func<Orbit, Vehicle> Spawn)>();
        if (DefaultVehicleSaves.FindSave(DefaultSaveId) is VehicleSave save)
        {
            crafts.Add((DefaultSaveId, orbit => VehicleSpawner.SpawnFromSaveData(save.VehicleSaveData, system, home,
                "DvMapStockEstimateTest", orbit, SpawnOptions.Default with { FillTanks = true })));
        }
        else
        {
            HarnessLog.Line($"{Tag} FAIL: the game has no default vehicle '{DefaultSaveId}'.");
            ok = false;
        }
        string? saveId = Environment.GetEnvironmentVariable(TestSupport.VehicleEnvVar);
        if (!string.IsNullOrEmpty(saveId))
            crafts.Add((saveId, orbit => VehicleSpawner.SpawnFromSave(saveId, system, home, "DvMapStockEstimateTestSave", orbit)));
        else
            HarnessLog.Line($"{Tag} SKIP the save vehicle: {TestSupport.VehicleEnvVar} not set.");

        foreach ((string label, Func<Orbit, Vehicle> spawn) in crafts)
            ok &= RunCraft(system, home, homeBody, target, label, spawn);

        HarnessLog.Line($"{Tag} {TestSupport.Verdict(ok)}");
        return ok ? 0 : 1;
    }

    private static bool RunCraft(CelestialSystem system, IParentBody home, Astronomical homeBody, Astronomical target,
        string label, Func<Orbit, Vehicle> spawn)
    {
        HashSet<string> preexisting = TestSupport.CollectVehicleIds(system);
        bool ok = true;
        try
        {
            Orbit orbit = VehicleSpawner.CircularCci(home, homeBody.MeanRadius + 500_000.0, Universe.GetElapsedTime());
            Vehicle vehicle = spawn(orbit);
            Program.ControlledVehicle = vehicle;
            // Stands in for Program.PrepareFrame, which this headless run has no frame loop for.
            PartTree.FlushDirtyDerived();
            StockEstimate.Reset();
            StagedDv.Reset();
            PartTree tree = vehicle.Parts;

            // A quick plan from the ground to the target and back meets air at the launch and at
            // the landing at home, so the pressure ratings take part.
            var reference = new VehicleMissionPlan
            {
                Destination = VehicleMissionDestination.Body,
                BodyId = target.Id,
                Arrival = VehicleMissionArrival.Land,
                Trip = VehicleMissionTrip.Return,
                Home = homeBody.Id,
            };
            ok &= CompareWithPlanner($"{label} quick plan to '{target.Id}'", tree, reference, home);
            if (tree.VehicleMission is { Destination: not VehicleMissionDestination.None } own
                && VehicleMissionSteps.FindHome(own) is { } ownHome)
            {
                ok &= CompareWithPlanner($"{label} own plan", tree, own.Clone(), ownHome);
            }
            else
            {
                HarnessLog.Line($"{Tag} SKIP the own plan of '{label}': the craft has none.");
            }

            ok &= CheckSameInputs(label, tree, reference, home);
            ok &= CheckSurfaceRoute(label, tree, vehicle, reference, homeBody, target, home);
            LogVesselRoute(label, tree, vehicle, reference, homeBody, target, home);
            LogLaunchCost(label, tree, homeBody, home);
            ok &= CheckWaitsForDerivedFlush(label, vehicle, homeBody, target);
        }
        catch (Exception ex)
        {
            HarnessLog.Line($"{Tag} FAIL '{label}': {ex}");
            ok = false;
        }
        finally
        {
            Program.ControlledVehicle = null;
            StockEstimate.Reset();
            StagedDv.Reset();
            TestSupport.DespawnNewVehicles(system, preexisting);
        }
        return ok;
    }

    // The planner window's own figure for plan: UpdateDeltaV requests the pressures of the plan
    // from the craft's shared list after it computed, so it runs once, the shared planner pass
    // runs, and it runs again with the ratings of those pressures.
    private static bool CompareWithPlanner(string what, PartTree tree, VehicleMissionPlan plan, IParentBody home)
    {
        MethodInfo? update = AccessTools.Method(typeof(VehicleMissionPlannerWindow), "UpdateDeltaV",
            new[] { typeof(PartTree), typeof(VehicleMissionPlan), typeof(IParentBody) });
        FieldInfo? deltaV = AccessTools.Field(typeof(VehicleMissionPlannerWindow), "_deltaV");
        if (update == null || deltaV == null || !update.IsStatic || !deltaV.IsStatic)
        {
            HarnessLog.Line($"{Tag} SKIP the planner comparison: VehicleMissionPlannerWindow.UpdateDeltaV or _deltaV not found.");
            return true;
        }

        VehicleMissionPlan stockPlan = plan.Clone();
        update.Invoke(null, new object[] { tree, stockPlan, home });
        tree.PerformanceSequences.RecomputePlannerIfPending(0L);
        update.Invoke(null, new object[] { tree, stockPlan, home });
        var stock = (VehicleMissionDeltaVResult)deltaV.GetValue(null)!;
        double stockNeeded = stock.Needed;
        double stockShort = stock.Short;
        string stockSteps = Describe(stock);

        var ours = new VehicleMissionDeltaVResult();
        bool computed = StockEstimate.Compute(tree, plan.Clone(), home, ours);
        HarnessLog.Line(FormattableString.Invariant(
            $"{Tag} {what}: estimate {ours.Needed:F1} m/s short {ours.Short:F1}, planner window {stockNeeded:F1} m/s short {stockShort:F1}, {StockEstimate.LastStageSet().Length} stages, {StockEstimate.LastStageSet().Pressures.Length} pressures"));
        bool same = computed && Near(ours.Needed, stockNeeded) && Near(ours.Short, stockShort);
        if (!same)
            HarnessLog.Line($"{Tag} steps: estimate {Describe(ours)} | planner window {stockSteps}");
        return Check($"{what}: the estimate equals the planner window's figure", same);
    }

    // The trivial seam: the estimate is VehicleMissionDeltaV.Compute on the inputs it built. The
    // same stages without their pressure ratings show how far the ratings move the figure.
    private static bool CheckSameInputs(string label, PartTree tree, VehicleMissionPlan reference, IParentBody home)
    {
        var ours = new VehicleMissionDeltaVResult();
        StockEstimate.Compute(tree, reference.Clone(), home, ours);
        VehicleMissionDeltaVInputs inputs = StockEstimate.LastInputs;

        var direct = new VehicleMissionDeltaVResult();
        VehicleMissionDeltaV.Compute(reference.Clone(), home, VehicleMissionSteps.FindInSystem, StockEstimate.LastStageSet(), in inputs, direct);
        bool ok = Check($"{label}: the estimate equals VehicleMissionDeltaV.Compute on its inputs",
            ours.Needed == direct.Needed && ours.Short == direct.Short);

        var vacuum = new VehicleMissionDeltaVResult();
        VehicleMissionDeltaV.Compute(reference.Clone(), home, VehicleMissionSteps.FindInSystem,
            new VehicleMissionStageSet(StockEstimate.LastStageSet().Stages), in inputs, vacuum);
        HarnessLog.Line(FormattableString.Invariant(
            $"{Tag} {label}: without pressure ratings {vacuum.Needed:F1} m/s short {vacuum.Short:F1}, with them {ours.Needed:F1} m/s short {ours.Short:F1} (needed {vacuum.Needed - ours.Needed:+0.0;-0.0} m/s, short {vacuum.Short - ours.Short:+0.0;-0.0} m/s)"));
        return ok;
    }

    // A route from the surface of the home body is the quick plan launched from there.
    private static bool CheckSurfaceRoute(string label, PartTree tree, Vehicle vehicle, VehicleMissionPlan reference,
        Astronomical homeBody, Astronomical target, IParentBody home)
    {
        var route = new EstimateRoute(homeBody, EstimateStart.Surface, 0.0, target, RouteArrival.Land, true, double.NaN);
        if (StockEstimate.BuildPlan(in route, vehicle) is not { } plan)
            return Check($"{label}: a surface route has a plan", false);
        var fromRoute = new VehicleMissionDeltaVResult();
        var fromPlan = new VehicleMissionDeltaVResult();
        StockEstimate.Compute(tree, plan, home, fromRoute);
        StockEstimate.Compute(tree, reference.Clone(), home, fromPlan);
        return Check(FormattableString.Invariant(
                $"{label}: the surface route gives the quick plan's figure ({fromRoute.Needed:F1} vs {fromPlan.Needed:F1} m/s)"),
            Near(fromRoute.Needed, fromPlan.Needed) && Near(fromRoute.Short, fromPlan.Short));
    }

    // Information only: the same trip from where the vessel is (its 500 km orbit), as the map
    // offers it in flight.
    private static void LogVesselRoute(string label, PartTree tree, Vehicle vehicle, VehicleMissionPlan reference,
        Astronomical homeBody, Astronomical target, IParentBody home)
    {
        var route = new EstimateRoute(homeBody, EstimateStart.Vessel, 0.0, target, RouteArrival.Land, true, double.NaN);
        if (StockEstimate.BuildPlan(in route, vehicle) is not { } plan)
        {
            HarnessLog.Line($"{Tag} {label}: no plan from the vessel's orbit.");
            return;
        }
        var fromVessel = new VehicleMissionDeltaVResult();
        var fromGround = new VehicleMissionDeltaVResult();
        StockEstimate.Compute(tree, plan, home, fromVessel);
        StockEstimate.Compute(tree, reference.Clone(), home, fromGround);
        HarnessLog.Line(FormattableString.Invariant(
            $"{Tag} {label}: route from the vessel's orbit {fromVessel.Needed:F1} m/s short {fromVessel.Short:F1}, the plan from the ground {fromGround.Needed:F1} m/s short {fromGround.Short:F1} (difference {fromVessel.Needed - fromGround.Needed:+0.0;-0.0} m/s)"));
    }

    // Information only: the map prices the surface-to-low-orbit edge the same for every craft,
    // while stock adds the gravity and drag losses of this craft's first stage.
    private static void LogLaunchCost(string label, PartTree tree, Astronomical homeBody, IParentBody home)
    {
        BodyLadder ladder = OrbitalStates.BuildLadder(home);
        AscentDv map = OrbitalStates.ComputeAscent(ladder);

        var lowOrbit = new VehicleMissionPlan
        {
            Destination = VehicleMissionDestination.LowOrbit,
            Trip = VehicleMissionTrip.OneWay,
            Home = homeBody.Id,
        };
        var result = new VehicleMissionDeltaVResult();
        StockEstimate.Compute(tree, lowOrbit, home, result);
        double planned = result.Steps.Count > 0 ? result.Steps[0].DeltaV : double.NaN;

        double orbitRadius = home.MeanRadius + VehicleMissionSteps.LowOrbitAltitude(home);
        VehicleMissionStageSet stages = StockEstimate.LastStageSet();
        VehicleMissionLiftoff liftoff = default;
        for (int i = 0; i < stages.Length; i++)
        {
            VehicleMissionStage stage = stages.Stages[i];
            if (stage.DeltaV > 0.0 && stage.Thrust > 0.0 && stage.ExhaustSpeed > 0.0)
            {
                liftoff = new VehicleMissionLiftoff(stage.Thrust, stage.WetMass, stage.ExhaustSpeed);
                break;
            }
        }
        VehicleMissionLaunchCost launch = VehicleMissionDeltaV.ComputeLaunch(home, orbitRadius, Radians.Zero, in liftoff,
            StockEstimate.LastInputs.FrontalArea, landing: false);
        HarnessLog.Line(FormattableString.Invariant(
            $"{Tag} {label}: surface to low orbit of '{homeBody.Id}': map {map.Effective:F1} m/s (vacuum {map.Vacuum:F1}, orbit {ladder.LowOrbitRadius - home.MeanRadius:F0} m up), stock ComputeLaunch {launch.Total:F1} m/s at vacuum thrust (orbital {launch.Orbital:F1}, altitude {launch.Altitude:F1}, rotation {launch.Rotation:F1}, gravity {launch.Gravity:F1}, drag {launch.Drag:F1}, orbit {orbitRadius - home.MeanRadius:F0} m up), Launch step with ratings {planned:F1} m/s"));
    }

    // A flight read must not rebuild pending derived data, because a solver batch may be running
    // on the same tree. FlushDirtyDerived is the step Program.PrepareFrame runs before the draw.
    private static bool CheckWaitsForDerivedFlush(string label, Vehicle vehicle, Astronomical homeBody, Astronomical target)
    {
        var route = new EstimateRoute(homeBody, EstimateStart.Surface, 0.0, target, RouteArrival.Orbit, false, double.NaN);
        StockEstimate.Reset();
        vehicle.Parts.MarkDerivedDirty(DerivedData.Sequences);
        bool waited = StockEstimate.Get(in route) == null;
        PartTree.FlushDirtyDerived();
        bool read = StockEstimate.Get(in route) is { Needed: > 0.0 };
        return Check($"{label}: a flight estimate waits for the derived-data flush", waited && read);
    }

    // A moon of the home body, else another planet around the home body's parent, whose orbits
    // are bound.
    private static Astronomical? FindTarget(IParentBody home)
    {
        foreach (IOrbiter child in home.Children)
        {
            if (child is Astronomical body and IParentBody && child.Orbit != null && child.Orbit.IsBound())
                return body;
        }
        if (home is IOrbiter { Parent: { } parent })
        {
            foreach (IOrbiter sibling in parent.Children)
            {
                if (sibling is Astronomical body and IParentBody && !ReferenceEquals(sibling, home)
                    && sibling.Orbit != null && sibling.Orbit.IsBound())
                    return body;
            }
        }
        return null;
    }

    private static string Describe(VehicleMissionDeltaVResult result)
    {
        var parts = new List<string>(result.Steps.Count);
        foreach (VehicleMissionStepNeed step in result.Steps)
            parts.Add(FormattableString.Invariant($"{step.Status} {step.DeltaV:F1}/{step.WithMargin:F1}"));
        return string.Join(", ", parts);
    }

    private static bool Near(double a, double b)
    {
        return Math.Abs(a - b) <= RelTolerance * Math.Max(1.0, Math.Abs(b));
    }

    private static bool Check(string what, bool pass)
    {
        HarnessLog.Line($"{Tag} TEST {what} => {TestSupport.Verdict(pass)}");
        return pass;
    }
}
