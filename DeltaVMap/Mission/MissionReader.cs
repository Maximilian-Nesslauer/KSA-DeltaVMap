using System;
using DeltaVMap.Core;
using HarmonyLib;
using KSA;

namespace DeltaVMap.Mission;

// The craft whose mission the map reads: the controlled vessel in flight, else the craft in the
// vehicle editor. Vehicle is null in the editor.
internal readonly record struct MissionHost(PartTree Tree, Vehicle? Vehicle, bool InEditor);

// Reads the mission plan of a craft (PartTree.VehicleMission) into a snapshot free of game types.
internal static class MissionReader
{
    private static readonly AccessTools.FieldRef<VehicleMissionPlan, UniverseTime?>? ReturnedAt = BindReturnedAt();

    private static AccessTools.FieldRef<VehicleMissionPlan, UniverseTime?>? BindReturnedAt()
    {
        // KSA 5901 does not report return completion.
        var field = AccessTools.DeclaredField(typeof(VehicleMissionPlan), nameof(VehicleMissionPlan.ReturnedAt));
        return field != null && field.FieldType == typeof(UniverseTime?) && !field.IsStatic
            ? AccessTools.FieldRefAccess<VehicleMissionPlan, UniverseTime?>(field)
            : null;
    }

    // The craft of the staged delta-v readout, so the mission and the delta-v bar describe one
    // craft.
    internal static MissionHost? ResolveHost()
    {
        PartTree? tree = ControlledCraft.ResolveTree(out Vehicle? vehicle);
        return tree != null ? new MissionHost(tree, vehicle, vehicle == null) : null;
    }

    // Null when the craft has no mission plan.
    internal static MissionSnapshot? Read(PartTree tree)
    {
        try
        {
            VehicleMissionPlan? mission = tree.VehicleMission;
            if (mission == null)
                return null;

            // Stock records the arrival as soon as the destination is on the vessel's parent chain
            // (VehicleMissionProgress.Record), so a mission to a body that encloses the home body, such
            // as the home star, counts as arrived at launch. Routing ignores such an arrival.
            bool arrived = mission.ArrivedAt.HasValue;
            if (arrived && Universe.CurrentSystem?.HomeBody is { } home)
                arrived = VehicleMissionProgress.FindRelation(home, mission.BodyId ?? "") == VehicleMissionBodyRelation.Outside;

            MissionGoal destination = mission.Destination switch
            {
                VehicleMissionDestination.LowOrbit => MissionGoal.LowOrbit,
                VehicleMissionDestination.Body => MissionGoal.Body,
                _ => MissionGoal.None,
            };
            // Stock times a LOW ORBIT mission as an orbit (VehicleMissionTiming.Compute) and keeps the
            // arrival the plan had before, which can be a flyby or a landing elsewhere.
            return new MissionSnapshot(
                destination,
                mission.BodyId ?? "",
                destination == MissionGoal.LowOrbit ? RouteArrival.Orbit : ToRoute(mission.Arrival),
                mission.Trip == VehicleMissionTrip.Return,
                mission.Stay.Seconds(),
                mission.CruiseSpeedC,
                mission.Custom,
                arrived,
                Returned: ReturnedAt != null && ReturnedAt(mission).HasValue);
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("mission-read-plan", $"[DvMap] Mission read failed: {ex}");
            return null;
        }
    }

    internal static IParentBody? HomeBody() => Universe.CurrentSystem?.HomeBody;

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
