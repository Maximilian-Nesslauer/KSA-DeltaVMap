using System.Globalization;
using DeltaVMap.Core;

namespace DeltaVMap.Mission;

internal enum MissionTone : byte { Muted, Positive, Pending, Danger }

// The member order of KSA.ProbeCorePower, with None for NoProbeCore. ProbePower.Max ranks the
// states by this order, as Vehicle.Max ranks ProbeCorePower in Vehicle.ScanProbeCore.
internal enum ProbeState : byte { None, Failed, SwitchedOff, StormStandby, Rebooting, Unpowered, Powered }

internal readonly record struct ProbeReading(ProbeState State, DrainKind Drain, double RemainingSeconds);

// The texts of the mission block. No text holds a percent sign, because the ImGui text calls read
// it as a format.
internal static class MissionText
{
    public static (string Text, MissionTone Tone) ProbeLine(in ProbeReading reading)
    {
        switch (reading.State)
        {
            case ProbeState.None:
                return ("", MissionTone.Muted);
            case ProbeState.Failed:
                return ("PROBE CORE FAILED", MissionTone.Danger);
            case ProbeState.SwitchedOff:
                return ("PROBE CORE SWITCHED OFF", MissionTone.Pending);
            case ProbeState.StormStandby:
                return ("PROBE CORE IN STORM STANDBY", MissionTone.Pending);
            case ProbeState.Rebooting:
                return ("PROBE CORE REBOOTING", MissionTone.Pending);
            case ProbeState.Unpowered:
                return ("PROBE CORE UNPOWERED", MissionTone.Danger);
        }

        switch (reading.Drain)
        {
            case DrainKind.NoBattery:
                return ("PROBE CORE HAS NO BATTERY, IT LIVES ON ITS POWER SUPPLY", MissionTone.Pending);
            case DrainKind.Empty:
                return ("PROBE BATTERIES EMPTY", MissionTone.Danger);
        }
        if (reading.Drain == DrainKind.NotDraining || double.IsPositiveInfinity(reading.RemainingSeconds))
            return ("PROBE POWER NOT DRAINING", MissionTone.Positive);
        return ("PROBE POWER LASTS " + Format.Duration(reading.RemainingSeconds), MissionTone.Muted);
    }

    // One line for a mission goal: "LUNA, LAND, RETURN", "BACK TO EARTH", for the stock LOW ORBIT
    // mission (lowOrbit) "EARTH LOW ORBIT, RETURN", and for one stop of a plan with several
    // "MARS, ORBIT, STOP 1 OF 2". arrival is the arrival of the plan, which a route that fell back
    // to another node of the body does not show.
    public static string Summary(in MissionRouteGoal goal, RouteArrival arrival, bool lowOrbit, int stopNumber = 0, int stopCount = 0)
    {
        string body = (goal.BodyId ?? "").ToUpperInvariant();
        if (goal.WayHome)
            return "BACK TO " + body;
        string trip = goal.Return ? "RETURN" : "ONE WAY";
        if (lowOrbit)
            return body + " LOW ORBIT, " + trip;
        string how = arrival switch
        {
            RouteArrival.Flyby => "FLYBY",
            RouteArrival.Land => "LAND",
            _ => "ORBIT",
        };
        if (stopCount > 1 && stopNumber > 0)
        {
            return body + ", " + how + ", STOP " + stopNumber.ToString(CultureInfo.InvariantCulture)
                + " OF " + stopCount.ToString(CultureInfo.InvariantCulture);
        }
        return body + ", " + how + ", " + trip;
    }
}
