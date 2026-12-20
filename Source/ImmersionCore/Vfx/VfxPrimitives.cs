using System;
using System.Collections.Generic;
using System.Threading;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Rand = CH4AcKO3.ImmersionCore.Vfx.ParticleRandom;
using CH4AcKO3.ImmersionCore.Fx;
using CH4AcKO3.ImmersionCore.Modules;
using CH4AcKO3.ImmersionCore.Profiling;

namespace CH4AcKO3.ImmersionCore.Vfx
{
    // Particle admission depends on the local camera and pool capacity. Never advance
    // the simulation RNG from this renderer.
    internal static class ParticleRandom
    {
#if NETFRAMEWORK
        [System.ThreadStatic] private static System.Random random;
        private static float Sample() => (float)(random ??= new System.Random()).NextDouble();
#else
        private static float Sample() => System.Random.Shared.NextSingle();
#endif
        public static float Range(float min, float max) => min + Sample() * (max - min);
        public static bool Chance(float probability) => Sample() < probability;
        public static Vector2 InsideUnitCircle
        {
            get
            {
                Vector2 v;
                do v = new Vector2(Range(-1f, 1f), Range(-1f, 1f)); while (v.sqrMagnitude > 1f);
                return v;
            }
        }
    }

    /// <summary>
    /// Reusable procedural GPU sprite shapes shared across all atmospheric, lighting &amp; vehicle VFX.
    /// Every shape is generated once at 64x64 (~16 KB VRAM each) with zero external texture dependencies.
    /// </summary>
    public enum VfxSprite : byte
    {
        CloudBillow = 0,    // Asymmetric multi-lobe volumetric rolling dust/smoke cloud
        CloudWisp = 1,      // Wind-sheared feathered elongated wispy tendril
        GranularGrit = 2,   // Textured granular soil/sand/mud/wood spray with soft core
        VortexSwirl = 3,    // Curling hollow-core vortex smoke/exhaust eddy
        WaterRing = 4,      // Delicate thin water wave crest + darker trough refraction
        SparkStreak = 5,    // Crisp hot elongated directional spark streak
        SoftGlow = 6,       // Smooth inverse-square radial light bloom (muzzle flash / glow)
        DebrisChip = 7,     // Sharp angular wood-splinter / stone-chip burst cluster
        HeadlightCone = 8,  // Smooth forward-projecting tapered headlight beam cone
        MuzzleJet = 9       // High-detail supersonic Mach-diamond & turbulent flame tongue plume
    }

    /// <summary>
    /// GPU shader/blend pipeline for each particle primitive.
    /// </summary>
    public enum VfxBlendMode : byte
    {
        Alpha = 0,            // Standard translucent alpha blend (ShaderDatabase.Transparent, queue 3000)
        AdditiveGlow = 1,     // Unlit additive lighting/flashes/sparks/headlights (ShaderDatabase.MoteGlow, queue 3151)
        HeatShimmer = 2,      // GPU-scrolling refractive heat haze (MoteHeatDistortionIntense, queue 3152)
        ShockwaveDistort = 3  // Radial background-grab air shockwave refraction (MoteGlowDistortBG, queue 3152)
    }

    /// <summary>
    /// Calibrated color palettes lazily baked into quantized alpha-ladder Materials on first use.
    /// </summary>
    public enum VfxPalette : byte
    {
        ExhaustIdle = 0,   // Pale light grey-blue engine exhaust
        ExhaustHeavy = 1,  // Dense dark diesel soot under high load
        EngineDamage = 2,  // Thick oily black smoke from damaged engine
        DustSoil = 3,      // Warm earthy brown-tan dry soil dust
        DustWetSoil = 4,   // Darker heavy damp soil / rain-beaten earth dust
        DustSand = 5,      // Bright warm desert sand cloud
        SpraySnow = 6,     // Crisp bright white snow mist / spindrift
        SprayMud = 7,      // Heavy dark wet mud clods/spray
        RoadMist = 8,      // Cool grey rubber/rain road mist
        WaterRipple = 9,   // Translucent water-glint pale aqua
        WoodDebris = 10,   // Bark/foliage olive-brown dust & splinters
        StoneDebris = 11,  // Concrete/masonry pale grey-tan rubble dust
        SparkHot = 12,     // Incandescent yellow-orange metal spark
        MuzzleFlash = 13,  // Warm fiery orange-gold muzzle flash bloom
        SteamCold = 14,    // Cool pale condensing vapor / cold-start mist
        BloodMist = 15,    // Muted crimson impact mist
        BlindSmoke = 16,   // Calibrated neutral warm-grey matching native RimWorld BlindSmoke
        HeadlightWarm = 17,// Warm halogen / xenon headlight beam tint
        MuzzleCore = 18    // Blinding incandescent white-gold supersonic Mach core
    }

    /// <summary>
    /// Vertical render plane stratification for true 2.5D depth layering.
    /// </summary>
    public enum VfxLayer : byte
    {
        WaterSurface = 0,   // Above water & ruts, strictly below hull & shadow
        GroundHug = 1,      // Low ground-hugging dust rolling outward from beneath tracks/hull
        MidPlume = 2,       // Lofting airborne dust hazes, blast billows, sparks & debris
        OverheadSmoke = 3,  // Rising hot exhaust, damaged engine smoke & gunsmoke
        OverheadGlow = 4,   // Additive flashes, headlights & refractive heat/shockwaves
        SubVehicleGlow = 5  // Ground-fire embers & convective heat plumes hardware Z-occluded below vehicle hulls
    }

    /// <summary>
    /// Per-frame cached weather, sky-lighting &amp; atmospheric state.
    /// </summary>
    public readonly struct WeatherAtmosphere
    {
        public readonly Vector2 WindDir;
        public readonly float WindSpeed;
        public readonly Vector2 WindVel;
        public readonly float RainRate;
        public readonly float SnowRate;
        public readonly float OutdoorTempC;
        public readonly float SkyGlow;        // 0 = pitch night, 1 = bright noon
        public readonly float ColdFactor;     // 0 when >= 12C, ramps to 1 at <= -8C
        public readonly float HeatFactor;     // 0 when <= 30C, ramps to 1 at >= 44C
        public readonly float Humidity;       // 0..1 combined rain/snow wetness

        public WeatherAtmosphere(
            Vector2 windDir,
            float windSpeed,
            Vector2 windVel,
            float rainRate,
            float snowRate,
            float outdoorTempC,
            float skyGlow)
        {
            WindDir = windDir;
            WindSpeed = windSpeed;
            WindVel = windVel;
            RainRate = rainRate;
            SnowRate = snowRate;
            OutdoorTempC = outdoorTempC;
            SkyGlow = skyGlow;
            ColdFactor = Mathf.Clamp01((12f - outdoorTempC) / 20f);
            HeatFactor = Mathf.Clamp01((outdoorTempC - 28f) / 16f);
            Humidity = Mathf.Clamp01(rainRate * 1.15f + snowRate * 0.55f);
        }
    }

    /// <summary>
    /// Atomic emission descriptor for the unified multithreaded zero-GC GPU visual engine.
    /// </summary>
    public struct VfxEmitParams
    {
        public Map Map;
        public Vector2 Pos;
        public Vector2 Vel;
        public float DragRate;
        public float Buoyancy;
        public float TurbulenceAmp;
        public float StartSize;
        public float EndSize;
        public float ExpandPower;
        public float LifeSec;
        public float DelaySec;
        public float PeakAlpha;
        public float FadeInFrac;
        public float FadeOutPower;
        public float WindSensitivity;
        public float RainWashout;
        public float ColdCondense;
        public float StretchStart;
        public float StretchEnd;
        public float RotDeg;
        public float SpinDegPerSec;
        public bool AlignToVelocity;
        public bool AutoRandomRot;
        public VfxSprite Sprite;
        public VfxPalette Palette;
        public VfxLayer Layer;
        public VfxBlendMode BlendMode;
        public int EmitterId;
    }

    /// <summary>
    /// High-efficiency, lock-free multithreaded GPU Visual &amp; Atmospheric Simulation Engine:
    /// - Offloads 100% of particle kinematics, aerodynamic flow-field parting, turbulence &amp; TRS matrix math
    ///   to a background ThreadPool worker using zero-GC double-buffered dense swap-remove arrays (zero TPS cost!).
    /// - Native GPU shaders: Alpha dust/smoke/ripples, Unlit Additive lighting (MoteGlow) for headlights/flashes/sparks,
    ///   GPU-scrolling Heat Haze (MoteHeatDistortionIntense), and Radial Air-Shockwave Refraction (MoteGlowDistortBG).
    /// - Global Ambient Weather visuals: ground-skimming snow spindrift (dynamically parted by vehicles!) &amp; desert heat haze.
    /// - Native RimWorld GasGrid smoke/gas parting with 3ns empty-map fast-path.
    /// Ready for direct extraction into a standalone prerequisite API mod.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class VfxPrimitives
    {
        private struct FlowDisturber
        {
            public int MapId;
            public int Id;
            public Vector2 Pos;
            public Vector2 Vel;
            public Vector2 Right;
            public Vector2 Forward;
            public float HalfW;
            public float HalfL;
            public float Speed;
            public float MoveSign;
            public float Strength;
            public float ExpireSimTime;
            public bool IsRadialBlast;
            public bool Active;
        }

        private struct Particle
        {
            public bool FastDebris;
            public int MapId;
            public Vector2 Pos;
            public Vector2 Vel;
            public float DragRate;
            public float Buoyancy;
            public float TurbulenceAmp;
            public float TurbPhase;
            public float StartSize;
            public float EndSize;
            public float ExpandPower;
            public float AgeSec;
            public float LifeSec;
            public float PeakAlpha;
            public float FadeInFrac;
            public float FadeOutPower;
            public float WindSensitivity;
            public float StretchStart;
            public float StretchEnd;
            public float RotDeg;
            public float SpinDegPerSec;
            public int EmitterId;
            public VfxSprite Sprite;
            public VfxPalette Palette;
            public VfxLayer Layer;
            public VfxBlendMode BlendMode;
            public bool Active;
        }

        // Pre-computed GPU draw command produced entirely on the background worker thread!
        private struct RenderItem
        {
            public Matrix4x4 Matrix;
            public VfxBlendMode BlendMode;
            public VfxSprite Sprite;
            public VfxPalette Palette;
            public byte Bucket;
        }

        private const int MaxParticles = 896;
        private const int MaxPendingEmits = 256;
        private const int MaxDisturbers = 32;
        private const int SpriteCount = 10;
        private const int AlphaBuckets = 16;

        private static readonly AccessTools.FieldRef<GasGrid, bool> RefAnyGasEverAdded =
            AccessTools.FieldRefAccess<GasGrid, bool>("anyGasEverAdded");

        private static readonly Vector2 BaseWindDir = new Vector2(0.92f, 0.39f);

        // Background-worker-exclusive particle array (dense swap-remove!)
        private static readonly Particle[] WorkerParticles = new Particle[MaxParticles];
        private static int workerActiveCount;
        private static int workerOverwriteCursor;

        // Staging buffers written on main thread -> copied once into worker buffers when worker is idle
        private static readonly Particle[] PendingEmits = new Particle[MaxPendingEmits];
        private static int pendingEmitCount;
        private static readonly Particle[] WorkerEmits = new Particle[MaxPendingEmits];
        private static int workerEmitCount;

        private static readonly FlowDisturber[] MainDisturbers = new FlowDisturber[MaxDisturbers];
        private static int mainDisturberCount;
        private static readonly FlowDisturber[] WorkerDisturbers = new FlowDisturber[MaxDisturbers];
        private static int workerDisturberCount;

        // Double-buffered render lists (Worker writes backBuf; Main Thread draws frontBuf -> ZERO lock, ZERO stall!)
        private static RenderItem[] frontRenderBuf = new RenderItem[MaxParticles];
        private static int frontRenderCount;
        private static int frontRenderMapId = -1;
        private static int frontRenderSessionId = -1;
        private static RenderItem[] backRenderBuf = new RenderItem[MaxParticles];
        private static int backRenderCount;
        private static int backRenderMapId = -1;
        private static int backRenderSessionId = -1;

        // Worker handoff state (strict acquire/release ownership via Volatile workerRunning)
        private static int workerRunning;
        private static readonly WaitCallback WorkerDelegate = RunWorkerSimBatch;
        private static int workerMapId;
        private static int workerSessionId;
        private static float workerSimDt;
        private static float workerSimClock;
        private static WeatherAtmosphere workerAtmo;
        private static int workerViewMinX, workerViewMaxX, workerViewMinZ, workerViewMaxZ;
        private static float workerZoomCullMinSize;
        private static float workerYWater, workerYGroundHug, workerYMidPlume, workerYOverhead, workerYGlow, workerYSubVehicleGlow;
        private static uint workerRngState = 0x9E3779B9u;

        // Lightweight pooled viewport wall + roof occupancy grid (Bit 0 = FullWall, Bit 1 = Roofed) synced to worker thread every ~15 frames!
        private const int MaxEnvGridCells = 16384;
        private static readonly byte[] MainEnvFlags = new byte[MaxEnvGridCells];
        private static readonly byte[] WorkerEnvFlags = new byte[MaxEnvGridCells];
        private static int mainEnvMinX, mainEnvMinZ, mainEnvW, mainEnvH;
        private static int workerEnvMinX, workerEnvMinZ, workerEnvW, workerEnvH;
        private static int lastEnvSyncFrame = -999;
        private static int lastEnvSyncMapId = -1;
        private static CellRect lastEnvSyncRect;
        private static int mainEnvGen;
        private static int workerEnvGen;

        private static float lastUpdateRealTime = -1f;
        private static float simClockSec;

        private static bool gpuReady;
        private static Mesh unitQuadMesh;
        private static Texture2D[] spriteTextures;
        private static Texture2D heatWaveTex;
        private static Texture2D heatMaskTex;
        private static Texture2D heatPlumeMaskTex;
        private static Texture2D shockwaveRingTex;
        private static Texture2D blackTex;
        private static Shader shaderHeatDistort;
        private static Shader shaderShockwaveDistort;
        private static readonly Dictionary<int, Material[]> MaterialLadderCache = new();
        private static readonly Dictionary<TerrainDef, (VfxPalette Palette, bool HardSurface, bool DrySoilLike)> TerrainDustCache = new(64);

        private static readonly Color[] PaletteColors =
        {
            new Color(0.75f, 0.78f, 0.82f, 1f), // 0  ExhaustIdle
            new Color(0.17f, 0.16f, 0.15f, 1f), // 1  ExhaustHeavy
            new Color(0.09f, 0.09f, 0.10f, 1f), // 2  EngineDamage
            new Color(0.57f, 0.50f, 0.40f, 1f), // 3  DustSoil
            new Color(0.40f, 0.34f, 0.27f, 1f), // 4  DustWetSoil
            new Color(0.81f, 0.73f, 0.53f, 1f), // 5  DustSand
            new Color(0.92f, 0.96f, 1.00f, 1f), // 6  SpraySnow
            new Color(0.29f, 0.22f, 0.16f, 1f), // 7  SprayMud
            new Color(0.68f, 0.72f, 0.76f, 1f), // 8  RoadMist
            new Color(0.72f, 0.84f, 0.90f, 1f), // 9  WaterRipple
            new Color(0.46f, 0.43f, 0.29f, 1f), // 10 WoodDebris
            new Color(0.62f, 0.60f, 0.56f, 1f), // 11 StoneDebris
            new Color(1.00f, 0.82f, 0.42f, 1f), // 12 SparkHot
            new Color(1.00f, 0.70f, 0.28f, 1f), // 13 MuzzleFlash
            new Color(0.84f, 0.88f, 0.92f, 1f), // 14 SteamCold
            new Color(0.56f, 0.11f, 0.11f, 1f), // 15 BloodMist
            new Color(0.68f, 0.67f, 0.63f, 1f), // 16 BlindSmoke
            new Color(1.00f, 0.94f, 0.80f, 1f), // 17 HeadlightWarm
            new Color(1.00f, 0.97f, 0.84f, 1f)  // 18 MuzzleCore
        };

        private static readonly float[] PaletteMaxAlpha =
        {
            0.66f, // ExhaustIdle
            0.70f, // ExhaustHeavy
            0.72f, // EngineDamage
            0.64f, // DustSoil
            0.62f, // DustWetSoil
            0.64f, // DustSand
            0.66f, // SpraySnow
            0.68f, // SprayMud
            0.58f, // RoadMist
            0.36f, // WaterRipple
            0.64f, // WoodDebris
            0.66f, // StoneDebris
            0.96f, // SparkHot
            0.94f, // MuzzleFlash
            0.56f, // SteamCold
            0.70f, // BloodMist
            0.58f, // BlindSmoke
            0.52f, // HeadlightWarm
            0.98f  // MuzzleCore
        };

        private static Map cachedAtmoMap;
        private static int cachedAtmoFrame = -1;
        private static WeatherAtmosphere cachedAtmo;

        internal static void ApplyPatches(Harmony harmony)
        {
            var mDraw = AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings));
            if (mDraw != null)
            {
                harmony.Patch(mDraw, postfix: new HarmonyMethod(typeof(VfxPrimitives), nameof(DrawDynamicThings_Postfix)));
            }
        }

        public static void ClearAll()
        {
            // Ensure any in-flight background batch finishes (< 0.05ms) before resetting shared buffers
            SpinWait sw = default;
            while (Volatile.Read(ref workerRunning) != 0)
            {
                sw.SpinOnce();
            }

            workerActiveCount = 0;
            workerOverwriteCursor = 0;
            pendingEmitCount = 0;
            workerEmitCount = 0;
            mainDisturberCount = 0;
            workerDisturberCount = 0;
            frontRenderCount = 0;
            frontRenderMapId = -1;
            frontRenderSessionId = -1;
            backRenderCount = 0;
            backRenderMapId = -1;
            backRenderSessionId = -1;
            lastUpdateRealTime = -1f;
            cachedAtmoMap = null;
            cachedAtmoFrame = -1;
            FxEngine.ClearAll();
        }

        public static void ClearMap(int mapId)
        {
            SpinWait sw = default;
            while (Volatile.Read(ref workerRunning) != 0)
            {
                sw.SpinOnce();
            }

            for (int i = workerActiveCount - 1; i >= 0; i--)
            {
                if (WorkerParticles[i].MapId == mapId)
                {
                    int last = --workerActiveCount;
                    if (i != last) WorkerParticles[i] = WorkerParticles[last];
                    WorkerParticles[last] = default;
                }
            }
            if (workerActiveCount == 0 || workerOverwriteCursor >= workerActiveCount)
            {
                workerOverwriteCursor = 0;
            }

            for (int i = pendingEmitCount - 1; i >= 0; i--)
            {
                if (PendingEmits[i].MapId == mapId)
                {
                    int last = --pendingEmitCount;
                    if (i != last) PendingEmits[i] = PendingEmits[last];
                    PendingEmits[last] = default;
                }
            }

            for (int i = mainDisturberCount - 1; i >= 0; i--)
            {
                if (MainDisturbers[i].MapId == mapId)
                {
                    int last = --mainDisturberCount;
                    if (i != last) MainDisturbers[i] = MainDisturbers[last];
                    MainDisturbers[last].Active = false;
                }
            }

            if (frontRenderMapId == mapId)
            {
                frontRenderCount = 0;
                frontRenderMapId = -1;
                frontRenderSessionId = -1;
            }
            if (backRenderMapId == mapId)
            {
                backRenderCount = 0;
                backRenderMapId = -1;
                backRenderSessionId = -1;
            }
            if (cachedAtmoMap != null && cachedAtmoMap.uniqueID == mapId)
            {
                cachedAtmoMap = null;
                cachedAtmoFrame = -1;
            }
            if (lastEnvSyncMapId == mapId)
            {
                lastEnvSyncMapId = -1;
                lastEnvSyncFrame = -999;
                mainEnvW = 0;
                mainEnvH = 0;
            }
        }

        // ==================== 1. ATMOSPHERE API ====================

        public static WeatherAtmosphere SampleAtmosphere(Map map)
        {
            if (map == null)
            {
                return new WeatherAtmosphere(BaseWindDir, 0.5f, BaseWindDir * 0.9f, 0f, 0f, 20f, 1f);
            }

            int frame = Time.frameCount;
            if (cachedAtmoMap == map && cachedAtmoFrame == frame)
            {
                return cachedAtmo;
            }

            float rawWind = map.windManager != null ? Mathf.Clamp(map.windManager.WindSpeed, 0.05f, 3.0f) : 0.5f;
            float rain = map.weatherManager != null ? Mathf.Clamp01(map.weatherManager.RainRate) : 0f;
            float snow = map.weatherManager != null ? Mathf.Clamp01(map.weatherManager.SnowRate) : 0f;
            float tempC = map.mapTemperature != null ? map.mapTemperature.OutdoorTemp : 20f;
            float skyGlow = map.skyManager != null ? Mathf.Clamp01(map.skyManager.CurSkyGlow) : 1f;

            float mapAngleOffset = ((map.uniqueID * 1103515245 + 12345) & 1023) * (2f * Mathf.PI / 1024f);
            float slowDriftRad = Mathf.Sin(simClockSec * 0.018f + mapAngleOffset) * 0.65f + simClockSec * 0.008f;
            float gust = 1f + 0.22f * Mathf.Sin(simClockSec * 0.65f) + 0.14f * Mathf.Sin(simClockSec * 1.72f + 1.3f);
            float swayRad = (0.18f * Mathf.Sin(simClockSec * 0.38f + 0.7f) + 0.08f * Mathf.Sin(simClockSec * 1.15f)) * Mathf.Lerp(0.6f, 1.35f, Mathf.Clamp01(rawWind / 1.5f));
            float totalAngle = mapAngleOffset + slowDriftRad + swayRad;
            float cs = Mathf.Cos(totalAngle);
            float sn = Mathf.Sin(totalAngle);
            Vector2 wDir = new Vector2(
                BaseWindDir.x * cs - BaseWindDir.y * sn,
                BaseWindDir.x * sn + BaseWindDir.y * cs).normalized;

            float effWindSpeed = rawWind * gust;
            // Realistic calm-to-gale curve: quiet drift in calm air (~0.12 c/s), ramping strongly in squalls (~3.5 c/s).
            float calmT = Mathf.Clamp01(effWindSpeed / 0.35f);
            float speedCellsPerSec = Mathf.Lerp(0.05f, 0.24f, calmT) + Mathf.Pow(Mathf.Max(0f, effWindSpeed - 0.15f), 1.25f) * 1.55f;
            Vector2 windVel = wDir * speedCellsPerSec;

            cachedAtmo = new WeatherAtmosphere(wDir, effWindSpeed, windVel, rain, snow, tempC, skyGlow);
            cachedAtmoMap = map;
            cachedAtmoFrame = frame;
            return cachedAtmo;
        }

        public static VfxPalette ResolveTerrainDustPalette(Map map, IntVec3 cell, in WeatherAtmosphere atmo, out bool dryLooseGround)
        {
            dryLooseGround = false;
            if (map == null || !cell.InBounds(map)) return VfxPalette.DustSoil;

            float snow = map.snowGrid != null ? map.snowGrid.GetDepth(cell) : 0f;
            if (snow >= 0.15f) return VfxPalette.SpraySnow;

            TerrainDef td = map.terrainGrid?.TerrainAt(cell);
            if (td == null || td.IsWater) return VfxPalette.WaterRipple;

            if (!TerrainDustCache.TryGetValue(td, out var cached))
            {
                var terrain = CH4AcKO3.VehicleTurretStabilizer.VehicleEnvironmentPhysics.GetTerrainClassInfo(td);
                if (terrain.IsIce)
                {
                    cached = (VfxPalette.SpraySnow, false, false);
                }
                else if (terrain.IsMudOrMarsh)
                {
                    cached = (VfxPalette.SprayMud, false, false);
                }
                else if (terrain.IsSand)
                {
                    cached = (VfxPalette.DustSand, false, true);
                }
                else if (terrain.IsHardStoneBase)
                {
                    cached = (VfxPalette.RoadMist, true, false);
                }
                else
                {
                    cached = (VfxPalette.DustSoil, false, true);
                }
                TerrainDustCache[td] = cached;
            }

            if (cached.DrySoilLike)
            {
                if (cached.Palette == VfxPalette.DustSand)
                {
                    dryLooseGround = atmo.RainRate < 0.25f;
                    return atmo.RainRate > 0.35f ? VfxPalette.DustWetSoil : VfxPalette.DustSand;
                }
                dryLooseGround = atmo.RainRate < 0.20f;
                return atmo.RainRate > 0.18f ? VfxPalette.DustWetSoil : VfxPalette.DustSoil;
            }
            return cached.Palette;
        }

        public static void TriggerExposureFlash(Map map, float intensity, Vector2? worldPos = null) { }

        // ==================== 2. GLOBAL FLOW-FIELD & GASGRID SMOKE-PARTING API ====================

        public static void RegisterMovingBodyDisturber(
            Map map,
            int id,
            Vector2 pos,
            Vector2 vel,
            Vector2 right,
            Vector2 forward,
            float halfW,
            float halfL)
        {
            if (map == null || map != Find.CurrentMap || !ImmersionCoreMod.Settings.enableAtmosphereAndVfx)
            {
                return;
            }
            float spd = vel.magnitude;
            if (spd < 0.70f)
            {
                return;
            }

            int slot = -1;
            for (int i = 0; i < mainDisturberCount; i++)
            {
                if (!MainDisturbers[i].IsRadialBlast && MainDisturbers[i].Id == id)
                {
                    slot = i;
                    break;
                }
            }
            if (slot < 0)
            {
                slot = mainDisturberCount < MaxDisturbers ? mainDisturberCount++ : 0;
            }

            ref FlowDisturber d = ref MainDisturbers[slot];
            d.MapId = map.uniqueID;
            d.Id = id;
            d.Pos = pos;
            d.Vel = vel;
            d.Right = right;
            d.Forward = forward;
            d.HalfW = halfW;
            d.HalfL = halfL;
            d.Speed = spd;
            d.MoveSign = Vector2.Dot(vel, forward) >= -0.05f ? 1f : -1f;
            d.Strength = Mathf.Clamp(spd * 1.55f, 1.0f, 17f);
            d.ExpireSimTime = simClockSec + 0.14f;
            d.IsRadialBlast = false;
            d.Active = true;

            if (SmokeBackendRegistry.UsesFieldRenderer)
            {
                float headingDeg = Mathf.Atan2(forward.x, forward.y) * Mathf.Rad2Deg;
                SmokeFieldSimulator.InjectMovingBodyWake(map, pos, vel, halfW, halfL, headingDeg);
            }
        }

        public static void RegisterRadialBlastDisturber(
            Map map,
            Vector2 pos,
            float radius,
            float strength,
            float durationSec = 0.24f)
        {
            if (map == null || map != Find.CurrentMap || !ImmersionCoreMod.Settings.enableAtmosphereAndVfx)
            {
                return;
            }

            int slot = mainDisturberCount < MaxDisturbers ? mainDisturberCount++ : 0;

            ref FlowDisturber d = ref MainDisturbers[slot];
            d.MapId = map.uniqueID;
            d.Id = 0;
            d.Pos = pos;
            d.Vel = Vector2.zero;
            d.Right = Vector2.right;
            d.Forward = Vector2.up;
            d.HalfW = Mathf.Clamp(radius, 1.0f, 10.0f);
            d.HalfL = d.HalfW;
            d.Speed = strength;
            d.MoveSign = 1f;
            d.Strength = Mathf.Clamp(strength, 1.5f, 24f);
            d.ExpireSimTime = simClockSec + Mathf.Clamp(durationSec, 0.08f, 0.65f);
            d.IsRadialBlast = true;
            d.Active = true;

            if (SmokeBackendRegistry.UsesFieldRenderer)
            {
                SmokeFieldSimulator.InjectRadialBlast(map, pos, radius, strength);
            }
        }

        public static void DisperseMapGasForBody(
            Map map,
            int emitterId,
            Vector2 pos,
            Vector2 vel,
            Vector2 right,
            Vector2 forward,
            float halfW,
            float halfL)
        {
            if (map == null || map.gasGrid == null || !ImmersionCoreMod.Settings.enableAtmosphereAndVfx)
            {
                return;
            }
            GasGrid gas = map.gasGrid;
            if (RefAnyGasEverAdded != null && !RefAnyGasEverAdded(gas))
            {
                return;
            }
            float speed = vel.magnitude;
            if (speed < 1.05f)
            {
                return;
            }

            float envW = halfW + 0.55f;
            float envL = halfL + 0.65f;
            float boundR = Mathf.Sqrt(envW * envW + envL * envL) + 0.5f;
            int minX = Mathf.Clamp(Mathf.FloorToInt(pos.x - boundR), 0, map.Size.x - 1);
            int maxX = Mathf.Clamp(Mathf.CeilToInt(pos.x + boundR), 0, map.Size.x - 1);
            int minZ = Mathf.Clamp(Mathf.FloorToInt(pos.y - boundR), 0, map.Size.z - 1);
            int maxZ = Mathf.Clamp(Mathf.CeilToInt(pos.y + boundR), 0, map.Size.z - 1);

            float maxSweep = Mathf.Clamp(0.32f + speed * 0.080f, 0.32f, 0.84f);
            float moveSign = Vector2.Dot(vel, forward) >= -0.05f ? 1f : -1f;

            int leftDisplaced = 0, rightDisplaced = 0, bowDisplaced = 0;
            int sumSmoke = 0, sumToxic = 0, sumRot = 0, sumDead = 0;

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    IntVec3 c = new IntVec3(x, 0, z);
                    if (!gas.AnyGasAt(c)) continue;

                    Vector2 cellPos = new Vector2(x + 0.5f, z + 0.5f);
                    Vector2 rel = cellPos - pos;
                    float lx = Vector2.Dot(rel, right);
                    float lz = Vector2.Dot(rel, forward);
                    float absLx = Mathf.Abs(lx);
                    float absLz = Mathf.Abs(lz);
                    if (absLx > envW || absLz > envL) continue;

                    float latFactor = Mathf.Clamp01(1f - Mathf.Max(0f, absLx - halfW * 0.45f) / (envW - halfW * 0.45f + 0.15f));
                    float sweepFrac = maxSweep * Mathf.Lerp(0.38f, 1.0f, latFactor);

                    uint packed = gas.GetDirect(c);
                    byte smoke = (byte)(packed & 0xFF);
                    byte toxic = (byte)((packed >> 8) & 0xFF);
                    byte rot = (byte)((packed >> 16) & 0xFF);
                    byte dead = (byte)((packed >> 24) & 0xFF);

                    int dSmoke = Mathf.RoundToInt(smoke * sweepFrac);
                    int dToxic = Mathf.RoundToInt(toxic * sweepFrac);
                    int dRot = Mathf.RoundToInt(rot * sweepFrac);
                    int dDead = Mathf.RoundToInt(dead * sweepFrac);
                    int totalDisplaced = dSmoke + dToxic + dRot + dDead;
                    if (totalDisplaced < 8) continue;

                    gas.SetDirect(c,
                        (byte)Mathf.Max(0, smoke - dSmoke),
                        (byte)Mathf.Max(0, toxic - dToxic),
                        (byte)Mathf.Max(0, rot - dRot),
                        (byte)Mathf.Max(0, dead - dDead));
                    map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Gas);

                    sumSmoke += dSmoke; sumToxic += dToxic; sumRot += dRot; sumDead += dDead;
                    float sideSign = absLx > 0.12f ? Mathf.Sign(lx) : (((x + z) & 1) == 0 ? 1f : -1f);
                    if (sideSign < 0f) leftDisplaced += totalDisplaced;
                    else rightDisplaced += totalDisplaced;
                    if (lz * moveSign > halfL * 0.25f) bowDisplaced += totalDisplaced;

                    Vector2 innerFlank = pos + right * (sideSign * (halfW + 1.25f)) + forward * (lz * 0.65f - moveSign * 0.25f);
                    IntVec3 innerCell = new IntVec3(
                        Mathf.Clamp(Mathf.FloorToInt(innerFlank.x), 0, map.Size.x - 1), 0,
                        Mathf.Clamp(Mathf.FloorToInt(innerFlank.y), 0, map.Size.z - 1));
                    if (innerCell != c && gas.GasCanMoveTo(innerCell))
                    {
                        if (dSmoke >= 6) gas.AddGas(innerCell, GasType.BlindSmoke, Mathf.RoundToInt(dSmoke * 0.42f), false);
                        if (dToxic >= 6) gas.AddGas(innerCell, GasType.ToxGas, Mathf.RoundToInt(dToxic * 0.42f), false);
                        if (dRot >= 6) gas.AddGas(innerCell, GasType.RotStink, Mathf.RoundToInt(dRot * 0.42f), false);
                        if (dDead >= 6) gas.AddGas(innerCell, GasType.DeadlifeDust, Mathf.RoundToInt(dDead * 0.42f), false);
                    }

                    Vector2 outerFlank = pos + right * (sideSign * (halfW + 2.15f)) + forward * (lz * 0.55f - moveSign * 0.55f);
                    IntVec3 outerCell = new IntVec3(
                        Mathf.Clamp(Mathf.FloorToInt(outerFlank.x), 0, map.Size.x - 1), 0,
                        Mathf.Clamp(Mathf.FloorToInt(outerFlank.y), 0, map.Size.z - 1));
                    if (outerCell != c && outerCell != innerCell && gas.GasCanMoveTo(outerCell))
                    {
                        if (dSmoke >= 10) gas.AddGas(outerCell, GasType.BlindSmoke, Mathf.RoundToInt(dSmoke * 0.22f), false);
                        if (dToxic >= 10) gas.AddGas(outerCell, GasType.ToxGas, Mathf.RoundToInt(dToxic * 0.22f), false);
                        if (dRot >= 10) gas.AddGas(outerCell, GasType.RotStink, Mathf.RoundToInt(dRot * 0.22f), false);
                        if (dDead >= 10) gas.AddGas(outerCell, GasType.DeadlifeDust, Mathf.RoundToInt(dDead * 0.22f), false);
                    }
                }
            }

            int totalAll = leftDisplaced + rightDisplaced;
            if (totalAll < 20) return;

            VfxPalette pal = sumToxic >= sumSmoke && sumToxic >= sumRot && sumToxic >= sumDead ? VfxPalette.WoodDebris
                : sumDead >= sumSmoke && sumDead >= sumRot ? VfxPalette.SteamCold
                : sumRot >= sumSmoke ? VfxPalette.DustSoil
                : VfxPalette.BlindSmoke;

            for (int sgn = -1; sgn <= 1; sgn += 2)
            {
                int sideAmt = sgn < 0 ? leftDisplaced : rightDisplaced;
                if (sideAmt < 14 && totalAll < 60) continue;
                float sideFrac = Mathf.Clamp01(Mathf.Max(sideAmt, totalAll * 0.35f) / 360f);

                Vector2 bowShoulder = pos + forward * (moveSign * halfL * Rand.Range(0.25f, 0.85f))
                                          + right * (sgn * (halfW * Rand.Range(0.75f, 1.05f)));
                Vector2 peelDir = (right * (sgn * Rand.Range(1.05f, 1.55f))
                                   + forward * (moveSign * Rand.Range(0.10f, 0.55f))).normalized;
                float peelSpd = Mathf.Clamp(1.35f + speed * 0.44f, 1.4f, 4.8f) * Rand.Range(0.84f, 1.16f);
                float s0 = Mathf.Lerp(1.05f, 1.85f, sideFrac);
                Emit(new VfxEmitParams
                {
                    Map = map, Pos = bowShoulder, Vel = peelDir * peelSpd,
                    DragRate = Rand.Range(1.30f, 1.95f), Buoyancy = 0.05f, TurbulenceAmp = 0.34f,
                    StartSize = s0, EndSize = s0 * Rand.Range(2.45f, 3.25f), ExpandPower = 0.65f,
                    LifeSec = Rand.Range(2.4f, 3.6f), PeakAlpha = Mathf.Lerp(0.26f, 0.44f, sideFrac),
                    FadeInFrac = 0.14f, FadeOutPower = 1.85f, WindSensitivity = 1.25f,
                    RainWashout = 0.20f, ColdCondense = 0.12f,
                    StretchStart = Rand.Range(1.20f, 1.52f), StretchEnd = 1.06f,
                    AlignToVelocity = true, AutoRandomRot = true,
                    SpinDegPerSec = -sgn * Rand.Range(48f, 96f),
                    Sprite = Rand.Chance(0.55f) ? VfxSprite.VortexSwirl : VfxSprite.CloudBillow,
                    Palette = pal, Layer = VfxLayer.OverheadSmoke, BlendMode = VfxBlendMode.Alpha,
                    EmitterId = emitterId
                });

                if (Rand.Chance(0.78f))
                {
                    Vector2 sternCorner = pos - forward * (moveSign * halfL * Rand.Range(0.55f, 1.02f))
                                              + right * (sgn * (halfW * Rand.Range(0.85f, 1.25f)));
                    Vector2 curlVel = -right * (sgn * Rand.Range(0.55f, 1.15f))
                                      + forward * (moveSign * Rand.Range(0.45f, 1.10f));
                    float wSz = s0 * Rand.Range(0.85f, 1.15f);
                    Emit(new VfxEmitParams
                    {
                        Map = map, Pos = sternCorner, Vel = curlVel,
                        DragRate = Rand.Range(1.05f, 1.55f), Buoyancy = 0.06f, TurbulenceAmp = 0.40f,
                        StartSize = wSz, EndSize = wSz * Rand.Range(2.55f, 3.40f), ExpandPower = 0.72f,
                        LifeSec = Rand.Range(2.6f, 3.9f), DelaySec = Rand.Range(0.10f, 0.24f),
                        PeakAlpha = Mathf.Lerp(0.20f, 0.36f, sideFrac),
                        FadeInFrac = 0.20f, FadeOutPower = 1.80f, WindSensitivity = 1.35f,
                        RainWashout = 0.20f, ColdCondense = 0.10f,
                        StretchStart = Rand.Range(1.18f, 1.48f), StretchEnd = 1.05f,
                        AlignToVelocity = false, AutoRandomRot = true,
                        SpinDegPerSec = sgn * Rand.Range(55f, 105f),
                        Sprite = Rand.Chance(0.58f) ? VfxSprite.CloudWisp : VfxSprite.VortexSwirl,
                        Palette = pal, Layer = VfxLayer.MidPlume, BlendMode = VfxBlendMode.Alpha,
                        EmitterId = 0
                    });
                }
            }

            if (bowDisplaced > 45 && speed > 3.2f && Rand.Chance(0.55f))
            {
                Vector2 nosePos = pos + forward * (moveSign * (halfL + 0.35f)) + right * Rand.Range(-halfW * 0.45f, halfW * 0.45f);
                Emit(new VfxEmitParams
                {
                    Map = map, Pos = nosePos,
                    Vel = forward * (moveSign * speed * 0.35f) + right * Rand.Range(-0.8f, 0.8f),
                    DragRate = 2.0f, Buoyancy = 0.04f, TurbulenceAmp = 0.25f,
                    StartSize = 1.10f, EndSize = 2.85f, ExpandPower = 0.62f,
                    LifeSec = 1.85f, PeakAlpha = 0.30f, FadeInFrac = 0.14f, FadeOutPower = 1.95f,
                    WindSensitivity = 1.15f, StretchStart = 1.25f, StretchEnd = 1.05f,
                    AutoRandomRot = true, SpinDegPerSec = Rand.Range(-65f, 65f),
                    Sprite = VfxSprite.CloudBillow, Palette = pal, Layer = VfxLayer.OverheadSmoke,
                    BlendMode = VfxBlendMode.Alpha, EmitterId = emitterId
                });
            }
        }

        public static void DisperseMapGasRadial(Map map, Vector2 center, float radius, float strength)
        {
            if (map == null || map.gasGrid == null || !ImmersionCoreMod.Settings.enableAtmosphereAndVfx) return;
            GasGrid gas = map.gasGrid;
            if (RefAnyGasEverAdded != null && !RefAnyGasEverAdded(gas)) return;

            int minX = Mathf.Clamp(Mathf.FloorToInt(center.x - radius), 0, map.Size.x - 1);
            int maxX = Mathf.Clamp(Mathf.CeilToInt(center.x + radius), 0, map.Size.x - 1);
            int minZ = Mathf.Clamp(Mathf.FloorToInt(center.y - radius), 0, map.Size.z - 1);
            int maxZ = Mathf.Clamp(Mathf.CeilToInt(center.y + radius), 0, map.Size.z - 1);
            float rSq = radius * radius;
            int eddies = 0;

            for (int z = minZ; z <= maxZ; z++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    IntVec3 c = new IntVec3(x, 0, z);
                    if (!gas.AnyGasAt(c)) continue;
                    Vector2 cellPos = new Vector2(x + 0.5f, z + 0.5f);
                    Vector2 rel = cellPos - center;
                    float dSq = rel.sqrMagnitude;
                    if (dSq > rSq) continue;

                    float dist = Mathf.Sqrt(dSq);
                    float frac = Mathf.Clamp01((1f - dist / radius) * strength);
                    if (frac < 0.08f) continue;

                    uint packed = gas.GetDirect(c);
                    byte smoke = (byte)(packed & 0xFF);
                    byte toxic = (byte)((packed >> 8) & 0xFF);
                    byte rot = (byte)((packed >> 16) & 0xFF);
                    byte dead = (byte)((packed >> 24) & 0xFF);

                    int dSmoke = Mathf.RoundToInt(smoke * frac);
                    int dToxic = Mathf.RoundToInt(toxic * frac);
                    int dRot = Mathf.RoundToInt(rot * frac);
                    int dDead = Mathf.RoundToInt(dead * frac);
                    int tot = dSmoke + dToxic + dRot + dDead;
                    if (tot < 8) continue;

                    gas.SetDirect(c, (byte)Mathf.Max(0, smoke - dSmoke), (byte)Mathf.Max(0, toxic - dToxic),
                        (byte)Mathf.Max(0, rot - dRot), (byte)Mathf.Max(0, dead - dDead));
                    map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Gas);

                    Vector2 outDir = dist > 0.05f ? rel / dist : Rand.InsideUnitCircle.normalized;
                    Vector2 pushWorld = center + outDir * (radius + 0.9f);
                    IntVec3 dest = new IntVec3(
                        Mathf.Clamp(Mathf.FloorToInt(pushWorld.x), 0, map.Size.x - 1), 0,
                        Mathf.Clamp(Mathf.FloorToInt(pushWorld.y), 0, map.Size.z - 1));
                    if (dest != c && gas.GasCanMoveTo(dest))
                    {
                        if (dSmoke >= 6) gas.AddGas(dest, GasType.BlindSmoke, Mathf.RoundToInt(dSmoke * 0.50f), false);
                        if (dToxic >= 6) gas.AddGas(dest, GasType.ToxGas, Mathf.RoundToInt(dToxic * 0.50f), false);
                        if (dRot >= 6) gas.AddGas(dest, GasType.RotStink, Mathf.RoundToInt(dRot * 0.50f), false);
                        if (dDead >= 6) gas.AddGas(dest, GasType.DeadlifeDust, Mathf.RoundToInt(dDead * 0.50f), false);
                    }

                    if (eddies < 5 && tot >= 20)
                    {
                        eddies++;
                        Emit(new VfxEmitParams
                        {
                            Map = map, Pos = cellPos, Vel = outDir * Rand.Range(1.2f, 2.6f),
                            DragRate = 2.0f, Buoyancy = 0.10f, TurbulenceAmp = 0.30f,
                            StartSize = 1.15f, EndSize = 3.4f, ExpandPower = 0.58f,
                            LifeSec = Rand.Range(1.8f, 2.8f), PeakAlpha = 0.40f,
                            FadeInFrac = 0.08f, FadeOutPower = 1.85f, WindSensitivity = 1.35f,
                            StretchStart = 1.45f, StretchEnd = 1.05f, AlignToVelocity = true,
                            AutoRandomRot = true, SpinDegPerSec = Rand.Range(-110f, 110f),
                            Sprite = VfxSprite.VortexSwirl, Palette = VfxPalette.BlindSmoke,
                            Layer = VfxLayer.OverheadSmoke, BlendMode = VfxBlendMode.Alpha
                        });
                    }
                }
            }
        }

        // ==================== 3. ATOMIC THREAD-SAFE STAGING EMITTER ====================

        private static int MapPaletteToSmokeChannel(VfxPalette pal)
        {
            return pal switch
            {
                VfxPalette.ExhaustHeavy or VfxPalette.EngineDamage or VfxPalette.DustWetSoil
                    or VfxPalette.SprayMud or VfxPalette.RoadMist or VfxPalette.BloodMist => 0,
                VfxPalette.DustSoil or VfxPalette.DustSand or VfxPalette.WoodDebris
                    or VfxPalette.StoneDebris => 1,
                _ => 2
            };
        }

        public static void Emit(in VfxEmitParams ep)
        {
            if (ep.Map == null || ep.Map != Find.CurrentMap || !ImmersionCoreMod.Settings.enableAtmosphereAndVfx)
            {
                return;
            }

            if (SmokeBackendRegistry.UsesFieldRenderer &&
                ep.BlendMode == VfxBlendMode.Alpha &&
                ep.Sprite != VfxSprite.WaterRing &&
                ep.Sprite != VfxSprite.DebrisChip)
            {
                float splatRad = Mathf.Clamp(Mathf.Lerp(ep.StartSize, ep.EndSize, 0.35f) * 0.42f, 0.45f, 3.2f);
                float splatDens = Mathf.Clamp(ep.PeakAlpha * 1.45f, 0.06f, 1.35f);
                bool highLayer = ep.Layer >= VfxLayer.OverheadSmoke;
                SmokeFieldSimulator.InjectSmokeSplat(
                    ep.Map,
                    ep.Pos,
                    ep.Vel,
                    splatRad,
                    splatDens,
                    MapPaletteToSmokeChannel(ep.Palette),
                    highLayer);
                return;
            }

            EmitParticle(in ep);
        }

        // Short-lived spray and grit must remain individual particles even with field smoke.
        internal static void EmitParticle(in VfxEmitParams ep, bool fastDebris = false)
        {
            if (pendingEmitCount >= MaxPendingEmits)
            {
                return;
            }

            if (workerActiveCount == 0 && pendingEmitCount == 0)
            {
                lastUpdateRealTime = Time.realtimeSinceStartup;
            }

            WeatherAtmosphere atmo = SampleAtmosphere(ep.Map);
            float life = ep.LifeSec;
            float alpha = ep.PeakAlpha;
            float endSz = ep.EndSize;
            float buoyancy = ep.Buoyancy;
            float windSens = ep.WindSensitivity;
            VfxPalette palette = ep.Palette;

            if (ep.RainWashout > 0.001f && atmo.RainRate > 0.02f)
            {
                float w = Mathf.Clamp01(ep.RainWashout * atmo.RainRate);
                life *= Mathf.Lerp(1f, 0.48f, w);
                endSz = Mathf.Lerp(ep.StartSize, endSz, Mathf.Lerp(1f, 0.72f, w));
                buoyancy *= Mathf.Lerp(1f, 0.25f, w);
                alpha *= Mathf.Lerp(1f, 0.68f, w);
                windSens *= Mathf.Lerp(1f, 0.78f, w);
                if (palette == VfxPalette.DustSoil && w > 0.22f)
                {
                    palette = VfxPalette.DustWetSoil;
                }
            }

            if (ep.ColdCondense > 0.001f && (atmo.ColdFactor > 0.05f || atmo.RainRate > 0.15f))
            {
                float c = Mathf.Clamp01(ep.ColdCondense * Mathf.Max(atmo.ColdFactor, atmo.RainRate * 0.65f));
                life *= Mathf.Lerp(1f, 1.24f, c);
                alpha *= Mathf.Lerp(1f, 1.16f, c);
                endSz *= Mathf.Lerp(1f, 1.12f, c);
                if (palette == VfxPalette.ExhaustIdle && atmo.ColdFactor > 0.55f)
                {
                    palette = VfxPalette.SteamCold;
                }
            }

            float windBoost = Mathf.Clamp01((atmo.WindSpeed - 0.7f) / 1.8f);
            float stretchStart = ep.StretchStart;
            if (windSens > 0.4f && windBoost > 0.05f && ep.BlendMode == VfxBlendMode.Alpha && ep.Sprite != VfxSprite.WaterRing)
            {
                endSz *= 1f + windBoost * 0.14f;
                stretchStart = Mathf.Max(stretchStart, 1f + windBoost * 0.22f);
            }

            ref Particle p = ref PendingEmits[pendingEmitCount++];
            p.FastDebris = fastDebris;
            p.MapId = ep.Map.uniqueID;
            p.Pos = ep.Pos;
            p.Vel = ep.Vel;
            p.DragRate = Mathf.Clamp(ep.DragRate, 0.25f, 9.0f);
            p.Buoyancy = buoyancy;
            p.TurbulenceAmp = Mathf.Clamp(ep.TurbulenceAmp, 0f, 1.4f);
            p.TurbPhase = Rand.Range(0f, 6.283f);
            p.StartSize = Mathf.Clamp(ep.StartSize, 0.12f, 8.0f);
            p.EndSize = Mathf.Clamp(endSz, p.StartSize, 16.0f);
            p.ExpandPower = Mathf.Clamp(ep.ExpandPower <= 0f ? 0.65f : ep.ExpandPower, 0.35f, 1.4f);
            p.AgeSec = -Mathf.Clamp(ep.DelaySec, 0f, 1.40f);
            p.LifeSec = Mathf.Clamp(life, 0.08f, 7.2f);
            float alphaCap = ep.BlendMode == VfxBlendMode.Alpha ? PaletteMaxAlpha[(int)palette] : 1.0f;
            p.PeakAlpha = Mathf.Clamp(alpha, 0.02f, alphaCap);
            p.FadeInFrac = Mathf.Clamp(ep.FadeInFrac <= 0f ? 0.12f : ep.FadeInFrac, 0.02f, 0.40f);
            p.FadeOutPower = Mathf.Clamp(ep.FadeOutPower <= 0f ? 1.95f : ep.FadeOutPower, 1.0f, 3.4f);
            p.WindSensitivity = Mathf.Clamp(windSens, 0f, 2.5f);
            p.StretchStart = Mathf.Clamp(stretchStart <= 0f ? 1f : stretchStart, 1f, 3.6f);
            p.StretchEnd = Mathf.Clamp(ep.StretchEnd <= 0f ? 1.05f : ep.StretchEnd, 1f, 2.6f);

            if (ep.AlignToVelocity && ep.Vel.sqrMagnitude > 0.01f)
            {
                p.RotDeg = Mathf.Atan2(ep.Vel.x, ep.Vel.y) * Mathf.Rad2Deg + (ep.BlendMode == VfxBlendMode.AdditiveGlow ? 0f : Rand.Range(-14f, 14f));
                p.SpinDegPerSec = ep.SpinDegPerSec;
            }
            else if (ep.AutoRandomRot)
            {
                p.RotDeg = Rand.Range(0f, 360f);
                p.SpinDegPerSec = ep.SpinDegPerSec != 0f ? ep.SpinDegPerSec : Rand.Range(-28f, 28f);
            }
            else
            {
                p.RotDeg = ep.RotDeg;
                p.SpinDegPerSec = ep.SpinDegPerSec;
            }

            p.Sprite = ep.Sprite;
            p.Palette = palette;
            p.Layer = ep.Layer;
            p.BlendMode = ep.BlendMode;
            p.EmitterId = ep.EmitterId;
            p.Active = true;
        }

        // ==================== 4. HIGH-LEVEL COMPOSABLE PATTERN EMITTERS ====================

        public static void EmitGroundDust(
            Map map,
            Vector2 pos,
            Vector2 horizontalVel,
            float startSize,
            float spreadMult,
            float lifeSec,
            float peakAlpha,
            VfxPalette palette,
            VfxSprite sprite,
            bool groundHugging = true,
            float windSensitivity = 1.05f,
            float dragRate = 1.65f,
            float stretch = 1.15f,
            float delaySec = 0f,
            float subtleLift = 0.06f,
            int emitterId = 0)
        {
            if (map == null) return;
            bool heavyMud = palette == VfxPalette.SprayMud;
            Emit(new VfxEmitParams
            {
                Map = map, Pos = pos, Vel = horizontalVel,
                DragRate = heavyMud ? Mathf.Max(dragRate, 2.8f) : dragRate,
                Buoyancy = heavyMud ? 0f : (groundHugging ? subtleLift * 0.25f : subtleLift),
                TurbulenceAmp = heavyMud ? 0.04f : (groundHugging ? 0.16f : 0.28f),
                StartSize = startSize, EndSize = startSize * Mathf.Clamp(spreadMult, 1.35f, 4.4f),
                ExpandPower = groundHugging ? 0.62f : 0.72f,
                LifeSec = lifeSec, DelaySec = delaySec, PeakAlpha = peakAlpha,
                FadeInFrac = 0.13f, FadeOutPower = heavyMud ? 2.2f : 1.85f,
                WindSensitivity = heavyMud ? 0.32f : windSensitivity,
                RainWashout = palette == VfxPalette.RoadMist ? 0.25f : 0.92f,
                StretchStart = stretch, StretchEnd = 1.06f,
                AlignToVelocity = stretch > 1.12f || sprite == VfxSprite.CloudWisp,
                AutoRandomRot = true, SpinDegPerSec = Rand.Range(-22f, 22f),
                Sprite = sprite, Palette = palette,
                Layer = groundHugging ? VfxLayer.GroundHug : VfxLayer.MidPlume,
                BlendMode = VfxBlendMode.Alpha, EmitterId = emitterId
            });
        }

        public static void EmitThermalSmoke(
            Map map,
            Vector2 pos,
            Vector2 ejectVel,
            float startSize,
            float spreadMult,
            float lifeSec,
            float peakAlpha,
            VfxPalette palette,
            float buoyancy = 0.26f,
            float windSensitivity = 1.30f,
            float dragRate = 1.55f,
            float delaySec = 0f,
            VfxSprite? spriteOverride = null,
            int emitterId = 0)
        {
            if (map == null) return;
            VfxSprite sp = spriteOverride ?? (Rand.Chance(0.55f) ? VfxSprite.VortexSwirl : VfxSprite.CloudBillow);
            Emit(new VfxEmitParams
            {
                Map = map, Pos = pos, Vel = ejectVel,
                DragRate = dragRate, Buoyancy = buoyancy, TurbulenceAmp = 0.24f,
                StartSize = startSize, EndSize = startSize * Mathf.Clamp(spreadMult, 1.6f, 4.0f),
                ExpandPower = 0.68f, LifeSec = lifeSec, DelaySec = delaySec, PeakAlpha = peakAlpha,
                FadeInFrac = 0.10f, FadeOutPower = 1.90f, WindSensitivity = windSensitivity,
                RainWashout = 0.10f, ColdCondense = 0.85f,
                StretchStart = 1.12f, StretchEnd = 1.06f,
                AlignToVelocity = false, AutoRandomRot = true, SpinDegPerSec = Rand.Range(-32f, 32f),
                Sprite = sp, Palette = palette, Layer = VfxLayer.OverheadSmoke,
                BlendMode = VfxBlendMode.Alpha, EmitterId = emitterId
            });
        }

        /// <summary>
        /// Emits real GPU-scrolling 2D refractive heat haze (radial convection dome or stretched directional jet)
        /// using SmoothVehicleHeatHaze.frag.glsl (queue 3152 post-glow distortion, zero dark halo cutouts).
        /// </summary>
        public static void EmitHeatHaze(
            Map map,
            Vector2 pos,
            Vector2 velocity,
            float startSize,
            float endSize,
            float lifeSec = 1.25f,
            float intensity = 0.65f,
            float windSensitivity = 0.65f,
            float buoyancy = 0.38f,
            float stretch = 1.0f,
            float? directionDeg = null,
            bool plumeShape = false,
            int emitterId = 0,
            VfxLayer layer = VfxLayer.OverheadGlow)
        {
            if (map == null) return;
            float effRot = directionDeg ?? (velocity.sqrMagnitude > 0.01f ? Mathf.Atan2(velocity.x, velocity.y) * Mathf.Rad2Deg : 0f);
            float effStretch = Mathf.Clamp(stretch, 1.0f, 3.4f);
            Emit(new VfxEmitParams
            {
                Map = map, Pos = pos, Vel = velocity,
                DragRate = 1.4f, Buoyancy = buoyancy, TurbulenceAmp = 0.14f,
                StartSize = startSize, EndSize = endSize, ExpandPower = 0.72f,
                LifeSec = lifeSec, PeakAlpha = Mathf.Clamp(intensity, 0.15f, 0.96f),
                FadeInFrac = 0.22f, FadeOutPower = 1.55f, WindSensitivity = windSensitivity,
                RainWashout = 0.90f, ColdCondense = 0f,
                StretchStart = effStretch, StretchEnd = Mathf.Lerp(effStretch, 1.15f, 0.35f),
                AutoRandomRot = false, AlignToVelocity = false, RotDeg = plumeShape ? effRot : 0f, SpinDegPerSec = 0f,
                Sprite = plumeShape ? VfxSprite.CloudWisp : VfxSprite.SoftGlow,
                Palette = VfxPalette.SteamCold,
                Layer = layer, BlendMode = VfxBlendMode.HeatShimmer,
                EmitterId = emitterId
            });
        }

        /// <summary>
        /// Emits a directional anchored heat-convection plume from <paramref name="origin"/> along
        /// <paramref name="direction"/> (hot gun barrels, vehicle exhaust stacks, roaring fires, jet afterburners).
        /// </summary>
        public static void EmitHeatPlume(
            Map map,
            Vector2 origin,
            Vector2 direction,
            float speed,
            float width,
            float length,
            float lifeSec = 0.85f,
            float intensity = 0.72f,
            float windSensitivity = 0.55f,
            int emitterId = 0,
            VfxLayer layer = VfxLayer.OverheadGlow)
        {
            if (map == null) return;
            Vector2 dir = direction.sqrMagnitude > 0.001f ? direction.normalized : Vector2.up;
            float w = Mathf.Max(0.25f, width);
            float l = Mathf.Max(w, length);
            float stretch = Mathf.Clamp(l / w, 1.15f, 3.2f);
            float startSize = Mathf.Sqrt(w * l) * 0.78f;
            float endSize = startSize * 1.45f;
            float dirDeg = Mathf.Atan2(dir.x, dir.y) * Mathf.Rad2Deg;
            Vector2 center = origin + dir * (l * 0.36f);
            EmitHeatHaze(
                map, center, dir * speed,
                startSize, endSize, lifeSec, intensity, windSensitivity,
                buoyancy: Mathf.Abs(dir.y) > 0.6f ? 0.35f : 0.18f,
                stretch: stretch, directionDeg: dirDeg, plumeShape: true, emitterId: emitterId, layer: layer);
        }

        /// <summary>
        /// Backward-compatible wrapper forwarding to EmitHeatHaze.
        /// </summary>
        public static void EmitHeatShimmer(
            Map map,
            Vector2 pos,
            Vector2 driftVel,
            float startSize,
            float endSize,
            float lifeSec,
            float intensity = 0.55f,
            float windSensitivity = 0.65f,
            int emitterId = 0)
        {
            EmitHeatHaze(
                map, pos, driftVel, startSize, endSize, lifeSec, intensity, windSensitivity,
                buoyancy: 0.35f, stretch: 1.0f, directionDeg: 0f, plumeShape: false, emitterId: emitterId);
        }

        /// <summary>
        /// Emits soft pale condensing vapor when a warm/hot object (campfire, geyser, furnace, engine, barrel)
        /// meets chilly or freezing ambient air (coldFactor > 0.16).
        /// </summary>
        public static void EmitColdCondensationSteam(
            Map map,
            Vector2 pos,
            Vector2 vel,
            float scale,
            float coldFactor,
            float intensity = 1f,
            VfxLayer layer = VfxLayer.OverheadSmoke,
            int emitterId = 0)
        {
            if (map == null || coldFactor < 0.16f || intensity <= 0.05f || !ImmersionCoreMod.Settings.enableAtmosphereAndVfx)
            {
                return;
            }

            float coldStr = Mathf.Clamp01((coldFactor - 0.14f) / 0.86f);
            float startSz = Mathf.Clamp(0.32f * scale, 0.22f, 1.4f);
            Emit(new VfxEmitParams
            {
                Map = map,
                Pos = pos,
                Vel = vel,
                DragRate = 1.65f,
                Buoyancy = Rand.Range(0.22f, 0.36f),
                TurbulenceAmp = 0.20f,
                StartSize = startSz,
                EndSize = startSz * Rand.Range(2.35f, 3.35f),
                ExpandPower = 0.72f,
                LifeSec = Rand.Range(1.45f, 2.55f) * Mathf.Lerp(0.80f, 1.32f, coldStr),
                PeakAlpha = Mathf.Clamp(0.11f + coldStr * 0.21f * intensity, 0.08f, 0.36f),
                FadeInFrac = 0.22f,
                FadeOutPower = 1.55f,
                WindSensitivity = 1.25f,
                RainWashout = 0.25f,
                ColdCondense = 0.65f,
                StretchStart = 1.15f,
                StretchEnd = 1.40f,
                AutoRandomRot = true,
                SpinDegPerSec = Rand.Range(-18f, 18f),
                Sprite = Rand.Chance(0.55f) ? VfxSprite.CloudWisp : VfxSprite.CloudBillow,
                Palette = VfxPalette.SteamCold,
                Layer = layer,
                BlendMode = VfxBlendMode.Alpha,
                EmitterId = emitterId
            });
        }

        /// <summary>
        /// Emits a fast radial air-shockwave refraction ring that visibly bends the terrain behind it!
        /// </summary>
        public static void EmitShockwaveDistortion(
            Map map,
            Vector2 pos,
            float startSize,
            float endSize,
            float lifeSec = 0.24f,
            float intensity = 0.85f)
        {
            if (map == null) return;
            Emit(new VfxEmitParams
            {
                Map = map, Pos = pos, Vel = Vector2.zero,
                DragRate = 1f, Buoyancy = 0f, TurbulenceAmp = 0f,
                StartSize = startSize, EndSize = endSize, ExpandPower = 0.55f,
                LifeSec = lifeSec, PeakAlpha = Mathf.Clamp(intensity, 0.2f, 1.0f),
                FadeInFrac = 0.06f, FadeOutPower = 1.8f, WindSensitivity = 0f,
                StretchStart = 1f, StretchEnd = 1f,
                AutoRandomRot = false, RotDeg = 0f, SpinDegPerSec = 0f,
                Sprite = VfxSprite.WaterRing, Palette = VfxPalette.SteamCold,
                Layer = VfxLayer.OverheadGlow, BlendMode = VfxBlendMode.ShockwaveDistort
            });
        }

        /// <summary>
        /// Emits a complete multi-layer cannon muzzle flash:
        /// - Unlit additive fiery core + muzzle-brake twin flame jets
        /// - Expanding air-shockwave background refraction ring
        /// - Staggered delicate post-shot bore smoke wisps curling out of the hot gun barrel
        /// </summary>
        public static void EmitMuzzleFlash(
            Map map,
            Vector2 muzzlePos,
            Vector2 fireDir,
            float impulseRating,
            int emitterId = 0)
        {
            if (map == null || impulseRating < 0.008f) return;
            Vector2 dir = fireDir.sqrMagnitude > 0.001f ? fireDir.normalized : Vector2.up;
            Vector2 side = new Vector2(dir.y, -dir.x);
            float scale = Mathf.Clamp(0.28f + Mathf.Pow(impulseRating, 0.44f) * 0.88f, 0.28f, 2.85f);
            float rotDeg = Mathf.Atan2(dir.x, dir.y) * Mathf.Rad2Deg;

            // 1a) Blinding incandescent white-gold supersonic Mach-diamond inner core right at barrel exit
            Emit(new VfxEmitParams
            {
                Map = map, Pos = muzzlePos + dir * (0.18f * scale), Vel = dir * (2.6f * scale),
                DragRate = 7.2f, StartSize = 0.72f * scale, EndSize = 1.48f * scale, ExpandPower = 0.38f,
                LifeSec = 0.095f, PeakAlpha = Mathf.Clamp(0.84f + impulseRating * 0.02f, 0.84f, 0.98f),
                FadeInFrac = 0.03f, FadeOutPower = 1.75f, WindSensitivity = 0f,
                StretchStart = 1.65f, StretchEnd = 1.35f, RotDeg = rotDeg, AlignToVelocity = false,
                Sprite = VfxSprite.MuzzleJet, Palette = VfxPalette.MuzzleCore,
                Layer = VfxLayer.OverheadGlow, BlendMode = VfxBlendMode.AdditiveGlow, EmitterId = emitterId
            });

            // 1b) Turbulent golden-orange outer forward supersonic flame tongue (slightly longer-lived & wider)
            Emit(new VfxEmitParams
            {
                Map = map, Pos = muzzlePos + dir * (0.30f * scale), Vel = dir * (3.4f * scale),
                DragRate = 6.2f, StartSize = 1.05f * scale, EndSize = 2.25f * scale, ExpandPower = 0.42f,
                LifeSec = 0.155f, PeakAlpha = Mathf.Clamp(0.74f + impulseRating * 0.03f, 0.74f, 0.94f),
                FadeInFrac = 0.04f, FadeOutPower = 1.90f, WindSensitivity = 0f,
                StretchStart = 1.85f, StretchEnd = 1.38f, RotDeg = rotDeg + Rand.Range(-4f, 4f), AlignToVelocity = false,
                Sprite = VfxSprite.MuzzleJet, Palette = VfxPalette.MuzzleFlash,
                Layer = VfxLayer.OverheadGlow, BlendMode = VfxBlendMode.AdditiveGlow, EmitterId = emitterId
            });

            // 1c) Hot incandescent burning propellant sparks shooting out of the muzzle
            int sparkCount = impulseRating >= 4.0f ? 8 : (impulseRating >= 1.0f ? 5 : (impulseRating >= 0.10f ? 3 : 2));
            EmitDirectionalSparks(
                map, muzzlePos + dir * (0.10f * scale),
                dir * Mathf.Clamp(4.5f + scale * 2.6f, 4.5f, 11.5f),
                count: sparkCount, spreadRad: 0.48f, sizeScale: Mathf.Clamp(0.55f + scale * 0.25f, 0.55f, 1.25f));

            // 2) Medium/Heavy cannon (> 45mm): iconic twin muzzle-brake butterfly side flame jets + shockwave + bore smoke!
            if (impulseRating >= 0.85f)
            {
                for (int sgn = -1; sgn <= 1; sgn += 2)
                {
                    // Swept 卤70掳 slightly backward out of the tank muzzle brake ports!
                    Vector2 jetDir = (side * (sgn * 0.94f) - dir * 0.34f).normalized;
                    float jetRot = Mathf.Atan2(jetDir.x, jetDir.y) * Mathf.Rad2Deg;
                    Emit(new VfxEmitParams
                    {
                        Map = map, Pos = muzzlePos + dir * (0.04f * scale) + side * (sgn * 0.44f * scale),
                        Vel = jetDir * (3.2f * scale),
                        DragRate = 6.8f, StartSize = 0.68f * scale, EndSize = 1.62f * scale, ExpandPower = 0.42f,
                        LifeSec = 0.135f, PeakAlpha = 0.88f, FadeInFrac = 0.03f, FadeOutPower = 1.90f,
                        StretchStart = 1.75f, StretchEnd = 1.32f, RotDeg = jetRot, AlignToVelocity = false,
                        Sprite = VfxSprite.MuzzleJet, Palette = VfxPalette.MuzzleFlash,
                        Layer = VfxLayer.OverheadGlow, BlendMode = VfxBlendMode.AdditiveGlow, EmitterId = emitterId
                    });
                    // Inner hot white-gold brake flash core
                    Emit(new VfxEmitParams
                    {
                        Map = map, Pos = muzzlePos - dir * (0.04f * scale) + side * (sgn * 0.30f * scale),
                        Vel = jetDir * (2.2f * scale),
                        DragRate = 7.5f, StartSize = 0.42f * scale, EndSize = 0.96f * scale, ExpandPower = 0.40f,
                        LifeSec = 0.085f, PeakAlpha = 0.86f, FadeInFrac = 0.03f, FadeOutPower = 1.80f,
                        StretchStart = 1.60f, StretchEnd = 1.25f, RotDeg = jetRot, AlignToVelocity = false,
                        Sprite = VfxSprite.MuzzleJet, Palette = VfxPalette.MuzzleCore,
                        Layer = VfxLayer.OverheadGlow, BlendMode = VfxBlendMode.AdditiveGlow, EmitterId = emitterId
                    });
                }

                // Delayed translucent propellant flash-cloud puff blooming right as the flame dies out (replaces ugly cartoon blob!)
                EmitThermalSmoke(
                    map, muzzlePos + dir * (0.28f * scale),
                    dir * (2.2f + Mathf.Min(impulseRating, 6f) * 0.35f),
                    startSize: 0.65f * scale, spreadMult: 2.85f,
                    lifeSec: 1.65f, peakAlpha: 0.36f,
                    palette: VfxPalette.ExhaustIdle, buoyancy: 0.14f, windSensitivity: 1.25f, dragRate: 1.95f,
                    delaySec: 0.055f, spriteOverride: VfxSprite.VortexSwirl, emitterId: emitterId);

                // Real-time post-glow air shockwave refraction ring (centered ahead of muzzle; refracts headlights cleanly!)
                EmitShockwaveDistortion(map, muzzlePos + dir * (0.65f + scale * 0.18f), 0.75f * scale, 4.2f * scale, 0.24f, Mathf.Clamp(0.45f + impulseRating * 0.04f, 0.45f, 0.78f));

                // Delicate post-shot lingering bore smoke curling out of the hot cannon barrel (0.18s .. 1.05s)
                int wisps = impulseRating >= 4.0f ? 5 : 3;
                for (int i = 0; i < wisps; i++)
                {
                    float dSec = 0.16f + i * 0.20f + Rand.Range(0f, 0.06f);
                    EmitThermalSmoke(
                        map, muzzlePos + Rand.InsideUnitCircle * 0.12f,
                        dir * Rand.Range(0.28f, 0.65f) + side * Rand.Range(-0.18f, 0.18f),
                        startSize: Rand.Range(0.24f, 0.38f),
                        spreadMult: Rand.Range(2.4f, 3.4f),
                        lifeSec: Rand.Range(1.65f, 2.50f),
                        peakAlpha: Mathf.Lerp(0.24f, 0.11f, i / (float)wisps),
                        palette: VfxPalette.ExhaustIdle,
                        buoyancy: 0.22f, windSensitivity: 1.45f, dragRate: 1.35f,
                        delaySec: dSec, spriteOverride: VfxSprite.CloudWisp, emitterId: emitterId);
                }

                // Hot barrel convective heat plume right above muzzle
                EmitHeatPlume(map, muzzlePos + dir * 0.10f, dir, speed: 0.9f, width: 0.95f, length: 2.15f, lifeSec: 1.45f, intensity: 0.72f, windSensitivity: 0.75f, emitterId: emitterId);
            }
        }

        /// <summary>
        /// Emits incandescent directional glowing sparks (AdditiveGlow + SparkStreak) 鈥?crisp, fast, directional!
        /// </summary>
        public static void EmitDirectionalSparks(
            Map map,
            Vector2 pos,
            Vector2 baseVel,
            int count = 4,
            float spreadRad = 0.55f,
            float sizeScale = 1.0f)
        {
            if (map == null || count <= 0) return;
            float baseAng = baseVel.sqrMagnitude > 0.01f ? Mathf.Atan2(baseVel.y, baseVel.x) : Rand.Range(0f, 6.283f);
            float baseSpd = Mathf.Max(1.8f, baseVel.magnitude);

            for (int i = 0; i < count; i++)
            {
                float ang = baseAng + Rand.Range(-spreadRad, spreadRad);
                float spd = baseSpd * Rand.Range(0.65f, 1.45f);
                Vector2 v = new Vector2(Mathf.Cos(ang) * spd, Mathf.Sin(ang) * spd);
                float sz = Mathf.Clamp(0.24f * sizeScale * Rand.Range(0.70f, 1.35f), 0.15f, 0.68f);
                Emit(new VfxEmitParams
                {
                    Map = map, Pos = pos + Rand.InsideUnitCircle * 0.14f, Vel = v,
                    DragRate = Rand.Range(3.2f, 5.2f), Buoyancy = 0f, TurbulenceAmp = 0.08f,
                    StartSize = sz, EndSize = sz * 0.95f, ExpandPower = 1f,
                    LifeSec = Rand.Range(0.18f, 0.42f), DelaySec = Rand.Range(0f, 0.03f),
                    PeakAlpha = Rand.Range(0.75f, 0.96f), FadeInFrac = 0.05f, FadeOutPower = 1.75f,
                    WindSensitivity = 0.20f, StretchStart = Rand.Range(2.4f, 3.5f), StretchEnd = 1.35f,
                    AlignToVelocity = true, AutoRandomRot = false, SpinDegPerSec = 0f,
                    Sprite = VfxSprite.SparkStreak, Palette = VfxPalette.SparkHot,
                    Layer = VfxLayer.OverheadGlow, BlendMode = VfxBlendMode.AdditiveGlow
                });
            }
        }

        /// <summary>
        /// Emits angular flying debris chips (wood splinters, stone rubble) for breaches &amp; crashes.
        /// </summary>
        public static void EmitDebrisBurst(
            Map map,
            Vector3 worldPos,
            Vector2 primaryDir,
            float scale,
            VfxPalette palette,
            int count = 3)
        {
            if (map == null) return;
            Vector2 center = new Vector2(worldPos.x, worldPos.z);
            Vector2 dir = primaryDir.sqrMagnitude > 0.001f ? primaryDir.normalized : Rand.InsideUnitCircle.normalized;
            Vector2 side = new Vector2(dir.y, -dir.x);

            for (int i = 0; i < count; i++)
            {
                Vector2 outDir = (dir + side * Rand.Range(-0.95f, 0.95f)).normalized;
                float spd = Rand.Range(1.8f, 4.2f) * Mathf.Clamp(scale * 0.65f, 0.6f, 1.5f);
                float sz = Mathf.Clamp(0.42f * scale * Rand.Range(0.7f, 1.2f), 0.28f, 1.15f);
                Emit(new VfxEmitParams
                {
                    Map = map, Pos = center + Rand.InsideUnitCircle * 0.20f, Vel = outDir * spd,
                    DragRate = Rand.Range(2.8f, 4.4f), Buoyancy = 0f, TurbulenceAmp = 0f,
                    StartSize = sz, EndSize = sz * 1.15f, ExpandPower = 0.8f,
                    LifeSec = Rand.Range(0.45f, 0.85f), PeakAlpha = 0.62f,
                    FadeInFrac = 0.05f, FadeOutPower = 2.4f, WindSensitivity = 0.10f,
                    StretchStart = 1.15f, StretchEnd = 1.0f,
                    AutoRandomRot = true, SpinDegPerSec = Rand.Range(-260f, 260f),
                    Sprite = VfxSprite.DebrisChip, Palette = palette,
                    Layer = VfxLayer.MidPlume, BlendMode = VfxBlendMode.Alpha
                });
            }
        }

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
            if (map == null || map != Find.CurrentMap || !ImmersionCoreMod.Settings.enableAtmosphereAndVfx) return;
            IntVec3 cell = new IntVec3(
                Mathf.Clamp(Mathf.FloorToInt(pos.x), 0, map.Size.x - 1), 0,
                Mathf.Clamp(Mathf.FloorToInt(pos.y), 0, map.Size.z - 1));
            TerrainDef td = map.terrainGrid.TerrainAt(cell);
            if (td == null || (!td.IsWater && !td.takeSplashes)) return;

            Emit(new VfxEmitParams
            {
                Map = map, Pos = pos, Vel = driftVel, DragRate = 0.45f,
                StartSize = Mathf.Clamp(startSize, 0.45f, 6.5f),
                EndSize = Mathf.Clamp(endSize, startSize + 0.35f, 12.5f),
                ExpandPower = 0.84f, LifeSec = Mathf.Clamp(lifeSec, 0.55f, 4.8f),
                DelaySec = delaySec, PeakAlpha = Mathf.Clamp(peakAlpha, 0.04f, 0.36f),
                FadeInFrac = 0.18f, FadeOutPower = 2.15f, WindSensitivity = 0f,
                StretchStart = stretch, StretchEnd = 1.02f,
                RotDeg = stretch > 1.03f ? rotDeg : Rand.Range(0f, 360f),
                AutoRandomRot = stretch <= 1.03f,
                Sprite = VfxSprite.WaterRing, Palette = VfxPalette.WaterRipple,
                Layer = VfxLayer.WaterSurface, BlendMode = VfxBlendMode.Alpha
            });
        }

        public static void EmitImpactDustBurst(
            Map map,
            Vector3 worldPos,
            Vector2 primaryDir,
            float scale,
            VfxPalette palette,
            int puffCount = 3,
            bool includeGranules = true)
        {
            if (map == null || map != Find.CurrentMap || !ImmersionCoreMod.Settings.enableAtmosphereAndVfx) return;

            Vector2 center = new Vector2(worldPos.x, worldPos.z);
            Vector2 dirNorm = primaryDir.sqrMagnitude > 0.001f ? primaryDir.normalized : Rand.InsideUnitCircle.normalized;
            Vector2 side = new Vector2(dirNorm.y, -dirNorm.x);
            int count = Mathf.Clamp(puffCount, 1, 7);

            for (int i = 0; i < count; i++)
            {
                float t = count > 1 ? Mathf.Lerp(-1f, 1f, i / (float)(count - 1)) : 0f;
                float fan = t * 0.72f + Rand.Range(-0.35f, 0.35f);
                Vector2 outDir = (dirNorm + side * fan).normalized;
                Vector2 emitPos = center + Rand.InsideUnitCircle * (0.28f * scale);
                float spd = Rand.Range(0.75f, 2.05f) * Mathf.Clamp(scale * 0.65f, 0.55f, 1.65f);
                float s0 = Mathf.Clamp(0.45f * scale * Rand.Range(0.72f, 1.18f), 0.32f, 1.85f);
                bool lowLayer = (i & 1) == 0;
                VfxSprite sp = (includeGranules && i == 0)
                    ? VfxSprite.GranularGrit
                    : (lowLayer ? (Rand.Chance(0.55f) ? VfxSprite.CloudBillow : VfxSprite.VortexSwirl) : VfxSprite.CloudWisp);

                EmitGroundDust(
                    map, emitPos, outDir * spd,
                    startSize: s0, spreadMult: Rand.Range(2.55f, 3.45f),
                    lifeSec: Rand.Range(2.1f, 3.4f) * Mathf.Clamp(scale * 0.55f, 0.75f, 1.30f),
                    peakAlpha: Mathf.Clamp(0.32f + scale * 0.06f, 0.24f, 0.54f) * Rand.Range(0.82f, 1.12f),
                    palette: palette, sprite: sp, groundHugging: lowLayer,
                    windSensitivity: lowLayer ? 0.90f : 1.35f, dragRate: Rand.Range(1.45f, 2.35f),
                    stretch: lowLayer ? Rand.Range(1.10f, 1.38f) : Rand.Range(1.25f, 1.60f),
                    delaySec: Rand.Range(0f, 0.05f), subtleLift: lowLayer ? 0.03f : 0.11f);
            }

            if (includeGranules && (palette == VfxPalette.WoodDebris || palette == VfxPalette.StoneDebris) && scale >= 0.95f)
            {
                EmitDebrisBurst(map, worldPos, dirNorm, scale, palette, scale >= 1.6f ? 4 : 2);
            }
        }

        // ==================== 6. LAZY GPU RESOURCES & PROCEDURAL TEXTURES ====================

        private static void EnsureGpuResourcesMainThread()
        {
            if (gpuReady) return;
            gpuReady = true;

            unitQuadMesh = new Mesh
            {
                name = "SmoothVehicle_VfxPrimitiveQuad",
                vertices = new[]
                {
                    new Vector3(-0.5f, 0f, -0.5f),
                    new Vector3(-0.5f, 0f,  0.5f),
                    new Vector3( 0.5f, 0f,  0.5f),
                    new Vector3( 0.5f, 0f, -0.5f),
                },
                uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(0f, 1f),
                    new Vector2(1f, 1f),
                    new Vector2(1f, 0f),
                },
                triangles = new[] { 0, 1, 2, 0, 2, 3 }
            };
            unitQuadMesh.RecalculateNormals();
            unitQuadMesh.RecalculateBounds();

            spriteTextures = new Texture2D[SpriteCount]
            {
                BuildSoftCloudTexture(),
                BuildWispyTendrilTexture(),
                BuildGranularClumpTexture(),
                BuildSwirlEddyTexture(),
                BuildWaterRippleTexture(),
                BuildSparkStreakTexture(),
                BuildSoftGlowTexture(),
                BuildDebrisChipTexture(),
                BuildHeadlightConeTexture(),
                BuildMuzzleJetTexture()
            };

            heatWaveTex = BuildTileableHeatWaveTexture();
            heatMaskTex = BuildRadialHeatMaskTexture();
            heatPlumeMaskTex = BuildPlumeHeatMaskTexture();
            shockwaveRingTex = BuildShockwaveRingMaskTexture();
            blackTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            Color blk = new Color(0f, 0f, 0f, 0f);
            blackTex.SetPixels(new[] { blk, blk, blk, blk });
            blackTex.Apply(false, true);

            shaderHeatDistort = CustomShader("SmoothVehicle_HeatHazeRefract")
                ?? DefDatabase<ShaderTypeDef>.GetNamedSilentFail("MoteHeatDistortionIntense")?.Shader
                ?? ShaderDatabase.LoadShader("Map/MoteHeatDistortionIntense")
                ?? ShaderDatabase.MoteGlowDistortBG;
            shaderShockwaveDistort = CustomShader("SmoothVehicle_ShockwaveRefract")
                ?? ShaderDatabase.MoteGlowDistortBG;
        }

        private static Shader CustomShader(string name)
        {
#if NETFRAMEWORK
            return null;
#else
            return DefDatabase<ShaderDef>.GetNamedSilentFail(name)?.Shader;
#endif
        }

        private static Material GetQuantizedMaterial(VfxBlendMode blend, VfxSprite sprite, VfxPalette palette, int bucket)
        {
            int key = ((int)blend << 16) | ((int)sprite << 8) | (int)palette;
            if (!MaterialLadderCache.TryGetValue(key, out Material[] ladder))
            {
                ladder = new Material[AlphaBuckets];
                Texture2D tex = spriteTextures[(int)sprite];
                Color baseCol = PaletteColors[(int)palette];
                float maxA = blend == VfxBlendMode.Alpha ? PaletteMaxAlpha[(int)palette] : 1.0f;
                float minA = palette == VfxPalette.WaterRipple ? 0.012f : 0.018f;

                for (int b = 0; b < AlphaBuckets; b++)
                {
                    float a = Mathf.Lerp(minA, maxA, b / (float)(AlphaBuckets - 1));
                    if (blend == VfxBlendMode.AdditiveGlow)
                    {
                        Material m = new Material(ShaderDatabase.MoteGlow)
                        {
                            mainTexture = tex,
                            color = new Color(baseCol.r * a, baseCol.g * a, baseCol.b * a, a)
                        };
                        ladder[b] = m;
                    }
                    else if (blend == VfxBlendMode.HeatShimmer && shaderHeatDistort != null)
                    {
                        bool isPlume = sprite == VfxSprite.CloudWisp || sprite == VfxSprite.MuzzleJet;
                        Material m = new Material(shaderHeatDistort)
                        {
                            mainTexture = heatWaveTex,
                            color = new Color(1f, 1f, 1f, a)
                        };
                        m.SetTexture("_MaskTex", isPlume && heatPlumeMaskTex != null ? heatPlumeMaskTex : heatMaskTex);
                        m.SetFloat("_DistortionIntensity", isPlume ? 0.0034f : 0.0022f);
                        m.SetFloat("_WaveSpeed", isPlume ? 0.72f : 0.45f);
                        m.SetFloat("_WaveScale", isPlume ? 1.35f : 1.10f);
                        // Fallback compatibility properties in case MoteHeatDistortionIntense is active
                        m.SetFloat("_DistortionSpeed", 0.50f);
                        ladder[b] = m;
                    }
                    else if (blend == VfxBlendMode.ShockwaveDistort && shaderShockwaveDistort != null)
                    {
                        Material m = new Material(shaderShockwaveDistort)
                        {
                            color = new Color(1f, 1f, 1f, a)
                        };
                        m.SetTexture("_DistortionTex", shockwaveRingTex);
                        m.SetFloat("_distortionIntensity", 0.018f);
                        m.SetFloat("_sheenIntensity", 0.10f);
                        if (shaderShockwaveDistort == ShaderDatabase.MoteGlowDistortBG)
                        {
                            m.mainTexture = blackTex;
                            m.SetFloat("_brightnessMultiplier", 1.05f);
                        }
                        ladder[b] = m;
                    }
                    else
                    {
                        ladder[b] = new Material(ShaderDatabase.Transparent)
                        {
                            mainTexture = tex,
                            color = new Color(baseCol.r, baseCol.g, baseCol.b, a)
                        };
                    }
                }
                MaterialLadderCache[key] = ladder;
            }
            return ladder[bucket];
        }

        // -------------------- Procedural 64x64 GPU Textures --------------------

        private static Texture2D BuildTileableHeatWaveTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false)
            {
                name = "SmoothVehicle_HeatWaveNoise",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear
            };
            const float twoPi = Mathf.PI * 2f;
            for (int y = 0; y < sz; y++)
            {
                float v = y / (float)sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = x / (float)sz;
                    // Seamless periodic 2-channel RG refraction flow gradients (R = dX, G = dY in [0, 1])
                    float ph1 = u * twoPi * 1f + Mathf.Sin(v * twoPi * 1f) * 0.65f;
                    float ph2 = v * twoPi * 2f + Mathf.Cos(u * twoPi * 2f) * 0.55f;
                    float dx = Mathf.Sin(ph1 + v * twoPi) * 0.68f + Mathf.Cos(u * twoPi * 2f - v * twoPi * 3f + 0.7f) * 0.32f;
                    float dy = Mathf.Cos(ph2 - u * twoPi) * 0.68f + Mathf.Sin(v * twoPi * 2f + u * twoPi * 2f + 1.3f) * 0.32f;
                    float rx = Mathf.Clamp01(0.5f + dx * 0.44f);
                    float gy = Mathf.Clamp01(0.5f + dy * 0.44f);
                    tex.SetPixel(x, y, new Color(rx, gy, 0.5f, 1f));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildPlumeHeatMaskTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false)
            {
                name = "SmoothVehicle_HeatPlumeMask",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz; // 0 = hot source origin, 1 = rising/downstream tip
                float halfW = v < 0.45f
                    ? Mathf.Lerp(0.18f, 0.86f, Mathf.Pow(v / 0.45f, 0.65f))
                    : Mathf.Lerp(0.86f, 0.16f, Mathf.Pow((v - 0.45f) / 0.55f, 1.15f));
                float along = Mathf.Clamp01((v - 0.03f) / 0.14f) * Mathf.Clamp01((0.98f - v) / 0.28f);
                along = along * along * (3f - 2f * along);
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float absDx = Mathf.Abs((u - 0.5f) * 2f);
                    float lat = Mathf.Clamp01(1f - absDx / Mathf.Max(0.05f, halfW));
                    lat = lat * lat * (3f - 2f * lat);
                    float m = Mathf.Clamp01(lat * along);
                    tex.SetPixel(x, y, new Color(m, m, m, m));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildRadialHeatMaskTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false)
            {
                name = "SmoothVehicle_HeatRadialMask",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float dx = (u - 0.5f) * 2f;
                    float dy = (v - 0.5f) * 2f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    // Smooth feathered circular mask in R channel (MoteHeatDistortionIntense multiplies by mask.r!)
                    float m = Mathf.Clamp01(1f - r);
                    m = m * m * (3f - 2f * m);
                    tex.SetPixel(x, y, new Color(m, m, m, m));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildShockwaveRingMaskTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false)
            {
                name = "SmoothVehicle_ShockwaveRingMask",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float dx = (u - 0.5f) * 2f;
                    float dy = (v - 0.5f) * 2f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    // Thin radial pressure wave ring in R channel (strictly 0 outside ring so MoteGlowDistortBG cleanly discards!)
                    float d = (r - 0.80f) / 0.10f;
                    float ring = Mathf.Exp(-(d * d)) * Mathf.Clamp01((0.97f - r) * 14f);
                    if (ring < 0.025f) ring = 0f;
                    tex.SetPixel(x, y, new Color(ring, ring, ring, ring));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildHeadlightConeTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false)
            {
                name = "SmoothVehicle_HeadlightCone",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz; // 0 = emitter lens, 1 = far beam tip
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float dx = Mathf.Abs(u - 0.5f) * 2f;
                    // Smooth widening beam half-width from 0.14 at lens to 0.96 at far end
                    float halfWidth = Mathf.Lerp(0.14f, 0.96f, Mathf.Pow(v, 0.82f));
                    float lateral = Mathf.Clamp01(1f - (dx / halfWidth));
                    lateral = lateral * lateral * (3f - 2f * lateral);
                    // Hot intense lens base tapering smoothly over beam distance
                    float along = Mathf.Clamp01(v / 0.08f) * Mathf.Pow(1f - v, 1.35f);
                    float core = Mathf.Exp(-(dx * dx) / (halfWidth * halfWidth * 0.25f)) * Mathf.Pow(1f - v, 1.8f) * 0.45f;
                    float a = Mathf.Clamp01(lateral * along * 0.92f + core) * Mathf.Clamp01((0.99f - v) * 12f);
                    tex.SetPixel(x, y, new Color(1f, 0.98f, 0.92f, a));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        /// <summary>
        /// High-detail procedural supersonic muzzle flame tongue (v=0 barrel exit -> v=1 forward tip):
        /// combines a crisp incandescent Mach-diamond inner needle with turbulent multi-lobe flame petals.
        /// </summary>
        private static Texture2D BuildMuzzleJetTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false)
            {
                name = "SmoothVehicle_MuzzleJet",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz; // 0 = muzzle exit, 1 = forward tip
                // Teardrop / supersonic blast plume width envelope: tight at barrel exit, swells around v=0.34, tapers to jagged flame tip
                float envWidth = v < 0.34f
                    ? Mathf.Lerp(0.11f, 0.62f, Mathf.Pow(v / 0.34f, 0.62f))
                    : Mathf.Lerp(0.62f, 0.05f, Mathf.Pow((v - 0.34f) / 0.66f, 0.85f));
                float alongFade = Mathf.Clamp01(v / 0.07f) * Mathf.Clamp01((0.97f - v) * 4.5f);

                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float dx = (u - 0.5f) * 2f; // -1..+1
                    float absDx = Mathf.Abs(dx);

                    // Domain-warped turbulent flame licks radiating outward from the barrel mouth
                    float n1 = Mathf.PerlinNoise(u * 6.5f + 2.4f, v * 5.2f + 1.1f);
                    float n2 = Mathf.PerlinNoise(u * 14.0f + 9.1f, v * 11.5f + 4.7f);
                    float turb = n1 * 0.65f + n2 * 0.35f;

                    // Star/petal flame modulation (gives realistic irregular supersonic combustion tongues)
                    float ang = Mathf.Atan2(dx, Mathf.Max(0.05f, v - 0.04f));
                    float tongues = 0.82f + 0.28f * Mathf.Sin(ang * 7f + n1 * 2.5f) + 0.16f * Mathf.Cos(ang * 13f - n2 * 2f);
                    float effW = Mathf.Max(0.04f, envWidth * tongues * Mathf.Lerp(0.72f, 1.24f, turb));

                    float body = Mathf.Clamp01(1f - (absDx / effW));
                    body = Mathf.Pow(body, 1.45f) * alongFade * Mathf.Lerp(0.58f, 1.28f, turb);

                    // Blinding supersonic Mach-diamond core right out of the barrel bore (v = 0.06..0.42)
                    float machV = (v - 0.20f) / 0.18f;
                    float machU = absDx / Mathf.Lerp(0.10f, 0.22f, Mathf.Clamp01(v * 2.4f));
                    float machCore = Mathf.Exp(-(machU * machU + machV * machV * 0.85f)) * 1.15f;

                    float alpha = Mathf.Clamp01(body * 0.88f + machCore * 0.92f) * Mathf.Clamp01((0.98f - v) * 14f);
                    float heat = Mathf.Clamp01(machCore * 0.95f + body * 0.45f);
                    // Hot white-yellow core grading cleanly into fiery amber-orange outer flame petals
                    Color col = new Color(
                        1.0f,
                        Mathf.Lerp(0.46f, 0.98f, heat),
                        Mathf.Lerp(0.08f, 0.86f, heat * heat),
                        alpha);
                    tex.SetPixel(x, y, col);
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildSoftCloudTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false) { name = "SmoothVehicle_CloudBillow", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            Vector2[] lobes = { new(0.49f, 0.51f), new(0.35f, 0.57f), new(0.65f, 0.46f), new(0.45f, 0.35f), new(0.58f, 0.64f), new(0.32f, 0.42f), new(0.67f, 0.58f) };
            float[] radii = { 0.34f, 0.25f, 0.26f, 0.23f, 0.24f, 0.19f, 0.20f };
            float[] weights = { 0.64f, 0.42f, 0.45f, 0.34f, 0.38f, 0.28f, 0.30f };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float n1 = Mathf.PerlinNoise(u * 4.2f + 1.7f, v * 4.2f + 3.1f);
                    float n2 = Mathf.PerlinNoise(u * 8.6f + 9.4f, v * 8.6f + 5.2f);
                    float n3 = Mathf.PerlinNoise(u * 16.5f + 2.3f, v * 16.5f + 11.8f);
                    float fbm = n1 * 0.55f + n2 * 0.30f + n3 * 0.15f;
                    float wu = u + (n1 - 0.5f) * 0.11f + (n2 - 0.5f) * 0.05f;
                    float wv = v + (n2 - 0.5f) * 0.11f + (n3 - 0.5f) * 0.05f;
                    float sum = 0f;
                    for (int l = 0; l < lobes.Length; l++)
                    {
                        float dx = wu - lobes[l].x, dy = wv - lobes[l].y;
                        float d = Mathf.Sqrt(dx * dx + dy * dy) / radii[l];
                        if (d < 1f) { float t = 1f - d * d; sum += t * t * weights[l]; }
                    }
                    float cx = u - 0.5f, cy = v - 0.5f;
                    float edge = Mathf.Clamp01(1f - Mathf.Sqrt(cx * cx + cy * cy) * 2.04f);
                    float alpha = Mathf.Clamp01((sum * Mathf.Lerp(0.42f, 1.38f, fbm) - 0.07f) * 1.32f) * Mathf.Clamp01(edge * 3.2f);
                    float shade = Mathf.Lerp(0.76f, 1.03f, Mathf.Clamp01(fbm * 0.65f + (1f - alpha) * 0.35f));
                    tex.SetPixel(x, y, new Color(shade, shade, shade, alpha));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildWispyTendrilTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false) { name = "SmoothVehicle_CloudWisp", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float n1 = Mathf.PerlinNoise(u * 5.2f + 13.4f, v * 2.8f + 2.1f);
                    float n2 = Mathf.PerlinNoise(u * 10.5f + 4.7f, v * 6.4f + 17.3f);
                    float n3 = Mathf.PerlinNoise(u * 19.0f + 8.2f, v * 12.0f + 6.5f);
                    float fbm = n1 * 0.50f + n2 * 0.34f + n3 * 0.16f;
                    float dx = (u - 0.5f + (n1 - 0.5f) * 0.16f) * 2.45f;
                    float dy = (v - 0.5f + (n2 - 0.5f) * 0.10f) * 1.65f;
                    float core = Mathf.Clamp01(1f - Mathf.Sqrt(dx * dx + dy * dy));
                    float wisps = Mathf.Pow(core, 1.35f) * Mathf.Lerp(0.28f, 1.45f, fbm);
                    float edge = Mathf.Clamp01(1f - Mathf.Sqrt((u - 0.5f) * (u - 0.5f) + (v - 0.5f) * (v - 0.5f)) * 2.04f);
                    float alpha = Mathf.Clamp01((wisps - 0.08f) * 1.38f) * Mathf.Clamp01(edge * 3.0f);
                    float shade = Mathf.Lerp(0.80f, 1.04f, fbm * 0.7f + (1f - alpha) * 0.3f);
                    tex.SetPixel(x, y, new Color(shade, shade, shade, alpha));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildGranularClumpTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false) { name = "SmoothVehicle_GranularGrit", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            Vector2[] clumps = { new(0.46f, 0.48f), new(0.32f, 0.54f), new(0.64f, 0.58f), new(0.55f, 0.33f), new(0.38f, 0.36f), new(0.71f, 0.41f), new(0.25f, 0.44f), new(0.48f, 0.71f), new(0.62f, 0.72f), new(0.35f, 0.67f), new(0.73f, 0.55f), new(0.58f, 0.25f) };
            float[] rads = { 0.26f, 0.14f, 0.13f, 0.11f, 0.12f, 0.09f, 0.09f, 0.10f, 0.08f, 0.08f, 0.07f, 0.07f };
            float[] wts = { 0.46f, 0.56f, 0.54f, 0.52f, 0.50f, 0.62f, 0.58f, 0.56f, 0.64f, 0.55f, 0.66f, 0.60f };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float n1 = Mathf.PerlinNoise(u * 7.5f + 21.1f, v * 7.5f + 5.9f);
                    float n2 = Mathf.PerlinNoise(u * 18.0f + 3.4f, v * 18.0f + 14.2f);
                    float sum = 0f;
                    for (int c = 0; c < clumps.Length; c++)
                    {
                        float dx = (u - clumps[c].x) + (n1 - 0.5f) * 0.05f, dy = (v - clumps[c].y) + (n2 - 0.5f) * 0.05f;
                        float d = Mathf.Sqrt(dx * dx + dy * dy) / rads[c];
                        if (d < 1f) { float t = 1f - d * d; sum += t * t * wts[c]; }
                    }
                    float rad = Mathf.Sqrt((u - 0.5f) * (u - 0.5f) + (v - 0.5f) * (v - 0.5f));
                    float speck = n2 > 0.72f ? (n2 - 0.72f) * 2.2f * Mathf.Clamp01(1f - rad * 2.1f) : 0f;
                    float edge = Mathf.Clamp01(1f - rad * 2.04f);
                    float alpha = Mathf.Clamp01((sum * Mathf.Lerp(0.55f, 1.25f, n1) + speck - 0.06f) * 1.28f) * Mathf.Clamp01(edge * 3.4f);
                    float shade = Mathf.Lerp(0.68f, 0.98f, Mathf.Clamp01(n1 * 0.55f + (1f - speck) * 0.45f));
                    tex.SetPixel(x, y, new Color(shade, shade, shade, alpha));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildSwirlEddyTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false) { name = "SmoothVehicle_VortexSwirl", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float dx = (u - 0.5f) * 2f, dy = (v - 0.5f) * 2f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float swirlAng = Mathf.Atan2(dy, dx) + r * 2.2f;
                    float su = 0.5f + Mathf.Cos(swirlAng) * r * 0.48f, sv = 0.5f + Mathf.Sin(swirlAng) * r * 0.48f;
                    float fbm = Mathf.PerlinNoise(su * 5.6f + 7.2f, sv * 5.6f + 19.1f) * 0.62f + Mathf.PerlinNoise(u * 11.4f + 2.8f, v * 11.4f + 8.7f) * 0.38f;
                    float rim = Mathf.Exp(-((r - 0.42f) * (r - 0.42f)) / 0.13f) * 0.85f;
                    float core = Mathf.Clamp01(1f - r * 1.15f) * 0.52f;
                    float edge = Mathf.Clamp01((0.97f - r) * 3.8f);
                    float alpha = Mathf.Clamp01(((rim + core) * Mathf.Lerp(0.45f, 1.38f, fbm) - 0.08f) * 1.32f) * edge;
                    float shade = Mathf.Lerp(0.74f, 1.03f, fbm * 0.6f + rim * 0.4f);
                    tex.SetPixel(x, y, new Color(shade, shade, shade, alpha));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildWaterRippleTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false) { name = "SmoothVehicle_WaterRing", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float dx = (u - 0.5f) * 2f, dy = (v - 0.5f) * 2f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float ang = Mathf.Atan2(dy, dx);
                    float shimmer = Mathf.PerlinNoise(Mathf.Cos(ang) * 2.4f + 3.7f, Mathf.Sin(ang) * 2.4f + 6.4f);
                    float fine = Mathf.PerlinNoise(u * 11.0f + 1.9f, v * 11.0f + 4.8f);
                    float wr = r + (shimmer - 0.5f) * 0.036f;
                    float d1 = (wr - 0.87f) / 0.040f, dT = (wr - 0.79f) / 0.042f, d2 = (wr - 0.70f) / 0.038f;
                    float c1 = Mathf.Exp(-d1 * d1), tr = Mathf.Exp(-dT * dT) * 0.38f, c2 = Mathf.Exp(-d2 * d2) * 0.28f;
                    float edgeClip = Mathf.Clamp01((0.98f - r) * 16f);
                    float alpha = Mathf.Clamp01((c1 + c2 + tr * 0.55f) * Mathf.Lerp(0.68f, 1.08f, shimmer * 0.65f + fine * 0.35f)) * edgeClip;
                    float cr = Mathf.Clamp01((c1 + c2) / Mathf.Max(0.001f, c1 + c2 + tr));
                    tex.SetPixel(x, y, new Color(Mathf.Lerp(0.42f, 0.96f, cr), Mathf.Lerp(0.56f, 0.98f, cr), Mathf.Lerp(0.68f, 1.00f, cr), alpha));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildSparkStreakTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false) { name = "SmoothVehicle_SparkStreak", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float dx = (u - 0.5f) * 2f;
                    float w = Mathf.Lerp(0.05f, 0.16f, Mathf.Clamp01(v));
                    float lat = Mathf.Exp(-(dx * dx) / (w * w));
                    float along = v >= 0.72f ? Mathf.Exp(-((v - 0.72f) * (v - 0.72f)) / 0.015f) : Mathf.Clamp01((v - 0.06f) / 0.66f);
                    float a = Mathf.Clamp01(lat * along * 1.35f);
                    float hot = Mathf.Clamp01(lat * along * 1.5f);
                    tex.SetPixel(x, y, new Color(1f, Mathf.Lerp(0.75f, 1f, hot), Mathf.Lerp(0.35f, 0.94f, hot), a));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildSoftGlowTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false) { name = "SmoothVehicle_SoftGlow", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float dx = (u - 0.5f) * 2f, dy = (v - 0.5f) * 2f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float core = Mathf.Exp(-(r * r) / 0.15f);
                    float halo = Mathf.Clamp01(1f - r);
                    float a = Mathf.Clamp01(core * 0.78f + halo * halo * 0.42f) * Mathf.Clamp01((0.99f - r) * 14f);
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static Texture2D BuildDebrisChipTexture()
        {
            const int sz = 64;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false) { name = "SmoothVehicle_DebrisChip", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            Vector2[] chips = { new(0.48f, 0.52f), new(0.30f, 0.62f), new(0.68f, 0.44f), new(0.42f, 0.30f), new(0.60f, 0.69f), new(0.26f, 0.38f), new(0.74f, 0.60f) };
            float[] rx = { 0.09f, 0.07f, 0.08f, 0.06f, 0.06f, 0.05f, 0.05f };
            float[] ry = { 0.05f, 0.04f, 0.04f, 0.05f, 0.035f, 0.04f, 0.035f };
            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float maxA = 0f;
                    for (int c = 0; c < chips.Length; c++)
                    {
                        float dx = (u - chips[c].x) / rx[c], dy = (v - chips[c].y) / ry[c];
                        float d = Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy)) * 0.7f + Mathf.Sqrt(dx * dx + dy * dy) * 0.3f;
                        if (d < 1f) { float a = Mathf.Clamp01((1f - d) * 3.5f); if (a > maxA) maxA = a; }
                    }
                    float shade = Mathf.Lerp(0.65f, 1.0f, Mathf.PerlinNoise(u * 14f + 3f, v * 14f + 7f));
                    tex.SetPixel(x, y, new Color(shade, shade, shade, maxA));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        // ==================== 7. BACKGROUND WORKER THREAD SIMULATION (ZERO TPS COST!) ====================

        private static readonly int ScopeWorkerSim =
            ImmersionProfiler.RegisterScope("core.vfx_worker", "VehiclePhysics_Particles", ProfileDomain.WorkerThread);
        private static readonly int ScopeModuleTick =
            ImmersionProfiler.RegisterScope("core.vfx_modules", "VehiclePhysics_PackUpdate", ProfileDomain.MainThread);
        private static readonly int ScopeFxTick =
            ImmersionProfiler.RegisterScope("core.fx_script", "VehiclePhysics_Script", ProfileDomain.MainThread);
        private static readonly int ScopeVfxDraw =
            ImmersionProfiler.RegisterScope("core.vfx_draw", "VehiclePhysics_Draw", ProfileDomain.MainThread);

        private static void RunWorkerSimBatch(object state)
        {
            long tWorker = ImmersionProfiler.Begin();
            int sessionId = workerSessionId;
            int mapId = workerMapId;
            try
            {
                // 1) Ingest staged emits into dense WorkerParticles array
                int ec = workerEmitCount;
                for (int i = 0; i < ec; i++)
                {
                    int slot;
                    if (workerActiveCount < MaxParticles)
                    {
                        slot = workerActiveCount++;
                    }
                    else
                    {
                        slot = workerOverwriteCursor++;
                        if (workerOverwriteCursor >= MaxParticles) workerOverwriteCursor = 0;
                    }
                    WorkerParticles[slot] = WorkerEmits[i];
                }
                workerEmitCount = 0;

                float simDt = workerSimDt;
                WeatherAtmosphere atmo = workerAtmo;
                Vector2 crossWind = new Vector2(-atmo.WindDir.y, atmo.WindDir.x);

                // 2) Build union AABB broadphase of active flow disturbers once
                float dMinX = float.MaxValue, dMaxX = float.MinValue, dMinZ = float.MaxValue, dMaxZ = float.MinValue;
                int dc = workerDisturberCount;
                for (int d = 0; d < dc; d++)
                {
                    ref FlowDisturber fd = ref WorkerDisturbers[d];
                    float pad = fd.IsRadialBlast ? fd.HalfW : (fd.HalfW + fd.HalfL + 3.2f);
                    if (fd.Pos.x - pad < dMinX) dMinX = fd.Pos.x - pad;
                    if (fd.Pos.x + pad > dMaxX) dMaxX = fd.Pos.x + pad;
                    if (fd.Pos.y - pad < dMinZ) dMinZ = fd.Pos.y - pad;
                    if (fd.Pos.y + pad > dMaxZ) dMaxZ = fd.Pos.y + pad;
                }
                bool hasDist = dc > 0;

                int outCount = 0;
                int minX = workerViewMinX, maxX = workerViewMaxX, minZ = workerViewMinZ, maxZ = workerViewMaxZ;
                float minZoomSz = workerZoomCullMinSize;

                // 3) Integrate all live particles (dense swap-remove!) and pre-build Matrix4x4 TRS render commands
                for (int i = workerActiveCount - 1; i >= 0; i--)
                {
                    ref Particle p = ref WorkerParticles[i];
                    if (!p.Active)
                    {
                        int last = --workerActiveCount;
                        if (i != last) WorkerParticles[i] = WorkerParticles[last];
                        WorkerParticles[last].Active = false;
                        continue;
                    }

                    if (simDt > 0f)
                    {
                        p.AgeSec += simDt;
                        if (p.AgeSec >= p.LifeSec)
                        {
                            int last = --workerActiveCount;
                            if (i != last) WorkerParticles[i] = WorkerParticles[last];
                            WorkerParticles[last].Active = false;
                            continue;
                        }

                        if (p.AgeSec >= 0f)
                        {
                            // Spatial roof/wall containment physics (runs lock-free on worker thread against synced viewport flags):
                            // - Indoors / under cave roofs: suppress upward rise, damp outdoor wind, spread smoke horizontally & roll off walls
                            // - Low/mid dust & smoke: bank and slide tangentially along solid walls; OverheadSmoke outdoors floats freely over roofs!
                            bool envValid = workerEnvW > 0 && workerEnvH > 0;
                            byte cellFlags = 0;
                            if (envValid && p.BlendMode == VfxBlendMode.Alpha && p.Layer != VfxLayer.WaterSurface)
                            {
                                int ex = (int)MathF.Floor(p.Pos.x) - workerEnvMinX;
                                int ez = (int)MathF.Floor(p.Pos.y) - workerEnvMinZ;
                                if ((uint)ex < (uint)workerEnvW && (uint)ez < (uint)workerEnvH)
                                {
                                    cellFlags = WorkerEnvFlags[ez * workerEnvW + ex];
                                }
                            }
                            bool inWallNow = (cellFlags & 1) != 0;
                            bool inRoofedCell = (cellFlags & 2) != 0;
                            float effWindSens = p.WindSensitivity;
                            float effBuoyancy = p.Buoyancy;
                            float effTurb = p.TurbulenceAmp;

                            if (inRoofedCell)
                            {
                                // Roofed interior: strongly shield ALL smoke/dust layers from outdoor gale & foster horizontal pooling.
                                effWindSens *= 0.08f;
                                if (effBuoyancy > 0f)
                                {
                                    effBuoyancy = p.Layer == VfxLayer.OverheadSmoke ? -0.02f : effBuoyancy * 0.25f;
                                }
                                effTurb *= 1.35f;
                            }
                            else if (envValid &&
                                     p.BlendMode == VfxBlendMode.Alpha &&
                                     effWindSens > 0.15f &&
                                     (p.Layer == VfxLayer.GroundHug || p.Layer == VfxLayer.MidPlume))
                            {
                                // Upwind wall lee-side sheltering & corner eddy turbulence (2 fast O(1) grid taps).
                                int ux1 = (int)MathF.Floor(p.Pos.x - atmo.WindDir.x * 1.4f) - workerEnvMinX;
                                int uz1 = (int)MathF.Floor(p.Pos.y - atmo.WindDir.y * 1.4f) - workerEnvMinZ;
                                bool nearUpwindWall = (uint)ux1 < (uint)workerEnvW && (uint)uz1 < (uint)workerEnvH &&
                                                      (WorkerEnvFlags[uz1 * workerEnvW + ux1] & 1) != 0;
                                if (nearUpwindWall)
                                {
                                    effWindSens *= 0.32f;
                                    effTurb *= 1.55f;
                                }
                                else
                                {
                                    int ux2 = (int)MathF.Floor(p.Pos.x - atmo.WindDir.x * 2.8f) - workerEnvMinX;
                                    int uz2 = (int)MathF.Floor(p.Pos.y - atmo.WindDir.y * 2.8f) - workerEnvMinZ;
                                    if ((uint)ux2 < (uint)workerEnvW && (uint)uz2 < (uint)workerEnvH &&
                                        (WorkerEnvFlags[uz2 * workerEnvW + ux2] & 1) != 0)
                                    {
                                        effWindSens *= 0.58f;
                                        effTurb *= 1.30f;
                                    }
                                }
                            }

                            // Travelling spatial gust fronts + atmospheric boundary-layer wind shear with plume age/height.
                            float alongW = p.Pos.x * atmo.WindDir.x + p.Pos.y * atmo.WindDir.y;
                            float acrossW = p.Pos.x * crossWind.x + p.Pos.y * crossWind.y;
                            float spatialGust = 1f +
                                                0.26f * MathF.Sin(alongW * 0.20f - workerSimClock * 2.2f + p.TurbPhase * 0.5f) +
                                                0.15f * MathF.Sin(acrossW * 0.32f + workerSimClock * 1.15f + p.TurbPhase);
                            float ageFracPre = Math.Clamp(p.AgeSec / MathF.Max(0.05f, p.LifeSec), 0f, 1f);
                            float boundaryShear = p.Layer == VfxLayer.GroundHug
                                ? (0.55f + 0.55f * ageFracPre)
                                : (0.72f + 0.52f * ageFracPre);

                            if (!inRoofedCell && atmo.WindSpeed > 1.0f && effWindSens > 0.4f)
                            {
                                if (effBuoyancy > 0f)
                                {
                                    effBuoyancy *= Math.Clamp(1f - (atmo.WindSpeed - 0.8f) * 0.35f, 0.25f, 1f);
                                }
                                p.AgeSec += simDt * Math.Clamp((atmo.WindSpeed - 1.1f) * 0.22f, 0f, 0.45f) * effWindSens;
                            }

                            Vector2 targetVel = atmo.WindVel * (effWindSens * spatialGust * boundaryShear);
                            if (effBuoyancy != 0f) targetVel.y += effBuoyancy;
                            if (effTurb > 0.001f)
                            {
                                targetVel += crossWind * (MathF.Sin(p.AgeSec * 2.1f + p.TurbPhase) * effTurb);
                            }

                            float blend = 1f - MathF.Exp(-p.DragRate * simDt);
                            p.Vel.x += (targetVel.x - p.Vel.x) * blend;
                            p.Vel.y += (targetVel.y - p.Vel.y) * blend;
                            if (inRoofedCell && p.Layer == VfxLayer.OverheadSmoke)
                            {
                                p.EndSize = MathF.Min(16f, p.EndSize + 0.55f * simDt);
                            }

                            if (hasDist &&
                                p.BlendMode == VfxBlendMode.Alpha &&
                                p.Layer != VfxLayer.WaterSurface &&
                                p.Sprite != VfxSprite.WaterRing &&
                                p.Pos.x >= dMinX && p.Pos.x <= dMaxX &&
                                p.Pos.y >= dMinZ && p.Pos.y <= dMaxZ)
                            {
                                for (int di = 0; di < dc; di++)
                                {
                                    ref FlowDisturber d = ref WorkerDisturbers[di];
                                    if (d.MapId != p.MapId) continue;

                                    if (d.IsRadialBlast)
                                    {
                                        if (inWallNow) continue;

                                        float rx = p.Pos.x - d.Pos.x;
                                        float rz = p.Pos.y - d.Pos.y;
                                        float rSq = rx * rx + rz * rz;
                                        if (p.AgeSec < 0.16f && rSq < 2.25f) continue;

                                        float blastRad = d.HalfW;
                                        if (rSq < blastRad * blastRad && rSq > 0.0004f)
                                        {
                                            bool wallBlocked = false;
                                            if (envValid)
                                            {
                                                for (int tap = 1; tap <= 3; tap++)
                                                {
                                                    float fracTap = tap * 0.25f;
                                                    int tx = (int)MathF.Floor(d.Pos.x + rx * fracTap) - workerEnvMinX;
                                                    int tz = (int)MathF.Floor(d.Pos.y + rz * fracTap) - workerEnvMinZ;
                                                    if ((uint)tx < (uint)workerEnvW && (uint)tz < (uint)workerEnvH &&
                                                        (WorkerEnvFlags[tz * workerEnvW + tx] & 1) != 0)
                                                    {
                                                        wallBlocked = true;
                                                        break;
                                                    }
                                                }
                                            }
                                            if (wallBlocked) continue;

                                            float dist = MathF.Sqrt(rSq);
                                            float fall = 1f - (dist / blastRad);
                                            float inv = 1f / dist;
                                            float impulse = MathF.Min(d.Strength, 10f) * fall * 1.75f * simDt;
                                            p.Vel.x += rx * inv * impulse;
                                            p.Vel.y += rz * inv * impulse;
                                            p.SpinDegPerSec += ((i & 1) == 0 ? 1f : -1f) * d.Strength * fall * 22f * simDt;
                                            p.EndSize = MathF.Min(16f, p.EndSize + d.Strength * 0.16f * fall * simDt);
                                        }
                                        continue;
                                    }

                                    if (p.EmitterId != 0 && p.EmitterId == d.Id && p.AgeSec < 0.42f) continue;

                                    float relX = p.Pos.x - d.Pos.x;
                                    float relZ = p.Pos.y - d.Pos.y;
                                    float envW = d.HalfW + 1.65f;
                                    float envL = d.HalfL + 1.75f;
                                    float quickR = envW + envL;
                                    if (relX * relX + relZ * relZ > quickR * quickR) continue;

                                    float lx = relX * d.Right.x + relZ * d.Right.y;
                                    float lz = relX * d.Forward.x + relZ * d.Forward.y;
                                    float absLx = MathF.Abs(lx);
                                    float alongTravel = lz * d.MoveSign;

                                    if (absLx < envW && alongTravel > -d.HalfL * 0.70f && alongTravel < envL)
                                    {
                                        float fallX = 1f - (absLx / envW);
                                        float fallZ = alongTravel > 0f
                                            ? Math.Clamp(1f - MathF.Max(0f, alongTravel - d.HalfL * 0.35f) / (envL - d.HalfL * 0.35f), 0f, 1f)
                                            : Math.Clamp(1f - (-alongTravel) / (d.HalfL * 0.75f), 0f, 1f);
                                        float fall = fallX * fallZ;
                                        if (fall > 0.01f)
                                        {
                                            float sideSign = absLx > 0.12f ? (lx >= 0f ? 1f : -1f) : ((i & 1) == 0 ? 1f : -1f);
                                            float bowBoost = alongTravel > d.HalfL * 0.25f ? 1.55f : 1.0f;
                                            float latPush = sideSign * d.Strength * 3.8f * bowBoost * fall * simDt;
                                            float fwdPush = d.MoveSign * d.Strength * 0.80f * fall * simDt;
                                            p.Vel.x += d.Right.x * latPush + d.Forward.x * fwdPush;
                                            p.Vel.y += d.Right.y * latPush + d.Forward.y * fwdPush;
                                            p.SpinDegPerSec += -sideSign * d.Speed * 46f * fall * simDt;
                                            p.EndSize = MathF.Min(16f, p.EndSize + d.Speed * 0.30f * fall * simDt);
                                            if (absLx < d.HalfW * 0.90f) p.AgeSec += simDt * 0.65f * fall;
                                        }
                                    }
                                    else if (absLx < envW * 1.25f && alongTravel <= -d.HalfL * 0.70f && alongTravel > -(d.HalfL + 2.8f))
                                    {
                                        float wakeDist = (-alongTravel) - d.HalfL * 0.70f;
                                        float fall = (1f - absLx / (envW * 1.25f)) * Math.Clamp(1f - wakeDist / 2.8f, 0f, 1f);
                                        if (fall > 0.01f)
                                        {
                                            float sideSign = absLx > 0.12f ? (lx >= 0f ? 1f : -1f) : ((i & 1) == 0 ? 1f : -1f);
                                            float fwdPull = d.MoveSign * d.Speed * 1.45f * fall * simDt;
                                            float latPull = -sideSign * d.Speed * 0.55f * fall * simDt;
                                            p.Vel.x += d.Forward.x * fwdPull + d.Right.x * latPull;
                                            p.Vel.y += d.Forward.y * fwdPull + d.Right.y * latPull;
                                            p.SpinDegPerSec += sideSign * d.Speed * 42f * fall * simDt;
                                        }
                                    }
                                }
                            }

                            if (!p.FastDebris && p.BlendMode == VfxBlendMode.Alpha && p.Sprite != VfxSprite.WaterRing)
                            {
                                if (inWallNow)
                                {
                                    p.Vel *= 0.45f;
                                    float spdSq = p.Vel.x * p.Vel.x + p.Vel.y * p.Vel.y;
                                    if (spdSq > 1.21f)
                                    {
                                        float s = 1.1f / MathF.Sqrt(spdSq);
                                        p.Vel.x *= s;
                                        p.Vel.y *= s;
                                    }
                                }
                                else
                                {
                                    float spdSq = p.Vel.x * p.Vel.x + p.Vel.y * p.Vel.y;
                                    if (spdSq > 33.64f)
                                    {
                                        float s = 5.8f / MathF.Sqrt(spdSq);
                                        p.Vel.x *= s;
                                        p.Vel.y *= s;
                                    }
                                }
                            }

                            float nextX = p.Pos.x + p.Vel.x * simDt;
                            float nextZ = p.Pos.y + p.Vel.y * simDt;
                            if (envValid &&
                                p.BlendMode == VfxBlendMode.Alpha &&
                                p.Layer != VfxLayer.WaterSurface &&
                                (p.Layer == VfxLayer.GroundHug || p.Layer == VfxLayer.MidPlume || inRoofedCell))
                            {
                                int curCx = (int)MathF.Floor(p.Pos.x) - workerEnvMinX;
                                int curCz = (int)MathF.Floor(p.Pos.y) - workerEnvMinZ;
                                int nxtCx = (int)MathF.Floor(nextX) - workerEnvMinX;
                                int nxtCz = (int)MathF.Floor(nextZ) - workerEnvMinZ;
                                bool hitX = (uint)nxtCx < (uint)workerEnvW && (uint)curCz < (uint)workerEnvH &&
                                            (WorkerEnvFlags[curCz * workerEnvW + nxtCx] & 1) != 0 &&
                                            !inWallNow;
                                bool hitZ = (uint)curCx < (uint)workerEnvW && (uint)nxtCz < (uint)workerEnvH &&
                                            (WorkerEnvFlags[nxtCz * workerEnvW + curCx] & 1) != 0 &&
                                            !inWallNow;
                                if (!hitX && !hitZ && !inWallNow &&
                                    (uint)nxtCx < (uint)workerEnvW && (uint)nxtCz < (uint)workerEnvH &&
                                    (WorkerEnvFlags[nxtCz * workerEnvW + nxtCx] & 1) != 0)
                                {
                                    hitX = true;
                                    hitZ = true;
                                }
                                if (hitX)
                                {
                                    p.Vel.x = -p.Vel.x * 0.12f;
                                    // Viscous wall friction: softly damp and cap vertical/tangential climb along walls
                                    p.Vel.y = Math.Clamp(p.Vel.y * 0.84f, -0.62f, 0.52f);
                                    p.SpinDegPerSec = Math.Clamp(p.SpinDegPerSec + ((i & 1) == 0 ? 12f : -12f) * simDt * 6f, -110f, 110f);
                                    p.EndSize = MathF.Min(16f, p.EndSize + 0.35f * simDt);
                                    nextX = p.Pos.x;
                                }
                                if (hitZ)
                                {
                                    p.Vel.y = -p.Vel.y * 0.12f;
                                    p.Vel.x = Math.Clamp(p.Vel.x * 0.86f, -0.78f, 0.78f);
                                    p.SpinDegPerSec = Math.Clamp(p.SpinDegPerSec + ((i & 1) == 0 ? -12f : 12f) * simDt * 6f, -110f, 110f);
                                    p.EndSize = MathF.Min(16f, p.EndSize + 0.35f * simDt);
                                    nextZ = p.Pos.y;
                                }
                            }
                            p.Pos.x = nextX;
                            p.Pos.y = nextZ;
                            p.RotDeg += p.SpinDegPerSec * simDt;
                        }
                    }

                    if (p.AgeSec < 0f || p.MapId != mapId) continue;

                    int ix = (int)p.Pos.x;
                    int iz = (int)p.Pos.y;
                    if (ix < minX || ix > maxX || iz < minZ || iz > maxZ) continue;

                    float frac = Math.Clamp(p.AgeSec / p.LifeSec, 0f, 1f);
                    float inT = Math.Clamp(frac / p.FadeInFrac, 0f, 1f);
                    float fadeIn = inT * inT * (3f - 2f * inT);
                    float remain = 1f - frac;
                    float effAlpha = p.PeakAlpha * fadeIn * MathF.Pow(remain, p.FadeOutPower);
                    float minVis = p.Palette == VfxPalette.WaterRipple ? 0.012f : 0.018f;
                    if (effAlpha < minVis) continue;

                    float expandT = MathF.Pow(frac, p.ExpandPower);
                    float size = p.StartSize + (p.EndSize - p.StartSize) * expandT;
                    if (size < minZoomSz) continue;

                    float effStretch = p.StretchStart > 1.02f || p.StretchEnd > 1.02f
                        ? p.StretchStart + (p.StretchEnd - p.StretchStart) * MathF.Sqrt(frac)
                        : 1f;
                    float renderAngleDeg = p.RotDeg;
                    if (p.BlendMode == VfxBlendMode.Alpha &&
                        (p.Sprite == VfxSprite.CloudWisp || (p.WindSensitivity > 0.5f && atmo.WindSpeed > 0.45f)))
                    {
                        float velSq = p.Vel.x * p.Vel.x + p.Vel.y * p.Vel.y;
                        if (velSq > 0.12f)
                        {
                            float velMag = MathF.Sqrt(velSq);
                            float windStreak = 1f + Math.Clamp(velMag * 0.24f, 0f, 0.85f);
                            effStretch = MathF.Max(effStretch, windStreak);
                            if (effStretch > 1.08f)
                            {
                                float velDeg = MathF.Atan2(p.Vel.x, p.Vel.y) * (180f / MathF.PI);
                                float wobble = MathF.Sin(p.AgeSec * 1.8f + p.TurbPhase) * 16f;
                                renderAngleDeg = velDeg + wobble;
                            }
                        }
                    }
                    float root = effStretch > 1.01f ? MathF.Sqrt(effStretch) : 1f;
                    float invRoot = effStretch > 1.01f ? 1f / root : 1f;

                    float baseY = p.Layer switch
                    {
                        VfxLayer.WaterSurface => workerYWater,
                        VfxLayer.GroundHug => workerYGroundHug,
                        VfxLayer.MidPlume => workerYMidPlume,
                        VfxLayer.OverheadGlow => workerYGlow,
                        VfxLayer.SubVehicleGlow => workerYSubVehicleGlow,
                        _ => workerYOverhead
                    };
                    float y = baseY + (i & 31) * 0.00012f;

                    // Fast manual Y-axis rotation + TRS Matrix4x4 (100% pure value-type math, safe on background thread!)
                    float rad = renderAngleDeg * (MathF.PI / 180f);
                    float cs = MathF.Cos(rad);
                    float sn = MathF.Sin(rad);
                    float sx = size * invRoot;
                    float sz = size * root;

                    Matrix4x4 mtx = default;
                    mtx.m00 = cs * sx;  mtx.m01 = 0f; mtx.m02 = sn * sz;  mtx.m03 = p.Pos.x;
                    mtx.m10 = 0f;       mtx.m11 = 1f; mtx.m12 = 0f;       mtx.m13 = y;
                    mtx.m20 = -sn * sx; mtx.m21 = 0f; mtx.m22 = cs * sz;  mtx.m23 = p.Pos.y;
                    mtx.m30 = 0f;       mtx.m31 = 0f; mtx.m32 = 0f;       mtx.m33 = 1f;

                    float cap = p.BlendMode == VfxBlendMode.Alpha ? PaletteMaxAlpha[(int)p.Palette] : 1.0f;
                    float norm = Math.Clamp((effAlpha - minVis) / MathF.Max(0.01f, cap - minVis), 0f, 1f);
                    byte bucket = (byte)Math.Clamp((int)MathF.Round(norm * (AlphaBuckets - 1)), 0, AlphaBuckets - 1);

                    ref RenderItem ri = ref backRenderBuf[outCount++];
                    ri.Matrix = mtx;
                    ri.BlendMode = p.BlendMode;
                    ri.Sprite = p.Sprite;
                    ri.Palette = p.Palette;
                    ri.Bucket = bucket;
                }

                backRenderMapId = mapId;
                backRenderSessionId = sessionId;
                backRenderCount = outCount;
                // Keep thread-local PRNG ticking for any future worker stochastic needs
                workerRngState ^= workerRngState << 13;
                workerRngState ^= workerRngState >> 17;
                workerRngState ^= workerRngState << 5;
            }
            finally
            {
                ImmersionProfiler.End(ScopeWorkerSim, tWorker);
                Volatile.Write(ref workerRunning, 0);
            }
        }

        // ==================== 8. ULTRA-THIN MAIN-THREAD DISPATCH & DRAW PASS ====================

        private static void SyncViewportEnvFlagsIfNeeded(Map map, CellRect viewRect)
        {
            if (map == null || viewRect.IsEmpty || viewRect.Width > 118 || viewRect.Height > 118)
            {
                mainEnvW = 0;
                mainEnvH = 0;
                return;
            }

            viewRect.ClipInsideMap(map);
            int frame = Time.frameCount;
            int mapId = map.uniqueID;
            if (lastEnvSyncMapId == mapId && mainEnvW > 0 &&
                frame - lastEnvSyncFrame < 15 &&
                lastEnvSyncRect.minX <= viewRect.minX &&
                lastEnvSyncRect.maxX >= viewRect.maxX &&
                lastEnvSyncRect.minZ <= viewRect.minZ &&
                lastEnvSyncRect.maxZ >= viewRect.maxZ)
            {
                return;
            }

            int minX = Math.Max(0, viewRect.minX - 4);
            int minZ = Math.Max(0, viewRect.minZ - 4);
            int maxX = Math.Min(map.Size.x - 1, viewRect.maxX + 4);
            int maxZ = Math.Min(map.Size.z - 1, viewRect.maxZ + 4);
            int w = Math.Max(0, maxX - minX + 1);
            int h = Math.Max(0, maxZ - minZ + 1);
            if (w <= 0 || h <= 0 || w * h > MaxEnvGridCells)
            {
                mainEnvW = 0;
                mainEnvH = 0;
                return;
            }

            EdificeGrid edGrid = map.edificeGrid;
            RoofGrid rGrid = map.roofGrid;
            for (int z = 0; z < h; z++)
            {
                int wz = minZ + z;
                int row = z * w;
                for (int x = 0; x < w; x++)
                {
                    IntVec3 cell = new IntVec3(minX + x, 0, wz);
                    byte flags = 0;
                    if (edGrid != null)
                    {
                        Building b = edGrid[cell];
                        if (b != null && b.def != null && b.def.Fillage == FillCategory.Full &&
                            !(b is Building_Door door && door.Open))
                        {
                            flags |= 1;
                        }
                    }
                    if (rGrid != null && rGrid.Roofed(cell))
                    {
                        flags |= 2;
                    }
                    MainEnvFlags[row + x] = flags;
                }
            }

            mainEnvMinX = minX;
            mainEnvMinZ = minZ;
            mainEnvW = w;
            mainEnvH = h;
            lastEnvSyncFrame = frame;
            lastEnvSyncMapId = mapId;
            lastEnvSyncRect = new CellRect(minX, minZ, w, h);
            mainEnvGen++;
        }

        private static void DrawDynamicThings_Postfix()
        {
            bool safeBypass = ImmersionCoreMod.Settings.safeVanillaBypass;
            bool vfxOn = !safeBypass && ImmersionCoreMod.Settings.enableAtmosphereAndVfx;
            if (!vfxOn && (workerActiveCount > 0 || frontRenderCount > 0 || pendingEmitCount > 0))
            {
                ClearAll();
                SmokeFieldSimulator.Reset();
            }

            Map curMap = Find.CurrentMap;
            if (!vfxOn || curMap == null) return;

            float now = Time.realtimeSinceStartup;
            float dt = lastUpdateRealTime >= 0f ? Mathf.Clamp(now - lastUpdateRealTime, 0f, 0.08f) : 0.016f;
            lastUpdateRealTime = now;

            float timeScale = 0f;
            if (Find.TickManager != null && !Find.TickManager.Paused)
            {
                timeScale = Mathf.Clamp(Find.TickManager.TickRateMultiplier, 0.5f, 4.0f);
            }
            float simDt = dt * timeScale;
            simClockSec += simDt;

            if (frontRenderCount == 0 && backRenderCount == 0 && workerActiveCount == 0 &&
                pendingEmitCount == 0 && FxEngine.ActiveCount == 0 && !SmokeBackendRegistry.UsesFieldRenderer &&
                !ImmersionModuleRegistry.HasFrameHandlers) return;

            WeatherAtmosphere atmo = SampleAtmosphere(curMap);
            CellRect rawViewRect = Find.CameraDriver != null
                ? Find.CameraDriver.CurrentViewRect
                : CellRect.WholeMap(curMap);
            CellRect viewRect = rawViewRect.ExpandedBy(6);

            // Step declarative FxScript timelines before worker dispatch.
            long tFx = ImmersionProfiler.Begin();
            FxEngine.TickFrame(curMap, in atmo, viewRect, simDt);
            ImmersionProfiler.End(ScopeFxTick, tFx);

            long tModules = ImmersionProfiler.Begin();
            ImmersionModuleRegistry.TickFrame(curMap, in atmo, viewRect, simDt);
            ImmersionProfiler.End(ScopeModuleTick, tModules);

            if (SmokeBackendRegistry.UsesFieldRenderer)
            {
                SmokeFieldSimulator.UpdateAndDraw(curMap);
            }

            // O(1) idle early-out when literally nothing is active
            if (frontRenderCount == 0 && backRenderCount == 0 && workerActiveCount == 0 && pendingEmitCount == 0)
            {
                return;
            }

            EnsureGpuResourcesMainThread();
            if (unitQuadMesh == null || spriteTextures == null) return;

            // Prune expired disturbers on main thread (dense swap-remove)
            int curSessionId = ImmersionCoreLifecycle.SessionId;
            int curMapId = curMap.uniqueID;
            for (int d = mainDisturberCount - 1; d >= 0; d--)
            {
                if (!MainDisturbers[d].Active || MainDisturbers[d].MapId != curMapId || (simDt > 0f && simClockSec >= MainDisturbers[d].ExpireSimTime))
                {
                    int last = --mainDisturberCount;
                    if (d != last) MainDisturbers[d] = MainDisturbers[last];
                    MainDisturbers[last].Active = false;
                }
            }

            // Non-blocking double-buffer swap & zero-GC ThreadPool dispatch!
            if (Volatile.Read(ref workerRunning) == 0)
            {
                if (backRenderCount > 0 && backRenderSessionId == curSessionId && backRenderMapId == curMapId)
                {
                    // Swap completed backBuf -> frontBuf
                    RenderItem[] tmp = frontRenderBuf;
                    frontRenderBuf = backRenderBuf;
                    backRenderBuf = tmp;
                    frontRenderCount = backRenderCount;
                    frontRenderMapId = backRenderMapId;
                    frontRenderSessionId = backRenderSessionId;
                    backRenderCount = 0;
                    backRenderMapId = -1;
                    backRenderSessionId = -1;
                }
                else
                {
                    frontRenderCount = 0;
                    frontRenderMapId = -1;
                    frontRenderSessionId = -1;
                    backRenderCount = 0;
                    backRenderMapId = -1;
                    backRenderSessionId = -1;
                }

                if (workerActiveCount > 0 || pendingEmitCount > 0)
                {
                    // Copy staged emits & disturbers into worker-owned buffers
                    int ec = pendingEmitCount;
                    for (int i = 0; i < ec; i++) WorkerEmits[i] = PendingEmits[i];
                    workerEmitCount = ec;
                    pendingEmitCount = 0;

                    int dc = mainDisturberCount;
                    for (int i = 0; i < dc; i++) WorkerDisturbers[i] = MainDisturbers[i];
                    workerDisturberCount = dc;

                    SyncViewportEnvFlagsIfNeeded(curMap, viewRect);
                    if (workerEnvGen != mainEnvGen || workerEnvW != mainEnvW)
                    {
                        if (mainEnvW > 0 && mainEnvH > 0)
                        {
                            Array.Copy(MainEnvFlags, WorkerEnvFlags, mainEnvW * mainEnvH);
                        }
                        workerEnvMinX = mainEnvMinX;
                        workerEnvMinZ = mainEnvMinZ;
                        workerEnvW = mainEnvW;
                        workerEnvH = mainEnvH;
                        workerEnvGen = mainEnvGen;
                    }

                    workerSessionId = curSessionId;
                    workerMapId = curMapId;
                    workerSimDt = simDt;
                    workerSimClock = simClockSec;
                    workerAtmo = atmo;
                    workerViewMinX = viewRect.minX;
                    workerViewMaxX = viewRect.maxX;
                    workerViewMinZ = viewRect.minZ;
                    workerViewMaxZ = viewRect.maxZ;
                    workerZoomCullMinSize = viewRect.Width > 95 ? 0.32f : 0f;
                    workerYWater = Altitudes.AltitudeFor(AltitudeLayer.Filth) + 0.008f;
                    workerYGroundHug = Altitudes.AltitudeFor(AltitudeLayer.LayingPawn) - 0.060f;
                    workerYMidPlume = Altitudes.AltitudeFor(AltitudeLayer.MoteOverhead) - 0.030f;
                    workerYOverhead = Altitudes.AltitudeFor(AltitudeLayer.MoteOverhead) + 0.020f;
                    workerYGlow = Altitudes.AltitudeFor(AltitudeLayer.MoteOverhead) + 0.045f;
                    workerYSubVehicleGlow = Altitudes.AltitudeFor(AltitudeLayer.ItemImportant) + 0.14f;

                    Volatile.Write(ref workerRunning, 1);
                    ThreadPool.QueueUserWorkItem(WorkerDelegate);
                }
            }

            // Draw pre-computed particle / glow / heat-shimmer / shockwave RenderItems (ZERO math on main thread!)
            long tDraw = ImmersionProfiler.Begin();
            if (frontRenderCount > 0 && frontRenderSessionId == curSessionId && frontRenderMapId == curMapId)
            {
                int count = frontRenderCount;
                for (int i = 0; i < count; i++)
                {
                    ref RenderItem ri = ref frontRenderBuf[i];
                    Material mat = GetQuantizedMaterial(ri.BlendMode, ri.Sprite, ri.Palette, ri.Bucket);
                    if (mat != null)
                    {
                        Graphics.DrawMesh(unitQuadMesh, ri.Matrix, mat, 0);
                    }
                }
            }

            ImmersionProfiler.End(ScopeVfxDraw, tDraw);
        }
    }
}

