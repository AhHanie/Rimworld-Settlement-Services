using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace Settlement_Services.Framework.Compat.IsoRimProjectZ
{
    internal static class ProjectZWorkshopPatch
    {
        private const string HarmonyId = "sk.settlementservices.land.projectz";
        private static MethodInfo regularPlanner;
        private static MethodInfo plannedPocketOrRegular;
        private static MethodInfo arrivingShip;

        internal static void Install<TPlan>(Assembly assembly, Func<MapParent, TPlan?> planner) where TPlan : struct
        {
            var generate = AccessTools.Method(typeof(MapGenerator), nameof(MapGenerator.GenerateMap));
            var prefix = Harmony.GetPatchInfo(generate)?.Prefixes
                .SingleOrDefault(patch => patch.owner == ProjectZAdapter.PackageId
                    && patch.PatchMethod.DeclaringType?.Assembly == assembly
                    && patch.PatchMethod.DeclaringType.FullName == "ProjectZ.Patches.MapGenerator_GenerateMap_Patch")
                ?.PatchMethod ?? throw new MissingMethodException("Project Z's GenerateMap prefix is not installed.");
            Type[] signature = { typeof(IntVec3).MakeByRefType(), typeof(MapParent), typeof(MapGeneratorDef),
                typeof(IEnumerable<GenStepWithParams>), typeof(bool), typeof(bool), typeof(object).MakeByRefType() };
            if (!prefix.IsStatic || prefix.ReturnType != typeof(void)
                || !prefix.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(signature))
                throw new MissingMethodException("Project Z's GenerateMap prefix has a different signature.");

            regularPlanner = AccessTools.DeclaredMethod(assembly.GetType("ProjectZ.MapPlans", throwOnError: true),
                "For", new[] { typeof(MapParent) }) ?? throw new MissingMethodException("ProjectZ.MapPlans.For");
            arrivingShip = AccessTools.DeclaredMethod(assembly.GetType("ProjectZ.Patches.AnnexGen", throwOnError: true),
                "ArrivingShip", new[] { typeof(IEnumerable<GenStepWithParams>) }) ?? throw new MissingMethodException("ProjectZ.Patches.AnnexGen.ArrivingShip");
            PlanLookup<TPlan>.Regular = regularPlanner.CreateDelegate<Func<MapParent, TPlan?>>();
            PlanLookup<TPlan>.Pocket = planner;
            plannedPocketOrRegular = AccessTools.DeclaredMethod(typeof(PlanLookup<TPlan>), nameof(PlanLookup<TPlan>.Get));

            var harmony = new Harmony(HarmonyId);
            var transpiler = new HarmonyMethod(typeof(ProjectZWorkshopPatch), nameof(AllowSettlementPocketPlans));
            try { harmony.Patch(prefix, transpiler: transpiler); }
            catch
            {
                harmony.Unpatch(prefix, HarmonyPatchType.Transpiler, HarmonyId);
                throw;
            }
        }

        // Change the planning and allocation guards within Project Z. RimWorld and the ship check still see a pocket.
        private static IEnumerable<CodeInstruction> AllowSettlementPocketPlans(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = instructions.ToList();
            int[] pocketReads = Enumerable.Range(0, code.Count).Where(index => code[index].IsLdarg(4)).ToArray();
            int lookup = code.FindIndex(instruction => instruction.Calls(regularPlanner));
            int ship = code.FindIndex(instruction => instruction.Calls(arrivingShip));
            if (pocketReads.Length != 3 || code.Count(instruction => instruction.Calls(regularPlanner)) != 1
                || code.Count(instruction => instruction.Calls(arrivingShip)) != 1
                || !(pocketReads[0] < lookup && lookup < pocketReads[1] && pocketReads[1] < ship && ship < pocketReads[2]))
                throw new InvalidOperationException("Project Z's pocket planning guards have changed.");

            var filter = AccessTools.DeclaredMethod(typeof(ProjectZWorkshopPatch), nameof(SkipPocketPlan));
            for (int index = 0; index < code.Count; index++)
            {
                CodeInstruction instruction = code[index];
                if (index == lookup)
                {
                    var pocketArg = new CodeInstruction(OpCodes.Ldarg_S, (byte)4);
                    pocketArg.labels.AddRange(instruction.labels);
                    pocketArg.blocks.AddRange(instruction.blocks);
                    yield return pocketArg;
                    yield return new CodeInstruction(OpCodes.Ldarg_2);
                    yield return new CodeInstruction(OpCodes.Call, plannedPocketOrRegular);
                }
                else
                {
                    yield return instruction;
                    if (index != pocketReads[0] && index != pocketReads[2]) continue;
                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return new CodeInstruction(OpCodes.Ldarg_2);
                    yield return new CodeInstruction(OpCodes.Call, filter);
                }
            }
        }

        private static bool SkipPocketPlan(bool isPocket, MapParent parent, MapGeneratorDef generator) =>
            isPocket && !ProjectZAdapter.TryGetPlan(parent, generator, out _);

        private static class PlanLookup<TPlan> where TPlan : struct
        {
            internal static Func<MapParent, TPlan?> Regular;
            internal static Func<MapParent, TPlan?> Pocket;

            internal static TPlan? Get(MapParent parent, bool isPocket, MapGeneratorDef generator)
            {
                if (!isPocket) return Regular(parent);
                return ProjectZAdapter.TryGetPlan(parent, generator, out _) ? Pocket(parent) : null;
            }
        }
    }
}
