using RimWorld.Planet;
using Verse;

namespace Settlement_Services.Services.Land
{
    internal static class LandPlotClimate
    {
        internal static bool TryGetClimateTile(Map map, out PlanetTile tile)
        {
            tile = SettlementLandMapParent.For(map)?.departureTile ?? PlanetTile.Invalid;
            return LandPlotTravel.TileExists(tile);
        }
    }
}
