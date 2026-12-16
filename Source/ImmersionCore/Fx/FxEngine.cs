using System;
using System.Collections.Generic;
using CH4AcKO3.ImmersionCore.Audio;
using CH4AcKO3.ImmersionCore.Vfx;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.ImmersionCore.Fx
{
    /// <summary>
    /// Fixed-pool, zero-GC execution engine for FxScript instances, tracks, curves, decay, and anchors.
    /// </summary>
    public static class FxEngine
    {
        public const int MaxInstances = 256;
        public const int MaxTracks = 1024;
        public const int MaxAnchors = 128;

        private struct FxAnchor
        {
            public bool Active;
            public int AnchorId;
            public int MapId;
            public Vector2 Pos;
            public float HeadingDeg;
            public int LastTouchFrame;
        }

        private static readonly FxInstance[] Instances = new FxInstance[MaxInstances];
        private static readonly Map[] InstanceMaps = new Map[MaxInstances];
        private static readonly Thing[] InstanceThings = new Thing[MaxInstances];
        private static readonly ushort[] ActiveSlots = new ushort[MaxInstances];
        private static readonly ushort[] InstanceFreeStack = new ushort[MaxInstances];
        private static int activeCount;
        private static int instFreeTop;
        private static ushort nextGeneration = 1;

        private static readonly FxTrack[] Tracks = new FxTrack[MaxTracks];
        private static readonly SoundDef[] TrackSoundDefs = new SoundDef[MaxTracks];
        private static readonly ushort[] TrackFreeStack = new ushort[MaxTracks];
        private static int trackFreeTop;
        private static ushort nextTrackGeneration = 1;

        private static readonly FxAnchor[] Anchors = new FxAnchor[MaxAnchors];
        private static int anchorCount;

        private static bool poolsInitialized;

        public static int ActiveCount => activeCount;

        private static void EnsureInitialized()
        {
            if (poolsInitialized) return;
            poolsInitialized = true;

            for (int i = 0; i < MaxInstances; i++)
            {
                InstanceFreeStack[i] = (ushort)(MaxInstances - 1 - i);
            }
            instFreeTop = MaxInstances;

            for (int i = 0; i < MaxTracks; i++)
            {
                TrackFreeStack[i] = (ushort)(MaxTracks - 1 - i);
            }
            trackFreeTop = MaxTracks;
        }

        public static void ClearAll()
        {
            if (!poolsInitialized) return;

            for (int i = activeCount - 1; i >= 0; i--)
            {
                RecycleSlot(ActiveSlots[i]);
            }
            activeCount = 0;
            anchorCount = 0;
        }

        public static void ClearMap(int mapId)
        {
            if (!poolsInitialized) return;

            for (int i = activeCount - 1; i >= 0; i--)
            {
                ushort slot = ActiveSlots[i];
                if (Instances[slot].MapId == mapId)
                {
                    RecycleSlot(slot);
                    int last = --activeCount;
                    if (i != last) ActiveSlots[i] = ActiveSlots[last];
                }
            }

            for (int i = anchorCount - 1; i >= 0; i--)
            {
                if (Anchors[i].Active && Anchors[i].MapId == mapId)
                {
                    int last = --anchorCount;
                    if (i != last) Anchors[i] = Anchors[last];
                    Anchors[last] = default;
                }
            }
        }

        internal static bool IsAlive(FxHandle h)
        {
            if (!poolsInitialized || h.Slot >= MaxInstances || h.Generation == 0) return false;
            ref readonly FxInstance inst = ref Instances[h.Slot];
            return inst.Active && inst.Generation == h.Generation;
        }

        internal static void Stop(FxHandle h, bool immediate)
        {
            if (!IsAlive(h)) return;
            if (immediate)
            {
                RemoveActiveSlot(h.Slot);
            }
            else
            {
                Instances[h.Slot].DecayMode = FxDecayMode.Linear;
                Instances[h.Slot].DecayParamA = 0.25f;
                Instances[h.Slot].StopThreshold = 0.02f;
            }
        }

        public static void StopByDedup(int dedupKey, bool immediate = false)
        {
            Map curMap = Find.CurrentMap;
            if (curMap != null)
            {
                StopByDedup(curMap, dedupKey, immediate);
                return;
            }
            StopByDedupAllMaps(dedupKey, immediate);
        }

        public static void StopByDedup(Map map, int dedupKey, bool immediate = false)
        {
            if (!poolsInitialized || dedupKey == 0 || map == null) return;
            int mapId = map.uniqueID;
            for (int i = activeCount - 1; i >= 0; i--)
            {
                ushort slot = ActiveSlots[i];
                if (Instances[slot].Active && Instances[slot].DedupKey == dedupKey && Instances[slot].MapId == mapId)
                {
                    Stop(new FxHandle(slot, Instances[slot].Generation), immediate);
                }
            }
        }

        public static void StopByDedupAllMaps(int dedupKey, bool immediate = false)
        {
            if (!poolsInitialized || dedupKey == 0) return;
            for (int i = activeCount - 1; i >= 0; i--)
            {
                ushort slot = ActiveSlots[i];
                if (Instances[slot].Active && Instances[slot].DedupKey == dedupKey)
                {
                    Stop(new FxHandle(slot, Instances[slot].Generation), immediate);
                }
            }
        }

        public static bool TryRefreshDedup(int dedupKey, float energy, Vector2? pos = null)
        {
            if (!poolsInitialized || dedupKey == 0) return false;
            Map curMap = Find.CurrentMap;
            int mapId = curMap != null ? curMap.uniqueID : -1;
            for (int i = 0; i < activeCount; i++)
            {
                ushort slot = ActiveSlots[i];
                ref FxInstance inst = ref Instances[slot];
                if (inst.Active && inst.DedupKey == dedupKey && (mapId < 0 || inst.MapId == mapId))
                {
                    if (energy > 0f)
                    {
                        inst.Energy = energy;
                        inst.EnergyVel = 0f;
                    }
                    if (pos.HasValue)
                    {
                        inst.Pos = pos.Value;
                    }
                    return true;
                }
            }
            return false;
        }

        internal static void SetEnergy(FxHandle h, float energy)
        {
            if (!IsAlive(h)) return;
            Instances[h.Slot].Energy = Mathf.Max(0f, energy);
        }

        internal static void SetPosition(FxHandle h, Vector2 pos, float headingDeg)
        {
            if (!IsAlive(h)) return;
            ref FxInstance inst = ref Instances[h.Slot];
            inst.Pos = pos;
            if (!float.IsNaN(headingDeg))
            {
                inst.HeadingDeg = headingDeg;
            }
        }

        public static void UpdateAnchor(int anchorId, Map map, Vector2 pos, float headingDeg = 0f)
        {
            if (anchorId == 0 || map == null) return;
            int idx = FindAnchorIndex(anchorId);
            if (idx < 0)
            {
                if (anchorCount < MaxAnchors)
                {
                    idx = anchorCount++;
                }
                else
                {
                    // Recycle oldest stale anchor
                    idx = 0;
                    int oldest = Anchors[0].LastTouchFrame;
                    for (int i = 1; i < MaxAnchors; i++)
                    {
                        if (Anchors[i].LastTouchFrame < oldest)
                        {
                            oldest = Anchors[i].LastTouchFrame;
                            idx = i;
                        }
                    }
                }
            }
            ref FxAnchor a = ref Anchors[idx];
            a.Active = true;
            a.AnchorId = anchorId;
            a.MapId = map.uniqueID;
            a.Pos = pos;
            a.HeadingDeg = headingDeg;
            a.LastTouchFrame = Time.frameCount;
        }

        public static void ReleaseAnchor(int anchorId)
        {
            if (anchorId == 0) return;
            int idx = FindAnchorIndex(anchorId);
            if (idx >= 0)
            {
                int last = --anchorCount;
                if (idx != last) Anchors[idx] = Anchors[last];
                Anchors[last] = default;
            }
        }

        private static int FindAnchorIndex(int anchorId)
        {
            for (int i = 0; i < anchorCount; i++)
            {
                if (Anchors[i].Active && Anchors[i].AnchorId == anchorId) return i;
            }
            return -1;
        }

        internal static FxTimeline AllocInstance(Map map, Vector2 pos, int dedupKey, int emitterId)
        {
            if (map == null || map.Disposed)
            {
                return default;
            }
            EnsureInitialized();

            // Refresh existing dedup slot cleanly to avoid overlapping stacks
            if (dedupKey != 0)
            {
                for (int i = 0; i < activeCount; i++)
                {
                    ushort existingSlot = ActiveSlots[i];
                    if (Instances[existingSlot].Active &&
                        Instances[existingSlot].DedupKey == dedupKey &&
                        Instances[existingSlot].MapId == map.uniqueID)
                    {
                        ReleaseTracksForSlot(existingSlot);
                        ResetInstanceSlot(existingSlot, Instances[existingSlot].Generation, map, pos, dedupKey, emitterId);
                        return new FxTimeline(existingSlot, Instances[existingSlot].Generation, -1, 0);
                    }
                }
            }

            if (instFreeTop == 0)
            {
                EvictLowestPrioritySlot();
            }
            if (instFreeTop == 0)
            {
                return default;
            }

            ushort slot = InstanceFreeStack[--instFreeTop];
            ushort gen = nextGeneration++;
            if (nextGeneration == 0) nextGeneration = 1;

            ResetInstanceSlot(slot, gen, map, pos, dedupKey, emitterId);
            ActiveSlots[activeCount++] = slot;
            return new FxTimeline(slot, gen, -1, 0);
        }

        private static void ResetInstanceSlot(ushort slot, ushort gen, Map map, Vector2 pos, int dedupKey, int emitterId)
        {
            InstanceMaps[slot] = map;
            InstanceThings[slot] = null;
            Instances[slot] = new FxInstance
            {
                Active = true,
                Generation = gen,
                MapId = map.uniqueID,
                DedupKey = dedupKey,
                EmitterId = emitterId,
                Pos = pos,
                BaseDir = Vector2.up,
                FollowFlags = FxFollowFlags.CullOffScreen,
                Energy = 1f,
                DecayMode = FxDecayMode.None,
                StopThreshold = 0.015f,
                IntensityScale = 1f,
                SizeScale = 1f,
                SpeedScale = 1f,
                FirstTrack = -1,
                LastTrack = -1
            };
        }

        private static void EvictLowestPrioritySlot()
        {
            if (activeCount == 0) return;
            int bestIdx = 0;
            float bestScore = Instances[ActiveSlots[0]].Energy - Instances[ActiveSlots[0]].ElapsedSec * 0.05f;
            for (int i = 1; i < activeCount; i++)
            {
                ushort s = ActiveSlots[i];
                float score = Instances[s].Energy - Instances[s].ElapsedSec * 0.05f;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }
            ushort evictSlot = ActiveSlots[bestIdx];
            RecycleSlot(evictSlot);
            int last = --activeCount;
            if (bestIdx != last) ActiveSlots[bestIdx] = ActiveSlots[last];
        }

        private static void RemoveActiveSlot(ushort slot)
        {
            for (int i = activeCount - 1; i >= 0; i--)
            {
                if (ActiveSlots[i] == slot)
                {
                    RecycleSlot(slot);
                    int last = --activeCount;
                    if (i != last) ActiveSlots[i] = ActiveSlots[last];
                    return;
                }
            }
        }

        private static void ReleaseTracksForSlot(ushort slot)
        {
            ref FxInstance inst = ref Instances[slot];
            int tIdx = inst.FirstTrack;
            while (tIdx >= 0 && tIdx < MaxTracks)
            {
                int next = Tracks[tIdx].NextTrack;
                if (Tracks[tIdx].Kind == FxTrackKind.AcousticLoop && Tracks[tIdx].AcousticHandle != 0)
                {
                    SoundfieldApi.ReleaseMovingEmitter(Tracks[tIdx].AcousticHandle);
                }
                Tracks[tIdx] = default;
                TrackSoundDefs[tIdx] = null;
                if (trackFreeTop < MaxTracks)
                {
                    TrackFreeStack[trackFreeTop++] = (ushort)tIdx;
                }
                tIdx = next;
            }
            inst.FirstTrack = -1;
            inst.LastTrack = -1;
        }

        private static void RecycleSlot(ushort slot)
        {
            ReleaseTracksForSlot(slot);
            Instances[slot] = default;
            InstanceMaps[slot] = null;
            InstanceThings[slot] = null;
            if (instFreeTop < MaxInstances)
            {
                InstanceFreeStack[instFreeTop++] = slot;
            }
        }

        private static bool TryGetInst(in FxTimeline tl, out ushort slot)
        {
            slot = tl.Slot;
            if (!poolsInitialized || slot >= MaxInstances || tl.Generation == 0) return false;
            ref readonly FxInstance inst = ref Instances[slot];
            return inst.Active && inst.Generation == tl.Generation;
        }

        // ==================== BUILDER MUTATORS ====================

        internal static void SetFollowThing(in FxTimeline tl, Thing target, Vector2 localOffset, bool rotateWithTarget, bool stopOnDespawn)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            InstanceThings[slot] = target;
            ref FxInstance inst = ref Instances[slot];
            inst.LocalOffset = localOffset;
            if (target != null) inst.FollowFlags |= FxFollowFlags.FollowThing;
            if (rotateWithTarget) inst.FollowFlags |= FxFollowFlags.RotateWithTarget;
            if (stopOnDespawn) inst.FollowFlags |= FxFollowFlags.StopOnDespawn;
        }

        internal static void SetFollowAnchor(in FxTimeline tl, int anchorId, Vector2 localOffset, bool rotateWithAnchor, Thing owner = null)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            ref FxInstance inst = ref Instances[slot];
            inst.AnchorId = anchorId;
            inst.LocalOffset = localOffset;
            if (owner != null) InstanceThings[slot] = owner;
            if (anchorId != 0) inst.FollowFlags |= FxFollowFlags.FollowAnchor;
            if (rotateWithAnchor) inst.FollowFlags |= FxFollowFlags.RotateWithTarget;
        }

        internal static void SetMotion(in FxTimeline tl, Vector2 vel, float drag)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            Instances[slot].Vel = vel;
            Instances[slot].Drag = Mathf.Max(0f, drag);
        }

        internal static void SetWindDrift(in FxTimeline tl, float weight)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            Instances[slot].WindDrift = weight;
        }

        internal static void SetInitialEnergy(in FxTimeline tl, float energy)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            Instances[slot].Energy = Mathf.Max(0f, energy);
        }

        internal static void SetDecay(in FxTimeline tl, FxDecayMode mode, float paramA, float paramB)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            Instances[slot].DecayMode = mode;
            Instances[slot].DecayParamA = paramA;
            Instances[slot].DecayParamB = paramB;
        }

        internal static void SetStopThreshold(in FxTimeline tl, float threshold)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            Instances[slot].StopThreshold = Mathf.Max(0.0001f, threshold);
        }

        internal static void SetWeatherMod(in FxTimeline tl, in FxWeatherMod mod)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            Instances[slot].WeatherMod = mod;
        }

        internal static void SetCursorAt(in FxTimeline tl, float timeSec)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            Instances[slot].CursorSec = Mathf.Max(0f, timeSec);
        }

        internal static void SetCursorAfter(in FxTimeline tl, float gapSec)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            ref FxInstance inst = ref Instances[slot];
            float end = inst.CursorSec;
            if (TryGetTrack(in tl, out int prevIdx))
            {
                ref readonly FxTrack prev = ref Tracks[prevIdx];
                float prevDur = prev.DurationSec > 0f ? prev.DurationSec : MathF.Max(0.05f, prev.StaggerCount * prev.StaggerStepSec);
                end = prev.DelaySec + prevDur;
            }
            inst.CursorSec = Mathf.Max(0f, end + gapSec);
        }

        internal static void SetCursorWith(in FxTimeline tl, float offsetSec)
        {
            if (!TryGetInst(in tl, out ushort slot)) return;
            ref FxInstance inst = ref Instances[slot];
            inst.CursorSec = Mathf.Max(0f, inst.PrevTrackStartSec + offsetSec);
        }

        internal static FxTimeline AddTrack(in FxTimeline tl, in FxTrack track, SoundDef soundDef = null)
        {
            if (!TryGetInst(in tl, out ushort slot) || trackFreeTop == 0) return tl;

            int tIdx = TrackFreeStack[--trackFreeTop];
            ushort tGen = nextTrackGeneration++;
            if (nextTrackGeneration == 0) nextTrackGeneration = 1;

            ref FxInstance inst = ref Instances[slot];
            inst.PrevTrackStartSec = inst.CursorSec;

            Tracks[tIdx] = track;
            Tracks[tIdx].NextTrack = -1;
            Tracks[tIdx].DelaySec = inst.CursorSec;
            Tracks[tIdx].OwnerSlot = slot;
            Tracks[tIdx].OwnerGeneration = tl.Generation;
            Tracks[tIdx].TrackGeneration = tGen;
            TrackSoundDefs[tIdx] = soundDef;

            if (inst.FirstTrack < 0)
            {
                inst.FirstTrack = tIdx;
                inst.LastTrack = tIdx;
            }
            else
            {
                Tracks[inst.LastTrack].NextTrack = tIdx;
                inst.LastTrack = tIdx;
            }
            return new FxTimeline(slot, tl.Generation, tIdx, tGen);
        }

        private static bool TryGetTrack(in FxTimeline tl, out int tIdx)
        {
            tIdx = tl.LastTrack;
            return TryGetInst(in tl, out ushort slot) &&
                   tIdx >= 0 &&
                   tIdx < MaxTracks &&
                   tl.LastTrackGen != 0 &&
                   (Tracks[tIdx].Flags & FxTrackFlags.Active) != 0 &&
                   Tracks[tIdx].OwnerSlot == slot &&
                   Tracks[tIdx].OwnerGeneration == tl.Generation &&
                   Tracks[tIdx].TrackGeneration == tl.LastTrackGen;
        }

        internal static void ModifyTrackDelay(in FxTimeline tl, float sec)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].DelaySec = Mathf.Max(0f, Tracks[idx].DelaySec + sec);
        }

        internal static void ModifyTrackDuration(in FxTimeline tl, float sec)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].DurationSec = Mathf.Max(0f, sec);
        }

        internal static void ModifyTrackEase(in FxTimeline tl, FxEase ease)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].IntensityCurve.Ease = ease;
            Tracks[idx].ScaleCurve.Ease = ease;
            Tracks[idx].AlphaCurve.Ease = ease;
        }

        internal static void ModifyTrackRepeat(in FxTimeline tl, int count, float intervalSec, bool yoyo)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].RepeatCount = count;
            Tracks[idx].RepeatIntervalSec = Mathf.Max(0f, intervalSec);
            if (yoyo) Tracks[idx].Flags |= FxTrackFlags.Yoyo;
        }

        internal static void ModifyTrackStagger(in FxTimeline tl, int count, float stepSec, float jitterRadius)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].StaggerCount = Mathf.Max(1, count);
            Tracks[idx].StaggerStepSec = Mathf.Max(0f, stepSec);
            Tracks[idx].StaggerJitterRadius = Mathf.Max(0f, jitterRadius);
        }

        internal static void ModifyTrackEmitEvery(in FxTimeline tl, float baseIntervalSec, float intensityScaledInterval)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].EmitBaseInterval = Mathf.Max(0.016f, baseIntervalSec);
            Tracks[idx].EmitIntensityScale = Mathf.Max(0f, intensityScaledInterval);
            Tracks[idx].EmitAccumSec = Tracks[idx].EmitBaseInterval; // emit immediately once delay clears
        }

        internal static void ModifyTrackIntensity(in FxTimeline tl, in FxCurve4 curve)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].IntensityCurve = curve;
        }

        internal static void ModifyTrackScale(in FxTimeline tl, in FxCurve4 curve)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].ScaleCurve = curve;
        }

        internal static void ModifyTrackAlpha(in FxTimeline tl, in FxCurve4 curve)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].AlphaCurve = curve;
        }

        internal static void ModifyTrackFreq(in FxTimeline tl, in FxCurve4 curve)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].FreqCurve = curve;
        }

        internal static void ModifyTrackOffset(in FxTimeline tl, Vector2 from, Vector2 to, FxEase ease)
        {
            if (!TryGetTrack(in tl, out int idx)) return;
            Tracks[idx].OffsetFrom = from;
            Tracks[idx].OffsetTo = to;
            Tracks[idx].OffsetEase = ease;
        }

        internal static FxHandle InstantiateClip(FxClip clip, Map map, Vector2 pos, in FxPlayArgs args)
        {
            if (clip == null || map == null || map.Disposed) return default;

            Vector2 spawnPos = pos;
            if (args.FollowTarget != null && args.FollowTarget.Spawned)
            {
                Vector3 dp = args.FollowTarget.DrawPos;
                spawnPos = new Vector2(dp.x, dp.z);
            }

            FxTimeline tl = AllocInstance(map, spawnPos, args.DedupKey, args.EmitterId);
            if (!TryGetInst(in tl, out ushort slot)) return default;

            ref FxInstance inst = ref Instances[slot];
            inst.Energy = clip.InitialEnergy;
            inst.DecayMode = clip.DecayMode;
            inst.DecayParamA = clip.DecayParamA;
            inst.DecayParamB = clip.DecayParamB;
            inst.StopThreshold = clip.StopThreshold;
            inst.WeatherMod = clip.WeatherMod;
            inst.WindDrift = clip.WindDrift;
            inst.Vel = clip.InitialVel;
            inst.Drag = clip.MotionDrag;
            inst.IntensityScale = args.IntensityScale > 0f ? args.IntensityScale : 1f;
            inst.SizeScale = args.SizeScale > 0f ? args.SizeScale : 1f;
            inst.SpeedScale = args.SpeedScale > 0f ? args.SpeedScale : 1f;
            if (args.Direction.sqrMagnitude > 0.001f)
            {
                inst.BaseDir = args.Direction.normalized;
            }
            if (!float.IsNaN(args.HeadingDeg) && args.HeadingDeg != 0f)
            {
                inst.HeadingDeg = args.HeadingDeg;
            }
            if (args.FollowTarget != null && args.AnchorId != 0)
            {
                SetFollowAnchor(tl, args.AnchorId, args.LocalOffset, rotateWithAnchor: true, owner: args.FollowTarget);
            }
            else if (args.FollowTarget != null)
            {
                SetFollowThing(tl, args.FollowTarget, args.LocalOffset, rotateWithTarget: true, stopOnDespawn: true);
            }
            else if (args.AnchorId != 0)
            {
                SetFollowAnchor(tl, args.AnchorId, args.LocalOffset, rotateWithAnchor: true);
            }

            for (int i = 0; i < clip.Tracks.Length; i++)
            {
                ref readonly FxClipTrackDef td = ref clip.Tracks[i];
                FxTrack t = td.Track;
                if (args.ColorOverride.HasValue)
                {
                    t.LightColor = args.ColorOverride.Value;
                }
                tl.At(td.StartSec);
                tl = AddTrack(tl, in t, td.SoundDef);
            }
            return tl.Handle;
        }

        // ==================== PER-FRAME ZERO-GC STEPPER ====================

        internal static void TickFrame(Map map, in WeatherAtmosphere atmo, CellRect viewRect, float simDt)
        {
            if (!poolsInitialized || activeCount == 0 || map == null)
            {
                return;
            }

            int mapId = map.uniqueID;
            for (int ai = activeCount - 1; ai >= 0; ai--)
            {
                ushort slot = ActiveSlots[ai];
                Map instMap = InstanceMaps[slot];
                Thing instThing = InstanceThings[slot];
                if (instMap == null || instMap.Disposed || (instThing != null && instThing.Destroyed))
                {
                    RecycleSlot(slot);
                    int last = --activeCount;
                    if (ai != last) ActiveSlots[ai] = ActiveSlots[last];
                    continue;
                }

                ref FxInstance inst = ref Instances[slot];
                if (!inst.Active || inst.MapId != mapId)
                {
                    continue;
                }

                // 1) Follow Thing / Anchor or integrate kinematic motion
                if ((inst.FollowFlags & FxFollowFlags.FollowThing) != 0)
                {
                    Thing th = InstanceThings[slot];
                    if (th == null || th.Destroyed || !th.Spawned || th.Map != map)
                    {
                        if ((inst.FollowFlags & FxFollowFlags.StopOnDespawn) != 0)
                        {
                            RecycleSlot(slot);
                            int last = --activeCount;
                            if (ai != last) ActiveSlots[ai] = ActiveSlots[last];
                            continue;
                        }
                        inst.FollowFlags &= ~FxFollowFlags.FollowThing;
                        InstanceThings[slot] = null;
                    }
                    else
                    {
                        Vector3 dp = th.DrawPos;
                        float heading = th.Rotation.AsAngle;
                        inst.HeadingDeg = heading;
                        Vector2 off = (inst.FollowFlags & FxFollowFlags.RotateWithTarget) != 0
                            ? RotateLocal(inst.LocalOffset, heading)
                            : inst.LocalOffset;
                        inst.Pos = new Vector2(dp.x + off.x, dp.z + off.y);
                    }
                }
                else if ((inst.FollowFlags & FxFollowFlags.FollowAnchor) != 0)
                {
                    Thing owner = InstanceThings[slot];
                    if (owner != null && (owner.Destroyed || !owner.Spawned || owner.Map != map))
                    {
                        RecycleSlot(slot);
                        int last = --activeCount;
                        if (ai != last) ActiveSlots[ai] = ActiveSlots[last];
                        continue;
                    }
                    int aIdx = FindAnchorIndex(inst.AnchorId);
                    if (aIdx < 0 || Anchors[aIdx].MapId != mapId)
                    {
                        RecycleSlot(slot);
                        int last = --activeCount;
                        if (ai != last) ActiveSlots[ai] = ActiveSlots[last];
                        continue;
                    }
                    ref readonly FxAnchor a = ref Anchors[aIdx];
                    inst.HeadingDeg = a.HeadingDeg;
                    Vector2 off = (inst.FollowFlags & FxFollowFlags.RotateWithTarget) != 0
                        ? RotateLocal(inst.LocalOffset, a.HeadingDeg)
                        : inst.LocalOffset;
                    inst.Pos = a.Pos + off;
                }
                else
                {
                    if (inst.Drag > 0.001f && simDt > 0f)
                    {
                        inst.Vel *= MathF.Exp(-inst.Drag * simDt);
                    }
                    inst.Pos += inst.Vel * simDt;
                    if (inst.WindDrift != 0f)
                    {
                        inst.Pos += atmo.WindVel * (inst.WindDrift * simDt);
                    }
                }

                // 2) Step reactive Energy decay
                if (simDt > 0f)
                {
                    inst.ElapsedSec += simDt;
                    float coolMult = 1f + inst.WeatherMod.RainCoolRate * atmo.RainRate;
                    FxEasing.StepDecay(inst.DecayMode, simDt, inst.DecayParamA, inst.DecayParamB, coolMult, ref inst.Energy, ref inst.EnergyVel);
                }

                if (inst.DecayMode != FxDecayMode.None && inst.Energy < inst.StopThreshold)
                {
                    RecycleSlot(slot);
                    int last = --activeCount;
                    if (ai != last) ActiveSlots[ai] = ActiveSlots[last];
                    continue;
                }

                // 3) Evaluate shared weather modulation & viewport visibility
                bool inView = (inst.FollowFlags & FxFollowFlags.CullOffScreen) == 0 ||
                              (inst.Pos.x >= viewRect.minX - 6f && inst.Pos.x <= viewRect.maxX + 6f &&
                               inst.Pos.y >= viewRect.minZ - 6f && inst.Pos.y <= viewRect.maxZ + 6f);

                float rainMul = 1f - Mathf.Clamp01(atmo.RainRate * inst.WeatherMod.RainDamp);
                float nightMul = 1f + (1f - atmo.SkyGlow) * inst.WeatherMod.NightBoost;
                float coldFactor = 0f;
                if (inst.WeatherMod.SampleLocalTemp)
                {
                    IntVec3 cell = new(Mathf.Clamp(Mathf.FloorToInt(inst.Pos.x), 0, map.Size.x - 1), 0, Mathf.Clamp(Mathf.FloorToInt(inst.Pos.y), 0, map.Size.z - 1));
                    float tC = cell.InBounds(map) ? GridsUtility.GetTemperature(cell, map) : atmo.OutdoorTempC;
                    coldFactor = Mathf.Clamp01((10f - tC) / 18f);
                }
                else
                {
                    coldFactor = atmo.ColdFactor;
                }
                float coldMul = Mathf.Max(0f, 1f + coldFactor * inst.WeatherMod.ColdBoost);
                float envMul = rainMul * nightMul * coldMul;

                // 4) Step all tracks on this instance
                bool anyTrackActive = false;
                int tIdx = inst.FirstTrack;
                while (tIdx >= 0 && tIdx < MaxTracks)
                {
                    ref FxTrack t = ref Tracks[tIdx];
                    int next = t.NextTrack;
                    if ((t.Flags & FxTrackFlags.Active) != 0)
                    {
                        StepTrack(map, in atmo, ref inst, ref t, TrackSoundDefs[tIdx], simDt, inView, coldFactor, envMul);
                        if ((t.Flags & FxTrackFlags.Active) != 0)
                        {
                            anyTrackActive = true;
                        }
                    }
                    tIdx = next;
                }

                if (!anyTrackActive)
                {
                    RecycleSlot(slot);
                    int last = --activeCount;
                    if (ai != last) ActiveSlots[ai] = ActiveSlots[last];
                }
            }
        }

        private static void StepTrack(
            Map map,
            in WeatherAtmosphere atmo,
            ref FxInstance inst,
            ref FxTrack t,
            SoundDef sDef,
            float simDt,
            bool inView,
            float coldFactor,
            float envMul)
        {
            float localTime = inst.ElapsedSec - t.DelaySec;
            if (localTime < 0f)
            {
                return;
            }

            if (simDt > 0f)
            {
                t.ElapsedSec += simDt;
            }

            float minColdGate = t.MinColdOverride >= 0f ? t.MinColdOverride : inst.WeatherMod.MinColdFactor;
            bool finite = t.DurationSec > 0f;
            float u = finite ? Mathf.Clamp01(localTime / t.DurationSec) : 0f;

            if (t.Kind is FxTrackKind.SpotLight or FxTrackKind.SustainedLight or FxTrackKind.TransientLight)
            {
                FinishTrack(ref t);
                return;
            }

            if (t.Kind == FxTrackKind.AcousticLoop)
            {
                if (finite && localTime >= t.DurationSec)
                {
                    FinishTrack(ref t);
                    return;
                }

                float curveU = (t.Flags & FxTrackFlags.Yoyo) != 0 ? (1f - MathF.Abs(2f * u - 1f)) : u;
                float intensity = t.IntensityCurve.Evaluate(curveU) * inst.Energy * inst.IntensityScale * envMul;
                float freq = t.FreqCurve.Evaluate(curveU);
                Vector2 worldPos = ComputeTrackWorldPos(in inst, in t, curveU);

                if (SoundfieldApi.Enabled)
                {
                    t.AcousticHandle = SoundfieldApi.SubmitMovingEmitter(
                        t.AcousticHandle, map, worldPos, inst.Vel, 1.5f, t.AcousticClip,
                        Mathf.Clamp01(intensity), Mathf.Max(0.25f, freq),
                        t.RefDist, t.MaxDist, t.DopplerScale,
                        Mathf.Clamp(intensity * 100f, 1f, 200f), 0.25f);
                }
                return;
            }

            // Periodic emitter cadence (scales interval automatically as energy cools/decays!)
            if (t.EmitBaseInterval > 0f)
            {
                if (finite && localTime >= t.DurationSec)
                {
                    FinishTrack(ref t);
                    return;
                }

                t.EmitAccumSec += simDt;
                float cadence = t.EmitBaseInterval + (1f - Mathf.Clamp01(inst.Energy)) * t.EmitIntensityScale;
                if (t.EmitAccumSec >= cadence)
                {
                    t.EmitAccumSec -= cadence;
                    if (inView && !(minColdGate > 0f && coldFactor < minColdGate))
                    {
                        DispatchOneShotTrack(map, in atmo, in inst, ref t, sDef, u, coldFactor, envMul);
                    }
                }
                return;
            }

            // Discrete staggered / repeated timeline cue
            float staggerStep = Mathf.Max(0f, t.StaggerStepSec);
            while (t.StaggerDone < t.StaggerCount)
            {
                float cueTime = t.RepeatDone * Mathf.Max(0.01f, t.RepeatIntervalSec) + t.StaggerDone * staggerStep;
                if (localTime < cueTime)
                {
                    return;
                }
                t.StaggerDone++;
                if (inView || t.Kind == FxTrackKind.AcousticImpulse || t.Kind == FxTrackKind.AcousticSoundDef)
                {
                    if (!(minColdGate > 0f && coldFactor < minColdGate))
                    {
                        float stepU = finite ? u : (t.StaggerCount > 1 ? (t.StaggerDone - 1f) / (t.StaggerCount - 1f) : 0f);
                        DispatchOneShotTrack(map, in atmo, in inst, ref t, sDef, stepU, coldFactor, envMul);
                    }
                }
            }

            if (t.RepeatCount < 0 || t.RepeatDone < t.RepeatCount)
            {
                t.RepeatDone++;
                t.StaggerDone = 0;
                return;
            }

            if (!finite || localTime >= t.DurationSec)
            {
                FinishTrack(ref t);
            }
        }

        private static void FinishTrack(ref FxTrack t)
        {
            if (t.Kind == FxTrackKind.AcousticLoop && t.AcousticHandle != 0)
            {
                SoundfieldApi.ReleaseMovingEmitter(t.AcousticHandle);
                t.AcousticHandle = 0;
            }
            t.Flags &= ~FxTrackFlags.Active;
        }

        private static Vector2 ComputeTrackWorldPos(in FxInstance inst, in FxTrack t, float u)
        {
            Vector2 p = inst.Pos;
            if (t.OffsetFrom.sqrMagnitude > 0f || t.OffsetTo.sqrMagnitude > 0f)
            {
                float k = FxEasing.Eval(t.OffsetEase, u);
                Vector2 local = Vector2.LerpUnclamped(t.OffsetFrom, t.OffsetTo, k);
                p += (inst.FollowFlags & FxFollowFlags.RotateWithTarget) != 0 ? RotateLocal(local, inst.HeadingDeg) : local;
            }
            if (t.StaggerJitterRadius > 0.001f)
            {
                p += Rand.InsideUnitCircle * t.StaggerJitterRadius;
            }
            return p;
        }

        private static void DispatchOneShotTrack(
            Map map,
            in WeatherAtmosphere atmo,
            in FxInstance inst,
            ref FxTrack t,
            SoundDef sDef,
            float u,
            float coldFactor,
            float envMul)
        {
            float curveU = (t.Flags & FxTrackFlags.Yoyo) != 0 ? (1f - MathF.Abs(2f * u - 1f)) : u;
            float intensity = t.IntensityCurve.Evaluate(curveU) * inst.Energy * inst.IntensityScale * envMul;
            float scale = t.ScaleCurve.Evaluate(curveU) * inst.SizeScale;
            float alpha = t.AlphaCurve.Evaluate(curveU) * inst.Energy * inst.IntensityScale;
            float freq = t.FreqCurve.Evaluate(curveU);
            if (intensity <= 0.01f && alpha <= 0.01f) return;

            Vector2 pos = ComputeTrackWorldPos(in inst, in t, curveU);
            Vector2 dir = (inst.FollowFlags & FxFollowFlags.RotateWithTarget) != 0
                ? RotateLocal(t.DirLocal, inst.HeadingDeg)
                : t.DirLocal;

            switch (t.Kind)
            {
                case FxTrackKind.HeatPlume:
                    VfxPrimitives.EmitHeatPlume(
                        map, pos, dir.sqrMagnitude > 0.001f ? dir : atmo.WindDir,
                        t.Speed * inst.SpeedScale, t.StartSize * scale, t.EndSize * scale,
                        t.LifeSec > 0f ? t.LifeSec : 0.85f, intensity, t.WindSens, inst.EmitterId, t.Layer);
                    break;
                case FxTrackKind.HeatShimmer:
                    VfxPrimitives.EmitHeatShimmer(
                        map, pos, inst.Vel * 0.25f, t.StartSize * scale, t.EndSize * scale,
                        t.LifeSec > 0f ? t.LifeSec : 1.25f, intensity, t.WindSens, inst.EmitterId);
                    break;
                case FxTrackKind.ColdSteam:
                    VfxPrimitives.EmitColdCondensationSteam(
                        map, pos, dir * inst.SpeedScale + atmo.WindVel * 0.22f,
                        t.StartSize * scale, coldFactor, intensity, t.Layer, inst.EmitterId);
                    break;
                case FxTrackKind.GroundDust:
                    VfxPrimitives.EmitGroundDust(
                        map, pos, dir * inst.SpeedScale, t.StartSize * scale, t.EndSize,
                        t.LifeSec > 0f ? t.LifeSec : 1.8f, alpha, t.Palette, t.Sprite,
                        (t.Flags & FxTrackFlags.GroundHugging) != 0, t.WindSens,
                        t.DragRate > 0f ? t.DragRate : 1.65f, t.Stretch > 0f ? t.Stretch : 1.15f,
                        0f, 0.06f, inst.EmitterId);
                    break;
                case FxTrackKind.ThermalSmoke:
                    VfxPrimitives.EmitThermalSmoke(
                        map, pos, dir * inst.SpeedScale, t.StartSize * scale, t.EndSize,
                        t.LifeSec > 0f ? t.LifeSec : 2.2f, alpha, t.Palette,
                        t.Buoyancy, t.WindSens, t.DragRate > 0f ? t.DragRate : 1.55f,
                        0f, t.Sprite, inst.EmitterId);
                    break;
                case FxTrackKind.Shockwave:
                    VfxPrimitives.EmitShockwaveDistortion(
                        map, pos, t.StartSize * scale, t.EndSize * scale,
                        t.LifeSec > 0f ? t.LifeSec : 0.24f, intensity);
                    break;
                case FxTrackKind.Sparks:
                    VfxPrimitives.EmitDirectionalSparks(
                        map, pos, dir * inst.SpeedScale, Mathf.Max(1, Mathf.RoundToInt(t.EndSize)),
                        t.SpreadRad, t.StartSize * scale);
                    break;
                case FxTrackKind.WaterRipple:
                    VfxPrimitives.EmitWaterRipple(
                        map, pos, inst.Vel * 0.15f, t.StartSize * scale, t.EndSize * scale,
                        t.LifeSec > 0f ? t.LifeSec : 1.8f, alpha,
                        t.Stretch > 0f ? t.Stretch : 1f, t.SpreadRad, 0f);
                    break;
                case FxTrackKind.ExposureFlash:
                    VfxPrimitives.TriggerExposureFlash(map, intensity, pos);
                    break;
                case FxTrackKind.RadialBlast:
                    VfxPrimitives.RegisterRadialBlastDisturber(
                        map, pos, t.StartSize * scale, t.EndSize * intensity,
                        t.LifeSec > 0f ? t.LifeSec : 0.24f);
                    if ((t.Flags & FxTrackFlags.DisperseGas) != 0)
                    {
                        VfxPrimitives.DisperseMapGasRadial(map, pos, t.StartSize * scale * 0.85f, Mathf.Clamp01(0.45f + intensity * 0.35f));
                    }
                    break;
                case FxTrackKind.AcousticImpulse:
                    SoundfieldApi.EmitAcousticImpulse(
                        map, pos, 1.5f, t.AcousticClip, Mathf.Clamp01(intensity),
                        Mathf.Max(0.25f, freq), t.RefDist, t.MaxDist, 0f,
                        (t.Flags & FxTrackFlags.ApplyOcclusion) != 0, t.AudioPriority);
                    break;
                case FxTrackKind.AcousticSoundDef:
                    if (sDef != null)
                    {
                        SoundfieldApi.EmitDelayedSoundDef(
                            map, pos, sDef, Mathf.Clamp01(intensity),
                            Mathf.Max(0.25f, freq), t.RefDist, t.MaxDist, 0f,
                            (t.Flags & FxTrackFlags.ApplyOcclusion) != 0, t.AudioPriority);
                    }
                    break;
            }
        }

        private static Vector2 RotateLocal(Vector2 local, float headingDeg)
        {
            if (Mathf.Abs(headingDeg) <= 0.01f || local.sqrMagnitude <= 0.00001f) return local;
            float rad = -headingDeg * Mathf.Deg2Rad;
            float cs = Mathf.Cos(rad);
            float sn = Mathf.Sin(rad);
            return new Vector2(local.x * cs - local.y * sn, local.x * sn + local.y * cs);
        }
    }
}
