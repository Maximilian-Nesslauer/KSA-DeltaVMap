using System.Runtime.CompilerServices;
using KSA;

namespace DeltaVMap.Mission;

// The only class that names the types of KSA.CommsMissionCheck, which game builds before
// 2026.12.16.6121 do not have. The runtime resolves the types of a method when it first compiles
// it, so on such a build the mod works as long as nothing here except IsAvailable is called.
// NoInlining keeps the calls out of the methods that call them.
internal static class StockSignalCheck
{
    internal static readonly bool IsAvailable = typeof(PartTree).Assembly.GetType("KSA.CommsMissionCheck") != null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static CraftReach Check(PartTree tree, Celestial body, Astronomical stationBody)
    {
        CommsBodyCheck check = CommsMissionCheck.CheckBody(tree, body);
        switch (check.Status)
        {
            case CommsMissionCheckStatus.NoAntenna:
                return CraftReach.NoAntenna;
            case CommsMissionCheckStatus.Checked when ReferenceEquals(body, stationBody):
                return CraftReach.StationBody;
            case CommsMissionCheckStatus.Checked:
                return check.Body.Reach switch
                {
                    SignalReach.Always => CraftReach.Always,
                    SignalReach.PartOfOrbit => CraftReach.PartOfOrbit,
                    _ => CraftReach.Never,
                };
            default:
                return CraftReach.None;
        }
    }

    // The game's own explanation of the check, in the language of the game.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static string Explanation() => LStrings.VehicleMissionTooltipComms.Format();
}
