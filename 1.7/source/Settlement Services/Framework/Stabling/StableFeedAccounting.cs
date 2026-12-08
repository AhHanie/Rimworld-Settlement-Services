using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Settlement_Services.Domain;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework.Stock;

namespace Settlement_Services.Framework.Stabling
{
    internal static class StableFeedAccounting
    {
        internal static void Advance(SettlementServicesWorldComponent domain, StableBookingRecord booking, Settlement provider)
        {
            int now = Find.TickManager.TicksGame;
            if (booking.StartTick < 0 || booking.Recovering || booking.Settled || now <= booking.AccountedTick) return;

            int elapsed = now - booking.AccountedTick;
            Pawn[] animals = booking.Animals.InnerListForReading.Where(p => !p.Dead && !p.Destroyed).OrderBy(p => p.thingIDNumber).ToArray();
            double[] rates = animals.Select(p => StableFeedAllocator.DailyNeed(p) / GenDate.TicksPerDay).ToArray();
            double[] demand = rates.Select(rate => rate * elapsed).ToArray();
            if (demand.Any(amount => amount > StableFeedAllocator.Tolerance))
            {
                int horizon = (int)Math.Max(elapsed, (long)booking.StartTick + booking.QuotedTicks - booking.AccountedTick);
                double[] billed = IssueFeed(domain, booking, provider, animals, rates, demand, elapsed, horizon);
                bool shortage = false;
                for (int a = 0; a < animals.Length; a++)
                {
                    double missing = demand[a] - billed[a];
                    if (missing <= StableFeedAllocator.Tolerance) continue;
                    shortage = true;
                    Need_Food need = animals[a].needs.food;
                    need.CurLevel = Math.Max(0, need.CurLevel - (float)missing);
                }

                booking.Shortage = shortage;
                if (shortage && !booking.ShortageReported)
                {
                    booking.ShortageReported = true;
                    Messages.Message("SettlementServices.Stabling.Shortage".Translate(booking.ProviderLabel),
                        MessageTypeDefOf.CautionInput, historical: false);
                }
            }
            else booking.Shortage = false;

            booking.AccountedTick = now;
        }

        private static double[] IssueFeed(SettlementServicesWorldComponent domain, StableBookingRecord booking, Settlement provider,
            Pawn[] animals, double[] rates, double[] demand, int elapsed, int horizon)
        {
            var issuedNutrition = new double[animals.Length];
            var supplies = new List<StableFeedSupply>();
            foreach (StableFeedRecord feed in booking.Feed)
            {
                ThingDef food = DefDatabase<ThingDef>.GetNamedSilentFail(feed.DefName);
                if (food == null) continue;
                int reserved = domain.AvailableStableReservation(booking, feed.DefName);
                double portions = feed.Portions + reserved;
                if (portions > StableFeedAllocator.Tolerance)
                    supplies.Add(new StableFeedSupply { Food = food, Portions = portions });
            }

            // Keep compatible stock available over the remaining quoted stay. Splitting the
            // resulting ration by elapsed time keeps a flexible diet from using a specialist's feed.
            double[] horizonDemand = rates.Select(rate => rate * horizon).ToArray();
            double[,] allocation = StableFeedAllocator.Allocate(animals, horizonDemand, supplies, out double[] unmet);
            double scale = (double)elapsed / horizon;
            if (horizon != elapsed && unmet.Any(amount => amount > StableFeedAllocator.Tolerance))
            {
                allocation = StableFeedAllocator.Allocate(animals, demand, supplies, out _);
                scale = 1;
            }
            ApplyAllocations(domain, booking, provider, animals, supplies, allocation, scale, issuedNutrition, useReservations: true);

            double[] remaining = demand.Select((amount, a) => Math.Max(0, amount - issuedNutrition[a])).ToArray();
            if (!SettlementServicesWorldComponent.CanProvideStabling(provider)
                || remaining.All(amount => amount <= StableFeedAllocator.Tolerance)) return issuedNutrition;

            supplies = StableFeedAllocator.OfferedFood(provider).Select(food => new StableFeedSupply
            {
                Food = food,
                Portions = SettlementStockService.GetAvailableStock(provider, food),
            }).Where(s => s.Portions > 0).ToList();
            allocation = StableFeedAllocator.Allocate(animals, remaining, supplies, out _);
            ApplyAllocations(domain, booking, provider, animals, supplies, allocation, 1, issuedNutrition, useReservations: false);
            return issuedNutrition;
        }

        private static void ApplyAllocations(SettlementServicesWorldComponent domain, StableBookingRecord booking, Settlement provider,
            Pawn[] animals, List<StableFeedSupply> supplies, double[,] allocation, double scale, double[] issuedNutrition, bool useReservations)
        {
            for (int f = 0; f < supplies.Count; f++)
            {
                ThingDef food = supplies[f].Food;
                double wanted = 0;
                for (int a = 0; a < animals.Length; a++) wanted += allocation[a, f] * scale;
                if (wanted <= StableFeedAllocator.Tolerance) continue;

                StableFeedRecord feed = booking.Feed.Find(entry => entry.DefName == food.defName);
                if (feed == null)
                {
                    feed = new StableFeedRecord { DefName = food.defName, UnitPrice = StableFeedAllocator.Price(food) };
                    booking.Feed.Add(feed);
                }

                int units = StableFeedAllocator.WholeUnits(Math.Max(0, wanted - feed.Portions));
                if (units > 0)
                {
                    int debited = useReservations ? domain.ConsumeStableReservation(booking, feed, units)
                        : domain.ConsumeUnreservedStableStock(provider, food, units);
                    feed.Portions += debited;
                    booking.IssuedValue += debited * (useReservations ? feed.UnitPrice : StableFeedAllocator.Price(food));
                }

                double covered = Math.Min(1, feed.Portions / wanted);
                for (int a = 0; a < animals.Length; a++)
                    if (allocation[a, f] > 0)
                        issuedNutrition[a] += allocation[a, f] * scale * covered * StableFeedAllocator.Nutrition(animals[a], food);
                feed.Portions = Math.Max(0, feed.Portions - wanted * covered);
            }
        }
    }
}
