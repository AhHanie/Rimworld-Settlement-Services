using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Domain;
using Settlement_Services.Framework.Defs;
using Verse;

namespace Settlement_Services.Services.Royalty
{
    internal sealed class RoyalTributeTrader : ITrader
    {
        private const string NoRecipientKey = "SettlementServices.RoyalTribute.Error.NoRecipient";
        private const string RecipientUnavailableKey = "SettlementServices.RoyalTribute.Error.RecipientUnavailable";
        private const string NoTributeKey = "SettlementServices.RoyalTribute.Error.NoTribute";
        private const string CargoTransferKey = "SettlementServices.RoyalTribute.Error.CargoTransfer";

        private TradeDeal deal;
        private RoyalTributeOffer executing;
        private bool completed;

        internal RoyalTributeTrader(SettlementServiceDef serviceDef, Settlement settlement, Caravan caravan,
            RequestChannel channel, Pawn recipient = null)
        {
            ServiceDef = serviceDef;
            Settlement = settlement;
            Caravan = caravan;
            Channel = channel;
            Recipient = recipient;
            Faction = settlement?.Faction;
            TraderKind = DefDatabase<TraderKindDef>.GetNamedSilentFail("Empire_Caravan_TributeCollector");
        }

        internal SettlementServiceDef ServiceDef { get; }
        internal Settlement Settlement { get; }
        internal Caravan Caravan { get; }
        internal RequestChannel Channel { get; }
        internal Pawn Recipient { get; }
        internal bool OfferRejected { get; private set; }

        internal bool OwnsSession => ReferenceEquals(TradeSession.trader, this)
            && deal != null && ReferenceEquals(TradeSession.deal, deal)
            && TradeSession.playerNegotiator == Recipient && !TradeSession.giftMode;

        public Faction Faction { get; }
        public TraderKindDef TraderKind { get; }
        public TradeCurrency TradeCurrency => TradeCurrency.Favor;
        public IEnumerable<Thing> Goods => Enumerable.Empty<Thing>();
        public string TraderName => "SettlementTrader".Translate(Settlement.LabelCap, Faction.Name);
        public int RandomPriceFactorSeed => Settlement.RandomPriceFactorSeed;
        public float TradePriceImprovementOffsetForPlayer => 0f;
        public bool CanTradeNow => TraderKind != null;

        internal void BindDeal(TradeDeal tradeDeal)
        {
            deal = tradeDeal;
            RoyalTributeTradePatch.Register(tradeDeal, this);
        }

        internal void CloseSession()
        {
            if (!ReferenceEquals(TradeSession.trader, this)) return;
            TradeSession.Close();
            TradeSession.deal = null;
            TradeSession.playerNegotiator = null;
            TradeSession.giftMode = false;
        }

        internal IEnumerable<Pawn> EligibleRecipients() =>
            Caravan.PawnsListForReading.Where(pawn => RoyalTributeAccess.IsEligibleRecipient(pawn, this));

        internal string GetOfferBlock(out List<Thing> cargo)
        {
            cargo = null;
            string reason = RoyalTributeAccess.GetVisitBlock(this);
            if (reason != null) return reason;
            if (Recipient == null)
            {
                if (!EligibleRecipients().Any()) return NoRecipientKey;
            }
            else if (!RoyalTributeAccess.IsEligibleRecipient(Recipient, this))
                return RecipientUnavailableKey;

            cargo = SnapshotCargo();
            return cargo.Count == 0 ? NoTributeKey : null;
        }

        public IEnumerable<Thing> ColonyThingsWillingToBuy(Pawn playerNegotiator) =>
            playerNegotiator == Recipient ? SnapshotCargo() : Enumerable.Empty<Thing>();

        private List<Thing> SnapshotCargo()
        {
            // The game reuses its inventory list, including during sellability checks from other mods.
            List<Thing> cargo = CaravanInventoryUtility.AllInventoryItems(Caravan).ToList();
            cargo.AddRange(Caravan.PawnsListForReading);
            cargo.RemoveAll(thing => !IsEligibleCargo(thing));
            return cargo;
        }

        private bool IsEligibleCargo(Thing thing) =>
            thing != null && !thing.Destroyed && thing.stackCount > 0
            && (thing is Pawn pawn
                ? pawn.stackCount == 1 && pawn.RaceProps.Humanlike && !pawn.Dead && pawn.IsPrisonerOfColony
                    && !pawn.IsSlave && !Caravan.IsOwner(pawn) && pawn.holdingOwner == Caravan.pawns
                    && Caravan.pawns.Contains(pawn) && pawn.GetCaravan() == Caravan
                : thing.def == ThingDefOf.Gold && IsCaravanGoldStack(thing))
            && TraderKind.WillTrade(thing.def) && TradeUtility.PlayerSellableNow(thing, this);

        private bool IsCaravanGoldStack(Thing thing) =>
            thing.ParentHolder is Pawn_InventoryTracker inventory && thing.holdingOwner == inventory.innerContainer
            && inventory.innerContainer.Contains(thing) && inventory.pawn.GetCaravan() == Caravan
            && Caravan.PawnsListForReading.Contains(inventory.pawn);

        internal bool TryBegin(TradeDeal requestedDeal, out RoyalTributeOffer offer)
        {
            offer = null;
            if (executing != null || OfferRejected || completed) return false;
            if (!OwnsSession || !ReferenceEquals(requestedDeal, deal))
                return RejectOffer(RoyalTributeAccess.OfferChangedKey);

            offer = executing = new RoyalTributeOffer(this);
            string error = GetOfferBlock(out List<Thing> cargo);
            if (error != null) return RejectOffer(error);

            if (!offer.ReadSelections(deal, cargo))
                return RejectOffer(RoyalTributeAccess.OfferChangedKey);

            if (!offer.StagePrisonerCargo())
                return RejectOffer(CargoTransferKey);

            return OwnsSession || RejectOffer(RoyalTributeAccess.OfferChangedKey);
        }

        internal void End(RoyalTributeOffer offer, bool succeeded)
        {
            try
            {
                if (!offer.TransferStarted)
                    offer.RestorePrisonerCargo();
                completed = succeeded || offer.TransferStarted;
            }
            finally
            {
                executing = null;
            }
        }

        private bool RejectOffer(string error)
        {
            OfferRejected = true;
            RoyalTributeAccess.ShowBlock(this, error);
            return false;
        }

        public void GiveSoldThingToTrader(Thing toGive, int countToGive, Pawn playerNegotiator)
        {
            if (!OwnsSession || playerNegotiator != Recipient || executing == null
                || !IsEligibleCargo(toGive) || toGive.stackCount < countToGive
                || !executing.BeginTransfer(toGive, countToGive))
                throw new InvalidOperationException("Tribute trade attempted an unvalidated transfer.");

            // Splitting the full stack detaches it from its current owner before PreTraded.
            Thing tribute = toGive.SplitOff(countToGive);
            tribute.PreTraded(TradeAction.PlayerSells, playerNegotiator, this);
            if (tribute is Pawn pawn)
            {
                if (!pawn.IsWorldPawn())
                    Find.WorldPawns.PassToWorld(pawn);
            }
            else
            {
                tribute.Destroy();
            }
        }

        public void GiveSoldThingToPlayer(Thing toGive, int countToGive, Pawn playerNegotiator) =>
            throw new InvalidOperationException("Tribute trade cannot give items to the caravan.");
    }
}
