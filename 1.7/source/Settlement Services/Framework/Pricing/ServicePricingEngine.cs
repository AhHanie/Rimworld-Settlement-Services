using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Settlement_Services.Framework.Compatibility;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Investment;
using Settlement_Services.Framework.Specialty;
using Settlement_Services;

namespace Settlement_Services.Framework.Pricing
{
    public class ServicePricingContext : IServicePricingContext
    {
        public static readonly ServicePricingContext Current = new ServicePricingContext();

        public float TotalPlayerWealth =>
            Find.Maps.Where(m => m.IsPlayerHome).Sum(m => m.wealthWatcher.WealthTotal) +
            Find.WorldObjects.Caravans.Sum(c => c.PlayerWealthForStoryteller);

        public float DifficultyMultiplier
        {
            get
            {
                DifficultyDef def = Find.Storyteller?.difficultyDef;
                if (def != null && ModSettings.Current.difficultyMultiplierOverrides.TryGetValue(def.defName, out float overridden))
                    return overridden;

                SettlementServiceDifficultyExtension ext = def?.GetModExtension<SettlementServiceDifficultyExtension>();
                if (ext != null) return ext.settlementPriceMultiplier;
                if (def != null && def.isCustom) return Find.Storyteller.difficulty.threatScale;
                return 1f;
            }
        }

        public float WealthPriceScalePct => ModSettings.Current.wealthPriceScalePct;

        public float ReputationModifierPct(Faction faction) =>
            faction == null ? 0f : GoodwillBands.DiscountPctFor(faction.PlayerGoodwill);
    }

    public static class ServicePricingEngine
    {
        public static SettlementServiceQuote Finalize(SettlementServiceDef def, SettlementServiceRequest request, List<ServiceLineItem> workerLineItems, List<ServiceLineItem> passThroughLineItems = null)
        {
            IServicePricingContext ctx = ServicePricingContext.Current;
            float wealthScaleAddition = def.Worker.WealthScaleAdditionFor(request);
            float minimumCostMultiplier = def.Worker.MinimumCostMultiplierFor(request);
            float scaled = ScaledCost(def, ctx.TotalPlayerWealth, ctx.DifficultyMultiplier, ctx.WealthPriceScalePct, wealthScaleAddition, minimumCostMultiplier);
            scaled *= def.Worker.BasePriceMultiplierFor(request);

            var lineItems = new List<ServiceLineItem>(workerLineItems);
            bool includeWorkerCharges = def.Worker.PercentageModifiersIncludeWorkerCharges;
            float modifierBase = includeWorkerCharges ? scaled + workerLineItems.Where(li => !li.isModifier).Sum(li => li.amount) : scaled;
            Settlement settlement = request.settlement;
            Faction faction = settlement?.Faction;

            AddPctModifier(lineItems, modifierBase, settlement != null ? SettlementSpecialtyService.TotalPriceModifierPct(settlement, def) : 0f, "SettlementServices.LineItem.SpecialtyModifier");
            AddPctModifier(lineItems, modifierBase, ctx.ReputationModifierPct(faction), "SettlementServices.LineItem.ReputationModifier");
            AddPctModifier(lineItems, modifierBase, settlement != null ? -SettlementInvestmentService.CurrentDiscountPct(settlement) : 0f, "SettlementServices.LineItem.InvestmentDiscount");

            ServicePriorityTierDef tier = ResolveTier(def, request.selectedTierKey);
            AddPctModifier(lineItems, modifierBase, tier?.costSurchargePct ?? 0f, "SettlementServices.LineItem.PriorityTier");

            float coreSubtotal = lineItems.Aggregate(scaled, (acc, li) => acc + li.amount);
            AddNegotiatorDiscount(lineItems, coreSubtotal, includeWorkerCharges ? 0 : def.minimumCost, request.negotiator);

            float preMarketTotal = Mathf.Max(includeWorkerCharges ? 0 : def.minimumCost, lineItems.Aggregate(scaled, (acc, li) => acc + li.amount));

            var compatibilityContext = new CompatibilityQuoteContext(def, request, lineItems, Mathf.RoundToInt(preMarketTotal));
            SettlementServicesCompatibilityRegistry.ModifyQuote(compatibilityContext);
            int serviceCost = def.Worker.EnforceMinimumAfterCompatibility
                ? Mathf.Max(def.minimumCost, compatibilityContext.totalCost)
                : compatibilityContext.totalCost;

            long passThroughTotal = 0;
            if (!passThroughLineItems.NullOrEmpty())
            {
                foreach (ServiceLineItem passThrough in passThroughLineItems)
                {
                    lineItems.Add(passThrough);
                    passThroughTotal += passThrough.amount;
                }
            }

            long total = serviceCost + passThroughTotal;
            if (total > int.MaxValue) return SettlementServiceQuote.Invalid("SettlementServices.Stabling.PriceTooHigh");

            return new SettlementServiceQuote
            {
                lineItems = lineItems,
                totalCost = (int)System.Math.Max(0, total),
                selectedTierKey = request.selectedTierKey,
                expectedDurationTicks = EffectiveDuration(def, request, settlement, tier),
            };
        }

        private static void AddPctModifier(List<ServiceLineItem> lineItems, float scaled, float pct, string labelKey)
        {
            if (Mathf.Approximately(pct, 0f)) return;
            lineItems.Add(new ServiceLineItem(labelKey, Mathf.RoundToInt(scaled * pct), isModifier: true));
        }

        private static void AddNegotiatorDiscount(List<ServiceLineItem> lineItems, float coreSubtotal, float minimumCost, Pawn negotiator)
        {
            float pct = NegotiatorDiscount.DiscountPctFor(negotiator);
            if (Mathf.Approximately(pct, 0f)) return;

            int maxReduction = Mathf.Max(0, Mathf.RoundToInt(coreSubtotal - minimumCost));
            int reduction = Mathf.Min(maxReduction, Mathf.RoundToInt(coreSubtotal * pct));
            if (reduction <= 0) return;

            int level = NegotiatorDiscount.EffectiveSocialLevel(negotiator);
            lineItems.Add(new ServiceLineItem("SettlementServices.LineItem.NegotiatorSocialDiscount", -reduction, isModifier: true, labelArgument: level.ToString()));
        }

        internal static float ScaledCost(SettlementServiceDef def, float wealth, float difficultyMultiplier, float wealthPriceScalePct, float wealthScaleAddition = 0f, float minimumCostMultiplier = 1f)
        {
            float wealthDerivedCost = (def.wealthScale + wealthScaleAddition) * WealthScaling.EffectiveWealth(wealth) * wealthPriceScalePct * (def.difficultyScaling ? difficultyMultiplier : 1f);
            return Mathf.Max(def.minimumCost * minimumCostMultiplier, wealthDerivedCost);
        }

        internal static ServicePriorityTierDef ResolveTier(SettlementServiceDef def, string tierKey) =>
            tierKey != null ? def.priorityTiers?.Find(t => t.key == tierKey) : null;

        private static int EffectiveDuration(SettlementServiceDef def, SettlementServiceRequest request, Settlement settlement, ServicePriorityTierDef tier)
        {
            int? finalDuration = def.Worker.ExpectedDurationTicksFor(request);
            if (finalDuration.HasValue) return Mathf.Max(1, finalDuration.Value);

            float specialtyOffset = settlement != null ? SettlementSpecialtyService.TotalDurationMultiplierOffset(settlement, def) : 0f;
            float tierMultiplier = tier?.durationMultiplier ?? 1f;
            float workerMultiplier = def.Worker.DurationMultiplierFor(request);
            float combined = tierMultiplier * workerMultiplier * Mathf.Max(0.1f, 1f + specialtyOffset);
            int baseDuration = def.Worker.BaseDurationTicksFor(request) ?? def.duration;
            if (baseDuration <= 0) return 0;
            return Mathf.Max(1, Mathf.RoundToInt(baseDuration * combined));
        }
    }
}
