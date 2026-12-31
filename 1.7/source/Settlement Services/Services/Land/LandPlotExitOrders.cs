using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Settlement_Services.Framework.Compat.IsoRimProjectZ;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Settlement_Services.Services.Land
{
    internal static class LandPlotExitOrders
    {
        private const string PackageId = "Timuttie.JustLeaveAlready.fork.mitasamodel";
        private const string HarmonyId = "sk.settlementservices.land.exit";
        internal const string NoPath = LandPlotService.Key + "ExitNoPath";
        internal static bool Ready { get; private set; }
        internal static TerrainDef FillTerrain { get; private set; }
        private static JobDef exitJob;

        internal static void Install()
        {
            if (!JustLeaveAlreadyLoaded()) return;

            try
            {
                FillTerrain = DefDatabase<TerrainDef>.GetNamedSilentFail("SettlementServices_LandExitFill");
                exitJob = DefDatabase<JobDef>.GetNamedSilentFail("SettlementServices_LeaveLandOnFoot");
                if (FillTerrain == null || exitJob?.driverClass != typeof(JobDriver_LeaveSettlementLand))
                    throw new InvalidOperationException("Settlement land exit definitions are unavailable.");

                var harmony = new Harmony(HarmonyId);
                var action = AccessTools.Method(typeof(FloatMenuOptionProvider_DraftedMove),
                    nameof(FloatMenuOptionProvider_DraftedMove.PawnGotoAction),
                    new[] { typeof(IntVec3), typeof(Pawn), typeof(IntVec3) })
                    ?? throw new MissingMethodException("FloatMenuOptionProvider_DraftedMove.PawnGotoAction");
                var menuOption = AccessTools.Method(typeof(FloatMenuOptionProvider_DraftedMove), "GetSingleOption",
                    new[] { typeof(FloatMenuContext) })
                    ?? throw new MissingMethodException("FloatMenuOptionProvider_DraftedMove.GetSingleOption");
                harmony.Patch(action, prefix: new HarmonyMethod(typeof(LandPlotExitOrders), nameof(InterceptGoto)));
                harmony.Patch(menuOption, postfix: new HarmonyMethod(typeof(LandPlotExitOrders), nameof(OfferExitOnCurrentCell)));
                Ready = true;
                SupportLog.Info("Enabled Just Leave Already compatibility for settlement land.");
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Could not enable Just Leave Already compatibility for settlement land: {ex}");
            }
        }

        internal static bool JustLeaveAlreadyLoaded() =>
            ModsConfig.IsActive(PackageId) && LoadedModManager.RunningModsListForReading.Any(mod =>
                string.Equals(mod.PackageIdPlayerFacing, PackageId, StringComparison.OrdinalIgnoreCase)
                && mod.assemblies.loadedAssemblies.Any(assembly => assembly.GetName().Name == "LeaveTheMap"));

        internal static bool TryGetPassage(Map map, out CellRect passage)
        {
            passage = default;
            if (!Ready || SettlementLandMapParent.For(map) is not { } parent
                || !parent.TryGetArrivalLayout(map, out LandPlotLayout layout) || !layout.HasPassage) return false;
            passage = layout.Passage;
            return true;
        }

        // Vehicle Framework's vehicles are PassThroughOnly, even in their own exit footprint.
        internal static bool IsExitCell(Map map, CellRect passage, IntVec3 cell, Pawn ignoreOccupant = null) => passage.Contains(cell)
            && cell.InBounds(map) && cell.GetTerrain(map).passability == Traversability.Standable
            && !cell.Fogged(map)
            && (ignoreOccupant == null ? cell.Standable(map) : cell.GetThingList(map).All(thing =>
                thing == ignoreOccupant || thing.def.passability == Traversability.Standable));

        internal static bool IsExitCell(Map map, IntVec3 cell) =>
            TryGetPassage(map, out CellRect passage) && IsExitCell(map, passage, cell);

        private static bool InterceptGoto(IntVec3 clickCell, Pawn pawn, IntVec3 gotoLoc)
        {
            Map map = pawn.Map;
            if (!TryGetPassage(map, out CellRect passage) || !IsExitCell(map, passage, clickCell)) return true;
            OrderExit(pawn, map, passage, clickCell, gotoLoc);
            return false;
        }

        private static void OfferExitOnCurrentCell(FloatMenuContext context, ref FloatMenuOption __result)
        {
            if (__result != null || context.IsMultiselect || context.FirstSelectedPawn is not { } pawn
                || pawn.Position != context.ClickedCell || !IsExitCell(context.map, context.ClickedCell)) return;

            string blocked = LandPlotTravel.ExitPawnBlock(pawn, context.map);
            IntVec3 cell = context.ClickedCell;
            __result = new FloatMenuOption(blocked == null ? (LandPlotService.Key + "ExitOnFoot").Translate() : blocked.Translate(),
                blocked == null ? () => FloatMenuOptionProvider_DraftedMove.PawnGotoAction(cell, pawn, cell) : null,
                MenuOptionPriority.GoHere);
        }

        private static void OrderExit(Pawn pawn, Map map, CellRect passage, IntVec3 clicked, IntVec3 resolved)
        {
            string blocked = LandPlotTravel.ExitPawnBlock(pawn, map);
            if (blocked != null)
            {
                LandPlotService.Reject(blocked);
                return;
            }

            IntVec3 target = CanUse(resolved) ? resolved : passage.Cells
                .OrderBy(cell => cell.DistanceToSquared(clicked)).FirstOrDefault(CanUse, IntVec3.Invalid);
            if (!target.IsValid || !pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(exitJob, target), JobTag.Misc))
            {
                LandPlotService.Reject(NoPath);
                return;
            }
            FleckMaker.Static(target, map, FleckDefOf.FeedbackGoto);

            bool CanUse(IntVec3 cell) => IsExitCell(map, passage, cell) && pawn.CanReserve(cell)
                && pawn.CanReach(cell, PathEndMode.OnCell, Danger.Deadly);
        }
    }

    [StaticConstructorOnStartup]
    public sealed class LandPlotExitOverlay(Map map) : MapComponent(map)
    {
        private static Material material;

        public override void MapComponentDraw()
        {
            if (ProjectZAdapter.ViewedFloor != 0 || Find.ScreenshotModeHandler.Active
                || !LandPlotExitOrders.TryGetPassage(map, out CellRect passage)) return;
            if (material == null)
            {
                material = SolidColorMaterials.NewSolidColorMaterial(new Color(0.35f, 1f, 0.35f, 0.22f), ShaderDatabase.SolidColor);
                material.renderQueue = 3690;
            }
            var offset = new Vector3(0f, AltitudeLayer.MapDataOverlay.AltitudeFor(), 0f);
            foreach (IntVec3 cell in passage)
                if (LandPlotExitOrders.IsExitCell(map, passage, cell))
                    GenDraw.DrawCellRect(CellRect.SingleCell(cell), offset, material);
        }
    }

    public sealed class JobDriver_LeaveSettlementLand : JobDriver
    {
        public override bool TryMakePreToilReservations(bool errorOnFailed) => LandPlotExitOrders.IsExitCell(pawn.Map, TargetA.Cell)
            && pawn.CanReserve(TargetA) && pawn.Reserve(TargetA, job, errorOnFailed: errorOnFailed);

        protected override IEnumerable<Toil> MakeNewToils()
        {
            this.FailOn(() => !pawn.Spawned || !pawn.Drafted || !LandPlotExitOrders.IsExitCell(pawn.Map, TargetA.Cell));
            yield return Toils_Goto.GotoCell(TargetIndex.A, PathEndMode.OnCell);
            yield return Toils_General.Do(() =>
            {
                string blocked = LandPlotTravel.LeaveOnFoot(pawn, Map, TargetA.Cell);
                if (blocked == null) return;
                LandPlotService.Reject(blocked);
                EndJobWith(JobCondition.Incompletable);
            });
        }
    }
}
