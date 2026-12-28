using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Settlement_Services.Domain;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Workers;

namespace Settlement_Services.Framework.Payment
{
    public class CaravanSilverPaymentProvider : IServicePaymentProvider
    {
        public static readonly CaravanSilverPaymentProvider Instance = new CaravanSilverPaymentProvider();

        private static Caravan ResolveCaravan(SettlementServiceRequest request) => request.negotiator?.GetCaravan();

        private static IEnumerable<Thing> CaravanSilver(Caravan caravan) =>
            caravan == null ? Enumerable.Empty<Thing>() : CaravanInventoryUtility.AllInventoryItems(caravan).Where(t => t.def == ThingDefOf.Silver);

        public bool HasEnough(int amount, SettlementServiceRequest request) =>
            AvailableSilver(ResolveCaravan(request)) >= amount;

        internal static int AvailableSilver(Caravan caravan) =>
            (int)Math.Min(int.MaxValue, CaravanSilver(caravan).Sum(t => (long)t.stackCount));

        public bool TryDebit(int amount, SettlementServiceRequest request, out string errorKey) =>
            TryDebitCaravan(ResolveCaravan(request), amount, out errorKey);

        internal static bool TryDebitCaravan(Caravan caravan, int amount, out string errorKey)
        {
            if (caravan == null || AvailableSilver(caravan) < amount)
            {
                errorKey = "SettlementServices.Error.InsufficientCaravanSilver";
                return false;
            }

            int remaining = amount;
            foreach (Thing thing in CaravanSilver(caravan).ToList())
            {
                if (remaining <= 0) break;
                int take = Math.Min(remaining, thing.stackCount);
                thing.SplitOff(take).Destroy();
                remaining -= take;
            }

            errorKey = null;
            return true;
        }

        public void Refund(int amount, ServiceJobContext ctx) => Refund(amount, ctx.Job.requesterCaravanId, ctx.Domain);

        internal void Refund(int amount, int caravanId, SettlementServicesWorldComponent domain)
        {
            Caravan caravan = Find.WorldObjects.Caravans.FirstOrDefault(c => c.ID == caravanId);
            if (caravan == null)
            {
                if (!HomeColonySilverPaymentProvider.Instance.TryPlaceRefund(amount)) domain.QueuePendingHomeSilverRefund(amount);
                return;
            }

            RefundToCaravan(caravan, amount);
        }

        internal static void RefundToCaravan(Caravan caravan, int amount)
        {
            while (amount > 0)
            {
                Thing silver = ThingMaker.MakeThing(ThingDefOf.Silver);
                int count = Math.Min(amount, ThingDefOf.Silver.stackLimit);
                silver.stackCount = count;
                CaravanInventoryUtility.GiveThing(caravan, silver);
                amount -= count;
            }
        }

    }
}
