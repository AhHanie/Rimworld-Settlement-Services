using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework.Compatibility;
using Settlement_Services.Framework.Custody;
using Settlement_Services.Framework.Payment;
using Settlement_Services.Framework.Stabling;
using Settlement_Services.Framework.Stock;
using Settlement_Services.Services.Transport;

namespace Settlement_Services.Domain
{
    public partial class SettlementServicesWorldComponent
    {
        private List<StableBookingRecord> stableBookings = new List<StableBookingRecord>();

        internal IEnumerable<StableBookingRecord> StableBookings => stableBookings;
        internal StableBookingRecord StableBookingFor(int jobId) => stableBookings.Find(b => b.JobId == jobId);
        internal IEnumerable<StableBookingRecord> StablePickups(int providerId) =>
            stableBookings.Where(b => b.ProviderId == providerId && !b.Recovering && b.StartTick >= 0 && b.Animals.Count > 0);

        internal int StableDebtFor(int providerId) =>
            SettlementStockService.SumQuantities(stableBookings.Where(b => b.ProviderId == providerId).Select(b => b.Debt));

        internal bool IsReservedForStabling(Pawn pawn, int excludingJobId) =>
            stableBookings.Any(b => b.JobId != excludingJobId && !b.Settled
                && (b.Animals.Contains(pawn) || (b.StartTick < 0 && b.Roster.Contains(pawn.thingIDNumber))));

        private void ExposeStabling()
        {
            Scribe_Collections.Look(ref stableBookings, "stableBookings", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                stableBookings ??= new List<StableBookingRecord>();
                stableBookings.RemoveAll(booking => booking == null);
            }
        }

        internal bool TryReserveStabling(ServiceJobRecord job, Settlement provider, int duration, StableFeedQuote quote)
        {
            if (StableBookingFor(job.jobId) != null || StableDebtFor(provider.ID) > 0
                || quote.Feed.Any(feed => SettlementStockService.GetAvailableStock(provider, feed.thingDef) < feed.count))
                return false;

            var booking = new StableBookingRecord
            {
                JobId = job.jobId,
                ProviderId = provider.ID,
                ProviderLabel = provider.LabelCap,
                Tile = provider.Tile,
                SourceId = job.requesterCaravanId,
                QuotedTicks = duration,
                Prepayment = quote.Prepayment,
                Roster = quote.Animals.Select(p => p.thingIDNumber).ToList(),
            };
            foreach (ThingDefCountClass item in quote.Feed)
            {
                Reserve(job.jobId, item.thingDef.defName, item.count, stableFeed: true);
                booking.Feed.Add(new StableFeedRecord
                {
                    DefName = item.thingDef.defName,
                    Reserved = item.count,
                    UnitPrice = StableFeedAllocator.Price(item.thingDef),
                });
            }
            stableBookings.Add(booking);
            return true;
        }

        internal void DiscardUnpaidStabling(int jobId)
        {
            StableBookingRecord booking = StableBookingFor(jobId);
            if (booking == null) return;
            ReleaseStableReservations(booking);
            stableBookings.Remove(booking);
        }

        internal bool TryValidateStableStart(StableBookingRecord booking, ServiceJobRecord job, Caravan caravan, Settlement settlement,
            out List<Pawn> animals, out string errorKey)
        {
            animals = new List<Pawn>();
            errorKey = StableDeparture.InvalidSelectionKey;
            if (!StableDeparture.IsVisiting(caravan, settlement) || caravan.ID != booking.SourceId || settlement.ID != booking.ProviderId
                || settlement.Tile != booking.Tile || booking.Roster.Count == 0 || booking.StartTick >= 0)
                return false;

            Dictionary<int, Pawn> members = caravan.pawns.InnerListForReading.ToDictionary(p => p.thingIDNumber);
            foreach (int id in booking.Roster)
            {
                if (!members.TryGetValue(id, out Pawn pawn)) return false;
                animals.Add(pawn);
            }
            errorKey = StableDeparture.Validate(caravan, settlement, job.Targets.Select(t => t.liveThing).ToList(), animals, job.jobId);
            if (errorKey != null) return false;

            errorKey = StableFeedQuote.ShortageKey;
            if (booking.Shortage) return false;
            foreach (StableFeedRecord feed in booking.Feed)
            {
                ThingDef food = DefDatabase<ThingDef>.GetNamedSilentFail(feed.DefName);
                if (food == null) return false;
                SettlementStockService.GetAvailableStock(settlement, food);
                if (AvailableStableReservation(booking, feed.DefName) != feed.Reserved) return false;
            }
            SettlementRecord record = GetOrCreateSettlementRecord(booking.ProviderId);
            foreach (ReservationRecord reservation in ReservationsForJob(job.jobId))
            {
                ThingDef food = DefDatabase<ThingDef>.GetNamedSilentFail(reservation.stockThingDefName);
                if (!reservation.usesDynamicStock && SettlementStockCatalog.ItemFor(food) == null) continue;
                if (food != null) SettlementStockService.GetAvailableStock(settlement, food);
                if (AvailableReservedStock(record, reservation) >= reservation.amountReserved) continue;
                errorKey = "SettlementServices.Error.InsufficientStock";
                return false;
            }
            errorKey = null;
            return true;
        }

        internal static bool TryAdmitStableAnimals(StableBookingRecord booking, Caravan caravan, IEnumerable<Pawn> animals)
        {
            foreach (Pawn pawn in animals)
            {
                if (caravan == null || caravan.Destroyed || pawn.holdingOwner != caravan.pawns || !caravan.pawns.Contains(pawn)) return false;
                try
                {
                    caravan.RemovePawn(pawn);
                    if (pawn.holdingOwner != null || !booking.Animals.TryAdd(pawn, canMergeWithExistingStacks: false))
                    {
                        if (pawn.holdingOwner == null && !caravan.Destroyed) caravan.AddPawn(pawn, false);
                        return false;
                    }
                    if (Find.WorldPawns.Contains(pawn)) Find.WorldPawns.RemovePawn(pawn);
                }
                catch (Exception ex)
                {
                    if (pawn.holdingOwner == null && !pawn.Spawned && !pawn.Destroyed)
                        booking.Animals.TryAdd(pawn, canMergeWithExistingStacks: false);
                    if (pawn.holdingOwner == booking.Animals && Find.WorldPawns.Contains(pawn)) Find.WorldPawns.RemovePawn(pawn);
                    SupportLog.Warning($"Stabling {booking.JobId} could not admit {pawn}: {ex}");
                    return false;
                }
            }
            caravan.RecacheInventory();
            return true;
        }

        internal void RollbackStabling(int jobId, Caravan caravan)
        {
            StableBookingRecord booking = StableBookingFor(jobId);
            if (booking == null || booking.StartTick >= 0) return;
            if (CaravanOwnershipRules.CaravanHasCapableOwner(caravan)) ReturnStableAnimals(booking, caravan);
            booking.Recovering = booking.Animals.Count > 0;
            SettleStabling(booking, CaravanOwnershipRules.CaravanHasCapableOwner(caravan) ? caravan : null);
        }

        internal void FinishStablingService(ServiceJobRecord job, Caravan receiver = null, bool autoReturn = true)
        {
            StableBookingRecord booking = StableBookingFor(job.jobId);
            if (booking == null || booking.Settled) return;
            if (booking.StartTick < 0)
            {
                RollbackStabling(job.jobId, receiver ?? FindCaravan(job.requesterCaravanId));
                return;
            }

            booking.ReadyForPickup = true;
            booking.ReturnId = receiver?.ID ?? job.requesterCaravanId;
            Settlement provider = WorldObjectLookup.ResolveSettlement(booking.ProviderId);
            StableFeedAccounting.Advance(this, booking, provider);
            if (!CanProvideStabling(provider))
            {
                RecoverStabling(booking, receiver);
                return;
            }

            if (!autoReturn) return;
            Caravan preferred = receiver ?? FindCaravan(booking.ReturnId);
            if (StableCollectBlock(booking, preferred) != null) preferred = FindCaravan(booking.SourceId);
            if (StableCollectBlock(booking, preferred) == null) CollectStableAnimals(booking, preferred);
        }

        internal static bool CanProvideStabling(Settlement provider) =>
            provider != null && !provider.Destroyed && provider.Faction?.HostileTo(Faction.OfPlayer) != true
            && SettlementServicesCompatibilityRegistry.GetRequestBlockReason(provider) == null;

        internal static string StableCollectBlock(StableBookingRecord booking, Caravan caravan)
        {
            if (booking.Settled || booking.Recovering || booking.StartTick < 0 || booking.Animals.Count == 0)
                return "SettlementServices.Stabling.NoAnimalsToCollect";
            Settlement provider = WorldObjectLookup.ResolveSettlement(booking.ProviderId);
            if (!CanProvideStabling(provider) || !StableDeparture.IsVisiting(caravan, provider))
                return "SettlementServices.Error.CollectCaravanIneligible";
            return CaravanOwnershipRules.CaravanHasCapableOwner(caravan) ? null : CaravanOwnershipRules.NoCapableOwnerKey;
        }

        internal int CollectStableAnimals(StableBookingRecord booking, Caravan caravan)
        {
            if (StableCollectBlock(booking, caravan) != null) return 0;
            StableFeedAccounting.Advance(this, booking, WorldObjectLookup.ResolveSettlement(booking.ProviderId));
            int returned = ReturnStableAnimals(booking, caravan);
            if (booking.Animals.Count > 0)
                Messages.Message("SettlementServices.Stabling.PickupIncomplete".Translate(booking.Animals.Count), caravan,
                    MessageTypeDefOf.CautionInput, historical: false);
            if (booking.Animals.Count == 0) SettleStabling(booking, caravan);
            if (returned > 0)
            {
                Messages.Message("SettlementServices.Stabling.Collected".Translate(returned), caravan,
                    MessageTypeDefOf.PositiveEvent, historical: false);
                if (caravan.MassUsage > caravan.MassCapacity)
                    Messages.Message("SettlementServices.Stabling.Overburdened".Translate(), caravan,
                        MessageTypeDefOf.CautionInput, historical: false);
            }
            return returned;
        }

        private static int ReturnStableAnimals(StableBookingRecord booking, Caravan caravan)
        {
            int returned = 0;
            foreach (Pawn animal in booking.Animals.InnerListForReading.ToList())
            {
                if (caravan.Destroyed) break;
                if (animal.Destroyed || animal.Dead || animal.holdingOwner != booking.Animals || !booking.Animals.Remove(animal)) continue;
                try
                {
                    caravan.AddPawn(animal, false);
                }
                catch (Exception ex)
                {
                    SupportLog.Warning($"Stabling {booking.JobId} could not return {animal}: {ex}");
                }
                if (caravan.pawns.Contains(animal) && animal.holdingOwner == caravan.pawns)
                {
                    if (!Find.WorldPawns.Contains(animal)) Find.WorldPawns.PassToWorld(animal);
                    returned++;
                }
                else if (animal.holdingOwner == null && !animal.Spawned && !animal.Destroyed)
                {
                    booking.Animals.TryAdd(animal, canMergeWithExistingStacks: false);
                }
            }
            if (!caravan.Destroyed) caravan.RecacheInventory();
            return returned;
        }

        private void SettleStabling(StableBookingRecord booking, Caravan receiver)
        {
            if (booking.Settled) return;
            ReleaseStableReservations(booking);
            int balance = booking.Balance;
            if (balance < 0)
            {
                if (receiver != null && !receiver.Destroyed)
                    CaravanSilverPaymentProvider.RefundToCaravan(receiver, -balance);
                else QueuePendingHomeSilverRefund(-balance);
            }
            if (balance > 0)
            {
                int paid = Math.Min(balance, CaravanSilverPaymentProvider.AvailableSilver(receiver));
                if (paid > 0 && !CaravanSilverPaymentProvider.TryDebitCaravan(receiver, paid, out _)) paid = 0;
                booking.Debt = balance - paid;
                if (booking.Debt > 0)
                    Messages.Message("SettlementServices.Stabling.Debt".Translate(booking.ProviderLabel, booking.Debt),
                        MessageTypeDefOf.CautionInput, historical: false);
            }
            booking.Settled = true;
        }

        internal bool PayStableDebt(Settlement provider, Caravan caravan)
        {
            int debt = StableDebtFor(provider.ID);
            if (debt <= 0 || !CanProvideStabling(provider) || !StableDeparture.IsVisiting(caravan, provider)
                || !CaravanOwnershipRules.CaravanHasCapableOwner(caravan)) return false;
            if (!CaravanSilverPaymentProvider.TryDebitCaravan(caravan, debt, out string errorKey))
            {
                Messages.Message(errorKey.Translate(), MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }

            foreach (StableBookingRecord booking in stableBookings.Where(b => b.ProviderId == provider.ID && b.Debt > 0))
            {
                int paid = Math.Min(debt, booking.Debt);
                booking.Debt -= paid;
                debt -= paid;
            }
            return true;
        }

        internal IEnumerable<int> StableProviderIds => stableBookings.Where(b => !b.Settled).Select(b => b.ProviderId).Distinct();

        internal void RecoverStablingAt(int providerId, Caravan receiver = null)
        {
            foreach (StableBookingRecord booking in stableBookings.Where(b => b.ProviderId == providerId && !b.Settled).ToList())
                RecoverStabling(booking, receiver);
        }

        private void RecoverStabling(StableBookingRecord booking, Caravan receiver)
        {
            if (booking.Settled) return;
            StableFeedAccounting.Advance(this, booking, WorldObjectLookup.ResolveSettlement(booking.ProviderId));
            Caravan preferred = new[] { receiver, FindCaravan(booking.ReturnId), FindCaravan(booking.SourceId) }
                .FirstOrDefault(c => StableDeparture.IsStationary(c) && c.Tile == booking.Tile
                    && CaravanOwnershipRules.CaravanHasCapableOwner(c));
            if (preferred != null) ReturnStableAnimals(booking, preferred);
            booking.Recovering = booking.Animals.Count > 0;
            SettleStabling(booking, preferred);
            if (booking.Recovering)
                Messages.Message("SettlementServices.Stabling.Recovery".Translate(booking.ProviderLabel), MessageTypeDefOf.CautionInput, historical: false);
        }

        private void TickStabling()
        {
            foreach (StableBookingRecord booking in stableBookings)
            {
                booking.Animals.RemoveAll(p => p.Destroyed || p.Dead);
                if (booking.Recovering)
                {
                    foreach (Pawn animal in booking.Animals.InnerListForReading.ToList())
                        TransportArrival.TryDeliverQueuedHome(animal, booking.Animals);
                    continue;
                }
                if (booking.Settled || booking.StartTick < 0) continue;
                Settlement provider = WorldObjectLookup.ResolveSettlement(booking.ProviderId);
                if (!CanProvideStabling(provider)) RecoverStabling(booking, null);
                else if (booking.Animals.Count == 0)
                {
                    Caravan receiver = FindCaravan(booking.ReturnId) ?? FindCaravan(booking.SourceId);
                    SettleStabling(booking, CaravanOwnershipRules.CaravanHasCapableOwner(receiver) ? receiver : null);
                }
                else StableFeedAccounting.Advance(this, booking, provider);
            }
            stableBookings.RemoveAll(b => b.Settled && b.Debt == 0 && b.Animals.Count == 0);
        }

        internal void ReconcileStabling()
        {
            var animals = new HashSet<int>();
            var ids = new HashSet<int>();
            foreach (StableBookingRecord booking in stableBookings)
            {
                if (!ids.Add(booking.JobId))
                {
                    // Preserve extra held animals for home delivery if a save contains duplicate booking IDs.
                    booking.Recovering = true;
                    booking.Settled = true;
                    booking.Debt = 0;
                }
                foreach (Pawn pawn in booking.Animals.InnerListForReading.ToList())
                {
                    if (pawn == null || pawn.Destroyed || pawn.Dead || pawn.holdingOwner != booking.Animals
                        || !animals.Add(pawn.thingIDNumber))
                    {
                        booking.Animals.Remove(pawn);
                        continue;
                    }
                    if (Find.WorldPawns.Contains(pawn)) Find.WorldPawns.RemovePawn(pawn);
                }
                if (booking.StartTick < 0 && GetJob(booking.JobId)?.status != ServiceJobStatus.Reserved && !booking.Settled)
                    RollbackStabling(booking.JobId, FindCaravan(booking.SourceId));
                if (booking.StartTick >= 0 && GetJob(booking.JobId)?.status != ServiceJobStatus.Active)
                    booking.ReadyForPickup = true;
                if (booking.Settled && booking.Animals.Count > 0) booking.Recovering = true;
                if (!booking.Settled && booking.Feed.Any(feed => feed.Reserved > 0
                    && AvailableStableReservation(booking, feed.DefName) != feed.Reserved)) booking.Shortage = true;
            }

            foreach (SettlementRecord provider in SettlementRecordsRaw)
            {
                var reservations = new HashSet<(int booking, string food)>();
                foreach (ReservationRecord reservation in provider.reservations.Where(r => r.stableFeed).ToList())
                {
                    StableBookingRecord booking = StableBookingFor(reservation.jobId);
                    StableFeedRecord feed = booking?.Feed.Find(f => f.DefName == reservation.stockThingDefName);
                    if (booking == null || booking.Settled || booking.ProviderId != provider.settlementWorldObjectId || feed == null
                        || !reservations.Add((reservation.jobId, reservation.stockThingDefName)))
                    {
                        provider.reservations.Remove(reservation);
                        continue;
                    }
                    bool stockExists = reservation.usesDynamicStock ? DynamicStockEngine.FindEntry(provider, feed.DefName) != null
                        : provider.stock.Any(stock => stock.stockThingDefName == feed.DefName);
                    if (DefDatabase<ThingDef>.GetNamedSilentFail(feed.DefName) == null || !stockExists || reservation.amountReserved <= 0)
                    {
                        InvalidateStableReservation(reservation);
                        provider.reservations.Remove(reservation);
                    }
                    else if (reservation.amountReserved != feed.Reserved
                        || AvailableReservedStock(provider, reservation) < feed.Reserved) booking.Shortage = true;
                }
            }
        }

        private static Caravan FindCaravan(int id) =>
            id < 0 ? null : Find.WorldObjects.Caravans.FirstOrDefault(caravan => caravan.ID == id);

        private ReservationRecord FindStableReservation(StableBookingRecord booking, string defName, out SettlementRecord record)
        {
            if (!settlementsByWorldObjectId.TryGetValue(booking.ProviderId, out record)) return null;
            return record.reservations.Find(r => r.stableFeed && r.jobId == booking.JobId && r.stockThingDefName == defName);
        }

        internal int AvailableStableReservation(StableBookingRecord booking, string defName)
        {
            ReservationRecord reservation = FindStableReservation(booking, defName, out SettlementRecord record);
            return reservation == null ? 0 : AvailableReservedStock(record, reservation);
        }

        private int AvailableReservedStock(SettlementRecord record, ReservationRecord reservation)
        {
            string defName = reservation.stockThingDefName;
            int stock = reservation.usesDynamicStock ? DynamicStockEngine.FindEntry(record, defName)?.currentAmount ?? 0
                : record.stock.Find(s => s.stockThingDefName == defName)?.currentAmount ?? 0;
            int totalReserved = reservation.usesDynamicStock ? TotalDynamicReserved(record.settlementWorldObjectId, defName)
                : TotalReserved(record.settlementWorldObjectId, defName);
            return Math.Min(reservation.amountReserved, Math.Max(0, stock - (totalReserved - reservation.amountReserved)));
        }

        internal int ConsumeStableReservation(StableBookingRecord booking, StableFeedRecord feed, int amount)
        {
            int used = Math.Min(amount, AvailableStableReservation(booking, feed.DefName));
            if (used <= 0) return 0;
            ReservationRecord reservation = FindStableReservation(booking, feed.DefName, out SettlementRecord record);
            DebitStock(record, feed.DefName, reservation.usesDynamicStock, used);
            reservation.amountReserved -= used;
            feed.Reserved = reservation.amountReserved;
            if (reservation.amountReserved == 0) record.reservations.Remove(reservation);
            return used;
        }

        internal int ConsumeUnreservedStableStock(Settlement provider, ThingDef food, int amount)
        {
            int used = Math.Min(amount, SettlementStockService.GetAvailableStock(provider, food));
            if (used <= 0) return 0;
            DebitStock(GetOrCreateSettlementRecord(provider.ID), food.defName, SettlementStockCatalog.ItemFor(food) == null, used);
            return used;
        }

        private static void DebitStock(SettlementRecord record, string defName, bool dynamic, int amount)
        {
            if (dynamic) DynamicStockEngine.FindEntry(record, defName).currentAmount -= amount;
            else record.stock.Find(s => s.stockThingDefName == defName).currentAmount -= amount;
        }

        private void ReleaseStableReservations(StableBookingRecord booking)
        {
            if (settlementsByWorldObjectId.TryGetValue(booking.ProviderId, out SettlementRecord provider))
                provider.reservations.RemoveAll(r => r.stableFeed && r.jobId == booking.JobId);
            foreach (StableFeedRecord feed in booking.Feed) feed.Reserved = 0;
        }

        private void InvalidateStableReservation(ReservationRecord reservation)
        {
            StableBookingRecord booking = StableBookingFor(reservation.jobId);
            if (booking == null || booking.Settled) return;
            StableFeedRecord feed = booking.Feed.Find(f => f.DefName == reservation.stockThingDefName);
            if (feed != null) feed.Reserved = 0;
            booking.Shortage = true;
        }
    }
}
