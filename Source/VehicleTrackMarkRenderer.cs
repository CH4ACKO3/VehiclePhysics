using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    /// <summary>
    /// Chunked world-space Max-Blend persistent track-map (16x16 cells/chunk, 8 px/cell = 128x128, 16-bit depth):
    /// - Full-length rotated OBB tank tread rasterization: zero center split groove, seamless odometer-locked
    ///   cleats when driving straight, and smooth transition into wide skid-churn mud/rut bands during turns &amp; pivots.
    /// - Discrete Ackermann front/rear tire patches for wheeled &amp; two-wheeled vehicles.
    /// - Max-blend depth eliminates overlapping dark artifacting while fixed-rate global linear decay guarantees
    ///   chronological fading (older tracks recover earlier) and automatic chunk memory reclamation.
    /// - Sub-rectangle GPU upload throttling + precomputed LUTs keep Vulkan uploads &amp; CPU overhead minimal.
    /// </summary>
    [StaticConstructorOnStartup]
    internal static class VehicleTrackMarkRenderer
    {
        private const int ChunkCells = 16;
        private const int PixelsPerCell = 8;
        private const int TexSize = ChunkCells * PixelsPerCell; // 128x128 (64 KB RGBA32 per active chunk)
        private const int PixelCount = TexSize * TexSize;
        private const float BaseFullRecoveryTicks = 60000f; // ~1 in-game day from full depth to 0
        private const int MaxUploadsPerFrame = 1;
        private const float MinUploadIntervalSec = 0.08f;

        private const int MaxWakeMarks = 512;
        private const int WakeAlphaBuckets = 16;

        private static readonly byte[] AlphaLut = new byte[256];
        private static readonly float[] SinLut = new float[256];

        static VehicleTrackMarkRenderer()
        {
            AlphaLut[0] = 0;
            for (int i = 1; i < 256; i++)
            {
                float norm = i / 255f;
                AlphaLut[i] = (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Pow(norm, 1.35f) * 155f), 1, 255);
            }
            const float stepRad = (2f * Mathf.PI) / 256f;
            for (int i = 0; i < 256; i++)
            {
                SinLut[i] = Mathf.Sin(i * stepRad);
            }
        }

        private sealed class TrackChunk
        {
            public long Key;
            public Map Map;
            public int MapId;
            public int ChunkX;
            public int ChunkZ;
            public ushort[] Depth;
            public Color32[] Pixels;
            public Texture2D Tex;
            public Material Mat;
            public int LastDecayTick;
            public int NonZeroCount;
            public bool Dirty;
            public int DirtyMinX = TexSize;
            public int DirtyMaxX = -1;
            public int DirtyMinZ = TexSize;
            public int DirtyMaxZ = -1;
            public int InkMinZ = TexSize;
            public int InkMaxZ = -1;
            public float LastUploadRealTime = -10f;
        }

        private struct WakeMark
        {
            public Map Map;
            public Vector2 Pos;
            public float HeadingDeg;
            public float Width;
            public float Length;
            public int SpawnTick;
            public float LifeTicks;
            public float BaseAlpha;
            public bool Active;
        }

        private struct CachedCellSurface
        {
            public int StampId;
            public float MaxDepthNorm;
            public bool IsHardSurface;
            public byte R;
            public byte G;
            public byte B;
        }

        private static readonly Dictionary<long, TrackChunk> ChunkMap = new(64);
        private static readonly List<TrackChunk> ChunkList = new(64);
        private static readonly Dictionary<TerrainDef, bool> HardStoneOrPavedCache = new();
        private static readonly WakeMark[] WakeRing = new WakeMark[MaxWakeMarks];

        private static Color32[] subRectScratch = new Color32[4096];
        private static CachedCellSurface[] cellSurfaceScratch = new CachedCellSurface[64];
        private static int cellSurfaceStamp = 1;
        private static int decayCursor;
        private static int wakeWriteIndex;
        private static int activeWakeCount;

        private static bool gpuReady;
        private static Mesh chunkQuadMesh;
        private static Texture2D waterWakeTex;
        private static Material[] waterWakeMats;

        public static void ApplyPatches(Harmony harmony)
        {
            var mDraw = AccessTools.Method(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings));
            if (mDraw != null)
            {
                harmony.Patch(mDraw, postfix: new HarmonyMethod(typeof(VehicleTrackMarkRenderer), nameof(DrawDynamicThings_Postfix)));
            }
        }

        public static void ClearMap(Map map)
        {
            if (map == null)
            {
                return;
            }
            int mapId = map.uniqueID;
            for (int i = ChunkList.Count - 1; i >= 0; i--)
            {
                TrackChunk chunk = ChunkList[i];
                if (chunk == null || chunk.MapId == mapId || chunk.Map == map)
                {
                    DestroyChunkGpu(chunk);
                    if (chunk != null)
                    {
                        ChunkMap.Remove(chunk.Key);
                    }
                    int last = ChunkList.Count - 1;
                    ChunkList[i] = ChunkList[last];
                    ChunkList.RemoveAt(last);
                }
            }
            for (int i = 0; i < MaxWakeMarks; i++)
            {
                if (WakeRing[i].Active && WakeRing[i].Map == map)
                {
                    WakeRing[i].Active = false;
                    WakeRing[i].Map = null;
                    if (activeWakeCount > 0) activeWakeCount--;
                }
            }
        }

        public static void ClearAll()
        {
            for (int i = 0; i < ChunkList.Count; i++)
            {
                DestroyChunkGpu(ChunkList[i]);
            }
            ChunkList.Clear();
            ChunkMap.Clear();
            decayCursor = 0;

            for (int i = 0; i < MaxWakeMarks; i++)
            {
                WakeRing[i].Active = false;
                WakeRing[i].Map = null;
            }
            activeWakeCount = 0;
            wakeWriteIndex = 0;
        }

        private static void DestroyChunkGpu(TrackChunk chunk)
        {
            if (chunk == null) return;
            if (chunk.Mat != null)
            {
                UnityEngine.Object.Destroy(chunk.Mat);
                chunk.Mat = null;
            }
            if (chunk.Tex != null)
            {
                UnityEngine.Object.Destroy(chunk.Tex);
                chunk.Tex = null;
            }
        }

        private static long MakeChunkKey(int mapId, int cx, int cz)
        {
            unchecked
            {
                long m = (long)(mapId & 0xFFFFF);
                long x = (long)((cx + 32768) & 0x3FFFFF);
                long z = (long)((cz + 32768) & 0x3FFFFF);
                return (m << 44) | (x << 22) | z;
            }
        }

        private static TrackChunk GetOrCreateChunk(Map map, int cx, int cz, int curTick)
        {
            int mapId = map.uniqueID;
            long key = MakeChunkKey(mapId, cx, cz);
            if (ChunkMap.TryGetValue(key, out TrackChunk existing))
            {
                return existing;
            }

            TrackChunk chunk = new TrackChunk
            {
                Key = key,
                Map = map,
                MapId = mapId,
                ChunkX = cx,
                ChunkZ = cz,
                Depth = new ushort[PixelCount],
                Pixels = new Color32[PixelCount],
                LastDecayTick = curTick,
                NonZeroCount = 0,
                Dirty = false
            };
            ChunkMap[key] = chunk;
            ChunkList.Add(chunk);
            return chunk;
        }

        private static bool IsHardStoneOrPavedBase(TerrainDef tDef)
        {
            if (tDef == null) return false;
            if (HardStoneOrPavedCache.TryGetValue(tDef, out bool cached))
            {
                return cached;
            }
            string dn = tDef.defName ?? "";
            bool hard = tDef.layerable ||
                        dn.IndexOf("_Rough", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("_Smooth", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Stone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Rock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Granite", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Marble", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Slate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Limestone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Sandstone", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Basalt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Concrete", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Paved", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Asphalt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Tile", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Metal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        dn.IndexOf("Bridge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (tDef.fertility <= 0.01f &&
                         dn.IndexOf("Sand", StringComparison.OrdinalIgnoreCase) < 0 &&
                         dn.IndexOf("Mud", StringComparison.OrdinalIgnoreCase) < 0 &&
                         dn.IndexOf("Marsh", StringComparison.OrdinalIgnoreCase) < 0 &&
                         dn.IndexOf("Gravel", StringComparison.OrdinalIgnoreCase) < 0 &&
                         dn.IndexOf("Ice", StringComparison.OrdinalIgnoreCase) < 0);
            HardStoneOrPavedCache[tDef] = hard;
            return hard;
        }

        private static bool IsAsphaltOrConcrete(TerrainDef tDef)
        {
            if (tDef == null) return false;
            string dn = tDef.defName ?? "";
            return dn.IndexOf("Asphalt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   dn.IndexOf("Concrete", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   dn.IndexOf("Paved", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static void TryEmitVehicleMarks(
            VehiclePawn vehicle,
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            TerrainPhysicsSample terrainSample,
            Vector2 right,
            Vector2 forward,
            float stepDist,
            float yawDeltaRad,
            int curTick)
        {
            if (vehicle?.Map == null || stepDist <= 0.001f)
            {
                return;
            }

            Map map = vehicle.Map;
            bool isTracked = VehicleStatConverter.NativeDriveType(vehicle.VehicleDef) == VehicleDriveType.Tracked;
            bool twoWheeler = !isTracked && VehicleStatConverter.IsTwoWheeler(vehicle.VehicleDef);
            float lateralOff = twoWheeler ? 0f : p.HalfWidth * (isTracked ? 0.72f : 0.76f);

            // Clear legacy wet-shore fields; shoreline land trailing stays disabled.
            body.WetLeftDistRemaining = 0f;
            body.WetRightDistRemaining = 0f;
            body.WetTireDistRemaining = 0f;

            // Advance continuous per-side track odometers every motion step so cleats lock to world phase cleanly.
            float dFwd = Vector2.Dot(body.Pos - body.PrevPos, forward);
            float signedYawRad = Mathf.DeltaAngle(body.PrevHeadingDeg, body.HeadingDeg) * Mathf.Deg2Rad;
            body.LeftTrackOdometer += dFwd + signedYawRad * lateralOff;
            body.RightTrackOdometer += dFwd - signedYawRad * lateralOff;

            body.TrackStampDistAccum += stepDist;
            if (body.TrackStampDistAccum < 0.18f)
            {
                return;
            }
            body.TrackStampDistAccum = 0f;

            bool isDrifting = Mathf.Abs(body.LateralSpeed) > 0.72f;
            float omegaRad = body.YawRateDeg * Mathf.Deg2Rad;

            if (isTracked)
            {
                float trackHalfW = Mathf.Clamp(p.HalfWidth * 0.25f, 0.19f, 0.40f);
                float trackHalfL = Mathf.Max(0.45f, p.HalfLength * 0.74f);
                int subSteps = Mathf.Clamp(Mathf.CeilToInt(stepDist / 0.30f), 1, 2);

                for (int s = 1; s <= subSteps; s++)
                {
                    float t = s / (float)subSteps;
                    Vector2 subPos = Vector2.Lerp(body.PrevPos, body.Pos, t);
                    float subHead = Mathf.LerpAngle(body.PrevHeadingDeg, body.HeadingDeg, t);
                    VehicleOBBCollision.ComputeObbAxes(subHead, out Vector2 subRight, out Vector2 subFwd);

                    float leftSpeed = body.ForwardSpeed + omegaRad * lateralOff;
                    float rightSpeed = body.ForwardSpeed - omegaRad * lateralOff;

                    StampTrackBandObb(
                        map, subPos - subRight * lateralOff, subRight, subFwd,
                        trackHalfW, trackHalfL, isTracked: true, isDrifting,
                        body.LeftTrackOdometer, body.LateralSpeed, omegaRad, leftSpeed, curTick);

                    StampTrackBandObb(
                        map, subPos + subRight * lateralOff, subRight, subFwd,
                        trackHalfW, trackHalfL, isTracked: true, isDrifting,
                        body.RightTrackOdometer, body.LateralSpeed, omegaRad, rightSpeed, curTick);
                }

                // Water surface foam wakes along trailing points when driving through water
                float trailingSign = body.ForwardSpeed < -0.15f ? 1f : -1f;
                float longContact = p.HalfLength * 0.66f;
                TryPushWaterWake(map, body.Pos - right * lateralOff + forward * (trailingSign * longContact), body.HeadingDeg, trackHalfW * 2.2f, 0.56f, curTick);
                TryPushWaterWake(map, body.Pos + right * lateralOff + forward * (trailingSign * longContact), body.HeadingDeg, trackHalfW * 2.2f, 0.56f, curTick);
                return;
            }

            // Wheeled & two-wheeled vehicles keep natural Ackermann front/rear tire arcs
            float wheelHalfW = twoWheeler ? 0.11f : Mathf.Clamp(p.HalfWidth * 0.14f, 0.10f, 0.21f);
            float wheelHalfL = twoWheeler ? 0.20f : 0.22f;
            float wheelLongOff = p.HalfLength * 0.66f;
            int wSubSteps = Mathf.Clamp(Mathf.CeilToInt(stepDist / 0.24f), 1, 2);

            for (int s = 1; s <= wSubSteps; s++)
            {
                float t = s / (float)wSubSteps;
                Vector2 subPos = Vector2.Lerp(body.PrevPos, body.Pos, t);
                float subHead = Mathf.LerpAngle(body.PrevHeadingDeg, body.HeadingDeg, t);
                VehicleOBBCollision.ComputeObbAxes(subHead, out Vector2 subRight, out Vector2 subFwd);

                if (twoWheeler)
                {
                    StampWheelWithVelocity(map, body, subPos, subRight, subFwd, omegaRad, 0f, +wheelLongOff, wheelHalfW, wheelHalfL, isDrifting, body.LeftTrackOdometer, curTick);
                    StampWheelWithVelocity(map, body, subPos, subRight, subFwd, omegaRad, 0f, -wheelLongOff, wheelHalfW, wheelHalfL, isDrifting, body.LeftTrackOdometer, curTick);
                }
                else
                {
                    StampWheelWithVelocity(map, body, subPos, subRight, subFwd, omegaRad, -lateralOff, +wheelLongOff, wheelHalfW, wheelHalfL, isDrifting, body.LeftTrackOdometer, curTick);
                    StampWheelWithVelocity(map, body, subPos, subRight, subFwd, omegaRad, +lateralOff, +wheelLongOff, wheelHalfW, wheelHalfL, isDrifting, body.RightTrackOdometer, curTick);
                    StampWheelWithVelocity(map, body, subPos, subRight, subFwd, omegaRad, -lateralOff, -wheelLongOff, wheelHalfW, wheelHalfL, isDrifting, body.LeftTrackOdometer, curTick);
                    StampWheelWithVelocity(map, body, subPos, subRight, subFwd, omegaRad, +lateralOff, -wheelLongOff, wheelHalfW, wheelHalfL, isDrifting, body.RightTrackOdometer, curTick);
                }
            }

            float wTrailSign = body.ForwardSpeed < -0.15f ? 1f : -1f;
            if (twoWheeler)
            {
                TryPushWaterWake(map, body.Pos + forward * (wTrailSign * wheelLongOff), body.HeadingDeg, 0.36f, 0.54f, curTick);
            }
            else
            {
                TryPushWaterWake(map, body.Pos - right * lateralOff + forward * (wTrailSign * wheelLongOff), body.HeadingDeg, wheelHalfW * 2.5f, 0.54f, curTick);
                TryPushWaterWake(map, body.Pos + right * lateralOff + forward * (wTrailSign * wheelLongOff), body.HeadingDeg, wheelHalfW * 2.5f, 0.54f, curTick);
            }
        }

        private static void StampWheelWithVelocity(
            Map map,
            VehiclePhysicsBody body,
            Vector2 subPos,
            Vector2 subRight,
            Vector2 subFwd,
            float omegaRad,
            float latOff,
            float longOff,
            float halfW,
            float halfL,
            bool isDrifting,
            float odometer,
            int curTick)
        {
            Vector2 ptPos = subPos + subRight * latOff + subFwd * longOff;
            Vector2 rotVel = omegaRad * (subRight * longOff - subFwd * latOff);
            Vector2 ptVel = body.Velocity + rotVel;

            Vector2 wFwd = ptVel.sqrMagnitude > 0.04f ? ptVel.normalized : subFwd;
            if (Vector2.Dot(wFwd, subFwd) < 0f) wFwd = -wFwd;
            Vector2 wRight = new Vector2(wFwd.y, -wFwd.x);

            StampTrackBandObb(
                map, ptPos, wRight, wFwd,
                halfW, halfL, isTracked: false, isDrifting,
                odometer, body.LateralSpeed, omegaRad: 0f, Vector2.Dot(ptVel, wFwd), curTick);
        }

        private static float FastSinTurns(float turns)
        {
            int idx = Mathf.FloorToInt(turns * 256f) & 255;
            return SinLut[idx];
        }

        private static void StampTrackBandObb(
            Map map,
            Vector2 center,
            Vector2 right,
            Vector2 forward,
            float halfW,
            float halfL,
            bool isTracked,
            bool isDrifting,
            float odometer,
            float baseLateralSpeed,
            float omegaRad,
            float sideForwardSpeed,
            int curTick)
        {
            float padW = halfW + 0.12f;
            float padL = halfL + 0.12f;
            float extX = Mathf.Abs(right.x) * padW + Mathf.Abs(forward.x) * padL;
            float extZ = Mathf.Abs(right.y) * padW + Mathf.Abs(forward.y) * padL;

            int minPx = Mathf.Max(0, Mathf.FloorToInt((center.x - extX) * PixelsPerCell));
            int maxPx = Mathf.Min(map.Size.x * PixelsPerCell - 1, Mathf.CeilToInt((center.x + extX) * PixelsPerCell));
            int minPz = Mathf.Max(0, Mathf.FloorToInt((center.y - extZ) * PixelsPerCell));
            int maxPz = Mathf.Min(map.Size.z * PixelsPerCell - 1, Mathf.CeilToInt((center.y + extZ) * PixelsPerCell));

            if (minPx > maxPx || minPz > maxPz)
            {
                return;
            }

            int minCx = minPx / PixelsPerCell;
            int maxCx = maxPx / PixelsPerCell;
            int minCz = minPz / PixelsPerCell;
            int maxCz = maxPz / PixelsPerCell;
            int gridW = maxCx - minCx + 1;
            int gridH = maxCz - minCz + 1;
            int needed = gridW * gridH;
            if (needed > cellSurfaceScratch.Length)
            {
                cellSurfaceScratch = new CachedCellSurface[Mathf.NextPowerOfTwo(needed)];
            }
            int stampId = ++cellSurfaceStamp;
            if (stampId == int.MaxValue)
            {
                Array.Clear(cellSurfaceScratch, 0, cellSurfaceScratch.Length);
                cellSurfaceStamp = stampId = 1;
            }

            float invHalfW = 1f / Mathf.Max(0.05f, halfW);
            float invHalfL = 1f / Mathf.Max(0.05f, halfL);
            float sideAbsSpd = Mathf.Abs(sideForwardSpeed);

            TrackChunk cachedChunk = null;
            int cachedChunkX = int.MinValue;
            int cachedChunkZ = int.MinValue;

            const float invCellPx = 1f / PixelsPerCell;
            const float invCleatPitch = 1f / 0.26f;
            const float invTirePitch = 1f / 0.22f;

            for (int pz = minPz; pz <= maxPz; pz++)
            {
                float worldZ = (pz + 0.5f) * invCellPx;
                int cz = pz / PixelsPerCell;
                int chunkZ = cz / ChunkCells;
                int localZPx = pz - chunkZ * TexSize;

                for (int px = minPx; px <= maxPx; px++)
                {
                    float worldX = (px + 0.5f) * invCellPx;
                    Vector2 rel = new Vector2(worldX - center.x, worldZ - center.y);
                    float lx = Vector2.Dot(rel, right);
                    float lz = Vector2.Dot(rel, forward);

                    float ax = Mathf.Abs(lx) * invHalfW;
                    float az = Mathf.Abs(lz) * invHalfL;
                    if (ax >= 1f || az >= 1f)
                    {
                        continue;
                    }

                    int cx = px / PixelsPerCell;
                    int scratchIdx = (cz - minCz) * gridW + (cx - minCx);
                    ref CachedCellSurface surf = ref cellSurfaceScratch[scratchIdx];
                    if (surf.StampId != stampId)
                    {
                        surf.StampId = stampId;
                        SampleCellSurface(map, cx, cz, isTracked, isDrifting, ref surf);
                    }
                    if (surf.MaxDepthNorm <= 0.005f)
                    {
                        continue;
                    }

                    float edgeU = Mathf.Clamp01((1f - ax) * 4.5f);
                    float edgeV = Mathf.Clamp01((1f - az) * 5.0f);
                    float mask = edgeU * edgeV;

                    float pattern;
                    float slipBoost = 1f;
                    if (isTracked)
                    {
                        float vLatLocal = baseLateralSpeed + omegaRad * lz;
                        float slip = Mathf.Clamp01(Mathf.Abs(vLatLocal) / (sideAbsSpd + 0.55f));
                        float cleat = 0.72f + 0.28f * FastSinTurns((lz - odometer) * invCleatPitch);
                        pattern = Mathf.Lerp(cleat, 1.0f, slip * 0.90f);
                        if (!surf.IsHardSurface && ax > 0.74f && slip > 0.15f)
                        {
                            pattern = Mathf.Min(1.12f, pattern + 0.12f * slip);
                        }
                        slipBoost = surf.IsHardSurface ? 1f : (1f + slip * 0.24f);
                    }
                    else
                    {
                        pattern = 0.78f + 0.22f * FastSinTurns(((lz - odometer) * invTirePitch) - ax * 0.22f);
                    }

                    float finalNorm = Mathf.Clamp01(surf.MaxDepthNorm * mask * pattern * slipBoost);
                    ushort targetDepth = (ushort)Mathf.RoundToInt(finalNorm * 65535f);
                    if (targetDepth == 0)
                    {
                        continue;
                    }

                    int chunkX = cx / ChunkCells;
                    if (cachedChunk == null || cachedChunkX != chunkX || cachedChunkZ != chunkZ)
                    {
                        cachedChunkX = chunkX;
                        cachedChunkZ = chunkZ;
                        cachedChunk = GetOrCreateChunk(map, chunkX, chunkZ, curTick);
                    }

                    int localXPx = px - chunkX * TexSize;
                    int pixIdx = localZPx * TexSize + localXPx;

                    ushort prev = cachedChunk.Depth[pixIdx];
                    if (targetDepth > prev)
                    {
                        if (prev == 0)
                        {
                            cachedChunk.NonZeroCount++;
                        }
                        cachedChunk.Depth[pixIdx] = targetDepth;
                        cachedChunk.Pixels[pixIdx] = new Color32(surf.R, surf.G, surf.B, AlphaLut[targetDepth >> 8]);
                        cachedChunk.Dirty = true;
                        if (localXPx < cachedChunk.DirtyMinX) cachedChunk.DirtyMinX = localXPx;
                        if (localXPx > cachedChunk.DirtyMaxX) cachedChunk.DirtyMaxX = localXPx;
                        if (localZPx < cachedChunk.DirtyMinZ) cachedChunk.DirtyMinZ = localZPx;
                        if (localZPx > cachedChunk.DirtyMaxZ) cachedChunk.DirtyMaxZ = localZPx;
                        if (localZPx < cachedChunk.InkMinZ) cachedChunk.InkMinZ = localZPx;
                        if (localZPx > cachedChunk.InkMaxZ) cachedChunk.InkMaxZ = localZPx;
                    }
                }
            }
        }

        private static void SampleCellSurface(
            Map map,
            int cellX,
            int cellZ,
            bool isTracked,
            bool isDrifting,
            ref CachedCellSurface outSurf)
        {
            outSurf.IsHardSurface = false;
            IntVec3 cell = new IntVec3(cellX, 0, cellZ);
            TerrainDef tDef = map.terrainGrid.TerrainAt(cell);

            if (tDef != null && tDef.IsWater)
            {
                string wdn = tDef.defName ?? "";
                bool isDeep = wdn.IndexOf("Deep", StringComparison.OrdinalIgnoreCase) >= 0;
                float shoreDist = isDeep ? 99f : EstimateDistanceToDryShore(map, new Vector2(cellX + 0.5f, cellZ + 0.5f), maxRadiusCells: 4);
                if (!isDeep && shoreDist <= 3.1f)
                {
                    float visibility = Mathf.Clamp01(1f - shoreDist / 3.1f);
                    outSurf.MaxDepthNorm = Mathf.Lerp(0.18f, isTracked ? 0.52f : 0.42f, visibility);
                    outSurf.R = 38;
                    outSurf.G = 61;
                    outSurf.B = 69;
                }
                else
                {
                    outSurf.MaxDepthNorm = 0f;
                }
                return;
            }

            float snowDepth = map.snowGrid != null ? map.snowGrid.GetDepth(cell) : 0f;
            if (snowDepth > 0.12f)
            {
                outSurf.MaxDepthNorm = Mathf.Lerp(0.55f, 0.85f, Mathf.Clamp01(snowDepth));
                outSurf.R = 62;
                outSurf.G = 74;
                outSurf.B = 88;
                return;
            }

            if (IsHardStoneOrPavedBase(tDef))
            {
                outSurf.IsHardSurface = true;
                if (isTracked)
                {
                    outSurf.MaxDepthNorm = isDrifting ? 0.22f : 0.12f;
                    outSurf.R = 96;
                    outSurf.G = 94;
                    outSurf.B = 90;
                }
                else if (isDrifting)
                {
                    if (IsAsphaltOrConcrete(tDef))
                    {
                        outSurf.MaxDepthNorm = 0.24f;
                        outSurf.R = 66;
                        outSurf.G = 66;
                        outSurf.B = 68;
                    }
                    else
                    {
                        outSurf.MaxDepthNorm = 0.16f;
                        outSurf.R = 84;
                        outSurf.G = 82;
                        outSurf.B = 80;
                    }
                }
                else
                {
                    outSurf.MaxDepthNorm = 0f;
                }
                return;
            }

            string dn = tDef?.defName ?? "";
            if (dn.IndexOf("Sand", StringComparison.OrdinalIgnoreCase) >= 0 ||
                dn.IndexOf("Dune", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                outSurf.MaxDepthNorm = isDrifting ? 0.78f : 0.62f;
                outSurf.R = 78;
                outSurf.G = 60;
                outSurf.B = 38;
                return;
            }

            if ((tDef != null && tDef.pathCost >= 10) ||
                dn.IndexOf("Mud", StringComparison.OrdinalIgnoreCase) >= 0 ||
                dn.IndexOf("Marsh", StringComparison.OrdinalIgnoreCase) >= 0 ||
                dn.IndexOf("Bog", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                outSurf.MaxDepthNorm = isDrifting ? 0.94f : 0.84f;
                outSurf.R = 30;
                outSurf.G = 22;
                outSurf.B = 15;
                return;
            }

            outSurf.MaxDepthNorm = isDrifting ? 0.58f : 0.44f;
            outSurf.R = 52;
            outSurf.G = 42;
            outSurf.B = 31;
        }

        private static void TryPushWaterWake(Map map, Vector2 pos, float headingDeg, float width, float length, int curTick)
        {
            IntVec3 cell = new IntVec3(
                Mathf.Clamp(Mathf.FloorToInt(pos.x), 0, map.Size.x - 1),
                0,
                Mathf.Clamp(Mathf.FloorToInt(pos.y), 0, map.Size.z - 1));
            TerrainDef tDef = map.terrainGrid.TerrainAt(cell);
            if (tDef == null || !tDef.IsWater)
            {
                return;
            }

            string wdn = tDef.defName ?? "";
            bool isDeep = wdn.IndexOf("Deep", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isMoving = wdn.IndexOf("Moving", StringComparison.OrdinalIgnoreCase) >= 0;

            ref WakeMark m = ref WakeRing[wakeWriteIndex];
            if (!m.Active) activeWakeCount++;
            m.Map = map;
            m.Pos = pos;
            m.HeadingDeg = headingDeg;
            m.Width = width;
            m.Length = length;
            m.SpawnTick = curTick;
            m.LifeTicks = isMoving ? 180f : 300f;
            m.BaseAlpha = isDeep ? 0.30f : 0.24f;
            m.Active = true;

            wakeWriteIndex++;
            if (wakeWriteIndex >= MaxWakeMarks) wakeWriteIndex = 0;
        }

        private static float EstimateDistanceToDryShore(Map map, Vector2 pos, int maxRadiusCells)
        {
            int cx = Mathf.FloorToInt(pos.x);
            int cz = Mathf.FloorToInt(pos.y);
            float bestSq = (maxRadiusCells + 1f) * (maxRadiusCells + 1f);
            for (int dz = -maxRadiusCells; dz <= maxRadiusCells; dz++)
            {
                int z = cz + dz;
                if (z < 0 || z >= map.Size.z) continue;
                for (int dx = -maxRadiusCells; dx <= maxRadiusCells; dx++)
                {
                    int x = cx + dx;
                    if (x < 0 || x >= map.Size.x) continue;
                    TerrainDef td = map.terrainGrid.TerrainAt(new IntVec3(x, 0, z));
                    if (td == null || td.IsWater) continue;
                    float ox = (x + 0.5f) - pos.x;
                    float oz = (z + 0.5f) - pos.y;
                    float dSq = ox * ox + oz * oz;
                    if (dSq < bestSq) bestSq = dSq;
                }
            }
            return Mathf.Max(0f, Mathf.Sqrt(bestSq) - 0.5f);
        }

        private static void EnsureGpuResourcesMainThread()
        {
            if (gpuReady) return;
            gpuReady = true;

            chunkQuadMesh = new Mesh
            {
                name = "SmoothVehicle_TrackChunkQuad",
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
            chunkQuadMesh.RecalculateNormals();
            chunkQuadMesh.RecalculateBounds();

            waterWakeTex = BuildWaterWakeTexture();
            waterWakeMats = new Material[WakeAlphaBuckets];
            for (int i = 0; i < WakeAlphaBuckets; i++)
            {
                float u = i / (float)(WakeAlphaBuckets - 1);
                float a = Mathf.Lerp(0.006f, 0.36f, u * u);
                waterWakeMats[i] = new Material(ShaderDatabase.Transparent)
                {
                    mainTexture = waterWakeTex,
                    color = new Color(0.76f, 0.88f, 0.92f, a)
                };
            }
        }

        private static Texture2D BuildWaterWakeTexture()
        {
            const int sz = 32;
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.RGBA32, false)
            {
                name = "SmoothVehicle_WaterWake",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            for (int y = 0; y < sz; y++)
            {
                float v = (y + 0.5f) / sz;
                float vFade = Mathf.Clamp01(Mathf.Min(v, 1f - v) * 4.8f);
                for (int x = 0; x < sz; x++)
                {
                    float u = (x + 0.5f) / sz;
                    float lat = Mathf.Abs(u - 0.5f) * 2.0f;
                    float edgeCrest = Mathf.Exp(-Mathf.Pow((lat - 0.58f) / 0.24f, 2f));
                    float centerFoam = Mathf.Exp(-Mathf.Pow(lat / 0.45f, 2f)) * 0.45f;
                    float ripple = 0.72f + 0.28f * Mathf.Sin((v * 18.85f) - lat * 5.0f);
                    float outerMask = Mathf.Clamp01((1f - lat) * 2.8f);
                    float alpha = Mathf.Clamp01((edgeCrest + centerFoam) * ripple * outerMask * vFade);
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }
            tex.Apply(false, true);
            return tex;
        }

        private static void StepStaggeredChunkDecay(Map curMap, int curTick)
        {
            if (ChunkList.Count == 0)
            {
                return;
            }

            float rainRate = curMap.weatherManager != null ? Mathf.Clamp01(curMap.weatherManager.RainRate) : 0f;
            float rateMult = 1f + rainRate * 0.75f;
            float basePerTick = 65535f / BaseFullRecoveryTicks;

            int scanned = 0;
            int maxScan = ChunkList.Count;
            while (scanned < maxScan && ChunkList.Count > 0)
            {
                if (decayCursor >= ChunkList.Count) decayCursor = 0;
                TrackChunk chunk = ChunkList[decayCursor];
                scanned++;

                if (chunk == null || chunk.Map == null || !Find.Maps.Contains(chunk.Map))
                {
                    RemoveChunkAt(decayCursor);
                    continue;
                }

                int elapsed = curTick - chunk.LastDecayTick;
                if (elapsed < 0)
                {
                    chunk.LastDecayTick = curTick;
                    decayCursor++;
                    continue;
                }
                if (elapsed < 180)
                {
                    decayCursor++;
                    continue;
                }

                float chunkRain = chunk.Map == curMap ? rainRate : 0f;
                int delta = Mathf.RoundToInt(elapsed * basePerTick * (chunk.Map == curMap ? rateMult : (1f + chunkRain)));
                if (delta <= 0)
                {
                    decayCursor++;
                    continue;
                }

                chunk.LastDecayTick = curTick;
                int zStart = Math.Max(0, chunk.InkMinZ);
                int zEnd = Math.Min(TexSize - 1, chunk.InkMaxZ);
                int newInkMinZ = TexSize;
                int newInkMaxZ = -1;
                int nonZero = 0;
                ushort[] depths = chunk.Depth;
                Color32[] pixels = chunk.Pixels;

                for (int z = zStart; z <= zEnd; z++)
                {
                    int rowBase = z * TexSize;
                    bool rowHasInk = false;
                    for (int x = 0; x < TexSize; x++)
                    {
                        int i = rowBase + x;
                        ushort d = depths[i];
                        if (d == 0) continue;
                        if (d <= delta)
                        {
                            depths[i] = 0;
                            pixels[i].a = 0;
                        }
                        else
                        {
                            ushort nextD = (ushort)(d - delta);
                            depths[i] = nextD;
                            pixels[i].a = AlphaLut[nextD >> 8];
                            nonZero++;
                            rowHasInk = true;
                        }
                    }
                    if (rowHasInk)
                    {
                        if (z < newInkMinZ) newInkMinZ = z;
                        newInkMaxZ = z;
                    }
                }

                chunk.NonZeroCount = nonZero;
                chunk.InkMinZ = newInkMinZ;
                chunk.InkMaxZ = newInkMaxZ;
                if (nonZero == 0)
                {
                    RemoveChunkAt(decayCursor);
                }
                else
                {
                    chunk.Dirty = true;
                    chunk.DirtyMinX = 0;
                    chunk.DirtyMaxX = TexSize - 1;
                    chunk.DirtyMinZ = zStart;
                    chunk.DirtyMaxZ = zEnd;
                    decayCursor++;
                }
                break; // Max 1 chunk decayed per frame
            }
        }

        private static void UploadChunkDirtyRegion(TrackChunk chunk, float now)
        {
            if (chunk.DirtyMinX > chunk.DirtyMaxX || chunk.DirtyMinZ > chunk.DirtyMaxZ)
            {
                chunk.Tex.SetPixels32(chunk.Pixels);
                chunk.Tex.Apply(false, false);
            }
            else
            {
                int dx = Math.Max(0, chunk.DirtyMinX);
                int dz = Math.Max(0, chunk.DirtyMinZ);
                int dw = Math.Min(TexSize - 1, chunk.DirtyMaxX) - dx + 1;
                int dh = Math.Min(TexSize - 1, chunk.DirtyMaxZ) - dz + 1;

                if (dw >= TexSize && dh >= TexSize)
                {
                    chunk.Tex.SetPixels32(chunk.Pixels);
                    chunk.Tex.Apply(false, false);
                }
                else if (dw > 0 && dh > 0)
                {
                    int needed = dw * dh;
                    if (needed > subRectScratch.Length)
                    {
                        subRectScratch = new Color32[Mathf.NextPowerOfTwo(needed)];
                    }
                    Color32[] src = chunk.Pixels;
                    for (int row = 0; row < dh; row++)
                    {
                        Array.Copy(src, (dz + row) * TexSize + dx, subRectScratch, row * dw, dw);
                    }
                    chunk.Tex.SetPixels32(dx, dz, dw, dh, subRectScratch);
                    chunk.Tex.Apply(false, false);
                }
            }

            chunk.Dirty = false;
            chunk.DirtyMinX = TexSize;
            chunk.DirtyMaxX = -1;
            chunk.DirtyMinZ = TexSize;
            chunk.DirtyMaxZ = -1;
            chunk.LastUploadRealTime = now;
        }

        private static void RemoveChunkAt(int index)
        {
            TrackChunk chunk = ChunkList[index];
            DestroyChunkGpu(chunk);
            if (chunk != null)
            {
                ChunkMap.Remove(chunk.Key);
            }
            int last = ChunkList.Count - 1;
            ChunkList[index] = ChunkList[last];
            ChunkList.RemoveAt(last);
        }

        private static void DrawDynamicThings_Postfix(DynamicDrawManager __instance)
        {
            if ((ChunkList.Count == 0 && activeWakeCount <= 0) || !VehiclePhysicsEngine.Enabled)
            {
                return;
            }

            Map curMap = Find.CurrentMap;
            if (curMap == null)
            {
                return;
            }

            EnsureGpuResourcesMainThread();
            if (chunkQuadMesh == null)
            {
                return;
            }

            int curTick = Find.TickManager?.TicksGame ?? 0;
            StepStaggeredChunkDecay(curMap, curTick);

            CellRect viewRect = Find.CameraDriver != null
                ? Find.CameraDriver.CurrentViewRect.ExpandedBy(3)
                : CellRect.WholeMap(curMap);
            float y = Altitudes.AltitudeFor(AltitudeLayer.Filth) - 0.006f;
            float now = Time.realtimeSinceStartup;
            int uploadsLeft = MaxUploadsPerFrame;
            int newTexturesLeft = 4;

            for (int i = 0; i < ChunkList.Count; i++)
            {
                TrackChunk chunk = ChunkList[i];
                if (chunk == null || chunk.Map != curMap || chunk.NonZeroCount <= 0)
                {
                    continue;
                }

                int minX = chunk.ChunkX * ChunkCells;
                int minZ = chunk.ChunkZ * ChunkCells;
                if (minX + ChunkCells < viewRect.minX || minX > viewRect.maxX ||
                    minZ + ChunkCells < viewRect.minZ || minZ > viewRect.maxZ)
                {
                    continue;
                }

                if (chunk.Tex == null)
                {
                    if (newTexturesLeft == 0) continue;
                    newTexturesLeft--;
                    chunk.Tex = new Texture2D(TexSize, TexSize, TextureFormat.RGBA32, false)
                    {
                        name = $"SmoothVehicle_TrackChunk_{chunk.ChunkX}_{chunk.ChunkZ}",
                        wrapMode = TextureWrapMode.Clamp,
                        filterMode = FilterMode.Bilinear
                    };
                    chunk.Mat = new Material(ShaderDatabase.Transparent)
                    {
                        mainTexture = chunk.Tex,
                        color = Color.white
                    };
                    chunk.Tex.SetPixels32(chunk.Pixels);
                    chunk.Tex.Apply(false, false);
                    chunk.Dirty = false;
                    chunk.DirtyMinX = TexSize;
                    chunk.DirtyMaxX = -1;
                    chunk.DirtyMinZ = TexSize;
                    chunk.DirtyMaxZ = -1;
                    chunk.LastUploadRealTime = now;
                }
                else if (chunk.Dirty && uploadsLeft > 0 && now - chunk.LastUploadRealTime >= MinUploadIntervalSec)
                {
                    UploadChunkDirtyRegion(chunk, now);
                    uploadsLeft--;
                }

                Matrix4x4 mtx = Matrix4x4.TRS(
                    new Vector3(minX + ChunkCells * 0.5f, y, minZ + ChunkCells * 0.5f),
                    Quaternion.identity,
                    new Vector3(ChunkCells, 1f, ChunkCells));
                Graphics.DrawMesh(chunkQuadMesh, mtx, chunk.Mat, 0);
            }

            if (activeWakeCount > 0 && waterWakeMats != null)
            {
                int liveWake = 0;
                float wakeY = y + 0.002f;
                for (int i = 0; i < MaxWakeMarks; i++)
                {
                    ref WakeMark m = ref WakeRing[i];
                    if (!m.Active) continue;

                    float age = curTick - m.SpawnTick;
                    if (m.Map == null || age < 0f || age >= m.LifeTicks)
                    {
                        m.Active = false;
                        m.Map = null;
                        continue;
                    }
                    liveWake++;

                    if (m.Map != curMap) continue;
                    int ix = (int)m.Pos.x;
                    int iz = (int)m.Pos.y;
                    if (ix < viewRect.minX || ix > viewRect.maxX || iz < viewRect.minZ || iz > viewRect.maxZ)
                    {
                        continue;
                    }

                    float remain = Mathf.Clamp01(1f - (age / m.LifeTicks));
                    float effAlpha = m.BaseAlpha * Mathf.Pow(remain, 1.6f);
                    if (effAlpha < 0.006f) continue;

                    float norm = Mathf.Clamp01((effAlpha - 0.006f) / 0.354f);
                    int bucket = Mathf.Clamp(Mathf.RoundToInt(Mathf.Sqrt(norm) * (WakeAlphaBuckets - 1)), 0, WakeAlphaBuckets - 1);
                    Matrix4x4 mtx = Matrix4x4.TRS(
                        new Vector3(m.Pos.x, wakeY, m.Pos.y),
                        Quaternion.AngleAxis(m.HeadingDeg, Vector3.up),
                        new Vector3(m.Width, 1f, m.Length));
                    Graphics.DrawMesh(chunkQuadMesh, mtx, waterWakeMats[bucket], 0);
                }
                activeWakeCount = liveWake;
            }
        }
    }
}
