using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Domain;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework.Compat.VehicleFramework;
using Settlement_Services.Framework.Custody;
using Verse;

namespace Settlement_Services.Services.Transport
{
    internal static class TransportDispatch
    {
        private readonly record struct Transfer(Thing Item, ThingOwner Source, ThingOwner Destination, int Count,
            TransportPassengerSource? Passenger, bool WasWorldPawn);

        internal static bool TryBook(TransportRequest request, TransportQuote displayed, out string error)
        {
            error = TransportBooking.BuildQuote(request, out TransportQuote quote, out _);
            if (error != null)
            {
                if (displayed != null && error != TransportBooking.VehicleCompatibility) error = TransportBooking.Changed;
                return false;
            }
            if (!quote.Matches(displayed)) { error = TransportBooking.Changed; return false; }

            SettlementServicesWorldComponent domain = SettlementServicesWorldComponent.Current;
            Caravan caravan = request.Caravan;
            var payload = new ActiveTransporterInfo();
            var escrow = new ActiveTransporterInfo();
            var ledger = new List<Transfer>();
            TransportContractRecord contract = null;
            SettlementTransportFlight flight = null;
            try
            {
                ParkedVehicleCaravanGuard parking = ParkedVehicleCaravanGuard.Capture(caravan,
                    quote.Passengers.Select(p => p.Pawn).ToList(), request.Provider);
                if (parking.IsActive != (quote.Departure == TransportDeparture.ParkedVehicles))
                    throw new InvalidOperationException("The origin parking decision changed before staging.");

                contract = domain.CreateTransportContract(request, quote);
                flight = (SettlementTransportFlight)WorldObjectMaker.MakeWorldObject(quote.Specs.Flight);
                flight.contractId = contract.id;
                flight.Tile = contract.origin;
                flight.destinationTile = contract.tile;
                flight.arrivalAction = new TransportersArrivalAction_SettlementTransport(contract.id);
                flight.SetFaction(Faction.OfPlayer);

                foreach (TransportStack stack in quote.Payment) Stage(stack, escrow.innerContainer, ledger);
                if (escrow.innerContainer.Sum(t => t.stackCount) != quote.Fare.Total)
                    throw new InvalidOperationException("The escrow does not match the accepted fare.");
                foreach (TransportStack stack in quote.Cargo) Stage(stack, payload.innerContainer, ledger);
                foreach (TransportRemainder remainder in quote.Remainders)
                    Stage(remainder.Stack, remainder.Receiver ?? escrow.innerContainer, ledger);
                foreach (TransportPassenger passenger in quote.Passengers)
                    Stage(new TransportStack(passenger.Pawn, passenger.Source.Owner, 1), payload.innerContainer, ledger, passenger.Source);

                RefreshOrigin(caravan, ledger);
                if (!DepartureMatches(caravan, quote, parking))
                    throw new InvalidOperationException("The source caravan does not match the accepted departure.");
                VerifyPayload(quote, payload, ledger);

                contract.flightId = flight.ID;
                Find.WorldObjects.Add(flight);
                flight.AddTransporter(payload, justLeftTheMap: false);
                if (!flight.Spawned || domain.FindTransportContract(contract.id) != contract || !flight.Owns(payload)
                    || quote.Passengers.Any(p => !flight.ContainsPawn(p.Pawn) || !p.Pawn.IsWorldPawn()))
                    throw new InvalidOperationException("The provisional flight does not match the accepted booking.");
                VerifyPayload(quote, payload, ledger);
                if (!DepartureMatches(caravan, quote, parking))
                    throw new InvalidOperationException("The source caravan changed during flight registration.");

                // Hold the fare and abandoned cargo until the payload is safely in flight.
                escrow.parent = contract;
                contract.dispatchEscrow = escrow;
                contract.payment = TransportPaymentState.Paid;
                contract.ChangePhase(TransportPhase.InFlight);
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Could not dispatch settlement transport: {ex}");
                RollBack(domain, contract, flight, payload, escrow, ledger, caravan);
                error = TransportBooking.TransferError;
                return false;
            }

            try
            {
                if (quote.Departure == TransportDeparture.Empty) caravan.Destroy();
                ClearDispatchEscrow(contract);
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Transport {contract.id} launched but post-dispatch cleanup was interrupted: {ex}");
            }
            Messages.Message((TransportBooking.Key + "Dispatched").Translate(flight.LabelCap, quote.Fare.Total), flight, MessageTypeDefOf.TaskCompletion);
            return true;
        }

        internal static void ClearDispatchEscrow(TransportContractRecord contract)
        {
            if (contract.dispatchEscrow == null || contract.payment != TransportPaymentState.Paid) return;
            contract.dispatchEscrow.innerContainer.ClearAndDestroyContents();
            contract.dispatchEscrow = null;
        }

        private static bool DepartureMatches(Caravan caravan, TransportQuote quote, ParkedVehicleCaravanGuard parking)
        {
            if (!TransportBooking.IsStationaryReceiver(caravan)) return false;
            TransportSources sources = TransportSources.Resolve(caravan);
            if (!sources.Vehicles.SequenceEqual(quote.OriginVehicles)
                || quote.Passengers.Any(p => sources.Members.Contains(p.Pawn) || caravan.PawnsListForReading.Contains(p.Pawn)))
                return false;
            return quote.Departure switch
            {
                TransportDeparture.Empty => caravan.pawns.Count == 0 && sources.Members.Count == 0,
                TransportDeparture.OwnerRemains => sources.HasCapableOwner(caravan.Faction),
                TransportDeparture.ParkedVehicles => !sources.SeatsIncomplete && sources.Members.SetEquals(quote.OriginVehicles)
                    && parking.IsIntact(caravan),
                _ => false
            };
        }

        private static void VerifyPayload(TransportQuote quote, ActiveTransporterInfo payload, List<Transfer> ledger)
        {
            if (payload.innerContainer.Count != quote.Passengers.Count + quote.Cargo.Count
                || ledger.Any(t => !IsHeldBy(t.Item, t.Destination) || t.Item.stackCount != t.Count))
                throw new InvalidOperationException("The transport payload differs from the accepted manifest.");

            float mass = CollectionsMassCalculator.MassUsage(payload.innerContainer, IgnorePawnsInventoryMode.DontIgnore, includePawnsMass: true);
            if (!float.IsFinite(mass) || mass > quote.Specs.Capacity + TransportRoute.MassTolerance
                || Math.Abs(mass - quote.Mass) > TransportRoute.MassTolerance)
                throw new InvalidOperationException("Staged transport mass differs from the accepted manifest.");
        }

        private static void Stage(TransportStack stack, ThingOwner destination, List<Transfer> ledger, TransportPassengerSource? passenger = null)
        {
            Thing item = stack.Item;
            if (!IsHeldBy(item, stack.Owner) || item.stackCount < stack.Count
                || !destination.CanAcceptAnyOf(item, canMergeWithExistingStacks: false))
                throw new InvalidOperationException($"Transport stack changed before staging: {item}");

            // Whole stacks are tracked before removal. Split stacks are tracked before any destination callback.
            Thing actual = item.stackCount == stack.Count ? item : item.SplitOff(stack.Count);
            ledger.Add(new Transfer(actual, stack.Owner, destination, stack.Count, passenger, passenger?.Pawn.IsWorldPawn() == true));
            if (actual == item)
            {
                bool removed = passenger is { Seat: not null } origin
                    ? VehicleFrameworkTransport.DetachSeatPassenger(origin.Pawn, origin.Vehicle, origin.Seat)
                    : stack.Owner.Remove(item);
                if (!removed || ContainsReference(stack.Owner, item))
                    throw new InvalidOperationException($"Could not detach {item} from its transport source.");
            }
            if (actual.holdingOwner != null || actual.Spawned || actual.Destroyed
                || !destination.TryAdd(actual, canMergeWithExistingStacks: false)
                || !IsHeldBy(actual, destination) || actual.stackCount != stack.Count)
                throw new InvalidOperationException($"Could not stage {stack.Count} of {item} for settlement transport.");
        }

        internal static bool Move(Thing thing, ThingOwner receiver)
        {
            ThingOwner source = thing.holdingOwner;
            if (receiver == null || source == null) return false;
            if (TryRelocate(thing, receiver)) return true;
            if (thing.holdingOwner == null) TryRelocate(thing, source);
            return false;
        }

        internal static bool TryPlace(Thing thing, ThingOwner receiver) =>
            receiver != null && thing.holdingOwner == null && TryRelocate(thing, receiver);

        private static bool IsHeldBy(Thing thing, ThingOwner owner) =>
            owner != null && thing.holdingOwner == owner && ContainsReference(owner, thing);

        private static bool ContainsReference(ThingOwner owner, Thing item) => owner.Any(t => ReferenceEquals(t, item));

        private static bool TryRelocate(Thing item, ThingOwner destination)
        {
            if (IsHeldBy(item, destination)) return true;
            if (item.Destroyed || item.Spawned || destination == null) return false;
            int count = item.stackCount;
            ThingOwner source = item.holdingOwner;
            try
            {
                if (!destination.CanAcceptAnyOf(item, canMergeWithExistingStacks: false)) return false;
                source?.Remove(item);
            }
            catch (Exception ex)
            {
                SupportLog.Warning($"A contents change callback interrupted transport removal for {item}: {ex}");
            }
            if (item.holdingOwner == null && (source == null || !ContainsReference(source, item)) && !item.Spawned && !item.Destroyed)
            {
                try { destination.TryAdd(item, canMergeWithExistingStacks: false); }
                catch (Exception ex) { SupportLog.Warning($"A contents change callback interrupted transport placement for {item}: {ex}"); }
            }
            return IsHeldBy(item, destination) && item.stackCount == count;
        }

        private static void RollBack(SettlementServicesWorldComponent domain, TransportContractRecord contract,
            SettlementTransportFlight flight, ActiveTransporterInfo payload, ActiveTransporterInfo escrow,
            List<Transfer> ledger, Caravan caravan)
        {
            var recovery = new ActiveTransporterInfo();
            for (int i = ledger.Count - 1; i >= 0; i--)
            {
                Transfer transfer = ledger[i];
                Thing item = transfer.Item;
                if (TryRelocate(item, transfer.Source))
                {
                    if (transfer.Passenger is TransportPassengerSource passenger) RestoreWorldPawn(passenger.Pawn, transfer.WasWorldPawn);
                    continue;
                }
                if (!TryRelocate(item, recovery.innerContainer))
                    SupportLog.Error($"Could not restore {transfer.Count} of {item} to its original holder or transport recovery.");
            }
            RefreshOrigin(caravan, ledger, rollingBack: true);

            if (contract != null)
            {
                contract.dispatchEscrow = null;
                contract.payment = TransportPaymentState.Unpaid;
                contract.phase = TransportPhase.Preparing;
                foreach (ActiveTransporterInfo holder in new[] { payload, escrow, recovery })
                {
                    if (holder.innerContainer.Count == 0) continue;
                    try { contract.Adopt(holder); }
                    catch (Exception ex)
                    {
                        SupportLog.Error($"Could not register all transport recovery contents: {ex}");
                        foreach (Pawn pawn in holder.innerContainer.OfType<Pawn>()) RestoreWorldPawn(pawn, wasWorldPawn: false);
                    }
                }
                if (contract.Payload.Any()) contract.ChangePhase(TransportPhase.Recovery);
            }
            if (flight?.Spawned == true) flight.Destroy();
            if (contract != null && !contract.Payload.Any()) domain.RemoveTransportContract(contract);
        }

        private static void RestoreWorldPawn(Pawn pawn, bool wasWorldPawn)
        {
            if (pawn.IsWorldPawn() == wasWorldPawn) return;
            try
            {
                if (wasWorldPawn) Find.WorldPawns.PassToWorld(pawn);
                else Find.WorldPawns.RemovePawn(pawn);
            }
            catch (Exception ex) { SupportLog.Error($"Could not restore world-pawn registration for {pawn}: {ex}"); }
            if (pawn.IsWorldPawn() != wasWorldPawn) SupportLog.Error($"World-pawn registration still differs for {pawn}.");
        }

        private static void RefreshOrigin(Caravan caravan, List<Transfer> ledger, bool rollingBack = false)
        {
            var crewChanged = new HashSet<Pawn>();
            var cargoPawnsChanged = new HashSet<Pawn>();
            var holdsChanged = new HashSet<Pawn>();
            foreach (Transfer transfer in ledger)
            {
                if (transfer.Passenger is { Vehicle: not null } passenger)
                {
                    if (passenger.Seat != null) crewChanged.Add(passenger.Vehicle);
                    else cargoPawnsChanged.Add(passenger.Vehicle);
                }
                if (VehicleHoldOwner(transfer.Source) is Pawn source) holdsChanged.Add(source);
                if (VehicleHoldOwner(transfer.Destination) is Pawn destination) holdsChanged.Add(destination);
            }
            foreach (Pawn vehicle in crewChanged) Refresh(() => VehicleFrameworkTransport.RefreshCrew(vehicle));
            foreach (Pawn vehicle in cargoPawnsChanged) Refresh(() => VehicleFrameworkTransport.RefreshCargoPassengers(vehicle));
            foreach (Pawn vehicle in holdsChanged) Refresh(() => VehicleFrameworkTransport.RefreshHold(vehicle));
            Refresh(() => VehicleFrameworkTransport.RefreshCaravan(caravan));
            Refresh(caravan.RecacheInventory);

            void Refresh(Action update)
            {
                if (!rollingBack) { update(); return; }
                try { update(); }
                catch (Exception ex) { SupportLog.Error($"Could not refresh transport origin after rollback: {ex}"); }
            }
        }

        internal static Pawn VehicleHoldOwner(ThingOwner owner) =>
            owner?.Owner is Pawn_InventoryTracker inventory && VehicleFrameworkAdapter.IsVehiclePawn(inventory.pawn)
                ? inventory.pawn : null;

        internal static void RefreshReceivedGoods(Caravan caravan, ThingOwner receiver)
        {
            try
            {
                if (VehicleHoldOwner(receiver) is Pawn vehicle) VehicleFrameworkTransport.RefreshHold(vehicle);
            }
            catch (Exception ex) { SupportLog.Warning($"Could not refresh vehicle cargo stats after a transport return: {ex}"); }
            caravan.RecacheInventory();
        }
    }
}
