using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Framework.Compatibility;
using Verse;

namespace Settlement_Services.Services.Land
{
    internal static class LandPlotParties
    {
        internal static ILandPlotTransport Optional => SettlementServicesCompatibilityRegistry.LandPlotTransport;

        internal static ILandPlotTransport For(Caravan caravan) =>
            Optional?.Handles(caravan) == true ? Optional : null;

        internal static bool IsVehicle(Pawn pawn) => Optional?.IsVehicle(pawn) == true;

        internal static IEnumerable<Pawn> Members(Caravan caravan) => caravan == null ? Enumerable.Empty<Pawn>()
            : For(caravan)?.Members(caravan) ?? caravan.PawnsListForReading;

        internal static IEnumerable<Pawn> PlotVehicles(Map map) =>
            map == null ? Enumerable.Empty<Pawn>() : Optional?.PlotVehicles(map) ?? Enumerable.Empty<Pawn>();

        internal static IEnumerable<Pawn> InventoryOwners(Caravan caravan) => Members(caravan)
            .Where(pawn => pawn is { Dead: false, Destroyed: false } && pawn.inventory?.innerContainer != null)
            .DistinctBy(pawn => pawn.inventory.innerContainer);

        internal static Pawn PayoutCarrier(Thing stack, Caravan caravan)
        {
            var candidates = InventoryOwners(caravan).ToList();
            return For(caravan) is { } transport ? transport.PayoutCarrier(stack, caravan, candidates)
                : CaravanInventoryUtility.FindPawnToMoveInventoryTo(stack, candidates, null);
        }

        internal static void Recache(Caravan caravan)
        {
            if (For(caravan) is { } transport) transport.Recache(caravan);
            else caravan.RecacheInventory();
        }
    }
}
