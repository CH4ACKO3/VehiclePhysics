using System;
using System.Collections.Generic;
using System.Threading;
using RimWorld;
using UnityEngine;
using Verse;

namespace CH4AcKO3.ImmersionCore.Vfx
{
    /// <summary>
    /// Metadata descriptor for a selectable 2.5D smoke / fluid rendering backend.
    /// </summary>
    public sealed class SmokeBackendInfo
    {
        public string Id { get; }
        public string DisplayName { get; }
        public string Description { get; }
        public string StatusSummary { get; internal set; }

        public SmokeBackendInfo(string id, string displayName, string description, string statusSummary)
        {
            Id = id;
            DisplayName = displayName;
            Description = description;
            StatusSummary = statusSummary;
        }
    }

    /// <summary>
    /// Registry for choosing between the legacy 2.5D particle plume renderer,
    /// the MIT-style volumetric optical-depth gas field, and the GPU Gems Ch.38 2D Navier-Stokes fluid solver.
    /// </summary>
    public static class SmokeBackendRegistry
    {
        public const string LegacyParticlesId = "legacy_particles";
        public const string GasFieldOpticalId = "gasfield_optical";
        public const string NavierStokesFluidId = "navier_stokes_fluid";

        private static readonly SmokeBackendInfo[] Backends =
        {
            new SmokeBackendInfo(
                LegacyParticlesId,
                "VehiclePhysics_Cloud",
                "VehiclePhysics_CloudHint",
                "VehiclePhysics_Light"),
#if !NETFRAMEWORK
            new SmokeBackendInfo(
                GasFieldOpticalId,
                "VehiclePhysics_Volume",
                "VehiclePhysics_VolumeHint",
                "VehiclePhysics_Continuous"),
            new SmokeBackendInfo(
                NavierStokesFluidId,
                "VehiclePhysics_Fluid",
                "VehiclePhysics_FluidHint",
                "VehiclePhysics_Solver")
#endif
        };

        public static IReadOnlyList<SmokeBackendInfo> AllBackends => Backends;

        public static string ActiveBackendId { get; private set; } = LegacyParticlesId;

        public static SmokeBackendInfo ActiveBackend
        {
            get
            {
                for (int i = 0; i < Backends.Length; i++)
                {
                    if (string.Equals(Backends[i].Id, ActiveBackendId, StringComparison.OrdinalIgnoreCase))
                    {
                        return Backends[i];
                    }
                }
                return Backends[0];
            }
        }

        public static bool UsesFieldRenderer =>
            !string.Equals(ActiveBackendId, LegacyParticlesId, StringComparison.OrdinalIgnoreCase);

        public static void SelectBackend(string id)
        {
            string resolved = LegacyParticlesId;
            for (int i = 0; i < Backends.Length; i++)
            {
                if (string.Equals(Backends[i].Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    resolved = Backends[i].Id;
                    break;
                }
            }

            if (!string.Equals(ActiveBackendId, resolved, StringComparison.OrdinalIgnoreCase))
            {
                ActiveBackendId = resolved;
                SmokeFieldSimulator.OnBackendChanged(resolved);
            }
        }
    }

    /// <summary>
    /// Zero-GC, lock-free background-threaded 128x128 sliding-window 2.5D smoke &amp; Navier-Stokes fluid simulator.
    /// Supports both volumetric Beer-Lambert gas-field advection and Jos Stam / GPU Gems Ch.38 Stable Fluids
    /// (vorticity confinement, wall boundaries, 6-iteration Jacobi pressure projection, semi-Lagrangian advection).
    /// </summary>
    [StaticConstructorOnStartup]
    public static class SmokeFieldSimulator
    {
        public const int GridSize = 128;
        private const int CellCount = GridSize * GridSize;
        private const float StepIntervalSec = 0.045f; // ~22.2 Hz background solver cadence
        private const float MaxVelocity = 12.0f;
        private const float MaxCurlEncode = 6.0f;

        private const int MaxSplatQueue = 512;
        private const int MaxWakeQueue = 128;
        private const int MaxBlastQueue = 64;

        private struct SplatCmd
        {
            public int MapId;
            public Vector2 Pos;
            public Vector2 Vel;
            public float Radius;
            public float Density;
            public int Channel;
            public bool HighLayer;
        }

        private struct WakeCmd
        {
            public int MapId;
            public Vector2 Pos;
            public Vector2 Vel;
            public float HalfWidth;
            public float HalfLength;
            public float HeadingDeg;
        }

        private struct BlastCmd
        {
            public int MapId;
            public Vector2 Pos;
            public float Radius;
            public float Strength;
        }

        // Simulation state arrays (owned exclusively by worker while workerState == 1)
        private static readonly float[] DensR = new float[CellCount];
        private static readonly float[] DensG = new float[CellCount];
        private static readonly float[] DensB = new float[CellCount];
        private static readonly float[] DensA = new float[CellCount];
        private static readonly float[] TmpDensR = new float[CellCount];
        private static readonly float[] TmpDensG = new float[CellCount];
        private static readonly float[] TmpDensB = new float[CellCount];
        private static readonly float[] TmpDensA = new float[CellCount];

        private static readonly float[] VelX = new float[CellCount];
        private static readonly float[] VelZ = new float[CellCount];
        private static readonly float[] TmpVelX = new float[CellCount];
        private static readonly float[] TmpVelZ = new float[CellCount];
        private static readonly float[] Curl = new float[CellCount];
        private static readonly float[] Div = new float[CellCount];
        private static readonly float[] Pressure = new float[CellCount];
        private static readonly float[] TmpPressure = new float[CellCount];

        private static readonly byte[] SolidMask = new byte[CellCount];
        private static readonly byte[] RoofMask = new byte[CellCount];
        private static readonly byte[] WorkerVanillaSmoke = new byte[CellCount];

        // Main-thread environment staging buffers
        private static readonly byte[] MainSolidMask = new byte[CellCount];
        private static readonly byte[] MainRoofMask = new byte[CellCount];
        private static readonly byte[] MainVanillaSmoke = new byte[CellCount];
        private static int mainEnvGen;
        private static int workerEnvGen;
        private static int lastEnvSyncFrame = -999;
        private static int lastEnvMapId = -1;
        private static int lastEnvOriginX = int.MinValue;
        private static int lastEnvOriginZ = int.MinValue;
        private static bool mainHadVanillaGas;

        // Texture pixel staging buffers (worker writes while workerState == 1; main uploads while workerState == 2)
        private static readonly Color32[] StagingColorPixels = new Color32[CellCount];
        private static readonly Color32[] StagingFlowPixels = new Color32[CellCount];

        // Spin-guarded fixed-capacity ring queues (MainThread -> Worker)
        private static int queueSpin;
        private static readonly SplatCmd[] SplatRing = new SplatCmd[MaxSplatQueue];
        private static int splatHead;
        private static int splatCount;
        private static readonly SplatCmd[] WorkerSplats = new SplatCmd[MaxSplatQueue];

        private static readonly WakeCmd[] WakeRing = new WakeCmd[MaxWakeQueue];
        private static int wakeHead;
        private static int wakeCount;
        private static readonly WakeCmd[] WorkerWakes = new WakeCmd[MaxWakeQueue];

        private static readonly BlastCmd[] BlastRing = new BlastCmd[MaxBlastQueue];
        private static int blastHead;
        private static int blastCount;
        private static readonly BlastCmd[] WorkerBlasts = new BlastCmd[MaxBlastQueue];

        // Worker synchronization state: 0 = Idle, 1 = Running, 2 = ReadyForUpload
        private static int workerState;
        private static readonly WaitCallback WorkerDelegate = RunWorkerStep;

        // Worker parameters & outputs
        private static int workerMapId;
        private static float workerSimDt;
        private static float workerSimClock;
        private static WeatherAtmosphere workerAtmo;
        private static bool workerUseNavierStokes;
        private static int workerDesiredOriginX;
        private static int workerDesiredOriginZ;
        private static int workerPublishedOriginX;
        private static int workerPublishedOriginZ;
        private static bool workerHasActiveContent;

        // Persistent worker window state
        private static int simOriginX;
        private static int simOriginZ;
        private static bool simHasOrigin;
        private static bool workerResetRequested;

        // Main-thread window & timing state
        private static int activeMapId = -1;
        private static int mainOriginX;
        private static int mainOriginZ;
        private static bool hasValidMainOrigin;
        private static int curOriginX;
        private static int curOriginZ;
        private static int prevOriginX;
        private static int prevOriginZ;
        private static bool hasPrevSnapshot;
        private static bool hasCurContent;
        private static bool hasPrevContent;

        private static float lastUpdateRealTime = -1f;
        private static float simClockSec;
        private static float stepAccumSec = StepIntervalSec;
        private static float fadeT = 1f;
        private static float mainWindDispX;
        private static float mainWindDispZ;

        // Main-thread GPU resources
        private static bool texturesInitialized;
        private static Texture2D gasTexCur;
        private static Texture2D gasTexPrev;
        private static Texture2D flowTex;
        private static Mesh quadMesh;
        private static Material smokeMat;
        private static Shader resolvedShader;
        private static int nextShaderRetryFrame;

        // Cached shader property IDs
        private static int idGasTexCur;
        private static int idGasTexPrev;
        private static int idFlowTex;
        private static int idSootColor;
        private static int idDustColor;
        private static int idSteamColor;
        private static int idHazeColor;
        private static int idSunColor;
        private static int idWindowCur;
        private static int idWindowPrev;
        private static int idParams;
        private static int idFluidParams;
        private static int idWindDisplacement;

        internal static void OnBackendChanged(string newBackendId)
        {
            if (string.Equals(newBackendId, SmokeBackendRegistry.LegacyParticlesId, StringComparison.OrdinalIgnoreCase))
            {
                Reset();
            }
            else if (string.Equals(newBackendId, SmokeBackendRegistry.GasFieldOpticalId, StringComparison.OrdinalIgnoreCase))
            {
                // Keep visible smoke densities while clearing residual projection pressure.
                WaitWorkerIdle();
                Array.Clear(Pressure, 0, CellCount);
                Array.Clear(TmpPressure, 0, CellCount);
                Array.Clear(Div, 0, CellCount);
                Array.Clear(Curl, 0, CellCount);
            }
        }

        public static void InjectSmokeSplat(
            Map map,
            Vector2 pos,
            Vector2 vel,
            float radius,
            float density,
            int channel,
            bool highLayer = false)
        {
            if (map == null || !SmokeBackendRegistry.UsesFieldRenderer)
            {
                return;
            }
            if (ImmersionCoreMod.Settings != null && !ImmersionCoreMod.Settings.enableAtmosphereAndVfx)
            {
                return;
            }
            if (density <= 0.0005f || radius <= 0.05f)
            {
                return;
            }

            AcquireQueueSpin();
            int idx = (splatHead + splatCount) % MaxSplatQueue;
            if (splatCount < MaxSplatQueue)
            {
                splatCount++;
            }
            else
            {
                splatHead = (splatHead + 1) % MaxSplatQueue;
            }

            SplatRing[idx] = new SplatCmd
            {
                MapId = map.uniqueID,
                Pos = pos,
                Vel = vel,
                Radius = Mathf.Clamp(radius, 0.55f, 12.0f),
                Density = Mathf.Clamp(density, 0f, 3.0f),
                Channel = channel,
                HighLayer = highLayer
            };
            ReleaseQueueSpin();
        }

        public static void InjectMovingBodyWake(
            Map map,
            Vector2 pos,
            Vector2 vel,
            float halfWidth,
            float halfLength,
            float headingDeg)
        {
            if (map == null || !SmokeBackendRegistry.UsesFieldRenderer)
            {
                return;
            }
            if (ImmersionCoreMod.Settings != null && !ImmersionCoreMod.Settings.enableAtmosphereAndVfx)
            {
                return;
            }
            if (vel.sqrMagnitude < 0.16f)
            {
                return;
            }

            AcquireQueueSpin();
            int idx = (wakeHead + wakeCount) % MaxWakeQueue;
            if (wakeCount < MaxWakeQueue)
            {
                wakeCount++;
            }
            else
            {
                wakeHead = (wakeHead + 1) % MaxWakeQueue;
            }

            WakeRing[idx] = new WakeCmd
            {
                MapId = map.uniqueID,
                Pos = pos,
                Vel = vel,
                HalfWidth = Mathf.Clamp(halfWidth, 0.45f, 6.0f),
                HalfLength = Mathf.Clamp(halfLength, 0.65f, 9.0f),
                HeadingDeg = headingDeg
            };
            ReleaseQueueSpin();
        }

        public static void InjectRadialBlast(Map map, Vector2 pos, float radius, float strength)
        {
            if (map == null || !SmokeBackendRegistry.UsesFieldRenderer)
            {
                return;
            }
            if (ImmersionCoreMod.Settings != null && !ImmersionCoreMod.Settings.enableAtmosphereAndVfx)
            {
                return;
            }
            if (radius <= 0.25f || strength <= 0.05f)
            {
                return;
            }

            AcquireQueueSpin();
            int idx = (blastHead + blastCount) % MaxBlastQueue;
            if (blastCount < MaxBlastQueue)
            {
                blastCount++;
            }
            else
            {
                blastHead = (blastHead + 1) % MaxBlastQueue;
            }

            BlastRing[idx] = new BlastCmd
            {
                MapId = map.uniqueID,
                Pos = pos,
                Radius = Mathf.Clamp(radius, 1.0f, 14.0f),
                Strength = Mathf.Clamp(strength, 0.5f, 26.0f)
            };
            ReleaseQueueSpin();
        }

        public static void ClearMap(int mapId)
        {
            if (activeMapId == mapId || lastEnvMapId == mapId || (Volatile.Read(ref workerState) != 0 && workerMapId == mapId))
            {
                Reset();
            }
        }

        public static void Reset()
        {
            WaitWorkerIdle();

            AcquireQueueSpin();
            splatHead = 0;
            splatCount = 0;
            wakeHead = 0;
            wakeCount = 0;
            blastHead = 0;
            blastCount = 0;
            ReleaseQueueSpin();

            Array.Clear(DensR, 0, CellCount);
            Array.Clear(DensG, 0, CellCount);
            Array.Clear(DensB, 0, CellCount);
            Array.Clear(DensA, 0, CellCount);
            Array.Clear(TmpDensR, 0, CellCount);
            Array.Clear(TmpDensG, 0, CellCount);
            Array.Clear(TmpDensB, 0, CellCount);
            Array.Clear(TmpDensA, 0, CellCount);
            Array.Clear(VelX, 0, CellCount);
            Array.Clear(VelZ, 0, CellCount);
            Array.Clear(TmpVelX, 0, CellCount);
            Array.Clear(TmpVelZ, 0, CellCount);
            Array.Clear(Curl, 0, CellCount);
            Array.Clear(Div, 0, CellCount);
            Array.Clear(Pressure, 0, CellCount);
            Array.Clear(TmpPressure, 0, CellCount);
            Array.Clear(SolidMask, 0, CellCount);
            Array.Clear(RoofMask, 0, CellCount);
            Array.Clear(WorkerVanillaSmoke, 0, CellCount);
            Array.Clear(MainSolidMask, 0, CellCount);
            Array.Clear(MainRoofMask, 0, CellCount);
            Array.Clear(MainVanillaSmoke, 0, CellCount);
            Array.Clear(StagingColorPixels, 0, CellCount);
            Array.Clear(StagingFlowPixels, 0, CellCount);

            simHasOrigin = false;
            hasValidMainOrigin = false;
            hasPrevSnapshot = false;
            hasCurContent = false;
            hasPrevContent = false;
            workerHasActiveContent = false;
            workerResetRequested = false;
            activeMapId = -1;
            workerMapId = -1;
            lastEnvSyncFrame = -999;
            lastEnvMapId = -1;
            lastEnvOriginX = int.MinValue;
            lastEnvOriginZ = int.MinValue;
            mainHadVanillaGas = false;
            lastUpdateRealTime = -1f;
            stepAccumSec = StepIntervalSec;
            fadeT = 1f;
            Volatile.Write(ref workerState, 0);

            if (texturesInitialized)
            {
                ClearTextureToZero(gasTexCur);
                ClearTextureToZero(gasTexPrev);
                ClearFlowTextureNeutral(flowTex);
            }
        }

        public static void UpdateAndDraw(Map map)
        {
            if (map == null || !SmokeBackendRegistry.UsesFieldRenderer)
            {
                return;
            }
            if (ImmersionCoreMod.Settings != null && !ImmersionCoreMod.Settings.enableAtmosphereAndVfx)
            {
                return;
            }

            int mapId = map.uniqueID;
            if (activeMapId != mapId)
            {
                Reset();
                activeMapId = mapId;
            }

            float now = Time.realtimeSinceStartup;
            float realDt = lastUpdateRealTime >= 0f ? Mathf.Clamp(now - lastUpdateRealTime, 0f, 0.08f) : 0.016f;
            lastUpdateRealTime = now;

            float timeScale = 0f;
            if (Find.TickManager != null && !Find.TickManager.Paused)
            {
                timeScale = Mathf.Clamp(Find.TickManager.TickRateMultiplier, 0.5f, 4.0f);
            }
            float simDt = realDt * timeScale;
            simClockSec += simDt;

            WeatherAtmosphere atmo = VfxPrimitives.SampleAtmosphere(map);
            mainWindDispX += atmo.WindVel.x * simDt;
            mainWindDispZ += atmo.WindVel.y * simDt;

            CellRect viewRect = Find.CameraDriver != null
                ? Find.CameraDriver.CurrentViewRect
                : CellRect.WholeMap(map);

            int camCenterX = (viewRect.minX + viewRect.maxX) >> 1;
            int camCenterZ = (viewRect.minZ + viewRect.maxZ) >> 1;
            int targetOriginX = camCenterX - (GridSize >> 1);
            int targetOriginZ = camCenterZ - (GridSize >> 1);
            if (!hasValidMainOrigin ||
                Math.Abs(targetOriginX - mainOriginX) >= 4 ||
                Math.Abs(targetOriginZ - mainOriginZ) >= 4)
            {
                mainOriginX = targetOriginX;
                mainOriginZ = targetOriginZ;
                hasValidMainOrigin = true;
            }

            EnsureGpuResourcesMainThread();

            // 1) Swap & upload completed worker snapshot on MainThread
            if (Volatile.Read(ref workerState) == 2)
            {
                if (texturesInitialized)
                {
                    Texture2D tmp = gasTexPrev;
                    gasTexPrev = gasTexCur;
                    gasTexCur = tmp;

                    prevOriginX = curOriginX;
                    prevOriginZ = curOriginZ;
                    hasPrevContent = hasCurContent;

                    curOriginX = workerPublishedOriginX;
                    curOriginZ = workerPublishedOriginZ;
                    hasCurContent = workerHasActiveContent;

                    gasTexCur.SetPixels32(StagingColorPixels);
                    gasTexCur.Apply(false, false);

                    flowTex.SetPixels32(StagingFlowPixels);
                    flowTex.Apply(false, false);

                    if (!hasPrevSnapshot)
                    {
                        prevOriginX = curOriginX;
                        prevOriginZ = curOriginZ;
                        hasPrevContent = hasCurContent;
                        gasTexPrev.SetPixels32(StagingColorPixels);
                        gasTexPrev.Apply(false, false);
                        hasPrevSnapshot = true;
                        fadeT = 1f;
                    }
                    else
                    {
                        fadeT = 0f;
                    }
                }

                Volatile.Write(ref workerState, 0);
            }

            if (simDt > 0f)
            {
                fadeT = Mathf.Clamp01(fadeT + simDt / StepIntervalSec);
                stepAccumSec += simDt;
            }

            // 2) Dispatch next ~22 Hz background solver step if idle
            bool hasQueuedInput = splatCount > 0 || wakeCount > 0 || blastCount > 0;
            if (Volatile.Read(ref workerState) == 0 && simDt > 0f && stepAccumSec >= StepIntervalSec)
            {
                SyncEnvMasksIfNeeded(map);

                bool hasVanillaGas = mainHadVanillaGas;
                if (hasCurContent || hasPrevContent || hasQueuedInput || hasVanillaGas)
                {
                    if (workerEnvGen != mainEnvGen)
                    {
                        Buffer.BlockCopy(MainSolidMask, 0, SolidMask, 0, CellCount);
                        Buffer.BlockCopy(MainRoofMask, 0, RoofMask, 0, CellCount);
                        Buffer.BlockCopy(MainVanillaSmoke, 0, WorkerVanillaSmoke, 0, CellCount);
                        workerEnvGen = mainEnvGen;
                    }

                    workerMapId = mapId;
                    workerSimDt = Mathf.Clamp(stepAccumSec, 0.015f, 0.065f);
                    workerSimClock = simClockSec;
                    workerAtmo = atmo;
                    workerUseNavierStokes = string.Equals(
                        SmokeBackendRegistry.ActiveBackendId,
                        SmokeBackendRegistry.NavierStokesFluidId,
                        StringComparison.OrdinalIgnoreCase);
                    workerDesiredOriginX = mainOriginX;
                    workerDesiredOriginZ = mainOriginZ;
                    stepAccumSec = 0f;

                    Volatile.Write(ref workerState, 1);
                    ThreadPool.QueueUserWorkItem(WorkerDelegate);
                }
                else
                {
                    stepAccumSec = StepIntervalSec;
                }
            }

            // 3) Draw single view/window-sized quad if any smoke density is visible
            if (!texturesInitialized || smokeMat == null || quadMesh == null)
            {
                return;
            }
            if (!hasCurContent && !hasPrevContent)
            {
                return;
            }

            float invGrid = 1.0f / GridSize;
            smokeMat.SetTexture(idGasTexCur, gasTexCur);
            smokeMat.SetTexture(idGasTexPrev, gasTexPrev);
            smokeMat.SetTexture(idFlowTex, flowTex);

            smokeMat.SetVector(idWindowCur, new Vector4(invGrid, invGrid, -curOriginX * invGrid, -curOriginZ * invGrid));
            smokeMat.SetVector(idWindowPrev, new Vector4(invGrid, invGrid, -prevOriginX * invGrid, -prevOriginZ * invGrid));

            bool isNs = string.Equals(
                SmokeBackendRegistry.ActiveBackendId,
                SmokeBackendRegistry.NavierStokesFluidId,
                StringComparison.OrdinalIgnoreCase);

            float opticalGain = isNs ? 2.45f : 2.15f;
            float opacityScale = isNs ? 0.92f : 0.88f;
            smokeMat.SetVector(idParams, new Vector4(fadeT, opticalGain, opacityScale, simClockSec));
            smokeMat.SetVector(idFluidParams, new Vector4(isNs ? 1.0f : 0.0f, isNs ? 0.90f : 0.45f, isNs ? 0.42f : 0.34f, GridSize));
            smokeMat.SetVector(idWindDisplacement, new Vector4(mainWindDispX, mainWindDispZ, 0f, 0f));

            // Sky/sun illumination with subtle night floor
            float g = Mathf.Clamp01(atmo.SkyGlow);
            float sunR = Mathf.Lerp(0.18f, 1.00f, g);
            float sunG = Mathf.Lerp(0.21f, 0.96f, g);
            float sunB = Mathf.Lerp(0.30f, 0.88f, g);
            float ambientFloor = Mathf.Lerp(0.16f, 0.08f, g);
            smokeMat.SetVector(idSunColor, new Vector4(sunR, sunG, sunB, ambientFloor));

            float altitudeY = Altitudes.AltitudeFor(AltitudeLayer.Gas);
            float quadCenterX = curOriginX + GridSize * 0.5f;
            float quadCenterZ = curOriginZ + GridSize * 0.5f;
            Matrix4x4 mtx = Matrix4x4.TRS(
                new Vector3(quadCenterX, altitudeY, quadCenterZ),
                Quaternion.identity,
                new Vector3(GridSize, 1f, GridSize));

            Graphics.DrawMesh(quadMesh, mtx, smokeMat, 0);
        }

        // ==================== MAIN-THREAD ENVIRONMENT & GPU SETUP ====================

        private static void SyncEnvMasksIfNeeded(Map map)
        {
            int frame = Time.frameCount;
            int mapId = map.uniqueID;
            if (lastEnvMapId == mapId &&
                frame - lastEnvSyncFrame < 6 &&
                lastEnvOriginX == mainOriginX &&
                lastEnvOriginZ == mainOriginZ)
            {
                return;
            }

            int mapW = map.Size.x;
            int mapH = map.Size.z;
            EdificeGrid edGrid = map.edificeGrid;
            RoofGrid rGrid = map.roofGrid;
            GasGrid gGrid = map.gasGrid;
            bool sampleGas = gGrid != null && gGrid.CalculateGasEffects;
            bool foundGas = false;

            for (int z = 0; z < GridSize; z++)
            {
                int wz = mainOriginZ + z;
                int row = z * GridSize;
                bool validZ = (uint)wz < (uint)mapH;

                for (int x = 0; x < GridSize; x++)
                {
                    int wx = mainOriginX + x;
                    int idx = row + x;
                    if (!validZ || (uint)wx >= (uint)mapW)
                    {
                        MainSolidMask[idx] = 1;
                        MainRoofMask[idx] = 0;
                        MainVanillaSmoke[idx] = 0;
                        continue;
                    }

                    IntVec3 cell = new IntVec3(wx, 0, wz);
                    byte solid = 0;
                    if (edGrid != null)
                    {
                        Building b = edGrid[cell];
                        if (b != null && b.def != null && b.def.Fillage == FillCategory.Full &&
                            !(b is Building_Door door && door.Open))
                        {
                            solid = 1;
                        }
                    }
                    MainSolidMask[idx] = solid;

                    byte roof = 0;
                    if (rGrid != null)
                    {
                        RoofDef rd = rGrid.RoofAt(cell);
                        if (rd != null)
                        {
                            roof = rd.isThickRoof ? (byte)2 : (byte)1;
                        }
                    }
                    MainRoofMask[idx] = roof;

                    if (sampleGas && solid == 0)
                    {
                        byte vSmoke = (byte)(gGrid.GetDirect(cell) & 0xFF);
                        MainVanillaSmoke[idx] = vSmoke;
                        if (vSmoke > 0)
                        {
                            foundGas = true;
                        }
                    }
                    else
                    {
                        MainVanillaSmoke[idx] = 0;
                    }
                }
            }

            mainHadVanillaGas = foundGas;
            lastEnvSyncFrame = frame;
            lastEnvMapId = mapId;
            lastEnvOriginX = mainOriginX;
            lastEnvOriginZ = mainOriginZ;
            mainEnvGen++;
        }

        private static void EnsureGpuResourcesMainThread()
        {
            if (!texturesInitialized)
            {
                texturesInitialized = true;

                gasTexCur = CreateFieldTexture("ImmersionCore_SmokeGasCur");
                gasTexPrev = CreateFieldTexture("ImmersionCore_SmokeGasPrev");
                flowTex = CreateFieldTexture("ImmersionCore_SmokeFlow");
                ClearTextureToZero(gasTexCur);
                ClearTextureToZero(gasTexPrev);
                ClearFlowTextureNeutral(flowTex);

                quadMesh = new Mesh
                {
                    name = "ImmersionCore_SmokeFieldQuad",
                    vertices = new[]
                    {
                        new Vector3(-0.5f, 0f, -0.5f),
                        new Vector3(-0.5f, 0f,  0.5f),
                        new Vector3( 0.5f, 0f,  0.5f),
                        new Vector3( 0.5f, 0f, -0.5f)
                    },
                    uv = new[]
                    {
                        new Vector2(0f, 0f),
                        new Vector2(0f, 1f),
                        new Vector2(1f, 1f),
                        new Vector2(1f, 0f)
                    },
                    triangles = new[] { 0, 1, 2, 0, 2, 3 }
                };
                quadMesh.RecalculateNormals();
                quadMesh.RecalculateBounds();

                idGasTexCur = Shader.PropertyToID("_GasTexCur");
                idGasTexPrev = Shader.PropertyToID("_GasTexPrev");
                idFlowTex = Shader.PropertyToID("_FlowTex");
                idSootColor = Shader.PropertyToID("_SootColor");
                idDustColor = Shader.PropertyToID("_DustColor");
                idSteamColor = Shader.PropertyToID("_SteamColor");
                idHazeColor = Shader.PropertyToID("_HazeColor");
                idSunColor = Shader.PropertyToID("_SunColor");
                idWindowCur = Shader.PropertyToID("_WindowCur");
                idWindowPrev = Shader.PropertyToID("_WindowPrev");
                idParams = Shader.PropertyToID("_Params");
                idFluidParams = Shader.PropertyToID("_FluidParams");
                idWindDisplacement = Shader.PropertyToID("_WindDisplacement");
            }

            if (smokeMat == null && Time.frameCount >= nextShaderRetryFrame)
            {
#if !NETFRAMEWORK
                resolvedShader = DefDatabase<ShaderDef>.GetNamedSilentFail("ImmersionCore_SmokeField")?.Shader;
#else
                resolvedShader = null;
#endif
                if (resolvedShader != null)
                {
                    smokeMat = new Material(resolvedShader)
                    {
                        name = "ImmersionCore_SmokeFieldMat"
                    };
                    smokeMat.SetVector(idSootColor, new Vector4(0.11f, 0.11f, 0.12f, 1.0f));
                    smokeMat.SetVector(idDustColor, new Vector4(0.64f, 0.54f, 0.40f, 1.0f));
                    smokeMat.SetVector(idSteamColor, new Vector4(0.84f, 0.87f, 0.90f, 1.0f));
                    smokeMat.SetVector(idHazeColor, new Vector4(0.46f, 0.47f, 0.50f, 1.0f));

                    UpdateBackendStatuses("VehiclePhysics_Ready");
                }
                else
                {
                    nextShaderRetryFrame = Time.frameCount + 120;
                    UpdateBackendStatuses("VehiclePhysics_Waiting");
                }
            }
        }

        private static Texture2D CreateFieldTexture(string texName)
        {
            Texture2D tex = new Texture2D(GridSize, GridSize, TextureFormat.RGBA32, false)
            {
                name = texName,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
#if !NETFRAMEWORK
            tex.EnsureGpuResident();
#endif
            return tex;
        }

        private static void ClearTextureToZero(Texture2D tex)
        {
            if (tex == null) return;
            Array.Clear(StagingColorPixels, 0, CellCount);
            tex.SetPixels32(StagingColorPixels);
            tex.Apply(false, false);
        }

        private static void ClearFlowTextureNeutral(Texture2D tex)
        {
            if (tex == null) return;
            Color32 neutral = new Color32(128, 128, 128, 255);
            for (int i = 0; i < CellCount; i++)
            {
                StagingFlowPixels[i] = neutral;
            }
            tex.SetPixels32(StagingFlowPixels);
            tex.Apply(false, false);
        }

        private static void UpdateBackendStatuses(string detail)
        {
            IReadOnlyList<SmokeBackendInfo> all = SmokeBackendRegistry.AllBackends;
            for (int i = 0; i < all.Count; i++)
            {
                if (!string.Equals(all[i].Id, SmokeBackendRegistry.LegacyParticlesId, StringComparison.OrdinalIgnoreCase))
                {
                    all[i].StatusSummary = "VehiclePhysics_Grid|" + detail;
                }
            }
        }

        // ==================== BACKGROUND SOLVER WORKER ====================

        private static void RunWorkerStep(object _)
        {
            try
            {
                if (workerResetRequested)
                {
                    workerResetRequested = false;
                    simHasOrigin = false;
                }

                // 1) Shift sliding world window if camera moved
                ShiftWindowIfNeeded(workerDesiredOriginX, workerDesiredOriginZ);

                // 2) Drain fixed ring queues into worker-local buffers & apply inputs
                DrainAndApplyInputs(workerMapId, workerSimClock);

                // 3) Step chosen backend physics
                float dt = workerSimDt;
                if (workerUseNavierStokes)
                {
                    StepNavierStokesFluid(dt, workerAtmo);
                }
                else
                {
                    StepGasFieldOptical(dt, workerAtmo);
                }

                // 4) Bake RGBA32 density & flow staging textures
                bool anyContent = BakeStagingTextures(workerUseNavierStokes);
                workerPublishedOriginX = simOriginX;
                workerPublishedOriginZ = simOriginZ;
                workerHasActiveContent = anyContent;
            }
            catch (Exception ex)
            {
                Log.Warning($"[ImmersionCore.SmokeField] Worker exception: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref workerState, 2);
            }
        }

        private static void ShiftWindowIfNeeded(int targetOx, int targetOz)
        {
            if (!simHasOrigin)
            {
                simOriginX = targetOx;
                simOriginZ = targetOz;
                simHasOrigin = true;
                return;
            }

            int dx = targetOx - simOriginX;
            int dz = targetOz - simOriginZ;
            if (dx == 0 && dz == 0)
            {
                return;
            }

            if (Math.Abs(dx) >= GridSize || Math.Abs(dz) >= GridSize)
            {
                Array.Clear(DensR, 0, CellCount);
                Array.Clear(DensG, 0, CellCount);
                Array.Clear(DensB, 0, CellCount);
                Array.Clear(DensA, 0, CellCount);
                Array.Clear(VelX, 0, CellCount);
                Array.Clear(VelZ, 0, CellCount);
                Array.Clear(Pressure, 0, CellCount);
                simOriginX = targetOx;
                simOriginZ = targetOz;
                return;
            }

            for (int z = 0; z < GridSize; z++)
            {
                int srcZ = z + dz;
                int dstRow = z * GridSize;
                if ((uint)srcZ >= GridSize)
                {
                    for (int x = 0; x < GridSize; x++)
                    {
                        int idx = dstRow + x;
                        TmpDensR[idx] = 0f;
                        TmpDensG[idx] = 0f;
                        TmpDensB[idx] = 0f;
                        TmpDensA[idx] = 0f;
                        TmpVelX[idx] = 0f;
                        TmpVelZ[idx] = 0f;
                        TmpPressure[idx] = 0f;
                    }
                    continue;
                }

                int srcRow = srcZ * GridSize;
                for (int x = 0; x < GridSize; x++)
                {
                    int srcX = x + dx;
                    int dstIdx = dstRow + x;
                    if ((uint)srcX >= GridSize)
                    {
                        TmpDensR[dstIdx] = 0f;
                        TmpDensG[dstIdx] = 0f;
                        TmpDensB[dstIdx] = 0f;
                        TmpDensA[dstIdx] = 0f;
                        TmpVelX[dstIdx] = 0f;
                        TmpVelZ[dstIdx] = 0f;
                        TmpPressure[dstIdx] = 0f;
                    }
                    else
                    {
                        int srcIdx = srcRow + srcX;
                        TmpDensR[dstIdx] = DensR[srcIdx];
                        TmpDensG[dstIdx] = DensG[srcIdx];
                        TmpDensB[dstIdx] = DensB[srcIdx];
                        TmpDensA[dstIdx] = DensA[srcIdx];
                        TmpVelX[dstIdx] = VelX[srcIdx];
                        TmpVelZ[dstIdx] = VelZ[srcIdx];
                        TmpPressure[dstIdx] = Pressure[srcIdx];
                    }
                }
            }

            Array.Copy(TmpDensR, DensR, CellCount);
            Array.Copy(TmpDensG, DensG, CellCount);
            Array.Copy(TmpDensB, DensB, CellCount);
            Array.Copy(TmpDensA, DensA, CellCount);
            Array.Copy(TmpVelX, VelX, CellCount);
            Array.Copy(TmpVelZ, VelZ, CellCount);
            Array.Copy(TmpPressure, Pressure, CellCount);
            simOriginX = targetOx;
            simOriginZ = targetOz;
        }

        private static void DrainAndApplyInputs(int mapId, float simTime)
        {
            int sCount, wCount, bCount;

            AcquireQueueSpin();
            sCount = splatCount;
            for (int i = 0; i < sCount; i++)
            {
                WorkerSplats[i] = SplatRing[(splatHead + i) % MaxSplatQueue];
            }
            splatHead = 0;
            splatCount = 0;

            wCount = wakeCount;
            for (int i = 0; i < wCount; i++)
            {
                WorkerWakes[i] = WakeRing[(wakeHead + i) % MaxWakeQueue];
            }
            wakeHead = 0;
            wakeCount = 0;

            bCount = blastCount;
            for (int i = 0; i < bCount; i++)
            {
                WorkerBlasts[i] = BlastRing[(blastHead + i) % MaxBlastQueue];
            }
            blastHead = 0;
            blastCount = 0;
            ReleaseQueueSpin();

            // 1. Apply smoke splats
            for (int i = 0; i < sCount; i++)
            {
                ref readonly SplatCmd cmd = ref WorkerSplats[i];
                if (cmd.MapId != mapId) continue;

                float cx = cmd.Pos.x - simOriginX;
                float cz = cmd.Pos.y - simOriginZ;
                float r = cmd.Radius;
                float rSq = r * r;

                int minX = Math.Max(1, (int)MathF.Floor(cx - r));
                int maxX = Math.Min(GridSize - 2, (int)MathF.Ceiling(cx + r));
                int minZ = Math.Max(1, (int)MathF.Floor(cz - r));
                int maxZ = Math.Min(GridSize - 2, (int)MathF.Ceiling(cz + r));

                for (int z = minZ; z <= maxZ; z++)
                {
                    float dz = (z + 0.5f) - cz;
                    int row = z * GridSize;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int idx = row + x;
                        if (SolidMask[idx] != 0) continue;

                        float dx = (x + 0.5f) - cx;
                        float dSq = dx * dx + dz * dz;
                        if (dSq >= rSq) continue;

                        float fall = 1f - dSq / rSq;
                        float w = fall * fall;
                        float add = cmd.Density * w;

                        if (cmd.HighLayer || cmd.Channel == 3)
                        {
                            DensA[idx] = MathF.Min(2.5f, DensA[idx] + add);
                        }
                        else if (cmd.Channel == 0)
                        {
                            DensR[idx] = MathF.Min(2.5f, DensR[idx] + add);
                        }
                        else if (cmd.Channel == 1)
                        {
                            DensG[idx] = MathF.Min(2.5f, DensG[idx] + add);
                        }
                        else
                        {
                            DensB[idx] = MathF.Min(2.5f, DensB[idx] + add);
                        }

                        VelX[idx] = Math.Clamp(VelX[idx] + cmd.Vel.x * w * 0.95f, -MaxVelocity, MaxVelocity);
                        VelZ[idx] = Math.Clamp(VelZ[idx] + cmd.Vel.y * w * 0.95f, -MaxVelocity, MaxVelocity);
                    }
                }
            }

            // 2. Apply moving body wakes (hull bow parting + opposite-sign Kármán side vorticity)
            for (int i = 0; i < wCount; i++)
            {
                ref readonly WakeCmd w = ref WorkerWakes[i];
                if (w.MapId != mapId) continue;

                float spd = MathF.Sqrt(w.Vel.x * w.Vel.x + w.Vel.y * w.Vel.y);
                if (spd < 0.35f) continue;

                float rad = w.HeadingDeg * (MathF.PI / 180f);
                float fx = MathF.Sin(rad);
                float fz = MathF.Cos(rad);
                float rx = MathF.Cos(rad);
                float rz = -MathF.Sin(rad);

                float moveSign = (w.Vel.x * fx + w.Vel.y * fz) >= -0.05f ? 1f : -1f;
                float tx = fx * moveSign;
                float tz = fz * moveSign;

                float envW = w.HalfWidth + 2.2f;
                float envL = w.HalfLength + 3.0f;
                float boundR = MathF.Sqrt(envW * envW + envL * envL);

                float cx = w.Pos.x - simOriginX;
                float cz = w.Pos.y - simOriginZ;
                int minX = Math.Max(1, (int)MathF.Floor(cx - boundR));
                int maxX = Math.Min(GridSize - 2, (int)MathF.Ceiling(cx + boundR));
                int minZ = Math.Max(1, (int)MathF.Floor(cz - boundR));
                int maxZ = Math.Min(GridSize - 2, (int)MathF.Ceiling(cz + boundR));

                float pushMag = Math.Clamp(spd * 1.35f, 1.0f, 10.5f);

                for (int z = minZ; z <= maxZ; z++)
                {
                    float relZ = (z + 0.5f) - cz;
                    int row = z * GridSize;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int idx = row + x;
                        if (SolidMask[idx] != 0) continue;

                        float relX = (x + 0.5f) - cx;
                        float lx = relX * rx + relZ * rz;
                        float lz = relX * tx + relZ * tz;
                        float absLx = MathF.Abs(lx);

                        if (absLx > envW || lz > envL || lz < -envL) continue;

                        float sideSign = absLx > 0.08f ? (lx >= 0f ? 1f : -1f) : (((x + z) & 1) == 0 ? 1f : -1f);

                        // Bow & hull displacement parting
                        if (lz > -w.HalfLength * 0.7f && lz < w.HalfLength + 1.5f && absLx < w.HalfWidth + 1.5f)
                        {
                            float latF = 1f - absLx / (w.HalfWidth + 1.5f);
                            float lonF = lz > 0f
                                ? Math.Clamp(1f - MathF.Max(0f, lz - w.HalfLength * 0.35f) / (w.HalfLength * 0.65f + 1.5f), 0f, 1f)
                                : Math.Clamp(1f + lz / (w.HalfLength * 0.7f), 0f, 1f);
                            float f = latF * lonF;
                            if (f > 0.01f)
                            {
                                float bowBoost = lz > w.HalfLength * 0.25f ? 1.45f : 0.95f;
                                float latVel = sideSign * pushMag * bowBoost * f;
                                float fwdVel = pushMag * 0.35f * f;
                                VelX[idx] = Math.Clamp(VelX[idx] + rx * latVel + tx * fwdVel, -MaxVelocity, MaxVelocity);
                                VelZ[idx] = Math.Clamp(VelZ[idx] + rz * latVel + tz * fwdVel, -MaxVelocity, MaxVelocity);

                                // Displace smoke right inside solid hull core outward
                                if (absLx < w.HalfWidth * 0.75f && MathF.Abs(lz) < w.HalfLength * 0.75f)
                                {
                                    float keep = 1f - 0.38f * f;
                                    DensR[idx] *= keep;
                                    DensG[idx] *= keep;
                                    DensB[idx] *= keep;
                                }
                            }
                        }

                        // Opposite-sign Kármán vortex shedding along flanks & wake
                        if (absLx > w.HalfWidth * 0.30f && absLx < envW && lz < w.HalfLength * 0.55f)
                        {
                            float flankDist = MathF.Abs(absLx - (w.HalfWidth + 0.55f));
                            float flankW = Math.Clamp(1f - flankDist / 1.65f, 0f, 1f);
                            float wakeT = Math.Clamp((w.HalfLength * 0.55f - lz) / (envL + w.HalfLength * 0.55f), 0f, 1f);
                            float wakeEnv = MathF.Sin(wakeT * MathF.PI);
                            float shedding = MathF.Sin(simTime * 7.8f - lz * 1.45f + (sideSign > 0f ? 0f : MathF.PI));

                            float swirlAmp = pushMag * 0.88f * flankW * (0.45f + 0.55f * wakeEnv);
                            // Tangential shear + alternating Kármán cross-flow
                            float tangAlong = -sideSign * swirlAmp * (0.55f + 0.45f * shedding);
                            float crossWake = sideSign * swirlAmp * 0.65f * shedding;
                            float wakeDrag = pushMag * 0.42f * flankW * wakeEnv;

                            VelX[idx] = Math.Clamp(VelX[idx] + tx * (tangAlong + wakeDrag) + rx * crossWake, -MaxVelocity, MaxVelocity);
                            VelZ[idx] = Math.Clamp(VelZ[idx] + tz * (tangAlong + wakeDrag) + rz * crossWake, -MaxVelocity, MaxVelocity);
                        }
                    }
                }
            }

            // 3. Apply radial blasts (outward shock velocity + clear inner core into expanding ring)
            for (int i = 0; i < bCount; i++)
            {
                ref readonly BlastCmd b = ref WorkerBlasts[i];
                if (b.MapId != mapId) continue;

                float cx = b.Pos.x - simOriginX;
                float cz = b.Pos.y - simOriginZ;
                float r = b.Radius;
                float innerR = r * 0.48f;
                float ringInner = r * 0.45f;
                float ringOuter = r * 0.92f;

                int minX = Math.Max(1, (int)MathF.Floor(cx - r));
                int maxX = Math.Min(GridSize - 2, (int)MathF.Ceiling(cx + r));
                int minZ = Math.Max(1, (int)MathF.Floor(cz - r));
                int maxZ = Math.Min(GridSize - 2, (int)MathF.Ceiling(cz + r));

                // Measure cleared core mass so we can throw a proportional ring outward
                float clearedR = 0f, clearedG = 0f, clearedB = 0f;
                int ringCells = 0;

                for (int z = minZ; z <= maxZ; z++)
                {
                    float dz = (z + 0.5f) - cz;
                    int row = z * GridSize;
                    for (int x = minX; x <= maxX; x++)
                    {
                        int idx = row + x;
                        if (SolidMask[idx] != 0) continue;

                        float dx = (x + 0.5f) - cx;
                        float dSq = dx * dx + dz * dz;
                        if (dSq >= r * r) continue;

                        float dist = MathF.Sqrt(dSq);
                        float fall = 1f - dist / r;
                        if (dist > 0.06f)
                        {
                            float inv = 1f / dist;
                            float nx = dx * inv;
                            float nz = dz * inv;
                            float impulse = b.Strength * fall * (0.70f + 0.50f * MathF.Sin(fall * MathF.PI));
                            // Subtle azimuthal shear makes expanding blast rings curl into eddies
                            float swirl = (((x ^ z) & 1) == 0 ? 1f : -1f) * impulse * 0.16f;
                            VelX[idx] = Math.Clamp(VelX[idx] + nx * impulse - nz * swirl, -MaxVelocity, MaxVelocity);
                            VelZ[idx] = Math.Clamp(VelZ[idx] + nz * impulse + nx * swirl, -MaxVelocity, MaxVelocity);
                        }

                        if (dist < innerR)
                        {
                            float keep = Mathf.Lerp(0.10f, 0.82f, dist / innerR);
                            float take = 1f - keep;
                            clearedR += DensR[idx] * take;
                            clearedG += DensG[idx] * take;
                            clearedB += DensB[idx] * take;
                            DensR[idx] *= keep;
                            DensG[idx] *= keep;
                            DensB[idx] *= keep;
                        }
                        else if (dist >= ringInner && dist <= ringOuter)
                        {
                            ringCells++;
                        }
                    }
                }

                if (ringCells > 0 && (clearedR + clearedG + clearedB) > 0.01f)
                {
                    float addR = (clearedR / ringCells) * 0.85f;
                    float addG = (clearedG / ringCells) * 0.85f;
                    float addB = (clearedB / ringCells) * 0.85f;
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        float dz = (z + 0.5f) - cz;
                        int row = z * GridSize;
                        for (int x = minX; x <= maxX; x++)
                        {
                            int idx = row + x;
                            if (SolidMask[idx] != 0) continue;
                            float dx = (x + 0.5f) - cx;
                            float dist = MathF.Sqrt(dx * dx + dz * dz);
                            if (dist >= ringInner && dist <= ringOuter)
                            {
                                DensR[idx] = MathF.Min(2.5f, DensR[idx] + addR);
                                DensG[idx] = MathF.Min(2.5f, DensG[idx] + addG);
                                DensB[idx] = MathF.Min(2.5f, DensB[idx] + addB);
                            }
                        }
                    }
                }
            }
        }

        // ==================== BACKEND 1: GPU GEMS CH.38 NAVIER-STOKES STABLE FLUIDS ====================

        private static void StepNavierStokesFluid(float dt, in WeatherAtmosphere atmo)
        {
            float windX = atmo.WindVel.x;
            float windZ = atmo.WindVel.y;
            float windCoupling = 2.6f * dt;

            // 1) Apply ambient wind forces (damped indoors by roofMask) + enforce solid boundaries
            for (int z = 0; z < GridSize; z++)
            {
                int row = z * GridSize;
                for (int x = 0; x < GridSize; x++)
                {
                    int idx = row + x;
                    if (SolidMask[idx] != 0 || x == 0 || x == GridSize - 1 || z == 0 || z == GridSize - 1)
                    {
                        VelX[idx] = 0f;
                        VelZ[idx] = 0f;
                        continue;
                    }

                    byte roof = RoofMask[idx];
                    float skyOpen = roof == 0 ? 1.0f : (roof == 1 ? 0.18f : 0.04f);
                    float targetVx = windX * skyOpen;
                    float targetVz = windZ * skyOpen;

                    float vx = VelX[idx] + (targetVx - VelX[idx]) * MathF.Min(0.45f, windCoupling * skyOpen);
                    float vz = VelZ[idx] + (targetVz - VelZ[idx]) * MathF.Min(0.45f, windCoupling * skyOpen);

                    // Thermal buoyancy: dense hot smoke drifts slightly more dynamically
                    float heat = MathF.Min(1f, DensR[idx] * 0.45f + DensB[idx] * 0.35f);
                    vz += heat * 0.22f * dt;

                    VelX[idx] = Math.Clamp(vx, -MaxVelocity, MaxVelocity);
                    VelZ[idx] = Math.Clamp(vz, -MaxVelocity, MaxVelocity);
                }
            }

            // 2) Compute scalar curl (vorticity)
            for (int z = 1; z < GridSize - 1; z++)
            {
                int row = z * GridSize;
                for (int x = 1; x < GridSize - 1; x++)
                {
                    int idx = row + x;
                    if (SolidMask[idx] != 0)
                    {
                        Curl[idx] = 0f;
                        continue;
                    }
                    float dvzDx = 0.5f * (VelZ[idx + 1] - VelZ[idx - 1]);
                    float dvxDz = 0.5f * (VelX[idx + GridSize] - VelX[idx - GridSize]);
                    Curl[idx] = dvzDx - dvxDz;
                }
            }

            // 3) Vorticity confinement (eps * (N x omega)) to keep swirling eddies alive
            const float vorticityEps = 3.1f;
            float vortStep = vorticityEps * dt;
            for (int z = 2; z < GridSize - 2; z++)
            {
                int row = z * GridSize;
                for (int x = 2; x < GridSize - 2; x++)
                {
                    int idx = row + x;
                    if (SolidMask[idx] != 0) continue;

                    float etaX = 0.5f * (MathF.Abs(Curl[idx + 1]) - MathF.Abs(Curl[idx - 1]));
                    float etaZ = 0.5f * (MathF.Abs(Curl[idx + GridSize]) - MathF.Abs(Curl[idx - GridSize]));
                    float mag = MathF.Sqrt(etaX * etaX + etaZ * etaZ);
                    if (mag > 1e-4f)
                    {
                        float inv = 1f / mag;
                        float nx = etaX * inv;
                        float nz = etaZ * inv;
                        float w = Curl[idx];
                        VelX[idx] = Math.Clamp(VelX[idx] + nz * w * vortStep, -MaxVelocity, MaxVelocity);
                        VelZ[idx] = Math.Clamp(VelZ[idx] - nx * w * vortStep, -MaxVelocity, MaxVelocity);
                    }
                }
            }

            // 4) Compute divergence with solid-wall no-penetration boundary
            for (int z = 1; z < GridSize - 1; z++)
            {
                int row = z * GridSize;
                for (int x = 1; x < GridSize - 1; x++)
                {
                    int idx = row + x;
                    if (SolidMask[idx] != 0)
                    {
                        Div[idx] = 0f;
                        Pressure[idx] = 0f;
                        continue;
                    }

                    float vR = SolidMask[idx + 1] == 0 ? VelX[idx + 1] : 0f;
                    float vL = SolidMask[idx - 1] == 0 ? VelX[idx - 1] : 0f;
                    float vU = SolidMask[idx + GridSize] == 0 ? VelZ[idx + GridSize] : 0f;
                    float vD = SolidMask[idx - GridSize] == 0 ? VelZ[idx - GridSize] : 0f;

                    Div[idx] = -0.5f * ((vR - vL) + (vU - vD));
                    Pressure[idx] *= 0.65f; // Warm-start pressure from previous step
                }
            }

            // 5) 6 Jacobi pressure iterations (Neumann wall boundaries -> flow curves around walls & through doors!)
            for (int iter = 0; iter < 6; iter++)
            {
                for (int z = 1; z < GridSize - 1; z++)
                {
                    int row = z * GridSize;
                    for (int x = 1; x < GridSize - 1; x++)
                    {
                        int idx = row + x;
                        if (SolidMask[idx] != 0)
                        {
                            TmpPressure[idx] = 0f;
                            continue;
                        }

                        float pC = Pressure[idx];
                        float pL = SolidMask[idx - 1] == 0 ? Pressure[idx - 1] : pC;
                        float pR = SolidMask[idx + 1] == 0 ? Pressure[idx + 1] : pC;
                        float pD = SolidMask[idx - GridSize] == 0 ? Pressure[idx - GridSize] : pC;
                        float pU = SolidMask[idx + GridSize] == 0 ? Pressure[idx + GridSize] : pC;

                        TmpPressure[idx] = (Div[idx] + pL + pR + pD + pU) * 0.25f;
                    }
                }
                Array.Copy(TmpPressure, Pressure, CellCount);
            }

            // 6) Subtract pressure gradient -> divergence-free incompressible velocity field
            for (int z = 1; z < GridSize - 1; z++)
            {
                int row = z * GridSize;
                for (int x = 1; x < GridSize - 1; x++)
                {
                    int idx = row + x;
                    if (SolidMask[idx] != 0)
                    {
                        VelX[idx] = 0f;
                        VelZ[idx] = 0f;
                        continue;
                    }

                    float pC = Pressure[idx];
                    float pL = SolidMask[idx - 1] == 0 ? Pressure[idx - 1] : pC;
                    float pR = SolidMask[idx + 1] == 0 ? Pressure[idx + 1] : pC;
                    float pD = SolidMask[idx - GridSize] == 0 ? Pressure[idx - GridSize] : pC;
                    float pU = SolidMask[idx + GridSize] == 0 ? Pressure[idx + GridSize] : pC;

                    VelX[idx] = Math.Clamp(VelX[idx] - 0.5f * (pR - pL), -MaxVelocity, MaxVelocity);
                    VelZ[idx] = Math.Clamp(VelZ[idx] - 0.5f * (pU - pD), -MaxVelocity, MaxVelocity);
                }
            }

            // 7) Semi-Lagrangian backtrace advection for velocity
            float velDamp = MathF.Exp(-dt * 0.52f);
            for (int z = 1; z < GridSize - 1; z++)
            {
                int row = z * GridSize;
                for (int x = 1; x < GridSize - 1; x++)
                {
                    int idx = row + x;
                    if (SolidMask[idx] != 0)
                    {
                        TmpVelX[idx] = 0f;
                        TmpVelZ[idx] = 0f;
                        continue;
                    }

                    float sx = Math.Clamp(x - VelX[idx] * dt, 0.5f, GridSize - 1.5f);
                    float sz = Math.Clamp(z - VelZ[idx] * dt, 0.5f, GridSize - 1.5f);
                    SampleBilinearVelocity(sx, sz, x, z, out float avx, out float avz);
                    TmpVelX[idx] = Math.Clamp(avx * velDamp, -MaxVelocity, MaxVelocity);
                    TmpVelZ[idx] = Math.Clamp(avz * velDamp, -MaxVelocity, MaxVelocity);
                }
            }
            Array.Copy(TmpVelX, VelX, CellCount);
            Array.Copy(TmpVelZ, VelZ, CellCount);

            // 8) Semi-Lagrangian backtrace advection for 4-channel smoke + roof-blocked lift + rain washout
            float upperWindX = windX * 0.90f;
            float upperWindZ = windZ * 0.90f;
            float outdoorRainMult = 1.0f + atmo.RainRate * 1.95f;

            float decaySootBase = MathF.Exp(-dt * 0.16f);
            float decayDustBase = MathF.Exp(-dt * 0.28f);
            float decaySteamBase = MathF.Exp(-dt * 0.22f);
            float decayHazeBase = MathF.Exp(-dt * 0.20f);
            float openLiftRate = 0.24f * dt;

            for (int z = 1; z < GridSize - 1; z++)
            {
                int row = z * GridSize;
                for (int x = 1; x < GridSize - 1; x++)
                {
                    int idx = row + x;
                    byte roof = RoofMask[idx];

                    // Overhead haze (channel A) glides above low walls with upper-air wind
                    float hx = Math.Clamp(x - (upperWindX + VelX[idx] * 0.28f) * dt, 0.5f, GridSize - 1.5f);
                    float hz = Math.Clamp(z - (upperWindZ + VelZ[idx] * 0.28f) * dt, 0.5f, GridSize - 1.5f);
                    float advA = SampleBilinearUnmasked(DensA, hx, hz);

                    if (SolidMask[idx] != 0)
                    {
                        TmpDensR[idx] = 0f;
                        TmpDensG[idx] = 0f;
                        TmpDensB[idx] = 0f;
                        TmpDensA[idx] = advA * decayHazeBase;
                        continue;
                    }

                    float sx = Math.Clamp(x - VelX[idx] * dt, 0.5f, GridSize - 1.5f);
                    float sz = Math.Clamp(z - VelZ[idx] * dt, 0.5f, GridSize - 1.5f);
                    SampleBilinearDensitiesSolidAware(sx, sz, idx, out float advR, out float advG, out float advB);

                    // Subtle isotropic neighbor diffusion; stronger lateral spread when trapped under a roof!
                    float diff = roof > 0 ? 0.085f : 0.032f;
                    advR = ApplyNeighborMixSolidAware(DensR, idx, advR, diff);
                    advG = ApplyNeighborMixSolidAware(DensG, idx, advG, diff);
                    advB = ApplyNeighborMixSolidAware(DensB, idx, advB, diff);

                    float rainDamp = roof == 0 ? outdoorRainMult : 1.0f;
                    float rOut = advR * (roof == 0 ? decaySootBase : MathF.Exp(-dt * 0.12f));
                    float gOut = advG * MathF.Pow(decayDustBase, rainDamp);
                    float bOut = advB * MathF.Pow(decaySteamBase, rainDamp);
                    float aOut = advA * MathF.Pow(decayHazeBase, rainDamp);

                    // Open sky allows hot soot/steam buoyancy lift into overhead haze; roofs trap it indoors
                    if (roof == 0)
                    {
                        float liftR = rOut * openLiftRate;
                        float liftB = bOut * openLiftRate;
                        rOut -= liftR;
                        bOut -= liftB;
                        aOut = MathF.Min(2.5f, aOut + (liftR + liftB) * 0.72f);
                    }

                    TmpDensR[idx] = rOut > 0.0012f ? rOut : 0f;
                    TmpDensG[idx] = gOut > 0.0012f ? gOut : 0f;
                    TmpDensB[idx] = bOut > 0.0012f ? bOut : 0f;
                    TmpDensA[idx] = aOut > 0.0012f ? aOut : 0f;
                }
            }

            Array.Copy(TmpDensR, DensR, CellCount);
            Array.Copy(TmpDensG, DensG, CellCount);
            Array.Copy(TmpDensB, DensB, CellCount);
            Array.Copy(TmpDensA, DensA, CellCount);
        }

        // ==================== BACKEND 2: MORE SHADER VISUALS OPTICAL GAS FIELD ====================

        private static void StepGasFieldOptical(float dt, in WeatherAtmosphere atmo)
        {
            float windX = atmo.WindVel.x;
            float windZ = atmo.WindVel.y;
            float outdoorRainMult = 1.0f + atmo.RainRate * 1.95f;
            float velDecay = MathF.Exp(-dt * 2.2f);
            float decayR = MathF.Exp(-dt * 0.16f);
            float decayG = MathF.Exp(-dt * 0.28f);
            float decayB = MathF.Exp(-dt * 0.22f);
            float decayA = MathF.Exp(-dt * 0.20f);
            float openLift = 0.22f * dt;

            // Update damped local velocity field (wind + wake/blast decay)
            for (int z = 0; z < GridSize; z++)
            {
                int row = z * GridSize;
                for (int x = 0; x < GridSize; x++)
                {
                    int idx = row + x;
                    if (SolidMask[idx] != 0)
                    {
                        VelX[idx] = 0f;
                        VelZ[idx] = 0f;
                        continue;
                    }
                    float skyOpen = RoofMask[idx] == 0 ? 1.0f : (RoofMask[idx] == 1 ? 0.20f : 0.05f);
                    VelX[idx] = Math.Clamp(VelX[idx] * velDecay + windX * skyOpen * (1f - velDecay), -MaxVelocity, MaxVelocity);
                    VelZ[idx] = Math.Clamp(VelZ[idx] * velDecay + windZ * skyOpen * (1f - velDecay), -MaxVelocity, MaxVelocity);
                }
            }

            for (int z = 1; z < GridSize - 1; z++)
            {
                int row = z * GridSize;
                for (int x = 1; x < GridSize - 1; x++)
                {
                    int idx = row + x;
                    byte roof = RoofMask[idx];

                    float hx = Math.Clamp(x - windX * dt, 0.5f, GridSize - 1.5f);
                    float hz = Math.Clamp(z - windZ * dt, 0.5f, GridSize - 1.5f);
                    float advA = SampleBilinearUnmasked(DensA, hx, hz);

                    if (SolidMask[idx] != 0)
                    {
                        TmpDensR[idx] = 0f;
                        TmpDensG[idx] = 0f;
                        TmpDensB[idx] = 0f;
                        TmpDensA[idx] = advA * decayA;
                        continue;
                    }

                    float sx = Math.Clamp(x - VelX[idx] * dt, 0.5f, GridSize - 1.5f);
                    float sz = Math.Clamp(z - VelZ[idx] * dt, 0.5f, GridSize - 1.5f);
                    SampleBilinearDensitiesSolidAware(sx, sz, idx, out float advR, out float advG, out float advB);

                    // Roof blocks buoyancy -> stronger lateral diffusion indoors/under caves
                    float diff = roof > 0 ? 0.14f : 0.065f;
                    advR = ApplyNeighborMixSolidAware(DensR, idx, advR, diff);
                    advG = ApplyNeighborMixSolidAware(DensG, idx, advG, diff);
                    advB = ApplyNeighborMixSolidAware(DensB, idx, advB, diff);

                    float rainDamp = roof == 0 ? outdoorRainMult : 1.0f;
                    float rOut = advR * decayR;
                    float gOut = advG * MathF.Pow(decayG, rainDamp);
                    float bOut = advB * MathF.Pow(decayB, rainDamp);
                    float aOut = advA * MathF.Pow(decayA, rainDamp);

                    if (roof == 0)
                    {
                        float liftR = rOut * openLift;
                        float liftB = bOut * openLift;
                        rOut -= liftR;
                        bOut -= liftB;
                        aOut = MathF.Min(2.5f, aOut + (liftR + liftB) * 0.75f);
                    }

                    TmpDensR[idx] = rOut > 0.0012f ? rOut : 0f;
                    TmpDensG[idx] = gOut > 0.0012f ? gOut : 0f;
                    TmpDensB[idx] = bOut > 0.0012f ? bOut : 0f;
                    TmpDensA[idx] = aOut > 0.0012f ? aOut : 0f;
                }
            }

            Array.Copy(TmpDensR, DensR, CellCount);
            Array.Copy(TmpDensG, DensG, CellCount);
            Array.Copy(TmpDensB, DensB, CellCount);
            Array.Copy(TmpDensA, DensA, CellCount);
        }

        // ==================== TEXTURE BAKING & SAMPLING HELPERS ====================

        private static bool BakeStagingTextures(bool isNavierStokes)
        {
            bool anyActive = false;
            float invMaxV = 0.5f / MaxVelocity;
            float invMaxC = 0.5f / MaxCurlEncode;

            for (int z = 0; z < GridSize; z++)
            {
                int rowBase = z * GridSize;
                // UnityStubs.Texture2D.SetPixels32 calls ReverseRows before Vulkan upload;
                // pre-flip Z here so GPU uv.y aligns 1:1 with world Z (+Z North = uv.y 1).
                int flippedRowBase = (GridSize - 1 - z) * GridSize;
                for (int x = 0; x < GridSize; x++)
                {
                    int i = rowBase + x;
                    int dstIdx = flippedRowBase + x;

                    float r = DensR[i];
                    float g = DensG[i];
                    float b = DensB[i];
                    float a = DensA[i];

                    // In optical gasfield mode, subtly sample vanilla GasGrid BlindSmoke so vanilla clouds blend into the field
                    if (!isNavierStokes && WorkerVanillaSmoke[i] > 0)
                    {
                        float vSmoke = (WorkerVanillaSmoke[i] / 255f) * 0.30f;
                        if (vSmoke > b) b = vSmoke;
                    }

                    if (r > 0.003f || g > 0.003f || b > 0.003f || a > 0.003f)
                    {
                        anyActive = true;
                    }

                    byte rb = (byte)Math.Clamp((int)(r * 255f), 0, 255);
                    byte gb = (byte)Math.Clamp((int)(g * 255f), 0, 255);
                    byte bb = (byte)Math.Clamp((int)(b * 255f), 0, 255);
                    byte ab = (byte)Math.Clamp((int)(a * 255f), 0, 255);
                    StagingColorPixels[dstIdx] = new Color32(rb, gb, bb, ab);

                    float vxNorm = Math.Clamp(VelX[i] * invMaxV + 0.5f, 0f, 1f);
                    float vzNorm = Math.Clamp(VelZ[i] * invMaxV + 0.5f, 0f, 1f);
                    float curlNorm = isNavierStokes ? Math.Clamp(Curl[i] * invMaxC + 0.5f, 0f, 1f) : 0.5f;
                    StagingFlowPixels[dstIdx] = new Color32(
                        (byte)(vxNorm * 255f),
                        (byte)(vzNorm * 255f),
                        (byte)(curlNorm * 255f),
                        255);
                }
            }

            return anyActive;
        }

        private static void SampleBilinearVelocity(float fx, float fz, int fallbackX, int fallbackZ, out float outVx, out float outVz)
        {
            int x0 = (int)fx;
            int z0 = (int)fz;
            float tx = fx - x0;
            float tz = fz - z0;
            int x1 = Math.Min(x0 + 1, GridSize - 1);
            int z1 = Math.Min(z0 + 1, GridSize - 1);

            int i00 = z0 * GridSize + x0;
            int i10 = z0 * GridSize + x1;
            int i01 = z1 * GridSize + x0;
            int i11 = z1 * GridSize + x1;

            int fallbackIdx = fallbackZ * GridSize + fallbackX;
            float w00 = SolidMask[i00] == 0 ? (1f - tx) * (1f - tz) : 0f;
            float w10 = SolidMask[i10] == 0 ? tx * (1f - tz) : 0f;
            float w01 = SolidMask[i01] == 0 ? (1f - tx) * tz : 0f;
            float w11 = SolidMask[i11] == 0 ? tx * tz : 0f;
            float wSum = w00 + w10 + w01 + w11;

            if (wSum < 1e-4f)
            {
                outVx = VelX[fallbackIdx];
                outVz = VelZ[fallbackIdx];
                return;
            }

            float inv = 1f / wSum;
            outVx = (VelX[i00] * w00 + VelX[i10] * w10 + VelX[i01] * w01 + VelX[i11] * w11) * inv;
            outVz = (VelZ[i00] * w00 + VelZ[i10] * w10 + VelZ[i01] * w01 + VelZ[i11] * w11) * inv;
        }

        private static void SampleBilinearDensitiesSolidAware(float fx, float fz, int fallbackIdx, out float outR, out float outG, out float outB)
        {
            int x0 = (int)fx;
            int z0 = (int)fz;
            float tx = fx - x0;
            float tz = fz - z0;
            int x1 = Math.Min(x0 + 1, GridSize - 1);
            int z1 = Math.Min(z0 + 1, GridSize - 1);

            int i00 = z0 * GridSize + x0;
            int i10 = z0 * GridSize + x1;
            int i01 = z1 * GridSize + x0;
            int i11 = z1 * GridSize + x1;

            float w00 = SolidMask[i00] == 0 ? (1f - tx) * (1f - tz) : 0f;
            float w10 = SolidMask[i10] == 0 ? tx * (1f - tz) : 0f;
            float w01 = SolidMask[i01] == 0 ? (1f - tx) * tz : 0f;
            float w11 = SolidMask[i11] == 0 ? tx * tz : 0f;
            float wSum = w00 + w10 + w01 + w11;

            if (wSum < 1e-4f)
            {
                outR = DensR[fallbackIdx];
                outG = DensG[fallbackIdx];
                outB = DensB[fallbackIdx];
                return;
            }

            float inv = 1f / wSum;
            outR = (DensR[i00] * w00 + DensR[i10] * w10 + DensR[i01] * w01 + DensR[i11] * w11) * inv;
            outG = (DensG[i00] * w00 + DensG[i10] * w10 + DensG[i01] * w01 + DensG[i11] * w11) * inv;
            outB = (DensB[i00] * w00 + DensB[i10] * w10 + DensB[i01] * w01 + DensB[i11] * w11) * inv;
        }

        private static float SampleBilinearUnmasked(float[] field, float fx, float fz)
        {
            int x0 = (int)fx;
            int z0 = (int)fz;
            float tx = fx - x0;
            float tz = fz - z0;
            int x1 = Math.Min(x0 + 1, GridSize - 1);
            int z1 = Math.Min(z0 + 1, GridSize - 1);

            int i00 = z0 * GridSize + x0;
            int i10 = z0 * GridSize + x1;
            int i01 = z1 * GridSize + x0;
            int i11 = z1 * GridSize + x1;

            float top = field[i00] * (1f - tx) + field[i10] * tx;
            float bot = field[i01] * (1f - tx) + field[i11] * tx;
            return top * (1f - tz) + bot * tz;
        }

        private static float ApplyNeighborMixSolidAware(float[] field, int idx, float centerVal, float mixFactor)
        {
            float sum = 0f;
            int count = 0;
            if (SolidMask[idx - 1] == 0) { sum += field[idx - 1]; count++; }
            if (SolidMask[idx + 1] == 0) { sum += field[idx + 1]; count++; }
            if (SolidMask[idx - GridSize] == 0) { sum += field[idx - GridSize]; count++; }
            if (SolidMask[idx + GridSize] == 0) { sum += field[idx + GridSize]; count++; }

            if (count == 0) return centerVal;
            float avg = sum / count;
            return centerVal + (avg - centerVal) * mixFactor;
        }

        private static void AcquireQueueSpin()
        {
            SpinWait sw = default;
            while (Interlocked.CompareExchange(ref queueSpin, 1, 0) != 0)
            {
                sw.SpinOnce();
            }
        }

        private static void ReleaseQueueSpin()
        {
            Volatile.Write(ref queueSpin, 0);
        }

        private static void WaitWorkerIdle()
        {
            SpinWait sw = default;
            while (Volatile.Read(ref workerState) == 1)
            {
                sw.SpinOnce();
            }
        }
    }
}
