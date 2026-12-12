using System;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Services.Land;
using UnityEngine;
using Verse;

namespace Settlement_Services.Framework.Compat.GeologicalLandforms
{
    internal static class GeologicalLandformsPlantGrowthPatch
    {
        internal const string HarmonyId = "sk.settlementservices.land.geologicallandforms";

        private static AccessTools.FieldRef<MapPlantGrowthRateCalculator, PlanetTile> tileField;
        private static AccessTools.FieldRef<MapPlantGrowthRateCalculator, Vector2> longLatField;
        private static AccessTools.FieldRef<MapPlantGrowthRateCalculator, BiomeDef> biomeField;
        private static Action<MapPlantGrowthRateCalculator> computeIfDirty;

        internal static void Install()
        {
            tileField = AccessTools.FieldRefAccess<MapPlantGrowthRateCalculator, PlanetTile>("tile");
            longLatField = AccessTools.FieldRefAccess<MapPlantGrowthRateCalculator, Vector2>("longLat");
            biomeField = AccessTools.FieldRefAccess<MapPlantGrowthRateCalculator, BiomeDef>("biome");
            computeIfDirty = AccessTools.MethodDelegate<Action<MapPlantGrowthRateCalculator>>(
                AccessTools.Method(typeof(MapPlantGrowthRateCalculator), "ComputeIfDirty")
                ?? throw new MissingMethodException(nameof(MapPlantGrowthRateCalculator), "ComputeIfDirty"));

            var original = AccessTools.Method(typeof(MapPlantGrowthRateCalculator),
                nameof(MapPlantGrowthRateCalculator.BuildFor), new[] { typeof(Map) })
                ?? throw new MissingMethodException(nameof(MapPlantGrowthRateCalculator), "BuildFor");
            var harmony = new Harmony(HarmonyId);
            try
            {
                harmony.Patch(original, prefix: new HarmonyMethod(typeof(GeologicalLandformsPlantGrowthPatch), nameof(BuildFor)));
            }
            catch
            {
                harmony.UnpatchAll(HarmonyId);
                throw;
            }
        }

        private static bool BuildFor(MapPlantGrowthRateCalculator __instance, Map map)
        {
            if (!LandPlotClimate.TryGetClimateTile(map, out PlanetTile tile)) return true;
            tileField(__instance) = tile;
            longLatField(__instance) = Find.WorldGrid.LongLatOf(tile);
            biomeField(__instance) = map.Biome;
            computeIfDirty(__instance);
            return false;
        }
    }
}
