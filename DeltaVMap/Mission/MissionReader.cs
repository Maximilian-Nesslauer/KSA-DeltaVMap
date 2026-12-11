using System;
using System.Collections.Generic;
using DeltaVMap.Core;
using KSA;

namespace DeltaVMap.Mission;

// The craft whose mission the map reads: the controlled vessel in flight, else the craft in the
// vehicle editor. Vehicle is null in the editor.
internal readonly record struct MissionHost(PartTree Tree, Vehicle? Vehicle, bool InEditor);

// Reads the mission plan of a craft (PartTree.VehicleMission) into a snapshot free of game types.
internal static class MissionReader
{
    // The craft of the staged delta-v readout, so the mission and the delta-v bar describe one
    // craft.
    internal static MissionHost? ResolveHost()
    {
        PartTree? tree = ControlledCraft.ResolveTree(out Vehicle? vehicle);
        return tree != null ? new MissionHost(tree, vehicle, vehicle == null) : null;
    }

    // The step views of the plan being read. The reader runs on the main thread only.
    private static readonly List<MissionStepView> _steps = new();

    // Null when the craft has no mission plan. A plan with steps is read from its steps; a plan
    // without steps, which stock fills only when it plans with it (VehicleMissionPlan.EnsureSteps),
    // is read from its quick fields. The read calls no stock method that writes into the plan.
    internal static MissionSnapshot? Read(PartTree tree)
    {
        try
        {
            VehicleMissionPlan? mission = tree.VehicleMission;
            if (mission == null)
                return null;

            MissionGoal destination = mission.Destination switch
            {
                VehicleMissionDestination.LowOrbit => MissionGoal.LowOrbit,
                VehicleMissionDestination.Body => MissionGoal.Body,
                _ => MissionGoal.None,
            };
            IParentBody? home = VehicleMissionSteps.FindHome(mission);
            // Stock plans a LOW ORBIT mission as an orbit (VehicleMissionSteps.WriteQuickPlan ignores
            // the arrival then) and keeps the arrival the plan had before, which can be a flyby or a
            // landing elsewhere.
            var snapshot = new MissionSnapshot(
                destination,
                mission.BodyId ?? "",
                destination == MissionGoal.LowOrbit ? RouteArrival.Orbit : ToRoute(mission.Arrival),
                mission.Trip == VehicleMissionTrip.Return,
                mission.CruiseSpeedC,
                mission.Custom,
                Arrived: false,
                Returned: mission.ReturnedAt.HasValue,
                // VehicleMissionSteps.FindReturn and FindHome only read the plan and the system.
                ReturnBodyId: VehicleMissionSteps.FindReturn(mission)?.Id,
                LowOrbitBodyId: mission.Start?.Body is { Length: > 0 } start ? start : home?.Id,
                Edited: mission.Edited);

            if (mission.Steps.Count > 0 && home != null)
                return WithSteps(snapshot, mission, home);

            // Stock records the arrival as soon as the destination is on the vessel's parent chain
            // (VehicleMissionProgress.Record), so a mission to a body that encloses the plan's home,
            // such as the home star, counts as arrived at launch. Routing ignores such an arrival.
            bool arrived = mission.ArrivedAt.HasValue;
            if (arrived && home != null)
                arrived = VehicleMissionProgress.FindRelation(home, mission.BodyId ?? "") == VehicleMissionBodyRelation.Outside;
            return snapshot with { Arrived = arrived };
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("mission-read-plan", $"[DvMap] Mission read failed: {ex}");
            return null;
        }
    }

    private static MissionSnapshot WithSteps(in MissionSnapshot snapshot, VehicleMissionPlan mission, IParentBody home)
    {
        _steps.Clear();
        try
        {
            List<VehicleMissionStep> steps = mission.Steps;
            for (int i = 0; i < steps.Count; i++)
            {
                VehicleMissionStep step = steps[i];
                _steps.Add(new MissionStepView((MissionStepKind)(byte)step.Kind, step.Body ?? "", step.DoneAt.HasValue, step.Aerobrake));
            }
            string startId = VehicleMissionSteps.FindStartId(mission, home);
            string returnId = VehicleMissionSteps.FindReturnId(mission, home);
            return snapshot with
            {
                Steps = MissionSteps.NextGoal(_steps, startId, returnId),
                StepsHash = MissionSteps.Hash(_steps, mission.Edited),
                DoneSteps = MissionSteps.CountDone(_steps),
            };
        }
        finally
        {
            // The static list must not keep a plan's strings alive after the read.
            _steps.Clear();
        }
    }

    internal static IParentBody? HomeBody() => Universe.CurrentSystem?.HomeBody;

    // The body a stock LOW ORBIT mission of tree's plan orbits and the body the stock mission picker
    // hides among the destinations: the plan's start (VehicleMissionSteps.FindStartId), else the
    // plan's home (FindHome, which the editor's launch window sets to the launch body), else the
    // system's home body when the craft has no plan.
    internal static IParentBody? StartBody(PartTree? tree)
    {
        if (tree?.VehicleMission is not { } plan)
            return HomeBody();
        IParentBody? home = VehicleMissionSteps.FindHome(plan);
        if (home == null)
            return null;
        return VehicleMissionSteps.FindInSystem(VehicleMissionSteps.FindStartId(plan, home)) ?? home;
    }

    internal static string? HomeBodyId() => HomeBody()?.Id;

    internal static RouteArrival ToRoute(VehicleMissionArrival arrival)
    {
        return arrival switch
        {
            VehicleMissionArrival.Flyby => RouteArrival.Flyby,
            VehicleMissionArrival.Land => RouteArrival.Land,
            _ => RouteArrival.Orbit,
        };
    }

    internal static VehicleMissionArrival ToGame(RouteArrival arrival)
    {
        return arrival switch
        {
            RouteArrival.Flyby => VehicleMissionArrival.Flyby,
            RouteArrival.Land => VehicleMissionArrival.Land,
            _ => VehicleMissionArrival.Orbit,
        };
    }
}
