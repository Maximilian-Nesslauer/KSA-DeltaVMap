using System;
using System.Collections.Generic;
using DeltaVMap.Dv;
using DeltaVMap.Model;
using KSA;

namespace DeltaVMap.Route;

// One line in the route breakdown: a single burn with its label and cost.
internal sealed class RouteSegment
{
    public required string Label { get; init; }
    public required double Dv { get; init; }
    public required SegmentKind Kind { get; init; }
    public bool IsApproximate { get; init; }
    public bool Aerobraked { get; init; }

    // The coast that follows this burn, zero for a burn without one.
    public double CoastSeconds { get; init; }
}

// What the route accumulator needs to know about the controlled vessel, read once per route
// by the window. FromVessel is true when the vessel parks at the route's departure body
// (InterstellarLegs.VesselParksAt) and the route does not start from the surface, so an
// interstellar departure burns from the vessel's own orbit.
internal readonly record struct RouteContext(bool FromVessel)
{
    public static RouteContext None => default;
}

// The interstellar part of a route, folded into one leg. Its cost depends on the cruise speed
// the player picks, so it is not summed here: the route panel prices the leg at display time
// (InterstellarSection) and adds it to the rest of the route.
internal sealed class InterstellarRoute
{
    // The ego root body the departure climbs out of, and the body the capture ends at.
    public required PhysicalNode DepartBody { get; init; }
    public required PhysicalNode Target { get; init; }

    // The two system roots. DestinationRoot is null for a capture inside the system the vessel
    // already coasts through on an open orbit.
    public required PhysicalNode SourceRoot { get; init; }
    public PhysicalNode? DestinationRoot { get; init; }

    // The star the stock planner is preselected to (InterstellarLegs.StockDestinationStar),
    // null exactly when DestinationRoot is null or the destination system holds no star.
    public PhysicalNode? DestinationStar { get; init; }

    // The part of the chain capture that the route charges again as the circularize ladder
    // step after an Intercept anchor (DeltaVCalculator.EscapeToSoi), the same split as a
    // transfer into an Intercept. Zero for a low-orbit or parking-orbit anchor.
    public double CaptureSplitDv { get; init; }

    // The target is a star or barycenter, so the capture periapsis can be chosen.
    public bool TargetIsHub { get; init; }

    // The departure burns from the vessel's own orbit (RouteContext.FromVessel); the ladder
    // steps between the vessel and the low orbit are then not charged.
    public bool FromVessel { get; init; }

    // The vessel coasts on an open orbit around the system root it departs from, so there is no
    // departure from a parking orbit: the route panel prices the trip from the vessel's live
    // hyperbolic excess and direction (InterstellarLegs.TryTransitState).
    public bool InTransit { get; init; }

    // Where the interstellar block goes among the route segments.
    public int BreakdownIndex { get; init; }

    // Every segment of the route except the interstellar leg.
    public double RestDv { get; init; }
}

// The accumulated route: the breakdown, the totals, and the flags the panel needs.
// OutboundDv and ReturnDv already have their own aerobrake applied; the return is not
// simply twice the outbound (it pays the destination ascent and only its own aerobrake).
// PlaneChangeDv is the one-way inclination cost; the panel folds it into the displayed
// total when the toggle is on. A route with an interstellar leg carries it in Interstellar
// and has no return, plane change or aerobrake.
internal sealed class RouteSummary
{
    // The two nodes the route was accumulated between.
    public required StateNode Origin { get; init; }
    public required StateNode Target { get; init; }

    // Outbound burns total, after the outbound aerobrake. Excludes plane change, which
    // is additive and folded into the displayed total by the panel.
    public double OutboundDv { get; set; }

    // Return burns total, after the return aerobrake. Equal to the outbound baseline by
    // leg symmetry, minus any return-aerobrake saving.
    public double ReturnDv { get; set; }

    // One-way plane change (the interplanetary leg's inclination cost). A round trip
    // incurs it on both legs.
    public double PlaneChangeDv { get; set; }

    public double TransferTimeSeconds { get; set; }

    // The route flies past a stop that the map's segments make, or leaves from another orbit than
    // they do, so its cost is not the sum of the figures drawn along it.
    public bool DiffersFromSegments { get; set; }

    // Outbound aerobrake (the destination, or the last body with air on the way there).
    public bool HasAerobrakeOption { get; set; }
    public string? AerobrakeBodyId { get; set; }
    public bool AerobrakeApplied { get; set; }

    // Return aerobrake (the origin body, where the return arrives).
    public bool HasReturnAerobrakeOption { get; set; }
    public string? ReturnAerobrakeBodyId { get; set; }
    public bool ReturnAerobrakeApplied { get; set; }

    public List<RouteSegment> Segments { get; } = new();

    public InterstellarRoute? Interstellar { get; set; }

    public bool IsEmpty => Segments.Count == 0 && Interstellar == null;
}

// Prices a route as the flight the vessel makes, applying the toggles. Between two bodies of one
// star system that is one direct transfer (DirectTransfer) from the orbit the route starts in to
// the destination, whatever bodies the drawn path runs through: a trip from Earth to Phobos never
// stops in a low orbit of Mars, and one from Luna to Mars leaves Luna, not Earth. The ladder
// edges at both ends carry their own exact dV.
//
// A route that crosses an Interstellar edge, or leaves an open cruise through an Approach
// edge, folds everything from that edge to the last Approach edge into one InterstellarRoute:
// the departure out of the ego root body and the patched-conic capture into the body the
// Approach run ends at. The steps before it (an ascent, the hub links) and after it (the
// circularize from an Intercept anchor, a landing) are charged as usual.
internal static class RouteAccumulator
{
    public static RouteSummary Accumulate(RoutePath path, SystemGraph graph, RouteOptions options, in RouteContext context)
    {
        int legStart = InterstellarLegStart(path);
        if (legStart >= 0)
            return AccumulateInterstellar(path, graph, legStart, in context);

        Func<string, BodyLadder?> ladderFor = graph.LadderFor;
        var summary = new RouteSummary { Origin = path.Origin, Target = path.Target };

        string? aeroId = AerobrakeBody(path, ladderFor);
        summary.HasAerobrakeOption = aeroId != null;
        summary.AerobrakeBodyId = aeroId;
        bool aero = options.Aerobraking && aeroId != null;
        summary.AerobrakeApplied = aero;

        (int first, int last) = FlightSteps(path);
        List<Flight>? flights = first >= 0 ? Flights(path, aero ? aeroId : null, ladderFor) : null;

        double outbound = 0.0;
        double baseSum = 0.0;

        // The return of the ladder steps, each in the other direction.
        double ladderReturn = 0.0;
        double mapSum = 0.0;

        for (int i = 0; i < path.Steps.Count; i++)
        {
            RouteStep step = path.Steps[i];
            Edge e = step.Edge;
            if (e.IsTransfer)
                mapSum += TransferBurns.ComputeLegs(e, ladderFor).Total;
            else if (!e.IsStructural)
                mapSum += LadderDv(e, step.Forward);

            if (flights != null && i >= first && i <= last)
            {
                if (i == first)
                {
                    foreach (Flight flight in flights)
                        AddFlight(summary, flight, ref outbound, ref baseSum);
                }
                continue;
            }

            // The flight leaves from the orbit the route starts in, and its arrival burn already
            // ends in low orbit.
            if (flights != null && (e.Kind == SegmentKind.Capture || (i < first && LeavesFromOwnOrbit(path.Origin, e))))
                continue;

            // A within-SOI ladder edge carries its own exact, direction-symmetric dV,
            // except an Ascent edge: landing is cheaper than ascending on a body with an
            // atmosphere, so pick by direction. IsApproximate is set at build for an
            // atmospheric body (empirical ascent loss / landing model).
            AddSegment(summary, ref outbound, ref baseSum, LadderLabel(e, step.Forward), LadderDv(e, step.Forward),
                e.Kind, e.IsApproximate, aerobraked: false);
            ladderReturn += LadderDv(e, !step.Forward);
        }

        summary.OutboundDv = outbound;
        if (flights != null)
        {
            // The links of a cruise around a star carry no figure on the map to compare with.
            summary.DiffersFromSegments = !SystemGraph.IsHubOnlyBody(path.Origin.Body) && Math.Abs(baseSum - mapSum) >= 1.0;
            foreach (Flight flight in flights)
                summary.TransferTimeSeconds += flight.Legs.TransferTimeSeconds;
            if (options.IncludePlaneChange)
                summary.PlaneChangeDv = PlaneChange(path.Origin.Body, path.Target.Body);
        }

        // The return aerobrakes at the origin body, where it arrives back. Eligible when
        // that body has a usable atmosphere and the route actually left it on a transfer.
        bool returnAeroEligible = flights != null && HasUsableAtmosphere(path.Origin.Body, ladderFor);
        summary.HasReturnAerobrakeOption = returnAeroEligible;
        summary.ReturnAerobrakeBodyId = returnAeroEligible ? path.Origin.Body.Id : null;
        bool returnAero = options.AerobrakingReturn && returnAeroEligible;
        summary.ReturnAerobrakeApplied = returnAero;

        // The way back is the direct flight in reverse: the departure burn of the outbound is the
        // capture at the origin, which a return aerobrake saves.
        if (options.ShowReturnTrip)
        {
            double flightReturn = 0.0;
            if (flights != null)
            {
                TransferLegs back = flights.Count == 1 ? flights[0].Legs : DirectFlight(path, ladderFor).Legs;
                flightReturn = back.ArriveBurn + (returnAero ? 0.0 : back.DepartBurn);
            }
            summary.ReturnDv = ladderReturn + flightReturn;
        }

        return summary;
    }

    // One transfer of a route, with its arrival burn zeroed when the air does the braking.
    private readonly record struct Flight(TransferLegs Legs, bool Aerobraked);

    // The first and the last step between two bodies, (-1, -1) for a route that stays at one body.
    // A route that starts at a hub without a vessel, or on an open orbit around one, has no orbit to
    // leave from, so its links stay free.
    private static (int First, int Last) FlightSteps(RoutePath path)
    {
        int first = -1;
        int last = -1;
        if (path.Origin.Kind == StateKind.Hub || path.Origin.IsOpenCruise || path.Origin.Body.Id == path.Target.Body.Id)
            return (first, last);
        for (int i = 0; i < path.Steps.Count; i++)
        {
            Edge e = path.Steps[i].Edge;
            if (!e.IsTransfer && !e.IsStructural)
                continue;
            if (first < 0)
                first = i;
            last = i;
        }
        return (first, last);
    }

    private static bool LeavesFromOwnOrbit(StateNode origin, Edge edge)
    {
        return edge.Kind == SegmentKind.Raise && origin.Kind is StateKind.YouAreHere or StateKind.Stationary;
    }

    // The last body with usable air that the route enters from outside, the destination or a planet
    // on the way to one of its moons.
    private static string? AerobrakeBody(RoutePath path, Func<string, BodyLadder?> ladderFor)
    {
        string? id = null;
        foreach (RouteStep step in path.Steps)
        {
            Edge e = step.Edge;
            if (!step.Forward || !(e.IsTransfer || e.IsStructural) || e.To.Kind is StateKind.Hub or StateKind.YouAreHere)
                continue;
            if (e.To.Body.Id != e.From.Body.Id && HasUsableAtmosphere(e.To.Body, ladderFor))
                id = e.To.Body.Id;
        }
        return id;
    }

    // The direct flight, or with an aerobrake at a planet on the way the flight there and the one
    // from its low orbit to the destination.
    private static List<Flight> Flights(RoutePath path, string? aerobrakeId, Func<string, BodyLadder?> ladderFor)
    {
        if (aerobrakeId == null || aerobrakeId == path.Target.Body.Id)
            return new List<Flight>(1) { DirectFlight(path, ladderFor) with { Aerobraked = aerobrakeId != null } };

        BodyLadder via = LadderOf(aerobrakeId, ladderFor);
        var stop = (Astronomical)via.Body;
        return new List<Flight>(2)
        {
            new(TransferBurns.Between(path.Origin.Body, DepartRadius(path.Origin, ladderFor), stop, via.LowOrbitRadius, toEllipse: false, ladderFor), true),
            new(TransferBurns.Between(stop, via.LowOrbitRadius, path.Target.Body, ArrivalRadius(path, ladderFor), EndsInEllipse(path), ladderFor), false)
        };
    }

    private static Flight DirectFlight(RoutePath path, Func<string, BodyLadder?> ladderFor)
    {
        return new Flight(TransferBurns.Between(path.Origin.Body, DepartRadius(path.Origin, ladderFor),
            path.Target.Body, ArrivalRadius(path, ladderFor), EndsInEllipse(path), ladderFor), false);
    }

    private static double DepartRadius(StateNode origin, Func<string, BodyLadder?> ladderFor)
    {
        return origin.Kind is StateKind.YouAreHere or StateKind.Stationary && origin.RadiusFromBody > 0.0
            ? origin.RadiusFromBody
            : LadderOf(origin.Body.Id, ladderFor).LowOrbitRadius;
    }

    private static double ArrivalRadius(RoutePath path, Func<string, BodyLadder?> ladderFor)
    {
        return LadderOf(path.Target.Body.Id, ladderFor).LowOrbitRadius;
    }

    private static bool EndsInEllipse(RoutePath path)
    {
        return path.Target.Kind == StateKind.Intercept;
    }

    private static BodyLadder LadderOf(string bodyId, Func<string, BodyLadder?> ladderFor)
    {
        return ladderFor(bodyId) ?? throw new InvalidOperationException($"Route body '{bodyId}' is not in the graph.");
    }

    private static void AddFlight(RouteSummary summary, in Flight flight, ref double outbound, ref double baseSum)
    {
        TransferLegs legs = flight.Legs;
        AddSegment(summary, ref outbound, ref baseSum, DepartLabel(legs), legs.DepartBurn, SegmentKind.Transfer,
            legs.IsApproximate, aerobraked: false, legs.TransferTimeSeconds);
        AddSegment(summary, ref outbound, ref baseSum, ArriveLabel(legs), legs.ArriveBurn, SegmentKind.Transfer,
            legs.IsApproximate, flight.Aerobraked);
    }

    // The cost of a ladder edge in one direction. Ascent runs LowOrbit -> Surface: forward it lands,
    // backward it launches.
    private static double LadderDv(Edge e, bool forward)
    {
        return e.Kind == SegmentKind.Ascent && forward ? e.DescentDv : e.LadderDv;
    }

    // The first step of the interstellar leg: the Interstellar edge, or for an origin on an open
    // cruise the first Approach edge out of its root hub. -1 for a route inside one system.
    private static int InterstellarLegStart(RoutePath path)
    {
        for (int i = 0; i < path.Steps.Count; i++)
        {
            SegmentKind kind = path.Steps[i].Edge.Kind;
            if (kind == SegmentKind.Interstellar || kind == SegmentKind.Approach)
                return i;
        }
        return -1;
    }

    private static RouteSummary AccumulateInterstellar(RoutePath path, SystemGraph graph, int legStart, in RouteContext context)
    {
        var summary = new RouteSummary { Origin = path.Origin, Target = path.Target };
        Func<string, BodyLadder?> ladderFor = graph.LadderFor;

        // The Approach run ends at the last Approach step: the node after it is the anchor the
        // chain captures into, and every step in between is part of the folded leg.
        int legEnd = legStart;
        for (int i = legStart; i < path.Steps.Count; i++)
        {
            if (path.Steps[i].Edge.Kind == SegmentKind.Approach)
                legEnd = i;
        }
        StateNode anchor = path.Nodes[legEnd + 1];

        PhysicalNode departBody = graph.Find(path.Origin.Body.Id)
            ?? throw new InvalidOperationException($"Route origin body '{path.Origin.Body.Id}' is not in the graph.");
        PhysicalNode target = graph.Find(anchor.Body.Id)
            ?? throw new InvalidOperationException($"Route target body '{anchor.Body.Id}' is not in the graph.");
        bool crossesSystems = path.Steps[legStart].Edge.Kind == SegmentKind.Interstellar;
        // Only an open orbit around the system root itself is a coast between systems. Around
        // an orbiting star the vessel's excess is measured against that star, so it departs
        // from its own orbit there like from any other body.
        bool inTransit = path.Origin.IsOpenCruise && departBody.IsSystemRoot;

        double outbound = 0.0;
        double unused = 0.0;
        for (int i = 0; i < legStart; i++)
        {
            RouteStep step = path.Steps[i];
            Edge e = step.Edge;
            // The departure from the vessel's own orbit replaces the ladder steps between the
            // vessel and the low orbit.
            if (e.IsStructural || (context.FromVessel && !inTransit && !e.IsTransfer))
                continue;
            AddLadderOrTransfer(summary, step, ladderFor, ref outbound, ref unused);
        }
        int breakdownIndex = summary.Segments.Count;

        for (int i = legEnd + 1; i < path.Steps.Count; i++)
        {
            RouteStep step = path.Steps[i];
            if (step.Edge.IsStructural)
                continue;
            AddLadderOrTransfer(summary, step, ladderFor, ref outbound, ref unused);
        }

        double split = 0.0;
        if (anchor.Kind == StateKind.Intercept && target.Ladder is { CanHoldOrbit: true, SoiRadius: double soi })
            split = DeltaVCalculator.EscapeToSoi(target.Ladder.Mu, target.Ladder.LowOrbitRadius, soi);

        summary.OutboundDv = outbound;
        summary.Interstellar = new InterstellarRoute
        {
            DepartBody = departBody,
            Target = target,
            SourceRoot = SystemGraph.SystemRootOf(departBody),
            DestinationRoot = crossesSystems ? SystemGraph.SystemRootOf(target) : null,
            DestinationStar = crossesSystems ? InterstellarLegs.StockDestinationStar(target) : null,
            CaptureSplitDv = split,
            TargetIsHub = target.IsHubOnly,
            FromVessel = context.FromVessel && !inTransit,
            InTransit = inTransit,
            BreakdownIndex = breakdownIndex,
            RestDv = outbound
        };
        return summary;
    }

    // One step outside the interstellar leg. Only ladder steps and the hub links reach here in
    // practice; a transfer is still priced by the shared rule so nothing is ever charged as zero.
    private static void AddLadderOrTransfer(RouteSummary summary, in RouteStep step, Func<string, BodyLadder?> ladderFor, ref double outbound, ref double baseSum)
    {
        Edge e = step.Edge;
        if (e.IsTransfer)
        {
            TransferLegs legs = TransferBurns.ComputeLegs(e, ladderFor);
            AddFlight(summary, new Flight(legs, false), ref outbound, ref baseSum);
            return;
        }
        AddSegment(summary, ref outbound, ref baseSum, LadderLabel(e, step.Forward), LadderDv(e, step.Forward), e.Kind, e.IsApproximate, aerobraked: false);
    }

    private static void AddSegment(
        RouteSummary summary, ref double outbound, ref double baseSum,
        string label, double baseDv, SegmentKind kind, bool approx, bool aerobraked, double coastSeconds = 0.0)
    {
        double finalDv = aerobraked ? 0.0 : baseDv;
        outbound += finalDv;
        baseSum += baseDv;
        summary.Segments.Add(new RouteSegment
        {
            Label = label,
            Dv = finalDv,
            Kind = kind,
            IsApproximate = approx,
            Aerobraked = aerobraked,
            CoastSeconds = coastSeconds
        });
    }

    // Plane change of the leg between the two bodies that orbit the same hub, for a trip between
    // moons of different planets the leg between the planets. A trip to or from the hub itself has
    // none. The plane is turned in the burn at the cheaper end of the transfer
    // (DeltaVCalculator.TransferPlaneChange), so this is the marginal cost over a coplanar
    // transfer: small for Earth to Mars, but the full turn between two orbits of equal radius.
    private static double PlaneChange(Astronomical from, Astronomical to)
    {
        (IOrbiter? a, IOrbiter? b) = DirectTransfer.Siblings((IParentBody)from, (IParentBody)to);
        if (a == null || b == null)
            return 0.0;

        EdgeDv legs = DirectTransfer.Compute((IParentBody)a, 0.0, (IParentBody)b, 0.0);
        double di = a.Orbit.GetRelativeInclination(b.Orbit).Value();
        return DeltaVCalculator.TransferPlaneChange(a.Orbit.Parent.Mu,
            OrbitalStates.TransferRadius(a.Orbit), legs.DepartDv,
            OrbitalStates.TransferRadius(b.Orbit), legs.ArriveDv, di);
    }

    private static bool HasUsableAtmosphere(Astronomical body, Func<string, BodyLadder?> ladderFor)
    {
        BodyLadder? ladder = ladderFor(body.Id);
        return ladder != null && OrbitalStates.IsUsable(ladder.Body.GetPhysicalAtmosphere());
    }

    private static string DepartLabel(TransferLegs legs)
    {
        return legs.DepartIsHub
            ? $"Depart {legs.DepartBody.Id} orbit"
            : $"Eject from {legs.DepartBody.Id}";
    }

    private static string ArriveLabel(TransferLegs legs)
    {
        if (legs.ArriveIsHub)
            return $"Arrive {legs.ArriveBody.Id} orbit";
        return legs.ArriveSplit
            ? $"Capture at {legs.ArriveBody.Id} (ellipse)"
            : $"Capture at {legs.ArriveBody.Id}";
    }

    private static string LadderLabel(Edge e, bool forward)
    {
        string body = e.From.Body.Id;
        return e.Kind switch
        {
            // Ascent runs LowOrbit -> Surface, so forward is the descent.
            SegmentKind.Ascent => forward ? $"Land on {body}" : $"Ascend from {body}",
            SegmentKind.Raise => forward ? $"Raise to {KindWord(e.To.Kind)}" : "Lower to low orbit",
            SegmentKind.Land => forward ? $"Land on {body}" : $"Lift off from {body}",
            SegmentKind.Capture => forward ? $"Circularize at {body}" : "Raise to capture ellipse",
            SegmentKind.Interstellar => $"Interstellar to {e.To.Body.Id}",
            SegmentKind.Approach => $"Approach {e.To.Body.Id}",
            _ => e.Kind.ToString()
        };
    }

    private static string KindWord(StateKind kind)
    {
        return kind switch
        {
            StateKind.Stationary => "stationary orbit",
            StateKind.SoiEdge => "SOI edge",
            StateKind.YouAreHere => "current orbit",
            StateKind.LowOrbit => "low orbit",
            StateKind.Surface => "surface",
            _ => kind.ToString()
        };
    }
}
