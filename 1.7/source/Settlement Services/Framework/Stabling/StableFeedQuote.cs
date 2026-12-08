using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Stock;

namespace Settlement_Services.Framework.Stabling
{
    internal sealed class StableFeedQuote
    {
        internal const string ShortageKey = "SettlementServices.Stabling.FeedUnavailable";
        internal const string ChangedKey = "SettlementServices.Stabling.QuoteChanged";
        internal const string DebtKey = "SettlementServices.Stabling.DebtBlocksBooking";

        internal Pawn[] Animals;
        internal double DailyNutrition;
        internal int Prepayment;
        internal bool PriceOverflow;
        internal List<ThingDefCountClass> Feed;
        internal Pawn[] Uncovered;

        internal static StableFeedQuote Build(SettlementServiceRequest request, int duration, List<ThingDefCountClass> workerStock)
        {
            Pawn[] animals = request.stableAnimals.OrderBy(p => p.thingIDNumber).ToArray();
            double[] rates = animals.Select(StableFeedAllocator.DailyNeed).ToArray();
            double[] demand = rates.Select(rate => rate * Math.Max(0, duration) / GenDate.TicksPerDay).ToArray();
            var supplies = demand.Any(amount => amount > StableFeedAllocator.Tolerance)
                ? StableFeedAllocator.OfferedFood(request.settlement).Select(food => new StableFeedSupply
                {
                    Food = food,
                    Portions = SettlementStockService.GetAvailableStock(request.settlement, food)
                        - (workerStock.Find(count => count.thingDef == food)?.count ?? 0),
                }).Where(s => s.Portions > 0).ToList()
                : new List<StableFeedSupply>();

            double[,] portions = StableFeedAllocator.Allocate(animals, demand, supplies, out double[] unmet);
            var feed = new List<ThingDefCountClass>();
            for (int f = 0; f < supplies.Count; f++)
            {
                double total = 0;
                for (int a = 0; a < animals.Length; a++) total += portions[a, f];
                int units = StableFeedAllocator.WholeUnits(total);
                if (units > 0) feed.Add(new ThingDefCountClass(supplies[f].Food, units));
            }

            double price = feed.Sum(item => item.count * StableFeedAllocator.Price(item.thingDef));
            return new StableFeedQuote
            {
                Animals = animals,
                DailyNutrition = rates.Sum(),
                Feed = feed,
                Prepayment = StableFeedAllocator.Silver(price),
                PriceOverflow = StableFeedAllocator.RoundedSilver(price) > int.MaxValue,
                Uncovered = animals.Where((_, a) => unmet[a] > StableFeedAllocator.Tolerance).ToArray(),
            };
        }

        internal static bool Matches(SettlementServiceQuote shown, SettlementServiceQuote fresh)
        {
            StableFeedQuote left = shown.Stabling;
            StableFeedQuote right = fresh.Stabling;
            if (left == null || right == null) return left == right;
            return shown.totalCost == fresh.totalCost && left.Prepayment == right.Prepayment
                && shown.expectedDurationTicks.ToStringTicksToPeriod() == fresh.expectedDurationTicks.ToStringTicksToPeriod()
                && left.DailyNutrition.ToString("0.###") == right.DailyNutrition.ToString("0.###")
                && left.Animals.SequenceEqual(right.Animals)
                && left.Feed.Count == right.Feed.Count
                && left.Feed.Zip(right.Feed, (a, b) => a.thingDef == b.thingDef && a.count == b.count).All(equal => equal);
        }
    }
}
