using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Settlement_Services.Framework.Compat.Pirates;

namespace Settlement_Services.Services.Warcasket
{
    internal sealed class WarcasketPart
    {
        internal ThingDef Def { get; }
        internal WarcasketRole Role { get; }
        internal TechLevel Tech { get; }
        internal string Key => $"{Role.ToString().ToLowerInvariant()}:{Def.defName}";

        internal WarcasketPart(ThingDef def, WarcasketRole role, TechLevel tech)
        {
            Def = def;
            Role = role;
            Tech = tech;
        }

        internal bool Fits(Pawn pawn) => Def.apparel.PawnCanWear(pawn) && ApparelUtility.HasPartsToWear(pawn, Def);
    }

    internal static class WarcasketCatalog
    {
        private static readonly Lazy<WarcasketPart[]> catalog = new Lazy<WarcasketPart[]>(BuildCatalog);
        internal static IReadOnlyList<WarcasketPart> Parts => catalog.Value;
        internal static readonly WarcasketRole[] Roles = Enum.GetValues<WarcasketRole>();

        internal static bool IsComplete(IEnumerable<WarcasketPart> parts) => Roles.All(role => parts.Any(part => part.Role == role));

        internal static WarcasketPart[] ResolveSelection(IReadOnlyList<string> keys, TechLevel tech)
        {
            if (keys?.Count != Roles.Length) return null;
            WarcasketPart[] selected = Parts.Where(part => part.Tech <= tech && keys.Contains(part.Key)
                && DefDatabase<ThingDef>.GetNamedSilentFail(part.Def.defName) == part.Def).ToArray();
            return selected.Length == Roles.Length && IsComplete(selected) ? selected : null;
        }

        internal static WarcasketPart[] ResolveOrder(WarcasketOrder order, TechLevel tech) =>
            ResolveSelection(new[] { "shell:" + order.shell, "helmet:" + order.helmet, "shoulders:" + order.shoulders }, tech);

        internal static bool Fits(Pawn pawn, IReadOnlyList<WarcasketPart> parts)
        {
            for (int i = 0; i < parts.Count; i++)
            {
                if (!parts[i].Fits(pawn)) return false;
                for (int j = 0; j < i; j++)
                    if (!ApparelUtility.CanWearTogether(parts[i].Def, parts[j].Def, pawn.RaceProps.body)) return false;
            }
            return true;
        }

        private static WarcasketPart[] BuildCatalog()
        {
            PiratesWarcasketAdapter adapter = PiratesWarcasketAdapter.Current;
            if (adapter == null) return Array.Empty<WarcasketPart>();

            var parts = new List<WarcasketPart>();
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                WarcasketRole? role = adapter.RoleOf(def);
                if (!role.HasValue || def.MadeFromStuff || !def.HasComp<CompColorable>() || def.apparel == null || def.apparel.layers.NullOrEmpty()
                    || def.apparel.bodyPartGroups.NullOrEmpty() || def.costList.NullOrEmpty()
                    || def.apparel.layers.Any(layer => layer == null) || def.apparel.bodyPartGroups.Any(group => group == null)
                    || !def.costList.All(UsableIngredient)) continue;
                parts.Add(new WarcasketPart(def, role.Value, RequiredTech(def)));
            }

            if (IsComplete(parts.Where(part => part.Tech <= TechLevel.Spacer)))
                return parts.OrderBy(part => part.Role).ThenBy(part => part.Def.defName, StringComparer.Ordinal).ToArray();

            SupportLog.Warning("Warcasket entombment could not find a complete Spacer-tech catalog in the loaded Pirates apparel defs.");
            return Array.Empty<WarcasketPart>();
        }

        private static bool UsableIngredient(ThingDefCountClass item) => item?.thingDef != null && item.count > 0
            && item.thingDef.category == ThingCategory.Item && !item.thingDef.MadeFromStuff
            && float.IsFinite(item.thingDef.BaseMarketValue) && item.thingDef.BaseMarketValue >= 0f;

        private static TechLevel RequiredTech(ThingDef def)
        {
            TechLevel tech = def.techLevel;
            if (def.researchPrerequisites.NullOrEmpty()) return tech;
            var visited = new HashSet<ResearchProjectDef>();
            var pending = new Stack<ResearchProjectDef>(def.researchPrerequisites);
            while (pending.TryPop(out ResearchProjectDef project))
            {
                if (project == null || !visited.Add(project)) continue;
                if (project.techLevel > tech) tech = project.techLevel;
                if (project.prerequisites != null)
                    foreach (ResearchProjectDef prerequisite in project.prerequisites) pending.Push(prerequisite);
                if (project.hiddenPrerequisites != null)
                    foreach (ResearchProjectDef prerequisite in project.hiddenPrerequisites) pending.Push(prerequisite);
            }
            return tech;
        }
    }
}
