using System;
using System.Collections.Generic;
using System.Linq;
using Verse;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Workers;
using Settlement_Services.Framework.Workers.Results;

namespace Settlement_Services.Services.Medical
{
    public class ExtendedTreatmentServiceWorker : SettlementServiceWorker
    {
        private const float ExtraConditionFeePct = 0.10f;
        private const string MedicineStockCategory = "SettlementStock_Medicine";

        public override bool PodManifestIsTargetsOnly => true;
        public override string SilverPriceChangedErrorKey => "SettlementServices.Error.ExtendedTreatmentPriceChanged";

        public override ServiceAvailabilityReport CanOffer(SettlementServiceContext ctx)
        {
            if (!(ctx.SelectedTarget is Pawn pawn)) return ServiceAvailabilityReport.Available;
            return MedicalTreatabilityService.FindTreatable(pawn, ctx.SelectedTierKey).Any()
                ? ServiceAvailabilityReport.Available
                : ServiceAvailabilityReport.Unavailable("SettlementServices.Error.NothingToTreat");
        }

        public override IEnumerable<ServiceLineItem> BuildQuoteLineItems(SettlementServiceRequest request) =>
            Enumerable.Empty<ServiceLineItem>();

        public override float BasePriceMultiplierFor(SettlementServiceRequest request) =>
            1f + ExtraFeePct(CountTreatableConditions(request.target?.thing as Pawn, request.selectedTierKey));

        public override IEnumerable<string> GetDisplaySummaryLines(SettlementServiceContext ctx)
        {
            int count = CountTreatableConditions(ctx.SelectedTarget as Pawn, ctx.SelectedTierKey);
            if (count == 0) yield break;

            yield return count == 1
                ? "SettlementServices.Label.ExtendedTreatmentSingleCondition".Translate()
                : "SettlementServices.Label.ExtendedTreatmentAdditionalConditions".Translate(count, ExtraFeePct(count).ToStringPercent());
        }

        public override List<ServiceStockRequirement> GetDynamicStockRequirements(SettlementServiceRequest request)
        {
            var result = new List<ServiceStockRequirement>();
            int amount = CountTreatableConditions(request.target?.thing as Pawn, request.selectedTierKey);
            if (amount > 0)
                result.Add(new ServiceStockRequirement { stockCategoryDefName = MedicineStockCategory, preferredThingDefName = "MedicineIndustrial", amount = amount, playerCanSupply = true });
            return result;
        }

        public override ServiceInputPlan PlanInputs(SettlementServiceRequest request, SettlementServiceQuote quote)
        {
            int count = CountTreatableConditions(request.target?.thing as Pawn, request.selectedTierKey);
            return MedicalInputPlanning.PlanFromCategory(request, MedicineStockCategory, count);
        }

        public override ServiceStartResult Start(ServiceJobContext ctx) => ServiceStartResult.Ok;

        public override ServiceCompletionResult Complete(ServiceJobContext ctx)
        {
            if (ctx.CurrentTarget?.liveThing is Pawn pawn)
            {
                float quality = MedicalQualityService.TreatmentQuality(ctx.ResolveSettlement(), def.category);
                string acceptedTierKey = ctx.Job.acceptedQuote?.selectedTierKey;
                List<MedicalTreatabilityService.TreatableCondition> treatable = MedicalTreatabilityService.FindTreatable(pawn, acceptedTierKey).ToList();

                foreach (MedicalTreatabilityService.TreatableCondition condition in treatable)
                {
                    if (pawn.health.hediffSet.hediffs.Contains(condition.hediff)) Treat(condition, quality);
                }
            }
            return ServiceCompletionResult.Ok();
        }

        public override ServiceCancelResult Cancel(ServiceJobContext ctx, bool playerInitiated) => ServiceCancelResult.Ok();

        private static int CountTreatableConditions(Pawn pawn, string selectedTierKey) =>
            MedicalTreatabilityService.FindTreatable(pawn, selectedTierKey).Count();

        private static float ExtraFeePct(int conditionCount) => ExtraConditionFeePct * Math.Max(0, conditionCount - 1);

        private static void Treat(MedicalTreatabilityService.TreatableCondition condition, float quality)
        {
            if (condition.action == MedicalTreatabilityService.TreatmentAction.TendOnly)
                condition.hediff.Tended(quality, 1f);
            else
                HealthUtility.Cure(condition.hediff);
        }
    }
}
