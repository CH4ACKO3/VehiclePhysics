using CH4AcKO3.ImmersionCore.Vfx;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public enum PlumeShape : byte
    {
        Billow = 0,
        Wisp = 1,
        ClumpGrit = 2,
        Swirl = 3,
        Auto = 255
    }

    public enum PlumePalette : byte
    {
        ExhaustIdle = 0,
        ExhaustHeavy = 1,
        EngineDamage = 2,
        DustSoil = 3,
        DustSand = 4,
        SpraySnow = 5,
        SprayMud = 6,
        RoadMist = 7
    }

    /// <summary>
    /// Thin compatibility facade delegating all dust, smoke, exhaust, and water-ripple rendering
    /// to ImmersionCore's unified zero-GC GPU visual primitives engine (<see cref="VfxPrimitives"/>).
    /// </summary>
    internal static class VehicleDustPlumeRenderer
    {
        public static void ApplyPatches(Harmony harmony) { }

        public static void EmitWaterRipple(
            Map map,
            Vector2 pos,
            Vector2 driftVel,
            float startSize,
            float endSize,
            float lifeSec,
            float peakAlpha,
            float stretch = 1.0f,
            float rotDeg = 0f,
            float delaySec = 0f)
        {
            VfxPrimitives.EmitWaterRipple(map, pos, driftVel, startSize, endSize, lifeSec, peakAlpha, stretch, rotDeg, delaySec);
        }

        public static void Emit(
            Map map,
            Vector2 pos,
            Vector2 initialVel,
            float startSize,
            float endSize,
            float lifeSec,
            float peakAlpha,
            PlumePalette palette,
            float windSensitivity = 1.0f,
            float dragRate = 2.4f,
            bool isExhaust = false,
            float stretch = 1.0f,
            float delaySec = 0f,
            PlumeShape shape = PlumeShape.Auto)
        {
            VfxPalette vPal = MapPalette(palette);
            VfxSprite vSprite = MapSprite(shape, isExhaust, vPal, stretch);
            float spreadMult = startSize > 0.01f ? endSize / startSize : 2.5f;

            if (isExhaust)
            {
                VfxPrimitives.EmitThermalSmoke(
                    map, pos, initialVel, startSize, spreadMult, lifeSec, peakAlpha, vPal,
                    buoyancy: 0.24f, windSensitivity: windSensitivity, dragRate: dragRate,
                    delaySec: delaySec, spriteOverride: vSprite);
            }
            else
            {
                VfxPrimitives.EmitGroundDust(
                    map, pos, initialVel, startSize, spreadMult, lifeSec, peakAlpha, vPal, vSprite,
                    groundHugging: false, windSensitivity: windSensitivity, dragRate: dragRate,
                    stretch: stretch, delaySec: delaySec, subtleLift: 0.08f);
            }
        }

        public static VfxPalette ResolveVfxGroundDustPalette(TerrainPhysicsSample surf, in WeatherAtmosphere atmo)
        {
            switch (surf.SurfaceKind)
            {
                case TerrainSurfaceKind.Snow:
                case TerrainSurfaceKind.Ice:
                    return VfxPalette.SpraySnow;
                case TerrainSurfaceKind.Mud:
                    return VfxPalette.SprayMud;
                case TerrainSurfaceKind.Sand:
                    return VfxPalette.DustSand;
                case TerrainSurfaceKind.Paved:
                    return VfxPalette.RoadMist;
                default:
                    return surf.RainRate > 0.28f || atmo.RainRate > 0.28f ? VfxPalette.DustWetSoil : VfxPalette.DustSoil;
            }
        }

        public static PlumePalette ResolveGroundDustPalette(TerrainPhysicsSample surf)
        {
            switch (surf.SurfaceKind)
            {
                case TerrainSurfaceKind.Snow:
                case TerrainSurfaceKind.Ice:
                    return PlumePalette.SpraySnow;
                case TerrainSurfaceKind.Mud:
                    return PlumePalette.SprayMud;
                case TerrainSurfaceKind.Sand:
                    return PlumePalette.DustSand;
                case TerrainSurfaceKind.Paved:
                    return PlumePalette.RoadMist;
                default:
                    return PlumePalette.DustSoil;
            }
        }

        private static VfxPalette MapPalette(PlumePalette p)
        {
            return p switch
            {
                PlumePalette.ExhaustIdle => VfxPalette.ExhaustIdle,
                PlumePalette.ExhaustHeavy => VfxPalette.ExhaustHeavy,
                PlumePalette.EngineDamage => VfxPalette.EngineDamage,
                PlumePalette.DustSand => VfxPalette.DustSand,
                PlumePalette.SpraySnow => VfxPalette.SpraySnow,
                PlumePalette.SprayMud => VfxPalette.SprayMud,
                PlumePalette.RoadMist => VfxPalette.RoadMist,
                _ => VfxPalette.DustSoil
            };
        }

        private static VfxSprite MapSprite(PlumeShape shape, bool isExhaust, VfxPalette pal, float stretch)
        {
            if (shape != PlumeShape.Auto)
            {
                return (VfxSprite)shape;
            }
            if (isExhaust)
            {
                return Rand.Chance(0.55f) ? VfxSprite.VortexSwirl : VfxSprite.CloudBillow;
            }
            if (pal == VfxPalette.SprayMud)
            {
                return Rand.Chance(0.65f) ? VfxSprite.GranularGrit : VfxSprite.CloudBillow;
            }
            if (stretch >= 1.35f)
            {
                return Rand.Chance(0.60f) ? VfxSprite.CloudWisp : VfxSprite.VortexSwirl;
            }
            return (VfxSprite)Rand.RangeInclusive(0, 3);
        }
    }
}
