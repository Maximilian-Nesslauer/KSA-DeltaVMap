using DeltaVMap.Core;
using DeltaVMap.Mission;
using DeltaVMap.Model;
using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace DeltaVMap.HarnessTests;

// Locks the mission adapters against stock. The mission enums are mirrored by member order and the
// plan limits by value, so a reordered or retuned game type fails here first. With a vessel save it
// checks the hand-off to the stock Mission Planner in flight: REPLACE MISSION and ADD AS STOP write
// the steps stock's own WriteQuickPlan, PlanFromHere and InsertDestination write on a copy, an
// Edited plan keeps its steps and its start, and a new plan starts where the vessel is. It also
// checks the probe power against stock's PowerForecast.
public sealed class MissionCoreTest : IHarnessTest
{
    private const string Tag = "[dvmap-mission-core]";
    private const double Day = 86400.0;

    public string Name => "dvmap-mission-core";

    public int Run(HeadlessSession session)
    {
        bool ok = true;
        CelestialSystem system = session.System;
        try
        {
            ok &= CheckEnumsAndConstants();
            if (system.HomeBody is not Astronomical home)
            {
                HarnessLog.Line($"{Tag} FAIL: the loaded system has no home body.");
                return 1;
            }
            ok &= RunWithVehicle(system, home);
        }
        catch (Exception ex)
        {
            HarnessLog.Line($"{Tag} FAIL: {ex}");
            ok = false;
        }

        HarnessLog.Line($"{Tag} {TestSupport.Verdict(ok)}");
        return ok ? 0 : 1;
    }

    private static bool CheckEnumsAndConstants()
    {
        bool ok = true;
        ok &= Check("MissionGoal follows VehicleMissionDestination", SameOrder<VehicleMissionDestination, MissionGoal>(null));
        ok &= Check("RouteArrival follows VehicleMissionArrival", SameOrder<VehicleMissionArrival, RouteArrival>(null));
        ok &= Check("MissionStepKind follows VehicleMissionStepKind", SameOrder<VehicleMissionStepKind, MissionStepKind>(null));
        ok &= Check("ProbeState follows ProbeCorePower", SameOrder<ProbeCorePower, ProbeState>(("NoProbeCore", "None")));
        ok &= Check("DrainKind follows PowerDrain", SameOrder<PowerDrain, DrainKind>(null));
        ok &= Check("the plan limits equal VehicleMissionPlan's",
            MissionRoutes.MinCruiseSpeedC == VehicleMissionPlan.MIN_CRUISE_SPEED_C
            && MissionRoutes.MaxCruiseSpeedC == VehicleMissionPlan.MAX_CRUISE_SPEED_C);
        return ok;
    }

    // Both enums have the same names (one rename allowed) at the same values.
    private static bool SameOrder<TStock, TOurs>((string Stock, string Ours)? rename)
        where TStock : struct, Enum
        where TOurs : struct, Enum
    {
        string[] stock = Enum.GetNames<TStock>();
        string[] ours = Enum.GetNames<TOurs>();
        if (stock.Length != ours.Length)
            return false;
        foreach (string name in stock)
        {
            string mapped = rename is { } r && r.Stock == name ? r.Ours : name;
            if (!Enum.TryParse(mapped, out TOurs value))
                return false;
            if (Convert.ToInt64(value) != Convert.ToInt64(Enum.Parse<TStock>(name)))
                return false;
        }
        return true;
    }

    private static bool RunWithVehicle(CelestialSystem system, Astronomical home)
    {
        string? saveId = Environment.GetEnvironmentVariable(TestSupport.VehicleEnvVar);
        if (string.IsNullOrEmpty(saveId))
        {
            HarnessLog.Line($"{Tag} SKIP vehicle checks: {TestSupport.VehicleEnvVar} not set.");
            return true;
        }

        HashSet<string> preexisting = TestSupport.CollectVehicleIds(system);
        bool ok = true;
        try
        {
            IParentBody parent = (IParentBody)home;
            Orbit orbit = VehicleSpawner.CircularCci(parent, home.MeanRadius + 500_000.0, Universe.GetElapsedTime());
            Vehicle vehicle = VehicleSpawner.SpawnFromSave(saveId, system, parent, "DvMapMissionCoreTest", orbit);
            Program.ControlledVehicle = vehicle;
            // Stands in for Program.PrepareFrame, which this headless run has no frame loop for.
            PartTree.FlushDirtyDerived();
            ProbePower.Reset();

            ok &= CheckHandoff(vehicle, home);
            ok &= CheckProbePower(vehicle);
        }
        finally
        {
            Program.ControlledVehicle = null;
            ProbePower.Reset();
            TestSupport.DespawnNewVehicles(system, preexisting);
        }
        return ok;
    }

    // The hand-off in flight on the spawned vessel in a low orbit of the home body. The original plan
    // is put back.
    private static bool CheckHandoff(Vehicle vehicle, Astronomical home)
    {
        PartTree tree = vehicle.Parts;
        VehicleMissionPlan? original = tree.VehicleMission?.Clone();
        var targets = new List<Astronomical>();
        foreach (Astronomical body in PickerBodies((IParentBody)home))
        {
            if (!VehicleMissionTiming.IsInterstellar((IParentBody)home, (IParentBody)body) && ChainIsBound((IParentBody)body))
                targets.Add(body);
            if (targets.Count == 2)
                break;
        }
        if (targets.Count < 2)
        {
            HarnessLog.Line($"{Tag} SKIP hand-off: stock lists fewer than two bodies in the home system.");
            return true;
        }
        Astronomical first = targets[0];
        Astronomical second = targets[1];
        IParentBody homeBody = (IParentBody)home;

        bool ok = true;
        try
        {
            MissionHost host = MissionReader.ResolveHost() ?? new MissionHost(tree, vehicle, false);
            ok &= Check("the controlled vessel is the flight host", !host.InEditor && ReferenceEquals(host.Tree, tree));
            const VehicleMissionStartSituation Landed = VehicleMissionStartSituation.Landed;
            const VehicleMissionStartSituation Orbiting = VehicleMissionStartSituation.Orbiting;
            const VehicleMissionStartSituation Arriving = VehicleMissionStartSituation.Arriving;
            ok &= Check("a stock mission accepts the target and REPLACE MISSION the start body in low orbit",
                PlannerHandoff.RefusalFor(first, homeBody) == null && PlannerHandoff.RefusalFor(home, homeBody) == null
                && PlannerHandoff.ReplaceRefusalFor(first, RouteEnd.Surface, homeBody, Landed, homeBody) == null
                && PlannerHandoff.ReplaceRefusalFor(home, RouteEnd.Orbit, homeBody, Landed, homeBody) == null);
            ok &= Check("REPLACE MISSION refuses a landing or a flyby at the home start body",
                PlannerHandoff.ReplaceRefusalFor(home, RouteEnd.Surface, homeBody, Landed, homeBody) != null
                && PlannerHandoff.ReplaceRefusalFor(home, RouteEnd.Flyby, homeBody, Arriving, homeBody) != null);
            IParentBody away = (IParentBody)first;
            ok &= Check("REPLACE MISSION from away takes its start body, a flyby there only while arriving, and refuses home",
                PlannerHandoff.ReplaceRefusalFor(first, RouteEnd.Surface, away, Orbiting, homeBody) == null
                && PlannerHandoff.ReplaceRefusalFor(first, RouteEnd.Flyby, away, Orbiting, homeBody) != null
                && PlannerHandoff.ReplaceRefusalFor(first, RouteEnd.Flyby, away, Arriving, homeBody) == null
                && PlannerHandoff.ReplaceRefusalFor(home, RouteEnd.Orbit, away, Orbiting, homeBody) != null
                && MissionRoutes.PlanFor(first.Id, first.Id, home.Id, RouteEnd.Surface, true, false, double.NaN).Destination == MissionGoal.Body);
            VehicleMissionPlan arriving = QuickPlan(first.Id, VehicleMissionArrival.Flyby, VehicleMissionTrip.Return);
            arriving.Start = new VehicleMissionStart { Body = first.Id, Situation = Arriving };
            VehicleMissionSteps.WriteQuickPlan(arriving, homeBody);
            HarnessLog.Line($"{Tag} a quick plan to fly by the start body while arriving: [{Describe(arriving)}].");
            ok &= Check("stock's quick plan flies by the start body while arriving there",
                arriving.Steps.Exists(step => step.Kind == VehicleMissionStepKind.Flyby && step.Body == first.Id));
            tree.VehicleMission = QuickPlan(first.Id, VehicleMissionArrival.Land, VehicleMissionTrip.Return);
            tree.VehicleMission.Start = new VehicleMissionStart
            {
                Body = first.Id,
                Situation = VehicleMissionStartSituation.Orbiting,
                Periapsis = away.MeanRadius + VehicleMissionSteps.LowOrbitAltitude(away),
            };
            VehicleMissionSteps.WriteQuickPlan(tree.VehicleMission, homeBody);
            HarnessLog.Line($"{Tag} a quick plan to the start body away from home: [{Describe(tree.VehicleMission)}].");
            ok &= Check("a quick plan to the start body away from home reads as a landing there",
                MissionReader.Read(tree)?.Steps is { Kind: StepGoalKind.Stop, End: RouteEnd.Surface, Return: true } s0 && s0.BodyId == first.Id);
            ok &= Check("the home body read is the system's", ReferenceEquals(MissionReader.HomeBody(), home));
            tree.VehicleMission = null;
            ok &= Check("without a plan the start body is the system's home body", ReferenceEquals(MissionReader.StartBody(tree), home));
            tree.VehicleMission = new VehicleMissionPlan { Home = first.Id };
            ok &= Check("the start body is the plan's home, as stock VehicleMissionSteps.FindStartId gives it",
                ReferenceEquals(MissionReader.StartBody(tree), first)
                && VehicleMissionSteps.FindStartId(tree.VehicleMission, (IParentBody)first) == first.Id);

            // A new plan starts where the vessel is now.
            tree.VehicleMission = null;
            HandoffOffer offer = PlannerHandoff.Offer(in host, first, RouteEnd.Orbit);
            VehicleMissionFix fix = VehicleMissionStarts.ReadFix(vehicle, Universe.GetElapsedTime());
            VehicleMissionSnapshot here = VehicleMissionStarts.Classify(in fix);
            HarnessLog.Line($"{Tag} the vessel classifies as {here.Status} {here.Situation} around '{fix.Body.Id}'.");
            if (here.Status != VehicleMissionSnapshotStatus.Taken)
            {
                ok &= Check("a vessel stock cannot plan from refuses the hand-off", offer.Refusal != null && offer.FromHere);
                HarnessLog.Line($"{Tag} SKIP hand-off writes: stock cannot plan from where the vessel is.");
                return ok;
            }
            ok &= Check("a new plan in flight is offered REPLACE MISSION from here, not ADD AS STOP",
                offer is { Refusal: null, CanReplace: true, CanAddStop: false, FromHere: true } && offer.StartId == fix.Body.Id);

            MissionWrite replace = MissionRoutes.PlanFor(first.Id, offer.StartId, offer.HomeId, RouteEnd.Orbit, true, false, double.NaN);
            ok &= Check("REPLACE MISSION writes a new plan",
                PlannerHandoff.Write(new HandoffRequest(HandoffAction.Replace, host, replace, offer.FromHere)));
            VehicleMissionPlan? written = tree.VehicleMission;
            if (written?.Start is not { } start)
                return Check("REPLACE MISSION from here sets the start", false);
            ok &= Check("REPLACE MISSION from here starts in orbit of the vessel's body",
                start.Body == fix.Body.Id && start.Situation == VehicleMissionStartSituation.Orbiting && !written.Edited);
            VehicleMissionPlan expected = QuickPlan(first.Id, VehicleMissionArrival.Orbit, VehicleMissionTrip.Return);
            VehicleMissionStarts.PlanFromHere(expected, start.Clone(), VehicleMissionSteps.FindHome(expected)!);
            ok &= Check("REPLACE MISSION from here writes the steps of stock's PlanFromHere", SameSteps(written, expected));
            ok &= Check("the plan reads back as its next stop",
                MissionRoutes.DefaultRoute(MissionReader.Read(tree), MissionReader.HomeBodyId()) == new MissionRouteGoal(first.Id, RouteEnd.Orbit, true, false));

            // A plan that starts in orbit keeps its start, and REPLACE MISSION writes the quick plan.
            written.ArrivedAt = new UniverseTime(Day);
            offer = PlannerHandoff.Offer(in host, second, RouteEnd.Surface);
            ok &= Check("a plain plan in orbit is offered both buttons with its own start",
                offer is { Refusal: null, CanReplace: true, CanAddStop: true, FromHere: false });
            VehicleMissionPlan copy = written.Clone();
            copy.Destination = VehicleMissionDestination.Body;
            copy.BodyId = second.Id;
            copy.Arrival = VehicleMissionArrival.Land;
            copy.Trip = VehicleMissionTrip.OneWay;
            VehicleMissionSteps.WriteQuickPlan(copy, VehicleMissionSteps.FindHome(copy)!);
            ok &= Check("REPLACE MISSION over a plan in orbit writes",
                PlannerHandoff.Write(new HandoffRequest(HandoffAction.Replace, host,
                    MissionRoutes.PlanFor(second.Id, offer.StartId, offer.HomeId, RouteEnd.Surface, false, false, double.NaN), offer.FromHere)));
            ok &= Check("REPLACE MISSION writes the steps of stock's WriteQuickPlan and keeps the start",
                SameSteps(tree.VehicleMission!, copy) && tree.VehicleMission!.Start?.Body == start.Body);
            ok &= Check("REPLACE MISSION in flight clears the recorded progress", !tree.VehicleMission!.ArrivedAt.HasValue);

            // ADD AS STOP inserts the stop before the trip home, as stock's InsertDestination does.
            tree.VehicleMission = QuickPlan(first.Id, VehicleMissionArrival.Orbit, VehicleMissionTrip.Return);
            tree.VehicleMission.Start = start.Clone();
            VehicleMissionSteps.WriteQuickPlan(tree.VehicleMission, VehicleMissionSteps.FindHome(tree.VehicleMission)!);
            copy = tree.VehicleMission.Clone();
            VehicleMissionSteps.InsertDestination(copy, VehicleMissionSteps.FindHome(copy)!, second.Id, VehicleMissionArrival.Orbit);
            offer = PlannerHandoff.Offer(in host, second, RouteEnd.Orbit);
            ok &= Check("ADD AS STOP writes",
                PlannerHandoff.Write(new HandoffRequest(HandoffAction.AddStop, host, MissionRoutes.StopFor(second.Id, RouteEnd.Orbit), offer.FromHere)));
            ok &= Check("ADD AS STOP writes the steps of stock's InsertDestination and marks the plan Edited",
                SameSteps(tree.VehicleMission, copy) && tree.VehicleMission.Edited);
            MissionSnapshot? twoStops = MissionReader.Read(tree);
            ok &= Check("a plan with two stops reads back as its first stop of two",
                twoStops?.Steps is { Kind: StepGoalKind.Stop, StopNumber: 1, StopCount: 2, Return: false } s && s.BodyId == first.Id);

            // An Edited plan that starts on the ground keeps its start and its steps.
            VehicleMissionPlan edited = tree.VehicleMission.Clone();
            edited.Start = null;
            edited.Steps.Insert(0, new VehicleMissionStep(VehicleMissionStepKind.Launch, home.Id));
            tree.VehicleMission = edited;
            offer = PlannerHandoff.Offer(in host, second, RouteEnd.Flyby);
            ok &= Check("an Edited plan is offered ADD AS STOP only, without a start from here",
                offer is { Refusal: null, CanReplace: false, CanAddStop: true, FromHere: false });
            copy = edited.Clone();
            VehicleMissionSteps.InsertDestination(copy, VehicleMissionSteps.FindHome(copy)!, second.Id, VehicleMissionArrival.Flyby);
            ok &= Check("ADD AS STOP on an Edited plan writes",
                PlannerHandoff.Write(new HandoffRequest(HandoffAction.AddStop, host, MissionRoutes.StopFor(second.Id, RouteEnd.Flyby), offer.FromHere)));
            ok &= Check("ADD AS STOP keeps the steps and the start of an Edited plan",
                SameSteps(tree.VehicleMission, copy) && tree.VehicleMission.Start == null);

            // The planner's Add row lists the home body, so ADD AS STOP takes it from a plan that
            // starts away from home, where REPLACE MISSION refuses it.
            tree.VehicleMission = QuickPlan(second.Id, VehicleMissionArrival.Orbit, VehicleMissionTrip.Return);
            tree.VehicleMission.Start = new VehicleMissionStart
            {
                Body = first.Id,
                Situation = Orbiting,
                Periapsis = away.MeanRadius + VehicleMissionSteps.LowOrbitAltitude(away),
            };
            VehicleMissionSteps.WriteQuickPlan(tree.VehicleMission, VehicleMissionSteps.FindHome(tree.VehicleMission)!);
            offer = PlannerHandoff.Offer(in host, home, RouteEnd.Surface);
            ok &= Check("a plan that starts away from home is offered ADD AS STOP of the home body, not REPLACE MISSION",
                offer is { Refusal: null, CanAddStop: true, FromHere: false } && offer.ReplaceRefusal != null);
            copy = tree.VehicleMission.Clone();
            VehicleMissionSteps.InsertDestination(copy, VehicleMissionSteps.FindHome(copy)!, home.Id, VehicleMissionArrival.Land);
            ok &= Check("ADD AS STOP of the home body writes",
                PlannerHandoff.Write(new HandoffRequest(HandoffAction.AddStop, host, MissionRoutes.StopFor(home.Id, RouteEnd.Surface), offer.FromHere)));
            ok &= Check("ADD AS STOP of the home body writes the steps of stock's InsertDestination",
                SameSteps(tree.VehicleMission, copy) && tree.VehicleMission.Edited);
        }
        finally
        {
            tree.VehicleMission = original;
        }
        return ok;
    }

    private static VehicleMissionPlan QuickPlan(string bodyId, VehicleMissionArrival arrival, VehicleMissionTrip trip)
    {
        return new VehicleMissionPlan
        {
            Destination = VehicleMissionDestination.Body,
            BodyId = bodyId,
            Arrival = arrival,
            Trip = trip,
        };
    }

    private static bool SameSteps(VehicleMissionPlan actual, VehicleMissionPlan expected)
    {
        bool same = actual.Steps.Count == expected.Steps.Count;
        for (int i = 0; same && i < actual.Steps.Count; i++)
        {
            VehicleMissionStep a = actual.Steps[i];
            VehicleMissionStep e = expected.Steps[i];
            same = a.Kind == e.Kind && a.Body == e.Body && a.Aerobrake == e.Aerobrake;
        }
        if (!same)
            HarnessLog.Line($"{Tag} steps differ: ours [{Describe(actual)}], stock [{Describe(expected)}]");
        return same;
    }

    internal static string Describe(VehicleMissionPlan plan)
    {
        var parts = new List<string>(plan.Steps.Count);
        foreach (VehicleMissionStep step in plan.Steps)
            parts.Add($"{step.Kind} {step.Body}{(step.DoneAt.HasValue ? " done" : "")}");
        return string.Join(", ", parts);
    }

    // With one circuit the whole-vessel balance is stock's per-circuit forecast of the probe core.
    private static bool CheckProbePower(Vehicle vehicle)
    {
        PartTree tree = vehicle.Parts;
        Part? core = FindProbeCorePart(tree);
        if (core == null)
        {
            HarnessLog.Line($"{Tag} SKIP probe power: the vessel has no probe core with a power switch.");
            return true;
        }
        if (tree.ElectricalCircuits.CircuitCount != 1)
        {
            HarnessLog.Line($"{Tag} SKIP probe power: the vessel has {tree.ElectricalCircuits.CircuitCount} circuits.");
            return true;
        }

        ProbeReading ours = ProbePower.Compute(tree);
        if (ours.State != ProbeState.Powered)
        {
            HarnessLog.Line($"{Tag} SKIP probe power: the probe core is {ours.State}.");
            return true;
        }

        PowerForecast stock = PowerForecast.Compute(tree, core);
        double stockRemaining = stock.Remaining.IsEndOfTime() ? double.PositiveInfinity : stock.Remaining.Seconds();
        HarnessLog.Line(FormattableString.Invariant(
            $"{Tag} probe power: ours {ours.Drain} {ours.RemainingSeconds:F1} s, stock {stock.Drain} {stockRemaining:F1} s"));
        bool sameRemaining = double.IsPositiveInfinity(ours.RemainingSeconds) && double.IsPositiveInfinity(stockRemaining)
            || Math.Abs(ours.RemainingSeconds - stockRemaining) <= 1e-3 * Math.Max(1.0, Math.Abs(stockRemaining));
        bool ok = Check("probe power drains as stock forecasts", (byte)ours.Drain == (byte)stock.Drain && sameRemaining);

        ProbePower.Reset();
        ok &= Check("a probe power read gives the uncached reading", ProbePower.Read(vehicle) == ours);
        return ok;
    }

    private static Part? FindProbeCorePart(PartTree tree)
    {
        tree.EnsureHabitatZones();
        foreach (Control control in tree.Modules.Get<Control>())
        {
            if (HabitatZone.FindZone(tree, control.Parent) != null)
                continue;
            foreach (PowerConsumer consumer in control.Parent.Modules.Get<PowerConsumer>())
            {
                if (consumer.PowerSwitch)
                    return consumer.Parent.FullPart;
            }
        }
        return null;
    }

    // The bodies VehicleMissionPicker.DrawDestinationOptions lists: under each parent of the home root,
    // every star and every body on a bound orbit other than the home body, then the root star of
    // every other system with its children (or the children of a root that is no star).
    internal static List<Astronomical> PickerBodies(IParentBody home)
    {
        var list = new List<Astronomical>();
        IParentBody homeRoot = home;
        while (homeRoot is IOrbiter orbiter && orbiter.Parent != null)
            homeRoot = orbiter.Parent;
        AddChildren(list, homeRoot, home);
        foreach (IIndependentRoot root in Universe.Roots)
        {
            if (root == homeRoot)
                continue;
            if (root.IsStar() && root is Astronomical star)
                list.Add(star);
            AddChildren(list, root, home);
        }
        return list;
    }

    private static void AddChildren(List<Astronomical> list, IParentBody parent, IParentBody home)
    {
        foreach (IOrbiter child in parent.Children)
        {
            if (child is not IParentBody body || child is Vehicle)
                continue;
            if (child is StellarBody || (child is Celestial celestial && !ReferenceEquals(celestial, home) && celestial.Orbit.IsBound()))
                list.Add((Astronomical)child);
            if (body.HasChildren())
                AddChildren(list, body, home);
        }
    }

    private static bool ChainIsBound(IParentBody body)
    {
        for (IParentBody? b = body; b is IOrbiter orbiter; b = orbiter.Parent)
        {
            if (orbiter.Orbit == null || !orbiter.Orbit.IsBound())
                return false;
        }
        return true;
    }

    private static bool Check(string what, bool pass)
    {
        HarnessLog.Line($"{Tag} TEST {what} => {TestSupport.Verdict(pass)}");
        return pass;
    }
}
