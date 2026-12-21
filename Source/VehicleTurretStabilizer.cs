using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SmashTools.Rendering;
using UnityEngine;
using Vehicles;
using Vehicles.Rendering;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    [StaticConstructorOnStartup]
    public static partial class Bootstrap
    {
        private const string HarmonyId = "CH4AcKO3.ModpackCompat.VehicleTurretStabilizer";

        private sealed class TurretStabilizerState
        {
            public bool RotationLockHandled;
            public bool HullInitialized;
            public float LastHullAngle;
            public float LastRelayAngle;
            public bool LastRelayAim;
            public Vector3 LastRelayPoint;
            public List<Thing> RemoteTargets;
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
                VehicleArmorOrientation.ApplyPatches(harmony);
                VehicleCrewEffects.ApplyPatches(harmony);

                SmoothHullRenderer.ApplyPatches(harmony);
                VehicleTrackMarkRenderer.ApplyPatches(harmony);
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
#if NETFRAMEWORK
                    // VF for 1.6 inlines the halt button in GizmoOnGUI.
                    harmony.Patch(AccessTools.DeclaredMethod(cmdCooldownType, "GizmoOnGUI"),
                        transpiler: new HarmonyMethod(typeof(Bootstrap), nameof(LegacyHaltButton)));
#else
                    PatchMethod(harmony,
                        AccessTools.Method(cmdCooldownType, "HaltTurret"),
                        prefix: new HarmonyMethod(typeof(Bootstrap), nameof(CommandCooldown_HaltTurret_Prefix)),
                        postfix: new HarmonyMethod(typeof(Bootstrap), nameof(CommandCooldown_HaltTurret_Postfix)));
#endif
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
                DrivebyCompatibility.Install(harmony);
                VehicleMapBridge.PatchCoverHeight(harmony);
                MultiplayerOrders.Install(harmony);
                Log.Message("[CH4AcKO3.VehicleTurretStabilizer] Active: zero-reflection turret stabilizer & multi-mode smooth hull engine.");
            }
            catch (Exception ex)
            {
                Log.Error("[CH4AcKO3.VehicleTurretStabilizer] Initialization failed: " + ex);
            }
        }

        internal static void PatchMethod(Harmony harmony, MethodBase target, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            if (target == null)
            {
                Log.Warning("[CH4AcKO3.VehicleTurretStabilizer] Skipped missing patch target.");
                return;
            }
            harmony.Patch(target, prefix: prefix, postfix: postfix);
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
    }
}
