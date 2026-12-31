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
using Settlement_Services.Framework.Events;
using Settlement_Services.Framework.Workers;
using Settlement_Services.Framework.Workers.Results;
using Settlement_Services.Services.Genetics;

namespace Settlement_Services.Framework
{
    public static class SettlementServiceJobScheduler
    {
        public static void TickAll(SettlementServicesWorldComponent domain, int ticksSinceLastCall)
        {
            foreach (ServiceJobRecord job in new List<ServiceJobRecord>(domain.ActiveJobs))
            {
                SettlementServiceDef def = DefDatabase<SettlementServiceDef>.GetNamedSilentFail(job.serviceDefName);
                if (def == null)
                {
                    if (job.warcasket != null)
                        SettlementServiceOrchestrator.FailJob(domain, job.jobId, "SettlementServices.Error.ServiceNoLongerExists");
                    continue;
                }

                var ctx = new ServiceJobContext(domain, job);

                Settlement settlement = ctx.ResolveSettlement();
                if (settlement != null && settlement.Faction != null && settlement.Faction.HostileTo(Faction.OfPlayer))
                {
                    SettlementServiceOrchestrator.FailJob(domain, job.jobId, "SettlementServices.Error.FactionHostile");
                    continue;
                }

                if (domain.StableBookingFor(job.jobId) is StableBookingRecord booking && !booking.Settled
                    && SettlementServicesCompatibilityRegistry.GetRequestBlockReason(settlement) is string block)
                {
                    SettlementServiceOrchestrator.FailJob(domain, job.jobId, block);
                    continue;
                }

                IReadOnlyList<TargetSnapshot> targets = job.Targets;
                ServiceTickResult result = ServiceTickResult.NoChange;
                int tickTotalUnits = targets.Count > 0 ? targets.Count : 1;
                int tickSucceededUnits = 0;
                if (targets.Count > 0)
                {
                    for (int i = 0; i < targets.Count; i++)
                    {
                        ServiceTickResult unitResult = def.Worker.Tick(ctx.ForTarget(targets[i], i), ticksSinceLastCall);
                        if (unitResult.FailedNow) { result = unitResult; break; }
                        if (unitResult.CompletedNow) result = unitResult;
                        tickSucceededUnits++;
                    }
                }
                else
                {
                    result = def.Worker.Tick(ctx, ticksSinceLastCall);
                    if (!result.FailedNow) tickSucceededUnits = 1;
                }

                PresentDueDuringServiceEvent(job, ctx);

                if (result.FailedNow)
                {
                    float tickRefundFraction = (tickTotalUnits - tickSucceededUnits) / (float)tickTotalUnits;
                    SettlementServiceOrchestrator.FailJob(domain, job.jobId, result.ErrorKey, tickRefundFraction);
                    continue;
                }

                bool naturallyDue = def.Worker.CompletesAtExpectedTick && job.expectedCompletionTick >= 0 && Find.TickManager.TicksGame >= job.expectedCompletionTick;
                if ((result.CompletedNow || naturallyDue) && def.Worker.IsReadyToComplete(ctx)) CompleteJob(domain, def, job, ctx);
            }
        }

        internal static bool TryCompleteActiveJobNow(int jobId)
        {
            SettlementServicesWorldComponent domain = SettlementServicesWorldComponent.Current;
            ServiceJobRecord job = domain?.GetJob(jobId);
            if (job == null || job.status != ServiceJobStatus.Active) return false;

            SettlementServiceDef def = DefDatabase<SettlementServiceDef>.GetNamedSilentFail(job.serviceDefName);
            if (def == null) return false;

            var ctx = new ServiceJobContext(domain, job);
            if (!def.Worker.IsReadyToComplete(ctx)) return false;

            PresentDueDuringServiceEvent(job, ctx);
            CompleteJob(domain, def, job, ctx);
            return true;
        }

        private static void PresentDueDuringServiceEvent(ServiceJobRecord job, ServiceJobContext ctx)
        {
            if (job.eventOutcome != null && !job.eventOutcome.presented
                && job.eventOutcome.triggerPhase == ServiceEventTriggerPhase.DuringService
                && job.eventOutcome.scheduledTick >= 0 && Find.TickManager.TicksGame >= job.eventOutcome.scheduledTick)
            {
                ServiceEventDef eventDef = DefDatabase<ServiceEventDef>.GetNamedSilentFail(job.eventOutcome.eventDefName);
                if (eventDef != null) ServiceEventEffectApplier.Present(eventDef, job, ctx.ForUnitIndex(job.eventTargetIndex));
                else { job.eventOutcome.presented = true; job.eventOutcome.applied = true; }
            }
        }

        internal static void CompleteJob(SettlementServicesWorldComponent domain, SettlementServiceDef def, ServiceJobRecord job, ServiceJobContext ctx)
        {
            IReadOnlyList<TargetSnapshot> targets = job.Targets;
            var allResultThings = new List<Thing>();
            bool requiresCollection = false;
            bool executionRequested = false;
            string failErrorKey = null;
            int totalUnits = targets.Count > 0 ? targets.Count : Mathf.Max(1, job.quantity);
            int succeededUnits = 0;
            int completionRefund = 0;

            if (targets.Count > 0)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    ServiceJobContext targetCtx = ctx.ForTarget(targets[i], i);
                    ServiceCompletionResult unitResult = def.Worker.Complete(targetCtx);
                    completionRefund += unitResult.RefundAmount;
                    if (!unitResult.ResultThings.NullOrEmpty()) allResultThings.AddRange(unitResult.ResultThings);
                    if (!unitResult.Success) { failErrorKey = unitResult.ErrorKey; break; }
                    RestoreParticipantFoodAndRest(def, targetCtx);
                    requiresCollection |= unitResult.RequiresCollection;
                    executionRequested |= unitResult.TargetDisposition == ServiceTargetDisposition.RipscanExecution;
                    succeededUnits++;
                }
            }
            else
            {
                for (int i = 0; i < totalUnits; i++)
                {
                    ServiceCompletionResult unitResult = def.Worker.Complete(ctx);
                    completionRefund += unitResult.RefundAmount;
                    if (!unitResult.ResultThings.NullOrEmpty()) allResultThings.AddRange(unitResult.ResultThings);
                    if (!unitResult.Success) { failErrorKey = unitResult.ErrorKey; break; }
                    RestoreParticipantFoodAndRest(def, ctx);
                    requiresCollection |= unitResult.RequiresCollection;
                    executionRequested |= unitResult.TargetDisposition == ServiceTargetDisposition.RipscanExecution;
                    succeededUnits++;
                }
            }

            BankResults(domain, job, allResultThings);

            if (completionRefund > 0 && failErrorKey == null)
                SettlementServiceOrchestrator.ResolvePaymentProvider(job.requestChannel).Refund(completionRefund, ctx);

            if (executionRequested)
            {
                domain.MarkPendingExecution(job.jobId);
                TargetExecutionService.TryFinalize(domain, job);
            }

            if (failErrorKey != null)
            {
                float refundFraction = (totalUnits - succeededUnits) / (float)totalUnits;
                SettlementServiceOrchestrator.FailJob(domain, job.jobId, failErrorKey, refundFraction);
                return;
            }

            if (job.eventOutcome != null && !job.eventOutcome.presented && job.eventOutcome.triggerPhase == ServiceEventTriggerPhase.OnComplete)
            {
                ServiceEventDef eventDef = DefDatabase<ServiceEventDef>.GetNamedSilentFail(job.eventOutcome.eventDefName);
                if (eventDef != null) ServiceEventEffectApplier.Present(eventDef, job, ctx.ForUnitIndex(job.eventTargetIndex));
                else { job.eventOutcome.presented = true; job.eventOutcome.applied = true; }
            }

            bool dispatched = ServicePodDeliveryService.TryDispatch(domain, job, ctx);
            if (dispatched) requiresCollection = false;

            ServicePawnCaravanReturn.TryReturnCompletedPawn(ctx);
            domain.FinishStablingService(job, autoReturn: !dispatched && !executionRequested);

            SettlementServicesCompatibilityRegistry.NotifyCompleted(new CompatibilityCompletionContext(domain, job));

            bool needsCollection = requiresCollection || job.targetInCustody || !job.results.NullOrEmpty();
            domain.TryTransition(job.jobId, needsCollection ? ServiceJobStatus.AwaitingCollection : ServiceJobStatus.Completed);

            if (!needsCollection) domain.TryTransition(job.jobId, ServiceJobStatus.Collected);

            if (TryNotifyGrowthVatGrown(job)) return;

            if (needsCollection) SettlementServiceNotifier.NotifyReadyForCollection(job);
            else SettlementServiceNotifier.NotifyCompleted(job);
        }

        private static bool TryNotifyGrowthVatGrown(ServiceJobRecord job)
        {
            GrowthVatJobState state = job.growthVat;
            if (state == null || !state.targetReached || !state.completed || state.stillborn) return false;

            GrowthVatMilestone milestone = GrowthVatMilestone.FromKey(state.milestoneKey);
            if (milestone == null || (milestone.Years != 3 && milestone.Years != 18)) return false;

            Pawn pawn = job.Targets.Count > 0 ? job.Targets[0]?.liveThing as Pawn : null;
            if (pawn == null || pawn.Destroyed || pawn.ageTracker == null) return false;

            SettlementServiceNotifier.NotifyGrowthVatGrown(job, pawn, job.targetInCustody);
            return true;
        }

        private static void RestoreParticipantFoodAndRest(SettlementServiceDef def, ServiceJobContext targetContext)
        {
            if (!def.restoresParticipantFoodAndRest) return;
            if (!(targetContext.CurrentTarget?.liveThing is Pawn pawn)) return;

            if (pawn.needs?.food != null) pawn.needs.food.CurLevelPercentage = 1f;
            if (pawn.needs?.rest != null) pawn.needs.rest.CurLevelPercentage = 1f;
        }

        private static void BankResults(SettlementServicesWorldComponent domain, ServiceJobRecord job, List<Thing> resultThings)
        {
            foreach (Thing resultThing in resultThings)
                domain.TryAddJobResult(job.jobId, resultThing);
        }
    }
}
