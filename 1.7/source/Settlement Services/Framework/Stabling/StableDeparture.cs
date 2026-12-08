using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Settlement_Services.Domain;
using Settlement_Services.Framework.Compat.VehicleFramework;
using Settlement_Services.Framework.Custody;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Dto;

namespace Settlement_Services.Framework.Stabling
{
    internal static class StableDeparture
    {
        internal const string InvalidSelectionKey = "SettlementServices.Stabling.InvalidSelection";
        internal const string NeedsBoardingKey = "SettlementServices.Stabling.LastOwner";

        internal static bool IsVisiting(Caravan caravan, Settlement settlement) =>
            settlement != null && !settlement.Destroyed && IsStationary(caravan)
            && caravan.Tile == settlement.Tile && CaravanVisitUtility.SettlementVisitedNow(caravan) == settlement;

        internal static bool IsStationary(Caravan caravan) =>
            CaravanOwnershipRules.IsStationaryPlayerCaravan(caravan)
            && (!VehicleFrameworkAdapter.IsVehicleCaravan(caravan) || VehicleFrameworkAdapter.IsStationaryVehicleCaravan(caravan));

        internal static List<Pawn> Candidates(Caravan caravan, Settlement settlement, IReadOnlyCollection<Thing> targets, int excludingJobId = -1)
        {
            if (targets.Count == 0 || !IsVisiting(caravan, settlement)) return new List<Pawn>();
            return caravan.pawns.InnerListForReading.Where(p => p != null && !p.Destroyed && !p.Dead
                && p.RaceProps.Animal && p.Faction == Faction.OfPlayer && p.holdingOwner == caravan.pawns
                && !(p.carryTracker?.CarriedThing is Pawn) && !targets.Contains(p)
                && !SettlementServicesWorldComponent.Current.IsTargetReserved(p, excludingJobId))
                .OrderBy(p => p.thingIDNumber).ToList();
        }

        internal static string Validate(SettlementServiceDef def, SettlementServiceRequest request)
        {
            bool hasCustody = def.Worker.RequiresTargetCustody && !request.targets.NullOrEmpty();
            bool inPerson = request.channel == RequestChannel.InPerson;
            if (!hasCustody) return request.stableAnimals.NullOrEmpty() ? null : InvalidSelectionKey;
            Caravan caravan = request.negotiator?.GetCaravan();
            return Validate(caravan, inPerson ? request.settlement : null,
                request.targets.Select(t => t.thing).ToList(), request.stableAnimals);
        }

        internal static string Validate(Caravan caravan, Settlement settlement, IReadOnlyCollection<Thing> targets,
            IReadOnlyCollection<Pawn> animals, int excludingJobId = -1)
        {
            if (animals != null && animals.Count > 0)
            {
                List<Pawn> candidates = Candidates(caravan, settlement, targets, excludingJobId);
                if (animals.Distinct().Count() != animals.Count || animals.Any(p => !candidates.Contains(p)))
                    return InvalidSelectionKey;
            }

            List<Pawn> departing = targets.OfType<Pawn>().Concat(animals ?? System.Array.Empty<Pawn>()).ToList();
            string block = CaravanOwnershipRules.GetDepartureBlockKey(caravan, departing, settlement, settlement != null);
            return block != null && RequiredAnimals(caravan, settlement, targets, departing).Count > 0 ? NeedsBoardingKey : block;
        }

        internal static List<Pawn> RequiredAnimals(Caravan caravan, Settlement settlement, IReadOnlyCollection<Thing> targets,
            IReadOnlyCollection<Pawn> departing)
        {
            var none = new List<Pawn>();
            if (CaravanOwnershipRules.GetDepartureBlockKey(caravan, departing, settlement, settlement != null) == null) return none;
            List<Pawn> remaining = Candidates(caravan, settlement, targets).Where(p => !departing.Contains(p)).ToList();
            return CaravanOwnershipRules.GetDepartureBlockKey(caravan, departing.Concat(remaining).ToList(), settlement, settlement != null) == null
                ? remaining : none;
        }
    }
}
