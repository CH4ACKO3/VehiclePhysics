using System;
using System.IO;
using System.Runtime.InteropServices;
using RimWorld;
using UnityEngine;
using Verse;

namespace CH4AcKO3.ImmersionCore.Audio.Backends
{
    /// <summary>
    /// Valve Steam Audio v4.8.1 (<c>phonon.dll</c>) acoustic backend using dynamic <see cref="NativeLibrary"/> P/Invoke.
    /// Builds a sliding 52x52 3D wall/roof static mesh around the active probe for volumetric ray occlusion,
    /// 3-band transmission filtering, and throttled parametric reflections, rendered via Waylith MiniAudio.
    /// </summary>
    public sealed class SteamAudioBackend : IAcousticBackend
    {
        private const uint SteamAudioVersion481 = (4u << 16) | (8u << 8) | 1u;

        private const int WindowSize = 52;
        private const int WindowHalf = WindowSize / 2;
        private const int RebuildMoveThresholdCells = 12;
        private const float WallHeightMeters = 3.6f;

        private const int MaxVertices = 4096;
        private const int MaxTriangles = 6144;
        private const int CacheSize = 64;

        private const byte MatNone = 0;
        private const byte MatStone = 1;
        private const byte MatWall = 2;
        private const byte MatDoor = 3;
        private const byte MatThinRoof = 4;
        private const byte MatGround = 5;

        private const int IplStatusSuccess = 0;
        private const int IplFalse = 0;
        private const int IplTrue = 1;
        private const int IplSimdLevelAvx2 = 3;
        private const int IplSceneTypeDefault = 0;
        private const int IplReflectionTypeParametric = 1;
        private const int IplOcclusionTypeVolumetric = 1;
        private const int IplDistanceAttenuationDefault = 0;
        private const int IplAirAbsorptionDefault = 0;

        private const int IplSimFlagDirect = 1 << 0;
        private const int IplSimFlagReflections = 1 << 1;

        private const int IplDirectFlagOcclusion = 1 << 3;
        private const int IplDirectFlagTransmission = 1 << 4;

        #region Native C ABI Structs (Steam Audio v4.8.1)

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLContextSettings
        {
            public uint Version;
            public IntPtr LogCallback;
            public IntPtr AllocateCallback;
            public IntPtr FreeCallback;
            public int SimdLevel;
            public int Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLVector3
        {
            public float X;
            public float Y;
            public float Z;

            public IPLVector3(float x, float y, float z)
            {
                X = x;
                Y = y;
                Z = z;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLSphere
        {
            public IPLVector3 Center;
            public float Radius;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLCoordinateSpace3
        {
            public IPLVector3 Right;
            public IPLVector3 Up;
            public IPLVector3 Ahead;
            public IPLVector3 Origin;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLTriangle
        {
            public int I0;
            public int I1;
            public int I2;

            public IPLTriangle(int i0, int i1, int i2)
            {
                I0 = i0;
                I1 = i1;
                I2 = i2;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLMaterial
        {
            public float Absorption0;
            public float Absorption1;
            public float Absorption2;
            public float Scattering;
            public float Transmission0;
            public float Transmission1;
            public float Transmission2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLSceneSettings
        {
            public int Type;
            public IntPtr ClosestHitCallback;
            public IntPtr AnyHitCallback;
            public IntPtr BatchedClosestHitCallback;
            public IntPtr BatchedAnyHitCallback;
            public IntPtr UserData;
            public IntPtr EmbreeDevice;
            public IntPtr RadeonRaysDevice;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLStaticMeshSettings
        {
            public int NumVertices;
            public int NumTriangles;
            public int NumMaterials;
            public IntPtr Vertices;
            public IntPtr Triangles;
            public IntPtr MaterialIndices;
            public IntPtr Materials;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLDistanceAttenuationModel
        {
            public int Type;
            public float MinDistance;
            public IntPtr Callback;
            public IntPtr UserData;
            public int Dirty;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLAirAbsorptionModel
        {
            public int Type;
            public float Coefficient0;
            public float Coefficient1;
            public float Coefficient2;
            public IntPtr Callback;
            public IntPtr UserData;
            public int Dirty;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLDirectivity
        {
            public float DipoleWeight;
            public float DipolePower;
            public IntPtr Callback;
            public IntPtr UserData;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLBakedDataIdentifier
        {
            public int Type;
            public int Variation;
            public IPLSphere EndpointInfluence;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLSimulationSettings
        {
            public int Flags;
            public int SceneType;
            public int ReflectionType;
            public int MaxNumOcclusionSamples;
            public int MaxNumRays;
            public int NumDiffuseSamples;
            public float MaxDuration;
            public int MaxOrder;
            public int MaxNumSources;
            public int NumThreads;
            public int RayBatchSize;
            public int NumVisSamples;
            public int SamplingRate;
            public int FrameSize;
            public IntPtr OpenCLDevice;
            public IntPtr RadeonRaysDevice;
            public IntPtr TanDevice;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLSourceSettings
        {
            public int Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLSimulationInputs
        {
            public int Flags;
            public int DirectFlags;
            public IPLCoordinateSpace3 Source;
            public IPLDistanceAttenuationModel DistanceAttenuationModel;
            public IPLAirAbsorptionModel AirAbsorptionModel;
            public IPLDirectivity Directivity;
            public int OcclusionType;
            public float OcclusionRadius;
            public int NumOcclusionSamples;
            public float ReverbScale0;
            public float ReverbScale1;
            public float ReverbScale2;
            public float HybridReverbTransitionTime;
            public float HybridReverbOverlapPercent;
            public int Baked;
            public IPLBakedDataIdentifier BakedDataIdentifier;
            public IntPtr PathingProbes;
            public float VisRadius;
            public float VisThreshold;
            public float VisRange;
            public int PathingOrder;
            public int EnableValidation;
            public int FindAlternatePaths;
            public int NumTransmissionRays;
            public IntPtr DeviationModel;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLSimulationSharedInputs
        {
            public IPLCoordinateSpace3 Listener;
            public int NumRays;
            public int NumBounces;
            public float Duration;
            public int Order;
            public float IrradianceMinDistance;
            public IntPtr PathingVisCallback;
            public IntPtr PathingUserData;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLDirectEffectParams
        {
            public int Flags;
            public int TransmissionType;
            public float DistanceAttenuation;
            public float AirAbsorption0;
            public float AirAbsorption1;
            public float AirAbsorption2;
            public float Directivity;
            public float Occlusion;
            public float Transmission0;
            public float Transmission1;
            public float Transmission2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLReflectionEffectParams
        {
            public int Type;
            public IntPtr Ir;
            public float ReverbTimes0;
            public float ReverbTimes1;
            public float ReverbTimes2;
            public float Eq0;
            public float Eq1;
            public float Eq2;
            public int Delay;
            public int NumChannels;
            public int IrSize;
            public IntPtr TanDevice;
            public int TanSlot;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLPathEffectParams
        {
            public float EqCoeffs0;
            public float EqCoeffs1;
            public float EqCoeffs2;
            public IntPtr ShCoeffs;
            public int Order;
            public int Binaural;
            public IntPtr Hrtf;
            public IPLCoordinateSpace3 Listener;
            public int NormalizeEQ;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IPLSimulationOutputs
        {
            public IPLDirectEffectParams Direct;
            public IPLReflectionEffectParams Reflections;
            public IPLPathEffectParams Pathing;
        }

        #endregion

        #region Native Function Delegates

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnIplContextCreate(ref IPLContextSettings settings, out IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplContextRelease(ref IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnIplSceneCreate(IntPtr context, ref IPLSceneSettings settings, out IntPtr scene);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSceneRelease(ref IntPtr scene);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSceneCommit(IntPtr scene);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnIplStaticMeshCreate(IntPtr scene, ref IPLStaticMeshSettings settings, out IntPtr staticMesh);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplStaticMeshRelease(ref IntPtr staticMesh);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplStaticMeshAdd(IntPtr staticMesh, IntPtr scene);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplStaticMeshRemove(IntPtr staticMesh, IntPtr scene);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnIplSimulatorCreate(IntPtr context, ref IPLSimulationSettings settings, out IntPtr simulator);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSimulatorRelease(ref IntPtr simulator);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSimulatorSetScene(IntPtr simulator, IntPtr scene);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSimulatorCommit(IntPtr simulator);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSimulatorSetSharedInputs(IntPtr simulator, int flags, ref IPLSimulationSharedInputs sharedInputs);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSimulatorRunDirect(IntPtr simulator);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSimulatorRunReflections(IntPtr simulator);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int FnIplSourceCreate(IntPtr simulator, ref IPLSourceSettings settings, out IntPtr source);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSourceRelease(ref IntPtr source);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSourceAdd(IntPtr source, IntPtr simulator);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSourceRemove(IntPtr source, IntPtr simulator);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSourceSetInputs(IntPtr source, int flags, ref IPLSimulationInputs inputs);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FnIplSourceGetOutputs(IntPtr source, int flags, ref IPLSimulationOutputs outputs);

        #endregion

        private struct DirectCacheEntry
        {
            public int Frame;
            public int MapId;
            public int ProbeKey;
            public int SrcKey2x2;
            public int AerialBucket;
            public byte BlastFlag;
            public float OcclusionFactor;
            public float GainMult;
            public float LowPassHz;
        }

        private readonly object syncLock = new();

        private IntPtr libHandle;
        private IntPtr context;
        private IntPtr scene;
        private IntPtr staticMesh;
        private IntPtr simulator;
        private IntPtr directSource;
        private IntPtr reverbSource;

        private FnIplContextCreate iplContextCreate;
        private FnIplContextRelease iplContextRelease;
        private FnIplSceneCreate iplSceneCreate;
        private FnIplSceneRelease iplSceneRelease;
        private FnIplSceneCommit iplSceneCommit;
        private FnIplStaticMeshCreate iplStaticMeshCreate;
        private FnIplStaticMeshRelease iplStaticMeshRelease;
        private FnIplStaticMeshAdd iplStaticMeshAdd;
        private FnIplStaticMeshRemove iplStaticMeshRemove;
        private FnIplSimulatorCreate iplSimulatorCreate;
        private FnIplSimulatorRelease iplSimulatorRelease;
        private FnIplSimulatorSetScene iplSimulatorSetScene;
        private FnIplSimulatorCommit iplSimulatorCommit;
        private FnIplSimulatorSetSharedInputs iplSimulatorSetSharedInputs;
        private FnIplSimulatorRunDirect iplSimulatorRunDirect;
        private FnIplSimulatorRunReflections iplSimulatorRunReflections;
        private FnIplSourceCreate iplSourceCreate;
        private FnIplSourceRelease iplSourceRelease;
        private FnIplSourceAdd iplSourceAdd;
        private FnIplSourceRemove iplSourceRemove;
        private FnIplSourceSetInputs iplSourceSetInputs;
        private FnIplSourceGetOutputs iplSourceGetOutputs;

        private bool initAttempted;
        private bool nativeReady;
        private string lastFailureReason = "VehiclePhysics_NotInitialized";

        // Pre-allocated zero-GC geometry scratch buffers for the 52x52 sliding window.
        private readonly byte[] wallGrid = new byte[WindowSize * WindowSize];
        private readonly byte[] roofGrid = new byte[WindowSize * WindowSize];
        private readonly IPLVector3[] meshVertices = new IPLVector3[MaxVertices];
        private readonly IPLTriangle[] meshTriangles = new IPLTriangle[MaxTriangles];
        private readonly int[] meshMaterialIndices = new int[MaxTriangles];
        private readonly IPLMaterial[] meshMaterials = CreateMaterials();

        // Pre-allocated 64-entry per-frame direct occlusion & 3-band transmission cache.
        private readonly DirectCacheEntry[] directCache = new DirectCacheEntry[CacheSize];

        private int meshMapId = -1;
        private int meshCenterX = int.MinValue;
        private int meshCenterZ = int.MinValue;
        private int lastSharedFrame = -1;
        private int lastSharedMapId = -1;
        private Vector2 lastSharedPos;
        private float lastSharedHeight;

        private int reflectionFrameCounter;
        private AcousticEnvironmentKind cachedEnvironment = AcousticEnvironmentKind.OpenOutdoor;
        private float cachedReverbWet;
        private float cachedReverbDecaySec;
        private float cachedEchoDelayMs;
        private float cachedEchoWet;

        private IPLSimulationSharedInputs sharedInputs;
        private IPLSimulationInputs directInputs;
        private IPLSimulationInputs reverbInputs;
        private IPLSimulationOutputs directOutputs;
        private IPLSimulationOutputs reverbOutputs;

        public SteamAudioBackend()
        {
            ClearDirectCache();
        }

        public AcousticBackendKind Kind => AcousticBackendKind.SteamAudio;

        public string Id => "steam_audio";

        public string DisplayName => "Steam Audio";

        public string Description =>
            "VehiclePhysics_SteamHint";

        public bool IsAvailable => nativeReady && context != IntPtr.Zero && simulator != IntPtr.Zero;

        public string StatusSummary
        {
            get
            {
                if (!IsAvailable)
                {
                    return "VehiclePhysics_Unavailable|" + lastFailureReason;
                }
                return WaylithNativeAudioBridge.IsAvailable
                    ? "VehiclePhysics_PhononReady"
                    : "VehiclePhysics_GeometryReady";
            }
        }

        public void Initialize(string modRootDir)
        {
            lock (syncLock)
            {
                if (initAttempted)
                {
                    return;
                }
                initAttempted = true;

                try
                {
                    if (!TryLoadLibrary(modRootDir, out libHandle))
                    {
                        lastFailureReason = "VehiclePhysics_MissingDll";
                        nativeReady = false;
                        return;
                    }

                    if (!BindAllExports())
                    {
                        lastFailureReason = "VehiclePhysics_MissingSymbols";
                        ReleaseNativeObjectsLocked();
                        nativeReady = false;
                        return;
                    }

                    IPLContextSettings ctxSettings = new()
                    {
                        Version = SteamAudioVersion481,
                        LogCallback = IntPtr.Zero,
                        AllocateCallback = IntPtr.Zero,
                        FreeCallback = IntPtr.Zero,
                        SimdLevel = IplSimdLevelAvx2,
                        Flags = 0
                    };

                    if (iplContextCreate(ref ctxSettings, out context) != IplStatusSuccess || context == IntPtr.Zero)
                    {
                        lastFailureReason = "VehiclePhysics_CreateFailed|iplContextCreate";
                        ReleaseNativeObjectsLocked();
                        nativeReady = false;
                        return;
                    }

                    IPLSceneSettings sceneSettings = new()
                    {
                        Type = IplSceneTypeDefault
                    };

                    if (iplSceneCreate(context, ref sceneSettings, out scene) != IplStatusSuccess || scene == IntPtr.Zero)
                    {
                        lastFailureReason = "VehiclePhysics_CreateFailed|iplSceneCreate";
                        ReleaseNativeObjectsLocked();
                        nativeReady = false;
                        return;
                    }

                    IPLSimulationSettings simSettings = new()
                    {
                        Flags = IplSimFlagDirect | IplSimFlagReflections,
                        SceneType = IplSceneTypeDefault,
                        ReflectionType = IplReflectionTypeParametric,
                        MaxNumOcclusionSamples = 4,
                        MaxNumRays = 192,
                        NumDiffuseSamples = 16,
                        MaxDuration = 2.5f,
                        MaxOrder = 0,
                        MaxNumSources = 4,
                        NumThreads = 1,
                        RayBatchSize = 1,
                        NumVisSamples = 1,
                        SamplingRate = 48000,
                        FrameSize = 1024
                    };

                    if (iplSimulatorCreate(context, ref simSettings, out simulator) != IplStatusSuccess || simulator == IntPtr.Zero)
                    {
                        lastFailureReason = "VehiclePhysics_CreateFailed|iplSimulatorCreate";
                        ReleaseNativeObjectsLocked();
                        nativeReady = false;
                        return;
                    }

                    iplSimulatorSetScene(simulator, scene);

                    IPLSourceSettings directSrcSettings = new()
                    {
                        Flags = IplSimFlagDirect
                    };
                    if (iplSourceCreate(simulator, ref directSrcSettings, out directSource) != IplStatusSuccess || directSource == IntPtr.Zero)
                    {
                        lastFailureReason = "VehiclePhysics_CreateFailed|iplSourceCreate(direct)";
                        ReleaseNativeObjectsLocked();
                        nativeReady = false;
                        return;
                    }
                    iplSourceAdd(directSource, simulator);

                    IPLSourceSettings reverbSrcSettings = new()
                    {
                        Flags = IplSimFlagReflections
                    };
                    if (iplSourceCreate(simulator, ref reverbSrcSettings, out reverbSource) != IplStatusSuccess || reverbSource == IntPtr.Zero)
                    {
                        lastFailureReason = "VehiclePhysics_CreateFailed|iplSourceCreate(reflections)";
                        ReleaseNativeObjectsLocked();
                        nativeReady = false;
                        return;
                    }
                    iplSourceAdd(reverbSource, simulator);

                    InitializeInputTemplates();

                    iplSceneCommit(scene);
                    iplSimulatorCommit(simulator);

                    nativeReady = true;
                    lastFailureReason = string.Empty;
                }
                catch (Exception ex)
                {
                    lastFailureReason = ex.Message;
                    ReleaseNativeObjectsLocked();
                    nativeReady = false;
                }
            }
        }

        public void OnFrameUpdate(in AcousticProbe probe, float dt)
        {
            if (!IsAvailable || probe.Map == null || probe.Map.Disposed)
            {
                return;
            }

            lock (syncLock)
            {
                if (!IsAvailable)
                {
                    return;
                }

                try
                {
                    IntVec3 probeCell = probe.PinnedCell.InBounds(probe.Map)
                        ? probe.PinnedCell
                        : WorldXZToBoundCell(probe.Map, probe.PosXZ);

                    bool rebuilt = EnsureStaticMeshUpToDateLocked(probe.Map, probeCell);
                    SyncSharedInputsLocked(probe);

                    reflectionFrameCounter++;
                    if (rebuilt || (reflectionFrameCounter & 3) == 0)
                    {
                        RunReflectionsStepLocked(probe, dt, rebuilt);
                    }
                }
                catch (Exception ex)
                {
                    FailSafeDisableLocked("OnFrameUpdate", ex);
                }
            }
        }

        public void OnSyncNativeListener(in AcousticProbe probe)
        {
            float h = Mathf.Min(probe.VirtualHeight, 22f);
            WaylithNativeAudioBridge.SetNativeListener(probe.PosXZ, h);
        }

        public AcousticModulation EvaluateSource(
            in AcousticProbe probe,
            Vector2 worldPos,
            Vector2 worldVel,
            float height,
            float dopplerScale,
            float minPitch,
            float maxPitch,
            float refDist,
            float maxDist,
            bool computeOcclusion,
            bool isExplosionOrImpact,
            out double propagationDelaySec)
        {
            propagationDelaySec = (isExplosionOrImpact && !probe.IsPinnedTile && Vector2.Distance(probe.PosXZ, worldPos) > 24f)
                ? AcousticFieldSimulator.ComputePropagationDelay(
                    probe,
                    worldPos,
                    AcousticFieldSimulator.DefaultSpeedOfSound,
                    16f,
                    0.32f)
                : 0.0;

            if (!IsAvailable)
            {
                return AcousticFieldSimulator.EvaluatePointAtProbe(
                    probe,
                    worldPos,
                    worldVel,
                    height,
                    dopplerScale,
                    minPitch,
                    maxPitch,
                    refDist,
                    maxDist,
                    computeOcclusion,
                    isExplosionOrImpact);
            }

            // Compute distance rolloff, wind skew, Doppler pitch, air absorption, and vacuum baseline.
            AcousticModulation baseMod = AcousticFieldSimulator.EvaluatePointAtProbe(
                probe,
                worldPos,
                worldVel,
                height,
                dopplerScale,
                minPitch,
                maxPitch,
                refDist,
                maxDist,
                computeOcclusion: false,
                isExplosionOrImpact);

            if (baseMod.VolumeMult <= 0.0001f || probe.Map == null || probe.Map.Disposed)
            {
                return baseMod;
            }

            if (!computeOcclusion)
            {
                return baseMod;
            }

            float occFactor = 0f;
            float occGainMult = 1f;
            float occLowPassHz = 22000f;

            if (baseMod.Distance3D >= 0.25f)
            {
                EvaluateDirectWithCache(probe, worldPos, height, isExplosionOrImpact, out occFactor, out occGainMult, out occLowPassHz);
            }

            if (isExplosionOrImpact)
            {
                // Low-frequency blast energy diffracts around walls instead of disappearing completely.
                occGainMult = Mathf.Max(occGainMult, 0.52f);
            }

            float combinedVol = Mathf.Clamp01(baseMod.VolumeMult * occGainMult);
            float combinedLpf = Mathf.Min(baseMod.LowPassHz, occLowPassHz);

            float airFactor = 1f - baseMod.Vacuum01;
            float aerialFactor = AcousticFieldSimulator.SmoothStep01(4.5f, 14f, probe.VirtualHeight);
            float revWet = cachedReverbWet * airFactor;
            if (aerialFactor > 0.01f && cachedEnvironment != AcousticEnvironmentKind.MountainCave)
            {
                revWet *= 1f - aerialFactor * 0.55f;
            }

            float echoDelayMs = cachedEchoDelayMs;
            float echoWet = cachedEchoWet * airFactor;
            if (cachedEnvironment == AcousticEnvironmentKind.OpenOutdoor && baseMod.Distance3D >= 28f && echoWet <= 0.01f)
            {
                echoDelayMs = Mathf.Clamp(95f + baseMod.Distance3D * 1.6f, 110f, 340f);
                echoWet = Mathf.Clamp((baseMod.Distance3D - 28f) / 140f, 0f, 0.22f) * airFactor;
            }

            return new AcousticModulation(
                baseMod.PitchMult,
                combinedVol,
                baseMod.PanStereo,
                combinedLpf,
                baseMod.Distance2D,
                baseMod.Distance3D,
                occFactor,
                cachedEnvironment,
                revWet,
                cachedReverbDecaySec,
                echoDelayMs,
                echoWet,
                baseMod.Vacuum01);
        }

        public void ApplyVoiceDsp(
            AudioSource src,
            in AcousticModulation mod,
            bool isFreshOneShot,
            double scheduleDelaySec,
            bool applyReverbAndEcho)
        {
            WaylithNativeAudioBridge.ApplyVoiceDspNative(
                src,
                in mod,
                isFreshOneShot,
                scheduleDelaySec,
                applyReverbAndEcho);
        }

        public void Reset()
        {
            lock (syncLock)
            {
                ClearDirectCache();
                meshMapId = -1;
                meshCenterX = int.MinValue;
                meshCenterZ = int.MinValue;
                lastSharedFrame = -1;
                lastSharedMapId = -1;
                reflectionFrameCounter = 0;
                cachedEnvironment = AcousticEnvironmentKind.OpenOutdoor;
                cachedReverbWet = 0f;
                cachedReverbDecaySec = 0f;
                cachedEchoDelayMs = 0f;
                cachedEchoWet = 0f;

                if (!nativeReady)
                {
                    return;
                }

                try
                {
                    if (staticMesh != IntPtr.Zero)
                    {
                        if (scene != IntPtr.Zero)
                        {
                            iplStaticMeshRemove(staticMesh, scene);
                        }
                        iplStaticMeshRelease(ref staticMesh);
                        staticMesh = IntPtr.Zero;
                    }

                    if (scene != IntPtr.Zero)
                    {
                        iplSceneCommit(scene);
                    }
                    if (simulator != IntPtr.Zero)
                    {
                        iplSimulatorCommit(simulator);
                    }
                }
                catch (Exception ex)
                {
                    FailSafeDisableLocked("Reset", ex);
                }
            }
        }

        private void EvaluateDirectWithCache(
            in AcousticProbe probe,
            Vector2 worldPos,
            float height,
            bool isExplosionOrImpact,
            out float occlusionFactor,
            out float gainMult,
            out float lowPassHz)
        {
            Map map = probe.Map;
            IntVec3 srcCell = WorldXZToBoundCell(map, worldPos);
            IntVec3 probeCell = probe.PinnedCell.InBounds(map)
                ? probe.PinnedCell
                : WorldXZToBoundCell(map, probe.PosXZ);

            int frame = Time.frameCount;
            int mapId = map.uniqueID;
            float aerialFactor = AcousticFieldSimulator.SmoothStep01(4.5f, 14f, probe.VirtualHeight);
            int aerialBucket = Mathf.RoundToInt(aerialFactor * 20f);
            int probeKey = (probeCell.x << 12) ^ probeCell.z;
            int srcKey2x2 = ((srcCell.x >> 1) << 12) ^ (srcCell.z >> 1);
            byte blastFlag = isExplosionOrImpact ? (byte)1 : (byte)0;
            int cacheSlot = (int)((uint)(srcKey2x2 * 73856093 ^ probeKey * 19349663 ^ aerialBucket * 83492791 ^ (blastFlag * 2654435761u)) & (CacheSize - 1));

            ref DirectCacheEntry ce = ref directCache[cacheSlot];
            if (ce.Frame == frame &&
                ce.MapId == mapId &&
                ce.ProbeKey == probeKey &&
                ce.SrcKey2x2 == srcKey2x2 &&
                ce.AerialBucket == aerialBucket &&
                ce.BlastFlag == blastFlag)
            {
                occlusionFactor = ce.OcclusionFactor;
                gainMult = ce.GainMult;
                lowPassHz = ce.LowPassHz;
                return;
            }

            occlusionFactor = 0f;
            gainMult = 1f;
            lowPassHz = 22000f;

            lock (syncLock)
            {
                if (!IsAvailable)
                {
                    return;
                }

                try
                {
                    EnsureStaticMeshUpToDateLocked(map, probeCell);
                    SyncSharedInputsLocked(probe);

                    directInputs.Source.Origin = ToSteamAudioPos(worldPos.x, Mathf.Max(0.45f, height), worldPos.y);
                    iplSourceSetInputs(directSource, IplSimFlagDirect, ref directInputs);
                    iplSimulatorRunDirect(simulator);

                    directOutputs = default;
                    iplSourceGetOutputs(directSource, IplSimFlagDirect, ref directOutputs);

                    float vis = Mathf.Clamp01(directOutputs.Direct.Occlusion);
                    occlusionFactor = 1f - vis;

                    Room srcRoom = srcCell.GetRoom(map);
                    bool srcOutdoors = srcRoom == null || srcRoom.PsychologicallyOutdoors;
                    Room probeRoom = probeCell.GetRoom(map);
                    bool probeOutdoors = probeRoom == null || probeRoom.PsychologicallyOutdoors;
                    RoofDef srcRoof = map.roofGrid?.RoofAt(srcCell);

                    occlusionFactor = AcousticFieldSimulator.ApplyViewportCutawayOcclusion(
                        in probe,
                        worldPos,
                        srcOutdoors,
                        probeOutdoors,
                        srcRoof != null && srcRoof.isThickRoof,
                        probeRoom != null && probeRoom == srcRoom,
                        isExplosionOrImpact,
                        occlusionFactor);
                    vis = 1f - occlusionFactor;

                    float tLow = Mathf.Clamp01(directOutputs.Direct.Transmission0);
                    float tMid = Mathf.Clamp01(directOutputs.Direct.Transmission1);
                    float tHigh = Mathf.Clamp01(directOutputs.Direct.Transmission2);

                    float effLow = Mathf.Clamp01(vis + occlusionFactor * tLow);
                    float effMid = Mathf.Clamp01(vis + occlusionFactor * tMid);
                    float effHigh = Mathf.Clamp01(vis + occlusionFactor * tHigh);

                    gainMult = Mathf.Clamp(Mathf.Lerp(0.18f, 1.0f, effLow * 0.85f + effMid * 0.15f), 0.18f, 1.0f);
                    float hfRatio = Mathf.Clamp01(effHigh / Mathf.Max(0.01f, effLow));
                    lowPassHz = Mathf.Clamp(380f * Mathf.Pow(22000f / 380f, hfRatio), 380f, 22000f);

                    ce.Frame = frame;
                    ce.MapId = mapId;
                    ce.ProbeKey = probeKey;
                    ce.SrcKey2x2 = srcKey2x2;
                    ce.AerialBucket = aerialBucket;
                    ce.BlastFlag = blastFlag;
                    ce.OcclusionFactor = occlusionFactor;
                    ce.GainMult = gainMult;
                    ce.LowPassHz = lowPassHz;
                }
                catch (Exception ex)
                {
                    FailSafeDisableLocked("EvaluateDirect", ex);
                    occlusionFactor = 0f;
                    gainMult = 1f;
                    lowPassHz = 22000f;
                }
            }
        }

        private void SyncSharedInputsLocked(in AcousticProbe probe)
        {
            int frame = Time.frameCount;
            int mapId = probe.Map != null ? probe.Map.uniqueID : -1;
            float clampedH = Mathf.Clamp(probe.VirtualHeight, 1.2f, 28f);

            if (lastSharedFrame == frame &&
                lastSharedMapId == mapId &&
                (lastSharedPos - probe.PosXZ).sqrMagnitude < 0.01f &&
                Mathf.Abs(lastSharedHeight - clampedH) < 0.05f)
            {
                return;
            }

            lastSharedFrame = frame;
            lastSharedMapId = mapId;
            lastSharedPos = probe.PosXZ;
            lastSharedHeight = clampedH;

            Vector3 unityForward = Vector3.forward;
            Vector3 unityUp = Vector3.up;
#if !NETFRAMEWORK
            Camera unityCam = Find.CameraDriver?.MyCamera;
#else
            Camera unityCam = Camera.main;
#endif
            if (unityCam != null && unityCam.transform != null)
            {
                Transform tr = unityCam.transform;
                if (tr.forward.sqrMagnitude > 0.001f)
                {
                    unityForward = tr.forward.normalized;
                }
                if (tr.up.sqrMagnitude > 0.001f)
                {
                    unityUp = tr.up.normalized;
                }
            }

            IPLVector3 ahead = new(unityForward.x, unityForward.y, -unityForward.z);
            IPLVector3 up = new(unityUp.x, unityUp.y, -unityUp.z);
            IPLVector3 right = CrossNormalize(ahead, up);

            sharedInputs.Listener = new IPLCoordinateSpace3
            {
                Right = right,
                Up = up,
                Ahead = ahead,
                Origin = ToSteamAudioPos(probe.PosXZ.x, clampedH, probe.PosXZ.y)
            };

            iplSimulatorSetSharedInputs(simulator, IplSimFlagDirect | IplSimFlagReflections, ref sharedInputs);
        }

        private void RunReflectionsStepLocked(in AcousticProbe probe, float dt, bool snapImmediate)
        {
            float probeHeight = Mathf.Clamp(probe.VirtualHeight, 1.2f, 22f);
            reverbInputs.Source.Origin = ToSteamAudioPos(probe.PosXZ.x, probeHeight, probe.PosXZ.y);
            iplSourceSetInputs(reverbSource, IplSimFlagReflections, ref reverbInputs);
            iplSimulatorRunReflections(simulator);

            reverbOutputs = default;
            iplSourceGetOutputs(reverbSource, IplSimFlagReflections, ref reverbOutputs);

            float rtLow = Mathf.Clamp(reverbOutputs.Reflections.ReverbTimes0, 0f, 3.5f);
            float rtMid = Mathf.Clamp(reverbOutputs.Reflections.ReverbTimes1, 0f, 3.5f);
            float rtHigh = Mathf.Clamp(reverbOutputs.Reflections.ReverbTimes2, 0f, 3.5f);
            float avgRt60 = rtLow * 0.35f + rtMid * 0.45f + rtHigh * 0.20f;

            float targetDecay = avgRt60 >= 0.16f ? Mathf.Clamp(avgRt60, 0.25f, 2.8f) : 0f;
            float targetWet = avgRt60 >= 0.16f
                ? Mathf.Clamp(Mathf.InverseLerp(0.16f, 1.80f, avgRt60) * 0.62f, 0.06f, 0.64f)
                : 0f;

            float alpha = (snapImmediate || dt <= 0.0005f) ? 1f : (1f - Mathf.Exp(-Mathf.Clamp(dt, 0f, 0.1f) * 8f));
            cachedReverbDecaySec = Mathf.Lerp(cachedReverbDecaySec, targetDecay, alpha);
            cachedReverbWet = Mathf.Lerp(cachedReverbWet, targetWet, alpha);

            if (cachedReverbDecaySec >= 1.35f)
            {
                cachedEnvironment = AcousticEnvironmentKind.MountainCave;
                cachedEchoDelayMs = 135f;
                cachedEchoWet = 0.28f;
            }
            else if (cachedReverbDecaySec >= 0.72f)
            {
                cachedEnvironment = AcousticEnvironmentKind.LargeHall;
                cachedEchoDelayMs = 85f;
                cachedEchoWet = 0.14f;
            }
            else if (cachedReverbDecaySec >= 0.22f)
            {
                cachedEnvironment = AcousticEnvironmentKind.SmallRoom;
                cachedEchoDelayMs = 0f;
                cachedEchoWet = 0f;
            }
            else
            {
                cachedEnvironment = AcousticEnvironmentKind.OpenOutdoor;
                cachedEchoDelayMs = 0f;
                cachedEchoWet = 0f;
            }
        }

        private bool EnsureStaticMeshUpToDateLocked(Map map, IntVec3 centerCell)
        {
            int mapId = map.uniqueID;
            if (meshMapId == mapId &&
                staticMesh != IntPtr.Zero &&
                Mathf.Abs(centerCell.x - meshCenterX) < RebuildMoveThresholdCells &&
                Mathf.Abs(centerCell.z - meshCenterZ) < RebuildMoveThresholdCells)
            {
                return false;
            }

            RebuildStaticMeshLocked(map, centerCell);
            return true;
        }

        private void RebuildStaticMeshLocked(Map map, IntVec3 centerCell)
        {
            if (staticMesh != IntPtr.Zero)
            {
                iplStaticMeshRemove(staticMesh, scene);
                iplStaticMeshRelease(ref staticMesh);
                staticMesh = IntPtr.Zero;
            }

            meshMapId = map.uniqueID;
            meshCenterX = centerCell.x;
            meshCenterZ = centerCell.z;

            int minX = Mathf.Max(0, centerCell.x - WindowHalf);
            int maxX = Mathf.Min(map.Size.x - 1, minX + WindowSize - 1);
            minX = Mathf.Max(0, maxX - WindowSize + 1);

            int minZ = Mathf.Max(0, centerCell.z - WindowHalf);
            int maxZ = Mathf.Min(map.Size.z - 1, minZ + WindowSize - 1);
            minZ = Mathf.Max(0, maxZ - WindowSize + 1);

            int sizeX = maxX - minX + 1;
            int sizeZ = maxZ - minZ + 1;
            if (sizeX <= 0 || sizeZ <= 0)
            {
                iplSceneCommit(scene);
                iplSimulatorCommit(simulator);
                return;
            }

            Array.Clear(wallGrid, 0, wallGrid.Length);
            Array.Clear(roofGrid, 0, roofGrid.Length);

            EdificeGrid edifice = map.edificeGrid;
            RoofGrid roofs = map.roofGrid;

            for (int lz = 0; lz < sizeZ; lz++)
            {
                int wz = minZ + lz;
                int rowOffset = lz * WindowSize;
                for (int lx = 0; lx < sizeX; lx++)
                {
                    int wx = minX + lx;
                    IntVec3 cell = new(wx, 0, wz);

                    if (edifice != null)
                    {
                        Building b = edifice[cell];
                        if (b != null && b.def != null && b.def.Fillage == FillCategory.Full)
                        {
                            if (b is Building_Door door)
                            {
                                if (!door.Open)
                                {
                                    wallGrid[rowOffset + lx] = MatDoor;
                                }
                            }
                            else
                            {
                                wallGrid[rowOffset + lx] = IsStoneBuilding(b) ? MatStone : MatWall;
                            }
                        }
                    }

                    if (roofs != null)
                    {
                        RoofDef roof = roofs.RoofAt(cell);
                        if (roof != null)
                        {
                            roofGrid[rowOffset + lx] = roof.isThickRoof ? MatStone : MatThinRoof;
                        }
                    }
                }
            }

            int vertCount = 0;
            int triCount = 0;

            // Ground slab at y = 0 encloses rooms for reflections without obstructing direct rays (y >= 0.45m).
            TryAppendHorizontalQuad(
                minX, minX + sizeX,
                minZ, minZ + sizeZ,
                0f,
                MatGround - 1,
                ref vertCount,
                ref triCount);

            // Greedy 2D rectangle merge for 3D wall boxes (y = 0..3.6m).
            for (int lz = 0; lz < sizeZ; lz++)
            {
                for (int lx = 0; lx < sizeX; lx++)
                {
                    byte mat = wallGrid[lz * WindowSize + lx];
                    if (mat == MatNone)
                    {
                        continue;
                    }

                    int w = 1;
                    while (lx + w < sizeX && wallGrid[lz * WindowSize + lx + w] == mat)
                    {
                        w++;
                    }

                    int h = 1;
                    while (lz + h < sizeZ)
                    {
                        int nextRow = (lz + h) * WindowSize;
                        bool rowMatches = true;
                        for (int k = 0; k < w; k++)
                        {
                            if (wallGrid[nextRow + lx + k] != mat)
                            {
                                rowMatches = false;
                                break;
                            }
                        }
                        if (!rowMatches)
                        {
                            break;
                        }
                        h++;
                    }

                    for (int dz = 0; dz < h; dz++)
                    {
                        int r = (lz + dz) * WindowSize + lx;
                        for (int dx = 0; dx < w; dx++)
                        {
                            wallGrid[r + dx] = MatNone;
                        }
                    }

                    if (!TryAppendBox(
                        minX + lx, minX + lx + w,
                        minZ + lz, minZ + lz + h,
                        0f, WallHeightMeters,
                        mat - 1,
                        ref vertCount,
                        ref triCount))
                    {
                        goto BuildMesh;
                    }
                }
            }

            // Greedy 2D rectangle merge for roof ceiling slabs at y = 3.6m.
            for (int lz = 0; lz < sizeZ; lz++)
            {
                for (int lx = 0; lx < sizeX; lx++)
                {
                    byte mat = roofGrid[lz * WindowSize + lx];
                    if (mat == MatNone)
                    {
                        continue;
                    }

                    int w = 1;
                    while (lx + w < sizeX && roofGrid[lz * WindowSize + lx + w] == mat)
                    {
                        w++;
                    }

                    int h = 1;
                    while (lz + h < sizeZ)
                    {
                        int nextRow = (lz + h) * WindowSize;
                        bool rowMatches = true;
                        for (int k = 0; k < w; k++)
                        {
                            if (roofGrid[nextRow + lx + k] != mat)
                            {
                                rowMatches = false;
                                break;
                            }
                        }
                        if (!rowMatches)
                        {
                            break;
                        }
                        h++;
                    }

                    for (int dz = 0; dz < h; dz++)
                    {
                        int r = (lz + dz) * WindowSize + lx;
                        for (int dx = 0; dx < w; dx++)
                        {
                            roofGrid[r + dx] = MatNone;
                        }
                    }

                    if (!TryAppendHorizontalQuad(
                        minX + lx, minX + lx + w,
                        minZ + lz, minZ + lz + h,
                        WallHeightMeters,
                        mat - 1,
                        ref vertCount,
                        ref triCount))
                    {
                        goto BuildMesh;
                    }
                }
            }

        BuildMesh:
            if (triCount > 0 && vertCount > 0)
            {
                GCHandle hVerts = default;
                GCHandle hTris = default;
                GCHandle hMatIdx = default;
                GCHandle hMats = default;

                try
                {
                    hVerts = GCHandle.Alloc(meshVertices, GCHandleType.Pinned);
                    hTris = GCHandle.Alloc(meshTriangles, GCHandleType.Pinned);
                    hMatIdx = GCHandle.Alloc(meshMaterialIndices, GCHandleType.Pinned);
                    hMats = GCHandle.Alloc(meshMaterials, GCHandleType.Pinned);

                    IPLStaticMeshSettings meshSettings = new()
                    {
                        NumVertices = vertCount,
                        NumTriangles = triCount,
                        NumMaterials = meshMaterials.Length,
                        Vertices = hVerts.AddrOfPinnedObject(),
                        Triangles = hTris.AddrOfPinnedObject(),
                        MaterialIndices = hMatIdx.AddrOfPinnedObject(),
                        Materials = hMats.AddrOfPinnedObject()
                    };

                    if (iplStaticMeshCreate(scene, ref meshSettings, out staticMesh) == IplStatusSuccess &&
                        staticMesh != IntPtr.Zero)
                    {
                        iplStaticMeshAdd(staticMesh, scene);
                    }
                }
                finally
                {
                    if (hMats.IsAllocated) hMats.Free();
                    if (hMatIdx.IsAllocated) hMatIdx.Free();
                    if (hTris.IsAllocated) hTris.Free();
                    if (hVerts.IsAllocated) hVerts.Free();
                }
            }

            iplSceneCommit(scene);
            iplSimulatorCommit(simulator);
        }

        private bool TryAppendHorizontalQuad(
            float x0,
            float x1,
            float z0,
            float z1,
            float y,
            int materialIndex,
            ref int vertCount,
            ref int triCount)
        {
            if (vertCount + 4 > MaxVertices || triCount + 2 > MaxTriangles)
            {
                return false;
            }

            float sz0 = -z1;
            float sz1 = -z0;
            int v = vertCount;

            meshVertices[v + 0] = new IPLVector3(x0, y, sz0);
            meshVertices[v + 1] = new IPLVector3(x1, y, sz0);
            meshVertices[v + 2] = new IPLVector3(x1, y, sz1);
            meshVertices[v + 3] = new IPLVector3(x0, y, sz1);
            vertCount += 4;

            int t = triCount;
            meshTriangles[t + 0] = new IPLTriangle(v + 0, v + 2, v + 1);
            meshTriangles[t + 1] = new IPLTriangle(v + 0, v + 3, v + 2);
            meshMaterialIndices[t + 0] = materialIndex;
            meshMaterialIndices[t + 1] = materialIndex;
            triCount += 2;
            return true;
        }

        private bool TryAppendBox(
            float x0,
            float x1,
            float z0,
            float z1,
            float y0,
            float y1,
            int materialIndex,
            ref int vertCount,
            ref int triCount)
        {
            if (vertCount + 8 > MaxVertices || triCount + 12 > MaxTriangles)
            {
                return false;
            }

            float sz0 = -z1;
            float sz1 = -z0;
            int v = vertCount;

            meshVertices[v + 0] = new IPLVector3(x0, y0, sz0);
            meshVertices[v + 1] = new IPLVector3(x1, y0, sz0);
            meshVertices[v + 2] = new IPLVector3(x1, y0, sz1);
            meshVertices[v + 3] = new IPLVector3(x0, y0, sz1);
            meshVertices[v + 4] = new IPLVector3(x0, y1, sz0);
            meshVertices[v + 5] = new IPLVector3(x1, y1, sz0);
            meshVertices[v + 6] = new IPLVector3(x1, y1, sz1);
            meshVertices[v + 7] = new IPLVector3(x0, y1, sz1);
            vertCount += 8;

            int t = triCount;
            meshTriangles[t + 0] = new IPLTriangle(v + 0, v + 1, v + 2);
            meshTriangles[t + 1] = new IPLTriangle(v + 0, v + 2, v + 3);
            meshTriangles[t + 2] = new IPLTriangle(v + 4, v + 6, v + 5);
            meshTriangles[t + 3] = new IPLTriangle(v + 4, v + 7, v + 6);
            meshTriangles[t + 4] = new IPLTriangle(v + 3, v + 2, v + 6);
            meshTriangles[t + 5] = new IPLTriangle(v + 3, v + 6, v + 7);
            meshTriangles[t + 6] = new IPLTriangle(v + 1, v + 0, v + 4);
            meshTriangles[t + 7] = new IPLTriangle(v + 1, v + 4, v + 5);
            meshTriangles[t + 8] = new IPLTriangle(v + 2, v + 1, v + 5);
            meshTriangles[t + 9] = new IPLTriangle(v + 2, v + 5, v + 6);
            meshTriangles[t + 10] = new IPLTriangle(v + 0, v + 3, v + 7);
            meshTriangles[t + 11] = new IPLTriangle(v + 0, v + 7, v + 4);

            for (int i = 0; i < 12; i++)
            {
                meshMaterialIndices[t + i] = materialIndex;
            }
            triCount += 12;
            return true;
        }

        private void InitializeInputTemplates()
        {
            IPLCoordinateSpace3 identitySpace = new()
            {
                Right = new IPLVector3(1f, 0f, 0f),
                Up = new IPLVector3(0f, 1f, 0f),
                Ahead = new IPLVector3(0f, 0f, -1f),
                Origin = default
            };

            sharedInputs = new IPLSimulationSharedInputs
            {
                Listener = identitySpace,
                NumRays = 192,
                NumBounces = 4,
                Duration = 2.2f,
                Order = 0,
                IrradianceMinDistance = 1.0f,
                PathingVisCallback = IntPtr.Zero,
                PathingUserData = IntPtr.Zero
            };

            directInputs = new IPLSimulationInputs
            {
                Flags = IplSimFlagDirect,
                DirectFlags = IplDirectFlagOcclusion | IplDirectFlagTransmission,
                Source = identitySpace,
                DistanceAttenuationModel = new IPLDistanceAttenuationModel
                {
                    Type = IplDistanceAttenuationDefault,
                    MinDistance = 1f
                },
                AirAbsorptionModel = new IPLAirAbsorptionModel
                {
                    Type = IplAirAbsorptionDefault
                },
                Directivity = default,
                OcclusionType = IplOcclusionTypeVolumetric,
                OcclusionRadius = 0.75f,
                NumOcclusionSamples = 4,
                ReverbScale0 = 1f,
                ReverbScale1 = 1f,
                ReverbScale2 = 1f,
                HybridReverbTransitionTime = 1f,
                HybridReverbOverlapPercent = 0.25f,
                Baked = IplFalse,
                NumTransmissionRays = 4
            };

            reverbInputs = new IPLSimulationInputs
            {
                Flags = IplSimFlagReflections,
                DirectFlags = 0,
                Source = identitySpace,
                DistanceAttenuationModel = new IPLDistanceAttenuationModel
                {
                    Type = IplDistanceAttenuationDefault,
                    MinDistance = 1f
                },
                AirAbsorptionModel = new IPLAirAbsorptionModel
                {
                    Type = IplAirAbsorptionDefault
                },
                Directivity = default,
                OcclusionType = IplOcclusionTypeVolumetric,
                OcclusionRadius = 0.75f,
                NumOcclusionSamples = 1,
                ReverbScale0 = 1f,
                ReverbScale1 = 1f,
                ReverbScale2 = 1f,
                HybridReverbTransitionTime = 1f,
                HybridReverbOverlapPercent = 0.25f,
                Baked = IplFalse,
                NumTransmissionRays = 1
            };
        }

        private bool TryLoadLibrary(string modRootDir, out IntPtr handle)
        {
            handle = IntPtr.Zero;

#if !NETFRAMEWORK
            if (!string.IsNullOrEmpty(modRootDir))
            {
                string p1 = Path.Combine(modRootDir, "Native", "windows-x64", "phonon.dll");
                if (File.Exists(p1) && NativeLibrary.TryLoad(p1, out handle))
                {
                    return true;
                }

                string p2 = Path.Combine(modRootDir, "Native", "phonon.dll");
                if (File.Exists(p2) && NativeLibrary.TryLoad(p2, out handle))
                {
                    return true;
                }
            }

            string baseDir = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(baseDir))
            {
                string p3 = Path.Combine(baseDir, "phonon.dll");
                if (File.Exists(p3) && NativeLibrary.TryLoad(p3, out handle))
                {
                    return true;
                }
            }
#endif

            return false;
        }

        private bool BindAllExports()
        {
            return
                TryBind(libHandle, "iplContextCreate", out iplContextCreate) &&
                TryBind(libHandle, "iplContextRelease", out iplContextRelease) &&
                TryBind(libHandle, "iplSceneCreate", out iplSceneCreate) &&
                TryBind(libHandle, "iplSceneRelease", out iplSceneRelease) &&
                TryBind(libHandle, "iplSceneCommit", out iplSceneCommit) &&
                TryBind(libHandle, "iplStaticMeshCreate", out iplStaticMeshCreate) &&
                TryBind(libHandle, "iplStaticMeshRelease", out iplStaticMeshRelease) &&
                TryBind(libHandle, "iplStaticMeshAdd", out iplStaticMeshAdd) &&
                TryBind(libHandle, "iplStaticMeshRemove", out iplStaticMeshRemove) &&
                TryBind(libHandle, "iplSimulatorCreate", out iplSimulatorCreate) &&
                TryBind(libHandle, "iplSimulatorRelease", out iplSimulatorRelease) &&
                TryBind(libHandle, "iplSimulatorSetScene", out iplSimulatorSetScene) &&
                TryBind(libHandle, "iplSimulatorCommit", out iplSimulatorCommit) &&
                TryBind(libHandle, "iplSimulatorSetSharedInputs", out iplSimulatorSetSharedInputs) &&
                TryBind(libHandle, "iplSimulatorRunDirect", out iplSimulatorRunDirect) &&
                TryBind(libHandle, "iplSimulatorRunReflections", out iplSimulatorRunReflections) &&
                TryBind(libHandle, "iplSourceCreate", out iplSourceCreate) &&
                TryBind(libHandle, "iplSourceRelease", out iplSourceRelease) &&
                TryBind(libHandle, "iplSourceAdd", out iplSourceAdd) &&
                TryBind(libHandle, "iplSourceRemove", out iplSourceRemove) &&
                TryBind(libHandle, "iplSourceSetInputs", out iplSourceSetInputs) &&
                TryBind(libHandle, "iplSourceGetOutputs", out iplSourceGetOutputs);
        }

        private static bool TryBind<TDelegate>(IntPtr lib, string exportName, out TDelegate del) where TDelegate : Delegate
        {
#if !NETFRAMEWORK
            if (NativeLibrary.TryGetExport(lib, exportName, out IntPtr ptr) && ptr != IntPtr.Zero)
            {
                del = Marshal.GetDelegateForFunctionPointer<TDelegate>(ptr);
                return del != null;
            }
#endif

            del = null;
            return false;
        }

        private void FailSafeDisableLocked(string stage, Exception ex)
        {
            nativeReady = false;
            lastFailureReason = $"{stage}: {ex.Message}";
            Log.Warning($"[ImmersionCore.Audio] SteamAudioBackend disabled during {stage}: {ex.Message}");
            ReleaseNativeObjectsLocked();
        }

        private void ReleaseNativeObjectsLocked()
        {
            try
            {
                if (directSource != IntPtr.Zero)
                {
                    if (simulator != IntPtr.Zero && iplSourceRemove != null)
                    {
                        iplSourceRemove(directSource, simulator);
                    }
                    iplSourceRelease?.Invoke(ref directSource);
                    directSource = IntPtr.Zero;
                }

                if (reverbSource != IntPtr.Zero)
                {
                    if (simulator != IntPtr.Zero && iplSourceRemove != null)
                    {
                        iplSourceRemove(reverbSource, simulator);
                    }
                    iplSourceRelease?.Invoke(ref reverbSource);
                    reverbSource = IntPtr.Zero;
                }

                if (simulator != IntPtr.Zero)
                {
                    iplSimulatorRelease?.Invoke(ref simulator);
                    simulator = IntPtr.Zero;
                }

                if (staticMesh != IntPtr.Zero)
                {
                    if (scene != IntPtr.Zero && iplStaticMeshRemove != null)
                    {
                        iplStaticMeshRemove(staticMesh, scene);
                    }
                    iplStaticMeshRelease?.Invoke(ref staticMesh);
                    staticMesh = IntPtr.Zero;
                }

                if (scene != IntPtr.Zero)
                {
                    iplSceneRelease?.Invoke(ref scene);
                    scene = IntPtr.Zero;
                }

                if (context != IntPtr.Zero)
                {
                    iplContextRelease?.Invoke(ref context);
                    context = IntPtr.Zero;
                }

                if (libHandle != IntPtr.Zero)
                {
#if !NETFRAMEWORK
                    NativeLibrary.Free(libHandle);
#endif
                    libHandle = IntPtr.Zero;
                }
            }
            catch
            {
                directSource = IntPtr.Zero;
                reverbSource = IntPtr.Zero;
                simulator = IntPtr.Zero;
                staticMesh = IntPtr.Zero;
                scene = IntPtr.Zero;
                context = IntPtr.Zero;
                libHandle = IntPtr.Zero;
            }
        }

        private static IPLMaterial[] CreateMaterials()
        {
            // Indices correspond to (MatNone-based enum - 1): 0=Stone, 1=Wall, 2=Door, 3=ThinRoof, 4=Ground.
            // Wall box rays hit 2 faces (entry + exit); roof slab rays hit 1 face.
            return new[]
            {
                // 0: Stone / Thick Mountain Rock
                new IPLMaterial
                {
                    Absorption0 = 0.10f,
                    Absorption1 = 0.16f,
                    Absorption2 = 0.22f,
                    Scattering = 0.10f,
                    Transmission0 = 0.24f,
                    Transmission1 = 0.08f,
                    Transmission2 = 0.025f
                },
                // 1: Constructed Wall
                new IPLMaterial
                {
                    Absorption0 = 0.07f,
                    Absorption1 = 0.09f,
                    Absorption2 = 0.11f,
                    Scattering = 0.05f,
                    Transmission0 = 0.56f,
                    Transmission1 = 0.28f,
                    Transmission2 = 0.11f
                },
                // 2: Closed Door
                new IPLMaterial
                {
                    Absorption0 = 0.11f,
                    Absorption1 = 0.08f,
                    Absorption2 = 0.06f,
                    Scattering = 0.05f,
                    Transmission0 = 0.74f,
                    Transmission1 = 0.50f,
                    Transmission2 = 0.30f
                },
                // 3: Thin Roof Slab (1-face ceiling)
                new IPLMaterial
                {
                    Absorption0 = 0.10f,
                    Absorption1 = 0.08f,
                    Absorption2 = 0.06f,
                    Scattering = 0.05f,
                    Transmission0 = 0.48f,
                    Transmission1 = 0.26f,
                    Transmission2 = 0.12f
                },
                // 4: Ground / Terrain Floor
                new IPLMaterial
                {
                    Absorption0 = 0.22f,
                    Absorption1 = 0.36f,
                    Absorption2 = 0.52f,
                    Scattering = 0.25f,
                    Transmission0 = 0.05f,
                    Transmission1 = 0.01f,
                    Transmission2 = 0.002f
                }
            };
        }

        private void ClearDirectCache()
        {
            for (int i = 0; i < directCache.Length; i++)
            {
                directCache[i].Frame = -1;
            }
        }

        private static bool IsStoneBuilding(Building b)
        {
            if (b.def.IsNonResourceNaturalRock)
            {
                return true;
            }

            ThingDef stuff = b.Stuff;
            return stuff?.stuffProps?.categories != null &&
                   stuff.stuffProps.categories.Contains(StuffCategoryDefOf.Stony);
        }

        private static IPLVector3 ToSteamAudioPos(float unityX, float unityY, float unityZ)
        {
            return new IPLVector3(unityX, unityY, -unityZ);
        }

        private static IPLVector3 CrossNormalize(IPLVector3 a, IPLVector3 b)
        {
            float cx = a.Y * b.Z - a.Z * b.Y;
            float cy = a.Z * b.X - a.X * b.Z;
            float cz = a.X * b.Y - a.Y * b.X;
            float lenSq = cx * cx + cy * cy + cz * cz;
            if (lenSq < 1e-8f)
            {
                return new IPLVector3(1f, 0f, 0f);
            }
            float inv = 1f / Mathf.Sqrt(lenSq);
            return new IPLVector3(cx * inv, cy * inv, cz * inv);
        }

        private static IntVec3 WorldXZToBoundCell(Map map, Vector2 posXZ)
        {
            int x = Mathf.Clamp(Mathf.FloorToInt(posXZ.x), 0, map.Size.x - 1);
            int z = Mathf.Clamp(Mathf.FloorToInt(posXZ.y), 0, map.Size.z - 1);
            return new IntVec3(x, 0, z);
        }
    }
}
