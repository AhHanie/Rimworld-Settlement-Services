using System;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Framework.Custody;
using Verse;

namespace Settlement_Services.Services.Land
{
    internal static partial class LandPlotTravel
    {
        private const string ExitFailed = LandPlotService.Key + "ExitFailed";

        internal static string ExitPawnBlock(Pawn pawn, Map map)
        {
            var parent = SettlementLandMapParent.For(map);
            if (parent is not { Destroyed: false } || map.Disposed || parent.Map != map
                || !Find.World.pocketMaps.Contains(parent)) return ExitFailed;
            if (parent.transfers != 0 || LandPlotPatches.IsPacking(map)) return LandPlotService.Key + "TransferBusy";
            if (pawn is not { Spawned: true, Drafted: true, IsColonistPlayerControlled: true, IsFreeNonSlaveColonist: true }
                || pawn.Map != map || pawn.holdingOwner != map.spawnedThings || pawn.inventory == null || LandPlotParties.IsVehicle(pawn)
                || !pawn.health.capacities.CapableOf(PawnCapacityDefOf.Moving)
                || !CaravanOwnershipRules.IsCapableOwner(pawn, Faction.OfPlayer))
                return LandPlotService.Key + "ExitIneligible";

            Thing carried = pawn.carryTracker?.CarriedThing;
            return carried is Pawn || (carried != null && pawn.inventory.innerContainer.GetCountCanAccept(carried, false) < carried.stackCount)
                ? LandPlotService.Key + "ExitCarryBlocked" : null;
        }

        internal static string LeaveOnFoot(Pawn pawn, Map map, IntVec3 target)
        {
            string blocked = ExitPawnBlock(pawn, map);
            if (blocked != null) return blocked;
            if (pawn.Position != target || !LandPlotExitOrders.IsExitCell(map, target)) return LandPlotExitOrders.NoPath;

            var parent = SettlementLandMapParent.For(map);
            PlanetTile tile = RecoveryTile(parent.departureTile);
            if (!tile.Valid) return LandPlotService.Key + "NoDepartureTile";

            Thing carried = pawn.carryTracker?.CarriedThing;
            ThingOwner carryContainer = carried?.holdingOwner;
            ThingOwner inventory = pawn.inventory.innerContainer;
            int carriedCount = carried?.stackCount ?? 0;
            Rot4 rotation = pawn.Rotation;
            bool wasWorldPawn = Find.WorldPawns.Contains(pawn);
            bool wasUnloading = pawn.inventory.UnloadEverything;
            Caravan receiver = null;
            bool created = false;
            bool secured = false;
            parent.transfers++;
            try
            {
                float mass = MassUtility.GearAndInventoryMass(pawn)
                    + (carried == null ? 0f : carried.GetStatValue(StatDefOf.Mass) * carriedCount);
                float capacity = MassUtility.Capacity(pawn);
                receiver = Find.WorldObjects.Caravans.FirstOrDefault(c => c.GetType() == typeof(Caravan)
                    && c.Tile == tile && c.autoJoinable && LandPlotParties.For(c) == null && LandPlotService.CaravanBlock(c) == null
                    && CaravanOwnershipRules.CaravanHasCapableOwner(c) && c.MassUsage + mass <= c.MassCapacity + capacity);
                if (receiver == null)
                {
                    if (mass > capacity) return "TooBigCaravanMassUsage";
                    receiver = CaravanMaker.MakeCaravan(Array.Empty<Pawn>(), Faction.OfPlayer, tile, true);
                    created = true;
                }

                if (carried != null && (!inventory.TryAddOrTransfer(carried, false)
                    || carried.holdingOwner != inventory || carried.stackCount != carriedCount))
                    return LandPlotService.Key + "ExitCarryBlocked";

                pawn.DeSpawnOrDeselect();
                secured = MoveToReceiver(pawn, receiver)
                    && (carried == null || (carried.holdingOwner == inventory && carried.stackCount == carriedCount));
                if (!secured) return ExitFailed;
                pawn.inventory.UnloadEverything = false;
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Land plot {parent.plotId} could not transfer {pawn.ThingID} to a caravan: {ex}");
                if (!secured) return ExitFailed;
            }
            finally
            {
                try
                {
                    if (!secured)
                    {
                        if (receiver?.ContainsPawn(pawn) == true) Restore(() => receiver.RemovePawn(pawn));
                        if (!wasWorldPawn && Find.WorldPawns.Contains(pawn)) Restore(() => Find.WorldPawns.RemovePawn(pawn));
                        if (!pawn.Spawned && pawn.holdingOwner == null)
                        {
                            Restore(() =>
                            {
                                RestoreMapPawn(pawn, target, rotation, map);
                                if (pawn.MapHeld == map)
                                {
                                    if (pawn.drafter != null) pawn.drafter.Drafted = true;
                                    pawn.inventory.UnloadEverything = wasUnloading;
                                }
                            });
                        }
                        if (carried != null && carried.holdingOwner != carryContainer)
                        {
                            Restore(() =>
                            {
                                if (carryContainer?.TryAddOrTransfer(carried, false) == true) return;
                                if (pawn.Spawned && carried.holdingOwner == inventory) return;
                                if (carried.holdingOwner == null && GenPlace.TryPlaceThing(carried, target, map, ThingPlaceMode.Near)) return;
                                throw new InvalidOperationException($"Could not restore carried stack {carried.ThingID}.");
                            });
                        }
                        if (receiver != null)
                        {
                            if (created && receiver.pawns.Count == 0) Restore(receiver.Destroy);
                            else Restore(receiver.RecacheInventory);
                        }
                    }
                }
                finally
                {
                    parent.transfers--;
                    parent.InvalidateOccupancy();
                }
            }

            try
            {
                receiver.RecacheInventory();
                if (created)
                {
                    receiver.autoJoinable = true;
                    receiver.Name = CaravanNameGenerator.GenerateCaravanName(receiver);
                    parent.Notify_CaravanFormed(receiver);
                    // Only maps created for a caravan incident carry over the original party's route.
                    if (parent.def.isTempIncidentMapOwner) map.retainedCaravanData.Notify_CaravanFormed(receiver);
                    Messages.Message("MessagePawnLeftMapAndCreatedCaravan".Translate(pawn.LabelShort, pawn).CapitalizeFirst(),
                        receiver, MessageTypeDefOf.TaskCompletion);
                }
                pawn.relations?.Notify_ExitedMap();
                QuestUtility.SendQuestTargetSignals(pawn.questTags, "LeftMap", pawn.Named("SUBJECT"));
                Find.FactionManager.Notify_PawnLeftMap(pawn);
                Find.IdeoManager.Notify_PawnLeftMap(pawn);
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Land plot {parent.plotId} transferred {pawn.ThingID}, but the caravan departure notification failed: {ex}");
            }
            return null;

            void Restore(Action restore)
            {
                try { restore(); }
                catch (Exception ex) { SupportLog.Error($"Land plot {parent.plotId} could not restore {pawn.ThingID} after an exit: {ex}"); }
            }
        }
    }
}
