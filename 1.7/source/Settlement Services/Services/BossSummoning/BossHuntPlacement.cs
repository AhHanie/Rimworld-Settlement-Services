using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Settlement_Services.Services.BossSummoning
{
    internal static class BossHuntPlacement
    {
        internal static bool TryFind(Settlement seller, BossHuntSettings settings, out PlanetTile tile)
        {
            tile = PlanetTile.Invalid;
            if (seller == null || seller.Destroyed || !seller.Tile.Valid || seller.Tile.Layer != Find.WorldGrid.Surface)
                return false;

            PlanetTile origin = seller.Tile;
            bool TryRange(int min, int max, out PlanetTile candidate) =>
                TileFinder.TryFindNewSiteTile(out candidate, origin, min, max, selectLandmarkChance: 0f,
                    layer: origin.Layer, validator: t => IsEligible(origin, t)) && IsEligible(origin, candidate);

            return TryRange(settings.minDistance, settings.preferredMaxDistance, out tile)
                || (settings.maxDistance > settings.preferredMaxDistance
                    && TryRange(settings.preferredMaxDistance + 1, settings.maxDistance, out tile));
        }

        internal static bool IsEligible(PlanetTile origin, PlanetTile candidate, BossHuntSite publishedSite = null)
        {
            if (!origin.Valid || !candidate.Valid || candidate.Layer != origin.Layer || candidate.Layer != Find.WorldGrid.Surface)
                return false;
            if (publishedSite == null ? Find.WorldObjects.AnyWorldObjectAt(candidate)
                : Find.WorldObjects.AllWorldObjects.Any(obj => obj != publishedSite && obj.Tile == candidate))
                return false;

            if (Find.World.Impassable(candidate) || !Find.WorldReachability.CanReach(origin, candidate)) return false;

            // The native validator treats an existing site as occupied. The tile passed it before publication.
            return publishedSite == null ? TileFinder.IsValidTileForNewSettlement(candidate)
                : candidate.Tile.PrimaryBiome.canBuildBase && candidate.Tile.PrimaryBiome.implemented
                    && !Find.WorldObjects.AnySettlementBaseAtOrAdjacent(candidate, out _);
        }
    }
}
