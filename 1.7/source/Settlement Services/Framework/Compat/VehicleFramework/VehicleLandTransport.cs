using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Settlement_Services.Services.Land;
using Verse;

namespace Settlement_Services.Framework.Compat.VehicleFramework
{
    internal sealed partial class VehicleLandTransport : ILandPlotTransport
    {
        private const string Key = LandPlotService.Key;
        private const string FrameworkHarmonyId = "SmashPhil.VehicleFramework";
        private const string HarmonyId = "sk.settlementservices.land.vehicleframework";
        private const string PackingUnavailable = Key + "VehiclePackingUnavailable";
        private const string NoGroundTile = Key + "VehicleNoGroundTile";
        private readonly Type vehicleType = AccessTools.TypeByName("Vehicles.VehiclePawn");
        private readonly Type caravanType = AccessTools.TypeByName("Vehicles.World.VehicleCaravan");
        private FieldInfo pather;
        private PropertyInfo moving;
        private FieldInfo classification;
        private PropertyInfo pathGrid;
        private PropertyInfo pathGridReady;
        private MethodInfo passable;
        private MethodInfo positionManager;
        private PropertyInfo claimants;
        private MethodInfo claimed;
        private MethodInfo landSend;
        private MethodInfo landDebugSend;
        private FieldInfo statHandler;
        private MethodInfo dirtyVehicleStats;
        private FieldInfo widgetTransferables;
        private bool safetyPatches;

        internal bool Available => vehicleType != null || caravanType != null;
        public bool CanOpenPacking => safetyPatches;

        internal void Initialize()
        {
            Bind("visitor movement", () =>
            {
                pather = Field(caravanType, "vehiclePather");
                moving = Property(pather.FieldType, "Moving");
            });
            Bind("ground travel", () =>
            {
                Type def = TypeNamed("Vehicles.VehicleDef");
                classification = Field(def, "type");
                Type grid = TypeNamed("Vehicles.World.WorldVehiclePathGrid");
                pathGrid = Property(grid, "Instance");
                pathGridReady = Property(grid, "Initialized");
                passable = Method(grid, "Passable", typeof(PlanetTile), def);
            });
            Bind("map position claims", () =>
            {
                Type manager = TypeNamed("Vehicles.VehiclePositionManager");
                var extension = TypeNamed("SmashTools.ComponentCache");
                positionManager = extension.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Single(method => method.Name == "GetDetachedMapComponent" && method.IsGenericMethodDefinition
                        && method.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(new[] { typeof(Map) }))
                    .MakeGenericMethod(manager);
                claimants = Property(manager, "AllClaimants");
                claimed = Method(manager, "PositionClaimed", typeof(IntVec3));
            });
            Bind("transfer custody", BindCustody);
            Bind("plot arrival", BindEntry);
            Bind("plot departure", BindDeparture);
            Bind("plot exit guards", InstallGuards);
            Bind(ExitHarmonyId, InstallExitOrder);
            Bind("vehicle cargo cache", () =>
            {
                statHandler = Field(vehicleType, "statHandler");
                dirtyVehicleStats = Method(statHandler.FieldType, "MarkAllDirty");
            });
        }

        private void Bind(string operation, Action bind)
        {
            try { bind(); }
            catch (Exception ex) { Report(operation, ex); }
        }

        private void Report(string operation, Exception ex) => Log.ErrorOnce(
            $"[Settlement Services] Vehicle Framework {ModLister.GetModWithIdentifier(FrameworkHarmonyId)?.ModVersion} "
            + $"(assembly {(vehicleType ?? caravanType)?.Assembly.GetName().Version}), {operation}: {ex}",
            Gen.HashCombineInt(0x3B560DA, operation.GetHashCode()));

        private static Type TypeNamed(string name) => AccessTools.TypeByName(name) ?? throw new TypeLoadException(name);

        private static FieldInfo Field(Type type, string name) =>
            AccessTools.Field(type, name) ?? throw new MissingFieldException(type.FullName, name);

        private static PropertyInfo Property(Type type, string name) =>
            AccessTools.Property(type, name) ?? throw new MissingMemberException(type.FullName, name);

        private static MethodInfo Method(Type type, string name, params Type[] parameters) =>
            AccessTools.Method(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);

        public bool Handles(Caravan caravan) => caravanType?.IsInstanceOfType(caravan) == true;
        public bool IsVehicle(Pawn pawn) => vehicleType?.IsInstanceOfType(pawn) == true;

        public IEnumerable<Pawn> Occupants(Pawn vehicle) => HeldThings(vehicle).OfType<Pawn>();

        public IEnumerable<Pawn> Members(Caravan caravan) =>
            caravan.pawns.InnerListForReading.SelectMany(pawn => Occupants(pawn).Prepend(pawn)).Distinct();

        public IEnumerable<Pawn> PlotVehicles(Map map)
        {
            IEnumerable<Pawn> vehicles = map.mapPawns.AllPawns.Where(IsVehicle).ToArray();
            return vehicles.Concat(MapClaimants(map)).Distinct()
                .Where(pawn => pawn is { Dead: false, Destroyed: false } && pawn.MapHeld == map);
        }

        public HashSet<IntVec3> ClaimedCells(Map map, CellRect ground)
        {
            var vehicles = PlotVehicles(map).Where(pawn => pawn.Spawned).ToList();
            if (vehicles.Count == 0) return new HashSet<IntVec3>();
            try
            {
                if (claimed != null && positionManager.Invoke(null, new object[] { map }) is { } manager)
                    return ground.Cells.Where(cell => (bool)claimed.Invoke(manager, new object[] { cell })).ToHashSet();
            }
            catch (Exception ex)
            {
                Report("reading claimed plot cells", ex);
            }
            return vehicles.SelectMany(pawn => pawn.OccupiedRect().Cells).Where(ground.Contains).ToHashSet();
        }

        private IEnumerable<Pawn> MapClaimants(Map map)
        {
            if (positionManager == null || claimants == null) return Enumerable.Empty<Pawn>();
            try
            {
                return positionManager.Invoke(null, new object[] { map }) is { } manager
                    ? ((IEnumerable<Pawn>)claimants.GetValue(manager)).ToArray() : Enumerable.Empty<Pawn>();
            }
            catch (Exception ex)
            {
                Report("reading plot claims", ex);
                return Enumerable.Empty<Pawn>();
            }
        }

        private static IEnumerable<Thing> HeldThings(IThingHolder root)
        {
            var holders = new Queue<IThingHolder>();
            var seenHolders = new HashSet<IThingHolder>();
            var seenThings = new HashSet<Thing>();
            var children = new List<IThingHolder>();
            holders.Enqueue(root);
            while (holders.TryDequeue(out IThingHolder holder))
            {
                if (!seenHolders.Add(holder)) continue;
                if (holder.GetDirectlyHeldThings() is { } things)
                    foreach (Thing thing in things)
                        if (seenThings.Add(thing)) yield return thing;
                children.Clear();
                holder.GetChildHolders(children);
                foreach (IThingHolder child in children) holders.Enqueue(child);
            }
        }

        public string VisitorBlock(Caravan caravan)
        {
            if (moving == null) return Key + "VehicleVisitUnavailable";
            try
            {
                if (pather.GetValue(caravan) is not { } follower) return Key + "VehicleVisitUnavailable";
                if ((bool)moving.GetValue(follower)) return "SettlementServices.Error.CollectCaravanMoving";
                var direct = caravan.pawns.InnerListForReading;
                if (!direct.Any(IsVehicle) || direct.Any(pawn => !ValidMember(pawn)
                    || pawn.holdingOwner != caravan.pawns || !caravan.pawns.Contains(pawn) || pawn.Spawned))
                    return Key + "VehicleVisitUnavailable";
                return null;
            }
            catch (Exception ex)
            {
                Report("reading visitor movement and custody", ex);
                return Key + "VehicleVisitUnavailable";
            }
        }

        private static bool ValidMember(Pawn pawn) => pawn is { Dead: false, Destroyed: false, inventory: not null };

        public string ResolveEntry(Caravan caravan, PlanetTile anchor, bool exact, out PlanetTile tile)
        {
            tile = anchor;
            if (!entryBound || !custodyBound || !safetyPatches) return Key + "VehicleArrivalUnavailable";
            return ResolveGroundTile(caravan.pawns.InnerListForReading.Where(IsVehicle).ToList(), anchor, exact, out tile);
        }

        private string ResolveGroundTile(List<Pawn> vehicles, PlanetTile anchor, bool exact, out PlanetTile tile)
        {
            tile = anchor;
            if (passable == null) return Key + "VehiclePathingUnavailable";
            try
            {
                if (vehicles.Count == 0 || vehicles.Any(vehicle => !IsGroundVehicle(vehicle)))
                    return Key + "VehicleGroundOnly";
                object grid = pathGrid.GetValue(null);
                if (grid == null || !(bool)pathGridReady.GetValue(grid)) return Key + "VehiclePathingUnavailable";
                ThingDef[] defs = vehicles.Select(vehicle => vehicle.def).Distinct().ToArray();
                bool Passable(PlanetTile candidate) => LandPlotTravel.CanUseTile(candidate)
                    && defs.All(def => (bool)passable.Invoke(grid, new object[] { candidate, def }));

                if (Passable(anchor)) return null;
                if (!exact)
                {
                    if (LandPlotTravel.TileExists(anchor) && anchor.LayerDef.canFormCaravans && !anchor.LayerDef.isSpace
                        && GenWorldClosest.TryFindClosestTile(anchor, Passable, out tile))
                        return null;
                    tile = Find.Maps.Where(map => map.IsPlayerHome).Select(map => map.Tile)
                        .FirstOrDefault(Passable, PlanetTile.Invalid);
                    if (tile.Valid) return null;
                }
                return NoGroundTile;
            }
            catch (Exception ex)
            {
                Report("resolving a ground tile", ex);
                return Key + "VehiclePathingUnavailable";
            }
        }

        private bool IsGroundVehicle(Pawn vehicle) =>
            classification.GetValue(vehicle.def)?.ToString() is "Land" or "Universal";

        public Pawn PayoutCarrier(Thing stack, Caravan caravan, List<Pawn> candidates)
        {
            if (caravan.MassUsage + stack.GetStatValue(StatDefOf.Mass) * stack.stackCount > caravan.MassCapacity)
                return null;
            var eligible = candidates.Where(pawn => MassUtility.CanEverCarryAnything(pawn)
                && !MassUtility.WillBeOverEncumberedAfterPickingUp(pawn, stack, stack.stackCount)
                && pawn.inventory.innerContainer.CanAcceptAnyOf(stack, canMergeWithExistingStacks: false)).ToList();
            if (eligible.Count == 0) return null;
            return CaravanInventoryUtility.FindPawnToMoveInventoryTo(stack, eligible, null);
        }

        public void Recache(Caravan caravan)
        {
            RefreshVehicleCargo(caravan.pawns.InnerListForReading);
            recacheVehicles?.Invoke(caravan, null);
            recacheStats?.Invoke(caravan, null);
            caravan.RecacheInventory();
        }

        private void RefreshVehicleCargo(IEnumerable<Pawn> pawns)
        {
            if (dirtyVehicleStats == null) return;
            foreach (Pawn vehicle in pawns.Where(IsVehicle))
                dirtyVehicleStats.Invoke(statHandler.GetValue(vehicle), null);
        }

        private void InstallGuards()
        {
            var harmony = new Harmony(HarmonyId);
            try
            {
                var launcher = TypeNamed("Vehicles.CompVehicleLauncher");
                active = this;
                var launch = launcher.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                    .Single(method => method.Name == "Launch" && method.GetParameters().Length == 2);
                harmony.Patch(launch, prefix: Guard(nameof(AllowLaunch)));
                harmony.Patch(Method(launcher, "CanLaunchWithCargoCapacity", typeof(string).MakeByRefType()),
                    prefix: Guard(nameof(AllowLaunchCommand)));
                harmony.Patch(Method(vehicleType, "ExitMap", typeof(bool), typeof(Rot4)), prefix: Guard(nameof(AllowEdgeExit)));
                harmony.Patch(Method(typeof(CaravanExitMapUtility), "CanExitMapAndJoinOrCreateCaravanNow", typeof(Pawn)),
                    prefix: Guard(nameof(AllowEdgeJoin)));
                harmony.Patch(Method(TypeNamed("Vehicles.Patch_CaravanFormation"), "CanVehicleExitMapAndJoinOrCreateCaravanNow",
                    typeof(Pawn), typeof(bool).MakeByRefType()), prefix: Guard(nameof(AllowFrameworkEdgeJoin)));
                harmony.Patch(Method(typeof(CaravanExitMapUtility), "ExitMapAndJoinOrCreateCaravan", typeof(Pawn), typeof(Rot4)),
                    prefix: Guard(nameof(AllowEdgeFormation)));
                harmony.Patch(Method(typeof(WorldObjectsHolder), nameof(WorldObjectsHolder.Add), typeof(WorldObject)),
                    prefix: Guard(nameof(CaptureNewCaravan)));
                InstallPackingWidgetHooks(harmony);
                landSend = Method(typeof(Dialog_FormCaravan), "TrySend");
                landDebugSend = Method(typeof(Dialog_FormCaravan), "DebugTryFormCaravanInstantly");
                safetyPatches = true;
            }
            catch
            {
                harmony.UnpatchAll(HarmonyId);
                throw;
            }
        }

        private void InstallPackingWidgetHooks(Harmony harmony)
        {
            Type widget = TypeNamed("Vehicles.World.TransferableVehicleWidget");
            widgetTransferables = Field(Field(widget, "vehicleSection").FieldType, "transferables");
            Type grid = TypeNamed("Vehicles.World.WorldVehiclePathGrid");
            MethodInfo passableAt = Method(grid, "Passable", typeof(PlanetTile), TypeNamed("Vehicles.VehicleDef"));
            var pathCheck = new HarmonyMethod(typeof(VehicleLandTransport), nameof(CheckPackingWidgetTile))
            {
                innerTarget = new InnerTarget(passableAt)
            };
            harmony.CreateProcessor(Method(widget, "Init")).AddInnerPrefix(pathCheck).Patch();

            // The map overload also disables the vehicle checkbox when it cannot drive to an edge.
            var constructor = widget.GetConstructor(new[] { typeof(List<TransferableOneWay>), typeof(List<TransferableOneWay>), typeof(Map) })
                ?? throw new MissingMethodException(widget.FullName, ".ctor(List<TransferableOneWay>, List<TransferableOneWay>, Map)");
            var edgeCheck = new HarmonyMethod(typeof(VehicleLandTransport), nameof(AllowPackingWithoutMapEdge))
            {
                innerTarget = new InnerTarget(Method(TypeNamed("Vehicles.VehicleReachabilityUtility"), "CanReachVehicleMapEdge", vehicleType))
            };
            harmony.CreateProcessor(constructor).AddInnerPrefix(edgeCheck).Patch();
        }

        private static bool CheckPackingWidgetTile(ThingDef __1, [HarmonyOuter] object ___vehicleSection, ref bool __result)
        {
            var transferables = (List<TransferableOneWay>)active.widgetTransferables.GetValue(___vehicleSection);
            Pawn vehicle = transferables.Select(item => item.AnyThing).OfType<Pawn>().FirstOrDefault(pawn => pawn.def == __1);
            var parent = SettlementLandMapParent.For(vehicle?.MapHeld);
            if (parent == null) return true;
            // Check each card's eligibility. The send hook checks whether the full selection shares a tile.
            __result = active.ResolveGroundTile(new List<Pawn> { vehicle }, parent.departureTile, false, out _) == null;
            return false;
        }

        private static bool AllowPackingWithoutMapEdge(Pawn __0, ref bool __result)
        {
            if (!SettlementLandMapParent.IsPlot(__0.MapHeld)) return true;
            __result = true;
            return false;
        }

        private static HarmonyMethod Guard(string name) => new(typeof(VehicleLandTransport), name)
        {
            priority = Priority.First, before = new[] { FrameworkHarmonyId }
        };

        private bool PackingHookInstalled(MethodBase target)
        {
            var prefixes = target == null ? null : Harmony.GetPatchInfo(target)?.Prefixes;
            if (prefixes != null
                && prefixes.Any(patch => patch.owner == LandPlotPatches.HarmonyId && patch.before.Contains(FrameworkHarmonyId))
                && prefixes.Any(patch => patch.owner == FrameworkHarmonyId)) return true;
            Report("verifying packing hook " + target?.Name, new InvalidOperationException("Packing prefix owners or ordering changed."));
            return false;
        }

        private static VehicleLandTransport active;

        private static bool AllowLaunch(ThingComp __instance)
        {
            if (!SettlementLandMapParent.IsPlot(__instance.parent.MapHeld)) return true;
            LandPlotService.Reject(Key + "VehicleGroundOnly");
            return false;
        }

        private static bool AllowLaunchCommand(ThingComp __instance, ref bool __result, ref string __0)
        {
            if (!SettlementLandMapParent.IsPlot(__instance.parent.MapHeld)) return true;
            __result = false;
            __0 = (Key + "VehicleGroundOnly").Translate();
            return false;
        }

        private static bool AllowEdgeExit(Pawn __instance, bool __0) =>
            !__0 || !SettlementLandMapParent.IsPlot(__instance.MapHeld);

        private static bool AllowEdgeJoin(Pawn __0, ref bool __result)
        {
            if (active?.IsVehicle(__0) != true || !SettlementLandMapParent.IsPlot(__0.MapHeld)) return true;
            __result = false;
            return false;
        }

        private static bool AllowFrameworkEdgeJoin(Pawn __0, ref bool __1) => AllowEdgeJoin(__0, ref __1);

        private static bool AllowEdgeFormation(Pawn __0) =>
            active?.IsVehicle(__0) != true || !SettlementLandMapParent.IsPlot(__0.MapHeld);
    }
}
