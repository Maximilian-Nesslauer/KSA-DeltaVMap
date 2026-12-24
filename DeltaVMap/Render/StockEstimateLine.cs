using System;
using Brutal.ImGuiApi;
using DeltaVMap.Core;
using DeltaVMap.Dv;
using DeltaVMap.Mission;
using DeltaVMap.Model;
using DeltaVMap.Route;
using KSA;

namespace DeltaVMap.Render;

// The footer line under the route total with the stock Mission Planner's delta-v for the route
// and the craft (StockEstimate), and a second line when the craft's stages fall short of it. It
// shows only for a route that a stock plan can describe: a start on the surface, in a parking
// orbit or where the vessel is, and an end in low orbit, on the surface or at a flyby.
internal static class StockEstimateLine
{
    // The step a cruise speed is rounded to, in fractions of c, so the speed that follows the
    // budget does not recompute the estimate for a change no shown digit reflects.
    private const double CruiseKeyStep = 1e-6;

    private const string Tooltip =
        "The delta-v the stock Mission Planner needs for this route with this craft: its margin from the game "
        + "settings, the launch and landing losses for the craft's thrust and size, and the stages in the order "
        + "they fire. It follows the burns of the route from where it starts, aerobrakes included, with the map's "
        + "reserve for a landing in air. It leaves out a plane change and the capture into an ellipse at a flyby.";
    private const string QuickPlanTooltip =
        "The delta-v the stock Mission Planner needs for this trip with this craft: its margin from the game "
        + "settings, the launch and landing losses for the craft's thrust and size, and the stages in the order "
        + "they fire. The planner cannot follow this route burn by burn, so this is its own quick plan for the trip, "
        + "with its own orbits and aerobrakes, and it can differ from the total above.";
    private const string ShortTooltip =
        "The part of the Mission Planner estimate that the craft's stages cannot give.";

    // The lines the last Draw showed, so the window can size the footer before it draws it.
    internal static int LineCount { get; private set; }

    private static StockEstimateFigure? _figure;
    private static long _neededKey = long.MinValue;
    private static long _shortKey = long.MinValue;
    private static string _neededText = "";
    private static string _shortText = "";

    // Reads the estimate for this frame. The breakdown uses its steps, so it runs before the text of
    // the route is built.
    internal static StockEstimateFigure? Update(RouteSummary summary, RouteOptions options, InterstellarSection? leg)
    {
        StockEstimateFigure? figure = null;
        try
        {
            if (RouteOf(summary, options, leg) is { } route)
                figure = StockEstimate.Get(in route);
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("stock-estimate-line", ex, static e => $"[DvMap] Mission Planner estimate line failed: {e}");
        }

        _figure = figure;
        return figure;
    }

    internal static void Draw()
    {
        if (_figure is not { } value)
        {
            LineCount = 0;
            return;
        }

        long neededKey = (long)Math.Round(Math.Clamp(value.Needed, -1e15, 1e15));
        if (neededKey != _neededKey)
        {
            _neededKey = neededKey;
            _neededText = StockEstimateMath.NeededLine(value.Needed);
        }
        bool showsShort = StockEstimateMath.ShowsShort(value.Short);
        if (showsShort)
        {
            long shortKey = (long)Math.Round(Math.Clamp(value.Short, -1e15, 1e15));
            if (shortKey != _shortKey)
            {
                _shortKey = shortKey;
                _shortText = StockEstimateMath.ShortLine(value.Short);
            }
        }

        ConsoleStyle.PushValueFont();
        ImGui.TextColored(in ConsoleStyle.TextMuted, _neededText);
        ConsoleWidgets.ItemTooltip((value.Steps != null ? Tooltip : QuickPlanTooltip).AsSpan());
        if (showsShort)
        {
            ImGui.TextColored(in ConsoleStyle.Danger, _shortText);
            ConsoleWidgets.ItemTooltip(ShortTooltip.AsSpan());
        }
        ConsoleStyle.PopFont();
        LineCount = showsShort ? 2 : 1;
    }

    // The route in the terms of a stock plan, null when a stock plan cannot describe it. A vessel
    // between two star systems is past the start of every plan.
    private static EstimateRoute? RouteOf(RouteSummary summary, RouteOptions options, InterstellarSection? leg)
    {
        if (summary.IsEmpty || summary.Interstellar is { InTransit: true })
            return null;

        StateNode origin = summary.Origin;
        EstimateStart start;
        if (origin.IsYouAreHere)
            start = EstimateStart.Vessel;
        else if (origin.Kind == StateKind.Surface)
            start = EstimateStart.Surface;
        else if (origin.Kind is StateKind.LowOrbit or StateKind.Stationary)
            start = EstimateStart.Orbit;
        else
            return null;

        RouteArrival arrival;
        switch (summary.Target.Kind)
        {
            case StateKind.Surface:
                arrival = RouteArrival.Land;
                break;
            case StateKind.LowOrbit:
                arrival = RouteArrival.Orbit;
                break;
            case StateKind.Intercept:
                arrival = RouteArrival.Flyby;
                break;
            default:
                return null;
        }

        bool interstellar = summary.Interstellar != null;
        double cruiseC = interstellar && leg != null && double.IsFinite(leg.CurrentCruiseSpeed)
            ? Math.Round(leg.CurrentCruiseSpeed / InterstellarMath.SpeedOfLight / CruiseKeyStep) * CruiseKeyStep
            : double.NaN;
        // The delta-v of an interstellar route stays one way on the map, so its estimate does too.
        return new EstimateRoute(origin.Body, start, origin.RadiusFromBody, summary.Target.Body, arrival,
            options.ShowReturnTrip && !interstellar, cruiseC, summary.Steps);
    }

    internal static void Reset()
    {
        _figure = null;
        LineCount = 0;
        _neededKey = long.MinValue;
        _shortKey = long.MinValue;
        _neededText = "";
        _shortText = "";
    }
}
