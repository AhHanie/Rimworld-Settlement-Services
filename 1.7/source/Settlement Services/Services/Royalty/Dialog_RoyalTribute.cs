using System;
using RimWorld;
using UnityEngine;
using Verse;

namespace Settlement_Services.Services.Royalty
{
    internal sealed class Dialog_RoyalTribute : Dialog_Trade
    {
        private readonly RoyalTributeTrader trader;
        private bool drawing;

        private Dialog_RoyalTribute(RoyalTributeTrader trader) : base(trader.Recipient, trader)
        {
            this.trader = trader;
            trader.BindDeal(TradeSession.deal);
        }

        internal static void Open(RoyalTributeTrader trader)
        {
            Dialog_RoyalTribute window = null;
            try
            {
                window = new Dialog_RoyalTribute(trader);
                Find.WindowStack.Add(window);
            }
            catch (Exception error)
            {
                if (window != null)
                    Find.WindowStack.TryRemove(window, doCloseSound: false);
                trader.CloseSession();
                SupportLog.Error($"Could not open the royal tribute trade window: {error}");
                RoyalTributeAccess.ShowBlock(trader, RoyalTributeAccess.OfferChangedKey);
            }
        }

        public override void DoWindowContents(Rect inRect)
        {
            if (!trader.OwnsSession || trader.OfferRejected)
            {
                if (!trader.OfferRejected)
                    RoyalTributeAccess.ShowBlock(trader, RoyalTributeAccess.OfferChangedKey);
                Close(doCloseSound: false);
                return;
            }

            drawing = true;
            try
            {
                base.DoWindowContents(inRect);
            }
            finally
            {
                drawing = false;
                // The native dialog still reads TradeSession later in the draw after accepting or cancelling.
                if (!Find.WindowStack.IsOpen(this)) trader.CloseSession();
            }
        }

        public override void Close(bool doCloseSound = true)
        {
            if (trader.OwnsSession)
                base.Close(doCloseSound);
            else
                Find.WindowStack.TryRemove(this, doCloseSound);
        }

        public override void PostClose()
        {
            base.PostClose();
            if (!drawing) trader.CloseSession();
        }
    }
}
