using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal static class VehicleMapBridge
    {
        private static readonly Func<Thing, Map> BaseMap;
        private static readonly Func<Thing, IntVec3> Position;
        private static readonly Func<Map, bool, HashSet<Map>> OtherMaps;
        private static readonly Func<IntVec3, Thing, Map, bool, Func<IntVec3, bool>, bool> Sight;
        private static readonly Func<Map, VehiclePawn> Parent;
        private static readonly Func<Map, IntVec3, IntVec3, bool> SameBand;
        private static readonly Func<Thing, Map> TargetMap;
        private delegate bool TryGetDestination(Pawn pawn, out Map map, out IntVec3 cell);
        private static readonly TryGetDestination ExodusTarget;

        // VF needs to issue the original order for ramps and seamless map transfers.
        internal static bool CrossesMap(VehiclePawn vehicle) =>
            InteriorDestination(vehicle) != null ||
            (ExodusTarget != null && ExodusTarget(vehicle, out var map, out _) && map != vehicle.Map);

        internal static Map InteriorDestination(VehiclePawn vehicle) =>
            TargetMap?.Invoke(vehicle) is Map target && target != vehicle.Map &&
            (Parent?.Invoke(target) != null || Parent?.Invoke(vehicle.Map) != null) ? target : null;

#if !NETFRAMEWORK
        internal static Rot8 DestinationRotation(Map map, Rot8 rotation) =>
            rotation.IsValid && Parent(map) is VehiclePawn carrier
                ? new Rot8(Rot8.FromIntClockwise((rotation.AsIntClockwise - carrier.FullRotation.AsIntClockwise + 8) % 8))
                : rotation;
#endif

        // RimExodus gives only the first Goto a transit tag. The continuation starts
        // synchronously on the other map while VF is still finishing the transfer.
        [ThreadStatic] private static Pawn resuming;
        internal static bool IsTransfer(VehiclePawn vehicle) =>
            vehicle == resuming || vehicle.CurJob?.dutyTag is "RimExodus.Transit" or "RimExodus.AiTransit";

        internal static void PatchTransfers(Harmony harmony)
        {
            if (ExodusTarget != null &&
                AccessTools.Method("RimExodus.SeamlessTransferGrants:ContinueBridgeMove") is { } resume)
                harmony.Patch(resume, prefix: new HarmonyMethod(typeof(VehicleMapBridge), nameof(BeginTransfer)),
                    finalizer: new HarmonyMethod(typeof(VehicleMapBridge), nameof(EndTransfer)));
        }

        private static void BeginTransfer(Pawn __0, out Pawn __state)
        {
            __state = resuming;
            resuming = __0;
        }

        private static void EndTransfer(Pawn __state) => resuming = __state;

        // AASB ramps connect distant bands of one map through VF's path nodes.
        internal static bool HasBands => SameBand != null;
        internal static bool CrossesFloor(VehiclePawn vehicle, IntVec3 cell) =>
            SameBand != null && vehicle.Map != null && !SameBand(vehicle.Map, vehicle.Position, cell);

        private static Func<IntVec3, Map, List<Thing>> ThingsAcrossMaps;
        private static Func<Thing, Bounds> BoundsFor;

        private static FastInvokeHandler LeadShift;
        private static Func<VehiclePawn, float> FullAngle;

        internal static void PatchPassengerLead(Harmony harmony, Type report)
        {
            var lead = AccessTools.Method(report, "GetRandLeadVec", Type.EmptyTypes);
            var shift = AccessTools.PropertyGetter(report, "leadShift");
            if (lead?.ReturnType != typeof(Vector2) || shift?.ReturnType != typeof(float) ||
                AccessTools.Field(report, "target")?.FieldType != typeof(LocalTargetInfo) ||
                AccessTools.Field(report, "blindFiring")?.FieldType != typeof(bool) ||
                AccessTools.Field(report, "shotSpeed")?.FieldType != typeof(float) ||
                AccessTools.Field(report, "shotDist")?.FieldType != typeof(float) ||
                AccessTools.Field(report, "leadDistInt")?.FieldType != typeof(float)) return;
            if (Active) FullAngle = Bind<Func<VehiclePawn, float>>(BaseMap.Method.DeclaringType, "get_FullAngle");
            LeadShift = MethodInvoker.GetHandler(shift);
            harmony.Patch(lead, postfix: new HarmonyMethod(typeof(VehicleMapBridge), nameof(AddPassengerLead)));
        }

        private static void AddPassengerLead(object __instance, LocalTargetInfo ___target,
            bool ___blindFiring, float ___shotSpeed, float ___shotDist, ref float ___leadDistInt, ref Vector2 __result)
        {
            if (___blindFiring || !float.IsFinite(___shotSpeed) || ___shotSpeed <= 0f || !float.IsFinite(___shotDist) || ___shotDist <= 0f ||
                !(___target.Thing is Pawn pawn) || !pawn.Spawned) return;
            var vehicle = pawn as VehiclePawn;
            if (vehicle != null && __result.sqrMagnitude > 0f) return;
            var carrier = vehicle ?? (FullAngle != null ? Parent(pawn.Map) : null);
            if (carrier == null || !VehiclePhysicsEngine.TryGetVelocity(carrier, out var center, out var velocity)) return;

            // CE reports walking direction in the interior grid.
            if (__result.sqrMagnitude > 0f)
            {
                var walk = new Vector3(__result.x, 0f, __result.y).RotatedBy(FullAngle(carrier));
                __result = new Vector2(walk.x, walk.z);
            }
            if (vehicle == null)
            {
                var offset = pawn.DrawPos;
                float yaw = VehiclePhysicsEngine.GetBody(carrier).YawRateDeg * Mathf.Deg2Rad;
                velocity += new Vector2(offset.z - center.y, center.x - offset.x) * yaw;
            }
            if (velocity.sqrMagnitude < 0.0001f) return;

            // Keep CE's own walking lead and use its accuracy and visibility penalties for the ride.
            float distance = velocity.magnitude * (___shotDist / ___shotSpeed);
            float previous = ___leadDistInt;
            ___leadDistInt = distance;
            float error;
            try { error = (float)LeadShift(__instance, Array.Empty<object>()); }
            finally { ___leadDistInt = previous; }
            __result += velocity.normalized * (distance + Rand.Range(-error, error));
        }


        internal static void PatchCoverHeight(Harmony harmony)
        {
            if (!Active || AccessTools.TypeByName("VehicleMapFramework.VMF_HarmonyPatches.Patch_ProjectileCE_RayCast") == null) return;
            var tracker = AccessTools.TypeByName("CombatExtended.LightingTracker");
            var utility = AccessTools.TypeByName("CombatExtended.CE_Utility");
            if (tracker == null || utility == null || !typeof(MapComponent).IsAssignableFrom(tracker)) return;
            var height = AccessTools.Method(tracker, "HighestCoverAt", new[] { typeof(IntVec3) });
            if (height?.ReturnType != typeof(float) || height.IsStatic) return;
            ThingsAcrossMaps = Bind<Func<IntVec3, Map, List<Thing>>>(BaseMap.Method.DeclaringType, "GetThingListAcrossMaps");
            BoundsFor = Bind<Func<Thing, Bounds>>(utility, "GetBoundsFor");
            var add = AccessTools.Method("VehicleMapFramework.VMF_HarmonyPatches.Patch_ProjectileCE_RayCast:AddThingList");
            if (ThingsAcrossMaps == null || BoundsFor == null || OtherMaps == null || add == null) return;
            harmony.Patch(height, postfix: new HarmonyMethod(typeof(VehicleMapBridge), nameof(IncludeInteriorHeight)));
            harmony.Patch(add, postfix: new HarmonyMethod(typeof(VehicleMapBridge), nameof(IncludeOccupants)));
            var changed = AccessTools.Method(typeof(MapPawns), "DoListChangedNotifications");
            if (changed != null && AccessTools.Field(typeof(MapPawns), "map")?.FieldType == typeof(Map))
                harmony.Patch(changed, postfix: new HarmonyMethod(typeof(VehicleMapBridge), nameof(InvalidateOccupants)));
        }

        private static void InvalidateOccupants(Map ___map)
        {
            // A pawn can leave one interior and enter another during the same tick.
            if (Parent(___map)?.Map is Map map && Occupants.TryGetValue(map, out var index))
                index.Invalidate();
        }

        // A rotated cell can round back to an adjacent seat. Index occupants by their
        // actual CE bounds once per tick, leaving intersection tests to CE.
        private sealed class OccupantIndex
        {
            private int tick = -1;
            private readonly Dictionary<IntVec3, int> heads = new();
            private readonly List<(Pawn pawn, float height, int next)> entries = new();

            public void Invalidate() => tick = -1;

            public void Include(Map map, IntVec3 cell, List<Thing> targets, ref float height)
            {
                if (tick != GenTicks.TicksGame)
                {
                    tick = GenTicks.TicksGame;
                    heads.Clear();
                    entries.Clear();
                    foreach (var interior in OtherMaps(map, false))
                    {
                        var carrier = Parent(interior);
                        if (carrier == null || !carrier.Spawned || carrier.Map != map) continue;
                        foreach (var pawn in interior.mapPawns.AllPawnsSpawned)
                        {
                            var bounds = BoundsFor(pawn);
                            var c = bounds.center.ToIntVec3();
                            heads.TryGetValue(c, out int next);
                            entries.Add((pawn, bounds.size.y, next));
                            heads[c] = entries.Count;
                        }
                    }
                }
                heads.TryGetValue(cell, out int index);
                while (index != 0)
                {
                    var entry = entries[index - 1];
                    index = entry.next;
                    if (!entry.pawn.Spawned || Parent(entry.pawn.Map)?.Map != map) continue;
                    height = Mathf.Max(height, entry.height);
                    if (targets != null && !targets.Contains(entry.pawn)) targets.Add(entry.pawn);
                }
            }
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Map, OccupantIndex> Occupants = new();

        private static void IncludeOccupants(List<Thing> __0, Map __1, IntVec3 __2, List<Thing> __result)
        {
            // VMF returns its input unchanged if there are no vehicle maps.
            if (ReferenceEquals(__0, __result) || Parent(__1) != null) return;
            float unused = 0f;
            Occupants.GetOrCreateValue(__1).Include(__1, __2, __result, ref unused);
        }

        // CE skips narrow-phase collision before VMF can add occupants to the cell.
        private static void IncludeInteriorHeight(MapComponent __instance, IntVec3 __0, ref float __result)
        {
            var map = __instance.map;
            if (map == null || Parent(map) != null || !__0.InBounds(map)) return;
            if (OtherMaps(map, false).Count == 0) return;
            Occupants.GetOrCreateValue(map).Include(map, __0, null, ref __result);
            var things = ThingsAcrossMaps(__0, map);
            for (int i = map.thingGrid.ThingsListAtFast(__0).Count; i < things.Count; i++)
            {
                var thing = things[i];
                if (thing is Pawn || thing.def.Fillage != FillCategory.None)
                    __result = Mathf.Max(__result, BoundsFor(thing).size.y);
            }
        }

        static VehicleMapBridge()
        {
            if (AccessTools.TypeByName("AsAboveSoBelow.ABBands") is Type bands)
                SameBand = Bind<Func<Map, IntVec3, IntVec3, bool>>(bands, "SameBand");
            if (AccessTools.TypeByName("VehicleMapFramework.TargetMapUtility") is Type targets)
                TargetMap = Bind<Func<Thing, Map>>(targets, "get_TargetMap");
            if (AccessTools.TypeByName("RimExodus.SeamlessCommandTargets") is Type commands)
                ExodusTarget = Bind<TryGetDestination>(commands, "TryGet");

            var utility = AccessTools.TypeByName("VehicleMapFramework.VehicleMapUtility");
            if (utility == null) return;
            var sight = AccessTools.TypeByName("VehicleMapFramework.GenSightOnVehicle");
            if (sight == null) return;
            Position = Bind<Func<Thing, IntVec3>>(utility, "get_PositionOnBaseMapSpawned");
            Sight = Bind<Func<IntVec3, Thing, Map, bool, Func<IntVec3, bool>, bool>>(sight, "LineOfSightToThing");
            Parent = Bind<Func<Map, VehiclePawn>>(utility, "get_ParentVehicle");
            if (Position == null || Sight == null || Parent == null) return;
            BaseMap = Bind<Func<Thing, Map>>(utility, "BaseMap");
            if (BaseMap == null) return;
            OtherMaps = Bind<Func<Map, bool, HashSet<Map>>>(utility, "BaseMapAndVehicleMaps");
        }

        private static T Bind<T>(Type type, string name) where T : Delegate
        {
            var method = AccessTools.Method(type, name, Array.ConvertAll(typeof(T).GetMethod("Invoke").GetParameters(), p => p.ParameterType));
            return method == null ? null : Delegate.CreateDelegate(typeof(T), method, false) as T;
        }

        // VMF reuses numbered definitions for different ships. Keep settings on the stable parent.
        private static readonly Lazy<Dictionary<VehicleDef, VehicleDef>> ModelParents = new(() =>
        {
            var parents = new Dictionary<VehicleDef, VehicleDef>();
            var manager = AccessTools.TypeByName("VehicleMapFramework.UniqueVehicleManager");
            if (manager?.GetProperty("PlaceholderDefs")?.GetValue(null) is Dictionary<VehicleDef, List<VehicleDef>> pools)
                foreach (var pool in pools)
                    foreach (var child in pool.Value) parents[child] = pool.Key;
            return parents;
        });

        internal static VehicleDef SettingsModel(VehicleDef def) =>
            def != null && Active && ModelParents.Value.TryGetValue(def, out var parent) ? parent : def;

        internal static bool Active => BaseMap != null;

        internal static bool IsInteriorEnemy(Thing thing, VehiclePawn self) =>
            Parent(thing.Map) != self && thing.HostileTo(self);

        internal static bool OnMap(Thing thing, Map map) =>
            map != null && (thing.Map == map || (Active && BaseMap(thing) == map && Position(thing).InBounds(map)));

        internal static IntVec3 Cell(Thing thing, Map map) =>
            thing.Map == map ? thing.Position : Position(thing);

        internal static bool CanSee(IntVec3 origin, Thing thing, Map map) =>
            BaseMap != null ? Sight(origin, thing, map, true, null) :
                GenSight.LineOfSight(origin, thing.Position, map, skipFirstCell: true);

        internal static void AddInteriorTargets(VehiclePawn vehicle, CellRect box, List<Thing> results)
        {
            Map map = vehicle.Map;
            var others = OtherMaps?.Invoke(map, false);
            if (others == null) return;

            // Project each target once. Inverting rounded map cells can miss targets on turns.
            foreach (var interior in others)
            {
                var carrier = Parent(interior);
                if (carrier == null || carrier == vehicle || !carrier.Spawned || carrier.Map != map) continue;
                foreach (var pawn in interior.mapPawns.AllPawnsSpawned)
                    if (!pawn.Dead && !pawn.Downed && InBox(pawn)) results.Add(pawn);
                foreach (var building in interior.listerBuildings.allBuildingsNonColonist)
                    if (building.def.destroyable && building.def.useHitPoints && building.HitPoints > 0 &&
                        !building.def.IsFrame && InBox(building)) results.Add(building);
            }

            bool InBox(Thing thing)
            {
                if (!thing.Spawned || !thing.HostileTo(vehicle) || thing.Position.Fogged(thing.Map)) return false;
                IntVec3 cell = Position(thing);
                return box.Contains(cell) && !cell.Fogged(map);
            }
        }

        internal static List<IAttackTarget> Targets(VehiclePawn vehicle)
        {
            var map = vehicle.Map;
            var targets = map.attackTargetsCache.GetPotentialTargetsFor(vehicle);
            var others = OtherMaps?.Invoke(map, false);
            if (others == null || others.Count == 0) return targets;

            // All maps share one scratch list. Copy before querying the next cache.
            List<IAttackTarget> combined = null;
            foreach (Map other in others)
            {
                if (other == map || Parent(other) == vehicle) continue;
                combined ??= new List<IAttackTarget>(targets);
                combined.AddRange(other.attackTargetsCache.GetPotentialTargetsFor(vehicle));
            }
            return combined ?? targets;
        }
    }
}
