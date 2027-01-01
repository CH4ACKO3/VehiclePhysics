using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public enum HullRenderMode
    {
        Fixed = 0,
        TopDown360 = 1,
        NearestRotate = 2,
        DirectionalPack = 3,
        RealtimeAffine25D = 4
    }

    /// <summary>
    /// Public XML DefModExtension allowing any Vehicle Framework mod to configure smooth heading
    /// and multi-angle directional sprite packs without writing any C# code.
    /// </summary>
    public class SmoothVehicleExtension : DefModExtension
    {
        /// <summary>Clearance between side screens and the hull in mm. Omit for unknown spacing.</summary>
        public float sideScreenGapMm;

        /// <summary>Optional render mode override for this VehicleDef.</summary>
        public HullRenderMode? renderMode;

        /// <summary>
        /// Number of evenly spaced directional hull sprites (e.g. 8, 16, 32) named
        /// &lt;texPathPrefix&gt;_deg000, &lt;texPathPrefix&gt;_deg045, etc.
        /// Leave 0 to auto-detect from loaded textures.
        /// </summary>
        public int angleCount = 0;

        /// <summary>
        /// Texture path prefix for directional sprites. Defaults to VehicleDef.graphicData.texPath.
        /// </summary>
        public string texPathPrefix;

        /// <summary>Smooth visual turn speed in degrees per second (0 = use global setting).</summary>
        public float turnRateDegPerSec = 0f;

        /// <summary>
        /// Optional draw-size scale multiplier for DirectionalPack sprites padded to fit rotated diagonals
        /// without clipping corners (automatically emitted by Tools/SpriteInterpolator).
        /// </summary>
        public float drawSizeMultiplier = 1f;

        /// <summary>Whether to preserve the free continuous visual angle when the vehicle stops.</summary>
        public bool? keepHeadingOnStop;

        /// <summary>Set true to opt out of smooth hull rotation (e.g. specialized aircraft/boats).</summary>
        public bool disableSmoothHull = false;

        /// <summary>
        /// Optional per-angle turret pivot offsets (in Unity X/Z local coordinates, length == angleCount)
        /// for exact alignment with custom baked 2.5D multi-angle sprites.
        /// </summary>
        public List<Vector2> angleTurretOffsets;

        /// <summary>Leave movement to Vehicle Framework, including custom terrain costs.</summary>
        public bool disablePhysics;

        /// <summary>Optional physics drive type override (Tracked or Wheeled).</summary>
        public VehicleDriveType driveTypeOverride = VehicleDriveType.Unsupported;

        /// <summary>Leave tyre or track marks on the ground. Water wakes are independent.</summary>
        public bool leavesMarks = true;

        /// <summary>Optional acceleration override in cells/s^2 (0 = auto from VF stats).</summary>
        public float accelerationOverride = 0f;

        /// <summary>Optional braking deceleration override in cells/s^2 (0 = auto from VF stats).</summary>
        public float brakeDecelOverride = 0f;

        /// <summary>Optional minimum Ackermann turning radius override in cells (wheeled only).</summary>
        public float minTurnRadiusOverride = 0f;
    }
}
