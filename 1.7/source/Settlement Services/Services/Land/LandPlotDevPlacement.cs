using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Settlement_Services.Framework.Compat.IsoRimProjectZ;
using Verse;

namespace Settlement_Services.Services.Land
{
    internal static class LandPlotDevPlacement
    {
        internal static void Install(Harmony harmony)
        {
            Try("dev spawn", () =>
            {
                MethodInfo original = AccessTools.Method(typeof(DebugThingPlaceHelper), nameof(DebugThingPlaceHelper.DebugSpawn))
                    ?? throw new MissingMethodException(typeof(DebugThingPlaceHelper).FullName, nameof(DebugThingPlaceHelper.DebugSpawn));
                harmony.Patch(original, prefix: new HarmonyMethod(typeof(LandPlotDevPlacement), nameof(SpawnOnExit)));
            });
            Try("god mode terrain support", () => InstallInfix(harmony,
                AccessTools.Method(typeof(GenConstruct), nameof(GenConstruct.CanPlaceBlueprintAt_NewTemp)),
                AccessTools.Method(typeof(GenConstruct), nameof(GenConstruct.CanBuildOnTerrain)), nameof(AllowFillSupport)));
        }

        private static void Try(string name, Action install)
        {
            try
            {
                install();
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Settlement land could not enable {name} on the plot exit: {ex}");
            }
        }

        private static void InstallInfix(Harmony harmony, MethodInfo outer, MethodInfo inner, string patch)
        {
            if (outer == null || inner == null) throw new MissingMethodException("The outer or inner method was not found.");
            int calls = PatchProcessor.GetCurrentInstructions(outer).Count(instruction => instruction.Calls(inner));
            if (calls != 1)
                throw new InvalidOperationException($"Expected one call to {inner.Name} in {outer.Name}, found {calls}.");
            var method = new HarmonyMethod(typeof(LandPlotDevPlacement), patch) { innerTarget = new InnerTarget(inner) };
            harmony.CreateProcessor(outer).AddInnerPostfix(method).Patch();
        }

        private static bool OnExitBand(Map map, IntVec3 cell, bool fillOnly)
        {
            if (map == null || !cell.InBounds(map) || SettlementLandMapParent.For(map) is not { } parent
                || !parent.TryGetLayout(map, out LandPlotLayout layout) || !layout.HasPassage
                || !(fillOnly ? layout.Band.Contains(cell) : layout.Reserved(cell))) return false;
            return ProjectZAdapter.FloorOf(cell, map) == 0
                && (!fillOnly || (LandPlotExitOrders.FillTerrain != null && cell.GetTerrain(map) == LandPlotExitOrders.FillTerrain));
        }

        internal static bool IsExitFill(Map map, IntVec3 cell) => OnExitBand(map, cell, fillOnly: true);

        private static void SpawnOnExit(IntVec3 c, ref bool direct)
        {
            if (!direct && Prefs.DevMode && OnExitBand(Find.CurrentMap, c, fillOnly: false)) direct = true;
        }

        private static void AllowFillSupport(ref bool __result, BuildableDef entDef, IntVec3 c, Map map, Rot4 rot,
            Thing thingToIgnore, ThingDef stuffDef, [HarmonyOuter] bool godMode)
        {
            if (__result || !godMode) return;
            CellRect rect = GenAdj.OccupiedRect(c, rot, entDef.Size);
            rect.ClipInsideMap(map);
            if (!rect.Cells.Any(cell => IsExitFill(map, cell))) return;
            __result = SupportedBesidesFill(entDef, c, map, rect, thingToIgnore, stuffDef);
        }

        private static bool SupportedBesidesFill(BuildableDef entDef, IntVec3 c, Map map, CellRect rect,
            Thing thingToIgnore, ThingDef stuffDef)
        {
            if (entDef is TerrainDef && !IsExitFill(map, c) && !c.GetTerrain(map).changeable) return false;
            TerrainAffordanceDef need = entDef.GetTerrainAffordanceNeed(stuffDef);
            if (need == null) return true;
            foreach (IntVec3 cell in rect)
            {
                if (IsExitFill(map, cell)) continue;
                if (!cell.GetAffordances(map).Contains(need)) return false;
                if (entDef is ThingDef { building.crater: true } && map.terrainGrid.TerrainAt(cell).preventCraters) return false;
                List<Thing> things = cell.GetThingList(map);
                for (int i = 0; i < things.Count; i++)
                {
                    if (things[i] != thingToIgnore && things[i].def.entityDefToBuild is TerrainDef under
                        && !under.affordances.Contains(need)) return false;
                }
            }
            return true;
        }
    }
}
