using CH4AcKO3.ImmersionCore.Audio;
using CH4AcKO3.ImmersionCore.Vfx;
using UnityEngine;
using Verse;

namespace CH4AcKO3.ImmersionCore.Fx
{
    /// <summary>
    /// Declarative, zero-GC fluent API for composing 2.5D VFX and acoustic timelines.
    /// </summary>
    public static class FxScript
    {
        public static FxTimeline Create(Map map, Vector2 pos, int dedupKey = 0, int emitterId = 0)
            => FxEngine.AllocInstance(map, pos, dedupKey, emitterId);

        public static FxTimeline On(Thing target, Vector2 localOffset = default, bool rotateWithTarget = false, int dedupKey = 0)
        {
            if (target == null || target.Destroyed || !target.Spawned || target.Map == null)
            {
                return default;
            }
            Vector3 dp = target.DrawPos;
            FxTimeline tl = FxEngine.AllocInstance(target.Map, new Vector2(dp.x, dp.z), dedupKey, target.thingIDNumber);
            return tl.Follow(target, localOffset, rotateWithTarget, stopOnDespawn: true);
        }

        public static FxHandle Play(string clipId, Map map, Vector2 pos, in FxPlayArgs args = default)
            => FxPackLoader.TryGetClip(clipId, out FxClip clip) ? Play(clip, map, pos, in args) : default;

        public static FxHandle Play(FxClip clip, Map map, Vector2 pos, in FxPlayArgs args = default)
            => FxEngine.InstantiateClip(clip, map, pos, in args);

        public static void UpdateAnchor(int anchorId, Map map, Vector2 pos, float headingDeg = 0f)
            => FxEngine.UpdateAnchor(anchorId, map, pos, headingDeg);

        public static void ReleaseAnchor(int anchorId)
            => FxEngine.ReleaseAnchor(anchorId);

        public static FxClipBuilder DefineClip(string clipId) => FxPackLoader.DefineClip(clipId);

        public static bool TryGetClip(string clipId, out FxClip clip) => FxPackLoader.TryGetClip(clipId, out clip);

        public static void StopByDedup(int dedupKey, bool immediate = false) => FxEngine.StopByDedup(dedupKey, immediate);

        public static void StopByDedup(Map map, int dedupKey, bool immediate = false) => FxEngine.StopByDedup(map, dedupKey, immediate);

        public static void StopByDedupAllMaps(int dedupKey, bool immediate = false) => FxEngine.StopByDedupAllMaps(dedupKey, immediate);

        public static bool TryRefreshDedup(int dedupKey, float energy, Vector2? pos = null) => FxEngine.TryRefreshDedup(dedupKey, energy, pos);

        public static void ClearAll() => FxEngine.ClearAll();
    }

    /// <summary>
    /// Stack-only 12-byte fluent timeline builder mutating pooled FxEngine slots directly (0 bytes allocated).
    /// </summary>
    public readonly struct FxTimeline
    {
        internal readonly ushort Slot;
        internal readonly ushort Generation;
        internal readonly int LastTrack;
        internal readonly ushort LastTrackGen;

        internal FxTimeline(ushort slot, ushort generation, int lastTrack, ushort lastTrackGen = 0)
        {
            Slot = slot;
            Generation = generation;
            LastTrack = lastTrack;
            LastTrackGen = lastTrackGen;
        }

        public FxHandle Handle => new(Slot, Generation);
        public static implicit operator FxHandle(FxTimeline tl) => tl.Handle;

        // ==================== INSTANCE-LEVEL MODIFIERS & DECAY ====================

        public FxTimeline Follow(Thing target, Vector2 localOffset = default, bool rotateWithTarget = false, bool stopOnDespawn = true)
        {
            FxEngine.SetFollowThing(this, target, localOffset, rotateWithTarget, stopOnDespawn);
            return this;
        }

        public FxTimeline FollowAnchor(int anchorId, Vector2 localOffset = default, bool rotateWithAnchor = true, Thing owner = null)
        {
            FxEngine.SetFollowAnchor(this, anchorId, localOffset, rotateWithAnchor, owner);
            return this;
        }

        public FxTimeline Move(Vector2 vel, float drag = 0f)
        {
            FxEngine.SetMotion(this, vel, drag);
            return this;
        }

        public FxTimeline DriftWithWind(float weight)
        {
            FxEngine.SetWindDrift(this, weight);
            return this;
        }

        public FxTimeline Energy(float initial = 1f)
        {
            FxEngine.SetInitialEnergy(this, initial);
            return this;
        }

        public FxTimeline DecayExp(float halfLifeSec)
        {
            FxEngine.SetDecay(this, FxDecayMode.Exponential, halfLifeSec, 0f);
            return this;
        }

        public FxTimeline DecayLinear(float durationSec)
        {
            FxEngine.SetDecay(this, FxDecayMode.Linear, durationSec, 0f);
            return this;
        }

        public FxTimeline DecaySpring(float stiffness, float damping)
        {
            FxEngine.SetDecay(this, FxDecayMode.Spring, stiffness, damping);
            return this;
        }

        public FxTimeline StopBelow(float threshold = 0.02f)
        {
            FxEngine.SetStopThreshold(this, threshold);
            return this;
        }

        public FxTimeline ModulateByWeather(
            float rainDamp = 0f,
            float coldBoost = 0f,
            float nightBoost = 0f,
            float rainCoolRate = 0f,
            float minColdFactor = 0f,
            bool localTemp = false)
        {
            FxEngine.SetWeatherMod(this, new FxWeatherMod
            {
                RainDamp = rainDamp,
                RainCoolRate = rainCoolRate,
                ColdBoost = coldBoost,
                NightBoost = nightBoost,
                MinColdFactor = minColdFactor,
                SampleLocalTemp = localTemp
            });
            return this;
        }

        // ==================== GSAP-STYLE TIMELINE CURSOR ====================

        public FxTimeline At(float timeSec)
        {
            FxEngine.SetCursorAt(this, timeSec);
            return this;
        }

        public FxTimeline After(float gapSec = 0f)
        {
            FxEngine.SetCursorAfter(this, gapSec);
            return this;
        }

        public FxTimeline With(float offsetSec = 0f)
        {
            FxEngine.SetCursorWith(this, offsetSec);
            return this;
        }

        // ==================== TRACK FACTORIES ====================

        public FxTimeline HeatPlume(
            Vector2 dir,
            float speed,
            float width,
            float length,
            float lifeSec = 0.85f,
            float intensity = 0.72f,
            float windSens = 0.55f,
            VfxLayer layer = VfxLayer.OverheadGlow)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.HeatPlume, intensity);
            t.DirLocal = dir.sqrMagnitude > 0.001f ? dir.normalized : Vector2.up;
            t.Speed = speed;
            t.StartSize = width;
            t.EndSize = length;
            t.LifeSec = lifeSec;
            t.WindSens = windSens;
            t.Layer = layer;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline HeatShimmer(
            float startSize,
            float endSize,
            float lifeSec = 1.25f,
            float intensity = 0.55f,
            float windSens = 0.65f)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.HeatShimmer, intensity);
            t.StartSize = startSize;
            t.EndSize = endSize;
            t.LifeSec = lifeSec;
            t.WindSens = windSens;
            t.Layer = VfxLayer.OverheadGlow;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline ColdSteam(
            Vector2 vel,
            float scale = 1f,
            float intensity = 1f,
            VfxLayer layer = VfxLayer.OverheadSmoke)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.ColdSteam, intensity);
            t.DirLocal = vel;
            t.StartSize = scale;
            t.EndSize = scale;
            t.Layer = layer;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline GroundDust(
            Vector2 vel,
            float startSize,
            float spreadMult,
            float lifeSec,
            float peakAlpha,
            VfxPalette palette,
            VfxSprite sprite = VfxSprite.CloudBillow,
            bool groundHugging = true,
            float windSens = 1.05f,
            float dragRate = 1.65f,
            float stretch = 1.15f)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.GroundDust, 1f);
            t.DirLocal = vel;
            t.StartSize = startSize;
            t.EndSize = spreadMult;
            t.LifeSec = lifeSec;
            t.AlphaCurve = FxCurve4.Const(peakAlpha);
            t.Palette = palette;
            t.Sprite = sprite;
            t.WindSens = windSens;
            t.DragRate = dragRate;
            t.Stretch = stretch;
            if (groundHugging) t.Flags |= FxTrackFlags.GroundHugging;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline ThermalSmoke(
            Vector2 vel,
            float startSize,
            float spreadMult,
            float lifeSec,
            float peakAlpha,
            VfxPalette palette,
            float buoyancy = 0.26f,
            float windSens = 1.30f,
            float dragRate = 1.55f)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.ThermalSmoke, 1f);
            t.DirLocal = vel;
            t.StartSize = startSize;
            t.EndSize = spreadMult;
            t.LifeSec = lifeSec;
            t.AlphaCurve = FxCurve4.Const(peakAlpha);
            t.Palette = palette;
            t.Sprite = VfxSprite.VortexSwirl;
            t.Buoyancy = buoyancy;
            t.WindSens = windSens;
            t.DragRate = dragRate;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline Shockwave(float startSize, float endSize, float lifeSec = 0.24f, float intensity = 0.85f)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.Shockwave, intensity);
            t.StartSize = startSize;
            t.EndSize = endSize;
            t.LifeSec = lifeSec;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline Sparks(Vector2 baseVel, int count = 4, float spreadRad = 0.55f, float sizeScale = 1f)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.Sparks, 1f);
            t.DirLocal = baseVel;
            t.StartSize = sizeScale;
            t.EndSize = Mathf.Max(1, count);
            t.SpreadRad = spreadRad;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline WaterRipple(
            float startSize,
            float endSize,
            float lifeSec,
            float peakAlpha = 0.28f,
            float stretch = 1f,
            float rotDeg = 0f)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.WaterRipple, 1f);
            t.StartSize = startSize;
            t.EndSize = endSize;
            t.LifeSec = lifeSec;
            t.AlphaCurve = FxCurve4.Const(peakAlpha);
            t.Stretch = stretch;
            t.SpreadRad = rotDeg;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline ExposureFlash(float intensity)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.ExposureFlash, intensity);
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline RadialBlast(float radius, float strength, float durationSec = 0.24f, bool disperseGas = true)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.RadialBlast, 1f);
            t.StartSize = radius;
            t.EndSize = strength;
            t.LifeSec = durationSec;
            if (disperseGas) t.Flags |= FxTrackFlags.DisperseGas;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline TransientLight(
            float startRadius,
            float endRadius,
            Color color,
            float peakIntensity,
            float lifeSec,
            float altitudeY = -1f)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.TransientLight, peakIntensity);
            t.StartSize = startRadius;
            t.EndSize = endRadius;
            t.LightColor = color;
            t.LifeSec = lifeSec;
            t.LightAltitudeY = altitudeY;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline SustainedLight(
            float radius,
            Color color,
            float intensity,
            float flickerFreq = 7.5f,
            float flickerAmp = 0.14f,
            bool castWallShadows = false,
            float danceAmp = 0f)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.SustainedLight, intensity);
            t.DurationSec = 0f; // sustained by default until instance decays/stops
            t.StartSize = radius;
            t.LightColor = color;
            t.FlickerFreq = flickerFreq;
            t.FlickerAmp = flickerAmp;
            t.DanceAmp = danceAmp;
            t.LightAltitudeY = -1f;
            if (castWallShadows) t.Flags |= FxTrackFlags.CastWallShadows;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline SpotLight(
            float headingDeg,
            float length,
            float halfAngleDeg,
            Color color,
            float intensity,
            bool castWallShadows = true,
            float flareSize = 0.68f)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.SpotLight, intensity);
            t.DurationSec = 0f;
            t.SpreadRad = headingDeg;
            t.StartSize = length;
            t.LightHalfAngle = halfAngleDeg;
            t.LightColor = color;
            t.FlareSize = flareSize;
            t.LightAltitudeY = -1f;
            if (castWallShadows) t.Flags |= FxTrackFlags.CastWallShadows;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline Sound(
            AcousticClipKind clip,
            float volume = 1f,
            float pitch = 1f,
            float refDist = 24f,
            float maxDist = 110f,
            bool occlusion = true,
            byte priority = 100)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.AcousticImpulse, volume);
            t.AcousticClip = clip;
            t.FreqCurve = FxCurve4.Const(pitch);
            t.RefDist = refDist;
            t.MaxDist = maxDist;
            t.AudioPriority = priority;
            if (occlusion) t.Flags |= FxTrackFlags.ApplyOcclusion;
            return FxEngine.AddTrack(this, in t);
        }

        public FxTimeline SoundDef(
            SoundDef def,
            float volume = 1f,
            float pitch = 1f,
            float refDist = 24f,
            float maxDist = 110f,
            bool occlusion = true,
            byte priority = 90)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.AcousticSoundDef, volume);
            t.FreqCurve = FxCurve4.Const(pitch);
            t.RefDist = refDist;
            t.MaxDist = maxDist;
            t.AudioPriority = priority;
            if (occlusion) t.Flags |= FxTrackFlags.ApplyOcclusion;
            return FxEngine.AddTrack(this, in t, def);
        }

        public FxTimeline SoundLoop(
            AcousticClipKind clip,
            float volume = 0.8f,
            float pitch = 1f,
            float doppler = 1f,
            float refDist = 20f,
            float maxDist = 90f)
        {
            FxTrack t = CreateDefaultTrack(FxTrackKind.AcousticLoop, volume);
            t.DurationSec = 0f;
            t.AcousticClip = clip;
            t.FreqCurve = FxCurve4.Const(pitch);
            t.DopplerScale = doppler;
            t.RefDist = refDist;
            t.MaxDist = maxDist;
            return FxEngine.AddTrack(this, in t);
        }

        // ==================== PER-TRACK ANIMATION & CADENCE ====================

        public FxTimeline Delay(float sec)
        {
            FxEngine.ModifyTrackDelay(this, sec);
            return this;
        }

        public FxTimeline Duration(float sec)
        {
            FxEngine.ModifyTrackDuration(this, sec);
            return this;
        }

        public FxTimeline Ease(FxEase ease)
        {
            FxEngine.ModifyTrackEase(this, ease);
            return this;
        }

        public FxTimeline Repeat(int count, float intervalSec = 0f, bool yoyo = false)
        {
            FxEngine.ModifyTrackRepeat(this, count, intervalSec, yoyo);
            return this;
        }

        public FxTimeline Stagger(int count, float stepSec, float jitterRadius = 0f)
        {
            FxEngine.ModifyTrackStagger(this, count, stepSec, jitterRadius);
            return this;
        }

        public FxTimeline EmitEvery(float baseIntervalSec, float intensityScaledInterval = 0f)
        {
            FxEngine.ModifyTrackEmitEvery(this, baseIntervalSec, intensityScaledInterval);
            return this;
        }

        public FxTimeline KeyIntensity(in FxCurve4 curve)
        {
            FxEngine.ModifyTrackIntensity(this, in curve);
            return this;
        }

        public FxTimeline KeyScale(in FxCurve4 curve)
        {
            FxEngine.ModifyTrackScale(this, in curve);
            return this;
        }

        public FxTimeline KeyAlpha(in FxCurve4 curve)
        {
            FxEngine.ModifyTrackAlpha(this, in curve);
            return this;
        }

        public FxTimeline KeyFrequency(in FxCurve4 curve)
        {
            FxEngine.ModifyTrackFreq(this, in curve);
            return this;
        }

        public FxTimeline TweenOffset(Vector2 from, Vector2 to, FxEase ease = FxEase.OutQuad)
        {
            FxEngine.ModifyTrackOffset(this, from, to, ease);
            return this;
        }

        private static FxTrack CreateDefaultTrack(FxTrackKind kind, float intensity)
        {
            return new FxTrack
            {
                NextTrack = -1,
                Kind = kind,
                Flags = FxTrackFlags.Active,
                DurationSec = 0f,
                RepeatCount = 0,
                StaggerCount = 1,
                IntensityCurve = FxCurve4.Const(intensity),
                ScaleCurve = FxCurve4.Const(1f),
                AlphaCurve = FxCurve4.Const(1f),
                FreqCurve = FxCurve4.Const(1f),
                OffsetEase = FxEase.Linear,
                MinColdOverride = -1f
            };
        }
    }
}
