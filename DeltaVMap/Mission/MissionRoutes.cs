using System;
using System.Collections.Generic;

namespace DeltaVMap.Mission;

// The member order of KSA.VehicleMissionDestination.
internal enum MissionGoal : byte { None, LowOrbit, Body }

// The member order of KSA.VehicleMissionArrival.
internal enum RouteArrival : byte { Flyby, Orbit, Land }

// What the target node of a route is: an orbit, the surface, or a flyby (intercept) state.
internal enum RouteEnd : byte { Orbit, Surface, Flyby }

// The member order of KSA.VehicleMissionStepKind.
internal enum MissionStepKind : byte { Launch, Transfer, Capture, Land, Stay, Flyby, Custom }

// One step of a stock mission plan (KSA.VehicleMissionStep), free of game types. Done is true when
// stock has recorded the step as finished (VehicleMissionStep.DoneAt).
internal readonly record struct MissionStepView(MissionStepKind Kind, string BodyId, bool Done);

internal enum StepGoalKind : byte { None, Stop, WayHome, LowOrbit, Completed }

// What the steps of a plan ask for next. A Stop is a visit to a body other than the trip home,
// numbered from 1 among StopCount stops. Return is true when the trip home follows the stop or the
// low orbit directly.
internal readonly record struct MissionStepGoal(
    StepGoalKind Kind,
    string BodyId,
    RouteEnd End,
    bool Return,
    int StopNumber = 0,
    int StopCount = 0);

// A vessel's mission plan, free of game types. Arrived is true only when the arrival counts for
// routing (MissionReader leaves out an arrival at a body that encloses the home body). ReturnBodyId
// is where the trip home goes and LowOrbitBodyId the body a LOW ORBIT mission orbits, as the stock
// plan names them; null means the system's home body. Steps is the goal the plan's steps ask for,
// null when the plan has no steps yet, and then the quick fields decide. StepsHash identifies the
// steps (their count, kinds and bodies, and Edited) and DoneSteps counts the finished ones.
internal readonly record struct MissionSnapshot(
    MissionGoal Destination,
    string BodyId,
    RouteArrival Arrival,
    bool Return,
    double CruiseSpeedC,
    bool Custom,
    bool Arrived,
    bool Returned = false,
    string? ReturnBodyId = null,
    string? LowOrbitBodyId = null,
    bool Edited = false,
    MissionStepGoal? Steps = null,
    int? StepsHash = null,
    int DoneSteps = 0)
{
    public bool Completed => Steps is { } s
        ? s.Kind == StepGoalKind.Completed
        : Destination == MissionGoal.Body && !Custom && Return && Returned;
}

// The route a mission asks for. WayHome marks the trip back to the home body after the arrival.
internal readonly record struct MissionRouteGoal(string BodyId, RouteEnd End, bool Return, bool WayHome);

// What decides whether the map applies the mission route again. Tree compares by reference,
// because PartTree does not override Equals, so another craft is always another key.
internal readonly record struct MissionKey(
    object? Tree,
    MissionGoal Destination,
    string BodyId,
    RouteArrival Arrival,
    bool Return,
    bool Custom,
    bool Arrived,
    bool Completed,
    string ReturnBodyId = "",
    string LowOrbitBodyId = "",
    int? StepsHash = null,
    int DoneSteps = 0,
    bool Edited = false);

// The quick-plan fields REPLACE MISSION writes into a stock mission plan, normalized by
// MissionRoutes.PlanFor. CruiseSpeedC is null for an in-system route and for an interstellar route
// without a known cruise speed, which leaves the plan's cruise speed alone.
internal readonly record struct MissionWrite(
    MissionGoal Destination,
    string BodyId,
    RouteArrival Arrival,
    bool Return,
    double? CruiseSpeedC);

// The goal of a plan from its steps. FindHomeTrip mirrors stock's VehicleMissionSteps.FindHomeTrip,
// which a harness test checks against stock.
internal static class MissionSteps
{
    // The index of the Transfer that is the trip home, or -1: the last Transfer when it goes to the
    // return body, unless it is the only Transfer and the plan starts at the return body.
    public static int FindHomeTrip(IReadOnlyList<MissionStepView> steps, string returnId, string startId)
    {
        int transfers = 0;
        int last = -1;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].Kind == MissionStepKind.Transfer)
            {
                transfers++;
                last = i;
            }
        }
        if (last < 0 || !string.Equals(steps[last].BodyId, returnId, StringComparison.Ordinal))
            return -1;
        if (transfers <= 1 && string.Equals(startId, returnId, StringComparison.Ordinal))
            return -1;
        return last;
    }

    // The next goal of a plan. The steps before the first Transfer are the start. A landing or a
    // flyby at the start body there is a visit of the start body, which a quick plan to the start
    // body writes (VehicleMissionSteps.WriteQuickPlan adds no Transfer then), and it is the first
    // stop. Without such a visit, an unfinished Stay at the start body is the LOW ORBIT goal, but
    // only when no outbound Transfer follows, because stock marks a parking Stay finished only
    // with the next step that finishes (VehicleMissionProgress.RecordStep), which for a parking
    // Stay is the Transfer when the vessel reaches the next body. After the start each Transfer
    // opens a visit that runs to the next Transfer, and the first visit with an unfinished
    // Transfer, Capture, Land or Flyby is the goal, because a Stay or a Launch does not reach a
    // body. That visit is the way home when it is the trip home. When every visit is finished, a
    // plan that ended with its landing at the return body is completed, and otherwise its last
    // stop stays the goal, as a one-way mission keeps its destination. A plan with neither, such
    // as a Custom plan, has no goal.
    public static MissionStepGoal NextGoal(IReadOnlyList<MissionStepView> steps, string startId, string returnId)
    {
        int homeTrip = FindHomeTrip(steps, returnId, startId);
        int firstTransfer = FindVisitEnd(steps, -1);
        int startArrival = FindStartArrival(steps, firstTransfer, startId, returnId);
        int stopCount = startArrival >= 0 ? 1 : 0;
        for (int i = firstTransfer; i < steps.Count; i = FindVisitEnd(steps, i))
        {
            if (i != homeTrip)
                stopCount++;
        }

        int stop = 0;
        MissionStepGoal lastStop = default;
        if (startArrival >= 0)
        {
            stop = 1;
            RouteEnd startEnd = steps[startArrival].Kind == MissionStepKind.Land ? RouteEnd.Surface : RouteEnd.Flyby;
            lastStop = new MissionStepGoal(StepGoalKind.Stop, startId, startEnd, firstTransfer == homeTrip, stop, stopCount);
            if (!steps[startArrival].Done)
                return lastStop;
        }
        else if (firstTransfer == homeTrip || firstTransfer == steps.Count)
        {
            for (int i = 0; i < firstTransfer; i++)
            {
                MissionStepView step = steps[i];
                if (step.Kind == MissionStepKind.Stay && !step.Done && string.Equals(step.BodyId, startId, StringComparison.Ordinal))
                    return new MissionStepGoal(StepGoalKind.LowOrbit, startId, RouteEnd.Orbit, ReturnsAfter(steps, i, homeTrip, returnId), 0, stopCount);
            }
        }

        for (int t = firstTransfer; t < steps.Count; t = FindVisitEnd(steps, t))
        {
            int end = FindVisitEnd(steps, t);
            if (t == homeTrip)
            {
                if (HasOpenArrival(steps, t, end))
                    return new MissionStepGoal(StepGoalKind.WayHome, steps[t].BodyId, RouteEnd.Orbit, false, 0, stopCount);
                continue;
            }
            stop++;
            lastStop = new MissionStepGoal(StepGoalKind.Stop, steps[t].BodyId, EndOfVisit(steps, t, end), end == homeTrip, stop, stopCount);
            if (HasOpenArrival(steps, t, end))
                return lastStop;
        }

        if (steps.Count > 0 && steps[^1] is { Kind: MissionStepKind.Land, Done: true } last
            && string.Equals(last.BodyId, returnId, StringComparison.Ordinal))
        {
            return new MissionStepGoal(StepGoalKind.Completed, returnId, RouteEnd.Surface, false, 0, stopCount);
        }
        return lastStop;
    }

    // The index of the landing or flyby at the start body among the steps before the first
    // Transfer, or -1. The landing at the return body that ends a plan without a Transfer is the
    // landing home of a LOW ORBIT mission, not a visit.
    private static int FindStartArrival(IReadOnlyList<MissionStepView> steps, int firstTransfer, string startId, string returnId)
    {
        for (int i = 0; i < firstTransfer; i++)
        {
            MissionStepView step = steps[i];
            if (step.Kind is not (MissionStepKind.Land or MissionStepKind.Flyby)
                || !string.Equals(step.BodyId, startId, StringComparison.Ordinal))
            {
                continue;
            }
            bool landingHome = step.Kind == MissionStepKind.Land && firstTransfer == steps.Count && i == steps.Count - 1
                && string.Equals(step.BodyId, returnId, StringComparison.Ordinal);
            if (!landingHome)
                return i;
        }
        return -1;
    }

    // Identifies the steps of a plan by their count, kinds and bodies, and the plan's Edited flag,
    // so a change in the stock Mission Planner gives another value. The finished flags are left
    // out, because progress is not a change of the plan.
    public static int Hash(IReadOnlyList<MissionStepView> steps, bool edited)
    {
        var hash = new HashCode();
        hash.Add(steps.Count);
        hash.Add(edited);
        for (int i = 0; i < steps.Count; i++)
        {
            hash.Add(steps[i].Kind);
            hash.Add(steps[i].BodyId, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    public static int CountDone(IReadOnlyList<MissionStepView> steps)
    {
        int done = 0;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].Done)
                done++;
        }
        return done;
    }

    // The index of the next Transfer after row, or the step count, as stock's
    // VehicleMissionSteps.FindVisitEnd gives it.
    private static int FindVisitEnd(IReadOnlyList<MissionStepView> steps, int row)
    {
        int i = row + 1;
        while (i < steps.Count && steps[i].Kind != MissionStepKind.Transfer)
            i++;
        return i;
    }

    private static bool HasOpenArrival(IReadOnlyList<MissionStepView> steps, int from, int to)
    {
        for (int i = from; i < to; i++)
        {
            MissionStepView step = steps[i];
            if (step.Done)
                continue;
            if (step.Kind is MissionStepKind.Transfer or MissionStepKind.Capture or MissionStepKind.Land or MissionStepKind.Flyby)
                return true;
        }
        return false;
    }

    // A visit with a landing ends on the surface, one with a flyby at the intercept, and any other
    // in orbit.
    private static RouteEnd EndOfVisit(IReadOnlyList<MissionStepView> steps, int transfer, int end)
    {
        bool flyby = false;
        for (int i = transfer + 1; i < end; i++)
        {
            if (steps[i].Kind == MissionStepKind.Land)
                return RouteEnd.Surface;
            flyby |= steps[i].Kind == MissionStepKind.Flyby;
        }
        return flyby ? RouteEnd.Flyby : RouteEnd.Orbit;
    }

    // Whether the vessel goes home right after the step at index: the next Transfer is the trip
    // home, or the next landing is at the return body.
    private static bool ReturnsAfter(IReadOnlyList<MissionStepView> steps, int index, int homeTrip, string returnId)
    {
        for (int i = index + 1; i < steps.Count; i++)
        {
            if (steps[i].Kind == MissionStepKind.Transfer)
                return i == homeTrip;
            if (steps[i].Kind == MissionStepKind.Land)
                return string.Equals(steps[i].BodyId, returnId, StringComparison.Ordinal);
        }
        return false;
    }
}

// The rules of the hand-off of a route to the stock Mission Planner, free of game types.
internal static class PlannerHandoffRules
{
    // REPLACE MISSION writes the quick plan (VehicleMissionSteps.WriteQuickPlan), which drops the
    // steps the player changed by hand, so it is offered only for a plan that is not Edited.
    public static bool CanReplace(bool hasPlan, bool edited) => !hasPlan || !edited;

    // ADD AS STOP inserts a visit before the trip home of a plan that already goes somewhere.
    public static bool CanAddStop(bool hasPlan, bool planGoesSomewhere) => hasPlan && planGoesSomewhere;

    // Why REPLACE MISSION cannot write the quick plan to a target with this relation to the plan's
    // start and home, or null when it can. startIsHome is also true for a plan without a start.
    // The quick picker hides the home (VehicleMissionPicker.DrawDestinationOptions), so the home is
    // only the LOW ORBIT mission, and only while the plan starts there, because LOW ORBIT stays at
    // the start body. VehicleMissionSteps.WriteQuickPlan writes no Transfer to the start body and
    // writes the Flyby there only for an Arriving start, so a flyby of the start body from the
    // ground or from orbit has no step. ADD AS STOP has none of these limits, because the planner's
    // Add row lists every body with the home (VehicleMissionPlannerWindow.DrawAddBody) and
    // VehicleMissionSteps.InsertDestination writes a Transfer and the arrival for any body.
    public static string? ReplaceRefusal(bool targetIsHome, bool startIsHome, bool targetIsStart, bool startArriving, RouteEnd end)
    {
        if (targetIsHome)
        {
            if (!startIsHome)
                return "REPLACE MISSION DOES NOT TAKE THE HOME BODY, A RETURN TRIP GOES THERE";
            return end == RouteEnd.Orbit ? null : "REPLACE MISSION TAKES THE START BODY ONLY AS LOW ORBIT";
        }
        if (targetIsStart && end == RouteEnd.Flyby && !startArriving)
            return "REPLACE MISSION FLIES BY THE START BODY ONLY WHILE THE VESSEL ARRIVES THERE";
        return null;
    }

    // Whether a hand-off in flight first starts the plan where the vessel is now, as the planner's
    // "From here" start does: for a new plan and for a plan that starts on the ground, because the
    // vessel has left it. That start writes the quick plan again, so an Edited plan keeps its start.
    public static bool StartsFromHere(bool inFlight, bool hasPlan, bool startsOnGround, bool edited)
    {
        if (!inFlight)
            return false;
        if (!hasPlan)
            return true;
        return startsOnGround && !edited;
    }
}

// The policy between a vessel's mission and the route the map shows: which route a mission asks
// for, when that route replaces the selection, and which quick plan a route writes back.
internal static class MissionRoutes
{
    // VehicleMissionPlan.MIN_CRUISE_SPEED_C and MAX_CRUISE_SPEED_C.
    public const double MinCruiseSpeedC = 0.001;
    public const double MaxCruiseSpeedC = 0.8999999999999999;

    // A plan with steps asks for the goal of its steps. A plan without steps asks from its quick
    // fields: after arrival a return mission asks for the home leg until the vessel returns, and a
    // one-way mission keeps its destination route, because a landing still has its descent to show.
    public static MissionRouteGoal? DefaultRoute(MissionSnapshot? mission, string? homeBodyId)
    {
        if (mission is not { } m)
            return null;
        if (m.Steps is { } steps)
            return GoalOf(in steps);
        if (m.Custom || m.Destination == MissionGoal.None || m.Completed)
            return null;

        if (m.Arrived && m.Return)
        {
            string? returnId = string.IsNullOrEmpty(m.ReturnBodyId) ? homeBodyId : m.ReturnBodyId;
            return string.IsNullOrEmpty(returnId)
                ? null
                : new MissionRouteGoal(returnId, RouteEnd.Orbit, Return: false, WayHome: true);
        }

        if (m.Destination == MissionGoal.LowOrbit)
        {
            string? orbitId = string.IsNullOrEmpty(m.LowOrbitBodyId) ? homeBodyId : m.LowOrbitBodyId;
            return string.IsNullOrEmpty(orbitId)
                ? null
                : new MissionRouteGoal(orbitId, RouteEnd.Orbit, m.Return, WayHome: false);
        }

        if (string.IsNullOrEmpty(m.BodyId))
            return null;
        RouteEnd end = m.Arrival switch
        {
            RouteArrival.Land => RouteEnd.Surface,
            RouteArrival.Flyby => RouteEnd.Flyby,
            _ => RouteEnd.Orbit,
        };
        return new MissionRouteGoal(m.BodyId, end, m.Return, WayHome: false);
    }

    public static MissionRouteGoal? GoalOf(in MissionStepGoal steps)
    {
        if (string.IsNullOrEmpty(steps.BodyId))
            return null;
        return steps.Kind switch
        {
            StepGoalKind.Stop => new MissionRouteGoal(steps.BodyId, steps.End, steps.Return, WayHome: false),
            StepGoalKind.WayHome => new MissionRouteGoal(steps.BodyId, RouteEnd.Orbit, Return: false, WayHome: true),
            StepGoalKind.LowOrbit => new MissionRouteGoal(steps.BodyId, RouteEnd.Orbit, steps.Return, WayHome: false),
            _ => null,
        };
    }

    public static RouteArrival ArrivalOf(RouteEnd end)
    {
        return end switch
        {
            RouteEnd.Surface => RouteArrival.Land,
            RouteEnd.Flyby => RouteArrival.Flyby,
            _ => RouteArrival.Orbit,
        };
    }

    // True when the route shown is the one the goal asks for. goalEndOnMap is the end the map
    // could resolve for the goal, which differs from goal.End for a flyby of a body without an
    // intercept node or a landing on a body without a surface, so the route the map fell back to
    // still counts as the mission's.
    public static bool IsMissionRoute(MissionRouteGoal? goal, RouteEnd? goalEndOnMap, string targetBodyId, RouteEnd end, bool returnTrip)
    {
        if (goal is not { } g)
            return false;
        return string.Equals(g.BodyId, targetBodyId, StringComparison.Ordinal)
            && g.Return == returnTrip
            && end == (goalEndOnMap ?? g.End);
    }

    public static MissionKey KeyOf(object? tree, MissionSnapshot? mission)
    {
        if (mission is not { } m)
            return new MissionKey(tree, MissionGoal.None, "", RouteArrival.Orbit, false, false, false, false);
        return new MissionKey(tree, m.Destination, m.BodyId ?? "", m.Arrival, m.Return, m.Custom, m.Arrived, m.Completed,
            m.ReturnBodyId ?? "", m.LowOrbitBodyId ?? "", m.StepsHash, m.DoneSteps, m.Edited);
    }

    // Whether the mission updates the selection now. Only while the Life Support rule is
    // on, because with the rule off stock plans with no mission (VehicleMissionTransfer.FindDestinationId).
    // A change of the mission itself replaces even a pick of the player, because the player
    // changed the mission: its quick fields, or its steps when both reads have steps, because
    // stock fills the steps of a plan without steps later (VehicleMissionPlan.EnsureSteps) and that
    // is no change of the mission. Another craft or progress (an arrival, a finished step) replaces
    // only no selection or a selection the mission made. A completed return clears a selection the
    // mission made.
    public static bool ShouldApply(MissionKey? previous, MissionKey current, bool opening, bool hasSelection, bool selectionFromMission, bool lifeSupport)
    {
        if (!lifeSupport)
            return false;
        if (current.Completed)
            return hasSelection && selectionFromMission;
        if (opening && !hasSelection)
            return true;
        if (previous is not { } p)
            return false;

        bool sameTree = ReferenceEquals(p.Tree, current.Tree);
        // Checked before the arrival, because a retarget also clears the recorded arrival.
        bool planChanged = p.Destination != current.Destination
            || !string.Equals(p.BodyId, current.BodyId, StringComparison.Ordinal)
            || p.Arrival != current.Arrival
            || p.Return != current.Return
            || p.Custom != current.Custom
            || (p.StepsHash is int before && current.StepsHash is int after && before != after);
        if (sameTree && planChanged)
            return true;

        if (!sameTree || p.Arrived != current.Arrived || p.DoneSteps != current.DoneSteps || p.Completed != current.Completed)
            return !hasSelection || selectionFromMission;
        return false;
    }

    // The quick plan a route writes. A target that is both the plan's start and its home is the
    // stock LOW ORBIT mission, which the mission picker offers in place of the home body. A start
    // body away from home, as a plan started where the vessel is has, is a destination like any
    // other, and stock writes no Transfer to it (VehicleMissionSteps.WriteQuickPlan). The cruise
    // speed of an interstellar route is clamped to the range a stock mission accepts. A NaN
    // cruise speed is one the panel does not show, so the plan keeps its own.
    public static MissionWrite PlanFor(string targetBodyId, string? startBodyId, string? homeBodyId, RouteEnd end, bool returnTrip, bool interstellar,
        double cruiseSpeedC)
    {
        if (!string.IsNullOrEmpty(startBodyId) && string.Equals(targetBodyId, startBodyId, StringComparison.Ordinal)
            && string.Equals(targetBodyId, homeBodyId, StringComparison.Ordinal))
        {
            return new MissionWrite(MissionGoal.LowOrbit, "", RouteArrival.Orbit, returnTrip, null);
        }

        double? cruise = interstellar && !double.IsNaN(cruiseSpeedC)
            ? Math.Clamp(cruiseSpeedC, MinCruiseSpeedC, MaxCruiseSpeedC)
            : null;
        return new MissionWrite(MissionGoal.Body, targetBodyId, ArrivalOf(end), returnTrip, cruise);
    }

    // The stop ADD AS STOP inserts, which names the target body even when it is the plan's start
    // and home, where PlanFor writes the LOW ORBIT mission without a body.
    public static MissionWrite StopFor(string targetBodyId, RouteEnd end)
    {
        return new MissionWrite(MissionGoal.Body, targetBodyId, ArrivalOf(end), false, null);
    }
}
