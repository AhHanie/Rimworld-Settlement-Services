using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld.Planet;
using Verse;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Stock;

namespace Settlement_Services.Services.Warcasket
{
    internal static class WarcasketMaterials
    {
        internal const string InvalidBillKey = "SettlementServices.Warcasket.InvalidBill";

        internal static List<ServiceStockRequirement> Requirements(WarcasketPart[] parts)
        {
            if (parts == null) return null;
            var requirements = new List<ServiceStockRequirement>();
            foreach (var ingredient in parts.SelectMany(part => part.Def.costList).GroupBy(item => item.thingDef)
                .OrderBy(group => group.Key.defName, StringComparer.Ordinal))
            {
                long amount = ingredient.Sum(item => (long)item.count);
                if (amount > int.MaxValue) return null;
                requirements.Add(new ServiceStockRequirement
                {
                    thingDefName = ingredient.Key.defName,
                    amount = (int)amount,
                    playerCanSupply = true,
                });
            }
            return requirements;
        }

        internal static bool ValidContributions(Caravan caravan, IReadOnlyCollection<ThingDefCountClass> contributions,
            List<ServiceStockRequirement> requirements)
        {
            if (contributions == null) return false;
            if (contributions.Count == 0) return true;
            var seen = new HashSet<ThingDef>();
            List<Thing> inventory = CaravanInventoryUtility.AllInventoryItems(caravan);
            foreach (ThingDefCountClass input in contributions)
            {
                if (input?.thingDef == null || input.count <= 0 || !seen.Add(input.thingDef)) return false;
                ServiceStockRequirement requirement = requirements.Find(item => item.thingDefName == input.thingDef.defName);
                if (requirement == null || input.count > requirement.amount
                    || inventory.Where(thing => thing.def == input.thingDef).Sum(thing => (long)thing.stackCount) < input.count) return false;
            }
            return true;
        }

        internal static StockAllocationResult Allocate(SettlementServiceRequest request, List<ServiceStockRequirement> requirements) =>
            requirements == null ? StockAllocationResult.Fail(InvalidBillKey)
                : SettlementStockService.TryAllocate(request.settlement, requirements, request.playerSuppliedInputs);

        internal static int? Price(IEnumerable<ThingDefCountClass> purchased)
        {
            double price = Math.Round(purchased.Sum(item => item.count * (double)item.thingDef.BaseMarketValue));
            return price > int.MaxValue || !double.IsFinite(price) ? null : (int)price;
        }

        internal static IEnumerable<string> Summary(SettlementServiceRequest request, List<ServiceStockRequirement> requirements)
        {
            if (requirements.NullOrEmpty()) yield break;
            yield return "SettlementServices.Warcasket.MaterialBill".Translate();
            foreach (ServiceStockRequirement requirement in requirements)
            {
                ThingDef ingredient = DefDatabase<ThingDef>.GetNamedSilentFail(requirement.thingDefName);
                if (ingredient == null) continue;
                int offered = request.playerSuppliedInputs.Find(item => item.thingDef == ingredient)?.count ?? 0;
                int remainder = requirement.amount - offered;
                int purchased = remainder > 0 ? Math.Min(remainder, SettlementStockService.GetAvailableStock(request.settlement, ingredient)) : 0;
                int shortage = remainder - purchased;
                yield return "SettlementServices.Warcasket.MaterialSplit".Translate(ingredient.LabelCap, requirement.amount, offered, purchased);
                if (shortage > 0) yield return "SettlementServices.Warcasket.MaterialShortage".Translate(ingredient.LabelCap, shortage);
            }
        }
    }
}
