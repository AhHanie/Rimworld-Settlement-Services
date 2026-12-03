using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Framework.Custody;
using Settlement_Services.Services.Land;
using Verse;
using Verse.AI;

namespace Settlement_Services.Framework.Compat.VehicleFramework
{
    internal sealed partial class VehicleLandTransport
    {
        private FieldInfo formation;
        private PropertyInfo formationDialog;
        private MethodInfo recacheTransferables;
        private Func<bool> checkFormation;
        private FieldInfo assignments;
        private PropertyInfo assignmentList;
        private PropertyInfo assignedVehicle;
        private FieldInfo assignedHandler;
        private MethodInfo boardPawn;
        private MethodInfo removePassenger;
        private FieldInfo handlerVehicle;
        private FieldInfo handlerOwner;
        private PropertyInfo enoughOperators;
        private Func<IEnumerable<Pawn>, Faction, PlanetTile, PlanetTile, PlanetTile, bool, Caravan> exitCaravan;
        private static ExitCapture pendingExit;
        private PackingTilePreview preview;

        private void BindDeparture()
        {
            Type formationType = TypeNamed("Vehicles.World.CaravanFormation");
            formation = Field(formationType, "formation");
            formationDialog = Property(formation.FieldType, "Dialog");
            recacheTransferables = Method(formation.FieldType, "RecacheTransferables");
            checkFormation = Method(formationType, "CheckForErrors").CreateDelegate<Func<bool>>();
            Type helper = TypeNamed("Vehicles.CaravanHelper");
            assignments = Field(helper, "assignedSeats");
            assignmentList = Property(assignments.FieldType, "AllAssignments");
            Type seat = TypeNamed("Vehicles.AssignedSeat");
            assignedVehicle = Property(seat, "Vehicle");
            assignedHandler = Field(seat, "handler");
            Type handler = assignedHandler.FieldType;
            handlerVehicle = Field(handler, "vehicle");
            handlerOwner = Field(handler, "thingOwner");
            boardPawn = Method(vehicleType, "TryAddPawn", typeof(Pawn), handler);
            removePassenger = Method(vehicleType, "RemovePawn", typeof(Pawn));
            enoughOperators = Property(vehicleType, "HasEnoughOperators");
            // Vehicle Framework 1.7.2537 uses PlanetTile for all three world positions.
            exitCaravan = Method(helper, "ExitMapAndCreateVehicleCaravan", typeof(IEnumerable<Pawn>), typeof(Faction),
                typeof(PlanetTile), typeof(PlanetTile), typeof(PlanetTile), typeof(bool))
                .CreateDelegate<Func<IEnumerable<Pawn>, Faction, PlanetTile, PlanetTile, PlanetTile, bool, Caravan>>();
        }

        public string Depart(SettlementLandMapParent parent, Dialog_FormCaravan dialog)
        {
            if (!safetyPatches || !custodyBound || exitCaravan == null
                || !PackingHookInstalled(landSend) || !PackingHookInstalled(landDebugSend))
                return PackingUnavailable;
            if (parent.transfers != 0) return Key + "TransferBusy";
            Map map = parent.Map;
            if (!parent.TryGetArrivalLayout(map, out var layout)) return Key + "RecordError";
            try
            {
                object current = formation.GetValue(null);
                if (current == null || formationDialog.GetValue(current) != dialog) return PackingUnavailable;
                recacheTransferables.Invoke(current, null);
                List<Pawn> selected = TransferableUtility.GetPawnsFromTransferables(dialog.transferables).Distinct().ToList();
                List<Pawn> vehicles = selected.Where(IsVehicle).ToList();
                string blocked = ResolveGroundTile(vehicles, parent.departureTile, false, out PlanetTile tile);
                if (blocked != null) return blocked;
                if (dialog.MassUsage > dialog.MassCapacity) return "TooBigCaravanMassUsage";

                var party = ExpandParty(selected);
                if (party.Any(pawn => !ValidMember(pawn) || pawn.MapHeld != map)
                    || vehicles.Any(vehicle => !vehicle.Spawned || vehicle.Faction != Faction.OfPlayer))
                    return Key + "VehiclePackingChanged";
                var nested = new HashSet<Pawn>(vehicles.SelectMany(Occupants));
                if (PlotVehicles(map).Where(vehicle => !vehicles.Contains(vehicle)).SelectMany(Occupants).Any(party.Contains))
                    return Key + "VehicleDisembarkFirst";

                var seats = new List<SeatChange>();
                var assigned = (IDictionary)assignmentList.GetValue(assignments.GetValue(null));
                foreach (DictionaryEntry item in assigned)
                {
                    Pawn pawn = (Pawn)item.Key;
                    object seat = item.Value;
                    Pawn vehicle = (Pawn)assignedVehicle.GetValue(seat);
                    if (!vehicles.Contains(vehicle) || !party.Contains(pawn)) continue;
                    object handler = assignedHandler.GetValue(seat);
                    ThingOwner owner = (ThingOwner)handlerOwner.GetValue(handler);
                    if (pawn.holdingOwner == owner) continue;
                    if (!pawn.Spawned && (!nested.Contains(pawn) || !assignedHandler.FieldType.IsInstanceOfType(pawn.holdingOwner?.Owner)))
                        return Key + "VehicleDisembarkFirst";
                    seats.Add(new SeatChange(pawn, vehicle, handler, owner));
                }

                if (!checkFormation()) return null; // Framework already displayed the validation message.
                var packing = new VehiclePlotPacking(map, layout.Purchased, party, dialog.transferables, ClaimedCells(map, layout.Ground));
                blocked = packing.Plan();
                if (blocked != null) return blocked;
                blocked = MoveToWorld(parent, party, vehicles, tile, seats, packing, out Caravan formed);
                if (blocked != null) return blocked;

                dialog.Close();
                Messages.Message("MessageReformedCaravan".Translate(), formed, MessageTypeDefOf.TaskCompletion, historical: false);
                return null;
            }
            catch (Exception ex)
            {
                Report($"plot {parent.plotId} packing dialog", ex);
                return Key + "VehicleDepartureFailed";
            }
        }

        public string DepartFromPassage(Pawn pawn, Job job)
        {
            Map map = pawn.Map;
            try
            {
                if (pawn.CurJob != job || job.def != passageExitJob) return ExitUnavailable;
                string blocked = VehicleExitBlock(pawn, map, out var parent, out var layout);
                if (blocked != null) return blocked;
                if (pawn.Position != job.targetA.Cell || !ClearExitFootprint(pawn, layout, pawn.Position, fullRotation.GetValue(pawn)))
                    return ExitNoPath;

                var vehicles = new List<Pawn> { pawn };
                blocked = ResolveGroundTile(vehicles, parent.departureTile, false, out PlanetTile tile);
                if (blocked != null) return blocked;
                blocked = MoveToWorld(parent, ExpandParty(vehicles), vehicles, tile, new List<SeatChange>(), null, out Caravan formed);
                if (blocked != null) return blocked;
                TryRecover(() => Messages.Message("MessageReformedCaravan".Translate(), formed,
                    MessageTypeDefOf.TaskCompletion, historical: false), $"departure message for caravan {formed.ID}");
                return null;
            }
            catch (Exception ex)
            {
                Report(ExitHarmonyId + " transfer", ex);
                return Key + "VehicleDepartureFailed";
            }
        }

        public PlanetTile PackingTile(Dialog_FormCaravan dialog, PlanetTile anchor, PlanetTile footTile)
        {
            if (dialog.transferables == null) return footTile;
            var vehicles = TransferableUtility.GetPawnsFromTransferables(dialog.transferables).Where(IsVehicle).ToList();
            if (vehicles.Count == 0) return footTile;
            ThingDef[] defs = vehicles.Select(vehicle => vehicle.def).Distinct().ToArray();
            long now = Environment.TickCount64;
            if (preview == null || !preview.Dialog.TryGetTarget(out var cached) || cached != dialog || preview.Anchor != anchor
                || now >= preview.Expires || !preview.Defs.SequenceEqual(defs))
            {
                string blocked = ResolveGroundTile(vehicles, anchor, false, out PlanetTile tile);
                preview = new PackingTilePreview(new System.WeakReference<Dialog_FormCaravan>(dialog), anchor, defs, now + 500,
                    blocked == null ? tile : footTile);
            }
            return preview.Tile;
        }

        public string Evacuate(SettlementLandMapParent parent)
        {
            if (!safetyPatches || !custodyBound || exitCaravan == null) return PackingUnavailable;
            Map map = parent.Map;
            if (parent.transfers != 0) return Key + "TransferBusy";
            var vehicles = PlotVehicles(map).ToList();
            if (vehicles.Any(pawn => !pawn.Spawned || pawn.Faction != Faction.OfPlayer)) return Key + "VehicleRecoveryCrew";
            string blocked = ResolveGroundTile(vehicles, parent.departureTile, false, out PlanetTile tile);
            if (blocked != null) return blocked;

            try
            {
                var nested = vehicles.SelectMany(Occupants).ToHashSet();
                var selected = SettlementLandMapParent.LivingPawns(map).Where(pawn => pawn.Spawned && !nested.Contains(pawn)
                    && (pawn.Faction == Faction.OfPlayer || pawn.HostFaction == Faction.OfPlayer)).ToList();
                var party = ExpandParty(selected);
                if (!CaravanOwnershipRules.HasCapableOwner(party, Faction.OfPlayer) || !HasCrew(vehicles))
                    return Key + "VehicleRecoveryCrew";
                return MoveToWorld(parent, party, vehicles, tile, new List<SeatChange>(), null, out _);
            }
            catch (Exception ex)
            {
                Report($"plot {parent.plotId} emergency departure", ex);
                return Key + "VehicleDepartureFailed";
            }
        }

        private bool HasCrew(IEnumerable<Pawn> vehicles) => vehicles.All(vehicle => (bool)enoughOperators.GetValue(vehicle));

        private static List<Pawn> ExpandParty(IEnumerable<Pawn> selected) =>
            selected.SelectMany(pawn => HeldThings(pawn).OfType<Pawn>().Prepend(pawn))
                .Where(pawn => !pawn.Dead).Distinct().ToList();

        private string MoveToWorld(SettlementLandMapParent parent, List<Pawn> party, List<Pawn> vehicles, PlanetTile tile,
            List<SeatChange> seats, VehiclePlotPacking packing, out Caravan formed)
        {
            formed = null;
            Map map = parent.Map;
            if (pendingExit != null || parent.transfers != 0) return Key + "TransferBusy";
            if (!CaravanOwnershipRules.HasCapableOwner(party, Faction.OfPlayer))
                return CaravanOwnershipRules.NoCapableOwnerKey;
            if (party.Any(pawn => !ValidMember(pawn) || pawn.MapHeld != map)) return Key + "VehiclePackingChanged";
            var state = party.Select(pawn => new PawnState(this, pawn)).ToArray();
            var carryHold = new ThingOwner<Thing>(parent);
            var carried = new List<CarriedThing>();
            var capture = new ExitCapture(tile);
            bool committed = false;
            parent.transfers++;
            try
            {
                // Free original seats first, so a change can swap crew in two occupied seats.
                foreach (SeatChange seat in seats)
                    if (seat.Pawn.holdingOwner?.Owner is { } oldHandler)
                    {
                        var oldVehicle = (Pawn)handlerVehicle.GetValue(oldHandler);
                        if (!(bool)removePassenger.Invoke(oldVehicle, new object[] { seat.Pawn }))
                            throw new InvalidOperationException($"Unable to vacate the seat of {seat.Pawn.ThingID}.");
                    }
                foreach (SeatChange seat in seats)
                    if (!(bool)boardPawn.Invoke(seat.Vehicle, new[] { seat.Pawn, seat.Handler })
                        || seat.Pawn.holdingOwner != seat.Owner || !seat.Owner.Contains(seat.Pawn))
                        throw new InvalidOperationException($"Unable to board {seat.Pawn.ThingID}.");
                if (!HasCrew(vehicles)) return Key + "VehicleRecoveryCrew";
                packing?.Apply();

                Pawn[] direct = party.Where(pawn => pawn.Spawned && pawn.Map == map).ToArray();
                var represented = ExpandParty(direct).ToHashSet();
                if (!represented.SetEquals(party) || !vehicles.All(direct.Contains))
                    throw new InvalidOperationException("Some selected pawns are outside the transfer units.");
                HeldState[] expected = SnapshotHeld(direct);
                // The Framework's exit helper calls Pawn.ExitMap, which clears the carry tracker.
                // Keep each carried thing in temporary custody and restore the original holder after exit.
                foreach (Pawn pawn in direct)
                {
                    Thing thing = pawn.carryTracker?.CarriedThing;
                    if (thing == null) continue;
                    ThingOwner origin = pawn.carryTracker.innerContainer;
                    carried.Add(new CarriedThing(thing, origin, pawn.Position));
                    if (!carryHold.TryAddOrTransfer(thing, canMergeWithExistingStacks: false))
                        throw new InvalidOperationException($"Could not secure carried thing {thing.ThingID}.");
                }
                string blocked = ResolveGroundTile(vehicles, tile, true, out _);
                if (blocked != null) return blocked;

                pendingExit = capture;
                try
                {
                    formed = exitCaravan(direct, Faction.OfPlayer, tile, tile, PlanetTile.Invalid, false);
                }
                finally { pendingExit = null; }
                Caravan result = formed;
                if (result == null || result != capture.Caravan || !result.Spawned || result.Destroyed || result.Tile != tile
                    || !result.pawns.InnerListForReading.ToHashSet().SetEquals(direct) || direct.Any(pawn => pawn.Spawned
                        || pawn.holdingOwner != result.pawns || !Find.WorldPawns.Contains(pawn)) || packing?.Verify() == false)
                    throw new InvalidOperationException("Departing vehicle caravan custody could not be verified.");
                if (!RestoreCarried(carried) || !expected.All(item => item.Preserved))
                    throw new InvalidOperationException("Could not verify cargo and carry trackers after departure.");

                committed = true;
                TryRecache(formed);
                return null;
            }
            catch (PackingRejected ex)
            {
                return ex.Reason;
            }
            catch (Exception ex)
            {
                Report($"plot {parent.plotId} vehicle transfer", ex);
                return Key + "VehicleDepartureFailed";
            }
            finally
            {
                try
                {
                    if (!committed)
                    {
                        // A carried pawn must be in its original unit before restoring the party.
                        RestoreCarried(carried.Where(item => item.Thing is Pawn), map);
                        packing?.Rollback();
                        try { RestoreMapParty(map, state, seats, capture.Caravan); }
                        finally { RestoreCarried(carried.Where(item => item.Thing is not Pawn), map); }
                        TryRecover(() => RefreshVehicleCargo(vehicles), $"cargo caches on plot {parent.plotId}");
                        formed = null;
                    }
                }
                finally
                {
                    parent.transfers--;
                    parent.InvalidateOccupancy();
                }
            }
        }

        private void RestoreMapParty(Map map, PawnState[] states, List<SeatChange> seats, Caravan caravan)
        {
            IDisposable guard = caravan is { Destroyed: false } ? PauseRecache(caravan) : null;
            using (guard)
            {
                // Unseat moved crew before restoring either side of a seat swap.
                foreach (SeatChange seat in seats.Where(seat => seat.Pawn.holdingOwner == seat.Owner))
                    TryRecover(() => removePassenger.Invoke(seat.Vehicle, new object[] { seat.Pawn }), seat.Pawn.ThingID);
                foreach (PawnState original in states.Where(state => state.Spawned).Concat(states.Where(state => !state.Spawned)))
                    TryRecover(() =>
                    {
                        try { RestoreMapMember(map, original, caravan); }
                        catch
                        {
                            Pawn pawn = original.Pawn;
                            if (pawn.MapHeld != map)
                            {
                                LandPlotTravel.HoldForRecovery(map, pawn);
                                if (!pawn.Spawned && !pawn.Destroyed && !pawn.Dead && pawn.holdingOwner == null)
                                {
                                    if (caravan is { Spawned: true, Destroyed: false })
                                        caravan.pawns.TryAdd(pawn, canMergeWithExistingStacks: false);
                                    if (!Find.WorldPawns.Contains(pawn))
                                        TargetCustodyService.ParkPawnInWorld(pawn);
                                    if (!Find.WorldPawns.Contains(pawn))
                                        throw new InvalidOperationException($"Could not secure {pawn.ThingID} after vehicle plot rollback.");
                                }
                            }
                            throw;
                        }
                    }, original.Pawn.ThingID);
            }
            if (caravan is { Destroyed: false })
            {
                if (caravan.pawns.Count == 0) TryRecover(caravan.Destroy, $"empty caravan {caravan.ID}");
                else TryRecache(caravan);
            }
        }

        private void RestoreMapMember(Map map, PawnState original, Caravan caravan)
        {
            Pawn pawn = original.Pawn;
            if (pawn.holdingOwner != original.Holder && pawn.holdingOwner != null)
            {
                if (caravan == null || pawn.holdingOwner != caravan.pawns)
                    throw new InvalidOperationException($"Unexpected holder {pawn.holdingOwner.Owner} on rollback.");
                caravan.pawns.Remove(pawn);
            }
            if (original.Spawned && !pawn.Spawned)
            {
                if (IsVehicle(pawn))
                {
                    if (Find.WorldPawns.Contains(pawn)) Find.WorldPawns.RemovePawn(pawn);
                    GenSpawn.Spawn(pawn, original.Cell, map, original.Rotation);
                }
                else LandPlotTravel.RestoreMapPawn(pawn, original.Cell, original.Rotation, map);
                if (pawn.MapHeld == map) original.RestoreAppearance(this);
            }
            else if (!original.Spawned && pawn.holdingOwner != original.Holder && original.Holder != null)
            {
                if (Find.WorldPawns.Contains(pawn)) Find.WorldPawns.RemovePawn(pawn);
                object holder = original.Holder.Owner;
                if (assignedHandler.FieldType.IsInstanceOfType(holder))
                {
                    Pawn vehicle = (Pawn)handlerVehicle.GetValue(holder);
                    boardPawn.Invoke(vehicle, new[] { pawn, holder });
                }
                else original.Holder.TryAdd(pawn, canMergeWithExistingStacks: false);
            }
            if (pawn.MapHeld != map || pawn.holdingOwner != original.Holder || pawn.Spawned != original.Spawned)
            {
                if (!IsVehicle(pawn) && !original.Spawned && pawn.holdingOwner == null)
                    LandPlotTravel.RestoreMapPawn(pawn, original.Cell, original.Rotation, map);
                throw new InvalidOperationException($"Rollback could not restore holder {original.Holder?.Owner} at {original.Cell}.");
            }
        }

        private static bool RestoreCarried(IEnumerable<CarriedThing> carried, Map fallback = null)
        {
            bool restored = true;
            foreach (var (thing, origin, cell) in carried)
            {
                if (origin.Contains(thing) && thing.holdingOwner == origin) continue;
                TryRecover(() =>
                {
                    if (thing.Spawned) thing.DeSpawnOrDeselect();
                    origin.TryAddOrTransfer(thing, canMergeWithExistingStacks: false);
                }, thing.ThingID);
                if (origin.Contains(thing) && thing.holdingOwner == origin) continue;
                restored = false;
                if (fallback == null || thing.Destroyed || thing.Spawned) continue;
                TryRecover(() =>
                {
                    thing.holdingOwner?.Remove(thing);
                    if (thing is Pawn pawn)
                    {
                        LandPlotTravel.RestoreMapPawn(pawn, cell, pawn.Rotation, fallback);
                    }
                    else GenPlace.TryPlaceThing(thing, cell, fallback, ThingPlaceMode.Near);
                }, thing.ThingID);
            }
            return restored;
        }

        private static void TryRecover(Action action, string asset)
        {
            try { action(); }
            catch (Exception ex) { SupportLog.Error($"Vehicle plot rollback for {asset}: {ex}"); }
        }

        private static void CaptureNewCaravan(WorldObject __0)
        {
            if (pendingExit is { Caravan: null } capture && __0 is Caravan caravan
                && active.Handles(caravan) && caravan.Tile == capture.Tile && caravan.Faction == Faction.OfPlayer)
                capture.Caravan = caravan;
        }

        private sealed record SeatChange(Pawn Pawn, Pawn Vehicle, object Handler, ThingOwner Owner);
        private sealed record CarriedThing(Thing Thing, ThingOwner Owner, IntVec3 Cell);
        private sealed record PackingTilePreview(System.WeakReference<Dialog_FormCaravan> Dialog,
            PlanetTile Anchor, ThingDef[] Defs, long Expires, PlanetTile Tile);

        private sealed class ExitCapture(PlanetTile tile)
        {
            internal PlanetTile Tile { get; } = tile;
            internal Caravan Caravan { get; set; }
        }
    }
}
