using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Settlement_Services.Domain;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework.Compatibility;
using Settlement_Services.Framework.Custody;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Delivery;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Events;
using Settlement_Services.Framework.Payment;
using Settlement_Services.Framework.Pricing;
using Settlement_Services.Framework.Stabling;
using Settlement_Services.Framework.Validation;
using Settlement_Services.Framework.Workers;
using Settlement_Services.Framework.Workers.Results;
using Settlement_Services.Services.Warcasket;

namespace Settlement_Services.Framework
{
    public static class SettlementServiceOrchestrator
    {
        public static SettlementServiceQuote RequestQuote(SettlementServiceRequest request, SettlementServiceDef def)
        {
            if (!ServiceBatchPlanner.TryBuildBatchQuote(def, request, out SettlementServiceQuote quote, out string errorKey))
                return quote ?? SettlementServiceQuote.Invalid(errorKey);
            return quote;
        }

        internal static bool TierGoodwillMet(SettlementServiceDef def, SettlementServiceRequest request, out string errorKey)
        {
            ServicePriorityTierDef tier = ServicePricingEngine.ResolveTier(def, request.selectedTierKey);
            Faction faction = request.settlement?.Faction;
            if (tier != null && tier.minimumGoodwill != int.MinValue && faction != null && faction.PlayerGoodwill < tier.minimumGoodwill)
            {
                errorKey = "SettlementServices.Error.PriorityTierRequiresHigherGoodwill";
                return false;
            }

            errorKey = null;
            return true;
        }

        public static ServiceJobRecord CreateDraftJob(SettlementServiceRequest request, SettlementServiceDef def)
        {
            SettlementServicesWorldComponent domain = SettlementServicesWorldComponent.Current;
            Caravan caravan = request.negotiator?.GetCaravan();
            string requesterFactionLoadId = (caravan?.Faction ?? Faction.OfPlayer)?.GetUniqueLoadID();
            string providerFactionLoadId = request.settlement?.Faction?.GetUniqueLoadID();
            List<TargetSnapshot> snapshots = request.targets.Select(t => t.ToSnapshot()).Where(s => s != null).ToList();
            int quantity = def.EffectiveBatchMode == ServiceBatchMode.Quantity ? Mathf.Max(1, request.quantity) : 1;

            return domain.CreateJob(
                request.settlement.ID,
                request.settlement.Tile,
                def.defName,
                request.channel,
                snapshots,
                quantity,
                caravan?.ID ?? -1,
                requesterFactionLoadId,
                caravan?.LabelCap,
                providerFactionLoadId);
        }

        public static bool AcceptQuote(int jobId, SettlementServiceQuote quote, SettlementServiceRequest request) =>
            AcceptQuote(jobId, quote, request, ServicePaymentSelection.Silver());

        public static bool AcceptQuote(int jobId, SettlementServiceQuote quote, SettlementServiceRequest request, ServicePaymentSelection payment)
        {
            SettlementServicesWorldComponent domain = SettlementServicesWorldComponent.Current;
            ServiceJobRecord job = domain.GetJob(jobId);
            if (job == null || job.status != ServiceJobStatus.Quoted || !quote.IsValid) return false;

            SettlementServiceDef def = DefDatabase<SettlementServiceDef>.GetNamedSilentFail(job.serviceDefName);
            if (def == null) return false;

            if (!ServiceBatchPlanner.TryBuildAcceptancePlan(def, request, out ServiceBatchPlan plan, out string planErrorKey))
            {
                job.lastErrorKey = planErrorKey;
                return false;
            }

            string workerQuoteChange = def.Worker.QuoteChangeError(quote, plan.Quote);
            if (workerQuoteChange != null)
            {
                job.lastErrorKey = workerQuoteChange;
                return false;
            }

            var warcasket = plan.AcceptedWorkerData as WarcasketOrder;
            if (warcasket != null && !warcasket.MatchesDraft(job, request))
            {
                job.lastErrorKey = WarcasketEntombmentServiceWorker.ChangedKey;
                return false;
            }

            if (!StableFeedQuote.Matches(quote, plan.Quote)
                || (plan.Quote.Stabling != null && (job.settlementWorldObjectId != request.settlement.ID
                    || job.requesterCaravanId != request.negotiator?.GetCaravan()?.ID
                    || !job.Targets.Select(target => target.liveThing).SequenceEqual(request.targets.Select(target => target.thing)))))
            {
                job.lastErrorKey = StableFeedQuote.ChangedKey;
                return false;
            }

            IServicePaymentProvider provider = ResolvePaymentProvider(job.requestChannel);
            bool barter = payment != null && payment.IsBarter;
            ServiceBarterBundle barterBundle = null;
            decimal barterValue = 0m;

            if (plan.PodPlan != null)
            {
                if (barter)
                {
                    job.lastErrorKey = ServicePodDeliveryPlanner.RequiresSilverKey;
                    return false;
                }

                if (plan.Quote.totalCost != quote.totalCost || plan.Quote.podDeliveryCost != quote.podDeliveryCost)
                {
                    job.lastErrorKey = ServicePodDeliveryPlanner.QuoteChangedKey;
                    return false;
                }
            }

            if (barter)
            {
                if (plan.Quote.totalCost != quote.totalCost)
                {
                    job.lastErrorKey = "SettlementServices.Error.BarterPriceChanged";
                    return false;
                }

                if (!ServiceBarterTransaction.TryTake(payment, request, plan.Quote.BaseCost, plan.InputPlan.playerSuppliedConsumed, out barterBundle, out barterValue, out string barterErrorKey))
                {
                    job.lastErrorKey = barterErrorKey;
                    return false;
                }
            }
            else if (plan.Quote.totalCost != quote.totalCost && def.Worker.SilverPriceChangedErrorKey is string priceChangedErrorKey)
            {
                job.lastErrorKey = priceChangedErrorKey;
                return false;
            }
            foreach (ThingDefCountClass stockItem in plan.InputPlan.stockConsumed)
                domain.Reserve(jobId, stockItem.thingDef.defName, stockItem.count);

            foreach (ServiceStockReservation reservation in plan.InputPlan.specialStockReservations)
                domain.Reserve(jobId, reservation.stockKey, reservation.amount);

            Caravan caravan = request.negotiator?.GetCaravan();
            List<ServiceBarterHold> materialHolds = null;
            bool silverTaken = false;
            int silverDue = barter ? plan.Quote.stableFeedPrepayment : plan.Quote.totalCost;

            bool Unwind(string errorKey, bool barterAlreadyRestored = false)
            {
                domain.ReleaseAllReservations(jobId);
                domain.DiscardUnpaidStabling(jobId);
                if (materialHolds != null) ServiceBarterTransaction.RestoreHolds(materialHolds, request);
                if (silverTaken) provider.Refund(silverDue, new ServiceJobContext(domain, job));
                if (barter && !barterAlreadyRestored) ServiceBarterTransaction.Restore(barterBundle, request);
                if (job.status == ServiceJobStatus.Reserved)
                {
                    domain.FreezeConsumedPlayerSuppliedInputs(jobId, null);
                    domain.TryTransition(jobId, ServiceJobStatus.Cancelled);
                }
                job.lastErrorKey = errorKey;
                return false;
            }

            if (plan.Quote.Stabling != null && !domain.TryReserveStabling(job, request.settlement, plan.Quote.expectedDurationTicks, plan.Quote.Stabling))
                return Unwind(StableFeedQuote.ShortageKey);

            if (!plan.InputPlan.playerSuppliedConsumed.NullOrEmpty())
            {
                if (!ServiceBarterTransaction.TryHoldMaterials(caravan, request, plan.InputPlan.playerSuppliedConsumed,
                    out materialHolds, out string consumeErrorKey))
                    return Unwind(consumeErrorKey);
            }

            if (!barter || silverDue > 0)
            {
                if (!provider.TryDebit(silverDue, request, out string payErrorKey)) return Unwind(payErrorKey);
                silverTaken = silverDue > 0;
            }

            if (domain.TryTransition(jobId, ServiceJobStatus.Reserved))
            {
                domain.FreezeQuote(jobId, plan.Quote);
                if (plan.PodPlan != null) domain.FreezePodDelivery(jobId, ServicePodDeliveryService.BuildContract(plan.PodPlan, request.settlement));
                domain.FreezeOptionSelections(jobId, request);
                if (plan.AcceptedWorkerData is CraftingProductionPlan productionPlan)
                    domain.FreezeCraftingProductionPlan(jobId, productionPlan);
                if (plan.AcceptedWorkerData is BuildingCommissionPlan buildingPlan)
                    domain.FreezeBuildingCommissionPlan(jobId, buildingPlan);
                if (plan.AcceptedWorkerData is MarketPurchasePlan marketPlan)
                    domain.FreezeMarketPurchasePlan(jobId, marketPlan);
                if (plan.AcceptedWorkerData is Services.Medical.BionicHarvestAcceptedData harvestData)
                    domain.FreezeBionicHarvest(jobId, harvestData);
                domain.FreezeConsumedPlayerSuppliedInputs(jobId, plan.InputPlan.playerSuppliedConsumed);

                if (barter && !ServiceBarterTransaction.TryComplete(barterBundle, request, out string bundleErrorKey))
                    return Unwind(bundleErrorKey, barterAlreadyRestored: true);

                if (materialHolds != null) ServiceBarterTransaction.CommitHolds(materialHolds);
                job.warcasket = warcasket;
                domain.FreezePayment(jobId, barter ? ServicePaymentKind.Barter : ServicePaymentKind.Silver, (float)barterValue);
                return true;
            }

            return Unwind("SettlementServices.Message.RequestFailed");
        }

        public static bool StartJob(int jobId)
        {
            SettlementServicesWorldComponent domain = SettlementServicesWorldComponent.Current;
            ServiceJobRecord job = domain.GetJob(jobId);
            if (job == null || job.status != ServiceJobStatus.Reserved) return false;

            SettlementServiceDef def = DefDatabase<SettlementServiceDef>.GetNamedSilentFail(job.serviceDefName);
            if (def == null)
            {
                FailJob(domain, jobId, "SettlementServices.Error.ServiceNoLongerExists");
                return false;
            }

            Settlement settlement = WorldObjectLookup.ResolveSettlement(job.settlementWorldObjectId);
            string compatibilityBlockReason = SettlementServicesCompatibilityRegistry.GetRequestBlockReason(settlement);
            if (compatibilityBlockReason != null)
            {
                FailJob(domain, jobId, compatibilityBlockReason);
                return false;
            }

            var ctx = new ServiceJobContext(domain, job);
            Caravan caravan = ResolveRequesterCaravan(job);
            string departureBlockReason = def.Worker.ValidateBeforeCustody(ctx, caravan);
            if (departureBlockReason != null)
            {
                FailJob(domain, jobId, departureBlockReason);
                return false;
            }

            StableBookingRecord stable = domain.StableBookingFor(jobId);
            List<Pawn> stableAnimals = null;
            var itemOrigins = stable != null ? new Dictionary<Thing, ThingOwner>() : null;
            if (stable != null && (!def.Worker.RequiresTargetCustody || job.Targets.Count == 0
                || !domain.TryValidateStableStart(stable, job, caravan, settlement, out stableAnimals, out compatibilityBlockReason)))
            {
                FailJob(domain, jobId, compatibilityBlockReason ?? StableDeparture.InvalidSelectionKey);
                return false;
            }

            if (!TargetCustodyService.ValidateTargets(ctx, caravan, out string validationErrorKey))
            {
                FailJob(domain, jobId, validationErrorKey);
                return false;
            }

            if (def.Worker.RequiresTargetCustody)
            {
                if (!TargetCustodyService.TryTakeCustody(ctx, caravan, stable, stableAnimals, itemOrigins, out string custodyErrorKey))
                {
                    FailJob(domain, jobId, custodyErrorKey);
                    return false;
                }

                caravan = ResolveRequesterCaravan(job);
            }

            List<TargetSnapshot> targets = job.Targets.ToList();
            ServiceStartResult result;
            try
            {
                result = StartUnits(def, ctx, targets);
            }
            catch (System.Exception ex) when (stable != null || job.warcasket != null)
            {
                SupportLog.Error($"Job {jobId} could not start: {ex}");
                RollbackStart(domain, def, ctx, caravan, itemOrigins);
                FailJob(domain, jobId, "SettlementServices.Message.RequestFailed");
                return false;
            }

            if (!result.Success)
            {
                RollbackStart(domain, def, ctx, caravan, itemOrigins);
                FailJob(domain, jobId, result.ErrorKey);
                return false;
            }

            if ((stable != null && stableAnimals.Any(pawn => pawn.Destroyed || pawn.Dead || pawn.holdingOwner != stable.Animals
                || !stable.Animals.Contains(pawn))) || !domain.TryTransition(jobId, ServiceJobStatus.Active))
            {
                RollbackStart(domain, def, ctx, caravan, itemOrigins);
                if (stable != null || job.warcasket != null) FailJob(domain, jobId, "SettlementServices.Message.RequestFailed");
                return false;
            }

            TargetCustodyService.CommitCargoTransfer(jobId);
            if (stable != null)
            {
                stable.StartTick = stable.AccountedTick = Find.TickManager.TicksGame;
                if (caravan != null && !caravan.Destroyed)
                {
                    if (caravan.PawnsListForReading.Count == 0) caravan.Destroy();
                    else if (caravan.MassUsage > caravan.MassCapacity)
                        Messages.Message("SettlementServices.Stabling.Overburdened".Translate(), caravan, MessageTypeDefOf.CautionInput, historical: false);
                }
            }

            if (!def.Worker.HoldsStockUntilCompletion)
                foreach (ReservationRecord reservation in domain.ReservationsForJob(jobId))
                    domain.ConsumeReservedStock(jobId, reservation.stockThingDefName);

            int duration = job.acceptedQuote?.expectedDurationTicks ?? def.duration;
            job.expectedCompletionTick = Find.TickManager.TicksGame + duration;

            job.eventTargetIndex = SelectEventTargetIndex(targets);
            ServiceEventRollService.RollAndPresent(domain, def, job, ctx.ForUnitIndex(job.eventTargetIndex));

            if (duration <= 0) SettlementServiceJobScheduler.CompleteJob(domain, def, job, ctx);
            return job.status != ServiceJobStatus.Failed;
        }

        private static ServiceStartResult StartUnits(SettlementServiceDef def, ServiceJobContext ctx, List<TargetSnapshot> targets)
        {
            if (targets.Count == 0) return def.Worker.Start(ctx);
            for (int i = 0; i < targets.Count; i++)
            {
                ServiceStartResult result = def.Worker.Start(ctx.ForTarget(targets[i], i));
                if (!result.Success) return result;
            }
            return ServiceStartResult.Ok;
        }

        private static void RollbackStart(SettlementServicesWorldComponent domain, SettlementServiceDef def, ServiceJobContext ctx,
            Caravan caravan, Dictionary<Thing, ThingOwner> itemOrigins)
        {
            if (itemOrigins != null)
            {
                try { def.Worker.OnJobTerminating(ctx); }
                catch (System.Exception ex) { SupportLog.Warning($"Job {ctx.Job.jobId} could not unwind worker state: {ex}"); }
            }
            TargetCustodyService.ReturnCustody(ctx, caravan, itemOrigins);
            domain.RollbackStabling(ctx.Job.jobId, ResolveRequesterCaravan(ctx.Job) ?? caravan);
            TargetCustodyService.RollbackCargoTransfer(ctx.Job);
        }

        private static int SelectEventTargetIndex(List<TargetSnapshot> targets)
        {
            for (int i = 0; i < targets.Count; i++)
                if (targets[i]?.liveThing is Pawn) return i;
            return -1;
        }

        public static bool CollectJob(int jobId, Caravan collectingCaravan)
        {
            SettlementServicesWorldComponent domain = SettlementServicesWorldComponent.Current;
            ServiceJobRecord job = domain.GetJob(jobId);
            if (job == null || job.status != ServiceJobStatus.AwaitingCollection) return false;
            if (collectingCaravan == null || collectingCaravan.Faction != Faction.OfPlayer) return false;

            var ctx = new ServiceJobContext(domain, job);
            Settlement settlement = ctx.ResolveSettlement();
            if (settlement == null || collectingCaravan.Tile != settlement.Tile) return false;
            if (GetCollectBlockKey(job, collectingCaravan) != null) return false;

            if (!TargetExecutionService.TryFinalize(domain, job)) return false;

            TargetCustodyService.CollectAll(ctx, collectingCaravan);
            if (job.targetInCustody || !job.results.NullOrEmpty()) return false;

            return domain.TryTransition(jobId, ServiceJobStatus.Collected);
        }

        public static string GetCollectBlockKey(ServiceJobRecord job, Caravan collectingCaravan)
        {
            var ctx = new ServiceJobContext(SettlementServicesWorldComponent.Current, job);
            Settlement settlement = ctx.ResolveSettlement();
            if (settlement == null) return "SettlementServices.Error.SettlementNoLongerExists";
            return TargetCustodyService.GetCollectBlockKey(job, collectingCaravan, settlement.Tile);
        }

        private static Caravan ResolveRequesterCaravan(ServiceJobRecord job) =>
            job.requesterCaravanId < 0 ? null : Find.WorldObjects.Caravans.FirstOrDefault(c => c.ID == job.requesterCaravanId);

        public static void CancelJob(int jobId, bool playerInitiated)
        {
            SettlementServicesWorldComponent domain = SettlementServicesWorldComponent.Current;
            ServiceJobRecord job = domain.GetJob(jobId);
            if (job == null) return;

            if (job.status == ServiceJobStatus.Drafted || job.status == ServiceJobStatus.Quoted)
            {
                domain.TryTransition(jobId, ServiceJobStatus.Cancelled);
                return;
            }

            if (job.status != ServiceJobStatus.Reserved && job.status != ServiceJobStatus.Active) return;

            SettlementServiceDef def = DefDatabase<SettlementServiceDef>.GetNamedSilentFail(job.serviceDefName);
            var ctx = new ServiceJobContext(domain, job);

            ServiceCancelResult result = def != null ? def.Worker.Cancel(ctx, playerInitiated) : ServiceCancelResult.Ok();
            if (!result.Success)
            {
                job.lastErrorKey = result.ErrorKey;
                return;
            }

            if (job.acceptedQuote != null && job.warcasket?.committed != true)
            {
                IServicePaymentProvider provider = ResolvePaymentProvider(job.requestChannel);
                int refundAmount = result.RefundLineItems != null
                    ? result.RefundLineItems.Sum(li => li.amount)
                    : job.acceptedQuote.BaseCost;
                if (refundAmount > 0) provider.Refund(refundAmount, ctx);
            }

            ServicePodDeliveryService.RefundSurchargeOnce(job, ctx);

            if (job.warcasket != null)
            {
                ServicePawnCaravanReturn.TryReturnCompletedPawn(ctx);
                RefundConsumedPlayerSuppliedInputsIfApplicable(domain, job, null);
            }
            domain.ReleaseAllReservations(jobId);
            ApplyCancelDisposition(domain, job, result);
            FinishInterruptedStabling(domain, ctx, result.TargetDisposition == ServiceTargetDisposition.Return);
            if (TryRecoverAtHostileWarcasketProvider(ctx, "SettlementServices.Error.CancelledByPlayer")) return;
            RouteToTerminalOrCollectible(domain, job, "SettlementServices.Error.CancelledByPlayer", ServiceJobStatus.Cancelled);
        }

        private static void ApplyCancelDisposition(SettlementServicesWorldComponent domain, ServiceJobRecord job, ServiceCancelResult result)
        {
            if (result.TargetDisposition != ServiceTargetDisposition.RipscanExecution || job.status != ServiceJobStatus.Active) return;

            domain.MarkPendingExecution(job.jobId);
            TargetExecutionService.TryFinalize(domain, job);
        }

        public static bool TryLeaveJobEarly(int jobId)
        {
            SettlementServicesWorldComponent domain = SettlementServicesWorldComponent.Current;
            ServiceJobRecord job = domain.GetJob(jobId);
            if (job == null || job.status != ServiceJobStatus.Active) return false;

            SettlementServiceDef def = DefDatabase<SettlementServiceDef>.GetNamedSilentFail(job.serviceDefName);
            var ctx = new ServiceJobContext(domain, job);
            if (def == null || !def.Worker.CanLeaveEarly(ctx)) return false;

            ServiceCancelResult result = def.Worker.Cancel(ctx, playerInitiated: true);
            if (!result.Success)
            {
                job.lastErrorKey = result.ErrorKey;
                return false;
            }

            domain.ReleaseAllReservations(jobId);
            ServicePodDeliveryService.RefundSurchargeOnce(job, ctx);

            if (result.TargetDisposition != ServiceTargetDisposition.Return)
            {
                ApplyCancelDisposition(domain, job, result);
                domain.FinishStablingService(job, autoReturn: false);
                RouteToTerminalOrCollectible(domain, job, "SettlementServices.Error.LeftEarlyByPlayer", ServiceJobStatus.Cancelled);
                return true;
            }

            Caravan caravan = ResolveRequesterCaravan(job);
            TargetCustodyService.ReturnCustody(ctx, caravan);
            domain.FinishStablingService(job);

            RouteLeftEarly(domain, job);
            return true;
        }

        private static void RouteLeftEarly(SettlementServicesWorldComponent domain, ServiceJobRecord job)
        {
            job.lastErrorKey = "SettlementServices.Error.LeftEarlyByPlayer";

            if (!job.targetInCustody)
            {
                domain.TryTransition(job.jobId, ServiceJobStatus.Cancelled);
                SettlementServiceNotifier.NotifyLeftEarly(job);
                return;
            }

            if (new ServiceJobContext(domain, job).ResolveSettlement() != null)
            {
                domain.TryTransition(job.jobId, ServiceJobStatus.AwaitingCollection);
                SettlementServiceNotifier.NotifyLeftEarlyAwaitingCollection(job);
            }
            else
            {
                domain.TryTransition(job.jobId, ServiceJobStatus.AwaitingCollection);
                TargetCustodyService.QueueHomeDeliveryForJob(domain, job);
                domain.TryTransition(job.jobId, ServiceJobStatus.Collected);
                SettlementServiceNotifier.NotifyDeliveredHome(job);
            }
        }

        private const string CraftingRecipeUnavailableErrorKey = "SettlementServices.Error.CommissionedItemNoLongerAvailable";
        private const string BuildingUnavailableErrorKey = "SettlementServices.Error.BuildingNoLongerAvailable";

        public static void FailJob(SettlementServicesWorldComponent domain, int jobId, string errorKey) =>
            FailJob(domain, jobId, errorKey, 1f);

        public static void FailJob(SettlementServicesWorldComponent domain, int jobId, string errorKey, float refundFraction)
        {
            ServiceJobRecord job = domain.GetJob(jobId);
            if (job == null) return;
            if (job.warcasket != null && ServiceJobStatusMachine.IsTerminal(job.status)) return;

            NotifyWorkerJobTerminating(domain, job);
            var ctx = new ServiceJobContext(domain, job);
            if (job.warcasket != null) ServicePawnCaravanReturn.TryReturnCompletedPawn(ctx);
            RefundConsumedPlayerSuppliedInputsIfApplicable(domain, job, errorKey);
            ApplyRefundAndReleaseReservations(domain, job, refundFraction);
            FinishInterruptedStabling(domain, ctx, autoReturn: !job.executionCommitted);
            if (TryRecoverAtHostileWarcasketProvider(ctx, errorKey)) return;

            bool neverReserved = job.status == ServiceJobStatus.Drafted || job.status == ServiceJobStatus.Quoted;
            RouteToTerminalOrCollectible(domain, job, errorKey, neverReserved ? ServiceJobStatus.Cancelled : ServiceJobStatus.Failed);
        }

        private static void FinishInterruptedStabling(SettlementServicesWorldComponent domain, ServiceJobContext ctx, bool autoReturn)
        {
            if (domain.StableBookingFor(ctx.Job.jobId) == null) return;
            Caravan receiver = null;
            Settlement provider = ctx.ResolveSettlement();
            if (autoReturn)
            {
                if (provider?.Faction?.HostileTo(Faction.OfPlayer) == true)
                    TargetCustodyService.TryCreateRecoveryCaravanAndCollectAll(domain, new List<ServiceJobRecord> { ctx.Job },
                        provider.Tile, out receiver);
                else ServicePawnCaravanReturn.TryReturnCompletedPawn(ctx);
            }
            domain.FinishStablingService(ctx.Job, receiver, autoReturn);
        }

        private static void NotifyWorkerJobTerminating(SettlementServicesWorldComponent domain, ServiceJobRecord job)
        {
            SettlementServiceDef def = DefDatabase<SettlementServiceDef>.GetNamedSilentFail(job.serviceDefName);
            if (def == null || job.status != ServiceJobStatus.Active) return;

            def.Worker.OnJobTerminating(new ServiceJobContext(domain, job));
        }

        private static void ApplyRefundAndReleaseReservations(SettlementServicesWorldComponent domain, ServiceJobRecord job, float refundFraction = 1f)
        {
            var ctx = new ServiceJobContext(domain, job);
            bool refundable = job.warcasket == null || IsUnfittedWarcasketInProgress(job);
            if (refundable && job.acceptedQuote != null && job.acceptedQuote.BaseCost > 0 && refundFraction > 0f)
            {
                IServicePaymentProvider provider = ResolvePaymentProvider(job.requestChannel);
                SettlementServiceDef def = DefDatabase<SettlementServiceDef>.GetNamedSilentFail(job.serviceDefName);
                int? workerRefund = job.status == ServiceJobStatus.Active ? def?.Worker.TerminationRefundFor(ctx) : null;
                int refundAmount = workerRefund ?? Mathf.RoundToInt(job.acceptedQuote.BaseCost * Mathf.Clamp01(refundFraction));
                if (refundAmount > 0) provider.Refund(refundAmount, ctx);
            }

            ServicePodDeliveryService.RefundSurchargeOnce(job, ctx);

            domain.ReleaseAllReservations(job.jobId);
        }

        public static void HandleSettlementDestroyed(SettlementServicesWorldComponent domain, int settlementWorldObjectId, PlanetTile settlementTile)
        {
            if (domain == null || settlementWorldObjectId < 0) return;

            domain.RecordSettlementTileSnapshot(settlementWorldObjectId, settlementTile);

            List<ServiceJobRecord> affectedJobs = domain.JobsForSettlement(settlementWorldObjectId)
                .Where(j => !ServiceJobStatusMachine.IsTerminal(j.status))
                .ToList();
            if (affectedJobs.Count == 0)
            {
                domain.RecoverStablingAt(settlementWorldObjectId);
                return;
            }

            foreach (ServiceJobRecord job in affectedJobs)
            {
                NotifyWorkerJobTerminating(domain, job);
                TargetExecutionService.TryFinalize(domain, job);
                if (job.warcasket != null) RefundConsumedPlayerSuppliedInputsIfApplicable(domain, job, null);
                if (job.executionCommitted)
                {
                    domain.ReleaseAllReservations(job.jobId);
                    ServicePodDeliveryService.RefundSurchargeOnce(job, new ServiceJobContext(domain, job));
                }
                else ApplyRefundAndReleaseReservations(domain, job);
            }

            List<ServiceJobRecord> custodyJobs = affectedJobs.Where(j => j.targetInCustody || !j.results.NullOrEmpty()).ToList();
            List<ServiceJobRecord> emptyJobs = affectedJobs.Where(j => !custodyJobs.Contains(j)).ToList();
            Caravan recoveryCaravan = null;
            if (custodyJobs.Count > 0)
            {
                PlanetTile tile = settlementTile.Valid ? settlementTile : custodyJobs[0].settlementTile;
                bool recovered = TargetCustodyService.TryCreateRecoveryCaravanAndCollectAll(domain, custodyJobs, tile, out recoveryCaravan);

                foreach (ServiceJobRecord job in custodyJobs)
                {
                    job.lastErrorKey = "SettlementServices.Error.SettlementNoLongerExists";
                    domain.TryTransition(job.jobId, ServiceJobStatus.AwaitingCollection);
                    TargetCustodyService.QueueHomeDeliveryForJob(domain, job);
                    domain.TryTransition(job.jobId, ServiceJobStatus.Collected);
                }

                if (recovered) SettlementServiceNotifier.NotifyRecoveryCaravanCreated(custodyJobs[0]);
                else SettlementServiceNotifier.NotifyDeliveredHome(custodyJobs[0]);
            }
            domain.RecoverStablingAt(settlementWorldObjectId, recoveryCaravan);

            foreach (ServiceJobRecord job in emptyJobs)
            {
                job.lastErrorKey = "SettlementServices.Error.SettlementNoLongerExists";
                if (FinishCommittedWarcasket(domain, job)) continue;
                bool neverReserved = job.status == ServiceJobStatus.Drafted || job.status == ServiceJobStatus.Quoted;
                ServiceJobStatus terminalStatus = neverReserved ? ServiceJobStatus.Cancelled : ServiceJobStatus.Failed;
                domain.TryTransition(job.jobId, terminalStatus);
                if (terminalStatus == ServiceJobStatus.Failed) SettlementServiceNotifier.NotifyFailed(job);
            }
        }

        private static void RefundConsumedPlayerSuppliedInputsIfApplicable(SettlementServicesWorldComponent domain, ServiceJobRecord job, string errorKey)
        {
            bool missingRecipe = errorKey == CraftingRecipeUnavailableErrorKey || errorKey == BuildingUnavailableErrorKey;
            if (job.warcasket != null ? !IsUnfittedWarcasketInProgress(job) : !missingRecipe && job.status != ServiceJobStatus.Reserved) return;
            if (job.playerSuppliedInputsRefunded || job.consumedPlayerSuppliedInputs.NullOrEmpty()) return;

            Caravan caravan = ResolveRequesterCaravan(job);
            if (job.warcasket == null && caravan != null)
            {
                CaravanInventoryTransfer.Refund(caravan, job.consumedPlayerSuppliedInputs);
            }
            else
            {
                foreach (Thing thing in CaravanInventoryTransfer.MakeRefundStacks(job.consumedPlayerSuppliedInputs))
                {
                    Pawn carrier = caravan?.IsPlayerControlled == true && !caravan.Destroyed
                        ? CaravanInventoryUtility.FindPawnToMoveInventoryTo(thing, caravan.PawnsListForReading, null) : null;
                    if (carrier?.inventory?.innerContainer.TryAdd(thing, canMergeWithExistingStacks: false) == true) continue;
                    domain.TakeItemCustody(thing);
                    job.results.Add(new TargetSnapshot
                    {
                        kind = TargetKind.Item,
                        liveThing = thing,
                        snapshotLabel = thing.LabelCap,
                        snapshotDefName = thing.def.defName,
                        snapshotQuality = thing.TryGetQuality(out QualityCategory q) ? q : (QualityCategory?)null,
                    });
                }
                caravan?.RecacheInventory();
            }

            domain.MarkPlayerSuppliedInputsRefunded(job.jobId);
        }

        private static bool IsUnfittedWarcasketInProgress(ServiceJobRecord job) => job.warcasket?.committed == false
            && (job.status == ServiceJobStatus.Reserved || job.status == ServiceJobStatus.Active);

        private static bool TryRecoverAtHostileWarcasketProvider(ServiceJobContext ctx, string reasonKey)
        {
            ServiceJobRecord job = ctx.Job;
            if (job.warcasket == null || (!job.targetInCustody && job.results.NullOrEmpty())) return false;
            Settlement settlement = ctx.ResolveSettlement();
            if (settlement?.Faction?.HostileTo(Faction.OfPlayer) != true) return false;

            job.lastErrorKey = reasonKey;
            ctx.Domain.TryTransition(job.jobId, ServiceJobStatus.AwaitingCollection);
            bool recovered = TargetCustodyService.TryCreateRecoveryCaravanAndCollectAll(ctx.Domain, new List<ServiceJobRecord> { job }, settlement.Tile);
            TargetCustodyService.QueueHomeDeliveryForJob(ctx.Domain, job);
            ctx.Domain.TryTransition(job.jobId, ServiceJobStatus.Collected);
            if (recovered) SettlementServiceNotifier.NotifyRecoveryCaravanCreated(job);
            else SettlementServiceNotifier.NotifyDeliveredHome(job);
            return true;
        }

        private static bool FinishCommittedWarcasket(SettlementServicesWorldComponent domain, ServiceJobRecord job)
        {
            if (job.warcasket?.committed != true) return false;
            if (job.status == ServiceJobStatus.Active) domain.TryTransition(job.jobId, ServiceJobStatus.Completed);
            return domain.TryTransition(job.jobId, ServiceJobStatus.Collected);
        }

        private static void RouteToTerminalOrCollectible(SettlementServicesWorldComponent domain, ServiceJobRecord job, string reasonKey, ServiceJobStatus terminalStatus)
        {
            job.lastErrorKey = reasonKey;
            bool holdsSomething = job.targetInCustody || !job.results.NullOrEmpty();

            if (holdsSomething)
            {
                if (new ServiceJobContext(domain, job).ResolveSettlement() != null)
                {
                    domain.TryTransition(job.jobId, ServiceJobStatus.AwaitingCollection);
                    SettlementServiceNotifier.NotifyInterrupted(job);
                }
                else
                {
                    domain.TryTransition(job.jobId, ServiceJobStatus.AwaitingCollection);
                    TargetCustodyService.QueueHomeDeliveryForJob(domain, job);
                    domain.TryTransition(job.jobId, ServiceJobStatus.Collected);
                    SettlementServiceNotifier.NotifyDeliveredHome(job);
                }
                return;
            }

            if (FinishCommittedWarcasket(domain, job)) return;
            domain.TryTransition(job.jobId, terminalStatus);
            if (terminalStatus == ServiceJobStatus.Failed) SettlementServiceNotifier.NotifyFailed(job);
        }

        internal static IServicePaymentProvider ResolvePaymentProvider(RequestChannel channel)
        {
            return channel == RequestChannel.Remote
                ? (IServicePaymentProvider)HomeColonySilverPaymentProvider.Instance
                : CaravanSilverPaymentProvider.Instance;
        }
    }
}
