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

    // The entry of RouteSummary.Steps this burn belongs to, -1 for a burn the Mission Planner has no
    // step for.
    public int Step { get; init; } = -1;

    // The change from the orbit a vessel is in to the low orbit the flight leaves from. The Mission
    // Planner leaves from the vessel's own orbit, so its figures replace this burn.
    public bool LeavesStartOrbit { get; init; }

    // A landing in usable air, whose figure is the map's own reserve (OrbitalStates.ComputeDescent).
    public bool IsLandingReserve { get; init; }
}

// One step of a route as the Mission Planner plans it. MapDv is the map's own figure for it,
// TypedDv a figure the planner takes instead of its own, and Altitude the height of an orbit above
// the mean radius when it is not the planner's low orbit.
internal readonly record struct RouteStop(
    VehicleMissionStepKind Kind,
    Astronomical Body,
    double MapDv,
    bool Aerobrake = false,
    double? TypedDv = null,
    double? Altitude = null);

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

    // The body at the edge of whose sphere of influence the route starts to count, null for a route
    // that leaves from an orbit.
    public string? EnteredBodyId { get; set; }

    // Outbound aerobrake (the destination, or the last body with air on the way there). Applied stays
    // false for a planet on the way when stopping there costs more than the direct flight.
    public bool HasAerobrakeOption { get; set; }
    public string? AerobrakeBodyId { get; set; }
    public bool AerobrakeApplied { get; set; }

    // Return aerobrake (the origin body, where the return arrives).
    public bool HasReturnAerobrakeOption { get; set; }
    public string? ReturnAerobrakeBodyId { get; set; }
    public bool ReturnAerobrakeApplied { get; set; }

    public List<RouteSegment> Segments { get; } = new();

    // The whole route as steps of the Mission Planner, the way back from ReturnStart on. Null when
    // the planner has no such route or prices it wrongly: an orbit other than the low one at the
    // destination, a comet on an open orbit, a star (the planner parks 10 km above it) or a body too
    // small to orbit.
    public IReadOnlyList<RouteStop>? Steps { get; set; }
    public int ReturnStart { get; set; }

    // The part of ReturnDv that no step holds: back from the low orbit to the orbit it started in.
    public double ReturnRaiseDv { get; set; }

    public InterstellarRoute? Interstellar { get; set; }

    public bool IsEmpty => Segments.Count == 0 && Interstellar == null;
}

// Prices a route as the flight the vessel makes, applying the toggles. Between two bodies of one
// star system that is one direct transfer (DirectTransfer) from the orbit the route starts in to
// the destination, whatever bodies the drawn path runs through: a trip from Earth to Phobos never
// stops in a low orbit of Mars, and one from Luna to Mars leaves Luna, not Earth. The ladder
// edges at both ends carry their own exact dV. A route from a star without an orbit to leave from
// counts from the edge of the sphere of influence of the first body it reaches (EnteredBody).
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

        (int first, int last) = FlightSteps(path);
        Astronomical? entered = EnteredBody(path);
        summary.EnteredBodyId = entered?.Id;
        string? aeroId = AerobrakeBody(path, ladderFor);
        summary.HasAerobrakeOption = aeroId != null;
        summary.AerobrakeBodyId = aeroId;
        string? brakeId = options.Aerobraking ? aeroId : null;

        // Null for a route that stays at one body.
        List<Flight>? flights = first >= 0 ? Flights(path, entered, brakeId, ladderFor) : null;
        summary.AerobrakeApplied = flights != null && flights.Exists(f => f.Aerobraked);

        double outbound = 0.0;
        double baseSum = 0.0;

        // The return of the ladder steps, each in the other direction.
        double ladderReturn = 0.0;
        var plan = new StepPlan(path, flights, ladderFor);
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
                    {
                        (int transfer, int arrival) = plan.AddFlight(flight);
                        AddFlight(summary, flight, ref outbound, ref baseSum, transfer, arrival);
                    }
                }
                continue;
            }

            if (e.IsStructural)
                continue;

            // The flight leaves from the orbit the route starts in, and its arrival burn already
            // ends in low orbit.
            if (flights != null && (e.Kind == SegmentKind.Capture || (i < first && LeavesFromOwnOrbit(path.Origin, e))))
                continue;

            // A within-SOI ladder edge carries its own exact, direction-symmetric dV,
            // except an Ascent edge: landing is cheaper than ascending on a body with an
            // atmosphere, so pick by direction.
            int planned = plan.AddLadder(step, out bool leavesStartOrbit);
            AddSegment(summary, ref outbound, ref baseSum, LadderLabel(e, step.Forward), LadderDv(e, step.Forward),
                e.Kind, e.IsApproximate, aerobraked: false, step: planned, leavesStartOrbit: leavesStartOrbit,
                landingReserve: IsLandingReserve(e, step.Forward));
            ladderReturn += LadderDv(e, !step.Forward);
            if (leavesStartOrbit)
                summary.ReturnRaiseDv += LadderDv(e, !step.Forward);
        }

        summary.OutboundDv = outbound;
        if (flights != null)
        {
            // The link from a star to a planet carries no figure on the map to compare with, so only
            // the way on from that planet can differ. To another star the map shows the whole way.
            bool comparable = entered != null
                ? entered.Id != path.Target.Body.Id
                : !SystemGraph.IsHubOnlyBody(path.Origin.Body) || LeavesStar(path);
            summary.DiffersFromSegments = comparable && Math.Abs(baseSum - mapSum) >= 1.0;
            // The time to reach the entered body is unknown, so the rest alone would mislead.
            if (entered == null)
            {
                foreach (Flight flight in flights)
                    summary.TransferTimeSeconds += flight.Legs.TransferTimeSeconds;
            }
            if (options.IncludePlaneChange)
                summary.PlaneChangeDv = PlaneChange(path.Origin.Body, path.Target.Body);
        }

        // The return aerobrakes at the origin body, where it arrives back. Eligible when
        // that body has a usable atmosphere and the route actually left it on a transfer.
        bool returnAeroEligible = flights != null && entered == null && HasUsableAtmosphere(path.Origin.Body, ladderFor);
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
                TransferLegs back = flights.Count == 1 ? flights[0].Legs : DirectFlight(path, entered, ladderFor).Legs;
                flightReturn = back.ArriveBurn + (returnAero ? 0.0 : back.DepartBurn);
                plan.AddReturnFlight(back, returnAero);
            }
            summary.ReturnDv = ladderReturn + flightReturn;
        }
        summary.Steps = plan.Build(options.ShowReturnTrip, out int returnStart);
        summary.ReturnStart = returnStart;

        return summary;
    }

    // One transfer of a route, with its arrival burn zeroed when the air does the braking. FromEdge
    // marks one without a departure burn (TransferBurns.FromEdge).
    private readonly record struct Flight(TransferLegs Legs, bool Aerobraked, bool FromEdge = false);

    // Writes the steps of the Mission Planner beside the segments of the route. The way back holds the
    // ladder steps in reverse, with the flight home between them.
    private sealed class StepPlan
    {
        private readonly List<RouteStop> _out = new();
        private readonly List<RouteStop> _backFromTarget = new();
        private readonly List<RouteStop> _backAtOrigin = new();
        private readonly StateNode _origin;
        private readonly string _targetId;
        private readonly bool _endsInEllipse;
        private readonly bool _flies;
        private bool _flown;
        private bool _lowered;
        private bool _valid;

        public StepPlan(RoutePath path, List<Flight>? flights, Func<string, BodyLadder?> ladderFor)
        {
            _origin = path.Origin;
            _targetId = path.Target.Body.Id;
            _flies = flights != null;
            _endsInEllipse = flights != null && EndsInEllipse(path);
            _valid = Plannable(path.Origin, ladderFor) && Plannable(path.Target, ladderFor)
                && (_flies || path.Origin.Body.Id == path.Target.Body.Id);
            if (flights != null)
            {
                foreach (Flight flight in flights)
                    _valid &= !flight.Legs.IsApproximate;
            }
        }

        private static bool Plannable(StateNode node, Func<string, BodyLadder?> ladderFor)
        {
            return ladderFor(node.Body.Id) is { CanHoldOrbit: true, IsHubOnly: false }
                && node.Kind != StateKind.Hub && !node.IsOpenCruise;
        }

        // The step of a ladder edge, -1 for a change of orbit.
        public int AddLadder(in RouteStep step, out bool leavesStartOrbit)
        {
            Edge e = step.Edge;
            leavesStartOrbit = false;
            if (e.Kind == SegmentKind.Ascent)
            {
                RouteStop surface = Surface(e, step.Forward);
                // The reserve for a landing in air counts from the low orbit, so without a flight in
                // between it does not hold the way down there.
                _valid &= !(_lowered && !_flown && surface.TypedDv != null);
                _out.Add(surface);
                (_flown || !_flies ? _backFromTarget : _backAtOrigin).Insert(0, Surface(e, !step.Forward));
                return _out.Count - 1;
            }
            if (e.Kind == SegmentKind.Raise && !step.Forward && !_flown)
                leavesStartOrbit = _lowered = true;
            else
                _valid = false;
            return -1;
        }

        // A landing in usable air is typed in with the map's reserve, because the planner counts it as
        // free, and at a body with only a trace of air it is planned without the aerobrake, although
        // the planner would offer one there.
        private static RouteStop Surface(Edge e, bool landing)
        {
            double dv = LadderDv(e, landing);
            if (!landing)
                return new RouteStop(VehicleMissionStepKind.Launch, e.From.Body, dv);
            bool air = IsLandingReserve(e, landing);
            return new RouteStop(VehicleMissionStepKind.Land, e.From.Body, dv, air, air ? dv : null);
        }

        public (int Transfer, int Arrival) AddFlight(in Flight flight)
        {
            _flown = true;
            TransferLegs legs = flight.Legs;
            _out.Add(new RouteStop(VehicleMissionStepKind.Transfer, legs.ArriveBody, legs.DepartBurn));
            if (_endsInEllipse && legs.ArriveBody.Id == _targetId)
            {
                _out.Add(new RouteStop(VehicleMissionStepKind.Flyby, legs.ArriveBody, 0.0));
                return (_out.Count - 2, -1);
            }
            _out.Add(new RouteStop(VehicleMissionStepKind.Capture, legs.ArriveBody, flight.Aerobraked ? 0.0 : legs.ArriveBurn, flight.Aerobraked));
            return (_out.Count - 2, _out.Count - 1);
        }

        public void AddReturnFlight(in TransferLegs outbound, bool aerobrake)
        {
            // The planner flies on from the flyby, while the map leaves from the ellipse it was
            // captured into.
            _valid &= !_endsInEllipse;
            double? altitude = _origin.Kind is StateKind.YouAreHere or StateKind.Stationary && !aerobrake
                ? _origin.RadiusFromBody - _origin.Body.MeanRadius
                : null;
            _backFromTarget.Add(new RouteStop(VehicleMissionStepKind.Transfer, outbound.DepartBody, outbound.ArriveBurn));
            _backFromTarget.Add(new RouteStop(VehicleMissionStepKind.Capture, outbound.DepartBody, aerobrake ? 0.0 : outbound.DepartBurn, aerobrake, null, altitude));
        }

        public IReadOnlyList<RouteStop>? Build(bool returnTrip, out int returnStart)
        {
            returnStart = _out.Count;
            if (!_valid || _out.Count == 0)
                return null;
            if (returnTrip)
            {
                _out.AddRange(_backFromTarget);
                _out.AddRange(_backAtOrigin);
            }
            return _out;
        }
    }

    // The first and the last step between two bodies, (-1, -1) for a route that stays at one body.
    private static (int First, int Last) FlightSteps(RoutePath path)
    {
        int first = -1;
        int last = -1;
        if (path.Origin.Body.Id == path.Target.Body.Id)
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

    // The body a route enters first when it starts at a star or barycenter without a vessel, or on an
    // open orbit around one. Null when it has an orbit to leave from, which a route to another star
    // of a multiple system always has: the parking orbit of its own star.
    private static Astronomical? EnteredBody(RoutePath path)
    {
        if (path.Origin.Kind != StateKind.Hub && !path.Origin.IsOpenCruise)
            return null;
        Astronomical? entered = null;
        foreach (RouteStep step in path.Steps)
        {
            if (step.Forward && step.Edge.IsStructural)
                entered = step.Edge.To.Kind == StateKind.Hub ? null : step.Edge.To.Body;
        }
        return entered;
    }

    private static bool LeavesStar(RoutePath path)
    {
        foreach (RouteStep step in path.Steps)
        {
            if (step.Forward && step.Edge.IsStructural && step.Edge.To.Kind == StateKind.Hub)
                return true;
        }
        return false;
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
    // from its low orbit to the destination. The stop is taken only when it is cheaper: at a small
    // planet like Mars the saved capture outweighs it, but climbing out of the low orbit of a gas
    // giant costs far more.
    private static List<Flight> Flights(RoutePath path, Astronomical? entered, string? aerobrakeId, Func<string, BodyLadder?> ladderFor)
    {
        Flight direct = DirectFlight(path, entered, ladderFor);
        if (aerobrakeId == null || aerobrakeId == path.Target.Body.Id)
            return new List<Flight>(1) { direct with { Aerobraked = aerobrakeId != null } };

        BodyLadder via = LadderOf(aerobrakeId, ladderFor);
        var stop = (Astronomical)via.Body;
        var withStop = new List<Flight>(2)
        {
            FirstFlight(path, entered, stop, via.LowOrbitRadius, toEllipse: false, ladderFor) with { Aerobraked = true },
            new(TransferBurns.Between(stop, via.LowOrbitRadius, path.Target.Body, ArrivalRadius(path, ladderFor), EndsInEllipse(path), ladderFor), false)
        };
        double stopCost = withStop[0].Legs.DepartBurn + withStop[1].Legs.Total;
        return stopCost < direct.Legs.Total ? withStop : new List<Flight>(1) { direct };
    }

    private static Flight DirectFlight(RoutePath path, Astronomical? entered, Func<string, BodyLadder?> ladderFor)
    {
        return FirstFlight(path, entered, path.Target.Body, ArrivalRadius(path, ladderFor), EndsInEllipse(path), ladderFor);
    }

    private static Flight FirstFlight(RoutePath path, Astronomical? entered, Astronomical to, double toRadius, bool toEllipse,
        Func<string, BodyLadder?> ladderFor)
    {
        return entered != null
            ? new Flight(TransferBurns.FromEdge(entered, to, toRadius, toEllipse, ladderFor), false, FromEdge: true)
            : new Flight(TransferBurns.Between(path.Origin.Body, DepartRadius(path.Origin, ladderFor), to, toRadius, toEllipse, ladderFor), false);
    }

    private static double DepartRadius(StateNode origin, Func<string, BodyLadder?> ladderFor)
    {
        return origin.Kind is StateKind.YouAreHere or StateKind.Stationary && origin.RadiusFromBody > 0.0 && !origin.IsOpenCruise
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

    private static void AddFlight(RouteSummary summary, in Flight flight, ref double outbound, ref double baseSum,
        int transferStep = -1, int arrivalStep = -1)
    {
        TransferLegs legs = flight.Legs;
        if (!flight.FromEdge)
        {
            AddSegment(summary, ref outbound, ref baseSum, DepartLabel(legs), legs.DepartBurn, SegmentKind.Transfer,
                legs.IsApproximate, aerobraked: false, legs.TransferTimeSeconds, transferStep);
        }
        AddSegment(summary, ref outbound, ref baseSum, ArriveLabel(legs), legs.ArriveBurn, SegmentKind.Transfer,
            legs.IsApproximate, flight.Aerobraked, step: arrivalStep);
    }

    // The cost of a ladder edge in one direction. Ascent runs LowOrbit -> Surface: forward it lands,
    // backward it launches.
    private static double LadderDv(Edge e, bool forward)
    {
        return e.Kind == SegmentKind.Ascent && forward ? e.DescentDv : e.LadderDv;
    }

    private static bool IsLandingReserve(Edge e, bool forward)
    {
        return e.Kind == SegmentKind.Ascent && forward && OrbitalStates.HasUsableAtmosphere(e.From.Body);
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
        AddSegment(summary, ref outbound, ref baseSum, LadderLabel(e, step.Forward), LadderDv(e, step.Forward), e.Kind, e.IsApproximate, aerobraked: false,
            landingReserve: IsLandingReserve(e, step.Forward));
    }

    private static void AddSegment(
        RouteSummary summary, ref double outbound, ref double baseSum,
        string label, double baseDv, SegmentKind kind, bool approx, bool aerobraked, double coastSeconds = 0.0,
        int step = -1, bool leavesStartOrbit = false, bool landingReserve = false)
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
            CoastSeconds = coastSeconds,
            Step = step,
            LeavesStartOrbit = leavesStartOrbit,
            IsLandingReserve = landingReserve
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
