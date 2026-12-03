using System;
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
        private const string ExitHarmonyId = HarmonyId + ".exit";
        private const string ExitNoPath = Key + "VehicleExitNoPath";
        private const string ExitIneligible = Key + "VehicleExitIneligible";
        private const string ExitUnavailable = Key + "VehicleExitUnavailable";
        private static readonly Rot4[] ExitRotations = { Rot4.North, Rot4.South, Rot4.East, Rot4.West };
        private JobDef passageExitJob;
        private bool exitOrderReady;
        private PropertyInfo canMoveFinal;
        private PropertyInfo allPawnsAboard;
        private PropertyInfo fullRotation;
        private PropertyInfo rotationValid;
        private ConstructorInfo cardinalRotation;
        private MethodInfo projectedCells;
        private MethodInfo drivable;
        private MethodInfo vehicleStandable;
        private MethodInfo vehicleCanReach;
        private FieldInfo vehiclePather;
        private PropertyInfo vehicleMoving;
        private PropertyInfo vehicleDestination;
        private MethodInfo stopVehiclePath;
        private MethodInfo setEndRotation;

        private void InstallExitOrder()
        {
            // Existing jobs need to stop the follower if Just Leave Already was removed.
            vehiclePather = Field(vehicleType, "vehiclePather");
            Type follower = vehiclePather.FieldType;
            vehicleMoving = Property(follower, "Moving");
            stopVehiclePath = Method(follower, "StopDead");

            // The passage integration finishes installing after the compatibility registry.
            if (!LandPlotExitOrders.JustLeaveAlreadyLoaded()) return;
            if (!safetyPatches || !custodyBound || exitCaravan == null || enoughOperators == null || classification == null)
                throw new InvalidOperationException("Vehicle plot transfer or ground travel bindings are unavailable.");

            passageExitJob = DefDatabase<JobDef>.GetNamedSilentFail("SettlementServices_LeaveLandByVehicle");
            if (passageExitJob?.driverClass != typeof(JobDriver_LeaveSettlementLandByVehicle))
                throw new MissingMemberException("SettlementServices_LeaveLandByVehicle JobDef");
            canMoveFinal = Property(vehicleType, "CanMoveFinal");
            allPawnsAboard = Property(vehicleType, "AllPawnsAboard");
            fullRotation = Property(vehicleType, "FullRotation");
            Type rotation = fullRotation.PropertyType;
            rotationValid = Property(rotation, "IsValid");
            cardinalRotation = rotation.GetConstructor(new[] { typeof(Rot4) })
                ?? throw new MissingMethodException(rotation.FullName, ".ctor(Rot4)");
            projectedCells = Method(vehicleType, "InhabitedCellsProjected", typeof(IntVec3), rotation, typeof(int));
            drivable = Method(TypeNamed("Vehicles.Ext_Vehicles"), "Drivable", vehicleType, typeof(IntVec3));
            vehicleStandable = Method(TypeNamed("Vehicles.GenGridVehicles"), "Standable", typeof(IntVec3), vehicleType, typeof(Map));
            vehicleCanReach = Method(TypeNamed("Vehicles.VehicleReachabilityUtility"), "CanReachVehicle", vehicleType,
                typeof(LocalTargetInfo), typeof(PathEndMode), typeof(Danger), typeof(TraverseMode));
            vehicleDestination = Property(follower, "Destination");
            setEndRotation = Method(follower, "SetEndRotation", rotation);

            MethodInfo provider = Method(TypeNamed("Vehicles.FloatMenuOptionProvider_OrderVehicle"),
                "GetSingleOption", typeof(FloatMenuContext));
            new Harmony(ExitHarmonyId).Patch(provider, postfix: new HarmonyMethod(typeof(VehicleLandTransport), nameof(OfferVehicleExit)));
            exitOrderReady = true;
            SupportLog.Info("Enabled Vehicle Framework passage orders for settlement land.");
        }

        private static void OfferVehicleExit(FloatMenuContext __0, ref FloatMenuOption __result)
        {
            if (__result == null || active?.exitOrderReady != true || __0.IsMultiselect
                || __0.FirstSelectedPawn is not { Faction: var faction } pawn || faction != Faction.OfPlayer
                || !active.IsVehicle(pawn) || pawn.Map != __0.map
                || !LandPlotExitOrders.TryGetPassage(__0.map, out CellRect passage)
                || !LandPlotExitOrders.IsExitCell(__0.map, passage, __0.ClickedCell, pawn)) return;

            Map map = __0.map;
            IntVec3 click = __0.ClickedCell;
            try
            {
                if (!active.IsGroundVehicle(pawn)) return;
                string blocked = active.FindExitApproach(pawn, map, click, out _, out _);
                __result = new FloatMenuOption(
                    (blocked ?? Key + "ExitByVehicle").Translate(),
                    blocked == null ? () => active.OrderVehicleExit(pawn, map, click) : null,
                    MenuOptionPriority.GoHere)
                {
                    isGoto = true,
                    autoTakeable = blocked == null,
                    autoTakeablePriority = 10f
                };
            }
            catch (Exception ex)
            {
                active.Report(ExitHarmonyId + " menu", ex);
            }
        }

        private void OrderVehicleExit(Pawn pawn, Map map, IntVec3 click)
        {
            try
            {
                string blocked = FindExitApproach(pawn, map, click, out IntVec3 center, out int rotation);
                if (blocked != null)
                {
                    LandPlotService.Reject(blocked);
                    return;
                }

                // A second click on an already issued exit leaves that order in place.
                if (pawn.CurJob?.def == passageExitJob && pawn.CurJob.targetA.Cell == center
                    && pawn.CurJob.count == rotation) return;
                Job order = JobMaker.MakeJob(passageExitJob, center);
                order.count = rotation;
                if (pawn.jobs.TryTakeOrderedJob(order, JobTag.Misc))
                    FleckMaker.Static(center, map, FleckDefOf.FeedbackGoto);
                else LandPlotService.Reject(ExitNoPath);
            }
            catch (Exception ex)
            {
                Report(ExitHarmonyId + " issuing an order", ex);
                LandPlotService.Reject(ExitUnavailable);
            }
        }

        private string FindExitApproach(Pawn pawn, Map map, IntVec3 click, out IntVec3 center, out int rotation)
        {
            center = IntVec3.Invalid;
            rotation = -1;
            string blocked = VehicleExitBlock(pawn, map, out var parent, out var layout);
            if (blocked != null) return blocked;
            if (!LandPlotExitOrders.IsExitCell(map, layout.Passage, click, pawn)) return ExitNoPath;
            blocked = ResolveGroundTile(new List<Pawn> { pawn }, parent.departureTile, false, out _);
            if (blocked != null) return blocked;

            bool Reservable(IntVec3 cell) => map.pawnDestinationReservationManager.CanReserve(cell, pawn) && pawn.CanReserve(cell);
            if (Reservable(pawn.Position) && ClearExitFootprint(pawn, layout, pawn.Position, fullRotation.GetValue(pawn)))
            {
                center = pawn.Position;
                return null;
            }

            CellRect passage = layout.Passage;
            // The passage runs north. Search along its axis first, then try crosswise fits.
            var candidates = ExitRotations
                .Where(rot => rot == Rot4.North || (pawn.def.rotatable && pawn.def.graphicData?.drawRotated != false))
                .SelectMany(rot =>
                {
                    object facing = cardinalRotation.Invoke(new object[] { rot });
                    IntVec3[] offsets = ExitFootprint(pawn, IntVec3.Zero, facing).ToArray();
                    var centers = CellRect.FromLimits(
                        passage.minX - offsets.Max(cell => cell.x), passage.minZ - offsets.Max(cell => cell.z),
                        passage.maxX - offsets.Min(cell => cell.x), passage.maxZ - offsets.Min(cell => cell.z));
                    return centers.ClipInsideRect(layout.Ground).Cells.Select(cell => (Cell: cell, Rotation: rot, Facing: facing));
                })
                .OrderBy(candidate => candidate.Rotation.IsHorizontal)
                .ThenBy(candidate => candidate.Cell.DistanceToSquared(click));

            foreach (var candidate in candidates)
            {
                if (candidate.Cell == pawn.Position || !Reservable(candidate.Cell)
                    || !ClearExitFootprint(pawn, layout, candidate.Cell, candidate.Facing)
                    || !CanReachExit(pawn, candidate.Cell)) continue;
                center = candidate.Cell;
                rotation = candidate.Rotation.AsInt;
                return null;
            }
            return ExitNoPath;
        }

        private string VehicleExitBlock(Pawn pawn, Map map, out SettlementLandMapParent parent, out LandPlotLayout layout)
        {
            layout = default;
            parent = SettlementLandMapParent.For(map);
            if (!exitOrderReady || !LandPlotExitOrders.Ready) return ExitUnavailable;
            if (parent is not { Destroyed: false } || map.Disposed || parent.Map != map
                || !Find.World.pocketMaps.Contains(parent) || !parent.TryGetArrivalLayout(map, out layout) || !layout.HasPassage)
                return ExitNoPath;
            if (parent.transfers != 0 || LandPlotPatches.IsPacking(map)) return Key + "TransferBusy";
            if (!IsVehicle(pawn) || !ValidMember(pawn) || !pawn.Spawned || pawn.Map != map
                || pawn.holdingOwner != map.spawnedThings || pawn.Faction != Faction.OfPlayer || !IsGroundVehicle(pawn)
                || !(bool)drafted.GetValue(ignition.GetValue(pawn)) || !(bool)canMoveFinal.GetValue(pawn)
                || !CaravanOwnershipRules.HasCapableOwner((IEnumerable<Pawn>)allPawnsAboard.GetValue(pawn), Faction.OfPlayer))
                return ExitIneligible;
            return null;
        }

        private IEnumerable<IntVec3> ExitFootprint(Pawn pawn, IntVec3 center, object rotation) =>
            (IEnumerable<IntVec3>)projectedCells.Invoke(pawn, new[] { (object)center, rotation, 0 });

        private bool ClearExitFootprint(Pawn pawn, LandPlotLayout layout, IntVec3 center, object rotation)
        {
            Map map = pawn.Map;
            if (!layout.Ground.Contains(center) || !(bool)rotationValid.GetValue(rotation)) return false;
            CellRect passage = layout.Passage;
            CellRect purchased = layout.Purchased;
            bool overlapsPassage = false;
            foreach (IntVec3 cell in ExitFootprint(pawn, center, rotation))
            {
                if (!cell.InBounds(map) || (!purchased.Contains(cell) && !passage.Contains(cell)) || cell.Fogged(map)
                    || !(bool)drivable.Invoke(null, new object[] { pawn, cell })
                    || !(bool)vehicleStandable.Invoke(null, new object[] { cell, pawn, map })
                    || cell.GetThingList(map).Any(thing => thing != pawn && thing is Pawn or Fire))
                    return false;
                overlapsPassage |= LandPlotExitOrders.IsExitCell(map, passage, cell, pawn);
            }
            return overlapsPassage;
        }

        private bool CanReachExit(Pawn pawn, IntVec3 center) =>
            (bool)vehicleCanReach.Invoke(null, new object[] { pawn, new LocalTargetInfo(center), PathEndMode.OnCell,
                Danger.Deadly, TraverseMode.ByPawn });

        public string PrepareVehicleExit(Pawn pawn, Job job)
        {
            Map map = pawn.Map;
            string blocked = VehicleExitBlock(pawn, map, out var parent, out var layout);
            if (blocked != null) return blocked;
            IntVec3 center = job.targetA.Cell;
            if (!map.pawnDestinationReservationManager.CanReserve(center, pawn)) return ExitNoPath;
            blocked = ResolveGroundTile(new List<Pawn> { pawn }, parent.departureTile, false, out _);
            if (blocked != null) return blocked;

            object follower = vehiclePather.GetValue(pawn);
            if (pawn.Position == center)
            {
                if (!ClearExitFootprint(pawn, layout, center, fullRotation.GetValue(pawn))) return ExitNoPath;
                StopExitFollower(follower);
                return null;
            }
            if (!TryGetPlannedRotation(job, out object facing) || !ClearExitFootprint(pawn, layout, center, facing)
                || !CanReachExit(pawn, center)) return ExitNoPath;

            StopExitFollower(follower);
            setEndRotation.Invoke(follower, new[] { facing });
            return null;
        }

        public string CheckVehicleExitPath(Pawn pawn, Job job, bool restoreRotation, out bool arrived)
        {
            arrived = false;
            string blocked = VehicleExitBlock(pawn, pawn.Map, out _, out var layout);
            if (blocked != null) return blocked;
            IntVec3 center = job.targetA.Cell;
            object follower = vehiclePather.GetValue(pawn);
            if (!(bool)vehicleMoving.GetValue(follower))
            {
                arrived = pawn.Position == center && ClearExitFootprint(pawn, layout, center, fullRotation.GetValue(pawn));
                return arrived ? null : ExitNoPath;
            }
            if (((LocalTargetInfo)vehicleDestination.GetValue(follower)).Cell != center
                || !TryGetPlannedRotation(job, out object facing) || !ClearExitFootprint(pawn, layout, center, facing))
                return ExitNoPath;
            if (restoreRotation) setEndRotation.Invoke(follower, new[] { facing });
            return null;
        }

        private bool TryGetPlannedRotation(Job job, out object facing)
        {
            facing = job.count is >= 0 and <= 3 ? cardinalRotation.Invoke(new object[] { new Rot4(job.count) }) : null;
            return facing != null;
        }

        public void StopVehicleExit(Pawn pawn, Job job)
        {
            Map map = pawn.Map;
            if (map == null || !IsVehicle(pawn)) return;
            var reservations = map.pawnDestinationReservationManager;
            // Vanilla keeps the latest destination after releasing the job's reservation.
            if (reservations.MostRecentReservationFor(pawn) is { } claim && claim.target == job.targetA.Cell
                && (claim.job == null || claim.job == job))
                reservations.ObsoleteAllClaimedBy(pawn);
            if (stopVehiclePath != null && vehiclePather?.GetValue(pawn) is { } follower
                && (bool?)vehicleMoving?.GetValue(follower) == true)
                StopExitFollower(follower);
        }

        private void StopExitFollower(object follower)
        {
            try { stopVehiclePath.Invoke(follower, null); }
            catch (TargetInvocationException ex) when (ex.InnerException is NullReferenceException
                { TargetSite.DeclaringType.FullName: "CoreLib.Collections.NativeMinHeap" })
            {
                // Framework 1.7.2537 marks the path receipt disposed before clearing an
                // uninitialized heap. A second stop finishes resetting the follower.
                stopVehiclePath.Invoke(follower, null);
            }
        }
    }
}
