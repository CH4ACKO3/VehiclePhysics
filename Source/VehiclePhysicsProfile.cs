using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Vehicles;
using Verse;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    public enum VehicleDriveType
    {
        Unsupported = 0,
        Tracked = 1,
        Wheeled = 2
    }

    /// <summary>
    /// Physical parameters automatically converted from vanilla/modded Vehicle Framework stats
    /// (Mass, MoveSpeed, AccelerationRate, Size, Components) for the continuous 2D inertia engine.
    /// </summary>
    public readonly struct VehiclePhysicsProfile
    {
        public readonly VehicleDriveType DriveType;
        public readonly float EffectiveMassKg;
        public readonly float MaxSpeed;          // cells/s
        public readonly float MaxReverseSpeed;   // cells/s
        public readonly float MaxAccel;          // cells/s^2
        public readonly float MaxBrakeDecel;     // cells/s^2
        public readonly float RollingDrag;       // cells/s^2
        public readonly float QuadDrag;          // 1/cells
        public readonly float LateralFriction;   // cells/s^2 (cornering grip)
        public readonly float Wheelbase;         // cells (for Ackermann wheeled steering)
        public readonly float MaxSteerDeg;       // deg (front wheel steering limit)
        public readonly float SteerSlewDegPerSec;
        public readonly float MinTurnRadius;     // cells (0 for tracked differential drive)
        public readonly float MaxYawRateDeg;     // deg/s
        public readonly float MaxYawAccelDeg;    // deg/s^2
        public readonly float HalfWidth;         // cells (OBB collision half-width)
        public readonly float HalfLength;        // cells (OBB collision half-length)
        public readonly float EngineHealth;      // [0..1] effective powertrain condition (engine + transmission)
        public readonly float RawEngineHealth;   // [0..1] exact Engine component health (matches Vehicle Health tab 1:1)
        public readonly float DrivetrainHealth;  // [0..1] Transmission/Gearbox/DriveShaft condition
        public readonly float LeftMobilityHealth;// [0..1] port track/wheel condition
        public readonly float RightMobilityHealth;// [0..1] starboard track/wheel condition
        public readonly float SuspensionHealth;  // [0..1] suspension/bogie condition

        public float MobilityHealth => (LeftMobilityHealth + RightMobilityHealth) * 0.5f;
        // Positive => right side healthier than left => pulls left (negative yaw bias)
        public float MobilityAsymmetry => RightMobilityHealth - LeftMobilityHealth;

        public VehiclePhysicsProfile(
            VehicleDriveType driveType,
            float effectiveMassKg,
            float maxSpeed,
            float maxReverseSpeed,
            float maxAccel,
            float maxBrakeDecel,
            float rollingDrag,
            float quadDrag,
            float lateralFriction,
            float wheelbase,
            float maxSteerDeg,
            float steerSlewDegPerSec,
            float minTurnRadius,
            float maxYawRateDeg,
            float maxYawAccelDeg,
            float halfWidth,
            float halfLength,
            float engineHealth = 1f,
            float leftMobilityHealth = 1f,
            float rightMobilityHealth = 1f,
            float suspensionHealth = 1f,
            float rawEngineHealth = 1f,
            float drivetrainHealth = 1f)
        {
            DriveType = driveType;
            EffectiveMassKg = effectiveMassKg;
            MaxSpeed = maxSpeed;
            MaxReverseSpeed = maxReverseSpeed;
            MaxAccel = maxAccel;
            MaxBrakeDecel = maxBrakeDecel;
            RollingDrag = rollingDrag;
            QuadDrag = quadDrag;
            LateralFriction = lateralFriction;
            Wheelbase = wheelbase;
            MaxSteerDeg = maxSteerDeg;
            SteerSlewDegPerSec = steerSlewDegPerSec;
            MinTurnRadius = minTurnRadius;
            MaxYawRateDeg = maxYawRateDeg;
            MaxYawAccelDeg = maxYawAccelDeg;
            HalfWidth = halfWidth;
            HalfLength = halfLength;
            EngineHealth = engineHealth;
            RawEngineHealth = rawEngineHealth;
            DrivetrainHealth = drivetrainHealth;
            LeftMobilityHealth = leftMobilityHealth;
            RightMobilityHealth = rightMobilityHealth;
            SuspensionHealth = suspensionHealth;
        }
    }

    internal static class VehicleStatConverter
    {
        private static readonly Dictionary<VehicleDef, (VehicleDriveType drive, bool singleTrack)> Layouts = new();

        public static VehicleDriveType ClassifyDriveType(VehicleDef def)
        {
            VehicleDriveType group = NativeDriveType(def);
            return ResolveDrive(def, group, SmoothVehicleMod.Settings.DriveSetting(def, group));
        }

        internal static VehicleDriveType ResolveDrive(VehicleDef def, VehicleDriveType group, DriveMode mode)
        {
            if (group == VehicleDriveType.Unsupported || mode == DriveMode.Disabled) return VehicleDriveType.Unsupported;
            // Grounded aircraft keep their landing gear when the wheeled group switches to tracks.
            if (mode == DriveMode.Auto || IsAircraft(def)) return group;
            return mode == DriveMode.Tracked ? VehicleDriveType.Tracked : VehicleDriveType.Wheeled;
        }

        // Passive collision targets still need their mass and dimensions when driving physics is off.
        internal static VehicleDriveType ProfileDriveType(VehicleDef def)
        {
            var drive = ClassifyDriveType(def);
            return drive == VehicleDriveType.Unsupported ? NativeDriveType(def) : drive;
        }

        public static VehicleDriveType NativeDriveType(VehicleDef def) => Layout(def).drive;

        public static bool IsTwoWheeler(VehicleDef def) => Layout(def).singleTrack;

        private static (VehicleDriveType drive, bool singleTrack) Layout(VehicleDef def)
        {
            if (def == null) return (VehicleDriveType.Unsupported, false);
            if (Layouts.TryGetValue(def, out var layout)) return layout;
            var drive = ClassifyInternal(def);
            layout = (drive, drive == VehicleDriveType.Wheeled && def.type == VehicleType.Land && HasInlineWheels(def));
            Layouts[def] = layout;
            return layout;
        }

        // Four-direction sprites also occur on cars and carts. Only inline wheels leave a single trail.
        private static bool HasInlineWheels(VehicleDef def)
        {
            if (def.components == null) return false;
            bool inline = false;
            foreach (var comp in def.components)
            {
                string key = comp?.key;
                if (!ContainsCI(key, "Wheel") || ContainsCI(key, "SteeringWheel")) continue;
                if (ContainsCI(key, "Left") || ContainsCI(key, "Right") ||
                    comp.hitbox?.side is VehicleComponentPosition.Left or VehicleComponentPosition.Right) return false;
                if (ContainsCI(key, "Front") || ContainsCI(key, "Back") || ContainsCI(key, "Rear")) inline = true;
            }
            return inline;
        }

        private static bool IsTrack(string key, string label) =>
            ContainsCI(key, "Track") || ContainsCI(key, "Sprocket") || ContainsCI(key, "RoadWheel") ||
            ContainsCI(key, "Tread") || ContainsCI(label, "track") || ContainsCI(label, "tread");

        public static bool IsAircraft(VehicleDef def)
        {
            return def != null && def.type == VehicleType.Air;
        }

        /// <summary>
        /// Zero-allocation O(1) hull half-extents lookup from VehicleDef (avoids calling ComputeLiveProfile / GetStatValue in hot collision loops!).
        /// </summary>
        public static void GetHullHalfExtents(VehicleDef def, out float halfW, out float halfL)
        {
            if (def == null)
            {
                halfW = 0.75f;
                halfL = 1.0f;
                return;
            }
            bool twoWheeler = IsTwoWheeler(def);
            float sx = twoWheeler ? Mathf.Max(0.85f, def.Size.x) : Mathf.Max(1.5f, def.Size.x);
            float sz = twoWheeler ? Mathf.Max(1.35f, def.Size.z) : Mathf.Max(2.0f, def.Size.z);
            halfW = sx * 0.44f;
            halfL = sz * 0.46f;
        }

        private static VehicleDriveType ClassifyInternal(VehicleDef def)
        {
            // Support Land vehicles (including 2-wheelers), grounded Air vehicles (taxiing/ground collisions), and Universal vehicles
            if (def.type != VehicleType.Land && def.type != VehicleType.Air && def.type != VehicleType.Universal)
            {
                return VehicleDriveType.Unsupported;
            }

            SmoothVehicleExtension ext = def.GetModExtension<SmoothVehicleExtension>();
            if (ext != null)
            {
                if (ext.driveTypeOverride != VehicleDriveType.Unsupported)
                {
                    return ext.driveTypeOverride;
                }
            }

            // Grounded aircraft taxi on landing gear wheels (VehicleHeadingEngine keeps their visual rendering in Fixed mode)
            if (def.type == VehicleType.Air)
            {
                return VehicleDriveType.Wheeled;
            }

            if (def.components != null)
                foreach (var comp in def.components)
                    if (comp != null && IsTrack(comp.key, comp.label)) return VehicleDriveType.Tracked;

            // Fallback heuristic by defName if a tracked tank didn't name components with "Track"
            string dn = def.defName ?? "";
            if (dn.IndexOf("Tank", StringComparison.OrdinalIgnoreCase) >= 0 ||
                dn.IndexOf("BMP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                dn.IndexOf("M113", StringComparison.OrdinalIgnoreCase) >= 0 ||
                dn.IndexOf("Pz", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return VehicleDriveType.Tracked;
            }

            return VehicleDriveType.Wheeled;
        }

        /// <summary>
        /// Converts live VF vehicle stats (including engine/track damage and cargo mass) into calibrated 2D physics values.
        /// </summary>
        public static VehiclePhysicsProfile ComputeLiveProfile(VehiclePawn vehicle, VehiclePhysicsBody body = null)
        {
            VehicleDef def = vehicle.VehicleDef;
            VehicleDriveType driveType = ProfileDriveType(def);
            if (driveType == VehicleDriveType.Unsupported)
            {
                return default;
            }

            float baseMass = Mathf.Max(120f, vehicle.GetStatValue(VehicleStatDefOf.Mass));
            float cargoMass = 0f;
            var inv = vehicle.inventory?.innerContainer;
            if (inv != null && inv.Count > 0)
            {
                // Stacks can merge in place. Always use live counts and periodically renew dynamic unit masses.
                int tick = Find.TickManager.TicksGame;
                if (body != null && body.CargoWeights.Length < inv.Count)
                    Array.Resize(ref body.CargoWeights, Mathf.NextPowerOfTwo(inv.Count));
                for (int i = 0; i < inv.Count; i++)
                {
                    Thing t = inv[i];
                    if (t != null)
                    {
                        var cached = body != null ? body.CargoWeights[i] : default;
                        if (t.thingIDNumber <= 0 || cached.id != t.thingIDNumber || (uint)(tick - cached.tick) >= 60)
                        {
                            cached = (t.thingIDNumber, tick, t.GetStatValue(RimWorld.StatDefOf.Mass));
                            if (body != null) body.CargoWeights[i] = cached;
                        }
                        cargoMass += cached.mass * t.stackCount;
                    }
                }
            }

            float crewMass = 0f;
            var crew = vehicle.AllPawnsAboard;
            if (crew != null)
            {
                for (int i = 0; i < crew.Count; i++)
                {
                    Pawn p = crew[i];
                    if (p != null && !p.Destroyed)
                    {
                        float pm = p.GetStatValue(RimWorld.StatDefOf.Mass);
                        crewMass += pm > 1f ? pm : Mathf.Max(15f, p.BodySize * 60f);
                    }
                }
            }

            float fuelMass = 0f;
            CompFueledTravel fuelComp = vehicle.CompFueledTravel;
            if (fuelComp != null && fuelComp.Fuel > 0f && fuelComp.Props != null && !fuelComp.Props.electricPowered)
            {
                float unitMass = fuelComp.Props.fuelType != null && fuelComp.Props.fuelType.BaseMass > 0.001f
                    ? fuelComp.Props.fuelType.BaseMass
                    : 0.05f;
                fuelMass = fuelComp.Fuel * unitMass;
            }

            float effectiveMass = Mathf.Max(120f, baseMass + cargoMass + crewMass + fuelMass);

            // Sample live mechanical health of Engine (exact match to Health tab), Drivetrain, left/right tracks or wheels, and suspension
            SampleComponentHealth(vehicle, out float engineHealth, out float rawEngineHealth, out float drivetrainHealth, out float leftMobHealth, out float rightMobHealth, out float suspHealth);
            float avgMobHealth = (leftMobHealth + rightMobHealth) * 0.5f;
            float mobAsymAbs = Mathf.Abs(rightMobHealth - leftMobHealth);

            // Live MoveSpeed already reflects some VF stat parts, but VF often doesn't scale torque, steering, rolling drag, or grip.
            // Layer smooth mechanical degradation so damaged engines lose torque/top speed, damaged tracks/wheels drag & steer poorly,
            // and damaged suspension degrades cornering grip!
            float liveMoveSpeed = Mathf.Max(0f, vehicle.GetStatValue(VehicleStatDefOf.MoveSpeed));
            float mechSpeedScale = Mathf.Lerp(0.42f, 1.0f, engineHealth) * Mathf.Lerp(0.45f, 1.0f, avgMobHealth);
            float maxSpeed = Mathf.Clamp(liveMoveSpeed * Mathf.Lerp(1f, mechSpeedScale, 0.55f), 0.35f, 22f);

            // Weight inertia scale: realistic heavy diesel/turbine low-end torque keeps tanks responsive
            float inertiaFactor = Mathf.Clamp(Mathf.Pow(effectiveMass / 1000f, 0.28f), 0.72f, 1.55f);
            float vfAccelStat = VehicleStatDefOf.AccelerationRate != null
                ? vehicle.GetStatValue(VehicleStatDefOf.AccelerationRate)
                : 0f;

            // Convert VF MoveSpeed + Mass into punchy realistic acceleration (cells/s^2)
            float baseTimeToTop = (driveType == VehicleDriveType.Tracked ? 1.50f : 1.32f) * inertiaFactor;
            float maxAccel = maxSpeed / Mathf.Max(0.60f, baseTimeToTop);
            if (vfAccelStat >= 0.5f)
            {
                // VF 1.7 AccelerationRate is natively in c/s^2 when explicitly configured by a vehicle mod
                maxAccel = Mathf.Lerp(maxAccel, Mathf.Clamp(vfAccelStat, 1.0f, 16f), 0.65f);
            }
            else if (vfAccelStat > 0.01f)
            {
                float statScale = Mathf.Clamp(vfAccelStat / 0.08f, 0.70f, 1.60f);
                // Preserve upgrade deltas when both values fall below the normal scaling floor.
                float stock = vehicle.VehicleDef.GetStatValueAbstract(VehicleStatDefOf.AccelerationRate);
                if (stock > 0.01f && stock < 0.056f)
                    statScale = Mathf.Clamp(0.70f * vfAccelStat / stock, 0.70f, 1.60f);
                maxAccel *= Mathf.Lerp(1f, statScale, 0.35f);
            }

            // Engine & transmission damage cuts torque; track/wheel damage lowers traction without exceeding rolling drag.
            float torqueHealthMult = Mathf.Lerp(0.45f, 1.0f, engineHealth) * Mathf.Lerp(0.68f, 1.0f, avgMobHealth);
            float accelFloor = liveMoveSpeed > 0.1f ? 0.85f : 0.35f;
            maxAccel = Mathf.Max(accelFloor, maxAccel * torqueHealthMult);

            float brakeHealthMult = Mathf.Lerp(0.45f, 1.0f, avgMobHealth) * Mathf.Lerp(0.75f, 1.0f, suspHealth);
            float maxBrakeDecel = (driveType == VehicleDriveType.Tracked ? maxAccel * 1.75f : maxAccel * 1.45f) *
                                  Mathf.Max(0.55f, brakeHealthMult / Mathf.Max(0.45f, torqueHealthMult));

            // Damaged tracks/wheels & warped suspension add moderate mechanical rolling drag, always bounded below drive torque.
            float damageRollingDragMult = 1f + (1f - avgMobHealth) * 0.45f + (1f - suspHealth) * 0.20f;
            float rollingDrag = (driveType == VehicleDriveType.Tracked ? 0.72f : 0.50f) *
                                Mathf.Clamp(1f / inertiaFactor, 0.65f, 1.25f) * damageRollingDragMult;
            rollingDrag = Mathf.Min(rollingDrag, maxAccel * 0.32f);
            float quadDrag = (maxAccel * 0.18f) / Mathf.Max(4f, maxSpeed * maxSpeed);
            // Balanced lateral grip so high-speed sharp turns can genuinely break traction and powerslide/drift;
            // damaged suspension or tires noticeably lowers cornering grip!
            float gripHealthMult = Mathf.Lerp(0.52f, 1.0f, avgMobHealth) * Mathf.Lerp(0.62f, 1.0f, suspHealth);
            float lateralFriction = (driveType == VehicleDriveType.Tracked
                ? 11.5f
                : Mathf.Clamp(9.8f / Mathf.Sqrt(inertiaFactor), 6.2f, 11.2f)) * gripHealthMult;

            bool isTwoWheeler = IsTwoWheeler(def);
            float sizeX = isTwoWheeler ? Mathf.Max(0.85f, def.Size.x) : Mathf.Max(1.5f, def.Size.x);
            float sizeZ = isTwoWheeler ? Mathf.Max(1.35f, def.Size.z) : Mathf.Max(2.0f, def.Size.z);
            float halfW = sizeX * 0.44f;
            float halfL = sizeZ * 0.46f;

            float wheelbase = isTwoWheeler ? Mathf.Max(1.0f, sizeZ * 0.55f) : Mathf.Max(1.6f, sizeZ * 0.60f);
            float steerHealthMult = Mathf.Lerp(0.62f, 1.0f, avgMobHealth) * Mathf.Lerp(0.80f, 1.0f, suspHealth);
            float maxSteerDeg = driveType == VehicleDriveType.Wheeled
                ? (isTwoWheeler ? 44f : Mathf.Clamp(38f - (sizeZ - 4f) * 2.2f, 26f, 40f)) * steerHealthMult
                : 0f;
            float minTurnRadius = driveType == VehicleDriveType.Wheeled
                ? wheelbase / Mathf.Tan(Mathf.Max(12f, maxSteerDeg) * Mathf.Deg2Rad)
                : 0f;

            float yawHealthMult = Mathf.Lerp(0.40f, 1.0f, avgMobHealth) * Mathf.Lerp(0.65f, 1.0f, engineHealth) * (1f - mobAsymAbs * 0.18f);
            float maxYawRate = (driveType == VehicleDriveType.Tracked
                ? Mathf.Clamp(140f / inertiaFactor, 55f, 175f)
                : Mathf.Clamp(165f / inertiaFactor, 75f, 210f)) * yawHealthMult;
            float maxYawAccel = maxYawRate * (driveType == VehicleDriveType.Tracked ? 3.2f : 4.2f);

            // Allow optional XML overrides via SmoothVehicleExtension
            SmoothVehicleExtension ext = def.GetModExtension<SmoothVehicleExtension>();
            if (ext != null)
            {
                if (ext.turnRateDegPerSec > 0f) maxYawRate = ext.turnRateDegPerSec * yawHealthMult;
                if (ext.accelerationOverride > 0f) maxAccel = ext.accelerationOverride * torqueHealthMult;
                if (ext.brakeDecelOverride > 0f) maxBrakeDecel = ext.brakeDecelOverride * brakeHealthMult;
                if (ext.minTurnRadiusOverride > 0f && driveType == VehicleDriveType.Wheeled)
                {
                    minTurnRadius = ext.minTurnRadiusOverride / Mathf.Max(0.60f, steerHealthMult);
                    maxSteerDeg = Mathf.Atan(wheelbase / Mathf.Max(0.5f, minTurnRadius)) * Mathf.Rad2Deg;
                }
            }

            float maxReverse = maxSpeed * (driveType == VehicleDriveType.Tracked ? 0.48f : 0.40f);

            return new VehiclePhysicsProfile(
                driveType: driveType,
                effectiveMassKg: effectiveMass,
                maxSpeed: maxSpeed,
                maxReverseSpeed: maxReverse,
                maxAccel: maxAccel,
                maxBrakeDecel: maxBrakeDecel,
                rollingDrag: rollingDrag,
                quadDrag: quadDrag,
                lateralFriction: lateralFriction,
                wheelbase: wheelbase,
                maxSteerDeg: maxSteerDeg,
                steerSlewDegPerSec: 120f * Mathf.Lerp(0.55f, 1.0f, avgMobHealth),
                minTurnRadius: minTurnRadius,
                maxYawRateDeg: maxYawRate,
                maxYawAccelDeg: maxYawAccel,
                halfWidth: halfW,
                halfLength: halfL,
                engineHealth: engineHealth,
                leftMobilityHealth: leftMobHealth,
                rightMobilityHealth: rightMobHealth,
                suspensionHealth: suspHealth,
                rawEngineHealth: rawEngineHealth,
                drivetrainHealth: drivetrainHealth);
        }

        private static readonly Dictionary<(string key, string label), (bool engine, bool drive, bool suspension, bool wheel)> ComponentRoles = new();

        private static (bool, bool, bool, bool) ComponentRole(string key, string label)
        {
            if (!ComponentRoles.TryGetValue((key, label), out var role))
            {
                bool isPureEngine = ContainsCI(key, "Engine") || ContainsCI(key, "Motor") ||
                                    ContainsCI(key, "Reactor") || ContainsCI(label, "engine");
                bool isDrivetrain = !isPureEngine && (
                                    ContainsCI(key, "Transmission") || ContainsCI(key, "Gearbox") ||
                                    ContainsCI(key, "DriveShaft") || ContainsCI(key, "Alternator") ||
                                    ContainsCI(key, "Radiator") || ContainsCI(label, "transmission") ||
                                    ContainsCI(label, "gearbox"));

                bool isSusp = ContainsCI(key, "Suspension") || ContainsCI(key, "Shock") ||
                              ContainsCI(key, "Bogie") || ContainsCI(key, "Spring") ||
                              ContainsCI(label, "suspension");

                bool isTrackOrWheel = IsTrack(key, label) || ContainsCI(key, "Wheel") ||
                                      ContainsCI(key, "Tire") || ContainsCI(key, "Tyre") ||
                                      ContainsCI(key, "Axle") || ContainsCI(label, "wheel") ||
                                      ContainsCI(label, "tire");
                role = (isPureEngine, isDrivetrain, isSusp, isTrackOrWheel);
                ComponentRoles.Add((key, label), role);
            }
            return role;
        }

        private static void SampleComponentHealth(
            VehiclePawn vehicle,
            out float engineHealth,
            out float rawEngineHealth,
            out float drivetrainHealth,
            out float leftMobilityHealth,
            out float rightMobilityHealth,
            out float suspensionHealth)
        {
            engineHealth = 1f;
            rawEngineHealth = 1f;
            drivetrainHealth = 1f;
            leftMobilityHealth = 1f;
            rightMobilityHealth = 1f;
            suspensionHealth = 1f;

            var comps = vehicle?.statHandler?.components;
            if (comps == null || comps.Count == 0)
            {
                return;
            }

            float engCur = 0f, engMax = 0f;
            float driveCur = 0f, driveMax = 0f;
            float leftCur = 0f, leftMax = 0f;
            float rightCur = 0f, rightMax = 0f;
            float centerMobCur = 0f, centerMobMax = 0f;
            float suspCur = 0f, suspMax = 0f;

            for (int i = 0; i < comps.Count; i++)
            {
                VehicleComponent c = comps[i];
                if (c?.props == null || c.MaxHealth <= 0.01f) continue;

                string key = c.props.key ?? "";
                string label = c.props.label ?? "";
                float cur = Mathf.Clamp(c.Health, 0f, c.MaxHealth);
                float max = c.MaxHealth;

                var (isPureEngine, isDrivetrain, isSusp, isTrackOrWheel) = ComponentRole(key, label);

                if (isPureEngine)
                {
                    engCur += cur;
                    engMax += max;
                }
                if (isDrivetrain)
                {
                    driveCur += cur;
                    driveMax += max;
                }
                if (isSusp)
                {
                    suspCur += cur;
                    suspMax += max;
                }
                if (isTrackOrWheel)
                {
                    bool isLeft = ContainsCI(key, "Left") || ContainsCI(label, "left") ||
                                  (key.StartsWith("L", StringComparison.Ordinal) && (ContainsCI(key, "LWheel") || ContainsCI(key, "LTrack") || ContainsCI(key, "LF") || ContainsCI(key, "LR")));
                    bool isRight = ContainsCI(key, "Right") || ContainsCI(label, "right") ||
                                   (key.StartsWith("R", StringComparison.Ordinal) && (ContainsCI(key, "RWheel") || ContainsCI(key, "RTrack") || ContainsCI(key, "RF") || ContainsCI(key, "RR")));

                    if (!isLeft && !isRight && c.props.hitbox != null)
                    {
                        if (c.props.hitbox.side == VehicleComponentPosition.Left) isLeft = true;
                        else if (c.props.hitbox.side == VehicleComponentPosition.Right) isRight = true;
                    }

                    if (isLeft && !isRight)
                    {
                        leftCur += cur;
                        leftMax += max;
                    }
                    else if (isRight && !isLeft)
                    {
                        rightCur += cur;
                        rightMax += max;
                    }
                    else
                    {
                        centerMobCur += cur;
                        centerMobMax += max;
                    }
                }
            }

            if (engMax > 0.01f) rawEngineHealth = Mathf.Clamp01(engCur / engMax);
            if (driveMax > 0.01f) drivetrainHealth = Mathf.Clamp01(driveCur / driveMax);
            engineHealth = engMax > 0.01f && driveMax > 0.01f
                ? Mathf.Min(rawEngineHealth, rawEngineHealth * 0.65f + drivetrainHealth * 0.35f)
                : (engMax > 0.01f ? rawEngineHealth : drivetrainHealth);
            if (suspMax > 0.01f) suspensionHealth = Mathf.Clamp01(suspCur / suspMax);

            if (leftMax > 0.01f || rightMax > 0.01f)
            {
                leftMobilityHealth = leftMax > 0.01f
                    ? Mathf.Clamp01((leftCur + centerMobCur * 0.5f) / (leftMax + centerMobMax * 0.5f))
                    : (centerMobMax > 0.01f ? Mathf.Clamp01(centerMobCur / centerMobMax) : 1f);
                rightMobilityHealth = rightMax > 0.01f
                    ? Mathf.Clamp01((rightCur + centerMobCur * 0.5f) / (rightMax + centerMobMax * 0.5f))
                    : (centerMobMax > 0.01f ? Mathf.Clamp01(centerMobCur / centerMobMax) : 1f);
            }
            else if (centerMobMax > 0.01f)
            {
                float cFrac = Mathf.Clamp01(centerMobCur / centerMobMax);
                leftMobilityHealth = cFrac;
                rightMobilityHealth = cFrac;
            }
        }

        private static bool ContainsCI(string text, string needle)
        {
            return !string.IsNullOrEmpty(text) && text.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
