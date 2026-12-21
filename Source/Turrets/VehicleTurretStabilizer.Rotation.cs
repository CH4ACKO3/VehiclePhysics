using System;
using SmashTools;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class Bootstrap
    {
        // 1. True continuous-hull-mounted turret control:
        //    - Idle / not aiming: turret ring stays mechanically locked to the smooth continuous hull heading
        //      (zero 45/90-degree snaps when VF's discrete Rot8 changes!).
        //    - Aiming / post-shot hold: dual-axis gyro counter-rotates smoothly against continuous hull yaw
        //      so world-space aim remains dead steady while the servo tracks the target!
        private static bool TurretRotation_Getter_Prefix(VehicleTurret __instance, ref float __result)
        {
            if (!StabilizerEnabled || __instance?.vehicle == null)
            {
                return true;
            }
            // Fixed / unmanned root turrets: mount smoothly to the continuous hull base instead of discrete Rot8
            if (!__instance.IsTargetable && __instance.attachedTo == null)
            {
                if (VehicleHeadingEngine.UsesExternalPose(__instance.vehicle))
                {
                    return true;
                }
                __result = (__instance.defaultAngleRotated + GetContinuousHullHeading(__instance.vehicle)).ClampAngle();
                return false;
            }
            return true;
        }

        internal static void SyncTurretsToContinuousHullMainThread(VehiclePawn vehicle)
        {
            if (!StabilizerEnabled || vehicle?.CompVehicleTurrets?.Turrets == null || MultiplayerOrders.Replica || (!MultiplayerOrders.Active && DrivingCompatibility.FpsOwns(vehicle)))
            {
                return;
            }
            if (Find.TickManager != null && Find.TickManager.Paused)
            {
                return;
            }
            var turrets = vehicle.CompVehicleTurrets.Turrets;
            for (int i = 0; i < turrets.Count; i++)
            {
                VehicleTurret t = turrets[i];
                if (t != null && t.IsTargetable && TrySyncRotationLock(t))
                {
                    StepTurretAutoCenter(t);
                }
            }
        }

        private static void StepTurretAutoCenter(VehicleTurret turret)
        {
            var cfg = SmoothVehicleMod.Settings;
            if (turret?.vehicle == null || !turret.vehicle.Spawned)
            {
                return;
            }
            if (!turret.IsTargetable || turret.ComponentDisabled || IsDeployRotating(turret))
            {
                return;
            }
            if (turret.TurretDisabled && !CanAimEvenWithoutAmmo(turret))
            {
                return;
            }
            int curTick = Find.TickManager?.TicksGame ?? 0;
            TurretStabilizerState state = GetState(turret);
            int tickDelta = state.LastAutoCenterTick >= 0 ? curTick - state.LastAutoCenterTick : 0;
            state.LastAutoCenterTick = curTick;

            if (IsActivelyAiming(turret) || VehicleHeadingEngine.UsesExternalPose(turret.vehicle))
            {
                return;
            }
            if (tickDelta <= 0)
            {
                return;
            }
            // Clamp per-frame catch-up ticks so state transitions never jump 10 ticks of turret slew in 1 frame
            tickDelta = Math.Min(tickDelta, 3);

            // Priority 0: Memorized firing target that temporarily exited this turret's firing arc
            // (e.g. coaxial/roof/hull MG when main turret or hull rotates away):
            // Keep slewing as far as physically possible toward the target, and auto-resume firing the instant it re-enters arc!
            if (state.HasMemorizedTarget && state.MemorizedWasArcBlocked)
            {
                const int maxMemoryTicks = 2400; // 40 seconds
                if (curTick - state.MemorizedLostTick > maxMemoryTicks ||
                    !IsTargetStillViableForMemory(turret, state.MemorizedTarget, out Vector3 memPos))
                {
                    ClearMemorizedTarget(turret);
                }
                else
                {
                    state.LastTargetWorldPos = memPos;
                    state.HasLastTargetPos = true;
                    state.LastAimTick = curTick;

                    float dist = (memPos - turret.TurretLocation).MagnitudeHorizontal();
                    float maxR = turret.MaxRange > 1f ? turret.MaxRange : 60f;
                    float minR = Mathf.Max(0f, turret.MinRange);
                    if (dist >= minR && dist <= maxR && turret.AngleBetween(memPos))
                    {
                        LocalTargetInfo restore = state.MemorizedTarget;
                        state.MemorizedWasArcBlocked = false;
                        turret.SetTarget(restore);
                        return;
                    }

                    // Still outside arc: slew all the way to the closest physical traverse stop toward the memorized target!
                    SlewTurretTowardWorldPos(turret, memPos, tickDelta);
                    return;
                }
            }

            // Priority 0.35: Area Destruction queue — pick next queued target requiring minimum turret traverse angle
            if (VehicleAreaDestruction.TickTurretQueue(turret, curTick))
            {
                return;
            }

            // Priority 0.5: Improved Auto-Fire — if current target was killed/lost while reloading or on cooldown,
            // immediately scan & pre-aim the next hostile enemy without waiting for reload to finish!
            if (TryPreAcquireNextAutoTarget(turret, state, curTick))
            {
                return;
            }

            // Priority 0.7: Keep parent turret stabilized & slewed whenever a coaxial or restricted attached child weapon is still firing/aiming,
            // even if the main gun itself still has ammo and isn't currently shooting!
            if (turret.attachedTo == null && !state.ManualAimOnlyActive &&
                HasActiveAttachedRestrictedOrCoaxialChild(turret, curTick, out bool shouldSlewCoaxial, out Vector3 coaxialTargetPos))
            {
                state.LastAimTick = curTick;
                if (shouldSlewCoaxial)
                {
                    state.LastTargetWorldPos = coaxialTargetPos;
                    state.HasLastTargetPos = true;
                    SlewTurretTowardWorldPos(turret, coaxialTargetPos, tickDelta);
                }
                return;
            }

            // Priority 0.75: Out-of-ammo parent turret assists its coaxial/child weapons!
            // If this main turret has no ammo left, slew it automatically to bring an attached child MG onto its memorized target (or auto-target enemy).
            if (!turret.HasAmmo && turret.attachedTo == null && !state.ManualAimOnlyActive &&
                TrySlewParentForCoaxialChild(turret, state, curTick, tickDelta))
            {
                return;
            }

            // Priority 1: Player right-click "Aim Only" (tracks cell or moving Thing smoothly without firing;
            // auto-overridden as soon as auto-fire or manual fire sets a real turret.targetInfo!).
            if (state.ManualAimOnlyActive)
            {
                if (state.ManualAimTargetInfo.HasThing)
                {
                    Thing th = state.ManualAimTargetInfo.Thing;
                    if (th != null && !th.Destroyed && th.Spawned && VehicleMapBridge.OnMap(th, turret.vehicle.Map))
                    {
                        var sight = MultiplayerOrders.Tracking(turret.vehicle, th);
                        if (sight == MultiplayerOrders.Visibility.Hidden)
                            state.ManualAimTargetInfo = state.LastTargetWorldPos.ToIntVec3();
                        else if (sight == MultiplayerOrders.Visibility.Visible) state.LastTargetWorldPos = th.DrawPos;
                        state.HasLastTargetPos = true;
                        state.LastAimTick = curTick;
                    }
                    else
                    {
                        // Tracked thing gone -> hand off cleanly to post-aim hold window then auto-center
                        state.ManualAimOnlyActive = false;
                        state.ManualAimTargetInfo = LocalTargetInfo.Invalid;
                    }
                }
                else if (state.ManualAimTargetInfo.IsValid)
                {
                    state.LastTargetWorldPos = state.ManualAimTargetInfo.CenterVector3;
                    state.HasLastTargetPos = true;
                    state.LastAimTick = curTick;
                }

                if (state.ManualAimOnlyActive && state.HasLastTargetPos)
                {
                    SlewTurretTowardWorldPos(turret, state.LastTargetWorldPos, tickDelta);
                    return;
                }
            }

            if (!cfg.enableTurretAutoCenter)
            {
                return;
            }

            // Do NOT start counting the post-fire idle auto-center timer until reload & shot cooldown have finished!
            if (state.HasLastTargetPos && IsReloadingOrCoolingDown(turret))
            {
                state.LastAimTick = curTick;
            }

            int delayTicks = Mathf.Max(cfg.postShotHoldTicks, Mathf.RoundToInt(cfg.turretAutoCenterDelaySec * 60f));
            if (curTick - state.LastAimTick < delayTicks)
            {
                // Priority 2: During reload/cooldown & post-reload hold window (no new target yet), keep tracking the last aimed world position!
                if (state.HasLastTargetPos)
                {
                    SlewTurretTowardWorldPos(turret, state.LastTargetWorldPos, tickDelta);
                }
                return;
            }
            if (cfg.turretAutoCenterRequireNoHostiles && HasHostileInRange(turret, state, curTick))
            {
                return;
            }
            // Only auto-center while the vehicle is actually driving/moving; parked vehicles keep holding their last aimed sector!
            if (!IsVehicleMovingForAutoCenter(turret.vehicle))
            {
                return;
            }
            state.HasLastTargetPos = false;

            float restAngle = turret.attachedTo == null
                ? (GetContinuousHullHeading(turret.vehicle) + turret.defaultAngleRotated).ClampAngle()
                : turret.defaultAngleRotated.ClampAngle();

            float curAngle = turret.Transform.rotation;
            float diff = Mathf.DeltaAngle(curAngle, restAngle);
            if (Mathf.Abs(diff) <= 0.08f)
            {
                if (Mathf.Abs(diff) > 0.0001f)
                {
                    turret.Transform.rotation = restAngle;
                    turret.TurretRotationTargeted = restAngle;
                }
                return;
            }

            float degPerTick = Mathf.Max(turret.def.rotationSpeed * 0.65f, 0.35f);
            float maxStep = degPerTick * Mathf.Min(tickDelta, 3);
            float nextAngle = Mathf.MoveTowardsAngle(curAngle, restAngle, maxStep).ClampAngle();
            turret.Transform.rotation = nextAngle;
            turret.TurretRotationTargeted = nextAngle;
        }

        private static bool IsVehicleMovingForAutoCenter(VehiclePawn vehicle)
        {
            if (vehicle == null || !vehicle.Spawned) return false;
            if (VehiclePhysicsEngine.TryGetVelocity(vehicle, out _, out Vector2 vel))
            {
                return vel.sqrMagnitude > 0.09f || VehiclePhysicsEngine.IsPhysicsMoving(vehicle);
            }
            return vehicle.vehiclePather != null && vehicle.vehiclePather.Moving;
        }

        private static void SlewTurretTowardWorldPos(VehicleTurret turret, Vector3 worldPos, int tickDelta)
        {
            float desired = turret.TurretLocation.AngleToPoint(worldPos).ClampAngle();
            if (turret.attachedTo != null)
            {
                desired = (desired - turret.attachedTo.TurretRotation).ClampAngle();
                if (turret.angleRestricted != Vector2.zero)
                {
                    desired = ClampAngleToArc(desired, turret.angleRestricted.x, turret.angleRestricted.y, out _);
                }
            }
            else if (turret.angleRestricted != Vector2.zero)
            {
                float hull = GetContinuousHullHeading(turret.vehicle);
                float minWorld = (hull + turret.angleRestricted.x).ClampAngle();
                float maxWorld = (hull + turret.angleRestricted.y).ClampAngle();
                desired = ClampAngleToArc(desired, minWorld, maxWorld, out _);
            }
            float degPerTick = Mathf.Max(turret.def.rotationSpeed * 1.15f, 0.85f);
            float step = degPerTick * Mathf.Min(tickDelta, 3);
            float next = Mathf.MoveTowardsAngle(turret.Transform.rotation, desired, step).ClampAngle();
            turret.Transform.rotation = next;
            turret.TurretRotationTargeted = next;
        }

        private static bool TrySyncRotationLock(VehicleTurret turret)
        {
            if (turret.vehicle?.CurJobDef?.defName != "ParkVehicle")
            {
                turret.UpdateRotationLock();
                return true;
            }

            // Automatic Parking skips our low-priority prefix while it owns this turret.
            var state = GetState(turret);
            state.RotationLockHandled = false;
            turret.UpdateRotationLock();
            if (state.RotationLockHandled) return true;

            state.HullInitialized = state.ParentInitialized = false;
            state.LastAutoCenterTick = -1;
            return false;
        }

        private static bool UpdateRotationLock_Prefix(VehicleTurret __instance)
        {
            if (MultiplayerOrders.Interface || MultiplayerOrders.Replica) return false;
            if (!StabilizerEnabled)
            {
                return true;
            }

            VehiclePawn vehicle = __instance.vehicle;
            if (vehicle == null)
            {
                return false;
            }
            if (VehicleHeadingEngine.UsesExternalPose(vehicle))
            {
                return true;
            }

            TurretStabilizerState state = GetState(__instance);
            state.RotationLockHandled = true;
            float curHullAngle = GetContinuousHullHeading(vehicle);
            bool aiming = IsActivelyAiming(__instance);
            int curTick = Find.TickManager?.TicksGame ?? 0;
            if (aiming)
            {
                state.LastAimTick = curTick;
                if (__instance.targetInfo.IsValid)
                {
                    // Auto-fire or manual fire target immediately overrides non-firing ManualAimOnly!
                    state.ManualAimOnlyActive = false;
                    state.ManualAimTargetInfo = LocalTargetInfo.Invalid;
                    state.LastActiveTargetInfo = __instance.targetInfo;
                    state.HasMemorizedTarget = true;
                    state.MemorizedTarget = __instance.targetInfo;
                    state.MemorizedWasArcBlocked = false;
                    state.HasLastTargetPos = true;
                    state.LastTargetWorldPos = __instance.targetInfo.HasThing && __instance.targetInfo.Thing != null && !__instance.targetInfo.Thing.Destroyed
                        ? __instance.targetInfo.Thing.DrawPos
                        : __instance.targetInfo.CenterVector3;
                    state.LastTargetRecordTick = curTick;
                }
            }
            else
            {
                if (state.LastActiveTargetInfo.IsValid && !__instance.targetInfo.IsValid)
                {
                    LocalTargetInfo dropped = state.LastActiveTargetInfo;
                    state.LastActiveTargetInfo = LocalTargetInfo.Invalid;
                    TryMemorizeDroppedTarget(__instance, state, dropped);
                }
                // Keep post-fire timer paused while turret is actively reloading / cooling down!
                if (state.HasLastTargetPos && IsReloadingOrCoolingDown(__instance))
                {
                    state.LastAimTick = curTick;
                }
            }
            bool childEngaging = __instance.attachedTo == null &&
                HasActiveAttachedRestrictedOrCoaxialChild(__instance, curTick, out _, out _);
            if (childEngaging)
            {
                state.LastAimTick = curTick;
            }
            int holdWindow = Mathf.Max(
                SmoothVehicleMod.Settings.postShotHoldTicks,
                SmoothVehicleMod.Settings.enableTurretAutoCenter
                    ? Mathf.RoundToInt(SmoothVehicleMod.Settings.turretAutoCenterDelaySec * 60f)
                    : SmoothVehicleMod.Settings.postShotHoldTicks);
            bool holdWorldBearing = aiming || state.ManualAimOnlyActive || childEngaging || (state.HasMemorizedTarget && state.MemorizedWasArcBlocked) || (state.HasLastTargetPos && curTick - state.LastAimTick < holdWindow);

            if (!state.HullInitialized)
            {
                SyncHullCache(__instance, state, vehicle);
            }
            else
            {
                float hullDelta = Mathf.DeltaAngle(state.LastHullAngle, curHullAngle);
                if (!holdWorldBearing && !IsDeployRotating(__instance) && __instance.attachedTo == null)
                {
                    if (Mathf.Abs(hullDelta) > 0.0001f)
                    {
                        // Mechanically coupled to the smooth continuous hull base
                        float nextRot = (__instance.Transform.rotation + hullDelta).ClampAngle();
                        __instance.Transform.rotation = nextRot;
                        __instance.TurretRotationTargeted = nextRot;
                    }
                }
                else if (holdWorldBearing && __instance.attachedTo == null && __instance.angleRestricted != Vector2.zero)
                {
                    // Clamp restricted-arc turrets smoothly against the continuous hull's physical traverse stops
                    float minWorld = (curHullAngle + __instance.angleRestricted.x).ClampAngle();
                    float maxWorld = (curHullAngle + __instance.angleRestricted.y).ClampAngle();
                    float clamped = ClampAngleToArc(__instance.Transform.rotation, minWorld, maxWorld, out bool inArc);
                    if (!inArc)
                    {
                        __instance.Transform.rotation = clamped;
                    }
                }
                SyncHullCache(__instance, state, vehicle);
            }

            // Stabilize child turrets (e.g. RimThunder roof/turret MGs) in world space while aiming or holding memorized target
            if (__instance.attachedTo != null)
            {
                float curParentAngle = __instance.attachedTo.TurretRotation;
                if (!state.ParentInitialized)
                {
                    state.LastParentTurretAngle = curParentAngle;
                    state.ParentInitialized = true;
                }
                else
                {
                    float parentDelta = Mathf.DeltaAngle(state.LastParentTurretAngle, curParentAngle);
                    bool childHold = aiming || state.ManualAimOnlyActive || (state.HasMemorizedTarget && state.MemorizedWasArcBlocked) || (state.HasLastTargetPos && curTick - state.LastAimTick < holdWindow);
                    if (childHold && Mathf.Abs(parentDelta) > 0.0001f)
                    {
                        float nextChild = (__instance.Transform.rotation - parentDelta).ClampAngle();
                        if (__instance.angleRestricted != Vector2.zero)
                        {
                            nextChild = ClampAngleToArc(nextChild, __instance.angleRestricted.x, __instance.angleRestricted.y, out _);
                        }
                        __instance.Transform.rotation = nextChild;
                        ref float curTarget = ref RefRotationTargeted(__instance);
                        if (!float.IsNaN(curTarget))
                        {
                            float nextTarget = (curTarget - parentDelta).ClampAngle();
                            if (__instance.angleRestricted != Vector2.zero)
                            {
                                nextTarget = ClampAngleToArc(nextTarget, __instance.angleRestricted.x, __instance.angleRestricted.y, out _);
                            }
                            curTarget = nextTarget;
                        }
                    }
                    state.LastParentTurretAngle = curParentAngle;
                }
            }

            return false;
        }
    }
}
