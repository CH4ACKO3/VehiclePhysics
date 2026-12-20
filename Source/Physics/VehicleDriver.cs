using UnityEngine;
using Vehicles;

namespace CH4AcKO3.VehicleTurretStabilizer
{
    internal struct DrivingControls
    {
        internal float Throttle, Brake, Steering, YawRate;
        internal bool Overdrive, HandbrakeDrift;
    }

    internal static class VehicleDriver
    {
        internal static DrivingControls ComputeControls(VehiclePawn vehicle, VehiclePhysicsBody body,
            in TerrainPhysicsSample terrain, int tick, bool manual, bool passiveCoasting)
        {
            DrivingControls controls = default;
            if (manual)
            {
                DirectDriving.ReadControls(vehicle, body, out controls.Throttle, out controls.Brake,
                    out controls.Steering, out controls.YawRate);
                return controls;
            }
            if (!body.HasActiveOrder || body.WaitingForRoute)
            {
                controls.Brake = passiveCoasting ? 0.22f : 1f;
                return controls;
            }

            bool sameGear = body.QueuedLegs.Count > 0 && body.CurrentLeg.ForceReverse == body.QueuedLegs[0].ForceReverse;
            bool noPreBrake = body.CurrentLeg.FullSpeedArrival || sameGear;
            var p = body.Profile;
            if (p.DriveType == VehicleDriveType.Tracked)
                TrackedDriver.ComputeControls(body, p, terrain, noPreBrake, out controls.Throttle, out controls.Brake,
                    out controls.YawRate, out controls.Overdrive, out controls.HandbrakeDrift);
            else
                WheeledDriver.ComputeControls(body, p, terrain, noPreBrake, out controls.Throttle, out controls.Brake,
                    out controls.Steering, out controls.Overdrive, out controls.HandbrakeDrift);

            if (!body.HasActiveOrder) return controls;
            if (sameGear && !body.CurrentLeg.FullSpeedArrival && !body.CurrentLeg.ForceReverse &&
                controls.Throttle >= 0f && body.ForwardSpeed > 0.5f && body.Route.AtLastPoint)
                LimitApproachSpeed(body, p, terrain, ref controls.Throttle, ref controls.Brake);

            VehicleTraffic.ApplyControls(vehicle, body, terrain, tick, ref controls);
            return controls;
        }

        /// <summary>
        /// Pure physical driver-input helper for large-angle arrival drifts (>= 55 deg at speed):
        /// NEVER modifies position or velocity directly — only drives real steering/yaw, throttle, brake, and handbrake!
        /// </summary>
        internal static bool UpdatePhysicalDriftInputs(
            VehiclePhysicsBody body,
            VehiclePhysicsProfile p,
            bool isFinalStep,
            float distToFinal,
            out float outThrottle,
            out float outBrake,
            out float outYawOrSteer,
            out bool outHandbrake)
        {
            outThrottle = 0f;
            outBrake = 0f;
            outYawOrSteer = 0f;
            outHandbrake = false;

            if (!SmoothVehicleMod.Settings.enableArrivalHandbrakeDrift ||
                !body.CurrentLeg.HasDestHeading ||
                body.CurrentLeg.ForceReverse ||
                body.AligningFinalHeading)
            {
                body.DriftPhase = ArrivalDriftPhase.None;
                return false;
            }

            float worldSpeed = body.Velocity.magnitude;
            float finalErr = Mathf.DeltaAngle(body.HeadingDeg, body.CurrentLeg.DestHeadingDeg);
            bool isTracked = p.DriveType == VehicleDriveType.Tracked;

            if (body.DriftPhase == ArrivalDriftPhase.None)
            {
                if (!isFinalStep) return false;
                float minDriftSpd = isTracked ? 2.25f : 2.05f;
                if (worldSpeed < minDriftSpd || distToFinal < 1.35f || Mathf.Abs(finalErr) < 55f)
                {
                    return false;
                }

                Vector2 toDest = body.CurrentLeg.DestPos - body.Pos;
                if (Vector2.Dot(body.Velocity / worldSpeed, toDest / Mathf.Max(0.01f, distToFinal)) < 0.78f)
                {
                    return false;
                }

                float aSlideEst = Mathf.Max(1.6f, 0.50f * SmoothVehicleMod.Settings.groundFriction * (p.MaxBrakeDecel * 0.78f + p.LateralFriction * 0.44f));
                float dTrigger = (worldSpeed * worldSpeed) / (2f * aSlideEst) + worldSpeed * 0.16f;
                if (distToFinal > dTrigger + 0.35f)
                {
                    return false;
                }

                body.DriftPhase = ArrivalDriftPhase.Flick;
                body.DriftFlickTicks = 10;
                body.DriftTurnSign = finalErr >= 0f ? 1f : -1f;
            }

            if (body.DriftPhase == ArrivalDriftPhase.Flick)
            {
                // Phase 1 ("先打方向"): brief steering/yaw flick at light throttle before pulling handbrake
                body.DriftFlickTicks--;
                outThrottle = 0.25f;
                outBrake = 0f;
                outHandbrake = false;
                outYawOrSteer = isTracked
                    ? body.DriftTurnSign * p.MaxYawRateDeg * 1.25f
                    : body.DriftTurnSign * p.MaxSteerDeg;

                if (body.DriftFlickTicks <= 0 || Mathf.Abs(finalErr) < 22f || distToFinal < 1.8f)
                {
                    body.DriftPhase = ArrivalDriftPhase.Slide;
                }
                return true;
            }

            // Phase 2 ("再刹车滑停"): pull handbrake & counter/hold steering into DestHeadingDeg; real physics handles the slide!
            outThrottle = 0f;
            outBrake = 0.88f;
            outHandbrake = true;

            if (Mathf.Abs(finalErr) <= 6f)
            {
                outYawOrSteer = 0f;
            }
            else
            {
                outYawOrSteer = isTracked
                    ? Mathf.Clamp(finalErr * 3.8f, -p.MaxYawRateDeg * 1.35f, p.MaxYawRateDeg * 1.35f)
                    : Mathf.Clamp(finalErr * 0.85f, -p.MaxSteerDeg, p.MaxSteerDeg);
            }

            if (worldSpeed <= 0.52f)
            {
                body.DriftPhase = ArrivalDriftPhase.None;
                body.DriftFlickTicks = 0;
                body.CompletedArrivalDrift = true;
            }
            return true;
        }

        private static void LimitApproachSpeed(VehiclePhysicsBody body, in VehiclePhysicsProfile p,
            in TerrainPhysicsSample terrain, ref float throttle, ref float brake)
        {
            Vector2 incoming = body.CurrentLeg.DestPos - body.Pos;
            Vector2 outgoing = body.QueuedLegs[0].DestPos - body.CurrentLeg.DestPos;
            if (incoming.sqrMagnitude < 0.01f || outgoing.sqrMagnitude < 0.01f) return;

            float cosine = Vector2.Dot(incoming.normalized, outgoing.normalized);
            if (cosine >= 0.866f) return; // Leave gentle bends alone.

            // Slow to cornering speed before handing off to the next leg.
            float grip = terrain.CornerGrip;
            float radius = Mathf.Max(p.MinTurnRadius, 1.35f);
            float cornerSpeed = Mathf.Min(p.MaxYawRateDeg * Mathf.Deg2Rad * radius,
                Mathf.Sqrt(p.LateralFriction * grip * radius * 0.54f));
            float target = Mathf.Lerp(p.MaxSpeed, cornerSpeed, Mathf.InverseLerp(0.866f, 0f, cosine));
            float remaining = Mathf.Max(0f, incoming.magnitude - HandoffDistance(p));
            float decel = p.MaxBrakeDecel * terrain.BrakeGrip;
            float limit = Mathf.Sqrt(target * target + 2f * decel * 0.72f * remaining);
            float excess = body.ForwardSpeed - limit;
            if (excess < -0.25f) return;

            throttle = 0f;
            brake = Mathf.Max(brake, Mathf.InverseLerp(-0.25f, 0.25f, excess));
        }

        internal static float HandoffDistance(in VehiclePhysicsProfile p) =>
            p.DriveType == VehicleDriveType.Wheeled
                ? Mathf.Clamp(p.MinTurnRadius * 0.65f, 1.4f, 2.8f)
                : 1.35f;
    }
}
