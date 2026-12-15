using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Domain;
using Settlement_Services.Framework.Compat.VehicleFramework;
using Settlement_Services.Framework.Custody;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Delivery;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Validation;
using Settlement_Services.Services.Stashing;
using Verse;

namespace Settlement_Services.Services.Transport
{
    internal readonly record struct TransportStack(Thing Item, ThingOwner Owner, int Count)
    {
        internal int SourceCount { get; init; } = Count;
    }
    internal readonly record struct TransportRemainder(TransportStack Stack, ThingOwner Receiver)
    {
        internal bool IsAbandoned => Receiver == null;
    }
    internal readonly record struct TransportPassenger(TransportPassengerSource Source, float Mass, ThingDef Race, Faction Faction, Faction Host)
    {
        internal Pawn Pawn => Source.Pawn;
    }

    internal enum TransportDeparture { Empty, OwnerRemains, ParkedVehicles }

    internal sealed class TransportRequest
    {
        internal readonly Settlement Provider;
        internal readonly Caravan Caravan;
        internal readonly HashSet<Pawn> Passengers = new HashSet<Pawn>();
        internal readonly Dictionary<Thing, int> Cargo = new Dictionary<Thing, int>();
        internal TransportMode Mode;
        internal TransportDestination Destination = TransportDestination.None;

        internal TransportRequest(Settlement provider, Caravan caravan)
        {
            Provider = provider;
            Caravan = caravan;
        }
    }

    internal sealed record TransportQuote(TransportMode Mode, TransportDestination Destination, TransportSpecs Specs,
        TransportFare Fare, float Mass, List<TransportPassenger> Passengers, List<TransportStack> Cargo,
        List<TransportStack> Payment, List<TransportRemainder> Remainders, List<TransportStack> PersonalGear,
        TransportDeparture Departure, List<Pawn> OriginVehicles)
    {
        internal bool Matches(TransportQuote other) => other != null && Mode == other.Mode && Destination == other.Destination
            && Specs == other.Specs && Fare == other.Fare && Mass == other.Mass && Departure == other.Departure
            && OriginVehicles.SequenceEqual(other.OriginVehicles)
            && Passengers.SequenceEqual(other.Passengers) && Cargo.SequenceEqual(other.Cargo)
            && Payment.SequenceEqual(other.Payment) && Remainders.SequenceEqual(other.Remainders) && PersonalGear.SequenceEqual(other.PersonalGear);
    }

    internal static class TransportBooking
    {
        internal const string Key = "SettlementServices.Transport.";
        private const string Error = Key + "Error.";
        internal const string TransferError = Error + "Transfer";
        internal const string Changed = Error + "Changed";
        internal const string InsufficientSilver = "SettlementServices.Error.InsufficientCaravanSilver";
        internal const string ProviderRequired = Error + "Provider";
        internal const string VehicleCompatibility = Error + "VehicleCompatibility";
        internal static SettlementServiceDef ServiceDef => DefDatabase<SettlementServiceDef>.GetNamedSilentFail("SettlementService_Transport");

        internal static string ProviderBlock(Settlement provider, Caravan caravan, SettlementServiceDef def = null)
        {
            if (provider?.Faction == null || provider.Faction == Faction.OfPlayer || provider.Destroyed || !provider.Spawned)
                return ProviderRequired;
            if (provider.Faction.def.techLevel < TechLevel.Industrial) return "SettlementServices.Error.TechLevelTooLow";
            if (caravan == null) return null;
            if (VehicleFrameworkAdapter.IsVehicleCaravan(caravan))
            {
                if (!VehicleFrameworkAdapter.TryGetVehicleCaravanMoving(caravan, out bool moving)) return VehicleCompatibility;
                if (moving) return "SettlementServices.Error.CollectCaravanMoving";
            }
            string visitBlock = StashService.VisitBlock(provider, caravan);
            if (visitBlock != null) return visitBlock;
            def ??= ServiceDef;
            if (def == null) return ProviderRequired;
            var request = new SettlementServiceRequest
            {
                channel = RequestChannel.InPerson,
                settlement = provider,
                negotiator = BestCaravanPawnUtility.FindBestNegotiator(caravan),
            };
            return SettlementServiceValidator.Validate(def, request, out string error) ? null : error;
        }

        internal static bool IsStationaryReceiver(Caravan caravan) => CaravanOwnershipRules.IsStationaryPlayerCaravan(caravan)
            && (!VehicleFrameworkAdapter.IsVehicleCaravan(caravan) || VehicleFrameworkAdapter.IsStationaryVehicleCaravan(caravan));

        internal static bool CanBookPassenger(Pawn pawn, SettlementServicesWorldComponent domain)
        {
            if (pawn.Destroyed || pawn.Dead || pawn.Spawned || pawn.IsQuestLodger() || !pawn.questTags.NullOrEmpty() || domain.IsTargetReserved(pawn)
                || pawn.carryTracker?.CarriedThing != null) return false;
            if (!(pawn.IsColonist && pawn.HostFaction == null) && !pawn.IsSlaveOfColony && !pawn.IsPrisonerOfColony
                && !(pawn.RaceProps.Animal && pawn.Faction == Faction.OfPlayer)) return false;

            var holders = new List<IThingHolder>();
            pawn.GetChildHolders(holders);
            holders.AddRange(pawn.AllComps.OfType<IThingHolder>());
            return !ContainsProtected(holders, domain) && (pawn.inventory == null || pawn.inventory.innerContainer.All(item =>
                item.def.category == ThingCategory.Item || CustodyCargoPolicy.ShouldRetainWithPawn(item, pawn)));
        }

        private static bool IsProtected(Thing item, SettlementServicesWorldComponent domain) => item == null || item.Destroyed
            || !item.def.destroyable || !item.questTags.NullOrEmpty() || domain.IsTargetReserved(item);

        private static bool ContainsProtected(List<IThingHolder> holders, SettlementServicesWorldComponent domain)
        {
            var seen = new HashSet<IThingHolder>();
            for (int i = 0; i < holders.Count; i++)
            {
                IThingHolder holder = holders[i];
                if (holder == null || !seen.Add(holder)) continue;
                ThingOwner contents = holder.GetDirectlyHeldThings();
                if (contents != null && contents.Any(t => t is Pawn || IsProtected(t, domain))) return true;
                holder.GetChildHolders(holders);
            }
            return false;
        }

        private static bool CanBookCargo(Thing item, Pawn pawn, SettlementServicesWorldComponent domain)
        {
            if (item is Pawn || IsProtected(item, domain) || item.def.category != ThingCategory.Item
                || CustodyCargoPolicy.ShouldRetainWithPawn(item, pawn)) return false;
            var holders = new List<IThingHolder>();
            if (item is IThingHolder holder) holders.Add(holder);
            if (item is ThingWithComps compThing) holders.AddRange(compThing.AllComps.OfType<IThingHolder>());
            return !ContainsProtected(holders, domain);
        }

        internal static IEnumerable<TransportStack> LooseInventory(IEnumerable<TransportInventorySource> sources, SettlementServicesWorldComponent domain)
        {
            foreach (TransportInventorySource source in sources)
                foreach (Thing item in source.Owner)
                    if (item.holdingOwner == source.Owner && CanBookCargo(item, source.Pawn, domain))
                        yield return new TransportStack(item, source.Owner, item.stackCount);
        }

        private static ThingOwner FindCarrier(Thing item, IEnumerable<Pawn> pawns) =>
            FindCarrier(item, pawns.Where(p => p.inventory != null).Select(p => new TransportInventorySource(p, p.inventory.innerContainer)));

        internal static ThingOwner FindCarrier(Thing item, IEnumerable<TransportInventorySource> sources)
        {
            // Use the vanilla carrying priorities with a stable order so redistributing a load gives a repeatable quote.
            return sources.Where(s => !s.Pawn.Dead && !s.Pawn.Destroyed && !VehicleFrameworkAdapter.IsVehiclePawn(s.Pawn))
                .OrderByDescending(s => MassUtility.CanEverCarryAnything(s.Pawn) && !MassUtility.IsOverEncumbered(s.Pawn))
                .ThenByDescending(s => MassUtility.CanEverCarryAnything(s.Pawn))
                .Select(s => s.Owner).FirstOrDefault(o => o.CanAcceptAnyOf(item, false));
        }

        internal static float PersonalMass(Pawn pawn)
        {
            float mass = ServicePodDeliveryPlanner.MassOf(pawn, 1);
            if (pawn.inventory != null)
                foreach (Thing item in pawn.inventory.innerContainer)
                    if (!CustodyCargoPolicy.ShouldRetainWithPawn(item, pawn))
                        mass -= ServicePodDeliveryPlanner.MassOf(item, item.stackCount);
            return mass;
        }

        internal static IEnumerable<Thing> PersonalGear(Pawn pawn)
        {
            if (pawn.equipment != null)
                foreach (Thing item in pawn.equipment.AllEquipmentListForReading) yield return item;
            if (pawn.apparel != null)
                foreach (Thing item in pawn.apparel.WornApparel) yield return item;
            if (pawn.inventory != null)
                foreach (Thing item in pawn.inventory.innerContainer)
                    if (CustodyCargoPolicy.ShouldRetainWithPawn(item, pawn)) yield return item;
        }

        internal static string BuildQuote(TransportRequest request, out TransportQuote quote, out TransportFare? routeFare)
        {
            quote = null;
            routeFare = null;
            var domain = SettlementServicesWorldComponent.Current;
            if (domain == null || request.Caravan == null) return ProviderRequired;
            string error = ProviderBlock(request.Provider, request.Caravan);
            if (error != null) return error;
            error = TransportRoute.ResolveSpecs(request.Mode, request.Provider.Faction.def.techLevel, out TransportSpecs specs);
            if (error != null) return error;
            error = TransportRoute.RouteFare(request.Provider.Tile, request.Destination.Tile, specs, out TransportFare fare);
            if (error != null) return error;
            routeFare = fare;

            TransportSources sources = TransportSources.Resolve(request.Caravan);
            var selectedSources = sources.Passengers.Where(p => request.Passengers.Contains(p.Pawn)).ToList();
            List<Pawn> selected = selectedSources.Select(p => p.Pawn).ToList();
            if (selected.Count != request.Passengers.Count) return sources.HasUnavailablePassengers ? VehicleCompatibility : Error + "Manifest";
            if (selected.Any(p => !CanBookPassenger(p, domain))) return Error + "Manifest";
            List<TransportStack> available = LooseInventory(sources.Inventories, domain).ToList();
            var cargo = new List<TransportStack>();
            foreach (TransportStack stack in available)
            {
                if (!request.Cargo.TryGetValue(stack.Item, out int count)) continue;
                if (count < 1 || count > stack.Count) return Error + "Manifest";
                cargo.Add(stack with { Count = count });
            }
            if (cargo.Count != request.Cargo.Count) return sources.HasUnavailableInventories ? VehicleCompatibility : Error + "Manifest";
            if (selected.Count + cargo.Count == 0)
                return (sources.HasUnavailablePassengers || sources.HasUnavailableInventories)
                    && sources.Passengers.All(p => !CanBookPassenger(p.Pawn, domain)) && available.Count == 0
                    ? VehicleCompatibility : Error + "Empty";

            var passengers = selectedSources.Select(p => new TransportPassenger(p, PersonalMass(p.Pawn), p.Pawn.def, p.Pawn.Faction, p.Pawn.HostFaction)).ToList();
            float mass = passengers.Sum(p => p.Mass) + cargo.Sum(s => ServicePodDeliveryPlanner.MassOf(s.Item, s.Count));
            if (!float.IsFinite(mass) || mass < 0 || mass > specs.Capacity + TransportRoute.MassTolerance) return Error + "Capacity";

            if (request.Destination.IsLocal)
            {
                var parent = TransportRoute.FindLocalDestination(request.Destination);
                if (parent == null) return TransportRoute.InvalidDestination;
                if (!TransportRoute.IsSafeCell(request.Mode, specs.Hull, request.Destination.Cell, parent.Map)) return TransportRoute.LandingBlocked;
            }
            else
            {
                if (!TransportRoute.CanBookWorldDestination(request.Destination.Tile)) return TransportRoute.InvalidDestination;
                if (!CaravanOwnershipRules.HasCapableOwner(selected, Faction.OfPlayer)) return Error + "DestinationOwner";
                if (cargo.Any(s => FindCarrier(s.Item, selected) == null)) return Error + "NoCarrier";
            }

            error = ResolveDeparture(request, sources, selected, out TransportDeparture departure);
            if (error != null) return error;

            // Spend loose silver carried by departing passengers first so it can satisfy their cargo disposition.
            var payment = new List<TransportStack>();
            int due = fare.Total;
            foreach (TransportStack stack in available.Where(s => s.Item.def == ThingDefOf.Silver)
                .OrderByDescending(s => s.Owner.Owner is Pawn_InventoryTracker inventory && request.Passengers.Contains(inventory.pawn)))
            {
                request.Cargo.TryGetValue(stack.Item, out int reserved);
                int count = System.Math.Min(due, stack.Count - reserved);
                if (count > 0) payment.Add(stack with { Count = count });
                due -= count;
                if (due == 0) break;
            }
            if (due > 0) return sources.HasUnavailableInventories ? VehicleCompatibility : InsufficientSilver;

            Dictionary<Thing, int> paid = payment.ToDictionary(s => s.Item, s => s.Count);
            bool emptiesCaravan = departure == TransportDeparture.Empty;
            var remainders = new List<TransportRemainder>();
            foreach (TransportStack stack in available.Where(s => s.Owner.Owner is Pawn_InventoryTracker inventory
                && request.Passengers.Contains(inventory.pawn)))
            {
                request.Cargo.TryGetValue(stack.Item, out int shipped);
                paid.TryGetValue(stack.Item, out int spent);
                int count = stack.Count - shipped - spent;
                if (count == 0) continue;
                ThingOwner receiver = emptiesCaravan ? null : sources.FindReceiver(stack.Item, request.Passengers);
                if (receiver == null && !emptiesCaravan) return sources.HasUnavailableInventories ? VehicleCompatibility : Error + "Remainder";
                remainders.Add(new TransportRemainder(stack with { Count = count }, receiver));
            }

            var gear = selected.SelectMany(PersonalGear).Select(t => new TransportStack(t, t.holdingOwner, t.stackCount)).ToList();
            quote = new TransportQuote(request.Mode, request.Destination, specs, fare, mass, passengers, cargo, payment, remainders, gear,
                departure, sources.Vehicles);
            return null;
        }

        private static string ResolveDeparture(TransportRequest request, TransportSources sources, List<Pawn> selected,
            out TransportDeparture departure)
        {
            departure = TransportDeparture.Empty;
            var remaining = sources.Members.Where(p => !request.Passengers.Contains(p)).ToList();
            string block = CaravanOwnershipRules.GetDepartureBlockKey(request.Caravan, selected, request.Provider, allowVehicleParking: true);
            if (remaining.Count == 0) return block;
            if (sources.HasCapableOwner(request.Caravan.Faction, request.Passengers))
            {
                departure = TransportDeparture.OwnerRemains;
                return block;
            }
            if (selected.Count == 0 || remaining.Any(p => !sources.Vehicles.Contains(p)))
                return CaravanOwnershipRules.LastOwnerDepartureKey;
            if (sources.SeatsIncomplete) return VehicleCompatibility;
            if (block != null || !CaravanOwnershipRules.CanParkVehicleCaravanForDeparture(request.Caravan, selected, request.Provider))
                return CaravanOwnershipRules.LastOwnerDepartureKey;

            departure = TransportDeparture.ParkedVehicles;
            return null;
        }
    }
}
