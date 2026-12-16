using System;
using System.Collections.Generic;
using System.Reflection;
using CH4AcKO3.ImmersionCore.Modules;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace CH4AcKO3.ImmersionCore.Vfx
{
    /// <summary>
    /// Radius-scaled explosion shockwaves, directional sparks, debris chips,
    /// rising dark soot clouds, and ground-hugging blast dust integrated with SmokeFieldSimulator.
    /// </summary>
    public static class ExplosionVfxPack
    {
        public const string ModuleId = "core.explosion_vfx";

        private enum BlastKind : byte
        {
            StandardHe = 0,
            Incendiary = 1,
            Emp = 2,
            SmokeOrVapor = 3,
            ChemicalGas = 4
        }

        private struct RecentBlast
        {
            public int MapId;
            public int ThingId;
            public int CellX;
            public int CellZ;
            public int Tick;
            public float Radius;
        }

        private const int DedupRingSize = 32;
        private const int MaxExplosionsPerTick = 4;

        private static readonly RecentBlast[] Recent = new RecentBlast[DedupRingSize];
        private static int recentCursor;
        private static int lastEmitTick = -1;
        private static int emitsThisTick;
        private static bool patched;

        public static SimpleImmersionModule CreateModule() => new(
            ModuleId,
            "爆炸冲击波与翻涌烟云",
            ImmersionModuleCategory.SmokeAndWeather,
            defaultEnabled: true,
            onClear: Reset)
        {
            Description = "为手雷、迫击炮、高爆炮弹与殉爆生成折射冲击波、瞬时火光碎屑以及可随风漂移的爆炸烟云（支持原版与 CE）。"
        };

        private static bool IsActive() =>
            !ImmersionCoreMod.Settings.safeVanillaBypass &&
            ImmersionCoreMod.Settings.enableAtmosphereAndVfx &&
            ImmersionModuleRegistry.IsEnabled(ModuleId);

        public static void Reset()
        {
            Array.Clear(Recent, 0, Recent.Length);
            recentCursor = 0;
            lastEmitTick = -1;
            emitsThisTick = 0;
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

            Type[] sig = { typeof(SoundDef), typeof(List<Thing>) };
            MethodInfo mVanilla = AccessTools.Method(typeof(Explosion), nameof(Explosion.StartExplosion), sig);
            if (mVanilla != null)
            {
                harmony.Patch(mVanilla, postfix: new HarmonyMethod(typeof(ExplosionVfxPack), nameof(Explosion_Start_Postfix)));
            }

            Type ceExpType = AccessTools.TypeByName("CombatExtended.ExplosionCE");
            if (ceExpType != null && typeof(Explosion).IsAssignableFrom(ceExpType))
            {
                MethodInfo mCe = AccessTools.DeclaredMethod(ceExpType, "StartExplosion", sig);
                if (mCe != null)
                {
                    harmony.Patch(mCe, postfix: new HarmonyMethod(typeof(ExplosionVfxPack), nameof(Explosion_Start_Postfix)));
                }
            }
        }

        private static void Explosion_Start_Postfix(Explosion __instance)
        {
            if (__instance == null || !__instance.Spawned || __instance.Map == null || __instance.damType == null)
            {
                return;
            }
            if (__instance.Map != Find.CurrentMap || Find.CameraDriver == null || __instance.radius < 0.7f || !IsActive())
            {
                return;
            }

            IntVec3 cell = __instance.Position;
            Map map = __instance.Map;
            if (!cell.InBounds(map) ||
                !Find.CameraDriver.CurrentViewRect.ExpandedBy(8).Contains(cell) ||
                map.fogGrid.IsFogged(cell))
            {
                return;
            }

            int curTick = Find.TickManager?.TicksGame ?? 0;
            if (lastEmitTick != curTick)
            {
                lastEmitTick = curTick;
                emitsThisTick = 0;
            }
            if (emitsThisTick >= MaxExplosionsPerTick)
            {
                return;
            }

            int mapId = map.uniqueID;
            int thingId = __instance.thingIDNumber;
            float radius = __instance.radius;
            for (int i = 0; i < Recent.Length; i++)
            {
                ref RecentBlast rb = ref Recent[i];
                if (rb.MapId != mapId) continue;
                int dt = curTick - rb.Tick;
                if (dt < 0 || dt > 5) continue;
                if (rb.ThingId == thingId && dt == 0)
                {
                    return;
                }
                if (Mathf.Abs(rb.CellX - cell.x) <= 2 && Mathf.Abs(rb.CellZ - cell.z) <= 2 && radius <= rb.Radius * 1.15f)
                {
                    return;
                }
            }

            Recent[recentCursor] = new RecentBlast
            {
                MapId = mapId,
                ThingId = thingId,
                CellX = cell.x,
                CellZ = cell.z,
                Tick = curTick,
                Radius = radius
            };
            recentCursor = (recentCursor + 1) % Recent.Length;
            emitsThisTick++;

            BlastKind kind = Classify(__instance.damType);
            Vector2 pos = new Vector2(__instance.DrawPos.x, __instance.DrawPos.z);

            Rand.PushState(thingId ^ curTick ^ (cell.x * 73856093) ^ (cell.z * 19349663));
            try
            {
                EmitBlast(map, cell, pos, radius, kind);
            }
            finally
            {
                Rand.PopState();
            }
        }

        private static BlastKind Classify(DamageDef damDef)
        {
            string dn = damDef.defName ?? "";
            if (ContainsCI(dn, "EMP") || ContainsCI(dn, "Electrical"))
            {
                return BlastKind.Emp;
            }
            if (ContainsCI(dn, "Smoke") || ContainsCI(dn, "Extinguish"))
            {
                return BlastKind.SmokeOrVapor;
            }
            if (ContainsCI(dn, "ToxGas") || ContainsCI(dn, "RotStink") || ContainsCI(dn, "DeadlifeDust"))
            {
                return BlastKind.ChemicalGas;
            }
            if (ContainsCI(dn, "Flame") || ContainsCI(dn, "Burn") || ContainsCI(dn, "Prometheum") ||
                ContainsCI(dn, "Incendiary") || ContainsCI(dn, "Thermobaric"))
            {
                return BlastKind.Incendiary;
            }
            return BlastKind.StandardHe;
        }

        private static bool ContainsCI(string src, string token) =>
            src != null && src.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;

        private static void EmitBlast(Map map, IntVec3 cell, Vector2 pos, float rawRadius, BlastKind kind)
        {
            float r = Mathf.Clamp(rawRadius, 0.8f, 12f);
            float scale = Mathf.Clamp(r / 3.0f, 0.45f, 3.0f);
            WeatherAtmosphere atmo = VfxPrimitives.SampleAtmosphere(map);
            bool usesField = SmokeBackendRegistry.UsesFieldRenderer;

            if (kind == BlastKind.SmokeOrVapor || kind == BlastKind.ChemicalGas)
            {
                SmokeFieldSimulator.InjectRadialBlast(map, pos, r * 1.15f + 1.5f, Mathf.Clamp(3.5f + r * 1.3f, 3.5f, 11f));
                if (kind == BlastKind.SmokeOrVapor)
                {
                    SmokeFieldSimulator.InjectSmokeSplat(map, pos, Vector2.zero, Mathf.Clamp(r * 0.72f, 1.0f, 3.8f), 0.75f, channel: 2, highLayer: false);
                }
                return;
            }

            // Air blast impulse + refraction shockwave ring (for HE, Incendiary, and EMP)
            float blastRadius = kind == BlastKind.Emp ? r * 1.15f + 1.8f : r * 1.55f + 2.5f;
            float blastStrength = kind == BlastKind.Emp
                ? Mathf.Clamp(4.5f + r * 1.6f, 4.5f, 14f)
                : Mathf.Clamp(7.0f + r * 3.2f, 7.0f, 28f);
            SmokeFieldSimulator.InjectRadialBlast(map, pos, blastRadius, blastStrength);

            float swEnd = Mathf.Clamp(r * 2.85f + 2.2f, 4.2f, 22f);
            float swLife = Mathf.Clamp(0.18f + r * 0.032f, 0.20f, 0.48f);
            float swIntensity = kind == BlastKind.Incendiary
                ? Mathf.Clamp(0.38f + scale * 0.16f, 0.38f, 0.76f)
                : Mathf.Clamp(0.45f + scale * 0.22f, 0.45f, 0.92f);
            VfxPrimitives.EmitShockwaveDistortion(map, pos, Mathf.Max(0.75f, r * 0.35f), swEnd, swLife, swIntensity);

            TerrainDef td = map.terrainGrid?.TerrainAt(cell);
            bool isWater = td != null && td.IsWater;
            if (isWater)
            {
                VfxPrimitives.EmitWaterRipple(map, pos, Vector2.zero, Mathf.Max(0.6f, r * 0.35f), Mathf.Clamp(r * 1.9f + 1.5f, 2.5f, 14f), 1.45f, 0.34f);
                VfxPrimitives.EmitWaterRipple(map, pos, Vector2.zero, Mathf.Max(0.8f, r * 0.48f), Mathf.Clamp(r * 2.4f + 2.0f, 3.2f, 16f), 1.95f, 0.24f, delaySec: 0.18f);
            }

            if (kind == BlastKind.Emp)
            {
                int arcCount = Mathf.Clamp(Mathf.RoundToInt(6 + r * 2.4f), 6, 18);
                VfxPrimitives.EmitDirectionalSparks(map, pos, new Vector2(0f, 7.5f + r * 0.9f), arcCount, Mathf.PI, Mathf.Clamp(0.65f + scale * 0.25f, 0.65f, 1.35f));
                return;
            }

            // Core flash glow (brief, crisp, never lingers like a white blob)
            VfxPrimitives.Emit(new VfxEmitParams
            {
                Map = map,
                Pos = pos,
                Vel = Vector2.zero,
                DragRate = 4.0f,
                StartSize = Mathf.Clamp(0.75f * scale, 0.45f, 2.2f),
                EndSize = Mathf.Clamp((1.95f + r * 0.48f) * (kind == BlastKind.Incendiary ? 1.15f : 1.0f), 1.2f, 6.8f),
                ExpandPower = 0.42f,
                LifeSec = kind == BlastKind.Incendiary ? 0.22f : 0.14f,
                PeakAlpha = kind == BlastKind.Incendiary ? 0.78f : 0.72f,
                FadeInFrac = 0.05f,
                FadeOutPower = 1.95f,
                WindSensitivity = 0f,
                StretchStart = 1f,
                StretchEnd = 1f,
                AutoRandomRot = true,
                Sprite = VfxSprite.CloudBillow,
                Palette = VfxPalette.MuzzleCore,
                Layer = VfxLayer.OverheadGlow,
                BlendMode = VfxBlendMode.AdditiveGlow
            });
            VfxPrimitives.Emit(new VfxEmitParams
            {
                Map = map,
                Pos = pos + Rand.InsideUnitCircle * (0.20f * scale),
                Vel = Vector2.zero,
                DragRate = 3.2f,
                StartSize = Mathf.Clamp(0.95f * scale, 0.55f, 2.8f),
                EndSize = Mathf.Clamp(2.5f + r * 0.62f, 1.5f, 8.2f),
                ExpandPower = 0.48f,
                LifeSec = kind == BlastKind.Incendiary ? 0.28f : 0.20f,
                PeakAlpha = 0.64f,
                FadeInFrac = 0.06f,
                FadeOutPower = 1.85f,
                WindSensitivity = 0f,
                StretchStart = 1f,
                StretchEnd = 1f,
                AutoRandomRot = true,
                Sprite = VfxSprite.CloudBillow,
                Palette = VfxPalette.MuzzleFlash,
                Layer = VfxLayer.OverheadGlow,
                BlendMode = VfxBlendMode.AdditiveGlow
            });

            // Radial hot sparks
            int sparkCount = r < 1.8f
                ? 4
                : Mathf.Clamp(Mathf.RoundToInt((kind == BlastKind.Incendiary ? 6 : 4) + r * 2.2f), 5, 18);
            VfxPrimitives.EmitDirectionalSparks(
                map,
                pos,
                new Vector2(0f, 6.2f + r * 0.95f),
                count: sparkCount,
                spreadRad: Mathf.PI,
                sizeScale: Mathf.Clamp(0.60f + scale * 0.30f, 0.60f, 1.45f));

            // Fast ballistic surface debris chips (exempted from slow smoke speed clamp)
            if (kind == BlastKind.StandardHe)
            {
                VfxPalette groundPal = VfxPrimitives.ResolveTerrainDustPalette(map, cell, in atmo, out _);
                VfxPalette chipPal = (groundPal == VfxPalette.RoadMist || groundPal == VfxPalette.WaterRipple)
                    ? VfxPalette.StoneDebris
                    : groundPal;
                bool useChipSprite = groundPal == VfxPalette.RoadMist || groundPal == VfxPalette.StoneDebris || groundPal == VfxPalette.WoodDebris;
                int debrisCount = r < 1.8f ? 3 : Mathf.Clamp(Mathf.RoundToInt(4 + r * 1.8f), 4, 14);

                for (int i = 0; i < debrisCount; i++)
                {
                    float ang = Rand.Range(0f, Mathf.PI * 2f);
                    float spd = Rand.Range(5.0f, 9.5f + r * 0.65f);
                    float sz = Rand.Range(0.22f, 0.42f) * Mathf.Clamp(0.65f + scale * 0.25f, 0.65f, 1.35f);
                    VfxPrimitives.EmitParticle(new VfxEmitParams
                    {
                        Map = map,
                        Pos = pos + Rand.InsideUnitCircle * (0.28f * scale),
                        Vel = new Vector2(Mathf.Cos(ang) * spd, Mathf.Sin(ang) * spd),
                        DragRate = Rand.Range(3.4f, 4.8f),
                        WindSensitivity = 0.08f,
                        LifeSec = Rand.Range(0.22f, 0.55f),
                        StartSize = sz,
                        EndSize = sz * 1.12f,
                        PeakAlpha = 0.68f,
                        FadeInFrac = 0.04f,
                        FadeOutPower = 1.45f,
                        AlignToVelocity = true,
                        StretchStart = 1.55f,
                        StretchEnd = 1.05f,
                        SpinDegPerSec = useChipSprite ? Rand.Range(-380f, 380f) : 0f,
                        Sprite = useChipSprite ? VfxSprite.DebrisChip : VfxSprite.GranularGrit,
                        Palette = chipPal,
                        Layer = VfxLayer.MidPlume
                    }, fastDebris: true);
                }
            }

            // Rising soot cloud + outer ground dust skirt (wind-drifting + wall-colliding)
            int sootCount = r < 1.8f ? 1 : Mathf.Clamp(Mathf.RoundToInt(2 + r * 0.55f), 2, 5);
            if (usesField)
            {
                float sootRadius = Mathf.Clamp(r * 0.48f + 0.55f, 0.85f, 3.6f);
                float sootDens = Mathf.Clamp(0.45f + scale * 0.28f, 0.45f, 1.25f);
                SmokeFieldSimulator.InjectSmokeSplat(map, pos, Vector2.zero, sootRadius, sootDens, channel: 0, highLayer: true);

                if (r >= 3.2f)
                {
                    int ringPts = r >= 5.5f ? 4 : 3;
                    for (int i = 0; i < ringPts; i++)
                    {
                        float a = (Mathf.PI * 2f * i) / ringPts + Rand.Range(-0.35f, 0.35f);
                        Vector2 offDir = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
                        SmokeFieldSimulator.InjectSmokeSplat(
                            map,
                            pos + offDir * (r * 0.35f),
                            offDir * (1.2f + r * 0.25f),
                            sootRadius * 0.72f,
                            sootDens * 0.65f,
                            channel: 0,
                            highLayer: true);
                    }
                }

                // Ground-hugging outer dust or water/snow mist
                int dustChannel = (isWater || atmo.SnowRate > 0.2f || (map.snowGrid != null && map.snowGrid.GetDepth(cell) >= 0.2f)) ? 2 : 1;
                float dustDens = (dustChannel == 1)
                    ? Mathf.Clamp(0.42f * (1f - 0.65f * atmo.RainRate), 0.14f, 0.55f)
                    : 0.34f;
                SmokeFieldSimulator.InjectSmokeSplat(map, pos, Vector2.zero, Mathf.Clamp(r * 0.68f + 0.75f, 1.1f, 4.2f), dustDens, channel: dustChannel, highLayer: false);
            }

            float particleAlphaScale = usesField ? 0.55f : 1.0f;
            for (int i = 0; i < sootCount; i++)
            {
                float ang = Rand.Range(0f, Mathf.PI * 2f);
                Vector2 offset = new Vector2(Mathf.Cos(ang), Mathf.Sin(ang)) * Rand.Range(0.05f, r * 0.28f);
                Vector2 drift = offset.sqrMagnitude > 0.001f ? offset.normalized * Rand.Range(0.55f, 1.45f) : Rand.InsideUnitCircle * 0.8f;
                float s0 = Mathf.Clamp(0.65f * scale * Rand.Range(0.8f, 1.15f), 0.45f, 2.2f);
                VfxPrimitives.EmitParticle(new VfxEmitParams
                {
                    Map = map,
                    Pos = pos + offset,
                    Vel = drift,
                    DragRate = 1.15f,
                    Buoyancy = 0.24f,
                    TurbulenceAmp = 0.34f,
                    StartSize = s0,
                    EndSize = s0 * Rand.Range(2.4f, 3.4f),
                    ExpandPower = 0.72f,
                    LifeSec = Rand.Range(2.2f, 4.4f),
                    DelaySec = i * 0.04f,
                    PeakAlpha = Mathf.Clamp((0.36f + scale * 0.08f) * particleAlphaScale, 0.14f, 0.52f),
                    FadeInFrac = 0.08f,
                    FadeOutPower = 1.75f,
                    WindSensitivity = 1.15f,
                    RainWashout = 0.15f,
                    AutoRandomRot = true,
                    SpinDegPerSec = Rand.Range(-28f, 28f),
                    Sprite = (i & 1) == 0 ? VfxSprite.CloudBillow : VfxSprite.VortexSwirl,
                    Palette = (kind == BlastKind.Incendiary || (i & 1) == 0) ? VfxPalette.EngineDamage : VfxPalette.ExhaustHeavy,
                    Layer = VfxLayer.OverheadSmoke,
                    BlendMode = VfxBlendMode.Alpha
                });
            }

            int skirtCount = r < 1.8f ? 1 : Mathf.Clamp(Mathf.RoundToInt(2 + r * 0.45f), 2, 4);
            VfxPalette skirtPal = isWater
                ? VfxPalette.SteamCold
                : VfxPrimitives.ResolveTerrainDustPalette(map, cell, in atmo, out _);
            if (skirtPal == VfxPalette.WaterRipple) skirtPal = VfxPalette.SteamCold;

            for (int i = 0; i < skirtCount; i++)
            {
                float ang = (Mathf.PI * 2f * i) / skirtCount + Rand.Range(-0.45f, 0.45f);
                Vector2 radial = new Vector2(Mathf.Cos(ang), Mathf.Sin(ang));
                float s0 = Mathf.Clamp(0.55f * scale, 0.40f, 1.75f);
                VfxPrimitives.EmitParticle(new VfxEmitParams
                {
                    Map = map,
                    Pos = pos + radial * (r * 0.22f),
                    Vel = radial * Rand.Range(1.4f, 2.8f + r * 0.25f),
                    DragRate = 1.65f,
                    Buoyancy = 0.06f,
                    TurbulenceAmp = 0.26f,
                    StartSize = s0,
                    EndSize = s0 * Rand.Range(2.2f, 3.1f),
                    ExpandPower = 0.78f,
                    LifeSec = Rand.Range(1.35f, 2.65f),
                    DelaySec = 0.04f + i * 0.025f,
                    PeakAlpha = Mathf.Clamp((0.30f * (isWater ? 0.85f : 1f - 0.55f * atmo.RainRate)) * particleAlphaScale, 0.08f, 0.38f),
                    FadeInFrac = 0.10f,
                    FadeOutPower = 1.65f,
                    WindSensitivity = 1.10f,
                    RainWashout = isWater ? 0.2f : 0.75f,
                    AutoRandomRot = true,
                    SpinDegPerSec = Rand.Range(-22f, 22f),
                    Sprite = VfxSprite.CloudBillow,
                    Palette = skirtPal,
                    Layer = VfxLayer.GroundHug,
                    BlendMode = VfxBlendMode.Alpha
                });
            }

            if (r >= 2.4f || kind == BlastKind.Incendiary)
            {
                VfxPrimitives.EmitHeatPlume(
                    map,
                    pos,
                    atmo.WindDir.sqrMagnitude > 0.01f ? atmo.WindDir : Vector2.up,
                    speed: 0.75f,
                    width: Mathf.Clamp(r * 0.75f, 1.1f, 4.2f),
                    length: Mathf.Clamp(r * 1.15f, 1.8f, 6.2f),
                    lifeSec: kind == BlastKind.Incendiary ? 1.85f : 1.35f,
                    intensity: kind == BlastKind.Incendiary ? 0.78f : 0.62f,
                    windSensitivity: 0.70f);
            }
        }
    }
}
