using System.Collections.Generic;
using DeltaVMap.Core;
using DeltaVMap.Dv;
using DeltaVMap.Mission;
using DeltaVMap.Model;
using KSA;

namespace DeltaVMap.Route;

// One burn of the breakdown as it is shown, with the text its row shows on hover.
internal readonly record struct RouteRow(string Label, double Dv, bool Aerobraked, string Tooltip);

// The burns of a route with the figures of the player's craft where the Mission Planner has them, and
// the map's own figures, which assume the ReferenceCraft, everywhere else.
internal static class RouteRows
{
    private const string NoStageLeft = "No stage of your craft is left for this burn";
    private const string CraftLosses = "Includes the losses of your craft at this point of the route.";
    // This tooltip wraps by itself, the one on the map does not.
    private static readonly string ReferenceCraftText = ReferenceCraft.Assumption.Replace('\n', ' ');
    private const string LandingReserve =
        "The air does the braking. This is a reserve for the final burn, estimated by the map, because the game counts such a landing as free.";

    // Fills rows and returns the outbound and the return total, both without a margin.
    public static (double Outbound, double Return) Build(RouteSummary summary, in StockEstimateFigure? figure, List<RouteRow> rows)
    {
        rows.Clear();
        StepFigure[]? craft = summary.Steps != null && figure?.Steps is { } steps && steps.Length == summary.Steps.Count ? steps : null;

        double outbound = 0.0;
        if (craft != null && figure!.Value.StartCaptureDv > 0.0)
        {
            outbound = figure.Value.StartCaptureDv;
            rows.Add(new RouteRow($"Capture at {summary.Origin.Body.Id}", outbound, false,
                "Your vessel still falls in on an open orbit, so it is captured first."));
        }
        foreach (RouteSegment segment in summary.Segments)
        {
            double dv = segment.Dv;
            string stages = "";
            bool ofCraft = false;
            if (craft != null && segment.LeavesStartOrbit)
                continue;
            if (craft != null && segment.Step >= 0)
            {
                ofCraft = double.IsFinite(craft[segment.Step].Dv);
                dv = ofCraft ? craft[segment.Step].Dv : segment.Dv;
                stages = craft[segment.Step].StageText;
                if (stages.Length == 0 && dv > 0.0)
                    stages = NoStageLeft;
            }
            outbound += dv;
            rows.Add(new RouteRow(segment.Label, dv, segment.Aerobraked, Tooltip(summary, segment, stages, ofCraft)));
        }

        if (craft == null || summary.ReturnStart >= craft.Length)
            return (outbound, summary.ReturnDv);

        double back = summary.ReturnRaiseDv;
        for (int i = summary.ReturnStart; i < craft.Length; i++)
            back += double.IsFinite(craft[i].Dv) ? craft[i].Dv : summary.Steps![i].MapDv;
        return (outbound, back);
    }

    private static string Tooltip(RouteSummary summary, RouteSegment segment, string stages, bool ofCraft)
    {
        var lines = new List<string>(3);
        if (stages.Length > 0)
            lines.Add(stages + ".");
        if (segment.CoastSeconds > 0.0)
            lines.Add("Coast after this burn: " + Format.Duration(segment.CoastSeconds) + ".");
        if (segment.Kind == SegmentKind.Ascent)
        {
            bool reserve = segment.Step >= 0 && summary.Steps?[segment.Step] is { TypedDv: not null };
            lines.Add(reserve ? LandingReserve : ofCraft ? CraftLosses : ReferenceCraftText);
        }
        return string.Join("\n", lines);
    }
}
