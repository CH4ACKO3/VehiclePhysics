using System;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CH4AcKO3.ImmersionCore.Vfx;
using CoreLib.PathFinding;
using HarmonyLib;
using RimWorld;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;
using Verse.AI;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public enum VehicleMoveMode
    {
        None = 0,
        StopAtPose = 1,
        RamTarget = 2
    }

    public enum ArrivalDriftPhase
    {
        None = 0,
        Flick = 1,
        Slide = 2
    }

    internal enum VehicleMoveOwner : byte
    {
        None = 0,
        Physics = 1,
        VanillaVf = 2
    }

    /// <summary>
    /// Represents a single navigation leg with orthogonal movement flags:
    ///   - AllowCollision (Mode 2): widens reachability through destructible buildings/rock &amp; enables physical overrun/breach.
    ///   - FullSpeedArrival (Mode 3): accelerates at overdrive through the target without pre-arrival braking.
    ///   - ForceReverse: keeps front armor oriented forward while reversing to destination.
    /// </summary>
    public struct VehicleNavLeg
    {
        public Vector2 DestPos;
        public bool HasDestHeading;
        internal bool PivotInPlace;
        internal bool ManeuverPoint;
        public float DestHeadingDeg;
        public bool AllowCollision;
        public bool FullSpeedArrival;
        public bool ForceReverse;
        public Thing TargetThing;
    }

    internal sealed class VehiclePhysicsBody
    {
        public bool Initialized;
        public bool HasContinuousPose;
        public VehicleMoveOwner MoveOwner;
        public int EnabledEpoch = -1;
        public Map LastMap;

        // Continuous rigid-body state (world XZ, heading clockwise deg from North +Z)
        public Vector2 Pos;
        public Vector2 PrevPos;
        public float HeadingDeg;
        public float PrevHeadingDeg;
        public Vector2 Velocity;
        public float ForwardSpeed;
        public float LateralSpeed;
        public float YawRateDeg;
        public float SteerAngleDeg;
        public bool Reversing;

        // 2nd-order damped suspension/recoil visual offset (cells in world XZ)
        public Vector2 SuspensionOffset;
        public Vector2 SuspensionVel;

        // Per-vehicle UI toggles (combined with keyboard modifiers Ctrl/Alt/Shift)
        public bool ToggleCollisionMode;
        public bool ToggleFullSpeedMode;
        public bool ToggleReverseMode;
        public float SpeedLimit = 1f;
        public bool DraggingSpeedLimit;

        // Active navigation & multi-leg waypoint queue
        public bool HasActiveOrder;
        public CollisionDamage Damage => HasActiveOrder && (CurrentLeg.AllowCollision || CurrentLeg.FullSpeedArrival)
            ? SmoothVehicleMod.Settings.ram : SmoothVehicleMod.Settings.normal;
        public VehicleNavLeg CurrentLeg;
        public bool EnteringQueuedTurn;
        public readonly List<VehicleNavLeg> QueuedLegs = new(16);

        public bool BrakingToHalt;
        public bool MovingNotified;
        public int HandbrakeCells = -1;
        public int PassiveCoastTicks;
        public int PassiveChainForceTicks;
        public int ActivePushingTicks;
        public float CollisionLoadBoost;  // Decaying torque surge during continuous ramming / bulldoze pushing
        public float EnginePowerOutput;   // Smoothed engine load ratio: 0.0 (off), 0.12 (idle), 0.75..1.65 (cruise..overdrive/bulldoze)
        public float FuelBurnMultiplier;  // Live multiplier applied to CompFueledTravel.ConsumptionRatePerTickRaw
        public bool BoggedInDeepWater;    // Flooded / immobilized after drifting or being pushed into impassable deep water
        public int LastSplashTick = -9999;
        public int LastExhaustTick = -9999;
        public int LastDamageSmokeTick = -9999;
        public int LastSurfaceSprayTick = -9999;
        public int LastFrontDustTick = -9999;
        public float EngineThermalHeat;
        public VehicleTurret LastHotBarrelTurret;
        public int LastHotBarrelAnchorId;
        public int RecoilThrottleDipTicks;
        public float TrackStampDistAccum;
        public float LeftTrackOdometer;
        public float RightTrackOdometer;
        public float WetTireDistRemaining;
        public float WetLeftDistRemaining;
        public float WetRightDistRemaining;
        public bool FromVfGotoJob;
        public readonly List<Vector2> Waypoints = new(32);
        public int WaypointIndex;
        public bool LocalDetour;
        public bool WaitingForRoute, ApproachingVehicle;
        internal IEnumerator<bool> Planning;
        public int YieldUntil, NextSafetyCheck, YieldTicks;
        public bool RetriedApproach;

        internal void DropPlan()
        {
            Planning?.Dispose();
            Planning = null;
        }
        public int NextRouteCheck, NextReplan, TrafficDeadline;
        public Vector2 TrafficOrigin;
        internal long SearchDeadline;
        internal bool NoPath, Retried;
        public IntVec3 LastRouteCell;
        public Vector2 LastRoutePos;
        public float LastRouteSpeed;
        public bool AligningFinalHeading;
        public int ParkingGear; // Signed arc index. The sign selects the starting gear.
        public float FirstTurnEnd, LastTurnStart;
        public float ParkingArcLeft => Mathf.Abs(Mathf.DeltaAngle(HeadingDeg, CurrentLeg.DestHeadingDeg))
            - (Mathf.Abs(ParkingGear) == 1 ? FirstTurnEnd : Mathf.Abs(ParkingGear) == 2 ? LastTurnStart : 0f);
        public ArrivalDriftPhase DriftPhase;
        public int DriftFlickTicks;
        public float DriftTurnSign;
        public bool CompletedArrivalDrift;
        public int LastStationaryTerrainTick = -9999;
        public TerrainPhysicsSample CachedStationaryTerrain = new TerrainPhysicsSample(1f, 1f, 1f);
        public float ClosestWaypointDistance, BestApproachAngle;
        public int ProgressWaypoint, TicksWithoutProgress;
        public int ReverseLockTicks, BackoffTicks;
        public bool PullForward;
        public int StuckTicks;

        // Full-speed / collision pass-through telemetry & state
        public bool PassedFullSpeedTarget;
        public int PostPassTicks;
        public float FullSpeedPostPassDist;
        public int LastTrackedTargetId = -1;
        public Vector2 LastTrackedTargetPos;
        public int CollisionImpactCount;
        public int BreachedObstacleCount;
        public int PlantCrushCount;
        public int TreeImpactCount;
        public int EntityShoveCount;
        public int EntityKnockdownCount;
        public int EntityLaunchCount;
        public int EntityOverrunCount;
        public int HeavyClashCount;
        public int WallPinCrushCount;
        public float LastFoliageDrag;
        public int LastPlantCheckTick = -9999;
        public float TotalDamageDealt;
        public float TotalSelfDamageTaken;
        public readonly Dictionary<int, int> RecentHitThingTicks = new(24);
        public readonly Dictionary<int, int> DisembarkGraceUntilTick = new(8);
        public readonly HashSet<int> LastBlockedThingIds = new();
        public readonly HashSet<int> OverrideCrushThingIds = new();

        public void ResetTransientNavigationState(bool clearBlockedAndHistory = false)
        {
            DropPlan();
            MoveOwner = VehicleMoveOwner.None;
            HasActiveOrder = false;
            CurrentLeg.AllowCollision = false;
            CurrentLeg.FullSpeedArrival = false;
            CurrentLeg.TargetThing = null;
            QueuedLegs.Clear();
            BrakingToHalt = false;
            HandbrakeCells = -1;
            FromVfGotoJob = false;
            AligningFinalHeading = false;
            ParkingGear = 0;
            DriftPhase = ArrivalDriftPhase.None;
            DriftFlickTicks = 0;
            CompletedArrivalDrift = false;
            Waypoints.Clear();
            WaypointIndex = 0;
            WaitingForRoute = false;
            SearchDeadline = TrafficDeadline = 0;
            OverrideCrushThingIds.Clear();
            PassiveCoastTicks = 0;
            PassiveChainForceTicks = 0;
            ActivePushingTicks = 0;
            CollisionLoadBoost = 0f;
            PassedFullSpeedTarget = false;
            PostPassTicks = 0;
            FullSpeedPostPassDist = 0f;
            LastTrackedTargetId = -1;
            StuckTicks = 0;
            ReverseLockTicks = 0;
            if (clearBlockedAndHistory)
            {
                BoggedInDeepWater = false;
                LastBlockedThingIds.Clear();
                RecentHitThingTicks.Clear();
                DisembarkGraceUntilTick.Clear();
            }
        }

        public void PruneRecentHitsIfLarge(int curTick)
        {
            if (RecentHitThingTicks.Count <= 64) return;
            List<int> stale = null;
            foreach (var kv in RecentHitThingTicks)
            {
                if (curTick - kv.Value > 120 || curTick < kv.Value)
                {
                    stale ??= new List<int>(32);
                    stale.Add(kv.Key);
                }
            }
            if (stale != null)
            {
                for (int i = 0; i < stale.Count; i++) RecentHitThingTicks.Remove(stale[i]);
            }
        }

        // Cached stat profile (refreshed periodically)
        public VehiclePhysicsProfile Profile;
        public int ProfileCacheTick = -9999;
        public (int id, int tick, float mass)[] CargoWeights = Array.Empty<(int, int, float)>();
        public int LastTickSimulated = -1;
        public int LastCollisionCheckTick = -9999;
        public int LastDustTick = -9999;

        public VehicleMoveMode LegacyMode
        {
            get
            {
                if (!HasActiveOrder) return VehicleMoveMode.None;
                return (CurrentLeg.AllowCollision || CurrentLeg.FullSpeedArrival)
                    ? VehicleMoveMode.RamTarget
                    : VehicleMoveMode.StopAtPose;
            }
        }

        public bool InMotion =>
            Mathf.Abs(ForwardSpeed) > 0.04f ||
            Mathf.Abs(LateralSpeed) > 0.04f ||
            Mathf.Abs(YawRateDeg) > 0.4f;

        public bool IsActiveOrCoasting =>
            HasActiveOrder ||
            BrakingToHalt ||
            PassiveCoastTicks > 0 ||
            InMotion ||
            SuspensionOffset.sqrMagnitude > 0.00001f ||
            SuspensionVel.sqrMagnitude > 0.00001f;
    }

    /// <summary>
    /// Continuous 2D rigid-body inertia, Tracked (Differential Drive) &amp; Wheeled (Ackermann Pure Pursuit)
    /// kinematics, orthogonal Avoid/Crush + Stop/FullSpeed + Multi-Leg Queue + Smart Auto-Reverse navigation,
    /// and CE-height-aware physical collision/overrun simulation for land vehicles.
    /// </summary>
    public static class VehiclePhysicsEngine
    {
        private const float FixedDt = 1f / 60f;
        private const float WheelGripLimit = 2.45f;
        private const float BaseParkingSpeed = 1.8f;

        private static readonly ConditionalWeakTable<VehiclePawn, VehiclePhysicsBody> Bodies = new();
        private static readonly List<Thing> ScratchCollisionTargets = new(32);
        // Disposing an unfinished VF receipt calls JobHandle.Complete. Retire it without waiting.
        private static readonly Queue<((int map, VehicleDef def) key, IPathPromise request)> retiredPaths = new();
        // VF reuses one snapshot and two summed-area tables per map and vehicle definition.
        private static readonly Dictionary<(int map, VehicleDef def), IPathPromise> activeSearches = new();

        // Warm one VF grid at load without issuing an order or keeping the route.
        internal static void WarmPathFinder()
        {
            if (!Enabled) return;
            try
            {
                foreach (var map in Find.Maps)
                {
                    var system = map.GetCachedMapComponent<VehiclePathingSystem>();
                    var finder = system?.PathFinder;
                    if (finder == null || finder is VehiclePathFinder) continue;
                    foreach (var vehicle in VehiclesOn(map))
                    {
                        if (!vehicle.Spawned || !SupportsPhysics(vehicle)) continue;
                        var key = (map.uniqueID, vehicle.VehicleDef);
                        var grid = system[vehicle.VehicleDef].VehiclePathGrid;
                        foreach (var offset in GenAdj.CardinalDirections)
                        {
                            var end = vehicle.Position + offset;
                            if (!grid.Walkable(end)) continue;
                            var ctx = PathSettings.For(vehicle);
                            ctx.search = PathSettings.GridSetting.None;
                            var request = finder.RequestPath(vehicle.Position.ToPathNode(), end.ToPathNode(), ctx);
                            if (request == null) break;
                            activeSearches[key] = request;
                            retiredPaths.Enqueue((key, request));
                            return;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[VehiclePhysics] Path finder warmup skipped: {ex.Message}");
            }
        }

        internal static void ReclaimPaths()
        {
            int count = Math.Min(retiredPaths.Count, 8);
            while (count-- > 0)
            {
                var (key, request) = retiredPaths.Dequeue();
                ReleasePath(key, request);
            }
        }

        private static void ReleasePath((int map, VehicleDef def) key, IPathPromise request)
        {
            if (!request.IsCompleted)
            {
                retiredPaths.Enqueue((key, request));
                return;
            }
            if (activeSearches.TryGetValue(key, out var current) && ReferenceEquals(current, request))
                activeSearches.Remove(key);
            request.Dispose();
        }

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

        [ThreadStatic] private static (VehiclePathFollower Pather, PathOrderData Order) pendingOrder;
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

        public static bool Enabled => SmoothVehicleMod.Settings.enablePhysicsEngine;

        private static readonly List<VehiclePawn> mapVehicles = new();
        private static Map vehicleMap;
        private static int pawnRevision;

        internal static List<VehiclePawn> VehiclesOn(Map map)
        {
            int revision = map.listerThings.StateHashOfGroup(ThingRequestGroup.Pawn);
            if (map != vehicleMap || revision != pawnRevision)
            {
                mapVehicles.Clear();
                var pawns = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < pawns.Count; i++)
                    if (pawns[i] is VehiclePawn vehicle) mapVehicles.Add(vehicle);
                vehicleMap = map;
                pawnRevision = revision;
            }
            return mapVehicles;
        }

        internal static void ClearSessionState()
        {
            activeSearches.Clear();
            pauseStart = pausedTime = 0;
            vehicleMap = null;
            mapVehicles.Clear();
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

        private static void ResumeVfRoute(VehiclePawn vehicle, List<VehicleNavLeg> route, bool resumeGoto)
        {
            static IntVec3 Cell(VehicleNavLeg leg) => new(Mathf.FloorToInt(leg.DestPos.x), 0, Mathf.FloorToInt(leg.DestPos.y));

            var pather = vehicle.vehiclePather;
            var first = route[0];
            var rotation = first.HasDestHeading ? Rot8.FromAngle(first.DestHeadingDeg) : Rot8.Invalid;
            if (!vehicle.Drafted || !vehicle.CanMoveFinal)
            {
                if (resumeGoto) pather.PatherFailed();
                return;
            }
            if (resumeGoto)
            {
                // The current Goto is already waiting for VF's arrival or failure notification.
                pather.SetEndRotation(rotation);
                pather.StartPath(Cell(first), PathEndMode.OnCell);
            }
            else
            {
                if (vehicle.jobs.curDriver is not JobDriver_IdleVehicle ||
                    !vehicle.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, Cell(first)))) return;
                if (pather.Moving) pather.SetEndRotation(rotation);
            }
            if (!pather.Moving && vehicle.Position != Cell(first)) return;
            for (int i = route.Count - 1; i > 0; i--)
            {
                var job = JobMaker.MakeJob(JobDefOf.Goto, Cell(route[i]));
                job.playerForced = true;
                vehicle.jobs.jobQueue.EnqueueFirst(job, JobTag.Misc);
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            VehicleCollisionPhysics.InitOptionalCeIntegration();

            var mArrived = AccessTools.Method(typeof(VehiclePathFollower), "PatherArrived");
            if (mArrived != null)
            {
                DelegatePatherArrived = AccessTools.MethodDelegate<Action<VehiclePathFollower>>(mArrived);
            }

            harmony.Patch(AccessTools.Method(typeof(VehiclePathFollower), nameof(VehiclePathFollower.TryOrderMoveTo)),
                prefix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(BeginOrder)),
                finalizer: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(EndOrder)));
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
                postfix: new HarmonyMethod(typeof(VehiclePhysicsEngine), nameof(VehicleDespawned_Postfix)));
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

        public static bool SupportsPhysics(VehiclePawn vehicle)
        {
            if (!Enabled || vehicle == null || vehicle.VehicleDef == null || vehicle.Flying ||
                VehicleHeadingEngine.UsesExternalPose(vehicle))
            {
                return false;
            }
            return VehicleStatConverter.ClassifyDriveType(vehicle.VehicleDef) != VehicleDriveType.Unsupported;
        }

        internal static VehiclePhysicsBody GetBody(VehiclePawn vehicle)
        {
            return Bodies.GetOrCreateValue(vehicle);
        }

        public static bool TryGetContinuousPose(VehiclePawn vehicle, out Vector2 pos, out float headingDeg, out Vector2 suspensionOffset)
        {
            pos = Vector2.zero;
            headingDeg = 0f;
            suspensionOffset = Vector2.zero;
            EnsureEnabledEpochSynced();
            if (!SupportsPhysics(vehicle) || !vehicle.Spawned)
            {
                return false;
            }
            if (!Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) ||
                !body.Initialized ||
                !body.HasContinuousPose ||
                body.MoveOwner == VehicleMoveOwner.VanillaVf ||
                body.LastMap != vehicle.Map ||
                body.EnabledEpoch != physicsEnabledEpoch)
            {
                return false;
            }
            pos = body.Pos;
            headingDeg = body.HeadingDeg;
            suspensionOffset = body.SuspensionOffset;
            return true;
        }

        public static bool TryGetVelocity(VehiclePawn vehicle, out Vector2 pos, out Vector2 velocity)
        {
            pos = Vector2.zero;
            velocity = Vector2.zero;
            EnsureEnabledEpochSynced();
            if (!SupportsPhysics(vehicle) || !vehicle.Spawned)
            {
                return false;
            }
            if (!Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) ||
                !body.Initialized ||
                !body.HasContinuousPose ||
                body.MoveOwner == VehicleMoveOwner.VanillaVf ||
                body.LastMap != vehicle.Map ||
                body.EnabledEpoch != physicsEnabledEpoch)
            {
                return false;
            }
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

        /// <summary>
        /// Evaluates whether a leg should automatically use Reverse gear based on geometry &amp; desired heading
        /// (inspired by Company of Heroes / Men of War: rear clicks within reverse radius, or dragging
        /// a rear point while keeping front armor facing forward).
        /// </summary>
        public static bool ShouldAutoReverse(
            VehicleDriveType driveType,
            Vector2 startPos,
            float startHeadingDeg,
            Vector2 destPos,
            bool hasDestHeading,
            float destHeadingDeg,
            bool fullSpeedArrival)
        {
            if (fullSpeedArrival)
            {
                return false;
            }
            Vector2 delta = destPos - startPos;
            float dist = delta.magnitude;
            if (dist < 0.45f)
            {
                return false;
            }
            float angleToDest = Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg;
            float relAngle = Mathf.Abs(Mathf.DeltaAngle(startHeadingDeg, angleToDest));

            // Case 1: Player dragged final heading near current forward direction while target is behind -> tactical reverse!
            if (hasDestHeading && relAngle > 102f)
            {
                float headingKeepErr = Mathf.Abs(Mathf.DeltaAngle(startHeadingDeg, destHeadingDeg));
                // On long moves, only back up if the requested pose also lines up with reverse travel.
                if (headingKeepErr <= 82f && (dist <= 28f || Mathf.Abs(Mathf.DeltaAngle(angleToDest + 180f, destHeadingDeg)) <= 45f))
                {
                    return true;
                }
            }

            // A close rear target may require a U-turn larger than the available approach.
            if (driveType == VehicleDriveType.Wheeled && hasDestHeading && dist <= 14f && relAngle > 145f)
                return true;

            // Case 2: Rear click without heading drag within natural reverse radius (faster than turning 180 deg)
            float maxAutoRevDist = driveType == VehicleDriveType.Tracked ? 11.0f : 14.0f;
            if (!hasDestHeading && relAngle > 125f && dist <= maxAutoRevDist)
            {
                return true;
            }

            return false;
        }

        internal static void ComputeLegAnchor(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            bool appendQueue,
            out Vector2 anchorPos,
            out float anchorHead)
        {
            anchorPos = body != null && body.Initialized
                ? body.Pos
                : new Vector2(vehicle.DrawPos.x, vehicle.DrawPos.z);
            anchorHead = body != null && body.Initialized
                ? body.HeadingDeg
                : vehicle.FullRotation.AsAngle;

            if (appendQueue && body != null && body.HasActiveOrder)
            {
                Vector2 prevOrigin = body.QueuedLegs.Count > 1
                    ? body.QueuedLegs[body.QueuedLegs.Count - 2].DestPos
                    : (body.QueuedLegs.Count == 1 ? body.CurrentLeg.DestPos : body.Pos);
                VehicleNavLeg last = body.QueuedLegs.Count > 0
                    ? body.QueuedLegs[body.QueuedLegs.Count - 1]
                    : body.CurrentLeg;
                anchorPos = last.DestPos;
                if (last.HasDestHeading)
                {
                    anchorHead = last.DestHeadingDeg;
                }
                else
                {
                    Vector2 prevDelta = last.DestPos - prevOrigin;
                    if (prevDelta.sqrMagnitude > 0.25f)
                    {
                        float travelDeg = Mathf.Atan2(prevDelta.x, prevDelta.y) * Mathf.Rad2Deg;
                        // A reverse leg travels backwards along -forward, so the hull nose faces travelDeg + 180!
                        anchorHead = VehicleHeadingEngine.ClampAngle360(last.ForceReverse ? travelDeg + 180f : travelDeg);
                    }
                }
            }
        }

        internal static void TakeOverVfPath(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            if (body.MoveOwner != VehicleMoveOwner.VanillaVf) return;
            StopVfPathSilently(vehicle.vehiclePather);
            if (body.HasContinuousPose) return;
            Vector3 tc = vehicle.TrueCenter();
            body.Pos = body.PrevPos = new Vector2(tc.x, tc.z);
            body.HeadingDeg = body.PrevHeadingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
            body.Velocity = Vector2.zero;
            body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = body.SteerAngleDeg = 0f;
            body.HasContinuousPose = true;
        }

        /// <summary>
        /// Unified orthogonal movement order API supporting:
        ///   - Avoid vs Crush/Breach (AllowCollision)
        ///   - StopAtPose vs FullSpeed/Charge (FullSpeedArrival)
        ///   - Auto/Explicit Reverse (ForceReverse)
        ///   - Single replace vs Multi-leg Waypoint Queue (appendQueue)
        /// </summary>
        public static bool OrderMoveLeg(
            VehiclePawn vehicle,
            VehicleNavLeg leg,
            bool appendQueue = false,
            bool fromVfGoto = false)
        {
            EnsureEnabledEpochSynced();
            if (vehicle == null || !vehicle.Spawned || vehicle.Destroyed || !SupportsPhysics(vehicle))
            {
                return false;
            }
            if (!vehicle.CanMoveFinal)
            {
                return false;
            }
            if (!vehicle.Drafted)
            {
                vehicle.ignition.Drafted = true;
            }

            VehiclePhysicsBody body = EnsureInitialized(vehicle);
            if (body.BoggedInDeepWater)
            {
                Messages.Message(string.Format("VehiclePhysics_Stuck".TranslateSimple(), vehicle.LabelShort), vehicle, MessageTypeDefOf.RejectInput, false);
                return false;
            }
            DirectDriving.ReleaseForOrder(vehicle);
            TakeOverVfPath(vehicle, body);
            RefreshProfileIfNeeded(vehicle, body);

            Map map = vehicle.Map;
            if (leg.FullSpeedArrival)
            {
                leg.AllowCollision = true;
            }
            leg.DestPos.x = Mathf.Clamp(leg.DestPos.x, 2f, map.Size.x - 2f);
            leg.DestPos.y = Mathf.Clamp(leg.DestPos.y, 2f, map.Size.z - 2f);
            if (leg.HasDestHeading)
            {
                leg.DestHeadingDeg = VehicleHeadingEngine.ClampAngle360(leg.DestHeadingDeg);
            }

            // Evaluate smart auto-reverse from the exact same anchor used by UI drag preview!
            ComputeLegAnchor(vehicle, body, appendQueue, out Vector2 anchorPos, out float anchorHead);

            // Wheeled vehicles cannot pivot in place; allow one gear change when reorienting near current pose.
            if (TryBuildWheeledTurnManeuver(map, vehicle, body, anchorPos, anchorHead, leg, ScratchManeuverLegs))
            {
                if (appendQueue && body.HasActiveOrder)
                {
                    for (int i = 0; i < ScratchManeuverLegs.Count; i++)
                    {
                        body.QueuedLegs.Add(ScratchManeuverLegs[i]);
                    }
                    return true;
                }

                body.QueuedLegs.Clear();
                for (int i = 1; i < ScratchManeuverLegs.Count; i++)
                {
                    body.QueuedLegs.Add(ScratchManeuverLegs[i]);
                }
                body.FromVfGotoJob = fromVfGoto;
                if (!fromVfGoto && vehicle.CurJobDef == JobDefOf.Goto)
                {
                    vehicle.jobs.EndCurrentJob(JobCondition.InterruptForced, false, false);
                }
                return ActivateLeg(vehicle, body, ScratchManeuverLegs[0]);
            }

            if (!leg.ForceReverse &&
                ShouldAutoReverse(body.Profile.DriveType, anchorPos, anchorHead, leg.DestPos, leg.HasDestHeading, leg.DestHeadingDeg, leg.FullSpeedArrival))
            {
                leg.ForceReverse = true;
            }

            if (appendQueue && body.HasActiveOrder)
            {
                body.QueuedLegs.Add(leg);
                return true;
            }

            body.QueuedLegs.Clear();
            body.FromVfGotoJob = fromVfGoto;
            if (!fromVfGoto && vehicle.CurJobDef == JobDefOf.Goto)
            {
                vehicle.jobs.EndCurrentJob(JobCondition.InterruptForced, false, false);
            }

            return ActivateLeg(vehicle, body, leg);
        }

        private static bool TryBuildWheeledTurnManeuver(
            Map map,
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            Vector2 anchorPos,
            float anchorHead,
            VehicleNavLeg finalLeg,
            List<VehicleNavLeg> outLegs)
        {
            outLegs.Clear();
            var p = body.Profile;
            if (p.DriveType != VehicleDriveType.Wheeled || finalLeg.FullSpeedArrival ||
                finalLeg.AllowCollision || finalLeg.TargetThing != null) return false;

            Vector2 delta = finalLeg.DestPos - anchorPos;
            float radius = p.MinTurnRadius;
            float distance = delta.magnitude;
            if (distance < 1.55f || distance > 2f * radius) return false;
            VehicleOBBCollision.ComputeObbAxes(anchorHead, out var right, out var front);
            float lateral = Vector2.Dot(delta, right);
            float along = Vector2.Dot(front, delta);
            if (distance * distance >= 2f * radius * Mathf.Abs(lateral)) return false;

            // A single arc cannot reach a point inside the turning circle. Back out
            // on the opposite lock until the final arc fits, with one gear change.
            bool reverse = finalLeg.ForceReverse || along < 0f;
            float side = Mathf.Sign(lateral);
            Vector2 center = anchorPos - right * (side * radius);
            float limit = Mathf.Min(1.1f, (distance + 2f) / radius);
            float best = float.PositiveInfinity;
            Vector2 bestCusp = default;
            bool bestReverse = false;
            int choices = finalLeg.HasDestHeading && !finalLeg.ForceReverse ? 2 : 1;
            for (int i = 0; i < choices; i++, reverse = !reverse)
            {
                float gear = reverse ? -1f : 1f;
                for (float angle = 0.08f; angle <= limit; angle += 0.08f)
                {
                    float heading = anchorHead + gear * side * angle * Mathf.Rad2Deg;
                    VehicleOBBCollision.ComputeObbAxes(heading, out var normal, out var forward);
                    Vector2 cusp = center + normal * (side * radius);
                    if (VehicleOBBCollision.CheckPose(map, vehicle, cusp, heading, p.HalfWidth, p.HalfLength).Kind != ObbHitKind.Clear)
                        break;
                    Vector2 remaining = finalLeg.DestPos - cusp;
                    float ahead = gear * Vector2.Dot(remaining, forward);
                    float across = gear * Vector2.Dot(remaining, normal);
                    if (radius * angle < 1.6f || ahead <= 0f || remaining.sqrMagnitude < 2.2f * radius * Mathf.Abs(across)) continue;

                    // The second arc turns twice the angle between its tangent and chord.
                    float cost = radius * angle + remaining.magnitude;
                    if (finalLeg.HasDestHeading)
                    {
                        float end = heading + 2f * Mathf.Atan2(across, ahead) * Mathf.Rad2Deg;
                        cost += Mathf.Abs(Mathf.DeltaAngle(end, finalLeg.DestHeadingDeg)) / 15f;
                    }
                    if (cost >= best) continue;
                    if (!VehicleOBBCollision.IsCorridorClear(map, vehicle, anchorPos, cusp, p.HalfWidth, p.HalfLength) ||
                        !VehicleOBBCollision.IsCorridorClear(map, vehicle, cusp, finalLeg.DestPos, p.HalfWidth, p.HalfLength))
                        continue;
                    best = cost;
                    bestCusp = cusp;
                    bestReverse = reverse;
                    if (!finalLeg.HasDestHeading) break;
                }
            }
            if (float.IsPositiveInfinity(best)) return false;
            outLegs.Add(new VehicleNavLeg { DestPos = bestCusp, ForceReverse = !bestReverse, ManeuverPoint = true });
            finalLeg.ForceReverse = bestReverse;
            outLegs.Add(finalLeg);
            return true;
        }

        private static bool ActivateLeg(VehiclePawn vehicle, VehiclePhysicsBody body, VehicleNavLeg leg)
        {
            RefreshProfileIfNeeded(vehicle, body);
            Map map = vehicle.Map;
            float finalHeading = leg.HasDestHeading ? leg.DestHeadingDeg : body.HeadingDeg;

            // Only nudge away from obstacles when NOT in collision/crush mode
            if (!leg.PivotInPlace && !leg.AllowCollision && !body.FromVfGotoJob)
            {
                ObbCollisionResult destHit = VehicleOBBCollision.CheckPose(
                    map, vehicle, leg.DestPos, finalHeading, body.Profile.HalfWidth * 0.92f, body.Profile.HalfLength * 0.92f, false);
                if (destHit.Kind != ObbHitKind.Clear)
                {
                    Vector2 nudged = leg.DestPos + destHit.PushNormal * 0.65f;
                    ObbCollisionResult retry = VehicleOBBCollision.CheckPose(
                        map, vehicle, nudged, finalHeading, body.Profile.HalfWidth * 0.92f, body.Profile.HalfLength * 0.92f, false);
                    if (retry.Kind == ObbHitKind.Clear)
                    {
                        leg.DestPos = nudged;
                    }
                }
            }

            // Promote only obstacles ahead of intended travel direction (never rear obstacles when driving forward,
            // and never front walls when reversing away!) into OverrideCrushThingIds.
            body.OverrideCrushThingIds.Clear();
            foreach (int id in body.LastBlockedThingIds)
            {
                body.OverrideCrushThingIds.Add(id);
            }
            body.LastBlockedThingIds.Clear();
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out Vector2 curFwd);
            Vector2 activateIntendedDir = leg.ForceReverse ? -curFwd : curFwd;
            CollectAlreadyTouchingObstacles(vehicle, body, activateIntendedDir, body.OverrideCrushThingIds);

            bool isFinalLeg = body.QueuedLegs.Count == 0;
            body.DropPlan();
            body.NextSafetyCheck = body.YieldUntil = body.YieldTicks = body.BackoffTicks = 0;
            body.RetriedApproach = body.PullForward = false;
            body.ProgressWaypoint = -1;
            body.WaitingForRoute = false;
            body.SearchDeadline = 0;
            bool hasRoute = BuildSmoothWaypoints(vehicle, body, leg, isFinalLeg);
            body.LastRouteCell = vehicle.Position;
            body.LastRoutePos = body.Pos;
            body.LastRouteSpeed = body.ForwardSpeed;
            body.WaitingForRoute = !hasRoute;
            body.NextRouteCheck = body.NextReplan = body.TrafficDeadline = 0;

            body.CurrentLeg = leg;
            body.EnteringQueuedTurn = false;
            body.MoveOwner = VehicleMoveOwner.Physics;
            body.HasContinuousPose = true;
            body.HasActiveOrder = true;
            body.HandbrakeCells = -1;
            body.BrakingToHalt = false;
            body.AligningFinalHeading = leg.PivotInPlace;
            body.ParkingGear = 0;
            body.DriftPhase = ArrivalDriftPhase.None;
            body.DriftFlickTicks = 0;
            body.CompletedArrivalDrift = false;
            body.PassedFullSpeedTarget = false;
            body.PostPassTicks = 0;
            body.FullSpeedPostPassDist = 0f;
            body.StuckTicks = 0;
            body.ReverseLockTicks = 0;

            NotifyMoving(vehicle, body, true);
            return true;
        }

        private static void NotifyMoving(VehiclePawn vehicle, VehiclePhysicsBody body, bool moving)
        {
            if (body.MovingNotified == moving) return;
            body.MovingNotified = moving;
            vehicle.animator?.SetBool(PropertyIds.Moving, moving);
            vehicle.EventRegistry[moving ? VehicleEventDefOf.MoveStart : VehicleEventDefOf.MoveStop].ExecuteEvents();
        }

        /// <summary>
        /// Convenience wrapper: Mode 1 (Avoid + StopAtPose).
        /// </summary>
        public static bool OrderStopAtPose(
            VehiclePawn vehicle,
            Vector2 destPos,
            float? destHeadingDeg = null,
            bool fromVfGoto = false)
        {
            var leg = new VehicleNavLeg
            {
                DestPos = destPos,
                HasDestHeading = destHeadingDeg.HasValue,
                DestHeadingDeg = destHeadingDeg ?? 0f,
                AllowCollision = false,
                FullSpeedArrival = false,
                ForceReverse = false,
                TargetThing = null
            };
            return OrderMoveLeg(vehicle, leg, appendQueue: false, fromVfGoto: fromVfGoto);
        }

        /// <summary>
        /// Convenience wrapper: Mode 2+3 combined (Collision/Crush + Full-Speed Charge).
        /// </summary>
        public static bool OrderRamTarget(VehiclePawn vehicle, LocalTargetInfo target)
        {
            if (vehicle == null || !target.IsValid) return false;
            Vector3 targetVec3 = target.HasThing && target.Thing != null && !target.Thing.Destroyed
                ? target.Thing.DrawPos
                : target.CenterVector3;

            var leg = new VehicleNavLeg
            {
                DestPos = new Vector2(targetVec3.x, targetVec3.z),
                HasDestHeading = false,
                DestHeadingDeg = 0f,
                AllowCollision = true,
                FullSpeedArrival = true,
                ForceReverse = false,
                TargetThing = target.HasThing ? target.Thing : null
            };
            return OrderMoveLeg(vehicle, leg, appendQueue: false, fromVfGoto: false);
        }

        /// <summary>
        /// Commands smooth inertia braking to a stop and clears queued legs.
        /// </summary>
        public static void OrderBrakeStop(VehiclePawn vehicle)
        {
            DirectDriving.Release(vehicle);
            if (vehicle == null || !Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) || !body.Initialized)
            {
                return;
            }
            bool wasPhysics = body.MoveOwner == VehicleMoveOwner.Physics;
            bool wasMoving = Mathf.Abs(body.ForwardSpeed) > 0.08f || Mathf.Abs(body.LateralSpeed) > 0.08f || Mathf.Abs(body.YawRateDeg) > 1f;
            body.ResetTransientNavigationState(clearBlockedAndHistory: false);
            body.BrakingToHalt = wasMoving;
            if (wasMoving && wasPhysics)
            {
                body.MoveOwner = VehicleMoveOwner.Physics;
            }
            if (!body.BrakingToHalt)
            {
                body.ForwardSpeed = 0f;
                body.LateralSpeed = 0f;
                body.Velocity = Vector2.zero;
                body.YawRateDeg = 0f;
                NotifyMoving(vehicle, body, false);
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

        private static void CheckRoute(VehiclePawn vehicle, VehiclePhysicsBody body, int tick)
        {
            // A map edit can relocate the pawn without updating the continuous pose.
            IntVec3 cell = vehicle.Position;
            if (cell != body.LastRouteCell && cell != new IntVec3(Mathf.FloorToInt(body.Pos.x), 0, Mathf.FloorToInt(body.Pos.y)))
            {
                body.Pos += new Vector2(cell.x - body.LastRouteCell.x, cell.z - body.LastRouteCell.z);
            }
            bool displaced = (body.Pos - body.LastRoutePos).sqrMagnitude >= 1f;
            bool speedChanged = Mathf.Abs(body.ForwardSpeed - body.LastRouteSpeed) > 2f;
            if (body.BackoffTicks > 0 && !displaced) return;
            if (!displaced && !speedChanged && tick < body.NextRouteCheck) return;
            body.NextRouteCheck = tick + (body.WaitingForRoute ? 30 : 10);

            if (!displaced && !speedChanged && tick < body.NextReplan)
            {
                // While stranded, detect a reopened straight path without repeating a full map search.
                if (!body.WaitingForRoute || (body.CurrentLeg.DestPos - body.Pos).sqrMagnitude > 48f * 48f ||
                    body.Waypoints.Count == 0 || RouteBlocked(vehicle, body, 48f)) return;
            }
            if (!displaced && !body.WaitingForRoute)
            {
                float speed = Mathf.Abs(body.ForwardSpeed);
                float horizon = Mathf.Clamp(10f + speed * speed / Mathf.Max(1f, body.Profile.MaxBrakeDecel), 14f, 32f);
                if (!RouteBlocked(vehicle, body, horizon)) return;
            }

            body.PullForward = false;
            body.BackoffTicks = body.ReverseLockTicks = 0;
            body.AligningFinalHeading = false;
            body.EnteringQueuedTurn = false;
            if (Mathf.Abs(body.ForwardSpeed) > 4f && !body.ApproachingVehicle)
            {
                body.WaitingForRoute = true;
                body.NextRouteCheck = body.NextReplan = tick + 2;
                return;
            }
            body.WaitingForRoute = !BuildSmoothWaypoints(vehicle, body, body.CurrentLeg, body.QueuedLegs.Count == 0);
            if (body.Planning != null) return;
            body.SearchDeadline = 0;
            if (body.WaitingForRoute) StartTrafficWait(body, tick);
            body.NextReplan = tick + (body.WaitingForRoute ? 180 : body.ApproachingVehicle ? 10 : 45);
        }

        private static void StartTrafficWait(VehiclePhysicsBody body, int tick)
        {
            if (body.TrafficDeadline != 0) return;
            body.TrafficOrigin = body.Pos;
            body.TrafficDeadline = tick + 480;
        }

        private static bool ConflictAhead(VehiclePawn vehicle, VehiclePhysicsBody body, TerrainPhysicsSample terrain,
            bool reverse, out Vector2? parked)
        {
            parked = null;
            var p = body.Profile;
            float speed = body.Velocity.magnitude;
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out var forward);
            Vector2 travel = speed > 0.2f ? body.Velocity / speed :
                (reverse ? -forward : forward);
            float stopping = speed * speed / (2f * Mathf.Max(0.1f, p.MaxBrakeDecel * terrain.BrakeGrip));
            float range = Mathf.Min(36f, stopping + 0.15f * speed + 0.55f);
            // Sweep the braking arc, including the outside corner of a turning hull.
            if (speed > 0.65f)
            {
                float yaw = body.YawRateDeg / speed;
                Vector2 pos = body.Pos;
                int steps = Mathf.Clamp(Mathf.CeilToInt(range / 0.55f), 1, 48);
                for (int i = 1; i <= steps; i++)
                {
                    float turn = yaw * range * (i - 0.5f) / steps * Mathf.Deg2Rad;
                    float c = Mathf.Cos(turn), s = Mathf.Sin(turn);
                    pos += new Vector2(travel.x * c + travel.y * s, travel.y * c - travel.x * s) * (range / steps);
                    var hit = VehicleOBBCollision.CheckPose(vehicle.Map, vehicle, pos,
                        body.HeadingDeg + yaw * range * i / steps, p.HalfWidth, p.HalfLength, ignoreVehicles: true);
                    if (hit.Kind != ObbHitKind.Clear && hit.HitThing is not Building_Door) return true;
                }
            }

            foreach (var other in VehiclesOn(vehicle.Map))
            {
                if (other == vehicle || !other.Spawned || other.Flying || other.Map != vehicle.Map) continue;
                if (!TryGetContinuousPose(other, out var center, out float heading, out _))
                {
                    var tc = other.TrueCenter();
                    center = new Vector2(tc.x, tc.z);
                    heading = other.FullRotation.AsAngle;
                }
                Vector2 delta = center - body.Pos;
                if (delta.sqrMagnitude > 64f * 64f || Vector2.Dot(travel, delta) <= 0f) continue;
                TryGetVelocity(other, out _, out var velocity);
                float alignment = Vector2.Dot(velocity.normalized, travel);
                bool crossing = velocity.sqrMagnitude > 0.25f && Mathf.Abs(alignment) < 0.7f;
                float probeSpeed = Mathf.Max(speed, 1f);
                float horizon = Mathf.Clamp(range / probeSpeed + (crossing ? 0.65f : 0.25f), 0.55f, 3f);
                // Do not project the current gear past the next stop.
                if (body.ParkingGear != 0 && velocity.sqrMagnitude < 0.04f)
                    horizon = Mathf.Min(horizon, Mathf.Max(stopping, body.ParkingArcLeft * Mathf.Deg2Rad * p.MinTurnRadius) / probeSpeed);
                // Leave a stopped leader room to reverse out of a blocked turn.
                if (!reverse && velocity.sqrMagnitude < 0.04f && Bodies.TryGetValue(other, out var leader) &&
                    leader.HasActiveOrder && (leader.BackoffTicks > 0 || leader.TrafficDeadline != 0 || leader.WaitingForRoute))
                    horizon += 3f / probeSpeed;
                Vector2 closing = travel * probeSpeed - velocity;
                float closest = Mathf.Clamp(Vector2.Dot(delta, closing) / Mathf.Max(0.01f, closing.sqrMagnitude), 0f, horizon);
                VehicleStatConverter.GetHullHalfExtents(other.VehicleDef, out float w, out float l);
                float radius = p.HalfLength + p.HalfWidth + w + l + 1f;
                if ((delta - closing * closest).sqrMagnitude > radius * radius) continue;
                // A consistent right of way prevents both drivers repeatedly braking and restarting.
                if (crossing && vehicle.thingIDNumber < other.thingIDNumber && speed > 1f &&
                    Bodies.TryGetValue(other, out var ob) && ob.HasActiveOrder && !ob.CurrentLeg.AllowCollision &&
                    Vector2.Dot(velocity, delta) < 0f && delta.magnitude > radius) continue;
                int samples = Mathf.Clamp(Mathf.CeilToInt(horizon * closing.magnitude / 0.7f), 2, 48);
                for (int i = 1; i <= samples; i++)
                {
                    float time = horizon * i / samples;
                    if (VehicleOBBCollision.IntersectsObb(body.Pos + closing * time, body.HeadingDeg,
                        p.HalfWidth + 0.15f, p.HalfLength + 0.35f, center, heading, w, l, out _, out _))
                    {
                        if (velocity.sqrMagnitude < 0.04f) parked = center;
                        return true;
                    }
                }
            }
            return false;
        }

        // Two adjacent hulls may have room to pull apart but not to pivot in place.
        private static bool TryClearTurn(VehiclePawn vehicle, VehiclePhysicsBody body, Vector2 other, int tick)
        {
            if (body.RetriedApproach || body.BackoffTicks != 0 || body.CurrentLeg.TargetThing != null ||
                body.Profile.DriveType != VehicleDriveType.Tracked || body.AligningFinalHeading) return false;
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out var forward);
            bool pull = Vector2.Dot(body.Pos - other, forward) > 0f;
            Vector2 end = body.Pos + forward * (pull ? 3f : -3f);
            if (!VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, body.Pos, end,
                body.Profile.HalfWidth, body.Profile.HalfLength, 0f)) return false;
            StartTrafficWait(body, tick);
            body.PullForward = pull;
            body.BackoffTicks = 60;
            body.RetriedApproach = true;
            body.WaitingForRoute = false;
            body.NextSafetyCheck = 0;
            return true;
        }

        private static void HandleStoppedTraffic(VehiclePawn vehicle, VehiclePhysicsBody body, int tick,
            bool reverse, Vector2? parked)
        {
            body.YieldTicks += 3;
            if (body.YieldTicks == 36) StartTrafficWait(body, tick);
            if (parked.HasValue && body.YieldTicks == 72 && TryClearTurn(vehicle, body, parked.Value, tick)) return;
            if (!parked.HasValue || reverse || body.CurrentLeg.ForceReverse || body.RetriedApproach) return;

            if (body.YieldTicks == 36)
            {
                if (body.Profile.DriveType == VehicleDriveType.Tracked)
                    body.RetriedApproach = TryPassStoppedVehicle(vehicle, body, parked.Value);
                else if (body.ReverseLockTicks == 0)
                    body.ReverseLockTicks = 60;
            }
            else if (body.YieldTicks == 72)
            {
                body.RetriedApproach = true;
                body.BackoffTicks = 60;
            }
        }

        // A route can clear the hull but still intersect the safety margin at launch.
        private static bool TryPassStoppedVehicle(VehiclePawn vehicle, VehiclePhysicsBody body, Vector2 center)
        {
            if (body.WaypointIndex >= body.Waypoints.Count) return false;
            var p = body.Profile;
            Vector2 next = body.Waypoints[body.WaypointIndex];
            Vector2 dir = (next - body.Pos).normalized;
            Vector2 side = new Vector2(dir.y, -dir.x);
            if (Vector2.Dot(center - body.Pos, side) > 0f) side = -side;
            float lead = Mathf.Max(6f, p.HalfLength * 2f);
            if ((next - body.Pos).sqrMagnitude < lead * lead) return false;
            for (int i = 1; i <= 3; i++)
            {
                Vector2 via = body.Pos + dir * lead + side * (i * 2f);
                if (!VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, body.Pos, via,
                        p.HalfWidth, p.HalfLength, 0.55f) ||
                    !VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, via,
                        Vector2.MoveTowards(via, next, 14f), p.HalfWidth, p.HalfLength, 0.35f)) continue;
                body.Waypoints.Insert(body.WaypointIndex, via);
                body.LocalDetour = true;
                body.ProgressWaypoint = -1;
                return true;
            }
            return false;
        }

        private static bool RouteBlocked(VehiclePawn vehicle, VehiclePhysicsBody body, float horizon)
        {
            Vector2 start = body.Pos;
            for (int i = body.WaypointIndex; i < body.Waypoints.Count && horizon > 0f; i++)
            {
                Vector2 delta = body.Waypoints[i] - start;
                float length = delta.magnitude;
                if (length < 0.1f) continue;
                // When braking alongside the final point, a corridor aimed at it turns the
                // hull sideways. Keep checking the actual swept pose in StepBodyTick instead.
                if (i == body.Waypoints.Count - 1 && i == body.WaypointIndex && body.QueuedLegs.Count == 0 &&
                    body.Profile.DriveType == VehicleDriveType.Wheeled && length <= 1.55f &&
                    body.Waypoints[i] == body.CurrentLeg.DestPos)
                {
                    VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out Vector2 forward);
                    float along = Vector2.Dot(delta, forward) * (body.CurrentLeg.ForceReverse ? -1f : 1f);
                    if (along < length * Mathf.Cos(80f * Mathf.Deg2Rad)) return false;
                }
                Vector2 end = length > horizon ? start + delta * (horizon / length) : body.Waypoints[i];
                if (!VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, start, end,
                    body.Profile.HalfWidth, body.Profile.HalfLength, 0f, body.OverrideCrushThingIds)) return true;
                horizon -= length;
                start = end;
            }
            return false;
        }

        private static bool BuildSmoothWaypoints(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehicleNavLeg leg,
            bool isFinalLeg)
        {
            body.Waypoints.Clear();
            body.LocalDetour = false;
            body.ApproachingVehicle = false;
            body.WaypointIndex = 0;

            Map map = vehicle.Map;
            Vector2 startPos = body.Pos;
            Vector2 destPos = leg.DestPos;
            float hw = body.Profile.HalfWidth;
            float hl = body.Profile.HalfLength;

            bool parking = isFinalLeg && leg.HasDestHeading && !leg.AllowCollision && !leg.ForceReverse &&
                !leg.FullSpeedArrival && leg.TargetThing == null && !SmoothVehicleMod.Settings.enableArrivalHandbrakeDrift &&
                (destPos - startPos).sqrMagnitude > 64f;
            // Tracked vehicles can face the requested direction in place if there is room to pivot.
            float pivot = Mathf.Sqrt(hw * hw + hl * hl) + 0.5f;
            bool approach = parking && (body.Profile.DriveType == VehicleDriveType.Wheeled ||
                VehicleOBBCollision.CheckPose(map, vehicle, destPos, 0f, pivot, pivot).Kind != ObbHitKind.Clear);
            if (!leg.AllowCollision && (destPos - startPos).sqrMagnitude > 64f * 64f)
            {
                BeginSearch(body, PlanRoute(vehicle, body, leg, isFinalLeg, approach, null));
                return false;
            }
            if (approach &&
                LocalVehiclePlanner.TryPark(vehicle, body, leg, startPos, body.HeadingDeg))
            {
                body.LocalDetour = true;
                return true;
            }

            // In AllowCollision mode, direct straight line through buildings/rock is allowed unless impassable water/map-edge blocks it!
            HashSet<int> overrideIds = body.OverrideCrushThingIds.Count > 0 ? body.OverrideCrushThingIds : null;
            bool directClear = leg.AllowCollision
                ? IsCorridorFreeOfImpassableTerrain(map, startPos, destPos)
                : VehicleOBBCollision.IsCorridorClear(map, vehicle, startPos, destPos, hw, hl, 0.48f, overrideIds);

            if (!directClear && leg.ForceReverse && !leg.AllowCollision)
            {
                Vector2 deltaRev = destPos - startPos;
                float distRev = deltaRev.magnitude;
                if (distRev > 0.35f)
                {
                    Vector2 dirRev = deltaRev / distRev;
                    Vector2 pullPos = startPos + dirRev * Mathf.Min(1.25f, distRev * 0.5f);
                    if (VehicleOBBCollision.IsStrictlySeparatingMove(
                            map, vehicle, startPos, body.HeadingDeg, pullPos, body.HeadingDeg, hw, hl, false, overrideIds) &&
                        VehicleOBBCollision.IsCorridorClear(map, vehicle, pullPos, destPos, hw, hl, 0.35f, overrideIds))
                    {
                        directClear = true;
                    }
                }
            }

            if (directClear)
            {
                AppendWithWheeledApproachPrePoint(map, vehicle, body, startPos, destPos, leg, isFinalLeg);
                return true;
            }

            // Moving traffic needs a different response from a parked vehicle or a wall.
            Vector2? obstacle = null;
            if (!leg.AllowCollision &&
                TryBuildVehicleBypassDetour(map, vehicle, body, startPos, destPos, hw, hl, overrideIds, leg, isFinalLeg, out bool wait, out obstacle))
            {
                return !wait;
            }

            BeginSearch(body, PlanRoute(vehicle, body, leg, isFinalLeg, approach, obstacle));
            return false;
        }

        // Exclude pause time without scaling the search allowance with game speed.
        private static long pauseStart, pausedTime;
        private static long SearchTime => (pauseStart != 0 ? pauseStart : Stopwatch.GetTimestamp()) - pausedTime;

        internal static void UpdateSearchClock(bool paused)
        {
            if (paused == (pauseStart != 0)) return;
            if (paused) pauseStart = Stopwatch.GetTimestamp();
            else
            {
                pausedTime += Stopwatch.GetTimestamp() - pauseStart;
                pauseStart = 0;
            }
        }

        private static void BeginSearch(VehiclePhysicsBody body, IEnumerable<bool> plan)
        {
            if (body.SearchDeadline == 0)
            {
                body.SearchDeadline = SearchTime + Stopwatch.Frequency * 3 / 2;
                body.Retried = false;
            }
            body.NoPath = false;
            body.Planning = plan.GetEnumerator();
        }

        // Share the main-thread allowance across vehicles and accelerated game ticks.
        // A running slice cannot be interrupted, so also cap the work in each slice.
        private static int planningFrame = -1, frameRequests;
        private static long planningTime, sliceStart;
        private static readonly long FrameBudget = Stopwatch.Frequency / 800; // 1.25 ms
        private static readonly long SliceBudget = Stopwatch.Frequency / 4000; // 0.25 ms

        private static bool SliceUsed()
        {
            long elapsed = Stopwatch.GetTimestamp() - sliceStart;
            return elapsed >= SliceBudget || planningTime + elapsed >= FrameBudget;
        }

        private static void AdvancePlan(VehiclePawn vehicle, VehiclePhysicsBody body, int tick)
        {
            if (planningFrame != Time.frameCount)
            {
                planningFrame = Time.frameCount;
                frameRequests = 0;
                planningTime = 0;
            }
            if (planningTime >= FrameBudget) return;
            long started = sliceStart = System.Diagnostics.Stopwatch.GetTimestamp();
            bool success = false;
            try
            {
                if (body.Planning.MoveNext())
                {
                    if (!body.Planning.Current) return;
                    success = SearchTime < body.SearchDeadline;
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[VehiclePhysics] Route for {vehicle.LabelShort}: {ex.Message}");
            }
            finally
            {
                planningTime += System.Diagnostics.Stopwatch.GetTimestamp() - started;
            }
            body.DropPlan();
            body.WaitingForRoute = !success;
            if (success)
            {
                body.NextRouteCheck = tick + 8;
                body.NextReplan = tick + 20;
                body.SearchDeadline = 0;
                body.ProgressWaypoint = -1;
                return;
            }
            body.Waypoints.Clear();
            if (!body.NoPath && body.Retried && !body.RetriedApproach && body.TrafficDeadline != 0 &&
                body.Velocity.sqrMagnitude < 0.04f && !body.CurrentLeg.ForceReverse &&
                body.CurrentLeg.TargetThing == null && body.Profile.DriveType == VehicleDriveType.Wheeled)
            {
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out var front);
                if (VehicleOBBCollision.IsCorridorClear(vehicle.Map, vehicle, body.Pos, body.Pos - front * 3f,
                    body.Profile.HalfWidth, body.Profile.HalfLength, 0f))
                {
                    body.WaitingForRoute = false;
                    body.BackoffTicks = 70;
                    body.RetriedApproach = true;
                    body.NextSafetyCheck = 0;
                    return;
                }
            }
            if ((body.NoPath && body.Velocity.sqrMagnitude < 0.04f) || SearchTime >= body.SearchDeadline ||
                body.CurrentLeg.AllowCollision || body.CurrentLeg.FullSpeedArrival)
            {
                OrderBrakeStop(vehicle);
                return;
            }
            body.NextRouteCheck = body.NextReplan = tick + (body.Retried ? 30 : 8);
            body.Retried = true;
        }

        // False yields control until the next tick. True publishes a complete, checked route.
        private static IEnumerable<bool> PlanRoute(VehiclePawn vehicle, VehiclePhysicsBody body,
            VehicleNavLeg leg, bool final, bool approach, Vector2? obstacle)
        {
            Map map = vehicle.Map;
            var origin = body.Pos;
            bool local = !leg.AllowCollision && !leg.FullSpeedArrival && !leg.ForceReverse &&
                (leg.DestPos - origin).sqrMagnitude <= 48f * 48f;
            var p = body.Profile;
            float hw = p.HalfWidth, hl = p.HalfLength;
            if (!leg.AllowCollision && (leg.DestPos - origin).sqrMagnitude > 64f * 64f)
            {
                // Keep long, open roads straight without scanning the entire map on mouse-up.
                Vector2 start = origin;
                while ((leg.DestPos - start).sqrMagnitude > 0.01f)
                {
                    var endPoint = Vector2.MoveTowards(start, leg.DestPos, 40f);
                    if (!VehicleOBBCollision.IsCorridorClear(map, vehicle, start, endPoint, hw, hl, 0.48f,
                        body.OverrideCrushThingIds)) break;
                    start = endPoint;
                    if ((leg.DestPos - start).sqrMagnitude <= 0.01f)
                    {
                        if ((body.Pos - origin).sqrMagnitude > 1f) yield break;
                        AppendWithWheeledApproachPrePoint(map, vehicle, body, origin, leg.DestPos, leg, final);
                        yield return true;
                        yield break;
                    }
                    if (SliceUsed()) yield return false;
                }
            }
            // Find the nearer end of a short obstruction. This point only guides the arc search.
            if (local && obstacle.HasValue)
            {
                var delta = leg.DestPos - origin;
                var right = new Vector2(delta.y, -delta.x).normalized;
                var heading = Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg;
                float side = Vector2.Dot(obstacle.Value - origin, right) > 0f ? -1f : 1f;
                for (int i = 0; i < 24; i++, side = -side)
                {
                    var point = obstacle.Value + right * (side * (hw + 1.5f + i / 2));
                    if (VehicleOBBCollision.CheckPose(map, vehicle, point, heading, hw + 1f, hl + 0.5f).Kind
                        != ObbHitKind.Clear) continue;
                    body.Waypoints.Add(point);
                    break;
                }
            }
            if (local && body.Waypoints.Count > 0)
            {
                body.Waypoints.Add(leg.DestPos);
                foreach (bool found in LocalVehiclePlanner.TryPlan(vehicle, body, leg.DestPos, approach ? leg : null, 80))
                {
                    if (found)
                    {
                        if ((body.Pos - origin).sqrMagnitude > 1f || RouteBlocked(vehicle, body, 12f)) yield break;
                        body.LocalDetour = true;
                        yield return true;
                        yield break;
                    }
                    if (SliceUsed()) yield return false;
                }
                body.Waypoints.Clear();
                yield return false;
            }
            // Don't starve the first request behind route cleanup. Reserve extra time for a second.
            var key = (map.uniqueID, vehicle.VehicleDef);
            while (frameRequests >= 2 || (frameRequests != 0 && planningTime >= 2 * SliceBudget) ||
                (activeSearches.TryGetValue(key, out var previous) && !previous.IsCompleted))
                yield return false;
            frameRequests++;
            origin = body.Pos;
            var finder = map.GetCachedMapComponent<VehiclePathingSystem>()?.PathFinder;
            if (finder == null) yield break;
            var end = new IntVec3(Mathf.Clamp((int)leg.DestPos.x, 1, map.Size.x - 2), 0,
                Mathf.Clamp((int)leg.DestPos.y, 1, map.Size.z - 2));
            var ctx = PathSettings.For(vehicle);
            ctx.search = leg.AllowCollision ? PathSettings.GridSetting.BreachWalls : PathSettings.GridSetting.None;
            ctx.rotation = vehicle.FullRotation;
            var request = finder.RequestPath(vehicle.Position.ToPathNode(), end.ToPathNode(), ctx);
            if (request == null) yield break;
            activeSearches[key] = request;
            List<Vector2> nodes;
            try
            {
                do { yield return false; } while (!request.IsCompleted);
                var raw = request.GetPath();
                using var lease = raw as IDisposable;
                if (raw == null || !raw.IsValid)
                {
                    body.NoPath = true;
                    yield break;
                }
                // Read CoreLib's (x, z) pairs directly instead of materializing two more path lists.
                var cells = raw.Nodes;
                nodes = new List<Vector2>(cells.Count + 1) { origin };
                for (int i = cells.Count - 1; i >= 0; i--)
                {
                    var n = cells[i];
                    var point = new Vector2(n.x + 0.5f, n.y + 0.5f);
                    if ((point - nodes[^1]).sqrMagnitude > 0.25f) nodes.Add(point);
                }
            }
            finally
            {
                ReleasePath(key, request);
            }
            if (nodes.Count < 2) yield break;
            nodes[^1] = leg.DestPos;
            if (!leg.AllowCollision)
            {
                for (int i = 1; i < nodes.Count - 1; i += 16)
                {
                    NudgeWaypointsAwayFromWalls(map, vehicle, nodes, hw, hl, body.OverrideCrushThingIds, i);
                    if (SliceUsed()) yield return false;
                }
            }
            int probes = 0;
            bool connected = true;
            for (int anchor = 0; anchor < nodes.Count - 1;)
            {
                int blockedStep = 0, next = anchor;
                // Bound each string-pull probe. Never silently accept a blocked adjacent cell.
                for (int i = Math.Min(nodes.Count - 1, anchor + 40); i > anchor; i--)
                {
                    if (++probes > 6)
                    {
                        probes = 1;
                        if (SliceUsed()) yield return false;
                    }
                    bool clear = leg.AllowCollision
                        ? IsCorridorFreeOfImpassableTerrain(map, nodes[anchor], nodes[i])
                        : VehicleOBBCollision.IsCorridorClear(map, vehicle, nodes[anchor], nodes[i],
                            hw, hl, i == anchor + 1 ? 0f : 0.48f, body.OverrideCrushThingIds, ref blockedStep);
                    if (clear) { next = i; break; }
                }
                if (next == anchor && anchor > 0 && !leg.AllowCollision)
                {
                    // VF can hug a corner tighter than the hull permits. Shift the turn, checking both legs.
                    Vector2 prev = body.Waypoints.Count > 1 ? body.Waypoints[^2] : origin;
                    int exit = Math.Min(nodes.Count - 1, anchor + 10);
                    Vector2 d = (nodes[exit] - prev).normalized;
                    Vector2 right = new Vector2(d.y, -d.x);
                    for (int k = 0; k < 16; k++)
                    {
                        float offset = (k % 2 == 0 ? 1f : -1f) * (2f + 2f * (k % 8 / 2));
                        Vector2 via = nodes[anchor] + right * offset;
                        Vector2 entry = k < 8 ? prev : Vector2.MoveTowards(nodes[anchor], prev, hl + 2f);
                        if (SliceUsed()) yield return false;
                        if (!VehicleOBBCollision.IsCorridorClear(map, vehicle, entry, via, hw, hl, 0.35f, body.OverrideCrushThingIds) ||
                            !VehicleOBBCollision.IsCorridorClear(map, vehicle, via, nodes[exit], hw, hl, 0.35f, body.OverrideCrushThingIds)) continue;
                        if (entry != prev)
                        {
                            body.Waypoints[^1] = entry;
                            body.Waypoints.Add(via);
                        }
                        else body.Waypoints[^1] = via;
                        nodes[anchor] = via;
                        next = exit;
                        break;
                    }
                }
                if (next == anchor)
                {
                    connected = false;
                    body.Waypoints.Add(leg.DestPos);
                    break;
                }
                if (next == nodes.Count - 1)
                    AppendWithWheeledApproachPrePoint(map, vehicle, body, nodes[anchor], leg.DestPos, leg, final);
                else body.Waypoints.Add(nodes[next]);
                anchor = next;
            }
            bool wheelApproach = p.DriveType == VehicleDriveType.Wheeled && !leg.AllowCollision &&
                !leg.ForceReverse && !leg.FullSpeedArrival && (leg.DestPos - origin).sqrMagnitude <= 80f * 80f;
            if ((local || wheelApproach) && (!connected || body.Waypoints.Count is > 1 and <= 24))
            {
                foreach (bool found in LocalVehiclePlanner.TryPlan(vehicle, body, leg.DestPos, approach ? leg : null))
                {
                    if (found) { body.LocalDetour = connected = true; break; }
                    if (SliceUsed()) yield return false;
                }
            }
            if (!connected || (body.Pos - origin).sqrMagnitude > 1f ||
                (!leg.AllowCollision && RouteBlocked(vehicle, body, 12f))) yield break;
            yield return true;
        }

        private static void CollectAlreadyTouchingObstacles(VehiclePawn vehicle, VehiclePhysicsBody body, Vector2 intendedDir, HashSet<int> outIds)
        {
            Map map = vehicle?.Map;
            if (map == null) return;
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out Vector2 right, out Vector2 forward);
            float testW = body.Profile.HalfWidth + 0.55f;
            float testL = body.Profile.HalfLength + 0.60f;
            float extX = Mathf.Abs(right.x) * testW + Mathf.Abs(forward.x) * testL;
            float extZ = Mathf.Abs(right.y) * testW + Mathf.Abs(forward.y) * testL;

            int minX = Mathf.Max(0, Mathf.FloorToInt(body.Pos.x - extX));
            int maxX = Mathf.Min(map.Size.x - 1, Mathf.FloorToInt(body.Pos.x + extX));
            int minZ = Mathf.Max(0, Mathf.FloorToInt(body.Pos.y - extZ));
            int maxZ = Mathf.Min(map.Size.z - 1, Mathf.FloorToInt(body.Pos.y + extZ));

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    Vector2 d = new Vector2(x + 0.5f, z + 0.5f) - body.Pos;
                    if (Mathf.Abs(Vector2.Dot(d, right)) > testW || Mathf.Abs(Vector2.Dot(d, forward)) > testL)
                    {
                        continue;
                    }
                    if (Vector2.Dot(d, intendedDir) < 0.05f)
                    {
                        continue;
                    }
                    IntVec3 cell = new IntVec3(x, 0, z);
                    var things = map.thingGrid.ThingsListAtFast(cell);
                    for (int i = 0; i < things.Count; i++)
                    {
                        Thing t = things[i];
                        if (t == null || t == vehicle || t.Destroyed || !t.Spawned) continue;
                        if (t is Plant pl && pl.def?.plant?.IsTree == true)
                        {
                            outIds.Add(pl.thingIDNumber);
                        }
                        else if (t is Building b && b.def.useHitPoints && b.def.destroyable &&
                                 (b.def.passability == Traversability.Impassable || b.def.fillPercent > 0.35f))
                        {
                            outIds.Add(b.thingIDNumber);
                        }
                        else if (t.def != null && t.def.category == ThingCategory.Item && VehicleEnvironmentPhysics.IsStoneOrSlagChunk(t))
                        {
                            outIds.Add(t.thingIDNumber);
                        }
                    }
                }
            }
        }

        private static void NudgeWaypointsAwayFromWalls(
            Map map,
            VehiclePawn vehicle,
            List<Vector2> pts,
            float halfW,
            float halfL,
            HashSet<int> overrideIds, int first)
        {
            if (map == null || pts == null || pts.Count < 2) return;
            int searchR = Mathf.Clamp(Mathf.CeilToInt(Mathf.Max(halfW, halfL) + 1.2f), 2, 4);
            var drive = VehicleStatConverter.ClassifyDriveType(vehicle.VehicleDef);
            float clearRadius = Mathf.Max(halfW, 1.0f) + 1.15f;

            // Only adjust intermediate points (keep final destination exact!)
            for (int idx = first; idx < Math.Min(pts.Count - 1, first + 16); idx++)
            {
                Vector2 p = pts[idx];
                int cx = Mathf.FloorToInt(p.x);
                int cz = Mathf.FloorToInt(p.y);
                Vector2 repel = Vector2.zero;

                for (int dz = -searchR; dz <= searchR; dz++)
                {
                    for (int dx = -searchR; dx <= searchR; dx++)
                    {
                        if (dx == 0 && dz == 0) continue;
                        // Cells outside the repulsion radius cannot move this waypoint.
                        Vector2 away = p - new Vector2(cx + dx + 0.5f, cz + dz + 0.5f);
                        if (away.sqrMagnitude >= clearRadius * clearRadius) continue;
                        IntVec3 c = new IntVec3(cx + dx, 0, cz + dz);
                        if (!c.InBounds(map)) continue;

                        bool solid = false;
                        TerrainDef terr = map.terrainGrid.TerrainAt(c);
                        if (terr != null && terr.passability == Traversability.Impassable)
                        {
                            solid = true;
                        }
                        else
                        {
                            Building b = c.GetEdifice(map);
                            if (b != null && b.def.passability == Traversability.Impassable &&
                                (overrideIds == null || !overrideIds.Contains(b.thingIDNumber)))
                            {
                                solid = true;
                            }
                            else
                            {
                                var cellThings = map.thingGrid.ThingsListAtFast(c);
                                for (int ti = 0; ti < cellThings.Count; ti++)
                                {
                                    Thing thing = cellThings[ti];
                                    if (thing == vehicle || thing.Destroyed || overrideIds?.Contains(thing.thingIDNumber) == true) continue;
                                    if (thing is VehiclePawn ov ? !ov.Flying : VehicleOBBCollision.BlocksDrive(thing, drive))
                                    {
                                        solid = true;
                                        break;
                                    }
                                }
                            }
                        }

                        if (!solid) continue;
                        float d = away.magnitude;
                        if (d > 0.05f && d < clearRadius)
                        {
                            float w = (clearRadius - d) / (d * d);
                            repel += (away / d) * w;
                        }
                    }
                }

                if (repel.sqrMagnitude > 0.01f)
                {
                    Vector2 dir = repel.normalized;
                    float segHead = idx + 1 < pts.Count
                        ? Mathf.Atan2(pts[idx + 1].x - p.x, pts[idx + 1].y - p.y) * Mathf.Rad2Deg
                        : 0f;

                    for (int t = 0; t < WallNudgeTries.Length; t++)
                    {
                        Vector2 cand = p + dir * WallNudgeTries[t];
                        ObbCollisionResult check = VehicleOBBCollision.CheckPose(
                            map, vehicle, cand, segHead, halfW + 0.15f, halfL + 0.10f, false, overrideIds);
                        if (check.Kind == ObbHitKind.Clear)
                        {
                            pts[idx] = cand;
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// When Avoid-Mode straight corridor is blocked by another vehicle (invisible to VF's static grid PathFinder),
        /// computes a clean lateral bypass waypoint around the blocking vehicle on whichever flank is shorter and clear.
        /// </summary>
        private static bool TryBuildVehicleBypassDetour(
            Map map,
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            Vector2 startPos,
            Vector2 destPos,
            float halfW,
            float halfL,
            HashSet<int> overrideIds,
            VehicleNavLeg leg,
            bool isFinalLeg, out bool wait, out Vector2? obstacle)
        {
            obstacle = null;
            wait = false;
            Vector2 delta = destPos - startPos;
            float dist = delta.magnitude;
            if (dist < 1.0f) return false;

            float heading = Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg;
            int steps = Mathf.Max(2, Mathf.CeilToInt(dist / 0.75f));
            VehiclePawn blocker = null;
            for (int i = 1; i <= steps; i++)
            {
                Vector2 p = Vector2.Lerp(startPos, destPos, i / (float)steps);
                ObbCollisionResult h = VehicleOBBCollision.CheckPose(map, vehicle, p, heading, halfW + 0.45f, halfL + 0.30f, false, overrideIds);
                if (h.Kind == ObbHitKind.OtherVehicle && h.HitThing is VehiclePawn bv)
                {
                    blocker = bv;
                    break;
                }
                if (h.Kind != ObbHitKind.Clear)
                {
                    if (h.Kind != ObbHitKind.OutOfBounds)
                        obstacle = new Vector2(h.HitCell.x + 0.5f, h.HitCell.z + 0.5f);
                    return false;
                }
            }
            if (blocker == null) return false;

            bool moving = TryGetVelocity(blocker, out _, out var velocity) && velocity.sqrMagnitude > 0.04f;
            bool ordered = Bodies.TryGetValue(blocker, out var other) && other.HasActiveOrder;
            Vector2 blockerCenter = TryGetContinuousPose(blocker, out Vector2 bp, out _, out _)
                ? bp
                : new Vector2(blocker.TrueCenter().x, blocker.TrueCenter().z);
            float blockerRad = Mathf.Max(blocker.VehicleDef.Size.x, blocker.VehicleDef.Size.z) * 0.50f;
            Vector2 dir = delta / dist;
            Vector2 perp = new Vector2(dir.y, -dir.x);

            if (ordered && Vector2.Dot(other.CurrentLeg.DestPos - blockerCenter, dir) < -1f &&
                Mathf.Abs(Vector2.Dot(other.CurrentLeg.DestPos - blockerCenter, perp)) < halfW + blockerRad &&
                dist > 12f)
            {
                // Opposing traffic passes on its own right, with a straight section through the meeting point.
                float offset = halfW + blockerRad + 0.8f;
                float lead = Mathf.Min(dist * 0.34f, Mathf.Max(7f, offset * 2.8f));
                Vector2 enter = startPos + dir * lead + perp * offset;
                Vector2 leave = destPos - dir * lead + perp * offset;
                if (VehicleOBBCollision.IsCorridorClear(map, vehicle, startPos, enter, halfW, halfL, 0.18f) &&
                    VehicleOBBCollision.IsCorridorClear(map, vehicle, enter, leave, halfW, halfL, 0.18f) &&
                    VehicleOBBCollision.IsCorridorClear(map, vehicle, leave, destPos, halfW, halfL, 0.18f))
                {
                    body.Waypoints.Add(enter);
                    body.Waypoints.Add(leave);
                    body.Waypoints.Add(destPos);
                    body.LocalDetour = true;
                    return true;
                }
            }
            if (ordered || moving)
            {
                // Moving blockers are handled by the predictive speed controller.
                body.Waypoints.Add(destPos);
                body.ApproachingVehicle = true;
                return true;
            }

            float bestCost = float.MaxValue;
            Vector2 bestDetour = Vector2.zero;
            bool found = false;

            for (int oi = 0; oi < 2 && !found; oi++)
            {
                float off = halfW + blockerRad + (oi == 0 ? 1.25f : 2.45f);
                for (int side = -1; side <= 1; side += 2)
                {
                    Vector2 cand = blockerCenter + perp * (side * off);
                    if (VehicleOBBCollision.IsCorridorClear(map, vehicle, startPos, cand, halfW, halfL, 0.32f, overrideIds) &&
                        VehicleOBBCollision.IsCorridorClear(map, vehicle, cand, destPos, halfW, halfL, 0.32f, overrideIds))
                    {
                        float cost = Vector2.Distance(startPos, cand) + Vector2.Distance(cand, destPos);
                        if (cost < bestCost)
                        {
                            bestCost = cost;
                            bestDetour = cand;
                            found = true;
                        }
                    }
                }
            }

            if (!found)
            {
                body.Waypoints.Add(destPos);
                if (dist < 7f && leg.HasDestHeading &&
                    VehicleOBBCollision.IsCorridorClear(map, vehicle, startPos, destPos, halfW, halfL, 0f))
                    return true;
                float gap = Vector2.Distance(startPos, blockerCenter) - halfL - blockerRad;
                float braking = 3f + body.ForwardSpeed * body.ForwardSpeed / Mathf.Max(1f, body.Profile.MaxBrakeDecel);
                wait = gap <= braking || body.WaitingForRoute;
                body.ApproachingVehicle = !wait;
                return true;
            }
            body.LocalDetour = true;
            body.Waypoints.Add(bestDetour);
            AppendWithWheeledApproachPrePoint(map, vehicle, body, bestDetour, destPos, leg, isFinalLeg);
            return true;
        }

        private static void AppendWithWheeledApproachPrePoint(
            Map map,
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            Vector2 fromPos,
            Vector2 destPos,
            VehicleNavLeg leg,
            bool isFinalLeg)
        {
            if (isFinalLeg &&
                !leg.FullSpeedArrival &&
                leg.HasDestHeading)
            {
                Vector2 toDest = destPos - fromPos;
                float dist = toDest.magnitude;
                if (dist >= 3.2f && (body.Profile.DriveType != VehicleDriveType.Wheeled || dist > body.Profile.MinTurnRadius))
                {
                    float approachDeg = Mathf.Atan2(toDest.x, toDest.y) * Mathf.Rad2Deg;
                    float desiredTravelDeg = leg.ForceReverse
                        ? VehicleHeadingEngine.ClampAngle360(leg.DestHeadingDeg + 180f)
                        : leg.DestHeadingDeg;
                    float headingDiff = Mathf.Abs(Mathf.DeltaAngle(approachDeg, desiredTravelDeg));

                    // Regime A (Small/Moderate angle offset 8..60 deg): smooth quadratic Bezier arc-in curve tangent to DestHeadingDeg
                    // for BOTH forward and reverse driving so hulls sweep naturally into DestPos already aligned!
                    // Regime B (Large angle offset > 60 deg): straight approach to DestPos, then pivot in place (or optional handbrake drift).
                    bool useSmallAngleCurve = headingDiff > 8f && headingDiff <= 60f;
                    bool useShortWheeledLoop = !leg.ForceReverse &&
                                               body.Profile.DriveType == VehicleDriveType.Wheeled &&
                                               headingDiff > 60f &&
                                               dist < 5.5f &&
                                               body.Profile.MinTurnRadius > 0.5f;

                    // A vehicle facing away needs room to turn before it can follow an approach curve.
                    if ((useSmallAngleCurve || useShortWheeledLoop) &&
                        (body.Profile.DriveType != VehicleDriveType.Wheeled || fromPos != body.Pos ||
                         Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg + (leg.ForceReverse ? 180f : 0f), approachDeg)) <= 42f))
                    {
                        VehicleOBBCollision.ComputeObbAxes(leg.DestHeadingDeg, out _, out Vector2 destFwd);
                        Vector2 arrivalTangent = leg.ForceReverse ? -destFwd : destFwd;
                        float maxLead = body.Profile.DriveType == VehicleDriveType.Wheeled ? 5.2f : 4.2f;
                        float leadDist = Mathf.Clamp(dist * 0.38f, 2.0f, maxLead);
                        Vector2 p1 = destPos - arrivalTangent * leadDist;

                        // Keep early segment straight on long moves, then enter a smooth 4-segment quadratic Bezier curve
                        // whose final tangent at t=1 is strictly parallel to DestHeadingDeg!
                        float curveSpan = leadDist * 2.2f;
                        Vector2 p0 = dist > curveSpan + 1.0f
                            ? fromPos + (toDest / dist) * (dist - curveSpan)
                            : fromPos;

                        // Maximum curvature occurs where the quadratic tangent is shortest.
                        if (body.Profile.DriveType == VehicleDriveType.Wheeled)
                        {
                            Vector2 a = p1 - p0;
                            Vector2 b = destPos - p1;
                            Vector2 change = b - a;
                            float t = -Vector2.Dot(a, change) / Mathf.Max(0.0001f, change.sqrMagnitude);
                            float shortest = Vector2.Lerp(a, b, t).magnitude;
                            if (2f * shortest * shortest * shortest < body.Profile.MinTurnRadius * Mathf.Abs(a.x * b.y - a.y * b.x))
                            {
                                body.Waypoints.Add(destPos);
                                return;
                            }
                        }

                        Vector2 b1 = 0.5625f * p0 + 0.3750f * p1 + 0.0625f * destPos; // t = 0.25
                        Vector2 b2 = 0.2500f * p0 + 0.5000f * p1 + 0.2500f * destPos; // t = 0.50
                        Vector2 b3 = 0.0625f * p0 + 0.3750f * p1 + 0.5625f * destPos; // t = 0.75

                        float hw = body.Profile.HalfWidth * 0.92f;
                        float hl = body.Profile.HalfLength * 0.92f;
                        bool clear = leg.AllowCollision
                            ? IsCorridorFreeOfImpassableTerrain(map, fromPos, b1) &&
                              IsCorridorFreeOfImpassableTerrain(map, b1, b2) &&
                              IsCorridorFreeOfImpassableTerrain(map, b2, b3) &&
                              IsCorridorFreeOfImpassableTerrain(map, b3, destPos)
                            : VehicleOBBCollision.IsCorridorClear(map, vehicle, fromPos, b1, hw, hl) &&
                              VehicleOBBCollision.IsCorridorClear(map, vehicle, b1, b2, hw, hl) &&
                              VehicleOBBCollision.IsCorridorClear(map, vehicle, b2, b3, hw, hl) &&
                              VehicleOBBCollision.IsCorridorClear(map, vehicle, b3, destPos, hw, hl);
                        if (clear)
                        {
                            if ((p0 - fromPos).sqrMagnitude > 0.64f)
                            {
                                body.Waypoints.Add(p0);
                            }
                            body.Waypoints.Add(b1);
                            body.Waypoints.Add(b2);
                            body.Waypoints.Add(b3);
                        }
                    }
                }
            }
            body.Waypoints.Add(destPos);
        }

        private static bool IsCorridorFreeOfImpassableTerrain(Map map, Vector2 from, Vector2 to)
        {
            if (map == null) return false;
            Vector2 delta = to - from;
            float dist = delta.magnitude;
            int steps = Mathf.Max(2, Mathf.CeilToInt(dist / 0.85f));
            for (int i = 1; i <= steps; i++)
            {
                Vector2 p = Vector2.Lerp(from, to, i / (float)steps);
                IntVec3 c = new IntVec3(Mathf.FloorToInt(p.x), 0, Mathf.FloorToInt(p.y));
                if (!c.InBounds(map)) return false;
                TerrainDef t = map.terrainGrid.TerrainAt(c);
                if (t != null && t.passability == Traversability.Impassable)
                {
                    return false;
                }
            }
            return true;
        }

        // ==================== HARMONY HOOKS ====================

        private static bool ShouldDeferToVanillaVf(VehiclePawn vehicle, LocalTargetInfo dest, PathEndMode peMode)
        {
            if (!dest.IsValid || vehicle?.Map == null)
            {
                return true;
            }
            if (peMode != PathEndMode.OnCell || vehicle.CurJob?.exitMapOnArrival == true)
            {
                return true;
            }
            if (dest.HasThing && dest.Thing != null)
            {
                return true;
            }
            IntVec3 cell = dest.Cell;
            // Home-map caravan departures use a travel duty without exitMapOnArrival.
            var duty = vehicle.mindState?.duty;
            if (duty?.def == DutyDefOf_Vehicles.TravelOrWaitVehicle && duty.focus.Cell == cell && vehicle.CurJob?.playerForced != true)
                return true;
            if (cell.x <= 1 || cell.z <= 1 || cell.x >= vehicle.Map.Size.x - 2 || cell.z >= vehicle.Map.Size.z - 2)
            {
                return true;
            }
            if (vehicle.CurJobDef != null && vehicle.CurJobDef != JobDefOf.Goto && vehicle.CurJobDef.defName != "IdleVehicle")
            {
                return true;
            }
            // Fleet routing needs VF path nodes. Work trips treat prolonged low-speed manoeuvres as a stalled route.
            if (AutoDriving != null && vehicle.GetComp(UtilityVehicle) is ThingComp rig && AutoDriving.Invoke(rig, null) is true)
                return true;
            if (TripOfVehicle != null && vehicle.CurJob?.playerForced != true &&
                vehicle.Map.GetComponent(WorkTrips) is MapComponent trips && TripOfVehicle.Invoke(trips, new object[] { vehicle }) != null)
                return true;
            return false;
        }

        // VF can start the Goto job synchronously before it writes endRot.
        private static bool BeginOrder(VehiclePathFollower __instance, in PathOrderData data, ref bool __result,
            out (VehiclePathFollower, PathOrderData) __state)
        {
            __state = pendingOrder;
            pendingOrder = (__instance, data);
            VehiclePawn vehicle = __instance.vehicle;
            if (vehicle.CurJobDef != JobDefOf.Goto || !Bodies.TryGetValue(vehicle, out var body) ||
                body.MoveOwner != VehicleMoveOwner.Physics || !body.FromVfGotoJob || !body.HasActiveOrder ||
                !KeyBindingDefOf.QueueOrder.IsDownEvent || !SupportsPhysics(vehicle))
                return true;

            // VF drains its queue only while following a native path.
            IntVec3 cell = data.destination;
            if (data.exitMapOnArrival || ShouldDeferToVanillaVf(vehicle, cell, PathEndMode.OnCell))
                return true;

            __result = OrderMoveLeg(vehicle, new VehicleNavLeg
            {
                DestPos = new Vector2(cell.x + 0.5f, cell.z + 0.5f),
                HasDestHeading = data.endRotation.IsValid,
                DestHeadingDeg = data.endRotation.IsValid ? data.endRotation.AsAngle : 0f
            }, appendQueue: true, fromVfGoto: true);
            if (__result)
            {
                RefPatherDest(__instance) = cell;
                RefPatherEndRot(__instance) = data.endRotation;
            }
            return false;
        }

        private static void EndOrder((VehiclePathFollower, PathOrderData) __state) => pendingOrder = __state;

        private static bool StartPath_Prefix(VehiclePathFollower __instance, LocalTargetInfo dest, PathEndMode peMode, bool ignoreReachability)
        {
            EnsureEnabledEpochSynced();
            VehiclePawn vehicle = __instance?.vehicle;
            if (vehicle == null)
            {
                return true;
            }

            DirectDriving.ReleaseForOrder(vehicle);
            if (!SupportsPhysics(vehicle) || !vehicle.Spawned || !vehicle.Drafted || !vehicle.CanMoveFinal || ShouldDeferToVanillaVf(vehicle, dest, peMode))
            {
                if (Bodies.TryGetValue(vehicle, out VehiclePhysicsBody existing))
                {
                    if (existing.HasActiveOrder || existing.IsActiveOrCoasting)
                    {
                        if (vehicle.Spawned && existing.LastMap == vehicle.Map)
                        {
                            SyncDiscreteVehicleState(vehicle, existing);
                        }
                        OrderBrakeStop(vehicle);
                        existing.BrakingToHalt = false;
                        existing.Velocity = Vector2.zero;
                        existing.ForwardSpeed = 0f;
                        existing.LateralSpeed = 0f;
                        existing.YawRateDeg = 0f;
                        existing.SuspensionOffset = Vector2.zero;
                        existing.SuspensionVel = Vector2.zero;
                    }
                    existing.MoveOwner = VehicleMoveOwner.VanillaVf;
                    NotifyMoving(vehicle, existing, false);
                    existing.HasContinuousPose = false;
                    existing.EnabledEpoch = physicsEnabledEpoch;
                }
                return true;
            }

            VehiclePhysicsBody body = EnsureInitialized(vehicle);
            if (body.BoggedInDeepWater)
            {
                Messages.Message(string.Format("VehiclePhysics_Stuck".TranslateSimple(), vehicle.LabelShort), vehicle, MessageTypeDefOf.RejectInput, false);
                body.MoveOwner = VehicleMoveOwner.None;
                if (vehicle.jobs?.curDriver is JobDriver_IdleVehicle || vehicle.CurJobDef?.defName == "IdleVehicle")
                {
                    StopVfPathSilently(__instance);
                }
                else
                {
                    __instance.PatherFailed();
                }
                return false;
            }

            Vector3 targetVec3 = dest.HasThing && dest.Thing != null && !dest.Thing.Destroyed && dest.Thing.Spawned
                ? dest.Thing.DrawPos
                : dest.CenterVector3;
            Vector2 destPos = new Vector2(targetVec3.x, targetVec3.z);
            Rot8 endRot = pendingOrder.Pather == __instance && dest.Cell == (IntVec3)pendingOrder.Order.destination
                ? pendingOrder.Order.endRotation : RefPatherEndRot(__instance);
            float? endHeading = endRot.IsValid ? endRot.AsAngle : (float?)null;

            if (OrderStopAtPose(vehicle, destPos, endHeading, fromVfGoto: true))
            {
                RefPatherDest(__instance) = dest;
                body.MoveOwner = VehicleMoveOwner.Physics;
                body.HasContinuousPose = true;
                return false;
            }

            body.MoveOwner = VehicleMoveOwner.VanillaVf;
            body.HasContinuousPose = false;
            return true;
        }

        private static bool PatherTick_Prefix(VehiclePathFollower __instance)
        {
            EnsureEnabledEpochSynced();
            VehiclePawn vehicle = __instance?.vehicle;
            if (!SupportsPhysics(vehicle) || !vehicle.Spawned)
            {
                return true;
            }

            VehiclePhysicsBody body = EnsureInitialized(vehicle);
            int curTick = Find.TickManager?.TicksGame ?? 0;

            if (body.MoveOwner == VehicleMoveOwner.VanillaVf)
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

                if (IsVanillaVfMoving(__instance))
                {
                    body.HasContinuousPose = false;
                    body.LastTickSimulated = curTick;
                    return true;
                }

                body.MoveOwner = VehicleMoveOwner.None;
                body.HasContinuousPose = true;
            }
            else if (body.MoveOwner == VehicleMoveOwner.None && !body.IsActiveOrCoasting && IsVanillaVfMoving(__instance))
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
                body.MoveOwner = VehicleMoveOwner.VanillaVf;
                body.HasContinuousPose = false;
                body.LastTickSimulated = curTick;
                return true;
            }
            else if (body.MoveOwner == VehicleMoveOwner.None && !body.IsActiveOrCoasting &&
                     (!body.HasContinuousPose || (vehicle.VehicleDef.graphicData.drawRotated &&
                       Rot8.FromAngle(body.HeadingDeg) != vehicle.FullRotation)))
            {
                Vector3 tc = vehicle.TrueCenter();
                body.Pos = new Vector2(tc.x, tc.z);
                body.PrevPos = body.Pos;
                body.HeadingDeg = VehicleHeadingEngine.ClampAngle360(vehicle.FullRotation.AsAngle);
                body.PrevHeadingDeg = body.HeadingDeg;
                body.HasContinuousPose = true;
            }

            if (body.LastTickSimulated == curTick)
            {
                return false;
            }
            body.LastTickSimulated = curTick;

            VehicleEntityCollision.TickActiveKnockbacks(curTick);

            if (vehicle.stances?.stunner?.Stunned == true)
            {
                StepSuspensionSpring(body, FixedDt);
                return false;
            }

            // Raid AI can replace Goto with Wait_Combat without stopping the vehicle pather.
            if (body.HasActiveOrder && (!vehicle.Drafted || !vehicle.CanMoveFinal ||
                (body.FromVfGotoJob && vehicle.CurJobDef == JobDefOf.Wait_Combat)))
            {
                OrderBrakeStop(vehicle);
            }

            if (body.IsActiveOrCoasting || DirectDriving.HasInput(vehicle))
            {
                StepBodyTick(vehicle, body, curTick);
                return false;
            }

            // Update stationary engine power state: 0% when engine off (undrafted/disabled), 12% idling when drafted & ready!
            if (body.BoggedInDeepWater && curTick - body.LastStationaryTerrainTick >= 15)
            {
                body.LastStationaryTerrainTick = curTick;
                body.CachedStationaryTerrain = VehicleEnvironmentPhysics.SampleTerrainPhysics(vehicle.Map, body.Pos, body.Profile.DriveType);
                if (!body.CachedStationaryTerrain.IsDeepWater)
                {
                    body.BoggedInDeepWater = false; // Rescued via bridge/terrain change!
                }
            }

            bool engineRunning = UpdateStationaryEnginePower(vehicle, body);

            // Stationary idle exhaust, damaged-engine smoke/sparks, and dynamic engine audio (cached terrain sample every 15 ticks!)
            if (vehicle.Drafted || body.Profile.EngineHealth < 0.72f)
            {
                RefreshProfileIfNeeded(vehicle, body);
                if (curTick - body.LastStationaryTerrainTick >= 15)
                {
                    body.LastStationaryTerrainTick = curTick;
                    body.CachedStationaryTerrain = SmoothVehicleMod.Settings.TerrainGripActive
                        ? VehicleEnvironmentPhysics.SampleTerrainPhysics(vehicle.Map, body.Pos, body.Profile.DriveType)
                        : new TerrainPhysicsSample(1f, 1f, 1f);
                }
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out Vector2 idleRight, out Vector2 idleFwd);
                VehicleVfxAndAudio.TickVehicleAtmosphere(vehicle, body, body.Profile, body.CachedStationaryTerrain, idleRight, idleFwd, curTick, engineRunning);
            }

            // Even when parked/stationary, keep any prone pawn pinned under the hull from standing up & apply static weight pressure!
            if (VehicleEntityCollision.DueForIdleCheck(vehicle, curTick) && SmoothVehicleMod.Settings.enableEntityCollisionPhysics && VehicleMod.settings.main.runOverPawns)
            {
                RefreshProfileIfNeeded(vehicle, body);
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out Vector2 sRight, out Vector2 sFwd);
                VehicleEntityCollision.StepEntityCollisions(vehicle, body, body.Profile, body.Pos, body.HeadingDeg, sRight, sFwd, curTick, out _, out _, out _, out _);
            }

            body.PrevPos = body.Pos;
            body.PrevHeadingDeg = body.HeadingDeg;
            return false;
        }

        private static void StopDead_Prefix(VehiclePathFollower __instance)
        {
            if (__instance?.vehicle == null) return;
            VehiclePawn vehicle = __instance.vehicle;
            if (Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.Initialized)
            {
                if (body.MoveOwner == VehicleMoveOwner.VanillaVf)
                {
                    // VF sends MoveStart before a path exists, but StopDead only notifies for a completed path.
                    if (vehicle.Spawned && __instance.curPath == null && IsVanillaVfMoving(__instance))
                        vehicle.EventRegistry[VehicleEventDefOf.MoveStop].ExecuteEvents();
                    if (internalStopDeadGuard) return;
                    if (vehicle.Spawned)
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
                        body.HasContinuousPose = true;
                    }
                    body.MoveOwner = VehicleMoveOwner.None;
                    return;
                }
                if (!internalStopDeadGuard && (!vehicle.Spawned || !vehicle.Drafted || !vehicle.CanMoveFinal || body.FromVfGotoJob))
                {
                    OrderBrakeStop(vehicle);
                }
            }
        }

        private static bool PatherFailed_Prefix(VehiclePathFollower __instance)
        {
            EnsureEnabledEpochSynced();
            VehiclePawn vehicle = __instance?.vehicle;
            if (vehicle == null || !Enabled || !SupportsPhysics(vehicle))
            {
                return true;
            }
            if (Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.MoveOwner == VehicleMoveOwner.VanillaVf)
            {
                return true;
            }
            if (vehicle.jobs?.curDriver is JobDriver_IdleVehicle || vehicle.CurJobDef?.defName == "IdleVehicle")
            {
                StopVfPathSilently(__instance);
                return false;
            }
            return true;
        }

        private static void AwaitOrders_TryGiveJob_Prefix()
        {
            inJobGiverAwaitOrders = true;
        }

        private static void AwaitOrders_TryGiveJob_Postfix()
        {
            inJobGiverAwaitOrders = false;
        }

        private static bool EngageBrakes_Prefix(VehiclePathFollower __instance)
        {
            EnsureEnabledEpochSynced();
            if (__instance?.vehicle == null || !SupportsPhysics(__instance.vehicle))
            {
                return true;
            }
            if (Bodies.TryGetValue(__instance.vehicle, out VehiclePhysicsBody body) &&
                body.MoveOwner == VehicleMoveOwner.VanillaVf)
            {
                return true;
            }
            if (inJobGiverAwaitOrders &&
                body != null &&
                (body.HasActiveOrder || DirectDriving.Controls(__instance.vehicle)))
            {
                return false;
            }
            if (body?.BrakingToHalt == true && body.HandbrakeCells >= 0)
                return false;
            bool handbrake = !inJobGiverAwaitOrders && body?.HasActiveOrder == true && VehicleMod.settings.main.useHandBrakes;
            OrderBrakeStop(__instance.vehicle);
            if (handbrake && body.BrakingToHalt)
                body.HandbrakeCells = 0;
            __instance.vehicle.EventRegistry[VehicleEventDefOf.Braking].ExecuteEvents();
            return false;
        }

        internal static void EndPhysicsMotion(VehiclePawn __instance)
        {
            DirectDriving.Release(__instance);
            if (Bodies.TryGetValue(__instance, out var body))
            {
                body.HasContinuousPose = false;
                NotifyMoving(__instance, body, false);
            }
        }

        private static void VehicleDespawned_Postfix(VehiclePawn __instance)
        {
            if (!Bodies.TryGetValue(__instance, out var body)) return;
            body.Initialized = false;
            body.HasContinuousPose = false;
            body.LastMap = null;
            body.ResetTransientNavigationState(clearBlockedAndHistory: true);
        }

        private static void NotifyTeleported_Postfix(VehiclePathFollower __instance)
        {
            if (__instance?.vehicle == null)
            {
                return;
            }
            DirectDriving.Release(__instance.vehicle);
            if (Bodies.TryGetValue(__instance.vehicle, out VehiclePhysicsBody body))
            {
                Vector3 tc = __instance.vehicle.TrueCenter();
                body.Pos = new Vector2(tc.x, tc.z);
                body.PrevPos = body.Pos;
                body.HeadingDeg = VehicleHeadingEngine.ClampAngle360(__instance.vehicle.FullRotation.AsAngle);
                body.PrevHeadingDeg = body.HeadingDeg;
                body.Velocity = Vector2.zero;
                body.ForwardSpeed = 0f;
                body.LateralSpeed = 0f;
                body.YawRateDeg = 0f;
                body.SuspensionOffset = Vector2.zero;
                body.SuspensionVel = Vector2.zero;
                body.ResetTransientNavigationState(clearBlockedAndHistory: true);
                body.LastMap = __instance.vehicle.Map;
                NotifyMoving(__instance.vehicle, body, false);
            }
        }

        private static void PatherMoving_Postfix(VehiclePathFollower __instance, ref bool __result)
        {
            if (internalVfMovingCheckGuard)
            {
                return;
            }
            if (!__result && __instance?.vehicle != null && IsPhysicsMoving(__instance.vehicle))
            {
                __result = true;
            }
        }

        private static bool Tweener_TweenedPosRoot_Prefix(VehicleTweener __instance, ref Vector3 __result)
        {
            EnsureEnabledEpochSynced();
            VehiclePawn vehicle = RefTweenerVehicle(__instance);
            if (!SupportsPhysics(vehicle) || !vehicle.Spawned) return true;
            if (!Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) ||
                !body.Initialized ||
                !body.HasContinuousPose ||
                body.MoveOwner == VehicleMoveOwner.VanillaVf ||
                body.LastMap != vehicle.Map ||
                body.EnabledEpoch != physicsEnabledEpoch)
            {
                return true;
            }

            float y = vehicle.def.Altitude;
            __result = new Vector3(body.Pos.x + body.SuspensionOffset.x, y, body.Pos.y + body.SuspensionOffset.y);
            return false;
        }

        private static bool Tweener_PreDrawPosCalculation_Prefix(VehicleTweener __instance)
        {
            EnsureEnabledEpochSynced();
            VehiclePawn vehicle = RefTweenerVehicle(__instance);
            if (!SupportsPhysics(vehicle) || !vehicle.Spawned) return true;
            if (!Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) ||
                !body.Initialized ||
                !body.HasContinuousPose ||
                body.MoveOwner == VehicleMoveOwner.VanillaVf ||
                body.LastMap != vehicle.Map ||
                body.EnabledEpoch != physicsEnabledEpoch)
            {
                return true;
            }

            int frame = RealTime.frameCount;
            if (RefTweenerLastFrame(__instance) == frame)
            {
                return false;
            }
            float y = vehicle.def.Altitude;
            Vector3 cur = new Vector3(body.Pos.x + body.SuspensionOffset.x, y, body.Pos.y + body.SuspensionOffset.y);
            RefTweenerLastPos(__instance) = RefTweenerPos(__instance);
            RefTweenerPos(__instance) = cur;
            RefTweenerLastFrame(__instance) = frame;
            return false;
        }

        // ==================== CORE PHYSICS & KINEMATICS STEP ====================

        private static void StepBodyTick(VehiclePawn vehicle, VehiclePhysicsBody body, int curTick)
        {
            Job gotoJob = body.HasActiveOrder && body.FromVfGotoJob && vehicle.CurJobDef == JobDefOf.Goto ? vehicle.CurJob : null;
            RefreshProfileIfNeeded(vehicle, body);
            VehiclePhysicsProfile p = body.Profile;
            if (p.DriveType == VehicleDriveType.Unsupported)
            {
                body.DropPlan();
                body.HasActiveOrder = false;
                body.BrakingToHalt = false;
                return;
            }

            if (body.HasActiveOrder && body.TrafficDeadline != 0)
            {
                // A new route or backing away from the same corner isn't forward progress.
                Vector2 progress = body.Pos - body.TrafficOrigin;
                if (body.ParkingGear == 0 && body.BackoffTicks == 0 && progress.sqrMagnitude >= 16f &&
                    Vector2.Dot(progress, body.CurrentLeg.DestPos - body.TrafficOrigin) >= 0f)
                {
                    body.TrafficDeadline = 0;
                    body.YieldTicks = 0;
                    body.RetriedApproach = false;
                }
                else if (curTick >= body.TrafficDeadline) OrderBrakeStop(vehicle);
            }
            if (body.HasActiveOrder && body.SearchDeadline != 0 && SearchTime >= body.SearchDeadline)
                OrderBrakeStop(vehicle);
            else if (body.HasActiveOrder && body.Planning != null)
            {
                if (vehicle.Position != body.LastRouteCell && !body.CurrentLeg.AllowCollision)
                {
                    body.DropPlan();
                    body.NextRouteCheck = body.NextReplan = curTick;
                    CheckRoute(vehicle, body, curTick);
                }
                else AdvancePlan(vehicle, body, curTick);
            }
            else if (body.HasActiveOrder && !body.CurrentLeg.AllowCollision && !body.CurrentLeg.FullSpeedArrival &&
                body.CurrentLeg.TargetThing == null && body.DriftPhase == ArrivalDriftPhase.None && body.ParkingGear == 0)
                CheckRoute(vehicle, body, curTick);

            body.PrevPos = body.Pos;
            body.PrevHeadingDeg = body.HeadingDeg;

            // 1. Live-update tracked TargetThing (with zero-alloc predictive intercept lead for moving targets!)
            if (body.HasActiveOrder && body.CurrentLeg.TargetThing != null && !body.PassedFullSpeedTarget)
            {
                Thing t = body.CurrentLeg.TargetThing;
                if (t.Destroyed || !t.Spawned || t.Map != vehicle.Map || (t is Pawn tp && (tp.Dead || tp.Flying || !tp.HostileTo(vehicle))))
                {
                    body.CurrentLeg.TargetThing = null;
                    body.LastTrackedTargetId = -1;
                    if (body.CurrentLeg.FullSpeedArrival && body.QueuedLegs.Count == 0)
                    {
                        body.PassedFullSpeedTarget = true;
                        body.FullSpeedPostPassDist = 0f;
                        body.PostPassTicks = 0;
                    }
                }
                else
                {
                    Vector2 tPos;
                    Vector2 tVel = Vector2.zero;
                    if (t is VehiclePawn tv && TryGetVelocity(tv, out Vector2 tvPos, out Vector2 tvVel))
                    {
                        tPos = tvPos;
                        tVel = tvVel;
                    }
                    else
                    {
                        Vector3 tp3 = t.DrawPos;
                        tPos = new Vector2(tp3.x, tp3.z);
                        if (body.LastTrackedTargetId == t.thingIDNumber)
                        {
                            Vector2 rawVel = (tPos - body.LastTrackedTargetPos) / FixedDt;
                            if (rawVel.sqrMagnitude < 400f) // ignore teleports
                            {
                                tVel = rawVel;
                            }
                        }
                    }
                    body.LastTrackedTargetId = t.thingIDNumber;
                    body.LastTrackedTargetPos = tPos;

                    // Compute smooth intercept point ahead of moving target (zero stat lookups, clamped <= 2.6c)
                    float distToTarget = Vector2.Distance(body.Pos, tPos);
                    float approachSpd = Mathf.Max(2.8f, Mathf.Max(Mathf.Abs(body.ForwardSpeed), p.MaxSpeed * 0.75f));
                    float leadTime = Mathf.Clamp(distToTarget / approachSpd, 0f, 0.55f);
                    Vector2 leadOffset = tVel * leadTime;
                    if (leadOffset.sqrMagnitude > 2.6f * 2.6f)
                    {
                        leadOffset = leadOffset.normalized * 2.6f;
                    }
                    Vector2 aimPt = tPos + leadOffset;
                    body.CurrentLeg.DestPos = aimPt;
                    if (body.Waypoints.Count > 0)
                    {
                        body.Waypoints[body.Waypoints.Count - 1] = aimPt;
                    }
                }
            }

            // 2. Compute control commands
            bool hasNextQueued = body.QueuedLegs.Count > 0;
            bool sameGearNextQueued = hasNextQueued && body.CurrentLeg.ForceReverse == body.QueuedLegs[0].ForceReverse;
            bool noPreBrake = body.HasActiveOrder && (body.CurrentLeg.FullSpeedArrival || sameGearNextQueued);

            float throttle = 0f;
            float brake = 0f;
            float desiredYawRate = 0f;
            float desiredSteerDeg = 0f;
            bool overdrive = false;
            bool handbrakeDrift = false;

            bool manual = DirectDriving.Controls(vehicle);
            bool passiveCoasting = !manual && !body.HasActiveOrder && body.PassiveCoastTicks > 0;
            if (body.PassiveCoastTicks > 0) body.PassiveCoastTicks--;
            bool passiveChain = !body.HasActiveOrder && body.PassiveChainForceTicks > 0;
            if (body.PassiveChainForceTicks > 0)
            {
                body.PassiveChainForceTicks--;
            }
            if (body.ActivePushingTicks > 0)
            {
                body.ActivePushingTicks--;
            }
            if (body.CollisionLoadBoost > 0f)
            {
                body.CollisionLoadBoost = Mathf.Max(0f, body.CollisionLoadBoost - 0.025f);
            }
            if (body.RecoilThrottleDipTicks > 0)
            {
                body.RecoilThrottleDipTicks--;
            }
            // Sample terrain physics FIRST so driver braking distance & cornering speed adapt to sand/mud/snow/ice/rain!
            float prevFwdSpeed = body.ForwardSpeed;
            TerrainPhysicsSample terrainSample = !SmoothVehicleMod.Settings.enableTerrainEffects
                ? new TerrainPhysicsSample(1f, 1f, 1f)
                : SmoothVehicleMod.Settings.enableTerrainGripPhysics
                ? VehicleEnvironmentPhysics.SampleTerrainPhysics(vehicle.Map, body.Pos, p.DriveType)
                : new TerrainPhysicsSample(VehicleOBBCollision.SampleTerrainDragMultiplier(vehicle.Map, body.Pos, vehicle.VehicleDef), 1f, 1f);
            body.CachedStationaryTerrain = terrainSample;
            body.LastStationaryTerrainTick = curTick;

            if (manual)
            {
                DirectDriving.ReadControls(body, out throttle, out brake, out desiredSteerDeg, out desiredYawRate);
            }
            else if (body.HasActiveOrder && body.WaitingForRoute)
            {
                brake = 1f;
            }
            else if (!body.HasActiveOrder)
            {
                if (passiveCoasting)
                {
                    // Passive pushed vehicle rolls under light parking/rolling drag instead of full emergency brakes!
                    brake = 0.22f;
                }
                else
                {
                    brake = 1f;
                }
            }
            else if (p.DriveType == VehicleDriveType.Tracked)
            {
                ComputeTrackedControls(body, p, terrainSample, noPreBrake, out throttle, out brake, out desiredYawRate, out overdrive, out handbrakeDrift);
            }
            else
            {
                ComputeWheeledControls(body, p, terrainSample, noPreBrake, out throttle, out brake, out desiredSteerDeg, out overdrive, out handbrakeDrift);
            }

            if (body.HasActiveOrder && sameGearNextQueued && !body.CurrentLeg.FullSpeedArrival &&
                !body.CurrentLeg.ForceReverse && throttle >= 0f && body.ForwardSpeed > 0.5f &&
                body.WaypointIndex >= body.Waypoints.Count - 1)
            {
                LimitApproachSpeed(body, p, terrainSample, ref throttle, ref brake);
            }

            if (body.HasActiveOrder && body.LocalDetour && body.CurrentLeg.HasDestHeading &&
                body.WaypointIndex < body.Waypoints.Count - 1 &&
                Vector2.Distance(body.Pos, body.Waypoints[body.WaypointIndex]) < 10f && body.ForwardSpeed > 4f)
            {
                throttle = 0f;
                brake = 1f;
            }

            if (body.HasActiveOrder && !body.WaitingForRoute && !body.CurrentLeg.PivotInPlace && !body.CurrentLeg.AllowCollision &&
                !body.CurrentLeg.FullSpeedArrival && body.DriftPhase == ArrivalDriftPhase.None)
            {
                if (body.BackoffTicks > 0)
                {
                    desiredYawRate = 0f;
                    throttle = body.PullForward ? 0.7f : -0.7f;
                    brake = 0f;
                    // Clear the corner first, then turn the nose toward the goal, not the blocked waypoint.
                    Vector2 goal = body.CurrentLeg.DestPos - body.Pos;
                    float angle = Mathf.DeltaAngle(body.HeadingDeg, Mathf.Atan2(goal.x, goal.y) * Mathf.Rad2Deg);
                    desiredSteerDeg = body.BackoffTicks > 36 ? 0f : -Mathf.Clamp(angle, -p.MaxSteerDeg, p.MaxSteerDeg);
                }
                if (curTick >= body.NextSafetyCheck)
                {
                    body.NextSafetyCheck = curTick + 3;
                    bool reverse = throttle < 0f || (throttle == 0f && body.CurrentLeg.ForceReverse);
                    if (ConflictAhead(vehicle, body, terrainSample, reverse, out var parked))
                    {
                        body.YieldUntil = curTick + 6;
                        if (body.ParkingGear == 0 && body.Velocity.sqrMagnitude < 0.04f && body.CurrentLeg.TargetThing == null)
                            HandleStoppedTraffic(vehicle, body, curTick, reverse, parked);
                    }
                    else if (curTick >= body.YieldUntil) body.YieldTicks = 0;
                }
                if (curTick < body.YieldUntil)
                {
                    throttle = 0f;
                    brake = 1f;
                    overdrive = false;
                }
                else if (body.BackoffTicks > 0 && (body.PullForward ? body.ForwardSpeed > 0.5f : body.ForwardSpeed < -0.5f) &&
                    (--body.BackoffTicks == 0 || (body.Pos - body.TrafficOrigin).sqrMagnitude > 20f))
                {
                    body.BackoffTicks = 0;
                    body.PullForward = false;
                    body.WaitingForRoute = true;
                    body.NextReplan = body.NextRouteCheck = curTick + 12;
                }
            }

            // 3. Integrate longitudinal & lateral inertia + Tracked/Wheeled terrain drag/grip + foliage resistance + water physics

            // Sync deep-water bogged/flooded status (clears automatically if a recovery vehicle pushes it back onto shallow/shore!)
            if (terrainSample.IsDeepWater || (body.BoggedInDeepWater && !SmoothVehicleMod.Settings.TerrainGripActive &&
                VehicleEnvironmentPhysics.SampleTerrainPhysics(vehicle.Map, body.Pos, p.DriveType).IsDeepWater))
            {
                if (!body.BoggedInDeepWater)
                {
                    body.BoggedInDeepWater = true;
                    body.HasActiveOrder = false;
                    body.DriftPhase = ArrivalDriftPhase.None;
                    body.QueuedLegs.Clear();
                    body.OverrideCrushThingIds.Clear();
                    if (vehicle.Map != null)
                    {
                        Vector3 wp3 = new Vector3(body.Pos.x, 0f, body.Pos.y);
                        float span = Mathf.Max(p.HalfWidth, p.HalfLength) * 2f;
                        FleckMaker.WaterSplash(wp3, vehicle.Map, 3.8f, 4.0f);
                        VehicleDustPlumeRenderer.EmitWaterRipple(vehicle.Map, body.Pos, Vector2.zero, span * 0.72f, span * 2.40f, 2.65f, 0.29f);
                        VehicleDustPlumeRenderer.EmitWaterRipple(vehicle.Map, body.Pos, Vector2.zero, span * 0.58f, span * 1.95f, 2.35f, 0.22f, delaySec: 0.22f);
                        VehicleVfxAndAudio.PlayWaterSplashSound(vehicle, wp3, Mathf.Abs(body.ForwardSpeed), deepPlunge: true);
                    }
                }
                throttle = 0f;
                if (!passiveCoasting)
                {
                    brake = 0.75f;
                }
            }
            else if (body.BoggedInDeepWater)
            {
                body.BoggedInDeepWater = false;
            }

            // 3. Single unified Newtonian rigid-body integration (zero forced velocity/position overrides!)
            if (!SmoothVehicleMod.Settings.enableTerrainEffects) body.LastFoliageDrag = 0f;
            float friction = SmoothVehicleMod.Settings.groundFriction;
            float totalDragMult = terrainSample.RollingDragMult + body.LastFoliageDrag;
            float engineTopSpeed = (overdrive ? p.MaxSpeed * 1.18f : p.MaxSpeed) * terrainSample.MaxSpeedMult;
            float maxSpd = engineTopSpeed;
            float maxRevSpd = p.MaxReverseSpeed * terrainSample.MaxSpeedMult;
            float thrustScale = overdrive ? 1.28f : 1f;

            if (terrainSample.IsWater && body.DriftPhase != ArrivalDriftPhase.None)
            {
                body.DriftPhase = ArrivalDriftPhase.None;
                body.DriftFlickTicks = 0;
                handbrakeDrift = false;
            }

            // Flowing river current push (WaterMovingShallow / WaterMovingChestDeep):
            // Scaled gently by mass & riverbed traction, capped strictly below engine thrust so vehicles can ALWAYS
            // drive upstream (just noticeably slower upstream than downstream, with subtle sideways drift when crossing).
            if (terrainSample.IsWater && vehicle.Map?.waterInfo != null &&
                (body.HasActiveOrder || body.BoggedInDeepWater || body.Velocity.sqrMagnitude > 0.04f))
            {
                Vector3 flow3 = vehicle.Map.waterInfo.GetWaterMovement(new Vector3(body.Pos.x, 0f, body.Pos.y));
                if (flow3.sqrMagnitude > 0.0001f)
                {
                    VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out Vector2 wRight, out Vector2 wFwd);
                    Vector2 rawFlow = new Vector2(flow3.x, flow3.z);
                    float rawMag = rawFlow.magnitude;
                    if (rawMag > 1.35f)
                    {
                        rawFlow *= 1.35f / rawMag;
                    }
                    float massTon = Mathf.Max(0.25f, p.EffectiveMassKg / 1000f);
                    float driveResist = p.DriveType == VehicleDriveType.Tracked ? 0.55f : 0.85f;
                    float flowAccelScale = Mathf.Clamp((0.85f * driveResist) / Mathf.Pow(massTon, 0.52f), 0.08f, 0.72f);
                    Vector2 flowAccel = rawFlow * flowAccelScale;
                    if (!terrainSample.IsDeepWater)
                    {
                        float maxShallowPush = Mathf.Max(0.18f, p.MaxAccel * 0.24f);
                        float pushMag = flowAccel.magnitude;
                        if (pushMag > maxShallowPush)
                        {
                            flowAccel *= maxShallowPush / pushMag;
                        }
                    }
                    body.ForwardSpeed += Vector2.Dot(flowAccel, wFwd) * FixedDt;
                    body.LateralSpeed += Vector2.Dot(flowAccel, wRight) * FixedDt;
                }
            }

            // 4. Angular kinematics FIRST so handbrake/drifting slides preserve true Newtonian world momentum across hull yaw!
            float asymPullDegPerSec = 0f;
            float asym = p.MobilityAsymmetry;
            if (!passiveCoasting && Mathf.Abs(asym) > 0.08f && Mathf.Abs(body.ForwardSpeed) > 0.35f)
            {
                float spdSign = Mathf.Sign(body.ForwardSpeed);
                float pullStrength = p.DriveType == VehicleDriveType.Tracked ? 26f : 18f;
                asymPullDegPerSec = -asym * spdSign * Mathf.Clamp(Mathf.Abs(body.ForwardSpeed) / 3.5f, 0.25f, 1.15f) * pullStrength;
            }

            float nextHeading;
            if (passiveCoasting)
            {
                body.YawRateDeg = Mathf.MoveTowards(body.YawRateDeg, 0f, 115f * FixedDt);
                nextHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + body.YawRateDeg * FixedDt);
            }
            else if (p.DriveType == VehicleDriveType.Tracked)
            {
                float turnSideHealth = desiredYawRate >= 0f ? p.LeftMobilityHealth : p.RightMobilityHealth;
                float effectiveDesiredYaw = desiredYawRate * Mathf.Lerp(0.45f, 1.0f, turnSideHealth) + asymPullDegPerSec;
                float maxDvYaw = p.MaxYawAccelDeg * (handbrakeDrift ? 1.55f : 1.0f) * FixedDt;
                body.YawRateDeg = Mathf.MoveTowards(body.YawRateDeg, effectiveDesiredYaw, maxDvYaw);
                nextHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + body.YawRateDeg * FixedDt);
            }
            else
            {
                float maxSteerStep = p.SteerSlewDegPerSec * (handbrakeDrift ? 1.6f : 1.0f) * FixedDt;
                body.SteerAngleDeg = Mathf.MoveTowards(body.SteerAngleDeg, Mathf.Clamp(desiredSteerDeg, -p.MaxSteerDeg, p.MaxSteerDeg), maxSteerStep);
                // Under handbrake drift, use world speed so the tail swings freely even while wheels slip sideways
                float steerSpeedRef = handbrakeDrift ? Mathf.Max(body.ForwardSpeed, body.Velocity.magnitude * 0.85f) : body.ForwardSpeed;
                float omegaRad = (steerSpeedRef / Mathf.Max(0.8f, p.Wheelbase)) * Mathf.Tan(body.SteerAngleDeg * Mathf.Deg2Rad);
                float maxYawCap = handbrakeDrift ? p.MaxYawRateDeg * 1.45f : p.MaxYawRateDeg;
                float omegaDeg = Mathf.Clamp(omegaRad * Mathf.Rad2Deg * (handbrakeDrift ? 1.35f : 1f) + asymPullDegPerSec, -maxYawCap, maxYawCap);
                float maxDvYaw = p.MaxYawAccelDeg * (handbrakeDrift ? 1.6f : 1.0f) * FixedDt;
                body.YawRateDeg = Mathf.MoveTowards(body.YawRateDeg, omegaDeg, maxDvYaw);
                nextHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + body.YawRateDeg * FixedDt);
            }

            VehicleOBBCollision.ComputeObbAxes(nextHeading, out Vector2 right, out Vector2 forward);

            // When handbrake-drifting or already sliding sideways, project prior Newtonian world velocity into the new hull frame
            // (real Newton's 1st Law: locking rear wheels/tracks lets the hull rotate while world momentum slides along its own trajectory!)
            bool wasSliding = handbrakeDrift || Mathf.Abs(body.LateralSpeed) > 0.72f;
            if (wasSliding && !passiveCoasting && body.Velocity.sqrMagnitude > 0.04f)
            {
                float worldCarry = handbrakeDrift ? 0.92f : 0.45f;
                Vector2 carriedWorldVel = body.Velocity;
                float projFwd = Vector2.Dot(carriedWorldVel, forward);
                float projLat = Vector2.Dot(carriedWorldVel, right);
                body.ForwardSpeed = Mathf.Lerp(body.ForwardSpeed, projFwd, worldCarry);
                body.LateralSpeed = Mathf.Lerp(body.LateralSpeed, projLat, worldCarry);
            }

            // Longitudinal throttle, brake & rolling/aero drag
            if (body.SpeedLimit < 1f && !passiveCoasting)
            {
                // Ease down to a lower setting without cancelling momentum in one tick.
                float decel = p.MaxBrakeDecel * terrainSample.BrakeGrip * FixedDt;
                maxSpd = Mathf.Min(maxSpd, Mathf.Max(p.MaxSpeed * terrainSample.MaxSpeedMult * body.SpeedLimit, body.ForwardSpeed - decel));
                maxRevSpd = Mathf.Min(maxRevSpd, Mathf.Max(maxRevSpd * body.SpeedLimit, -body.ForwardSpeed - decel));
            }
            float accelCmd = 0f;
            if (brake > 0.01f)
            {
                float brakeGrip = terrainSample.BrakeGrip * (handbrakeDrift ? 0.78f : 1.0f);
                float decel = p.MaxBrakeDecel * brake * brakeGrip;
                if (Mathf.Abs(body.ForwardSpeed) <= decel * FixedDt)
                {
                    body.ForwardSpeed = 0f;
                }
                else
                {
                    accelCmd -= Mathf.Sign(body.ForwardSpeed) * decel;
                }
            }
            else if (Mathf.Abs(throttle) > 0.01f)
            {
                float limit = throttle > 0f ? maxSpd : maxRevSpd;
                float dir = Mathf.Sign(throttle);
                if (dir * body.ForwardSpeed < limit)
                {
                    float sputterMult = 1f;
                    if (p.EngineHealth < 0.38f)
                    {
                        float wave = Mathf.Sin(curTick * 0.34f + vehicle.thingIDNumber * 1.7f);
                        if (wave < -0.35f)
                        {
                            sputterMult = Mathf.Lerp(0.32f, 0.85f, p.EngineHealth / 0.38f);
                        }
                    }
                    if (body.RecoilThrottleDipTicks > 0)
                    {
                        sputterMult *= 0.25f;
                    }
                    accelCmd += throttle * p.MaxAccel * thrustScale * sputterMult * Mathf.Clamp(terrainSample.LateralGripMult, 0.65f, 1.10f);
                }
            }

            if (Mathf.Abs(body.ForwardSpeed) > 0.001f)
            {
                float rollingDrag = Mathf.Abs(throttle) <= 0.05f
                    ? terrainSample.RollingDragMult * friction + body.LastFoliageDrag
                    : totalDragMult;
                float drag = (p.RollingDrag * rollingDrag) + p.QuadDrag * body.ForwardSpeed * body.ForwardSpeed;
                if (Mathf.Abs(throttle) > 0.05f && brake <= 0.01f && vehicle.CanMoveFinal)
                {
                    float activeLimit = throttle > 0f ? maxSpd : maxRevSpd;
                    if (Mathf.Sign(throttle) * body.ForwardSpeed < activeLimit * 0.65f)
                    {
                        drag = Mathf.Min(drag, Mathf.Abs(accelCmd) * 0.55f);
                    }
                }
                float dragDv = drag * FixedDt;
                if (brake > 0.01f && Mathf.Abs(body.ForwardSpeed) <= dragDv + Mathf.Abs(accelCmd) * FixedDt)
                {
                    body.ForwardSpeed = 0f;
                    accelCmd = 0f;
                }
                else if (Mathf.Abs(accelCmd) < 0.05f && Mathf.Abs(body.ForwardSpeed) <= dragDv)
                {
                    body.ForwardSpeed = 0f;
                }
                else
                {
                    accelCmd -= Mathf.Sign(body.ForwardSpeed) * drag;
                }
            }

            body.ForwardSpeed += accelCmd * FixedDt;
            float clampMaxFwd = passiveCoasting ? Mathf.Max(maxSpd, 10f) : maxSpd;
            float clampMaxRev = passiveCoasting ? Mathf.Max(maxRevSpd, 10f) : maxRevSpd * (body.SpeedLimit < 1f ? 1f : 1.05f);
            body.ForwardSpeed = Mathf.Clamp(body.ForwardSpeed, -clampMaxRev, clampMaxFwd);
            body.Reversing = body.ForwardSpeed < -0.15f;

            // Centrifugal lateral slip when cornering hard exceeds static tire/track grip
            float speedAbsForDrift = Mathf.Abs(body.ForwardSpeed);
            if (!passiveCoasting && !handbrakeDrift && speedAbsForDrift > 1.6f && Mathf.Abs(body.YawRateDeg) > 10f)
            {
                float omegaRad = body.YawRateDeg * Mathf.Deg2Rad;
                float centAcc = -body.ForwardSpeed * omegaRad;
                float gripLimit = (p.DriveType == VehicleDriveType.Wheeled ? WheelGripLimit : 3.55f) * terrainSample.LateralGripMult * friction;
                float excessCent = Mathf.Abs(centAcc) - gripLimit;
                if (excessCent > 0f)
                {
                    float slipGain = p.DriveType == VehicleDriveType.Wheeled ? 1.55f : 1.15f;
                    body.LateralSpeed = Mathf.Clamp(
                        body.LateralSpeed + Mathf.Sign(centAcc) * excessCent * slipGain * FixedDt,
                        -5.5f,
                        5.5f);
                }
            }

            // Kinetic sliding lateral friction (lowered when handbrake-locked or already drifting)
            bool isDrifting = handbrakeDrift || Mathf.Abs(body.LateralSpeed) > 0.65f;
            float latFrictionMult = passiveCoasting ? 0.35f : (handbrakeDrift ? 0.44f : (isDrifting ? 0.54f : 1.0f));
            float latDamp = p.LateralFriction * latFrictionMult * terrainSample.LateralGripMult * friction * FixedDt;
            if (Mathf.Abs(body.LateralSpeed) <= latDamp) body.LateralSpeed = 0f;
            else body.LateralSpeed -= Mathf.Sign(body.LateralSpeed) * latDamp;

            // Update live engine power output & load-scaled fuel multiplier
            float realLongAccelForPower = (body.ForwardSpeed - prevFwdSpeed) / FixedDt;
            bool engineRunning = UpdateMovingEnginePower(vehicle, body, p, throttle, brake, overdrive, totalDragMult, realLongAccelForPower, engineTopSpeed);

            // 5. Proposed continuous position
            body.Velocity = forward * body.ForwardSpeed + right * body.LateralSpeed;
            Vector2 proposedPos = body.Pos + body.Velocity * FixedDt;

            if ((curTick & 63) == 0)
            {
                body.PruneRecentHitsIfLarge(curTick);
            }

            // Load-responsive exhaust, damaged-engine smoke/sparks, snow/mud/rain spray & dynamic engine audio
            VehicleVfxAndAudio.TickVehicleAtmosphere(vehicle, body, p, terrainSample, right, forward, curTick, engineRunning);

            if (terrainSample.IsWater && vehicle.Map != null)
            {
                float spdSq = body.Velocity.sqrMagnitude;
                float yawAbs = Mathf.Abs(body.YawRateDeg);
                bool movingOrTurning = spdSq > 0.08f || yawAbs > 16f;

                Vector2 riverDrift = Vector2.zero;
                if (vehicle.Map.waterInfo != null)
                {
                    Vector3 flow3 = vehicle.Map.waterInfo.GetWaterMovement(new Vector3(body.Pos.x, 0f, body.Pos.y));
                    riverDrift = new Vector2(flow3.x, flow3.z) * 0.55f;
                }

                if (movingOrTurning)
                {
                    float spd = Mathf.Sqrt(spdSq);
                    int splashInterval = spd > 4.0f ? 7 : (spd > 1.8f ? 10 : 14);
                    if (curTick - body.LastSplashTick >= splashInterval)
                    {
                        body.LastSplashTick = curTick;
                        float hullSpan = Mathf.Max(p.HalfWidth, p.HalfLength) * 2f;
                        float moveSign = body.ForwardSpeed < -0.15f ? -1f : 1f;
                        float sideSign = ((curTick / splashInterval) & 1) == 0 ? 1f : -1f;

                        // Bow wave expanding concentric ripple (forms a natural Kelvin V-wake as the hull advances!)
                        Vector2 bowPos = body.Pos + forward * (moveSign * p.HalfLength * 0.65f);
                        float bowStart = Mathf.Clamp(p.HalfWidth * 1.18f, 0.95f, 2.5f);
                        float bowEnd = Mathf.Clamp(hullSpan * 1.38f + spd * 0.48f, 2.7f, 7.2f);
                        float bowLife = Mathf.Clamp(1.95f + spd * 0.16f, 1.95f, 2.85f);
                        float bowAlpha = Mathf.Clamp(0.16f + spd * 0.022f + (yawAbs > 24f ? 0.03f : 0f), 0.16f, 0.26f);
                        VehicleDustPlumeRenderer.EmitWaterRipple(
                            vehicle.Map, bowPos, riverDrift + body.Velocity * 0.05f,
                            bowStart, bowEnd, bowLife, bowAlpha);

                        // Alternating flank / stern wake ripple expanding outward from each side
                        Vector2 flankPos = body.Pos - forward * (moveSign * p.HalfLength * 0.25f) + right * (sideSign * p.HalfWidth * 0.72f);
                        float flankStart = Mathf.Clamp(p.HalfWidth * 0.78f, 0.72f, 1.85f);
                        float flankEnd = Mathf.Clamp(hullSpan * 1.12f + spd * 0.38f, 2.3f, 5.8f);
                        VehicleDustPlumeRenderer.EmitWaterRipple(
                            vehicle.Map, flankPos, riverDrift + right * (sideSign * 0.14f),
                            flankStart, flankEnd, bowLife * 0.94f, bowAlpha * 0.80f, delaySec: 0.08f);

                        // 3D splash droplets + water wade sound
                        float splashSize = Mathf.Clamp(1.1f + spd * 0.35f + p.HalfWidth * 0.45f, 1.2f, 3.6f);
                        float splashVel = Mathf.Clamp(1.4f + spd * 0.45f, 1.4f, 4.5f);
                        Vector2 sp = body.Pos + right * (sideSign * p.HalfWidth * 0.72f) + forward * (moveSign * p.HalfLength * 0.42f);
                        Vector3 sp3 = new Vector3(sp.x, 0f, sp.y);
                        FleckMaker.WaterSplash(sp3, vehicle.Map, splashSize, splashVel);
                        VehicleVfxAndAudio.PlayWaterSplashSound(vehicle, sp3, spd, deepPlunge: terrainSample.IsDeepWater);
                    }
                }
                else if (riverDrift.sqrMagnitude > 0.015f && curTick - body.LastSplashTick >= 36)
                {
                    // Gentle downstream wake rings when parked in a flowing river
                    body.LastSplashTick = curTick;
                    float hullSpan = Mathf.Max(p.HalfWidth, p.HalfLength) * 2f;
                    VehicleDustPlumeRenderer.EmitWaterRipple(
                        vehicle.Map, body.Pos, riverDrift * 0.88f,
                        hullSpan * 0.68f, hullSpan * 1.52f, 2.65f, 0.13f);
                }
            }

            if (SmoothVehicleMod.Settings.enableSuspensionRecoil)
            {
                float realLongAccel = (body.ForwardSpeed - prevFwdSpeed) / FixedDt;
                if (Mathf.Abs(realLongAccel) > 1.2f)
                {
                    body.SuspensionVel -= forward * (realLongAccel * 0.009f);
                }
            }

            bool clearPose = false;
            // A newly placed wall or a vehicle entering from the side can invalidate a plan between checks.
            if (body.HasActiveOrder && !body.CurrentLeg.AllowCollision && !body.CurrentLeg.FullSpeedArrival)
            {
                var contact = VehicleOBBCollision.CheckPose(vehicle.Map, vehicle, proposedPos, nextHeading,
                    p.HalfWidth, p.HalfLength, checkGatePassage: true);
                clearPose = contact.Kind == ObbHitKind.Clear;
                if (contact.Kind != ObbHitKind.Clear && contact.HitThing is not Building_Door &&
                    !VehicleOBBCollision.IsStrictlySeparatingMove(vehicle.Map, vehicle, body.Pos, body.HeadingDeg,
                        proposedPos, nextHeading, p.HalfWidth, p.HalfLength, false, null))
                {
                    body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = 0f;
                    body.Velocity = Vector2.zero;
                    StartTrafficWait(body, curTick);
                    if (body.ParkingGear != 0 || body.CurrentLeg.PivotInPlace) { OrderBrakeStop(vehicle); return; }
                    if (!body.WaitingForRoute && p.DriveType == VehicleDriveType.Tracked)
                    {
                        Vector2 obstacle = new Vector2(contact.HitCell.x + 0.5f, contact.HitCell.z + 0.5f);
                        if (contact.HitThing is VehiclePawn other && TryGetContinuousPose(other, out var center, out _, out _))
                            obstacle = center;
                        if (TryClearTurn(vehicle, body, obstacle, curTick)) return;
                    }
                    if (p.DriveType == VehicleDriveType.Wheeled && !body.WaitingForRoute && body.BackoffTicks == 0 &&
                        !body.CurrentLeg.ForceReverse && body.CurrentLeg.TargetThing == null && throttle > 0f &&
                        contact.Kind != ObbHitKind.OtherVehicle && !body.RetriedApproach)
                    {
                        body.RetriedApproach = true;
                        body.BackoffTicks = 88;
                        body.NextSafetyCheck = 0;
                        return;
                    }
                    body.BackoffTicks = 0;
                    body.PullForward = false;
                    if (!body.WaitingForRoute)
                    {
                        body.WaitingForRoute = true;
                        body.NextRouteCheck = body.NextReplan = curTick + (body.RetriedApproach ? 30 : 5);
                    }
                    return;
                }
            }

            // 6. OBB collision check & continuous physical collision/overrun resolution (TickActiveKnockbacks already ran in PatherTick_Prefix)
            bool blockedByTree = false;
            bool blockedByChunk = false;
            float treeReboundSpd = 0f;
            Vector2 treeReboundNormal = -forward;
            if (SmoothVehicleMod.Settings.enableTerrainEffects &&
                (curTick - body.LastPlantCheckTick >= 2 || Mathf.Abs(body.ForwardSpeed) > 1.5f))
            {
                body.LastPlantCheckTick = curTick;
                float plantDrag = VehicleEnvironmentPhysics.ProcessPlantsAndTrees(
                    vehicle, body, p, proposedPos, nextHeading, forward, curTick,
                    out blockedByTree, out treeReboundSpd, out treeReboundNormal);
                float itemDrag = VehicleEnvironmentPhysics.ProcessItemsUnderHull(
                    vehicle, body, p, proposedPos, nextHeading, forward, curTick,
                    out blockedByChunk, out float chunkRebSpd, out Vector2 chunkRebNormal);
                if (blockedByChunk && chunkRebSpd >= treeReboundSpd)
                {
                    treeReboundSpd = chunkRebSpd;
                    treeReboundNormal = chunkRebNormal;
                }
                body.LastFoliageDrag = plantDrag + itemDrag;
            }

            bool blockedByHeavyEntity = VehicleEntityCollision.StepEntityCollisions(
                vehicle, body, p, proposedPos, nextHeading, right, forward, curTick,
                out float heavyReboundSpd, out Vector2 heavyReboundNormal, out bool blockedByHostileEntity, out bool blockedByProtected);

            if (blockedByProtected && body.HasActiveOrder && !body.CurrentLeg.AllowCollision &&
                !body.CurrentLeg.FullSpeedArrival && body.CurrentLeg.TargetThing == null)
            {
                // The entity pass can catch a turning corner missed by the grid broad phase.
                body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = 0f;
                body.Velocity = Vector2.zero;
                body.YieldUntil = curTick + 6;
                StartTrafficWait(body, curTick);
                return;
            }

            bool allowCollision = (body.HasActiveOrder && body.CurrentLeg.AllowCollision) || passiveChain;
            HashSet<int> overrideIds = body.OverrideCrushThingIds.Count > 0 ? body.OverrideCrushThingIds : null;
            ObbCollisionResult hit = clearPose ? default : VehicleOBBCollision.CheckPose(
                vehicle.Map, vehicle, proposedPos, nextHeading, p.HalfWidth, p.HalfLength,
                allowRamDestructibles: allowCollision, overrideCrushIds: overrideIds, checkGatePassage: !allowCollision);

            if (!allowCollision && (body.HasActiveOrder || manual) && hit.HitThing is Building_Door gate &&
                gate.def.defName == "AVG_AdaptiveVehicleGate" && gate.PawnCanOpen(vehicle) && !gate.IsForbiddenToPass(vehicle))
            {
                if (!gate.Open) gate.StartManualOpenBy(vehicle);
                if (gate.Open)
                {
                    body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = 0f;
                    body.Velocity = Vector2.zero;
                    return;
                }
            }

            bool blockedBySurvivingTall = blockedByTree || blockedByChunk || blockedByHeavyEntity;
            float reboundSpd = (blockedByTree || blockedByChunk) ? treeReboundSpd : 0f;
            Vector2 reboundNormal = (blockedByTree || blockedByChunk) ? treeReboundNormal : hit.PushNormal;
            if (blockedByHeavyEntity && heavyReboundSpd >= reboundSpd)
            {
                reboundSpd = heavyReboundSpd;
                reboundNormal = heavyReboundNormal;
            }

            bool canActivelyPush = (body.HasActiveOrder || manual) && vehicle.Drafted && vehicle.CanMoveFinal;
            bool hasMotion = body.Velocity.sqrMagnitude > 0.06f; // speed > ~0.25 c/s
            bool hasOverrideContact = canActivelyPush && overrideIds != null &&
                                      (hit.Kind == ObbHitKind.DestructibleObstacle ||
                                       (hit.HitThing != null && overrideIds.Contains(hit.HitThing.thingIDNumber)));
            // Only resolve obstacle collisions when ACTUALLY moving OR actively applying engine thrust into a target!
            // Prevents stalled / engine-dead / parked vehicles sitting next to a wall from taking continuous phantom overlap damage!
            bool runCollisionSolver = hasMotion ||
                                      (canActivelyPush && (allowCollision || hasOverrideContact) && (hit.Kind == ObbHitKind.DestructibleObstacle || body.HasActiveOrder));
            bool blockedByWall = false, protectedWall = false;
            if (runCollisionSolver)
            {
                ProcessContinuousPhysicsCollisions(
                    vehicle, body, p, proposedPos, nextHeading, forward, curTick,
                    allowAllDestructibles: allowCollision,
                    canActivelyPush: canActivelyPush,
                    overrideCrushIds: overrideIds,
                    out blockedByWall, out protectedWall, out float wallRebSpd, out Vector2 wallRebNormal);

                if (blockedByWall)
                {
                    blockedBySurvivingTall = true;
                    if (wallRebSpd > reboundSpd)
                    {
                        reboundSpd = wallRebSpd;
                        reboundNormal = wallRebNormal;
                    }
                }

                if (!blockedBySurvivingTall && hit.Kind == ObbHitKind.DestructibleObstacle && (hit.HitThing == null || hit.HitThing.Destroyed))
                {
                    hit = VehicleOBBCollision.CheckPose(
                        vehicle.Map, vehicle, proposedPos, nextHeading, p.HalfWidth, p.HalfLength,
                        allowRamDestructibles: allowCollision, overrideCrushIds: overrideIds, checkGatePassage: !allowCollision);
                }
            }

            // Deep water is fluid, NOT a concrete wall! Any moving/drifting/pushed/bogged vehicle can enter or be pushed
            // through deep-water edges (with heavy hydrodynamic drag + splashes), flooding once submerged instead of
            // getting stuck against an invisible riverbank wall!
            bool enteringOrInDeepWater = false;
            if (SmoothVehicleMod.Settings.TerrainGripActive && hit.Kind == ObbHitKind.ImpassableTerrain && vehicle.Map != null && hit.HitCell.InBounds(vehicle.Map))
            {
                TerrainDef hitTerr = vehicle.Map.terrainGrid.TerrainAt(hit.HitCell);
                if (hitTerr != null && hitTerr.IsWater)
                {
                    bool movingOrPushed = body.BoggedInDeepWater ||
                                          passiveCoasting ||
                                          allowCollision ||
                                          body.CurrentLeg.FullSpeedArrival ||
                                          Mathf.Abs(body.LateralSpeed) > 0.55f ||
                                          Mathf.Abs(body.ForwardSpeed) > 1.2f;
                    if (movingOrPushed)
                    {
                        enteringOrInDeepWater = true;
                    }
                }
            }

            bool isHostileOtherVeh = hit.Kind == ObbHitKind.OtherVehicle &&
                                     hit.HitThing is VehiclePawn hov && hov.HostileTo(vehicle);
            bool shovingOtherVehicle = isHostileOtherVeh && !blockedBySurvivingTall;
            Vector2 intendedDir = body.HasActiveOrder && body.CurrentLeg.ForceReverse ? -forward : forward;
            bool separatingEscape = false;
            bool separatingFull = false;
            if (hit.Kind != ObbHitKind.Clear && !blockedBySurvivingTall && (proposedPos - body.Pos).sqrMagnitude > 1e-8f)
            {
                separatingFull = VehicleOBBCollision.IsStrictlySeparatingMove(
                    vehicle.Map, vehicle, body.Pos, body.HeadingDeg, proposedPos, nextHeading,
                    p.HalfWidth, p.HalfLength, allowCollision, overrideIds);
                bool separatingTransOnly = !separatingFull &&
                                           Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg, nextHeading)) > 0.01f &&
                                           VehicleOBBCollision.IsStrictlySeparatingMove(
                                               vehicle.Map, vehicle, body.Pos, body.HeadingDeg, proposedPos, body.HeadingDeg,
                                               p.HalfWidth, p.HalfLength, allowCollision, overrideIds);
                separatingEscape = separatingFull || separatingTransOnly;
            }

            if ((hit.Kind == ObbHitKind.Clear || separatingEscape || shovingOtherVehicle || enteringOrInDeepWater) && !blockedBySurvivingTall)
            {
                if (enteringOrInDeepWater && !separatingEscape)
                {
                    body.Pos = Vector2.Lerp(body.Pos, proposedPos, passiveCoasting ? 0.90f : 0.78f);
                    if (!passiveCoasting)
                    {
                        body.ForwardSpeed *= 0.90f;
                        body.LateralSpeed *= 0.88f;
                    }
                    if (curTick - body.LastSplashTick >= 6 && vehicle.Map != null)
                    {
                        body.LastSplashTick = curTick;
                        float span = Mathf.Max(p.HalfWidth, p.HalfLength) * 2f;
                        FleckMaker.WaterSplash(new Vector3(body.Pos.x, 0f, body.Pos.y), vehicle.Map, 3.0f, 3.4f);
                        VehicleDustPlumeRenderer.EmitWaterRipple(vehicle.Map, body.Pos, Vector2.zero, span * 0.70f, span * 2.05f, 2.35f, 0.24f);
                    }
                }
                else
                {
                    body.Pos = (shovingOtherVehicle && !separatingEscape) ? Vector2.Lerp(body.Pos, proposedPos, 0.55f) : proposedPos;
                }
                if (separatingEscape && !separatingFull)
                {
                    body.YawRateDeg *= 0.4f;
                }
                else
                {
                    body.HeadingDeg = nextHeading;
                }
                body.StuckTicks = 0;

                // Emit continuous 360-degree fading tank tread / tire ruts (zero alloc ring buffer!)
                float movedDist = Vector2.Distance(body.Pos, body.PrevPos);
                float yawDeltaRad = Mathf.Abs(Mathf.DeltaAngle(body.PrevHeadingDeg, body.HeadingDeg)) * Mathf.Deg2Rad;
                float trackArcDist = movedDist + yawDeltaRad * Mathf.Max(p.HalfWidth, p.HalfLength * 0.72f);
                if (trackArcDist > 0.005f)
                {
                    VehicleTrackMarkRenderer.TryEmitVehicleMarks(vehicle, body, p, terrainSample, right, forward, trackArcDist, yawDeltaRad, curTick);
                }
            }
            else if (body.HasActiveOrder &&
                     ((allowCollision && (blockedByProtected || hit.Kind == ObbHitKind.IndestructibleWall)) ||
                      (blockedByWall && protectedWall) ||
                      (hit.HitThing is Building wall && hit.Kind == ObbHitKind.DestructibleObstacle &&
                       body.Damage.BuildingScale(vehicle, wall) <= 0f)))
            {
                // End the order at contact and let CheckOrderCompletion emit MoveStop.
                OrderBrakeStop(vehicle);
                body.BrakingToHalt = true;
                body.ForwardSpeed = body.LateralSpeed = body.YawRateDeg = 0f;
                body.Velocity = Vector2.zero;
            }
            else if ((allowCollision || hasOverrideContact || blockedByTree || blockedByHostileEntity || isHostileOtherVeh) &&
                     (blockedBySurvivingTall || hit.Kind == ObbHitKind.DestructibleObstacle || hit.Kind == ObbHitKind.OtherVehicle) &&
                     (blockedBySurvivingTall || Vector2.Dot(intendedDir, -hit.PushNormal) > 0.05f))
            {
                // Keep pushing through obstacles in Collision Mode, OR through trees & hostile units/vehicles even in normal mode!
                float signDir = body.ForwardSpeed >= 0f ? 1f : -1f;
                float speedAbsNow = Mathf.Abs(body.ForwardSpeed);
                if (speedAbsNow > 1.8f && reboundSpd > 0.1f)
                {
                    // High-speed initial impact: absorb shock with a slight jolt, slow down to pushing speed, and stay engaged
                    body.ForwardSpeed = signDir * Mathf.Min(0.45f, speedAbsNow * 0.15f);
                    ApplyImpulse(vehicle, reboundNormal, Mathf.Clamp(0.22f + reboundSpd * 0.16f, 0.22f, 0.58f));
                    SpawnDust(vehicle, body.Pos + forward * (signDir * p.HalfLength), 2.3f);
                }
                else
                {
                    // Sustained low-speed bulldoze push: hold firmly against obstacle while engine torque grinds it down
                    body.ForwardSpeed = signDir * 0.25f;
                    body.LateralSpeed *= 0.25f;
                    body.YawRateDeg *= 0.35f;
                    if (curTick % 12 == 0)
                    {
                        ApplyImpulse(vehicle, reboundNormal, 0.045f);
                        SpawnDust(vehicle, body.Pos + forward * (signDir * p.HalfLength), 1.35f);
                    }
                }
            }
            else if (blockedByChunk || blockedByHeavyEntity)
            {
                // Normal (Avoid) mode hitting a blocking stone chunk (wheeled) or non-hostile unmovable entity -> damped rebound stop
                float signDir = body.ForwardSpeed >= 0f ? 1f : -1f;
                float reb = reboundSpd > 0.1f ? reboundSpd : Mathf.Clamp(Mathf.Abs(body.ForwardSpeed) * 0.18f, 0.30f, 1.45f);
                body.Pos += reboundNormal * 0.08f;
                body.ForwardSpeed = -signDir * reb;
                body.LateralSpeed *= 0.25f;
                body.YawRateDeg *= 0.25f;
                ApplyImpulse(vehicle, reboundNormal, Mathf.Clamp(0.20f + reb * 0.15f, 0.20f, 0.50f));
                SpawnDust(vehicle, body.Pos + forward * (signDir * p.HalfLength), 2.0f);
                body.HasActiveOrder = false;
                body.QueuedLegs.Clear();
                body.BrakingToHalt = true;
            }
            else
            {
                // Avoid mode wall / terrain / tall passable obstacle -> compute safe push normal (never Vector2.zero!)
                Vector2 pushNorm = hit.PushNormal.sqrMagnitude > 0.001f
                    ? hit.PushNormal
                    : (reboundNormal.sqrMagnitude > 0.001f ? reboundNormal : -forward);
                Vector2 tangent = new Vector2(-pushNorm.y, pushNorm.x);
                float slideSpeed = Vector2.Dot(body.Velocity, tangent) * 0.65f;
                Vector2 slidePos = body.Pos + tangent * (slideSpeed * FixedDt) + pushNorm * 0.03f;
                // Compute slide CheckPose ONCE and reuse for both wall-scrape damage & tangential slide!
                bool hasSlideOffset = (slidePos - body.Pos).sqrMagnitude > 0.0004f;
                ObbCollisionResult slideHit = hasSlideOffset
                    ? VehicleOBBCollision.CheckPose(vehicle.Map, vehicle, slidePos, body.HeadingDeg, p.HalfWidth, p.HalfLength, false)
                    : new ObbCollisionResult { Kind = ObbHitKind.IndestructibleWall };
                bool willSlide = hasSlideOffset && slideHit.Kind == ObbHitKind.Clear && !blockedBySurvivingTall;

                float scrapeSpeed = Mathf.Abs(body.ForwardSpeed);
                if (scrapeSpeed > 1.0f &&
                    hit.HitThing is Building wallBld &&
                    !wallBld.Destroyed &&
                    !(wallBld is Building_Door) &&
                    (!body.RecentHitThingTicks.TryGetValue(wallBld.thingIDNumber, out int wLast) || curTick - wLast >= 12))
                {
                    body.RecentHitThingTicks[wallBld.thingIDNumber] = curTick;
                    float massTon = Mathf.Max(0.3f, p.EffectiveMassKg / 1000f);
                    float hardness = VehicleCollisionPhysics.GetMaterialHardness(wallBld);
                    float rawArmor = 0f;
                    try { rawArmor = Mathf.Max(0f, vehicle.GetStatValue(StatDefOf.ArmorRating_Blunt)); } catch { }
                    float armorNorm = rawArmor > 4f ? Mathf.Clamp(rawArmor / 28f, 0f, 3f) : Mathf.Clamp(rawArmor, 0f, 3f);

                    float normalSpd = Mathf.Max(0f, -Vector2.Dot(body.Velocity, pushNorm));
                    float effSpd = willSlide ? Mathf.Max(normalSpd, scrapeSpeed * 0.42f) : Mathf.Max(normalSpd, scrapeSpeed * 0.80f);
                    float ke = 0.5f * massTon * effSpd * effSpd;

                    float selfScrape = Mathf.Clamp((Mathf.Pow(ke, 0.70f) * hardness * (willSlide ? 0.85f : 1.35f)) / (1f + armorNorm * 0.55f), 1.5f, willSlide ? 16f : 38f);
                    float wallScrape = Mathf.Clamp((ke * (willSlide ? 1.4f : 2.6f)) / Mathf.Pow(hardness, 0.7f), 2f, willSlide ? 24f : 60f);
                    if (VehicleCollisionPhysics.IsNaturalRock(wallBld)) wallScrape *= 0.25f;

                    wallScrape *= body.Damage.BuildingScale(vehicle, wallBld);
                    if (wallScrape >= 2f && wallBld.def.destroyable && wallBld.def.useHitPoints)
                    {
                        wallBld.TakeDamage(new DamageInfo(DamageDefOf.Blunt, wallScrape, 0.25f, -1f, vehicle));
                    }
                    VehicleCollisionPhysics.ApplyVehicleStructuralShock(vehicle, wallBld, selfScrape, rawArmor, hardness, willSlide ? 0.95f : 1.35f, effSpd);
                    body.TotalSelfDamageTaken += selfScrape * body.Damage.hull;
                    VehicleCollisionPhysics.TriggerImpactCameraShake(vehicle, massTon * effSpd * 1.3f + selfScrape, selfScrape, isSustainedPush: false);
                    if (!willSlide && effSpd >= 2.2f)
                    {
                        VehicleCollisionPhysics.ApplyCrewImpactShock(vehicle, effSpd, selfScrape, wallBld);
                    }
                }

                if (willSlide)
                {
                    body.Pos = slidePos;
                    body.ForwardSpeed *= 0.72f;
                    body.YawRateDeg *= 0.5f;
                    body.StuckTicks++;
                }
                else
                {
                    if (hit.HitThing != null && hit.HitThing.def != null && hit.HitThing.def.destroyable &&
                        !(hit.HitThing is VehiclePawn hv1 && !hv1.HostileTo(vehicle)))
                    {
                        body.LastBlockedThingIds.Add(hit.HitThing.thingIDNumber);
                    }
                    if (Mathf.Abs(body.ForwardSpeed) > 1.5f)
                    {
                        ApplyImpulse(vehicle, pushNorm, Mathf.Min(0.4f, Mathf.Abs(body.ForwardSpeed) * 0.06f));
                        SpawnDust(vehicle, body.Pos + forward * p.HalfLength, 1.4f);
                    }
                    body.ForwardSpeed = 0f;
                    body.LateralSpeed = 0f;
                    body.Velocity = Vector2.zero;
                    body.DriftPhase = ArrivalDriftPhase.None;
                    body.DriftFlickTicks = 0;
                    body.YawRateDeg *= 0.3f;
                    body.StuckTicks += 2;
                }

                if (p.DriveType == VehicleDriveType.Tracked &&
                    body.HasActiveOrder &&
                    !body.CurrentLeg.ForceReverse &&
                    !allowCollision &&
                    body.StuckTicks >= 16 &&
                    body.ReverseLockTicks <= 0 &&
                    Vector2.Dot(pushNorm, forward) < -0.35f)
                {
                    Vector2 backTestPos = body.Pos - forward * 0.25f;
                    ObbCollisionResult backHit = VehicleOBBCollision.CheckPose(
                        vehicle.Map, vehicle, backTestPos, body.HeadingDeg, p.HalfWidth, p.HalfLength, false, overrideIds);
                    if (backHit.Kind == ObbHitKind.Clear ||
                        VehicleOBBCollision.IsStrictlySeparatingMove(
                            vehicle.Map, vehicle, body.Pos, body.HeadingDeg, backTestPos, body.HeadingDeg,
                            p.HalfWidth, p.HalfLength, false, overrideIds))
                    {
                        body.ReverseLockTicks = 28;
                        body.StuckTicks = 0;
                    }
                }

                if (body.StuckTicks > 70 && body.HasActiveOrder)
                {
                    if (hit.HitThing != null && hit.HitThing.def != null && hit.HitThing.def.destroyable &&
                        !(hit.HitThing is VehiclePawn hv2 && !hv2.HostileTo(vehicle)))
                    {
                        body.LastBlockedThingIds.Add(hit.HitThing.thingIDNumber);
                    }
                    OrderBrakeStop(vehicle);
                }
            }

            // 7. Vanilla pawn run-over fallback (only when our physical entity collision engine is disabled)
            if (!SmoothVehicleMod.Settings.enableEntityCollisionPhysics &&
                VehicleMod.settings.main.runOverPawns &&
                (allowCollision || Mathf.Abs(body.ForwardSpeed) > 2.2f) &&
                curTick - body.LastCollisionCheckTick >= 6)
            {
                body.LastCollisionCheckTick = curTick;
                vehicle.CheckForCollisions(Mathf.Abs(body.ForwardSpeed));
            }

            // 8. Step suspension spring & sync discrete RimWorld state
            StepSuspensionSpring(body, FixedDt);
            IntVec3 beforeMove = vehicle.Position;
            SyncDiscreteVehicleState(vehicle, body);
            if (body.HandbrakeCells >= 0 && body.BrakingToHalt && beforeMove != vehicle.Position)
                body.HandbrakeCells++;

            body.LastRouteCell = vehicle.Position;
            body.LastRoutePos = body.Pos;
            body.LastRouteSpeed = body.ForwardSpeed;
            if (!body.HasActiveOrder) body.DropPlan();
            if (body.HasActiveOrder && body.WaitingForRoute) return;

            // Stop an unreachable approach even if the wheels keep moving.
            if (body.HasActiveOrder && body.ParkingGear == 0 && p.DriveType == VehicleDriveType.Wheeled &&
                !body.CurrentLeg.FullSpeedArrival && body.CurrentLeg.TargetThing == null &&
                !body.CurrentLeg.AllowCollision && body.DriftPhase == ArrivalDriftPhase.None &&
                body.WaypointIndex < body.Waypoints.Count)
            {
                float remaining = Vector2.Distance(body.Pos, body.Waypoints[body.WaypointIndex]);
                // A wide turn can initially increase distance. Credit only new best alignment.
                Vector2 delta = body.Waypoints[body.WaypointIndex] - body.Pos;
                float angle = Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg + (body.CurrentLeg.ForceReverse ? 180f : 0f),
                    Mathf.Atan2(delta.x, delta.y) * Mathf.Rad2Deg));
                bool next = body.ProgressWaypoint != body.WaypointIndex;
                if (next || remaining < body.ClosestWaypointDistance - 0.15f ||
                    (remaining > 3f && angle < body.BestApproachAngle - 8f))
                {
                    body.ProgressWaypoint = body.WaypointIndex;
                    body.ClosestWaypointDistance = next ? remaining : Mathf.Min(remaining, body.ClosestWaypointDistance);
                    body.BestApproachAngle = next ? angle : Mathf.Min(angle, body.BestApproachAngle);
                    body.TicksWithoutProgress = 0;
                }
                else if (curTick >= body.YieldUntil && ++body.TicksWithoutProgress >= 240)
                {
                    if (body.RetriedApproach) OrderBrakeStop(vehicle);
                    else
                    {
                        StartTrafficWait(body, curTick);
                        body.RetriedApproach = true;
                        body.ProgressWaypoint = -1;
                        body.WaitingForRoute = true;
                        body.NextRouteCheck = body.NextReplan = curTick + 1;
                    }
                }
            }

            // A blocked route can end the physics order without completing the VF job.
            if (gotoJob != null && !body.HasActiveOrder && vehicle.CurJob == gotoJob)
            {
                vehicle.vehiclePather.PatherFailed();
                return;
            }

            // 9. Check completion / transition to next queued leg
            if (manual && DirectDriving.Controls(vehicle))
            {
                body.BrakingToHalt = false;
                NotifyMoving(vehicle, body, body.InMotion);
                return;
            }
            CheckOrderCompletion(vehicle, body);
        }

        /// <summary>
        /// Pure physical driver-input helper for large-angle arrival drifts (>= 55 deg at speed):
        /// NEVER modifies position or velocity directly — only drives real steering/yaw, throttle, brake, and handbrake!
        /// </summary>
        private static bool UpdatePhysicalDriftInputs(
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            bool isFinalStep,
            float distToFinal,
            out float outThrottle,
            out float outBrake,
            out float outYawOrSteer,
            out bool outHandbrake)
        {
            outThrottle = 0f;
            outBrake = 0f;
            outYawOrSteer = 0f;
            outHandbrake = false;

            if (!SmoothVehicleMod.Settings.enableArrivalHandbrakeDrift ||
                !body.CurrentLeg.HasDestHeading ||
                body.CurrentLeg.ForceReverse ||
                body.AligningFinalHeading)
            {
                body.DriftPhase = ArrivalDriftPhase.None;
                return false;
            }

            float worldSpeed = body.Velocity.magnitude;
            float finalErr = Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg);
            bool isTracked = p.DriveType == VehicleDriveType.Tracked;

            if (body.DriftPhase == ArrivalDriftPhase.None)
            {
                if (!isFinalStep) return false;
                float minDriftSpd = isTracked ? 2.25f : 2.05f;
                if (worldSpeed < minDriftSpd || distToFinal < 1.35f || Mathf.Abs(finalErr) < 55f)
                {
                    return false;
                }

                Vector2 toDest = body.CurrentLeg.DestPos - body.Pos;
                if (Vector2.Dot(body.Velocity / worldSpeed, toDest / Mathf.Max(0.01f, distToFinal)) < 0.78f)
                {
                    return false;
                }

                float aSlideEst = Mathf.Max(1.6f, 0.50f * SmoothVehicleMod.Settings.groundFriction * (p.MaxBrakeDecel * 0.78f + p.LateralFriction * 0.44f));
                float dTrigger = (worldSpeed * worldSpeed) / (2f * aSlideEst) + worldSpeed * 0.16f;
                if (distToFinal > dTrigger + 0.35f)
                {
                    return false;
                }

                body.DriftPhase = ArrivalDriftPhase.Flick;
                body.DriftFlickTicks = 10;
                body.DriftTurnSign = finalErr >= 0f ? 1f : -1f;
            }

            if (body.DriftPhase == ArrivalDriftPhase.Flick)
            {
                // Phase 1 ("先打方向"): brief steering/yaw flick at light throttle before pulling handbrake
                body.DriftFlickTicks--;
                outThrottle = 0.25f;
                outBrake = 0f;
                outHandbrake = false;
                outYawOrSteer = isTracked
                    ? body.DriftTurnSign * p.MaxYawRateDeg * 1.25f
                    : body.DriftTurnSign * p.MaxSteerDeg;

                if (body.DriftFlickTicks <= 0 || Mathf.Abs(finalErr) < 22f || distToFinal < 1.8f)
                {
                    body.DriftPhase = ArrivalDriftPhase.Slide;
                }
                return true;
            }

            // Phase 2 ("再刹车滑停"): pull handbrake & counter/hold steering into DestHeadingDeg; real physics handles the slide!
            outThrottle = 0f;
            outBrake = 0.88f;
            outHandbrake = true;

            if (Mathf.Abs(finalErr) <= 6f)
            {
                outYawOrSteer = 0f;
            }
            else
            {
                outYawOrSteer = isTracked
                    ? Mathf.Clamp(finalErr * 3.8f, -p.MaxYawRateDeg * 1.35f, p.MaxYawRateDeg * 1.35f)
                    : Mathf.Clamp(finalErr * 0.85f, -p.MaxSteerDeg, p.MaxSteerDeg);
            }

            if (worldSpeed <= 0.52f)
            {
                body.DriftPhase = ArrivalDriftPhase.None;
                body.DriftFlickTicks = 0;
                body.CompletedArrivalDrift = true;
            }
            return true;
        }

        private static void LimitApproachSpeed(VehiclePhysicsBody body, in VehiclePhysicsProfile p,
            in TerrainPhysicsSample terrain, ref float throttle, ref float brake)
        {
            Vector2 incoming = body.CurrentLeg.DestPos - body.Pos;
            Vector2 outgoing = body.QueuedLegs[0].DestPos - body.CurrentLeg.DestPos;
            if (incoming.sqrMagnitude < 0.01f || outgoing.sqrMagnitude < 0.01f) return;

            float cosine = Vector2.Dot(incoming.normalized, outgoing.normalized);
            if (cosine >= 0.866f) return; // Leave gentle bends alone.

            // Slow to cornering speed before handing off to the next leg.
            float grip = terrain.CornerGrip;
            float radius = Mathf.Max(p.MinTurnRadius, 1.35f);
            float cornerSpeed = Mathf.Min(p.MaxYawRateDeg * Mathf.Deg2Rad * radius,
                Mathf.Sqrt(p.LateralFriction * grip * radius * 0.54f));
            float target = Mathf.Lerp(p.MaxSpeed, cornerSpeed, Mathf.InverseLerp(0.866f, 0f, cosine));
            float remaining = Mathf.Max(0f, incoming.magnitude - HandoffDistance(p));
            float decel = p.MaxBrakeDecel * terrain.BrakeGrip;
            float limit = Mathf.Sqrt(target * target + 2f * decel * 0.72f * remaining);
            float excess = body.ForwardSpeed - limit;
            if (excess < -0.25f) return;

            throttle = 0f;
            brake = Mathf.Max(brake, Mathf.InverseLerp(-0.25f, 0.25f, excess));
        }

        private static float HandoffDistance(in VehiclePhysicsProfile p) =>
            p.DriveType == VehicleDriveType.Wheeled
                ? Mathf.Clamp(p.MinTurnRadius * 0.65f, 1.4f, 2.8f)
                : 1.35f;

        private static void ComputeTrackedControls(
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            TerrainPhysicsSample terrainSample,
            bool noPreBrake,
            out float throttle,
            out float brake,
            out float desiredYawRate,
            out bool overdrive,
            out bool handbrake)
        {
            throttle = 0f;
            brake = 0f;
            desiredYawRate = 0f;
            overdrive = false;
            handbrake = false;

            // After passing the Full-Speed target point, blast straight ahead at 100% overdrive throttle
            // for several cells (refreshed on every new collision!) instead of turning back or braking immediately!
            if (body.CurrentLeg.FullSpeedArrival && body.PassedFullSpeedTarget)
            {
                overdrive = true;
                throttle = body.CurrentLeg.ForceReverse ? -1f : 1f;
                desiredYawRate = 0f;
                return;
            }

            // Nose-wedged tracked vehicle auto-backoff (~1 cell) before pivoting cleanly
            if (!body.CurrentLeg.ForceReverse && body.ReverseLockTicks > 0)
            {
                body.ReverseLockTicks--;
                throttle = -0.55f;
                desiredYawRate = 0f;
                return;
            }

            // Final pose differential pivot alignment
            if (body.AligningFinalHeading && (!noPreBrake || body.CurrentLeg.PivotInPlace))
            {
                brake = 1f;
                float err = Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg);
                if (Mathf.Abs(err) <= 0.8f)
                {
                    desiredYawRate = 0f;
                }
                else
                {
                    float stopAngle = (body.YawRateDeg * body.YawRateDeg) / Mathf.Max(1f, 2f * p.MaxYawAccelDeg);
                    desiredYawRate = Mathf.Abs(err) <= stopAngle + 1.5f
                        ? Mathf.Clamp(err * 3.5f, -p.MaxYawRateDeg * 0.45f, p.MaxYawRateDeg * 0.45f)
                        : Mathf.Clamp(err * 4.5f, -p.MaxYawRateDeg, p.MaxYawRateDeg);
                }
                return;
            }

            float distToFinal = Vector2.Distance(body.Pos, body.CurrentLeg.DestPos);
            float trackedLookahead = noPreBrake
                ? Mathf.Clamp(2.2f + 0.35f * Mathf.Abs(body.ForwardSpeed), 2.2f, 4.6f)
                : Mathf.Clamp(1.6f + 0.38f * Mathf.Abs(body.ForwardSpeed), 1.6f, 4.4f);
            // Tighten lookahead along the final curved approach so the vehicle follows the Bezier tangent instead of cutting the corner early!
            if (!noPreBrake && body.CurrentLeg.HasDestHeading && distToFinal < 6.5f)
            {
                trackedLookahead = Mathf.Min(trackedLookahead, Mathf.Lerp(1.15f, 1.85f, Mathf.InverseLerp(2.0f, 6.5f, distToFinal)));
            }
            Vector2 activeTarget = AdvanceAndGetTargetWaypoint(body, lookaheadDist: trackedLookahead);
            Vector2 toTarget = activeTarget - body.Pos;
            float distToWp = toTarget.magnitude;

            float targetAngle = distToWp > 0.05f
                ? Mathf.Atan2(toTarget.x, toTarget.y) * Mathf.Rad2Deg
                : body.HeadingDeg;

            float terrainBrakeGrip = terrainSample.BrakeGrip;
            float effBrakeDecel = Mathf.Max(0.6f, p.MaxBrakeDecel * terrainBrakeGrip);
            float slipExtraDist = Mathf.Abs(body.LateralSpeed) > 0.35f ? Mathf.Abs(body.LateralSpeed) * 0.45f : 0f;
            float finalHeadingErr = body.CurrentLeg.HasDestHeading
                ? Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg)
                : 0f;

            // Reverse driving mode (keeps front armor oriented forward! Full Bezier curve-in, terrain-aware braking & overshoot recovery!)
            if (body.CurrentLeg.ForceReverse)
            {
                float rearHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + 180f);
                float revErr = Mathf.DeltaAngle(rearHeading, targetAngle);
                float absRevErr = Mathf.Abs(revErr);
                bool isFinalWp = body.WaypointIndex >= body.Waypoints.Count - 1;
                bool smoothRevRollAlign = isFinalWp && body.CurrentLeg.HasDestHeading && Mathf.Abs(finalHeadingErr) <= 58f;

                // Outside arrival tolerance, keep turning until the destination is actually behind us.
                bool closeOrPassed = isFinalWp && ((distToFinal <= 0.82f) || (distToFinal <= 1.35f && absRevErr > 90f));
                if (closeOrPassed && !noPreBrake)
                {
                    // Near destination: finish small-angle heading alignment WHILE braking so reverse stops cleanly with zero micro-pivot!
                    if (smoothRevRollAlign && Mathf.Abs(finalHeadingErr) > 1.2f)
                    {
                        desiredYawRate = Mathf.Clamp(finalHeadingErr * 4.5f, -p.MaxYawRateDeg * 0.85f, p.MaxYawRateDeg * 0.85f);
                    }
                    else
                    {
                        desiredYawRate = 0f;
                    }
                    brake = 1f;
                    return;
                }

                // Reverse overshoot recovery: if slippery ground carried the reversing tank past DestPos,
                // brake and creep FORWARD straight back onto DestPos instead of spinning 360 deg!
                bool overshotRev = !noPreBrake &&
                                   isFinalWp &&
                                   distToFinal > 0.82f &&
                                   distToFinal <= 6.5f &&
                                   absRevErr > 110f &&
                                   (!body.CurrentLeg.HasDestHeading || Mathf.Abs(finalHeadingErr) <= 68f);
                if (overshotRev)
                {
                    if (body.ForwardSpeed < -0.25f)
                    {
                        brake = 1f;
                        desiredYawRate = body.CurrentLeg.HasDestHeading
                            ? Mathf.Clamp(finalHeadingErr * 3.5f, -p.MaxYawRateDeg * 0.7f, p.MaxYawRateDeg * 0.7f)
                            : 0f;
                        return;
                    }
                    float fwdRecErr = Mathf.DeltaAngle(body.HeadingDeg, targetAngle);
                    if (body.CurrentLeg.HasDestHeading && distToFinal <= 2.2f)
                    {
                        float alignBlend = Mathf.InverseLerp(2.2f, 0.75f, distToFinal);
                        desiredYawRate = Mathf.Clamp(Mathf.Lerp(fwdRecErr, finalHeadingErr, alignBlend) * 3.8f, -p.MaxYawRateDeg * 0.75f, p.MaxYawRateDeg * 0.75f);
                    }
                    else
                    {
                        desiredYawRate = Mathf.Clamp(fwdRecErr * 3.2f, -p.MaxYawRateDeg * 0.70f, p.MaxYawRateDeg * 0.70f);
                    }
                    float fwdRecSpd = Mathf.Max(0f, body.ForwardSpeed);
                    float fwdRecDesired = Mathf.Min(
                        Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.65f * Mathf.Max(0f, distToFinal - 0.15f))),
                        p.MaxReverseSpeed * 0.75f);
                    if (fwdRecSpd > fwdRecDesired + 0.12f)
                    {
                        brake = Mathf.Clamp01((fwdRecSpd - fwdRecDesired) / Mathf.Max(0.5f, effBrakeDecel * 0.35f));
                    }
                    else
                    {
                        throttle = Mathf.Clamp(distToFinal * 0.55f, 0.28f, 0.75f);
                    }
                    return;
                }

                if (smoothRevRollAlign && !noPreBrake && distToFinal <= 3.0f && absRevErr < 75f)
                {
                    float alignBlend = Mathf.InverseLerp(3.0f, 0.70f, distToFinal);
                    float destRearAngle = VehicleHeadingEngine.ClampAngle360(body.CurrentLeg.DestHeadingDeg + 180f);
                    float blendedRearAngle = Mathf.LerpAngle(targetAngle, destRearAngle, alignBlend);
                    float blendedRevErr = Mathf.DeltaAngle(rearHeading, blendedRearAngle);
                    desiredYawRate = Mathf.Clamp(blendedRevErr * 4.0f, -p.MaxYawRateDeg * 0.85f, p.MaxYawRateDeg * 0.85f);
                }
                else
                {
                    float revYawScale = isFinalWp ? Mathf.InverseLerp(0.25f, 1.25f, distToFinal) : 1f;
                    desiredYawRate = Mathf.Clamp(revErr * 3.5f * revYawScale, -p.MaxYawRateDeg * 0.75f, p.MaxYawRateDeg * 0.75f);
                }

                if (body.ForwardSpeed > 0.25f)
                {
                    brake = 1f;
                    return;
                }

                float absRevSpd = Mathf.Abs(Mathf.Min(0f, body.ForwardSpeed));
                float stopDist = (absRevSpd * absRevSpd) / Mathf.Max(0.5f, 2f * effBrakeDecel * 0.72f) + 0.24f + slipExtraDist;

                if (!noPreBrake && isFinalWp && distToFinal <= stopDist)
                {
                    float desiredSpd = Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.66f * Mathf.Max(0f, distToFinal - 0.12f)));
                    if (absRevSpd > desiredSpd + 0.12f)
                    {
                        brake = Mathf.Clamp01((absRevSpd - desiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.32f));
                    }
                    else if (distToFinal > 0.42f && absRevErr < 50f)
                    {
                        throttle = -Mathf.Clamp01(distToFinal * 0.55f);
                    }
                    else
                    {
                        if (!smoothRevRollAlign) desiredYawRate = 0f;
                        brake = 1f;
                    }
                }
                else
                {
                    float revGripScale = Mathf.Sqrt(Mathf.Clamp(terrainSample.LateralGripMult, 0.30f, 1.0f));
                    if (absRevErr > 65f)
                    {
                        throttle = -0.15f;
                    }
                    else if (absRevErr > 18f && (revGripScale < 0.94f || Mathf.Abs(body.LateralSpeed) > 0.35f))
                    {
                        float safeRevTurnSpd = p.MaxReverseSpeed * revGripScale * Mathf.Lerp(0.88f, 0.42f, Mathf.InverseLerp(18f, 65f, absRevErr));
                        if (absRevSpd > safeRevTurnSpd + 0.20f)
                        {
                            brake = Mathf.Clamp01((absRevSpd - safeRevTurnSpd) * 0.48f);
                        }
                        else
                        {
                            throttle = -Mathf.Lerp(0.85f, 0.32f, Mathf.InverseLerp(18f, 65f, absRevErr));
                        }
                    }
                    else
                    {
                        throttle = -0.95f;
                    }
                }
                return;
            }

            float headingErr = Mathf.DeltaAngle(body.HeadingDeg, targetAngle);
            float absErr = Mathf.Abs(headingErr);

            // FULL SPEED / INTERMEDIATE QUEUED LEG (no pre-arrival braking!)
            if (noPreBrake)
            {
                overdrive = body.CurrentLeg.FullSpeedArrival;
                desiredYawRate = Mathf.Clamp(headingErr * 4.2f, -p.MaxYawRateDeg, p.MaxYawRateDeg);
                if (absErr > 75f)
                {
                    throttle = 0.25f;
                }
                else if (absErr > 35f && !body.CurrentLeg.FullSpeedArrival)
                {
                    throttle = 0.65f; // smooth cornering for queued normal legs
                }
                else
                {
                    throttle = 1f;
                }
                return;
            }

            // STOP AT POSE
            bool isFinalStep = body.WaypointIndex >= body.Waypoints.Count - 1;
            if (UpdatePhysicalDriftInputs(body, p, isFinalStep, distToFinal, out throttle, out brake, out desiredYawRate, out handbrake))
            {
                return;
            }

            float fwdPosSpd = Mathf.Max(0f, body.ForwardSpeed);
            float brakingDist = (fwdPosSpd * fwdPosSpd) / Mathf.Max(0.5f, 2f * effBrakeDecel * 0.72f) + 0.24f + slipExtraDist;
            bool smoothRollAlign = isFinalStep && body.CurrentLeg.HasDestHeading && Mathf.Abs(finalHeadingErr) <= 58f;

            // Arrival deadband: on small-angle smooth roll-in, finish aligning heading WHILE braking so speed & heading settle together
            // (zero stop-then-pivot micro-adjustment!); on large angles (>58 deg), brake cleanly and let AligningFinalHeading pivot in place.
            if (isFinalStep && (distToFinal <= 0.82f || (distToFinal <= 1.35f && absErr > 90f) || body.CompletedArrivalDrift))
            {
                if (smoothRollAlign && Mathf.Abs(finalHeadingErr) > 1.2f && !body.CompletedArrivalDrift)
                {
                    desiredYawRate = Mathf.Clamp(finalHeadingErr * 4.5f, -p.MaxYawRateDeg * 0.90f, p.MaxYawRateDeg * 0.90f);
                }
                else
                {
                    desiredYawRate = 0f;
                }
                brake = 1f;
                return;
            }

            // Overshoot recovery: if slippery ground (sand/snow/ice) carried the tank past DestPos, brake and REVERSE straight back
            // instead of spinning a full 360-degree circle!
            bool overshotFinal = isFinalStep &&
                                 distToFinal > 0.82f &&
                                 distToFinal <= 6.5f &&
                                 absErr > 110f &&
                                 (!body.CurrentLeg.HasDestHeading || Mathf.Abs(finalHeadingErr) <= 68f);
            if (overshotFinal)
            {
                if (body.ForwardSpeed > 0.25f)
                {
                    brake = 1f;
                    desiredYawRate = body.CurrentLeg.HasDestHeading
                        ? Mathf.Clamp(finalHeadingErr * 3.5f, -p.MaxYawRateDeg * 0.7f, p.MaxYawRateDeg * 0.7f)
                        : 0f;
                    return;
                }

                float rearHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + 180f);
                float revErr = Mathf.DeltaAngle(rearHeading, targetAngle);
                if (body.CurrentLeg.HasDestHeading && distToFinal <= 2.2f)
                {
                    float alignBlend = Mathf.InverseLerp(2.2f, 0.75f, distToFinal);
                    float blendedHeadErr = Mathf.Lerp(revErr, finalHeadingErr, alignBlend);
                    desiredYawRate = Mathf.Clamp(blendedHeadErr * 3.8f, -p.MaxYawRateDeg * 0.75f, p.MaxYawRateDeg * 0.75f);
                }
                else
                {
                    desiredYawRate = Mathf.Clamp(revErr * 3.2f, -p.MaxYawRateDeg * 0.70f, p.MaxYawRateDeg * 0.70f);
                }

                float absRevSpd = Mathf.Abs(Mathf.Min(0f, body.ForwardSpeed));
                float revDesiredSpd = Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.65f * Mathf.Max(0f, distToFinal - 0.15f)));
                revDesiredSpd = Mathf.Min(revDesiredSpd, p.MaxReverseSpeed * 0.75f);
                if (absRevSpd > revDesiredSpd + 0.12f)
                {
                    brake = Mathf.Clamp01((absRevSpd - revDesiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.35f));
                }
                else
                {
                    throttle = -Mathf.Clamp(distToFinal * 0.55f, 0.28f, 0.78f);
                }
                return;
            }

            if (smoothRollAlign && distToFinal <= 3.0f && absErr < 70f)
            {
                // Continuously blend steering from waypoint bearing into DestHeadingDeg over the final 3 cells of roll-in
                float alignBlend = Mathf.InverseLerp(3.0f, 0.70f, distToFinal);
                float blendedAngle = Mathf.LerpAngle(targetAngle, body.CurrentLeg.DestHeadingDeg, alignBlend);
                float blendedErr = Mathf.DeltaAngle(body.HeadingDeg, blendedAngle);
                desiredYawRate = Mathf.Clamp(blendedErr * 4.2f, -p.MaxYawRateDeg, p.MaxYawRateDeg);
            }
            else
            {
                float finalYawDamp = isFinalStep ? Mathf.InverseLerp(0.35f, 1.35f, distToFinal) : 1f;
                desiredYawRate = Mathf.Clamp(headingErr * 3.8f * finalYawDamp, -p.MaxYawRateDeg, p.MaxYawRateDeg);
            }

            if (isFinalStep && distToFinal <= brakingDist)
            {
                // Only skip pre-braking when the optional experimental handbrake arrival drift is enabled
                bool pendingLargeDrift = SmoothVehicleMod.Settings.enableArrivalHandbrakeDrift &&
                                         body.CurrentLeg.HasDestHeading &&
                                         Mathf.Abs(finalHeadingErr) >= 55f &&
                                         fwdPosSpd >= 2.25f &&
                                         distToFinal > 1.25f;
                if (pendingLargeDrift)
                {
                    throttle = 0.65f;
                    return;
                }

                float desiredSpd = Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.66f * Mathf.Max(0f, distToFinal - 0.12f)));
                if (body.ForwardSpeed > desiredSpd + 0.12f)
                {
                    brake = Mathf.Clamp01((body.ForwardSpeed - desiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.32f));
                }
                else if (distToFinal > 0.42f && absErr < 45f)
                {
                    throttle = Mathf.Clamp01(distToFinal * 0.55f);
                }
                else
                {
                    if (!smoothRollAlign) desiredYawRate = 0f;
                    brake = 1f;
                }
                return;
            }

            // Terrain-aware cornering speed cap (sand/mud/snow/ice reduce speed in turns so tracked hulls don't skate wide!)
            float gripLimitScale = Mathf.Sqrt(Mathf.Clamp(terrainSample.LateralGripMult, 0.30f, 1.0f));
            if (absErr > 78f || (body.LocalDetour && !body.CurrentLeg.AllowCollision && absErr > 38f))
            {
                if (body.ForwardSpeed > 0.6f) brake = 0.85f;
                else throttle = 0f;
            }
            else if (absErr > 18f && (gripLimitScale < 0.94f || Mathf.Abs(body.LateralSpeed) > 0.35f))
            {
                float safeTurnSpd = p.MaxSpeed * gripLimitScale * Mathf.Lerp(0.88f, 0.40f, Mathf.InverseLerp(18f, 75f, absErr));
                if (body.ForwardSpeed > safeTurnSpd + 0.25f)
                {
                    brake = Mathf.Clamp01((body.ForwardSpeed - safeTurnSpd) * 0.48f);
                }
                else
                {
                    throttle = Mathf.Lerp(0.85f, 0.30f, Mathf.InverseLerp(18f, 75f, absErr));
                }
            }
            else if (absErr > 35f)
            {
                throttle = Mathf.Lerp(1f, 0.35f, (absErr - 35f) / 43f);
            }
            else
            {
                throttle = 1f;
            }
        }

        // Three alternating arcs rotate a wheeled hull around its parking spot.
        private static void AlignWheels(VehiclePhysicsBody body, VehiclePhysicsProfile p, float error,
            float decel, float grip, out float throttle, out float brake, out float steer)
        {
            int phase = Mathf.Abs(body.ParkingGear);
            float gear = Mathf.Sign(body.ParkingGear) * (phase == 2 ? -1f : 1f);
            float remaining = body.ParkingArcLeft;
            steer = gear * Mathf.Sign(error) * p.MaxSteerDeg;
            throttle = 0f;
            brake = 1f;
            float speed = Mathf.Abs(body.ForwardSpeed);
            if (remaining <= 1f)
            {
                if (speed < 0.05f && phase < 3) body.ParkingGear += (int)Mathf.Sign(body.ParkingGear);
                return;
            }
            if (Mathf.Abs(body.SteerAngleDeg - steer) > 3f) return;
            float distance = remaining * Mathf.Deg2Rad * p.MinTurnRadius;
            // Longer wheelbases can cover more ground at the same yaw rate.
            float parkingSpeed = Mathf.Clamp(p.MinTurnRadius * 0.25f, BaseParkingSpeed, 3f);
            if (parkingSpeed > BaseParkingSpeed)
                parkingSpeed = Mathf.Min(parkingSpeed, Mathf.Sqrt(WheelGripLimit * grip * p.MinTurnRadius));
            float limit = Mathf.Min(parkingSpeed, Mathf.Sqrt(2f * decel * distance));
            if (speed < limit)
            {
                brake = 0f;
                throttle = gear * 0.5f;
            }
        }

        private static void ComputeWheeledControls(
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            TerrainPhysicsSample terrainSample,
            bool noPreBrake,
            out float throttle,
            out float brake,
            out float desiredSteerDeg,
            out bool overdrive,
            out bool handbrake)
        {
            throttle = 0f;
            brake = 0f;
            desiredSteerDeg = 0f;
            overdrive = false;
            handbrake = false;

            // After passing the Full-Speed target point, blast straight ahead at 100% overdrive throttle
            // for several cells (refreshed on every new collision!) instead of turning back or braking immediately!
            if (body.CurrentLeg.FullSpeedArrival && body.PassedFullSpeedTarget)
            {
                overdrive = true;
                throttle = body.CurrentLeg.ForceReverse ? -1f : 1f;
                desiredSteerDeg = 0f;
                return;
            }

            float distToFinal = Vector2.Distance(body.Pos, body.CurrentLeg.DestPos);
            float speedAbs = Mathf.Abs(body.ForwardSpeed);
            float lookahead = Mathf.Clamp(2.1f + 0.42f * speedAbs, 1.9f, 7.2f);
            if (!noPreBrake && body.CurrentLeg.HasDestHeading && distToFinal < 7.0f)
            {
                lookahead = Mathf.Min(lookahead, Mathf.Lerp(1.45f, 2.25f, Mathf.InverseLerp(2.0f, 7.0f, distToFinal)));
            }
            Vector2 targetPt = AdvanceAndGetTargetWaypoint(body, lookahead);

            Vector2 toTarget = targetPt - body.Pos;
            float distToTarget = toTarget.magnitude;
            bool isFinalLeg = body.WaypointIndex >= body.Waypoints.Count - 1;

            float targetAngle = distToTarget > 0.05f
                ? Mathf.Atan2(toTarget.x, toTarget.y) * Mathf.Rad2Deg
                : body.HeadingDeg;

            float terrainBrakeGrip = terrainSample.BrakeGrip;
            float effBrakeDecel = Mathf.Max(0.6f, p.MaxBrakeDecel * terrainBrakeGrip);
            float terrainLatGrip = terrainSample.CornerGrip;
            float wheelFinalHeadingErr = body.CurrentLeg.HasDestHeading
                ? Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg)
                : 0f;

            if (body.ParkingGear != 0)
            {
                AlignWheels(body, p, wheelFinalHeadingErr, effBrakeDecel, terrainLatGrip, out throttle, out brake, out desiredSteerDeg);
                return;
            }

            // Explicit or Auto-detected Reverse Driving for Wheeled Ackermann!
            // Includes smooth Bezier curve-in, terminal heading blend, terrain-aware braking/cornering & overshoot creep-forward!
            if (body.CurrentLeg.ForceReverse)
            {
                float rearHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + 180f);
                float rearAlphaDeg = Mathf.DeltaAngle(rearHeading, targetAngle);
                float absRearAlpha = Mathf.Abs(rearAlphaDeg);

                if (!noPreBrake && isFinalLeg)
                {
                    if (distToFinal <= 0.98f || (distToFinal <= 1.55f && absRearAlpha > 80f))
                    {
                        brake = 1f;
                        desiredSteerDeg = 0f;
                        return;
                    }

                    // Reverse overshoot recovery: if sand/snow carried the reversing car past DestPos,
                    // brake and gently Ackermann-drive FORWARD back into DestPos instead of looping!
                    bool overshotRev = distToFinal > 0.98f &&
                                       distToFinal <= 7.5f &&
                                       absRearAlpha > 110f &&
                                       (absRearAlpha > 150f || !body.CurrentLeg.HasDestHeading || Mathf.Abs(wheelFinalHeadingErr) <= 68f);
                    if (overshotRev)
                    {
                        if (body.ForwardSpeed < -0.25f)
                        {
                            brake = 1f;
                            desiredSteerDeg = 0f;
                            return;
                        }
                        float fwdAlpha = Mathf.DeltaAngle(body.HeadingDeg, targetAngle);
                        float curvFwd = (2f * Mathf.Sin(fwdAlpha * Mathf.Deg2Rad)) / Mathf.Max(1.6f, distToFinal);
                        desiredSteerDeg = Mathf.Clamp(Mathf.Atan(p.Wheelbase * curvFwd) * Mathf.Rad2Deg, -p.MaxSteerDeg, p.MaxSteerDeg);

                        float fwdSpd = Mathf.Max(0f, body.ForwardSpeed);
                        float fwdDesired = Mathf.Min(
                            Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.65f * Mathf.Max(0f, distToFinal - 0.15f))),
                            p.MaxReverseSpeed * 0.78f);
                        if (fwdSpd > fwdDesired + 0.12f)
                        {
                            brake = Mathf.Clamp01((fwdSpd - fwdDesired) / Mathf.Max(0.5f, effBrakeDecel * 0.35f));
                        }
                        else
                        {
                            throttle = Mathf.Clamp(distToFinal * 0.55f, 0.28f, 0.75f);
                        }
                        return;
                    }
                }

                if (body.ForwardSpeed > 0.30f)
                {
                    brake = 1f;
                    desiredSteerDeg = 0f;
                    return;
                }

                // Smooth terminal heading blend while backing into the final 2.8 cells on small angles
                if (!noPreBrake && isFinalLeg && body.CurrentLeg.HasDestHeading && distToFinal <= 2.8f && Mathf.Abs(wheelFinalHeadingErr) <= 55f)
                {
                    float alignBlend = Mathf.InverseLerp(2.8f, 0.75f, distToFinal);
                    float destRearAngle = VehicleHeadingEngine.ClampAngle360(body.CurrentLeg.DestHeadingDeg + 180f);
                    float blendedRear = Mathf.LerpAngle(targetAngle, destRearAngle, alignBlend);
                    rearAlphaDeg = Mathf.DeltaAngle(rearHeading, blendedRear);
                    absRearAlpha = Mathf.Abs(rearAlphaDeg);
                }

                float ldRev = Mathf.Max(1.6f, distToTarget);
                float revCurv;
                if (absRearAlpha > 80f)
                {
                    // Reverse Ackermann: negative steer swings rear clockwise (same sign as -rearAlpha)
                    desiredSteerDeg = -Mathf.Sign(rearAlphaDeg == 0f ? 1f : rearAlphaDeg) * p.MaxSteerDeg;
                    revCurv = Mathf.Tan(p.MaxSteerDeg * Mathf.Deg2Rad) / Mathf.Max(0.8f, p.Wheelbase);
                }
                else
                {
                    revCurv = (2f * Mathf.Sin(rearAlphaDeg * Mathf.Deg2Rad)) / ldRev;
                    desiredSteerDeg = Mathf.Clamp(-Mathf.Atan(p.Wheelbase * revCurv) * Mathf.Rad2Deg, -p.MaxSteerDeg, p.MaxSteerDeg);
                }

                float absRevCurv = Mathf.Abs(revCurv);
                float revCornerMaxSpd = absRevCurv > 0.02f
                    ? Mathf.Sqrt((p.LateralFriction * terrainLatGrip * 0.54f) / absRevCurv)
                    : p.MaxReverseSpeed;
                revCornerMaxSpd = Mathf.Clamp(revCornerMaxSpd, p.MaxReverseSpeed * 0.28f, p.MaxReverseSpeed);

                float absRevSpd = Mathf.Abs(Mathf.Min(0f, body.ForwardSpeed));
                float revSlipExtra = Mathf.Abs(body.LateralSpeed) > 0.35f ? Mathf.Abs(body.LateralSpeed) * 0.50f : 0f;
                float stopDist = (absRevSpd * absRevSpd) / Mathf.Max(0.5f, 2f * effBrakeDecel * 0.70f) + 0.26f + revSlipExtra;
                bool passedDest = isFinalLeg && absRearAlpha > 100f && distToFinal < 1.55f;
                if (passedDest || (!noPreBrake && isFinalLeg && distToFinal <= stopDist))
                {
                    float desiredSpd = passedDest
                        ? 0f
                        : Mathf.Min(Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.64f * Mathf.Max(0f, distToFinal - 0.12f))), revCornerMaxSpd);
                    if (absRevSpd > desiredSpd + 0.12f)
                    {
                        brake = Mathf.Clamp01((absRevSpd - desiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.32f));
                    }
                    else if (!passedDest && distToFinal > 0.35f)
                    {
                        throttle = -Mathf.Clamp01(distToFinal * 0.52f);
                    }
                    else
                    {
                        brake = 1f;
                    }
                }
                else if (absRevSpd > revCornerMaxSpd + 0.25f)
                {
                    brake = Mathf.Clamp01((absRevSpd - revCornerMaxSpd) * 0.48f);
                }
                else
                {
                    throttle = -Mathf.Clamp01((revCornerMaxSpd - absRevSpd) * 0.6f + 0.35f);
                }
                return;
            }

            float alphaDeg = Mathf.DeltaAngle(body.HeadingDeg, targetAngle);
            float absAlpha = Mathf.Abs(alphaDeg);

            if (!noPreBrake && isFinalLeg)
            {
                if (UpdatePhysicalDriftInputs(body, p, isFinalLeg, distToFinal, out throttle, out brake, out desiredSteerDeg, out handbrake))
                {
                    return;
                }
                // Generous arrival deadband for Wheeled vehicles: park cleanly without K-turn shuffling!
                float stopRadius = body.CurrentLeg.HasDestHeading && !body.CurrentLeg.AllowCollision ? 0.72f : 0.98f;
                if (distToFinal <= stopRadius || (distToFinal <= 1.55f && absAlpha > 80f) || body.CompletedArrivalDrift)
                {
                    brake = 1f;
                    desiredSteerDeg = 0f;
                    return;
                }

                // Overshoot straight-back reverse recovery: if sand/snow/ice carried the car past DestPos,
                // brake and smoothly Ackermann-reverse straight back instead of looping a full circle!
                bool overshotFinal = distToFinal > 0.98f &&
                                     distToFinal <= 7.5f &&
                                     absAlpha > 110f &&
                                     (!body.CurrentLeg.HasDestHeading || Mathf.Abs(wheelFinalHeadingErr) <= 68f);
                if (overshotFinal)
                {
                    if (body.ForwardSpeed > 0.25f)
                    {
                        brake = 1f;
                        desiredSteerDeg = 0f;
                        return;
                    }

                    float rearHeading = VehicleHeadingEngine.ClampAngle360(body.HeadingDeg + 180f);
                    float rearAlphaDeg = Mathf.DeltaAngle(rearHeading, targetAngle);
                    float ldRev = Mathf.Max(1.6f, distToFinal);
                    float curvRev = (2f * Mathf.Sin(rearAlphaDeg * Mathf.Deg2Rad)) / ldRev;
                    desiredSteerDeg = Mathf.Clamp(-Mathf.Atan(p.Wheelbase * curvRev) * Mathf.Rad2Deg, -p.MaxSteerDeg, p.MaxSteerDeg);

                    float absRevSpd = Mathf.Abs(Mathf.Min(0f, body.ForwardSpeed));
                    float revDesiredSpd = Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.65f * Mathf.Max(0f, distToFinal - 0.15f)));
                    revDesiredSpd = Mathf.Min(revDesiredSpd, p.MaxReverseSpeed * 0.78f);
                    if (absRevSpd > revDesiredSpd + 0.12f)
                    {
                        brake = Mathf.Clamp01((absRevSpd - revDesiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.35f));
                    }
                    else
                    {
                        throttle = -Mathf.Clamp(distToFinal * 0.55f, 0.28f, 0.78f);
                    }
                    return;
                }
            }

            // Leave a reversing turn only when the forward arc fits.
            if (body.ReverseLockTicks > 0)
            {
                bool fits = !isFinalLeg || distToFinal >= 2f * p.MinTurnRadius * Mathf.Sin(absAlpha * Mathf.Deg2Rad);
                if (absAlpha < 46f && fits)
                    body.ReverseLockTicks = 0;
                else if (fits || absAlpha >= 72f)
                    body.ReverseLockTicks--;
            }
            if (body.ReverseLockTicks == 0 &&
                ((absAlpha > 105f && distToTarget < Mathf.Max(13.5f, p.MinTurnRadius * 2f)) ||
                 (!noPreBrake && isFinalLeg && absAlpha > 72f && distToFinal < p.MinTurnRadius * 1.65f)))
                body.ReverseLockTicks = 75;

            if (body.ReverseLockTicks > 0)
            {
                if (body.ForwardSpeed > 0.35f)
                {
                    brake = 1f;
                    desiredSteerDeg = 0f;
                }
                else
                {
                    desiredSteerDeg = -Mathf.Sign(alphaDeg == 0f ? 1f : alphaDeg) * p.MaxSteerDeg;
                    float stopDist = (body.ForwardSpeed * body.ForwardSpeed) / Mathf.Max(0.5f, 2f * p.MaxBrakeDecel * 0.8f) + 0.25f;
                    if (!noPreBrake && isFinalLeg && distToFinal < stopDist && absAlpha > 140f)
                    {
                        brake = 1f;
                    }
                    else
                    {
                        throttle = -0.90f;
                    }
                }
                return;
            }

            // Pure Pursuit steering with smooth terminal heading alignment on small-angle roll-in
            float alignDistance = body.Waypoints.Count == 1 ? 4.2f : 2.8f;
            if (!noPreBrake && isFinalLeg && body.CurrentLeg.HasDestHeading && distToFinal <= alignDistance && Mathf.Abs(wheelFinalHeadingErr) <= 55f)
            {
                float alignBlend = Mathf.InverseLerp(alignDistance, 0.75f, distToFinal);
                float blendedAngle = Mathf.LerpAngle(targetAngle, body.CurrentLeg.DestHeadingDeg, alignBlend);
                alphaDeg = Mathf.DeltaAngle(body.HeadingDeg, blendedAngle);
                absAlpha = Mathf.Abs(alphaDeg);
            }

            float ld = Mathf.Max(1.4f, distToTarget);
            // Steer into the outgoing segment before a distant waypoint pulls us wide of the corner.
            if (!body.CurrentLeg.AllowCollision && !body.CurrentLeg.FullSpeedArrival &&
                body.CurrentLeg.TargetThing == null && (body.LocalDetour || !isFinalLeg))
                ld = Mathf.Min(ld, Mathf.Max(lookahead, p.MinTurnRadius));
            if (body.EnteringQueuedTurn)
            {
                if (absAlpha < 12f)
                    body.EnteringQueuedTurn = false;
                else
                    ld = Mathf.Min(ld, lookahead);
            }
            float curvature;
            if (absAlpha > 82f)
            {
                desiredSteerDeg = Mathf.Sign(alphaDeg == 0f ? 1f : alphaDeg) * p.MaxSteerDeg;
                curvature = Mathf.Tan(p.MaxSteerDeg * Mathf.Deg2Rad) / Mathf.Max(0.8f, p.Wheelbase);
            }
            else
            {
                float alphaRad = alphaDeg * Mathf.Deg2Rad;
                curvature = (2f * Mathf.Sin(alphaRad)) / ld;
                float steerRad = Mathf.Atan(p.Wheelbase * curvature);
                desiredSteerDeg = Mathf.Clamp(steerRad * Mathf.Rad2Deg, -p.MaxSteerDeg, p.MaxSteerDeg);
            }

            if (body.CurrentLeg.FullSpeedArrival)
            {
                overdrive = true;
                throttle = 1f;
                return;
            }

            float absCurv = Mathf.Abs(curvature);
            float cornerMaxSpd = absCurv > 0.02f
                ? Mathf.Sqrt((p.LateralFriction * terrainLatGrip * 0.54f) / absCurv)
                : p.MaxSpeed;
            cornerMaxSpd = Mathf.Clamp(cornerMaxSpd, p.MaxSpeed * 0.24f, p.MaxSpeed);
            // Limit cornering by the same lateral acceleration that starts tire slip.
            if (absCurv > 0.02f)
                cornerMaxSpd = Mathf.Min(cornerMaxSpd, Mathf.Sqrt(WheelGripLimit * terrainLatGrip / absCurv));

            if (isFinalLeg && !noPreBrake && body.Waypoints.Count == 1 && body.CurrentLeg.HasDestHeading &&
                distToFinal < 10f && Mathf.Abs(wheelFinalHeadingErr) > 10f)
                cornerMaxSpd = Mathf.Min(cornerMaxSpd, 4f);

            if (!noPreBrake)
            {
                float fwdPos = Mathf.Max(0f, body.ForwardSpeed);
                float slipExtra = Mathf.Abs(body.LateralSpeed) > 0.35f ? Mathf.Abs(body.LateralSpeed) * 0.55f : 0f;
                float brakingDist = (fwdPos * fwdPos) / Mathf.Max(0.5f, 2f * effBrakeDecel * 0.70f) + 0.26f + slipExtra;

                if (isFinalLeg && distToFinal <= brakingDist)
                {
                    // Only skip pre-braking when the optional experimental handbrake arrival drift is enabled
                    bool pendingLargeDrift = SmoothVehicleMod.Settings.enableArrivalHandbrakeDrift &&
                                             body.CurrentLeg.HasDestHeading &&
                                             Mathf.Abs(wheelFinalHeadingErr) >= 55f &&
                                             fwdPos >= 2.05f &&
                                             distToFinal > 1.25f;
                    if (pendingLargeDrift)
                    {
                        throttle = 0.65f;
                        return;
                    }

                    float desiredSpd = Mathf.Sqrt(Mathf.Max(0f, 2f * effBrakeDecel * 0.64f * Mathf.Max(0f, distToFinal - 0.12f)));
                    desiredSpd = Mathf.Min(desiredSpd, cornerMaxSpd);
                    if (body.ForwardSpeed > desiredSpd + 0.12f)
                    {
                        brake = Mathf.Clamp01((body.ForwardSpeed - desiredSpd) / Mathf.Max(0.5f, effBrakeDecel * 0.32f));
                    }
                    else if (distToFinal > 0.25f)
                    {
                        throttle = Mathf.Clamp01(distToFinal * 0.52f);
                    }
                    else
                    {
                        brake = 1f;
                    }
                    return;
                }
            }

            if (body.ForwardSpeed > cornerMaxSpd + 0.35f)
            {
                brake = Mathf.Clamp01((body.ForwardSpeed - cornerMaxSpd) * 0.45f);
            }
            else
            {
                throttle = Mathf.Clamp01((cornerMaxSpd - body.ForwardSpeed) * 0.6f + 0.35f);
            }
        }

        private static Vector2 AdvanceAndGetTargetWaypoint(VehiclePhysicsBody body, float lookaheadDist)
        {
            if (body.Waypoints.Count == 0)
            {
                return body.CurrentLeg.DestPos;
            }

            bool driftingWide = Mathf.Abs(body.LateralSpeed) > 0.65f;
            float driftBonus = driftingWide
                ? Mathf.Clamp(Mathf.Abs(body.LateralSpeed) * 0.95f, 0.6f, 2.2f)
                : 0f;
            float effectiveLookahead = body.LocalDetour ? Mathf.Min(lookaheadDist, 2.6f) : lookaheadDist + driftBonus;

            while (body.WaypointIndex < body.Waypoints.Count - 1)
            {
                Vector2 wp = body.Waypoints[body.WaypointIndex];
                Vector2 nextWp = body.Waypoints[body.WaypointIndex + 1];
                float d = Vector2.Distance(body.Pos, wp);
                if (d <= effectiveLookahead)
                {
                    body.WaypointIndex++;
                    continue;
                }

                Vector2 seg = nextWp - wp;
                float segLen = seg.magnitude;
                float dNext = Vector2.Distance(body.Pos, nextWp);
                if (driftingWide)
                {
                    // Drift-recovery skip: if drifting wide pushed the vehicle past an intermediate waypoint, advance instead of spinning back
                    if (dNext <= d * 1.04f && d < Mathf.Max(effectiveLookahead * 3.5f, 8.0f))
                    {
                        body.WaypointIndex++;
                        continue;
                    }
                    if (segLen > 0.25f)
                    {
                        float projAlongNext = Vector2.Dot(body.Pos - wp, seg / segLen);
                        if (projAlongNext > -0.35f && dNext < segLen + 1.5f && d < Mathf.Max(effectiveLookahead * 3.2f, 7.5f))
                        {
                            body.WaypointIndex++;
                            continue;
                        }
                    }
                }
                else if (segLen > 0.25f)
                {
                    // Standard Pure Pursuit: only skip an intermediate curve waypoint if the vehicle is strictly past it and closer to nextWp
                    float projAlongNext = Vector2.Dot(body.Pos - wp, seg / segLen);
                    if (projAlongNext > segLen * 0.30f && dNext < d)
                    {
                        body.WaypointIndex++;
                        continue;
                    }
                }
                break;
            }
            return body.Waypoints[Mathf.Clamp(body.WaypointIndex, 0, body.Waypoints.Count - 1)];
        }

        private static void ProcessContinuousPhysicsCollisions(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            Vector2 pos,
            float headingDeg,
            Vector2 forward,
            int curTick,
            bool allowAllDestructibles,
            bool canActivelyPush,
            HashSet<int> overrideCrushIds,
            out bool blockedBySurvivingTall, out bool protectedWall,
            out float maxReboundSpd,
            out Vector2 bestReboundNormal)
        {
            blockedBySurvivingTall = protectedWall = false;
            maxReboundSpd = 0f;
            bestReboundNormal = -forward;

            VehicleOBBCollision.CollectRamImpactsInObb(
                vehicle.Map, vehicle, pos, headingDeg, p.HalfWidth, p.HalfLength, ScratchCollisionTargets);

            if (ScratchCollisionTargets.Count == 0)
            {
                return;
            }

            Vector2 intendedDir = body.HasActiveOrder && body.CurrentLeg.ForceReverse ? -forward : forward;

            for (int i = 0; i < ScratchCollisionTargets.Count; i++)
            {
                Thing target = ScratchCollisionTargets[i];
                if (target == null || target.Destroyed || !target.Spawned)
                {
                    continue;
                }
                bool isImpassableBld = target is Building ib &&
                                       (ib.def.passability == Traversability.Impassable || ib is Building_Door);
                if (isImpassableBld && !allowAllDestructibles && (overrideCrushIds == null || !overrideCrushIds.Contains(target.thingIDNumber)))
                {
                    continue;
                }

                Vector3 tPos3 = target.DrawPos;
                Vector2 toTarget = new Vector2(tPos3.x, tPos3.z) - pos;
                Vector2 toTargetDir = toTarget.sqrMagnitude > 0.001f ? toTarget.normalized : intendedDir;
                Vector2 pushNormal = -toTargetDir;

                // Directional closing-contact check:
                // - A stationary, stalled, engine-dead, or backing-away vehicle NEVER takes/deals phantom overlap damage!
                // - Active low-speed sustained pushing only engages targets ahead of the vehicle's intended travel direction.
                float closingIntoTarget = Vector2.Dot(body.Velocity, toTargetDir);
                float alignWithThrust = Vector2.Dot(toTargetDir, intendedDir);
                bool validLowSpeedPush = canActivelyPush && alignWithThrust > 0.12f;
                if (!validLowSpeedPush && closingIntoTarget <= 0.25f)
                {
                    continue;
                }

                if (body.RecentHitThingTicks.TryGetValue(target.thingIDNumber, out int lastTick) && curTick - lastTick < 12)
                {
                    // Still check if a recently hit surviving wall or tall non-wall obstacle physically blocks the hull
                    if (target is Building tb &&
                        (tb.def.passability == Traversability.Impassable ||
                         VehicleCollisionPhysics.IsWallLikeHeight(VehicleCollisionPhysics.GetPhysicalHeightMeters(tb), p.DriveType)))
                    {
                        if (!allowAllDestructibles && target.def != null && target.def.destroyable)
                        {
                            body.LastBlockedThingIds.Add(target.thingIDNumber);
                        }
                        blockedBySurvivingTall = true;
                        protectedWall |= body.Damage.BuildingScale(vehicle, target) <= 0f;
                    }
                    continue;
                }
                body.RecentHitThingTicks[target.thingIDNumber] = curTick;

                float curSpdAbs = Mathf.Abs(body.ForwardSpeed);
                bool isWallOrTall = target is Building bld &&
                                    (bld.def.passability == Traversability.Impassable ||
                                     VehicleCollisionPhysics.IsWallLikeHeight(VehicleCollisionPhysics.GetPhysicalHeightMeters(bld), p.DriveType));

                // Low-speed sustained horsepower pushing (STRICTLY requires active engine thrust!) vs kinetic impact
                CollisionImpactOutcome res;
                bool isSustainedPush = false;
                if (isWallOrTall && curSpdAbs <= 1.6f)
                {
                    if (!validLowSpeedPush)
                    {
                        blockedBySurvivingTall = true;
                        protectedWall |= body.Damage.BuildingScale(vehicle, target) <= 0f;
                        continue;
                    }
                    isSustainedPush = true;
                    body.ActivePushingTicks = 24;
                    body.CollisionLoadBoost = Mathf.Max(body.CollisionLoadBoost, 0.72f);
                    res = VehicleCollisionPhysics.ResolveSustainedPush(vehicle, p, target, pushNormal, applyDamage: true, simultaneousHitCount: ScratchCollisionTargets.Count);
                }
                else
                {
                    res = VehicleCollisionPhysics.ResolveImpact(vehicle, p, target, body.Velocity, pushNormal, applyDamage: true, simultaneousHitCount: ScratchCollisionTargets.Count);
                    float impactSurge = Mathf.Clamp(0.42f + (1f - res.SpeedRetainedFactor) * 0.72f, 0.42f, 0.85f);
                    body.CollisionLoadBoost = Mathf.Max(body.CollisionLoadBoost, impactSurge);
                    body.ActivePushingTicks = Mathf.Max(body.ActivePushingTicks, 18);
                }

                VehicleVfxAndAudio.PlayObstacleImpactSound(vehicle, target, curSpdAbs, res.TargetDestroyed, isSustainedPush);

                body.CollisionImpactCount++;
                body.TotalDamageDealt += res.TargetDamage;
                body.TotalSelfDamageTaken += res.VehicleSelfDamage;
                RefreshFullSpeedCharge(body);
                if (res.TargetDestroyed)
                {
                    body.BreachedObstacleCount++;
                }

                if (res.CanPassThrough)
                {
                    body.ForwardSpeed *= res.SpeedRetainedFactor;
                    body.LateralSpeed *= res.SpeedRetainedFactor;
                    Vector2 rightSync = new Vector2(forward.y, -forward.x);
                    body.Velocity = forward * body.ForwardSpeed + rightSync * body.LateralSpeed;
                    float kick = Mathf.Clamp(0.06f + res.HeightCoupling * 0.34f, 0.06f, 0.48f);
                    ApplyImpulse(vehicle, pushNormal, kick);
                    SpawnDust(vehicle, new Vector2(tPos3.x, tPos3.z), Mathf.Lerp(1.0f, 2.6f, res.HeightCoupling));
                }
                else
                {
                    // If a tall passable obstacle (e.g. 0.88m ancient pipe hit by wheeled car) stopped us in Avoid Mode,
                    // remember it so clicking again smoothly crushes/clears it!
                    if (!allowAllDestructibles && target.def != null && target.def.destroyable)
                    {
                        body.LastBlockedThingIds.Add(target.thingIDNumber);
                    }
                    blockedBySurvivingTall = true;
                    protectedWall |= body.Damage.BuildingScale(vehicle, target) <= 0f;
                    if (res.ReboundSpeed > maxReboundSpd)
                    {
                        maxReboundSpd = res.ReboundSpeed;
                        bestReboundNormal = pushNormal;
                    }
                    SpawnDust(vehicle, new Vector2(tPos3.x, tPos3.z), 2.5f);
                }
            }
        }

        private static void CheckOrderCompletion(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            if (!body.HasActiveOrder)
            {
                if (body.BrakingToHalt &&
                    Mathf.Abs(body.ForwardSpeed) <= 0.04f &&
                    Mathf.Abs(body.LateralSpeed) <= 0.04f &&
                    Mathf.Abs(body.YawRateDeg) <= 0.5f)
                {
                    body.BrakingToHalt = false;
                    body.ForwardSpeed = 0f;
                    body.LateralSpeed = 0f;
                    body.Velocity = Vector2.zero;
                    body.DriftPhase = ArrivalDriftPhase.None;
                    body.DriftFlickTicks = 0;
                    body.YawRateDeg = 0f;
                    if (body.MoveOwner == VehicleMoveOwner.Physics)
                    {
                        body.MoveOwner = VehicleMoveOwner.None;
                    }
                    // Continuous driving has no VF path nodes. Count the cells crossed during a manual stop.
                    float wear = body.HandbrakeCells * vehicle.VehicleDef.properties.brakeDamagePerNode;
                    body.HandbrakeCells = -1;
                    if (wear > 0f && VehicleMod.settings.main.useHandBrakes)
                    {
                        foreach (VehicleComponent wheel in vehicle.statHandler.components)
                        {
                            if (wheel.props.tags?.Contains("Wheel") != true) continue;
                            var damage = new DamageInfo(DamageDefOf.Scratch, wear);
                            wheel.TakeDamage(vehicle, ref damage, ignoreArmor: true);
                        }
                    }
                    NotifyMoving(vehicle, body, false);
                }
                return;
            }

            float distFinal = Vector2.Distance(body.Pos, body.CurrentLeg.DestPos);

            if (body.CurrentLeg.PivotInPlace && body.QueuedLegs.Count > 0 &&
                (Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg)) > 2f ||
                 Mathf.Abs(body.YawRateDeg) > 10f)) return;

            if (body.ParkingGear != 0)
            {
                float error = Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg));
                if (error > 2f || body.Velocity.sqrMagnitude > 0.01f) return;
                if (distFinal > 1.55f) { OrderBrakeStop(vehicle); return; }
                if (body.QueuedLegs.Count == 0) { CompleteArrival(vehicle, body); return; }
            }
            if (body.QueuedLegs.Count > 0)
            {
                bool gearChangeCusp = body.CurrentLeg.ForceReverse != body.QueuedLegs[0].ForceReverse;
                float handoffDist = gearChangeCusp || body.ParkingGear != 0 ? 1.55f : HandoffDistance(body.Profile);
                float curSpeed = body.Velocity.magnitude;
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out Vector2 cuspFwd);
                float cuspDirSign = (body.CurrentLeg.ForceReverse || body.Reversing) ? -1f : 1f;
                bool passedCusp = gearChangeCusp &&
                                  distFinal <= 1.65f &&
                                  Vector2.Dot(body.CurrentLeg.DestPos - body.Pos, cuspFwd * cuspDirSign) < 0f &&
                                  curSpeed <= 0.78f;
                bool cuspSlowEnough = !gearChangeCusp || curSpeed <= 0.75f || distFinal <= 0.65f;
                if ((distFinal <= handoffDist && cuspSlowEnough) || passedCusp)
                {
                    VehicleNavLeg nextLeg = body.QueuedLegs[0];
                    body.QueuedLegs.RemoveAt(0);
                    bool turn = body.Profile.DriveType == VehicleDriveType.Wheeled && !gearChangeCusp &&
                                !body.CurrentLeg.FullSpeedArrival && !nextLeg.FullSpeedArrival && !nextLeg.ForceReverse &&
                                Vector2.Dot(cuspFwd, (nextLeg.DestPos - body.CurrentLeg.DestPos).normalized) < 0.866f;
                    if (ActivateLeg(vehicle, body, nextLeg))
                        body.EnteringQueuedTurn = turn;
                }
                return;
            }

            // Final leg in FullSpeedArrival mode (Mode 3): blast straight past target at full throttle for ~3.8 cells
            // (resetting distance on every new collision!), then smoothly brake to a halt once clear!
            if (body.CurrentLeg.FullSpeedArrival)
            {
                Vector2 toTarget = body.CurrentLeg.DestPos - body.Pos;
                VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out Vector2 fwd);
                float moveSign = body.CurrentLeg.ForceReverse ? -1f : 1f;
                float aheadDot = Vector2.Dot(toTarget, fwd * moveSign);
                if (!body.PassedFullSpeedTarget && (distFinal < 1.35f || (aheadDot < -0.5f && distFinal < 4.5f)))
                {
                    body.PassedFullSpeedTarget = true;
                    body.FullSpeedPostPassDist = 0f;
                    body.PostPassTicks = 0;
                }
                if (body.PassedFullSpeedTarget)
                {
                    body.PostPassTicks++;
                    body.FullSpeedPostPassDist += Vector2.Distance(body.Pos, body.PrevPos);
                    if (body.FullSpeedPostPassDist >= 6.5f || body.PostPassTicks >= 220)
                    {
                        OrderBrakeStop(vehicle);
                    }
                }
                return;
            }

            // Final leg StopAtPose
            float speedAbs = body.Velocity.magnitude;
            Vector2 toDest = body.CurrentLeg.DestPos - body.Pos;
            VehicleOBBCollision.ComputeObbAxes(body.HeadingDeg, out _, out Vector2 curFwd);
            float moveDirSign = (body.CurrentLeg.ForceReverse || body.Reversing) ? -1f : 1f;
            bool slightlyPassedDest = distFinal <= 1.45f && Vector2.Dot(toDest, curFwd * moveDirSign) < 0f;

            // Never complete mid-drift; let the physical handbrake slide come to a natural slow-down first!
            if (body.DriftPhase != ArrivalDriftPhase.None)
            {
                return;
            }

            float finalHeadingErrAbs = body.CurrentLeg.HasDestHeading
                ? Mathf.Abs(Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg))
                : 0f;

            if (body.Profile.DriveType == VehicleDriveType.Tracked)
            {
                // Generous position tolerance after physical drift (<= 2.8c) or normal stop (<= 0.90c) -> ZERO micro-shuffling!
                bool settledDrift = body.CompletedArrivalDrift && speedAbs <= 0.65f;
                if (!body.AligningFinalHeading && ((distFinal <= 0.90f && speedAbs <= 0.48f) || (slightlyPassedDest && speedAbs <= 0.48f) || settledDrift))
                {
                    // Accept small residual heading deviation (<= 6.5 deg) cleanly so smooth small-angle roll-ins NEVER stop-and-twitch!
                    // Large-angle approaches (> 6.5 deg, e.g. 90-180 deg) still cleanly pivot in place onto DestHeadingDeg.
                    if (body.CurrentLeg.HasDestHeading && finalHeadingErrAbs > 6.5f)
                    {
                        body.AligningFinalHeading = true;
                        body.ForwardSpeed = 0f;
                        body.LateralSpeed = 0f;
                        body.Velocity = Vector2.zero;
                        return;
                    }
                    CompleteArrival(vehicle, body);
                    return;
                }

                if (body.AligningFinalHeading)
                {
                    if (finalHeadingErrAbs <= 2.0f && Mathf.Abs(body.YawRateDeg) <= 10f)
                    {
                        body.HeadingDeg = body.CurrentLeg.DestHeadingDeg;
                        body.YawRateDeg = 0f;
                        CompleteArrival(vehicle, body);
                    }
                }
            }
            else
            {
                float along = Vector2.Dot(toDest, curFwd) * (body.CurrentLeg.ForceReverse ? -1f : 1f);
                float arriveTol = along < distFinal * Mathf.Cos(80f * Mathf.Deg2Rad) ? 1.55f : 1.05f;
                bool settledDrift = body.CompletedArrivalDrift && speedAbs <= 0.65f;
                if ((distFinal <= arriveTol && speedAbs <= 0.50f) || (slightlyPassedDest && speedAbs <= 0.50f) || settledDrift)
                {
                    if (!body.CurrentLeg.AllowCollision && !settledDrift && finalHeadingErrAbs > 30f)
                    {
                        // Symmetric three-point turn. Equal outer arcs cancel the middle arc's displacement.
                        float half = finalHeadingErrAbs * 0.5f;
                        float split = Mathf.Asin(Mathf.Sin(half * Mathf.Deg2Rad) * 0.5f) * Mathf.Rad2Deg;
                        body.FirstTurnEnd = half + split;
                        body.LastTurnStart = half - split;
                        body.ParkingGear = Vector2.Dot(toDest, curFwd) >= 0f ? 1 : -1;
                        body.BackoffTicks = 0;
                        // Allow for the full steering arc plus braking and gear changes.
                        float arcLength = finalHeadingErrAbs * Mathf.Deg2Rad * body.Profile.MinTurnRadius;
                        int driveTicks = Mathf.CeilToInt(arcLength / (BaseParkingSpeed * FixedDt));
                        body.TrafficDeadline = Find.TickManager.TicksGame + Mathf.Clamp(driveTicks + 360, 600, 1800);
                        return;
                    }
                    CompleteArrival(vehicle, body);
                }
            }
        }

        private static void CompleteArrival(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            bool wasVfJob = body.FromVfGotoJob;
            body.ResetTransientNavigationState(clearBlockedAndHistory: false);
            body.ForwardSpeed = 0f;
            body.LateralSpeed = 0f;
            body.Velocity = Vector2.zero;
            body.YawRateDeg = 0f;

            SyncDiscreteVehicleState(vehicle, body);
            NotifyMoving(vehicle, body, false);

            if (wasVfJob && vehicle.vehiclePather != null && DelegatePatherArrived != null)
            {
                internalStopDeadGuard = true;
                try
                {
                    DelegatePatherArrived(vehicle.vehiclePather);
                }
                finally
                {
                    internalStopDeadGuard = false;
                }
            }
        }

        private static void StepSuspensionSpring(VehiclePhysicsBody body, float dt)
        {
            const float stiffness = 62f;
            const float damping = 11.0f;
            Vector2 acc = -stiffness * body.SuspensionOffset - damping * body.SuspensionVel;
            body.SuspensionVel += acc * dt;
            body.SuspensionOffset += body.SuspensionVel * dt;
            if (body.SuspensionOffset.sqrMagnitude > 0.25f)
            {
                body.SuspensionOffset = body.SuspensionOffset.normalized * 0.5f;
            }
            if (body.SuspensionOffset.sqrMagnitude < 0.000004f && body.SuspensionVel.sqrMagnitude < 0.00004f)
            {
                body.SuspensionOffset = Vector2.zero;
                body.SuspensionVel = Vector2.zero;
            }
        }

        internal static void SyncDiscreteVehicleState(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            Map map = vehicle.Map;
            if (map == null) return;

            Rot8 nearestRot8 = Rot8.FromAngle(body.HeadingDeg);
            IntVec3 cell = new IntVec3(Mathf.FloorToInt(body.Pos.x), 0, Mathf.FloorToInt(body.Pos.y));
            // Position registers the old rotation first, then FullRotation registers the new one.
            if (vehicle.Position == cell && vehicle.FullRotation == nearestRot8) return;
            // Reserve the extra cell on either side for even sizes, including VF reverse rotation.
            IntVec2 size = vehicle.def.size;
            Rot4 next = nearestRot8.IsValid ? (Rot4)nearestRot8 : vehicle.Rotation;
            bool horizontal = vehicle.Rotation.IsHorizontal || next.IsHorizontal;
            bool vertical = !vehicle.Rotation.IsHorizontal || !next.IsHorizontal;
            int marginX = Math.Max(horizontal ? size.z : 0, vertical ? size.x : 0) / 2;
            int marginZ = Math.Max(horizontal ? size.x : 0, vertical ? size.z : 0) / 2;
            cell.x = Mathf.Clamp(cell.x, marginX, map.Size.x - 1 - marginX);
            cell.z = Mathf.Clamp(cell.z, marginZ, map.Size.z - 1 - marginZ);

            if (vehicle.Position != cell)
            {
                CellRect oldRect = GenAdj.OccupiedRect(vehicle);
                vehicle.Position = cell;
                if (vehicle.vehiclePather != null)
                {
                    vehicle.vehiclePather.nextCell = cell;
                }
                CellRect newRect = GenAdj.OccupiedRect(vehicle);
                foreach (IntVec3 c in new CellRectOverlap(oldRect, newRect))
                {
                    if (c.InBounds(map))
                    {
                        map.pathing.RecalculatePerceivedPathCostAt(c);
                    }
                }
            }

            if (nearestRot8.IsValid && vehicle.FullRotation != nearestRot8)
            {
                vehicle.FullRotation = nearestRot8;
            }
        }

        /// <summary>
        /// Refreshes Full-Speed post-pass throttle distance whenever a new physical impact occurs,
        /// keeping full overdrive power active for several cells past EVERY consecutive collision!
        /// </summary>
        internal static void RefreshFullSpeedCharge(VehiclePhysicsBody body)
        {
            if (body != null && body.HasActiveOrder && body.CurrentLeg.FullSpeedArrival)
            {
                body.FullSpeedPostPassDist = 0f;
                body.PostPassTicks = 0;
            }
        }

        private static void SpawnDust(VehiclePawn vehicle, Vector2 worldPos, float size)
        {
            if (vehicle?.Map == null) return;
            Vector3 loc = new Vector3(worldPos.x, 0f, worldPos.y);
            if (!loc.ToIntVec3().InBounds(vehicle.Map)) return;
            Vector2 away = Bodies.TryGetValue(vehicle, out VehiclePhysicsBody b) && b.Initialized
                ? (worldPos - b.Pos)
                : Rand.InsideUnitCircle;
            int puffs = size >= 2.0f ? 4 : (size >= 1.3f ? 3 : 2);
            VfxPrimitives.EmitImpactDustBurst(vehicle.Map, loc, away, size * 0.85f, VfxPalette.StoneDebris, puffs);
        }

        // ==================== ENGINE POWER & LOAD-SCALED FUEL CONSUMPTION ====================

        private static bool UpdateStationaryEnginePower(VehiclePawn vehicle, VehiclePhysicsBody body)
        {
            bool engineRunning = vehicle != null && vehicle.Spawned && vehicle.Drafted && vehicle.CanMoveFinal && !body.BoggedInDeepWater &&
                                 (vehicle.CompFueledTravel == null || !vehicle.CompFueledTravel.EmptyTank);
            float targetPower = engineRunning ? 0.12f : 0.0f;
            body.EnginePowerOutput = Mathf.MoveTowards(body.EnginePowerOutput, targetPower, 0.04f);
            bool isElectric = vehicle?.CompFueledTravel?.Props?.electricPowered == true;
            body.FuelBurnMultiplier = engineRunning
                ? (isElectric ? 0.04f : Mathf.Max(0.12f, body.EnginePowerOutput))
                : 0.0f;
            return engineRunning;
        }

        private static bool UpdateMovingEnginePower(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            float throttle,
            float brake,
            bool overdrive,
            float totalDragMult,
            float realLongAccel,
            float currentMaxSpd)
        {
            bool engineRunning = vehicle != null && vehicle.Spawned && vehicle.Drafted && vehicle.CanMoveFinal && !body.BoggedInDeepWater &&
                                 (vehicle.CompFueledTravel == null || !vehicle.CompFueledTravel.EmptyTank);
            if (!engineRunning)
            {
                body.EnginePowerOutput = 0f;
                body.FuelBurnMultiplier = 0f;
                return false;
            }

            float speedAbs = Mathf.Abs(body.ForwardSpeed);
            float speedFrac = Mathf.Clamp01(speedAbs / Mathf.Max(1f, currentMaxSpd));
            float throttleMag = Mathf.Abs(throttle);
            float turnLoad = (Mathf.Abs(body.YawRateDeg) / Mathf.Max(20f, p.MaxYawRateDeg)) *
                             (p.DriveType == VehicleDriveType.Tracked ? 0.42f : 0.20f);
            float pushLoad = Mathf.Max(body.ActivePushingTicks > 0 ? 0.55f : 0f, body.CollisionLoadBoost);

            float targetPower;
            if (brake > 0.20f && throttleMag < 0.05f && body.ActivePushingTicks <= 0 && body.CollisionLoadBoost < 0.05f)
            {
                // Braking / coasting drops engine back to near-idle!
                targetPower = 0.14f + turnLoad * 0.25f;
            }
            else
            {
                // Real mechanical power demand:
                // 1) Actual acceleration work: high during launch/climb, drops to ~0 once at steady cruise speed!
                float accelAlongThrottle = throttleMag > 0.05f ? Mathf.Max(0f, Mathf.Sign(throttle) * realLongAccel) : 0f;
                float actualAccelFrac = Mathf.Clamp01(accelAlongThrottle / Mathf.Max(0.8f, p.MaxAccel));
                // Also account for throttle headroom below target speed (e.g. climbing mud where speed is stuck below max)
                float speedDeficit = Mathf.Clamp01((currentMaxSpd - speedAbs) / Mathf.Max(1.0f, currentMaxSpd));
                float accelWork = throttleMag * Mathf.Max(actualAccelFrac * 0.72f, speedDeficit * 0.58f) * (overdrive ? 1.25f : 1.0f);

                // 2) Steady-state cruise load to overcome rolling + aerodynamic + terrain resistance:
                //    Paved road (drag ~0.65): ~0.34 -> total ~46% cruise
                //    Soil/grass (drag ~1.00): ~0.46 -> total ~58% cruise
                //    Deep mud/snow/water (drag ~2.0+): ~0.72..0.88 -> total ~84..100% heavy off-road
                float dragFactor = Mathf.Clamp(0.28f + totalDragMult * 0.20f, 0.30f, 0.90f);
                float cruiseLoad = speedFrac * dragFactor;

                // 3) Overdrive (Alt full-speed) & sustained collision/bulldoze surge
                float overdriveBonus = overdrive && throttleMag > 0.5f ? 0.26f : 0f;
                float pushingFloor = pushLoad > 0.25f ? (0.68f + pushLoad) : 0f;

                targetPower = Mathf.Max(0.12f + accelWork + cruiseLoad + turnLoad + overdriveBonus + pushLoad * 0.72f, pushingFloor);
            }

            targetPower = Mathf.Clamp(targetPower, 0.12f, 1.65f);
            // Fast spool-up under throttle/collision shock, natural spool-down once settled at cruising speed
            float spoolRate = targetPower > body.EnginePowerOutput ? 0.20f : 0.08f;
            body.EnginePowerOutput = Mathf.Lerp(body.EnginePowerOutput, targetPower, spoolRate);

            bool isElectric = vehicle.CompFueledTravel?.Props?.electricPowered == true;
            if (isElectric && body.EnginePowerOutput <= 0.16f)
            {
                body.FuelBurnMultiplier = 0.04f; // Electric vehicles draw minimal standby power at idle
            }
            else
            {
                // Specific fuel consumption curve: efficient at steady road cruise (~0.45-0.65x), steeper under full acceleration/overdrive/pushing
                float pwr = body.EnginePowerOutput;
                body.FuelBurnMultiplier = Mathf.Clamp(pwr <= 1.0f ? pwr : 1.0f + (pwr - 1.0f) * 1.18f, 0.04f, 1.85f);
            }
            return true;
        }

        private static void Fuel_ShouldConsumeNow_Postfix(CompFueledTravel __instance, ref bool __result)
        {
            if (__result || !Enabled || __instance == null || __instance.EmptyTank)
            {
                return;
            }
            VehiclePawn vehicle = __instance.Vehicle;
            if (vehicle == null || !vehicle.Spawned || !vehicle.Drafted || !vehicle.CanMoveFinal || !SupportsPhysics(vehicle))
            {
                return;
            }
            if (Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) && body.BoggedInDeepWater)
            {
                return; // Engine is flooded/stalled in deep water -> zero fuel burn!
            }
            // Engine is running (drafted & operable) -> consume idle/load fuel continuously!
            __result = true;
        }

        private static void Fuel_ConsumptionRatePerTick_Postfix(CompFueledTravel __instance, ref float __result)
        {
            if (!Enabled || __instance == null)
            {
                return;
            }
            VehiclePawn vehicle = __instance.Vehicle;
            if (vehicle == null || !vehicle.Spawned || !SupportsPhysics(vehicle))
            {
                return;
            }
            if (!Bodies.TryGetValue(vehicle, out VehiclePhysicsBody body) || !body.Initialized)
            {
                return;
            }

            if (body.BoggedInDeepWater)
            {
                __result = 0f;
                return;
            }
            float mult = body.FuelBurnMultiplier;
            if (mult <= 0.0001f && (!vehicle.Drafted || !vehicle.CanMoveFinal))
            {
                __result = 0f;
                return;
            }
            __result = __instance.ConsumptionRatePerTickRaw * Mathf.Clamp(mult, 0.04f, 1.85f);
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
                        if (vp.Destroyed || !vp.Spawned || vp.Flying) continue;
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
            float effTop = prof.MaxSpeed * terrainMult * (body?.SpeedLimit ?? 1f);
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
            __result = __result.NullOrEmpty() ? line : (__result + "\n" + line);
        }
    }
}
