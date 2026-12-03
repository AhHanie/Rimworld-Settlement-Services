using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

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
        HashSet<IntVec3> ClaimedCells(Map map, CellRect ground);
        string ResolveEntry(Caravan caravan, PlanetTile anchor, bool exact, out PlanetTile tile);
        string Enter(SettlementLandMapParent parent, Caravan caravan);
        string PrepareVehicleExit(Pawn pawn, Job job);
        string CheckVehicleExitPath(Pawn pawn, Job job, bool restoreRotation, out bool arrived);
        void StopVehicleExit(Pawn pawn, Job job);
        string DepartFromPassage(Pawn pawn, Job job);
        bool CanOpenPacking { get; }
        PlanetTile PackingTile(Dialog_FormCaravan dialog, PlanetTile anchor, PlanetTile footTile);
        string Depart(SettlementLandMapParent parent, Dialog_FormCaravan dialog);
        string Evacuate(SettlementLandMapParent parent);
        Pawn PayoutCarrier(Thing stack, Caravan caravan, List<Pawn> candidates);
        void Recache(Caravan caravan);
    }
}
