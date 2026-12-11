using System;
using Brutal.ImGuiApi;
using DeltaVMap.Core;
using DeltaVMap.Dv;
using DeltaVMap.Mission;
using DeltaVMap.Route;
using KSA;

namespace DeltaVMap.Render;

// What the map knows about the mission of the craft it plans for. Goal is the route the mission
// asks for. GoalEndOnMap is the end of the node the map resolved for the goal, null when it has
// none. GoalOnMap is true when the map can select the goal, now or after it reveals the body.
// GoalBodyKnown is true when the loaded universe holds the mission body.
internal readonly record struct MissionContext(
    MissionHost? Host,
    MissionSnapshot? Mission,
    MissionRouteGoal? Goal,
    RouteEnd? GoalEndOnMap,
    bool GoalOnMap,
    bool GoalBodyKnown);

// The mission block of the route panel: the next goal of the vessel's mission or a button that
// selects its route, and the buttons that hand the selected route to the stock Mission Planner
// (REPLACE MISSION, ADD AS STOP) or open the planner. Below the vehicle bar it adds the probe core
// power of an uncrewed vessel in flight.
//
// Update runs every frame before the panel draws. The probe power reader caches and throttles its
// own reads, and the strings are built when what they show changes.
internal sealed class MissionSection
{
    // The plain probe power line under the vehicle bar. Stock warns only shortly before a probe
    // core runs out of power.
    internal const bool ShowProbePower = true;

    // The Mission Planner estimate line under the route total of the footer.
    internal const bool ShowStockEstimate = true;

    // Two cruise speeds closer than this, relative, are the same plan.
    private const double CruiseMatchTolerance = 1e-6;

    private const string MissionRouteTooltip =
        "Select the route of this vessel's mission: its next stop, its arrival and its trip.";
    private const string ReturnTooltip =
        "Plans a trip home when the route goes to the Mission Planner. The delta-v of an interstellar route stays one way.";
    private const string ProbeTooltip =
        "A snapshot of the power balance now: the charge stored aboard over the draw minus the supply. "
        + "Sunlight, attitude and the loads switched on change it. Every battery aboard counts.";
    private const string EditedText = "THE PLAN WAS EDITED IN THE MISSION PLANNER, CHANGE IT THERE";

    private const string ReplaceTooltipBase =
        "Write this route as the vessel's quick plan in the stock Mission Planner and open it: destination, arrival "
        + "and trip, and the cruise speed of an interstellar route. It replaces the steps of the plan.";
    private const string AddTooltipBase =
        "Add the body of this route as a stop before the trip home of the vessel's mission plan and open the stock "
        + "Mission Planner. The other steps of the plan stay as they are.";
    private const string EditorTooltip = " It is one undo step.";
    private const string FlightTooltip = " In flight there is no undo.";
    private const string FromHereTooltip = " The plan starts where the vessel is now.";
    private const string LowOrbitTooltip = " The start body of the plan is the stock LOW ORBIT mission.";
    private const string PlannerTooltip = "Open or close the stock Mission Planner of this vessel.";

    // Indexed by WriteTooltipIndex.
    private static readonly string[] ReplaceTooltips = BuildTooltips(ReplaceTooltipBase);
    private static readonly string[] AddTooltips = BuildTooltips(AddTooltipBase);

    private static readonly string SlowCruiseText = FormattableString.Invariant(
        $"A STOCK MISSION CRUISES AT {MissionRoutes.MinCruiseSpeedC} C OR FASTER");

    private readonly record struct FooterKey(int State, int Drain, long Seconds);

    private readonly record struct MissionLineKey(MissionRouteGoal Goal, RouteArrival Arrival, bool LowOrbit, int StopNumber, int StopCount);

    private RouteOptions? _options;
    private RouteSummary? _summary;
    private MissionContext _context;
    private bool _shown;
    private bool _interstellar;
    private bool _inTransit;
    private RouteEnd _end;
    private double _cruiseC = double.NaN;
    private HandoffOffer? _offer;

    private FooterKey? _footerKey;
    private string _footerText = "";
    private MissionTone _footerTone;

    private MissionLineKey? _missionLineKey;
    private string _missionLine = "";
    private (string BodyId, bool Known)? _noteKey;
    private string _noteText = "";

    // A probe power line under the vehicle bar.
    public bool HasFooterLine => _shown && _footerKey.HasValue;

    public bool IsMissionRoute { get; private set; }

    // MISSION ROUTE was clicked this frame.
    public bool MissionRouteRequested { get; private set; }

    // The hand-off a button asked for this frame. MapWindow has RunRequestedHandoff run it after
    // the panel draw, as it applies MISSION ROUTE there.
    private HandoffRequest? _request;

    // The RETURN TRIP row of an interstellar route changed the route options this frame.
    public bool OptionsChanged { get; private set; }

    public void Reset()
    {
        _options = null;
        _context = default;
        _missionLineKey = null;
        _noteKey = null;
        MissionRouteRequested = false;
        _request = null;
        OptionsChanged = false;
        ClearRoute();
    }

    // Runs the hand-off a button asked for this frame. True when it wrote the vessel's plan.
    public bool RunRequestedHandoff()
    {
        if (_request is not { } request)
            return false;
        _request = null;
        return PlannerHandoff.Run(in request);
    }

    public void Update(RouteSummary? summary, RouteOptions options, InterstellarSection? leg, in MissionContext context)
    {
        MissionRouteRequested = false;
        _request = null;
        OptionsChanged = false;
        _options = options;
        _context = context;
        try
        {
            if (summary == null || summary.IsEmpty)
            {
                ClearRoute();
                return;
            }
            UpdateRoute(summary, options, leg, in context);
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("mission-panel", $"[DvMap] Mission panel update failed: {ex}");
            ClearRoute();
        }
    }

    private void UpdateRoute(RouteSummary summary, RouteOptions options, InterstellarSection? leg, in MissionContext context)
    {
        _summary = summary;
        _shown = true;
        _interstellar = summary.Interstellar != null;
        _inTransit = summary.Interstellar is { InTransit: true };
        _end = MissionRouteResolver.EndOf(summary.Target.Kind);
        _cruiseC = _interstellar && leg != null ? leg.CurrentCruiseSpeed / InterstellarMath.SpeedOfLight : double.NaN;

        IsMissionRoute = MissionRoutes.IsMissionRoute(context.Goal, context.GoalEndOnMap, summary.Target.Body.Id, _end, options.ShowReturnTrip)
            && CruiseMatches(context.Mission);
        _offer = !IsMissionRoute && context.Host is { } host ? PlannerHandoff.Offer(in host, summary.Target.Body, _end) : null;

        UpdateFooter(in context);
    }

    // The panel's cruise speed and the plan's are the same plan, or there is nothing to compare.
    private bool CruiseMatches(MissionSnapshot? mission)
    {
        if (!_interstellar || _inTransit || mission is not { } m || double.IsNaN(_cruiseC) || double.IsNaN(m.CruiseSpeedC))
            return true;
        double ours = Math.Clamp(_cruiseC, MissionRoutes.MinCruiseSpeedC, MissionRoutes.MaxCruiseSpeedC);
        double plan = Math.Clamp(m.CruiseSpeedC, MissionRoutes.MinCruiseSpeedC, MissionRoutes.MaxCruiseSpeedC);
        return Math.Abs(ours - plan) <= CruiseMatchTolerance * plan;
    }

    private void ClearRoute()
    {
        _shown = false;
        _summary = null;
        IsMissionRoute = false;
        _offer = null;
        _footerKey = null;
    }

    // The probe core power of an uncrewed vessel in flight.
    private void UpdateFooter(in MissionContext context)
    {
        if (!ShowProbePower || context.Host is not { InEditor: false, Vehicle: { } vehicle } || !IsUncrewed(vehicle)
            || ProbePower.Read(vehicle) is not { State: not ProbeState.None } reading)
        {
            _footerKey = null;
            return;
        }

        var key = new FooterKey((int)reading.State, (int)reading.Drain, Format.DurationKey(reading.RemainingSeconds));
        if (_footerKey != key)
        {
            _footerKey = key;
            (_footerText, _footerTone) = MissionText.ProbeLine(in reading);
        }
    }

    private static bool IsUncrewed(Vehicle vehicle)
    {
        ReadOnlySpan<IVASeat> seats = vehicle.Crew;
        for (int i = 0; i < seats.Length; i++)
        {
            if (seats[i].AssignedKittenHash != KeyHash.Zero)
                return false;
        }
        return true;
    }

    // Under the "Click a body" text when nothing is selected.
    public void DrawNoRoute()
    {
        try
        {
            if (_context.Goal is { } goal)
            {
                if (_context.GoalOnMap)
                    DrawMissionRouteButton();
                else
                    ConsoleUi.StatusText(NoteText(goal));
            }
            if (_context.Host.HasValue)
                DrawPlannerButton();
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("mission-panel-draw-none", $"[DvMap] Mission panel draw without a route failed: {ex}");
        }
    }

    public void DrawBody()
    {
        if (!_shown || _summary == null || _options == null)
            return;
        try
        {
            DrawBodyRows(_summary, _options);
        }
        catch (Exception ex)
        {
            LogHelper.WarnOnce("mission-panel-draw", $"[DvMap] Mission panel draw failed: {ex}");
        }
    }

    private void DrawBodyRows(RouteSummary summary, RouteOptions options)
    {
        ImGui.Separator();
        ConsoleWidgets.RegionHeader("MISSION".AsSpan());

        if (_context.Goal is { } goal)
        {
            if (IsMissionRoute)
                ConsoleUi.StatusText(MissionLine(goal), StatusTone.Positive);
            else if (_context.GoalOnMap)
                DrawMissionRouteButton();
            else
                ConsoleUi.StatusText(NoteText(goal));
        }

        // The route options of an interstellar route hide the return toggle, because its delta-v
        // stays one way, so the trip of the plan gets its own row here.
        if (_interstellar)
        {
            if (ConsoleUi.CheckboxRow("RETURN TRIP".AsSpan(), "DvmMissionReturn".AsSpan(), ref options.ShowReturnTrip))
                OptionsChanged = true;
            ConsoleWidgets.ItemTooltip(ReturnTooltip.AsSpan());
        }

        if (_interstellar && !_inTransit && _cruiseC < MissionRoutes.MinCruiseSpeedC)
            ConsoleUi.StatusText(SlowCruiseText);

        DrawHandoffRows(summary, options);
    }

    private void DrawMissionRouteButton()
    {
        if (ConsoleWidgets.Button("MISSION ROUTE".AsSpan()))
            MissionRouteRequested = true;
        ConsoleWidgets.ItemTooltip(MissionRouteTooltip.AsSpan());
    }

    // Each button shows only for a route its write can take. A route REPLACE MISSION cannot take
    // shows why in its place, and ADD AS STOP still shows when it can take the route.
    private void DrawHandoffRows(RouteSummary summary, RouteOptions options)
    {
        if (_context.Host is not { } host)
            return;
        if (_offer is { } offer)
        {
            if (offer.Refusal != null)
            {
                ConsoleUi.StatusText(offer.Refusal);
            }
            else if (!offer.CanReplace && !offer.CanAddStop)
            {
                ConsoleUi.StatusText(EditedText);
            }
            else
            {
                Astronomical target = summary.Target.Body;
                if (offer.CanReplace && offer.ReplaceRefusal != null)
                {
                    ConsoleUi.StatusText(offer.ReplaceRefusal);
                }
                else if (offer.CanReplace)
                {
                    MissionWrite write = MissionRoutes.PlanFor(target.Id, offer.StartId, offer.HomeId, _end, options.ShowReturnTrip, _interstellar, _cruiseC);
                    int tip = WriteTooltipIndex(offer.InEditor, offer.FromHere, write.Destination == MissionGoal.LowOrbit);
                    if (ConsoleWidgets.Button("REPLACE MISSION".AsSpan()))
                        _request = new HandoffRequest(HandoffAction.Replace, host, write, offer.FromHere);
                    ConsoleWidgets.ItemTooltip(ReplaceTooltips[tip].AsSpan());
                }
                if (offer.CanAddStop)
                {
                    if (ConsoleWidgets.Button("ADD AS STOP".AsSpan()))
                        _request = new HandoffRequest(HandoffAction.AddStop, host, MissionRoutes.StopFor(target.Id, _end), offer.FromHere);
                    ConsoleWidgets.ItemTooltip(AddTooltips[WriteTooltipIndex(offer.InEditor, offer.FromHere, false)].AsSpan());
                }
            }
        }
        DrawPlannerButton();
    }

    private void DrawPlannerButton()
    {
        if (_context.Host is not { } host)
            return;
        bool open = PlannerHandoff.PlannerOpen();
        if (ConsoleWidgets.Button((open ? "CLOSE MISSION PLANNER" : "OPEN MISSION PLANNER").AsSpan()))
            _request = new HandoffRequest(HandoffAction.TogglePlanner, host, default, false);
        ConsoleWidgets.ItemTooltip(PlannerTooltip.AsSpan());
    }

    private static int WriteTooltipIndex(bool inEditor, bool fromHere, bool lowOrbit)
    {
        return (inEditor ? 4 : 0) + (fromHere ? 2 : 0) + (lowOrbit ? 1 : 0);
    }

    private static string[] BuildTooltips(string text)
    {
        var tips = new string[8];
        for (int i = 0; i < tips.Length; i++)
        {
            bool inEditor = (i & 4) != 0;
            bool fromHere = (i & 2) != 0;
            bool lowOrbit = (i & 1) != 0;
            tips[i] = text + (fromHere ? FromHereTooltip : "") + (lowOrbit ? LowOrbitTooltip : "") + (inEditor ? EditorTooltip : FlightTooltip);
        }
        return tips;
    }

    // The probe power line under the vehicle bar, one line in the value font.
    public void DrawFooterLine()
    {
        if (!HasFooterLine)
            return;
        ConsoleStyle.PushValueFont();
        switch (_footerTone)
        {
            case MissionTone.Positive:
                ImGui.TextColored(in ConsoleStyle.Positive, _footerText);
                break;
            case MissionTone.Pending:
                ImGui.TextColored(in ConsoleStyle.Pending, _footerText);
                break;
            case MissionTone.Danger:
                ImGui.TextColored(in ConsoleStyle.Danger, _footerText);
                break;
            default:
                ImGui.TextColored(in ConsoleStyle.TextMuted, _footerText);
                break;
        }
        ConsoleStyle.PopFont();
        ConsoleWidgets.ItemTooltip(ProbeTooltip.AsSpan());
    }

    // A plan with steps names the arrival of its next stop; a plan without steps the arrival of
    // its quick fields.
    private string MissionLine(in MissionRouteGoal goal)
    {
        MissionSnapshot? mission = _context.Mission;
        MissionStepGoal? steps = mission?.Steps;
        RouteArrival arrival = steps.HasValue ? MissionRoutes.ArrivalOf(goal.End) : mission?.Arrival ?? MissionRoutes.ArrivalOf(goal.End);
        bool lowOrbit = steps is { } s ? s.Kind == StepGoalKind.LowOrbit : mission is { Destination: MissionGoal.LowOrbit };
        var key = new MissionLineKey(goal, arrival, lowOrbit, steps?.StopNumber ?? 0, steps?.StopCount ?? 0);
        if (_missionLineKey != key)
        {
            _missionLineKey = key;
            _missionLine = "THE VESSEL'S MISSION: " + MissionText.Summary(in goal, arrival, key.LowOrbit, key.StopNumber, key.StopCount);
        }
        return _missionLine;
    }

    private string NoteText(in MissionRouteGoal goal)
    {
        (string BodyId, bool Known) key = (goal.BodyId ?? "", _context.GoalBodyKnown);
        if (_noteKey != key)
        {
            _noteKey = key;
            string id = key.BodyId.ToUpperInvariant();
            _noteText = key.Known
                ? "THE MAP HAS NO ROUTE TO THE MISSION BODY " + id
                : "THE MISSION GOES TO " + id + ", WHICH IS NOT IN THIS SYSTEM";
        }
        return _noteText;
    }
}
