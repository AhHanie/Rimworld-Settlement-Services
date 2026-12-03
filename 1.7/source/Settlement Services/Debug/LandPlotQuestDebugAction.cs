using LudeonTK;
using Verse;
using Settlement_Services.Services.Land;

namespace Settlement_Services.Debug
{
    public static class LandPlotQuestDebugAction
    {
        [DebugAction("Settlement Services", "Land plots: diagnose quest placement", actionType = DebugActionType.Action, allowedGameStates = AllowedGameStates.Playing)]
        private static void DiagnoseQuestPlacement() => LandPlotQuestPlacement.Diagnose(Logger.Message);
    }
}
