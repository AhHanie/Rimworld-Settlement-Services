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
using Settlement_Services.Framework.Validation;
using Settlement_Services.Framework.Workers;
using Settlement_Services.Framework.Workers.Results;

namespace Settlement_Services.Framework
{
    public static class SettlementServiceOrchestrator
    {
        public static SettlementServiceQuote RequestQuote(SettlementServiceRequest request, SettlementServiceDef def)
        {
            if (!ServiceBatchPlanner.TryBuildBatchQuote(def, request, out SettlementServiceQuote quote, out string errorKey))
                return SettlementServiceQuote.Invalid(errorKey);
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

                if (!ServiceBarterTransaction.TryTake(payment, request, plan.Quote.totalCost, plan.InputPlan.playerSuppliedConsumed, out barterBundle, out barterValue, out string barterErrorKey))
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
            else if (!provider.TryDebit(plan.Quote.totalCost, request, out string payErrorKey))
            {
                job.lastErrorKey = payErrorKey;
                return false;
            }

            void ReturnPayment()
            {
                if (barter) ServiceBarterTransaction.Restore(barterBundle, request);
                else provider.Refund(plan.Quote.totalCost, new ServiceJobContext(domain, job));
            }

            foreach (ThingDefCountClass stockItem in plan.InputPlan.stockConsumed)
                domain.Reserve(jobId, stockItem.thingDef.defName, stockItem.count);

            foreach (ServiceStockReservation reservation in plan.InputPlan.specialStockReservations)
                domain.Reserve(jobId, reservation.stockKey, reservation.amount);

            Caravan caravan = request.negotiator?.GetCaravan();
            if (!plan.InputPlan.playerSuppliedConsumed.NullOrEmpty()
                && !CaravanInventoryTransfer.TryConsume(caravan, plan.InputPlan.playerSuppliedConsumed, out string consumeErrorKey))
            {
                domain.ReleaseAllReservations(jobId);
                ReturnPayment();
                job.lastErrorKey = consumeErrorKey;
                return false;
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
                {
                    AbortReservedJob(domain, job, plan.InputPlan.playerSuppliedConsumed, caravan);
                    job.lastErrorKey = bundleErrorKey;
                    return false;
                }

                domain.FreezePayment(jobId, barter ? ServicePaymentKind.Barter : ServicePaymentKind.Silver, (float)barterValue);
                return true;
            }

            domain.ReleaseAllReservations(jobId);
            if (!plan.InputPlan.playerSuppliedConsumed.NullOrEmpty()) CaravanInventoryTransfer.Refund(caravan, plan.InputPlan.playerSuppliedConsumed);
            ReturnPayment();
            return false;
        }

        private static void AbortReservedJob(SettlementServicesWorldComponent domain, ServiceJobRecord job, List<ThingDefCountClass> consumedInputs, Caravan caravan)
        {
            domain.ReleaseAllReservations(job.jobId);
            if (!consumedInputs.NullOrEmpty()) CaravanInventoryTransfer.Refund(caravan, consumedInputs);
            domain.FreezeConsumedPlayerSuppliedInputs(job.jobId, null);
            domain.TryTransition(job.jobId, ServiceJobStatus.Cancelled);
        }

        public static bool StartJob(int jobId)
        {
            SettlementServicesWorldComponent domain = SettlementServicesWorldComponent.Current;
            ServiceJobRecord job = domain.GetJob(jobId);
            if (job == null || job.status != ServiceJobStatus.Reserved) return false;

            SettlementServiceDef def = DefDatabase<SettlementServiceDef>.GetNamedSilentFail(job.serviceDefName);
            if (def == null) return false;

            Settlement settlement = WorldObjectLookup.ResolveSettlement(job.settlementWorldObjectId);
            string compatibilityBlockReason = SettlementServicesCompatibilityRegistry.GetRequestBlockReason(settlement);
            if (compatibilityBlockReason != null)
            {
                FailJob(domain, jobId, compatibilityBlockReason);
                return false;
            }

            var ctx = new ServiceJobContext(domain, job);
            Caravan caravan = ResolveRequesterCaravan(job);

            if (!TargetCustodyService.ValidateTargets(ctx, caravan, out string validationErrorKey))
            {
                FailJob(domain, jobId, validationErrorKey);
                return false;
            }

            if (def.Worker.RequiresTargetCustody)
            {
                if (!TargetCustodyService.TryTakeCustody(ctx, caravan, out string custodyErrorKey))
                {
                    FailJob(domain, jobId, custodyErrorKey);
                    return false;
                }

                caravan = ResolveRequesterCaravan(job);
            }

            List<TargetSnapshot> targets = job.Targets.ToList();
            ServiceStartResult result = ServiceStartResult.Ok;
            if (targets.Count > 0)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    result = def.Worker.Start(ctx.ForTarget(targets[i], i));
                    if (!result.Success) break;
                }
            }
            else
            {
                result = def.Worker.Start(ctx);
            }

            if (!result.Success)
            {
                TargetCustodyService.ReturnCustody(ctx, caravan);
                TargetCustodyService.RollbackCargoTransfer(job);
                FailJob(domain, jobId, result.ErrorKey);
                return false;
            }

            if (!domain.TryTransition(jobId, ServiceJobStatus.Active))
            {
                TargetCustodyService.ReturnCustody(ctx, caravan);
                TargetCustodyService.RollbackCargoTransfer(job);
                return false;
            }

            TargetCustodyService.CommitCargoTransfer(jobId);

            foreach (string thingDefName in domain.ReservationsForJob(jobId).Select(r => r.stockThingDefName).ToList())
                domain.ConsumeReservedStock(jobId, thingDefName);

            int duration = job.acceptedQuote?.expectedDurationTicks ?? def.duration;
            job.expectedCompletionTick = Find.TickManager.TicksGame + duration;

            job.eventTargetIndex = SelectEventTargetIndex(targets);
            ServiceEventRollService.RollAndPresent(domain, def, job, ctx.ForUnitIndex(job.eventTargetIndex));

            if (duration <= 0) SettlementServiceJobScheduler.CompleteJob(domain, def, job, ctx);
            return true;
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

            if (job.acceptedQuote != null)
            {
                IServicePaymentProvider provider = ResolvePaymentProvider(job.requestChannel);
                int refundAmount = result.RefundLineItems != null
                    ? result.RefundLineItems.Sum(li => li.amount)
                    : job.acceptedQuote.BaseCost;
                if (refundAmount > 0) provider.Refund(refundAmount, ctx);
            }

            ServicePodDeliveryService.RefundSurchargeOnce(job, ctx);

            domain.ReleaseAllReservations(jobId);
            ApplyCancelDisposition(domain, job, result);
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
                RouteToTerminalOrCollectible(domain, job, "SettlementServices.Error.LeftEarlyByPlayer", ServiceJobStatus.Cancelled);
                return true;
            }

            Caravan caravan = ResolveRequesterCaravan(job);
            TargetCustodyService.ReturnCustody(ctx, caravan);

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

            NotifyWorkerJobTerminating(domain, job);
            RefundConsumedPlayerSuppliedInputsIfApplicable(domain, job, errorKey);
            ApplyRefundAndReleaseReservations(domain, job, refundFraction);

            bool neverReserved = job.status == ServiceJobStatus.Drafted || job.status == ServiceJobStatus.Quoted;
            RouteToTerminalOrCollectible(domain, job, errorKey, neverReserved ? ServiceJobStatus.Cancelled : ServiceJobStatus.Failed);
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
            if (job.acceptedQuote != null && job.acceptedQuote.BaseCost > 0 && refundFraction > 0f)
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
            if (affectedJobs.Count == 0) return;

            List<ServiceJobRecord> custodyJobs = affectedJobs.Where(j => j.targetInCustody || !j.results.NullOrEmpty()).ToList();
            List<ServiceJobRecord> emptyJobs = affectedJobs.Where(j => !custodyJobs.Contains(j)).ToList();

            foreach (ServiceJobRecord job in affectedJobs)
            {
                NotifyWorkerJobTerminating(domain, job);
                TargetExecutionService.TryFinalize(domain, job);
                if (job.executionCommitted)
                {
                    domain.ReleaseAllReservations(job.jobId);
                    ServicePodDeliveryService.RefundSurchargeOnce(job, new ServiceJobContext(domain, job));
                }
                else ApplyRefundAndReleaseReservations(domain, job);
            }

            if (custodyJobs.Count > 0)
            {
                PlanetTile tile = settlementTile.Valid ? settlementTile : custodyJobs[0].settlementTile;
                bool recovered = TargetCustodyService.TryCreateRecoveryCaravanAndCollectAll(domain, custodyJobs, tile);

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

            foreach (ServiceJobRecord job in emptyJobs)
            {
                job.lastErrorKey = "SettlementServices.Error.SettlementNoLongerExists";
                bool neverReserved = job.status == ServiceJobStatus.Drafted || job.status == ServiceJobStatus.Quoted;
                ServiceJobStatus terminalStatus = neverReserved ? ServiceJobStatus.Cancelled : ServiceJobStatus.Failed;
                domain.TryTransition(job.jobId, terminalStatus);
                if (terminalStatus == ServiceJobStatus.Failed) SettlementServiceNotifier.NotifyFailed(job);
            }
        }

        private static void RefundConsumedPlayerSuppliedInputsIfApplicable(SettlementServicesWorldComponent domain, ServiceJobRecord job, string errorKey)
        {
            bool missingRecipe = errorKey == CraftingRecipeUnavailableErrorKey || errorKey == BuildingUnavailableErrorKey;
            if (!missingRecipe && job.status != ServiceJobStatus.Reserved) return;
            if (job.playerSuppliedInputsRefunded || job.consumedPlayerSuppliedInputs.NullOrEmpty()) return;

            Caravan caravan = ResolveRequesterCaravan(job);
            if (caravan != null)
            {
                CaravanInventoryTransfer.Refund(caravan, job.consumedPlayerSuppliedInputs);
            }
            else
            {
                foreach (ThingDefCountClass item in job.consumedPlayerSuppliedInputs)
                {
                    int remaining = Mathf.Max(1, item.count);
                    while (remaining > 0)
                    {
                        int stackCount = Mathf.Min(remaining, Mathf.Max(1, item.thingDef.stackLimit));
                        Thing thing = ThingMaker.MakeThing(item.thingDef);
                        thing.stackCount = stackCount;
                        domain.TakeItemCustody(thing);
                        job.results.Add(new TargetSnapshot
                        {
                            kind = TargetKind.Item,
                            liveThing = thing,
                            snapshotLabel = thing.LabelCap,
                            snapshotDefName = thing.def?.defName,
                            snapshotQuality = thing.TryGetQuality(out QualityCategory q) ? q : (QualityCategory?)null,
                        });
                        remaining -= stackCount;
                    }
                }
            }

            domain.MarkPlayerSuppliedInputsRefunded(job.jobId);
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
