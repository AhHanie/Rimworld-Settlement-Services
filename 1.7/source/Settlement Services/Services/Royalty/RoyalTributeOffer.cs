using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Settlement_Services.Services.Royalty
{
    internal sealed class RoyalTributeOffer
    {
        private readonly Dictionary<Thing, int> outgoing = new Dictionary<Thing, int>(ReferenceEqualityComparer.Instance);
        private readonly List<(Thing thing, ThingOwner original, int count)> cargoMoves = new();

        internal RoyalTributeOffer(RoyalTributeTrader trader) => Trader = trader;

        internal RoyalTributeTrader Trader { get; }
        internal bool TransferStarted { get; private set; }

        internal bool ReadSelections(TradeDeal deal, List<Thing> eligibleCargo)
        {
            var liveCargo = new HashSet<Thing>(eligibleCargo, ReferenceEqualityComparer.Instance);
            bool foundFavor = false;
            foreach (Tradeable row in deal.AllTradeables)
            {
                if (row.IsFavor)
                {
                    if (foundFavor || row.GetType() != typeof(Tradeable_RoyalFavor)
                        || row.thingsColony.Count != 0 || row.thingsTrader.Count != 0
                        || row.ActionToDo == TradeAction.PlayerSells)
                        return false;
                    foundFavor = true;
                    continue;
                }

                // Vanilla inserts an empty silver stack when the tribute trader has no goods.
                if (row.thingsTrader.Any(thing => thing == null || thing.def != ThingDefOf.Silver || thing.stackCount != 0))
                    return false;
                if (row.ActionToDo == TradeAction.None) continue;
                if (row.ActionToDo != TradeAction.PlayerSells || row.IsCurrency)
                    return false;

                int remaining = row.CountToTransferToDestination;
                // Gold uses TransferNoSplit in row order. A pawn row transfers one per entry.
                foreach (Thing thing in row.thingsColony)
                {
                    if (!liveCargo.Contains(thing) || (thing is Pawn) != (row is Tradeable_Pawn))
                        return false;
                    int count = System.Math.Min(remaining, thing.stackCount);
                    if (!outgoing.TryAdd(thing, count)) return false;
                    remaining -= count;
                    if (remaining == 0) break;
                }
                if (remaining != 0) return false;
            }
            return foundFavor;
        }

        internal bool StagePrisonerCargo()
        {
            var prisoners = outgoing.Keys.OfType<Pawn>().ToHashSet<Pawn>(ReferenceEqualityComparer.Instance);
            if (prisoners.Count == 0) return true;
            List<Pawn> staying = Trader.Caravan.PawnsListForReading
                .Where(pawn => !prisoners.Contains(pawn) && !pawn.Destroyed && !pawn.Dead
                    && pawn.GetCaravan() == Trader.Caravan && pawn.inventory?.innerContainer != null)
                .ToList();

            foreach (Pawn prisoner in prisoners)
            {
                ThingOwner inventory = prisoner.inventory?.innerContainer;
                if (inventory == null) continue;
                foreach (Thing cargo in inventory.ToList())
                {
                    List<Pawn> candidates = staying
                        .Where(pawn => pawn.inventory.innerContainer.CanAcceptAnyOf(cargo, canMergeWithExistingStacks: false))
                        .ToList();
                    ThingOwner target = CaravanInventoryUtility
                        .FindPawnToMoveInventoryTo(cargo, candidates, null, prisoner)?.inventory.innerContainer;
                    int count = cargo.stackCount;
                    if (target == null || count <= 0) return false;

                    // Keep the original stack object so any selected gold still matches the trade row.
                    cargoMoves.Add((cargo, inventory, count));
                    if (inventory.TryTransferToContainer(cargo, target, count, out Thing moved, canMergeWithExistingStacks: false) != count
                        || moved != cargo || cargo.holdingOwner != target)
                        return false;
                }
            }
            return true;
        }

        internal void RestorePrisonerCargo()
        {
            for (int i = cargoMoves.Count - 1; i >= 0; i--)
            {
                var (thing, original, count) = cargoMoves[i];
                ThingOwner current = thing.holdingOwner;
                if (current == original) continue;
                bool restored = current == null
                    ? original.TryAdd(thing, canMergeWithExistingStacks: false)
                    : current.TryTransferToContainer(thing, original, count, canMergeWithExistingStacks: false) == count;
                if (!restored || thing.holdingOwner != original || thing.stackCount != count)
                    SupportLog.Error($"Could not restore tribute cargo {thing} to its original inventory.");
            }
            if (cargoMoves.Count > 0)
                Trader.Caravan.RecacheInventory();
        }

        internal bool BeginTransfer(Thing thing, int count)
        {
            if (!outgoing.TryGetValue(thing, out int expected) || count != expected) return false;
            outgoing.Remove(thing);
            TransferStarted = true;
            return true;
        }
    }
}
