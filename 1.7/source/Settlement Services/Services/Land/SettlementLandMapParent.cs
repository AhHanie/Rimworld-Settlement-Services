using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Domain;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework.Compat.IsoRimProjectZ;
using Verse;

namespace Settlement_Services.Services.Land
{
    public sealed class SettlementLandMapParent : PocketMapParent
    {
        internal int plotId;
        internal int hostId = -1;
        internal int transfers;
        internal string lastVehicleRecoveryBlock;
        internal bool terrainGenerated;
        internal LandPlotLayoutVersion layoutVersion;
        internal PlanetTile departureTile = PlanetTile.Invalid;
        internal ProjectZAdapter.FloorPlan? PendingFloorPlan { get; set; }
        private bool occupancyDirty = true;
        private bool occupied;
        private int nextOccupancyCheck;
        private int vacantSince = -1;

        internal LandPlotRecord Contract => SettlementServicesWorldComponent.Current?.LandPlotForParent(this);

        internal static SettlementLandMapParent For(Map map) => map?.Parent as SettlementLandMapParent;
        internal static bool IsPlot(Map map) => For(map) != null;

        internal bool MatchesPlot(LandPlotRecord plot) => plotId == plot.id && (hostId < 0 || hostId == plot.hostId);

        internal bool MatchesPlotMap(LandPlotRecord plot, Map map) => MatchesPlot(plot) && plot.ValidFloorCount
            && TryGetLayout(map, out LandPlotLayout layout)
            && map.generatorDef == LandPlotService.GeneratorFor(plot.bunkerInterior)
            && layout.Purchased.Width == plot.width && layout.Purchased.Height == plot.length
            && ProjectZAdapter.MatchesFinalBounds(map, layout.Ground, plot.floorCount);

        internal bool TryGetLayout(Map map, out LandPlotLayout layout)
        {
            layout = default;
            return map is { Disposed: false, IsPocketMap: true } && map.Parent == this
                && map.generatorDef == mapGenerator && IsPlotGenerator(mapGenerator)
                && ProjectZAdapter.TryGetGround(map, out CellRect ground)
                && LandPlotLayout.TryGet(layoutVersion, new IntVec3(ground.Width, map.Size.y, ground.Height), out layout);
        }

        internal static bool IsPlotGenerator(MapGeneratorDef generator) => generator != null
            && (generator == LandPlotService.GeneratorFor(false) || generator == LandPlotService.GeneratorFor(true));

        internal bool TryGetArrivalLayout(Map map, out LandPlotLayout layout)
        {
            if (!TryGetLayout(map, out layout)) return false;
            return CanVerifyGround && ProjectZAdapter.MatchesFinalBounds(map, layout.Ground, ProjectZAdapter.FloorCount(map));
        }

        private bool CanVerifyGround => ProjectZAdapter.GeometryReady || Contract?.floorCount is not > 1;

        internal static IntVec3 GroundTarget(Map map)
        {
            if (map is not { Disposed: false, IsPocketMap: true } || For(map) is not { CanVerifyGround: true } parent
                || !ProjectZAdapter.TryGetGround(map, out CellRect ground)
                || !ProjectZAdapter.MatchesFinalBounds(map, ground, ProjectZAdapter.FloorCount(map))) return IntVec3.Invalid;
            return parent.TryGetLayout(map, out var layout) ? layout.Center : ground.CenterCell;
        }

        internal static bool Frozen(Map map)
        {
            var parent = For(map);
            return parent != null && Current.ProgramState == ProgramState.Playing
                && parent.transfers == 0 && !parent.Occupied(map);
        }

        internal static bool IsConfirmedVacant(Map map, int now) =>
            map is { Disposed: false, IsPocketMap: true, mapPawns: not null, Parent: SettlementLandMapParent parent }
            && parent.transfers == 0 && !parent.occupancyDirty && now < parent.nextOccupancyCheck && !parent.occupied
            && !LandPlotPatches.IsPacking(map);

        internal static bool RecoveryOrdersOnly(Map map)
        {
            var parent = For(map);
            if (parent == null) return false;
            LandPlotRecord plot = parent.Contract;
            return plot == null || plot.recoveryError || plot.RecoveryOnly(LandPlotPolicy.Now) || plot.Due(LandPlotPolicy.Now)
                || LandPlotService.HostOrdersBlocked(plot);
        }

        internal void InvalidateOccupancy()
        {
            occupancyDirty = true;
            if (Current.ProgramState == ProgramState.Playing && Find.UIRoot is UIRoot_Play root)
                root.mapUI?.colonistBar?.MarkColonistsDirty();
        }

        internal int PlantClock(int now) => vacantSince < 0 ? now : vacantSince;

        private bool Occupied(Map map)
        {
            int now = Find.TickManager.TicksGame;
            if (occupancyDirty || now >= nextOccupancyCheck)
            {
                occupied = LivingPawns(map).Any();
                if (occupied && vacantSince >= 0)
                {
                    LandPlotPatches.ResumeLeaflessPlants(map, vacantSince, now);
                    vacantSince = -1;
                }
                else if (!occupied && vacantSince < 0) vacantSince = now;
                occupancyDirty = false;
                nextOccupancyCheck = now + 250;
            }
            return occupied;
        }

        internal static IEnumerable<Pawn> LivingPawns(Map map)
        {
            return map.mapPawns.AllPawns.Concat(LandPlotParties.PlotVehicles(map)
                    .SelectMany(vehicle => LandPlotParties.Optional.Occupants(vehicle).Prepend(vehicle))).Distinct()
                .Where(pawn => pawn is { Dead: false, Destroyed: false });
        }

        public override bool ShouldRemoveMapNow(out bool alsoRemoveWorldObject)
        {
            alsoRemoveWorldObject = false;
            return false;
        }

        public override AcceptanceReport CanBeSettled => false;

        public override IEnumerable<IncidentTargetTagDef> IncidentTargetTags() { yield break; }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref plotId, "settlementLandPlotId");
            Scribe_Values.Look(ref hostId, "settlementLandHostId", -1);
            Scribe_Values.Look(ref departureTile, "settlementLandDepartureTile", PlanetTile.Invalid);
            Scribe_Values.Look(ref layoutVersion, "settlementLandLayout", LandPlotLayoutVersion.Rectangle);
            Scribe_Values.Look(ref vacantSince, "settlementLandVacantSince", -1);
        }
    }
}
