using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Domain;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework.Custody;
using Verse;

namespace Settlement_Services.Services.Land
{
    internal static partial class LandPlotTravel
    {
        internal static bool TileExists(PlanetTile tile)
        {
            if (!tile.Valid) return false;
            try
            {
                return tile.Layer is PlanetLayer layer && tile.tileId < layer.TilesCount;
            }
            catch (KeyNotFoundException)
            {
                return false;
            }
        }

        internal static bool CanUseTile(PlanetTile tile) => TileExists(tile) && tile.LayerDef.canFormCaravans
            && !tile.LayerDef.isSpace && !Find.World.Impassable(tile);

        internal static PlanetTile RecoveryTile(PlanetTile hostTile)
        {
            if (CanUseTile(hostTile)) return hostTile;
            if (TileExists(hostTile) && hostTile.LayerDef.canFormCaravans && !hostTile.LayerDef.isSpace
                && GenWorldClosest.TryFindClosestPassableTile(hostTile, out PlanetTile alternate) && CanUseTile(alternate))
                return alternate;
            return Find.Maps.Where(map => map.IsPlayerHome).Select(map => map.Tile)
                .FirstOrDefault(CanUseTile, PlanetTile.Invalid);
        }

        internal static bool HeldForVehicles(LandPlotRecord plot) => plot.Due(LandPlotPolicy.Now)
            && LandPlotParties.PlotVehicles(plot.Map).Any();

        internal static PlanetTile VisitTile(LandPlotRecord plot, Caravan caravan)
        {
            ResolveVisit(plot, caravan, out PlanetTile tile);
            return tile;
        }

        private static string ResolveVisit(LandPlotRecord plot, Caravan caravan, out PlanetTile tile)
        {
            Settlement host = WorldObjectLookup.ResolveSettlement(plot.hostId);
            bool exact = !plot.Due(LandPlotPolicy.Now) && !plot.RecoveryOnly(LandPlotPolicy.Now) && !plot.recoveryError
                && host is { Spawned: true, Destroyed: false, Visitable: true } && LandPlotService.EligibleHost(host)
                && host.Faction?.HostileTo(Faction.OfPlayer) != true;
            return ResolveVisit(caravan, exact ? host.Tile : plot.hostTile, exact, plot.bunkerInterior, out tile);
        }

        private static string ResolveVisit(Caravan caravan, PlanetTile anchor, bool exact, bool bunker, out PlanetTile tile)
        {
            if (LandPlotParties.For(caravan) is { } transport)
                return transport.ResolveEntry(caravan, anchor, exact, bunker, out tile);
            tile = RecoveryTile(anchor);
            return tile.Valid ? null : LandPlotService.Key + "NoDepartureTile";
        }

        internal static PlanetTile OrphanVisitTile(SettlementLandMapParent parent, Caravan caravan)
        {
            ResolveOrphanVisit(parent, caravan, out PlanetTile tile);
            return tile;
        }

        private static string ResolveOrphanVisit(SettlementLandMapParent parent, Caravan caravan, out PlanetTile tile) =>
            ResolveVisit(caravan, parent.departureTile, false,
                parent.Map?.generatorDef?.defName == LandPlotService.BunkerGeneratorName, out tile);

        internal static string EntryBlock(LandPlotRecord plot, Caravan caravan)
        {
            if (plot == null || SettlementServicesWorldComponent.Current?.LandPlotAtHost(plot.hostId) != plot)
                return LandPlotService.Invalid;
            if (plot.recoveryError && (plot.Map == null || plot.parent.Contract != plot))
                return LandPlotService.Key + "RecordError";
            if (!plot.recoveryError && plot.Due(LandPlotPolicy.Now) && !HeldForVehicles(plot))
                return LandPlotService.Key + "Closed";
            if (!LandPlotPatches.Ready) return LandPlotService.PatchFailure;
            string blocked = LandPlotService.CaravanBlock(caravan);
            if (blocked != null) return blocked;
            blocked = ResolveVisit(plot, caravan, out PlanetTile tile);
            if (blocked != null) return blocked;
            if (caravan.Tile != tile) return "SettlementServices.Error.CollectCaravanWrongTile";
            if (plot.parent is { transfers: > 0 } || LandPlotPatches.IsPacking(plot.Map))
                return LandPlotService.Key + "TransferBusy";
            Settlement host = WorldObjectLookup.ResolveSettlement(plot.hostId);
            if (plot.Map == null)
            {
                if (plot.generated || plot.parent != null) return LandPlotService.Key + "RecordError";
                if (!LandPlotService.CanEnterNormally(plot, host, caravan))
                    return LandPlotService.Key + "EmptyRecovery";
                if (Find.Maps.Count >= LandPlotPolicy.LoadedMapLimit) return LandPlotService.MapLimit;
                return LandPlotService.GenerationBlock(plot.bunkerInterior);
            }
            return null;
        }

        internal static string Enter(LandPlotRecord plot, Caravan caravan)
        {
            string blocked = EntryBlock(plot, caravan);
            if (blocked != null) return blocked;

            Map map = plot.Map ?? Generate(plot);
            if (map == null) return LandPlotService.Key + "GenerationFailed";
            return TransferIntoPlot(plot.parent, caravan);
        }

        internal static string EnterOrphan(SettlementLandMapParent parent, Caravan caravan)
        {
            string blocked = OrphanEntryBlock(parent, caravan);
            return blocked ?? TransferIntoPlot(parent, caravan);
        }

        internal static string OrphanEntryBlock(SettlementLandMapParent parent, Caravan caravan)
        {
            if (!LandPlotPatches.Ready) return LandPlotService.PatchFailure;
            string blocked = LandPlotService.CaravanBlock(caravan);
            if (blocked != null) return blocked;
            if (!Find.World.pocketMaps.Contains(parent) || parent.Map == null || parent.Contract != null)
                return LandPlotService.Invalid;
            if (parent.transfers != 0 || LandPlotPatches.IsPacking(parent.Map))
                return LandPlotService.Key + "TransferBusy";
            blocked = ResolveOrphanVisit(parent, caravan, out PlanetTile tile);
            if (blocked != null) return blocked;
            return caravan.Tile == tile ? null : "SettlementServices.Error.CollectCaravanWrongTile";
        }

        private static string TransferIntoPlot(SettlementLandMapParent parent, Caravan caravan)
        {
            string blocked = LandPlotService.CaravanBlock(caravan);
            if (blocked != null) return blocked;
            if (parent.transfers != 0 || LandPlotPatches.IsPacking(parent.Map))
                return LandPlotService.Key + "TransferBusy";
            if (LandPlotParties.For(caravan) is { } transport)
            {
                string error = transport.Enter(parent, caravan);
                if (error == null) CameraJumper.TryJump(SettlementLandMapParent.ArrivalCenter(parent.Map), parent.Map);
                return error;
            }
            Map map = parent.Map;
            List<Pawn> party = caravan.PawnsListForReading.ToList();
            var vehicleCells = LandPlotParties.Optional?.ClaimedCells(map);
            CellRect purchased = SettlementLandMapParent.PurchasedArea(map);
            List<IntVec3> cells = purchased.Cells.Where(cell => cell.Standable(map) && !cell.Fogged(map)
                    && vehicleCells?.Contains(cell) != true
                    && cell.GetFirstPawn(map) == null && cell.GetFirstThing<Fire>(map) == null)
                .OrderBy(cell => cell.DistanceToSquared(purchased.CenterCell)).ToList();
            if (cells.Count < party.Count) return LandPlotService.Key + "ArrivalBlocked";
            var arrival = new Dictionary<Pawn, IntVec3>(party.Count);
            foreach (Pawn pawn in party)
            {
                int index = cells.FindIndex(cell => cell.WalkableBy(map, pawn));
                if (index < 0) return LandPlotService.Key + "ArrivalBlocked";
                arrival.Add(pawn, cells[index]);
                cells.RemoveAt(index);
            }
            var caravanTile = caravan.Tile;
            parent.transfers++;
            try
            {
                CaravanEnterMapUtility.Enter(caravan, map, pawn => arrival[pawn]);
                if (party.Any(pawn => pawn.MapHeld != map) || !caravan.Destroyed)
                    throw new InvalidOperationException("Caravan entry did not transfer the whole party.");
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Land plot {parent.plotId} entry failed: {ex}");
                RestoreEntryParty(caravan, party, caravanTile, map, parent.plotId);
                return LandPlotService.Key + "EntryFailed";
            }
            finally
            {
                parent.transfers--;
                parent.InvalidateOccupancy();
            }

            CameraJumper.TryJump(purchased.CenterCell, map);
            return null;
        }

        private static void RestoreEntryParty(Caravan original, List<Pawn> party, PlanetTile tile, Map map, int plotId)
        {
            Caravan receiver = original.Spawned && !original.Destroyed ? original
                : CaravanMaker.MakeCaravan(Array.Empty<Pawn>(), Faction.OfPlayer, tile, true);
            foreach (Pawn pawn in party)
            {
                if (receiver.ContainsPawn(pawn)) continue;
                try
                {
                    if (!MovePawn(pawn, map, receiver))
                        SupportLog.Error($"Land plot {plotId} could not verify caravan rollback for pawn {pawn.thingIDNumber}.");
                }
                catch (Exception ex)
                {
                    SupportLog.Error($"Land plot {plotId} could not restore pawn {pawn.thingIDNumber}: {ex}");
                }
            }
            if (receiver.PawnsListForReading.Count == 0) receiver.Destroy();
            else
            {
                receiver.Name = CaravanNameGenerator.GenerateCaravanName(receiver);
                receiver.RecacheInventory();
            }
        }

        private static Map Generate(LandPlotRecord plot)
        {
            SettlementLandMapParent parent = null;
            bool busy = false;
            try
            {
                MapGeneratorDef generator = LandPlotService.GeneratorFor(plot.bunkerInterior)
                    ?? throw new InvalidOperationException("The land map generator is unavailable.");
                parent = (SettlementLandMapParent)WorldObjectMaker.MakeWorldObject(LandPlotService.ParentDef);
                parent.plotId = plot.id;
                parent.hostId = plot.hostId;
                parent.departureTile = plot.hostTile;
                parent.Tile = PlanetTile.Invalid;
                parent.SetFaction(Faction.OfPlayer);
                parent.mapGenerator = generator;
                if (LandPlotExitOrders.Ready && SettlementLandMapParent.IsPlotGenerator(generator))
                    parent.layoutVersion = LandPlotLayoutVersion.ExitPassage;
                var layout = new LandPlotLayout(parent.layoutVersion, plot.width, plot.length);
                parent.transfers++;
                busy = true;
                Map map = MapGenerator.GenerateMap(layout.MapSize, parent,
                    parent.mapGenerator, isPocketMap: true);
                if (!parent.MatchesPlotMap(plot, map) || parent.Map != map || !parent.terrainGenerated)
                    throw new InvalidOperationException("Land map generation did not complete.");
                if (layout.HasPassage)
                    LandPlotPassageGeneration.Validate(map, layout, plot.bunkerInterior, finalized: true);
                Find.World.pocketMaps.Add(parent);
                plot.parent = parent;
                plot.generated = true;
                return map;
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Land plot {plot.id} generation failed at host {plot.hostId}: {ex}");
                if (busy)
                {
                    parent.transfers--;
                    busy = false;
                }
                if (parent != null && !TryRemoveMap(parent))
                {
                    plot.parent = parent;
                    plot.generated = parent.Map != null;
                    plot.recoveryError = true;
                    if (!Find.World.pocketMaps.Contains(parent)) Find.World.pocketMaps.Add(parent);
                }
                return null;
            }
            finally
            {
                if (parent != null)
                {
                    if (busy) parent.transfers--;
                    parent.InvalidateOccupancy();
                }
            }
        }

        internal static bool TryRemoveMap(SettlementLandMapParent parent, Action<Exception> reportError = null)
        {
            Map map = parent.Map;
            try
            {
                if (map != null)
                {
                    if (parent.transfers != 0 || LandPlotPatches.IsPacking(map)
                        || SettlementLandMapParent.LivingPawns(map).Any()) return false;
                    Current.Game.DeinitAndRemoveMap(map, notifyPlayer: false);
                }
            }
            catch (Exception ex)
            {
                if (reportError != null) reportError(ex);
                else SupportLog.Error($"Land plot {parent.plotId} teardown failed for parent {parent.ID} and map {map?.uniqueID}: {ex}");
            }
            if (parent.Map != null) return false;
            Find.World.pocketMaps.Remove(parent);
            return true;
        }

        internal static bool Evacuate(SettlementLandMapParent parent)
        {
            Map map = parent.Map;
            if (map == null) return true;
            if (parent.transfers != 0 || LandPlotPatches.IsPacking(map)) return false;
            if (LandPlotParties.PlotVehicles(map).Any())
            {
                string blocked = LandPlotParties.Optional.Evacuate(parent);
                if (blocked != null && parent.lastVehicleRecoveryBlock != blocked)
                {
                    parent.lastVehicleRecoveryBlock = blocked;
                    Messages.Message((LandPlotService.Key + "VehicleRecoveryHeld").Translate(blocked.Translate()),
                        new LookTargets(SettlementLandMapParent.ArrivalCenter(map), map), MessageTypeDefOf.CautionInput);
                }
                if (blocked != null) return false;
                parent.lastVehicleRecoveryBlock = null;
                if (LandPlotParties.PlotVehicles(map).Any()) return false;
            }
            List<Pawn> occupants = SettlementLandMapParent.LivingPawns(map).Distinct().ToList();
            if (occupants.Count == 0) return true;

            PlanetTile tile = RecoveryTile(parent.departureTile);
            Caravan receiver = null;
            if (tile.Valid)
            {
                receiver = Find.WorldObjects.Caravans.FirstOrDefault(c => c.GetType() == typeof(Caravan) && c.Tile == tile
                    && LandPlotService.CaravanBlock(c) == null && CaravanOwnershipRules.CaravanHasCapableOwner(c));
                if (receiver == null && CaravanOwnershipRules.HasCapableOwner(occupants, Faction.OfPlayer))
                    receiver = CaravanMaker.MakeCaravan(Array.Empty<Pawn>(), Faction.OfPlayer, tile, true);
            }

            parent.transfers++;
            bool secured = true;
            try
            {
                foreach (Pawn pawn in occupants.OrderByDescending(p => CaravanOwnershipRules.IsCapableOwner(p, Faction.OfPlayer)))
                    secured &= MovePawn(pawn, map, receiver);
            }
            finally
            {
                parent.transfers--;
                parent.InvalidateOccupancy();
                if (receiver != null)
                {
                    if (receiver.PawnsListForReading.Count == 0) receiver.Destroy();
                    else
                    {
                        receiver.Name = CaravanNameGenerator.GenerateCaravanName(receiver);
                        receiver.RecacheInventory();
                    }
                }
            }
            return secured && !SettlementLandMapParent.LivingPawns(map).Any();
        }

        private static bool MovePawn(Pawn pawn, Map map, Caravan receiver)
        {
            if (receiver?.ContainsPawn(pawn) == true) return true;
            if (pawn.MapHeld != map && pawn.holdingOwner != null) return false;
            ThingOwner origin = pawn.holdingOwner;
            IntVec3 cell = pawn.PositionHeld;
            bool spawned = pawn.Spawned;
            bool secured = false;
            try
            {
                Thing carried = pawn.carryTracker?.CarriedThing;
                if (carried != null && carried is not Pawn
                    && pawn.inventory?.innerContainer.TryAddOrTransfer(carried, false) != true) return false;
                if (spawned) pawn.DeSpawnOrDeselect();
                if (pawn.holdingOwner != null && !pawn.holdingOwner.Remove(pawn)) return false;
                if (receiver != null)
                {
                    secured = MoveToReceiver(pawn, receiver);
                }
                else
                {
                    TargetCustodyService.ParkPawnInWorld(pawn);
                    secured = Find.WorldPawns.Contains(pawn);
                    if (secured)
                    {
                        SettlementServicesWorldComponent.Current.QueueHomeDelivery(new TargetSnapshot
                        {
                            kind = TargetKind.Pawn, liveThing = pawn, snapshotLabel = pawn.LabelShortCap,
                            snapshotDefName = pawn.def.defName
                        });
                    }
                }
                return secured;
            }
            finally
            {
                if (!secured && pawn.MapHeld != map)
                {
                    if (receiver?.ContainsPawn(pawn) == true) receiver.RemovePawn(pawn);
                    if (Find.WorldPawns.Contains(pawn)) Find.WorldPawns.RemovePawn(pawn);
                    if (pawn.holdingOwner == null && (origin == null || origin.Owner is Caravan || !origin.TryAdd(pawn, false)))
                        GenSpawn.Spawn(pawn, cell.InBounds(map) ? cell : SettlementLandMapParent.ArrivalCenter(map), map);
                }
            }
        }

        private static bool MoveToReceiver(Pawn pawn, Caravan receiver)
        {
            if (pawn.Spawned || !receiver.pawns.TryAdd(pawn, false)) return false;
            if (!Find.WorldPawns.Contains(pawn)) Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
            return !pawn.Spawned && pawn.holdingOwner == receiver.pawns && receiver.ContainsPawn(pawn)
                && Find.WorldPawns.Contains(pawn);
        }
    }
}
