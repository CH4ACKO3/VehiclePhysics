using System;
using CH4AcKO3.ImmersionCore.Audio;
using CH4AcKO3.ImmersionCore.Vfx;
using UnityEngine;
using Verse;

namespace CH4AcKO3.ImmersionCore.Fx
{
    public enum FxTrackKind : byte
    {
        HeatPlume = 0,
        HeatShimmer = 1,
        ColdSteam = 2,
        GroundDust = 3,
        ThermalSmoke = 4,
        Shockwave = 5,
        Sparks = 6,
        WaterRipple = 7,
        ExposureFlash = 8,
        RadialBlast = 9,
        SpotLight = 10,
        SustainedLight = 11,
        TransientLight = 12,
        AcousticImpulse = 13,
        AcousticSoundDef = 14,
        AcousticLoop = 15
    }

    public enum FxEase : byte
    {
        Linear = 0,
        InQuad = 1,
        OutQuad = 2,
        InOutQuad = 3,
        InCubic = 4,
        OutCubic = 5,
        InOutCubic = 6,
        OutExpo = 7,
        InExpo = 8,
        OutBack = 9,
        OutElastic = 10,
        Spring = 11
    }

    public enum FxDecayMode : byte
    {
        None = 0,
        Exponential = 1,
        Linear = 2,
        Spring = 3
    }

    /// <summary>
    /// Inline 4-stop keyframe curve (36 bytes, value type, zero heap allocation).
    /// </summary>
    public struct FxCurve4
    {
        public float T0, T1, T2, T3;
        public float V0, V1, V2, V3;
        public byte Count; // 0 => constant 1f; 1 => V0; 2..4 => eased piecewise linear
        public FxEase Ease;

        public static FxCurve4 Const(float v) => new() { Count = 1, T0 = 0f, V0 = v, Ease = FxEase.Linear };

        public static FxCurve4 Tween(float from, float to, FxEase ease = FxEase.Linear) => new()
        {
            Count = 2,
            T0 = 0f, T1 = 1f,
            V0 = from, V1 = to,
            Ease = ease
        };

        public static FxCurve4 Keyframes(float v0, float t1, float v1, float v2, FxEase ease = FxEase.OutQuad) => new()
        {
            Count = 3,
            T0 = 0f, T1 = Mathf.Clamp01(t1), T2 = 1f,
            V0 = v0, V1 = v1, V2 = v2,
            Ease = ease
        };

        public static FxCurve4 Keyframes(float v0, float t1, float v1, float t2, float v2, float v3, FxEase ease = FxEase.OutQuad)
        {
            float a = Mathf.Clamp01(t1);
            float b = Mathf.Clamp(t2, a, 1f);
            return new FxCurve4
            {
                Count = 4,
                T0 = 0f, T1 = a, T2 = b, T3 = 1f,
                V0 = v0, V1 = v1, V2 = v2, V3 = v3,
                Ease = ease
            };
        }

        public readonly float Evaluate(float u) => FxEasing.EvaluateCurve4(in this, u);
    }

    /// <summary>
    /// Value-type reactive weather/environment modulation without closures or GC pressure.
    /// </summary>
    public struct FxWeatherMod
    {
        public float RainDamp;
        public float RainCoolRate;
        public float ColdBoost;
        public float NightBoost;
        public float WindDrift;
        public float MinColdFactor;
        public bool SampleLocalTemp;
    }

    /// <summary>
    /// ABA-safe generational handle referencing a pooled live FxInstance.
    /// </summary>
    public readonly struct FxHandle
    {
        public readonly ushort Slot;
        public readonly ushort Generation;

        public FxHandle(ushort slot, ushort generation)
        {
            Slot = slot;
            Generation = generation;
        }

        public bool IsValid => Generation != 0 && FxEngine.IsAlive(this);
        public void Stop(bool immediate = false) => FxEngine.Stop(this, immediate);
        public void SetEnergy(float energy) => FxEngine.SetEnergy(this, energy);
        public void SetPosition(Vector2 pos, float headingDeg = float.NaN) => FxEngine.SetPosition(this, pos, headingDeg);
    }

    /// <summary>
    /// Zero-GC runtime overrides passed when instantiating a compiled FxClip.
    /// </summary>
    public struct FxPlayArgs
    {
        public Thing FollowTarget;
        public Vector2 LocalOffset;
        public Vector2 Direction;
        public float HeadingDeg;
        public float IntensityScale; // 0 => 1f
        public float SizeScale;      // 0 => 1f
        public float SpeedScale;     // 0 => 1f
        public int DedupKey;
        public int EmitterId;
        public int AnchorId;
        public Color? ColorOverride;
    }

    [Flags]
    internal enum FxFollowFlags : byte
    {
        None = 0,
        FollowThing = 1 << 0,
        FollowAnchor = 1 << 1,
        RotateWithTarget = 1 << 2,
        StopOnDespawn = 1 << 3,
        CullOffScreen = 1 << 4
    }

    [Flags]
    internal enum FxTrackFlags : byte
    {
        None = 0,
        Active = 1 << 0,
        Yoyo = 1 << 1,
        FiredOnce = 1 << 2,
        CastWallShadows = 1 << 3,
        GroundHugging = 1 << 4,
        AlignToVel = 1 << 5,
        DisperseGas = 1 << 6,
        ApplyOcclusion = 1 << 7
    }

    internal struct FxInstance
    {
        public bool Active;
        public ushort Generation;
        public int MapId;
        public int DedupKey;
        public int EmitterId;
        public int AnchorId;
        public Vector2 Pos;
        public Vector2 Vel;
        public float Drag;
        public Vector2 LocalOffset;
        public float HeadingDeg;
        public Vector2 BaseDir;
        public float WindDrift;
        public FxFollowFlags FollowFlags;
        public float Energy;
        public float EnergyVel;
        public FxDecayMode DecayMode;
        public float DecayParamA;
        public float DecayParamB;
        public float StopThreshold;
        public float ElapsedSec;
        public float CursorSec;
        public float PrevTrackStartSec;
        public float IntensityScale;
        public float SizeScale;
        public float SpeedScale;
        public FxWeatherMod WeatherMod;
        public int FirstTrack;
        public int LastTrack;
    }

    internal struct FxTrack
    {
        public int NextTrack;
        public ushort OwnerSlot;
        public ushort OwnerGeneration;
        public ushort TrackGeneration;
        public FxTrackKind Kind;
        public FxTrackFlags Flags;
        public float DelaySec;
        public float DurationSec;
        public float ElapsedSec;
        public int RepeatCount;
        public int RepeatDone;
        public float RepeatIntervalSec;
        public int StaggerCount;
        public int StaggerDone;
        public float StaggerStepSec;
        public float StaggerJitterRadius;
        public float EmitBaseInterval;
        public float EmitIntensityScale;
        public float EmitAccumSec;
        public FxCurve4 IntensityCurve;
        public FxCurve4 ScaleCurve;
        public FxCurve4 AlphaCurve;
        public FxCurve4 FreqCurve;
        public Vector2 OffsetFrom;
        public Vector2 OffsetTo;
        public FxEase OffsetEase;
        public Vector2 DirLocal;
        public float Speed;
        public float StartSize;
        public float EndSize;
        public float LifeSec;
        public float WindSens;
        public float Buoyancy;
        public float DragRate;
        public float Stretch;
        public float SpreadRad;
        public float MinColdOverride;
        public Color LightColor;
        public float LightHalfAngle;
        public float LightAltitudeY;
        public float FlickerFreq;
        public float FlickerAmp;
        public float DanceAmp;
        public float FlareSize;
        public VfxSprite Sprite;
        public VfxPalette Palette;
        public VfxLayer Layer;
        public AcousticClipKind AcousticClip;
        public int AcousticHandle;
        public float RefDist;
        public float MaxDist;
        public float DopplerScale;
        public byte AudioPriority;
    }
}
