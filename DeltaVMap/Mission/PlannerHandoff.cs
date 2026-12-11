using System;
using DeltaVMap.Core;
using KSA;

namespace DeltaVMap.Mission;

internal enum HandoffAction : byte { Replace, AddStop, TogglePlanner }

// What the mission block offers for the selected route. Refusal says why no stock plan can take
// the route, or why the plan cannot start where the vessel is now, and refuses both writes.
// ReplaceRefusal says why REPLACE MISSION cannot take it while ADD AS STOP can. StartId is the
// start body the write gives the plan: where the vessel is now when FromHere is set, else the
// plan's own start. HomeId is the plan's home (VehicleMissionSteps.FindHome), the system's home
// body without a plan.
internal readonly record struct HandoffOffer(
    string? Refusal,
    string? ReplaceRefusal,
    bool CanReplace,
    bool CanAddStop,
    bool FromHere,
    bool InEditor,
    string? StartId,
    string? HomeId);

// One hand-off the panel asked for. Plan holds the quick-plan fields of REPLACE MISSION; ADD AS
// STOP reads its body and arrival.
internal readonly record struct HandoffRequest(HandoffAction Action, MissionHost Host, MissionWrite Plan, bool FromHere);

// Hands a route to the stock Mission Planner. REPLACE MISSION writes it as the quick plan
// (VehicleMissionSteps.WriteQuickPlan), as the planner's quick plan choices do; ADD AS STOP adds it as
// a visit before the trip home (VehicleMissionSteps.InsertDestination), as the planner's Add button
// does. In flight a new plan or a plan that starts on the ground first starts where the vessel is
// now, as the planner's "From here" start does (VehicleMissionPlannerWindow.ChangeStart). Every write
// sits between VehicleMissionPicker.BeginEdit and EndEdit, which make it one step of the editor's
// undo history, and opens the planner after it.
internal static class PlannerHandoff
{
    private const string LeavingText = "THE VESSEL IS LEAVING THIS BODY, PLAN FROM HERE ONCE IT IS AROUND THE NEXT ONE";
    private const string NotInOrbitText = "THE VESSEL'S ORBIT DIPS INTO THE AIR OR THE GROUND, PLAN FROM HERE ONCE IT IS IN A STABLE ORBIT OR LANDED";

    // Why no stock mission can name target, or null when one can. The accepted set is the one
    // VehicleMissionPicker.DrawBodyList lists below the root of the plan's home and in the other
    // systems: every star except that root, and every other body on a bound orbit; never a
    // barycenter, a root that is no star, or a vessel.
    internal static string? RefusalFor(Astronomical target, IParentBody? home)
    {
        switch (target)
        {
            case Vehicle:
                return "A VESSEL CANNOT BE A MISSION DESTINATION";
            case StellarBody:
                return home != null && ReferenceEquals(target, RootOf(home)) ? "STOCK MISSIONS CANNOT TARGET THE HOME STAR" : null;
            case Celestial celestial:
                if (celestial.Orbit == null)
                    return "STOCK MISSIONS CANNOT TARGET THIS BODY";
                return celestial.Orbit.IsBound() ? null : "STOCK MISSIONS CANNOT TARGET A BODY ON AN OPEN ORBIT";
            default:
                return "STOCK MISSIONS CANNOT TARGET A BARYCENTER, PICK ONE OF ITS STARS";
        }
    }

    // Why REPLACE MISSION cannot write the quick plan to target from start with the start situation
    // situation (PlannerHandoffRules.ReplaceRefusal), or null when it can.
    internal static string? ReplaceRefusalFor(Astronomical target, RouteEnd end, IParentBody? start, VehicleMissionStartSituation situation,
        IParentBody? home)
    {
        return PlannerHandoffRules.ReplaceRefusal(
            home != null && ReferenceEquals(target, home),
            start == null || ReferenceEquals(start, home),
            start != null && ReferenceEquals(target, start),
            situation == VehicleMissionStartSituation.Arriving,
            end);
    }

    // The top of body's parent chain, as VehicleMissionPicker.FindRoot walks it.
    private static IParentBody RootOf(IParentBody body)
    {
        while (body is IOrbiter orbiter && orbiter.Parent is { } parent)
            body = parent;
        return body;
    }

    // What the panel offers for a route to target that ends at end. It only reads the plan and the
    // vessel's orbit.
    internal static HandoffOffer Offer(in MissionHost host, Astronomical target, RouteEnd end)
    {
        VehicleMissionPlan? plan = host.Tree.VehicleMission;
        bool hasPlan = plan != null;
        bool edited = plan?.Edited ?? false;
        bool startsOnGround = plan?.Start is null or { Situation: VehicleMissionStartSituation.Landed };
        bool fromHere = PlannerHandoffRules.StartsFromHere(!host.InEditor, hasPlan, startsOnGround, edited);

        IParentBody? start;
        VehicleMissionStartSituation situation;
        if (fromHere)
        {
            if (host.Vehicle is not { } vehicle)
                return new HandoffOffer("NO VESSEL TO PLAN FROM", null, false, false, true, host.InEditor, null, null);
            VehicleMissionFix fix = VehicleMissionStarts.ReadFix(vehicle, Universe.GetElapsedTime());
            VehicleMissionSnapshot snapshot = VehicleMissionStarts.Classify(in fix);
            string? notHere = snapshot.Status switch
            {
                VehicleMissionSnapshotStatus.Leaving => LeavingText,
                VehicleMissionSnapshotStatus.NotInOrbit => NotInOrbitText,
                _ => null,
            };
            if (notHere != null)
                return new HandoffOffer(notHere, null, false, false, true, host.InEditor, null, null);
            start = fix.Body;
            situation = snapshot.Situation;
        }
        else
        {
            start = MissionReader.StartBody(host.Tree);
            // The situation VehicleMissionSteps.WriteQuickPlan reads for the plan's start.
            situation = plan?.Start?.Situation ?? VehicleMissionStartSituation.Landed;
        }

        // The home the write plans with, which a start from here keeps (VehicleMissionStarts.PlanFromHere).
        IParentBody? home = plan != null ? VehicleMissionSteps.FindHome(plan) : MissionReader.HomeBody();
        bool goesSomewhere = plan != null && (plan.Steps.Count > 0 || plan.Custom || plan.Destination != VehicleMissionDestination.None);
        return new HandoffOffer(
            RefusalFor(target, home),
            ReplaceRefusalFor(target, end, start, situation, home),
            PlannerHandoffRules.CanReplace(hasPlan, edited),
            PlannerHandoffRules.CanAddStop(hasPlan, goesSomewhere),
            fromHere,
            host.InEditor,
            start?.Id,
            home?.Id);
    }

    // Runs a hand-off: the plan write, then the planner window. True when it wrote the plan.
    internal static bool Run(in HandoffRequest request)
    {
        if (request.Action == HandoffAction.TogglePlanner)
        {
            TogglePlanner();
            return false;
        }
        bool written = Write(in request);
        if (written)
            OpenPlanner();
        return written;
    }

    // The plan write of REPLACE MISSION or ADD AS STOP, without the window. False when it wrote
    // nothing.
    internal static bool Write(in HandoffRequest request)
    {
        PartTree tree = request.Host.Tree;
        bool editing = false;
        try
        {
            VehicleMissionPlan plan = tree.VehicleMission ?? new VehicleMissionPlan();
            // VehicleMissionPlannerWindow plans a craft without a plan from the system's home body,
            // which FindHome gives for a plan without a home too.
            IParentBody? home = VehicleMissionSteps.FindHome(plan);
            if (home == null)
                return false;

            VehicleMissionStart? start = null;
            if (request.FromHere)
            {
                if (request.Host.Vehicle is not { } vehicle)
                    return false;
                VehicleMissionFix fix = VehicleMissionStarts.ReadFix(vehicle, Universe.GetElapsedTime());
                VehicleMissionSnapshot snapshot = VehicleMissionStarts.Classify(in fix);
                if (snapshot.Status != VehicleMissionSnapshotStatus.Taken)
                    return false;
                start = VehicleMissionStarts.ToStart(in fix, snapshot.Situation);
            }

            VehicleMissionPicker.BeginEdit(tree);
            editing = true;
            if (request.Action == HandoffAction.Replace)
                WriteReplace(plan, home, start, in request);
            else
                WriteStop(plan, home, start, request.Plan);
            tree.VehicleMission = plan;
            return true;
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("mission-handoff",
                $"[DvMap] Mission Planner hand-off ({request.Action}) of '{request.Plan.BodyId}' ({(request.Host.InEditor ? "editor" : "flight")}) failed: {ex}");
            return false;
        }
        finally
        {
            if (editing)
                VehicleMissionPicker.EndEdit(tree);
        }
    }

    private static void WriteReplace(VehicleMissionPlan plan, IParentBody home, VehicleMissionStart? start, in HandoffRequest request)
    {
        MissionWrite write = request.Plan;
        plan.Destination = write.Destination == MissionGoal.LowOrbit ? VehicleMissionDestination.LowOrbit : VehicleMissionDestination.Body;
        plan.BodyId = write.BodyId;
        plan.Arrival = MissionReader.ToGame(write.Arrival);
        plan.Trip = write.Return ? VehicleMissionTrip.Return : VehicleMissionTrip.OneWay;
        if (write.CruiseSpeedC is double c)
            plan.CruiseSpeedC = c;
        plan.Custom = false;
        if (start != null)
        {
            // Also clears the recorded progress and writes the quick plan from the new start.
            VehicleMissionStarts.PlanFromHere(plan, start, home);
            return;
        }
        // In flight the recorded progress belongs to the old destination, so it goes, as the
        // transfer planner's UPDATE MISSION (VehicleMissionTransfer.Retarget) clears it. The editor
        // keeps it, as the stock mission picker does.
        if (!request.Host.InEditor)
        {
            plan.ArrivedAt = null;
            plan.LeftAt = null;
            plan.ReturnedAt = null;
        }
        VehicleMissionSteps.WriteQuickPlan(plan, home);
    }

    private static void WriteStop(VehicleMissionPlan plan, IParentBody home, VehicleMissionStart? start, MissionWrite write)
    {
        // A start from here is offered only for a plan that is not Edited, so it drops no hand edit.
        if (start != null)
            VehicleMissionStarts.PlanFromHere(plan, start, home);
        VehicleMissionSteps.InsertDestination(plan, home, write.BodyId, MissionReader.ToGame(write.Arrival));
    }

    internal static bool PlannerOpen()
    {
        try
        {
            return VehicleMissionPlannerWindow.IsOpen;
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("mission-planner-state", $"[DvMap] Mission Planner state read failed: {ex}");
            return false;
        }
    }

    private static void OpenPlanner()
    {
        try
        {
            VehicleMissionPlannerWindow.Open();
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("mission-planner-open", $"[DvMap] Mission Planner open failed: {ex}");
        }
    }

    private static void TogglePlanner()
    {
        try
        {
            if (VehicleMissionPlannerWindow.IsOpen)
                VehicleMissionPlannerWindow.Toggle();
            else
                VehicleMissionPlannerWindow.Open();
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("mission-planner-toggle", $"[DvMap] Mission Planner toggle failed: {ex}");
        }
    }
}
