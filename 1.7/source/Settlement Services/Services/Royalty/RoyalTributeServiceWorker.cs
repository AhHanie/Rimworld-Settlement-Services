using System.Collections.Generic;
using System.Linq;
using Settlement_Services.Domain;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Workers;
using Settlement_Services.Framework.Workers.Results;

namespace Settlement_Services.Services.Royalty
{
    public sealed class RoyalTributeServiceWorker : SettlementServiceWorker
    {
        private const string DedicatedDialogKey = "SettlementServices.RoyalTribute.Error.DedicatedDialog";

        public override bool RequiresEmpireTradePermit => false;
        public override bool RequiresTargetCustody => false;

        public override ServiceAvailabilityReport CanOffer(SettlementServiceContext ctx)
        {
            var trader = new RoyalTributeTrader(def, ctx.Settlement, ctx.RequestingCaravan, RequestChannel.InPerson);
            string reason = trader.GetOfferBlock(out _);
            return reason == null ? ServiceAvailabilityReport.Available : ServiceAvailabilityReport.Unavailable(reason);
        }

        public override string ValidateUnitRequest(SettlementServiceRequest request) => DedicatedDialogKey;
        public override IEnumerable<ServiceLineItem> BuildQuoteLineItems(SettlementServiceRequest request) =>
            Enumerable.Empty<ServiceLineItem>();
        public override ServiceStartResult Start(ServiceJobContext ctx) => ServiceStartResult.Fail(DedicatedDialogKey);
        public override ServiceCompletionResult Complete(ServiceJobContext ctx) => ServiceCompletionResult.Fail(DedicatedDialogKey);
        public override ServiceCancelResult Cancel(ServiceJobContext ctx, bool playerInitiated) => ServiceCancelResult.Ok();
    }
}
