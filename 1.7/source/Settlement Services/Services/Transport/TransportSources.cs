using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Framework.Compat.VehicleFramework;
using Settlement_Services.Framework.Custody;
using Verse;

namespace Settlement_Services.Services.Transport
{
    internal readonly record struct TransportPassengerSource(Pawn Pawn, ThingOwner Owner, Pawn Vehicle = null, IThingHolder Seat = null);
    internal readonly record struct TransportInventorySource(Pawn Pawn, ThingOwner Owner);

    internal sealed class TransportSources
    {
        internal readonly List<TransportPassengerSource> Passengers = new List<TransportPassengerSource>();
        internal readonly List<TransportInventorySource> Inventories = new List<TransportInventorySource>();
        internal readonly List<Pawn> Vehicles = new List<Pawn>();
        internal readonly HashSet<Pawn> Members = new HashSet<Pawn>();
        internal bool SeatsIncomplete { get; private set; }
        internal bool HasUnavailableInventories { get; private set; }
        internal bool HasUnavailablePassengers { get; private set; }

        private readonly HashSet<ThingOwner> inventories = new HashSet<ThingOwner>();

        internal static TransportSources Resolve(Caravan caravan)
        {
            var sources = new TransportSources();
            if (caravan?.pawns == null) return sources;
            bool vehicleCaravan = VehicleFrameworkAdapter.IsVehicleCaravan(caravan);
            foreach (Pawn pawn in caravan.pawns.InnerListForReading)
            {
                if (pawn == null || pawn.holdingOwner != caravan.pawns) continue;
                if (VehicleFrameworkAdapter.IsVehiclePawn(pawn))
                {
                    sources.Members.Add(pawn);
                    if (vehicleCaravan && !pawn.Destroyed && !pawn.Dead) sources.Vehicles.Add(pawn);
                }
                else sources.AddPassenger(pawn, caravan.pawns, canTransfer: true);
            }

            foreach (Pawn vehicle in sources.Vehicles) sources.AddVehicleSources(vehicle);
            if (vehicleCaravan)
            {
                // Keep unverified members in the ownership check even when their holders cannot be offered.
                foreach (Pawn pawn in caravan.PawnsListForReading)
                {
                    if (pawn == null || sources.Members.Contains(pawn)) continue;
                    sources.SeatsIncomplete = true;
                    sources.HasUnavailablePassengers = true;
                    ThingOwner owner = pawn.holdingOwner;
                    if (owner?.Owner?.ParentHolder is Pawn vehicle && sources.Vehicles.Contains(vehicle)
                        && owner.Any(item => ReferenceEquals(item, pawn)))
                    {
                        sources.Members.Add(pawn);
                        sources.HasUnavailableInventories = true;
                    }
                }
            }
            return sources;
        }

        private void AddVehicleSources(Pawn vehicle)
        {
            var seats = new List<ThingOwner>();
            if (!VehicleFrameworkTransport.TryGetSeatHolders(vehicle, seats))
            {
                SeatsIncomplete = true;
                HasUnavailablePassengers = true;
                HasUnavailableInventories = true;
            }
            bool canTransferSeats = VehicleFrameworkTransport.CanTransferSeatPassenger(vehicle);
            foreach (ThingOwner seat in seats)
                foreach (Pawn pawn in seat.OfType<Pawn>())
                    AddPassenger(pawn, seat, canTransferSeats, vehicle, seat.Owner);

            ThingOwner hold = vehicle.inventory?.innerContainer;
            if (hold == null || hold.Owner != vehicle.inventory)
            {
                HasUnavailableInventories = true;
                return;
            }
            bool canTransferHold = VehicleFrameworkTransport.CanTransferHold(vehicle);
            if (canTransferHold) AddInventory(vehicle);
            else HasUnavailableInventories = true;

            foreach (Pawn pawn in hold.OfType<Pawn>())
                AddPassenger(pawn, hold, canTransferHold && VehicleFrameworkTransport.CanTransferCargoPassenger, vehicle);
        }

        private void AddPassenger(Pawn pawn, ThingOwner owner, bool canTransfer, Pawn vehicle = null, IThingHolder seat = null)
        {
            if (pawn.holdingOwner != owner || !Members.Add(pawn)) return;
            if (VehicleFrameworkAdapter.IsVehiclePawn(pawn)) return;
            if (canTransfer) Passengers.Add(new TransportPassengerSource(pawn, owner, vehicle, seat));
            else HasUnavailablePassengers = true;
            AddInventory(pawn);
        }

        private void AddInventory(Pawn pawn)
        {
            if (pawn.inventory?.innerContainer is ThingOwner owner && owner.Owner == pawn.inventory && inventories.Add(owner))
                Inventories.Add(new TransportInventorySource(pawn, owner));
        }

        internal ThingOwner FindReceiver(Thing item, IReadOnlyCollection<Pawn> departing = null)
        {
            var staying = Inventories.Where(source => departing == null || !departing.Contains(source.Pawn));
            return TransportBooking.FindCarrier(item, staying)
                ?? staying.FirstOrDefault(source => Vehicles.Contains(source.Pawn) && source.Owner.CanAcceptAnyOf(item, false)).Owner;
        }

        internal bool HasCapableOwner(Faction faction, IReadOnlyCollection<Pawn> departing = null) =>
            CaravanOwnershipRules.HasCapableOwner(Members.Where(p => (departing == null || !departing.Contains(p))
                && !VehicleFrameworkAdapter.IsVehiclePawn(p)), faction);
    }
}
