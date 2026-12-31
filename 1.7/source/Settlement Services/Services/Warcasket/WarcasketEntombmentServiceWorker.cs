using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Settlement_Services.Domain;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework;
using Settlement_Services.Framework.Compat.Pirates;
using Settlement_Services.Framework.Compatibility;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Registry;
using Settlement_Services.Framework.Stabling;
using Settlement_Services.Framework.Stock;
using Settlement_Services.Framework.Validation;
using Settlement_Services.Framework.Workers;
using Settlement_Services.Framework.Workers.Results;

namespace Settlement_Services.Services.Warcasket
{
    public sealed class WarcasketEntombmentServiceWorker : SettlementServiceWorker
    {
        internal const string ChangedKey = "SettlementServices.Warcasket.QuoteChanged";
        internal const string MaterialChargeKey = "SettlementServices.Warcasket.MaterialCharge";
        private const string UnavailableKey = "SettlementServices.Warcasket.Unavailable";
        private const string MissingPartsKey = "SettlementServices.Warcasket.MissingParts";
        private const string InvalidFitKey = "SettlementServices.Warcasket.InvalidFit";
        private const string InvalidTargetKey = "SettlementServices.Warcasket.InvalidTarget";
        private const string MustVisitKey = "SettlementServices.Warcasket.MustVisit";
        private const string MissingStockKey = "SettlementServices.Warcasket.MissingStock";

        public override bool EnforceMinimumAfterCompatibility => true;
        public override bool HoldsStockUntilCompletion => true;
        public override string SilverPriceChangedErrorKey => ChangedKey;

        public override ServiceAvailabilityReport CanOffer(SettlementServiceContext ctx)
        {
            string error = ValidateProvider(ctx.Settlement);
            return error == null ? ServiceAvailabilityReport.Available : ServiceAvailabilityReport.Unavailable(error);
        }

        public override string GetTargetBlockReason(Thing target) =>
            TargetBlockReason(target, SettlementServicesWorldComponent.Current);

        private static string TargetBlockReason(Thing target, SettlementServicesWorldComponent domain, int excludingJobId = -1)
        {
            if (target is not Pawn pawn || pawn.Destroyed || pawn.Dead || pawn.Downed || pawn.InMentalState
                || !pawn.RaceProps.Humanlike || pawn.Faction != Faction.OfPlayer || !pawn.IsColonist || pawn.IsSlave || pawn.IsPrisoner
                || !pawn.DevelopmentalStage.Adult() || pawn.apparel == null || pawn.health?.hediffSet == null || pawn.story?.traits == null)
                return InvalidTargetKey;

            PiratesWarcasketAdapter adapter = PiratesWarcasketAdapter.Current;
            if (adapter == null) return UnavailableKey;
            if (adapter.IsWearingWarcasket(pawn)) return "SettlementServices.Warcasket.AlreadyWearing";
            if (domain.IsTargetReserved(pawn, excludingJobId) || domain.AllJobs.Any(job => job.jobId != excludingJobId
                && job.status == ServiceJobStatus.Reserved && job.Targets.Any(snapshot => snapshot?.liveThing == pawn)))
                return "SettlementServices.Error.TargetAlreadyInUse";
            return null;
        }

        public override IEnumerable<ServiceDisplayOption> GetDisplayOptions(SettlementServiceContext ctx)
        {
            foreach (WarcasketPart part in AvailableParts(ctx.SelectedTarget as Pawn, ctx.Settlement).OrderBy(part => part.Role))
            {
                yield return new ServiceDisplayOption
                {
                    key = part.Key,
                    groupKey = "SettlementServices.Warcasket.Group." + part.Role,
                    label = part.Def.LabelCap,
                    description = PiratesWarcasketAdapter.Current.PartDescription(part.Def),
                    groupColumnCount = 2,
                };
            }
        }

        internal IEnumerable<WarcasketPart> AvailableParts(Pawn pawn, Settlement settlement)
        {
            if (pawn == null || settlement?.Faction?.def == null || GetTargetBlockReason(pawn) != null)
                return Enumerable.Empty<WarcasketPart>();

            TechLevel tech = settlement.Faction.def.techLevel;
            return WarcasketCatalog.Parts.Where(part => part.Tech <= tech && part.Fits(pawn)
                && DefDatabase<ThingDef>.GetNamedSilentFail(part.Def.defName) == part.Def).OrderBy(part => part.Def.LabelCap.ToString());
        }

        private static WarcasketPart[] SelectedParts(SettlementServiceRequest request) =>
            WarcasketCatalog.ResolveSelection(request.selectedOptionKeys, request.settlement?.Faction?.def?.techLevel ?? TechLevel.Undefined);

        public override List<ServiceStockRequirement> GetDynamicStockRequirements(SettlementServiceRequest request) =>
            WarcasketMaterials.Requirements(SelectedParts(request)) ?? new List<ServiceStockRequirement>();

        public override string ValidateRequest(SettlementServiceRequest request)
        {
            string error = ValidateProvider(request.settlement);
            if (error != null) return error;
            Caravan caravan = request.negotiator?.GetCaravan();
            if (request.channel != RequestChannel.InPerson || !StableDeparture.IsVisiting(caravan, request.settlement))
                return MustVisitKey;
            if (request.TargetCount != 1 || !request.targetOptionSelections.NullOrEmpty()) return InvalidTargetKey;
            if (request.warcasketColors is WarcasketColors colors && !colors.IsValid) return "SettlementServices.Warcasket.InvalidColor";
            if (request.playerSuppliedInputs == null || request.playerSuppliedInputs.Any(item => item?.thingDef == null))
                return "SettlementServices.Warcasket.InvalidContribution";
            error = GetTargetBlockReason(request.target?.thing);
            if (error != null) return error;
            if (!caravan.PawnsListForReading.Contains((Pawn)request.target.thing)) return "SettlementServices.Error.TargetNotInCaravan";
            if (request.podDelivery?.enabled == true) return Framework.Delivery.ServicePodDeliveryPlanner.UnavailableKey;
            return null;
        }

        public override string ValidateUnitRequest(SettlementServiceRequest request)
        {
            WarcasketPart[] parts = SelectedParts(request);
            if (parts == null) return MissingPartsKey;
            if (!WarcasketCatalog.Fits((Pawn)request.target.thing, parts)) return InvalidFitKey;
            List<ServiceStockRequirement> bill = WarcasketMaterials.Requirements(parts);
            if (bill == null) return WarcasketMaterials.InvalidBillKey;
            if (!WarcasketMaterials.ValidContributions(request.negotiator.GetCaravan(), request.playerSuppliedInputs, bill))
                return "SettlementServices.Warcasket.InvalidContribution";
            StockAllocationResult allocation = WarcasketMaterials.Allocate(request, bill);
            if (!allocation.Success) return MissingStockKey;
            return WarcasketMaterials.Price(allocation.SettlementSupplied).HasValue ? null : WarcasketMaterials.InvalidBillKey;
        }

        internal IEnumerable<string> MaterialSummary(SettlementServiceRequest request) =>
            WarcasketMaterials.Summary(request, GetDynamicStockRequirements(request));

        internal bool OptionsReady(SettlementServiceRequest request) => SelectedParts(request) != null;

        public override IEnumerable<ServiceLineItem> BuildQuoteLineItems(SettlementServiceRequest request) => Enumerable.Empty<ServiceLineItem>();

        public override IEnumerable<ServiceLineItem> BuildPassThroughLineItems(SettlementServiceRequest request, ServiceBatchAllocationContext batchContext)
        {
            ServiceInputPlan inputs = GetInputPlan(request, batchContext);
            yield return new ServiceLineItem(MaterialChargeKey, WarcasketMaterials.Price(inputs.stockConsumed).Value);
        }

        public override ServiceInputPlan PlanInputs(SettlementServiceRequest request, SettlementServiceQuote quote, ServiceBatchAllocationContext batchContext)
        {
            ServiceInputPlan inputs = GetInputPlan(request, batchContext);
            quote.Warcasket = WarcasketOrder.FromQuote(request, quote, SelectedParts(request), inputs,
                quote.lineItems.Single(item => item.labelKey == MaterialChargeKey).amount);
            return inputs;
        }

        private ServiceInputPlan GetInputPlan(SettlementServiceRequest request, ServiceBatchAllocationContext batchContext) =>
            batchContext.GetOrCreateInputPlan(request, () =>
            {
                StockAllocationResult allocation = WarcasketMaterials.Allocate(request, GetDynamicStockRequirements(request));
                return new ServiceInputPlan { playerSuppliedConsumed = allocation.PlayerSupplied, stockConsumed = allocation.SettlementSupplied };
            });

        public override object BuildAcceptedData(SettlementServiceRequest request, SettlementServiceQuote quote) => quote.Warcasket;

        internal override void PrepareBatchQuote(SettlementServiceRequest request, SettlementServiceQuote quote,
            IReadOnlyList<SettlementServiceQuote> unitQuotes) => quote.Warcasket = unitQuotes.Single().Warcasket;

        public override string QuoteChangeError(SettlementServiceQuote displayed, SettlementServiceQuote fresh) =>
            displayed.Warcasket?.Matches(fresh.Warcasket) == true ? null : ChangedKey;

        public override ServiceConfirmationWarning GetConfirmationWarning(SettlementServiceRequest request)
        {
            if (request.target?.thing is not Pawn pawn || SelectedParts(request) is not WarcasketPart[] parts) return null;
            ThingDef shell = parts[0].Def;
            string warning = "SettlementServices.Warcasket.Confirm".Translate(pawn.LabelShortCap, parts[0].Def.LabelCap,
                parts[2].Def.LabelCap, parts[1].Def.LabelCap);
            string shellDescription = PiratesWarcasketAdapter.Current.PartDescription(shell);
            if (!shellDescription.NullOrEmpty()) warning += "\n\n" + shellDescription;
            if (pawn.WorkTagIsDisabled(WorkTags.Violent))
                warning += "\n\n" + "SettlementServices.Warcasket.ViolenceWarning".Translate(pawn.LabelShortCap);
            return new ServiceConfirmationWarning(warning, destructive: true);
        }

        public override string ValidateBeforeCustody(ServiceJobContext ctx, Caravan caravan)
        {
            Settlement settlement = ctx.ResolveSettlement();
            string error = ValidateOrder(ctx, settlement, out _);
            if (error != null) return error;
            if (!StableDeparture.IsVisiting(caravan, settlement)) return MustVisitKey;
            return EmpireTradePermitAccess.GetBlockReason(settlement, caravan);
        }

        public override ServiceStartResult Start(ServiceJobContext ctx)
        {
            string error = ValidateHeldPawn(ctx, out _, out _, out _);
            return error == null ? ServiceStartResult.Ok : ServiceStartResult.Fail(error);
        }

        public override ServiceTickResult Tick(ServiceJobContext ctx, int ticksSinceLastCall)
        {
            if (ctx.Job.warcasket?.committed == true) return ServiceTickResult.Completed;
            string error = ValidateOrder(ctx, ctx.ResolveSettlement(), out _);
            return error == null ? ServiceTickResult.NoChange : ServiceTickResult.Failed(error);
        }

        public override ServiceCompletionResult Complete(ServiceJobContext ctx)
        {
            if (ctx.Job.warcasket?.committed == true) return ServiceCompletionResult.Ok();
            string error = ValidateHeldPawn(ctx, out Pawn pawn, out WarcasketPart[] parts, out IReadOnlyList<ReservationRecord> reservations);
            if (error != null) return ServiceCompletionResult.Fail(error);
            return WarcasketFitting.TryCommit(ctx, pawn, parts, reservations) ? ServiceCompletionResult.Ok()
                : ServiceCompletionResult.Fail("SettlementServices.Warcasket.FittingFailed");
        }

        public override ServiceCancelResult Cancel(ServiceJobContext ctx, bool playerInitiated) => ServiceCancelResult.Ok();

        internal string ValidateOrder(ServiceJobContext ctx, Settlement settlement, out WarcasketPart[] parts)
        {
            parts = null;
            WarcasketOrder order = ctx.Job.warcasket;
            if (order?.committed == true) return null;
            if (order == null) return MissingPartsKey;
            string error = ValidateProvider(settlement);
            if (error != null) return error;
            if (order.settlementId != settlement.ID || order.providerFactionId != settlement.Faction.GetUniqueLoadID())
                return "SettlementServices.Error.FactionTypeNotEligible";
            parts = WarcasketCatalog.ResolveOrder(order, settlement.Faction.def.techLevel);
            return parts == null ? MissingPartsKey : null;
        }

        private string ValidateHeldPawn(ServiceJobContext ctx, out Pawn pawn, out WarcasketPart[] parts,
            out IReadOnlyList<ReservationRecord> reservations)
        {
            reservations = null;
            pawn = ctx.CurrentTargetThing as Pawn;
            Settlement settlement = ctx.ResolveSettlement();
            string error = ValidateOrder(ctx, settlement, out parts);
            if (error != null) return error;
            WarcasketOrder order = ctx.Job.warcasket;
            if (!ctx.Job.targetInCustody || pawn == null || pawn.thingIDNumber != order.pawnId || pawn.Spawned || pawn.holdingOwner != null
                || !Find.WorldPawns.Contains(pawn)) return InvalidTargetKey;
            error = TargetBlockReason(pawn, ctx.Domain, ctx.Job.jobId);
            if (error != null) return error;
            if (!WarcasketCatalog.Fits(pawn, parts)) return InvalidFitKey;
            Caravan caravan = Find.WorldObjects.Caravans.FirstOrDefault(candidate => candidate.ID == ctx.Job.requesterCaravanId && candidate.IsPlayerControlled);
            IEnumerable<Pawn> party = caravan?.PawnsListForReading ?? Enumerable.Empty<Pawn>();
            error = EmpireTradePermitAccess.GetPartyBlockReason(settlement, party.Append(pawn));
            if (error != null) return error;

            IReadOnlyList<ReservationRecord> heldStock = ctx.Domain.ReservationsForJob(ctx.Job.jobId);
            if (order.purchased == null || heldStock.Count != order.purchased.Count
                || !order.purchased.All(item => item?.thingDef != null && item.count > 0
                    && heldStock.Count(reservation => reservation.stockThingDefName == item.thingDef.defName && reservation.amountReserved == item.count) == 1)
                || !WarcasketOrder.SameCounts(order.contributed, ctx.Job.consumedPlayerSuppliedInputs)) return MissingStockKey;
            reservations = heldStock;
            return null;
        }

        private string ValidateProvider(Settlement settlement)
        {
            if (settlement == null || settlement.Destroyed || !settlement.Spawned || WorldObjectLookup.ResolveSettlement(settlement.ID) != settlement)
                return "SettlementServices.Error.SettlementNoLongerExists";
            if (!SettlementServiceRegistry.IsEnabled(def)) return "SettlementServices.Error.ServiceDisabled";
            if (settlement.Faction?.def == null || settlement.Faction.IsPlayer) return "SettlementServices.Error.FactionTypeNotEligible";
            if (settlement.Faction.HostileTo(Faction.OfPlayer)) return "SettlementServices.Error.FactionHostile";
            if (!SettlementServiceValidator.StructuralEligibility(def, settlement, out string error)
                || !SettlementServiceValidator.GoodwillMet(def, settlement, out error)) return error;
            error = SettlementServicesCompatibilityRegistry.GetRequestBlockReason(settlement);
            if (error != null) return error;
            return WarcasketCatalog.Parts.Count == 0 ? UnavailableKey : null;
        }
    }
}
