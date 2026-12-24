using System.Runtime.CompilerServices;
using DeltaVMap.Mission;
using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace DeltaVMap.HarnessTests;

// Checks the signal reach of a controlled stock vehicle: each reach of the stock check arrives as
// the reach the map shows, and there is no reading without a craft, with the Require Signal rule
// off, or for a star. On a game build without KSA.CommsMissionCheck every reading is empty.
public sealed class SignalReachTest : IHarnessTest
{
    private const string Tag = "[dvmap-signal-reach]";
    private const string SaveId = "Gemini7";

    public string Name => "dvmap-signal-reach";

    public int Run(HeadlessSession session)
    {
        CelestialSystem system = session.System;
        if (DefaultVehicleSaves.FindSave(SaveId) is not VehicleSave save || system.HomeBody is not Celestial home)
        {
            HarnessLog.Line($"{Tag} FAIL: needs the default vehicle '{SaveId}' and a home body.");
            return 1;
        }

        HashSet<string> preexisting = TestSupport.CollectVehicleIds(system);
        GameRules rules = Universe.Rules;
        bool requireSignal = rules.RequireSignal;
        CommsRules comms = rules.Comms;
        bool ok = true;
        try
        {
            Orbit orbit = VehicleSpawner.CircularCci(home, home.MeanRadius + 500_000.0, Universe.GetElapsedTime());
            Vehicle vehicle = VehicleSpawner.SpawnFromSaveData(save.VehicleSaveData, system, home, "DvMapSignalReachTest", orbit,
                SpawnOptions.Default);
            rules.RequireSignal = true;

            // GetTypes throws when a type of the mod cannot load on this game build.
            ok &= Check("every type of the mod loads", typeof(SignalReachReader).Assembly.GetTypes().Length > 0);

            Program.ControlledVehicle = null;
            ok &= Check("no controlled craft gives no reading", Fresh(home) == default);

            Program.ControlledVehicle = vehicle;
            if (StockSignalCheck.IsAvailable)
            {
                ok &= CheckAgainstStock(vehicle, home, rules);
            }
            else
            {
                HarnessLog.Line($"{Tag} this game build has no stock check");
                ok &= Check("the home body has no reading", Fresh(home) == default);
            }

            rules.RequireSignal = false;
            ok &= Check("the rule off gives no reading", Fresh(home) == default);
        }
        catch (Exception ex)
        {
            HarnessLog.Line($"{Tag} FAIL: {ex}");
            ok = false;
        }
        finally
        {
            rules.RequireSignal = requireSignal;
            rules.Comms = comms;
            Program.ControlledVehicle = null;
            SignalReachReader.Reset();
            TestSupport.DespawnNewVehicles(system, preexisting);
        }

        HarnessLog.Line($"{Tag} {TestSupport.Verdict(ok)}");
        return ok ? 0 : 1;
    }

    // Kept apart, because an older game build cannot compile a method that names the stock types.
    // No lambda or local function may capture a local of a stock type either, because the closure
    // class would then have a field of that type and fail to load.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CheckAgainstStock(Vehicle vehicle, Celestial home, GameRules rules)
    {
        rules.Comms = CommsRulesLibrary.NewGame with { RangeScale = 1f, GroundStationScale = 1f, LinkBudget = false };
        CommsBodyCheck atHome = CommsMissionCheck.CheckBody(vehicle.Parts, home);
        bool ok = Check(FormattableString.Invariant($"the vehicle has an antenna, range {atHome.Range / 1e9:F3} Gm"),
            atHome.Status == CommsMissionCheckStatus.Checked && atHome.Range > 0.0);
        double baseRange = atHome.Range;
        ok &= Check("the home body carries the ground stations",
            Fresh(home) == new SignalReading(CraftReach.StationBody, home.Id));

        if (!ok || FindOtherBody(home) is not { } body)
            return Check("the system has a body beside the home body", false);
        DistanceSpan span = CommsMissionCheck.SpanBetween(home, body);
        ok &= CheckReach("beyond the farthest distance", span.Farthest * 1.1, CraftReach.Always);
        ok &= CheckReach("between nearest and farthest", (span.Nearest + span.Farthest) * 0.5, CraftReach.PartOfOrbit);
        ok &= CheckReach("below the nearest distance", span.Nearest * 0.5, CraftReach.Never);

        // The last reading is Never, and a longer range must not show before the interval is over.
        rules.Comms = rules.Comms with { RangeScale = (float)(span.Farthest * 1.1 / baseRange) };
        ok &= Check("a reading is kept within the interval", SignalReachReader.Get(body).Reach == CraftReach.Never);
        Thread.Sleep(1100);
        ok &= Check("a reading is renewed after the interval", SignalReachReader.Get(body).Reach == CraftReach.Always);

        ok &= Check("a star or barycenter gives no reading",
            home.Parent is Astronomical root and not Celestial && Fresh(root) == default);
        ok &= Check("the explanation of the game is there", StockSignalCheck.Explanation().Length > 0);
        return ok;

        bool CheckReach(string what, double range, CraftReach expected)
        {
            rules.Comms = rules.Comms with { RangeScale = (float)(range / baseRange) };
            SignalReading reading = Fresh(body);
            return Check($"a range {what} of '{body.Id}' reads {reading.Reach}", reading == new SignalReading(expected, home.Id));
        }
    }

    // A planet beside the home body, whose nearest and farthest distance differ.
    private static Celestial? FindOtherBody(Celestial home)
    {
        foreach (IOrbiter sibling in home.Parent.Children)
        {
            if (sibling is Celestial body && !ReferenceEquals(body, home) && body.Orbit != null && body.Orbit.IsBound())
                return body;
        }
        return null;
    }

    private static SignalReading Fresh(Astronomical body)
    {
        SignalReachReader.Reset();
        return SignalReachReader.Get(body);
    }

    private static bool Check(string what, bool pass)
    {
        HarnessLog.Line($"{Tag} TEST {what} => {TestSupport.Verdict(pass)}");
        return pass;
    }
}
