using System;
using System.Collections.Generic;
using DeltaVMap.Core;
using KSA;

namespace DeltaVMap.Dv;

// One flight between two bodies of a star system without a stop on the way, also between moons of
// different planets: the Hohmann around the body both orbits lead up to, with the excess speed
// carried down through every planet in between to the body at each end. It is the transfer of the
// stock Mission Planner (VehicleMissionDeltaV.ComputeTransfer).
//
// Stock treats every orbit as a circle around its parent's full mass. That gives no number for a
// comet on an open orbit and a wrong one for the stars of a multiple system, so those flights use
// the map's own legs and are flagged approximate.
internal static class DirectTransfer
{
    // Off prices every flight with the map's own formula, which a stock failure falls back to.
    internal static bool UseStock = true;

    // The radius of an end counts only when that body is the one the other end orbits, directly or
    // through its planet: the leg there is the burn at that radius. At any other end the leg is the
    // excess speed at that body.
    public static EdgeDv Compute(IParentBody from, double fromRadius, IParentBody to, double toRadius)
    {
        List<IOrbiter> fromChain = AncestorChain(from);
        List<IOrbiter> toChain = AncestorChain(to);
        IParentBody common = CutToCommonParent(from, fromChain, to, toChain);

        double mu = common.Mu;
        bool approximate = IsRough(fromChain) || IsRough(toChain);
        double depart = 0.0;
        double arrive = 0.0;
        if (approximate || !UseStock || !TryStock(from, fromRadius, fromChain.Count == 0, to, toRadius, toChain.Count == 0, mu, out depart, out arrive))
            OwnLegs(mu, fromChain, fromRadius, toChain, toRadius, out depart, out arrive);

        double time = DeltaVCalculator.TransferTimeSeconds(mu, TopRadius(fromChain, fromRadius), TopRadius(toChain, toRadius))
            + DescentSeconds(fromChain) + DescentSeconds(toChain);
        return new EdgeDv(depart, arrive, time, approximate);
    }

    // The two bodies that orbit the common parent on the way from one body to the other. An end is
    // null when that body is the common parent itself.
    public static (IOrbiter? From, IOrbiter? To) Siblings(IParentBody from, IParentBody to)
    {
        List<IOrbiter> fromChain = AncestorChain(from);
        List<IOrbiter> toChain = AncestorChain(to);
        CutToCommonParent(from, fromChain, to, toChain);
        return (fromChain.Count > 0 ? fromChain[^1] : null, toChain.Count > 0 ? toChain[^1] : null);
    }

    // The excess speed at a body for a vessel that crosses the edge of the sphere of influence of
    // entered with no excess speed, where the body orbits entered directly or through its own planet.
    // Zero at entered itself.
    public static double ExcessAfterEntry(IParentBody entered, IParentBody body, out bool approximate)
    {
        List<IOrbiter> chain = AncestorChain(body);
        int top = chain.FindIndex(orbiter => ReferenceEquals(orbiter, entered));
        if (top < 0)
            throw new ArgumentException("An entry requires a body inside the sphere of influence it enters.");
        chain.RemoveRange(top, chain.Count - top);
        approximate = IsRough(chain);
        return CarryDown(chain, chain.Count, 0.0);
    }

    // The orbiters from body up to the child of its system root, innermost first.
    private static List<IOrbiter> AncestorChain(IParentBody body)
    {
        var chain = new List<IOrbiter>(3);
        for (IParentBody? b = body; b is IOrbiter orbiter && orbiter.Orbit?.Parent != null; b = orbiter.Orbit.Parent)
            chain.Add(orbiter);
        return chain;
    }

    // Leaves in each chain the orbiters below the closest parent the two bodies share.
    private static IParentBody CutToCommonParent(IParentBody from, List<IOrbiter> fromChain, IParentBody to, List<IOrbiter> toChain)
    {
        for (int i = 0; i <= fromChain.Count; i++)
        {
            IParentBody candidate = i == 0 ? from : fromChain[i - 1].Orbit.Parent;
            for (int j = 0; j <= toChain.Count; j++)
            {
                IParentBody other = j == 0 ? to : toChain[j - 1].Orbit.Parent;
                if (!ReferenceEquals(candidate, other))
                    continue;
                fromChain.RemoveRange(i, fromChain.Count - i);
                toChain.RemoveRange(j, toChain.Count - j);
                return candidate;
            }
        }
        throw new ArgumentException("A transfer requires two bodies of one star system.");
    }

    private static bool IsRough(List<IOrbiter> chain)
    {
        foreach (IOrbiter orbiter in chain)
        {
            if (!orbiter.Orbit.IsBound() || OrbitalStates.HasOwnCentralMass(orbiter.Orbit, orbiter.Orbit.Parent.Mu))
                return true;
        }
        return false;
    }

    private static bool TryStock(IParentBody from, double fromRadius, bool fromIsHub, IParentBody to, double toRadius, bool toIsHub,
        double mu, out double depart, out double arrive)
    {
        depart = 0.0;
        arrive = 0.0;
        try
        {
            VehicleMissionTransferEnergy energy = VehicleMissionDeltaV.ComputeTransfer(from, fromRadius, to, toRadius);
            depart = fromIsHub ? BurnAt(mu, fromRadius, energy.Departure) : Math.Sqrt(2.0 * energy.Departure);
            arrive = toIsHub ? BurnAt(mu, toRadius, energy.Arrival) : Math.Sqrt(2.0 * energy.Arrival);
            return double.IsFinite(depart) && double.IsFinite(arrive);
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("stock-transfer", $"[DvMap] Stock transfer failed, using the map's own formula: {ex}");
            return false;
        }
    }

    private static double BurnAt(double mu, double radius, double energy)
    {
        return Math.Abs(VehicleMissionDeltaV.SpeedAtRadius(mu, radius, energy) - VehicleMissionDeltaV.CircularSpeed(mu, radius));
    }

    private static void OwnLegs(double mu, List<IOrbiter> fromChain, double fromRadius, List<IOrbiter> toChain, double toRadius,
        out double depart, out double arrive)
    {
        double r1 = TopRadius(fromChain, fromRadius);
        double r2 = TopRadius(toChain, toRadius);
        DeltaVCalculator.TransferBetweenSpeeds(mu, r1, TopSpeed(mu, fromChain, r1), r2, TopSpeed(mu, toChain, r2), out depart, out arrive);
        depart = CarryDown(fromChain, fromChain.Count - 1, depart);
        arrive = CarryDown(toChain, toChain.Count - 1, arrive);
    }

    private static double TopRadius(List<IOrbiter> chain, double hubRadius)
    {
        return chain.Count == 0 ? hubRadius : OrbitalStates.TransferRadius(chain[^1].Orbit);
    }

    private static double TopSpeed(double mu, List<IOrbiter> chain, double radius)
    {
        return chain.Count == 0 ? DeltaVCalculator.CircularSpeed(mu, radius) : BodySpeed(chain[^1].Orbit, radius);
    }

    // An open orbit is met at its periapsis, so the vessel matches the body's true speed there. A
    // star of a multiple system moves under its own central mass, not the barycenter's.
    private static double BodySpeed(Orbit orbit, double radius)
    {
        return orbit.IsBound()
            ? DeltaVCalculator.CircularSpeed(orbit.Mu, radius)
            : DeltaVCalculator.PeriapsisSpeed(orbit.Parent.Mu, radius, orbit.Eccentricity);
    }

    // Carries an excess speed down through the lowest count orbiters of the chain.
    private static double CarryDown(List<IOrbiter> chain, int count, double excess)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            Orbit orbit = chain[i].Orbit;
            double radius = OrbitalStates.TransferRadius(orbit);
            excess = DeltaVCalculator.CarryExcessDown(orbit.Parent.Mu, radius, BodySpeed(orbit, radius), excess);
        }
        return excess;
    }

    // The extra coast between a planet's low orbit and its moon, for each moon on the way, as
    // VehicleMissionTiming counts it.
    private static double DescentSeconds(List<IOrbiter> chain)
    {
        double seconds = 0.0;
        for (int i = 0; i < chain.Count - 1; i++)
        {
            Orbit orbit = chain[i].Orbit;
            seconds += DeltaVCalculator.TransferTimeSeconds(orbit.Parent.Mu,
                OrbitalStates.ComputeLowOrbitRadius(orbit.Parent), OrbitalStates.TransferRadius(orbit));
        }
        return seconds;
    }
}
