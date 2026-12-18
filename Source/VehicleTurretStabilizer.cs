using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using SmashTools;
using SmashTools.Rendering;
using UnityEngine;
using Vehicles;
using Vehicles.Rendering;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    [StaticConstructorOnStartup]
    public static class Bootstrap
    {
        private const string HarmonyId = "CH4AcKO3.ModpackCompat.VehicleTurretStabilizer";

        private sealed class TurretStabilizerState
        {
            public bool RotationLockHandled;
            public bool HullInitialized;
            public float LastHullAngle;
            public bool ParentInitialized;
            public float LastParentTurretAngle;
            public int LastAimTick = -9999;
            public int LastHostileCheckTick = -9999;
            public bool CachedHostileInRange;
            public int LastAutoCenterTick = -1;
            public bool HasLastTargetPos;
            public Vector3 LastTargetWorldPos;
            public int LastTargetRecordTick = -9999;
            public bool ManualAimOnlyActive;
            public LocalTargetInfo ManualAimTargetInfo = LocalTargetInfo.Invalid;

            // Target memory for restricted-arc / secondary turrets (e.g. hull/roof MGs whose target temporarily exits arc)
            public LocalTargetInfo LastActiveTargetInfo = LocalTargetInfo.Invalid;
            public bool HasMemorizedTarget;
            public LocalTargetInfo MemorizedTarget = LocalTargetInfo.Invalid;
            public bool MemorizedWasArcBlocked;
            public int MemorizedLostTick = -9999;
            public bool SuppressMemoryCapture;
            public int LastAutoPreScanTick = -9999;
        }

        private delegate void ParallelPreRenderRecursiveDelegate(
            VehicleTurret instance,
            ref TransformData transformData,
            float rotation,
            float parentRotation,
            bool forceDraw);

        // ConditionalWeakTable is thread-safe and does not retain references to destroyed turrets.
        private static readonly ConditionalWeakTable<VehicleTurret, TurretStabilizerState> States = new();

        // Zero-reflection fast field refs & delegates for hot paths (no boxing, no GC allocations)
        private static readonly AccessTools.FieldRef<VehicleTurret, Rot4> RefParentRotCached =
            AccessTools.FieldRefAccess<VehicleTurret, Rot4>("parentRotCached");
        private static readonly AccessTools.FieldRef<VehicleTurret, float> RefParentAngleCached =
            AccessTools.FieldRefAccess<VehicleTurret, float>("parentAngleCached");
        private static readonly AccessTools.FieldRef<VehicleTurret, float> RefRotationTargeted =
            AccessTools.FieldRefAccess<VehicleTurret, float>("rotationTargeted");
        private static readonly AccessTools.FieldRef<VehicleTurret, int> RefTicksRotating =
            AccessTools.FieldRefAccess<VehicleTurret, int>("ticksRotating");
        private static readonly AccessTools.FieldRef<VehicleTurret, int> RefReloadTicks =
            AccessTools.FieldRefAccess<VehicleTurret, int>("reloadTicks");
        private static readonly AccessTools.FieldRef<VehicleTurret, PreRenderResults> RefResults =
            AccessTools.FieldRefAccess<VehicleTurret, PreRenderResults>("results");
        private static readonly FieldInfo FieldTurretQueue =
            AccessTools.Field(typeof(CompVehicleTurrets), "turretQueue");

        private static ParallelPreRenderRecursiveDelegate DelegateParallelPreRenderRecursive;
        private static AccessTools.FieldRef<object, LocalTargetInfo> refShiftVecReportTarget;

        static Bootstrap()
        {
            try
            {
                VehicleHeadingEngine.InitOptionalIntegrations();
                EnsureCeVehicleTurretBridge();

                MethodInfo mRecursive = AccessTools.Method(typeof(VehicleTurret), "ParallelPreRenderResultsRecursive",
                    new[] { typeof(TransformData).MakeByRefType(), typeof(float), typeof(float), typeof(bool) });
                if (mRecursive != null)
                {
                    DelegateParallelPreRenderRecursive =
                        AccessTools.MethodDelegate<ParallelPreRenderRecursiveDelegate>(mRecursive);
                }

                var harmony = new Harmony(HarmonyId);

                ApplyCeEnemyLeadTrackingPatches(harmony);
                CeVehicleArmorBridge.ApplyPatchIfNeeded(harmony);

                SmoothHullRenderer.ApplyPatches(harmony);
                VehicleTrackMarkRenderer.ApplyPatches(harmony);
                VehicleDustPlumeRenderer.ApplyPatches(harmony);
                VehicleAcousticBridge.ApplyPatches(harmony);
                VehiclePhysicsEngine.ApplyPatches(harmony);
                VehicleEnvironmentPhysics.ApplyPatches(harmony);
                VehicleEntityCollision.ApplyPatches(harmony);
                VehicleOrderUI.ApplyPatches(harmony);
                VehicleAreaDestruction.ApplyPatches(harmony);

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.UpdateRotationLock)),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(UpdateRotationLock_Prefix)) { priority = Priority.Low });

                PatchMethod(harmony,
                    AccessTools.PropertyGetter(typeof(VehicleTurret), nameof(VehicleTurret.TurretRotation)),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(TurretRotation_Getter_Prefix)));

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.PostPostLoadInit)),
                    postfix: new HarmonyMethod(typeof(Bootstrap), nameof(PostPostLoadInit_Postfix)));

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.SetTarget), new[] { typeof(LocalTargetInfo) }),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(SetTarget_Prefix)),
                    postfix: new HarmonyMethod(typeof(Bootstrap), nameof(SetTarget_Postfix)));

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), "CheckTargetInvalid", new[] { typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(CheckTargetInvalid_Prefix)),
                    postfix: new HarmonyMethod(typeof(Bootstrap), nameof(CheckTargetInvalid_Postfix)));

                Type cmdCooldownType = AccessTools.TypeByName("Vehicles.Rendering.Command_CooldownAction");
                if (cmdCooldownType != null)
                {
                    PatchMethod(harmony,
                        AccessTools.Method(cmdCooldownType, "HaltTurret"),
                        prefix: new HarmonyMethod(typeof(Bootstrap), nameof(CommandCooldown_HaltTurret_Prefix)),
                        postfix: new HarmonyMethod(typeof(Bootstrap), nameof(CommandCooldown_HaltTurret_Postfix)));
                }

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.AlignToTargetRestricted)),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(AlignToTargetRestricted_Prefix)));

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), "TurretRotationTick"),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(TurretRotationTick_Prefix)),
                    postfix: new HarmonyMethod(typeof(Bootstrap), nameof(TurretRotationTick_Postfix)) { priority = Priority.Last });

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), "TurretTargeterTick"),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(TurretTargeterTick_Prefix)),
                    postfix: new HarmonyMethod(typeof(Bootstrap), nameof(TurretTargeterTick_Postfix)));

                PatchMethod(harmony,
                    AccessTools.PropertyGetter(typeof(VehicleTurret), nameof(VehicleTurret.RotationAligned)),
                    postfix: new HarmonyMethod(typeof(Bootstrap), nameof(RotationAligned_Postfix)));

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.AngleBetween), new[] { typeof(Vector3) }),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(AngleBetween_Prefix)) { after = new[] { "OELS.VehicleMapFramework" } });

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.FireTurret)),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(FireTurret_Prefix)),
                    postfix: new HarmonyMethod(typeof(Bootstrap), nameof(FireTurret_Postfix)));

                MethodInfo mFireCe = AccessTools.Method(typeof(VehicleTurret), "FireTurretCE",
                    new[] { typeof(ThingDef), typeof(Vector3) });
                if (mFireCe != null)
                {
                    harmony.Patch(
                        mFireCe,
                        prefix: new HarmonyMethod(typeof(Bootstrap), nameof(FireTurretCE_Prefix)),
                        finalizer: new HarmonyMethod(typeof(Bootstrap), nameof(FireTurretCE_Finalizer)));
                }

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), "InitTurretMotes", new[] { typeof(Vector3) }),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(InitTurretMotes_Prefix)));

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), nameof(VehicleTurret.DynamicDrawPhaseAt),
                        new[] { typeof(DrawPhase), typeof(TransformData).MakeByRefType(), typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(DynamicDrawPhaseAt_Prefix)));

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), "ParallelPreRenderResults",
                        new[] { typeof(TransformData).MakeByRefType(), typeof(float), typeof(float), typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(ParallelPreRenderResults_Prefix)));

                PatchMethod(harmony,
                    AccessTools.Method(typeof(VehicleTurret), "AddSubGraphicParallelPreRenderResults",
                        new[] { typeof(TransformData).MakeByRefType(), typeof(List<PreRenderResults>), typeof(float), typeof(float) }),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(AddSubGraphicParallelPreRenderResults_Prefix)));

                PatchMethod(harmony,
                    AccessTools.Method(typeof(CompVehicleTurrets), nameof(CompVehicleTurrets.PostExposeData)),
                    prefix: new HarmonyMethod(typeof(Bootstrap), nameof(CompVehicleTurrets_PostExposeData_Prefix)),
                    postfix: new HarmonyMethod(typeof(Bootstrap), nameof(CompVehicleTurrets_PostExposeData_Postfix)));

                VehicleHeadingEngine.PatchVehicleMapAngle(harmony);
                VehicleMapBridge.PatchCoverHeight(harmony);
                Log.Message("[CH4AcKO3.VehicleTurretStabilizer] Active: zero-reflection turret stabilizer & multi-mode smooth hull engine.");
            }
            catch (Exception ex)
            {
                Log.Error("[CH4AcKO3.VehicleTurretStabilizer] Initialization failed: " + ex);
            }
        }

        private static void PatchMethod(Harmony harmony, MethodBase target, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            if (target == null)
            {
                Log.Warning("[CH4AcKO3.VehicleTurretStabilizer] Skipped missing patch target.");
                return;
            }
            harmony.Patch(target, prefix: prefix, postfix: postfix);
        }

        /// <summary>
        /// RimWorld 1.7 / VF 1.7 compatibility bridge for Combat Extended:
        /// VF 1.7 moved VehiclePartDepth into VehicleComponent.VehiclePartDepth, causing CE 1.6's VehiclesCompat.dll
        /// to throw ReflectionTypeLoadException on VehicleArmorPatch and skip VehiclesCompat.PostLoad(), leaving
        /// VehicleTurret.LaunchProjectileCE (and 4 sibling CE delegates) null so EVERY CE vehicle turret crashes
        /// with InvalidCastException (BulletCE -> Verse.Projectile). Restores those 5 delegates cleanly when null.
        /// </summary>
        private static readonly Tuple<bool, Vector2> NotVehicleCeBodyFactors = Tuple.Create(false, Vector2.zero);
        private static readonly Dictionary<VehicleDef, Tuple<bool, Vector2>> CeBodyFactorsCache = new();
        private static bool ceCollisionFactorRegistered;

        private static void EnsureCeVehicleTurretBridge()
        {
            try
            {
                Type ceUtilType = AccessTools.TypeByName("CombatExtended.CE_Utility");
                if (ceUtilType == null)
                {
                    return; // Combat Extended is not active
                }

                if (VehicleTurret.LaunchProjectileCE == null)
                {
                    Type vcType = FindTypeSafe("CombatExtended.Compatibility.VehiclesCompat.VehiclesCompat");
                    if (vcType != null)
                    {
                        int wired = 0;
                        wired += BindStaticDelegate(typeof(VehicleTurret), "ProjectileAngleCE", vcType, "ProjectileAngleCE");
                        wired += BindStaticDelegate(typeof(VehicleTurret), "LookupAmmosetCE", vcType, "LookupAmmosetCE");
                        wired += BindStaticDelegate(typeof(VehicleTurret), "LaunchProjectileCE", ceUtilType, "LaunchProjectileCE");
                        wired += BindStaticDelegate(typeof(VehicleTurret), "LookupProjectileCountAndSpreadCE", vcType, "LookupProjectileCountAndSpreadCE");
                        wired += BindStaticDelegate(typeof(VehicleTurret), "NotifyShotFiredCE", vcType, "NotifyShotFiredCE");

                        if (wired > 0 && VehicleTurret.LaunchProjectileCE != null)
                        {
                            Log.Message($"[SmoothVehicles] Restored Combat Extended VehicleTurret CE firing bridge for RimWorld 1.7 ({wired}/5 delegates).");
                        }
                    }
                }

                WrapCeProjectileAngleDelegate();

                // Register our native VF 1.7 VehiclePawn collision height callback into CE even if CE firing delegates
                // were already bound (replaces VehiclesCompat._GetCollisionBodyFactors which threw TypeLoadException on 1.7!).
                if (!ceCollisionFactorRegistered)
                {
                    ceCollisionFactorRegistered = true;
                    RegisterNativeCeVehicleCollisionBodyFactors();
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[SmoothVehicles] CE VehicleTurret bridge recovery failed: " + ex.Message);
            }
        }

        private static bool ceAngleDelegateWrapped;
        [ThreadStatic]
        private static float activeCeGravityPerWidth;
        private static Type ceProjPropsType;
        private static PropertyInfo ceGravityPerWidthProp;
        private static bool ceGravityLookupInitialized;

        private static float ResolveCeGravityPerWidth(ThingDef projectileDef)
        {
            ProjectileProperties props = projectileDef?.projectile;
            if (props == null)
            {
                return 0f;
            }
            if (!ceGravityLookupInitialized)
            {
                ceGravityLookupInitialized = true;
                ceProjPropsType = FindTypeSafe("CombatExtended.ProjectilePropertiesCE");
                ceGravityPerWidthProp = ceProjPropsType?.GetProperty("GravityPerWidth", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            if (ceProjPropsType == null || ceGravityPerWidthProp == null || !ceProjPropsType.IsInstanceOfType(props))
            {
                return 1.96f;
            }
            object val = ceGravityPerWidthProp.GetValue(props, null);
            return val is float g && g > 0.05f ? g : 1.96f;
        }

        private static void FireTurretCE_Prefix(ThingDef projectileDef)
        {
            if (!ceAngleDelegateWrapped)
            {
                WrapCeProjectileAngleDelegate();
            }
            activeCeGravityPerWidth = ResolveCeGravityPerWidth(projectileDef);
        }

        private static Exception FireTurretCE_Finalizer(Exception __exception)
        {
            activeCeGravityPerWidth = 0f;
            return __exception;
        }

        private static void WrapCeProjectileAngleDelegate()
        {
            if (ceAngleDelegateWrapped || VehicleTurret.ProjectileAngleCE == null)
            {
                return;
            }
            Func<float, float, Thing, LocalTargetInfo, Vector3, bool, float, float, float, float, Vector2> inner = VehicleTurret.ProjectileAngleCE;
            VehicleTurret.ProjectileAngleCE = (speed, range, shooter, target, shotOrigin, flyOverhead, gravity, sway, spread, recoil) =>
            {
                float effectiveGravity = (activeCeGravityPerWidth > 0.05f && Mathf.Abs(gravity - 1f) < 0.01f)
                    ? activeCeGravityPerWidth
                    : gravity;
                return inner(speed, range, shooter, target, shotOrigin, flyOverhead, effectiveGravity, sway, spread, recoil);
            };
            ceAngleDelegateWrapped = true;
            Log.Message("[SmoothVehicles] Armed CE VehicleTurret ballistic gravity calibration (GravityPerWidth).");
        }

        private static Tuple<bool, Vector2> GetVehicleCollisionBodyFactorsForCe(Pawn pawn)
        {
            if (!(pawn is VehiclePawn vp) || vp.VehicleDef == null)
            {
                return NotVehicleCeBodyFactors;
            }
            VehicleDef def = vp.VehicleDef;
            if (!CeBodyFactorsCache.TryGetValue(def, out Tuple<bool, Vector2> cached))
            {
                IntVec2 sz = def.Size;
                float widthFactor = Mathf.Clamp(Mathf.Min(sz.x, sz.z) * 0.5f, 0.45f, 1.80f);
                float fill = def.fillPercent > 0.05f ? def.fillPercent : 0.85f;
                float heightFactor = Mathf.Clamp(fill * 1.25f, 0.72f, 1.38f);
                cached = Tuple.Create(true, new Vector2(widthFactor, heightFactor));
                CeBodyFactorsCache[def] = cached;
            }
            return cached;
        }

        private static void RegisterNativeCeVehicleCollisionBodyFactors()
        {
            try
            {
                Type cePatchesType = FindTypeSafe("CombatExtended.Compatibility.Patches");
                if (cePatchesType == null)
                {
                    return;
                }
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                MethodInfo mReg = cePatchesType.GetMethod("RegisterCollisionBodyFactorCallback", flags);
                if (mReg == null)
                {
                    return;
                }
                Func<Pawn, Tuple<bool, Vector2>> cb = GetVehicleCollisionBodyFactorsForCe;
                mReg.Invoke(null, new object[] { cb });
                Log.Message("[SmoothVehicles] Registered native VF 1.7 VehiclePawn collision height callback for Combat Extended.");
            }
            catch (Exception ex)
            {
                Log.Warning("[SmoothVehicles] Native CE VehiclePawn collision height callback registration failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Feeds our continuous physics velocity (body.Velocity) into Combat Extended's target lead predictor
        /// (CE_Utility.GetMoveSpeed &amp; ShiftVecReport.PredictPawnPos) so enemy infantry, turrets, AT guns,
        /// and mechanoids accurately lead &amp; track fast-moving physics vehicles at near-zero CPU cost.
        /// </summary>
        private static void ApplyCeEnemyLeadTrackingPatches(Harmony harmony)
        {
            try
            {
                Type ceUtilType = FindTypeSafe("CombatExtended.CE_Utility");
                Type shiftRepType = FindTypeSafe("CombatExtended.ShiftVecReport");
                if (ceUtilType == null || shiftRepType == null)
                {
                    return;
                }

                MethodInfo mMoveSpd = AccessTools.Method(ceUtilType, "GetMoveSpeed", new[] { typeof(Pawn) });
                if (mMoveSpd != null)
                {
                    harmony.Patch(mMoveSpd, prefix: new HarmonyMethod(typeof(Bootstrap), nameof(Ce_GetMoveSpeed_Prefix)));
                }

                FieldInfo fTarget = AccessTools.Field(shiftRepType, "target");
                MethodInfo mPredict = AccessTools.Method(shiftRepType, "PredictPawnPos", new[] { typeof(float) });
                if (fTarget != null && mPredict != null)
                {
                    refShiftVecReportTarget = AccessTools.FieldRefAccess<LocalTargetInfo>(shiftRepType, "target");
                    harmony.Patch(mPredict, prefix: new HarmonyMethod(typeof(Bootstrap), nameof(Ce_PredictPawnPos_Prefix)));
                }

                if (mPredict == null) VehicleMapBridge.PatchPassengerLead(harmony, shiftRepType);

                if (mMoveSpd != null || mPredict != null)
                {
                    Log.Message("[SmoothVehicles] Combat Extended moving-vehicle enemy lead tracking enabled.");
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[SmoothVehicles] CE enemy lead tracking patch skipped: " + ex.Message);
            }
        }

        private static bool Ce_GetMoveSpeed_Prefix(Pawn pawn, ref float __result)
        {
            if (pawn is VehiclePawn vp &&
                VehiclePhysicsEngine.TryGetVelocity(vp, out _, out Vector2 vel) &&
                vel.sqrMagnitude > 0.04f)
            {
                __result = vel.magnitude;
                return false;
            }
            return true;
        }

        private static bool Ce_PredictPawnPos_Prefix(object __instance, float t, ref Vector3 __result)
        {
            if (refShiftVecReportTarget == null || __instance == null)
            {
                return true;
            }
            LocalTargetInfo target = refShiftVecReportTarget(__instance);
            if (target.HasThing &&
                target.Thing is VehiclePawn vp &&
                vp.Spawned &&
                VehiclePhysicsEngine.TryGetVelocity(vp, out Vector2 pos, out Vector2 vel))
            {
                float dt = Mathf.Clamp(t, 0f, 2.5f);
                __result = new Vector3(pos.x + vel.x * dt, vp.DrawPos.y, pos.y + vel.y * dt);
                return false;
            }
            return true;
        }

        private static Type FindTypeSafe(string fullName)
        {
            Type direct = AccessTools.TypeByName(fullName);
            if (direct != null) return direct;

            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    Type t = asm.GetType(fullName, throwOnError: false);
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }

        private static int BindStaticDelegate(Type targetType, string targetFieldName, Type sourceType, string sourceMethodName)
        {
            try
            {
                FieldInfo field = AccessTools.Field(targetType, targetFieldName);
                if (field == null || field.GetValue(null) != null)
                {
                    return 0;
                }
                MethodInfo invoke = field.FieldType.GetMethod("Invoke");
                ParameterInfo[] delParams = invoke?.GetParameters();
                if (delParams == null)
                {
                    return 0;
                }

                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                MethodInfo matched = null;

                // Try exact single-method lookup first so reflecting one method never forces loading sibling methods with stale VF 1.6 types!
                try
                {
                    Type[] exactTypes = new Type[delParams.Length];
                    for (int i = 0; i < delParams.Length; i++) exactTypes[i] = delParams[i].ParameterType;
                    matched = sourceType.GetMethod(sourceMethodName, flags, null, exactTypes, null);
                }
                catch { }

                if (matched == null)
                {
                    try
                    {
                        matched = sourceType.GetMethod(sourceMethodName, flags);
                    }
                    catch { }
                }

                if (matched == null)
                {
                    MethodInfo[] allMethods = sourceType.GetMethods(flags);
                    for (int i = 0; i < allMethods.Length; i++)
                    {
                        MethodInfo m = allMethods[i];
                        if (!string.Equals(m.Name, sourceMethodName, StringComparison.Ordinal)) continue;
                        ParameterInfo[] mp = m.GetParameters();
                        if (mp.Length != delParams.Length) continue;

                        bool ok = true;
                        for (int pi = 0; pi < mp.Length; pi++)
                        {
                            if (!mp[pi].ParameterType.IsAssignableFrom(delParams[pi].ParameterType))
                            {
                                ok = false;
                                break;
                            }
                        }
                        if (ok)
                        {
                            matched = m;
                            break;
                        }
                    }
                }

                if (matched == null)
                {
                    return 0;
                }
                Delegate del = Delegate.CreateDelegate(field.FieldType, matched, throwOnBindFailure: false);
                if (del == null)
                {
                    return 0;
                }
                field.SetValue(null, del);
                return 1;
            }
            catch
            {
                return 0;
            }
        }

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
                if (th.Position.Fogged(th.Map))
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
            if (!turret.HasAmmo)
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
                if (th != null && !th.Destroyed && th.Spawned && VehicleMapBridge.OnMap(th, turret.vehicle.Map))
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
            worldPos = state.ManualAimTargetInfo.CenterVector3;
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
            if (!vehicle.Spawned || VehicleHeadingEngine.UsesExternalPose(vehicle)) return false;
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
            if (!StabilizerEnabled || vehicle?.CompVehicleTurrets?.Turrets == null || DrivingCompatibility.FpsOwns(vehicle))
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

        private static bool HasHostileInRange(VehicleTurret turret, TurretStabilizerState state, int curTick)
        {
            if (curTick - state.LastHostileCheckTick < 60)
            {
                return state.CachedHostileInRange;
            }
            state.LastHostileCheckTick = curTick;
            state.CachedHostileInRange = false;

            VehiclePawn vehicle = turret.vehicle;
            Map map = vehicle?.Map;
            if (map == null || vehicle.Faction == null)
            {
                return false;
            }

            float maxRange = Mathf.Clamp(turret.MaxRange > 1f ? turret.MaxRange : 32f, 18f, 60f);
            float maxRangeSq = maxRange * maxRange;
            IntVec3 origin = vehicle.Position;

            var targets = VehicleMapBridge.Targets(vehicle);
            if (targets != null)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    if (target == null || target.ThreatDisabled(vehicle)) continue;
                    Thing th = target.Thing;
                    if (th == null || !th.Spawned || th.Destroyed || !VehicleMapBridge.OnMap(th, map)) continue;
                    if (th.Position.Fogged(th.Map)) continue;
                    if ((VehicleMapBridge.Cell(th, map) - origin).LengthHorizontalSquared <= maxRangeSq)
                    {
                        state.CachedHostileInRange = true;
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool TryPreAcquireNextAutoTarget(VehicleTurret turret, TurretStabilizerState state, int curTick)
        {
            if (turret == null || !turret.AutoTarget || turret.targetInfo.IsValid || turret.TurretDisabled || turret.ComponentDisabled)
            {
                return false;
            }
            // Only needed while reloading / cooling down (when ReadyToFire, VF's own ScanForTarget handles acquisition)
            if (!IsReloadingOrCoolingDown(turret))
            {
                return false;
            }
            if (curTick - state.LastAutoPreScanTick < 15)
            {
                return false;
            }
            state.LastAutoPreScanTick = curTick;

            VehiclePawn vehicle = turret.vehicle;
            Map map = vehicle?.Map;
            if (map == null || vehicle.Faction == null)
            {
                return false;
            }

            var targets = VehicleMapBridge.Targets(vehicle);
            if (targets == null || targets.Count == 0)
            {
                return false;
            }

            Vector3 turretLoc = turret.TurretLocation;
            IntVec3 turretCell = turretLoc.ToIntVec3();
            if (!turretCell.InBounds(map))
            {
                turretCell = vehicle.Position;
            }

            float maxR = turret.MaxRange > 1f ? turret.MaxRange : 45f;
            float minR = Mathf.Max(0f, turret.MinRange);
            float maxRSq = maxR * maxR;
            float minRSq = minR * minR;
            bool flyOverhead = turret.def?.projectile?.projectile?.flyOverhead ?? false;

            Thing bestTarget = null;
            float bestScore = float.MaxValue;

            for (int i = 0; i < targets.Count; i++)
            {
                var atk = targets[i];
                if (atk == null || atk.ThreatDisabled(vehicle)) continue;
                Thing th = atk.Thing;
                if (th == null || !th.Spawned || th.Destroyed || !VehicleMapBridge.OnMap(th, map)) continue;
                if (th.Position.Fogged(th.Map)) continue;
                if (th is Pawn p && (p.Dead || p.Downed)) continue;

                Vector3 pos = th.DrawPos;
                float distSq = (pos - turretLoc).MagnitudeHorizontalSquared();
                if (distSq > maxRSq || distSq < minRSq) continue;
                if (!turret.AngleBetween(pos)) continue;

                // Score-prune BEFORE expensive GenSight.LineOfSight raycast!
                float anglePenalty = Mathf.Abs(Mathf.DeltaAngle(turret.TurretRotation, turretLoc.AngleToPoint(pos))) * 0.08f;
                float score = distSq + anglePenalty * anglePenalty;
                if (score >= bestScore) continue;
                if (!flyOverhead && !VehicleMapBridge.CanSee(turretCell, th, map)) continue;

                bestScore = score;
                bestTarget = th;
            }

            if (bestTarget != null)
            {
                turret.SetTarget(new LocalTargetInfo(bestTarget));
                return true;
            }
            return false;
        }

        private static bool IsCoaxialChildTurret(VehicleTurret child)
        {
            if (child == null || child.attachedTo == null)
            {
                return false;
            }
            if (child.def != null && child.def.turretType == TurretType.Static)
            {
                return true;
            }
            if (child.angleRestricted != Vector2.zero && Mathf.Abs(Mathf.DeltaAngle(0f, child.defaultAngleRotated)) <= 35f)
            {
                return true;
            }
            if (!string.IsNullOrEmpty(child.key) && child.key.IndexOf("coax", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            if (child.def != null &&
                ((!string.IsNullOrEmpty(child.def.defName) && child.def.defName.IndexOf("coax", StringComparison.OrdinalIgnoreCase) >= 0) ||
                 (!string.IsNullOrEmpty(child.def.label) && (child.def.label.IndexOf("coax", StringComparison.OrdinalIgnoreCase) >= 0 || child.def.label.Contains("同轴")))))
            {
                return true;
            }
            return false;
        }

        private static bool IsRestrictedAttachedChildTurret(VehicleTurret child)
        {
            return IsCoaxialChildTurret(child) || (child != null && child.attachedTo != null && child.angleRestricted != Vector2.zero);
        }

        private static bool TryGetActiveChildTargetPos(VehicleTurret child, int curTick, out Vector3 targetPos)
        {
            targetPos = Vector3.zero;
            if (child == null || child.ComponentDisabled || !child.IsTargetable)
            {
                return false;
            }
            if (child.targetInfo.IsValid && !child.TurretDisabled)
            {
                targetPos = child.targetInfo.HasThing && child.targetInfo.Thing != null && !child.targetInfo.Thing.Destroyed
                    ? child.targetInfo.Thing.DrawPos
                    : child.targetInfo.CenterVector3;
                return true;
            }
            if (TryGetMemorizedTargetPoint(child, out targetPos))
            {
                return true;
            }
            if (TryGetManualAimPoint(child, out targetPos))
            {
                return true;
            }
            TurretStabilizerState childState = GetState(child);
            if (TurretTargeter.Turret == child && childState.HasLastTargetPos)
            {
                targetPos = childState.LastTargetWorldPos;
                return true;
            }
            int childHold = Mathf.Max(SmoothVehicleMod.Settings.postShotHoldTicks, 90);
            if (childState.HasLastTargetPos && (IsReloadingOrCoolingDown(child) || (curTick - childState.LastAimTick < childHold && child.HasAmmo)))
            {
                targetPos = childState.LastTargetWorldPos;
                return true;
            }
            return false;
        }

        private static bool HasActiveAttachedRestrictedOrCoaxialChild(
            VehicleTurret parent,
            int curTick,
            out bool shouldSlewCoaxial,
            out Vector3 coaxialTargetPos)
        {
            shouldSlewCoaxial = false;
            coaxialTargetPos = Vector3.zero;
            var turrets = parent?.vehicle?.CompVehicleTurrets?.Turrets;
            if (turrets == null || turrets.Count < 2)
            {
                return false;
            }
            bool foundNonCoax = false;
            for (int i = 0; i < turrets.Count; i++)
            {
                VehicleTurret child = turrets[i];
                if (child == null || child.attachedTo != parent || !IsRestrictedAttachedChildTurret(child))
                {
                    continue;
                }
                if (!TryGetActiveChildTargetPos(child, curTick, out Vector3 pos))
                {
                    continue;
                }
                if (IsCoaxialChildTurret(child))
                {
                    shouldSlewCoaxial = true;
                    coaxialTargetPos = pos;
                    return true;
                }
                foundNonCoax = true;
            }
            return foundNonCoax;
        }

        /// <summary>
        /// When a main turret runs out of shells, automatically slews it to bring an attached coaxial/child weapon
        /// onto either the child's memorized arc-blocked target or (if child AutoTarget is on) the closest hostile.
        /// </summary>
        private static bool TrySlewParentForCoaxialChild(VehicleTurret parent, TurretStabilizerState parentState, int curTick, int tickDelta)
        {
            var turrets = parent?.vehicle?.CompVehicleTurrets?.Turrets;
            if (turrets == null || turrets.Count < 2)
            {
                return false;
            }

            // 1. First check if any attached child turret has an active or memorized target
            VehicleTurret autoChild = null;
            for (int i = 0; i < turrets.Count; i++)
            {
                VehicleTurret child = turrets[i];
                if (child == null || child.attachedTo != parent || child.ComponentDisabled || !child.IsTargetable) continue;
                if (!child.HasAmmo && !IsReloadingOrCoolingDown(child)) continue;

                if (TryGetMemorizedTargetPoint(child, out Vector3 memPos))
                {
                    parentState.LastTargetWorldPos = memPos;
                    parentState.HasLastTargetPos = true;
                    parentState.LastAimTick = curTick;
                    SlewTurretTowardWorldPos(parent, memPos, tickDelta);
                    return true;
                }
                if (child.targetInfo.IsValid)
                {
                    Vector3 tPos = child.targetInfo.HasThing && child.targetInfo.Thing != null && !child.targetInfo.Thing.Destroyed
                        ? child.targetInfo.Thing.DrawPos
                        : child.targetInfo.CenterVector3;
                    parentState.LastTargetWorldPos = tPos;
                    parentState.HasLastTargetPos = true;
                    parentState.LastAimTick = curTick;
                    SlewTurretTowardWorldPos(parent, tPos, tickDelta);
                    return true;
                }
                if (child.AutoTarget && autoChild == null)
                {
                    autoChild = child;
                }
            }

            // 2. If an attached child has AutoTarget enabled (and ammo), slew the empty main turret toward the closest hostile!
            if (autoChild == null)
            {
                return false;
            }
            if (curTick - parentState.LastAutoPreScanTick >= 20)
            {
                parentState.LastAutoPreScanTick = curTick;
                VehiclePawn vehicle = parent.vehicle;
                Map map = vehicle?.Map;
                if (map != null && vehicle.Faction != null)
                {
                    var targets = VehicleMapBridge.Targets(vehicle);
                    if (targets != null && targets.Count > 0)
                    {
                        Vector3 origin = autoChild.TurretLocation;
                        IntVec3 originCell = origin.ToIntVec3();
                        if (!originCell.InBounds(map)) originCell = vehicle.Position;
                        float maxR = autoChild.MaxRange > 1f ? autoChild.MaxRange : 36f;
                        float maxRSq = maxR * maxR;
                        Thing best = null;
                        float bestSq = float.MaxValue;
                        for (int i = 0; i < targets.Count; i++)
                        {
                            var atk = targets[i];
                            if (atk == null || atk.ThreatDisabled(vehicle)) continue;
                            Thing th = atk.Thing;
                            if (th == null || !th.Spawned || th.Destroyed || !VehicleMapBridge.OnMap(th, map) || th.Position.Fogged(th.Map)) continue;
                            if (th is Pawn p && (p.Dead || p.Downed)) continue;
                            float dSq = (th.DrawPos - origin).MagnitudeHorizontalSquared();
                            if (dSq > maxRSq || dSq >= bestSq) continue;
                            if (!parent.AngleBetween(th.DrawPos)) continue;
                            if (!VehicleMapBridge.CanSee(originCell, th, map)) continue;
                            bestSq = dSq;
                            best = th;
                        }
                        if (best != null)
                        {
                            parentState.LastTargetWorldPos = best.DrawPos;
                            parentState.HasLastTargetPos = true;
                            parentState.LastAimTick = curTick;
                        }
                    }
                }
            }

            if (parentState.HasLastTargetPos && curTick - parentState.LastAimTick <= 45)
            {
                SlewTurretTowardWorldPos(parent, parentState.LastTargetWorldPos, tickDelta);
                return true;
            }
            return false;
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
                        state.LastTargetWorldPos = th.DrawPos;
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

        private static void CommandCooldown_HaltTurret_Prefix(Command_Turret __instance)
        {
            if (__instance?.turret == null)
            {
                return;
            }
            if (!VehicleAreaDestruction.InBeginTargeting)
            {
                VehicleAreaDestruction.ClearQueue(__instance.turret);
            }
            ClearManualAimOnly(__instance.turret);
            ClearMemorizedTarget(__instance.turret);
            GetState(__instance.turret).SuppressMemoryCapture = true;
        }

        private static void CommandCooldown_HaltTurret_Postfix(Command_Turret __instance)
        {
            if (__instance?.turret != null)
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
            if (!StabilizerEnabled || __instance?.vehicle == null)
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
            if (!StabilizerEnabled || __instance?.vehicle == null)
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
