using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;

namespace Settlement_Services.Services.Royalty
{
    [HarmonyPatch(typeof(TradeDeal), nameof(TradeDeal.TryExecute))]
    internal static class RoyalTributeTradePatch
    {
        // A replaced session must also reject calls made on the old tribute deal.
        private static readonly ConditionalWeakTable<TradeDeal, RoyalTributeTrader> TributeDeals = new();

        internal static void Register(TradeDeal deal, RoyalTributeTrader trader) => TributeDeals.Add(deal, trader);

        [HarmonyPriority(Priority.Last)]
        private static bool Prefix(TradeDeal __instance, ref bool __result, ref bool actuallyTraded, out RoyalTributeOffer __state)
        {
            __state = null;
            if (!TributeDeals.TryGetValue(__instance, out RoyalTributeTrader trader)
                && TradeSession.trader is not RoyalTributeTrader)
                return true;

            trader ??= (RoyalTributeTrader)TradeSession.trader;
            if (trader.TryBegin(__instance, out __state)) return true;

            __result = false;
            actuallyTraded = false;
            return false;
        }

        private static void Finalizer(bool __result, Exception __exception, RoyalTributeOffer __state)
        {
            if (__state != null)
                __state.Trader.End(__state, __result && __exception == null);
        }
    }
}
