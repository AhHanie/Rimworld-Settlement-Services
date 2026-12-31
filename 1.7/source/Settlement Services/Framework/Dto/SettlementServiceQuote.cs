using System.Collections.Generic;
using Verse;
using Settlement_Services.Framework.Stabling;
using Settlement_Services.Services.BossSummoning;
using Settlement_Services.Services.Warcasket;

namespace Settlement_Services.Framework.Dto
{
    public class SettlementServiceQuote : IExposable
    {
        public List<ServiceLineItem> lineItems = new List<ServiceLineItem>();
        public int totalCost;
        public string selectedTierKey;
        public int expectedDurationTicks;
        public int unitCount = 1;
        public int unitPrice;
        public int stableFeedPrepayment;
        internal StableFeedQuote Stabling;
        internal BossHuntQuote BossHunt;
        internal WarcasketOrder Warcasket;

        public int podCount;
        public int podDeliveryCost;
        public float podMassBound;
        public int podMaxRange;
        public int podDistance;

        public List<ServiceUnitQuote> perUnitQuotes = new List<ServiceUnitQuote>();

        public List<string> validationErrors = new List<string>();

        public bool IsValid => validationErrors.Count == 0;

        public int BaseCost => totalCost - podDeliveryCost - stableFeedPrepayment;

        public static SettlementServiceQuote Invalid(string errorKey)
        {
            return new SettlementServiceQuote { validationErrors = { errorKey } };
        }

        public void ExposeData()
        {
            Scribe_Collections.Look(ref lineItems, "lineItems", LookMode.Deep);
            Scribe_Values.Look(ref totalCost, "totalCost");
            Scribe_Values.Look(ref selectedTierKey, "selectedTierKey");
            Scribe_Values.Look(ref expectedDurationTicks, "expectedDurationTicks");
            Scribe_Values.Look(ref unitCount, "unitCount", 1);
            Scribe_Values.Look(ref unitPrice, "unitPrice");
            Scribe_Values.Look(ref stableFeedPrepayment, "stableFeedPrepayment");
            Scribe_Deep.Look(ref BossHunt, "bossHunt");
            Scribe_Values.Look(ref podCount, "podCount");
            Scribe_Values.Look(ref podDeliveryCost, "podDeliveryCost");
            Scribe_Values.Look(ref podMassBound, "podMassBound");
            Scribe_Values.Look(ref podMaxRange, "podMaxRange");
            Scribe_Values.Look(ref podDistance, "podDistance");
            Scribe_Collections.Look(ref perUnitQuotes, "perUnitQuotes", LookMode.Deep);
            Scribe_Collections.Look(ref validationErrors, "validationErrors", LookMode.Value);

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (lineItems == null) lineItems = new List<ServiceLineItem>();
                if (perUnitQuotes == null) perUnitQuotes = new List<ServiceUnitQuote>();
                if (validationErrors == null) validationErrors = new List<string>();
            }
        }
    }
}
