using System;
using System.Linq;
using System.Reflection;
using RimWorld.Planet;
using Settlement_Services.Services.Land;
using Verse;

namespace Settlement_Services.Framework.Compat.IsoRimProjectZ
{
    internal static class ProjectZAdapter
    {
        internal const string PackageId = "Peren.IsoRimProjectZ";
        private const int WorkshopApiVersion = 12;
        private const int PocketApiVersion = 13;
        private static Geometry geometry;
        private static Func<int> worldFloors;
        private static Delegate registeredPlanner;
        private static Func<BuildableDef, IntVec3, Rot4, Map, Predicate<IntVec3>, Thing, bool> verticalPlacementFits;
        private static TerrainDef openAir;

        internal static bool Active { get; private set; }
        internal static bool GenerationReady => registeredPlanner != null;
        internal static bool GeometryReady => geometry != null;
        internal static int MaxFloors => geometry?.MaxFloors ?? int.MaxValue;
        internal static int ViewedFloor => geometry?.ViewedFloor() ?? 0;
        internal static TerrainDef OpenAir => openAir;

        internal static bool Initialize()
        {
            Active = ModsConfig.IsActive(PackageId);
            if (!Active) return false;

            try
            {
                var assembly = LoadedModManager.RunningModsListForReading
                    .FirstOrDefault(mod => string.Equals(mod.PackageIdPlayerFacing, PackageId, StringComparison.OrdinalIgnoreCase))
                    ?.assemblies.loadedAssemblies.FirstOrDefault(candidate => candidate.GetName().Name == "IsoRimProjectZ")
                    ?? throw new InvalidOperationException("The active Project Z mod has no IsoRimProjectZ assembly.");
                Type api = assembly.GetType("ProjectZ.Api", throwOnError: true);
                int version = Getter<int>(api, "Version")();
                if (version >= 2)
                {
                    geometry = new Geometry(
                        Method<Func<Map, int>>(api, "FloorCount", typeof(Map)),
                        Method<Func<Map, CellRect>>(api, "GroundRect", typeof(Map)),
                        Method<Func<IntVec3, Map, int>>(api, "FloorOf", typeof(IntVec3), typeof(Map)),
                        Method<Func<IntVec3, Map, IntVec3>>(api, "GroundCellOf", typeof(IntVec3), typeof(Map)),
                        Method<Func<IntVec3, int, Map, IntVec3>>(api, "CellOnFloor", typeof(IntVec3), typeof(int), typeof(Map)),
                        Getter<int>(api, "ViewedFloor"),
                        version >= 10 ? Method<Func<Map, int>>(api, "FloorStride", typeof(Map)) : null,
                        version >= 11 ? Getter<int>(api, "MaxFloors")() : int.MaxValue);
                }
                if (version < WorkshopApiVersion || geometry == null) return geometry != null;

                worldFloors = version >= PocketApiVersion
                    ? Getter<int>(api, "WorldFloorCount")
                    : Getter<int>(assembly.GetType("ProjectZ.WorldFloors", throwOnError: true), "ForThisGame");
                openAir = Getter<TerrainDef>(api, "OpenAirTerrain")()
                    ?? throw new InvalidOperationException("Project Z's open air terrain is missing.");
                verticalPlacementFits = version >= PocketApiVersion
                    ? Method<Func<BuildableDef, IntVec3, Rot4, Map, Predicate<IntVec3>, Thing, bool>>(
                        api, "VerticalPlacementFits", typeof(BuildableDef), typeof(IntVec3), typeof(Rot4), typeof(Map),
                        typeof(Predicate<IntVec3>), typeof(Thing))
                    : new ProjectZVerticalPlacement(assembly, api).Fits;

                Type plan = assembly.GetType("ProjectZ.MapFloorPlan", throwOnError: true);
                if (!plan.IsValueType || plan.IsEnum) throw new TypeLoadException(plan.FullName);
                var bind = typeof(ProjectZAdapter).GetMethod(nameof(RegisterPlanner), BindingFlags.Static | BindingFlags.NonPublic);
                registeredPlanner = (Delegate)bind.MakeGenericMethod(plan).Invoke(null, new object[] { api, version });
            }
            catch (Exception ex)
            {
                SupportLog.Warning($"Project Z integration could not enable multilevel plot generation: {ex}");
            }
            return geometry != null;
        }

        private static Delegate RegisterPlanner<TPlan>(Type api, int version) where TPlan : struct
        {
            Type type = typeof(TPlan);
            FieldInfo size = PlanField(type, "groundSize", typeof(IntVec3));
            FieldInfo floors = PlanField(type, "floors", typeof(int));
            FieldInfo keepUpper = PlanField(type, "keepUpperContent", typeof(bool));
            TPlan? Plan(MapParent parent)
            {
                if (!TryGetPlan(parent, (parent as SettlementLandMapParent)?.mapGenerator, out var request)) return null;
                object boxed = default(TPlan);
                size.SetValue(boxed, request.GroundSize);
                floors.SetValue(boxed, request.FloorCount);
                keepUpper.SetValue(boxed, false);
                return (TPlan)boxed;
            }

            Func<MapParent, TPlan?> planner = Plan;
            if (version == WorkshopApiVersion)
            {
                ProjectZWorkshopPatch.Install(api.Assembly, planner);
                return planner;
            }

            Type signature = typeof(Func<MapParent, TPlan?>);
            var register = Method<Action<Func<MapParent, TPlan?>>>(api, "RegisterPocketMapFloorPlanner", signature);
            var unregister = Method<Action<Func<MapParent, TPlan?>>>(api, "UnregisterPocketMapFloorPlanner", signature);
            try { register(planner); }
            catch
            {
                unregister(planner);
                throw;
            }
            return planner;
        }

        internal static bool TryGetPlan(MapParent parent, MapGeneratorDef generator, out FloorPlan request)
        {
            request = default;
            if (parent is not SettlementLandMapParent plot || plot.PendingFloorPlan is not { } pending
                || generator == null || plot.mapGenerator != generator || pending.Generator != generator
                || !SettlementLandMapParent.IsPlotGenerator(generator)
                || pending.FloorCount < 2 || pending.FloorCount > MaxFloors) return false;
            request = pending;
            return true;
        }

        private static FieldInfo PlanField(Type type, string name, Type fieldType)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            return field?.FieldType == fieldType && !field.IsInitOnly ? field : throw new MissingFieldException(type.FullName, name);
        }

        private static Func<T> Getter<T>(Type type, string name) =>
            (type.GetProperty(name, BindingFlags.Public | BindingFlags.Static)?.GetMethod
                ?? throw new MissingMemberException(type.FullName, name)).CreateDelegate<Func<T>>();

        internal static T Method<T>(Type type, string name, params Type[] parameters) where T : Delegate =>
            (type.GetMethod(name, BindingFlags.Public | BindingFlags.Static, parameters)
                ?? throw new MissingMethodException(type.FullName, name)).CreateDelegate<T>();

        internal static int DefaultFloorCount()
        {
            if (!GenerationReady) return 1;
            int count = worldFloors();
            return count >= 1 && count <= MaxFloors ? count : 1;
        }

        internal static bool ValidFloorChoice(int count) =>
            count == 1 || (GenerationReady && count > 1 && count <= MaxFloors);

        internal static int FloorCount(Map map) => geometry?.FloorCount(map) ?? 1;

        internal static int FloorOf(IntVec3 cell, Map map) =>
            cell.IsValid && cell.InBounds(map) ? geometry?.FloorOf(cell, map) ?? 0 : -1;

        internal static IntVec3 GroundCellOf(IntVec3 cell, Map map) => geometry?.GroundCellOf(cell, map) ?? cell;

        internal static IntVec3 CellOnFloor(IntVec3 ground, int floor, Map map) => geometry.CellOnFloor(ground, floor, map);

        internal static bool TryGetGround(Map map, out CellRect ground)
        {
            ground = geometry?.GroundRect(map) ?? CellRect.WholeMap(map);
            return ground.minX == 0 && ground.minZ == 0 && ground.Width == map.Size.x
                && ground.Height > 0 && ground.Height <= map.Size.z;
        }

        internal static bool MatchesFinalBounds(Map map, CellRect ground, int floors)
        {
            if (FloorCount(map) != floors) return false;
            if (floors == 1) return ground.Height == map.Size.z;
            if (geometry == null || floors < 2 || floors > MaxFloors) return false;
            int stride = geometry.FloorStride?.Invoke(map) ?? geometry.CellOnFloor(IntVec3.Zero, 1, map).z;
            if (stride < ground.Height || (long)floors * stride != map.Size.z) return false;
            var corner = new IntVec3(ground.maxX, 0, ground.maxZ);
            for (int floor = 0; floor < floors; floor++)
            {
                int row = floor * stride;
                var first = new IntVec3(0, 0, row);
                var last = corner + first;
                if (geometry.CellOnFloor(IntVec3.Zero, floor, map) != first || geometry.CellOnFloor(corner, floor, map) != last
                    || FloorOf(first, map) != floor || FloorOf(last, map) != floor
                    || GroundCellOf(first, map) != IntVec3.Zero || GroundCellOf(last, map) != corner
                    || (stride > ground.Height && FloorOf(last + IntVec3.North, map) != -1)) return false;
            }
            return true;
        }

        internal static bool VerticalPlacementFits(BuildableDef def, IntVec3 center, Rot4 rot, Map map,
            Predicate<IntVec3> allowsCell, Thing ignore) =>
            verticalPlacementFits?.Invoke(def, center, rot, map, allowsCell, ignore) ?? true;

        internal readonly record struct FloorPlan(MapGeneratorDef Generator, IntVec3 GroundSize, int FloorCount);

        private sealed record Geometry(Func<Map, int> FloorCount, Func<Map, CellRect> GroundRect,
            Func<IntVec3, Map, int> FloorOf, Func<IntVec3, Map, IntVec3> GroundCellOf,
            Func<IntVec3, int, Map, IntVec3> CellOnFloor, Func<int> ViewedFloor, Func<Map, int> FloorStride, int MaxFloors);
    }
}
