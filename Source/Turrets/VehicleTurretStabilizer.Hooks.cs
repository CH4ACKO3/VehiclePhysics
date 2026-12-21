using System;
using System.Collections;
using System.Collections.Generic;
using SmashTools;
using SmashTools.Rendering;
using UnityEngine;
using Vehicles;
using Vehicles.Rendering;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class Bootstrap
    {
        internal static void ResetTurretBearings(VehiclePawn vehicle)
        {
            // FPS Bridge already turned the mounts. Rebase on the next read, including child turrets.
            if (vehicle.CompVehicleTurrets?.Turrets is not { } turrets) return;
            foreach (var turret in turrets)
                if (turret != null && States.TryGetValue(turret, out var state))
                    state.HullInitialized = state.ParentInitialized = false;
        }

        private static void PostPostLoadInit_Postfix(VehicleTurret __instance)
        {
            if (__instance?.vehicle == null)
            {
                return;
            }
            TurretStabilizerState state = GetState(__instance);
            SyncHullCache(__instance, state, __instance.vehicle);
            if (__instance.attachedTo != null)
            {
                state.LastParentTurretAngle = __instance.attachedTo.TurretRotation;
                state.ParentInitialized = true;
            }
        }

        private static bool CommandCooldown_HaltTurret_Prefix(Command_Turret __instance)
        {
            if (MultiplayerOrders.LocalInput && __instance?.turret is { } t)
            {
                int index = MultiplayerOrders.Index(t);
                if (!VehicleAreaDestruction.InBeginTargeting && index >= 0)
                    MultiplayerOrders.Halt(t.vehicle, index);
                return !MultiplayerOrders.HostAuthoritative;
            }
            if (__instance?.turret == null) return true;
            if (!VehicleAreaDestruction.InBeginTargeting)
            {
                VehicleAreaDestruction.ClearQueue(__instance.turret);
            }
            ClearManualAimOnly(__instance.turret);
            ClearMemorizedTarget(__instance.turret);
            GetState(__instance.turret).SuppressMemoryCapture = true;
            return true;
        }

        private static void CommandCooldown_HaltTurret_Postfix(Command_Turret __instance)
        {
            if (!MultiplayerOrders.LocalInput && __instance?.turret != null)
            {
                GetState(__instance.turret).SuppressMemoryCapture = false;
            }
        }

        private static void CheckTargetInvalid_Prefix(VehicleTurret __instance, out LocalTargetInfo __state)
        {
            __state = __instance != null ? __instance.targetInfo : LocalTargetInfo.Invalid;
        }

        private static void CheckTargetInvalid_Postfix(VehicleTurret __instance, LocalTargetInfo __state)
        {
            if (!StabilizerEnabled || __instance?.vehicle == null || !__state.IsValid || __instance.targetInfo.IsValid)
            {
                return;
            }
            TurretStabilizerState state = GetState(__instance);
            state.LastActiveTargetInfo = LocalTargetInfo.Invalid;
            state.LastAutoPreScanTick = -9999; // Trigger immediate next-target pre-scan even while reloading!
            TryMemorizeDroppedTarget(__instance, state, __state);
        }

        private static void SetTarget_Prefix(VehicleTurret __instance, LocalTargetInfo target)
        {
            if (!StabilizerEnabled || __instance?.vehicle == null || MultiplayerOrders.Interface)
            {
                return;
            }
            TurretStabilizerState state = GetState(__instance);
            if (!target.IsValid && __instance.targetInfo.IsValid)
            {
                TryMemorizeDroppedTarget(__instance, state, __instance.targetInfo);
                state.LastActiveTargetInfo = LocalTargetInfo.Invalid;
            }
        }

        private static void SetTarget_Postfix(VehicleTurret __instance, LocalTargetInfo target)
        {
            if (!StabilizerEnabled || __instance?.vehicle == null || MultiplayerOrders.Interface)
            {
                return;
            }
            TurretStabilizerState state = GetState(__instance);
            state.SuppressMemoryCapture = false;
            SyncHullCache(__instance, state, __instance.vehicle);
            if (target.IsValid && __instance.IsTargetable && !__instance.TurretDisabled)
            {
                // Any real firing target (manual left-click or auto-fire enemy acquisition) overrides non-firing Aim Only!
                state.ManualAimOnlyActive = false;
                state.ManualAimTargetInfo = LocalTargetInfo.Invalid;
                state.LastActiveTargetInfo = target;
                state.HasMemorizedTarget = true;
                state.MemorizedTarget = target;
                state.MemorizedWasArcBlocked = false;
                state.HasLastTargetPos = true;
                state.LastTargetWorldPos = target.HasThing && target.Thing != null && !target.Thing.Destroyed
                    ? target.Thing.DrawPos
                    : target.CenterVector3;
                state.LastAimTick = Find.TickManager?.TicksGame ?? 0;
                state.LastTargetRecordTick = state.LastAimTick;
                __instance.AlignToTargetRestricted();
            }
        }

        // Exact float TurretLocation -> target position for both Thing and Cell targets
        private static bool AlignToTargetRestricted_Prefix(VehicleTurret __instance)
        {
            if (!StabilizerEnabled || !__instance.targetInfo.IsValid || __instance.vehicle == null)
            {
                return true;
            }
            Vector3 targetPos;
            if (__instance.targetInfo.HasThing)
            {
                Thing th = __instance.targetInfo.Thing;
                if (th == null || th.Destroyed || !th.Spawned)
                {
                    return true;
                }
                targetPos = th.DrawPos;
            }
            else
            {
                targetPos = __instance.targetInfo.CenterVector3;
            }
            float angle = __instance.TurretLocation.AngleToPoint(targetPos);
            if (__instance.attachedTo != null)
            {
                angle -= __instance.attachedTo.TurretRotation;
            }
            __instance.TurretRotationTargeted = angle.ClampAngle();
            return false;
        }

        private static bool TurretRotationTick_Prefix(VehicleTurret __instance, ref bool __result)
        {
            if (VehicleCrewEffects.Blocked(__instance))
            {
                __result = __instance.targetInfo.IsValid || __instance.TurretRotationTargeted != __instance.Transform.rotation;
                return false;
            }
            if (!StabilizerEnabled || __instance.vehicle == null || __instance.ComponentDisabled || !__instance.IsTargetable)
            {
                return true;
            }

            if (!TrySyncRotationLock(__instance)) return true;

            if (__instance.targetInfo.IsValid && !__instance.TurretDisabled)
            {
                __instance.AlignToTargetRestricted();
            }

            float maxStep = __instance.def.rotationSpeed > 0.05f ? __instance.def.rotationSpeed : 1.5f;
            float targetAngle = __instance.TurretRotationTargeted;
            if (!float.IsNaN(targetAngle))
            {
                float curRot = __instance.Transform.rotation;
                float delta = Mathf.DeltaAngle(curRot, targetAngle);
                float absDelta = Mathf.Abs(delta);

                // Replace VF's instant 1-tick autoSnapTargeting teleport with smooth physical turret slewing
                // (many modded turrets set autoSnapTargeting=true intending auto-targeting!)
                if (__instance.def.autoSnapTargeting)
                {
                    if (absDelta <= maxStep + 0.05f)
                    {
                        __instance.TurretRotation = targetAngle;
                        RefTicksRotating(__instance) = 0;
                        __result = __instance.TargetLocked;
                        return false;
                    }
                    __instance.TurretRotation = Mathf.MoveTowardsAngle(curRot, targetAngle, maxStep).ClampAngle();
                    __result = true;
                    return false;
                }

                if (__instance.targetInfo.IsValid && !__instance.TurretDisabled && __instance.TargetLocked)
                {
                    if (absDelta <= maxStep + 0.05f)
                    {
                        __instance.TurretRotation = targetAngle;
                    }
                    else
                    {
                        // Keep smoothly slewing strictly bounded by physical turret rotationSpeed!
                        __instance.TurretRotation = Mathf.MoveTowardsAngle(curRot, targetAngle, maxStep).ClampAngle();
                    }
                    if (__instance.def.rotationDelta > 0f && absDelta > 0.1f)
                    {
                        ref int ticks = ref RefTicksRotating(__instance);
                        if (ticks <= 0)
                        {
                            ticks = 1;
                        }
                    }
                    __result = true;
                    return false;
                }

                if (__instance.def.rotationDelta > 0f && absDelta > 0.1f)
                {
                    ref int ticks = ref RefTicksRotating(__instance);
                    if (ticks <= 0)
                    {
                        ticks = 1;
                    }
                }
            }
            return true;
        }

        private static void TurretRotationTick_Postfix(VehicleTurret __instance, ref bool __result)
        {
            if (!StabilizerEnabled || __instance.vehicle == null)
            {
                return;
            }
            if (__instance.key == "pivotGun")
            {
                SyncHullCache(__instance, GetState(__instance), __instance.vehicle);
            }
            if (!__result && __instance.IsTargetable && __instance.targetInfo.IsValid && !__instance.TurretDisabled)
            {
                __result = true;
            }
        }

        private static void RotationAligned_Postfix(VehicleTurret __instance, ref bool __result)
        {
            if (!StabilizerEnabled || __result)
            {
                return;
            }
            float target = __instance.TurretRotationTargeted;
            if (float.IsNaN(target))
            {
                return;
            }
            if (Mathf.Abs(Mathf.DeltaAngle(__instance.Transform.rotation, target)) <= 0.25f)
            {
                __result = true;
            }
        }

        private static void TurretTargeterTick_Prefix(VehicleTurret __instance, out float __state)
        {
            __state = __instance != null ? __instance.Transform.rotation : float.NaN;
            if (!StabilizerEnabled || __instance.vehicle == null || !__instance.IsTargetable || !__instance.targetInfo.IsValid || __instance.TurretDisabled)
            {
                return;
            }
            if (!__instance.TargetLocked && __instance.RotationAligned)
            {
                float target = __instance.TurretRotationTargeted;
                float maxStep = __instance.def.rotationSpeed > 0.05f ? __instance.def.rotationSpeed : 1.5f;
                if (!float.IsNaN(target) && Mathf.Abs(Mathf.DeltaAngle(__instance.Transform.rotation, target)) <= maxStep)
                {
                    __instance.Transform.rotation = target.ClampAngle();
                }
            }
        }

        private static void TurretTargeterTick_Postfix(VehicleTurret __instance, float __state)
        {
            if (!StabilizerEnabled || __instance.vehicle == null || !__instance.IsTargetable || !__instance.targetInfo.IsValid || __instance.TurretDisabled)
            {
                return;
            }
            // Enforce physical turret rotationSpeed limit on ANY TurretTargeterTick angle change (autoSnapTargeting or not)
            if (!float.IsNaN(__state))
            {
                float maxStep = __instance.def.rotationSpeed > 0.05f ? __instance.def.rotationSpeed : 1.5f;
                float jumped = Mathf.Abs(Mathf.DeltaAngle(__state, __instance.Transform.rotation));
                if (jumped > maxStep + 0.05f)
                {
                    __instance.Transform.rotation = Mathf.MoveTowardsAngle(__state, __instance.Transform.rotation, maxStep).ClampAngle();
                }
            }
            if (__instance.PrefireTickCount > 0 && !__instance.targetInfo.HasThing)
            {
                __instance.AlignToTargetRestricted();
            }
        }

        private static bool AngleBetween_Prefix(VehicleTurret __instance, Vector3 position, ref bool __result)
        {
            if (!StabilizerEnabled || __instance.angleRestricted == Vector2.zero || __instance.attachedTo != null || __instance.vehicle == null)
            {
                return true;
            }
            if (VehicleHeadingEngine.UsesExternalPose(__instance.vehicle))
            {
                return true;
            }

            float baseAngle = GetContinuousHullHeading(__instance.vehicle);
            float minAngle = (__instance.angleRestricted.x + baseAngle).ClampAngle();
            float maxAngle = (__instance.angleRestricted.y + baseAngle).ClampAngle();
            float targetAngle = Vector3Utility.AngleFlat(position - __instance.TurretLocation);
            float arcSpan = (maxAngle - minAngle).ClampAngle();
            if (arcSpan <= 0.01f || arcSpan >= 359.99f)
            {
                __result = true;
                return false;
            }
            float relTarget = (targetAngle - minAngle).ClampAngle();
            __result = relTarget <= arcSpan;
            return false;
        }

        private static void FireTurret_Prefix(VehicleTurret __instance)
        {
            if (__instance?.vehicle == null)
            {
                return;
            }

            // Record exact fired world position & tick so post-fire stabilizer holds aim on that spot until auto-center delay expires!
            TurretStabilizerState state = GetState(__instance);
            int curTick = Find.TickManager?.TicksGame ?? 0;
            state.LastAimTick = curTick;
            if (__instance.targetInfo.IsValid)
            {
                state.HasLastTargetPos = true;
                state.LastTargetWorldPos = __instance.targetInfo.HasThing && __instance.targetInfo.Thing != null && !__instance.targetInfo.Thing.Destroyed
                    ? __instance.targetInfo.Thing.DrawPos
                    : __instance.targetInfo.CenterVector3;
                state.LastTargetRecordTick = curTick;
            }

            if (StabilizerEnabled && __instance.IsTargetable && __instance.targetInfo.IsValid && !__instance.TurretDisabled)
            {
                __instance.UpdateRotationLock();
                __instance.AlignToTargetRestricted();
                float targetAngle = __instance.TurretRotationTargeted;
                if (!float.IsNaN(targetAngle))
                {
                    float maxBurstStep = Mathf.Min(__instance.def.rotationSpeed > 0.05f ? __instance.def.rotationSpeed : 1.0f, 1.0f);
                    float absDelta = Mathf.Abs(Mathf.DeltaAngle(__instance.Transform.rotation, targetAngle));
                    if (absDelta > 0.0001f && absDelta <= maxBurstStep)
                    {
                        __instance.TurretRotation = targetAngle;
                    }
                    else if (absDelta > maxBurstStep && __instance.TargetLocked)
                    {
                        __instance.TurretRotation = Mathf.MoveTowardsAngle(__instance.Transform.rotation, targetAngle, maxBurstStep).ClampAngle();
                    }
                }
            }

            // Always trigger hull recoil impulse & muzzle blast dust (works both stationary AND while moving at full speed!)
            VehicleVfxAndAudio.OnTurretFired(__instance);
        }

        private static void FireTurret_Postfix(VehicleTurret __instance)
        {
            if (__instance?.vehicle != null)
            {
                VehicleVfxAndAudio.OnTurretFireFallbackFlash(__instance);
            }
        }

        private static bool InitTurretMotes_Prefix(VehicleTurret __instance, Vector3 loc)
        {
            if (__instance?.vehicle == null || !SmoothVehicleMod.Settings.enableWindDustAndExhaust || !SmoothVehicleMod.Settings.replaceVanillaMuzzleFlash)
            {
                return true;
            }

            // Emit our high-detail procedural supersonic GPU muzzle flash at VF's EXACT barrel tip `loc`!
            VehicleVfxAndAudio.OnExactTurretMuzzleFlash(__instance, loc);

            // Suppress VF / RimThunder's flat cartoon muzzle-flash motes cleanly (preserve any spent brass casings if present)
            var motes = __instance.def?.motes;
            if (motes == null || motes.Count == 0)
            {
                return false;
            }
            for (int i = 0; i < motes.Count; i++)
            {
                string dn = motes[i]?.moteDef?.defName;
                if (dn != null &&
                    (dn.IndexOf("Casing", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Brass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     dn.IndexOf("Eject", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return true;
                }
            }
            return false;
        }

        private static void DynamicDrawPhaseAt_Prefix(VehicleTurret __instance, DrawPhase phase, ref TransformData transformData, bool forceDraw)
        {
            if (!StabilizerEnabled || phase != DrawPhase.Draw || __instance.NoGraphic || __instance.vehicle == null)
            {
                return;
            }
            if (DelegateParallelPreRenderRecursive == null)
            {
                return;
            }
            PreRenderResults cached = RefResults(__instance);
            if (!cached.valid)
            {
                DelegateParallelPreRenderRecursive(__instance, ref transformData, __instance.TurretRotation, 0f, forceDraw);
            }
        }

        private static void StabilizeRenderAngles(VehicleTurret turret, ref TransformData transformData, ref float rotation, ref float parentRotation)
        {
            if (!StabilizerEnabled)
            {
                return;
            }
            VehiclePawn vehicle = turret.vehicle;
            if (vehicle == null || Mathf.Abs(transformData.rotation) <= 0.0001f)
            {
                return;
            }
            if (VehicleHeadingEngine.UsesExternalPose(vehicle))
            {
                return;
            }
            // UpdateRotationLock_Prefix & TurretRotation_Getter_Prefix always keep stabilized turrets in continuous
            // world-space bearing (both idle AND aiming), so consistently cancel transformData.rotation to prevent
            // sudden ±transformData.rotation render snaps when auto-targeting acquires or drops a target!
            rotation -= transformData.rotation;
            if (turret.attachedTo != null)
            {
                parentRotation -= transformData.rotation;
            }
        }

        private static void ParallelPreRenderResults_Prefix(VehicleTurret __instance, ref TransformData transformData, ref float rotation, ref float parentRotation)
        {
            StabilizeRenderAngles(__instance, ref transformData, ref rotation, ref parentRotation);
        }

        private static void AddSubGraphicParallelPreRenderResults_Prefix(VehicleTurret __instance, ref TransformData transformData, ref float rotation, ref float parentRotation)
        {
            StabilizeRenderAngles(__instance, ref transformData, ref rotation, ref parentRotation);
        }

        private static void CompVehicleTurrets_PostExposeData_Prefix(CompVehicleTurrets __instance, out List<object> __state)
        {
            __state = null;
            if (Scribe.mode != LoadSaveMode.Saving || __instance == null || FieldTurretQueue == null)
            {
                return;
            }
            if (FieldTurretQueue.GetValue(__instance) is IList list && list.Count > 0)
            {
                __state = new List<object>(list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    __state.Add(list[i]);
                }
                list.Clear();
            }
        }

        private static void CompVehicleTurrets_PostExposeData_Postfix(CompVehicleTurrets __instance, List<object> __state)
        {
            if (__state == null || __instance == null || FieldTurretQueue == null)
            {
                return;
            }
            if (FieldTurretQueue.GetValue(__instance) is IList list)
            {
                for (int i = 0; i < __state.Count; i++)
                {
                    list.Add(__state[i]);
                }
            }
        }
    }
}
