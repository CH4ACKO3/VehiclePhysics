using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public static partial class Bootstrap
    {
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
    }
}
