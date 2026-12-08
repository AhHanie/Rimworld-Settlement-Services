using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Stock;

namespace Settlement_Services.Framework.Stabling
{
    internal sealed class StableFeedSupply
    {
        internal ThingDef Food;
        internal double Portions;
    }

    internal static class StableFeedAllocator
    {
        internal const double Tolerance = 1e-8;
        private static readonly string[] FeedCategories =
        {
            "SettlementStock_AnimalFeed", "SettlementStock_Plantmatter", "SettlementStock_Meat", "SettlementStock_Food",
        };

        internal static double DailyNeed(Pawn pawn)
        {
            float rate = pawn.needs?.food?.FoodFallPerTickAssumingCategory(HungerCategory.Fed, ignoreMalnutrition: true) ?? 0f;
            return rate > 0f && !float.IsInfinity(rate) ? (double)rate * GenDate.TicksPerDay : 0d;
        }

        internal static double Nutrition(Pawn eater, ThingDef food)
        {
            if (food.IsDrug || !CaravanPawnsNeedsUtility.CanEatForNutritionEver(food, eater)) return 0;
            double nutrition = food.GetStatValueAbstract(StatDefOf.Nutrition);
            if (ModsConfig.BiotechActive && food.IsRawHumanFood()) nutrition *= eater.GetStatValue(StatDefOf.RawNutritionFactor);
            return nutrition > 0 && !double.IsInfinity(nutrition) ? nutrition : 0;
        }

        internal static IEnumerable<ThingDef> OfferedFood(Settlement settlement) =>
            FeedCategories.Select(DefDatabase<SettlementStockCategoryDef>.GetNamedSilentFail)
                .Where(category => category != null)
                .SelectMany(category => SettlementStockService.ThingDefsFor(settlement, category)
                    .OrderBy(food => food.defName == "Hay" ? 0 : 1).ThenBy(food => food.defName, StringComparer.Ordinal))
                .Distinct();

        internal static int WholeUnits(double portions) => (int)Math.Min(int.MaxValue, Math.Ceiling(portions - Tolerance));
        internal static double RoundedSilver(double value) => Math.Round(Math.Round(value, 7), MidpointRounding.AwayFromZero);
        internal static int Silver(double value) => (int)Math.Min(int.MaxValue, RoundedSilver(value));
        internal static double Price(ThingDef food) => (double)(decimal)food.BaseMarketValue;

        internal static double[,] Allocate(IReadOnlyList<Pawn> animals, double[] demand, IReadOnlyList<StableFeedSupply> supplies,
            out double[] unmet)
        {
            int animalCount = animals.Count;
            int foodCount = supplies.Count;
            var nutrition = new double[animalCount, foodCount];
            var alternatives = new int[animalCount];
            for (int a = 0; a < animalCount; a++)
                for (int f = 0; f < foodCount && demand[a] > Tolerance; f++)
                {
                    nutrition[a, f] = Nutrition(animals[a], supplies[f].Food);
                    if (nutrition[a, f] > 0) alternatives[a]++;
                }

            int[] order = Enumerable.Range(0, animalCount).OrderBy(a => alternatives[a]).ToArray();
            var assigned = new double[animalCount, foodCount];
            double[] available = supplies.Select(s => s.Portions).ToArray();
            double[] remaining = (double[])demand.Clone();
            unmet = remaining;
            foreach (int a in order)
                for (int f = 0; f < foodCount && remaining[a] > Tolerance; f++)
                {
                    if (nutrition[a, f] <= 0 || available[f] <= Tolerance) continue;
                    double take = Math.Min(available[f], remaining[a] / nutrition[a, f]);
                    assigned[a, f] = take;
                    available[f] -= take;
                    remaining[a] -= take * nutrition[a, f];
                }

            if (order.Any(a => remaining[a] > Tolerance && alternatives[a] > 0) && alternatives.Any(count => count > 1))
                return Reallocate(demand, supplies, nutrition, order, out unmet);
            return assigned;
        }

        // Each variable represents portions of one food given to one animal. Slack variables let
        // simplex start at zero and reassign shared food while maximizing the fraction of demand met.
        private static double[,] Reallocate(double[] demand, IReadOnlyList<StableFeedSupply> supplies,
            double[,] nutrition, int[] order, out double[] unmet)
        {
            int animalCount = demand.Length;
            int foodCount = supplies.Count;
            var pairs = new List<(int animal, int food)>();
            foreach (int a in order)
                for (int f = 0; f < foodCount; f++)
                    if (nutrition[a, f] > 0) pairs.Add((a, f));

            int rows = animalCount + foodCount;
            int vars = pairs.Count + rows;
            var tableau = new double[rows + 1, vars + 1];
            var basis = new int[rows];
            for (int row = 0; row < rows; row++)
            {
                basis[row] = pairs.Count + row;
                tableau[row, basis[row]] = 1;
                tableau[row, vars] = row < animalCount ? 1 : supplies[row - animalCount].Portions;
            }
            for (int col = 0; col < pairs.Count; col++)
            {
                (int a, int f) = pairs[col];
                double fraction = nutrition[a, f] / demand[a];
                tableau[a, col] = fraction;
                tableau[animalCount + f, col] = 1;
                tableau[rows, col] = -fraction;
            }

            // Bland's rule makes degenerate pivots deterministic and avoids cycling.
            while (true)
            {
                int enter = 0;
                while (enter < vars && tableau[rows, enter] >= -Tolerance) enter++;
                if (enter == vars) break;

                int leave = -1;
                double bestRatio = double.PositiveInfinity;
                for (int row = 0; row < rows; row++)
                {
                    if (tableau[row, enter] <= Tolerance) continue;
                    double ratio = tableau[row, vars] / tableau[row, enter];
                    if (leave >= 0 && ratio >= bestRatio - Tolerance
                        && (ratio > bestRatio + Tolerance || basis[row] > basis[leave])) continue;
                    leave = row;
                    bestRatio = ratio;
                }
                if (leave < 0) break;

                double pivot = tableau[leave, enter];
                for (int col = 0; col <= vars; col++) tableau[leave, col] /= pivot;
                for (int row = 0; row <= rows; row++)
                {
                    if (row == leave) continue;
                    double factor = tableau[row, enter];
                    if (factor == 0) continue;
                    for (int col = 0; col <= vars; col++) tableau[row, col] -= factor * tableau[leave, col];
                }
                basis[leave] = enter;
            }

            var result = new double[animalCount, foodCount];
            unmet = (double[])demand.Clone();
            for (int row = 0; row < rows; row++)
            {
                if (basis[row] >= pairs.Count) continue;
                (int a, int f) = pairs[basis[row]];
                result[a, f] = Math.Max(0, tableau[row, vars]);
                unmet[a] -= result[a, f] * nutrition[a, f];
            }
            return result;
        }
    }
}
