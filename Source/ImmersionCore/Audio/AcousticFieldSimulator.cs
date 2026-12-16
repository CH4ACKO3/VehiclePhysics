using System;
using System.Collections.Generic;
using CH4AcKO3.ImmersionCore.Modules;
using CH4AcKO3.ImmersionCore.Vfx;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.ImmersionCore.Audio
{
    /// <summary>
    /// Pure world-space acoustic field simulation: maintains the active listener probe (camera or pinned tile),
    /// evaluates zero-GC Doppler/distance/occlusion acoustics, manages fixed moving-emitter &amp; wavefront pools,
    /// and aggregates nearby burning fires into virtual crackle emitters.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class AcousticFieldSimulator
    {
        public const int MaxMovingEmitters = 32;
        public const int MaxImpulses = 64;

        public const float DefaultSpeedOfSound = 240f;
        private const float FireScanRadius = 36f;
        private const float FireScanRadiusSq = FireScanRadius * FireScanRadius;
        private const float FireScanIntervalRealSec = 0.25f;
        private const int MaxFireCandidates = 16;
        private const int FireHandlePrimary = -1001;
        private const int FireHandleSecondary = -1002;

        private struct FireCandidate
        {
            public Vector2 PosXZ;
            public float Intensity;
            public float DistSq;
        }

        private struct OcclusionCacheEntry
        {
            public int Frame;
            public int MapId;
            public int ProbeKey;
            public int SrcKey2x2;
            public int AerialBucket;
            public byte BlastFlag;
            public float OcclusionFactor;
            public float GainMult;
            public float OccHz;
            public AcousticEnvironmentKind Environment;
            public float ReverbWet;
            public float ReverbDecaySec;
            public float EarlyEchoDelayMs;
            public float EarlyEchoWet;
            public float Vacuum01;
        }

        private static readonly OcclusionCacheEntry[] OcclusionCache = new OcclusionCacheEntry[64];

        private static Vector2 cachedWindDir = new(0.92f, 0.39f);
        private static float cachedWindSpeed = 0.5f;
        private static float cachedRainRate;

        private static float blastDuckTarget;
        private static float blastDuckLevel;

        public static float BackgroundDuckGain => Mathf.Lerp(1f, 0.36f, blastDuckLevel);
        public static float EarPressureCutoffHz => blastDuckLevel > 0.12f
            ? Mathf.Lerp(22000f, 2600f, SmoothStep01(0.12f, 0.85f, blastDuckLevel))
            : 22000f;

        public static void TriggerBlastDucking(Map map, Vector2 sourcePos, float power01)
        {
            AcousticProbe probe = ActiveProbe;
            if (map == null || probe.Map != map || power01 <= 0.01f)
            {
                return;
            }

            float dist2D = Vector2.Distance(probe.PosXZ, sourcePos);
            float distFactor = 1f - SmoothStep01(8f, 38f, dist2D);
            if (distFactor <= 0.01f)
            {
                return;
            }

            float zoomScale = probe.IsPinnedTile ? 1f : Mathf.Lerp(1f, 0.28f, probe.ZoomNorm);
            float strength = Mathf.Clamp01(power01 * distFactor * zoomScale);
            if (strength > blastDuckTarget)
            {
                blastDuckTarget = strength;
            }
        }

        public static AcousticProbe ActiveProbe { get; private set; }

        public static readonly AcousticEmitterState[] MovingEmitters = new AcousticEmitterState[MaxMovingEmitters];
        public static readonly AcousticImpulseState[] Impulses = new AcousticImpulseState[MaxImpulses];

        private static readonly FireCandidate[] FireCandidates = new FireCandidate[MaxFireCandidates];
        private static int fireCandidateCount;
        private static float nextFireScanRealTime;

        private static int nextEmitterHandle = 1;

        private static bool pinnedActive;
        private static Map pinnedMap;
        private static IntVec3 pinnedCell = IntVec3.Invalid;

        private static bool hasPrevCam;
        private static int prevProbeMapId = -1;
        private static Vector2 prevCamPosXZ;
        private static Vector2 smoothedCamVelXZ;

        private static int cachedProbeFrame = -1;
        private static int cachedProbeMapId = -1;
        private static IntVec3 cachedProbeCell = IntVec3.Invalid;
        private static Room cachedProbeRoom;
        private static RoofDef cachedProbeRoof;
        private static bool cachedProbeOutdoors = true;
        private static float cachedProbeVacuum;

        private static float smoothedViewportIndoor;
        private static int cachedViewIndoorFrame = -1;
        private static int cachedViewIndoorMapId = -1;
        private static CellRect cachedViewRect = CellRect.Empty;
        private static float cachedRawViewIndoor;

        private static bool vacuumDelegateResolved;
        private static Func<IntVec3, Map, float> getVacuumDelegate;

        private static Material pinnedMarkerMat;

        public static void SetPinnedTileProbe(Map map, IntVec3 cell)
        {
            if (map == null || map.Disposed || !cell.InBounds(map))
            {
                ClearPinnedProbe();
                return;
            }

            pinnedActive = true;
            pinnedMap = map;
            pinnedCell = cell;
            nextFireScanRealTime = 0f;
            cachedProbeFrame = -1;
            UpdateProbe(0f);
        }

        public static void ClearPinnedProbe()
        {
            pinnedActive = false;
            pinnedMap = null;
            pinnedCell = IntVec3.Invalid;
            nextFireScanRealTime = 0f;
            cachedProbeFrame = -1;
        }

        public static void ToggleProbeAtMouseCell()
        {
            Map map = Find.CurrentMap;
            if (map == null || map.Disposed)
            {
                ClearPinnedProbe();
                return;
            }

            if (pinnedActive)
            {
                ClearPinnedProbe();
                return;
            }

            IntVec3 mouseCell = UI.MouseCell();
            if (!mouseCell.InBounds(map))
            {
                return;
            }

            SetPinnedTileProbe(map, mouseCell);
        }

        public static void DrawPinnedProbeOverlay()
        {
            AcousticProbe probe = ActiveProbe;
            if (!probe.IsPinnedTile || probe.Map == null || probe.Map != Find.CurrentMap || !probe.PinnedCell.InBounds(probe.Map))
            {
                return;
            }

            float pulse = 0.5f + 0.5f * Mathf.Sin(Time.realtimeSinceStartup * 5.2f);
            Color ringColor = new Color(0.18f, 0.96f, 0.86f, Mathf.Lerp(0.55f, 0.95f, pulse));
            GenDraw.DrawRadiusRing(probe.PinnedCell, 0.65f, ringColor, null);

            pinnedMarkerMat ??= SolidColorMaterials.SimpleSolidColorMaterial(new Color(0.18f, 0.96f, 0.86f, 0.38f), false);
            Vector3 center = probe.PinnedCell.ToVector3ShiftedWithAltitude(AltitudeLayer.MetaOverlays);
            float scale = Mathf.Lerp(0.42f, 0.62f, pulse);
            GenDraw.DrawQuad(pinnedMarkerMat, center, Quaternion.Euler(0f, 45f, 0f), scale, null);
        }

        private static Func<CameraDriver, Vector3> getCamRealPosDelegate;

        private static Vector3 GetCameraRealPos(CameraDriver cam)
        {
            if (getCamRealPosDelegate == null)
            {
                try
                {
                    var m = HarmonyLib.AccessTools.PropertyGetter(typeof(CameraDriver), "CurrentRealPosition");
                    if (m != null)
                    {
                        getCamRealPosDelegate = (Func<CameraDriver, Vector3>)Delegate.CreateDelegate(typeof(Func<CameraDriver, Vector3>), m);
                    }
                }
                catch { }
            }
            if (getCamRealPosDelegate != null)
            {
                return getCamRealPosDelegate(cam);
            }
            return cam.transform.position;
        }

        public static void UpdateProbe(float realDt)
        {
            Map map = Find.CurrentMap;
            if (map == null || map.Disposed)
            {
                if (pinnedActive)
                {
                    ClearPinnedProbe();
                }
                hasPrevCam = false;
                prevProbeMapId = -1;
                smoothedCamVelXZ = Vector2.zero;
                cachedWindDir = new Vector2(0.92f, 0.39f);
                cachedWindSpeed = 0.5f;
                cachedRainRate = 0f;
                ActiveProbe = default;
                return;
            }

            WeatherAtmosphere atmo = VfxPrimitives.SampleAtmosphere(map);
            cachedWindDir = atmo.WindDir;
            cachedWindSpeed = atmo.WindSpeed;
            cachedRainRate = atmo.RainRate;

            TickManager tm = Find.TickManager;
            bool isPaused = tm?.Paused ?? false;
            float speedMult = ComputeGameSpeedMult(tm);

            if (pinnedActive)
            {
                if (pinnedMap != map || !pinnedCell.InBounds(map))
                {
                    ClearPinnedProbe();
                }
                else
                {
                    Vector2 pinPos = new(pinnedCell.x + 0.5f, pinnedCell.z + 0.5f);
                    prevProbeMapId = map.uniqueID;
                    hasPrevCam = false;
                    smoothedCamVelXZ = Vector2.zero;
                    ActiveProbe = new AcousticProbe(
                        map,
                        pinPos,
                        Vector2.zero,
                        Vector2.zero,
                        1.6f,
                        0f,
                        135f * 135f,
                        isPaused,
                        speedMult,
                        true,
                        pinnedCell,
                        CellRect.SingleCell(pinnedCell),
                        1f);
                    return;
                }
            }

            CameraDriver cam = Find.CameraDriver;
            Vector2 camPosXZ;
            float zoomNorm;
            float zoomSize;
            float maxZoom;
            if (cam != null)
            {
                Vector3 realPos = GetCameraRealPos(cam);
                camPosXZ = new Vector2(realPos.x, realPos.z);
                zoomSize = cam.ZoomRootSize;
                maxZoom = Mathf.Max(60f, cam.config != null ? cam.config.sizeRange.max : 60f);
                zoomNorm = Mathf.Clamp01((zoomSize - 11f) / Mathf.Max(45f, maxZoom - 11f));
            }
            else
            {
                IntVec3 center = map.Center;
                camPosXZ = new Vector2(center.x + 0.5f, center.z + 0.5f);
                zoomSize = 24f;
                maxZoom = 65f;
                zoomNorm = 0.25f;
            }

            if (!hasPrevCam || prevProbeMapId != map.uniqueID)
            {
                prevCamPosXZ = camPosXZ;
                smoothedCamVelXZ = Vector2.zero;
                hasPrevCam = true;
                prevProbeMapId = map.uniqueID;
            }
            else if (realDt > 0.0005f)
            {
                Vector2 rawVel = (camPosXZ - prevCamPosXZ) / realDt;
                prevCamPosXZ = camPosXZ;
                if (rawVel.sqrMagnitude > 85f * 85f)
                {
                    // Camera jump / instant pan: reset velocity instead of injecting a fake Doppler spike.
                    smoothedCamVelXZ = Vector2.zero;
                }
                else
                {
                    float alpha = 1f - Mathf.Exp(-realDt * 12f);
                    smoothedCamVelXZ = Vector2.Lerp(smoothedCamVelXZ, rawVel, alpha);
                }
            }

            const float GroundZoomThreshold = 19f;
            float altT = zoomSize <= GroundZoomThreshold
                ? 0f
                : Mathf.Clamp01((zoomSize - GroundZoomThreshold) / Mathf.Max(25f, maxZoom - GroundZoomThreshold));
            float virtualHeight = Mathf.Lerp(1.6f, 28f, Mathf.Pow(altT, 0.85f));
            float cullRadius = Mathf.Lerp(95f, 195f, zoomNorm);
            Vector2 velDoppler = Vector2.ClampMagnitude(smoothedCamVelXZ * 0.35f, 35f);
            IntVec3 camCell = new IntVec3(
                Mathf.Clamp(Mathf.FloorToInt(camPosXZ.x), 0, map.Size.x - 1),
                0,
                Mathf.Clamp(Mathf.FloorToInt(camPosXZ.y), 0, map.Size.z - 1));

            bool sameMap = !hasPrevCam || prevProbeMapId == map.uniqueID;
            CellRect viewRect = cam != null ? cam.CurrentViewRect.ClipInsideMap(map) : CellRect.Empty;
            float rawViewIndoor = SampleViewportIndoorFraction(map, viewRect);
            if (!sameMap || realDt <= 0.0005f)
            {
                smoothedViewportIndoor = rawViewIndoor;
            }
            else
            {
                float viewAlpha = 1f - Mathf.Exp(-realDt * 10f);
                smoothedViewportIndoor = Mathf.Lerp(smoothedViewportIndoor, rawViewIndoor, viewAlpha);
            }

            ActiveProbe = new AcousticProbe(
                map,
                camPosXZ,
                smoothedCamVelXZ,
                velDoppler,
                virtualHeight,
                zoomNorm,
                cullRadius * cullRadius,
                isPaused,
                speedMult,
                false,
                camCell,
                viewRect,
                smoothedViewportIndoor);
        }

        public static int SubmitMovingEmitter(
            int handle,
            Map map,
            Vector2 posXZ,
            Vector2 velXZ,
            float height,
            AcousticClipKind clipKind,
            float baseVolume,
            float basePitch,
            float refDist,
            float maxDist,
            float dopplerScale,
            float priorityScore,
            float ttlRealSec)
        {
            if (map == null || clipKind == AcousticClipKind.None)
            {
                return 0;
            }

            float expireTime = Time.realtimeSinceStartup + Mathf.Max(0.05f, ttlRealSec);
            int mapId = map.uniqueID;
            int freeIdx = -1;
            int lowestIdx = -1;
            float lowestScore = float.MaxValue;

            if (handle != 0)
            {
                for (int i = 0; i < MaxMovingEmitters; i++)
                {
                    if (MovingEmitters[i].Active && MovingEmitters[i].Handle == handle)
                    {
                        WriteEmitter(ref MovingEmitters[i], handle, mapId, posXZ, velXZ, height, clipKind,
                            baseVolume, basePitch, refDist, maxDist, dopplerScale, priorityScore, expireTime);
                        return handle;
                    }
                }
            }

            for (int i = 0; i < MaxMovingEmitters; i++)
            {
                if (!MovingEmitters[i].Active)
                {
                    freeIdx = i;
                    break;
                }

                if (MovingEmitters[i].PriorityScore < lowestScore)
                {
                    lowestScore = MovingEmitters[i].PriorityScore;
                    lowestIdx = i;
                }
            }

            int targetIdx = freeIdx;
            if (targetIdx < 0)
            {
                if (lowestIdx < 0 || priorityScore <= lowestScore)
                {
                    return 0;
                }
                targetIdx = lowestIdx;
            }

            int assignedHandle = handle != 0 ? handle : AllocateHandle();
            WriteEmitter(ref MovingEmitters[targetIdx], assignedHandle, mapId, posXZ, velXZ, height, clipKind,
                baseVolume, basePitch, refDist, maxDist, dopplerScale, priorityScore, expireTime);
            return assignedHandle;
        }

        public static void ReleaseMovingEmitter(int handle)
        {
            if (handle == 0)
            {
                return;
            }

            for (int i = 0; i < MaxMovingEmitters; i++)
            {
                if (MovingEmitters[i].Active && MovingEmitters[i].Handle == handle)
                {
                    MovingEmitters[i] = default;
                }
            }
        }

        public static void EmitAcousticImpulse(
            Map map,
            Vector2 posXZ,
            float height,
            AcousticClipKind clipKind,
            float baseVolume,
            float basePitch,
            float refDist,
            float maxDist,
            float delaySec,
            bool applyOcclusion = true,
            byte priority = 100)
        {
            if (map == null || clipKind == AcousticClipKind.None)
            {
                return;
            }

            QueueImpulse(map.uniqueID, posXZ, height, clipKind, null, baseVolume, basePitch, refDist, maxDist,
                delaySec, applyOcclusion, priority);
        }

        public static void EmitDelayedSoundDef(
            Map map,
            Vector2 posXZ,
            SoundDef soundDef,
            float baseVolume,
            float basePitch,
            float refDist,
            float maxDist,
            float delaySec,
            bool applyOcclusion = true,
            byte priority = 90)
        {
            if (map == null || soundDef == null)
            {
                return;
            }

            QueueImpulse(map.uniqueID, posXZ, 1f, AcousticClipKind.None, soundDef, baseVolume, basePitch, refDist, maxDist,
                delaySec, applyOcclusion, priority);
        }

        public static void Step(float realDt, Action<AcousticImpulseState, AcousticModulation> onImpulseReady)
        {
            float clampedDt = Mathf.Clamp(realDt, 0f, 0.1f);
            UpdateProbe(clampedDt);

            AcousticProbe probe = ActiveProbe;
            float now = Time.realtimeSinceStartup;

            if (probe.Map == null)
            {
                return;
            }

            if (!probe.IsPaused && clampedDt > 0f && (blastDuckTarget > 0.001f || blastDuckLevel > 0.001f))
            {
                float rate = blastDuckTarget > blastDuckLevel ? 55f : 1.15f;
                blastDuckLevel += (blastDuckTarget - blastDuckLevel) * (1f - Mathf.Exp(-clampedDt * rate));
                blastDuckTarget *= Mathf.Exp(-clampedDt * 1.45f);
                if (blastDuckTarget < 0.002f) blastDuckTarget = 0f;
                if (blastDuckLevel < 0.002f) blastDuckLevel = 0f;
            }

            if (now >= nextFireScanRealTime)
            {
                nextFireScanRealTime = now + FireScanIntervalRealSec;
                ScanAndUpdateFireEmitters(probe, now);
            }

            int activeMapId = probe.Map.uniqueID;
            for (int i = 0; i < MaxMovingEmitters; i++)
            {
                if (!MovingEmitters[i].Active)
                {
                    continue;
                }

                if (MovingEmitters[i].MapId != activeMapId || now >= MovingEmitters[i].ExpireRealTime)
                {
                    MovingEmitters[i] = default;
                }
            }

            for (int i = 0; i < MaxImpulses; i++)
            {
                if (!Impulses[i].Active || Impulses[i].Dispatched)
                {
                    continue;
                }

                if (Impulses[i].MapId != activeMapId)
                {
                    Impulses[i] = default;
                    continue;
                }

                if (!probe.IsPaused)
                {
                    float speedScale = Mathf.Max(0.25f, Mathf.Min(probe.GameSpeedMult, 4f));
                    Impulses[i].ElapsedSec += clampedDt * speedScale;
                }

                if (Impulses[i].ElapsedSec >= Impulses[i].TriggerDelaySec)
                {
                    AcousticImpulseState imp = Impulses[i];
                    Impulses[i].Dispatched = true;
                    Impulses[i].Active = false;

                    if (onImpulseReady != null)
                    {
                        AcousticModulation mod = EvaluatePointAtProbe(
                            probe,
                            imp.PosXZ,
                            Vector2.zero,
                            imp.Height,
                            0f,
                            0.5f,
                            1.5f,
                            imp.RefDist,
                            imp.MaxDist,
                            imp.ApplyOcclusion,
                            imp.ClipKind == AcousticClipKind.DistantBassThump || imp.ClipKind == AcousticClipKind.HeavyHowitzerBlast || imp.ClipKind == AcousticClipKind.MuffledRumbleTail);

                        if (mod.Vacuum01 >= 0.55f &&
                            (imp.ClipKind == AcousticClipKind.SupersonicCrack ||
                             imp.ClipKind == AcousticClipKind.SubsonicBulletWhiz ||
                             imp.ClipKind == AcousticClipKind.GunshotCrackTail ||
                             imp.ClipKind == AcousticClipKind.ShellCasingClink ||
                             imp.ClipKind == AcousticClipKind.RicochetPing))
                        {
                            continue;
                        }

                        if (mod.VolumeMult > 0.002f)
                        {
                            onImpulseReady(imp, mod);
                        }
                    }
                }
            }
        }

        public static void ResetAll()
        {
            Array.Clear(MovingEmitters, 0, MaxMovingEmitters);
            Array.Clear(Impulses, 0, MaxImpulses);
            Array.Clear(OcclusionCache, 0, OcclusionCache.Length);
            fireCandidateCount = 0;
            nextFireScanRealTime = 0f;
            hasPrevCam = false;
            prevProbeMapId = -1;
            smoothedCamVelXZ = Vector2.zero;
            cachedProbeFrame = -1;
            cachedProbeMapId = -1;
            cachedProbeRoom = null;
            cachedProbeRoof = null;
            smoothedViewportIndoor = 0f;
            cachedViewIndoorFrame = -1;
            cachedViewIndoorMapId = -1;
            cachedViewRect = CellRect.Empty;
            cachedRawViewIndoor = 0f;
            blastDuckTarget = 0f;
            blastDuckLevel = 0f;
            ClearPinnedProbe();
            ActiveProbe = default;
        }

        public static float SmoothStep01(float edge0, float edge1, float x)
        {
            float t = Mathf.InverseLerp(edge0, edge1, x);
            return t * t * (3f - 2f * t);
        }

        private static float SampleViewportIndoorFraction(Map map, CellRect viewRect)
        {
            if (map == null || map.Disposed || viewRect.IsEmpty)
            {
                return 0f;
            }

            int frame = Time.frameCount;
            if (map.uniqueID == cachedViewIndoorMapId &&
                viewRect == cachedViewRect &&
                cachedViewIndoorFrame >= 0 &&
                (frame - cachedViewIndoorFrame) < 4)
            {
                return cachedRawViewIndoor;
            }

            RoofGrid roofGrid = map.roofGrid;
            int maxX = map.Size.x - 1;
            int maxZ = map.Size.z - 1;
            float sum = 0f;
            int count = 0;

            for (int iz = 0; iz < 3; iz++)
            {
                float tz = iz == 0 ? 0.20f : (iz == 1 ? 0.50f : 0.80f);
                int z = Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(viewRect.minZ, viewRect.maxZ, tz)), 0, maxZ);
                for (int ix = 0; ix < 3; ix++)
                {
                    float tx = ix == 0 ? 0.20f : (ix == 1 ? 0.50f : 0.80f);
                    int x = Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(viewRect.minX, viewRect.maxX, tx)), 0, maxX);
                    IntVec3 cell = new IntVec3(x, 0, z);
                    Room r = cell.GetRoom(map);
                    RoofDef roof = roofGrid?.RoofAt(cell);
                    if ((r != null && !r.PsychologicallyOutdoors) || (roof != null && roof.isThickRoof))
                    {
                        sum += 1f;
                    }
                    else if (roof != null)
                    {
                        sum += 0.5f;
                    }
                    count++;
                }
            }

            cachedViewIndoorFrame = frame;
            cachedViewIndoorMapId = map.uniqueID;
            cachedViewRect = viewRect;
            cachedRawViewIndoor = count > 0 ? sum / count : 0f;
            return cachedRawViewIndoor;
        }

        public static float ApplyViewportCutawayOcclusion(
            in AcousticProbe probe,
            Vector2 srcWorldPos,
            bool srcOutdoors,
            bool probeOutdoors,
            bool srcHasThickRoof,
            bool sameRoom,
            bool isExplosionOrImpact,
            float rawOcclusion)
        {
            if (probe.IsPinnedTile || rawOcclusion <= 0.001f)
            {
                return rawOcclusion;
            }

            float onScreen = probe.ComputeOnScreenVisibility(srcWorldPos, 7f);
            float viewportOpenness = Mathf.Clamp01(1f - probe.ViewportIndoorFraction);

            if (srcOutdoors && !probeOutdoors)
            {
                float centerMismatchRelief = Mathf.Clamp01(
                    SmoothStep01(0.20f, 0.65f, viewportOpenness) * 0.85f
                    + onScreen * 0.55f);

                if (isExplosionOrImpact && onScreen > 0.05f)
                {
                    float indoorBunkerLock = SmoothStep01(0.72f, 0.96f, probe.ViewportIndoorFraction);
                    float blastRelief = onScreen * (1f - indoorBunkerLock * 0.62f);
                    centerMismatchRelief = Mathf.Max(centerMismatchRelief, blastRelief);
                }

                return Mathf.Clamp01(rawOcclusion * (1f - centerMismatchRelief * 0.88f));
            }

            if (onScreen > 0.05f)
            {
                float cutawayFactor = isExplosionOrImpact ? 0.58f : 0.42f;
                if (srcHasThickRoof && !sameRoom)
                {
                    cutawayFactor *= 0.55f;
                }
                return Mathf.Clamp01(rawOcclusion * (1f - onScreen * cutawayFactor));
            }

            return rawOcclusion;
        }

        public static AcousticModulation EvaluatePointAtProbe(
            in AcousticProbe probe,
            Vector2 worldPos,
            Vector2 worldVel,
            float height = 1f,
            float dopplerScale = 1f,
            float minPitch = 0.65f,
            float maxPitch = 1.45f,
            float refDist = 28f,
            float maxDist = 115f,
            bool computeOcclusion = true,
            bool isExplosionOrImpact = false)
        {
            float dx = worldPos.x - probe.PosXZ.x;
            float dz = worldPos.y - probe.PosXZ.y;
            float dh = height - probe.VirtualHeight;

            float dist2DSq = dx * dx + dz * dz;
            float dist2D = Mathf.Sqrt(dist2DSq);
            float dist3D = Mathf.Sqrt(dist2DSq + dh * dh);

            float safeRef = Mathf.Max(1f, refDist);
            float safeMax = Mathf.Max(safeRef + 2f, maxDist);

            float windStr = Mathf.Clamp01(cachedWindSpeed / 2.2f);
            float downwindDot = (dist2D > 2f && windStr > 0.05f)
                ? ((-dx * cachedWindDir.x) + (-dz * cachedWindDir.y)) / dist2D
                : 0f;
            if (windStr > 0.05f && dist2D > 2f)
            {
                safeRef *= 1f + downwindDot * windStr * 0.22f;
                safeMax *= 1f + downwindDot * windStr * 0.18f;
            }

            if (dist3D >= safeMax)
            {
                return new AcousticModulation(1f, 0f, 0f, 450f, dist2D, dist3D, 1f);
            }

            float panWidth = Mathf.Lerp(14f, 44f, probe.ZoomNorm);
            float panStereo = Mathf.Clamp(dx / Mathf.Sqrt(dx * dx + panWidth * panWidth), -0.92f, 0.92f);

            float ratio = dist3D / safeRef;
            float rolloffExp = isExplosionOrImpact ? 0.90f : 1.05f;
            float rolloff = 1f / (1f + Mathf.Pow(ratio, rolloffExp));
            float edgeFade = 1f - SmoothStep01(safeMax * 0.82f, safeMax, dist3D);
            float volumeMult = Mathf.Clamp01(rolloff * edgeFade);
            if (!isExplosionOrImpact && cachedRainRate > 0.15f && dist3D > 18f)
            {
                volumeMult *= Mathf.Lerp(1f, 0.72f, cachedRainRate * SmoothStep01(18f, 75f, dist3D));
            }

            float windAirScale = (dist2D > 2f && windStr > 0.05f) ? (1f - downwindDot * windStr * 0.28f) : 1f;
            float rainExtraDecay = cachedRainRate * 0.0065f;

            float pitchMult = 1f;
            if (dopplerScale > 0.001f && dist3D > 0.05f &&
                (worldVel.sqrMagnitude > 0.001f || probe.VelDoppler.sqrMagnitude > 0.001f))
            {
                float invD = 1f / dist3D;
                float ux = dx * invD;
                float uz = dz * invD;
                float vApproach = ((probe.VelDoppler.x - worldVel.x) * ux + (probe.VelDoppler.y - worldVel.y) * uz) * dopplerScale;
                float vRel = Mathf.Clamp(vApproach, -DefaultSpeedOfSound * 0.45f, DefaultSpeedOfSound * 0.45f);
                pitchMult = Mathf.Clamp(DefaultSpeedOfSound / (DefaultSpeedOfSound - vRel), minPitch, maxPitch);
            }

            float occlusionFactor = 0f;
            float lowPassHz;
            AcousticEnvironmentKind env = AcousticEnvironmentKind.OpenOutdoor;
            float reverbWet = 0f;
            float reverbDecaySec = 0f;
            float echoDelayMs = 0f;
            float echoWet = 0f;
            float vacuum01 = 0f;

            if (computeOcclusion && probe.Map != null)
            {
                IntVec3 srcCell = WorldXZToBoundCell(probe.Map, worldPos);
                IntVec3 probeCell = probe.PinnedCell.InBounds(probe.Map)
                    ? probe.PinnedCell
                    : WorldXZToBoundCell(probe.Map, probe.PosXZ);

                ComputeOcclusionCore(
                    probe.Map,
                    probeCell,
                    srcCell,
                    dist3D,
                    in probe,
                    worldPos,
                    isExplosionOrImpact,
                    useViewportRelief: true,
                    out occlusionFactor,
                    out lowPassHz,
                    out float occGainMult,
                    out env,
                    out reverbWet,
                    out reverbDecaySec,
                    out echoDelayMs,
                    out echoWet,
                    out vacuum01,
                    probe.VirtualHeight);
                if (isExplosionOrImpact)
                {
                    // Low-frequency energy diffracts around walls and mountain corners instead of vanishing behind cover.
                    occGainMult = Mathf.Max(occGainMult, 0.52f);
                }
                volumeMult *= occGainMult;
                if (windAirScale > 1.01f)
                {
                    float upwindAirHz = Mathf.Clamp(22000f * Mathf.Exp(-dist3D * (0.015f * windAirScale + rainExtraDecay)), 460f, 22000f);
                    if (upwindAirHz < lowPassHz)
                    {
                        lowPassHz = upwindAirHz;
                    }
                }
            }
            else
            {
                float airDecay = (isExplosionOrImpact ? 0.022f : 0.014f) * windAirScale + rainExtraDecay;
                float airFloorHz = isExplosionOrImpact ? 460f : 580f;
                lowPassHz = Mathf.Clamp(22000f * Mathf.Exp(-dist3D * airDecay), airFloorHz, 22000f);
                if (probe.Map != null)
                {
                    IntVec3 srcCell = WorldXZToBoundCell(probe.Map, worldPos);
                    IntVec3 probeCell = probe.PinnedCell.InBounds(probe.Map)
                        ? probe.PinnedCell
                        : WorldXZToBoundCell(probe.Map, probe.PosXZ);
                    vacuum01 = Mathf.Clamp01(Mathf.Max(GetCellVacuum(probe.Map, probeCell), GetCellVacuum(probe.Map, srcCell) * 0.85f));
                    if (vacuum01 > 0.05f)
                    {
                        volumeMult *= Mathf.Lerp(1f, 0.08f, vacuum01);
                        lowPassHz = Mathf.Min(lowPassHz, Mathf.Lerp(22000f, 360f, vacuum01));
                    }
                }
            }

            if (isExplosionOrImpact)
            {
                float blastAirHz = Mathf.Clamp(22000f * Mathf.Exp(-dist3D * (0.022f * windAirScale + rainExtraDecay)), 460f, 22000f);
                if (blastAirHz < lowPassHz)
                {
                    lowPassHz = blastAirHz;
                }
            }

            return new AcousticModulation(
                pitchMult,
                volumeMult,
                panStereo,
                lowPassHz,
                dist2D,
                dist3D,
                occlusionFactor,
                env,
                reverbWet,
                reverbDecaySec,
                echoDelayMs,
                echoWet,
                vacuum01);
        }

        public static void SegmentCPA(Vector2 a, Vector2 b, Vector2 target, out float t01, out Vector2 closestPt, out float dist)
        {
            Vector2 ab = b - a;
            float lenSq = ab.sqrMagnitude;
            if (lenSq < 1e-8f)
            {
                t01 = 0f;
                closestPt = a;
                dist = Vector2.Distance(a, target);
                return;
            }

            t01 = Mathf.Clamp01(Vector2.Dot(target - a, ab) / lenSq);
            closestPt = a + ab * t01;
            dist = Vector2.Distance(closestPt, target);
        }

        public static float ComputePropagationDelay(
            in AcousticProbe probe,
            Vector2 worldPos,
            float speedOfSound = DefaultSpeedOfSound,
            float freeRadius = 14f,
            float maxDelaySec = 0.35f)
        {
            float dist = Vector2.Distance(probe.PosXZ, worldPos);
            if (dist <= freeRadius)
            {
                return 0f;
            }

            return Mathf.Clamp((dist - freeRadius) / Mathf.Max(20f, speedOfSound), 0f, maxDelaySec);
        }

        public static float GetCellVacuum(Map map, IntVec3 cell)
        {
            if (map == null || map.Disposed || !cell.InBounds(map))
            {
                return 0f;
            }

            if (!vacuumDelegateResolved)
            {
                vacuumDelegateResolved = true;
                try
                {
                    var m = HarmonyLib.AccessTools.Method(typeof(VacuumUtility), "GetVacuum", new[] { typeof(IntVec3), typeof(Map) });
                    if (m != null)
                    {
                        getVacuumDelegate = (Func<IntVec3, Map, float>)Delegate.CreateDelegate(typeof(Func<IntVec3, Map, float>), m);
                    }
                }
                catch
                {
                    getVacuumDelegate = null;
                }
            }

            if (getVacuumDelegate != null)
            {
                try
                {
                    return Mathf.Clamp01(getVacuumDelegate(cell, map));
                }
                catch
                {
                }
            }

            Room r = cell.GetRoom(map);
            return r != null && r.ExposedToSpace ? 1f : 0f;
        }

        public static void ComputeOcclusion(
            Map map,
            IntVec3 probeCell,
            IntVec3 srcCell,
            float dist3D,
            out float occlusionFactor,
            out float lowPassHz,
            out float gainMult)
        {
            ComputeOcclusion(
                map,
                probeCell,
                srcCell,
                dist3D,
                out occlusionFactor,
                out lowPassHz,
                out gainMult,
                out _,
                out _,
                out _,
                out _,
                out _,
                out _);
        }

        public static void ComputeOcclusion(
            Map map,
            IntVec3 probeCell,
            IntVec3 srcCell,
            float dist3D,
            out float occlusionFactor,
            out float lowPassHz,
            out float gainMult,
            out AcousticEnvironmentKind environment,
            out float reverbWet,
            out float reverbDecaySec,
            out float echoDelayMs,
            out float echoWet,
            out float vacuum01,
            float listenerHeight = 1.6f)
        {
            AcousticProbe emptyProbe = default;
            Vector2 srcWorld = new Vector2(srcCell.x + 0.5f, srcCell.z + 0.5f);
            ComputeOcclusionCore(
                map,
                probeCell,
                srcCell,
                dist3D,
                in emptyProbe,
                srcWorld,
                isExplosionOrImpact: false,
                useViewportRelief: false,
                out occlusionFactor,
                out lowPassHz,
                out gainMult,
                out environment,
                out reverbWet,
                out reverbDecaySec,
                out echoDelayMs,
                out echoWet,
                out vacuum01,
                listenerHeight);
        }

        private static void ComputeOcclusionCore(
            Map map,
            IntVec3 probeCell,
            IntVec3 srcCell,
            float dist3D,
            in AcousticProbe probe,
            Vector2 srcWorldPos,
            bool isExplosionOrImpact,
            bool useViewportRelief,
            out float occlusionFactor,
            out float lowPassHz,
            out float gainMult,
            out AcousticEnvironmentKind environment,
            out float reverbWet,
            out float reverbDecaySec,
            out float echoDelayMs,
            out float echoWet,
            out float vacuum01,
            float listenerHeight)
        {
            if (map == null || map.Disposed || !probeCell.InBounds(map) || !srcCell.InBounds(map))
            {
                occlusionFactor = 0f;
                lowPassHz = Mathf.Clamp(22000f * Mathf.Exp(-dist3D * 0.015f), 1100f, 22000f);
                gainMult = 1f;
                environment = AcousticEnvironmentKind.OpenOutdoor;
                reverbWet = 0f;
                reverbDecaySec = 0f;
                echoDelayMs = 0f;
                echoWet = 0f;
                vacuum01 = 0f;
                return;
            }

            int frame = Time.frameCount;
            float aerialFactor = SmoothStep01(4.5f, 14f, listenerHeight);
            int aerialBucket = Mathf.RoundToInt(aerialFactor * 20f);
            int probeKey = (probeCell.x << 12) ^ probeCell.z;
            int srcKey2x2 = ((srcCell.x >> 1) << 12) ^ (srcCell.z >> 1);
            byte blastFlag = (useViewportRelief ? (isExplosionOrImpact ? (byte)3 : (byte)2) : (byte)0);
            int cacheSlot = (int)((uint)(srcKey2x2 * 73856093 ^ probeKey * 19349663 ^ aerialBucket * 83492791 ^ (blastFlag * 2654435761u)) & 63u);

            ref OcclusionCacheEntry ce = ref OcclusionCache[cacheSlot];
            float occHz;
            float earlyEchoDelayMs;
            float earlyEchoWet;

            if (ce.Frame == frame &&
                ce.MapId == map.uniqueID &&
                ce.ProbeKey == probeKey &&
                ce.SrcKey2x2 == srcKey2x2 &&
                ce.AerialBucket == aerialBucket &&
                ce.BlastFlag == blastFlag)
            {
                occlusionFactor = ce.OcclusionFactor;
                gainMult = ce.GainMult;
                occHz = ce.OccHz;
                environment = ce.Environment;
                reverbWet = ce.ReverbWet;
                reverbDecaySec = ce.ReverbDecaySec;
                earlyEchoDelayMs = ce.EarlyEchoDelayMs;
                earlyEchoWet = ce.EarlyEchoWet;
                vacuum01 = ce.Vacuum01;
            }
            else
            {
                EnsureProbeRoomRoofCached(map, probeCell);
                Room probeRoom = cachedProbeRoom;
                bool probeOutdoors = cachedProbeOutdoors;
                RoofDef probeRoof = cachedProbeRoof;
                float probeVacuum = cachedProbeVacuum;

                Room srcRoom = srcCell.GetRoom(map);
                bool srcOutdoors = srcRoom == null || srcRoom.PsychologicallyOutdoors;
                RoofDef srcRoof = map.roofGrid.RoofAt(srcCell);
                float srcVacuum = GetCellVacuum(map, srcCell);
                vacuum01 = Mathf.Clamp01(Mathf.Max(probeVacuum, srcVacuum * 0.85f));

                // O(1) 3-tap midpoint wall & mountain thickness sampling along the 2D line of sight.
                float wallTaps = 0f;
                int thickRoofTaps = 0;
                EdificeGrid edifice = map.edificeGrid;
                RoofGrid roofs = map.roofGrid;
                int maxX = map.Size.x - 1;
                int maxZ = map.Size.z - 1;
                if (dist3D >= 2.5f && probeCell != srcCell)
                {
                    for (int tap = 1; tap <= 3; tap++)
                    {
                        float t = tap * 0.25f;
                        int tx = Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(probeCell.x, srcCell.x, t)), 0, maxX);
                        int tz = Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(probeCell.z, srcCell.z, t)), 0, maxZ);
                        IntVec3 tapCell = new(tx, 0, tz);

                        Building b = edifice?[tapCell];
                        if (b != null && b.def.Fillage == FillCategory.Full)
                        {
                            wallTaps += 1f;
                        }
                        RoofDef tapRoof = roofs?.RoofAt(tapCell);
                        if (tapRoof != null && tapRoof.isThickRoof)
                        {
                            thickRoofTaps++;
                        }
                    }
                }

                float occ = 0f;
                float extraGain = 1f;

                if (probeRoom != null && probeRoom == srcRoom)
                {
                    // Same room / enclosed chamber: zero wall occlusion unless pillars block direct path.
                    occ = wallTaps > 0 ? Mathf.Min(0.45f, wallTaps * 0.15f) : 0f;
                    extraGain = probeOutdoors ? 1f : 1.04f;
                }
                else if (!probeOutdoors && !srcOutdoors)
                {
                    // Two distinct enclosed rooms -> walls & doors between source and listener.
                    occ = 0.62f + wallTaps * 0.10f + thickRoofTaps * 0.06f;
                    if ((srcRoof != null && srcRoof.isThickRoof) || (probeRoof != null && probeRoof.isThickRoof))
                    {
                        occ = Mathf.Max(occ, 0.82f);
                    }
                }
                else if (probeOutdoors != srcOutdoors)
                {
                    // Across an indoor/outdoor threshold (roof + exterior wall).
                    bool thick = (!srcOutdoors && srcRoof != null && srcRoof.isThickRoof) ||
                                 (!probeOutdoors && probeRoof != null && probeRoof.isThickRoof);
                    bool anyRoof = (!srcOutdoors && srcRoof != null) || (!probeOutdoors && probeRoof != null);
                    float baseThresh = thick ? 0.68f : (anyRoof ? 0.46f : 0.38f);
                    occ = baseThresh + wallTaps * 0.09f + thickRoofTaps * 0.05f;
                }
                else
                {
                    // Both outdoors: walls/pillars or mountain overhangs along sightline still diffract/muffle.
                    occ = wallTaps * 0.16f + thickRoofTaps * 0.07f;
                    if (srcRoof != null || probeRoof != null)
                    {
                        float overhang = (srcRoof != null && srcRoof.isThickRoof) || (probeRoof != null && probeRoof.isThickRoof) ? 0.22f : 0.12f;
                        occ = Mathf.Max(occ, overhang);
                    }
                }

                if (aerialFactor > 0.01f)
                {
                    // Elevated camera looks down over roofs onto open terrain, while indoor/deep-mountain sources still muffle through ceilings.
                    float occAerial = srcOutdoors
                        ? (wallTaps * 0.05f + thickRoofTaps * 0.03f)
                        : ((srcRoof != null && srcRoof.isThickRoof ? 0.52f : 0.32f) + wallTaps * 0.04f);
                    occ = Mathf.Lerp(occ, occAerial, aerialFactor);
                }

                if (useViewportRelief)
                {
                    occ = ApplyViewportCutawayOcclusion(
                        in probe,
                        srcWorldPos,
                        srcOutdoors,
                        probeOutdoors,
                        srcRoof != null && srcRoof.isThickRoof,
                        probeRoom != null && probeRoom == srcRoom,
                        isExplosionOrImpact,
                        occ);
                }

                occlusionFactor = Mathf.Clamp01(occ);
                gainMult = Mathf.Lerp(1f, 0.22f, occlusionFactor) * extraGain;
                occHz = 22000f * Mathf.Pow(0.024f, occlusionFactor);

                earlyEchoDelayMs = 0f;
                earlyEchoWet = 0f;

                // Cavity classification for procedural reverb & slapback echo.
                bool anyThickRoof = (srcRoof != null && srcRoof.isThickRoof) ||
                                    (probeRoof != null && probeRoof.isThickRoof) ||
                                    thickRoofTaps >= 2;
                if (anyThickRoof)
                {
                    environment = AcousticEnvironmentKind.MountainCave;
                    reverbWet = 0.62f;
                    reverbDecaySec = 1.85f;
                }
                else if (srcRoom != null && !srcOutdoors)
                {
                    if (srcRoom.CellCount >= 55)
                    {
                        environment = AcousticEnvironmentKind.LargeHall;
                        reverbWet = 0.42f;
                        reverbDecaySec = 1.15f;
                        earlyEchoDelayMs = 85f;
                        earlyEchoWet = 0.14f;
                    }
                    else
                    {
                        environment = AcousticEnvironmentKind.SmallRoom;
                        reverbWet = 0.22f;
                        reverbDecaySec = 0.42f;
                    }
                }
                else if (probeRoom != null && !probeOutdoors)
                {
                    if (probeRoom.CellCount >= 55)
                    {
                        environment = AcousticEnvironmentKind.LargeHall;
                        reverbWet = 0.36f;
                        reverbDecaySec = 1.05f;
                        earlyEchoDelayMs = 85f;
                        earlyEchoWet = 0.12f;
                    }
                    else
                    {
                        environment = AcousticEnvironmentKind.SmallRoom;
                        reverbWet = 0.20f;
                        reverbDecaySec = 0.40f;
                    }
                }
                else
                {
                    environment = AcousticEnvironmentKind.OpenOutdoor;
                    reverbWet = 0f;
                    reverbDecaySec = 0f;

                    // 4-way street / cliff early slapback reflections around outdoor sources near buildings/rock faces.
                    if (srcOutdoors && edifice != null && aerialFactor < 0.75f)
                    {
                        int nearWalls = 0;
                        int rxP = Mathf.Min(maxX, srcCell.x + 5);
                        int rxM = Mathf.Max(0, srcCell.x - 5);
                        int rzP = Mathf.Min(maxZ, srcCell.z + 5);
                        int rzM = Mathf.Max(0, srcCell.z - 5);
                        Building bw0 = edifice[new IntVec3(rxP, 0, srcCell.z)];
                        if (bw0 != null && bw0.def.Fillage == FillCategory.Full) nearWalls++;
                        Building bw1 = edifice[new IntVec3(rxM, 0, srcCell.z)];
                        if (bw1 != null && bw1.def.Fillage == FillCategory.Full) nearWalls++;
                        Building bw2 = edifice[new IntVec3(srcCell.x, 0, rzP)];
                        if (bw2 != null && bw2.def.Fillage == FillCategory.Full) nearWalls++;
                        Building bw3 = edifice[new IntVec3(srcCell.x, 0, rzM)];
                        if (bw3 != null && bw3.def.Fillage == FillCategory.Full) nearWalls++;
                        if (nearWalls >= 1)
                        {
                            earlyEchoDelayMs = nearWalls >= 2 ? 28f : 46f;
                            earlyEchoWet = Mathf.Clamp(nearWalls * 0.085f, 0.08f, 0.26f) * (1f - aerialFactor * 0.65f);
                        }
                    }
                }

                if (aerialFactor > 0.01f && reverbWet > 0f && environment != AcousticEnvironmentKind.MountainCave)
                {
                    reverbWet *= (1f - aerialFactor * 0.55f);
                }

                ce.Frame = frame;
                ce.MapId = map.uniqueID;
                ce.ProbeKey = probeKey;
                ce.SrcKey2x2 = srcKey2x2;
                ce.AerialBucket = aerialBucket;
                ce.BlastFlag = blastFlag;
                ce.OcclusionFactor = occlusionFactor;
                ce.GainMult = gainMult;
                ce.OccHz = occHz;
                ce.Environment = environment;
                ce.ReverbWet = reverbWet;
                ce.ReverbDecaySec = reverbDecaySec;
                ce.EarlyEchoDelayMs = earlyEchoDelayMs;
                ce.EarlyEchoWet = earlyEchoWet;
                ce.Vacuum01 = vacuum01;
            }

            float airHz = Mathf.Clamp(22000f * Mathf.Exp(-dist3D * (0.015f + cachedRainRate * 0.0065f)), 460f, 22000f);
            lowPassHz = Mathf.Clamp(Mathf.Min(airHz, occHz), 400f, 22000f);

            if (environment == AcousticEnvironmentKind.MountainCave)
            {
                echoDelayMs = Mathf.Clamp(115f + dist3D * 1.4f, 115f, 320f);
                echoWet = 0.34f;
            }
            else if (environment == AcousticEnvironmentKind.OpenOutdoor)
            {
                float farEchoDelay = dist3D >= 28f ? Mathf.Clamp(95f + dist3D * 1.6f, 110f, 340f) : 0f;
                float farEchoWet = dist3D >= 28f ? Mathf.Clamp((dist3D - 28f) / 140f, 0f, 0.22f) : 0f;
                if (earlyEchoWet > farEchoWet)
                {
                    echoDelayMs = earlyEchoDelayMs;
                    echoWet = earlyEchoWet;
                }
                else
                {
                    echoDelayMs = farEchoDelay;
                    echoWet = farEchoWet;
                }
            }
            else
            {
                echoDelayMs = earlyEchoDelayMs;
                echoWet = earlyEchoWet;
            }

            if (vacuum01 > 0.05f)
            {
                gainMult *= Mathf.Lerp(1f, 0.08f, vacuum01);
                lowPassHz = Mathf.Min(lowPassHz, Mathf.Lerp(22000f, 360f, vacuum01));
                float airFactor = 1f - vacuum01;
                reverbWet *= airFactor;
                echoWet *= airFactor;
            }
        }

        private static void EnsureProbeRoomRoofCached(Map map, IntVec3 probeCell)
        {
            int frame = Time.frameCount;
            if (cachedProbeFrame == frame && cachedProbeMapId == map.uniqueID && cachedProbeCell == probeCell)
            {
                return;
            }

            cachedProbeFrame = frame;
            cachedProbeMapId = map.uniqueID;
            cachedProbeCell = probeCell;
            cachedProbeRoom = probeCell.GetRoom(map);
            cachedProbeOutdoors = cachedProbeRoom == null || cachedProbeRoom.PsychologicallyOutdoors;
            cachedProbeRoof = map.roofGrid.RoofAt(probeCell);
            cachedProbeVacuum = GetCellVacuum(map, probeCell);
        }

        private static void ScanAndUpdateFireEmitters(in AcousticProbe probe, float now)
        {
            if (!ImmersionModuleRegistry.IsEnabled("core.world_spatial_audio") ||
                !AcousticAudioRenderer.HasClip(AcousticClipKind.FireCrackleLoop))
            {
                ReleaseMovingEmitter(FireHandlePrimary);
                ReleaseMovingEmitter(FireHandleSecondary);
                return;
            }

            Map map = probe.Map;
            fireCandidateCount = 0;

            List<Thing> fires = map.listerThings?.ThingsOfDef(ThingDefOf.Fire);
            if (fires != null)
            {
                for (int i = 0; i < fires.Count; i++)
                {
                    if (fires[i] is Fire fire && fire.Spawned)
                    {
                        Vector2 pos = new(fire.Position.x + 0.5f, fire.Position.z + 0.5f);
                        float distSq = (pos - probe.PosXZ).sqrMagnitude;
                        if (distSq <= FireScanRadiusSq)
                        {
                            InsertFireCandidate(pos, Mathf.Clamp(fire.fireSize, 0.2f, 2.5f), distSq);
                        }
                    }
                }
            }

            // Keep FireCrackleLoop strictly for real open blazes (leave Campfire to RimWorld's authentic sampled sustainer).
            if (fireCandidateCount == 0)
            {
                ReleaseMovingEmitter(FireHandlePrimary);
                ReleaseMovingEmitter(FireHandleSecondary);
                return;
            }

            // Primary cluster centered around the nearest fire candidate.
            Vector2 anchor0 = FireCandidates[0].PosXZ;
            Vector2 sumPos0 = Vector2.zero;
            float sumWeight0 = 0f;
            int secondarySeedIdx = -1;

            for (int i = 0; i < fireCandidateCount; i++)
            {
                if ((FireCandidates[i].PosXZ - anchor0).sqrMagnitude <= 81f)
                {
                    float w = FireCandidates[i].Intensity;
                    sumPos0 += FireCandidates[i].PosXZ * w;
                    sumWeight0 += w;
                }
                else if (secondarySeedIdx < 0)
                {
                    secondarySeedIdx = i;
                }
            }

            Vector2 center0 = sumWeight0 > 0f ? sumPos0 / sumWeight0 : anchor0;
            float vol0 = Mathf.Clamp(0.12f + Mathf.Log(1f + sumWeight0, 2f) * 0.08f, 0.12f, 0.38f);
            float prio0 = Mathf.Max(0.1f, 32f - Mathf.Sqrt(FireCandidates[0].DistSq) * 0.5f + vol0 * 8f);
            SubmitMovingEmitter(
                FireHandlePrimary,
                map,
                center0,
                Vector2.zero,
                0.7f,
                AcousticClipKind.FireCrackleLoop,
                vol0,
                1f,
                7f,
                26f,
                0f,
                prio0,
                0.5f);

            if (secondarySeedIdx >= 0)
            {
                Vector2 anchor1 = FireCandidates[secondarySeedIdx].PosXZ;
                Vector2 sumPos1 = Vector2.zero;
                float sumWeight1 = 0f;
                for (int i = secondarySeedIdx; i < fireCandidateCount; i++)
                {
                    if ((FireCandidates[i].PosXZ - anchor0).sqrMagnitude > 81f &&
                        (FireCandidates[i].PosXZ - anchor1).sqrMagnitude <= 100f)
                    {
                        float w = FireCandidates[i].Intensity;
                        sumPos1 += FireCandidates[i].PosXZ * w;
                        sumWeight1 += w;
                    }
                }

                Vector2 center1 = sumWeight1 > 0f ? sumPos1 / sumWeight1 : anchor1;
                float vol1 = Mathf.Clamp(0.10f + Mathf.Log(1f + sumWeight1, 2f) * 0.07f, 0.10f, 0.30f);
                float prio1 = Mathf.Max(0.05f, 24f - Mathf.Sqrt(FireCandidates[secondarySeedIdx].DistSq) * 0.5f + vol1 * 6f);
                SubmitMovingEmitter(
                    FireHandleSecondary,
                    map,
                    center1,
                    Vector2.zero,
                    0.7f,
                    AcousticClipKind.FireCrackleLoop,
                    vol1,
                    0.96f,
                    7f,
                    26f,
                    0f,
                    prio1,
                    0.5f);
            }
            else
            {
                ReleaseMovingEmitter(FireHandleSecondary);
            }
        }

        private static void InsertFireCandidate(Vector2 posXZ, float intensity, float distSq)
        {
            if (fireCandidateCount < MaxFireCandidates)
            {
                int idx = fireCandidateCount++;
                FireCandidates[idx] = new FireCandidate { PosXZ = posXZ, Intensity = intensity, DistSq = distSq };
                while (idx > 0 && FireCandidates[idx].DistSq < FireCandidates[idx - 1].DistSq)
                {
                    (FireCandidates[idx - 1], FireCandidates[idx]) = (FireCandidates[idx], FireCandidates[idx - 1]);
                    idx--;
                }
                return;
            }

            if (distSq >= FireCandidates[MaxFireCandidates - 1].DistSq)
            {
                return;
            }

            int pos = MaxFireCandidates - 1;
            FireCandidates[pos] = new FireCandidate { PosXZ = posXZ, Intensity = intensity, DistSq = distSq };
            while (pos > 0 && FireCandidates[pos].DistSq < FireCandidates[pos - 1].DistSq)
            {
                (FireCandidates[pos - 1], FireCandidates[pos]) = (FireCandidates[pos], FireCandidates[pos - 1]);
                pos--;
            }
        }

        private static void QueueImpulse(
            int mapId,
            Vector2 posXZ,
            float height,
            AcousticClipKind clipKind,
            SoundDef fallbackSoundDef,
            float baseVolume,
            float basePitch,
            float refDist,
            float maxDist,
            float delaySec,
            bool applyOcclusion,
            byte priority)
        {
            int freeIdx = -1;
            int lowestIdx = -1;
            byte lowestPriority = byte.MaxValue;

            for (int i = 0; i < MaxImpulses; i++)
            {
                if (!Impulses[i].Active)
                {
                    freeIdx = i;
                    break;
                }

                if (Impulses[i].Priority < lowestPriority)
                {
                    lowestPriority = Impulses[i].Priority;
                    lowestIdx = i;
                }
            }

            int targetIdx = freeIdx;
            if (targetIdx < 0)
            {
                if (lowestIdx < 0 || priority < lowestPriority)
                {
                    return;
                }
                targetIdx = lowestIdx;
            }

            Impulses[targetIdx] = new AcousticImpulseState
            {
                Active = true,
                MapId = mapId,
                PosXZ = posXZ,
                Height = height,
                ElapsedSec = 0f,
                TriggerDelaySec = Mathf.Max(0f, delaySec),
                BaseVolume = baseVolume,
                BasePitch = basePitch,
                RefDist = refDist,
                MaxDist = maxDist,
                ClipKind = clipKind,
                FallbackSoundDef = fallbackSoundDef,
                ApplyOcclusion = applyOcclusion,
                Priority = priority,
                Dispatched = false
            };
        }

        private static void WriteEmitter(
            ref AcousticEmitterState slot,
            int handle,
            int mapId,
            Vector2 posXZ,
            Vector2 velXZ,
            float height,
            AcousticClipKind clipKind,
            float baseVolume,
            float basePitch,
            float refDist,
            float maxDist,
            float dopplerScale,
            float priorityScore,
            float expireTime)
        {
            slot.Active = true;
            slot.Handle = handle;
            slot.MapId = mapId;
            slot.PosXZ = posXZ;
            slot.VelXZ = velXZ;
            slot.Height = height;
            slot.ClipKind = clipKind;
            slot.BaseVolume = baseVolume;
            slot.BasePitch = basePitch;
            slot.RefDist = refDist;
            slot.MaxDist = maxDist;
            slot.DopplerScale = dopplerScale;
            slot.PriorityScore = priorityScore;
            slot.ExpireRealTime = expireTime;
        }

        private static int AllocateHandle()
        {
            int h = nextEmitterHandle++;
            if (nextEmitterHandle <= 0)
            {
                nextEmitterHandle = 1;
            }
            return h;
        }

        private static IntVec3 WorldXZToBoundCell(Map map, Vector2 posXZ)
        {
            return new IntVec3(
                Mathf.Clamp(Mathf.FloorToInt(posXZ.x), 0, map.Size.x - 1),
                0,
                Mathf.Clamp(Mathf.FloorToInt(posXZ.y), 0, map.Size.z - 1));
        }

        private static float ComputeGameSpeedMult(TickManager tm)
        {
            if (tm == null || tm.Paused)
            {
                return 0f;
            }

            return tm.CurTimeSpeed switch
            {
                TimeSpeed.Normal => 1f,
                TimeSpeed.Fast => 3f,
                TimeSpeed.Superfast => 6f,
                TimeSpeed.Ultrafast => 15f,
                _ => 1f
            };
        }
    }
}
