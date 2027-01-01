using System;
using KSA;

namespace DeltaVMap.Dv;

// The classified "you are here" state: which rung the vehicle sits on (or
// between), plus the radius used to place it.
internal readonly struct ClassifiedState
{
    public readonly StateKind Kind;
    public readonly double Radius;

    // The vehicle is on an open orbit (Orbit.IsBound is false) around a star or barycenter, so
    // Radius is only its current distance and there is no orbit to transfer from.
    public readonly bool IsOpenCruise;

    public ClassifiedState(StateKind kind, double radius, bool isOpenCruise = false)
    {
        Kind = kind;
        Radius = radius;
        IsOpenCruise = isOpenCruise;
    }

    // Whether a map built for this state is out of date for the state now: the vessel launched,
    // landed or reached another rung, or its own orbit changed by more than radiusTolerance. The
    // radius of an open cruise prices nothing.
    public bool IsOutdated(in ClassifiedState now, double radiusTolerance)
    {
        if (Kind != now.Kind || IsOpenCruise != now.IsOpenCruise)
            return true;
        return Kind == StateKind.YouAreHere && !IsOpenCruise && Math.Abs(now.Radius - Radius) > radiusTolerance * Radius;
    }
}

// Classify the controlled vehicle's current state on its parent body's ladder, so
// routes start from the right place. Surface detection uses the game's own flag
// (Vehicle.HasMeaningfulOrbit) rather than a heuristic.
internal static class StateClassifier
{
    // An orbit this close to circular is treated as circular for rung snapping.
    private const double NearCircularEccentricity = 0.05;

    // A near-circular orbit whose SMA is within this fraction of a rung radius
    // snaps onto that rung instead of becoming its own YouAreHere node.
    private const double RungSnapFraction = 0.05;

    // Above this fraction of the SOI radius the vehicle is treated as being on the
    // elliptical-to-SOI-edge rung rather than in a tidy parking orbit.
    private const double SoiEdgeFraction = 0.5;

    public static ClassifiedState Classify(Vehicle vehicle, BodyLadder ladder)
    {
        if (!vehicle.HasMeaningfulOrbit)
            return new ClassifiedState(StateKind.Surface, ladder.MeanRadius);

        Orbit orbit = vehicle.Orbit;
        double eccentricity = orbit.Eccentricity;
        double semiMajorAxis = orbit.SemiMajorAxis;

        // An escape trajectory is leaving through the SOI boundary (the open-orbit rule is at
        // OrbitalStates.TransferRadius). An open orbit has no usable apoapsis, so without an SOI
        // the vehicle is placed at its current distance, as ClassifyCruise does.
        if (!orbit.IsBound())
        {
            double radius = ladder.SoiRadius ?? (vehicle.GetPositionEcl() - vehicle.Parent.GetPositionEcl()).Length();
            return new ClassifiedState(StateKind.SoiEdge, radius);
        }

        double apoapsis = orbit.Apoapsis;

        // Snap a near-circular orbit onto a specific rung first. This has to come
        // before the fractional SOI-edge test below, because on a tight-SOI body
        // the low orbit can sit above half the SOI, and a genuine parking orbit
        // there must still read as LowOrbit, not SoiEdge.
        if (eccentricity < NearCircularEccentricity)
        {
            if (IsNear(semiMajorAxis, ladder.LowOrbitRadius))
                return new ClassifiedState(StateKind.LowOrbit, ladder.LowOrbitRadius);

            if (ladder.StationaryRadius.HasValue && IsNear(semiMajorAxis, ladder.StationaryRadius.Value))
                return new ClassifiedState(StateKind.Stationary, ladder.StationaryRadius.Value);
        }

        // Otherwise, an orbit reaching well out toward the SOI is on the
        // elliptical-to-SOI-edge rung.
        if (ladder.SoiRadius.HasValue && apoapsis > SoiEdgeFraction * ladder.SoiRadius.Value)
            return new ClassifiedState(StateKind.SoiEdge, ladder.SoiRadius.Value);

        // Between rungs: the "medium orbit" case, placed at its actual SMA.
        return new ClassifiedState(StateKind.YouAreHere, semiMajorAxis);
    }

    // Whether the vehicle is between the ground and an orbit: climbing, falling, or hopping without
    // contact. Its path meets the surface, so Classify would read an orbit inside the body from it.
    public static bool IsSuborbital(Vehicle vehicle, BodyLadder ladder)
    {
        return vehicle.HasMeaningfulOrbit && vehicle.Orbit.Periapsis < ladder.MeanRadius;
    }

    // The state to build a map for. A vehicle on its way up or down keeps the state the map was built
    // for before. Without one, a path that is still too low for any orbit counts as the ground it
    // left or falls to, or as the low orbit at a body without ground.
    public static ClassifiedState ClassifyForMap(Vehicle vehicle, BodyLadder ladder, ClassifiedState? previous)
    {
        ClassifiedState state = Classify(vehicle, ladder);
        if (!IsSuborbital(vehicle, ladder))
            return state;
        if (previous is { } kept)
            return kept;
        if (state.Radius >= ladder.LowOrbitRadius)
            return state;
        return ladder.HasSurface
            ? new ClassifiedState(StateKind.Surface, ladder.MeanRadius)
            : new ClassifiedState(StateKind.LowOrbit, ladder.LowOrbitRadius);
    }

    // Classify a vehicle that orbits a star or barycenter directly. Such a hub has no rungs to
    // snap to, so the vehicle is always its own "you are here" node: at its semi-major axis on a
    // bound orbit, or at its current distance on an open one (crossing between star systems, or
    // escaping), whose semi-major axis is negative. The open case is flagged, so the router does
    // not treat that distance as a circular orbit to transfer from.
    public static ClassifiedState ClassifyCruise(Vehicle vehicle)
    {
        Orbit orbit = vehicle.Orbit;
        if (orbit.IsBound() && orbit.SemiMajorAxis > 0.0)
            return new ClassifiedState(StateKind.YouAreHere, orbit.SemiMajorAxis);
        double distance = (vehicle.GetPositionEcl() - vehicle.Parent.GetPositionEcl()).Length();
        return new ClassifiedState(StateKind.YouAreHere, distance, isOpenCruise: true);
    }

    private static bool IsNear(double value, double target)
    {
        return Math.Abs(value - target) <= RungSnapFraction * target;
    }
}
