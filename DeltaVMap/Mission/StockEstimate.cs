using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DeltaVMap.Core;
using DeltaVMap.Dv;
using DeltaVMap.Route;
using KSA;

namespace DeltaVMap.Mission;

// Where a route starts, in the starts a stock mission plan has: on the surface (the plan's
// Launch step), in a circular orbit, or where the controlled vessel is now (the planner's "From
// here, now").
internal enum EstimateStart : byte { Surface, Orbit, Vessel }

// The selected route in the terms of a stock mission plan. OriginRadius is the orbit radius of an
// Orbit start. CruiseSpeedC is read only for a route between two star systems. Steps are the steps
// of the route itself (RouteSummary.Steps); without them the plan is the quick plan of the planner.
internal readonly record struct EstimateRoute(
    Astronomical Origin,
    EstimateStart Start,
    double OriginRadius,
    Astronomical Target,
    RouteArrival Arrival,
    bool ReturnTrip,
    double CruiseSpeedC,
    IReadOnlyList<RouteStop>? Steps = null);

// The stock Mission Planner's delta-v for a route with the craft's own stages
// (VehicleMissionDeltaV.Compute). The inputs are built as VehicleMissionPlannerWindow.UpdateDeltaV
// builds them. The stages come from the planner pass of SequencePerformanceList
// (RecomputePlannerIfPending), which runs every sequence at its vacuum rating and rates it again at
// each pressure the plan meets (the launch and the propulsive landings in air), so this is not the
// staged readout of StagedDv, which runs each sequence at its VAC or ATM toggle.
//
// Compute writes the quick plan's steps into a plan that has none (VehicleMissionPlan.EnsureSteps),
// so the route is computed on a plan of its own and a craft's plan only ever on a Clone.
//
// The planner pass runs on a private SequencePerformanceList, never the craft's shared one, and it
// calls PartTree.EnsureDerived like the staged readout, so a flight read waits behind DerivedGate
// for the same reason (see StagedDv). Get runs on the draw path and recomputes only when the route
// changes, or at most once per interval when the staged state of the craft (StagedDv.Revision) or
// the class of a vessel start moves, as the staged state does throughout a burn.
internal static class StockEstimate
{
    private const double RecomputeIntervalSeconds = 1.0;

    // VesselStart is how stock classifies the vessel for a route from the vessel and default
    // otherwise. It is part of the key because it changes on a coast without a burn, for example
    // from arriving to leaving after the periapsis of an open orbit (VehicleMissionStarts.Classify).
    private readonly record struct CacheKey(
        EstimateRoute Route,
        object Tree,
        bool InEditor,
        double LaunchLatitude,
        int MarginPercent,
        int Revision,
        VehicleMissionSnapshot VesselStart);

    private static object? _analyzerTree;
    private static SequencePerformanceList? _analyzer;
    private static readonly List<float> _pressures = new(4);
    private static VehicleMissionStage[] _stages = Array.Empty<VehicleMissionStage>();
    private static int _stageCount;
    private static float[] _ratingPressures = Array.Empty<float>();
    private static VehicleMissionStageRating[] _ratings = Array.Empty<VehicleMissionStageRating>();
    private static VehicleMissionDeltaVInputs _inputs;
    private static readonly VehicleMissionDeltaVResult _result = new();

    private static CacheKey? _key;
    private static long _computedAt;
    private static StockEstimateFigure? _figure;

    // The stages and pressure ratings of the last Compute, as the planner window passes them.
    internal static VehicleMissionStageSet LastStageSet()
    {
        return new VehicleMissionStageSet(_stages.AsSpan(0, _stageCount), _ratingPressures,
            _ratings.AsSpan(0, _stageCount * _ratingPressures.Length));
    }

    internal static VehicleMissionDeltaVInputs LastInputs => _inputs;

    // The estimate of route for the craft of the staged readout, null when there is none or stock
    // cannot plan the route.
    internal static StockEstimateFigure? Get(in EstimateRoute route)
    {
        try
        {
            PartTree? tree = ControlledCraft.ResolveTree(out Vehicle? vehicle);
            if (tree == null || tree.Count == 0)
            {
                _key = null;
                _figure = null;
                return null;
            }

            VehicleEditor? editor = Program.Editor;
            double latitude = editor != null && route.Origin is IParentBody origin ? editor.FindLaunchLatitude(origin).Value() : 0.0;
            VehicleMissionSnapshot vesselStart = route.Start == EstimateStart.Vessel && vehicle != null
                ? VehicleMissionStarts.Classify(VehicleMissionStarts.ReadFix(vehicle, Universe.GetElapsedTime()))
                : default;
            var key = new CacheKey(route, tree, editor != null, latitude,
                GameSettings.Current.Simulation.VehicleMissionDeltaVMargin, StagedDv.Revision, vesselStart);
            if (_key == key)
                return _figure;

            long now = Stopwatch.GetTimestamp();
            bool sameRoute = _key is { } last && last.Route == route && ReferenceEquals(last.Tree, tree)
                && last.InEditor == key.InEditor;
            if (sameRoute && Stopwatch.GetElapsedTime(_computedAt, now).TotalSeconds < RecomputeIntervalSeconds)
                return _figure;

            // Pending work clears at the next PrepareFrame. A new route shows no line for that
            // frame rather than the figure of the route before.
            if (editor == null && DerivedGate.HasPending(tree, StagedDv.RecomputeInputs))
                return sameRoute ? _figure : null;

            // The key moves before the compute, so a route that fails is tried again only when
            // something changes.
            _key = key;
            _computedAt = now;
            _figure = null;
            if (BuildPlan(in route, vehicle) is { } plan && Compute(tree, plan, (IParentBody)route.Origin, _result)
                && double.IsFinite(_result.Needed) && double.IsFinite(_result.Short))
            {
                _figure = FigureOf(plan.Edited ? route.Steps : null, plan, _result);
            }
            return _figure;
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("stock-estimate", ex, static e => $"[DvMap] Mission Planner estimate failed: {e}");
            _figure = null;
            return null;
        }
    }

    // A scratch plan for route, null when stock cannot plan it: a flyby of the start body from a
    // start that is not Arriving, because VehicleMissionSteps.WriteQuickPlan writes the Flyby there
    // only for an Arriving start, a route between two star systems without a cruise speed, or a
    // vessel start that the planner refuses ("From here, now" while leaving or below a stable orbit).
    internal static VehicleMissionPlan? BuildPlan(in EstimateRoute route, Vehicle? vehicle)
    {
        if (route.Origin is not IParentBody from || route.Target is not IParentBody to)
            return null;
        bool sameBody = ReferenceEquals(from, to);
        bool startFlyby = sameBody && route.Arrival == RouteArrival.Flyby;
        if (startFlyby && route.Start != EstimateStart.Vessel)
            return null;

        // A route that ends in orbit of its own start body is the stock LOW ORBIT mission.
        bool lowOrbit = sameBody && route.Arrival == RouteArrival.Orbit;
        var plan = new VehicleMissionPlan
        {
            Destination = lowOrbit ? VehicleMissionDestination.LowOrbit : VehicleMissionDestination.Body,
            BodyId = lowOrbit ? "" : to.Id,
            Arrival = MissionReader.ToGame(route.Arrival),
            Trip = route.ReturnTrip ? VehicleMissionTrip.Return : VehicleMissionTrip.OneWay,
            Home = from.Id,
        };
        if (VehicleMissionTiming.IsInterstellar(from, to))
        {
            if (!double.IsFinite(route.CruiseSpeedC))
                return null;
            plan.CruiseSpeedC = route.CruiseSpeedC;
        }

        switch (route.Start)
        {
            case EstimateStart.Orbit:
                plan.Start = new VehicleMissionStart
                {
                    Body = from.Id,
                    Situation = VehicleMissionStartSituation.Orbiting,
                    Periapsis = route.OriginRadius > 0.0
                        ? route.OriginRadius
                        : from.MeanRadius + VehicleMissionSteps.LowOrbitAltitude(from),
                    Eccentricity = 0.0,
                };
                break;
            case EstimateStart.Vessel:
                if (vehicle == null)
                    return null;
                VehicleMissionFix fix = VehicleMissionStarts.ReadFix(vehicle, Universe.GetElapsedTime());
                if (!ReferenceEquals(fix.Body, from))
                    return null;
                VehicleMissionSnapshot snapshot = VehicleMissionStarts.Classify(in fix);
                if (snapshot.Status != VehicleMissionSnapshotStatus.Taken
                    || (startFlyby && snapshot.Situation != VehicleMissionStartSituation.Arriving))
                    return null;
                plan.Start = VehicleMissionStarts.ToStart(in fix, snapshot.Situation);
                break;
        }
        if (route.Steps != null && StartsAsPlanned(plan, route.Steps))
            WriteSteps(plan, from, route.Steps);
        return plan;
    }

    // The steps belong to the state the vessel had when the route was built. A vessel that launched or
    // landed since then gets the quick plan until the route is built again.
    private static bool StartsAsPlanned(VehicleMissionPlan plan, IReadOnlyList<RouteStop> stops)
    {
        bool landed = plan.Start is not { } start || start.Situation == VehicleMissionStartSituation.Landed;
        return landed == (stops[0].Kind == VehicleMissionStepKind.Launch);
    }

    // The steps the route flies, with the aerobrakes the player chose. A vessel that arrives on an
    // open orbit is captured first, as in the planner's quick plan.
    private static void WriteSteps(VehicleMissionPlan plan, IParentBody from, IReadOnlyList<RouteStop> stops)
    {
        plan.Steps.Clear();
        if (CapturesFirst(plan))
            plan.Steps.Add(new VehicleMissionStep(VehicleMissionStepKind.Capture, from.Id));
        foreach (RouteStop stop in stops)
        {
            plan.Steps.Add(new VehicleMissionStep(stop.Kind, stop.Body.Id, stop.Aerobrake)
            {
                Altitude = stop.Altitude,
                DeltaV = stop.TypedDv,
            });
        }
        plan.Edited = true;
    }

    private static bool CapturesFirst(VehicleMissionPlan plan)
    {
        return plan.Start is { Situation: VehicleMissionStartSituation.Arriving };
    }

    // The walk's result step by step, in the order of stops. A step without a finite figure drops
    // the whole list, so the route never mixes in a broken number.
    private static StockEstimateFigure FigureOf(IReadOnlyList<RouteStop>? stops, VehicleMissionPlan plan, VehicleMissionDeltaVResult result)
    {
        var total = new StockEstimateFigure(result.Needed, result.Short);
        int offset = CapturesFirst(plan) ? 1 : 0;
        if (stops == null || result.Steps.Count != stops.Count + offset)
            return total;

        var steps = new StepFigure[stops.Count];
        var stages = new List<int>(4);
        for (int i = 0; i < steps.Length; i++)
        {
            VehicleMissionStepNeed need = result.Steps[i + offset];
            if (!double.IsFinite(need.DeltaV))
                return total;
            stages.Clear();
            foreach (VehicleMissionStageSpan span in result.Spans)
            {
                if (span.Step == i + offset && span.To > span.From && !stages.Contains(_stages[span.Stage].Number))
                    stages.Add(_stages[span.Stage].Number);
            }
            bool noEngines = need.Status == VehicleMissionDeltaVStatus.NoEngines;
            steps[i] = new StepFigure(noEngines ? double.NaN : need.DeltaV, StockEstimateMath.StageText(stages));
        }
        return total with { Steps = steps, StartCaptureDv = offset > 0 ? result.Steps[0].DeltaV : 0.0 };
    }

    // Stock's delta-v walk of plan for tree, with the inputs the planner window builds. plan gets
    // its steps written when it has none, so it must not be a craft's own plan. False when a step
    // names a body the current system does not hold.
    internal static bool Compute(PartTree tree, VehicleMissionPlan plan, IParentBody home, VehicleMissionDeltaVResult result)
    {
        plan.EnsureSteps(home);
        VehicleMissionDeltaV.CollectPressures(plan, VehicleMissionSteps.FindInSystem, _pressures);

        // The planner window tells flight from the editor by Program.Editor, as here.
        VehicleEditor? editor = Program.Editor;
        _stageCount = FillStages(tree, flight: editor == null);

        Radians latitude = editor != null
            ? editor.FindLaunchLatitude(home)
            : plan.Start is { Situation: VehicleMissionStartSituation.Landed } start ? start.Latitude : Radians.Zero;
        double marginScale = VehicleMissionStock.GetMarginScale(GameSettings.Current.Simulation.VehicleMissionDeltaVMargin);
        // ComputeBoundingBoxAsmb only reads the part bounds that the main thread caches
        // (Part.BoundingBoxVehicleAsmb), so it needs no derived data.
        var bounds = tree.ComputeBoundingBoxAsmb();
        double frontalArea = StockEstimateMath.FrontalArea(bounds.Min.Y, bounds.Max.Y, bounds.Min.Z, bounds.Max.Z);
        _inputs = new VehicleMissionDeltaVInputs(marginScale, latitude, frontalArea, plan.CruiseSpeedC);

        VehicleMissionDeltaV.Compute(plan, home, VehicleMissionSteps.FindInSystem, LastStageSet(), in _inputs, result);
        return result.UnknownAt < 0;
    }

    // The planner pass for the pressures in _pressures, then the stages and ratings as
    // VehicleMissionPlannerWindow.FillStages reads them. The planner window reads the result of
    // the pressures it requested the frame before; this requests and reads in one go, so the
    // ratings always belong to the plan computed.
    private static int FillStages(PartTree tree, bool flight)
    {
        if (!ReferenceEquals(_analyzerTree, tree) || _analyzer == null)
        {
            _analyzer = new SequencePerformanceList(tree);
            _analyzerTree = tree;
        }
        _analyzer.RequestPlannerPressures(CollectionsMarshal.AsSpan(_pressures), flight);
        _analyzer.RecomputePlannerIfPending(0L);

        // Stock double-buffers the planner result and rewrites this one two passes later, so
        // everything is copied out here.
        SequencePlannerResult planner = _analyzer.Planner;
        SequencePerformance[] sequences = planner.Sequences;
        ReadOnlySpan<Sequence> treeSequences = tree.SequenceList.Sequences;
        int count = Math.Min(sequences.Length, treeSequences.Length);

        float[] pressures = planner.Pressures;
        int pressureCount = pressures.Length;
        if (_ratingPressures.Length != pressureCount)
            _ratingPressures = new float[pressureCount];
        pressures.CopyTo(_ratingPressures, 0);
        if (_stages.Length < count)
            _stages = new VehicleMissionStage[count];
        if (_ratings.Length < count * pressureCount)
            _ratings = new VehicleMissionStageRating[count * pressureCount];

        SequencePressureRating[] ratings = planner.Ratings;
        for (int i = 0; i < count; i++)
        {
            ref readonly SequencePerformance sequence = ref sequences[i];
            _stages[i] = new VehicleMissionStage(treeSequences[i].Number, sequence.DeltaV, sequence.Thrust,
                sequence.WetMass, StockEstimateMath.ExhaustSpeed(sequence.Isp));

            int vacuumIndex = StockEstimateMath.VacuumRatingIndex(i, pressureCount);
            SequencePressureRating vacuum = vacuumIndex < ratings.Length ? ratings[vacuumIndex] : default;
            for (int j = 0; j < pressureCount; j++)
            {
                int index = StockEstimateMath.PressureRatingIndex(i, j, pressureCount);
                SequencePressureRating rated = index < ratings.Length ? ratings[index] : vacuum;
                _ratings[i * pressureCount + j] = new VehicleMissionStageRating(
                    StockEstimateMath.Share(rated.Thrust, vacuum.Thrust),
                    StockEstimateMath.Share(rated.ExhaustSpeed, vacuum.ExhaustSpeed));
            }
        }
        return count;
    }

    internal static void Reset()
    {
        _analyzerTree = null;
        _analyzer = null;
        _pressures.Clear();
        _stageCount = 0;
        _inputs = default;
        _result.Clear(0);
        _key = null;
        _computedAt = 0;
        _figure = null;
    }
}
