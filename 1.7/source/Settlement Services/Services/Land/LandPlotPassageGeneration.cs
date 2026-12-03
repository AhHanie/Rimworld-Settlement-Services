using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Settlement_Services.Framework.Compat.IsoRimProjectZ;
using Verse;
using Verse.AI;

namespace Settlement_Services.Services.Land
{
    internal static class LandPlotPassageGeneration
    {
        internal static void Generate(Map map, LandPlotLayout layout, bool bunker)
        {
            foreach (IntVec3 cell in layout.Band)
            {
                bool passage = layout.Passage.Contains(cell);
                PrepareCell(map, cell, passage ? TerrainDefOf.PavedTile : LandPlotExitOrders.FillTerrain, bunker && passage);
            }
            foreach (IntVec3 cell in layout.Opening)
                PrepareCell(map, cell, TerrainDefOf.PavedTile, bunker);

            if (!bunker)
            {
                // Follow the centerline only as far as needed to meet the existing connected area.
                HashSet<IntVec3> connected = ConnectedCells(map, layout);
                if (!connected.Contains(layout.Opening.CenterCell))
                    for (IntVec3 cell = layout.Opening.CenterCell + IntVec3.South;
                        cell.z > layout.Center.z && !connected.Contains(cell); cell.z--)
                        PrepareCell(map, cell, TerrainDefOf.PavedTile, roofed: false);
            }

            map.fogGrid.ClearAllFog();
            Validate(map, layout, bunker, finalized: false);
        }

        private static void PrepareCell(Map map, IntVec3 cell, TerrainDef terrain, bool roofed)
        {
            map.roofGrid.SetRoof(cell, roofed ? RoofDefOf.RoofConstructed : null);
            foreach (Thing thing in cell.GetThingList(map).ToList())
                if (thing is Plant or Mineable || thing.def.IsWithinCategory(ThingCategoryDefOf.Chunks))
                    thing.Destroy(DestroyMode.Vanish);
            if (map.terrainGrid.TempTerrainAt(cell) != null)
                map.terrainGrid.RemoveTempTerrain(cell, preventDestroyEffects: true);
            map.terrainGrid.SetTerrain(cell, terrain);
            map.snowGrid.SetDepth(cell, 0f);
        }

        internal static void Validate(Map map, LandPlotLayout layout, bool bunker, bool finalized)
        {
            if (!ProjectZAdapter.TryGetGround(map, out var ground) || ground != layout.Ground || layout.Passage.maxZ != ground.maxZ)
                throw new InvalidOperationException("The plot exit does not end at the ground's north edge.");
            HashSet<IntVec3> connected = finalized ? null : ConnectedCells(map, layout);
            foreach (IntVec3 cell in layout.Band)
            {
                if (!layout.Passage.Contains(cell))
                {
                    if (cell.GetTerrain(map) != LandPlotExitOrders.FillTerrain
                        || cell.GetTerrain(map).passability != Traversability.Impassable || cell.Roofed(map))
                        throw new InvalidOperationException($"Plot extension fill at {cell} is incomplete.");
                    continue;
                }

                bool connectedToArrival = finalized
                    ? cell.Standable(map) && map.reachability.CanReach(layout.Center, cell, PathEndMode.OnCell,
                        TraverseParms.For(TraverseMode.PassDoors))
                    : connected.Contains(cell) && cell.GetThingList(map).All(t => t.def.passability == Traversability.Standable);
                if (!connectedToArrival || cell.GetTerrain(map) != TerrainDefOf.PavedTile || cell.Fogged(map))
                    throw new InvalidOperationException($"Plot exit cell {cell} is incomplete or unreachable.");
            }

            foreach (IntVec3 cell in layout.Opening)
                if (cell.GetTerrain(map) != TerrainDefOf.PavedTile
                    || cell.GetThingList(map).Any(t => t.def.passability != Traversability.Standable))
                    throw new InvalidOperationException($"Plot exit opening at {cell} is blocked.");

            if (!bunker) return;

            // Only roof cells within support range of the missing rim could lose an original support.
            CellRect affected = layout.Opening.ExpandedBy((int)RoofCollapseUtility.RoofMaxSupportDistance);
            foreach (IntVec3 cell in layout.Passage.Cells.Concat(affected.ClipInsideRect(layout.Purchased).Cells))
                if (map.roofGrid.RoofAt(cell) != RoofDefOf.RoofConstructed
                    || !RoofCollapseUtility.WithinRangeOfRoofHolder(cell, map))
                    throw new InvalidOperationException($"Bunker exit roof at {cell} is incomplete or unsupported.");
        }

        private static HashSet<IntVec3> ConnectedCells(Map map, LandPlotLayout layout)
        {
            var connected = new HashSet<IntVec3>();
            map.floodFiller.FloodFill(layout.Center, IsPassable, cell => { connected.Add(cell); });
            return connected;

            bool IsPassable(IntVec3 cell) => (layout.Purchased.Contains(cell) || layout.Passage.Contains(cell))
                && cell.GetTerrain(map) is { IsWater: false, passability: not Traversability.Impassable }
                && cell.GetThingList(map).All(t => t.def.passability != Traversability.Impassable);
        }
    }
}
