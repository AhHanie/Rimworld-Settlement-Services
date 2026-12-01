using System;
using System.Collections.Generic;
using RimWorld;
using Verse;

namespace Settlement_Services.Services.Land
{
    public sealed class GenStep_SettlementLandBunker : GenStep
    {
        public override int SeedPart => 194036739;

        public override void Generate(Map map, GenStepParams parms)
        {
            var parent = SettlementLandMapParent.For(map);
            if (!parent.TryGetLayout(map, out LandPlotLayout layout))
                throw new InvalidOperationException("Invalid bunker plot layout.");
            CellRect arrival = SettlementLandMapParent.ArrivalArea(map);
            TerrainDef stone = ThingDefOf.Granite.building.leaveTerrain;
            CellRect interior = layout.Purchased.ContractedBy(1);
            foreach (IntVec3 cell in layout.Purchased)
            {
                map.terrainGrid.SetTerrain(cell, stone);
                if (interior.Contains(cell))
                    map.terrainGrid.SetTerrain(cell, arrival.Contains(cell) ? TerrainDefOf.PavedTile : TerrainDefOf.Concrete);
            }

            foreach (IntVec3 cell in layout.Purchased.EdgeCells)
                if (!layout.HasPassage || !layout.Opening.Contains(cell))
                    SpawnRoofSupport(ThingMaker.MakeThing(ThingDefOf.Granite), cell, map);

            // The rim alone supports square plots up to 14 cells wide. With a nine-cell
            // spacing, the farthest cell between columns is within the 6.9-cell support radius.
            if (layout.Purchased.Width > 14 || layout.Purchased.Height > 14)
            {
                foreach (int x in SupportCoordinates(layout.Center.x, layout.Purchased.Width))
                {
                    foreach (int z in SupportCoordinates(layout.Center.z, layout.Purchased.Height))
                    {
                        Thing column = ThingMaker.MakeThing(ThingDefOf.Column, ThingDefOf.BlocksGranite);
                        column.SetFaction(Faction.OfPlayer);
                        SpawnRoofSupport(column, new IntVec3(x, 0, z), map);
                    }
                }
            }

            if (layout.HasPassage) LandPlotPassageGeneration.Generate(map, layout, bunker: true);
            else map.fogGrid.ClearAllFog();
            MapGenerator.PlayerStartSpot = layout.Center;
            foreach (IntVec3 cell in arrival)
            {
                if (!cell.Standable(map) || !cell.Roofed(map) || cell.GetTerrain(map) != TerrainDefOf.PavedTile)
                    throw new InvalidOperationException($"Bunker arrival cell {cell} is incomplete.");
            }
            parent.terrainGenerated = true;
        }

        private static IEnumerable<int> SupportCoordinates(int center, int size)
        {
            for (int offset = 4; center - offset >= 3 || center + offset <= size - 4; offset += 9)
            {
                if (center - offset >= 3) yield return center - offset;
                if (center + offset <= size - 4) yield return center + offset;
            }
        }

        private static void SpawnRoofSupport(Thing support, IntVec3 cell, Map map)
        {
            GenSpawn.Spawn(support, cell, map);
            if (cell.GetEdifice(map) != support || !support.def.holdsRoof)
                throw new InvalidOperationException($"Bunker roof support at {cell} did not spawn.");
        }
    }
}
