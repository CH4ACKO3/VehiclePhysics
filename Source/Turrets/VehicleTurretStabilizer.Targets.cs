using System.Collections.Generic;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class Bootstrap
    {
        private static TurretStabilizerState GetState(VehicleTurret turret)
        {
            return States.GetOrCreateValue(turret);
        }

        /// <summary>
        /// Sets a non-firing "Aim Only" target (cell or moving Thing) triggered by right-clicking a turret Gizmo.
        /// Keeps the turret continuously stabilized &amp; tracking that spot/target without shooting, and automatically
        /// yields whenever auto-fire or a manual left-click fire order acquires a real firing target!
        /// </summary>
        public static void SetManualAimOnly(VehicleTurret turret, LocalTargetInfo target)
        {
            if (turret == null || turret.vehicle == null || !target.IsValid)
            {
                return;
            }
            VehicleAreaDestruction.ClearQueue(turret);
            ClearTargetWithoutMemory(turret);
            TurretStabilizerState state = GetState(turret);
            int curTick = Find.TickManager?.TicksGame ?? 0;
            state.ManualAimOnlyActive = true;
            state.ManualAimTargetInfo = target;
            state.HasLastTargetPos = true;
            state.LastTargetWorldPos = target.HasThing && target.Thing != null && !target.Thing.Destroyed
                ? target.Thing.DrawPos
                : target.CenterVector3;
            state.LastAimTick = curTick;
            state.LastTargetRecordTick = curTick;
            SyncHullCache(turret, state, turret.vehicle);
        }

        internal static bool TurretsActive(VehiclePawn vehicle)
        {
            if (vehicle.CompVehicleTurrets?.Turrets is not { } turrets) return false;
            bool active = false;
            foreach (var t in turrets)
            {
                var state = GetState(t);
                float angle = t.TurretRotation;
                active |= !Mathf.Approximately(state.LastRelayAngle, angle) ||
                    state.LastRelayAim != state.ManualAimOnlyActive ||
                    (state.ManualAimOnlyActive && state.LastRelayPoint != state.LastTargetWorldPos);
                state.LastRelayAngle = angle;
                state.LastRelayAim = state.ManualAimOnlyActive;
                state.LastRelayPoint = state.LastTargetWorldPos;
            }
            return active;
        }

        internal static List<Thing> RemoteTargets(VehicleTurret turret, bool create = false)
        {
            var state = GetState(turret);
            if (create) state.RemoteTargets ??= new List<Thing>();
            return state.RemoteTargets;
        }

        internal static void RemoteAim(VehicleTurret turret, Vector3 point)
        {
            var state = GetState(turret);
            state.ManualAimOnlyActive = true;
            state.ManualAimTargetInfo = point.ToIntVec3();
            state.LastTargetWorldPos = point;
        }

        public static void ClearManualAimOnly(VehicleTurret turret)
        {
            if (turret == null) return;
            TurretStabilizerState state = GetState(turret);
            state.ManualAimOnlyActive = false;
            state.ManualAimTargetInfo = LocalTargetInfo.Invalid;
        }

        public static void ClearMemorizedTarget(VehicleTurret turret)
        {
            if (turret == null) return;
            TurretStabilizerState state = GetState(turret);
            state.HasMemorizedTarget = false;
            state.MemorizedTarget = LocalTargetInfo.Invalid;
            state.MemorizedWasArcBlocked = false;
            state.LastActiveTargetInfo = LocalTargetInfo.Invalid;
        }

        internal static void ForgetQueuedTarget(VehicleTurret turret, Thing removed = null)
        {
            var target = GetState(turret).MemorizedTarget.Thing;
            if (target != null && (removed != null ? target == removed : VehicleAreaDestruction.IsQueuedTarget(turret, target)))
                ClearMemorizedTarget(turret);
        }

        public static void ClearTargetWithoutMemory(VehicleTurret turret)
        {
            if (turret == null) return;
            TurretStabilizerState state = GetState(turret);
            ClearMemorizedTarget(turret);
            state.SuppressMemoryCapture = true;
            try
            {
                if (turret.targetInfo.IsValid)
                {
                    turret.SetTarget(LocalTargetInfo.Invalid);
                }
            }
            finally
            {
                state.SuppressMemoryCapture = false;
            }
        }

        public static bool TryGetMemorizedTargetPoint(VehicleTurret turret, out Vector3 worldPos)
        {
            worldPos = Vector3.zero;
            if (turret == null || turret.TurretDisabled || turret.targetInfo.IsValid)
            {
                return false;
            }
            TurretStabilizerState state = GetState(turret);
            if (!state.HasMemorizedTarget || !state.MemorizedWasArcBlocked || !state.MemorizedTarget.IsValid)
            {
                return false;
            }
            return IsTargetStillViableForMemory(turret, state.MemorizedTarget, out worldPos);
        }

        private static bool IsReloadingOrCoolingDown(VehicleTurret turret)
        {
            if (turret == null) return false;
            return turret.OnCooldown || RefReloadTicks(turret) > 0;
        }

        private static bool IsTargetStillViableForMemory(VehicleTurret turret, LocalTargetInfo target, out Vector3 worldPos)
        {
            worldPos = Vector3.zero;
            if (turret?.vehicle == null || !turret.vehicle.Spawned || turret.vehicle.Map == null || !target.IsValid)
            {
                return false;
            }
            Map map = turret.vehicle.Map;
            if (target.HasThing)
            {
                Thing th = target.Thing;
                if (th == null || th.Destroyed || !th.Spawned || !VehicleMapBridge.OnMap(th, map))
                {
                    return false;
                }
                if (VehicleAreaDestruction.IsQueuedTarget(turret, th) &&
                    !VehicleAreaDestruction.IsTargetAliveAndValid(map, turret.vehicle, th)) return false;
                if (th is Pawn p && (p.Dead || p.Downed))
                {
                    return false;
                }
                if (th.Position.Fogged(th.Map) || MultiplayerOrders.LostSight(turret.vehicle, th))
                {
                    return false;
                }
                worldPos = th.DrawPos;
            }
            else
            {
                if (!target.Cell.InBounds(map) || target.Cell.Fogged(map))
                {
                    return false;
                }
                worldPos = target.CenterVector3;
            }

            float maxMemoryRange = turret.MaxRange > 1f ? turret.MaxRange * 1.35f : 65f;
            float distSq = (worldPos - turret.TurretLocation).MagnitudeHorizontalSquared();
            return distSq <= maxMemoryRange * maxMemoryRange;
        }

        private static float ClampAngleToArc(float angleDeg, float minDeg, float maxDeg, out bool inArc)
        {
            float a = angleDeg.ClampAngle();
            float lo = minDeg.ClampAngle();
            float hi = maxDeg.ClampAngle();
            float arcSpan = (hi - lo).ClampAngle();
            if (arcSpan <= 0.01f || arcSpan >= 359.99f)
            {
                inArc = true;
                return a;
            }
            float rel = (a - lo).ClampAngle();
            if (rel <= arcSpan)
            {
                inArc = true;
                return a;
            }
            inArc = false;
            float distLo = 360f - rel;
            float distHi = rel - arcSpan;
            return distLo <= distHi ? lo : hi;
        }

        private static void TryMemorizeDroppedTarget(VehicleTurret turret, TurretStabilizerState state, LocalTargetInfo droppedTarget)
        {
            if (state.SuppressMemoryCapture || state.ManualAimOnlyActive || !droppedTarget.IsValid)
            {
                return;
            }
            if (turret.TurretDisabled || turret.ComponentDisabled || !turret.IsTargetable)
            {
                return;
            }
            if (!IsTargetStillViableForMemory(turret, droppedTarget, out Vector3 worldPos))
            {
                if (state.HasMemorizedTarget && state.MemorizedTarget == droppedTarget)
                    ClearMemorizedTarget(turret);
                return;
            }
            // Memorize whenever a restricted-arc or child turret loses its target purely because it exited the firing arc!
            bool hasArcLimit = turret.angleRestricted != Vector2.zero || turret.attachedTo != null;
            if (hasArcLimit && !turret.AngleBetween(worldPos))
            {
                state.HasMemorizedTarget = true;
                state.MemorizedTarget = droppedTarget;
                state.MemorizedWasArcBlocked = true;
                state.MemorizedLostTick = Find.TickManager?.TicksGame ?? 0;
                state.HasLastTargetPos = true;
                state.LastTargetWorldPos = worldPos;
                state.LastAimTick = state.MemorizedLostTick;
            }
        }

        public static bool CanAimEvenWithoutAmmo(VehicleTurret turret)
        {
            if (turret?.vehicle == null || !turret.vehicle.Spawned)
            {
                return false;
            }
            if (!turret.IsTargetable || turret.ComponentDisabled)
            {
                return false;
            }
            if (!turret.TurretDisabled)
            {
                return true;
            }
            // Allow manual / coaxial aiming when out of ammo as long as the turret isn't broken and the vehicle is crewed (or unmanned/autonomous)
            if (!turret.HasAmmo && !VehicleCrewEffects.Blocked(turret))
            {
                return (turret.vehicle.AllPawnsAboard != null && turret.vehicle.AllPawnsAboard.Count > 0) ||
                       turret.vehicle.handlers.NullOrEmpty();
            }
            return false;
        }

        public static bool TryGetManualAimPoint(VehicleTurret turret, out Vector3 worldPos)
        {
            worldPos = Vector3.zero;
            if (!CanAimEvenWithoutAmmo(turret) || turret.targetInfo.IsValid)
            {
                return false;
            }
            TurretStabilizerState state = GetState(turret);
            if (!state.ManualAimOnlyActive || !state.ManualAimTargetInfo.IsValid)
            {
                return false;
            }
            if (state.ManualAimTargetInfo.HasThing)
            {
                Thing th = state.ManualAimTargetInfo.Thing;
                if (th != null && !th.Destroyed && th.Spawned && VehicleMapBridge.OnMap(th, turret.vehicle.Map) &&
                    !MultiplayerOrders.LostSight(turret.vehicle, th))
                {
                    worldPos = th.DrawPos;
                    return true;
                }
                worldPos = state.LastTargetWorldPos;
                return state.HasLastTargetPos;
            }
            if (turret.vehicle.Map == null || !state.ManualAimTargetInfo.Cell.InBounds(turret.vehicle.Map))
            {
                return false;
            }
            worldPos = MultiplayerOrders.Replica ? state.LastTargetWorldPos : state.ManualAimTargetInfo.CenterVector3;
            return true;
        }

        private static bool StabilizerEnabled => SmoothVehicleMod.Settings.enableTurretStabilizer;

        private static bool IsActivelyAiming(VehicleTurret turret)
        {
            if (turret == null || !turret.IsTargetable)
            {
                return false;
            }
            if (TurretTargeter.Turret == turret)
            {
                return true;
            }
            return turret.targetInfo.IsValid && !turret.TurretDisabled;
        }

        private static bool IsDeployRotating(VehicleTurret turret)
        {
            var comp = turret.vehicle?.CompVehicleTurrets;
            return comp != null && comp.Deploying;
        }

        internal static float GetContinuousHullHeading(VehiclePawn vehicle)
        {
            if (vehicle == null) return 0f;
            return TryGetContinuousHullHeading(vehicle, out float yaw) ? yaw : vehicle.FullRotation.AsAngle;
        }

        internal static bool TryGetContinuousHullHeading(VehiclePawn vehicle, out float yaw)
        {
            if (VehiclePhysicsEngine.TryGetContinuousPose(vehicle, out _, out yaw, out _)) return true;
            if (MultiplayerOrders.Active || !vehicle.Spawned || VehicleHeadingEngine.UsesExternalPose(vehicle)) return false;
            HullHeadingState hs = VehicleHeadingEngine.GetState(vehicle);
            if (!hs.Initialized || hs.ActiveMode == HullRenderMode.Fixed) return false;
            yaw = hs.VisualHeadingSnapshot;
            return true;
        }

        private static void SyncHullCache(VehicleTurret turret, TurretStabilizerState state, VehiclePawn vehicle)
        {
            state.LastHullAngle = GetContinuousHullHeading(vehicle);
            state.HullInitialized = true;
            RefParentRotCached(turret) = ((Thing)vehicle).Rotation;
            RefParentAngleCached(turret) = vehicle.Angle;
        }
    }
}
