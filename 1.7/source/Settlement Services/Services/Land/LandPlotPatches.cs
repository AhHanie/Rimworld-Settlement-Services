using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Domain;
using Settlement_Services.UI;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Settlement_Services.Services.Land
{
    internal static class LandPlotPatches
    {
        private static AccessTools.FieldRef<Dialog_FormCaravan, Map> dialogMap;
        private static AccessTools.FieldRef<Plant, int> leaflessSince;
        private static Func<Dialog_FormCaravan, bool> reformCaravan;
        internal static bool Ready { get; private set; }
        internal static bool CanPack { get; private set; }
        internal const string HarmonyId = "sk.settlementservices.land";

        internal static void Install()
        {
            var harmony = new Harmony(HarmonyId);
            var failures = new List<string>();
            void Patch(Type type, string target, string patch, bool postfix = false, Type[] signature = null)
            {
                try
                {
                    MethodInfo original = AccessTools.Method(type, target, signature)
                        ?? throw new MissingMethodException(type.FullName, target);
                    var method = new HarmonyMethod(typeof(LandPlotPatches), patch);
                    if (patch == nameof(SendDeparture) || patch == nameof(DebugDeparture))
                    {
                        method.priority = Priority.First;
                        method.before = new[] { "SmashPhil.VehicleFramework" };
                    }
                    if (postfix) harmony.Patch(original, postfix: method);
                    else harmony.Patch(original, prefix: method);
                }
                catch (Exception ex)
                {
                    failures.Add(type.Name + "." + target);
                    SupportLog.Error($"Settlement land could not patch {type.Name}.{target}: {ex}");
                }
            }

            Patch(typeof(PlaySettings), nameof(PlaySettings.DoPlaySettingsGlobalControls), nameof(ShowDeparture), true);
            Patch(typeof(Caravan), nameof(Caravan.GetGizmos), nameof(ShowRecovery), true);
            InstallUiInfixes(harmony);
            try
            {
                dialogMap = AccessTools.FieldRefAccess<Dialog_FormCaravan, Map>("map");
                reformCaravan = AccessTools.Method(typeof(Dialog_FormCaravan), "TryReformCaravan")
                    .CreateDelegate<Func<Dialog_FormCaravan, bool>>();
            }
            catch (Exception ex)
            {
                failures.Add("Dialog_FormCaravan");
                SupportLog.Error($"Settlement land could not bind the caravan packing dialog: {ex}");
            }
            Patch(typeof(Dialog_FormCaravan), "get_CurrentTile", nameof(DepartureTile), true);
            Patch(typeof(Dialog_FormCaravan), nameof(Dialog_FormCaravan.PostOpen), nameof(PrepareDeparture));
            Patch(typeof(WorldRoutePlanner), nameof(WorldRoutePlanner.Start), nameof(ChooseRoute),
                signature: new[] { typeof(Dialog_FormCaravan) });
            Patch(typeof(Dialog_FormCaravan), "TryReformCaravan", nameof(CheckDeparture));
            Patch(typeof(Dialog_FormCaravan), "TrySend", nameof(SendDeparture));
            Patch(typeof(Dialog_FormCaravan), "DebugTryFormCaravanInstantly", nameof(DebugDeparture));
            Patch(typeof(CaravanExitMapUtility), nameof(CaravanExitMapUtility.ExitMapAndCreateCaravan), nameof(PreserveCarriedThings),
                signature: new[] { typeof(IEnumerable<Pawn>), typeof(Faction), typeof(PlanetTile), typeof(PlanetTile),
                    typeof(PlanetTile), typeof(bool) });
            CanPack = failures.Count == 0;

            Patch(typeof(Map), nameof(Map.MapPreTick), nameof(MapTick));
            Patch(typeof(Map), nameof(Map.MapPostTick), nameof(MapTick));
            Patch(typeof(Game), nameof(Game.DeinitAndRemoveMap), nameof(AllowMapRemoval));
            Patch(typeof(PocketMapUtility), nameof(PocketMapUtility.DestroyPocketMap), nameof(AllowMapRemoval));
            Patch(typeof(Thing), nameof(Thing.DoTick), nameof(ThingTick));
            Patch(typeof(Plant), nameof(Plant.TickLong), nameof(ThingTick));
            try
            {
                leaflessSince = AccessTools.FieldRefAccess<Plant, int>("madeLeaflessTick");
            }
            catch (Exception ex)
            {
                failures.Add("Plant.madeLeaflessTick");
                SupportLog.Error($"Settlement land could not bind the plant recovery timer: {ex}");
            }
            Patch(typeof(Plant), "get_LeaflessNow", nameof(FreezeLeafless), true);
            Patch(typeof(Pawn), nameof(Pawn.SpawnSetup), nameof(InvalidateSpawn), true);
            Patch(typeof(Pawn), nameof(Pawn.DeSpawn), nameof(InvalidatePawn));
            Patch(typeof(Pawn), nameof(Pawn.Kill), nameof(InvalidatePawn));
            Patch(typeof(ThingOwner), "NotifyAdded", nameof(InvalidateHolder), true);
            Patch(typeof(ThingOwner), "NotifyRemoved", nameof(InvalidateHolder), true);
            Patch(typeof(Storyteller), "get_AllIncidentTargets", nameof(FilterIncidentTargets), true);
            Patch(typeof(IncidentWorker), nameof(IncidentWorker.CanFireNow), nameof(AllowIncident));
            Patch(typeof(IncidentWorker), nameof(IncidentWorker.TryExecute), nameof(AllowIncident));
            Patch(typeof(StorytellerUtility), nameof(StorytellerUtility.DefaultThreatPointsNow), nameof(AllowThreatPoints));
            Patch(typeof(GameCondition), nameof(GameCondition.CanApplyOnMap), nameof(AllowMapEffect));
            Patch(typeof(GameConditionManager), nameof(GameConditionManager.RegisterCondition), nameof(AllowCondition));
            Patch(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.WildAnimalSpawnerTick), nameof(AllowMapField));
            Patch(typeof(WildPlantSpawner), nameof(WildPlantSpawner.WildPlantSpawnerTick), nameof(AllowMapField));
            Patch(typeof(Map), nameof(Map.ConstructComponents), nameof(PrepareClimate));
            Patch(typeof(Map), nameof(Map.FinalizeLoading), nameof(PrepareClimate));
            Patch(typeof(MapTemperature), "get_OutdoorTemp", nameof(OutdoorTemperature), true);
            Patch(typeof(MapTemperature), "get_SeasonalTemp", nameof(SeasonalTemperature), true);
            Patch(typeof(GenLocalDate), "LocationForDate", nameof(ThingLocation), true);
            LandPlotEnvironment.InstallTileHooks(harmony, failures);
            Patch(typeof(Scenario), nameof(Scenario.PostMapGenerate), nameof(AllowMapEffect));
            Patch(typeof(MapDrawer), nameof(MapDrawer.Dispose), nameof(DisposeMapDrawer));
            Patch(typeof(PassingShipManager), nameof(PassingShipManager.AddShip), nameof(AllowMapField));
            Patch(typeof(GenGrid), nameof(GenGrid.InNoZoneEdgeArea), nameof(AllowSmallZones), true);
            Patch(typeof(GenConstruct), nameof(GenConstruct.CanPlaceBlueprintAt_NewTemp), nameof(CheckBlueprint));
            Patch(typeof(GenConstruct), nameof(GenConstruct.CanConstruct), nameof(AllowConstruction),
                signature: new[] { typeof(Thing), typeof(Pawn), typeof(bool), typeof(bool), typeof(JobDef) });
            Patch(typeof(JobDriver), nameof(JobDriver.DriverTick), nameof(CheckConstructionJob));
            Patch(typeof(JobDriver), nameof(JobDriver.DriverTickInterval), nameof(CheckConstructionJob));
            foreach (Type type in new[] { typeof(Designator_ZoneAdd), typeof(Designator_AreaBuildRoof),
                typeof(Designator_AreaNoRoof), typeof(Designator_RemoveFloor), typeof(Designator_Smooth) })
                Patch(type, nameof(Designator.CanDesignateCell), nameof(CheckDesignation));
            foreach (Type type in new[] { typeof(Designator_PaintFloor), typeof(Designator_RemoveFloorPaint) })
                Patch(type, nameof(Designator.CanDesignateCell), nameof(CheckPassageCellDesignation));
            foreach (Type type in new[] { typeof(Designator_Mine), typeof(Designator_MineVein), typeof(Designator_Deconstruct) })
                Patch(type, nameof(Designator.CanDesignateThing), nameof(CheckPassageSupportDesignation));
            Patch(typeof(TickManager), nameof(TickManager.DoSingleTick), nameof(ProcessTransitions), true);

            Ready = failures.Count == 0;
            if (!Ready)
                Log.Error("[Settlement Services] Settlement land cannot sell or open plots because required patches failed: "
                    + string.Join(", ", failures));
            InstallWorldSpeedInfix(harmony);
        }

        private static void InstallWorldSpeedInfix(Harmony harmony)
        {
            try
            {
                MethodInfo original = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TickRateMultiplier))
                    ?? throw new MissingMethodException(typeof(TickManager).FullName, "get_TickRateMultiplier");
                PropertyInfo mapCount = AccessTools.Property(typeof(List<Map>), nameof(List<Map>.Count));
                MethodInfo countGetter = mapCount.GetGetMethod();
                MethodInfo mapsGetter = AccessTools.PropertyGetter(typeof(Find), nameof(Find.Maps));
                List<CodeInstruction> instructions = PatchProcessor.GetCurrentInstructions(original);
                int countReads = 0;
                for (int i = 0; i < instructions.Count; i++)
                {
                    if (!instructions[i].Calls(countGetter)) continue;
                    if (i == 0 || !instructions[i - 1].Calls(mapsGetter))
                        throw new InvalidOperationException("An unexpected map count read was found in TickRateMultiplier.");
                    countReads++;
                }
                if (countReads != 2)
                    throw new InvalidOperationException($"Expected two Find.Maps.Count reads in TickRateMultiplier, found {countReads}.");

                var patch = new HarmonyMethod(typeof(LandPlotPatches), nameof(WorldSpeedMapCount))
                {
                    innerTarget = new InnerTarget(mapCount, InnerTargetKind.Getter)
                };
                harmony.CreateProcessor(original).AddInnerPostfix(patch).Patch();
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Settlement land could not patch world-map speed. {ex}");
            }
        }

        private static void WorldSpeedMapCount(List<Map> __instance, ref int __result)
        {
            if (__result == 0 || Current.ProgramState != ProgramState.Playing || !WorldRendererUtility.WorldSelected)
                return;

            int now = Find.TickManager.TicksGame;
            foreach (Map map in __instance)
            {
                if (!SettlementLandMapParent.IsConfirmedVacant(map, now)) return;
            }
            __result = 0;
        }

        private static void InstallUiInfixes(Harmony harmony)
        {
            Install(typeof(ExpandableWorldObjectsUtility), nameof(ExpandableWorldObjectsUtility.ExpandableWorldObjectsOnGUI),
                nameof(HighlightOccupiedPlot), () => new InnerTarget(
                    AccessTools.Property(typeof(MapParent), nameof(MapParent.HasMap)), InnerTargetKind.Getter));
            Install(typeof(ColonistBar), "CheckRecacheEntries", nameof(HideVacantPlots),
                () => new InnerTarget(AccessTools.Method(typeof(List<Map>), nameof(List<Map>.AddRange))));

            void Install(Type type, string name, string postfix, Func<InnerTarget> target)
            {
                try
                {
                    var original = AccessTools.Method(type, name);
                    var patch = new HarmonyMethod(typeof(LandPlotPatches), postfix) { innerTarget = target() };
                    harmony.CreateProcessor(original).AddInnerPostfix(patch).Patch();
                }
                catch (Exception ex)
                {
                    SupportLog.Error($"Settlement land could not patch {type.Name}.{name}: {ex}");
                }
            }
        }

        private static void HideVacantPlots(List<Map> __instance) =>
            __instance.RemoveAll(SettlementLandMapParent.Frozen);

        private static void HighlightOccupiedPlot(MapParent __instance, ref bool __result)
        {
            if (!__result && __instance is Settlement host && LandPlotCommands.ViewableMap(host) is Map plot)
                __result = !SettlementLandMapParent.Frozen(plot);
        }

        internal static bool IsPacking(Map map)
        {
            if (map == null || dialogMap == null) return false;
            WindowStack stack = Find.WindowStack;
            return stack?.IsOpen<Dialog_FormCaravan>() == true
                && stack.Windows.OfType<Dialog_FormCaravan>().Any(dialog => dialogMap(dialog) == map);
        }

        private static void ShowDeparture(WidgetRow row, bool worldView)
        {
            Map map = Find.CurrentMap;
            if (worldView || !SettlementLandMapParent.IsPlot(map)) return;
            string tooltip = (LandPlotService.Key + "LeaveDesc").Translate();
            if (row.ButtonIcon(ServiceUITextures.LandExit, tooltip)) LandPlotCommands.OpenDeparture(map);
        }

        private static IEnumerable<Gizmo> ShowRecovery(IEnumerable<Gizmo> __result, Caravan __instance)
        {
            foreach (Gizmo gizmo in __result) yield return gizmo;
            foreach (Gizmo gizmo in LandPlotCommands.RecoveryGizmos(__instance)) yield return gizmo;
        }

        private static void DepartureTile(Dialog_FormCaravan __instance, Map ___map, ref PlanetTile __result)
        {
            var parent = SettlementLandMapParent.For(___map);
            if (parent == null) return;
            PlanetTile footTile = LandPlotTravel.RecoveryTile(parent.departureTile);
            __result = LandPlotParties.Optional?.PackingTile(__instance, parent.departureTile, footTile) ?? footTile;
        }

        private static void PrepareDeparture(Map ___map, ref bool ___canChooseRoute)
        {
            if (SettlementLandMapParent.IsPlot(___map)) ___canChooseRoute = false;
        }

        private static bool ChooseRoute(Dialog_FormCaravan formCaravanDialog) =>
            dialogMap == null || !SettlementLandMapParent.IsPlot(dialogMap(formCaravanDialog));

        private static bool CheckDeparture(Dialog_FormCaravan __instance, Map ___map)
        {
            if (!SettlementLandMapParent.IsPlot(___map)) return true;
            if (TransferableUtility.GetPawnsFromTransferables(__instance.transferables).Any(LandPlotParties.IsVehicle))
            {
                LandPlotService.Reject(LandPlotService.Key + "VehiclePackingUnavailable");
                return false;
            }
            if (!__instance.CurrentTile.Valid)
            {
                LandPlotService.Reject(LandPlotService.Key + "NoDepartureTile");
                return false;
            }
            if (__instance.MassUsage <= __instance.MassCapacity) return true;
            LandPlotService.Reject("TooBigCaravanMassUsage");
            return false;
        }

        private static bool DebugDeparture(Dialog_FormCaravan __instance, Map ___map, ref bool __result)
        {
            if (!SettlementLandMapParent.IsPlot(___map)) return true;
            if (!SendDeparture(__instance, ___map)) return false;
            __result = reformCaravan != null && reformCaravan(__instance);
            return false;
        }

        private static bool SendDeparture(Dialog_FormCaravan __instance, Map ___map)
        {
            var parent = SettlementLandMapParent.For(___map);
            if (parent == null) return true;
            var party = TransferableUtility.GetPawnsFromTransferables(__instance.transferables);
            if (party.Any(LandPlotParties.IsVehicle))
            {
                string error = LandPlotParties.Optional.Depart(parent, __instance);
                if (error != null) LandPlotService.Reject(error);
                return false;
            }
            var parked = LandPlotParties.PlotVehicles(___map).ToList();
            if (parked.Count == 0) return true;
            if (parked.SelectMany(LandPlotParties.Optional.Occupants).Any(party.Contains))
            {
                LandPlotService.Reject(LandPlotService.Key + "VehicleDisembarkFirst");
                return false;
            }
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                (LandPlotService.Key + "LeaveVehiclesConfirm").Translate(), () =>
                {
                    if (parent.Map != ___map || !Find.WindowStack.Windows.Contains(__instance)) return;
                    var currentParty = TransferableUtility.GetPawnsFromTransferables(__instance.transferables);
                    if (LandPlotParties.PlotVehicles(___map).SelectMany(LandPlotParties.Optional.Occupants)
                        .Any(currentParty.Contains))
                    {
                        LandPlotService.Reject(LandPlotService.Key + "VehicleDisembarkFirst");
                        return;
                    }
                    parent.transfers++;
                    try
                    {
                        if (reformCaravan?.Invoke(__instance) == true) __instance.Close();
                    }
                    finally
                    {
                        parent.transfers--;
                        parent.InvalidateOccupancy();
                    }
                }));
            return false;
        }

        private static bool AllowMapRemoval(Map map)
        {
            var parent = SettlementLandMapParent.For(map);
            return parent == null || (parent.transfers == 0 && !IsPacking(map) && !LandPlotParties.PlotVehicles(map).Any());
        }

        private static void PreserveCarriedThings(IEnumerable<Pawn> pawns)
        {
            if (pawns is not List<Pawn> party) return;
            foreach (Pawn pawn in party)
            {
                if (!SettlementLandMapParent.IsPlot(pawn.MapHeld)) continue;
                Thing carried = pawn.carryTracker?.CarriedThing;
                if (carried == null || (carried is Pawn dependent && party.Contains(dependent))) continue;
                if (!pawn.carryTracker.TryDropCarriedThing(pawn.PositionHeld, ThingPlaceMode.Near, out _) && carried is not Pawn)
                    pawn.inventory.innerContainer.TryAddOrTransfer(carried, false);
            }
        }

        private static bool MapTick(Map __instance) => !SettlementLandMapParent.Frozen(__instance);
        private static bool ThingTick(Thing __instance) => !SettlementLandMapParent.Frozen(__instance.MapHeld);
        private static void FreezeLeafless(Plant __instance, int ___madeLeaflessTick, ref bool __result)
        {
            var parent = SettlementLandMapParent.For(__instance.MapHeld);
            if (parent != null) __result = (long)parent.PlantClock(Find.TickManager.TicksGame) - ___madeLeaflessTick < GenDate.TicksPerDay;
        }

        internal static void ResumeLeaflessPlants(Map map, int vacantSince, int now)
        {
            if (leaflessSince == null || now <= vacantSince) return;
            foreach (Thing thing in map.listerThings.ThingsInGroup(ThingRequestGroup.Plant))
            {
                if (thing is not Plant plant) continue;
                ref int since = ref leaflessSince(plant);
                if (since >= 0 && (long)vacantSince - since < GenDate.TicksPerDay) since += now - vacantSince;
            }
        }

        private static void InvalidateSpawn(Map map) => SettlementLandMapParent.For(map)?.InvalidateOccupancy();
        private static void InvalidatePawn(Pawn __instance) => InvalidateSpawn(__instance.MapHeld);
        private static void InvalidateHolder(ThingOwner __instance, Thing item)
        {
            if (item is not Pawn && item is not IThingHolder) return;
            if (__instance.Owner is not Map)
                InvalidateSpawn(ThingOwnerUtility.GetRootMap(__instance.Owner));
        }

        private static void FilterIncidentTargets(List<IIncidentTarget> __result) =>
            __result.RemoveAll(IsPlotTarget);

        private static bool IsPlotTarget(IIncidentTarget target) =>
            target is Map map && SettlementLandMapParent.IsPlot(map);

        private static bool AllowIncident(IncidentParms parms) => !IsPlotTarget(parms?.target);
        private static bool AllowThreatPoints(IIncidentTarget target) => !IsPlotTarget(target);
        private static bool AllowMapEffect(Map map) => !SettlementLandMapParent.IsPlot(map);
        private static bool AllowCondition(GameConditionManager __instance) => AllowMapEffect(__instance.ownerMap);
        private static bool AllowMapField(Map ___map) => AllowMapEffect(___map);
        private static void PrepareClimate(Map __instance) => LandPlotEnvironment.Prepare(__instance);
        private static void OutdoorTemperature(Map ___map, ref float __result) =>
            LandPlotEnvironment.OutdoorTemperature(___map, ref __result);
        private static void SeasonalTemperature(Map ___map, ref float __result) =>
            LandPlotEnvironment.SeasonalTemperature(___map, ref __result);
        private static void ThingLocation(Thing thing, ref Vector2 __result) =>
            LandPlotEnvironment.ThingLocation(thing, ref __result);

        private static bool DisposeMapDrawer(Map ___map, Section[,] ___sections) =>
            ___sections != null || !SettlementLandMapParent.IsPlot(___map);

        private static void AllowSmallZones(Map map, ref bool __result)
        {
            if (SettlementLandMapParent.IsPlot(map)) __result = false;
        }

        private static bool CheckBlueprint(BuildableDef entDef, IntVec3 center, Rot4 rot, Map map, ref AcceptanceReport __result)
        {
            if (SettlementLandMapParent.For(map) is not { } parent) return true;
            if (SettlementLandMapParent.RecoveryOrdersOnly(map))
            {
                __result = (LandPlotService.Key + "RecoveryOrders").Translate();
                return false;
            }
            CellRect footprint = GenAdj.OccupiedRect(center, rot, entDef.Size);
            if (parent.TryGetLayout(map, out LandPlotLayout layout) && layout.HasPassage
                && (footprint.Overlaps(layout.Band) || footprint.Overlaps(layout.Opening)))
                return RejectPassageOrder(ref __result);
            if (entDef is ThingDef def && def.passability != Traversability.Standable
                && footprint.Overlaps(SettlementLandMapParent.ArrivalArea(map)))
            {
                __result = (LandPlotService.Key + "KeepArrivalClear").Translate();
                return false;
            }
            return true;
        }

        private static bool AllowConstruction(Thing t) => !SettlementLandMapParent.RecoveryOrdersOnly(t.MapHeld);

        private static bool CheckDesignation(Designator __instance, IntVec3 c, ref AcceptanceReport __result)
        {
            if (!SettlementLandMapParent.RecoveryOrdersOnly(__instance.Map))
                return CheckPassageCellDesignation(__instance, c, ref __result);
            __result = (LandPlotService.Key + "RecoveryOrders").Translate();
            return false;
        }

        private static bool CheckPassageCellDesignation(Designator __instance, IntVec3 c, ref AcceptanceReport __result) =>
            (!ReservedPassageCell(__instance.Map, c) && !ProtectedSupport(__instance.Map, c)) || RejectPassageOrder(ref __result);

        private static bool CheckPassageSupportDesignation(Thing t, ref AcceptanceReport __result) =>
            !ProtectedSupport(t.MapHeld, t.PositionHeld) || RejectPassageOrder(ref __result);

        private static bool ReservedPassageCell(Map map, IntVec3 cell) =>
            SettlementLandMapParent.For(map) is { } parent && parent.TryGetLayout(map, out LandPlotLayout layout)
            && layout.Reserved(cell);

        private static bool ProtectedSupport(Map map, IntVec3 cell) =>
            map?.generatorDef?.defName == LandPlotService.BunkerGeneratorName
            && SettlementLandMapParent.For(map) is { } parent && parent.TryGetLayout(map, out LandPlotLayout layout)
            && layout.OpeningSupport(cell);

        private static bool RejectPassageOrder(ref AcceptanceReport result)
        {
            result = (LandPlotService.Key + "KeepExitClear").Translate();
            return false;
        }

        private static bool CheckConstructionJob(JobDriver __instance)
        {
            Job job = __instance.job;
            JobDef def = job?.def;
            Map map = __instance.pawn.MapHeld;
            if (def == null || !SettlementLandMapParent.IsPlot(map)) return true;
            bool terrainWork = def == JobDefOf.BuildRoof || def == JobDefOf.RemoveRoof || def == JobDefOf.RemoveFloor
                || def == JobDefOf.SmoothFloor || def == JobDefOf.SmoothWall;
            bool recoveryBlocked = (terrainWork || def == JobDefOf.FinishFrame || def == JobDefOf.PlaceNoCostFrame)
                && SettlementLandMapParent.RecoveryOrdersOnly(map);
            bool passageBlocked = ((terrainWork || def == JobDefOf.PaintFloor) && ReservedPassageCell(map, job.targetA.Cell))
                || ((def == JobDefOf.Mine || def == JobDefOf.Deconstruct || def == JobDefOf.DeconstructForBlueprint
                    || def == JobDefOf.Uninstall || def == JobDefOf.SmoothWall) && ProtectedSupport(map, job.targetA.Cell));
            if (!recoveryBlocked && !passageBlocked) return true;
            if (__instance.pawn.jobs.curDriver == __instance)
                __instance.pawn.jobs.EndCurrentJob(JobCondition.Incompletable, startNewJob: false);
            return false;
        }

        private static void ProcessTransitions() =>
            SettlementServicesWorldComponent.Current?.ProcessLandTransitions();
    }
}
