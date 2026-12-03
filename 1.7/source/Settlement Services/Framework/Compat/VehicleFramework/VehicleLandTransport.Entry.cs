using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Services.Land;
using Verse;

namespace Settlement_Services.Framework.Compat.VehicleFramework
{
    internal sealed partial class VehicleLandTransport
    {
        private static readonly Rot4[] ArrivalRotations = { Rot4.North, Rot4.East, Rot4.South, Rot4.West };
        private ConstructorInfo pauseRecache;
        private MethodInfo recacheVehicles;
        private MethodInfo recacheStats;
        private MethodInfo initializeVehicleMap;
        private MethodInfo vehicleRect;
        private MethodInfo standable;
        private PropertyInfo angle;
        private FieldInfo ignition;
        private PropertyInfo drafted;
        private bool custodyBound;
        private bool entryBound;

        private void BindCustody()
        {
            pauseRecache = caravanType.GetNestedType("RecacheDisabler")?.GetConstructor(new[] { caravanType })
                ?? throw new MissingMethodException(caravanType.FullName, "RecacheDisabler");
            recacheVehicles = Method(caravanType, "RecacheVehicles");
            recacheStats = Method(caravanType, "RecacheStatAverages");
            angle = Property(vehicleType, "Angle");
            ignition = Field(vehicleType, "ignition");
            drafted = Property(ignition.FieldType, "Drafted");
            custodyBound = true;
        }

        private void BindEntry()
        {
            Type def = TypeNamed("Vehicles.VehicleDef");
            initializeVehicleMap = Method(TypeNamed("Vehicles.World.Ext_Caravan"), "EnsureMapInitialized", def, typeof(Map));
            vehicleRect = Method(TypeNamed("Vehicles.Ext_Vehicles"), "VehicleRect",
                def, typeof(IntVec3), typeof(Rot4), typeof(bool));
            standable = Method(TypeNamed("Vehicles.GenGridVehicles"), "Standable", typeof(IntVec3), def, typeof(Map));
            if (claimed == null) throw new MissingMemberException("VehiclePositionManager.PositionClaimed");
            entryBound = true;
        }

        public string Enter(SettlementLandMapParent parent, Caravan caravan)
        {
            if (!entryBound || !custodyBound || !safetyPatches) return Key + "VehicleArrivalUnavailable";
            Map map = parent.Map;
            if (!parent.TryGetArrivalLayout(map, out var layout)) return Key + "RecordError";
            CellRect purchased = layout.Purchased;
            Pawn[] direct = caravan.pawns.InnerListForReading.ToArray();
            HeldState[] custody = SnapshotHeld(direct);
            var initial = direct.Select(pawn => new PawnState(this, pawn)).ToArray();
            List<Arrival> arrival = null;
            bool committed = false;
            parent.transfers++;
            try
            {
                foreach (ThingDef def in direct.Where(IsVehicle).Select(pawn => pawn.def).Distinct())
                    initializeVehicleMap.Invoke(null, new object[] { def, map });
                object claims = positionManager.Invoke(null, new object[] { map });
                if (claims == null) return Key + "VehicleArrivalUnavailable";
                arrival = PlanArrival(direct, map, claims, purchased);
                if (arrival == null) return Key + "VehicleFootprintBlocked";
                if (!caravan.pawns.InnerListForReading.SequenceEqual(direct) || !custody.All(item => item.Preserved)) return Key + "Changed";

                using (PauseRecache(caravan))
                {
                    try
                    {
                        foreach (Arrival position in arrival)
                        {
                            if (!ClearArrival(position, map, claims, purchased) || position.Pawn.holdingOwner != caravan.pawns)
                                throw new InvalidOperationException($"Arrival changed for {position.Pawn.ThingID}.");
                            Pawn pawn = position.Pawn;
                            // Clear the rendering angle before Vehicle Framework claims its occupied cells.
                            if (IsVehicle(pawn)) angle.SetValue(pawn, 0f);
                            GenSpawn.Spawn(pawn, position.Cell, map, position.Rotation);
                            if (pawn.Map != map || pawn.Position != position.Cell || pawn.Rotation != position.Rotation)
                                throw new InvalidOperationException($"Could not place {pawn.ThingID} at {position.Cell}.");
                            SetDraft(pawn, false);
                        }
                        if (caravan.pawns.Count != 0 || direct.Any(pawn => pawn.Map != map)
                            || !custody.All(item => item.Preserved))
                            throw new InvalidOperationException("Arrival changed caravan custody.");
                        committed = true;
                    }
                    finally
                    {
                        if (!committed)
                            foreach (PawnState state in initial)
                                RestoreCaravanMember(state, caravan, map, arrival);
                    }
                }

                // Destroy refreshes the Framework vehicle list and is only safe with an empty direct holder.
                if (caravan.pawns.Count == 0) caravan.Destroy();
                return null;
            }
            catch (Exception ex)
            {
                Report($"plot {parent.plotId} arrival", ex);
                return committed ? null : Key + "VehicleEntryFailed";
            }
            finally
            {
                parent.transfers--;
                parent.InvalidateOccupancy();
                if (!committed)
                {
                    if (!caravan.Destroyed) TryRecache(caravan);
                    foreach (HeldState held in custody.Where(item => !item.Preserved))
                        SupportLog.Error($"Plot {parent.plotId} arrival changed holder or count for {held.Thing.ThingID}.");
                }
            }
        }

        private void RestoreCaravanMember(PawnState state, Caravan caravan, Map map, List<Arrival> arrival)
        {
            Pawn pawn = state.Pawn;
            try
            {
                if (caravan.Destroyed) throw new InvalidOperationException("Original vehicle caravan was destroyed.");
                if (pawn.holdingOwner != caravan.pawns)
                {
                    pawn.DeSpawnOrDeselect();
                    if (!caravan.pawns.TryAddOrTransfer(pawn, canMergeWithExistingStacks: false))
                        throw new InvalidOperationException("Caravan holder rejected the original member.");
                }
                if (pawn.holdingOwner != caravan.pawns || !caravan.pawns.Contains(pawn))
                    throw new InvalidOperationException("Caravan custody could not be verified.");
                if (!Find.WorldPawns.Contains(pawn)) Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
                state.RestoreAppearance(this);
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Vehicle caravan {caravan.ID} arrival rollback for {pawn.ThingID}, holder {pawn.holdingOwner?.Owner}, map {pawn.MapHeld?.uniqueID}: {ex}");
                if (!pawn.Destroyed && !pawn.Spawned && pawn.holdingOwner == null)
                {
                    try
                    {
                        Arrival position = arrival.First(entry => entry.Pawn == pawn);
                        GenSpawn.Spawn(pawn, position.Cell, map, position.Rotation);
                    }
                    catch (Exception restore)
                    {
                        SupportLog.Error($"Could not recover {pawn.ThingID} on plot {map.uniqueID}: {restore}");
                    }
                }
            }
        }

        private IDisposable PauseRecache(Caravan caravan) =>
            (IDisposable)pauseRecache.Invoke(new object[] { caravan });

        private void TryRecache(Caravan caravan)
        {
            try { Recache(caravan); }
            catch (Exception ex) { Report($"refreshing caravan {caravan.ID}", ex); }
        }

        private void SetDraft(Pawn pawn, bool value)
        {
            if (IsVehicle(pawn)) drafted.SetValue(ignition.GetValue(pawn), value);
            else if (pawn.drafter != null && !pawn.InMentalState) pawn.drafter.Drafted = value;
        }

        private List<Arrival> PlanArrival(Pawn[] party, Map map, object claims, CellRect purchased)
        {
            IntVec3[] cells = purchased.Cells.OrderBy(cell => cell.DistanceToSquared(purchased.CenterCell)).ToArray();
            Pawn[] vehicles = party.Where(IsVehicle).OrderByDescending(pawn => pawn.def.Size.Area).ToArray();
            Pawn[] walkers = party.Where(pawn => !IsVehicle(pawn)).ToArray();
            foreach (Arrival first in Candidates(vehicles[0]).Take(32))
            {
                var plans = new List<Arrival> { first };
                var used = new HashSet<IntVec3>(first.Footprint);
                foreach (Pawn pawn in vehicles.Skip(1).Concat(walkers))
                {
                    Arrival next = Candidates(pawn).FirstOrDefault(candidate => !candidate.Footprint.Any(used.Contains));
                    if (next == null) break;
                    used.UnionWith(next.Footprint);
                    plans.Add(next);
                }
                if (plans.Count == party.Length) return plans;
            }
            return null;

            IEnumerable<Arrival> Candidates(Pawn pawn)
            {
                bool vehicle = IsVehicle(pawn);
                Rot4[] rotations = vehicle && pawn.def.rotatable && pawn.def.graphicData?.drawRotated != false
                    ? ArrivalRotations : new[] { Rot4.North };
                foreach (IntVec3 cell in cells)
                    foreach (Rot4 rotation in rotations)
                    {
                        var footprint = GenAdj.OccupiedRect(cell, rotation, pawn.def.Size).Cells;
                        if (vehicle)
                        {
                            var rect = (CellRect)vehicleRect.Invoke(null, new object[] { pawn.def, cell, rotation, false });
                            footprint = footprint.Union(rect.Cells);
                        }
                        var candidate = new Arrival(pawn, cell, rotation, footprint.ToArray(), vehicle);
                        if (ClearArrival(candidate, map, claims, purchased)) yield return candidate;
                    }
            }
        }

        private bool ClearArrival(Arrival arrival, Map map, object claims, CellRect purchased)
        {
            foreach (IntVec3 cell in arrival.Footprint)
            {
                if (!purchased.Contains(cell) || cell.Fogged(map) || (bool)claimed.Invoke(claims, new object[] { cell })
                    || cell.GetThingList(map).Any(thing => thing is Pawn or Fire || GenSpawn.SpawningWipes(arrival.Pawn.def, thing.def)))
                    return false;
                if (arrival.Vehicle)
                {
                    if (!(bool)standable.Invoke(null, new object[] { cell, arrival.Pawn.def, map })) return false;
                }
                else if (!cell.Standable(map) || !cell.WalkableBy(map, arrival.Pawn)) return false;
            }
            return true;
        }

        private static HeldState[] SnapshotHeld(IEnumerable<Pawn> party) => party.SelectMany(HeldThings).Distinct()
            .Select(thing => new HeldState(thing, thing.holdingOwner, thing.stackCount)).ToArray();

        private sealed record Arrival(Pawn Pawn, IntVec3 Cell, Rot4 Rotation, IntVec3[] Footprint, bool Vehicle);

        private sealed record HeldState(Thing Thing, ThingOwner Owner, int Count)
        {
            internal bool Preserved => !Thing.Destroyed && Thing.holdingOwner == Owner && Thing.stackCount == Count
                && (Owner == null || Owner.Contains(Thing));
        }

        private sealed class PawnState
        {
            internal PawnState(VehicleLandTransport transport, Pawn pawn)
            {
                Pawn = pawn;
                Holder = pawn.holdingOwner;
                Cell = pawn.PositionHeld;
                Rotation = pawn.Rotation;
                Spawned = pawn.Spawned;
                if (transport.IsVehicle(pawn))
                {
                    Angle = (float)transport.angle.GetValue(pawn);
                    Drafted = (bool)transport.drafted.GetValue(transport.ignition.GetValue(pawn));
                }
                else Drafted = pawn.drafter?.Drafted == true;
            }

            internal Pawn Pawn { get; }
            internal ThingOwner Holder { get; }
            internal IntVec3 Cell { get; }
            internal Rot4 Rotation { get; }
            internal bool Spawned { get; }
            private float Angle { get; }
            private bool Drafted { get; }

            internal void RestoreAppearance(VehicleLandTransport transport)
            {
                if (transport.IsVehicle(Pawn)) transport.angle.SetValue(Pawn, Angle);
                transport.SetDraft(Pawn, Drafted);
            }
        }
    }
}
