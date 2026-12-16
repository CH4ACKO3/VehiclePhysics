using System;
using System.Collections.Generic;
using CH4AcKO3.ImmersionCore.Vfx;
using RimWorld;
using UnityEngine;
using Verse;

namespace CH4AcKO3.ImmersionCore.Audio.Backends
{
    /// <summary>
    /// 2.5D raycast acoustic backend inspired by Sound Physics:
    /// zero-GC Amanatides-Woo 2D grid DDA material transmission, doorway/corner flank diffraction,
    /// and 8-direction 2-bounce cavity reverb &amp; early reflection estimation.
    /// </summary>
    public sealed class RaycastSoundPhysicsBackend : IAcousticBackend
    {
        private const int CacheSize = 128;
        private const int CacheMask = CacheSize - 1;
        private const int ReverbMaxRayCells = 18;
        private const float FlankOffsetCells = 3f;
        private const float FlankEnergyLeak = 0.45f;
        private const float FlankMinGainMult = 0.42f;

        private const float DoorClosedTransmission = 0.28f;
        private const float DoorReflectivity = 0.45f;
        private const float MetalTransmission = 0.14f;
        private const float MetalReflectivity = 0.85f;
        private const float RockTransmission = 0.16f;
        private const float RockReflectivity = 0.78f;
        private const float WoodOtherTransmission = 0.36f;
        private const float WoodOtherReflectivity = 0.42f;

        private static readonly int[] DirX = { 1, -1, 0, 0, 1, -1, 1, -1 };
        private static readonly int[] DirZ = { 0, 0, 1, -1, 1, 1, -1, -1 };
        private static readonly float[] DirStepLen =
        {
            1f, 1f, 1f, 1f,
            1.41421356f, 1.41421356f, 1.41421356f, 1.41421356f
        };

        private struct RaycastCacheEntry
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

        private readonly RaycastCacheEntry[] occlusionCache = new RaycastCacheEntry[CacheSize];

        private int cachedAtmoFrame = -1;
        private int cachedAtmoMapId = -1;
        private Vector2 cachedWindDir = new(0.92f, 0.39f);
        private float cachedWindSpeed = 0.5f;
        private float cachedRainRate;

        private int cachedProbeFrame = -1;
        private int cachedProbeMapId = -1;
        private IntVec3 cachedProbeCell = IntVec3.Invalid;
        private Room cachedProbeRoom;
        private RoofDef cachedProbeRoof;
        private bool cachedProbeOutdoors = true;
        private float cachedProbeVacuum;

        public AcousticBackendKind Kind => AcousticBackendKind.RaycastSoundPhysics;

        public string Id => "raycast_sound_physics";

        public string DisplayName => "2.5D 射线声学";

        public string Description =>
            "借鉴 Sound Physics 原理：基于 2D 网格 DDA 射线追踪墙体材质透射、门洞绕射漏声与 8 射线多反弹房室/峡谷混响估算。";

        public bool IsAvailable => true;

        public string StatusSummary => "就绪 · 2D 射线追踪";

        public void Initialize(string modRootDir)
        {
        }

        public void OnFrameUpdate(in AcousticProbe probe, float dt)
        {
            EnsureAtmosphereCached(probe.Map);
            if (probe.Map != null && !probe.Map.Disposed)
            {
                IntVec3 probeCell = ResolveProbeCell(probe.Map, in probe);
                EnsureProbeRoomRoofCached(probe.Map, probeCell);
            }
        }

        public void OnSyncNativeListener(in AcousticProbe probe)
        {
            WaylithNativeAudioBridge.SetNativeListener(probe.PosXZ, Mathf.Min(probe.VirtualHeight, 22f));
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
            EnsureAtmosphereCached(probe.Map);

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
                propagationDelaySec = 0.0;
                return new AcousticModulation(1f, 0f, 0f, 450f, dist2D, dist3D, 1f);
            }

            propagationDelaySec = (isExplosionOrImpact && dist2D > 24f)
                ? AcousticFieldSimulator.ComputePropagationDelay(
                    in probe,
                    worldPos,
                    AcousticFieldSimulator.DefaultSpeedOfSound,
                    24f,
                    0.35f)
                : 0.0;

            float panWidth = Mathf.Lerp(14f, 44f, probe.ZoomNorm);
            float panStereo = Mathf.Clamp(dx / Mathf.Sqrt(dx * dx + panWidth * panWidth), -0.92f, 0.92f);

            float ratio = dist3D / safeRef;
            float rolloffExp = isExplosionOrImpact ? 0.90f : 1.05f;
            float rolloff = 1f / (1f + Mathf.Pow(ratio, rolloffExp));
            float edgeFade = 1f - AcousticFieldSimulator.SmoothStep01(safeMax * 0.82f, safeMax, dist3D);
            float volumeMult = Mathf.Clamp01(rolloff * edgeFade);
            if (!isExplosionOrImpact && cachedRainRate > 0.15f && dist3D > 18f)
            {
                volumeMult *= Mathf.Lerp(
                    1f,
                    0.72f,
                    cachedRainRate * AcousticFieldSimulator.SmoothStep01(18f, 75f, dist3D));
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
                float vRel = Mathf.Clamp(
                    vApproach,
                    -AcousticFieldSimulator.DefaultSpeedOfSound * 0.45f,
                    AcousticFieldSimulator.DefaultSpeedOfSound * 0.45f);
                pitchMult = Mathf.Clamp(
                    AcousticFieldSimulator.DefaultSpeedOfSound / (AcousticFieldSimulator.DefaultSpeedOfSound - vRel),
                    minPitch,
                    maxPitch);
            }

            float occlusionFactor = 0f;
            float lowPassHz;
            AcousticEnvironmentKind env = AcousticEnvironmentKind.OpenOutdoor;
            float reverbWet = 0f;
            float reverbDecaySec = 0f;
            float echoDelayMs = 0f;
            float echoWet = 0f;
            float vacuum01 = 0f;

            if (computeOcclusion && probe.Map != null && !probe.Map.Disposed)
            {
                IntVec3 srcCell = WorldXZToBoundCell(probe.Map, worldPos);
                IntVec3 probeCell = ResolveProbeCell(probe.Map, in probe);

                ComputeRaycastAcoustics(
                    probe.Map,
                    probeCell,
                    srcCell,
                    dist3D,
                    in probe,
                    worldPos,
                    isExplosionOrImpact,
                    out occlusionFactor,
                    out lowPassHz,
                    out float occGainMult,
                    out env,
                    out reverbWet,
                    out reverbDecaySec,
                    out echoDelayMs,
                    out echoWet,
                    out vacuum01);

                volumeMult *= occGainMult;
                if (windAirScale > 1.01f)
                {
                    float upwindAirHz = Mathf.Clamp(
                        22000f * Mathf.Exp(-dist3D * (0.015f * windAirScale + rainExtraDecay)),
                        460f,
                        22000f);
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
                if (probe.Map != null && !probe.Map.Disposed)
                {
                    IntVec3 srcCell = WorldXZToBoundCell(probe.Map, worldPos);
                    IntVec3 probeCell = ResolveProbeCell(probe.Map, in probe);
                    vacuum01 = Mathf.Clamp01(Mathf.Max(
                        AcousticFieldSimulator.GetCellVacuum(probe.Map, probeCell),
                        AcousticFieldSimulator.GetCellVacuum(probe.Map, srcCell) * 0.85f));
                    if (vacuum01 > 0.05f)
                    {
                        volumeMult *= Mathf.Lerp(1f, 0.08f, vacuum01);
                        lowPassHz = Mathf.Min(lowPassHz, Mathf.Lerp(22000f, 360f, vacuum01));
                    }
                }
            }

            if (isExplosionOrImpact)
            {
                float blastAirHz = Mathf.Clamp(
                    22000f * Mathf.Exp(-dist3D * (0.022f * windAirScale + rainExtraDecay)),
                    460f,
                    22000f);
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
            Array.Clear(occlusionCache, 0, occlusionCache.Length);
            cachedAtmoFrame = -1;
            cachedAtmoMapId = -1;
            cachedWindDir = new Vector2(0.92f, 0.39f);
            cachedWindSpeed = 0.5f;
            cachedRainRate = 0f;
            cachedProbeFrame = -1;
            cachedProbeMapId = -1;
            cachedProbeCell = IntVec3.Invalid;
            cachedProbeRoom = null;
            cachedProbeRoof = null;
            cachedProbeOutdoors = true;
            cachedProbeVacuum = 0f;
        }

        private void ComputeRaycastAcoustics(
            Map map,
            IntVec3 probeCell,
            IntVec3 srcCell,
            float dist3D,
            in AcousticProbe probe,
            Vector2 srcWorldPos,
            bool isExplosionOrImpact,
            out float occlusionFactor,
            out float lowPassHz,
            out float gainMult,
            out AcousticEnvironmentKind environment,
            out float reverbWet,
            out float reverbDecaySec,
            out float echoDelayMs,
            out float echoWet,
            out float vacuum01)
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
            int mapId = map.uniqueID;
            float aerialFactor = AcousticFieldSimulator.SmoothStep01(4.5f, 14f, probe.VirtualHeight);
            int aerialBucket = Mathf.RoundToInt(aerialFactor * 20f);
            int probeKey = (probeCell.x << 12) ^ probeCell.z;
            int srcKey2x2 = ((srcCell.x >> 1) << 12) ^ (srcCell.z >> 1);
            byte blastFlag = isExplosionOrImpact ? (byte)1 : (byte)0;

            uint hash = (uint)srcKey2x2 * 73856093u
                ^ (uint)probeKey * 19349663u
                ^ (uint)aerialBucket * 83492791u
                ^ (blastFlag != 0 ? 0x9E3779B9u : 0u);
            int cacheSlot = (int)(hash & CacheMask);

            ref RaycastCacheEntry ce = ref occlusionCache[cacheSlot];
            float occHz;
            float earlyEchoDelayMs;
            float earlyEchoWet;

            if (ce.Frame == frame &&
                ce.MapId == mapId &&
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
                int mapSizeX = map.Size.x;
                int mapSizeZ = map.Size.z;
                EdificeGrid edifice = map.edificeGrid;
                Building[] edificeArr = edifice?.InnerArray;
                RoofGrid roofGrid = map.roofGrid;

                EnsureProbeRoomRoofCached(map, probeCell);
                Room probeRoom = cachedProbeRoom;
                bool probeOutdoors = cachedProbeOutdoors;
                RoofDef probeRoof = cachedProbeRoof;
                float probeVacuum = cachedProbeVacuum;

                Room srcRoom = srcCell.GetRoom(map);
                bool srcOutdoors = srcRoom == null || srcRoom.PsychologicallyOutdoors;
                RoofDef srcRoof = roofGrid?.RoofAt(srcCell.z * mapSizeX + srcCell.x);
                float srcVacuum = AcousticFieldSimulator.GetCellVacuum(map, srcCell);
                vacuum01 = Mathf.Clamp01(Mathf.Max(probeVacuum, srcVacuum * 0.85f));

                int blockedCount = 0;
                float transmission = 1f;
                int thickRoofTaps = 0;
                bool flankLeak = false;

                if (edificeArr != null && edificeArr.Length >= mapSizeX * mapSizeZ && probeCell != srcCell)
                {
                    blockedCount = TraceDirectRayDda(
                        edificeArr,
                        roofGrid,
                        mapSizeX,
                        probeCell.x,
                        probeCell.z,
                        srcCell.x,
                        srcCell.z,
                        out transmission,
                        out thickRoofTaps);

                    if (blockedCount >= 1 && blockedCount <= 2)
                    {
                        flankLeak = TryFindFlankCorridor(
                            edificeArr,
                            mapSizeX,
                            mapSizeZ,
                            probeCell.x,
                            probeCell.z,
                            srcCell.x,
                            srcCell.z);
                        if (flankLeak)
                        {
                            transmission = Mathf.Max(transmission, Mathf.Lerp(transmission, 1f, FlankEnergyLeak));
                        }
                    }
                }

                float rayOcc = blockedCount > 0
                    ? Mathf.Clamp01(1f - Mathf.Pow(Mathf.Clamp(transmission, 0.001f, 1f), 0.42f))
                    : 0f;

                if (flankLeak)
                {
                    rayOcc = Mathf.Min(rayOcc, 0.38f);
                }

                if (thickRoofTaps > 0 && blockedCount > 0 && probeRoom != srcRoom)
                {
                    rayOcc = Mathf.Clamp01(rayOcc + Mathf.Min(0.12f, thickRoofTaps * 0.03f));
                }

                if (aerialFactor > 0.01f)
                {
                    float occAerial = srcOutdoors
                        ? rayOcc * 0.24f
                        : Mathf.Max(
                            rayOcc * 0.55f,
                            (srcRoof != null && srcRoof.isThickRoof) ? 0.52f : 0.28f);
                    rayOcc = Mathf.Lerp(rayOcc, occAerial, aerialFactor);
                }

                rayOcc = AcousticFieldSimulator.ApplyViewportCutawayOcclusion(
                    in probe,
                    srcWorldPos,
                    srcOutdoors,
                    probeOutdoors,
                    srcRoof != null && srcRoof.isThickRoof,
                    probeRoom != null && probeRoom == srcRoom,
                    isExplosionOrImpact,
                    rayOcc);

                occlusionFactor = Mathf.Clamp01(rayOcc);
                gainMult = Mathf.Lerp(1f, 0.20f, occlusionFactor);
                if (flankLeak)
                {
                    gainMult = Mathf.Max(gainMult, FlankMinGainMult);
                }
                if (isExplosionOrImpact)
                {
                    // Bass energy diffracts around cover instead of vanishing behind walls.
                    gainMult = Mathf.Max(gainMult, 0.52f);
                }

                occHz = 22000f * Mathf.Pow(0.024f, occlusionFactor);
                if (flankLeak)
                {
                    occHz = Mathf.Max(occHz, 4200f);
                }

                EstimateCavityReverb(
                    edificeArr,
                    roofGrid,
                    mapSizeX,
                    mapSizeZ,
                    srcCell,
                    srcRoom,
                    srcOutdoors,
                    srcRoof,
                    probeRoom,
                    probeOutdoors,
                    probeRoof,
                    aerialFactor,
                    out environment,
                    out reverbWet,
                    out reverbDecaySec,
                    out earlyEchoDelayMs,
                    out earlyEchoWet);

                ce.Frame = frame;
                ce.MapId = mapId;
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

            float airHz = Mathf.Clamp(
                22000f * Mathf.Exp(-dist3D * (0.015f + cachedRainRate * 0.0065f)),
                460f,
                22000f);
            lowPassHz = Mathf.Clamp(Mathf.Min(airHz, occHz), 400f, 22000f);
            echoDelayMs = earlyEchoDelayMs;
            echoWet = earlyEchoWet;

            if (vacuum01 > 0.05f)
            {
                gainMult *= Mathf.Lerp(1f, 0.08f, vacuum01);
                lowPassHz = Mathf.Min(lowPassHz, Mathf.Lerp(22000f, 360f, vacuum01));
                float airFactor = 1f - vacuum01;
                reverbWet *= airFactor;
                echoWet *= airFactor;
            }
        }

        private static int TraceDirectRayDda(
            Building[] edificeArr,
            RoofGrid roofGrid,
            int mapSizeX,
            int x0,
            int z0,
            int x1,
            int z1,
            out float transmission,
            out int thickRoofTaps)
        {
            transmission = 1f;
            thickRoofTaps = 0;

            int dx = x1 - x0;
            int dz = z1 - z0;
            if (dx == 0 && dz == 0)
            {
                return 0;
            }

            int stepX = dx > 0 ? 1 : (dx < 0 ? -1 : 0);
            int stepZ = dz > 0 ? 1 : (dz < 0 ? -1 : 0);

            float tDeltaX = dx != 0 ? Mathf.Abs(1f / dx) : float.MaxValue;
            float tDeltaZ = dz != 0 ? Mathf.Abs(1f / dz) : float.MaxValue;
            float tMaxX = dx != 0 ? 0.5f * tDeltaX : float.MaxValue;
            float tMaxZ = dz != 0 ? 0.5f * tDeltaZ : float.MaxValue;

            int cx = x0;
            int cz = z0;
            int blockedCount = 0;
            int maxSteps = Mathf.Abs(dx) + Mathf.Abs(dz) + 2;

            for (int i = 0; i < maxSteps && (cx != x1 || cz != z1); i++)
            {
                if (cx != x1 && (cz == z1 || tMaxX < tMaxZ))
                {
                    tMaxX += tDeltaX;
                    cx += stepX;
                }
                else
                {
                    tMaxZ += tDeltaZ;
                    cz += stepZ;
                }

                if (cx == x1 && cz == z1)
                {
                    break;
                }

                int idx = cz * mapSizeX + cx;
                if (TryClassifyBlockingCell(edificeArr[idx], out float cellTrans, out _))
                {
                    blockedCount++;
                    transmission *= cellTrans;
                }

                if (roofGrid != null)
                {
                    RoofDef roof = roofGrid.RoofAt(idx);
                    if (roof != null && roof.isThickRoof)
                    {
                        thickRoofTaps++;
                    }
                }
            }

            return blockedCount;
        }

        private static bool TryFindFlankCorridor(
            Building[] edificeArr,
            int mapSizeX,
            int mapSizeZ,
            int x0,
            int z0,
            int x1,
            int z1)
        {
            float dx = x1 - x0;
            float dz = z1 - z0;
            float lenSq = dx * dx + dz * dz;
            if (lenSq < 4f)
            {
                return false;
            }

            float invLen = 1f / Mathf.Sqrt(lenSq);
            float perpX = -dz * invLen;
            float perpZ = dx * invLen;
            float midX = (x0 + x1) * 0.5f;
            float midZ = (z0 + z1) * 0.5f;

            int maxX = mapSizeX - 1;
            int maxZ = mapSizeZ - 1;

            int fx0 = Mathf.Clamp(Mathf.RoundToInt(midX + perpX * FlankOffsetCells), 0, maxX);
            int fz0 = Mathf.Clamp(Mathf.RoundToInt(midZ + perpZ * FlankOffsetCells), 0, maxZ);
            if (IsFlankPathClear(edificeArr, mapSizeX, x0, z0, fx0, fz0, x1, z1))
            {
                return true;
            }

            int fx1 = Mathf.Clamp(Mathf.RoundToInt(midX - perpX * FlankOffsetCells), 0, maxX);
            int fz1 = Mathf.Clamp(Mathf.RoundToInt(midZ - perpZ * FlankOffsetCells), 0, maxZ);
            return IsFlankPathClear(edificeArr, mapSizeX, x0, z0, fx1, fz1, x1, z1);
        }

        private static bool IsFlankPathClear(
            Building[] edificeArr,
            int mapSizeX,
            int x0,
            int z0,
            int fx,
            int fz,
            int x1,
            int z1)
        {
            if (TryClassifyBlockingCell(edificeArr[fz * mapSizeX + fx], out _, out _))
            {
                return false;
            }

            return IsSegmentClearDda(edificeArr, mapSizeX, x0, z0, fx, fz) &&
                   IsSegmentClearDda(edificeArr, mapSizeX, fx, fz, x1, z1);
        }

        private static bool IsSegmentClearDda(
            Building[] edificeArr,
            int mapSizeX,
            int x0,
            int z0,
            int x1,
            int z1)
        {
            int dx = x1 - x0;
            int dz = z1 - z0;
            if (dx == 0 && dz == 0)
            {
                return true;
            }

            int stepX = dx > 0 ? 1 : (dx < 0 ? -1 : 0);
            int stepZ = dz > 0 ? 1 : (dz < 0 ? -1 : 0);

            float tDeltaX = dx != 0 ? Mathf.Abs(1f / dx) : float.MaxValue;
            float tDeltaZ = dz != 0 ? Mathf.Abs(1f / dz) : float.MaxValue;
            float tMaxX = dx != 0 ? 0.5f * tDeltaX : float.MaxValue;
            float tMaxZ = dz != 0 ? 0.5f * tDeltaZ : float.MaxValue;

            int cx = x0;
            int cz = z0;
            int maxSteps = Mathf.Abs(dx) + Mathf.Abs(dz) + 2;

            for (int i = 0; i < maxSteps && (cx != x1 || cz != z1); i++)
            {
                if (cx != x1 && (cz == z1 || tMaxX < tMaxZ))
                {
                    tMaxX += tDeltaX;
                    cx += stepX;
                }
                else
                {
                    tMaxZ += tDeltaZ;
                    cz += stepZ;
                }

                if (cx == x1 && cz == z1)
                {
                    break;
                }

                if (TryClassifyBlockingCell(edificeArr[cz * mapSizeX + cx], out _, out _))
                {
                    return false;
                }
            }

            return true;
        }

        private static void EstimateCavityReverb(
            Building[] edificeArr,
            RoofGrid roofGrid,
            int mapSizeX,
            int mapSizeZ,
            IntVec3 srcCell,
            Room srcRoom,
            bool srcOutdoors,
            RoofDef srcRoof,
            Room probeRoom,
            bool probeOutdoors,
            RoofDef probeRoof,
            float aerialFactor,
            out AcousticEnvironmentKind environment,
            out float reverbWet,
            out float reverbDecaySec,
            out float earlyEchoDelayMs,
            out float earlyEchoWet)
        {
            int primaryHits = 0;
            int bounceHits = 0;
            int thickRoofHits = 0;
            float totalFreePath = 0f;
            float sumReflectivity = 0f;
            float minHitDist = float.MaxValue;

            if (edificeArr != null && edificeArr.Length >= mapSizeX * mapSizeZ)
            {
                for (int dir = 0; dir < 8; dir++)
                {
                    int dx = DirX[dir];
                    int dz = DirZ[dir];
                    float stepLen = DirStepLen[dir];

                    int cx = srcCell.x;
                    int cz = srcCell.z;
                    int prevX = cx;
                    int prevZ = cz;
                    float leg1Dist = 0f;
                    bool hitPrimary = false;

                    for (int step = 1; step <= ReverbMaxRayCells; step++)
                    {
                        cx += dx;
                        cz += dz;
                        if ((uint)cx >= (uint)mapSizeX || (uint)cz >= (uint)mapSizeZ)
                        {
                            break;
                        }

                        int idx = cz * mapSizeX + cx;
                        if (roofGrid != null)
                        {
                            RoofDef r = roofGrid.RoofAt(idx);
                            if (r != null && r.isThickRoof)
                            {
                                thickRoofHits++;
                            }
                        }

                        bool isDiag = dx != 0 && dz != 0;
                        bool cornerBlocked = false;
                        float cornerRefl = 0f;
                        int rx = -dx;
                        int rz = -dz;

                        if (isDiag)
                        {
                            bool bX = TryClassifyBlockingCell(edificeArr[prevZ * mapSizeX + (prevX + dx)], out _, out float reflX);
                            bool bZ = TryClassifyBlockingCell(edificeArr[(prevZ + dz) * mapSizeX + prevX], out _, out float reflZ);
                            if (bX && bZ)
                            {
                                cornerBlocked = true;
                                cornerRefl = Mathf.Max(reflX, reflZ);
                                rx = -dx;
                                rz = -dz;
                            }
                            else if (bX)
                            {
                                rx = -dx;
                                rz = dz;
                            }
                            else if (bZ)
                            {
                                rx = dx;
                                rz = -dz;
                            }
                        }

                        bool directBlocked = TryClassifyBlockingCell(edificeArr[idx], out _, out float hitRefl);
                        if (cornerBlocked || directBlocked)
                        {
                            hitPrimary = true;
                            primaryHits++;
                            sumReflectivity += cornerBlocked ? cornerRefl : hitRefl;

                            float hitDist = leg1Dist + stepLen * 0.5f;
                            if (hitDist < minHitDist)
                            {
                                minHitDist = hitDist;
                            }

                            // +1 primary reflection bounce using incident vector mirror.
                            int bx = prevX;
                            int bz = prevZ;
                            float leg2Dist = 0f;
                            int remaining = ReverbMaxRayCells - step;
                            for (int bStep = 1; bStep <= remaining; bStep++)
                            {
                                bx += rx;
                                bz += rz;
                                if ((uint)bx >= (uint)mapSizeX || (uint)bz >= (uint)mapSizeZ)
                                {
                                    break;
                                }

                                int bIdx = bz * mapSizeX + bx;
                                if (TryClassifyBlockingCell(edificeArr[bIdx], out _, out float bRefl))
                                {
                                    bounceHits++;
                                    sumReflectivity += bRefl;
                                    leg2Dist += stepLen * 0.5f;
                                    break;
                                }

                                leg2Dist += stepLen;
                            }

                            totalFreePath += leg1Dist + leg2Dist;
                            break;
                        }

                        leg1Dist += stepLen;
                        prevX = cx;
                        prevZ = cz;
                    }

                    if (!hitPrimary)
                    {
                        totalFreePath += leg1Dist;
                    }
                }
            }

            int totalHits = primaryHits + bounceHits;
            float avgReflectivity = totalHits > 0 ? (sumReflectivity / totalHits) : 0f;
            float avgFreePath = totalFreePath * 0.125f;
            float enclosure01 = primaryHits * 0.125f;

            bool isMountainCave = (srcRoof != null && srcRoof.isThickRoof) ||
                                  (probeRoof != null && probeRoof.isThickRoof) ||
                                  thickRoofHits >= 4;

            if (primaryHits > 0)
            {
                earlyEchoDelayMs = Mathf.Clamp(
                    (2f * minHitDist / AcousticFieldSimulator.DefaultSpeedOfSound) * 1000f,
                    18f,
                    130f);
                float echoStrength = Mathf.Clamp01(
                    (primaryHits * 0.11f + bounceHits * 0.04f) * (0.45f + 0.70f * avgReflectivity));
                earlyEchoWet = Mathf.Clamp(echoStrength * 0.32f, 0f, 0.32f);
            }
            else
            {
                earlyEchoDelayMs = 0f;
                earlyEchoWet = 0f;
            }

            if (isMountainCave)
            {
                environment = AcousticEnvironmentKind.MountainCave;
                float caveSize01 = Mathf.Clamp01(avgFreePath / 16f);
                float caveRefl = Mathf.Max(avgReflectivity, 0.68f);
                reverbWet = Mathf.Clamp(0.38f + enclosure01 * 0.22f + caveRefl * 0.14f, 0f, 0.72f);
                reverbDecaySec = Mathf.Clamp(0.95f + caveSize01 * 1.10f + caveRefl * 0.45f, 0.25f, 2.45f);
            }
            else if (enclosure01 >= 0.55f || (srcRoom != null && !srcOutdoors))
            {
                float size01 = Mathf.Clamp01(avgFreePath / 16f);
                bool isLarge = avgFreePath >= 8.5f || (srcRoom != null && !srcOutdoors && srcRoom.CellCount >= 55);
                environment = isLarge ? AcousticEnvironmentKind.LargeHall : AcousticEnvironmentKind.SmallRoom;
                reverbWet = Mathf.Clamp(
                    0.10f + enclosure01 * 0.34f + avgReflectivity * 0.20f + (isLarge ? 0.08f : 0f),
                    0f,
                    0.72f);
                reverbDecaySec = Mathf.Clamp(0.25f + size01 * 1.35f + avgReflectivity * 0.65f, 0.25f, 2.45f);
            }
            else if (probeRoom != null && !probeOutdoors)
            {
                bool isLarge = probeRoom.CellCount >= 55;
                environment = isLarge ? AcousticEnvironmentKind.LargeHall : AcousticEnvironmentKind.SmallRoom;
                reverbWet = Mathf.Clamp(0.16f + enclosure01 * 0.22f + avgReflectivity * 0.14f, 0f, 0.72f);
                reverbDecaySec = Mathf.Clamp(isLarge ? 0.95f : 0.40f, 0.25f, 2.45f);
            }
            else
            {
                environment = AcousticEnvironmentKind.OpenOutdoor;
                if (primaryHits >= 2)
                {
                    reverbWet = Mathf.Clamp((enclosure01 - 0.125f) * 0.42f * (0.4f + avgReflectivity), 0f, 0.26f);
                    reverbDecaySec = reverbWet >= 0.04f
                        ? Mathf.Clamp(0.30f + (avgFreePath / 18f) * 0.65f + avgReflectivity * 0.35f, 0.25f, 1.45f)
                        : 0f;
                }
                else
                {
                    reverbWet = 0f;
                    reverbDecaySec = 0f;
                }
            }

            if (aerialFactor > 0.01f)
            {
                if (environment != AcousticEnvironmentKind.MountainCave)
                {
                    reverbWet *= 1f - aerialFactor * 0.55f;
                }
                earlyEchoWet *= 1f - aerialFactor * 0.65f;
            }

            if (reverbWet < 0.04f)
            {
                reverbWet = 0f;
                reverbDecaySec = 0f;
            }
            else
            {
                reverbDecaySec = Mathf.Clamp(reverbDecaySec, 0.25f, 2.45f);
            }

            if (earlyEchoWet < 0.04f)
            {
                earlyEchoWet = 0f;
                earlyEchoDelayMs = 0f;
            }
        }

        private static bool TryClassifyBlockingCell(Building b, out float transmission, out float reflectivity)
        {
            if (b == null || b.def == null || b.def.Fillage != FillCategory.Full)
            {
                transmission = 1f;
                reflectivity = 0f;
                return false;
            }

            if (b is Building_Door door)
            {
                if (door.Open)
                {
                    transmission = 1f;
                    reflectivity = 0f;
                    return false;
                }

                transmission = DoorClosedTransmission;
                reflectivity = DoorReflectivity;
                return true;
            }

            ThingDef stuff = b.Stuff;
            if (IsMetallicBuilding(b, stuff))
            {
                transmission = MetalTransmission;
                reflectivity = MetalReflectivity;
                return true;
            }

            if (b.def.IsNonResourceNaturalRock || HasStuffCategory(stuff, StuffCategoryDefOf.Stony))
            {
                transmission = RockTransmission;
                reflectivity = RockReflectivity;
                return true;
            }

            transmission = WoodOtherTransmission;
            reflectivity = WoodOtherReflectivity;
            return true;
        }

        private static bool IsMetallicBuilding(Building b, ThingDef stuff)
        {
            if (stuff == ThingDefOf.Steel || stuff == ThingDefOf.Plasteel || HasStuffCategory(stuff, StuffCategoryDefOf.Metallic))
            {
                return true;
            }

            List<ThingDefCountClass> costs = b.def.costList;
            if (costs != null)
            {
                for (int i = 0; i < costs.Count; i++)
                {
                    ThingDef td = costs[i].thingDef;
                    if (td == ThingDefOf.Steel || td == ThingDefOf.Plasteel)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool HasStuffCategory(ThingDef stuff, StuffCategoryDef target)
        {
            List<StuffCategoryDef> cats = stuff?.stuffProps?.categories;
            if (cats == null || target == null)
            {
                return false;
            }

            for (int i = 0; i < cats.Count; i++)
            {
                if (cats[i] == target)
                {
                    return true;
                }
            }

            return false;
        }

        private void EnsureAtmosphereCached(Map map)
        {
            if (map == null || map.Disposed)
            {
                cachedAtmoFrame = -1;
                cachedAtmoMapId = -1;
                cachedWindDir = new Vector2(0.92f, 0.39f);
                cachedWindSpeed = 0.5f;
                cachedRainRate = 0f;
                return;
            }

            int frame = Time.frameCount;
            if (cachedAtmoFrame == frame && cachedAtmoMapId == map.uniqueID)
            {
                return;
            }

            WeatherAtmosphere atmo = VfxPrimitives.SampleAtmosphere(map);
            cachedWindDir = atmo.WindDir;
            cachedWindSpeed = atmo.WindSpeed;
            cachedRainRate = atmo.RainRate;
            cachedAtmoFrame = frame;
            cachedAtmoMapId = map.uniqueID;
        }

        private void EnsureProbeRoomRoofCached(Map map, IntVec3 probeCell)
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
            cachedProbeRoof = map.roofGrid?.RoofAt(probeCell);
            cachedProbeVacuum = AcousticFieldSimulator.GetCellVacuum(map, probeCell);
        }

        private static IntVec3 ResolveProbeCell(Map map, in AcousticProbe probe)
        {
            return probe.PinnedCell.InBounds(map)
                ? probe.PinnedCell
                : WorldXZToBoundCell(map, probe.PosXZ);
        }

        private static IntVec3 WorldXZToBoundCell(Map map, Vector2 posXZ)
        {
            return new IntVec3(
                Mathf.Clamp(Mathf.FloorToInt(posXZ.x), 0, map.Size.x - 1),
                0,
                Mathf.Clamp(Mathf.FloorToInt(posXZ.y), 0, map.Size.z - 1));
        }
    }
}
