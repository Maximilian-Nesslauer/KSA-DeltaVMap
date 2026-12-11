using System;
using System.Collections.Generic;
using DeltaVMap.Core;
using KSA;

namespace DeltaVMap.Dv;

// The kind of state a node represents on a body's ladder, or its role in the
// re-rooted graph. Surface through YouAreHere are physical ladder rungs (built by
// BuildLadder, classified by StateClassifier). Hub is an ancestor body rendered as
// a horizontal bus (the system root, a star or a barycenter, is the topmost one).
// Intercept is the arrival node for a body too small to hold an orbit (a flyby or
// landing-only destination). MinorGroup is a synthetic aggregate: when a hub carries
// more minor bodies than the map can show as lanes, all of them collapse into one "+N"
// group node hanging off that hub.
internal enum StateKind
{
    Surface,
    LowOrbit,
    Stationary,
    SoiEdge,
    YouAreHere,
    Hub,
    Intercept,
    MinorGroup
}

// One rung of a body's vertical ladder: a place you can be, expressed as a
// circular radius from the body center. SoiEdge is the exception, it is an
// ellipse whose apoapsis sits at the SOI; Radius then carries that apoapsis.
internal readonly struct LadderRung
{
    public readonly StateKind Kind;
    public readonly double Radius;

    public LadderRung(StateKind kind, double radius)
    {
        Kind = kind;
        Radius = radius;
    }
}

// The full physical ladder for one body. Holds the key radii plus the ordered
// list of rungs from the deepest (Surface) to the highest (SoiEdge). YouAreHere is
// not part of the physical ladder; StateClassifier inserts it.
internal sealed class BodyLadder
{
    public required IParentBody Body { get; init; }
    public required double MeanRadius { get; init; }
    public required double Mu { get; init; }
    public required double LowOrbitRadius { get; init; }
    public double? StationaryRadius { get; init; }
    public double? SoiRadius { get; init; }
    public bool HasSurface { get; init; }
    // False for bodies whose SOI is so tight that no parking orbit fits inside it
    // (tiny moons like Deimos). Such bodies are surface-only / flyby destinations
    // and carry no LowOrbit, Stationary or SoiEdge rungs.
    public bool CanHoldOrbit { get; init; }
    // True for a star or barycenter ladder (OrbitalStates.BuildHubLadder), whose low orbit is a
    // wide parking orbit rather than a rung above a surface.
    public bool IsHubOnly { get; init; }
    public required IReadOnlyList<LadderRung> Rungs { get; init; }
}

// Surface-to-low-orbit ascent cost. Vacuum is the ideal two-impulse cost;
// Effective additionally applies the empirical atmospheric loss factor when the
// body has an atmosphere, and equals Vacuum when it does not. Effective is
// approximate exactly when an atmosphere is involved, because the loss factor is
// empirical.
internal readonly struct AscentDv
{
    public readonly double Vacuum;
    public readonly double Effective;
    public readonly bool HasAtmosphere;

    public AscentDv(double vacuum, double effective, bool hasAtmosphere)
    {
        Vacuum = vacuum;
        Effective = effective;
        HasAtmosphere = hasAtmosphere;
    }

    public bool IsApproximate => HasAtmosphere;
}

internal static class OrbitalStates
{
    // A body with an atmosphere but a radius larger than this is treated as a gas
    // giant with no solid surface. In the stock system the smallest gas giant
    // (Neptune, ~24,600 km) sits well above this and the largest body with both an
    // atmosphere and a real surface (Earth, ~6,400 km) well below, so the threshold
    // separates them cleanly. Airless bodies always keep their surface rung
    // regardless of size. This is a heuristic, the game exposes no gas-giant flag;
    // revisit if a modded system needs finer control.
    private const double GasGiantRadiusMeters = 15_000_000.0;

    // Filters the game's runtime atmosphere of a body (GetPhysicalAtmosphere on the body):
    // returns null when the body has none or when its boundary lies at the surface. The
    // game builds PhysicalAtmosphere as a layered profile from the XML data, and its Height
    // is the boundary altitude the game itself uses for the atmosphere radius and the
    // vehicle region. A trace atmosphere that is already below the game's pressure and
    // density cutoffs at the surface gets Height 0, so nothing ever flies through it and it
    // counts as no atmosphere here.
    public static PhysicalAtmosphere? Atmosphere(PhysicalAtmosphere? atmosphere)
    {
        return atmosphere != null && atmosphere.Height > 0.0 ? atmosphere : null;
    }

    // Air density (kg/m^3) at altitude zero of the layered profile.
    public static double SurfaceDensity(PhysicalAtmosphere atmosphere)
    {
        return atmosphere.ComputeDensityAtAltitude(0.0);
    }

    public static bool HasAtmosphere(IParentBody body)
    {
        return Atmosphere(body.GetPhysicalAtmosphere()) != null;
    }

    // A usable atmosphere: dense enough to fly jets in and to brake against. Reuses the
    // same surface density floor the descent and aerobrake models already apply, so the
    // jet halo and the aerobrake marker agree with the routing on which bodies "have air".
    public static bool HasUsableAtmosphere(Astronomical body)
    {
        return IsUsable((body as Celestial)?.GetPhysicalAtmosphere());
    }

    public static bool IsUsable(PhysicalAtmosphere? atmosphere)
    {
        atmosphere = Atmosphere(atmosphere);
        return atmosphere != null && SurfaceDensity(atmosphere) > DeltaVCalculator.UsableAtmosphereDensity;
    }

    // True when the body carries a ring system in its template (Saturn in the stock
    // system). The map draws a thin ring ellipse for these; a body without the data simply
    // gets none, so this never fabricates rings where the game does not model them.
    public static bool HasRings(Astronomical body)
    {
        return body.BodyTemplate.RingsReference != null;
    }

    // True if the body has a solid surface you can land on.
    public static bool HasSolidSurface(IParentBody body)
    {
        if (!HasAtmosphere(body))
            return true;
        return body.MeanRadius < GasGiantRadiusMeters;
    }

    public static double ComputeLowOrbitRadius(IParentBody body)
    {
        if (LowOrbitHeuristic.UseStockLowOrbit && TryStockLowOrbitAltitude(body, out double stockAltitude))
            return LowOrbitHeuristic.FromStock(body.MeanRadius, stockAltitude, body.MaxTerrainRadius);
        return ComputeOwnLowOrbitRadius(body);
    }

    // The low orbit by the map's own rule, also the fallback when the stock altitude is not usable.
    public static double ComputeOwnLowOrbitRadius(IParentBody body)
    {
        PhysicalAtmosphere? atmosphere = Atmosphere(body.GetPhysicalAtmosphere());
        bool hasAtmosphere = atmosphere != null;
        double atmosphereHeight = atmosphere?.Height ?? 0.0;
        // MaxTerrainRadius, not GetNearSurfaceRadius: on an AtmosphericBody the latter returns the top of
        // the atmosphere whenever the body has one, even one with a boundary at 0 km.
        return LowOrbitHeuristic.Compute(body.MeanRadius, hasAtmosphere, atmosphereHeight, body.MaxTerrainRadius);
    }

    // The Mission Planner's low orbit altitude above the mean radius. A failure logs once and
    // leaves the map on its own rule, so a change in the game never stops the map from building.
    private static bool TryStockLowOrbitAltitude(IParentBody body, out double altitude)
    {
        try
        {
            altitude = VehicleMissionSteps.LowOrbitAltitude(body);
            return double.IsFinite(altitude);
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("stock-low-orbit", $"[DvMap] Stock low orbit read failed, using the map's own rule: {ex}");
            altitude = 0.0;
            return false;
        }
    }

    // Synchronous orbit radius, or null if the body does not rotate or the
    // synchronous altitude lies outside the SOI (so it would not be a real place
    // you could park).
    public static double? ComputeStationaryRadius(IParentBody body)
    {
        double omega = Math.Abs(body.GetAngularVelocity());
        if (omega == 0.0)
            return null;

        double rSync = DeltaVCalculator.SynchronousRadius(body.Mu, omega);
        double soi = body.SphereOfInfluence;
        if (double.IsFinite(soi) && rSync >= soi)
            return null;

        return rSync;
    }

    public static double? FiniteSoiRadius(IParentBody body)
    {
        double soi = body.SphereOfInfluence;
        return (double.IsFinite(soi) && soi > 0.0) ? soi : null;
    }

    // The rendezvous radius to use for a transfer. For closed orbits this matches the
    // EffectiveRadius the game itself uses. Open orbits (comets) have no usable apoapsis, so
    // (Apoapsis + Periapsis) / 2 would be garbage; their natural rendezvous point is the
    // perihelion (closest approach to the hub). DeltaVCalculator.ConicTransfer matches the
    // comet's real (fast) perihelion speed there, so the perihelion is the rendezvous radius,
    // not a circular stand-in. The caller flags such transfers as approximate.
    //
    // Open or bound is the game's own orbit type (Orbit.IsBound, and a Parabolic orbit is
    // Unbound), never the eccentricity, for every open-orbit test of the map. A vessel's orbit
    // type comes from the relative energy test of Orbit.GetOrbitType, which is no fixed band
    // around e = 1. A celestial defined by its periapsis is parabolic within 1e-6 of e = 1 on
    // either side, because OrbitTemplate then gives it an infinite semi-major axis
    // (Orbit.IsParabolic). Orbit.CreateFromStateCci sets the apoapsis of a parabolic orbit to NaN
    // and that of a hyperbolic one to a negative value.
    public static double TransferRadius(Orbit orbit)
    {
        if (!orbit.IsBound())
            return orbit.Periapsis;
        return DeltaVCalculator.EffectiveRadius(orbit.Eccentricity, orbit.SemiMajorAxis, orbit.Apoapsis, orbit.Periapsis);
    }

    // Build the per-body ladder. Rungs are ordered bottom to top: Surface (if
    // solid), LowOrbit, Stationary (if applicable), SoiEdge (if finite).
    public static BodyLadder BuildLadder(IParentBody body)
    {
        double meanRadius = body.MeanRadius;
        double rLo = ComputeLowOrbitRadius(body);
        bool hasSurface = HasSolidSurface(body);
        double? rSoi = FiniteSoiRadius(body);

        // Keep the ladder physically ordered when the SOI is tight. The standard
        // "10 km above terrain" low orbit can land above a tiny body's SOI; when
        // that happens there is either no room for a parking orbit at all (SOI at
        // or below the surface) or only a grazing one (clamp it inside the SOI).
        bool canHoldOrbit = true;
        if (rSoi.HasValue)
        {
            if (rSoi.Value <= meanRadius)
                canHoldOrbit = false;
            else if (rLo >= rSoi.Value)
                rLo = (meanRadius + rSoi.Value) / 2.0;
        }

        double? rSync = canHoldOrbit ? ComputeStationaryRadius(body) : null;

        var rungs = new List<LadderRung>(4);
        if (hasSurface)
            rungs.Add(new LadderRung(StateKind.Surface, meanRadius));

        if (canHoldOrbit)
        {
            rungs.Add(new LadderRung(StateKind.LowOrbit, rLo));
            // A stationary rung only makes sense above the low orbit; below it the
            // body rotates faster than a low parking orbit and it is not useful.
            if (rSync.HasValue && rSync.Value > rLo)
                rungs.Add(new LadderRung(StateKind.Stationary, rSync.Value));
            if (rSoi.HasValue)
                rungs.Add(new LadderRung(StateKind.SoiEdge, rSoi.Value));
        }

        return new BodyLadder
        {
            Body = body,
            MeanRadius = meanRadius,
            Mu = body.Mu,
            LowOrbitRadius = rLo,
            StationaryRadius = rSync,
            // The body's real finite SOI, even when it is too tight to orbit, so
            // consumers can still report it. Rung inclusion keys off CanHoldOrbit.
            SoiRadius = rSoi,
            HasSurface = hasSurface,
            CanHoldOrbit = canHoldOrbit,
            Rungs = rungs
        };
    }

    // Parking radius around a star or barycenter: 1 AU, the default TARGET PERIAPSIS of the
    // game's interstellar planner around a destination star, which stock also keeps inside half
    // that star's SOI.
    public const double HubParkingRadius = InterstellarMath.AstronomicalUnit;

    // The parking radius actually used around a star or barycenter for a requested one: kept
    // inside half a finite SOI (an orbiting star's) and clear of the photosphere. The map's hub
    // ladder and the interstellar capture both go through here, so they agree for one star.
    public static double HubParkingRadiusFor(double requested, double meanRadius, double? soiRadius)
    {
        double r = requested;
        if (soiRadius.HasValue)
            r = Math.Min(r, 0.5 * soiRadius.Value);
        return Math.Max(r, 2.0 * meanRadius);
    }

    // Relative difference above which an orbit's own central mass counts as different from its
    // parent's mass (an orbit authored as barycentric or two-body).
    private const double CentralMassTolerance = 1e-9;

    // True when a body moves under its own central mass (Orbit.Mu) rather than the hub mass
    // muHub, as the stars of a multiple system do. Such a body's speed comes from Orbit.Mu, and
    // a transfer to it is only a rough estimate.
    public static bool HasOwnCentralMass(Orbit orbit, double muHub)
    {
        return Math.Abs(orbit.Mu - muHub) > CentralMassTolerance * muHub;
    }

    // The ladder of a hub-only body (a star or a barycenter). It has no surface rung, because
    // nothing lands on a star and a barycenter is an empty point with no radius at all. Its one
    // parking rung is a wide orbit at HubParkingRadius.
    public static BodyLadder BuildHubLadder(IParentBody body)
    {
        double meanRadius = body.MeanRadius;
        double? rSoi = FiniteSoiRadius(body);
        double rPark = HubParkingRadiusFor(HubParkingRadius, meanRadius, rSoi);

        var rungs = new List<LadderRung>(2) { new LadderRung(StateKind.LowOrbit, rPark) };
        if (rSoi.HasValue && rSoi.Value > rPark)
            rungs.Add(new LadderRung(StateKind.SoiEdge, rSoi.Value));

        return new BodyLadder
        {
            Body = body,
            MeanRadius = meanRadius,
            Mu = body.Mu,
            LowOrbitRadius = rPark,
            StationaryRadius = null,
            SoiRadius = rSoi,
            HasSurface = false,
            CanHoldOrbit = true,
            IsHubOnly = true,
            Rungs = rungs
        };
    }

    // Surface-to-low-orbit ascent dV for a body, composing the vacuum two-impulse
    // cost with the atmospheric loss factor. Meaningful only for bodies with a
    // solid surface and a stable low orbit; callers gate on BodyLadder.HasSurface
    // and CanHoldOrbit.
    public static AscentDv ComputeAscent(BodyLadder ladder)
    {
        double rSurface = ladder.MeanRadius;
        double vacuum = DeltaVCalculator.AscentVacuum(ladder.Mu, rSurface, ladder.LowOrbitRadius);

        PhysicalAtmosphere? atmosphere = Atmosphere(ladder.Body.GetPhysicalAtmosphere());
        if (atmosphere == null)
            return new AscentDv(vacuum, vacuum, hasAtmosphere: false);

        double surfaceDensity = SurfaceDensity(atmosphere);
        double surfaceGravity = DeltaVCalculator.SurfaceGravity(ladder.Mu, rSurface);
        double factor = DeltaVCalculator.AtmosphericAscentFactor(surfaceDensity, surfaceGravity, atmosphere.Height, rSurface);
        return new AscentDv(vacuum, vacuum * factor, hasAtmosphere: true);
    }

    // Landing (low orbit -> surface) dV. On an airless body it equals the vacuum ascent:
    // there is no atmosphere to brake you, so a propulsive descent costs what a propulsive
    // ascent does. On a body with a usable atmosphere drag sheds most of the orbital
    // energy, so the propulsive cost is only a deorbit burn plus a terminal landing burn -
    // a fraction of the vacuum ascent that shrinks as the atmosphere thickens. The fraction
    // is an empirical heuristic in the same spirit as the atmospheric ascent factor (a thin
    // atmosphere like Mars leaves a fast terminal descent, a thick one like Venus brakes
    // almost to a stop); tune it against in-game figures, mark the result approximate.
    public static double ComputeDescent(BodyLadder ladder)
    {
        double vacuumAscent = DeltaVCalculator.AscentVacuum(ladder.Mu, ladder.MeanRadius, ladder.LowOrbitRadius);

        PhysicalAtmosphere? atmosphere = Atmosphere(ladder.Body.GetPhysicalAtmosphere());
        double surfaceDensity = atmosphere != null ? SurfaceDensity(atmosphere) : 0.0;
        if (surfaceDensity <= DeltaVCalculator.UsableAtmosphereDensity)
            return vacuumAscent;

        double densityRatio = surfaceDensity / DeltaVCalculator.StandardSeaLevelDensity;
        return vacuumAscent * DeltaVCalculator.AtmosphericLandingFraction(densityRatio);
    }
}
