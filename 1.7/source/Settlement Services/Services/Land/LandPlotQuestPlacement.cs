using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using Settlement_Services.Domain;
using Verse;
using Verse.Grammar;

namespace Settlement_Services.Services.Land
{
    internal static class LandPlotQuestPlacement
    {
        private const string MapKey = "map";
        private const string SiteTileKey = "siteTile";
        private const string SiteRangeKey = "siteDistRange";
        private const string StashMapKey = "SettlementServices/Land/StashMap";
        private const string ReaderMapKey = "SettlementServices/Land/ReaderMap";
        private const string PreselectedSiteKey = "SettlementServices/Land/PreselectedSite";

        private sealed record StashNodes(QuestScriptDef Def, QuestNode_GetMap Map, QuestNode_GetSiteTile Site);
        private sealed record StashMap(QuestNode_GetSiteTile Site, Map Chosen, Map Original);
        private sealed record PreselectedSite(QuestNode_GetSiteTile Node, PlanetTile Tile);

        private static StashNodes coreStash;
        private static StashNodes bookStash;
        private static QuestNode_Set bookRange;

        internal static void Install(Harmony harmony)
        {
            TryInstall("player tile fallback", () =>
            {
                var target = RequireMethod(typeof(TileFinder), nameof(TileFinder.TryFindRandomPlayerTile),
                    typeof(PlanetTile).MakeByRefType(), typeof(bool), typeof(Predicate<PlanetTile>), typeof(bool), typeof(PlanetLayer));
                harmony.CreateProcessor(target).AddPostfix(Patch(nameof(RepairPlayerTile))).Patch();
            });
            TryInstall("plot quest map", () =>
            {
                var target = RequireMethod(typeof(QuestNode_GetMap), "TryFindMap", typeof(Slate), typeof(Map).MakeByRefType());
                var postfix = Patch(nameof(UsePlotMap));
                postfix.priority = Priority.First;
                harmony.CreateProcessor(target).AddPostfix(postfix).Patch();

                var questTarget = RequireMethod(typeof(QuestGen_Get), nameof(QuestGen_Get.GetMap),
                    typeof(bool), typeof(int?), typeof(bool));
                harmony.CreateProcessor(questTarget).AddPostfix(Patch(nameof(UsePlotMapForQuest))).Patch();
            });
            if (!TryInstall("site tile search", () => InstallSiteSearch(harmony))) return;

            bool tracksStashMap = TryInstall("stash home-map lookup", () =>
            {
                var target = RequireMethod(typeof(QuestNode_GetMap), "TryFindMap", typeof(Slate), typeof(Map).MakeByRefType());
                harmony.CreateProcessor(target).AddPostfix(Patch(nameof(RecordStashMap))).Patch();
            });
            bool consumesPreselectedSite = TryInstall("preselected site generation", () =>
            {
                var target = RequireMethod(typeof(QuestNode_GetSiteTile), "RunInt");
                harmony.CreateProcessor(target).AddPrefix(Patch(nameof(UsePreselectedSite))).Patch();
            });
            bool preparesBookQuest = consumesPreselectedSite && TryInstall("book quest generation", () =>
            {
                var target = RequireMethod(typeof(BookOutcomeDoer_GiveQuest), "GenerateQuest", typeof(Pawn));
                harmony.CreateProcessor(target).AddTranspiler(Patch(nameof(GuardBookQuest))).Patch();
            });
            LongEventHandler.ExecuteWhenFinished(() => BindStashes(tracksStashMap, preparesBookQuest));
        }

        private static void InstallSiteSearch(Harmony harmony)
        {
            var target = RequireMethod(typeof(QuestNode_GetSiteTile), "TryFindTile", typeof(Slate), typeof(PlanetTile).MakeByRefType());
            var finder = RequireMethod(typeof(TileFinder), nameof(TileFinder.TryFindNewSiteTile),
                typeof(PlanetTile).MakeByRefType(), typeof(PlanetTile), typeof(int), typeof(int), typeof(bool),
                typeof(List<LandmarkDef>), typeof(float), typeof(bool), typeof(TileFinderMode), typeof(bool),
                typeof(bool), typeof(PlanetLayer), typeof(Predicate<PlanetTile>));
            FindUniqueCall(PatchProcessor.GetOriginalInstructions(target), finder);
            var inner = new InnerTarget(finder);
            harmony.CreateProcessor(target)
                .AddInnerPrefix(Patch(nameof(UsePlotOrigin), inner))
                .AddInnerPostfix(Patch(nameof(DescribePlotOrigin), inner))
                .Patch();
        }

        private static bool TryInstall(string hook, Action install)
        {
            try
            {
                install();
                InstalledHooks.Add(hook);
                return true;
            }
            catch (Exception ex)
            {
                SupportLog.Error($"Settlement land could not install the {hook} hook: {ex}");
                return false;
            }
        }

        internal static readonly List<string> InstalledHooks = new List<string>();

        internal static void Diagnose(Action<string> write)
        {
            var world = Find.World;
            var maps = Find.Maps;
            write("Installed quest hooks: " + string.Join(", ", InstalledHooks));
            write($"Player home maps: {maps.Count(map => map.IsPlayerHome)}, current map: {Find.CurrentMap}, "
                + $"colonists outside plots: {PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists_NoSuspended.Count(pawn => !SettlementLandMapParent.IsPlot(pawn.MapHeld))}");
            foreach (var parent in world.pocketMaps.OfType<SettlementLandMapParent>())
            {
                Map map = parent.Map;
                bool origin = map != null && TryGetPlotOrigin(map, world, maps, true, null, out _, out _);
                write($"Plot {parent.plotId}: map {map != null}, destroyed {parent.Destroyed}, transfers {parent.transfers}, "
                    + $"departure {parent.departureTile} (exists {LandPlotTravel.TileExists(parent.departureTile)}), "
                    + $"host {parent.Contract?.hostTile}, free colonists "
                    + $"{(map == null ? 0 : SettlementLandMapParent.LivingPawns(map).Count(pawn => pawn.IsFreeNonSlaveColonist))}, usable origin {origin}");
            }

            bool player = TileFinder.TryFindRandomPlayerTile(out PlanetTile playerTile, false, null, true);
            write($"TryFindRandomPlayerTile: {player}, tile {playerTile}, exists {LandPlotTravel.TileExists(playerTile)}");
            bool site = TileFinder.TryFindNewSiteTile(out PlanetTile siteTile, 2, 10, exitOnFirstTileFound: true);
            write($"TryFindNewSiteTile(2, 10): {site}, tile {siteTile}, exists {LandPlotTravel.TileExists(siteTile)}");
            write($"RandomEnemyFaction: {Find.FactionManager.RandomEnemyFaction()?.Name ?? "none"}");
            write($"QuestGen_Get.GetMap: {QuestGen_Get.GetMap()}");
            foreach (var def in DefDatabase<QuestScriptDef>.AllDefs.Where(def => def.defName.Contains("AncientComplex")))
                write($"{def.defName} ({def.root?.GetType().Name}) CanRun at 1000 points: {def.CanRun(1000f, Find.CurrentMap)}");
        }

        private static MethodInfo RequireMethod(Type type, string name, params Type[] parameters) =>
            AccessTools.Method(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

        private static HarmonyMethod Patch(string name, InnerTarget inner = null) =>
            new HarmonyMethod(typeof(LandPlotQuestPlacement), name) { innerTarget = inner };

        private static int FindUniqueCall(List<CodeInstruction> instructions, MethodInfo method)
        {
            int index = instructions.FindIndex(instruction => instruction.Calls(method));
            if (index < 0 || index != instructions.FindLastIndex(instruction => instruction.Calls(method)))
                throw new InvalidOperationException($"Expected exactly one call to {method}.");
            return index;
        }

        private static void BindStashes(bool tracksStashMap, bool preparesBookQuest)
        {
            if (tracksStashMap)
                coreStash = BindStash("OpportunitySite_ItemStash");

            if (!ModsConfig.OdysseyActive || (!tracksStashMap && !preparesBookQuest)) return;
            bookStash = BindStash("OpportunitySite_ItemStash_Giver");
            if (!preparesBookQuest || bookStash == null) return;
            var nodes = ((QuestNode_Sequence)bookStash.Def.root).nodes;
            int siteIndex = nodes.IndexOf(bookStash.Site);
            if (siteIndex >= 2 && nodes[siteIndex - 2] == bookStash.Map
                && nodes[siteIndex - 1] is QuestNode_Set range && range.name.Equals(new SlateRef<string>(SiteRangeKey)))
                bookRange = range;
            else
                SupportLog.Error($"Settlement land could not identify the site range for {bookStash.Def.defName}.");
        }

        private static StashNodes BindStash(string defName)
        {
            var def = DefDatabase<QuestScriptDef>.GetNamedSilentFail(defName);
            if (def?.root is QuestNode_Sequence sequence)
            {
                var maps = sequence.nodes.OfType<QuestNode_GetMap>().ToList();
                var sites = sequence.nodes.OfType<QuestNode_GetSiteTile>().ToList();
                if (maps.Count == 1 && sites.Count == 1
                    && maps[0].storeAs.Equals(new SlateRef<string>(MapKey))
                    && sites[0].storeAs.Equals(new SlateRef<string>(SiteTileKey))
                    && sequence.nodes.IndexOf(maps[0]) < sequence.nodes.IndexOf(sites[0]))
                    return new StashNodes(def, maps[0], sites[0]);
            }
            SupportLog.Error($"Settlement land could not identify the map and site nodes for {defName}.");
            return null;
        }

        private static void RecordStashMap(bool __result, QuestNode_GetMap __instance, Slate slate, Map map)
        {
            if (!__result) return;
            var stash = __instance == coreStash?.Map ? coreStash : __instance == bookStash?.Map ? bookStash : null;
            if (stash != null && __instance.storeAs.GetValue(slate) == MapKey)
                slate.Set(StashMapKey, new StashMap(stash.Site, map, slate.Get<Map>(MapKey)), isAbsoluteName: true);
        }

        private static void UsePlotOrigin(ref PlanetTile nearTile, bool canBeSpace, PlanetLayer layer,
            [HarmonyOuter] QuestNode_GetSiteTile __instance, [HarmonyOuter] Slate slate,
            out SettlementLandMapParent __state)
        {
            if (TryResolveOrigin(__instance, slate, canBeSpace, layer, out __state, out PlanetTile origin))
                nearTile = origin;
            else
                __state = null;
        }

        private static bool TryResolveOrigin(QuestNode_GetSiteTile node, Slate slate, bool canBeSpace, PlanetLayer layer,
            out SettlementLandMapParent plot, out PlanetTile tile)
        {
            plot = null;
            tile = PlanetTile.Invalid;
            var world = Find.World;
            var maps = Find.Maps;
            if (world?.grid == null || maps == null || world.pocketMaps.NullOrEmpty()) return false;

            if (node == bookStash?.Site && slate.TryGet(ReaderMapKey, out Map source, isAbsoluteName: true))
                return TryGetPlotOrigin(source, world, maps, canBeSpace, layer, out plot, out tile);

            var map = slate.Get<Map>(MapKey);
            var fallback = slate.Get<StashMap>(StashMapKey, isAbsoluteName: true);
            if (map != null && fallback?.Site == node && map == fallback.Chosen)
                map = fallback.Original;
            if (map != null)
                return TryGetPlotOrigin(map, world, maps, canBeSpace, layer, out plot, out tile);

            if (TryGetPlotOrigin(Find.CurrentMap, world, maps, canBeSpace, layer, out plot, out tile))
                return true;

            return TryChoosePlot(null, canBeSpace, layer, out plot, out tile)
                && !PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_FreeColonists_NoSuspended
                    .Any(pawn => !SettlementLandMapParent.IsPlot(pawn.MapHeld));
        }

        private static bool TryGetPlotOrigin(Map map, World world, List<Map> maps, bool canBeSpace, PlanetLayer layer,
            out SettlementLandMapParent plot, out PlanetTile tile)
        {
            plot = SettlementLandMapParent.For(map);
            tile = PlanetTile.Invalid;
            if (plot is not { Destroyed: false, transfers: 0 } || !map.IsPocketMap || !maps.Contains(map)
                || !world.pocketMaps.Contains(plot)
                || !SettlementLandMapParent.LivingPawns(map).Any(pawn => pawn.IsFreeNonSlaveColonist))
                return false;

            tile = plot.departureTile;
            if (!LandPlotTravel.TileExists(tile))
                tile = plot.Contract?.hostTile ?? PlanetTile.Invalid;
            return LandPlotTravel.TileExists(tile) && (layer == null || tile.Layer == layer)
                && (canBeSpace || !tile.LayerDef.isSpace);
        }

        private static void RepairPlayerTile(ref bool __result, ref PlanetTile tile, Predicate<PlanetTile> validator,
            bool canBeSpace, PlanetLayer layer)
        {
            if (!__result || LandPlotTravel.TileExists(tile)) return;
            if (TryChoosePlot(validator, canBeSpace, layer, out _, out PlanetTile plotTile))
                tile = plotTile;
            else
            {
                __result = false;
                tile = PlanetTile.Invalid;
            }
        }

        private static bool TryChoosePlot(Predicate<PlanetTile> validator, bool canBeSpace, PlanetLayer layer,
            out SettlementLandMapParent chosen, out PlanetTile tile)
        {
            chosen = null;
            tile = PlanetTile.Invalid;
            var world = Find.World;
            var maps = Find.Maps;
            if (world?.grid == null || maps == null || world.pocketMaps.NullOrEmpty()) return false;

            Map current = Find.CurrentMap;
            int bestScore = -1;
            foreach (var parent in world.pocketMaps.OfType<SettlementLandMapParent>())
            {
                Map map = parent.Map;
                if (map == null || !TryGetPlotOrigin(map, world, maps, canBeSpace, layer, out _, out PlanetTile origin)
                    || (validator != null && !validator(origin)))
                    continue;

                int score = (map == current ? 1_000_000 : 0)
                    + SettlementLandMapParent.LivingPawns(map).Count(pawn => pawn.IsFreeNonSlaveColonist);
                if (score < bestScore || (score == bestScore && parent.plotId > chosen.plotId)) continue;
                bestScore = score;
                chosen = parent;
                tile = origin;
            }
            return chosen != null;
        }

        private static bool NoPlayerHome() => !Find.Maps.Any(map => map.IsPlayerHome);

        private static void UsePlotMap(ref bool __result, ref Map map, QuestNode_GetMap __instance, Slate slate)
        {
            if (__result || !NoPlayerHome() || __instance.mustBeInfestable.GetValue(slate)) return;
            if (!TryChoosePlot(null, __instance.canBeSpace.GetValue(slate), null, out var plot, out PlanetTile tile)) return;

            var allowed = __instance.layerWhitelist.GetValue(slate);
            var blocked = __instance.layerBlacklist.GetValue(slate);
            if ((!allowed.NullOrEmpty() && !allowed.Contains(tile.LayerDef))
                || (!blocked.NullOrEmpty() && blocked.Contains(tile.LayerDef)))
                return;

            map = plot.Map;
            __result = true;
        }

        private static void UsePlotMapForQuest(ref Map __result, bool mustBeInfestable, bool canBeSpace)
        {
            if (__result != null || mustBeInfestable || !NoPlayerHome()) return;
            if (TryChoosePlot(null, canBeSpace, null, out var plot, out _)) __result = plot.Map;
        }

        private static void DescribePlotOrigin(bool __result, PlanetTile nearTile, SettlementLandMapParent __state,
            [HarmonyOuter] QuestNode_GetSiteTile __instance, [HarmonyOuter] Slate slate)
        {
            if (!__result || __state == null || __instance != coreStash?.Site || !QuestGen.Working
                || QuestGen.Root != coreStash.Def || slate != QuestGen.slate)
                return;

            var contract = __state.Contract;
            var host = WorldObjectLookup.ResolveSettlement(contract?.hostId ?? __state.hostId);
            string label;
            if (host != null && host.Tile == nearTile)
                label = GrammarUtility.RulesForWorldObject(MapKey, host).First(rule => rule.keyword == "map_definite").Generate();
            else
            {
                var savedLabel = contract?.hostLabel;
                bool hasName = !savedLabel.NullOrEmpty();
                label = Find.ActiveLanguageWorker.WithDefiniteArticle(
                    hasName ? savedLabel : __state.def.label, plural: false, hasName);
            }
            QuestGen.AddQuestDescriptionRules(new List<Rule> { new Rule_String($"map_definite(priority=1)->{label}") });
        }

        private static IEnumerable<CodeInstruction> GuardBookQuest(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var generate = RequireMethod(typeof(QuestUtility), nameof(QuestUtility.GenerateQuestAndMakeAvailable),
                typeof(QuestScriptDef), typeof(Slate));
            int index = FindUniqueCall(code, generate);
            var call = code[index];
            var questField = AccessTools.Field(typeof(BookOutcomeDoer_GiveQuest), "quest");
            if (questField == null || index + 1 == code.Count || code[index + 1].opcode != OpCodes.Stfld
                || !Equals(code[index + 1].operand, questField) || call.blocks.Count != 0)
                throw new InvalidOperationException("Expected book quest generation to assign the result directly to the book.");

            // The book receiver is below the call arguments. Drop it before returning on failure.
            var slate = generator.DeclareLocal(typeof(Slate));
            var def = generator.DeclareLocal(typeof(QuestScriptDef));
            var proceed = generator.DefineLabel();
            var saveSlate = new CodeInstruction(OpCodes.Stloc, slate);
            saveSlate.labels.AddRange(call.labels);
            call.labels.Clear();
            var loadDef = new CodeInstruction(OpCodes.Ldloc, def);
            loadDef.labels.Add(proceed);
            code.InsertRange(index, new[]
            {
                saveSlate,
                new CodeInstruction(OpCodes.Stloc, def),
                new CodeInstruction(OpCodes.Ldloc, def),
                new CodeInstruction(OpCodes.Ldloc, slate),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, RequireMethod(typeof(LandPlotQuestPlacement), nameof(PrepareBookQuest),
                    typeof(QuestScriptDef), typeof(Slate), typeof(Pawn))),
                new CodeInstruction(OpCodes.Brtrue, proceed),
                new CodeInstruction(OpCodes.Pop),
                new CodeInstruction(OpCodes.Ret),
                loadDef,
                new CodeInstruction(OpCodes.Ldloc, slate)
            });
            return code;
        }

        private static bool PrepareBookQuest(QuestScriptDef def, Slate slate, Pawn reader)
        {
            if (def != bookStash?.Def || bookRange == null) return true;

            slate.Set(ReaderMapKey, reader.MapHeld, isAbsoluteName: true);
            var site = bookStash.Site;
            if (!TryResolveOrigin(site, slate, site.canSelectSpace.GetValue(slate), null, out _, out _)) return true;

            // Run the actual range and site nodes before the book commits the discovery.
            var testSlate = slate.DeepCopy();
            if (!bookStash.Map.TestRun(testSlate) || !bookRange.TestRun(testSlate) || !site.TestRun(testSlate)
                || !testSlate.TryGet(SiteTileKey, out PlanetTile tile) || !tile.Valid)
                return false;

            slate.Set(PreselectedSiteKey, new PreselectedSite(site, tile), isAbsoluteName: true);
            return true;
        }

        private static bool UsePreselectedSite(QuestNode_GetSiteTile __instance)
        {
            var slate = QuestGen.slate;
            var selected = slate.Get<PreselectedSite>(PreselectedSiteKey, isAbsoluteName: true);
            if (selected?.Node != __instance) return true;

            // Vanilla RunInt checks for an int, but a preselected site must retain its planet layer.
            slate.Set(__instance.storeAs.GetValue(slate), selected.Tile);
            slate.Remove(PreselectedSiteKey, isAbsoluteName: true);
            return false;
        }
    }
}
