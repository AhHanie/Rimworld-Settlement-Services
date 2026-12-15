using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace Settlement_Services.Framework.Compat.VehicleFramework
{
    internal static class VehicleFrameworkTransport
    {
        private static readonly Type VehicleType = AccessTools.TypeByName("Vehicles.VehiclePawn");
        private static readonly Type RoleType = AccessTools.TypeByName("Vehicles.VehicleRoleHandler");
        private static readonly Type CaravanType = AccessTools.TypeByName("Vehicles.World.VehicleCaravan");
        private static readonly Type TurretType = AccessTools.TypeByName("Vehicles.CompVehicleTurrets");

        private static readonly PropertyInfo Handlers = VehicleType?.GetProperty("Handlers");
        private static readonly MethodInfo RemoveFromSeat = RoleType == null ? null
            : VehicleType?.GetMethod("TryRemovePawn", new[] { typeof(Pawn), RoleType });
        private static readonly MethodInfo RecachePawnCount = VehicleType?.GetMethod("RecachePawnCount", Type.EmptyTypes);
        private static readonly MethodInfo RecacheMovement = VehicleType == null ? null
            : AccessTools.Method(VehicleType, "RecacheMovementPermissions", Type.EmptyTypes);
        private static readonly MethodInfo RecacheInventoryPawns = VehicleType == null ? null
            : AccessTools.Method(VehicleType, "RecacheInventoryPawns", Type.EmptyTypes);
        private static readonly MethodInfo RecacheTurrets = TurretType?.GetMethod("RecacheTurretPermissions", Type.EmptyTypes);
        private static readonly MethodInfo RecacheVehicles = CaravanType?.GetMethod("RecacheVehicles", Type.EmptyTypes);

        private static readonly FieldInfo StatHandler = VehicleType?.GetField("statHandler");
        private static readonly MethodInfo MarkStatsDirty = StatHandler?.FieldType.GetMethod("MarkAllDirty", Type.EmptyTypes);

        internal static bool TryGetSeatHolders(Pawn vehicle, List<ThingOwner> seats)
        {
            try
            {
                if (RoleType == null || Handlers?.GetValue(vehicle) is not IEnumerable handlers) return false;
                foreach (object entry in handlers)
                {
                    if (!RoleType.IsInstanceOfType(entry) || entry is not IThingHolder role || role.ParentHolder != vehicle
                        || role.GetDirectlyHeldThings() is not ThingOwner seat || seat.Owner != role)
                        return false;
                    seats.Add(seat);
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.ErrorOnce($"[Settlement Services] Could not read Vehicle Framework transport seats: {ex}", 0x48189D2);
                return false;
            }
        }

        internal static bool CanTransferSeatPassenger(Pawn vehicle) => RemoveFromSeat?.ReturnType == typeof(bool)
            && RecachePawnCount != null && RecacheMovement != null && RecacheVehicles != null
            && (GetTurretComp(vehicle) == null || RecacheTurrets != null);

        internal static bool CanTransferCargoPassenger => RecacheInventoryPawns != null && RecacheVehicles != null;

        internal static bool CanTransferHold(Pawn vehicle) => MarkStatsDirty != null && StatHandler.GetValue(vehicle) != null;

        internal static bool DetachSeatPassenger(Pawn pawn, Pawn vehicle, IThingHolder role) =>
            RemoveFromSeat.Invoke(vehicle, new object[] { pawn, role }) is true;

        internal static void RefreshCrew(Pawn vehicle)
        {
            RecachePawnCount.Invoke(vehicle, null);
            RecacheMovement.Invoke(vehicle, null);
            if (GetTurretComp(vehicle) is ThingComp turrets) RecacheTurrets.Invoke(turrets, null);
        }

        internal static void RefreshCargoPassengers(Pawn vehicle) => RecacheInventoryPawns.Invoke(vehicle, null);

        internal static void RefreshHold(Pawn vehicle) => MarkStatsDirty.Invoke(StatHandler.GetValue(vehicle), null);

        internal static void RefreshCaravan(Caravan caravan)
        {
            if (CaravanType?.IsInstanceOfType(caravan) == true) RecacheVehicles?.Invoke(caravan, null);
        }

        private static ThingComp GetTurretComp(Pawn vehicle)
        {
            if (TurretType == null) return null;
            foreach (ThingComp comp in vehicle.AllComps)
                if (TurretType.IsInstanceOfType(comp)) return comp;
            return null;
        }
    }
}
