using System;
using System.Collections.Generic;
using System.Reflection;
using Verse;

namespace Settlement_Services.Framework.Compat.IsoRimProjectZ
{
    internal sealed class ProjectZVerticalPlacement
    {
        private delegate bool FindLadderEnd(IntVec3 cell, Rot4 rot, Map map, out IntVec3 end, out int span,
            out string reason, bool allowBlocker, Thing ignore);

        private readonly Func<BuildableDef, bool> isStairs;
        private readonly MethodInfo stairGeometry;
        private readonly FieldInfo stairFootprint;
        private readonly FieldInfo stairExit;
        private readonly FieldInfo stairWell;
        private readonly ThingDef elevator;
        private readonly Type ladderClass;
        private readonly MethodInfo ladderPlacement;
        private readonly object placeFromTop;
        private readonly object placeFromFoot;
        private readonly FindLadderEnd findFoot;
        private readonly FindLadderEnd findTop;

        internal ProjectZVerticalPlacement(Assembly assembly, Type api)
        {
            Type GetType(string name) => assembly.GetType("ProjectZ." + name, throwOnError: true);
            isStairs = ProjectZAdapter.Method<Func<BuildableDef, bool>>(GetType("StairDefs"), "Is", typeof(BuildableDef));
            Type stairs = GetType("StairGeometry");
            stairGeometry = api.GetMethod("TryGetStairGeometry", new[] { typeof(IntVec3), typeof(Rot4), typeof(Map), stairs.MakeByRefType() })
                ?? throw new MissingMethodException("ProjectZ.Api.TryGetStairGeometry");
            stairFootprint = Field(stairs, "footprint", typeof(CellRect));
            stairExit = Field(stairs, "exit", typeof(IntVec3));
            stairWell = Field(stairs, "well", typeof(List<IntVec3>));
            elevator = (ThingDef)Field(GetType("ElevatorDefOf"), "PZ_Elevator", typeof(ThingDef)).GetValue(null);
            ladderClass = GetType("Building_SiegeLadder");
            Type placement = GetType("LadderPlacement");
            placeFromTop = Enum.Parse(placement, "Top");
            placeFromFoot = Enum.Parse(placement, "Foot");
            ladderPlacement = GetType("LadderDefs").GetMethod("PlacementOf", new[] { typeof(BuildableDef) })
                ?? throw new MissingMethodException("ProjectZ.LadderDefs.PlacementOf");

            Type site = GetType("LadderSite");
            Type[] signature = { typeof(IntVec3), typeof(Rot4), typeof(Map), typeof(IntVec3).MakeByRefType(),
                typeof(int).MakeByRefType(), typeof(string).MakeByRefType(), typeof(bool), typeof(Thing) };
            findFoot = ProjectZAdapter.Method<FindLadderEnd>(site, "Find", signature);
            findTop = ProjectZAdapter.Method<FindLadderEnd>(site, "FindFromFoot", signature);
        }

        internal bool Fits(BuildableDef def, IntVec3 cell, Rot4 rot, Map map, Predicate<IntVec3> allowsCell, Thing ignore)
        {
            if (isStairs(def)) return StairFits(cell, rot, map, allowsCell);
            if (def == elevator) return ElevatorFits(cell, rot, map, allowsCell);
            if (def is not ThingDef thing || !ladderClass.IsAssignableFrom(thing.thingClass)) return true;

            object placement = ladderPlacement.Invoke(null, new object[] { def });
            IntVec3 foot = cell;
            IntVec3 top = cell;
            if (Equals(placement, placeFromTop))
            {
                if (!findFoot(top, rot, map, out foot, out _, out _, true, ignore)) return false;
            }
            else if (Equals(placement, placeFromFoot))
            {
                if (!findTop(foot, rot, map, out top, out _, out _, false, ignore)) return false;
            }
            else return true;

            if (!allowsCell(top)) return false;
            IntVec3 column = ProjectZAdapter.GroundCellOf(foot, map);
            int topFloor = ProjectZAdapter.FloorOf(top, map);
            for (int floor = ProjectZAdapter.FloorOf(foot, map); floor <= topFloor; floor++)
                if (!allowsCell(ProjectZAdapter.CellOnFloor(column, floor, map))) return false;
            return true;
        }

        private bool StairFits(IntVec3 cell, Rot4 rot, Map map, Predicate<IntVec3> allowsCell)
        {
            object[] args = { cell, rot, map, null };
            if (!(bool)stairGeometry.Invoke(null, args)) return false;
            object shape = args[3];
            if (!allowsCell((IntVec3)stairExit.GetValue(shape))) return false;
            foreach (IntVec3 part in (CellRect)stairFootprint.GetValue(shape))
                if (!allowsCell(part)) return false;
            return ((List<IntVec3>)stairWell.GetValue(shape)).TrueForAll(allowsCell);
        }

        private static bool ElevatorFits(IntVec3 cell, Rot4 rot, Map map, Predicate<IntVec3> allowsCell)
        {
            int floor = ProjectZAdapter.FloorOf(cell, map);
            int count = ProjectZAdapter.FloorCount(map);
            IntVec3 shaft = ProjectZAdapter.GroundCellOf(cell, map);
            if (!shaft.IsValid || floor < 0 || floor >= count - 1) return false;
            IntVec3 door = shaft + rot.FacingCell;
            // The shaft can serve more floors after construction if an obstruction is removed.
            for (int level = floor; level < count; level++)
                if (!allowsCell(ProjectZAdapter.CellOnFloor(shaft, level, map))
                    || !allowsCell(ProjectZAdapter.CellOnFloor(door, level, map))) return false;
            return true;
        }

        private static FieldInfo Field(Type type, string name, Type fieldType)
        {
            FieldInfo field = type.GetField(name);
            return field?.FieldType == fieldType ? field : throw new MissingFieldException(type.FullName, name);
        }
    }
}
