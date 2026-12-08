using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Settlement_Services.Domain;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework.Custody;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Stabling;

namespace Settlement_Services.UI
{
    internal static class StableBookingUi
    {
        internal static void DrawSelection(Listing_Standard listing, ServiceRequestSession session)
        {
            if (session.channel != RequestChannel.InPerson || !session.def.Worker.RequiresTargetCustody || session.targets.Count == 0) return;
            List<Pawn> candidates = StableDeparture.Candidates(session.caravan, session.settlement, session.targets);
            session.stableAnimals.RemoveWhere(session.targets.Contains);
            if (candidates.Count == 0 && session.stableAnimals.Count == 0) return;

            listing.GapLine();
            listing.Label("SettlementServices.Stabling.Title".Translate());
            List<Pawn> departing = session.targets.OfType<Pawn>().Concat(session.stableAnimals).ToList();
            List<Pawn> required = StableDeparture.RequiredAnimals(session.caravan, session.settlement, session.targets, departing);
            if (required.Count > 0)
            {
                listing.Label("SettlementServices.Stabling.RemainingAnimals".Translate(Names(required)));
                if (listing.ButtonText("SettlementServices.Stabling.StableAll".Translate()))
                    session.stableAnimals.UnionWith(required);
            }

            foreach (Pawn animal in candidates.Concat(session.stableAnimals).Distinct().ToList())
            {
                bool selected = session.stableAnimals.Contains(animal);
                string label = candidates.Contains(animal) ? animal.LabelCap : "SettlementServices.Stabling.UnavailableAnimal".Translate(animal.LabelCap);
                listing.CheckboxLabeled(label, ref selected);
                if (selected) session.stableAnimals.Add(animal);
                else session.stableAnimals.Remove(animal);
            }

            if (session.stableAnimals.Count > 0)
            {
                var leaving = new HashSet<Pawn>(session.targets.OfType<Pawn>().Concat(session.stableAnimals));
                var remaining = session.caravan.PawnsListForReading.Where(p => !leaving.Contains(p)).ToList();
                if (remaining.Count > 0)
                {
                    float capacity = CollectionsMassCalculator.Capacity(remaining);
                    float mass = session.caravan.MassUsage - session.stableAnimals.Sum(MassUtility.GearAndInventoryMass);
                    foreach (Pawn pawn in session.targets.OfType<Pawn>())
                    {
                        var inventory = pawn.inventory?.innerContainer;
                        float inventoryMass = inventory?.InnerListForReading
                            .Where(thing => !CustodyCargoPolicy.ShouldRetainWithPawn(thing, pawn))
                            .Sum(thing => thing.GetStatValue(StatDefOf.Mass) * thing.stackCount) ?? 0;
                        mass -= MassUtility.GearAndInventoryMass(pawn) - inventoryMass;
                    }
                    listing.Label("SettlementServices.Stabling.DepartureCapacity".Translate(mass.ToString("0.#"), capacity.ToString("0.#")));
                    if (mass > capacity) listing.Label("SettlementServices.Stabling.Overburdened".Translate());
                }
            }
        }

        internal static string Names(IEnumerable<Pawn> animals) => string.Join(", ", animals.Select(p => p.LabelShortCap));

        internal static string QuoteDetails(SettlementServiceQuote quote)
        {
            StableFeedQuote stable = quote.Stabling;
            string feed = stable.Feed.Count > 0
                ? string.Join(", ", stable.Feed.Select(item => "SettlementServices.Stabling.FeedStack".Translate(item.count, item.thingDef.LabelCap)))
                : "SettlementServices.Stabling.NoFeed".Translate();
            return "SettlementServices.Stabling.QuoteDetails".Translate(Names(stable.Animals), stable.DailyNutrition.ToString("0.###"),
                quote.expectedDurationTicks.ToStringTicksToPeriod(), feed);
        }

        internal static void ConfirmThen(SettlementServiceQuote quote, bool barter, Action accept)
        {
            if (quote.Stabling == null)
            {
                accept();
                return;
            }
            string payment = barter
                ? "SettlementServices.Stabling.ConfirmBarter".Translate(quote.BaseCost, quote.stableFeedPrepayment)
                : "SettlementServices.Stabling.ConfirmSilver".Translate(quote.stableFeedPrepayment, quote.totalCost);
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(QuoteDetails(quote) + "\n\n" + payment, accept));
        }

        internal static string PickupCapacity(Caravan caravan, IEnumerable<Pawn> animals)
        {
            var joined = caravan.PawnsListForReading.Concat(animals).Distinct().ToList();
            float mass = CollectionsMassCalculator.MassUsage(joined, IgnorePawnsInventoryMode.DontIgnore);
            float capacity = CollectionsMassCalculator.Capacity(joined);
            string text = "SettlementServices.Stabling.PickupCapacity".Translate(mass.ToString("0.#"), capacity.ToString("0.#"));
            if (mass > capacity) text += "\n" + "SettlementServices.Stabling.Overburdened".Translate();
            return text;
        }

        internal static void ConfirmPickup(SettlementServicesWorldComponent domain, StableBookingRecord booking, Caravan caravan)
        {
            if (SettlementServicesWorldComponent.StableCollectBlock(booking, caravan) is string block)
            {
                Messages.Message(block.Translate(), MessageTypeDefOf.RejectInput, historical: false);
                return;
            }
            string label = "SettlementServices.Stabling.CollectAnimals".Translate(Names(booking.Animals.InnerListForReading));
            string message = label + "\n\n" + PickupCapacity(caravan, booking.Animals.InnerListForReading);
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(message, () => domain.CollectStableAnimals(booking, caravan)));
        }

        internal static string Status(StableBookingRecord booking)
        {
            if (booking.Recovering) return "SettlementServices.Stabling.StatusRecovery".Translate();
            if (booking.Settled) return "SettlementServices.Stabling.StatusDebt".Translate();
            string status = booking.ReadyForPickup ? "SettlementServices.Stabling.StatusPickup".Translate()
                : "SettlementServices.Stabling.StatusBoarding".Translate();
            if (booking.Shortage) status += " " + "SettlementServices.Stabling.StatusShortage".Translate();
            return status;
        }
    }
}
