using UnityEngine;
using Verse;
using Verse.Sound;

namespace CH4AcKO3.ImmersionCore.Audio
{
    /// <summary>
    /// Procedural acoustic clip families synthesized once at startup by the audio renderer.
    /// </summary>
    public enum AcousticClipKind : byte
    {
        None = 0,
        SubsonicWhoosh = 1,
        ArtilleryWhistle = 2,
        SupersonicCrack = 3,
        DistantBassThump = 4,
        MuffledRumbleTail = 5,
        FireCrackleLoop = 6,
        GunshotCrackTail = 7,
        SubsonicBulletWhiz = 8,
        RicochetPing = 9,
        ImpactThud = 10,
        ShellCasingClink = 11,
        HeavyHowitzerBlast = 12
    }

    /// <summary>
    /// Coarse room/terrain acoustic cavity classification for reverb &amp; echo synthesis.
    /// </summary>
    public enum AcousticEnvironmentKind : byte
    {
        OpenOutdoor = 0,
        SmallRoom = 1,
        LargeHall = 2,
        MountainCave = 3
    }

    /// <summary>
    /// Ballistic weapon acoustic power &amp; cadence tier.
    /// </summary>
    public enum WeaponAcousticTier : byte
    {
        LightSmallArm = 0,
        Rifle = 1,
        HeavyAutocannon = 2,
        CannonOrLauncher = 3,
        Artillery = 4
    }

    /// <summary>
    /// Immutable per-frame snapshot of the active acoustic listener (either 2.5D camera or a pinned world cell).
    /// </summary>
    public readonly struct AcousticProbe
    {
        public readonly Map Map;
        public readonly Vector2 PosXZ;
        public readonly Vector2 VelXZ;
        public readonly Vector2 VelDoppler;
        public readonly float VirtualHeight;
        public readonly float ZoomNorm;
        public readonly float CullRadiusSq;
        public readonly bool IsPaused;
        public readonly float GameSpeedMult;
        public readonly bool IsPinnedTile;
        public readonly IntVec3 PinnedCell;
        public readonly CellRect ViewRect;
        public readonly float ViewportIndoorFraction;

        public AcousticProbe(
            Map map,
            Vector2 posXZ,
            Vector2 velXZ,
            Vector2 velDoppler,
            float virtualHeight,
            float zoomNorm,
            float cullRadiusSq,
            bool isPaused,
            float gameSpeedMult,
            bool isPinnedTile,
            IntVec3 pinnedCell)
            : this(
                map,
                posXZ,
                velXZ,
                velDoppler,
                virtualHeight,
                zoomNorm,
                cullRadiusSq,
                isPaused,
                gameSpeedMult,
                isPinnedTile,
                pinnedCell,
                CellRect.Empty,
                0f)
        {
        }

        public AcousticProbe(
            Map map,
            Vector2 posXZ,
            Vector2 velXZ,
            Vector2 velDoppler,
            float virtualHeight,
            float zoomNorm,
            float cullRadiusSq,
            bool isPaused,
            float gameSpeedMult,
            bool isPinnedTile,
            IntVec3 pinnedCell,
            CellRect viewRect,
            float viewportIndoorFraction)
        {
            Map = map;
            PosXZ = posXZ;
            VelXZ = velXZ;
            VelDoppler = velDoppler;
            VirtualHeight = virtualHeight;
            ZoomNorm = zoomNorm;
            CullRadiusSq = cullRadiusSq;
            IsPaused = isPaused;
            GameSpeedMult = gameSpeedMult;
            IsPinnedTile = isPinnedTile;
            PinnedCell = pinnedCell;
            ViewRect = viewRect;
            ViewportIndoorFraction = viewportIndoorFraction;
        }

        public float ComputeOnScreenVisibility(Vector2 worldPos, float marginCells = 7f)
        {
            if (IsPinnedTile || ViewRect.IsEmpty)
            {
                return 0f;
            }

            float dx = 0f;
            if (worldPos.x < ViewRect.minX)
            {
                dx = ViewRect.minX - worldPos.x;
            }
            else if (worldPos.x > ViewRect.maxX + 1f)
            {
                dx = worldPos.x - (ViewRect.maxX + 1f);
            }

            float dz = 0f;
            if (worldPos.y < ViewRect.minZ)
            {
                dz = ViewRect.minZ - worldPos.y;
            }
            else if (worldPos.y > ViewRect.maxZ + 1f)
            {
                dz = worldPos.y - (ViewRect.maxZ + 1f);
            }

            float edgeDist = Mathf.Sqrt(dx * dx + dz * dz);
            if (edgeDist <= 0.001f)
            {
                return 1f;
            }

            if (edgeDist >= marginCells)
            {
                return 0f;
            }

            float t = edgeDist / marginCells;
            return 1f - t * t * (3f - 2f * t);
        }
    }

    /// <summary>
    /// Evaluated spatial, Doppler, air-absorption, occlusion, cavity reverb/echo, and vacuum modulation at the active acoustic probe.
    /// </summary>
    public readonly struct AcousticModulation
    {
        public static readonly AcousticModulation Identity =
            new(1f, 1f, 0f, 22000f, 0f, 0f, 0f, AcousticEnvironmentKind.OpenOutdoor, 0f, 0f, 0f, 0f, 0f);

        public readonly float PitchMult;
        public readonly float VolumeMult;
        public readonly float PanStereo;
        public readonly float LowPassHz;
        public readonly float Distance2D;
        public readonly float Distance3D;
        public readonly float OcclusionFactor;
        public readonly AcousticEnvironmentKind Environment;
        public readonly float ReverbWet;
        public readonly float ReverbDecaySec;
        public readonly float EchoDelayMs;
        public readonly float EchoWet;
        public readonly float Vacuum01;

        public AcousticModulation(
            float pitchMult,
            float volumeMult,
            float panStereo,
            float lowPassHz,
            float distance2D,
            float distance3D,
            float occlusionFactor)
            : this(
                pitchMult,
                volumeMult,
                panStereo,
                lowPassHz,
                distance2D,
                distance3D,
                occlusionFactor,
                AcousticEnvironmentKind.OpenOutdoor,
                0f,
                0f,
                0f,
                0f,
                0f)
        {
        }

        public AcousticModulation(
            float pitchMult,
            float volumeMult,
            float panStereo,
            float lowPassHz,
            float distance2D,
            float distance3D,
            float occlusionFactor,
            AcousticEnvironmentKind environment,
            float reverbWet,
            float reverbDecaySec,
            float echoDelayMs,
            float echoWet,
            float vacuum01)
        {
            PitchMult = pitchMult;
            VolumeMult = volumeMult;
            PanStereo = panStereo;
            LowPassHz = lowPassHz;
            Distance2D = distance2D;
            Distance3D = distance3D;
            OcclusionFactor = occlusionFactor;
            Environment = environment;
            ReverbWet = reverbWet;
            ReverbDecaySec = reverbDecaySec;
            EchoDelayMs = echoDelayMs;
            EchoWet = echoWet;
            Vacuum01 = vacuum01;
        }

        public AcousticModulation WithLowPass(float lowPassHz)
        {
            return lowPassHz >= LowPassHz
                ? this
                : new AcousticModulation(
                    PitchMult,
                    VolumeMult,
                    PanStereo,
                    lowPassHz,
                    Distance2D,
                    Distance3D,
                    OcclusionFactor,
                    Environment,
                    ReverbWet,
                    ReverbDecaySec,
                    EchoDelayMs,
                    EchoWet,
                    Vacuum01);
        }
    }

    /// <summary>
    /// Continuous moving emitter tracked in world space inside the fixed acoustic emitter pool.
    /// </summary>
    public struct AcousticEmitterState
    {
        public bool Active;
        public int Handle;
        public int MapId;
        public Vector2 PosXZ;
        public Vector2 VelXZ;
        public float Height;
        public AcousticClipKind ClipKind;
        public float BaseVolume;
        public float BasePitch;
        public float RefDist;
        public float MaxDist;
        public float DopplerScale;
        public float PriorityScore;
        public float ExpireRealTime;
    }

    /// <summary>
    /// Spherical acoustic wavefront / delayed sound event propagating in world space.
    /// </summary>
    public struct AcousticImpulseState
    {
        public bool Active;
        public int MapId;
        public Vector2 PosXZ;
        public float Height;
        public float ElapsedSec;
        public float TriggerDelaySec;
        public float BaseVolume;
        public float BasePitch;
        public float RefDist;
        public float MaxDist;
        public AcousticClipKind ClipKind;
        public SoundDef FallbackSoundDef;
        public bool ApplyOcclusion;
        public byte Priority;
        public bool Dispatched;
    }
}
