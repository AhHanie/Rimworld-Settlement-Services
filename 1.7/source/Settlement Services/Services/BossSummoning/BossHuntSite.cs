using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace Settlement_Services.Services.BossSummoning
{
    public class BossHuntSite : Site
    {
        private string optionKey;
        private int waveIndex = -1;
        private int purchaseId = -1;
        private bool encounterGenerated;

        internal string OptionKey => optionKey;
        internal int PurchaseId => purchaseId;
        internal bool EncounterGenerated => encounterGenerated;

        internal void Initialize(BossHuntPurchase purchase)
        {
            optionKey = purchase.Option.defName;
            waveIndex = purchase.WaveIndex;
            purchaseId = purchase.JobId;
            customLabel = "SettlementServices.BossHunt.SiteTitle".Translate(purchase.Option.BossLabel);
        }

        internal bool TryResolveEncounter(out BossSummonOptionDef option, out BossGroupWave wave)
        {
            option = BossSummonOptionDef.Resolve(optionKey);
            wave = null;
            return option != null && BossSummonOptionDef.IsHostile(Faction) && Faction.def == option.encounterFaction
                && Find.FactionManager.AllFactionsListForReading.Contains(Faction) && option.TryGetWave(waveIndex, out wave);
        }

        internal void MarkEncounterGenerated() => encounterGenerated = true;

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref optionKey, "optionKey");
            Scribe_Values.Look(ref waveIndex, "waveIndex", -1);
            Scribe_Values.Look(ref purchaseId, "purchaseId", -1);
            Scribe_Values.Look(ref encounterGenerated, "encounterGenerated");
        }
    }

    public class GenStep_BossHunt : GenStep
    {
        public override int SeedPart => 1753430911;

        public override void Generate(Map map, GenStepParams parms)
        {
            if (map.Parent is not BossHuntSite site || site.EncounterGenerated) return;

            var pawns = new List<Pawn>();
            try
            {
                QuestPart_BossHunt hunt = QuestPart_BossHunt.FindPurchase(site.PurchaseId);
                if (hunt?.Site != site || !hunt.Committed || !site.TryResolveEncounter(out var option, out var wave))
                    throw new InvalidOperationException("Could not resolve the purchased encounter.");

                int count = wave.bossCount + (wave.escorts?.Sum(escort => escort.count) ?? 0);
                List<IntVec3> cells = FindSpawnCells(map, count, out IntVec3 center);
                if (cells.Count < count) throw new InvalidOperationException("No reachable position for the full wave.");

                for (int i = 0; i < wave.bossCount; i++)
                {
                    Pawn boss = GeneratePawn(option.bossgroup.boss.kindDef, site.Faction, map.Tile);
                    pawns.Add(boss);
                    if (boss.apparel == null || wave.bossApparel == null) continue;
                    foreach (ThingDef apparel in wave.bossApparel)
                    {
                        if (ApparelUtility.HasPartsToWear(boss, apparel) && apparel.apparel.PawnCanWear(boss, ignoreGender: true))
                            boss.apparel.Wear((Apparel)ThingMaker.MakeThing(apparel, GenStuff.DefaultStuffFor(apparel)),
                                dropReplacedApparel: true, locked: true);
                    }
                }
                if (wave.escorts != null)
                {
                    foreach (PawnKindDefCount escort in wave.escorts)
                        for (int i = 0; i < escort.count; i++)
                            pawns.Add(GeneratePawn(escort.kindDef, site.Faction, map.Tile));
                }

                for (int i = 0; i < pawns.Count; i++) GenSpawn.Spawn(pawns[i], cells[i], map);
                if (pawns.Any(p => p.Dead || !p.Spawned || p.Map != map))
                    throw new InvalidOperationException("Could not spawn the full wave.");

                LordJob defense = site.Faction.def.messageDefendersAttacking.NullOrEmpty()
                    ? new LordJob_DefendPoint(center, wanderRadius: 12f, defendRadius: 30f, addFleeToil: false)
                    : new LordJob_DefendBase(site.Faction, center, GenDate.TicksPerHour * 8);
                LordMaker.MakeNewLord(site.Faction, defense, map, pawns);

                if (!hunt.RegisterBosses(pawns.GetRange(0, wave.bossCount)))
                    throw new InvalidOperationException("Could not register the generated bosses.");
                site.MarkEncounterGenerated();
            }
            catch (Exception ex)
            {
                Log.Warning($"[Settlement Services] Could not generate boss hunt {site.PurchaseId} ({site.OptionKey}): {ex}");
                foreach (Pawn pawn in pawns)
                    if (!pawn.Destroyed) pawn.Destroy();
            }
        }

        private static Pawn GeneratePawn(PawnKindDef kind, Faction faction, PlanetTile tile) =>
            PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, faction, PawnGenerationContext.NonPlayer, tile,
                forceGenerateNewPawn: true, allowDead: false, allowDowned: false, canGeneratePawnRelations: false));

        private static List<IntVec3> FindSpawnCells(Map map, int count, out IntVec3 center)
        {
            var cells = new List<IntVec3>();
            var chosen = new HashSet<IntVec3>();
            var traversal = TraverseParms.For(TraverseMode.NoPassClosedDoors, Danger.Deadly);
            center = map.Center;
            if (SiteGenStepUtility.TryFindRootToSpawnAroundRectOfInterest(out CellRect rect, out IntVec3 near, map))
            {
                center = near.IsValid ? near : rect.CenterCell;
                for (int attempt = 0; attempt < count * 4 && cells.Count < count; attempt++)
                {
                    if (SiteGenStepUtility.TryFindSpawnCellAroundOrNear(rect, near, map, out IntVec3 cell)
                        && Suitable(cell) && chosen.Add(cell)) cells.Add(cell);
                }
            }

            if (cells.Count < count)
            {
                IntVec3 focus = center;
                foreach (IntVec3 cell in map.AllCells.OrderBy(c => c.DistanceToSquared(focus)))
                {
                    if (!Suitable(cell) || !chosen.Add(cell)) continue;
                    cells.Add(cell);
                    if (cells.Count == count) break;
                }
            }
            if (cells.Count > 0) center = cells[0];
            return cells;

            bool Suitable(IntVec3 cell) => cell.InBounds(map) && !cell.CloseToEdge(map, 12) && cell.Standable(map)
                && cell.GetFirstPawn(map) == null && map.reachability.CanReachMapEdge(cell, traversal);
        }
    }
}
