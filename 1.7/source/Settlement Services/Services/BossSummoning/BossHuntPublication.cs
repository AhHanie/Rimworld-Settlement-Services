using System;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using Verse;

namespace Settlement_Services.Services.BossSummoning
{
    internal sealed record BossHuntPurchase(int JobId, BossSummonOptionDef Option, int WaveIndex, Faction Faction,
        Settlement Seller, PlanetTile Tile, int DaysToEnter, int CaravanId, int RefundAmount);

    [DefOf]
    public static class BossHuntDefOf
    {
        [MayRequireBiotech] public static QuestScriptDef SettlementServices_BossHunt;
        [MayRequireBiotech] public static WorldObjectDef SettlementServices_BossHuntSite;
        [MayRequireBiotech] public static SitePartDef SettlementServices_BossHuntEncounter;

        static BossHuntDefOf() => DefOfHelper.EnsureInitializedInCtor(typeof(BossHuntDefOf));
    }

    internal static class BossHuntPublication
    {
        internal static bool DefsLoaded => BossHuntDefOf.SettlementServices_BossHunt?.root is QuestNode_Root_BossHunt
            && BossHuntDefOf.SettlementServices_BossHuntSite?.worldObjectClass == typeof(BossHuntSite)
            && BossHuntDefOf.SettlementServices_BossHuntEncounter != null;

        internal static bool TryPublish(BossHuntPurchase purchase)
        {
            Quest quest = null;
            BossHuntSite site = null;
            try
            {
                var slate = new Slate();
                slate.Set(QuestNode_Root_BossHunt.RequestKey, purchase);
                QuestScriptDef script = BossHuntDefOf.SettlementServices_BossHunt;
                if (!script.root.TestRun(slate)) return false;

                quest = QuestGen.Generate(script, slate);
                QuestPart_BossHunt hunt = quest?.GetFirstPartOfType<QuestPart_BossHunt>();
                site = hunt?.Site;
                QuestPart_SpawnWorldObject spawn = quest?.GetFirstPartOfType<QuestPart_SpawnWorldObject>();
                if (hunt == null || site == null || site.Destroyed || site.Spawned || spawn?.worldObject != site
                    || hunt.PurchaseId != purchase.JobId || !quest.initiallyAccepted)
                    throw new InvalidOperationException("Generated quest did not contain the prepared hunt and spawn parts.");

                Find.QuestManager.Add(quest);
                if (quest.State != QuestState.Ongoing || hunt.State != QuestPartState.Enabled || !site.Spawned || site.Destroyed || site.Tile != purchase.Tile
                    || site.Faction != purchase.Faction || !BossHuntPlacement.IsEligible(purchase.Seller.Tile, site.Tile, site))
                    throw new InvalidOperationException("Quest did not publish an ongoing hunt at the validated tile.");

                Find.BossgroupManager.NumTimesCalledBossgroup(purchase.Option.bossgroup);
                Find.BossgroupManager.Notify_BossgroupCalled(purchase.Option.bossgroup);
                hunt.MarkCommitted();
            }
            catch (Exception ex)
            {
                Log.Warning($"[Settlement Services] Could not publish boss hunt {purchase.JobId} ({purchase.Option.defName}): {ex}");
                if (quest != null)
                {
                    if (Find.QuestManager.Contains(quest)) Find.QuestManager.Remove(quest);
                    quest.CleanupQuestParts();
                }
                if (site != null && !site.Destroyed) QuestPart_DestroyWorldObject.TryRemove(site);
                return false;
            }

            try
            {
                Find.LetterStack.ReceiveLetter("SettlementServices.BossHunt.Published".Translate(quest.name), quest.description,
                    LetterDefOf.NeutralEvent, new LookTargets(site), purchase.Faction, quest);
            }
            catch (Exception ex)
            {
                Log.Warning($"[Settlement Services] Boss hunt {purchase.JobId} was published but its letter could not be sent: {ex}");
            }
            return true;
        }
    }

    public class QuestNode_Root_BossHunt : QuestNode
    {
        internal const string RequestKey = "bossHuntPurchase";
        private const string SiteKey = "huntSite";

        protected override bool TestRunInt(Slate slate)
        {
            BossHuntPurchase purchase = slate.Get<BossHuntPurchase>(RequestKey);
            return purchase != null && purchase.JobId >= 0 && purchase.DaysToEnter > 0 && purchase.CaravanId >= 0
                && purchase.Option != null && purchase.Option.TryGetWave(purchase.WaveIndex, out _)
                && BossSummonOptionDef.IsHostile(purchase.Faction) && purchase.Faction.def == purchase.Option.encounterFaction
                && purchase.Seller != null && BossHuntPlacement.IsEligible(purchase.Seller.Tile, purchase.Tile);
        }

        protected override void RunInt()
        {
            Slate slate = QuestGen.slate;
            BossHuntPurchase purchase = slate.Get<BossHuntPurchase>(RequestKey);
            var sitePart = new SitePartDefWithParams(BossHuntDefOf.SettlementServices_BossHuntEncounter, new SitePartParams());
            var site = (BossHuntSite)QuestGen_Sites.GenerateSite(new[] { sitePart }, purchase.Tile, purchase.Faction,
                worldObjectDef: BossHuntDefOf.SettlementServices_BossHuntSite);
            site.Initialize(purchase);
            slate.Set(SiteKey, site);

            Quest quest = QuestGen.quest;
            quest.SpawnWorldObject(site);
            quest.AddPart(new QuestPart_BossHunt(purchase, site)
            {
                inSignalEnable = slate.Get<string>("inSignal"),
                mapGeneratedSignal = QuestGenUtility.HardcodedSignalWithQuestID(SiteKey + ".MapGenerated"),
                mapRemovedSignal = QuestGenUtility.HardcodedSignalWithQuestID(SiteKey + ".MapRemoved"),
                destroyedSignal = QuestGenUtility.HardcodedSignalWithQuestID(SiteKey + ".Destroyed"),
            });

            int ticks = purchase.DaysToEnter * GenDate.TicksPerDay;
            slate.Set<string>("resolvedQuestName", "SettlementServices.BossHunt.QuestName".Translate(purchase.Option.BossLabel));
            slate.Set<string>("resolvedQuestDescription", "SettlementServices.BossHunt.QuestDescription".Translate(
                SellerName(purchase.Seller), purchase.Option.BossLabel, site.Label, ticks.ToStringTicksToPeriod(),
                purchase.Option.DescribeWave(purchase.WaveIndex), purchase.Option.bossgroup.rewardDef.LabelCap));
        }

        internal static string SellerName(Settlement seller)
        {
            string name = seller.Name?.Trim();
            // RimWorld can store the generic Def label as the name of a settlement.
            if (!string.IsNullOrEmpty(name) && !string.Equals(name, seller.def.label, StringComparison.OrdinalIgnoreCase))
                return name;

            string factionName = seller.Faction?.Name;
            return string.IsNullOrWhiteSpace(factionName)
                ? "SettlementServices.BossHunt.UnnamedSeller".Translate()
                : "SettlementServices.BossHunt.UnnamedFactionSeller".Translate(factionName);
        }
    }
}
