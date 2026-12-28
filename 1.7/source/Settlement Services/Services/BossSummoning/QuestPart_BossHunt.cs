using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Settlement_Services.Domain;
using Settlement_Services.Framework.Payment;

namespace Settlement_Services.Services.BossSummoning
{
    public class QuestPart_BossHunt : QuestPartActivable
    {
        public string mapGeneratedSignal;
        public string mapRemovedSignal;
        public string destroyedSignal;

        private BossHuntSite site;
        private int purchaseId = -1;
        private int caravanId = -1;
        private int refundAmount;
        private int travelTicks;
        private int expectedBossCount;
        private HashSet<int> remainingBossIds = new HashSet<int>();
        private bool entered;
        private bool committed;

        public QuestPart_BossHunt() { }

        internal QuestPart_BossHunt(BossHuntPurchase purchase, BossHuntSite site)
        {
            this.site = site;
            purchaseId = purchase.JobId;
            caravanId = purchase.CaravanId;
            refundAmount = purchase.RefundAmount;
            travelTicks = purchase.DaysToEnter * GenDate.TicksPerDay;
            expectedBossCount = purchase.Option.bossgroup.waves[purchase.WaveIndex].bossCount;
        }

        internal BossHuntSite Site => site;
        internal int PurchaseId => purchaseId;
        internal bool Committed => committed;

        internal void MarkCommitted() => committed = true;

        internal static QuestPart_BossHunt FindPurchase(int jobId) => Find.QuestManager.QuestsListForReading
            .Select(q => q.GetFirstPartOfType<QuestPart_BossHunt>()).FirstOrDefault(p => p?.purchaseId == jobId);

        internal static bool ActiveHuntExists(int otherThanJobId) => Find.QuestManager.ActiveQuestsListForReading.Any(q =>
            q?.State == QuestState.Ongoing && q.GetFirstPartOfType<QuestPart_BossHunt>() is QuestPart_BossHunt hunt
            && hunt.purchaseId != otherThanJobId);

        public override string DescriptionPart => site?.EncounterGenerated == true
            ? "SettlementServices.BossHunt.Progress".Translate(expectedBossCount - remainingBossIds.Count, expectedBossCount).ToString()
            : null;

        public override string ExpiryInfoPart => !entered && committed && State == QuestPartState.Enabled
            ? "SettlementServices.BossHunt.TimeRemaining".Translate(System.Math.Max(0, travelTicks - (Find.TickManager.TicksGame - EnableTick)).ToStringTicksToPeriod()).ToString()
            : null;

        internal bool RegisterBosses(IReadOnlyList<Pawn> bosses)
        {
            if (quest.State != QuestState.Ongoing || !committed || site.EncounterGenerated || bosses.Count != expectedBossCount
                || bosses.Any(p => p.Dead || !p.Spawned || p.Map.Parent != site))
                return false;

            var ids = new HashSet<int>(bosses.Select(p => p.thingIDNumber));
            if (ids.Count != expectedBossCount) return false;
            remainingBossIds = ids;
            return true;
        }

        public override void Notify_PawnKilled(Pawn pawn, DamageInfo? dinfo)
        {
            if (quest.State == QuestState.Ongoing && site?.EncounterGenerated == true
                && remainingBossIds.Remove(pawn.thingIDNumber) && remainingBossIds.Count == 0)
                Finish(QuestEndOutcome.Success, "SettlementServices.BossHunt.Succeeded");
        }

        public override void Notify_QuestSignalReceived(Signal signal)
        {
            base.Notify_QuestSignalReceived(signal);
            if (!committed || quest.State != QuestState.Ongoing) return;

            if (signal.tag == mapGeneratedSignal) entered = true;
            else if (signal.tag == mapRemovedSignal || signal.tag == destroyedSignal)
                Finish(QuestEndOutcome.Fail, "SettlementServices.BossHunt.Abandoned");
        }

        public override void QuestPartTick()
        {
            if (!committed || quest.State != QuestState.Ongoing) return;
            if (site == null || !site.Spawned || site.Destroyed)
            {
                Finish(QuestEndOutcome.Fail, "SettlementServices.BossHunt.Abandoned");
                return;
            }

            entered |= site.HasMap;
            if (entered && !site.HasMap)
            {
                Finish(QuestEndOutcome.Fail, "SettlementServices.BossHunt.Abandoned");
                return;
            }
            if (entered && !site.EncounterGenerated)
            {
                FailTechnical("map generation did not register the boss wave");
                return;
            }
            if (Find.TickManager.TicksGame % 60 == 0 && !site.TryResolveEncounter(out _, out _))
            {
                FailTechnical("the encounter definitions or hostile faction are unavailable");
                return;
            }
            if (!entered && Find.TickManager.TicksGame - EnableTick >= travelTicks)
                Finish(QuestEndOutcome.Fail, "SettlementServices.BossHunt.Expired");
        }

        private void FailTechnical(string reason)
        {
            Log.Warning($"[Settlement Services] Boss hunt {purchaseId} ({site.OptionKey}) failed: {reason}.");
            int amount = refundAmount;
            refundAmount = 0;
            if (amount > 0) CaravanSilverPaymentProvider.Instance.Refund(amount, caravanId, SettlementServicesWorldComponent.Current);
            Finish(QuestEndOutcome.Fail, amount > 0 ? "SettlementServices.BossHunt.Refunded" : "SettlementServices.BossHunt.EncounterFailed");
        }

        private void Finish(QuestEndOutcome outcome, string textKey)
        {
            string title = quest.name;
            LookTargets targets = site?.HasMap == true ? new LookTargets(site) : LookTargets.Invalid;
            quest.End(outcome, sendLetter: false);
            LetterDef letterDef = outcome == QuestEndOutcome.Success ? LetterDefOf.PositiveEvent : LetterDefOf.NegativeEvent;
            Find.LetterStack.ReceiveLetter(title, textKey.Translate(title), letterDef, targets, quest: quest);
        }

        public override void Cleanup()
        {
            base.Cleanup();
            if (committed) QuestPart_DestroyWorldObject.TryRemove(site);
        }

        private void RestoreSellerInDescription()
        {
            var job = SettlementServicesWorldComponent.Current?.GetJob(purchaseId);
            Settlement seller = job == null ? null : WorldObjectLookup.ResolveSettlement(job.settlementWorldObjectId);
            if (seller == null) return;

            const string legacyIntroKey = "SettlementServices.BossHunt.LegacySellerIntro";
            string oldIntro = legacyIntroKey.Translate(seller.def.label).RawText;
            string description = quest.description.RawText;
            if (description?.StartsWith(oldIntro + " ", StringComparison.Ordinal) != true) return;

            quest.description = legacyIntroKey.Translate(QuestNode_Root_BossHunt.SellerName(seller))
                + description.Substring(oldIntro.Length);
        }

        public override void ExposeData()
        {
            base.ExposeData();
            if (Scribe.mode == LoadSaveMode.Saving && site != null && (!site.Spawned || site.Destroyed)) site = null;
            Scribe_References.Look(ref site, "site");
            Scribe_Values.Look(ref purchaseId, "purchaseId", -1);
            Scribe_Values.Look(ref caravanId, "caravanId", -1);
            Scribe_Values.Look(ref refundAmount, "refundAmount");
            Scribe_Values.Look(ref travelTicks, "travelTicks");
            Scribe_Values.Look(ref expectedBossCount, "expectedBossCount");
            Scribe_Collections.Look(ref remainingBossIds, "remainingBossIds", LookMode.Value);
            Scribe_Values.Look(ref entered, "entered");
            Scribe_Values.Look(ref committed, "committed");
            Scribe_Values.Look(ref mapGeneratedSignal, "mapGeneratedSignal");
            Scribe_Values.Look(ref mapRemovedSignal, "mapRemovedSignal");
            Scribe_Values.Look(ref destroyedSignal, "destroyedSignal");
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                remainingBossIds ??= new HashSet<int>();
                if (committed) LongEventHandler.ExecuteWhenFinished(RestoreSellerInDescription);
            }
        }
    }
}
