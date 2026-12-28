using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    /// <summary>
    /// Continuous 2D rigid-body inertia, Tracked (Differential Drive) &amp; Wheeled (Ackermann Pure Pursuit)
    /// kinematics, orthogonal Avoid/Crush + Stop/FullSpeed + Multi-Leg Queue + Smart Auto-Reverse navigation,
    /// and CE-height-aware physical collision/overrun simulation for land vehicles.
    /// </summary>
    public static partial class VehiclePhysicsEngine
    {
        private const float FixedDt = 1f / 60f;
        internal const float WheelGripLimit = 2.45f;
        internal const float BaseParkingSpeed = 1.8f;

        private static readonly ConditionalWeakTable<VehiclePawn, VehiclePhysicsBody> Bodies = new();
        private static readonly List<Thing> ScratchCollisionTargets = new(32);

        private static readonly List<VehicleNavLeg> ScratchManeuverLegs = new(4);
        private static readonly float[] WallNudgeTries = { 0.85f, 0.50f };

        private static readonly AccessTools.FieldRef<VehicleTweener, VehiclePawn> RefTweenerVehicle =
            AccessTools.FieldRefAccess<VehicleTweener, VehiclePawn>("vehicle");
        private static readonly AccessTools.FieldRef<VehicleTweener, Vector3> RefTweenerPos =
            AccessTools.FieldRefAccess<VehicleTweener, Vector3>("tweenedPos");
        private static readonly AccessTools.FieldRef<VehicleTweener, Vector3> RefTweenerLastPos =
            AccessTools.FieldRefAccess<VehicleTweener, Vector3>("lastTickSpringPos");
        private static readonly AccessTools.FieldRef<VehicleTweener, int> RefTweenerLastFrame =
            AccessTools.FieldRefAccess<VehicleTweener, int>("lastDrawFrame");

        private static readonly AccessTools.FieldRef<VehiclePathFollower, Rot8> RefPatherEndRot =
            AccessTools.FieldRefAccess<VehiclePathFollower, Rot8>("endRot");
        private static readonly AccessTools.FieldRef<VehiclePathFollower, LocalTargetInfo> RefPatherDest =
            AccessTools.FieldRefAccess<VehiclePathFollower, LocalTargetInfo>("destination");

        [ThreadStatic] private static (VehiclePathFollower Pather, IntVec3 Cell, Rot8 Rotation) pendingOrder;
        private static Action<VehiclePathFollower> DelegatePatherArrived;
        private static readonly Type UtilityVehicle = AccessTools.TypeByName("UtilityVehicles.CompUtilityVehicle");
        private static readonly System.Reflection.MethodInfo AutoDriving = UtilityVehicle?.GetProperty("IsAutoDriving", AccessTools.all)?.GetGetMethod(true);
        private static readonly Type WorkTrips = AccessTools.TypeByName("WOR.Wheels");
        private static readonly System.Reflection.MethodInfo TripOfVehicle = WorkTrips?.GetMethod("TripOfVehicle", new[] { typeof(Pawn) });
        private static bool internalStopDeadGuard;
        private static bool internalVfMovingCheckGuard;
        private static bool inJobGiverAwaitOrders;
        private static int physicsEnabledEpoch = 1;
        private static bool lastObservedEnabled = true;

        private struct CachedVehicleFootprint
        {
            public int VehicleId;
            public Vector2 Pos;
            public Vector2 Right;
            public Vector2 Forward;
            public float HalfW;
            public float HalfL;
            public float MaxRadSq;
        }

        private static readonly CachedVehicleFootprint[] CachedFootprints = new CachedVehicleFootprint[64];
        private static int cachedFootprintCount;
        private static int cachedFootprintFrame = -1;
        private static int cachedFootprintMapId = -1;
        private static float cachedFootprintMinX, cachedFootprintMaxX, cachedFootprintMinZ, cachedFootprintMaxZ;

        public static bool Enabled => SmoothVehicleMod.Settings.PhysicsActive;

        private sealed class MapVehicles
        {
            internal readonly List<VehiclePawn> Vehicles = new();
            internal int? Revision;
            internal Dictionary<int, VehiclePawn> ById;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Map, MapVehicles> byMap = new();

        internal static List<VehiclePawn> VehiclesOn(Map map)
        {
            var cache = byMap.GetOrCreateValue(map);
            int revision = map.listerThings.StateHashOfGroup(ThingRequestGroup.Pawn);
            if (cache.Revision != revision)
            {
                cache.Vehicles.Clear();
                cache.ById?.Clear();
                var pawns = map.listerThings.ThingsInGroup(ThingRequestGroup.Pawn);
                for (int i = 0; i < pawns.Count; i++)
                    if (pawns[i] is VehiclePawn vehicle) cache.Vehicles.Add(vehicle);
                cache.Revision = revision;
            }
            return cache.Vehicles;
        }

        internal static VehiclePawn VehicleById(Map map, int id)
        {
            var vehicles = VehiclesOn(map);
            if (vehicles.Count == 0) return null;
            var index = byMap.GetOrCreateValue(map).ById ??= new Dictionary<int, VehiclePawn>();
            if (index.Count == 0)
                foreach (var v in vehicles) index[v.thingIDNumber] = v;
            return index.TryGetValue(id, out var vehicle) && vehicle.Spawned ? vehicle : null;
        }

        internal static void ClearSessionState()
        {
            foreach (var job in networkRoutes)
                if (job.Request != null) ReleasePath(job.Key, job.Request);
            networkRoutes.Clear();
            activeSearches.Clear();
            pauseStart = pausedTime = 0;
            byMap.Clear();
            ScratchCollisionTargets.Clear();
            ScratchManeuverLegs.Clear();
            cachedFootprintCount = 0;
            cachedFootprintFrame = -1;
            cachedFootprintMapId = -1;
            inJobGiverAwaitOrders = false;
            lastObservedEnabled = Enabled;
            physicsEnabledEpoch++;
        }

        private static bool IsVanillaVfMoving(VehiclePathFollower pather)
        {
            if (pather == null)
            {
                return false;
            }
            internalVfMovingCheckGuard = true;
            try
            {
                return pather.Moving;
            }
            finally
            {
                internalVfMovingCheckGuard = false;
            }
        }

        internal static void StopVfPathSilently(VehiclePathFollower pather)
        {
            if (pather == null)
            {
                return;
            }
            internalStopDeadGuard = true;
            try
            {
                pather.StopDead();
            }
            finally
            {
                internalStopDeadGuard = false;
            }
        }

        private static void EnsureEnabledEpochSynced()
        {
            if (Enabled != lastObservedEnabled)
            {
                OnPhysicsEnabledChanged(Enabled);
            }
        }

        public static void OnPhysicsEnabledChanged(bool enabled) => OnPhysicsEnabledChanged(enabled, null);

        internal static void OnPhysicsEnabledChanged(bool enabled, Predicate<VehicleDef> affected, bool driveChanged = false)
        {
            if (affected == null)
            {
                lastObservedEnabled = enabled;
                physicsEnabledEpoch++;
            }

            List<Map> maps = Current.Game?.Maps;
            if (maps == null)
            {
                return;
            }

            for (int m = 0; m < maps.Count; m++)
            {
                IReadOnlyList<Pawn> pawns = maps[m]?.mapPawns?.AllPawnsSpawned;
                if (pawns == null)
                {
                    continue;
                }

                for (int i = 0; i < pawns.Count; i++)
                {
                    if (pawns[i] is not VehiclePawn vehicle || vehicle.Destroyed ||
                        (affected != null && !affected(vehicle.VehicleDef)))
                    {
                        continue;
                    }

                    if (driveChanged)
                    {
                        if (Bodies.TryGetValue(vehicle, out var moving) && moving.Initialized && moving.LastMap == vehicle.Map &&
                            moving.HasActiveOrder && moving.MoveOwner == VehicleMoveOwner.Physics && SupportsPhysics(vehicle))
                        {
                            var leg = moving.CurrentLeg;
                            if (leg.PivotInPlace || leg.ManeuverPoint)
                            {
                                if (leg.PivotInPlace) moving.YawRateDeg = 0f;
                                if (moving.QueuedLegs.Count == 0)
                                {
                                    OrderBrakeStop(vehicle);
                                    continue;
                                }
                                leg = moving.QueuedLegs[0];
                                moving.QueuedLegs.RemoveAt(0);
                            }
                            ActivateLeg(vehicle, moving, leg);
                        }
                        continue;
                    }

                    if (!enabled)
                    {
                        DirectDriving.Release(vehicle);
                        if (Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body))
                        {
                            List<VehicleNavLeg> route = null;
                            bool resumeGoto = body.FromVfGotoJob && vehicle.CurJobDef == JobDefOf.Goto;
                            if (body.Initialized && body.HasContinuousPose && vehicle.Spawned && body.LastMap == vehicle.Map &&
                                !VehicleHeadingEngine.UsesExternalPose(vehicle))
                            {
                                SyncDiscreteVehicleState(vehicle, body);
                                if (body.HasActiveOrder && body.MoveOwner == VehicleMoveOwner.Physics)
                                {
                                    route = new List<VehicleNavLeg>(body.QueuedLegs.Count + 1) { body.CurrentLeg };
                                    route.AddRange(body.QueuedLegs);
                                    route.RemoveAll(leg => leg.PivotInPlace || leg.ManeuverPoint);
                                }
                            }
                            body.Velocity = Vector2.zero;
                            body.ForwardSpeed = 0f;
                            body.LateralSpeed = 0f;
                            body.YawRateDeg = 0f;
                            body.SuspensionOffset = Vector2.zero;
                            body.SuspensionVel = Vector2.zero;
                            body.ResetTransientNavigationState(clearBlockedAndHistory: false);
                            body.MoveOwner = VehicleMoveOwner.None;
                            NotifyMoving(vehicle, body, false);
                            body.HasContinuousPose = false;
                            body.Initialized = false;
                            body.EnabledEpoch = physicsEnabledEpoch;
                            if (route?.Count > 0) ResumeVfRoute(vehicle, route, resumeGoto);
                        }

                        if (vehicle.Spawned && vehicle.DrawTracker?.tweener != null)
                        {
                            Vector3 tc = vehicle.TrueCenter();
                            Vector3 snap = new Vector3(tc.x, vehicle.def.Altitude, tc.z);
                            RefTweenerPos(vehicle.DrawTracker.tweener) = snap;
                            RefTweenerLastPos(vehicle.DrawTracker.tweener) = snap;
                        }
                    }
                    else
                    {
                        if (Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body))
                        {
                            body.Initialized = false;
                            body.HasContinuousPose = false;
                            body.EnabledEpoch = physicsEnabledEpoch;
                            body.ResetTransientNavigationState(clearBlockedAndHistory: false);
                        }

                        if (vehicle.Spawned && SupportsPhysics(vehicle))
                        {
                            if (IsVanillaVfMoving(vehicle.vehiclePather))
                            {
                                VehiclePhysicsBody vfBody = GetBody(vehicle);
                                Vector3 tc = vehicle.TrueCenter();
                                vfBody.Pos = new Vector2(tc.x, tc.z);
                                vfBody.PrevPos = vfBody.Pos;
                                vfBody.HeadingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
                                vfBody.PrevHeadingDeg = vfBody.HeadingDeg;
                                vfBody.Velocity = Vector2.zero;
                                vfBody.ForwardSpeed = 0f;
                                vfBody.LateralSpeed = 0f;
                                vfBody.YawRateDeg = 0f;
                                vfBody.SteerAngleDeg = 0f;
                                vfBody.SuspensionOffset = Vector2.zero;
                                vfBody.SuspensionVel = Vector2.zero;
                                vfBody.MoveOwner = VehicleMoveOwner.VanillaVf;
                                vfBody.HasContinuousPose = false;
                                vfBody.LastMap = vehicle.Map;
                                vfBody.EnabledEpoch = physicsEnabledEpoch;
                                vfBody.Initialized = true;
                            }
                            else
                            {
                                EnsureInitialized(vehicle);
                            }
                        }
                    }
                }
            }
        }

        private static bool ResumeVfRoute(VehiclePawn vehicle, List<VehicleNavLeg> route, bool resumeGoto)
        {
            var pather = vehicle.vehiclePather;
            var first = route[0];
            var rotation = first.HasDestHeading ? Rot8.FromAngle(first.DestHeadingDeg) : Rot8.Invalid;
            if (!vehicle.Drafted || !vehicle.CanMoveFinal)
            {
                if (resumeGoto) pather.PatherFailed();
                return false;
            }
            if (resumeGoto)
            {
                // The current Goto is already waiting for VF's arrival or failure notification.
                pather.SetEndRotation(rotation);
                pather.StartPath(first.Cell, PathEndMode.OnCell);
            }
            else
            {
                if ((vehicle.jobs.curDriver != null && vehicle.jobs.curDriver is not JobDriver_IdleVehicle) ||
                    !vehicle.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, first.Cell))) return false;
                if (pather.Moving) pather.SetEndRotation(rotation);
            }
            if (!pather.Moving && vehicle.Position != first.Cell) return false;
            for (int i = route.Count - 1; i > 0; i--)
            {
                var job = JobMaker.MakeJob(JobDefOf.Goto, route[i].Cell);
                job.playerForced = true;
                vehicle.jobs.jobQueue.EnqueueFirst(job, JobTag.Misc);
            }
            return true;
        }

        public static void ApplyPatches(Harmony harmony)
        {
            VehicleCollisionPhysics.InitOptionalCeIntegration();
            CrewDraftState.ApplyPatches(harmony);
            Patch(harmony, AccessTools.Method(typeof(VehiclePawn), nameof(VehiclePawn.ExposeData)),
                postfix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(ExposeVehicleState)));

            var mArrived = AccessTools.Method(typeof(VehiclePathFollower), "PatherArrived");
            if (mArrived != null)
            {
                DelegatePatherArrived = AccessTools.MethodDelegate<Action<VehiclePathFollower>>(mArrived);
                var tryExit = AccessTools.Method(typeof(JobDriver_Goto), "TryExitMap", Type.EmptyTypes);
                if (tryExit != null)
                {
                    TryExitMap = AccessTools.MethodDelegate<Action<JobDriver_Goto>>(tryExit);
                    Patch(harmony, mArrived, prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(ExitOnArrival)));
                }
            }

#if NETFRAMEWORK
            harmony.Patch(AccessTools.Method("Vehicles.FloatMenuOptionProvider_OrderVehicle:PawnGotoAction"),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(BeginOrder)),
                finalizer: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(EndOrder)));
#else
            if (VehicleMapBridge.HasBands)
            {
                Patch(harmony, AccessTools.Method(typeof(VehiclePathFollower), "TryEnterNextPathCell"),
                    prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(CheckRampStep)));
                Patch(harmony, AccessTools.Method(typeof(VehicleDamager), nameof(VehicleDamager.Notify_DangerousVehiclePath)),
                    prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(AllowRampWarning)));
            }
            harmony.Patch(AccessTools.Method(typeof(VehiclePathFollower), nameof(VehiclePathFollower.TryOrderMoveTo)),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(BeginOrder)),
                postfix: VehicleMapBridge.HasBands ? new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(ConsumeRampOrder)) : null,
                finalizer: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(EndOrder)));
#endif
            VehicleMapBridge.PatchTransfers(harmony);
            Patch(harmony, AccessTools.Method(typeof(VehiclePathFollower), nameof(VehiclePathFollower.StartPath),
                    new[] { typeof(LocalTargetInfo), typeof(PathEndMode), typeof(bool) }),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(StartPath_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(VehiclePathFollower), nameof(VehiclePathFollower.PatherTick)),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(PatherTick_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(VehiclePathFollower), nameof(VehiclePathFollower.StopDead)),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(StopDead_Prefix)));

            // Guard VF's PatherFailed() when the vehicle is already idling (prevents "started 10 jobs in one tick"
            // spam when DamageTaken or CompFueledTravel.LeakTick fires multiple events while on JobDriver_IdleVehicle!)
            Patch(harmony, AccessTools.Method(typeof(VehiclePathFollower), nameof(VehiclePathFollower.PatherFailed)),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(PatherFailed_Prefix)));

            // Power & dynamic fuel consumption hooks (load-scaled fuel rate + idle fuel burn + live inspect readout)
            Patch(harmony, AccessTools.PropertyGetter(typeof(CompFueledTravel), "ShouldConsumeNow"),
                postfix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(Fuel_ShouldConsumeNow_Postfix)));
            Patch(harmony, AccessTools.PropertyGetter(typeof(CompFueledTravel), nameof(CompFueledTravel.ConsumptionRatePerTick)),
                postfix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(Fuel_ConsumptionRatePerTick_Postfix)));
            Patch(harmony, AccessTools.Method(typeof(Pawn), nameof(Pawn.GetInspectString)),
                postfix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(VehiclePawn_GetInspectString_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(VehiclePathFollower), nameof(VehiclePathFollower.EngageBrakes)),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(EngageBrakes_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(JobGiver_AwaitOrders), "TryGiveJob", new[] { typeof(Pawn) }),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(AwaitOrders_TryGiveJob_Prefix)),
                postfix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(AwaitOrders_TryGiveJob_Postfix)));

            Patch(harmony, AccessTools.DeclaredMethod(typeof(VehiclePawn), nameof(VehiclePawn.DeSpawn)),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(EndPhysicsMotion)),
                postfix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(InvalidateGroundPose)));
            var parking = AccessTools.TypeByName("VehicleAutoParking.Core.CompParkingController");
            if (parking != null && typeof(VehicleComp).IsAssignableFrom(parking) &&
                AccessTools.DeclaredMethod(parking, "OnParkingCompleted", Type.EmptyTypes) is { } parked)
                Patch(harmony, parked, postfix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(ParkingCompleted_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(VehiclePathFollower), nameof(VehiclePathFollower.Notify_Teleported)),
                postfix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(NotifyTeleported_Postfix)));

            Patch(harmony, AccessTools.PropertyGetter(typeof(VehiclePathFollower), nameof(VehiclePathFollower.Moving)),
                postfix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(PatherMoving_Postfix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleTweener), nameof(VehicleTweener.PreDrawPosCalculation)),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(Tweener_PreDrawPosCalculation_Prefix)));

            Patch(harmony, AccessTools.Method(typeof(VehicleTweener), "TweenedPosRoot"),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(Tweener_TweenedPosRoot_Prefix)));
        }

        private static void Patch(Harmony harmony, System.Reflection.MethodBase target, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            if (target == null)
            {
                Log.Warning("[SmoothVehicles] VehiclePhysicsEngine skipped missing patch target.");
                return;
            }
            harmony.Patch(target, prefix: prefix, postfix: postfix);
        }

        private static void ExposeVehicleState(VehiclePawn __instance)
        {
            if (MultiplayerOrders.Active) MultiplayerOrders.ExposeMotion(__instance);
            if (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var body = GetBody(__instance);
                CrewDraftState.Expose(__instance, body);
                // An absent value follows the global default. Explicit 100% must survive a reload.
                Scribe_Values.Look(ref body.SpeedOverride, "vehiclePhysicsSpeedLimit");
                if (body.SpeedOverride != 0f) body.SpeedOverride = Mathf.Clamp(body.SpeedOverride, 0.1f, 1f);
            }
        }

        internal static bool CanDriveTo(VehiclePawn vehicle, IntVec3 cell) =>
            SupportsPhysics(vehicle) && !VehicleMapBridge.CrossesFloor(vehicle, cell) && !VehicleMapBridge.CrossesMap(vehicle);

        public static bool SupportsPhysics(VehiclePawn vehicle)
        {
            if (!Enabled || vehicle == null || vehicle.VehicleDef == null || vehicle.Flying ||
                VehicleHeadingEngine.UsesExternalPose(vehicle))
            {
                return false;
            }
            return VehicleStatConverter.ClassifyDriveType(vehicle.VehicleDef) != VehicleDriveType.Unsupported;
        }

        internal static bool TryGetBody(VehiclePawn vehicle, out VehiclePhysicsBody body) =>
            Bodies.TryGetValue(vehicle, out body);

        internal static VehiclePhysicsBody GetBody(VehiclePawn vehicle)
        {
            return Bodies.GetOrCreateValue(vehicle);
        }

        internal static bool TryGetContinuousBody(VehiclePawn vehicle, out VehiclePhysicsBody body)
        {
            body = null;
            EnsureEnabledEpochSynced();
            return SupportsPhysics(vehicle) && vehicle.Spawned && Bodies.TryGetValue(vehicle, out body) &&
                body.Initialized && body.HasContinuousPose && body.MoveOwner != VehicleMoveOwner.VanillaVf &&
                body.LastMap == vehicle.Map && body.EnabledEpoch == physicsEnabledEpoch;
        }

        public static bool TryGetContinuousPose(VehiclePawn vehicle, out Vector2 pos, out float headingDeg, out Vector2 suspensionOffset)
        {
            pos = Vector2.zero;
            headingDeg = 0f;
            suspensionOffset = Vector2.zero;
            if (!TryGetContinuousBody(vehicle, out var body)) return false;
            pos = body.Pos;
            headingDeg = body.HeadingDeg;
            suspensionOffset = body.SuspensionOffset;
            return true;
        }

        public static bool TryGetVelocity(VehiclePawn vehicle, out Vector2 pos, out Vector2 velocity)
        {
            pos = Vector2.zero;
            velocity = Vector2.zero;
            if (!TryGetContinuousBody(vehicle, out var body)) return false;
            pos = body.Pos;
            velocity = body.Velocity;
            return true;
        }

        public static bool IsPhysicsMoving(VehiclePawn vehicle)
        {
            if (!Enabled || !SupportsPhysics(vehicle))
            {
                return false;
            }
            if (!Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) ||
                !body.Initialized ||
                body.EnabledEpoch != physicsEnabledEpoch ||
                body.MoveOwner != VehicleMoveOwner.Physics)
            {
                return false;
            }
            return body.IsActiveOrCoasting;
        }

        public static void GetTelemetry(VehiclePawn vehicle, out float speed, out float headingDeg, out float steerDeg, out VehicleMoveMode mode, out int ramImpacts)
        {
            speed = 0f;
            headingDeg = vehicle != null ? vehicle.FullRotation.AsAngle : 0f;
            steerDeg = 0f;
            mode = VehicleMoveMode.None;
            ramImpacts = 0;
            if (vehicle != null && Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.Initialized)
            {
                speed = body.ForwardSpeed;
                headingDeg = body.HeadingDeg;
                steerDeg = body.SteerAngleDeg;
                mode = body.LegacyMode;
                ramImpacts = body.CollisionImpactCount;
            }
        }

        public static void GetExtendedTelemetry(VehiclePawn vehicle, out int impacts, out int breached, out float dmgDealt, out float selfDmg, out bool reversing)
        {
            impacts = 0;
            breached = 0;
            dmgDealt = 0f;
            selfDmg = 0f;
            reversing = false;
            if (vehicle != null && Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.Initialized)
            {
                impacts = body.CollisionImpactCount;
                breached = body.BreachedObstacleCount;
                dmgDealt = body.TotalDamageDealt;
                selfDmg = body.TotalSelfDamageTaken;
                reversing = body.Reversing;
            }
        }

        public static void GetEnvironmentTelemetry(VehiclePawn vehicle, out int plantCrushes, out int treeImpacts, out float foliageDrag)
        {
            plantCrushes = 0;
            treeImpacts = 0;
            foliageDrag = 0f;
            if (vehicle != null && Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.Initialized)
            {
                plantCrushes = body.PlantCrushCount;
                treeImpacts = body.TreeImpactCount;
                foliageDrag = body.LastFoliageDrag;
            }
        }

        public static void GetEntityCollisionTelemetry(
            VehiclePawn vehicle,
            out int shoves,
            out int knockdowns,
            out int launches,
            out int overruns,
            out int heavyClashes,
            out int wallPins)
        {
            shoves = 0;
            knockdowns = 0;
            launches = 0;
            overruns = 0;
            heavyClashes = 0;
            wallPins = 0;
            if (vehicle != null && Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.Initialized)
            {
                shoves = body.EntityShoveCount;
                knockdowns = body.EntityKnockdownCount;
                launches = body.EntityLaunchCount;
                overruns = body.EntityOverrunCount;
                heavyClashes = body.HeavyClashCount;
                wallPins = body.WallPinCrushCount;
            }
        }

        /// <summary>
        /// Estimates the braking coast distance (cells) from top speed for UI overshoot preview in FullSpeed mode.
        /// </summary>
        public static float EstimateFullSpeedCoastDistance(VehiclePawn vehicle)
        {
            if (vehicle == null || !SupportsPhysics(vehicle)) return 3f;
            VehiclePhysicsProfile p = GetCachedProfile(vehicle);
            float v = p.MaxSpeed * 1.15f;
            return Mathf.Clamp((v * v) / Mathf.Max(1f, 2f * p.MaxBrakeDecel), 1.8f, 9.0f);
        }

        /// <summary>
        /// Injects a suspension / hull-rock impulse (e.g. from main cannon firing or collision impact).
        /// </summary>
        public static void ApplyImpulse(VehiclePawn vehicle, Vector2 worldDirXZ, float magnitude)
        {
            if (!Enabled || !SmoothVehicleMod.Settings.enableSuspensionRecoil || vehicle == null || !SupportsPhysics(vehicle))
            {
                return;
            }
            VehiclePhysicsBody body = EnsureInitialized(vehicle);
            if (body == null || worldDirXZ.sqrMagnitude < 0.0001f)
            {
                return;
            }
            RefreshProfileIfNeeded(vehicle, body);
            float massScale = Mathf.Clamp(1200f / Mathf.Max(250f, body.Profile.EffectiveMassKg), 0.35f, 1.8f);
            body.SuspensionVel += worldDirXZ.normalized * (magnitude * massScale);
        }

        /// <summary>
        /// Injects a pre-scaled suspension spring velocity directly (used for turret firing recoil so heavy tanks
        /// aren't double-divided by mass and show crisp, unmistakable recoil rock both stationary AND on the move!).
        /// </summary>
        public static void ApplyDirectRecoilImpulse(VehiclePawn vehicle, Vector2 worldDirXZ, float springVelCellsPerSec, int throttleDipTicks = 0)
        {
            if (!Enabled || !SmoothVehicleMod.Settings.enableSuspensionRecoil || vehicle == null || !SupportsPhysics(vehicle))
            {
                return;
            }
            VehiclePhysicsBody body = EnsureInitialized(vehicle);
            if (body == null || worldDirXZ.sqrMagnitude < 0.0001f)
            {
                return;
            }
            if (springVelCellsPerSec <= 0.001f)
            {
                return;
            }
            body.SuspensionVel += worldDirXZ.normalized * Mathf.Clamp(springVelCellsPerSec, 0f, 4.5f);
            if (throttleDipTicks > 0)
            {
                body.RecoilThrottleDipTicks = Mathf.Max(body.RecoilThrottleDipTicks, throttleDipTicks);
            }
        }

        internal static VehiclePhysicsBody EnsureInitialized(VehiclePawn vehicle)
        {
            VehiclePhysicsBody body = GetBody(vehicle);
            if (!body.Initialized || body.LastMap != vehicle.Map || body.EnabledEpoch != physicsEnabledEpoch)
            {
                Vector3 tc = vehicle.TrueCenter();
                body.Pos = new Vector2(tc.x, tc.z);
                body.PrevPos = body.Pos;
                body.HeadingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
                body.PrevHeadingDeg = body.HeadingDeg;
                body.Velocity = Vector2.zero;
                body.ForwardSpeed = 0f;
                body.LateralSpeed = 0f;
                body.YawRateDeg = 0f;
                body.SteerAngleDeg = 0f;
                body.SuspensionOffset = Vector2.zero;
                body.SuspensionVel = Vector2.zero;
                body.ResetTransientNavigationState(clearBlockedAndHistory: true);
                body.HasContinuousPose = true;
                body.LastMap = vehicle.Map;
                body.EnabledEpoch = physicsEnabledEpoch;
                body.Initialized = true;
            }
            return body;
        }

        internal static VehiclePhysicsProfile GetCachedProfile(VehiclePawn vehicle)
        {
            if (vehicle == null) return default;
            VehiclePhysicsBody body = GetBody(vehicle);
            RefreshProfileIfNeeded(vehicle, body);
            return body.Profile;
        }

        private static void RefreshProfileIfNeeded(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            int tick = Find.TickManager?.TicksGame ?? 0;
            if (body.Profile.DriveType == VehicleDriveType.Unsupported || tick - body.ProfileCacheTick >= 10 ||
                body.Profile.DriveType != VehicleStatConverter.ProfileDriveType(vehicle.VehicleDef))
            {
                body.Profile = VehicleStatConverter.ComputeLiveProfile(vehicle, body);
                body.ProfileCacheTick = tick;
            }
        }

        public static bool IsPointCoveredByAnyVehicle(Map map, float x, float z, float padding = 0.08f)
        {
            if (map == null) return false;
            int frame = Time.frameCount;
            int mapId = map.uniqueID;
            if (cachedFootprintFrame != frame || cachedFootprintMapId != mapId)
            {
                cachedFootprintFrame = frame;
                cachedFootprintMapId = mapId;
                cachedFootprintCount = 0;
                float uMinX = float.MaxValue, uMaxX = float.MinValue, uMinZ = float.MaxValue, uMaxZ = float.MinValue;

                var pawns = map.mapPawns == null ? null : VehiclesOn(map);
                if (pawns != null)
                {
                    for (int i = 0; i < pawns.Count && cachedFootprintCount < CachedFootprints.Length; i++)
                    {
                        var vp = pawns[i];
                        if (vp.Destroyed || !vp.Spawned || VehicleHeadingEngine.IsFlying(vp)) continue;
                        VehiclePhysicsBody body = GetBody(vp);
                        float halfW, halfL;
                        if (body.Profile.DriveType != VehicleDriveType.Unsupported)
                        {
                            halfW = body.Profile.HalfWidth;
                            halfL = body.Profile.HalfLength;
                        }
                        else
                        {
                            VehicleStatConverter.GetHullHalfExtents(vp.VehicleDef, out halfW, out halfL);
                        }
                        Vector2 vPos = body.HasContinuousPose ? body.Pos : new Vector2(vp.DrawPos.x, vp.DrawPos.z);
                        float vHead = body.HasContinuousPose ? body.HeadingDeg : vp.FullRotation.AsAngle;
                        VehicleOBBCollision.ComputeObbAxes(vHead, out Vector2 right, out Vector2 fwd);
                        float maxR = halfW + halfL + 0.65f;
                        if (vPos.x - maxR < uMinX) uMinX = vPos.x - maxR;
                        if (vPos.x + maxR > uMaxX) uMaxX = vPos.x + maxR;
                        if (vPos.y - maxR < uMinZ) uMinZ = vPos.y - maxR;
                        if (vPos.y + maxR > uMaxZ) uMaxZ = vPos.y + maxR;
                        CachedFootprints[cachedFootprintCount++] = new CachedVehicleFootprint
                        {
                            VehicleId = vp.thingIDNumber,
                            Pos = vPos,
                            Right = right,
                            Forward = fwd,
                            HalfW = halfW,
                            HalfL = halfL,
                            MaxRadSq = maxR * maxR
                        };
                    }
                }
                cachedFootprintMinX = uMinX;
                cachedFootprintMaxX = uMaxX;
                cachedFootprintMinZ = uMinZ;
                cachedFootprintMaxZ = uMaxZ;
            }

            if (cachedFootprintCount == 0 ||
                x < cachedFootprintMinX - padding ||
                x > cachedFootprintMaxX + padding ||
                z < cachedFootprintMinZ - padding ||
                z > cachedFootprintMaxZ + padding)
            {
                return false;
            }

            for (int i = 0; i < cachedFootprintCount; i++)
            {
                ref readonly CachedVehicleFootprint f = ref CachedFootprints[i];
                float dx = x - f.Pos.x;
                float dz = z - f.Pos.y;
                if (dx * dx + dz * dz > f.MaxRadSq) continue;

                float lx = Mathf.Abs(dx * f.Right.x + dz * f.Right.y);
                float lz = Mathf.Abs(dx * f.Forward.x + dz * f.Forward.y);
                if (lx <= f.HalfW + padding && lz <= f.HalfL + padding)
                {
                    return true;
                }
            }
            return false;
        }

        private static void VehiclePawn_GetInspectString_Postfix(Pawn __instance, ref string __result)
        {
            if (!Enabled || !(__instance is VehiclePawn vehicle) || !vehicle.Spawned || !SupportsPhysics(vehicle))
            {
                return;
            }

            bool hasBody = Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.Initialized;
            VehiclePhysicsProfile prof;
            int pwrPct;
            float fwdSpeed;
            float fuelMult;
            if (hasBody)
            {
                RefreshProfileIfNeeded(vehicle, body);
                prof = body.Profile;
                pwrPct = Mathf.RoundToInt(body.EnginePowerOutput * 100f);
                fwdSpeed = Mathf.Abs(body.ForwardSpeed);
                fuelMult = body.FuelBurnMultiplier;
            }
            else
            {
                prof = VehicleStatConverter.ComputeLiveProfile(vehicle);
                pwrPct = 0;
                fwdSpeed = 0f;
                fuelMult = 1f;
            }

            Vector2 samplePos = hasBody ? body.Pos : new Vector2(vehicle.DrawPos.x, vehicle.DrawPos.z);
            TerrainPhysicsSample liveTerrain = SmoothVehicleMod.Settings.TerrainGripActive
                ? VehicleEnvironmentPhysics.SampleTerrainPhysics(vehicle.Map, samplePos, prof.DriveType)
                : new TerrainPhysicsSample(1f, 1f, 1f);
            if (hasBody)
            {
                body.CachedStationaryTerrain = liveTerrain;
            }
            float terrainMult = liveTerrain.MaxSpeedMult;
            string terrainSlowLabel = "";
            if (terrainMult < 0.88f)
            {
                string surfLabel = liveTerrain.SurfaceKind switch
                {
                    TerrainSurfaceKind.Water => "VehiclePhysics_Water".TranslateSimple(),
                    TerrainSurfaceKind.Ice => "VehiclePhysics_Ice".TranslateSimple(),
                    TerrainSurfaceKind.Snow => "VehiclePhysics_Snow".TranslateSimple(),
                    TerrainSurfaceKind.Mud => "VehiclePhysics_Mud".TranslateSimple(),
                    TerrainSurfaceKind.Sand => "VehiclePhysics_Sand".TranslateSimple(),
                    _ => "VehiclePhysics_Rough".TranslateSimple()
                };
                terrainSlowLabel = " " + string.Format("VehiclePhysics_Slow".TranslateSimple(), surfLabel);
            }

            string stateLabel;
            if (hasBody && body.BoggedInDeepWater)
            {
                stateLabel = "VehiclePhysics_Bogged".TranslateSimple();
            }
            else if (!vehicle.CanMoveFinal || (vehicle.CompFueledTravel != null && vehicle.CompFueledTravel.EmptyTank))
            {
                stateLabel = "VehiclePhysics_Off".TranslateSimple();
            }
            else if (!hasBody)
            {
                stateLabel = "VehiclePhysics_Standby".TranslateSimple();
            }
            else if (body.ActivePushingTicks > 0)
            {
                stateLabel = "VehiclePhysics_Push".TranslateSimple();
            }
            else if (pwrPct <= 16)
            {
                stateLabel = "VehiclePhysics_Idle".TranslateSimple();
            }
            else if (pwrPct >= 115)
            {
                stateLabel = "VehiclePhysics_Power".TranslateSimple();
            }
            else if (pwrPct >= 82)
            {
                stateLabel = "VehiclePhysics_Accelerating".TranslateSimple();
            }
            else
            {
                stateLabel = "VehiclePhysics_Cruise".TranslateSimple();
            }

            string fuelPart = (hasBody && vehicle.CompFueledTravel != null) ? " " + string.Format("VehiclePhysics_Fuel".TranslateSimple(), fuelMult.ToString("F2")) : "";
            float invMass = MassUtility.InventoryMass(vehicle);
            float cargoCap = vehicle.GetStatValue(VehicleStatDefOf.CargoCapacity);
            float cargoRatio = cargoCap > 0.1f ? invMass / cargoCap : 0f;
            float effTop = prof.MaxSpeed * terrainMult * SpeedZones.Limit(vehicle, body, samplePos);
            string slowReason = cargoRatio > 0.85f ? " " + "VehiclePhysics_Overload".TranslateSimple() : terrainSlowLabel;
            string line = string.Format("VehiclePhysics_Status".TranslateSimple(), pwrPct, stateLabel, fuelPart, fwdSpeed.ToString("F1"), effTop.ToString("F1"), invMass.ToString("F0"), cargoCap.ToString("F0"), slowReason);

            if (prof.DriveType != VehicleDriveType.Unsupported)
            {
                string mobName = prof.DriveType == VehicleDriveType.Tracked ? "VehiclePhysics_Tracks".TranslateSimple() : "VehiclePhysics_Wheels".TranslateSimple();
                int engPct = Mathf.RoundToInt(prof.RawEngineHealth * 100f);
                int drvPct = Mathf.RoundToInt(prof.DrivetrainHealth * 100f);
                int suspPct = Mathf.RoundToInt(prof.SuspensionHealth * 100f);
                int lPct = Mathf.RoundToInt(prof.LeftMobilityHealth * 100f);
                int rPct = Mathf.RoundToInt(prof.RightMobilityHealth * 100f);
                string pullHint = Mathf.Abs(prof.MobilityAsymmetry) > 0.15f
                    ? (prof.MobilityAsymmetry > 0f ? " " + "VehiclePhysics_Left".TranslateSimple() : " " + "VehiclePhysics_Right".TranslateSimple())
                    : "";
                string drvText = drvPct < 99 ? " · " + string.Format("VehiclePhysics_Drive".TranslateSimple(), drvPct) : "";
                string suspText = suspPct < 99 ? " · " + string.Format("VehiclePhysics_Springs".TranslateSimple(), suspPct) : "";
                line += "\n" + string.Format("VehiclePhysics_Condition".TranslateSimple(), engPct, drvText, suspText, mobName, lPct, rPct, pullHint);
            }
            string crew = VehicleCrewEffects.Inspect(vehicle);
            if (crew != null) line += "\n" + crew;
            __result = __result.NullOrEmpty() ? line : (__result + "\n" + line);
        }
    }
}
