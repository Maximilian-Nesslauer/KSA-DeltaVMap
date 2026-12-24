namespace DeltaVMap.Mission;

// Whether the antennas of the craft reach a body from the ground stations. None shows no line.
internal enum CraftReach : byte { None, StationBody, Always, PartOfOrbit, Never, NoAntenna }

// StationBodyId names the body the ground stations are on.
internal readonly record struct SignalReading(CraftReach Reach, string StationBodyId);

// The signal lines, in the wording of the stock Mission Planner. They name the direct signal to the
// ground stations, because relays, control points and bodies in the way are not part of the check.
internal static class SignalReachText
{
    // The line of a body tooltip, whose title names the body. Empty when there is nothing to show.
    public static string TooltipLine(in SignalReading reading)
    {
        string station = reading.StationBodyId;
        return reading.Reach switch
        {
            CraftReach.StationBody => "Ground stations are on " + station,
            CraftReach.Always => "Direct signal to " + station + ": always in range",
            CraftReach.PartOfOrbit => "Direct signal to " + station + ": out of range for part of its orbit",
            CraftReach.Never => "Direct signal to " + station + ": out of range",
            CraftReach.NoAntenna => "Direct signal to " + station + ": no antenna",
            _ => "",
        };
    }

    // The line for the target of the selected route.
    public static (string Text, MissionTone Tone) TargetLine(in SignalReading reading, string targetId)
    {
        string target = targetId.ToUpperInvariant();
        string direct = "DIRECT SIGNAL TO " + (reading.StationBodyId ?? "").ToUpperInvariant() + ": ";
        return reading.Reach switch
        {
            CraftReach.StationBody => ("GROUND STATIONS ARE ON " + target, MissionTone.Positive),
            CraftReach.Always => (direct + target + " ALWAYS IN RANGE", MissionTone.Positive),
            CraftReach.PartOfOrbit => (direct + target + " OUT OF RANGE FOR PART OF ITS ORBIT", MissionTone.Pending),
            CraftReach.Never => (direct + target + " OUT OF RANGE", MissionTone.Danger),
            CraftReach.NoAntenna => (direct + "NO ANTENNA", MissionTone.Danger),
            _ => ("", MissionTone.Muted),
        };
    }
}
