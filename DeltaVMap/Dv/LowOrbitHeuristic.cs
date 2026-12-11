using System;

namespace DeltaVMap.Dv;

// Low-orbit altitude heuristic (r_lo), the radius of the circular parking orbit a
// body's ladder starts at. Pure: takes primitives so it can be reasoned about without a
// live body; OrbitalStates pulls the atmosphere, terrain and stock values off the
// celestial and calls in here.
internal static class LowOrbitHeuristic
{
    // True: the low orbit is the stock Mission Planner's arrival height
    // (VehicleMissionSteps.LowOrbitAltitude), so a capture on the map ends where the planner
    // puts it. False: the map's own rule in Compute.
    public const bool UseStockLowOrbit = true;

    public const double ClearanceMeters = 10000.0;
    private const double AbsoluteFloorMeters = 5000.0;

    // The low orbit from the stock altitude above the mean radius. Stock measures from
    // GetNearSurfaceRadius, which on an AtmosphericBody is the top of the atmosphere and ignores
    // the terrain, so on a body whose atmosphere ends below its highest peaks the clearance over
    // the terrain wins instead.
    public static double FromStock(double meanRadius, double stockAltitude, double maxTerrainRadius)
    {
        double rLo = Math.Max(meanRadius + stockAltitude, maxTerrainRadius + ClearanceMeters);
        return Math.Max(rLo, meanRadius + AbsoluteFloorMeters);
    }

    // The map's own rule, borrowed from the KSP delta-v map: about 10 km above the atmosphere
    // or the highest terrain.
    public static double Compute(double meanRadius, bool hasAtmosphere, double atmosphereHeight, double maxTerrainRadius)
    {
        double rLo;
        if (hasAtmosphere)
        {
            // About 10 km above the atmosphere boundary, and never below the terrain
            // clearance, because a thin atmosphere can end below the highest peaks.
            // The boundary is a pressure and density cutoff far above where drag matters,
            // so a percentage margin on top of it would only inflate tall, thin atmospheres.
            rLo = Math.Max(meanRadius + atmosphereHeight, maxTerrainRadius) + ClearanceMeters;
        }
        else
        {
            // About 10 km above the highest terrain, but never below 5% of the
            // body radius. The 5% term is a sane minimum parking altitude that
            // wins for larger airless bodies (e.g. Luna lands at ~87 km, not the
            // ~20 km the bare 10 km clearance would give), leaving margin over
            // unmodelled terrain.
            rLo = Math.Max(maxTerrainRadius + ClearanceMeters, meanRadius * 1.05);
        }

        return Math.Max(rLo, meanRadius + AbsoluteFloorMeters);
    }
}
