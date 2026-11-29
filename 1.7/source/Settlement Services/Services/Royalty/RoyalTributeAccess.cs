using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Domain;
using Settlement_Services.Framework.Compatibility;
using Settlement_Services.Framework.Custody;
using Settlement_Services.Framework.Defs;
using Settlement_Services.Framework.Registry;
using Settlement_Services.Framework.Validation;
using Settlement_Services.UI;
using Settlement_Services.UI.Interaction;
using Verse;

namespace Settlement_Services.Services.Royalty
{
    internal static class RoyalTributeAccess
    {
        internal const string OfferChangedKey = "SettlementServices.RoyalTribute.Error.OfferChanged";
        private const string CollectorUnavailableKey = "SettlementServices.RoyalTribute.Error.CollectorUnavailable";
        private const string TradeAlreadyOpenKey = "SettlementServices.RoyalTribute.Error.TradeAlreadyOpen";
        private const string PhysicalPresenceKey = "SettlementServices.Error.RemoteRequiresPhysicalPresence";

        internal static string GetVisitBlock(RoyalTributeTrader trader)
        {
            Settlement settlement = trader.Settlement;
            Caravan caravan = trader.Caravan;
            if (!SettlementServiceRegistry.IsEnabled(trader.ServiceDef))
                return "SettlementServices.Error.ServiceDisabled";
            if (!ModsConfig.RoyaltyActive)
                return CollectorUnavailableKey;
            if (settlement == null || settlement.Destroyed || !settlement.Spawned)
                return "SettlementServices.Error.SettlementNoLongerExists";
            if (!SettlementServiceValidator.StructuralEligibility(trader.ServiceDef, settlement, out string reason))
                return reason;
            if (trader.Faction != settlement.Faction || trader.Faction?.def is not { HasRoyalTitles: true } factionDef
                || factionDef.royalFavorLabel.NullOrEmpty() || trader.TraderKind == null)
                return CollectorUnavailableKey;
            if (trader.Faction.HostileTo(Faction.OfPlayer))
                return "SettlementServices.Error.FactionHostile";
            if (trader.Channel != RequestChannel.InPerson || !CaravanOwnershipRules.IsStationaryPlayerCaravan(caravan)
                || CaravanVisitUtility.SettlementVisitedNow(caravan) != settlement)
                return PhysicalPresenceKey;
            if (settlement.HasMap || !settlement.Visitable)
                return CollectorUnavailableKey;
            if (!CaravanArrivalAction_VisitServices.CanVisit(caravan, settlement).Accepted)
                return "SettlementServices.Command.NoVisitingColonist";
            if (!SettlementServiceValidator.GoodwillMet(trader.ServiceDef, settlement, out reason))
                return reason;

            return SettlementServicesCompatibilityRegistry.GetRequestBlockReason(settlement);
        }

        internal static bool IsEligibleRecipient(Pawn pawn, RoyalTributeTrader trader) =>
            CaravanOwnershipRules.IsCapableOwner(pawn, trader.Caravan.Faction)
            && pawn.IsFreeNonSlaveColonist && pawn.GetCaravan() == trader.Caravan
            && trader.Caravan.PawnsListForReading.Contains(pawn)
            && pawn.royalty != null && !StatDefOf.TradePriceImprovement.Worker.IsDisabledFor(pawn)
            && pawn.CanTradeWith(trader.Faction, trader.TraderKind).Accepted;

        internal static void ChooseRecipient(SettlementServiceDef def, ServiceRequestSession visit)
        {
            var trader = new RoyalTributeTrader(def, visit.settlement, visit.caravan, visit.channel);
            if (ReportOpeningBlock(trader)) return;

            var options = trader.EligibleRecipients()
                .OrderBy(pawn => pawn.LabelShortCap.ToString())
                .Select(pawn => new FloatMenuOption(pawn.LabelShortCap, () => OpenTrade(def, visit, pawn)))
                .ToList();
            Find.WindowStack.Add(new FloatMenu(options, "SettlementServices.RoyalTribute.ChooseRecipient".Translate()));
        }

        private static void OpenTrade(SettlementServiceDef def, ServiceRequestSession visit, Pawn recipient)
        {
            var trader = new RoyalTributeTrader(def, visit.settlement, visit.caravan, visit.channel, recipient);
            if (!ReportOpeningBlock(trader))
                Dialog_RoyalTribute.Open(trader);
        }

        private static bool ReportOpeningBlock(RoyalTributeTrader trader)
        {
            string reason = Find.WindowStack.WindowOfType<Dialog_Trade>() != null
                ? TradeAlreadyOpenKey
                : trader.GetOfferBlock(out _);
            if (reason == null) return false;
            ShowBlock(trader, reason);
            return true;
        }

        internal static void ShowBlock(RoyalTributeTrader trader, string reason) =>
            Messages.Message(ServiceErrorFormatting.Format(reason, trader.ServiceDef, trader.Settlement),
                MessageTypeDefOf.RejectInput, historical: false);
    }
}
