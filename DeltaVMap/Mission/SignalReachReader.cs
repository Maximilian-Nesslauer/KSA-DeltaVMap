using System;
using System.Collections.Generic;
using System.Diagnostics;
using DeltaVMap.Core;
using KSA;

namespace DeltaVMap.Mission;

// The signal reach of the controlled craft at a body, for the draw path. Each body is checked at
// most once per interval.
internal static class SignalReachReader
{
    private const double RecomputeIntervalSeconds = 1.0;

    private static readonly Dictionary<Astronomical, SignalReading> _readings = new();
    private static PartTree? _tree;
    private static long _startedAt;

    // Reach is None without a controlled craft, while the Require Signal rule is off, for a star or
    // a barycenter, and on a game build without the check.
    internal static SignalReading Get(Astronomical body)
    {
        PartTree? tree = StockSignalCheck.IsAvailable ? Program.ControlledVehicle?.Parts : null;
        if (tree == null)
        {
            Reset();
            return default;
        }

        if (!ReferenceEquals(tree, _tree) || Stopwatch.GetElapsedTime(_startedAt).TotalSeconds >= RecomputeIntervalSeconds)
        {
            _readings.Clear();
            _tree = tree;
            _startedAt = Stopwatch.GetTimestamp();
        }
        if (!_readings.TryGetValue(body, out SignalReading reading))
        {
            reading = Read(tree, body);
            _readings[body] = reading;
        }
        return reading;
    }

    internal static void Reset()
    {
        _readings.Clear();
        _tree = null;
    }

    private static SignalReading Read(PartTree tree, Astronomical body)
    {
        try
        {
            if (body is not Celestial celestial || Universe.CurrentSystem?.HomeBody is not Celestial home)
                return default;
            CraftReach reach = StockSignalCheck.Check(tree, celestial, home);
            return reach == CraftReach.None ? default : new SignalReading(reach, home.Id);
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("signal-reach", ex, static e => $"[DvMap] Signal reach check failed: {e}");
            return default;
        }
    }
}
