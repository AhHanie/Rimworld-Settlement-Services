using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace Settlement_Services.Framework.Compat.Pirates
{
    internal enum WarcasketRole { Shell, Helmet, Shoulders }

    internal sealed class PiratesWarcasketAdapter
    {
        private const string PackageId = "OskarPotocki.VFE.Pirates";
        private static readonly Lazy<PiratesWarcasketAdapter> binding = new Lazy<PiratesWarcasketAdapter>(Bind);
        internal static PiratesWarcasketAdapter Current => binding.Value;

        private readonly Type partType;
        private readonly Type apparelType;
        private readonly FieldInfo[] roleFields;
        private readonly FieldInfo shortDescription;
        private readonly Type apparelExtension;
        private readonly FieldInfo traitsOnEquip;
        private readonly FieldInfo traitsOnUnequip;
        private readonly FieldInfo traitDef;
        private readonly FieldInfo traitDegree;
        private readonly Action<Action> withoutApparelTraits;
        private readonly Lazy<IReadOnlyList<Color>> palette = new Lazy<IReadOnlyList<Color>>(LoadPalette);

        internal IReadOnlyList<Color> Palette => palette.Value;

        private PiratesWarcasketAdapter()
        {
            partType = RequireType("VFEPirates.WarcasketDef");
            apparelType = RequireType("VFEPirates.Apparel_Warcasket");
            if (!typeof(ThingDef).IsAssignableFrom(partType) || !typeof(Apparel).IsAssignableFrom(apparelType))
                throw new InvalidOperationException("Unexpected Pirates warcasket base types.");

            roleFields = new[] { RequireField(partType, "isArmor"), RequireField(partType, "isHelmet"), RequireField(partType, "isShoulderPads") };
            if (roleFields.Any(field => field.FieldType != typeof(bool)))
                throw new InvalidOperationException("Unexpected Pirates warcasket role flags.");
            shortDescription = AccessTools.Field(partType, "shortDescription");
            Type utility = RequireType("VFEPirates.WarcasketUtility");
            MethodInfo suppress = AccessTools.Method(utility, "WithoutApparelTraits", new[] { typeof(Action) })
                ?? throw new MissingMethodException(utility.FullName, "WithoutApparelTraits");
            withoutApparelTraits = suppress.CreateDelegate<Action<Action>>();

            apparelExtension = RequireType("VEF.Apparels.ApparelExtension");
            traitsOnEquip = RequireField(apparelExtension, "traitsOnEquip");
            traitsOnUnequip = RequireField(apparelExtension, "traitsOnUnequip");
            Type requirement = traitsOnEquip.FieldType.GetGenericArguments().Single();
            traitDef = RequireField(requirement, "def");
            traitDegree = RequireField(requirement, "degree");
        }

        private static PiratesWarcasketAdapter Bind()
        {
            if (!ModsConfig.IsActive(PackageId)) return null;
            try { return new PiratesWarcasketAdapter(); }
            catch (Exception ex)
            {
                SupportLog.Warning($"Warcasket entombment could not bind to Pirates and VEF: {ex}");
                return null;
            }
        }

        internal WarcasketRole? RoleOf(ThingDef part)
        {
            if (!partType.IsInstanceOfType(part) || part.thingClass == null || part.thingClass.IsAbstract
                || !apparelType.IsAssignableFrom(part.thingClass)) return null;

            WarcasketRole? role = null;
            for (int i = 0; i < roleFields.Length; i++)
            {
                if (!(bool)roleFields[i].GetValue(part)) continue;
                if (role.HasValue) return null;
                role = (WarcasketRole)i;
            }
            return role;
        }

        internal bool IsWearingWarcasket(Pawn pawn) => pawn.apparel.WornApparel.Any(apparelType.IsInstanceOfType);

        internal string PartDescription(ThingDef part) => shortDescription?.GetValue(part) as string ?? part.description;

        private static IReadOnlyList<Color> LoadPalette()
        {
            Type startup = AccessTools.TypeByName("VFEPirates.StaticStartup");
            if (startup != null && AccessTools.Field(startup, "colors")?.GetValue(null) is List<Color> colors && colors.Count > 0)
                return colors.ToArray();

            return new[] { Color.white, Color.gray, Color.black, Color.red, Color.green, Color.blue, Color.yellow, Color.cyan, Color.magenta };
        }

        internal void WithoutApparelTraits(Action action) => withoutApparelTraits(action);

        internal bool ShellEffectsApplied(Pawn pawn, ThingDef shell)
        {
            return RequiredTraits(shell, traitsOnEquip).All(requirement => MatchesTrait(pawn, requirement, requireActive: true))
                && !RequiredTraits(shell, traitsOnUnequip).Any(requirement => MatchesTrait(pawn, requirement, requireActive: false));
        }

        private IEnumerable<(TraitDef Def, int? Degree)> RequiredTraits(ThingDef part, FieldInfo field)
        {
            object extension = part.modExtensions?.FirstOrDefault(apparelExtension.IsInstanceOfType);
            if (extension == null || field.GetValue(extension) is not IEnumerable entries) yield break;
            foreach (object entry in entries)
                if (entry != null && traitDef.GetValue(entry) is TraitDef def)
                    yield return (def, (int?)traitDegree.GetValue(entry));
        }

        private static bool MatchesTrait(Pawn pawn, (TraitDef Def, int? Degree) requirement, bool requireActive) =>
            pawn.story.traits.allTraits.Any(trait => trait.def == requirement.Def && trait.sourceGene == null
                && (!requirement.Degree.HasValue || trait.Degree == requirement.Degree.Value) && (!requireActive || !trait.Suppressed));

        private static Type RequireType(string name) => AccessTools.TypeByName(name) ?? throw new TypeLoadException(name);

        private static FieldInfo RequireField(Type type, string name) =>
            AccessTools.Field(type, name) ?? throw new MissingFieldException(type.FullName, name);
    }
}
