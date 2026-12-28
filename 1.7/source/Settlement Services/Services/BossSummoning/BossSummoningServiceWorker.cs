using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Settlement_Services.Domain;
using Settlement_Services.Framework;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Workers;
using Settlement_Services.Framework.Workers.Results;

namespace Settlement_Services.Services.BossSummoning
{
    public class BossSummoningServiceWorker : SettlementServiceWorker
    {
        internal const string ChangedKey = "SettlementServices.BossHunt.QuoteChanged";
        internal const string PublicationFailedKey = "SettlementServices.BossHunt.PublicationFailed";
        private const string NoSiteKey = "SettlementServices.BossHunt.NoSite";
        private const string SelectionKey = "SettlementServices.BossHunt.SelectBoss";
        private const string UnavailableKey = "SettlementServices.BossHunt.Unavailable";
        private const string InPersonKey = "SettlementServices.BossHunt.InPerson";

        private Settlement probedSettlement;
        private float nextProbeTime;
        private bool hasSite;

        private BossHuntSettings Settings => def.GetModExtension<BossHuntSettings>();

        public override bool RequiresTargetCustody => false;
        public override string SilverPriceChangedErrorKey => ChangedKey;

        public override ServiceAvailabilityReport CanOffer(SettlementServiceContext ctx)
        {
            string error = GlobalBlock(ctx.Domain, ctx.Job?.jobId ?? -1);
            if (error == null && ctx.Settlement == null) error = "SettlementServices.Error.SettlementNoLongerExists";
            if (error == null && !ProbePlacement(ctx.Settlement)) error = NoSiteKey;
            return error == null ? ServiceAvailabilityReport.Available : ServiceAvailabilityReport.Unavailable(error);
        }

        public override IEnumerable<ServiceDisplayOption> GetDisplayOptions(SettlementServiceContext ctx)
        {
            bool hasMechanitor = HasMechanitor();
            foreach (BossSummonOptionDef option in BossSummonOptionDef.All)
            {
                yield return new ServiceDisplayOption
                {
                    key = option.defName,
                    label = option.BossLabel,
                    description = DescribeEncounter(option, hasMechanitor).ToLineList(),
                    groupKey = "SettlementServices.BossHunt.BossChoice",
                };
            }
        }

        public override IEnumerable<string> GetDisplaySummaryLines(SettlementServiceContext ctx)
        {
            BossSummonOptionDef option = SelectedOption(ctx.SelectedOptionKeys);
            return option == null ? Enumerable.Empty<string>() : DescribeEncounter(option, !option.requiresMechanitor || HasMechanitor());
        }

        private static IEnumerable<string> DescribeEncounter(BossSummonOptionDef option, bool hasMechanitor)
        {
            int waveIndex = NextWaveIndex(option);
            yield return "SettlementServices.BossHunt.Wave".Translate(waveIndex + 1, option.DescribeWave(waveIndex));
            yield return "SettlementServices.BossHunt.Loot".Translate(option.bossgroup.rewardDef.LabelCap);

            string error = OptionBlock(option, hasMechanitor, out _);
            if (error == "SettlementServices.BossHunt.ResearchRequired")
            {
                string projects = option.ResearchProjects.Where(p => !p.IsFinished).Distinct().Select(p => p.LabelCap.ToString()).ToCommaList(useAnd: true);
                yield return "SettlementServices.BossHunt.MissingProjects".Translate(projects);
                if (option.requiresMechanitor && !hasMechanitor)
                    yield return "SettlementServices.BossHunt.MechanitorRequired".Translate();
            }
            else if (error != null) yield return error.Translate();
        }

        public override string ValidateRequest(SettlementServiceRequest request)
        {
            if (request.channel != RequestChannel.InPerson || !CaravanAtSeller(request.negotiator?.GetCaravan(), request.settlement))
                return InPersonKey;
            if (request.quantity != 1) return "SettlementServices.Error.InvalidQuantity";
            if (!request.targetOptionSelections.NullOrEmpty() || !request.playerSuppliedInputs.NullOrEmpty()
                || request.podDelivery != null || !request.stableAnimals.NullOrEmpty())
                return "SettlementServices.BossHunt.InvalidRequest";
            return null;
        }

        public override string ValidateUnitRequest(SettlementServiceRequest request)
        {
            if (request.selectedOptionKeys?.Count != 1) return SelectionKey;
            BossSummonOptionDef option = SelectedOption(request.selectedOptionKeys);
            return option == null ? UnavailableKey : OptionBlock(option, !option.requiresMechanitor || HasMechanitor(), out _);
        }

        public override IEnumerable<ServiceLineItem> BuildQuoteLineItems(SettlementServiceRequest request) =>
            Enumerable.Empty<ServiceLineItem>();

        public override IEnumerable<ServiceLineItem> BuildPassThroughLineItems(SettlementServiceRequest request, ServiceBatchAllocationContext batchContext)
        {
            BossSummonOptionDef option = SelectedOption(request.selectedOptionKeys);
            if (!option.consumesCaller)
            {
                yield return new ServiceLineItem("SettlementServices.BossHunt.ReusableCaller", 0, labelArgument: option.caller.LabelCap);
                yield break;
            }

            string ingredients = option.caller.costList.Select(item => $"{item.count} × {item.thingDef.label}").ToCommaList(useAnd: true);
            int amount = Mathf.RoundToInt(option.caller.costList.Sum(item => item.count * item.thingDef.BaseMarketValue));
            string caller = "SettlementServices.BossHunt.CallerIngredients".Translate(option.caller.LabelCap, ingredients);
            yield return new ServiceLineItem("SettlementServices.BossHunt.Materials", amount, labelArgument: caller);
        }

        public override void PrepareQuote(SettlementServiceRequest request, SettlementServiceQuote quote)
        {
            BossSummonOptionDef option = SelectedOption(request.selectedOptionKeys);
            quote.BossHunt = new BossHuntQuote { optionKey = option.defName, waveIndex = NextWaveIndex(option) };
            int materials = quote.lineItems.Last().amount;
            quote.lineItems.Insert(0, new ServiceLineItem("SettlementServices.BossHunt.ServiceFee", quote.totalCost - materials));
        }

        public override string QuoteChangeError(SettlementServiceQuote displayed, SettlementServiceQuote fresh) =>
            displayed.BossHunt is BossHuntQuote oldHunt && fresh.BossHunt is BossHuntQuote newHunt
                && oldHunt.optionKey == newHunt.optionKey && oldHunt.waveIndex == newHunt.waveIndex ? null : ChangedKey;

        public override ServiceStartResult Start(ServiceJobContext ctx)
        {
            string error = CheckPurchase(ctx, out _, out _, out _);
            if (error == null && !ProbePlacement(ctx.ResolveSettlement(), refresh: true)) error = NoSiteKey;
            return error == null ? ServiceStartResult.Ok : ServiceStartResult.Fail(error);
        }

        public override ServiceCompletionResult Complete(ServiceJobContext ctx)
        {
            if (QuestPart_BossHunt.FindPurchase(ctx.Job.jobId)?.Committed == true) return ServiceCompletionResult.Ok();

            string error = CheckPurchase(ctx, out BossSummonOptionDef option, out Faction faction, out Settlement seller);
            if (error != null) return ServiceCompletionResult.Fail(error);
            if (!BossHuntPlacement.TryFind(seller, Settings, out PlanetTile tile)) return ServiceCompletionResult.Fail(NoSiteKey);

            var purchase = new BossHuntPurchase(ctx.Job.jobId, option, ctx.Job.acceptedQuote.BossHunt.waveIndex, faction, seller, tile,
                Settings.daysToEnter, ctx.Job.requesterCaravanId, ctx.Job.acceptedQuote.totalCost);
            return BossHuntPublication.TryPublish(purchase) ? ServiceCompletionResult.Ok() : ServiceCompletionResult.Fail(PublicationFailedKey);
        }

        public override ServiceCancelResult Cancel(ServiceJobContext ctx, bool playerInitiated) => ServiceCancelResult.Ok();

        private string CheckPurchase(ServiceJobContext ctx, out BossSummonOptionDef option, out Faction faction, out Settlement seller)
        {
            option = SelectedOption(ctx.SelectedOptionKeys);
            faction = null;
            seller = ctx.ResolveSettlement();
            if (seller == null) return "SettlementServices.Error.SettlementNoLongerExists";
            Caravan caravan = Find.WorldObjects.Caravans.FirstOrDefault(c => c.ID == ctx.Job.requesterCaravanId);
            if (!CaravanAtSeller(caravan, seller)) return InPersonKey;
            string error = GlobalBlock(ctx.Domain, ctx.Job.jobId);
            if (error != null) return error;
            if (option == null) return UnavailableKey;
            error = OptionBlock(option, !option.requiresMechanitor || HasMechanitor(), out faction);
            if (error != null) return error;
            BossHuntQuote accepted = ctx.Job.acceptedQuote?.BossHunt;
            return accepted != null && accepted.optionKey == option.defName && accepted.waveIndex == NextWaveIndex(option) ? null : ChangedKey;
        }

        private static string GlobalBlock(SettlementServicesWorldComponent domain, int jobId)
        {
            if (!Find.Storyteller.difficulty.allowViolentQuests) return "SettlementServices.BossHunt.Peaceful";
            if (!BossSummonOptionDef.All.Any() || !BossHuntPublication.DefsLoaded) return UnavailableKey;
            if (QuestPart_BossHunt.ActiveHuntExists(jobId) || domain?.AllJobs.Any(j => j.jobId != jobId
                && j.serviceDefName == "SettlementService_BossSummoning" && (j.status == ServiceJobStatus.Reserved || j.status == ServiceJobStatus.Active)) == true)
                return "SettlementServices.BossHunt.Active";

            if (BossSummonOptionDef.All.First().bossgroup.Worker.CanResolve(null).Accepted) return null;
            return CallBossgroupUtility.GetPendingBossgroup() != null
                ? "SettlementServices.BossHunt.Incoming"
                : "SettlementServices.BossHunt.Cooldown";
        }

        private static string OptionBlock(BossSummonOptionDef option, bool hasMechanitor, out Faction faction)
        {
            faction = option.ResolveFaction();
            if (!BossSummonOptionDef.IsHostile(faction)) return "SettlementServices.BossHunt.FactionUnavailable";
            if (option.ResearchProjects.Any(p => !p.IsFinished)) return "SettlementServices.BossHunt.ResearchRequired";
            return option.requiresMechanitor && !hasMechanitor ? "SettlementServices.BossHunt.MechanitorRequired" : null;
        }

        private bool ProbePlacement(Settlement seller, bool refresh = false)
        {
            if (Settings == null) return false;
            float now = Time.realtimeSinceStartup;
            if (refresh || seller != probedSettlement || now >= nextProbeTime)
            {
                using (new RandBlock(Gen.HashCombineInt(seller.ID, Find.TickManager.TicksGame)))
                    hasSite = BossHuntPlacement.TryFind(seller, Settings, out _);
                probedSettlement = seller;
                nextProbeTime = now + 1f;
            }
            return hasSite;
        }

        private static BossSummonOptionDef SelectedOption(IReadOnlyList<string> keys) =>
            keys?.Count == 1 ? BossSummonOptionDef.Resolve(keys[0]) : null;

        private static int NextWaveIndex(BossSummonOptionDef option) => option.bossgroup.GetWaveIndex(Find.BossgroupManager.NumTimesCalledBossgroup(option.bossgroup));

        private static bool HasMechanitor() => PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_OfPlayerFaction
            .Any(p => !p.Dead && !p.Suspended && MechanitorUtility.IsMechanitor(p));

        private static bool CaravanAtSeller(Caravan caravan, Settlement seller) => caravan != null && seller != null
            && caravan.Spawned && seller.Spawned && caravan.Faction == Faction.OfPlayer && caravan.Tile == seller.Tile;
    }
}
