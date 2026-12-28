using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace Settlement_Services.Services.BossSummoning
{
    public class BossSummonOptionDef : Def
    {
        public BossgroupDef bossgroup;
        public ThingDef caller;
        public FactionDef encounterFaction;
        public bool consumesCaller = true;
        public bool requiresMechanitor = true;
        public bool requiresRecipeResearch;

        internal string BossLabel => GenLabel.BestKindLabel(bossgroup.boss.kindDef, Gender.None).CapitalizeFirst();

        internal string DescribeWave(int index)
        {
            BossGroupWave wave = bossgroup.waves[index];
            string boss = BossLabel;
            if (!wave.bossApparel.NullOrEmpty())
            {
                var body = bossgroup.boss.kindDef.RaceProps.body;
                List<string> apparel = wave.bossApparel.Where(a => a.apparel.PawnCanWear()
                    && body.AllParts.Any(part => a.apparel.bodyPartGroups.Any(part.IsInGroup)))
                    .Select(a => a.label).ToList();
                if (apparel.Count > 0)
                    boss = "BossWithApparel".Translate(boss.Named("BOSS"), apparel.ToCommaList(useAnd: true).Named("APPAREL"));
            }

            var entries = new List<string> { $"{boss} ×{wave.bossCount}" };
            if (wave.escorts != null)
                entries.AddRange(wave.escorts.Select(escort => $"{GenLabel.BestKindLabel(escort.kindDef, Gender.None).CapitalizeFirst()} ×{escort.count}"));
            return entries.ToLineList("  - ");
        }

        internal Faction ResolveFaction() => encounterFaction == FactionDefOf.Mechanoid
            ? Faction.OfMechanoids
            : Find.FactionManager.AllFactionsListForReading.FirstOrDefault(f => f.def == encounterFaction && IsHostile(f));

        internal static bool IsHostile(Faction faction) => faction != null && !faction.deactivated && !faction.defeated
            && faction.HostileTo(Faction.OfPlayer);

        internal IEnumerable<ResearchProjectDef> ResearchProjects
        {
            get
            {
                if (caller.researchPrerequisites != null)
                    foreach (ResearchProjectDef project in caller.researchPrerequisites)
                        yield return project;
                if (caller.recipeMaker?.researchPrerequisite is ResearchProjectDef recipeProject)
                    yield return recipeProject;
                if (caller.recipeMaker?.researchPrerequisites != null)
                    foreach (ResearchProjectDef project in caller.recipeMaker.researchPrerequisites)
                        yield return project;
            }
        }

        private string InvalidReason()
        {
            if (bossgroup?.boss?.kindDef?.race == null || bossgroup.workerClass != typeof(BossgroupWorker)
                || bossgroup.rewardDef == null)
                return "missing boss kind or reward, or unsupported bossgroup worker";
            if (bossgroup.waves.NullOrEmpty() || bossgroup.repeatWaveStartIndex < 0
                || bossgroup.repeatWaveStartIndex >= bossgroup.waves.Count || bossgroup.waves.Any(w => !ValidWave(w)))
                return "invalid boss wave or repeat index";
            if (encounterFaction == null || encounterFaction.isPlayer)
                return "invalid encounter faction";
            if (caller == null || (requiresRecipeResearch && caller.recipeMaker?.researchPrerequisite == null)
                || ResearchProjects.Any(project => project == null))
                return "missing caller or caller research";
            if (consumesCaller && (caller.costList.NullOrEmpty() || caller.costStuffCount != 0
                || caller.costList.Any(ingredient => ingredient?.thingDef == null || ingredient.count <= 0)))
                return "caller must have a fixed, positive ingredient list";
            return null;
        }

        private static bool ValidWave(BossGroupWave wave) => wave != null && wave.bossCount > 0
            && (wave.escorts == null || wave.escorts.All(e => e?.kindDef?.race != null && e.count > 0))
            && (wave.bossApparel == null || wave.bossApparel.All(a => a != null && a.IsApparel));

        internal bool TryGetWave(int index, out BossGroupWave wave)
        {
            wave = index >= 0 && index < bossgroup.waves.Count ? bossgroup.waves[index] : null;
            return ValidWave(wave);
        }

        private static Dictionary<string, BossSummonOptionDef> catalog;

        internal static IEnumerable<BossSummonOptionDef> All => Catalog.Values;

        internal static BossSummonOptionDef Resolve(string key) => key != null && Catalog.TryGetValue(key, out var option) ? option : null;

        private static Dictionary<string, BossSummonOptionDef> Catalog
        {
            get
            {
                if (catalog != null) return catalog;

                catalog = new Dictionary<string, BossSummonOptionDef>(StringComparer.Ordinal);
                var groups = new HashSet<BossgroupDef>();
                foreach (BossSummonOptionDef option in DefDatabase<BossSummonOptionDef>.AllDefsListForReading)
                {
                    string error = option.InvalidReason();
                    if (error == null && !groups.Add(option.bossgroup)) error = "duplicate bossgroup";
                    if (error == null) catalog.Add(option.defName, option);
                    else Log.Warning($"[Settlement Services] Boss summoning option {option.defName} disabled: {error}.");
                }

                return catalog;
            }
        }
    }

    public class BossHuntSettings : DefModExtension
    {
        public int minDistance = 4;
        public int preferredMaxDistance = 8;
        public int maxDistance = 12;
        public int daysToEnter = 15;

        public override IEnumerable<string> ConfigErrors()
        {
            if (minDistance < 1 || preferredMaxDistance < minDistance || maxDistance < preferredMaxDistance)
                yield return "invalid boss hunt distance limits";
            if (daysToEnter < 1 || daysToEnter > int.MaxValue / GenDate.TicksPerDay)
                yield return "invalid boss hunt entry deadline";
        }
    }

    internal sealed class BossHuntQuote : IExposable
    {
        public string optionKey;
        public int waveIndex;

        public void ExposeData()
        {
            Scribe_Values.Look(ref optionKey, "optionKey");
            Scribe_Values.Look(ref waveIndex, "waveIndex");
        }
    }
}
