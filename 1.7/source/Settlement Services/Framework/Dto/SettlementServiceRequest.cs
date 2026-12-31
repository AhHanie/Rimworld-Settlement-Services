using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Settlement_Services.Domain;
using Settlement_Services.Framework.Delivery;
using Settlement_Services.Services.Warcasket;

namespace Settlement_Services.Framework.Dto
{
    public class SettlementServiceRequest
    {
        public RequestChannel channel;
        public Settlement settlement;
        public List<ServiceTargetSelection> targets = new List<ServiceTargetSelection>();
        public List<Pawn> stableAnimals = new List<Pawn>();
        public int quantity = 1;
        public List<ThingDefCountClass> playerSuppliedInputs = new List<ThingDefCountClass>();

        public string selectedTierKey;

        public List<string> selectedOptionKeys = new List<string>();
        internal WarcasketColors? warcasketColors;

        public List<ServiceTargetOptionSelection> targetOptionSelections = new List<ServiceTargetOptionSelection>();

        public List<CraftingCommissionLine> craftingCommissionLines = new List<CraftingCommissionLine>();

        public int craftingCrafterCount = 1;

        public List<BuildingCommissionLine> buildingCommissionLines = new List<BuildingCommissionLine>();

        public List<MarketCartLine> marketCartLines = new List<MarketCartLine>();

        public Pawn negotiator;

        public int bookingTick = -1;

        public ServicePodDeliverySelection podDelivery;

        public ServiceTargetSelection target
        {
            get => targets.Count > 0 ? targets[0] : ServiceTargetSelection.None;
            set
            {
                targets.Clear();
                if (value != null && value.kind != TargetKind.None) targets.Add(value);
            }
        }

        public int TargetCount => targets.Count;

        public int UnitCount => targets.Count > 0 ? targets.Count : Mathf.Max(1, quantity);

        public List<string> OptionKeysForTarget(int targetIndex)
        {
            ServiceTargetOptionSelection match = targetOptionSelections?.Find(s => s.targetIndex == targetIndex);
            return match != null ? match.optionKeys : selectedOptionKeys;
        }

        public SettlementServiceRequest ForTarget(ServiceTargetSelection single) => new SettlementServiceRequest
        {
            channel = channel,
            settlement = settlement,
            targets = new List<ServiceTargetSelection> { single },
            quantity = 1,
            playerSuppliedInputs = playerSuppliedInputs,
            selectedTierKey = selectedTierKey,
            selectedOptionKeys = selectedOptionKeys,
            warcasketColors = warcasketColors,
            craftingCommissionLines = CloneLines(craftingCommissionLines),
            craftingCrafterCount = craftingCrafterCount,
            buildingCommissionLines = CloneLines(buildingCommissionLines),
            marketCartLines = CloneLines(marketCartLines),
            negotiator = negotiator,
            bookingTick = bookingTick,
        };

        public SettlementServiceRequest ForTarget(ServiceTargetSelection target, int targetIndex) => new SettlementServiceRequest
        {
            channel = channel,
            settlement = settlement,
            targets = new List<ServiceTargetSelection> { target },
            quantity = 1,
            playerSuppliedInputs = playerSuppliedInputs,
            selectedTierKey = selectedTierKey,
            selectedOptionKeys = new List<string>(OptionKeysForTarget(targetIndex)),
            warcasketColors = warcasketColors,
            craftingCommissionLines = CloneLines(craftingCommissionLines),
            craftingCrafterCount = craftingCrafterCount,
            buildingCommissionLines = CloneLines(buildingCommissionLines),
            marketCartLines = CloneLines(marketCartLines),
            negotiator = negotiator,
            bookingTick = bookingTick,
        };

        public SettlementServiceRequest ForIteration() => new SettlementServiceRequest
        {
            channel = channel,
            settlement = settlement,
            targets = new List<ServiceTargetSelection>(),
            quantity = 1,
            playerSuppliedInputs = playerSuppliedInputs,
            selectedTierKey = selectedTierKey,
            selectedOptionKeys = selectedOptionKeys,
            warcasketColors = warcasketColors,
            craftingCommissionLines = CloneLines(craftingCommissionLines),
            craftingCrafterCount = craftingCrafterCount,
            buildingCommissionLines = CloneLines(buildingCommissionLines),
            marketCartLines = CloneLines(marketCartLines),
            negotiator = negotiator,
            bookingTick = bookingTick,
        };

        public SettlementServiceRequest Clone() => new SettlementServiceRequest
        {
            channel = channel,
            settlement = settlement,
            targets = new List<ServiceTargetSelection>(targets),
            stableAnimals = stableAnimals == null ? new List<Pawn>() : new List<Pawn>(stableAnimals),
            quantity = quantity,
            playerSuppliedInputs = new List<ThingDefCountClass>(playerSuppliedInputs),
            selectedTierKey = selectedTierKey,
            selectedOptionKeys = new List<string>(selectedOptionKeys),
            warcasketColors = warcasketColors,
            targetOptionSelections = targetOptionSelections?.Select(s => s.Clone()).ToList() ?? new List<ServiceTargetOptionSelection>(),
            craftingCommissionLines = CloneLines(craftingCommissionLines),
            craftingCrafterCount = craftingCrafterCount,
            buildingCommissionLines = CloneLines(buildingCommissionLines),
            marketCartLines = CloneLines(marketCartLines),
            negotiator = negotiator,
            bookingTick = bookingTick,
            podDelivery = podDelivery?.Clone(),
        };

        private static List<CraftingCommissionLine> CloneLines(List<CraftingCommissionLine> source) =>
            source?.Select(l => l.Clone()).ToList() ?? new List<CraftingCommissionLine>();

        private static List<BuildingCommissionLine> CloneLines(List<BuildingCommissionLine> source) =>
            source?.Select(l => l.Clone()).ToList() ?? new List<BuildingCommissionLine>();

        private static List<MarketCartLine> CloneLines(List<MarketCartLine> source) =>
            source?.Select(l => l.Clone()).ToList() ?? new List<MarketCartLine>();
    }
}
