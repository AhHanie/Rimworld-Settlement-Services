using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework;
using Settlement_Services.Framework.Board;
using Settlement_Services.Framework.Compat.VehicleFramework;
using Settlement_Services.Framework.Custody;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Workers;
using Settlement_Services.Services.Animals;
using Settlement_Services.Services.Construction;
using Settlement_Services.Services.Crafting;
using Settlement_Services.Services.Warcasket;

namespace Settlement_Services.Domain.Reconciliation
{
    public static class SettlementServicesReconciler
    {
        public static void Reconcile(SettlementServicesWorldComponent component)
        {
            int failedJobs = 0;
            int droppedSettlements = 0;
            int droppedSpecialties = 0;
            int droppedIdeoEntries = 0;

            foreach (ServiceJobRecord job in component.JobsRaw)
            {
                if (ServiceJobStatusMachine.IsTerminal(job.status)) continue;

                SettlementServiceDef def = DefDatabase<SettlementServiceDef>.GetNamedSilentFail(job.serviceDefName);
                if (def == null && !(job.warcasket != null && job.status == ServiceJobStatus.AwaitingCollection))
                {
                    FailJob(component, job, "SettlementServices.Error.ServiceNoLongerExists");
                    failedJobs++;
                    continue;
                }

                bool jobShouldBeGuarded = job.status == ServiceJobStatus.Reserved || job.status == ServiceJobStatus.Active;
                if (jobShouldBeGuarded && def?.Worker is WarcasketEntombmentServiceWorker warcasket
                    && warcasket.ValidateOrder(new ServiceJobContext(component, job), WorldObjectLookup.ResolveSettlement(job.settlementWorldObjectId), out _) is string warcasketError)
                {
                    FailJob(component, job, warcasketError);
                    failedJobs++;
                    continue;
                }
                if (jobShouldBeGuarded && job.craftingProductionPlan != null && !CraftingProductionPlanValidator.Validate(job.craftingProductionPlan, out string craftingErrorKey))
                {
                    FailJob(component, job, craftingErrorKey);
                    failedJobs++;
                    continue;
                }

                if (jobShouldBeGuarded && job.buildingCommissionPlan != null && !BuildingCommissionPlanValidator.Validate(job.buildingCommissionPlan, out string buildingErrorKey))
                {
                    FailJob(component, job, buildingErrorKey);
                    failedJobs++;
                    continue;
                }

                if (job.status == ServiceJobStatus.Active)
                {
                    Settlement hostileCheckSettlement = WorldObjectLookup.ResolveSettlement(job.settlementWorldObjectId);
                    if (hostileCheckSettlement != null && hostileCheckSettlement.Faction != null && hostileCheckSettlement.Faction.HostileTo(Faction.OfPlayer))
                    {
                        FailJob(component, job, "SettlementServices.Error.FactionHostile");
                        failedJobs++;
                        continue;
                    }
                }

                bool targetShouldExist = job.status == ServiceJobStatus.Active || job.status == ServiceJobStatus.AwaitingCollection
                    || (job.warcasket != null && job.status == ServiceJobStatus.Reserved);
                if (targetShouldExist && job.targets.Any(t => t != null && !t.IsResolvable))
                {
                    FailJob(component, job, "SettlementServices.Error.TargetNoLongerExists");
                    failedJobs++;
                }
            }

            component.ReconcileStabling();
            failedJobs += DetectAndHandleMissingProviders(component);
            RecoverCompletedCustodyPawns(component);
            ReconcileHiringTransits(component);
            ReconcileAnimalVendorOffers(component);
            ReconcileVehicleShopOffers(component);

            List<SettlementRecord> toDrop = component.SettlementRecordsRaw
                .Where(r => WorldObjectLookup.ResolveSettlement(r.settlementWorldObjectId) == null
                    && !component.JobsRaw.Any(j => j.settlementWorldObjectId == r.settlementWorldObjectId)
                    && !component.BoardJobsRaw.Any(j => j.settlementWorldObjectId == r.settlementWorldObjectId && !j.IsTerminal))
                .ToList();
            foreach (SettlementRecord orphan in toDrop)
            {
                component.DisposeHiringCandidates(orphan);
                component.DisposeAnimalVendorOffers(orphan);
                component.ResetVehicleShop(orphan);
                component.SettlementRecordsRaw.Remove(orphan);
                droppedSettlements++;
            }

            foreach (SettlementRecord record in component.SettlementRecordsRaw.ToList())
            {
                foreach (int jobId in component.PruneStaleDynamicStock(record))
                {
                    ServiceJobRecord job = component.GetJob(jobId);
                    if (job != null && !ServiceJobStatusMachine.IsTerminal(job.status))
                    {
                        FailJob(component, job, "SettlementServices.Error.InsufficientStock");
                        failedJobs++;
                    }
                    else component.ReleaseAllReservations(jobId);
                }
            }

            foreach (SettlementRecord record in component.SettlementRecordsRaw)
            {
                if (record.capability == null) continue;
                if (record.capability.specialtyDefNames == null) record.capability.specialtyDefNames = new List<string>();

                List<string> toRemove = record.capability.specialtyDefNames
                    .Where(defName => !StillEligible(defName))
                    .ToList();
                if (toRemove.Count == 0) continue;

                component.RemoveSpecialties(record.settlementWorldObjectId, toRemove);
                droppedSpecialties += toRemove.Count;
            }

            foreach (SettlementRecord record in component.SettlementRecordsRaw)
            {
                if (!record.practicedIdeosInitialized) continue;

                int staleCount = record.practicedIdeoLoadIds.Count(id => IdeoLookup.ResolveIdeo(id) == null);
                if (staleCount == 0) continue;

                component.ReconcilePracticedIdeoRoster(record);
                droppedIdeoEntries += staleCount;
            }

            NotifyOwnerlessServiceCaravans(component);

            if (failedJobs > 0 || droppedSettlements > 0 || droppedSpecialties > 0 || droppedIdeoEntries > 0)
            {
                Settlement_Services.SupportLog.Info(
                    $"Reconciliation: failed {failedJobs} orphaned job(s), dropped {droppedSettlements} orphaned settlement record(s), dropped {droppedSpecialties} specialty grant(s) whose gate is no longer met, "
                    + $"dropped {droppedIdeoEntries} stale practiced ideoligion entries.");
            }
        }

        private static void RecoverCompletedCustodyPawns(SettlementServicesWorldComponent component)
        {
            // Reconcile runs on the first world tick after load, after saved pawn references
            // and world objects have been resolved. Never return an active service early.
            foreach (ServiceJobRecord job in component.JobsRaw)
            {
                if (job.status != ServiceJobStatus.AwaitingCollection || !job.targetInCustody
                    || job.requestChannel != RequestChannel.InPerson || job.requesterCaravanId < 0
                    || Find.WorldObjects.Caravans.Any(c => c.ID == job.requesterCaravanId)) continue;

                List<Pawn> pawns = job.Targets.Select(t => t?.liveThing as Pawn)
                    .Where(TargetCustodyService.RequiresReturn).ToList();
                if (pawns.Count == 0 || pawns.Any(p => p.GetCaravan() != null)) continue;

                if (!ServicePawnCaravanReturn.TryReturnCompletedPawn(new ServiceJobContext(component, job))) continue;
                component.FinishStablingService(job);
                if (!job.targetInCustody && job.results.NullOrEmpty())
                    component.TryTransition(job.jobId, ServiceJobStatus.Collected);
            }
        }

        private static void NotifyOwnerlessServiceCaravans(SettlementServicesWorldComponent component)
        {
            var seen = new HashSet<Caravan>();
            foreach (ServiceJobRecord job in component.JobsRaw)
            {
                foreach (TargetSnapshot target in job.Targets)
                {
                    if (!(target?.liveThing is Pawn pawn) || pawn.Dead || pawn.Destroyed) continue;

                    Caravan caravan = pawn.GetCaravan();
                    if (caravan == null || !caravan.IsPlayerControlled || caravan.PawnsListForReading.Any(caravan.IsOwner) || !seen.Add(caravan)) continue;

                    Find.LetterStack.ReceiveLetter(
                        "SettlementServices.Letter.OwnerlessCaravanLabel".Translate(),
                        "SettlementServices.Letter.OwnerlessCaravanText".Translate(caravan.LabelCap),
                        LetterDefOf.NeutralEvent,
                        caravan);
                }
            }
        }

        public static int DetectAndHandleMissingProviders(SettlementServicesWorldComponent component)
        {
            List<ServiceJobRecord> unresolved = component.AllJobs.Where(j => !ServiceJobStatusMachine.IsTerminal(j.status)).ToList();
            int affected = 0;
            foreach (int settlementWorldObjectId in unresolved.Select(j => j.settlementWorldObjectId)
                .Concat(component.StableProviderIds).Distinct().ToList())
            {
                Settlement settlement = WorldObjectLookup.ResolveSettlement(settlementWorldObjectId);
                if (settlement != null)
                {
                    component.RecordSettlementTileSnapshot(settlementWorldObjectId, settlement.Tile);
                    continue;
                }

                ServiceJobRecord withTile = unresolved.FirstOrDefault(j => j.settlementWorldObjectId == settlementWorldObjectId && j.settlementTile.Valid);
                PlanetTile tile = withTile?.settlementTile ?? PlanetTile.Invalid;
                affected += unresolved.Count(j => j.settlementWorldObjectId == settlementWorldObjectId);
                SettlementServiceOrchestrator.HandleSettlementDestroyed(component, settlementWorldObjectId, tile);
            }
            return affected;
        }

        public static void HandleMissingBoardProviders(SettlementServicesWorldComponent component)
        {
            foreach (int settlementWorldObjectId in component.BoardJobsRaw
                         .Where(j => !j.IsTerminal)
                         .Select(j => j.settlementWorldObjectId)
                         .Distinct()
                         .ToList())
            {
                if (WorldObjectLookup.ResolveSettlement(settlementWorldObjectId) != null) continue;

                BoardJobRecord withTile = component.BoardJobsRaw.FirstOrDefault(j => j.settlementWorldObjectId == settlementWorldObjectId && j.settlementTile.Valid);
                BoardJobCoordinator.HandleSettlementDestroyed(component, settlementWorldObjectId, withTile?.settlementTile ?? PlanetTile.Invalid);
            }
        }

        public static void ReconcileAnimalVendorOffers(SettlementServicesWorldComponent component)
        {
            foreach (SettlementRecord record in component.SettlementRecordsRaw)
            {
                if (record.animalVendorNextRefreshTick < 0 && record.animalVendorOffers.Count == 0) continue;

                Settlement settlement = WorldObjectLookup.ResolveSettlement(record.settlementWorldObjectId);
                bool stillEligible = settlement != null
                    && string.Equals(record.animalVendorGeneratedForFactionLoadId, settlement.Faction?.GetUniqueLoadID(), System.StringComparison.Ordinal)
                    && component.TryGetCapability(record.settlementWorldObjectId, out IReadOnlyList<string> specialtyDefNames)
                    && specialtyDefNames.Contains(AnimalVendorServiceWorker.RequiredSpecialtyDefName);
                if (stillEligible) continue;

                component.ResetAnimalVendor(record);
            }
        }

        public static void ReconcileVehicleShopOffers(SettlementServicesWorldComponent component)
        {
            foreach (SettlementRecord record in component.SettlementRecordsRaw)
            {
                if (record.vehicleShopNextRefreshTick < 0 && record.vehicleShopOffers.Count == 0) continue;

                Settlement settlement = WorldObjectLookup.ResolveSettlement(record.settlementWorldObjectId);
                bool stillEligible = settlement != null
                    && string.Equals(record.vehicleShopGeneratedForFactionLoadId, settlement.Faction?.GetUniqueLoadID(), System.StringComparison.Ordinal)
                    && component.TryGetCapability(record.settlementWorldObjectId, out IReadOnlyList<string> specialtyDefNames)
                    && specialtyDefNames.Contains(VehicleShopServiceWorker.RequiredSpecialtyDefName);
                if (!stillEligible)
                {
                    component.ResetVehicleShop(record);
                    continue;
                }

                component.PruneVehicleShopOffers(record);
            }
        }

        public static void ReconcileHiringTransits(SettlementServicesWorldComponent component)
        {
            foreach (HiringTransitRecord transit in component.HiringTransitsRaw.ToList())
            {
                bool hasLiveContractor = transit.pawns.Any(p => p != null && !p.Destroyed && !p.Dead);
                ServiceJobRecord job = component.GetJob(transit.jobId);
                bool jobActive = job != null && job.status == ServiceJobStatus.Active;

                if (hasLiveContractor && jobActive) continue;

                component.AbortHiringTransit(transit.jobId);
                if (jobActive) SettlementServiceOrchestrator.FailJob(component, transit.jobId, "SettlementServices.Error.CandidateNoLongerAvailable");
            }
        }

        private static bool StillEligible(string defName)
        {
            SettlementSpecialtyDef def = DefDatabase<SettlementSpecialtyDef>.GetNamedSilentFail(defName);
            return def != null;
        }

        private static void FailJob(SettlementServicesWorldComponent component, ServiceJobRecord job, string errorKey)
        {
            SettlementServiceOrchestrator.FailJob(component, job.jobId, errorKey);
        }
    }
}
