using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using DeltaVMap.Core;

namespace DeltaVMap.Mission;

// What the stock Mission Planner needs for one step of a route with the craft, without its margin.
// Dv is NaN where the craft has no engine left for a launch or landing, because stock then leaves the
// losses out. StageText names the stages that fly the step, empty when it takes no burn.
internal readonly record struct StepFigure(double Dv, string StageText);

// The stock Mission Planner's figure for a route: the delta-v it needs with the planner's margin
// and its launch and landing losses, and the part of it that the craft's stages cannot give. Steps
// has one entry per RouteSummary.Steps, null for a route the planner cannot follow step by step.
// StartCaptureDv is the capture of a vessel that still falls in on an open orbit, which comes first.
internal readonly record struct StockEstimateFigure(double Needed, double Short, StepFigure[]? Steps = null, double StartCaptureDv = 0.0);

// The arithmetic the stock Mission Planner keeps private (VehicleMissionPlannerWindow.FillStages,
// Share and FindFrontalArea), mirrored so the map feeds stock's delta-v walk the same inputs, and
// the text of the estimate line. Free of game types, so the unit tests lock it.
internal static class StockEstimateMath
{
    // The planner turns a sequence's Isp into its exhaust speed with standard gravity.
    public const double StandardGravity = 9.80665;

    // A shortfall below this rounds to zero on the line, so the line does not show it.
    public const double ShortThreshold = 0.5;

    public static double ExhaustSpeed(float isp)
    {
        return isp * StandardGravity;
    }

    // The planner's frontal area of the craft: the ellipse that fills the bounding box across the
    // Y and Z axes of the vehicle assembly frame, zero for a box without depth on either axis.
    public static double FrontalArea(double minY, double maxY, double minZ, double maxZ)
    {
        double dy = maxY - minY;
        double dz = maxZ - minZ;
        if (!(dy > 0.0) || !(dz > 0.0))
            return 0.0;
        return Math.PI / 4.0 * dy * dz;
    }

    // The thrust or exhaust speed of a sequence at a pressure as a share of its vacuum figure, 1
    // when the vacuum figure is zero.
    public static double Share(float rated, float vacuum)
    {
        if (!(vacuum > 0f))
            return 1.0;
        return (double)rated / vacuum;
    }

    // The ratings of the stock planner pass (SequencePlannerResult.Ratings) hold, for each
    // sequence, the vacuum rating first and then one rating per requested pressure.
    public static int VacuumRatingIndex(int sequence, int pressureCount)
    {
        return sequence * (pressureCount + 1);
    }

    public static int PressureRatingIndex(int sequence, int pressure, int pressureCount)
    {
        return sequence * (pressureCount + 1) + pressure + 1;
    }

    // numbers are in firing order and hold no duplicates.
    public static string StageText(IReadOnlyList<int> numbers)
    {
        if (numbers.Count == 0)
            return "";
        var text = new StringBuilder(numbers.Count == 1 ? "Flown by stage " : "Flown by stages ");
        for (int i = 0; i < numbers.Count; i++)
        {
            if (i > 0)
                text.Append(i == numbers.Count - 1 ? " and " : ", ");
            text.Append(numbers[i].ToString(CultureInfo.InvariantCulture));
        }
        return text.ToString();
    }

    public static string NeededLine(double needed)
    {
        return "MISSION PLANNER ESTIMATE ~" + Format.DvNumber(needed) + " M/S";
    }

    public static bool ShowsShort(double shortBy)
    {
        return shortBy >= ShortThreshold;
    }

    public static string ShortLine(double shortBy)
    {
        return "SHORT BY ~" + Format.DvNumber(shortBy) + " M/S";
    }
}
