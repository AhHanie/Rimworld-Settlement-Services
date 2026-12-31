using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Settlement_Services.Domain;
using Settlement_Services.Domain.Records;
using Settlement_Services.Framework.Dto;
using Settlement_Services.Framework.Workers.Results;

namespace Settlement_Services.Services.Warcasket
{
    internal sealed class WarcasketOrder : IExposable
    {
        public string shell;
        public string helmet;
        public string shoulders;
        public int settlementId;
        public string providerFactionId;
        public int caravanId;
        public int pawnId;
        public int duration;
        public int materialCost;
        public Color color = Color.white;
        private Color? shellColor;
        private Color? helmetColor;
        private Color? shouldersColor;

        internal WarcasketColors Colors => new WarcasketColors(shellColor ?? color, helmetColor ?? color, shouldersColor ?? color);
        public List<ThingDefCountClass> contributed = new List<ThingDefCountClass>();
        public List<ThingDefCountClass> purchased = new List<ThingDefCountClass>();
        public bool committed;

        internal static WarcasketOrder FromQuote(SettlementServiceRequest request, SettlementServiceQuote quote,
            WarcasketPart[] parts, ServiceInputPlan inputs, int materialCost)
        {
            var pawn = (Pawn)request.target.thing;
            WarcasketColors colors = request.warcasketColors ?? WarcasketColors.DefaultFor(pawn);
            return new WarcasketOrder
            {
                shell = parts[0].Def.defName,
                helmet = parts[1].Def.defName,
                shoulders = parts[2].Def.defName,
                settlementId = request.settlement.ID,
                providerFactionId = request.settlement.Faction.GetUniqueLoadID(),
                caravanId = request.negotiator.GetCaravan().ID,
                pawnId = pawn.thingIDNumber,
                duration = quote.expectedDurationTicks,
                materialCost = materialCost,
                shellColor = colors.Shell,
                helmetColor = colors.Helmet,
                shouldersColor = colors.Shoulders,
                contributed = inputs.playerSuppliedConsumed,
                purchased = inputs.stockConsumed,
            };
        }

        internal bool Matches(WarcasketOrder other) => other != null
            && shell == other.shell && helmet == other.helmet && shoulders == other.shoulders
            && settlementId == other.settlementId && providerFactionId == other.providerFactionId
            && caravanId == other.caravanId && pawnId == other.pawnId && duration == other.duration
            && materialCost == other.materialCost && Colors.Equals(other.Colors)
            && SameCounts(contributed, other.contributed) && SameCounts(purchased, other.purchased);

        internal bool MatchesDraft(ServiceJobRecord job, SettlementServiceRequest request) =>
            job.requestChannel == RequestChannel.InPerson && job.settlementWorldObjectId == settlementId
            && job.providerFactionLoadId == providerFactionId && job.requesterCaravanId == caravanId
            && job.Targets.Count == 1 && ReferenceEquals(job.Targets[0]?.liveThing, request.target.thing);

        internal static bool SameCounts(IReadOnlyCollection<ThingDefCountClass> first, IReadOnlyCollection<ThingDefCountClass> second) =>
            first != null && second != null && first.Count == second.Count
            && first.All(item => item?.thingDef != null && item.count > 0
                && second.Count(other => other?.thingDef == item.thingDef && other.count == item.count) == 1);

        public void ExposeData()
        {
            Scribe_Values.Look(ref shell, "shell");
            Scribe_Values.Look(ref helmet, "helmet");
            Scribe_Values.Look(ref shoulders, "shoulders");
            Scribe_Values.Look(ref settlementId, "settlementId");
            Scribe_Values.Look(ref providerFactionId, "providerFactionId");
            Scribe_Values.Look(ref caravanId, "caravanId");
            Scribe_Values.Look(ref pawnId, "pawnId");
            Scribe_Values.Look(ref duration, "duration");
            Scribe_Values.Look(ref materialCost, "materialCost");
            Scribe_Values.Look(ref color, "color", Color.white);
            Scribe_Values.Look(ref shellColor, "shellColor");
            Scribe_Values.Look(ref helmetColor, "helmetColor");
            Scribe_Values.Look(ref shouldersColor, "shouldersColor");
            Scribe_Collections.Look(ref contributed, "contributed", LookMode.Deep);
            Scribe_Collections.Look(ref purchased, "purchased", LookMode.Deep);
            Scribe_Values.Look(ref committed, "committed");
        }
    }
}
