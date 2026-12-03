using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Framework.Compat.IsoRimProjectZ;
using Settlement_Services.Services.Land;
using Verse;

namespace Settlement_Services.Framework.Compat.VehicleFramework
{
    internal sealed partial class VehicleLandTransport
    {
        private sealed class VehiclePlotPacking
        {
            private readonly Map map;
            private readonly CellRect purchased;
            private readonly List<Pawn> carriers;
            private readonly HashSet<ThingOwner> departingInventories;
            private readonly List<TransferableOneWay> transferables;
            private readonly HashSet<IntVec3> vehicleCells;
            private readonly List<Load> loads = new();
            private readonly List<Drop> drops = new();
            private readonly List<Parcel> moved = new();

            internal VehiclePlotPacking(Map map, CellRect purchased, List<Pawn> party,
                List<TransferableOneWay> transferables, HashSet<IntVec3> vehicleCells)
            {
                this.map = map;
                this.purchased = purchased;
                this.transferables = transferables;
                this.vehicleCells = vehicleCells;
                carriers = party.Where(pawn => pawn.inventory?.innerContainer != null && !pawn.Dead)
                    .DistinctBy(pawn => pawn.inventory.innerContainer).ToList();
                departingInventories = carriers.Select(pawn => (ThingOwner)pawn.inventory.innerContainer).ToHashSet();
            }

            internal string Plan()
            {
                // Prefer already-packed cargo, as the Framework's reform packing does.
                // Keep our own stack journal because the stock packer merges and strips items.
                var seen = new HashSet<Thing>();
                var reserved = new HashSet<IntVec3>();
                foreach (TransferableOneWay transferable in transferables)
                {
                    if (transferable.AnyThing is Pawn || transferable.AnyThing == null) continue;
                    int remaining = transferable.CountToTransfer;
                    foreach (Thing thing in transferable.things.OrderByDescending(item =>
                        item.holdingOwner != null && departingInventories.Contains(item.holdingOwner)))
                    {
                        if (thing == null || thing.Destroyed || thing.MapHeld != map || !seen.Add(thing)) continue;
                        int take = Math.Min(remaining, thing.stackCount);
                        bool alreadyPacked = thing.holdingOwner != null && departingInventories.Contains(thing.holdingOwner);
                        if (take > 0 && !alreadyPacked)
                        {
                            bool minify = thing.def.Minifiable && thing.Spawned && take == 1 && thing.stackCount == 1
                                && InstallBlueprintUtility.ExistingBlueprintFor(thing) == null;
                            if ((thing.def.category != ThingCategory.Item && !minify)
                                || (!thing.Spawned && thing.holdingOwner?.Owner is not (Pawn_InventoryTracker or Pawn_CarryTracker)))
                                return Key + "VehiclePackingItem";
                            loads.Add(new Load(thing, take, minify));
                        }
                        if (alreadyPacked && take < thing.stackCount)
                        {
                            IntVec3 cell = FindDropCell(thing, reserved);
                            if (!cell.IsValid) return Key + "VehiclePackingSpace";
                            reserved.Add(cell);
                            drops.Add(new Drop(thing, thing.stackCount - take, cell));
                        }
                        remaining -= take;
                    }
                    if (remaining != 0) return Key + "VehiclePackingChanged";
                }
                return null;
            }

            private IntVec3 FindDropCell(Thing thing, HashSet<IntVec3> reserved)
            {
                IntVec3 origin = ProjectZAdapter.GroundCellOf(thing.PositionHeld, map);
                if (!origin.IsValid) origin = purchased.CenterCell;
                return purchased.Cells.Where(cell => !reserved.Contains(cell) && ClearDropCell(thing, cell))
                    .OrderBy(cell => cell.DistanceToSquared(origin)).FirstOrDefault(IntVec3.Invalid);
            }

            private bool ClearDropCell(Thing thing, IntVec3 cell) =>
                purchased.Contains(cell) && !vehicleCells.Contains(cell) && cell.Standable(map) && !cell.Fogged(map) && cell.GetItemCount(map) == 0
                && cell.GetMaxItemsAllowedInCell(map) > 0
                && !cell.GetThingList(map).Any(other => other is Fire || GenSpawn.SpawningWipes(thing.def, other.def));

            internal void Apply()
            {
                foreach (Drop drop in drops)
                {
                    if (!ClearDropCell(drop.Thing, drop.Cell)) throw new InvalidOperationException("A cargo drop cell changed.");
                    Parcel parcel = Take(drop.Thing, drop.Count);
                    GenSpawn.Spawn(parcel.Piece, drop.Cell, map, parcel.Rotation);
                    if (parcel.Piece.Map != map || parcel.Piece.Position != drop.Cell)
                        throw new InvalidOperationException($"Could not leave {parcel.Piece.ThingID} on the plot.");
                }
                foreach (Load load in loads)
                {
                    int remaining = load.Count;
                    while (remaining > 0)
                    {
                        Pawn carrier = FindCarrier(load.Thing, remaining, out int count);
                        if (carrier == null) throw new PackingRejected("TooBigCaravanMassUsage");
                        Parcel parcel = Take(load.Thing, count);
                        ThingOwner inventory = carrier.inventory.innerContainer;
                        Thing cargo = parcel.Piece;
                        if (load.Minify)
                        {
                            parcel.Crate = (MinifiedThing)ThingMaker.MakeThing(cargo.def.minifiedDef);
                            parcel.Crate.InnerThing = cargo;
                            if (parcel.Crate.InnerThing != cargo) throw new InvalidOperationException("Could not minify the selected building.");
                            cargo = parcel.Crate;
                        }
                        if (!inventory.TryAdd(cargo, canMergeWithExistingStacks: false) || cargo.holdingOwner != inventory)
                            throw new InvalidOperationException($"Could not load {parcel.Piece.ThingID} into {carrier.ThingID}.");
                        parcel.Destination = inventory;
                        remaining -= count;
                    }
                }
            }

            private Pawn FindCarrier(Thing thing, int remaining, out int count)
            {
                List<Pawn> eligible = carriers.Where(pawn =>
                    pawn.inventory.innerContainer.CanAcceptAnyOf(thing, canMergeWithExistingStacks: false)).ToList();
                count = remaining;
                var enough = eligible.Where(pawn => !MassUtility.WillBeOverEncumberedAfterPickingUp(pawn, thing, remaining)).ToList();
                if (enough.Count != 0)
                    return CaravanInventoryUtility.FindPawnToMoveInventoryTo(thing, enough, null);
                Pawn carrier = eligible.MaxBy(pawn => MassUtility.FreeSpace(pawn));
                if (carrier == null) return null;
                float mass = thing.GetStatValue(StatDefOf.Mass);
                count = mass > 0f ? Math.Min(remaining, (int)(MassUtility.FreeSpace(carrier) / mass)) : remaining;
                return count > 0 ? carrier : null;
            }

            private Parcel Take(Thing thing, int count)
            {
                if (thing.Destroyed || count <= 0 || count > thing.stackCount || thing.MapHeld != map)
                    throw new InvalidOperationException($"Packing source {thing.ThingID} changed.");
                var parcel = new Parcel(thing, count);
                moved.Add(parcel);
                // Record the object before removing a full stack. Owner callbacks can throw after removing it.
                if (count == thing.stackCount)
                {
                    parcel.Piece = thing;
                    if (thing.Spawned) thing.DeSpawnOrDeselect();
                    else thing.holdingOwner?.Remove(thing);
                }
                else parcel.Piece = thing.SplitOff(count);
                return parcel;
            }

            internal bool Verify() => moved.All(parcel => !parcel.Piece.Destroyed && parcel.Piece.stackCount == parcel.Count
                && (parcel.Destination != null
                    ? parcel.LoadedThing.holdingOwner == parcel.Destination && parcel.Destination.Contains(parcel.LoadedThing)
                        && (parcel.Crate == null || parcel.Crate.InnerThing == parcel.Piece)
                    : parcel.Piece.Map == map));

            internal void Rollback()
            {
                for (int index = moved.Count - 1; index >= 0; index--)
                {
                    Parcel parcel = moved[index];
                    TryRecover(() => parcel.Restore(map), parcel.Original.ThingID);
                }
            }

            private sealed record Load(Thing Thing, int Count, bool Minify);
            private sealed record Drop(Thing Thing, int Count, IntVec3 Cell);

            private sealed class Parcel(Thing original, int count)
            {
                private readonly ThingOwner origin = original.Spawned ? null : original.holdingOwner;
                private readonly IntVec3 cell = original.PositionHeld;
                private readonly int previousCount = original.stackCount;
                internal Thing Original { get; } = original;
                internal int Count { get; } = count;
                internal Rot4 Rotation { get; } = original.Rotation;
                internal Thing Piece { get; set; }
                internal MinifiedThing Crate { get; set; }
                internal Thing LoadedThing => Crate ?? Piece;
                internal ThingOwner Destination { get; set; }

                internal void Restore(Map map)
                {
                    if (Piece == null) return;
                    if (Piece == Original && ((origin != null && Piece.holdingOwner == origin && origin.Contains(Piece))
                        || (origin == null && Piece.Map == map && Piece.Position == cell))) return;
                    if (Piece.Spawned) Piece.DeSpawnOrDeselect();
                    else Piece.holdingOwner?.Remove(Piece);
                    if (Crate != null && !Crate.Destroyed) Crate.Destroy(DestroyMode.Vanish);
                    if (Piece != Original && !Original.Destroyed && Original.stackCount + Piece.stackCount == previousCount)
                    {
                        Original.stackCount = previousCount;
                        Piece.Destroy(DestroyMode.Vanish);
                        return;
                    }
                    if (origin?.TryAdd(Piece, canMergeWithExistingStacks: false) == true) return;
                    if (Piece.holdingOwner == null && !Piece.Destroyed)
                        GenSpawn.Spawn(Piece, cell, map, Rotation);
                    if (origin != null || Piece.Map != map || Piece.Position != cell)
                        throw new InvalidOperationException($"Could not restore {Piece.ThingID} to {origin?.Owner} at {cell}.");
                }
            }
        }

        private sealed class PackingRejected(string reason) : Exception
        {
            internal string Reason { get; } = reason;
        }
    }
}
