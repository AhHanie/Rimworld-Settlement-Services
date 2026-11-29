using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Settlement_Services.Services.Land
{
    internal interface ILandPlotTransportProvider
    {
        ILandPlotTransport LandPlotTransport { get; }
    }

    internal interface ILandPlotTransport
    {
        bool Handles(Caravan caravan);
        bool IsVehicle(Pawn pawn);
        string VisitorBlock(Caravan caravan);
        IEnumerable<Pawn> Members(Caravan caravan);
        IEnumerable<Pawn> PlotVehicles(Map map);
        IEnumerable<Pawn> Occupants(Pawn vehicle);
        HashSet<IntVec3> ClaimedCells(Map map);
        string ResolveEntry(Caravan caravan, PlanetTile anchor, bool exact, bool bunker, out PlanetTile tile);
        string Enter(SettlementLandMapParent parent, Caravan caravan);
        bool CanOpenPacking { get; }
        PlanetTile PackingTile(Dialog_FormCaravan dialog, PlanetTile anchor, PlanetTile footTile);
        string Depart(SettlementLandMapParent parent, Dialog_FormCaravan dialog);
        string Evacuate(SettlementLandMapParent parent);
        Pawn PayoutCarrier(Thing stack, Caravan caravan, List<Pawn> candidates);
        void Recache(Caravan caravan);
    }
}
