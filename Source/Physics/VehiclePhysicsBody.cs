using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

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
        internal readonly IntVec3 Cell => new(Mathf.FloorToInt(DestPos.x), 0, Mathf.FloorToInt(DestPos.y));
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
        public float SpeedOverride;
        internal SpeedZones Zones;
        public float RemoteLimit;
        public float SpeedLimit => SpeedOverride > 0f ? SpeedOverride :
            RemoteDefault > 0f ? RemoteDefault : SmoothVehicleMod.Settings.defaultSpeed;
        public bool DraggingSpeedLimit;
        public float SpeedPreview;

        // Active navigation & multi-leg waypoint queue
        public bool HasActiveOrder;
        public bool RampTrip;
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
        public int LastMuzzleBlastTick = -9999;
        public int RecoilThrottleDipTicks;
        public float TrackStampDistAccum;
        public float LeftTrackOdometer;
        public float RightTrackOdometer;
        public bool FromVfGotoJob;
        public readonly VehicleRoute Route = new();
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
        internal MultiplayerOrders.Input Driver;
#if NETFRAMEWORK
        private float RemoteDefault => 0f;
        internal bool RemoteQueue => false;
        internal bool RemoteRouteTruncated => false;
#else
        internal float RemoteDefault;
        internal bool RemoteQueue, RemoteRouteTruncated;
        internal float NextRelay;
#endif
        internal MultiplayerOrders.Motion LoadedMotion;
        internal int RouteSerial;
        internal int[] RouteCells;
        internal Dictionary<int, bool> DraftedBeforeBoarding;
        internal bool DraftOnExit;
        public readonly Dictionary<int, int> DisembarkGraceUntilTick = new(8);
        public readonly HashSet<int> LastBlockedThingIds = new();
        public readonly HashSet<int> OverrideCrushThingIds = new();

        public void ResetTransientNavigationState(bool clearBlockedAndHistory = false)
        {
            DropPlan();
            MoveOwner = VehicleMoveOwner.None;
            HasActiveOrder = false;
            RampTrip = false;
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
            Route.Clear();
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
            // Overrun pulses store future ticks to extend the cooldown.
            foreach (var hit in RecentHitThingTicks)
                if (curTick - hit.Value > 120) RecentHitThingTicks.Remove(hit.Key);
        }

        // Cached stat profile (refreshed periodically)
        public VehiclePhysicsProfile Profile;
        public int ProfileCacheTick = -9999;
        public (int id, int tick, float mass)[] CargoWeights = Array.Empty<(int, int, float)>();
        public int LastTickSimulated = -1;
        public int LastCollisionCheckTick = -9999;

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
}
