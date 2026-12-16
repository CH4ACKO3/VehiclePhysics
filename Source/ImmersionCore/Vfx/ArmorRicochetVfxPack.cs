using System;
using System.Reflection;
using CH4AcKO3.ImmersionCore.Modules;
using CH4AcKO3.VehicleTurretStabilizer;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.ImmersionCore.Vfx
{
    /// <summary>
    /// Physical grazing ricochet tracer streaks, directional spark fans, contact flashes,
    /// and light metallic scorch wisps when projectiles deflect off vehicles, mechanoids, or metallic armor.
    /// </summary>
    public static class ArmorRicochetVfxPack
    {
        public const string ModuleId = "core.armor_ricochet_vfx";

        private struct RecentRicochet
        {
            public int MapId;
            public int TargetId;
            public int Tick;
        }

        private const int DedupRingSize = 32;
        private const int MaxEmitsPerFrame = 16;

        private static readonly RecentRicochet[] Recent = new RecentRicochet[DedupRingSize];
        private static int recentCursor;
        private static int lastFrame = -1;
        private static int emitsThisFrame;
        private static bool patched;

        public static SimpleImmersionModule CreateModule() => new(
            ModuleId,
            "装甲跳弹与未击穿火花",
            ImmersionModuleCategory.SmokeAndWeather,
            defaultEnabled: true,
            onClear: Reset)
        {
            Description = "在载具、机械族及金属护甲未击穿或跳弹时按真实入射角与车体朝向生成跳弹火星、曳光划痕与金属灼烟（支持原版与 CE）。"
        };

        private static bool IsActive() =>
            !ImmersionCoreMod.Settings.safeVanillaBypass &&
            ImmersionCoreMod.Settings.enableAtmosphereAndVfx &&
            ImmersionModuleRegistry.IsEnabled(ModuleId);

        public static void Reset()
        {
            Array.Clear(Recent, 0, Recent.Length);
            recentCursor = 0;
            lastFrame = -1;
            emitsThisFrame = 0;
        }

        public static void ClearMap(int mapId)
        {
            for (int i = 0; i < Recent.Length; i++)
            {
                if (Recent[i].MapId == mapId)
                {
                    Recent[i] = default;
                }
            }
        }

        public static void ApplyPatches(Harmony harmony)
        {
            if (patched || harmony == null)
            {
                return;
            }
            patched = true;

            try
            {
                MethodInfo mVehArmor = AccessTools.Method(typeof(VehicleComponent), nameof(VehicleComponent.ReduceDamageFromArmor),
                    new[] { typeof(DamageInfo).MakeByRefType(), typeof(VehicleComponent.Penetration).MakeByRefType() });
                if (mVehArmor != null)
                {
                    harmony.Patch(mVehArmor,
                        postfix: new HarmonyMethod(typeof(ArmorRicochetVfxPack), nameof(VehicleComponent_ReduceDamage_Postfix)));
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[ImmersionCore] ArmorRicochetVfxPack skipped VF ReduceDamageFromArmor: {ex.Message}");
            }

            Type ceArmorType = AccessTools.TypeByName("CombatExtended.ArmorUtilityCE");
            if (ceArmorType != null)
            {
                try
                {
                    MethodInfo mCeArmor = null;
                    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(ceArmorType))
                    {
                        if (m.Name == "GetAfterArmorDamage" && m.GetParameters().Length == 6)
                        {
                            mCeArmor = m;
                            break;
                        }
                    }
                    if (mCeArmor != null)
                    {
                        harmony.Patch(mCeArmor,
                            postfix: new HarmonyMethod(typeof(ArmorRicochetVfxPack), nameof(CeArmor_GetAfterArmorDamage_Postfix)));
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[ImmersionCore] ArmorRicochetVfxPack skipped CE GetAfterArmorDamage: {ex.Message}");
                }
            }
            else
            {
                try
                {
                    MethodInfo mVanArmor = AccessTools.Method(typeof(ArmorUtility), nameof(ArmorUtility.GetPostArmorDamage));
                    if (mVanArmor != null)
                    {
                        harmony.Patch(mVanArmor,
                            postfix: new HarmonyMethod(typeof(ArmorRicochetVfxPack), nameof(VanillaArmor_GetPostArmorDamage_Postfix)));
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[ImmersionCore] ArmorRicochetVfxPack skipped Vanilla GetPostArmorDamage: {ex.Message}");
                }
            }
        }

        public static void NotifyVehicleDeflection(Pawn vehicle, DamageInfo dinfo, float incomingAmount, bool isFullRicochet)
        {
            if (vehicle == null)
            {
                return;
            }
            dinfo.SetAmount(incomingAmount);
            EmitRicochet(vehicle, dinfo, isFullRicochet, isHeavyVehicle: true);
        }

        private static void VehicleComponent_ReduceDamage_Postfix(
            VehicleComponent __instance,
            ref DamageInfo dinfo,
            VehicleComponent.Penetration result)
        {
            if (__instance?.vehicle == null || dinfo.Def == null)
            {
                return;
            }
            if (!(dinfo.Def.isRanged || dinfo.Def.armorCategory == DamageArmorCategoryDefOf.Sharp))
            {
                return;
            }
            if (result == VehicleComponent.Penetration.Deflected ||
                (result == VehicleComponent.Penetration.Diminished && dinfo.Def.armorCategory == DamageArmorCategoryDefOf.Sharp))
            {
                EmitRicochet(__instance.vehicle, dinfo, isFullRicochet: result == VehicleComponent.Penetration.Deflected, isHeavyVehicle: true);
            }
        }

        private static void CeArmor_GetAfterArmorDamage_Postfix(
            DamageInfo originalDinfo,
            Pawn pawn,
            bool armorDeflected,
            bool armorReduced,
            bool shieldAbsorbed)
        {
            if (pawn == null || shieldAbsorbed || (!armorDeflected && !armorReduced) || originalDinfo.Def == null)
            {
                return;
            }
            if (!(originalDinfo.Def.isRanged || originalDinfo.Def.armorCategory == DamageArmorCategoryDefOf.Sharp))
            {
                return;
            }
            if (!IsMetallicArmoredTarget(pawn, isCe: true))
            {
                return;
            }
            EmitRicochet(pawn, originalDinfo, isFullRicochet: armorDeflected, isHeavyVehicle: pawn is VehiclePawn);
        }

        private static void VanillaArmor_GetPostArmorDamage_Postfix(
            Pawn pawn,
            float amount,
            DamageDef damageDef,
            bool deflectedByMetalArmor,
            bool diminishedByMetalArmor)
        {
            if (pawn == null || (!deflectedByMetalArmor && !diminishedByMetalArmor) || damageDef == null)
            {
                return;
            }
            if (!(damageDef.isRanged || damageDef.armorCategory == DamageArmorCategoryDefOf.Sharp))
            {
                return;
            }

            float fallbackAngle = pawn.Rotation.AsAngle + 180f;
            var dinfo = new DamageInfo(damageDef, amount, 0f, fallbackAngle);
            EmitRicochet(pawn, dinfo, isFullRicochet: deflectedByMetalArmor, isHeavyVehicle: pawn is VehiclePawn);
        }

        private static bool IsMetallicArmoredTarget(Pawn pawn, bool isCe)
        {
            if (pawn is VehiclePawn || pawn.RaceProps?.IsMechanoid == true)
            {
                return true;
            }
            var worn = pawn.apparel?.WornApparel;
            if (worn != null)
            {
                for (int i = 0; i < worn.Count; i++)
                {
                    Apparel ap = worn[i];
                    if (ap?.Stuff?.stuffProps?.categories?.Contains(StuffCategoryDefOf.Metallic) == true)
                    {
                        return true;
                    }
                    string defName = ap?.def?.defName ?? "";
                    if (defName.IndexOf("Power", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        defName.IndexOf("Recon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        defName.IndexOf("Marine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        defName.IndexOf("Cataphract", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        defName.IndexOf("Plate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        defName.IndexOf("Mech", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        defName.IndexOf("Exosuit", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }
            try
            {
                return pawn.GetStatValue(StatDefOf.ArmorRating_Sharp) >= (isCe ? 6f : 0.45f);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryAcquireDedupSlot(int mapId, int targetId, int curTick)
        {
            int frame = Time.frameCount;
            if (lastFrame != frame)
            {
                lastFrame = frame;
                emitsThisFrame = 0;
            }
            if (emitsThisFrame >= MaxEmitsPerFrame)
            {
                return false;
            }

            for (int i = 0; i < Recent.Length; i++)
            {
                ref RecentRicochet rr = ref Recent[i];
                if (rr.MapId == mapId && rr.TargetId == targetId && rr.Tick == curTick)
                {
                    return false;
                }
            }

            Recent[recentCursor] = new RecentRicochet
            {
                MapId = mapId,
                TargetId = targetId,
                Tick = curTick
            };
            recentCursor = (recentCursor + 1) % Recent.Length;
            emitsThisFrame++;
            return true;
        }

        private static void EmitRicochet(Pawn target, DamageInfo dinfo, bool isFullRicochet, bool isHeavyVehicle)
        {
            if (target == null || !target.Spawned || target.Map == null || target.Map != Find.CurrentMap || Find.CameraDriver == null)
            {
                return;
            }
            if (!IsActive())
            {
                return;
            }

            Map map = target.Map;
            IntVec3 cell = target.Position;
            if (!cell.InBounds(map) ||
                !Find.CameraDriver.CurrentViewRect.ExpandedBy(4).Contains(cell) ||
                map.fogGrid.IsFogged(cell))
            {
                return;
            }

            int curTick = Find.TickManager?.TicksGame ?? 0;
            if (!TryAcquireDedupSlot(map.uniqueID, target.thingIDNumber, curTick))
            {
                return;
            }

            Rand.PushState(target.thingIDNumber ^ curTick ^ Mathf.RoundToInt(dinfo.Angle * 13f));
            try
            {
                Vector3 tPos3 = target.DrawPos;
                Vector2 targetPos = new Vector2(tPos3.x, tPos3.z);

                float rad = dinfo.Angle * Mathf.Deg2Rad;
                Vector2 inDir = new Vector2(Mathf.Sin(rad), Mathf.Cos(rad));
                if (inDir.sqrMagnitude < 0.0001f)
                {
                    inDir = Vector2.up;
                }
                else
                {
                    inDir.Normalize();
                }

                if (dinfo.Instigator != null && dinfo.Instigator.Spawned && dinfo.Instigator.Map == map)
                {
                    Vector3 ip3 = dinfo.Instigator.DrawPos;
                    Vector2 fromShooter = targetPos - new Vector2(ip3.x, ip3.z);
                    if (fromShooter.sqrMagnitude > 0.25f)
                    {
                        inDir = fromShooter.normalized;
                    }
                }

                Vector2 strikePos;
                Vector2 reflectDir;

                if (target is VehiclePawn vp)
                {
                    ComputeVehicleStrikeAndReflection(vp, targetPos, inDir, out strikePos, out reflectDir);
                }
                else
                {
                    strikePos = targetPos - inDir * 0.35f + new Vector2(-inDir.y, inDir.x) * Rand.Range(-0.18f, 0.18f);
                    float glanceDeg = (Rand.Chance(0.5f) ? 1f : -1f) * Rand.Range(42f, 80f);
                    reflectDir = RotateVector2(inDir, glanceDeg);
                }

                float dmgScale = Mathf.Clamp(0.65f + Mathf.Pow(Mathf.Max(4f, dinfo.Amount), 0.35f) * 0.25f, 0.72f, 1.85f);
                float sparkSpeed = Mathf.Clamp((isFullRicochet ? 8.2f : 5.6f) * dmgScale, 5.2f, 13.5f);
                int sparkCount = isHeavyVehicle
                    ? (isFullRicochet ? 12 : 7)
                    : (isFullRicochet ? 7 : 4);

                // 1) Incandescent grazing tracer streak on full deflection
                if (isFullRicochet)
                {
                    int streakCount = (isHeavyVehicle && dinfo.Amount >= 40f) ? 2 : 1;
                    for (int s = 0; s < streakCount; s++)
                    {
                        Vector2 tracerDir = RotateVector2(reflectDir, Rand.Range(-10f, 10f));
                        float tracerSpd = Rand.Range(14f, 22f);
                        VfxPrimitives.EmitParticle(new VfxEmitParams
                        {
                            Map = map,
                            Pos = strikePos,
                            Vel = tracerDir * tracerSpd,
                            DragRate = 1.6f,
                            WindSensitivity = 0.05f,
                            StartSize = Mathf.Clamp(0.20f * dmgScale, 0.18f, 0.44f),
                            EndSize = Mathf.Clamp(0.18f * dmgScale, 0.16f, 0.38f),
                            ExpandPower = 1f,
                            LifeSec = Rand.Range(0.14f, 0.24f),
                            PeakAlpha = 0.96f,
                            FadeInFrac = 0.04f,
                            FadeOutPower = 1.6f,
                            StretchStart = Rand.Range(5.2f, 7.5f),
                            StretchEnd = 2.0f,
                            AlignToVelocity = true,
                            Sprite = VfxSprite.SparkStreak,
                            Palette = s == 0 ? VfxPalette.MuzzleCore : VfxPalette.SparkHot,
                            Layer = VfxLayer.OverheadGlow,
                            BlendMode = VfxBlendMode.AdditiveGlow
                        }, fastDebris: true);
                    }
                }

                // 2) Directional spark fan
                VfxPrimitives.EmitDirectionalSparks(
                    map,
                    strikePos,
                    reflectDir * sparkSpeed,
                    count: sparkCount,
                    spreadRad: 0.42f,
                    sizeScale: Mathf.Clamp(0.58f + dmgScale * 0.26f, 0.58f, 1.35f));

                // 3) Crisp contact flash
                float rotDeg = Mathf.Atan2(reflectDir.x, reflectDir.y) * Mathf.Rad2Deg;
                VfxPrimitives.Emit(new VfxEmitParams
                {
                    Map = map,
                    Pos = strikePos,
                    Vel = reflectDir * 1.4f,
                    DragRate = 6.5f,
                    StartSize = Mathf.Clamp(0.26f * dmgScale, 0.24f, 0.52f),
                    EndSize = Mathf.Clamp(0.62f * dmgScale, 0.50f, 1.15f),
                    ExpandPower = 0.42f,
                    LifeSec = 0.065f,
                    PeakAlpha = isFullRicochet ? 0.92f : 0.72f,
                    FadeInFrac = 0.04f,
                    FadeOutPower = 1.85f,
                    WindSensitivity = 0f,
                    StretchStart = 1.45f,
                    StretchEnd = 1.15f,
                    RotDeg = rotDeg,
                    Sprite = VfxSprite.MuzzleJet,
                    Palette = VfxPalette.MuzzleCore,
                    Layer = VfxLayer.OverheadGlow,
                    BlendMode = VfxBlendMode.AdditiveGlow
                });

                // 4) Thin metal scorch wisp + tiny fluid splat on heavy cannon ricochets
                Vector2 wispVel = reflectDir * 0.85f + new Vector2(0f, 0.15f);
                VfxPrimitives.EmitParticle(new VfxEmitParams
                {
                    Map = map,
                    Pos = strikePos,
                    Vel = wispVel,
                    DragRate = 1.4f,
                    Buoyancy = 0.18f,
                    TurbulenceAmp = 0.18f,
                    StartSize = 0.18f * dmgScale,
                    EndSize = 0.68f * dmgScale,
                    ExpandPower = 0.78f,
                    LifeSec = Rand.Range(0.65f, 1.25f),
                    PeakAlpha = isFullRicochet ? 0.24f : 0.16f,
                    FadeInFrac = 0.10f,
                    FadeOutPower = 1.65f,
                    WindSensitivity = 1.2f,
                    AutoRandomRot = true,
                    SpinDegPerSec = Rand.Range(-35f, 35f),
                    Sprite = VfxSprite.CloudWisp,
                    Palette = VfxPalette.ExhaustIdle,
                    Layer = VfxLayer.OverheadSmoke,
                    BlendMode = VfxBlendMode.Alpha
                });

                if (isHeavyVehicle && dinfo.Amount >= 45f && SmokeBackendRegistry.UsesFieldRenderer)
                {
                    SmokeFieldSimulator.InjectSmokeSplat(map, strikePos, wispVel, 0.65f, 0.22f, channel: 0, highLayer: true);
                }
            }
            finally
            {
                Rand.PopState();
            }
        }

        private static void ComputeVehicleStrikeAndReflection(
            VehiclePawn vp,
            Vector2 fallbackPos,
            Vector2 inDir,
            out Vector2 strikePos,
            out Vector2 reflectDir)
        {
            if (!VehiclePhysicsEngine.TryGetContinuousPose(vp, out Vector2 vPos, out float headingDeg, out _))
            {
                vPos = fallbackPos;
                headingDeg = VehicleHeadingEngine.ClampAngle360(vp.FullRotation.AsAngle);
            }

            VehicleOBBCollision.ComputeObbAxes(headingDeg, out Vector2 right, out Vector2 forward);
            VehicleStatConverter.GetHullHalfExtents(vp.VehicleDef, out float hw, out float hl);
            hw = Mathf.Max(0.45f, hw * 0.92f);
            hl = Mathf.Max(0.55f, hl * 0.92f);

            // Ray starting outside looking along inDir toward center: compute OBB face entry intersection
            Vector2 fromOutside = -inDir;
            float rx = Vector2.Dot(fromOutside, right);
            float rz = Vector2.Dot(fromOutside, forward);
            float tx = Mathf.Abs(rx) > 0.001f ? hw / Mathf.Abs(rx) : 999f;
            float tz = Mathf.Abs(rz) > 0.001f ? hl / Mathf.Abs(rz) : 999f;

            Vector2 normal;
            if (tx < tz)
            {
                float s = rx >= 0f ? 1f : -1f;
                normal = right * s;
                float hitZ = Mathf.Clamp(rz * tx + Rand.Range(-0.35f * hl, 0.35f * hl), -hl, hl);
                strikePos = vPos + right * (s * hw) + forward * hitZ;
            }
            else
            {
                float s = rz >= 0f ? 1f : -1f;
                normal = forward * s;
                float hitX = Mathf.Clamp(rx * tz + Rand.Range(-0.35f * hw, 0.35f * hw), -hw, hw);
                strikePos = vPos + right * hitX + forward * (s * hl);
            }

            reflectDir = inDir - 2f * Vector2.Dot(inDir, normal) * normal;
            if (reflectDir.sqrMagnitude < 0.0001f)
            {
                reflectDir = normal;
            }
            else
            {
                reflectDir.Normalize();
            }

            // Head-on glacis deflection: glance sharply sideways instead of straight back at shooter
            if (Vector2.Dot(reflectDir, -inDir) > 0.88f)
            {
                float sideSign = Rand.Chance(0.5f) ? 1f : -1f;
                reflectDir = RotateVector2(reflectDir, sideSign * Rand.Range(30f, 58f));
            }
        }

        private static Vector2 RotateVector2(Vector2 v, float degrees)
        {
            float rad = degrees * Mathf.Deg2Rad;
            float c = Mathf.Cos(rad);
            float s = Mathf.Sin(rad);
            return new Vector2(v.x * c - v.y * s, v.x * s + v.y * c);
        }
    }
}
