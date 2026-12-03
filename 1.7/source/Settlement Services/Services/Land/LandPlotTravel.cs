using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Domain;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework.Compat.IsoRimProjectZ;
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
            return ResolveVisit(caravan, exact ? host.Tile : plot.hostTile, exact, out tile);
        }

        private static string ResolveVisit(Caravan caravan, PlanetTile anchor, bool exact, out PlanetTile tile)
        {
            if (LandPlotParties.For(caravan) is { } transport)
                return transport.ResolveEntry(caravan, anchor, exact, out tile);
            tile = RecoveryTile(anchor);
            return tile.Valid ? null : LandPlotService.Key + "NoDepartureTile";
        }

        internal static PlanetTile OrphanVisitTile(SettlementLandMapParent parent, Caravan caravan)
        {
            ResolveOrphanVisit(parent, caravan, out PlanetTile tile);
            return tile;
        }

        private static string ResolveOrphanVisit(SettlementLandMapParent parent, Caravan caravan, out PlanetTile tile) =>
            ResolveVisit(caravan, parent.departureTile, false, out tile);

        internal static string EntryBlock(LandPlotRecord plot, Caravan caravan)
        {
            if (plot == null || SettlementServicesWorldComponent.Current?.LandPlotAtHost(plot.hostId) != plot)
                return LandPlotService.Invalid;
            if (!plot.ValidFloorCount && plot.Map == null) return LandPlotService.Key + "RecordError";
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
                if (plot.floorCount > 1 && !ProjectZAdapter.GenerationReady)
                    return LandPlotService.Key + "ProjectZRequired";
                if (!LandPlotService.CanEnterNormally(plot, host, caravan))
                    return LandPlotService.Key + "EmptyRecovery";
                if (Find.Maps.Count >= LandPlotPolicy.LoadedMapLimit) return LandPlotService.MapLimit;
                return LandPlotService.GenerationBlock(plot.bunkerInterior);
            }
            return plot.parent.TryGetArrivalLayout(plot.Map, out _) ? null : LandPlotService.Key + "RecordError";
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
            if (!parent.TryGetArrivalLayout(parent.Map, out _)) return LandPlotService.Key + "RecordError";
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
            Map map = parent.Map;
            if (!parent.TryGetArrivalLayout(map, out var layout)) return LandPlotService.Key + "RecordError";
            if (LandPlotParties.For(caravan) is { } transport)
            {
                string error = transport.Enter(parent, caravan);
                if (error == null) CameraJumper.TryJump(layout.Center, map);
                return error;
            }
            List<Pawn> party = caravan.PawnsListForReading.ToList();
            var vehicleCells = LandPlotParties.Optional?.ClaimedCells(map, layout.Ground);
            CellRect purchased = layout.Purchased;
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
            IntVec3 expectedSize = IntVec3.Invalid;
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
                expectedSize = layout.MapSize;
                parent.transfers++;
                busy = true;
                Map map;
                if (plot.floorCount > 1)
                    parent.PendingFloorPlan = new ProjectZAdapter.FloorPlan(generator, expectedSize, plot.floorCount);
                try
                {
                    map = MapGenerator.GenerateMap(expectedSize, parent, generator, isPocketMap: true);
                }
                finally
                {
                    parent.PendingFloorPlan = null;
                }
                if (!parent.MatchesPlotMap(plot, map) || parent.Map != map || !parent.terrainGenerated)
                    throw new InvalidOperationException("Land map generation did not complete.");
                if (!layout.Center.Standable(map) || layout.Center.Fogged(map))
                    throw new InvalidOperationException("The plot's ground clearing did not generate.");
                if (plot.floorCount > 1) ValidateOpenAir(map, layout.Ground.Height);
                if (layout.HasPassage)
                    LandPlotPassageGeneration.Validate(map, layout, plot.bunkerInterior, finalized: true);
                Find.World.pocketMaps.Add(parent);
                plot.parent = parent;
                plot.generated = true;
                return map;
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Land plot {plot.id} generation failed at host {plot.hostId}. "
                    + $"Expected ground {expectedSize}, {plot.floorCount} floor(s). Actual: {DescribeMap(parent?.Map)}. {ex}");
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

        private static string DescribeMap(Map map)
        {
            if (map == null) return "no map";
            try
            {
                string groundSize = ProjectZAdapter.TryGetGround(map, out var ground)
                    ? $"{ground.Width}x{ground.Height}" : "unverified";
                return $"ground {groundSize}, allocated {map.Size}, {ProjectZAdapter.FloorCount(map)} floor(s)";
            }
            catch (Exception ex)
            {
                return $"allocated {map.Size}, geometry read failed ({ex.Message})";
            }
        }

        private static void ValidateOpenAir(Map map, int groundRows)
        {
            TerrainDef openAir = ProjectZAdapter.OpenAir;
            for (int z = groundRows; z < map.Size.z; z++)
                for (int x = 0; x < map.Size.x; x++)
                {
                    var cell = new IntVec3(x, 0, z);
                    if (cell.GetTerrain(map) != openAir || cell.Fogged(map))
                        throw new InvalidOperationException($"Plot annex cell {cell} did not generate as clear open air.");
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
                    IntVec3 target = SettlementLandMapParent.GroundTarget(map);
                    Messages.Message((LandPlotService.Key + "VehicleRecoveryHeld").Translate(blocked.Translate()),
                        target.IsValid ? new LookTargets(target, map) : new LookTargets(), MessageTypeDefOf.CautionInput);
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
            Rot4 rotation = pawn.Rotation;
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
                    try
                    {
                        if (origin != null && origin.Owner is not Caravan && pawn.holdingOwner == null)
                            origin.TryAdd(pawn, canMergeWithExistingStacks: false);
                    }
                    finally
                    {
                        if (pawn.MapHeld != map) RestoreMapPawn(pawn, cell, rotation, map);
                    }
                }
            }
        }

        internal static void RestoreMapPawn(Pawn pawn, IntVec3 origin, Rot4 rotation, Map map)
        {
            if (pawn.Destroyed || pawn.Dead || pawn.MapHeld == map) return;
            try
            {
                if (pawn.holdingOwner == null && !pawn.Spawned)
                {
                    int floor = ProjectZAdapter.FloorOf(origin, map);
                    IntVec3 cell = floor >= 0 && Clear(origin) ? origin : IntVec3.Invalid;
                    if (!cell.IsValid && SettlementLandMapParent.For(map) is { } parent
                        && parent.TryGetArrivalLayout(map, out var layout))
                    {
                        if (floor >= 0)
                            cell = GenRadial.RadialCellsAround(origin, 8f, useCenter: false).FirstOrDefault(
                                candidate => ProjectZAdapter.FloorOf(candidate, map) == floor
                                    && layout.Purchased.Contains(ProjectZAdapter.GroundCellOf(candidate, map)) && Clear(candidate),
                                IntVec3.Invalid);
                        if (!cell.IsValid) cell = layout.Purchased.Cells.FirstOrDefault(Clear, IntVec3.Invalid);
                    }
                    if (cell.IsValid)
                    {
                        if (Find.WorldPawns.Contains(pawn)) Find.WorldPawns.RemovePawn(pawn);
                        GenSpawn.Spawn(pawn, cell, map, rotation);
                        if (pawn.MapHeld == map) return;
                    }
                }
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Could not restore pawn {pawn.ThingID} to plot map {map.uniqueID}: {ex}");
            }

            if (pawn.MapHeld == map) return;
            HoldForRecovery(map, pawn);
            if (pawn.holdingOwner == null && !pawn.Spawned)
            {
                TargetCustodyService.ParkPawnInWorld(pawn);
                if (!Find.WorldPawns.Contains(pawn))
                    throw new InvalidOperationException($"Could not secure {pawn.ThingID} after plot rollback.");
                SettlementServicesWorldComponent.Current.QueueHomeDelivery(new TargetSnapshot
                {
                    kind = TargetKind.Pawn, liveThing = pawn, snapshotLabel = pawn.LabelShortCap,
                    snapshotDefName = pawn.def.defName
                });
            }
            bool Clear(IntVec3 candidate) => candidate.Standable(map) && candidate.WalkableBy(map, pawn)
                && candidate.GetThingList(map).All(thing => thing is not (Pawn or Fire) && !GenSpawn.SpawningWipes(pawn.def, thing.def));
        }

        internal static void HoldForRecovery(Map map, Pawn pawn)
        {
            if (SettlementLandMapParent.For(map)?.Contract is { } plot)
            {
                plot.recoveryError = true;
                SettlementServicesWorldComponent.Current.RescheduleLandPlots();
            }
            SupportLog.Error($"Plot map {map.uniqueID} needs recovery after rollback of {pawn.ThingID}.");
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
