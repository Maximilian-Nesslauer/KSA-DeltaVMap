using System;
using DeltaVMap.Core;
using KSA;

namespace DeltaVMap.Dv;

// The craft the launch and landing figures on the map assume. The gravity and drag losses depend
// on the craft, so the map needs one, and it is the same at every body: a stage with this
// thrust-to-weight ratio at the ground of that body. The controlled craft would not do, because its
// first stage would then land on every moon with far too much thrust and hide the losses. The
// values are an assumption for a common rocket, near the stock Rocket and Gemini at Earth.
internal static class ReferenceCraft
{
    public const double ThrustToWeight = 1.5;
    public const double ExhaustSpeed = 3000.0;
    // Mass over drag coefficient times frontal area, in kg/m^2.
    public const double BallisticCoefficient = 20_000.0;

    public const string Assumption =
        "Assumes a craft with a thrust-to-weight ratio of 1.5 at the ground, 3000 m/s exhaust speed\n"
        + "and 20 t per m2 of drag area, starting east from the equator.";

    // The mass cancels out of the losses once the thrust and the area follow from the ratios above.
    private const double Mass = 100_000.0;

    // The Mission Planner's cost between the surface of a body and its low orbit, launched to the
    // east from the equator. A landing pays the same without the drag. Null when stock gives no
    // usable figure.
    public static double? SurfaceCost(BodyLadder ladder, bool landing)
    {
        try
        {
            double gravity = ladder.Mu / (ladder.MeanRadius * ladder.MeanRadius);
            var craft = new VehicleMissionLiftoff(ThrustToWeight * Mass * gravity, Mass, ExhaustSpeed);
            double frontalArea = Mass / (BallisticCoefficient * VehicleMissionDeltaV.DRAG_COEFFICIENT);
            double cost = VehicleMissionDeltaV.ComputeLaunch(ladder.Body, ladder.LowOrbitRadius, Radians.Zero, in craft, frontalArea, landing).Total;
            return double.IsFinite(cost) && cost >= 0.0 ? cost : null;
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("stock-launch", $"[DvMap] Stock launch cost failed, using the vacuum figure: {ex}");
            return null;
        }
    }
}
